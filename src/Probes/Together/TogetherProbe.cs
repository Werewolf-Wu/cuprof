using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using CuProf.Core;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using Steamworks;
using Together;

namespace CuProf.Probes.TogetherNet
{
    /// <summary>
    /// Casualties Together (CasualtiesMP 5.5.x) network probe. Only referenced after the plugin was detected,
    /// so a missing CasualtiesMP.dll never causes a type load here.
    /// </summary>
    public static class TogetherProbe
    {
        private static NetView View => NetHook.View;
        private static List<string> Report => NetHook.Report;

        // Per message id stats for the current 1 s window, [0]=received, [1]=sent.
        // [0]=received over the network, [1]=sent, [2]=host loopback (never on the wire)
        private static readonly int[][] _count = { new int[256], new int[256], new int[256] };
        private static readonly long[][] _bytes = { new long[256], new long[256], new long[256] };
        private static readonly long[][] _ticks = { new long[256], new long[256], new long[256] };

        private static readonly RecordWriter _w = new RecordWriter(8 * 1024);

        private static double _windowStart;
        private static long _lnlBytesOut, _lnlBytesIn, _lnlPktOut, _lnlPktIn;
        private static bool _lnlBaseline;
        private static byte _lastStatus = 255;

        private static FieldInfo _connMapping, _connStatus;

        public struct MsgState
        {
            public long Ts;
            public int Bytes;
            public byte Id;
            public byte Dir;
            public bool Valid;
        }

        public static void Install(Harmony h, string version)
        {
            NetHook.Version = version;
            NetHook.Ring = new RecordRing(4 << 20, 16384);
            foreach (var val in Enum.GetValues(typeof(NetmsgId))) NetHook.MsgNames[Convert.ToInt32(val) & 255] = val.ToString();
            NetHook.Present = true;
            NetHook.Tick = Tick;
            _windowStart = FrameRecorder.Now;

            void P(MethodBase m, string what, string pre = null, string post = null)
            {
                if (m == null) { Report.Add("MISSING " + what); return; }
                try
                {
                    h.Patch(m,
                        prefix: pre == null ? null : new HarmonyMethod(typeof(TogetherProbe), pre) { priority = Priority.First },
                        postfix: post == null ? null : new HarmonyMethod(typeof(TogetherProbe), post) { priority = Priority.Last });
                    Report.Add("ok " + what);
                }
                catch (Exception e) { Report.Add("FAILED " + what + ": " + e.Message); }
            }

            Type byRef(Type t) => t.MakeByRefType();
            var tDel = byRef(typeof(DeliveryMethod));
            var tWriter = byRef(typeof(NetDataWriter));

            // Receive side (also covers host loopback, which never hits the wire)
            P(AccessTools.Method(typeof(Net), "InvokeServerMessage"), "Net.InvokeServerMessage", nameof(RecvServerPrefix), nameof(RecvPostfix));
            P(AccessTools.Method(typeof(Net), "InvokeClientMessage"), "Net.InvokeClientMessage", nameof(RecvClientPrefix), nameof(RecvPostfix));

            // Send side. The span overloads are the choke points: the NetDataWriter overloads and LiteEntitySystem's
            // peers (LESKrokNet*Peer) all end there. Server_SendToClients and Steam's flag overloads bypass them.
            var tSpan = byRef(typeof(ReadOnlySpan<byte>));
            P(AccessTools.Method(typeof(Net), "Server_SendTo", new[] { tDel, tSpan, byRef(typeof(knetid)) }),
                "Net.Server_SendTo(span)", nameof(SendToSpanPrefix));
            P(AccessTools.Method(typeof(Net), "Client_Send", new[] { tDel, tSpan }),
                "Net.Client_Send(span)", nameof(ClientSendSpanPrefix));
            P(AccessTools.Method(typeof(Net), "Server_SendToClients", new[] { tDel, tWriter, byRef(typeof(IEnumerable<knetid>)) }),
                "Net.Server_SendToClients(writer, IEnumerable)", nameof(SendToClientsPrefix));
            P(AccessTools.Method(typeof(TransportSteamworks), "Server_SendTo", new[] { byRef(typeof(int)), tWriter, byRef(typeof(knetid)) }),
                "TransportSteamworks.Server_SendTo(flags, writer)", nameof(SendToPrefix));

            // Timing sections
            void T(Type t, string m, string section)
            {
                int id = TimingPatcher.Time(TimingPatcher.FindMethod(t, m), section);
                Report.Add((id >= 0 ? "ok " : "MISSING ") + section);
            }
            T(typeof(Net), "DoUpdate", "Net/Net.DoUpdate");
            T(typeof(TransportLiteNetLib), "Update", "Net/TransportLiteNetLib.Update");
            T(typeof(TransportSteamworks), "Update", "Net/TransportSteamworks.Update");
            T(typeof(LiteEntitySystem.EntityManager), "Update", "Net/EntityManager.Update");
            T(typeof(LiteEntitySystem.ClientEntityManager), "Update", "Net/ClientEntityManager.Update");
            T(typeof(LiteEntitySystem.ServerEntityManager), "OnLogicTick", "Net/ServerEntityManager.OnLogicTick");
            T(typeof(LiteEntitySystem.ClientEntityManager), "OnLogicTick", "Net/ClientEntityManager.OnLogicTick");

            _connMapping = AccessTools.Field(typeof(TransportSteamworks), "connectionMapping");
            var dataType = AccessTools.Inner(typeof(TransportSteamworks), "SteamConnectionData");
            _connStatus = dataType == null ? null : AccessTools.Field(dataType, "connectionStatus");
            Report.Add((_connMapping != null && _connStatus != null ? "ok " : "MISSING ") + "Steam server connection stats");

            Plugin.Log.LogMessage($"Together {version}: {Report.FindAll(l => l.StartsWith("ok ")).Count}/{Report.Count} hooks ok");
            foreach (var line in Report) if (!line.StartsWith("ok ")) Plugin.Log.LogWarning("Together hook " + line);
            try { Sample(1f); } catch { View.Status = 2; }
        }

        // ---------------- patches ----------------

        // Parameter names must match the originals (callerclientId vs callerClientId).
        private static void RecvServerPrefix(knetid callerclientId, NetDataReader reader, out MsgState __state) =>
            RecvBegin(callerclientId, reader, out __state);

        private static void RecvClientPrefix(knetid callerClientId, NetDataReader reader, out MsgState __state) =>
            RecvBegin(callerClientId, reader, out __state);

        private static void RecvBegin(knetid caller, NetDataReader reader, out MsgState __state)
        {
            __state = default;
            __state.Dir = (byte)(Net.IsServer && (ushort)caller == 0 ? 2 : 0);
            if (reader == null || reader.AvailableBytes <= 0) return;
            __state.Id = reader.PeekByte();
            __state.Bytes = reader.AvailableBytes;
            __state.Ts = Stopwatch.GetTimestamp();
            __state.Valid = true;
        }

        private static void RecvPostfix(MsgState __state)
        {
            if (!__state.Valid) return;
            int id = __state.Id;
            int d = __state.Dir;
            _count[d][id]++;
            _bytes[d][id] += __state.Bytes;
            _ticks[d][id] += Stopwatch.GetTimestamp() - __state.Ts;
        }

        private static void CountSend(NetDataWriter writer, int recipients)
        {
            if (writer != null && writer.Length > 0) CountSend(writer.Data[0], writer.Length, recipients);
        }

        private static void SendToPrefix(in NetDataWriter writer, in knetid clientid)
        {
            if ((ushort)clientid != 0) CountSend(writer, 1); // id 0 = host loopback
        }

        private static void SendToClientsPrefix(in NetDataWriter writer, in IEnumerable<knetid> clientIds)
        {
            if (clientIds == null) return;
            int n = 0;
            foreach (var c in clientIds) if ((ushort)c != 0) n++;
            CountSend(writer, n);
        }

        private static void CountSend(byte id, int length, int recipients)
        {
            if (recipients <= 0 || length <= 0) return;
            _count[1][id] += recipients;
            _bytes[1][id] += (long)length * recipients;
        }

        private static void SendToSpanPrefix(in ReadOnlySpan<byte> data, in knetid clientid)
        {
            if ((ushort)clientid != 0 && data.Length > 0) CountSend(data[0], data.Length, 1); // id 0 = host loopback
        }

        private static void ClientSendSpanPrefix(in ReadOnlySpan<byte> data)
        {
            if (!Net.IsServer && data.Length > 0) CountSend(data[0], data.Length, 1); // on a host this is loopback
        }

        // ---------------- sampling ----------------

        /// <summary>Main thread, every frame. Closes a window once per second.</summary>
        public static void Tick(double now, int frame)
        {
            double interval = now - _windowStart;
            if (interval < 1.0) return;
            _windowStart = now;
            try { Sample((float)interval); }
            catch (Exception e) { View.Status = 2; Plugin.Log.LogWarning("Together sample failed: " + e.Message); }
            Encode(now, frame, (float)interval);
        }

        private static void Sample(float interval)
        {
            var v = View;
            v.Status = Together.Plugin.FORCE_DISABLE_MP_MOD ? (byte)1
                : !Together.Plugin.SUCCESFULLY_INITIALIZED ? (byte)2
                : !Net.IsRunning ? (byte)3
                : Net.IsConnecting ? (byte)4 : (byte)5;
            v.Role = !Net.IsRunning ? (byte)0 : Net.Type == Net.NetType.Client ? (byte)1 : Net.Type == Net.NetType.Host ? (byte)2 : (byte)3;
            var transport = Net.Transport;
            v.Transport = transport == null ? (byte)0 : transport is TransportLiteNetLib ? (byte)1 : transport is TransportSteamworks ? (byte)2 : (byte)3;
            v.ServerTick = Net.ServerTick;
            v.Quality = ClientMain.MY_CONNECTION_QUALITY;
            v.LocalPingMs = ClientMain.LOCAL_PING;

            // peers
            var dict = ScavPlayer.ClientIdToPlayerDict;
            v.Players = dict?.Count ?? 0;
            double sum = 0, max = -1; int n = 0;
            if (dict != null)
                foreach (var p in dict.Values)
                {
                    if (p == null || p.IsLocal || p.ping < 0) continue;
                    double ms = p.ping * 1000.0;
                    sum += ms; n++;
                    if (ms > max) max = ms;
                }
            v.AvgPeerPingMs = n > 0 ? (float)(sum / n) : -1;
            v.MaxPeerPingMs = (float)max;

            v.UpBps = v.DownBps = v.UpPps = v.DownPps = 0;
            v.LossPct = -1; v.PendingReliable = v.PendingUnreliable = -1; v.QueueTimeMs = -1;

            if (transport is TransportLiteNetLib lnl && lnl.NetManager != null)
            {
                var s = lnl.NetManager.Statistics;
                long bo = s.BytesSent, bi = s.BytesReceived, po = s.PacketsSent, pi = s.PacketsReceived;
                if (_lnlBaseline && bo >= _lnlBytesOut && bi >= _lnlBytesIn)
                {
                    v.UpBps = (bo - _lnlBytesOut) / interval;
                    v.DownBps = (bi - _lnlBytesIn) / interval;
                    v.UpPps = (po - _lnlPktOut) / interval;
                    v.DownPps = (pi - _lnlPktIn) / interval;
                }
                _lnlBytesOut = bo; _lnlBytesIn = bi; _lnlPktOut = po; _lnlPktIn = pi; _lnlBaseline = true;
                v.LossPct = s.PacketLossPercent;
            }
            else
            {
                _lnlBaseline = false;
                if (transport is TransportSteamworks steam) SampleSteam(steam, v);
            }

            // roll message window
            v.AttributedUpBytes = v.AttributedDownBytes = 0;
            for (int i = 0; i < 256; i++)
            {
                v.AttributedDownBytes += _bytes[0][i];
                v.AttributedUpBytes += _bytes[1][i];
            }

            if (v.Status != _lastStatus)
            {
                Exporter.Event("net", $"\"status\":\"{NetView.StatusNames[v.Status]}\",\"role\":\"{NetView.RoleNames[v.Role]}\",\"transport\":\"{NetView.TransportNames[v.Transport]}\"");
                _lastStatus = v.Status;
            }
        }

        private static void SampleSteam(TransportSteamworks steam, NetView v)
        {
            if (Net.IsClient)
            {
                var st = steam.client_status;
                Accumulate(ref st, v);
                v.LocalPingMs = st.m_nPing;
                return;
            }
            if (_connMapping == null || _connStatus == null) return;
            if (!(_connMapping.GetValue(steam) is IDictionary map)) return;
            ulong self = 0;
            try { self = KSteam.GetLocalUserSteamID().m_SteamID; } catch { }
            v.PendingReliable = v.PendingUnreliable = 0;
            v.QueueTimeMs = 0;
            int n = 0;
            foreach (DictionaryEntry e in map)
            {
                if (e.Key is ulong id && id == self) continue;
                if (!(_connStatus.GetValue(e.Value) is SteamNetConnectionRealTimeStatus_t st)) continue;
                Accumulate(ref st, v);
                n++;
            }
            if (n > 0) v.QueueTimeMs /= n;
        }

        private static void Accumulate(ref SteamNetConnectionRealTimeStatus_t st, NetView v)
        {
            v.UpBps += st.m_flOutBytesPerSec;
            v.DownBps += st.m_flInBytesPerSec;
            v.UpPps += st.m_flOutPacketsPerSec;
            v.DownPps += st.m_flInPacketsPerSec;
            v.PendingReliable = Math.Max(0, v.PendingReliable) + st.m_cbPendingReliable;
            v.PendingUnreliable = Math.Max(0, v.PendingUnreliable) + st.m_cbPendingUnreliable;
            v.QueueTimeMs = Math.Max(0, v.QueueTimeMs) + st.m_usecQueueTime.m_SteamNetworkingMicroseconds / 1000f;
        }

        // Record layout: see tools/cuprof.py NET_HEADER
        private static void Encode(double now, int frame, float interval)
        {
            var v = View;
            var w = _w;
            w.Reset();
            w.U32(0);
            w.F64(now);
            w.U32((uint)frame);
            w.F32(interval);
            w.U8(v.Status);
            w.U8(v.Role);
            w.U8(v.Transport);
            w.U8(RecordWriter.Sat8(v.Players));
            w.U16(v.ServerTick);
            w.U8(v.Quality);
            w.U8(0);
            w.F32(v.LocalPingMs);
            w.F32(v.AvgPeerPingMs);
            w.F32(v.MaxPeerPingMs);
            w.F32(v.UpBps);
            w.F32(v.DownBps);
            w.F32(v.UpPps);
            w.F32(v.DownPps);
            w.F32(v.LossPct);
            w.I32(v.PendingReliable);
            w.I32(v.PendingUnreliable);
            w.F32(v.QueueTimeMs);
            int countPos = w.Pos;
            w.U16(0);
            int entries = 0;
            for (int dir = 0; dir < 3; dir++)
            {
                var c = _count[dir]; var b = _bytes[dir]; var t = _ticks[dir];
                for (int id = 0; id < 256; id++)
                {
                    NetHook.LastCount[dir][id] = c[id];
                    NetHook.LastBytes[dir][id] = b[id];
                    if (c[id] == 0) continue;
                    NetHook.TotalCount[dir][id] += c[id];
                    NetHook.TotalBytes[dir][id] += b[id];
                    NetHook.TotalTicks[dir][id] += t[id];
                    w.U8((byte)id);
                    w.U8((byte)dir);
                    w.U32((uint)c[id]);
                    w.U32((uint)Math.Min(uint.MaxValue, b[id]));
                    w.F32((float)(t[id] * Sections.TicksToMs));
                    entries++;
                    c[id] = 0; b[id] = 0; t[id] = 0;
                }
            }
            unsafe { fixed (byte* p = &w.Buf[countPos]) *(ushort*)p = (ushort)entries; }
            w.PatchU32(0, (uint)w.Pos);
            NetHook.Ring.Append(w.Buf, w.Pos, now);
            Exporter.OnNetRecord(w.Buf, w.Pos);
        }

    }
}

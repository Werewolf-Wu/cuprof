using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using BepInEx;
using CuProf.Core;
using UnityEngine;

namespace CuProf
{
    /// <summary>
    /// Owns the writer thread and all export paths: dump-last-N-seconds, streaming recording, spike snapshots.
    /// The main thread only copies bytes; files are created, compressed and written on the writer thread.
    /// </summary>
    public static class Exporter
    {
        public const ushort FormatVersion = 2; // v2: u32 section call counts
        private const int ChunkSize = 256 * 1024;

        private static Thread _thread;
        private static readonly BlockingCollection<Action> _jobs = new BlockingCollection<Action>();
        private static readonly ConcurrentBag<byte[]> _pool = new ConcurrentBag<byte[]>();

        // events ring (time, json line)
        private static readonly Queue<(double t, string line)> _events = new Queue<(double, string)>();

        // live recording
        private static Session _rec;
        private static byte[] _recFrames, _recNet;
        private static int _recFramesLen, _recNetLen;
        private static int _recCallbackCount;
        private static double _recStart;
        public static bool Recording => _rec != null;
        public static double RecordingSeconds => Recording ? FrameRecorder.Now - _recStart : 0;

        // spike state
        private static bool _spikePending;
        private static double _spikeTime, _spikeStart, _cooldownUntil, _ignoreUntil;
        private static int _spikeCount;
        private static float _spikeMs;
        private static uint _spikeFrame;

        public static string LastExportPath = "";
        public static double LastExportTime = -100;
        public static Func<string> RoleProvider = () => "sp";

        public static string OutputRoot
        {
            get
            {
                string dir = CuConfig.OutputDir.Value;
                return string.IsNullOrWhiteSpace(dir) ? Path.Combine(Paths.BepInExRootPath, "CuProf") : dir;
            }
        }

        public static void Start()
        {
            _thread = new Thread(WriterLoop) { IsBackground = true, Name = "CuProf writer" };
            _thread.Start();
        }

        public static void Shutdown()
        {
            try
            {
                if (Recording) StopRecording("quit");
                _jobs.CompleteAdding();
                _thread?.Join(5000);
            }
            catch { }
        }

        private static void WriterLoop()
        {
            foreach (var job in _jobs.GetConsumingEnumerable())
            {
                try { job(); }
                catch (Exception e) { Plugin.Log.LogError("CuProf writer: " + e); }
            }
        }

        private static byte[] Rent() => _pool.TryTake(out var b) ? b : new byte[ChunkSize];

        // ------------------------------------------------------------ events

        /// <summary>Adds an event line. <paramref name="jsonFields"/> are extra JSON members without braces.</summary>
        public static void Event(string type, string jsonFields = null) =>
            EventAt(FrameRecorder.Now, (uint)Time.frameCount, type, jsonFields);

        private static void EventAt(double t, uint frame, string type, string jsonFields)
        {
            string line = EventLine(t, frame, type, jsonFields);
            _events.Enqueue((t, line));
            double keep = t - Math.Max(30, CuConfig.BufferSeconds.Value) - 60;
            while (_events.Count > 0 && (_events.Peek().t < keep || _events.Count > 20000)) _events.Dequeue();
            RecordEvent(line);
        }

        private static string EventLine(double t, uint frame, string type, string fields) =>
            "{\"t\":" + t.ToString("R", CultureInfo.InvariantCulture) +
            ",\"frame\":" + frame.ToString(CultureInfo.InvariantCulture) +
            ",\"type\":\"" + type + "\"" + (string.IsNullOrEmpty(fields) ? "" : "," + fields) + "}";

        private static void RecordEvent(string line)
        {
            if (_rec != null)
            {
                var s = _rec;
                _jobs.Add(() => s.WriteEvent(line));
            }
        }

        public static void OnSceneLoaded(string scene)
        {
            _ignoreUntil = FrameRecorder.Now + CuConfig.SpikeIgnoreAfterSceneLoadSeconds.Value;
            FrameStats.Flags |= FrameStats.FlagSceneLoad;
            Event("scene", "\"name\":\"" + Json.Escape(scene) + "\"");
        }

        // ------------------------------------------------------------ per-frame hooks

        public static void OnFrameRecord(byte[] buf, int len)
        {
            if (_rec == null) return;
            // Queue the new section names before any chunk can contain their callback IDs.
            if (_recCallbackCount != Sections.CallbackIds.Count) PeriodicManifest();
            if (_recFramesLen + len > ChunkSize) FlushFrames();
            if (len > ChunkSize)
            {
                var big = new byte[len];
                Buffer.BlockCopy(buf, 0, big, 0, len);
                var s = _rec;
                _jobs.Add(() => s.WriteFrames(big, big.Length, false));
                return;
            }
            Buffer.BlockCopy(buf, 0, _recFrames, _recFramesLen, len);
            _recFramesLen += len;
        }

        public static void OnNetRecord(byte[] buf, int len)
        {
            if (_rec == null || len > ChunkSize) return;
            if (_recNetLen + len > ChunkSize) FlushNet();
            Buffer.BlockCopy(buf, 0, _recNet, _recNetLen, len);
            _recNetLen += len;
        }

        private static void FlushFrames()
        {
            if (_rec == null || _recFramesLen == 0) return;
            var s = _rec; var chunk = _recFrames; int len = _recFramesLen;
            _jobs.Add(() => { s.WriteFrames(chunk, len, true); _pool.Add(chunk); });
            _recFrames = Rent(); _recFramesLen = 0;
        }

        private static void FlushNet()
        {
            if (_rec == null || _recNetLen == 0) return;
            var s = _rec; var chunk = _recNet; int len = _recNetLen;
            _jobs.Add(() => { s.WriteNet(chunk, len, true); _pool.Add(chunk); });
            _recNet = Rent(); _recNetLen = 0;
        }

        /// <summary>Called after each committed frame: spike detection and delayed spike dumps.</summary>
        public static void AfterFrame(double now, float frameMs) =>
            AfterFrame(now, (uint)Time.frameCount, frameMs, frameMs >= CuConfig.SpikeThresholdMs.Value);

        internal static void AfterFrame(double now, uint frame, float frameMs, bool isSpike)
        {
            if (isSpike && Recording) RecordEvent(SpikeEvent(now, frame, frameMs));

            if (_spikePending && now >= _spikeTime + CuConfig.SpikePostSeconds.Value)
            {
                _spikePending = false;
                // Anchor the pre-window at the spike frame's start: a 60 s frame must not swallow the history before it.
                double seconds = CuConfig.SpikePreSeconds.Value + (now - _spikeStart);
                Dump(seconds, "spike", $"\"spikeMs\":{frameMsJson(_spikeMs)},\"spikeTime\":{_spikeTime.ToString("R", CultureInfo.InvariantCulture)}" +
                                       $",\"spikeStart\":{_spikeStart.ToString("R", CultureInfo.InvariantCulture)}" +
                                       $",\"spikeFrame\":{_spikeFrame.ToString(CultureInfo.InvariantCulture)}");
            }

            if (!isSpike || !CuConfig.SpikeAutoDump.Value || _spikePending) return;
            if (now < _cooldownUntil || now < _ignoreUntil || _spikeCount >= CuConfig.SpikeMaxPerRun.Value) return;
            _spikePending = true;
            _spikeTime = now;
            _spikeStart = now - frameMs / 1000.0;
            _spikeMs = frameMs;
            _spikeFrame = frame;
            _spikeCount++;
            _cooldownUntil = now + CuConfig.SpikeCooldownSeconds.Value;
        }

        private static string frameMsJson(float ms) => ms.ToString("0.###", CultureInfo.InvariantCulture);

        private static string SpikeEvent(double time, uint frame, float ms) =>
            EventLine(time, frame, "spike", "\"ms\":" + frameMsJson(ms));

        // ------------------------------------------------------------ public commands

        public static string Dump(double seconds, string reason, string extraManifest = null)
        {
            double now = FrameRecorder.Now;
            double since = now - Math.Max(1, seconds);
            var frames = FrameRecorder.Ring.CopySince(since, out int frameCount);
            byte[] net = Probes.NetHook.Ring == null ? Array.Empty<byte>() : Probes.NetHook.Ring.CopySince(since, out _);
            var events = new List<(double t, string line)>();
            foreach (var e in _events) if (e.t >= since) events.Add(e);

            string dir = NewSessionDir(reason);
            string manifest = Manifest.Build(reason, since, now, frameCount, extraManifest);
            bool gz = CuConfig.Compress.Value;
            _jobs.Add(() =>
            {
                var s = new Session(dir, gz);
                s.WriteFrames(frames, frames.Length, false);
                s.WriteNet(net, net.Length, false);
                WriteSnapshotEvents(s, events, frames);
                s.WriteManifest(manifest);
                s.Close();
                Plugin.Log.LogInfo($"CuProf: wrote {reason} ({frameCount} frames, {frames.Length / 1024} KiB raw) to {dir}");
            });
            LastExportPath = dir;
            LastExportTime = now;
            return dir;
        }

        private static void WriteSnapshotEvents(Session session, List<(double t, string line)> events, byte[] frames)
        {
            // Spike events follow the lifetime of their frame, not the independently capped marker queue.
            int nextEvent = 0;
            for (int offset = 0; offset < frames.Length; offset += (int)BitConverter.ToUInt32(frames, offset))
            {
                if ((frames[offset + FrameRecorder.FrameFlagsOffset] & FrameStats.FlagSpike) == 0) continue;
                double time = BitConverter.ToDouble(frames, offset + FrameRecorder.FrameTimeOffset);
                while (nextEvent < events.Count && events[nextEvent].t <= time)
                    session.WriteEvent(events[nextEvent++].line);
                uint frame = BitConverter.ToUInt32(frames, offset + FrameRecorder.FrameNumberOffset);
                float ms = BitConverter.ToSingle(frames, offset + FrameRecorder.FrameMsOffset);
                session.WriteEvent(SpikeEvent(time, frame, ms));
            }
            while (nextEvent < events.Count) session.WriteEvent(events[nextEvent++].line);
        }

        public static string StartRecording()
        {
            if (Recording) return _rec.Dir;
            string dir = NewSessionDir("rec");
            var s = new Session(dir, CuConfig.Compress.Value, deferOpen: true);
            _jobs.Add(s.Open);
            _rec = s;
            _recStart = FrameRecorder.Now;
            _recFrames = Rent(); _recNet = Rent();
            _recFramesLen = _recNetLen = 0;
            _recCallbackCount = Sections.CallbackIds.Count;
            string initial = Manifest.Build("rec", _recStart, _recStart, 0, null);
            _jobs.Add(() => s.WriteManifest(initial));
            Event("rec_start");
            return dir;
        }

        public static string StopRecording(string why = "stop")
        {
            if (!Recording) return null;
            Event("rec_stop", "\"why\":\"" + why + "\"");
            FlushFrames();
            FlushNet();
            var s = _rec;
            double now = FrameRecorder.Now;
            string manifest = Manifest.Build("rec", _recStart, now, -1, null);
            _jobs.Add(() => { s.WriteManifest(manifest); s.Close(); Plugin.Log.LogInfo("CuProf: recording saved to " + s.Dir); });
            _rec = null;
            LastExportPath = s.Dir;
            LastExportTime = now;
            return s.Dir;
        }

        /// <summary>While recording, refresh the manifest periodically so a crash still leaves a readable session.</summary>
        public static void PeriodicManifest()
        {
            if (!Recording) return;
            var s = _rec;
            string manifest = Manifest.Build("rec", _recStart, FrameRecorder.Now, -1, null);
            FlushFrames();
            FlushNet();
            _jobs.Add(() => { s.WriteManifest(manifest); s.Flush(); });
            _recCallbackCount = Sections.CallbackIds.Count;
        }

        private static string NewSessionDir(string reason)
        {
            string name = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "_" + RoleProvider() + "_" + reason;
            string dir = Path.Combine(OutputRoot, name);
            int i = 1;
            while (Directory.Exists(dir)) dir = Path.Combine(OutputRoot, name + "_" + i++);
            return dir;
        }

        // ------------------------------------------------------------ session files

        private sealed class Session
        {
            public readonly string Dir;
            private readonly bool _gz;
            private Stream _frames, _net;
            private StreamWriter _events;
            private bool _open;

            public Session(string dir, bool gz, bool deferOpen = false)
            {
                Dir = dir;
                _gz = gz;
                if (!deferOpen) Open();
            }

            public void Open()
            {
                if (_open) return;
                Directory.CreateDirectory(Dir);
                _frames = OpenBin("frames.bin", 1);
                _net = OpenBin("net.bin", 2);
                _events = new StreamWriter(new FileStream(Path.Combine(Dir, "events.jsonl"), FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
                _open = true;
            }

            private Stream OpenBin(string name, ushort kind)
            {
                Stream fs = new FileStream(Path.Combine(Dir, name + (_gz ? ".gz" : "")), FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
                if (_gz) fs = new GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest);
                // header: "CUPF" u16 version u16 kind
                fs.Write(new byte[] { (byte)'C', (byte)'U', (byte)'P', (byte)'F', (byte)FormatVersion, (byte)(FormatVersion >> 8), (byte)kind, (byte)(kind >> 8) }, 0, 8);
                return fs;
            }

            public void WriteFrames(byte[] b, int len, bool pooled) { Open(); if (len > 0) _frames.Write(b, 0, len); }
            public void WriteNet(byte[] b, int len, bool pooled) { Open(); if (len > 0) _net.Write(b, 0, len); }
            public void WriteEvent(string line) { Open(); _events.WriteLine(line); }

            public void WriteManifest(string json)
            {
                Open();
                string path = Path.Combine(Dir, "manifest.json");
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }

            public void Flush()
            {
                if (!_open) return;
                _frames.Flush(); _net.Flush(); _events.Flush();
            }

            public void Close()
            {
                if (!_open) return;
                _frames.Dispose(); _net.Dispose(); _events.Dispose();
                _open = false;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using CuProf.Core;
using CuProf.Probes;
using UnityEngine;

namespace CuProf
{
    internal static class Json
    {
        public static string Escape(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        public static string Str(string s) => "\"" + Escape(s) + "\"";
        public static string Num(double d) => double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>Builds manifest.json (main thread, because it reads Unity APIs).</summary>
    internal static class Manifest
    {
        // Must match the encoder in FrameRecorder.EndFrame and TogetherProbe.Encode.
        public static readonly string[] FrameColumns =
        {
            "frame:u32", "time:f64", "frameMs:f32", "cpuMainMs:f32", "gpuMs:f32", "timeScale:f32",
            "monoUsedBytes:i64", "gcReservedBytes:i64", "gcAllocFrameBytes:i64",
            "gc0:u8", "gc1:u8", "gc2:u8", "fixedSteps:u8", "flags:u8", "reserved:u8",
            "entities:i32", "visibleChunks:i32", "drawCalls:i32", "batches:i32", "setPass:i32", "vertices:i32",
        };

        public static readonly string[] NetColumns =
        {
            "time:f64", "frame:u32", "intervalSec:f32", "status:u8", "role:u8", "transport:u8", "players:u8",
            "serverTick:u16", "quality:u8", "reserved:u8", "localPingMs:f32", "avgPeerPingMs:f32", "maxPeerPingMs:f32",
            "upBytesPerSec:f32", "downBytesPerSec:f32", "upPacketsPerSec:f32", "downPacketsPerSec:f32", "packetLossPct:f32",
            "pendingReliable:i32", "pendingUnreliable:i32", "queueTimeMs:f32",
        };

        public static string Build(string reason, double from, double to, int frames, string extra)
        {
            var sb = new StringBuilder(16 * 1024);
            sb.Append("{\n");
            Kv(sb, "format", Json.Str("cuprof"));
            Kv(sb, "formatVersion", Exporter.FormatVersion.ToString());
            Kv(sb, "reason", Json.Str(reason));
            Kv(sb, "createdUtc", Json.Str(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)));
            Kv(sb, "fromTime", Json.Num(from));
            Kv(sb, "toTime", Json.Num(to));
            if (frames >= 0) Kv(sb, "frames", frames.ToString());
            Kv(sb, "compressed", CuConfig.Compress.Value ? "true" : "false");
            Kv(sb, "cuprofVersion", Json.Str(Plugin.Version));
            Kv(sb, "gameVersion", Json.Str(Application.version));
            Kv(sb, "unityVersion", Json.Str(Application.unityVersion));
            Kv(sb, "scene", Json.Str(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name));
            Kv(sb, "together", NetHook.Present
                ? "{\"present\":true,\"version\":" + Json.Str(NetHook.Version) +
                  ",\"status\":" + Json.Str(NetView.StatusNames[NetHook.View.Status]) +
                  ",\"role\":" + Json.Str(NetView.RoleNames[NetHook.View.Role]) +
                  ",\"transport\":" + Json.Str(NetView.TransportNames[NetHook.View.Transport]) + "}"
                : "{\"present\":false}");
            Kv(sb, "system", "{" +
                "\"os\":" + Json.Str(SystemInfo.operatingSystem) +
                ",\"cpu\":" + Json.Str(SystemInfo.processorType) +
                ",\"cpuCores\":" + SystemInfo.processorCount +
                ",\"ramMb\":" + SystemInfo.systemMemorySize +
                ",\"gpu\":" + Json.Str(SystemInfo.graphicsDeviceName) +
                ",\"gpuApi\":" + Json.Str(SystemInfo.graphicsDeviceType.ToString()) +
                ",\"vramMb\":" + SystemInfo.graphicsMemorySize +
                ",\"screen\":" + Json.Str(Screen.width + "x" + Screen.height + "@" + Screen.currentResolution.refreshRateRatio.value.ToString("0.##", CultureInfo.InvariantCulture)) +
                ",\"vSync\":" + QualitySettings.vSyncCount +
                ",\"targetFrameRate\":" + Application.targetFrameRate + "}");
            Kv(sb, "frameColumns", StrArray(FrameColumns));
            Kv(sb, "netColumns", StrArray(NetColumns));
            Kv(sb, "messageDirections", StrArray(NetHook.DirNames));
            Kv(sb, "frameFlags", "{\"spike\":1,\"recording\":2,\"sceneLoad\":4}");
            Kv(sb, "netStatus", StrArray(NetView.StatusNames));
            Kv(sb, "netRole", StrArray(NetView.RoleNames));
            Kv(sb, "netTransport", StrArray(NetView.TransportNames));
            Kv(sb, "sections", StrArray(Sections.SnapshotNames()));
            if (CuConfig.DiagnosticsRequested)
                Kv(sb, "frameDiagnostics", "{\"version\":1,\"tickFrequency\":" + System.Diagnostics.Stopwatch.Frequency +
                    ",\"phaseNames\":" + StrArray(EngineStages.PhaseNames, preserveNull: true) +
                    ",\"processId\":" + NativeId(WindowsTiming.ProcessId) +
                    ",\"mainThreadId\":" + NativeId(WindowsTiming.MainThreadId) +
                    ",\"frameBreakdown\":" + Bool(EngineStages.Breakdown != null) +
                    ",\"mainThreadCpuTimes\":" + Bool(WindowsTiming.CpuEnabled) +
                    ",\"etwSpikeMarkers\":" + Bool(WindowsTiming.EtwEnabled) +
                    ",\"modCallbacks\":" + Bool(Sections.CallbackIds.Count != 0) + "}");

            var msg = new StringBuilder("{");
            bool first = true;
            for (int i = 0; i < 256; i++)
            {
                if (NetHook.MsgNames[i] == null) continue;
                if (!first) msg.Append(',');
                first = false;
                msg.Append('"').Append(i).Append("\":").Append(Json.Str(NetHook.MsgNames[i]));
            }
            Kv(sb, "messageNames", msg.Append('}').ToString());

            var cfg = new StringBuilder("{");
            first = true;
            foreach (var kv in Plugin.Instance.Config)
            {
                if (!first) cfg.Append(',');
                first = false;
                cfg.Append(Json.Str(kv.Key.Section + "." + kv.Key.Key)).Append(':').Append(Json.Str(kv.Value.BoxedValue?.ToString()));
            }
            Kv(sb, "config", cfg.Append('}').ToString());
            if (!string.IsNullOrEmpty(extra)) Kv(sb, "trigger", "{" + extra + "}");
            Kv(sb, "files", "{\"frames\":\"frames.bin" + (CuConfig.Compress.Value ? ".gz" : "") + "\",\"net\":\"net.bin" + (CuConfig.Compress.Value ? ".gz" : "") + "\",\"events\":\"events.jsonl\"}", last: true);
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string Bool(bool value) => value ? "true" : "false";
        private static string NativeId(uint? id) => id?.ToString(CultureInfo.InvariantCulture) ?? "null";

        private static void Kv(StringBuilder sb, string k, string rawValue, bool last = false)
        {
            sb.Append("  \"").Append(k).Append("\": ").Append(rawValue).Append(last ? "\n" : ",\n");
        }

        private static string StrArray(IEnumerable<string> items, bool preserveNull = false)
        {
            var sb = new StringBuilder("[");
            bool first = true;
            foreach (var s in items)
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append(preserveNull && s == null ? "null" : Json.Str(s));
            }
            return sb.Append(']').ToString();
        }
    }
}

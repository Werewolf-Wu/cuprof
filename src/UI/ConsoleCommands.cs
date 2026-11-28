using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using CuProf.Core;
using CuProf.Probes;
using HarmonyLib;
using UnityEngine;

namespace CuProf.UI
{
    /// <summary>Shared queries used by the HUD and the console.</summary>
    internal static class Commands
    {
        public static void TopSections(List<int> result, int n, bool excludeEngine)
        {
            result.Clear();
            int count = Sections.Count;
            var ema = FrameRecorder.EmaMs;
            for (int id = 0; id < count && id < ema.Length; id++)
            {
                if (ema[id] < 0.005f) continue;
                if (excludeEngine && (Sections.Name(id).StartsWith("Engine/", StringComparison.Ordinal) || Sections.Name(id).StartsWith("Loop/", StringComparison.Ordinal))) continue;
                int pos = result.Count;
                while (pos > 0 && ema[result[pos - 1]] < ema[id]) pos--;
                if (pos >= n) continue;
                result.Insert(pos, id);
                if (result.Count > n) result.RemoveAt(n);
            }
        }
    }

    internal static class ConsoleCommands
    {
        private static bool _registered;

        private const string Help =
            "cuprof help | hud | top [n] [filter] | engine | loop | census | net | msgs [n] | logs | targets [all] | time <Type:Method>[;...] | dump [seconds] | rec start|stop | reset | open";

        public static void Install(Harmony h)
        {
            var start = AccessTools.Method(typeof(ConsoleScript), "Start");
            if (start == null)
            {
                Plugin.Log.LogWarning("ConsoleScript.Start not found; console command disabled.");
                return;
            }
            h.Patch(start, postfix: new HarmonyMethod(typeof(ConsoleCommands), nameof(Register)) { priority = Priority.Low });
        }

        private static void Register()
        {
            if (_registered) return;
            _registered = true;
            if (ConsoleScript.SearchExact("cuprof") != null) return;
            var autofill = new Dictionary<int, List<string>>
            {
                { 0, new List<string> { "help", "hud", "top", "engine", "loop", "census", "net", "msgs", "logs", "targets", "time", "dump", "rec", "reset", "open" } },
                { 1, new List<string> { "start", "stop" } },
            };
            ConsoleScript.Commands.Add(new Command("cuprof", "CuProf profiler. " + Help, new Command.Action(Dispatch), autofill,
                ("string sub", "help|hud|top|engine|loop|census|net|msgs|logs|targets|time|dump|rec|reset|open")));
            Plugin.Log.LogInfo("Console command 'cuprof' registered.");
        }

        [ThreadStatic] private static StringBuilder _capture;

        private static void Out(string s)
        {
            if (_capture != null) { _capture.AppendLine(s); return; }
            Debug.Log(s);
        }

        /// <summary>Runs a cuprof sub-command (e.g. "top 20") and returns its output instead of printing it.</summary>
        public static string Execute(string line)
        {
            var parts = new List<string> { "cuprof" };
            parts.AddRange(CuConfig.SplitList(line, ' '));
            _capture = new StringBuilder();
            try { Dispatch(parts.ToArray()); return _capture.ToString().TrimEnd(); }
            finally { _capture = null; }
        }

        private static int IntArg(string[] a, int i, int def) =>
            a.Length > i && int.TryParse(a[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;

        private static void Dispatch(string[] args)
        {
            string sub = args.Length >= 2 ? args[1].ToLowerInvariant() : "help";
            try
            {
                switch (sub)
                {
                    case "hud": Hud.Visible = !Hud.Visible; Out("CuProf HUD " + (Hud.Visible ? "on" : "off")); break;
                    case "top": Top(IntArg(args, 2, 20), args.Length > 3 ? args[3] : (args.Length > 2 && !char.IsDigit(args[2][0]) ? args[2] : null)); break;
                    case "engine": Top(40, "Engine/"); break;
                    case "loop":
                        if (EngineStages.DetailCount == 0) Out("CuProf: per-subsystem markers are off (set Probes.EngineStagesDetail = true and restart).");
                        else Top(IntArg(args, 2, 30), "Loop/");
                        break;
                    case "time": Time(args); break;
                    case "census": Census(); break;
                    case "net": Net(); break;
                    case "msgs": Msgs(IntArg(args, 2, 15)); break;
                    case "logs": Top(30, "Log/"); Out($"background-thread log lines: {LogProbe.BackgroundLines}, {LogProbe.BackgroundTicks * Sections.TicksToMs:0.0} ms total"); break;
                    case "targets": Targets(args.Length > 2 && args[2].ToLowerInvariant() == "all"); break;
                    case "dump":
                        Out("CuProf dump → " + Exporter.Dump(IntArg(args, 2, (int)CuConfig.DumpSeconds.Value), "dump"));
                        break;
                    case "rec":
                        string what = args.Length > 2 ? args[2].ToLowerInvariant() : (Exporter.Recording ? "stop" : "start");
                        Out(what == "stop" ? "CuProf recording stopped → " + (Exporter.StopRecording() ?? "(not recording)")
                                           : "CuProf recording → " + Exporter.StartRecording());
                        break;
                    case "reset":
                        Array.Clear(FrameRecorder.EmaMs, 0, FrameRecorder.EmaMs.Length);
                        Array.Clear(FrameRecorder.EmaCalls, 0, FrameRecorder.EmaCalls.Length);
                        NetHook.ResetTotals();
                        Out("CuProf averages reset.");
                        break;
                    case "open":
                        System.IO.Directory.CreateDirectory(Exporter.OutputRoot);
                        Application.OpenURL("file:///" + Exporter.OutputRoot.Replace('\\', '/'));
                        break;
                    default: Out(Help); break;
                }
            }
            catch (Exception e) { Out("<color=#FF7C7C>cuprof " + sub + " failed: " + e.Message + "</color>"); }
        }

        private static void Top(int n, string filter)
        {
            var ids = new List<int>();
            var ema = FrameRecorder.EmaMs;
            for (int id = 0; id < Sections.Count && id < ema.Length; id++)
            {
                string name = Sections.Name(id);
                if (filter != null && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (ema[id] <= 0 && FrameRecorder.EmaCalls[id] <= 0) continue;
                ids.Add(id);
            }
            ids.Sort((a, b) => ema[b].CompareTo(ema[a]));
            var sb = new StringBuilder();
            sb.AppendLine($"<b>CuProf top {Math.Min(n, ids.Count)}</b>{(filter != null ? " [" + filter + "]" : "")}  (ms/frame smoothed, calls/frame)");
            foreach (int id in ids.Take(n))
                sb.AppendLine($"  {ema[id],7:0.000} ms  {FrameRecorder.EmaCalls[id],7:0.0}×  {Sections.Name(id)}");
            Out(sb.ToString().TrimEnd());
        }

        private static void Census()
        {
            EntityCensus.Scan();
            var sb = new StringBuilder("<b>CuProf census</b>  (active=Update calls/frame, render=OnWillRenderObject calls/frame, total=FindObjectsOfType)\n");
            foreach (var e in EntityCensus.Entries)
                sb.AppendLine($"  {e.Name,-24} active {EntityCensus.Active(e),5}  render {EntityCensus.Rendered(e),5}  total {e.ScanCount,5}  {EntityCensus.EmaMs(e):0.000} ms");
            Out(sb.ToString().TrimEnd());
        }

        private static void Net()
        {
            if (!NetHook.Present) { Out("CuProf: Casualties Together not installed."); return; }
            var v = NetHook.View;
            var sb = new StringBuilder();
            sb.AppendLine($"<b>CuProf net</b>  Together {NetHook.Version}: {NetView.StatusNames[v.Status]}, {NetView.RoleNames[v.Role]} [{NetView.TransportNames[v.Transport]}], {v.Players} players, server tick {v.ServerTick}");
            sb.AppendLine($"  local ping {v.LocalPingMs:0} ms  quality {v.Quality}  peers avg {v.AvgPeerPingMs:0} / max {v.MaxPeerPingMs:0} ms");
            sb.AppendLine($"  transport up {v.UpBps / 1024f:0.0} KB/s ({v.UpPps:0} pkt/s)  down {v.DownBps / 1024f:0.0} KB/s ({v.DownPps:0} pkt/s)  loss {v.LossPct:0.#}%");
            if (v.PendingReliable >= 0) sb.AppendLine($"  steam pending reliable {v.PendingReliable} B  unreliable {v.PendingUnreliable} B  queue {v.QueueTimeMs:0.0} ms");
            sb.AppendLine($"  attributed by message type: up {v.AttributedUpBytes / 1024f:0.0} KB  down {v.AttributedDownBytes / 1024f:0.0} KB (last second, payload only)");
            foreach (var line in NetHook.Report) if (!line.StartsWith("ok ")) sb.AppendLine("  " + line);
            Out(sb.ToString().TrimEnd());
        }

        private static void Msgs(int n)
        {
            if (!NetHook.Present) { Out("CuProf: Casualties Together not installed."); return; }
            var sb = new StringBuilder("<b>CuProf messages since start/reset</b>\n");
            string[] dirName = NetHook.DirNames;
            foreach (int dir in new[] { 1, 0, 2 })
            {
                var ids = Enumerable.Range(0, 256).Where(i => NetHook.TotalCount[dir][i] > 0)
                    .OrderByDescending(i => NetHook.TotalBytes[dir][i]).Take(n).ToList();
                sb.AppendLine($" {dirName[dir]}:");
                foreach (int id in ids)
                {
                    long c = NetHook.TotalCount[dir][id];
                    sb.Append($"  {NetHook.MsgName(id),-36} {c,9}×  {NetHook.TotalBytes[dir][id] / 1024.0,10:0.0} KB");
                    if (dir != 1) sb.Append($"  handler {NetHook.TotalTicks[dir][id] * Sections.TicksToMs:0.0} ms ({NetHook.TotalTicks[dir][id] * Sections.TicksToMs * 1000.0 / c:0.0} µs/msg)");
                    sb.AppendLine();
                }
            }
            Out(sb.ToString().TrimEnd());
        }

        /// <summary>cuprof time Type:Method[;Type:Method] - patch now (all overloads + iterator MoveNext).</summary>
        private static void Time(string[] args)
        {
            if (args.Length < 3) { Out("usage: cuprof time Namespace.Type:Method[;Type:Method]  (e.g. UnityEngine.Graphics:Blit)"); return; }
            string spec = string.Join("", args, 2, args.Length - 2);
            var sb = new StringBuilder();
            foreach (var entry in CuConfig.SplitList(spec, ';'))
                sb.AppendLine("  " + ExtraTargets.Add(entry, out _));
            sb.Append("  note: callers JIT-compiled before patching may have inlined tiny methods; put those in ExtraTargets and restart.");
            Out("<b>CuProf time</b>\n" + sb);
        }

        private static void Targets(bool all)
        {
            var sb = new StringBuilder($"<b>CuProf</b> {TimingPatcher.PatchedCount} timed methods, {Sections.Count} sections, ModProfiler {ModProfiler.Methods} methods / {ModProfiler.Plugins} plugins\n");
            sb.AppendLine($"  engine stages: {string.Join(", ", EngineStages.Installed)}");
            if (EngineStages.Missing.Count > 0) sb.AppendLine($"  missing stages: {string.Join(", ", EngineStages.Missing)}");
            sb.AppendLine($"  counters: {FrameRecorder.CounterAvailability()}");
            if (EngineStages.DetailCount > 0) sb.AppendLine($"  PlayerLoop subsystems timed: {EngineStages.DetailCount} (cuprof loop)");
            foreach (var r in ExtraTargets.Results) sb.AppendLine("  extra: " + r);
            foreach (var d in TimingPatcher.PatchedDescriptions)
                if (all || d.StartsWith("Extra/", StringComparison.Ordinal)) sb.AppendLine("  timed: " + d);
            foreach (var f in TimingPatcher.Failures) sb.AppendLine("  not timed: " + f);
            Out(sb.ToString().TrimEnd());
        }
    }
}

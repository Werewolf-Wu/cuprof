using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace CuProf
{
    internal static class CuConfig
    {
        // HUD
        public static ConfigEntry<bool> HudVisibleOnStart;
        public static ConfigEntry<KeyCode> ToggleHudKey;
        public static ConfigEntry<float> HudScale;
        public static ConfigEntry<int> HudAnchor;
        public static ConfigEntry<float> HudRefreshSeconds;
        public static ConfigEntry<int> HudTopSections;
        public static ConfigEntry<bool> HudShowEngine;
        public static ConfigEntry<bool> HudShowCensus;
        public static ConfigEntry<bool> HudShowNet;

        // Probes
        public static ConfigEntry<bool> GameHotspots;
        public static ConfigEntry<string> CensusTypes;
        public static ConfigEntry<float> CensusScanSeconds;
        public static ConfigEntry<string> ExtraTargets;
        public static ConfigEntry<bool> ModProfiler;
        public static ConfigEntry<bool> ModProfilerPerType;
        public static ConfigEntry<string> ModCallbackTargets;
        public static ConfigEntry<bool> LogProbe;
        public static ConfigEntry<bool> EngineStages;
        public static ConfigEntry<bool> EngineStagesDetail;
        public static ConfigEntry<bool> FrameBreakdown;
        public static ConfigEntry<bool> MainThreadCpuTimes;
        public static ConfigEntry<bool> EtwSpikeMarkers;
        internal static bool DiagnosticsRequested { get; private set; }
        public static ConfigEntry<bool> RenderCounters;
        public static ConfigEntry<bool> Together;

        // Recording / export
        public static ConfigEntry<string> OutputDir;
        public static ConfigEntry<float> BufferSeconds;
        public static ConfigEntry<int> RingMegabytes;
        public static ConfigEntry<bool> Compress;
        public static ConfigEntry<KeyCode> DumpKey;
        public static ConfigEntry<KeyCode> RecordKey;
        public static ConfigEntry<float> DumpSeconds;

        // Spike auto-snapshot
        public static ConfigEntry<bool> SpikeAutoDump;
        public static ConfigEntry<float> SpikeThresholdMs;
        public static ConfigEntry<float> SpikePreSeconds;
        public static ConfigEntry<float> SpikePostSeconds;
        public static ConfigEntry<float> SpikeCooldownSeconds;
        public static ConfigEntry<int> SpikeMaxPerRun;
        public static ConfigEntry<float> SpikeIgnoreAfterSceneLoadSeconds;

        public const string DefaultCensus =
            "SpiderHandler,CrystalEnemy,LaserDroneScript,GuardScript,TurretScript,CeilingTurret,ElderThornbackBehaviour,DroneScript,TraderScript";

        public const string DefaultExtra =
            "Together.OnWillRenderObject_ForceForMPComponent:Update;" +
            "Together.TrackerTrader:LateUpdate;" +
            "Together.SyncInfoGameObjectTracker:FixedUpdate;" +
            "Together.TraderProbe:Tick";

        public static void Bind(ConfigFile cfg)
        {
            HudVisibleOnStart = cfg.Bind("HUD", "VisibleOnStart", true, "Show the HUD when the game starts.");
            ToggleHudKey = cfg.Bind("HUD", "ToggleKey", KeyCode.F3, "Key that toggles the HUD.");
            HudScale = cfg.Bind("HUD", "Scale", 1f, new ConfigDescription("HUD scale.", new AcceptableValueRange<float>(0.5f, 3f)));
            HudAnchor = cfg.Bind("HUD", "Anchor", 0, new ConfigDescription("0=TopLeft 1=TopRight 2=BottomLeft 3=BottomRight", new AcceptableValueRange<int>(0, 3)));
            HudRefreshSeconds = cfg.Bind("HUD", "RefreshSeconds", 0.25f, "Seconds between HUD text refreshes (the frame graph always updates).");
            HudTopSections = cfg.Bind("HUD", "TopSections", 8, "How many of the most expensive sections to list.");
            HudShowEngine = cfg.Bind("HUD", "ShowEngineStages", true, "Show the engine stage line (scripts/physics/render/UI/audio).");
            HudShowCensus = cfg.Bind("HUD", "ShowCensus", true, "Show active/rendered counts per enemy type.");
            HudShowNet = cfg.Bind("HUD", "ShowNet", true, "Show the Casualties Together network panel.");

            GameHotspots = cfg.Bind("Probes", "GameHotspots", true, "Time built-in game hot paths (Body, chunks, fluids, moodles, PlayerCamera handlers, WorldGeneration).");
            CensusTypes = cfg.Bind("Probes", "CensusTypes", DefaultCensus, "Comma separated MonoBehaviour type names. Their Update/FixedUpdate/OnWillRenderObject are timed and counted (Update calls per frame = active count).");
            CensusScanSeconds = cfg.Bind("Probes", "CensusScanSeconds", 5f, "Interval of the FindObjectsOfType census scan (total object counts). 0 disables the periodic scan.");
            ExtraTargets = cfg.Bind("Probes", "ExtraTargets", DefaultExtra, "Extra methods to time: 'Namespace.Type:Method;Type:Method'. All overloads are timed into one section; iterator/async methods also time their MoveNext (coroutine steps). Unknown entries are skipped with a warning.");
            ModProfiler = cfg.Bind("Probes", "ModProfiler", true, "Time Update/LateUpdate/FixedUpdate of every other BepInEx plugin's MonoBehaviours.");
            ModProfilerPerType = cfg.Bind("Probes", "ModProfilerPerType", false, "Report other mods per MonoBehaviour type instead of per plugin.");
            ModCallbackTargets = cfg.Bind("Probes", "ModCallbackTargets", "", "Individual mod callbacks to time: 'pluginGuid|Namespace.Type;...'. Requires ModProfiler.");
            LogProbe = cfg.Bind("Probes", "LogProbe", true, "Count and time BepInEx log lines per source (console logging can cost ~0.5 ms per line).");
            EngineStages = cfg.Bind("Probes", "EngineStages", true, "Insert timing markers into Unity's PlayerLoop (scripts, physics, rendering, UI, audio, vsync wait).");
            EngineStagesDetail = cfg.Bind("Probes", "EngineStagesDetail", false, "Also time every individual PlayerLoop subsystem as Loop/<Parent>.<System> (~260 markers, ~0.1 us each). For diagnosing native engine stalls.");
            FrameBreakdown = cfg.Bind("Probes", "FrameBreakdown", false, "Account for wall time between frame commits, including gaps between Unity PlayerLoop markers.");
            MainThreadCpuTimes = cfg.Bind("Probes", "MainThreadCpuTimes", false, "Record Windows main-thread CPU time at frame boundaries.");
            EtwSpikeMarkers = cfg.Bind("Probes", "EtwSpikeMarkers", false, "Attempt ETW markers for spikes on Windows x64 when CuProf.Etw.dll is installed and the provider is enabled.");
            DiagnosticsRequested = FrameBreakdown.Value || MainThreadCpuTimes.Value || EtwSpikeMarkers.Value ||
                                   !string.IsNullOrWhiteSpace(ModCallbackTargets.Value);
            RenderCounters = cfg.Bind("Probes", "RenderCounters", true, "Read Unity ProfilerRecorder counters (draw calls, batches, GC memory) when the player exposes them.");
            Together = cfg.Bind("Probes", "Together", true, "Casualties Together network metrics (only active when the mod is installed).");

            OutputDir = cfg.Bind("Recording", "OutputDir", "", "Folder for exported sessions. Empty = BepInEx/CuProf.");
            BufferSeconds = cfg.Bind("Recording", "BufferSeconds", 120f, "Length of the rolling in-memory history.");
            RingMegabytes = cfg.Bind("Recording", "RingMegabytes", 48, "Memory reserved for the rolling frame history.");
            Compress = cfg.Bind("Recording", "Compress", true, "GZip the binary files.");
            DumpKey = cfg.Bind("Recording", "DumpKey", KeyCode.F4, "Export the last DumpSeconds of data.");
            RecordKey = cfg.Bind("Recording", "RecordKey", KeyCode.F5, "Start/stop a streaming recording.");
            DumpSeconds = cfg.Bind("Recording", "DumpSeconds", 60f, "Default length of a dump.");

            SpikeAutoDump = cfg.Bind("Spike", "AutoDump", true, "Automatically export data around a long frame.");
            SpikeThresholdMs = cfg.Bind("Spike", "ThresholdMs", 200f, "A frame longer than this triggers a snapshot.");
            SpikePreSeconds = cfg.Bind("Spike", "PreSeconds", 20f, "Seconds of history before the spike to include.");
            SpikePostSeconds = cfg.Bind("Spike", "PostSeconds", 5f, "Seconds after the spike to wait for and include.");
            SpikeCooldownSeconds = cfg.Bind("Spike", "CooldownSeconds", 60f, "Minimum time between two spike snapshots.");
            SpikeMaxPerRun = cfg.Bind("Spike", "MaxPerRun", 10, "Maximum spike snapshots per game launch.");
            SpikeIgnoreAfterSceneLoadSeconds = cfg.Bind("Spike", "IgnoreAfterSceneLoadSeconds", 10f, "Ignore spikes this long after a scene load (world generation).");
        }

        public static List<string> SplitList(string s, params char[] seps)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(s)) return list;
            foreach (var part in s.Split(seps, StringSplitOptions.RemoveEmptyEntries))
            {
                var t = part.Trim();
                if (t.Length > 0) list.Add(t);
            }
            return list;
        }
    }
}

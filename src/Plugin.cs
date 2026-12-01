using System;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using CuProf.Core;
using CuProf.Probes;
using CuProf.UI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CuProf
{
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency(TogetherGuid, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "cuprof";
        public const string Name = "CuProf";
        public const string Version = "0.3.0";
        public const string TogetherGuid = "CasualtiesMP";

        internal static ManualLogSource Log;
        internal static Plugin Instance;
        internal static Harmony Harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            Sections.MainThreadId = Thread.CurrentThread.ManagedThreadId;
            CuConfig.Bind(Config);
            WindowsTiming.Init(CuConfig.MainThreadCpuTimes.Value, CuConfig.EtwSpikeMarkers.Value);

            Harmony = new Harmony(Guid);
            TimingPatcher.Harmony = Harmony;
            FrameRecorder.Init(Math.Max(4, CuConfig.RingMegabytes.Value) << 20, CuConfig.BufferSeconds.Value);
            Exporter.Start();

            Step("GameHotspots", () => { if (CuConfig.GameHotspots.Value) GameHotspots.Install(Harmony); });
            Step("EntityCensus", () => EntityCensus.Install(CuConfig.CensusTypes.Value));
            Step("LogProbe", () => { if (CuConfig.LogProbe.Value) LogProbe.Install(Harmony); });
            Step("Together", () =>
            {
                if (!CuConfig.Together.Value) return;
                if (Chainloader.PluginInfos.TryGetValue(TogetherGuid, out var info))
                    InstallTogether(info.Metadata.Version.ToString());
                else
                    Log.LogMessage("Casualties Together not installed; network probe disabled.");
            });
            Step("ExtraTargets", () => ExtraTargets.Install(CuConfig.ExtraTargets.Value));
            Step("EngineStages", () => EngineStages.Install(CuConfig.EngineStages.Value, CuConfig.EngineStagesDetail.Value,
                CuConfig.FrameBreakdown.Value, FrameRecorder.EndFrame));
            Step("Console", () => ConsoleCommands.Install(Harmony));

            Exporter.RoleProvider = () => !NetHook.Present || NetHook.View.Role == 0 ? "sp" : NetView.RoleNames[NetHook.View.Role];
            SceneManager.sceneLoaded += (scene, mode) => Exporter.OnSceneLoaded(scene.name);

            var go = new GameObject("CuProf");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Runner>();

            Log.LogMessage($"CuProf {Version} ready: {TimingPatcher.PatchedCount} timed methods, engine stages {EngineStages.Installed.Count} " +
                        $"(missing: {string.Join(", ", EngineStages.Missing)}), frame-end node {(EngineStages.FrameEndInstalled ? "ok" : "fallback LateUpdate")}. " +
                        $"HUD {CuConfig.ToggleHudKey.Value}, dump {CuConfig.DumpKey.Value}, record {CuConfig.RecordKey.Value}. Output: {Exporter.OutputRoot}");
            foreach (var f in TimingPatcher.Failures) Log.LogInfo("  not timed: " + f);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InstallTogether(string version)
        {
            Probes.TogetherNet.TogetherProbe.Install(Harmony, version);
        }

        internal static void Step(string name, Action a)
        {
            try { a(); }
            catch (Exception e) { Log.LogError($"{name} failed: {e}"); }
        }
    }

    [DefaultExecutionOrder(32000)]
    internal sealed class Runner : MonoBehaviour
    {
        private float _nextManifest;

        private IEnumerator Start()
        {
            yield return null; // every plugin's Awake has run
            Plugin.Step("ExtraTargets", ExtraTargets.InstallDeferred);
            if (CuConfig.ModProfiler.Value)
            {
                try { ModProfiler.Install(CuConfig.ModProfilerPerType.Value, CuConfig.ModCallbackTargets.Value); }
                catch (Exception e) { Plugin.Log.LogError("ModProfiler failed: " + e); }
            }
            if (CuConfig.RenderCounters.Value) FrameRecorder.StartCounters();
            for (int i = 0; i < 10; i++) yield return null;
            Plugin.Log.LogInfo("ProfilerRecorder counters: " + FrameRecorder.CounterAvailability());
        }

        private void Update()
        {
            if (_updId < 0) _updId = Sections.GetOrAdd("CuProf/Update");
            long t0 = Sections.Begin(_updId);
            try { UpdateInner(); }
            finally { Sections.End(_updId, t0); }
        }

        private void UpdateInner()
        {
            if (Input.GetKeyDown(CuConfig.ToggleHudKey.Value)) Hud.Visible = !Hud.Visible;
            if (Input.GetKeyDown(CuConfig.DumpKey.Value)) Exporter.Dump(CuConfig.DumpSeconds.Value, "dump");
            if (Input.GetKeyDown(CuConfig.RecordKey.Value))
            {
                if (Exporter.Recording) Exporter.StopRecording();
                else Exporter.StartRecording();
            }

            float now = Time.unscaledTime;
            EntityCensus.Tick(now, CuConfig.CensusScanSeconds.Value);
            NetHook.Tick?.Invoke(FrameRecorder.Now, Time.frameCount);

            if (Exporter.Recording && now >= _nextManifest)
            {
                _nextManifest = now + 10f;
                Exporter.PeriodicManifest();
            }
        }

        private void LateUpdate()
        {
            if (!EngineStages.FrameEndInstalled) FrameRecorder.EndFrame();
        }

        private static int _hudId = -1, _updId = -1;

        private void OnGUI()
        {
            if (_hudId < 0) _hudId = Sections.GetOrAdd("CuProf/HUD");
            long t = Sections.Begin(_hudId);
            try { Hud.OnGUI(); }
            finally { Sections.End(_hudId, t); }
        }

        private void OnApplicationQuit()
        {
            Exporter.Shutdown();
            FrameRecorder.Shutdown();
            WindowsTiming.Shutdown();
        }
    }
}

using System;
using System.Collections.Generic;
using CuProf.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace CuProf.Probes
{
    /// <summary>Built-in hot paths of Casualties Unknown 1.0.2.</summary>
    internal static class GameHotspots
    {
        private static readonly string[] CameraHandlers =
        {
            "HandleInput", "HandleDragging", "HandleStartDragging", "HandleReleaseDragging", "HandleWhileDragging",
            "HandleVariables", "HandleAttacks", "HandleWoundView", "HandleRadialMenu", "HandleTradeMenu",
            "HandleCameraPosition", "HandleMouseOver", "HandleWorldHover", "HandlePlayerHover", "HandleItemHover",
            "HandleBuildingHover", "HandleBlockHover", "HandleFluidHover", "HandleBlockPlaceGhost", "HandleCurrentlyHeldIcon",
            "HandleTimescaleIcons", "HandleDepthLine", "HandleLimbInfectionShows", "HandleUnconsciousScreen", "HandleDeathScreen",
            "HandleWorldUI", "HandleRadiationOverlay", "HandleAmbientSound", "HandleTraderOnscreenText", "HandleCursorIcon",
            "HandleLineOfSight", "HandleScreenShaders", "HandleHealthPanelButtonSprite", "HandleAlertPopupOpacity",
            "HandleOnscreenCharacterTalkText", "HandleThrowLine", "HandleGunMenu",
        };

        public static string Report = "";

        public static void Install(Harmony h)
        {
            int ok = 0, total = 0;
            void T(Type type, string method, string section, Type[] args = null)
            {
                total++;
                if (TimingPatcher.Time(TimingPatcher.FindMethod(type, method, args), section) >= 0) ok++;
                else Plugin.Log.LogWarning($"Hotspot {type.Name}.{method} not found");
            }

            T(typeof(Body), "Update", "Game/Body.Update");
            T(typeof(ChunkScript), "Update", "Game/ChunkScript.Update");
            T(typeof(FluidManager), "SimulationStep", "Game/FluidManager.SimulationStep");
            T(typeof(MoodleManager), "Update", "Game/MoodleManager.Update");
            T(typeof(MoodleManager), "UpdateMoodles", "Game/MoodleManager.UpdateMoodles");
            T(typeof(MoodleManager), "AddAllMoodles", "Game/MoodleManager.AddAllMoodles");
            T(typeof(PlayerCamera), "Update", "Game/PlayerCamera.Update");
            T(typeof(PlayerCamera), "LateUpdate", "Game/PlayerCamera.LateUpdate");
            foreach (var hName in CameraHandlers) T(typeof(PlayerCamera), hName, "Cam/" + hName);
            T(typeof(WorldGeneration), "Update", "Game/WorldGeneration.Update");
            foreach (var w in new[] { "UpdateChunkVisibility", "UpdateAmbientLight", "UpdateWorld", "UpdateBiomePostProcess" })
                T(typeof(WorldGeneration), w, "World/" + w);
            T(typeof(WorldGeneration), "GetBlockInfo", "World/GetBlockInfo", new[] { typeof(ushort) });
            T(typeof(WorldGeneration), "UpdateChunk", "World/UpdateChunk", new[] { typeof(Vector2Int) });
            T(typeof(WorldGeneration), "DamageBlock", "World/DamageBlock",
                new[] { typeof(Vector2Int), typeof(float), typeof(bool), typeof(bool), typeof(bool) });
            T(typeof(WorldGeneration), "DamageBlock", "World/DamageBlock(world)",
                new[] { typeof(Vector2), typeof(float), typeof(bool), typeof(bool) });

            // Counters (not timers)
            h.Patch(AccessTools.Method(typeof(ChunkScript), "Update"), prefix: new HarmonyMethod(typeof(GameHotspots), nameof(ChunkUpdatePrefix)));

            Report = $"{ok}/{total} hotspot methods timed";
            Plugin.Log.LogDebug("GameHotspots: " + Report);
        }

        private static void ChunkUpdatePrefix(ChunkScript __instance)
        {
            TilemapRenderer r = __instance.renderer;
            if (r != null && r.enabled) FrameStats.VisibleChunksAccum++;
            var list = __instance.containedEntities;
            if (list != null) FrameStats.EntitiesAccum += list.Count;
        }
    }

    /// <summary>
    /// Per-type enemy/NPC census. Update calls per frame = active instances, OnWillRenderObject calls = render callbacks,
    /// plus the total time spent in those methods. A periodic FindObjectsOfType scan gives total live counts.
    /// </summary>
    internal static class EntityCensus
    {
        public sealed class Entry
        {
            public string Name;
            public Type Type;
            public int UpdateId = -1, FixedId = -1, RenderId = -1;
            public int ScanCount = -1;
        }

        public static readonly List<Entry> Entries = new List<Entry>();
        private static float _nextScan;
        private static int _scanIndex = -1; // >= 0 while a spread-out scan is in progress

        public static void Install(string typeList)
        {
            foreach (var name in CuConfig.SplitList(typeList, ',', ';'))
            {
                var type = TimingPatcher.FindType(name);
                if (type == null || !typeof(MonoBehaviour).IsAssignableFrom(type))
                {
                    Plugin.Log.LogWarning("Census: type not found or not a MonoBehaviour: " + name);
                    continue;
                }
                var e = new Entry { Name = type.Name, Type = type };
                e.UpdateId = TimeIfDeclared(type, "Update", "Enemy/" + type.Name + ".Update");
                e.FixedId = TimeIfDeclared(type, "FixedUpdate", "Enemy/" + type.Name + ".FixedUpdate");
                e.RenderId = TimeIfDeclared(type, "OnWillRenderObject", "Enemy/" + type.Name + ".OnWillRenderObject");
                Entries.Add(e);
                Plugin.Log.LogDebug($"Census: {type.Name} Update={(e.UpdateId >= 0)} FixedUpdate={(e.FixedId >= 0)} OnWillRenderObject={(e.RenderId >= 0)}");
            }
        }

        private static int TimeIfDeclared(Type t, string method, string section)
        {
            var m = TimingPatcher.FindMethod(t, method, Type.EmptyTypes, declaredOnly: true);
            return m == null ? -1 : TimingPatcher.Time(m, section);
        }

        /// <summary>Main thread, once per frame. The periodic scan counts one type per frame so it never causes a hitch.</summary>
        public static void Tick(float now, float interval)
        {
            if (Entries.Count == 0) return;
            if (_scanIndex >= 0)
            {
                Count(Entries[_scanIndex]);
                if (++_scanIndex >= Entries.Count) { _scanIndex = -1; EmitEvent(); }
                return;
            }
            if (interval <= 0 || now < _nextScan) return;
            _nextScan = now + interval;
            _scanIndex = 0;
        }

        /// <summary>Immediate full scan (console command).</summary>
        public static void Scan()
        {
            if (Entries.Count == 0) return;
            foreach (var e in Entries) Count(e);
            _scanIndex = -1;
            EmitEvent();
        }

        private static void Count(Entry e)
        {
            try { e.ScanCount = UnityEngine.Object.FindObjectsByType(e.Type, FindObjectsSortMode.None).Length; }
            catch { e.ScanCount = -1; }
        }

        private static void EmitEvent()
        {
            var sb = new System.Text.StringBuilder("{");
            for (int i = 0; i < Entries.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(Entries[i].Name).Append("\":").Append(Entries[i].ScanCount);
            }
            sb.Append('}');
            Exporter.Event("census", "\"counts\":" + sb);
        }

        public static int Active(Entry e) => e.UpdateId >= 0 ? FrameRecorder.LastCalls[e.UpdateId] : -1;
        public static int Rendered(Entry e) => e.RenderId >= 0 ? FrameRecorder.LastCalls[e.RenderId] : -1;

        public static float EmaMs(Entry e)
        {
            float ms = 0;
            if (e.UpdateId >= 0) ms += FrameRecorder.EmaMs[e.UpdateId];
            if (e.FixedId >= 0) ms += FrameRecorder.EmaMs[e.FixedId];
            if (e.RenderId >= 0) ms += FrameRecorder.EmaMs[e.RenderId];
            return ms;
        }
    }

    /// <summary>User-configurable extra timing targets ("Type:Method;..."), at startup or at runtime (cuprof time).</summary>
    internal static class ExtraTargets
    {
        public static readonly List<string> Results = new List<string>();
        private static List<string> _deferred;

        public static void Install(string spec)
        {
            foreach (var entry in CuConfig.SplitList(spec, ';'))
            {
                if (entry.StartsWith("Together.", StringComparison.Ordinal) && !BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Plugin.TogetherGuid)) continue; // Together not installed
                // Assemblies that depend on CuProf are loaded after its Awake.
                int colon = entry.LastIndexOf(':');
                if (colon > 0 && colon < entry.Length - 1 && TimingPatcher.FindType(entry.Substring(0, colon).Trim()) == null)
                {
                    (_deferred ??= new List<string>()).Add(entry);
                    continue;
                }
                InstallEntry(entry);
            }
        }

        internal static void InstallDeferred()
        {
            var pending = _deferred;
            _deferred = null;
            if (pending == null) return;
            foreach (string entry in pending) InstallEntry(entry);
        }

        private static void InstallEntry(string entry)
        {
            string res = Add(entry, out bool ok);
            if (ok) Plugin.Log.LogDebug("ExtraTargets: " + res);
            else Plugin.Log.LogWarning("ExtraTargets: " + res);
        }

        /// <summary>Times all overloads of one "Type:Method" entry (plus iterator MoveNext). Main thread.</summary>
        public static string Add(string entry, out bool ok)
        {
            ok = false;
            entry = entry.Trim();
            int colon = entry.LastIndexOf(':');
            if (colon <= 0 || colon == entry.Length - 1) return "bad entry '" + entry + "' (expected Namespace.Type:Method)";
            string typeName = entry.Substring(0, colon).Trim();
            string method = entry.Substring(colon + 1).Trim();
            string shortType = typeName.Substring(Math.Max(typeName.LastIndexOf('.'), typeName.LastIndexOf('+')) + 1);
            string res = TimingPatcher.TimeAll(typeName, method, "Extra/" + shortType + "." + method, out ok);
            Results.Add(res);
            return res;
        }
    }
}

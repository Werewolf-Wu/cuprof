using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using CuProf.Core;
using HarmonyLib;
using UnityEngine;

namespace CuProf.Probes
{
    /// <summary>Times Update/LateUpdate/FixedUpdate of all other plugins' MonoBehaviours. Runs on the first frame,
    /// after every plugin has been loaded.</summary>
    internal static class ModProfiler
    {
        private static readonly string[] Hooks = { "Update", "LateUpdate", "FixedUpdate" };
        public static int Methods, Plugins;

        public static void Install(bool perType)
        {
            var sw = Stopwatch.StartNew();
            var seenAssemblies = new HashSet<Assembly> { typeof(Plugin).Assembly };
            foreach (var kv in Chainloader.PluginInfos)
            {
                var info = kv.Value;
                var instance = info?.Instance;
                if (instance == null) continue;
                var asm = instance.GetType().Assembly;
                if (!seenAssemblies.Add(asm)) continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch { continue; }

                string pluginName = info.Metadata?.Name ?? kv.Key;
                bool any = false;
                foreach (var t in types)
                {
                    if (t == null || t.IsAbstract || t.ContainsGenericParameters || !typeof(MonoBehaviour).IsAssignableFrom(t)) continue;
                    foreach (var hook in Hooks)
                    {
                        MethodInfo m;
                        try { m = t.GetMethod(hook, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null); }
                        catch { continue; }
                        if (m == null) continue;
                        string section = perType ? $"Mod/{pluginName}/{t.Name}" : $"Mod/{pluginName}";
                        if (TimingPatcher.Time(m, section) >= 0) { Methods++; any = true; }
                    }
                }
                if (any) Plugins++;
            }
            Plugin.Log.LogInfo($"ModProfiler: timed {Methods} methods across {Plugins} plugins in {sw.ElapsedMilliseconds} ms");
        }
    }

    /// <summary>Counts and times log events per source. Log listeners (console!) can be a real FPS cost.</summary>
    internal static class LogProbe
    {
        [ThreadStatic] private static int _depth;
        public static long BackgroundLines, BackgroundTicks;
        private static readonly Dictionary<string, int> _ids = new Dictionary<string, int>(StringComparer.Ordinal);

        public static void Install(Harmony h)
        {
            var m = AccessTools.Method(typeof(BepInEx.Logging.Logger), "InternalLogEvent");
            if (m == null)
            {
                Plugin.Log.LogWarning("LogProbe: Logger.InternalLogEvent not found");
                return;
            }
            h.Patch(m, prefix: new HarmonyMethod(typeof(LogProbe), nameof(Prefix)) { priority = Priority.First },
                       postfix: new HarmonyMethod(typeof(LogProbe), nameof(Postfix)) { priority = Priority.Last });
        }

        private static void Prefix(out long __state)
        {
            __state = _depth++ == 0 ? Stopwatch.GetTimestamp() : 0;
        }

        private static void Postfix(LogEventArgs eventArgs, long __state)
        {
            _depth--;
            if (__state == 0) return;
            long dt = Stopwatch.GetTimestamp() - __state;
            if (!Sections.IsMainThread)
            {
                Interlocked.Increment(ref BackgroundLines);
                Interlocked.Add(ref BackgroundTicks, dt);
                return;
            }
            string src = eventArgs?.Source?.SourceName ?? "?";
            if (!_ids.TryGetValue(src, out int id))
            {
                id = Sections.GetOrAdd("Log/" + src);
                _ids[src] = id;
            }
            Sections.Add(id, dt);
        }
    }
}

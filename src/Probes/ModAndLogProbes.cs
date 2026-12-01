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
        private static bool _callbackSelectionResolved;

        private sealed class CallbackTarget
        {
            internal string Item, Guid;
            internal bool Found, Timed;
        }

        public static void Install(bool perType) => Install(perType, "");

        internal static void Install(bool perType, string callbackTargets)
        {
            var sw = Stopwatch.StartNew();
            var targets = _callbackSelectionResolved ? null : ResolveCallbacks(callbackTargets);
            _callbackSelectionResolved = true;
            var pending = targets == null ? null : new List<(MethodInfo Method, List<CallbackTarget> Targets)>();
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
                    if (t == null) continue;
                    List<CallbackTarget> selected = null;
                    if (targets != null && t.FullName != null && targets.TryGetValue((asm, t.FullName), out selected))
                        foreach (var target in selected) target.Found = true;
                    if (t.IsAbstract || t.ContainsGenericParameters || !typeof(MonoBehaviour).IsAssignableFrom(t)) continue;
                    foreach (var hook in Hooks)
                    {
                        MethodInfo m;
                        try { m = t.GetMethod(hook, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null); }
                        catch { continue; }
                        if (m == null) continue;
                        string section = perType ? $"Mod/{pluginName}/{t.Name}" : $"Mod/{pluginName}";
                        if (TimingPatcher.Time(m, section) >= 0) { Methods++; any = true; }
                        if (selected != null) pending.Add((m, selected));
                    }
                }
                if (any) Plugins++;
            }
            Plugin.Log.LogInfo($"ModProfiler: timed {Methods} methods across {Plugins} plugins in {sw.ElapsedMilliseconds} ms");

            if (pending == null) return;
            foreach (var (method, selected) in pending)
                foreach (var target in selected)
                    if (TimingPatcher.TimeCallback(method, $"Callback/{target.Guid}/{method.DeclaringType.FullName}.{method.Name}") >= 0)
                        target.Timed = true;
            foreach (var group in targets.Values)
                foreach (var target in group)
                    if (!target.Timed)
                        WarnCallback(target.Item, target.Found ? "no callbacks could be timed" : "type not found in the plugin assembly");
        }

        private static Dictionary<(Assembly, string), List<CallbackTarget>> ResolveCallbacks(string spec)
        {
            if (string.IsNullOrWhiteSpace(spec)) return null;
            var plugins = new Dictionary<string, PluginInfo>(Chainloader.PluginInfos, StringComparer.Ordinal);
            var targets = new Dictionary<(Assembly, string), List<CallbackTarget>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string item in CuConfig.SplitList(spec, ';'))
            {
                int sep = item.IndexOf('|');
                string guid = sep < 0 ? "" : item.Substring(0, sep).Trim();
                string type = sep < 0 ? "" : item.Substring(sep + 1).Trim();
                if (guid.Length == 0 || type.Length == 0 || sep != item.LastIndexOf('|'))
                {
                    if (seen.Add(item)) WarnCallback(item, "expected pluginGuid|Namespace.Type");
                    continue;
                }
                if (!seen.Add(guid + "|" + type)) continue;
                if (!plugins.TryGetValue(guid, out var info) || info?.Instance == null)
                {
                    WarnCallback(item, "plugin not found");
                    continue;
                }
                var assembly = info.Instance.GetType().Assembly;
                if (assembly == typeof(Plugin).Assembly)
                {
                    WarnCallback(item, "CuProf callbacks are not profiled");
                    continue;
                }
                var key = (assembly, type);
                if (!targets.TryGetValue(key, out var group)) targets.Add(key, group = new List<CallbackTarget>());
                group.Add(new CallbackTarget { Item = item, Guid = guid });
            }
            return targets.Count == 0 ? null : targets;
        }

        private static void WarnCallback(string item, string reason) =>
            Plugin.Log.LogWarning($"ModCallbackTargets '{item}': {reason}.");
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

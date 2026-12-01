using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace CuProf.Core
{
    // 16 marker types; Slot<A,B,C> gives 4096 distinct closed generic classes, each with its own static Id.
    // This lets every section have its own prefix/postfix with no per-call lookup and no __originalMethod.
    public sealed class D0 { } public sealed class D1 { } public sealed class D2 { } public sealed class D3 { }
    public sealed class D4 { } public sealed class D5 { } public sealed class D6 { } public sealed class D7 { }
    public sealed class D8 { } public sealed class D9 { } public sealed class DA { } public sealed class DB { }
    public sealed class DC { } public sealed class DD { } public sealed class DE { } public sealed class DF { }

    public static class Slot<A, B, C>
    {
        public static int Id;
        public static void Prefix(out long __state) { __state = Sections.Begin(Id); }
        // Finalizer (not postfix): also runs when the original throws, so calls/time stay correct.
        public static void Finalizer(long __state) { Sections.End(Id, __state); }

        public static void CallbackPrefix(out long __state)
        {
            __state = Sections.IsMainThread ? Sections.Begin(Id) : 0;
        }

        public static void CallbackFinalizer(long __state)
        {
            if (Sections.IsMainThread) Sections.EndCallback(Id, __state);
        }
    }

    /// <summary>Fallback used if slot patching is unavailable: one lookup per call via __originalMethod.</summary>
    public static class ByMethod
    {
        internal static readonly Dictionary<MethodBase, int> Map = new Dictionary<MethodBase, int>();
        public static void Prefix(MethodBase __originalMethod, out long __state)
        {
            __state = Map.TryGetValue(__originalMethod, out int id) ? Sections.Begin(id) : 0;
        }
        public static void Finalizer(MethodBase __originalMethod, long __state)
        {
            if (Map.TryGetValue(__originalMethod, out int id)) Sections.End(id, __state);
        }
    }

    public static class TimingPatcher
    {
        private static readonly Type[] Digits =
        {
            typeof(D0), typeof(D1), typeof(D2), typeof(D3), typeof(D4), typeof(D5), typeof(D6), typeof(D7),
            typeof(D8), typeof(D9), typeof(DA), typeof(DB), typeof(DC), typeof(DD), typeof(DE), typeof(DF),
        };

        private const int SlotCount = 4096;
        private static readonly Dictionary<(int id, bool callback), (HarmonyMethod pre, HarmonyMethod post)> _slotCache =
            new Dictionary<(int, bool), (HarmonyMethod, HarmonyMethod)>();
        private static readonly Dictionary<(MethodBase, int), bool> _patched = new Dictionary<(MethodBase, int), bool>();
        public static readonly List<string> PatchedDescriptions = new List<string>();
        public static readonly List<string> Failures = new List<string>();
        private static bool _slotsBroken;

        public static Harmony Harmony;

        public static int PatchedCount => _patched.Count;

        /// <summary>Times <paramref name="target"/> into section <paramref name="section"/>. Returns the section id or -1.</summary>
        public static int Time(MethodBase target, string section) => Time(target, section, callback: false);

        internal static int TimeCallback(MethodBase target, string section) => Time(target, section, callback: true);

        private static int Time(MethodBase target, string section, bool callback)
        {
            if (target == null) return -1;
            string label = target.DeclaringType?.FullName + "." + target.Name;
            if (callback) label += " for " + section;
            string why = Unpatchable(target);
            if (why != null)
            {
                if (callback) return ReportPatchFailure(label, why);
                Failures.Add(label + " (" + why + ")");
                return -1;
            }
            int id = Sections.GetOrAdd(section);
            var key = (target, id);
            if (!_patched.TryAdd(key, callback))
            {
                if (!callback || _patched[key]) return id;
                return ReportPatchFailure(label, "method and section already timed without callback diagnostics");
            }

            bool useSlot = !_slotsBroken && id < SlotCount;
            if (callback && !useSlot)
            {
                _patched.Remove(key);
                return ReportPatchFailure(label, _slotsBroken ? "slot patching is unavailable" : $"slot limit ({SlotCount}) exceeded");
            }
            try
            {
                if (useSlot)
                {
                    try
                    {
                        var (pre, post) = SlotFor(id, callback);
                        Harmony.Patch(target, prefix: pre, finalizer: post);
                    }
                    catch (Exception e) when (!callback)
                    {
                        // Unpatched by Harmony on failure; fall back to the lookup-based timer from now on.
                        _slotsBroken = true;
                        Plugin.Log.LogWarning($"Slot patching failed ({e.GetType().Name}: {e.Message}); using lookup-based timers.");
                        PatchByMethod(target, id);
                    }
                }
                else
                {
                    PatchByMethod(target, id);
                }
                if (callback) Sections.RegisterCallback(id);
                PatchedDescriptions.Add(section + "  <=  " + target.DeclaringType?.FullName + "." + Signature(target));
                return id;
            }
            catch (Exception e)
            {
                _patched.Remove(key);
                return ReportPatchFailure(label, e.Message);
            }
        }

        private static int ReportPatchFailure(string label, string reason)
        {
            Failures.Add(label + ": " + reason);
            Plugin.Log.LogWarning("Could not patch " + label + ": " + reason);
            return -1;
        }

        /// <summary>Why a method cannot be timed, or null.</summary>
        public static string Unpatchable(MethodBase m)
        {
            if (m.IsAbstract) return "abstract";
            if (m.ContainsGenericParameters) return "open generic";
            if ((m.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) != 0 || m.GetMethodBody() == null)
                return "extern/native - time its managed wrapper or a caller instead";
            return null;
        }

        /// <summary>
        /// Times every overload of Type.Method into one section (outermost call only, so chained overloads don't double count).
        /// For iterator/async methods the state machine's MoveNext is timed too, which is where a coroutine's per-frame work runs.
        /// Returns a one-line result description; <paramref name="ok"/> tells whether anything was timed.
        /// </summary>
        public static string TimeAll(string typeName, string methodName, string section, out bool ok)
        {
            ok = false;
            var type = FindType(typeName);
            if (type == null) { Failures.Add(typeName + " (type not found)"); return typeName + ": type not found"; }
            var methods = FindMethods(type, methodName);
            if (methods.Count == 0)
            {
                Failures.Add(typeName + "." + methodName + " (method not found)");
                return typeName + "." + methodName + ": method not found";
            }
            int timed = 0, steps = 0;
            var skipped = new List<string>();
            foreach (var m in methods)
            {
                string why = Unpatchable(m);
                if (why != null) { skipped.Add(Signature(m) + " " + why); continue; }
                if (Time(m, section) >= 0) timed++;
                var sm = StateMachineMoveNext(m);
                if (sm != null && Time(sm, section) >= 0) steps++;
            }
            ok = timed + steps > 0;
            string res = $"{section}: {timed}/{methods.Count} overload(s)" + (steps > 0 ? $" + {steps} MoveNext" : "");
            if (skipped.Count > 0)
            {
                res += "; skipped " + string.Join(", ", skipped);
                Failures.Add(typeName + "." + methodName + ": skipped " + string.Join(", ", skipped));
            }
            return res;
        }

        /// <summary>All methods called <paramref name="name"/> declared on the most derived type that has any.</summary>
        public static List<MethodInfo> FindMethods(Type type, string name)
        {
            var list = new List<MethodInfo>();
            for (var t = type; t != null && list.Count == 0; t = t.BaseType)
                foreach (var m in t.GetMethods(All | BindingFlags.DeclaredOnly))
                    if (m.Name == name || m.Name.EndsWith("." + name, StringComparison.Ordinal)) list.Add(m);
            return list;
        }

        private static MethodInfo StateMachineMoveNext(MethodBase m)
        {
            Type sm = null;
            foreach (var a in m.GetCustomAttributes(false))
                if (a is StateMachineAttribute s) { sm = s.StateMachineType; break; } // Iterator/Async both derive from it
            if (sm == null) return null;
            return sm.GetMethod("MoveNext", All | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
        }

        private static string Signature(MethodBase m)
        {
            var ps = m.GetParameters();
            var names = new string[ps.Length];
            for (int i = 0; i < ps.Length; i++) names[i] = ps[i].ParameterType.Name;
            return m.Name + "(" + string.Join(",", names) + ")";
        }

        private static void PatchByMethod(MethodBase target, int id)
        {
            if (ByMethod.Map.ContainsKey(target))
            {
                // A method can only map to one section in lookup mode.
                Failures.Add(target.Name + " already timed (lookup mode)");
                return;
            }
            ByMethod.Map[target] = id;
            Harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(ByMethod), nameof(ByMethod.Prefix)),
                finalizer: new HarmonyMethod(typeof(ByMethod), nameof(ByMethod.Finalizer)));
        }

        private static (HarmonyMethod, HarmonyMethod) SlotFor(int id, bool callback)
        {
            var key = (id, callback);
            if (_slotCache.TryGetValue(key, out var cached)) return cached;
            var t = typeof(Slot<,,>).MakeGenericType(Digits[id & 15], Digits[(id >> 4) & 15], Digits[(id >> 8) & 15]);
            t.GetField(nameof(Slot<D0, D0, D0>.Id)).SetValue(null, id);
            string prefix = callback ? nameof(Slot<D0, D0, D0>.CallbackPrefix) : nameof(Slot<D0, D0, D0>.Prefix);
            string finalizer = callback ? nameof(Slot<D0, D0, D0>.CallbackFinalizer) : nameof(Slot<D0, D0, D0>.Finalizer);
            var pair = (new HarmonyMethod(t.GetMethod(prefix)) { priority = Priority.First },
                        new HarmonyMethod(t.GetMethod(finalizer)) { priority = Priority.Last });
            _slotCache[key] = pair;
            return pair;
        }

        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>Quiet lookup (AccessTools logs a warning for every miss). Walks base types; also finds explicit interface implementations.</summary>
        public static MethodInfo FindMethod(Type type, string name, Type[] args = null, bool declaredOnly = false)
        {
            for (var t = type; t != null; t = declaredOnly ? null : t.BaseType)
            {
                try
                {
                    var m = args == null
                        ? FirstByName(t, name)
                        : t.GetMethod(name, All | BindingFlags.DeclaredOnly, null, args, null);
                    if (m != null) return m;
                }
                catch (AmbiguousMatchException) { }
            }
            return null;
        }

        private static MethodInfo FirstByName(Type t, string name)
        {
            MethodInfo best = null;
            foreach (var m in t.GetMethods(All | BindingFlags.DeclaredOnly))
            {
                if (m.Name != name && !m.Name.EndsWith("." + name, StringComparison.Ordinal)) continue;
                if (best == null || m.GetParameters().Length < best.GetParameters().Length) best = m;
            }
            return best;
        }

        /// <summary>Type lookup without HarmonyX warnings.</summary>
        public static Type FindType(string name)
        {
            var t = Type.GetType(name, false);
            if (t != null) return t;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    t = asm.GetType(name, false);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Time Type:Method by names. Returns the section id or -1 (with a warning).</summary>
        public static int TimeByName(string typeName, string methodName, string section)
        {
            var type = FindType(typeName);
            if (type == null)
            {
                Failures.Add(typeName + " (type not found)");
                return -1;
            }
            var m = FindMethod(type, methodName);
            if (m == null)
            {
                Failures.Add(typeName + "." + methodName + " (method not found)");
                return -1;
            }
            return Time(m, section);
        }
    }
}

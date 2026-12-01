using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace CuProf.Core
{
    /// <summary>
    /// Registry of named timing sections. Hot-path state lives in plain arrays indexed by section id.
    /// Begin/End/GetOrAdd are main-thread only; names can be read from any thread.
    /// </summary>
    public static class Sections
    {
        public static long[] Ticks = new long[256];
        public static int[] Calls = new int[256];
        public static int[] Depth = new int[256];
        internal static long[] MaxCallbackTicks = Array.Empty<long>();

        private static string[] _names = new string[256];
        private static volatile int _count;
        private static readonly Dictionary<string, int> _byName = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly object _nameLock = new object();
        private static List<int> _callbackIds;

        public static bool Enabled = true;
        public static int MainThreadId;

        public static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

        public static int Count => _count;
        internal static IReadOnlyList<int> CallbackIds => (IReadOnlyList<int>)_callbackIds ?? Array.Empty<int>();

        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == MainThreadId;

        public static int GetOrAdd(string name)
        {
            if (_byName.TryGetValue(name, out int id)) return id;
            lock (_nameLock)
            {
                id = _count;
                if (id >= _names.Length) Grow(_names.Length * 2);
                _names[id] = name;
                _byName[name] = id;
                _count = id + 1;
            }
            return id;
        }

        public static bool TryGet(string name, out int id) => _byName.TryGetValue(name, out id);

        public static string Name(int id)
        {
            var names = _names;
            return (uint)id < (uint)_count && id < names.Length ? names[id] : "?";
        }

        /// <summary>Thread-safe copy of the name table.</summary>
        public static string[] SnapshotNames()
        {
            lock (_nameLock)
            {
                var copy = new string[_count];
                Array.Copy(_names, copy, copy.Length);
                return copy;
            }
        }

        private static void Grow(int size)
        {
            var t = new long[size]; Array.Copy(Ticks, t, Ticks.Length);
            var c = new int[size]; Array.Copy(Calls, c, Calls.Length);
            var d = new int[size]; Array.Copy(Depth, d, Depth.Length);
            var n = new string[size]; Array.Copy(_names, n, _names.Length);
            Ticks = t; Calls = c; Depth = d; _names = n;
            if (MaxCallbackTicks.Length != 0) Array.Resize(ref MaxCallbackTicks, size);
        }

        internal static void RegisterCallback(int id)
        {
            var ids = _callbackIds;
            if (ids == null)
            {
                MaxCallbackTicks = new long[Ticks.Length];
                ids = _callbackIds = new List<int>();
            }
            int index = ids.BinarySearch(id);
            if (index < 0) ids.Insert(~index, id);
        }

        /// <summary>Returns a start timestamp, or 0 when nested/disabled. Only the outermost call is timed and counted,
        /// so overloads/recursion timed into one section neither double-count time nor inflate calls.</summary>
        public static long Begin(int id)
        {
            if (Depth[id]++ != 0 || !Enabled) return 0;
            return Stopwatch.GetTimestamp();
        }

        public static void End(int id, long start) => EndTiming(id, start, callback: false);

        internal static void EndCallback(int id, long start) => EndTiming(id, start, callback: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EndTiming(int id, long start, bool callback)
        {
            int d = Depth[id] - 1;
            Depth[id] = d < 0 ? 0 : d;
            if (start == 0) return; // nested or disabled
            Calls[id]++;
            long ticks = Stopwatch.GetTimestamp() - start;
            Ticks[id] += ticks;
            if (callback && ticks > MaxCallbackTicks[id]) MaxCallbackTicks[id] = ticks;
        }

        /// <summary>Add a measurement directly (e.g. from a probe that does its own timing).</summary>
        public static void Add(int id, long ticks, int calls = 1)
        {
            if (!Enabled) return;
            Ticks[id] += ticks;
            Calls[id] += calls;
        }

        /// <summary>Clears the per-frame accumulators. Depth is reset too, so a throwing original cannot leave a section stuck.</summary>
        public static void ResetFrame()
        {
            int n = _count;
            Array.Clear(Ticks, 0, n);
            Array.Clear(Calls, 0, n);
            Array.Clear(Depth, 0, n);
            var ids = _callbackIds;
            if (ids != null)
                foreach (int id in ids) MaxCallbackTicks[id] = 0;
        }
    }
}

using System;
using System.Diagnostics;
using CuProf.Probes;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;

namespace CuProf.Core
{
    /// <summary>Per-frame counters written by probes (main thread).</summary>
    public static class FrameStats
    {
        public static int Entities;          // sum of ChunkScript.containedEntities over all chunks updated this frame
        public static int EntitiesAccum;
        public static int VisibleChunksAccum;
        public static int VisibleChunks;
        public static byte Flags;

        public const byte FlagSpike = 1;
        public const byte FlagRecording = 2;
        public const byte FlagSceneLoad = 4;
    }

    /// <summary>
    /// Closes a frame: gathers frame-level metrics, encodes the section accumulators into a binary record,
    /// pushes it into the rolling history and live recording, and maintains the smoothed values the HUD reads.
    /// </summary>
    public static class FrameRecorder
    {
        public const int FrameHeaderBytes = 88; // see tools/cuprof.py FRAME_HEADER
        internal const int FrameNumberOffset = 4;
        internal const int FrameTimeOffset = 8;
        internal const int FrameMsOffset = 16;
        internal const int FrameFlagsOffset = 60;

        public static RecordRing Ring;
        private static readonly RecordWriter _w = new RecordWriter(16 * 1024);

        private static long _lastEndTs;
        private static int _gc0, _gc1, _gc2;
        private static readonly FrameTiming[] _timings = new FrameTiming[1];

        private static ProfilerRecorder _drawCalls, _batches, _setPass, _vertices, _gcAlloc, _gcReserved;
        private static bool _countersStarted;

        // HUD-side history
        public const int GraphFrames = 600;
        public static readonly float[] FrameMsHistory = new float[GraphFrames];
        public static int HistoryCursor;
        public static long FramesCommitted;
        public static float LastFrameMs, LastCpuMs, LastGpuMs;
        public static long LastMonoUsed, LastGcReserved, LastGcAlloc;
        public static int LastDrawCalls = -1, LastBatches = -1, LastSetPass = -1;
        public static int GcCollectionsInWindow0, GcCollectionsInWindow2;
        public static float[] EmaMs = new float[256];
        public static float[] EmaCalls = new float[256];
        public static int[] LastCalls = new int[256];
        public static float[] LastMs = new float[256];

        public static double Now => Time.realtimeSinceStartupAsDouble;

        private static int _selfId = -1;

        public static void Init(int ringBytes, float bufferSeconds)
        {
            _selfId = Sections.GetOrAdd("CuProf/FrameCommit");
            int maxRecords = Mathf.Clamp((int)(bufferSeconds * 300), 4096, 1 << 20);
            Ring = new RecordRing(ringBytes, maxRecords);
            _gc0 = GC.CollectionCount(0);
            _gc1 = GC.CollectionCount(1);
            _gc2 = GC.CollectionCount(2);
            _lastEndTs = Stopwatch.GetTimestamp();
        }

        public static void StartCounters()
        {
            if (_countersStarted) return;
            _countersStarted = true;
            try
            {
                _drawCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
                _batches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count");
                _setPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
                _vertices = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Vertices Count");
                _gcAlloc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
                _gcReserved = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Reserved Memory");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("ProfilerRecorder unavailable: " + e.Message);
            }
        }

        public static string CounterAvailability()
        {
            return $"drawCalls={_drawCalls.Valid} batches={_batches.Valid} setPass={_setPass.Valid} vertices={_vertices.Valid} gcAlloc={_gcAlloc.Valid} gcReserved={_gcReserved.Valid}";
        }

        public static void Shutdown()
        {
            if (!_countersStarted) return;
            _drawCalls.Dispose(); _batches.Dispose(); _setPass.Dispose(); _vertices.Dispose(); _gcAlloc.Dispose(); _gcReserved.Dispose();
        }

        private static int Counter(ref ProfilerRecorder r) => r.Valid ? (int)Math.Min(int.MaxValue, r.LastValue) : -1;
        private static long Counter64(ref ProfilerRecorder r) => r.Valid ? r.LastValue : -1;

        public static void EndFrame()
        {
            long now = Stopwatch.GetTimestamp();
            long cpuSample = WindowsTiming.ReadCpu();
            long previous = _lastEndTs;
            bool hasPrevious = FramesCommitted != 0;
            float frameMs = (float)((now - previous) * Sections.TicksToMs);
            var breakdown = EngineStages.Breakdown;
            var wall = breakdown == null ? default : breakdown.Complete(previous, now, hasPrevious);
            _lastEndTs = now;
            double time = Now;
            uint frame = (uint)Time.frameCount;
            bool isSpike = frameMs >= CuConfig.SpikeThresholdMs.Value;
            var (mainCpu, beforeFirstCpu) = WindowsTiming.CompleteCpu(cpuSample, wall.Valid);
            var (emitStart, emitEnd) = WindowsTiming.EtwEnabled && hasPrevious && isSpike
                ? WindowsTiming.EmitSpike(frame, previous, now) : (-1L, -1L);

            float cpuMs = 0f, gpuMs = 0f;
            try
            {
                FrameTimingManager.CaptureFrameTimings();
                if (FrameTimingManager.GetLatestTimings(1, _timings) > 0)
                {
                    cpuMs = (float)_timings[0].cpuMainThreadFrameTime;
                    gpuMs = (float)_timings[0].gpuFrameTime;
                }
            }
            catch { }

            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            int d0 = g0 - _gc0, d1 = g1 - _gc1, d2 = g2 - _gc2;
            _gc0 = g0; _gc1 = g1; _gc2 = g2;

            long monoUsed = Profiler.GetMonoUsedSizeLong();
            long gcReserved = Counter64(ref _gcReserved);
            if (gcReserved < 0) gcReserved = Profiler.GetMonoHeapSizeLong();
            long gcAlloc = Counter64(ref _gcAlloc);

            FrameStats.VisibleChunks = FrameStats.VisibleChunksAccum;
            FrameStats.VisibleChunksAccum = 0;
            FrameStats.Entities = FrameStats.EntitiesAccum;
            FrameStats.EntitiesAccum = 0;

            int n = Sections.Count;
            EnsureHudArrays(n);
            int fixedSteps = EngineStages.FixedStepsThisFrame();

            if (isSpike) FrameStats.Flags |= FrameStats.FlagSpike;
            if (Exporter.Recording) FrameStats.Flags |= FrameStats.FlagRecording;

            // ---- encode ----
            var w = _w;
            w.Reset();
            w.U32(0);                              // length placeholder
            w.U32(frame);
            w.F64(time);
            w.F32(frameMs);
            w.F32(cpuMs);
            w.F32(gpuMs);
            w.F32(Time.timeScale);
            w.I64(monoUsed);
            w.I64(gcReserved);
            w.I64(gcAlloc);
            w.U8(RecordWriter.Sat8(d0));
            w.U8(RecordWriter.Sat8(d1));
            w.U8(RecordWriter.Sat8(d2));
            w.U8(RecordWriter.Sat8(fixedSteps));
            w.U8(FrameStats.Flags);
            w.U8(0);
            w.I32(FrameStats.Entities);
            w.I32(FrameStats.VisibleChunks);
            int dc = Counter(ref _drawCalls), bt = Counter(ref _batches), sp = Counter(ref _setPass);
            w.I32(dc);
            w.I32(bt);
            w.I32(sp);
            w.I32(Counter(ref _vertices));
            int countPos = w.Pos;
            w.U16(0);

            var ticks = Sections.Ticks;
            var calls = Sections.Calls;
            int written = 0;
            const float a = 0.05f; // EMA factor
            for (int i = 0; i < n; i++)
            {
                int c = calls[i];
                long t = ticks[i];
                float ms = (float)(t * Sections.TicksToMs);
                LastCalls[i] = c;
                LastMs[i] = ms;
                EmaMs[i] += (ms - EmaMs[i]) * a;
                EmaCalls[i] += (c - EmaCalls[i]) * a;
                if (c == 0 && t == 0) continue;
                w.U16((ushort)i);
                w.F32(ms);
                w.U32((uint)c);
                written++;
            }
            unsafe { fixed (byte* p = &w.Buf[countPos]) *(ushort*)p = (ushort)written; }
            FrameDiagnostics.Write(w, hasPrevious ? previous : -1, now, in wall, mainCpu, beforeFirstCpu, emitStart, emitEnd);
            w.PatchU32(0, (uint)w.Pos);

            Ring.Append(w.Buf, w.Pos, time);
            Exporter.OnFrameRecord(w.Buf, w.Pos);

            // ---- HUD values ----
            FrameMsHistory[HistoryCursor] = frameMs;
            HistoryCursor = (HistoryCursor + 1) % GraphFrames;
            FramesCommitted++;
            LastFrameMs = frameMs; LastCpuMs = cpuMs; LastGpuMs = gpuMs;
            LastMonoUsed = monoUsed; LastGcReserved = gcReserved; LastGcAlloc = gcAlloc;
            LastDrawCalls = dc; LastBatches = bt; LastSetPass = sp;

            Exporter.AfterFrame(time, frame, frameMs, isSpike);

            FrameStats.Flags = 0;
            Sections.ResetFrame();
            // Own cost, booked into the next frame's record.
            Sections.Add(_selfId, Stopwatch.GetTimestamp() - now);
        }

        private static void EnsureHudArrays(int n)
        {
            if (n <= EmaMs.Length) return;
            int size = Math.Max(n, EmaMs.Length * 2);
            Array.Resize(ref EmaMs, size);
            Array.Resize(ref EmaCalls, size);
            Array.Resize(ref LastCalls, size);
            Array.Resize(ref LastMs, size);
        }

        /// <summary>Average FPS and 1% low over the last <paramref name="frames"/> frames of the HUD history.</summary>
        public static void Stats(int frames, out float avgFps, out float onePctLowFps, out float maxMs)
        {
            frames = Math.Min(frames, (int)Math.Min(FramesCommitted, GraphFrames));
            avgFps = onePctLowFps = maxMs = 0;
            if (frames <= 0) return;
            var tmp = _sortBuf.Length >= frames ? _sortBuf : (_sortBuf = new float[frames]);
            double sum = 0;
            for (int i = 0; i < frames; i++)
            {
                float v = FrameMsHistory[(HistoryCursor - 1 - i + GraphFrames) % GraphFrames];
                tmp[i] = v;
                sum += v;
                if (v > maxMs) maxMs = v;
            }
            Array.Sort(tmp, 0, frames);
            int k = Math.Max(1, frames / 100);
            double worst = 0;
            for (int i = frames - k; i < frames; i++) worst += tmp[i];
            avgFps = sum > 0 ? (float)(1000.0 * frames / sum) : 0;
            onePctLowFps = worst > 0 ? (float)(1000.0 * k / worst) : 0;
        }

        private static float[] _sortBuf = new float[GraphFrames];
    }
}

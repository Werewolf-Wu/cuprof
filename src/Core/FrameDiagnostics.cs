using CuProf.Probes;

namespace CuProf.Core
{
    internal static class FrameDiagnostics
    {
        internal static void Write(RecordWriter writer, long startTick, long endTick, in FrameWallBreakdown wall,
            long mainThreadCpu100ns, long beforeFirstPhaseCpu100ns, long emitStartTick, long emitEndTick)
        {
            bool cpu = WindowsTiming.CpuEnabled;
            var callbacks = Sections.CallbackIds;
            if (EngineStages.Breakdown == null && !cpu && !WindowsTiming.EtwEnabled && callbacks.Count == 0) return;

            int callbackCount = 0;
            for (int i = 0; i < callbacks.Count; i++)
                if (Sections.Calls[callbacks[i]] > 0) callbackCount++;

            bool etw = emitStartTick >= 0;

            writer.U32(0x31414944); // DIA1
            writer.U8((byte)((wall.Valid ? 0x01 : 0) | (cpu ? 0x02 : 0) | (callbackCount > 0 ? 0x04 : 0) | (etw ? 0x08 : 0)));
            writer.I64(startTick);
            writer.I64(endTick);
            if (wall.Valid) WriteWall(writer, in wall);
            if (cpu)
            {
                writer.I64(mainThreadCpu100ns);
                writer.I64(beforeFirstPhaseCpu100ns);
            }
            if (callbackCount > 0)
            {
                writer.U16((ushort)callbackCount);
                for (int i = 0; i < callbacks.Count; i++)
                {
                    int id = callbacks[i];
                    if (Sections.Calls[id] == 0) continue;
                    writer.U16((ushort)id);
                    writer.I64(Sections.MaxCallbackTicks[id]);
                }
            }
            if (etw)
            {
                writer.I64(emitStartTick);
                writer.I64(emitEndTick);
            }
        }

        private static void WriteWall(RecordWriter writer, in FrameWallBreakdown wall)
        {
            writer.I64(wall.BeforeFirstPhaseTicks);
            writer.I64(wall.MeasuredChildrenTicks);
            writer.I64(wall.InsidePhaseGapsTicks);
            writer.I64(wall.BetweenPhasesTicks);
            writer.I64(wall.AfterLastPhaseTicks);
            writer.U8(wall.LongestGapKind);
            writer.U16(wall.FromPhase);
            writer.U16(wall.ToPhase);
            writer.I64(wall.GapStartOffsetTicks);
            writer.I64(wall.GapDurationTicks);
        }
    }
}

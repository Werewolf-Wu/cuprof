namespace CuProf.Core
{
    internal readonly struct FrameWallBreakdown
    {
        internal readonly bool Valid;
        internal readonly long BeforeFirstPhaseTicks;
        internal readonly long MeasuredChildrenTicks;
        internal readonly long InsidePhaseGapsTicks;
        internal readonly long BetweenPhasesTicks;
        internal readonly long AfterLastPhaseTicks;
        internal readonly byte LongestGapKind;
        internal readonly ushort FromPhase;
        internal readonly ushort ToPhase;
        internal readonly long GapStartOffsetTicks;
        internal readonly long GapDurationTicks;

        internal FrameWallBreakdown(long beforeFirstPhaseTicks, long measuredChildrenTicks, long insidePhaseGapsTicks,
            long betweenPhasesTicks, long afterLastPhaseTicks, byte longestGapKind, ushort fromPhase, ushort toPhase,
            long gapStartOffsetTicks, long gapDurationTicks)
        {
            Valid = true;
            BeforeFirstPhaseTicks = beforeFirstPhaseTicks;
            MeasuredChildrenTicks = measuredChildrenTicks;
            InsidePhaseGapsTicks = insidePhaseGapsTicks;
            BetweenPhasesTicks = betweenPhasesTicks;
            AfterLastPhaseTicks = afterLastPhaseTicks;
            LongestGapKind = longestGapKind;
            FromPhase = fromPhase;
            ToPhase = toPhase;
            GapStartOffsetTicks = gapStartOffsetTicks;
            GapDurationTicks = gapDurationTicks;
        }
    }

    internal sealed class FrameBreakdown
    {
        private const ushort UnknownPhase = ushort.MaxValue;

        private enum MarkerState : byte { Empty, InPhase, InChild, BetweenPhases, Invalid }
        private enum GapKind : byte { None, BeforeFirstPhase, InsidePhase, BetweenPhases, AfterLastPhase }

        private struct FrameState
        {
            internal MarkerState State;
            internal ushort PhaseId;
            internal ushort FirstPhaseId;
            internal int ChildIndex;
            internal long FirstTick;
            internal long LastTick;
            internal long MeasuredChildrenTicks;
            internal long InsidePhaseGapsTicks;
            internal long BetweenPhasesTicks;
            internal GapKind LongestGapKind;
            internal ushort GapFromPhase;
            internal ushort GapToPhase;
            internal long GapStartTick;
            internal long GapDurationTicks;
        }

        private readonly ushort _finalPhaseId;
        private FrameState _frame;

        internal FrameBreakdown(ushort finalPhaseId) => _finalPhaseId = finalPhaseId;

        // Read before EnterPhase to identify the first phase boundary of this frame.
        internal bool IsFirstPhase => _frame.State == MarkerState.Empty;

        internal void EnterPhase(ushort phaseId, long tick)
        {
            if (IsFirstPhase && phaseId <= _finalPhaseId)
            {
                _frame.FirstPhaseId = phaseId;
                _frame.FirstTick = tick;
            }
            // Unity reruns the whole FixedUpdate phase for each fixed step.
            else if (_frame.State == MarkerState.BetweenPhases && phaseId >= _frame.PhaseId && _frame.PhaseId != _finalPhaseId
                && phaseId <= _finalPhaseId && tick >= _frame.LastTick)
            {
                _frame.BetweenPhasesTicks += MeasureGap(GapKind.BetweenPhases, _frame.PhaseId, phaseId, _frame.LastTick, tick);
            }
            else
            {
                _frame.State = MarkerState.Invalid;
                return;
            }

            _frame.PhaseId = phaseId;
            _frame.LastTick = tick;
            _frame.State = MarkerState.InPhase;
        }

        internal void ExitPhase(ushort phaseId, long tick)
        {
            if (EndInsideGap(phaseId, tick))
                _frame.State = MarkerState.BetweenPhases;
        }

        internal void EnterChild(ushort phaseId, int childIndex, long tick)
        {
            if (!EndInsideGap(phaseId, tick)) return;
            _frame.ChildIndex = childIndex;
            _frame.State = MarkerState.InChild;
        }

        internal void ExitChild(ushort phaseId, int childIndex, long tick)
        {
            if (_frame.State != MarkerState.InChild || phaseId != _frame.PhaseId || childIndex != _frame.ChildIndex
                || tick < _frame.LastTick)
            {
                _frame.State = MarkerState.Invalid;
                return;
            }

            _frame.MeasuredChildrenTicks += tick - _frame.LastTick;
            _frame.LastTick = tick;
            _frame.State = MarkerState.InPhase;
        }

        internal FrameWallBreakdown Complete(long frameStartTick, long frameEndTick, bool hasPreviousFrame)
        {
            var wall = BuildWall(frameStartTick, frameEndTick, hasPreviousFrame);
            _frame = default;
            return wall;
        }

        private FrameWallBreakdown BuildWall(long frameStartTick, long frameEndTick, bool hasPreviousFrame)
        {
            if (!hasPreviousFrame || _frame.State != MarkerState.BetweenPhases || _frame.PhaseId != _finalPhaseId
                || _frame.FirstTick < frameStartTick || _frame.LastTick > frameEndTick
                || unchecked(frameEndTick - frameStartTick) < 0)
                return default;

            long before = MeasureGap(GapKind.BeforeFirstPhase, UnknownPhase, _frame.FirstPhaseId, frameStartTick, _frame.FirstTick);
            long after = MeasureGap(GapKind.AfterLastPhase, _frame.PhaseId, UnknownPhase, _frame.LastTick, frameEndTick);
            bool hasGap = _frame.LongestGapKind != GapKind.None;
            return new FrameWallBreakdown(before, _frame.MeasuredChildrenTicks, _frame.InsidePhaseGapsTicks,
                _frame.BetweenPhasesTicks, after, (byte)_frame.LongestGapKind,
                hasGap ? _frame.GapFromPhase : UnknownPhase, hasGap ? _frame.GapToPhase : UnknownPhase,
                hasGap ? _frame.GapStartTick - frameStartTick : 0, _frame.GapDurationTicks);
        }

        private bool EndInsideGap(ushort phaseId, long tick)
        {
            if (_frame.State != MarkerState.InPhase || phaseId != _frame.PhaseId || tick < _frame.LastTick)
            {
                _frame.State = MarkerState.Invalid;
                return false;
            }

            _frame.InsidePhaseGapsTicks += MeasureGap(GapKind.InsidePhase, phaseId, phaseId, _frame.LastTick, tick);
            _frame.LastTick = tick;
            return true;
        }

        private long MeasureGap(GapKind kind, ushort fromPhase, ushort toPhase, long startTick, long endTick)
        {
            long duration = endTick - startTick;
            // The before-first gap is measured at commit, after the other gaps have been observed.
            if (duration > _frame.GapDurationTicks
                || (duration == _frame.GapDurationTicks && duration > 0 && startTick < _frame.GapStartTick))
            {
                _frame.LongestGapKind = kind;
                _frame.GapFromPhase = fromPhase;
                _frame.GapToPhase = toPhase;
                _frame.GapStartTick = startTick;
                _frame.GapDurationTicks = duration;
            }

            return duration;
        }
    }
}

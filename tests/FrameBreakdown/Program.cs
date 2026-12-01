using System;
using CuProf.Core;

AccountsForRepeatedChildAndSkippedPhases();
AccountsForRepeatedPhase();
RejectsFirstCommit();
RejectsMalformedFramesAndRecovers();
TracksLongestGap();
Console.WriteLine("Frame breakdown tests passed.");

static void AccountsForRepeatedChildAndSkippedPhases()
{
    var breakdown = new FrameBreakdown(7);
    breakdown.EnterPhase(1, 300);
    Child(breakdown, 1, 0, 305, 325);
    breakdown.ExitPhase(1, 330);
    breakdown.EnterPhase(7, 350);
    Child(breakdown, 7, 0, 350, 360);
    Child(breakdown, 7, 0, 361, 380);
    breakdown.ExitPhase(7, 390);

    AssertWall("repeated child and skipped phases", breakdown.Complete(100, 400, true),
        (200, 49, 21, 20, 10), (1, ushort.MaxValue, 1, 0, 200));
}

static void AccountsForRepeatedPhase()
{
    var breakdown = new FrameBreakdown(7);
    breakdown.EnterPhase(3, 100);
    Child(breakdown, 3, 0, 105, 115);
    breakdown.ExitPhase(3, 120);
    breakdown.EnterPhase(3, 150);
    Child(breakdown, 3, 0, 153, 167);
    breakdown.ExitPhase(3, 170);
    EmptyPhase(breakdown, 7, 174, 177);
    AssertWall("paired executions of one fixed-step phase", breakdown.Complete(100, 180, true),
        (0, 24, 19, 34, 3), (3, 3, 3, 20, 30));
}

static void RejectsFirstCommit()
{
    var breakdown = new FrameBreakdown(7);
    EmptyPhase(breakdown, 7, 5, 20);
    AssertUnavailable("first commit", breakdown.Complete(-1, 25, false));

    EmptyPhase(breakdown, 7, 30, 40);
    AssertWall("first full frame has an empty phase", breakdown.Complete(25, 45, true),
        (5, 0, 10, 0, 5), (2, 7, 7, 5, 10));
}

static void RejectsMalformedFramesAndRecovers()
{
    RejectedThenRecovers("no final phase", b => EmptyPhase(b, 1, 120, 180));
    RejectedThenRecovers("final phase not closed", b => b.EnterPhase(7, 120));
    RejectedThenRecovers("final phase exit without enter", b =>
    {
        b.ExitPhase(7, 120);
        EmptyPhase(b, 7, 130, 140);
    });
    RejectedThenRecovers("child not closed", b =>
    {
        b.EnterPhase(7, 120);
        b.EnterChild(7, 0, 130);
        b.ExitPhase(7, 150);
    });
    RejectedThenRecovers("different child closes", b =>
    {
        b.EnterPhase(7, 120);
        b.EnterChild(7, 0, 130);
        b.ExitChild(7, 1, 140);
        b.ExitPhase(7, 150);
    });
    RejectedThenRecovers("phases out of order", b =>
    {
        EmptyPhase(b, 3, 120, 130);
        EmptyPhase(b, 1, 140, 150);
        EmptyPhase(b, 7, 160, 170);
    });
    RejectedThenRecovers("timestamp goes backward", b =>
    {
        b.EnterPhase(7, 120);
        Child(b, 7, 0, 130, 125);
        b.ExitPhase(7, 150);
    });
    RejectedThenRecovers("first marker before frame start", b => EmptyPhase(b, 7, 99, 150));
    RejectedThenRecovers("last marker after frame end", b => EmptyPhase(b, 7, 120, 401));
}

static void TracksLongestGap()
{
    var breakdown = new FrameBreakdown(7);
    EmptyPhase(breakdown, 7, 100, 100);
    AssertWall("zero-length gaps", breakdown.Complete(100, 100, true),
        (0, 0, 0, 0, 0), (0, ushort.MaxValue, ushort.MaxValue, 0, 0));

    EmptyPhase(breakdown, 7, 110, 120);
    AssertWall("before-first wins a tie even though it is measured at commit", breakdown.Complete(100, 130, true),
        (10, 0, 10, 0, 10), (1, ushort.MaxValue, 7, 0, 10));

    breakdown.EnterPhase(1, 130);
    Child(breakdown, 1, 0, 140, 150);
    breakdown.ExitPhase(1, 150);
    breakdown.EnterPhase(7, 160);
    Child(breakdown, 7, 0, 170, 180);
    breakdown.ExitPhase(7, 180);
    AssertWall("equal inside, between and after gaps keep the earliest", breakdown.Complete(130, 190, true),
        (0, 20, 20, 10, 10), (2, 1, 1, 0, 10));

    breakdown.EnterPhase(1, 195);
    Child(breakdown, 1, 0, 197, 208);
    breakdown.ExitPhase(1, 210);
    breakdown.EnterPhase(7, 218);
    Child(breakdown, 7, 0, 220, 229);
    Child(breakdown, 7, 1, 257, 280);
    breakdown.ExitPhase(7, 282);
    AssertWall("inside gap between children becomes longest", breakdown.Complete(190, 290, true),
        (5, 43, 36, 8, 8), (2, 7, 7, 39, 28));

    EmptyPhase(breakdown, 1, 290, 292);
    EmptyPhase(breakdown, 7, 300, 301);
    AssertWall("between phases is longest", breakdown.Complete(290, 303, true),
        (0, 0, 3, 8, 2), (3, 1, 7, 2, 8));

    EmptyPhase(breakdown, 7, 304, 306);
    AssertWall("after final phase is longest", breakdown.Complete(303, 311, true),
        (1, 0, 2, 0, 5), (4, 7, ushort.MaxValue, 3, 5));
}

static void RejectedThenRecovers(string scenario, Action<FrameBreakdown> mark)
{
    var breakdown = new FrameBreakdown(7);
    mark(breakdown);
    AssertUnavailable(scenario, breakdown.Complete(100, 400, true));

    breakdown.EnterPhase(7, 405);
    Child(breakdown, 7, 0, 406, 415);
    breakdown.ExitPhase(7, 420);
    AssertWall($"recovery after {scenario}", breakdown.Complete(400, 430, true),
        (5, 9, 6, 0, 10), (4, 7, ushort.MaxValue, 20, 10));
}

static void EmptyPhase(FrameBreakdown breakdown, ushort phaseId, long start, long end)
{
    breakdown.EnterPhase(phaseId, start);
    breakdown.ExitPhase(phaseId, end);
}

static void Child(FrameBreakdown breakdown, ushort phaseId, int childIndex, long start, long end)
{
    breakdown.EnterChild(phaseId, childIndex, start);
    breakdown.ExitChild(phaseId, childIndex, end);
}

static void AssertUnavailable(string scenario, FrameWallBreakdown wall)
{
    if (wall.Valid)
        throw new InvalidOperationException($"{scenario}: expected unavailable breakdown.");
}

static void AssertWall(string scenario, FrameWallBreakdown wall,
    (long Before, long Children, long Inside, long Between, long After) expectedTotals,
    (byte Kind, ushort From, ushort To, long Offset, long Duration) expectedGap)
{
    if (!wall.Valid)
        throw new InvalidOperationException($"{scenario}: expected a valid breakdown.");

    var totals = (wall.BeforeFirstPhaseTicks, wall.MeasuredChildrenTicks, wall.InsidePhaseGapsTicks,
        wall.BetweenPhasesTicks, wall.AfterLastPhaseTicks);
    if (totals != expectedTotals)
        throw new InvalidOperationException($"{scenario}: expected totals {expectedTotals}, got {totals}.");

    var gap = (wall.LongestGapKind, wall.FromPhase, wall.ToPhase, wall.GapStartOffsetTicks, wall.GapDurationTicks);
    if (gap != expectedGap)
        throw new InvalidOperationException($"{scenario}: expected longest gap {expectedGap}, got {gap}.");
}

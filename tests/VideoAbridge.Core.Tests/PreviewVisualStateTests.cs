using FluentAssertions;

namespace VideoAbridge.Core.Tests;

public class PreviewVisualStateTests
{
    private static (ExportPlan Plan, PreviewTimeMap Map) HardCutPlan()
    {
        var plan = new ExportPlan(
            [
                new TimeRange(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(10)),
                new TimeRange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30))
            ],
            [new ExportJoin(TransitionMode.HardCut, TimeSpan.Zero)],
            FadeFromBlackSeconds: null,
            FadeToBlackSeconds: null);
        return (plan, PreviewTimeMap.FromPlan(plan));
    }

    [Fact]
    public void EvaluateInDeletedGapJumpsToNextClipStart()
    {
        var (plan, map) = HardCutPlan();
        var state = PreviewVisualState.Evaluate(plan, map, TimeSpan.FromSeconds(15));
        state.JumpPrimaryTo.Should().Be(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void EvaluateInSecondClipDoesNotJumpBackToCut()
    {
        var (plan, map) = HardCutPlan();
        // Regression: earlier clip.End checks used to keep snapping back to 20s.
        var state = PreviewVisualState.Evaluate(plan, map, TimeSpan.FromSeconds(25));
        state.JumpPrimaryTo.Should().BeNull();
        state.PlayheadSourceTime.TotalSeconds.Should().BeApproximately(25, 1e-6);
        state.InCrossfade.Should().BeFalse();
    }

    [Fact]
    public void EvaluateNearEndOfFirstClipJumpsForward()
    {
        var (plan, map) = HardCutPlan();
        var state = PreviewVisualState.Evaluate(plan, map, TimeSpan.FromSeconds(9.99));
        state.JumpPrimaryTo.Should().Be(TimeSpan.FromSeconds(20));
    }

    private static (ExportPlan Plan, PreviewTimeMap Map) CrossfadePlan()
    {
        var plan = new ExportPlan(
            [
                new TimeRange(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(10)),
                new TimeRange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30))
            ],
            [new ExportJoin(TransitionMode.Crossfade, TimeSpan.FromSeconds(2))],
            FadeFromBlackSeconds: null,
            FadeToBlackSeconds: null);
        return (plan, PreviewTimeMap.FromPlan(plan));
    }

    [Fact]
    public void EvaluateCrossfadeCoversFullOutgoingTail()
    {
        var (plan, map) = CrossfadePlan();
        // Last moments of outgoing tail (clipEnd=10) must stay in XF — not jump early.
        var nearEnd = PreviewVisualState.Evaluate(plan, map, TimeSpan.FromSeconds(9.99));
        nearEnd.InCrossfade.Should().BeTrue();
        nearEnd.JumpPrimaryTo.Should().BeNull();
        nearEnd.IncomingOpacity.Should().BeApproximately(0.995, 1e-3);

        var atEnd = PreviewVisualState.Evaluate(plan, map, TimeSpan.FromSeconds(10));
        atEnd.InCrossfade.Should().BeFalse();
        atEnd.JumpPrimaryTo.Should().Be(TimeSpan.FromSeconds(22));
    }

    [Fact]
    public void TryGetCrossfadePrefetchWithinLeadReturnsIncomingStart()
    {
        var (plan, _) = CrossfadePlan();
        // soloEnd = 10 - 2 = 8; at t=7.2 with 1s lead → prefetch
        var ok = PreviewVisualState.TryGetCrossfadePrefetch(
            plan,
            TimeSpan.FromSeconds(7.2),
            TimeSpan.FromSeconds(1),
            out var incoming,
            out var until);
        ok.Should().BeTrue();
        incoming.Should().Be(TimeSpan.FromSeconds(20));
        until.TotalSeconds.Should().BeApproximately(0.8, 1e-6);
    }

    [Fact]
    public void TryGetCrossfadePrefetchFarFromXfReturnsFalse()
    {
        var (plan, _) = CrossfadePlan();
        var ok = PreviewVisualState.TryGetCrossfadePrefetch(
            plan,
            TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(1),
            out _,
            out _);
        ok.Should().BeFalse();
    }

    [Fact]
    public void TryGetCrossfadePrefetchHardCutReturnsFalse()
    {
        var (plan, _) = HardCutPlan();
        var ok = PreviewVisualState.TryGetCrossfadePrefetch(
            plan,
            TimeSpan.FromSeconds(9.5),
            TimeSpan.FromSeconds(1),
            out _,
            out _);
        ok.Should().BeFalse();
    }
}

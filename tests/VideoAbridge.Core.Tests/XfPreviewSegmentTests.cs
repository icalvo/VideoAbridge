using FluentAssertions;

namespace VideoAbridge.Core.Tests;

public class XfPreviewSegmentTests
{
    [Fact]
    public void CreatePlanUsesOutgoingTailAndIncomingHead()
    {
        var outgoing = new TimeRange(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(10));
        var incoming = new TimeRange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
        var d = TimeSpan.FromSeconds(2);
        var plan = XfPreviewSegment.CreatePlan(outgoing, incoming, d);

        plan.Clips.Should().HaveCount(2);
        plan.Clips[0].Should().Be(new TimeRange(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(10)));
        plan.Clips[1].Should().Be(new TimeRange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(22)));
        plan.JoinsBetweenClips.Should().ContainSingle()
            .Which.Should().Be(new ExportJoin(TransitionMode.Crossfade, d));
        plan.FadeFromBlackSeconds.Should().BeNull();
        plan.FadeToBlackSeconds.Should().BeNull();
    }

    [Fact]
    public void FromExportPlanSkipsHardCuts()
    {
        var plan = new ExportPlan(
            [
                new TimeRange(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(10)),
                new TimeRange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30)),
                new TimeRange(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(50))
            ],
            [
                new ExportJoin(TransitionMode.Crossfade, TimeSpan.FromSeconds(1)),
                new ExportJoin(TransitionMode.HardCut, TimeSpan.Zero)
            ],
            null,
            null);

        var segments = XfPreviewSegment.FromExportPlan(plan);
        segments.Should().HaveCount(1);
        segments[0].Key.Crossfade.Should().Be(TimeSpan.FromSeconds(1));
        segments[0].Key.OutgoingEnd.Should().Be(TimeSpan.FromSeconds(10));
        segments[0].Key.IncomingStart.Should().Be(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void FileNameIsStable()
    {
        var key = new XfPreviewSegmentKey(
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(1.5));
        key.FileName.Should().Be("xf_10000_20000_1500.mp4");
    }

    [Fact]
    public void TryGetOutgoingXfInSoloReturnsPostXfParkTime()
    {
        var plan = new ExportPlan(
            [
                new TimeRange(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(10)),
                new TimeRange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30))
            ],
            [new ExportJoin(TransitionMode.Crossfade, TimeSpan.FromSeconds(2))],
            null,
            null);

        // soloEnd = 8; mid-solo should resolve outgoing XF.
        var ok = XfPreviewSegment.TryGetOutgoingXfInSolo(
            plan,
            TimeSpan.FromSeconds(4),
            out var key,
            out var postXf,
            out var soloStart,
            out var soloEnd);
        ok.Should().BeTrue();
        key.OutgoingEnd.Should().Be(TimeSpan.FromSeconds(10));
        key.IncomingStart.Should().Be(TimeSpan.FromSeconds(20));
        postXf.Should().Be(TimeSpan.FromSeconds(22));
        soloStart.Should().Be(TimeSpan.Zero);
        soloEnd.Should().Be(TimeSpan.FromSeconds(8));

        XfPreviewSegment.TryGetOutgoingXfInSolo(
                plan,
                TimeSpan.FromSeconds(9),
                out _,
                out _,
                out _,
                out _)
            .Should().BeFalse(); // already in XF tail
    }

    [Fact]
    public void ShouldDeferOutgoingXfPreloadOnlyWhilePlayingEarlyInLongSolo()
    {
        var soloStart = TimeSpan.FromSeconds(2);
        var longSoloEnd = TimeSpan.FromSeconds(5); // 3s solo
        var shortSoloEnd = TimeSpan.FromSeconds(2.8); // 0.8s solo

        XfPreviewSegment.ShouldDeferOutgoingXfPreload(
                soloStart,
                soloStart,
                longSoloEnd,
                isPlaying: true)
            .Should().BeTrue();

        XfPreviewSegment.ShouldDeferOutgoingXfPreload(
                soloStart + TimeSpan.FromMilliseconds(499),
                soloStart,
                longSoloEnd,
                isPlaying: true)
            .Should().BeTrue();

        XfPreviewSegment.ShouldDeferOutgoingXfPreload(
                soloStart + TimeSpan.FromMilliseconds(500),
                soloStart,
                longSoloEnd,
                isPlaying: true)
            .Should().BeFalse();

        XfPreviewSegment.ShouldDeferOutgoingXfPreload(
                soloStart,
                soloStart,
                longSoloEnd,
                isPlaying: false)
            .Should().BeFalse();

        XfPreviewSegment.ShouldDeferOutgoingXfPreload(
                soloStart,
                soloStart,
                shortSoloEnd,
                isPlaying: true)
            .Should().BeFalse();
    }

    [Fact]
    public void ShouldDeferPostCutSourceParkOnlyForLongCrossfades()
    {
        XfPreviewSegment.ShouldDeferPostCutSourcePark(TimeSpan.FromSeconds(1))
            .Should().BeFalse();
        XfPreviewSegment.ShouldDeferPostCutSourcePark(TimeSpan.FromSeconds(1.001))
            .Should().BeTrue();
        XfPreviewSegment.ShouldDeferPostCutSourcePark(TimeSpan.FromMilliseconds(500))
            .Should().BeFalse();
    }

    [Fact]
    public void TryResolveAtPrimaryTimeScrubProgress()
    {
        var plan = new ExportPlan(
            [
                new TimeRange(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(10)),
                new TimeRange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30))
            ],
            [new ExportJoin(TransitionMode.Crossfade, TimeSpan.FromSeconds(2))],
            null,
            null);

        XfPreviewSegment.TryResolveAtPrimaryTime(plan, TimeSpan.FromSeconds(9), out _, out var u)
            .Should().BeTrue();
        u.Should().BeApproximately(0.5, 1e-6);
    }
}

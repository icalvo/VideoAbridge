using System.Collections.Immutable;
using System.Globalization;
using VideoAbridge.Core.Editing;
using VideoAbridge.Core.Export;

namespace VideoAbridge.Core.Preview;

/// <summary>Identity of a pre-rendered Preview crossfade clip.</summary>
public readonly record struct XfPreviewSegmentKey(
    TimeSpan OutgoingEnd,
    TimeSpan IncomingStart,
    TimeSpan Crossfade)
{
    public string FileName
    {
        get
        {
            static string Ms(TimeSpan t) =>
                ((long)Math.Round(t.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);
            return $"xf_{Ms(OutgoingEnd)}_{Ms(IncomingStart)}_{Ms(Crossfade)}.mp4";
        }
    }
}

/// <summary>Builds the mini <see cref="ExportPlan"/> used to encode one Preview XF clip.</summary>
public static class XfPreviewSegment
{
    /// <summary>
    /// Two pads of length <paramref name="crossfade"/> (outgoing tail + incoming head) joined with xfade.
    /// </summary>
    public static ExportPlan CreatePlan(
        TimeRange outgoingKept,
        TimeRange incomingKept,
        TimeSpan crossfade)
    {
        if (crossfade <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(crossfade), "Crossfade must be positive.");

        if (outgoingKept.Duration < crossfade || incomingKept.Duration < crossfade)
        {
            throw new ArgumentException(
                "Adjacent kept sections are shorter than the crossfade.",
                nameof(crossfade));
        }

        var outgoingPad = new TimeRange(outgoingKept.End - crossfade, outgoingKept.End);
        var incomingPad = new TimeRange(incomingKept.Start, incomingKept.Start + crossfade);
        return new ExportPlan(
            [outgoingPad, incomingPad],
            [new ExportJoin(TransitionMode.Crossfade, crossfade)],
            FadeFromBlackSeconds: null,
            FadeToBlackSeconds: null);
    }

    public static XfPreviewSegmentKey KeyFor(
        TimeRange outgoingKept,
        TimeRange incomingKept,
        TimeSpan crossfade) =>
        new(outgoingKept.End, incomingKept.Start, crossfade);

    /// <summary>All crossfade joins in an export plan as cache keys + encode plans.</summary>
    public static ImmutableArray<(XfPreviewSegmentKey Key, ExportPlan Plan)> FromExportPlan(ExportPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Clips.Count < 2)
            return [];

        var list = ImmutableArray.CreateBuilder<(XfPreviewSegmentKey, ExportPlan)>();
        for (var i = 0; i < plan.JoinsBetweenClips.Count; i++)
        {
            var join = plan.JoinsBetweenClips[i];
            if (join.Mode != TransitionMode.Crossfade || join.Crossfade <= TimeSpan.Zero)
                continue;

            var outgoing = plan.Clips[i];
            var incoming = plan.Clips[i + 1];
            var key = KeyFor(outgoing, incoming, join.Crossfade);
            list.Add((key, CreatePlan(outgoing, incoming, join.Crossfade)));
        }

        return list.ToImmutable();
    }

    /// <summary>
    /// When <paramref name="primarySourceTime"/> is in an outgoing XF tail, returns that segment key
    /// and the progress <c>u</c> in [0,1].
    /// </summary>
    public static bool TryResolveAtPrimaryTime(
        ExportPlan plan,
        TimeSpan primarySourceTime,
        out XfPreviewSegmentKey key,
        out double progress01)
    {
        ArgumentNullException.ThrowIfNull(plan);
        key = default;
        progress01 = 0;

        var t = primarySourceTime.TotalSeconds;
        const double eps = PreviewVisualState.FrameEpsilonSeconds;

        for (var i = 0; i < plan.JoinsBetweenClips.Count; i++)
        {
            var join = plan.JoinsBetweenClips[i];
            if (join.Mode != TransitionMode.Crossfade || join.Crossfade <= TimeSpan.Zero)
                continue;

            var outgoingXf = join.Crossfade.TotalSeconds;
            var incomingXf = i > 0
                && plan.JoinsBetweenClips[i - 1].Mode == TransitionMode.Crossfade
                && plan.JoinsBetweenClips[i - 1].Crossfade > TimeSpan.Zero
                    ? plan.JoinsBetweenClips[i - 1].Crossfade.TotalSeconds
                    : 0;

            var clip = plan.Clips[i];
            var soloStart = clip.Start.TotalSeconds + incomingXf;
            var soloEnd = clip.End.TotalSeconds - outgoingXf;
            if (soloEnd < soloStart)
                soloEnd = soloStart;

            if (t < soloEnd - eps || t >= clip.End.TotalSeconds)
                continue;

            var u = (t - soloEnd) / outgoingXf;
            progress01 = Math.Clamp(u, 0, 1);
            key = KeyFor(clip, plan.Clips[i + 1], join.Crossfade);
            return true;
        }

        return false;
    }

    /// <summary>
    /// When primary is in a kept solo that has an outgoing crossfade, returns that XF key and the
    /// post-XF source time (start of the next kept solo) so Preview can preload the clip and park
    /// the source player before the dissolve begins.
    /// </summary>
    public static bool TryGetOutgoingXfInSolo(
        ExportPlan plan,
        TimeSpan primarySourceTime,
        out XfPreviewSegmentKey key,
        out TimeSpan postXfSourceTime)
    {
        ArgumentNullException.ThrowIfNull(plan);
        key = default;
        postXfSourceTime = default;

        var t = primarySourceTime.TotalSeconds;
        const double eps = PreviewVisualState.FrameEpsilonSeconds;

        for (var i = 0; i < plan.JoinsBetweenClips.Count; i++)
        {
            var join = plan.JoinsBetweenClips[i];
            if (join.Mode != TransitionMode.Crossfade || join.Crossfade <= TimeSpan.Zero)
                continue;

            var outgoingXf = join.Crossfade.TotalSeconds;
            var incomingXf = i > 0
                && plan.JoinsBetweenClips[i - 1].Mode == TransitionMode.Crossfade
                && plan.JoinsBetweenClips[i - 1].Crossfade > TimeSpan.Zero
                    ? plan.JoinsBetweenClips[i - 1].Crossfade.TotalSeconds
                    : 0;

            var clip = plan.Clips[i];
            var soloStart = clip.Start.TotalSeconds + incomingXf;
            var soloEnd = clip.End.TotalSeconds - outgoingXf;
            if (soloEnd < soloStart)
                soloEnd = soloStart;

            if (t < soloStart - eps || t >= soloEnd - eps)
                continue;

            key = KeyFor(clip, plan.Clips[i + 1], join.Crossfade);
            postXfSourceTime = key.IncomingStart + key.Crossfade;
            return true;
        }

        return false;
    }

    /// <summary>Source time where Preview resumes after the dissolve (next kept solo start).</summary>
    public static TimeSpan PostXfSourceTime(XfPreviewSegmentKey key) =>
        key.IncomingStart + key.Crossfade;
}

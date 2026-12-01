using VideoAbridge.Core.Editing;
using VideoAbridge.Core.Outcome;
using VideoAbridge.Core.Preview;
using VideoAbridge.ViewModels;

namespace VideoAbridge.Services;

/// <summary>Sticky move modes, playhead jumps/nudges, and timeline focus sync.</summary>
internal sealed class PlayheadNavigator(IPlayheadNavigatorHost host)
{
    private readonly IPlayheadNavigatorHost _host = host;
    private PlayheadMoveMode _editMoveMode = PlayheadMoveMode.Marker;

    /// <summary>Select sticky Left/Right mode (keys 5–9). Marker is ignored in Preview.</summary>
    public void SetMoveMode(PlayheadMoveMode mode)
    {
        if (!_host.HasVideoLoaded)
            return;
        if (_host.IsPreviewMode && mode == PlayheadMoveMode.Marker)
            return;

        _host.PlayheadMoveMode = mode;
        if (!_host.IsPreviewMode)
            _editMoveMode = mode;
    }

    /// <summary>Seek-and-pause by the sticky move mode. Returns true if the playhead moved.</summary>
    public bool MoveByMode(int direction)
    {
        if (!_host.HasVideoLoaded || direction == 0)
            return false;

        return _host.PlayheadMoveMode switch
        {
            PlayheadMoveMode.Marker => JumpToMarker(direction),
            PlayheadMoveMode.Cut => _host.IsPreviewMode
                ? JumpToOverlay(direction)
                : JumpToCutCenter(direction),
            PlayheadMoveMode.Frame => NudgeByMode(direction, _host.FrameStep),
            PlayheadMoveMode.Second => NudgeByMode(direction, TimeSpan.FromSeconds(1)),
            PlayheadMoveMode.TenSeconds => NudgeByMode(direction, TimeSpan.FromSeconds(10)),
            _ => false,
        };
    }

    /// <summary>
    /// Nudge selected manual markers by the sticky move mode (Ctrl+Left/Right).
    /// Marker and Cut modes are disabled. Cut selection moves its delimiting manual markers.
    /// On failure, shows a warning with the reason.
    /// </summary>
    public bool MoveSelectionByMode(int direction)
    {
        if (direction == 0)
            return false;

        if (GetMoveSelectionByModeBlockReason(direction, out var targets, out var delta) is { } reason)
        {
            _host.ReportError(reason);
            return false;
        }

        _host.PauseIfPlaying();

        var ordered = direction > 0
            ? targets.OrderByDescending(m => m.Time)
            : targets.OrderBy(m => m.Time);

        Result<Timeline> result = _host.Timeline!;
        foreach (var marker in ordered)
        {
            var id = marker.Id;
            var newTime = marker.Time + delta;
            result = result.Bind(t => t.MoveMarker(id, newTime));
        }

        var moved = false;
        result.Match(
            timeline =>
            {
                if (ReferenceEquals(timeline, _host.Timeline))
                {
                    _host.ReportError("Selection could not be moved further.");
                    return;
                }

                _host.ApplyTimelineEdit(result);
                moved = true;
            },
            error => _host.ReportError(error.Message));
        return moved;
    }

    public void SyncMoveModeForPreview(bool enteringPreview)
    {
        if (enteringPreview)
        {
            if (_host.PlayheadMoveMode == PlayheadMoveMode.Marker)
                _host.PlayheadMoveMode = PlayheadMoveMode.Cut;
            return;
        }

        _host.PlayheadMoveMode = _editMoveMode;
    }

    public bool JumpToMarker(int direction)
    {
        if (_host.IsPreviewMode || _host.Timeline is null)
            return false;

        var markers = BuildMarkerLane();
        var target = direction < 0
            ? TimelineFocusNavigation.PreviousMarkerTime(_host.Playhead, markers)
            : TimelineFocusNavigation.NextMarkerTime(_host.Playhead, markers);
        if (target is not { } time)
            return false;

        _host.PauseIfPlaying();
        _host.SeekPlayhead(time);
        return true;
    }

    public bool JumpToCutCenter(int direction)
    {
        if (_host.IsPreviewMode || _host.Timeline is null)
            return false;

        var runs = BuildDeletedRunLane();
        var target = direction < 0
            ? TimelineFocusNavigation.PreviousCutCenter(_host.Playhead, runs)
            : TimelineFocusNavigation.NextCutCenter(_host.Playhead, runs);
        if (target is not { } time)
            return false;

        _host.PauseIfPlaying();
        _host.SeekPlayhead(time);
        return true;
    }

    public bool JumpToOverlay(int direction)
    {
        if (!_host.IsPreviewMode || _host.PreviewLayout is not { } layout)
            return false;

        var targets = PreviewOverlayNavigation.SeekTargets(layout.Overlays);
        var target = direction < 0
            ? PreviewOverlayNavigation.Previous(_host.AbridgedPlayhead, targets)
            : PreviewOverlayNavigation.Next(_host.AbridgedPlayhead, targets);
        if (target is not { } time)
            return false;

        _host.PauseIfPlaying();
        _host.SeekAbridgedPlayhead(time);
        return true;
    }

    public void ActivateTimelineFocus(bool extendSelection)
    {
        if (_host.IsPreviewMode || _host.Timeline is null || _host.FocusedTimelineItemId is not { } focus)
            return;

        if (focus is MarkerId markerId)
            _host.ToggleMarkerSelection(markerId, extendSelection);
        else if (focus is DeletedRunId runId)
            _host.SelectDeletedRun(runId);
    }

    public void SyncFocusFromPlayhead()
    {
        if (_host.Timeline is null || _host.IsPreviewMode)
        {
            _host.FocusedTimelineItemId = null;
            return;
        }

        foreach (var marker in _host.Timeline.Markers)
        {
            if (marker.Time == _host.Playhead)
            {
                _host.FocusedTimelineItemId = marker.Id;
                return;
            }
        }

        foreach (var run in _host.Timeline.GetDeletedRuns())
        {
            if (run.Range.Contains(_host.Playhead))
            {
                _host.FocusedTimelineItemId = run.Id;
                return;
            }
        }

        _host.FocusedTimelineItemId = null;
    }

    public void SeekPlayheadToMarker(MarkerId markerId)
    {
        if (_host.Timeline is null)
            return;

        var marker = _host.Timeline.Markers.FirstOrDefault(m => m.Id == markerId);
        if (marker is null)
            return;

        _host.SeekPlayhead(marker.Time);
    }

    private bool NudgeByMode(int direction, TimeSpan step)
    {
        _host.PauseIfPlaying();

        var delta = direction < 0 ? -step : step;
        if (_host.IsPreviewMode)
        {
            if (_host.PreviewMap is null)
                return false;

            var next = _host.AbridgedPlayhead + delta;
            if (next < TimeSpan.Zero)
                next = TimeSpan.Zero;
            else if (next > _host.PreviewMap.AbridgedDuration)
                next = _host.PreviewMap.AbridgedDuration;
            if (next == _host.AbridgedPlayhead)
                return false;

            _host.SeekAbridgedPlayhead(next);
            return true;
        }

        if (_host.Timeline is null)
            return false;

        var nextSource = _host.Playhead + delta;
        if (nextSource < TimeSpan.Zero)
            nextSource = TimeSpan.Zero;
        else if (nextSource > _host.Timeline.Duration)
            nextSource = _host.Timeline.Duration;
        if (nextSource == _host.Playhead)
            return false;

        _host.SeekPlayhead(nextSource);
        return true;
    }

    private string? GetMoveSelectionByModeBlockReason(
        int direction,
        out List<Marker> targets,
        out TimeSpan delta)
    {
        targets = [];
        delta = default;

        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (_host.IsPreviewMode)
            return "Switch to Edit to nudge the selection.";
        if (_host.PlayheadMoveMode is PlayheadMoveMode.Marker or PlayheadMoveMode.Cut)
            return "Selection nudge is disabled in Marker and Cut move modes. Press 7–9 for frame or time.";

        if (GetManualMarkersForSelectionMove(out targets) is { } selectionReason)
            return selectionReason;

        delta = _host.PlayheadMoveMode switch
        {
            PlayheadMoveMode.Frame => direction < 0 ? -_host.FrameStep : _host.FrameStep,
            PlayheadMoveMode.Second => TimeSpan.FromSeconds(direction < 0 ? -1 : 1),
            PlayheadMoveMode.TenSeconds => TimeSpan.FromSeconds(direction < 0 ? -10 : 10),
            _ => TimeSpan.Zero,
        };

        if (delta == TimeSpan.Zero)
            return "Nothing to move for the current move mode.";

        return null;
    }

    private string? GetManualMarkersForSelectionMove(out List<Marker> targets)
    {
        targets = [];
        if (_host.Timeline is null)
            return "Open a video to begin.";

        if (_host.SelectedDeletedRunId is { } runId)
        {
            if (!_host.Timeline.TryGetDeletedRunBoundaries(runId, out var leftId, out var rightId))
                return "Could not resolve the selected cut’s boundaries.";

            foreach (var id in new[] { leftId, rightId })
            {
                if (id == MarkerId.StartBound || id == MarkerId.EndBound)
                    continue;
                var marker = _host.Timeline.Markers.FirstOrDefault(m => m.Id == id);
                if (marker is not null && marker.Source == MarkerSource.User)
                    targets.Add(marker);
            }

            return targets.Count == 0
                ? "This cut has no movable manual boundary markers."
                : null;
        }

        if (_host.SelectedMarkerIds.Count == 0)
            return "Select a manual marker or a cut to nudge.";

        var sawSceneOnly = false;
        foreach (var id in _host.SelectedMarkerIds)
        {
            var marker = _host.Timeline.Markers.FirstOrDefault(m => m.Id == id);
            if (marker is null)
                continue;
            if (marker.Source == MarkerSource.User)
                targets.Add(marker);
            else
                sawSceneOnly = true;
        }

        if (targets.Count > 0)
            return null;

        return sawSceneOnly
            ? "Only manual markers can be nudged (scene-detect markers stay fixed)."
            : "Select a manual marker or a cut to nudge.";
    }

    private List<(TimelineItemId Id, TimeSpan Time)> BuildMarkerLane()
    {
        if (_host.Timeline is null)
            return [];

        return [.. _host.Timeline.Markers
            .OrderBy(m => m.Time)
            .Select(m => ((TimelineItemId)m.Id, m.Time))];
    }

    private List<(TimelineItemId Id, TimeSpan Start, TimeSpan End)> BuildDeletedRunLane()
    {
        if (_host.Timeline is null)
            return [];

        return [.. _host.Timeline.GetDeletedRuns()
            .OrderBy(r => r.Range.Start)
            .Select(r => ((TimelineItemId)r.Id, r.Range.Start, r.Range.End))];
    }
}

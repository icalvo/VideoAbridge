using System.Diagnostics.CodeAnalysis;
using VideoAbridge.Core.Editing;
using VideoAbridge.Core.Outcome;

namespace VideoAbridge.Services;

/// <summary>Edit-mode marker / section mutations and selection helpers.</summary>
internal sealed class TimelineEditActions(ITimelineEditActionsHost host)
{
    private readonly ITimelineEditActionsHost _host = host;

    public void AddMarkerAtPlayhead()
    {
        if (_host.Timeline is null)
            return;

        var id = MarkerId.New();
        _host.ApplyTimelineEdit(_host.Timeline.AddMarker(_host.Playhead, MarkerSource.User, id));
        if (_host.Timeline is null || _host.Timeline.Markers.All(m => m.Id != id))
            return;

        _host.ClearMarkerSelection();
        _host.SelectedMarkerIds.Add(id);
        _host.SyncFocusFromPlayhead();
    }

    public string? GetAddMarkerBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (_host.Playhead <= TimeSpan.Zero || _host.Playhead >= _host.Timeline.Duration)
            return "Move the playhead inside the video to add a marker.";
        if (_host.Timeline.Markers.Any(m => AbsDiff(m.Time, _host.Playhead) <= Timeline.MarkerEpsilon))
            return "A marker already exists near the playhead.";
        return null;
    }

    public void ToggleMarkerSelection(MarkerId markerId, bool extendSelection = false)
    {
        _host.SelectedDeletedRunId = null;

        IReadOnlyDictionary<MarkerId, TimeSpan> markerTimes = _host.Timeline is null
            ? []
            : _host.Timeline.Markers.ToDictionary(m => m.Id, m => m.Time);

        var next = MarkerSelection.ApplyClick(
            _host.SelectedMarkerIds.ToList(),
            markerId,
            extendSelection,
            markerTimes);

        _host.SelectedMarkerIds.Clear();
        foreach (var id in next)
            _host.SelectedMarkerIds.Add(id);

        if (_host.SelectedMarkerIds.Contains(markerId))
            _host.SeekPlayheadToMarker(markerId);
        else
            _host.SyncFocusFromPlayhead();
    }

    public void MoveMarkerToPlayhead()
    {
        if (_host.Timeline is null || !TryGetNearestSelectedManualMarker(out var marker))
            return;

        _host.ApplyTimelineEdit(_host.Timeline.MoveMarker(marker.Id, _host.Playhead));
    }

    public string? GetMoveMarkerToPlayheadBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (_host.IsPlaying)
            return "Stop playback to move a marker.";
        if (_host.SelectedMarkerIds.Count is not (1 or 2))
            return "Select one or two markers (moves the nearest manual marker).";
        if (!TryGetNearestSelectedManualMarker(out var marker))
            return "Select at least one manual marker to move.";
        if (AbsDiff(marker.Time, _host.Playhead) <= Timeline.MarkerEpsilon)
            return "Marker is already at the playhead.";

        return _host.Timeline.GetMoveMarkerBlockReason(marker.Id, _host.Playhead);
    }

    public void DeleteMarker()
    {
        if (_host.Timeline is null || _host.SelectedMarkerIds.Count != 1)
            return;

        var id = _host.SelectedMarkerIds[0];
        _host.ApplyTimelineEdit(_host.Timeline.RemoveMarker(id));
        _host.SelectedMarkerIds.Remove(id);
    }

    public string? GetDeleteMarkerBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (_host.SelectedMarkerIds.Count != 1)
            return "Select a single marker to delete.";
        return _host.Timeline.GetRemoveMarkerBlockReason(_host.SelectedMarkerIds[0]);
    }

    public void DropSection()
    {
        if (_host.Timeline is null || !TryGetDropRestoreRange(out var left, out var right))
            return;

        _host.ApplyTimelineEdit(_host.Timeline.DeleteBetween(left, right));
    }

    public string? GetDropSectionBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (TryGetOrderedSelectedMarkerIds(out var left, out var right))
        {
            return _host.Timeline.RangeContainsSegment(left, right, isDeleted: false)
                ? null
                : "The selected range is already dropped.";
        }

        if (_host.SelectedMarkerIds.Count != 0)
            return "Select two markers, or clear selection and place the playhead between boundaries.";
        if (!_host.Timeline.TryGetSurroundingBoundaries(_host.Playhead, out left, out right))
            return "Move the playhead between boundaries (not on a marker) to drop that section.";
        if (!_host.Timeline.RangeContainsSegment(left, right, isDeleted: false))
            return "The section under the playhead is already dropped.";
        return null;
    }

    public void RestoreSection()
    {
        if (_host.Timeline is null)
            return;

        if (_host.SelectedDeletedRunId is { } runId)
        {
            _host.ApplyTimelineEdit(_host.Timeline.RestoreDeletedRun(runId));
            _host.SelectedDeletedRunId = null;
            return;
        }

        if (!TryGetDropRestoreRange(out var left, out var right))
            return;

        _host.ApplyTimelineEdit(_host.Timeline.RestoreBetween(left, right));
    }

    public string? GetRestoreSectionBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (_host.SelectedDeletedRunId is { } runId)
        {
            return _host.Timeline.GetDeletedRuns().Any(r => r.Id == runId)
                ? null
                : "Select a deleted section, or place the playhead in one.";
        }

        if (TryGetOrderedSelectedMarkerIds(out var left, out var right))
        {
            return _host.Timeline.RangeContainsSegment(left, right, isDeleted: true)
                ? null
                : "The selected range has nothing deleted to restore.";
        }

        if (_host.SelectedMarkerIds.Count != 0)
            return "Select a deleted section, two markers that bound one, or clear selection and place the playhead in a dropped section.";
        if (!_host.Timeline.TryGetSurroundingBoundaries(_host.Playhead, out left, out right))
            return "Move the playhead into a dropped section (not on a marker) to restore it.";
        if (!_host.Timeline.RangeContainsSegment(left, right, isDeleted: true))
            return "The section under the playhead is not dropped.";
        return null;
    }

    public void DropSectionFromStart()
    {
        if (_host.Timeline is null || !TryGetLeftmostSelectedMarkerId(out var left))
            return;

        _host.ApplyTimelineEdit(_host.Timeline.DeleteBetween(MarkerId.StartBound, left));
    }

    public string? GetDropSectionFromStartBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (!TryGetLeftmostSelectedMarkerId(out var left))
            return "Select one or two markers.";
        if (!_host.Timeline.RangeContainsSegment(MarkerId.StartBound, left, isDeleted: false))
            return "Everything before the selection is already dropped.";
        return null;
    }

    public void DropSectionToEnd()
    {
        if (_host.Timeline is null || !TryGetRightmostSelectedMarkerId(out var right))
            return;

        _host.ApplyTimelineEdit(_host.Timeline.DeleteBetween(right, MarkerId.EndBound));
    }

    public string? GetDropSectionToEndBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (!TryGetRightmostSelectedMarkerId(out var right))
            return "Select one or two markers.";
        if (!_host.Timeline.RangeContainsSegment(right, MarkerId.EndBound, isDeleted: false))
            return "Everything after the selection is already dropped.";
        return null;
    }

    public void RestoreSectionFromStart()
    {
        if (_host.Timeline is null || !TryGetLeftmostSelectedMarkerId(out var left))
            return;

        _host.ApplyTimelineEdit(_host.Timeline.RestoreBetween(MarkerId.StartBound, left));
    }

    public string? GetRestoreSectionFromStartBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (!TryGetLeftmostSelectedMarkerId(out var left))
            return "Select one or two markers.";
        if (!_host.Timeline.RangeContainsSegment(MarkerId.StartBound, left, isDeleted: true))
            return "Nothing before the selection is deleted.";
        return null;
    }

    public void RestoreSectionToEnd()
    {
        if (_host.Timeline is null || !TryGetRightmostSelectedMarkerId(out var right))
            return;

        _host.ApplyTimelineEdit(_host.Timeline.RestoreBetween(right, MarkerId.EndBound));
    }

    public string? GetRestoreSectionToEndBlockReason()
    {
        if (_host.Timeline is null)
            return "Open a video to begin.";
        if (!TryGetRightmostSelectedMarkerId(out var right))
            return "Select one or two markers.";
        if (!_host.Timeline.RangeContainsSegment(right, MarkerId.EndBound, isDeleted: true))
            return "Nothing after the selection is deleted.";
        return null;
    }

    public void SelectDeletedRun(DeletedRunId runId)
    {
        _host.SelectedDeletedRunId = runId;
        _host.SelectedMarkerIds.Clear();
        _host.SyncFocusFromPlayhead();
        _host.RefreshSelectionFromTimeline();
    }

    public bool TryGetOrderedSelectedMarkerIds(out MarkerId left, out MarkerId right)
    {
        left = default;
        right = default;
        if (_host.Timeline is null || _host.SelectedMarkerIds.Count != 2)
            return false;

        var markers = _host.SelectedMarkerIds
            .Select(id => _host.Timeline.Markers.FirstOrDefault(m => m.Id == id))
            .Where(m => m is not null)
            .Cast<Marker>()
            .OrderBy(m => m.Time)
            .ToList();
        if (markers.Count != 2)
            return false;

        left = markers[0].Id;
        right = markers[1].Id;
        return true;
    }

    private bool TryGetDropRestoreRange(out MarkerId left, out MarkerId right)
    {
        if (TryGetOrderedSelectedMarkerIds(out left, out right))
            return true;

        left = default;
        right = default;
        return _host.Timeline is not null
            && _host.SelectedMarkerIds.Count == 0
            && _host.Timeline.TryGetSurroundingBoundaries(_host.Playhead, out left, out right);
    }

    private bool TryGetLeftmostSelectedMarkerId(out MarkerId id)
    {
        id = default;
        if (_host.Timeline is null || _host.SelectedMarkerIds.Count == 0)
            return false;

        var marker = _host.SelectedMarkerIds
            .Select(x => _host.Timeline.Markers.FirstOrDefault(m => m.Id == x))
            .Where(m => m is not null)
            .Cast<Marker>()
            .OrderBy(m => m.Time)
            .FirstOrDefault();
        if (marker is null)
            return false;
        id = marker.Id;
        return true;
    }

    private bool TryGetRightmostSelectedMarkerId(out MarkerId id)
    {
        id = default;
        if (_host.Timeline is null || _host.SelectedMarkerIds.Count == 0)
            return false;

        var marker = _host.SelectedMarkerIds
            .Select(x => _host.Timeline.Markers.FirstOrDefault(m => m.Id == x))
            .Where(m => m is not null)
            .Cast<Marker>()
            .OrderByDescending(m => m.Time)
            .FirstOrDefault();
        if (marker is null)
            return false;
        id = marker.Id;
        return true;
    }

    private bool TryGetNearestSelectedManualMarker([NotNullWhen(true)] out Marker? marker)
    {
        marker = null;
        if (_host.Timeline is null || _host.SelectedMarkerIds.Count is not (1 or 2))
            return false;

        Marker? nearest = null;
        var bestDistance = TimeSpan.MaxValue;
        foreach (var id in _host.SelectedMarkerIds)
        {
            var candidate = _host.Timeline.Markers.FirstOrDefault(m => m.Id == id);
            if (candidate is null || candidate.Source != MarkerSource.User)
                continue;

            var distance = AbsDiff(candidate.Time, _host.Playhead);
            if (nearest is not null && distance >= bestDistance)
                continue;

            nearest = candidate;
            bestDistance = distance;
        }

        marker = nearest;
        return nearest is not null;
    }

    private static TimeSpan AbsDiff(TimeSpan a, TimeSpan b) => a > b ? a - b : b - a;
}

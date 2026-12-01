using System.Collections.ObjectModel;
using VideoAbridge.Core.Editing;
using VideoAbridge.Core.Outcome;

namespace VideoAbridge.Services;

/// <summary>Hooks <see cref="TimelineEditActions"/> needs from <see cref="ViewModels.MainViewModel"/>.</summary>
internal interface ITimelineEditActionsHost
{
    Timeline? Timeline { get; }
    TimeSpan Playhead { get; }
    bool IsPlaying { get; }
    ObservableCollection<MarkerId> SelectedMarkerIds { get; }
    DeletedRunId? SelectedDeletedRunId { get; set; }
    void ApplyTimelineEdit(Result<Timeline> result);
    void ClearMarkerSelection();
    void SyncFocusFromPlayhead();
    void SeekPlayheadToMarker(MarkerId markerId);
    void RefreshSelectionFromTimeline();
}

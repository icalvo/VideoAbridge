using System.Collections.ObjectModel;
using VideoAbridge.Core.Editing;
using VideoAbridge.Core.Outcome;
using VideoAbridge.Core.Preview;
using VideoAbridge.ViewModels;

namespace VideoAbridge.Services;

/// <summary>Hooks <see cref="PlayheadNavigator"/> needs from <see cref="MainViewModel"/>.</summary>
internal interface IPlayheadNavigatorHost
{
    bool HasVideoLoaded { get; }
    bool IsPreviewMode { get; }
    bool IsPlaying { get; }
    Timeline? Timeline { get; }
    TimeSpan Playhead { get; }
    TimeSpan AbridgedPlayhead { get; }
    TimeSpan FrameStep { get; }
    PlayheadMoveMode PlayheadMoveMode { get; set; }
    TimelineItemId? FocusedTimelineItemId { get; set; }
    DeletedRunId? SelectedDeletedRunId { get; }
    ObservableCollection<MarkerId> SelectedMarkerIds { get; }
    PreviewTimeMap? PreviewMap { get; }
    AbridgedTimelineLayout? PreviewLayout { get; }
    void PauseIfPlaying();
    void SeekPlayhead(TimeSpan time);
    void SeekAbridgedPlayhead(TimeSpan abridged);
    void ApplyTimelineEdit(Result<Timeline> result);
    void ReportError(string message);
    void ToggleMarkerSelection(MarkerId markerId, bool extendSelection);
    void SelectDeletedRun(DeletedRunId runId);
}

using VideoAbridge.Core.Editing;
using VideoAbridge.ViewModels;

namespace VideoAbridge.Services;

/// <summary>UI / document surface PreviewPlayback needs from <see cref="MainViewModel"/>.</summary>
internal interface IPreviewPlaybackHost
{
    VideoPlayerService SourcePlayer { get; }
    bool IsPreviewMode { get; set; }
    bool IsPlaying { get; }
    Timeline? Timeline { get; }
    string? VideoPath { get; }
    string? VideoContentId { get; }
    TimeSpan Playhead { get; set; }
    TimeSpan AbridgedPlayhead { get; set; }
    double PreviewBlackoutOpacity { get; set; }
    bool TryEnsureVideoContentId();
    void PausePlayback();
    void ReportError(string message);
    void RefreshStatusBar();
    void NotifyXfLayerVisibility();
    void NotifyPreviewModelChanged();
    LongTaskItem CreateTask(string title, bool openPane = false);
    void RemoveTask(LongTaskItem task);
    void DismissTask(LongTaskItem task);
    void NotifyTasksPaneChrome();
}

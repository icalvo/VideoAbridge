using VideoAbridge.Core.Editing;
using VideoAbridge.Core.Preview;

namespace VideoAbridge.Services;

/// <summary>Document / UI hooks <see cref="SessionUiCache"/> needs from <see cref="ViewModels.MainViewModel"/>.</summary>
internal interface ISessionUiCacheHost
{
    string? VideoPath { get; }
    bool HasVersionSet { get; }
    AbridgedVersionSet? VersionSet { get; }
    bool IsPreviewMode { get; set; }
    bool IsTasksPaneOpen { get; set; }
    double PixelsPerSecond { get; set; }
    double MinPixelsPerSecond { get; }
    double MaxPixelsPerSecond { get; }
    TimeSpan Playhead { get; }
    TimeSpan AbridgedPlayhead { get; set; }
    WindowPlacementDto? PendingWindowPlacement { get; set; }
    double? PendingVisibleStartSeconds { get; set; }
    bool PendingForceTimelineFit { get; set; }
    bool HasKeptMaterial { get; }
    PreviewTimeMap? PreviewMap { get; }
    void SeekPlayhead(TimeSpan time);
    void SeekAbridgedPlayhead(TimeSpan abridged);
    void NotifyPendingVisibleStartSeconds();
    void NotifyPendingForceTimelineFit();
    void NotifyPendingWindowPlacement();
}

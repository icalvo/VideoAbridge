using VideoAbridge.Core.Editing;
using VideoAbridge.ViewModels;

namespace VideoAbridge.Services;

/// <summary>Document / UI hooks <see cref="VersionWorkspace"/> needs from <see cref="MainViewModel"/>.</summary>
internal interface IVersionWorkspaceHost
{
    bool HasVideoLoaded { get; }
    bool IsDetectingScenes { get; }
    void SetActiveTimeline(Timeline timeline);
    void OnVersionSetApplied(bool clearHistory);
    void PersistMarkerCache(bool force);
    void RefreshStatusBar();
    void ReportError(string message);
    void NotifyVersionChromeChanged();
}

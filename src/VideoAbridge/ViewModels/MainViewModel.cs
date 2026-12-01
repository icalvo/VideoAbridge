using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using VideoAbridge.Core.Preview;
using VideoAbridge.FFmpeg;
using VideoAbridge.Services;
using NamePromptDialog = VideoAbridge.NamePromptDialog;

namespace VideoAbridge.ViewModels;

internal sealed partial class MainViewModel :
    ObservableObject,
    IPreviewPlaybackHost,
    IVersionWorkspaceHost,
    ITimelineEditActionsHost,
    IPlayheadNavigatorHost,
    ISessionUiCacheHost,
    IThumbnailPipelineHost,
    IDisposable
{
    private readonly VideoPlayerService _player = new();
    private readonly MediaProbe _probe = new();
    private readonly SceneDetector _sceneDetector = new();
    private readonly VideoExporter _exporter = new();
    private readonly AudioPeakExtractor _audioPeaks = new();
    private readonly AudioPeakCacheService _audioPeakCache = CreateAudioPeakCache();
    private readonly RecentFilesService _recentFiles = CreateRecentFiles();
    private readonly EditHistory _editHistory = new();
    private CancellationTokenSource? _exportCts;
    private CancellationTokenSource? _sceneDetectCts;
    private CancellationTokenSource? _audioPeaksCts;
    private bool _disposed;
    private readonly VersionWorkspace _versions;
    private readonly TimelineEditActions _edits;
    private readonly PlayheadNavigator _playheadNav;
    private readonly SessionUiCache _sessionUi;
    private readonly ThumbnailPipeline _thumbs;
    private readonly PreviewPlayback _preview;
    private string? _videoContentId;
    private double _frameRate = 30;

    [ObservableProperty] private string? _videoPath;
    [ObservableProperty] private Timeline? _timeline;
    [ObservableProperty] private TimeSpan _playhead;
    [ObservableProperty] private TimeSpan _abridgedPlayhead;
    [ObservableProperty] private string _statusBarText = "Open a video to begin.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private DeletedRunId? _selectedDeletedRunId;
    [ObservableProperty] private TimelineItemId? _focusedTimelineItemId;
    [ObservableProperty] private double _selectedCrossfadeSeconds;
    [ObservableProperty] private double _selectedCrossfadeCap;
    [ObservableProperty] private double _fadeFromBlackSeconds;
    [ObservableProperty] private double _startFadeCap;
    [ObservableProperty] private double _fadeToBlackSeconds;
    [ObservableProperty] private double _endFadeCap;
    [ObservableProperty] private string _selectedMarkerLabel = "";
    private bool _syncingSidebarUi;
    [ObservableProperty] private bool _isPreviewMode;
    [ObservableProperty] private double _previewBlackoutOpacity;
    [ObservableProperty] private bool _hasSelectionPreview;
    [ObservableProperty] private ImageSource? _selectionPreviewLeftImage;
    [ObservableProperty] private ImageSource? _selectionPreviewRightImage;
    [ObservableProperty] private PlayheadMoveMode _playheadMoveMode = PlayheadMoveMode.Marker;

    public string PreviewModeToggleLabel => IsPreviewMode ? "Edit" : "Preview";

    public bool ShowEditChrome => !IsPreviewMode;

    /// <summary>
    /// Undocumented <c>--split-preview</c>: keep both Preview HWNDs visible and stacked.
    /// </summary>
    public bool SplitPreviewEnabled { get; private set; }

    /// <summary>True while Preview should show the XF clip instead of the source HWND.</summary>
    public bool ShowPreviewXfLayer =>
        ShowSplitPreviewLayers || _preview.ShowsXfLayer;

    /// <summary>True when the source HWND should be visible (Edit, or Preview outside an XF session).</summary>
    public bool ShowPreviewSourceLayer =>
        ShowSplitPreviewLayers || !_preview.ShowsXfLayer;

    /// <summary>Both Preview layers stay Visible when split-preview is on in Preview Mode.</summary>
    public bool ShowSplitPreviewLayers => SplitPreviewEnabled && IsPreviewMode;

    public string PlayheadMoveModeLabel => PlayheadMoveMode switch
    {
        PlayheadMoveMode.Marker => "Move: Marker",
        PlayheadMoveMode.Cut => "Move: Cut",
        PlayheadMoveMode.Frame => "Move: 1 frame",
        PlayheadMoveMode.Second => "Move: 1 second",
        PlayheadMoveMode.TenSeconds => "Move: 10 seconds",
        _ => "Move:",
    };

    public bool HasSelectedJoin =>
        SelectedDeletedRunId is { } id
        && Timeline?.GetDeletedRuns().FirstOrDefault(r => r.Id == id) is { IsInterior: true, Join: not null };

    public bool HasSingleSelectedMarker => SelectedMarkerIds.Count == 1;

    public AbridgedTimelineLayout? AbridgedLayout => _preview.Layout;

    public ExportPlan? PreviewExportPlan => _preview.Plan;

    public PreviewTimeMap? PreviewTimeMap => _preview.Map;

    /// <summary>Timeline needle: abridged clock in Preview, source clock in Edit.</summary>
    public TimeSpan DisplayPlayhead => IsPreviewMode ? AbridgedPlayhead : Playhead;

    [ObservableProperty] private AudioPeakEnvelope? _audioPeakEnvelope;

    [ObservableProperty] private double _minPixelsPerSecond = 4;
    [ObservableProperty] private double _maxPixelsPerSecond = 400;
    [ObservableProperty] private double _pixelsPerSecond = 40;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isDetectingScenes;

    public VideoPlayerService Player => _player;

    public VideoPlayerService SourcePlayer => _player;

    /// <summary>Secondary HWND player for pre-exported Preview XF clips.</summary>
    public VideoPlayerService XfPlayer => _preview.XfPlayer;

    public ObservableCollection<MarkerThumbViewModel> MarkerThumbs { get; } = [];
    public ObservableCollection<MarkerId> SelectedMarkerIds { get; } = [];
    public ObservableCollection<LongTaskItem> Tasks { get; } = [];
    public ObservableCollection<VersionTabViewModel> VersionTabs => _versions.Tabs;
    public ObservableCollection<RecentFileItem> RecentFiles { get; } = [];

    public bool HasRecentFiles => RecentFiles.Count > 0;

    [ObservableProperty] private bool _isTasksPaneOpen;

    public bool ShowTasksPaneCollapsed => !IsTasksPaneOpen;

    public int RunningTaskCount => Tasks.Count(t => t.CanCancel);

    public bool HasRunningTasks => RunningTaskCount > 0;

    public string TasksPaneCollapsedLabel => $"Tasks ({RunningTaskCount})";

    public bool ShowVersionTabs => HasVideoLoaded;

    public bool HasVideoLoaded => VideoPath is not null && _versions.HasSet;

    public string WindowTitle =>
        string.IsNullOrEmpty(VideoPath)
            ? "VideoAbridge"
            : $"VideoAbridge - {Path.GetFileName(VideoPath)}";

    /// <summary>Latest window placement restored from cache (MainWindow applies it).</summary>
    public WindowPlacementDto? PendingWindowPlacement { get; set; }

    /// <summary>Timeline scroll restore request (seconds); MainWindow applies it on the control.</summary>
    public double? PendingVisibleStartSeconds { get; set; }

    public MainViewModel()
    {
        _preview = new PreviewPlayback(this, new XfPreviewCache(_exporter));
        _versions = new VersionWorkspace(this);
        _edits = new TimelineEditActions(this);
        _playheadNav = new PlayheadNavigator(this);
        _sessionUi = new SessionUiCache(this);
        _thumbs = new ThumbnailPipeline(this);
        _player.TimeChanged += (_, time) =>
        {
            // BeginInvoke (not Invoke): LibVLC callbacks + UI-thread Seek otherwise deadlock.
            Application.Current?.Dispatcher.BeginInvoke(() => HandlePlayerTime(time));
        };
        _player.EndReached += (_, _) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (!IsPlaying)
                    return;
                PausePlayback();
            });
        };
        SelectedMarkerIds.CollectionChanged += OnSelectedMarkerIdsChanged;
        RefreshRecentFiles();
        RefreshStatusBar();
    }

    /// <summary>Turn on undocumented stacked dual-HWND Preview layout (from <c>--split-preview</c>).</summary>
    public void EnableSplitPreview()
    {
        if (SplitPreviewEnabled)
            return;

        SplitPreviewEnabled = true;
        OnPropertyChanged(nameof(SplitPreviewEnabled));
        OnPropertyChanged(nameof(ShowSplitPreviewLayers));
        NotifyXfLayerVisibility();
    }

    public void NotifyXfLayerVisibility()
    {
        OnPropertyChanged(nameof(ShowPreviewXfLayer));
        OnPropertyChanged(nameof(ShowPreviewSourceLayer));
    }

    public void NotifyPreviewModelChanged()
    {
        OnPropertyChanged(nameof(AbridgedLayout));
        OnPropertyChanged(nameof(PreviewExportPlan));
        OnPropertyChanged(nameof(PreviewTimeMap));
    }

    public string? VideoContentId => _videoContentId;

    private void OnSelectedMarkerIdsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        NotifyTimelineActionCommands();
        SyncSelectedMarkerLabelUi();
        RefreshStatusBar();
        _ = _thumbs.RefreshSelectionPreviewAsync();
    }

    partial void OnAbridgedPlayheadChanged(TimeSpan value)
    {
        OnPropertyChanged(nameof(DisplayPlayhead));
        SyncPreviewSelectionFromPlayhead();
        if (_sessionUi.IsRestoring || _sessionUi.SuppressViewCapture || !IsPreviewMode)
            return;
        _sessionUi.CaptureActiveViewState();
        PersistMarkerCache(force: false);
    }

    partial void OnVideoPathChanged(string? value) =>
        OnPropertyChanged(nameof(WindowTitle));

    partial void OnIsDetectingScenesChanged(bool value)
    {
        NotifyTimelineActionCommands();
        NotifyVersionCommands();
    }

    private void NotifyTimelineActionCommands()
    {
        AddMarkerAtPlayheadCommand.NotifyCanExecuteChanged();
        MoveMarkerToPlayheadCommand.NotifyCanExecuteChanged();
        DeleteMarkerCommand.NotifyCanExecuteChanged();
        DropSectionCommand.NotifyCanExecuteChanged();
        RestoreSectionCommand.NotifyCanExecuteChanged();
        DropSectionFromStartCommand.NotifyCanExecuteChanged();
        DropSectionToEndCommand.NotifyCanExecuteChanged();
        RestoreSectionFromStartCommand.NotifyCanExecuteChanged();
        RestoreSectionToEndCommand.NotifyCanExecuteChanged();
        DetectScenesCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        TogglePreviewModeCommand.NotifyCanExecuteChanged();
        GoToBeginningCommand.NotifyCanExecuteChanged();
        NotifyUndoRedoCommands();
        NotifyCommandTooltips();
    }

    private void NotifyUndoRedoCommands()
    {
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(UndoToolTip));
        OnPropertyChanged(nameof(RedoToolTip));
    }

    private void NotifyCommandTooltips()
    {
        OnPropertyChanged(nameof(AddMarkerToolTip));
        OnPropertyChanged(nameof(MoveMarkerToPlayheadToolTip));
        OnPropertyChanged(nameof(DeleteMarkerToolTip));
        OnPropertyChanged(nameof(DetectScenesToolTip));
        OnPropertyChanged(nameof(DropSectionToolTip));
        OnPropertyChanged(nameof(RestoreSectionToolTip));
        OnPropertyChanged(nameof(DropSectionFromStartToolTip));
        OnPropertyChanged(nameof(DropSectionToEndToolTip));
        OnPropertyChanged(nameof(RestoreSectionFromStartToolTip));
        OnPropertyChanged(nameof(RestoreSectionToEndToolTip));
        OnPropertyChanged(nameof(TogglePreviewModeToolTip));
        OnPropertyChanged(nameof(ExportToolTip));
        OnPropertyChanged(nameof(UndoToolTip));
        OnPropertyChanged(nameof(RedoToolTip));
        OnPropertyChanged(nameof(CreateVersionToolTip));
        OnPropertyChanged(nameof(DuplicateVersionToolTip));
        OnPropertyChanged(nameof(RenameVersionToolTip));
        OnPropertyChanged(nameof(DeleteVersionToolTip));
    }

    partial void OnTimelineChanged(Timeline? value)
    {
        if (value is null)
        {
            StartFadeCap = 0;
            EndFadeCap = 0;
            RefreshStatusBar();
            return;
        }

        _syncingSidebarUi = true;
        try
        {
            FadeFromBlackSeconds = value.Settings.FadeFromBlackSeconds ?? 0;
            FadeToBlackSeconds = value.Settings.FadeToBlackSeconds ?? 0;
            var (kept, deleted) = value.GetKeptAndDeletedRuns();
            StartFadeCap = Timeline.GetStartFadeCap(kept, deleted);
            EndFadeCap = Timeline.GetEndFadeCap(kept, deleted);
        }
        finally
        {
            _syncingSidebarUi = false;
        }

        if (IsPreviewMode)
            RefreshRealtimePreviewModel(seekToPlayhead: true);

        if (!_thumbs.IsRefreshSuspended)
            _ = _thumbs.RefreshThumbnailsAsync();
        RefreshSelectionFromTimeline();
        SyncSelectedMarkerLabelUi();
        SyncFocusFromPlayhead();
        RefreshStatusBar();
        _ = _thumbs.RefreshSelectionPreviewAsync();
    }

    partial void OnPlayheadMoveModeChanged(PlayheadMoveMode value) =>
        OnPropertyChanged(nameof(PlayheadMoveModeLabel));

    partial void OnIsPreviewModeChanged(bool value)
    {
        OnPropertyChanged(nameof(PreviewModeToggleLabel));
        OnPropertyChanged(nameof(ShowEditChrome));
        OnPropertyChanged(nameof(DisplayPlayhead));
        if (SplitPreviewEnabled)
        {
            OnPropertyChanged(nameof(ShowSplitPreviewLayers));
            NotifyXfLayerVisibility();
        }

        TogglePreviewModeCommand.NotifyCanExecuteChanged();
        SyncPlayheadMoveModeForPreview(enteringPreview: value);
        _ = _thumbs.RefreshSelectionPreviewAsync();

        if (_sessionUi.IsRestoring)
        {
            if (value)
                EnterRealtimePreview(restoreSavedView: true);
            else
                ExitRealtimePreview();
            SyncFocusFromPlayhead();
            SyncPreviewSelectionFromPlayhead();
            RefreshStatusBar();
            return;
        }

        // Capture the mode we are leaving while pps/scroll still belong to it.
        if (value)
            _sessionUi.EditView = _sessionUi.CaptureViewState(previewMode: false);
        else
            _sessionUi.PreviewView = _sessionUi.CaptureViewState(previewMode: true);

        _sessionUi.SuppressViewCapture = true;

        if (value)
            EnterRealtimePreview(restoreSavedView: _sessionUi.PreviewView is not null);
        else
            ExitRealtimePreview();

        SyncFocusFromPlayhead();

        // Defer restore until TimelineControl has switched duration / zoom bounds.
        var stateToApply = value ? _sessionUi.PreviewView : SessionUiCache.CloneView(_sessionUi.EditView);
        var previewMode = value;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _sessionUi.ApplyViewState(stateToApply, previewMode);
            PersistMarkerCache(force: false);
        }, DispatcherPriority.Loaded);

        RefreshStatusBar();
        SyncPreviewSelectionFromPlayhead();
    }

    partial void OnSelectedDeletedRunIdChanged(DeletedRunId? value)
    {
        OnPropertyChanged(nameof(HasSelectedJoin));
        RestoreSectionCommand.NotifyCanExecuteChanged();
        RefreshSelectionFromTimeline();
        RefreshStatusBar();
        _ = _thumbs.RefreshSelectionPreviewAsync();
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (Timeline is null || !_editHistory.TryUndo(Timeline, out var previous))
            return;

        SetTimelineFromHistory(previous);
    }

    private bool CanUndo() => GetUndoBlockReason() is null;

    public string? UndoToolTip => GetUndoBlockReason();

    private string? GetUndoBlockReason()
    {
        if (Timeline is null)
            return "Open a video to begin.";
        if (IsDetectingScenes)
            return "Wait for scene detection to finish.";
        if (!_editHistory.CanUndo)
            return "Nothing to undo.";
        return null;
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (Timeline is null || !_editHistory.TryRedo(Timeline, out var next))
            return;

        SetTimelineFromHistory(next);
    }

    private bool CanRedo() => GetRedoBlockReason() is null;

    public string? RedoToolTip => GetRedoBlockReason();

    private string? GetRedoBlockReason()
    {
        if (Timeline is null)
            return "Open a video to begin.";
        if (IsDetectingScenes)
            return "Wait for scene detection to finish.";
        if (!_editHistory.CanRedo)
            return "Nothing to redo.";
        return null;
    }

    [RelayCommand]
    private void ExpandTasksPane() => IsTasksPaneOpen = true;

    [RelayCommand]
    private void CollapseTasksPane() => IsTasksPaneOpen = false;

    [RelayCommand]
    private void ToggleTasksPane() => IsTasksPaneOpen = !IsTasksPaneOpen;

    partial void OnIsTasksPaneOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTasksPaneCollapsed));
        if (!_sessionUi.IsRestoring)
            PersistMarkerCache(force: false);
    }

    partial void OnPixelsPerSecondChanged(double value)
    {
        if (_sessionUi.IsRestoring || _sessionUi.SuppressViewCapture)
            return;
        _sessionUi.CaptureActiveViewState();
        PersistMarkerCache(force: false);
    }

    partial void OnPlayheadChanged(TimeSpan value)
    {
        OnPropertyChanged(nameof(DisplayPlayhead));
        NotifyTimelineActionCommands();
        SyncFocusFromPlayhead();
        if (_sessionUi.IsRestoring || _sessionUi.SuppressViewCapture || IsPreviewMode)
            return;
        _sessionUi.CaptureActiveViewState();
        PersistMarkerCache(force: false);
    }

    partial void OnIsPlayingChanged(bool value)
    {
        NotifyTimelineActionCommands();
        SyncPreviewSelectionFromPlayhead();

        // Stopped mid deferred preload window: load the next XF clip immediately.
        if (!value && IsPreviewMode && !_preview.IsXfSessionActive)
            PrepareXfClipForKeptRun(Playhead);
    }

    /// <summary>
    /// Preview: cut/XF/fade UI follows the stopped playhead (not click selection).
    /// </summary>
    public event EventHandler<ExteriorOverlayKind>? PreviewEdgeFadeFocusRequested;

    private ExteriorOverlayKind? _previewFocusedFade;

    private void SyncPreviewSelectionFromPlayhead()
    {
        if (!IsPreviewMode || Timeline is null || _preview.Layout is not { } layout)
            return;

        if (IsPlaying)
        {
            if (SelectedDeletedRunId is not null)
                SelectedDeletedRunId = null;
            _previewFocusedFade = null;
            return;
        }

        var t = AbridgedPlayhead;
        InteriorOverlay? interiorHit = null;
        ExteriorOverlay? exteriorHit = null;
        foreach (var overlay in layout.Overlays)
        {
            if (!overlay.Range.Contains(t))
                continue;

            if (overlay.Value is InteriorOverlay interior && !interior.DeletedRunId.IsEmpty)
            {
                interiorHit = interior;
                break;
            }

            if (overlay.Value is ExteriorOverlay exterior)
                exteriorHit = exterior;
        }

        if (interiorHit is { } join)
        {
            _previewFocusedFade = null;
            if (SelectedDeletedRunId != join.DeletedRunId)
            {
                SelectedMarkerIds.Clear();
                SelectedDeletedRunId = join.DeletedRunId;
            }

            return;
        }

        if (SelectedDeletedRunId is not null)
            SelectedDeletedRunId = null;

        if (exteriorHit is { } fade)
        {
            if (_previewFocusedFade == fade.Kind)
                return;
            _previewFocusedFade = fade.Kind;
            PreviewEdgeFadeFocusRequested?.Invoke(this, fade.Kind);
            return;
        }

        _previewFocusedFade = null;
    }

    /// <summary>Called by MainWindow when the timeline scrollbar moves.</summary>
    public void ReportTimelineVisibleStart(double visibleStartSeconds) =>
        _sessionUi.ReportTimelineVisibleStart(visibleStartSeconds);

    /// <summary>Called by the main window when its bounds or state change.</summary>
    public void ReportWindowPlacement(WindowPlacementDto placement, bool forcePersist = false) =>
        _sessionUi.ReportWindowPlacement(placement, forcePersist);

    [RelayCommand]
    private async Task OpenVideoAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Video files|*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.webm|All files|*.*"
        };
        if (dialog.ShowDialog() != true)
            return;

        await LoadVideoAsync(dialog.FileName, runSceneDetect: true).ConfigureAwait(true);
    }

    public Task OpenVideoPathAsync(string path) =>
        LoadVideoAsync(path, runSceneDetect: !IsSkipSceneDetectEnabled());

    [RelayCommand]
    private async Task OpenRecentVideoAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (!File.Exists(path))
        {
            try
            {
                RefreshRecentFiles(_recentFiles.Remove(path));
            }
            catch (IOException)
            {
                RefreshRecentFiles();
            }
            catch (UnauthorizedAccessException)
            {
                RefreshRecentFiles();
            }

            ReportError($"File not found:\n{path}");
            return;
        }

        await LoadVideoAsync(path, runSceneDetect: true).ConfigureAwait(true);
    }

    private static AudioPeakCacheService CreateAudioPeakCache()
    {
        var dir = Environment.GetEnvironmentVariable("VIDEOABRIDGE_WAVEFORM_CACHE");
        return string.IsNullOrWhiteSpace(dir)
            ? new AudioPeakCacheService()
            : new AudioPeakCacheService(dir);
    }

    private static RecentFilesService CreateRecentFiles()
    {
        var path = Environment.GetEnvironmentVariable("VIDEOABRIDGE_RECENT_FILES");
        return string.IsNullOrWhiteSpace(path)
            ? new RecentFilesService()
            : new RecentFilesService(path);
    }

    private static bool IsSkipSceneDetectEnabled() =>
        string.Equals(
            Environment.GetEnvironmentVariable("VIDEOABRIDGE_SKIP_SCENE_DETECT"),
            "1",
            StringComparison.Ordinal);

    [RelayCommand(CanExecute = nameof(CanManageVersions))]
    private void CreateVersion() => _versions.CreateFromScenes();

    [RelayCommand(CanExecute = nameof(CanManageVersions))]
    private void DuplicateVersion() => _versions.DuplicateActive();

    [RelayCommand(CanExecute = nameof(CanManageVersions))]
    private void RenameVersion() => _versions.BeginRenameActive();

    internal void BeginInlineRename(VersionId versionId) => _versions.BeginInlineRename(versionId);

    /// <summary>Returns true when editing ended (committed or cancelled).</summary>
    internal bool CommitVersionRename(VersionTabViewModel tab) => _versions.CommitRename(tab);

    internal void ReorderVersion(VersionId versionId, int newIndex) =>
        _versions.Reorder(versionId, newIndex);

    [RelayCommand(CanExecute = nameof(CanSelectVersion))]
    private void SelectVersion(VersionId versionId) => _versions.Select(versionId);

    [RelayCommand(CanExecute = nameof(CanCycleVersion))]
    private void SelectNextVersion() => _versions.SelectNext();

    [RelayCommand(CanExecute = nameof(CanCycleVersion))]
    private void SelectPreviousVersion() => _versions.SelectPrevious();

    private bool CanCycleVersion() => _versions.CanCycle();

    [RelayCommand(CanExecute = nameof(CanDeleteVersion))]
    private void DeleteVersion(VersionId versionId) => _versions.Delete(versionId);

    [RelayCommand(CanExecute = nameof(CanDeleteVersion))]
    private void DeleteActiveVersion() => _versions.DeleteActive();

    public TimeSpan FrameStep =>
        _frameRate > 1e-6
            ? TimeSpan.FromSeconds(1.0 / _frameRate)
            : TimeSpan.FromSeconds(1.0 / 30.0);

    private bool CanManageVersions() => _versions.CanManage();

    public string? CreateVersionToolTip => _versions.ManageToolTip;

    public string? DuplicateVersionToolTip => _versions.ManageToolTip;

    public string? RenameVersionToolTip => _versions.ManageToolTip;

    private bool CanSelectVersion() => _versions.CanSelect();

    private bool CanDeleteVersion() => _versions.CanDelete();

    public string DeleteVersionToolTip => _versions.DeleteToolTip;

    [RelayCommand(CanExecute = nameof(CanGoToBeginning))]
    private void GoToBeginning()
    {
        if (Timeline is null)
            return;

        if (IsPreviewMode)
            SeekAbridgedPlayhead(TimeSpan.Zero);
        else
            SeekPlayhead(TimeSpan.Zero);
    }

    private bool CanGoToBeginning() => HasVideoLoaded;

    [RelayCommand]
    private void PlayPause()
    {
        if (Timeline is null)
            return;

        // Prefer our flag: LibVLC IsPlaying can stay true after the first-frame pause.
        if (IsPlaying)
        {
            PausePlayback();
            return;
        }

        if (IsPreviewMode)
        {
            if (_preview.Plan is null || _preview.Map is null)
                return;

            var abridged = AbridgedPlayhead;
            if (_preview.Map.AbridgedDuration > TimeSpan.Zero
                && abridged >= _preview.Map.AbridgedDuration - Timeline.MarkerEpsilon)
            {
                SeekAbridgedPlayhead(TimeSpan.Zero);
            }
            else if (!Timeline.IsKeptTime(Playhead) && !_preview.InCrossfadeOrDeferredExit)
            {
                // Synthetic XF playhead is not kept — re-park via abridged seek.
                SeekAbridgedPlayhead(abridged);
            }
        }

        if (IsPreviewMode && _preview.IsXfSessionActive)
        {
            IsPlaying = true;
            ResumeXfSessionPlayback();
            return;
        }

        _player.Play();
        IsPlaying = true;
    }

    [RelayCommand(CanExecute = nameof(CanTogglePreviewMode))]
    private void TogglePreviewMode() => IsPreviewMode = !IsPreviewMode;

    private bool CanTogglePreviewMode()
    {
        if (IsPreviewMode)
            return true;
        return HasKeptMaterial();
    }

    public string? TogglePreviewModeToolTip =>
        CanTogglePreviewMode()
            ? null
            : "There is no kept material to preview.";




    partial void OnSelectedCrossfadeSecondsChanged(double value) => CommitJoinCrossfade(value);

    partial void OnFadeFromBlackSecondsChanged(double value) => CommitStartFade(value);

    partial void OnFadeToBlackSecondsChanged(double value) => CommitEndFade(value);

    partial void OnSelectedMarkerLabelChanged(string value) => CommitMarkerLabel(value);

    private void SyncSelectedMarkerLabelUi()
    {
        OnPropertyChanged(nameof(HasSingleSelectedMarker));
        var label = "";
        if (Timeline is not null && SelectedMarkerIds.Count == 1)
        {
            var id = SelectedMarkerIds[0];
            var marker = Timeline.Markers.FirstOrDefault(m => m.Id == id);
            if (marker is not null)
                label = marker.Label;
        }

        if (SelectedMarkerLabel == label)
            return;

        _syncingSidebarUi = true;
        try
        {
            SelectedMarkerLabel = label;
        }
        finally
        {
            _syncingSidebarUi = false;
        }
    }

    private void CommitMarkerLabel(string value)
    {
        if (_syncingSidebarUi || Timeline is null || SelectedMarkerIds.Count != 1)
            return;

        var id = SelectedMarkerIds[0];
        var normalized = string.IsNullOrWhiteSpace(value) ? "" : value.Trim();
        var marker = Timeline.Markers.FirstOrDefault(m => m.Id == id);
        if (marker is null)
            return;

        if (marker.Label == normalized)
        {
            if (SelectedMarkerLabel != normalized)
            {
                _syncingSidebarUi = true;
                try { SelectedMarkerLabel = normalized; }
                finally { _syncingSidebarUi = false; }
            }

            return;
        }

        if (SelectedMarkerLabel != normalized)
        {
            _syncingSidebarUi = true;
            try { SelectedMarkerLabel = normalized; }
            finally { _syncingSidebarUi = false; }
        }

        Apply(Timeline.SetMarkerLabel(id, normalized));
    }

    private void CommitJoinCrossfade(double value)
    {
        if (_syncingSidebarUi || Timeline is null || SelectedDeletedRunId is null)
            return;

        var seconds = Math.Max(0, value);
        var cap = SelectedCrossfadeCap;
        if (cap <= 0)
            seconds = 0;
        else if (seconds > cap)
            seconds = cap;

        if (Math.Abs(seconds - value) > 1e-9)
        {
            _syncingSidebarUi = true;
            try { SelectedCrossfadeSeconds = seconds; }
            finally { _syncingSidebarUi = false; }
        }

        var runId = SelectedDeletedRunId.Value;
        var join = Timeline.Joins.FirstOrDefault(j => j.DeletedRunId == runId);
        if (join is null)
            return;

        if (seconds <= 1e-9)
        {
            if (join.Mode == TransitionMode.HardCut && join.Crossfade <= TimeSpan.Zero)
                return;
            Apply(Timeline.SetJoinHardCut(runId));
            return;
        }

        var crossfade = TimeSpan.FromSeconds(seconds);
        if (join.Mode == TransitionMode.Crossfade
            && Math.Abs(join.Crossfade.TotalSeconds - seconds) < 1e-9)
            return;

        Apply(Timeline.SetJoinCrossfade(runId, crossfade));
    }

    private void CommitStartFade(double value)
    {
        if (_syncingSidebarUi || Timeline is null)
            return;

        var seconds = Math.Max(0, value);
        var cap = Timeline.GetStartFadeCap();
        if (seconds > cap)
            seconds = cap;

        if (Math.Abs(seconds - value) > 1e-9)
        {
            _syncingSidebarUi = true;
            try { FadeFromBlackSeconds = seconds; }
            finally { _syncingSidebarUi = false; }
        }

        double? fade = seconds > 1e-9 ? seconds : null;
        if (Timeline.Settings.FadeFromBlackSeconds == fade)
            return;

        Apply(Timeline.SetStartFade(fade));
    }

    private void CommitEndFade(double value)
    {
        if (_syncingSidebarUi || Timeline is null)
            return;

        var seconds = Math.Max(0, value);
        var cap = Timeline.GetEndFadeCap();
        if (seconds > cap)
            seconds = cap;

        if (Math.Abs(seconds - value) > 1e-9)
        {
            _syncingSidebarUi = true;
            try { FadeToBlackSeconds = seconds; }
            finally { _syncingSidebarUi = false; }
        }

        double? fade = seconds > 1e-9 ? seconds : null;
        if (Timeline.Settings.FadeToBlackSeconds == fade)
            return;

        Apply(Timeline.SetEndFade(fade));
    }

    [RelayCommand(CanExecute = nameof(CanDetectScenes))]
    private async Task DetectScenesAsync()
    {
        if (VideoPath is null || Timeline is null || IsDetectingScenes)
            return;

        await RunSceneDetectInBackgroundAsync(VideoPath, Timeline.Duration, openPane: true)
            .ConfigureAwait(true);
    }

    private bool CanDetectScenes() => GetDetectScenesBlockReason() is null;

    public string? DetectScenesToolTip => GetDetectScenesBlockReason();

    private string? GetDetectScenesBlockReason()
    {
        if (VideoPath is null || Timeline is null)
            return "Open a video to begin.";
        if (IsDetectingScenes)
            return "Scene detection is already running.";
        return null;
    }

    private bool CanExport() => GetExportBlockReason() is null;

    public string? ExportToolTip => GetExportBlockReason();

    private string? GetExportBlockReason()
    {
        if (VideoPath is null)
            return "Open a video to begin.";
        if (!HasKeptMaterial())
            return "There is no kept material to export.";
        return null;
    }

    private bool HasKeptMaterial() =>
        Timeline is not null && Timeline.GetKeptRuns().Count > 0;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync()
    {
        if (Timeline is null || VideoPath is null)
            return;

        ExportPlan? plan = null;
        Timeline.TryBuildExportPlan().Match(
            value => plan = value,
            _ => { });
        if (plan is null)
            return;

        var dialog = new SaveFileDialog
        {
            Filter = "MP4 video|*.mp4",
            FileName = Path.GetFileNameWithoutExtension(VideoPath) + "_abridged.mp4"
        };
        if (dialog.ShowDialog() != true)
            return;

        if (_exportCts is not null)
        {
            await _exportCts.CancelAsync().ConfigureAwait(true);
            _exportCts.Dispose();
        }

        _exportCts = new CancellationTokenSource();
        IsExporting = true;

        var outputPath = dialog.FileName;
        var task = CreateTask($"Export: {Path.GetFileName(outputPath)}", openPane: true);
        task.ResultPath = outputPath;
        task.PrimaryActionLabel = "Open";
        task.PrimaryActionCommand = new RelayCommand(() => OpenExportedFile(outputPath));
        task.CanCancel = true;
        task.CancelCommand = new AsyncRelayCommand(async () =>
        {
            if (_exportCts is not null)
                await _exportCts.CancelAsync().ConfigureAwait(true);
        });
        task.DismissCommand = new RelayCommand(() => DismissTask(task));
        NotifyTasksPaneChrome();

        try
        {
            var progress = new Progress<double>(p => task.Progress = p);
            await _exporter.ExportAsync(
                VideoPath,
                outputPath,
                plan,
                progress,
                onLogLine: task.AppendLog,
                cancellationToken: _exportCts.Token).ConfigureAwait(true);
            task.Progress = 1;
            task.IsCompleted = true;
            task.CanCancel = false;
            task.HasResultActions = true;
            task.Title = $"Exported: {Path.GetFileName(outputPath)}";
            NotifyTasksPaneChrome();
        }
        catch (OperationCanceledException)
        {
            RemoveTask(task);
        }
        catch (InvalidOperationException ex)
        {
            RemoveTask(task);
            ReportError(ex.Message);
        }
        catch (IOException ex)
        {
            RemoveTask(task);
            ReportError(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            RemoveTask(task);
            ReportError(ex.Message);
        }
        finally
        {
            IsExporting = false;
        }
    }

    public void SeekPlayhead(TimeSpan time) => _preview.SeekSourceOrAbridged(time);

    public void SeekAbridgedPlayhead(TimeSpan abridged) => _preview.SeekAbridged(abridged);

    private void HandlePlayerTime(TimeSpan time) => _preview.HandleSourceTime(time);

    private void EnterRealtimePreview(bool restoreSavedView) => _preview.Enter(restoreSavedView);

    private void ExitRealtimePreview() => _preview.Exit();

    private void RefreshRealtimePreviewModel(bool seekToPlayhead) =>
        _preview.RefreshModel(seekToPlayhead);

    private void PrepareXfClipForKeptRun(TimeSpan primaryTime) =>
        _preview.PrepareOutgoingClip(primaryTime);

    private void QueueXfPreviewCacheRefresh() => _preview.QueueCacheRefresh();

    private void CancelXfCacheWork() => _preview.CancelCacheWork();

    private void EndCrossfadeVisuals() => _preview.EndVisuals();

    private void ResetXfClipPlayer() => _preview.ResetXfClipPlayer();

    private void ResumeXfSessionPlayback() => _preview.ResumeSession();

    private void FreezeXfSessionForPause() => _preview.FreezeSessionForPause();

    public bool TryEnsureVideoContentId()
    {
        if (_videoContentId is not null)
            return true;
        if (VideoPath is null || Timeline is null)
            return false;

        FileContentId.Compute(VideoPath, Timeline.Duration).Match(
            hash => _videoContentId = hash,
            _ => { });
        return _videoContentId is not null;
    }


    private void Apply(Result<Timeline> result) =>
        result.Match(
            timeline =>
            {
                if (Timeline is not null)
                    _editHistory.RecordBeforeChange(Timeline);
                _versions.TryReplaceActiveTimeline(timeline);
                PruneSelectedMarkers();
                NotifyTimelineActionCommands();
                RefreshStatusBar();
                PersistMarkerCache(force: true);
                QueueXfPreviewCacheRefresh();
            },
            error => ReportError(error.Message));

    private void SetTimelineFromHistory(Timeline timeline)
    {
        _versions.TryReplaceActiveTimeline(timeline);
        PruneSelectedMarkers();
        if (SelectedDeletedRunId is { } runId
            && timeline.GetDeletedRuns().All(r => r.Id != runId))
        {
            SelectedDeletedRunId = null;
        }

        NotifyTimelineActionCommands();
        RefreshStatusBar();
        PersistMarkerCache(force: true);
        QueueXfPreviewCacheRefresh();
    }

    public void SetActiveTimeline(Timeline timeline) => Timeline = timeline;

    private void ApplyVersionResult(Result<AbridgedVersionSet> result) => _versions.ApplyResult(result);

    private void ApplyVersionSet(AbridgedVersionSet set, bool clearHistory = true) =>
        _versions.ReplaceSet(set, clearHistory);

    public void OnVersionSetApplied(bool clearHistory)
    {
        if (clearHistory)
            _editHistory.Clear();
        ClearMarkerSelection();
        SyncFocusFromPlayhead();
        NotifyTimelineActionCommands();
        NotifyVersionCommands();
        RefreshStatusBar();
        PersistMarkerCache(force: true);
        if (Timeline is { Markers.Count: > 0 })
            _ = _thumbs.RefreshThumbnailsAsync();
        else
            MarkerThumbs.Clear();
    }

    private void SyncVersionTabs() => _versions.SyncTabs();

    public void NotifyVersionChromeChanged()
    {
        OnPropertyChanged(nameof(ShowVersionTabs));
        OnPropertyChanged(nameof(HasVideoLoaded));
    }

    private void NotifyVersionCommands()
    {
        CreateVersionCommand.NotifyCanExecuteChanged();
        DuplicateVersionCommand.NotifyCanExecuteChanged();
        RenameVersionCommand.NotifyCanExecuteChanged();
        DeleteVersionCommand.NotifyCanExecuteChanged();
        DeleteActiveVersionCommand.NotifyCanExecuteChanged();
        SelectVersionCommand.NotifyCanExecuteChanged();
        SelectNextVersionCommand.NotifyCanExecuteChanged();
        SelectPreviousVersionCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CreateVersionToolTip));
        OnPropertyChanged(nameof(DuplicateVersionToolTip));
        OnPropertyChanged(nameof(RenameVersionToolTip));
        OnPropertyChanged(nameof(DeleteVersionToolTip));
    }

    private void PruneSelectedMarkers()
    {
        if (Timeline is null)
        {
            SelectedMarkerIds.Clear();
            return;
        }

        var valid = Timeline.Markers.Select(m => m.Id).ToHashSet();
        for (var i = SelectedMarkerIds.Count - 1; i >= 0; i--)
        {
            if (!valid.Contains(SelectedMarkerIds[i]))
                SelectedMarkerIds.RemoveAt(i);
        }
    }

    private void ClearMarkerSelection()
    {
        SelectedMarkerIds.Clear();
        SelectedDeletedRunId = null;
    }

    private void CancelSceneDetect()
    {
        // Cancel only; the in-flight run disposes the CTS in its finally block.
        // Sync path (RelayCommand / Dispose): block on CancelAsync to satisfy CA1849.
        if (_sceneDetectCts is null)
            return;
        _sceneDetectCts.CancelAsync().GetAwaiter().GetResult();
    }

    private bool TryAddSceneMarker(TimeSpan time, string path, TimeSpan duration, CancellationToken cancellationToken)
    {
        if (!_versions.HasSet)
            return false;

        // Same skip rules as AddMarker: ignore out-of-range / too-close without failing the run.
        var id = MarkerId.New();
        if (!_versions.TryAddSharedSceneMarker(time, id))
            return false;

        PersistMarkerCache(force: false);
        _ = _thumbs.EnsureMarkerThumbnailAsync(id, time, path, duration, cancellationToken);
        return true;
    }

    public void PersistMarkerCache(bool force) => _sessionUi.Persist(force);

    public bool PendingForceTimelineFit { get; set; }

    public void ClearPendingTimelineViewRequests() =>
        _sessionUi.ClearPendingTimelineViewRequests();

    private async Task RunSceneDetectInBackgroundAsync(
        string path,
        TimeSpan duration,
        bool openPane = false)
    {
        CancelSceneDetect();

        var startAt = _versions.Set?.SceneDetectPosition ?? TimeSpan.Zero;
        if (startAt < TimeSpan.Zero)
            startAt = TimeSpan.Zero;
        // Already finished for this file — nothing left to scan.
        if (duration > TimeSpan.Zero && startAt >= duration - TimeSpan.FromMilliseconds(100))
            return;

        var cts = new CancellationTokenSource();
        _sceneDetectCts = cts;
        var markersAdded = 0;
        IsDetectingScenes = true;
        NotifyUndoRedoCommands();
        // Suppress full rebuilds; thumbs for new scene markers are filled in as each cut arrives.
        _thumbs.SuspendRefresh();

        var taskTitle = startAt > TimeSpan.Zero
            ? $"Scene detection: {Path.GetFileName(path)} (from {FormatTime(startAt)})"
            : $"Scene detection: {Path.GetFileName(path)}";
        var task = CreateTask(taskTitle, openPane);
        task.CanCancel = true;
        task.CancelCommand = new RelayCommand(CancelSceneDetect);
        NotifyTasksPaneChrome();
        if (startAt > TimeSpan.Zero && duration > TimeSpan.Zero)
            task.Progress = Math.Clamp(startAt.TotalSeconds / duration.TotalSeconds, 0, 1);

        try
        {
            var progress = new Progress<double>(p => task.Progress = p);
            var scenes = new Progress<TimeSpan>(time =>
            {
                if (cts.IsCancellationRequested || VideoPath != path)
                    return;
                if (TryAddSceneMarker(time, path, duration, cts.Token))
                    markersAdded++;
            });
            var positions = new Progress<TimeSpan>(pos =>
            {
                if (cts.IsCancellationRequested || VideoPath != path || !_versions.HasSet)
                    return;
                _versions.UpdateSceneDetectPosition(pos);
                PersistMarkerCache(force: false);
            });

            await _sceneDetector.DetectAsync(
                path,
                duration: duration,
                startAt: startAt,
                progress: progress,
                sceneFound: scenes,
                positionReached: positions,
                onLogLine: task.AppendLog,
                cancellationToken: cts.Token).ConfigureAwait(true);

            if (cts.IsCancellationRequested || VideoPath != path)
            {
                PersistMarkerCache(force: true);
                RemoveTask(task);
                return;
            }

            if (_versions.HasSet)
                _versions.SetSceneDetectPosition(duration);
            PersistMarkerCache(force: true);
            task.Progress = 1;
            // No result actions — remove when finished.
            RemoveTask(task);
        }
        catch (OperationCanceledException)
        {
            PersistMarkerCache(force: true);
            RemoveTask(task);
        }
        catch (InvalidOperationException ex)
        {
            PersistMarkerCache(force: true);
            RemoveTask(task);
            if (!cts.IsCancellationRequested)
                ReportError(ex.Message);
        }
        catch (IOException ex)
        {
            PersistMarkerCache(force: true);
            RemoveTask(task);
            if (!cts.IsCancellationRequested)
                ReportError(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            PersistMarkerCache(force: true);
            RemoveTask(task);
            if (!cts.IsCancellationRequested)
                ReportError(ex.Message);
        }
        finally
        {
            // Scene markers are shared across versions and protected from delete; do not
            // leave a timeline-only undo that would desync other versions.
            if (markersAdded > 0)
                _editHistory.Clear();

            _thumbs.ResumeRefresh();
            if (ReferenceEquals(_sceneDetectCts, cts))
            {
                _sceneDetectCts.Dispose();
                _sceneDetectCts = null;
            }
            else
            {
                cts.Dispose();
            }

            IsDetectingScenes = _sceneDetectCts is not null;
        }
    }

    private async Task LoadVideoAsync(string path, bool runSceneDetect)
    {
        CancelSceneDetect();
        CancelAudioPeaks();
        CancelXfCacheWork();
        AudioPeakEnvelope = null;
        _videoContentId = null;
        ResetXfClipPlayer();
        if (IsPreviewMode)
            IsPreviewMode = false;

        TimeSpan duration = default;
        try
        {
            IsBusy = true;
            var fullPath = Path.GetFullPath(path);
            var info = await _probe.ProbeAsync(fullPath).ConfigureAwait(true);
            duration = info.Duration;
            _frameRate = info.FrameRate > 1e-6 ? info.FrameRate : 30;
            VideoPath = fullPath;
            _player.Load(fullPath);
            IsPlaying = false;

            var (versionSet, cacheEntry) = _sessionUi.RestoreFromCache(info.Duration, fullPath);
            // Avoid OnTimelineChanged kicking off a blocking all-marker thumb rebuild mid-load.
            _thumbs.SuspendRefresh();
            try
            {
                _versions.LoadSet(versionSet);
            }
            finally
            {
                _thumbs.ResumeRefresh();
            }

            ClearMarkerSelection();
            MarkerThumbs.Clear();
            _editHistory.Clear();
            _sessionUi.ApplyUiStateFromCache(cacheEntry);
            NotifyTimelineActionCommands();
            RememberRecentFile(fullPath);
            RefreshStatusBar();
            if (versionSet.ActiveTimeline.Markers.Count > 0)
                _ = _thumbs.RefreshThumbnailsAsync();
            _ = LoadAudioPeaksAsync(fullPath, duration);
        }
        catch (InvalidOperationException ex)
        {
            ReportError(ex.Message);
            return;
        }
        catch (IOException ex)
        {
            ReportError(ex.Message);
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            ReportError(ex.Message);
            return;
        }
        catch (ArgumentException ex)
        {
            ReportError(ex.Message);
            return;
        }
        finally
        {
            IsBusy = false;
        }

        if (runSceneDetect && VideoPath is { } loadedPath)
            _ = RunSceneDetectInBackgroundAsync(loadedPath, duration);
    }

    private void RememberRecentFile(string path)
    {
        try
        {
            RefreshRecentFiles(_recentFiles.Add(path));
        }
        catch (IOException)
        {
            // Recent-file persistence is best-effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Recent-file persistence is best-effort.
        }
    }

    private void RefreshRecentFiles(IReadOnlyList<string>? paths = null)
    {
        var list = paths ?? _recentFiles.Load();
        RecentFiles.Clear();
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in list)
        {
            var fileName = FileNameOrPath(path);
            nameCounts[fileName] = nameCounts.GetValueOrDefault(fileName) + 1;
        }

        foreach (var path in list)
        {
            var fileName = FileNameOrPath(path);
            var displayName = nameCounts[fileName] > 1 ? path : fileName;
            RecentFiles.Add(new RecentFileItem(path, displayName));
        }

        OnPropertyChanged(nameof(HasRecentFiles));
    }

    private static string FileNameOrPath(string path)
    {
        var name = Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    private void CancelAudioPeaks()
    {
        if (_audioPeaksCts is null)
            return;

        _audioPeaksCts.Cancel();
        _audioPeaksCts.Dispose();
        _audioPeaksCts = null;
    }

    private async Task LoadAudioPeaksAsync(string path, TimeSpan duration)
    {
        CancelAudioPeaks();
        AudioPeakEnvelope = null;
        var cts = new CancellationTokenSource();
        _audioPeaksCts = cts;

        var cached = _audioPeakCache.TryLoad(
            path,
            duration,
            AudioPeakExtractor.DefaultBucketDuration,
            AudioPeakExtractor.SampleRate);
        if (cached is { IsEmpty: false }
            && !cts.IsCancellationRequested
            && ReferenceEquals(_audioPeaksCts, cts))
        {
            AudioPeakEnvelope = cached;
            cts.Dispose();
            if (ReferenceEquals(_audioPeaksCts, cts))
                _audioPeaksCts = null;
            return;
        }

        var task = CreateTask($"Waveform: {Path.GetFileName(path)}");
        task.CanCancel = true;
        task.CancelCommand = new RelayCommand(CancelAudioPeaks);
        NotifyTasksPaneChrome();
        try
        {
            var progress = new Progress<double>(p => task.Progress = p);
            var envelope = await _audioPeaks.ExtractAsync(
                    path,
                    duration: duration,
                    progress: progress,
                    onLogLine: task.AppendLog,
                    cancellationToken: cts.Token)
                .ConfigureAwait(true);
            if (cts.IsCancellationRequested || !ReferenceEquals(_audioPeaksCts, cts))
            {
                RemoveTask(task);
                return;
            }

            if (envelope.IsEmpty)
            {
                AudioPeakEnvelope = null;
            }
            else
            {
                AudioPeakEnvelope = envelope;
                _audioPeakCache.Save(path, duration, envelope, AudioPeakExtractor.SampleRate);
            }

            RemoveTask(task);
        }
        catch (OperationCanceledException)
        {
            RemoveTask(task);
        }
        catch (InvalidOperationException)
        {
            RemoveTask(task);
            if (!cts.IsCancellationRequested && ReferenceEquals(_audioPeaksCts, cts))
                AudioPeakEnvelope = null;
        }
        catch (IOException)
        {
            RemoveTask(task);
            if (!cts.IsCancellationRequested && ReferenceEquals(_audioPeaksCts, cts))
                AudioPeakEnvelope = null;
        }
        finally
        {
            if (ReferenceEquals(_audioPeaksCts, cts))
            {
                cts.Dispose();
                _audioPeaksCts = null;
            }
        }
    }

    public LongTaskItem CreateTask(string title, bool openPane = false)
    {
        var task = new LongTaskItem
        {
            Title = title,
            Progress = 0,
            HasResultActions = false
        };
        Tasks.Add(task);
        if (openPane)
            IsTasksPaneOpen = true;
        NotifyTasksPaneChrome();
        return task;
    }

    public void RemoveTask(LongTaskItem task)
    {
        void Remove()
        {
            Tasks.Remove(task);
            NotifyTasksPaneChrome();
        }

        if (Application.Current?.Dispatcher.CheckAccess() == true)
            Remove();
        else
            Application.Current?.Dispatcher.Invoke(Remove);
    }

    public void DismissTask(LongTaskItem task) => RemoveTask(task);

    public void NotifyTasksPaneChrome()
    {
        OnPropertyChanged(nameof(RunningTaskCount));
        OnPropertyChanged(nameof(HasRunningTasks));
        OnPropertyChanged(nameof(TasksPaneCollapsedLabel));
    }

    private static void OpenExportedFile(string path)
    {
        if (!File.Exists(path))
        {
            MessageBox.Show($"File not found:\n{path}", "VideoAbridge", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true
        });
    }

    public void ReportError(string message) =>
        MessageBox.Show(message, "VideoAbridge", MessageBoxButton.OK, MessageBoxImage.Warning);

    public void RefreshStatusBar()
    {
        if (Timeline is null)
        {
            StatusBarText = "Open a video to begin.";
            return;
        }

        var parts = new List<string>
        {
            IsPreviewMode ? "Preview" : "Edit",
            IsPreviewMode
                ? $"Abridged: {FormatTime(_preview.Map?.AbridgedDuration ?? Timeline.GetAbridgedDuration())}"
                : $"Abridged: {FormatTime(Timeline.GetAbridgedDuration())}"
        };


        if (SelectedMarkerIds.Count >= 1)
        {
            var selected = SelectedMarkerIds
                .Select(id => Timeline.Markers.FirstOrDefault(m => m.Id == id))
                .Where(m => m is not null)
                .Cast<Marker>()
                .OrderBy(m => m.Time)
                .ToList();

            if (selected.Count == 1)
            {
                parts.Add($"Marker: {FormatTime(selected[0].Time)}");
            }
            else if (selected.Count >= 2)
            {
                var start = selected[0].Time;
                var end = selected[^1].Time;
                parts.Add($"Markers: {FormatTime(start)} – {FormatTime(end)} (Δ {FormatTime(end - start)})");
            }
        }

        if (SelectedDeletedRunId is not null)
        {
            var run = Timeline.GetDeletedRuns().FirstOrDefault(r => r.Id == SelectedDeletedRunId);
            if (run is not null)
            {
                var kind = run.IsInterior
                    ? run.Join?.Mode == TransitionMode.Crossfade ? "XF" : "Cut"
                    : run.Range.Covers(Timeline.Duration)
                        ? "All"
                        : run.Range.TouchesStart ? "Begin" : "End";
                parts.Add(
                    $"{kind}: {FormatTime(run.Range.Start)} – {FormatTime(run.Range.End)} (Δ {FormatTime(run.Range.Duration)})");
            }
        }

        StatusBarText = string.Join("   |   ", parts);
    }

    private static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
            time = TimeSpan.Zero;

        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture)
            : time.ToString(@"mm\:ss\.ff", CultureInfo.InvariantCulture);
    }

    private void RefreshSelectionFromTimeline()
    {
        if (Timeline is null || SelectedDeletedRunId is null)
        {
            SelectedCrossfadeCap = 0;
            return;
        }

        var (kept, deletedRuns) = Timeline.GetKeptAndDeletedRuns();
        var run = deletedRuns.FirstOrDefault(r => r.Id == SelectedDeletedRunId);
        if (run is null)
        {
            SelectedDeletedRunId = null;
            return;
        }

        if (!run.IsInterior || run.Join is null)
        {
            SelectedCrossfadeCap = 0;
            OnPropertyChanged(nameof(HasSelectedJoin));
            return;
        }

        _syncingSidebarUi = true;
        try
        {
            SelectedCrossfadeSeconds = run.Join.Mode == TransitionMode.Crossfade
                ? run.Join.Crossfade.TotalSeconds
                : 0;
            SelectedCrossfadeCap = Timeline.GetCrossfadeCap(run.Range, kept).TotalSeconds;
        }
        finally
        {
            _syncingSidebarUi = false;
        }

        OnPropertyChanged(nameof(HasSelectedJoin));
    }

    /// <summary>Seek-and-pause to the left or right selection-preview boundary.</summary>
    public void SeekSelectionPreview(bool left) => _thumbs.SeekSelectionPreview(left);

    bool ISessionUiCacheHost.HasVersionSet => _versions.HasSet;

    AbridgedVersionSet? ISessionUiCacheHost.VersionSet => _versions.Set;

    bool ISessionUiCacheHost.HasKeptMaterial => HasKeptMaterial();

    PreviewTimeMap? ISessionUiCacheHost.PreviewMap => _preview.Map;

    void ISessionUiCacheHost.NotifyPendingVisibleStartSeconds() =>
        OnPropertyChanged(nameof(PendingVisibleStartSeconds));

    void ISessionUiCacheHost.NotifyPendingForceTimelineFit() =>
        OnPropertyChanged(nameof(PendingForceTimelineFit));

    void ISessionUiCacheHost.NotifyPendingWindowPlacement() =>
        OnPropertyChanged(nameof(PendingWindowPlacement));

    bool IThumbnailPipelineHost.TryGetOrderedSelectedMarkerIds(out MarkerId left, out MarkerId right) =>
        TryGetOrderedSelectedMarkerIds(out left, out right);

    void IThumbnailPipelineHost.PauseIfPlaying() => PauseIfPlaying();

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            CancelSceneDetect();
            CancelAudioPeaks();
            try
            {
                _sceneDetectCts?.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // CTS may already be disposed by a finishing scene-detect run.
            }

            _sceneDetectCts = null;

            _thumbs.Dispose();
            _preview.Dispose();

            if (_exportCts is not null)
            {
                _exportCts.CancelAsync().GetAwaiter().GetResult();
                try
                {
                    _exportCts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // CTS may already be disposed by a finishing export.
                }

                _exportCts = null;
            }

            _player.Dispose();
        }

        _disposed = true;
    }
}

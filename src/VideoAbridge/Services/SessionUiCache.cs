using System.IO;
using System.Text.Json;
using VideoAbridge.Core.Editing;

namespace VideoAbridge.Services;

/// <summary>Persists and restores marker-cache UI state (views, window, preview mode).</summary>
internal sealed class SessionUiCache(ISessionUiCacheHost host)
{
    private readonly ISessionUiCacheHost _host = host;
    private readonly MarkerCacheService _markerCache = CreateMarkerCache();
    private DateTime _lastCachePersistUtc;
    private WindowPlacementDto? _windowPlacement;
    private TimelineViewStateDto _editView = new();
    private TimelineViewStateDto? _previewView;
    private double _visibleStartSeconds;

    public bool IsRestoring { get; private set; }

    public bool SuppressViewCapture { get; set; }

    public TimelineViewStateDto EditView
    {
        get => _editView;
        set => _editView = value;
    }

    public TimelineViewStateDto? PreviewView
    {
        get => _previewView;
        set => _previewView = value;
    }

    public void Persist(bool force)
    {
        if (_host.VideoPath is null || !_host.HasVersionSet || _host.VersionSet is null)
            return;

        var now = DateTime.UtcNow;
        if (!force && now - _lastCachePersistUtc < TimeSpan.FromSeconds(1.5))
            return;

        _lastCachePersistUtc = now;
        try
        {
            _markerCache.SaveVersionSet(_host.VideoPath, _host.VersionSet, CaptureUiCacheState());
        }
        catch (IOException)
        {
            // Cache persistence is best-effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Cache persistence is best-effort.
        }
        catch (JsonException)
        {
            // Cache persistence is best-effort.
        }
    }

    public UiCacheState CaptureUiCacheState()
    {
        if (!SuppressViewCapture)
            CaptureActiveViewState();
        return new UiCacheState
        {
            IsPreviewMode = _host.IsPreviewMode,
            IsTasksPaneOpen = _host.IsTasksPaneOpen,
            Window = _windowPlacement,
            EditView = CloneView(_editView),
            PreviewView = CloneView(_previewView),
            PixelsPerSecond = _editView.PixelsPerSecond
        };
    }

    public void CaptureActiveViewState()
    {
        if (SuppressViewCapture)
            return;

        if (_host.IsPreviewMode)
            _previewView = CaptureViewState(previewMode: true);
        else
            _editView = CaptureViewState(previewMode: false);
    }

    public TimelineViewStateDto CaptureViewState(bool previewMode) =>
        new()
        {
            PixelsPerSecond = _host.PixelsPerSecond,
            VisibleStartSeconds = _visibleStartSeconds,
            PlayheadSeconds = previewMode
                ? _host.AbridgedPlayhead.TotalSeconds
                : _host.Playhead.TotalSeconds
        };

    public static TimelineViewStateDto? CloneView(TimelineViewStateDto? view) =>
        view is null
            ? null
            : new TimelineViewStateDto
            {
                PixelsPerSecond = view.PixelsPerSecond,
                VisibleStartSeconds = view.VisibleStartSeconds,
                PlayheadSeconds = view.PlayheadSeconds
            };

    public void ApplyViewState(TimelineViewStateDto? state, bool previewMode)
    {
        SuppressViewCapture = true;

        if (state is null)
        {
            // First visit to Preview: fit the abridged timeline once, then remember it.
            if (previewMode)
            {
                _host.PendingVisibleStartSeconds = 0;
                _host.NotifyPendingVisibleStartSeconds();
                _host.PendingForceTimelineFit = true;
                _host.NotifyPendingForceTimelineFit();
            }
            else
            {
                SuppressViewCapture = false;
            }

            return;
        }

        if (state.PixelsPerSecond > 0)
        {
            _host.PixelsPerSecond = Math.Clamp(
                state.PixelsPerSecond,
                _host.MinPixelsPerSecond,
                _host.MaxPixelsPerSecond);
        }

        _visibleStartSeconds = Math.Max(0, state.VisibleStartSeconds);
        _host.PendingVisibleStartSeconds = _visibleStartSeconds;
        _host.NotifyPendingVisibleStartSeconds();

        var playhead = TimeSpan.FromSeconds(Math.Max(0, state.PlayheadSeconds));
        if (previewMode)
        {
            if (_host.PreviewMap is not null)
                _host.SeekAbridgedPlayhead(playhead);
            else
                _host.AbridgedPlayhead = playhead;
        }
        else
        {
            _host.SeekPlayhead(playhead);
        }

        // Stay suppressed until MainWindow applies scroll (ClearPendingTimelineViewRequests).
    }

    public void ClearPendingTimelineViewRequests()
    {
        _host.PendingVisibleStartSeconds = null;
        _host.PendingForceTimelineFit = false;
        SuppressViewCapture = false;
        CaptureActiveViewState();
    }

    public (AbridgedVersionSet VersionSet, MarkerCacheEntry? Entry) RestoreFromCache(
        TimeSpan duration,
        string path)
    {
        var entry = _markerCache.TryLoad(path, duration);
        if (entry is null)
            return (CreateDefaultVersionSet(duration), null);

        var set = MarkerCacheService.TryToVersionSet(entry, duration);
        return set is null
            ? (CreateDefaultVersionSet(duration), null)
            : (set, entry);
    }

    public void ApplyUiStateFromCache(MarkerCacheEntry? entry)
    {
        IsRestoring = true;
        try
        {
            _editView = entry?.EditView is { } edit
                ? new TimelineViewStateDto
                {
                    PixelsPerSecond = edit.PixelsPerSecond,
                    VisibleStartSeconds = edit.VisibleStartSeconds,
                    PlayheadSeconds = edit.PlayheadSeconds
                }
                : new TimelineViewStateDto
                {
                    PixelsPerSecond = entry?.PixelsPerSecond is { } legacy && legacy > 0
                        ? legacy
                        : _host.PixelsPerSecond,
                    VisibleStartSeconds = 0,
                    PlayheadSeconds = 0
                };
            _previewView = CloneView(entry?.PreviewView);

            if (entry?.IsTasksPaneOpen is { } open)
                _host.IsTasksPaneOpen = open;

            _windowPlacement = entry?.Window is { } window
                ? new WindowPlacementDto
                {
                    Left = window.Left,
                    Top = window.Top,
                    Width = window.Width,
                    Height = window.Height,
                    State = window.State
                }
                : null;
            _host.PendingWindowPlacement = _windowPlacement;
            _host.NotifyPendingWindowPlacement();

            var wantPreview = entry?.IsPreviewMode == true && _host.HasKeptMaterial;
            if (wantPreview)
            {
                _host.IsPreviewMode = true;
                ApplyViewState(_previewView, previewMode: true);
            }
            else
            {
                if (_host.IsPreviewMode)
                    _host.IsPreviewMode = false;
                ApplyViewState(_editView, previewMode: false);
            }
        }
        finally
        {
            IsRestoring = false;
        }
    }

    public void ReportTimelineVisibleStart(double visibleStartSeconds)
    {
        _visibleStartSeconds = Math.Max(0, visibleStartSeconds);
        if (IsRestoring || SuppressViewCapture)
            return;
        CaptureActiveViewState();
        Persist(force: false);
    }

    public void ReportWindowPlacement(WindowPlacementDto placement, bool forcePersist = false)
    {
        ArgumentNullException.ThrowIfNull(placement);
        _windowPlacement = new WindowPlacementDto
        {
            Left = placement.Left,
            Top = placement.Top,
            Width = placement.Width,
            Height = placement.Height,
            State = placement.State
        };
        if (!IsRestoring)
            Persist(force: forcePersist);
    }

    private static AbridgedVersionSet CreateDefaultVersionSet(TimeSpan duration) =>
        AbridgedVersionSet.CreateDefault(duration).Match(
            set => set,
            error => throw new InvalidOperationException($"{error.Code}: {error.Message}"));

    private static MarkerCacheService CreateMarkerCache()
    {
        var dir = Environment.GetEnvironmentVariable("VIDEOABRIDGE_MARKER_CACHE");
        return string.IsNullOrWhiteSpace(dir)
            ? new MarkerCacheService()
            : new MarkerCacheService(dir);
    }
}

using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using VideoAbridge.Core.Editing;
using VideoAbridge.Core.Export;
using VideoAbridge.Core.Preview;
using VideoAbridge.ViewModels;

namespace VideoAbridge.Services;

/// <summary>Realtime Preview dual-HWND playback: XF sessions, seek gate, and clip cache.</summary>
internal sealed class PreviewPlayback(
    IPreviewPlaybackHost host,
    XfPreviewCache cache) : IDisposable
{
    private readonly IPreviewPlaybackHost _host = host;
    private readonly VideoPlayerService _xf = new();
    private readonly XfPreviewCache _cache = cache;
    private VideoPlayerService Source => _host.SourcePlayer;

    private string? _xfClipLoadedPath;
    private XfPreviewSegmentKey? _xfPreparedKey;
    private bool _xfSessionActive;
    private XfPreviewSegmentKey _xfSessionKey;
    private DateTime _xfSessionUtcStart;
    private double _xfSessionProgress0;
    private TimeSpan _xfSessionJumpTo;
    private DispatcherTimer? _xfSessionTimer;
    private DispatcherTimer? _xfPostCutParkTimer;
    private XfPreviewSegmentKey _xfPostCutParkKey;
    private TimeSpan _xfPostCutParkTo;
    private bool _xfPostCutParkPending;
    private ExportPlan? _plan;
    private PreviewTimeMap? _map;
    private AbridgedTimelineLayout? _layout;
    private TimeSpan? _seekGateTarget;
    private DateTime _seekGateUntilUtc;
    private bool _inCrossfade;
    private bool _deferEndCrossfade;
    private TimeSpan? _crossfadeExitPin;
    private int _crossfadeExitHoldTicks;
    private CancellationTokenSource? _xfCacheCts;
    private bool _disposed;
    private const int CrossfadeExitHoldTicks = 3;

    public VideoPlayerService XfPlayer => _xf;
    public ExportPlan? Plan => _plan;
    public PreviewTimeMap? Map => _map;
    public AbridgedTimelineLayout? Layout => _layout;
    public bool IsXfSessionActive => _xfSessionActive;
    public bool ShowsXfLayer => _xfSessionActive || _deferEndCrossfade;
    public bool InCrossfadeOrDeferredExit => _inCrossfade || _deferEndCrossfade;

    public void SeekSourceOrAbridged(TimeSpan time)
    {
        if (_host.IsPreviewMode && _map is not null)
        {
            if (_host.Timeline is not null)
                time = _host.Timeline.SnapToNearestKept(time);
            SeekAbridged(_map.ToAbridged(time));
            return;
        }

        _host.Playhead = time;
        SyncAbridgedPlayheadFromSource(time);
        EndVisuals();
        GateSeek(time);
        Source.Seek(time);
    }

    /// <summary>Preview timeline seek: <paramref name="abridged"/> is export-clock time.</summary>
    public void SeekAbridged(TimeSpan abridged)
    {
        if (_map is null || _plan is null || _host.Timeline is null)
            return;

        if (abridged < TimeSpan.Zero)
            abridged = TimeSpan.Zero;
        else if (abridged > _map.AbridgedDuration)
            abridged = _map.AbridgedDuration;

        var seek = PreviewSeekState.FromAbridged(_plan, _map, abridged);
        _host.AbridgedPlayhead = seek.AbridgedTime;
        _host.Playhead = seek.PlayheadSourceTime;
        ApplyPreviewSeekVisuals(seek);
    }

    private void SyncAbridgedPlayheadFromSource(TimeSpan sourceTime)
    {
        if (_map is null)
            return;
        _host.AbridgedPlayhead = _map.ToAbridged(sourceTime);
    }

    public void HandleSourceTime(TimeSpan time)
    {
        if (_host.Timeline is null || !_host.IsPreviewMode || _plan is null || _map is null)
        {
            _host.Playhead = time;
            return;
        }

        var frameEps = TimeSpan.FromSeconds(PreviewVisualState.FrameEpsilonSeconds);

        // XF session owns the abridged clock; source HWND is parked on the post-XF frame.
        if (_xfSessionActive)
        {
            if (_seekGateTarget is { } xfGate && AbsDiff(time, xfGate) <= frameEps * 2)
                _seekGateTarget = null;

            return;
        }

        if (_seekGateTarget is { } gate)
        {
            if (AbsDiff(time, gate) <= frameEps * 2)
            {
                _seekGateTarget = null;
            }
            else if (DateTime.UtcNow < _seekGateUntilUtc)
            {
                _host.Playhead = gate;
                SyncAbridgedPlayheadFromSource(gate);
                return;
            }
            else
            {
                GateSeek(gate);
                _host.Playhead = gate;
                SyncAbridgedPlayheadFromSource(gate);
                Source.Seek(gate);
                return;
            }
        }

        var state = PreviewVisualState.Evaluate(_plan, _map, time);
        _host.Playhead = state.PlayheadSourceTime;
        SyncAbridgedPlayheadFromSource(state.PlayheadSourceTime);
        _host.PreviewBlackoutOpacity = state.BlackoutOpacity;

        if (state.JumpPrimaryTo is { } jump)
        {
            if (_seekGateTarget is { } active && AbsDiff(active, jump) <= frameEps)
            {
                _host.Playhead = active;
                SyncAbridgedPlayheadFromSource(active);
                return;
            }

            // Hard-cut / unprepared gap. XF exits use FinishXfSession instead.
            if (_inCrossfade || _deferEndCrossfade)
                BeginDeferredCrossfadeExit(jump);
            else
                EndVisuals();

            GateSeek(jump);
            _host.Playhead = jump;
            SyncAbridgedPlayheadFromSource(jump);
            Source.Seek(jump);
            ApplyVolumes(state.BlackoutOpacity, xfMix: 0);
            if (state.PreviewComplete && _host.IsPlaying)
                _host.PausePlayback();
            return;
        }

        if (state.PreviewComplete)
        {
            EndVisuals();
            ApplyVolumes(state.BlackoutOpacity, xfMix: 0);
            if (_host.IsPlaying)
                _host.PausePlayback();
            return;
        }

        ApplyRealtimeCrossfadeBlend(state, time);
    }

    /// <summary>
    /// Dual VideoView Preview: kept-run preloads the next XF clip; XF enter toggles Visibility
    /// to the clip HWND (source parked); XF end toggles back and resumes source.
    /// </summary>
    private void ApplyRealtimeCrossfadeBlend(PreviewVisualState state, TimeSpan primaryTime)
    {
        if (state.InCrossfade)
        {
            _deferEndCrossfade = false;
            _crossfadeExitPin = null;
            _crossfadeExitHoldTicks = 0;
            if (XfPreviewSegment.TryResolveAtPrimaryTime(
                    _plan!,
                    primaryTime,
                    out var key,
                    out var progress01))
            {
                EnterXfSession(key, progress01, playClip: _host.IsPlaying);
            }

            return;
        }

        PrepareOutgoingClip(primaryTime);

        if (_deferEndCrossfade)
            TryFinishDeferredCrossfadeExit(primaryTime);
        else
            ApplyVolumes(state.BlackoutOpacity, xfMix: 0);
    }

    /// <summary>On kept-run: load the outgoing XF clip and park it at frame 0 (paused).</summary>
    public void PrepareOutgoingClip(TimeSpan primaryTime)
    {
        if (_xfSessionActive || _plan is null || _host.VideoPath is null)
            return;
        if (!_host.TryEnsureVideoContentId())
            return;

        if (!XfPreviewSegment.TryGetOutgoingXfInSolo(
                _plan,
                primaryTime,
                out var key,
                out _,
                out var soloStart,
                out var soloEnd))
        {
            return;
        }

        // Once per upcoming XF — avoid re-loading the clip on every TimeChanged tick.
        if (_xfPreparedKey is { } prepared && prepared.Equals(key) && _xfClipLoadedPath is not null)
            return;

        // After a cut, long kept-runs delay the next Load while playing so LibVLC is not busy
        // right as the source HWND resumes; stop or 500ms into the solo lifts the deferral.
        if (XfPreviewSegment.ShouldDeferOutgoingXfPreload(
                primaryTime,
                soloStart,
                soloEnd,
                _host.IsPlaying))
        {
            return;
        }

        EnsureXfClipLoaded(key, seekTo: TimeSpan.Zero, play: false, reportErrors: false);
    }

    /// <summary>
    /// Enter dissolve: freeze source on the pre-cut frame, show XF on top, then seek source to
    /// post-XF (so the handoff never flashes the continuation under the cut). Scrub passes
    /// playClip=false and seeks the clip to <paramref name="progress01"/>.
    /// </summary>
    private void EnterXfSession(XfPreviewSegmentKey key, double progress01, bool playClip)
    {
        progress01 = Math.Clamp(progress01, 0, 1);
        var jumpTo = XfPreviewSegment.PostXfSourceTime(key);
        var position = TimeSpan.FromSeconds(progress01 * key.Crossfade.TotalSeconds);

        if (_xfSessionActive && _xfSessionKey.Equals(key))
        {
            // Same dissolve: scrub updates clip position; play only starts the clip.
            if (!playClip)
            {
                EnsureXfClipLoaded(key, position, play: false, reportErrors: true);
                _xfSessionProgress0 = progress01;
                _xfSessionUtcStart = DateTime.UtcNow;
                UpdateXfSessionPlayhead(progress01);
            }
            else
            {
                ResumeSession();
            }

            return;
        }

        if (_xfSessionActive)
            EndXfSession(resumeSource: false);
        if (!EnsureXfClipLoaded(key, position, play: playClip, reportErrors: true))
            return;

        // Freeze the outgoing (pre-cut) frame while source is still the visible layer.
        Source.Suspend();
        Source.SetVolume(0);

        _xfSessionActive = true;
        _xfSessionKey = key;
        _xfPreparedKey = key;
        _xfSessionProgress0 = progress01;
        _xfSessionUtcStart = DateTime.UtcNow;
        _xfSessionJumpTo = jumpTo;
        _inCrossfade = true;
        _deferEndCrossfade = false;
        _host.NotifyXfLayerVisibility();

        // Seek to the post-cut frame only after XF Visibility has been applied — otherwise the
        // continuation can flash on the source HWND before the cut layer covers it. Long cuts
        // wait another 500ms so LibVLC is not busy at the dissolve start.
        GateSeek(jumpTo);
        SchedulePostCutSourcePark(key, jumpTo);

        UpdateXfSessionPlayhead(progress01);
        ApplyXfSessionVolumes();

        if (playClip)
            StartXfSessionTimer();
        else
            StopXfSessionTimer();
    }

    private void SchedulePostCutSourcePark(XfPreviewSegmentKey sessionKey, TimeSpan parkTo)
    {
        CancelPostCutSourcePark(flush: false);

        if (!XfPreviewSegment.ShouldDeferPostCutSourcePark(sessionKey.Crossfade))
        {
            Application.Current?.Dispatcher.BeginInvoke(
                () => ParkSourceAfterXfLayerShown(sessionKey, parkTo),
                DispatcherPriority.Loaded);
            return;
        }

        _xfPostCutParkKey = sessionKey;
        _xfPostCutParkTo = parkTo;
        _xfPostCutParkPending = true;
        _xfPostCutParkTimer = new DispatcherTimer
        {
            Interval = XfPreviewSegment.PreloadDelayAfterSoloStart,
        };
        _xfPostCutParkTimer.Tick += OnPostCutSourceParkTimerTick;
        _xfPostCutParkTimer.Start();
    }

    private void OnPostCutSourceParkTimerTick(object? sender, EventArgs e)
    {
        StopPostCutSourceParkTimer();
        if (!_xfPostCutParkPending)
            return;

        var sessionKey = _xfPostCutParkKey;
        var parkTo = _xfPostCutParkTo;
        _xfPostCutParkPending = false;
        ParkSourceAfterXfLayerShown(sessionKey, parkTo);
    }

    private void ParkSourceAfterXfLayerShown(XfPreviewSegmentKey sessionKey, TimeSpan parkTo)
    {
        if (!_xfSessionActive || !_xfSessionKey.Equals(sessionKey))
            return;

        GateSeek(parkTo);
        // Seek alone while Suspended often keeps the pre-cut frame; force a decode then pause.
        Source.SeekAndPark(parkTo);
    }

    /// <summary>
    /// Drop a pending post-cut park timer. When <paramref name="flush"/> is true and a park is
    /// still outstanding, seek immediately (without SeekAndPark) so XF end can Play from the
    /// continuation frame without a park handler re-pausing.
    /// </summary>
    private void CancelPostCutSourcePark(bool flush)
    {
        StopPostCutSourceParkTimer();
        if (!_xfPostCutParkPending)
            return;

        var sessionKey = _xfPostCutParkKey;
        var parkTo = _xfPostCutParkTo;
        _xfPostCutParkPending = false;
        if (!flush || !_xfSessionActive || !_xfSessionKey.Equals(sessionKey))
            return;

        GateSeek(parkTo);
        Source.Seek(parkTo);
    }

    private void StopPostCutSourceParkTimer()
    {
        if (_xfPostCutParkTimer is null)
            return;

        _xfPostCutParkTimer.Stop();
        _xfPostCutParkTimer.Tick -= OnPostCutSourceParkTimerTick;
        _xfPostCutParkTimer = null;
    }

    private bool EnsureXfClipLoaded(
        XfPreviewSegmentKey key,
        TimeSpan seekTo,
        bool play,
        bool reportErrors)
    {
        if (!_host.TryEnsureVideoContentId() || _host.VideoPath is null)
            return false;

        var path = _cache.GetPath(_host.VideoContentId!, key);
        if (!File.Exists(path) || new FileInfo(path).Length <= 0)
        {
            QueueCacheRefresh();
            if (reportErrors)
                _host.ReportError("Preview XF clip is not ready yet.");
            return false;
        }

        try
        {
            if (!string.Equals(_xfClipLoadedPath, path, StringComparison.OrdinalIgnoreCase)
                || _xfPreparedKey is not { } prepared
                || !prepared.Equals(key))
            {
                _xf.Load(path);
                _xfClipLoadedPath = path;
            }

            _xfPreparedKey = key;
            // Always seek (including t=0 preload): ShowFirstFrame alone can leave the hidden XF
            // HWND black until Visibility toggles at the cut.
            _xf.SeekPlaying(seekTo, play);

            return true;
        }
        catch (InvalidOperationException ex)
        {
            if (reportErrors)
                _host.ReportError($"Preview XF clip failed: {ex.Message}");
            return false;
        }
        catch (ArgumentException ex)
        {
            if (reportErrors)
                _host.ReportError($"Preview XF clip failed: {ex.Message}");
            return false;
        }
        catch (IOException ex)
        {
            if (reportErrors)
                _host.ReportError($"Preview XF clip failed: {ex.Message}");
            return false;
        }
        catch (COMException ex)
        {
            if (reportErrors)
                _host.ReportError($"Preview XF clip failed: {ex.Message}");
            return false;
        }
    }

    private void StartXfSessionTimer()
    {
        _xfSessionTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _xfSessionTimer.Tick -= OnXfSessionTick;
        _xfSessionTimer.Tick += OnXfSessionTick;
        _xfSessionTimer.Start();
    }

    private void StopXfSessionTimer()
    {
        if (_xfSessionTimer is null)
            return;
        _xfSessionTimer.Stop();
        _xfSessionTimer.Tick -= OnXfSessionTick;
    }

    private void OnXfSessionTick(object? sender, EventArgs e) => TickXfSession();

    private void TickXfSession()
    {
        if (!_xfSessionActive || _map is null || !_host.IsPreviewMode)
        {
            EndXfSession(resumeSource: false);
            return;
        }

        if (!_host.IsPlaying)
        {
            FreezeSessionForPause();
            return;
        }

        var xfSecs = _xfSessionKey.Crossfade.TotalSeconds;
        var u = xfSecs > 1e-9
            ? _xfSessionProgress0 + (DateTime.UtcNow - _xfSessionUtcStart).TotalSeconds / xfSecs
            : 1;
        u = Math.Clamp(u, 0, 1);
        UpdateXfSessionPlayhead(u);

        if (_seekGateTarget is { } gate)
        {
            if (Source.TryGetTime(out var primary)
                && AbsDiff(primary, gate) <= TimeSpan.FromSeconds(PreviewVisualState.FrameEpsilonSeconds) * 2)
            {
                _seekGateTarget = null;
            }
            else if (DateTime.UtcNow >= _seekGateUntilUtc)
            {
                GateSeek(gate);
                Source.Seek(gate);
            }
        }

        if (u < 1)
            return;

        FinishXfSession();
    }

    private void UpdateXfSessionPlayhead(double progress01)
    {
        if (_map is null)
            return;

        var gap = _xfSessionKey.IncomingStart - _xfSessionKey.OutgoingEnd;
        var playhead = _xfSessionKey.OutgoingEnd
            + TimeSpan.FromSeconds(progress01 * gap.TotalSeconds);
        _host.Playhead = playhead;
        SyncAbridgedPlayheadFromSource(playhead);
    }

    private void ApplyXfSessionVolumes()
    {
        Source.SetVolume(0);
        // XF clip carries dissolve audio while source is parked.
        try
        {
            _xf.SetVolume(100);
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (InvalidOperationException)
        {
            // ignore
        }
        catch (COMException)
        {
            // ignore
        }
    }

    public void ResumeSession()
    {
        if (!_xfSessionActive)
            return;

        _xfSessionUtcStart = DateTime.UtcNow;
        var position = TimeSpan.FromSeconds(_xfSessionProgress0 * _xfSessionKey.Crossfade.TotalSeconds);
        EnsureXfClipLoaded(_xfSessionKey, position, play: true, reportErrors: true);
        Source.Suspend();
        ApplyXfSessionVolumes();
        StartXfSessionTimer();
    }

    public void FreezeSessionForPause()
    {
        if (!_xfSessionActive)
            return;

        var xfSecs = _xfSessionKey.Crossfade.TotalSeconds;
        var u = xfSecs > 1e-9
            ? _xfSessionProgress0 + (DateTime.UtcNow - _xfSessionUtcStart).TotalSeconds / xfSecs
            : 1;
        u = Math.Clamp(u, 0, 1);
        _xfSessionProgress0 = u;
        _xfSessionUtcStart = DateTime.UtcNow;
        StopXfSessionTimer();
        UpdateXfSessionPlayhead(u);

        var position = TimeSpan.FromSeconds(u * xfSecs);
        EnsureXfClipLoaded(_xfSessionKey, position, play: false, reportErrors: false);
        PausePlayer(_xf);
        Source.Suspend();
    }

    /// <summary>XF end: clip already finished; source is parked — only Play.</summary>
    private void FinishXfSession()
    {
        if (!_xfSessionActive)
            return;

        // Flush before clearing _xfSessionActive so a deferred park still applies.
        CancelPostCutSourcePark(flush: true);
        StopXfSessionTimer();
        PausePlayer(_xf);
        _inCrossfade = false;
        _xfSessionActive = false;
        _host.NotifyXfLayerVisibility();

        _host.PreviewBlackoutOpacity = _plan is not null && _map is not null
            ? PreviewVisualState.BlackoutOpacityFor(
                _plan,
                _map.ToAbridged(_xfSessionJumpTo),
                _map.AbridgedDuration)
            : 0;

        _host.Playhead = _xfSessionJumpTo;
        SyncAbridgedPlayheadFromSource(_xfSessionJumpTo);
        ApplyVolumes(_host.PreviewBlackoutOpacity, xfMix: 0);

        if (_host.IsPlaying)
            Source.Play();
    }

    private void EndXfSession(bool resumeSource)
    {
        CancelPostCutSourcePark(flush: resumeSource);
        StopXfSessionTimer();
        _xfSessionActive = false;
        _inCrossfade = false;
        PausePlayer(_xf);
        try
        {
            _xf.SetVolume(0);
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (InvalidOperationException)
        {
            // ignore
        }
        catch (COMException)
        {
            // ignore
        }

        _host.NotifyXfLayerVisibility();
        if (resumeSource && _host.IsPlaying)
            Source.Play();
    }

    public void Enter(bool restoreSavedView)
    {
        if (_host.Timeline is null || _host.VideoPath is null)
        {
            _host.IsPreviewMode = false;
            return;
        }

        if (_host.IsPlaying)
            _host.PausePlayback();

        try
        {
            Source.Load(_host.VideoPath);
            Source.SetVolume(100);
        }
        catch (InvalidOperationException ex)
        {
            _host.ReportError(ex.Message);
            _host.IsPreviewMode = false;
            return;
        }
        catch (ArgumentException ex)
        {
            _host.ReportError(ex.Message);
            _host.IsPreviewMode = false;
            return;
        }
        catch (IOException ex)
        {
            _host.ReportError(ex.Message);
            _host.IsPreviewMode = false;
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            _host.ReportError(ex.Message);
            _host.IsPreviewMode = false;
            return;
        }

        ResetXfClipPlayer();
        _host.TryEnsureVideoContentId();
        RefreshModel(seekToPlayhead: !restoreSavedView);
        QueueCacheRefresh();
    }

    public void Exit()
    {
        EndVisuals();
        ResetXfClipPlayer();
        _plan = null;
        _map = null;
        _layout = null;
        _host.NotifyPreviewModelChanged();
        _seekGateTarget = null;
        _host.PreviewBlackoutOpacity = 0;
        Source.SetVolume(100);
        _host.RefreshStatusBar();
    }

    public void RefreshModel(bool seekToPlayhead)
    {
        if (!_host.IsPreviewMode || _host.Timeline is null)
            return;

        ExportPlan? plan = null;
        _host.Timeline.TryBuildExportPlan().Match(
            value => plan = value,
            _ => { });
        if (plan is null)
        {
            _host.IsPreviewMode = false;
            return;
        }

        _plan = plan;
        _map = PreviewTimeMap.FromPlan(_plan);
        _layout = AbridgedTimelineLayout.FromTimeline(_host.Timeline);
        _host.NotifyPreviewModelChanged();
        EndVisuals();

        if (seekToPlayhead)
        {
            var snapped = _host.Timeline.SnapToNearestKept(_host.Playhead);
            SeekAbridged(_map.ToAbridged(snapped));
        }
        else
        {
            SeekAbridged(_host.AbridgedPlayhead);
        }
    }

    private void ApplyPreviewSeekVisuals(PreviewSeekState seek)
    {
        _host.PreviewBlackoutOpacity = seek.BlackoutOpacity;
        if (seek.InCrossfade && _plan is not null)
        {
            _deferEndCrossfade = false;
            _crossfadeExitPin = null;
            _crossfadeExitHoldTicks = 0;
            // Scrub/click into XF: seek clip to dissolve progress; park source on post-XF.
            if (XfPreviewSegment.TryResolveAtPrimaryTime(
                    _plan,
                    seek.PrimarySourceTime,
                    out var key,
                    out var progress01))
            {
                EnterXfSession(key, progress01, playClip: _host.IsPlaying);
            }

            return;
        }

        if (_xfSessionActive)
            EndXfSession(resumeSource: false);

        if (_deferEndCrossfade)
        {
            BeginDeferredCrossfadeExit(seek.PrimarySourceTime);
            ApplyVolumes(seek.BlackoutOpacity, xfMix: 0);
            return;
        }

        // Kept-run scrub: seek source here; preload next XF clip.
        GateSeek(seek.PrimarySourceTime);
        Source.Seek(seek.PrimarySourceTime);
        EndVisuals();
        PrepareOutgoingClip(seek.PrimarySourceTime);
        ApplyVolumes(seek.BlackoutOpacity, xfMix: 0);
    }

    private void BeginDeferredCrossfadeExit(TimeSpan pinPrimaryTo)
    {
        _deferEndCrossfade = true;
        _crossfadeExitPin = pinPrimaryTo;
        _crossfadeExitHoldTicks = 0;
        PausePlayer(_xf);
        _host.NotifyXfLayerVisibility();
    }

    private void TryFinishDeferredCrossfadeExit(TimeSpan primaryTime)
    {
        if (_crossfadeExitPin is not { } pin)
        {
            EndVisuals();
            ApplyVolumes(_host.PreviewBlackoutOpacity, xfMix: 0);
            return;
        }

        var frameEps = TimeSpan.FromSeconds(PreviewVisualState.FrameEpsilonSeconds);
        if (AbsDiff(primaryTime, pin) <= frameEps * 2)
        {
            _crossfadeExitHoldTicks++;
            if (_crossfadeExitHoldTicks >= CrossfadeExitHoldTicks)
            {
                EndVisuals();
                ApplyVolumes(_host.PreviewBlackoutOpacity, xfMix: 0);
            }

            return;
        }

        _crossfadeExitHoldTicks = 0;
    }

    public void ResetXfClipPlayer()
    {
        CancelPostCutSourcePark(flush: false);
        StopXfSessionTimer();
        _xfSessionActive = false;
        PausePlayer(_xf);
        try
        {
            _xf.SetVolume(0);
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (InvalidOperationException)
        {
            // ignore
        }
        catch (COMException)
        {
            // ignore
        }

        _xfClipLoadedPath = null;
        _xfPreparedKey = null;
    }

    public void EndVisuals()
    {
        CancelPostCutSourcePark(flush: false);
        StopXfSessionTimer();
        _xfSessionActive = false;
        _inCrossfade = false;
        _deferEndCrossfade = false;
        _crossfadeExitPin = null;
        _crossfadeExitHoldTicks = 0;
        PausePlayer(_xf);
        try
        {
            _xf.SetVolume(0);
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (InvalidOperationException)
        {
            // ignore
        }
        catch (COMException)
        {
            // ignore
        }

        _host.NotifyXfLayerVisibility();
    }

    private void ApplyVolumes(double blackoutOpacity, double xfMix)
    {
        var audible = Math.Clamp(1.0 - blackoutOpacity, 0, 1);
        var mix = Math.Clamp(xfMix, 0, 1);
        var primary = (int)Math.Round(100 * audible * (1.0 - mix));
        var xf = (int)Math.Round(100 * audible * mix);
        Source.SetVolume(primary);
        try
        {
            _xf.SetVolume(xf);
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (InvalidOperationException)
        {
            // ignore
        }
        catch (COMException)
        {
            // ignore
        }
    }


    public void QueueCacheRefresh()
    {
        if (_host.VideoPath is null || _host.Timeline is null)
            return;
        if (!_host.TryEnsureVideoContentId())
            return;

        CancelCacheWork();
        var cts = new CancellationTokenSource();
        _xfCacheCts = cts;
        _ = EnsureAllXfSegmentsAsync(cts.Token);
    }

    public void CancelCacheWork()
    {
        if (_xfCacheCts is null)
            return;
        try
        {
            _xfCacheCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }

        try
        {
            _xfCacheCts.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }

        _xfCacheCts = null;
    }

    private async Task EnsureAllXfSegmentsAsync(CancellationToken cancellationToken)
    {
        if (_host.VideoPath is null || _host.VideoContentId is null)
            return;

        ExportPlan? plan = null;
        _host.Timeline?.TryBuildExportPlan().Match(value => plan = value, _ => { });
        if (plan is null)
            return;

        var segments = XfPreviewSegment.FromExportPlan(plan);
        if (segments.Length == 0)
            return;

        var videoPath = _host.VideoPath;
        var contentId = _host.VideoContentId;
        var missing = segments
            .Where(s => !_cache.Exists(contentId, s.Key))
            .ToArray();
        if (missing.Length == 0)
            return;

        LongTaskItem? task = null;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;

        await dispatcher.InvokeAsync(() =>
        {
            task = _host.CreateTask($"Preview XF ({missing.Length})", openPane: false);
            task.CanCancel = true;
            task.CancelCommand = new RelayCommand(CancelCacheWork);
        }).Task.ConfigureAwait(false);

        try
        {
            for (var i = 0; i < missing.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (key, segmentPlan) = missing[i];
                var index = i;
                var progress = new Progress<double>(p =>
                {
                    if (task is null)
                        return;
                    task.Progress = (index + p) / missing.Length;
                });
                await _cache.EnsureAsync(
                    videoPath,
                    contentId,
                    key,
                    segmentPlan,
                    progress,
                    onLogLine: line => task?.AppendLog(line),
                    cancellationToken).ConfigureAwait(false);
            }

            if (task is not null)
            {
                var completed = task;
                await dispatcher.InvokeAsync(() =>
                {
                    completed.Progress = 1;
                    completed.IsCompleted = true;
                    completed.CanCancel = false;
                    completed.DismissCommand = new RelayCommand(() => _host.DismissTask(completed));
                    _host.NotifyTasksPaneChrome();
                }).Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (task is not null)
            {
                var cancelled = task;
                await dispatcher.InvokeAsync(() => _host.RemoveTask(cancelled)).Task.ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException ex)
        {
            var message = ex.Message;
            var failed = task;
            await dispatcher.InvokeAsync(() =>
            {
                if (failed is not null)
                    _host.RemoveTask(failed);
                _host.ReportError($"Preview XF encode failed: {message}");
            }).Task.ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            var message = ex.Message;
            var failed = task;
            await dispatcher.InvokeAsync(() =>
            {
                if (failed is not null)
                    _host.RemoveTask(failed);
                _host.ReportError($"Preview XF encode failed: {message}");
            }).Task.ConfigureAwait(false);
        }
    }

    public void GateSeek(TimeSpan target)
    {
        _seekGateTarget = target;
        _seekGateUntilUtc = DateTime.UtcNow.AddMilliseconds(1200);
    }

    private static TimeSpan AbsDiff(TimeSpan a, TimeSpan b) => a > b ? a - b : b - a;

    private static void PausePlayer(VideoPlayerService? player)
    {
        try
        {
            player?.Pause();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (COMException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        CancelCacheWork();
        EndVisuals();
        ResetXfClipPlayer();
        _xf.Dispose();
        _disposed = true;
    }
}

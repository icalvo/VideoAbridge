using System.Runtime.InteropServices;
using VideoAbridge.Core.Preview;
using VideoAbridge.Services;

namespace VideoAbridge.ViewModels;

internal sealed partial class MainViewModel
{
    /// <summary>Select sticky Left/Right mode (keys 5–9). Marker is ignored in Preview.</summary>
    public void SetPlayheadMoveMode(PlayheadMoveMode mode) => _playheadNav.SetMoveMode(mode);

    /// <summary>Seek-and-pause by the sticky move mode. Returns true if the playhead moved.</summary>
    public bool MovePlayheadByMode(int direction) => _playheadNav.MoveByMode(direction);

    /// <summary>
    /// Nudge selected manual markers by the sticky move mode (Ctrl+Left/Right).
    /// Marker and Cut modes are disabled. Cut selection moves its delimiting manual markers.
    /// On failure, shows a warning with the reason.
    /// </summary>
    public bool MoveSelectionByMode(int direction) => _playheadNav.MoveSelectionByMode(direction);

    private void SyncPlayheadMoveModeForPreview(bool enteringPreview) =>
        _playheadNav.SyncMoveModeForPreview(enteringPreview);

    /// <summary>Seek-and-pause to previous/next marker. Returns true if the playhead moved.</summary>
    public bool JumpPlayheadToMarker(int direction) => _playheadNav.JumpToMarker(direction);

    /// <summary>Seek-and-pause to previous/next deleted-run center. Returns true if the playhead moved.</summary>
    public bool JumpPlayheadToCutCenter(int direction) => _playheadNav.JumpToCutCenter(direction);

    /// <summary>
    /// Preview: seek-and-pause to the previous/next cut or fade lead-in
    /// (<see cref="PreviewOverlayNavigation.LeadIn"/> before the range, capped at zero).
    /// </summary>
    public bool JumpAbridgedPlayheadToOverlay(int direction) => _playheadNav.JumpToOverlay(direction);

    public void ActivateTimelineFocus(bool extendSelection) =>
        _playheadNav.ActivateTimelineFocus(extendSelection);

    public void SyncFocusFromPlayhead() => _playheadNav.SyncFocusFromPlayhead();

    private void PauseIfPlaying()
    {
        if (!IsPlaying)
            return;
        PausePlayback();
    }

    public void PausePlayback()
    {
        if (_preview.IsXfSessionActive)
        {
            FreezeXfSessionForPause();
        }
        else
        {
            // Do not Pause the prefetched XF decoder outside a session — that races soft-decode
            // and spams libavcodec "get_buffer() failed" on the console.
            _player.Pause();
        }

        IsPlaying = false;
    }

    private static void TryPlayerPause(VideoPlayerService? player)
    {
        try
        {
            player?.Pause();
        }
        catch (ObjectDisposedException)
        {
            // ignore teardown races
        }
        catch (InvalidOperationException)
        {
            // ignore teardown races
        }
        catch (COMException)
        {
            // ignore teardown races
        }
    }

    private static void TryPlayerPlay(VideoPlayerService? player)
    {
        try
        {
            player?.Play();
        }
        catch (ObjectDisposedException)
        {
            // ignore teardown races
        }
        catch (InvalidOperationException)
        {
            // ignore teardown races
        }
        catch (COMException)
        {
            // ignore teardown races
        }
    }

    PreviewTimeMap? IPlayheadNavigatorHost.PreviewMap => _preview.Map;

    AbridgedTimelineLayout? IPlayheadNavigatorHost.PreviewLayout => _preview.Layout;

    void IPlayheadNavigatorHost.PauseIfPlaying() => PauseIfPlaying();

    void IPlayheadNavigatorHost.ApplyTimelineEdit(Result<Timeline> result) => Apply(result);

    void IPlayheadNavigatorHost.ToggleMarkerSelection(MarkerId markerId, bool extendSelection) =>
        ToggleMarkerSelection(markerId, extendSelection);

    void IPlayheadNavigatorHost.SelectDeletedRun(DeletedRunId runId) =>
        _edits.SelectDeletedRun(runId);
}

using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using VideoAbridge.Core.Editing;
using VideoAbridge.FFmpeg;
using VideoAbridge.ViewModels;

namespace VideoAbridge.Services;

/// <summary>Marker strip thumbnails and sidebar selection-preview frames.</summary>
internal sealed class ThumbnailPipeline(IThumbnailPipelineHost host) : IDisposable
{
    private readonly IThumbnailPipelineHost _host = host;
    private readonly ThumbnailExtractor _thumbnails = new();
    private int _thumbnailRefreshSuspendCount;
    private CancellationTokenSource? _thumbnailCts;
    private CancellationTokenSource? _selectionPreviewCts;
    private TimeSpan _selectionPreviewLeftSeek;
    private TimeSpan _selectionPreviewRightSeek;
    private bool _disposed;

    public void SuspendRefresh() => _thumbnailRefreshSuspendCount++;

    public void ResumeRefresh()
    {
        if (_thumbnailRefreshSuspendCount > 0)
            _thumbnailRefreshSuspendCount--;
        // Scene-detect thumbs are added incrementally; skip a full rebuild here to avoid flicker.
    }

    public bool IsRefreshSuspended => _thumbnailRefreshSuspendCount > 0;

    public async Task EnsureMarkerThumbnailAsync(
        MarkerId markerId,
        TimeSpan time,
        string path,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        string? before = null;
        string? after = null;
        try
        {
            before = await _thumbnails.ExtractAsync(path, time, ThumbnailSide.Before, duration, cancellationToken)
                .ConfigureAwait(false);
            after = await _thumbnails.ExtractAsync(path, time, ThumbnailSide.After, duration, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException)
        {
            // ignore thumb failures
        }
        catch (UnauthorizedAccessException)
        {
            // ignore thumb failures
        }
        catch (InvalidOperationException)
        {
            // ignore thumb failures
        }

        if (cancellationToken.IsCancellationRequested || _host.VideoPath != path)
            return;

        var thumb = new MarkerThumbViewModel
        {
            MarkerId = markerId,
            Time = time,
            BeforeImage = LoadBitmap(before),
            AfterImage = LoadBitmap(after)
        };

        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested || _host.VideoPath != path)
                return;

            var existing = _host.MarkerThumbs.FirstOrDefault(t => t.MarkerId == markerId);
            if (existing is not null)
                _host.MarkerThumbs.Remove(existing);
            _host.MarkerThumbs.Add(thumb);
        }).Task.ConfigureAwait(false);
    }

    public async Task RefreshThumbnailsAsync()
    {
        if (_host.Timeline is null || _host.VideoPath is null)
            return;

        if (_thumbnailCts is not null)
        {
            await _thumbnailCts.CancelAsync().ConfigureAwait(false);
            _thumbnailCts.Dispose();
        }

        var cts = new CancellationTokenSource();
        _thumbnailCts = cts;

        var path = _host.VideoPath;
        var duration = _host.Timeline.Duration;
        var markers = _host.Timeline.Markers.ToList();

        await Application.Current.Dispatcher.InvokeAsync(() => _host.MarkerThumbs.Clear()).Task
            .ConfigureAwait(false);

        const int concurrency = 2;
        const int uiBatchSize = 8;
        using var gate = new SemaphoreSlim(concurrency);
        var pendingUi = new List<MarkerThumbViewModel>(uiBatchSize);

        var tasks = markers.Select(async marker =>
        {
            await gate.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                string? before = null;
                string? after = null;
                try
                {
                    before = await _thumbnails
                        .ExtractAsync(path, marker.Time, ThumbnailSide.Before, duration, cts.Token)
                        .ConfigureAwait(false);
                    after = await _thumbnails
                        .ExtractAsync(path, marker.Time, ThumbnailSide.After, duration, cts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (IOException)
                {
                    // ignore thumb failures
                }
                catch (UnauthorizedAccessException)
                {
                    // ignore thumb failures
                }
                catch (InvalidOperationException)
                {
                    // ignore thumb failures
                }

                if (cts.IsCancellationRequested)
                    return;

                var thumb = new MarkerThumbViewModel
                {
                    MarkerId = marker.Id,
                    Time = marker.Time,
                    BeforeImage = LoadBitmap(before),
                    AfterImage = LoadBitmap(after)
                };

                lock (pendingUi)
                {
                    pendingUi.Add(thumb);
                }

                // Flush outside the lock; concurrent flushers are OK (batch may be empty).
                List<MarkerThumbViewModel>? toFlush = null;
                lock (pendingUi)
                {
                    if (pendingUi.Count >= uiBatchSize)
                    {
                        toFlush = [.. pendingUi];
                        pendingUi.Clear();
                    }
                }

                if (toFlush is { Count: > 0 })
                {
                    await Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        if (cts.IsCancellationRequested || _host.VideoPath != path)
                            return;
                        foreach (var item in toFlush)
                        {
                            var existing = _host.MarkerThumbs.FirstOrDefault(t => t.MarkerId == item.MarkerId);
                            if (existing is not null)
                                _host.MarkerThumbs.Remove(existing);
                            _host.MarkerThumbs.Add(item);
                        }
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            finally
            {
                gate.Release();
            }
        });

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
            List<MarkerThumbViewModel> remaining;
            lock (pendingUi)
            {
                remaining = [.. pendingUi];
                pendingUi.Clear();
            }

            if (remaining.Count > 0)
            {
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (cts.IsCancellationRequested || _host.VideoPath != path)
                        return;
                    foreach (var item in remaining)
                    {
                        var existing = _host.MarkerThumbs.FirstOrDefault(t => t.MarkerId == item.MarkerId);
                        if (existing is not null)
                            _host.MarkerThumbs.Remove(existing);
                        _host.MarkerThumbs.Add(item);
                    }
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer refresh
        }
    }

    /// <summary>Sidebar selection strip: on-demand before/after frames for the current selection.</summary>
    public async Task RefreshSelectionPreviewAsync()
    {
        if (_selectionPreviewCts is not null)
        {
            await _selectionPreviewCts.CancelAsync().ConfigureAwait(false);
            _selectionPreviewCts.Dispose();
            _selectionPreviewCts = null;
        }

        if (!TryResolveSelectionPreview(
                out var leftTime,
                out var leftSide,
                out var rightTime,
                out var rightSide))
        {
            await Application.Current.Dispatcher.InvokeAsync(ClearSelectionPreview).Task.ConfigureAwait(false);
            return;
        }

        var path = _host.VideoPath;
        var duration = _host.Timeline?.Duration ?? TimeSpan.Zero;
        if (path is null || duration <= TimeSpan.Zero)
        {
            await Application.Current.Dispatcher.InvokeAsync(ClearSelectionPreview).Task.ConfigureAwait(false);
            return;
        }

        var cts = new CancellationTokenSource();
        _selectionPreviewCts = cts;
        _selectionPreviewLeftSeek = leftTime;
        _selectionPreviewRightSeek = rightTime;

        // Keep prior frames visible until both replacements are ready (no clear/flicker mid-move).

        try
        {
            var leftPath = await _thumbnails
                .ExtractAsync(path, leftTime, leftSide, duration, cts.Token)
                .ConfigureAwait(false);
            var rightPath = await _thumbnails
                .ExtractAsync(path, rightTime, rightSide, duration, cts.Token)
                .ConfigureAwait(false);

            if (cts.IsCancellationRequested)
                return;

            // Sidebar tiles are much larger than timeline thumbs (120px decode).
            const int sidebarDecodeWidth = 480;
            var leftImage = LoadBitmap(leftPath, sidebarDecodeWidth);
            var rightImage = LoadBitmap(rightPath, sidebarDecodeWidth);

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (cts.IsCancellationRequested)
                    return;
                _host.SelectionPreviewLeftImage = leftImage;
                _host.SelectionPreviewRightImage = rightImage;
                _host.HasSelectionPreview = true;
            }).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // superseded
        }
    }

    public void ClearSelectionPreview()
    {
        _host.HasSelectionPreview = false;
        _host.SelectionPreviewLeftImage = null;
        _host.SelectionPreviewRightImage = null;
        _selectionPreviewLeftSeek = default;
        _selectionPreviewRightSeek = default;
    }

    /// <summary>Seek-and-pause to the left or right selection-preview boundary.</summary>
    public void SeekSelectionPreview(bool left)
    {
        if (!_host.HasSelectionPreview || _host.IsPreviewMode)
            return;

        _host.PauseIfPlaying();
        _host.SeekPlayhead(left ? _selectionPreviewLeftSeek : _selectionPreviewRightSeek);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        if (_thumbnailCts is not null)
        {
            _thumbnailCts.CancelAsync().GetAwaiter().GetResult();
            try
            {
                _thumbnailCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // ignore
            }

            _thumbnailCts = null;
        }

        if (_selectionPreviewCts is not null)
        {
            _selectionPreviewCts.CancelAsync().GetAwaiter().GetResult();
            try
            {
                _selectionPreviewCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // ignore
            }

            _selectionPreviewCts = null;
        }

        _disposed = true;
    }

    private bool TryResolveSelectionPreview(
        out TimeSpan leftTime,
        out ThumbnailSide leftSide,
        out TimeSpan rightTime,
        out ThumbnailSide rightSide)
    {
        leftTime = default;
        rightTime = default;
        leftSide = ThumbnailSide.Before;
        rightSide = ThumbnailSide.After;

        if (_host.IsPreviewMode || _host.Timeline is null || _host.VideoPath is null)
            return false;

        if (_host.SelectedDeletedRunId is { } runId)
        {
            var run = _host.Timeline.GetDeletedRuns().FirstOrDefault(r => r.Id == runId);
            if (run is null)
                return false;

            leftTime = run.Range.Start;
            leftSide = ThumbnailSide.Before;
            rightTime = run.Range.End;
            rightSide = ThumbnailSide.After;
            return true;
        }

        if (_host.SelectedMarkerIds.Count == 2
            && _host.TryGetOrderedSelectedMarkerIds(out var leftId, out var rightId))
        {
            var leftMarker = _host.Timeline.Markers.FirstOrDefault(m => m.Id == leftId);
            var rightMarker = _host.Timeline.Markers.FirstOrDefault(m => m.Id == rightId);
            if (leftMarker is null || rightMarker is null)
                return false;

            leftTime = leftMarker.Time;
            leftSide = ThumbnailSide.After;
            rightTime = rightMarker.Time;
            rightSide = ThumbnailSide.Before;
            return true;
        }

        if (_host.SelectedMarkerIds.Count == 1)
        {
            var id = _host.SelectedMarkerIds[0];
            var marker = _host.Timeline.Markers.FirstOrDefault(m => m.Id == id);
            if (marker is null)
                return false;

            leftTime = marker.Time;
            leftSide = ThumbnailSide.Before;
            rightTime = marker.Time;
            rightSide = ThumbnailSide.After;
            return true;
        }

        return false;
    }

    private static BitmapImage? LoadBitmap(string? path, int decodePixelWidth = 120)
    {
        if (path is null || !File.Exists(path))
            return null;

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(path);
        bitmap.DecodePixelWidth = decodePixelWidth;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}

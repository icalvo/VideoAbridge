using System.Collections.Concurrent;
using System.IO;
using VideoAbridge.Core.Preview;
using VideoAbridge.FFmpeg;

namespace VideoAbridge.Services;

/// <summary>
/// Encodes short FFmpeg xfade clips for Preview Mode and stores them under LocalAppData.
/// </summary>
internal sealed class XfPreviewCache
{
    private readonly string _rootDirectory;
    private readonly VideoExporter _exporter;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);

    public XfPreviewCache(VideoExporter exporter, string? rootDirectory = null)
    {
        _exporter = exporter ?? throw new ArgumentNullException(nameof(exporter));
        _rootDirectory = rootDirectory
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VideoAbridge",
                "XfPreview");
        Directory.CreateDirectory(_rootDirectory);
    }

    public string RootDirectory => _rootDirectory;

    public string GetPath(string videoContentId, XfPreviewSegmentKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoContentId);
        var dir = Path.Combine(_rootDirectory, videoContentId);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, key.FileName);
    }

    public bool Exists(string videoContentId, XfPreviewSegmentKey key) =>
        File.Exists(GetPath(videoContentId, key));

    /// <summary>
    /// Ensures the XF clip exists, encoding with <see cref="ExportEncodeOptions.Preview"/> when missing.
    /// </summary>
    public async Task<string> EnsureAsync(
        string videoPath,
        string videoContentId,
        XfPreviewSegmentKey key,
        ExportPlan segmentPlan,
        IProgress<double>? progress = null,
        Action<string>? onLogLine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentNullException.ThrowIfNull(segmentPlan);

        var outputPath = GetPath(videoContentId, key);
        if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
            return outputPath;

        var gate = _gates.GetOrAdd(outputPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                return outputPath;

            var tempPath = outputPath + ".tmp.mp4";
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);

                await _exporter.ExportAsync(
                    videoPath,
                    tempPath,
                    segmentPlan,
                    progress,
                    ExportEncodeOptions.Preview,
                    onLogLine,
                    cancellationToken).ConfigureAwait(false);

                if (File.Exists(outputPath))
                    File.Delete(outputPath);
                File.Move(tempPath, outputPath);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // best-effort cleanup
                }
                catch (UnauthorizedAccessException)
                {
                    // best-effort cleanup
                }
            }

            return outputPath;
        }
        finally
        {
            gate.Release();
        }
    }
}

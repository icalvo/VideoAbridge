using FluentAssertions;

namespace VideoAbridge.Tests;

public class SplitPreviewArgTests
{
    [Theory]
    [InlineData(new[] { "VideoAbridge.exe", "--split-preview" }, true)]
    [InlineData(new[] { "VideoAbridge.exe", "--SPLIT-PREVIEW" }, true)]
    [InlineData(new[] { "VideoAbridge.exe", "clip.mp4", "--split-preview" }, true)]
    [InlineData(new[] { "VideoAbridge.exe" }, false)]
    [InlineData(new[] { "VideoAbridge.exe", "--split-preview-extra" }, false)]
    [InlineData(new[] { "VideoAbridge.exe", "-split-preview" }, false)]
    public void HasSplitPreviewArgDetectsExactFlag(string[] args, bool expected) =>
        MainWindow.HasSplitPreviewArg(args).Should().Be(expected);
}

using System.IO;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

public class DownloadItemTests
{
    private static DownloadItem New(string title = "Test", long total = 1024 * 1024)
        => new()
        {
            Title = title,
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345",
            VersionName = "v1",
            TotalBytes = total,
            TargetPath = Path.Combine(Path.GetTempPath(), "test.safetensors"),
            Kind = ModelKind.Checkpoint,
        };

    [Fact]
    public void ProgressPercent_PartialDownload_ReturnsCorrect()
    {
        var item = New();
        item.BytesDownloaded = 524288;
        Assert.Equal(50.0, item.ProgressPercent, 1);
    }

    [Fact]
    public void ProgressText_FormatsOneDecimal()
    {
        var item = New();
        item.BytesDownloaded = 786432;
        Assert.Equal("75.0%", item.ProgressText);
    }

    [Fact]
    public void SpeedDisplay_FormatsMBps()
    {
        var item = New();
        item.SpeedBps = 5 * 1024 * 1024;
        Assert.Equal("5.00 MB/s", item.SpeedDisplay);
    }

    [Fact]
    public void CanPause_OnlyTrueForDownloading()
    {
        var item = New();
        item.Status = DownloadStatus.Queued;
        Assert.False(item.CanPause);
        item.Status = DownloadStatus.Downloading;
        Assert.True(item.CanPause);
        item.Status = DownloadStatus.Completed;
        Assert.False(item.CanPause);
    }

    [Fact]
    public void SizeDisplay_FormatsGB()
    {
        var item = New(total: 2L * 1024 * 1024 * 1024);
        Assert.Equal("2.00 GB", item.SizeDisplay);
    }
}
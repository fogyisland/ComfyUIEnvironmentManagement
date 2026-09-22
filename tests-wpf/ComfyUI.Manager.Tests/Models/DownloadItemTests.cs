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

    // v1.0.0.x (2026-09-22) 用户原话"Lora 类型-名称-模型":DisplayTitle 拼接策略:
    //   small-model 4 kind(LORA/ControlNet/TextualInversion/Hypernetwork)→ Kind-Title-BaseModel
    //   其它 kind(Checkpoint/VAE/Upscaler/Diffusers/Other)→ Title 单显
    //   BaseModel 缺失时 small-model 用 "(?)" 占位

    [Theory]
    [InlineData(ModelKind.LORA)]
    [InlineData(ModelKind.Controlnet)]
    [InlineData(ModelKind.TextualInversion)]
    [InlineData(ModelKind.Hypernetwork)]
    public void DisplayTitle_SmallModelKindWithBaseModel_ConcatKindTitleBaseModel(ModelKind kind)
    {
        var item = NewWithBaseModel("MyLora", kind, "SDXL 1.0");
        Assert.Equal($"{kind}-MyLora-SDXL 1.0", item.DisplayTitle);
    }

    [Theory]
    [InlineData(ModelKind.LORA)]
    [InlineData(ModelKind.Controlnet)]
    [InlineData(ModelKind.TextualInversion)]
    [InlineData(ModelKind.Hypernetwork)]
    public void DisplayTitle_SmallModelKindMissingBaseModel_UsesPlaceholder(ModelKind kind)
    {
        var item = New("MyLora", kind: kind);
        Assert.Equal($"{kind}-MyLora-(?)", item.DisplayTitle);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void DisplayTitle_SmallModelBlankBaseModel_TreatedAsMissing(string? baseModel)
    {
        var item = NewWithBaseModel("MyLora", ModelKind.LORA, baseModel);
        Assert.Equal("LORA-MyLora-(?)", item.DisplayTitle);
    }

    [Theory]
    [InlineData(ModelKind.Checkpoint)]
    [InlineData(ModelKind.VAE)]
    [InlineData(ModelKind.Upscaler)]
    [InlineData(ModelKind.Diffusers)]
    [InlineData(ModelKind.Other)]
    [InlineData(ModelKind.Unknown)]
    public void DisplayTitle_NonSmallModelKind_ReturnsTitleOnly(ModelKind kind)
    {
        var item = NewWithBaseModel("BigModel", kind, "SDXL 1.0");
        Assert.Equal("BigModel", item.DisplayTitle);
    }

    [Fact]
    public void DisplayTitle_TrimsWhitespaceAroundBaseModel()
    {
        var item = NewWithBaseModel("MyLora", ModelKind.LORA, "  SDXL 1.0  ");
        Assert.Equal("LORA-MyLora-SDXL 1.0", item.DisplayTitle);
    }

    [Fact]
    public void IsSmallModel_CoversExactlyFourKinds()
    {
        Assert.True(DownloadItem.IsSmallModel(ModelKind.LORA));
        Assert.True(DownloadItem.IsSmallModel(ModelKind.Controlnet));
        Assert.True(DownloadItem.IsSmallModel(ModelKind.TextualInversion));
        Assert.True(DownloadItem.IsSmallModel(ModelKind.Hypernetwork));

        Assert.False(DownloadItem.IsSmallModel(ModelKind.Checkpoint));
        Assert.False(DownloadItem.IsSmallModel(ModelKind.VAE));
        Assert.False(DownloadItem.IsSmallModel(ModelKind.Upscaler));
        Assert.False(DownloadItem.IsSmallModel(ModelKind.Diffusers));
        Assert.False(DownloadItem.IsSmallModel(ModelKind.Other));
        Assert.False(DownloadItem.IsSmallModel(ModelKind.Unknown));
    }

    private static DownloadItem NewWithBaseModel(string title, ModelKind kind, string? baseModel) => new()
    {
        Title = title,
        Source = ModelSourceKind.CivitAi,
        SourceId = "12345",
        VersionName = "v1",
        TotalBytes = 1024 * 1024,
        TargetPath = Path.Combine(Path.GetTempPath(), "test.safetensors"),
        Kind = kind,
        BaseModel = baseModel,
    };

    private static DownloadItem New(string title, ModelKind kind) => new()
    {
        Title = title,
        Source = ModelSourceKind.CivitAi,
        SourceId = "12345",
        VersionName = "v1",
        TotalBytes = 1024 * 1024,
        TargetPath = Path.Combine(Path.GetTempPath(), "test.safetensors"),
        Kind = kind,
    };
}
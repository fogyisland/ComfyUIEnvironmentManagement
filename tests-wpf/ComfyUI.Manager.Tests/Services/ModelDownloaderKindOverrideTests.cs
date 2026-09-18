using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>v1.0.0 T51:kindOverride 参数验证 — 当用户指定非 entry.Kind 时,
/// 路径子目录走 override 值。原 version.Parent.Kind 行为向后兼容(null 时)。</summary>
public class ModelDownloaderKindOverrideTests : IDisposable
{
    private readonly string _tmpDir;

    public ModelDownloaderKindOverrideTests()
    {
        _tmpDir = Path.Combine(Path.GetTempPath(), "t51-ko-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, recursive: true); } catch { }
    }

    private static ModelVersionEntry MakeVersion(string primaryFileName = "m.safetensors")
    {
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345678",
            SourceUrl = "https://civitai.com/models/12345",
            Title = "Test Model",
            Kind = ModelKind.Checkpoint,  // 原 kind = Checkpoint → checkpoints/
        };
        return new ModelVersionEntry
        {
            SourceVersionId = "99999",
            Name = "v1",
            Parent = entry,
            PrimaryDownloadUrl = "https://example.invalid/x.safetensors",
            Files = new List<ModelFile>
            {
                new() { Name = primaryFileName, SizeBytes = 100, IsPrimary = true, DownloadUrl = "https://example.invalid/x.safetensors" },
            }.AsReadOnly(),
        };
    }

    [Fact]
    public async Task DownloadAsync_KindOverride_Null_UsesParentKind()
    {
        // 不传 kindOverride → 走 version.Parent.Kind (Checkpoint → checkpoints/)
        var version = MakeVersion();
        Assert.Equal(ModelKind.Checkpoint, version.Parent.Kind);

        // 我们只需要验证路径计算,不等真下完。用一个永远 fail 的 URL 即可。
        var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(50) };
        var dl = new ModelDownloader(http, logger: null, civitaiToken: "");

        var result = await dl.DownloadAsync(version, _tmpDir, log: null, progress: null,
            kindOverride: null, ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.NotNull(result.FailureReason);
        // 即使失败,partial 文件也会被清理 — 但子目录应该已经被创建在 checkpoints/ 下
        Assert.True(Directory.Exists(Path.Combine(_tmpDir, "checkpoints")),
            "null kindOverride → 走 Checkpoint → checkpoints/");
    }

    [Fact]
    public async Task DownloadAsync_KindOverride_LORA_RoutesToLorasFolder()
    {
        // 传 kindOverride = LORA → 即使 Parent.Kind = Checkpoint,走 loras/
        var version = MakeVersion();
        Assert.Equal(ModelKind.Checkpoint, version.Parent.Kind);

        var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(50) };
        var dl = new ModelDownloader(http, logger: null, civitaiToken: "");

        var result = await dl.DownloadAsync(version, _tmpDir, log: null, progress: null,
            kindOverride: ModelKind.LORA, ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(Directory.Exists(Path.Combine(_tmpDir, "loras")),
            "kindOverride=LORA → 即使 Parent.Kind=Checkpoint,走 loras/");
        Assert.False(Directory.Exists(Path.Combine(_tmpDir, "checkpoints")),
            "kindOverride 屏蔽了 Parent.Kind,checkpoints/ 不应创建");
    }
}
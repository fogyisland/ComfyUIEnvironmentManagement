using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Services.ModelSources;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<see cref="DownloadTools"/> 的契约测试
/// (<c>model_download</c> / <c>downloads_enqueue</c>)。
///
/// <para><b>测什么</b>(notes §5.1 + §9.3 / §9.7):
/// 成功 / 版本查不到 ⇒ <c>INVALID_ARGUMENT</c> / 参数缺失 ⇒ <c>INVALID_ARGUMENT</c> /
/// 模型目录未配置 ⇒ <c>INVALID_ARGUMENT</c> /
/// 🔴 NSFW 必须跟随 <c>Settings.EnableNsfwInMarketplace</c> /
/// 🔴 目标路径必须由 tool 内部算(AI 不能影响)。</para>
///
/// <para><b>替身策略</b>:下载与入队都走<b>窄端口</b>(Ruling 109)⇒ 手写 fake 即可,
/// 不构造真 <c>ModelDownloader</c> / <c>DownloadsQueueService</c>(后者持有后台 worker 与 CTS);
/// 市场服务用<b>子类 fake</b>覆写 <c>LoadAllAsync</c> ⇒ 不联网。</para>
/// </summary>
public sealed class DownloadToolsTests
{
    private const string VersionId = "CivitAi:123:456";

    // —— 替身 ————————————————————————————————————————————————————

    /// <summary>下载端口替身。</summary>
    private sealed class FakeModelDownloader : IModelDownloader
    {
        public ModelDownloadOutcome Outcome { get; set; } =
            new(true, null, @"C:\models\checkpoints\demo.safetensors", 1024);

        public int CallCount { get; private set; }

        public string? LastModelsDir { get; private set; }

        public ModelKind? LastKindOverride { get; private set; }

        public Task<ModelDownloadOutcome> DownloadAsync(
            ModelVersionEntry version,
            string modelsDir,
            ModelKind? kindOverride,
            CancellationToken ct)
        {
            CallCount++;
            LastModelsDir = modelsDir;
            LastKindOverride = kindOverride;
            return Task.FromResult(Outcome);
        }
    }

    /// <summary>入队端口替身 —— 记录 tool 算好的目标路径。</summary>
    private sealed class FakeDownloadsEnqueuer : IDownloadsEnqueuer
    {
        public int CallCount { get; private set; }

        public string? LastTargetPath { get; private set; }

        public ModelKind? LastKind { get; private set; }

        public DownloadsEnqueueOutcome Enqueue(
            ModelEntry model,
            ModelVersionEntry version,
            ModelKind kind,
            string targetPath)
        {
            CallCount++;
            LastTargetPath = targetPath;
            LastKind = kind;
            return new DownloadsEnqueueOutcome(
                "item-1",
                model.Title,
                model.Source.ToString(),
                model.SourceId,
                version.Name,
                kind.ToString(),
                "queued",
                targetPath,
                version.SizeBytes);
        }
    }

    /// <summary>市场服务替身 —— 覆写 7 参重载,顺带记录 <c>includeNsfw</c> 是否被传对。</summary>
    private sealed class FakeMarketplace : ModelMarketplaceService
    {
        public FakeMarketplace(IReadOnlyList<ModelEntry> entries)
            : base(Array.Empty<IModelSource>())
        {
            Entries = entries;
        }

        public IReadOnlyList<ModelEntry> Entries { get; }

        public bool? LastIncludeNsfw { get; private set; }

        public int? LastMaxResults { get; private set; }

        public override Task<IReadOnlyList<ModelEntry>> LoadAllAsync(
            string query,
            int maxResultsPerSource,
            ModelSourceKind? sourceFilter,
            IProgress<string>? progress,
            bool includeNsfw,
            string? baseModel,
            CancellationToken ct = default)
        {
            LastIncludeNsfw = includeNsfw;
            LastMaxResults = maxResultsPerSource;
            return Task.FromResult(Entries);
        }
    }

    // —— 测试脚手架 ————————————————————————————————————————————

    private static ModelEntry NewEntry(string title = "Demo Model")
        => new()
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "123",
            Title = title,
            Kind = ModelKind.Checkpoint,
            Versions = new[]
            {
                new ModelVersionEntry
                {
                    Id = VersionId,
                    SourceVersionId = "456",
                    Name = "v1.0 fp16",
                    SizeBytes = 2048,
                    PrimaryDownloadUrl = "https://example.invalid/demo.safetensors",
                },
            },
        };

    private static Settings NewSettings(string modelsDir, bool nsfw = false)
        => new()
        {
            DefaultModelsDirectory = modelsDir,
            EnableNsfwInMarketplace = nsfw,
        };

    private static DownloadTools NewTool(
        FakeModelDownloader downloader,
        FakeDownloadsEnqueuer enqueuer,
        FakeMarketplace marketplace,
        Settings settings)
        => new(downloader, enqueuer, marketplace, settings);

    // —— model_download ————————————————————————————————————————

    [Fact]
    public async Task ModelDownload_Success_ReturnsFilePathAndSize()
    {
        var downloader = new FakeModelDownloader();
        var tool = NewTool(downloader, new FakeDownloadsEnqueuer(), new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.ModelDownloadAsync("demo", VersionId, "checkpoint");

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.Equal("Demo Model", Req(doc.RootElement, "model_title", json).GetString());
        Assert.Equal(VersionId, Req(doc.RootElement, "version_id", json).GetString());
        Assert.Equal("v1.0 fp16", Req(doc.RootElement, "version_name", json).GetString());
        Assert.Equal("Checkpoint", Req(doc.RootElement, "kind", json).GetString());
        Assert.Equal(@"C:\models\checkpoints\demo.safetensors", Req(doc.RootElement, "file_path", json).GetString());
        Assert.Equal(1024, Req(doc.RootElement, "size_bytes", json).GetInt64());
        Assert.Equal(1, downloader.CallCount);
        Assert.Equal(@"C:\models", downloader.LastModelsDir);
    }

    [Fact]
    public async Task ModelDownload_VersionNotFound_ReturnsInvalidArgument()
    {
        var downloader = new FakeModelDownloader();
        var tool = NewTool(downloader, new FakeDownloadsEnqueuer(), new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.ModelDownloadAsync("demo", "no-such-version", "checkpoint");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, downloader.CallCount);
    }

    [Fact]
    public async Task ModelDownload_EmptyQuery_ReturnsInvalidArgument()
    {
        var downloader = new FakeModelDownloader();
        var tool = NewTool(downloader, new FakeDownloadsEnqueuer(), new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.ModelDownloadAsync("  ", VersionId, "checkpoint");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, downloader.CallCount);
    }

    [Fact]
    public async Task ModelDownload_EmptyVersionId_ReturnsInvalidArgument()
    {
        var downloader = new FakeModelDownloader();
        var tool = NewTool(downloader, new FakeDownloadsEnqueuer(), new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.ModelDownloadAsync("demo", string.Empty, "checkpoint");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, downloader.CallCount);
    }

    [Fact]
    public async Task ModelDownload_UnknownKind_ReturnsInvalidArgument()
    {
        var downloader = new FakeModelDownloader();
        var tool = NewTool(downloader, new FakeDownloadsEnqueuer(), new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.ModelDownloadAsync("demo", VersionId, "not-a-kind");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, downloader.CallCount);
    }

    [Fact]
    public async Task ModelDownload_ModelsDirectoryNotConfigured_ReturnsInvalidArgument()
    {
        var downloader = new FakeModelDownloader();
        var tool = NewTool(downloader, new FakeDownloadsEnqueuer(), new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(string.Empty));

        var json = await tool.ModelDownloadAsync("demo", VersionId, "checkpoint");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, downloader.CallCount);
    }

    [Fact]
    public async Task ModelDownload_NsfwFlag_FollowsUserSetting_NotServiceDefault()
    {
        // 🔴 Ruling 104:服务层的 LoadAllAsync 默认 includeNsfw=true
        // ⇒ 不显式传就等于绕过用户在 UI 里关掉的 NSFW 开关。
        var marketplace = new FakeMarketplace(new[] { NewEntry() });
        var tool = NewTool(new FakeModelDownloader(), new FakeDownloadsEnqueuer(), marketplace,
            NewSettings(@"C:\models", nsfw: false));

        await tool.ModelDownloadAsync("demo", VersionId, "checkpoint");

        Assert.False(marketplace.LastIncludeNsfw);
    }

    [Fact]
    public async Task ModelDownload_NsfwEnabledByUser_IsPassedThrough()
    {
        var marketplace = new FakeMarketplace(new[] { NewEntry() });
        var tool = NewTool(new FakeModelDownloader(), new FakeDownloadsEnqueuer(), marketplace,
            NewSettings(@"C:\models", nsfw: true));

        await tool.ModelDownloadAsync("demo", VersionId, "checkpoint");

        Assert.True(marketplace.LastIncludeNsfw);
    }

    [Fact]
    public async Task ModelDownload_DownloadFailure_IsReportedInBody_NotAsErrorCode()
    {
        var downloader = new FakeModelDownloader
        {
            Outcome = new ModelDownloadOutcome(false, "HTTP 503", null, 0),
        };
        var tool = NewTool(downloader, new FakeDownloadsEnqueuer(), new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.ModelDownloadAsync("demo", VersionId, "checkpoint");

        using var doc = JsonDocument.Parse(json);
        Assert.False(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.Equal("HTTP 503", Req(doc.RootElement, "failure_reason", json).GetString());
        Assert.Equal(JsonValueKind.Null, Req(doc.RootElement, "file_path", json).ValueKind);
    }

    // —— downloads_enqueue ————————————————————————————————————————

    [Fact]
    public async Task DownloadsEnqueue_Success_TargetPathIsComputedInternally()
    {
        var enqueuer = new FakeDownloadsEnqueuer();
        var tool = NewTool(new FakeModelDownloader(), enqueuer, new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.DownloadsEnqueueAsync("demo", VersionId, "lora");

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.Equal("item-1", Req(doc.RootElement, "item_id", json).GetString());
        Assert.Equal("Demo Model", Req(doc.RootElement, "title", json).GetString());
        Assert.Equal("CivitAi", Req(doc.RootElement, "source", json).GetString());
        Assert.Equal("123", Req(doc.RootElement, "source_id", json).GetString());
        Assert.Equal("v1.0 fp16", Req(doc.RootElement, "version_name", json).GetString());
        Assert.Equal("LORA", Req(doc.RootElement, "kind", json).GetString());
        Assert.Equal("queued", Req(doc.RootElement, "status", json).GetString());
        Assert.Equal(2048, Req(doc.RootElement, "total_bytes", json).GetInt64());

        // 🔴 红线 3:目标路径由 tool 内部算(UI 同款算法)—— AI 无从插手。
        Assert.Equal(ModelKind.LORA, enqueuer.LastKind);
        Assert.Equal(
            Path.Combine(@"C:\models", "loras", "Demo_Model-v1.0_fp16.safetensors"),
            enqueuer.LastTargetPath);
        Assert.Equal(enqueuer.LastTargetPath, Req(doc.RootElement, "target_path", json).GetString());
    }

    [Fact]
    public async Task DownloadsEnqueue_VersionNotFound_ReturnsInvalidArgument()
    {
        var enqueuer = new FakeDownloadsEnqueuer();
        var tool = NewTool(new FakeModelDownloader(), enqueuer, new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.DownloadsEnqueueAsync("demo", "no-such-version", "lora");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, enqueuer.CallCount);
    }

    [Fact]
    public async Task DownloadsEnqueue_ModelsDirectoryNotConfigured_ReturnsInvalidArgument()
    {
        var enqueuer = new FakeDownloadsEnqueuer();
        var tool = NewTool(new FakeModelDownloader(), enqueuer, new FakeMarketplace(new[] { NewEntry() }),
            NewSettings("   "));

        var json = await tool.DownloadsEnqueueAsync("demo", VersionId, "lora");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, enqueuer.CallCount);
    }

    [Fact]
    public async Task DownloadsEnqueue_UnknownKind_ReturnsInvalidArgument()
    {
        var enqueuer = new FakeDownloadsEnqueuer();
        var tool = NewTool(new FakeModelDownloader(), enqueuer, new FakeMarketplace(new[] { NewEntry() }),
            NewSettings(@"C:\models"));

        var json = await tool.DownloadsEnqueueAsync("demo", VersionId, "not-a-kind");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, enqueuer.CallCount);
    }

    /// <summary>
    /// 🔴 描述里承诺的合法 <c>kind</c> 清单必须与代码里的清单<b>一致</b> ——
    /// 不一致时 AI 会照 description 填一个代码不认的值,然后拿到 INVALID_ARGUMENT 却不知道为什么。
    /// </summary>
    [Fact]
    public void SupportedKindNames_AppearInToolDescriptions()
    {
        var descriptions = new[]
        {
            DownloadTools.ModelDownloadToolDescription,
            DownloadTools.DownloadsEnqueueToolDescription,
        };

        foreach (var kind in DownloadTools.SupportedKindNames)
        {
            foreach (var description in descriptions)
            {
                Assert.Contains(kind, description, StringComparison.Ordinal);
            }
        }
    }

    // —— 断言辅助 ——————————————————————————————————————————————————

    /// <summary>
    /// 取 JSON 里的一个属性 —— 缺键时把<b>整段 JSON</b> 拼进失败消息。
    ///
    /// <para>为什么不用 <c>GetProperty</c>:<c>GetProperty</c> 缺键抛
    /// <c>KeyNotFoundException</c>,<b>看不到实际返回了什么</b> ⇒ 断言失败时无法定位
    /// (本项目吃过的亏)。</para>
    /// </summary>
    private static JsonElement Req(JsonElement root, string name, string json)
    {
        Assert.True(
            root.TryGetProperty(name, out var value),
            $"返回体里没有 '{name}' 字段 —— 实际 JSON:{json}");
        return value;
    }

    /// <summary>读错误 envelope 的 code(缺键 ⇒ 失败并打印整段 JSON)。</summary>
    private static string ReadErrorCode(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(
            doc.RootElement.TryGetProperty("error", out var error),
            $"期望结构化错误 envelope,实际: {json}");
        Assert.True(
            error.TryGetProperty("code", out var code),
            $"错误 envelope 里没有 code 字段: {json}");
        return code.GetString() ?? string.Empty;
    }
}

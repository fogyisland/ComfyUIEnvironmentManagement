using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Services.ModelSources;
using ComfyUI.Manager.Tests.Fakes;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<see cref="MarketTools"/> 的单元测试(L1 只读 —— 市场搜索类)。
///
/// <para><b>网络边界</b>(research §5):<c>model_search</c> / <c>workflow_search</c> 会真的发 HTTP 到
/// CivitAI / HuggingFace / ModelScope / 各工作流源。本文件用<b>手写 fake 替身</b>
/// (<see cref="FakeModelSource"/> / <see cref="FakeWorkflowSource"/>)替换 source 集合,
/// 返回固定假数据 ⇒ <b>测试不碰网络、结果确定</b>。</para>
///
/// <para><b>ctor 依赖的 DI 解析</b>由 <see cref="McpToolCtorInjectionTests"/> 那条 host 级测试覆盖
/// (真实 Kestrel + 真实 DI 容器 + 真实 tool 调用);本文件负责 tool 逻辑本身。</para>
///
/// <para><b>NSFW(Ruling 13)</b>:本文件重点验证 <c>includeNsfw</c> 为 null 时跟随
/// <see cref="Settings.EnableNsfwInMarketplace"/>,显式传值时覆盖。</para>
/// </summary>
public sealed class MarketToolsTests : IDisposable
{
    // —— fake 替身 ————————————————————————————————————————————————

    /// <summary>
    /// 假模型来源 —— 返回固定条目,并把收到的 <c>includeNsfw</c> 记录下来供断言。
    /// </summary>
    private sealed class FakeModelSource : IModelSource
    {
        public ModelSourceKind SourceKind => ModelSourceKind.CivitAi;

        public string DisplayName => "FakeCivitAI";

        public bool IsEnabled { get; set; } = true;

        /// <summary>置 true ⇒ 搜索命中为空(「搜不到」是合法状态,不是错误)。</summary>
        public bool ReturnEmpty { get; set; }

        /// <summary>最近一次 SearchAsync 收到的 includeNsfw(用来验证 Ruling 13)。</summary>
        public bool? LastIncludeNsfw { get; private set; }

        /// <summary>最近一次 SearchAsync 收到的 baseModel。</summary>
        public string? LastBaseModel { get; private set; }

        public Task<(IReadOnlyList<ModelEntry> entries, string? nextCursor)> SearchPageAsync(
            string query, string? cursor, int pageSize,
            CivitAiSort sort, CivitAiPeriod period, CancellationToken ct,
            bool includeNsfw = true, string? baseModel = null, IProgress<string>? progress = null)
        {
            LastIncludeNsfw = includeNsfw;
            LastBaseModel = baseModel;
            IReadOnlyList<ModelEntry> entries = Array.Empty<ModelEntry>();
            return Task.FromResult((entries, (string?)null));
        }

        public Task<IReadOnlyList<ModelEntry>> SearchAsync(
            string query, int maxResults, CancellationToken ct,
            bool includeNsfw = true, string? baseModel = null, IProgress<string>? progress = null)
        {
            LastIncludeNsfw = includeNsfw;
            LastBaseModel = baseModel;

            if (ReturnEmpty)
            {
                // 「搜不到」是合法状态 —— 不能当成错误抛,也不能返回错误 envelope。
                IReadOnlyList<ModelEntry> noHits = Array.Empty<ModelEntry>();
                return Task.FromResult(noHits);
            }

            var entry = new ModelEntry
            {
                Source = ModelSourceKind.CivitAi,
                SourceId = "12345",
                SourceUrl = "https://civitai.com/models/12345",
                Title = "Fake Checkpoint",
                Description = "假模型描述",
                Author = "fake-author",
                Kind = ModelKind.Checkpoint,
                BaseModel = "SDXL",
                NsfwKind = ModelNsfwKind.SFW,
                DownloadCount = 42,
                RatingStars = 4.5,
                Tags = new[] { "checkpoint", "sdxl" },
                PreviewImageUrl = "https://example.invalid/preview.png",
                Versions = Array.Empty<ModelVersionEntry>(),
            };

            IReadOnlyList<ModelEntry> entries = new[] { entry };
            return Task.FromResult(entries);
        }

        public Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct)
            => Task.FromResult<ModelEntry?>(null);
    }

    /// <summary>假工作流来源 —— 返回固定条目。</summary>
    private sealed class FakeWorkflowSource : IWorkflowSource
    {
        public WorkflowSourceKind SourceKind => WorkflowSourceKind.CivitAi;

        public string DisplayName => "FakeWorkflowSource";

        public bool IsEnabled { get; set; } = true;

        /// <summary>置 true ⇒ 搜索命中为空(「搜不到」是合法状态,不是错误)。</summary>
        public bool ReturnEmpty { get; set; }

        public Task<IReadOnlyList<WorkflowEntry>> SearchAsync(
            string query, int maxResults, CancellationToken ct = default)
        {
            if (ReturnEmpty)
            {
                // 「搜不到」是合法状态 —— 不能当成错误抛,也不能返回错误 envelope。
                IReadOnlyList<WorkflowEntry> noHits = Array.Empty<WorkflowEntry>();
                return Task.FromResult(noHits);
            }

            var entry = new WorkflowEntry
            {
                Source = WorkflowSourceKind.CivitAi,
                SourceId = "wf-1",
                SourceUrl = "https://example.invalid/workflows/wf-1",
                WorkflowJsonUrl = "https://example.invalid/workflows/wf-1.json",
                PreviewImageUrl = "https://example.invalid/wf-1.png",
                Title = "Fake Workflow",
                Description = "假工作流描述",
                Author = "fake-author",
                DownloadCount = 7,
                Tags = new[] { "tag-a" },
                RequiredNodes = new[] { "ComfyUI-Impact-Pack" },
            };

            IReadOnlyList<WorkflowEntry> entries = new[] { entry };
            return Task.FromResult(entries);
        }
    }

    // —— 被测对象构造 ————————————————————————————————————————————————

    /// <summary>
    /// 建一个独立的临时 SQLite 文件当 catalog 缓存库。
    /// <para><b>不能用 <c>:memory:</c></b> —— <c>CatalogCacheStore.Open()</c> 每次调用都
    /// <c>new SqliteConnection(...)</c>,内存库在**每条连接**都是独立数据库,
    /// 写入的数据下一次连接就读不到。测试必须用真文件。</para>
    /// <para>文件路径登记到 <see cref="_tempDbFiles"/> —— 用例结束后由 <see cref="Dispose"/> 删掉
    /// (fix round 1 / #5:测试不许在 %TEMP% 里留垃圾)。</para>
    /// </summary>
    private string NewCatalogDbPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"t4-catalog-{Guid.NewGuid():N}.db");
        _tempDbFiles.Add(path);
        return path;
    }

    private (MarketTools Tool, FakeModelSource Model, FakeWorkflowSource Workflow)
        CreateTool(Settings settings, bool nsfwEnabled = false)
    {
        var modelSource = new FakeModelSource { IsEnabled = true };
        var workflowSource = new FakeWorkflowSource { IsEnabled = true };

        var modelService = new ModelMarketplaceService(new[] { modelSource });
        var workflowService = new WorkflowMarketplaceService(new[] { workflowSource });
        var catalog = new CatalogRepository(new CatalogCacheStore(NewCatalogDbPath()));

        return (new MarketTools(modelService, workflowService, catalog, settings), modelSource, workflowSource);
    }

    private static Settings MakeSettings(bool enableNsfw)
        => new Settings { EnableNsfwInMarketplace = enableNsfw };

    // —— model_search ————————————————————————————————————————————————

    [Fact]
    public async Task ModelSearchAsync_ReturnsProjectsEntriesWithDownloadInfo()
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.ModelSearchAsync("checkpoint");

        using var doc = JsonDocument.Parse(json);
        var item = Assert.Single(doc.RootElement.EnumerateArray().ToList());
        Assert.Equal("CivitAi", item.GetProperty("source").GetString());
        Assert.Equal("12345", item.GetProperty("source_id").GetString());
        Assert.Equal("Fake Checkpoint", item.GetProperty("title").GetString());
        Assert.Equal("Checkpoint", item.GetProperty("kind").GetString());
        Assert.Equal("fake-author", item.GetProperty("author").GetString());
        Assert.Equal(42, item.GetProperty("download_count").GetInt32());
        Assert.Equal("SFW", item.GetProperty("nsfw_kind").GetString());
    }

    /// <summary>
    /// Ruling 13 的核心:不传 includeNsfw 时,<b>必须</b>跟随用户的
    /// <c>Settings.EnableNsfwInMarketplace</c>(默认 false)——
    /// 绝不能因为服务层默认是 true 就把 NSFW 结果推给 AI。
    /// </summary>
    [Fact]
    public async Task ModelSearchAsync_IncludeNsfwNull_FollowsUserSetting_Disabled()
    {
        var (tool, model, _) = CreateTool(MakeSettings(enableNsfw: false));

        await tool.ModelSearchAsync("checkpoint");

        Assert.False(model.LastIncludeNsfw);
    }

    [Fact]
    public async Task ModelSearchAsync_IncludeNsfwNull_FollowsUserSetting_Enabled()
    {
        var (tool, model, _) = CreateTool(MakeSettings(enableNsfw: true));

        await tool.ModelSearchAsync("checkpoint");

        Assert.True(model.LastIncludeNsfw);
    }

    [Fact]
    public async Task ModelSearchAsync_ExplicitIncludeNsfw_OverridesUserSetting()
    {
        // 用户设置是「关」,但 AI 显式传 true ⇒ 覆盖为 true。
        var (tool, model, _) = CreateTool(MakeSettings(enableNsfw: false));

        await tool.ModelSearchAsync("checkpoint", includeNsfw: true);

        Assert.True(model.LastIncludeNsfw);
    }

    [Fact]
    public async Task ModelSearchAsync_ExplicitIncludeNsfwFalse_OverridesUserSettingEnabled()
    {
        // 用户设置是「开」,但 AI 显式传 false ⇒ 覆盖为 false。
        var (tool, model, _) = CreateTool(MakeSettings(enableNsfw: true));

        await tool.ModelSearchAsync("checkpoint", includeNsfw: false);

        Assert.False(model.LastIncludeNsfw);
    }

    [Fact]
    public async Task ModelSearchAsync_PassesBaseModelThrough()
    {
        var (tool, model, _) = CreateTool(MakeSettings(enableNsfw: false));

        await tool.ModelSearchAsync("checkpoint", baseModel: "SDXL");

        Assert.Equal("SDXL", model.LastBaseModel);
    }

    [Fact]
    public async Task ModelSearchAsync_EmptyQuery_ReturnsErrorEnvelope()
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.ModelSearchAsync("  ");

        var error = AssertErrorEnvelope(json);
        Assert.Contains("query", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(101)]
    public async Task ModelSearchAsync_OutOfRangeMaxResults_ReturnsErrorEnvelope(int maxResults)
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.ModelSearchAsync("checkpoint", maxResults);

        var error = AssertErrorEnvelope(json);
        Assert.Contains("maxResultsPerSource", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    /// <summary>命中为空 ⇒ 返回空数组,<b>不是</b>错误 envelope。</summary>
    [Fact]
    public async Task ModelSearchAsync_EmptyResult_ReturnsEmptyArray()
    {
        var (tool, model, _) = CreateTool(MakeSettings(enableNsfw: false));
        model.ReturnEmpty = true;

        var json = await tool.ModelSearchAsync("checkpoint");

        using var doc = JsonDocument.Parse(json);
        Assert.Empty(doc.RootElement.EnumerateArray().ToList());
    }

    // —— workflow_search ————————————————————————————————————————————

    [Fact]
    public async Task WorkflowSearchAsync_ReturnsEntriesWithRequiredNodes()
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.WorkflowSearchAsync("workflow");

        using var doc = JsonDocument.Parse(json);
        var item = Assert.Single(doc.RootElement.EnumerateArray().ToList());
        Assert.Equal("Fake Workflow", item.GetProperty("title").GetString());
        Assert.Equal("CivitAi", item.GetProperty("source").GetString());
        Assert.Equal(
            "ComfyUI-Impact-Pack",
            Assert.Single(item.GetProperty("required_nodes").EnumerateArray().ToList()).GetString());
    }

    [Fact]
    public async Task WorkflowSearchAsync_EmptyQuery_ReturnsErrorEnvelope()
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.WorkflowSearchAsync("   ");

        var error = AssertErrorEnvelope(json);
        Assert.Contains("query", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task WorkflowSearchAsync_OutOfRangeMaxResults_ReturnsErrorEnvelope(int maxResults)
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.WorkflowSearchAsync("workflow", maxResults);

        var error = AssertErrorEnvelope(json);
        Assert.Contains("maxResultsPerSource", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    /// <summary>命中为空 ⇒ 返回空数组,<b>不是</b>错误 envelope。</summary>
    [Fact]
    public async Task WorkflowSearchAsync_EmptyResult_ReturnsEmptyArray()
    {
        var (tool, _, workflow) = CreateTool(MakeSettings(enableNsfw: false));
        workflow.ReturnEmpty = true;

        var json = await tool.WorkflowSearchAsync("workflow");

        using var doc = JsonDocument.Parse(json);
        Assert.Empty(doc.RootElement.EnumerateArray().ToList());
    }

    // —— catalog_search ————————————————————————————————————————————

    [Fact]
    public async Task CatalogSearchAsync_ReturnsMatches()
    {
        var catalog = new CatalogRepository(new CatalogCacheStore(NewCatalogDbPath()));
        const string sourceUrl = "https://example.invalid/list.json";
        catalog.Upsert(new CatalogEntry
        {
            Id = "c1",
            SourceUrl = sourceUrl,
            Package = "ComfyUI-Impact-Pack",
            RawMetadata = new Dictionary<string, object?>
            {
                ["author"] = "some-author",
                ["description"] = "impact pack 描述",
            },
            CachedAt = "2026-01-01T00:00:00",
            ExpiresAt = "2099-01-01T00:00:00",
        });

        // latest_version 不由 Upsert 写(生产里 Upsert 的 INSERT 列表里就没有这一列),
        // 而是由 refresh 链路的 UpdateLatestVersions 按 (source_url, package) 定位后写入。
        // 这里照抄真实生产路径,免得测试断言了一个生产上永远不会出现的状态。
        catalog.UpdateLatestVersions(new[] { (sourceUrl, "ComfyUI-Impact-Pack", "8.7.1") });

        var toolWithCatalog = new MarketTools(
            new ModelMarketplaceService(Array.Empty<IModelSource>()),
            new WorkflowMarketplaceService(Array.Empty<IWorkflowSource>()),
            catalog,
            MakeSettings(enableNsfw: false));

        var json = await toolWithCatalog.CatalogSearchAsync("Impact");

        using var doc = JsonDocument.Parse(json);
        var item = Assert.Single(doc.RootElement.EnumerateArray().ToList());
        Assert.Equal("ComfyUI-Impact-Pack", item.GetProperty("package").GetString());
        Assert.Equal("8.7.1", item.GetProperty("latest_version").GetString());
        // Domain 模型的 Author/Description 带 [JsonIgnore](给 XAML 用)⇒ 必须由 DTO 显式投影出来。
        Assert.Equal("some-author", item.GetProperty("author").GetString());
        Assert.Equal("impact pack 描述", item.GetProperty("description").GetString());
    }

    [Fact]
    public async Task CatalogSearchAsync_NoMatch_ReturnsEmptyArray()
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.CatalogSearchAsync("完全不存在的包名xyz");

        using var doc = JsonDocument.Parse(json);
        Assert.Empty(doc.RootElement.EnumerateArray().ToList());
    }

    [Fact]
    public async Task CatalogSearchAsync_EmptyQuery_ReturnsErrorEnvelope()
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.CatalogSearchAsync("  ");

        var error = AssertErrorEnvelope(json);
        Assert.Contains("query", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task CatalogSearchAsync_OutOfRangeLimit_ReturnsErrorEnvelope(int limit)
    {
        var (tool, _, _) = CreateTool(MakeSettings(enableNsfw: false));

        var json = await tool.CatalogSearchAsync("pkg", limit);

        var error = AssertErrorEnvelope(json);
        Assert.Contains("limit", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    // —— 工具 ————————————————————————————————————————————————

    /// <summary>登记的临时 catalog 库文件路径 —— 用例结束后统一删除。</summary>
    private readonly List<string> _tempDbFiles = new();

    /// <summary>清理所有临时 SQLite 文件 —— 避免测试在 %TEMP% 里留垃圾(fix round 1 / #5)。</summary>
    public void Dispose()
    {
        foreach (var path in _tempDbFiles)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
                // 清理失败不应让测试失败 —— 但也不能静默吞掉,写一行到控制台便于排查。
                Console.WriteLine($"[MarketToolsTests] 临时库文件清理失败: {path}");
            }
            catch (UnauthorizedAccessException)
            {
                Console.WriteLine($"[MarketToolsTests] 临时库文件无权限清理: {path}");
            }
        }

        _tempDbFiles.Clear();
    }

    /// <summary>断言返回值是结构化错误 envelope,并返回其中的 <c>error</c> 节点。</summary>
    private static JsonElement AssertErrorEnvelope(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("error", out var error),
            $"期望结构化错误 envelope,实际: {json}");
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("code").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        return error.Clone();
    }
}

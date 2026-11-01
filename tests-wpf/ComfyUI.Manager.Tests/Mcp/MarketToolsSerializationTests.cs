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
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<see cref="MarketTools"/> 的<b>序列化契约</b>测试(循环引用自检)。
///
/// <para><b>要钉死的问题</b>(research §6「循环引用自检」):
/// <c>ModelVersionEntry.Parent</c> 指回 <c>ModelEntry</c>,而 <c>ModelEntry.Versions</c>
/// 又持有该 version —— <b>直接序列化 <c>ModelEntry</c> 必然抛
/// <c>JsonException: A possible object cycle was detected</c></b>。
/// 这不是假想:<c>CivitAiModelSource.MapItemToEntry</c> 的 backfill 就是这么造数据的,
/// 生产数据真的带这个回指。</para>
///
/// <para><b>解法</b>:<see cref="MarketTools"/> 不直接序列化领域模型,而是投影成
/// <b>AI 面向的扁平 DTO</b>(丢掉 <c>Parent</c> 回指)。本测试用<b>真实回指数据</b>
/// 端到端验证:领域模型直接序列化会炸,而 tool 走 DTO 投影安然无恙。</para>
/// </summary>
public sealed class MarketToolsSerializationTests
{
    /// <summary>
    /// 造一条带<b>真实回指</b>的 <c>ModelEntry</c> ——
    /// 用生产代码(<c>CivitAiModelSource.MapItemToEntry</c>)同样的手法:
    /// 先造好 List 赋给 entry,再把 list 里的元素换成带 <c>Parent</c> 回指的副本。
    /// </summary>
    private static ModelEntry BuildEntryWithParentBackRef()
    {
        var versions = new List<ModelVersionEntry>
        {
            new()
            {
                Id = "CivitAi:cycle-1:9",
                Parent = null!,   // set below
                SourceVersionId = "9",
                Name = "v1",
                SizeBytes = 1024,
                PrimaryDownloadUrl = "https://example.invalid/model.safetensors",
                Files = new[]
                {
                    new ModelFile
                    {
                        Name = "model.safetensors",
                        Format = "Safe Tensor",
                        SizeBytes = 1024,
                        DownloadUrl = "https://example.invalid/model.safetensors",
                        IsPrimary = true,
                    },
                },
            },
        };

        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "cycle-1",
            SourceUrl = "https://civitai.com/models/cycle-1",
            Title = "带回指的模型",
            Kind = ModelKind.LORA,
            Versions = versions,
        };

        versions[0] = new ModelVersionEntry
        {
            Id = versions[0].Id,
            Parent = entry,       // ← 回指:entry.Versions[0].Parent == entry
            SourceVersionId = versions[0].SourceVersionId,
            Name = versions[0].Name,
            SizeBytes = versions[0].SizeBytes,
            PrimaryDownloadUrl = versions[0].PrimaryDownloadUrl,
            Files = versions[0].Files,
        };

        return entry;
    }

    /// <summary>只吐出一条固定条目(带回指)的模型源。</summary>
    private sealed class CycleModelSource : IModelSource
    {
        private readonly ModelEntry _entry;

        public CycleModelSource(ModelEntry entry) => _entry = entry;

        public ModelSourceKind SourceKind => ModelSourceKind.CivitAi;

        public string DisplayName => "CycleSource";

        public bool IsEnabled { get; set; } = true;

        public Task<(IReadOnlyList<ModelEntry> entries, string? nextCursor)> SearchPageAsync(
            string query, string? cursor, int pageSize,
            CivitAiSort sort, CivitAiPeriod period, CancellationToken ct,
            bool includeNsfw = true, string? baseModel = null, IProgress<string>? progress = null)
            => Task.FromResult<(IReadOnlyList<ModelEntry>, string?)>((new[] { _entry }, null));

        public Task<IReadOnlyList<ModelEntry>> SearchAsync(
            string query, int maxResults, CancellationToken ct,
            bool includeNsfw = true, string? baseModel = null, IProgress<string>? progress = null)
            => Task.FromResult<IReadOnlyList<ModelEntry>>(new[] { _entry });

        public Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct)
            => Task.FromResult<ModelEntry?>(null);
    }

    [Fact]
    public async Task ModelSearchAsync_EntryWithParentBackRef_DoesNotThrowCycleError()
    {
        var cyclicEntry = BuildEntryWithParentBackRef();

        // 前置:直接序列化领域模型 —— 应当抛循环引用异常(证明这个风险是真的,不是假想)。
        Assert.ThrowsAny<JsonException>(() =>
            JsonSerializer.Serialize(cyclicEntry, McpToolRunner.JsonOpts));

        // 但 tool 走 DTO 投影 ⇒ 不受影响。
        var tool = new MarketTools(
            new ModelMarketplaceService(new IModelSource[] { new CycleModelSource(cyclicEntry) }),
            new WorkflowMarketplaceService(Array.Empty<IWorkflowSource>()),
            new CatalogRepository(new CatalogCacheStore(
                Path.Combine(Path.GetTempPath(), $"t4-cycle-{Guid.NewGuid():N}.db"))),
            new Settings { EnableNsfwInMarketplace = false });

        var json = await tool.ModelSearchAsync("cycle");

        using var doc = JsonDocument.Parse(json);
        var item = Assert.Single(doc.RootElement.EnumerateArray().ToList());
        Assert.Equal("带回指的模型", item.GetProperty("title").GetString());

        // 版本信息在,但 Parent 回指没被序列化出来(也不该出现)。
        var version = Assert.Single(item.GetProperty("versions").EnumerateArray().ToList());
        Assert.Equal(
            "https://example.invalid/model.safetensors",
            version.GetProperty("primary_download_url").GetString());
        Assert.False(version.TryGetProperty("Parent", out _));
    }
}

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
using ComfyUI.Manager.Search;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<see cref="SystemTools"/> 的单元测试(L1 只读 —— 系统状态类)。
///
/// <para><b>两条通道的分工</b>(见 <see cref="McpToolCtorInjectionTests"/>):
/// <list type="bullet">
/// <item><description>本文件 = <b>tool 逻辑</b>的单元测试,直接 <c>new SystemTools(fake, ...)</c> —— 可测性最好,
/// 不搭 DI 容器。</description></item>
/// <item><description><b>构造函数依赖的 DI 解析</b>由 <see cref="McpToolCtorInjectionTests"/>
/// 那条 host 级测试覆盖(真实 Kestrel + 真实 DI 容器 + 真实 tool 调用)。</description></item>
/// </list>
/// </para>
///
/// <para><b>网络边界</b>:本文件里没有任何一个 tool 会真的发 HTTP ——
/// <c>IDashboardService</c> / <c>IGlobalSearchService</c> 用 fake 替身,
/// <c>SystemInfoCollector</c> 的进程调用被 override 掉,
/// <c>BaseEnvProfileLoader</c> 指向临时目录且不带 HttpClient(走硬编码默认值,不联网)。</para>
/// </summary>
public sealed class SystemToolsTests
{
    // —— fake 替身 ————————————————————————————————————————————————

    /// <summary>假仪表盘服务 —— 返回固定快照,并记录调用次数。</summary>
    private sealed class FakeDashboardService : IDashboardService
    {
        public DashboardSnapshot Snapshot { get; set; } = new(
            new EnvironmentCounts(1, 2, 3),
            42L,
            Array.Empty<RecentOperation>(),
            "v1.0.0",
            false,
            new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));

        public int CallCount { get; private set; }

        public Task<DashboardSnapshot> GetSnapshotAsync(CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(Snapshot);
        }
    }

    /// <summary>假全局搜索服务 —— 返回一个含单条 entry 的固定索引。</summary>
    private sealed class FakeGlobalSearchService : IGlobalSearchService
    {
        public Task<SearchIndex> BuildAsync(CancellationToken ct = default)
        {
            var index = new SearchIndex();
            index.Add(new SearchEntry
            {
                Id = "env-fake-1",
                Kind = TargetKind.Environment,
                DisplayName = "FakeEnv",
                Subtitle = new[] { "stopped" },
                NormalizedTokens = SearchIndex.TokenizeRaw("FakeEnv"),
                Target = SearchTarget.ForEnvironment("fake-1", "FakeEnv"),
            });
            return Task.FromResult(index);
        }
    }

    /// <summary>
    /// 假系统信息收集器 —— override 掉唯一的外部进程调用点
    /// (<c>RunProcessAsync</c> 跑 nvidia-smi / nvcc),保证测试不 spawn 任何进程。
    /// </summary>
    private sealed class FakeSystemInfoCollector : SystemInfoCollector
    {
        public FakeSystemInfoCollector() : base(logger: null)
        {
        }

        protected override Task<(bool Ok, string Stdout, string Stderr)> RunProcessAsync(
            string exe, string args, TimeSpan timeout, CancellationToken ct)
        {
            // 假装命令不存在 —— 与生产代码「找不到就返回空」的行为一致。
            return Task.FromResult((false, string.Empty, "not found"));
        }
    }

    /// <summary>构造被测对象 —— 依赖全是 fake,不需要 DI 容器。</summary>
    private static SystemTools CreateTool(
        FakeDashboardService dashboard,
        FakeGlobalSearchService globalSearch,
        string tempLocalDataDir)
    {
        var loader = new BaseEnvProfileLoader(tempLocalDataDir);
        return new SystemTools(
            dashboard,
            globalSearch,
            new FakeSystemInfoCollector(),
            loader);
    }

    // —— dashboard_snapshot ——————————————————————————————————————————

    [Fact]
    public async Task DashboardSnapshotAsync_ReturnsSnapshotJson()
    {
        var dashboard = new FakeDashboardService();
        var tool = CreateTool(dashboard, new FakeGlobalSearchService(), TempDir());

        var json = await tool.DashboardSnapshotAsync();

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("EnvironmentCounts").GetProperty("Running").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("EnvironmentCounts").GetProperty("Stopped").GetInt32());
        Assert.Equal(3, doc.RootElement.GetProperty("EnvironmentCounts").GetProperty("Undeployed").GetInt32());
        Assert.Equal(42, doc.RootElement.GetProperty("NodeCount").GetInt64());
        Assert.Equal("v1.0.0", doc.RootElement.GetProperty("LatestRelease").GetString());
        Assert.Equal(1, dashboard.CallCount);
    }

    [Fact]
    public async Task DashboardSnapshotAsync_PropagatesCancellation()
    {
        var tool = CreateTool(new FakeDashboardService(), new FakeGlobalSearchService(), TempDir());

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tool.DashboardSnapshotAsync(cts.Token));
    }

    // —— global_search ————————————————————————————————————————————

    [Fact]
    public async Task GlobalSearchAsync_ReturnsMatchingEntries()
    {
        var tool = CreateTool(new FakeDashboardService(), new FakeGlobalSearchService(), TempDir());

        var json = await tool.GlobalSearchAsync("FakeEnv");

        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.EnumerateArray().ToList();
        var item = Assert.Single(items);
        Assert.Equal("FakeEnv", item.GetProperty("Entry").GetProperty("DisplayName").GetString());
    }

    [Fact]
    public async Task GlobalSearchAsync_EmptyQuery_ReturnsErrorEnvelope()
    {
        var tool = CreateTool(new FakeDashboardService(), new FakeGlobalSearchService(), TempDir());

        var json = await tool.GlobalSearchAsync("   ");

        var error = AssertErrorEnvelope(json);
        Assert.Contains("query", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(201)]
    public async Task GlobalSearchAsync_OutOfRangeMaxResults_ReturnsErrorEnvelope(int maxResults)
    {
        var tool = CreateTool(new FakeDashboardService(), new FakeGlobalSearchService(), TempDir());

        var json = await tool.GlobalSearchAsync("FakeEnv", maxResults);

        var error = AssertErrorEnvelope(json);
        Assert.Contains("maxResults", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    // —— sysinfo ————————————————————————————————————————————————

    [Fact]
    public async Task SysInfoAsync_ReturnsSystemInfoJson()
    {
        var tool = CreateTool(new FakeDashboardService(), new FakeGlobalSearchService(), TempDir());

        var json = await tool.SysInfoAsync();

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("CpuCores", out var cores));
        Assert.True(cores.GetInt32() > 0);
        Assert.True(doc.RootElement.TryGetProperty("TotalMemoryBytes", out _));
    }

    // —— base_env_profiles ————————————————————————————————————————

    [Fact]
    public async Task BaseEnvProfilesAsync_ReturnsProfilesJson()
    {
        var tool = CreateTool(new FakeDashboardService(), new FakeGlobalSearchService(), TempDir());

        var json = await tool.BaseEnvProfilesAsync();

        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.EnumerateArray().ToList();
        Assert.NotEmpty(items);
        Assert.True(items[0].TryGetProperty("Id", out _));
    }

    [Fact]
    public async Task BaseEnvProfilesAsync_EmptyResult_DoesNotThrow()
    {
        var emptyDir = TempDir();
        // 写一个显式的空列表 —— 「用户明确选择空」是有效状态,不是错误。
        File.WriteAllText(
            Path.Combine(emptyDir, BaseEnvProfileLoader.FileName),
            "[]");

        var tool = CreateTool(new FakeDashboardService(), new FakeGlobalSearchService(), emptyDir);

        var json = await tool.BaseEnvProfilesAsync();

        using var doc = JsonDocument.Parse(json);
        Assert.Empty(doc.RootElement.EnumerateArray().ToList());
    }

    // —— 工具 ————————————————————————————————————————————————

    private static string TempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"t4-systools-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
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

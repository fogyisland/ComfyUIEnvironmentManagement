using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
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
///
/// <para><b>对外契约(fix round 1 / Ruling A)</b>:tool 返回的 JSON 字段名一律 snake_case。
/// description 里点名的字段必须真的出现在 JSON 里 —— 这是本文件
/// <see cref="ToolDescriptions_PromisedFieldNames_AllExistInResponse"/> 那条测试的职责。</para>
/// </summary>
public sealed class SystemToolsTests : IDisposable
{
    // —— fake 替身 ————————————————————————————————————————————————

    /// <summary>假仪表盘服务 —— 返回固定快照,并记录调用次数。</summary>
    private sealed class FakeDashboardService : IDashboardService
    {
        public DashboardSnapshot Snapshot { get; set; } = BuildSnapshot();

        public int CallCount { get; private set; }

        public Task<DashboardSnapshot> GetSnapshotAsync(CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(Snapshot);
        }

        /// <summary>带 release / changelog / 操作记录的完整快照 —— 用来覆盖嵌套 DTO 的字段名。</summary>
        internal static DashboardSnapshot BuildSnapshot() => new(
            new EnvironmentCounts(1, 2, 3),
            42L,
            new[]
            {
                new RecentOperation(
                    new DateTimeOffset(2026, 11, 1, 10, 30, 0, TimeSpan.Zero),
                    "EnvManager",
                    "启动了环境 A"),
            },
            "v1.0.0",
            false,
            new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero))
        {
            Releases = new[]
            {
                new GitHubRelease(
                    "v1.0.0",
                    "v1.0.0 release",
                    new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
                    "https://example.invalid/releases/v1.0.0",
                    false),
            },
            Changelog = new[]
            {
                new ChangelogEntry(
                    "v1.0.0",
                    new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
                    new[] { "加了 MCP server" }),
            },
            GitHubReleaseCount = 1,
            LastChangelogSync = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc),
            LocalNodeCount = 7,
            ModelMarketplaceCount = 11,
            WorkflowMarketplaceCount = 5,
        };
    }

    /// <summary>假全局搜索服务 —— 返回一个含单条 entry 的固定索引(可切成空索引)。</summary>
    private sealed class FakeGlobalSearchService : IGlobalSearchService
    {
        private readonly bool _empty;

        public FakeGlobalSearchService(bool empty = false)
        {
            _empty = empty;
        }

        public Task<SearchIndex> BuildAsync(CancellationToken ct = default)
        {
            var index = new SearchIndex();
            if (_empty)
            {
                // 「索引里一条都没有」是合法状态 —— 不能当成错误抛。
                return Task.FromResult(index);
            }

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
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("running_environments").GetInt32());
        Assert.Equal(2, root.GetProperty("stopped_environments").GetInt32());
        Assert.Equal(3, root.GetProperty("undeployed_environments").GetInt32());
        Assert.Equal(6, root.GetProperty("total_environments").GetInt32());
        Assert.Equal(42, root.GetProperty("node_count").GetInt64());
        Assert.Equal("v1.0.0", root.GetProperty("latest_release").GetString());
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

    /// <summary>
    /// Ruling A:本机绝对路径(<c>staging_path</c>)不能出现在对外契约里 ——
    /// 它泄漏本机 exe 布局,对 AI 毫无用处。
    /// </summary>
    [Fact]
    public async Task DashboardSnapshotAsync_DoesNotExposeStagingPath()
    {
        var tool = CreateTool(new FakeDashboardService(), new FakeGlobalSearchService(), TempDir());

        var json = await tool.DashboardSnapshotAsync();

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("staging_path", out _));
        Assert.DoesNotContain("staging_path", json, StringComparison.OrdinalIgnoreCase);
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
        Assert.Equal("FakeEnv", item.GetProperty("display_name").GetString());
        Assert.Equal("Environment", item.GetProperty("kind").GetString());
        Assert.True(item.TryGetProperty("score", out _));
    }

    /// <summary>命中为空 ⇒ 返回空数组,<b>不是</b>错误 envelope。</summary>
    [Fact]
    public async Task GlobalSearchAsync_EmptyIndex_ReturnsEmptyArray()
    {
        var tool = CreateTool(
            new FakeDashboardService(),
            new FakeGlobalSearchService(empty: true),
            TempDir());

        var json = await tool.GlobalSearchAsync("什么都不存在的关键词");

        using var doc = JsonDocument.Parse(json);
        Assert.Empty(doc.RootElement.EnumerateArray().ToList());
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
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("cpu_cores", out var cores));
        Assert.True(cores.GetInt32() > 0);
        Assert.True(root.TryGetProperty("total_memory_bytes", out _));
        Assert.True(root.TryGetProperty("disks", out var disks));
        Assert.Equal(JsonValueKind.Array, disks.ValueKind);
        Assert.True(root.TryGetProperty("gpus", out var gpus));
        Assert.Equal(JsonValueKind.Array, gpus.ValueKind);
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
        Assert.True(items[0].TryGetProperty("id", out _));
        Assert.True(items[0].TryGetProperty("torch_version", out _));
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

    // —— Ruling A:description 承诺的字段必须真的存在 ————————————————

    /// <summary>
    /// description 就是 MCP 的对外契约 —— 里面点名的字段如果不在 JSON 里,
    /// AI 照着找会扑空。这条测试把「描述 ⇒ 字段」这条契约钉死。
    /// </summary>
    [Theory]
    [InlineData(SystemTools.DashboardSnapshotToolDescription)]
    [InlineData(SystemTools.GlobalSearchToolDescription)]
    [InlineData(SystemTools.SysInfoToolDescription)]
    [InlineData(SystemTools.BaseEnvProfilesToolDescription)]
    public async Task ToolDescriptions_PromisedFieldNames_AllExistInResponse(string description)
    {
        var tool = CreateTool(
            new FakeDashboardService(),
            new FakeGlobalSearchService(),
            TempDir());

        var json = description switch
        {
            SystemTools.DashboardSnapshotToolDescription => await tool.DashboardSnapshotAsync(),
            SystemTools.GlobalSearchToolDescription => await tool.GlobalSearchAsync("FakeEnv"),
            SystemTools.SysInfoToolDescription => await tool.SysInfoAsync(),
            _ => await tool.BaseEnvProfilesAsync(),
        };

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var actual = CollectPropertyNames(root);

        // 「集合里的每一项含哪些字段」是<b>条件字段</b> —— 集合为空时这些字段
        // 本来就不会出现在 JSON 里(例如本机没装 NVIDIA 驱动 ⇒ gpus 为空数组,
        // 而 description 里点名了 gpus 每项含 driver_version)。这属于合法状态,
        // 不能算「description 承诺的字段不存在」。
        var conditional = ExtractConditionalItemFields(description);

        var promised = ExtractSnakeCaseTokens(description);
        Assert.NotEmpty(promised);
        foreach (var field in promised)
        {
            if (actual.Contains(field))
            {
                continue;
            }

            if (IsMissingOnlyBecauseCollectionIsEmpty(field, conditional, root))
            {
                continue;
            }

            Assert.True(false,
                $"description 承诺的字段 '{field}' 在实际 JSON 里不存在。实际字段: {string.Join(", ", actual)}");
        }
    }

    // —— 工具 ————————————————————————————————————————————————

    private readonly List<string> _tempDirs = new();

    /// <summary>建一个临时目录 —— 用例结束后由 <see cref="Dispose"/> 清理(fix round 1 / #5)。</summary>
    private string TempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"t4-systools-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    /// <summary>清理所有临时目录 —— 避免测试在 %TEMP% 里留垃圾。</summary>
    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (IOException)
            {
                // 清理失败不应让测试失败 —— 但也不能静默吞掉,写一行到控制台便于排查。
                Console.WriteLine($"[SystemToolsTests] 临时目录清理失败: {dir}");
            }
            catch (UnauthorizedAccessException)
            {
                Console.WriteLine($"[SystemToolsTests] 临时目录无权限清理: {dir}");
            }
        }

        _tempDirs.Clear();
    }

    /// <summary>
    /// 从 description 里抽出所有 snake_case 词(形如 <c>total_environments</c>)——
    /// 这些就是「对外承诺的字段名」。camelCase 参数名(如 <c>maxResults</c>)不含下划线,自然被跳过。
    /// </summary>
    private static IReadOnlyCollection<string> ExtractSnakeCaseTokens(string description)
        => Regex.Matches(description, @"[a-z][a-z0-9]*(?:_[a-z0-9]+)+")
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// 从 description 里抽出「<b>集合</b> → <b>该集合每一项承诺的字段</b>」的映射。
    ///
    /// <para>description 里集合的写法是固定句式:<c>xxx(……,每项含 a / b / c)</c>,
    /// 例如 <c>disks(磁盘数组,每项含 drive_letter / total_bytes / …)</c>。
    /// 这类字段是<b>条件字段</b> —— 集合为空时它们根本不会出现在 JSON 里。</para>
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyCollection<string>> ExtractConditionalItemFields(
        string description)
    {
        var result = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(
                     description,
                     @"(?<collection>[a-z][a-z0-9_]*)\((?<body>[^)]*每项含[^)]*)\)"))
        {
            var collection = match.Groups["collection"].Value;
            var body = match.Groups["body"].Value;
            var marker = body.IndexOf("每项含", StringComparison.Ordinal);
            if (marker < 0)
            {
                continue;
            }

            var fields = body[(marker + "每项含".Length)..]
                .Split(new[] { '/', '、', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => Regex.IsMatch(part, @"^[a-z][a-z0-9_]*$"))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (fields.Count > 0)
            {
                result[collection] = fields;
            }
        }

        return result;
    }

    /// <summary>
    /// 判断「字段没出现」是否只是因为它所属的集合在这次响应里恰好是空的。
    ///
    /// <para>例:本机没装 NVIDIA 驱动 ⇒ <c>gpus</c> 是空数组 ⇒ description 里点名的
    /// <c>driver_version</c> 等 GPU 字段自然不在 JSON 里。这是<b>合法状态</b>
    /// (description 自己写明了「gpus 为空数组是正常状态」),不能算契约不一致。</para>
    /// </summary>
    private static bool IsMissingOnlyBecauseCollectionIsEmpty(
        string field,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> conditional,
        JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var pair in conditional)
        {
            if (!pair.Value.Contains(field, StringComparer.Ordinal))
            {
                continue;
            }

            if (!root.TryGetProperty(pair.Key, out var collection))
            {
                // 集合本身都不在 JSON 里 —— 那是另一类问题,不在这里 excuses。
                continue;
            }

            if (collection.ValueKind == JsonValueKind.Array && collection.GetArrayLength() == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>递归收集 JSON 里出现过的所有属性名(含嵌套对象 / 数组元素)。</summary>
    private static HashSet<string> CollectPropertyNames(JsonElement element)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        Collect(element, names);
        return names;

        static void Collect(JsonElement current, HashSet<string> sink)
        {
            switch (current.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in current.EnumerateObject())
                    {
                        sink.Add(property.Name);
                        Collect(property.Value, sink);
                    }

                    break;

                case JsonValueKind.Array:
                    foreach (var item in current.EnumerateArray())
                    {
                        Collect(item, sink);
                    }

                    break;

                default:
                    break;
            }
        }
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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Search;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Services.ModelSources;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<b><c>CreateInstance</c> 的「构造函数带依赖」解析链端到端验证</b>。
///
/// <para><b>为什么必须单独一条测试</b>(Task 1 留下的缺口):
/// Ruling 12 要求 T4-T10 全部走 <see cref="McpToolFactory.CreateInstance{TTool}"/>,
/// 它的实现是 <c>ctx =&gt; ActivatorUtilities.CreateInstance&lt;TTool&gt;(ctx.Services)</c>——
/// 依赖从 <c>ctx.Services</c> 解析。但 Task 1 的既有测试里:
/// <list type="bullet">
/// <item><description>DI 接缝那条(<c>McpServerHostTests.ConfigureServices_RegisteredServiceIsResolvableByTool</c>)
/// 走的是 <c>CreateStatic</c> + <c>IServiceProvider</c> 参数,**不是** <c>CreateInstance</c>;</description></item>
/// <item><description><c>CreateInstance</c> 的其它测试只测「服务参数守卫」,<b>没有一条真的调用过 tool</b>;</description></item>
/// <item><description>schema 探针的 tool 构造函数无参 ⇒ 只验证了 <c>ctx.Services</c> 非空,
/// **没验证「构造函数带依赖」能被容器解析</b>。</description></item>
/// </list>
/// 也就是说这条链只在 T13 的端到端测试才暴露 —— 那时已经隔了 9 个 task。</para>
///
/// <para><b>本测试覆盖的完整链路</b>:
/// <c>registry/工厂 → McpServerHost → Kestrel → ctx.Services(DI 容器)
/// → ActivatorUtilities.CreateInstance&lt;TTool&gt; → 构造函数依赖解析 → tool 真的拿到服务</c>。
///
/// <para><b>失败即结论</b>:如果这条链跑不通(例如 <c>ctx.Services</c> 不是容器、
/// 或 <c>ActivatorUtilities</c> 解析不了构造函数参数),说明 Ruling 12 的形状不成立,
/// T4-T10 必须改用 <c>CreateStatic</c> + <c>IServiceProvider</c> 参数形状。</para>
/// </summary>
public sealed class McpToolCtorInjectionTests
{
    private static int _nextPort = 18450;

    /// <summary>递增取一个当前空闲端口,避免并行跑时撞端口。</summary>
    private static int FreePort()
    {
        for (var i = 0; i < 200; i++)
        {
            var port = Interlocked.Increment(ref _nextPort);
            if (port > 65000)
            {
                Interlocked.Exchange(ref _nextPort, 18450);
            }

            var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
            try
            {
                listener.Start();
                listener.Stop();
                return port;
            }
            catch (SocketException)
            {
                // 端口被占用,换下一个
            }
        }

        throw new InvalidOperationException("找不到空闲端口");
    }

    /// <summary>用 SDK 客户端连上 host。</summary>
    private static async Task<McpClient> ConnectAsync(string baseUrl, string bearerToken)
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(baseUrl) },
            http,
            loggerFactory: null,
            ownsHttpClient: false);

        return await McpClient.CreateAsync(transport, null, null, CancellationToken.None);
    }

    /// <summary>测试用的假服务 —— 有一个标记值,用来证明 tool 真的拿到了容器里的实例。</summary>
    public sealed class MarkerService
    {
        public string Value { get; set; } = "";
    }

    /// <summary>
    /// 构造函数带依赖的 tool —— 依赖从 DI 容器解析。
    /// </summary>
    public sealed class CtorInjectedTool
    {
        private readonly MarkerService _marker;

        public CtorInjectedTool(MarkerService marker)
        {
            _marker = marker;
        }

        public string Echo() => _marker.Value;
    }

    [Fact]
    public async Task CreateInstance_ResolvesCtorDependency_EndToEnd()
    {
        var port = FreePort();
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateInstance<CtorInjectedTool>(
                nameof(CtorInjectedTool.Echo), "ctor_probe", "构造函数依赖注入探针"),
        };

        await using var host = new McpServerHost(
            port,
            "ctor-token",
            null,
            tools,
            services => services.AddSingleton(new MarkerService { Value = "容器注入成功" }));

        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "ctor-token");
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "ctor_probe",
            Arguments = new Dictionary<string, JsonElement>(),
        });

        var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        Assert.Equal("容器注入成功", text);
    }

    /// <summary>
    /// 端到端证明 <b>T4 的两个真实 tool 类</b>能被 <c>ActivatorUtilities</c> 解析出来,
    /// 并真的被 MCP 协议调用到。
    ///
    /// <para><b>为什么这条重要</b>:<see cref="McpToolFactory.CreateInstance{TTool}"/> 用的是
    /// <c>ActivatorUtilities.CreateInstance&lt;TTool&gt;(ctx.Services)</c> ——
    /// tool 的<b>构造函数参数必须全部能从 DI 容器解析</b>,否则在真实 server 里
    /// 第一次调用该 tool 就会抛 DI 异常(而不是在注册时)。
    /// 本测试把 T4 的两个 tool 类(<see cref="SystemTools"/> / <see cref="MarketTools"/>)
    /// 连同它们<b>全部</b>依赖按生产该有的样子注册进容器,证明这条路径成立,
    /// 并把「T12 到底该注册什么」固化成可执行的文档。</para>
    ///
    /// <para><b>⚠️ 本测试同时钉死了一个 DI 约束</b>(T12 装配时必须照做):
    /// <list type="bullet">
    /// <item><description><c>SystemInfoCollector</c> / <c>BaseEnvProfileLoader</c> /
    /// <c>ModelMarketplaceService</c> / <c>WorkflowMarketplaceService</c> /
    /// <c>CatalogRepository</c> 的构造函数都带<b>非 DI 可解析</b>的参数
    /// (如 <c>BaseEnvProfileLoader(string localDataDir)</c>)⇒ 必须用
    /// <c>AddSingleton(实例)</c> 注册,不能靠容器自动构造。</description></item>
    /// <item><description><c>IDashboardService</c> / <c>IGlobalSearchService</c> 是接口 ⇒
    /// 按接口注册实现。</description></item>
    /// </list></para>
    /// </summary>
    [Fact]
    public async Task RealToolClasses_ResolveFromDiContainer_AndAreInvokable()
    {
        var port = FreePort();
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateInstance<SystemTools>(
                nameof(SystemTools.DashboardSnapshotAsync),
                SystemTools.DashboardSnapshotToolName,
                SystemTools.DashboardSnapshotToolDescription),
            McpToolFactory.CreateInstance<MarketTools>(
                nameof(MarketTools.ModelSearchAsync),
                MarketTools.ModelSearchToolName,
                MarketTools.ModelSearchToolDescription),
        };

        var catalogDbPath = Path.Combine(Path.GetTempPath(), $"t4-e2e-catalog-{Guid.NewGuid():N}.db");

        try
        {
        await using var host = new McpServerHost(
            port,
            "e2e-token",
            null,
            tools,
            services =>
            {
                // —— 接口:按接口注册实现 ——
                services.AddSingleton<IDashboardService>(new StubDashboardService());
                services.AddSingleton<IGlobalSearchService>(new StubGlobalSearchService());

                // —— 具体类:构造函数带非 DI 可解析参数 ⇒ 必须注册「实例」——
                services.AddSingleton(new SystemInfoCollector(logger: null));
                services.AddSingleton(new BaseEnvProfileLoader(Path.GetTempPath()));
                services.AddSingleton(new CatalogRepository(new CatalogCacheStore(catalogDbPath)));

                // 这两个聚合服务吃 IEnumerable<ISource> ⇒ 直接把聚合服务**实例**注册进去。
                // (fix round 1 / #6:早期版本还额外注册了
                //  `AddSingleton<IEnumerable<IModelSource>>(...)` / `IEnumerable<IWorkflowSource>` ——
                //  那是冗余的:容器解析 ModelMarketplaceService 时不会去要 IEnumerable<IModelSource>,
                //  多余的注册反而让人误以为「源集合要单独注册」,T12 装配时容易照抄错。
                //  保留一行注释说明「源集合由聚合服务的构造函数吃进去」即可。)
                services.AddSingleton(new ModelMarketplaceService(
                    new IModelSource[] { new StubModelSource() }));
                services.AddSingleton(new WorkflowMarketplaceService(
                    new IWorkflowSource[] { new StubWorkflowSource() }));

                services.AddSingleton(new Settings());
            });

        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "e2e-token");

        var dashboard = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = SystemTools.DashboardSnapshotToolName,
            Arguments = new Dictionary<string, JsonElement>(),
        });
        var dashboardText = Assert.Single(dashboard.Content.OfType<TextContentBlock>()).Text;
        using var dashboardDoc = JsonDocument.Parse(dashboardText);
        Assert.Equal(7, dashboardDoc.RootElement.GetProperty("node_count").GetInt64());

        var modelSearch = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = MarketTools.ModelSearchToolName,
            Arguments = new Dictionary<string, JsonElement>
            {
                ["query"] = JsonSerializer.SerializeToElement("e2e"),
            },
        });
        var modelText = Assert.Single(modelSearch.Content.OfType<TextContentBlock>()).Text;
        using var modelDoc = JsonDocument.Parse(modelText);
        Assert.Equal("E2E 模型", modelDoc.RootElement[0].GetProperty("title").GetString());
        }
        finally
        {
            // fix round 1 / #5:测试临时文件清理 —— 别在 %TEMP% 里留垃圾。
            try
            {
                if (File.Exists(catalogDbPath))
                {
                    File.Delete(catalogDbPath);
                }
            }
            catch (IOException)
            {
                Console.WriteLine($"[McpToolCtorInjectionTests] 临时 catalog 库清理失败: {catalogDbPath}");
            }
            catch (UnauthorizedAccessException)
            {
                Console.WriteLine($"[McpToolCtorInjectionTests] 临时 catalog 库无权限清理: {catalogDbPath}");
            }
        }
    }

    // —— 端到端测试用的替身 ————————————————————————————————————————

    /// <summary>假仪表盘服务。</summary>
    public sealed class StubDashboardService : IDashboardService
    {
        public Task<DashboardSnapshot> GetSnapshotAsync(CancellationToken ct = default)
            => Task.FromResult(new DashboardSnapshot(
                new EnvironmentCounts(1, 0, 0),
                7L,
                Array.Empty<RecentOperation>(),
                "v1.0.0-e2e",
                false,
                DateTimeOffset.UtcNow));
    }

    /// <summary>假全局搜索服务。</summary>
    public sealed class StubGlobalSearchService : IGlobalSearchService
    {
        public Task<SearchIndex> BuildAsync(CancellationToken ct = default)
            => Task.FromResult(new SearchIndex());
    }

    /// <summary>假模型来源 —— 返回一条固定条目。</summary>
    public sealed class StubModelSource : IModelSource
    {
        public ModelSourceKind SourceKind => ModelSourceKind.CivitAi;

        public string DisplayName => "StubModelSource";

        public bool IsEnabled { get; set; } = true;

        public Task<(IReadOnlyList<ModelEntry> entries, string? nextCursor)> SearchPageAsync(
            string query, string? cursor, int pageSize,
            CivitAiSort sort, CivitAiPeriod period, CancellationToken ct,
            bool includeNsfw = true, string? baseModel = null, IProgress<string>? progress = null)
            => Task.FromResult<(IReadOnlyList<ModelEntry>, string?)>((Array.Empty<ModelEntry>(), null));

        public Task<IReadOnlyList<ModelEntry>> SearchAsync(
            string query, int maxResults, CancellationToken ct,
            bool includeNsfw = true, string? baseModel = null, IProgress<string>? progress = null)
            => Task.FromResult<IReadOnlyList<ModelEntry>>(new[]
            {
                new ModelEntry
                {
                    Source = ModelSourceKind.CivitAi,
                    SourceId = "e2e-1",
                    Title = "E2E 模型",
                    Kind = ModelKind.Checkpoint,
                },
            });

        public Task<ModelEntry?> GetByIdAsync(string identifier, CancellationToken ct)
            => Task.FromResult<ModelEntry?>(null);
    }

    /// <summary>假工作流来源。</summary>
    public sealed class StubWorkflowSource : IWorkflowSource
    {
        public WorkflowSourceKind SourceKind => WorkflowSourceKind.CommunityJson;

        public string DisplayName => "StubWorkflowSource";

        public bool IsEnabled { get; set; } = true;

        public Task<IReadOnlyList<WorkflowEntry>> SearchAsync(
            string query, int maxResults, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WorkflowEntry>>(Array.Empty<WorkflowEntry>());
    }
}

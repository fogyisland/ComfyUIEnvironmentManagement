using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Adapters;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Services.ModelSources;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-03) T12:<b>MCP server 生命周期接线</b>的契约测试。
///
/// <para><b>为什么这组测试重要</b>:T12 是「纯接线」—— 装配错了<b>不会编译报错</b>,
/// 只在运行时第一次调 tool 时才炸(DI 解析失败)。所以本文件把「装配」本身变成
/// 可执行断言:生产装配用的 <see cref="McpServiceRegistration.Register"/> 与
/// <see cref="McpToolRegistry.CreateAll"/> 在这里跑的是<b>同一段代码</b>。</para>
///
/// <para><b>覆盖的红线</b>:
/// <list type="bullet">
/// <item><description>红线 1:<see cref="McpConfirmStore"/> 必须是容器单例
/// (preview 签的票 execute 要能消费);</description></item>
/// <item><description>红线 2:<c>DownloadsQueueService</c> 必须是 app 的同一实例;</description></item>
/// <item><description>红线 4:工具集合必须来自 <see cref="McpToolRegistry.CreateAll"/>(含健康探针);</description></item>
/// <item><description>红线 6:<c>SettingsRepository</c> 必须是 app 的同一实例;</description></item>
/// <item><description>红线 2 附:<c>ProcessLauncher</c> <b>绝不</b>进容器(Dispose 会杀 env 进程树)。</description></item>
/// </list></para>
///
/// <para>⚠️ 本测试<b>不</b>起真的 Kestrel server(端口/时序都不稳定),
/// 只验证「容器里装了什么」+「每个 tool 的构造函数依赖都能解析」。</para>
/// </summary>
public sealed class McpLifecycleTests : IDisposable
{
    private readonly string _tempDir;
    private readonly TestDb _db;
    private readonly AppLogger _logger;
    private readonly DownloadsQueueService _queue;
    private readonly McpAppServices _app;

    public McpLifecycleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mcp-t12-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = new TestDb();
        _logger = new AppLogger(_tempDir, _tempDir);

        var settings = new Settings();
        var settingsRepo = new SettingsRepository(Path.Combine(_tempDir, "settings.inf"));
        var envRepo = new EnvironmentRepository(_db.Factory);
        var nodeRepo = new NodeRepository(_db.Factory);
        var diffService = new NodeInstallDiffService(
            (_, _, _, _) => Task.FromResult(new ProcessResult(true, 0, "[]", "")));
        var nodeOps = new NodeOperations(new GitRunner("git"), envRepo, nodeRepo, settings, diffService);

        // 下载队列:app 那一份(它的 Dispose 会取消在飞下载 ⇒ 必须是同一个实例)。
        _queue = new DownloadsQueueService(
            (version, modelsDir, log, progress, kind, ct) =>
                Task.FromResult(new ModelDownloadResult { Success = true }),
            new DownloadsRepository(_tempDir, _logger),
            Path.Combine(_tempDir, "models"),
            maxConcurrent: 1,
            logger: _logger);

        _app = new McpAppServices
        {
            Settings = settings,
            SettingsRepository = settingsRepo,
            EnvironmentRepository = envRepo,
            NodeRepository = nodeRepo,
            NodeOperations = nodeOps,
            RequirementsInstaller = new RequirementsInstaller(),
            RequirementsUninstaller = new RequirementsUninstaller(_logger),
            BaseEnvInstaller = new BaseEnvInstaller(envRepo, _logger, settings),
            BaseEnvProfileLoader = new BaseEnvProfileLoader(_tempDir),
            ModelMarketplaceService = new ModelMarketplaceService(
                new IModelSource[] { new McpToolCtorInjectionTests.StubModelSource() }),
            WorkflowMarketplaceService = new WorkflowMarketplaceService(
                new IWorkflowSource[] { new McpToolCtorInjectionTests.StubWorkflowSource() }),
            CatalogRepository = new CatalogRepository(
                new CatalogCacheStore(Path.Combine(_tempDir, "catalog-cache.db"))),
            SystemInfoCollector = new SystemInfoCollector(_logger),
            DashboardService = new McpToolCtorInjectionTests.StubDashboardService(),
            GlobalSearchService = new McpToolCtorInjectionTests.StubGlobalSearchService(),
            ThemeService = new FakeThemeService(),
            Logger = _logger,
            ProjectRoot = _tempDir,
            GitExe = "git",
            AppVersion = "1.0.0-test",
            EnvCreator = new FakeEnvCreator(),
            EnvLauncher = new FakeEnvLauncher(),
            EnvDeleter = new FakeEnvDeleter(),
            BulkUpdater = new FakeBulkUpdater(),
            ModelDownloader = new FakeModelDownloader(),
            DownloadsQueueService = _queue,
        };
    }

    public void Dispose()
    {
        // ⚠️ 下载队列带后台 worker 循环 ⇒ 必须 Dispose,否则每个用例泄漏一个轮询任务。
        try { _queue.Dispose(); } catch (Exception ex) { Console.WriteLine($"[McpLifecycleTests] 队列释放失败:{ex.Message}"); }
        _db.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[McpLifecycleTests] 临时目录清理失败:{ex.Message}");
        }
    }

    /// <summary>按生产接线注册一遍 DI 容器。</summary>
    private ServiceProvider BuildContainer()
    {
        var services = new ServiceCollection();
        McpServiceRegistration.Register(services, _app);
        return services.BuildServiceProvider();
    }

    // —— 红线 1:confirm store 必须是容器单例 ————————————————————————

    [Fact]
    public void McpConfirmStore_IsSingleton_InContainer()
    {
        using var sp = BuildContainer();

        var first = sp.GetService<McpConfirmStore>();
        var second = sp.GetService<McpConfirmStore>();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Same(first, second);
    }

    [Fact]
    public void PreviewAndExecute_Tools_ShareTheSameConfirmStore()
    {
        using var sp = BuildContainer();

        // preview 侧:NodeLifecycleTools(node_* 的 preview / 执行)
        // execute 侧:DestructiveTools(env_delete / node_uninstall / bulk_update 的执行)
        // 两者签发的票必须能被对方消费 ⇒ 必须拿到同一个 store 实例。
        var nodeLifecycle = ActivatorUtilities.CreateInstance<NodeLifecycleTools>(sp);
        var destructive = ActivatorUtilities.CreateInstance<DestructiveTools>(sp);
        var containerStore = sp.GetRequiredService<McpConfirmStore>();

        Assert.Same(containerStore, ReadConfirmStore(nodeLifecycle));
        Assert.Same(containerStore, ReadConfirmStore(destructive));
    }

    /// <summary>读 tool 私有字段里的 confirm store(用于验证「拿到的是容器那一个」)。</summary>
    private static McpConfirmStore ReadConfirmStore(object tool)
    {
        var field = tool.GetType().GetField("_confirmStore", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var value = field.GetValue(tool);
        Assert.NotNull(value);
        return (McpConfirmStore)value;
    }

    // —— 红线 2:下载队列必须是 app 的同一实例 ————————————————————————

    [Fact]
    public void DownloadsQueueService_IsTheAppInstance()
    {
        using var sp = BuildContainer();

        var fromContainer = sp.GetService<DownloadsQueueService>();

        Assert.NotNull(fromContainer);
        Assert.Same(_app.DownloadsQueueService, fromContainer);
    }

    [Fact]
    public void DownloadsEnqueuer_IsAdapterOverTheAppQueue()
    {
        using var sp = BuildContainer();

        var enqueuer = sp.GetService<IDownloadsEnqueuer>();

        Assert.NotNull(enqueuer);
        Assert.IsType<DownloadsEnqueuerAdapter>(enqueuer);
    }

    [Fact]
    public void Container_Disposal_DoesNotDisposeTheAppQueue()
    {
        var sp = BuildContainer();
        // 先从容器拿一次(让容器真的持有这个常量服务)
        Assert.NotNull(sp.GetService<DownloadsQueueService>());

        // 🔴 处置前:队列当然是「没被 Dispose」的。
        Assert.False(_app.DownloadsQueueService.IsDisposed);

        sp.Dispose();

        // 🔴🔴 核心断言:**容器 Dispose 没有连带 Dispose app 的下载队列**。
        //
        // ⚠️ 这里的断言**必须**是 IsDisposed,不能是「Enqueue 之后 item.Id != Guid.Empty」——
        //   Enqueue 根本不碰 `_slots` / `_shutdownCts` ⇒ 即使队列真的被 Dispose 了,
        //   那条断言**照样绿** ⇒ 假绿的回归网。
        //   (最终评审 M-4:老版本正是这个假绿测试 —— 将来若有人把注册方式改成
        //    AddSingleton<DownloadsQueueService>(),容器就会接管它的 Dispose,
        //    app 的在飞下载会在用户改个端口时莫名取消,而老测试绿灯通过。)
        Assert.False(
            _app.DownloadsQueueService.IsDisposed,
            "容器 Dispose 不该连带 Dispose app 的下载队列 —— 否则 MCP server 一停就 cancel 掉 UI 的在飞下载");

        // 队列仍然可用(顺带证明它没被 Dispose 到半残状态)。
        var item = _app.DownloadsQueueService.Enqueue(
            new ModelEntry { Title = "T12 冒烟", Source = ModelSourceKind.CivitAi, SourceId = "t12" },
            new ModelVersionEntry { Name = "v1" },
            ModelKind.Checkpoint,
            Path.Combine(_tempDir, "models", "t12.safetensors"));

        Assert.NotEqual(Guid.Empty, item.Id);
    }

    [Fact]
    public void DisposingTheContainerTwice_StillDoesNotDisposeTheAppQueue()
    {
        var sp = BuildContainer();
        Assert.NotNull(sp.GetService<DownloadsQueueService>());

        sp.Dispose();
        sp.Dispose();

        // 幂等性检查:第二次 Dispose 不该把 app 的队列带走。
        Assert.False(_app.DownloadsQueueService.IsDisposed);
    }

    /// <summary>
    /// 🔴 最终评审 M-4 的**反向护栏**:证明 <see cref="DownloadsQueueService.IsDisposed"/>
    /// 这个探针**真的会变 true** —— 否则上面那条测试就是「断言一个永远为 false 的常量」,
    /// 等于换了个壳的假绿。
    ///
    /// <para>做法:直接 Dispose 队列本身,断言标记位翻成 true。</para>
    /// </summary>
    [Fact]
    public void TheQueueItself_ReportsDisposed_WhenItIsActuallyDisposed()
    {
        var probe = new DownloadsQueueService(
            (version, modelsDir, log, progress, kind, ct) =>
                Task.FromResult(new ModelDownloadResult { Success = true }),
            new DownloadsRepository(_tempDir, _logger),
            Path.Combine(_tempDir, "models"),
            maxConcurrent: 1,
            logger: _logger);

        Assert.False(probe.IsDisposed);

        probe.Dispose();

        Assert.True(probe.IsDisposed, "队列真被 Dispose 了,探针必须能观测到");

        // 幂等:第二次 Dispose 也不能漏置标记位
        // (Dispose 开头有 `_shutdownCts.IsCancellationRequested` 的 early-return,
        //  标记位必须在它之前置 —— 见生产代码里的注释)。
        probe.Dispose();
        Assert.True(probe.IsDisposed);
    }

    // —— 红线 4:工具集合来自 McpToolRegistry.CreateAll ——————————————————

    [Fact]
    public async Task Host_ToolCount_MatchesRegistry()
    {
        await using var host = new McpServerHost(
            18999,
            "t12-test-token",
            null,
            McpToolRegistry.CreateAll(),
            services => McpServiceRegistration.Register(services, _app));

        Assert.Equal(McpToolRegistry.CreateAll().Count, host.ToolCount);
    }

    [Fact]
    public void ToolRegistry_ContainsHealthProbes()
    {
        var tools = McpToolRegistry.CreateAll();

        Assert.Contains(tools, t => t.ProtocolTool.Name == HealthTools.PingToolName);
        Assert.Contains(tools, t => t.ProtocolTool.Name == HealthTools.ServerInfoToolName);
    }

    // —— 红线 6 + 端口隔离:容器里必须是 app 的实例 / 不该有的东西 ————————

    [Fact]
    public void Settings_And_SettingsRepository_AreTheAppInstances()
    {
        using var sp = BuildContainer();

        Assert.Same(_app.Settings, sp.GetService<Settings>());
        Assert.Same(_app.SettingsRepository, sp.GetService<SettingsRepository>());
    }

    [Fact]
    public void ProjectRoot_IsRegisteredAsScalarString()
    {
        using var sp = BuildContainer();

        Assert.Equal(_app.ProjectRoot, sp.GetService<string>());
    }

    [Fact]
    public void ProcessLauncher_IsNeverRegistered()
    {
        using var sp = BuildContainer();

        // ProcessLauncher.Dispose 会杀掉在跑的 env 进程树 ⇒ 绝不能进 MCP 容器。
        Assert.Null(sp.GetService<ProcessLauncher>());
    }

    [Fact]
    public void NarrowPorts_AreRegistered()
    {
        using var sp = BuildContainer();

        Assert.NotNull(sp.GetService<IEnvCreator>());
        Assert.NotNull(sp.GetService<IEnvLauncher>());
        Assert.NotNull(sp.GetService<IEnvDeleter>());
        Assert.NotNull(sp.GetService<IBulkUpdater>());
        Assert.NotNull(sp.GetService<IModelDownloader>());
    }

    // —— 每个 tool 的构造函数依赖都必须能从容器解析 ————————————————————

    [Theory]
    [InlineData(typeof(HealthTools))]
    [InlineData(typeof(SystemTools))]
    [InlineData(typeof(MarketTools))]
    [InlineData(typeof(EnvTools))]
    [InlineData(typeof(NodeTools))]
    [InlineData(typeof(EnvLifecycleTools))]
    [InlineData(typeof(NodeLifecycleTools))]
    [InlineData(typeof(DestructiveTools))]
    [InlineData(typeof(DependencyTools))]
    [InlineData(typeof(DownloadTools))]
    [InlineData(typeof(SettingsTools))]
    public void Tool_ResolvesFromContainer(Type toolType)
    {
        using var sp = BuildContainer();

        var instance = ActivatorUtilities.CreateInstance(sp, toolType);

        Assert.NotNull(instance);
        Assert.IsAssignableFrom(toolType, instance);
    }

    // —— Ruling 32:启动期依赖自检 ————————————————————————————————————
    // DI 是惰性解析的 ⇒ 漏注册只有等 AI 首次调那个 tool 才炸。
    // 自检把这件事提前到「启动就报」。

    [Fact]
    public void StartupSelfCheck_FindsNoMissingDependency()
    {
        var services = new ServiceCollection();
        McpServiceRegistration.Register(services, _app);

        Assert.Empty(McpServiceRegistration.FindMissingToolDependencies(services));
    }

    [Fact]
    public void StartupSelfCheck_CoversEveryToolClass()
    {
        // ⚠️ 防「UnderlyingMethod 取不到 ⇒ 自检静默跳过一切」的假绿 ——
        // 必须确认自检**真的**看得见每个 tool 类。
        var toolTypes = McpToolRegistry.CreateAll()
            .Select(t =>
            {
                var property = t.GetType().GetProperty(
                    "AIFunction",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var aiFunction = property?.GetValue(t) as AIFunction;
                return aiFunction?.UnderlyingMethod?.DeclaringType;
            })
            .Where(t => t is not null)
            .Distinct()
            .ToList();

        var expected = new[]
        {
            // T12 fix round 1 Fix 4:HealthTools 之前漏在 expected 之外 ⇒
            // 「自检看不见 HealthTools」也会假绿。
            // 排查结论:HealthTools **确实**在 DI 反推集合里 ——
            //   它的两个探针(mcp_ping / mcp_server_info)由 McpServerHost.CreateDefaultTools()
            //   注册进 McpToolRegistry.CreateAll()(McpToolRegistry.cs:56),
            //   而 CreateAll() 的每个 tool 描述符都能反射出 AIFunction.UnderlyingMethod.DeclaringType
            //   ⇒ DeclaringType == typeof(HealthTools) ⇒ 自检**看得见**它。
            //   (探针方法本身是 static ⇒ 走 McpToolFactory.CreateStatic,不需要实例化 HealthTools;
            //    但 HealthTools 本身有隐式 public 无参 ctor ⇒ Tool_ResolvesFromContainer 也能解析。)
            typeof(HealthTools),
            typeof(SystemTools), typeof(MarketTools), typeof(EnvTools), typeof(NodeTools),
            typeof(EnvLifecycleTools), typeof(NodeLifecycleTools), typeof(DestructiveTools),
            typeof(DependencyTools), typeof(DownloadTools), typeof(SettingsTools),
        };

        foreach (var toolType in expected)
        {
            Assert.Contains(toolType, toolTypes);
        }
    }

    // —— T12 fix round 1 Fix 3:多 public 构造函数的语义(已知保守化) ————————————

    /// <summary>
    /// 假 tool 类:<b>两个 public 构造函数、参数个数相同</b>、两个都能被容器满足。
    /// <para>这正是 .NET 8 <c>ActivatorUtilities.CreateInstance</c> 会抛
    /// <c>InvalidOperationException: Multiple constructors for type 'X' were found with length 1.</c>
    /// 的形态(实测)。</para>
    /// </summary>
    private sealed class MultiCtorTool
    {
        public MultiCtorTool(IEnvCreator envCreator) { }
        public MultiCtorTool(IEnvLauncher envLauncher) { }
    }

    /// <summary>
    /// 断言「自检的判定」与「容器的真实行为」在这条边界上的关系是**已知且被文档化**的:
    /// <list type="bullet">
    /// <item>容器(<c>ActivatorUtilities.CreateInstance</c>)⇒ <b>抛</b>
/// <c>InvalidOperationException</c>(Multiple constructors ...)。</item>
    /// <item>自检(<c>FindMissingDependenciesForToolType</c>)⇒ 判「不缺」(返回空列表),
    /// 因为它的规则是「存在一个能全部满足的构造函数就算 OK」。</item>
    /// </list>
    /// ⇒ 两者<b>不一致</b> ⇒ 这是一处<b>已知的保守化</b>:宁可少报,也不误报「启动会失败」。
    /// (当前所有 tool 类都恰好 1 个 public 构造函数 ⇒ 这条分歧不会发生。)
    /// </summary>
    [Fact]
    public void StartupSelfCheck_MultiPublicConstructor_IsKnownConservatism()
    {
        var services = new ServiceCollection();
        McpServiceRegistration.Register(services, _app);
        using var sp = services.BuildServiceProvider();

        // —— 1. 容器侧:确实抛(这就是注释里描述的事实)——
        var containerError = Assert.Throws<InvalidOperationException>(
            () => ActivatorUtilities.CreateInstance(sp, typeof(MultiCtorTool)));
        Assert.Contains("Multiple constructors", containerError.Message);

        // —— 2. 自检侧:判「不缺」(不报缺失)⇒ 与容器行为不一致,但方向是保守的 ——
        var registered = new HashSet<Type>(services.Select(d => d.ServiceType));
        var missing = McpServiceRegistration.FindMissingDependenciesForToolType(
            typeof(MultiCtorTool),
            registered);

        Assert.Empty(missing);
    }

    /// <summary>
    /// 对照用例:<b>两个 public 构造函数、参数个数不同</b>时,容器<b>不抛</b>
    /// (它挑「能满足且参数最多」的那个)⇒ 此时自检与容器行为<b>一致</b>。
    /// ⇒ 证明 Fix 3 注释里写的分歧范围是「等长多 ctor」,不是「多 ctor 一律抛」。
    /// </summary>
    [Fact]
    public void StartupSelfCheck_DifferentLengthPublicConstructors_MatchContainerBehavior()
    {
        var services = new ServiceCollection();
        McpServiceRegistration.Register(services, _app);
        using var sp = services.BuildServiceProvider();

        // 容器侧:不抛。
        var instance = ActivatorUtilities.CreateInstance(sp, typeof(DifferentLengthCtorTool));
        Assert.NotNull(instance);

        // 自检侧:也判「不缺」⇒ 一致。
        var registered = new HashSet<Type>(services.Select(d => d.ServiceType));
        var missing = McpServiceRegistration.FindMissingDependenciesForToolType(
            typeof(DifferentLengthCtorTool),
            registered);

        Assert.Empty(missing);
    }

    /// <summary>假 tool 类:两个 public 构造函数,<b>参数个数不同</b>,都能被满足。</summary>
    private sealed class DifferentLengthCtorTool
    {
        public DifferentLengthCtorTool(IEnvCreator envCreator) { }
        public DifferentLengthCtorTool(IEnvCreator envCreator, IEnvLauncher envLauncher) { }
    }

    /// <summary>
    /// 钉住「<b>等长多 ctor</b>时,容器<b>不抛</b>」的那一格,并证明
    /// <b>自检与容器行为一致</b>(自检也判「不缺」)。
    ///
    /// <para>⚠️ <b>为什么用「等长 + 只有一个可满足」,而不是「等长 + 参数类型相同」</b>:
    /// 🔴 C# <b>禁止</b>在同一个类里写两个<b>参数类型完全相同</b>的 public 构造函数
    /// —— 编译器直接报 <c>CS0111</c>(已定义了具有相同参数类型的成员)
    /// ⇒ 「等长 + 同类型」这一格在 C# 里<b>根本构造不出来</b>,无法作为测试夹具。
    /// (协调者的探针 <c>D:/temp/ctorprobe-a2</c> 就是这么编译失败的:
    /// <c>error CS0111: 类型"F"已定义了一个名为"F"的具有相同参数类型的成员</c>。)</para>
    ///
    /// <para>⇒ 与它<b>行为等价</b>、且 C# <b>合法</b>的一格是:
    /// 「<b>等长</b>(都 1 个参数)、参数类型<b>互不相同</b>、其中<b>只有一个</b>的依赖被注册」
    /// ⇒ 容器能<b>唯一确定</b>该调哪个 ⇒ <b>不抛</b>
    /// ⇒ 此时自检也判「不缺」(<c>FindMissingDependenciesForToolType</c> 的规则是
    /// 「存在一个能全部满足的构造函数就算 OK」)⇒ <b>两者一致</b>。</para>
    ///
    /// <para>⚠️ 对照组(已由
    /// <see cref="StartupSelfCheck_MultiPublicConstructor_IsKnownConservatism"/> 覆盖):
    /// 若两个<b>等长</b>的 ctor <b>都能</b>被满足,容器会抛
    /// <c>Multiple constructors for type 'X' were found with length N.</c>。</para>
    /// </summary>
    [Fact]
    public void StartupSelfCheck_EqualLengthOnlyOneSatisfiable_MatchesContainerBehavior()
    {
        var services = new ServiceCollection();
        McpServiceRegistration.Register(services, _app);
        using var sp = services.BuildServiceProvider();

        // —— 容器侧:等长多 ctor,但只有 IEnvCreator 那个能被满足 ⇒ 容器挑它 ⇒ 不抛。——
        var instance = ActivatorUtilities.CreateInstance(sp, typeof(EqualLengthOneSatisfiableCtorTool));
        Assert.NotNull(instance);

        // —— 自检侧:也判「不缺」⇒ 与容器行为一致。——
        var registered = new HashSet<Type>(services.Select(d => d.ServiceType));
        var missing = McpServiceRegistration.FindMissingDependenciesForToolType(
            typeof(EqualLengthOneSatisfiableCtorTool),
            registered);

        Assert.Empty(missing);
    }

    /// <summary>
    /// 假 tool 类:两个 public 构造函数、<b>参数个数相同</b>(都 1 个)、参数类型<b>互不相同</b>,
    /// 但其中<b>只有一个</b>的依赖被注册 ⇒ 容器能唯一确定调用哪个 ⇒ <b>不抛</b>。
    /// </summary>
    private sealed class EqualLengthOneSatisfiableCtorTool
    {
        public EqualLengthOneSatisfiableCtorTool(IEnvCreator envCreator) { }
        public EqualLengthOneSatisfiableCtorTool(INotRegisteredInMcpContainer never) { }
    }

    /// <summary>
    /// 一个<b>故意不注册</b>进 MCP 容器的依赖类型(用于制造「等长多 ctor 里只有一个能被满足」)。
    /// <para>⚠️ 用<b>接口</b>而不是未注册的具体类:未注册的<b>具体类</b>会被容器
    /// 尝试激活并抛 <c>Unable to resolve service for type 'X' ...</c>,
    /// 而<b>未注册的接口</b>只是「这个 ctor 满足不了」⇒ 容器转去挑另一个 ctor。</para>
    /// </summary>
    private interface INotRegisteredInMcpContainer { }

    [Fact]
    public void StartupSelfCheck_DetectsAMissingRegistration()
    {
        var services = new ServiceCollection();
        McpServiceRegistration.Register(services, _app);

        // 模拟「漏注册 IEnvLauncher」(历史上有过 T5/T9 的端口登记遗漏)。
        var descriptor = services.Last(d => d.ServiceType == typeof(IEnvLauncher));
        services.Remove(descriptor);

        var missing = McpServiceRegistration.FindMissingToolDependencies(services);

        Assert.Contains(missing, m => m.Contains("EnvLifecycleTools") && m.Contains("IEnvLauncher"));
    }

    // —— Ruling 12:Settings 实例不能分叉 ————————————————————————————

    [Fact]
    public void ReloadFromSettings_KeepsTheSharedSettingsInstance()
    {
        // app 与 SettingsViewModel 必须共享同一个 Settings 对象 ——
        // 否则 UI 改的端口/token 跟 MCP server 实际用的不是一份(Ruling 12)。
        var shared = new Settings { Language = "zh-CN" };
        var repo = new FakeSettingsRepository(new Settings { Language = "en-US" });
        var vm = new SettingsViewModel(repo, HttpProxyConfig.Disabled, new PythonInterpreterValidator(), shared);

        vm.ReloadFromSettings();

        // VM 的写必须落到 app 那份共享实例上。
        vm.Language = "ja-JP";

        Assert.Equal("ja-JP", shared.Language);
    }

    // —— 替身 ————————————————————————————————————————————————————————

    /// <summary>假的 <see cref="SettingsRepository"/>(只改「磁盘上有什么」)。</summary>
    private sealed class FakeSettingsRepository : SettingsRepository
    {
        private readonly Settings _disk;

        public FakeSettingsRepository(Settings disk)
            : base(Path.Combine(Path.GetTempPath(), $"mcp-t12-fake-{Guid.NewGuid():N}.inf"))
        {
            _disk = disk;
        }

        public override (Settings Settings, string? RawJson) LoadWithRawJson() => (_disk, null);
    }

    /// <summary>假主题服务(不碰 WPF 资源字典)。</summary>
    private sealed class FakeThemeService : IThemeService
    {
        public ThemeMode Current { get; private set; } = ThemeMode.Light;

        public event EventHandler<ThemeMode>? ThemeChanging;

        public event EventHandler<ThemeMode>? Applied;

        public void Apply(ThemeMode mode)
        {
            Current = mode;
            ThemeChanging?.Invoke(this, mode);
            Applied?.Invoke(this, mode);
        }
    }

    /// <summary>假建环境端口。</summary>
    private sealed class FakeEnvCreator : IEnvCreator
    {
        public Task<Environment> CreateAsync(
            string name,
            TemplateConfig templateConfig,
            string? pythonExe,
            int? port,
            string? notes,
            CancellationToken ct)
            => Task.FromResult(new Environment { Id = "fake-env", Name = name });
    }

    /// <summary>假启停端口。</summary>
    private sealed class FakeEnvLauncher : IEnvLauncher
    {
        public Task StartAsync(Environment env, CancellationToken ct) => Task.CompletedTask;

        public Task StopAsync(Environment env, int timeoutSeconds, CancellationToken ct) => Task.CompletedTask;

        public string LogFilePath(string envName, string envId) => $"logs/{envName}-{envId}.log";
    }

    /// <summary>假删环境端口。</summary>
    private sealed class FakeEnvDeleter : IEnvDeleter
    {
        public Task DeleteAsync(Environment env, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>假批量更新端口。</summary>
    private sealed class FakeBulkUpdater : IBulkUpdater
    {
        public Task<BulkUpdateSummary> StartAsync(
            IReadOnlyList<BulkUpdateJob> jobs,
            CancellationToken ct = default,
            IProgress<string>? log = null)
            => Task.FromResult(new BulkUpdateSummary(0, 0, 0, 0, new List<BulkUpdateRow>()));
    }

    /// <summary>假模型下载端口。</summary>
    private sealed class FakeModelDownloader : IModelDownloader
    {
        public Task<ModelDownloadOutcome> DownloadAsync(
            ModelVersionEntry version,
            string modelsDir,
            ModelKind? kindOverride,
            CancellationToken ct)
            => Task.FromResult(new ModelDownloadOutcome(true, null, null, 0));
    }
}

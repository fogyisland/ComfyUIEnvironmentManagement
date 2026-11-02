using System;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Adapters;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Microsoft.Extensions.DependencyInjection;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-03) T12:MCP DI 容器里要注册的 <b>app 侧实例</b>快照。
///
/// <para><b>为什么要有这个类型</b>:MCP 的 DI 容器建在 <see cref="McpServerHost"/>
/// 内部(通过 <c>configureServices</c> 接缝),而 app 的服务图建在
/// <c>App.OnStartup</c> 里 —— 两者不在同一个作用域。
/// 本类把「要进 MCP 容器的 app 实例」显式列出来,让
/// <see cref="McpServiceRegistration.Register"/> 只做一件事:<b>把这些实例原样注册进去</b>,
/// 不让容器自己去 new(容器自建 ⇒ 独立状态 ⇒ 「preview 读 A 库、execute 写 B 库」的幽灵 bug)。</para>
///
/// <para>🔴 <b>红线</b>:本类里列的每一个 app 实例都必须是<b>app 自己那份</b>,
/// 不是容器 new 出来的副本。</para>
/// </summary>
public sealed class McpAppServices
{
    /// <summary>共享的 <see cref="Models.Settings"/> 实例(AI 改的设置要能被 app 看见)。</summary>
    public required Settings Settings { get; init; }

    /// <summary>app 的 <see cref="SettingsRepository"/>(MCP 侧落盘走它)。</summary>
    public required SettingsRepository SettingsRepository { get; init; }

    /// <summary>app 的环境仓库(跟 UI 同一份 SQLite)。</summary>
    public required IEnvironmentRepository EnvironmentRepository { get; init; }

    /// <summary>app 的节点仓库(跟 UI 同一份 SQLite)。</summary>
    public required INodeRepository NodeRepository { get; init; }

    /// <summary>app 的节点操作 service(有状态:diff 弹窗委托等)。</summary>
    public required NodeOperations NodeOperations { get; init; }

    /// <summary>app 的依赖安装 service。</summary>
    public required RequirementsInstaller RequirementsInstaller { get; init; }

    /// <summary>app 的依赖卸载 service。</summary>
    public required RequirementsUninstaller RequirementsUninstaller { get; init; }

    /// <summary>app 的基础环境安装 service。</summary>
    public required BaseEnvInstaller BaseEnvInstaller { get; init; }

    /// <summary>app 的基础环境 profile loader(构造参数非 DI 可解析 ⇒ 必须注册实例)。</summary>
    public required BaseEnvProfileLoader BaseEnvProfileLoader { get; init; }

    /// <summary>app 的模型市场聚合 service。</summary>
    public required ModelMarketplaceService ModelMarketplaceService { get; init; }

    /// <summary>app 的工作流市场聚合 service。</summary>
    public required WorkflowMarketplaceService WorkflowMarketplaceService { get; init; }

    /// <summary>app 的 catalog 仓库(共享同一份 catalog-cache)。</summary>
    public required CatalogRepository CatalogRepository { get; init; }

    /// <summary>app 的系统信息采集器(构造参数非 DI 可解析 ⇒ 必须注册实例)。</summary>
    public required SystemInfoCollector SystemInfoCollector { get; init; }

    /// <summary>app 的仪表盘聚合 service。</summary>
    public required IDashboardService DashboardService { get; init; }

    /// <summary>app 的全局搜索 service。</summary>
    public required IGlobalSearchService GlobalSearchService { get; init; }

    /// <summary>app 的主题 service(改了主题要真的作用到 UI)。</summary>
    public required IThemeService ThemeService { get; init; }

    /// <summary>app 的日志器。</summary>
    public required AppLogger Logger { get; init; }

    /// <summary>项目根目录(注册成标量 <see cref="string"/>,给 <c>EnvLifecycleTools</c> 用)。</summary>
    public required string ProjectRoot { get; init; }

    /// <summary>git 可执行文件路径(<b>不能为空</b> —— <c>EnvComponentReportBuilder</c> 会抛)。</summary>
    public required string GitExe { get; init; }

    /// <summary>app 版本号(给 <c>EnvComponentReportBuilder</c> 写进报告)。</summary>
    public required string AppVersion { get; init; }

    /// <summary>建环境端口(只暴露窄接口,<b>绝不</b>把 <c>EnvCreatorService</c> 本体给容器)。</summary>
    public required IEnvCreator EnvCreator { get; init; }

    /// <summary>启停环境端口(只暴露窄接口,<b>绝不</b>把 <c>ProcessLauncher</c> 本体给容器)。</summary>
    public required IEnvLauncher EnvLauncher { get; init; }

    /// <summary>删环境端口(只暴露窄接口)。</summary>
    public required IEnvDeleter EnvDeleter { get; init; }

    /// <summary>批量更新端口(只暴露窄接口)。</summary>
    public required IBulkUpdater BulkUpdater { get; init; }

    /// <summary>模型下载端口(只暴露窄接口;它背后是 T12 自己 new 的短命 ModelDownloader)。</summary>
    public required IModelDownloader ModelDownloader { get; init; }

    /// <summary>
    /// 🔴 app 的下载队列实例(跟 UI 同一份)。
    /// 它的 <c>Dispose()</c> 会取消所有在飞的下载 ⇒ 必须是 app 那一份,不能是容器 new 的。
    /// </summary>
    public required DownloadsQueueService DownloadsQueueService { get; init; }
}

/// <summary>
/// v1.0.0.x (2026-11-03) T12:MCP DI 容器的注册表。
///
/// <para><b>为什么单独一个类</b>:MCP 的容器建在 <see cref="McpServerHost"/> 内部
/// (<c>configureServices</c> 接缝),不在 <c>App.OnStartup</c> 的作用域里。
/// 把注册逻辑抽出来有两个好处:
/// <list type="number">
/// <item><description>生产装配与单元测试走<b>同一段代码</b> —— 单测能验证
/// 「每个 tool 的构造函数依赖都能从容器解析」,而这正是装配错时才会炸的地方;</description></item>
/// <item><description>注册清单一眼可见,便于 review(每条注册都能回答「这是 app 的哪一份?」)。</description></item>
/// </list></para>
///
/// <para>🔴 <b>三条铁律</b>(T12 红线):
/// <list type="number">
/// <item><description><see cref="McpConfirmStore"/> 必须 <b>singleton</b> ——
/// 否则 preview 签的票 execute 看不到 ⇒ 破坏性操作永远执行不了;</description></item>
/// <item><description><see cref="DownloadsQueueService"/> 必须是 <b>app 那一份</b>;</description></item>
/// <item><description><c>ProcessLauncher</c> <b>绝不能</b>进容器(它的 Dispose 会杀掉在跑的 env 进程树)
/// —— 只暴露 <see cref="IEnvLauncher"/> 窄端口。</description></item>
/// </list></para>
/// </summary>
public static class McpServiceRegistration
{
    /// <summary>
    /// 把 app 的服务实例注册进 MCP 的 DI 容器。
    /// </summary>
    /// <param name="services">MCP host 的 <see cref="IServiceCollection"/>(由 host 在启动时交出)。</param>
    /// <param name="app">app 侧的实例快照。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    public static void Register(IServiceCollection services, McpAppServices app)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(app);

        // —— 1. app 已有的实例:同一实例复用(UI 改了什么,MCP 立刻看得见)——
        services.AddSingleton(app.Settings);
        services.AddSingleton(app.SettingsRepository);
        services.AddSingleton<IEnvironmentRepository>(app.EnvironmentRepository);
        services.AddSingleton<INodeRepository>(app.NodeRepository);
        services.AddSingleton(app.NodeOperations);
        services.AddSingleton(app.RequirementsInstaller);
        services.AddSingleton(app.RequirementsUninstaller);
        services.AddSingleton(app.BaseEnvInstaller);
        services.AddSingleton(app.BaseEnvProfileLoader);
        services.AddSingleton(app.ModelMarketplaceService);
        services.AddSingleton(app.WorkflowMarketplaceService);
        services.AddSingleton(app.CatalogRepository);
        services.AddSingleton(app.SystemInfoCollector);
        services.AddSingleton(app.Logger);
        services.AddSingleton<IThemeService>(app.ThemeService);
        services.AddSingleton<IDashboardService>(app.DashboardService);
        services.AddSingleton<IGlobalSearchService>(app.GlobalSearchService);

        // —— 2. 窄端口:容器里只有端口,没有 service 本体 ——
        //    (ProcessLauncher / EnvCreatorService 等本体绝不能进容器)
        services.AddSingleton(app.EnvCreator);
        services.AddSingleton(app.EnvLauncher);
        services.AddSingleton(app.EnvDeleter);
        services.AddSingleton(app.BulkUpdater);
        services.AddSingleton(app.ModelDownloader);

        // —— 3. 🔴 下载队列:app 的同一实例(Ruling 27)——
        //    注:以「实例」方式注册的常量服务**不会**被容器 Dispose
        //    (容器只 Dispose 自己 new 出来的对象)⇒ MCP host 停掉时
        //    不会顺手 cancel app 的在飞下载。
        services.AddSingleton(app.DownloadsQueueService);
        services.AddSingleton<IDownloadsEnqueuer>(sp =>
            new DownloadsEnqueuerAdapter(sp.GetRequiredService<DownloadsQueueService>()));

        // —— 4. 组件报告 builder(无状态,自己 new 一份;gitExe 不能为空)——
        services.AddSingleton(new EnvComponentReportBuilder(
            app.BaseEnvProfileLoader,
            app.EnvironmentRepository,
            app.GitExe,
            app.AppVersion));

        // —— 5. 标量:projectRoot(注册成 string;EnvLifecycleTools 按 string 取)——
        services.AddSingleton(app.ProjectRoot);

        // —— 6. 🔴 confirm store 必须单例(Ruling 87)——
        //    preview 签的票要能被 execute 消费 ⇒ 两者必须拿到同一个 store。
        services.AddSingleton<McpConfirmStore>();
    }
}

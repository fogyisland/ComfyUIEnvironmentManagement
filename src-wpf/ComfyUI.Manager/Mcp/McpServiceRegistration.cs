using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp.Resources;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Adapters;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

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
/// <para>🔴 <b>事实澄清</b>(T12 fix round 1 Fix 6,依据 .NET 8 实测):对<b>未注册的具体类型</b>,
/// <c>ActivatorUtilities</c> 是<b>直接抛异常</b>
/// (<c>InvalidOperationException: Unable to resolve service for type 'X' while attempting to
/// activate 'Y'.</c>),<b>不会</b>递归构造出一个独立副本。
/// ⇒ 「每个依赖都必须显式注册」的理由是「<b>不注册就直接抛、启动失败</b>」,
/// 而**不是**「不注册会被悄悄造一份副本」—— 结论不变,理由更正。
/// (上面「容器自建 ⇒ 独立状态」说的是另一码事:<b>已注册</b>的服务类型,
/// 容器按自己的注册去 new 实现类,那份实例与 app 手里的不是同一个对象。)</para>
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

        // —— 7. spec §7.6 的 6 个 MCP Resource ——
        //    由 SDK 扫描 [McpServerResource] 方法;实例由容器构造,依赖复用上面注册的
        //    app 同一份实例(不是副本)。必须在 FindMissingToolDependencies 之前注册。
        services.AddSingleton<ManagerResources>();

        // —— 8. 🔴 启动期依赖自检(Ruling 32)——
        //    DI 是**惰性**解析的 ⇒ 漏注册**不会**在启动时报错,
        //    而是「AI 第一次调那个 tool 时」才炸 —— 对 MCP server 这种
        //    「故障发生在另一个进程里、用户毫无察觉」的场景是刚需。
        //    ⇒ 在这里把「漏注册」提前到「启动就报(只 warn,不阻断启动)」。
        foreach (var missing in FindMissingToolDependencies(services))
        {
            app.Logger.Warn(
                McpServerHost.LogSubsystem,
                $"MCP 启动自检:tool 的构造依赖未注册(该 tool 首次被调用时会失败):{missing}");
        }
    }

    /// <summary>
    /// 启动期依赖自检 —— 找出「tool 类的构造函数依赖没被注册」的情况。
    ///
    /// <para><b>为什么需要</b>(Ruling 32):<c>McpToolFactory.CreateInstance</c> 用
    /// <c>ctx =&gt; ActivatorUtilities.CreateInstance&lt;TTool&gt;(ctx.Services)</c>
    /// ⇒ tool 实例是**每次调用时**才从容器造的 ⇒ 漏注册在**启动期完全看不出来**,
    /// 只有等 AI 真去调那个 tool 时才抛 <c>InvalidOperationException</c>。
    /// 对 MCP server 那种「用户在 UI 上什么都看不到」的故障场景是刚需。</para>
    ///
    /// <para><b>判定规则</b>(刻意保守 —— 只报「肯定缺」的,不报「可能缺」的):
    /// <list type="number">
    /// <item><description>tool 类从 <see cref="McpToolRegistry.CreateAll"/> 的
    /// <c>AIFunction.UnderlyingMethod.DeclaringType</c> 反推 ⇒ <b>不需要</b>维护
    /// 一份「tool 类清单」⇒ 以后加了新 tool 类不会漏检。</description></item>
    /// <item><description>构造函数参数<b>有默认值</b> ⇒ 容器取不到时 DI 会回落到默认值
    /// ⇒ 不算缺失(如 <c>SettingsTools</c> 的 <c>Dispatcher?</c>)。</description></item>
    /// <item><description>参数类型<b>没有</b>出现在注册表里 ⇒ 算缺失。
    /// <para>🔴 依据(T12 fix round 1 Fix 6):<c>ActivatorUtilities</c> 解析一个<b>未注册</b>的
    /// 具体类型依赖时是<b>直接抛</b>
    /// <c>InvalidOperationException: Unable to resolve service for type 'X' while attempting to
    /// activate 'Y'.</c> ⇒ 它<b>不会</b>递归构造出一个独立副本。
    /// ⇒ 所以「未注册 ⇒ 缺失」这条规则与容器的真实行为<b>完全一致</b>(不会误报),
    /// 也正因为如此,**绝不能**指望容器兜底。</para></description></item>
    /// <item><description>一个类有多个构造函数时,只要<b>存在一个</b>能全部满足的就算 OK。
    /// <para>🔴 这与 <c>ActivatorUtilities</c> 的真实行为<b>不完全一致</b>
    /// (T12 fix round 1 Fix 3 + T12 fix round 2 复测,.NET 8 / DI 8.0.0 实测):
    /// 容器先筛出「<b>所有参数都能被容器满足</b>(或该参数带默认值)」的构造函数,
    /// 再在其中取<b>参数个数最多</b>的那一档;
    /// 若那一档<b>有 ≥2 个</b> ⇒ <b>直接抛</b>
    /// <c>InvalidOperationException: Multiple constructors for type 'X' were found with length N.</c>
    /// (N = 该档的参数个数);若那一档<b>只有 1 个</b> ⇒ 容器就用它,<b>不抛</b>。</para>
    /// <para>⚠️ 由此可知:<b>决定抛不抛的是「容器能不能唯一确定要调哪个 ctor」</b>,
    /// <b>既不是</b>「参数个数相同」<b>也不是</b>「参数类型是否相同」——
    /// 🔴 C# 层面<b>根本无法表达</b>「两个 public ctor 的参数类型完全相同」
    /// (编译期 <c>CS0111</c>:已定义具有相同参数类型的成员);
    /// 而<b>参数类型完全相同(只是顺序不同)的两个 ctor,实测照样抛</b>。
    /// ⇒ 「等长 + <b>都能</b>被满足」且该等长就是最大可满足长度 ⇒ 抛;
    /// 「等长 + <b>只有一个</b>能被满足」⇒ 容器挑那唯一可满足的 ⇒ <b>不抛</b>;
    /// 「参数个数不同」⇒ 挑「可满足且参数最多」的那个 ⇒ <b>不抛</b>。</para>
    /// <para>⇒ 在「等长多 ctor <b>且都能被满足</b>」这一形态下,本自检的判定与容器行为<b>不一致</b>:
    /// 容器启动时会炸,自检却报「不缺」⇒ 这是一处<b>已知的保守化</b>
    /// (宁可少报,也不误报「启动会失败」)。当前所有 tool 类都<b>恰好 1 个</b> public 构造函数
    /// ⇒ 该分歧不会发生 ⇒ <b>不改判定逻辑</b>(改逻辑只增风险、零收益)。</para></description></item>
    /// </list></para>
    /// </summary>
    /// <param name="services">已经完成全部注册的 <see cref="IServiceCollection"/>。</param>
    /// <returns>缺失依赖的描述列表(空 = 全部可解析)。</returns>
    public static IReadOnlyList<string> FindMissingToolDependencies(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var registered = new HashSet<Type>(services.Select(d => d.ServiceType));
        var missing = new List<string>();

        foreach (var tool in McpToolRegistry.CreateAll())
        {
            var toolType = GetToolType(tool);
            if (toolType is null)
            {
                // 拿不到 target 类型(理论上不会发生)⇒ 跳过,不去误报。
                continue;
            }

            missing.AddRange(FindMissingDependenciesForToolType(toolType, registered));
        }

        return missing;
    }

    /// <summary>
    /// 单个 tool 类型的依赖判定 —— 从 <see cref="FindMissingToolDependencies"/> 里
    /// <b>原样抽出</b>(判定逻辑逐字未变,只是把「一个类型」的判定拆成可单测的单元)。
    /// <para>抽出来的唯一目的:让单测能直接喂一个「有多个 public 构造函数」的**假 tool 类**
    /// 进来,验证 XML 注释里写明的那条<b>已知保守化</b>(自检的判定与容器行为不一致)。
    /// 之前判定逻辑内联在 <see cref="FindMissingToolDependencies"/> 的循环体里,
    /// 而 tool 类型是从只读的 <see cref="McpToolRegistry.CreateAll"/> 反推出来的
    /// ⇒ 外部**无法**注入假 tool 类 ⇒ 没有这个接缝就没法写那条测试。</para>
    /// </summary>
    /// <param name="toolType">待判定的 tool 类。</param>
    /// <param name="registered">容器里已注册的服务类型集合。</param>
    /// <returns>该类型缺失依赖的描述列表(空 = 该类型可解析)。</returns>
    internal static IReadOnlyList<string> FindMissingDependenciesForToolType(
        Type toolType,
        HashSet<Type> registered)
    {
        var missing = new List<string>();

        var constructors = toolType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        if (constructors.Length == 0)
        {
            return missing;
        }

        // 逐个构造函数算「缺哪些」;存在一个完全不缺的 ⇒ 这个类型没问题。
        var perConstructor = constructors
            .Select(ctor => FindMissingParameters(ctor, registered))
            .ToList();

        if (perConstructor.Any(missingParams => missingParams.Count == 0))
        {
            return missing;
        }

        // 所有构造函数都缺 ⇒ 报最「轻」的那个(缺的项最少)——
        // 这样信息量最大、误报最少。
        var best = perConstructor.OrderBy(m => m.Count).First();
        foreach (var item in best)
        {
            missing.Add($"{toolType.Name}:{item}");
        }

        return missing;
    }

    /// <summary>
    /// 从一个 tool 描述符反推出它承载的 tool 类。
    /// <para>⚠️ <c>McpServerTool.ProtocolTool</c> 是**协议层**的 <c>Tool</c> 类型(不含方法信息);
    /// 方法信息在实现类(SDK 内部)的 <c>AIFunction</c> 属性上,而那个实现类是
    /// <c>internal</c> ⇒ 只能用反射取。</para>
    /// </summary>
    private static Type? GetToolType(McpServerTool tool)
    {
        var aiFunction = ExtractAIFunction(tool);
        return aiFunction?.UnderlyingMethod?.DeclaringType;
    }

    /// <summary>
    /// 从 tool 描述符的实现类里反射出 <see cref="AIFunction"/>。
    /// <para>⚠️ SDK 的实现类(<c>AIFunctionMcpServerTool</c>)是 <c>internal</c> ⇒ 只能反射;
    /// 万一将来 SDK 改了实现形态 ⇒ 返回 null(自检静默跳过,而不是把 app 启动带崩)。</para>
    /// </summary>
    private static AIFunction? ExtractAIFunction(McpServerTool tool)
    {
        var property = tool.GetType().GetProperty(
            "AIFunction",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        return property?.GetValue(tool) as AIFunction;
    }

    /// <summary>算出某个构造函数里「既没注册、又没有默认值」的参数。</summary>
    private static IReadOnlyList<string> FindMissingParameters(
        ConstructorInfo constructor,
        HashSet<Type> registered)
    {
        var missing = new List<string>();
        foreach (var parameter in constructor.GetParameters())
        {
            // 可选参数 ⇒ DI 取不到时回落到默认值 ⇒ 不算缺失。
            if (parameter.HasDefaultValue)
            {
                continue;
            }

            if (registered.Contains(parameter.ParameterType))
            {
                continue;
            }

            missing.Add($"{parameter.ParameterType.Name} {parameter.Name}");
        }

        return missing;
    }
}

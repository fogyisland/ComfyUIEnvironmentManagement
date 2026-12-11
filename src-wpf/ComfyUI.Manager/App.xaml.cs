using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Adapters;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Services.ModelSources;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using FirstRun = ComfyUI.Manager.Services.FirstRun;

namespace ComfyUI.Manager;

public partial class App : Application
{
    private MainViewModel? _mainVm;
    private ProcessLauncher? _launcher;
    // v0.6.5.22: 卸载 service(BED reset + requirements pip uninstall)。
    // 在 OnStartup 构造后传给 MainViewModel,跟 BaseEnvInstaller / RequirementsInstaller
    // 同一份 _logger;测试可注入自己 derived 类的实例。
    private BaseEnvUninstaller? _baseEnvUninstaller;
    private RequirementsUninstaller? _requirementsUninstaller;
    // v0.6.14 T6: 退出清理 service —— 用户点 X 关闭主窗口时,graceful 停掉所有
    // running env 并把 SQLite status 翻成 stopped。构造后传给 MainViewModel,
    // MainWindow.OnClosing 在 settings 检查之前调它。
    private EnvExitCleanupService? _envExitCleanup;
    // v0.6.8: Splash 画面引用 — OnStartup 立即 Show,MainWindow 加载好后
    // NotifyMainWindowReady 触发 fade;FadeCompleted 由 Window self-close raise。
    private SplashWindow? _splash;
    private SplashViewModel? _splashVm;
    // v0.6.15: 进程级 rate limit 单例 —— 所有 stage 的 IsBlocked/MarkBlocked
    // 共享。生命周期 = 进程生命周期;无需 dispose, GC 兜底。传给 MainViewModel
    // → CatalogRefreshService / GitHubVersionService / GitHubCatalogMetadataService。
    // RateLimitBannerViewModel 共享此 state 显示历史 banner 状态。
    // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):CatalogViewModel 已删,
    // 但 service 仍依赖,本字段保留。
    private IRateLimitState? _rateLimitState;
    // v1.0.0.x (2026-11-03) T12:MCP server 生命周期控制面 ——
    // 持有的是 **adapter**(不是 host):T11 把 host 包进了 internal 的 IMcpServerHostHandle,
    // 只有 adapter 暴露 DisposeAsync()/StartAsync()/RestartAsync();
    // 字段用具体类型(不是 IMcpServerControl)⇒ OnExit 里能调到 DisposeAsync。
    private McpServerControlAdapter? _mcpControl;
    // v1.0.0.x (2026-11-03) T12:app 级 logger 引用 ——
    // OnExit 里要写「MCP 停止失败」的日志,而 logger 是 OnStartup 的局部变量 ⇒ 提到字段。
    private AppLogger? _logger;

    /// <summary>
    /// v0.6.5.21:挂在静态以便 MainWindow.OnClosing 写回(G7)— 无主项目别的地方
    /// 需要直接读 svc,从 ctor 注入到 MainViewModel 已足够。
    /// </summary>
    public static UiPreferencesService? UiPreferencesService { get; private set; }

    /// <summary>
    /// v0.6.9 T9:MainWindow 订阅 ThemeChanging 触发 cross-fade overlay — 暴露
    /// instance property(G7)让 MainWindow.OnLoaded 拿到,而不是再走 DI 链路。
    /// OnStartup 中构造后即赋值,MainWindow OnLoaded 时一定可用。
    /// </summary>
    public IThemeService? ThemeService { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // v1.0.0.x hotfix (2026-08-27):全局异常 hook 写 startup_errors.log —
        // WPF 默认 DispatcherUnhandledException handler swallow 异常并 Shutdown(),
        // 后续 MainWindow 构造 LoadComponent 抛"Application 正在关闭" 掩盖真正 root cause。
        // 把两类 unhandled exception 都写日志,排查 production 启动 crash。
        var startupLogPath = Path.Combine(
            AppContext.BaseDirectory, "startup_errors.log");
        DispatcherUnhandledException += (s, args) =>
        {
            var ex = args.Exception;
            var msg = $"[DispatcherUnhandled {DateTime.Now:O}] {ex}\n";
            try { File.AppendAllText(startupLogPath, msg); } catch { }
            System.Diagnostics.Debug.WriteLine(msg);

            // v1.0.0.x (2026-09-22):DataBindEngine 抛的 binding 异常(read-only TwoWay、
            // missing source 等)默认会让 WPF swallow + Shutdown — 把整个 app kill 掉。
            // 这类 exception 来自单个 binding 表达式,swallow 后 UI 仍能继续运行
            // (问题 binding 显示 fallback 值)。其它真 fatal 异常仍让 WPF 默认行为终止。
            // WPF binding engine 没有专门的 BindingExpressionException 类型 — 用 stack
            // 顶层是否来自 MS.Internal.Data 命名空间判断。
            var isBindingEngineError =
                ex is System.InvalidOperationException
                && !string.IsNullOrEmpty(ex.StackTrace)
                && ex.StackTrace.Contains("MS.Internal.Data", StringComparison.Ordinal);
            if (isBindingEngineError)
            {
                args.Handled = true;
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            var msg = $"[Unhandled {DateTime.Now:O}] {ex}\n";
            try { File.AppendAllText(startupLogPath, msg); } catch { }
        };

        // v1.0.0:语言文件在 languages/<culture>/<resources>.dll(顶层目录结构重构后),
        // 不再跟 MSBuild 默认 layout 一样放在 <exeDir>/<culture>/。注册一个
        // AssemblyResolve 钩子把 satellite resource assembly 重定向到 languages/ 下。
        // 必须在任何 ResourceManager.GetString 之前 hook,否则首次读资源就 fallback
        // 到 default culture 然后再也找不到对应 zh-CN strings。
        AppDomain.CurrentDomain.AssemblyResolve += ResolveSatelliteAssemblyFromLanguagesDir;

        // v0.6.8: Splash 立即显示 — 必须先于所有服务初始化,保证用户 0ms 看到
        // (G1)。失败静默,不阻断程序启动(G6 错误处理)。
        try
        {
            _splashVm = new SplashViewModel(
                title: "ComfyUI Multiplatform Manager",
                tagline: "智能管理 ComfyUI 环境、节点、依赖",
                version: AppVersionInfo.Current);
            _splash = new SplashWindow(_splashVm);
            _splash.Show();
            // v0.6.11+ dashboard/splash polish:Stage 1 Init 完成(splash 已上屏)。
            // 此时 _logger 还没构造(logger 需要 projectRoot,在下面才算出),
            // 所以 4 个 stage report 都不写日志 — splash 进度纯 UI 反馈。
            _splashVm.ReportStageProgress(Stage.Init, 100);
        }
        catch (Exception ex)
        {
            _splash = null;
            _splashVm = null;
            // Splash 创建失败极端罕见(XAML 错 / VM ctor 错),此时 _logger
            // 还没建,直接 Debug 输出 — 失败后无 splash 直接走主流程。
            System.Diagnostics.Debug.WriteLine($"splash failed: {ex.Message}");
        }

        // v1.0.0.x bug fix:Path.GetDirectoryName(Environment.ProcessPath) 在 dev 模式
        // 直接 launch bin/Debug/net8.0-windows/ComfyUI.Manager.exe 时,把 projectRoot 算成
        // bin/Debug/net8.0-windows/ — 结果 <projectRoot>/config/ 和 <projectRoot>/.manager/
        // 被错误地写到 bin 输出目录里,污染每个 dev build(每次 build 重新清空 user data)。
        // 修法:从 exe 所在目录向上 walk 找真项目根(marker = src-wpf/ 子目录),只在上方有
        // src-wpf/ 时才走 walk-up 路径;否则(release publish)fallback 回到原行为 —
        // publish 出来的 .exe 旁边没有 src-wpf/,直接以 exe dir 作 root 是 release 的预期。
        var projectRoot = ResolveDevProjectRoot(System.Environment.ProcessPath);

        // M5.2: WPF 完全独立 —— 不启动任何 Python control service。
        // 直连 SQLite + 直 Process.Start ComfyUI + 直调 git。
        // venv 检查只在 EnvCreatorService 创建 env 时做(那时 python.exe
        // 路径用户已指定),启动时拦着太烦。

        // v0.6.16: 所有持久化数据从 %APPDATA%/ComfyUI-Manager/ 搬到 <projectRoot>/.manager/。
        // LocalDataPaths 构造时自动 .CreateDirectory(.manager) — 即使迁移失败,
        // 新路径也能保证存在。
        var localPaths = new LocalDataPaths(projectRoot);

        // v0.6.16 hotfix: 迁移必须在 SettingsRepository.Load() **之前** 跑 ——
        // 否则 Load() 读到空 .manager/settings.json → 回退到 defaults → in-memory settings
        // 是 defaults,后续第一次 Save 覆盖 .manager/settings.json → 即使迁移后来真把旧文件
        // 复制过来了,也被默认 settings 盖回去。Bug 现象:用户原本设的 theme / GitHub token /
        // python 路径等全丢。
        new LocalDataMigrationService(localPaths, logger: null).RunIfNeeded();

        // v1.0.0.x (2026-09-05):并行启动 + wizard 列出自动生成的文件 ——
        // 用户原话"启动 wizard 的同时也可以启用 main window 而不是先后顺序"
        // + "启动的时候默认生成 setting.inf 文件,只是在 wizard 会列出自动生成的文件,
        // 然后如果有更改则将变更的内容再次诙谐到 setting.inf 文件中"。
        // 新设计:
        //   1. settings.Load (空 → default,容错)
        //   2. Apply 把 default 升级(seed 路径、转相对)+ Save 写 settings.inf
        //   3. MarkComplete 写 firstrun.inf(标记首启动完成)
        //   4. new MainWindow + main.Show() (CenterScreen,后台)
        //   5. IsFirstRun true → wizard.Show() (modeless,后台 main 仍可见)
        //      wizard 显示已 Apply 的 default settings,user 可改 → Finish 写回
        //      若 user Cancel → settings 保留 Apply 默认,程序直接用
        //   6. (不论 wizard 是否走完)main.Activate() 抢焦点
        // 用户体验:
        //   - 首启动:看到 Splash → main 自动 Show(背景)+ wizard 弹(前景,默认填好)
        //   - 不改 wizard 默认:点 Cancel 即可,程序直接用 Apply 后的 settings
        //   - 改 wizard:点 Finish,Finish 写回 settings.inf(MainViewModel 重读刷新 in-memory)
        //   - 二次启动:wizard 不弹(已 IsFirstRun=false),main 直接 Show
        //
        // Step 1: settings load
        var settingsRepo = new SettingsRepository(localPaths);
        var (settings, rawJson) = settingsRepo.LoadWithRawJson();
        LocalizationService.Apply(settings.Language);

        // v0.6.7.1 + v0.6.12: 在 logger / launcher 构造前先 Load settings —
        // logger 读 LogDirectory(决定 Logs 父目录),launcher 读 startupTimeoutSeconds / locale / models。
        // SettingsDefaults.Apply 还在 launcher 构造之后,但 Apply 只动 path 类字段,
        // 不会改 ComfyUiStartupTimeoutSeconds,所以顺序安全。
        // v0.6.16: db path 也走 LocalDataPaths 注入 —— state.db 落 <projectRoot>/.manager/。
        // v1.0.0.x T45:state.db factory (default SchemaKind.State) —— environments / scanned_nodes /
        // process_state / version_history / dep_records / nodelist_* 共 8 表。
        var dbFactory = new SqliteConnectionFactory(localPaths);
        // v1.0.0.x T45:model.db factory (SchemaKind.Model) —— local_model_files / local_model_overrides /
        // civitai_card_cache 共 3 表,本地模型纯缓存。
        var modelFactory = new SqliteConnectionFactory(localPaths, SchemaKind.Model);
        // v1.0.0 T3:legacy env rows get backfilled with current Settings.Templates["ComfyUI"]
        // snapshot (G6). Fallback to fresh defaults if user has no ComfyUI template entry.
        var envRepo = new EnvironmentRepository(dbFactory, () =>
            settings.Templates.TryGetValue("ComfyUI", out var t)
                ? t
                : TemplateConfigDefaults.ComfyUi(projectRoot));

        // v0.6.11+ dashboard/splash polish:Stage 2 LoadDatabase 完成。
        _splashVm?.ReportStageProgress(Stage.LoadDatabase, 100);

        // v0.6.12:Settings.LogDirectory 注入 — 计算 Logs 父目录(parent of Logs/)。
        // 非空 + 绝对 → 直接用;非空 + 相对 → 相对 projectRoot 解析;空 → 回退 projectRoot。
        var logsDir = !string.IsNullOrWhiteSpace(settings.LogDirectory)
            ? (Path.IsPathRooted(settings.LogDirectory)
                ? settings.LogDirectory
                : Path.Combine(projectRoot, settings.LogDirectory))
            : projectRoot;

        // v0.6.5.13: 集中日志 — 所有 subsystem 写到 projectRoot/Logs/YYYY-MM-DD.log
        // v0.6.12: AppLogger 接受 logsDir(parent of Logs/)— Settings.LogDirectory 决定。
        var logger = new AppLogger(projectRoot, logsDir);
        // v1.0.0.x (2026-11-03) T12:OnExit 里要用(app 级引用,见字段注释)。
        _logger = logger;
        // 启动时清理 >30 天的日志(用户原话:30 天保留)
        int cleaned = AppLogger.CleanupOlderThan(logsDir, 30);
        logger.Info("app-startup", $"App 启动 cleaned={cleaned} logsDir={logsDir}");

        // v1.0.0.x T45:state.db → model.db 一次性迁移(老 user 升级场景)。
        // 必须在 stateFactory/modelFactory 都构造完后调 —— stateFactory.Open 探表,
        // modelFactory.Open 自跑 InitModelSchema 建空表。
        // 任何异常 service 内部 try/catch 吞 + 写 warn log(用户决策:release 会清空,失败没关系)。
        // OnStartup 是 void,用 .GetAwaiter().GetResult() 阻塞等 —— 跟其他 startup
        // async 调用(EnvStartupStopper / EnvOrphanReaper / EnvDirectoryScanner)一致。
        new LocalDataMigrationService(localPaths, logger: logger)
            .MigrateModelTablesToSeparateDbAsync(dbFactory, modelFactory, logger)
            .GetAwaiter().GetResult();

        // v0.6.5.8: 启动 reconciliation — 把上次未装完的 "installing" 行翻成
        // "failed" + "上次未完成"。必须先于 MainViewModel.Load(),否则 UI 看到
        // ⏳ 装中 几秒后变 ❌ 闪烁。
        BaseEnvInstaller.ReconcileStaleOnStartup(envRepo);

        // v0.6.14 T7: 启动 reconcile stale-running envs — 处理上次 crash / hard-kill
        // 留下的脏状态(env.Status="running" 但进程已死)。只 reconcile 不 auto-start
        // (用户原话"启动的时候节点不自动启动")。同 BED reconcile: 先于 MainViewModel
        // 构造,让 MVM 第一次 Load() 看到 clean 状态。
        new EnvStartupReconciler(envRepo, logger).ReconcileStaleRunning();

        // v0.6.15: 进程级 rate limit 单例 (无依赖,纯 in-memory lock dict)。
        var rateLimitState = new RateLimitState();
        _rateLimitState = rateLimitState;

        var nodeRepo = new NodeRepository(dbFactory);
        var processStateRepo = new ProcessStateRepository(dbFactory);

        // v0.6.9 T2:Apply stored theme BEFORE MainWindow.Show,避免先 Dark(默认)再切 Light 闪屏。
        // 必须早于 _mainVm 构造(MainViewModel 接收 IThemeService 引用),且 Application.Current.Resources
        // 此时已合并 Theme.xaml + Palette.Dark.xaml(slot 默认 Dark;Settings 存 "light" 时需 Apply)。
        var themeService = new ThemeService(Application.Current.Resources, logger);
        themeService.Apply(SettingsViewModel.ParseThemeMode(settings.ThemeMode));
        // v0.6.9 T9:暴露给 MainWindow 订阅 ThemeChanging。首次 Apply 时 resolved 跟 Current 都是 Dark
        // (ThemeService 内部 default),所以 ThemeChanging 不会被 fire — 避免启动期无意义 fade。
        ThemeService = themeService;

        // v0.6.11+ dashboard/splash polish:Stage 3 LoadTheme 完成。
        _splashVm?.ReportStageProgress(Stage.LoadTheme, 100);

        _launcher = new ProcessLauncher(
            projectRoot, dbFactory, envRepo, processStateRepo, logger,
            settings.ComfyUiStartupTimeoutSeconds,
            settings.ComfyUiLocale,
            settings.DefaultModelsDirectory,
            linker: null,
            logsDir: logsDir,  // v0.6.12: 末参 Settings.LogDirectory (Logs parent) or projectRoot fallback
            startupErrorDetector: new NodeStartupErrorDetector(),  // v0.6.15.7: 5s grace 后扫描 stdout/stderr 找加载失败的 custom node
            nodeRepo: nodeRepo);  // v0.6.15.7: 写 ScanMeta["load_error"] 让 env-detail 看到红 badge

        // v0.6.17.2: 启动时主动停掉所有 running + 进程活着的 env — 跟
        // EnvExitCleanupService(graceful 退出)对称。用户原话"环境管理之前应该
        // 中止运行环境,然后开启不会自动启动,需要手动启动才可以"。先于
        // MainViewModel.Load() 让 UI 看到 clean slate(否则会先显示 running
        // 几秒后才变 stopped 闪烁)。Launcher 已构造所以可调 StopEnvAsync。
        // 顺序:EnvStartupReconciler 先标 stale → 本服务再停活着的(分工不重叠)。
        try
        {
            var stopper = new EnvStartupStopper(envRepo, _launcher, logger);
            stopper.StopRunningOnStartupAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // v1.0.0.x:失败只 warn 不阻断(用户运行期还能手动停 env)。
            logger?.Warn("app-startup", $"EnvStartupStopper 失败,继续启动: {ex.Message}");
        }

        // v1.0.0.x: 启动期 port-based orphan 清理 — 用户原话"界面开启后,检查环境,
        // 如果配置的环境端口与我们系统端口一致,就检查是不是当前目录启动的服务,
        // 如果是则关闭环境"。EnvStartupStopper 走 DB 状态(env.Status="running");
        // 本服务走 port→pid→cwd,兜底 DB 没记录但进程仍监听 port 的孤儿(典型:
        // 上次 app crash / hard-kill / 断电,进程没被本 app graceful 关闭)。
        // 顺序:EnvStartupStopper 先(便宜,无 Win32 调用)→ EnvOrphanReaper 后
        // (走 iphlpapi + ntdll,慢一些)。
        try
        {
            var reaper = new EnvOrphanReaper(envRepo, _launcher, logger);
            reaper.ReapOrphansAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            logger?.Warn("app-startup", $"EnvOrphanReaper 失败,继续启动: {ex.Message}");
        }

        // 首次启动:把 path 类字段默认填为相对子目录名 + 迁移旧的绝对路径。
        // 1) 空字段 → 默认子目录名(相对)
        // 2) 已经在 projectRoot 下的绝对路径 → 转相对(跨机器/跨盘符时
        //    settings.json 不需重新生成)
        // 3) 用户故意选的别处绝对路径 → 保留
        // v1.0.0.x (2026-09-05):提前缓存 IsFirstRun ——
        // 用户原话"启动 wizard 的同时也可以启用 main window 而不是先后顺序"
        // + "启动的时候默认生成 setting.inf 文件,只是在 wizard 会列出自动生成的文件"。
        // wizard 显示时(main 已 Show 后)需要知道"首启动",但 MarkComplete 已写 firstrun.inf → IsFirstRun 变 false。
        // 必须在 MarkComplete **前**缓存 isFirstRun。
        var isFirstRun = FirstRun.FirstRunDetector.IsFirstRun(projectRoot);
        SettingsDefaults.Apply(settings, projectRoot, rawJson);
        settingsRepo.Save(settings);
        // v1.0.0.x (2026-09-05):首启动 Apply + Save,firstrun.inf 等 wizard Finish 才写 ——
        // 用户原话"第一次执行 wizard 中途退出不算第一次执行,这个写入的步骤需要在完成之后"。
        // 之前 OnStartup line 284 立即 MarkComplete,wizard Cancel 后 firstrun.inf 已存在,
        // 二次启动 IsFirstRun false → 不弹 wizard。但 Cancel = 没完成 → 应再弹。
        // 现在:Apply + Save 写 settings.inf(用户原话"启动的时候默认生成 setting.inf"),
        // MarkComplete 移到 wizard Completed event handler — wizard Finish 才写 firstrun.inf,
        // Cancel 不写(等价没完成)。

        // v1.0.0.x (2026-09-05):完全移除启动期路径错位检测 + PathMigrationConfirmDialog ——
        // 用户原话"去掉目录比对不存在并建议功能"。
// 原 #594 设计:用户搬动程序文件夹 → settings 绝对路径失效 → 弹 dialog 让用户确认。
// 实际:probe 误报多(wizard 没写 Settings.Templates → fallback hardcode 6 built-in kinds → 5 missing),
// dialog ShowInTaskbar=False + z-order 在 Splash/wizard 后 → 用户看不见 → MainWindow 不显示。
// 完全删掉,启动更快更简单。Settings 路径失效的用户可在 SettingsViewModel 手动改。
        //
        // (如果将来需要恢复,把 probe 放在一个明确的 wizard step 或 Settings UI 里,而不是
        // 启动期弹 modal dialog 阻断主流程。)

        // v1.0.0.x:启动时扫 EnvsDir

        // v1.0.0.x:启动时扫 EnvsDir — 用户上次改了 EnvsDir 之后,新目录里的
        // env 子目录(带 .cmgr-env.json marker)自动 upsert 到 SQLite。先于
        // MainViewModel 构造,让 MVM 第一次 Load() 看到最新 env 列表。
        // Settings.EnvsDir 是相对路径,跟 EnvCreatorService 一样锚到 projectRoot。
        var envsDirFull = string.IsNullOrWhiteSpace(settings.EnvsDir)
            ? null
            : Path.Combine(projectRoot, settings.EnvsDir);
        var scannerReport = new EnvDirectoryScanner(envRepo).ScanAsync(envsDirFull ?? "")
            .GetAwaiter().GetResult();
        if (scannerReport.Inserted > 0 || scannerReport.Updated > 0 || scannerReport.Errors.Count > 0)
        {
            logger.Info("app-startup",
                $"EnvDirectoryScanner: inserted={scannerReport.Inserted} updated={scannerReport.Updated} skipped={scannerReport.Skipped} errors={scannerReport.Errors.Count}");
        }

        // v0.6.5.9: 首次启动预创建本地节点目录,失败静默(用户运行期 DownloadAsync 还会再兜底 CreateDirectory)。
        // v1.0.0.x:settings.LocalNodeDirectory 经 SettingsDefaults.Apply → ResolveAsAbsolute
        // 已是**绝对路径**。原来这里 Path.Combine(projectRoot, 绝对路径) 是错的语义
        // (rooted 第二参会整段替换第一参,等于把 projectRoot 丢弃),而且值未 seed 时
        // CreateDirectory("") 会抛 ArgumentException。改成:直接用,空值跳过。
        if (!string.IsNullOrWhiteSpace(settings.LocalNodeDirectory))
        {
            try
            {
                Directory.CreateDirectory(settings.LocalNodeDirectory);
            }
            catch
            {
                // 权限/盘满/路径非法 → 静默,运行时再 CreateDirectory 兜底
            }
        }

        // v1.0.0.x: git exe 解析用统一入口 ResolveGitExe(projectRoot, settingsGitExe) ——
        // 处理 settings.GitExe 为绝对路径(原样)、相对路径(拼 projectRoot)、空(探测 bin/git-portable → PATH)。
        var gitExe = ResolveGitExe(projectRoot, settings.GitExe);
        // 共享同一份 HttpProxyConfig,SettingsViewModel 改它会立即影响下一次 git 调用 / HTTP 拉取。
        var gitProxy = HttpProxyConfig.From(settings);
        var gitRunner = new GitRunner(gitExe, gitProxy);
        // v0.6.7.5: 节点安装前的 pip diff check — NodeInstallDiffService 跑 pip list JSON,
        // 由 NodeOperations.InstallAsync 在 clone 前调。先于 nodeOps 构造,因为 ctor 要拿。
        var diffService = new NodeInstallDiffService(
            (exe, args, timeout, ct) => RunProcessForDiffAsync(exe, args, timeout, ct),
            logger);
        var nodeOps = new NodeOperations(gitRunner, envRepo, nodeRepo, settings, diffService, logger: logger);
        // v0.6.15:LocalNodeService + LocalNodeCopyInstaller 由 MainViewModel.ShowLocalNodes()
        // 懒构造(避免 App 启动期同步拉 GitHub repo)。
        // v0.6.15.4: 网关代理走 HttpProxyConfig.Built HttpClient.BuildHttpClient test seam。
        var http = BuildHttpClient(gitProxy);
        // v0.6.22+:per-source HttpClient builder — 传给 MainViewModel → ModelSourceFactory,
        // 让每个 source 拿自己的 HttpClient(per-source proxy toggle 在此生效)。
        // 共享 singleton `http` 仍给 ModelDownloader / metadata / GitHub API 复用 — 单一 client 60s
        // timeout + 共享 User-Agent header 是这些共享场景的好处。Factory 内部 source 自己拿
        // client 时也用同一个 builder → 同样的 User-Agent/Accept 头,避免被 CivitAI/HF
        // Cloudflare 反爬当作 bot 拦截(用户 2026-08-20 报告:开启代理后搜索 "face" 返回 HTML
        // 而非 JSON,加 User-Agent + Accept 后 .NET HttpClient 表现跟 curl 一致)。
        // v0.6.13-B: GitHub API 要求 User-Agent header,否则 403 — 现已统一在 BuildHttpClient 注入。
        Func<HttpProxyConfig?, HttpClient> httpBuilder = BuildHttpClient;
        var catalogFetcher = new CatalogFetcher(http, settings.CatalogCacheTtlMinutes, logger);
        var catalogCacheStore = new CatalogCacheStore();
        var catalogRepo = new CatalogRepository(catalogCacheStore);
        var githubVersionService = new GitHubVersionService(http);
        var nodeVersionRepo = new NodeVersionRepository(catalogCacheStore);
        // v0.6.13-B: GitHub metadata 抓取 service(2-round polling) +
        // v0.6.16: MetadataCache(24h TTL, <projectRoot>/.manager/catalog_metadata_cache.json)。
        // 复用共享 http + CatalogRefreshService 内部 settings.FetchCatalogMetadata 开关 gate。
        var metadataCache = new MetadataCache(localPaths);
        var metadataService = new GitHubCatalogMetadataService(http, metadataCache, settings, logger);
        // v0.6.14: HTTP conditional-request 缓存(ETag / Last-Modified per source URL)。
        // 跟 catalog_cache 同一个 DB 文件 —— 表由 CatalogCacheStore.Open() 建(T3)。
        var catalogHttpCacheStore = new CatalogHttpCacheStore(catalogCacheStore.DbPath, logger);
        var catalogRefreshService = new CatalogRefreshService(
            catalogFetcher, catalogRepo, settings, githubVersionService, nodeVersionRepo, logger,
            metadataService,                            // v0.6.13-B: 7th param
            httpCacheStore: catalogHttpCacheStore);     // v0.6.14: 8th param
        var bulkOrchestrator = new BulkUpdateOrchestrator(
            projectRoot, gitExe, envRepo, nodeRepo, gitProxy, logger);
        var baseEnvInstaller = new BaseEnvInstaller(envRepo, logger, settings);
        // v0.6.5.x hotfix:Env 删除跑腿 service(stop running + 删目录 + 删 SQLite 行)。
        // 复用 envRepo 跟 _launcher,跟 EnvironmentListView 共一份。
        var envDeleter = new EnvDeleterService(envRepo, _launcher);
        // v0.6.5.12 + v0.6.11+: 装依赖 helper(过滤 torch 行 + 写 filtered + 跑 pip)。
        // 抽出 helper 给 RequirementsInstaller(ComfyUI 依赖)和 ComfyUIManagerInstaller
        // (ComfyUI-Manager 自己的依赖)两边复用,避免 30 行过滤逻辑复制。
        // v0.6.11++:注入 lazy mirror 解析器 → 每次 InstallAsync 调用时重新求值,
        // Settings 改值后下次 pip 调用立即生效(G3)。
        var reqFileInstaller = new RequirementsFileInstaller(
            resolveIndexUrl: () => PipMirrorResolver.ResolveIndexUrl(settings));
        // v0.6.11+ T2: ComfyUI Manager 装/卸 service(env-list toggle 按钮 + 装依赖末尾自动装)。
        // 复用 reqFileInstaller 跑 Manager 自己的 requirements.txt;git 走共享的 gitExe + GitRunner。
        var comfyUiManagerInstaller = new ComfyUIManagerInstaller(reqFileInstaller, gitExe, gitProxy, logger);
        // v1.0.0.x #577:env 行末位「安装本地常用」按钮 — 批量 copy Settings.LocalNodesDirectory
        // 子目录到 env/custom_nodes/ + pip install -r requirements.txt(过滤 torch 行)。不走网络,
        // 完全本地。复用 reqFileInstaller 跑 pip。
        var localNodeBulkInstaller = new LocalNodeBulkInstaller(settings, reqFileInstaller, logger);
        // v1.0.0.x #589:env → localnodes/ 反向 sync — 把 ComfyUI-Manager 装的节点补到
        // 本地源目录,保证 LocalNodeBulkInstaller 下次重装能恢复这些节点(连同 requirements)。
        var localNodeSyncService = new LocalNodeSyncService(settings, logger);
        // v1.0.0.x (2026-09-05) feat/nodelist-directory:NodeListScanner 共享 service 实例
        var nodeListScanner = new NodeListScanner(nodeRepo, githubVersionService, logger);
        // v1.0.0.x (2026-09-05) feat/nodelist-directory:NodeRepoQueryService
        var nodeRepoQuery = new NodeRepoQueryService(http);
        // v1.0.0.x (2026-09-05) feat/nodelist-redesign:NodelistRepository + Downloader + Ingestor
        var nodelistRepo = new NodelistRepository(dbFactory);
        var nodelistDownloader = new NodelistDownloader(http);
        var nodelistIngestor = new NodelistIngestor(nodelistRepo, nodeRepoQuery, logger);

        // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43c):启动期 nodelist 目录预创建 + 5s 后
        // fire-and-forget 下载 default custom-node-list.json。用户原话"默认当前需要有nodelist 目录,
        // 不然下载会出问题" + "我们的文件是在这里,而不是 nodelist\ json 文件" ——
        // 即 seed json 直接在 nodelist 根下,不嵌 nodeslist 子目录(跟 staging 发布版根目录对齐)。
        //
        // 设计:
        // 1. Directory.CreateDirectory 是同步 IO 但 <10ms(Mkdir syscall),不阻塞启动。
        // 2. 下载 5s 延迟 — 给 Splash/Wizard 让位,避免 HTTP 请求跟 UI 抢占网络/线程池资源。
        //    用户首屏已可见后再下;若此时用户已关 app,下载自然 cancel。
        // 3. fire-and-forget Task.Run — 不阻塞 OnStartup 返回。下载/写文件失败 logger.warn,
        //    不影响后续 BG job(1h 后重试)或 sidebar 手动「⬇ 重新下载」按钮(用户主动重试)。
        // 4. 只下载不入库:启动期 SQLite nodelist_source_config 还没写(host/token 用户没设),
        //    NodelistIngestor 跑不出详情;真正的入库走 BG job(配 token 后)或 sidebar 手动按钮。
        var nodelistSeedDir = Path.Combine(projectRoot, "nodelist");
        try
        {
            Directory.CreateDirectory(nodelistSeedDir);
        }
        catch
        {
            // 静默 — 用户运行期 sidebar 手动「⬇ 重新下载」按钮会再 CreateDirectory 兜底。
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                var dl = await nodelistDownloader.DownloadDefaultAsync(nodelistSeedDir);
                logger.Info("app-startup",
                    $"Nodelist 启动期 seed 完成: {dl.FilePath} ({dl.SizeBytes / 1024} KB, {dl.Elapsed.TotalSeconds:F1}s)");
            }
            catch (Exception ex)
            {
                logger.Warn("app-startup", $"Nodelist 启动期 seed 失败(忽略,后续 BG job / sidebar 可重试): {ex.Message}");
            }
        });
        // v1.0.0.x (2026-09-15) feat/nodelist-source-config:host/token SSoT
        var nodelistSourceConfigRepo = new NodelistSourceConfigRepository(dbFactory);
        // v1.0.0.x (2026-09-05) feat/nodelist-directory:后台 Job ——
        // 用户原话"每天启动一次,启动时间在启动程序后一个小时走这个流程,
        // 而且走的是后台执行,不要阻塞前台进程"。
        var nodelistBackgroundJob = new NodelistBackgroundJob(
            nodelistDownloader, nodelistIngestor, nodelistSourceConfigRepo, settings, logger);
        // 启动后 1 小时首次跑,之后每隔 24 小时跑一次(用户原话"每天")
        nodelistBackgroundJob.Start(
            initialDelay: TimeSpan.FromHours(1),
            period: TimeSpan.FromHours(24));
        // v1.0.0 T11: 通用 template source updater — per-repo-URL, 给
        // TemplateManagementViewModel(ShowTemplateManagement)的每张模板卡
        // "更新源码" 按钮使用。构造时传 gitExe + gitProxy + logger(不是 gitRunner),
        // service 内部自己 new GitRunner(gitExe, gitProxy)。
        var templateSourceUpdater = new TemplateSourceUpdater(
            gitExe: gitExe, gitProxy: gitProxy, logger: logger,
            basePath: settings.SystemTemplateLibraryDir);   // v1.0.0.x: 锚定到 system_template_library_dir
        // v0.6.11++:常用节点自动装 service(env-create 末尾 + 装依赖末尾触发)。
        // 走注入的 git clone func(包 GitRunner.RunAsync)— 测试可换 fake func。
        // 共享 reqExe + GitRunner,先于 EnvCreatorService / RequirementsInstaller 构造。
        // v1.0.0.x: EnvCreatorService 不再自动跑常用节点(由 env 行按钮触发),但仍
        // 需要构造实例供 RequirementsInstaller 内部使用 + 测试 fake。
        var commonNodeInstaller = new CommonNodeInstaller(
            settings,
            (id, args) => gitRunner.RunAsync(".", args).ContinueWith(t =>
            {
                if (t.IsFaulted || t.Result.ExitCode != 0)
                    return NodeOperationResult.Fail(
                        t.IsFaulted ? t.Exception?.GetBaseException().Message ?? "git 异常"
                                    : $"git exit={t.Result.ExitCode}; stderr={t.Result.Stderr.Trim()}");
                return NodeOperationResult.Ok("cloned");
            }),
            logger);
        var envCreator = new EnvCreatorService(
            dbFactory, new VenvCreator(), new JunctionLinker(), settings, projectRoot,
            // v1.0.0.x:env-create step 6.6 — seed wheel 包(v1.0.0.x 加,fix Forge
            // pre-flight CLIP install `bdist_wheel` missing)。默认实现跟 step 6.5
            // pip upgrade 平行,EnvCreatorServiceTests 注入 fake 测试。
            pipInstallWheelAsync: EnvCreatorService.RunPipInstallWheelAsync);
        // v1.0.0.x:Forge 「装依赖」pre-flight 走 ForgePreFlightInstaller
        // (镜像 lllyasviel/stable-diffusion-webui-forge modules/launch_utils.py
        // 启动期 4 步: clip + open_clip zip + requirements_versions.txt + git
        // clone 3 repos — assets / huggingface_guess / BLIP)。共享 gitExe +
        // gitProxy,跟 comfyUiManagerInstaller 一致。A1111 模板已下线(Stability-AI
        // 仓库已从 github 移除)。
        var forgePreFlightInstaller = new ForgePreFlightInstaller(logger, gitProxy, gitExe);
        // v1.0.0.x:Forge 「安装基础环境」installer — 镜像 launch_utils.py:prepare_environment()
        // 全套 0-5(0=torch2.4.0/torchvision0.19.0/torchaudio2.4.0 + 1-2=clip/open_clip +
        // 3=requirements_versions.txt + 4-5=3 个 repos)。由 forgePreFlightInstaller 跑 1-5
        // (env 已装过 BED 的「装依赖」按钮),ForgeBaseEnvInstaller 跑 0-5 全套(新 env-create
        // 后第一次「安装基础环境」直接走这里 — 跳过 BaseEnvProfilePickerDialog + BaseEnvProgressDialog,
        // 改 inline panel,用户原话 2026-08-29:"forge 不会弹框 直接点击按照上面的方式来进行安装")。
        var forgeBaseEnvInstaller = new ForgeBaseEnvInstaller(logger, gitProxy, gitExe, forgePreFlightInstaller);
        var requirementsInstaller = new RequirementsInstaller(
            logger, reqFileInstaller, comfyUiManagerInstaller, commonNodeInstaller,
            forgePreFlightInstaller);
        // v0.6.5.22: 卸载 service(BED reset 跟 requirements pip uninstall)。
        // EnvListVM 行内"卸载基础环境" / "卸载依赖"按钮 + 互斥 mutex 用这两份。
        _baseEnvUninstaller = new BaseEnvUninstaller(logger);
        _requirementsUninstaller = new RequirementsUninstaller(logger);
        // v0.6.14 T6: 退出清理 service —— MainWindow.OnClosing 在 settings 检查之前
        // 调它(graceful 停 + status 翻 stopped);App.OnExit 仍然 force-kill 兜底。
        // 跟其他 service 共用同一份 _logger,ConfirmShutdown 默认弹 MessageBox。
        _envExitCleanup = new EnvExitCleanupService(envRepo, _launcher, logger);
        // v0.6.5.1: BaseEnvProfileLoader 运行时拉取真实 PyTorch stable 版本。
        // v0.6.16: cache 目录 = <projectRoot>/.manager (PyTorchVersionCache 直接在此存
        // pytorch_versions_cache.json);复用共享 http(15s 超时)。拉取失败静默回退。
        // v1.0.0.1 (settings-to-inf):加 configDir 参数 — 让 loader 优先读
        // config/base-env-profiles.inf(新格式),fallback 老 .manager/base_env_profiles.json。
        var profileLoader = new BaseEnvProfileLoader(
            projectRoot, localPaths.ConfigDirectory, localPaths.Directory, http);
        // v0.6.5.x: 系统状态 tab 数据收集器(进入 tab 时拉一次 OS/CPU/Mem/Disk/GPU/CUDA)
        var systemInfoCollector = new SystemInfoCollector(logger);
        // v0.6.5.21: UI 偏好持久化(<projectRoot>/config/ui-preferences.json)— Menu 的
        // Save/Load UI 偏好命令 + MainWindow Window 尺寸 / LastViewName 应用都靠它。
        var uiPreferencesService = new UiPreferencesService(localPaths, logger);
        // 挂到静态属性 → MainWindow.OnClosing 写回时(G7)用;App 进程内单例 OK。
        UiPreferencesService = uiPreferencesService;
        // 启动加载:先 LoadFromFile 再 instance MainWindow — MainWindow.OnSourceInitialized
        // 根据 _startupPrefs 应用位置 / 尺寸(G6:ApplyStartupPreferences 必须在 Show() 之前)。
        var uiPrefs = uiPreferencesService.LoadFromFile(uiPreferencesService.DefaultPath);
        // v1.0.0:Dashboard 「本地资源」3 个并行 task 需要 3 个聚合 service。
        // 这 3 个 service 也由 MainViewModel 懒构造给对应 sidebar 页面用(同份
        // settings/http/logger),Dashboard 注入自己的实例,功能上是 stateless
        // aggregator,重复构造无副作用。等后续 wiring 重构时再统一。
        var localNodeService = new LocalNodeService(
            settings, nodeRepo, envRepo, nodeOps, logger);
        var modelMarketplaceService = new ModelMarketplaceService(
            ModelSourceFactory.CreateAll(settings, httpBuilder, logger: logger),
            logger);
        // v1.0.0.x:CommunityJson / OpenArt 两个 source 的 endpoint 在 spec 阶段就是
        // TBD(设计文档 2026-08-12 §294-299 明写 "TBD (verified at impl time)"),
        // 实现里一直挂着 https://example.com/... 占位 URL ⇒ 每次 app 启动都打一次必 404
        // 的假请求(日志刷 [ERROR] workflow-community_json / workflow-openart)。
        // 修法:按 Settings 的 per-source 开关同步 IsEnabled,默认关闭这两个**未配置
        // 真实地址**的 source;CivitAi 走真实 API,默认开。用户将来拿到真实 endpoint
        // 后在设置页打开开关即可(构造时注入 url 也可)。
        var workflowMarketplaceService = new WorkflowMarketplaceService(
            new IWorkflowSource[]
            {
                new CommunityJsonSource(http, logger: logger)
                {
                    IsEnabled = settings.WorkflowSourceCommunityJsonEnabled
                        && !IsPlaceholderWorkflowUrl("https://example.com/community-workflows.json"),
                },
                new CivitAiSource(http, logger: logger)
                {
                    IsEnabled = settings.WorkflowSourceCivitAiEnabled,
                },
                new OpenArtSource(http, logger: logger)
                {
                    IsEnabled = settings.WorkflowSourceOpenArtEnabled
                        && !IsPlaceholderWorkflowUrl("https://example.com/openart-workflows.json"),
                },
            },
            logger: logger,
            httpClient: http);   // T3: share http with sources for JSON preview fetch
        // v0.6.9 T5:Dashboard 数据聚合 service(接 T4,4 个并行 task:
        // envRepo.ListAll / nodeRepo.CountAllAsync / AppLogger 最近 5 行 / GitHub latest release)。
        // 复用共享 http(15s 超时)+ envRepo/nodeRepo/logger(跟其他 service 同生命周期)。
        // v0.6.11+ T3:再挂 GitHubReleaseService(releases 全 list + 24h cache,
        // cache 走 LocalDataPaths 落 <projectRoot>/.manager/release_cache.json)
        // + ChangelogParser(读 AppContext.BaseDirectory/CHANGELOG.md,
        // 解析不出内容时回退 HardcodedFallback)。两者失败都只降级不阻断 dashboard。
        // v1.0.0:再加 3 个本地资源聚合 service(Dashboard 本地节点 / 模型市场 /
        // 工作流数)。任一抛异常 → 静默返 0,Dashboard 必须能加载。
        var dashboardService = new DashboardService(
            envRepo, nodeRepo, logger, http,
            new GitHubReleaseService(http, localPaths, logger),
            new ChangelogParser(),
            localNodeService: localNodeService,
            modelMarketplaceService: modelMarketplaceService,
            workflowMarketplaceService: workflowMarketplaceService);
        // v0.6.9 T7:全局搜索 service(跨 4 kind 索引:env / node / settings section / command)。
        // 复用 envRepo + nodeRepo;首次 OpenSpotlight 时 BuildAsync,后续键入仅走内存(G7)。
        var globalSearchService = new GlobalSearchService(envRepo, nodeRepo);

        // v0.6.19 T10: 工作流市场相关 service —— 复用共享 http(60s timeout,跟
        // catalog / dashboard 同一份);JunctionLinker 跟 envCreator 内部是独立实例
        // (WorkflowSymlinker 自己持有,不共用避免 lifetime 耦合)。
        // WorkflowFilesystemScanner:Settings.WorkflowsDirectory 扫描已下载 workflows。
        // WorkflowSymlinker:env-start 成功后 fire-and-forget 把每个 subfolder symlink
        // 到 <env.ComfyuiSource>/user/default/workflows/,失败 WARN 不抛。
        var workflowScanner = new WorkflowFilesystemScanner(logger: logger);
        var workflowSymlinker = new WorkflowSymlinker(
            settings, new JunctionLinker(), workflowScanner, logger: logger);

        // v0.6.20 T9: 模型市场 service —— 复用共享 http(60s timeout,跟 workflow / catalog
        // / dashboard 同一份 singleton)。JunctionLinker 跟 WorkflowSymlinker / envCreator
        // 都是独立实例(各自 lifetime,不耦合)。
        // CivitAiModelSource:full CivitAI Models API fetcher + pagination(nsfw=true 全部)。
        // HuggingFaceModelSource:v0.6.20 placeholder(stub),SearchAsync 永远返 empty,
        // 默认 IsEnabled=false → T4 aggregator 内部自动 skip。

        // ============================================================
        // v1.0.0.x (2026-11-03) T12:MCP server 装配(adapter 先于 MainViewModel 构造)
        // ============================================================
        // ⚠️ 顺序:adapter 必须**先于** _mainVm 构造 —— 它要一路注入到
        //    SettingsViewModel(用户在 Settings 页勾「启用 MCP」时能立刻启停)。
        //    但 host 的**真正启动**在 main.Show() 之后(见下)—— brief 的硬要求。
        //
        // ⚠️ 依赖顺序:ProcessLauncher(_launcher)已在 :255 构造 ⇒ tool 用得到它。
        var mcpLoggerSink = new AppLoggerSink(logger);
        _mcpControl = new McpServerControlAdapter(
            hostFactory: port => new McpServerHost(
                port,
                // 🔴 每次造 host 都**重新读** token —— 首次启用时生成的 token 必须被用上
                //    (工厂被调用 = host 被重建 = 那一刻的 token 才是对的)。
                settings.McpToken,
                mcpLoggerSink,
                // 🔴 工具集合只有一个来源:McpToolRegistry.CreateAll()。
                //    它内部已把 2 个健康探针合并进去;手工拼 List<McpServerTool> 会漏探针。
                McpToolRegistry.CreateAll(),
                // T1-T10 的 DI 接缝:app 的真实服务在这里进 MCP 容器。
                services => McpServiceRegistration.Register(services, BuildMcpAppServices())),
            portProvider: () => settings.McpPort,
            logger: mcpLoggerSink);

        // v1.0.0.x: 用户覆盖本地路径 repo factory
        _mainVm = new MainViewModel(
            dbFactory, _launcher, bulkOrchestrator, nodeOps, envCreator, envDeleter, settingsRepo, gitProxy,
            settings, catalogFetcher, catalogRefreshService, catalogCacheStore, githubVersionService,
            baseEnvInstaller,
            profileLoader, BuildPyTorchVersionDirectory(localPaths.Directory, http), localPaths.Directory, projectRoot,
            requirementsInstaller, systemInfoCollector, uiPreferencesService,
            _baseEnvUninstaller, _requirementsUninstaller,
            themeService, dashboardService, globalSearchService,
            // v0.6.10 T2:组件报告 + OpenBrowser 共享 Chrome 优先 fallback。
            new BrowserLauncher(),
            // v0.6.11+ T4:ComfyUI Manager toggle 安装器 — 传给 EnvListVM
            // ToggleComfyUiManagerCommand(显示 inline 状态面板)。
            comfyUiManagerInstaller,
            // v0.6.11+ SDD D1:AppLogger — 跟其他 service 共享同一份 logger,
            // RestartEnvAsync 在 env-not-found / EnvListVM-未构造时打 WARN。
            logger: logger,
            // v0.6.14 T6: 退出清理 service —— MainWindow.OnClosing 调它。
            envExitCleanup: _envExitCleanup,
            // v0.6.14 R1:EnvironmentRepository —— GetRunningEnvCount 走 COUNT(*)
            // 而不是全表 ListAll().Where().Count()。
            envRepo: envRepo,
            // v0.6.15: 进程级 rate limit 单例 —— MainViewModel 透传给
            // CatalogRefreshService / GitHubVersionService / GitHubCatalogMetadataService,
            // 触发 stage-skip + banner 状态共享。
            // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):CatalogViewModel
            // 已删,但 service 仍依赖此 state(RefreshAsync 路径),本参数保留。
            rateLimitState: rateLimitState,
            // v0.6.19 T10: 共享 HttpClient — ShowWorkflows 用它构造 3 个 IWorkflowSource
            // + WorkflowDownloader。同一份 60s timeout http,singleton 进程级。
            http: http,
            // v0.6.19 T10: WorkflowSymlinker — 传给 EnvironmentListViewModel 让
            // env-start 成功后 fire-and-forget sync 已下载 workflows 到 env。
            workflowSymlinker: workflowSymlinker,
            // v0.6.22+:per-source HttpClient builder — 传给 ModelSourceFactory 让每个 source
            // 拿自己的 HttpClient(per-source proxy toggle 在此生效)。同 BuildHttpClient 静态方法
            // 引用 — 复用同样的 handler 配置 + 60s timeout + Proxy=null/UseProxy=false fallback。
            httpBuilder: httpBuilder,
            // v1.0.0.x T11 + T15 + Console hotfix:通用 template source updater — 给
            // TemplateManagementViewModel(ShowTemplateManagement)的每张模板卡
            // "下载与更新" / "更新源码" 按钮使用。**Hotfix**:之前 App.xaml.cs 构造了
            // `templateSourceUpdater` 但漏传给 MainViewModel,_templateSourceUpdater 留 null,
            // 两个按钮静默 no-op(只剩 WARN log "skipped (updater 未注入)")。
            templateSourceUpdater: templateSourceUpdater,
            // v1.0.0.x #577:本地常用节点批量 installer — 传给 EnvironmentListViewModel
            // InstallLocalNodesCommand(显示 inline 状态面板)。复用 reqFileInstaller + logger。
            localNodeBulkInstaller: localNodeBulkInstaller,
            // v1.0.0.x #589:env → localnodes 反向 sync service — 传给 SettingsViewModel 的
            // SyncNodesFromEnvCommand(把 ComfyUI-Manager 装的节点一次性 copy 回本地源)。
            localNodeSyncService: localNodeSyncService,
            // v1.0.0.x:SettingsView「下载到本地节点目录」按钮依赖 — 透传到
            // SettingsViewModel.DownloadCommonNodesCommand(把 enabled common_nodes
            // git clone 到 settings.LocalNodesDirectory)。共享同一份 gitRunner +
            // gitProxy + logger,行为跟 RequirementsInstaller.AutoInstallCommonNodesAsync 一致。
            commonNodeInstaller: commonNodeInstaller,
            // v1.0.0.x (2026-09-05) feat/nodelist-directory
            nodeListScanner: nodeListScanner,
            // v1.0.0.x feat/nodelist-redesign:nodelist_pipeline 三件套(下载器+入库器+repo)。
            // 之前(T43)漏传,导致 MainViewModel._nodelistDownloader 留 null → ShowNodelistView
            // new NodelistViewModel 时 _downloader 是 null → 点「⬇ 重新下载」立刻 NRE
            // (await _downloader.DownloadDefaultAsync 解引用 null)。
            // 修法(T43e):把启动期已构造的实例传进来,MainViewModel ctor 不再用默认 null。
            nodelistRepo: nodelistRepo,
            nodelistDownloader: nodelistDownloader,
            nodelistIngestor: nodelistIngestor,
            // v1.0.0.x (2026-09-15) feat/nodelist-source-config:host/token SSoT
            // MainViewModel → ShowNodelistView 读 SQLite 拿 host/token
            nodelistSourceConfig: nodelistSourceConfigRepo,
            // v1.0.0.x (2026-11-03) T12:MCP server 窄控制面 ——
            // MainViewModel 只做转发:注入 SettingsViewModel(Settings 页的「启用 MCP」开关用)。
            mcpControl: _mcpControl);

        // v1.0.0.x (2026-09-17) T48:删 5 个 LocalModels factory setter 调用
        // (LocalModelOverridesRepository / CivitaiCardCacheRepository /
        // LocalModelFilesRepository / LocalModelOperations / StarredModelsRepository)——
        // 整个 chain 已删除,MainViewModel.ShowLocalModels 不再需要这些依赖。

        // ============================================================
        // v1.0.0.x (2026-11-03) T12:MCP 容器要用的 app 实例快照
        // ============================================================
        // ⚠️ 写成**局部函数**而不是方法 —— 它要捕获 OnStartup 的局部变量
        //    (settings / settingsRepo / envRepo / ... 这些都不在字段里)。
        // ⚠️ 只在 host 真正启动(host 构造 → configureServices)时才求值 ⇒
        //    那时 _mainVm 已构造 ⇒ DownloadsQueueService 拿得到同一份实例。
        // v1.0.0.x:两个 workflow source 的默认 URL 是 spec 阶段的 TBD 占位。
        // 这里集中判断,避免把 "example.com" 字面量散落在装配处。
        static bool IsPlaceholderWorkflowUrl(string url) =>
            string.IsNullOrWhiteSpace(url)
            || url.Contains("example.com", StringComparison.OrdinalIgnoreCase)
            || url.Contains("TBD", StringComparison.OrdinalIgnoreCase);

        McpAppServices BuildMcpAppServices()
        {
            var downloadsQueue = _mainVm?.DownloadsQueueService
                ?? throw new InvalidOperationException("MainViewModel 尚未构造,拿不到 DownloadsQueueService");
            return new McpAppServices
            {
                Settings = settings,
                SettingsRepository = settingsRepo,
                EnvironmentRepository = envRepo,
                NodeRepository = nodeRepo,
                NodeOperations = nodeOps,
                RequirementsInstaller = requirementsInstaller,
                RequirementsUninstaller = _requirementsUninstaller!,
                BaseEnvInstaller = baseEnvInstaller,
                BaseEnvProfileLoader = profileLoader,
                ModelMarketplaceService = modelMarketplaceService,
                WorkflowMarketplaceService = workflowMarketplaceService,
                CatalogRepository = catalogRepo,
                SystemInfoCollector = systemInfoCollector,
                DashboardService = dashboardService,
                GlobalSearchService = globalSearchService,
                ThemeService = themeService,
                Logger = logger,
                ProjectRoot = projectRoot,
                // gitExe 不能为空(EnvComponentReportBuilder 会抛 ArgumentException)——
                // 空则退化成 "git"(走 PATH 解析)。
                GitExe = string.IsNullOrWhiteSpace(gitExe) ? "git" : gitExe,
                AppVersion = typeof(App).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                // —— 窄端口:本体(ProcessLauncher 等)绝不进容器 ——
                EnvCreator = new EnvCreatorAdapter(envCreator),
                EnvLauncher = new ProcessLauncherEnvLauncher(_launcher!),
                EnvDeleter = new EnvDeleterAdapter(envDeleter),
                BulkUpdater = new BulkUpdateAdapter(bulkOrchestrator),
                // T12 自己持有一份短命 ModelDownloader:app 侧没有 ModelDownloader 单例
                // (MainViewModel 里有 5 处短命 new)⇒ MCP 侧自己 new。
                // ⚠️ 只把窄端口 IModelDownloader 注册进容器 ⇒ 容器不会 Dispose 它。
                // ⚠️ HttpClient 用**独立的 30min timeout**,不用 app 共享那个 `http`
                //    (它只有 60s timeout —— 见 App.xaml.cs:385 的 BuildHttpClient)。
                //    大模型下载动辄几 GB ⇒ 60s 必超时。
                //    ⇒ 与 app 的下载队列走同一个配方(MainViewModel.cs:612 的 downloadAsync)。
                ModelDownloader = new ModelDownloaderAdapter(
                    new ModelDownloader(
                        BuildModelDownloadHttpClient(settings),
                        logger,
                        settings.CivitAiApiToken)),
                // 🔴 app 的同一份下载队列(它的 Dispose 会取消所有在飞下载)。
                DownloadsQueueService = downloadsQueue,
            };
        }

        var main = new MainWindow { DataContext = _mainVm };
        main.ApplyStartupPreferences(uiPrefs);
        // v0.6.9.1 修复:Splash 先于 MainWindow Show,WPF 默认把第一个 Show 的窗口
        // 当作 MainWindow → Splash 3s 后 fade close → ShutdownMode=OnMainWindowClose 触发
        // → 应用直接退出。显式指 MainWindow=main 让 splash close 不影响应用生命周期。
        main.Show();
        Application.Current.MainWindow = main;
        // v1.0.0.x (2026-09-05):wizard 完成后切回 OnMainWindowClose ——
        // 用户给的设计思路:OnStartup 早期(OnExplicitShutdown 期间)弹 wizard 不会触发
        // Shutdown。main.Show + 设 MainWindow=main 后,切回 OnMainWindowClose:
        // 此时 main 已是 MainWindow,user 关 main → 自然 Shutdown(行为跟 OnMainWindowClose 一样,
        // user 体验没变)。wizard Close 不会再触发 Shutdown,因为它不是 MainWindow。
        Application.Current.ShutdownMode = ShutdownMode.OnMainWindowClose;
        // v1.0.0.x (2026-09-05):首次 wizard 完成后 MainWindow 没 focus,需要再点击才出现 ——
        // 用户原话"第一次设置完 wizard 不启动,要再次点击才启动"。
        // Root cause:首启动路径(wizard 完成 → splash close → main.Show()),wizard
        // Close() 后 dispatcher 还没把 focus 转回 main。Activate() 强制让 WPF 把焦点
        // 转移到 MainWindow,避免用户疑惑"程序没启动"。
        main.Activate();

        // ============================================================
        // v1.0.0.x (2026-11-03) T12:启动 MCP server
        // ============================================================
        // ⚠️ 必须在 main.Show() **之后**(brief §Step 3 的硬要求)+ ProcessLauncher 之后。
        // ⚠️ 必须在首启动 wizard **之前** —— 这样 wizard 还没 Finish 时 server 已经在跑,
        //    且启动路径生成的 token 已经**整份**落盘(settingsRepo.Save(settings))。
        //
        // 🔴 事实澄清(T12 fix round 1 Fix 2):wizard 的 Finish() **不用**这里的共享 settings 实例 ——
        //    它走的是 `new Models.Settings()`(全新对象)+ 整份 Save ⇒ MCP 三字段在 wizard 这条
        //    路径上**不会**被自动带上;恰恰相反,整份写回本来会把它们**抹成默认值**。
        //    现在由 FirstRunWizardViewModel.Finish()(T12 fix round 1 Fix 1)在 Save 之前
        //    **重新读盘**并把 McpEnabled / McpPort / McpToken 带回后再写 ⇒ 「先后顺序」
        //    已不再是 token 的唯一保障,但仍保持「先启 server、后弹 wizard」
        //    (用户在 wizard 开着的时候就能用 MCP 探针)。
        //
        // 🔴 红线 3:启动失败**不阻断** app 启动 —— 只 warn。
        // 🔴 token 绝不能进日志:只写「已生成」,不写值。
        try
        {
            if (settings.McpEnabled)
            {
                if (string.IsNullOrWhiteSpace(settings.McpToken))
                {
                    settings.McpToken = McpTokenGenerator.Generate();
                    // 🔴 红线 5:启动路径的落盘走**整份** Save(Settings)。
                    //    SaveMcpFields(窄落盘)是 Settings 页「立即保存」语义,不属于这里。
                    settingsRepo.Save(settings);
                    logger.Info(McpServerHost.LogSubsystem, "MCP bearer token 已生成并落盘(值不写日志)");
                }

                var mcpControl = _mcpControl;
                if (mcpControl is not null)
                {
                    // 在后台线程启动:① 不阻塞 UI ② 避免 await 链捕获 UI 的 SynchronizationContext
                    //    (UI 线程被占住时,捕获了 UI 上下文的 await 会永远等不到续体)。
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await mcpControl.StartAsync(CancellationToken.None).ConfigureAwait(false);
                            logger.Info(McpServerHost.LogSubsystem, $"MCP server 已启动:{mcpControl.BaseUrl}");
                        }
                        catch (Exception ex)
                        {
                            logger.Warn(McpServerHost.LogSubsystem,
                                $"MCP server 启动失败(app 照常运行):{ex.Message}");
                        }
                    });
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn(McpServerHost.LogSubsystem, $"MCP server 启动准备失败(app 照常运行):{ex.Message}");
        }

        // v1.0.0 sidebar.inf:首次启动写默认模板,后续按文件启用侧栏项。
        // 必须 Show() 之后 — FindName 要走 visual tree,构造期按钮还没 materialize。
        ApplySidebarInf(main);

        // v1.0.0.x (2026-09-05):首启动弹 wizard(modeless,后台 main 仍可见)——
        // 用户原话"启动 wizard 的同时也可以启用 main window 而不是先后顺序"
        // + "启动的时候默认生成 setting.inf 文件,只是在 wizard 会列出自动生成的文件,
        // 然后如果有更改则将变更的内容再次诙谐到 setting.inf 文件中"。
        // 实现:
        //   - 设置已经 Apply + Save 写完 settings.inf(上面 line 273-275)
        //   - MarkComplete 写 firstrun.inf(上面 line 280-285,标记首启动完成)
        //   - 这里用 isFirstRun(在 Apply 前缓存,line 272)— true 才弹 wizard
        //   - wizard ctor 读 settings(显示已 Apply 后的默认值)
        //   - user Cancel → 保留 Apply 默认 settings,程序直接用
        //   - user Finish → 写回 settings.inf(只改用户改的字段)
        //   - 二次启动:isFirstRun false(已有 firstrun.inf)→ 不弹 wizard
        if (isFirstRun)
        {
            // 首启动 MarkComplete 后,弹 wizard 让 user 确认/修改(后台 main 仍可见)
            if (_splash != null) { _splash.Topmost = false; }
            _splashVm?.StartFadeOut();

            var wizardVm = new ViewModels.FirstRunWizard.FirstRunWizardViewModel(
                localPaths.Directory, projectRoot, settingsRepo);
            var wizard = new Views.FirstRunWizard.FirstRunWizardWindow(wizardVm);
            // v1.0.0.x (2026-09-05):wizard Finish 后 reload + refresh ——
            // 用户原话"wizard 保存文件后,我们的系统应该 refresh 一遍,而不是整个进程退出"。
            // Finish 写完 settings 后,系统要感知变化(侧栏启用、Python path、Git path 等)。
            // _mainVm 持有 readonly _settings 引用,不能 in-place 改。
            // 最简方案:让 _mainVm 重新 load + 刷新自己。MainViewModel 暴露一个
            // ReloadSettingsAfterWizard() 方法,刷新 in-memory _settings + 子 VM。
            wizardVm.Completed += () =>
            {
                if (_mainVm is not null)
                {
                    _mainVm.ReloadSettingsAfterWizard();
                }
                // v1.0.0.x (2026-09-05):wizard Finish 才写 firstrun.inf ——
                // 用户原话"第一次执行 wizard 中途退出不算第一次执行,这个写入的步骤需要在完成之后"。
                // 之前 OnStartup line 284 立即 MarkComplete,wizard Cancel 后 firstrun.inf 已存在
                // → 二次启动 IsFirstRun false → 不弹 wizard。但 Cancel = 没完成,应再弹。
                // 现在:只有 Completed event (Finish() 触发) 才 MarkComplete,Cancel 不写。
                // Cancelled event 不写 → 二次启动 IsFirstRun true → 再弹 wizard。
                FirstRun.FirstRunDetector.MarkComplete(projectRoot);
            };
            wizardVm.Cancelled += () =>
            {
                // v1.0.0.x (2026-09-05):wizard Cancel 不写 firstrun.inf ——
                // user 中途关闭 wizard = 没完成,二次启动 IsFirstRun 仍 true → 再次弹 wizard。
                // (实际上不需要做啥 — firstrun.inf 没 MarkComplete,IsFirstRun 保持 true,
                // 写 firstrun.inf 之前是 wizard.Completed 路径才触发的。这里只是注释
                // 表达设计意图:explicit Cancelled handler 即便空也保留,未来可能要加
                // "是否清空 Apply 默认 settings?"的确认 dialog 等扩展。)
            };
            // 用 Show() (modeless) 不是 ShowDialog() — 跟 main 并存,user 可自由切。
            // v1.0.0.x (2026-09-05) bug fix:不设 MainWindow = wizard ——
            // 之前 line 637 设了 MainWindow = wizard,wizard Close 时 ShutdownMode=OnMainWindowClose
            // 触发 Shutdown → 整个进程退出。**main 一直保持 MainWindow**,wizard 关闭不影响
            // app 生命周期。
            wizard.Show();
            // v1.0.0.x (2026-09-05):不要 wizard.Activate() ——
            // 用户原话"wizard 点击完成之后程序有一次退出了,文件的内容已经保存了,
            // wizard 窗口需要退出 但是主程序不应该退出"。
            // Activate() 会触发 WPF 内部把 Application.Current.MainWindow 改成 wizard。
            // 即使我们之后用 line 681 显式设回 main,wizard.Close() 时
            // ShutdownMode=OnMainWindowClose 检查 MainWindow,wizard 是刚关掉的
            // 那个 → 触发 Shutdown。
            // 改为:不 Activate(用 Topmost=True 抢 z-order,FocusManager 仍能让 wizard
            // 接收键盘输入),让 main 始终是 MainWindow。
            // XAML Topmost=True 让 wizard 在前 + main.Activate() 让 main 在 z-order
            // 仍合法(虽然 Topmost wizard 在更前)。wizard 关闭时 MainWindow 仍 main,
            // 不触发 Shutdown。
            // (在 wizard Show 之前显式设 MainWindow=main,避免 Show 之后 wpf 自动改)

            // 显式设回 main — 必须在 wizard.Show 之前,避免 wpf 自动把 MainWindow
            // 改成 wizard
            Application.Current.MainWindow = main;
            wizard.Show();
            main.Activate();
        }

        // v0.6.16: --auto-refresh-catalog CLI flag — 启动后后台触发 catalog 刷新
        // (含 GitHub metadata enrichment 如果 settings.FetchCatalogMetadata=true)。
        // fire-and-forget,不阻塞 UI;异常由 CatalogRefreshService 内部处理 + AppLogger。
        if (Array.IndexOf(e.Args, "--auto-refresh-catalog") >= 0 && _mainVm is not null)
        {
            logger?.Info("app-startup", "--auto-refresh-catalog: 触发后台 catalog 刷新");
            _ = _mainVm.RefreshCatalogAsync();
        }

        // v0.6.11+ dashboard/splash polish:Stage 4 Ready(MainWindow 已 Show)。
        // 必须在 NotifyMainWindowReady() 之前 — 后者启动 fade 计时,fade 完
        // VM 就 _disposed,late report 会被静默丢掉。
        _splashVm?.ReportStageProgress(Stage.Ready, 100);

        // v0.6.8: MainWindow 显示后通知 splash VM 启动最少 3s 计时 + fade
        _splashVm?.NotifyMainWindowReady();
    }

    /// <summary>
    /// v1.0.0 sidebar.inf:加载 + 应用到 MainWindow 9 个 RadioButton。
    /// 文件路径 <c>&lt;exeDir&gt;/config/sidebar.inf</c>(发布 seed,跟 ui-preferences.json 同目录)。
    /// 文件不存在 → 静默,所有按钮默认启用。
    /// </summary>
    private static void ApplySidebarInf(MainWindow main)
    {
        var filePath = Path.Combine(
            AppContext.BaseDirectory,
            "config",
            "sidebar.inf");

        var init = ManagerSidebarConfig.Initialize(filePath);
        if (!init.FileExists)
        {
            Debug.WriteLine($"[sidebar.inf] seed 文件缺失 path={filePath},所有按钮默认启用");
        }

        // FindName 需走 visual tree,要求 MainWindow 已 Show + Loaded。
        // 10 个 RadioButton 命名见 MainWindow.xaml(Gear 等其他按钮不动)。
        ApplyButton(main, "DashboardButton", MainSection.Dashboard);
        ApplyButton(main, "EnvironmentsButton", MainSection.Environments);
        // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):CatalogButton → NodelistButton,
        // MainSection.Catalog → MainSection.Nodelist(enum 值跟 MainWindow.xaml RadioButton x:Name
        // 同步)。
        ApplyButton(main, "NodelistButton", MainSection.Nodelist);
        ApplyButton(main, "WorkflowsButton", MainSection.Workflows);
        ApplyButton(main, "TemplatesButton", MainSection.Templates);
        ApplyButton(main, "ModelsButton", MainSection.Models);
        ApplyButton(main, "LocalNodesButton", MainSection.LocalNodes);
        ApplyButton(main, "BulkUpdateButton", MainSection.BulkUpdate);
        ApplyButton(main, "SettingsButton", MainSection.Settings);
        ApplyButton(main, "SystemStatusButton", MainSection.SystemStatus);

        static void ApplyButton(MainWindow w, string name, MainSection section)
        {
            var btn = w.FindName(name) as System.Windows.Controls.RadioButton;
            if (btn is null) return; // XAML 改名/漏配 → 静默 skip
            btn.IsEnabled = ManagerSidebarConfig.IsEnabled(section);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        base.OnExit(e);
        // v1.0.0.x (2026-11-03) T12:先停 MCP server(释放端口 + 断掉在跑的 tool 调用),
        // 再 kill env 进程。
        // ⚠️ MCP 跟随 **app** 生命周期(不是窗口):graceful 退出在
        //    MainWindow.TryHandleExitCleanup,app 真退出时这条 OnExit 是最后一道闸。
        try
        {
            var mcpControl = _mcpControl;
            if (mcpControl is not null)
            {
                // ⚠️ 必须在**没有 SynchronizationContext 的线程**上等 ——
                //    适配器内部的 await 链会捕获当前上下文;UI 线程此刻被阻塞着 ⇒ 死锁。
                //    加 5s 超时兜底，避免 Kestrel 长连接卡住进程退出。
                var stopTask = Task.Run(async () => await mcpControl.DisposeAsync().ConfigureAwait(false));
                if (!stopTask.Wait(TimeSpan.FromSeconds(5)))
                {
                    _logger?.Warn(McpServerHost.LogSubsystem, "MCP server 停止超过 5s，强制继续退出");
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn(McpServerHost.LogSubsystem, $"MCP server 停止失败:{ex.Message}");
        }
        // kill all env processes we started + 停止下载队列后台循环
        try { _mainVm?.DownloadsQueueService.Dispose(); } catch { }
        try { _launcher?.Dispose(); } catch { }
    }

    /// <summary>
    /// v1.0.0:目录结构重构 — satellite resource assembly 路径从默认
    /// <c>&lt;exeDir&gt;/&lt;culture&gt;/&lt;resources&gt;.dll</c> 重定向到
    /// <c>&lt;exeDir&gt;/languages/&lt;culture&gt;/&lt;resources&gt;.dll</c>。
    /// build_release.ps1 在 publish 完把 satellite DLLs 搬到 languages/ 下保持
    /// 顶层目录干净(根目录只放 app exe,见用户的目录结构 spec)。
    ///
    /// 行为:
    /// - 收到 ResourceManager 的 satellite assembly 请求(命名空间带 .resources 且
    ///   请求的 culture 不是 invariant)→ 在 languages/ 下找同名 DLL;
    /// - 找到 → 加载并返回;找不到 → 返回 null(让 .NET 走默认 fallback chain,
    ///   通常最终回到 invariant/default culture);
    /// - 不是 satellite assembly(主程序集 / 第三方 dll)→ 不管,返回 null。
    ///
    /// 注:不能 try AppContext.BaseDirectory 因为 publish 后 bin/ 不存在,跟 staging
    /// 结构不一致(AppContext.BaseDirectory 在 self-contained publish 下指向
    /// publish 根目录 = 用户的顶层目录,跟 Environment.ProcessPath 一致)。
    /// </summary>
    private static Assembly? ResolveSatelliteAssemblyFromLanguagesDir(object? sender, ResolveEventArgs args)
    {
        try
        {
            // args.Name 形如 "ComfyUI.Manager.resources, Version=..., Culture=zh-CN, PublicKeyToken=null"
            var requested = new AssemblyName(args.Name);
            if (!requested.Name.EndsWith(".resources", StringComparison.Ordinal))
            {
                return null;  // 非 satellite assembly → 交给默认 loader
            }
            if (string.IsNullOrEmpty(requested.CultureName) || requested.CultureName == "neutral")
            {
                return null;  // invariant / neutral culture → 默认就在主程序集里,不需要 resolve
            }
            var baseDir = AppContext.BaseDirectory;
            var candidate = Path.Combine(baseDir, "languages", requested.CultureName, requested.Name + ".dll");
            if (File.Exists(candidate))
            {
                return Assembly.LoadFrom(candidate);
            }
        }
        catch
        {
            // 解析 / IO 异常 → 静默回退到默认 loader(G6)。
        }
        return null;
    }

    /// <summary>
    /// v1.0.0.x:解析 projectRoot —— dev 模式从 exe 目录向上 walk 找 <c>src-wpf/</c> 子目录
    /// 作 marker,release publish 模式下 exe 旁边没有 src-wpf/,fallback 回 exe 目录。
    ///
    /// 背景:<see cref="Environment.ProcessPath"/> 在 dev 指向
    /// <c>bin/Debug/net8.0-windows/ComfyUI.Manager.exe</c>,直接 <c>Path.GetDirectoryName</c>
    /// 拿到的是 bin 输出目录 → <c>LocalDataPaths(projectRoot)</c> 把 <c>config/</c> 和
    /// <c>.manager/</c> 写到 bin 输出里,污染每个 dev build(用户 git pull + dotnet build
    /// 后 settings.inf / state.db 还在,但 IDE Rebuild 会清 bin/,用户配置无声丢失)。
    ///
    /// 修法:dev 模式(dotnet build 出来的 .exe)周围有 <c>src-wpf/</c> 标记(项目根的唯一
    /// 标志),向上 walk 直到找到含 <c>src-wpf/</c> 的目录,那就是真项目根。
    /// Release publish 模式(<c>bin/Release/.../publish/ComfyUI.Manager.exe</c>)旁边
    /// 没有 <c>src-wsp/</c>,原 <c>Path.GetDirectoryName</c> 行为就是 publish 想要的(以
    /// exe 旁目录作 root)。
    ///
    /// 上限 8 层防 OS 边缘路径(<c>C:\</c> / <c>/</c>)无限 walk;找不到 fallback 到
    /// exe 目录,保持原行为不破 release。
    /// </summary>
    internal static string ResolveDevProjectRoot(string? processPath)
    {
        var exeDir = string.IsNullOrWhiteSpace(processPath)
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory;
        var probe = exeDir.TrimEnd('\\');
        // v1.0.0.x (2026-09-05) bug fix:要求同时有 src-wpf + assets + build_release.ps1 才算 dev 仓库根 ——
        // 之前只用 src-wpf 一个 marker,staging 路径 D:\ToolDevelop\ComfyUI\release\staging\ComfyUIManagement\
        // walk 4 层到 D:\ToolDevelop\ComfyUI\ 也"找到" src-wpf(因为 staging 跟 dev 仓库同父目录),
        // 然后 IsFirstRun(D:\ToolDevelop\ComfyUI) 命中 dev 仓库的 config\firstrun.inf
        // (用户之前 dev 跑过 wizard 留下的)→ 跳过 wizard。
        // 现在加 2 个 dev 仓库专用 marker: assets/(项目 logo 资源,只 dev 有) + build_release.ps1(脚本)。
        // staging D:\ToolDevelop\ComfyUI\release\staging\ComfyUIManagement 没这两个,
        // → fallback exeDir = projectRoot 正确。
        // v1.0.0.x (2026-09-18) bug fix:把 marker 从 build_release.ps1 改成 pyproject.toml —
        // 实际仓库根只有 poetry 项目 pyproject.toml + src/ + tests/ + assets/,没有 build_release.ps1。
        // 老 marker 永不命中 → ResolveDevProjectRoot 永远 fallback 到 exeDir = bin/Debug/net8.0-windows,
        // → LocalDataPaths 用 bin 路径 → settings.inf / state.db / localnodes 全在 bin 下污染,
        // 每次 build 清空 user data。改用 pyproject.toml(poetry 唯一 marker,staging 不会有)同样区分。
        for (var i = 0; i < 8 && !string.IsNullOrEmpty(probe); i++)
        {
            if (Directory.Exists(Path.Combine(probe, "src-wpf"))
                && Directory.Exists(Path.Combine(probe, "assets"))
                && File.Exists(Path.Combine(probe, "pyproject.toml")))
            {
                return probe.TrimEnd('\\');
            }
            var parent = Directory.GetParent(probe);
            if (parent is null) break;
            probe = parent.FullName;
        }
        return exeDir.TrimEnd('\\');
    }

    private static string ResolveGitExe(string projectRoot, string? settingsGitExe = null)
    {
        // v1.0.0.x: 优先用 settings.GitExe(可空,可绝对/相对)。
        // 绝对 → 原样返回(用户主动配的别处)。
        // 相对 → 与 projectRoot 拼(SettingsDefaults.Apply 写的就是 "bin/git-portable/cmd/git.exe")。
        // 空 → 自动探测:bin/git-portable → Embeded/git-portable → PATH "git"。
        if (!string.IsNullOrWhiteSpace(settingsGitExe))
        {
            if (Path.IsPathRooted(settingsGitExe)) return settingsGitExe;
            var resolved = Path.GetFullPath(Path.Combine(projectRoot, settingsGitExe));
            if (File.Exists(resolved)) return resolved;
            // 相对路径但文件不存在 → 仍返回解析值让上层报错,不要静默 fallback 到 PATH(可能跑偏)
            return resolved;
        }
        var portableBin = Path.Combine(projectRoot, "bin", "git-portable", "cmd", "git.exe");
        if (File.Exists(portableBin)) return portableBin;
        var portableEmbeded = Path.Combine(projectRoot, "Embeded", "git-portable", "cmd", "git.exe");
        if (File.Exists(portableEmbeded)) return portableEmbeded;
        return "git"; // fallback to PATH
    }

    /// <summary>
    /// 组装 <see cref="PyTorchVersionDirectory"/>:catalog 拉 PyPI + pytorch.org,
    /// cache 走 <paramref name="localDataDir"/> 永久落盘。
    /// v0.6.16: localDataDir = &lt;projectRoot&gt;/.manager/。
    /// </summary>
    /// <remarks>
    /// <c>internal</c> 而非 <c>private</c>:<c>AppWiringTests</c> 需要在不启动
    /// WPF / 不发真实网络请求的前提下验证组装链路(csproj 已声明
    /// <c>InternalsVisibleTo("ComfyUI.Manager.Tests")</c>)。
    /// </remarks>
    internal static PyTorchVersionDirectory BuildPyTorchVersionDirectory(string localDataDir, HttpClient http)
    {
        var catalog = new PyTorchVersionCatalog(http);
        var cache = new PyTorchVersionCatalogCache(localDataDir);
        return new PyTorchVersionDirectory(catalog, cache);
    }

    /// <summary>
    /// v0.6.15.4: 构建带代理的 HttpClient。HttpProxyConfig.Enabled=true → WebProxy(http://url:port);
    /// 否则显式 Proxy=null/UseProxy=false (不走 WinHTTP default system proxy, R2 mitigation)。
    /// v0.6.22+: 同时给所有 client 注入 User-Agent + Accept 头 — 避免 CivitAI/HF 等
    /// Cloudflare 反爬把空 User-Agent 的 .NET HttpClient 当 bot 拦截(2026-08-20 用户报告
    /// 开启代理后 CivitAI 返回 HTML 而非 JSON,加头后表现与 curl 一致)。User-Agent 跟
    /// 之前 singleton 用的字符串保持一致(App.xaml.cs:224 旧显式 ParseAdd 现在幂等冗余)。
    /// <c>internal</c> 而非 <c>private</c>:<c>AppHttpProxyWiringTests</c> 验证 (csproj 已声明
    /// <c>InternalsVisibleTo("ComfyUI.Manager.Tests")</c>)。
    /// </summary>
    internal const string DefaultUserAgent = "ComfyUI-Manager/0.6.13";

    private static HttpClient BuildModelDownloadHttpClient(Settings settings)
    {
        var client = BuildHttpClient(HttpProxyConfig.From(settings));
        client.Timeout = TimeSpan.FromMinutes(30);
        return client;
    }

    internal static HttpClient BuildHttpClient(HttpProxyConfig? proxy)
    {
        var handler = new HttpClientHandler();
        if (proxy is not null)
        {
            proxy.ApplyTo(handler);
        }
        else
        {
            // Disabled 默认: 显式不走 system proxy
            handler.Proxy = null;
            handler.UseProxy = false;
        }
        // v0.6.16 hotfix: 15s 太短 — catalog JSON 是 ~3MB,在慢网络(代理/跨地区)下
        // 经常 >15s,被 Timeout 切 → refresh 已取消 + 后续 metadata enrichment 不跑。
        // 60s 足够大多数情况,极端慢的网络可以再调。
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        // v0.6.22+: User-Agent + Accept 头注入 — 减少 Cloudflare 反爬 false-positive。
        // Per-request 头不污染全局集合 — 不影响 caller 自己再覆盖(详见 v0.6.13-B GitHub API)。
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/plain, */*");
        return client;
    }

    /// <summary>
    /// v0.6.7.5: NodeInstallDiffService 跑 pip list 用的进程执行器。
    /// 走 inline Process.Start(没共享的 ProcessLauncher.RunProcessAsync —
    /// ProcessLauncher 是 instance class,这里只跑轻量级 pip list,不值得抽 instance)。
    /// </summary>
    private static Task<ProcessResult> RunProcessForDiffAsync(
        string exe, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ProcessResult(false, -1, "", ex.Message));
        }
        if (process is null)
        {
            return Task.FromResult(new ProcessResult(false, -1, "", "Process.Start 返回 null"));
        }

        return Task.Run(async () =>
        {
            var stdoutT = process.StandardOutput.ReadToEndAsync();
            var stderrT = process.StandardError.ReadToEndAsync();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new ProcessResult(false, -1, "", "timeout/cancel");
            }
            var stdout = "";
            var stderr = "";
            try { stdout = await stdoutT; } catch { }
            try { stderr = await stderrT; } catch { }
            return new ProcessResult(process.ExitCode == 0, process.ExitCode, stdout, stderr);
        });
    }
}

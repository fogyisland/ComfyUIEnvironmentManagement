using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Search;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Services.ModelSources;
using ComfyUI.Manager.Views;
using ComfyUI.Manager.Views.TemplateManagement;
using Microsoft.Win32;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.ViewModels;

public enum MainSection
{
    Dashboard,
    Environments,
    // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):删 Catalog
    // (sidebar 「节点市场」 改走 NodelistView);新增 Nodelist。位置紧邻 LocalNodes,
    // 沿用 Environments 之后到 LocalNodes 的原 Catalog 槽位 — 保持 sidebar 排序稳定。
    Nodelist,
    LocalNodes,  // v0.6.15
    // v0.6.19: 工作流市场 — between LocalNodes and Settings
    Workflows,
    // v1.0.0 multi-template T8: 模板管理 — 紧邻 Workflows(同类"内容源"分区,
    // UI 上连排便于切换)。
    Templates,
    // v0.6.20 T9: 模型市场 — 紧邻 Workflows(同类"市场"分区,UI 上连排便于切换)。
    Models,
    // v1.0.0.x (2026-09-18) T52:模型下载 — clipboard JSON import。位置紧邻 Models
    // (同类"下载/内容源"分区,UI 上连排便于切换)。对应 MainWindow.xaml 新增
    // 📥 模型下载 RadioButton + ShowDownloadsCommand。
    Downloads,
    Settings,
    BulkUpdate,
    SystemStatus
}

public class MainViewModel : ViewModelBase
{
    private readonly SqliteConnectionFactory _dbFactory;
    private readonly ProcessLauncher _launcher;
    private readonly BulkUpdateOrchestrator _orchestrator;
    private readonly NodeOperations _nodeOps;
    // v1.0.0.x (2026-09-05) feat/nodelist-directory:NodeListScanner ——
    // 在 ctor 注入,ShowSettings 时 new SettingsViewModel 共享使用。
    private readonly NodeListScanner? _nodeListScanner;
    // v1.0.0.x feat/nodelist-directory:NodelistSync
    private readonly NodelistSync? _nodelistSync;
    // v1.0.0.x feat/nodelist-directory:NodeRepoQueryService — node repo metadata
    private readonly NodeRepoQueryService? _nodeRepoQuery;
    // v1.0.0.x (2026-09-05) feat/nodelist-redesign
    private readonly NodelistRepository? _nodelistRepo;
    private readonly NodelistDownloader? _nodelistDownloader;
    private readonly NodelistIngestor? _nodelistIngestor;
    // v1.0.0.x (2026-09-15) feat/nodelist-source-config:host/token SSoT
    private readonly NodelistSourceConfigRepository? _nodelistSourceConfig;
    // v1.0.0.x feat/nodelist-redesign:cache 的 NodelistViewModel + View
    private NodelistViewModel? _nodelistViewModel;
    private NodelistView? _nodelistView;
    private readonly EnvCreatorService _envCreator;
    private readonly EnvDeleterService _envDeleter;
    private readonly SettingsRepository _settingsRepo;
    private readonly HttpProxyConfig _gitProxy;
    private readonly Settings _settings;
    private readonly CatalogFetcher _catalogFetcher;
    private readonly CatalogRefreshService _catalogRefreshService;
    private readonly GitHubVersionService _githubVersionService;
    private readonly CatalogCacheStore _catalogCacheStore;
    private readonly BaseEnvInstaller _baseEnvInstaller;
    private readonly BaseEnvProfileLoader _profileLoader;
    private readonly PyTorchVersionDirectory _pytorchVersionDirectory;
    private readonly string _appDataDir;
    private readonly string _projectRoot;
    private readonly RequirementsInstaller _requirementsInstaller;
    private readonly SystemInfoCollector _systemInfoCollector;
    private readonly UiPreferencesService _uiPreferencesService;
    // v0.6.11+ T4:ComfyUI Manager toggle 安装器 — 传给 EnvironmentListViewModel 用
    // ToggleComfyUiManagerCommand。App.xaml.cs 总是传非 null;null = 测试 ctor 不传走
    // EnvironmentListViewModel 内部 default ComfyUIManagerInstaller(new RequirementsFileInstaller())。
    private readonly ComfyUIManagerInstaller? _comfyUiManagerInstaller;
    // v1.0.0.x:Forge 「安装基础环境」installer — 传给 EnvironmentListViewModel 让 Forge env
    // 跳过 BaseEnvProfilePickerDialog + BaseEnvProgressDialog,直接 dispatch ForgeBaseEnvInstaller
    // 跑 0-5 全套,inline 面板显示进度。App.xaml.cs 总是传非 null;null = 测试 ctor 不传走
    // EnvListVM 内部 default ForgeBaseEnvInstaller()(跑不出状态但构造 OK)。
    private readonly ForgeBaseEnvInstaller? _forgeBaseEnvInstaller;
    // v1.0.0.x #577:本地常用节点批量 installer — 传给 EnvListVM 的 InstallLocalNodesCommand。
    private readonly LocalNodeBulkInstaller? _localNodeBulkInstaller;
    // v1.0.0.x #589:env → localnodes 反向 sync service — 传给 SettingsViewModel
    // SyncNodesFromEnvCommand 把 ComfyUI-Manager 装的节点补到本地源目录。可空让测试 ctor
    // 不传(SettingsViewModel 的 SyncNodesFromEnvCommand CanExecute 返 false,按钮 disabled)。
    private readonly LocalNodeSyncService? _localNodeSyncService;
    // v1.0.0.x:SettingsView「下载到本地节点目录」按钮依赖 — App.xaml.cs 注入共享实例,
    // 让 SettingsVM 的 DownloadCommonNodesCommand 调 InstallEnabledToAsync 把 enabled
    // common_nodes git clone 到 settings.LocalNodesDirectory。可空:测试 ctor 不传
    // (DownloadCommonNodesCommand CanExecute 返 false,按钮 disabled)。
    private readonly CommonNodeInstaller? _commonNodeInstaller;
    // v0.6.5.22: 卸载 service — 跟 BaseEnvInstaller / RequirementsInstaller 同生命周期。
    // 传 EnvListVM 给行内"卸载基础环境" / "卸载依赖"按钮 + per-env mutex 用。
    // 字段类型可空:测试可不传(EnvListVM 自己有 null-fallback ?? new);
    // App.xaml.cs 总是传非 null 实例。
    private readonly BaseEnvUninstaller? _baseEnvUninstaller;
    private readonly RequirementsUninstaller? _requirementsUninstaller;
    // v0.6.9 T2:接 IThemeService,传给 SettingsViewModel 让 ThemeMode setter 调 Apply。
    private readonly IThemeService? _themeService;
    // v0.6.9 T5:接 IDashboardService(由 T4 完成数据聚合),ShowDashboard 调
    // DashboardViewModel.RefreshAsync。可空保持 12+ MainViewModel 测试兼容 —
    // App.xaml.cs 总是传非 null,ShowDashboard 内 ?? throw 兜底。
    private readonly IDashboardService? _dashboardService;
    // Dashboard VM/View 缓存:ShowDashboard 复用同一实例,避免重复构造 + 保留
    // 上次 LastSnapshot(用户切走再回来直接看旧数据,后台继续 refresh)。
    private DashboardViewModel? _dashboardViewModel;
    private DashboardView? _dashboardView;
    // v0.6.9 T7:接 IGlobalSearchService,让 SpotlightSearchViewModel 构建跨 4
    // kind 的搜索索引。OpenSpotlightCommand 触发首次 BuildAsync,后续键入仅走内存(G7)。
    // 可空保持 12+ MainViewModel 测试兼容 — App.xaml.cs 总是传非 null。
    private readonly IGlobalSearchService? _globalSearchService;
    // v0.6.10 T2:组件报告 + OpenBrowser 共享的 Chrome 优先 fallback service。
    // 默认 null 保留旧测试 ctor;生产 DI 在 App.xaml.cs 注入 new BrowserLauncher()。
    private readonly IBrowserLauncher? _browserLauncher;
    // v0.6.14 T6: 退出清理 service —— MainWindow.OnClosing 调它(graceful stop
    // + 翻 status=stopped);MainWindow 通过 GetExitCleanupService() 拿到。
    // 测试侧可不传(App.xaml.cs 总是传非 null)。
    private readonly EnvExitCleanupService? _envExitCleanup;
    // v0.6.14 R1:EnvironmentRepository —— GetRunningEnvCount 走 SELECT COUNT(*)
    // 不再 ListAll().Where().Count()。可空:测试 ctor 不传走 null fallback。
    private readonly EnvironmentRepository? _envRepo;
    // v0.6.15: 进程级 rate limit 单例 —— 透传给 CatalogRefreshService / GitHubVersionService /
// GitHubCatalogMetadataService(版本/元数据两个 stage 共用,GetBlocked / IsBlocked / Clear)。
// v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):CatalogViewModel 已删,但 service
// 仍依赖此 state(--auto-refresh-catalog CLI flag + RefreshCatalogAsync + wizard auto-refresh
// 都走 CatalogRefreshService.RefreshAsync,IsBlocked 决定是否 skip)。可空保留旧测试 ctor。
    private readonly IRateLimitState? _rateLimitState;
    // v0.6.19 T10: 共享 HttpClient(singleton, App.xaml.cs 注入)— ShowWorkflows 构造
    // 3 个 IWorkflowSource (CommunityJson / CivitAi / OpenArt) + WorkflowDownloader
    // 都用同一个 _http。YAGNI: 默认 null 保留旧测试 ctor 兼容。
    private readonly HttpClient? _http;
    // v0.6.22+:per-source HttpClient builder — 传给 ModelSourceFactory 让每个 source 拿自己的
    // HttpClient(per-source proxy toggle 才生效)。null → ShowModels 退回到包 _http 的简单 lambda。
    // 可空保留旧测试 ctor 兼容。
    private readonly Func<HttpProxyConfig?, HttpClient>? _httpBuilder;
    // v0.6.19 T10: WorkflowSymlinker — ShowEnvironments 时传给 EnvironmentListViewModel,
    // 让 env-start 成功后 fire-and-forget 把已下载 workflow subfolder symlink 到
    // <env.ComfyuiSource>/user/default/workflows/。可空保留旧测试 ctor 兼容。
    private readonly WorkflowSymlinker? _workflowSymlinker;
    // v1.0.0 T11: 通用 template source updater —— 由 App.xaml.cs 注入, 透传给
    // TemplateManagementViewModel(ShowTemplateManagement), 让每张模板卡
    // "更新源码" 按钮调用 TemplateSourceUpdater.UpdateAsync(targetDir, repoUrl)。
    private readonly TemplateSourceUpdater? _templateSourceUpdater;
    // Spotlight VM 懒构造(只第一次 OpenSpotlight 时建一次 + 注入 navigator)。
    private SpotlightSearchViewModel? _spotlightVm;
    // v0.6.9 T7:SettingsViewModel 缓存 — 之前每次 ShowSettings 都 new 一个新实例,
    // Spotlight SearchTarget.Kind=SettingsSection 时无法 ScrollToSection(新 VM 无 SectionScrollRequested
    // 订阅者)。T7 改成 ShowSettings 复用同一份 VM,ScrollToSection 才能找到 view 端订阅。
    private SettingsViewModel? _settingsViewModel;
    // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):删 Catalog VM/View
    // 缓存 — sidebar 「节点市场」 改走 NodelistView(_nodelistViewModel / _nodelistView
    // 已存在)。原 CatalogVM 给 Spotlight TargetKind.Node.SelectNode 用,T43 改走
    // ShowNodelistView 后不再需要 SelectNode 这个 helper(CatalogViewModel 已删)。
    // v0.6.15:本地节点页 VM/View 缓存复用(同 Catalog/Settings 模式),
    // 首次进入构造 LocalNodeListViewModel(走 LocalNodeService.ListAsync 拉本地),
    // 后续进入复用同一份 VM,保留 busy 状态 + Items 内容。
    private LocalNodeListViewModel? _localNodesViewModel;
    private LocalNodeListView? _localNodesView;
    // v0.6.18:批量更新 inline VM/View 缓存(替代原 BulkUpdateDialog 弹窗模式)。
    // 同 ShowNodelistView / ShowLocalNodes 懒构造模式:首次进入构造 VM+View,
    // 后续进入复用同一份,保留 IsBusy + Rows + Summary。切走 section 时
    // 若 IsBusy,VM.CancelRun() 兜底取消,避免 Task.Run 漏掉。
    private BulkUpdateViewModel? _bulkUpdateViewModel;
    private BulkUpdateView? _bulkUpdateView;
    // v0.6.19 T10: 工作流市场 VM/View 缓存(同 ShowNodelistView / ShowLocalNodes /
    // OpenBulkUpdate 懒构造模式)。首次进入构造 VM + 触发 LoadAsync(后台拉 3 个 source),
    // 后续进入复用同一份 VM,保留 IsBusy + Workflows + Selected + ConsoleLog 状态。
    private WorkflowMarketplaceViewModel? _workflowMarketplaceViewModel;
    private WorkflowMarketplaceView? _workflowMarketplaceView;
    // v0.6.20 T9: 模型市场 VM/View 缓存(同 ShowWorkflows 模式 — 首次进入构造 +
    // 后台触发 LoadAsync,后续进入复用同一份 VM 保留 IsBusy / Models / SelectedVersions)。
    private ModelMarketplaceViewModel? _modelMarketplaceViewModel;
    private ModelMarketplaceView? _modelMarketplaceView;
    // v1.0.0 T8: 模板管理页 VM/View 缓存(同 ShowLocalNodes 懒构造模式)。
    // 首次进入 new VM(从 Settings.Templates 拷贝列表),View 由 T9 factory 注入;
    // 切走再回来复用同一份 VM,保留编辑状态(选中/滚动位置)。
    private TemplateManagementViewModel? _templateManagementViewModel;
    private object? _templateManagementView;

    public ErrorBannerViewModel ErrorBanner { get; } = new();
    public StatusBarViewModel StatusBar { get; }

    private MainSection _currentSection = MainSection.Environments;
    public MainSection CurrentSection
    {
        get => _currentSection;
        private set => SetField(ref _currentSection, value);
    }

    private object? _currentView;
    public object? CurrentView
    {
        get => _currentView;
        set => SetField(ref _currentView, value);
    }

    // v0.6.5.20 hotfix:缓存环境页 VM/View,离开"环境"再回来时复用同一实例,
    // 这样进行中的装依赖状态(RequirementsStatus)不会随页面销毁丢失。
    // 之前每次 ShowEnvironments 都 new 一个新 VM,InstallRequirementsAsync 仍
    // 在后台跑 pip,但前台的 RequirementsStatus 已被新实例覆盖,用户回到"环境"
    // 时看到空面板,再点"装依赖"就并发触发第二次 pip。
    // Catalog / BaseEnv / Settings / SystemStatus 暂不缓存(它们是无状态的目录)。
    private EnvironmentListViewModel? _environmentsViewModel;
    private EnvironmentListView? _environmentsView;
    // v0.6.11+ SDD D1:AppLogger — RestartEnvAsync 在 env 找不到 / EnvListVM 未构造
    // 时打 WARN。跟 EnvListVM 内部 _logger 同一份,nullable ctor,生产 DI 在
    // App.xaml.cs 注入(已有 var logger = new AppLogger(projectRoot);)。
    private readonly AppLogger? _logger;

    /// <summary>
    /// 测试 seam:构造 <see cref="EnvironmentListView"/> 的工厂 hook。
    /// 默认 new 真实 View;测试可注入 null 或 stub,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<EnvironmentListViewModel, object?>? EnvironmentsViewFactory { get; set; }

    /// <summary>
    /// 测试 seam:构造 <see cref="SettingsView"/> 的工厂 hook。默认 new 真实 View;
    /// 测试可注入 null(stub 返回),绕开 WPF STA 初始化,直接拿到缓存的 VM。
    /// v0.6.11+ SDD B T3:用于无 STA 的单元测试触发 CurrentSettingsViewModel 缓存,
    /// 跑 ConfirmDiscardUnsavedSettings 逻辑。
    /// </summary>
    internal Func<SettingsViewModel, object?>? SettingsViewFactory { get; set; }

    /// <summary>
    /// v0.6.18:构造 <see cref="BulkUpdateView"/> 的工厂 hook。默认 new 真实 View;
    /// 测试可注入 stub 返回,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<BulkUpdateViewModel, object?>? BulkUpdateViewFactory { get; set; }

    /// <summary>
    /// v0.6.19 T10: 构造 <see cref="WorkflowMarketplaceView"/> 的工厂 hook。
    /// 默认 new 真实 View;测试可注入 stub 返回,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<WorkflowMarketplaceViewModel, object?>? WorkflowMarketplaceViewFactory { get; set; }

    /// <summary>
    /// v0.6.20 T9: 构造 <see cref="ModelMarketplaceView"/> 的工厂 hook。
    /// 默认 new 真实 View;测试可注入 stub 返回,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<ModelMarketplaceViewModel, object?>? ModelMarketplaceViewFactory { get; set; }

    /// <summary>
    /// v1.0.0 T51:构造 <see cref="DownloadToModelsDialog"/> 的工厂。
    /// 默认 new 真实 Window;测试可注入 stub 返回,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<DownloadToModelsDialogViewModel, DownloadToModelsDialog>? DownloadToModelsDialogFactory { get; set; }

    /// <summary>
    /// v1.0.0 T8: 构造模板管理 View 的工厂 hook。
    /// 默认 new <see cref="TemplateManagementView"/>(T9 落地的 UserControl);
    /// 测试可注入 stub 返回,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<TemplateManagementViewModel, object?>? TemplateManagementViewFactory { get; set; }

    /// <summary>
    /// v1.0.0 T3: 构造本地模型 View 的工厂 hook。
    /// <summary>
    /// 测试用:获取当前缓存的"环境"页 VM(若有)。用于断言 ShowEnvironments
    /// 复用同一实例。
    /// </summary>
    internal EnvironmentListViewModel? CurrentEnvironmentsViewModel => _environmentsViewModel;

    /// <summary>
    /// 测试用:获取当前缓存的"环境"页 View 引用,验证 CurrentView 切回去时
    /// 仍是同一份(否则 XAML ContentControl 重新解析会丢绑定的状态)。
    /// </summary>
    internal object? CurrentEnvironmentsView => _environmentsView;

    /// <summary>
    /// v0.6.16:触发 catalog 刷新(含 GitHub metadata enrichment 如果
    /// <c>settings.FetchCatalogMetadata=true</c>)。
    /// <para>
    /// <c>--auto-refresh-catalog</c> CLI flag 用 — 启动后后台跑,不阻塞 UI。
    /// 跟 <c>RestartEnvAsync</c> 一样 fire-and-forget,异常由
    /// CatalogRefreshService 内部处理。
    /// </para>
    /// </summary>
    public Task RefreshCatalogAsync() => _catalogRefreshService.RefreshAsync();

    // v1.0.0.x (2026-09-05):wizard Finish 后系统 refresh ——
    // 用户原话"wizard 保存文件后,我们的系统应该 refresh 一遍,而不是整个进程退出"。
    // wizard Finish 写 settings 到 disk,_mainVm 持有 readonly _settings 引用,不会 in-place 更新。
    // 重新 LoadFromDisk 把新值灌到 in-memory _settings 引用(替换 fields),然后通知
    // SettingsViewModel 等子 VM 重新读 settings。
    public void ReloadSettingsAfterWizard()
    {
        try
        {
            var (disk, _) = _settingsRepo.LoadWithRawJson();
            // 把 disk 上的字段复制到 in-memory _settings(Settings 是 ref class,
            // 字段 public set,所以直接赋值更新引用)
            // 用反射或直接赋值 — 直接赋值最简(假设 properties 都有 setter)
            _settings.PythonInterpreters.Clear();
            foreach (var p in disk.PythonInterpreters) _settings.PythonInterpreters.Add(p);
            _settings.ActivePythonInterpreterName = disk.ActivePythonInterpreterName;
            _settings.TemplatePythonDir = disk.TemplatePythonDir;
            _settings.DefaultPythonVersion = disk.DefaultPythonVersion;
            _settings.GitExe = disk.GitExe;
            _settings.InstallPath = disk.InstallPath;
            _settings.SystemTemplateLibraryDir = disk.SystemTemplateLibraryDir;
            _settings.EnvsDir = disk.EnvsDir;
            _settings.GlobalNodesDir = disk.GlobalNodesDir;
            _settings.LocalNodeDirectory = disk.LocalNodeDirectory;
            _settings.LocalNodesDirectory = disk.LocalNodesDirectory;
            _settings.DefaultModelsDirectory = disk.DefaultModelsDirectory;
            _settings.WorkflowsDirectory = disk.WorkflowsDirectory;
            _settings.LogDirectory = disk.LogDirectory;
            // v1.0.0.x (2026-09-15) feat/nodelist-source-config:同步 wizard 写的新字段
            // (GitHub kind 字段已删,统一走 NodelistServerUrl + NodelistApiToken)
            _settings.NodelistDirectory = disk.NodelistDirectory;
            _settings.NodelistServerUrl = disk.NodelistServerUrl;
            _settings.NodelistApiToken = disk.NodelistApiToken;
            _settings.RefreshFetchVersions = disk.RefreshFetchVersions;
            _settings.RefreshFetchMetadata = disk.RefreshFetchMetadata;

            // 通知 SettingsViewModel 重新读 settings
            _settingsViewModel?.ReloadFromSettings();

            // 触发 catalog 自动 refresh(如果启用)— 让 sidebar 节点列表更新
            if (_settings.CatalogAutoRefresh)
            {
                _ = RefreshCatalogAsync();
            }
        }
        catch
        {
            // reload 失败不影响程序继续运行
        }
    }

    /// <summary>
    /// v0.6.11+ SDD D1: InstallDialog 装成功回调,触发 env 重启(Stop if running
    /// + Start)。envId = 装成功的 env 标识;实现 = 切到 env-list tab → 在
    /// EnvListVM.Environments 找 env → 委托给 EnvListVM.RestartEnvInternalAsync。
    /// 失败(异常)由 EnvListVM 内部 catch + status.Fail + AppLogger.Error 处理,
    /// 节点不撤;本方法不 rethrow(节点装回调是 fire-and-forget,异常会丢)。
    /// 跳过条件:env 找不到 / EnvListVM 未构造(ShowEnvironments 还没调过)/
    /// env 已在 busy 状态(EnvListVM 内部 per-env 互斥锁)。
    /// </summary>
    public async Task RestartEnvAsync(string envId)
    {
        // test seam 优先 — 单元测试可注入只记录不真跑 stop+start 的函数,
        // 避免 ProcessLauncher / STA / 进程启动副作用。
        if (RestartEnvOverride is not null)
        {
            await RestartEnvOverride(envId);
            return;
        }

        // 先切到 env-list tab — 用户立刻看到进度面板
        // (MVM 端 CurrentSection + 触发 ShowEnvironments 让 EnvListVM 构造)。
        // 如果 EnvListVM 已存在,直接复用(ShowEnvironments 是幂等的)。
        ShowEnvironmentsCommand.Execute(null);

        var envListVm = _environmentsViewModel;
        if (envListVm is null)
        {
            _logger?.Warn("auto-restart-env",
                $"EnvListVM 未构造,跳过重启 env {envId}");
            return;
        }

        var env = envListVm.Environments.FirstOrDefault(e => e.Id == envId);
        if (env is null)
        {
            _logger?.Warn("auto-restart-env",
                $"env {envId} 不存在,跳过重启");
            return;
        }

        // EnvListVM 内部 per-env 互斥锁 + EnvStartStatusViewModel 反馈 + 失败 catch
        await envListVm.RestartEnvInternalAsync(env, CancellationToken.None);
    }

    /// <summary>
    /// v0.6.11+ SDD D1 test seam:替代默认的 envListVm.RestartEnvInternalAsync 调用。
    /// 单元测试可注入只记录不真跑 stop+start 的函数,避免 STA / 进程启动副作用。
    /// null = 走默认路径(envListVm.RestartEnvInternalAsync)。
    /// </summary>
    internal Func<string, Task>? RestartEnvOverride { get; set; }

    public RelayCommand ShowDashboardCommand { get; }
    public RelayCommand ShowEnvironmentsCommand { get; }
    // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):删 ShowCatalogCommand —
    // sidebar 「节点市场」 改绑 ShowNodelistViewCommand;CatalogView + CatalogViewModel
    // 已删。CatalogRefreshService 字段仍保留(给 --auto-refresh-catalog CLI flag
    // RefreshCatalogAsync + ReloadSettingsAfterWizard CatalogAutoRefresh 用)。
    public RelayCommand ShowLocalNodesCommand { get; }   // v0.6.15
    public RelayCommand ShowWorkflowsCommand { get; }    // v0.6.19 T10: 侧栏 8th "工作流市场"
    public RelayCommand ShowModelsCommand { get; }      // v0.6.20 T9: 侧栏 9th "模型市场"
    public RelayCommand ShowDownloadsCommand { get; }     // v1.0.0 T52: 侧栏 📥 模型下载
    public RelayCommand ShowTemplateManagementCommand { get; }  // v1.0.0 T8: 模板管理
    public RelayCommand ShowSettingsCommand { get; }
    // v1.0.0.x (2026-09-05) feat/nodelist-redesign
    public RelayCommand ShowNodelistViewCommand { get; }
    public RelayCommand OpenBulkUpdateCommand { get; }
    public RelayCommand ShowSystemStatusCommand { get; }
    public RelayCommand SaveUiPreferencesCommand { get; }
    public RelayCommand LoadUiPreferencesCommand { get; }
    public RelayCommand OpenProjectFolderCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }
    // v0.6.7.3 T5:打开当前选中 env 的 ComfyUI 配置文件
    public RelayCommand OpenComfySettingsJsonCommand { get; }
    public RelayCommand OpenExtraModelPathsYamlCommand { get; }
    public RelayCommand ExitAppCommand { get; }
    // v1.0.0 T11: removed UpdateTemplateCommand — 工具菜单 → 模板更新 入口删除,
    // 改到 TemplateManagementView 的每张模板卡 "更新源码" 按钮。
    public RelayCommand ShowAboutCommand { get; }
    public RelayCommand ShowCoursesCommand { get; }       // v1.0.0:顶级 dropdown "ComfyUI 课程" → ComfyUICoursesWindow
    public RelayCommand ShowComfyUIGroupCommand { get; }   // v1.0.0:顶级 dropdown "ComfyUI 群组" → ComfyUIGroupQrWindow
    public RelayCommand ShowDonateQrCommand { get; }       // v0.6.5.21 hotfix:菜单直接打开赞助二维码独立窗口
    // v1.0.0.x (2026-12-09):帮助窗口(左侧功能域导航 + 右侧功能卡片)
    public RelayCommand ShowHelpCommand { get; }
    // v0.6.9 T7:Spotlight 全局搜索。MainWindow.xaml.cs 在 OnLoaded 把 Ctrl+K 绑到
    // OpenSpotlightCommand(等 DataContext 就绪)。CloseSpotlightCommand 给 Esc 键用。
    public RelayCommand OpenSpotlightCommand { get; }
    public RelayCommand CloseSpotlightCommand { get; }

    internal Action<string>? OpenFolderOverride { get; set; }  // test seam
    internal Action? ExitAppOverride { get; set; }            // test seam
    internal Func<string, UiPreferences, bool>? SaveUiPreferencesDialogOverride { get; set; }
    internal Func<string, bool>? LoadUiPreferencesDialogOverride { get; set; }
    internal Action? ShowDonateQrOverride { get; set; }       // v0.6.5.21 hotfix test seam
    internal Action? ShowCoursesOverride { get; set; }        // v1.0.0 test seam
    internal Action? ShowComfyUIGroupOverride { get; set; }   // v1.0.0 test seam
    // v1.0.0 T11: removed ConfirmDangerousOverride — 工具菜单 → 模板更新 删除,
    // TemplateManagementView 每张卡的 "更新源码" 按钮自己 confirm。
    // v0.6.7.3 T5 test seams
    internal Action<string>? ProcessStartOverride { get; set; }
    internal Action<string>? EnsureFileExistsOverride { get; set; }

    public MainViewModel(
        SqliteConnectionFactory dbFactory,
        ProcessLauncher launcher,
        BulkUpdateOrchestrator orchestrator,
        NodeOperations nodeOps,
        EnvCreatorService envCreator,
        EnvDeleterService envDeleter,
        SettingsRepository settingsRepo,
        HttpProxyConfig gitProxy,
        Settings settings,
        CatalogFetcher catalogFetcher,
        CatalogRefreshService catalogRefreshService,
        CatalogCacheStore catalogCacheStore,
        GitHubVersionService githubVersionService,
        BaseEnvInstaller baseEnvInstaller,
        BaseEnvProfileLoader profileLoader,
        PyTorchVersionDirectory pytorchVersionDirectory,
        string appDataDir,
        string projectRoot,
        RequirementsInstaller requirementsInstaller,
        SystemInfoCollector systemInfoCollector,
        UiPreferencesService uiPreferencesService,
        BaseEnvUninstaller? baseEnvUninstaller = null,
        RequirementsUninstaller? requirementsUninstaller = null,
        IThemeService? themeService = null,
        IDashboardService? dashboardService = null,
        IGlobalSearchService? globalSearchService = null,
        IBrowserLauncher? browserLauncher = null,
        ComfyUIManagerInstaller? comfyUiManagerInstaller = null,
        AppLogger? logger = null,
        // v0.6.14 T6: 退出清理 service —— MainWindow.OnClosing 通过 GetExitCleanupService()
        // 拿到它来 graceful 停 running env。可空保留旧测试 ctor 兼容。
        EnvExitCleanupService? envExitCleanup = null,
        // v0.6.14 R1:EnvironmentRepository —— GetRunningEnvCount 走 COUNT(*) 查询;
        // 可空保持旧测试 ctor 兼容。生产 DI(App.xaml.cs)总是传。
        EnvironmentRepository? envRepo = null,
        // v0.6.15: rate limit 单例 — 透传给 CatalogRefreshService / GitHubVersionService /
        // GitHubCatalogMetadataService(RefreshCatalogAsync + wizard auto-refresh 路径)。
        IRateLimitState? rateLimitState = null,
        // v0.6.19 T10: 共享 HttpClient — ShowWorkflows 用它构造 3 个 IWorkflowSource
        // + WorkflowDownloader。可空保留旧测试 ctor 兼容(传 null 时 ShowWorkflows
        // 抛 InvalidOperationException — App.xaml.cs 总是传非 null)。
        HttpClient? http = null,
        // v0.6.19 T10: WorkflowSymlinker — 传给 EnvironmentListViewModel 让
        // env-start 成功后 fire-and-forget sync workflows 到 env 的 user/default/workflows/。
        // 可空保留旧测试 ctor 兼容。
        WorkflowSymlinker? workflowSymlinker = null,
        // v1.0.0 T11: 通用 template source updater —— 由 ShowTemplateManagement
        // 透传给 TemplateManagementViewModel 让 "更新源码" 按钮触发 wipe + git clone。
        // 可空保留测试 ctor 兼容(null 时 UpdateSourceCommand 走 no-op)。
        TemplateSourceUpdater? templateSourceUpdater = null,
        // v0.6.22+:per-source HttpClient builder — 传给 ModelSourceFactory 让每个 source
        // 拿自己的 HttpClient(per-source proxy toggle 才生效)。可空保留旧测试 ctor 兼容
        // (null 时 ShowModels 退回到包 _http 的简单 lambda,共享 singleton,无 per-source proxy)。
        Func<HttpProxyConfig?, HttpClient>? httpBuilder = null,
        // v1.0.0.x #577:本地常用节点批量 installer — 传给 EnvironmentListViewModel 的
        // InstallLocalNodesCommand(显示 inline 状态面板)。复用 reqFileInstaller + logger。
        // 可空让测试 ctor 不传(EnvListVM fallback 自己 new 一份)。
        LocalNodeBulkInstaller? localNodeBulkInstaller = null,
        // v1.0.0.x #589:env → localnodes sync service。可空让测试不传。
        LocalNodeSyncService? localNodeSyncService = null,
        // v1.0.0.x (2026-09-05) feat/nodelist-directory:NodeListScanner 注入
        NodeListScanner? nodeListScanner = null,
        // v1.0.0.x feat/nodelist-directory
        NodelistSync? nodelistSync = null,
        // v1.0.0.x feat/nodelist-directory:NodeRepoQueryService — node repo metadata
        NodeRepoQueryService? nodeRepoQuery = null,
        // v1.0.0.x feat/nodelist-redesign
        NodelistRepository? nodelistRepo = null,
        NodelistDownloader? nodelistDownloader = null,
        NodelistIngestor? nodelistIngestor = null,
        // v1.0.0.x (2026-09-15) feat/nodelist-source-config:host/token SSoT — ShowNodelistView 读
        NodelistSourceConfigRepository? nodelistSourceConfig = null,
        // v1.0.0.x:SettingsView「下载到本地节点目录」按钮依赖 — 透传给 SettingsViewModel。
        // 共享 App.xaml.cs 已构造的实例(同 gitRunner + gitProxy + logger),避免重复创建。
        CommonNodeInstaller? commonNodeInstaller = null,
        // v1.0.0.x:Forge 「安装基础环境」installer — 透传给 EnvListVM 让 Forge env 跳过
        // BaseEnvProfilePickerDialog + BaseEnvProgressDialog,inline panel 显示进度。可空让
        // 测试 ctor 不传(EnvListVM fallback 自己 new 一份)。
        ForgeBaseEnvInstaller? forgeBaseEnvInstaller = null,
        // v1.0.0.x (2026-11-03) T12:MCP server 窄控制面 ——
        // 加在 ctor **末尾**(可选 + 默认 null)⇒ 既有 20+ 个调用点(生产 App.xaml.cs
        // + 全部单测)一行都不用改。MainViewModel 只做转发:SettingsViewModel 才有它。
        IMcpServerControl? mcpControl = null)
    {
        _dbFactory = dbFactory;
        _launcher = launcher;
        _orchestrator = orchestrator;
        _nodeOps = nodeOps;
        _envCreator = envCreator;
        _envDeleter = envDeleter;
        _settingsRepo = settingsRepo;
        _gitProxy = gitProxy;
        _settings = settings;
        _catalogFetcher = catalogFetcher;
        _catalogRefreshService = catalogRefreshService;
        _catalogCacheStore = catalogCacheStore;
        _githubVersionService = githubVersionService;
        _baseEnvInstaller = baseEnvInstaller;
        _profileLoader = profileLoader;
        _pytorchVersionDirectory = pytorchVersionDirectory;
        _appDataDir = appDataDir;
        _projectRoot = projectRoot;
        _requirementsInstaller = requirementsInstaller;
        _systemInfoCollector = systemInfoCollector;
        _uiPreferencesService = uiPreferencesService
            ?? throw new ArgumentNullException(nameof(uiPreferencesService));
        _baseEnvUninstaller = baseEnvUninstaller;
        _requirementsUninstaller = requirementsUninstaller;
        _themeService = themeService;
        _dashboardService = dashboardService;
        _globalSearchService = globalSearchService;
        // v0.6.10 T2:组件报告 + OpenBrowser 共享 Chrome fallback。
        _browserLauncher = browserLauncher;
        // v0.6.11+ T4:ComfyUI Manager toggle 安装器 — 传给 EnvListVM 的
        // ToggleComfyUiManagerCommand(显示 inline 状态面板)。可空让测试 ctor 不传。
        _comfyUiManagerInstaller = comfyUiManagerInstaller;
        // v1.0.0.x #577:本地常用节点批量 installer — 传给 EnvListVM InstallLocalNodesCommand。
        _localNodeBulkInstaller = localNodeBulkInstaller;
        // v1.0.0.x #589:env → localnodes sync service — ShowSettings 里传给 SettingsViewModel。
        _localNodeSyncService = localNodeSyncService;
        // v1.0.0.x (2026-09-05) feat/nodelist-directory
        _nodeListScanner = nodeListScanner;
        _nodelistSync = nodelistSync;
        _nodeRepoQuery = nodeRepoQuery;
        _nodelistRepo = nodelistRepo;
        _nodelistDownloader = nodelistDownloader;
        _nodelistIngestor = nodelistIngestor;
        _nodelistSourceConfig = nodelistSourceConfig;
        _commonNodeInstaller = commonNodeInstaller;
        // v1.0.0.x:Forge BED installer — 透传给 EnvListVM(见 _forgeBaseEnvInstaller 字段注释)。
        _forgeBaseEnvInstaller = forgeBaseEnvInstaller;
        // v1.0.0.x (2026-11-03) T12:MCP server 窄控制面 ——
        // 只转发,不自己启停(启停归 App 生命周期 + Settings 页的开关)。
        _mcpControl = mcpControl;
        // v0.6.11+ SDD D1:AppLogger — RestartEnvAsync 的 env-not-found / EnvListVM-未构造
        // 诊断日志。nullable ctor(测试 ctor 不传走 _logger?.Warn 安全路径);生产 DI 在
        // App.xaml.cs 注入(已有 var logger = new AppLogger(projectRoot);)。
        _logger = logger;
        // v0.6.14 T6: 退出清理 service —— MainWindow.OnClosing 拿它停 env。
        _envExitCleanup = envExitCleanup;
        // v0.6.14 R1:EnvironmentRepository —— GetRunningEnvCount 走 COUNT(*) 而不是
        // ListAll().Where().Count() 的全表扫。可空 ctor 让旧测试不传也 compile。
        _envRepo = envRepo;
        // v0.6.15: rate limit 单例 透传给 CatalogRefreshService / GitHubVersionService /
// GitHubCatalogMetadataService(RefreshAsync 路径用 IsBlocked 决定是否 skip stage)。
        _rateLimitState = rateLimitState;
        // v0.6.19 T10: 共享 HttpClient + WorkflowSymlinker — ShowWorkflows + env-start
        // 同步 workflow junction 都用这俩。
        _http = http;
        _httpBuilder = httpBuilder;
        _workflowSymlinker = workflowSymlinker;
        // v1.0.0 T11: 通用 template source updater — 由 ShowTemplateManagement 透传给
        // TemplateManagementViewModel(每张模板卡 "更新源码" 按钮)。
        _templateSourceUpdater = templateSourceUpdater;
        // v1.0.0.x (2026-09-19) T52 v2 task 9:DownloadsRepository + DownloadsQueueService
        // 懒构造 — app lifetime 单例。downloadAsync delegate 每次 new 一个短命 HttpClient
        // (30min timeout,大模型下载必需),不复用 _httpBuilder 共享 singleton(per-source
        // proxy toggle 在 T52 v2 不必要,反而会让 download HttpClient 受主程序关闭影响)。
        // ShowDownloadToModelsDialogAndEnqueueAsync overload 拿用户选的 kind + mode 后
        // 返 (kind, mode);EnqueueVersionCommand (T10) 走本 _downloadsQueueService.Enqueue。
        _downloadsRepository = new DownloadsRepository(_projectRoot, _logger);
        _downloadsQueueService = new DownloadsQueueService(
            downloadAsync: async (version, modelsDir, log, progress, kindOverride, ct) =>
            {
                using var dlHttp = CreateModelDownloadHttpClient(TimeSpan.FromMinutes(30));
                var dl = new ModelDownloader(
                    dlHttp,
                    logger: _logger,
                    civitaiToken: _settings.CivitAiApiToken);
                return await dl.DownloadAsync(version, modelsDir, log, progress, kindOverride, ct).ConfigureAwait(false);
            },
            probeSizeAsync: async (url, ct) =>
            {
                using var probeHttp = CreateModelDownloadHttpClient(TimeSpan.FromSeconds(10));
                var probe = new ModelDownloader(
                    probeHttp,
                    logger: _logger,
                    civitaiToken: _settings.CivitAiApiToken);
                return await probe.ProbeContentLengthAsync(url, ct).ConfigureAwait(false);
            },
            repo: _downloadsRepository,
            modelsDir: _settings.DefaultModelsDirectory ?? "",
            maxConcurrent: _settings.MaxConcurrentDownloads,
            logger: _logger,
            downloadToTargetAsync: async (version, modelsDir, targetPath, log, progress, kindOverride, ct) =>
            {
                using var dlHttp = CreateModelDownloadHttpClient(TimeSpan.FromMinutes(30));
                var dl = new ModelDownloader(
                    dlHttp,
                    logger: _logger,
                    civitaiToken: _settings.CivitAiApiToken);
                return await dl.DownloadAsync(version, modelsDir, log, progress, kindOverride, ct, targetPath).ConfigureAwait(false);
            });

        // v1.0.0.x (2026-09-23) T56:DownloadsQueueService 启动期 reload —
        // 此前 LoadFromDiskAsync 仅测试调用,生产 0 caller,重启后历史 Completed/Failed
        // 丢失 + 下次 save 覆盖空数组永久删除。Fire-and-forget 避免 ctor 改 async 牵连
        // App.xaml.cs OnStartup。LoadFromDiskAsync 自带 dispatcher mirror(76-98),
        // 从任意线程 fire 都安全。
        _ = InitializeDownloadsQueueAsync();

        ShowDashboardCommand = new RelayCommand(_ => ShowDashboard());
        ShowEnvironmentsCommand = new RelayCommand(_ => ShowEnvironments());
        // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):删 ShowCatalogCommand init。
        // v0.6.15:本地节点页命令。ShowLocalNodes 懒构造 LocalNodeListViewModel。
        ShowLocalNodesCommand = new RelayCommand(_ => ShowLocalNodes());
        // v0.6.19 T10:工作流市场命令。ShowWorkflows 懒构造 WorkflowMarketplaceViewModel。
        ShowWorkflowsCommand = new RelayCommand(_ => ShowWorkflows());
        // v0.6.20 T9:模型市场命令。ShowModels 懒构造 ModelMarketplaceViewModel + 后台 LoadAsync。
        ShowModelsCommand = new RelayCommand(_ => ShowModels());
        // v1.0.0.x (2026-09-18) T52:模型下载命令。ShowDownloads 懒构造 DownloadsViewModel。
        ShowDownloadsCommand = new RelayCommand(_ => ShowDownloads());
        // v1.0.0 T8:模板管理命令。ShowTemplateManagement 懒构造 TemplateManagementViewModel。
        ShowTemplateManagementCommand = new RelayCommand(_ => ShowTemplateManagement());
        // v1.0.0.x feat/nodelist-redesign
        ShowNodelistViewCommand = new RelayCommand(_ => ShowNodelistView());
        ShowSettingsCommand = new RelayCommand(_ => ShowSettings());
        OpenBulkUpdateCommand = new RelayCommand(_ => OpenBulkUpdate());
        ShowSystemStatusCommand = new RelayCommand(_ => ShowSystemStatus());
        SaveUiPreferencesCommand = new RelayCommand(_ => SaveUiPreferences(_uiPreferencesService));
        LoadUiPreferencesCommand = new RelayCommand(_ => LoadUiPreferences(_uiPreferencesService));
        OpenProjectFolderCommand = new RelayCommand(_ => OpenFolder(_projectRoot));
        OpenLogFolderCommand = new RelayCommand(_ => OpenFolder(Path.Combine(_projectRoot, "Logs")));
        // v0.6.7.3 T5:打开 ComfyUI 配置文件 — CanExecute 始终 true,
        // Selected==null 时 helper 直接 return(no-op)。按钮总可点。
        OpenComfySettingsJsonCommand = new RelayCommand(_ => OpenComfyConfigFile("comfy.settings.json"));
        OpenExtraModelPathsYamlCommand = new RelayCommand(_ => OpenComfyConfigFile("extra_model_paths.yaml"));
        ExitAppCommand = new RelayCommand(_ => DoExit());
        // v1.0.0 T11: removed UpdateTemplateCommand init — 工具菜单 → 模板更新 删除,
        // 改到 TemplateManagementView 每张模板卡 "更新源码" 按钮。
        ShowAboutCommand = new RelayCommand(_ =>
        {
            var owner = Application.Current?.MainWindow;
            if (owner is null) return;
            AboutDialog.Show(owner, _projectRoot);
        });
        ShowCoursesCommand = new RelayCommand(_ => ShowCourses());
        ShowComfyUIGroupCommand = new RelayCommand(_ => ShowComfyUIGroup());
        ShowDonateQrCommand = new RelayCommand(_ => ShowDonateQr());
        // v1.0.0.x (2026-12-09):帮助窗口 —— 左导航 + 右功能卡片,可一键跳转。
        ShowHelpCommand = new RelayCommand(_ =>
        {
            var owner = Application.Current?.MainWindow;
            if (owner is null) return;
            HelpWindow.Show(owner, OpenHelpTarget);
        });
        // v0.6.9 T7:Ctrl+K 打开 Spotlight popup。MainWindow.xaml.cs 在 OnLoaded 后注入 KeyBinding。
        OpenSpotlightCommand = new RelayCommand(_ => OpenSpotlight());
        CloseSpotlightCommand = new RelayCommand(_ => Spotlight?.Close());
        StatusBar = new StatusBarViewModel(this);
    }

    // v0.6.9 T5:Dashboard 页 VM/View 缓存复用(同 ShowEnvironments 模式),
    // 首次进入自动 refresh,后续进入不重复构造 — VM 内部 SemaSlim 二次去重。
    private void ShowDashboard()
    {
        CurrentSection = MainSection.Dashboard;
        if (_dashboardViewModel is null)
        {
            // App.xaml.cs 总是传非 null dashboardService;null → 测试或极端 wiring 漏接,
            // 抛 InvalidOperationException 让问题立刻显形,而不是 NRE 在后台跑。
            var svc = _dashboardService
                ?? throw new InvalidOperationException(
                    "DashboardService not wired — App.xaml.cs 未在 MainViewModel ctor 传 IDashboardService");
            // v0.6.11+ T3:传 browserLauncher 给「下载地址」区块的「浏览器打开」按钮
            // (Chrome 优先 fallback 默认浏览器,跟组件报告 / OpenBrowser 同一套)。
            // T3 fix:再传 ErrorBanner — clipboard / explorer 失败走主窗口 ErrorBanner 反馈
            // (spec §G8 + §Error Handling)。AppLogger 从 service.Logger 拿(无需重 inject)。
            _dashboardViewModel = new DashboardViewModel(svc, _browserLauncher, ErrorBanner);
            _dashboardView = new DashboardView { DataContext = _dashboardViewModel };
        }
        CurrentView = _dashboardView;
        // fire-and-forget:用户进 tab 立刻看到旧数据(若有)+ 后台拉新。
        // DashboardViewModel.RefreshAsync 内部 try/catch cover 住失败语义(G8 partial failure)。
        _ = _dashboardViewModel.RefreshAsync();
    }

    private void ShowEnvironments()
    {
        CurrentSection = MainSection.Environments;
        if (_environmentsViewModel is null)
        {
            var envRepo = new EnvironmentRepository(_dbFactory);
            // v0.6.14 picker redesign:EnvListVM.OpenInstallNodePicker 弹
            // CatalogEntryPickerDialog 需要 catalogRepo(查 catalog 全表) +
            // nodeRepo(按 env 拉 scanned_nodes)+ versionRepo(查 node_versions per-row
            // version dropdown)。跟 CatalogRefreshService 共用同一份 CatalogCacheStore /
            // 同一 SqliteConnectionFactory → picker 看到的 catalog 跟后台 refresh 同步,
            // scanned_nodes 跟 NodeOperations 读同一份 db。
            var catalogRepo = new CatalogRepository(_catalogCacheStore);
            var nodeRepo = new NodeRepository(_dbFactory);
            var versionRepo = new NodeVersionRepository(_catalogCacheStore);
            _environmentsViewModel = new EnvironmentListViewModel(
                envRepo, _launcher, _envCreator, _baseEnvInstaller, _settings, _profileLoader,
                _envDeleter, _nodeOps, _projectRoot, _requirementsInstaller,
                _baseEnvUninstaller, _requirementsUninstaller,
                _browserLauncher, ErrorBanner, _comfyUiManagerInstaller,
                logger: _logger,                          // v0.6.11+ SDD D1
                catalogRepo: catalogRepo,                 // v0.6.14 picker
                nodeRepo: nodeRepo,                       // v0.6.14 picker
                versionRepo: versionRepo,                 // v0.6.14 T4 per-row version dropdown
                workflowSymlinker: _workflowSymlinker,   // v0.6.19 T10: env-start 后异步 sync workflows
                localNodeBulkInstaller: _localNodeBulkInstaller,  // v1.0.0.x #577
                forgeBaseEnvInstaller: _forgeBaseEnvInstaller);    // v1.0.0.x:Forge BED 跳过 PickerDialog
            // v0.6.22.x:removed templateUpdater arg — 模板更新改到 MainViewModel 上
            // v0.6.11+ SDD D1:wire MainViewModel 反向引用,让 EnvListVM.OpenInstallNodePicker
            // 能拿 _mvm.RestartEnvAsync 当 onInstallSuccess 回调 — 节点装成功时 fire-and-forget
            // 触发 env 重启。T2 加 wiring(T3 才会让 RestartEnvAsync 真正实现重启)。
            _environmentsViewModel.SetMainViewModel(this);
            _environmentsView = EnvironmentsViewFactory is null
                ? new EnvironmentListView { DataContext = _environmentsViewModel }
                : EnvironmentsViewFactory(_environmentsViewModel) as EnvironmentListView;
        }
        CurrentView = _environmentsView;
    }

    // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):删 ShowCatalog() —
    // sidebar 「节点市场」 改走 ShowNodelistView()。Catalog* service(CatalogRepository /
    // CatalogCacheStore / CatalogFetcher)仍保留,供 env-list picker dialog +
    // --auto-refresh-catalog CLI flag + ReloadSettingsAfterWizard CatalogAutoRefresh 用。

    // v0.6.15:本地节点页 — 跟 ShowCatalog 同款懒构造模式。复用 _dbFactory + _nodeOps +
    // _settings + ErrorBanner;envRepo/nodeRepo 每次 Show 时 new(无状态,无需缓存)。
    private void ShowLocalNodes()
    {
        CurrentSection = MainSection.LocalNodes;
        if (_localNodesViewModel is null)
        {
            var envRepo = new EnvironmentRepository(_dbFactory);
            var nodeRepo = new NodeRepository(_dbFactory);
            var localNodeSvc = new LocalNodeService(
                _settings, nodeRepo, envRepo, _nodeOps, logger: _logger);
            var installer = new LocalNodeCopyInstaller(
                envRepo, nodeRepo, _nodeOps, logger: _logger);
            _localNodesViewModel = new LocalNodeListViewModel(
                localNodeSvc, installer, envRepo, nodeRepo, _requirementsInstaller, ErrorBanner);
            _localNodesView = new LocalNodeListView { DataContext = _localNodesViewModel };
        }
        CurrentView = _localNodesView;
        // v1.0.0.x (2026-09-18):首次进入本地节点 view 自动 fire RefreshAsync ———
        // LocalNodeService.ListAsync 读 Settings.LocalNodeDirectory(Catalog 单节点下载目录,
        // 默认 <root>/LocalNodeDownloads;不是批量源 localnodes)→ Items。
        // 否则用户切过来看到空,必须手动点刷新。
        // 跟 LocalModels/Nodelist 同步模式:view 显示 VM 已 cache 数据,fire-and-forget 拉新。
        _ = _localNodesViewModel.RefreshAsync();
    }

    // v0.6.19 T10: 工作流市场页 — 侧栏 8th entry "工作流市场"。
    // 懒构造 WorkflowMarketplaceViewModel(注入共享 HttpClient + 3 个 IWorkflowSource
    // + WorkflowDownloader + WorkflowFilesystemScanner),首次进入触发后台 LoadAsync
    // 并行拉 3 个 source,失败仅 log 不抛。复用同一份 _logger 跟 Settings,让
    // Settings.WorkflowsDirectory 改动下次刷新立刻生效。
    private void ShowWorkflows()
    {
        CurrentSection = MainSection.Workflows;
        if (_workflowMarketplaceViewModel is null)
        {
            // App.xaml.cs 总是传非 null http;null → 测试或极端 wiring 漏接,
            // 抛 InvalidOperationException 让问题立刻显形,而不是 NRE 在后台跑。
            var http = _http
                ?? throw new InvalidOperationException(
                    "HttpClient not wired — App.xaml.cs 未在 MainViewModel ctor 传 HttpClient");
            // YAGNI:3 个 source 全开(默认 IsEnabled=true);Settings 后续如加 toggle 再 gate。
            // 每个 source 注入同一份 http + logger;baseUrl 走默认。
            var marketplace = new WorkflowMarketplaceService(
                new IWorkflowSource[]
                {
                    new CommunityJsonSource(http, logger: _logger),
                    new CivitAiSource(http, logger: _logger),
                    new OpenArtSource(http, logger: _logger),
                },
                logger: _logger,
                httpClient: http);   // v0.6.22 T3: share http with sources for JSON preview fetch
            var downloader = new WorkflowDownloader(http, logger: _logger);
            var scanner = new WorkflowFilesystemScanner(logger: _logger);
            _workflowMarketplaceViewModel = new WorkflowMarketplaceViewModel(
                _settings, marketplace, downloader, scanner, logger: _logger);
            _workflowMarketplaceView = WorkflowMarketplaceViewFactory is null
                ? new WorkflowMarketplaceView { DataContext = _workflowMarketplaceViewModel }
                : WorkflowMarketplaceViewFactory(_workflowMarketplaceViewModel) as WorkflowMarketplaceView;
            // fire-and-forget:首次进入立刻构造 + 后台拉 3 个 source;后续进入复用 VM。
            // LoadAsync 内部 try/catch cover 失败语义 + ErrorBanner 反馈。
            _ = _workflowMarketplaceViewModel.LoadAsync();
        }
        CurrentView = _workflowMarketplaceView;
    }

    // v0.6.20 T9: 模型市场页 — 侧栏 9th entry "模型市场"。
    // 懒构造 ModelMarketplaceViewModel(注入共享 HttpClient + ModelMarketplaceService
    // + ModelDownloader + ModelFilesystemScanner)。DI 注册的所有 service 都是 singleton,
    // 但 ViewModel 本身 lazy 首次构造(同 WorkflowMarketplaceViewModel 模式)— 切走再回来
    // 复用同一份 VM 保留 IsBusy / Models / SelectedVersions 状态。
    // CivitAI/HF sources 状态由 T4 aggregator 内部 IsEnabled filter(t4 spec 设计)——
    // 保持 v0.6.20 单一 source 真活的体验;若以后加 settings toggle,需把
    // CivitAI/HF 改为 IsEnabled 由 settings 控制(此处不动 spec)。
    private void ShowModels()
    {
        CurrentSection = MainSection.Models;
        if (_modelMarketplaceViewModel is null)
        {
            var http = _http
                ?? throw new InvalidOperationException(
                    "HttpClient not wired — App.xaml.cs 未在 MainViewModel ctor 传 HttpClient");
            // v0.6.22+:per-source builder — App.xaml.cs 注入 _httpBuilder 时 factory 拿每个 source 自己的
            // HttpClient(per-source proxy toggle 在此生效)。null 退回 lambda 包 _http — 老测试 / 未注入
            // 时仍用共享 singleton(单 source = 单 client,factory 内的 ResolveProxy 决策只控制"是否
            // 再创建带 proxy 的新 client",不重启时全部 source 共享同 proxy 设置,跟 v0.6.21 行为一致)。
            var builder = _httpBuilder ?? (_ => http);
            // v0.6.21: 通过 ModelSourceFactory 构造所有启用的源(基于 Settings 6 个新字段 +
            // per-source mirror 解析)。Factory 内部 skip disabled source → aggregator 永远只看 enabled。
            // v0.6.22+:builder 决定 per-source HttpClient + proxy 应用。
            var marketplace = new ModelMarketplaceService(
                ModelSourceFactory.CreateAll(_settings, builder, logger: _logger),
                logger: _logger);
            var downloader = new ModelDownloader(http, logger: _logger, civitaiToken: _settings.CivitAiApiToken);
            // v0.6.22+:注入 SettingsRepository 让 model marketplace view 中的 proxy toggle
            // 勾选时立即 Save 到 .manager/settings.json(用户期待持久化)。HttpClient 仍用
            // 共享 singleton (60s timeout + 共享 User-Agent header)。
            _modelMarketplaceViewModel = new ModelMarketplaceViewModel(
                marketplace, downloader, _settings, logger: _logger,
                settingsRepo: _settingsRepo,
                onDownloadToModels: ShowDownloadToModelsDialogAsync,
                downloadsQueue: _downloadsQueueService);
            _modelMarketplaceView = ModelMarketplaceViewFactory is null
                ? new ModelMarketplaceView { DataContext = _modelMarketplaceViewModel }
                : ModelMarketplaceViewFactory(_modelMarketplaceViewModel) as ModelMarketplaceView;
            // fire-and-forget 首次进入后台拉所有启用的 source;后续进入复用 VM。RefreshAsync 内部
            // try/catch cover 失败语义 + ConsoleLog 反馈。VM 端 await *不* 用
            // ConfigureAwait(false) — UI-bound ObservableCollection 需 UI SynchronizationContext。
            _ = _modelMarketplaceViewModel.RefreshAsync();
        }
        CurrentView = _modelMarketplaceView;
    }

    // v1.0.0 T52: 模型下载菜单 — clipboard JSON import (复用 T51 ShowDownloadToModelsDialogAsync)
    private DownloadsViewModel? _downloadsViewModel;
    private DownloadsView? _downloadsView;
    // v1.0.0.x (2026-09-19) T52 v2 task 9:DownloadsQueueService + Repository 在 ctor 末尾懒构造;
    // ShowDownloadToModelsDialogAndEnqueueAsync overload 不调,留给 T10 EnqueueVersionCommand
    // 决定 wire。本 task 仅构造 + 暴露,不动 DownloadsViewModel ctor(Ruling 9 解耦)。
    private DownloadsRepository? _downloadsRepository;
    private DownloadsQueueService? _downloadsQueueService;
    // v1.0.0.x (2026-11-03) T12:MCP server 窄控制面 ——
    // App.xaml.cs 注入,原样转发给 SettingsViewModel(Settings 页的「启用 MCP」开关用)。
    // 可空:测试 ctor 不传 ⇒ Settings 页只写 settings + 状态文本,不假装启停成功。
    private readonly IMcpServerControl? _mcpControl;

    /// <summary>
    /// v1.0.0 T52:构造 <see cref="DownloadsView"/> 的工厂 hook。
    /// 默认 new 真实 View;测试可注入 stub 返回,绕开 WPF STA 初始化。
    /// </summary>
    internal Func<DownloadsViewModel, object?>? DownloadsViewFactory { get; set; }

    private void ShowDownloads()
    {
        CurrentSection = MainSection.Downloads;
        if (_downloadsViewModel is null)
        {
            // v1.0.0.x (2026-09-22) T52 v3 直链真名修复:resolveImport 改成真实 resolver —
            // 复制 ShowModels 的 ModelSourceFactory + per-source HttpClient 模式,让粘贴 URL
            // (civitai.com/models/{id} / huggingface.co/{owner}/{repo}) 走 IModelSource.GetByIdAsync
            // 拉真实 ModelEntry;直链路径(/api/download/models/{id})复用同套 source 拉详情后
            // 自动入队,标题用 CivitAI 真名而不是 "CivitAI #{modelId}"。
            var http = _http
                ?? throw new InvalidOperationException(
                    "HttpClient not wired — App.xaml.cs 未在 MainViewModel ctor 传 HttpClient");
            var builder = _httpBuilder ?? (_ => http);
            var sources = ModelSourceFactory.CreateAll(_settings, builder, logger: _logger);
            var logger = _logger;
            var settings = _settings;
            async Task<ModelEntry?> ResolveImportAsync(string url)
            {
                var parsed = ModelUrlParser.Parse(url);
                if (parsed is null) return null;
                // 直链 /api/download/models/{id} 也走同套 source — 复用 GetByIdAsync 拉真实 title/kind/versions,
                // caller 拿到 entry 后走 EnqueueVersionCommand(Dialog 默认 kind=entry.Kind,文件名
                // 走 ModelDownloader 路径模板 "<modelsDir>/<kind>/<modelSlug>-<id8>/<versionSlug>-<vid8>/<file>")。
                var src = sources.FirstOrDefault(s => s.SourceKind == parsed.Value.source);
                if (src is null)
                {
                    logger?.Warn("downloads-resolver",
                        $"source {parsed.Value.source} 未启用或被禁用,identifier={parsed.Value.identifier}");
                    return null;
                }
                var id = parsed.Value.identifier.StartsWith(ModelUrlParser.CivitAiDownloadMarker, StringComparison.Ordinal)
                    ? parsed.Value.identifier[ModelUrlParser.CivitAiDownloadMarker.Length..]
                    : parsed.Value.identifier;
                try
                {
                    return await src.GetByIdAsync(id, CancellationToken.None).ConfigureAwait(true);
                }
                catch (HttpRequestException ex)
                {
                    logger?.Warn("downloads-resolver",
                        $"GET {parsed.Value.source}/{id} 失败: {ex.Message}");
                    return null;
                }
            }
            _downloadsViewModel = new DownloadsViewModel(
                queue: _downloadsQueueService!,
                resolveImport: ResolveImportAsync,
                showDialog: (m, v) => ShowDownloadToModelsDialogAndEnqueueAsync(m, v),
                settings: _settings);
            _downloadsView = DownloadsViewFactory is null
                ? new DownloadsView { DataContext = _downloadsViewModel }
                : DownloadsViewFactory(_downloadsViewModel) as DownloadsView;
        }
        CurrentView = _downloadsView;
    }

    /// <summary>
    /// v1.0.0 T51:被 ModelMarketplaceViewModel.DownloadToModelsCommand 触发。
    /// 构造 dialog + ShowDialog()(阻塞模态)。
    /// DownloadToModelsDialogFactory 优先 — 测试注入 stub。
    /// 失败走 dialog 内 ErrorMessage + 重试按钮(不进 toast)。
    /// </summary>
    public async Task ShowDownloadToModelsDialogAsync(ModelEntry model, ModelVersionEntry version)
    {
        var http = _httpBuilder?.Invoke(null) ?? new HttpClient();
        try
        {
            // 局部 downloader factory — dialog 关了 HttpClient 释放
            var downloaderFactory = () => new ModelDownloader(
                http, logger: _logger, civitaiToken: _settings.CivitAiApiToken);

            var vm = new DownloadToModelsDialogViewModel(
                model, version, _settings.DefaultModelsDirectory,
                downloaderFactory: downloaderFactory,
                logger: _logger,
                civitaiToken: _settings.CivitAiApiToken);

            var dlg = DownloadToModelsDialogFactory is null
                ? new DownloadToModelsDialog(vm) { Owner = Application.Current.MainWindow }
                : DownloadToModelsDialogFactory(vm);
            dlg.ShowDialog();  // 模态阻塞
        }
        finally
        {
            // 注:不能 dispose http — Dialog 关了后台 downloader 还在跑(http 已 fire-and-forget)。
            // HttpClient lifetime 由 App.xaml.cs 持有的 _http singleton 管理,不在这里释放。
            // (如未来要 dispose,需配合 _downloaderFactory 接受 Func<HttpClient> 而非闭包)
        }
    }

    /// <summary>v1.0.0.x (2026-09-19) T52 v2 task 9:弹 T51 Dialog 拿用户选的 kind + mode。
    /// mode = Enqueue → 调用方(EnqueueVersionCommand, T10 wire)走 _downloadsQueueService.Enqueue
    /// mode = Download → 调用方走 ShowDownloadToModelsDialogAsync 旧 path
    /// mode = Cancel → 调用方无操作
    /// Dialog 默认 SelectedMode = Enqueue(T52 v2 UX 决策,见 T51 task 8)。
    /// 单一职责:本 overload 只弹 dialog + 返 tuple,**不**做 Enqueue/StartDownload —
    /// 留给 T10 EnqueueVersionCommand 决定 wire。
    /// HTTP client:每次 new 短命 HttpClient(30min timeout),不复用 _httpBuilder 共享
    /// singleton — 见 ctor 末尾 lazy init 注释,跟 ctor 内 downloadAsync delegate 同款模式。
    /// <para>v1.0.0.x (2026-09-22) T52 v5 task 3:返 4-tuple 多带 subfolder / fileName —
    /// 让调用方(<see cref="DownloadsViewModel"/>)直接透传到 <see cref="Services.ModelsPathHelper.BuildTargetPath"/>,
    /// 避免回声 SummaryDialog 的 Subfolder / CustomFileName 后实际下载路径跟用户预览不一致。</para>
    /// </summary>
    public async Task<(ModelKind kind, DownloadToModelsDialogViewModel.DownloadMode mode,
        string subfolder, string fileName)> ShowDownloadToModelsDialogAndEnqueueAsync(
        ModelEntry model, ModelVersionEntry version)
    {
        var dialogVm = new DownloadToModelsDialogViewModel(
            model, version, _settings.DefaultModelsDirectory ?? "",
            downloaderFactory: () => new ModelDownloader(
                new HttpClient { Timeout = TimeSpan.FromMinutes(30) },
                logger: _logger,
                civitaiToken: _settings.CivitAiApiToken),
            logger: _logger,
            civitaiToken: _settings.CivitAiApiToken);
        // 镜像现有 ShowDownloadToModelsDialogAsync 模式 — DownloadToModelsDialog ctor 内部
        // 已设 DataContext = vm + 订阅 vm.Closed,这里不显式指定 DataContext。
        var dialog = new DownloadToModelsDialog(dialogVm)
        {
            Owner = Application.Current?.MainWindow,
        };

        var ok = dialog.ShowDialog() == true;
        if (!ok)
        {
            return (ModelKind.Unknown, DownloadToModelsDialogViewModel.DownloadMode.Cancel, "", "");
        }

        var kind = dialogVm.SelectedKindOption?.Kind ?? ModelKind.Checkpoint;
        return (kind, dialogVm.SelectedMode, dialogVm.Subfolder, dialogVm.CustomFileName);
    }

    // v1.0.0 T8: 模板管理页 — 侧栏 9th entry "模板管理"。跟 ShowLocalNodes
    // 同款懒构造模式。首次进入 new VM(从 Settings.Templates 拷贝列表),
    // View 由 T9 factory 注入(默认 new TemplateManagementView);
    // 切走再回来复用同一份 VM 保留编辑状态/选中行/滚动位置。
    // editTemplateFactory = null → VM ctor 自建 EditTemplateDialogViewModel 替身;
    // updater 由 App.xaml.cs 注入 templateSourceUpdater(T11 wiring)。
    private void ShowTemplateManagement()
    {
        CurrentSection = MainSection.Templates;
        if (_templateManagementViewModel is null)
        {
            _templateManagementViewModel = new TemplateManagementViewModel(
                _settings,
                editTemplateFactory: null,
                updater: _templateSourceUpdater,
                logger: _logger);
            _templateManagementView = TemplateManagementViewFactory is null
                ? new TemplateManagementView { DataContext = _templateManagementViewModel }
                : TemplateManagementViewFactory(_templateManagementViewModel);
        }
        CurrentView = _templateManagementView;
    }

    /// <summary>v1.0.0.x feat/nodelist-redesign:打开节点列表目录 view ——
    /// 显示 NodesList + Nodesdetail,DownloadAndIngestCommand 一键下载+入库。
    /// v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):sidebar 入口改绑此方法
    /// 替代原 ShowCatalog;同步设 CurrentSection=MainSection.Nodelist(status bar 显示「节点市场」,
    /// 之前漏设是 T41/T42 时的 bug,本 fix 顺手补)。
    /// v1.0.0.x (2026-09-15) T43+user 「空路径自动 seed」:首次进入若 Settings.NodelistDirectory
    /// 空,VM 自动 seed 到 <projectRoot>/nodelist(直接放 custom-node-list.json,
    /// 不嵌 nodeslist 子目录,跟 staging 发布版根目录对齐)。</summary>
    private void ShowNodelistView()
    {
        CurrentSection = MainSection.Nodelist;
        // 缓存模式:VM + View 都懒构造一次(同 ShowLocalModels / ShowTemplateManagement);
        // 切走再回来保留 IngestCommand / StatusText / SearchText 等 VM 状态。
        if (_nodelistViewModel is null)
        {
            // v1.0.0.x (2026-09-15) feat/nodelist-source-config:host/token 全部从 SQLite
            // nodelist_source_config 表读(SSoT),Settings 不再分 GitHub/Custom 二选一。
            // defaultDirectory 兜底 <projectRoot>/nodelist(VM 永远有非空 fallback)。
            // onConfiguredDirectoryChanged 在用户改路径时同步写回 Settings(下次启动记住)。
            _nodelistViewModel = new NodelistViewModel(
                _nodelistDownloader!, _nodelistIngestor!, _nodelistRepo!,
                defaultDirectory: Path.Combine(_projectRoot, "nodelist"),
                onConfiguredDirectoryChanged: dir => _settings!.NodelistDirectory = dir,
                sourceConfig: _nodelistSourceConfig,
                // v1.0.0.x (2026-09-18):NodelistViewModel ctor 自动 fire ReloadAsync
                // 需要 logger 落 ctor ReloadAsync 失败日志。可空保留向后兼容。
                logger: _logger,
                // v1.0.0.x (2026-09-15) T43g+user:详情 Action Bar 3 个 button 依赖的 service。
                // MainViewModel 已在 ctor 注入,这里透传给 VM(避免 VM 自己再 DI 一遍)。
                browserLauncher: _browserLauncher,
                envRepo: _envRepo,
                nodeOps: _nodeOps,
                // v1.0.0.x (2026-09-16) T43i.5+user「下载到本地是下载到本地的节点 LocalNodes 下面」:
                // 「💾 下载到本地」按钮从 _settings.LocalNodeDirectory 读目标目录。
                settings: _settings,
                // v1.0.0.x (2026-09-16) T43i.6+user「激活 venv + 在 venv 中执行 pip install」:
                // 「📥 一键安装」步骤 2 接 InstallNodeRequirementsAsync,在 env 自己的 venv
                // python 里跑 pip install -r requirements.txt。
                requirementsInstaller: _requirementsInstaller);
            _nodelistViewModel.NodelistDirectory = _settings!.NodelistDirectory;
            var cfg = _nodelistSourceConfig!.Get();
            _nodelistViewModel.Host = cfg.ServerUrl;
            _nodelistViewModel.Token = cfg.ApiToken;
        }
        if (_nodelistView is null || !_nodelistView.IsLoaded)
        {
            _nodelistView = new NodelistView { DataContext = _nodelistViewModel };
        }
        CurrentView = _nodelistView;
        // v1.0.0.x T43+user 「空路径自动 seed」:首次进节点市场若 NodelistDirectory 空
        // 自动从网络下载默认 custom-node-list.json 并入库(fire-and-forget,不等完成
        // 也能看 UI;StatusText 实时更新)。VM 内部用 IsBusy 防重复触发。
        _ = _nodelistViewModel.EnsureSeededAsync();
    }

    /// <summary>
    /// v0.6.21 T4: 强制刷新模型市场 — 用户在 Settings 改完 source 启用 / 镜像 URL / token 后
    /// 通过 [立即刷新模型市场] 按钮触发,丢弃缓存的 VM/View,跳到模型市场 tab + 重新构造
    /// VM 并触发后台 RefreshAsync。
    ///
    /// 不重用现有 _modelMarketplaceViewModel 实例(避免缓存的 ShowOnlyCivitai /
    /// ShowOnlyHuggingFace 状态粘性),改用 lazy-cache 模式:丢弃旧 VM 引用,下次 ShowModels
    /// 构造新的。
    /// </summary>
    public void RefreshModelMarketplace()
    {
        _modelMarketplaceViewModel = null;  // force re-construct on next ShowModels call
        _modelMarketplaceView = null;
        ShowModelsCommand.Execute(null);
        _ = _modelMarketplaceViewModel?.RefreshAsync();
    }

    /// <summary>
    /// v1.0.0.x (2026-08-29):Forge env 创建成功后,弹「去设置」提示框用户点选「去设置」时调用 —
    /// 切换到 Settings section + 等 SettingsView Loaded 后调
    /// <see cref="SettingsView.JumpToForgePaths"/> scroll/highlight Forge 模型目录。
    ///
    /// <para>
    /// 由 <see cref="EnvironmentListViewModel"/> 在用户选「去设置」时调。
    /// 关键时序:
    /// </para>
    /// <list type="number">
    /// <item>ShowSettings() 构造 SettingsView + 设 CurrentView → MainWindow ContentControl 切到 SettingsView</item>
    /// <item>SettingsView 加载完成后触发 Loaded event → JumpToForgePaths</item>
    /// <item>JumpToForgePaths 内部 scroll + 2s 高亮 + afterShown 回调(目前 no-op)</item>
    /// </list>
    ///
    /// <para>
    /// 早期版本(2026-08-29 eab383d)在 afterShown 里调
    /// <c>ForgeExtraModelPathsYamlGenerator.EnsureWritten</c> 重写 yaml —— 已撤回,
    /// Forge fork 不读 yaml(实测 grep 整个 ForgeUI 目录零引用),Settings 改动由下次
    /// <see cref="ProcessLauncher.BuildStartCommand"/> 读 settings.ForgePaths 派生
    /// --*dir CLI arg 自动反映。
    /// </para>
    /// </summary>
    /// <param name="env">刚创建成功的 Forge env(目前未直接使用,保留参数为未来 hook)。</param>
    internal void OpenSettingsAndJumpToForgePaths(Environment env)
    {
        if (env is null) return;
        // ShowSettings 切 CurrentSection + 构造 / 复用 SettingsView。
        ShowSettings();
        // CurrentView 在 ShowSettings 末尾被设 — 拿到刚构造(或复用)的 SettingsView 实例。
        if (CurrentView is SettingsView sv)
        {
            // 用 local handler + 自身引用 self-unsubscribe 模式 — Loaded 触发一次
            // 立即 unsubscribe,避免重复触发。早期版本在 afterShown 里调 yaml 重写
            // — 已撤回(Forge fork 不读 yaml),回调目前 no-op。
            RoutedEventHandler? handler = null;
            handler = (s, e) =>
            {
                sv.Loaded -= handler;
                sv.JumpToForgePaths(afterShown: () => { });
            };
            sv.Loaded += handler;
        }
    }

    private void ShowSettings()
    {
        CurrentSection = MainSection.Settings;
        // v0.6.9 T7:缓存 VM — Spotlight 切到 SettingsSection 时 ScrollToSection 必须命中
        // 当前 View 的 DataContext(同一份 VM),否则新 new 的 VM 没人订阅 SectionScrollRequested。
        if (_settingsViewModel is null)
        {
            _settingsViewModel = new SettingsViewModel(
                _settingsRepo, _gitProxy, new PythonInterpreterValidator(), _settings, _themeService,
                // v1.0.0.x:用户改 Settings.EnvsDir 后,scan 新目录 auto-import marker-based envs。
                // EnvsDir 是相对路径,跟 EnvCreatorService 一致锚到 _projectRoot。
                onEnvsDirSaved: async envsDirRel =>
                {
                    var envsDirAbs = string.IsNullOrWhiteSpace(envsDirRel)
                        ? ""
                    : Path.Combine(_projectRoot, envsDirRel);
                    if (_envRepo is null) return;
                    _ = await new EnvDirectoryScanner(_envRepo).ScanAsync(envsDirAbs);
                },
                // v1.0.0.x #589:env → localnodes sync — 共享注入的 sync service + env repo。
                envRepo: _envRepo,
                syncService: _localNodeSyncService,
                // v1.0.0.x:SettingsView「下载到本地节点目录」按钮依赖 — 共享 App 注入的实例。
                commonNodeInstaller: _commonNodeInstaller,
                // v1.0.0.x (2026-09-05) feat/nodelist-directory:NodeListScanner 注入
                nodeListScanner: _nodeListScanner,
                nodelistSync: _nodelistSync,
                // v1.0.0.x feat/nodelist-directory:NodeRepoQueryService
                nodeRepoQuery: _nodeRepoQuery,
                // v1.0.0.x feat/nodelist-directory:EnvsRoot = ComfyUI 安装根
                // (= _projectRoot,Release 模式 = exe 目录)。
                envsRoot: _projectRoot,
                // v1.0.0.x (2026-09-15) feat/nodelist-source-config:SaveCommand 镜像写 +
                // ScanNodeListAsync 读 SQLite nodelist_source_config。
                nodelistSourceConfig: _nodelistSourceConfig,
                // v1.0.0.x (2026-11-03) T12:MCP server 窄控制面 ——
                // App.xaml.cs 注入的 adapter 原样传给 SettingsViewModel(Settings 页开关用)。
                mcpControl: _mcpControl,
                // v1.0.0.x (2026-11-29):Python 多版本下载 —— 用 app 的共享 HttpClient
                // 工厂构造(若有);没有就 downloader 自己 new。projectRoot = _projectRoot。
                pythonVersionDownloader: new PythonVersionDownloader(
                    _projectRoot, logger: _logger));
            CurrentView = SettingsViewFactory is null
                ? new SettingsView { DataContext = _settingsViewModel }
                : SettingsViewFactory(_settingsViewModel) as SettingsView;
        }
        else
        {
            CurrentView = SettingsViewFactory is null
                ? new SettingsView { DataContext = _settingsViewModel }
                : SettingsViewFactory(_settingsViewModel) as SettingsView;
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-03) T33:批量更新只显示 ComfyUI 模板 env —— 跟 4 处既有判定
    /// (<see cref="ComfyUI.Manager.Models.Environment.ComfyUiManagerButtonVisible"/> /
    /// <see cref="ComfyUI.Manager.Models.Environment.NodeManagementButtonVisible"/> /
    /// <see cref="ComfyUI.Manager.Models.Environment.LocalNodesButtonVisible"/>)
    /// 100% 一致。原因:
    /// - bulk update 的 "基础环境" + "ComfyUI-Manager" 跟 node-level update 都需要
    ///   <c>custom_nodes/</c> 目录 + ComfyUI-Manager 节点(只 ComfyUI 模板有)
    /// - Forge 用 <c>extensions/</c>(非 <c>custom_nodes/</c>),env-level + ComfyUI-Manager
    ///   item 跑不通,反而对 Forge RootPath 跑 git pull 有副作用
    /// - HunyuanVideo / CogVideoX / HivisionIDPhotos / OpenVoice 完全没 ComfyUI 源,
    ///   bulk update 跑下来 2 条 env-level item 全 skipped,UI 噪音
    /// 镜像既有 <c>OrdinalIgnoreCase</c> 宽松比较风格(防手工改 settings 写成 "comfyui")。
    /// </summary>
    private List<EnvRow> LoadBulkUpdateEnvRows()
    {
        if (_envRepo is null) return new List<EnvRow>();
        return _envRepo.ListAll()
            .Where(env => string.Equals(env.TemplateKind, "ComfyUI", StringComparison.OrdinalIgnoreCase))
            .Select(env => new EnvRow(env.Id, env.Name, env.Status ?? "stopped"))
            .ToList();
    }

    private void OpenBulkUpdate()
    {
        CurrentSection = MainSection.BulkUpdate;
        if (_bulkUpdateViewModel is null)
        {
            // v0.6.18:inline 模式(替代原 BulkUpdateDialog 弹窗)。VM 在 lazy 路径上构造一次,
            // 后续进入复用同一份,保留 IsBusy + Rows + Summary。EnvRows 每次进入刷新一次
            // —— 用户可能新建 / 删除 env,缓存的 list 不会自动跟。
            // v0.6.18.1:VM 现在也拉每个 env 的 scanned_nodes 填 AvailableNodes,
            // 所以 ctor 需要 NodeRepository;两次进入(Lazy / Reuse)都新建一份 NodeRepository,
            // 因为它本身只是 thin wrapper over SqliteConnectionFactory,无状态。
            // v1.0.0.x (2026-09-03) T33:helper LoadBulkUpdateEnvRows() 过滤
            // non-ComfyUI-template env(只 ComfyUI kind 显示)。
            var nodeRepo = new NodeRepository(_dbFactory);
            _bulkUpdateViewModel = new BulkUpdateViewModel(_orchestrator, nodeRepo);
            var envRows = LoadBulkUpdateEnvRows();
            _bulkUpdateViewModel.LoadEnvs(envRows, nodeRepo);
            _bulkUpdateView = BulkUpdateViewFactory is null
                ? new BulkUpdateView { DataContext = _bulkUpdateViewModel }
                : BulkUpdateViewFactory(_bulkUpdateViewModel) as BulkUpdateView;
        }
        else
        {
            // 复用 VM 时刷新 env 列表 —— 用户在 env 页新建 / 删除后回到这里应该看到最新。
            // AvailableNodes 也会自动重算(env 选中状态变化触发)。
            // v1.0.0.x (2026-09-03) T33:同样用 LoadBulkUpdateEnvRows() 过滤。
            var nodeRepo = new NodeRepository(_dbFactory);
            var envRows = LoadBulkUpdateEnvRows();
            _bulkUpdateViewModel.LoadEnvs(envRows, nodeRepo);
        }
        CurrentView = _bulkUpdateView;
    }

    private void ShowSystemStatus()
    {
        CurrentSection = MainSection.SystemStatus;
        // SystemStatusViewModel 构造时自动 RefreshAsync()(用户进 tab 立即看到数据)
        CurrentView = new SystemStatusView
        {
            DataContext = new SystemStatusViewModel(
                _systemInfoCollector,
                // v1.0.0.x (2026-11-05):顺带给「该装哪个 pytorch 版本」——按推荐 tag
                // 查 download.pytorch.org 的 wheel 索引,取该 tag 上真正能装的最高版本。
                _http is null ? null : new PyTorchTorchWheelIndex(_http)),
        };
    }

    // v1.0.0 T11: removed UpdateTemplateAsync — 工具菜单 → 模板更新 删除,
    // TemplateManagementViewModel.UpdateSourceCommand 直接调 TemplateSourceUpdater。

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);  // 目录不存在先建(OpenLogFolder 适用)
            if (OpenFolderOverride is not null) { OpenFolderOverride(path); return; }
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // log 到 ErrorBanner 不抛(用户原话没要弹窗)
            ErrorBanner.Add("open-folder", $"打开文件夹失败:{ex.Message}", ErrorSeverity.Warn);
        }
    }

    /// <summary>
    /// 打开 ComfyUI 配置文件。filename: "comfy.settings.json" 或 "extra_model_paths.yaml"。
    /// 路径解析按文件名分支:
    /// - comfy.settings.json 永远在 ComfyUI 根目录下 user/default/(shared layout → env.ComfyuiSource,否则 → env-root/ComfyUI)。
    /// - extra_model_paths.yaml 永远在 env-root/(跟 layout 无关;DB 列 Environment.ExtraModelPathsYaml 记精确路径)。
    /// </summary>
    private void OpenComfyConfigFile(string filename)
    {
        var env = CurrentEnvironmentsViewModel?.Selected;
        if (env is null) return;

        string path;
        if (filename == "comfy.settings.json")
        {
            // comfy.settings.json 永远在 ComfyUI 安装根下 user/default/。
            // 🔴 v1.0.0.x (2026-11-05):根路径改用 ProcessLauncher.ResolveComfyUiRoot ——
            //    跟 env 启动时**写 locale** 用的必须是同一个解析器。旧实现硬编码
            //    `<env-root>/ComfyUI`,而 v1.0.0 T4 起 env-create 把模板内容**平铺**复制到
            //    env 根(ComfyUITemplate/main.py),启动器也跟着写到 <env-root>/user/default/
            //    ⇒ 两处各指一个文件,用户设了语言却打不开 / 看不到变化。
            var comfyuiRoot = ProcessLauncher.ResolveComfyUiRoot(env, ResolveEntryFileFor(env));
            path = System.IO.Path.Combine(comfyuiRoot, "user", "default", "comfy.settings.json");
        }
        else
        {
            // extra_model_paths.yaml 永远在 <env-root>/,跟 layout 无关。
            // DB 列 Environment.ExtraModelPathsYaml 已经记录了精确路径。
            path = env.ExtraModelPathsYaml
                ?? Path.Combine(env.RootPath, "extra_model_paths.yaml");
        }

        if (EnsureFileExistsOverride is not null)
        {
            EnsureFileExistsOverride(path);
        }
        else
        {
            EnsureFileExists(path);
        }

        if (ProcessStartOverride is not null)
        {
            ProcessStartOverride(path);
        }
        else
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-11-05):给 <see cref="ProcessLauncher.ResolveComfyUiRoot"/> 派生入口脚本路径。
    ///
    /// <para>优先用 env 自己的模板快照(<c>EntryScript</c>),没有快照时按「ComfyUI 模板在
    /// env 根下平铺」的约定取 <c>main.py</c>。这里只用来<b>定位目录</b>(取父目录),
    /// 文件不必真实存在 —— 用户可能想在启动前先看一眼配置。</para>
    /// </summary>
    private static string ResolveEntryFileFor(Environment env)
    {
        if (!string.IsNullOrWhiteSpace(env.RootPath))
        {
            var entryScript = env.TemplateConfigSnapshot?.EntryScript;
            if (!string.IsNullOrWhiteSpace(entryScript))
                return System.IO.Path.Combine(env.RootPath, entryScript);
            return System.IO.Path.Combine(env.RootPath, "ComfyUI", "main.py");
        }
        // RootPath 为空(理论上不该发生)—— 交给 ResolveComfyUiRoot 走 ComfyuiSource 分支。
        return string.IsNullOrWhiteSpace(env.ComfyuiSource)
            ? "main.py"
            : System.IO.Path.Combine(env.ComfyuiSource, "main.py");
    }

    /// <summary>
    /// 确保文件存在。comfy.settings.json 不存在 → 写 "{}"。
    /// extra_model_paths.yaml 不存在 → 写 placeholder(UTF-8 BOM,Windows Notepad 才能正常显示中文注释)。
    /// </summary>
    private void EnsureFileExists(string path)
    {
        if (File.Exists(path)) return;
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        if (path.EndsWith("comfy.settings.json", StringComparison.OrdinalIgnoreCase))
        {
            File.WriteAllText(path, "{}");
        }
        else
        {
            File.WriteAllText(path, "# ComfyUI Models 路径配置\n# 编辑 base_directory 指向全局默认 Models 目录(配合 Settings.DefaultModelsDirectory)\n", System.Text.Encoding.UTF8);
        }
    }

    private void DoExit()
    {
        if (ExitAppOverride is not null) { ExitAppOverride(); return; }
        Application.Current?.Shutdown();
    }

    private void ShowDonateQr()
    {
        if (ShowDonateQrOverride is not null) { ShowDonateQrOverride(); return; }
        var owner = Application.Current?.MainWindow;
        if (owner is null) return;
        DonateQrWindow.Show(owner, _projectRoot);  // 非模态独立窗口
    }

    private void ShowCourses()
    {
        if (ShowCoursesOverride is not null) { ShowCoursesOverride(); return; }
        var owner = Application.Current?.MainWindow;
        if (owner is null) return;
        ComfyUICoursesWindow.Show(owner);  // v1.0.0:顶级 dropdown "ComfyUI 课程" 独立窗口
    }

    private void ShowComfyUIGroup()
    {
        if (ShowComfyUIGroupOverride is not null) { ShowComfyUIGroupOverride(); return; }
        var owner = Application.Current?.MainWindow;
        if (owner is null) return;
        ComfyUIGroupQrWindow.Show(owner, _projectRoot);  // v1.0.0:顶级 dropdown "ComfyUI 群组" 独立窗口
    }

    private void SaveUiPreferences(UiPreferencesService svc)
    {
        // 收集当前 prefs(Window 尺寸 / LastSelectedEnvId 在 MainWindow code-behind 维护 —
        // 这里简化为只写 prefs.LastViewName,MainWindow.Closing 覆盖完整版)
        var prefs = new UiPreferences { LastViewName = ResolveCurrentViewName() };
        string path;
        if (SaveUiPreferencesDialogOverride is not null)
        {
            path = svc.DefaultPath;
            if (!SaveUiPreferencesDialogOverride(path, prefs)) return;
        }
        else
        {
            var dlg = new SaveFileDialog
            {
                Filter = "JSON (*.json)|*.json",
                FileName = "ui-preferences.json",
                InitialDirectory = Path.GetDirectoryName(svc.DefaultPath),
            };
            if (dlg.ShowDialog() != true) return;
            path = dlg.FileName;
        }
        svc.SaveToFile(path, prefs);
    }

    private void LoadUiPreferences(UiPreferencesService svc)
    {
        string path;
        if (LoadUiPreferencesDialogOverride is not null)
        {
            path = svc.DefaultPath;
            if (!LoadUiPreferencesDialogOverride(path)) return;
        }
        else
        {
            var dlg = new OpenFileDialog
            {
                Filter = "JSON (*.json)|*.json",
                InitialDirectory = Path.GetDirectoryName(svc.DefaultPath),
            };
            if (dlg.ShowDialog() != true) return;
            path = dlg.FileName;
        }
        svc.LoadFromFile(path);  // 触发 Loaded 事件,订阅者应用
    }

    private string? ResolveCurrentViewName()
    {
        if (CurrentView is null) return null;
        var t = CurrentView.GetType().Name;
        return t switch
        {
            "DashboardView"       => "Dashboard",
            "EnvironmentListView" => "Environments",
            // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):CatalogView →
            // NodelistView,持久化名同步改 "Nodelist"(SidebarInfParser 解析 + UiPreferences
            // 序列化都依赖此返回值)。
            "NodelistView"        => "Nodelist",
            "SettingsView"        => "Settings",
            "SystemStatusView"    => "SystemStatus",
            // v1.0.0.x (2026-12-05) 修复:下面 6 个页面之前落到 default 分支返回类名
            // (如 "TemplateManagementView"),而 RestoreLastView 的 switch 期望 "Templates"
            // → 恢复时匹配不上,重启永远回落 Dashboard。补齐映射后与恢复端一一对应。
            "TemplateManagementView" => "Templates",
            "ModelMarketplaceView"   => "Models",
            "DownloadsView"          => "Downloads",
            "LocalNodeListView"      => "LocalNodes",
            "BulkUpdateView"         => "BulkUpdate",
            "WorkflowMarketplaceView" => "Workflows",
            _                     => t,
        };
    }

    /// <summary>
    /// v1.0.0.x (2026-12-05):<see cref="ResolveCurrentViewName"/> 的公开包装,
    /// 供 MainWindow.OnClosing 写回 ui-preferences 时读取**当前**页面
    /// (之前写的是启动时的旧值,导致重启恢复不到最新页面)。
    /// </summary>
    public string? ResolveCurrentViewNamePublic() => ResolveCurrentViewName();

    // ============ v0.6.9 T7 Spotlight UI 集成 ============

    /// <summary>
    /// 懒构造的 Spotlight VM。XAML 侧 <c>SpotlightSearchBox.DataContext</c>
    /// 绑这个属性,首次访问时才 new(避免 App 启动时同步 BuildAsync 阻塞)。
    /// </summary>
    public SpotlightSearchViewModel? Spotlight
    {
        get
        {
            if (_spotlightVm is null && _globalSearchService is not null)
            {
                _spotlightVm = new SpotlightSearchViewModel(
                    _globalSearchService,
                    target => NavigateToTargetAsync(target));
                // v1.0.0.x (2026-12-03) 修复:Ctrl+K 浮层无响应 ——
                // 之前懒构造,但 XAML 绑定在第一次读取后就固定了引用;
                // 若构造发生在绑定之后,浮层绑的还是 null 的旧值。
                // 现在构造时补一次通知,保证绑定拿到实例。
                RaisePropertyChanged(nameof(Spotlight));
            }
            return _spotlightVm;
        }
    }

    /// <summary>测试用:获取当前缓存的 Spotlight VM(若有)。</summary>
    internal SpotlightSearchViewModel? CurrentSpotlightViewModel => _spotlightVm;

    // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):删 CurrentCatalogViewModel
    // test seam(CatalogViewModel 已删)。

    /// <summary>测试用:获取当前缓存的 Settings VM(若有)。</summary>
    internal SettingsViewModel? CurrentSettingsViewModel => _settingsViewModel;

    /// <summary>测试用:获取当前缓存的 BulkUpdate VM(若有),验证 OpenBulkUpdate 复用同一实例。</summary>
    internal BulkUpdateViewModel? CurrentBulkUpdateViewModel => _bulkUpdateViewModel;

    /// <summary>
    /// v1.0.0.x (2026-12-09):帮助窗口「打开」按钮的路由分发。
    /// 主页面 = section 名;window:* = 独立窗口;cmd:* = 菜单命令。
    /// 未知 key 静默忽略(帮助页数据与代码不同步时不应崩)。
    /// </summary>
    private void OpenHelpTarget(string routeKey)
    {
        if (string.IsNullOrWhiteSpace(routeKey)) return;

        if (routeKey.StartsWith(HelpRouteTarget.WindowPrefix, StringComparison.Ordinal))
        {
            var owner = Application.Current?.MainWindow;
            if (owner is null) return;
            switch (routeKey.Substring(HelpRouteTarget.WindowPrefix.Length))
            {
                case "About": AboutDialog.Show(owner, _projectRoot); break;
                case "Courses": ShowCourses(); break;
                case "Group": ShowComfyUIGroup(); break;
                case "Donate": ShowDonateQr(); break;
            }
            return;
        }

        if (routeKey.StartsWith(HelpRouteTarget.CommandPrefix, StringComparison.Ordinal))
        {
            switch (routeKey.Substring(HelpRouteTarget.CommandPrefix.Length))
            {
                case "OpenProjectFolder": OpenProjectFolderCommand.Execute(null); break;
                case "OpenLogFolder": OpenLogFolderCommand.Execute(null); break;
                case "OpenComfySettingsJson": OpenComfySettingsJsonCommand.Execute(null); break;
                case "OpenExtraModelPathsYaml": OpenExtraModelPathsYamlCommand.Execute(null); break;
                case "Spotlight": OpenSpotlightCommand.Execute(null); break;
            }
            return;
        }

        // 主页面:复用已有命令(section 名与 ResolveCurrentViewName 的产出保持一致)。
        switch (routeKey)
        {
            case "Dashboard": ShowDashboardCommand.Execute(null); break;
            case "Environments": ShowEnvironmentsCommand.Execute(null); break;
            case "Nodelist": ShowNodelistViewCommand.Execute(null); break;
            case "Workflows": ShowWorkflowsCommand.Execute(null); break;
            case "Models": ShowModelsCommand.Execute(null); break;
            case "Templates": ShowTemplateManagementCommand.Execute(null); break;
            case "Downloads": ShowDownloadsCommand.Execute(null); break;
            case "LocalNodes": ShowLocalNodesCommand.Execute(null); break;
            case "BulkUpdate": OpenBulkUpdateCommand.Execute(null); break;
            case "Settings": ShowSettingsCommand.Execute(null); break;
            case "SystemStatus": ShowSystemStatusCommand.Execute(null); break;
        }
    }

    private void OpenSpotlight()
    {
        var vm = Spotlight;
        if (vm is null) return;
        _ = vm.OpenAsync();
    }

    /// <summary>
    /// v0.6.9 T7:Spotlight 选中条目后的导航分发(4 kind)。
    /// Environment → ShowEnvironments + EnvironmentListVM.SelectEnvironment
    /// Node        → ShowNodelistView(T43 自 Catalog tab 改来,无 SelectNode helper)
    /// SettingsSection → ShowSettings + SettingsVM.ScrollToSection
    /// Command     → reflection 找对应 RelayCommand.Execute
    /// </summary>
    public async Task NavigateToTargetAsync(SearchTarget target)
    {
        switch (target.Kind)
        {
            case TargetKind.Environment:
                ShowEnvironments();
                if (target.EnvId is not null && _environmentsViewModel is not null)
                {
                    _environmentsViewModel.SelectEnvironment(target.EnvId);
                }
                break;

            case TargetKind.Node:
                // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):
                // self-fix:节点入口从 Catalog tab 改到 Nodelist tab。NodelistView 当前
                // 没有「选中某节点」helper(读 SQLite nodelist_entries 表),先 ShowNodelistView
                // 即可;后续可加 NodelistViewModel.ScrollToNode(author, repo) 走 author/repo
                // 精确定位行 + 滚动。
                ShowNodelistView();
                break;

            case TargetKind.SettingsSection:
                ShowSettings();
                if (target.SectionKey is not null && _settingsViewModel is not null)
                {
                    _settingsViewModel.ScrollToSection(target.SectionKey);
                }
                break;

            case TargetKind.Command:
                if (target.CommandName is not null)
                {
                    ExecuteCommand(target.CommandName);
                }
                break;
        }
        await Task.CompletedTask;
    }

    /// <summary>
    /// v0.6.9 T7:用 reflection 在自己的 RelayCommand property 里找 <paramref name="commandName"/>
    /// + 触发。CommandName 可能带或不带 "Command" 后缀,自动补齐。
    /// <para>
    /// 已知例外:T6 implementer 识别两个 property 名已经带 "Command" 后缀 —
    ///   <c>OpenComfySettingsJsonCommand</c> / <c>OpenExtraModelPathsYamlCommand</c>。
    /// 传 "OpenComfySettingsJson" 或 "OpenComfySettingsJsonCommand" 都行,函数自动判别。
    /// </para>
    /// </summary>
    private void ExecuteCommand(string commandName)
    {
        if (string.IsNullOrEmpty(commandName)) return;
        var propName = commandName.EndsWith("Command", StringComparison.Ordinal)
            ? commandName
            : commandName + "Command";
        var prop = GetType().GetProperty(
            propName,
            BindingFlags.Public | BindingFlags.Instance);
        if (prop?.GetValue(this) is RelayCommand rc && rc.CanExecute(null))
        {
            rc.Execute(null);
        }
    }

    // ============ v0.6.11+ SDD B T3:主窗口关闭 guard ============

    /// <summary>
    /// 用户在"未保存的设置"三按钮框里的选择。
    /// 映射 MessageBoxButton.YesNoCancel → 用户语义选择。
    /// </summary>
    internal enum UnsavedChoice { Save, Discard, Cancel }

    /// <summary>
    /// 测试 seam:STA 测试环境外不能弹真 MessageBox。生产路径为 null,走 <see cref="PromptUnsaved"/>。
    /// </summary>
    internal Func<int, UnsavedChoice>? UnsavedPromptOverride { get; set; }

    /// <summary>
    /// v0.6.14 T6: 暴露 <see cref="EnvExitCleanupService"/> 给 <c>MainWindow.OnClosing</c>
    /// (在 ConfirmDiscardUnsavedSettings 之前调)。测试 ctor 不传时为 null,
    /// MainWindow.OnClosing 走 if (svc is null) 短路。
    /// </summary>
    public EnvExitCleanupService? GetExitCleanupService() => _envExitCleanup;

    /// <summary>
    /// v1.0.0.x (2026-11-03) T12:暴露 app 的下载队列实例(只读)。
    ///
    /// <para>🔴 <b>必须是 app 这一份</b> —— <see cref="DownloadsQueueService.Dispose()"/>
    /// 会取消所有在飞的下载。MCP 侧若拿到容器自建的一份 ⇒ 「MCP 排的队」跟
    /// 「UI 排的队」变成两套,用户在 UI 看不到 MCP 排的任务。</para>
    ///
    /// <para>App.xaml.cs 用它把同一实例注册进 MCP 的 DI 容器
    /// (见 <c>McpServiceRegistration.Register</c>)。</para>
    /// </summary>
    /// <exception cref="InvalidOperationException">队列尚未构造(正常路径不会发生)。</exception>
    public DownloadsQueueService DownloadsQueueService =>
        _downloadsQueueService
        ?? throw new InvalidOperationException("DownloadsQueueService 尚未初始化");

    /// <summary>
    /// v0.6.14 R1: 同步取 running env 数(给 OnClosing 的 confirm dialog)。
    /// 单条 <c>SELECT COUNT(*)</c> via <see cref="IEnvironmentRepository.CountByStatus"/>
    /// — 替代 v0.6.14 T6 的 <c>ListAll().Where().Count()</c> 全表扫。
    /// Cleanup service / repo 不存在时返 0(MainWindow 短路,不弹 confirm)。
    /// </summary>
    public int GetRunningEnvCount() => _envRepo?.CountByStatus("running") ?? 0;

    /// <summary>
    /// 检查当前缓存的 SettingsViewModel 是否有未保存改动,有则弹三按钮框。
    /// 返回 true = 可以继续关闭,false = 用户选了"取消"。
    /// <para>
    /// G1 约束:Save / Discard 走 vm 的 Command,不直接动 <c>_repo.Save</c> —
    /// 这样 dirty 状态清理由 SettingsViewModel 自己负责,MainViewModel 不持有
    /// 任何 settings 持久化细节。
    /// </para>
    /// </summary>
    internal bool ConfirmDiscardUnsavedSettings()
    {
        var vm = CurrentSettingsViewModel;
        if (vm is null || !vm.HasUnsavedChanges) return true;

        var choice = (UnsavedPromptOverride ?? PromptUnsaved)(vm.UnsavedCount);
        switch (choice)
        {
            case UnsavedChoice.Save:
                vm.SaveCommand.Execute(null);
                return true;
            case UnsavedChoice.Discard:
                vm.DiscardCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }

    private static UnsavedChoice PromptUnsaved(int count)
    {
        var r = MessageBox.Show(
            $"您有 {count} 项设置尚未保存。\n\n是 = 保存并退出\n否 = 丢弃并退出\n取消 = 返回",
            "未保存的设置", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        return r switch
        {
            MessageBoxResult.Yes => UnsavedChoice.Save,
            MessageBoxResult.No  => UnsavedChoice.Discard,
            _                    => UnsavedChoice.Cancel,
        };
    }

    private HttpClient CreateModelDownloadHttpClient(TimeSpan timeout)
    {
        var proxy = Infrastructure.HttpProxyConfig.From(_settings);
        var client = _httpBuilder?.Invoke(proxy) ?? new HttpClient();
        client.Timeout = timeout;
        return client;
    }

    /// <summary>
    /// v1.0.0.x (2026-09-23) T56:启动期 fire-and-forget reload Downloads 持久化记录 —
    /// 闭塞之前零生产调用者导致重启后 Completed/Failed/Cancelled 永久丢失的 bug。
    /// </summary>
    private async Task InitializeDownloadsQueueAsync()
    {
        try
        {
            await _downloadsQueueService.LoadFromDiskAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // 加载失败不阻塞启动 — 旧文件可能 corrupt,repo layer 已 log,但 LoadAsync 抛
            // 不 catch 时整个 app 死。T55 之前没这层,加了 ensure 不破现状。
            _logger?.Warn("downloads-queue-load", $"[T56] Downloads queue load failed (continuing): {ex.Message}");
        }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Views;

namespace ComfyUI.Manager.ViewModels;

/// <summary>
/// v1.0.0.x (2026-09-05) feat/nodelist-redesign:Settings → 节点列表目录 UI VM
///
/// 用户原话:
/// 1. 节点目录按钮:完整入库 / 增量入库
/// 2. 提取内容建 SQLite 表 NodesList + Nodesdetail(一对多)
/// 3. 直接加载数据库展示所有节点
/// 4. 默认节点 json 放 nodelist 目录,每次从
///    https://raw.githubusercontent.com/ltdrdata/ComfyUI-Manager/main/custom-node-list.json 拉所有文件
/// 5. 增量入库:解析文件夹下 json 写 author + repo_name 到 NodesList
/// 6. 调 author + repo_name 去云端查详细
/// 7. 写 NodesList + NodesDetailed(一对多)
/// 8. 一天一次增量入库,用户可手动点按钮
///
/// 简化:只保留"增量入库"按钮 + "下载 + 入库"组合。
/// v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43)+ user:「左右结构」+ 「空路径自动 seed」
/// </summary>
public sealed class NodelistViewModel : ViewModelBase
{
    private readonly NodelistDownloader _downloader;
    private readonly NodelistIngestor _ingestor;
    private readonly NodelistRepository _repo;
    private readonly string _defaultDirectory;  // <projectRoot>/nodelist,VM 永远有 fallback 路径
    private readonly Action<string>? _onConfiguredDirectoryChanged;  // 把有效路径写回 Settings
    private readonly AppLogger? _logger;  // v1.0.0.x (2026-09-18):ctor ReloadAsync 失败日志

    // v1.0.0.x (2026-09-21) Bug Fix:ctor 期捕获 UI dispatcher ———
    // 之前 ctor 用 `Task.Run(() => ReloadAsync())` fire-and-forget 启动 reload,
    // `ReloadAsync` 在 background thread 调 `Entries.Clear()` → `ObservableCollection.ClearItems()`
    // → `Array.Clear` 抛 `IndexOutOfRangeException`(`itemscontrol 与项源不一致`)。
    // VM 整个生命周期 ctor 必在 UI thread(MVVM 标准 + App.xaml.cs:MainViewModel 构造期同步),
    // `Dispatcher.CurrentDispatcher` 捕获的就是 UI dispatcher,后续 ReloadAsync 自检
    // `CheckAccess()` 失败就 marshal 回去,避免 ObservableCollection 跨线程崩溃。
    private readonly System.Windows.Threading.Dispatcher _uiDispatcher;

    // v1.0.0.x (2026-09-15) T43g+user:详情 Action Bar 三个按钮依赖的 service。
    // 全 nullable 保留向后兼容(测试 ctor / 早期 caller 不传),App.xaml.cs 总是传。
    private readonly IBrowserLauncher? _browserLauncher;
    private readonly IEnvironmentRepository? _envRepo;
    private readonly NodeOperations? _nodeOps;
    // v1.0.0.x (2026-09-16) T43i.5+user「下载到本地是下载到本地的节点 LocalNodes 下面」:
    // 「💾 下载到本地」按钮调 _nodeOps.DownloadAsync(localDir=..., ...),
    // localDir 来自 _settings.LocalNodeDirectory(用户配置 LocalNodes 目录)。
    private readonly Settings? _settings;
    // v1.0.0.x (2026-09-16) T43i.6+user「一键安装要在 venv 中 pip install requirements.txt」:
    // 步骤 2(git clone 成功后)接一步 InstallNodeRequirementsAsync(env, targetDir, ...)
    // 走 env 自己的 venv python,过滤 torch 行,无 requirements.txt 自动 skip。
    private readonly RequirementsInstaller? _requirementsInstaller;

    /// <summary>左 list — 作者/仓库名列表(全量,Reload 时从 SQLite 灌入)。</summary>
    public ObservableCollection<NodelistEntryRow> Entries { get; } = new();

    // v1.0.0.x (2026-09-15) T43g+user 「中间实现分页效果,不然耗费大量内存资源」:
    // T43f 用 FilteredEntries(全量客户端过滤+虚拟滚动),T43g 改成传统分页器。
    // _allFiltered = search 后的全量,CurrentPageItems = 当前页 50 条切片,绑 XAML。
    private const int DefaultPageSize = 50;
    private List<NodelistEntryRow> _allFiltered = new();
    private int _currentPage = 1;

    /// <summary>左 list 当前页切片 — ListBox 实际绑这个。</summary>
    public ObservableCollection<NodelistEntryRow> CurrentPageItems { get; } = new();

    /// <summary>当前页码(1-based)。变更通过 GoToPage 触发 LoadCurrentPage + RaisePageProperties。</summary>
    public int CurrentPage => _currentPage;

    /// <summary>总页数 — _allFiltered 为空时为 1(避免 CanGoPrev 在空状态下莫名可点)。</summary>
    public int TotalPages => Math.Max(1, (int)Math.Ceiling((double)_allFiltered.Count / DefaultPageSize));

    /// <summary>分页栏文本(「1 / 104 页 (共 5175 条,每页 50 条)」)。</summary>
    public string PageInfoText => $"{_currentPage} / {TotalPages} 页 (共 {_allFiltered.Count} 条,每页 {DefaultPageSize} 条)";

    /// <summary>「« 首页」「‹ 上一页」CanExecute 条件。</summary>
    public bool CanGoPrev => _currentPage > 1;

    /// <summary>「下一页 ›」「末页 »」CanExecute 条件。</summary>
    public bool CanGoNext => _currentPage < TotalPages;

    /// <summary>右 detail — 选中 entry 的版本列表(随 SelectedEntry 联动)。</summary>
    public ObservableCollection<DetailRow> SelectedDetails { get; } = new();

    private NodelistEntryRow? _selectedEntry;
    /// <summary>左 list 当前选中 — 联动 SelectedDetails + SelectedEntryHeader。</summary>
    public NodelistEntryRow? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (_selectedEntry == value) return;
            _selectedEntry = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(SelectedEntryHeader));
            RaisePropertyChanged(nameof(HasSelectedEntry));
            RefreshSelectedDetails();
            // v1.0.0.x (2026-09-15) T43g+user:Action Bar 按钮依赖选中项 ——
            // 选中变化时刷新 4 个 command 的 CanExecute(无选中时禁用)。
            // v1.0.0.x (2026-09-16) T43i.5 新增 DownloadToLocalCommand(💾 下载到本地)。
            OpenInBrowserCommand.RaiseCanExecuteChanged();
            CopyUrlCommand.RaiseCanExecuteChanged();
            InstallCommand.RaiseCanExecuteChanged();
            DownloadToLocalCommand.RaiseCanExecuteChanged();
            // v1.0.0.x T43h:ShowRawJsonCommand 依赖 SelectedDetails[0].RawJson,
            // 选中变化后 RefreshSelectedDetails 已重填 SelectedDetails,这里刷 CanExecute。
            ShowRawJsonCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>右 detail 顶部 header 文本("foo / bar" 大字)。</summary>
    public string SelectedEntryHeader =>
        _selectedEntry is null
            ? "(请从左侧选一个 entry)"
            : $"{_selectedEntry.Author} / {_selectedEntry.RepoName}";

    /// <summary>右 detail 顶部 metadata 文本。
    /// v1.0.0.x T43h+user:在原有 FirstSeenAt/LastIngestedAt/Source 上追加 Host/FetchedAt
    /// 元信息 — 详情来源(GitHub/GitLab)+ 最近一次拉取时间,提供数据来源透明度。
    /// v1.0.0.x (2026-09-16) T43i.7+user「时间格式 中间的 T 去掉」:SQLite 存 .NET ISO 8601
    /// (中间有 T + 时区后缀),UI 拼接前走 FormatDateTime helper 转 "yyyy-MM-dd HH:mm:ss"。
    /// 解析失败/null/空 → 原样输出(避免吞信息)。</summary>
    public string SelectedEntryMeta
    {
        get
        {
            if (_selectedEntry is null) return "";
            var firstDetail = SelectedDetails.FirstOrDefault();
            if (firstDetail is null)
                return $"首次入库:{FormatDateTime(_selectedEntry.FirstSeenAt)}    最近入库:{FormatDateTime(_selectedEntry.LastIngestedAt)}    来源:{_selectedEntry.Source}";
            var hostStr = string.IsNullOrWhiteSpace(firstDetail.Host) ? "github" : firstDetail.Host;
            var fetchedStr = string.IsNullOrWhiteSpace(firstDetail.FetchedAt) ? "?" : FormatDateTime(firstDetail.FetchedAt);
            return $"Host:{hostStr}    详情拉取:{fetchedStr}    首次入库:{FormatDateTime(_selectedEntry.FirstSeenAt)}    最近入库:{FormatDateTime(_selectedEntry.LastIngestedAt)}    来源:{_selectedEntry.Source}";
        }
    }

    /// <summary>v1.0.0.x (2026-09-16) T43i.7:把 ISO 8601 字符串去 T + 去时区 + 去亚秒精度。
    /// 跟 XAML 的 IsoDateTimeConverter 一致,VM 拼接 SelectedEntryMeta 时复用(避免
    /// XAML binding 解决不了的 string 拼接场景)。</summary>
    private static string FormatDateTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        if (!DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var dt))
        {
            return iso;  // 解析失败 → 原样输出(脏数据总比丢信息好)
        }
        return dt.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    }

    // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):「NodelistDirectory」语义 ——
    // Settings.NodelistDirectory 若空,fallback 到 _defaultDirectory(<projectRoot>/nodelist);
    // setter 把 fallback 路径写回 Settings(用户首次 seed 后下次不再触发 seed)。
    // getter 永远返回非空(VM CanExecute 始终可点)。
    private string _configuredDirectory = "";
    public string NodelistDirectory
    {
        get => string.IsNullOrWhiteSpace(_configuredDirectory) ? _defaultDirectory : _configuredDirectory;
        set
        {
            var v = value ?? "";
            if (_configuredDirectory == v) return;
            _configuredDirectory = v;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsNodelistDirectoryCustomized));
            _onConfiguredDirectoryChanged?.Invoke(v);
        }
    }

    /// <summary>true = 用户用了非默认路径(Settings 里写了非空值)。false = 走默认 fallback。</summary>
    public bool IsNodelistDirectoryCustomized => !string.IsNullOrWhiteSpace(_configuredDirectory);

    private string _host = "https://api.github.com";
    public string Host
    {
        get => _host;
        set { _host = value ?? ""; RaisePropertyChanged(); }
    }

    private string _token = "";
    public string Token
    {
        get => _token;
        set { _token = value ?? ""; RaisePropertyChanged(); }
    }

    private string _statusText = "准备就绪";
    public string StatusText
    {
        get => _statusText;
        private set { _statusText = value; RaisePropertyChanged(); }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-19) T52i+user 「节点市场没有提示红色设置」:
    /// true = SQLite nodelist_source_config 的 server_url 或 api_token 至少一个为空,
    /// 此时不进行云端查询(下载/增量入库),只把本地 SQLite 已有 entries 展示出来。
    /// 用户原话"在没有输入查询的URL之前,节点市场不进行云端查询,而仅仅将我们说的内容写入数据库";
    /// "那一栏是空的就在节点市场写入请完整填写节点查询URL和Token"。
    /// banner 由 NodelistView.xaml 绑 Visibility,红色 + ErrorBrush 文字提示去 Settings 填。
    /// </summary>
    private bool _isSourceConfigMissing;
    public bool IsSourceConfigMissing
    {
        get => _isSourceConfigMissing;
        private set { if (_isSourceConfigMissing == value) return; _isSourceConfigMissing = value; RaisePropertyChanged(); }
    }

    private void RefreshSourceConfigStatus()
    {
        if (_sourceConfig is null) { IsSourceConfigMissing = false; return; }
        var cfg = _sourceConfig.Get();
        IsSourceConfigMissing = string.IsNullOrWhiteSpace(cfg.ServerUrl)
            || string.IsNullOrWhiteSpace(cfg.ApiToken);
    }

    /// <summary>
    /// v1.0.0.x (2026-09-16) T43i+user 「入库过程中加日志记录,我希望看到进度和日志」:
    /// 入库滚动日志。ConsolePanel Lines 绑定。cap 500 行(跟 LogViewerViewModel 一致),
    /// AppendLog 自动 RemoveAt(0) 滚动裁掉最旧行。
    /// </summary>
    public ObservableCollection<string> LogLines { get; } = new();

    public const int MaxLogLines = 500;

    /// <summary>
    /// 控制入库日志 Border 显隐。入库启动时 = true(自动展开),完成时 = false(自动折叠,
    /// 用户原话"完成时折叠")。用户点 ConsolePanel 关闭按钮会置 false(日志保留,下次启动再展开)。
    /// </summary>
    public bool IsLogPanelVisible
    {
        get => _isLogPanelVisible;
        private set
        {
            if (_isLogPanelVisible == value) return;
            _isLogPanelVisible = value;
            RaisePropertyChanged();
        }
    }
    private bool _isLogPanelVisible;

    private void AppendLog(string line)
    {
        LogLines.Add(line);
        while (LogLines.Count > MaxLogLines)
            LogLines.RemoveAt(0);
    }

    private void ClearLogs() => LogLines.Clear();

    /// <summary>
    /// v1.0.0.x (2026-09-16) T43i+user:View Code-behind 点 ConsolePanel ✕ 关闭按钮时调用。
    /// 只设 IsLogPanelVisible=false(日志保留在 LogLines 集合),下次入库启动
    /// 会再次自动展开。Set 保持 private,view 走 method 走单点入口。
    /// </summary>
    public void CloseLogPanel() => IsLogPanelVisible = false;

    // v1.0.0.x (2026-09-15) T43f+user:左 list 顶部 search TextBox 绑定 ——
    // 模糊匹配 author / repo_name(用户原话"在这里只需要搜索就好了")。
    // 输入立即生效(LostFocus 性能差;N=1500 in-memory filter 毫秒级)。
    // 空字符串 = 显示全部。
    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            var v = value ?? "";
            if (_searchText == v) return;
            _searchText = v;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(HasSearchText));
            ClearSearchCommand.RaiseCanExecuteChanged();
            ApplyFilter();
        }
    }

    public bool HasSearchText => !string.IsNullOrWhiteSpace(_searchText);

    private NodelistSortMode _sortMode = NodelistSortMode.Default;
    public NodelistSortMode SortMode
    {
        get => _sortMode;
        set
        {
            if (_sortMode == value) return;
            _sortMode = value;
            RaisePropertyChanged();
            ApplyFilter();
        }
    }

    public IReadOnlyList<NodelistSortMode> SortOptions { get; } =
        new[] { NodelistSortMode.Default, NodelistSortMode.Name, NodelistSortMode.Author };

    public bool IsFilteredEmpty => CurrentPageItems.Count == 0;
    public bool HasSelectedEntry => SelectedEntry is not null;

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            _isBusy = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsNotBusy));
            DownloadAndIngestCommand.RaiseCanExecuteChanged();
            IngestCommand.RaiseCanExecuteChanged();
            InstallCommand.RaiseCanExecuteChanged();
            DownloadToLocalCommand.RaiseCanExecuteChanged();
        }
    }
    public bool IsNotBusy => !_isBusy;

    // v1.0.0.x (2026-09-16) T43h+user:后台入库标志位 —— 跟 IsBusy 解耦,只用来 disable
    // 「⤴ 增量入库」按钮自己(防重入),不再 disable Install/分页/搜索等其他按钮。
    // 用户原话"采用后台任务 不要影响到前台操作,避免前台程序不能动"——
    // 任何后台入库期间,前台继续可滚动/搜索/选条目/点安装。
    private bool _isIngesting;
    public bool IsIngesting
    {
        get => _isIngesting;
        private set
        {
            _isIngesting = value;
            IngestCommand.RaiseCanExecuteChanged();
        }
    }

    // v1.0.0.x feat/nodelist-directory:增量入库 command
    public RelayCommand IngestCommand { get; }
    public RelayCommand DownloadAndIngestCommand { get; }

    // v1.0.0.x (2026-09-15) T43g+user:分页器 4 个 command + Action Bar 3 个 command。
    public RelayCommand FirstPageCommand { get; }
    public RelayCommand PrevPageCommand { get; }
    public RelayCommand NextPageCommand { get; }
    public RelayCommand LastPageCommand { get; }
    public RelayCommand OpenInBrowserCommand { get; }
    public RelayCommand CopyUrlCommand { get; }
    public RelayCommand InstallCommand { get; }
    // v1.0.0.x (2026-09-16) T43i.5+user「下载到本地是下载到本地的节点 LocalNodes 下面」:
    // 「💾 下载到本地」按钮,跟「📥 一键安装」并存 —— 后者装到 env 的 custom_nodes/,
    // 前者装到 Settings.LocalNodeDirectory 下的 LocalNodes 目录(本地节点,无 env)。
    public RelayCommand DownloadToLocalCommand { get; }
    // v1.0.0.x (2026-09-15) T43h+user:debug panel 「📄 查看完整 GitHub API 响应」按钮
    // — 弹 RawJsonDialog 显示 SelectedDetails[0].RawJson(整段 JSON 给调试 / 验证用)。
    public RelayCommand ShowRawJsonCommand { get; }
    public RelayCommand ClearSearchCommand { get; }

    /// <summary>
    /// ctor ——
    /// v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43)+user 「空路径自动 seed」:
    /// <paramref name="defaultDirectory"/> 兜底 <projectRoot>/nodelist;<paramref name="onConfiguredDirectoryChanged"/>
    /// 在用户改路径时把有效值写回 Settings(下次启动记住)。
    /// v1.0.0.x (2026-09-15) T43g+user:加 3 个 nullable service 注入(浏览器打开 / 环境 / 安装),
    /// 全部 nullable 保留向后兼容 — 旧 caller 不传也不报错,只是按钮不可用。
    /// </summary>
    public NodelistViewModel(
        NodelistDownloader downloader,
        NodelistIngestor ingestor,
        NodelistRepository repo,
        string defaultDirectory,
        Action<string>? onConfiguredDirectoryChanged = null,
        // v1.0.0.x (2026-09-15) feat/nodelist-source-config:host/token 从 SQLite 读,
        // Settings 的 NodelistServerUrl/NodelistApiToken 不再直接走(只作 .inf 镜像)。
        // sourceConfig 由 MainViewModel 注入,caller 先设 Host/Token 也可(向后兼容)。
        NodelistSourceConfigRepository? sourceConfig = null,
        // v1.0.0.x (2026-09-18):ctor ReloadAsync 失败日志。可空保留向后兼容。
        AppLogger? logger = null,
        // v1.0.0.x (2026-09-15) T43g+user 「顶部 header + action bar」:
        // BrowserLauncher —— 详情「🌐 浏览器打开」按钮走 OpenWithChromeFallback 统一入口。
        IBrowserLauncher? browserLauncher = null,
        // EnvironmentRepository —— 详情「📥 一键安装」按钮弹 dialog 选环境用。
        IEnvironmentRepository? envRepo = null,
        // NodeOperations —— 详情「📥 一键安装」按钮调 InstallAsync。
        NodeOperations? nodeOps = null,
        // v1.0.0.x (2026-09-16) T43i.5+user「下载到本地是下载到本地的节点 LocalNodes 下面」:
        // 「💾 下载到本地」按钮调 NodeOperations.DownloadAsync,目标目录 = _settings.LocalNodeDirectory。
        // Settings 仅在 DownloadToLocalAsync 里读 LocalNodeDirectory,可空(老 wire 不传也能编)。
        Settings? settings = null,
        // v1.0.0.x (2026-09-16) T43i.6+user「一键安装要在 venv 中 pip install requirements.txt」:
        // 「📥 一键安装」git clone 成功后接 InstallNodeRequirementsAsync(env, targetDir, ...),
        // 走 env 自己的 venv python,过滤 torch 行,无 requirements.txt 自动 skip。
        // 可空 — 老 wire 编译过,但 CanExecute 把它当必要条件之一(老 wire 按钮 silent disabled)。
        RequirementsInstaller? requirementsInstaller = null)
    {
        _downloader = downloader;
        _ingestor = ingestor;
        _repo = repo;
        _defaultDirectory = defaultDirectory;
        _onConfiguredDirectoryChanged = onConfiguredDirectoryChanged;
        _sourceConfig = sourceConfig;
        _logger = logger;
        // v1.0.0.x (2026-09-21) Bug Fix:ctor 期捕获 UI dispatcher,见 field 注释。
        _uiDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        _browserLauncher = browserLauncher;
        _envRepo = envRepo;
        _nodeOps = nodeOps;
        _settings = settings;
        _requirementsInstaller = requirementsInstaller;

        // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43) CanExecute 条件:
        // NodelistDirectory getter 永远非空(fallback 到 defaultDirectory),
        // 所以按钮总是可点 — 只在 IsBusy 时禁用。修之前「Settings.NodelistDirectory 默认空 → 按钮 silent disabled」bug。
        DownloadAndIngestCommand = new RelayCommand(
            _ => DownloadAndIngestAsync(),
            _ => IsNotBusy);

        // v1.0.0.x (2026-09-16) T43h+user:增量入库 CanExecute 只看 IsIngesting(后台跑期间禁用自己防重入),
        // 不再联动 IsBusy —— IsBusy 现在只控制「⬇ 重新下载」+「📥 一键安装」(下载/安装是前台流程,
        // 需要联动避免并发);前台其他操作(分页/搜索/选条目/复制/浏览器打开)都不受影响。
        IngestCommand = new RelayCommand(
            _ => StartBackgroundIngest(),
            _ => !IsIngesting);

        // v1.0.0.x (2026-09-15) T43g+user:分页器 4 个 button + Action Bar 3 个 button。
        FirstPageCommand = new RelayCommand(_ => GoToPage(1), _ => CanGoPrev);
        PrevPageCommand = new RelayCommand(_ => GoToPage(_currentPage - 1), _ => CanGoPrev);
        NextPageCommand = new RelayCommand(_ => GoToPage(_currentPage + 1), _ => CanGoNext);
        LastPageCommand = new RelayCommand(_ => GoToPage(TotalPages), _ => CanGoNext);

        // Action Bar —— 无选中项时不可用(IsBusy 也禁用 Install 防止并发)。
        OpenInBrowserCommand = new RelayCommand(
            _ => OpenInBrowser(),
            _ => _selectedEntry is not null);
        CopyUrlCommand = new RelayCommand(
            _ => CopyUrl(),
            _ => _selectedEntry is not null);
        InstallCommand = new RelayCommand(
            async _ => await InstallNodeAsync(),
            // v1.0.0.x (2026-09-16) T43h+user:InstallCommand 不再联动 IsBusy —— 后台入库期间
            // 用户可以正常点「📥 一键安装」(NodeOperations 走自己的环境目录,不写 nodelist_entries,
            // 跟后台 ingest 无冲突)。IsBusy 留给 IsNotBusy → false 时(下载中)防止跟「📥 一键安装」并发。
            // v1.0.0.x (2026-09-16) T43i.6:加 _requirementsInstaller 联动 — 安装流程第 2 步
            // 需要在 env 的 venv python 里跑 pip install,缺这个注入就 disable 按钮(防 silent NRE)。
            _ => _selectedEntry is not null && _envRepo is not null && _nodeOps is not null
                && _requirementsInstaller is not null && IsNotBusy);
        // v1.0.0.x (2026-09-16) T43i.5+user「下载到本地是下载到本地的节点 LocalNodes 下面」:
        // 「💾 下载到本地」按钮调 _nodeOps.DownloadAsync,把选中 entry git clone 到
        // _settings.LocalNodeDirectory/<repoName>,完成后 NodeOperations 内部 upsert 一条
        // scanned_nodes(Source="download", EnvId="") 让 LocalNodes 面板立即可见。
        // CanExecute 同 Install:需选中 + 注入存在 + IsNotBusy(防 git clone 并发)。
        DownloadToLocalCommand = new RelayCommand(
            async _ => await DownloadToLocalAsync(),
            _ => _selectedEntry is not null && _nodeOps is not null && _settings is not null && IsNotBusy);
        // v1.0.0.x T43h+user:RawJson 弹窗 command — CanExecute 要求 SelectedDetails[0] 有 raw_json。
        ShowRawJsonCommand = new RelayCommand(
            _ => ShowRawJsonDialog(),
            _ => SelectedDetails.FirstOrDefault()?.RawJson is { Length: > 0 });
        ClearSearchCommand = new RelayCommand(_ => SearchText = "", _ => HasSearchText);

        // v1.0.0.x (2026-09-18):VM ctor 自动 fire ReloadAsync —— SQLite nodelist_entries
        // → Entries + CurrentPageItems。用户切到节点 view 立即看到已有数据(不需手动点刷新)。
        // LocalModels VM 早走「placeholder 提示手动刷新」模式,但 Nodelist 用户反馈
        // 「节点为空」是因为 MainViewModel 切过来只 fire EnsureSeededAsync(download+ingest)
        // 不 reload → 已有 entry 不显示。SQLite 读很快,fire-and-forget 安全。
        // v1.0.0.x (2026-09-19) T52i:SourceConfig 缺失检测 ——
        // banner 由 RefreshSourceConfigStatus 算 IsSourceConfigMissing 触发,
        // XAML 显红色(红色)。EnsureSeededAsync 在 guard 内显式跳 download。
        RefreshSourceConfigStatus();
        // v1.0.0.x (2026-09-21) Bug Fix:之前用 `Task.Run(() => ReloadAsync())` 把
        // `ObservableCollection.Clear()` 跑在 background thread → `IndexOutOfRangeException`
        // (`itemscontrol 与项源不一致`)。VM ctor 必在 UI thread,直接 fire-and-forget
        // `ReloadAsync()` 即可 —— `ReloadAsync` 入口自带 `CheckAccess` 守卫,
        // 真有跨线程 caller(await ReloadAsync() 在 Task.Run 里)会 marshal 回 UI thread。
        // 不再 `Task.Run`,避免 background thread 触碰 WPF 绑定集合。
        _ = FireAndForgetCtorReloadAsync();
    }

    private async Task FireAndForgetCtorReloadAsync()
    {
        try { await ReloadAsync(); }
        catch (Exception ex)
        {
            StatusText = $"加载节点列表失败:{ex.Message}";
            _logger?.Warn("nodelist", $"ctor ReloadAsync failed: {ex.Message}");
        }
    }

    private readonly NodelistSourceConfigRepository? _sourceConfig;

    public sealed class NodelistEntryRow  // 改名 NodelistEntryRow,避免跟 IngestAsync 返回值混淆
    {
        public string Author { get; set; } = "";
        public string RepoName { get; set; } = "";
        public string FirstSeenAt { get; set; } = "";
        public string LastIngestedAt { get; set; } = "";
        public string Source { get; set; } = "";

        // v1.0.0.x (2026-09-15) T43h+user:raw JSON 全量入库字段(18 列)。
        // v1.0.0.x (2026-09-16) T43i.1+user:加 Description(19 列),raw JSON 顶层节点作者自填描述。
        // v1.0.0.x (2026-09-16) T43i.2.2-fix:删 5 个 ≤0.017% 覆盖率 raw JSON 字段
        // (Nickname/LastUpdate/BadgesJson/AptDependency/DependenciesJson) ——
        // 它们在 nodelist_entries 表被删,对应 POCO 属性也清掉。
        // 由 NodelistRepository.GetAllEntries 读 SQLite 填充,UI 在「数据源」Expander 展示。
        public string? Id { get; set; }
        public string? Description { get; set; }   // T43i.1+user
        public string? InstallType { get; set; }
        public string? PipJson { get; set; }
        public string? TagsJson { get; set; }
        public string? PreemptionsJson { get; set; }
        public string? Category { get; set; }
        public string? Reference { get; set; }
        public string? Reference2 { get; set; }
        public string? FilesJson { get; set; }
        public string? JsPath { get; set; }
        public string? NodenamePattern { get; set; }
        // v1.0.0.x (2026-09-21) user「将 files 第一个作为项目 git 仓库地址」——
        // Ingestor 从 raw JSON custom_nodes[].files[0] 提取,落到 nodelist_entries.git_url。
        // 优先用此 URL 跑 install/download(替代 author+reponame 拼 github.com 的兜底)。
        // null/空 → caller 走 $"https://github.com/{Author}/{RepoName}.git" 兜底。
        public string? GitUrl { get; set; }

        // Computed: 反序列化 JSON 字符串数组给 XAML 用(避免 XAML 写 string.Split)。
        // 解析失败/空字符串都返空数组,UI ItemsControl 走 0-count 路径不报错。
        // v1.0.0.x (2026-09-16) T43i.2.2-fix:BadgesList 依赖已删的 BadgesJson,一并移除。
        public IReadOnlyList<string> PipList => DeserializeStringArray(PipJson);
        public IReadOnlyList<string> TagsList => DeserializeStringArray(TagsJson);
        public IReadOnlyList<string> PreemptionsList => DeserializeStringArray(PreemptionsJson);

        private static IReadOnlyList<string> DeserializeStringArray(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
            try { return System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>(); }
            catch { return Array.Empty<string>(); }
        }
    }

    /// <summary>v1.0.0.x T43f+user:右边详情一行 — 显示单个 version 的全部仓库字段。
    /// 字段对应 <see cref="NodelistRepository.Detail"/>,从 SQLite 读后做显示友好格式化。
    /// XAML 走 ItemsControl(分页=最新 10 个 version,见 GetDetailsByAuthor LIMIT 10)。</summary>
    public sealed class DetailRow
    {
        public string Version { get; set; } = "";
        public string? Description { get; set; }
        public string Stars { get; set; } = "";
        public string Watchers { get; set; } = "";
        public string Forks { get; set; } = "";
        public string? License { get; set; }
        public string? DefaultBranch { get; set; }
        public string? UpdatedAt { get; set; }
        public string? PushedAt { get; set; }
        public string? HtmlUrl { get; set; }
        public string? Language { get; set; }
        public string OpenIssues { get; set; } = "";
        // 逗号分隔 string(来自 RepoMetadata.Topics),XAML 用 ItemsControl + tag pill 渲染。
        public string? Topics { get; set; }
        public string? Host { get; set; }
        // 拆 Topics 给 XAML 用(避免 XAML 写 string.Split)。
        public IReadOnlyList<string> TopicTags { get; set; } = Array.Empty<string>();
        // v1.0.0.x (2026-09-15) T43h+user:fetched_at + raw_json 已有 nodelist_details 列,
        // 现在 DetailRow 暴露给 UI —「数据源」Expander 的「查看完整 JSON」按钮用 RawJson 弹窗。
        public string? FetchedAt { get; set; }
        public string? RawJson { get; set; }

        // v1.0.0.x (2026-09-16) user「云端其实是有这个功能,只是没有写入」+ 选 B 方案:
        // API 返回的 branches/recentReleases/releaseCount/latestRelease 都在 raw_json 里,
        // 不开 schema 新列,直接 RawJson 懒解析给 UI 用。
        // - LatestReleaseTag:recentReleases[0].tag_name(也试 latestRelease.tag_name)
        // - ReleaseCount:repository.releaseCount(API 直给,无 release 时 = 0)
        // - BranchNames:repository.branches[].name
        // - RecentReleases:recentReleases[] 简化为 "{tag_name} ({published_at 前 10 字符})"
        // RawJson 为 null/非 JSON/无 repository → 全部空值(UI 走 0-count 路径)。
        public string? LatestReleaseTag { get; set; }
        public int? ReleaseCount { get; set; }
        public IReadOnlyList<string> BranchNames { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> RecentReleases { get; set; } = Array.Empty<string>();

        /// <summary>v1.0.0.x user「云端其实是有这个功能,只是没有写入」+ 选 B 方案:
        /// 从 raw_json 懒解析 branches/recentReleases/releaseCount/latestRelease 4 字段。
        /// 不写 SQLite,启动时一次 parse,详情面板直接显示。
        /// Null/空 raw_json / 非 JSON / 无 repository 嵌套 → 全部空值(UI 走 0-count 路径)。</summary>
        public void RefreshFromRawJson()
        {
            var (branches, releases, count, latest) = ParseRawJson(RawJson);
            BranchNames = branches;
            RecentReleases = releases;
            ReleaseCount = count;
            LatestReleaseTag = latest;
        }

        private static (IReadOnlyList<string> Branches, IReadOnlyList<string> Releases,
                        int? ReleaseCount, string? LatestTag) ParseRawJson(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return (Array.Empty<string>(), Array.Empty<string>(), null, null);
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                // API 返回 { "repository": { branches/recentReleases/releaseCount/latestRelease, ... } }
                // GitHub 原生顶层没有 branches/releases → 顶层格式时只算 releaseCount fallback。
                JsonElement repoEl = root.ValueKind == JsonValueKind.Object &&
                                     root.TryGetProperty("repository", out var r) &&
                                     r.ValueKind == JsonValueKind.Object
                    ? r : root;

                // branches[] → 只取 .name
                var branches = new List<string>();
                if (repoEl.ValueKind == JsonValueKind.Object &&
                    repoEl.TryGetProperty("branches", out var brEl) &&
                    brEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var b in brEl.EnumerateArray())
                    {
                        if (b.ValueKind == JsonValueKind.Object &&
                            b.TryGetProperty("name", out var nameEl) &&
                            nameEl.ValueKind == JsonValueKind.String)
                        {
                            var n = nameEl.GetString();
                            if (!string.IsNullOrWhiteSpace(n)) branches.Add(n);
                        }
                    }
                }

                // recentReleases[] → "{tag_name} (YYYY-MM-DD)" 简短展示
                var releases = new List<string>();
                if (repoEl.ValueKind == JsonValueKind.Object &&
                    repoEl.TryGetProperty("recentReleases", out var rrEl) &&
                    rrEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rel in rrEl.EnumerateArray())
                    {
                        if (rel.ValueKind != JsonValueKind.Object) continue;
                        string? tag = rel.TryGetProperty("tag_name", out var tn) &&
                                      tn.ValueKind == JsonValueKind.String
                            ? tn.GetString() : null;
                        string? published = rel.TryGetProperty("published_at", out var pa) &&
                                            pa.ValueKind == JsonValueKind.String
                            ? pa.GetString() : null;
                        if (string.IsNullOrWhiteSpace(tag)) continue;
                        var dateShort = published is { Length: >= 10 } ? published[..10] : "";
                        releases.Add(string.IsNullOrEmpty(dateShort) ? tag : $"{tag} ({dateShort})");
                    }
                }

                // releaseCount:repository.releaseCount 直接 int(API 已 aggregate 过)
                int? count = null;
                if (repoEl.ValueKind == JsonValueKind.Object &&
                    repoEl.TryGetProperty("releaseCount", out var rcEl) &&
                    rcEl.ValueKind == JsonValueKind.Number &&
                    rcEl.TryGetInt32(out var rcInt))
                {
                    count = rcInt;
                }
                // 当 releaseCount 缺失但 recentReleases 已知长度 → 兜底
                if (count is null && releases.Count > 0) count = releases.Count;

                // latestRelease.tag_name 优先,空则取 recentReleases[0].tag_name
                string? latestTag = null;
                if (repoEl.ValueKind == JsonValueKind.Object &&
                    repoEl.TryGetProperty("latestRelease", out var lrEl) &&
                    lrEl.ValueKind == JsonValueKind.Object &&
                    lrEl.TryGetProperty("tag_name", out var ltn) &&
                    ltn.ValueKind == JsonValueKind.String)
                {
                    latestTag = ltn.GetString();
                }
                if (string.IsNullOrWhiteSpace(latestTag) && releases.Count > 0)
                {
                    var first = releases[0];
                    var spaceIdx = first.IndexOf(' ');
                    latestTag = spaceIdx > 0 ? first[..spaceIdx] : first;
                }

                return (branches, releases, count, latestTag);
            }
            catch
            {
                return (Array.Empty<string>(), Array.Empty<string>(), null, null);
            }
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43)+user 「空路径自动 seed」:
    /// 首次进节点市场时调用 ——
    /// 1. 若 NodelistDirectory 已配:直接 ReloadAsync 显示 entries;
    /// 2. 若空:自动 seed 到 defaultDirectory(下载 + 入库),seed 完成后 NodelistDirectory
    ///    自动 fallback 到 defaultDirectory,setter 走 onConfiguredDirectoryChanged 写回 Settings。
    /// ShowNodelistView 在 _nodelistViewModel 首次构造后调一次。
    /// </summary>
    public async Task EnsureSeededAsync()
    {
        // v1.0.0.x (2026-09-19) T52i+user 「节点市场没有提示红色设置」:
        // SourceConfig 缺失(server_url/api_token 空) → 跳过云端下载和增量入库,
        // 只展示本地 SQLite 已有 entries。ReloadAsync 由 ctor fire-and-forget 触发,
        // 此处不需要再调 —— 用户在 SQLite 看到的就是当前全部本地内容。
        // banner 由 XAML 显红色,引导去「应用设置 → 节点市场」填 server_url/api_token。
        if (IsSourceConfigMissing)
        {
            StatusText = "请完整填写节点查询URL和Token,节点市场暂不进行云端查询";
            await ReloadAsync();
            return;
        }

        if (IsNodelistDirectoryCustomized)
        {
            // 已配路径 — 直接 reload
            await ReloadAsync();
            return;
        }

        // 空路径 — 自动 seed 到 defaultDirectory
        var seedDir = _defaultDirectory;
        StatusText = $"首次启动:从网络下载默认节点列表 → {seedDir}\\";
        try
        {
            var dl = await _downloader.DownloadDefaultAsync(seedDir);
            StatusText = $"下载完成 ({dl.SizeBytes / 1024} KB) — 立即入库...";

            // 写回 Settings(下次不再 seed)
            NodelistDirectory = seedDir;

            await RunIngestAsync(dl.FilePath, $"seed 完成 — 扫 {0}");
        }
        catch (Exception ex)
        {
            StatusText = $"Seed 失败:{ex.Message} — 请检查网络,或在设置里手填 NodelistDirectory";
        }
    }

    /// <summary>刷新左 list — SQLite → Entries,然后走 ApplyFilter 灌 _allFiltered + CurrentPageItems。</summary>
    public async Task ReloadAsync()
    {
        // v1.0.0.x (2026-09-21) Bug Fix:ReloadAsync 必须跑在 UI thread ———
        // `Entries.Clear()` / `CurrentPageItems.Clear()` 都是 `ObservableCollection`,
        // WPF ItemsControl binding 期望 UI thread,跨线程 `Array.Clear` 抛
        // `IndexOutOfRangeException`(历史证据:nodelist_debug.log:53-61)。
        // 之前 ctor `Task.Run(() => ReloadAsync())` 是直接肇事者;
        // 修后 ctor 改 fire-and-forget,真要 marshals 无碍,await ReloadAsync() 在 Task.Run 里也兜得住。
        if (!_uiDispatcher.CheckAccess())
        {
            await _uiDispatcher.InvokeAsync(() => ReloadAsync());
            return;
        }
        var entries = _repo.GetAllEntries();
        Entries.Clear();
        // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43):左 list 不再嵌套 details —
        // details 由 SelectedEntry 联动 SelectedDetails 显示。
        foreach (var e in entries)
        {
            // v1.0.0.x (2026-09-16) bug fix:之前只填 6 个字段(Author/RepoName/FirstSeenAt/
            // LastIngestedAt/Source/Description),13 个 T43h raw JSON 字段全没复制 → XAML
            // 「数据源」Expander 绑的 SelectedEntry.Id/InstallType/Reference/Reference2/
            // Category/JsPath/NodenamePattern/PipList/TagsList/PreemptionsList 全是空
            // (POCO 没 INPC,后赋值不重画)。NodelistEntryRow 没 INPC → 必须在 Add 之前
            // 把所有字段全填好。Repository GetAllEntries 已经 SELECT 全部 19 列,
            // 这里只漏了映射。
            Entries.Add(new NodelistEntryRow
            {
                Author = e.Author,
                RepoName = e.RepoName,
                FirstSeenAt = e.FirstSeenAt,
                LastIngestedAt = e.LastIngestedAt ?? "",
                Source = e.Source,
                Description = e.Description,            // T43i.1+user
                Id = e.Id,
                InstallType = e.InstallType,
                Reference = e.Reference,
                Reference2 = e.Reference2,
                FilesJson = e.FilesJson,
                PipJson = e.PipJson,
                TagsJson = e.TagsJson,
                PreemptionsJson = e.PreemptionsJson,
                Category = e.Category,
                JsPath = e.JsPath,
                NodenamePattern = e.NodenamePattern,
                GitUrl = e.GitUrl,    // v1.0.0.x (2026-09-21) git_url:custom_nodes[].files[0]
            });
        }
        ApplyFilter();
        // 默认选中第一个(当前页切片后)
        if (CurrentPageItems.Count > 0 && SelectedEntry is null)
        {
            SelectedEntry = CurrentPageItems[0];
        }
        await Task.CompletedTask;
    }

    /// <summary>v1.0.0.x T43g+user:把 Entries 按 SearchText 过滤后灌入 _allFiltered + 重置到第 1 页。
    /// T43f 用 FilteredEntries(全量+虚拟滚动),T43g 改成 _allFiltered + 切片(传统分页器)。
    /// 客户端过滤(1500 量级毫秒级),用户敲字 → 立即更新 XAML + ResetPage。
    /// 大小写不敏感,空 = 不过滤。</summary>
    private void ApplyFilter()
    {
        var prevSelected = SelectedEntry;
        _allFiltered = new List<NodelistEntryRow>();
        var q = (_searchText ?? "").Trim();
        if (q.Length == 0)
        {
            foreach (var e in Entries) _allFiltered.Add(e);
        }
        else
        {
            foreach (var e in Entries)
            {
                if (e.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.RepoName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (e.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (e.Category?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (e.TagsJson?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    _allFiltered.Add(e);
                }
            }
        }
        if (_sortMode == NodelistSortMode.Name)
        {
            _allFiltered.Sort((a, b) =>
            {
                var c = StringComparer.OrdinalIgnoreCase.Compare(a.RepoName, b.RepoName);
                return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Author, b.Author);
            });
        }
        else if (_sortMode == NodelistSortMode.Author)
        {
            _allFiltered.Sort((a, b) =>
            {
                var c = StringComparer.OrdinalIgnoreCase.Compare(a.Author, b.Author);
                return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.RepoName, b.RepoName);
            });
        }
        // search 改变总数,留住当前页可能越界 → 重置第 1 页 + 重新切 CurrentPageItems。
        _currentPage = 1;
        LoadCurrentPage();
        RaisePropertyChanged(nameof(IsFilteredEmpty));
        // 过滤后若原选中项被过滤掉,清空选中(让 XAML 右侧 detail 也清空)。
        if (prevSelected is not null && !_allFiltered.Contains(prevSelected))
        {
            SelectedEntry = null;
        }
        // 通知左 list 标题数字 + 分页栏全部变更。
        RaisePageProperties();
    }

    /// <summary>当前页切片 → CurrentPageItems。清空再灌(50 条以内,无性能问题)。</summary>
    private void LoadCurrentPage()
    {
        CurrentPageItems.Clear();
        var start = (_currentPage - 1) * DefaultPageSize;
        var end = Math.Min(start + DefaultPageSize, _allFiltered.Count);
        for (int i = start; i < end; i++)
        {
            CurrentPageItems.Add(_allFiltered[i]);
        }
    }

    /// <summary>跳转到指定页。page 越界或不变 → no-op。Reload + Raise 由调用方负责。</summary>
    private void GoToPage(int page)
    {
        if (page < 1 || page > TotalPages || page == _currentPage) return;
        _currentPage = page;
        LoadCurrentPage();
        RaisePageProperties();
    }

    /// <summary>分页器相关 property + command CanExecute 集中刷新(单方法避免遗漏)。
    /// ApplyFilter / GoToPage / ReloadAsync 调一次就够。</summary>
    private void RaisePageProperties()
    {
        RaisePropertyChanged(nameof(EntriesSummaryText));
        RaisePropertyChanged(nameof(PageInfoText));
        RaisePropertyChanged(nameof(TotalPages));
        RaisePropertyChanged(nameof(CanGoPrev));
        RaisePropertyChanged(nameof(CanGoNext));
        FirstPageCommand.RaiseCanExecuteChanged();
        PrevPageCommand.RaiseCanExecuteChanged();
        NextPageCommand.RaiseCanExecuteChanged();
        LastPageCommand.RaiseCanExecuteChanged();
    }

    /// <summary>左 list 顶部标题:"仓库/作者 (15 / 1504)"。15=过滤后,1504=总数。</summary>
    public string EntriesSummaryText => $"仓库 / 作者({_allFiltered.Count} / {Entries.Count})";

    /// <summary>右 detail 顶部版本列表标题:"版本(N/10)"。N=当前 detail 行数(0-10)。</summary>
    public string SelectedDetailsSummaryText => $"版本({SelectedDetails.Count} / 10)";

    /// <summary>刷新右 detail — 联动 SelectedEntry。</summary>
    private void RefreshSelectedDetails()
    {
        SelectedDetails.Clear();
        if (_selectedEntry is null) return;
        foreach (var d in _repo.GetDetailsByAuthor(_selectedEntry.Author, _selectedEntry.RepoName))
        {
            var row = new DetailRow
            {
                Version = d.Version,
                Description = d.Description,
                Stars = d.Stars?.ToString() ?? "",
                Watchers = d.Watchers?.ToString() ?? "",
                Forks = d.Forks?.ToString() ?? "",
                License = d.License,
                DefaultBranch = d.DefaultBranch,
                UpdatedAt = d.UpdatedAt,
                PushedAt = d.PushedAt,
                HtmlUrl = d.HtmlUrl,
                Language = d.Language,
                OpenIssues = d.OpenIssues?.ToString() ?? "",
                Topics = d.Topics,
                TopicTags = string.IsNullOrWhiteSpace(d.Topics)
                    ? Array.Empty<string>()
                    : d.Topics.Split(',', StringSplitOptions.RemoveEmptyEntries |
                                     StringSplitOptions.TrimEntries),
                Host = d.Host,
                // v1.0.0.x T43h+user:FetchedAt 给 SelectedEntryMeta 显示;RawJson 给 debug panel
                // 「查看完整 GitHub API 响应」按钮弹 RawJsonDialog。
                FetchedAt = d.FetchedAt,
                RawJson = d.RawJson,
            };
            // v1.0.0.x user「云端其实是有这个功能」+ B 方案:raw_json 懒解析
            // branches/recentReleases/releaseCount/latestRelease 给 UI 用。
            // 不写 SQLite,启动 O(1) parse,DetailRow 直接显示。
            //
            // v1.0.0.x (2026-09-16) bug fix:必须在 Add **之前**调 RefreshFromRawJson —
            // DetailRow POCO 没有 INotifyPropertyChanged,Add 进去后 WPF OneWay binding 第一次
            // 拿到的是默认值就画完,后续 setter 默默改 POCO 字段 UI 永远不重画(用户报
            // 「raw json 解析这里为零」就是这个原因)。Topics/TopicTags 在 object initializer
            // 里就算好才正常显示 —— 同款模式。parser 逻辑(/tmp/parse_test) 已独立验证正确。
            row.RefreshFromRawJson();
            SelectedDetails.Add(row);
        }
        RaisePropertyChanged(nameof(SelectedDetailsSummaryText));
    }

    // v1.0.0.x (2026-09-16) T43h+user:「⤴ 增量入库」后台化 ——
    // 用户原话"采用后台任务 不要影响到前台操作,避免前台程序不能动"。
    // 实现:Task.Run 把 IngestAsync 切到 threadpool,前台继续响应分页/搜索/选条目/安装等。
    // IsIngesting 只控制按钮自己禁用(防重入),不再 disable 其他按钮(交给 IsBusy 管)。
    // 进度通过 Progress<T> 自动 marshal 回 UI 线程更新 StatusText(不阻塞后台 worker)。
    // 整个流程不依赖 await —— RelayCommand.Execute 返回 void 即可,fire-and-forget。
    private void StartBackgroundIngest()
    {
        if (IsIngesting) return;
        var jsonFile = System.IO.Path.Combine(NodelistDirectory, NodelistDownloader.SeedFileName);
        if (!System.IO.File.Exists(jsonFile))
        {
            StatusText = $"文件不存在: {jsonFile} — 请先点『⬇ 重新下载』";
            return;
        }
        IsIngesting = true;
        StatusText = "⏳ 后台入库启动中...";
        // Task.Run 切后台线程 —— 不阻塞 UI 线程。
        // 不等待 — IngestCommand.Execute 是 void,fire-and-forget;
        // 异常由 RunIngestBackgroundAsync 内部 catch + 落 nodelist_debug.log(不外抛)。
        _ = Task.Run(async () => await RunIngestBackgroundAsync(jsonFile, "增量入库"));
    }

    // v1.0.0.x (2026-09-21) perf-fix:把下载+入库整段切到后台线程 ——
    // 用户反馈「⬇ 重新下载」点击后严重拖累软件。
    // Root cause:原版没 Task.Run,所有 ingest work 在 UI thread 跑;
    // 5938 个 Progress<T>.Report callback 全部 marshal 回 UI thread 触发
    // LogLines ObservableCollection 高频写入 + StatusText binding 刷新,吃满 UI thread。
    // 镜像 StartBackgroundIngest (line 903-918) 已 ship 的 Task.Run pattern。
    //
    // IsBusy setter 联动链路保持不变(DownloadAndIngestCommand / InstallCommand /
    // DownloadToLocalCommand 全部跟随 IsNotBusy),所以 IsBusy 仍翻,UI 仍然 disable
    // 这些按钮防重入,但前台继续响应分页/搜索/选条目/滚动(只有 IsBusy 关联的 3 个
    // 按钮 disable,跟 StartBackgroundIngest 翻 IsIngesting 只 disable IngestCommand
    // 自己同理)。
    //
    // 进度通过 Progress<T> 自动 marshal callback 到构造时捕获的 SynchronizationContext。
    // 因为 Progress<T> ctor 在 Task.Run 内执行,捕获的是 threadpool 的 null context,
    // fallback 到 ThreadPool.QueueUserWorkItem 在后台线程同步调用回调。
    // LogLines 是 ObservableCollection 必须在 UI 线程写,所以 lambda 内对 UI 的
    // 写入必须显式 _uiDispatcher.InvokeAsync(...) — 这是 Task.Run pattern 相对
    // StartBackgroundIngest 的额外安全网(后者靠 luck / Ingestor 内部不 race)。
    private void DownloadAndIngestAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusText = "⏳ 后台下载+入库启动中...";
        // Task.Run 切后台 thread —— 不阻塞 UI thread,前台继续响应分页/搜索/选条目。
        // 不等待 — DownloadAndIngestCommand.Execute 是 void,fire-and-forget;
        // 异常由内部 catch + 落 nodelist_debug.log(不外抛)。
        _ = Task.Run(async () => await DownloadAndIngestCoreAsync());
    }

    // v1.0.0.x (2026-09-21) perf-fix:DownloadAndIngestAsync 后台执行版本。
    // 跟原版逻辑一致,只是跑在 threadpool 上,IsBusy 仍翻所以 UI 按钮 disable 防重入。
    // StatusText 在后台入口写一次「启动中」,后续进度由 Progress<T> lambda 接管。
    private async Task DownloadAndIngestCoreAsync()
    {
        Services.NodelistDownloader.DownloadResult? dl = null;
        try
        {
            StatusText = "下载 default custom-node-list.json...";
            dl = await _downloader.DownloadDefaultAsync(NodelistDirectory);
            StatusText = $"下载完成 ({dl.SizeBytes / 1024} KB) → {dl.FilePath}";
            // v1.0.0.x (2026-09-21) user:「不应该删除数据库的内容,会以当前发布的数据为版本更新差异」—
            // forceFull 改为 false,跟「⤴ 增量入库」走同一 diff-only 路径,不 DELETE nodelist_entries。
            // 实际行为:磁盘 entries vs JSON keys,新 key 走 ProcessOneAsync (GitHub fetch),旧 key
            // 走 UpdateOnlyAsync (只 upsert 不 fetch)。这样既保留磁盘已验证的数据,又吃新 JSON
            // 里的差异 + 新 entries。
            await RunIngestAsync(dl.FilePath, "重新下载 + 入库", forceFull: false);
        }
        catch (Exception ex)
        {
            // v1.0.0.x (2026-09-15) T43e 修复完成后保留日志 fallback ——
            // 任何后续 NRE / 异常都先落 nodelist_debug.log,Release stack 不可靠。
            TryWriteNreDebugLog("DownloadAndIngestCoreAsync", ex);
            // StatusText + IsBusy 必须在 UI 线程设,因为 IsBusy setter 触发
            // DownloadAndIngestCommand.RaiseCanExecuteChanged 会被 WPF CommandManager
            // 路由到 UI dispatcher;后台线程抛 InvalidOperationException。
            await _uiDispatcher.InvokeAsync(() =>
            {
                StatusText = $"失败:{ex.Message}";
                IsBusy = false;
            });
            return;
        }
        await _uiDispatcher.InvokeAsync(() => IsBusy = false);
    }

    /// <summary>共用的入库流程 + progress + ReloadAsync + IsBusy 设置。</summary>
    /// <param name="forceFull">true = 先 DELETE nodelist_entries + 级联删 details,所有 entry
    /// 重新走 ProcessOneAsync 触发 GitHub API fetch。false = 增量模式,只 upsert 已存在的
    /// entry 字段、不调 fetch(保留 T43h 设计意图:避免每次点击都重拉 5938 个 API)。</param>
    private async Task RunIngestAsync(string jsonFile, string progressLabel, bool forceFull = false)
    {
        // v1.0.0.x (2026-09-21) V4 verify fix:RunIngestAsync 现在被后台 task 调
        // (DownloadAndIngestCoreAsync 在 Task.Run 内 await),entry 处 IsBusy 也必须在
        // UI 线程设。原 plan brief Step 4 只 marshal 了 finally,但 entry `IsBusy = true`
        // 仍是裸调,setter 触发 RaiseCanExecuteChanged → WPF CommandManager 跨线程 →
        // 「调用线程无法访问此对象因为另一个线程拥有此对象」。
        // 镜像 finally 的同款守卫,fix regression。
        await _uiDispatcher.InvokeAsync(() => IsBusy = true);
        try
        {
            await RunIngestCoreAsync(jsonFile, progressLabel, isBackground: false, forceFull: forceFull);
            await ReloadAsync();
        }
        finally
        {
            // v1.0.0.x (2026-09-21) perf-fix:RunIngestAsync 现在被后台 task 调,
            // IsBusy 必须在 UI 线程翻,避免 RaiseCanExecuteChanged 跨线程。
            await _uiDispatcher.InvokeAsync(() => IsBusy = false);
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-16) T43h+user:后台入库 —— 跟 RunIngestAsync 一样的入库流程,
    /// 但只翻 IsIngesting 标志位(给「⤴ 增量入库」按钮用),不动 IsBusy(留给前台流程用)。
    /// 进度通过 Progress<T> 让 Ingestor 自动 marshal 回 UI 线程,后台 worker 不阻塞。
    /// 完成后再 ReloadAsync 一次让用户看到新增 entry。
    /// </summary>
    private async Task RunIngestBackgroundAsync(string jsonFile, string progressLabel)
    {
        // v1.0.0.x (2026-09-21) V4 verify fix:跟 RunIngestAsync 同款问题 —— 镜像
        // 同一 commit 的 fix pattern。StartBackgroundIngest (line 903-918) 把
        // RunIngestBackgroundAsync 包在 Task.Run 内跑 threadpool,所以 IsIngesting entry
        // 也必须 marshal 到 UI thread,否则 setter 触发 RaiseCanExecuteChanged → WPF
        // CommandManager 跨线程 → 「调用线程无法访问此对象因为另一个线程拥有此对象」。
        await _uiDispatcher.InvokeAsync(() => IsIngesting = true);
        try
        {
            await RunIngestCoreAsync(jsonFile, progressLabel, isBackground: true, forceFull: false);
            await ReloadAsync();
        }
        finally
        {
            // v1.0.0.x (2026-09-21) perf-fix:同理 RunIngestBackgroundAsync 跑在 threadpool
            // (被 StartBackgroundIngest 的 Task.Run 调),IsIngesting 翻必须 marshal 回 UI thread。
            await _uiDispatcher.InvokeAsync(() => IsIngesting = false);
        }
    }

    /// <summary>
    /// 共用的入库核心(下载 + 入库 / 后台入库 都走这个):
    /// 1. Progress&lt;NodelistIngestor.IngestProgress&gt;(VM 在 UI 线程 new,自动 marshal 回 UI)
    /// 2. 拉 host/token(从 SQLite source config 或 fallback 到 Host/Token)
    /// 3. await IngestAsync(后台 worker 不会跨线程 dispatch UI)
    /// </summary>
    /// <param name="forceFull">传给 IngestAsync:下载 + 入库路径用 true 强制 refresh + 拉 GitHub;
    /// 后台增量路径用 false 保留 T43h 设计。</param>
    private async Task RunIngestCoreAsync(string jsonFile, string progressLabel, bool isBackground, bool forceFull)
    {
        try
        {
            StatusText = isBackground
                ? $"⏳ 后台入库({progressLabel}):解析 + 入库中..."
                : $"{progressLabel}:解析 + 入库中...";
            var progress = new Progress<NodelistIngestor.IngestEvent>(evt =>
            {
                // v1.0.0.x (2026-09-21) perf-fix:
                // 1. StatusText 限频 —— 5938 个 EntryUpserted 不再每次都触发 binding update;
                //    每 100 entry 才更新一次,LogLines 仍每条写(用户 audit 需要)。
                // 2. UI dispatcher 守卫 —— Progress<T> ctor 在 Task.Run 内执行,捕获的
                //    SynchronizationContext 是 null,callback 实际在后台线程跑;
                //    ObservableCollection (LogLines) 必须在 UI 线程写,所以 lambda 内
                //    所有 UI 操作显式 marshal 到 _uiDispatcher。
                var shouldUpdateStatus = evt.Kind switch
                {
                    NodelistIngestor.IngestEventKind.EntryUpserted =>
                        evt.Current == 0 || evt.Current % 100 == 0 || evt.Current == evt.Total,
                    NodelistIngestor.IngestEventKind.EntryUnchanged =>
                        evt.Current == 0 || evt.Current % 100 == 0 || evt.Current == evt.Total,
                    _ => true  // Started / Completed / EntryFailed / DetailFetched / DetailFailed:全量
                };
                _uiDispatcher.InvokeAsync(() =>
                {
                    switch (evt.Kind)
                    {
                        case NodelistIngestor.IngestEventKind.Started:
                            ClearLogs();
                            IsLogPanelVisible = true;
                            AppendLog($"── 入库启动 — 共 {evt.Total} 条 entry ──");
                            StatusText = isBackground
                                ? $"⏳ 后台入库(0/{evt.Total}):开始..."
                                : $"{progressLabel}(0/{evt.Total}):开始...";
                            break;

                        case NodelistIngestor.IngestEventKind.EntryUpserted:
                            AppendLog($"[新] {evt.Author}/{evt.RepoName}  ({evt.Current}/{evt.Total})");
                            if (shouldUpdateStatus)
                            {
                                StatusText = isBackground
                                    ? $"⏳ 后台入库({evt.Current}/{evt.Total}):{evt.Author}/{evt.RepoName}"
                                    : $"{progressLabel}({evt.Current}/{evt.Total}):{evt.Author}/{evt.RepoName}";
                            }
                            break;

                        case NodelistIngestor.IngestEventKind.EntryUnchanged:
                            // v1.0.0.x (2026-09-21) nodelist-cloud-sync-field-diff:
                            // spec §4.3 — log 行 + StatusText 限频(每 100 entry,跟 EntryUpserted 一致)
                            // 避免 log panel 刷屏(5938 entries 全 fetch 后 unchanged 占多数)。
                            AppendLog($"[unchanged] {evt.Author}/{evt.RepoName}  ({evt.Current}/{evt.Total})");
                            if (shouldUpdateStatus)
                            {
                                StatusText = isBackground
                                    ? $"⏳ 后台入库({evt.Current}/{evt.Total}):{evt.Author}/{evt.RepoName}"
                                    : $"{progressLabel}({evt.Current}/{evt.Total}):{evt.Author}/{evt.RepoName}";
                            }
                            break;

                        case NodelistIngestor.IngestEventKind.EntryFailed:
                            AppendLog($"✗ entry 失败:{evt.Author}/{evt.RepoName} — {evt.Message}");
                            break;

                        case NodelistIngestor.IngestEventKind.DetailFetched:
                            AppendLog($"  详情 ✓ {evt.Author}/{evt.RepoName}");
                            break;

                        case NodelistIngestor.IngestEventKind.DetailFailed:
                            AppendLog($"  详情 ✗ {evt.Author}/{evt.RepoName} — {evt.Message}");
                            break;

                        case NodelistIngestor.IngestEventKind.Completed:
                            var r = evt.Result!;
                            AppendLog($"── 完成 — 扫 {r.EntriesScanned},新增 {r.EntriesNew},跳过 {r.EntriesSkipped}," +
                                      $"详情写入 {r.DetailsWritten}(失败 {r.DetailsFailed}),耗时 {r.Elapsed:hh\\:mm\\:ss} ──");
                            IsLogPanelVisible = false;
                            StatusText = isBackground
                                ? $"✓ 后台入库完成 — 扫 {r.EntriesScanned},新增 {r.EntriesNew},跳过 {r.EntriesSkipped},详情 {r.DetailsWritten}(失败 {r.DetailsFailed})"
                                : $"{progressLabel}完成 — 扫 {r.EntriesScanned},新增 {r.EntriesNew},跳过 {r.EntriesSkipped},详情 {r.DetailsWritten}(失败 {r.DetailsFailed})";
                            break;
                    }
                });
            });
            var (host, token) = _sourceConfig is not null
                ? ((Func<(string, string)>)(() =>
                {
                    var cfg = _sourceConfig.Get();
                    return (cfg.ServerUrl, cfg.ApiToken);
                }))()
                : (Host, Token);
            // v1.0.0.x (2026-09-16) T43i+user:Completed event 已在 IngestAsync 内部 Report(result),
            // VM lambda 已写「── 完成 — ...」行 + 设 IsLogPanelVisible=false + 更新 StatusText。
            // 这里不再二次处理 result(避免重复);保留 var 让后续调试可用。
            var result = await _ingestor.IngestAsync(
                jsonFile, host, token, forceFull: forceFull, progress: progress);
            _ = result;
        }
        catch (Exception ex)
        {
            // v1.0.0.x (2026-09-15) T43e 修复完成后保留日志 fallback —
            // 任何后续 NRE / 异常都先落 nodelist_debug.log,Release stack 不可靠。
            // T43i+user:catch 路径也写一条日志到 LogLines,让用户看到「整体失败」。
            TryWriteNreDebugLog("RunIngestAsync", ex);
            AppendLog($"✗ 整体失败:{ex.Message}");
            StatusText = $"失败:{ex.Message}";
            IsLogPanelVisible = false;
        }
    }

    // v1.0.0.x (2026-09-15) feat/nodelist-market-redesign (T43e) debug helper:
    // 把 NRE / 其他异常 stack 落到 <exe>/nodelist_debug.log,append 模式不覆盖历史。
    // 用户复现后可直接 cat / 截屏发给我做诊断。写文件失败静默(只读盘 / 权限不足
    // 等不影响主流程)。
    private static void TryWriteNreDebugLog(string source, Exception ex)
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            var path = System.IO.Path.Combine(dir, "nodelist_debug.log");
            var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            // v1.0.0.x T43e: 写更完整 context — Exception type + message + stack + InnerException
            // (Release build 行号不可靠,但 stack 里的方法名能定位是哪个 service / method)。
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[{stamp}] [{source}] EXCEPTION TYPE: {ex.GetType().FullName}");
            sb.AppendLine($"[{stamp}] [{source}] MESSAGE: {ex.Message}");
            sb.AppendLine($"[{stamp}] [{source}] STACK:");
            sb.AppendLine(ex.StackTrace ?? "(null)");
            if (ex.InnerException is not null)
            {
                sb.AppendLine($"[{stamp}] [{source}] INNER: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}");
                sb.AppendLine(ex.InnerException.StackTrace ?? "(null)");
            }
            sb.AppendLine("--- end ---");
            System.IO.File.AppendAllText(path, sb.ToString());
        }
        catch
        {
            // 静默 — 不影响主流程
        }
    }

    // v1.0.0.x (2026-09-15) T43g+user 「详情 Action Bar」(3 个 button) ——
    // 浏览器打开 + 复制链接 + 一键安装。选 Entry 后 detail 头按钮启用。

    /// <summary>取选中 entry 的仓库 URL。
    /// v1.0.0.x (2026-09-21) user「将 files 第一个作为项目 git 仓库地址」修:
    /// 之前只看 SelectedDetails[0].HtmlUrl(GitHub API 详情拉到的 html_url),
    /// 但详情未拉是拉(空详情)/ 详情拉失败(HtmlUrl 为空)→ 三个 button 报「无仓库链接」。
    /// 现在优先用 NodelistEntryRow.GitUrl(SQLite nodelist_entries.git_url 列,
    /// raw JSON custom_nodes[].files[0] 提取)—— 这是入库即有,不需要先拉 GitHub API 详情。
    /// fallback 链:
    ///   1. entry.GitUrl(已入库的 files[0] 真仓库 URL,GitHub/Gitee/自建 git 都支持)
    ///   2. SelectedDetails[0].HtmlUrl(GitHub API 详情 html_url,Github 限定)
    ///   3. 拼 https://github.com/{Author}/{RepoName}(老 DB 无 git_url 兜底)
    /// DB single source of truth — git_url 优先于 API 派生字段,避免「DB 有但 UI 没」。</summary>
    private string? GetSelectedRepoUrl()
    {
        var entry = _selectedEntry;
        if (entry is not null && !string.IsNullOrWhiteSpace(entry.GitUrl))
        {
            return entry.GitUrl;
        }
        var first = SelectedDetails.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.HtmlUrl));
        if (first?.HtmlUrl is { } apiUrl && !string.IsNullOrWhiteSpace(apiUrl))
        {
            return apiUrl;
        }
        // 最后兜底:跟 InstallNodeAsync / DownloadToLocalAsync 一样的拼 URL
        return entry is null || string.IsNullOrWhiteSpace(entry.RepoName)
            ? null
            : $"https://github.com/{entry.Author}/{entry.RepoName}";
    }

    // v1.0.0.x (2026-09-15) T43h+user:debug panel 「📄 查看完整 GitHub API 响应」按钮 —
    // 弹 RawJsonDialog 显示 SelectedDetails[0].RawJson(整段 JSON 给调试 / 验证用)。
    // RawJsonDialog 走标准 ShowDialog() 模式(无 CloseRequested 复杂度,只读 + 关闭按钮)。
    private void ShowRawJsonDialog()
    {
        var firstDetail = SelectedDetails.FirstOrDefault();
        var rawJson = firstDetail?.RawJson;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            StatusText = "无 raw_json(该 entry 未拉过 GitHub API 详情)";
            return;
        }
        var dlg = new Views.RawJsonDialog(rawJson)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        dlg.ShowDialog();
    }

    /// <summary>详情「🌐 浏览器打开」—— 走 BrowserLauncher 统一入口(Chrome → Edge → 默认浏览器)。
    /// 项目反馈 [[feedback-browser-chrome-fallback]] 强制统一,严禁直接 Process.Start。</summary>
    private void OpenInBrowser()
    {
        var url = GetSelectedRepoUrl();
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusText = "无仓库链接(未拉过详情)";
            return;
        }
        if (_browserLauncher is null)
        {
            // v1.0.0.x T43g:测试 ctor / 早期 caller 没传 BrowserLauncher —— 不静默,告知用户。
            StatusText = "浏览器打开不可用:未配置 BrowserLauncher";
            return;
        }
        _browserLauncher.OpenWithChromeFallback(url,
            (code, msg, sev) => StatusText = $"打开浏览器失败:{msg}");
        StatusText = $"已在浏览器打开:{url}";
    }

    /// <summary>详情「📋 复制链接」—— 走 System.Windows.Clipboard 静态调用(项目 4 处先例)。
    /// 异常(如剪贴板被其他程序锁住)→ StatusText 提示,不抛给 XAML。</summary>
    private void CopyUrl()
    {
        var url = GetSelectedRepoUrl();
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusText = "无仓库链接";
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(url);
            StatusText = $"已复制:{url}";
        }
        catch (Exception ex)
        {
            StatusText = $"复制失败:{ex.Message}";
        }
    }

    /// <summary>详情「📥 一键安装」—— 弹 EnvPickerDialog 选环境 → 调 <see cref="NodeOperations.InstallAsync"/>
    /// (git clone 到 env 的 custom_nodes/&lt;nodeId&gt;) → 调 <see cref="RequirementsInstaller.InstallNodeRequirementsAsync"/>
    /// 在 env 自己的 venv python 里 <c>pip install -r requirements.txt</c>(过滤 torch 行,无 requirements.txt 自动 skip)。
    /// StatusText 实时报告进度,IsBusy 期间禁用按钮。pip 失败时弹 dialog 让用户决定要不要回滚删除目录。
    /// 无 SelectedEntry / 缺 _envRepo / 缺 _nodeOps / 缺 _requirementsInstaller 时静默提示,不抛。
    /// <para>v1.0.0.x (2026-09-16) T43i.6+user「激活 venv + 在 venv 中执行 pip install」+ Q2 (b) 弹 dialog 回滚:
    /// 之前只 git clone,缺 pip install;现在两段流程绑定,语义对齐「一键安装」字面意思。</para></summary>
    private async Task InstallNodeAsync()
    {
        if (_selectedEntry is null)
        {
            StatusText = "未选中 entry";
            return;
        }
        if (_envRepo is null || _nodeOps is null || _requirementsInstaller is null)
        {
            StatusText = "安装未配置:缺少 envRepo / nodeOps / requirementsInstaller 注入";
            return;
        }
        var entry = _selectedEntry;
        var envs = _envRepo.ListAll();
        if (envs.Count == 0)
        {
            StatusText = "没有可用环境,请先创建 ComfyUI 环境";
            return;
        }

        // 弹环境 picker dialog(复用现成 EnvPickerDialog — 单一可测试 seam ShowOverride)。
        var opts = envs.Select(e => new EnvOption(e.Id, e.Name)).ToList();
        var picked = EnvPickerDialog.Show($"安装 {entry.Author}/{entry.RepoName} → 选择环境", opts);
        if (picked is null)
        {
            StatusText = "已取消";
            return;
        }
        var env = envs.First(e => e.Id == picked.Id);
        // v1.0.0.x (2026-09-21) user「将 files 第一个作为项目 git 仓库地址」:优先用 DB 中存的
        // files[0] 解析后的 git_url(raw JSON 维护方钦定的 clone URL,可能跟 reference URL
        // 不一致 —— reference 偶有 typo,author 字段可能是 display name)。fallback 拼
        // https://github.com/{Author}/{RepoName}.git(老 DB NULL / 异常值防御)。
        var repoUrl = !string.IsNullOrWhiteSpace(entry.GitUrl)
            ? entry.GitUrl
            : $"https://github.com/{entry.Author}/{entry.RepoName}.git";
        // 默认装最新版本;若用户选了某个 version,把它当 targetTag 传给 git checkout。
        // DetailRow.Version 可能是 repoName(未拉详情)或 git tag/sha — 仅当形态像 tag 才传,避免假 commit。
        var rawVersion = SelectedDetails.FirstOrDefault()?.Version;
        string? targetTag = !string.IsNullOrWhiteSpace(rawVersion) && rawVersion != entry.RepoName
            ? rawVersion
            : null;
        // 早算 targetDir — 步骤 2 pip install 要用(InstallAsync 内部会算但结果不返)。
        // env.CustomNodesPath 为空时 InstallAsync 自身会返 Fail,这里不重判。
        var targetDir = Path.Combine(env.CustomNodesPath ?? "", entry.RepoName);

        IsBusy = true;
        try
        {
            StatusText = $"正在安装 {entry.Author}/{entry.RepoName} → {env.Name}...";
            var progress = new Progress<string>(line => StatusText = line);

            // 步骤 1:git clone 到 env 的 custom_nodes/<repoName>。
            var result = await _nodeOps.InstallAsync(
                envId: env.Id,
                nodeId: entry.RepoName,
                repoUrl: repoUrl,
                targetTag: targetTag,
                progress: progress);
            if (!result.Success)
            {
                // git 失败 → 不弹回滚 dialog(目录本来就没 clone 下来),直接报 reason。
                StatusText = $"安装失败(克隆):{result.Reason}";
                return;
            }

            // 步骤 2:在 env 自己的 venv python 里 pip install -r requirements.txt。
            // 节点无 requirements.txt → InstallNodeRequirementsAsync 返 Success(reason="节点无 requirements.txt"),
            // 我们把它翻成"已复制 无需要安装额外库";有 requirements.txt 失败 → 弹回滚 dialog。
            StatusText = $"已克隆,正在 {env.Name} 的 venv 中 pip install requirements.txt...";
            var reqResult = await _requirementsInstaller.InstallNodeRequirementsAsync(
                env, targetDir, progress);

            if (reqResult.Success)
            {
                // 区分"真装成功" vs "无 requirements.txt skip"
                var noReqs = reqResult.Reason?.Contains("节点无 requirements.txt") == true;
                if (noReqs)
                {
                    StatusText = $"已复制到 {env.Name} 无需安装额外库:{entry.Author}/{entry.RepoName} (sha={result.Version ?? "?"})";
                }
                else
                {
                    StatusText = $"安装完成:{entry.Author}/{entry.RepoName} → {env.Name} "
                        + $"(已装 {reqResult.InstalledCount} 个包,sha={result.Version ?? "?"})";
                }
                return;
            }

            // pip 失败 → Q2 (b) 弹回滚 dialog
            var reason = reqResult.Reason ?? "未知原因";
            var rollback = ShowConfirmDialog(
                $"git clone 已成功到\n{targetDir}\n"
                + $"但在 {env.Name} 的 venv 中 pip install 失败:\n{reason}\n\n"
                + "是否回滚(删除已克隆目录)?\n"
                + "选「否」保留目录(可手动到该目录跑 pip install 修复)。",
                "依赖安装失败");
            if (rollback)
            {
                TryDeleteNodeDir(targetDir, entry.RepoName);
                StatusText = $"已回滚:{entry.Author}/{entry.RepoName} 目录已删除 (pip 失败:{reason})";
            }
            else
            {
                StatusText = $"已复制但 pip 失败 → {env.Name}:{reason} (目录保留:{targetDir})";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"安装异常:{ex.Message}";
            TryWriteNreDebugLog("InstallNodeAsync", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Test seam — unit tests set this to intercept the rollback confirmation dialog
    /// (which would call MessageBox.Show and hang in test context). Returns true = rollback.
    /// </summary>
    public Func<string, string, bool>? ShowConfirmDialogOverride { get; set; }

    /// <summary>v1.0.0.x (2026-09-16) T43i.6+user:pip install 失败时弹回滚 dialog。
    /// 默认 <see cref="MessageBox.Show(..., YesNo)"/>,测试可 override。跟 EnvironmentListViewModel
    /// 既有 <c>ShowConfirmDialogOverride</c> 模式对齐(EnvironmentListViewModel.cs:323)。</summary>
    private bool ShowConfirmDialog(string message, string title)
    {
        if (ShowConfirmDialogOverride is not null) return ShowConfirmDialogOverride(message, title);
        var result = MessageBox.Show(
            message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }

    /// <summary>v1.0.0.x (2026-09-16) T43i.6:删除已克隆但 pip 失败的节点目录。
    /// best-effort,失败不抛(留给 git 重新克隆时 NodeOperations.InstallAsync 自己返 Fail "目录已存在")。</summary>
    private void TryDeleteNodeDir(string targetDir, string nodeId)
    {
        try
        {
            if (Directory.Exists(targetDir))
            {
                Directory.Delete(targetDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            // 不抛 — StatusText 已在主路径报告,这里只 warn log
            TryWriteNreDebugLog("TryDeleteNodeDir", ex);
        }
    }

    /// <summary>详情「💾 下载到本地」—— 把选中 entry git clone 到
    /// <c>Settings.LocalNodeDirectory/&lt;repoName&gt;</c>(本地节点,跟 env 的 custom_nodes/ 解耦)。
    /// 调 <see cref="NodeOperations.DownloadAsync"/>,完成后 NodeOperations 内部会 upsert 一条
    /// <c>scanned_nodes</c>(Source="download", EnvId=""),LocalNodes 面板立即可见。
    /// 失败时返回 <c>NodeOperationResult.Fail(reason)</c> 转译到 StatusText。
    /// 无 SelectedEntry / 缺 _nodeOps / 缺 _settings 时静默提示,不抛。
    /// IsBusy 联动同 InstallNodeAsync:防止跟「📥 一键安装」/「⬇ 重新下载」并发(都写磁盘)。</summary>
    private async Task DownloadToLocalAsync()
    {
        if (_selectedEntry is null)
        {
            StatusText = "未选中 entry";
            return;
        }
        if (_nodeOps is null || _settings is null)
        {
            StatusText = "下载未配置:缺少 nodeOps / settings 注入";
            return;
        }
        var entry = _selectedEntry;
        var localDir = _settings.LocalNodeDirectory;
        if (string.IsNullOrWhiteSpace(localDir))
        {
            StatusText = "未配置本地节点目录(Settings.LocalNodeDirectory),请先在 Settings 填写";
            return;
        }
        // v1.0.0.x (2026-09-21) user「将 files 第一个作为项目 git 仓库地址」:同上(InstallNodeAsync
        // 注释),优先用 DB 中存的 git_url,fallback 拼 https://github.com/{Author}/{RepoName}.git。
        var repoUrl = !string.IsNullOrWhiteSpace(entry.GitUrl)
            ? entry.GitUrl
            : $"https://github.com/{entry.Author}/{entry.RepoName}.git";

        IsBusy = true;
        try
        {
            StatusText = $"正在下载 {entry.Author}/{entry.RepoName} → LocalNodes ...";
            var progress = new Progress<string>(line => StatusText = line);
            // 复用 NodeOperations.DownloadAsync(line 283):它会 mkdir + git clone,
            // 然后 upsert ScannedNode(Source="download", EnvId="") — LocalNodeService 立刻可见。
            // targetTag 选 SelectedDetails[0].Version 跟 InstallNodeAsync 同样策略(只传真 tag)。
            var rawVersion = SelectedDetails.FirstOrDefault()?.Version;
            string? targetTag = !string.IsNullOrWhiteSpace(rawVersion) && rawVersion != entry.RepoName
                ? rawVersion
                : null;
            var result = await _nodeOps.DownloadAsync(
                localDir: localDir,
                nodeId: entry.RepoName,
                repoUrl: repoUrl,
                targetTag: targetTag,
                progress: progress);
            StatusText = result.Success
                ? $"下载成功:{entry.Author}/{entry.RepoName} → {Path.Combine(localDir, entry.RepoName)} (sha={result.Version ?? "?"})"
                : $"下载失败:{result.Reason}";
        }
        catch (Exception ex)
        {
            StatusText = $"下载异常:{ex.Message}";
            TryWriteNreDebugLog("DownloadToLocalAsync", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public enum NodelistSortMode
{
    Default,
    Name,
    Author,
}

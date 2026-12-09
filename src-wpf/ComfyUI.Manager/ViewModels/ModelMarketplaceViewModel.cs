using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.ViewModels;

/// <summary>
/// v0.6.20 T8:模型市场 ViewModel。镜像 v0.6.19 WorkflowMarketplaceViewModel 模式:
/// toolbar / kind filter chips / card grid / console panel + 3-state console 可见性。
/// 卡片内容 = ModelEntry (title + Kind badge + NsfwKind badge + per-version CheckBox)。
/// 选中以版本为单位(不是以模型为单位)—— 1 个 CheckBox = 1 个下载任务。
/// </summary>
public class ModelMarketplaceViewModel : INotifyPropertyChanged
{
    private readonly ModelMarketplaceService _marketplace;
    private readonly ModelDownloader _downloader;
    private readonly Settings _settings;
    private readonly AppLogger? _logger;
    // v0.6.22+:可选 settings 持久化钩子 — proxy toggle 写完设置后立即 Save(用户勾选
    // 期待下次重启生效)。null = 测试 ctor 不传,纯内存可写。
    private readonly SettingsRepository? _settingsRepo;
    private readonly DownloadsQueueService? _downloadsQueue;
    private CancellationTokenSource? _refreshCts;
    private string? _lastError;

    private readonly List<ModelEntry> _allModels = new();
    // v0.6.22+:筛选后的全集(kind / NSFW / query 过滤之后)。页码分页建在这个集合上,
    // 不是 _allModels —— 否则筛掉 90% 后页码还按原始条数算,翻页会翻到空白页。
    private readonly List<ModelEntry> _filtered = new();
    // 当前页码,0-based。任何改变 _filtered 内容的筛选都会归零(见 ApplyFilter resetPage)。
    private int _currentPage;
    private bool _userHiddenConsole;
    private string _query = "";
    private ModelKind? _activeKindFilter;
    // v1.0.0.x (2026-09-17):运行时 NSFW 实际状态 — 启动时从 Settings.EnableNsfwInMarketplace
    // 初始化(默认 false,避免尴尬)。setter 在 settings 关时被 guard 拒绝写 true,UI 自动灰掉。
    // 不持久化到 .inf(由 SettingsVM 的 EnableNsfwInMarketplace 负责),VM 只存运行时覆盖。
    private bool _includeNsfw;
    private bool _isBusy;
    // v0.6.22 T6:source 单选 radio — 默认 CivitAI,切换自动重跑当前 query。
    private ModelSourceKind _activeSource = ModelSourceKind.CivitAi;
    // v0.6.22+:分页状态 — _nextCursor=null 表示已无更多(HasNextPage=false)。
    // RefreshAsync / 切 source 都会重置;LoadMoreAsync 拿下一页 + 更新 cursor。
    private string? _nextCursor;
    // v0.6.22+:CivitAI sort + period 过滤 — 用户 2026-08-20 反馈"搜索似乎只传关键词,
    // 不传递其他参数"。HF 不支持这两个参数,VM 仍保持状态但切到 HF 时不影响 API 请求。
    private CivitAiSort _activeSort = CivitAiSort.Newest;
    private CivitAiPeriod _activePeriod = CivitAiPeriod.AllTime;
    // v0.6.22+:CivitAI baseModel 过滤 — 用户 2026-08-20 反馈"模型参数是不是也可以传递?
    // 也就是 base model 列出常规可用的 Model 类型"。chip 单选语义,默认 "All"(不过滤)。
    // HF 不支持 baseModel API 参数,VM 仍保持状态但切到 HF 时不影响 API 请求。
    private CivitAiBaseModel _activeBaseModel = CivitAiBaseModel.All;

    /// <summary>底层 fetch 后被 filter strip 处理的"全集"。</summary>
    public ObservableCollection<ModelEntry> Models { get; } = new();

    /// <summary>已勾选要下载的版本(per-version 多选)。</summary>
    public ObservableCollection<ModelVersionEntry> SelectedVersions { get; } = new();

    /// <summary>UI 行内 Console log,同 v0.6.18.4 BulkUpdate 模式。</summary>
    public ObservableCollection<string> ConsoleLog { get; } = new();

    /// <summary>8 个 kind 过滤选项(Unknown 排除)。</summary>
    public ObservableCollection<ModelKind> KindFilters { get; } = new(
        Enum.GetValues<ModelKind>().Where(k => k != ModelKind.Unknown));

    // v0.6.22+:CivitAI sort + period filter chip 选项 — 用户 2026-08-20 反馈
    // "搜索似乎只传关键词"。枚举值驱动 API 参数,UI chip 直接绑。
    public ObservableCollection<CivitAiSort> SortOptions { get; } = new(
        Enum.GetValues<CivitAiSort>());
    public ObservableCollection<CivitAiPeriod> PeriodOptions { get; } = new(
        Enum.GetValues<CivitAiPeriod>());
    // v0.6.22+:CivitAI baseModel chip 选项 — 跟 sort/period 模式一致(枚举值 → chip)。
    // UI 单选,默认 "All"(不过滤)由 CivitAiBaseModel.All 表示 — 等价于不传 baseModels=。
    public ObservableCollection<CivitAiBaseModel> BaseModelOptions { get; } = new(
        Enum.GetValues<CivitAiBaseModel>());

    // —— Commands ——
    public ICommand RefreshCommand { get; }
    // v0.6.22 T6:SearchCommand — 输入框 Enter 键 + 工具栏 "搜索" 按钮绑的同一命令。
    public ICommand SearchCommand { get; }
    public ICommand DownloadSelectedCommand { get; }
    public ICommand ClearConsoleLogCommand { get; }
    public ICommand HideConsoleCommand { get; }
    // v0.6.22+:toolbar "Console" toggle 按钮 — ✕ 后能再开。
    public ICommand ToggleConsoleVisibilityCommand { get; }
    public ICommand ToggleVersionSelectionCommand { get; }
    // v0.6.22+:分页"加载更多"按钮 — HasNextPage=true 时可点。
    public ICommand LoadMoreCommand { get; }
    // v0.6.22+:页码式分页 — 上一页走缓存(_filtered),下一页缓存不够时自动 LoadMoreAsync 补页。
    public ICommand PrevPageCommand { get; }
    public ICommand NextPageCommand { get; }
    // v1.0.0 T52:卡片每行 📋 按钮 — 把整个 ModelEntry 序列化为 JSON 复制到剪贴板,
    // 用于「📥 模型下载」菜单粘贴导入。CommandParameter = ModelEntry(整张卡片),
    // 不是 ModelVersionEntry(行)— 由 MainWindow sidebar MenuItem + ModelMarketplaceView
    // XAML 的 RelativeSource AncestorType=ItemsControl 决定 DataContext 来源。
    // 失败(测试环境无 clipboard / STA 异常)catch 不抛 — UX 不强制成功。
    public ICommand CopyModelJsonCommand { get; }

    // v1.0.0.x (2026-09-22):恢复 📋 按钮的"复制下载 URL"语义。
    // 用户 2026-09-22 反馈"复制下载地址也是 { 不对"—— T52 task 8 commit ef2a1986f 把这个
    // 按钮从 CopyDownloadUrlCommand 偷偷换成了 CopyModelJsonCommand(整张 ModelEntry JSON)。
    // 这里还原:CommandParameter = ModelVersionEntry(行),取 PrimaryDownloadUrl 写剪贴板。
    // PrimaryDownloadUrl 为空时 fallback 到 Files[0].DownloadUrl(两种 source 都覆盖)。
    public ICommand CopyDownloadUrlCommand { get; }

    // v1.0.0.x (2026-09-18) T51:卡片版本行 📥 下载到 Models 按钮绑的命令。
    // CommandParameter = ModelVersionEntry(从 ItemsControl ItemTemplate 透传)。
    // 行为:弹 DownloadToModelsDialog,选 kind → 调 ModelDownloader.DownloadAsync。
    public ICommand DownloadToModelsCommand { get; }

    public ModelMarketplaceViewModel(
        ModelMarketplaceService marketplace,
        ModelDownloader downloader,
        Settings settings,
        AppLogger? logger,
        // v0.6.22+:可选 SettingsRepository — proxy toggle 写入后立即 Save 到 .manager/settings.json。
        // 留可空让既有 5 参测试 ctor 不破。可空 → 内存 mutation 但不落盘。
        SettingsRepository? settingsRepo = null,
        // v1.0.0.x (2026-09-18) T51:模型市场 → 下载到 Models dialog 触发回调 —
        // 由 MainViewModel 注入(实际弹 dialog)。test 传 null + downloadToModelsOverride
        // 验证 wiring。
        Func<ModelEntry, ModelVersionEntry, Task>? onDownloadToModels = null,
        // v1.0.0.x (2026-09-18) T51:test seam — 直接替代 dialog 调用,验证 command 行为
        // 不依赖 UI(WPF ShowDialog 会阻塞 STA test thread)。
        Action<ModelEntry, ModelVersionEntry>? downloadToModelsOverride = null,
        DownloadsQueueService? downloadsQueue = null)
    {
        _marketplace = marketplace;
        _downloader = downloader;
        _settings = settings;
        _logger = logger;
        _settingsRepo = settingsRepo;
        _downloadsQueue = downloadsQueue;
        // v1.0.0.x (2026-09-17):从 settings 初始化 NSFW 开关 — settings 关闭时 _includeNsfw
        // 起步就 false,UI checkbox 自动 unchecked。用户在 Settings 页改 settings 后再
        // 下次重启或重新打开 view 时才生效(R4 决策:settings POCO 无 INPC,跨 VM 通知复杂)。
        // 兼容测试 ctor 传 null settings:fallback 到 false(默认行为,不破坏既有 5 参测试)。
        _includeNsfw = settings?.EnableNsfwInMarketplace ?? false;

        RefreshCommand = new RelayCommand(async _ => await RefreshAsync(), _ => !IsBusy);
        // v0.6.22 T6:SearchCommand — 复用 RefreshAsync 实现,语义 = "用当前输入 + 当前 source 重查"。
        SearchCommand = new RelayCommand(async _ => await RefreshAsync(), _ => !IsBusy);
        DownloadSelectedCommand = new RelayCommand(
            async _ => await DownloadSelectedAsync(),
            _ => SelectedVersions.Count > 0 && !IsBusy);
        ClearConsoleLogCommand = new RelayCommand(_ => ConsoleLog.Clear());
        HideConsoleCommand = new RelayCommand(_ =>
        {
            _userHiddenConsole = true;
            OnPropertyChanged(nameof(IsConsoleVisible));
        });
        // v0.6.22+:toolbar Console toggle — 可见 → 隐藏;隐藏 → 显示(有内容/busy 时)。
        // 注意:!IsConsoleVisible 的写法是错的 — 它只会在已隐藏时再设隐藏(无变化)。
        // 正确:把当前 visibility 状态映射到 _userHiddenConsole(可见→true 隐藏,隐藏→false 再显)。
        ToggleConsoleVisibilityCommand = new RelayCommand(_ =>
        {
            _userHiddenConsole = IsConsoleVisible;
            OnPropertyChanged(nameof(IsConsoleVisible));
        });
        ToggleVersionSelectionCommand = new RelayCommand(p =>
        {
            if (p is ModelVersionEntry v)
            {
                if (SelectedVersions.Contains(v)) SelectedVersions.Remove(v);
                else SelectedVersions.Add(v);
            }
        });
        // v0.6.22+:LoadMoreCommand — Cursor!=null 时可点,LoadMoreAsync 取下一页 append 到 _allModels。
        LoadMoreCommand = new RelayCommand(
            async _ => await LoadMoreAsync(),
            _ => !IsBusy && HasNextPage);
        PrevPageCommand = new RelayCommand(_ => PrevPage(), _ => !IsBusy && CanGoPrev);
        NextPageCommand = new RelayCommand(async _ => await NextPageAsync(), _ => !IsBusy && CanGoNext);
        // v1.0.0 T52:CopyModelJsonCommand — 参数是 ModelEntry(整张卡片,不是 row),
        // 序列化为 JSON(outer snake_case per [JsonPropertyName] + nested PascalCase)
        // 写到剪贴板。「📥 模型下载」菜单粘后用 PropertyNameCaseInsensitive 反序列化。
        // UnsafeRelaxedJsonEscaping 让中文 title 不 escape。
        CopyModelJsonCommand = new RelayCommand(p =>
        {
            if (p is ModelEntry m)
            {
                try
                {
                    var options = new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        WriteIndented = true,
                        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    };
                    var json = JsonSerializer.Serialize(m, options);
                    Clipboard.SetText(json);
                    AppendConsole($"[复制] Model JSON ({m.Title}) 已复制到剪贴板");
                }
                catch (Exception ex)
                {
                    _logger?.Warn("model-marketplace", $"clipboard 写入失败: {ex.Message}");
                }
            }
        });
        // v1.0.0.x (2026-09-22→23):📋 按钮复制"类型+模型名+下载链接"三行文本。
        // 用户原话"复制时带上下载地址和模型名字"(T52 v5 前);后 T52 v4 (3008fe21f)
        // 把 Downloads sink 改成 3-line (Kind/Name/URL) 直接入队跳过 Dialog,但 source
        // 没跟上,user 反馈"复制到剪贴板还是只有两行"。T54 修复:
        //   Line 1 = Kind friendly name(走 ModelKindExtensions.ToFriendlyName,
        //            Parent=Other/Unknown 写 "Other" 触发 sink Dialog fallback)
        //   Line 2 = Title (Parent?.Title,空时保留但仍写三行,Title 留空)
        //   Line 3 = URL
        // Parent 断链 / Title 缺失 → 退到 2-line "Title\nURL"(保留原 fallback,不破坏
        // "无 Parent stub" 测试路径)。URL 为空静默 no-op + console 提示。
        CopyDownloadUrlCommand = new RelayCommand(p =>
        {
            if (p is not ModelVersionEntry v) return;
            var url = !string.IsNullOrEmpty(v.PrimaryDownloadUrl)
                ? v.PrimaryDownloadUrl
                : v.Files?.FirstOrDefault()?.DownloadUrl ?? "";
            if (string.IsNullOrEmpty(url))
            {
                AppendConsole($"[复制] 版本 {v.Name} 无下载链接,跳过");
                return;
            }
            var title = v.Parent?.Title;
            if (string.IsNullOrWhiteSpace(title)) title = "";
            string payload;
            string kindLabel = "";
            if (v.Parent is { } parent)
            {
                // T54:Parent 在场 → 3-line "Kind\nTitle\nURL"。
                kindLabel = parent.Kind.ToFriendlyName();
                payload = $"{kindLabel}\n{title}\n{url}";
            }
            else
            {
                // Parent 断链(stub/测试)→ 保留原 2-line fallback,不破坏既有测试。
                payload = string.IsNullOrEmpty(title) ? url : $"{title}\n{url}";
            }
            try
            {
                Clipboard.SetText(payload);
                AppendConsole(
                    $"[复制] {v.Name} 已复制 ({payload.Length} 字符)"
                    + (string.IsNullOrEmpty(kindLabel) ? "" : $",类型「{kindLabel}」")
                    + (string.IsNullOrEmpty(title) ? "" : $",含标题「{title}」"));
            }
            catch (Exception ex)
            {
                _logger?.Warn("model-marketplace", $"clipboard 写入失败: {ex.Message}");
            }
        });

        // v1.0.0.x (2026-09-18) T51:DownloadToModelsCommand — 命令参数 = ModelVersionEntry
        // (从卡片版本行按钮 CommandParameter 透传)。DataContext.ModelEntry 隐式从
        // v.Parent 拿。override 优先(MainViewModel 在 test 时直接验证);否则回调到
        // MainViewModel.ShowDownloadToModelsDialogAsync(真弹 dialog)。
        DownloadToModelsCommand = new RelayCommand(async p =>
        {
            if (p is ModelVersionEntry v && v.Parent is ModelEntry m)
            {
                if (downloadToModelsOverride is not null)
                    downloadToModelsOverride(m, v);
                else if (onDownloadToModels is not null)
                    await onDownloadToModels(m, v);
            }
        });

        // 3-state console visibility:任何 ConsoleLog 变化触发 IsConsoleVisible 重算
        ConsoleLog.CollectionChanged += OnConsoleLogChanged;
        // v0.6.22+:Models 集合变化触发 IsEmpty 重算 — empty overlay Visibility 用。
        Models.CollectionChanged += (_, _) =>
        {
            // v1.0.0.x (2026-12-05) 修复:IsEmptyAndNotBusy 也依赖 Models.Count,
            // 之前只通知 IsEmpty → 加载结束后集合为空时,空态 overlay 不刷新。
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(IsEmptyAndNotBusy));
        };
    }

    // —— Bindable properties ——
    public string Query
    {
        get => _query;
        set
        {
            if (_query == value) return;
            _query = value;
            OnPropertyChanged();
            // v0.6.22 T6:UI 改为 Enter 键 / 搜索按钮显式触发 — 不再 auto-filter on type。
        }
    }

    public ModelKind? ActiveKindFilter
    {
        get => _activeKindFilter;
        set
        {
            if (_activeKindFilter == value) return;
            _activeKindFilter = value;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    /// <summary>
    /// v0.6.22+:NSFW/Mature 内容开关。默认 true(全显示);切换时 fire-and-forget
    /// <see cref="RefreshAsync"/> 重 fetch(用户 2026-08-20 反馈
    /// "因为我们就需要完整的非NSFW数据" — 仅 post-filter 缓存拿的是旧 nsfw=true
    /// 拉回的子集,不是 source 全量 SFW 数据)。
    ///
    /// v1.0.0.x (2026-09-17) 改:derived getter pattern ——
    /// 关闭 settings.EnableNsfwInMarketplace 时 getter 永远返 false,UI 自动 unchecked,
    /// setter 拒绝写 true(避免"尴尬"场景)。用户在 Settings 勾选启用后,setter 走原逻辑。
    /// 持久化由 SettingsVM.EnableNsfwInMarketplace 负责,VM 只存运行时覆盖(_includeNsfw)。
    /// </summary>
    public bool IncludeNsfw
    {
        // 兼容测试 ctor 传 null settings:fallback false(永远关 NSFW 跟测试场景无冲突)
        get => _includeNsfw && (_settings?.EnableNsfwInMarketplace ?? false);
        set
        {
            // settings 关 → 强制 false,不触发 refresh,提示用户先在 Settings 启用
            if (!(_settings?.EnableNsfwInMarketplace ?? false))
            {
                OnPropertyChanged(); // 强制 UI 重新读 getter(回到 false)
                return;
            }
            if (_includeNsfw == value) return;
            _includeNsfw = value;
            OnPropertyChanged();
            _ = RefreshAsync();
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-17):用户是否在 Settings 启用 NSFW 模型查询。
    /// View 绑 IsEnabled — 关闭时 NSFW CheckBox 灰掉,鼠标 hover tooltip 提示先开 Settings。
    /// 与 IncludeNsfw 区别:EnableNsfwInMarketplace 是「开关是否启用」(gating),
    /// IncludeNsfw 是「当前 view 是否要显示」(runtime toggle)。Settings 关 → 两者都强制 false。
    /// </summary>
    public bool EnableNsfwInMarketplace => _settings?.EnableNsfwInMarketplace ?? false;

    /// <summary>
    /// v1.0.0.x (2026-09-17):NSFW checkbox IsEnabled 绑定的语义化别名。
    /// 直接 return EnableNsfwInMarketplace — 让 XAML 名字更具语义(IsNsfwCheckboxEnabled 一看就懂
    /// 是 checkbox 能否交互,EnableNsfwInMarketplace 偏向"是否启用这个 feature")。
    /// 兼容测试 ctor 传 null settings:fallback false(checkbox 灰掉跟 tests 场景无冲突)。
    /// </summary>
    public bool IsNsfwCheckboxEnabled => _settings?.EnableNsfwInMarketplace ?? false;

    /// <summary>
    /// v0.6.22 T6:toolbar source 单选 radio — 默认 CivitAI,切换 radio 自动用当前 query
    /// 重跑拉取(走 service-layer sourceFilter,避免 view-time 过滤造成的"看不到被禁 source")。
    /// PropertyChanged → fire-and-forget RefreshAsync;IsBusy 守卫防止并发。
    /// </summary>
    public ModelSourceKind ActiveSource
    {
        get => _activeSource;
        set
        {
            if (_activeSource == value) return;
            _activeSource = value;
            OnPropertyChanged();
            _ = RefreshAsync();
        }
    }

    // v0.6.22+: per-source "使用代理" toggle 移出 model marketplace view(用户 2026-08-20
    // 反馈 "勾选代理直接在设置中勾选就好了,就不要在界面中选择是否使用代理")。
    // Per-source proxy 设置仍通过 SettingsView → 模型市场 段(对应 SettingsViewModel 属性
    // ModelSourceCivitAiUseProxy / ModelSourceHuggingFaceUseProxy)配置。此 VM 内的
    // CivitAiUseProxy / HuggingFaceUseProxy / IsGlobalProxyEnabled 已删除。

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsConsoleVisible));
            // v0.6.22+:loading overlay 用 NotIsBusy / empty overlay IsEmpty 用 — IsBusy 翻转时同步通知。
            OnPropertyChanged(nameof(NotIsBusy));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(IsEmptyAndNotBusy));
            (RefreshCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (SearchCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (DownloadSelectedCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (LoadMoreCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (PrevPageCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (NextPageCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// v0.6.22+:loading overlay IsEnabled 状态 — true = 不在加载,卡片 grid 可交互。
    /// IsBusy 翻转时 setter 内同步 fire(同 WorkflowMarketplaceViewModel 模式)。
    /// </summary>
    public bool NotIsBusy => !IsBusy;

    /// <summary>
    /// v0.6.22+:empty overlay 状态 — Models 0 条且不在加载时显示 "未找到匹配模型"。
    /// Models.CollectionChanged hook 同步 fire;IsBusy 翻转时也 fire(加载中永远不显示 empty)。
    /// </summary>
    public bool IsEmpty => Models.Count == 0;

    /// <summary>
    /// v1.0.0.x (2026-12-02):空态 overlay 只在「加载结束且结果为空」时显示。
    /// 之前直接绑 IsEmpty,加载中也 true → 空态文案和 loading 文案叠在一起。
    /// </summary>
    public bool IsEmptyAndNotBusy => Models.Count == 0 && !IsBusy;

    /// <summary>
    /// 3-state console visibility:!userHidden &amp;&amp; (IsBusy || hasContent)。
    /// 用户主动 ✕ 关闭后必须保留意图,直到下次 RefreshAsync/DownloadSelectedAsync 复位。
    /// </summary>
    public bool IsConsoleVisible => !_userHiddenConsole && (IsBusy || ConsoleLog.Count > 0);

    /// <summary>
    /// v0.6.22++:Console 反向滚动 + 时间戳 — 用户 2026-08-21 反馈 "模型市场 console 中使用反向滚动,
    /// 也就是最上面的为最新,另外为日志加上时间戳"。所有 log entry 走这里统一格式化:
    ///   1. 行首加 <c>[HH:mm:ss]</c> 时间戳(同秒多次调用即时反映 — 不缓存上次秒)
    ///   2. Insert(0, ...) 让最新行始终在最上面,scroll viewer 无需 auto-scroll handler
    /// 旧的 <c>ConsoleLog.Add(x)</c> 调用仍 OK(直接绕过 helper),但新代码必须走这里。
    /// </summary>
    public void AppendConsole(string line)
    {
        ConsoleLog.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {line}");
    }

    /// <summary>
    /// v0.6.22+:还有更多可加载 = 当前 source 返回过 nextCursor,且不是空。
    /// 切换 query/source 后下次 RefreshAsync 重置。
    /// </summary>
    public bool HasNextPage => !string.IsNullOrEmpty(_nextCursor);

    /// <summary>
    /// v0.6.22+:当前已加载总条数 — UI 显示 "已加载 N 条"。
    /// </summary>
    public int LoadedCount => _allModels.Count;

    /// <summary>每页显示条数。API 首页拉 50 / 续页 100,一页 20 条读起来更舒服。</summary>
    public const int PageSize = 20;

    /// <summary>筛选后的总条数(kind / NSFW / query 之后) — 页码的分母来源。</summary>
    public int TotalFilteredCount => _filtered.Count;

    /// <summary>
    /// 筛选后的总页数,至少 1(空结果也显示"第 1/1 页"而不是 0)。
    /// 注意分母是 <see cref="_filtered"/> 而非 <see cref="_allModels"/>:勾 checkpoint 之类的
    /// kind chip 会让页数立刻重算,ApplyFilter 同时把页码归零。
    /// </summary>
    public int TotalPages => Math.Max(1, (int)Math.Ceiling(_filtered.Count / (double)PageSize));

    /// <summary>当前页码,1-based(UI 显示用)。</summary>
    public int CurrentPageNumber => _currentPage + 1;

    public bool CanGoPrev => _currentPage > 0;

    /// <summary>本地还有下一页,或 source 还能再拉一页(点下一页时自动补拉)。</summary>
    public bool CanGoNext => _currentPage + 1 < TotalPages || HasNextPage;

    /// <summary>
    /// v0.6.22+:CivitAI 排序方式 — chip 点击触发 RefreshAsync 重新拉取(切 sort 必重 fetch)。
    /// 默认 Newest(API 默认值);切换到 HuggingFace 时 chip 隐藏,但属性保留 — 不影响 HF 请求。
    /// </summary>
    public CivitAiSort ActiveSort
    {
        get => _activeSort;
        set
        {
            if (_activeSort == value) return;
            _activeSort = value;
            OnPropertyChanged();
            _ = RefreshAsync();
        }
    }

    /// <summary>
    /// v0.6.22+:CivitAI 时间窗口 — chip 点击触发 RefreshAsync 重新拉取。
    /// 默认 AllTime;同 ActiveSort,切到 HF 时 chip 隐藏但属性保留。
    /// </summary>
    public CivitAiPeriod ActivePeriod
    {
        get => _activePeriod;
        set
        {
            if (_activePeriod == value) return;
            _activePeriod = value;
            OnPropertyChanged();
            _ = RefreshAsync();
        }
    }

    /// <summary>
    /// v0.6.22+:CivitAI baseModel 过滤 — chip 点击触发 RefreshAsync 重新拉取(用户 2026-08-20
    /// 反馈"模型参数是不是也可以传递?也就是 base model 列出常规可用的 Model 类型")。
    /// chip 单选语义,默认值 <see cref="CivitAiBaseModel.All"/> 表示"不过滤"(不附加
    /// <c>baseModels=</c> URL 参数);其他值映射到 CivitAI baseModel 名 + 跟 query 内
    /// 自动识别的 baseModel keyword 合并(见 <see cref="Services.ModelSources.CivitAiModelSource.DetectBaseModels"/>)。
    /// 切到 HuggingFace 时 chip 隐藏,属性值保留不影响 HF 请求(HF 接收 baseModel 但 no-op)。
    /// </summary>
    public CivitAiBaseModel ActiveBaseModel
    {
        get => _activeBaseModel;
        set
        {
            if (_activeBaseModel == value) return;
            _activeBaseModel = value;
            OnPropertyChanged();
            _ = RefreshAsync();
        }
    }

    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (_lastError == value) return;
            _lastError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLastError));
        }
    }

    public bool HasLastError => !string.IsNullOrEmpty(_lastError);

    // —— Operations ——
    public async Task RefreshAsync()
    {
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _refreshCts, cts);
        try { prev?.Cancel(); } catch { }
        try { prev?.Dispose(); } catch { }

        IsBusy = true;
        LastError = null;
        _userHiddenConsole = false;  // reset user-hidden on new refresh
        // v0.6.22+:分页 — 切 query/source/filter 都从第一页开始。RefreshAsync 用 LoadPageAsync
        // 而不是 LoadAllAsync 是关键:LoadAllAsync 内部循环 maxResults=50 后就停,根本不知道
        // "还有更多" — UI 上 Load more 按钮永远 disabled。LoadPageAsync 返回 nextCursor,
        // source 还有更多时 _nextCursor 非空 → HasNextPage=true → 按钮可点。
        _nextCursor = null;
        try
        {
            string? pageFailure = null;
            // v0.6.22++:Progress<string> 在 VM 端构造 — ctor 捕获 UI SynchronizationContext,
            // service 内 Report() 自动 marshal 回 UI 线程 → AppendConsole 安全。
            var progress = new Progress<string>(line =>
            {
                AppendConsole(line);
                if (line.Contains("] 失败:", StringComparison.Ordinal))
                    pageFailure = line;
            });
            // VM-side await MUST NOT use .ConfigureAwait(false) — continuation runs on UI sync ctx,
            // touching Models.Clear() / Add() requires WPF-friendly context.
            var (entries, nextCursor) = await _marketplace.LoadPageAsync(
                _query, cursor: null, pageSize: 50, sourceFilter: _activeSource,
                sort: _activeSort, period: _activePeriod,
                progress: progress, includeNsfw: _includeNsfw, baseModel: _activeBaseModel.ApiValue(),
                ct: cts.Token);
            if (cts.IsCancellationRequested) return;
            _allModels.Clear();
            _allModels.AddRange(entries);
            _nextCursor = nextCursor;
            if (entries.Count == 0 && pageFailure is not null)
                LastError = pageFailure;
            ApplyFilter();
            _logger?.Info("model-marketplace",
                $"DEBUG refresh: _allModels={_allModels.Count} _filtered={_filtered.Count} Models={Models.Count} curPage={_currentPage}");
            OnPropertyChanged(nameof(HasNextPage));
            OnPropertyChanged(nameof(LoadedCount));
            (LoadMoreCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 已被更新的 RefreshAsync 取代,静默退出。
        }
        catch (Exception ex)
        {
            _logger?.Warn("model-marketplace", $"刷新失败: {ex.Message}");
            AppendConsole($"[错误] 刷新失败: {ex.Message}");
            LastError = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, cts))
            {
                IsBusy = false;
            }
        }
    }

    /// <summary>
    /// v0.6.22+:分页"加载更多" — 拿下一页 append 到 _allModels,更新 _nextCursor。
    /// 不重置现有数据(append 而非 replace),用户可看到逐渐累积的结果。
    /// HasNextPage=false 时按钮禁用。
    /// </summary>
    public async Task LoadMoreAsync()
    {
        if (IsBusy || !HasNextPage) return;
        IsBusy = true;
        try
        {
            var progress = new Progress<string>(line => AppendConsole(line));
            var (entries, nextCursor) = await _marketplace.LoadPageAsync(
                _query, _nextCursor, pageSize: 100, sourceFilter: _activeSource,
                sort: _activeSort, period: _activePeriod,
                progress: progress, includeNsfw: _includeNsfw, baseModel: _activeBaseModel.ApiValue(),
                ct: CancellationToken.None);
            var seen = _allModels.Select(m => (m.Source, m.SourceId)).ToHashSet();
            foreach (var e in entries)
            {
                if (seen.Add((e.Source, e.SourceId)))
                    _allModels.Add(e);
            }
            _nextCursor = nextCursor;
            // 追加数据不动当前页码 —— 用户正在第 3 页时补拉不该把他弹回第 1 页。
            ApplyFilter(resetPage: false);
            OnPropertyChanged(nameof(HasNextPage));
            OnPropertyChanged(nameof(LoadedCount));
            (LoadMoreCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
        catch (Exception ex)
        {
            _logger?.Warn("model-marketplace", $"加载更多失败: {ex.Message}");
            AppendConsole($"[错误] 加载更多失败: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>上一页 — 纯本地翻页,数据已在 <see cref="_filtered"/> 缓存里,不重新请求。</summary>
    public void PrevPage()
    {
        if (_currentPage == 0) return;
        _currentPage--;
        RebuildPageSlice();
        RaisePagingChanged();
    }

    /// <summary>
    /// 下一页 — 本地还有缓存页就直接翻;缓存到底但 source 还有 cursor 时先拉一页再翻。
    /// 拉完仍凑不满新一页(比如新增条目全被 kind filter 筛掉)则停在当前页。
    /// </summary>
    public async Task NextPageAsync()
    {
        if (IsBusy) return;
        if (_currentPage + 1 >= TotalPages)
        {
            if (!HasNextPage) return;
            await LoadMoreAsync();
            if (_currentPage + 1 >= TotalPages) return;
        }
        _currentPage++;
        RebuildPageSlice();
        RaisePagingChanged();
    }

    public async Task DownloadSelectedAsync()
    {
        if (SelectedVersions.Count == 0 || IsBusy) return;
        var versions = SelectedVersions.ToList();
        if (_downloadsQueue is not null)
        {
            foreach (var v in versions)
            {
                var kind = v.Parent.Kind;
                var subfolder = kind.ToComfyUiSubfolder();
                var fileName = ModelsPathHelper.DefaultFileName(v.Parent.Title, v.Name);
                var targetPath = ModelsPathHelper.BuildTargetPath(
                    _settings.DefaultModelsDirectory ?? "", subfolder, fileName);
                _downloadsQueue.Enqueue(v.Parent, v, kind, targetPath);
            }
            SelectedVersions.Clear();
            AppendConsole($"[队列] 已将 {versions.Count} 个模型加入下载队列（可在「模型下载」页查看进度与暂停）");
            return;
        }
        IsBusy = true;
        _userHiddenConsole = false;
        try
        {
            // Progress<string> captures the current SynchronizationContext (UI thread) at
            // construction — Report() automatically marshals back to UI thread.
            var progress = new Progress<string>(line => AppendConsole(line));
            // v0.6.22+:ModelsDirectory 字段已硬删,改用 DefaultModelsDirectory (同时担任 env-create
            // junction 目标 + 模型市场下载目录)。空字符串时 ModelDownloader 内部 fallback。
            var summary = await _downloader.DownloadBatchAsync(
                versions, _settings.DefaultModelsDirectory, progress);
            AppendConsole(
                $"[完成] 成功 {summary.Succeeded}, 失败 {summary.Failed}, 耗时 {summary.TotalDuration.TotalSeconds:F1}s");
        }
        catch (Exception ex)
        {
            _logger?.Error("model-download", $"批量下载异常: {ex.Message}");
            AppendConsole($"[错误] {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 重建 <see cref="_filtered"/> 并投影当前页到 <see cref="Models"/>。
    /// <paramref name="resetPage"/>=true(筛选条件变了 / 重新搜索)时回到第 1 页 —— 筛选后总页数
    /// 会变,停在旧页码可能落到空白页。LoadMoreAsync 追加数据时传 false 保住当前页码。
    /// </summary>
    private void ApplyFilter(bool resetPage = true)
    {
        var filtered = _allModels.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(_query))
        {
            filtered = filtered.Where(m =>
                m.Title.Contains(_query, StringComparison.OrdinalIgnoreCase));
        }
        if (_activeKindFilter is { } k)
        {
            filtered = filtered.Where(m => m.Kind == k);
        }
        // v0.6.22+:NSFW filter — IncludeNsfw=false 时只保留 SFW(Mature/NSFW 隐藏)。
        if (!_includeNsfw)
        {
            filtered = filtered.Where(m => m.NsfwKind == ModelNsfwKind.SFW);
        }
        _filtered.Clear();
        _filtered.AddRange(filtered);
        _currentPage = resetPage ? 0 : Math.Min(_currentPage, TotalPages - 1);
        RebuildPageSlice();
        RaisePagingChanged();
    }

    private void RebuildPageSlice()
    {
        Models.Clear();
        foreach (var m in _filtered.Skip(_currentPage * PageSize).Take(PageSize)) Models.Add(m);
    }

    private void RaisePagingChanged()
    {
        OnPropertyChanged(nameof(TotalFilteredCount));
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(CurrentPageNumber));
        OnPropertyChanged(nameof(CanGoPrev));
        OnPropertyChanged(nameof(CanGoNext));
        (PrevPageCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (NextPageCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void OnConsoleLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(IsConsoleVisible));
    }

    // —— INotifyPropertyChanged ——
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Views.LocalModels;

namespace ComfyUI.Manager.ViewModels;

/// <summary>v1.0.0.x (2026-09-17) T48:本地模型视图模型 — 瘦到 file-list-only。
/// 扫 <c>Settings.DefaultModelsDirectory</c>,按 <c>SourceId</c> 合并多版本,顶部 kind chip filter
/// + SearchText 防抖搜索 + 3 视图模式(Cards/List/Thumbnails)。仅暴露 Open Folder / Copy Full Path
/// 两个 ContextMenu 命令 — Star / CivitAI 查询 / Hash 链全部删除。</summary>
public sealed class LocalModelsViewModel : INotifyPropertyChanged
{
    private readonly Settings _settings;
    private readonly ModelFilesystemScanner _scanner;
    private readonly AppLogger? _logger;
    private readonly LocalModelSettingsRepository? _localModelsSettings;

    private readonly RelayCommand _reloadCommand;
    private readonly RelayCommand _openFolderCommand;
    private readonly RelayCommand _copyFullPathCommand;

    /// <summary>v1.0.0 Console panel:用户 ✕ 关闭意图必须保留,下次 Reload 复位。</summary>
    private bool _userHiddenConsole;

    /// <summary>v1.0.0.x (2026-09-17) T48:scanner 返回的 raw 列表 — ReloadAsync 末尾填,
    /// <see cref="RebuildCardsAndChips"/> 消费。直接 ObservableCollection 让
    /// <see cref="RebuildCardsAndChips"/> 走 CollectionChanged 增量更新 cards。</summary>
    private readonly ObservableCollection<DownloadedModel> _streamedRaw = new();

    private List<LocalModelCard> _allCards = new();
    private LocalModelCard? _selectedCard;

    // v1.0.0.x (2026-09-17) T46:SearchText 当前值(从 model_settings 还原,setter 写回)。
    private string _searchText = "";
    // v1.0.0.x (2026-09-17) T46:1ms 防抖 DispatcherTimer handle(Stop/Dispose 由 handle 自己负责)。
    private IDisposable? _filterTimerHandle;
    // v1.0.0.x (2026-09-17) T46:防抖 timer 触发的 ApplyFilter 计数(测试 seam)。
    private int _filterApplyCount;
    // v1.0.0.x (2026-09-17) T46:test seam — 测试可注入即时触发的 fake timer。
    internal Func<Action, TimeSpan, IDisposable>? FilterTimerFactory { get; set; }

    public ObservableCollection<LocalModelCard> FilteredModels { get; } = new();
    public ObservableCollection<KindChip> KindChips { get; } = new();
    /// <summary>v1.0.0 Console panel:[scan]/[fast-path] 等日志流(空,scanner 不 emit 行 — 保留供未来扩展)。</summary>
    public ObservableCollection<string> ConsoleLog { get; } = new();
    /// <summary>v1.0.0 Console panel:三态可见性 = !_userHiddenConsole && (IsBusy || ConsoleLog.Count > 0)。</summary>
    public bool IsConsoleVisible =>
        !_userHiddenConsole && (IsBusy || ConsoleLog.Count > 0);

    public string? EmptyMessage { get; private set; }
    public bool IsBusy { get; private set; }
    /// <summary>v1.0.0 T2:View 绑 IsEmpty 切 empty state vs card grid。</summary>
    public bool IsEmpty => EmptyMessage is not null;
    /// <summary>首次扫描时(scanner 还没产数据 + IsBusy=true)显示"加载中…"overlay。
    /// 已有卡片时不挡 card grid — 直接刷新现有数据,toolbar 显示细"刷新中…"指示。</summary>
    public bool ShowLoadingOverlay => IsBusy && _allCards.Count == 0;
    /// <summary>v1.0.0.x (2026-09-18) T49 Tier 1 Bug A:扫描中但已有数据(切走切回 background refresh)
    /// → toolbar 显示细"刷新中…"指示。首屏 _allCards=0 + IsBusy=true 不算(让 ShowLoadingOverlay 占满)。</summary>
    public bool IsRefreshingInBackground => IsBusy && _allCards.Count > 0;
    /// <summary>v1.0.0.x (2026-09-18) T49 Tier 1 Bug C:防御"啥也没有"真空状态 ——
    /// _allCards > 0 但 FilteredModels.Count = 0(搜索全过滤 / kind chip 全过滤)→ 真无数据 → IsEmpty=false(空),用户看到啥也没有。
    /// IsNoMatch = true → UI 显示"无匹配项"提示,引导用户清搜索/切 kind chip。</summary>
    public bool IsNoMatch => _allCards.Count > 0 && FilteredModels.Count == 0 && !IsBusy;
    /// <summary>v1.0.0.x (2026-09-18) T49:IsNoMatch UI 提示文案。配合 IsNoMatch=true 时显示。</summary>
    public string NoMatchMessage => _allCards.Count == 0
        ? string.Empty
        : (string.IsNullOrEmpty(_searchText) && _activeChip?.Kind is null)
            ? "暂无已下载模型"
            : $"无匹配项(共 {_allCards.Count} 个模型被过滤掉)";

    /// <summary>v1.0.0.x (2026-09-18) T49:ContentControl Visibility 派生 ——
    /// 真数据展示(非空、非无匹配):!(IsEmpty || IsNoMatch) → Visible。
    /// 把 IsEmpty / IsNoMatch 两个状态合并成一个 UI 判定,XAML 不需要 MultiBinding。</summary>
    public bool IsShowingContent => !IsEmpty && !IsNoMatch;

    /// <summary>v1.0.0.x (2026-09-18) T49:MainViewModel 在 new VM 后调一次 InitializeAsync。
    /// VM 内部 _initialized 标记防重入 — 切走 sidebar 再切回不重扫。</summary>
    private bool _initialized;

    /// <summary>v1.0.0.x (2026-09-18) T49:首次进入 LocalModels view 的入口 ——
    /// 防双触的 ReloadAsync 包装。第二次调用 no-op,VM 不重扫,用户切走切回 sidebar
    /// 看到的是上一次数据(更新用 ReloadCommand 手动触发或后续后台轮询)。</summary>
    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        await ReloadAsync().ConfigureAwait(true);
    }

    public ICommand ReloadCommand => _reloadCommand;
    /// <summary>v1.0.0.x T48:explorer.exe /select 打开 card.SourcePath 所在文件夹。文件不存在 → log warning。</summary>
    public ICommand OpenFolderCommand => _openFolderCommand;
    /// <summary>v1.0.0.x T48:复制 card.SourcePath 到剪贴板。空 → log warning。</summary>
    public ICommand CopyFullPathCommand => _copyFullPathCommand;

    public event PropertyChangedEventHandler? PropertyChanged;

    private KindChip? _activeChip;
    public KindChip? ActiveChip
    {
        get => _activeChip;
        set
        {
            _activeChip = value;
            PropertyChanged?.Invoke(this, new(nameof(ActiveChip)));
            ApplyFilter();
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-17) T46:LocalModelsView toolbar 搜索框文本。
    /// setter 立即写回 model_settings.localmodels.search 持久化,
    /// 同时启 1ms 防抖 timer 重应用 filter(连续打字只触发 1 次 ApplyFilter)。
    /// 空字符串 = 不过滤;非空 → <see cref="LocalModelCard.SearchableText"/> 用
    /// OrdinalIgnoreCase Contains 匹配。
    /// </summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText == value) return;
            _searchText = value ?? "";
            PropertyChanged?.Invoke(this, new(nameof(SearchText)));
            _localModelsSettings?.Set(SearchFilterMigration.Key, _searchText);
            // 1ms 防抖:Stop 旧 timer + Start 新 timer → UI thread batching 多键连击成 1 次 ApplyFilter。
            _filterTimerHandle?.Dispose();
            _filterTimerHandle = StartFilterTimer();
        }
    }

    /// <summary>v1.0.0.x T46:测试用 — 注入一个 Action callback,每次 ApplyFilter 跑过尾部时被调用。</summary>
    internal Action? FilterAppliedCallback { get; set; }

    // ===== v1.0.0.x (2026-09-17) T47:T6 视图模式持久化 =====

    /// <summary>v1.0.0.x T47:T6 视图模式 enum — 启动从 model_settings.localmodels.view_mode 还原,
    /// setter 立即写回 DB。ContentControl.ContentTemplateSelector 拿这个值路由 3 个 DataTemplate。</summary>
    private ViewMode _activeViewMode = ViewMode.Cards;

    /// <summary>v1.0.0.x T47:ContentControl.ContentTemplateSelector 绑这个值路由
    /// Cards / List / Thumbnails 3 个 DataTemplate。setter 不触发 ApplyFilter ———
    /// 视图切换只换 container,Filter 内容不变,无重算必要。</summary>
    public ViewMode ActiveViewMode
    {
        get => _activeViewMode;
        set
        {
            if (_activeViewMode == value) return;
            _activeViewMode = value;
            PropertyChanged?.Invoke(this, new(nameof(ActiveViewMode)));
            _localModelsSettings?.Set("localmodels.view_mode", value.ToString());
        }
    }

    /// <summary>v1.0.0.x T46:测试用 — 注入 Func 代替真实 DispatcherTimer。</summary>
    private IDisposable StartFilterTimer()
    {
        Action onTick = ApplyFilter;
        var factory = FilterTimerFactory;
        if (factory is null)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
            t.Tick += (_, _) => onTick();
            t.Start();
            return new DispatcherTimerHandle(t);
        }
        return factory(onTick, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>DispatcherTimer 包装成 IDisposable,跟 <see cref="SplashViewModel"/> 同模式。</summary>
    private sealed class DispatcherTimerHandle : IDisposable
    {
        private readonly DispatcherTimer _timer;
        public DispatcherTimerHandle(DispatcherTimer timer) => _timer = timer;
        public void Dispose() => _timer.Stop();
    }

    /// <summary>
    /// v1.0.0.x (2026-09-17) T48:4 参数 ctor — 只保留必要的依赖。
    /// T48 前 VM 接收 12 参数(含 CivitAI / hash / overrides / files cache / operations / stars);
    /// 整个 chain 删除后只剩 settings + scanner + logger + 可选的 UI 状态 repo。
    /// </summary>
    public LocalModelsViewModel(
        Settings settings,
        ModelFilesystemScanner scanner,
        AppLogger? logger = null,
        LocalModelSettingsRepository? localModelsSettings = null)
    {
        _settings = settings;
        _scanner = scanner;
        _logger = logger;
        _localModelsSettings = localModelsSettings;

        // View mode 还原
        if (_localModelsSettings is not null)
        {
            var viewModeStr = _localModelsSettings.GetOrDefault("localmodels.view_mode", nameof(ViewMode.Cards));
            if (Enum.TryParse<ViewMode>(viewModeStr, out var vm))
            {
                _activeViewMode = vm;
            }
        }
        // Search text 还原:老 Settings.LocalModelsFilter 迁到 model_settings,再读 model_settings。
        if (_localModelsSettings is not null)
        {
            SearchFilterMigration.Migrate(
                _localModelsSettings,
                settings.LocalModelsFilter,
                v => settings.LocalModelsFilter = v ?? "");
            var persistedSearch = _localModelsSettings.Get(SearchFilterMigration.Key);
            if (!string.IsNullOrEmpty(persistedSearch))
            {
                _searchText = persistedSearch;
            }
        }

        // Console panel:CollectionChanged 触发 IsConsoleVisible 重算
        ConsoleLog.CollectionChanged += (_, _) =>
            PropertyChanged?.Invoke(this, new(nameof(IsConsoleVisible)));

        // v1.0.0.x (2026-09-18) T49:vm ctor placeholder 占位 — ctor 不 fire ReloadAsync,
        // MainViewModel.ShowLocalModels 调 InitializeAsync() fire-and-forget。
        // 文案改"正在加载..."暗示"马上要扫",区别于 "暂无已下载模型" 真无数据态。
        EmptyMessage = "正在加载本地模型...";
        PropertyChanged?.Invoke(this, new(nameof(EmptyMessage)));
        PropertyChanged?.Invoke(this, new(nameof(IsEmpty)));
        PropertyChanged?.Invoke(this, new(nameof(IsRefreshingInBackground)));

        _reloadCommand = new RelayCommand(_ => _ = ReloadAsync(), _ => !IsBusy);
        _openFolderCommand = new RelayCommand(p => OpenFolder(p as LocalModelCard));
        _copyFullPathCommand = new RelayCommand(p => CopyFullPath(p as LocalModelCard));

        // v1.0.0.x (2026-09-17) T48:KindChip 改成 record(Kind, Display, Count)— 之前用的
        // KindChip.All 静态成员随 T47 ViewMode 重设计时一并删除。ctor 阶段默认 chip 先构造
        // 一个 count=0 placeholder,RebuildKindChips() 紧接着用真实 count 替换。
        _activeChip = new KindChip(null, "全部", 0);
        RebuildKindChips();
    }

    /// <summary>v1.0.0.x T48:reload — 同步枚举磁盘文件,无 streaming / Phase 1-2 / DB persist / hash chain。
    /// 用户反馈 "本地模型一直出在加载中" 的根因(T47 streaming Phase 1-2 通道)已删除:
    /// 现在是纯 Task.Run + 一次性 RebuildCardsAndChips,IsBusy 在 await 完成后立刻 false。</summary>
    public async Task ReloadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        PropertyChanged?.Invoke(this, new(nameof(IsBusy)));
        PropertyChanged?.Invoke(this, new(nameof(ShowLoadingOverlay)));
        _reloadCommand.RaiseCanExecuteChanged();

        var dir = _settings.DefaultModelsDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            EmptyMessage = "未设置 Models 目录,请在「应用设置」中配置";
            _streamedRaw.Clear();
            _allCards = new List<LocalModelCard>();
            RebuildKindChips();
            ApplyFilter();
        }
        else
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                ConsoleLog.Clear();
                _userHiddenConsole = false;
                PropertyChanged?.Invoke(this, new(nameof(IsConsoleVisible)));

                var rows = await Task.Run(() => _scanner.Scan(dir)).ConfigureAwait(true);
                _streamedRaw.Clear();
                // v1.0.0.x (2026-09-18):按 kind 分批 flush 到 UI ——
                // 用户反馈"数据没有依次写入",根因不是 scanner 慢(speedup 已修),
                // 而是 192 个文件一次性 RebuildCardsAndChips → FilteredModels 192 次
                // CollectionChanged → WPF 布局 starv → 视觉"瞬间空白→突然全部"。
                // 按 kind 切批:每收完一个 kind 的文件就 RebuildCardsAndChips 一次,
                // 用户看到 kind chip + 该 kind cards 逐步出现。
                if (rows.Count > 0)
                {
                    var sw2 = System.Diagnostics.Stopwatch.StartNew();
                    var byKind = rows.GroupBy(r => r.Kind).OrderBy(g => g.Key.ToString()).ToList();
                    foreach (var group in byKind)
                    {
                        foreach (var r in group) _streamedRaw.Add(r);
                        RebuildCardsAndChips();
                    }
                    _logger?.Info("local-models",
                        $"[scan] streamed {rows.Count} files in {byKind.Count} kind batches, ui-flush {(int)sw2.ElapsedMilliseconds} ms");
                }
                else
                {
                    RebuildCardsAndChips();
                }
                EmptyMessage = _allCards.Count == 0 ? "暂无已下载模型" : null;
                _logger?.Info("local-models",
                    $"[scan] 完成,枚举到 {rows.Count} 个文件,耗时 {(int)sw.ElapsedMilliseconds} ms");
            }
            catch (Exception ex)
            {
                // v1.0.0.x (2026-09-18) T49:Release build stack 不可靠,Release inline +
                // 重排,`:line N` 常指向 await 行而非 throw site;每个 await/字段读 try/catch
                // pin + log full stack,跑一遍拿 MESSAGE + ToString 真实 site 比反复读 stack 快。
                // (per memory feedback_wpf_release_stack_release_unreliable.md)
                _logger?.Warn("local-models", $"scan failed: {ex}");
                EmptyMessage = $"扫描失败:{ex.Message}";
            }
        }

        IsBusy = false;
        PropertyChanged?.Invoke(this, new(nameof(IsBusy)));
        PropertyChanged?.Invoke(this, new(nameof(ShowLoadingOverlay)));
        PropertyChanged?.Invoke(this, new(nameof(EmptyMessage)));
        PropertyChanged?.Invoke(this, new(nameof(IsEmpty)));
        _reloadCommand.RaiseCanExecuteChanged();
    }

    /// <summary>v1.0.0.x T48:ContextMenu「📂 打开所在文件夹」 — explorer.exe /select 打开。
    /// 路径为空或文件不存在 → log warning 不抛。Windows-only(非 Windows 平台
    /// 调用方应禁用按钮,但 VM 仍 graceful handle)。</summary>
    private void OpenFolder(LocalModelCard? card)
    {
        if (card is null || string.IsNullOrEmpty(card.SourcePath)) return;
        try
        {
            if (!System.IO.File.Exists(card.SourcePath))
            {
                _logger?.Warn("local-models", $"OpenFolder: file not found {card.SourcePath}");
                return;
            }
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{card.SourcePath}\"");
        }
        catch (Exception ex)
        {
            _logger?.Warn("local-models", $"OpenFolder failed: {ex.Message}");
        }
    }

    /// <summary>v1.0.0.x T48:ContextMenu「📋 复制完整路径」 — 复制 card.SourcePath 到剪贴板。
    /// 空路径 → log warning;WPF Clipboard 在 STA 线程访问,本方法应从 UI 线程调用(command execute 默认)。</summary>
    private void CopyFullPath(LocalModelCard? card)
    {
        if (card is null || string.IsNullOrEmpty(card.SourcePath))
        {
            _logger?.Warn("local-models", "CopyFullPath: empty source path");
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(card.SourcePath);
        }
        catch (Exception ex)
        {
            _logger?.Warn("local-models", $"CopyFullPath failed: {ex.Message}");
        }
    }

    /// <summary>v1.0.0 T-D5:用 _streamedRaw 重算 _allCards + KindChips + FilteredModels。</summary>
    private void RebuildCardsAndChips()
    {
        _allCards = GroupToCards(_streamedRaw);
        RebuildKindChips();
        ApplyFilter();

        PropertyChanged?.Invoke(this, new(nameof(EmptyMessage)));
        PropertyChanged?.Invoke(this, new(nameof(IsEmpty)));
        PropertyChanged?.Invoke(this, new(nameof(ShowLoadingOverlay)));
        PropertyChanged?.Invoke(this, new(nameof(IsRefreshingInBackground)));
        PropertyChanged?.Invoke(this, new(nameof(IsNoMatch)));
        PropertyChanged?.Invoke(this, new(nameof(NoMatchMessage)));
        PropertyChanged?.Invoke(this, new(nameof(IsShowingContent)));
    }

    /// <summary>v1.0.0 T-D5:按 SourceId 分组生成 LocalModelCard。
    /// v1.0.0.x T48:只用 11 个剩余字段(SourceId/Title/Kind/Source/VersionCount/LatestDownloadedAt/
    /// SourceUrl/PreviewImagePath/SourcePath/FileSize/IsStarred)—— Hash / MatchedDetail /
    /// MatchSource / LocalPathOverride 全部删除,civitai hash chain 整链下线。</summary>
    private List<LocalModelCard> GroupToCards(IEnumerable<DownloadedModel> raw)
    {
        return raw
            .GroupBy(d => d.SourceId)
            .Select(g =>
            {
                var latestRecord = g.OrderBy(d => d.DownloadedAt).Last();
                var latest = g.Max(d => d.DownloadedAt);
                return new LocalModelCard(
                    SourceId: g.Key,
                    Title: latestRecord.Title ?? "",
                    Kind: latestRecord.Kind,
                    Source: latestRecord.Source,
                    VersionCount: g.Count(),
                    LatestDownloadedAt: latest,
                    SourceUrl: null,
                    PreviewImagePath: latestRecord.PreviewImagePath,
                    SourcePath: latestRecord.FullPath ?? "",
                    FileSize: 0,
                    IsStarred: false);
            })
            .OrderByDescending(c => c.LatestDownloadedAt ?? DateTime.MinValue)
            .ToList();
    }

    private void RebuildKindChips()
    {
        KindChips.Clear();
        KindChips.Add(new KindChip(null, "全部", _allCards.Count));
        var byKind = _allCards.GroupBy(c => c.Kind).OrderBy(g => g.Key.ToString());
        foreach (var g in byKind)
        {
            KindChips.Add(new KindChip(g.Key, g.Key.ToString(), g.Count()));
        }
    }

    private void ApplyFilter()
    {
        // v1.0.0.x T46:SearchText + kind chip 双过滤(T48 删除 StarsOnlyFilter)。
        FilteredModels.Clear();
        var search = _searchText;
        var hasSearch = !string.IsNullOrEmpty(search);
        var kindFilter = _activeChip?.Kind;
        foreach (var c in _allCards)
        {
            if (kindFilter is not null && c.Kind != kindFilter) continue;
            if (hasSearch && c.SearchableText.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) continue;
            FilteredModels.Add(c);
        }
        // 防抖路径触发时计 1 次(RebuildCardsAndChips / chip 切换路径不算)。
        Interlocked.Increment(ref _filterApplyCount);
        FilterAppliedCallback?.Invoke();
        // v1.0.0.x (2026-09-18) T49:IsNoMatch 派生自 FilteredModels.Count,
        // 搜索/kind chip 改动 ApplyFilter 后必须通知 UI 重算这两个 property。
        PropertyChanged?.Invoke(this, new(nameof(IsNoMatch)));
        PropertyChanged?.Invoke(this, new(nameof(NoMatchMessage)));
        PropertyChanged?.Invoke(this, new(nameof(IsShowingContent)));
    }

    /// <summary>v1.0.0 Console panel:用户点 ✕ — 清空行 + 记录"用户主动隐藏"意图。</summary>
    public void ClearConsoleLog()
    {
        _userHiddenConsole = true;
        ConsoleLog.Clear();
    }
}

public sealed record KindChip(ModelKind? Kind, string Display, int Count);

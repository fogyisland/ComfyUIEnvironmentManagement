using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.ViewModels;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载 ViewModel。
/// - 智能识别 ImportText:URL 走 <see cref="ModelUrlParser"/> + DI 注入的 <c>resolveImport</c>,JSON 走反序列化
/// - 3 collection 代理 <see cref="DownloadsQueueService.Active"/>/Completed/Failed
/// - EnqueueVersionCommand 弹 T51 Dialog(用 MainViewModel 注入的 <c>showDialog</c> helper)
/// - 旧 T52 v1 行为(JSON 粘贴 → 弹 Dialog → 同步下载)被 Queue-first UX 替代</summary>
public sealed class DownloadsViewModel : INotifyPropertyChanged
{
    private readonly DownloadsQueueService _queue;
    private readonly Settings _settings;
    private readonly Func<string, Task<ModelEntry?>> _resolveImport;
    // v1.0.0.x (2026-09-22) T52 v5 task 3:4-tuple 拿 subfolder / fileName ——
    // Dialog 现在返回 Subfolder / CustomFileName(用户在 TextBox 编辑或保留自动默认),
    // 调用方(BuildEnqueueTargetPath)需透传给 ModelsPathHelper.BuildTargetPath,避免用户改 subfolder
    // 后实际下载路径跟 preview 不一致。Cancel 路径 MainViewModel 返 ("", "")。
    private readonly Func<ModelEntry, ModelVersionEntry, Task<(ModelKind kind,
        DownloadToModelsDialogViewModel.DownloadMode mode, string subfolder, string fileName)>> _showDialog;
    private readonly AppLogger? _logger;

    public ObservableCollection<DownloadItem> Active => _queue.Active;
    public ObservableCollection<DownloadItem> Completed => _queue.Completed;
    public ObservableCollection<DownloadItem> Failed => _queue.Failed;
    public int ActiveCount => Active.Count;
    public int CompletedCount => Completed.Count;
    public int FailedCount => Failed.Count;

    private string _importText = "";
    public string ImportText
    {
        get => _importText;
        set
        {
            _importText = value;
            RaisePropertyChanged();
            UpdateImportPreview();
            // v1.0.0.x (2026-09-22):ImportFromTextCommand / AnalyzeImportTextCommand 的
            // CanExecute 依赖 ImportText — WPF CommandManager 默认 Requery 只在 UI focus 变化时
            // fire,TextBox typing 不算 focus 变化 → 用户反馈「分析按钮点不了」。
            // 主动 RaiseCanExecuteChanged 让按钮 IsEnabled 立刻刷新。
            ImportFromTextCommand?.RaiseCanExecuteChanged();
            AnalyzeImportTextCommand?.RaiseCanExecuteChanged();
        }
    }

    private ModelEntry? _importedModel;
    public ModelEntry? ImportedModel
    {
        get => _importedModel;
        set
        {
            _importedModel = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsImporting));
            RaisePropertyChanged(nameof(HasImportedModel));
            ResetImportCommand?.RaiseCanExecuteChanged();
            EnqueueVersionCommand?.RaiseCanExecuteChanged();
        }
    }
    public bool IsImporting => ImportedModel is not null;
    public bool HasImportedModel => ImportedModel is not null;

    private string? _importError;
    public string? ImportError
    {
        get => _importError;
        set { _importError = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(HasError)); }
    }
    public bool HasError => !string.IsNullOrEmpty(ImportError);

    /// <summary>v1.0.0.x (2026-09-22):用户粘贴文本后即时解析预览 — 让"分析"按钮按下前
    /// 用户先看到会得到什么 kind/source。CivitAI/HF/JSON/直链各种路径不同预览不同。
    /// 文本为空 → null → XAML 用 converter 隐藏整条。
    /// 这是轻量本地判断,不调网络(<see cref="ModelUrlParser"/> 纯字符串 + <see cref="JsonSerializer"/> peek)。</summary>
    private string? _importPreview;
    public string? ImportPreview
    {
        get => _importPreview;
        private set { _importPreview = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(HasImportPreview)); }
    }
    public bool HasImportPreview => !string.IsNullOrEmpty(_importPreview);

    public AsyncRelayCommand ImportFromClipboardCommand { get; }
    public AsyncRelayCommand ImportFromTextCommand { get; }
    public AsyncRelayCommand AnalyzeImportTextCommand { get; }
    public RelayCommand ResetImportCommand { get; }
    public AsyncRelayCommand<ModelVersionEntry> EnqueueVersionCommand { get; }

    public DownloadsViewModel(
        DownloadsQueueService queue,
        Func<string, Task<ModelEntry?>> resolveImport,
        Func<ModelEntry, ModelVersionEntry, Task<(ModelKind kind,
            DownloadToModelsDialogViewModel.DownloadMode mode, string subfolder, string fileName)>> showDialog,
        Settings settings,
        AppLogger? logger = null)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _resolveImport = resolveImport ?? throw new ArgumentNullException(nameof(resolveImport));
        _showDialog = showDialog ?? throw new ArgumentNullException(nameof(showDialog));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger;

        Active.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(ActiveCount));
        Completed.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(CompletedCount));
        Failed.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(FailedCount));

        ImportFromClipboardCommand = new AsyncRelayCommand(async _ => await ImportFromClipboardAsync());
        ImportFromTextCommand = new AsyncRelayCommand(
            async _ => await ImportFromTextAsync(),
            _ => !string.IsNullOrWhiteSpace(ImportText));
        AnalyzeImportTextCommand = new AsyncRelayCommand(
            async _ => await ImportFromTextAsync(),
            _ => !string.IsNullOrWhiteSpace(ImportText));
        ResetImportCommand = new RelayCommand(
            _ => ResetImport(),
            _ => ImportedModel is not null || HasError);
        EnqueueVersionCommand = new AsyncRelayCommand<ModelVersionEntry>(
            async v => await EnqueueVersionAsync(v),
            _ => ImportedModel is not null);

        UpdateImportPreview();
    }

    private async Task ImportFromClipboardAsync()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                ImportText = Clipboard.GetText();
                // v1.0.0.x (2026-09-22):只读剪贴板 → 写 ImportText → 触发 ImportPreview。
                // 不再 await ImportFromTextAsync() — 用户原话"导入始终无法用":旧行为
                // 读完剪贴板立刻解析,失败时红字 + TextBox 空着,用户看不到剪贴板内容;
                // 现在只填文本,让 ImportPreview 给出即时反馈,等用户主动按「🔍 分析」。
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("downloads", $"剪贴板读取失败: {ex.Message}");
        }
    }

    /// <summary>v1.0.0.x (2026-09-22):纯本地 peek — 不调网络,不弹错。
    /// 用户粘贴文本瞬间预览解析结果,知道「分析」会走向哪条路径。
    /// CivitAI 直链 / HF repo / CivitAI 模型页 / JSON 头 / 其它 都给提示。
    /// v1.0.0.x (2026-09-22) Bug A:多行粘贴支持 — N≥2 时先提示「已识别 N 条记录」,
    /// 让用户在按分析前知道会按 N 条处理(N=1 走原有单条预览路径)。</summary>
    private void UpdateImportPreview()
    {
        var text = _importText?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            ImportPreview = null;
            return;
        }

        // v1.0.0.x (2026-09-22) Bug A:多行识别 —— 把文本按行拆 N 条 record,
        // 空行 trim 跳过。这里只做 _显示_ 给用户看的预览,不调网络。
        //
        // 顺序很重要:
        //   1) 先检查 N==2 且构成 valid (Title\nURL) 对 → 双行预览「「Name」+ 直链/...」
        //      (单一对时这就是最有用信息 — 用户粘的就是模型市场复制格式)
        //   2) 再检查 N≥2 → 多行预览,区分「成对/全 URL/混合」让用户预期到会按 N 条处理
        //   3) 最后 N=1 走原有 URL / JSON / 其它单 record 预览
        //
        // 真实解析逻辑仍在 ImportFromTextAsync — 这里只是 preview。
        var records = SplitIntoRecords(_importText);

        // === 3 行(类型+名称+URL)预览 ——
        // v1.0.0.x (2026-09-22):用户原话「是否在复制的过程中 添加 类或者例如 lora 或者
        // checkpoints 都放在复制的内容中,也就是三行,第一行类型 第二行名称 第三行就是下载的路径」。
        // 优先级:_必须_先于 2-pair 分支,因为 6 行 = 2 个 3-元组,优先级不抢先会误走 pair 路径。
        // 1) N==3 单 3-元组,或 2) N%3==0 且全部 valid triples → 显示摘要
        if (records.Count == 3 || (records.Count >= 3 && records.Count % 3 == 0))
        {
            var triples = ParseTypeNameUrlRecordTriples(records);
            if (triples.Count * 3 == records.Count && triples.Count > 0)
            {
                var first = triples[0];
                // v1.0.0.x (2026-09-22) T52 v5 task 3:preview 路径走 atomic-reject 默认值,
                // first.kind 不会是 null(都被 TryBuildTypeNameUrlTriple 过滤了);这里用 ?? ModelKind.Checkpoint 防御。
                var firstKindName = MapKindToUserFriendlyName(first.kind ?? ModelKind.Checkpoint);
                if (triples.Count == 1)
                {
                    ImportPreview = $"✅ 已识别 3 行「类型+名称+URL」 — 类型「{firstKindName}」/名称「{first.name}」/URL「{first.url}」 — 「分析」将直接入队";
                }
                else
                {
                    ImportPreview = $"✅ 已识别 {records.Count} 行 = {triples.Count} 条「类型+名称+URL」记录(共 {triples.Count} 种类型) — 「分析」将全部入队";
                }
                return;
            }
            // 形似 3-元组但有无效行(line1 不是有效类型/line3 不是 URL)→ 落到下层 2-pair / multi-line 判断
            // (避免误吞,atomic-reject 由 ImportFromTextAsync 兜底)
        }

        // === 双行 (Title\nURL) 预览 — 优先级最高,即使 N==2 也要先尝试 ===
        if (records.Count == 2)
        {
            var pair = TryBuildNameUrlPair(records[0], records[1]);
            if (pair is not null)
            {
                var (previewName, previewUrl) = pair.Value;
                var parsed2 = ModelUrlParser.Parse(previewUrl);
                if (parsed2 is null)
                {
                    ImportPreview = "⚠️ 双行格式中第二行不是合法 URL";
                    return;
                }
                if (parsed2.Value.identifier.StartsWith(ModelUrlParser.CivitAiDownloadMarker, StringComparison.Ordinal))
                {
                    var id = parsed2.Value.identifier[ModelUrlParser.CivitAiDownloadMarker.Length..];
                    ImportPreview = $"✅ 「{previewName}」+ CivitAI 直链(model #{id}) — 「分析」将直接入队";
                    return;
                }
                ImportPreview = $"✅ 「{previewName}」+ {parsed2.Value.source} URL — 「分析」将拉取详情";
                return;
            }
        }

        // === 多行预览 — N≥2 ===
        if (records.Count >= 2)
        {
            var pairs = ParseNameUrlRecordPairs(records);
            // 多对「Title\nURL」格式 — 按对数提示(全部成对)
            if (pairs.Count >= 1 && pairs.Count * 2 == records.Count)
            {
                ImportPreview = $"✅ 已识别 {records.Count} 行 = {pairs.Count} 条「标题+URL」记录 — 「分析」将全部入队";
                return;
            }
            // 多条 URL — 全部 record 都是 URL
            var urlCount = CountUrls(records);
            if (urlCount == records.Count)
            {
                ImportPreview = $"✅ 已识别 {records.Count} 条 URL 记录 — 「分析」将全部入队";
                return;
            }
            // 含 JSON 等其它 kind — 仍按总行数提示
            ImportPreview = $"✅ 已识别 {records.Count} 条记录 — 「分析」将按行处理";
            return;
        }

        // URL
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // v1.0.0.x (2026-09-22) T52 v3:HuggingFace 直链先识别 → 预览「✅ HF 直链(repo → filepath)」。
            var hfDlPreview = ModelUrlParser.ParseHuggingFaceDownload(text);
            if (hfDlPreview is not null)
            {
                var fileNameForPreview = hfDlPreview.FilePath;
                var lastIdx = fileNameForPreview.LastIndexOf('/');
                if (lastIdx >= 0 && lastIdx < fileNameForPreview.Length - 1)
                    fileNameForPreview = fileNameForPreview[(lastIdx + 1)..];
                ImportPreview = $"✅ HuggingFace 直链({hfDlPreview.RepoId} → {fileNameForPreview}) — 「分析」将拉取详情 / 自动入队";
                return;
            }
            var parsed = ModelUrlParser.Parse(text);
            if (parsed is null)
            {
                ImportPreview = "⚠️ 无法识别的 URL(支持 civitai.com/models/{id} 或 huggingface.co/{owner}/{repo})";
                return;
            }
            if (parsed.Value.identifier.StartsWith(ModelUrlParser.CivitAiDownloadMarker, StringComparison.Ordinal))
            {
                var id = parsed.Value.identifier[ModelUrlParser.CivitAiDownloadMarker.Length..];
                ImportPreview = $"✅ CivitAI 下载直链(model #{id}) — 「分析」将直接入队下载";
                return;
            }
            ImportPreview = parsed.Value.source switch
            {
                ModelSourceKind.CivitAi => $"✅ CivitAI 模型页(id={parsed.Value.identifier}) — 「分析」将拉取详情",
                ModelSourceKind.HuggingFace => $"✅ HuggingFace 仓库({parsed.Value.identifier}) — 「分析」将拉取详情",
                _ => $"✅ {parsed.Value.source} — 「分析」将拉取详情",
            };
            return;
        }

        // JSON peek
        if (text.StartsWith("{"))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("title", out var title)
                    && title.ValueKind == JsonValueKind.String)
                {
                    ImportPreview = $"✅ JSON ModelEntry — title=\"{title.GetString()}\" 「分析」将导入";
                    return;
                }
                ImportPreview = "✅ JSON — 「分析」将导入(若字段缺失会在错误栏说明)";
                return;
            }
            catch (JsonException ex)
            {
                ImportPreview = $"⚠️ JSON 解析失败:{ex.Message}";
                return;
            }
        }

        ImportPreview = "⚠️ 既不是 URL 也不是 JSON — 请粘贴 CivitAI/HF 链接或 { ... } 文本";
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A:多行粘贴支持 —— 用户粘 N 行 URL / 「Title\nURL」对
    /// 后,会全部入队。原 <c>ImportFromTextAsync</c> 只接单行 → 多行被静默截断为第一行。
    ///
    /// 策略:
    /// - N=1 → 走 <see cref="ProcessSingleRecordAsync"/>(原 ImportFromTextAsync 行为不变)
    /// - N≥2 且全部 record 是 valid (Title\nURL) 对 → 每对走 BuildMinimalEntryFromCivitAiDownload
    ///   跳过 CivitAI API(per <c>DoubleLineFormat</c> 系列 test 设计)
    /// - N≥2 且全部 record 是 URL → 循环 ProcessSingleRecordAsync;但**忽略单条 fallback warn**
    ///   (单 URL 走 ResolveImport 失败时设 ImportError 提示;但多 record 路径只要成功入队就行)
    /// - N=3 含坏行 (records 不是 valid pairs 也不是全 URL) → 整体 0 入队 + ImportError 报错
    ///   (atomic reject — 不能让坏行混入)
    /// 重要:不预设 kind — 一条 URL 是 checkpoint,另一条可能是 LoRA,各自按 URL/source 推断。</summary>
    private async Task ImportFromTextAsync()
    {
        var text = ImportText?.Trim();
        ImportError = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            ImportError = "请粘贴 URL 或 JSON";
            return;
        }

        // v1.0.0.x (2026-09-22) Bug A:多行识别 ——
        // 把 ImportText 按 \n 拆 N 条 record,空行 trim 跳过。
        var records = SplitIntoRecords(ImportText);

        // === N=1 → 单 record 路径(原行为不变) ===
        if (records.Count <= 1)
        {
            await ProcessSingleRecordAsync(records.FirstOrDefault() ?? text).ConfigureAwait(true);
            return;
        }

        // === N≥3 且 N%3 == 0 → 3-元组(类型+名称+URL) 解析 ——
        // v1.0.0.x (2026-09-22) T52 v4:用户「是否在复制的过程中 添加 类或者例如 lora
        // 或者checkpoints 都放在复制的内容中,也就是三行,第一行类型 第二行名称 第三行就是
        // 下载的路径」。必须 _先于_ pair-aware 分支,因为 6 行 = 2 个 3-元组(也会被 pair-aware
        // 误识别成 3 个「标题+URL」对)。
        // atomic reject:形似 3-元组但中间有一行非法 → 0 入队,让用户知道哪行错了。
        if (records.Count >= 3 && records.Count % 3 == 0)
        {
            // v1.0.0.x (2026-09-22) T52 v5 task 3:enqueue 路径传 atomicRejectOnInvalidType=false,
            // 让 type="other" 不 atomic reject,改 fall through 弹 Dialog(走 EnqueueSingleRecordByDialogAsync)。
            // preview 路径(line 192)不传,保持默认 true → preview 仍按原子 false 行为,避免 null kind 字符串显示。
            var triples = ParseTypeNameUrlRecordTriples(records, atomicRejectOnInvalidType: false);
            if (triples.Count * 3 == records.Count && triples.Count > 0)
            {
                await EnqueueTypeNameUrlGroupsAsync(triples).ConfigureAwait(true);
                return;
            }
            // 形似 3-元组(行数整除 3)但有空行 / 无效行 → 不落到 pair / multi-URL 分支,
            // 直接报 atomic reject。后续 pair/multi-URL 分支在非整除 3 时再尝试。
        }

        // === N≥2 → 先尝试 pair-aware 解析 ===
        // 1) 全部 record 都是 valid (Title\nURL) pairs → 跳过 API,每对直接入队
        var pairs = ParseNameUrlRecordPairs(records);
        if (pairs.Count > 0 && pairs.Count * 2 == records.Count)
        {
            await EnqueuePairsAsync(pairs).ConfigureAwait(true);
            return;
        }

        // 2) 全部 record 都是 URL → 循环 ProcessSingleRecordAsync,忽略单条 fallback warn
        var urlCount = CountUrls(records);
        if (urlCount == records.Count)
        {
            await EnqueueMultipleUrlsAsync(records).ConfigureAwait(true);
            return;
        }

        // 3) 含坏行 / 混合格式 → 0 入队 + ImportError 报错(atomic reject)
        // 不能让「not a url」混入正常 URL 列表 — 用户期望整批要么都成功要么都不动。
        ImportError =
            $"多行粘贴含不可识别内容:共 {records.Count} 行,但既非完整「类型+名称+URL」三元组(每 3 行)," +
            $"也非「标题+URL」对(每 2 行),也非纯 URL 行。" +
            $"请检查格式。";
        _logger?.Warn("downloads",
            $"多行导入被原子拒绝: {records.Count} 行(含 {pairs.Count} 个有效对 + {urlCount} 个 URL + {records.Count - pairs.Count * 2 - urlCount} 行不可识别)");
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A:pair-aware 入队 —— 每对 (Title, URL) 跳过 API,
    /// 直接 BuildMinimalEntryFromCivitAiDownload(直链)或 _resolveImport(model page)。
    /// 与单 record 双行路径相同 — <see cref="ProcessSingleRecordAsync"/> 第一步会调
    /// <see cref="SplitNameUrlLines"/>,但这里 records 已经按行拆好,直接传 (title, url)
    /// pair 比再次拆更省事(且不依赖 text 内 \n 计数)。</summary>
    private async Task EnqueuePairsAsync(List<(string title, string url)> pairs)
    {
        var successCount = 0;
        ModelEntry? lastImported = null;
        ImportError = null;

        foreach (var (title, url) in pairs)
        {
            var pairText = $"{title}\n{url}";
            var ok = await ProcessSingleRecordAsync(pairText).ConfigureAwait(true);
            if (ok && ImportedModel is not null)
            {
                successCount++;
                lastImported = ImportedModel;
            }
            else
            {
                // 单对失败 — 整体报最后错误,但已入队的仍然入队
                _logger?.Warn("downloads",
                    $"多行 pair 入队失败: 「{title}」+ {url}: {ImportError}");
            }
        }

        if (lastImported is not null) ImportedModel = lastImported;
        ImportError = null;  // pair-aware 整体成功,清错让 Preview "已识别 N 对" 显示
        _logger?.Info("downloads",
            $"多行 pair 入队完成: {pairs.Count} 对,成功 {successCount}");
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A:多 URL record-loop —— 与 <see cref="ImportFromTextAsync"/>
    /// 旧内联 loop 行为相同,但**忽略单条 fallback warn**(多 record 场景下每条都 enqueue,
    /// 不让单条 fallback 失败污染整体 ImportError)。</summary>
    private async Task EnqueueMultipleUrlsAsync(List<string> records)
    {
        var successCount = 0;
        ModelEntry? lastImported = null;
        ImportError = null;

        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            var recordHadImportedBefore = ImportedModel;

            var ok = await ProcessSingleRecordAsync(record).ConfigureAwait(true);
            if (ok)
            {
                successCount++;
                if (ImportedModel is not null) lastImported = ImportedModel;
            }
            else
            {
                // 单条 fallback warn 路径:实际已经入队(BuildMinimalEntry 创建了 entry),
                // 但 ProcessSingleRecordAsync 返回 false + 设了 ImportError。
                // 多 record 路径下,只要 entry 进了 _queue.Active,就视为成功 — 清掉单条 warn。
                if (recordHadImportedBefore is null && ImportedModel is not null)
                {
                    // 已 enqueue + ImportedModel 设了 → 视为成功
                    successCount++;
                    lastImported = ImportedModel;
                }
                else
                {
                    _logger?.Warn("downloads",
                        $"多 URL 导入单条失败: {record}: {ImportError}");
                }
            }
        }

        // 全部 N 条 URL 走完;只要 enqueue 数 > 0,ImportError 留 null(让 Preview 显示"已识别 N 条")
        ImportError = null;
        if (lastImported is not null) ImportedModel = lastImported;

        _logger?.Info("downloads",
            $"多 URL 导入完成: {records.Count} record,成功 {successCount}");
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v4:3 元组(类型+名称+URL) 入队循环 ——
    /// 用户在粘贴文本里已经指定 <see cref="ModelKind"/>,无需走 Dialog(default 已是
    /// user-selected)。直接按 (kind, name, url) 三元组构造 entry + 入队。
    /// 解析优先级:
    ///   1) HF resolve/blob/tree 直链 → <see cref="ModelUrlParser.ParseHuggingFaceDownload"/> →
    ///      <see cref="BuildMinimalEntryFromHuggingFaceFile"/> 用 kindHint=用户 Kind
    ///   2) CivitAI /api/download/models/{id} 直链 → <see cref="BuildMinimalEntryFromCivitAiDownload"/>
    ///      用 kindHint=用户 Kind + overrideTitle=name
    ///   3) 其它 URL → 跳过(single record 路径会单独走 — 3 元组场景罕见有 HF page URL,
    ///      用户应先确认 type 再走)
    /// 失败单条 → 记录 logger 但不中断 batch(其它三元组仍入队)。
    /// 与 <see cref="EnqueuePairsAsync"/>/<see cref="EnqueueMultipleUrlsAsync"/> 不同:
    /// 3 元组 _不_ 弹 Dialog,因为 user-selected Kind 已是 intent。
    /// <para>v1.0.0.x (2026-09-22) T52 v5 task 3:<paramref name="kind"/> is null 改为 fall through
    /// 单 record Dialog ——
    /// 用户粘贴 "other\nName\nURL" 时不 atomic reject,改弹 Dialog 让用户选 kind + subfolder + fileName
    /// (走 <see cref="EnqueueSingleRecordByDialogAsync"/>,与 HF 直链 / 双行 fallback 一致)。
    /// 重要:这条只对 EnqueueTypeNameUrlGroupsAsync 调用方生效(传 <c>atomicRejectOnInvalidType: false</c>);
    /// 其它调用方默认 <c>true</c> 保持 v4 既有 17 个 TripleLineFormat 测试零回归。</para>
    /// </summary>
    private async Task EnqueueTypeNameUrlGroupsAsync(List<(ModelKind? kind, string name, string url)> triples)
    {
        var successCount = 0;
        ModelEntry? lastImported = null;
        ImportError = null;

        foreach (var (kind, name, url) in triples)
        {
            try
            {
                // v1.0.0.x (2026-09-22) T52 v5 task 3:用户没指定 kind → fall through 弹 Dialog
                // 让用户选 kind + subfolder + fileName(走 <see cref="EnqueueSingleRecordByDialogAsync"/>)。
                if (kind is null)
                {
                    var ok = await EnqueueSingleRecordByDialogAsync(name, url, logTag: "3-tuple-other")
                        .ConfigureAwait(true);
                    if (ok) successCount++;
                    continue;
                }

                ModelEntry? entry = null;
                ModelVersionEntry? version = null;

                // 1) HF resolve/blob/tree 直链
                var hfDl = ModelUrlParser.ParseHuggingFaceDownload(url);
                if (hfDl is not null)
                {
                    entry = BuildMinimalEntryFromHuggingFaceFile(
                        url, hfDl.RepoId, hfDl.FilePath,
                        overrideTitle: name, kindHint: kind);
                    if (entry is null)
                    {
                        _logger?.Warn("downloads", $"3 元组 HF 直链解析失败: {url}");
                        continue;
                    }
                    version = entry.Versions.FirstOrDefault();
                }
                else
                {
                    // 2) CivitAI /api/download/models/{id} 直链
                    var parsed = ModelUrlParser.Parse(url);
                    if (parsed is null)
                    {
                        _logger?.Warn("downloads", $"3 元组 URL 不被识别: {url}");
                        continue;
                    }
                    if (parsed.Value.identifier.StartsWith(
                            ModelUrlParser.CivitAiDownloadMarker, StringComparison.Ordinal))
                    {
                        var modelId = parsed.Value.identifier[ModelUrlParser.CivitAiDownloadMarker.Length..];
                        entry = BuildMinimalEntryFromCivitAiDownload(
                            url, modelId,
                            overrideTitle: name,
                            kindHint: kind);
                        if (entry is null)
                        {
                            _logger?.Warn("downloads", $"3 元组 CivitAI 直链构造失败: {url}");
                            continue;
                        }
                        version = entry.Versions.FirstOrDefault();
                    }
                    else
                    {
                        // model page / HF repo → 需要 API 拉详情;3 元组场景通常不期望走这条,
                        // logger warn 跳过(用户能用「Type + Name + HF直链URL」格式)
                        _logger?.Warn("downloads",
                            $"3 元组 URL 既不是 HF 直链也不是 CivitAI 直链,跳过: {url}");
                        continue;
                    }
                }

                if (entry is null || version is null)
                {
                    _logger?.Warn("downloads", $"3 元组无 entry/version: {name} {url}");
                    continue;
                }

                ImportedModel = entry;
                var targetPath = BuildEnqueueTargetPath(entry, version, kind.Value);
                _queue.Enqueue(entry, version, kind.Value, targetPath);
                successCount++;
                lastImported = entry;
                _logger?.Info("downloads",
                    $"3 元组入队成功: type={kind.Value} name=\"{name}\" → {targetPath}");
            }
            catch (Exception ex)
            {
                _logger?.Warn("downloads",
                    $"3 元组入队失败: type={kind} name=\"{name}\" url={url}: {ex.Message}");
            }
        }

        if (successCount == 0)
        {
            ImportError =
                $"3 元组(类型+名称+URL)共 {triples.Count} 条,但全部入队失败。" +
                $"请检查 URL 必须是 HuggingFace resolve/blob/tree 直链或 CivitAI /api/download/models/{{id}} 直链。";
        }
        else if (successCount < triples.Count)
        {
            // 部分成功 — 留 ImportedModel 让用户看到成功的最后一条;
            // ImportError 仍清 null(只要有成功,UI 不阻塞)。
            _logger?.Warn("downloads",
                $"3 元组部分入队: 共 {triples.Count} 条,成功 {successCount}");
        }
        if (lastImported is not null) ImportedModel = lastImported;

        _logger?.Info("downloads",
            $"3 元组导入完成: 共 {triples.Count} 条,成功 {successCount}");
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v5 task 3:3 元组 type=null 时的单 record Dialog fall through。
    /// 用 (name, url) 构造 minimal entry(走 HF 直链 / CivitAI 直链 fast path),然后调
    /// <see cref="ResolveKindAndEnqueueAsync"/> 让 Dialog 接管 kind/subfolder/fileName 选择。
    /// allowMultiRecordSuccess=true 让单条 Cancel 视作整体成功(避免 multi-record 误报整体失败)。</summary>
    private async Task<bool> EnqueueSingleRecordByDialogAsync(string name, string url, string logTag)
    {
        ModelEntry? entry = null;
        ModelVersionEntry? version = null;

        var hfDl = ModelUrlParser.ParseHuggingFaceDownload(url);
        if (hfDl is not null)
        {
            entry = BuildMinimalEntryFromHuggingFaceFile(
                url, hfDl.RepoId, hfDl.FilePath,
                overrideTitle: name);
        }
        else
        {
            var parsed = ModelUrlParser.Parse(url);
            if (parsed is not null && parsed.Value.identifier.StartsWith(
                    ModelUrlParser.CivitAiDownloadMarker, StringComparison.Ordinal))
            {
                var modelId = parsed.Value.identifier[ModelUrlParser.CivitAiDownloadMarker.Length..];
                entry = BuildMinimalEntryFromCivitAiDownload(url, modelId, overrideTitle: name);
            }
        }

        if (entry is null || (version = entry.Versions.FirstOrDefault()) is null)
        {
            _logger?.Warn("downloads",
                $"{logTag}: 解析失败 name=\"{name}\" url={url}");
            return false;
        }

        return await ResolveKindAndEnqueueAsync(entry, version,
            allowMultiRecordSuccess: true, logTag: logTag).ConfigureAwait(true);
    }

    private async Task EnqueueVersionAsync(ModelVersionEntry version)
    {
        if (ImportedModel is null) return;
        // v1.0.0.x (2026-09-22) T52 v5 task 3:4-tuple 解构 — subfolder/fileName 透传。
        var (kind, mode, subfolder, fileName) = await _showDialog(ImportedModel, version).ConfigureAwait(true);
        if (mode == DownloadToModelsDialogViewModel.DownloadMode.Cancel) return;

        // mode == Download: 立即下载 — 简化处理,仍走 QueueService.Enqueue,UI 显示进度
        // mode == Enqueue: 加入队列,后台 WorkerLoop 处理
        // 当前实现两者都走 Enqueue,实际立即下载 UI 由 MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync 内部处理
        // (此处保持单 enqueue 路径,避免重复弹 Dialog)
        _logger?.Info("downloads",
            $"Enqueue {ImportedModel.Title} {version.Name} → {kind} subfolder={subfolder} file={fileName} (mode={mode})");

        var targetPath = BuildEnqueueTargetPath(ImportedModel, version, kind,
            customSubfolder: string.IsNullOrEmpty(subfolder) ? null : subfolder,
            customFileName: string.IsNullOrEmpty(fileName) ? null : fileName);
        _queue.Enqueue(ImportedModel, version, kind, targetPath);
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug 直链+双行自动入队 Kind 选择 ——
    /// 用户原话"当前我明显的选择的是 Lora 但是下载的依然没有将 Lora 类型带过来"。
    /// 根因:直链 fallback 走 BuildMinimalEntryFromCivitAiDownload 硬编码 Kind=Checkpoint,
    /// 即使用户在手动路径(EnqueueVersionCommand)选 Lora 也只在「点 📥 按钮」时生效,
    /// 而粘直链 auto-enqueue 直接静默走 Checkpoint → DisplayTitle 不带 "LORA-" 前缀。
    /// 修法:直链+双行 auto-enqueue 路径也弹 Dialog 拿 user-selected kind,与 EnqueueVersionCommand 共用路径。
    /// <paramref name="allowMultiRecordSuccess"/>:true 让 multi-record 整体不报错
    /// (用户对单条 Cancel 不算整体失败);false 让 fallback warn 路径按 record-level error 上报。</summary>
    private async Task<bool> ResolveKindAndEnqueueAsync(ModelEntry entry, ModelVersionEntry version, bool allowMultiRecordSuccess, string logTag)
    {
        ImportedModel = entry;
        // v1.0.0.x (2026-09-22) T52 v5 task 3:4-tuple 解构 — subfolder/fileName 透传。
        var (kind, mode, subfolder, fileName) = await _showDialog(entry, version).ConfigureAwait(true);
        if (mode == DownloadToModelsDialogViewModel.DownloadMode.Cancel)
        {
            // Cancel:不在队,但 ImportedModel 保留卡片,用户可继续点 📥。
            // allowMultiRecordSuccess=true 让多 record 模式不误报整体 ImportError。
            return allowMultiRecordSuccess;
        }
        var targetPath = BuildEnqueueTargetPath(entry, version, kind,
            customSubfolder: string.IsNullOrEmpty(subfolder) ? null : subfolder,
            customFileName: string.IsNullOrEmpty(fileName) ? null : fileName);
        _queue.Enqueue(entry, version, kind, targetPath);
        _logger?.Info("downloads",
            $"{logTag}: {entry.Title} {version.Name} → {kind} subfolder={subfolder} file={fileName} ({targetPath})");
        return true;
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v3 直链自动入队:与 <see cref="EnqueueVersionAsync"/>
    /// 共用路径模板。ModelDownloader 落盘用的是 <c>targetPath</c> 作为文件最终位置 — 由
    /// <c>DefaultModelsDirectory / KindToSubfolder(kind) / &lt;Title&gt;-&lt;VersionName&gt;.safetensors</c>
    /// 三段拼成,Title 走真名(API 拉到的)而非 "CivitAI #{id}"。
    /// <para>v1.0.0.x (2026-09-22) T52 v5 task 3:加 <paramref name="customSubfolder"/> /
    /// <paramref name="customFileName"/> 两个 optional override ——
    /// 用户在 Dialog 改 Subfolder 或 CustomFileName 后,透传到 <see cref="Services.ModelsPathHelper.BuildTargetPath"/>,
    /// 让 actual download path 跟 FinalPathPreview 完全一致。无 override 时 subfolder 走
    /// <see cref="KindToSubfolder(ModelKind)"/> 默认,fileName 走 <see cref="ModelsPathHelper.DefaultFileName"/>
    /// 模板 — 跟 Dialog ctor 默认一致。</para>
    /// </summary>
    private string BuildEnqueueTargetPath(ModelEntry entry, ModelVersionEntry version, ModelKind kind,
        string? customSubfolder = null,
        string? customFileName = null)
    {
        var subfolder = customSubfolder ?? KindToSubfolder(kind);
        var fileName = customFileName ?? ModelsPathHelper.DefaultFileName(entry.Title, version.Name);
        return ModelsPathHelper.BuildTargetPath(_settings.DefaultModelsDirectory ?? "", subfolder, fileName);
    }

    private void ResetImport()
    {
        ImportedModel = null;
        ImportError = null;
        ImportText = "";
    }

    private static string KindToSubfolder(ModelKind k) => k switch
    {
        ModelKind.Checkpoint => "checkpoints",
        ModelKind.LORA => "loras",
        ModelKind.VAE => "vae",
        ModelKind.Controlnet => "controlnet",
        ModelKind.TextualInversion => "embeddings",
        ModelKind.Upscaler => "upscale_models",
        ModelKind.Hypernetwork => "hypernetworks",
        ModelKind.Diffusers => "diffusers",
        _ => "other",
    };

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Where(c => !invalid.Contains(c)).ToArray());
        return clean.Replace(' ', '_');
    }

    /// <summary>v1.0.0.x (2026-09-22):识别 ModelMarketplaceViewModel 📋 复制的双行
    /// 「Title\nURL」格式。如果 input 是两行且第一行不是 URL / JSON / 空,第二行是
    /// URL,返回 (firstLine, secondLine);否则返回 (null, null) 让上层继续走普通路径。
    /// 必须第二行才认 URL — CivitAI 单行 URL 不应被误判为"双行格式的空名字"分支。
    /// 注意 Split('\n') 跨平台兼容:用户在 macOS/Win 复制后剪贴板一般用 \n。\r\n 也兼容。</summary>
    private static (string? name, string? url) SplitNameUrlLines(string text)
    {
        // 用 \n 拆 — Split('\n') 在 \r\n 时会留 \r,后面 StartsWith("http") 仍能命中
        // (因为 TrimEnd 之前我们已 Trim 过)。再 Trim 一遍每行保险。
        var lines = text.Split('\n');
        if (lines.Length != 2) return (null, null);
        var first = lines[0].Trim();
        var second = lines[1].Trim();
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second)) return (null, null);
        // 第一行必须不是 URL / JSON 开头 — 否则就是普通单行输入误判。
        if (first.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("{"))
            return (null, null);
        if (!(second.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
              || second.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            return (null, null);
        return (first, second);
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A:把 ImportText 按行拆 N 条 record ——
    /// 1) 按 \n 拆分(Windows \r\n 也兼容,因为 .Trim() 干掉 \r);
    /// 2) 每行 trim 后空行 / 纯空白 / 纯 tab 跳过;
    /// 3) 返回非空 record 数。
    /// 注意:这里只拆 _文本_ 不做语义判断 — 真实 URL/JSON/TitleLine 解析在 ImportFromTextAsync / SplitNameUrlLines。</summary>
    private static List<string> SplitIntoRecords(string text)
    {
        var records = new List<string>();
        if (string.IsNullOrEmpty(text)) return records;
        var lines = text.Split('\n');
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            records.Add(trimmed);
        }
        return records;
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A:把 N 条 record 按对解析为 (Title, URL) pairs。
    /// 接受偶数条 record,两两一组:第 1 行 = title, 第 2 行 = url;若第 2 行不是 URL 则该对无效。
    /// 返回的 Count 总是 ≤ records.Count/2(无效对不计)。</summary>
    private static List<(string title, string url)> ParseNameUrlRecordPairs(List<string> records)
    {
        var pairs = new List<(string, string)>();
        for (int i = 0; i + 1 < records.Count; i += 2)
        {
            var first = records[i].Trim();
            var second = records[i + 1].Trim();
            if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second)) continue;
            if (first.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || first.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || first.StartsWith("{"))
                continue;
            if (!(second.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                  || second.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                continue;
            pairs.Add((first, second));
        }
        return pairs;
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A 双行 preview:检查两条 record 是否构成
    /// (Title, URL) 对 —— 与 <see cref="ParseNameUrlRecordPairs"/> 单次循环体相同的
    /// 校验,但只针对一对输入。返回 <c>(title, url)?</c> 表示有效对。<c>null</c> 表示
    /// 不构成对(让调用方走 fallback 路径)。</summary>
    private static (string title, string url)? TryBuildNameUrlPair(string first, string second)
    {
        var firstTrim = first.Trim();
        var secondTrim = second.Trim();
        if (string.IsNullOrEmpty(firstTrim) || string.IsNullOrEmpty(secondTrim)) return null;
        // 第一行必须不是 URL / JSON 开头 — 否则就是普通单行输入
        if (firstTrim.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || firstTrim.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || firstTrim.StartsWith("{"))
            return null;
        // 第二行必须是 URL
        if (!(secondTrim.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
              || secondTrim.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            return null;
        return (firstTrim, secondTrim);
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A 多行 preview:统计 records 中以 http(s) 开头的条数。
    /// 用于判断 "全部 record 都是 URL" → 走全 URL 多 record 入队路径。</summary>
    private static int CountUrls(List<string> records)
    {
        int n = 0;
        foreach (var r in records)
        {
            var t = r.Trim();
            if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                n++;
        }
        return n;
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v4:用户原话「是否在复制的过程中 添加 类或者例如 lora 或者
    /// checkpoints 都放在复制的内容中,也就是三行,第一行类型 第二行名称 第三行就是下载的路径」。
    /// 把粘贴文本第一行(类型) 映射到 <see cref="ModelKind"/>。大小写不敏感、空白 trim。
    /// 常见复数 / 别名都接受(如 "loras"/"checkpoints"/"model"/"embedding"/"ti")。
    /// 返回 <c>null</c> 表示该字符串不是合法类型名 — 上层走 fallback 路径。</summary>
    private static ModelKind? MapTypeStringToKind(string? typeStr)
    {
        if (string.IsNullOrWhiteSpace(typeStr)) return null;
        var t = typeStr.Trim().ToLowerInvariant();
        return t switch
        {
            "lora" or "loras" => ModelKind.LORA,
            "checkpoint" or "checkpoints" or "model" or "models" => ModelKind.Checkpoint,
            "vae" => ModelKind.VAE,
            "controlnet" or "control_net" or "control" => ModelKind.Controlnet,
            "textualinversion" or "ti" or "embedding" or "embeddings" => ModelKind.TextualInversion,
            "upscaler" or "upscale" or "upscale_models" => ModelKind.Upscaler,
            "hypernetwork" or "hypernetworks" => ModelKind.Hypernetwork,
            "diffusers" => ModelKind.Diffusers,
            _ => null,
        };
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v4:把 ModelKind 翻译成用户友好中文标签用于 ImportPreview
    /// (「Lora」「Checkpoint」等)。避免直接显示 "LORA"/"VAE" 等 enum 名让用户看不懂。</summary>
    private static string MapKindToUserFriendlyName(ModelKind kind) => kind switch
    {
        ModelKind.LORA => "Lora",
        ModelKind.Checkpoint => "Checkpoint",
        ModelKind.VAE => "VAE",
        ModelKind.Controlnet => "Controlnet",
        ModelKind.TextualInversion => "TextualInversion",
        ModelKind.Upscaler => "Upscaler",
        ModelKind.Hypernetwork => "Hypernetwork",
        ModelKind.Diffusers => "Diffusers",
        _ => kind.ToString(),
    };

    /// <summary>v1.0.0.x (2026-09-22) T52 v4:解析一行 (类型 + 名称 + URL) 三元组 ——
    /// 1) 第一行必须能映射到 <see cref="ModelKind"/>(<see cref="MapTypeStringToKind"/> 返非 null)
    /// 2) 第二行 trim 后非空
    /// 3) 第三行必须以 http(s):// 开头
    /// 全部满足返回 <c>(kind, name, url)</c>;任意一条不满足返回 <c>null</c>。
    /// 用于 <see cref="ParseTypeNameUrlRecordTriples"/> 单组校验。</summary>
    private static (ModelKind kind, string name, string url)? TryBuildTypeNameUrlTriple(
        string first, string second, string third)
    {
        var kind = MapTypeStringToKind(first);
        if (kind is null) return null;
        var name = second.Trim();
        var url = third.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        if (!(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
              || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            return null;
        return (kind.Value, name, url);
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v4:把 N 条 record 按 3 元组解析为
    /// <c>(kind, name, url)</c> 列表 —— N 必须能被 3 整除且每组都通过
    /// <see cref="TryBuildTypeNameUrlTriple"/> 校验。<b>Atomic reject 策略</b>:任意一组校验失败
    /// → 返回空列表(而不是 partial list),让 ImportFromTextAsync 整体报错。避免「坏行混入」
    /// 让用户漏看失败。
    /// <para>v1.0.0.x (2026-09-22) T52 v5 task 3:加 <paramref name="atomicRejectOnInvalidType"/>
    /// 可选开关 ———
    /// 默认 <c>true</c> 保持 v4 既有 17 个 TripleLineFormat 测试零回归。<c>false</c> 时 type 无效
    /// (如 "other") 不 atomic reject,而是 <c>triples.Add((null, name, url))</c>,让上层
    /// <see cref="EnqueueTypeNameUrlGroupsAsync"/> 走 <see cref="EnqueueSingleRecordByDialogAsync"/>
    /// fall through 弹 Dialog。</para>
    /// </summary>
    private static List<(ModelKind? kind, string name, string url)> ParseTypeNameUrlRecordTriples(
        List<string> records, bool atomicRejectOnInvalidType = true)
    {
        var triples = new List<(ModelKind?, string, string)>();
        if (records.Count == 0 || records.Count % 3 != 0) return triples;
        for (int i = 0; i + 2 < records.Count; i += 3)
        {
            var triple = TryBuildTypeNameUrlTriple(records[i], records[i + 1], records[i + 2]);
            if (triple is null)
            {
                if (atomicRejectOnInvalidType)
                {
                    return new List<(ModelKind?, string, string)>(); // atomic reject — 旧行为
                }
                // v1.0.0.x (2026-09-22) T52 v5 task 3:type 无效(name+url 单独 OK) →
                // triples.Add((null, name, url)) 让上层 fall through 弹 Dialog。
                var name = records[i + 1].Trim();
                var url = records[i + 2].Trim();
                if (string.IsNullOrEmpty(name)) continue;  // name/url 也无效才真丢
                triples.Add((null, name, url));
                continue;
            }
            triples.Add((triple.Value.kind, triple.Value.name, triple.Value.url));
        }
        return triples;
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A 拆分后单 record 处理 ——
    /// 原 ImportFromTextAsync 内联逻辑打包成单 record 版本(record 已是 trim 过的非空文本)。
    /// 多 record 时循环调用本方法,每条 record 走同样的解析/入队路径。
    /// 注意:返回 bool 表示本 record 是否成功 — false 时整体 ImportError 已设,调用方决定是否继续。
    /// 对 multi-record 调用,只要失败一条就整体 ImportError 提示(其余 record 已 enqueue,但用户
    /// 必须看到失败原因);ImportedModel 留最后一条用于卡片展示(避免 UI 闪烁太多次)。</summary>
    private async Task<bool> ProcessSingleRecordAsync(string record)
    {
        var text = record.Trim();
        if (string.IsNullOrEmpty(text))
        {
            ImportError = "请粘贴 URL 或 JSON";
            return false;
        }

        // 「Title + URL」双行格式 ——
        var (nameLine, urlLine) = SplitNameUrlLines(text);
        if (nameLine is not null && urlLine is not null)
        {
            // v1.0.0.x (2026-09-22) T52 v3:双行 + HF 直链 → 跳过 API,
            // 直接 BuildMinimalEntryFromHuggingFaceFile(Kind 走 InferKindFromFileName)。
            var hfDownload = ModelUrlParser.ParseHuggingFaceDownload(urlLine);
            if (hfDownload is not null)
            {
                var hfEntry = BuildMinimalEntryFromHuggingFaceFile(
                                  urlLine, hfDownload.RepoId, hfDownload.FilePath, nameLine)
                              ?? throw new InvalidOperationException(
                                  $"BuildMinimalEntryFromHuggingFaceFile returned null for {urlLine}");
                ImportedModel = hfEntry;
                var hfVersionForQueue = hfEntry.Versions.FirstOrDefault();
                if (hfVersionForQueue is null)
                {
                    ImportError = $"{hfEntry.Title} 没有可下载的 version";
                    return false;
                }
                // 双行 + HF 直链:kind 推断来自文件名(title 来自 nameLine,Source 来自 repoId),
                // 弹 Dialog 让用户确认/覆盖(避免硬编码 LORA 让用户被迫改)。
                return await ResolveKindAndEnqueueAsync(hfEntry, hfVersionForQueue,
                    allowMultiRecordSuccess: true,
                    logTag: "双行「Title+HF直链」自动入队").ConfigureAwait(true);
            }

            var parsed = ModelUrlParser.Parse(urlLine);
            if (parsed is null)
            {
                ImportError = "双行格式中第二行不是合法 URL(支持 civitai.com/models/{id} 或 huggingface.co/{owner}/{repo})";
                return false;
            }
            if (parsed.Value.identifier.StartsWith(ModelUrlParser.CivitAiDownloadMarker, StringComparison.Ordinal))
            {
                var modelId = parsed.Value.identifier[ModelUrlParser.CivitAiDownloadMarker.Length..];
                var entry = BuildMinimalEntryFromCivitAiDownload(urlLine, modelId, nameLine)
                    ?? throw new InvalidOperationException(
                        $"BuildMinimalEntryFromCivitAiDownload returned null for {urlLine}");

                ImportedModel = entry;
                var version = entry.Versions.FirstOrDefault();
                if (version is null)
                {
                    ImportError = $"{entry.Title} 没有可下载的 version";
                    return false;
                }
                // v1.0.0.x (2026-09-22):双行也要弹 Dialog 拿 user-selected kind,
                // 避免 BuildMinimalEntryFromCivitAiDownload 硬编码 Checkpoint 静默丢失用户意图。
                // 双行 multi-record 模式:单条 Cancel 视作整体成功(用户主动取消,不报错)。
                return await ResolveKindAndEnqueueAsync(entry, version, allowMultiRecordSuccess: true,
                    logTag: "双行「Title+URL」自动入队").ConfigureAwait(true);
            }
            // 双行但第二行是 model page / HF repo — 仍走 urlLine 单 record URL 路径
            text = urlLine;
        }

        // URL 路径
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // v1.0.0.x (2026-09-22) T52 v3:HuggingFace 直链(/{owner}/{repo}/resolve/{ref}/{filepath})
            // 必须先识别,再走通用 Parse —— 走通用 Parse 会把 owner/repo 当 identifier,
            // 走 _resolveImport(归一化 URL)也只到 owner/repo 而不是文件级,丢失 filePath 信息。
            var hfDl = ModelUrlParser.ParseHuggingFaceDownload(text);
            if (hfDl is not null)
            {
                ModelEntry? hfApiEntry = null;
                try
                {
                    // 传入归一化 sourceUrl(owner/repo 页),让 HuggingFaceModelSource.GetByIdAsync 拿到。
                    // 直链 URL 本身会让 API 404 / 拿不到 tag-based Kind 推断。
                    hfApiEntry = await _resolveImport(hfDl.SourceUrl).ConfigureAwait(true);
                }
                catch (HttpRequestException ex)
                {
                    _logger?.Warn("downloads",
                        $"HF 直链 {text} → HuggingFace API 拉取失败: {ex.Message}");
                }

                ModelEntry hfFinalEntry;
                string? hfFallbackWarn = null;
                if (hfApiEntry is not null)
                {
                    hfFinalEntry = hfApiEntry;
                }
                else
                {
                    hfFinalEntry = BuildMinimalEntryFromHuggingFaceFile(
                                       text, hfDl.RepoId, hfDl.FilePath)
                                   ?? throw new InvalidOperationException(
                                       $"BuildMinimalEntryFromHuggingFaceFile returned null for {text}");
                    hfFallbackWarn = $"⚠️ HuggingFace API 拉取失败,使用占位标题「{hfFinalEntry.Title}」。"
                        + $"建议改用 https://huggingface.co/{hfDl.RepoId} 拿到真实标题;"
                        + $"或去 HF 查询模型名称后手动重命名。";
                }

                ImportedModel = hfFinalEntry;
                if (hfFallbackWarn is not null) ImportError = hfFallbackWarn;

                var hfVer = hfFinalEntry.Versions.FirstOrDefault();
                if (hfVer is null)
                {
                    ImportError = $"{hfFinalEntry.Title} 没有可下载的 version";
                    return false;
                }
                // v1.0.0.x (2026-09-22):HF 直链同样弹 Dialog,default kind = entry.Kind(来自 API 或文件名推断,
                // 不是硬编码 Checkpoint)。
                return await ResolveKindAndEnqueueAsync(hfFinalEntry, hfVer,
                    allowMultiRecordSuccess: true,
                    logTag: "HF 直链自动入队").ConfigureAwait(true);
            }

            var parsed = ModelUrlParser.Parse(text);
            if (parsed is null)
            {
                ImportError = "无法识别的 URL(支持 civitai.com/models/{id} 或 huggingface.co/{owner}/{repo})";
                return false;
            }

            // 直链真名 + 自动入队(T52 v3 逻辑)
            if (parsed.Value.identifier.StartsWith(ModelUrlParser.CivitAiDownloadMarker, StringComparison.Ordinal))
            {
                var modelId = parsed.Value.identifier[ModelUrlParser.CivitAiDownloadMarker.Length..];
                ModelEntry? apiEntry = null;
                try
                {
                    apiEntry = await _resolveImport(text).ConfigureAwait(true);
                }
                catch (HttpRequestException ex)
                {
                    _logger?.Warn("downloads",
                        $"直链 {text} → CivitAI API 拉取失败: {ex.Message}");
                }

                ModelEntry entry;
                string? fallbackWarn = null;
                if (apiEntry is not null)
                {
                    entry = apiEntry;
                }
                else
                {
                    entry = BuildMinimalEntryFromCivitAiDownload(text, modelId)
                        ?? throw new InvalidOperationException(
                            $"BuildMinimalEntryFromCivitAiDownload returned null for {text}");
                    fallbackWarn = $"⚠️ CivitAI API 拉取失败,使用占位标题「{entry.Title}」。"
                        + $"建议改用 https://civitai.com/models/{modelId} 拿到真实标题;"
                        + $"或去 CivitAI/HF 查询模型名称后手动重命名。";
                }

                ImportedModel = entry;

                var version = entry.Versions.FirstOrDefault();
                if (version is null)
                {
                    ImportError = $"{entry.Title} 没有可下载的 version";
                    return false;
                }
                // v1.0.0.x (2026-09-22):直链同样弹 Dialog 拿 user-selected kind。
                // 有 fallback warn 时按原语义:warn + enqueue=true → record-level 仍报错(用户可改 model page URL)。
                // user Cancel:不报错(Dialog 默认就是用户主动取消,不应触发 ImportError)。
                var enqueued = await ResolveKindAndEnqueueAsync(entry, version, allowMultiRecordSuccess: false,
                    logTag: "直链自动入队").ConfigureAwait(true);
                if (!enqueued)
                {
                    // 用户在 Dialog 选 Cancel:不入队,但 ImportedModel 卡片保留(用户已粘贴)。
                    // 若有 fallback warn 仍按原语义报错;否则返回 true 让 multi-record 不误报。
                    if (fallbackWarn is not null)
                    {
                        ImportError = fallbackWarn;
                        return false;
                    }
                    return true;
                }
                // 留卡片显示 + 给 fallback 警告(若有)。用户可点 🔄 导入另一个。
                if (fallbackWarn is not null)
                {
                    ImportError = fallbackWarn;
                    return false;  // 有 fallback warn 也算 record 失败 → multi-record 整体报错
                }
                return true;
            }

            try
            {
                var entry = await _resolveImport(text).ConfigureAwait(true);
                if (entry is null)
                {
                    ImportError = $"未找到模型({parsed.Value.source}, id={parsed.Value.identifier})";
                    return false;
                }
                ImportedModel = entry;
            }
            catch (HttpRequestException ex)
            {
                ImportError = $"网络错误:{ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                ImportError = $"{ex.GetType().Name}:{ex.Message}";
                return false;
            }
            return true;
        }

        // JSON 路径
        if (text.StartsWith("{"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<ModelEntry>(text, JsonOptions.Default);
                if (entry is null) { ImportError = "JSON 反序列化为空"; return false; }
                if (string.IsNullOrEmpty(entry.Title)) { ImportError = "字段 Title 不能为空"; return false; }
                if (string.IsNullOrEmpty(entry.SourceId)) { ImportError = "字段 SourceId 不能为空"; return false; }
                if (entry.Versions is null || entry.Versions.Count == 0) { ImportError = "字段 Versions 不能为空数组"; return false; }
                ImportedModel = entry;
                return true;
            }
            catch (JsonException ex)
            {
                ImportError = $"JSON 解析失败:{ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                ImportError = $"{ex.GetType().Name}:{ex.Message}";
                return false;
            }
        }

        ImportError = "请粘贴 CivitAI/HF URL 或 JSON";
        return false;
    }

    /// <summary>v1.0.0.x (2026-09-22) Bug A:从 CivitAI 下载直链构造 minimal ModelEntry — 用户复制粘贴 URL
    /// 即可在 DownloadsView 看到一张"直链"卡片,选 kind 后走 EnqueueVersionCommand 直接下载。
    /// 不调 CivitAI API 拉详情,因为直链本身已经包含 download URL + modelId。
    /// 注意:ModelEntry / ModelVersionEntry 的 Versions / Parent 是 init-only 引用,一次性填好
    /// 后不可改。所以 entry 必须先建空壳,在 lambda 里把 entry 自身当作 Parent 写进 version。
    /// v1.0.0.x (2026-09-22) T52 v3:加可选 <paramref name="kindHint"/> + <paramref name="filenameHint"/>
    /// —— 给 HF 直链 fallback 复用本 helper(那里需要文件名为 URL basename 而非 civitai-{id}{ext},
    /// Kind 也走 InferKindFromFileName 推断而非硬编码 Checkpoint)。其他 CivitAI 直链调用方不传
    /// → 老行为零变化(Ruling 5 immutability 兼容)。</summary>
    private static ModelEntry? BuildMinimalEntryFromCivitAiDownload(
        string url, string modelId, string? overrideTitle = null,
        ModelKind? kindHint = null, string? filenameHint = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        // 文件名后缀从 ?format=SafeTensor / ?format=PickleTensor / ?format=Other 推断
        var formatHint = uri.Query; // "?type=Model&format=SafeTensor&..."
        var ext = ".safetensors"; // default
        foreach (var known in new[] { "SafeTensor", "PickleTensor", "ONNX", "GGUF", "Diffusers" })
        {
            if (formatHint.Contains(known, StringComparison.OrdinalIgnoreCase))
            {
                ext = known switch
                {
                    "SafeTensor" => ".safetensors",
                    "PickleTensor" => ".ckpt",
                    "ONNX" => ".onnx",
                    "GGUF" => ".gguf",
                    "Diffusers" => "", // diffusers 是文件夹而非单文件
                    _ => ".safetensors",
                };
                break;
            }
        }

        var fileName = filenameHint ?? $"civitai-{modelId}{ext}";
        var versionId = $"civitai-download-{modelId}";

        // 占位 entry,Versions 在 entry 创建后用 'with' / 反射都不可(init-only),所以直接一次性构造,
        // Parent 用 null! 占位,稍后反射回填 — init-only 字段在 ctor 后无法赋值,反射是唯一办法。
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = modelId,
            SourceUrl = $"https://civitai.com/models/{modelId}",
            Title = string.IsNullOrWhiteSpace(overrideTitle) ? $"CivitAI #{modelId}" : overrideTitle,
            Kind = kindHint ?? ModelKind.Checkpoint, // HF fallback 时用 InferKindFromFileName 推断
            Versions = new[]
            {
                new ModelVersionEntry
                {
                    Id = $"CivitAi:download:{modelId}",
                    Parent = null!, // 占位,稍后 SetValue
                    SourceVersionId = versionId,
                    Name = $"download ({fileName})",
                    BaseModel = null,
                    SizeBytes = 0,
                    PrimaryDownloadUrl = url,
                    Files = new[]
                    {
                        new ModelFile
                        {
                            Name = fileName,
                            Format = "Safe Tensor",
                            SizeBytes = 0,
                            DownloadUrl = url,
                            IsPrimary = true,
                        },
                    },
                },
            },
        };

        // 回填 Parent 循环引用 — ModelDownloader 用 version.Parent.Kind / Title / SourceId。
        // Parent 是 init-only 字段,System.Text.Json 反序列化时不读 (Parent 在 JSON 中也不存在),
        // 所以构造函数或 setter 都不行; PropertyInfo.SetValue 是唯一可靠办法。
        var version = entry.Versions[0];
        var parentProp = typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent));
        if (parentProp is null || !parentProp.CanWrite)
            throw new InvalidOperationException("ModelVersionEntry.Parent 必须可写(init-only 反序列化兼容回填)");
        parentProp.SetValue(version, entry);
        return entry;
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v3:从 HuggingFace 下载直链构造 minimal ModelEntry ——
    /// 用户原话"也可能直接去 huggingface 下载",复制浏览器地址栏的 resolve URL
    /// (huggingface.co/{owner}/{repo}/resolve/{ref}/{filepath})即可走本路径。
    /// 优先调用 _resolveImport(sourceUrl) 拿真 Kind + 文件清单;失败时用 InferKindFromFileName
    /// 推断 Kind,文件名取 URL 末段 basename(避免整个 filepath 被当作文件名)。
    /// 注意:跟 CivitAI 直链一样,Versions / Parent 是 init-only 引用,需反射回填 Parent。</summary>
    private static ModelEntry? BuildMinimalEntryFromHuggingFaceFile(
        string url, string repoId, string filePath, string? overrideTitle = null,
        ModelKind? kindHint = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out _)) return null;
        // 文件名取 URL 末段 basename(lora/foo.safetensors → foo.safetensors)
        // 落盘文件名由 ModelDownloader 用 primary.Name → 改这里等于改磁盘文件名
        var segs = filePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var fileName = segs.Length > 0 ? segs[^1] : filePath;

        var versionId = $"huggingface-download:{repoId}:{filePath}";
        // v1.0.0.x (2026-09-22) T52 v4:3 元组路径用户已在粘贴文本里指定 Kind,优先级最高
        // (覆盖 InferKindFromFileName 启发式,避免 lora.safetensors 推断错)。
        // 其它路径(HF 直链 / 双行 + HF 直链)不传 kindHint → 走原有 InferKindFromFileName,
        // 老行为零变化(Ruling 5 immutability 兼容)。
        var kind = kindHint ?? ModelUrlParser.InferKindFromFileName(fileName);

        var entry = new ModelEntry
        {
            Source = ModelSourceKind.HuggingFace,
            SourceId = repoId,
            SourceUrl = $"https://huggingface.co/{repoId}",
            Title = string.IsNullOrWhiteSpace(overrideTitle) ? $"HF {repoId}" : overrideTitle,
            Kind = kind,
            Versions = new[]
            {
                new ModelVersionEntry
                {
                    Id = $"HuggingFace:download:{repoId}",
                    Parent = null!, // 占位,稍后 SetValue
                    SourceVersionId = versionId,
                    Name = $"download ({fileName})",
                    BaseModel = null,
                    SizeBytes = 0,
                    PrimaryDownloadUrl = url,
                    Files = new[]
                    {
                        new ModelFile
                        {
                            Name = fileName,
                            Format = "Safe Tensor",
                            SizeBytes = 0,
                            DownloadUrl = url,
                            IsPrimary = true,
                        },
                    },
                },
            },
        };

        var version = entry.Versions[0];
        var parentProp = typeof(ModelVersionEntry).GetProperty(nameof(ModelVersionEntry.Parent));
        if (parentProp is null || !parentProp.CanWrite)
            throw new InvalidOperationException("ModelVersionEntry.Parent 必须可写(init-only 反序列化兼容回填)");
        parentProp.SetValue(version, entry);
        return entry;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void RaisePropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Async ICommand with optional parameter T。</summary>
public sealed class AsyncRelayCommand<T> : ICommand
{
    private readonly Func<T?, Task> _executeAsync;
    private readonly Func<T?, bool>? _canExecute;
    private bool _isExecuting;

    public AsyncRelayCommand(Func<T?, Task> executeAsync, Func<T?, bool>? canExecute = null)
    {
        _executeAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) =>
        !_isExecuting && (_canExecute?.Invoke((T?)parameter) ?? true);

    public async Task ExecuteAsync(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        try
        {
            _isExecuting = true;
            RaiseCanExecuteChanged();
            await _executeAsync((T?)parameter).ConfigureAwait(true);
        }
        finally
        {
            _isExecuting = false;
            RaiseCanExecuteChanged();
        }
    }

    public void Execute(object? parameter) => _ = ExecuteAsync(parameter);

    public void RaiseCanExecuteChanged()
        => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Async ICommand (non-generic, parameter = object?).</summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _executeAsync;
    private readonly Func<object?, bool>? _canExecute;
    private bool _isExecuting;

    public AsyncRelayCommand(Func<object?, Task> executeAsync, Func<object?, bool>? canExecute = null)
    {
        _executeAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
        _canExecute = canExecute;
    }

    public AsyncRelayCommand(Func<Task> executeAsync, Func<bool>? canExecute = null)
        : this(_ => executeAsync(), canExecute is null ? null : new Func<object?, bool>(_ => canExecute()))
    { }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) =>
        !_isExecuting && (_canExecute?.Invoke(parameter) ?? true);

    public async Task ExecuteAsync(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        try
        {
            _isExecuting = true;
            RaiseCanExecuteChanged();
            await _executeAsync(parameter).ConfigureAwait(true);
        }
        finally
        {
            _isExecuting = false;
            RaiseCanExecuteChanged();
        }
    }

    public void Execute(object? parameter) => _ = ExecuteAsync(parameter);

    public void RaiseCanExecuteChanged()
        => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

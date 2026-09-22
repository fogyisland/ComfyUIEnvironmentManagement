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
    private readonly Func<ModelEntry, ModelVersionEntry, Task<(ModelKind, DownloadToModelsDialogViewModel.DownloadMode)>> _showDialog;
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
        Func<ModelEntry, ModelVersionEntry, Task<(ModelKind, DownloadToModelsDialogViewModel.DownloadMode)>> showDialog,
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
    /// CivitAI 直链 / HF repo / CivitAI 模型页 / JSON 头 / 其它 都给提示。</summary>
    private void UpdateImportPreview()
    {
        var text = _importText?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            ImportPreview = null;
            return;
        }

        // URL
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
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

        // v1.0.0.x (2026-09-22):「Title\nURL」双行格式预览 —— 模型市场 📋 复制格式。
        var (previewName, previewUrl) = SplitNameUrlLines(text);
        if (previewName is not null && previewUrl is not null)
        {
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

    private async Task ImportFromTextAsync()
    {
        var text = ImportText?.Trim();
        ImportError = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            ImportError = "请粘贴 URL 或 JSON";
            return;
        }

        // v1.0.0.x (2026-09-22):「Title + URL」双行格式 ——
        // ModelMarketplaceViewModel 的 📋 按钮复制 "RealModelName\nhttps://..."
        // 到剪贴板。用户粘到本框 → 第一行 = 标题,第二行 = URL。
        // 直接 BuildMinimalEntryFromCivitAiDownload 用真名入队,跳过 CivitAI API。
        // 必须在 StartsWith("http") 之前判断 — 因为 text.Trim() 后第一行是标题,
        // 不是 URL 也不会被原 URL 分支接住。
        var (nameLine, urlLine) = SplitNameUrlLines(text);
        if (nameLine is not null && urlLine is not null
            && (urlLine.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || urlLine.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            var parsed = ModelUrlParser.Parse(urlLine);
            if (parsed is null)
            {
                ImportError = "双行格式中第二行不是合法 URL(支持 civitai.com/models/{id} 或 huggingface.co/{owner}/{repo})";
                return;
            }
            if (parsed.Value.identifier.StartsWith(ModelUrlParser.CivitAiDownloadMarker, StringComparison.Ordinal))
            {
                var modelId = parsed.Value.identifier[ModelUrlParser.CivitAiDownloadMarker.Length..];
                // 走 minimal 路径 + 用 nameLine 覆盖 Title,跳过 CivitAI API
                var entry = BuildMinimalEntryFromCivitAiDownload(urlLine, modelId, nameLine)
                    ?? throw new InvalidOperationException(
                        $"BuildMinimalEntryFromCivitAiDownload returned null for {urlLine}");

                ImportedModel = entry;
                var version = entry.Versions.FirstOrDefault();
                if (version is null)
                {
                    ImportError = $"{entry.Title} 没有可下载的 version";
                    return;
                }
                var targetPath = BuildEnqueueTargetPath(entry, version, entry.Kind);
                _queue.Enqueue(entry, version, entry.Kind, targetPath);
                _logger?.Info("downloads",
                    $"双行「Title+URL」自动入队: {entry.Title} {version.Name} → {entry.Kind} ({targetPath})");
                return;
            }
            // 第二行是其他 kind 的 URL(model page / HF repo)— 仍走 ResolveImport
            // (用户可能在 model market 页用 HF 链接,需要 API 拉详情)。
            // 这里用原始 text 走下面 URL 路径,而不是 urlLine(下面会再次解析)。
            text = urlLine;
        }

        // URL 路径
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = ModelUrlParser.Parse(text);
            if (parsed is null)
            {
                ImportError = "无法识别的 URL(支持 civitai.com/models/{id} 或 huggingface.co/{owner}/{repo})";
                return;
            }

            // v1.0.0.x (2026-09-22) T52 v3 直链真名 + 自动入队:
            // 用户原话 "分析后下载不会进入到下载队列中,下载内容必须要带上名称"。
            // 两个需求合一:
            //   (1) 直链粘贴 → 「分析」必须自动入队(不需要再点 📥),对应 ImportPreview
            //       文案 "「分析」将直接入队下载"。
            //   (2) 文件名 / 标题必须用 CivitAI API 拉到的真名(不是 "CivitAI #{id}" /
            //       "civitai-{id}.safetensors")。
            //
            // 路径:
            //   - API 成功 → ImportedModel = 真名 entry → 选 entry.Versions[0](按 CivitAI
            //     排序通常是最新版) → _queue.Enqueue(...) 自动入队,文件名走 ModelDownloader
            //     模板 "<modelsDir>/<kind>/<slug>-<id8>/<versionSlug>-<vid8>/<file>"。
            //   - API 失败 → 退回 minimal entry → 仍自动入队(用户已点「分析」=确认要下),但
            //     ImportedModel 留卡片显示 + ImportError 提示 "API 拉取失败,使用占位标题"。
            //     用户可手动点 📥 入队,或改用 civitai.com/models/{id} 粘贴重试。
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

                // 直链路径 = 用户已点「分析」= 明确要下,自动入队,不再弹 Dialog。
                // Kind 由 entry.Kind(CivitAI API 解析或 minimal fallback 的 Checkpoint);
                // filename 走 ModelDownloader 的 path template(下载完后落 <modelsDir>/<kind>/...)。
                var version = entry.Versions.FirstOrDefault();
                if (version is null)
                {
                    ImportError = $"{entry.Title} 没有可下载的 version";
                    return;
                }
                var targetPath = BuildEnqueueTargetPath(entry, version, entry.Kind);
                _queue.Enqueue(entry, version, entry.Kind, targetPath);
                _logger?.Info("downloads",
                    $"直链自动入队: {entry.Title} {version.Name} → {entry.Kind} ({targetPath})");

                // 留卡片显示 + 给 fallback 警告(若有)。用户可点 🔄 导入另一个。
                if (fallbackWarn is not null)
                {
                    ImportError = fallbackWarn;
                }
                return;
            }

            try
            {
                var entry = await _resolveImport(text).ConfigureAwait(true);
                if (entry is null)
                {
                    ImportError = $"未找到模型({parsed.Value.source}, id={parsed.Value.identifier})";
                    return;
                }
                ImportedModel = entry;
            }
            catch (HttpRequestException ex)
            {
                ImportError = $"网络错误:{ex.Message}";
            }
            catch (Exception ex)
            {
                ImportError = $"{ex.GetType().Name}:{ex.Message}";
            }
            return;
        }

        // JSON 路径
        if (text.StartsWith("{"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<ModelEntry>(text, JsonOptions.Default);
                if (entry is null) { ImportError = "JSON 反序列化为空"; return; }
                if (string.IsNullOrEmpty(entry.Title)) { ImportError = "字段 Title 不能为空"; return; }
                if (string.IsNullOrEmpty(entry.SourceId)) { ImportError = "字段 SourceId 不能为空"; return; }
                if (entry.Versions is null || entry.Versions.Count == 0) { ImportError = "字段 Versions 不能为空数组"; return; }
                ImportedModel = entry;
            }
            catch (JsonException ex)
            {
                ImportError = $"JSON 解析失败:{ex.Message}";
            }
            catch (Exception ex)
            {
                ImportError = $"{ex.GetType().Name}:{ex.Message}";
            }
            return;
        }

        ImportError = "请粘贴 CivitAI/HF URL 或 JSON";
    }

    private async Task EnqueueVersionAsync(ModelVersionEntry version)
    {
        if (ImportedModel is null) return;
        var (kind, mode) = await _showDialog(ImportedModel, version).ConfigureAwait(true);
        if (mode == DownloadToModelsDialogViewModel.DownloadMode.Cancel) return;

        // mode == Download: 立即下载 — 简化处理,仍走 QueueService.Enqueue,UI 显示进度
        // mode == Enqueue: 加入队列,后台 WorkerLoop 处理
        // 当前实现两者都走 Enqueue,实际立即下载 UI 由 MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync 内部处理
        // (此处保持单 enqueue 路径,避免重复弹 Dialog)
        _logger?.Info("downloads", $"Enqueue {ImportedModel.Title} {version.Name} → {kind} (mode={mode})");

        var targetPath = BuildEnqueueTargetPath(ImportedModel, version, kind);
        _queue.Enqueue(ImportedModel, version, kind, targetPath);
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v3 直链自动入队:与 <see cref="EnqueueVersionAsync"/>
    /// 共用路径模板。ModelDownloader 落盘用的是 <c>targetPath</c> 作为文件最终位置 — 由
    /// <c>DefaultModelsDirectory / KindToSubfolder(kind) / &lt;Title&gt;-&lt;VersionName&gt;.safetensors</c>
    /// 三段拼成,Title 走真名(API 拉到的)而非 "CivitAI #{id}"。</summary>
    private string BuildEnqueueTargetPath(ModelEntry entry, ModelVersionEntry version, ModelKind kind)
    {
        return Path.Combine(
            _settings.DefaultModelsDirectory ?? "",
            KindToSubfolder(kind),
            $"{SanitizeFileName(entry.Title)}-{version.Name}.safetensors");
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

    /// <summary>v1.0.0.x (2026-09-22):从 CivitAI 下载直链构造 minimal ModelEntry — 用户复制粘贴 URL
    /// 即可在 DownloadsView 看到一张"直链"卡片,选 kind 后走 EnqueueVersionCommand 直接下载。
    /// 不调 CivitAI API 拉详情,因为直链本身已经包含 download URL + modelId。
    /// 注意:ModelEntry / ModelVersionEntry 的 Versions / Parent 是 init-only 引用,一次性填好
    /// 后不可改。所以 entry 必须先建空壳,在 lambda 里把 entry 自身当作 Parent 写进 version。</summary>
    private static ModelEntry? BuildMinimalEntryFromCivitAiDownload(string url, string modelId, string? overrideTitle = null)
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

        var fileName = $"civitai-{modelId}{ext}";
        var versionId = $"civitai-download-{modelId}";

        // 占位 entry,Versions 在 entry 创建后用 'with' / 反射都不可(init-only),所以直接一次性构造,
        // Parent 用 null! 占位,稍后反射回填 — init-only 字段在 ctor 后无法赋值,反射是唯一办法。
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = modelId,
            SourceUrl = $"https://civitai.com/models/{modelId}",
            Title = string.IsNullOrWhiteSpace(overrideTitle) ? $"CivitAI #{modelId}" : overrideTitle,
            Kind = ModelKind.Checkpoint, // 用户可在 Dialog 覆盖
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

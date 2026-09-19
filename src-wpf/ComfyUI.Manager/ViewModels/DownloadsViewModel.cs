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
        set { _importText = value; RaisePropertyChanged(); }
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

    public AsyncRelayCommand ImportFromClipboardCommand { get; }
    public AsyncRelayCommand ImportFromTextCommand { get; }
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
        ResetImportCommand = new RelayCommand(
            _ => ResetImport(),
            _ => ImportedModel is not null || HasError);
        EnqueueVersionCommand = new AsyncRelayCommand<ModelVersionEntry>(
            async v => await EnqueueVersionAsync(v),
            _ => ImportedModel is not null);
    }

    private async Task ImportFromClipboardAsync()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                ImportText = Clipboard.GetText();
                await ImportFromTextAsync();
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("downloads", $"剪贴板读取失败: {ex.Message}");
        }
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

        var targetPath = Path.Combine(
            _settings.DefaultModelsDirectory ?? "",
            KindToSubfolder(kind),
            $"{SanitizeFileName(ImportedModel.Title)}-{version.Name}.safetensors");
        _queue.Enqueue(ImportedModel, version, kind, targetPath);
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

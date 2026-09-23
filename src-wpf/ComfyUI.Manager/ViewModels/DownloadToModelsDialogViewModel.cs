using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.ViewModels;

/// <summary>v1.0.0 T51:模型市场 → Models 下载 Dialog 的 VM。状态机:
/// Idle → Downloading → (Completed | Failed | Cancelled)。
/// 失败/取消可重试(从头下,.partial 保留)。
/// 关闭 Dialog 不取消后台下载 — 用户决策,fire-and-forget。</summary>
public class DownloadToModelsDialogViewModel : INotifyPropertyChanged
{
    // v1.0.0.x (2026-09-22) T52 v5 task 2:路径字段有效性预计算 — 减少 TT 次数.
    private static readonly char[] InvalidSubfolderChars =
        Path.GetInvalidPathChars().Concat(new[] { '/', '\\' }).ToArray();
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private readonly ModelEntry _model;
    private readonly ModelVersionEntry _version;
    private readonly string _modelsDir;
    private readonly Func<ModelDownloader> _downloaderFactory;
    private readonly string _civitaiToken;
    private readonly AppLogger? _logger;
    private CancellationTokenSource? _cts;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // 触发 CanExecute re-eval(命令变可以/不可点)
    private void RaiseCanExecuteChanged()
    {
        (StartDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (CancelDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (OpenDownloadedFolderCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RetryDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public ObservableCollection<ModelKindOption> KindOptions { get; }
    public string TargetDirectory { get; }

    private ModelKindOption _selectedKindOption;
    public ModelKindOption SelectedKindOption
    {
        get => _selectedKindOption;
        set
        {
            if (_selectedKindOption == value) return;
            _selectedKindOption = value;
            OnPropertyChanged();
            // v1.0.0.x (2026-09-22) T52 v5 task 2:用户改 Kind 时 — 如果 Subfolder 还是自动默认(用户未手动改),
            // 就 reset 到新 Kind 的 subfolder(保留用户编辑)。FinalPathPreview 在 _subfolder 已就位后刷。
            ResetSubfolderIfStillDefault(value.Subfolder);
            // brief 说"OnPropertyChanged(nameof(FinalPathPreview))",但 FinalPathPreview 是 backing field
            // 不是 computed getter — 必须实际 UpdateFinalPathPreview() 重新计算,否则 XAML/测试读到旧值。
            UpdateFinalPathPreview();
            OnPropertyChanged(nameof(FinalPathPreview));
        }
    }

    // v1.0.0.x (2026-09-22) T52 v5 task 2:Subfolder 字段 + 智能重置 flag —
    // 用户在 TextBox 改 Subfolder 后,Kind 切换不再覆盖。
    private bool _subfolderWasAutoSet = true;
    private string _subfolder = "";
    public string Subfolder
    {
        get => _subfolder;
        set
        {
            if (_subfolder == value) return;
            _subfolder = value ?? "";
            _subfolderWasAutoSet = false;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSubfolderValid));
            OnPropertyChanged(nameof(IsPathSafe));
            OnPropertyChanged(nameof(CanConfirmWithSafePath));
            OnPropertyChanged(nameof(FinalPathPreview));
        }
    }

    private string _customFileName = "";
    public string CustomFileName
    {
        get => _customFileName;
        set
        {
            if (_customFileName == value) return;
            _customFileName = value ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsFileNameValid));
            OnPropertyChanged(nameof(IsPathSafe));
            OnPropertyChanged(nameof(CanConfirmWithSafePath));
            OnPropertyChanged(nameof(FinalPathPreview));
        }
    }

    public bool IsSubfolderValid =>
        !string.IsNullOrEmpty(_subfolder) && _subfolder.IndexOfAny(InvalidSubfolderChars) < 0
        && _subfolder != "." && _subfolder != "..";

    public bool IsFileNameValid =>
        !string.IsNullOrEmpty(_customFileName) && _customFileName.IndexOfAny(InvalidFileNameChars) < 0
        && !_customFileName.EndsWith('.') && !_customFileName.Contains("..");

    public bool IsPathSafe
    {
        get
        {
            if (!IsSubfolderValid || !IsFileNameValid) return false;
            try
            {
                var full = Path.GetFullPath(Path.Combine(_modelsDir, _subfolder, _customFileName));
                var root = Path.GetFullPath(_modelsDir);
                return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    public bool CanConfirmWithSafePath => CanConfirm && IsPathSafe;

    private string _finalPathPreview = "";
    public string FinalPathPreview
    {
        get => _finalPathPreview;
        private set { _finalPathPreview = value; OnPropertyChanged(); }
    }

    private bool _isDownloading;
    public bool IsDownloading
    {
        get => _isDownloading;
        private set { _isDownloading = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
    }

    private double _progressPercent;
    public double ProgressPercent
    {
        get => _progressPercent;
        private set { _progressPercent = value; OnPropertyChanged(); }
    }

    private string _progressText = "";
    public string ProgressText
    {
        get => _progressText;
        private set { _progressText = value; OnPropertyChanged(); }
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set { _errorMessage = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
    }

    private bool _isCompleted;
    public bool IsCompleted
    {
        get => _isCompleted;
        private set { _isCompleted = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
    }

    private string? _completedFilePath;
    public string? CompletedFilePath
    {
        get => _completedFilePath;
        private set { _completedFilePath = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
    }

    public string ModelTitle => _model.Title;
    public string ModelKindDisplay => _model.Kind.ToString();
    public string ModelSource => _model.Source.ToString();
    public string ModelSourceId => _model.SourceId;

    /// <summary>v1.0.0.x (2026-09-19) T52 v2:T51 Dialog 显式 UX 决策 — 用户选 kind 后,
    /// 决定是「下载」(T51 task 5 旧 path)还是「加入队列」(T52 v2 新 path)。
    /// 默认 Enqueue(T52 v2 UX 决策)。Marketplace 旧 path 走 StartDownloadCommand,无视 SelectedMode。</summary>
    public enum DownloadMode
    {
        Download,  // T51 既有 — 立即同步下载
        Enqueue,   // T52 v2 — 加入 DownloadsQueueService 队列
        Cancel,    // 用户取消(由 Dialog 关闭触发)
    }

    private DownloadMode _selectedMode = DownloadMode.Enqueue;
    /// <summary>v1.0.0.x (2026-09-19) T52 v2:用户选的下载模式。默认 Enqueue。ConfirmCommand 返回此值。</summary>
    public DownloadMode SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (_selectedMode == value) return;
            _selectedMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanConfirm));
            RaiseCanExecuteChanged();
        }
    }

    /// <summary>v1.0.0.x (2026-09-19) T52 v2:Confirm 按钮可用 — 下载中不能确认。</summary>
    public bool CanConfirm => !IsDownloading;

    public ICommand StartDownloadCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand OpenDownloadedFolderCommand { get; }
    public ICommand RetryDownloadCommand { get; }
    public ICommand CloseCommand { get; }
    /// <summary>v1.0.0.x (2026-09-19) T52 v2:Dialog 「确定」按钮 — 拿 SelectedMode 返回。
    /// 调用方(ShowDownloadToModelsDialogAndEnqueueAsync)读 vm.SelectedMode 决定下一步。
    /// 实际 Enqueue/Download 由调用方触发(Dialog 自己不调 QueueService)。</summary>
    public ICommand ConfirmCommand { get; }

    public DownloadToModelsDialogViewModel(
        ModelEntry model,
        ModelVersionEntry version,
        string modelsDirectory,
        // v1.0.0 T51:工厂注入 — test 用 lambda 替换;prod 用 lambda 包 httpClient + token。
        Func<ModelDownloader> downloaderFactory,
        AppLogger? logger = null,
        string civitaiToken = "")
    {
        _model = model;
        _version = version;
        _modelsDir = modelsDirectory;
        _downloaderFactory = downloaderFactory;
        _logger = logger;
        _civitaiToken = civitaiToken;

        KindOptions = new ObservableCollection<ModelKindOption>(ModelKindOption.BuildAll());
        _selectedKindOption = KindOptions.FirstOrDefault(k => k.Kind == model.Kind) ?? KindOptions[0];
        TargetDirectory = modelsDirectory;
        // v1.0.0.x (2026-09-22) T52 v5 task 2:Subfolder 默认走 SelectedKindOption.Subfolder;
        // CustomFileName 默认走 ModelsPathHelper.DefaultFileName(Title, VersionName)。
        // ResetSubfolderIfStillDefault 不需要 — ctor 阶段 _subfolderWasAutoSet=true,直接赋值即可。
        _subfolder = _selectedKindOption.Subfolder;
        _subfolderWasAutoSet = true;
        _customFileName = ModelsPathHelper.DefaultFileName(model.Title, version.Name);
        UpdateFinalPathPreview();

        StartDownloadCommand = new RelayCommand(
            async _ => await StartDownloadAsync(),
            _ => !IsDownloading && !IsCompleted);
        CancelDownloadCommand = new RelayCommand(
            _ => _cts?.Cancel(),
            _ => IsDownloading);
        OpenDownloadedFolderCommand = new RelayCommand(
            _ => OpenDownloadedFolder(),
            _ => IsCompleted && !string.IsNullOrEmpty(CompletedFilePath));
        RetryDownloadCommand = new RelayCommand(
            async _ => await RetryAsync(),
            _ => ErrorMessage != null && !IsDownloading);
        CloseCommand = new RelayCommand(_ => Closed?.Invoke());

        // v1.0.0.x (2026-09-19) T52 v2:Confirm 按钮 — 触发 Closed 信号(SelectedMode 由调用方读 vm)。
        ConfirmCommand = new RelayCommand(
            _ => Closed?.Invoke(),
            _ => CanConfirm);
    }

    /// <summary>Dialog 关窗信号 — code-behind 订阅,触发 DialogResult + Close。</summary>
    public event Action? Closed;

    private void UpdateFinalPathPreview()
    {
        // v1.0.0.x (2026-09-22) T52 v5 task 2:走 ModelsPathHelper.BuildTargetPath(<modelsDir>, <subfolder>, <fileName>)
        // — 跟 QueueService.EnqueueVersionAsync 共用同一模板,确保用户改 Subfolder 后实际下载路径跟 preview 一致。
        // Subfolder / FileName 还没填完(空字符串)→ ArgumentException → fallback "<invalid>"。
        try
        {
            FinalPathPreview = ModelsPathHelper.BuildTargetPath(
                _modelsDir, _subfolder, _customFileName);
        }
        catch (ArgumentException)
        {
            FinalPathPreview = "<invalid>";
        }
    }

    /// <summary>v1.0.0.x (2026-09-22) T52 v5 task 2:Kind 切换时,如果 Subfolder 还是自动默认(用户没手动改),
    /// 才 reset 到新 Kind 的 subfolder。否则保留用户编辑结果。</summary>
    private void ResetSubfolderIfStillDefault(string newDefault)
    {
        if (_subfolderWasAutoSet)
        {
            _subfolder = newDefault;
            _subfolderWasAutoSet = true;
            OnPropertyChanged(nameof(Subfolder));
            OnPropertyChanged(nameof(IsSubfolderValid));
            OnPropertyChanged(nameof(IsPathSafe));
            OnPropertyChanged(nameof(CanConfirmWithSafePath));
        }
    }

    public async Task StartDownloadAsync()
    {
        if (IsDownloading || IsCompleted) return;
        ErrorMessage = null;
        IsDownloading = true;
        ProgressPercent = 0;
        ProgressText = "准备下载...";
        _cts = new CancellationTokenSource();
        try
        {
            var downloader = _downloaderFactory();
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                ProgressPercent = p.Percent;
                ProgressText = $"下载中... {p.Percent:F1}% ({FormatSize(p.BytesDownloaded)}/{FormatSize(p.TotalBytes ?? 0)})";
            });

            var result = await downloader.DownloadAsync(
                _version, _modelsDir,
                log: null, progress: progress,
                kindOverride: SelectedKindOption.Kind,
                ct: _cts.Token);

            if (result.Success)
            {
                CompletedFilePath = result.FilePath;
                IsCompleted = true;
                ProgressText = $"完成 ({FormatSize(result.SizeBytes)})";
            }
            else
            {
                ErrorMessage = FormatFailure(result.FailureReason ?? "unknown");
            }
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = "下载已取消";
            ProgressText = "已取消";
        }
        catch (Exception ex)
        {
            _logger?.Error("download-to-models", $"FAIL: {ex.Message}");
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private async Task RetryAsync()
    {
        ErrorMessage = null;
        IsCompleted = false;
        CompletedFilePath = null;
        await StartDownloadAsync();
    }

    private void OpenDownloadedFolder()
    {
        if (string.IsNullOrEmpty(CompletedFilePath)) return;
        try
        {
            // /select 高亮文件
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{CompletedFilePath}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger?.Warn("download-to-models", $"explorer 启动失败: {ex.Message}");
        }
    }

    private static string FormatFailure(string raw)
    {
        if (raw.Contains("401") || raw.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            return $"HTTP 401 — 请在「设置」检查 CivitAI API Token ({raw})";
        if (raw.Contains("403"))
            return $"HTTP 403 — 受限资源,需要登录 token ({raw})";
        return raw;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}

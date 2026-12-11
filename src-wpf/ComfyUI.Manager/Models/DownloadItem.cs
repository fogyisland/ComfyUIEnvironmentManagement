using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Models;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载项 INPC DTO。
/// 由 DownloadsQueueService.Enqueue() 创建,由 progress callback 更新进度字段。
/// UI 绑 derived properties (ProgressPercent / SpeedDisplay / CanPause 等)。
/// TargetPath 在 Enqueue 时确定,Completed 后可点击 OpenFolderCommand 打开所在文件夹。</summary>
public partial class DownloadItem : INotifyPropertyChanged
{
    public Guid Id { get; init; } = Guid.NewGuid();

    // Snapshot fields — 一旦创建不变
    public string Title { get; init; } = "";
    public ModelSourceKind Source { get; init; }
    public string SourceId { get; init; } = "";
    public string VersionName { get; init; } = "";
    // v1.0.0.x (2026-09-22):TotalBytes 改为 mutable — Enqueue 时先用 version.SizeBytes 填,
    // 真实下载完成后 WorkerLoop 用 result.SizeBytes 反写(CivitAI API size=0 或直链 fallback
    // entry 都没 size,只有实际下载完才知道)。UI SizeDisplay 依赖此字段,必须 INPC。
    private long _totalBytes;
    public long TotalBytes
    {
        get => _totalBytes;
        set { if (_totalBytes != value) { _totalBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProgressPercent)); OnPropertyChanged(nameof(ProgressText)); OnPropertyChanged(nameof(SizeDisplay)); OnPropertyChanged(nameof(Eta)); OnPropertyChanged(nameof(EtaDisplay)); } }
    }
    private string _targetPath = "";
    public string TargetPath
    {
        get => _targetPath;
        set { if (_targetPath != value) { _targetPath = value; OnPropertyChanged(); } }
    }
    public ModelKind Kind { get; init; }
    public string? BaseModel { get; init; }                              // v1.0.0.x (2026-09-22):per-version baseModel;null 时 DisplayTitle 用 "(?)" 占位
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    // Mutable runtime fields — INPC
    private DownloadStatus _status = DownloadStatus.Queued;
    public DownloadStatus Status
    {
        get => _status;
        set { if (_status != value) { _status = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanPause)); OnPropertyChanged(nameof(CanResume)); OnPropertyChanged(nameof(CanCancel)); OnPropertyChanged(nameof(CanRetry)); OnPropertyChanged(nameof(CanOpenFolder)); } }
    }

    private long _bytesDownloaded;
    public long BytesDownloaded
    {
        get => _bytesDownloaded;
        set { if (_bytesDownloaded != value) { _bytesDownloaded = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProgressPercent)); OnPropertyChanged(nameof(ProgressText)); } }
    }

    private double _speedBps;
    public double SpeedBps
    {
        get => _speedBps;
        set { if (_speedBps != value) { _speedBps = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeedDisplay)); OnPropertyChanged(nameof(Eta)); OnPropertyChanged(nameof(EtaDisplay)); } }
    }

    private DateTime? _startedAtUtc;
    public DateTime? StartedAtUtc
    {
        get => _startedAtUtc;
        set { _startedAtUtc = value; OnPropertyChanged(); OnPropertyChanged(nameof(Eta)); OnPropertyChanged(nameof(EtaDisplay)); }
    }

    private DateTime? _completedAtUtc;
    public DateTime? CompletedAtUtc
    {
        get => _completedAtUtc;
        set { _completedAtUtc = value; OnPropertyChanged(); }
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        set { _errorMessage = value; OnPropertyChanged(); }
    }

    // Derived — UI bind
    public double ProgressPercent => TotalBytes > 0 ? (BytesDownloaded * 100.0 / TotalBytes) : 0;
    public string ProgressText => $"{BytesDownloaded * 100.0 / Math.Max(TotalBytes, 1):F1}%";
    public string SpeedDisplay => FormatSpeed(SpeedBps);
    public string SizeDisplay => FormatBytes(TotalBytes);

    /// <summary>
    /// v1.0.0.x (2026-09-22) 用户原话"Lora 类型-名称-模型":
    /// LORA/ControlNet/TextualInversion/Hypernetwork 这 4 种 small-model 拼接 [Kind]-[Title]-[BaseModel];
    /// Checkpoint/VAE/Upscaler/Diffusers/Other 保持 Title 单独(用户明确小模型才需要底模标注)。
    /// BaseModel 缺失时 small-model 显示 "(?)" 占位 — 直链 fallback minimal entry 走这条,
    /// 提醒用户去 CivitAI/HF 上查模型名称后手动重命名。
    /// </summary>
    public string DisplayTitle => BuildDisplayTitle(Title, Kind, BaseModel);

    internal static string BuildDisplayTitle(string title, ModelKind kind, string? baseModel)
    {
        if (!IsSmallModel(kind)) return title;
        var third = string.IsNullOrWhiteSpace(baseModel) ? "(?)" : baseModel.Trim();
        return $"{kind}-{title}-{third}";
    }

    internal static bool IsSmallModel(ModelKind kind) =>
        kind is ModelKind.LORA
            or ModelKind.Controlnet
            or ModelKind.TextualInversion
            or ModelKind.Hypernetwork;

    public TimeSpan? Eta
    {
        get
        {
            if (SpeedBps <= 0 || TotalBytes <= 0 || BytesDownloaded >= TotalBytes) return null;
            return TimeSpan.FromSeconds((TotalBytes - BytesDownloaded) / SpeedBps);
        }
    }
    public string EtaDisplay => Eta is null ? "—" : FormatEta(Eta.Value);

    public bool CanPause => Status == DownloadStatus.Downloading;
    public bool CanResume => Status == DownloadStatus.Paused;
    public bool CanCancel => Status is DownloadStatus.Downloading or DownloadStatus.Paused or DownloadStatus.Queued;
    public bool CanRetry => Status == DownloadStatus.Failed;
    public bool CanOpenFolder => Status == DownloadStatus.Completed && !string.IsNullOrEmpty(TargetPath) && File.Exists(TargetPath);

    // Commands — wired by QueueService after construction
    [System.Text.Json.Serialization.JsonIgnore]
    public ICommand? PauseCommand { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ICommand? ResumeCommand { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ICommand? CancelCommand { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ICommand? RetryCommand { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ICommand? OpenFolderCommand { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // Formatters — 私有 helper
    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F2} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
    private static string FormatSpeed(double bps) => $"{FormatBytes((long)bps)}/s";
    private static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalHours >= 1) return $"{(int)eta.TotalHours}h {eta.Minutes}m";
        if (eta.TotalMinutes >= 1) return $"{eta.Minutes}m {eta.Seconds}s";
        return $"{eta.Seconds}s";
    }
}

// T52 v2:RunOneAsync needs ModelVersionEntry reference at run time.
// Not part of JSON persistence ([JsonIgnore]).
public partial class DownloadItem
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ModelVersionEntry? Version { get; init; }
}

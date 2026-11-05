using System;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.ViewModels;

/// <summary>
/// SystemStatusViewModel:系统状态 tab 的 VM。
/// 持有 <see cref="SystemInfo"/> + 收集器;首次构造时自动 Refresh 一次
/// (MainViewModel.ShowSystemStatus 时调 ctor → 触发首次收集)。
/// 也提供 <see cref="RefreshCommand"/> 让用户手动重查。
///
/// 收集逻辑(nvidia-smi / nvcc)5s 超时,失败 → Gpus=[] / CudaVersion=null,
/// 不抛异常 → LastError 字段留空(nvidia-smi 没装是常态,不是错误)。
/// </summary>
public sealed class SystemStatusViewModel : ViewModelBase
{
    private readonly SystemInfoCollector _collector;

    private SystemInfo? _info;
    public SystemInfo? Info
    {
        get => _info;
        private set
        {
            if (SetField(ref _info, value))
            {
                Recommendation = TorchCudaRecommendationService.Recommend(value);
                RaisePropertyChanged(nameof(Recommendation));
            }
        }
    }

    private TorchCudaRecommendation _recommendation =
        TorchCudaRecommendationService.Recommend(null);

    /// <summary>
    /// v1.0.0.x (2026-11-05) 用户原话:「在 cuda 推荐的 torch 版本下两个版本即可,
    /// 例如当前的 Cuda 是 13.2 那么我们推荐用 12.8 版本的」。
    /// 每次收集完系统信息后重算 —— 推荐档 + 备选档共两个。
    /// </summary>
    public TorchCudaRecommendation Recommendation
    {
        get => _recommendation;
        private set => SetField(ref _recommendation, value);
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        private set => SetField(ref _isLoading, value);
    }

    private string? _lastError;
    public string? LastError
    {
        get => _lastError;
        private set => SetField(ref _lastError, value);
    }

    public RelayCommand RefreshCommand { get; }

    /// <summary>
    /// v1.0.0.x (2026-11-05) 用户追加:「pytorch 版本是不是也推荐下」。
    /// 可空:没注入时只给 CUDA 档位、不报 torch 版本号(不 NRE、不假装知道)。
    /// </summary>
    private readonly PyTorchTorchWheelIndex? _wheelIndex;

    public SystemStatusViewModel(
        SystemInfoCollector collector,
        PyTorchTorchWheelIndex? wheelIndex = null)
    {
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));
        _wheelIndex = wheelIndex;
        RefreshCommand = new RelayCommand(
            execute: async _ => await RefreshAsync(),
            canExecute: _ => !IsLoading);
        // 自动刷新:构造完立即拉一次
        _ = RefreshAsync();
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (IsLoading) return;
        IsLoading = true;
        LastError = null;
        try
        {
            Info = await _collector.CollectAsync(ct);
            await EnrichRecommendationAsync(ct);
        }
        catch (Exception ex)
        {
            LastError = $"收集失败:{ex.Message}";
            Info = null;
            Recommendation = TorchCudaRecommendationService.Recommend(null);
            RaisePropertyChanged(nameof(Recommendation));
        }
        finally
        {
            IsLoading = false;
            RefreshCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 把 CUDA 档位建议补成「torch 版本 + CUDA 档位」。失败/未注入一律保持原样 ——
    /// 少一个版本号比给错版本号好(错的会让用户 pip 装不上)。
    /// </summary>
    private async Task EnrichRecommendationAsync(CancellationToken ct)
    {
        if (_wheelIndex is null) return;
        var baseRec = Recommendation;
        if (!baseRec.HasRecommendation) return;

        try
        {
            var enriched = await TorchCudaRecommendationService
                .EnrichWithTorchVersionsAsync(baseRec, _wheelIndex, ct)
                .ConfigureAwait(false);
            // SetField 内部已触发 PropertyChanged(Recommendation)。
            Recommendation = enriched;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 补版本号是「锦上添花」:索引页抽风不该让系统状态面板报错。
            LastError ??= $"torch 版本建议获取失败:{ex.Message}";
        }
    }
}
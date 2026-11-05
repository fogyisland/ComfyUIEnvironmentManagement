using System;

namespace ComfyUI.Manager.Models;

/// <summary>
/// v1.0.0.x (2026-11-05) 用户原话:「在 cuda 推荐的 torch 版本下两个版本即可,
/// 例如当前的 Cuda 是 13.2 那么我们推荐用 12.8 版本的」。
///
/// <para>系统状态页展示的「装基础环境该选哪个 CUDA 变体」建议 —— 推荐一个 + 备选一个,
/// 共两个。由 <see cref="Services.TorchCudaRecommendationService"/> 依据
/// <see cref="SystemInfo.CudaVersion"/>(nvidia-smi 报告的驱动支持上限)算出。</para>
/// </summary>
/// <param name="DriverCudaVersion">驱动报告的 CUDA 版本原文(如 "13.2");空 = 未检测到。</param>
/// <param name="RecommendedTag">推荐变体的 cu-tag(如 "cu128");"cpu" = 只建议 CPU。</param>
/// <param name="RecommendedLabel">推荐变体的人类可读版本号(如 "12.8")。</param>
/// <param name="AlternativeTag">备选变体的 cu-tag;null = 没有第二档可给。</param>
/// <param name="AlternativeLabel">备选变体的人类可读版本号。</param>
/// <param name="Reason">给用户看的理由(一句中文,说明为什么不是驱动裸版本)。</param>
public sealed record TorchCudaRecommendation(
    string DriverCudaVersion,
    string RecommendedTag,
    string RecommendedLabel,
    string? AlternativeTag,
    string? AlternativeLabel,
    string Reason)
{
    /// <summary>有明确推荐("cpu" 也算,它对应「PyTorch (CPU only)」那个 profile)。</summary>
    public bool HasRecommendation => !string.IsNullOrEmpty(RecommendedTag);

    /// <summary>推荐项的完整显示文本,如 <c>PyTorch + CUDA 12.8 (cu128)</c>。</summary>
    public string RecommendedDisplay =>
        RecommendedTag == "cpu"
            ? "PyTorch (CPU only) —— 无 NVIDIA 显卡"
            : $"PyTorch + CUDA {RecommendedLabel} ({RecommendedTag})";

    /// <summary>备选项的完整显示文本;null = 不显示备选行。</summary>
    public string? AlternativeDisplay =>
        AlternativeTag is null
            ? null
            : $"PyTorch + CUDA {AlternativeLabel} ({AlternativeTag})";
}

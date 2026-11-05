using System;

namespace ComfyUI.Manager.Models;

/// <summary>
/// v1.0.0.x (2026-11-05) 用户原话:「在 cuda 推荐的 torch 版本下两个版本即可,
/// 例如当前的 Cuda 是 13.2 那么我们推荐用 12.8 版本的」+ 追加
/// 「pytorch 版本是不是也推荐下」。
///
/// <para>系统状态页展示的「装基础环境该选哪个 torch + CUDA 组合」建议 ——
/// 推荐一个 + 备选一个,共两个。由 <see cref="Services.TorchCudaRecommendationService"/>
/// 依据 <see cref="SystemInfo.CudaVersion"/>(nvidia-smi 报告的驱动支持上限)算出。</para>
///
/// <para>🔴 <b>torch 版本必须跟着 CUDA tag 一起给</b>:同一个 torch 版本在各
/// CUDA 索引上的覆盖并不一致(实测 2026-11-05:cu128 最高只到 torch 2.11.0,
/// 而 cu132 已到 2.15.0)⇒ 只报「推荐 cu128」而不报 torch 版本,用户可能去
/// <c>pip install torch==2.15.0 --index-url .../cu128</c> 直接装不上。</para>
/// </summary>
/// <param name="DriverCudaVersion">驱动报告的 CUDA 版本原文(如 "13.2");空 = 未检测到。</param>
/// <param name="RecommendedTag">推荐变体的 cu-tag(如 "cu128");"cpu" = 只建议 CPU。</param>
/// <param name="RecommendedLabel">推荐变体的人类可读版本号(如 "12.8")。</param>
/// <param name="AlternativeTag">备选变体的 cu-tag;null = 没有第二档可给。</param>
/// <param name="AlternativeLabel">备选变体的人类可读版本号。</param>
/// <param name="Reason">给用户看的理由(一句中文,说明为什么不是驱动裸版本)。</param>
/// <param name="RecommendedTorchVersion">
/// 推荐档上**确实存在可装 wheel** 的最高 torch 版本(如 "2.11.0");null = 未知。
/// </param>
/// <param name="AlternativeTorchVersion">备选档上的最高 torch 版本;null = 未知。</param>
public sealed record TorchCudaRecommendation(
    string DriverCudaVersion,
    string RecommendedTag,
    string RecommendedLabel,
    string? AlternativeTag,
    string? AlternativeLabel,
    string Reason,
    string? RecommendedTorchVersion = null,
    string? AlternativeTorchVersion = null)
{
    /// <summary>有明确推荐("cpu" 也算,它对应「PyTorch (CPU only)」那个 profile)。</summary>
    public bool HasRecommendation => !string.IsNullOrEmpty(RecommendedTag);

    /// <summary>
    /// 推荐项的完整显示文本,如 <c>PyTorch 2.11.0 + CUDA 12.8 (cu128)</c>。
    /// torch 版本未知时退回不带版本的写法。
    /// </summary>
    public string RecommendedDisplay
    {
        get
        {
            if (RecommendedTag == "cpu")
            {
                return string.IsNullOrEmpty(RecommendedTorchVersion)
                    ? "PyTorch (CPU only) —— 无 NVIDIA 显卡"
                    : $"PyTorch {RecommendedTorchVersion} (CPU only) —— 无 NVIDIA 显卡";
            }
            var versionPart = string.IsNullOrEmpty(RecommendedTorchVersion)
                ? "PyTorch"
                : $"PyTorch {RecommendedTorchVersion}";
            return $"{versionPart} + CUDA {RecommendedLabel} ({RecommendedTag})";
        }
    }

    /// <summary>备选项的完整显示文本;null = 不显示备选行。</summary>
    public string? AlternativeDisplay
    {
        get
        {
            if (AlternativeTag is null) return null;
            var versionPart = string.IsNullOrEmpty(AlternativeTorchVersion)
                ? "PyTorch"
                : $"PyTorch {AlternativeTorchVersion}";
            return $"{versionPart} + CUDA {AlternativeLabel} ({AlternativeTag})";
        }
    }
}

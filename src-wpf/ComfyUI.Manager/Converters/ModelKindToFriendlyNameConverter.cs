using System;
using System.Globalization;
using System.Windows.Data;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Converters;

/// <summary>
/// v1.0.0.x (2026-09-23) T53:ImportedModel 预览卡 Kind chip 显示。
/// ModelKind enum → 用户友好标签("Checkpoint"/"Lora"/"VAE"/"Controlnet"/...)。
///
/// 实现策略:duplicate 7-case map from <c>DownloadsViewModel.MapKindToUserFriendlyName</c>
/// (the VM 版本是 private static,直接调它需要 [InternalsVisibleTo] 或 refactor,
/// 重复小字典 7 行更轻量,避免改 VM 公开面)。新增 kind (Other / Unknown) 在这里
/// 给 fallback 行为,确保任何 enum 都不会 UI 上炸裂。
/// </summary>
public sealed class ModelKindToFriendlyNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ModelKind kind) return string.Empty;
        return kind switch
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
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

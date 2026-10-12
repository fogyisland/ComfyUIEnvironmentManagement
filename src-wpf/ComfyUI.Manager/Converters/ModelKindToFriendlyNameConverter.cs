using System;
using System.Globalization;
using System.Windows.Data;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Converters;

/// <summary>
/// v1.0.0.x (2026-09-23) T53:ImportedModel 预览卡 Kind chip 显示。
/// v1.0.0.x (2026-10-12) T3.2:bloat audit — 内部 7-case map (38 行) 委托
/// <see cref="ModelKindExtensions.ToFriendlyName"/> 单一真源(T54 已建立),
/// 消除 duplicate。Converter 类本身保留 — Theme.xaml:89 + DownloadsView.xaml:168
/// 通过 {StaticResource ModelKindToFriendlyName} 引用此 instance,XAML 必需。
/// Fallback 行为变更:旧版 <c>kind.ToString()</c> → 新版 "Other"(与 T54 sink
/// Dialog 路径一致)。实际无差异:ModelKind enum 当前无 Unknown value,
/// <c>Other.ToString() == "Other"</c>,字面结果完全相同。
/// </summary>
public sealed class ModelKindToFriendlyNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is ModelKind kind ? kind.ToFriendlyName() : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
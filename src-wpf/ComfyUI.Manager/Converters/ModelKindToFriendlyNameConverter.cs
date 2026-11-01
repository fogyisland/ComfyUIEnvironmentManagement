using System;
using System.Globalization;
using System.Windows.Data;
using ComfyUI.Manager.Models;

namespace ComfyUI.Manager.Converters;

/// <summary>
/// v1.0.0.x (2026-09-23) T53:ImportedModel 预览卡 Kind chip 显示。
/// v1.0.0.x (2026-10-12) T3.2:bloat audit — 内部 7-case map (38 行) 委托
/// <see cref="ModelKindExtensions"/> 单一真源(T54 已建立),消除 duplicate。
/// Converter 类本身保留 — Theme.xaml:89 + DownloadsView.xaml:168
/// 通过 {StaticResource ModelKindToFriendlyName} 引用此 instance,XAML 必需。
/// v1.0.0.x (2026-11-01) 回归修复:委托目标从 <c>ToFriendlyName()</c> 改为
/// <c>ToDisplayLabel()</c>。T3.2 原注释断言「ModelKind enum 当前无 Unknown value,
/// 实际无差异」—— **该断言是错的**,<see cref="ModelKind.Unknown"/> 是 enum 默认值 0,
/// 生产路径真实可达(<c>new ImportedModel()</c> 的默认 Kind)。T3.2 之后
/// <c>ToFriendlyName()</c> 的 <c>_ =&gt; "Other"</c> 把 Unknown 一并吞成 "Other",
/// chip 显示从 "Unknown" 变成 "Other",违反 T53 契约。
/// 修法:chip 是**纯展示**,用 <see cref="ModelKindExtensions.ToDisplayLabel"/>;
/// sink 3-line 是**分类回环**(Unknown 必须塌成 "Other" 触发 Dialog),继续用
/// <see cref="ModelKindExtensions.ToFriendlyName"/>。两个契约各自独立,不再合并。
/// </summary>
public sealed class ModelKindToFriendlyNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is ModelKind kind ? kind.ToDisplayLabel() : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
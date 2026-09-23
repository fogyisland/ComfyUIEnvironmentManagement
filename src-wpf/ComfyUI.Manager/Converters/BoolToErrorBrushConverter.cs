using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace ComfyUI.Manager.Converters;

/// <summary>
/// v1.0.0.x (2026-09-22) T52 v5 task 4:Dialog TextBox 边框色指示。
/// 默认模式:bool → ErrorBrush / OkBrush。
/// inverse 模式 (parameter == "inverse"):valid 状态翻转,
/// IsSubfolderValid=true → OkBrush(无红框),false → ErrorBrush(红框提醒)。
///
/// Brush 用 static readonly + Frozen-ish Shared (single instance),XAML Binding
/// 拿到的是同一个 Brush 实例,避免跨多次 Convert 产生 new SolidColorBrush
/// (每次 new 会触发 Freezable hash change,WPF 可能在视觉树重建时报警告)。
/// </summary>
public sealed class BoolToErrorBrushConverter : IValueConverter
{
    /// <summary>错误/无效色 — 暖橙红 (0xE5,0x4D,0x2E),提醒用户当前输入不合规。</summary>
    public static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x4D, 0x2E));

    /// <summary>正常/有效色 — 冷蓝灰 (0x49,0x5E,0x6E),边框柔和不刺眼。</summary>
    public static readonly Brush OkBrush = new SolidColorBrush(Color.FromRgb(0x49, 0x5E, 0x6E));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // v1.0.0.x (2026-09-22) T52 v5 task 4:默认 True → ErrorBrush,False → OkBrush
        // (无 parameter 时直接表达 "flagged=true 时显示错误色")。
        // XAML 绑 IsSubfolderValid(=true 表示有效)时必须传 ConverterParameter="inverse"
        // 翻转:有效(true)→ OkBrush,无效(false)→ ErrorBrush。
        var isFlagged = value is bool b && b;
        if (parameter is string s && s == "inverse") isFlagged = !isFlagged;
        return isFlagged ? ErrorBrush : OkBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
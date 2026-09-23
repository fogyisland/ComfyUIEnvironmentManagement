using System;
using System.Globalization;
using System.Windows.Media;
using ComfyUI.Manager.Converters;
using Xunit;

namespace ComfyUI.Manager.Tests.Converters;

/// <summary>
/// v1.0.0.x (2026-09-22) T52 v5 task 4:Dialog TextBox 边框色指示。
/// 默认模式:bool → ErrorBrush / OkBrush。
/// inverse 模式 (parameter == "inverse"):valid 状态翻转,IsSubfolderValid=true → OkBrush(无红框),false → ErrorBrush(红框提醒)。
/// 测试钉死:Brush 单例引用(不是 new instance),保证 XAML Binding 拿到的是同一个 Brush 实例,跨 XAML sharing 不会触发 "freeze" warning。
/// </summary>
public class BoolToErrorBrushConverterTests
{
    private readonly BoolToErrorBrushConverter _converter = new();

    [Fact]
    public void Convert_True_ReturnsErrorBrush()
    {
        var result = _converter.Convert(true, typeof(object), null, CultureInfo.InvariantCulture);
        Assert.Same(BoolToErrorBrushConverter.ErrorBrush, result);
    }

    [Fact]
    public void Convert_False_ReturnsOkBrush()
    {
        var result = _converter.Convert(false, typeof(object), null, CultureInfo.InvariantCulture);
        Assert.Same(BoolToErrorBrushConverter.OkBrush, result);
    }

    [Fact]
    public void Convert_True_Inverse_ReturnsOkBrush()
    {
        // inverse:valid=True → OkBrush,False → ErrorBrush
        var result = _converter.Convert(true, typeof(object), "inverse", CultureInfo.InvariantCulture);
        Assert.Same(BoolToErrorBrushConverter.OkBrush, result);
    }

    [Fact]
    public void Convert_False_Inverse_ReturnsErrorBrush()
    {
        var result = _converter.Convert(false, typeof(object), "inverse", CultureInfo.InvariantCulture);
        Assert.Same(BoolToErrorBrushConverter.ErrorBrush, result);
    }
}
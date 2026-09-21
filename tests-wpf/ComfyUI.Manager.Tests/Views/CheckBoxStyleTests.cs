using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

/// <summary>
/// v1.0.0.x (2026-09-19):Bug B 修复回归测试 ——
/// 验证 Theme.xaml 隐式 CheckBox style 含 ControlTemplate + DynamicResource brush 引用,
/// 确保 Dark chrome 不再回退到 win Aero2 默认值。
/// </summary>
public sealed class CheckBoxStyleTests
{
    private const string ThemeXamlRelativePath =
        @"src-wpf\ComfyUI.Manager\Resources\Theme.xaml";

    [Fact]
    public void ImplicitCheckBoxStyle_HasControlTemplateOverride_NoHardcodedColors()
    {
        // 静态 grep 守门 ——
        // Theme.xaml 隐式 CheckBox style 必须含 ControlTemplate + DynamicResource 引用,
        // 不能含 hardcoded color (回归 user-decision "Dark UI 不能用 hardcoded 黑/白")。
        // Scope: 只 grep CheckBox Style block 内部,避免 ToggleButton / RadioButton 注释里的对比度
        // 描述文字("Background = #FFFFFF")假阳。
        var themePath = ResolveRepoRelativePath(ThemeXamlRelativePath);
        var content = File.ReadAllText(themePath);
        var styleBlock = ExtractImplicitCheckBoxStyleBlock(content);
        Assert.NotNull(styleBlock);

        // 1. 必须含 ControlTemplate
        Assert.Contains("TargetType=\"{x:Type CheckBox}\"", styleBlock);
        Assert.Contains("<ControlTemplate TargetType=\"{x:Type CheckBox}\">", styleBlock);

        // 2. 必须引用 DynamicResource 关键 brush
        Assert.Contains("{DynamicResource ButtonBorderBrush}", styleBlock);
        Assert.Contains("{DynamicResource PrimaryBrush}", styleBlock);
        Assert.Contains("{DynamicResource OnPrimaryBrush}", styleBlock);
        Assert.Contains("{DynamicResource PrimaryVariantBrush}", styleBlock);

        // 3. Style block 内部不能含 hardcoded color 字面 (Setter/Trigger value)
        var lowercase = styleBlock.ToLowerInvariant();
        Assert.DoesNotContain("white", lowercase);
        Assert.DoesNotContain("black", lowercase);
        Assert.DoesNotContain("#ffffff", lowercase);
        Assert.DoesNotContain("#000000", lowercase);

        // 4. 必须含 Box + Checkmark 关键 element
        Assert.Contains("x:Name=\"Box\"", styleBlock);
        Assert.Contains("x:Name=\"Checkmark\"", styleBlock);
    }

    /// <summary>
    /// 提取 Theme.xaml 隐式 CheckBox style block (从 `<Style TargetType="{x:Type CheckBox}">`
    /// 到下一个 `</Style>` 结束的 XML 文本)。注释里的同款 `</Style>` 标签会干扰 naive match,
    /// 所以用 depth counter 找真正的 Style element 结束。
    /// </summary>
    private static string ExtractImplicitCheckBoxStyleBlock(string fileContent)
    {
        const string startMarker = "<Style TargetType=\"{x:Type CheckBox}\">";
        var startIdx = fileContent.IndexOf(startMarker, StringComparison.Ordinal);
        if (startIdx < 0) return null;

        // 从 start marker 末尾开始扫描,数 <Style ...> / </Style> 平衡
        var scanFrom = startIdx + startMarker.Length;
        var depth = 1;
        var pos = scanFrom;
        while (pos < fileContent.Length && depth > 0)
        {
            var openIdx = fileContent.IndexOf("<Style", pos, StringComparison.Ordinal);
            var closeIdx = fileContent.IndexOf("</Style>", pos, StringComparison.Ordinal);
            if (closeIdx < 0) break;
            if (openIdx >= 0 && openIdx < closeIdx)
            {
                depth++;
                pos = openIdx + 1;
            }
            else
            {
                depth--;
                pos = closeIdx + "</Style>".Length;
            }
        }
        if (depth != 0) return null;
        return fileContent.Substring(startIdx, pos - startIdx);
    }

    [Fact]
    public void ImplicitCheckBox_UncheckedState_InstantiatesWithoutThrowing_Dark()
    {
        // STA-load 守门 ——
        // 验证 Dark palette 加载后,裸 CheckBox 实例化 + measure + arrange 不抛。
        StaFact.RunOnSTA(() =>
        {
            WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark);
            var cb = new CheckBox { Content = "test" };
            cb.Measure(new Size(200, 50));
            cb.Arrange(new Rect(0, 0, 200, 50));
            cb.UpdateLayout();
            Assert.NotNull(cb);
            Assert.Equal(false, cb.IsChecked);
        });
    }

    [Fact]
    public void ImplicitCheckBox_CheckedState_InstantiatesWithoutThrowing_Dark()
    {
        StaFact.RunOnSTA(() =>
        {
            WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark);
            var cb = new CheckBox { Content = "selected", IsChecked = true };
            cb.Measure(new Size(200, 50));
            cb.Arrange(new Rect(0, 0, 200, 50));
            cb.UpdateLayout();
            Assert.Equal(true, cb.IsChecked);
        });
    }

    [Fact]
    public void ImplicitCheckBox_IndeterminateState_InstantiatesWithoutThrowing_Dark()
    {
        // 三态 (bool?) 验证 ——
        // 镜像 ToggleButton 未覆盖 Indeterminate,但 CheckBox.IsChecked 是 bool?,
        // Trigger Value="{x:Null}" 命中三态。需要测试无 XAML parse 错误。
        StaFact.RunOnSTA(() =>
        {
            WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark);
            var cb = new CheckBox { IsChecked = null };
            cb.Measure(new Size(200, 50));
            cb.Arrange(new Rect(0, 0, 200, 50));
            cb.UpdateLayout();
            Assert.Null(cb.IsChecked);
        });
    }

    private static string ResolveRepoRelativePath(string relativePath)
    {
        // test assembly location → repo root → target file
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Combine(dir, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        throw new FileNotFoundException(
            $"Cannot resolve {relativePath} from {AppContext.BaseDirectory}");
    }
}
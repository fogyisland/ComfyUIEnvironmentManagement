using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

/// <summary>
/// <c>Views/Converters.cs</c> 里此前<b>完全没有测试引用</b>的 16 个转换器的覆盖。
///
/// <para>盘点结论(2026-12-03):<c>Converters/</c> 目录有 7 个转换器被测,而
/// <c>Views/Converters.cs</c> 里这 16 个一个都没被引用 —— 这些转换器全部挂在
/// <c>Theme.xaml</c> 的 <c>StaticResource</c> 上,一旦语义写反(例如
/// <c>true → Visible</c> 写成 <c>true → Collapsed</c>),界面不会有任何报错,
/// 只会「该显示的东西不见了」,只能靠肉眼发现。</para>
///
/// <para>断言刻意写成<b>能区分实现</b>的形态:正向与反向各测一次、非布尔 / 非整数 /
/// null 等边界输入各测一次 —— 只断言「返回 Visible 或 Collapsed」这种没有区分力的
/// 断言等于没有断言。</para>
/// </summary>
public class ViewConvertersCoverageTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ── NotBoolConverter ───────────────────────────────────────────────────

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NotBool_Inverts(bool input, bool expected)
    {
        Assert.Equal(expected, NotBoolConverter.Instance.Convert(input, typeof(bool), null, Inv));
        Assert.Equal(expected, NotBoolConverter.Instance.ConvertBack(input, typeof(bool), null, Inv));
    }

    [Fact]
    public void NotBool_NonBool_ReturnsUnsetValue()
    {
        Assert.Equal(DependencyProperty.UnsetValue,
            NotBoolConverter.Instance.Convert("x", typeof(bool), null, Inv));
    }

    // ── NullToVisibility / InverseNullToVisibility ─────────────────────────

    [Fact]
    public void NullToVisibility_NullCollapsed_NonNullVisible()
    {
        Assert.Equal(Visibility.Collapsed, NullToVisibilityConverter.Instance.Convert(null, typeof(Visibility), null, Inv));
        // 空字符串不是 null —— 这个转换器只判 null
        Assert.Equal(Visibility.Visible, NullToVisibilityConverter.Instance.Convert("", typeof(Visibility), null, Inv));
        Assert.Equal(Visibility.Visible, NullToVisibilityConverter.Instance.Convert("x", typeof(Visibility), null, Inv));
    }

    [Fact]
    public void InverseNullToVisibility_IsExactOpposite()
    {
        Assert.Equal(Visibility.Visible, InverseNullToVisibilityConverter.Instance.Convert(null, typeof(Visibility), null, Inv));
        Assert.Equal(Visibility.Collapsed, InverseNullToVisibilityConverter.Instance.Convert("", typeof(Visibility), null, Inv));
    }

    [Fact]
    public void NullToVisibility_ConvertBack_Throws()
    {
        Assert.Throws<NotSupportedException>(
            () => NullToVisibilityConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
        Assert.Throws<NotSupportedException>(
            () => InverseNullToVisibilityConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
    }

    // ── BoolToVisibility / InverseBoolToVisibility ─────────────────────────

    [Theory]
    [InlineData(true, Visibility.Visible, Visibility.Collapsed)]
    [InlineData(false, Visibility.Collapsed, Visibility.Visible)]
    public void BoolToVisibility_AndInverse(bool input, Visibility direct, Visibility inverse)
    {
        Assert.Equal(direct, ComfyUI.Manager.Views.BoolToVisibilityConverter.Instance.Convert(input, typeof(Visibility), null, Inv));
        Assert.Equal(inverse, InverseBoolToVisibilityConverter.Instance.Convert(input, typeof(Visibility), null, Inv));
    }

    [Fact]
    public void BoolToVisibility_NonBool_IsTreatedAsFalse()
    {
        // 两个实现都是「只有真 bool true 才算 true」,非 bool 一律按 false 处理。
        Assert.Equal(Visibility.Collapsed,
            ComfyUI.Manager.Views.BoolToVisibilityConverter.Instance.Convert("true", typeof(Visibility), null, Inv));
        Assert.Equal(Visibility.Visible,
            InverseBoolToVisibilityConverter.Instance.Convert("true", typeof(Visibility), null, Inv));
        Assert.Equal(Visibility.Collapsed,
            ComfyUI.Manager.Views.BoolToVisibilityConverter.Instance.Convert(null, typeof(Visibility), null, Inv));
    }

    [Fact]
    public void BoolToVisibility_ConvertBack_Throws()
    {
        Assert.Throws<NotSupportedException>(
            () => ComfyUI.Manager.Views.BoolToVisibilityConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
        Assert.Throws<NotSupportedException>(
            () => InverseBoolToVisibilityConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
    }

    // ── InverseBoolConverter ───────────────────────────────────────────────

    [Fact]
    public void InverseBool_InvertsAndDefaultsFalse()
    {
        var sut = new InverseBoolConverter();
        Assert.Equal(false, sut.Convert(true, typeof(bool), null, Inv));
        Assert.Equal(true, sut.Convert(false, typeof(bool), null, Inv));
        // 非 bool → false(不是 UnsetValue,实现如此)
        Assert.Equal(false, sut.Convert("x", typeof(bool), null, Inv));
        Assert.Equal(false, sut.ConvertBack(true, typeof(bool), null, Inv));
    }

    // ── ZeroCountToVisibility / Inverse ────────────────────────────────────

    [Theory]
    [InlineData(0, Visibility.Visible, Visibility.Collapsed)]
    [InlineData(1, Visibility.Collapsed, Visibility.Visible)]
    [InlineData(42, Visibility.Collapsed, Visibility.Visible)]
    public void ZeroCountToVisibility(int count, Visibility zero, Visibility inverse)
    {
        Assert.Equal(zero, ZeroCountToVisibilityConverter.Instance.Convert(count, typeof(Visibility), null, Inv));
        Assert.Equal(inverse, InverseZeroCountToVisibilityConverter.Instance.Convert(count, typeof(Visibility), null, Inv));
    }

    [Fact]
    public void ZeroCountToVisibility_NonInt_CountsAsZero()
    {
        Assert.Equal(Visibility.Visible, ZeroCountToVisibilityConverter.Instance.Convert("3", typeof(Visibility), null, Inv));
        Assert.Equal(Visibility.Collapsed, InverseZeroCountToVisibilityConverter.Instance.Convert("3", typeof(Visibility), null, Inv));
    }

    // ── StringNotEmptyToVisibility ─────────────────────────────────────────

    [Theory]
    [InlineData(null, Visibility.Collapsed)]
    [InlineData("", Visibility.Collapsed)]
    [InlineData(" ", Visibility.Visible)]   // 只判 IsNullOrEmpty,空白串算「有内容」
    [InlineData("x", Visibility.Visible)]
    public void StringNotEmptyToVisibility(string? input, Visibility expected)
    {
        Assert.Equal(expected, StringNotEmptyToVisibilityConverter.Instance.Convert(input, typeof(Visibility), null, Inv));
    }

    [Fact]
    public void StringNotEmptyToVisibility_NonString_Collapsed()
    {
        Assert.Equal(Visibility.Collapsed,
            StringNotEmptyToVisibilityConverter.Instance.Convert(42, typeof(Visibility), null, Inv));
    }

    // ── BoolToEntryCountText(IMultiValueConverter) ─────────────────────────

    [Fact]
    public void BoolToEntryCountText_FormatsCountOrLoading()
    {
        var sut = BoolToEntryCountTextConverter.Instance;

        Assert.Equal("加载中…", sut.Convert(new object[] { false, 0 }, typeof(string), null, Inv));
        Assert.Equal("加载中…", sut.Convert(new object[] { false, 7 }, typeof(string), null, Inv));
        Assert.Equal("共 7 个节点", sut.Convert(new object[] { true, 7 }, typeof(string), null, Inv));
        // 第二个值不是 int → 按 0
        Assert.Equal("共 0 个节点", sut.Convert(new object[] { true, "7" }, typeof(string), null, Inv));
        // 缺第二个值 → 按 0
        Assert.Equal("共 0 个节点", sut.Convert(new object[] { true }, typeof(string), null, Inv));
    }

    [Fact]
    public void BoolToEntryCountText_ConvertBack_Throws()
    {
        Assert.Throws<NotSupportedException>(() =>
            BoolToEntryCountTextConverter.Instance.ConvertBack(null, new[] { typeof(bool) }, null, Inv));
    }

    // ── CardSourceVisibility ───────────────────────────────────────────────

    [Fact]
    public void CardSourceVisibility_MatchesParameterOrdinal()
    {
        var sut = CardSourceVisibilityConverter.Instance;

        Assert.Equal(Visibility.Visible, sut.Convert("Local", typeof(Visibility), "Local", Inv));
        Assert.Equal(Visibility.Collapsed, sut.Convert("Local", typeof(Visibility), "CivitAi", Inv));
        // Ordinal:大小写不同即不相等
        Assert.Equal(Visibility.Collapsed, sut.Convert("local", typeof(Visibility), "Local", Inv));
        // null value 或 null parameter → Collapsed
        Assert.Equal(Visibility.Collapsed, sut.Convert(null, typeof(Visibility), "Local", Inv));
        Assert.Equal(Visibility.Collapsed, sut.Convert("Local", typeof(Visibility), null, Inv));
    }

    [Fact]
    public void CardSourceVisibility_ConvertBack_ReturnsDoNothing()
    {
        Assert.Equal(Binding.DoNothing,
            CardSourceVisibilityConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
    }

    // ── DescriptionPreview ─────────────────────────────────────────────────

    [Fact]
    public void DescriptionPreview_StripsTagsAndDecodesEntities()
    {
        var sut = DescriptionPreviewConverter.Instance;

        Assert.Equal("Hello world",
            sut.Convert("<p>Hello <b>world</b></p>", typeof(string), null, Inv));
        Assert.Equal("a&b", sut.Convert("a&amp;b", typeof(string), null, Inv));
        Assert.Equal("<x>", sut.Convert("&lt;x&gt;", typeof(string), null, Inv));
        Assert.Equal("\"q\"", sut.Convert("&quot;q&quot;", typeof(string), null, Inv));
        Assert.Equal("'ap'", sut.Convert("&#39;ap&#39;", typeof(string), null, Inv));
        Assert.Equal("a b", sut.Convert("a&nbsp;b", typeof(string), null, Inv));
    }

    [Fact]
    public void DescriptionPreview_NullOrWhitespace_ReturnsEmpty()
    {
        var sut = DescriptionPreviewConverter.Instance;
        Assert.Equal("", sut.Convert(null, typeof(string), null, Inv));
        Assert.Equal("", sut.Convert("", typeof(string), null, Inv));
        Assert.Equal("", sut.Convert("   \n\t ", typeof(string), null, Inv));
    }

    [Fact]
    public void DescriptionPreview_TruncatesAtWordBoundaryWithEllipsis()
    {
        var sut = DescriptionPreviewConverter.Instance;

        // 100 个 "ab",共 299 字符;默认 120 → 在最后一个空格处截断 + "…"
        var words = string.Join(" ", Enumerable.Repeat("ab", 100));
        var result = (string)sut.Convert(words, typeof(string), null, Inv);
        Assert.EndsWith("…", result);
        Assert.Equal(120, result.Length);
        Assert.DoesNotContain("  ", result);

        // 无空格的长串:硬截到 120 + "…"
        var noSpaces = new string('x', 200);
        var hard = (string)sut.Convert(noSpaces, typeof(string), null, Inv);
        Assert.Equal(121, hard.Length);
        Assert.EndsWith("…", hard);

        // 不超长 → 原样返回(不加省略号)
        Assert.Equal("short", sut.Convert("short", typeof(string), null, Inv));
    }

    [Fact]
    public void DescriptionPreview_HonorsParameterMaxLength()
    {
        var sut = DescriptionPreviewConverter.Instance;
        var text = new string('x', 200);

        Assert.Equal(11, ((string)sut.Convert(text, typeof(string), "10", Inv)).Length);   // 10 + "…"
        Assert.Equal(11, ((string)sut.Convert(text, typeof(string), 10, Inv)).Length);
        // 非法 / 非正参数 → 回落默认 120
        Assert.Equal(121, ((string)sut.Convert(text, typeof(string), "abc", Inv)).Length);
        Assert.Equal(121, ((string)sut.Convert(text, typeof(string), 0, Inv)).Length);
    }

    [Fact]
    public void DescriptionPreview_ConvertBack_ReturnsDoNothing()
    {
        Assert.Equal(Binding.DoNothing,
            DescriptionPreviewConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
    }

    // ── WorkflowSource 徽章 ────────────────────────────────────────────────

    [Theory]
    [InlineData(WorkflowSourceKind.CommunityJson, "社区")]
    [InlineData(WorkflowSourceKind.CivitAi, "CivitAI")]
    [InlineData(WorkflowSourceKind.OpenArt, "OpenArt")]
    public void WorkflowSourceBadgeText_MapsEachKind(WorkflowSourceKind kind, string expected)
    {
        Assert.Equal(expected, WorkflowSourceBadgeTextConverter.Instance.Convert(kind, typeof(string), null, Inv));
    }

    [Fact]
    public void WorkflowSourceBadgeText_Unknown_ReturnsQuestionMark()
    {
        Assert.Equal("?", WorkflowSourceBadgeTextConverter.Instance.Convert((WorkflowSourceKind)999, typeof(string), null, Inv));
        Assert.Equal("?", WorkflowSourceBadgeTextConverter.Instance.Convert(null, typeof(string), null, Inv));
    }

    [Fact]
    public void WorkflowSourceBadgeBrush_ReturnsBrushForEveryKind()
    {
        foreach (var kind in Enum.GetValues<WorkflowSourceKind>().Append((WorkflowSourceKind)(-1)))
        {
            var brush = WorkflowSourceBadgeBrushConverter.Instance.Convert(kind, typeof(Brush), null, Inv);
            Assert.IsAssignableFrom<Brush>(brush);
        }
    }

    [Fact]
    public void WorkflowSourceBadgeConverters_ConvertBack_Throw()
    {
        Assert.Throws<NotSupportedException>(
            () => WorkflowSourceBadgeBrushConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
        Assert.Throws<NotSupportedException>(
            () => WorkflowSourceBadgeTextConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
    }

    // ── SeverityToBrush ────────────────────────────────────────────────────

    [Fact]
    public void SeverityToBrush_ReturnsBrushForEverySeverity()
    {
        foreach (var severity in Enum.GetValues<ErrorSeverity>().Append((ErrorSeverity)(-1)))
        {
            var brush = SeverityToBrushConverter.Instance.Convert(severity, typeof(Brush), null, Inv);
            Assert.IsAssignableFrom<Brush>(brush);
        }
    }

    [Fact]
    public void SeverityToBrush_ConvertBack_Throws()
    {
        Assert.Throws<NotSupportedException>(
            () => SeverityToBrushConverter.Instance.ConvertBack(null, typeof(object), null, Inv));
    }

    // ── BoolToBrush(注册在 Theme.xaml 但当前无 XAML 引用) ─────────────────

    [Fact]
    public void BoolToBrush_ReturnsDifferentBrushesForTrueAndFalse()
    {
        var sut = new BoolToBrushConverter();
        var active = (SolidColorBrush)sut.Convert(true, typeof(Brush), null, Inv);
        var inactive = (SolidColorBrush)sut.Convert(false, typeof(Brush), null, Inv);
        Assert.NotEqual(active.Color, inactive.Color);
    }
}

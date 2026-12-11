using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using ComfyUI.Manager.Converters;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.Converters;

/// <summary>
/// <c>Converters/</c> 目录下<b>零测试引用</b>的 8 个转换器的行为覆盖
/// (2026-12-04 扫描 <c>src-wpf</c> 全部 public 类型 + <c>tests-wpf</c> 整词匹配得出)。
///
/// <para>为什么这些值得单独测:它们全部挂在 <c>Theme.xaml</c> 的 <c>StaticResource</c> 上,
/// 语义写反(例如 <c>true → Visible</c> 写成 <c>true → Collapsed</c>)时<b>不会有任何报错</b>,
/// 界面表现只是「该显示的东西不见了」—— 只能靠肉眼发现。</para>
///
/// <para>断言刻意写成<b>能区分实现</b>的形态:正向/反向各测一次,非布尔、null、
/// 参数缺失、参数含多个分隔符等边界输入各测一次。只断言「返回 true 或 false」
/// 这种没有区分力的断言等于没有断言。</para>
/// </summary>
public class ConverterFolderCoverageTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ── AndBoolMultiConverter ───────────────────────────────────────────────
    // 用途:Settings 代理段 IsEnabled = HttpProxyEnabled AND !HttpProxyUseSystemProxy

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void AndBool_SingleValue_MirrorsThatValue(bool input, bool expected)
    {
        var c = new AndBoolMultiConverter();
        Assert.Equal(expected, (bool)c.Convert(new object[] { input }, typeof(bool), null, Inv));
    }

    [Fact]
    public void AndBool_AllTrue_True_AnyFalse_False()
    {
        var c = new AndBoolMultiConverter();
        Assert.True((bool)c.Convert(new object[] { true, true, true }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { true, false, true }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { false, false }, typeof(bool), null, Inv));
    }

    [Fact]
    public void AndBool_NonBoolOrNull_False()
    {
        // 非 bool 一律当 false —— 字符串 "true" 不等于 true
        var c = new AndBoolMultiConverter();
        Assert.False((bool)c.Convert(new object[] { "true" }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { 1 }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { null! }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { true, null! }, typeof(bool), null, Inv));
    }

    [Fact]
    public void AndBool_NullValuesArray_False()
    {
        var c = new AndBoolMultiConverter();
        Assert.False((bool)c.Convert(null!, typeof(bool), null, Inv));
    }

    [Fact]
    public void AndBool_EmptyValuesArray_VacuousTrue()
    {
        // 当前实现:空数组不进入 foreach → 返回 true(空 AND 的数学定义)。
        // 钉住它是为了让「有人改成 false」必须是一次显式决策,而不是无声的语义漂移。
        var c = new AndBoolMultiConverter();
        Assert.True((bool)c.Convert(Array.Empty<object>(), typeof(bool), null, Inv));
    }

    [Fact]
    public void AndBool_ConvertBack_AllDoNothing_AndLengthMatchesTargetTypes()
    {
        var c = new AndBoolMultiConverter();
        var back = c.ConvertBack(true, new[] { typeof(bool), typeof(bool), typeof(bool) }, null, Inv);
        Assert.Equal(3, back.Length);
        Assert.All(back, v => Assert.Equal(Binding.DoNothing, v));
    }

    // ── BoolToTextConverter ─────────────────────────────────────────────────
    // ConverterParameter 形如 "trueText|falseText"

    [Fact]
    public void BoolToText_UsesParameterPair()
    {
        var c = new BoolToTextConverter();
        Assert.Equal("存在", (string)c.Convert(true, typeof(string), "存在|不存在", Inv));
        Assert.Equal("不存在", (string)c.Convert(false, typeof(string), "存在|不存在", Inv));
    }

    [Fact]
    public void BoolToText_NonTrueValue_TakesFalseBranch()
    {
        var c = new BoolToTextConverter();
        Assert.Equal("否", (string)c.Convert(null, typeof(string), "是|否", Inv));
        Assert.Equal("否", (string)c.Convert("true", typeof(string), "是|否", Inv));
        Assert.Equal("否", (string)c.Convert(1, typeof(string), "是|否", Inv));
    }

    [Fact]
    public void BoolToText_MissingParameter_FallsBackToEmptyTrueAndLiteralFalse()
    {
        var c = new BoolToTextConverter();
        // parameter 为 null → 空串 → Split 得 [""] → trueText="" 、falseText="false"
        Assert.Equal("", (string)c.Convert(true, typeof(string), null, Inv));
        Assert.Equal("false", (string)c.Convert(false, typeof(string), null, Inv));
        // 只有一个片段 → falseText 退回 "false"
        Assert.Equal("only", (string)c.Convert(true, typeof(string), "only", Inv));
        Assert.Equal("false", (string)c.Convert(false, typeof(string), "only", Inv));
    }

    [Fact]
    public void BoolToText_SplitsOnFirstPipeOnly()
    {
        var c = new BoolToTextConverter();
        Assert.Equal("A", (string)c.Convert(true, typeof(string), "A|B|C", Inv));
        Assert.Equal("B|C", (string)c.Convert(false, typeof(string), "A|B|C", Inv));
        // "|":两个空片段
        Assert.Equal("", (string)c.Convert(true, typeof(string), "|", Inv));
        Assert.Equal("", (string)c.Convert(false, typeof(string), "|", Inv));
    }

    [Fact]
    public void BoolToText_ConvertBack_DoNothing()
    {
        var c = new BoolToTextConverter();
        Assert.Equal(Binding.DoNothing, c.ConvertBack("x", typeof(string), null, Inv));
    }

    // ── EnumEqualsVisibilityConverter ──────────────────────────────────────
    // 把 enum 值与 ConverterParameter(枚举名字符串)比较,相等 → Visible

    [Fact]
    public void EnumEqualsVisibility_MatchingName_Visible_Mismatch_Collapsed()
    {
        var c = new EnumEqualsVisibilityConverter();
        Assert.Equal(Visibility.Visible,
            (Visibility)c.Convert(MainSection.Dashboard, typeof(Visibility), "Dashboard", Inv));
        Assert.Equal(Visibility.Collapsed,
            (Visibility)c.Convert(MainSection.Dashboard, typeof(Visibility), "Environments", Inv));
    }

    [Fact]
    public void EnumEqualsVisibility_CaseSensitive_ButNumericStringStillParses()
    {
        var c = new EnumEqualsVisibilityConverter();
        // ignoreCase:false —— "dashboard" 不是 "Dashboard"
        Assert.Equal(Visibility.Collapsed,
            (Visibility)c.Convert(MainSection.Dashboard, typeof(Visibility), "dashboard", Inv));
        // Enum.TryParse 接受数字串:"1" 解析成序号 1 的成员 ⇒ 命中
        Assert.Equal(Visibility.Visible,
            (Visibility)c.Convert(MainSection.Environments, typeof(Visibility), "1", Inv));
    }

    [Fact]
    public void EnumEqualsVisibility_NullOrInvalidInput_Collapsed()
    {
        var c = new EnumEqualsVisibilityConverter();
        Assert.Equal(Visibility.Collapsed, (Visibility)c.Convert(null, typeof(Visibility), "Dashboard", Inv));
        Assert.Equal(Visibility.Collapsed, (Visibility)c.Convert(MainSection.Dashboard, typeof(Visibility), null, Inv));
        Assert.Equal(Visibility.Collapsed, (Visibility)c.Convert(MainSection.Dashboard, typeof(Visibility), 42, Inv));
        Assert.Equal(Visibility.Collapsed, (Visibility)c.Convert(MainSection.Dashboard, typeof(Visibility), "NoSuchSection", Inv));
    }

    // ── InvertBoolConverter ─────────────────────────────────────────────────

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void InvertBool_InvertsOnBothDirections(bool input, bool expected)
    {
        var c = new InvertBoolConverter();
        Assert.Equal(expected, (bool)c.Convert(input, typeof(bool), null, Inv));
        Assert.Equal(expected, (bool)c.ConvertBack(input, typeof(bool), null, Inv));
    }

    [Fact]
    public void InvertBool_NonBool_False()
    {
        var c = new InvertBoolConverter();
        Assert.False((bool)c.Convert("true", typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(null!, typeof(bool), null, Inv));
        Assert.False((bool)c.ConvertBack("true", typeof(bool), null, Inv));
        Assert.False((bool)c.ConvertBack(null!, typeof(bool), null, Inv));
    }

    // ── KindChipEqualityMultiConverter ──────────────────────────────────────
    // kind chip 的 RadioButton.IsChecked:values[0]=VM.ActiveChip, values[1]=chip 自身

    [Fact]
    public void KindChip_EqualItems_True_Otherwise_False()
    {
        var c = new KindChipEqualityMultiConverter();
        Assert.True((bool)c.Convert(new object[] { "Checkpoint", "Checkpoint" }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { "Checkpoint", "Lora" }, typeof(bool), null, Inv));
        // 大小写敏感 —— chip id 是枚举名,不该被 "checkpoint" 命中
        Assert.False((bool)c.Convert(new object[] { "Checkpoint", "checkpoint" }, typeof(bool), null, Inv));
    }

    [Fact]
    public void KindChip_WrongArityOrNullItem_False()
    {
        var c = new KindChipEqualityMultiConverter();
        Assert.False((bool)c.Convert(new object[] { "a" }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { "a", "a", "a" }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { null!, "a" }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { "a", null! }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(null!, typeof(bool), null, Inv));
    }

    [Fact]
    public void KindChip_ConvertBack_TwoDoNothing()
    {
        var c = new KindChipEqualityMultiConverter();
        var back = c.ConvertBack(true, new[] { typeof(bool), typeof(bool) }, null, Inv);
        Assert.Equal(2, back.Length);
        Assert.All(back, v => Assert.Equal(Binding.DoNothing, v));
    }

    // ── SectionEqualityToBoolConverter ──────────────────────────────────────

    [Fact]
    public void SectionEquality_MatchesEnumName_True()
    {
        var c = new SectionEqualityToBoolConverter();
        Assert.True((bool)c.Convert(MainSection.Workflows, typeof(bool), "Workflows", Inv));
    }

    [Fact]
    public void SectionEquality_NonMatchOrWrongInput_False()
    {
        var c = new SectionEqualityToBoolConverter();
        Assert.False((bool)c.Convert(MainSection.Workflows, typeof(bool), "workflows", Inv));
        Assert.False((bool)c.Convert(MainSection.Workflows, typeof(bool), "Environments", Inv));
        Assert.False((bool)c.Convert(null!, typeof(bool), "Workflows", Inv));
        Assert.False((bool)c.Convert(MainSection.Workflows, typeof(bool), 42, Inv));
    }

    [Fact]
    public void SectionEquality_ConvertBack_Throws()
    {
        var c = new SectionEqualityToBoolConverter();
        Assert.Throws<NotSupportedException>(() => c.ConvertBack(true, typeof(bool), "Workflows", Inv));
    }

    // ── StringEqualityMultiConverter ────────────────────────────────────────
    // DataTrigger 用:values[0]=VM.ActiveStartStatusEnvId, values[1]=当前 env id

    [Fact]
    public void StringEquality_ComparesFirstTwo_Ordinal()
    {
        var c = new StringEqualityMultiConverter();
        Assert.True((bool)c.Convert(new object[] { "env-1", "env-1" }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { "env-1", "env-2" }, typeof(bool), null, Inv));
        // Ordinal 比较:大小写敏感
        Assert.False((bool)c.Convert(new object[] { "env-1", "ENV-1" }, typeof(bool), null, Inv));
        // 第三个值被忽略 —— 只比前两个
        Assert.True((bool)c.Convert(new object[] { "env-1", "env-1", "other" }, typeof(bool), null, Inv));
    }

    [Fact]
    public void StringEquality_NullHandling()
    {
        var c = new StringEqualityMultiConverter();
        // 两个 null → ToString() 都是 null → 相等
        Assert.True((bool)c.Convert(new object[] { null!, null! }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { null!, "" }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(new object[] { "a" }, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(null!, typeof(bool), null, Inv));
    }

    [Fact]
    public void StringEquality_ConvertBack_TwoDoNothing()
    {
        var c = new StringEqualityMultiConverter();
        var back = c.ConvertBack(true, new[] { typeof(bool), typeof(bool) }, null, Inv);
        Assert.Equal(2, back.Length);
        Assert.All(back, v => Assert.Equal(Binding.DoNothing, v));
    }

    // ── StringNotEmptyToBoolConverter ───────────────────────────────────────

    [Theory]
    [InlineData("x", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("\t\n", false)]
    public void StringNotEmpty_WhitespaceSensitive(string input, bool expected)
    {
        var c = new StringNotEmptyToBoolConverter();
        Assert.Equal(expected, (bool)c.Convert(input, typeof(bool), null, Inv));
    }

    [Fact]
    public void StringNotEmpty_NullOrNonString_False()
    {
        var c = new StringNotEmptyToBoolConverter();
        Assert.False((bool)c.Convert(null, typeof(bool), null, Inv));
        Assert.False((bool)c.Convert(42, typeof(bool), null, Inv));
    }

    [Fact]
    public void StringNotEmpty_ConvertBack_Throws()
    {
        var c = new StringNotEmptyToBoolConverter();
        Assert.Throws<NotSupportedException>(() => c.ConvertBack(true, typeof(bool), null, Inv));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

/// <summary>
/// 徽章 / 横幅 / 状态条的<b>对比度</b>守卫。
///
/// <para>背景走调色板(随主题换色),前景由 <see cref="BadgePalette.PickForeground"/>
/// 按 WCAG 相对亮度在「白 / 近黑」里二选一。这里直接读<b>仓库里真实的两套调色板文件</b>
/// 做静态计算 —— 不依赖 <c>Application.Current</c>,因此不受测试顺序 / 主题加载状态影响,
/// 也不会因为「测试进程里恰好只加载了一套 palette」而给出假绿灯。</para>
///
/// <para>钉住三件事:</para>
/// <list type="number">
///   <item>每个语义 key 在<b>两套</b>调色板里都有定义(VAE → <c>TertiaryBrush</c> 曾两套都没有,
///     静默退化成硬编码橄榄绿);</item>
///   <item>每个语义色配出来的前景,对比度 ≥ <see cref="BadgePalette.MinimumContrastRatio"/>(WCAG AA);</item>
///   <item>写死 <c>Foreground="White"</c> 在<b>每套</b>主题下都至少有一处不达标 ——
///     这条断言记录了「为什么不能图省事写死白字」,若将来调色板全改成深色使它恒真,
///     说明这条约束已经失效,应当重新评估。</item>
/// </list>
/// </summary>
public class BadgePaletteContrastTests
{
    private static readonly Regex XmlComment = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex ColorEntry = new(
        @"<Color\s+x:Key=""(?<key>[A-Za-z0-9_]+)""\s*>\s*(?<value>#[0-9A-Fa-f]{6,8})\s*</Color>",
        RegexOptions.Compiled);

    private static readonly Regex BrushEntry = new(
        @"<SolidColorBrush\s+x:Key=""(?<key>[A-Za-z0-9_]+)""\s+Color=""(?<value>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex StaticRef = new(@"\{StaticResource\s+(?<key>[A-Za-z0-9_]+)\}", RegexOptions.Compiled);

    private static string FindProjectDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ComfyUI.Manager.csproj")))
                return dir.FullName;

            var nested = Path.Combine(dir.FullName, "src-wpf", "ComfyUI.Manager");
            if (File.Exists(Path.Combine(nested, "ComfyUI.Manager.csproj")))
                return nested;
        }
        throw new InvalidOperationException(
            $"[BadgePaletteContrast] 从 {AppContext.BaseDirectory} 向上 12 层找不到 ComfyUI.Manager.csproj。");
    }

    private static string PalettePath(string fileName) => Path.Combine(FindProjectDir(), "Themes", fileName);

    /// <summary>解析一套调色板:x:Key → 颜色(解开 {StaticResource XxxColor} 引用)。</summary>
    private static Dictionary<string, Color> ParsePalette(string fileName)
    {
        var text = XmlComment.Replace(File.ReadAllText(PalettePath(fileName)), string.Empty);

        var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        foreach (Match m in ColorEntry.Matches(text))
            colors[m.Groups["key"].Value] = ParseHex(m.Groups["value"].Value);

        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in BrushEntry.Matches(text))
        {
            var value = m.Groups["value"].Value.Trim();
            if (value.StartsWith("#", StringComparison.Ordinal))
                colors[m.Groups["key"].Value] = ParseHex(value);
            else
                pending[m.Groups["key"].Value] = value;
        }

        // 引用可能指向另一个引用,多解几轮直到收敛(调色板里只有一层,但不假设)。
        for (var pass = 0; pass < 4 && pending.Count > 0; pass++)
        {
            foreach (var key in pending.Keys.ToArray())
            {
                var refMatch = StaticRef.Match(pending[key]);
                if (!refMatch.Success) { pending.Remove(key); continue; }
                if (colors.TryGetValue(refMatch.Groups["key"].Value, out var resolved))
                {
                    colors[key] = resolved;
                    pending.Remove(key);
                }
            }
        }

        return colors;
    }

    private static Color ParseHex(string hex)
    {
        var v = hex.TrimStart('#');
        if (v.Length == 6)
            return Color.FromRgb(
                Convert.ToByte(v.Substring(0, 2), 16),
                Convert.ToByte(v.Substring(2, 2), 16),
                Convert.ToByte(v.Substring(4, 2), 16));
        if (v.Length == 8)
            return Color.FromArgb(
                Convert.ToByte(v.Substring(0, 2), 16),
                Convert.ToByte(v.Substring(2, 2), 16),
                Convert.ToByte(v.Substring(4, 2), 16),
                Convert.ToByte(v.Substring(6, 2), 16));
        throw new FormatException($"无法解析颜色 {hex}");
    }

    /// <summary>所有「语义 → 调色板 key」映射(含各枚举的未知值,覆盖 default 分支)。</summary>
    private static List<(string Label, BadgePalette.Spec Spec)> AllSpecs()
    {
        var list = new List<(string, BadgePalette.Spec)>();
        foreach (var k in Enum.GetValues<ModelKind>().Append((ModelKind)(-1)))
            list.Add(($"ModelKind.{k}", BadgePalette.ForModelKind(k)));
        foreach (var k in Enum.GetValues<ModelNsfwKind>().Append((ModelNsfwKind)(-1)))
            list.Add(($"ModelNsfwKind.{k}", BadgePalette.ForModelNsfw(k)));
        foreach (var k in Enum.GetValues<WorkflowSourceKind>().Append((WorkflowSourceKind)(-1)))
            list.Add(($"WorkflowSourceKind.{k}", BadgePalette.ForWorkflowSource(k)));
        foreach (var k in Enum.GetValues<ErrorSeverity>().Append((ErrorSeverity)(-1)))
            list.Add(($"ErrorSeverity.{k}", BadgePalette.ForSeverity(k)));
        foreach (var k in Enum.GetValues<BaseEnvStatus>())
            list.Add(($"BaseEnvStatus.{k}", BadgePalette.ForBaseEnvStatus(k)));
        return list;
    }

    // ── 对比度数学本身的正确性 ─────────────────────────────────────────────

    [Fact]
    public void ContrastRatio_WhiteOnBlack_Is21()
    {
        var ratio = BadgePalette.ContrastRatio(Colors.White, Colors.Black);
        Assert.Equal(21.0, ratio, precision: 2);
    }

    [Fact]
    public void ContrastRatio_SameColor_Is1()
    {
        var c = Color.FromRgb(0x2F, 0x6F, 0x62);
        Assert.Equal(1.0, BadgePalette.ContrastRatio(c, c), precision: 6);
    }

    [Fact]
    public void RelativeLuminance_MatchesKnownAnchors()
    {
        Assert.Equal(0.0, BadgePalette.RelativeLuminance(Colors.Black), precision: 6);
        Assert.Equal(1.0, BadgePalette.RelativeLuminance(Colors.White), precision: 6);
    }

    [Fact]
    public void PickForeground_ChoosesHigherContrastCandidate()
    {
        // 浅底 → 必须选近黑
        var light = Color.FromRgb(0xFB, 0xF0, 0xDC);
        Assert.Equal(BadgePalette.DarkForeground, BadgePalette.PickForeground(light));

        // 深底 → 必须选白
        var dark = Color.FromRgb(0x2A, 0x2A, 0x2F);
        Assert.Equal(BadgePalette.WhiteForeground, BadgePalette.PickForeground(dark));

        // 自检:选出来的那个确实是两者里对比度更高的
        foreach (var bg in new[] { light, dark, Color.FromRgb(0x6B, 0x66, 0x60), Color.FromRgb(0x9A, 0x95, 0x8E) })
        {
            var picked = BadgePalette.PickForeground(bg);
            var other = picked == BadgePalette.WhiteForeground ? BadgePalette.DarkForeground : BadgePalette.WhiteForeground;
            Assert.True(
                BadgePalette.ContrastRatio(bg, picked) >= BadgePalette.ContrastRatio(bg, other),
                $"背景 {bg}:选中的前景 {picked} 对比度反而更低。");
        }
    }

    /// <summary>
    /// 🔴 回归:「白 / 近黑」两个候选在背景亮度 L∈(0.1833, 0.2205) 时<b>都</b>达不到 4.5:1,
    /// 而 Light 的 <c>WarningBrush</c>(#B4700A,L≈0.213)正好落在这个死角 ——
    /// 实测白字 3.99:1、界面近黑 #1A1917 4.40:1。深色候选必须是<b>纯黑</b>(L=0)才能消除死角。
    /// </summary>
    [Fact]
    public void PickForeground_CoversDeadZoneWhereNeitherWhiteNorNearBlackPasses()
    {
        var bg = Color.FromRgb(0xB4, 0x70, 0x0A);   // Palette.Light WarningBrush
        var nearBlack = Color.FromRgb(0x1A, 0x19, 0x17);  // OnSurfaceColor(浅色主题正文色)

        Assert.True(BadgePalette.ContrastRatio(bg, BadgePalette.WhiteForeground) < BadgePalette.MinimumContrastRatio,
            "前提失效:白字在这个背景上已经达标,死角不存在了。");
        Assert.True(BadgePalette.ContrastRatio(bg, nearBlack) < BadgePalette.MinimumContrastRatio,
            "前提失效:近黑在这个背景上已经达标,死角不存在了。");

        var picked = BadgePalette.PickForeground(bg);
        var ratio = BadgePalette.ContrastRatio(bg, picked);
        Assert.True(ratio >= BadgePalette.MinimumContrastRatio,
            $"死角背景 {bg} 选出的前景 {picked} 对比度只有 {ratio:F2}:1。");
    }

    // ── 主题级不变量 ───────────────────────────────────────────────────────
    [Theory]
    [InlineData("Palette.Light.xaml")]
    [InlineData("Palette.Dark.xaml")]
    public void EveryBadgeSpec_KeyIsDefinedInPalette(string paletteFile)
    {
        var colors = ParsePalette(paletteFile);
        var missing = AllSpecs()
            .Where(x => !colors.ContainsKey(x.Spec.Key))
            .Select(x => $"{x.Label} → {x.Spec.Key}")
            .Distinct()
            .ToArray();

        Assert.True(missing.Length == 0,
            $"[BadgePaletteContrast] {paletteFile} 缺少这些语义 key(会静默走 fallback 硬编码色):\n  "
            + string.Join("\n  ", missing));
    }

    [Theory]
    [InlineData("Palette.Light.xaml")]
    [InlineData("Palette.Dark.xaml")]
    public void EveryBadgeSpec_ForegroundMeetsMinimumContrast(string paletteFile)
    {
        var colors = ParsePalette(paletteFile);
        var failures = new List<string>();

        foreach (var (label, spec) in AllSpecs())
        {
            if (!colors.TryGetValue(spec.Key, out var bg)) continue; // 由上一条守卫负责
            var fg = BadgePalette.PickForeground(bg);
            var ratio = BadgePalette.ContrastRatio(bg, fg);
            if (ratio < BadgePalette.MinimumContrastRatio)
                failures.Add($"{label}: 背景 {spec.Key}={bg} 前景 {fg} 对比度 {ratio:F2}:1");
        }

        Assert.True(failures.Count == 0,
            $"[BadgePaletteContrast] {paletteFile} 下这些徽章前景对比度低于 {BadgePalette.MinimumContrastRatio}:1:\n  "
            + string.Join("\n  ", failures));
    }

    /// <summary>
    /// 记录「为什么不能写死白字」:每套主题下都至少有一个语义色配白字不达标。
    /// 若这条恒真,说明调色板已全深色、白字其实安全 —— 那时应当重新评估这条约束。
    /// </summary>
    [Theory]
    [InlineData("Palette.Light.xaml")]
    [InlineData("Palette.Dark.xaml")]
    public void HardcodedWhite_IsNotSafeInEitherTheme(string paletteFile)
    {
        var colors = ParsePalette(paletteFile);
        var unsafeSpecs = AllSpecs()
            .Where(x => colors.TryGetValue(x.Spec.Key, out var bg)
                        && BadgePalette.ContrastRatio(bg, BadgePalette.WhiteForeground) < BadgePalette.MinimumContrastRatio)
            .Select(x => $"{x.Label}({x.Spec.Key})")
            .Distinct()
            .ToArray();

        Assert.True(unsafeSpecs.Length > 0,
            $"[BadgePaletteContrast] {paletteFile} 下所有语义色配白字都达标了 —— "
            + "「白字硬编码」这条约束已失效,请重新评估 PickForeground 是否还有必要。");
    }

    // ── 语义映射本身的正确性(区分实现) ─────────────────────────────────────

    [Fact]
    public void ModelKindVae_MapsToTertiaryBrush_WhichExistsInBothPalettes()
    {
        var spec = BadgePalette.ForModelKind(ModelKind.VAE);
        Assert.Equal("TertiaryBrush", spec.Key);

        foreach (var palette in new[] { "Palette.Light.xaml", "Palette.Dark.xaml" })
        {
            var colors = ParsePalette(palette);
            Assert.True(colors.ContainsKey("TertiaryBrush"),
                $"{palette} 缺 TertiaryBrush —— VAE 徽章会静默退化成 fallback 橄榄绿。");
        }
    }

    [Fact]
    public void BaseEnvStatus_MapsToDistinctSemanticColors()
    {
        Assert.Equal("SurfaceVariantBrush", BadgePalette.ForBaseEnvStatus(BaseEnvStatus.Pending).Key);
        Assert.Equal("SurfaceVariantBrush", BadgePalette.ForBaseEnvStatus(BaseEnvStatus.Cancelled).Key);
        Assert.Equal("WarningContainerBrush", BadgePalette.ForBaseEnvStatus(BaseEnvStatus.Running).Key);
        Assert.Equal("SuccessBrush", BadgePalette.ForBaseEnvStatus(BaseEnvStatus.Succeeded).Key);
        Assert.Equal("ErrorBrush", BadgePalette.ForBaseEnvStatus(BaseEnvStatus.Failed).Key);
    }

    [Fact]
    public void Severity_MapsInfoToPrimary_AndCriticalToErrorVariant()
    {
        Assert.Equal("PrimaryBrush", BadgePalette.ForSeverity(ErrorSeverity.Info).Key);
        Assert.Equal("WarningBrush", BadgePalette.ForSeverity(ErrorSeverity.Warn).Key);
        Assert.Equal("ErrorBrush", BadgePalette.ForSeverity(ErrorSeverity.Error).Key);
        Assert.Equal("ErrorVariantBrush", BadgePalette.ForSeverity(ErrorSeverity.Critical).Key);
    }

    /// <summary>反向自检:确认 AllSpecs 真的覆盖了全部枚举值,防止新增枚举值漏进守卫。</summary>
    [Fact]
    public void AllSpecs_CoversEveryEnumValue()
    {
        var labels = AllSpecs().Select(x => x.Label).ToHashSet(StringComparer.Ordinal);
        foreach (var k in Enum.GetValues<ModelKind>()) Assert.Contains($"ModelKind.{k}", labels);
        foreach (var k in Enum.GetValues<ModelNsfwKind>()) Assert.Contains($"ModelNsfwKind.{k}", labels);
        foreach (var k in Enum.GetValues<WorkflowSourceKind>()) Assert.Contains($"WorkflowSourceKind.{k}", labels);
        foreach (var k in Enum.GetValues<ErrorSeverity>()) Assert.Contains($"ErrorSeverity.{k}", labels);
        foreach (var k in Enum.GetValues<BaseEnvStatus>()) Assert.Contains($"BaseEnvStatus.{k}", labels);
    }

    // ── 转换器:无 Application 时也要能返回值,且 ConvertBack 必须抛 ─────────

    [Fact]
    public void ForegroundConverters_ReturnBrush_AndConvertBackThrows()
    {
        var converters = new IValueConverterAdapter[]
        {
            new IValueConverterAdapter(ModelKindBadgeForegroundConverter.Instance, ModelKind.Checkpoint),
            new IValueConverterAdapter(ModelNsfwBadgeForegroundConverter.Instance, ModelNsfwKind.SFW),
            new IValueConverterAdapter(WorkflowSourceBadgeForegroundConverter.Instance, WorkflowSourceKind.OpenArt),
            new IValueConverterAdapter(SeverityToForegroundConverter.Instance, ErrorSeverity.Warn),
            new IValueConverterAdapter(BaseEnvStatusForegroundConverter.Instance, BaseEnvStatus.Running),
            new IValueConverterAdapter(BaseEnvStatusBrushConverter.Instance, BaseEnvStatus.Failed),
        };

        foreach (var c in converters)
        {
            var result = c.Convert();
            Assert.IsAssignableFrom<Brush>(result);
            Assert.Throws<NotSupportedException>(() => c.ConvertBack());
        }
    }

    private sealed class IValueConverterAdapter
    {
        private readonly System.Windows.Data.IValueConverter _converter;
        private readonly object _value;

        public IValueConverterAdapter(System.Windows.Data.IValueConverter converter, object value)
        {
            _converter = converter;
            _value = value;
        }

        public object Convert()
            => _converter.Convert(_value, typeof(Brush), null, System.Globalization.CultureInfo.InvariantCulture);

        public object ConvertBack()
            => _converter.ConvertBack(null, typeof(object), null, System.Globalization.CultureInfo.InvariantCulture);
    }
}

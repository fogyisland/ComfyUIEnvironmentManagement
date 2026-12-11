using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests;

/// <summary>
/// 🔴 护栏:<b>调色板级对比度审计</b> —— 把「文字压在什么底色上」变成可执行的不变量。
///
/// <para>背景(2026-12-06):本轮用「XAML 里当前景用的 token × 两套调色板」跑了一遍
/// 对比度矩阵,查出 3 个真实缺陷:
/// <list type="number">
///   <item>Light 主题的 <c>WarningBrush</c>(#B4700A)被当<b>警告文字</b>用了 58 处,
///         对 Surface 只有 3.99:1、对 Background 3.53:1 —— 低于 WCAG AA 的 4.5:1;</item>
///   <item><c>FirstRunWizardWindow</c> 的 <c>PathHintStyle</c> 拿 <c>OutlineBrush</c>(描边色)
///         当文字色 —— 1.4:1,浅色主题下提示文字几乎不可见;</item>
///   <item><c>EnvironmentListView</c> 的齿轮图标 + ⌨ 按钮同样拿 <c>OutlineBrush</c> ——
///         两套主题下都几乎不可见。</item>
/// </list>
/// 这些缺陷靠肉眼发现不了,也没有任何测试能拦住 —— 所以本文件把它们变成护栏。</para>
///
/// <para>护栏由两条规则组成:
/// <list type="number">
///   <item><b>配对表达标</b>:下面 <see cref="Pairs"/> 里每一对「前景 × 背景」在<b>两套主题</b>下
///         都必须达到各自的下限(正文 4.5:1,纯图形 3:1 —— WCAG 1.4.3 / 1.4.11);</item>
///   <item><b>用量驱动</b>:XAML 里被当前景用的每个 token 都必须出现在配对表里 ——
///         新增一个前景 token 却没做对比度审计,套件直接红,并点名是哪一个。</item>
/// </list>
///
/// <para>判据自带<b>反向自检</b>:判据必须能报出「不达标」和「未审计」两种情况,
/// 否则这条护栏就是空转(断言没有区分性 = 没有断言)。</para>
/// </summary>
public class ThemePaletteContrastAuditTests
{
    /// <summary>正文级最低对比度(WCAG AA)。</summary>
    private const double TextMinimum = 4.5;

    /// <summary>纯图形/图标级最低对比度(WCAG 1.4.11)。</summary>
    private const double GraphicMinimum = 3.0;

    /// <summary>
    /// 「前景 token × 背景 token × 最低对比度」配对表。
    /// 每一条都对应界面里真实存在的组合 —— 背景取自该前景所在容器的底色。
    /// </summary>
    private static readonly (string Foreground, string Background, double Minimum)[] Pairs =
    {
        // ── 正文 / 次要文字 ──────────────────────────────────────────────
        ("OnSurfaceBrush", "SurfaceBrush", TextMinimum),
        ("OnSurfaceBrush", "BackgroundBrush", TextMinimum),
        // 2026-12-06:原有一对 ("OnSurfaceBrush", "WindowBackgroundBrush") ——
        // WindowBackgroundBrush 与 BackgroundBrush 同为 {StaticResource BackgroundColor},
        // 是纯别名且零引用,已随 5 个死 token 一并从两套调色板删除。
        ("OnSurfaceBrush", "SurfaceVariantBrush", TextMinimum),
        ("OnSurfaceBrush", "StatusBarBackgroundBrush", TextMinimum),
        ("OnSurfaceVariantBrush", "SurfaceBrush", TextMinimum),
        ("OnSurfaceVariantBrush", "BackgroundBrush", TextMinimum),
        ("OnSurfaceVariantBrush", "SurfaceVariantBrush", TextMinimum),

        // ── 强调色上的文字 / 强调色当文字用 ──────────────────────────────
        ("OnPrimaryBrush", "PrimaryBrush", TextMinimum),
        ("OnPrimaryBrush", "PrimaryVariantBrush", TextMinimum),
        ("OnPrimaryBrush", "SecondaryBrush", TextMinimum),
        ("PrimaryBrush", "SurfaceBrush", TextMinimum),
        ("PrimaryBrush", "BackgroundBrush", TextMinimum),

        // ── 语义色当文字用(警告 / 错误 / 成功) ───────────────────────────
        ("WarningBrush", "SurfaceBrush", TextMinimum),
        ("WarningBrush", "BackgroundBrush", TextMinimum),
        ("ErrorBrush", "SurfaceBrush", TextMinimum),
        ("ErrorBrush", "BackgroundBrush", TextMinimum),
        ("ErrorVariantBrush", "SurfaceBrush", TextMinimum),
        ("SuccessBrush", "SurfaceBrush", TextMinimum),
        ("OnWarningBrush", "WarningContainerBrush", TextMinimum),

        // ── 状态栏 / 侧栏选中态 ──────────────────────────────────────────
        ("StatusBarForegroundBrush", "StatusBarBackgroundBrush", TextMinimum),
        ("SidebarSelectedForegroundBrush", "SidebarSelectedBackgroundBrush", TextMinimum),

        // ── 按钮三态 ─────────────────────────────────────────────────────
        ("ButtonForegroundBrush", "ButtonBackgroundBrush", TextMinimum),
        ("ButtonForegroundBrush", "ButtonBackgroundHoverBrush", TextMinimum),
        ("ButtonForegroundBrush", "ButtonBackgroundPressedBrush", TextMinimum),
        ("AccentButtonForegroundBrush", "AccentButtonBackgroundBrush", TextMinimum),
        ("AccentButtonForegroundBrush", "AccentButtonBackgroundHoverBrush", TextMinimum),
        ("AccentButtonForegroundBrush", "AccentButtonBackgroundPressedBrush", TextMinimum),
        ("DangerButtonForegroundBrush", "DangerButtonBackgroundBrush", TextMinimum),
        ("DangerButtonForegroundBrush", "DangerButtonBackgroundHoverBrush", TextMinimum),
        ("DangerButtonForegroundBrush", "DangerButtonBackgroundPressedBrush", TextMinimum),

        // ── 终端面板(固定深底,不随主题变) ───────────────────────────────
        ("ConsoleForegroundBrush", "ConsoleBackgroundBrush", TextMinimum),
        ("ConsoleForegroundBrush", "ConsoleHeaderBrush", TextMinimum),
        ("ConsoleAccentBrush", "ConsoleBackgroundBrush", GraphicMinimum),
    };

    // ── 规则 1:配对表在两套主题下都达标 ────────────────────────────────────

    [Fact]
    public void DeclaredPairs_MeetMinimumContrast_InBothThemes()
    {
        var themes = new[] { "Light", "Dark" };
        var violations = new List<string>();

        foreach (var theme in themes)
        {
            var palette = ParsePalette(FindThemesDir(), theme);
            foreach (var (fg, bg, min) in Pairs)
            {
                if (!palette.TryGetValue(fg, out var fgColor) || !palette.TryGetValue(bg, out var bgColor))
                {
                    violations.Add($"{theme}: {fg} / {bg} —— 调色板里没有这个 key(配对表写错了?)");
                    continue;
                }

                var ratio = BadgePalette.ContrastRatio(fgColor, bgColor);
                if (ratio + 1e-9 < min)
                {
                    violations.Add(
                        $"{theme}: {fg}(#{fgColor.R:X2}{fgColor.G:X2}{fgColor.B:X2}) 压在 "
                        + $"{bg}(#{bgColor.R:X2}{bgColor.G:X2}{bgColor.B:X2}) 上只有 {ratio:F2}:1,低于 {min:F1}:1");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "以下前景/背景组合对比度不达标(WCAG AA 正文 4.5:1 / 图形 3:1):\n  "
            + string.Join("\n  ", violations));
    }

    [Fact]
    public void PairTable_AllKeysExistInBothPalettes()
    {
        // 配对表里写错 key 名 → 上面那条会报「调色板里没有这个 key」;
        // 这条单独钉住「key 必须在两套调色板里都有」,避免某套主题漏定义时被当成正常。
        var themes = new[] { "Light", "Dark" };
        var missing = new List<string>();

        foreach (var theme in themes)
        {
            var palette = ParsePalette(FindThemesDir(), theme);
            foreach (var (fg, bg, _) in Pairs)
            {
                if (!palette.ContainsKey(fg)) missing.Add($"{theme}: 缺 {fg}");
                if (!palette.ContainsKey(bg)) missing.Add($"{theme}: 缺 {bg}");
            }
        }

        Assert.True(missing.Count == 0, string.Join("; ", missing));
    }

    // ── 规则 2:用量驱动 —— XAML 里当前景用的 token 必须都被审计过 ──────────

    [Fact]
    public void EveryForegroundTokenUsedInXaml_IsCoveredByThePairTable()
    {
        var used = FindForegroundTokens(FindProjectDir());
        Assert.NotEmpty(used);

        var audited = Pairs.Select(p => p.Foreground).ToHashSet(StringComparer.Ordinal);
        var unaudited = used.Where(t => !audited.Contains(t)).OrderBy(t => t, StringComparer.Ordinal).ToList();

        Assert.True(unaudited.Count == 0,
            "以下 token 在 XAML 里被当前景色用,但没有做对比度审计(请在配对表里补上背景与下限):\n  "
            + string.Join("\n  ", unaudited));
    }

    [Fact]
    public void PairTable_DoesNotAuditTokensNobodyUses()
    {
        // 反向自检:配对表里不该出现「XAML 里根本没当前景用」的 token ——
        // 那说明表已经跟实现脱节,后面的审计就是在审空气。
        var used = FindForegroundTokens(FindProjectDir());
        var stale = Pairs.Select(p => p.Foreground)
            .Distinct(StringComparer.Ordinal)
            .Where(t => !used.Contains(t))
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        Assert.True(stale.Count == 0,
            "配对表里的这些前景 token 在 XAML 里已经没人用了(要么删掉,要么改用法):\n  "
            + string.Join("\n  ", stale));
    }

    // ── 规则 3:图标几何(Path/Polygon… 的 Fill)不能看不见 ──────────────────

    /// <summary>
    /// 图标几何用色的豁免:token → 理由。
    /// 豁免必须写清「为什么这个颜色不需要对面板可见」,否则它就会变成垃圾桶。
    /// </summary>
    private static readonly Dictionary<string, string> IconFillExemptions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SurfaceBrush"] = "GearIconButton 的齿轮「挖洞」圆 —— 本来就要跟底色一致(负空间),不是可见性要求",
        };

    [Fact]
    public void IconGeometryFills_AreAuditedOrVisibleAgainstThePanel()
    {
        // 图标是用 <Path Fill="{Resource X}"> 画几何图形 —— 它不是文字,
        // 但 WCAG 1.4.11 要求「用来识别组件/状态的图形」对底色至少 3:1。
        // 2026-12-06 的真实缺陷:齿轮图标 Fill=OutlineBrush(描边色,浅色主题 1.4:1)几乎不可见。
        //
        // 判定分两种:
        //   1) 该 token 已经在配对表里 → 它的真实底色由配对表声明,规则 1 负责(不重复判);
        //   2) 没在配对表里             → 说明「没人给它定过底色」,那它就默认画在面板上,
        //                                 必须对面板底色可见(≥3:1),除非在豁免表里并写明理由。
        var icons = FindIconFillTokens(FindProjectDir());
        Assert.NotEmpty(icons);

        var audited = Pairs.Select(p => p.Foreground).ToHashSet(StringComparer.Ordinal);
        var violations = new List<string>();

        foreach (var theme in new[] { "Light", "Dark" })
        {
            var palette = ParsePalette(FindThemesDir(), theme);
            if (!palette.TryGetValue("SurfaceBrush", out var surface)) continue;

            foreach (var token in icons)
            {
                if (audited.Contains(token)) continue;
                if (IconFillExemptions.ContainsKey(token)) continue;

                if (!palette.TryGetValue(token, out var color))
                {
                    violations.Add($"{theme}: 图标用的 {token} 在调色板里没有定义");
                    continue;
                }
                var ratio = BadgePalette.ContrastRatio(color, surface);
                if (ratio + 1e-9 < GraphicMinimum)
                {
                    violations.Add($"{theme}: 图标几何用 {token}(#{color.R:X2}{color.G:X2}{color.B:X2}) "
                                 + $"对 SurfaceBrush 只有 {ratio:F2}:1,低于 {GraphicMinimum:F1}:1"
                                 + "(要么换个可见色,要么把它加进配对表并声明真实底色)");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "以下图标几何用色在面板上几乎看不见:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void IconFillExemptions_AreStillUsedAsIconFills()
    {
        // 豁免表防腐:豁免掉的理由如果已经不成立了(没人再用这个色画图标了),
        // 就要把豁免删掉,否则它会慢慢变成「什么都能豁免」的黑洞。
        var icons = FindIconFillTokens(FindProjectDir());
        var stale = IconFillExemptions.Keys
            .Where(k => !icons.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        Assert.True(stale.Count == 0,
            "这些豁免已经没有对应的图标用色了,请删除豁免:\n  " + string.Join("\n  ", stale));
    }

    [Fact]
    public void IconCriterion_CanDetectInvisibleIcon()
    {
        // 反向自检:浅灰描边色压在白面板上 = 1.4:1,判据必须能判它不达标。
        var ratio = BadgePalette.ContrastRatio(
            Color.FromRgb(0xD3, 0xCF, 0xC8),   // OutlineBrush(Light)
            Color.FromRgb(0xFF, 0xFF, 0xFF));  // SurfaceBrush(Light)
        Assert.True(ratio < GraphicMinimum, $"判据失效:算出 {ratio:F2}:1 竟然判成达标");
    }

    // ── 反向自检:判据本身必须能报错 ────────────────────────────────────────

    [Fact]
    public void AuditCriterion_CanDetectInsufficientContrast()
    {
        // 浅灰底上的浅灰字 —— 典型的「看起来有颜色、其实看不清」
        var palette = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["Fg"] = Color.FromRgb(0xD3, 0xCF, 0xC8),
            ["Bg"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
        };

        var ratio = BadgePalette.ContrastRatio(palette["Fg"], palette["Bg"]);
        Assert.True(ratio < TextMinimum, $"判据失效:该组合算出 {ratio:F2}:1,竟然被判成达标");
    }

    [Fact]
    public void CoverageCriterion_CanDetectUnauditedToken()
    {
        var audited = Pairs.Select(p => p.Foreground).ToHashSet(StringComparer.Ordinal);
        Assert.False(audited.Contains("TotallyUnauditedToken_zzz"));
    }

    // ── 扫描 / 解析实现 ────────────────────────────────────────────────────

    /// <summary>
    /// XAML 里「当前景用」的 token —— 三种写法都要认:
    /// <c>Foreground="{Resource X}"</c>、<c>Setter Property="Foreground" Value="{Resource X}"</c>、
    /// 以及 <c>&lt;Setter Property="Foreground"&gt;&lt;Setter.Value&gt;&lt;DynamicResource ResourceKey="X"/&gt;</c>。
    /// </summary>
    private static HashSet<string> FindForegroundTokens(string projectDir)
    {
        var patterns = new[]
        {
            new Regex(@"Foreground=""\{(?:Dynamic|Static)Resource\s+([A-Za-z0-9_]+)\}"""),
            new Regex(@"Property=""Foreground""[^>]*?\bValue=""\{(?:Dynamic|Static)Resource\s+([A-Za-z0-9_]+)\}"""),
            new Regex(@"Property=""Foreground""(?:(?!</Setter>)[\s\S]){0,300}?ResourceKey=""([A-Za-z0-9_]+)"""),
        };

        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(projectDir, "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                continue;

            var text = File.ReadAllText(file);
            foreach (var pattern in patterns)
            {
                foreach (Match m in pattern.Matches(text))
                {
                    result.Add(m.Groups[1].Value);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// 图标几何(用 Path / Polygon / Polyline / Rectangle 画出来的图形)用的颜色 token。
    /// </summary>
    private static HashSet<string> FindIconFillTokens(string projectDir)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        // 注意:不含 Rectangle —— 它在本项目里是「整窗遮罩 / 分隔线」(如主题切换 cross-fade
        // 遮罩的 Fill 就是 SurfaceBrush,设计上要跟底色融为一体),不是图标。
        var elementPattern = new Regex(
            @"<(?:Path|Geometry|Polygon|Polyline|Ellipse)\b[^>]*?Fill=""\{(?:Dynamic|Static)Resource\s+([A-Za-z0-9_]+)\}""",
            RegexOptions.Singleline);

        foreach (var file in Directory.EnumerateFiles(projectDir, "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                continue;

            var text = File.ReadAllText(file);
            foreach (Match m in elementPattern.Matches(text))
            {
                result.Add(m.Groups[1].Value);
            }
        }
        return result;
    }

    /// <summary>
    /// 解析一套调色板 → key → 颜色。
    /// 支持 <c>&lt;Color x:Key="K"&gt;#hex&lt;/Color&gt;</c> 与
    /// <c>&lt;SolidColorBrush x:Key="K" Color="#hex"|{StaticResource OtherKey}"/&gt;</c>。
    /// </summary>
    private static Dictionary<string, Color> ParsePalette(string themesDir, string theme)
    {
        var path = Path.Combine(themesDir, $"Palette.{theme}.xaml");
        var text = File.ReadAllText(path);

        var result = new Dictionary<string, Color>(StringComparer.Ordinal);

        foreach (Match m in Regex.Matches(text, @"<Color\s+x:Key=""([^""]+)""\s*>(#[0-9A-Fa-f]{6,8})</Color>"))
        {
            result[m.Groups[1].Value] = ParseHex(m.Groups[2].Value);
        }

        foreach (Match m in Regex.Matches(
            text,
            @"<SolidColorBrush\s+x:Key=""([^""]+)""\s+Color=""(?:#([0-9A-Fa-f]{6,8})|\{StaticResource\s+([A-Za-z0-9_]+)\})"""))
        {
            var key = m.Groups[1].Value;
            if (m.Groups[2].Success)
            {
                result[key] = ParseHex("#" + m.Groups[2].Value);
            }
            else if (m.Groups[3].Success && result.TryGetValue(m.Groups[3].Value, out var referenced))
            {
                result[key] = referenced;
            }
        }

        return result;
    }

    private static Color ParseHex(string hex)
    {
        var h = hex.TrimStart('#');
        if (h.Length == 8) h = h.Substring(2);   // 忽略 alpha
        return Color.FromRgb(
            Convert.ToByte(h.Substring(0, 2), 16),
            Convert.ToByte(h.Substring(2, 2), 16),
            Convert.ToByte(h.Substring(4, 2), 16));
    }

    private static string FindProjectDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            var nested = Path.Combine(dir.FullName, "src-wpf", "ComfyUI.Manager");
            if (File.Exists(Path.Combine(nested, "ComfyUI.Manager.csproj"))) return nested;
        }
        throw new InvalidOperationException(
            "[ThemePaletteContrastAudit] 向上 12 层找不到 src-wpf/ComfyUI.Manager —— 审计失效。");
    }

    private static string FindThemesDir() => Path.Combine(FindProjectDir(), "Themes");
}

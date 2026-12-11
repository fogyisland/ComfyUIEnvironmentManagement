using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ComfyUI.Manager.Tests;

/// <summary>
/// 主题体系的静态守卫 —— 覆盖「XAML 资源引用」之外的三个盲区。
///
/// <para><see cref="XamlResourceGuardsTests"/> 已经钉住「XAML 里引用的 key 必须有定义」
/// 与「调色板 brush 必须用 DynamicResource」。本类补的是它扫不到的三类:</para>
/// <list type="number">
///   <item><b>两套调色板 key 不齐平</b>:只在 <c>Palette.Light.xaml</c> 定义、Dark 没有的 key,
///     切到暗色后 <c>DynamicResource</c> 静默落空(不抛异常,属性停在默认值)——
///     现有守卫只要求「在任一 XAML 里有定义」,这类缺陷照样绿。</item>
///   <item><b>C# 里的资源 key 字面量</b>:<c>ModelKindBadgeBrushConverter</c> 映射 VAE →
///     <c>"TertiaryBrush"</c>,而两套调色板都没有这个 key ⇒ <c>TryFindResource</c> 返 null,
///     悄悄退化成硬编码橄榄绿。XAML 扫描看不到 C# 字符串。</item>
///   <item><b>视图里硬编码颜色</b>:<c>Background="#2A2A2A"</c> / <c>BorderBrush="Gray"</c> /
///     <c>Foreground="White"</c> 这类写法不随主题切换,单侧主题下轻则风格突兀,
///     重则文字与背景同色看不见(实测 <c>BaseEnvProfilePickerDialog</c> 浅色主题下
///     深灰条 + 近黑字,对比度 ≈1.1:1)。</item>
/// </list>
///
/// <para>每个守卫都带<b>反向自检</b>:证明判据能抓到已知的坏形态、且不误伤已知的好形态,
/// 否则「永远绿」比不写更危险。</para>
/// </summary>
public class ThemePaletteGuardsTests
{
    private static readonly Regex KeyDef = new(@"x:Key=""(?<key>[A-Za-z0-9_]+)""", RegexOptions.Compiled);
    private static readonly Regex XmlComment = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>C# 里的资源 key 字面量:首字母大写、以 Brush 结尾。</summary>
    private static readonly Regex BrushKeyLiteral = new(@"""(?<key>[A-Z][A-Za-z0-9_]*Brush)""", RegexOptions.Compiled);

    /// <summary>
    /// 硬编码颜色:属性值是 #hex 或系统色名。
    /// <para>刻意<b>不含</b> <c>Transparent</c>(与主题无关的合法用法)与
    /// <c>White/Black</c> 之外的语义 token —— 只抓「会随主题出事」的写法。</para>
    /// </summary>
    private static readonly Regex HardcodedColor = new(
        @"\b(?:Background|Foreground|BorderBrush|Fill|Stroke|Color|StartColor|EndColor|Value)\s*=\s*"""
        + @"(?<v>#[0-9A-Fa-f]{3,8}|White|Black|Gray|Grey|Red|Green|Blue|Orange|Yellow|Silver|LightGray|DarkGray)""",
        RegexOptions.Compiled);

    /// <summary>
    /// 允许硬编码颜色的文件 → 理由。逐条都必须是「不随主题变色」的设计决定,
    /// 而不是「还没来得及改」。
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ColorAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SplashWindow.xaml"] = "文字压在启动背景图上,颜色必须固定(白/灰 + 半透明黑底),与主题无关。",
            ["ComfyUIGroupQrWindow.xaml"] = "二维码必须有白色静区(quiet zone)才能被扫码器识别。",
            ["DonateQrWindow.xaml"] = "同上:收款二维码的白色静区。",
            ["SunMoonIconButton.xaml"] = "太阳固定 amber #FFB300(注释已说明:随主题变纯黑/纯白会丢掉「太阳」语义)。",
            ["ConsolePanel.xaml"] = "ConsoleSelectionBrush 是本控件的局部资源(半透明蓝),不属于调色板。",
        };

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
            $"[ThemePaletteGuards] 从 {AppContext.BaseDirectory} 向上 12 层找不到 ComfyUI.Manager.csproj —— 守卫失效。");
    }

    private static string[] ListFiles(string projectDir, string pattern)
        => Directory.EnumerateFiles(projectDir, pattern, SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

    private static string StripXmlComments(string text) => XmlComment.Replace(text, string.Empty);

    private static string StripCSharpComments(string src)
    {
        src = Regex.Replace(src, @"/\*[\s\S]*?\*/", m => new string(' ', m.Length));
        src = Regex.Replace(src, @"//[^\r\n]*", m => new string(' ', m.Length));
        return src;
    }

    private static bool IsPalette(string path)
        => path.EndsWith("Palette.Light.xaml", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("Palette.Dark.xaml", StringComparison.OrdinalIgnoreCase);

    // ── 守卫 1:两套调色板 key 齐平 ─────────────────────────────────────────

    [Fact]
    public void Palettes_DefineIdenticalKeySets()
    {
        var projectDir = FindProjectDir();
        var palettes = ListFiles(projectDir, "*.xaml").Where(IsPalette).ToArray();
        Assert.Equal(2, palettes.Length);

        var sets = palettes.ToDictionary(
            Path.GetFileName,
            p => KeyDef.Matches(StripXmlComments(File.ReadAllText(p)))
                  .Select(m => m.Groups["key"].Value)
                  .ToHashSet(StringComparer.Ordinal));

        var light = sets["Palette.Light.xaml"];
        var dark = sets["Palette.Dark.xaml"];

        // 反向自检:确认真的解析出了 key(空集合相等也是「绿」,必须排除)。
        Assert.True(light.Count >= 40, $"Palette.Light.xaml 只解析出 {light.Count} 个 key,明显异常。");
        Assert.True(dark.Count >= 40, $"Palette.Dark.xaml 只解析出 {dark.Count} 个 key,明显异常。");

        var onlyLight = light.Except(dark).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var onlyDark = dark.Except(light).OrderBy(k => k, StringComparer.Ordinal).ToArray();

        Assert.True(onlyLight.Length == 0 && onlyDark.Length == 0,
            "[ThemePaletteGuards] 两套调色板 key 不齐平 —— 切到缺 key 的主题后 DynamicResource 会静默落空:\n"
            + $"  只在 Light 定义: {string.Join(", ", onlyLight)}\n"
            + $"  只在 Dark  定义: {string.Join(", ", onlyDark)}");
    }

    // ── 守卫 2:C# 里的 *Brush key 必须有定义 ───────────────────────────────

    [Fact]
    public void EveryBrushKeyLiteralInCSharp_IsDefinedInXaml()
    {
        var projectDir = FindProjectDir();
        var xamlFiles = ListFiles(projectDir, "*.xaml");
        var defined = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in xamlFiles)
            foreach (Match m in KeyDef.Matches(StripXmlComments(File.ReadAllText(file))))
                defined.Add(m.Groups["key"].Value);

        var csFiles = ListFiles(projectDir, "*.cs");
        Assert.True(csFiles.Length > 100, $"只扫到 {csFiles.Length} 个 .cs,守卫可能空跑。");

        var dangling = new List<string>();
        var scanned = 0;
        foreach (var file in csFiles)
        {
            var text = StripCSharpComments(File.ReadAllText(file));
            var rel = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
            foreach (Match m in BrushKeyLiteral.Matches(text))
            {
                scanned++;
                var key = m.Groups["key"].Value;
                if (!defined.Contains(key))
                    dangling.Add($"{rel}: \"{key}\"");
            }
        }

        // 反向自检:确认判据真的扫到了字面量(否则 0 违规可能只是没扫到)。
        Assert.True(scanned >= 20, $"只扫到 {scanned} 个 *Brush 字面量,守卫可能空跑。");

        Assert.True(dangling.Count == 0,
            "[ThemePaletteGuards] C# 引用了未定义的调色板 key —— TryFindResource 会返回 null 并静默走 fallback:\n  "
            + string.Join("\n  ", dangling));
    }

    // ── 守卫 3:视图/控件不得硬编码颜色 ─────────────────────────────────────

    [Fact]
    public void ViewsAndControls_DoNotHardcodeThemeDependentColors()
    {
        var projectDir = FindProjectDir();
        var files = ListFiles(projectDir, "*.xaml").Where(f => !IsPalette(f)).ToArray();
        Assert.True(files.Length >= 40, $"只扫到 {files.Length} 个 XAML,守卫可能空跑。");

        var violations = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var text = StripXmlComments(File.ReadAllText(file));
            var rel = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
            foreach (Match m in HardcodedColor.Matches(text))
            {
                if (ColorAllowlist.ContainsKey(name)) continue;
                violations.Add($"{rel}: {m.Value.Trim()}");
            }
        }

        Assert.True(violations.Count == 0,
            "[ThemePaletteGuards] 视图里硬编码了颜色(不随主题切换):\n  "
            + string.Join("\n  ", violations)
            + "\n改法:换成 {DynamicResource XxxBrush};若确实是「不随主题」的设计决定,"
            + "把文件名加进 ColorAllowlist 并写明理由。");
    }

    /// <summary>白名单本身不能变成垃圾桶:每个条目都必须真的还在硬编码颜色。</summary>
    [Fact]
    public void ColorAllowlist_EntriesStillHardcodeColors()
    {
        var projectDir = FindProjectDir();
        var files = ListFiles(projectDir, "*.xaml")
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var stale = new List<string>();
        foreach (var (name, _) in ColorAllowlist)
        {
            if (!files.TryGetValue(name, out var path))
            {
                stale.Add($"{name}: 文件已不存在");
                continue;
            }
            if (!HardcodedColor.IsMatch(StripXmlComments(File.ReadAllText(path))))
                stale.Add($"{name}: 已不再硬编码颜色,应从白名单移除");
        }

        Assert.True(stale.Count == 0,
            "[ThemePaletteGuards] ColorAllowlist 里有失效条目:\n  " + string.Join("\n  ", stale));
    }

    // ── 守卫 4:调色板里不得有零使用的 key ───────────────────────────────

    /// <summary>
    /// 调色板元素:&lt;Color x:Key="…"&gt;值&lt;/Color&gt; 或
    /// &lt;SolidColorBrush x:Key="…" Color="…" /&gt;。
    /// <para>必须同时覆盖「有 body」和「自闭合」两种形态 —— Brush 是自闭合的、
    /// Color 有 body,只写一种就会漏掉一半定义。</para>
    /// </summary>
    private static readonly Regex PaletteElement = new(
        @"<(?:Color|SolidColorBrush)\s+x:Key=""(?<key>[A-Za-z0-9_]+)""(?<attrs>[^>]*?)(?:/>|>(?<body>[^<]*)</)",
        RegexOptions.Compiled);

    /// <summary>XAML 里的资源引用:{DynamicResource X} / {StaticResource X} / ResourceKey="X"。</summary>
    private static readonly Regex ResourceReference = new(
        @"\{(?:Dynamic|Static)Resource\s+(?<key>[A-Za-z0-9_]+)\}|ResourceKey\s*=\s*""(?<key2>[A-Za-z0-9_]+)""",
        RegexOptions.Compiled);

    /// <summary>
    /// 2026-12-06 新增:调色板里的死 token。
    /// <para>发现方式:全仓扫引用时发现 <c>InverseOnSurfaceBrush</c> / <c>InverseOnPrimaryBrush</c> /
    /// <c>WindowBackgroundBrush</c> 三个 brush 以及它们引用的两个 Color 在 XAML 与 C# 里
    /// <b>零引用</b>,而且取值本身是错的 ——
    /// <c>InverseOnSurfaceColor</c> 在两套主题下都等于 <c>OnSurfaceColor</c>(名字承诺的「反色」行为
    /// 它从来没做过);<c>InverseOnPrimaryColor</c> 浅色=<c>#FFFFFF</c>(=OnPrimary)、暗色=<c>#17171A</c>(=Background),
    /// 两套主题对同一个 token 的语义互相矛盾;而两套调色板都没有 <c>InverseSurfaceBrush</c>,
    /// 这两个 token 没有「能坐在其上的反色底色」,Material 3 的 inverse-surface 概念压根没落地。
    /// 留着比删掉更危险:下一个人会拿 <c>InverseOnSurfaceBrush</c> 当「反色面板上的文字色」用,
    /// 拿到的其实是普通正文色。</para>
    ///
    /// <para>本守卫把「零使用 token」变成常驻检查:新加进调色板却忘了用的 key 会在 CI 里被点名,
    /// 而不是潜伏几个月后由下一个人误用。</para>
    /// </summary>
    [Fact]
    public void PaletteKeys_AreAllUsed()
    {
        var projectDir = FindProjectDir();

        var palettes = ListFiles(projectDir, "*.xaml")
            .Where(IsPalette)
            .ToDictionary(Path.GetFileName, p => ParsePaletteEntries(File.ReadAllText(p)), StringComparer.Ordinal);
        var light = palettes["Palette.Light.xaml"];
        var dark = palettes["Palette.Dark.xaml"];

        // 反向自检:真的解析出了 key(两个空集合相等也是「绿」,必须排除)。
        Assert.True(light.Count >= 40, $"Palette.Light.xaml 只解析出 {light.Count} 个 key,判据可能空跑。");
        Assert.True(dark.Count >= 40, $"Palette.Dark.xaml 只解析出 {dark.Count} 个 key,判据可能空跑。");

        var allKeys = light.Keys.Union(dark.Keys).ToArray();

        // 外部引用:除两套调色板外的全部 XAML + 全部 C#(C# 侧走字面量,因为
        // TryFindResource(spec.Key) 的 key 是字符串,不是资源引用语法)。
        var xamlTexts = ListFiles(projectDir, "*.xaml")
            .Where(f => !IsPalette(f))
            .Select(f => File.ReadAllText(f))
            .ToArray();
        var csharpTexts = ListFiles(projectDir, "*.cs")
            .Select(f => File.ReadAllText(f))
            .ToArray();

        var referenced = FindReferencedKeys(xamlTexts, csharpTexts, allKeys);

        // 反向自检:确实扫到了引用(否则「零使用」可能只是没扫到)。
        Assert.True(referenced.Count >= 30,
            $"只扫到 {referenced.Count} 个外部引用,判据可能空跑。");
        Assert.True(referenced.Contains("SurfaceBrush") && referenced.Contains("OnSurfaceBrush"),
            "SurfaceBrush / OnSurfaceBrush 是所有视图都在用的基础色,没扫到说明判据坏了。");

        var unused = ComputeUnusedKeys(light, referenced)
            .Union(ComputeUnusedKeys(dark, referenced))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        Assert.True(unused.Length == 0,
            "[ThemePaletteGuards] 调色板里有零使用的 key —— 它不参与任何渲染,只会误导下一个人:\n  "
            + string.Join("\n  ", unused)
            + "\n改法:真没用的就删掉(两套调色板要同步删);确实要留的,在 XAML/C# 里用起来。");
    }

    /// <summary>解析调色板 XML → (key → 取值)。取值可能是字面量 #hex,也可能是 {StaticResource X}。</summary>
    private static Dictionary<string, string> ParsePaletteEntries(string xml)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in PaletteElement.Matches(StripXmlComments(xml)))
        {
            var body = m.Groups["body"];
            string value;
            if (body.Success)
            {
                value = body.Value.Trim();
            }
            else
            {
                var cm = Regex.Match(m.Groups["attrs"].Value, @"Color\s*=\s*""([^""]*)""");
                value = cm.Success ? cm.Groups[1].Value.Trim() : string.Empty;
            }

            map[m.Groups["key"].Value] = value;
        }

        return map;
    }

    /// <summary>
    /// 找出「被外部引用」的调色板 key。
    /// <para>XAML 侧认 <c>{DynamicResource X}</c> / <c>{StaticResource X}</c> / <c>ResourceKey="X"</c>;
    /// C# 侧认精确的字符串字面量 <c>"X"</c>(键名在 C# 里只以字面量出现)。</para>
    /// <para>注释里的引用不算 —— 否则「把引用注释掉」就能让一个死 token 复活。</para>
    /// </summary>
    private static HashSet<string> FindReferencedKeys(
        IEnumerable<string> xamlTexts,
        IEnumerable<string> csharpTexts,
        IReadOnlyCollection<string> paletteKeys)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in xamlTexts)
        {
            var text = StripXmlComments(raw);
            foreach (Match m in ResourceReference.Matches(text))
                referenced.Add(m.Groups["key"].Success ? m.Groups["key"].Value : m.Groups["key2"].Value);
        }

        var csAll = string.Join("\n", csharpTexts.Select(StripCSharpComments));
        foreach (var key in paletteKeys)
        {
            if (csAll.IndexOf("\"" + key + "\"", StringComparison.Ordinal) >= 0)
                referenced.Add(key);
        }

        return referenced;
    }

    /// <summary>
    /// 算出零使用的调色板 key。
    /// <para>调色板内部存在依赖:B 的取值是 <c>{StaticResource C}</c> 时,B 死了 C 也跟着死
    /// (删掉 B 后 C 同样没人用)。所以先从「被引用」出发,沿依赖正向传播,
    /// 传播到不了的 key 才是死 key。</para>
    /// </summary>
    private static HashSet<string> ComputeUnusedKeys(
        IReadOnlyDictionary<string, string> palette,
        ISet<string> referenced)
    {
        var alive = new HashSet<string>(referenced, StringComparer.Ordinal);

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var kv in palette)
            {
                if (!alive.Contains(kv.Key)) continue;
                var m = Regex.Match(kv.Value, @"\{StaticResource\s+(?<dep>[A-Za-z0-9_]+)\}");
                if (!m.Success) continue;
                var dep = m.Groups["dep"].Value;
                if (alive.Contains(dep) || !palette.ContainsKey(dep)) continue;
                alive.Add(dep);
                changed = true;
            }
        }

        return palette.Keys
            .Where(k => !alive.Contains(k))
            .ToHashSet(StringComparer.Ordinal);
    }

    // ── 判据反向自检 ───────────────────────────────────────────────────────

    [Theory]
    // 必须报
    [InlineData(@"<Border Background=""#2A2A2A"" BorderBrush=""Gray"" />", true)]
    [InlineData(@"<Setter Property=""Foreground"" Value=""#FF222222"" />", true)]
    [InlineData(@"<TextBlock Foreground=""White"" />", true)]
    [InlineData(@"<Path Fill=""#FFB300"" />", true)]
    // 不该报
    [InlineData(@"<Border Background=""{DynamicResource SurfaceVariantBrush}"" />", false)]
    [InlineData(@"<Border Background=""Transparent"" />", false)]
    [InlineData(@"<Setter Property=""FontSize"" Value=""13"" />", false)]
    [InlineData(@"<TextBlock Foreground=""{Binding Kind, Converter={StaticResource ModelKindBadgeForeground}}"" />", false)]
    public void HardcodedColorDetector_MatchesKnownShapes(string xaml, bool shouldViolate)
    {
        Assert.Equal(shouldViolate, HardcodedColor.IsMatch(xaml));
    }

    [Theory]
    // 必须报:未定义的 key
    [InlineData(@"""TertiaryBrush""", new[] { "PrimaryBrush" }, true)]
    [InlineData(@"""WarningContainerBrush""", new[] { "WarningContainerBrush" }, false)]
    [InlineData(@"""primaryBrush""", new[] { "PrimaryBrush" }, false)]  // 大小写敏感,不算 key 字面量
    [InlineData(@"""Brush""", new[] { "PrimaryBrush" }, false)]          // 首字母大写但无前缀 → 不匹配判据
    public void BrushKeyDetector_MatchesKnownShapes(string literal, string[] defined, bool shouldBeDangling)
    {
        var m = BrushKeyLiteral.Match(literal);
        var isKey = m.Success;
        var dangling = isKey && !defined.Contains(m.Groups["key"].Value, StringComparer.Ordinal);
        Assert.Equal(shouldBeDangling, dangling);
    }

    /// <summary>
    /// 零使用判据的反向自检之一:判据必须能抓到「没人引用的 token」,并且
    /// 「B 引用 C ⇒ B 死了 C 也算死」这条依赖传播要真的生效。
    /// </summary>
    [Fact]
    public void UnusedKeyDetector_FlagsTokensNobodyReferences()
    {
        var palette = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["UsedBrush"] = "{StaticResource UsedColor}",
            ["UsedColor"] = "#112233",
            ["OrphanBrush"] = "{StaticResource OrphanColor}",
            ["OrphanColor"] = "#445566",
        };
        var referenced = new HashSet<string>(StringComparer.Ordinal) { "UsedBrush" };

        var unused = ComputeUnusedKeys(palette, referenced);

        Assert.Contains("OrphanBrush", unused);
        Assert.Contains("OrphanColor", unused);   // 依赖传播:B 死了,C 跟着死
        Assert.DoesNotContain("UsedBrush", unused);
        Assert.DoesNotContain("UsedColor", unused); // 依赖传播:B 活着,C 也活着
    }

    /// <summary>
    /// 零使用判据的反向自检之二:三种真实引用写法都要被认出来,
    /// 而「只出现在注释里」不算引用 —— 否则把引用注释掉就能让死 token 复活。
    /// </summary>
    [Fact]
    public void UnusedKeyDetector_RecognizesRealReferenceShapes_ButIgnoresComments()
    {
        var keys = new[] { "SurfaceBrush", "OnSurfaceBrush", "WarningBrush", "TertiaryBrush", "PrimaryBrush" };

        var fromXaml = FindReferencedKeys(
            new[]
            {
                "<Border Background=\"{DynamicResource SurfaceBrush}\" />",
                "<Setter Property=\"Foreground\" Value=\"{StaticResource OnSurfaceBrush}\" />",
                "<DynamicResource ResourceKey=\"WarningBrush\" />",
                "<!-- <Border Background=\"{DynamicResource SurfaceBrush}\" /> -->",
            },
            Array.Empty<string>(),
            keys);

        Assert.Contains("SurfaceBrush", fromXaml);
        Assert.Contains("OnSurfaceBrush", fromXaml);
        Assert.Contains("WarningBrush", fromXaml);

        var fromCSharp = FindReferencedKeys(
            Array.Empty<string>(),
            new[]
            {
                "var spec = new BadgePalette.Spec(\"TertiaryBrush\", fallback);",
                "// var dead = \"PrimaryBrush\";   // 注释里的引用不算",
            },
            keys);

        Assert.Contains("TertiaryBrush", fromCSharp);
        Assert.DoesNotContain("PrimaryBrush", fromCSharp);
    }
}

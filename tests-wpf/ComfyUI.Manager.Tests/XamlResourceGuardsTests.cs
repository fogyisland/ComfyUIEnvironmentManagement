using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ComfyUI.Manager.Tests;

/// <summary>
/// XAML 资源引用的静态守卫。
///
/// <para>🔴 v1.0.0.x (2026-12-03):由 three real defects 反向固化而来 ——</para>
/// <list type="number">
///   <item><b>未定义的 key</b>:<c>Views/InstallDialog.xaml</c> 引用
///     <c>{StaticResource BorderBrush}</c>,而 <c>BorderBrush</c> 全仓不存在。
///     该文件已被行内安装取代、只有注释引用,所以从未加载、也就没炸过 —— 一旦有人
///     重新接线,<c>StaticResource</c> 缺 key 会在 XAML 加载时直接抛异常。</item>
///   <item><b>主题切换失效</b>:<c>ThemeService</c> 运行时替换调色板 MergedDictionary
///     (<c>Palette.Dark.xaml</c> ↔ <c>Palette.Light.xaml</c>)。<c>StaticResource</c>
///     在加载时冻结,不会跟随切换 —— 必须用 <c>DynamicResource</c>。</item>
///   <item><b>静默失败</b>:<c>DynamicResource</c> 缺 key 时<b>不抛异常</b>,属性停在默认值,
///     任何运行时测试都抓不到 —— 只能靠静态扫描。</item>
/// </list>
///
/// <para>全仓约定(2026-12-03 实测):brush 用 <c>DynamicResource</c> 617 次 /
/// <c>StaticResource</c> 23 次;字号用 <c>StaticResource</c> 381 次 /
/// <c>DynamicResource</c> 7 次。<c>Theme.xaml</c>(字号 token 所在)不参与切换,
/// 调色板参与 —— 所以字号 <c>StaticResource</c> 是对的,brush 不是。</para>
/// </summary>
public class XamlResourceGuardsTests
{
    private static readonly Regex KeyDef = new(
        @"x:Key=""(?<key>[A-Za-z0-9_]+)""", RegexOptions.Compiled);

    private static readonly Regex ResourceRef = new(
        @"\{(?<mode>StaticResource|DynamicResource)\s+(?<key>[A-Za-z0-9_]+)\}",
        RegexOptions.Compiled);

    /// <summary>
    /// XML 注释要先剥掉再扫 —— <c>Theme.xaml</c> 的 94/130/507 行注释里就写着
    /// <c>{StaticResource PrimaryBrush}</c> 作为反例说明,不剥会产生假阳性。
    /// </summary>
    private static readonly Regex XmlComment = new(
        @"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);

    private static string StripComments(string text) => XmlComment.Replace(text, string.Empty);

    /// <summary>
    /// WPF / 框架提供的内置资源 key —— 不在本项目的 XAML 里定义,但引用合法。
    /// </summary>
    private static readonly HashSet<string> FrameworkKeys = new(StringComparer.Ordinal)
    {
    };

    /// <summary>
    /// 从测试输出目录向上找 <c>ComfyUI.Manager</c> 项目目录(兼容 dev 树与 CI checkout)。
    /// 找不到直接失败 —— 守卫失效比测试红更糟。
    /// </summary>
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
            $"[XamlResourceGuards] 从 {AppContext.BaseDirectory} 向上 12 层"
            + " 找不到 ComfyUI.Manager.csproj —— 无法定位 XAML 源目录,守卫失效。");
    }

    private static string[] ListXaml(string projectDir) => Directory
        .EnumerateFiles(projectDir, "*.xaml", SearchOption.AllDirectories)
        .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                 && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
        .OrderBy(p => p, StringComparer.Ordinal)
        .ToArray();

    /// <summary>
    /// 所有 <c>{StaticResource X}</c> / <c>{DynamicResource X}</c> 的 X 必须有定义。
    /// 定义来源 = 任一 XAML 的 <c>x:Key</c>(含 UserControl 内的局部资源)+ 框架内置白名单。
    /// </summary>
    [Fact]
    public void EveryReferencedResourceKey_IsDefinedSomewhere()
    {
        var projectDir = FindProjectDir();
        var files = ListXaml(projectDir);
        Assert.NotEmpty(files);

        var defined = new HashSet<string>(FrameworkKeys, StringComparer.Ordinal);
        var contents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var text = StripComments(File.ReadAllText(file));
            contents[file] = text;
            foreach (Match m in KeyDef.Matches(text))
                defined.Add(m.Groups["key"].Value);
        }

        var dangling = new List<string>();
        foreach (var (file, text) in contents)
        {
            var rel = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
            foreach (Match m in ResourceRef.Matches(text))
            {
                var key = m.Groups["key"].Value;
                if (defined.Contains(key)) continue;
                dangling.Add($"{rel}: {{{m.Groups["mode"].Value} {key}}}");
            }
        }

        Assert.True(dangling.Count == 0,
            "[XamlResourceGuards] 存在未定义的资源 key:\n  " + string.Join("\n  ", dangling));
    }

    /// <summary>
    /// 调色板 brush 跨文件引用必须用 <c>DynamicResource</c>。
    ///
    /// <para>判据:key 在 <c>Themes/Palette.Light.xaml</c> 或 <c>Palette.Dark.xaml</c> 里定义,
    /// 且引用发生在非调色板文件中 —— 这类引用在运行时主题切换时必须能更新。</para>
    ///
    /// <para>文件内局部定义的同名 brush(例如 <c>ConsolePanel.xaml</c> 的
    /// <c>ConsoleSelectionBrush</c>)不算调色板 brush,不在此规则内。</para>
    /// </summary>
    [Fact]
    public void PaletteBrushes_AreReferencedWithDynamicResource()
    {
        var projectDir = FindProjectDir();
        var files = ListXaml(projectDir);
        var paletteFiles = files.Where(f =>
            f.EndsWith("Palette.Light.xaml", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith("Palette.Dark.xaml", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(2, paletteFiles.Length);

        var paletteBrushes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in paletteFiles)
            foreach (Match m in KeyDef.Matches(StripComments(File.ReadAllText(f))))
                paletteBrushes.Add(m.Groups["key"].Value);

        var violations = new List<string>();
        foreach (var file in files.Except(paletteFiles))
        {
            var text = StripComments(File.ReadAllText(file));
            var rel = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
            foreach (Match m in ResourceRef.Matches(text))
            {
                if (m.Groups["mode"].Value != "StaticResource") continue;
                if (!paletteBrushes.Contains(m.Groups["key"].Value)) continue;
                violations.Add($"{rel}: {{StaticResource {m.Groups["key"].Value}}}");
            }
        }

        Assert.True(violations.Count == 0,
            "[XamlResourceGuards] 调色板 brush 用了 StaticResource"
            + "(ThemeService 运行时换字典,StaticResource 不会更新):\n  "
            + string.Join("\n  ", violations));
    }
}

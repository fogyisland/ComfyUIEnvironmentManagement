using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ComfyUI.Manager.Tests.Converters;

/// <summary>
/// 🔴 护栏:<b>全项目不允许出现「零测试引用」的转换器</b>。
///
/// <para>背景(2026-12-04):扫描 <c>src-wpf/ComfyUI.Manager</c> 的全部 public 类型与
/// <c>tests-wpf</c> 的整词引用后,<c>Converters/</c> 目录有 8 个转换器
/// 一次都没被测试引用过。它们全挂在 <c>Theme.xaml</c> 的 <c>StaticResource</c> 上,
/// 语义写反时没有任何报错,界面只是「该显示的东西不见了」。</para>
///
/// <para>本护栏把这件事变成<b>可执行的不变量</b>:以后再新增转换器却忘了写测试,
/// 套件会直接红,并在报错里点名是哪一个。</para>
///
/// <para>判定只统计<b>除本文件以外</b>的测试源码 —— 否则本文件提到类型名就算「有覆盖」,
/// 守卫会变成永真(这正是「断言没有区分性 = 没有断言」)。</para>
/// </summary>
public class ConverterZeroCoverageGuardTests
{
    private const string GuardFileName = "ConverterZeroCoverageGuardTests.cs";

    /// <summary>class 声明 + 其继承列表(用于判断是否实现了转换器接口)。</summary>
    private static readonly Regex ClassDecl = new(
        @"(?:public|internal)\s+(?:(?:sealed|abstract|static|partial|readonly)\s+)*class\s+(?<name>\w+)\s*(?::\s*(?<bases>[^{]*?))?\s*\{",
        RegexOptions.Compiled);

    [Fact]
    public void EveryConverterInSrc_HasAtLeastOneTestReference()
    {
        var srcDir = FindSrcDir();
        var testDir = FindTestDir();
        var converters = ListConverterTypeNames(srcDir);
        Assert.NotEmpty(converters);   // 扫描器本身失效时必须报出来,不能静默通过

        var testText = ReadTestSources(testDir);
        var uncovered = converters
            .Where(n => !Mentions(testText, n))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        Assert.True(
            uncovered.Count == 0,
            "以下转换器在 tests-wpf 里没有任何引用(零覆盖)。它们挂在 Theme.xaml 的 StaticResource 上,"
            + "语义写反不会有任何报错,只能靠肉眼发现 —— 请补测试:\n  "
            + string.Join("\n  ", uncovered));
    }

    [Fact]
    public void GuardCriterion_CanTellCoveredFromUncovered()
    {
        // 反向自检:判据必须能报出「没被引用」的名字,否则上面的守卫是空转。
        var testText = ReadTestSources(FindTestDir());

        // 没被任何测试提到的假名字 → 判为未覆盖
        Assert.False(Mentions(testText, "ThisConverterDoesNotExistAnywhere_zzz"));
        // 被行为测试文件提到的真名字 → 判为已覆盖
        Assert.True(Mentions(testText, "BoolToTextConverter"));
    }

    [Fact]
    public void GuardScanner_FindsKnownConverters()
    {
        // 反向自检:扫描器本身必须真的能把转换器捞出来(否则「零覆盖」是假绿)。
        var converters = ListConverterTypeNames(FindSrcDir());
        var names = new HashSet<string>(converters, StringComparer.Ordinal);

        Assert.True(names.Count >= 10, $"只捞到 {names.Count} 个转换器,扫描器多半失效了");
        Assert.Contains("AndBoolMultiConverter", names);
        Assert.Contains("BoolToTextConverter", names);
        Assert.Contains("StringNotEmptyToBoolConverter", names);
    }

    // ── 扫描实现 ─────────────────────────────────────────────────────────────

    private static List<string> ListConverterTypeNames(string srcDir)
    {
        var names = new List<string>();
        foreach (var file in EnumerateCsFiles(srcDir))
        {
            var content = ReadText(file);
            if (string.IsNullOrEmpty(content)) continue;
            foreach (Match m in ClassDecl.Matches(content))
            {
                var bases = m.Groups["bases"].Value;
                if (bases.Contains("IValueConverter") || bases.Contains("IMultiValueConverter"))
                {
                    names.Add(m.Groups["name"].Value);
                }
            }
        }
        return names.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    private static string ReadTestSources(string testDir)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var file in EnumerateCsFiles(testDir))
        {
            // 排除本文件 —— 否则守卫会因为「自己提到了类型名」而永远绿
            if (string.Equals(Path.GetFileName(file), GuardFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            sb.Append(ReadText(file));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static bool Mentions(string haystack, string name)
        => Regex.IsMatch(haystack,
            "(?<![A-Za-z0-9_])" + Regex.Escape(name) + "(?![A-Za-z0-9_])",
            RegexOptions.CultureInvariant);

    private static IEnumerable<string> EnumerateCsFiles(string dir)
    {
        if (!Directory.Exists(dir)) yield break;
        var sep = Path.DirectorySeparatorChar;
        foreach (var f in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            if (f.Contains($"{sep}obj{sep}") || f.Contains($"{sep}bin{sep}")) continue;
            yield return f;
        }
    }

    private static string ReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch { return ""; }
    }

    private static string FindSrcDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            var nested = Path.Combine(dir.FullName, "src-wpf", "ComfyUI.Manager");
            if (File.Exists(Path.Combine(nested, "ComfyUI.Manager.csproj"))) return nested;
        }
        throw new InvalidOperationException(
            "[ConverterZeroCoverageGuard] 向上 12 层找不到 src-wpf/ComfyUI.Manager —— 守卫失效。");
    }

    private static string FindTestDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            var nested = Path.Combine(dir.FullName, "tests-wpf", "ComfyUI.Manager.Tests");
            if (File.Exists(Path.Combine(nested, "ComfyUI.Manager.Tests.csproj"))) return nested;
            if (File.Exists(Path.Combine(dir.FullName, "ComfyUI.Manager.Tests.csproj"))) return dir.FullName;
        }
        throw new InvalidOperationException(
            "[ConverterZeroCoverageGuard] 向上 12 层找不到 tests-wpf/ComfyUI.Manager.Tests —— 守卫失效。");
    }
}

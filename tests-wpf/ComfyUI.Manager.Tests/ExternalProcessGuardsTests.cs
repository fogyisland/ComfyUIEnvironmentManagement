using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ComfyUI.Manager.Tests;

/// <summary>
/// 静态守卫：禁止「未标 Skip 的用例真的发起网络 clone」。
///
/// <para>🔴 由一次真实事故反向固化而来 ——</para>
///
/// <para><c>TemplateSourceUpdaterTests.CloneAsync_ValidInputs_ReturnsResult</c> 的注释
/// 写着 <c>// Smoke: doesn't actually clone (no network)</c>，实现却是
/// <c>new TemplateSourceUpdater("git", null, null)</c> + 真 GitHub URL ⇒
/// 每次跑全量套件都真的发起一次 <c>git clone</c>。有网时只是慢，一旦断网/被墙，
/// git 就无限等待，把整个 testhost 拖死（实测 CPU 0%、必须人工 kill）。
/// 它<b>不在 Skip 名单里</b>，所以 CI 上同样会红。</para>
///
/// <para><b>为什么必须静态扫描</b>：这类缺陷无法靠运行时测试发现 ——
/// 它需要真实网络才能复现，而「能不能联网」正是环境的差异所在。
/// CI 注释里「默认套件不含联网用例（已标 Skip）」这句判断，靠人工维护必然漏。</para>
///
/// <para><b>🔴 唯一判据 = 裸命令名 + 显式调用必然联网的方法</b>（<c>CloneAsync</c> /
/// <c>UpdateAsync</c>）。两个条件必须同时满足，缺一不报。</para>
///
/// <para><b>为什么不用「构造即风险」</b>：这是本守卫第一版的错误，实测产生 18 条假阳性。
/// 反例很有说服力 ——</para>
/// <list type="bullet">
/// <item><c>ComfyUIManagerInstallerTests.IsInstalled_NoDirectory_ReturnsFalse</c>：
/// 写了 <c>new ComfyUIManagerInstaller(gitExe: "git")</c>，但整个用例只调
/// <c>sut.IsInstalled(env)</c> 查目录，<b>从不启动任何进程</b>。这类构造共 13 条。</item>
/// <item><c>ComfyUIManagerInstallerTests.InstallAsync_CloneFails_RollsBackDirectory</c>：
/// 走 <c>InstallAsync</c>，但用的是 <c>FakeCloneInstaller</c> 子类，
/// <c>CloneAsync</c> 已被覆写成返回固定退出码 —— <b>结构上不可能联网</b>。</item>
/// <item><c>RepositoryUrlHotfixTests</c> / <c>GitRunnerProgressTests</c>：
/// 用真 <c>"git"</c> 但跑的是 <c>config --get</c> / <c>init</c> / <c>commit</c>
/// 这类<b>纯本地只读或本地库操作</b>，不触网。而且它们<b>必须</b>用真 git
/// 才能验证真实输出解析 —— 换成伪路径等于把测试变成空跑。</item>
/// </list>
///
/// <para><b>代价与取舍</b>：规则窄意味着「裸 <c>"git"</c> + <c>RunAsync("clone", ...)</c>」
/// 这种形态抓不到。但歧义大的规则会产生大量假阳性，假阳性会让人把守卫关掉 ——
/// <b>一个精确的窄守卫长期有效，远胜一个宽泛但天天误报的守卫。</b>
/// 需要覆盖的那一类（<c>CloneAsync</c> API 层）已经零遗漏。</para>
/// </summary>
public class ExternalProcessGuardsTests
{
    /// <summary>
    /// 裸命令名：会被系统 PATH 解析到真实可执行文件。
    /// 注意 `<c>/no/such/git</c>`、`<c>C:\...\git.exe</c>` 都<b>不</b>匹配 —— 它们必然快速失败。
    /// </summary>
    private const string BareCommand = @"git|gh|python|node|npm";

    /// <summary>
    /// 构造时把裸命令名当可执行路径传入。
    /// 覆盖 <c>new TemplateSourceUpdater("git", ...)</c> / <c>new GitRunner("git", ...)</c>
    /// 与命名参数 <c>gitExe: "git"</c>。
    /// </summary>
    private static readonly Regex CtorWithBareCommand = new(
        @"new\s+\w+(?:Updater|Runner|Executor|Installer|Launcher)\s*\(\s*""(?<c1>" + BareCommand + @")"""
        + @"|gitExe\s*:\s*""(?<c2>" + BareCommand + @")""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 必然联网的调用。只有这两个 API 会真的 <c>git clone/fetch</c>。
    /// <para>刻意<b>不含</b> <c>InstallAsync</c>：它是否联网取决于子类有没有覆写 <c>CloneAsync</c>，
    /// 静态无法判定（实测所有 <c>InstallAsync</c> 用例要么注入 fake、要么被前置闸门挡住）。</para>
    /// </summary>
    private static readonly Regex NetworkCall = new(
        @"\.(?:CloneAsync|UpdateAsync)\s*\(",
        RegexOptions.Compiled);

    /// <summary>用例特性行，用于定位起点。</summary>
    private static readonly Regex FactAttribute = new(
        @"\[(?:Fact|Theory)\b(?<attr>[^\]]*)\]",
        RegexOptions.Compiled);

    /// <summary>
    /// 特性行之后的方法签名，捕获方法名与左花括号位置。
    /// 允许中间夹杂 <c>[InlineData(...)]</c> / <c>[MemberData(...)]</c> 等其余特性行。
    /// </summary>
    private static readonly Regex MethodSignature = new(
        @"(?:public|private|protected|internal)\s+"
        + @"(?:static\s+)?(?:async\s+)?"
        + @"(?:void|Task(?:<[^>]+>)?)\s+"
        + @"(?<name>\w+)\s*\([^)]*\)\s*"
        + @"(?<open>\{)",
        RegexOptions.Compiled);

    [Fact]
    public void NonSkippedTests_MustNotCloneFromNetworkWithBareCommand()
    {
        var testDir = LocateTestProjectDir();
        var violations = new List<string>();
        var scanned = 0;

        foreach (var file in Directory.EnumerateFiles(testDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                || file.EndsWith("ExternalProcessGuardsTests.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            var text = StripComments(File.ReadAllText(file));

            foreach (Match attr in FactAttribute.Matches(text))
            {
                // 已标 Skip 的用例：这是项目既定约定（联网用例必须 Skip），放行。
                if (attr.Groups["attr"].Value.Contains("Skip", StringComparison.Ordinal))
                    continue;

                var sig = MethodSignature.Match(text, attr.Index + attr.Length);
                if (!sig.Success) continue;

                var body = ExtractBalancedBody(text, sig.Groups["open"].Index);
                if (body is null) continue;

                scanned++;
                if (!CtorWithBareCommand.IsMatch(body) || !NetworkCall.IsMatch(body))
                    continue;

                var method = sig.Groups["name"].Value;
                violations.Add(
                    $"{Path.GetFileName(file)} :: {method} "
                    + "—— 未标 Skip，却用裸命令名构造后真的调 CloneAsync/UpdateAsync（必然发起网络）。"
                    + "改法：把 git 路径换成不存在的伪路径（如 \"/no/such/git\"），"
                    + "或加 [Fact(Skip = \"Integration: ...\")]。");
            }
        }

        // 反向自检：确保真的扫到了用例，否则「0 违规」可能只是没扫到东西。
        Assert.True(scanned > 500,
            $"[ExternalProcessGuards] 只扫到 {scanned} 个用例，明显异常（正常应 1500+）。"
            + "守卫可能因定位逻辑失效而空跑。");

        Assert.True(violations.Count == 0,
            "发现「未标 Skip 但会真的联网 clone」的用例：" + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    /// <summary>
    /// 反向自检：确认判据本身能抓到已知的坏形态，也不会误伤已知的安全形态。
    /// 否则守卫可能因正则写错而永久空跑（「测试永远绿」是最危险的绿）。
    /// </summary>
    [Theory]
    // 原始事故形态 —— 必须报
    [InlineData(@"var u = new TemplateSourceUpdater(""git"", null, null);
                  u.CloneAsync(url, dir, null, default);", true)]
    [InlineData(@"var u = new TemplateSourceUpdater(gitExe: ""git"", gitProxy: null);
                  await u.UpdateAsync(dir, url, null, default);", true)]
    [InlineData(@"var r = new GitRunner(""git"");
                  await r.CloneAsync(""clone"", url);", true)]
    // 已修好的形态 —— 不该报（伪路径必然快速失败）
    [InlineData(@"var u = new TemplateSourceUpdater(""/no/such/git"", null, null);
                  u.CloneAsync(url, dir, null, default);", false)]
    // 裸命令但只构造、不联网 —— 不该报（这是第一版 18 条假阳性的来源）
    [InlineData(@"var sut = new ComfyUIManagerInstaller(new RequirementsFileInstaller(), gitExe: ""git"");
                  Assert.False(sut.IsInstalled(env));", false)]
    // 联网方法但用伪路径 —— 不该报
    [InlineData(@"var u = new GitRunner(""C:\Program Files\git\git.exe"");
                  await u.UpdateAsync(dir, url, null, default);", false)]
    public void GuardDetectsKnownBadShapes(string code, bool shouldViolate)
    {
        var stripped = StripComments(code);
        var actual = CtorWithBareCommand.IsMatch(stripped) && NetworkCall.IsMatch(stripped);
        Assert.True(actual == shouldViolate,
            $"判据错误。代码:{Environment.NewLine}{code}{Environment.NewLine}"
            + $"期望违规={shouldViolate} 实际={actual}");
    }

    /// <summary>
    /// 从 <paramref name="openBraceIndex"/> 处的 <c>{</c> 起做花括号配平，取出完整方法体。
    /// <para>🔴 不能用「到下一个 <c>[Fact]</c> 为止」这种切法：一个类里最后一个用例的块
    /// 会一路吞到文件末尾，把<b>后面另一个类的字段/构造函数</b>也算进来 —— 实测因此
    /// 产生 13 条假阳性。</para>
    /// </summary>
    private static string? ExtractBalancedBody(string src, int openBraceIndex)
    {
        if (openBraceIndex < 0 || openBraceIndex >= src.Length || src[openBraceIndex] != '{')
            return null;

        var depth = 0;
        for (var i = openBraceIndex; i < src.Length; i++)
        {
            switch (src[i])
            {
                case '{': depth++; break;
                case '}':
                    depth--;
                    if (depth == 0) return src.Substring(openBraceIndex, i - openBraceIndex + 1);
                    break;
            }
        }
        return null; // 花括号不配平 —— 源码被截断，跳过
    }

    private static string StripComments(string src)
    {
        // 块注释先处理，避免行注释正则吃掉块注释里的 // 
        src = Regex.Replace(src, @"/\*[\s\S]*?\*/", m => new string(' ', m.Length));
        // 行注释（保留长度以维持索引结构，用空格替换避免粘连 token）
        src = Regex.Replace(src, @"//[^\r\n]*", m => new string(' ', m.Length));
        return src;
    }

    private static string LocateTestProjectDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ComfyUI.Manager.Tests.csproj")))
                return dir.FullName;

            var nested = Path.Combine(dir.FullName, "tests-wpf", "ComfyUI.Manager.Tests");
            if (File.Exists(Path.Combine(nested, "ComfyUI.Manager.Tests.csproj")))
                return nested;
        }
        throw new InvalidOperationException(
            $"[ExternalProcessGuards] 从 {AppContext.BaseDirectory} 向上 12 层"
            + " 找不到 ComfyUI.Manager.Tests.csproj —— 无法定位测试源码目录，守卫失效。");
    }
}

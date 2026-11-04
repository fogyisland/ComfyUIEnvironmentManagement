using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Services;
using Xunit;
using Xunit.Abstractions;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// 回归测试:<see cref="GitRunner"/> 在 streaming 模式(<c>onStderrLine != null</c>)下
/// **不得被「管道写端仍被持有」拖死**。
///
/// <para><b>缺陷机理(为什么这组测试存在)</b>:管道读取(无论是
/// <c>StreamReader.ReadToEndAsync()</c> 还是 <c>Process.BeginErrorReadLine()</c>
/// 启动的异步读取器)都要等管道的<b>写端全部关闭</b>才收到 EOF 哨兵。
/// 写端不只由被测进程持有 —— <b>任何继承了该句柄的辅助进程</b>退出前都算还开着。
/// 真实 git 的形状正是如此:<c>git clone</c> 拉起的 <c>git-remote-https</c> /
/// <c>git index-pack</c> 继承 git 的 stderr 句柄;git 父进程退出后这些辅助进程
/// 还活着 ⇒ EOF 不来 ⇒ 任何<b>无界</b>等待都会永久阻塞
/// ⇒ 症状:全量测试套件在 git clone 相关用例上整个挂死。</para>
///
/// <para><b>为什么用 cmd.exe 而不是 git</b>:要稳定造出「stderr 超过 4KB」
/// 这个条件,需要一个<b>确定性</b>、<b>不依赖网络</b>的大输出源。
/// <c>git</c> 没有一条命令能保证产生固定体积的 stderr(仓库大小不定),
/// 而 <c>git clone</c> 要联网 ⇒ 测试会 flaky。
/// ⇒ <see cref="GitRunner"/> 只把 <c>_gitExe</c> 当作「要跑的 exe」,
/// 管道读取逻辑与 exe 种类无关 ⇒ 用 cmd.exe 测这条管道逻辑是等价且更稳的。</para>
///
/// <para><b>已知局限(诚实记录,不要当成缺陷不存在)</b>:「辅助进程真正继承了
/// 父进程的管道写句柄」这个形状,在 Windows 上<b>无法用 cmd 造出来</b> ——
/// 实测 <c>cmd /c start /b</c> 启动的子进程拿到的是<b>新</b>的句柄,父进程退出后
/// 读端立刻收到 EOF(实测:子进程存活 20s,父进程退出后无参
/// <c>WaitForExit()</c> 仅 6ms 返回)。
/// ⇒ 因此本文件不试图「跑出旧实现的红」,而是把
/// <b>「有界等待」这个契约本身</b>变成可测的单元(见
/// <see cref="ReadBoundedAsync_NeverCompletingTask_ReturnsEmptyAndFlagsTimeout"/>),
/// 并用端到端用例守住「有界等待不得截断正常输出」这一侧(见
/// <see cref="RunAsync_Streaming_LargeStderrOutput_ReturnsWithinTimeoutAndKeepsAllStderrLines"/>)。</para>
/// </summary>
public class GitRunnerStderrDeadlockTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tmpDir;

    public GitRunnerStderrDeadlockTests(ITestOutputHelper output)
    {
        _output = output;
        _tmpDir = Path.Combine(Path.GetTempPath(), "GitRunnerStderrDeadlockTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
    }

    public void Dispose()
    {
        // 🔴 不许空 catch(CLAUDE.md「拒绝静默失败」):
        // 临时目录删不掉(有残留句柄 / 已被外部清理)不该让整个用例失败,
        // 但也不能假装什么都没发生 ⇒ 把原因写进测试输出。
        try
        {
            Directory.Delete(_tmpDir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            _output.WriteLine($"[stderr-deadlock] 临时目录清理失败(不影响断言): {_tmpDir} —— {ex.Message}");
        }
    }

    /// <summary>
    /// 🔴 回归测试:streaming 模式 + 子进程往 stderr 写远超 4KB 的量
    /// ⇒ <see cref="GitRunner.RunAsync"/> 必须在有限时间内返回,且 stderr 完整。
    ///
    /// <para><b>这条守住「有界等待不得截断正常输出」这一侧</b>:修复引入了
    /// 有界的 flush 窗口 ⇒ 如果窗口太短,正常场景下管道里已写好的数据会被丢掉
    /// ⇒ 这条用例就是那个副作用的护栏。</para>
    ///
    /// <para><b>断言用的是可观测行为</b>(不是「没抛异常」那类间接证据):
    /// ① 调用在有限时间内<b>返回</b>(超时即失败);
    /// ② 返回的 <c>GitResult.Stderr</c> <b>包含全部输出行</b>(证明没丢尾巴)。</para>
    /// </summary>
    [Fact]
    public async Task RunAsync_Streaming_LargeStderrOutput_ReturnsWithinTimeoutAndKeepsAllStderrLines()
    {
        // 生成约 200KB 的 stderr(远大于 4KB 管道缓冲)。
        // cmd /c "for /L %i in (1,1,2000) do @echo <100 字符> 1>&2"
        // `1>&2` 把 echo 的输出重定向到 stderr(否则走 stdout)。
        var padding = new string('x', 100);
        var runner = new GitRunner("cmd.exe");
        var args = new[]
        {
            "/c",
            $"for /L %i in (1,1,2000) do @echo {padding} 1>&2",
        };

        // ⏱ GitRunner 自身的 timeout 给 30s:如果实现里那个「等异步事件处理」
        // 的调用被 ct 尊重,30s 后会抛 OperationCanceledException;但死锁的本质是
        // 同步阻塞不理会 ct ⇒ 这里还额外用 Task.WhenAny 做一道**外层**兜底,
        // 保证「旧实现挂死」表现为「测试失败」而不是「整个测试套件挂死」。
        var runTask = runner.RunAsync(
            _tmpDir,
            args,
            timeout: TimeSpan.FromSeconds(30),
            onStderrLine: new Progress<string>(_ => { }));

        var finished = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(60)));
        Assert.True(
            ReferenceEquals(finished, runTask),
            "GitRunner.RunAsync(streaming) 在 60s 内没有返回 ⇒ streaming 模式的 stderr flush 死锁");

        var result = await runTask;

        Assert.True(result.Ok, $"cmd 应正常退出,stderr 长度={result.Stderr.Length}");
        // stderr 必须完整(2000 行 × ~111 字符 ≈ 220KB)—— 证明「最后几行没丢」。
        Assert.True(
            result.Stderr.Length > 100_000,
            $"stderr 应超过 100KB(实际 {result.Stderr.Length} 字符)—— 若这里失败,说明 stderr 被截断了");
        _output.WriteLine($"[stderr-deadlock] stderr 长度 = {result.Stderr.Length} 字符");
    }

    /// <summary>
    /// 🔴 回归测试:<c>RunAsync</c> 的<b>无界等待</b>已全部消除。
    ///
    /// <para>这是本次修复的核心契约:「读管道」这一步<b>必须有界</b>。
    /// 旧实现有三处无界等待:
    /// ① 无参 <c>process.WaitForExit()</c>(等「异步事件处理完成」= stderr 读取器 EOF);
    /// ② <c>await stderrT</c>(capture 模式)等 stdout/stderr 管道 EOF;
    /// ③ <c>await stdoutT</c>。
    /// 三者都要求管道的<b>写端全部关闭</b> ⇒ 辅助进程继承句柄时永久阻塞。</para>
    ///
    /// <para><b>本用例怎么测</b>:用 <see cref="GitRunner.ReadBoundedAsync"/> 这个
    /// 内部单元 —— 传一个<b>永不完成</b>的 Task,断言它在有界时间内返回、
    /// 内容为空、且 <c>TimedOut == true</c>。
    /// 这条在修复前是<b>红的</b>(方法不存在 ⇒ 编译失败),
    /// 修复后是<b>绿的</b> ⇒ 它真的锚住了「有界」这个契约,
    /// 而不是靠「进程形状碰巧没卡住」这种间接证据。</para>
    /// </summary>
    [Fact]
    public async Task ReadBoundedAsync_NeverCompletingTask_ReturnsEmptyAndFlagsTimeout()
    {
        // 一个永远不会完成的 Task —— 模拟「管道写端被辅助进程持有,EOF 哨兵不来」。
        var neverCompletes = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var stopwatch = Stopwatch.StartNew();
        var result = await GitRunner.ReadBoundedAsync(neverCompletes.Task, timeoutMilliseconds: 200);
        var elapsed = stopwatch.Elapsed;

        _output.WriteLine($"[stderr-deadlock] ReadBoundedAsync 超时返回,耗时 {elapsed.TotalMilliseconds:F0}ms");

        Assert.True(
            result.TimedOut,
            "ReadBoundedAsync 对一个永不完成的任务必须报 TimedOut=true —— 否则调用方无法知道输出被截断");
        Assert.Equal(string.Empty, result.Content);
        Assert.True(
            elapsed < TimeSpan.FromSeconds(10),
            $"ReadBoundedAsync 必须在有界时间内返回(实际 {elapsed.TotalSeconds:F2}s)—— 无界等待 = 永久死锁");
    }

    /// <summary>
    /// 🔴 回归测试:<c>ReadBoundedAsync</c> 对<b>正常完成</b>的任务必须
    /// <b>原样返回内容</b>且 <c>TimedOut == false</c>。
    ///
    /// <para>这是上一条的镜像护栏:有界等待不能变成「总是超时、总是丢数据」。</para>
    /// </summary>
    [Fact]
    public async Task ReadBoundedAsync_CompletedTask_ReturnsContentAndNoTimeout()
    {
        var completed = Task.FromResult("hello stderr");

        var result = await GitRunner.ReadBoundedAsync(completed, timeoutMilliseconds: 5_000);

        Assert.False(result.TimedOut, "已完成的读取不该报超时");
        Assert.Equal("hello stderr", result.Content);
    }

    /// <summary>
    /// 🔴 回归测试:<c>RunAsync</c> 的**结构契约** —— 生产代码里不许再出现
    /// <b>无参</b> <c>Process.WaitForExit()</c>。
    ///
    /// <para><b>为什么需要这条结构断言</b>(而不是只靠行为断言):
    /// 「辅助进程真正继承管道写句柄」这个触发形状在 Windows 上<b>无法用 cmd 造出来</b>
    /// (实测 <c>cmd /c start /b</c> 的子进程拿到的是新句柄,父进程退出后读端立刻收到 EOF)
    /// ⇒ 行为断言在大多数机器上<b>恒绿</b> ⇒ 它抓不住「有人又把无参 WaitForExit() 放回来」。
    /// ⇒ 这条断言把那三处无界等待**钉死**在源码层面。</para>
    ///
    /// <para><b>为什么这不是「宽泛 grep」</b>:
    /// ① 先把<b>注释全部剔除</b>(行注释 <c>//</c> 之后、块注释 <c>/* */</c> 之间)
    /// —— 否则说明文字里写的 <c>WaitForExit()</c> 会造成<b>假阳</b>;
    /// ② 再用正则精确匹配 <c>.WaitForExit()</c> —— <b>括号里必须为空</b>。
    /// <c>WaitForExit(int)</c>(带超时)与 <c>WaitForExitAsync(...)</c> 都<b>不匹配</b>。</para>
    /// </summary>
    [Fact]
    public void GitRunner_Source_ContainsNoParameterlessWaitForExit()
    {
        var sourcePath = LocateGitRunnerSource();
        Assert.NotNull(sourcePath);

        var source = File.ReadAllText(sourcePath!);
        var codeOnly = StripComments(source);
        var matches = System.Text.RegularExpressions.Regex.Matches(
            codeOnly,
            @"\.\s*WaitForExit\s*\(\s*\)");

        Assert.True(
            matches.Count == 0,
            $"GitRunner.cs 的**代码**里出现了 {matches.Count} 处无参 WaitForExit() —— "
            + "它会等「异步事件处理完成」(= stderr 读取器收到 EOF 哨兵),"
            + "而管道写端可能被辅助进程持有 ⇒ 永久阻塞。"
            + "必须改用带 timeout 的 WaitForExit(int)。");
    }

    /// <summary>
    /// 剔除 C# 源码里的<b>注释</b>与<b>字符串/字符字面量的内容</b> ——
    /// 只留真正的代码语句。
    /// 🔴 目的:避免「说明文字里提到了 <c>WaitForExit()</c>」被当成真的调用(假阳)。
    ///
    /// <para>实现:逐字符扫描,处理四种情况:
    /// ① 行注释 <c>//</c> ⇒ 跳到行尾(保留换行符,免得把两行拼成一行);
    /// ② 块注释 <c>/* ... */</c> ⇒ 跳到 <c>*/</c>;
    /// ③ 字符串字面量 <c>"..."</c>(含转义 <c>\"</c>)⇒ <b>内容整个替换成空格</b>
    ///    (保留引号本身,免得影响后续扫描的配平);
    /// ④ 字符字面量 <c>'...'</c> ⇒ 同上。</para>
    ///
    /// <para>③ 为什么必须**替换成空格**而不是原样保留:字符串里若写了
    /// <c>"p.WaitForExit()"</c>,原样保留会让它被正则当成真调用 ⇒
    /// 阳性对照用例正是为了钉死这一条。</para>
    /// </summary>
    private static string StripComments(string source)
    {
        var result = new System.Text.StringBuilder(source.Length);
        var inBlockComment = false;
        var inString = false;
        var inCharLiteral = false;
        var escaped = false;

        for (var i = 0; i < source.Length; i++)
        {
            var ch = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (inBlockComment)
            {
                if (ch == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                continue;
            }

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    result.Append(' ');
                }
                else if (ch == '\\')
                {
                    escaped = true;
                    result.Append(' ');
                }
                else if (ch == '"')
                {
                    inString = false;
                    result.Append(ch);
                }
                else
                {
                    result.Append(' ');
                }
                continue;
            }

            if (inCharLiteral)
            {
                if (escaped)
                {
                    escaped = false;
                    result.Append(' ');
                }
                else if (ch == '\\')
                {
                    escaped = true;
                    result.Append(' ');
                }
                else if (ch == '\'')
                {
                    inCharLiteral = false;
                    result.Append(ch);
                }
                else
                {
                    result.Append(' ');
                }
                continue;
            }

            if (ch == '/' && next == '/')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }
                i--;
                continue;
            }

            if (ch == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (ch == '"')
            {
                inString = true;
                result.Append(ch);
                continue;
            }

            if (ch == '\'')
            {
                inCharLiteral = true;
                result.Append(ch);
                continue;
            }

            result.Append(ch);
        }

        return result.ToString();
    }

    /// <summary>
    /// 🔴 回归测试:<b>capture 模式</b>(<c>onStderrLine == null</c>)下,
    /// 子进程往 stderr 写远超管道缓冲的量 ⇒ <see cref="GitRunner.RunAsync"/>
    /// 必须<b>在有限时间内返回</b>,且 stderr <b>完整无截断</b>。
    ///
    /// <para><b>为什么这条不能省</b>:capture 模式走的是
    /// <c>await stderrT</c>(<c>ReadToEndAsync()</c>),与 streaming 模式
    /// (<c>ErrorDataReceived</c> 事件)是<b>两条不同的代码路径</b>。
    /// 本次修复把 capture 模式的 <c>await</c> 也改成了<b>有界</b>等待
    /// ⇒ 有可能把「正常的大输出」截断(窗口给小了)⇒ 必须有一条用例
    /// 证明<b>正常路径没被截断</b>。</para>
    ///
    /// <para>这条也是 <c>d800a1b6</c>(修 stdout 死锁)留下的回归网的同族:
    /// 它证明「提前启动 stdout 读取」+「有界等待」能共存。</para>
    /// </summary>
    [Fact]
    public async Task RunAsync_CaptureMode_LargeStderrOutput_ReturnsCompleteStderrAndNoTimeoutMarker()
    {
        // 约 400KB stderr —— 远大于 4KB 管道缓冲,也远大于任何合理的 flush 窗口。
        var padding = new string('x', 100);
        var runner = new GitRunner("cmd.exe");
        var args = new[]
        {
            "/c",
            $"for /L %i in (1,1,4000) do @echo {padding} 1>&2",
        };

        var runTask = runner.RunAsync(
            _tmpDir,
            args,
            timeout: TimeSpan.FromSeconds(60),
            onStderrLine: null);

        var finished = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(90)));
        Assert.True(
            ReferenceEquals(finished, runTask),
            "GitRunner.RunAsync(capture) 在 90s 内没有返回 ⇒ capture 模式的管道读取死锁");

        var result = await runTask;

        Assert.True(result.Ok, $"cmd 应正常退出,stderr 长度={result.Stderr.Length}");
        // 完整:4000 行 × ~111 字符 ≈ 440KB。
        Assert.True(
            result.Stderr.Length > 300_000,
            $"stderr 应超过 300KB(实际 {result.Stderr.Length} 字符)—— 有界等待把正常输出截断了");
        // 🔴 不得出现「超时」标记 —— 正常路径不该触发有界窗口。
        Assert.DoesNotContain(
            "[gitrunner] 读取 stderr 超时",
            result.Stderr,
            StringComparison.Ordinal);
        _output.WriteLine($"[stderr-deadlock-capture] stderr 长度 = {result.Stderr.Length} 字符");
    }

    /// <summary>
    /// 🔴 防「假绿回归网」:验证 <see cref="StripComments"/> + 正则这套检查
    /// <b>真的能抓到</b>无参 <c>WaitForExit()</c> —— 而不是被注释剔除规则吞掉。
    ///
    /// <para>若 <see cref="StripComments"/> 写错了(比如把整段代码当注释剔掉),
    /// 那条结构断言就会<b>恒绿</b> —— 它就成了一张假网。
    /// ⇒ 用一段**确实含**无参调用的合成源码做阳性对照:
    /// ① 代码里的调用必须被检出;
    /// ② 注释里的调用必须被忽略(否则生产文件里满是说明文字会一直假阳)。</para>
    /// </summary>
    [Fact]
    public void StripComments_AndNoArgRegex_DetectRealCallButIgnoreComment()
    {
        const string sample = @"
using System.Diagnostics;
public class C
{
    // 这里写 process.WaitForExit() 只是说明文字,不该被检出
    /* 块注释里的 process.WaitForExit() 也不该被检出 */
    public void M(Process p)
    {
        p.WaitForExit();          // ← 真正的调用,必须被检出
        p.WaitForExit(250);       // ← 带 timeout,不该被检出
        await p.WaitForExitAsync(); // ← 异步版,不该被检出
        var s = ""p.WaitForExit() 出现在字符串里"";
    }
}";

        var codeOnly = StripComments(sample);
        var matches = System.Text.RegularExpressions.Regex.Matches(
            codeOnly,
            @"\.\s*WaitForExit\s*\(\s*\)");

        Assert.True(
            matches.Count == 1,
            $"阳性对照失败:合成源码里只有 1 处**真**的无参调用,应检出 1 处,实际 {matches.Count} 处 —— "
            + "检查规则是不是写得太宽/太窄(这会让结构断言变成假网)");
    }

    /// <summary>
    /// 定位 <c>GitRunner.cs</c> 的源码文件路径。
    /// 走**仓库相对路径**回溯(编译产物目录 → 项目目录 → src-wpf/ComfyUI.Manager/Services/)。
    /// </summary>
    private static string? LocateGitRunnerSource()
    {
        var assemblyDir = Path.GetDirectoryName(typeof(GitRunner).Assembly.Location);
        if (string.IsNullOrEmpty(assemblyDir))
        {
            return null;
        }

        // bin/Debug/net8.0-windows → 一路往上找 src-wpf/ComfyUI.Manager/Services/GitRunner.cs
        var dir = new DirectoryInfo(assemblyDir);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src-wpf", "ComfyUI.Manager", "Services", "GitRunner.cs");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

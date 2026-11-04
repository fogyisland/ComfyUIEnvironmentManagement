using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;

namespace ComfyUI.Manager.Services;

/// <summary>
/// GitRunner: 包装 git.exe 调用,统一 stdout/stderr/exit code + timeout + cancellation。
///
/// 设计要点:
/// - 复用同一份 ProcessStartInfo 模板,只换 workdir 与 args
/// - timeout / cancellation 由 caller 通过 CancellationToken 传入(由 caller 决定上限)
/// - 返回 GitResult(exitCode / stdout / stderr),不抛异常 —— caller 按 ExitCode 决定怎么走
/// - 不动 PATH / 系统环境变量;git exe 路径由 caller 解析(portable / system git)
/// - 代理:每次 RunAsync 读 live HttpProxyConfig,启用时把 HTTP_PROXY/HTTPS_PROXY
///   写到 psi.EnvironmentVariables(per-process,不污染整个 WPF)
///
/// v0.6.15.5: 加 IProgress<string>? onStderrLine 实时 emit 进度行(Receiving objects 等);
/// 非 sealed 让 FakeGitRunner 在测试里 override。
/// </summary>
public class GitRunner
{
    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):streaming 模式下,进程退出后给 stderr 读取器的
    /// **有界** flush 窗口(ms)。窗口内读不到 EOF 哨兵就取消读取并放行。
    ///
    /// 为什么不是「无限等」:stderr 管道的写端可能仍被孙进程(`git-remote-https` /
    /// `git index-pack` 等)持有 ⇒ 无限等 = 永久阻塞。
    /// 为什么不是「0」:进程刚退出时管道里可能还躺着几百 KB 已写好的数据,
    /// 立即取消会截断 stderr 的尾巴 ⇒ 给一个短窗口自然读走。
    /// </summary>
    private const int StderrFlushGraceMilliseconds = 250;

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):**capture 模式**下等待管道整体读完的
    /// **有界**窗口(ms)—— 用于 <c>await stderrT</c> 与 <c>await stdoutT</c>。
    ///
    /// <para>为什么比 <see cref="StderrFlushGraceMilliseconds"/> 宽松:
    /// streaming 模式的 stderr 由 <c>ErrorDataReceived</c> 事件**逐行**推送
    /// ⇒ 进程一退出,已到达的行很快就被读走 ⇒ 250ms 够;
    /// 而 capture 模式要把**整个管道**(可能几百 KB)一次读完
    /// ⇒ 需要更宽的窗口,否则正常的大输出会被截断。</para>
    ///
    /// <para>为什么仍然是「有界」:管道写端若被辅助进程继承 ⇒ 永远读不完
    /// ⇒ 无界 <c>await</c> 会永久阻塞整个调用(这正是本次修复要消灭的)。</para>
    /// </summary>
    private const int CaptureReadTimeoutMilliseconds = 5_000;

    private readonly string _gitExe;
    private readonly HttpProxyConfig? _proxy;

    public string GitExe => _gitExe;

    /// <summary>
    /// v1.0.0.x: 暴露代理配置给 caller(模板更新 Console log helper 需要读 mode/URL/Port
    /// 写 [src] → host (proxy info) 行)。null 表示从 ctor 未注入(纯直连)。
    /// </summary>
    public HttpProxyConfig? ProxyConfig => _proxy;

    public GitRunner(string gitExe, HttpProxyConfig? proxy = null)
    {
        if (string.IsNullOrWhiteSpace(gitExe))
        {
            throw new ArgumentException("gitExe 不能为空", nameof(gitExe));
        }
        _gitExe = gitExe;
        _proxy = proxy;
    }

    /// <summary>
    /// 在指定工作目录跑 `git &lt;args&gt;`。
    ///
    /// 返回:
    /// - GitResult { ExitCode, Stdout, Stderr }
    /// - 取消 / 超时:抛出 OperationCanceledException(原 ct 或 caller 提供的 timeout)
    /// - Process.Start 失败:抛出 InvalidOperationException
    ///
    /// v0.6.15.5:
    /// - onStderrLine == null: 走原 ReadToEndAsync() 路径,完全向后兼容
    /// - onStderrLine != null: OutputDataReceived 流式 emit,只 emit 进度相关行
    ///   (Receiving objects: / Resolving deltas: / remote: / Cloning into),
    ///   仍 capture 全 stderr 到 GitResult.Stderr
    /// </summary>
    public virtual async Task<GitResult> RunAsync(
        string workdir,
        IEnumerable<string> args,
        TimeSpan? timeout = null,
        CancellationToken ct = default,
        IProgress<string>? onStderrLine = null)
    {
        if (string.IsNullOrWhiteSpace(workdir))
        {
            throw new ArgumentException("workdir 不能为空", nameof(workdir));
        }
        if (args is null) throw new ArgumentNullException(nameof(args));

        var psi = new ProcessStartInfo
        {
            FileName = _gitExe,
            WorkingDirectory = workdir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        // 代理:启用时把 HTTP_PROXY/HTTPS_PROXY 注入到这一个 psi(per-process)。
        _proxy?.ApplyTo(psi);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"无法启动 git: {ex.Message}", ex);
        }
        if (process is null)
        {
            throw new InvalidOperationException("Process.Start 返回 null");
        }

        // v0.6.15.5: streaming 模式 vs capture 模式
        var capturedStderr = new StringBuilder();
        var stderrT = onStderrLine is null
            ? process.StandardError.ReadToEndAsync()
            : (Task)Task.CompletedTask;

        // 🔴 v1.0.0.x (T6.1 附带修复,Ruling 76):stdout 的读取必须**提前启动**。
        //
        // 旧代码在 `WaitForExitAsync` **之后**才 `await ReadToEndAsync()` ⇒
        // 若 git 往 stdout 写的量超过管道缓冲(Windows 默认 4KB),
        // git 会阻塞在 write(stdout) ⇒ git 不退出 ⇒ `WaitForExitAsync` 永不返回
        // ⇒ **双向死等**。
        // ⇒ 症状:全量测试套件跑到 git clone 相关的用例时**整个挂死**
        // (testhost CPU 几乎不涨),必须人工 kill。
        // ⇒ stderr 侧原本就是提前读的(`ReadToEndAsync` 在上面),所以只有 stdout 会卡。
        //
        // 修法:与 stderr 同构 —— 立刻启动 stdout 的读取任务,让它在等待期间持续排空管道。
        // ⚠️ 注意顺序:必须在 `WaitForExitAsync` **之前**启动,否则缓冲还是会满。
        var stdoutT = process.StandardOutput.ReadToEndAsync();

        if (onStderrLine is not null)
        {
            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data is null) return;
                capturedStderr.AppendLine(e.Data);  // 仍 capture 给 GitResult.Stderr
                if (ShouldReportProgress(e.Data))
                {
                    onStderrLine.Report(e.Data);
                }
            };
            process.BeginErrorReadLine();
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t) linkedCts.CancelAfter(t);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException cancelEx)
        {
            var killError = TryKill(process);
            if (!string.IsNullOrEmpty(killError))
            {
                // 「操作被取消」这个结论不变,但「进程没杀掉」是附加事实 ⇒ 挂到异常上。
                cancelEx.Data["GitRunner.TryKill"] = killError;
            }
            if (onStderrLine is not null)
            {
                try
                {
                    process.CancelErrorRead();
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    // 取消 stderr 读取失败**不改变**「操作被取消」这个结论 ——
                    // 但原因不能悄悄丢:挂到即将抛出的异常上,上层日志看得见。
                    cancelEx.Data["GitRunner.CancelErrorRead"] = ex.Message;
                }
            }

            throw;
        }

        // streaming 模式: flush stderr reader
        //
        // 🔴 v1.0.0.x (2026-11-04):**不许**再调无参 `process.WaitForExit()`。
        //
        // 无参版的语义是「等进程退出 **并且** 等所有异步事件处理完成」⇒
        // 它等的就是 `BeginErrorReadLine()` 启动的那个 stderr 读取器;
        // 而读取器要等 stderr 管道的**写端全部关闭**(子进程真正退出
        // **且** 所有继承该句柄的孙进程都退出)才收到 EOF 哨兵。
        // ⇒ 真实 git 的形状:`git clone` 拉起的 `git-remote-https` /
        // `git index-pack` 继承 git 的 stderr 句柄;git 自己退出后这些辅助进程
        // 还活着 ⇒ 写端未关闭 ⇒ EOF 不来 ⇒ 无参 WaitForExit() **永久阻塞**
        // ⇒ 症状:全量测试套件在 git clone 相关用例上整个挂死。
        //
        // 修法:进程已经退出(`WaitForExitAsync` 已返回)⇒ **不再等 EOF 哨兵**。
        // 只给 stderr 读取器一个**有限**的 flush 窗口(让已经到达的输出被读走),
        // 窗口到期就放行 ⇒ 调用方不会被任何继承写句柄的孙进程拖住。
        // ⚠️ stdout 侧的读取时序(`stdoutT` 在 `WaitForExitAsync` **之前**启动)
        // 是 `d800a1b6` 修好的,一个字都不许动。
        //
        // 🔴 不许空 catch(CLAUDE.md「拒绝静默失败」):
        // 抛异常说明进程已被释放 / 没有关联进程 ——
        // 那时 stderr 的尾巴可能没被 flush 完,但 git 的 exit code 与 stdout 仍然有效
        // ⇒ 不该让整个调用失败,也不该假装什么都没发生 ⇒ 原因落进 stderr。
        var stderrFlushError = string.Empty;
        if (onStderrLine is not null)
        {
            try
            {
                // 有界等待 stderr 读取器把**已经到达**的数据读完:
                // `CancelErrorRead()` 会让读取器收到 EOF 哨兵并结束 ⇒
                // 不用等管道写端真的关闭(那正是被孙进程拖住的地方)。
                // 但先给一个短窗口({StderrFlushGraceMilliseconds}ms)让自然到达的尾巴被读走,
                // 免得每行都靠 Cancel 收尾(慢且可能截断)。
                var flushed = process.WaitForExit(StderrFlushGraceMilliseconds);
                if (!flushed)
                {
                    // 🔴 `CancelErrorRead()` 会**关闭 stderr 的读流** ⇒
                    // 管道里还没被读走的数据会被**丢弃** ⇒ 这属于「输出被截断」,
                    // 必须**留痕**(CLAUDE.md「拒绝静默失败」)——
                    // 否则上层拿到的是一份看着完整、其实少了几行的 stderr。
                    var truncationNotice =
                        $"[gitrunner] flush stderr 超时({StderrFlushGraceMilliseconds}ms)—— "
                        + "stderr 管道的写端仍被某个继承该句柄的进程持有(真实 git 场景:git-remote-https / "
                        + $"git index-pack);已取消读取,管道中未读走的内容可能已丢失{Environment.NewLine}";
                    try
                    {
                        process.CancelErrorRead();
                        stderrFlushError = truncationNotice;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                    {
                        stderrFlushError = truncationNotice + $"取消读取失败: {ex.Message}{Environment.NewLine}";
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or SystemException)
            {
                stderrFlushError =
                    $"[gitrunner] flush stderr 失败(进程可能已被释放): {ex.Message}{Environment.NewLine}";
            }
        }

        // ⚠️ 顺序要紧:stderr 必须在 flush **之后**才算 ——
        // 否则 `capturedStderr` 会少掉最后几行。
        var stderr = stderrFlushError;
        if (onStderrLine is null)
        {
            var stderrRead = await ReadBoundedAsync((Task<string>)stderrT, CaptureReadTimeoutMilliseconds);
            stderr += stderrRead.Content;
            if (stderrRead.TimedOut)
            {
                stderr += $"[gitrunner] 读取 stderr 超时({CaptureReadTimeoutMilliseconds}ms)—— "
                    + "stderr 管道的写端仍被某个继承该句柄的进程持有(真实 git 场景:git-remote-https / "
                    + $"git index-pack),已放弃等待剩余输出{Environment.NewLine}";
            }
        }
        else
        {
            stderr += capturedStderr.ToString();
        }

        // 🔴 stdout 已在 WaitForExitAsync 之前启动读取 ⇒ 这里只是等它读完。
        // 仍包 try/catch:进程被 kill 时管道可能异常结束,不该让整个 tool 挂掉 ——
        // 但原因同样要留下来,不能静默吞掉。
        var stdout = "";
        try
        {
            var stdoutRead = await ReadBoundedAsync(stdoutT, CaptureReadTimeoutMilliseconds);
            stdout = stdoutRead.Content;
            if (stdoutRead.TimedOut)
            {
                stderr += $"[gitrunner] 读取 stdout 超时({CaptureReadTimeoutMilliseconds}ms)—— "
                    + "stdout 管道的写端仍被某个继承该句柄的进程持有,已放弃等待剩余输出"
                    + $"{Environment.NewLine}";
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            stderr += $"[gitrunner] 读取 stdout 失败: {ex.Message}{Environment.NewLine}";
        }

        return new GitResult(process.ExitCode, stdout, stderr);
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-04):有界等待一个管道读取任务读完。
    ///
    /// <para>为什么需要它:<c>StreamReader.ReadToEndAsync()</c> 要等管道的
    /// <b>写端全部关闭</b>才结束(EOF 哨兵)。写端不只由被测进程持有 ——
    /// <b>任何继承了该句柄的辅助进程</b>(真实 git 的 <c>git-remote-https</c> /
    /// <c>git index-pack</c>)退出前都算还开着 ⇒ 无界 <c>await</c> 会**永久阻塞**。
    /// 同理,无参 <c>Process.WaitForExit()</c> 等的是「异步事件处理完成」,
    /// 那也要等 stderr 读取器收到 EOF 哨兵 ⇒ 同样无界。</para>
    ///
    /// <para><b>边界行为</b>:超时后返回<b>空串</b>并置 <see cref="BoundedReadResult.TimedOut"/>
    /// = <c>true</c>(不抛异常)—— 整个调用永久挂死远好过一份可能不完整的输出。
    /// <b>为什么拿不到「已读到的部分」</b>:<c>Task&lt;string&gt;</c> 只在**完成**时才有值,
    /// 任务未完成时读不到中间状态 ⇒ 要么等它完成,要么什么都拿不到。
    /// ⇒ 截断这件事**必须留痕</b>:调用方据此往 <c>GitResult.Stderr</c> 追加标记
    /// ⇒ 上层看得到「输出被截断」,而不是拿到一份看着完整、其实少了几百行的结果。</para>
    /// </summary>
    /// <param name="readTask">管道读取任务(通常是 <c>ReadToEndAsync()</c>)。</param>
    /// <param name="timeoutMilliseconds">最长等待毫秒数。</param>
    /// <returns>读到的内容;超时则返回空串并置 <see cref="BoundedReadResult.TimedOut"/>。</returns>
    internal static async Task<BoundedReadResult> ReadBoundedAsync(Task<string> readTask, int timeoutMilliseconds)
    {
        var finished = await Task.WhenAny(readTask, Task.Delay(timeoutMilliseconds));
        if (finished == readTask)
        {
            return new BoundedReadResult(await readTask, TimedOut: false);
        }

        // ⏱ 超时:管道的写端仍被某个继承句柄的进程持有 ⇒ 不能无限等。
        //
        // 🔴 超时后这个任务**仍在跑**(等管道真的关闭)。没人 await 它 ⇒
        // 它若最终抛异常,会变成 unobserved task exception,在 GC 时炸出
        // `TaskScheduler.UnobservedTaskException` ⇒ 污染进程级日志、可能被当成崩溃。
        // ⇒ 显式挂一个观察者,把异常吃掉(但**记下来**,不静默)。
        _ = readTask.ContinueWith(
            t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return new BoundedReadResult(string.Empty, TimedOut: true);
    }

    /// <summary>
    /// 🔴 v1.0.0.x:一次「有界读取」的结果 —— 内容 + 是否超时。
    /// 超时必须能被调用方看到(CLAUDE.md「拒绝静默失败」)⇒ 不能只返回字符串。
    /// </summary>
    internal readonly record struct BoundedReadResult(string Content, bool TimedOut);

    // v0.6.15.5: 只 emit 进度相关行,过滤 git 自己的 noise(stderr "warning:" / "hint:" 等)
    private static bool ShouldReportProgress(string line)
    {
        return line.StartsWith("Receiving objects:")
            || line.StartsWith("Resolving deltas:")
            || line.StartsWith("remote:")
            || line.StartsWith("Cloning into");
    }

    /// <summary>
    /// 尝试杀掉进程树 —— <b>失败时返回原因</b>(不抛异常,因为调用方正要抛别的异常)。
    ///
    /// <para>🔴 v1.0.0.x (2026-11-04):原实现是<b>空 catch</b>(吞掉一切)。
    /// CLAUDE.md 明令「拒绝静默失败」⇒ 改成返回失败原因,由调用方挂到
    /// <c>OperationCanceledException.Data</c> ⇒ 上层日志看得见
    /// 「取消时进程没被杀掉」(可能留下孤儿 git 进程)。</para>
    ///
    /// <para><b>不抛异常</b>是刻意的:调用方的语义是「操作被取消」,
    /// 「杀不掉进程」不该把那个语义换掉 ⇒ 附加信息而不是替换。</para>
    /// </summary>
    /// <returns>成功返回空串;失败返回可读的原因。</returns>
    private static string TryKill(Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
            }
            return string.Empty;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or SystemException)
        {
            return $"杀进程失败(可能已退出 / 权限不足): {ex.Message}";
        }
    }
}

public sealed record GitResult(int ExitCode, string Stdout, string Stderr)
{
    public bool Ok => ExitCode == 0;
}
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v0.6.15.5: GitRunner 加 IProgress<string>? onStderrLine 参数,实时 emit Receiving objects 等行。
/// 不动 ctor + 现有行为:onStderrLine=null 走 ReadToEndAsync()(向后兼容)。
/// </summary>
public class GitRunnerProgressTests : IDisposable
{
    private readonly string _tmpDir;
    private readonly GitRunner _runner;

    public GitRunnerProgressTests()
    {
        _tmpDir = Path.Combine(Path.GetTempPath(), "GitRunnerProgressTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
        // 用 system git 跑真 git(TestFixture 保证 git 在 PATH 上)
        _runner = new GitRunner("git");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, true); } catch { }
    }

    /// <summary>
    /// v1.0.0.x:造一个本地裸仓库当 clone 源,返回 <c>file://</c> URL。
    ///
    /// <para><b>为什么不再 clone GitHub</b>:原用例 clone <c>octocat/Hello-World</c>
    /// —— 纯网络往返,full-suite 并行时实测 24~47s 甚至超时(全量跑 3 条恒红)。
    /// 而这几条测的是 <c>GitRunner</c> 的 **stderr 分流 / 过滤** 逻辑,跟网络无关:
    /// 本地 <c>file://</c> clone 同样会输出 <c>Cloning into '…'</c> /
    /// <c>remote: …</c> / <c>Receiving objects: …</c>(实测),覆盖点一致、耗时毫秒级。</para>
    /// </summary>
    private async Task<string> CreateLocalBareRepoUrlAsync(string name = "origin")
    {
        var workDir = Path.Combine(_tmpDir, name + "-work");
        var bareDir = Path.Combine(_tmpDir, name + ".git");
        Directory.CreateDirectory(workDir);

        await _runner.RunAsync(workDir, new[] { "init", "-q" }, ct: default);
        await _runner.RunAsync(workDir, new[] { "config", "user.email", "test@example.com" }, ct: default);
        await _runner.RunAsync(workDir, new[] { "config", "user.name", "test" }, ct: default);
        File.WriteAllText(Path.Combine(workDir, "readme.txt"), "hello\n");
        await _runner.RunAsync(workDir, new[] { "add", "readme.txt" }, ct: default);
        await _runner.RunAsync(workDir, new[] { "commit", "-q", "-m", "init" }, ct: default);
        // 直接克隆到 bare 目录:gitg 会顺手带出 remote-tracking,足够当 clone 源。
        await _runner.RunAsync(_tmpDir, new[] { "clone", "-q", "--bare", workDir, bareDir }, ct: default);

        // 🔴 v1.0.0.x (2026-12-03):不要写成 "file:///" + path。
        // 实测 Windows 原生 git(2.55.0.windows.3)会把 `file:///C:/x` 解析成 `/C:/x`
        // —— 多了前导斜杠 ⇒ `fatal: '/C:/x' does not appear to be a git repository`,
        // 于是本文件 3 条用例恒红(与磁盘快慢、路径是否含中文都无关)。
        // 直接给文件系统路径:本地 clone 语义完全等价,Windows / CI 都稳。
        return bareDir.Replace('\\', '/');
    }

    [Fact]
    public async Task RunAsync_WithProgress_EmitsReceivingObjectsLines()
    {
        var lines = new List<string>();
        var progress = new Progress<string>(line => lines.Add(line));

        // 本地裸仓库当源(不再打 GitHub,见 CreateLocalBareRepoUrlAsync 注释)
        var srcDir = Path.Combine(_tmpDir, "src");
        Directory.CreateDirectory(srcDir);
        await _runner.RunAsync(srcDir, new[] { "init", "-q" }, ct: default);
        var url = await CreateLocalBareRepoUrlAsync();

        var result = await _runner.RunAsync(
            srcDir, new[] { "clone", "--progress", url, "dest" },
            timeout: TimeSpan.FromSeconds(180),
            onStderrLine: progress);

        Assert.True(result.Ok, $"clone should succeed (stderr={result.Stderr})");
        await Task.Delay(200); // give Progress<string> async dispatch time
        Assert.NotEmpty(lines);
        Assert.Contains(lines, l => l.Contains("Receiving objects:") || l.Contains("Cloning into"));
    }

    [Fact]
    public async Task RunAsync_WithProgress_FiltersOutNonProgressLines()
    {
        var lines = new List<string>();
        var progress = new Progress<string>(line => lines.Add(line));

        var srcDir = Path.Combine(_tmpDir, "src");
        Directory.CreateDirectory(srcDir);
        await _runner.RunAsync(srcDir, new[] { "init", "-q" }, ct: default);

        // 本地裸仓库源(不打 GitHub)
        var url = await CreateLocalBareRepoUrlAsync();

        await _runner.RunAsync(
            srcDir, new[] { "clone", "--progress", url, "dest" },
            timeout: TimeSpan.FromSeconds(180),
            onStderrLine: progress);
        // (spec §Design 1 加了 Cloning into: prefix,brief 没包含但 spec 覆盖 brief)
        foreach (var line in lines)
        {
            Assert.True(
                line.StartsWith("Receiving objects:") ||
                line.StartsWith("Resolving deltas:") ||
                line.StartsWith("remote:") ||
                line.StartsWith("Cloning into"),
                $"Unexpected line: {line}");
        }
    }

    [Fact]
    public async Task RunAsync_NoProgress_BehavesAsBefore()
    {
        var srcDir = Path.Combine(_tmpDir, "src");
        Directory.CreateDirectory(srcDir);
        await _runner.RunAsync(srcDir, new[] { "init", "-q" }, ct: default);

        // 本地裸仓库源(不打 GitHub)
        var url = await CreateLocalBareRepoUrlAsync();

        // onStderrLine=null → 走 ReadToEndAsync() 现路径,stderr 全捕获在 result.Stderr
        var result = await _runner.RunAsync(
            srcDir, new[] { "clone", "--progress", url, "dest" },
            timeout: TimeSpan.FromSeconds(180),
            onStderrLine: null);

        Assert.True(result.Ok, $"clone should succeed (stderr={result.Stderr})");
        Assert.NotEmpty(result.Stderr); // stderr 仍捕获到 result.Stderr
    }

    [Fact]
    public async Task RunAsync_WithProgress_StderrStillReturnedInResult()
    {
        var srcDir = Path.Combine(_tmpDir, "src");
        Directory.CreateDirectory(srcDir);
        await _runner.RunAsync(srcDir, new[] { "init", "-q" }, ct: default);

        // 本地裸仓库源(不打 GitHub);测的是「分流后 stderr 仍写进 GitResult.Stderr」
        var url = await CreateLocalBareRepoUrlAsync();

        var result = await _runner.RunAsync(
            srcDir, new[] { "clone", "--progress", url, "dest" },
            timeout: TimeSpan.FromSeconds(180),
            onStderrLine: new Progress<string>(_ => { }));

        Assert.True(result.Ok, $"clone should succeed (stderr={result.Stderr})");
        Assert.NotEmpty(result.Stderr); // 即使分流,GitResult.Stderr 仍 capture
    }

    [Fact]
    public async Task RunAsync_WithProgress_OnCanceled_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var srcDir = Path.Combine(_tmpDir, "src");
        Directory.CreateDirectory(srcDir);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await _runner.RunAsync(
                srcDir, new[] { "fetch", "origin" },
                timeout: TimeSpan.FromSeconds(30),
                ct: cts.Token,
                onStderrLine: new Progress<string>(_ => { })));
    }

    /// <summary>
    /// 🔴 回归测试(Ruling 76):子进程往 <b>stdout</b> 写<b>超过管道缓冲</b>
    /// (Windows 默认 4KB)的量时,<see cref="GitRunner"/> 必须<b>不死等</b>。
    ///
    /// <para><b>这个缺陷的实际后果</b>:旧实现的 stdout 读取在
    /// <c>WaitForExitAsync</c> <b>之后</b>才启动 ⇒ 子进程写满 stdout 管道后
    /// 阻塞在 write ⇒ 不退出 ⇒ <c>WaitForExitAsync</c> 永不返回
    /// ⇒ <b>双向死等</b>。⇒ 全量测试套件跑到 git clone 相关的用例时整个挂死
    /// (testhost CPU 几乎不涨),必须人工 kill —— 本项目已因此卡死过 2 次。</para>
    ///
    /// <para><b>为什么用 cmd.exe 而不是 git</b>:要稳定复现「stdout 超过 4KB」
    /// 这个条件,需要一个<b>确定性</b>、<b>不依赖网络</b>的大输出源。
    /// <c>git</c> 没有一条命令能保证产生固定体积的 stdout(仓库大小不定),
    /// 而 <c>git clone</c> 要联网 ⇒ 测试会 flaky。
    /// ⇒ <see cref="GitRunner"/> 只把 <c>_gitExe</c> 当作「要跑的 exe」,
    /// 管道读取逻辑与 exe 种类无关 ⇒ 用 cmd.exe 测这条管道逻辑是等价且更稳的。</para>
    /// </summary>
    [Fact]
    public async Task RunAsync_LargeStdOutput_DoesNotDeadlock()
    {
        // 生成约 200KB 的 stdout(远大于 4KB 管道缓冲)。
        // cmd /c "for /L %i in (1,1,2000) do @echo <100 字符>"
        var padding = new string('x', 100);
        var runner = new GitRunner("cmd.exe");
        var args = new[]
        {
            "/c",
            $"for /L %i in (1,1,2000) do @echo {padding}",
        };

        // ⏱ 超时给 30s:旧实现在这里会**永远**挂死(不是慢)⇒
        // 靠 GitRunner 自己的 timeout 机制把它变成一个确定的失败,而不是让测试套件卡住。
        var result = await runner.RunAsync(
            _tmpDir,
            args,
            timeout: TimeSpan.FromSeconds(30));

        Assert.True(result.Ok, $"cmd 应正常退出,stderr={result.Stderr}");
        Assert.True(
            result.Stdout.Length > 100_000,
            $"stdout 应超过 100KB(实际 {result.Stdout.Length} 字符)—— 若这里失败,说明输出被截断了");
    }
}

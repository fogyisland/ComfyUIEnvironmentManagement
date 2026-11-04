using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.Infrastructure;

/// <summary>
/// v0.6.7.2:LogTailer 历史回放 + 增量 tail 行为测试。
/// 不起真实进程,直接写临时文件 + 收集 NewLine 事件验证 emit 时序。
/// </summary>
public sealed class LogTailerTests : IDisposable
{
    private readonly List<string> _tmpFiles = new();

    public void Dispose()
    {
        foreach (var f in _tmpFiles)
        {
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 🔴 不许空 catch(CLAUDE.md「拒绝静默失败」):临时文件留个痕迹,
                // 但清理失败**不该**让用例失败(它跟被测行为无关)。
                Console.Error.WriteLine($"[LogTailerTests] 临时文件清理失败: {f} —— {ex.Message}");
            }
        }
    }

    private string NewLogFile(params string[] preLines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tailer-test-{Guid.NewGuid():N}.log");
        if (preLines.Length > 0)
        {
            File.WriteAllLines(path, preLines);
        }
        else
        {
            File.Create(path).Dispose();
        }
        _tmpFiles.Add(path);
        return path;
    }

    private static List<string> CaptureNewLines(LogTailer t, Action action, TimeSpan wait)
    {
        var seen = new List<string>();
        t.NewLine += ll => { lock (seen) { seen.Add(ll.Text); } };
        action();
        Thread.Sleep(wait);
        t.Stop();
        return seen;
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-05):**条件等待**替代固定 <c>Thread.Sleep</c>。
    ///
    /// <para><b>为什么</b>:<c>LogTailer</c> 是 50ms 轮询的,固定 <c>Sleep(300)</c>
    /// 在**孤立的单机**上够用,但全量套件并行跑(多个 collection 抢线程池 + 磁盘抖动)时,
    /// 轮询线程可能迟迟拿不到 CPU ⇒ 300ms 内一行都没读到 ⇒
    /// <c>Assert.Contains("late1")</c> 失败。
    /// <b>这是测试的时序脆弱,不是 LogTailer 的缺陷</b> —— 文件一写出、轮询一次就必然读到。</para>
    ///
    /// <para><b>做法</b>:每 10ms 检查一次「是否已收到全部期望行」,最多等 <c>timeout</c>;
    /// 到了就立刻继续,没到才用满。</para>
    /// </summary>
    private static void WaitForAll(List<string> seen, TimeSpan timeout, params string[] expected)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var allPresent = true;
            foreach (var e in expected)
            {
                if (!Contains(seen, e))
                {
                    allPresent = false;
                    break;
                }
            }
            if (allPresent) return;
            Thread.Sleep(10);
        }
    }

    /// <summary>
    /// 线程安全的「是否包含」查询 —— <c>seen</c> 由 tailer 的轮询线程追加,
    /// 本线程同时读 ⇒ 必须加锁(否则 <c>List</c> 并发读写可能读到撕裂状态)。
    /// </summary>
    private static bool Contains(List<string> seen, string value)
    {
        lock (seen) { return seen.Contains(value); }
    }

    [Fact]
    public void Start_EmptyFile_NoNewLinesEmitted()
    {
        var path = NewLogFile();
        using var tailer = new LogTailer(path, TimeSpan.FromMilliseconds(50));

        var seen = CaptureNewLines(tailer, tailer.Start, TimeSpan.FromMilliseconds(150));

        Assert.Empty(seen);
    }

    [Fact]
    public void Start_ExistingContent_EmitAllAsHistory()
    {
        var path = NewLogFile("line1", "line2", "line3");
        using var tailer = new LogTailer(path, TimeSpan.FromMilliseconds(50));

        var seen = CaptureNewLines(tailer, tailer.Start, TimeSpan.FromMilliseconds(150));

        Assert.Equal(new[] { "line1", "line2", "line3" }, seen);
    }

    [Fact]
    public void Start_ExistingContent_ThenAppend_HistoryPlusTailed()
    {
        var path = NewLogFile("alpha", "beta");
        using var tailer = new LogTailer(path, TimeSpan.FromMilliseconds(50));

        var seen = new List<string>();
        tailer.NewLine += ll => { lock (seen) { seen.Add(ll.Text); } };
        tailer.Start();

        // 历史是 Start 内**同步** emit 的 ⇒ 返回时 alpha/beta 已在 seen 里。
        // 之后的 gamma/delta 要等下一轮 50ms 轮询 ⇒ **条件等待**,不靠固定 Sleep。
        File.AppendAllLines(path, new[] { "gamma", "delta" });
        WaitForAll(seen, TimeSpan.FromSeconds(10), "gamma", "delta");
        tailer.Stop();

        // 顺序不强制(Start 内部同步 emit 历史,tail 周期到才看到 gamma/delta)
        // 但所有 4 行必须出现,且历史行先于新增行
        List<string> snapshot;
        lock (seen) { snapshot = seen.ToList(); }

        Assert.Contains("alpha", snapshot);
        Assert.Contains("beta", snapshot);
        Assert.Contains("gamma", snapshot);
        Assert.Contains("delta", snapshot);
        Assert.Equal(4, snapshot.Count);
        var alphaIdx = snapshot.IndexOf("alpha");
        var gammaIdx = snapshot.IndexOf("gamma");
        Assert.True(alphaIdx < gammaIdx, "历史行应在 tail 新行之前 emit");
    }

    [Fact]
    public void Start_OversizedFile_TruncatesAndDropsPartialHeadLine()
    {
        // 构造一个大于 MaxHistoryBytes (64KB) 的文件。每行 padding 长度 = 400 字符
        // + 换行 = 401 字节;400 行 ≈ 160KB,远超 64KB。
        var path = NewLogFile();
        using (var sw = new StreamWriter(path, append: false))
        {
            for (var i = 0; i < 400; i++)
            {
                sw.WriteLine(new string('x', 400));
            }
        }
        var len = new FileInfo(path).Length;
        Assert.True(len > LogTailer.MaxHistoryBytes,
            $"test fixture len {len} must exceed MaxHistoryBytes {LogTailer.MaxHistoryBytes}");

        // 现在 append 3 个明显的 sentinel 行
        File.AppendAllLines(path, new[] { "SENTINEL_A", "SENTINEL_B", "SENTINEL_C" });

        using var tailer = new LogTailer(path, TimeSpan.FromMilliseconds(50));
        var seen = CaptureNewLines(tailer, tailer.Start, TimeSpan.FromMilliseconds(150));

        Assert.Contains("SENTINEL_A", seen);
        Assert.Contains("SENTINEL_B", seen);
        Assert.Contains("SENTINEL_C", seen);
        // MaxHistoryBytes 截断 → 历史行全部丢弃 / 首 partial 行丢弃,所以不要求看到 padding 'x'
        // 不应包含太老的行(其实无法精确断言;只断言 sentinel 在即可)
    }

    [Fact]
    public void Start_FileMissing_TailWithoutCrash()
    {
        // 文件不存在 → Start 不应抛,tail 起来后 append 才出现
        var path = Path.Combine(Path.GetTempPath(), $"tailer-missing-{Guid.NewGuid():N}.log");
        // 不创建
        using var tailer = new LogTailer(path, TimeSpan.FromMilliseconds(50));
        var seen = new List<string>();
        tailer.NewLine += ll => { lock (seen) { seen.Add(ll.Text); } };
        var ex = Record.Exception(() => tailer.Start());
        Assert.Null(ex);

        // 之后写入文件 ⇒ **条件等待**(原实现是固定 Sleep(300),
        // 全量并行时轮询线程可能拿不到 CPU ⇒ 一行都没读到 ⇒ 假红)
        File.AppendAllLines(path, new[] { "late1", "late2" });
        WaitForAll(seen, TimeSpan.FromSeconds(10), "late1", "late2");
        tailer.Stop();

        List<string> snapshot;
        lock (seen) { snapshot = seen.ToList(); }

        Assert.Contains("late1", snapshot);
        Assert.Contains("late2", snapshot);
        _tmpFiles.Add(path);  // 清理
    }
}

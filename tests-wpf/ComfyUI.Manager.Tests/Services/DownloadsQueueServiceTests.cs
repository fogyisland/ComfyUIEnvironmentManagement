using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public class DownloadsQueueServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DownloadsRepository _repo;
    private readonly FakeDownloader _downloader;
    private readonly DownloadsQueueService _svc;

    public DownloadsQueueServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"qsvc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new DownloadsRepository(_tempDir);
        _downloader = new FakeDownloader();
        _svc = new DownloadsQueueService(_downloader.DownloadAsync, _repo, _tempDir, maxConcurrent: 2);
    }

    public void Dispose()
    {
        _svc.Dispose();

        // 🔴 v1.0.0.x (2026-11-05):`SaveToDiskAsync` 是 **fire-and-forget**(它在
        // `Dispose` / `MoveTo` 的 finally 里被 `_ = SaveToDiskAsync(...)` 起),
        // 内部还会先 `Task.Delay(500)` 再写 `downloads.json.tmp` ⇒
        // `Dispose()` 返回时那个写**可能还在进行** ⇒ 立刻 `Directory.Delete` 会撞
        // `IOException: The process cannot access the file 'downloads.json.tmp'
        // because it is being used by another process` ⇒ **用例假红**。
        //
        // ⇒ 有界重试(最多 10s):每次 100ms,直到删掉或超时。
        // 超时**不**抛(清理失败不该让用例失败),但要留痕(CLAUDE.md「拒绝静默失败」)。
        if (!Directory.Exists(_tempDir)) return;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    Console.Error.WriteLine(
                        $"[DownloadsQueueServiceTests] 临时目录清理放弃(10s 内一直被占用): {_tempDir} —— {ex.Message}");
                    return;
                }
                Thread.Sleep(100);
            }
        }
    }

    private static (ModelEntry model, ModelVersionEntry version) MakeModel()
    {
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345",
            Title = "Test",
            Kind = ModelKind.Checkpoint,
        };
        var version = new ModelVersionEntry
        {
            Id = "CivitAi:12345:1",
            Parent = entry,
            SourceVersionId = "1",
            Name = "v1",
            BaseModel = "SDXL 1.0",
            SizeBytes = 1024,
            PrimaryDownloadUrl = "https://example.com/x.safetensors",
        };
        return (entry, version);
    }

    [Fact]
    public void Enqueue_AddsToActive()
    {
        var (model, version) = MakeModel();
        var item = _svc.Enqueue(model, version, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));

        Assert.Contains(item, _svc.Active);
        // Status may have already transitioned to Downloading by the worker loop (race);
        // the contract is "starts work", not "is still Queued when Enqueue returns".
        Assert.True(item.Status is DownloadStatus.Queued or DownloadStatus.Downloading,
            $"Expected Queued or Downloading, got {item.Status}");
    }

    [Fact]
    public async Task Enqueue_RespectsMaxConcurrent_OnlyTwoRunAtOnce()
    {
        var (m, v) = MakeModel();
        var items = Enumerable.Range(0, 5).Select(i => _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, $"x{i}.safetensors"))).ToList();

        await Task.Delay(500);

        Assert.True(_downloader.ConcurrentRunning <= 2, $"期望并发≤2,实际 {_downloader.ConcurrentRunning}");
    }

    [Fact]
    public async Task Enqueue_DownloadsComplete_MoveToCompleted()
    {
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));

        // v1.0.0.x (2026-12-03) 修并行 flaky:先等状态 Completed 不够 ——
        // 状态与「移入 Completed 集合」是两步,全量并行时可能卡在中间那一刻。
        // 改成等集合真的出现,再断言 Active 已移除。
        await WaitForCondition(
            () => _svc.Completed.Contains(item) && !_svc.Active.Contains(item),
            timeoutMs: 5000,
            because: "下载完成后应移入 Completed 且从 Active 移除");

        Assert.Contains(item, _svc.Completed);
        Assert.DoesNotContain(item, _svc.Active);
    }

    /// <summary>
    /// v1.0.0.x (2026-12-03):通用条件等待 —— 用于状态机「两步之间」的断言,
    /// 避免固定 Delay 或只等第一步造成的时序 flaky。
    /// </summary>
    private static async Task WaitForCondition(
        Func<bool> predicate, int timeoutMs, string because)
    {
        var deadline = System.Environment.TickCount64 + timeoutMs;
        while (System.Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        Assert.True(predicate(), because);
    }

    [Fact]
    public async Task Enqueue_DownloadFails_MoveToFailed()
    {
        _downloader.ShouldFail = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));

        await WaitForStatus(item, DownloadStatus.Failed, timeoutMs: 5000);

        // v1.0.0.x (2026-12-09):状态翻 Failed 与移入 Failed 集合是两步 → 等集合。
        await WaitForCondition(
            () => _svc.Failed.Contains(item),
            timeoutMs: 5000,
            because: "下载失败后应移入 Failed 集合");
        Assert.Contains(item, _svc.Failed);
        Assert.NotNull(item.ErrorMessage);
    }

    [Fact]
    public async Task Cancel_StopsDownload_MovesToCancelled()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));
        await Task.Delay(100);  // 让 downloader 开始
        _svc.Cancel(item.Id);

        await WaitForStatus(item, DownloadStatus.Cancelled, timeoutMs: 5000);

        Assert.Contains(item, _svc.Cancelled);
    }

    [Fact]
    public async Task Pause_StopsActiveTransfer()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));
        await Task.Delay(100);
        _svc.Pause(item.Id);

        await WaitForStatus(item, DownloadStatus.Paused, timeoutMs: 5000);
        Assert.Contains(item, _svc.Active);
    }

    [Fact]
    public async Task Resume_RestartsPausedDownload()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));
        await Task.Delay(100);
        _svc.Pause(item.Id);
        await WaitForStatus(item, DownloadStatus.Paused, timeoutMs: 5000);
        _svc.Resume(item.Id);

        await WaitForStatus(item, DownloadStatus.Completed, timeoutMs: 10000);
    }

    [Fact]
    public async Task Retry_RestartsFailedDownload()
    {
        _downloader.ShouldFail = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));
        await WaitForStatus(item, DownloadStatus.Failed, timeoutMs: 5000);

        _downloader.ShouldFail = false;
        _svc.Retry(item.Id);

        await WaitForStatus(item, DownloadStatus.Completed, timeoutMs: 10000);
    }

    [Fact]
    public async Task UpdateMaxConcurrent_PicksUpNewLimit()
    {
        var (m, v) = MakeModel();
        _svc.UpdateMaxConcurrent(1);
        var items = Enumerable.Range(0, 3).Select(i => _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, $"y{i}.safetensors"))).ToList();

        await Task.Delay(500);

        Assert.True(_downloader.ConcurrentRunning <= 1);
    }

    [Fact]
    public async Task ProgressCallback_UpdatesItemFields()
    {
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "z.safetensors"));

        await WaitFor(() => item.BytesDownloaded > 0, timeoutMs: 5000);

        Assert.True(item.BytesDownloaded > 0);
        Assert.True(item.SpeedBps > 0);
    }

    [Fact]
    public async Task SaveLoad_RoundTrip_PreservesItems()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "w.safetensors"));

        // 🔴 v1.0.0.x (2026-11-05):固定 `Task.Delay(700)` 是没写进契约的隐含假设 ——
        // `SaveToDiskAsync` 的 500ms debounce 是 **Task.Delay 在异步方法里**,
        // 它完成的时刻取决于线程池调度。全量套件并行时线程池被占满 ⇒
        // 700ms 后文件还没落盘 ⇒ 假红(实测该用例在全量里稳定失败,单独跑全绿)。
        // ⇒ 条件等待(最多 10s)。
        var savedPath = Path.Combine(_tempDir, "config", "downloads.json");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && !File.Exists(savedPath))
        {
            await Task.Delay(25);
        }
        Assert.True(File.Exists(savedPath),
            "downloads.json not written after debounce window");

        var newSvc = new DownloadsQueueService(_downloader.DownloadAsync, _repo, _tempDir, maxConcurrent: 2);
        var loaded = await newSvc.LoadFromDiskAsync(CancellationToken.None);

        Assert.Single(loaded);
        Assert.Equal(item.Title, loaded[0].Title);
        Assert.Equal(item.Id, loaded[0].Id);
    }

    [Fact]
    public async Task Enqueue_PersistsEventuallyToDisk()
    {
        var (m, v) = MakeModel();
        _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "p.safetensors"));

        // SaveToDiskAsync has a 500ms debounce — wait for it to fire.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(Path.Combine(_tempDir, "config", "downloads.json"))) return;
            await Task.Delay(50);
        }
        Assert.True(File.Exists(Path.Combine(_tempDir, "config", "downloads.json")),
            $"downloads.json not written within 3s after Enqueue");
    }

    private static async Task WaitForStatus(DownloadItem item, DownloadStatus status, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (item.Status == status) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"item.Status never reached {status}, got {item.Status}");
    }

    [Fact]
    public async Task Pause_ImmediatelyAfterEnqueue_RespectsUserIntent()
    {
        // Race: Pause fires before RunOneAsync has populated _itemCts.
        // Fix: RunOneAsync re-checks Status; if user already set Paused, it bails out without overwriting.
        // Worker scan loop may or may not have picked the item yet — either way, status must end as Paused.
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "p_immediate.safetensors"));

        // No Task.Delay — call Pause ASAP. This is the race window.
        _svc.Pause(item.Id);

        await WaitFor(() => item.Status is DownloadStatus.Paused or DownloadStatus.Downloading, timeoutMs: 5000);

        // If worker had time to start the download, Pause must still flip it to Paused
        // (cts.Cancel is idempotent — if cts not yet populated, status just goes Paused).
        if (item.Status == DownloadStatus.Downloading)
        {
            // Worker grabbed it before Pause set the flag — Pause was lost.
            // The fix should still prevent this: cts.Cancel before item.Status = Paused means cts.Cancel no-ops,
            // but item.Status = Paused DOES flip the status. RunOneAsync's race guard must see Paused.
            await WaitForStatus(item, DownloadStatus.Paused, timeoutMs: 5000);
        }

        Assert.Equal(DownloadStatus.Paused, item.Status);
        Assert.DoesNotContain(item, _svc.Completed);
    }

    [Fact]
    public void UpdateMaxConcurrent_MidDownload_DoesNotCrashWorker()
    {
        // UpdateMaxConcurrent called while downloads are mid-flight (worker is awaiting _slots.WaitAsync
        // on the old semaphore). Old semaphore must NOT be Disposed mid-wait — fix moves it to _retiredSlots.
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        var items = Enumerable.Range(0, 2)
            .Select(i => _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, $"umc{i}.safetensors")))
            .ToList();

        // Wait for both to be Downloading (both slots taken).
        SpinWait.SpinUntil(() => items.All(i => i.Status == DownloadStatus.Downloading), 2000);

        // Swap to a smaller limit while downloads are mid-flight.
        _svc.UpdateMaxConcurrent(1);

        // Give the worker time to do at least one more sweep cycle.
        Thread.Sleep(300);

        // No exception should have crashed the worker. New enqueue still works.
        var item3 = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "umc3.safetensors"));
        Assert.NotNull(item3);
    }

    [Fact]
    public async Task Dispose_MidDownload_DoesNotCrash()
    {
        _downloader.Slow = true;
        var (m, v) = MakeModel();
        _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "dispose_mid.safetensors"));

        // Wait until download is in progress.
        await WaitFor(() => _downloader.ConcurrentRunning >= 1, timeoutMs: 3000);

        // Dispose right now — shutdown cts cancels worker + in-flight RunOne. Worker must not throw ODE
        // when checking IsCancellationRequested after shutdownCts is Disposed. The fix: wait for worker to
        // exit BEFORE disposing shutdownCts.
        _svc.Dispose();

        // If we got here without exception, the dispose ordering is safe.
        // The test instance's IDisposable.Dispose also calls _svc.Dispose — guard against double-dispose.
    }

    // v1.0.0.x (2026-09-22):BaseModel 三条路径 — version 优先 → model 兜底 → 都 null。
    // 用 kind=LORA 让 DisplayTitle 真实走 small-model 拼接路径,顺带验证 end-to-end。
    [Fact]
    public void Enqueue_VersionBaseModel_PopulatesDownloadItemBaseModel()
    {
        var (m, v) = MakeModel();   // version.BaseModel = "SDXL 1.0"
        var item = _svc.Enqueue(m, v, ModelKind.LORA, Path.Combine(_tempDir, "x.safetensors"));
        Assert.Equal("SDXL 1.0", item.BaseModel);
        Assert.Equal("LORA-Test-SDXL 1.0", item.DisplayTitle);
    }

    [Fact]
    public void Enqueue_VersionBaseModelBlank_FallsBackToModelBaseModel()
    {
        var (m, v) = MakeModel();
        v = new ModelVersionEntry
        {
            Id = v.Id, Parent = m, SourceVersionId = v.SourceVersionId,
            Name = v.Name, BaseModel = "   ", // 视为缺失
            SizeBytes = v.SizeBytes, PrimaryDownloadUrl = v.PrimaryDownloadUrl,
        };
        m = new ModelEntry
        {
            Source = m.Source, SourceId = m.SourceId, Title = m.Title,
            Kind = m.Kind, BaseModel = "SD 1.5",
        };
        var item = _svc.Enqueue(m, v, ModelKind.LORA, Path.Combine(_tempDir, "x.safetensors"));
        Assert.Equal("SD 1.5", item.BaseModel);
        Assert.Equal("LORA-Test-SD 1.5", item.DisplayTitle);
    }

    [Fact]
    public void Enqueue_BothBaseModelsNull_LeavesBaseModelNullAndUsesPlaceholder()
    {
        var (m, v) = MakeModel();
        v = new ModelVersionEntry
        {
            Id = v.Id, Parent = m, SourceVersionId = v.SourceVersionId,
            Name = v.Name, BaseModel = null,
            SizeBytes = v.SizeBytes, PrimaryDownloadUrl = v.PrimaryDownloadUrl,
        };
        m = new ModelEntry
        {
            Source = m.Source, SourceId = m.SourceId, Title = m.Title,
            Kind = m.Kind, BaseModel = null,
        };
        var item = _svc.Enqueue(m, v, ModelKind.LORA, Path.Combine(_tempDir, "x.safetensors"));
        Assert.Null(item.BaseModel);
        Assert.Equal("LORA-Test-(?)", item.DisplayTitle);
    }

    [Fact]
    public async Task Enqueue_DownloadReturnsFailureResultWithoutThrowing_MovesToFailed()
    {
        using var svc = new DownloadsQueueService(
            downloadAsync: (_, _, _, _, _, _) => Task.FromResult(new ModelDownloadResult
            {
                Success = false,
                FailureReason = "HTTP 403 Forbidden",
            }),
            repo: _repo,
            modelsDir: _tempDir);
        var (m, v) = MakeModel();
        var item = svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "f.safetensors"));

        await WaitForStatus(item, DownloadStatus.Failed, timeoutMs: 5000);
        // v1.0.0.x (2026-12-09):同 MoveToCompleted —— 状态翻 Failed 与移入 Failed 集合
        // 是两步,全量并行时中间那一刻会 Assert.Contains 失败。等集合真出现。
        await WaitForCondition(
            () => svc.Failed.Contains(item) && !svc.Active.Contains(item),
            timeoutMs: 5000,
            because: "下载失败后应移入 Failed 且从 Active 移除");
        Assert.Contains(item, svc.Failed);
        Assert.DoesNotContain(item, svc.Completed);
        Assert.Equal("HTTP 403 Forbidden", item.ErrorMessage);
    }

    [Fact]
    public async Task Enqueue_WithDownloadToTargetDelegate_PassesTargetPathAndSyncsFilePath()
    {
        string? receivedTarget = null;
        var expectedTarget = Path.Combine(_tempDir, "loras", "custom-name.safetensors");
        using var svc = new DownloadsQueueService(
            downloadAsync: (_, _, _, _, _, _) => throw new InvalidOperationException("should use downloadToTargetAsync"),
            repo: _repo,
            modelsDir: _tempDir,
            downloadToTargetAsync: (_, _, targetPath, _, _, _, _) =>
            {
                receivedTarget = targetPath;
                return Task.FromResult(new ModelDownloadResult
                {
                    Success = true,
                    FilePath = expectedTarget,
                    SizeBytes = 1234,
                });
            });
        var (m, v) = MakeModel();
        var item = svc.Enqueue(m, v, ModelKind.LORA, expectedTarget);

        await WaitForStatus(item, DownloadStatus.Completed, timeoutMs: 5000);
        Assert.Equal(expectedTarget, receivedTarget);
        Assert.Equal(expectedTarget, item.TargetPath);
        Assert.Equal(1234, item.TotalBytes);
    }

    private static async Task WaitFor(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("predicate never true");
    }
}

/// <summary>Test fake for ModelDownloader — 模拟成功/失败/慢速,可观察并发。</summary>
internal class FakeDownloader
{
    private int _running;
    public int ConcurrentRunning => _running;
    public bool ShouldFail { get; set; }
    public bool Slow { get; set; }

    public async Task<ModelDownloadResult> DownloadAsync(ModelVersionEntry version, string modelsDir, IProgress<string>? log, IProgress<ModelDownloadProgress>? progress, ModelKind? kindOverride, CancellationToken ct)
    {
        Interlocked.Increment(ref _running);
        try
        {
            if (Slow) await Task.Delay(5000, ct).ConfigureAwait(false);
            else await Task.Delay(50, ct).ConfigureAwait(false);

            if (ShouldFail) throw new HttpRequestException("simulated failure");

            for (int i = 1; i <= 10; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (Slow) await Task.Delay(20, ct).ConfigureAwait(false);
                progress?.Report(new ModelDownloadProgress { BytesDownloaded = i * 100, TotalBytes = 1000 });
            }

            return new ModelDownloadResult { Success = true, FilePath = modelsDir };
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }
}
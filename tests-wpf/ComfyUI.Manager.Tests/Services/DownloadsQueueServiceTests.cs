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
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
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

        await WaitForStatus(item, DownloadStatus.Completed, timeoutMs: 5000);

        Assert.Contains(item, _svc.Completed);
        Assert.DoesNotContain(item, _svc.Active);
    }

    [Fact]
    public async Task Enqueue_DownloadFails_MoveToFailed()
    {
        _downloader.ShouldFail = true;
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "x.safetensors"));

        await WaitForStatus(item, DownloadStatus.Failed, timeoutMs: 5000);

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
        await Task.Delay(200);
        await _svc.SaveToDiskAsync(CancellationToken.None);

        var newSvc = new DownloadsQueueService(_downloader.DownloadAsync, _repo, _tempDir, maxConcurrent: 2);
        var loaded = await newSvc.LoadFromDiskAsync(CancellationToken.None);

        Assert.Single(loaded);
        Assert.Equal(item.Title, loaded[0].Title);
        Assert.Equal(item.Id, loaded[0].Id);
    }

    [Fact]
    public void Enqueue_PersistsImmediatelyToDisk()
    {
        var (m, v) = MakeModel();
        var item = _svc.Enqueue(m, v, ModelKind.Checkpoint, Path.Combine(_tempDir, "p.safetensors"));

        Assert.True(File.Exists(Path.Combine(_tempDir, "config", "downloads.json")));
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
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载队列核心 service。
/// - 内存 4 ObservableCollection:Active / Completed / Failed / Cancelled。
/// - SemaphoreSlim 限 MaxConcurrent(default 2,Settings 可改 1-4)。
/// - 每 item 独立 CancellationTokenSource,Pause/Cancel 触发取消。
/// - 完成后 SaveToDiskAsync(debounced 500ms)。
/// - 启动时 LoadFromDiskAsync 还原历史列表;Downloading/Paused 重置为 Queued。
/// Download delegate 注入(测试用 FakeDownloader,生产用 ModelDownloader.DownloadAsync wrapped)。</summary>
public sealed class DownloadsQueueService : IDisposable
{
    public ObservableCollection<DownloadItem> Active { get; } = new();
    public ObservableCollection<DownloadItem> Completed { get; } = new();
    public ObservableCollection<DownloadItem> Failed { get; } = new();
    public ObservableCollection<DownloadItem> Cancelled { get; } = new();

    private readonly Func<ModelVersionEntry, string, IProgress<string>?, IProgress<ModelDownloadProgress>?, ModelKind?, CancellationToken, Task<ModelDownloadResult>> _downloadAsync;
    private readonly DownloadsRepository _repo;
    private readonly string _modelsDir;
    private readonly AppLogger? _logger;

    private SemaphoreSlim _slots;
    private readonly ConcurrentDictionary<Guid, DownloadItem> _lookup = new();
    private readonly ConcurrentDictionary<Guid, DownloadItem> _inFlight = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _itemCts = new();
    private CancellationTokenSource _shutdownCts = new();
    private Task _workerTask;
    private int _savePending;

    public DownloadsQueueService(
        Func<ModelVersionEntry, string, IProgress<string>?, IProgress<ModelDownloadProgress>?, ModelKind?, CancellationToken, Task<ModelDownloadResult>> downloadAsync,
        DownloadsRepository repo,
        string modelsDir,
        int maxConcurrent = 2,
        AppLogger? logger = null)
    {
        _downloadAsync = downloadAsync ?? throw new ArgumentNullException(nameof(downloadAsync));
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _modelsDir = modelsDir ?? throw new ArgumentNullException(nameof(modelsDir));
        _slots = new SemaphoreSlim(Math.Clamp(maxConcurrent, 1, 4));
        _logger = logger;
        _workerTask = Task.Run(() => RunWorkerLoopAsync(_shutdownCts.Token));
    }

    public void UpdateMaxConcurrent(int n)
    {
        var clamped = Math.Clamp(n, 1, 4);
        var old = Interlocked.Exchange(ref _slots, new SemaphoreSlim(clamped));
        old.Dispose();
    }

    public async Task<IReadOnlyList<DownloadItem>> LoadFromDiskAsync(CancellationToken ct)
    {
        var items = await _repo.LoadAsync(ct).ConfigureAwait(false);
        foreach (var item in items)
        {
            if (item.Status is DownloadStatus.Downloading or DownloadStatus.Paused)
                item.Status = DownloadStatus.Queued;
            _lookup[item.Id] = item;
            WireCommands(item);
            switch (item.Status)
            {
                case DownloadStatus.Completed: Completed.Add(item); break;
                case DownloadStatus.Failed: Failed.Add(item); break;
                case DownloadStatus.Cancelled: Cancelled.Add(item); break;
                default: Active.Add(item); break;
            }
        }
        return items;
    }

    public async Task SaveToDiskAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _savePending, 1) == 1) return;
        await Task.Delay(500, ct).ConfigureAwait(false);
        Interlocked.Exchange(ref _savePending, 0);

        var all = Active.Concat(Completed).Concat(Failed).Concat(Cancelled).ToList();
        await _repo.SaveAsync(all, ct).ConfigureAwait(false);
    }

    public DownloadItem Enqueue(ModelEntry model, ModelVersionEntry version, ModelKind kind, string targetPath)
    {
        var item = new DownloadItem
        {
            Title = model.Title,
            Source = model.Source,
            SourceId = model.SourceId,
            VersionName = version.Name,
            TotalBytes = version.SizeBytes,
            TargetPath = targetPath,
            Kind = kind,
            Status = DownloadStatus.Queued,
            Version = version,  // T52 v2: pass to RunOneAsync via partial class
        };
        _lookup[item.Id] = item;
        WireCommands(item);
        Active.Add(item);
        // Persist immediately (synchronous) — new items must survive crash
        var all = Active.Concat(Completed).Concat(Failed).Concat(Cancelled).ToList();
        _repo.SaveAsync(all, CancellationToken.None).GetAwaiter().GetResult();
        return item;
    }

    public void Pause(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        if (item.Status != DownloadStatus.Downloading) return;
        if (_itemCts.TryGetValue(id, out var cts)) cts.Cancel();
        item.Status = DownloadStatus.Paused;
        _ = SaveToDiskAsync(CancellationToken.None);
    }

    public void Resume(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        if (item.Status != DownloadStatus.Paused) return;
        item.Status = DownloadStatus.Queued;
        _ = SaveToDiskAsync(CancellationToken.None);
    }

    public void Cancel(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        if (item.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled) return;
        if (_itemCts.TryGetValue(id, out var cts)) cts.Cancel();
        item.Status = DownloadStatus.Cancelled;
        MoveTo(item, Active, Cancelled);
        _ = SaveToDiskAsync(CancellationToken.None);
    }

    public void Retry(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        if (item.Status != DownloadStatus.Failed) return;
        item.ErrorMessage = null;
        item.BytesDownloaded = 0;
        item.Status = DownloadStatus.Queued;
        MoveTo(item, Failed, Active);
        _ = SaveToDiskAsync(CancellationToken.None);
    }

    public IReadOnlyCollection<DownloadItem> GetAll() =>
        Active.Concat(Completed).Concat(Failed).Concat(Cancelled).ToList();

    private void WireCommands(DownloadItem item)
    {
        item.PauseCommand = new RelayCommand(_ => Pause(item.Id));
        item.ResumeCommand = new RelayCommand(_ => Resume(item.Id));
        item.CancelCommand = new RelayCommand(_ => Cancel(item.Id));
        item.RetryCommand = new RelayCommand(_ => Retry(item.Id));
        item.OpenFolderCommand = new RelayCommand(_ =>
        {
            try
            {
                if (File.Exists(item.TargetPath))
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{item.TargetPath}\"");
            }
            catch (Exception ex) { _logger?.Warn("downloads", $"打开文件夹失败: {ex.Message}"); }
        });
    }

    private async Task RunWorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _slots.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }

            DownloadItem? next = null;
            foreach (var candidate in Active)
            {
                if (candidate.Status == DownloadStatus.Queued && !_inFlight.ContainsKey(candidate.Id))
                {
                    next = candidate;
                    break;
                }
            }
            if (next is null)
            {
                _slots.Release();
                await Task.Delay(100, ct).ConfigureAwait(false);
                continue;
            }

            // Mark in-flight BEFORE Task.Run so the next 100ms worker sweep skips this item.
            _inFlight[next.Id] = next;
            _ = Task.Run(() => RunOneAsync(next, ct), ct);
        }
    }

    private async Task RunOneAsync(DownloadItem item, CancellationToken shutdownCt)
    {
        var itemCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
        _itemCts[item.Id] = itemCts;

        try
        {
            item.Status = DownloadStatus.Downloading;
            item.StartedAtUtc = DateTime.UtcNow;

            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                item.BytesDownloaded = p.BytesDownloaded;
                var elapsed = (DateTime.UtcNow - item.StartedAtUtc!.Value).TotalSeconds;
                item.SpeedBps = elapsed > 0 ? (long)(p.BytesDownloaded / elapsed) : 0L;
            });

            if (item.Version is null)
            {
                item.Status = DownloadStatus.Failed;
                item.ErrorMessage = "Missing ModelVersionEntry reference (item.Version is null — item loaded from disk without Enqueue?)";
                MoveTo(item, Active, Failed);
                return;
            }

            var result = await _downloadAsync(
                item.Version,
                _modelsDir,
                null,
                progress,
                item.Kind,
                itemCts.Token).ConfigureAwait(false);

            if (itemCts.IsCancellationRequested) return;
            item.Status = DownloadStatus.Completed;
            item.CompletedAtUtc = DateTime.UtcNow;
            MoveTo(item, Active, Completed);
        }
        catch (OperationCanceledException) when (shutdownCt.IsCancellationRequested) { /* app 关闭,忽略 */ }
        catch (OperationCanceledException) { /* user pause/cancel,但 status 已被 Pause/Cancel 改 */ }
        catch (Exception ex)
        {
            if (item.Status == DownloadStatus.Cancelled || item.Status == DownloadStatus.Paused) return;
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = ex.Message;
            MoveTo(item, Active, Failed);
        }
        finally
        {
            _inFlight.TryRemove(item.Id, out _);
            _itemCts.TryRemove(item.Id, out _);
            itemCts.Dispose();
            _slots.Release();
            _ = SaveToDiskAsync(CancellationToken.None);
        }
    }

    private void MoveTo(DownloadItem item, ObservableCollection<DownloadItem> from, ObservableCollection<DownloadItem> to)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } d && !d.CheckAccess())
            d.Invoke(() => MoveInternal(item, from, to));
        else MoveInternal(item, from, to);
    }

    private static void MoveInternal(DownloadItem item, ObservableCollection<DownloadItem> from, ObservableCollection<DownloadItem> to)
    {
        // Remove ALL references of item from `from` (handles duplicates from concurrent RunOne)
        while (from.Remove(item)) { /* keep draining */ }
        // Only add to `to` if not already present (prevents duplicate entries from concurrent completion paths)
        if (!to.Contains(item)) to.Add(item);
    }

    public void Dispose()
    {
        _shutdownCts.Cancel();
        try { _workerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        foreach (var cts in _itemCts.Values) cts.Dispose();
        _slots.Dispose();
        _shutdownCts.Dispose();
    }
}
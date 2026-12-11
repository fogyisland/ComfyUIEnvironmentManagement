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

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-03)最终评审 M-4:<b>本服务是否已被 Dispose</b>。
    ///
    /// <para><b>为什么需要这个标记</b>:Ruling 33 是一条**真实且重要**的不变量 ——
    /// 「停止 MCP server 不能取消 app 的在飞下载」(下载队列是 app 级实例,
    /// 不是 MCP 容器 new 的 ⇒ 容器 Dispose 时不该连带 Dispose 它)。
    /// 原来的回归网测的是 <c>Enqueue</c> 之后 <c>item.Id != Guid.Empty</c>,
    /// 而 <c>Enqueue</c> **根本不碰</c> <c>_slots</c> / <c>_shutdownCts</c>
    /// ⇒ 即使容器真的 Dispose 了队列,那条断言**照样绿**
    /// ⇒ 将来若有人把注册方式改成 <c>AddSingleton&lt;DownloadsQueueService&gt;()</c>,
    /// 容器就会接管它的 Dispose,app 的在飞下载会在用户改个端口时莫名取消,
    /// 而那条测试**绿灯通过** —— 假绿的回归网。</para>
    ///
    /// <para><b>为什么是 <c>internal</c></b>:这是给测试用的可观测痕迹,
    /// 不属于生产 API 面 ⇒ 用 <c>internal</c> + 项目已有的
    /// <c>InternalsVisibleTo("ComfyUI.Manager.Tests")</c> 暴露给测试程序集。</para>
    /// </summary>
    internal bool IsDisposed { get; private set; }

    private readonly Func<ModelVersionEntry, string, IProgress<string>?, IProgress<ModelDownloadProgress>?, ModelKind?, CancellationToken, Task<ModelDownloadResult>> _downloadAsync;
    private readonly Func<ModelVersionEntry, string, string?, IProgress<string>?, IProgress<ModelDownloadProgress>?, ModelKind?, CancellationToken, Task<ModelDownloadResult>>? _downloadToTargetAsync;
    // v1.0.0.x (2026-09-23) T57:可选 size probe 委托 — Enqueue 时若 version.SizeBytes=0
    // 用 HEAD 拿 Content-Length。null 时跳过 probe 走原 Enqueue 路径。
    private readonly Func<string, CancellationToken, Task<long?>>? _probeSizeAsync;
    private readonly DownloadsRepository _repo;
    private readonly string _modelsDir;
    private readonly AppLogger? _logger;

    private readonly object _slotsLock = new();
    private SemaphoreSlim _slots;
    private readonly List<SemaphoreSlim> _retiredSlots = new();
    private int _currentLimit;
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
        AppLogger? logger = null,
        Func<string, CancellationToken, Task<long?>>? probeSizeAsync = null,
        Func<ModelVersionEntry, string, string?, IProgress<string>?, IProgress<ModelDownloadProgress>?, ModelKind?, CancellationToken, Task<ModelDownloadResult>>? downloadToTargetAsync = null)
    {
        _downloadAsync = downloadAsync ?? throw new ArgumentNullException(nameof(downloadAsync));
        _downloadToTargetAsync = downloadToTargetAsync;
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _modelsDir = modelsDir ?? throw new ArgumentNullException(nameof(modelsDir));
        _currentLimit = Math.Clamp(maxConcurrent, 1, 4);
        _slots = new SemaphoreSlim(_currentLimit);
        _logger = logger;
        _probeSizeAsync = probeSizeAsync;
        _workerTask = Task.Run(() => RunWorkerLoopAsync(_shutdownCts.Token));
    }

    public void UpdateMaxConcurrent(int n)
    {
        var clamped = Math.Clamp(n, 1, 4);
        lock (_slotsLock)
        {
            if (clamped == _currentLimit) return;
            // Do NOT dispose the old semaphore: a worker thread may still be awaiting WaitAsync on it.
            // Move it to _retiredSlots so Dispose() can clean up all of them after the worker has exited.
            // The replacement semaphore starts at `clamped` slots; in-flight items continue on the old
            // semaphore and release into it, but no NEW acquires happen on it (WorkerLoop reads _slots under lock).
            _retiredSlots.Add(_slots);
            _slots = new SemaphoreSlim(clamped);
            _currentLimit = clamped;
        }
    }

    public async Task<IReadOnlyList<DownloadItem>> LoadFromDiskAsync(CancellationToken ct)
    {
        var items = await _repo.LoadAsync(ct).ConfigureAwait(false);
        // v1.0.0.x (2026-09-23) T59:启动时 stale entry 扫描 + mark —
        // 识别 status ∈ {completed, failed} && total_bytes == 0 && target_path 不存在
        // 的墓碑记录 → mark status=stale。CleanupStaleEntries 内部 fire-and-forget SaveToDiskAsync
        // 持久化(只在 marked > 0 时)。磁盘文件不删 (Ruling 6)。
        CleanupStaleEntries(items);
        foreach (var item in items)
        {
            if (item.Status is DownloadStatus.Downloading or DownloadStatus.Paused)
                item.Status = DownloadStatus.Queued;
            // v1.0.0.x (2026-09-23) T59:stale 墓碑不入 UI 任何 tab。
            // 区别于 cancelled (UI 显示,有完成时间戳) — stale 是 "自动识别不可用" 不该混。
            if (item.Status == DownloadStatus.Stale) continue;
            _lookup[item.Id] = item;
            WireCommands(item);
            // ObservableCollection mutations on UI thread (WPF) — dispatcher mirror, like MoveTo.
            // Test paths have no Application.Current → falls through to direct Add (safe in tests).
            if (System.Windows.Application.Current?.Dispatcher is { } d && !d.CheckAccess())
            {
                d.Invoke(() =>
                {
                    switch (item.Status)
                    {
                        case DownloadStatus.Completed: Completed.Add(item); break;
                        case DownloadStatus.Failed: Failed.Add(item); break;
                        case DownloadStatus.Cancelled: Cancelled.Add(item); break;
                        default: Active.Add(item); break;
                    }
                });
            }
            else
            {
                switch (item.Status)
                {
                    case DownloadStatus.Completed: Completed.Add(item); break;
                    case DownloadStatus.Failed: Failed.Add(item); break;
                    case DownloadStatus.Cancelled: Cancelled.Add(item); break;
                    default: Active.Add(item); break;
                }
            }
        }
        return items;
    }

    public async Task SaveToDiskAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _savePending, 1) == 1) return;
        await Task.Delay(500, ct).ConfigureAwait(false);
        Interlocked.Exchange(ref _savePending, 0);

        var all = _lookup.Values.Where(x => x.Status != DownloadStatus.Stale).ToList();
        await _repo.SaveAsync(all, ct).ConfigureAwait(false);
    }

    // v1.0.0.x (2026-09-23) T59:启动时 stale entry 扫描 + mark。
    // 条件:status ∈ {completed, failed} AND total_bytes == 0 AND target_path 不存在。
    // Rationale: 真 stale = 既没 size 也没真文件,只标 completed/failed 历史墓碑。
    // UI hide (Ruling 3),磁盘文件不删 (Ruling 6),save 一次持久化 (Ruling 5)。
    private void CleanupStaleEntries(List<DownloadItem> items)
    {
        int marked = 0;
        foreach (var item in items)
        {
            if (item.Status is DownloadStatus.Completed or DownloadStatus.Failed
                && item.TotalBytes == 0
                && !string.IsNullOrEmpty(item.TargetPath)
                && !System.IO.File.Exists(item.TargetPath))
            {
                item.Status = DownloadStatus.Stale;
                marked++;
            }
        }
        if (marked > 0)
        {
            _logger?.Info("downloads", $"Marked {marked} stale entries on startup (total_bytes=0 + target_path missing)");
            _ = SaveToDiskAsync(CancellationToken.None);
        }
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
            // v1.0.0.x (2026-09-22):per-version BaseModel 优先;fallback 到 model.BaseModel;
            // 仍为 null 时(直链 minimal entry)DownloadItem.DisplayTitle 用 "(?)" 占位。
            BaseModel = !string.IsNullOrWhiteSpace(version.BaseModel)
                ? version.BaseModel
                : (string.IsNullOrWhiteSpace(model.BaseModel) ? null : model.BaseModel),
            Status = DownloadStatus.Queued,
            Version = version,  // T52 v2: pass to RunOneAsync via partial class
        };
        _lookup[item.Id] = item;
        WireCommands(item);
        // v1.0.0.x (2026-09-23) T57:Enqueue 时 fallback HTTP HEAD 取 size —
        // 当 version.SizeBytes=0 (CivitAI 老 sizeKB 缺失 / HF 直链 fallback)
        // 入队就是 0,SaveAsync 写盘后 Completed tab UI 永久 0 B。Fire-and-forget
        // 发 HEAD,拿到 Content-Length 后 mutate TotalBytes 触发 INPC + 立即 save。
        // UI 不阻塞,HEAD 失败/null 都静默(用户至少看到 running BytesDownloaded)。
        if (item.TotalBytes <= 0 && _probeSizeAsync is not null && !string.IsNullOrEmpty(version.PrimaryDownloadUrl))
        {
            _ = ProbeAndPersistSizeAsync(item, version.PrimaryDownloadUrl);
        }
        // ObservableCollection mutations must occur on the UI thread (WPF). Mirror MoveTo's dispatcher check.
        if (System.Windows.Application.Current?.Dispatcher is { } d && !d.CheckAccess())
            d.Invoke(() => Active.Add(item));
        else
            Active.Add(item);
        // Fire-and-forget debounced save (SaveToDiskAsync 500ms debounce coalesces rapid Enqueues).
        // UI thread is NOT blocked. Tests that need "file exists immediately" should call SaveToDiskAsync directly.
        _ = SaveToDiskAsync(CancellationToken.None);
        return item;
    }

    public void Pause(Guid id)
    {
        if (!_lookup.TryGetValue(id, out var item)) return;
        // Accept both Downloading (mid-flight) and Queued (race window between WorkerLoop pick and RunOneAsync startup).
        // For Queued items: status flips to Paused; RunOneAsync's race-guard (line ~213) sees != Queued and bails out
        // without overwriting Status. The item stays in Active (Paused state) until user calls Resume.
        if (item.Status is not (DownloadStatus.Downloading or DownloadStatus.Queued)) return;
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

    // v1.0.0.x (2026-09-23) T57:Enqueue 后台 probe size + persist —
    // 5s ct 兜底(per <see cref="ModelDownloader.ProbeContentLengthAsync"/>),
    // UI thread 触发 INPC;save 走 debounced SaveToDiskAsync(避免狂 fire)。
    private async Task ProbeAndPersistSizeAsync(DownloadItem item, string url)
    {
        try
        {
            using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var size = await _probeSizeAsync!(url, probeCts.Token).ConfigureAwait(false);
            if (size is null or <= 0) return;
            if (item.TotalBytes > 0) return;  // 用户已 cancel / 已进入 run state 有别的 size
            item.TotalBytes = size.Value;
            _ = SaveToDiskAsync(CancellationToken.None);
        }
        catch
        {
            // best-effort, 不抛
        }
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
            foreach (var candidate in _lookup.Values.OrderBy(x => x.CreatedAtUtc))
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
            // Race guard: Pause/Cancel can fire between WorkerLoop pick (line 188-203) and this method
            // actually starting on the threadpool. Without this check, we would silently overwrite
            // Status=Paused/Cancelled back to Downloading and ignore the user's intent.
            // Only start if item is still Queued (the state WorkerLoop saw when it picked us).
            if (item.Status != DownloadStatus.Queued)
            {
                // User changed status (Pause sets Paused; Cancel sets Cancelled + moves out of Active).
                // Don't touch Status — leave it in whatever the user set. Just exit.
                return;
            }

            item.Status = DownloadStatus.Downloading;
            item.StartedAtUtc = DateTime.UtcNow;

            // v1.0.0.x (2026-09-23) T58:Service-level START — 区别于底层 ModelDownloader 的 START:
            // 携带 UI context (item.Title / item.VersionName / item.TargetPath),方便 grep 用户视角的下载 chain。
            // Subsystem "downloads"。
            _logger?.Info("downloads", $"START {item.Title} {item.VersionName} → {item.TargetPath}");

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

            var result = _downloadToTargetAsync is not null
                ? await _downloadToTargetAsync(
                    item.Version,
                    _modelsDir,
                    item.TargetPath,
                    null,
                    progress,
                    item.Kind,
                    itemCts.Token).ConfigureAwait(false)
                : await _downloadAsync(
                    item.Version,
                    _modelsDir,
                    null,
                    progress,
                    item.Kind,
                    itemCts.Token).ConfigureAwait(false);

            if (itemCts.IsCancellationRequested) return;
            if (!result.Success)
            {
                if (item.Status == DownloadStatus.Cancelled || item.Status == DownloadStatus.Paused) return;
                item.Status = DownloadStatus.Failed;
                item.ErrorMessage = string.IsNullOrWhiteSpace(result.FailureReason) ? "下载失败" : result.FailureReason;
                _logger?.Error("downloads", $"FAIL {item.Title} {item.VersionName}: {item.ErrorMessage}");
                MoveTo(item, Active, Failed);
                return;
            }
            if (!string.IsNullOrEmpty(result.FilePath) && result.FilePath != item.TargetPath)
            {
                item.TargetPath = result.FilePath;
            }
            // v1.0.0.x (2026-09-22):用真实下载字节数反写 TotalBytes,触发 SizeDisplay INPC。
            // 此前 TotalBytes init-only,直链 fallback entry (SizeBytes=0) 或 API size 缺失的
            // entry,Completed tab 永远显示 0b。
            if (result.SizeBytes > 0)
            {
                item.TotalBytes = result.SizeBytes;
            }
            item.Status = DownloadStatus.Completed;
            item.CompletedAtUtc = DateTime.UtcNow;
            _logger?.Info("downloads",
                $"Completed {item.Title} {item.VersionName} → {result.FilePath} ({FormatBytesForLog(item.TotalBytes)})");
            MoveTo(item, Active, Completed);
        }
        catch (OperationCanceledException) when (shutdownCt.IsCancellationRequested) { /* app 关闭,忽略 */ }
        catch (OperationCanceledException) { /* user pause/cancel,但 status 已被 Pause/Cancel 改 */ }
        catch (Exception ex)
        {
            if (item.Status == DownloadStatus.Cancelled || item.Status == DownloadStatus.Paused) return;
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = ex.Message;
            // v1.0.0.x (2026-09-23) T58:Service-level FAIL — 底层 ModelDownloader 已记 FAIL,但缺 UI context;
            // 此处补 Error log 携带 Title/VersionName 形成双层记录,方便 grep 用户视角的失败 chain。
            // Subsystem "downloads"。OperationCanceledException 已在 line 341-342 独立 catch,此 catch 只捕真异常。
            _logger?.Error("downloads", $"FAIL {item.Title} {item.VersionName}: {ex.Message}", ex);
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

    // v1.0.0.x (2026-09-22):log 助手 — 不引 DownloadItem 的私有 formatter(它 private),
    // 这里独立实现一份简单版。
    private static string FormatBytesForLog(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F2} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    public void Dispose()
    {
        // 🔴 v1.0.0.x (2026-11-03)最终评审 M-4:标记 Dispose 已发生。
        // ⚠️ 必须放在下面的幂等 early-return **之前** —— 否则第二次调用 Dispose
        //    会因为 `_shutdownCts.IsCancellationRequested` 直接返回 ⇒ 标记位漏置 ⇒
        //    回归网又变成假绿。
        IsDisposed = true;

        // 1. Signal shutdown to worker + all in-flight RunOneAsync (their itemCts is linked to _shutdownCts).
        // 2. Wait for worker to exit. WorkerLoop checks ct.IsCancellationRequested on every iteration.
        // 3. Worker only exits after all in-flight RunOne have reached their finally blocks (which release slots).
        //    We bound the wait at 10s — if a download is genuinely taking longer, we proceed anyway.
        // 4. AFTER worker exits, it is safe to Dispose everything (semaphores, cts dictionaries, shutdownCts).
        if (_shutdownCts.IsCancellationRequested) return; // idempotent
        _shutdownCts.Cancel();
        try { _workerTask.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { /* worker surfaced ODE / OCE — already logged if AppLogger wired */ }
        catch { /* OperationCanceledException or thread abort — best-effort */ }

        foreach (var cts in _itemCts.Values)
        {
            try { cts.Dispose(); } catch { /* late add race */ }
        }
        lock (_slotsLock)
        {
            try { _slots.Dispose(); } catch { }
            foreach (var old in _retiredSlots)
            {
                try { old.Dispose(); } catch { }
            }
            _retiredSlots.Clear();
        }
        try { _shutdownCts.Dispose(); } catch { }
    }
}
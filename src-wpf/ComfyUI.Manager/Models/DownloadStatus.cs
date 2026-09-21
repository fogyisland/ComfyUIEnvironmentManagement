namespace ComfyUI.Manager.Models;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:模型下载项状态机。状态转移由 DownloadsQueueService 控制。
/// Queued → Downloading → (Paused ↔ Downloading) → (Completed | Failed | Cancelled)。
/// Failed 项可通过 RetryCommand 重置为 Queued 重启。</summary>
public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
    Cancelled,
}
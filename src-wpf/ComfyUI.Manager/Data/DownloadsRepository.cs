using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Data;

/// <summary>v1.0.0.x (2026-09-18) T52 v2:DownloadsQueueService JSON 持久化层。
/// 路径 &lt;projectRoot&gt;/config/downloads.json,启动时 LoadAsync,完成后 SaveAsync。
/// Atomic write(.tmp → File.Move overwrite)防 crash 中途坏文件。
/// FileShare.Read + retry 3x 防 dev app 多实例 lock。
/// JsonSerializerOptions: PropertyNameCaseInsensitive + WriteIndented + UnsafeRelaxedJsonEscaping(中文 title 不 escape)。
/// Status 用 enum 字面序列化(Queued/Downloading/...)。</summary>
public sealed class DownloadsRepository
{
    private static readonly JsonSerializerOptions _options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly string _projectRoot;
    private readonly AppLogger? _logger;

    private string FilePath => Path.Combine(_projectRoot, "config", "downloads.json");

    public DownloadsRepository(string projectRoot, AppLogger? logger = null)
    {
        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _logger = logger;
    }

    public async Task<List<DownloadItem>> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(FilePath)) return new List<DownloadItem>();

        // v1.0.0.x:读侧与写侧的竞态兜底。
        // SaveAsync 走 "写 .tmp → File.Move(overwrite)" —— 在本进程另一个线程(MoveTo /
        // 完成回调触发的 debounced save)正在 Move 的那一瞬间,读侧拿到的可能是
        // 「刚被截断/刚被替换」的状态 ⇒ 反序列化抛 JsonException/IOException。
        // 原来的实现把这两个异常都吞成「返回空列表」⇒ 启动时 downloads.json 明明是
        // 有内容的,队列却空空如也(实测表现为 SaveLoad round-trip 用例偶发空列表)。
        // 现在:打开时用 FileShare.ReadWrite|Delete(不阻塞写侧),并对「空文件 /
        // 解析失败 / IO 失败」做有界重试;重试仍失败才返回空,且记 Error。
        const int maxAttempts = 5;
        string? lastError = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (!File.Exists(FilePath)) return new List<DownloadItem>();
            try
            {
                await using var fs = new FileStream(
                    FilePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                // 空文件 = 写侧还没写完(Move 之前 .tmp 已替换但内容为空,极少见);
                // 直接重试,不要把它当成"合法的空队列"静默丢掉历史。
                if (fs.Length == 0)
                {
                    lastError = "file is empty (writer likely mid-move)";
                }
                else
                {
                    var items = await JsonSerializer.DeserializeAsync<List<DownloadItem>>(fs, _options, ct).ConfigureAwait(false);
                    return items ?? new List<DownloadItem>();
                }
            }
            catch (JsonException ex)
            {
                lastError = $"parse failed: {ex.Message}";
            }
            catch (IOException ex)
            {
                lastError = $"read failed: {ex.Message}";
            }

            if (attempt < maxAttempts - 1)
                await Task.Delay(50, ct).ConfigureAwait(false);
        }

        _logger?.Error("downloads", $"downloads.json 读取失败(已重试 {maxAttempts} 次),返回空列表: {lastError}");
        return new List<DownloadItem>();
    }

    public async Task SaveAsync(IReadOnlyList<DownloadItem> items, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var json = JsonSerializer.Serialize(items, _options);

        // v1.0.0.x:每个 attempt 用**独立**临时文件名。之前固定 .tmp:两个 SaveAsync
        // 并发时(Enqueue / ProbeAndPersistSizeAsync / MoveTo 都会 fire-and-forget
        // 起 save)A 写完 tmp、B 覆盖 tmp,A 再 Move ⇒ B 的文件被搬走、B 的 Move 拿到
        // 不存在的路径(IOException),用户看到的是"写入失败,重试都没用"。
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var tmpPath = FilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                await File.WriteAllTextAsync(tmpPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
                File.Move(tmpPath, FilePath, overwrite: true);
                return;
            }
            catch (IOException ex) when (attempt < 2)
            {
                _logger?.Warn("downloads", $"downloads.json 写入失败(第 {attempt + 1} 次重试): {ex.Message}");
                TryDeleteQuiet(tmpPath);
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Error("downloads", $"downloads.json 写入失败: {ex.Message}");
                TryDeleteQuiet(tmpPath);
                return;
            }
        }
    }

    private static void TryDeleteQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort 清理残留 tmp */ }
    }
}
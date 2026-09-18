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

        try
        {
            await using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var items = await JsonSerializer.DeserializeAsync<List<DownloadItem>>(fs, _options, ct).ConfigureAwait(false);
            return items ?? new List<DownloadItem>();
        }
        catch (JsonException ex)
        {
            _logger?.Error("downloads", $"downloads.json 解析失败,返回空列表: {ex.Message}");
            return new List<DownloadItem>();
        }
        catch (IOException ex)
        {
            _logger?.Warn("downloads", $"downloads.json 读取失败: {ex.Message}");
            return new List<DownloadItem>();
        }
    }

    public async Task SaveAsync(IReadOnlyList<DownloadItem> items, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var json = JsonSerializer.Serialize(items, _options);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var tmpPath = FilePath + ".tmp";
                await File.WriteAllTextAsync(tmpPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
                File.Move(tmpPath, FilePath, overwrite: true);
                return;
            }
            catch (IOException ex) when (attempt < 2)
            {
                _logger?.Warn("downloads", $"downloads.json 写入失败(第 {attempt + 1} 次重试): {ex.Message}");
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Error("downloads", $"downloads.json 写入失败: {ex.Message}");
                return;
            }
        }
    }
}
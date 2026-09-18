using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

public class DownloadsRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DownloadsRepository _repo;

    public DownloadsRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dl_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repo = new DownloadsRepository(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private static DownloadItem MakeItem() => new()
    {
        Title = "Test",
        Source = ModelSourceKind.CivitAi,
        SourceId = "1",
        VersionName = "v1",
        TotalBytes = 1024,
        TargetPath = Path.Combine(Path.GetTempPath(), "x.safetensors"),
        Kind = ModelKind.Checkpoint,
    };

    [Fact]
    public async Task SaveAsync_WritesValidJson()
    {
        var items = new List<DownloadItem> { MakeItem() };
        await _repo.SaveAsync(items, CancellationToken.None);
        var path = Path.Combine(_tempDir, "config", "downloads.json");
        Assert.True(File.Exists(path));
        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"title\":", json);
        Assert.Contains("\"source\":", json);
    }

    [Fact]
    public async Task LoadAsync_RestoresItems()
    {
        var original = new List<DownloadItem> { MakeItem() };
        await _repo.SaveAsync(original, CancellationToken.None);

        var loaded = await _repo.LoadAsync(CancellationToken.None);

        Assert.Single(loaded);
        Assert.Equal("Test", loaded[0].Title);
        Assert.Equal(ModelSourceKind.CivitAi, loaded[0].Source);
        Assert.Equal("1", loaded[0].SourceId);
        Assert.Equal(DownloadStatus.Queued, loaded[0].Status);
    }

    [Fact]
    public async Task LoadAsync_MissingFile_ReturnsEmpty()
    {
        var loaded = await _repo.LoadAsync(CancellationToken.None);
        Assert.Empty(loaded);
    }

    [Fact]
    public async Task LoadAsync_CorruptFile_LogsAndReturnsEmpty()
    {
        var path = Path.Combine(_tempDir, "config");
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Combine(path, "downloads.json"), "{ not valid json");

        var loaded = await _repo.LoadAsync(CancellationToken.None);

        Assert.Empty(loaded);
    }

    [Fact]
    public async Task SaveAsync_OverwritesExistingFile()
    {
        await _repo.SaveAsync(new List<DownloadItem> { MakeItem() }, CancellationToken.None);
        await _repo.SaveAsync(new List<DownloadItem>(), CancellationToken.None);

        var loaded = await _repo.LoadAsync(CancellationToken.None);

        Assert.Empty(loaded);
    }
}
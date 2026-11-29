using System;
using System.IO;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v1.0.0.x (2026-11-29):PythonVersionDownloader 的纯逻辑测试(不真下载)。
/// 验证:版本列表、目录布局、IsInstalled 判定、失败输入的错误契约。
/// </summary>
public class PythonVersionDownloaderTests : IDisposable
{
    private readonly string _root;

    public PythonVersionDownloaderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"pyver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void SupportedVersions_Include_310_311_312_313()
    {
        var versions = PythonVersionDownloader.SupportedVersions;
        Assert.Contains("3.10", versions);
        Assert.Contains("3.11", versions);
        Assert.Contains("3.12", versions);
        Assert.Contains("3.13", versions);
    }

    [Fact]
    public void PathLayout_IsPythonEnvUnderVersionDir()
    {
        var d = new PythonVersionDownloader(_root);
        Assert.Equal(Path.Combine(_root, "PythonEnv"), d.PythonEnvRoot);
        Assert.Equal(Path.Combine(_root, "PythonEnv", "3.11"), d.GetVersionDir("3.11"));
        Assert.Equal(Path.Combine(_root, "PythonEnv", "3.11", "python.exe"), d.GetPythonExe("3.11"));
    }

    [Fact]
    public void IsInstalled_False_WhenMissing()
    {
        var d = new PythonVersionDownloader(_root);
        Assert.False(d.IsInstalled("3.11"));
        Assert.False(d.IsInstalled("3.12"));
    }

    [Fact]
    public void IsInstalled_True_WhenPythonExeAndEnsurepipExist()
    {
        var d = new PythonVersionDownloader(_root);
        var dir = d.GetVersionDir("3.11");
        Directory.CreateDirectory(Path.Combine(dir, "Lib", "ensurepip"));
        File.WriteAllText(d.GetPythonExe("3.11"), "");
        Assert.True(d.IsInstalled("3.11"));
    }

    [Fact]
    public void IsInstalled_False_WhenEnsurepipMissing_ButPythonExePresent()
    {
        // 这是"embeddable 版不可用"的核心判定:python.exe 有但没有 ensurepip → 不能建 venv
        var d = new PythonVersionDownloader(_root);
        Directory.CreateDirectory(d.GetVersionDir("3.12"));
        File.WriteAllText(d.GetPythonExe("3.12"), "");
        Assert.False(d.IsInstalled("3.12"));
    }

    [Fact]
    public async void Download_UnsupportedVersion_ReturnsFailWithoutNetwork()
    {
        var d = new PythonVersionDownloader(_root);
        var result = await d.DownloadAsync("2.7");
        Assert.False(result.Success);
        Assert.Contains("不支持", result.Message);
    }

    [Fact]
    public async void Download_AlreadyInstalled_ReturnsOkWithoutNetwork()
    {
        var d = new PythonVersionDownloader(_root);
        var dir = d.GetVersionDir("3.11");
        Directory.CreateDirectory(Path.Combine(dir, "Lib", "ensurepip"));
        File.WriteAllText(d.GetPythonExe("3.11"), "");
        var result = await d.DownloadAsync("3.11");
        Assert.True(result.Success);
        Assert.Equal(dir, result.InstallDir);
    }
}

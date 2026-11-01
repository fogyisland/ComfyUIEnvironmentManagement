using System;
using System.IO;
using ComfyUI.Manager.Services;
using Xunit;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v1.0.0.x (2026-08-30):TorchVersionDetector 读
/// &lt;venv&gt;/Lib/site-packages/torch/version.py 第 1 行 __version__ = 'X.Y.Z+cuNNN'。
/// <5ms file read,fallback 到 null(无 torch / 解析失败 / IO 错)。
/// </summary>
public class TorchVersionDetectorTests : IDisposable
{
    private readonly string _venvRoot;

    public TorchVersionDetectorTests()
    {
        _venvRoot = Path.Combine(Path.GetTempPath(), $"torch-detector-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_venvRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_venvRoot, recursive: true); } catch { /* best-effort */ }
    }

    private static Environment EnvWithVenv(string venvPath) => new() { VenvPath = venvPath };

    [Fact]
    public void TryDetect_NullVenvPath_ReturnsNull()
    {
        var env = new Environment { VenvPath = null };
        Assert.Null(TorchVersionDetector.TryDetect(env));
    }

    [Fact]
    public void TryDetect_EmptyVenvPath_ReturnsNull()
    {
        var env = new Environment { VenvPath = "" };
        Assert.Null(TorchVersionDetector.TryDetect(env));
    }

    [Fact]
    public void TryDetect_VenvMissing_ReturnsNull()
    {
        var env = EnvWithVenv(Path.Combine(_venvRoot, "does-not-exist"));
        Assert.Null(TorchVersionDetector.TryDetect(env));
    }

    [Fact]
    public void TryDetect_NoTorchPackage_ReturnsNull()
    {
        // venv 在,但 torch 目录不存在 — BED 没装或装失败
        var emptyVenv = Path.Combine(_venvRoot, "venv-no-torch");
        Directory.CreateDirectory(emptyVenv);
        var env = EnvWithVenv(emptyVenv);
        Assert.Null(TorchVersionDetector.TryDetect(env));
    }

    [Fact]
    public void TryDetect_RealPyTorchVersion_ReturnsExactString()
    {
        // 模拟 PyTorch 2.4.0+cu121 实际 version.py 头部
        WriteVersionPy("""
            from typing import Optional

            __all__ = ['__version__', 'debug', 'cuda', 'git_version', 'hip']
            __version__ = '2.4.0+cu121'
            debug = False
            cuda: Optional[str] = '12.1'
            git_version = 'e4ee3be4063b7c430974252fdf7db42273388d86'
            hip: Optional[str] = None
            """);

        Assert.Equal("2.4.0+cu121", TorchVersionDetector.TryDetect(EnvWithVenv(_venvRoot)));
    }

    [Fact]
    public void TryDetect_DoubleQuotedVersion_ReturnsExactString()
    {
        WriteVersionPy("__version__ = \"2.5.0+cu126\"\n");
        Assert.Equal("2.5.0+cu126", TorchVersionDetector.TryDetect(EnvWithVenv(_venvRoot)));
    }

    [Fact]
    public void TryDetect_NightlyDevVersion_ReturnsExactString()
    {
        // PyTorch nightly:`__version__ = '2.6.0.dev20240101+cu121'`
        WriteVersionPy("__version__ = '2.6.0.dev20240101+cu121'\n");
        Assert.Equal("2.6.0.dev20240101+cu121", TorchVersionDetector.TryDetect(EnvWithVenv(_venvRoot)));
    }

    [Fact]
    public void TryDetect_MalformedVersionFile_ReturnsNull()
    {
        WriteVersionPy("# garbage file\n# no version\n");
        Assert.Null(TorchVersionDetector.TryDetect(EnvWithVenv(_venvRoot)));
    }

    [Fact]
    public void TryDetect_EmptyVersionFile_ReturnsNull()
    {
        WriteVersionPy("");
        Assert.Null(TorchVersionDetector.TryDetect(EnvWithVenv(_venvRoot)));
    }

    private void WriteVersionPy(string content)
    {
        var torchDir = Path.Combine(_venvRoot, "Lib", "site-packages", "torch");
        Directory.CreateDirectory(torchDir);
        File.WriteAllText(Path.Combine(torchDir, "version.py"), content);
    }
}
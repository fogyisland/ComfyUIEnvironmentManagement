using System;
using System.IO;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// v1.0.0.x (2026-11-29):「Python 版本下载」VM 契约测试。
/// 用已经"下载"好的假目录让 DownloadAsync 走幂等快路径(零网络),
/// 验证下载完成后 → 自动登记解释器 → 设为 active 的完整链路。
/// </summary>
public sealed class SettingsViewModelPythonVersionTests : IDisposable
{
    private readonly string _root;
    private readonly string _settingsPath;

    public SettingsViewModelPythonVersionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pyver-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _settingsPath = Path.Combine(_root, "settings.inf");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static SettingsViewModel NewVm(string root, string settingsPath, PythonVersionDownloader? downloader)
        => new(
            new SettingsRepository(settingsPath),
            HttpProxyConfig.Disabled,
            new PythonInterpreterValidator(),
            pythonVersionDownloader: downloader);

    private static void FakeInstalled(PythonVersionDownloader downloader, string version)
    {
        var dir = downloader.GetVersionDir(version);
        Directory.CreateDirectory(Path.Combine(dir, "Lib", "ensurepip"));
        File.WriteAllText(downloader.GetPythonExe(version), "");
    }

    [Fact]
    public void PythonVersionOptions_ReflectsDownloadedState()
    {
        var downloader = new PythonVersionDownloader(_root);
        FakeInstalled(downloader, "3.11");
        var vm = NewVm(_root, _settingsPath, downloader);

        Assert.Equal(4, vm.PythonVersionOptions.Count);
        Assert.Equal("✓ 已下载", vm.PythonVersionOptions[1].Status);  // index 1 = 3.11
        Assert.Equal("未下载", vm.PythonVersionOptions[0].Status);   // index 0 = 3.10
    }

    [Fact]
    public async Task Download_RegistersInterpreter_AndSetsActive()
    {
        var downloader = new PythonVersionDownloader(_root);
        FakeInstalled(downloader, "3.12");
        var vm = NewVm(_root, _settingsPath, downloader);

        // 直接调用公开方法(幂等快路径:已下载 → DownloadAsync 立即返回,零网络)。
        // 按钮 CanExecute 在"已下载"时为 false 由另一个测试覆盖。
        await vm.DownloadPythonVersionAsync("3.12");

        Assert.False(vm.IsDownloadingPython);
        Assert.Contains("已下载", vm.PythonDownloadStatus);
        Assert.Equal("python-3.12", vm.ActivePythonInterpreterName);
        var entry = Assert.Single(vm.PythonInterpreters);
        Assert.Equal("python-3.12", entry.Name);
        Assert.Equal(downloader.GetPythonExe("3.12"), entry.Path);
    }

    [Fact]
    public void DownloadCommand_Disabled_WhenDownloaderNotInjected()
    {
        var vm = NewVm(_root, _settingsPath, null);
        Assert.False(vm.DownloadPythonVersionCommand.CanExecute("3.11"));
    }

    [Fact]
    public void DownloadCommand_Disabled_WhenAlreadyDownloaded()
    {
        var downloader = new PythonVersionDownloader(_root);
        FakeInstalled(downloader, "3.11");
        var vm = NewVm(_root, _settingsPath, downloader);
        Assert.False(vm.DownloadPythonVersionCommand.CanExecute("3.11"));
    }
}

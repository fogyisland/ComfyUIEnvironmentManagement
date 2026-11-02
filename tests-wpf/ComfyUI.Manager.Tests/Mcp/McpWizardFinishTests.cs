using System;
using System.IO;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels.FirstRunWizard;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-03) T12 fix round 1(Fix 1):<b>wizard Finish 不得抹掉 MCP 三字段</b>。
///
/// <para><b>为什么重要</b>:首启动时 wizard 是 <b>modeless</b> 的
/// (<c>App.xaml.cs</c> 启动时 <c>wizard.Show()</c>,main 窗口同时可见)⇒ 用户完全可以在
/// wizard 开着的时候切到 Settings 页勾「启用 MCP」。T11 的
/// <c>SettingsRepository.SaveMcpFields</c> 是<b>窄落盘</b> ⇒ 那一刻磁盘上**确实有**
/// MCP 三字段。但 wizard 的 <c>Finish()</c> 走的是
/// 「<c>new Models.Settings()</c>(全新对象,MCP 三字段是默认值)+ 整份覆盖 <c>Save</c>」
/// ⇒ <b>把用户刚配好的 MCP 三字段静默抹掉</b>。</para>
///
/// <para><b>用户可见后果</b>:UI 上 MCP 显示「未启用」,但 server 还在跑、还持着旧 token;
/// 再勾一次会生成新 token ⇒ 已配置的客户端 401;重启后 MCP 不再启动。</para>
///
/// <para>本文件里的用例<b>真的走 <c>Finish()</c> 的写入路径</b>(走 wizard 的
/// <c>FinishCommand</c> → <c>Finish()</c> → <c>SettingsRepository.Save</c>),
/// 并断言<b>落盘后的值</b>。</para>
/// </summary>
public sealed class McpWizardFinishTests : IDisposable
{
    private readonly string _appDataDir;
    private readonly string _projectRoot;

    public McpWizardFinishTests()
    {
        _appDataDir = Path.Combine(Path.GetTempPath(), "mcp-t12-fix1-appdata-" + Guid.NewGuid().ToString("N"));
        _projectRoot = Path.Combine(Path.GetTempPath(), "mcp-t12-fix1-proj-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_appDataDir);
        Directory.CreateDirectory(_projectRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_appDataDir)) Directory.Delete(_appDataDir, recursive: true); }
        catch (Exception ex) { Console.WriteLine($"[McpWizardFinishTests] appDataDir 清理失败:{ex.Message}"); }
        try { if (Directory.Exists(_projectRoot)) Directory.Delete(_projectRoot, recursive: true); }
        catch (Exception ex) { Console.WriteLine($"[McpWizardFinishTests] projectRoot 清理失败:{ex.Message}"); }
    }

    /// <summary>wizard 的 settings 落盘位置(= <c>&lt;projectRoot&gt;/config/settings.inf</c>)。</summary>
    private SettingsRepository NewRepo() => new SettingsRepository(new LocalDataPaths(_projectRoot));

    /// <summary>
    /// 回归用例:盘上已有 MCP 三字段(enabled + 非默认端口 + 非空 token)时,
    /// wizard <c>Finish()</c> 之后这三个值<b>必须还在</b>。
    /// </summary>
    [Fact]
    public void Finish_PreservesMcpFieldsAlreadyOnDisk()
    {
        // —— 1. 盘上先有一份「用户已在 Settings 页启用 MCP」的 settings ——
        var repo = NewRepo();
        repo.Save(new Settings
        {
            McpEnabled = true,
            McpPort = 20003,
            McpToken = "tok-t12-fix-round-1",
            EnvsDir = Path.Combine(_projectRoot, "oldenvs"),
        });

        // 落盘确认(前置条件本身也要成立,否则下面的断言没有意义)。
        var (before, _) = repo.LoadWithRawJson();
        Assert.True(before.McpEnabled);
        Assert.Equal(20003, before.McpPort);
        Assert.Equal("tok-t12-fix-round-1", before.McpToken);

        // —— 2. 走 wizard 的真实写入路径:构造 → 走到 Confirm → Finish ——
        var vm = new FirstRunWizardViewModel(_appDataDir, _projectRoot, repo);
        vm.InstallPath = _projectRoot;
        vm.PythonPath = "C:/python/python.exe";
        vm.EnvsDir = Path.Combine(_projectRoot, "myenvs") + Path.DirectorySeparatorChar;
        for (var i = 0; i < 5; i++)
        {
            vm.NextCommand.Execute(null);
        }
        Assert.Equal(FirstRunWizardStep.Confirm, vm.CurrentStep);

        var completed = false;
        vm.Completed += () => completed = true;
        vm.FinishCommand.Execute(null);
        Assert.True(completed);

        // —— 3. 断言**落盘后的值**:MCP 三字段没被抹掉 ——
        var (after, _) = NewRepo().LoadWithRawJson();
        Assert.True(after.McpEnabled, "wizard Finish 把盘上的 mcp_enabled 抹掉了");
        Assert.Equal(20003, after.McpPort);
        Assert.Equal("tok-t12-fix-round-1", after.McpToken);

        // —— 4. wizard 自己的行为没被改坏(8 个路径字段照常写入)——
        Assert.Equal(vm.EnvsDir, after.EnvsDir);
    }

    /// <summary>
    /// 降级用例:盘上**没有** settings.inf(wizard 首次启动的常态)时,
    /// <c>Finish()</c> 必须正常跑完(读失败不能炸),并写出默认值。
    /// </summary>
    [Fact]
    public void Finish_SucceedsWhenSettingsFileIsMissing()
    {
        var vm = new FirstRunWizardViewModel(_appDataDir, _projectRoot, NewRepo());
        vm.InstallPath = _projectRoot;
        vm.PythonPath = "C:/python/python.exe";
        for (var i = 0; i < 5; i++)
        {
            vm.NextCommand.Execute(null);
        }

        var completed = false;
        vm.Completed += () => completed = true;
        vm.FinishCommand.Execute(null);

        Assert.True(completed);

        var (after, _) = NewRepo().LoadWithRawJson();
        Assert.False(after.McpEnabled);
        Assert.Equal(17890, after.McpPort);
    }
}

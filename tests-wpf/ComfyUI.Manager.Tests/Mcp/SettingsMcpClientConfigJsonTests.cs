using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-05):SettingsView MCP 分区「客户端配置 JSON」的行为测试。
///
/// <para><b>用户要什么</b>:界面上给一份可直接粘进 AI 客户端(<c>mcpServers</c> 格式)的
/// JSON 示例,里面是<b>当前</b>的端口与地址,并且有按钮一键复制。</para>
///
/// <para><b>三条必须守住的语义</b>:
/// ① 地址/端口取<b>当前</b>值 —— 改端口后示例必须跟着变(否则用户复制到旧端口);
/// ② 界面上的令牌是<b>掩码</b>,真 token 只在「复制配置 JSON」的剪贴板内容里出现;
/// ③ 没有 token 时也照常可复制(用户要的核心是地址与端口),只是令牌位是占位符
///    且状态文本要提示。</para>
///
/// <para><b>为什么不需要 STA 线程</b>:只测 VM 的属性 / 命令,不构造任何 WPF 元素;
/// 剪贴板通过 internal seam <c>ClipboardSetTextOverride</c> 注入(不碰真剪贴板)。</para>
/// </summary>
public sealed class SettingsMcpClientConfigJsonTests
{
    private const int DefaultPort = 17890;

    // ============================================================
    // 1. 示例 JSON 内嵌当前地址与端口
    // ============================================================

    [Fact]
    public void McpClientConfigJson_ContainsCurrentAddressAndPort()
    {
        var (vm, _) = MakeVm(port: DefaultPort);

        var json = vm.McpClientConfigJson;

        Assert.Contains($"http://127.0.0.1:{DefaultPort}/mcp", json);
        // 必须是可解析的合法 JSON —— 用户会直接粘进客户端。
        using var doc = JsonDocument.Parse(json);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("comfyui-manager");
        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal(
            $"http://127.0.0.1:{DefaultPort}/mcp",
            server.GetProperty("url").GetString());
        Assert.True(server.GetProperty("headers").TryGetProperty("Authorization", out _));
    }

    [Fact]
    public void McpClientConfigJson_FollowsPortChange_AndRaisesPropertyChanged()
    {
        var (vm, settings) = MakeVm(port: DefaultPort);
        var raised = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) raised.Add(e.PropertyName);
        };

        settings.McpEnabled = false;   // 未启用 ⇒ 只落盘,不碰 host
        vm.McpPort = 18888;

        Assert.Contains(nameof(SettingsViewModel.McpClientConfigJson), raised);
        Assert.Contains("http://127.0.0.1:18888/mcp", vm.McpClientConfigJson);
        Assert.DoesNotContain($"http://127.0.0.1:{DefaultPort}/mcp", vm.McpClientConfigJson);
    }

    // ============================================================
    // 2. 界面显示:令牌必须是掩码
    // ============================================================

    [Fact]
    public void McpClientConfigJson_MasksToken_AndNeverLeaksRealValue()
    {
        var (vm, settings) = MakeVm(port: DefaultPort);
        settings.McpToken = "real-token-abcdef";

        var json = vm.McpClientConfigJson;

        Assert.Contains(SettingsViewModel.McpTokenMaskForJson, json);
        Assert.DoesNotContain("real-token-abcdef", json);
        // 掩码版本同样必须是合法 JSON(界面上那一段可以直接读)。
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(
            $"Bearer {SettingsViewModel.McpTokenMaskForJson}",
            doc.RootElement.GetProperty("mcpServers")
                .GetProperty("comfyui-manager")
                .GetProperty("headers")
                .GetProperty("Authorization")
                .GetString());
    }

    [Fact]
    public void McpClientConfigJson_NoToken_UsesPlaceholder()
    {
        var (vm, settings) = MakeVm(port: DefaultPort);
        settings.McpToken = "";

        var json = vm.McpClientConfigJson;

        Assert.Contains(SettingsViewModel.McpTokenMissingForJson, json);
        using var doc = JsonDocument.Parse(json);
        var authorization = doc.RootElement.GetProperty("mcpServers")
            .GetProperty("comfyui-manager")
            .GetProperty("headers")
            .GetProperty("Authorization")
            .GetString();
        Assert.Equal($"Bearer {SettingsViewModel.McpTokenMissingForJson}", authorization);
    }

    // ============================================================
    // 3. 复制命令:剪贴板里必须是「含真 token」的完整配置
    // ============================================================

    [Fact]
    public void CopyCommand_CopiesJsonWithRealTokenAndCurrentAddress()
    {
        var (vm, settings) = MakeVm(port: DefaultPort);
        settings.McpToken = "real-token-abcdef";
        string? copied = null;
        vm.ClipboardSetTextOverride = text => copied = text;

        Assert.True(vm.CopyMcpClientConfigCommand.CanExecute(null));
        vm.CopyMcpClientConfigCommand.Execute(null);

        Assert.False(string.IsNullOrWhiteSpace(copied));
        using var doc = JsonDocument.Parse(copied!);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("comfyui-manager");
        Assert.Equal(
            $"http://127.0.0.1:{DefaultPort}/mcp",
            server.GetProperty("url").GetString());
        Assert.Equal(
            "Bearer real-token-abcdef",
            server.GetProperty("headers").GetProperty("Authorization").GetString());

        // 复制成功要有反馈;且反馈里绝不出现真 token。
        Assert.Contains("已复制", vm.McpStatusText);
        Assert.DoesNotContain("real-token-abcdef", vm.McpStatusText);
    }

    [Fact]
    public void CopyCommand_NoToken_StillCopiesExample_AndWarns()
    {
        var (vm, settings) = MakeVm(port: DefaultPort);
        settings.McpToken = "";
        string? copied = null;
        vm.ClipboardSetTextOverride = text => copied = text;

        // 用户的核心诉求是「当前端口和地址」⇒ 没有令牌也必须能复制。
        Assert.True(vm.CopyMcpClientConfigCommand.CanExecute(null));
        vm.CopyMcpClientConfigCommand.Execute(null);

        Assert.False(string.IsNullOrWhiteSpace(copied));
        using var doc = JsonDocument.Parse(copied!);
        Assert.Equal(
            $"http://127.0.0.1:{DefaultPort}/mcp",
            doc.RootElement.GetProperty("mcpServers")
                .GetProperty("comfyui-manager")
                .GetProperty("url")
                .GetString());
        Assert.Contains(SettingsViewModel.McpTokenMissingForJson, copied!);
        Assert.Contains("尚未生成访问令牌", vm.McpStatusText);
    }

    [Fact]
    public void CopyCommand_TokenWithQuoteAndBackslash_ProducesValidJson()
    {
        // settings.inf 是纯文本,用户可能手写进引号 / 反斜杠 ——
        // 直接拼串会产出非法 JSON,粘进客户端只会报「格式错误」。
        var (vm, settings) = MakeVm(port: DefaultPort);
        settings.McpToken = "a\"b\\c";
        string? copied = null;
        vm.ClipboardSetTextOverride = text => copied = text;

        vm.CopyMcpClientConfigCommand.Execute(null);

        using var doc = JsonDocument.Parse(copied!);
        Assert.Equal(
            "Bearer a\"b\\c",
            doc.RootElement.GetProperty("mcpServers")
                .GetProperty("comfyui-manager")
                .GetProperty("headers")
                .GetProperty("Authorization")
                .GetString());
    }

    [Fact]
    public void CopyCommand_ClipboardThrows_ReportsFailure()
    {
        var (vm, settings) = MakeVm(port: DefaultPort);
        settings.McpToken = "real-token-abcdef";
        vm.ClipboardSetTextOverride = _ => throw new InvalidOperationException("剪贴板被占用");

        vm.CopyMcpClientConfigCommand.Execute(null);

        Assert.Contains("复制 MCP 配置 JSON 失败", vm.McpStatusText);
        Assert.Contains("剪贴板被占用", vm.McpStatusText);
        Assert.DoesNotContain("real-token-abcdef", vm.McpStatusText);
    }

    // ============================================================
    // 4. 服务在跑时:地址取真实 BaseUrl,换端口后示例跟着变
    // ============================================================

    [Fact]
    public async Task McpClientConfigJson_FollowsRunningHostPort()
    {
        var control = new FakeMcpServerControl();
        var (vm, _) = MakeVm(port: DefaultPort, mcpControl: control);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;
        Assert.Contains($"http://127.0.0.1:{DefaultPort}/mcp", vm.McpClientConfigJson);

        vm.McpPort = 19000;
        await vm.PendingMcpOperation;

        Assert.Equal(1, control.RestartCount);
        Assert.Equal(19000, control.LastRestartPort);
        Assert.Contains("http://127.0.0.1:19000/mcp", vm.McpClientConfigJson);
        Assert.DoesNotContain($"http://127.0.0.1:{DefaultPort}/mcp", vm.McpClientConfigJson);
    }

    // ============================================================
    // helpers
    // ============================================================

    private static (SettingsViewModel vm, Settings settings) MakeVm(
        int port, IMcpServerControl? mcpControl = null)
    {
        var settings = new Settings
        {
            TemplatePythonDir = "",
            DefaultPythonVersion = "",
            McpEnabled = false,
            McpPort = port,
            McpToken = "",
        };
        var vm = new SettingsViewModel(
            new NullSettingsRepository(),
            HttpProxyConfig.Disabled,
            new FakeValidator(),
            settings,
            mcpControl: mcpControl);
        return (vm, settings);
    }

    /// <summary>
    /// 不写磁盘的仓库替身 —— 本文件的用例只关心 VM 的属性 / 命令,
    /// 不验证落盘(那是 <c>SettingsMcpSectionTests</c> 的责任)。
    /// </summary>
    private sealed class NullSettingsRepository : SettingsRepository
    {
        public NullSettingsRepository()
            : base(Path.Combine(Path.GetTempPath(), $"mcp-json-{Guid.NewGuid():N}.inf"))
        {
        }

        public override Settings Load() => new();

        public override void Save(Settings s) { }

        public override void SaveMcpFields(bool enabled, int port, string token) { }
    }

    private sealed class FakeValidator : IPythonInterpreterValidator
    {
        public Task<ValidationResult> ValidateAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new ValidationResult(true, "3.11.0"));
    }

    /// <summary>
    /// 只记录调用并模拟 BaseUrl 的最小控制面替身
    /// (与 <c>SettingsMcpSectionTests.FakeMcpServerControl</c> 同职责,但只保留本文件用到的部分)。
    /// </summary>
    private sealed class FakeMcpServerControl : IMcpServerControl
    {
        public int RestartCount { get; private set; }
        public int LastRestartPort { get; private set; }
        public bool IsRunning { get; private set; }
        public string BaseUrl { get; private set; } = "";

        public Task StartAsync(CancellationToken ct = default)
        {
            IsRunning = true;
            BaseUrl = "http://127.0.0.1:17890/mcp";
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public Task RestartAsync(int port, CancellationToken ct = default)
        {
            RestartCount++;
            LastRestartPort = port;
            IsRunning = true;
            BaseUrl = $"http://127.0.0.1:{port}/mcp";
            return Task.CompletedTask;
        }
    }
}

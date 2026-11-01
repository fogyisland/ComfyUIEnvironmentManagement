using System;
using System.IO;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

/// <summary>
/// v1.0.0.x (2026-11-01) feat(mcp) T2:Settings 契约(McpEnabled / McpPort / McpToken)
/// 的持久化回归测试。覆盖:默认值、.inf round-trip、缺文件时保留默认值。
/// </summary>
public sealed class SettingsRepositoryMcpTests : IDisposable
{
    private readonly string _dir;
    private readonly string _infPath;

    public SettingsRepositoryMcpTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "settings-mcp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _infPath = Path.Combine(_dir, "settings.inf");
    }

    public void Dispose()
    {
        // 临时目录清理失败可忽略:测试已完成,残留目录不影响后续用例。
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Defaults_McpDisabled_DefaultPort()
    {
        var s = new Settings();
        Assert.False(s.McpEnabled);
        Assert.Equal(17890, s.McpPort);
    }

    [Fact]
    public void RoundTrip_PersistsMcpFields()
    {
        var repo = new SettingsRepository(_infPath);
        repo.Save(new Settings { McpEnabled = true, McpPort = 18000, McpToken = "tok-abc" });

        var loaded = new SettingsRepository(_infPath).Load();

        Assert.True(loaded.McpEnabled);
        Assert.Equal(18000, loaded.McpPort);
        Assert.Equal("tok-abc", loaded.McpToken);
    }

    [Fact]
    public void Load_MissingFile_KeepsMcpDefaults()
    {
        var loaded = new SettingsRepository(_infPath).Load();
        Assert.False(loaded.McpEnabled);
        Assert.Equal(17890, loaded.McpPort);
    }
}

using System;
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
/// v1.0.0.x (2026-11-02) T11:SettingsView「MCP」分区的行为测试。
///
/// <para><b>为什么不需要 STA 线程</b>:本文件只测 <see cref="SettingsViewModel"/> 的
/// 普通属性 / 命令,<b>不构造任何 WPF 元素</b>(不 new Window / UserControl / 控件树)
/// ⇒ 不涉及 UI 线程亲和性。剪贴板也<b>不碰真剪贴板</b> ——
/// 通过 <c>SettingsViewModel.ClipboardSetTextOverride</c> 这个 internal seam 注入假剪贴板
/// (与 <c>DashboardViewModel.ClipboardSetTextOverride</c> 同一套路)。</para>
///
/// <para><b>为什么用 <see cref="IMcpServerControl"/> 而不是真的 host</b>:
/// <see cref="McpServerHost"/> 是 <c>sealed</c> 且端口构造时定死 ⇒ 替身不了;
/// T11 因此定义了窄接口 + 适配器,单测注入 fake 即可验证
/// 「勾选 → 启停 → 失败回滚」「改端口 → 重建 → 失败回滚」这两条链路。</para>
///
/// <para><b>异步确定性</b>:VM 的 setter 是同步的(属性 setter 不能 await)⇒ 启停走
/// fire-and-forget,把 Task 挂在 <c>SettingsViewModel.PendingMcpOperation</c> 上;
/// 测试 await 它即可拿到确定结果(而不是 sleep 轮询)。</para>
/// </summary>
public sealed class SettingsMcpSectionTests
{
    // ============================================================
    // 1. McpEnabled setter → true ⇒ 调 host 启动
    // ============================================================

    [Fact]
    public async Task McpEnabled_True_CallsStartAndSavesImmediately()
    {
        var control = new FakeMcpServerControl();
        var (vm, repo, settings) = MakeVm(mcpControl: control);
        var savesBefore = repo.SaveCount;

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        Assert.Equal(1, control.StartCount);
        Assert.Equal(0, control.StopCount);
        Assert.True(vm.McpEnabled);
        Assert.True(settings.McpEnabled);

        // 🔴 红线 2:立即落盘(不走 MarkDirty)—— host 在跑,磁盘上必须也是 true,
        // 否则重启后 MCP 起不来,用户以为「勾了也没用」。
        Assert.True(repo.SaveCount > savesBefore);
        Assert.True(repo.LastSavedMcpEnabled);
    }

    // ============================================================
    // 2. McpEnabled setter → true 但启动失败 ⇒ 回滚为 false + 错误摘要
    // ============================================================

    [Fact]
    public async Task McpEnabled_StartFails_RollsBackToFalse_WithErrorSummary()
    {
        var control = new FakeMcpServerControl
        {
            StartException = new InvalidOperationException("端口 17890 已被占用")
        };
        var (vm, repo, settings) = MakeVm(mcpControl: control);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        // 🔴 回滚是硬性要求:启动失败却显示「已启用」是最糟的 UX。
        Assert.False(vm.McpEnabled);
        Assert.False(settings.McpEnabled);
        // 回滚后必须重新落盘,否则磁盘上还留着 true。
        Assert.False(repo.LastSavedMcpEnabled);

        // 错误摘要必须非空且带上下文(端口号 + 原因)
        Assert.False(string.IsNullOrWhiteSpace(vm.McpStatusText));
        Assert.Contains("17890", vm.McpStatusText);
        Assert.Contains("已被占用", vm.McpStatusText);
    }

    [Fact]
    public async Task McpEnabled_InvalidPort_DoesNotStart_RollsBackToFalse()
    {
        var control = new FakeMcpServerControl();
        var (vm, _, settings) = MakeVm(mcpControl: control);
        settings.McpPort = 80; // 越界

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        // 不启动 + 回滚为 false + 提示合法范围
        Assert.Equal(0, control.StartCount);
        Assert.False(vm.McpEnabled);
        Assert.False(settings.McpEnabled);
        Assert.Contains("1024-65535", vm.McpStatusText);
    }

    // ============================================================
    // 3. McpEnabled setter → false ⇒ 调 host 停止
    // ============================================================

    [Fact]
    public async Task McpEnabled_False_CallsStop()
    {
        var control = new FakeMcpServerControl();
        var (vm, repo, settings) = MakeVm(mcpControl: control);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;
        Assert.Equal(1, control.StartCount);

        vm.McpEnabled = false;
        await vm.PendingMcpOperation;

        Assert.Equal(1, control.StopCount);
        Assert.False(vm.McpEnabled);
        Assert.False(settings.McpEnabled);
        Assert.False(repo.LastSavedMcpEnabled);
    }

    // ============================================================
    // 4. McpPort 越界 ⇒ 不启动 + 状态提示 + 旧端口保留
    // ============================================================

    [Theory]
    [InlineData(80)]
    [InlineData(70000)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task McpPort_OutOfRange_DoesNotStart_ShowsStatus_KeepsOldPort(int badPort)
    {
        var control = new FakeMcpServerControl();
        var (vm, _, settings) = MakeVm(mcpControl: control);
        var oldPort = vm.McpPort;

        vm.McpPort = badPort;
        await vm.PendingMcpOperation;

        // 不启动
        Assert.Equal(0, control.StartCount);
        Assert.Equal(0, control.RestartCount);
        // 旧端口保留(不把非法端口写进 settings —— 否则下次启动 host ctor 直接抛)
        Assert.Equal(oldPort, vm.McpPort);
        Assert.Equal(oldPort, settings.McpPort);
        // 状态提示非空且含合法范围
        Assert.False(string.IsNullOrWhiteSpace(vm.McpStatusText));
        Assert.Contains("1024-65535", vm.McpStatusText);
    }

    // ============================================================
    // 5. McpPort 合法 ⇒ 立即保存
    // ============================================================

    [Fact]
    public void McpPort_Valid_IsSavedImmediately()
    {
        var (vm, repo, settings) = MakeVm();
        var savesBefore = repo.SaveCount;

        vm.McpPort = 20001;

        Assert.Equal(20001, vm.McpPort);
        Assert.Equal(20001, settings.McpPort);
        // 🔴 立即落盘(不等用户点「保存」)
        Assert.True(repo.SaveCount > savesBefore);
        Assert.Equal(20001, repo.LastSavedMcpPort);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(65535)]
    public void McpPort_BoundaryValues_AreAccepted(int port)
    {
        var (vm, _, settings) = MakeVm();

        vm.McpPort = port;

        Assert.Equal(port, vm.McpPort);
        Assert.Equal(port, settings.McpPort);
    }

    // ============================================================
    // 6. McpTokenText ⇒ 掩码,不含真 token
    // ============================================================

    [Fact]
    public void McpTokenText_IsMasked_AndNeverContainsRealToken()
    {
        const string realToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var (vm, _, settings) = MakeVm();
        settings.McpToken = realToken;

        var shown = vm.McpTokenText;

        Assert.False(string.IsNullOrWhiteSpace(shown));
        Assert.DoesNotContain(realToken, shown);
        // 掩码里也不能出现 token 的任何一段(前 8 / 后 8 位)
        Assert.DoesNotContain(realToken[..8], shown);
        Assert.DoesNotContain(realToken[^8..], shown);
    }

    [Fact]
    public void McpTokenText_WhenNoToken_SaysNotGenerated()
    {
        var (vm, _, settings) = MakeVm();
        settings.McpToken = "";

        Assert.Equal("未生成", vm.McpTokenText);
    }

    // ============================================================
    // 7. CopyMcpTokenCommand ⇒ 复制的是【真】token(假剪贴板)
    // ============================================================

    [Fact]
    public void CopyMcpTokenCommand_CopiesRealToken_NotMask()
    {
        const string realToken = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef";
        var (vm, _, settings) = MakeVm();
        settings.McpToken = realToken;

        string? copied = null;
        vm.ClipboardSetTextOverride = text => copied = text;

        vm.CopyMcpTokenCommand.Execute(null);

        Assert.Equal(realToken, copied);
        // 复制的不是掩码串
        Assert.NotEqual(vm.McpTokenText, copied);
    }

    [Fact]
    public void CopyMcpTokenCommand_WhenNoToken_DoesNotTouchClipboard()
    {
        var (vm, _, settings) = MakeVm();
        settings.McpToken = "";

        var touched = false;
        vm.ClipboardSetTextOverride = _ => touched = true;

        vm.CopyMcpTokenCommand.Execute(null);

        Assert.False(touched);
        Assert.False(string.IsNullOrWhiteSpace(vm.McpStatusText));
    }

    // ============================================================
    // 8. McpAddressText ⇒ 格式正确
    // ============================================================

    [Fact]
    public void McpAddressText_HasExpectedFormat()
    {
        var (vm, _, _) = MakeVm();

        var address = vm.McpAddressText;

        Assert.Equal("http://127.0.0.1:17890/mcp", address);
    }

    [Fact]
    public void McpAddressText_FollowsCurrentPort()
    {
        var (vm, _, _) = MakeVm();

        vm.McpPort = 20002;

        Assert.Equal("http://127.0.0.1:20002/mcp", vm.McpAddressText);
    }

    // ============================================================
    // 9. 改端口(已启用)⇒ 必须真的重建 host(RestartAsync)
    // ============================================================

    [Fact]
    public async Task McpPort_ChangedWhileEnabled_RestartsHostOnNewPort()
    {
        var control = new FakeMcpServerControl();
        var (vm, _, settings) = MakeVm(mcpControl: control);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        vm.McpPort = 20003;
        await vm.PendingMcpOperation;

        // 🔴 红线 3:端口改了必须真的换端口(host 的 _port 是 readonly ⇒ 只能重建)
        Assert.Equal(1, control.RestartCount);
        Assert.Equal(20003, control.LastRestartPort);
        Assert.Equal(20003, settings.McpPort);
    }

    // ============================================================
    // 10. 换端口失败 ⇒ 回滚到旧端口 + 状态提示
    // ============================================================

    [Fact]
    public async Task McpPort_RestartFails_RollsBackToOldPort_WithStatus()
    {
        var control = new FakeMcpServerControl
        {
            RestartException = new InvalidOperationException("新端口被占用")
        };
        var (vm, repo, settings) = MakeVm(mcpControl: control);
        var oldPort = vm.McpPort;

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        vm.McpPort = 20004;
        await vm.PendingMcpOperation;

        // 回滚到旧端口(与启动失败回滚开关对称)
        Assert.Equal(oldPort, vm.McpPort);
        Assert.Equal(oldPort, settings.McpPort);
        Assert.Equal(oldPort, repo.LastSavedMcpPort);

        Assert.False(string.IsNullOrWhiteSpace(vm.McpStatusText));
        Assert.Contains("回滚", vm.McpStatusText);
        Assert.Contains("20004", vm.McpStatusText);
    }

    // ============================================================
    // 11. 首次启用 ⇒ 自动生成 token(32 字节 hex)
    // ============================================================

    [Fact]
    public async Task McpEnabled_FirstEnable_GeneratesToken()
    {
        var control = new FakeMcpServerControl();
        var (vm, _, settings) = MakeVm(mcpControl: control);
        Assert.Equal("", settings.McpToken);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        Assert.Equal(McpTokenGenerator.TokenByteLength * 2, settings.McpToken.Length);
        Assert.Matches("^[0-9a-f]{64}$", settings.McpToken);
        // 生成的 token 不能被掩码串泄露
        Assert.DoesNotContain(settings.McpToken, vm.McpTokenText);
    }

    [Fact]
    public async Task McpEnabled_Enable_KeepsExistingToken()
    {
        const string existing = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        var control = new FakeMcpServerControl();
        var (vm, _, settings) = MakeVm(mcpControl: control);
        settings.McpToken = existing;

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        Assert.Equal(existing, settings.McpToken);
    }

    // ============================================================
    // 12. 降级路径:没注入 mcpControl ⇒ 只写 settings + 状态文本,不报错
    // ============================================================

    [Fact]
    public async Task McpEnabled_WithoutControl_DoesNotThrow_AndExplainsDegradation()
    {
        var (vm, repo, settings) = MakeVm(mcpControl: null);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        Assert.True(vm.McpEnabled);
        Assert.True(settings.McpEnabled);
        Assert.True(repo.LastSavedMcpEnabled);
        // 必须说清楚「没真的起服务」,不能假装成功
        Assert.False(string.IsNullOrWhiteSpace(vm.McpStatusText));
        Assert.Contains("未装配", vm.McpStatusText);
    }

    [Fact]
    public async Task McpPort_WithoutControl_DoesNotThrow()
    {
        var (vm, repo, settings) = MakeVm(mcpControl: null);

        vm.McpPort = 20005;
        await vm.PendingMcpOperation;

        Assert.Equal(20005, settings.McpPort);
        Assert.Equal(20005, repo.LastSavedMcpPort);
        Assert.False(string.IsNullOrWhiteSpace(vm.McpStatusText));
    }

    // ============================================================
    // 13. Stop 失败 ⇒ 不推翻用户的「停用」意图,但状态要说清楚
    // ============================================================

    [Fact]
    public async Task McpEnabled_StopFails_RollsBackToEnabled_KeepsDiskConsistent()
    {
        var control = new FakeMcpServerControl
        {
            StopException = new InvalidOperationException("释放端口失败")
        };
        var (vm, repo, settings) = MakeVm(mcpControl: control);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        vm.McpEnabled = false;
        await vm.PendingMcpOperation;

        // 🔴 与「启动失败 ⇒ 回滚为 false」完全对称:停机失败 ⇒ 回滚为 true,
        //    因为服务其实还在跑 ⇒ 开关显示「已启用」才与事实相符,
        //    磁盘上的值也必须与运行状态一致(notes §3.1「启停状态必须与落盘状态一致」)。
        Assert.True(vm.McpEnabled);
        Assert.True(settings.McpEnabled);
        Assert.True(repo.LastSavedMcpEnabled);
        Assert.Contains("停止失败", vm.McpStatusText);
    }

    // ============================================================
    // 14. 落盘失败 ⇒ 状态文本里必须能看出「没写进磁盘」
    // ============================================================

    [Fact]
    public async Task McpEnabled_SaveFails_ShowsSaveErrorInStatus()
    {
        var control = new FakeMcpServerControl();
        var (vm, repo, _) = MakeVm(mcpControl: control);
        repo.SaveException = new System.IO.IOException("settings.inf 被占用");

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        // 🔴 写盘失败不能静默吞掉 —— 否则用户看到「已启用」,重启后 MCP 却没起来,
        // 而磁盘上没有任何线索。
        Assert.Contains("写盘失败", vm.McpStatusText);
        Assert.Contains("settings.inf 被占用", vm.McpStatusText);
    }

    [Fact]
    public void McpPort_SaveFails_ShowsSaveErrorInStatus()
    {
        var (vm, repo, _) = MakeVm();
        repo.SaveException = new System.IO.IOException("settings.inf 被占用");

        vm.McpPort = 20006;

        Assert.Contains("写盘失败", vm.McpStatusText);
        // 端口本身仍然生效(内存里已经改了)—— 只是没能持久化。
        Assert.Equal(20006, vm.McpPort);
    }

    // ============================================================
    // 辅助
    // ============================================================

    private static (SettingsViewModel vm, FakeSettingsRepository repo, Settings settings) MakeVm(
        IMcpServerControl? mcpControl = null)
    {
        var repo = new FakeSettingsRepository();
        var settings = new Settings
        {
            TemplatePythonDir = "",
            DefaultPythonVersion = "",
            McpEnabled = false,
            McpPort = 17890,
            McpToken = ""
        };
        var validator = new FakeValidator();
        var vm = new SettingsViewModel(
            repo,
            HttpProxyConfig.Disabled,
            validator,
            settings,
            mcpControl: mcpControl);
        return (vm, repo, settings);
    }

    private sealed class FakeValidator : IPythonInterpreterValidator
    {
        public Task<ValidationResult> ValidateAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new ValidationResult(true, "3.11.0"));
    }

    /// <summary>
    /// 只记录调用 + 可注入异常的 <see cref="IMcpServerControl"/> 替身。
    /// 🔴 不继承 <c>McpServerHost</c>(它是 sealed)—— 这正是窄接口存在的理由。
    /// </summary>
    private sealed class FakeMcpServerControl : IMcpServerControl
    {
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int RestartCount { get; private set; }
        public int LastRestartPort { get; private set; }
        public Exception? StartException { get; init; }
        public Exception? StopException { get; init; }
        public Exception? RestartException { get; init; }

        public bool IsRunning { get; private set; }

        public string BaseUrl { get; private set; } = "";

        public Task StartAsync(CancellationToken ct = default)
        {
            StartCount++;
            if (StartException is not null) throw StartException;
            IsRunning = true;
            BaseUrl = "http://127.0.0.1:17890/mcp";
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCount++;
            if (StopException is not null) throw StopException;
            IsRunning = false;
            return Task.CompletedTask;
        }

        public Task RestartAsync(int port, CancellationToken ct = default)
        {
            RestartCount++;
            LastRestartPort = port;
            if (RestartException is not null) throw RestartException;
            IsRunning = true;
            BaseUrl = $"http://127.0.0.1:{port}/mcp";
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 只记录 <c>Save</c> 的假仓库(<see cref="SettingsRepository.Save"/> 是 virtual ⇒ 可覆写)。
    /// ⚠️ 断言用<b>快照</b>(<c>LastSavedMcpEnabled</c> / <c>LastSavedMcpPort</c>)而不是
    /// 保留 settings 引用 —— 因为 VM 改的是同一个 Settings 实例,留引用会「看着对其实没验到落盘」。
    /// </summary>
    private sealed class FakeSettingsRepository : SettingsRepository
    {
        public int SaveCount { get; private set; }
        public bool LastSavedMcpEnabled { get; private set; }
        public int LastSavedMcpPort { get; private set; }

        /// <summary>注入的写盘异常(用来验证写盘失败会被显示出来)。</summary>
        public Exception? SaveException { get; set; }

        private Settings _stored = new();

        public FakeSettingsRepository()
            : base(System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"fake-mcp-{Guid.NewGuid():N}.inf"))
        {
        }

        public override Settings Load() => _stored;

        public override void Save(Settings s)
        {
            SaveCount++;
            if (SaveException is not null) throw SaveException;
            LastSavedMcpEnabled = s.McpEnabled;
            LastSavedMcpPort = s.McpPort;
            _stored = s;
        }
    }
}

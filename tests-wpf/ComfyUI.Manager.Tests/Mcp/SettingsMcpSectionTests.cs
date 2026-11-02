using System;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Services.Inf;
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
    // 15. I-1 回归:窄落盘 —— 勾 MCP 不能把别的设置页的脏字段一起写进磁盘
    // ============================================================

    [Fact]
    public async Task McpPersist_DoesNotWriteOtherDirtyFields()
    {
        var infPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"mcp-narrow-{Guid.NewGuid():N}.inf");
        try
        {
            // 🔴 用**真实**仓库(临时 .inf)—— 只有真实落盘才能验出「有没有连坐写盘」
            var realRepo = new SettingsRepository(infPath);
            realRepo.Save(new Settings
            {
                MaxConcurrentDownloads = 2,
                McpEnabled = false,
                McpPort = 17890,
                McpToken = "",
            });

            var settings = realRepo.Load();
            var vm = new SettingsViewModel(
                realRepo,
                HttpProxyConfig.Disabled,
                new FakeValidator(),
                settings,
                mcpControl: new FakeMcpServerControl());

            // 用户在别的字段改了值(还没点「保存」⇒ 磁盘上此刻应该还是 2)
            settings.MaxConcurrentDownloads = 3;

            // 勾选 MCP ⇒ 立即落盘
            vm.McpEnabled = true;
            await vm.PendingMcpOperation;

            var onDisk = realRepo.Load();
            // 🔴 别的脏字段一个字都不能被带进磁盘(I-1)
            Assert.Equal(2, onDisk.MaxConcurrentDownloads);
            // MCP 三字段必须真的落盘了
            Assert.True(onDisk.McpEnabled);
            Assert.Equal(17890, onDisk.McpPort);
            Assert.False(string.IsNullOrWhiteSpace(onDisk.McpToken));
        }
        finally
        {
            if (System.IO.File.Exists(infPath)) System.IO.File.Delete(infPath);
        }
    }

    // ============================================================
    // 16. I-1 变体:窄落盘失败(内存 true / 磁盘 false)时,
    //     「放弃修改」不能把 MCP 三字段悄悄改回去
    // ============================================================

    [Fact]
    public void Discard_DoesNotRollBackMcpFields()
    {
        var control = new FakeMcpServerControl();
        var (vm, repo, settings) = MakeVm(mcpControl: control);

        // 写盘失败 ⇒ 内存 enabled=true,磁盘仍是 false
        repo.SaveException = new System.IO.IOException("settings.inf 被占用");
        vm.McpEnabled = true;

        Assert.True(vm.McpEnabled);
        Assert.True(settings.McpEnabled);
        Assert.False(repo.LastSavedMcpEnabled);   // 确实没写进磁盘

        // 点「放弃修改」⇒ 其它字段回滚到磁盘值,但 MCP 三字段必须保持内存值
        vm.DiscardCommand.Execute(null);

        Assert.True(vm.McpEnabled);
        Assert.True(settings.McpEnabled);
    }

    // ============================================================
    // 17. I-2 回归:「启用(还在跑)→ 立刻改端口」两条操作必须串行
    // ============================================================

    [Fact]
    public async Task EnableThenPortChange_SerializesOperations()
    {
        var gate = new TaskCompletionSource<bool>();
        var control = new GatedMcpServerControl(gate.Task);
        var (vm, repo, settings) = MakeVm(mcpControl: control);

        // 启用 —— 启动被闸门卡住(还在飞)
        vm.McpEnabled = true;
        // 立刻改端口
        vm.McpPort = 20003;

        // 🔴 启动没放行之前,换端口**不能**开始(两条操作不能重叠)
        Assert.True(control.StartInFlight);
        Assert.Equal(0, control.RestartCount);
        Assert.False(control.RestartOverlappedStart);

        // 放闸 —— 链尾(PendingMcpOperation 永远指向链尾)全部跑完
        gate.SetResult(true);
        await vm.PendingMcpOperation;

        Assert.False(control.RestartOverlappedStart);
        Assert.Equal(1, control.RestartCount);
        Assert.Equal(20003, control.LastRestartPort);
        Assert.True(vm.McpEnabled);
        Assert.True(settings.McpEnabled);
        // 磁盘上也必须是一致的
        Assert.True(repo.LastSavedMcpEnabled);
        Assert.Equal(20003, repo.LastSavedMcpPort);
    }

    // ============================================================
    // 18. I-3 回归:换端口失败 **且** 旧端口恢复也失败 ⇒ 开关必须被置 false
    // ============================================================

    [Fact]
    public async Task PortChangeFailureWithRestoreFailure_DisablesMcp()
    {
        var control = new FakeMcpServerControl
        {
            RestartException = new InvalidOperationException("新端口被占用"),
            // 旧端口也恢复失败 ⇒ 进程里一个 host 都不剩
            StopRunningOnRestartFailure = true,
        };
        var (vm, repo, settings) = MakeVm(mcpControl: control);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;
        Assert.True(control.IsRunning);

        vm.McpPort = 20004;
        await vm.PendingMcpOperation;

        // 🔴 服务实际已停 ⇒ 开关必须回滚为 false(否则界面显示「已启用」而端口是空的)
        Assert.False(vm.McpEnabled);
        Assert.False(settings.McpEnabled);
        Assert.False(repo.LastSavedMcpEnabled);
        // 端口也要回滚到旧端口
        Assert.Equal(17890, vm.McpPort);
        // 状态文案必须说清楚「已停止 / 请重新启用」
        Assert.Contains("已停止", vm.McpStatusText);
        Assert.Contains("请重新启用", vm.McpStatusText);
        Assert.Contains("回滚", vm.McpStatusText);
        Assert.Contains("20004", vm.McpStatusText);
    }

    // ============================================================
    // 19. M-1 回归:链上的操作体**绝不能**在串行链的锁里同步跑完
    // ============================================================

    [Fact]
    public async Task EnqueueOperations_DoNotRunBodyWhileHoldingChainLock()
    {
        var probe = new ChainLockProbe();
        var control = new ProbingMcpServerControl(probe);
        var (vm, _, _) = MakeVm(mcpControl: control);

        // 探针在「操作体跑到控制面」的那一刻检查:当前线程是否持有串行链的锁。
        // ⚠️ 用 Monitor.IsEntered(而不是靠时序)⇒ 断言是**确定性**的。
        probe.LockHeldProbe = () => Monitor.IsEntered(vm.McpChainLock);

        vm.McpEnabled = true;
        await vm.PendingMcpOperation;

        // 前置:操作体确实跑过了(否则下面的断言是空的)
        Assert.True(probe.BodyStarted);
        // 🔴 M-1:操作体启动的那一刻**不能**持有链锁
        //    (注释承诺「链上的操作体绝不能在锁里同步跑完」,实现必须兑现)
        Assert.False(probe.ChainLockHeldWhenBodyStarted);
    }

    // ============================================================
    // 20. M-2 回归:窄落盘遇到**重复键**时,必须与 InfParser 的 last-wins 对齐
    // ============================================================

    [Fact]
    public void SaveMcpFields_WithDuplicateKey_LastValueWins()
    {
        var infPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"mcp-dup-{Guid.NewGuid():N}.inf");
        try
        {
            // 用户手写出了两行 mcp_port(17890 与 20003)
            // ⇒ InfParser 是 last-wins(重复 key → 后出现覆盖前值)
            System.IO.File.WriteAllText(infPath, string.Join(
                System.Environment.NewLine,
                "# 手写的 settings.inf",
                "mcp_enabled = False",
                "mcp_port = 17890",
                "mcp_port = 20003",
                "mcp_token = oldtoken") + System.Environment.NewLine);

            var repo = new SettingsRepository(infPath);
            repo.SaveMcpFields(true, 30005, "newtoken");

            // 🔴 M-2:窄写后的磁盘内容与 InfParser 解析出来的值必须**必然一致**
            //    (修前:只改第一行 ⇒ last-wins 取到第二行的旧值 20003)
            var parsed = InfParser.ParseFile(infPath);
            Assert.Equal("30005", parsed["mcp_port"]);
            Assert.Equal("True", parsed["mcp_enabled"]);
            Assert.Equal("newtoken", parsed["mcp_token"]);
        }
        finally
        {
            if (System.IO.File.Exists(infPath)) System.IO.File.Delete(infPath);
        }
    }

    // ============================================================
    // 21. Minor-1 回归:窄落盘的「键切分规则」必须与 InfParser **逐字一致**
    // ============================================================

    [Fact]
    public void SaveMcpFields_WithColonBeforeEquals_ResultMatchesParserValue()
    {
        var infPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"mcp-colon-{Guid.NewGuid():N}.inf");
        try
        {
            // 用户手写出了「冒号在等号之前」的 mcp_port 行:
            //   第 1 行:mcp_port = 17890   → InfParser 切出 key = "mcp_port"
            //   第 2 行:mcp_port:20003=1    → InfParser 取**第一个**分隔符 ':' ⇒ key = "mcp_port",
            //                                  value = "20003=1";last-wins ⇒ 第 2 行赢
            // 🔴 修前:写侧优先找 '=' ⇒ 第 2 行被切成 key = "mcp_port:20003"(不命中)、
            //    只改第 1 行 ⇒ 窄写「报告成功」但解析结果仍是 "20003=1"(int.Parse 失败 ⇒ 端口回落默认)。
            System.IO.File.WriteAllText(infPath, string.Join(
                System.Environment.NewLine,
                "# 手写的 settings.inf(冒号写在等号前)",
                "mcp_enabled = False",
                "mcp_port = 17890",
                "mcp_port:20003=1",
                "mcp_token = oldtoken") + System.Environment.NewLine);

            var repo = new SettingsRepository(infPath);
            repo.SaveMcpFields(true, 30005, "newtoken");

            // 🔴 断言用 InfParser 读回(不是直接断言文件文本)——
            //    要验的正是「写侧与读侧对同一行的理解一致」。
            var parsed = InfParser.ParseFile(infPath);
            Assert.Equal("30005", parsed["mcp_port"]);
            Assert.Equal("True", parsed["mcp_enabled"]);
            Assert.Equal("newtoken", parsed["mcp_token"]);
        }
        finally
        {
            if (System.IO.File.Exists(infPath)) System.IO.File.Delete(infPath);
        }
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
    /// M-1 探针:记录「链上的操作体启动的那一刻,当前线程是否持有串行链的锁」。
    /// <para>用 <c>Monitor.IsEntered</c> 判断 ⇒ **确定性**,不靠时序碰运气。</para>
    /// </summary>
    private sealed class ChainLockProbe
    {
        /// <summary>操作体是否真的跑过了(用于排除「断言是空的」)。</summary>
        public bool BodyStarted { get; private set; }

        /// <summary>操作体启动的那一刻,当前线程是否持有串行链的锁。</summary>
        public bool ChainLockHeldWhenBodyStarted { get; private set; }

        /// <summary>由测试注入的「锁是否被持有」判定(需要 VM 才能拿到锁对象)。</summary>
        public Func<bool>? LockHeldProbe { get; set; }

        /// <summary>操作体跑到控制面时调用。</summary>
        public void RecordBodyStart()
        {
            BodyStarted = true;
            ChainLockHeldWhenBodyStarted = LockHeldProbe?.Invoke() ?? false;
        }
    }

    /// <summary>
    /// M-1 用的控制面替身:在 <see cref="StartAsync"/>(操作体里第一个可观测点)
    /// 上报「此刻有没有持链锁」。
    /// </summary>
    private sealed class ProbingMcpServerControl : IMcpServerControl
    {
        private readonly ChainLockProbe _probe;

        public ProbingMcpServerControl(ChainLockProbe probe) => _probe = probe;

        public bool IsRunning { get; private set; }

        public string BaseUrl { get; private set; } = "";

        public Task StartAsync(CancellationToken ct = default)
        {
            _probe.RecordBodyStart();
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
            IsRunning = true;
            BaseUrl = $"http://127.0.0.1:{port}/mcp";
            return Task.CompletedTask;
        }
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

        /// <summary>
        /// 🔴 I-3 用:换端口失败时**旧端口也恢复失败** ⇒ 进程里一个 host 都不剩
        /// (IsRunning 变 false)。默认 false = 旧端口恢复成功(服务还在跑)。
        /// </summary>
        public bool StopRunningOnRestartFailure { get; init; }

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
            if (RestartException is not null)
            {
                // 恢复旧端口也失败 ⇒ 没有任何 host 在跑 ⇒ IsRunning 必须变 false,
                // VM 侧靠这个信号把开关也回滚掉(I-3)。
                if (StopRunningOnRestartFailure) IsRunning = false;
                throw RestartException;
            }
            IsRunning = true;
            BaseUrl = $"http://127.0.0.1:{port}/mcp";
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 🔴 I-2 回归用的「闸门」替身:<see cref="StartAsync"/> 会被 gate 卡住 ⇒
    /// 用来验证「启用(还在跑)→ 立刻改端口」两条操作**不会重叠**。
    /// <para><see cref="RestartOverlappedStart"/> 记录「换端口时启动还没结束」——
    /// 修好串行链之后它必须是 false。</para>
    /// </summary>
    private sealed class GatedMcpServerControl : IMcpServerControl
    {
        private readonly Task _gate;

        public GatedMcpServerControl(Task gate) => _gate = gate;

        public int StartCount { get; private set; }
        public int RestartCount { get; private set; }
        public int LastRestartPort { get; private set; }
        public bool StartInFlight { get; private set; }
        public bool RestartOverlappedStart { get; private set; }

        public bool IsRunning { get; private set; }

        public string BaseUrl { get; private set; } = "";

        public async Task StartAsync(CancellationToken ct = default)
        {
            StartCount++;
            StartInFlight = true;
            try
            {
                await _gate;
            }
            finally
            {
                StartInFlight = false;
            }
            IsRunning = true;
            BaseUrl = "http://127.0.0.1:17890/mcp";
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
            RestartOverlappedStart = StartInFlight;
            IsRunning = true;
            BaseUrl = $"http://127.0.0.1:{port}/mcp";
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 只记录 <c>Save</c> 的假仓库(<see cref="SettingsRepository.Save"/> 是 virtual ⇒ 可覆写)。
    /// ⚠️ 断言用<b>快照</b>(<c>LastSavedMcpEnabled</c> / <c>LastSavedMcpPort</c>)而不是
    /// 保留 settings 引用 —— 因为 VM 改的是同一个 Settings 实例,留引用会「看着对其实没验到落盘」。
    ///
    /// <para>🔴 v1.0.0.x (2026-11-03) T11 fix I-1:新增 <see cref="SaveMcpFields"/> 覆写 ——
    /// 窄落盘方法必须声明成 <c>virtual</c>,否则这里覆写不掉,VM 会真的去写磁盘,
    /// 既有用例的 SaveCount / LastSavedMcpEnabled / SaveException 断言会**全部失效**。
    /// 本覆写与 <see cref="Save"/> 语义保持一致(同样计数、同样记快照、同样抛注入的异常),
    /// 另加 <see cref="McpFieldSaveCount"/> 专门统计窄落盘次数。</para>
    /// </summary>
    private sealed class FakeSettingsRepository : SettingsRepository
    {
        public int SaveCount { get; private set; }
        public bool LastSavedMcpEnabled { get; private set; }
        public int LastSavedMcpPort { get; private set; }
        public string LastSavedMcpToken { get; private set; } = "";

        /// <summary>窄落盘(<see cref="SaveMcpFields"/>)被调用的次数。</summary>
        public int McpFieldSaveCount { get; private set; }

        /// <summary>注入的写盘异常(用来验证写盘失败会被显示出来)。</summary>
        public Exception? SaveException { get; set; }

        private readonly Settings _stored = new();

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
            LastSavedMcpToken = s.McpToken;
            // 🔴 存**快照**而不是引用 —— 真实仓库的 Load 是从磁盘重新读的,
            //    若这里存引用,「放弃修改」的 CopyInto 会变成自我拷贝 ⇒ 测不出任何东西。
            Settings.CopyInto(_stored, s);
        }

        /// <summary>
        /// 🔴 窄落盘的 fake 覆写 —— 必须与 <see cref="Save"/> 语义一致:
        /// 计数、记快照、抛注入的异常(写盘失败对窄路径同样生效)。
        /// </summary>
        public override void SaveMcpFields(bool enabled, int port, string token)
        {
            SaveCount++;
            McpFieldSaveCount++;
            if (SaveException is not null) throw SaveException;
            LastSavedMcpEnabled = enabled;
            LastSavedMcpPort = port;
            LastSavedMcpToken = token;
            _stored.McpEnabled = enabled;
            _stored.McpPort = port;
            _stored.McpToken = token;
        }
    }
}

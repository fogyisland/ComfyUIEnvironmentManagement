using System;
using System.Collections.Generic;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T3:<see cref="McpErrorMapper"/> 契约测试。
///
/// <para><b>这份测试锁的是「错误契约」本身</b>,不是某个实现的内部细节:
/// T4-T10 的每个 tool 调业务服务失败时都要经过 <c>Map</c> 把异常翻译成
/// AI 能读懂的稳定错误码 + 可读 message。所以:</para>
///
/// <para>1. <b>Code 必须稳定</b> —— AI 会拿它决定下一步(换端口 / 换模板 / 重试 /
/// 找用户要确认)。改一个字符串就是改 AI 的行为。</para>
///
/// <para>2. <b>Message 绝不能泄漏 stack trace 或异常类型名</b> —— 那是内部实现细节,
/// 还会帮攻击者定位代码。两条 <c>DoesNotContain</c> 断言是回归网,不许删。</para>
///
/// <para>3. <b>真实存在的异常类才有映射</b> —— 仓库里只有 7 个 Exception 子类,
/// <c>GitOperationException</c> / <c>RequirementsInstallException</c> 并不存在
/// (ledger Ruling 5:不为凑错误码造异常类)。</para>
/// </summary>
public sealed class McpErrorMapperTests
{
    /// <summary>未分类异常 → INTERNAL,且不泄漏堆栈与类型名。</summary>
    [Fact]
    public void Map_UnknownException_ReturnsInternal_WithoutStackTrace()
    {
        var ex = new InvalidOperationException("boom");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.Internal, err.Code);
        Assert.DoesNotContain("at ", err.Message);   // 不泄漏 stack
        Assert.DoesNotContain(nameof(InvalidOperationException), err.Message);
    }

    /// <summary>创建环境失败 → ENV_CREATE_FAILED,message 保留可读原因。</summary>
    [Fact]
    public void Map_CreateEnvException_ReturnsEnvCreateFailed_WithCode()
    {
        var ex = new EnvCreatorService.CreateEnvException("NO_TEMPLATE", "没有可用模板");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.EnvCreateFailed, err.Code);
        Assert.Contains("没有可用模板", err.Message);
    }

    /// <summary>端口被占用 → PORT_IN_USE(AI 的下一步是「换端口重试」)。</summary>
    [Fact]
    public void Map_ServiceLaunchException_ReturnsPortInUse()
    {
        var ex = new ServiceLaunchException("端口 8188 被占用");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.PortInUse, err.Code);
    }

    /// <summary>
    /// 🔴 v1.0.0.x (2026-11-03)最终评审 M-3:<b>结构化标记 ⇒ 不依赖文案也能判端口冲突</b>。
    ///
    /// <para><b>为什么这条测试是 M-3 的全部价值所在</b>:旧的判定靠消息里有没有
    /// 「被占用」三个字 ⇒ 只要有人把那句生产文案本地化 / 改写,端口冲突就会
    /// 被误报成 <c>SERVICE_LAUNCH_FAILED</c> ⇒ AI 不再提示换端口 ⇒ 用同一个坏端口
    /// 反复重试。⇒ 本测试的消息里<b>刻意没有</b>「被占用」三个字 ——
    /// 它证明判定已经**不依赖文案**了。</para>
    /// </summary>
    [Fact]
    public void Map_ServiceLaunchException_PortConflictFlag_WorksWithoutTheChineseMarker()
    {
        // ⚠️ 消息里**故意不含**「被占用」三个字 —— 这正是本测试的意义。
        var ex = new ServiceLaunchException("启动 env 失败:端口 8188 不可用", 8188);
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.PortInUse, err.Code);
        Assert.Equal(8188, ex.Port);
        Assert.True(ex.IsPortConflict);
    }

    /// <summary>
    /// 🔴 M-3 的**向后兼容护栏**:没有标记位的旧式异常,行为**必须**与改动前完全一致
    /// (含「被占用」⇒ 端口冲突;不含 ⇒ 笼统启动失败)。
    /// </summary>
    [Fact]
    public void Map_ServiceLaunchException_LegacyExceptionWithoutFlag_KeepsItsPreviousBehavior()
    {
        // 旧式 + 含标记词 ⇒ 端口冲突(兜底路径)。
        var withMarker = McpErrorMapper.Map(new ServiceLaunchException("端口 8188 被占用"));
        Assert.Equal(McpErrorMapper.PortInUse, withMarker.Code);

        // 旧式 + 不含标记词 ⇒ 笼统启动失败。
        var withoutMarker = McpErrorMapper.Map(new ServiceLaunchException("进程提前退出"));
        Assert.Equal(McpErrorMapper.ServiceLaunchFailed, withoutMarker.Code);
    }

    /// <summary>
    /// 🔴 M-3:非端口冲突的启动失败**不许**被误判成端口冲突
    /// (否则 AI 会去换端口 —— 而问题根本不在这)。
    /// </summary>
    [Fact]
    public void Map_ServiceLaunchException_NonPortConflict_StaysServiceLaunchFailed()
    {
        var ex = new ServiceLaunchException("无法启动 python 进程: 找不到文件");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.ServiceLaunchFailed, err.Code);
        Assert.False(ex.IsPortConflict);
    }

    /// <summary>
    /// 粗粒度码留在 Code,细粒度原因码放 Detail["cause_code"] —— 两边信息都不丢。
    /// </summary>
    [Fact]
    public void Map_CreateEnvException_PutsCauseCodeInDetail()
    {
        var ex = new EnvCreatorService.CreateEnvException("ENV_NAME_INVALID", "环境名非法");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.EnvCreateFailed, err.Code);
        Assert.NotNull(err.Detail);
        Assert.Equal("ENV_NAME_INVALID", err.Detail!["cause_code"]);
    }

    /// <summary>删除环境失败 → ENV_DELETE_FAILED(带 cause_code)。</summary>
    [Fact]
    public void Map_DeleteException_ReturnsEnvDeleteFailed_WithCauseCode()
    {
        var ex = new EnvDeleterService.DeleteException("ENV_BUSY", "环境正在运行");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.EnvDeleteFailed, err.Code);
        Assert.Contains("环境正在运行", err.Message);
        Assert.NotNull(err.Detail);
        Assert.Equal("ENV_BUSY", err.Detail!["cause_code"]);
    }

    /// <summary>venv 创建失败也是「创建环境」链路 → ENV_CREATE_FAILED。</summary>
    [Fact]
    public void Map_VenvCreationException_ReturnsEnvCreateFailed()
    {
        var ex = new VenvCreator.VenvCreationException("venv 创建失败", 1, "no such module");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.EnvCreateFailed, err.Code);
        Assert.Contains("venv 创建失败", err.Message);
    }

    /// <summary>仓库不存在 → NODE_NOT_FOUND,并把 owner/repo 放 Detail。</summary>
    [Fact]
    public void Map_RepoNotFoundException_ReturnsNodeNotFound_WithOwnerAndRepo()
    {
        var ex = new NodeRepoQueryService.RepoNotFoundException("acme", "widgets");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.NodeNotFound, err.Code);
        Assert.NotNull(err.Detail);
        Assert.Equal("acme", err.Detail!["owner"]);
        Assert.Equal("widgets", err.Detail!["repo"]);
    }

    /// <summary>GitHub API 限流 → RATE_LIMITED(AI 的下一步是「等一会再试」)。</summary>
    [Fact]
    public void Map_RateLimitException_ReturnsRateLimited()
    {
        var ex = new RateLimitException();
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.RateLimited, err.Code);
        Assert.DoesNotContain("at ", err.Message);
    }

    /// <summary>
    /// 🔴 关键回归:<see cref="ServiceLaunchException"/> 有 4 个语义不同的抛出点,
    /// 只有「端口被占用」才配 PORT_IN_USE。其余三种(起不来 python / Start 返回 null /
    /// 进程提前退出)若错报 PORT_IN_USE,AI 会反复换端口重试 —— 错误的行动建议比没码更糟。
    /// </summary>
    [Theory]
    [InlineData("无法启动 python 进程: 找不到文件")]
    [InlineData("Process.Start 返回 null(env 'demo')")]
    [InlineData("ComfyUI 进程提前退出(exit code 1),查看日志: C:\\logs\\a.log")]
    public void Map_ServiceLaunchException_NonPortMessages_ReturnServiceLaunchFailed(string message)
    {
        var ex = new ServiceLaunchException(message);
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.ServiceLaunchFailed, err.Code);
        Assert.Equal(message, err.Message);
    }

    /// <summary>生产文案是「已被占用」,plan 测试文案是「被占用」—— 两者都要命中 PORT_IN_USE。</summary>
    [Theory]
    [InlineData("端口 8188 已被占用,无法启动 env 'demo'")]
    [InlineData("端口 8188 被占用")]
    public void Map_ServiceLaunchException_PortConflictMessages_ReturnPortInUse(string message)
    {
        var ex = new ServiceLaunchException(message);
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.PortInUse, err.Code);
    }

    /// <summary>junction 创建失败 → INTERNAL(不影响 ComfyUI 主进程可用性)。</summary>
    [Fact]
    public void Map_JunctionCreationException_ReturnsInternal_WithoutStackTrace()
    {
        var ex = new JunctionLinker.JunctionCreationException("junction 创建失败", 2, "access denied");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.Internal, err.Code);
        Assert.DoesNotContain("at ", err.Message);
        Assert.DoesNotContain(nameof(JunctionLinker.JunctionCreationException), err.Message);
    }

    /// <summary>confirm 相关异常用自己的 Code(Task 8 的 McpConfirmStore 抛)。</summary>
    [Fact]
    public void Map_McpConfirmException_UsesExceptionOwnCode()
    {
        var ex = new McpConfirmException(McpErrorMapper.ConfirmRequired, "该操作需要确认");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.ConfirmRequired, err.Code);
        Assert.Contains("该操作需要确认", err.Message);
    }

    /// <summary>
    /// tool 主动抛出的领域错误保留自己的 Code —— Task 5 的 <c>env_get</c> /
    /// <c>node_list</c> 靠它区分「环境不存在」与「节点不存在」
    /// (<c>KeyNotFoundException</c> 分不清,故不走那条路)。
    /// </summary>
    [Fact]
    public void Map_ToolException_PreservesDomainCode()
    {
        var ex = new McpToolException(McpErrorMapper.EnvNotFound, "环境 abc 不存在");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.EnvNotFound, err.Code);
        Assert.Contains("环境 abc 不存在", err.Message);
    }

    /// <summary>INTERNAL 的 Detail 带异常类型名 —— 便于排障,但不进 Message。</summary>
    [Fact]
    public void Map_InternalError_DetailCarriesExceptionTypeName()
    {
        var ex = new InvalidOperationException("boom");
        var err = McpErrorMapper.Map(ex);

        Assert.NotNull(err.Detail);
        Assert.Equal(nameof(InvalidOperationException), err.Detail!["exception"]);
    }

    /// <summary>没有附加信息时 Detail 保持 null —— 不造空字典。</summary>
    [Fact]
    public void Map_WithoutExtraInfo_LeavesDetailNull()
    {
        var ex = new RateLimitException();
        var err = McpErrorMapper.Map(ex);

        Assert.Null(err.Detail);
    }

    /// <summary>null 是调用方的编程错误,不该被静默吞掉。</summary>
    [Fact]
    public void Map_NullException_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => McpErrorMapper.Map(null!));
    }

    /// <summary>McpError.ToString() 契约 —— 「CODE: message」,不含堆栈。</summary>
    [Fact]
    public void McpError_ToString_UsesCodeAndMessage()
    {
        var err = new McpError(McpErrorMapper.EnvNotFound, "环境不存在");

        Assert.Equal("ENV_NOT_FOUND: 环境不存在", err.ToString());
        Assert.DoesNotContain("at ", err.ToString(), StringComparison.Ordinal);
    }

    // ────────────────────────────────────────────────────────────────────
    // fix round 1(Ruling B):INVALID_ARGUMENT
    // ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 参数不合法 → <c>INVALID_ARGUMENT</c>,并把参数名放 <c>Detail["parameter"]</c>。
    ///
    /// <para><b>为什么要有这个码</b>:参数校验失败原本落进兜底分支 ⇒ 错误码是
    /// <c>INTERNAL</c> ⇒ AI 读成「里面坏了,稍后重试」⇒ <b>会拿同一个错参数反复重试</b>。
    /// 错误的行动建议比没码更糟。</para>
    /// </summary>
    [Fact]
    public void Map_ArgumentException_ReturnsInvalidArgument_WithParameterName()
    {
        var ex = new ArgumentException("名字不能为空", "name");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.InvalidArgument, err.Code);
        Assert.Contains("名字不能为空", err.Message);
        Assert.NotNull(err.Detail);
        Assert.Equal("name", err.Detail!["parameter"]);
    }

    /// <summary>
    /// <see cref="ArgumentOutOfRangeException"/> 是 <see cref="ArgumentException"/> 的派生类 ——
    /// 一个 case 覆盖两者,错误码必须一致。
    /// </summary>
    [Fact]
    public void Map_ArgumentOutOfRangeException_ReturnsInvalidArgument()
    {
        var ex = new ArgumentOutOfRangeException("port", 70000, "端口超范围");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.InvalidArgument, err.Code);
        Assert.NotNull(err.Detail);
        Assert.Equal("port", err.Detail!["parameter"]);
    }

    /// <summary>参数名缺失时 Detail 保持 null —— 不造空字典、不编造参数名。</summary>
    [Fact]
    public void Map_ArgumentException_WithoutParamName_LeavesDetailNull()
    {
        var ex = new ArgumentException("参数不合法");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.InvalidArgument, err.Code);
        Assert.Null(err.Detail);
    }

    /// <summary>INVALID_ARGUMENT 的 message 同样不许泄漏类型名 / 堆栈。</summary>
    [Fact]
    public void Map_ArgumentException_DoesNotLeakTypeName()
    {
        var ex = new ArgumentException("参数不合法", "port");
        var err = McpErrorMapper.Map(ex);

        Assert.DoesNotContain("at ", err.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(ArgumentException), err.Message, StringComparison.Ordinal);
    }

    // ────────────────────────────────────────────────────────────────────
    // fix round 1 / T3-F1:null message 不泄漏内部类型全名
    // ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 🔴 回归:<see cref="McpToolException"/> 以 <c>null</c> message 构造时,
    /// <see cref="Exception.Message"/> 的框架默认实现会返回
    /// <c>"Exception of type 'ComfyUI.Manager.Mcp.McpToolException' was thrown."</c> ——
    /// <b>带内部类型全名</b>,会随错误 envelope 一起交给 AI。
    /// 现在构造点就拦掉。</summary>
    [Fact]
    public void McpToolException_RejectsNullOrBlankMessage()
    {
        Assert.Throws<ArgumentException>(() => new McpToolException(McpErrorMapper.EnvNotFound, null!));
        Assert.Throws<ArgumentException>(() => new McpToolException(McpErrorMapper.EnvNotFound, "   "));
        Assert.Throws<ArgumentException>(() => new McpToolException(McpErrorMapper.EnvNotFound, string.Empty));
    }

    /// <summary>错误码同样不能为空 —— 否则 AI 拿不到可判定的分支依据。</summary>
    [Fact]
    public void McpToolException_RejectsEmptyCode()
    {
        Assert.Throws<ArgumentException>(() => new McpToolException("  ", "有消息"));
    }

    /// <summary>
    /// 🔴 回归:即便有异常<b>绕过</b>构造点校验(比如从别处反序列化出来),
    /// <see cref="McpErrorMapper.Map"/> 的兜底也必须把「含类型全名」的框架默认文案
    /// 换成通用安全文案 —— Message 绝不含内部类型全名。</summary>
    [Fact]
    public void Map_ExceptionWithNullMessage_DoesNotLeakInternalTypeFullName()
    {
        // 用 base(message) 构造出一个 message 为 null 的异常 —— 框架默认实现会补全名。
        var ex = new ExceptionWithNullMessage();
        var err = McpErrorMapper.Map(ex);

        Assert.DoesNotContain(typeof(ExceptionWithNullMessage).FullName!, err.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("was thrown", err.Message, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(err.Message));
    }

    /// <summary>框架默认文案分支的兜底 —— Message 是一条通用安全文案,不含堆栈。</summary>
    [Fact]
    public void Map_ExceptionWithNullMessage_UsesGenericFallbackMessage()
    {
        var ex = new ExceptionWithNullMessage();
        var err = McpErrorMapper.Map(ex);

        Assert.DoesNotContain("at ", err.Message, StringComparison.Ordinal);
        Assert.Equal("操作失败(原因未提供详细信息)", err.Message);
    }

    /// <summary>
    /// 契约稳定性:plan 的 Produces 里列出的常量一个都不能少、值都不能变,
    /// 且 T3 新增的常量也必须存在 —— T4-T10 的 tool 与 AI 客户端都按这些字符串判断。
    /// </summary>
    [Fact]
    public void ErrorCodes_MatchStableContractValues()
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(McpErrorMapper.EnvNotFound)] = "ENV_NOT_FOUND",
            [nameof(McpErrorMapper.NodeNotFound)] = "NODE_NOT_FOUND",
            [nameof(McpErrorMapper.EnvCreateFailed)] = "ENV_CREATE_FAILED",
            [nameof(McpErrorMapper.EnvDeleteFailed)] = "ENV_DELETE_FAILED",
            [nameof(McpErrorMapper.PortInUse)] = "PORT_IN_USE",
            [nameof(McpErrorMapper.ServiceLaunchFailed)] = "SERVICE_LAUNCH_FAILED",
            [nameof(McpErrorMapper.GitFailed)] = "GIT_FAILED",
            [nameof(McpErrorMapper.PipFailed)] = "PIP_FAILED",
            [nameof(McpErrorMapper.RateLimited)] = "RATE_LIMITED",
            [nameof(McpErrorMapper.ConfirmRequired)] = "CONFIRM_REQUIRED",
            [nameof(McpErrorMapper.ConfirmInvalid)] = "CONFIRM_INVALID",
            [nameof(McpErrorMapper.InvalidArgument)] = "INVALID_ARGUMENT",
            [nameof(McpErrorMapper.Internal)] = "INTERNAL",
        };

        foreach (var (name, value) in expected)
        {
            var actual = typeof(McpErrorMapper)
                .GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                ?.GetRawConstantValue() as string;

            Assert.Equal(value, actual);
        }
    }
}

/// <summary>
/// fix round 1 / T3-F1 的测试夹具:一个 <b>message 为 null</b> 的异常。
///
/// <para>C# 的 <see cref="Exception"/> 在 message 为 null 时,
/// <see cref="Exception.Message"/> 返回框架默认文案
/// <c>"Exception of type '&lt;类型全名&gt;' was thrown."</c> —— 里面带内部类型全名。
/// 这是「自定义异常忘传 message」时最常见的泄漏路径,必须有专门的夹具能构造出它。</para>
/// </summary>
public sealed class ExceptionWithNullMessage : Exception
{
    /// <summary>以 null message 构造 —— 框架会自动补上带类型全名的默认文案。</summary>
    public ExceptionWithNullMessage() : base(null!)
    {
    }
}

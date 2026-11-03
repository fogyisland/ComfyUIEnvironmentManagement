using System;
using System.Collections.Generic;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01):MCP 结构化错误。
///
/// <para><b>形状</b>:<c>Code</c>(稳定的机器可读错误码)+ <c>Message</c>(人类可读的一句话原因)
/// + <c>Detail</c>(可选的结构化附加信息)。</para>
///
/// <para><b>铁律</b>:<c>Message</c> **只能**来自 <c>ex.Message</c>。
/// 绝不拼 <c>ex.StackTrace</c>、绝不用 <c>ex.ToString()</c>(后者会带上类型名 +
/// 堆栈 + inner exception)—— 堆栈是内部实现细节,还会帮攻击者定位代码。</para>
/// </summary>
public sealed record McpError(string Code, string Message, IReadOnlyDictionary<string, string>? Detail = null)
{
    /// <summary>「CODE: message」—— 不含堆栈、不含类型名。</summary>
    public override string ToString() => $"{Code}: {Message}";
}

/// <summary>
/// v1.0.0.x (2026-11-01):异常 → MCP 结构化错误映射。
///
/// <para>三条原则:</para>
/// <list type="number">
/// <item><b>永远不泄漏 stack trace</b> —— 那是内部实现细节,还会帮攻击者定位代码;</item>
/// <item><b>已知异常类型映射到稳定错误码</b> —— AI 能据此决定下一步
/// (换端口 / 换模板 / 等待限流恢复 / 找用户要确认);</item>
/// <item><b>未分类异常一律 INTERNAL</b> —— 只带原始 message(不含类型名与堆栈)。</item>
/// </list>
///
/// <para><b>映射表只覆盖仓库里真实存在的异常类</b>(ledger Ruling 5:不为凑错误码造异常类)。
/// plan 里点名的 <c>GitOperationException</c> / <c>RequirementsInstallException</c> 在本仓库
/// 并不存在,因此没有对应分支 —— <c>GIT_FAILED</c> / <c>PIP_FAILED</c> 两个常量保留为
/// 契约的一部分(供 T4-T10 的 tool 主动抛 <see cref="McpToolException"/> 使用),
/// 但不会由本映射器自动产生。</para>
/// </summary>
public static class McpErrorMapper
{
    /// <summary>环境不存在(T5 的 <c>env_get</c> 用)。</summary>
    public const string EnvNotFound = "ENV_NOT_FOUND";

    /// <summary>节点不存在(T5 的 <c>node_list</c> 用)。</summary>
    public const string NodeNotFound = "NODE_NOT_FOUND";

    /// <summary>创建环境失败(建 venv / 模板缺失 / 名字非法等)。</summary>
    public const string EnvCreateFailed = "ENV_CREATE_FAILED";

    /// <summary>删除环境失败。</summary>
    public const string EnvDeleteFailed = "ENV_DELETE_FAILED";

    /// <summary>端口被占用 —— AI 的合理下一步是「换端口重试」。</summary>
    public const string PortInUse = "PORT_IN_USE";

    /// <summary>启动服务失败(非端口原因)—— AI 的下一步不是「换端口」。</summary>
    public const string ServiceLaunchFailed = "SERVICE_LAUNCH_FAILED";

    /// <summary>Git 操作失败(供 tool 主动抛出)。</summary>
    public const string GitFailed = "GIT_FAILED";

    /// <summary>依赖安装失败(供 tool 主动抛出)。</summary>
    public const string PipFailed = "PIP_FAILED";

    /// <summary>GitHub API 限流 —— AI 的合理下一步是「等一会儿再试」。</summary>
    public const string RateLimited = "RATE_LIMITED";

    /// <summary>该操作需要用户确认(两步走护栏)。</summary>
    public const string ConfirmRequired = "CONFIRM_REQUIRED";

    /// <summary>确认 token 无效 / 过期 / 已消费。</summary>
    public const string ConfirmInvalid = "CONFIRM_INVALID";

    /// <summary>
    /// v1.0.0.x (2026-11-01) fix round 1(Ruling B):<b>调用方参数不合法</b>。
    ///
    /// <para><b>为什么单独一个码</b>:参数校验失败原本落进兜底分支 ⇒ 错误码是
    /// <see cref="Internal"/> ⇒ AI 读成「里面坏了,稍后重试」⇒ <b>会拿同一个错参数
    /// 反复重试</b>(错误的行动建议比没码更糟)。这个码让 AI 明确知道「是你调错了,
    /// 改参数再来」,与「内部错误,稍后重试」区分开。</para>
    ///
    /// <para>由 <see cref="ArgumentException"/>(含其派生类
    /// <see cref="ArgumentOutOfRangeException"/> / <see cref="ArgumentNullException"/>)
    /// 自动产生 —— tool 的参数校验统一抛这一族异常。</para>
    /// </summary>
    public const string InvalidArgument = "INVALID_ARGUMENT";

    /// <summary>未分类的内部错误。</summary>
    public const string Internal = "INTERNAL";

    /// <summary>
    /// 把业务异常翻译成 MCP 结构化错误。
    /// </summary>
    /// <param name="ex">业务层抛出的异常。</param>
    /// <returns>结构化错误;<c>Message</c> 绝不含堆栈或异常类型名。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="ex"/> 为 null。</exception>
    public static McpError Map(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        // 一律走安全文本 —— 异常以 null message 构造时,Exception.Message 的框架默认实现
        // 会返回 "Exception of type '全名' was thrown."(带内部类型全名),必须拦掉。
        var message = SafeMessage(ex);

        return ex switch
        {
            // 细粒度原因码(如 ENV_NAME_INVALID / TEMPLATE_CONFIG_MISSING)放 Detail,
            // 粗粒度的 ENV_CREATE_FAILED 留在 Code —— 两边信息都不丢。
            EnvCreatorService.CreateEnvException createEnv =>
                new McpError(EnvCreateFailed, message, Detail("cause_code", CauseCode(createEnv.Code))),

            EnvDeleterService.DeleteException delete =>
                new McpError(EnvDeleteFailed, message, Detail("cause_code", CauseCode(delete.Code))),

            // venv 是「创建环境」链路的一环,失败码与创建环境一致。
            VenvCreator.VenvCreationException =>
                new McpError(EnvCreateFailed, message),

            NodeRepoQueryService.RepoNotFoundException repoNotFound =>
                new McpError(
                    NodeNotFound,
                    message,
                    Detail(("owner", repoNotFound.Owner), ("repo", repoNotFound.Repo))),

            RateLimitException =>
                new McpError(RateLimited, message),

            // 🔴 ServiceLaunchException 在 ProcessLauncher 里有 4 个抛出点,语义各不相同:
            //    L181 端口被占用 / L278 无法启动 python 进程 / L284 Process.Start 返回 null /
            //    L762 进程提前退出。只有 1/4 是端口问题 —— 其余三种若错报 PORT_IN_USE,
            //    AI 会反复换端口重试(错误的行动建议比不给错误码更糟),故单列 SERVICE_LAUNCH_FAILED。
            ServiceLaunchException serviceLaunch =>
                MapServiceLaunch(serviceLaunch, message),

            // junction 创建失败不影响 ComfyUI 主进程可用性(ProcessLauncher 内部只记 INFO 日志),
            // 归 INTERNAL。
            // 注:research 建议 Detail 带 stderr,但 JunctionCreationException 只把 stderr
            // 拼进了 Message(构造签名是 (message, exitCode, stderr),没有独立属性可读),
            // 所以这里退而用统一的 exception 类型名,不为拿 stderr 去解析 Message 字符串。
            JunctionLinker.JunctionCreationException =>
                new McpError(Internal, message, Detail("exception", nameof(JunctionLinker.JunctionCreationException))),

            // tool 主动抛出的领域错误(含 McpConfirmException —— 它是本类的子类)。
            McpToolException tool =>
                new McpError(tool.Code, message),

            // 🔴 fix round 1(Ruling B):参数不合法 → INVALID_ARGUMENT。
            //    必须放在 `_` 兜底分支**之前** —— C# switch 表达式按书写顺序匹配。
            //    ArgumentOutOfRangeException / ArgumentNullException 都是
            //    ArgumentException 的派生类,一个 case 覆盖三者。
            //    Detail 带参数名(ParamName)⇒ AI 知道该改哪个参数。
            ArgumentException argument =>
                new McpError(
                    InvalidArgument,
                    message,
                    string.IsNullOrWhiteSpace(argument.ParamName)
                        ? null
                        : Detail("parameter", argument.ParamName)),

            // 未分类:只给 INTERNAL + 原始 message。类型名放 Detail(结构化字段),
            // 绝不放 Message —— Message 是 AI 看得见的文本,类型名等于泄漏内部结构。
            _ => new McpError(Internal, message, Detail("exception", ex.GetType().Name)),
        };
    }

    /// <summary>
    /// 取一条<b>可以安全交给 AI</b>的异常消息。
    ///
    /// <para><b>为什么要专门一层</b>(fix round 1 / T3-F1):自定义异常以 <c>null</c> message
    /// 构造时,<see cref="Exception.Message"/> 的<b>框架默认实现</b>返回
    /// <c>"Exception of type 'ComfyUI.Manager.Mcp.McpToolException' was thrown."</c> ——
    /// <b>带内部类型全名</b>,直接违反「Message 绝不含异常类型名」铁律。
    /// 仓库自有的 <c>CreateEnvException</c> / <c>DeleteException</c> 传 null message
    /// 同样命中。</para>
    ///
    /// <para><b>兜底顺序</b>:① 空白 / null ⇒ 通用安全文案;② 消息里含本异常的类型全名
    /// (框架默认文案)⇒ 同样换成通用安全文案;③ 其余 ⇒ 原样返回。</para>
    /// </summary>
    private static string SafeMessage(Exception ex)
    {
        var message = ex.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            return DefaultFailureMessage;
        }

        // 框架在 message 为 null 时生成的默认文案含类型全名 —— 认出来并替换掉。
        var typeFullName = ex.GetType().FullName;
        if (!string.IsNullOrEmpty(typeFullName)
            && message.Contains(typeFullName, StringComparison.Ordinal))
        {
            return DefaultFailureMessage;
        }

        return message;
    }

    /// <summary>
    /// 异常没有可用消息时的通用文案。
    /// <para>刻意<b>不含</b>异常类型名、不含堆栈 —— AI 只需要知道「失败了」,
    /// 排障信息走 <c>Detail</c> 与应用日志。</para>
    /// </summary>
    private const string DefaultFailureMessage = "操作失败(原因未提供详细信息)";

    /// <summary>
    /// <see cref="ServiceLaunchException"/> 的四义分流:端口冲突 vs 其它启动失败。
    ///
    /// <para>🔴 v1.0.0.x (2026-11-03)最终评审 M-3:<b>优先用结构化标记判定</b>。
    /// 异常现在携带 <c>IsPortConflict</c>(见
    /// <c>Infrastructure/ServiceLaunchException.cs</c>),端口冲突的抛出点
    /// (<c>ProcessLauncher.cs:181</c>)会显式标注 ⇒ <b>不再依赖生产文案</b>。</para>
    ///
    /// <para><b>⚠️ 为什么保留文案匹配作为兜底</b>:判定必须对
    /// <b>所有</b> <see cref="ServiceLaunchException"/> 实例保持向后兼容 ——
    /// 第三方 / 测试代码可以用旧的构造方式抛,它们没有标记位。
    /// ⇒ 规则:<b>标记位为 true ⇒ 端口冲突</b>(确定);
    /// <b>标记位缺失 ⇒ 回退到旧的文案匹配</b>(兼容既有行为,行为不变)。
    /// 这样本次改动是<b>纯粹的加固</b>:对既有实例的行为逐字节相同,
    /// 只是让「确定的」那部分不再依赖文案。</para>
    ///
    /// <para><b>剩下的残余风险</b>:旧的兜底路径仍是文案依赖。
    /// 但生产代码里**唯一**的端口冲突抛出点已经改用结构化标记 ⇒
    /// 兜底路径实际上只在第三方 / 测试抛出的旧式异常上生效 ——
    /// 那条路上文案本来就是调用方自己写的,耦合由调用方自己负责。</para>
    /// </summary>
    private static McpError MapServiceLaunch(ServiceLaunchException ex, string safeMessage)
    {
        const string portConflictMarker = "被占用";

        // 🔴 结构化判定优先(新代码的端口冲突抛出点都走这条)。
        var isPortConflict = ex.IsPortConflict
            || safeMessage.Contains(portConflictMarker, StringComparison.Ordinal);
        var code = isPortConflict ? PortInUse : ServiceLaunchFailed;

        return new McpError(code, safeMessage, Detail("exception", nameof(ServiceLaunchException)));
    }

    /// <summary>
    /// 归一化异常自带的细粒度原因码。
    /// <c>CreateEnvException.Code</c> / <c>DeleteException.Code</c> 的类型是
    /// <c>string</c>(非 nullable),但生产代码理论上可以传 null/空串 —— 归一化成
    /// <c>UNKNOWN</c>,避免 Detail 里出现空值让 AI 误判「原因码缺失」。
    /// </summary>
    private static string CauseCode(string? code) =>
        string.IsNullOrWhiteSpace(code) ? "UNKNOWN" : code;

    /// <summary>构造 Detail 字典(键按序数比较,避免大小写差异导致 AI 读不到)。</summary>
    private static IReadOnlyDictionary<string, string> Detail(string key, string value)
    {
        return Detail((key, value));
    }

    /// <summary>构造 Detail 字典(键按序数比较,避免大小写差异导致 AI 读不到)。</summary>
    private static IReadOnlyDictionary<string, string> Detail(params (string Key, string Value)[] entries)
    {
        var dict = new Dictionary<string, string>(entries.Length, StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            dict[key] = value;
        }

        return dict;
    }
}

/// <summary>
/// v1.0.0.x (2026-11-01):MCP tool 主动抛出的领域错误。
///
/// <para><b>为什么需要它</b>:像「环境不存在」「节点不存在」这类语义,BDL 通用异常
/// (<c>KeyNotFoundException</c> 之类)表达不了 —— 它们分不清是 env 还是 node 缺失。
/// 让 tool 直接带上 <see cref="McpErrorMapper"/> 里的错误码常量,
/// AI 拿到的就是精确语义,而不是统统退化成 INTERNAL。</para>
///
/// <para><b>用法</b>:<c>throw new McpToolException(McpErrorMapper.EnvNotFound, "环境 abc 不存在");</c></para>
/// </summary>
public class McpToolException : Exception
{
    /// <summary>MCP 错误码 —— 直接用 <see cref="McpErrorMapper"/> 里的常量。</summary>
    public string Code { get; }

    /// <summary>构造一个带错误码的领域异常。</summary>
    /// <param name="code">MCP 错误码,不可为空。</param>
    /// <param name="message">
    /// 人类可读的原因(不得包含堆栈或内部类型名)。
    /// <para><b>不可为 null / 空白</b>(fix round 1 / T3-F1):异常以 null message 构造时,
    /// <see cref="Exception.Message"/> 的框架默认实现会返回
    /// <c>"Exception of type 'ComfyUI.Manager.Mcp.McpToolException' was thrown."</c> ——
    /// <b>带内部类型全名</b>,会随 <see cref="McpErrorMapper.Map"/> 一起交给 AI,
    /// 违反「Message 绝不含异常类型名」铁律。在构造点就拦掉。</para>
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="code"/> 为空,或 <paramref name="message"/> 为 null / 空白。</exception>
    public McpToolException(string code, string message) : base(message)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("错误码不能为空", nameof(code));
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("错误消息不能为空 —— 它会被直接交给 AI", nameof(message));
        }

        Code = code;
    }
}

/// <summary>
/// v1.0.0.x (2026-11-01):confirmToken 相关异常(由 Task 8 的 <c>McpConfirmStore</c> 抛)。
///
/// <para>继承 <see cref="McpToolException"/> —— 错误码语义完全一致,
/// <see cref="McpErrorMapper.Map"/> 用一个 <c>McpToolException</c> 分支即可覆盖两者。</para>
/// </summary>
public sealed class McpConfirmException : McpToolException
{
    /// <summary>构造一个带错误码的确认异常。</summary>
    /// <param name="code">MCP 错误码,通常取 <c>ConfirmRequired</c> / <c>ConfirmInvalid</c>。</param>
    /// <param name="message">人类可读的原因。</param>
    public McpConfirmException(string code, string message) : base(code, message)
    {
    }
}

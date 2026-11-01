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

        return ex switch
        {
            // 细粒度原因码(如 ENV_NAME_INVALID / TEMPLATE_CONFIG_MISSING)放 Detail,
            // 粗粒度的 ENV_CREATE_FAILED 留在 Code —— 两边信息都不丢。
            EnvCreatorService.CreateEnvException createEnv =>
                new McpError(EnvCreateFailed, createEnv.Message, Detail("cause_code", CauseCode(createEnv.Code))),

            EnvDeleterService.DeleteException delete =>
                new McpError(EnvDeleteFailed, delete.Message, Detail("cause_code", CauseCode(delete.Code))),

            // venv 是「创建环境」链路的一环,失败码与创建环境一致。
            VenvCreator.VenvCreationException =>
                new McpError(EnvCreateFailed, ex.Message),

            NodeRepoQueryService.RepoNotFoundException repoNotFound =>
                new McpError(
                    NodeNotFound,
                    repoNotFound.Message,
                    Detail(("owner", repoNotFound.Owner), ("repo", repoNotFound.Repo))),

            RateLimitException =>
                new McpError(RateLimited, ex.Message),

            // 🔴 ServiceLaunchException 在 ProcessLauncher 里有 4 个抛出点,语义各不相同:
            //    L181 端口被占用 / L278 无法启动 python 进程 / L284 Process.Start 返回 null /
            //    L762 进程提前退出。只有 1/4 是端口问题 —— 其余三种若错报 PORT_IN_USE,
            //    AI 会反复换端口重试(错误的行动建议比不给错误码更糟),故单列 SERVICE_LAUNCH_FAILED。
            ServiceLaunchException serviceLaunch =>
                MapServiceLaunch(serviceLaunch),

            // junction 创建失败不影响 ComfyUI 主进程可用性(ProcessLauncher 内部只记 INFO 日志),
            // 归 INTERNAL。
            // 注:research 建议 Detail 带 stderr,但 JunctionCreationException 只把 stderr
            // 拼进了 Message(构造签名是 (message, exitCode, stderr),没有独立属性可读),
            // 所以这里退而用统一的 exception 类型名,不为拿 stderr 去解析 Message 字符串。
            JunctionLinker.JunctionCreationException =>
                new McpError(Internal, ex.Message, Detail("exception", nameof(JunctionLinker.JunctionCreationException))),

            // tool 主动抛出的领域错误(含 McpConfirmException —— 它是本类的子类)。
            McpToolException tool =>
                new McpError(tool.Code, tool.Message),

            // 未分类:只给 INTERNAL + 原始 message。类型名放 Detail(结构化字段),
            // 绝不放 Message —— Message 是 AI 看得见的文本,类型名等于泄漏内部结构。
            _ => new McpError(Internal, ex.Message, Detail("exception", ex.GetType().Name)),
        };
    }

    /// <summary>
    /// <see cref="ServiceLaunchException"/> 的四义分流:端口冲突 vs 其它启动失败。
    ///
    /// <para><b>⚠️ 脆弱点(文案依赖)</b>:判定依据是生产文案里的「被占用」三个字。
    /// 生产代码的文案是「端口 {port} <b>已被占用</b>,无法启动 env '{env.Name}'」
    /// (<c>Infrastructure/ProcessLauncher.cs:181</c>),「已被占用」同样包含「被占用」子串。
    /// <b>如果将来把这句文案本地化 / 改写,必须同步修改这里的判定字符串</b>,
    /// 否则端口冲突会被误报成 SERVICE_LAUNCH_FAILED(AI 不再提示换端口)。</para>
    ///
    /// <para>更好的做法是给 <see cref="ServiceLaunchException"/> 加一个结构化成员
    /// (如 <c>bool IsPortConflict</c>),但那要改生产代码 <c>ProcessLauncher.cs</c>,
    /// 超出本 task 范围 —— 已记入 task-3-report.md 交由控制者裁决。</para>
    /// </summary>
    private static McpError MapServiceLaunch(ServiceLaunchException ex)
    {
        const string portConflictMarker = "被占用";

        var isPortConflict = ex.Message.Contains(portConflictMarker, StringComparison.Ordinal);
        var code = isPortConflict ? PortInUse : ServiceLaunchFailed;

        return new McpError(code, ex.Message, Detail("exception", nameof(ServiceLaunchException)));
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
    /// <param name="message">人类可读的原因(不得包含堆栈或内部类型名)。</param>
    public McpToolException(string code, string message) : base(message)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("错误码不能为空", nameof(code));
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

using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T1:显式构造 MCP tool 描述符的工厂。
///
/// <para><b>为什么不用 <c>WithTools&lt;T&gt;()</c> 直接注册</b>(Task 1 实证结论):
/// <list type="bullet">
/// <item><description>
/// <c>WithTools&lt;T&gt;()</c> 内部不填 <c>Description</c> —— 而 <c>[McpServerTool]</c>
/// 特性<b>没有</b> <c>Description</c> 属性。实测 XML 注释也<b>不会</b>被 SDK 读成
/// description(AIFunctionFactory 返回空)。结果:纯特性路线的 tool description 恒为空,
/// AI 判断不了 tool 语义 —— 这是功能性缺陷,不是美观问题。
/// </description></item>
/// <item><description>
/// <c>WithTools(IEnumerable&lt;Type&gt;)</c> 在 SDK 2.3.0 上是<b>坏的</b>(注册 0 个 tool)。
/// </description></item>
/// </description></list>
/// 所以本工厂统一走 <see cref="McpServerTool.Create(MethodInfo, Func{RequestContext{CallToolRequestParams}, object}, McpServerToolCreateOptions)"/>,
/// 显式给 <c>Name</c> + <c>Description</c>。
/// </para>
///
/// <para><b>依赖注入怎么走</b>(这是 Ruling 2 的答案,后续 T4-T10 照抄):
/// <list type="bullet">
/// <item><description>
/// <b>实例方法</b> → <c>createTargetFunc</c> 每次调用时用 <c>ctx.Services</c> 造实例,
/// 于是 tool 类的<b>构造函数参数由 DI 容器解析</b>。tool 方法参数表里只剩标量/DTO。
/// </description></item>
/// <item><description>
/// <b>静态方法</b> → <c>target</c> 传 null;依赖靠方法签名里的 <c>IServiceProvider</c> 参数拿
/// (SDK 原生支持,自动绑定且<b>不进 JSON schema</b>)。
/// </description></item>
/// </description></list>
/// 两条路都不会把服务对象暴露给 AI。
/// </para>
/// </summary>
public static class McpToolFactory
{
    /// <summary>
    /// 构造一个<b>实例方法</b> tool:依赖经构造函数从 DI 解析,description 显式给定。
    /// </summary>
    /// <typeparam name="TTool">tool 所在类(必须是非静态类 —— SDK 对静态类的
    /// <c>WithTools&lt;T&gt;()</c> 会报 CS0718)。</typeparam>
    /// <param name="methodName">tool 方法名。</param>
    /// <param name="name">暴露给 AI 的 tool 名(如 <c>mcp_ping</c>)。</param>
    /// <param name="description">暴露给 AI 的说明。**不要留空** —— AI 靠它判断何时调用该 tool。</param>
    /// <exception cref="ArgumentException">方法不存在、不是实例方法、description 为空、
    /// 或方法参数里混进了服务对象。</exception>
    public static McpServerTool CreateInstance<TTool>(
        string methodName,
        string name,
        string description)
        where TTool : class
    {
        EnsureNameAndDescription(name, description);

        var method = typeof(TTool).GetMethod(
            methodName,
            BindingFlags.Public | BindingFlags.Instance)
            ?? throw new ArgumentException(
                $"tool 方法不存在或不是实例方法:{typeof(TTool).FullName}.{methodName}",
                nameof(methodName));

        EnsureNoServiceParameters(method);

        return McpServerTool.Create(
            method,
            ctx => ActivatorUtilities.CreateInstance<TTool>(ctx.Services),
            new McpServerToolCreateOptions
            {
                Name = name,
                Description = description,
            });
    }

    /// <summary>
    /// 构造一个<b>静态方法</b> tool:依赖靠方法签名里的 <c>IServiceProvider</c> 参数拿,
    /// description 显式给定。
    /// </summary>
    /// <typeparam name="TTool">tool 所在类(静态方法时类本身可以是静态的)。</typeparam>
    /// <param name="methodName">tool 方法名。</param>
    /// <param name="name">暴露给 AI 的 tool 名。</param>
    /// <param name="description">暴露给 AI 的说明。</param>
    /// <exception cref="ArgumentException">方法不存在、不是静态方法、description 为空、
    /// 或方法参数里混进了服务对象。</exception>
    public static McpServerTool CreateStatic<TTool>(
        string methodName,
        string name,
        string description)
        where TTool : class
    {
        EnsureNameAndDescription(name, description);

        var method = typeof(TTool).GetMethod(
            methodName,
            BindingFlags.Public | BindingFlags.Static)
            ?? throw new ArgumentException(
                $"tool 方法不存在或不是静态方法:{typeof(TTool).FullName}.{methodName}",
                nameof(methodName));

        EnsureNoServiceParameters(method);

        return McpServerTool.Create(
            method,
            (object?)null,
            new McpServerToolCreateOptions
            {
                Name = name,
                Description = description,
            });
    }

    /// <summary>
    /// 守卫:tool 名和 description 都不能为空。
    /// Ruling 7 —— description 空 = AI 判断不了 tool 语义 = 功能性缺陷。
    /// 在**注册时**就炸,好过等 AI 调不通才发现。
    /// </summary>
    private static void EnsureNameAndDescription(string name, string description)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("tool 名不能为空", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            throw new ArgumentException(
                $"tool '{name}' 的 description 不能为空 —— AI 靠它判断何时调用该 tool",
                nameof(description));
        }
    }

    /// <summary>
    /// 守卫:tool 方法参数里**不允许**出现服务/仓储类型。
    /// 这类参数会被 SDK 序列化成 AI 必须填的 JSON schema 字段 —— 正是 Ruling 2 要避免的。
    /// 在**注册时**就炸,好过在 AI 真的调不通时才发现。
    ///
    /// <para><b>注意</b>:DTO 参数是<b>允许</b>的(Ruling 2 明确「标量 / DTO」都行)。
    /// 所以本守卫不能简单地把所有引用类型都拦掉 —— 只能拦「看起来像服务」的那些:
    /// 按命名空间(本仓库的服务/仓储都住在 Services / Data / ViewModels 下)
    /// + 类型名后缀双重判定。</para>
    /// </summary>
    private static void EnsureNoServiceParameters(MethodInfo method)
    {
        foreach (var parameter in method.GetParameters())
        {
            var type = parameter.ParameterType;

            var isAllowed = type == typeof(IServiceProvider)
                || type == typeof(System.Threading.CancellationToken)
                || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(RequestContext<>));

            if (isAllowed)
            {
                continue;
            }

            if (!LooksLikeService(type))
            {
                // 标量 / DTO / 集合 —— 放行
                continue;
            }

            throw new ArgumentException(
                $"tool 方法参数 '{parameter.Name}' 的类型 '{type.FullName}' 会被序列化进 JSON schema," +
                "要求 AI 传入 —— 服务对象不允许这样传。请改用构造函数注入,或用 IServiceProvider 参数取服务。",
                nameof(method));
        }
    }

    /// <summary>
    /// 判断一个类型「看起来像服务」—— 即它大概率持有本机资源(DI 容器、DB、进程、文件)。
    /// 判定依据:命名空间 + 类型名后缀。
    /// </summary>
    private static bool LooksLikeService(Type type)
    {
        if (type.IsPrimitive || type.IsEnum || type.IsValueType || type.IsArray)
        {
            return false;
        }

        var ns = type.Namespace ?? string.Empty;
        if (ns.StartsWith("ComfyUI.Manager.Services", StringComparison.Ordinal)
            || ns.StartsWith("ComfyUI.Manager.Data", StringComparison.Ordinal)
            || ns.StartsWith("ComfyUI.Manager.ViewModels", StringComparison.Ordinal))
        {
            return true;
        }

        var name = type.Name;
        foreach (var suffix in ServiceNameSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>服务类常见的类型名后缀。</summary>
    private static readonly string[] ServiceNameSuffixes =
    {
        "Service",
        "Repository",
        "Operations",
        "Launcher",
        "Installer",
        "Runner",
        "Detector",
        "Orchestrator",
        "Executor",
        "Provider",
        "Factory",
        "Controller",
        "Coordinator",
        "Processor",
    };
}

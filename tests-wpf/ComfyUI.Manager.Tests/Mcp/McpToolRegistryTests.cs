using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ModelContextProtocol.Server;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<see cref="McpToolRegistry"/> 的契约测试。
///
/// <para><b>本测试锁死三件事</b>(conventions §5 / Ruling 14 + Ruling 7):
/// <list type="number">
/// <item><description><see cref="McpToolRegistry.CreateAll"/> 是 tool 清单的<b>单一来源</b> ——
/// 含健康探针(2)+ 系统状态类(4)+ 市场搜索类(3)+ 环境类(4)+ 节点类(2)+ 环境生命周期类(3)
/// + 节点生命周期类(2)= 20 个;</description></item>
/// <item><description>每个 tool 的 description 非空(AI 判断不了语义 = 功能性缺陷);</description></item>
/// <item><description>tool 的 JSON schema <b>不泄漏服务对象</b> —— 依赖走构造注入,
/// AI 看到的参数表只有标量。</description></item>
/// </list>
/// </para>
/// </summary>
public sealed class McpToolRegistryTests
{
    /// <summary>
    /// T4 交付 7 个 + T5 交付 6 个 + T6 交付 3 个 + T7 交付 2 个 = 18 个业务 tool 名
    /// —— 与各 brief 的清单逐一对应。
    /// </summary>
    private static readonly string[] ExpectedToolNames =
    {
        SystemTools.DashboardSnapshotToolName,
        SystemTools.GlobalSearchToolName,
        SystemTools.SysInfoToolName,
        SystemTools.BaseEnvProfilesToolName,
        MarketTools.ModelSearchToolName,
        MarketTools.WorkflowSearchToolName,
        MarketTools.CatalogSearchToolName,
        EnvTools.EnvListToolName,
        EnvTools.EnvGetToolName,
        EnvTools.EnvComponentReportToolName,
        EnvTools.EnvLogTailToolName,
        NodeTools.NodeListToolName,
        NodeTools.NodeRescanToolName,
        EnvLifecycleTools.EnvCreateToolName,
        EnvLifecycleTools.EnvStartToolName,
        EnvLifecycleTools.EnvStopToolName,
        NodeLifecycleTools.NodeInstallToolName,
        NodeLifecycleTools.NodeUpgradeToolName,
    };

    [Fact]
    public void CreateAll_ContainsHealthProbes_AndAllBusinessTools()
    {
        var tools = McpToolRegistry.CreateAll();

        var names = tools.Select(t => t.ProtocolTool.Name).ToList();

        // 健康探针也必须在里面 —— T12 整体替换默认集合时不能把它们弄丢。
        Assert.Contains(HealthTools.PingToolName, names);
        Assert.Contains(HealthTools.ServerInfoToolName, names);

        foreach (var expected in ExpectedToolNames)
        {
            Assert.Contains(expected, names);
        }

        Assert.Equal(20, tools.Count);
    }

    /// <summary>
    /// 🔴 Ruling 48 / 顺序约束:<c>node_rollback</c>(<c>git reset --hard</c>,不可逆)
    /// <b>刻意不注册</b> —— 要等 T8 的 confirm 护栏落地后才暴露给 AI。
    /// 这条断言把「不注册」钉死,防止有人顺手把它加进去。
    /// </summary>
    [Fact]
    public void CreateAll_NodeRollback_IsNotRegistered()
    {
        var tools = McpToolRegistry.CreateAll();

        var names = tools.Select(t => t.ProtocolTool.Name).ToList();

        Assert.DoesNotContain(NodeLifecycleTools.NodeRollbackToolName, names);
        Assert.Contains(NodeLifecycleTools.NodeInstallToolName, names);
        Assert.Contains(NodeLifecycleTools.NodeUpgradeToolName, names);
    }

    [Fact]
    public void CreateAll_EveryToolHasNonEmptyDescription()
    {
        var tools = McpToolRegistry.CreateAll();

        Assert.NotEmpty(tools);
        foreach (var tool in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.ProtocolTool.Description),
                $"tool '{tool.ProtocolTool.Name}' 的 description 为空 —— AI 无法判断何时调用它");
        }
    }

    /// <summary>
    /// Ruling 2 的守卫在 tool <b>注册期</b>就该生效:依赖走构造注入,
    /// 所以 schema 里绝不能出现服务/仓储类型名,也不能出现 AI 没法提供的复杂参数。
    /// </summary>
    [Fact]
    public void CreateAll_SchemaDoesNotLeakServiceObjects()
    {
        var tools = McpToolRegistry.CreateAll();

        foreach (var tool in tools)
        {
            var schema = tool.ProtocolTool.InputSchema.ToString();

            foreach (var forbidden in new[]
            {
                "IDashboardService",
                "IGlobalSearchService",
                "SystemInfoCollector",
                "BaseEnvProfileLoader",
                "ModelMarketplaceService",
                "WorkflowMarketplaceService",
                "CatalogRepository",
                "Settings",
                "IServiceProvider",
                // —— T5 新增的依赖(T5 的 env / node tool 同样必须走构造注入)——
                "EnvComponentReportBuilder",
                "NodeOperations",
                "AppLogger",
                "IEnvironmentRepository",
                "INodeRepository",
                "EnvironmentRepository",
                "NodeRepository",
            })
            {
                Assert.DoesNotContain(forbidden, schema, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// 探针结论(T4 实证):带 C# 默认值的参数<b>不进 required 数组</b> ⇒ AI 可以不传。
    /// 这条测试把该结论在真实 tool 上锁住,防止将来有人改签名时静默把参数变成必填。
    /// </summary>
    [Fact]
    public void CreateAll_OptionalParameters_AreNotRequired()
    {
        var tools = McpToolRegistry.CreateAll();

        var globalSearch = tools.Single(t => t.ProtocolTool.Name == SystemTools.GlobalSearchToolName);
        var globalSearchSchema = globalSearch.ProtocolTool.InputSchema;

        var required = ReadRequiredNames(globalSearchSchema);
        Assert.Contains("query", required);
        Assert.DoesNotContain("maxResults", required);

        var modelSearch = tools.Single(t => t.ProtocolTool.Name == MarketTools.ModelSearchToolName);
        var modelSearchRequired = ReadRequiredNames(modelSearch.ProtocolTool.InputSchema);
        Assert.Contains("query", modelSearchRequired);
        Assert.DoesNotContain("maxResultsPerSource", modelSearchRequired);
        Assert.DoesNotContain("includeNsfw", modelSearchRequired);
        Assert.DoesNotContain("sourceFilter", modelSearchRequired);
        Assert.DoesNotContain("baseModel", modelSearchRequired);

        // —— T5 的 env / node tool 同样遵守这条:带默认值的参数不进 required ——
        var envList = tools.Single(t => t.ProtocolTool.Name == EnvTools.EnvListToolName);
        Assert.DoesNotContain("includeStopped", ReadRequiredNames(envList.ProtocolTool.InputSchema));

        var envLogTail = tools.Single(t => t.ProtocolTool.Name == EnvTools.EnvLogTailToolName);
        var envLogTailRequired = ReadRequiredNames(envLogTail.ProtocolTool.InputSchema);
        Assert.Contains("envId", envLogTailRequired);
        Assert.DoesNotContain("maxBytes", envLogTailRequired);

        // —— T6 的 env 生命周期 tool 同样遵守这条:带默认值的参数不进 required ——
        var envCreate = tools.Single(t => t.ProtocolTool.Name == EnvLifecycleTools.EnvCreateToolName);
        var envCreateRequired = ReadRequiredNames(envCreate.ProtocolTool.InputSchema);
        Assert.Contains("name", envCreateRequired);
        Assert.DoesNotContain("templateKind", envCreateRequired);
        Assert.DoesNotContain("pythonExe", envCreateRequired);
        Assert.DoesNotContain("port", envCreateRequired);
        Assert.DoesNotContain("notes", envCreateRequired);

        var envStart = tools.Single(t => t.ProtocolTool.Name == EnvLifecycleTools.EnvStartToolName);
        Assert.Contains("envId", ReadRequiredNames(envStart.ProtocolTool.InputSchema));

        var envStop = tools.Single(t => t.ProtocolTool.Name == EnvLifecycleTools.EnvStopToolName);
        var envStopRequired = ReadRequiredNames(envStop.ProtocolTool.InputSchema);
        Assert.Contains("envId", envStopRequired);
        Assert.DoesNotContain("timeoutSeconds", envStopRequired);

        // —— T7 的节点生命周期 tool 同样遵守这条:带默认值的参数不进 required ——
        var nodeInstall = tools.Single(t => t.ProtocolTool.Name == NodeLifecycleTools.NodeInstallToolName);
        var nodeInstallRequired = ReadRequiredNames(nodeInstall.ProtocolTool.InputSchema);
        Assert.Contains("envId", nodeInstallRequired);
        Assert.Contains("nodeId", nodeInstallRequired);
        Assert.Contains("repoUrl", nodeInstallRequired);
        Assert.DoesNotContain("targetTag", nodeInstallRequired);

        var nodeUpgrade = tools.Single(t => t.ProtocolTool.Name == NodeLifecycleTools.NodeUpgradeToolName);
        Assert.Contains("envId", ReadRequiredNames(nodeUpgrade.ProtocolTool.InputSchema));
        Assert.Contains("nodeId", ReadRequiredNames(nodeUpgrade.ProtocolTool.InputSchema));
    }

    /// <summary>
    /// 🔴 Ruling 46:<c>node_install</c> 的 JSON schema 里<b>不能出现 <c>pipRequirements</c> 属性</b> ——
    /// 服务层拿到非空的 pip 依赖会弹<b>同步 WPF modal</b>,把 MCP server 卡死。
    /// 暴露这个参数等于给 AI 一个能触发同步弹窗的开关。
    ///
    /// <para><b>🔴 为什么不能对整个 schema 文本做子串匹配</b>(fix round 1 / Ruling 64):
    /// <c>Assert.DoesNotContain("pipRequirements", schema.ToString(), StringComparison.Ordinal)</c>
    /// 是「大小写敏感的子串搜索」,既不认识 JSON 结构,也不知道哪一段是属性名 ⇒
    /// ① <c>PipRequirements</c> / <c>piprequirements</c> / <c>PIP_REQUIREMENTS</c> <b>全部漏网</b>(假通过);
    /// ② 反过来,只要 description 里提到这几个字就<b>误红</b>。
    /// ⇒ 下面改成读 <c>properties</c> 对象的<b>键名集合</b>,再做规范化比较。</para>
    /// </summary>
    [Fact]
    public void CreateAll_NodeInstallSchema_HasNoPipRequirementsProperty()
    {
        var tools = McpToolRegistry.CreateAll();

        var nodeInstall = tools.Single(t => t.ProtocolTool.Name == NodeLifecycleTools.NodeInstallToolName);
        var schema = nodeInstall.ProtocolTool.InputSchema;

        var propertyNames = ReadPropertyNames(schema);

        // 守卫自身的前置断言:schema 必须真的暴露了 properties —— 否则下面的循环是空转
        // (守卫退化成「空集合 ⇒ 恒真 ⇒ 永远绿」)。
        Assert.NotEmpty(propertyNames);

        foreach (var name in propertyNames)
        {
            Assert.False(
                IsPipRequirementsKey(name),
                $"node_install 的 schema 里出现了禁止的属性名 '{name}' —— 它会让 AI 能触发同步 WPF modal。"
                + $"全部属性名:{string.Join(", ", propertyNames)}");
        }

        // 更硬的一道:required 数组里也不许出现(理论上 required ⊆ properties,
        // 但 schema 生成器若改过,这条能兜住「属性名换了个花样」的情况)。
        foreach (var name in ReadRequiredNames(schema))
        {
            Assert.False(
                IsPipRequirementsKey(name),
                $"node_install 的 required 数组里出现了禁止的名字 '{name}'。"
                + $"全部 required 名:{string.Join(", ", ReadRequiredNames(schema))}");
        }
    }

    /// <summary>
    /// 🔴 Ruling 43 的<b>元测试</b>:证明上面那条 schema 守卫<b>真的能检出违规属性名</b>,
    /// 而不是恒真。
    ///
    /// <para>做法:人造一批「故意违规」的属性名(大小写/分隔符变体 + 后缀/前缀变体),
    /// 用<b>与守卫完全相同的判定式</b>(<see cref="IsPipRequirementsKey"/>)断言它们
    /// <b>全部被检出</b>;再反向断言合规名(如 <c>targetTag</c>)不被检出
    /// —— 防止判定式被改成「恒真方向」。</para>
    ///
    /// <para><b>🔴 样本表必须同时覆盖两类变体</b>(窄评审 I-3):
    /// ① 大小写/分隔符类(<c>PipRequirements</c> / <c>pip_requirements</c> /
    /// <c>piprequirements</c> / <c>PIP_REQUIREMENTS</c>)—— 原先「区分大小写子串搜索」会漏;
    /// ② 后缀/前缀类(<c>pipRequirements2</c> / <c>pipRequirementsList</c> /
    /// <c>extraPipRequirements</c> / <c>pipRequirementsJson</c>)—— 「归一后精确相等」会漏。
    /// 两类都进表 ⇒ 判定式无论往哪个方向改坏,本测试都会变红。</para>
    ///
    /// <para>守卫与其元测试<b>互相钉死</b>:判定式被改坏时,本测试会一起变红。</para>
    /// </summary>
    [Fact]
    public void NodeInstallSchemaGuardAssertion_DetectsViolatingPropertyNames()
    {
        var violatingNames = new[]
        {
            // —— 大小写 / 分隔符变体 ——
            "pipRequirements",
            "pip_requirements",
            "piprequirements",
            "PIP_REQUIREMENTS",
            "Pip_Requirements",
            "pip-requirements",
            // —— 后缀 / 前缀变体(窄评审 I-3:精确相等会漏掉这一类)——
            "pipRequirements2",
            "pipRequirementsList",
            "extraPipRequirements",
            "pipRequirementsJson",
        };

        foreach (var name in violatingNames)
        {
            Assert.True(
                IsPipRequirementsKey(name),
                $"判定式必须能检出 '{name}' —— 若此断言失败,说明 schema 守卫的判定式已被改坏(判定式被改漏了)");
        }

        // 反向对照:合规的属性名必须求值为 false,否则守卫会对它们误报。
        // ⚠️ "pipReq" 是**故意的近邻样本** —— 归一后是 "pipreq",**不含** "piprequirements"
        // ⇒ 证明判定式没有因为改成「包含」就变得过宽(把正常的 pip 相关短名也误杀)。
        foreach (var name in new[] { "envId", "nodeId", "repoUrl", "targetTag", "requirements", "pipReq" })
        {
            Assert.False(
                IsPipRequirementsKey(name),
                $"'{name}' 不是禁止的属性名 —— 若此断言失败,说明 schema 守卫的判定式已被改坏(判定式被改宽了)");
        }
    }

    /// <summary>
    /// schema 守卫的判定式 —— <b>守卫与元测试共用这一个</b>(Ruling 43:
    /// 判定式逐字一致,守卫与元测试才互相钉死)。
    ///
    /// <para>规范化:去 <c>_</c> / <c>-</c> + 转小写 ⇒
    /// <c>PipRequirements</c> / <c>pip_requirements</c> / <c>piprequirements</c> /
    /// <c>PIP_REQUIREMENTS</c> 全部归一到同一个键,再怎么改大小写/分隔符都逃不掉。</para>
    ///
    /// <para><b>🔴 为什么用「包含」而不是「精确相等」</b>(窄评审 I-3):
    /// 精确相等的逃逸面是 <c>pipRequirements2</c> / <c>pipRequirementsList</c> /
    /// <c>extraPipRequirements</c> / <c>pipRequirementsJson</c> —— 归一后分别是
    /// <c>piprequirements2</c> 等,<b>都不等于</b> <c>piprequirements</c> ⇒ 全部逃逸。
    /// 注意:改之前的「区分大小写子串搜索」恰好能抓住这一类(歪打正着)⇒
    /// 若换成精确相等,守卫在这一维度上<b>净收缩</b>了覆盖面 ⇒ 不可接受。
    /// ⇒ 改成「归一后<b>包含</b> <c>piprequirements</c>」。
    /// 反向对照样本(<c>envId</c> / <c>nodeId</c> / <c>repoUrl</c> / <c>targetTag</c> /
    /// <c>requirements</c>)归一后<b>都不含</b> <c>piprequirements</c> ⇒ 不会误报。</para>
    /// </summary>
    /// <param name="name">schema 里的属性名或 required 名。</param>
    /// <returns>该名字是否是被禁止的 pip 依赖参数名。</returns>
    private static bool IsPipRequirementsKey(string name)
        => NormalizeSchemaKey(name).Contains("piprequirements", StringComparison.Ordinal);

    /// <summary>规范化 schema 键名:去掉 <c>_</c> / <c>-</c> 并转小写。</summary>
    private static string NormalizeSchemaKey(string name)
        => (name ?? string.Empty)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

    /// <summary>读 schema 的 <c>properties</c> 对象的全部键名(没有则返回空)。</summary>
    private static List<string> ReadPropertyNames(JsonElement schema)
    {
        var result = new List<string>();
        if (!schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in properties.EnumerateObject())
        {
            result.Add(property.Name);
        }

        return result;
    }

    /// <summary>读 schema 的 <c>required</c> 数组(没有则返回空)。</summary>
    private static List<string> ReadRequiredNames(JsonElement schema)
    {
        var result = new List<string>();
        if (!schema.TryGetProperty("required", out var required)
            || required.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in required.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                result.Add(item.GetString() ?? string.Empty);
            }
        }

        return result;
    }
}

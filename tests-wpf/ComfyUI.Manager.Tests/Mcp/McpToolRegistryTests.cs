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
    /// 🔴 Ruling 46:<c>node_install</c> 的 JSON schema 里<b>不能出现 <c>pipRequirements</c></b> ——
    /// 服务层拿到非空的 pip 依赖会弹<b>同步 WPF modal</b>,把 MCP server 卡死。
    /// 暴露这个参数等于给 AI 一个能触发同步弹窗的开关。
    /// </summary>
    [Fact]
    public void CreateAll_NodeInstallSchema_HasNoPipRequirementsProperty()
    {
        var tools = McpToolRegistry.CreateAll();

        var nodeInstall = tools.Single(t => t.ProtocolTool.Name == NodeLifecycleTools.NodeInstallToolName);
        var schema = nodeInstall.ProtocolTool.InputSchema.ToString();

        Assert.DoesNotContain("pipRequirements", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("pip_requirements", schema, StringComparison.Ordinal);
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

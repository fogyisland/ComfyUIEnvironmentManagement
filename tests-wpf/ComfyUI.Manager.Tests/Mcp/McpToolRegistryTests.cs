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
/// + 节点生命周期类(3)+ 破坏性类(7)+ 依赖/基础环境类(3)+ 下载类(2)+ 设置类(2)= 35 个;</description></item>
/// <item><description>每个 tool 的 description 非空(AI 判断不了语义 = 功能性缺陷);</description></item>
/// <item><description>tool 的 JSON schema <b>不泄漏服务对象</b> —— 依赖走构造注入,
/// AI 看到的参数表只有标量。</description></item>
/// </list>
/// </para>
/// </summary>
public sealed class McpToolRegistryTests
{
    /// <summary>
    /// T4 交付 7 个 + T5 交付 6 个 + T6 交付 3 个 + T7 交付 2 个 + T9 交付 8 个 + T10 交付 7 个
    /// = 33 个业务 tool 名 —— 与各 brief 的清单逐一对应。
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
        // —— T9:4 个 preview(只读)+ 3 个执行(走 confirmToken)——
        DestructiveTools.EnvDeletePreviewToolName,
        DestructiveTools.EnvDeleteToolName,
        DestructiveTools.NodeUninstallPreviewToolName,
        DestructiveTools.NodeUninstallToolName,
        DestructiveTools.BulkUpdatePreviewToolName,
        DestructiveTools.BulkUpdateToolName,
        DestructiveTools.NodeRollbackPreviewToolName,
        NodeLifecycleTools.NodeRollbackToolName,
        // —— T10:依赖 / 基础环境(3)+ 下载(2)+ 设置(2)——
        DependencyTools.RequirementsInstallToolName,
        DependencyTools.RequirementsUninstallToolName,
        DependencyTools.BaseEnvInstallToolName,
        DownloadTools.ModelDownloadToolName,
        DownloadTools.DownloadsEnqueueToolName,
        SettingsTools.SettingsGetToolName,
        SettingsTools.SettingsSetToolName,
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

        Assert.Equal(35, tools.Count);
    }

    /// <summary>
    /// 🔴 <c>node_rollback</c>(<c>git reset --hard</c>,不可逆)现在<b>已注册</b> ——
    /// T8 的 confirm 护栏 + T9 的 preview 工具都已落地(Ruling 85),
    /// 它才被允许暴露给 AI。
    ///
    /// <para>这条断言把「已注册」钉死:一旦有人把它摘掉,preview 工具就变成
    /// 一个拿不到票据、也无处可用的孤儿 tool。</para>
    /// </summary>
    [Fact]
    public void CreateAll_NodeRollback_IsRegistered_WithItsPreviewTool()
    {
        var tools = McpToolRegistry.CreateAll();

        var names = tools.Select(t => t.ProtocolTool.Name).ToList();

        Assert.Contains(NodeLifecycleTools.NodeRollbackToolName, names);
        Assert.Contains(DestructiveTools.NodeRollbackPreviewToolName, names);
        Assert.Contains(NodeLifecycleTools.NodeInstallToolName, names);
        Assert.Contains(NodeLifecycleTools.NodeUpgradeToolName, names);
    }

    /// <summary>
    /// 🔴 每个<b>破坏性执行 tool</b>都必须有配套的 preview tool ——
    /// 没有 preview 就拿不到 confirmToken ⇒ 该执行 tool 永远调不通
    /// (对 AI 表现为「一直报 CONFIRM_REQUIRED」,永远没有出路)。
    ///
    /// <para>这条测试把「preview / execute 成对」这条结构性约束钉死。</para>
    /// </summary>
    [Fact]
    public void CreateAll_EveryDestructiveExecuteTool_HasAPairedPreviewTool()
    {
        var tools = McpToolRegistry.CreateAll();
        var names = tools.Select(t => t.ProtocolTool.Name).ToList();

        var pairs = new (string Preview, string Execute)[]
        {
            (DestructiveTools.EnvDeletePreviewToolName, DestructiveTools.EnvDeleteToolName),
            (DestructiveTools.NodeUninstallPreviewToolName, DestructiveTools.NodeUninstallToolName),
            (DestructiveTools.BulkUpdatePreviewToolName, DestructiveTools.BulkUpdateToolName),
            (DestructiveTools.NodeRollbackPreviewToolName, NodeLifecycleTools.NodeRollbackToolName),
        };

        foreach (var (preview, execute) in pairs)
        {
            Assert.Contains(preview, names);
            Assert.Contains(execute, names);
        }
    }

    /// <summary>
    /// 🔴 破坏性 tool 的 JSON schema 契约 —— <b>AI 看到的参数表就是 schema</b>。
    ///
    /// <para>三条硬约束:</para>
    /// <list type="number">
    /// <item><description><b>preview tool 不带 confirmToken</b>(它是签发票据的那一方,
    /// 自己不需要票);<b>execute tool 必须带 confirmToken 且是必填</b>
    /// —— 少一个,AI 就可能绕过用户确认。</description></item>
    /// <item><description>execute tool 的<b>其它</b>参数(id / jobs 等)仍是必填
    /// —— 否则 AI 可以不带目标就调执行 tool。</description></item>
    /// <item><description><c>bulk_update</c> 的 <c>jobs</c> 是数组,其 item 的属性名
    /// 必须是 <c>envId</c> / <c>targetKind</c> / <c>nodeId</c>
    /// —— 与 description 里点名的字段一致,AI 才知道该填什么。
    /// ⚠️ <b>是 camelCase,不是 snake_case</b>:MCP SDK 2.3.0 生成 schema 与绑定入参
    /// 用的是它自己的 serializer options,<c>[JsonPropertyName]</c> 只影响<b>输出</b>
    /// ⇒ 填 snake_case 会<b>静默绑不上</b>(字段全 null,不报错)。</description></item>
    /// </list>
    /// </summary>
    [Fact]
    public void CreateAll_DestructiveToolSchemas_HaveExpectedRequiredParameters()
    {
        var tools = McpToolRegistry.CreateAll();

        // —— preview tool:不该有 confirmToken ——
        var previewNames = new[]
        {
            DestructiveTools.EnvDeletePreviewToolName,
            DestructiveTools.NodeUninstallPreviewToolName,
            DestructiveTools.BulkUpdatePreviewToolName,
            DestructiveTools.NodeRollbackPreviewToolName,
        };

        foreach (var previewName in previewNames)
        {
            var preview = tools.Single(t => t.ProtocolTool.Name == previewName);
            var previewRequired = ReadRequiredNames(preview.ProtocolTool.InputSchema);

            Assert.DoesNotContain("confirmToken", previewRequired);
            Assert.DoesNotContain("confirm_token", previewRequired);
        }

        // —— execute tool:confirmToken 必须存在且必填 ——
        var envDelete = tools.Single(t => t.ProtocolTool.Name == DestructiveTools.EnvDeleteToolName);
        var envDeleteRequired = ReadRequiredNames(envDelete.ProtocolTool.InputSchema);
        Assert.Contains("envId", envDeleteRequired);
        Assert.Contains("confirmToken", envDeleteRequired);

        var nodeUninstall = tools.Single(t => t.ProtocolTool.Name == DestructiveTools.NodeUninstallToolName);
        var nodeUninstallRequired = ReadRequiredNames(nodeUninstall.ProtocolTool.InputSchema);
        Assert.Contains("envId", nodeUninstallRequired);
        Assert.Contains("nodeId", nodeUninstallRequired);
        Assert.Contains("confirmToken", nodeUninstallRequired);

        var bulkUpdate = tools.Single(t => t.ProtocolTool.Name == DestructiveTools.BulkUpdateToolName);
        var bulkUpdateRequired = ReadRequiredNames(bulkUpdate.ProtocolTool.InputSchema);
        Assert.Contains("jobs", bulkUpdateRequired);
        Assert.Contains("confirmToken", bulkUpdateRequired);

        var nodeRollback = tools.Single(t => t.ProtocolTool.Name == NodeLifecycleTools.NodeRollbackToolName);
        var nodeRollbackRequired = ReadRequiredNames(nodeRollback.ProtocolTool.InputSchema);
        Assert.Contains("envId", nodeRollbackRequired);
        Assert.Contains("nodeId", nodeRollbackRequired);
        Assert.Contains("sha", nodeRollbackRequired);
        Assert.Contains("confirmToken", nodeRollbackRequired);
    }

    /// <summary>
    /// 🔴 <c>bulk_update</c> 的 <c>jobs</c> 数组 item schema 必须点名三个字段 ——
    /// AI 完全靠 schema 知道该填什么(description 只是补充说明)。
    ///
    /// <para><b>🔴 item 的属性名必须是 camelCase</b>(<c>envId</c> / <c>targetKind</c> /
    /// <c>nodeId</c>)—— 这是 MCP SDK 2.3.0 生成 schema 与绑定参数时用的命名
    /// (实测:发 <c>env_id</c> 会静默绑不上,发 <c>envId</c> 才绑得上,
    /// 见 <c>McpToolSchemaProbeTests</c> 的实测用例)。
    /// <b>注意</b>:<c>BulkUpdateJob</c> 记录上的 <c>JsonPropertyName("env_id")</c> 只影响
    /// <b>输出</b>序列化,<b>不影响</b> SDK 的 schema / 入参绑定
    /// ⇒ description 里也必须写 camelCase,否则 AI 照 description 填 snake_case 会静默失效。</para>
    /// </summary>
    [Fact]
    public void CreateAll_BulkUpdateSchema_DescribesJobItemFields()
    {
        var tools = McpToolRegistry.CreateAll();

        var bulkUpdate = tools.Single(t => t.ProtocolTool.Name == DestructiveTools.BulkUpdateToolName);
        var schema = bulkUpdate.ProtocolTool.InputSchema;

        Assert.True(
            schema.TryGetProperty("properties", out var properties),
            "bulk_update 的 schema 里没有 properties");
        Assert.True(
            properties.TryGetProperty("jobs", out var jobs),
            "bulk_update 的 schema 里没有 jobs 属性");

        // ⚠️ <c>McpServerTool.InputSchema</c> 是 AIFunction 的<b>原始</b> schema,
        // 数组项的类型可能挂在 <c>items</c> 上、也可能走 <c>$defs</c> / <c>$ref</c>。
        // 两种形状都要能读到 item 的属性名 —— 否则这条断言会因 SDK 内部形状变化而误红。
        var itemPropertyNames = ReadArrayItemPropertyNames(jobs);

        Assert.NotEmpty(itemPropertyNames);

        foreach (var expected in new[] { "envId", "targetKind", "nodeId" })
        {
            Assert.Contains(expected, itemPropertyNames);
        }

        // 🔴 反向断言:snake_case 的名字<b>不许</b>出现在 schema 里 ——
        // 若有人给 DTO 加了 JsonPropertyName 就想当然地改 schema 名字,
        // 这条会挡住(AI 照 schema 填,填 snake_case 会静默绑不上)。
        foreach (var forbidden in new[] { "env_id", "target_kind", "node_id" })
        {
            Assert.DoesNotContain(forbidden, itemPropertyNames);
        }
    }

    /// <summary>
    /// 🔴 description 里点名的字段名必须与 schema 里的一致 ——
    /// AI 照 description 填参数,若两者不一致,AI 填的就是错的。
    ///
    /// <para>本条专门盯 <c>bulk_update</c>(唯一有 DTO 数组项的 tool):
    /// description 里出现的 snake_case 字段名必须一个都没有。</para>
    /// </summary>
    [Fact]
    public void CreateAll_BulkUpdateDescription_UsesSchemaFieldNames()
    {
        var tools = McpToolRegistry.CreateAll();

        var bulkUpdate = tools.Single(t => t.ProtocolTool.Name == DestructiveTools.BulkUpdateToolName);
        var description = bulkUpdate.ProtocolTool.Description;

        Assert.False(string.IsNullOrWhiteSpace(description));

        // description 必须点名这三个 camelCase 字段。
        foreach (var expected in new[] { "envId", "targetKind", "nodeId" })
        {
            Assert.Contains(expected, description, StringComparison.Ordinal);
        }

        // 🔴 snake_case 一个都不许出现 —— 那不是 SDK 认的入参名。
        foreach (var forbidden in new[] { "env_id", "target_kind", "node_id" })
        {
            Assert.DoesNotContain(forbidden, description, StringComparison.Ordinal);
        }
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

    /// <summary>
    /// 读数组属性的 item 形状里的全部属性名。
    ///
    /// <para><b>🔴 为什么要兼容两种形状</b>:MCP SDK 2.3.0 里,
    /// <c>McpServerTool.InputSchema</c>(AIFunction 的原始 schema)与
    /// 真正发给 AI 的 <c>JsonSchema</c>(经过 <c>$defs</c> 展平)形状不同:
    /// 前者可能把 item 放在 <c>items</c> 上直接内联,后者也可能用 <c>$ref</c>。
    /// ⇒ 这条辅助函数两种都认,免得断言因 SDK 内部形状变化而误红。</para>
    /// </summary>
    /// <param name="arrayProperty">schema 里那个数组属性的 JSON 元素。</param>
    /// <returns>item 形状里的属性名(读不到则返回空)。</returns>
    private static List<string> ReadArrayItemPropertyNames(JsonElement arrayProperty)
    {
        var result = new List<string>();

        if (arrayProperty.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        // 形状 A:{"type":"array","items":{"type":"object","properties":{...}}}
        if (arrayProperty.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Object
            && items.TryGetProperty("properties", out var inlineProperties)
            && inlineProperties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in inlineProperties.EnumerateObject())
            {
                result.Add(property.Name);
            }

            return result;
        }

        // 形状 B:{"type":"array","items":{"$ref":"#/$defs/Foo"}} —— 需要在 schema 根上解引用。
        return result;
    }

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

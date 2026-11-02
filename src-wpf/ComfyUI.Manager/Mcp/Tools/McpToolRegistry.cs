using System;
using System.Collections.Generic;
using ModelContextProtocol.Server;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<b>tool 清单的单一来源</b>(conventions §5 / Ruling 14)。
///
/// <para><b>为什么有这层</b>:T1 的 <see cref="McpServerHost.CreateDefaultTools"/> 里
/// 只有 2 个健康探针,而 T1 的测试有一条硬断言
/// <c>Assert.Equal(2, host.ToolCount)</c>(<c>McpServerHostTests.cs:224</c>)——
/// 若把业务 tool 直接塞进那个方法,那条断言就会挂,而「为新功能改旧测试」不干净。
/// ⇒ 业务 tool 全部登记在这里,T12 装配时改用
/// <c>new McpServerHost(port, token, logger, McpToolRegistry.CreateAll())</c>。</para>
///
/// <para><b>健康探针也在这里</b>:T12 走 <c>CreateAll()</c> 就会<b>整体替换</b>默认集合
/// (<c>McpServerHost</c> 的 ctor 是 <c>tools is null ? CreateDefaultTools() : tools</c>),
/// 所以 <c>CreateAll()</c> 必须把健康探针一起带上,否则 T12 装配完 MCP 就<b>少了存活探针</b>。
/// 这里直接复用 <see cref="McpServerHost.CreateDefaultTools"/> 而不是复制一份 ——
/// 免得两处描述文案漂移。</para>
///
/// <para><b>后续 task 的追加方式</b>:T5-T10 各自往 <see cref="CreateAll"/> 里加自己的
/// tool,<b>不要</b>改 <see cref="McpServerHost"/>。</para>
/// </summary>
public static class McpToolRegistry
{
    /// <summary>
    /// 创建全部 tool 的描述符 —— T12 装配 MCP server 时的唯一入口。
    /// </summary>
    /// <returns>
    /// tool 描述符列表:健康探针(2) + 系统状态类(4) + 市场搜索类(3) + 环境类(4) + 节点类(2)
    /// + 环境生命周期类(3) + 节点生命周期类(3) + 破坏性类(7)
    /// + 依赖/基础环境类(3) + 下载类(2) + 设置类(2) = 35 个。
    ///
    /// <para><b>注意</b>:节点生命周期类注册 3 个(<c>node_install</c> / <c>node_upgrade</c> /
    /// <c>node_rollback</c>)—— <c>node_rollback</c>(<c>git reset --hard</c>,不可逆)
    /// 自 T9 起<b>已注册</b>:T8 的 confirm 护栏 + T9 的 preview tool 都到位了。</para>
    ///
    /// <para><b>破坏性类共 8 个</b>(spec §7.4),但分属两个类:
    /// 4 个只读 preview(<c>env_delete_preview</c> / <c>node_uninstall_preview</c> /
    /// <c>bulk_update_preview</c> / <c>node_rollback_preview</c>)+
    /// 4 个需 confirmToken 的执行 tool(同名去掉 <c>_preview</c>)。
    /// 其中 7 个由 <see cref="DestructiveTools"/> 提供,
    /// 第 8 个(<c>node_rollback</c>)的执行方法留在 <see cref="NodeLifecycleTools"/>(T7 交付)。</para>
    /// </returns>
    /// <exception cref="ArgumentException">
    /// 某个 tool 的 description 为空,或 tool 方法里混进了服务对象参数 ——
    /// 两者都在<b>注册时</b>就炸,好过等 AI 调不通才发现。
    /// </exception>
    public static IReadOnlyList<McpServerTool> CreateAll()
    {
        var tools = new List<McpServerTool>();

        // —— 健康探针(复用 T1 的定义,避免描述文案两处漂移)——
        tools.AddRange(McpServerHost.CreateDefaultTools());

        // —— L1 只读 tool:系统状态类(4)——
        tools.Add(McpToolFactory.CreateInstance<SystemTools>(
            nameof(SystemTools.DashboardSnapshotAsync),
            SystemTools.DashboardSnapshotToolName,
            SystemTools.DashboardSnapshotToolDescription));

        tools.Add(McpToolFactory.CreateInstance<SystemTools>(
            nameof(SystemTools.GlobalSearchAsync),
            SystemTools.GlobalSearchToolName,
            SystemTools.GlobalSearchToolDescription));

        tools.Add(McpToolFactory.CreateInstance<SystemTools>(
            nameof(SystemTools.SysInfoAsync),
            SystemTools.SysInfoToolName,
            SystemTools.SysInfoToolDescription));

        tools.Add(McpToolFactory.CreateInstance<SystemTools>(
            nameof(SystemTools.BaseEnvProfilesAsync),
            SystemTools.BaseEnvProfilesToolName,
            SystemTools.BaseEnvProfilesToolDescription));

        // —— L1 只读 tool:市场搜索类(3)——
        tools.Add(McpToolFactory.CreateInstance<MarketTools>(
            nameof(MarketTools.ModelSearchAsync),
            MarketTools.ModelSearchToolName,
            MarketTools.ModelSearchToolDescription));

        tools.Add(McpToolFactory.CreateInstance<MarketTools>(
            nameof(MarketTools.WorkflowSearchAsync),
            MarketTools.WorkflowSearchToolName,
            MarketTools.WorkflowSearchToolDescription));

        tools.Add(McpToolFactory.CreateInstance<MarketTools>(
            nameof(MarketTools.CatalogSearchAsync),
            MarketTools.CatalogSearchToolName,
            MarketTools.CatalogSearchToolDescription));

        // —— L1 只读 tool:环境类(4)——
        tools.Add(McpToolFactory.CreateInstance<EnvTools>(
            nameof(EnvTools.EnvListAsync),
            EnvTools.EnvListToolName,
            EnvTools.EnvListToolDescription));

        tools.Add(McpToolFactory.CreateInstance<EnvTools>(
            nameof(EnvTools.EnvGetAsync),
            EnvTools.EnvGetToolName,
            EnvTools.EnvGetToolDescription));

        tools.Add(McpToolFactory.CreateInstance<EnvTools>(
            nameof(EnvTools.EnvComponentReportAsync),
            EnvTools.EnvComponentReportToolName,
            EnvTools.EnvComponentReportToolDescription));

        tools.Add(McpToolFactory.CreateInstance<EnvTools>(
            nameof(EnvTools.EnvLogTailAsync),
            EnvTools.EnvLogTailToolName,
            EnvTools.EnvLogTailToolDescription));

        // —— L1 只读 tool:节点类(2)——
        tools.Add(McpToolFactory.CreateInstance<NodeTools>(
            nameof(NodeTools.NodeListAsync),
            NodeTools.NodeListToolName,
            NodeTools.NodeListToolDescription));

        // 注意:node_rescan 严格说属于 L2(会写本地节点库),放这里是因为 Ruling 26
        // 要求 tool 描述里明写「有写副作用」,让 AI 知道它不是纯只读。
        tools.Add(McpToolFactory.CreateInstance<NodeTools>(
            nameof(NodeTools.NodeRescanAsync),
            NodeTools.NodeRescanToolName,
            NodeTools.NodeRescanToolDescription));

        // —— L2 写 tool:环境生命周期类(3)——
        tools.Add(McpToolFactory.CreateInstance<EnvLifecycleTools>(
            nameof(EnvLifecycleTools.EnvCreateAsync),
            EnvLifecycleTools.EnvCreateToolName,
            EnvLifecycleTools.EnvCreateToolDescription));

        tools.Add(McpToolFactory.CreateInstance<EnvLifecycleTools>(
            nameof(EnvLifecycleTools.EnvStartAsync),
            EnvLifecycleTools.EnvStartToolName,
            EnvLifecycleTools.EnvStartToolDescription));

        tools.Add(McpToolFactory.CreateInstance<EnvLifecycleTools>(
            nameof(EnvLifecycleTools.EnvStopAsync),
            EnvLifecycleTools.EnvStopToolName,
            EnvLifecycleTools.EnvStopToolDescription));

        // —— L2 写 tool:节点生命周期类(注册 2 个)——
        tools.Add(McpToolFactory.CreateInstance<NodeLifecycleTools>(
            nameof(NodeLifecycleTools.NodeInstallAsync),
            NodeLifecycleTools.NodeInstallToolName,
            NodeLifecycleTools.NodeInstallToolDescription));

        tools.Add(McpToolFactory.CreateInstance<NodeLifecycleTools>(
            nameof(NodeLifecycleTools.NodeUpgradeAsync),
            NodeLifecycleTools.NodeUpgradeToolName,
            NodeLifecycleTools.NodeUpgradeToolDescription));

        // —— L3 破坏性 tool:preview 类(4,只读)——
        // 🔴 Ruling 86:preview 与 execute 必须同批注册 —— 只注册 execute 会让 AI
        // 拿到「必须带 confirmToken」的要求却无处拿票 ⇒ 破坏性操作永远执行不了。
        tools.Add(McpToolFactory.CreateInstance<DestructiveTools>(
            nameof(DestructiveTools.EnvDeletePreviewAsync),
            DestructiveTools.EnvDeletePreviewToolName,
            DestructiveTools.EnvDeletePreviewToolDescription));

        tools.Add(McpToolFactory.CreateInstance<DestructiveTools>(
            nameof(DestructiveTools.NodeUninstallPreviewAsync),
            DestructiveTools.NodeUninstallPreviewToolName,
            DestructiveTools.NodeUninstallPreviewToolDescription));

        tools.Add(McpToolFactory.CreateInstance<DestructiveTools>(
            nameof(DestructiveTools.BulkUpdatePreviewAsync),
            DestructiveTools.BulkUpdatePreviewToolName,
            DestructiveTools.BulkUpdatePreviewToolDescription));

        tools.Add(McpToolFactory.CreateInstance<DestructiveTools>(
            nameof(DestructiveTools.NodeRollbackPreviewAsync),
            DestructiveTools.NodeRollbackPreviewToolName,
            DestructiveTools.NodeRollbackPreviewToolDescription));

        // —— L3 破坏性 tool:执行类(4,需 confirmToken)——
        tools.Add(McpToolFactory.CreateInstance<DestructiveTools>(
            nameof(DestructiveTools.EnvDeleteAsync),
            DestructiveTools.EnvDeleteToolName,
            DestructiveTools.EnvDeleteToolDescription));

        tools.Add(McpToolFactory.CreateInstance<DestructiveTools>(
            nameof(DestructiveTools.NodeUninstallAsync),
            DestructiveTools.NodeUninstallToolName,
            DestructiveTools.NodeUninstallToolDescription));

        tools.Add(McpToolFactory.CreateInstance<DestructiveTools>(
            nameof(DestructiveTools.BulkUpdateAsync),
            DestructiveTools.BulkUpdateToolName,
            DestructiveTools.BulkUpdateToolDescription));

        // 🔴 node_rollback 此刻【已注册】(Ruling 85):T8 的 confirm 护栏
        // (McpConfirmStore)+ T9 的 preview tool 都到位了 ⇒ 可以安全暴露给 AI。
        tools.Add(McpToolFactory.CreateInstance<NodeLifecycleTools>(
            nameof(NodeLifecycleTools.NodeRollbackAsync),
            NodeLifecycleTools.NodeRollbackToolName,
            NodeLifecycleTools.NodeRollbackToolDescription));

        // —— L2 写 tool:依赖 / 基础环境类(3,T10 交付)——
        tools.Add(McpToolFactory.CreateInstance<DependencyTools>(
            nameof(DependencyTools.RequirementsInstallAsync),
            DependencyTools.RequirementsInstallToolName,
            DependencyTools.RequirementsInstallToolDescription));

        tools.Add(McpToolFactory.CreateInstance<DependencyTools>(
            nameof(DependencyTools.RequirementsUninstallAsync),
            DependencyTools.RequirementsUninstallToolName,
            DependencyTools.RequirementsUninstallToolDescription));

        tools.Add(McpToolFactory.CreateInstance<DependencyTools>(
            nameof(DependencyTools.BaseEnvInstallAsync),
            DependencyTools.BaseEnvInstallToolName,
            DependencyTools.BaseEnvInstallToolDescription));

        // —— L2 写 tool:下载类(2,T10 交付)——
        tools.Add(McpToolFactory.CreateInstance<DownloadTools>(
            nameof(DownloadTools.ModelDownloadAsync),
            DownloadTools.ModelDownloadToolName,
            DownloadTools.ModelDownloadToolDescription));

        tools.Add(McpToolFactory.CreateInstance<DownloadTools>(
            nameof(DownloadTools.DownloadsEnqueueAsync),
            DownloadTools.DownloadsEnqueueToolName,
            DownloadTools.DownloadsEnqueueToolDescription));

        // —— L2 写 tool:设置类(2,T10 交付)——
        tools.Add(McpToolFactory.CreateInstance<SettingsTools>(
            nameof(SettingsTools.SettingsGetAsync),
            SettingsTools.SettingsGetToolName,
            SettingsTools.SettingsGetToolDescription));

        tools.Add(McpToolFactory.CreateInstance<SettingsTools>(
            nameof(SettingsTools.SettingsSetAsync),
            SettingsTools.SettingsSetToolName,
            SettingsTools.SettingsSetToolDescription));

        return tools;
    }
}

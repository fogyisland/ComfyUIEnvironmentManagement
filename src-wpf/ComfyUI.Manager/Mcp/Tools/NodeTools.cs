using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-01) T5:<b>L1 只读 tool —— 节点类</b>(2 个:
/// <c>node_list</c> / <c>node_rescan</c>)。
///
/// <para><b>形状</b>(conventions §1 / Ruling 12):非静态 <c>sealed</c> 类 + <b>构造注入</b> +
/// 公开实例方法。依赖全走构造函数 ⇒ 服务对象不会进 JSON schema。</para>
///
/// <para><b>依赖选型</b>(Ruling 24):
/// <list type="bullet">
/// <item><description>环境 / 节点查询走<b>接口</b> <see cref="IEnvironmentRepository"/> /
/// <see cref="INodeRepository"/>(可 Moq);具体 repository 是 <c>sealed</c> 且方法非 virtual。</description></item>
/// <item><description>重扫走 <see cref="NodeOperations"/> —— 它<b>非 sealed</b> 且
/// <c>RescanAsync</c> 是 <c>virtual</c> ⇒ 按 Ruling 17 的判定标准<b>不需要端口/适配器</b>,
/// 直接依赖即可(测试里派生替身,不真跑 git)。</description></item>
/// </list></para>
///
/// <para><b>⚠️ node_rescan 有写副作用</b>(Ruling 26):它会重扫 <c>custom_nodes/</c> 并
/// <b>写本地节点数据库</b>,所以严格说属于 L2 —— 但本 task 仍然把它放在 L1 批次里,
/// 前提是 tool 描述里<b>明写</b>「有写副作用」,让 AI 知道这个 tool 不是纯只读。</para>
///
/// <para><b>环境不存在 ⇒ ENV_NOT_FOUND</b>:<see cref="NodeOperations.RescanAsync"/> 本身
/// 对不存在的环境只返回空数组(不抛),所以「环境不存在」必须在 tool 层先查出来,
/// 否则 AI 会把「环境没有」误读成「环境里没节点」。</para>
/// </summary>
public sealed class NodeTools
{
    /// <summary>节点列表 tool 名。</summary>
    public const string NodeListToolName = "node_list";

    /// <summary>节点列表 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string NodeListToolDescription =
        "列出指定环境已扫描到的自定义节点(只读)。"
        + "参数:envId(必填,环境 id)。"
        + "返回 JSON 字符串,是节点数组,每项含:id、package、package_path、version、author、status、"
        + "source、repository_url、last_scanned_at、locked、class_mappings(类映射数组)。"
        + "环境不存在时返回错误码 ENV_NOT_FOUND。";

    /// <summary>节点重扫 tool 名。</summary>
    public const string NodeRescanToolName = "node_rescan";

    /// <summary>
    /// 节点重扫 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para>Ruling 26:<b>必须</b>包含「有写副作用」这五个字 —— 这个 tool 会写本地节点库,
    /// 不是纯只读,AI 决策前要知道。</para>
    /// </summary>
    public const string NodeRescanToolDescription =
        "重新扫描指定环境的 custom_nodes 目录并更新本地节点数据库(有写副作用)。"
        + "参数:envId(必填,环境 id)。"
        + "返回 JSON 字符串,含:custom_nodes(被扫描的 custom_nodes 目录路径)、count(本次扫描到的节点数)、"
        + "nodes(节点数组,每项含 id / package / package_path / version / author / status / source / "
        + "repository_url / last_scanned_at / locked / class_mappings)。"
        + "环境不存在时返回错误码 ENV_NOT_FOUND。";

    private readonly IEnvironmentRepository _envRepo;
    private readonly INodeRepository _nodeRepo;
    private readonly NodeOperations _nodeOperations;

    /// <summary>
    /// 构造被测/被调用的 tool 实例。
    /// </summary>
    /// <param name="envRepo">环境仓库(接口)。</param>
    /// <param name="nodeRepo">节点仓库(接口)。</param>
    /// <param name="nodeOperations">节点操作服务(非 sealed + virtual ⇒ 可派生替身)。</param>
    public NodeTools(
        IEnvironmentRepository envRepo,
        INodeRepository nodeRepo,
        NodeOperations nodeOperations)
    {
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _nodeRepo = nodeRepo ?? throw new ArgumentNullException(nameof(nodeRepo));
        _nodeOperations = nodeOperations ?? throw new ArgumentNullException(nameof(nodeOperations));
    }

    /// <summary>
    /// 列出环境里已扫描到的自定义节点。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>节点数组的 JSON 字符串(没扫到节点 ⇒ 空数组,不是错误)。</returns>
    public Task<string> NodeListAsync(string envId, CancellationToken ct = default)
        => McpToolRunner.RunAsync(() =>
        {
            ct.ThrowIfCancellationRequested();

            var id = RequireEnvId(envId);
            _ = RequireEnv(id);

            var items = _nodeRepo.ListByEnv(id)
                .Select(NodeItem.From)
                .ToList();

            return Task.FromResult(JsonSerializer.Serialize(items, McpToolRunner.JsonOpts));
        }, ct);

    /// <summary>
    /// 重新扫描环境的 <c>custom_nodes/</c> 目录并更新本地节点数据库。
    ///
    /// <para><b>有写副作用</b> —— 会写节点库;环境不存在 ⇒ <c>ENV_NOT_FOUND</c>。</para>
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>扫描结果的 JSON 字符串。</returns>
    public Task<string> NodeRescanAsync(string envId, CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            var id = RequireEnvId(envId);
            var env = RequireEnv(id);

            var scanned = await _nodeOperations.RescanAsync(id, ct).ConfigureAwait(false);
            var nodes = (scanned ?? Array.Empty<ScannedNode>())
                .Select(NodeItem.From)
                .ToList();

            var dto = new NodeRescanItem(
                id,
                env.CustomNodesPath ?? string.Empty,
                nodes.Count,
                nodes);

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    // —— 内部实现 ————————————————————————————————————————————————

    /// <summary>
    /// 校验 <paramref name="envId"/> —— 空串 / 空白算「没给参数」(INVALID_ARGUMENT),
    /// 不是「没找到」(ENV_NOT_FOUND)。
    /// </summary>
    private static string RequireEnvId(string envId)
    {
        var id = (envId ?? string.Empty).Trim();
        if (id.Length == 0)
        {
            throw new ArgumentException("envId 不能为空 —— 请提供环境 id", nameof(envId));
        }

        return id;
    }

    /// <summary>取环境 —— 不存在则抛 <c>ENV_NOT_FOUND</c>。</summary>
    private Models.Environment RequireEnv(string envId)
        => _envRepo.Get(envId)
           ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {envId} 不存在");
}

/// <summary>
/// v1.0.0.x (2026-11-01) T5:节点项的<b>对外 JSON 形状</b>(AI 面向的扁平 DTO)。
///
/// <para>领域模型 <see cref="ScannedNode"/> 本身已经带 snake_case 的
/// <see cref="JsonPropertyNameAttribute"/>,但这里仍然显式投影 —— 一是字段取舍可控
/// (<c>description</c> 可能很长,没必要塞给 AI),二是把对外契约钉死在一个文件里。</para>
/// </summary>
/// <param name="Id">节点 id。</param>
/// <param name="Package">包名(节点目录名)。</param>
/// <param name="PackagePath">节点目录路径。</param>
/// <param name="Version">版本。</param>
/// <param name="Author">作者。</param>
/// <param name="Status">状态。</param>
/// <param name="Source">来源(env / download 等)。</param>
/// <param name="RepositoryUrl">仓库地址。</param>
/// <param name="LastScannedAt">上次扫描时间。</param>
/// <param name="Locked">是否锁定(锁定的不参与更新)。</param>
/// <param name="ClassMappings">类映射列表。</param>
public sealed record NodeItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("package")] string Package,
    [property: JsonPropertyName("package_path")] string PackagePath,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("author")] string? Author,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("repository_url")] string? RepositoryUrl,
    [property: JsonPropertyName("last_scanned_at")] string? LastScannedAt,
    [property: JsonPropertyName("locked")] bool Locked,
    [property: JsonPropertyName("class_mappings")] IReadOnlyList<string> ClassMappings)
{
    /// <summary>从领域模型投影成对外 DTO。</summary>
    public static NodeItem From(ScannedNode node) => new(
        node.Id ?? string.Empty,
        node.Package ?? string.Empty,
        node.PackagePath ?? string.Empty,
        node.Version,
        node.Author,
        node.Status ?? string.Empty,
        node.Source ?? string.Empty,
        node.RepositoryUrl,
        node.LastScannedAt,
        node.Locked,
        (node.ClassMappings ?? new List<string>()).ToList());
}

/// <summary>
/// v1.0.0.x (2026-11-01) T5:节点重扫结果的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="EnvId">被扫描的环境 id。</param>
/// <param name="CustomNodes">被扫描的 custom_nodes 目录路径。</param>
/// <param name="Count">本次扫描到的节点数。</param>
/// <param name="Nodes">节点数组。</param>
public sealed record NodeRescanItem(
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("custom_nodes")] string CustomNodes,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("nodes")] IReadOnlyList<NodeItem> Nodes);

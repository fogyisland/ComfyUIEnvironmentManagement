using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<b>L1 只读 tool —— 系统状态类</b>(4 个)。
///
/// <para><b>形状</b>(conventions §1 / Ruling 12):非静态类 + <b>构造注入</b> + 公开实例方法。
/// 依赖走构造函数 ⇒ 服务对象<b>不会</b>被 SDK 序列化进 JSON schema(AI 看不到它们),
/// 也让单元测试可以直接 <c>new SystemTools(fake, ...)</c> 调用,不搭 DI 容器。</para>
///
/// <para><b>错误出口</b>:方法体不自己写 try/catch,统一交给
/// <see cref="McpToolRunner.RunAsync"/> —— 异常被映射成
/// <c>{"error":{"code":"...","message":"..."}}</c> 交给 AI,stack trace 不会外泄。</para>
///
/// <para><b>只读</b>:本类<b>不做任何写操作</b> —— 不建环境、不装节点、不改设置。</para>
/// </summary>
public sealed class SystemTools
{
    /// <summary>仪表盘快照 tool 名。</summary>
    public const string DashboardSnapshotToolName = "dashboard_snapshot";

    /// <summary>仪表盘快照 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string DashboardSnapshotToolDescription =
        "取当前仪表盘快照(只读)。无需参数。返回 JSON 字符串,含环境总数与运行中/已停止/未部署数、"
        + "节点总数、本地节点数、模型市场与工作流市场条目数、GitHub 最新 release 与 release 列表、"
        + "最近更新日志(changelog)条目、最近 5 条操作记录、快照时间戳。"
        + "用途:回答「现在环境状态如何 / 有多少节点 / 最新版本是几号」这类问题。";

    /// <summary>全局搜索 tool 名。</summary>
    public const string GlobalSearchToolName = "global_search";

    /// <summary>全局搜索 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string GlobalSearchToolDescription =
        "全局搜索(只读):在环境、节点、设置分区、命令四类目标里按关键词查找。"
        + "参数:query(必填,非空关键词,大小写与分隔符不敏感);"
        + "maxResults(可选,默认 20,上限 200,超出范围会返回错误)。"
        + "返回 JSON 字符串,是命中项数组,每项含命中目标的类型(kind)、显示名(displayName)、"
        + "副标题(subtitle)、相关度分数(score)与可跳转的目标信息(target,含 envId / nodeId / commandName / sectionKey)。"
        + "用途:AI 不知道某个环境/节点叫什么时,先用它把名字找出来。";

    /// <summary>系统信息 tool 名。</summary>
    public const string SysInfoToolName = "sysinfo";

    /// <summary>系统信息 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string SysInfoToolDescription =
        "采集本机系统状态(只读):操作系统版本与 build 号、CPU 型号与核心数、总内存与可用内存、"
        + "各磁盘盘符与容量/剩余空间、GPU 列表(型号/驱动/显存)、CUDA 版本、采集时间。"
        + "无需参数。返回 JSON 字符串。"
        + "用途:回答「这台机器有没有 N 卡 / 显存多少 / 磁盘还剩多大」这类问题。"
        + "注意:未装 NVIDIA 驱动或 nvidia-smi 时,Gpus 为空数组且 CudaVersion 为 null(这是正常状态,不是错误)。";

    /// <summary>基础环境 profile tool 名。</summary>
    public const string BaseEnvProfilesToolName = "base_env_profiles";

    /// <summary>基础环境 profile tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string BaseEnvProfilesToolDescription =
        "列出可用的基础环境(BED)profile(只读):创建新环境时可选的 PyTorch + CUDA 组合。"
        + "无需参数。返回 JSON 字符串,是 profile 数组,每项含 id、名称、描述、"
        + "PyTorch 版本(torchVersion)、CUDA 版本(cudaVersion)、发布通道(channel: stable / nightly)"
        + "与要装的 pip 包列表(packages)。"
        + "用途:回答「能装哪个 torch 版本 / 这个环境该选什么 CUDA」这类问题。";

    private readonly IDashboardService _dashboard;
    private readonly IGlobalSearchService _globalSearch;
    private readonly SystemInfoCollector _systemInfo;
    private readonly BaseEnvProfileLoader _baseEnvProfiles;

    /// <summary>
    /// 构造 SystemTools。
    /// </summary>
    /// <param name="dashboard">仪表盘聚合服务(取环境/节点/release 快照)。</param>
    /// <param name="globalSearch">全局搜索服务(建索引 + 评分查询)。</param>
    /// <param name="systemInfo">系统状态收集器(OS / CPU / 内存 / 磁盘 / GPU / CUDA)。</param>
    /// <param name="baseEnvProfiles">基础环境 profile 加载器(torch/CUDA 预设)。</param>
    public SystemTools(
        IDashboardService dashboard,
        IGlobalSearchService globalSearch,
        SystemInfoCollector systemInfo,
        BaseEnvProfileLoader baseEnvProfiles)
    {
        _dashboard = dashboard ?? throw new ArgumentNullException(nameof(dashboard));
        _globalSearch = globalSearch ?? throw new ArgumentNullException(nameof(globalSearch));
        _systemInfo = systemInfo ?? throw new ArgumentNullException(nameof(systemInfo));
        _baseEnvProfiles = baseEnvProfiles ?? throw new ArgumentNullException(nameof(baseEnvProfiles));
    }

    /// <summary>
    /// 取仪表盘快照 —— 返回 JSON 文本。
    /// </summary>
    /// <param name="ct">取消令牌;已取消时抛 <see cref="OperationCanceledException"/>(取消不是错误)。</param>
    public Task<string> DashboardSnapshotAsync(CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await _dashboard.GetSnapshotAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(snapshot, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 全局搜索 —— 返回 JSON 文本(命中项数组)。
    /// </summary>
    /// <param name="query">搜索关键词,必填且非空白。</param>
    /// <param name="maxResults">最多返回多少条,默认 20,上限 200。</param>
    /// <param name="ct">取消令牌。</param>
    public Task<string> GlobalSearchAsync(string query, int maxResults = 20, CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var trimmed = query?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                throw new ArgumentException("query 不能为空 —— 请提供要搜索的关键词", nameof(query));
            }

            if (maxResults is < 1 or > 200)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxResults), maxResults, "maxResults 必须在 1-200 之间");
            }

            var index = await _globalSearch.BuildAsync(ct).ConfigureAwait(false);
            var hits = index.Query(trimmed, maxResults);
            return JsonSerializer.Serialize(hits, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 采集系统信息 —— 返回 JSON 文本。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    public Task<string> SysInfoAsync(CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var info = await _systemInfo.CollectAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(info, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 列出基础环境 profile —— 返回 JSON 文本(profile 数组)。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    public Task<string> BaseEnvProfilesAsync(CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var profiles = await _baseEnvProfiles.LoadAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(profiles, McpToolRunner.JsonOpts);
        }, ct);
}

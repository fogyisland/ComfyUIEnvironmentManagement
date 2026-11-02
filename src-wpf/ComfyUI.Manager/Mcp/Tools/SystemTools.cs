using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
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
/// <para><b>对外契约(fix round 1 / Ruling A)</b>:本类返回的<b>全部</b>是
/// <b>扁平 snake_case DTO</b>(见文件末尾的 DTO 定义),<b>不直接序列化领域模型</b>。
/// 原因:<b>description 就是 MCP 的对外契约</b> —— description 里点名的字段名必须
/// 真的存在于返回的 JSON 里,否则 AI 照着找会扑空。领域模型是 PascalCase + 嵌套
/// (如 <c>SearchResult</c> = <c>{"Entry":{"Id","Kind",...},"Score":N}</c>),
/// 直接序列化与 description 承诺的 <c>kind</c> / <c>score</c> 对不上。
/// 与市场类 tool(同样 snake_case 扁平 DTO)保持一致 ⇒ T5-T10 只需学一种形状。</para>
///
/// <para><b>只读</b>:本类<b>不做任何写操作</b> —— 不建环境、不装节点、不改设置。</para>
/// </summary>
public sealed class SystemTools
{
    /// <summary>仪表盘快照 tool 名。</summary>
    public const string DashboardSnapshotToolName = "dashboard_snapshot";

    /// <summary>仪表盘快照 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string DashboardSnapshotToolDescription =
        "取当前仪表盘快照(只读)。无需参数。返回 JSON 字符串,字段说明:"
        + "total_environments(环境总数)、running_environments / stopped_environments / undeployed_environments"
        + "(运行中 / 已停止 / 未装基础环境的环境数)、node_count(已扫描节点总数)、"
        + "local_node_count(本地节点目录扫到的节点数)、model_marketplace_count(模型市场条目数)、"
        + "workflow_marketplace_count(工作流市场条目数)、latest_release(最新 release tag,无则 null)、"
        + "github_release_failed(是否拉取 release 失败)、github_release_count(release 条数)、"
        + "release_url(release 页面地址)、releases(release 列表,每项含 tag_name / name / published_at / "
        + "html_url / is_prerelease)、changelog(最近更新条目,每项含 version / date / bullet_points)、"
        + "recent_operations(最近的操作记录,每项含 time / subsystem / message)、"
        + "last_changelog_sync(上次同步 changelog 的 UTC 时间)、snapshot_at(快照时刻)。"
        + "用途:回答「现在环境状态如何 / 有多少节点 / 最新版本是几号」这类问题。";

    /// <summary>全局搜索 tool 名。</summary>
    public const string GlobalSearchToolName = "global_search";

    /// <summary>全局搜索 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string GlobalSearchToolDescription =
        "全局搜索(只读):在环境、节点、设置分区、命令四类目标里按关键词查找。"
        + "参数:query(必填,非空关键词,大小写与分隔符不敏感);"
        + "maxResults(可选,默认 20,上限 200,超出范围会返回错误)。"
        + "返回 JSON 字符串,是命中项数组,每项含:kind(命中类型:Environment / Node / SettingsSection / Command)、"
        + "display_name(显示名)、subtitle(副标题数组)、score(相关度分数,越大越相关)、"
        + "env_id / node_id / command_name / section_key(跳转目标 —— 按 kind 只有其中一两个有值)。"
        + "用途:AI 不知道某个环境/节点叫什么时,先用它把名字找出来。";

    /// <summary>系统信息 tool 名。</summary>
    public const string SysInfoToolName = "sysinfo";

    /// <summary>系统信息 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string SysInfoToolDescription =
        "采集本机系统状态(只读)。无需参数。返回 JSON 字符串,字段说明:"
        + "os_version(操作系统版本)、os_build(系统 build 号)、cpu_name(CPU 型号)、cpu_cores(核心数)、"
        + "total_memory_bytes / available_memory_bytes(总内存 / 可用内存字节数)、"
        + "total_memory_display / available_memory_display(同上的人类可读形式)、"
        + "memory_usage_percent(内存占用百分比)、disks(磁盘数组,每项含 drive_letter / total_bytes / "
        + "available_bytes / total_display / available_display / usage_percent)、"
        + "gpus(GPU 数组,每项含 index / name / driver_version / memory_bytes / memory_display)、"
        + "cuda_version(CUDA 版本,无则 null)、collected_at(采集时刻)。"
        + "用途:回答「这台机器有没有 N 卡 / 显存多少 / 磁盘还剩多大」这类问题。"
        + "注意:未装 NVIDIA 驱动或 nvidia-smi 时,gpus 为空数组且 cuda_version 为 null(这是正常状态,不是错误)。";

    /// <summary>基础环境 profile tool 名。</summary>
    public const string BaseEnvProfilesToolName = "base_env_profiles";

    /// <summary>基础环境 profile tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string BaseEnvProfilesToolDescription =
        "列出可用的基础环境(BED)profile(只读):创建新环境时可选的 PyTorch + CUDA 组合。"
        + "无需参数。返回 JSON 字符串,是 profile 数组,每项含:id、name(名称)、description(描述)、"
        + "torch_version(PyTorch 版本)、cuda_version(CUDA 版本)、cuda_variant(CUDA 变体)、"
        + "channel(发布通道:stable / nightly)、packages(要装的 pip 包列表)、extra_args(额外 pip 参数)。"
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
    /// 取仪表盘快照 —— 返回 JSON 文本(扁平 snake_case DTO)。
    /// </summary>
    /// <param name="ct">取消令牌;已取消时抛 <see cref="OperationCanceledException"/>(取消不是错误)。</param>
    public Task<string> DashboardSnapshotAsync(CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            var snapshot = await _dashboard.GetSnapshotAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(ProjectDashboard(snapshot), McpToolRunner.JsonOpts);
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
            var items = hits.Select(ProjectSearchHit).ToList();
            return JsonSerializer.Serialize(items, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 采集系统信息 —— 返回 JSON 文本(扁平 snake_case DTO)。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    public Task<string> SysInfoAsync(CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            var info = await _systemInfo.CollectAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(ProjectSystemInfo(info), McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 列出基础环境 profile —— 返回 JSON 文本(profile 数组)。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    public Task<string> BaseEnvProfilesAsync(CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            var profiles = await _baseEnvProfiles.LoadAsync(ct).ConfigureAwait(false);
            var items = profiles.Select(ProjectBaseEnvProfile).ToList();
            return JsonSerializer.Serialize(items, McpToolRunner.JsonOpts);
        }, ct);

    // —— 领域模型 → AI 面向 DTO 的投影 ————————————————————————————————
    //
    // 投影规则(fix round 1 / Ruling A):
    //  ① 字段名一律 snake_case,且用显式 JsonPropertyName 写死 —— 不依赖全局命名策略;
    //  ② 不带领域模型上带 [JsonIgnore] 的字段(那些是给 XAML 绑定用的,不是 JSON 契约);
    //  ③ 剔掉纯内部字段(SearchResult.NormalizedTokens / KindPriority 是给排序用的);
    //  ④ 剔掉本机绝对路径(DashboardSnapshot.StagingPath 是本机 exe 路径,对 AI 无用且泄漏本机布局)。

    /// <summary><c>DashboardSnapshot</c> → DTO。</summary>
    private static DashboardStateItem ProjectDashboard(DashboardSnapshot snapshot)
    {
        var counts = snapshot.EnvironmentCounts;
        return new DashboardStateItem(
            TotalEnvironments: snapshot.TotalEnvironments,
            RunningEnvironments: counts.Running,
            StoppedEnvironments: counts.Stopped,
            UndeployedEnvironments: counts.Undeployed,
            NodeCount: snapshot.NodeCount,
            LocalNodeCount: snapshot.LocalNodeCount,
            ModelMarketplaceCount: snapshot.ModelMarketplaceCount,
            WorkflowMarketplaceCount: snapshot.WorkflowMarketplaceCount,
            LatestRelease: snapshot.LatestRelease,
            IsGithubReleaseFailed: snapshot.GitHubFailed,
            GithubReleaseCount: snapshot.GitHubReleaseCount,
            ReleaseUrl: snapshot.ReleaseUrl,
            Releases: snapshot.Releases.Select(ProjectRelease).ToList(),
            Changelog: snapshot.Changelog.Select(ProjectChangelog).ToList(),
            RecentOperations: snapshot.RecentOperations.Select(ProjectOperation).ToList(),
            LastChangelogSync: snapshot.LastChangelogSync,
            SnapshotAt: snapshot.SnapshotAt);
    }

    /// <summary><c>GitHubRelease</c> → DTO。</summary>
    private static ReleaseItem ProjectRelease(GitHubRelease release) => new(
        TagName: release.TagName,
        Name: release.Name,
        PublishedAt: release.PublishedAt,
        HtmlUrl: release.HtmlUrl,
        IsPrerelease: release.IsPrerelease);

    /// <summary><c>ChangelogEntry</c> → DTO。</summary>
    private static ChangelogItem ProjectChangelog(ChangelogEntry entry) => new(
        Version: entry.Version,
        Date: entry.Date,
        BulletPoints: entry.BulletPoints);

    /// <summary><c>RecentOperation</c> → DTO。</summary>
    private static RecentOperationItem ProjectOperation(RecentOperation operation) => new(
        Time: operation.ParsedTime,
        Subsystem: operation.Subsystem,
        Message: operation.Message);

    /// <summary><c>SearchResult</c> → DTO。</summary>
    private static GlobalSearchHitItem ProjectSearchHit(Search.SearchResult hit) => new(
        Kind: hit.Entry.Kind.ToString(),
        DisplayName: hit.Entry.DisplayName,
        Subtitle: hit.Entry.Subtitle,
        Score: hit.Score,
        EnvId: hit.Entry.Target.EnvId,
        NodeId: hit.Entry.Target.NodeId,
        CommandName: hit.Entry.Target.CommandName,
        SectionKey: hit.Entry.Target.SectionKey);

    /// <summary><c>SystemInfo</c> → DTO。</summary>
    private static SystemStateItem ProjectSystemInfo(SystemInfo info) => new(
        OsVersion: info.OsVersion,
        OsBuild: info.OsBuild,
        CpuName: info.CpuName,
        CpuCores: info.CpuCores,
        TotalMemoryBytes: info.TotalMemoryBytes,
        AvailableMemoryBytes: info.AvailableMemoryBytes,
        TotalMemoryDisplay: info.TotalMemoryDisplay,
        AvailableMemoryDisplay: info.AvailableMemoryDisplay,
        MemoryUsagePercent: info.MemoryUsagePercent,
        Disks: info.Disks.Select(ProjectDisk).ToList(),
        Gpus: info.Gpus.Select(ProjectGpu).ToList(),
        CudaVersion: info.CudaVersion,
        CollectedAt: info.CollectedAt);

    /// <summary><c>DiskInfo</c> → DTO。</summary>
    private static DiskStateItem ProjectDisk(DiskInfo disk) => new(
        DriveLetter: disk.DriveLetter,
        TotalBytes: disk.TotalBytes,
        AvailableBytes: disk.AvailableBytes,
        TotalDisplay: disk.TotalDisplay,
        AvailableDisplay: disk.AvailableDisplay,
        UsagePercent: disk.UsagePercent);

    /// <summary><c>GpuInfo</c> → DTO。</summary>
    private static GpuStateItem ProjectGpu(GpuInfo gpu) => new(
        Index: gpu.Index,
        Name: gpu.Name,
        DriverVersion: gpu.DriverVersion,
        MemoryBytes: gpu.MemoryBytes,
        MemoryDisplay: gpu.MemoryDisplay);

    /// <summary><c>BaseEnvProfile</c> → DTO。</summary>
    private static BaseEnvProfileItem ProjectBaseEnvProfile(BaseEnvProfile profile) => new(
        Id: profile.Id,
        Name: profile.Name,
        Description: profile.Description,
        TorchVersion: profile.TorchVersion,
        CudaVersion: profile.CudaVersion,
        CudaVariant: profile.CudaVariant,
        Channel: profile.Channel,
        Packages: profile.Packages,
        ExtraArgs: profile.ExtraArgs);
}

// —— AI 面向的 DTO(字段名 snake_case)———————————————————————————————

/// <summary>v1.0.0.x (2026-11-01) T4:<c>dashboard_snapshot</c> 的返回体。</summary>
/// <param name="TotalEnvironments">环境总数。</param>
/// <param name="RunningEnvironments">运行中的环境数。</param>
/// <param name="StoppedEnvironments">已停止的环境数。</param>
/// <param name="UndeployedEnvironments">未装基础环境的环境数。</param>
/// <param name="NodeCount">已扫描节点总数。</param>
/// <param name="LocalNodeCount">本地节点目录扫到的节点数。</param>
/// <param name="ModelMarketplaceCount">模型市场条目数。</param>
/// <param name="WorkflowMarketplaceCount">工作流市场条目数。</param>
/// <param name="LatestRelease">最新 release tag,没有则为 null。</param>
/// <param name="IsGithubReleaseFailed">拉取 release 是否失败。</param>
/// <param name="GithubReleaseCount">release 条数,没有则为 null。</param>
/// <param name="ReleaseUrl">release 页面地址。</param>
/// <param name="Releases">release 列表。</param>
/// <param name="Changelog">最近更新(changelog)条目。</param>
/// <param name="RecentOperations">最近的操作记录。</param>
/// <param name="LastChangelogSync">上次同步 changelog 的 UTC 时间,从未同步则为 null。</param>
/// <param name="SnapshotAt">快照时刻。</param>
public sealed record DashboardStateItem(
    [property: JsonPropertyName("total_environments")] int TotalEnvironments,
    [property: JsonPropertyName("running_environments")] int RunningEnvironments,
    [property: JsonPropertyName("stopped_environments")] int StoppedEnvironments,
    [property: JsonPropertyName("undeployed_environments")] int UndeployedEnvironments,
    [property: JsonPropertyName("node_count")] long NodeCount,
    [property: JsonPropertyName("local_node_count")] int LocalNodeCount,
    [property: JsonPropertyName("model_marketplace_count")] int ModelMarketplaceCount,
    [property: JsonPropertyName("workflow_marketplace_count")] int WorkflowMarketplaceCount,
    [property: JsonPropertyName("latest_release")] string? LatestRelease,
    [property: JsonPropertyName("github_release_failed")] bool IsGithubReleaseFailed,
    [property: JsonPropertyName("github_release_count")] int? GithubReleaseCount,
    [property: JsonPropertyName("release_url")] string ReleaseUrl,
    [property: JsonPropertyName("releases")] IReadOnlyList<ReleaseItem> Releases,
    [property: JsonPropertyName("changelog")] IReadOnlyList<ChangelogItem> Changelog,
    [property: JsonPropertyName("recent_operations")] IReadOnlyList<RecentOperationItem> RecentOperations,
    [property: JsonPropertyName("last_changelog_sync")] DateTime? LastChangelogSync,
    [property: JsonPropertyName("snapshot_at")] DateTimeOffset SnapshotAt);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>dashboard_snapshot</c> 里的单条 release。</summary>
/// <param name="TagName">release tag。</param>
/// <param name="Name">release 名称。</param>
/// <param name="PublishedAt">发布时间。</param>
/// <param name="HtmlUrl">release 页面地址。</param>
/// <param name="IsPrerelease">是否预发布。</param>
public sealed record ReleaseItem(
    [property: JsonPropertyName("tag_name")] string TagName,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("published_at")] DateTime PublishedAt,
    [property: JsonPropertyName("html_url")] string HtmlUrl,
    [property: JsonPropertyName("is_prerelease")] bool IsPrerelease);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>dashboard_snapshot</c> 里的单条 changelog。</summary>
/// <param name="Version">版本号。</param>
/// <param name="Date">发布日期,没有则为 null。</param>
/// <param name="BulletPoints">该版本的更新要点。</param>
public sealed record ChangelogItem(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("date")] DateTime? Date,
    [property: JsonPropertyName("bullet_points")] IReadOnlyList<string> BulletPoints);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>dashboard_snapshot</c> 里的单条操作记录。</summary>
/// <param name="Time">发生时刻。</param>
/// <param name="Subsystem">子系统名。</param>
/// <param name="Message">操作描述。</param>
public sealed record RecentOperationItem(
    [property: JsonPropertyName("time")] DateTimeOffset Time,
    [property: JsonPropertyName("subsystem")] string Subsystem,
    [property: JsonPropertyName("message")] string Message);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>global_search</c> 的单条命中项。</summary>
/// <param name="Kind">命中类型(Environment / Node / SettingsSection / Command)。</param>
/// <param name="DisplayName">显示名。</param>
/// <param name="Subtitle">副标题数组。</param>
/// <param name="Score">相关度分数,越大越相关。</param>
/// <param name="EnvId">目标环境 id,非环境类命中为 null。</param>
/// <param name="NodeId">目标节点 id,非节点类命中为 null。</param>
/// <param name="CommandName">目标命令名,非命令类命中为 null。</param>
/// <param name="SectionKey">目标设置分区 key,非设置类命中为 null。</param>
public sealed record GlobalSearchHitItem(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("subtitle")] IReadOnlyList<string> Subtitle,
    [property: JsonPropertyName("score")] int Score,
    [property: JsonPropertyName("env_id")] string? EnvId,
    [property: JsonPropertyName("node_id")] string? NodeId,
    [property: JsonPropertyName("command_name")] string? CommandName,
    [property: JsonPropertyName("section_key")] string? SectionKey);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>sysinfo</c> 的返回体。</summary>
/// <param name="OsVersion">操作系统版本。</param>
/// <param name="OsBuild">系统 build 号。</param>
/// <param name="CpuName">CPU 型号,读不到为 null。</param>
/// <param name="CpuCores">CPU 核心数。</param>
/// <param name="TotalMemoryBytes">总内存字节数。</param>
/// <param name="AvailableMemoryBytes">可用内存字节数。</param>
/// <param name="TotalMemoryDisplay">总内存的人类可读形式。</param>
/// <param name="AvailableMemoryDisplay">可用内存的人类可读形式。</param>
/// <param name="MemoryUsagePercent">内存占用百分比。</param>
/// <param name="Disks">磁盘数组。</param>
/// <param name="Gpus">GPU 数组,无 GPU 时为空。</param>
/// <param name="CudaVersion">CUDA 版本,没有则为 null。</param>
/// <param name="CollectedAt">采集时刻。</param>
public sealed record SystemStateItem(
    [property: JsonPropertyName("os_version")] string OsVersion,
    [property: JsonPropertyName("os_build")] string OsBuild,
    [property: JsonPropertyName("cpu_name")] string? CpuName,
    [property: JsonPropertyName("cpu_cores")] int CpuCores,
    [property: JsonPropertyName("total_memory_bytes")] long TotalMemoryBytes,
    [property: JsonPropertyName("available_memory_bytes")] long AvailableMemoryBytes,
    [property: JsonPropertyName("total_memory_display")] string TotalMemoryDisplay,
    [property: JsonPropertyName("available_memory_display")] string AvailableMemoryDisplay,
    [property: JsonPropertyName("memory_usage_percent")] string MemoryUsagePercent,
    [property: JsonPropertyName("disks")] IReadOnlyList<DiskStateItem> Disks,
    [property: JsonPropertyName("gpus")] IReadOnlyList<GpuStateItem> Gpus,
    [property: JsonPropertyName("cuda_version")] string? CudaVersion,
    [property: JsonPropertyName("collected_at")] DateTime CollectedAt);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>sysinfo</c> 里的单个磁盘。</summary>
/// <param name="DriveLetter">盘符。</param>
/// <param name="TotalBytes">总容量字节数。</param>
/// <param name="AvailableBytes">可用空间字节数。</param>
/// <param name="TotalDisplay">总容量的人类可读形式。</param>
/// <param name="AvailableDisplay">可用空间的人类可读形式。</param>
/// <param name="UsagePercent">占用百分比。</param>
public sealed record DiskStateItem(
    [property: JsonPropertyName("drive_letter")] string DriveLetter,
    [property: JsonPropertyName("total_bytes")] long TotalBytes,
    [property: JsonPropertyName("available_bytes")] long AvailableBytes,
    [property: JsonPropertyName("total_display")] string TotalDisplay,
    [property: JsonPropertyName("available_display")] string AvailableDisplay,
    [property: JsonPropertyName("usage_percent")] string UsagePercent);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>sysinfo</c> 里的单个 GPU。</summary>
/// <param name="Index">GPU 序号。</param>
/// <param name="Name">型号名。</param>
/// <param name="DriverVersion">驱动版本。</param>
/// <param name="MemoryBytes">显存字节数。</param>
/// <param name="MemoryDisplay">显存的人类可读形式。</param>
public sealed record GpuStateItem(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("driver_version")] string DriverVersion,
    [property: JsonPropertyName("memory_bytes")] long MemoryBytes,
    [property: JsonPropertyName("memory_display")] string MemoryDisplay);

/// <summary>v1.0.0.x (2026-11-01) T4:<c>base_env_profiles</c> 的单条 profile。</summary>
/// <param name="Id">profile 唯一 id。</param>
/// <param name="Name">显示名。</param>
/// <param name="Description">描述。</param>
/// <param name="TorchVersion">PyTorch 版本。</param>
/// <param name="CudaVersion">CUDA 版本。</param>
/// <param name="CudaVariant">CUDA 变体。</param>
/// <param name="Channel">发布通道(stable / nightly)。</param>
/// <param name="Packages">要装的 pip 包列表。</param>
/// <param name="ExtraArgs">额外 pip 参数。</param>
public sealed record BaseEnvProfileItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("torch_version")] string TorchVersion,
    [property: JsonPropertyName("cuda_version")] string CudaVersion,
    [property: JsonPropertyName("cuda_variant")] string CudaVariant,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("packages")] IReadOnlyList<string> Packages,
    [property: JsonPropertyName("extra_args")] string ExtraArgs);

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
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<b>L2 写 tool —— 依赖 / 基础环境</b>(3 个:
/// <c>requirements_install</c> / <c>requirements_uninstall</c> / <c>base_env_install</c>)。
///
/// <para><b>形状</b>(conventions §1 / Ruling 12):非静态 <c>sealed</c> 类 + <b>构造注入</b>
/// + 公开实例方法;依赖全走构造函数 ⇒ 服务对象不会进 JSON schema,
/// 测试也能直接 <c>new DependencyTools(fake, …)</c>。</para>
///
/// <para><b>🔴 L2 = 有副作用</b>:这三个 tool 会真的跑 pip(装 / 卸依赖)、
/// 会拉 GitHub 仓库(Forge 分支)、会改环境里的 site-packages。
/// tool 描述里<b>必须</b>明写「有写副作用」,让 AI 知道它们不是纯只读。</para>
///
/// <para><b>🔴 依赖选型</b>(notes §1 已核实):
/// <list type="bullet">
/// <item><description><c>RequirementsInstaller</c> / <c>RequirementsUninstaller</c> /
/// <c>BaseEnvInstaller</c> 的目标方法都是 <c>public virtual</c>
/// ⇒ 测试用<b>子类替身</b>即可,不需要窄端口。</description></item>
/// <item><description><c>IEnvironmentRepository</c> —— 查 env(接口,可手写 fake)。</description></item>
/// <item><description><c>BaseEnvProfileLoader</c> —— 读 profile 列表(AI 不能传 profile 对象)。</description></item>
/// </list></para>
///
/// <para><b>🔴 错误码优先级(铁律 C)</b>:<b>「目标存在吗」先答,再答「参数对不对」</b>。
/// 环境不存在 ⇒ <c>ENV_NOT_FOUND</c>;参数不合法 ⇒ <c>INVALID_ARGUMENT</c>;
/// pip 失败 ⇒ <c>PIP_FAILED</c>。顺序错了 AI 会拿同一个错参数反复重试。</para>
///
/// <para><b>⚠️ <c>Environment</c> 同名类型</b>:<c>System.Environment</c> vs
/// <c>ComfyUI.Manager.Models.Environment</c> ⇒ 本文件顶部用
/// <c>using Environment = ComfyUI.Manager.Models.Environment;</c> 消歧。</para>
/// </summary>
public sealed class DependencyTools
{
    /// <summary>安装依赖 tool 名。</summary>
    public const string RequirementsInstallToolName = "requirements_install";

    /// <summary>
    /// 安装依赖 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para><b>🔴 必须分情况说明</b>(notes §3.1 协调者 2026-11-02 实测):
    /// <c>RequirementsInstaller.InstallAsync</c> 对 <b>Forge 模板</b>的环境走的是
    /// <c>ForgePreFlightInstaller</c>(clip 依赖检查 / open_clip /
    /// <c>requirements_versions.txt</c> + <b>git clone 3 个 GitHub 仓库</b>),
    /// 对其它模板才是纯 pip 安装。
    /// ⇒ 不写清楚,AI 会把「GitHub 不可达导致的网络失败」误判成「环境坏了」。</para>
    /// </summary>
    public const string RequirementsInstallToolDescription =
        "在指定环境里安装 pip 依赖(有写副作用:会真的执行 pip install 并修改该环境的 site-packages)。"
        + "参数:envId(必填,环境 id —— 先用 env_list 查到)。"
        + "返回 JSON 字符串,含:success(是否成功)、env_id、env_name、installed_count(装上的包数)、"
        + "cancelled(是否被取消)、reason(失败原因,成功时为 null)。"
        + "行为说明:普通环境(ComfyUI 等)是纯 pip 安装;Forge 模板的环境走的是 Forge 预检流程"
        + "(clip / open_clip 依赖检查 + git clone 三个 GitHub 仓库)—— "
        + "Forge 环境会拉取 GitHub 仓库,可能失败且耗时较久,GitHub 不可达时的失败属于网络问题,不是环境损坏。"
        + "错误:环境不存在返回 ENV_NOT_FOUND;envId 为空返回 INVALID_ARGUMENT;pip 安装失败返回 PIP_FAILED。";

    /// <summary>卸载依赖 tool 名。</summary>
    public const string RequirementsUninstallToolName = "requirements_uninstall";

    /// <summary>
    /// 卸载依赖 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para><b>🔴 必须写明幂等语义</b>(notes §3.2):该环境本来就没装过依赖时
    /// 服务层返回 <c>Success=true + AlreadyUninstalled=true</c> ——
    /// <b>不是错误</b>。不写清楚,AI 看到「成功但卸载了 0 个包」会以为工具坏了而反复重试。</para>
    /// </summary>
    public const string RequirementsUninstallToolDescription =
        "在指定环境里卸载 pip 依赖(有写副作用:会真的执行 pip uninstall 并修改该环境的 site-packages)。"
        + "参数:envId(必填,环境 id —— 先用 env_list 查到)。"
        + "返回 JSON 字符串,含:success(是否成功)、env_id、env_name、uninstalled_count(卸掉的包数)、"
        + "already_uninstalled(该环境本来就没装过依赖时为 true)、cancelled(是否被取消)、reason(失败原因)。"
        + "幂等语义:该环境本来就没装过依赖 ⇒ 返回 success=true 且 already_uninstalled=true,这不是错误,不要重试。"
        + "错误:环境不存在返回 ENV_NOT_FOUND;envId 为空返回 INVALID_ARGUMENT;pip 卸载失败返回 PIP_FAILED。"
        + "注意:本 tool 只做 pip 卸载,没有 Forge 预检分支。";

    /// <summary>基础环境安装 tool 名。</summary>
    public const string BaseEnvInstallToolName = "base_env_install";

    /// <summary>
    /// 基础环境安装 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para><b>🔴 profileId 的来源要写明</b>(Ruling 107):AI 只能传字符串 id,
    /// 取值先用只读 tool <c>base_env_profiles</c> 查;
    /// 找不到时 tool 返回 <c>INVALID_ARGUMENT</c> 并在消息里带上可用的 id 列表。</para>
    /// </summary>
    public const string BaseEnvInstallToolDescription =
        "给一组环境安装基础环境(BED)profile —— 即指定的 PyTorch + CUDA 组合"
        + "(有写副作用:会对每个环境真的跑 pip install torch/torchvision 等,可能耗时较久)。"
        + "参数:envIds(必填,非空的环境 id 数组);profileId(必填,profile id —— "
        + "先用 base_env_profiles 查可用 id 列表,profile 的 torch/cuda 版本由它决定)。"
        + "返回 JSON 字符串,含:success(是否全部成功)、profile_id、succeeded_count(成功环境数)、"
        + "failed_count(失败环境数)、cancelled(是否被取消)、"
        + "failures(失败明细数组,每项含 env_id、reason;全部成功时为空数组)。"
        + "错误:envIds 为空返回 INVALID_ARGUMENT;任一 envId 不存在返回 ENV_NOT_FOUND(消息里点名是哪个,"
        + "此时不会开始安装);profileId 找不到返回 INVALID_ARGUMENT(消息里带可用 id 列表)。";

    private readonly IEnvironmentRepository _envRepo;
    private readonly RequirementsInstaller _requirementsInstaller;
    private readonly RequirementsUninstaller _requirementsUninstaller;
    private readonly BaseEnvInstaller _baseEnvInstaller;
    private readonly BaseEnvProfileLoader _profileLoader;

    /// <summary>
    /// 构造 tool 实例。
    /// </summary>
    /// <param name="envRepo">环境仓库(接口)—— 查 env 是否存在。</param>
    /// <param name="requirementsInstaller">依赖安装服务(T12 用<b>同一个实例</b>注入)。</param>
    /// <param name="requirementsUninstaller">依赖卸载服务(T12 用<b>同一个实例</b>注入)。</param>
    /// <param name="baseEnvInstaller">基础环境安装服务(T12 用<b>同一个实例</b>注入)。</param>
    /// <param name="profileLoader">基础环境 profile 加载器(读同一份 profile 文件)。</param>
    public DependencyTools(
        IEnvironmentRepository envRepo,
        RequirementsInstaller requirementsInstaller,
        RequirementsUninstaller requirementsUninstaller,
        BaseEnvInstaller baseEnvInstaller,
        BaseEnvProfileLoader profileLoader)
    {
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _requirementsInstaller = requirementsInstaller ?? throw new ArgumentNullException(nameof(requirementsInstaller));
        _requirementsUninstaller = requirementsUninstaller ?? throw new ArgumentNullException(nameof(requirementsUninstaller));
        _baseEnvInstaller = baseEnvInstaller ?? throw new ArgumentNullException(nameof(baseEnvInstaller));
        _profileLoader = profileLoader ?? throw new ArgumentNullException(nameof(profileLoader));
    }

    /// <summary>
    /// 安装指定环境的 pip 依赖。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>安装结果的 JSON 字符串。</returns>
    public Task<string> RequirementsInstallAsync(string envId, CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            // 🔴 铁律 C:先答「这个环境存在吗」,再答别的。
            var id = McpEnvIdValidator.Require(envId);
            var env = RequireEnv(id);

            var result = await _requirementsInstaller
                .InstallAsync(env, logProgress: null, ct)
                .ConfigureAwait(false);

            if (!result.Success && !result.Cancelled)
            {
                // pip 真失败 ⇒ 抛领域错误码,不要把「成功响应里套着 success:false」
                // 交给 AI(它分不清「调用失败」与「调用成功但结果为否」)。
                throw new McpToolException(
                    McpErrorMapper.PipFailed,
                    string.IsNullOrWhiteSpace(result.Reason)
                        ? $"环境 {id} 的依赖安装失败"
                        : $"环境 {id} 的依赖安装失败:{result.Reason}");
            }

            var dto = new RequirementsInstallOutcome(
                result.Success,
                env.Id ?? id,
                env.Name ?? string.Empty,
                result.InstalledCount,
                result.Cancelled,
                result.Cancelled ? "安装被取消" : result.Reason);

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 卸载指定环境的 pip 依赖。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>卸载结果的 JSON 字符串。</returns>
    public Task<string> RequirementsUninstallAsync(string envId, CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = McpEnvIdValidator.Require(envId);
            var env = RequireEnv(id);

            var result = await _requirementsUninstaller
                .UninstallAsync(env, logProgress: null, ct)
                .ConfigureAwait(false);

            if (!result.Success && !result.Cancelled)
            {
                throw new McpToolException(
                    McpErrorMapper.PipFailed,
                    string.IsNullOrWhiteSpace(result.Reason)
                        ? $"环境 {id} 的依赖卸载失败"
                        : $"环境 {id} 的依赖卸载失败:{result.Reason}");
            }

            var dto = new RequirementsUninstallOutcome(
                result.Success,
                env.Id ?? id,
                env.Name ?? string.Empty,
                result.UninstalledCount,
                result.AlreadyUninstalled,
                result.Cancelled,
                result.Cancelled ? "卸载被取消" : result.Reason);

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 给一组环境安装基础环境 profile。
    /// </summary>
    /// <param name="envIds">环境 id 列表(必填,非空)。</param>
    /// <param name="profileId">profile id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>安装结果的 JSON 字符串。</returns>
    public Task<string> BaseEnvInstallAsync(
        IReadOnlyList<string> envIds,
        string profileId,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            // —— 第一步:参数形状(空数组 ⇒ 根本没东西可装)——
            var normalized = NormalizeEnvIds(envIds);

            // 🔴 铁律 C + Ruling 107:**先全部查一遍再开跑** ——
            // 不能跑一半才失败(那会留下「一半装了一半没装」的半成品环境)。
            foreach (var id in normalized)
            {
                _ = RequireEnv(id);
            }

            // —— 第二步:profile 解析(AI 只能传 id,不能传对象)——
            var profile = await ResolveProfileAsync(profileId, ct).ConfigureAwait(false);

            var result = await _baseEnvInstaller
                .InstallAsync(normalized, profile, progress: null, ct)
                .ConfigureAwait(false);

            var failures = result.Failures
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new BaseEnvFailureItem(pair.Key, pair.Value))
                .ToList();

            var dto = new BaseEnvInstallOutcome(
                result.FailedCount == 0 && !result.Cancelled,
                profile.Id,
                result.SucceededCount,
                result.FailedCount,
                result.Cancelled,
                failures);

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    // —— 内部实现 ————————————————————————————————————————————————

    /// <summary>取环境 —— 不存在则抛 <c>ENV_NOT_FOUND</c>。</summary>
    private Environment RequireEnv(string envId)
        => _envRepo.Get(envId)
           ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {envId} 不存在");

    /// <summary>
    /// 规范化 envIds —— null / 空数组 ⇒ <c>INVALID_ARGUMENT</c>;
    /// 逐项去空白,空项报错并点名是第几项。
    /// </summary>
    private static IReadOnlyList<string> NormalizeEnvIds(IReadOnlyList<string>? envIds)
    {
        if (envIds is null || envIds.Count == 0)
        {
            throw new ArgumentException("envIds 不能为空 —— 至少要有一个环境 id", nameof(envIds));
        }

        var normalized = new List<string>(envIds.Count);
        for (var i = 0; i < envIds.Count; i++)
        {
            var id = (envIds[i] ?? string.Empty).Trim();
            if (id.Length == 0)
            {
                throw new ArgumentException($"envIds[{i}] 不能为空", nameof(envIds));
            }

            normalized.Add(id);
        }

        return normalized;
    }

    /// <summary>
    /// 按 id 解析 base env profile —— 找不到 ⇒ <c>INVALID_ARGUMENT</c>,
    /// 消息里带上<b>可用的 id 列表</b>(帮 AI 自我纠正,而不是让它猜)。
    /// </summary>
    private async Task<BaseEnvProfile> ResolveProfileAsync(string profileId, CancellationToken ct)
    {
        var wanted = (profileId ?? string.Empty).Trim();
        if (wanted.Length == 0)
        {
            throw new ArgumentException("profileId 不能为空 —— 请先用 base_env_profiles 查可用 id", nameof(profileId));
        }

        var profiles = await _profileLoader.LoadAsync(ct).ConfigureAwait(false);
        var match = profiles.FirstOrDefault(
            p => string.Equals(p.Id, wanted, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            var available = profiles
                .Select(p => p.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList();

            var hint = available.Count == 0
                ? "(当前没有可用 profile)"
                : string.Join("、", available);

            throw new ArgumentException(
                $"profileId '{wanted}' 不存在 —— 可用的 profileId:{hint}",
                nameof(profileId));
        }

        return match;
    }
}

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>requirements_install</c> 的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Success">是否安装成功。</param>
/// <param name="EnvId">环境 id。</param>
/// <param name="EnvName">环境名。</param>
/// <param name="InstalledCount">装上的包数。</param>
/// <param name="Cancelled">是否被取消。</param>
/// <param name="Reason">失败/取消原因(完全成功时为 null)。</param>
public sealed record RequirementsInstallOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("env_name")] string EnvName,
    [property: JsonPropertyName("installed_count")] int InstalledCount,
    [property: JsonPropertyName("cancelled")] bool Cancelled,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>requirements_uninstall</c> 的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Success">是否卸载成功。</param>
/// <param name="EnvId">环境 id。</param>
/// <param name="EnvName">环境名。</param>
/// <param name="UninstalledCount">卸掉的包数。</param>
/// <param name="AlreadyUninstalled">该环境本来就没装过依赖(幂等命中,不是错误)。</param>
/// <param name="Cancelled">是否被取消。</param>
/// <param name="Reason">失败/取消原因(完全成功时为 null)。</param>
public sealed record RequirementsUninstallOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("env_name")] string EnvName,
    [property: JsonPropertyName("uninstalled_count")] int UninstalledCount,
    [property: JsonPropertyName("already_uninstalled")] bool AlreadyUninstalled,
    [property: JsonPropertyName("cancelled")] bool Cancelled,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>base_env_install</c> 的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Success">是否全部成功(无失败且未取消)。</param>
/// <param name="ProfileId">实际使用的 profile id。</param>
/// <param name="SucceededCount">成功的环境数。</param>
/// <param name="FailedCount">失败的环境数。</param>
/// <param name="Cancelled">是否被取消。</param>
/// <param name="Failures">失败明细(全部成功时为空数组)。</param>
public sealed record BaseEnvInstallOutcome(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("profile_id")] string ProfileId,
    [property: JsonPropertyName("succeeded_count")] int SucceededCount,
    [property: JsonPropertyName("failed_count")] int FailedCount,
    [property: JsonPropertyName("cancelled")] bool Cancelled,
    [property: JsonPropertyName("failures")] IReadOnlyList<BaseEnvFailureItem> Failures);

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<c>base_env_install</c> 的单条失败明细。
/// </summary>
/// <param name="EnvId">失败的环境 id。</param>
/// <param name="Reason">人类可读的失败原因。</param>
public sealed record BaseEnvFailureItem(
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("reason")] string Reason);

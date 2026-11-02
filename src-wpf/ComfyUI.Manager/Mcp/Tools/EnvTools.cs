using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
/// v1.0.0.x (2026-11-01) T5:<b>L1 只读 tool —— 环境类</b>(4 个:
/// <c>env_list</c> / <c>env_get</c> / <c>env_component_report</c> / <c>env_log_tail</>)。
///
/// <para><b>形状</b>(conventions §1 / Ruling 12):非静态 <c>sealed</c> 类 + <b>构造注入</b> +
/// 公开实例方法。依赖全走构造函数 ⇒ 服务对象不会进 JSON schema,测试可以直接
/// <c>new EnvTools(fakeRepo, fakeBuilder, logger)</c>,不搭 DI 容器。</para>
///
/// <para><b>依赖选型</b>(Ruling 24):
/// <list type="bullet">
/// <item><description>环境查询走 <b>接口</b> <see cref="IEnvironmentRepository"/>(可 Moq);
/// 具体 <c>EnvironmentRepository</c> 是 <c>sealed</c> 且方法非 virtual,打不了桩。</description></item>
/// <item><description>组件体检走 <see cref="EnvComponentReportBuilder"/> —— 它<b>非 sealed</b>
/// 且 <c>BuildAsync</c> 是 <c>virtual</c> ⇒ 可派生替身,测试里不需要真跑 git/pip。</description></item>
/// <item><description>日志路径走 <see cref="AppLogger"/> 的<b>公开静态</b> <c>OperationLogPath</c>,
/// 而不是 <c>ProcessLauncher.LogFilePath</c> —— 后者所在类 <c>sealed</c>、方法非 virtual
/// (打不了桩),而且 <c>ProcessLauncher.Dispose()</c> 会<b>杀掉所有正在跑的环境进程</b>,
/// 绝不能被注册进 MCP 的 DI 容器(容器 Dispose 时会连带杀进程)。</description></item>
/// </list></para>
///
/// <para><b>日志尾部的取法</b>(Ruling 23):日志文件是
/// <c>&lt;baseDir&gt;/Logs/env/&lt;环境名&gt;/&lt;yyyy-MM-dd&gt;.log</c>,
/// 本类用 <c>FileStream.Seek</c> 定位到 <c>max(0, 长度 - maxBytes)</c> 再读 K 字节,
/// 按 <c>\n</c> 切行;<b>首行可能被截断</b>(只读了文件后半段)⇒ 丢弃首行并把
/// <c>truncated</c> 置 true。文件不存在 ⇒ 返回空数组,<b>不报错</b>
/// (环境建了但从未启动过是正常状态)。</para>
///
/// <para><b>只读</b>:本类<b>不做任何写操作</b> —— 只查询,不启动、不安装、不改设置。</para>
/// </summary>
public sealed class EnvTools
{
    /// <summary>环境列表 tool 名。</summary>
    public const string EnvListToolName = "env_list";

    /// <summary>环境列表 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string EnvListToolDescription =
        "列出本地全部环境(只读)。"
        + "参数:includeStopped(可选,默认 true = 包含已停止的环境;传 false 则只返回未停止的环境)。"
        + "返回 JSON 字符串,是环境数组,每项含:id、name、status(状态)、root_path、venv_path、"
        + "python_executable、custom_nodes_path、comfyui_source、port、pid、template_kind、"
        + "bed_profile_id、bed_status。";

    /// <summary>环境详情 tool 名。</summary>
    public const string EnvGetToolName = "env_get";

    /// <summary>环境详情 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string EnvGetToolDescription =
        "取单个环境的详情(只读)。"
        + "参数:envId(必填,环境 id)。"
        + "返回 JSON 字符串,含:id、name、status、root_path、comfyui_layout、comfyui_source、"
        + "venv_path、python_executable、custom_nodes_path、extra_model_paths_yaml、port、pid、"
        + "base_python_path、python_version、bed_profile_id、bed_status、bed_failed_reason、notes、"
        + "template_kind、models_directory。"
        + "环境不存在时返回错误码 ENV_NOT_FOUND。";

    /// <summary>环境组件体检报告 tool 名。</summary>
    public const string EnvComponentReportToolName = "env_component_report";

    /// <summary>环境组件体检报告 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string EnvComponentReportToolDescription =
        "取指定环境的关键组件体检报告(只读)。"
        + "参数:envId(必填,环境 id)。"
        + "返回 JSON 字符串,含:env_name(环境名)、generated_at_utc(生成时间,UTC)、app_version(应用版本)、"
        + "required(基础环境规格,含 profile_id / torch_version / cuda_version / cuda_label / channel / "
        + "packages / bed_status / bed_failed_reason)、"
        + "key_packages(每项含 package_name / required_version / actual_version / status / note)、"
        + "full_pip_list(每项含 name / version)、"
        + "comfyui_status(ComfyUI 本体状态,含 display_name / path / state / commit_hash / branch / "
        + "last_commit_time_utc / error_message)、"
        + "custom_nodes(每个自定义节点一项,含 display_name / path / state / commit_hash / branch / "
        + "last_commit_time_utc / error_message)、"
        + "metadata(环境元信息,含 root_path / python_executable / venv_path / comfyui_source / "
        + "custom_nodes_path / venv_created_at_utc / port / status / template_kind)、"
        + "section_warnings(各段告警文本)。"
        + "环境不存在时返回错误码 ENV_NOT_FOUND。";

    /// <summary>环境日志尾部 tool 名。</summary>
    public const string EnvLogTailToolName = "env_log_tail";

    /// <summary>环境日志尾部 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string EnvLogTailToolDescription =
        "取指定环境今天的环境日志尾部(只读)。"
        + "参数:envId(必填,环境 id);maxBytes(可选,默认 65536,最多读取的字节数,合法范围 1-1048576)。"
        + "返回 JSON 字符串,含:path(日志文件路径)、lines(日志行数组)、"
        + "truncated(是否因为字节上限截掉了首行)。"
        + "环境创建后从未启动过时 lines 是空数组 —— 这不是错误。";

    /// <summary>日志尾部默认读取字节数(64 KB)。</summary>
    public const int DefaultLogTailMaxBytes = 65536;

    /// <summary>日志尾部允许的最大读取字节数(1 MB)—— 防止 AI 一次把整个上下文撑爆。</summary>
    public const int MaxLogTailMaxBytes = 1048576;

    private readonly IEnvironmentRepository _envRepo;
    private readonly EnvComponentReportBuilder _reportBuilder;
    private readonly AppLogger _logger;

    /// <summary>
    /// 构造被测/被调用的 tool 实例。
    /// </summary>
    /// <param name="envRepo">环境仓库(接口)。</param>
    /// <param name="reportBuilder">组件体检报告构造器(非 sealed + virtual ⇒ 可派生替身)。</param>
    /// <param name="logger">应用日志器 —— 只用它算日志文件路径,不写日志。</param>
    public EnvTools(
        IEnvironmentRepository envRepo,
        EnvComponentReportBuilder reportBuilder,
        AppLogger logger)
    {
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _reportBuilder = reportBuilder ?? throw new ArgumentNullException(nameof(reportBuilder));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// 列出环境。
    /// </summary>
    /// <param name="includeStopped">
    /// 是否包含已停止的环境。默认 <c>true</c>(列全部)—— 「查不到环境」比
    /// 「只看到运行中的环境」更让人困惑,所以默认给全量,AI 可以显式传 false 缩小范围。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>环境数组的 JSON 字符串。</returns>
    public Task<string> EnvListAsync(bool includeStopped = true, CancellationToken ct = default)
        => McpToolRunner.RunAsync(() =>
        {
            ct.ThrowIfCancellationRequested();

            var items = _envRepo.ListAll()
                .Where(env => includeStopped || !IsStopped(env.Status))
                .Select(EnvItem.From)
                .ToList();

            return Task.FromResult(JsonSerializer.Serialize(items, McpToolRunner.JsonOpts));
        }, ct);

    /// <summary>
    /// 取单个环境详情。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>环境详情的 JSON 字符串。</returns>
    public Task<string> EnvGetAsync(string envId, CancellationToken ct = default)
        => McpToolRunner.RunAsync(() =>
        {
            var id = RequireEnvId(envId);
            var env = _envRepo.Get(id)
                      ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {id} 不存在");

            return Task.FromResult(JsonSerializer.Serialize(EnvItem.From(env), McpToolRunner.JsonOpts));
        }, ct);

    /// <summary>
    /// 取环境的关键组件体检报告(torch / CUDA / pip 关键包 / ComfyUI 本体 / 自定义节点)。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>体检报告的 JSON 字符串。</returns>
    public Task<string> EnvComponentReportAsync(string envId, CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            var id = RequireEnvId(envId);
            var env = _envRepo.Get(id)
                      ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {id} 不存在");

            var report = await _reportBuilder.BuildAsync(env, ct).ConfigureAwait(false);

            return JsonSerializer.Serialize(EnvComponentReportItem.From(report), McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 取环境日志的尾部若干行。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="maxBytes">
    /// 最多读取的字节数(从文件末尾往回读)。默认 <see cref="DefaultLogTailMaxBytes"/>,
    /// 合法范围 1 - <see cref="MaxLogTailMaxBytes"/>。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    /// <returns><c>{path, lines, truncated}</c> 的 JSON 字符串。</returns>
    public Task<string> EnvLogTailAsync(
        string envId,
        int maxBytes = DefaultLogTailMaxBytes,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(() =>
        {
            var id = RequireEnvId(envId);

            if (maxBytes < 1 || maxBytes > MaxLogTailMaxBytes)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxBytes),
                    maxBytes,
                    $"maxBytes 必须在 1-{MaxLogTailMaxBytes} 之间");
            }

            var env = _envRepo.Get(id)
                      ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {id} 不存在");

            var path = ResolveLogPath(env.Name);
            var tail = ReadLogTail(path, maxBytes);

            var dto = new EnvLogTailItem(path, tail.Lines, tail.Truncated);
            return Task.FromResult(JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts));
        }, ct);

    // —— 内部实现 ————————————————————————————————————————————————

    /// <summary>
    /// 校验 <paramref name="envId"/> —— 空串 / 空白都算「没给」,不是「没找到」,
    /// 所以报 <c>INVALID_ARGUMENT</c> 而不是 <c>ENV_NOT_FOUND</c>。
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

    /// <summary>状态是否是「已停止」。</summary>
    private static bool IsStopped(string? status)
        => string.Equals((status ?? string.Empty).Trim(), "stopped", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 算环境日志文件的绝对路径。
    ///
    /// <para><c>AppLogger.LogDirectory</c> = <c>&lt;baseDir&gt;/Logs</c>,
    /// 而 <c>AppLogger.OperationLogPath(envName, date, baseDir)</c> =
    /// <c>&lt;baseDir&gt;/Logs/env/&lt;净化后的环境名&gt;/&lt;yyyy-MM-dd&gt;.log</c>
    /// ⇒ baseDir 就是 <c>LogDirectory</c> 的父目录。这跟
    /// <c>ProcessLauncher.LogFilePath</c> 算出来的是同一个路径(后者就是转调前者)。</para>
    /// </summary>
    private string ResolveLogPath(string envName)
    {
        var logsDir = _logger.LogDirectory;
        var baseDir = Path.GetDirectoryName(logsDir);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = logsDir;
        }

        return AppLogger.OperationLogPath(envName, DateTime.Now, baseDir);
    }

    /// <summary>
    /// 读日志尾部 —— 从文件末尾往回读 <paramref name="maxBytes"/> 字节,按 <c>\n</c> 切行。
    ///
    /// <para><b>截断语义</b>:只要起始位置 &gt; 0,就说明首行是被切断的半行 ⇒ 丢掉它,
    /// 并把 <c>truncated</c> 置 true(告诉 AI「你看到的不是完整的第一行」)。</para>
    ///
    /// <para><b>文件不存在</b> ⇒ 空数组 + <c>truncated=false</c>,<b>不抛异常</b>
    /// —— 环境建了但没启动过,日志文件本来就不存在。</para>
    /// </summary>
    private static LogTailResult ReadLogTail(string path, int maxBytes)
    {
        if (!File.Exists(path))
        {
            return new LogTailResult(Array.Empty<string>(), false);
        }

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var length = stream.Length;
        var start = Math.Max(0, length - maxBytes);
        stream.Seek(start, SeekOrigin.Begin);

        var count = (int)(length - start);
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var chunk = stream.Read(buffer, read, count - read);
            if (chunk <= 0)
            {
                break;
            }

            read += chunk;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, read);
        var rawLines = text.Split('\n');

        var truncated = start > 0;
        if (truncated && rawLines.Length > 0)
        {
            // 首行是被字节上限切断的半行 —— 丢掉,别让 AI 看到半截句子。
            rawLines = rawLines.Skip(1).ToArray();
        }

        var lines = rawLines
            .Select(line => line.TrimEnd('\r'))
            .ToList();

        // 文件以换行结尾时 Split 会多出一个空串 —— 那是行分隔符不是内容。
        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return new LogTailResult(lines, truncated);
    }

    /// <summary>日志尾部的读取结果(内部值对象)。</summary>
    private readonly record struct LogTailResult(IReadOnlyList<string> Lines, bool Truncated);
}

/// <summary>
/// v1.0.0.x (2026-11-01) T5:环境项的<b>对外 JSON 形状</b>(AI 面向的扁平 DTO)。
///
/// <para>不用领域模型 <see cref="Environment"/> 直接序列化 —— 领域模型里混着大量
/// UI 专用属性(按钮文案、运行态派生字段),而且是 PascalCase;对外契约一律 snake_case。</para>
/// </summary>
/// <param name="Id">环境 id。</param>
/// <param name="Name">环境名。</param>
/// <param name="Status">状态(stopped / running / …)。</param>
/// <param name="RootPath">环境根目录。</param>
/// <param name="ComfyuiLayout">ComfyUI 布局模式(isolated / embedded 等)。</param>
/// <param name="ComfyuiSource">ComfyUI 源码来源。</param>
/// <param name="VenvPath">虚拟环境目录。</param>
/// <param name="PythonExecutable">Python 可执行文件路径。</param>
/// <param name="CustomNodesPath">自定义节点目录。</param>
/// <param name="ExtraModelPathsYaml">额外的模型路径配置文件。</param>
/// <param name="Port">服务端口(未部署时为 null)。</param>
/// <param name="Pid">进程 id(未运行时为 null)。</param>
/// <param name="BasePythonPath">基础 Python 路径。</param>
/// <param name="PythonVersion">Python 版本。</param>
/// <param name="BedProfileId">基础环境(bed)规格 id。</param>
/// <param name="BedStatus">基础环境安装状态。</param>
/// <param name="BedFailedReason">基础环境安装失败原因。</param>
/// <param name="Notes">用户备注。</param>
/// <param name="TemplateKind">模板类型。</param>
/// <param name="ModelsDirectory">模型目录。</param>
public sealed record EnvItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("root_path")] string RootPath,
    [property: JsonPropertyName("comfyui_layout")] string ComfyuiLayout,
    [property: JsonPropertyName("comfyui_source")] string? ComfyuiSource,
    [property: JsonPropertyName("venv_path")] string? VenvPath,
    [property: JsonPropertyName("python_executable")] string? PythonExecutable,
    [property: JsonPropertyName("custom_nodes_path")] string? CustomNodesPath,
    [property: JsonPropertyName("extra_model_paths_yaml")] string? ExtraModelPathsYaml,
    [property: JsonPropertyName("port")] int? Port,
    [property: JsonPropertyName("pid")] int? Pid,
    [property: JsonPropertyName("base_python_path")] string BasePythonPath,
    [property: JsonPropertyName("python_version")] string PythonVersion,
    [property: JsonPropertyName("bed_profile_id")] string? BedProfileId,
    [property: JsonPropertyName("bed_status")] string? BedStatus,
    [property: JsonPropertyName("bed_failed_reason")] string? BedFailedReason,
    [property: JsonPropertyName("notes")] string? Notes,
    [property: JsonPropertyName("template_kind")] string TemplateKind,
    [property: JsonPropertyName("models_directory")] string ModelsDirectory)
{
    /// <summary>从领域模型投影成对外 DTO。</summary>
    public static EnvItem From(Models.Environment env) => new(
        env.Id ?? string.Empty,
        env.Name ?? string.Empty,
        env.Status ?? string.Empty,
        env.RootPath ?? string.Empty,
        env.ComfyuiLayout ?? string.Empty,
        env.ComfyuiSource,
        env.VenvPath,
        env.PythonExecutable,
        env.CustomNodesPath,
        env.ExtraModelPathsYaml,
        env.Port,
        env.Pid,
        env.BasePythonPath ?? string.Empty,
        env.PythonVersion ?? string.Empty,
        env.BedProfileId,
        env.BedStatus,
        env.BedFailedReason,
        env.Notes,
        env.TemplateKind ?? string.Empty,
        env.ModelsDirectory ?? string.Empty);
}

/// <summary>
/// v1.0.0.x (2026-11-01) T5:环境组件体检报告的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="EnvName">环境名。</param>
/// <param name="GeneratedAtUtc">生成时间(UTC,ISO-8601)。</param>
/// <param name="AppVersion">应用版本。</param>
/// <param name="Required">基础环境规格(没有则各字段为 null)。</param>
/// <param name="KeyPackages">关键 pip 包比对结果。</param>
/// <param name="FullPipList">完整 pip 包列表。</param>
/// <param name="ComfyuiStatus">ComfyUI 本体 git 状态(没有则各字段为 null)。</param>
/// <param name="CustomNodes">自定义节点 git 状态列表。</param>
/// <param name="Metadata">环境元信息。</param>
/// <param name="SectionWarnings">各段告警文本。</param>
public sealed record EnvComponentReportItem(
    [property: JsonPropertyName("env_name")] string EnvName,
    [property: JsonPropertyName("generated_at_utc")] string GeneratedAtUtc,
    [property: JsonPropertyName("app_version")] string AppVersion,
    [property: JsonPropertyName("required")] EnvBedSpecItem Required,
    [property: JsonPropertyName("key_packages")] IReadOnlyList<EnvKeyPackageItem> KeyPackages,
    [property: JsonPropertyName("full_pip_list")] IReadOnlyList<EnvPipPackageItem> FullPipList,
    [property: JsonPropertyName("comfyui_status")] EnvGitTargetItem ComfyuiStatus,
    [property: JsonPropertyName("custom_nodes")] IReadOnlyList<EnvGitTargetItem> CustomNodes,
    [property: JsonPropertyName("metadata")] EnvMetadataItem Metadata,
    [property: JsonPropertyName("section_warnings")] IReadOnlyList<string> SectionWarnings)
{
    /// <summary>从领域模型投影成对外 DTO。</summary>
    public static EnvComponentReportItem From(EnvComponentReport report) => new(
        report.EnvName ?? string.Empty,
        report.GeneratedAtUtc.ToString("O"),
        report.AppVersion ?? string.Empty,
        EnvBedSpecItem.From(report.Required),
        (report.KeyPackages ?? Array.Empty<ActualKeyPackage>())
            .Select(EnvKeyPackageItem.From)
            .ToList(),
        (report.FullPipList ?? Array.Empty<PipPackage>())
            .Select(EnvPipPackageItem.From)
            .ToList(),
        EnvGitTargetItem.From(report.ComfyuiStatus),
        (report.CustomNodes ?? Array.Empty<GitTargetStatus>())
            .Select(EnvGitTargetItem.From)
            .ToList(),
        EnvMetadataItem.From(report.Metadata),
        (report.SectionWarnings ?? Array.Empty<string>()).ToList());
}

/// <summary>v1.0.0.x T5:基础环境(bed)规格的对外形状。</summary>
/// <param name="ProfileId">规格 id。</param>
/// <param name="TorchVersion">要求的 torch 版本。</param>
/// <param name="CudaVersion">要求的 CUDA 版本。</param>
/// <param name="CudaLabel">CUDA 展示名。</param>
/// <param name="Channel">安装源(通道)。</param>
/// <param name="Packages">规格里的包列表。</param>
/// <param name="BedStatus">安装状态。</param>
/// <param name="BedFailedReason">安装失败原因。</param>
public sealed record EnvBedSpecItem(
    [property: JsonPropertyName("profile_id")] string? ProfileId,
    [property: JsonPropertyName("torch_version")] string? TorchVersion,
    [property: JsonPropertyName("cuda_version")] string? CudaVersion,
    [property: JsonPropertyName("cuda_label")] string? CudaLabel,
    [property: JsonPropertyName("channel")] string? Channel,
    [property: JsonPropertyName("packages")] IReadOnlyList<string> Packages,
    [property: JsonPropertyName("bed_status")] string? BedStatus,
    [property: JsonPropertyName("bed_failed_reason")] string? BedFailedReason)
{
    /// <summary>从领域模型投影成对外 DTO —— null 规格 ⇒ 全 null 的空壳。</summary>
    public static EnvBedSpecItem From(BedSpec? spec) => spec is null
        ? new EnvBedSpecItem(null, null, null, null, null, Array.Empty<string>(), null, null)
        : new EnvBedSpecItem(
            spec.ProfileId,
            spec.TorchVersion,
            spec.CudaVersion,
            spec.CudaLabel,
            spec.Channel,
            (spec.Packages ?? Array.Empty<string>()).ToList(),
            spec.BedStatus,
            spec.BedFailedReason);
}

/// <summary>v1.0.0.x T5:关键 pip 包比对结果的对外形状。</summary>
/// <param name="PackageName">包名。</param>
/// <param name="RequiredVersion">要求的版本。</param>
/// <param name="ActualVersion">实际版本。</param>
/// <param name="Status">比对状态(Match / Mismatch / Missing / ExtraUnpinned)。</param>
/// <param name="Note">备注。</param>
public sealed record EnvKeyPackageItem(
    [property: JsonPropertyName("package_name")] string PackageName,
    [property: JsonPropertyName("required_version")] string? RequiredVersion,
    [property: JsonPropertyName("actual_version")] string? ActualVersion,
    [property: JsonPropertyName("status")] KeyPackageMatchStatus Status,
    [property: JsonPropertyName("note")] string? Note)
{
    /// <summary>从领域模型投影成对外 DTO。</summary>
    public static EnvKeyPackageItem From(ActualKeyPackage package) => new(
        package.PackageName ?? string.Empty,
        package.RequiredVersion,
        package.ActualVersion,
        package.Status,
        package.Note);
}

/// <summary>v1.0.0.x T5:pip 包的对外形状。</summary>
/// <param name="Name">包名。</param>
/// <param name="Version">版本。</param>
public sealed record EnvPipPackageItem(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version)
{
    /// <summary>从领域模型投影成对外 DTO。</summary>
    public static EnvPipPackageItem From(PipPackage package) => new(
        package.Name ?? string.Empty,
        package.Version ?? string.Empty);
}

/// <summary>v1.0.0.x T5:git 目标(ComfyUI 本体 / 自定义节点)状态的对外形状。</summary>
/// <param name="DisplayName">展示名。</param>
/// <param name="Path">目录路径。</param>
/// <param name="State">状态(Ok / NotARepository / Error)。</param>
/// <param name="CommitHash">当前 commit。</param>
/// <param name="Branch">当前分支。</param>
/// <param name="LastCommitTimeUtc">最后提交时间(UTC,ISO-8601)。</param>
/// <param name="ErrorMessage">错误信息。</param>
public sealed record EnvGitTargetItem(
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("state")] GitTargetState State,
    [property: JsonPropertyName("commit_hash")] string? CommitHash,
    [property: JsonPropertyName("branch")] string? Branch,
    [property: JsonPropertyName("last_commit_time_utc")] string? LastCommitTimeUtc,
    [property: JsonPropertyName("error_message")] string? ErrorMessage)
{
    /// <summary>从领域模型投影成对外 DTO —— null 目标 ⇒ 全 null 的空壳。</summary>
    public static EnvGitTargetItem From(GitTargetStatus? status) => status is null
        ? new EnvGitTargetItem(string.Empty, string.Empty, GitTargetState.NotARepository, null, null, null, null)
        : new EnvGitTargetItem(
            status.DisplayName ?? string.Empty,
            status.Path ?? string.Empty,
            status.State,
            status.CommitHash,
            status.Branch,
            status.LastCommitTimeUtc?.ToString("O"),
            status.ErrorMessage);
}

/// <summary>v1.0.0.x T5:环境元信息的对外形状。</summary>
/// <param name="RootPath">环境根目录。</param>
/// <param name="PythonExecutable">Python 可执行文件。</param>
/// <param name="VenvPath">虚拟环境目录。</param>
/// <param name="ComfyuiSource">ComfyUI 源码来源。</param>
/// <param name="CustomNodesPath">自定义节点目录。</param>
/// <param name="VenvCreatedAtUtc">虚拟环境创建时间(UTC,ISO-8601)。</param>
/// <param name="Port">端口。</param>
/// <param name="Status">状态。</param>
/// <param name="TemplateKind">模板类型。</param>
public sealed record EnvMetadataItem(
    [property: JsonPropertyName("root_path")] string? RootPath,
    [property: JsonPropertyName("python_executable")] string? PythonExecutable,
    [property: JsonPropertyName("venv_path")] string? VenvPath,
    [property: JsonPropertyName("comfyui_source")] string? ComfyuiSource,
    [property: JsonPropertyName("custom_nodes_path")] string? CustomNodesPath,
    [property: JsonPropertyName("venv_created_at_utc")] string? VenvCreatedAtUtc,
    [property: JsonPropertyName("port")] string? Port,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("template_kind")] string? TemplateKind)
{
    /// <summary>从领域模型投影成对外 DTO。</summary>
    public static EnvMetadataItem From(EnvMetadata? metadata)
    {
        if (metadata is null)
        {
            return new EnvMetadataItem(null, null, null, null, null, null, null, null, null);
        }

        return new EnvMetadataItem(
            metadata.RootPath,
            metadata.PythonExecutable,
            metadata.VenvPath,
            metadata.ComfyuiSource,
            metadata.CustomNodesPath,
            metadata.VenvCreatedAtUtc?.ToString("O"),
            metadata.Port,
            metadata.Status,
            metadata.TemplateKind);
    }
}

/// <summary>
/// v1.0.0.x (2026-11-01) T5:环境日志尾部的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Path">日志文件绝对路径。</param>
/// <param name="Lines">日志行(按文件顺序)。</param>
/// <param name="Truncated">是否因为字节上限截掉了首行。</param>
public sealed record EnvLogTailItem(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("lines")] IReadOnlyList<string> Lines,
    [property: JsonPropertyName("truncated")] bool Truncated);

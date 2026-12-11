using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-01) T6:<b>L2 写 tool —— 环境生命周期</b>(3 个:
/// <c>env_create</c> / <c>env_start</c> / <c>env_stop</c>)。
///
/// <para><b>形状</b>(conventions §1 / Ruling 12):非静态 <c>sealed</c> 类 + <b>构造注入</b> +
/// 公开实例方法;依赖全走构造函数 ⇒ 服务对象不会进 JSON schema。</para>
///
/// <para><b>🔴 L2 = 有副作用</b>:这三个 tool 会建目录、装 venv、拉起 / 杀掉进程、
/// 写本地环境数据库。tool 描述里<b>必须</b>明写「有写副作用」,让 AI 知道它们不是纯只读
/// (与 T5 <c>node_rescan</c> 同一约定)。</para>
///
/// <para><b>依赖选型</b>(Ruling 17 / Ruling 27):
/// <list type="bullet">
/// <item><description><see cref="IEnvironmentRepository"/> —— 查 env(接口,可手写 fake)。</description></item>
/// <item><description><see cref="IEnvCreator"/> / <see cref="IEnvLauncher"/> —— Ruling 17 的窄端口:
/// <c>EnvCreatorService</c> / <c>ProcessLauncher</c> 都是 <c>sealed</c> + 非 <c>virtual</c>,
/// 替身不了,只能在外面包适配器。</description></item>
/// <item><description><see cref="Settings"/> —— 取 <c>Templates</c>(模板配置的唯一来源)。</description></item>
/// <item><description><c>projectRoot</c> —— 兜底模板 <c>TemplateConfigDefaults.ComfyUi()</c> 需要它。</description></item>
/// </list></para>
///
/// <para><b>🔴 模板取值(Ruling 28,最易错)</b>:MCP <b>没有</b>「新建环境对话框」,
/// 所以不能照抄 UI 的 <c>LocalSourceDir = TemplateSource</c>(那是 UI 里可编辑的文本框)。
/// 这里必须取 <c>template.LocalSourceDir</c>(配置里的值),并且<b>不</b>把它解析成绝对路径 ——
/// 绝对路径由 <c>EnvCreatorService</c> 权威地解析(它知道 <c>SystemTemplateLibraryDir</c>)。</para>
///
/// <para><b>端口占用</b>:启动失败时端口冲突 ⇒ <c>PORT_IN_USE</c>、其余 ⇒
/// <c>SERVICE_LAUNCH_FAILED</c>(分流由 <see cref="McpErrorMapper"/> 对
/// <c>ServiceLaunchException</c> 完成)。</para>
/// </summary>
public sealed class EnvLifecycleTools
{
    /// <summary>创建环境 tool 名。</summary>
    public const string EnvCreateToolName = "env_create";

    /// <summary>
    /// 创建环境 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。
    ///
    /// <para><b>🔴 Ruling 68 —— 描述不许「空承诺」</b>:原先这句写的是
    /// 「pythonExe(可选,指定 python 解释器路径,<b>不传则用服务默认值</b>)」,
    /// 而服务层<b>根本没有「默认值」</b> —— 不传就一路走到 <c>VenvCreator</c> 抛异常,
    /// AI 拿到的却是「创建 venv 失败」这种对它毫无用的信息 ⇒ 会拿同一组参数反复重试。
    /// ⇒ 改成说清「不传时会用什么、什么时候会失败」。</para>
    /// </summary>
    public const string EnvCreateToolDescription =
        "创建一个新的 ComfyUI 环境(有写副作用:会建 venv、复制模板源码、写入本地环境数据库)。"
        + "参数:name(必填,环境名称,不能为空);templateKind(可选,模板类型,默认 ComfyUI;"
        + "该模板在配置里找不到时回退到内置 ComfyUI 模板,不会报错);"
        + "pythonExe(可选,指定 python 解释器路径,不传则用 Settings 里当前激活的解释器;"
        + "两者都没有时返回 INVALID_ARGUMENT);"
        + "port(可选,指定端口,取值 1-65535,不传则自动分配空闲端口);notes(可选,备注)。"
        + "返回 JSON 字符串,是新建环境的: id、name、status、port、root_path、template_kind、notes。"
        + "环境名重复、模板源码缺失、python 不存在等情况会返回相应错误码。"
        + "失败时返回 code=ENV_CREATE_FAILED,细分原因见 detail.cause_code。";

    /// <summary>启动环境 tool 名。</summary>
    public const string EnvStartToolName = "env_start";

    /// <summary>启动环境 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string EnvStartToolDescription =
        "启动指定环境(有写副作用:会拉起 python 进程并占用端口)。"
        + "参数:envId(必填,环境 id)。"
        + "返回 JSON 字符串,含:port(该环境使用的端口)、log_file_path(该环境本次启动的操作日志文件路径)。"
        + "环境不存在时返回 ENV_NOT_FOUND;端口被占用时返回 PORT_IN_USE;其它启动失败返回 SERVICE_LAUNCH_FAILED。";

    /// <summary>停止环境 tool 名。</summary>
    public const string EnvStopToolName = "env_stop";

    /// <summary>停止环境 tool 描述 —— AI 靠它判断何时调用。<b>不要留空</b>。</summary>
    public const string EnvStopToolDescription =
        "停止指定环境(有写副作用:会结束该环境的进程树)。"
        + "参数:envId(必填,环境 id);timeoutSeconds(可选,优雅退出等待秒数,默认 3,取值 1-300)。"
        + "返回 JSON 字符串,含:stopped(是否已停止,成功为 true)、env_id、env_name。"
        + "环境不存在时返回 ENV_NOT_FOUND。";

    /// <summary>端口取值下界。</summary>
    private const int MinPort = 1;

    /// <summary>端口取值上界。</summary>
    private const int MaxPort = 65535;

    /// <summary>停止等待秒数下界。</summary>
    private const int MinTimeoutSeconds = 1;

    /// <summary>停止等待秒数上界。</summary>
    private const int MaxTimeoutSeconds = 300;

    /// <summary>默认模板类型。</summary>
    private const string DefaultTemplateKind = "ComfyUI";

    private readonly IEnvironmentRepository _envRepo;
    private readonly IEnvCreator _envCreator;
    private readonly IEnvLauncher _envLauncher;
    private readonly Settings _settings;
    private readonly string _projectRoot;

    /// <summary>
    /// 构造 tool 实例。
    /// </summary>
    /// <param name="envRepo">环境仓库(接口)。</param>
    /// <param name="envCreator">环境创建端口(Ruling 17)。</param>
    /// <param name="envLauncher">环境启停端口(Ruling 17 / Ruling 27)。</param>
    /// <param name="settings">应用设置 —— 模板配置来源。</param>
    /// <param name="projectRoot">项目根目录 —— 兜底模板需要。</param>
    public EnvLifecycleTools(
        IEnvironmentRepository envRepo,
        IEnvCreator envCreator,
        IEnvLauncher envLauncher,
        Settings settings,
        string projectRoot)
    {
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _envCreator = envCreator ?? throw new ArgumentNullException(nameof(envCreator));
        _envLauncher = envLauncher ?? throw new ArgumentNullException(nameof(envLauncher));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _projectRoot = projectRoot ?? string.Empty;
    }

    /// <summary>
    /// 创建环境。
    /// </summary>
    /// <param name="name">环境名(必填,非空)。</param>
    /// <param name="templateKind">模板类型(默认 ComfyUI)。</param>
    /// <param name="pythonExe">python 解释器路径(可选)。</param>
    /// <param name="port">端口(可选,1-65535)。</param>
    /// <param name="notes">备注(可选)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>新建环境的 JSON 字符串。</returns>
    public Task<string> EnvCreateAsync(
        string name,
        string templateKind = DefaultTemplateKind,
        string? pythonExe = null,
        int? port = null,
        string? notes = null,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var envName = RequireName(name);
            var kind = NormalizeTemplateKind(templateKind);
            // 🔴 校验顺序:便宜的纯参数校验在前(端口 / 备注),
            // 需要查 Settings 的解释器解析在后 —— 这样「端口越界」报出来的是
            // 端口的问题,而不是被「没配 python 解释器」抢先。
            var portValue = ValidatePort(port);
            var noteText = NormalizeOptionalText(notes);
            var python = ResolvePythonExe(pythonExe);

            var templateConfig = BuildTemplateConfig(kind);

            var created = await _envCreator
                .CreateAsync(envName, templateConfig, python, portValue, noteText, ct)
                .ConfigureAwait(false);

            if (created is null)
            {
                throw new McpToolException(McpErrorMapper.Internal, "创建环境后没有拿到环境信息");
            }

            return JsonSerializer.Serialize(EnvCreatedItem.From(created), McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 启动环境。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>含 port / log_file_path 的 JSON 字符串。</returns>
    public Task<string> EnvStartAsync(string envId, CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = McpEnvIdValidator.Require(envId);
            var env = RequireEnv(id);

            await _envLauncher.StartAsync(env, ct).ConfigureAwait(false);

            // 日志路径由端口转发 —— ProcessLauncher 只活在适配器内部(MCP 没有对话框,
            // 日志根目录是适配器才知道的细节)。
            var logFilePath = _envLauncher.LogFilePath(env.Name ?? string.Empty, env.Id ?? id);

            var dto = new EnvStartItem(env.Port, logFilePath);

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    /// <summary>
    /// 停止环境。
    /// </summary>
    /// <param name="envId">环境 id(必填)。</param>
    /// <param name="timeoutSeconds">优雅退出等待秒数(默认 3,1-300)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>含 stopped / env_id / env_name 的 JSON 字符串。</returns>
    public Task<string> EnvStopAsync(
        string envId,
        int timeoutSeconds = 3,
        CancellationToken ct = default)
        => McpToolRunner.RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var id = McpEnvIdValidator.Require(envId);
            var env = RequireEnv(id);
            var timeout = ValidateTimeout(timeoutSeconds);

            await _envLauncher.StopAsync(env, timeout, ct).ConfigureAwait(false);

            var dto = new EnvStopItem(true, env.Id ?? id, env.Name ?? string.Empty);

            return JsonSerializer.Serialize(dto, McpToolRunner.JsonOpts);
        }, ct);

    // —— 内部实现 ————————————————————————————————————————————————

    /// <summary>校验环境名 —— 空串 / 空白算「没给参数」(INVALID_ARGUMENT)。</summary>
    private static string RequireName(string name)
    {
        var value = (name ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            throw new ArgumentException("name 不能为空 —— 请提供环境名称", nameof(name));
        }

        return value;
    }

    /// <summary>取环境 —— 不存在则抛 <c>ENV_NOT_FOUND</c>。</summary>
    private Environment RequireEnv(string envId)
        => _envRepo.Get(envId)
           ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {envId} 不存在");

    /// <summary>
    /// 归一化模板类型 —— 空白一律按默认 <c>ComfyUI</c> 处理(不报错,与「模板找不到就回退」一致)。
    /// </summary>
    private static string NormalizeTemplateKind(string templateKind)
    {
        var kind = (templateKind ?? string.Empty).Trim();
        return kind.Length == 0 ? DefaultTemplateKind : kind;
    }

    /// <summary>
    /// 归一化可选文本 —— <b>空串 / 空白 ⇒ null(当没传)</b>,其余去空白。
    ///
    /// <para>T6 fix round 1 / M3:AI 很容易把「没填」序列化成 <c>""</c>,
    /// 若当成非法参数报错,AI 会反复重试同一个空串;UI 侧的做法也是「空 ⇒ null」。
    /// ⇒ 可选参数一律按「空 ⇒ 不传」处理。</para>
    /// </summary>
    private static string? NormalizeOptionalText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    /// <summary>
    /// 解析 <c>pythonExe</c> —— <b>T6.1 / Ruling 68 的兑现点</b>。
    ///
    /// <para><b>为什么不能只 trim</b>:服务层<b>没有「默认值」</b> ——
    /// <c>pythonExe</c> 传空 ⇒ <c>EnvCreatorService</c> 跳过 <c>File.Exists</c> 检查
    /// ⇒ 一路走到 <c>VenvCreator</c> 抛异常 ⇒ AI 收到的是「创建 venv 失败」,
    /// 而真实原因是「你没告诉我用哪个 python」⇒ <b>AI 会拿同一组参数反复重试</b>
    /// (错误的行动建议比不给错误码更糟)。</para>
    ///
    /// <para><b>三段式</b>(与 <c>EnvCreateToolDescription</c> 的承诺逐字对应):
    /// <list type="number">
    /// <item><description>AI <b>显式传了</b>非空 <c>pythonExe</c> ⇒ 原样使用(trim),
    /// <b>不解析</b> —— AI 明确给了路径,它就是权威的;</description></item>
    /// <item><description>AI <b>没传</b>(或传了空白串)⇒ 走 UI 同款解析:
    /// 从 <see cref="Settings.ActivePythonInterpreterName"/> 找
    /// <see cref="Settings.PythonInterpreters"/> 里 <c>Name</c> 匹配的那条 ⇒ 取
    /// <see cref="PythonInterpreter.Path"/> ⇒ 相对路径则拼 <c>_projectRoot</c>
    /// (v1.0.0.x 解释器 Path 存相对路径,跟 EnvsDir / Models 一样 green-portable);</description></item>
    /// <item><description>解析不到 ⇒ 抛 <see cref="McpToolException"/> +
    /// <see cref="McpErrorMapper.InvalidArgument"/>(⇒ 对外 <c>INVALID_ARGUMENT</c>),
    /// <b>不</b>调 <c>_envCreator</c>。</description></item>
    /// </list></para>
    ///
    /// <para><b>权威参照</b>:<c>ViewModels/CreateEnvDialogViewModel.cs</c> 里的同款解析
    /// (本方法逐字照抄那段逻辑)⇒ 两个入口语义一致但<b>分层清晰</b>:
    /// 解析在 tool 层,<b>服务层语义不变</b>(GUI 传空仍然是合法的)。</para>
    /// </summary>
    /// <param name="pythonExe">AI 传入的解释器路径(可空)。</param>
    /// <returns>要交给 <c>IEnvCreator.CreateAsync</c> 的解释器路径(非空)。</returns>
    /// <exception cref="McpToolException">
    /// 未传 <c>pythonExe</c> 且 Settings 里没有可用的解释器 ⇒ <c>INVALID_ARGUMENT</c>。
    /// </exception>
    private string ResolvePythonExe(string? pythonExe)
    {
        var explicitPath = NormalizeOptionalText(pythonExe);
        if (explicitPath is not null)
        {
            // 显式值优先 —— AI 明确指定了路径,不解析、不校验存在性
            // (存在性由服务层权威判定,报出的错误更准确)。
            return explicitPath;
        }

        var active = _settings.PythonInterpreters
            .FirstOrDefault(p => p.Name == _settings.ActivePythonInterpreterName);

        // v1.0.0.x: 解释器 Path 存相对路径(SettingsDefaults.Apply auto-seed 时用相对
        // 路径存盘,跟 EnvsDir / Models 一样 green-portable),运行时拼 projectRoot 解析。
        // 绝对路径(用户手动 Browse 选的)原样返回。
        var rawPath = active?.Path ?? "";
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new McpToolException(
                McpErrorMapper.InvalidArgument,
                "未指定 pythonExe,且 Settings 里没有可用的 python 解释器"
                + $"(ActivePythonInterpreterName=\"{_settings.ActivePythonInterpreterName}\" 未匹配到任何解释器)"
                + "—— 请显式传入 pythonExe");
        }

        return !Path.IsPathRooted(rawPath)
            ? Path.Combine(_projectRoot, rawPath)
            : rawPath;
    }

    /// <summary>校验端口 —— 给了必须在 1-65535 之间。</summary>
    private static int? ValidatePort(int? port)
    {
        if (!port.HasValue)
        {
            return null;
        }

        if (port.Value < MinPort || port.Value > MaxPort)
        {
            throw new ArgumentOutOfRangeException(
                nameof(port),
                port.Value,
                $"port 必须在 {MinPort}-{MaxPort} 之间");
        }

        return port.Value;
    }

    /// <summary>校验停止等待秒数 —— 必须在 1-300 之间。</summary>
    private static int ValidateTimeout(int timeoutSeconds)
    {
        if (timeoutSeconds < MinTimeoutSeconds || timeoutSeconds > MaxTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeoutSeconds),
                timeoutSeconds,
                $"timeoutSeconds 必须在 {MinTimeoutSeconds}-{MaxTimeoutSeconds} 之间");
        }

        return timeoutSeconds;
    }

    /// <summary>
    /// 按请求的模板类型解析出 <see cref="TemplateConfig"/>。
    ///
    /// <para><b>取值逻辑照抄 UI</b>(<c>CreateEnvDialogViewModel.BuildTemplateConfig()</c>),
    /// 只有一处刻意不同:<c>LocalSourceDir</c> 取 <c>template.LocalSourceDir</c>
    /// (配置里的值),<b>不是</b> UI 那个可编辑文本框的值 —— MCP 没有对话框。</para>
    ///
    /// <para><b>模板找不到 ⇒ 回退内置 ComfyUI 模板,不报错</b>(与 UI 一致):
    /// <c>Kind</c> 仍然是<b>请求的</b>类型,只有内容取内置模板。</para>
    /// </summary>
    private TemplateConfig BuildTemplateConfig(string requestedKind)
    {
        var templates = _settings.Templates;
        TemplateConfig? template = null;

        if (templates != null && templates.TryGetValue(requestedKind, out var found) && found != null)
        {
            template = found;
        }

        template ??= TemplateConfigDefaults.ComfyUi(_projectRoot);

        return new TemplateConfig
        {
            Kind = requestedKind,
            Name = template.Name,
            LocalSourceDir = template.LocalSourceDir,
            EntryScript = template.EntryScript,
            EntryArgs = template.EntryArgs,
            // v1.0.0.x (2026-12-11): Node / 模块入口字段必须一起带过来 ——
            // 否则 Node 模板(如 GifAnimate / MusicVoiceSplit)经 MCP 创建后会丢掉
            // EntryRuntime,退化成用 venv python 跑 .mjs,启动必挂。
            EntryModule = template.EntryModule,
            EntryWorkingDir = template.EntryWorkingDir,
            EntryRuntime = template.EntryRuntime,
            // 字典 / 列表要深拷贝,免 MCP 侧生成的环境与 Settings 里的模板共享引用
            EntryEnvVars = template.EntryEnvVars is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(template.EntryEnvVars),
            SetupCommands = template.SetupCommands is null
                ? new List<string>()
                : new List<string>(template.SetupCommands),
            RequirementsFile = template.RequirementsFile,
            ModelsSubdir = template.ModelsSubdir,
            ExtraJunctionTargets = new List<string>(template.ExtraJunctionTargets ?? new List<string>()),
            UserExtraArgs = template.UserExtraArgs,
            // Meta 只用于 UI 展示,但带上让 MCP 侧生成的 env 卡片也有「环境要求」信息
            Meta = template.Meta is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(template.Meta),
            Verified = template.Verified,
        };
    }
}

/// <summary>
/// v1.0.0.x (2026-11-01) T6:新建环境的<b>对外 JSON 形状</b>(AI 面向的扁平 DTO)。
///
/// <para>领域模型 <see cref="Environment"/> 不直接序列化 —— 只投影 AI 真正需要的字段。</para>
/// </summary>
/// <param name="Id">环境 id。</param>
/// <param name="Name">环境名。</param>
/// <param name="Status">环境状态(新建后一般是 stopped)。</param>
/// <param name="Port">端口(未分配时为 null)。</param>
/// <param name="RootPath">环境根目录。</param>
/// <param name="TemplateKind">模板类型。</param>
/// <param name="Notes">备注。</param>
public sealed record EnvCreatedItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("port")] int? Port,
    [property: JsonPropertyName("root_path")] string RootPath,
    [property: JsonPropertyName("template_kind")] string TemplateKind,
    [property: JsonPropertyName("notes")] string? Notes)
{
    /// <summary>从领域模型投影成对外 DTO。</summary>
    public static EnvCreatedItem From(Environment env) => new(
        env.Id ?? string.Empty,
        env.Name ?? string.Empty,
        env.Status ?? "stopped",
        env.Port,
        env.RootPath ?? string.Empty,
        env.TemplateKind ?? string.Empty,
        env.Notes);
}

/// <summary>
/// v1.0.0.x (2026-11-01) T6:启动结果的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Port">该环境使用的端口。</param>
/// <param name="LogFilePath">本次启动的操作日志文件路径。</param>
public sealed record EnvStartItem(
    [property: JsonPropertyName("port")] int? Port,
    [property: JsonPropertyName("log_file_path")] string LogFilePath);

/// <summary>
/// v1.0.0.x (2026-11-01) T6:停止结果的<b>对外 JSON 形状</b>。
/// </summary>
/// <param name="Stopped">是否已停止(成功为 true)。</param>
/// <param name="EnvId">被停止的环境 id。</param>
/// <param name="EnvName">被停止的环境名。</param>
public sealed record EnvStopItem(
    [property: JsonPropertyName("stopped")] bool Stopped,
    [property: JsonPropertyName("env_id")] string EnvId,
    [property: JsonPropertyName("env_name")] string EnvName);

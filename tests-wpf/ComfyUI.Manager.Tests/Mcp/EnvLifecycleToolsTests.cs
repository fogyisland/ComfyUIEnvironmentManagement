using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Adapters;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;
using EnvModel = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T6:<see cref="EnvLifecycleTools"/> 的单元测试(L2 写 —— 环境生命周期)。
///
/// <para><b>进程 / 磁盘边界</b>:本文件里没有任何一个 tool 会真的建 venv、复制源码、
/// 拉起或杀掉进程 —— <see cref="IEnvCreator"/> / <see cref="IEnvLauncher"/> 用手写 fake
/// (Ruling 17:<c>EnvCreatorService</c> / <c>ProcessLauncher</c> 都是 <c>sealed</c> + 非 <c>virtual</c>,
/// 替身不了,只能包端口);环境查询用内存 fake,不碰 SQLite。</para>
///
/// <para><b>对外契约(Ruling A)</b>:tool 返回的 JSON 字段名一律 snake_case;
/// description 里点名的字段必须真的出现在 JSON 里。</para>
///
/// <para><b>🔴 Ruling 27 守卫</b>:本文件有一条测试断言
/// <see cref="IEnvLauncher"/> 与 <see cref="ProcessLauncherEnvLauncher"/>
/// <b>都不实现 <see cref="IDisposable"/></b> —— 一旦实现,DI 容器关闭时会 Dispose
/// 底下的 <c>ProcessLauncher</c>,而它的 <c>Dispose()</c> 会 kill 掉用户正在跑的
/// env 进程树。</para>
/// </summary>
public sealed class EnvLifecycleToolsTests
{
    // —— fake 替身 ————————————————————————————————————————————————

    /// <summary>内存版环境仓库 —— 不碰 SQLite,也不碰磁盘。</summary>
    private sealed class FakeEnvironmentRepository : IEnvironmentRepository
    {
        private readonly List<EnvModel> _envs;

        public FakeEnvironmentRepository(params EnvModel[] envs)
        {
            _envs = envs.ToList();
        }

        public List<EnvModel> ListAll() => _envs.ToList();

        public EnvModel? Get(string envId)
            => _envs.FirstOrDefault(env => string.Equals(env.Id, envId, StringComparison.Ordinal));

        public void Upsert(EnvModel env)
        {
            var index = _envs.FindIndex(item => string.Equals(item.Id, env.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                _envs[index] = env;
                return;
            }

            _envs.Add(env);
        }

        public int? GetMaxPort()
            => _envs.Where(env => env.Port.HasValue).Select(env => env.Port!.Value).DefaultIfEmpty(0).Max();

        public int CountByStatus(string status)
            => _envs.Count(env => string.Equals(env.Status, status, StringComparison.Ordinal));
    }

    /// <summary>
    /// 手写的 env 创建替身 —— 记录收到的参数,并按配置返回结果 / 抛异常。
    /// </summary>
    private sealed class FakeEnvCreator : IEnvCreator
    {
        public int CallCount { get; private set; }

        public string? LastName { get; private set; }

        public TemplateConfig? LastTemplateConfig { get; private set; }

        public string? LastPythonExe { get; private set; }

        public int? LastPort { get; private set; }

        public string? LastNotes { get; private set; }

        /// <summary>配置后返回的环境对象。</summary>
        public EnvModel? Result { get; set; }

        /// <summary>配置后抛出的异常(模拟领域错误)。</summary>
        public Exception? ThrowOnCall { get; set; }

        public Task<EnvModel> CreateAsync(
            string name,
            TemplateConfig templateConfig,
            string? pythonExe,
            int? port,
            string? notes,
            CancellationToken ct)
        {
            CallCount++;
            LastName = name;
            LastTemplateConfig = templateConfig;
            LastPythonExe = pythonExe;
            LastPort = port;
            LastNotes = notes;

            if (ThrowOnCall is not null)
            {
                throw ThrowOnCall;
            }

            return Task.FromResult(Result ?? new EnvModel { Id = "env-fake", Name = name });
        }
    }

    /// <summary>手写的 env 启停替身 —— 记录调用,可配置抛异常。</summary>
    private sealed class FakeEnvLauncher : IEnvLauncher
    {
        public int StartCallCount { get; private set; }

        public int StopCallCount { get; private set; }

        public EnvModel? LastStartedEnv { get; private set; }

        public EnvModel? LastStoppedEnv { get; private set; }

        public int? LastStopTimeoutSeconds { get; private set; }

        /// <summary>启动时抛出的异常。</summary>
        public Exception? ThrowOnStart { get; set; }

        /// <summary>停止时抛出的异常。</summary>
        public Exception? ThrowOnStop { get; set; }

        /// <summary>日志路径的返回值(替身不落盘)。</summary>
        public string LogPath { get; set; } = @"C:\envs\logs\env\demo\2026-11-02.log";

        public Task StartAsync(EnvModel env, CancellationToken ct)
        {
            StartCallCount++;
            LastStartedEnv = env;

            if (ThrowOnStart is not null)
            {
                throw ThrowOnStart;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(EnvModel env, int timeoutSeconds, CancellationToken ct)
        {
            StopCallCount++;
            LastStoppedEnv = env;
            LastStopTimeoutSeconds = timeoutSeconds;

            if (ThrowOnStop is not null)
            {
                throw ThrowOnStop;
            }

            return Task.CompletedTask;
        }

        public string LogFilePath(string envName, string envId) => LogPath;
    }

    // —— 工具方法 ——————————————————————————————————————————————————

    /// <summary>造一个 tool 实例(全部依赖都是内存替身)。</summary>
    private static EnvLifecycleTools CreateTool(
        FakeEnvironmentRepository repo,
        FakeEnvCreator creator,
        FakeEnvLauncher launcher,
        Settings? settings = null,
        string projectRoot = @"C:\ComfyUI")
        => new EnvLifecycleTools(repo, creator, launcher, settings ?? new Settings(), projectRoot);

    /// <summary>
    /// 造一份「Settings 里有一个当前激活的 python 解释器」的设置。
    ///
    /// <para>T6.1:<c>env_create</c> 的 <c>pythonExe</c> 现在是<b>三段式</b>解析
    /// (显式值优先 → 没传则查 Settings → 查不到报 INVALID_ARGUMENT)⇒
    /// 默认的 <c>new Settings()</c>(解释器列表为空)会让所有「没传 pythonExe」的
    /// env_create 调用失败 ⇒ 需要走到创建阶段的测试必须显式提供解释器。</para>
    /// </summary>
    /// <param name="interpreterPath">解释器路径(相对或绝对皆可)。</param>
    /// <param name="interpreterName">解释器名(与 <c>ActivePythonInterpreterName</c> 匹配)。</param>
    private static Settings SettingsWithPython(string interpreterPath, string interpreterName = "python")
    {
        var settings = new Settings
        {
            ActivePythonInterpreterName = interpreterName,
        };
        settings.PythonInterpreters.Add(new PythonInterpreter
        {
            Name = interpreterName,
            Path = interpreterPath,
        });
        return settings;
    }

    /// <summary>读错误 envelope 的 code。</summary>
    private static string ReadErrorCode(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }

    /// <summary>读错误 envelope 的 detail 里某个键的值(缺键 ⇒ 失败)。</summary>
    private static string ReadErrorDetail(string json, string key)
    {
        using var doc = JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");

        // 🔴 用 TryGetProperty 而不是 GetProperty —— 后者缺键时抛 KeyNotFoundException,
        // 断言信息里看不到实际的 JSON,排障时只能靠猜。
        Assert.True(
            error.TryGetProperty("detail", out var detail),
            $"错误 envelope 里没有 detail 字段:{json}");
        Assert.True(
            detail.TryGetProperty(key, out var value),
            $"错误 envelope 的 detail 里没有 '{key}' 字段:{json}");
        return value.GetString() ?? string.Empty;
    }

    /// <summary>断言返回的是成功 body(不是错误 envelope)。</summary>
    private static void AssertNotError(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.False(
            doc.RootElement.TryGetProperty("error", out _),
            $"期望成功 body,实际拿到错误 envelope:{json}");
    }

    // —— env_create ————————————————————————————————————————————————

    [Fact]
    public async Task EnvCreateAsync_Success_ReturnsCreatedEnvJson()
    {
        var creator = new FakeEnvCreator
        {
            Result = new EnvModel
            {
                Id = "env-abcd1234",
                Name = "demo",
                Port = 8188,
                RootPath = @"C:\envs\demo",
                Status = "stopped",
                TemplateKind = "ComfyUI",
            },
        };
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            creator,
            new FakeEnvLauncher(),
            SettingsWithPython(@"C:\py\python.exe"));

        var json = await tool.EnvCreateAsync("demo");

        AssertNotError(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("env-abcd1234", root.GetProperty("id").GetString());
        Assert.Equal("demo", root.GetProperty("name").GetString());
        Assert.Equal(8188, root.GetProperty("port").GetInt32());
        Assert.Equal(@"C:\envs\demo", root.GetProperty("root_path").GetString());
        Assert.Equal("ComfyUI", root.GetProperty("template_kind").GetString());
        Assert.Equal("stopped", root.GetProperty("status").GetString());

        Assert.Equal(1, creator.CallCount);
        Assert.Equal("demo", creator.LastName);
    }

    [Fact]
    public async Task EnvCreateAsync_PassesOptionalParametersThrough()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher());

        await tool.EnvCreateAsync("demo", templateKind: "ComfyUI", pythonExe: @"C:\py\python.exe", port: 9000, notes: "备注");

        Assert.Equal(1, creator.CallCount);
        Assert.Equal(@"C:\py\python.exe", creator.LastPythonExe);
        Assert.Equal(9000, creator.LastPort);
        Assert.Equal("备注", creator.LastNotes);
    }

    [Fact]
    public async Task EnvCreateAsync_EmptyName_ReturnsInvalidArgument_AndDoesNotCreate()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher());

        var json = await tool.EnvCreateAsync("   ");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, creator.CallCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public async Task EnvCreateAsync_PortOutOfRange_ReturnsInvalidArgument_AndDoesNotCreate(int port)
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher());

        var json = await tool.EnvCreateAsync("demo", port: port);

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, creator.CallCount);
    }

    /// <summary>
    /// 模板类型在配置里找不到 ⇒ 回退内置 ComfyUI 模板,<b>不报错</b>;
    /// 但 <c>Kind</c> 仍然是<b>请求的</b>类型(与 UI 的 BuildTemplateConfig 一致)。
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_UnknownKind_FallsBackToDefaultTemplate_WithoutError()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            creator,
            new FakeEnvLauncher(),
            SettingsWithPython(@"C:\py\python.exe"));

        var json = await tool.EnvCreateAsync("demo", templateKind: "NotInstalledKind");

        AssertNotError(json);
        Assert.Equal(1, creator.CallCount);
        Assert.NotNull(creator.LastTemplateConfig);
        Assert.Equal("NotInstalledKind", creator.LastTemplateConfig!.Kind);
        Assert.Equal("ComfyUI", creator.LastTemplateConfig.LocalSourceDir);
        Assert.Equal("main.py", creator.LastTemplateConfig.EntryScript);
    }

    /// <summary>
    /// 🔴 最易错的一处:模板存在时,源码目录必须取配置里的 <c>LocalSourceDir</c>,
    /// <b>不是</b> UI 那个可编辑文本框的值(MCP 没有对话框)。
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_KnownKind_UsesTemplateLocalSourceDir_AndCopiesJunctionTargets()
    {
        var settings = SettingsWithPython(@"C:\py\python.exe");
        settings.Templates["Forge"] = new TemplateConfig
        {
            Kind = "Forge",
            Name = "Forge",
            LocalSourceDir = "Forge",
            EntryScript = "webui.py",
            ExtraJunctionTargets = new List<string> { "models" },
        };

        var creator = new FakeEnvCreator();
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher(), settings);

        var json = await tool.EnvCreateAsync("demo", templateKind: "Forge");

        AssertNotError(json);
        Assert.Equal(1, creator.CallCount);
        Assert.NotNull(creator.LastTemplateConfig);
        Assert.Equal("Forge", creator.LastTemplateConfig!.Kind);
        Assert.Equal("Forge", creator.LastTemplateConfig.LocalSourceDir);
        Assert.Equal("webui.py", creator.LastTemplateConfig.EntryScript);
        Assert.Equal(new[] { "models" }, creator.LastTemplateConfig.ExtraJunctionTargets);

        // 必须是副本 —— 改了 tool 传出去的列表不能污染用户的配置。
        Assert.NotSame(settings.Templates["Forge"].ExtraJunctionTargets, creator.LastTemplateConfig.ExtraJunctionTargets);
    }

    /// <summary>
    /// 领域异常(创建失败)⇒ tool 返回<b>粗粒度稳定码 ENV_CREATE_FAILED</b> +
    /// <c>detail.cause_code = 领域码</c>,而不是把异常抛给调用方。
    ///
    /// <para>T6 fix round 1 / I2:fake 抛的是<b>真的</b>
    /// <see cref="EnvCreatorService.CreateEnvException"/>(生产里适配器原样放行它),
    /// 断言的是 <c>McpErrorMapper</c> 的 CreateEnvException 分支:
    /// 粗码 <c>ENV_CREATE_FAILED</c> + 细码 <c>detail.cause_code</c> —— 两样都在。</para>
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_CreationFailure_ReturnsEnvCreateFailed_WithCauseCode()
    {
        var creator = new FakeEnvCreator
        {
            ThrowOnCall = new EnvCreatorService.CreateEnvException("ENV_NAME_DUPLICATE", "环境名已存在"),
        };
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            creator,
            new FakeEnvLauncher(),
            SettingsWithPython(@"C:\py\python.exe"));

        var json = await tool.EnvCreateAsync("demo");

        Assert.Equal(McpErrorMapper.EnvCreateFailed, ReadErrorCode(json));
        Assert.Equal("ENV_NAME_DUPLICATE", ReadErrorDetail(json, "cause_code"));
    }

    /// <summary>
    /// T6 fix round 1 / M3:可选参数传空串 ⇒ 当作「没传」(null),不报错。
    /// AI 很容易把「没填」序列化成 <c>""</c>,报错会让它反复重试同一个空串。
    ///
    /// <para>🔴 T6.1 语义更新:<c>pythonExe</c> 传空白串 ⇒ <b>等价于没传</b>
    /// ⇒ 走 Settings 解析 ⇒ 拿到的是解析出的解释器路径(不是 null)。
    /// <c>notes</c> 传空串仍是 null(它没有「默认值」这层概念)。</para>
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_BlankOptionalText_IsTreatedAsNotProvided()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            creator,
            new FakeEnvLauncher(),
            SettingsWithPython(@"C:\py\python.exe"));

        var json = await tool.EnvCreateAsync("demo", pythonExe: "   ", notes: "");

        AssertNotError(json);
        Assert.Equal(1, creator.CallCount);
        Assert.Equal(@"C:\py\python.exe", creator.LastPythonExe);
        Assert.Null(creator.LastNotes);
    }

    // —— T6.1:pythonExe 的三段式解析 ————————————————————————————

    /// <summary>
    /// T6.1 / notes §1.6 第 1 行:不传 <c>pythonExe</c> + Settings 里的解释器是
    /// <b>相对路径</b> ⇒ 解析成 <c>&lt;projectRoot&gt;\&lt;relative&gt;</c>
    /// (v1.0.0.x 的解释器 Path 存相对路径,跟 EnvsDir / Models 一样 green-portable)。
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_NoPythonExe_UsesSettingsInterpreter_ResolvingRelativePathAgainstProjectRoot()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            creator,
            new FakeEnvLauncher(),
            SettingsWithPython(@"runtimes\python\python.exe"),
            projectRoot: @"C:\ComfyUI");

        var json = await tool.EnvCreateAsync("demo");

        AssertNotError(json);
        Assert.Equal(1, creator.CallCount);
        Assert.Equal(
            System.IO.Path.Combine(@"C:\ComfyUI", @"runtimes\python\python.exe"),
            creator.LastPythonExe);
    }

    /// <summary>
    /// T6.1 / notes §1.6 第 2 行:Settings 里的解释器是<b>绝对路径</b> ⇒ 原样使用,
    /// 不拼 projectRoot。
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_NoPythonExe_UsesSettingsInterpreter_AbsolutePathUnchanged()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            creator,
            new FakeEnvLauncher(),
            SettingsWithPython(@"D:\Tools\python311\python.exe"),
            projectRoot: @"C:\ComfyUI");

        var json = await tool.EnvCreateAsync("demo");

        AssertNotError(json);
        Assert.Equal(1, creator.CallCount);
        Assert.Equal(@"D:\Tools\python311\python.exe", creator.LastPythonExe);
    }

    /// <summary>
    /// T6.1 / notes §1.6 第 3 行:Settings 里 <c>ActivePythonInterpreterName</c>
    /// <b>匹配不到</b>任何解释器 ⇒ 返回 <c>INVALID_ARGUMENT</c>
    /// (❌ <b>不是</b> <c>ENV_CREATE_FAILED</c> / <c>VENV_CREATE_FAILED</c>),
    /// 且<b>不调用</b> <c>_envCreator</c>。
    ///
    /// <para>🔴 这是本 task 的立论点:旧行为是「一路走到 <c>VenvCreator</c> 抛异常」,
    /// AI 读到的是「创建 venv 失败」—— 对它毫无用处 ⇒ 会拿同一组参数反复重试。
    /// ⇒ 必须报一个<b>可行动</b>的错误码 + 说清要做什么。</para>
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_NoPythonExe_AndNoInterpreterInSettings_ReturnsInvalidArgument_AndDoesNotCreate()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher());

        var json = await tool.EnvCreateAsync("demo");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, creator.CallCount);

        // 错误消息要说清「要做什么」—— AI 靠它决定下一步动作。
        using var doc = JsonDocument.Parse(json);
        var message = doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? string.Empty;
        Assert.Contains("pythonExe", message);
        Assert.Contains("解释器", message);
    }

    /// <summary>
    /// T6.1 / notes §1.6 第 4 行:AI <b>显式传了</b> <c>pythonExe</c> 而 Settings 里
    /// <b>没有</b>解释器 ⇒ <b>显式值优先</b> ⇒ 正常创建(不报 INVALID_ARGUMENT)。
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_ExplicitPythonExe_WinsOverMissingSettingsInterpreter()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher());

        var json = await tool.EnvCreateAsync("demo", pythonExe: @"C:\py\python.exe");

        AssertNotError(json);
        Assert.Equal(1, creator.CallCount);
        Assert.Equal(@"C:\py\python.exe", creator.LastPythonExe);
    }

    /// <summary>
    /// T6.1 / notes §1.6 第 5 行:显式传<b>空白串</b> ⇒ 等价于没传 ⇒ 走解析分支。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public async Task EnvCreateAsync_BlankPythonExe_IsTreatedAsNotProvided_AndResolvesFromSettings(string blank)
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            creator,
            new FakeEnvLauncher(),
            SettingsWithPython(@"C:\py\python.exe"));

        var json = await tool.EnvCreateAsync("demo", pythonExe: blank);

        AssertNotError(json);
        Assert.Equal(1, creator.CallCount);
        Assert.Equal(@"C:\py\python.exe", creator.LastPythonExe);
    }

    /// <summary>
    /// T6.1 / notes §1.6 第 3 行的补充:<c>ActivePythonInterpreterName</c> 能匹配到一个
    /// 解释器,但那个解释器的 <c>Path</c> 是<b>空串</b> ⇒ 同样算「没有可用的解释器」
    /// ⇒ <c>INVALID_ARGUMENT</c>(不能把空路径塞给服务层,那正是旧行为会掉进去的坑)。
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_InterpreterFoundButPathBlank_ReturnsInvalidArgument_AndDoesNotCreate()
    {
        var creator = new FakeEnvCreator();
        var tool = CreateTool(
            new FakeEnvironmentRepository(),
            creator,
            new FakeEnvLauncher(),
            SettingsWithPython("   "));

        var json = await tool.EnvCreateAsync("demo");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, creator.CallCount);
    }

    /// <summary>
    /// T6.1 / notes §1.6 第 3 行的补充:<c>ActivePythonInterpreterName</c> 指向一个
    /// <b>不存在</b>的解释器名(名字对不上)⇒ <c>INVALID_ARGUMENT</c>。
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_ActiveInterpreterNameDoesNotMatchAny_ReturnsInvalidArgument_AndDoesNotCreate()
    {
        var settings = SettingsWithPython(@"C:\py\python.exe", interpreterName: "python");
        settings.ActivePythonInterpreterName = "not-installed-python";

        var creator = new FakeEnvCreator();
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher(), settings);

        var json = await tool.EnvCreateAsync("demo");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, creator.CallCount);
    }

    /// <summary>
    /// T6.1 §4:description 必须写明「失败时返回 code=ENV_CREATE_FAILED,
    /// 细分原因见 detail.cause_code」—— 否则 AI 看不到这个能力(白修)。
    /// </summary>
    [Fact]
    public void EnvCreateToolDescription_MentionsEnvCreateFailedAndCauseCode()
    {
        Assert.Contains("ENV_CREATE_FAILED", EnvLifecycleTools.EnvCreateToolDescription);
        Assert.Contains("cause_code", EnvLifecycleTools.EnvCreateToolDescription);
    }

    /// <summary>
    /// T6.1 / Ruling 68:<b>description 承诺的行为必须真的兑现</b> ——
    /// 「不传则用 Settings 里当前激活的解释器」+「两者都没有时返回 INVALID_ARGUMENT」。
    /// 这条测试是「description 与实现不得脱节」的守卫。
    /// </summary>
    [Fact]
    public void EnvCreateToolDescription_PromisesSettingsInterpreterAndInvalidArgument()
    {
        Assert.Contains("Settings", EnvLifecycleTools.EnvCreateToolDescription);
        Assert.Contains("INVALID_ARGUMENT", EnvLifecycleTools.EnvCreateToolDescription);
    }

    // —— env_start —————————————————————————————————————————————————

    [Fact]
    public async Task EnvStartAsync_EnvNotFound_ReturnsEnvNotFound_AndDoesNotStart()
    {
        var launcher = new FakeEnvLauncher();
        var tool = CreateTool(new FakeEnvironmentRepository(), new FakeEnvCreator(), launcher);

        var json = await tool.EnvStartAsync("env-missing");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, launcher.StartCallCount);
    }

    [Fact]
    public async Task EnvStartAsync_Success_ReturnsPortAndLogFilePath()
    {
        var env = new EnvModel { Id = "env-1", Name = "demo", Port = 8188 };
        var launcher = new FakeEnvLauncher { LogPath = @"C:\envs\logs\env\demo\2026-11-02.log" };
        var tool = CreateTool(new FakeEnvironmentRepository(env), new FakeEnvCreator(), launcher);

        var json = await tool.EnvStartAsync("env-1");

        AssertNotError(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(8188, root.GetProperty("port").GetInt32());
        Assert.Equal(@"C:\envs\logs\env\demo\2026-11-02.log", root.GetProperty("log_file_path").GetString());

        Assert.Equal(1, launcher.StartCallCount);
        Assert.Same(env, launcher.LastStartedEnv);
    }

    /// <summary>端口被占用 ⇒ PORT_IN_USE(而不是笼统的启动失败)。</summary>
    [Fact]
    public async Task EnvStartAsync_PortInUse_ReturnsPortInUse()
    {
        var env = new EnvModel { Id = "env-1", Name = "demo", Port = 8188 };
        var launcher = new FakeEnvLauncher
        {
            ThrowOnStart = new ServiceLaunchException("端口 8188 已被占用,无法启动 env 'demo'"),
        };
        var tool = CreateTool(new FakeEnvironmentRepository(env), new FakeEnvCreator(), launcher);

        var json = await tool.EnvStartAsync("env-1");

        Assert.Equal(McpErrorMapper.PortInUse, ReadErrorCode(json));
    }

    /// <summary>端口没被占用、但启动本身失败 ⇒ SERVICE_LAUNCH_FAILED。</summary>
    [Fact]
    public async Task EnvStartAsync_OtherLaunchFailure_ReturnsServiceLaunchFailed()
    {
        var env = new EnvModel { Id = "env-1", Name = "demo", Port = 8188 };
        var launcher = new FakeEnvLauncher
        {
            ThrowOnStart = new ServiceLaunchException("无法启动 python 进程"),
        };
        var tool = CreateTool(new FakeEnvironmentRepository(env), new FakeEnvCreator(), launcher);

        var json = await tool.EnvStartAsync("env-1");

        Assert.Equal(McpErrorMapper.ServiceLaunchFailed, ReadErrorCode(json));
    }

    // —— env_stop ——————————————————————————————————————————————————

    [Fact]
    public async Task EnvStopAsync_EnvNotFound_ReturnsEnvNotFound_AndDoesNotStop()
    {
        var launcher = new FakeEnvLauncher();
        var tool = CreateTool(new FakeEnvironmentRepository(), new FakeEnvCreator(), launcher);

        var json = await tool.EnvStopAsync("env-missing");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, launcher.StopCallCount);
    }

    [Fact]
    public async Task EnvStopAsync_Success_ReturnsStoppedTrueWithEnvIdentity()
    {
        var env = new EnvModel { Id = "env-1", Name = "demo" };
        var launcher = new FakeEnvLauncher();
        var tool = CreateTool(new FakeEnvironmentRepository(env), new FakeEnvCreator(), launcher);

        var json = await tool.EnvStopAsync("env-1");

        AssertNotError(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("stopped").GetBoolean());
        Assert.Equal("env-1", root.GetProperty("env_id").GetString());
        Assert.Equal("demo", root.GetProperty("env_name").GetString());

        Assert.Equal(1, launcher.StopCallCount);
        Assert.Same(env, launcher.LastStoppedEnv);
        Assert.Equal(3, launcher.LastStopTimeoutSeconds.GetValueOrDefault());
    }

    [Fact]
    public async Task EnvStopAsync_TimeoutSeconds_IsForwarded()
    {
        var env = new EnvModel { Id = "env-1", Name = "demo" };
        var launcher = new FakeEnvLauncher();
        var tool = CreateTool(new FakeEnvironmentRepository(env), new FakeEnvCreator(), launcher);

        await tool.EnvStopAsync("env-1", timeoutSeconds: 15);

        Assert.Equal(15, launcher.LastStopTimeoutSeconds.GetValueOrDefault());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public async Task EnvStopAsync_TimeoutOutOfRange_ReturnsInvalidArgument_AndDoesNotStop(int timeoutSeconds)
    {
        var env = new EnvModel { Id = "env-1", Name = "demo" };
        var launcher = new FakeEnvLauncher();
        var tool = CreateTool(new FakeEnvironmentRepository(env), new FakeEnvCreator(), launcher);

        var json = await tool.EnvStopAsync("env-1", timeoutSeconds: timeoutSeconds);

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, launcher.StopCallCount);
    }

    // —— 结构性守卫 ————————————————————————————————————————————————

    /// <summary>
    /// 🔴 Ruling 27:<c>ProcessLauncher.Dispose()</c> 会 kill 掉所有正在运行的 env 进程树。
    /// 适配器 / 端口一旦实现 <see cref="IDisposable"/>,DI 容器关闭时就会 Dispose 它 ——
    /// 用户正在跑的 ComfyUI 会被莫名杀掉。这条测试把该约束钉死。
    ///
    /// <para><b>⚠️ 参数方向(T6 fix round 1 / I1)</b>:<c>A.IsAssignableTo(B)</c> 的语义是
    /// 「<b>A 可赋值给 B</b>」=「B 是 A 的基类/接口」。所以
    /// <c>typeof(IDisposable).IsAssignableTo(typeof(IEnvLauncher))</c> 问的是
    /// 「<b>一个 IDisposable 能不能赋给 IEnvLauncher</b>」⇒ <b>恒为 false</b>,
    /// 与 <c>IEnvLauncher</c> 是否继承 <c>IDisposable</c> <b>毫无关系</b> ——
    /// 原写法让这条 🔴 守卫<b>永远通过</b>,等于没有守卫。
    /// ⇒ 正确写法是<b>把参数对调</b>:问「<c>IEnvLauncher</c> 能不能赋给 <c>IDisposable</c>」。
    /// 实证(PowerShell <c>Add-Type</c> 探针):
    /// <c>IDisposable.IsAssignableFrom(IFoo2 : IDisposable)</c> = <b>True</b> /
    /// <c>IFoo2.IsAssignableFrom(IDisposable)</c> = <b>False</b>。</para>
    /// </summary>
    [Fact]
    public void LauncherPortAndAdapter_MustNotBeDisposable()
    {
        Assert.False(
            typeof(IEnvLauncher).IsAssignableTo(typeof(IDisposable)),
            "IEnvLauncher 不能继承 IDisposable —— 容器会 Dispose 底下的 ProcessLauncher");

        Assert.False(
            typeof(ProcessLauncherEnvLauncher).IsAssignableTo(typeof(IDisposable)),
            "ProcessLauncherEnvLauncher 不能实现 IDisposable —— 容器会 Dispose 底下的 ProcessLauncher");
    }

    /// <summary>
    /// 🔴 I1 的<b>元测试</b>:证明上面那条守卫**真的会在违规时变红**,而不是恒真。
    ///
    /// <para>做法:定义两个「故意违规」的类型(一个接口继承 <see cref="IDisposable"/>、
    /// 一个类实现 <see cref="IDisposable"/>),用<b>与守卫完全相同的判定式</b>断言它们
    /// <b>求值为 true</b> —— 守卫是 <c>Assert.False(同一判定式)</c>,
    /// 所以对这些违规类型,守卫<b>必然变红</b>。
    /// 这样将来有人把判定式改错(参数对调成恒假的那个方向)时,本测试会一起失败 ——
    /// 守卫与其元测试互相钉死。</para>
    /// </summary>
    [Fact]
    public void DisposableGuardAssertion_DetectsViolatingTypes()
    {
        // 故意违规的类型:接口继承了 IDisposable / 类实现了 IDisposable。
        // 判定式与 LauncherPortAndAdapter_MustNotBeDisposable 用【完全相同】——
        // 守卫是 Assert.False(它),所以这里为 true 就意味着守卫会抓到违规。
        Assert.True(
            typeof(DisposablePortViolation).IsAssignableTo(typeof(IDisposable)),
            "判定式必须能抓到『接口继承了 IDisposable』这种违规 —— 若此断言失败,说明守卫的判定式已被改坏(参数对调)");

        Assert.True(
            typeof(DisposableAdapterViolation).IsAssignableTo(typeof(IDisposable)),
            "判定式必须能抓到『类实现了 IDisposable』这种违规 —— 若此断言失败,说明守卫的判定式已被改坏(参数对调)");

        // 反向对照:不违规的类型必须求值为 false,否则守卫会对它误报。
        Assert.False(
            typeof(IEnvLauncher).IsAssignableTo(typeof(IDisposable)),
            "IEnvLauncher 确实没实现 IDisposable —— 若此断言失败,说明守卫的判定式已被改坏");

        Assert.False(
            typeof(ProcessLauncherEnvLauncher).IsAssignableTo(typeof(IDisposable)),
            "ProcessLauncherEnvLauncher 确实没实现 IDisposable —— 若此断言失败,说明守卫的判定式已被改坏");
    }

    /// <summary>元测试用的故意违规端口(继承 <see cref="IDisposable"/>)。</summary>
    private interface DisposablePortViolation : IDisposable
    {
    }

    /// <summary>元测试用的故意违规适配器(实现 <see cref="IDisposable"/>)。</summary>
    private sealed class DisposableAdapterViolation : IDisposable
    {
        public void Dispose()
        {
            // 元测试占位实现 —— 本类永不进入生产路径。
        }
    }
}

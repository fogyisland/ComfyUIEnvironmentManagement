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

    /// <summary>读错误 envelope 的 code。</summary>
    private static string ReadErrorCode(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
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
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher());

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
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher());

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
        var settings = new Settings();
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
    /// 领域异常(创建失败)⇒ tool 返回结构化错误 envelope,而不是把异常抛给调用方。
    /// </summary>
    [Fact]
    public async Task EnvCreateAsync_CreationFailure_ReturnsErrorEnvelope()
    {
        var creator = new FakeEnvCreator
        {
            ThrowOnCall = new McpToolException("ENV_NAME_DUPLICATE", "环境名已存在"),
        };
        var tool = CreateTool(new FakeEnvironmentRepository(), creator, new FakeEnvLauncher());

        var json = await tool.EnvCreateAsync("demo");

        Assert.Equal("ENV_NAME_DUPLICATE", ReadErrorCode(json));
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
    /// </summary>
    [Fact]
    public void LauncherPortAndAdapter_MustNotBeDisposable()
    {
        Assert.False(
            typeof(IDisposable).IsAssignableTo(typeof(IEnvLauncher)),
            "IEnvLauncher 不能继承 IDisposable —— 容器会 Dispose 底下的 ProcessLauncher");

        Assert.False(
            typeof(IDisposable).IsAssignableTo(typeof(ProcessLauncherEnvLauncher)),
            "ProcessLauncherEnvLauncher 不能实现 IDisposable —— 容器会 Dispose 底下的 ProcessLauncher");
    }
}

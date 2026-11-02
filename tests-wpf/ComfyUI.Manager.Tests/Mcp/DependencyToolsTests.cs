using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-02) T10:<see cref="DependencyTools"/> 的契约测试
/// (<c>requirements_install</c> / <c>requirements_uninstall</c> / <c>base_env_install</c>)。
///
/// <para><b>测什么</b>(notes §5.1):
/// 成功路径 / env 不存在 ⇒ <c>ENV_NOT_FOUND</c> / 空参数 ⇒ <c>INVALID_ARGUMENT</c> /
/// pip 失败 ⇒ <c>PIP_FAILED</c> / 空 envIds 数组 ⇒ <c>INVALID_ARGUMENT</c> /
/// 幂等卸载 ⇒ <c>already_uninstalled=true</c> 且<b>不是错误</b>。</para>
///
/// <para><b>替身策略</b>(notes §5.4):三个 installer 的目标方法都是 <c>public virtual</c>
/// ⇒ 用<b>子类 fake</b>即可,不需要碰真环境、不跑真 pip。</para>
/// </summary>
public sealed class DependencyToolsTests
{
    // —— 替身 ————————————————————————————————————————————————————

    /// <summary>环境仓库替身(只实现 tool 用到的那几个成员)。</summary>
    private sealed class FakeEnvironmentRepository : IEnvironmentRepository
    {
        private readonly List<Environment> _envs = new();

        public List<Environment> ListAll() => _envs.ToList();

        public Environment? Get(string envId)
            => _envs.FirstOrDefault(env => string.Equals(env.Id, envId, StringComparison.Ordinal));

        public void Upsert(Environment env)
        {
            var index = _envs.FindIndex(item => string.Equals(item.Id, env.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                _envs[index] = env;
                return;
            }

            _envs.Add(env);
        }

        public int? GetMaxPort() => null;

        public int CountByStatus(string status)
            => _envs.Count(env => string.Equals(env.Status, status, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>依赖安装替身 —— 记录调用次数,返回预置结果。</summary>
    private sealed class FakeRequirementsInstaller : RequirementsInstaller
    {
        public RequirementsInstallResult Result { get; set; } = new(true, false, null, 3);

        public int CallCount { get; private set; }

        public string? LastEnvId { get; private set; }

        public override Task<RequirementsInstallResult> InstallAsync(
            Environment env,
            IProgress<string>? logProgress = null,
            CancellationToken ct = default)
        {
            CallCount++;
            LastEnvId = env.Id;
            return Task.FromResult(Result);
        }
    }

    /// <summary>依赖卸载替身 —— 记录调用次数,返回预置结果。</summary>
    private sealed class FakeRequirementsUninstaller : RequirementsUninstaller
    {
        public RequirementsUninstallResult Result { get; set; } = new(true, false, false, null, 2);

        public int CallCount { get; private set; }

        public override Task<RequirementsUninstallResult> UninstallAsync(
            Environment env,
            IProgress<string>? logProgress = null,
            CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(Result);
        }
    }

    /// <summary>基础环境安装替身 —— 记录调用次数,返回预置结果。</summary>
    private sealed class FakeBaseEnvInstaller : BaseEnvInstaller
    {
        public FakeBaseEnvInstaller(IEnvironmentRepository envRepo, BaseEnvInstallResult result)
            : base(envRepo)
        {
            Result = result;
        }

        public BaseEnvInstallResult Result { get; set; }

        public int CallCount { get; private set; }

        public IReadOnlyList<string>? LastEnvIds { get; private set; }

        public override Task<BaseEnvInstallResult> InstallAsync(
            IReadOnlyList<string> envIds,
            BaseEnvProfile profile,
            IProgress<BaseEnvProgress>? progress = null,
            CancellationToken ct = default)
        {
            CallCount++;
            LastEnvIds = envIds;
            return Task.FromResult(Result);
        }
    }

    /// <summary>profile 加载器替身 —— 返回预置 profile 列表(不读盘、不联网)。</summary>
    private sealed class FakeProfileLoader : BaseEnvProfileLoader
    {
        public FakeProfileLoader(IReadOnlyList<BaseEnvProfile> profiles)
            : base(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "t10-fake-profile-loader"))
        {
            Profiles = profiles;
        }

        public IReadOnlyList<BaseEnvProfile> Profiles { get; }

        public override Task<IReadOnlyList<BaseEnvProfile>> LoadAsync(CancellationToken ct = default)
            => Task.FromResult(Profiles);
    }

    // —— 测试脚手架 ————————————————————————————————————————————

    private static Environment NewEnv(string id, string name = "env")
        => new()
        {
            Id = id,
            Name = name,
            RootPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "t10-env", id),
            TemplateKind = "ComfyUI",
            Status = "stopped",
        };

    private static DependencyTools NewTool(
        FakeEnvironmentRepository envRepo,
        FakeRequirementsInstaller installer,
        FakeRequirementsUninstaller uninstaller,
        FakeBaseEnvInstaller baseEnvInstaller,
        FakeProfileLoader profileLoader)
        => new(envRepo, installer, uninstaller, baseEnvInstaller, profileLoader);

    private static BaseEnvProfile NewProfile(string id)
        => new()
        {
            Id = id,
            Name = id,
            TorchVersion = "2.1.0",
            CudaVersion = "cu121",
            Channel = "stable",
        };

    // —— requirements_install ——————————————————————————————————————

    [Fact]
    public async Task RequirementsInstall_Success_ReturnsCountAndEnvName()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1", "我的环境"));
        var installer = new FakeRequirementsInstaller
        {
            Result = new RequirementsInstallResult(true, false, null, 7),
        };

        var tool = NewTool(envRepo, installer, new FakeRequirementsUninstaller(),
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(new[] { NewProfile("p1") }));

        var json = await tool.RequirementsInstallAsync("e1");

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.Equal("e1", Req(doc.RootElement, "env_id", json).GetString());
        Assert.Equal("我的环境", Req(doc.RootElement, "env_name", json).GetString());
        Assert.Equal(7, Req(doc.RootElement, "installed_count", json).GetInt32());
        Assert.False(Req(doc.RootElement, "cancelled", json).GetBoolean());
        Assert.Equal(JsonValueKind.Null, Req(doc.RootElement, "reason", json).ValueKind);
    }

    [Fact]
    public async Task RequirementsInstall_EnvNotFound_ReturnsEnvNotFound()
    {
        var envRepo = new FakeEnvironmentRepository();
        var installer = new FakeRequirementsInstaller();

        var tool = NewTool(envRepo, installer, new FakeRequirementsUninstaller(),
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsInstallAsync("nope");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, installer.CallCount);
    }

    [Fact]
    public async Task RequirementsInstall_EmptyEnvId_ReturnsInvalidArgument()
    {
        var envRepo = new FakeEnvironmentRepository();
        var installer = new FakeRequirementsInstaller();

        var tool = NewTool(envRepo, installer, new FakeRequirementsUninstaller(),
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsInstallAsync("   ");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, installer.CallCount);
    }

    [Fact]
    public async Task RequirementsInstall_PipFailure_ReturnsPipFailed()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1"));
        var installer = new FakeRequirementsInstaller
        {
            Result = new RequirementsInstallResult(false, false, "network unreachable", 0),
        };

        var tool = NewTool(envRepo, installer, new FakeRequirementsUninstaller(),
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsInstallAsync("e1");

        Assert.Equal(McpErrorMapper.PipFailed, ReadErrorCode(json));
        Assert.Contains("network unreachable", ReadErrorMessage(json), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequirementsInstall_Cancelled_IsNotAnError()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1"));
        var installer = new FakeRequirementsInstaller
        {
            Result = new RequirementsInstallResult(false, true, "用户取消", 0),
        };

        var tool = NewTool(envRepo, installer, new FakeRequirementsUninstaller(),
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsInstallAsync("e1");

        using var doc = JsonDocument.Parse(json);
        Assert.False(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.True(Req(doc.RootElement, "cancelled", json).GetBoolean());
    }

    // —— requirements_uninstall ————————————————————————————————————

    [Fact]
    public async Task RequirementsUninstall_Success_ReturnsUninstalledCount()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1", "我的环境"));
        var uninstaller = new FakeRequirementsUninstaller
        {
            Result = new RequirementsUninstallResult(true, false, false, null, 4),
        };

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), uninstaller,
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsUninstallAsync("e1");

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.Equal(4, Req(doc.RootElement, "uninstalled_count", json).GetInt32());
        Assert.False(Req(doc.RootElement, "already_uninstalled", json).GetBoolean());
    }

    [Fact]
    public async Task RequirementsUninstall_AlreadyUninstalled_IsSuccessNotError()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1"));
        var uninstaller = new FakeRequirementsUninstaller
        {
            Result = new RequirementsUninstallResult(true, true, false, null, 0),
        };

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), uninstaller,
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsUninstallAsync("e1");

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.True(Req(doc.RootElement, "already_uninstalled", json).GetBoolean());
        Assert.Equal(0, Req(doc.RootElement, "uninstalled_count", json).GetInt32());
    }

    [Fact]
    public async Task RequirementsUninstall_EnvNotFound_ReturnsEnvNotFound()
    {
        var envRepo = new FakeEnvironmentRepository();
        var uninstaller = new FakeRequirementsUninstaller();

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), uninstaller,
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsUninstallAsync("nope");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Equal(0, uninstaller.CallCount);
    }

    [Fact]
    public async Task RequirementsUninstall_EmptyEnvId_ReturnsInvalidArgument()
    {
        var envRepo = new FakeEnvironmentRepository();
        var uninstaller = new FakeRequirementsUninstaller();

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), uninstaller,
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsUninstallAsync(string.Empty);

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, uninstaller.CallCount);
    }

    [Fact]
    public async Task RequirementsUninstall_PipFailure_ReturnsPipFailed()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1"));
        var uninstaller = new FakeRequirementsUninstaller
        {
            Result = new RequirementsUninstallResult(false, false, false, "pip 退出码 1", 0),
        };

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), uninstaller,
            new FakeBaseEnvInstaller(envRepo, new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>())),
            new FakeProfileLoader(Array.Empty<BaseEnvProfile>()));

        var json = await tool.RequirementsUninstallAsync("e1");

        Assert.Equal(McpErrorMapper.PipFailed, ReadErrorCode(json));
    }

    // —— base_env_install ————————————————————————————————————————

    [Fact]
    public async Task BaseEnvInstall_Success_ReturnsCounts()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1"));
        envRepo.Upsert(NewEnv("e2"));
        var installer = new FakeBaseEnvInstaller(
            envRepo,
            new BaseEnvInstallResult(false, 2, 0, new Dictionary<string, string>()));

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), new FakeRequirementsUninstaller(),
            installer,
            new FakeProfileLoader(new[] { NewProfile("torch-stable-cu121") }));

        var json = await tool.BaseEnvInstallAsync(new[] { "e1", "e2" }, "torch-stable-cu121");

        using var doc = JsonDocument.Parse(json);
        Assert.True(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.Equal("torch-stable-cu121", Req(doc.RootElement, "profile_id", json).GetString());
        Assert.Equal(2, Req(doc.RootElement, "succeeded_count", json).GetInt32());
        Assert.Equal(0, Req(doc.RootElement, "failed_count", json).GetInt32());
        Assert.Equal(0, Req(doc.RootElement, "failures", json).GetArrayLength());
        Assert.Equal(1, installer.CallCount);
    }

    [Fact]
    public async Task BaseEnvInstall_EmptyEnvIds_ReturnsInvalidArgument()
    {
        var envRepo = new FakeEnvironmentRepository();
        var installer = new FakeBaseEnvInstaller(
            envRepo,
            new BaseEnvInstallResult(false, 0, 0, new Dictionary<string, string>()));

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), new FakeRequirementsUninstaller(),
            installer,
            new FakeProfileLoader(new[] { NewProfile("p1") }));

        var json = await tool.BaseEnvInstallAsync(Array.Empty<string>(), "p1");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));
        Assert.Equal(0, installer.CallCount);
    }

    [Fact]
    public async Task BaseEnvInstall_OneEnvMissing_ReturnsEnvNotFound_AndDoesNotStart()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1"));
        var installer = new FakeBaseEnvInstaller(
            envRepo,
            new BaseEnvInstallResult(false, 1, 0, new Dictionary<string, string>()));

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), new FakeRequirementsUninstaller(),
            installer,
            new FakeProfileLoader(new[] { NewProfile("p1") }));

        var json = await tool.BaseEnvInstallAsync(new[] { "e1", "missing" }, "p1");

        Assert.Equal(McpErrorMapper.EnvNotFound, ReadErrorCode(json));
        Assert.Contains("missing", ReadErrorMessage(json), StringComparison.Ordinal);

        // 🔴 铁律 C:先全部查一遍再开跑 —— 不能跑一半才失败。
        Assert.Equal(0, installer.CallCount);
    }

    [Fact]
    public async Task BaseEnvInstall_UnknownProfile_ReturnsInvalidArgument_WithAvailableIds()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1"));
        var installer = new FakeBaseEnvInstaller(
            envRepo,
            new BaseEnvInstallResult(false, 1, 0, new Dictionary<string, string>()));

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), new FakeRequirementsUninstaller(),
            installer,
            new FakeProfileLoader(new[] { NewProfile("torch-stable-cu121"), NewProfile("torch-stable-cu118") }));

        var json = await tool.BaseEnvInstallAsync(new[] { "e1" }, "no-such-profile");

        Assert.Equal(McpErrorMapper.InvalidArgument, ReadErrorCode(json));

        var message = ReadErrorMessage(json);
        Assert.Contains("torch-stable-cu121", message, StringComparison.Ordinal);
        Assert.Contains("torch-stable-cu118", message, StringComparison.Ordinal);
        Assert.Equal(0, installer.CallCount);
    }

    [Fact]
    public async Task BaseEnvInstall_Failures_AreReportedPerEnv()
    {
        var envRepo = new FakeEnvironmentRepository();
        envRepo.Upsert(NewEnv("e1"));
        envRepo.Upsert(NewEnv("e2"));
        var installer = new FakeBaseEnvInstaller(
            envRepo,
            new BaseEnvInstallResult(
                false,
                1,
                1,
                new Dictionary<string, string> { ["e2"] = "CUDA 版本不匹配" }));

        var tool = NewTool(envRepo, new FakeRequirementsInstaller(), new FakeRequirementsUninstaller(),
            installer,
            new FakeProfileLoader(new[] { NewProfile("p1") }));

        var json = await tool.BaseEnvInstallAsync(new[] { "e1", "e2" }, "p1");

        using var doc = JsonDocument.Parse(json);
        Assert.False(Req(doc.RootElement, "success", json).GetBoolean());
        Assert.Equal(1, Req(doc.RootElement, "succeeded_count", json).GetInt32());
        Assert.Equal(1, Req(doc.RootElement, "failed_count", json).GetInt32());

        var failure = Req(doc.RootElement, "failures", json)[0];
        Assert.Equal("e2", Req(failure, "env_id", json).GetString());
        Assert.Equal("CUDA 版本不匹配", Req(failure, "reason", json).GetString());
    }

    // —— 断言辅助 ——————————————————————————————————————————————————

    /// <summary>
    /// 取 JSON 里的一个属性 —— 缺键时把<b>整段 JSON</b> 拼进失败消息。
    ///
    /// <para>为什么不用 <c>GetProperty</c>:<c>GetProperty</c> 缺键抛
    /// <c>KeyNotFoundException</c>,<b>看不到实际返回了什么</b> ⇒ 断言失败时无法定位
    /// (本项目吃过的亏)。</para>
    /// </summary>
    private static JsonElement Req(JsonElement root, string name, string json)
    {
        Assert.True(
            root.TryGetProperty(name, out var value),
            $"返回体里没有 '{name}' 字段 —— 实际 JSON:{json}");
        return value;
    }

    /// <summary>读错误 envelope 的 code(缺键 ⇒ 失败并打印整段 JSON)。</summary>
    private static string ReadErrorCode(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(
            doc.RootElement.TryGetProperty("error", out var error),
            $"期望结构化错误 envelope,实际: {json}");
        Assert.True(
            error.TryGetProperty("code", out var code),
            $"错误 envelope 里没有 code 字段: {json}");
        return code.GetString() ?? string.Empty;
    }

    /// <summary>读错误 envelope 的 message(缺键 ⇒ 失败并打印整段 JSON)。</summary>
    private static string ReadErrorMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(
            doc.RootElement.TryGetProperty("error", out var error),
            $"期望结构化错误 envelope,实际: {json}");
        Assert.True(
            error.TryGetProperty("message", out var message),
            $"错误 envelope 里没有 message 字段: {json}");
        return message.GetString() ?? string.Empty;
    }
}

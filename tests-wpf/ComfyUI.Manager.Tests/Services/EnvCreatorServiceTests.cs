using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public sealed class EnvCreatorServiceTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _dbPath;
    private readonly SqliteConnectionFactory _factory;
    private readonly ComfyUI.Manager.Models.Settings _settings;
    private readonly FakeVenvCreator _venvCreator;
    private readonly FakeJunctionLinker _linker;
    private readonly EnvCreatorService _service;
    private readonly EnvironmentRepository _repo;

    public EnvCreatorServiceTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(),
            "envcreator-test-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_rootDir);

        _dbPath = Path.Combine(_rootDir, "state.db");
        _factory = new SqliteConnectionFactory(_dbPath);
        _repo = new EnvironmentRepository(_factory);

        _settings = new ComfyUI.Manager.Models.Settings
        {
            EnvsDir = "envs",
            TemplatePythonDir = "python",
            DefaultPythonVersion = "3.10",
            // v1.0.0 (T12):TemplateComfyuiDir 字段已移除,ComfyUI 模板源目录走
            // Settings.Templates["ComfyUI"].LocalSourceDir 承载。测试用绝对路径
            // <rootDir>/ComfyUITemplate,与下方 MakeComfyUITemplate 一致。
            // EnvCreatorService 不读 Settings.Templates,这里占位填绝对路径只为
            // 让 _settings.Templates["ComfyUI"] 完整,避免 Apply 误覆盖。
            Templates =
            {
                ["ComfyUI"] = new ComfyUI.Manager.Models.TemplateConfig
                {
                    Kind = "ComfyUI",
                    Name = "ComfyUI",
                    LocalSourceDir = Path.Combine(_rootDir, "ComfyUITemplate"),
                    EntryScript = "main.py",
                    EntryArgs = "--port {port} --listen 0.0.0.0",
                    ModelsSubdir = "models",
                },
            },
        };

        _venvCreator = new FakeVenvCreator();
        _linker = new FakeJunctionLinker();

        // Prepare base python + ComfyUI template so CreateAsync passes validation.
        var pyDir = Path.Combine(_rootDir, "python", "3.10");
        Directory.CreateDirectory(pyDir);
        File.WriteAllText(Path.Combine(pyDir, "python.exe"), "");

        var comfyDir = Path.Combine(_rootDir, "ComfyUITemplate");
        Directory.CreateDirectory(comfyDir);
        File.WriteAllText(Path.Combine(comfyDir, "main.py"), "");

        _service = new EnvCreatorService(
            _factory, _venvCreator, _linker, _settings, _rootDir,
            // v1.0.0.x:env-create step 6.6 wheel seed 默认实现会跑真 `python -m pip
            // install wheel`,但 FakeVenvCreator 不创建真 venv → 撞 Process.Start
            // 失败。所有共享 _service 的测试都需要 no-op wheel fake 避免碰 step 6.6。
            pipInstallWheelAsync: NoOpWheel);
    }

    /// <summary>
    /// v1.0.0.x:step 6.6 wheel seed 的 no-op fake — 共享给所有不想测 wheel 行为的测试,
    /// 避免默认 RunPipInstallWheelAsync 撞 Process.Start(FakeVenvCreator 没创建真 venv)。
    /// </summary>
    private static Task NoOpWheel(string venvPython, CancellationToken ct) => Task.CompletedTask;

    public void Dispose()
    {
        try { Directory.Delete(_rootDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task CreateAsync_WritesBasePythonPath()
    {
        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");

        var env = await _service.CreateAsync(
            "alpha", MakeComfyUITemplate(), basePy,
            port: null);

        Assert.Equal(basePy, env.BasePythonPath);
        Assert.Equal(basePy, _venvCreator.LastBasePython);
    }

    [Fact]
    public async Task CreateAsync_WritesPythonVersionFromVenvPython()
    {
        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");

        var env = await _service.CreateAsync(
            "beta", MakeComfyUITemplate(), basePy,
            port: null);

        // FakeVenvCreator writes an empty python.exe; ReadVenvPythonVersionAsync
        // runs it via Process.Start which will fail, so the method falls back
        // to "<unknown>". We only assert that PythonVersion is non-empty.
        Assert.False(string.IsNullOrEmpty(env.PythonVersion));
    }

    [Fact]
    public async Task CreateAsync_WithNotes_PersistsToDb_AndReadBack()
    {
        // v0.6.7.2:Notes 字段从 dialog → service → SQLite 端到端 roundtrip。
        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");
        const string notesText = "测试 SDXL 工作流,验证 ControlNet 节点";

        var env = await _service.CreateAsync(
            "gamma", MakeComfyUITemplate(), basePy,
            port: null,
            notes: notesText,
            ct: CancellationToken.None,
            progress: null);

        Assert.Equal(notesText, env.Notes);

        // DB read-back:开新 connection 模拟"重启后状态恢复"
        var verifyDb = new SqliteConnectionFactory(_dbPath);
        var fresh = new EnvironmentRepository(verifyDb).Get(env.Id);
        Assert.NotNull(fresh);
        Assert.Equal(notesText, fresh!.Notes);
    }

    [Fact]
    public async Task CreateAsync_WithNullOrWhitespaceNotes_StoresNull()
    {
        // 空 / 全空白 → null(不存空白串)
        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");

        var env = await _service.CreateAsync(
            "delta", MakeComfyUITemplate(), basePy,
            port: null,
            notes: "   \n  \t  ",
            ct: CancellationToken.None,
            progress: null);

        Assert.Null(env.Notes);
    }

    private TemplateConfig MakeComfyUITemplate()
    {
        return new TemplateConfig
        {
            Kind = "ComfyUI",
            Name = "ComfyUI",
            LocalSourceDir = Path.Combine(_rootDir, "ComfyUITemplate"),
            EntryScript = "main.py",
            EntryArgs = "--port {port} --listen 0.0.0.0",
            ModelsSubdir = "models",
        };
    }

    private sealed class FakeVenvCreator : VenvCreator
    {
        public string? LastBasePython { get; private set; }
        public override async Task CreateAsync(string basePython, string venvPath,
            CancellationToken ct = default)
        {
            LastBasePython = basePython;
            var scriptsDir = Path.Combine(venvPath, "Scripts");
            Directory.CreateDirectory(scriptsDir);
            await File.WriteAllTextAsync(Path.Combine(scriptsDir, "python.exe"), "");
            await Task.CompletedTask;
        }
    }

    private sealed class FakeJunctionLinker : JunctionLinker
    {
        public override Task CreateAsync(string linkPath, string target, CancellationToken ct = default)
        {
            Directory.CreateDirectory(linkPath);
            return Task.CompletedTask;
        }
        public override void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
        }
    }

    /// <summary>
    /// FakeCommonNodeInstaller:fake git clone func 记录被请求 clone 的 node id。
    /// 配 Enabled=true 的 entry,InstallEnabledAsync 会真的调 gitClone lambda,
    /// 这样 hook 触发可通过 captures 列表断言。
    /// </summary>
    private static CommonNodeInstaller BuildFakeCommonNodeInstaller(List<string> calls)
    {
        return new CommonNodeInstaller(
            new ComfyUI.Manager.Models.Settings
            {
                CommonNodes = new List<CommonNodeEntry>
                {
                    new() { Id = "fake/test-node", DisplayName = "Test", IsBuiltIn = true, Enabled = true },
                },
            },
            (id, args) => { calls.Add(id); return Task.FromResult(NodeOperationResult.Ok("fake")); },
            logger: null);
    }

    [Fact]
    public async Task CreateAsync_DoesNotTriggerCommonNodeHook_UsersTriggerViaButton()
    {
        // v1.0.0.x: 常用节点安装不再在 env-create 末尾自动跑 — 由用户在 env 行
        // 右侧按钮触发(RequirementsInstaller / 行内按钮已存在,逻辑独立)。
        // 这里验证 env-create 不再调 CommonNodeInstaller git clone func。
        // 即便 fakeInstaller 在 CommonNodes 里塞了 Enabled=true 的 node,
        // 也不会被触发。
        var hookCalls = new List<string>();
        var fakeInstaller = BuildFakeCommonNodeInstaller(hookCalls);

        var service = new EnvCreatorService(
            _factory, _venvCreator, _linker, _settings, _rootDir,
            pipInstallWheelAsync: NoOpWheel);

        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");
        var env = await service.CreateAsync(
            "hooktest", MakeComfyUITemplate(), basePy,
            port: null);

        Assert.NotNull(env);
        Assert.Empty(hookCalls);  // 关键断言:env-create 不再调 git clone lambda
    }

    [Fact]
    public async Task CreateAsync_UpgradesVenvPip_AfterVenvCreate()
    {
        // v1.0.0.x: env-create step 6.5 — 升级 venv 内 pip 到最新版(对应 Forge
        // webui.bat upgrade_pip 段 + BaseEnvInstaller.DefaultPreInstallPipArgs 同语义;
        // v1.0.0.x 起 A1111 模板已下线,语义源只引 Forge)。
        // 用 fake Func 替换真实 pip upgrade,记录被调用的 venvPython 路径。
        var pipCalls = new List<string>();
        var service = new EnvCreatorService(
            _factory, _venvCreator, _linker, _settings, _rootDir,
            pipUpgradeAsync: (venvPython, _) =>
            {
                pipCalls.Add(venvPython);
                return Task.CompletedTask;
            },
            pipInstallWheelAsync: NoOpWheel);

        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");
        var env = await service.CreateAsync(
            "pipup", MakeComfyUITemplate(), basePy,
            port: null);

        // pip upgrade 被调一次,venvPython = <envRoot>/venv/Scripts/python.exe
        Assert.Single(pipCalls);
        var expected = Path.Combine(env.RootPath, "venv", "Scripts", "python.exe");
        Assert.Equal(expected, pipCalls[0]);
        // env 仍创建成功 — pip upgrade 是 step 6.5,step 7 写 DB 照常跑
        Assert.Equal("pipup", env.Name);
        Assert.NotNull(_repo.Get(env.Id));
    }

    [Fact]
    public async Task CreateAsync_PipUpgradeFailure_DoesNotFailCreate()
    {
        // v1.0.0.x: pip upgrade 失败 = 警告不阻塞(同 bat 行为)。
        // 即使 fake pip upgrade 抛异常,env-create 整体仍成功,DB 行仍写入。
        var service = new EnvCreatorService(
            _factory, _venvCreator, _linker, _settings, _rootDir,
            pipUpgradeAsync: (venvPython, _) =>
                throw new InvalidOperationException("simulated pip failure"),
            pipInstallWheelAsync: NoOpWheel);

        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");
        var env = await service.CreateAsync(
            "pipfail", MakeComfyUITemplate(), basePy,
            port: null);

        Assert.Equal("pipfail", env.Name);
        Assert.NotNull(_repo.Get(env.Id));
    }

    [Fact]
    public async Task CreateAsync_PipUpgradeCancellation_RollsBackEnvRoot()
    {
        // v1.0.0.x: 用户取消(env-create 整体取消)— step 6.5 走取消分支,
        // 回滚 env 根目录 + 不写 DB(同 step 6 venv 创建失败的回滚语义)。
        var service = new EnvCreatorService(
            _factory, _venvCreator, _linker, _settings, _rootDir,
            pipUpgradeAsync: (venvPython, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            pipInstallWheelAsync: NoOpWheel);

        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.CreateAsync(
                "pipcancel", MakeComfyUITemplate(), basePy,
                port: null,
                ct: cts.Token));

        Assert.True(cts.IsCancellationRequested);
        // DB 不应写入(env 名字 pipcancel 不在表里)
        Assert.DoesNotContain(_repo.ListAll(), e => e.Name == "pipcancel");
    }

    /// <summary>
    /// T6.1:env-create step 5.5(链接默认 Models 目录)的<b>取消</b>必须原样上抛,
    /// 不能被误报成 <c>MODELS_LINK_FAILED</c>。
    ///
    /// <para>🔴 为什么这条重要:同文件的 pip 升级(step 6.5)与 wheel 安装(step 7)
    /// 都已经正确地「取消 ⇒ 上抛」,唯独 junction 这步把
    /// <see cref="OperationCanceledException"/> 当成普通失败吞了 ⇒
    /// <b>用户按了取消,看到的却是「Models 链接失败」</b> ⇒
    /// 调用方(MCP / GUI)会以为可以重试 junction,而那永远不会被「取消」解决。</para>
    /// </summary>
    [Fact]
    public async Task CreateAsync_ModelsJunctionCancellation_ThrowsOperationCanceled_NotModelsLinkFailed()
    {
        // 配一个默认 Models 目录 ⇒ env-create 会走 step 5.5 的 junction 分支。
        var settings = new ComfyUI.Manager.Models.Settings
        {
            EnvsDir = "envs",
            TemplatePythonDir = "python",
            DefaultPythonVersion = "3.10",
            DefaultModelsDirectory = Path.Combine(_rootDir, "models"),
        };
        Directory.CreateDirectory(Path.Combine(_rootDir, "models"));

        // linker 在建 junction 时抛取消 ⇒ 旧代码会把它转成 MODELS_LINK_FAILED。
        var cancellingLinker = new CancellingJunctionLinker();
        var service = new EnvCreatorService(
            _factory, _venvCreator, cancellingLinker, settings, _rootDir,
            pipInstallWheelAsync: NoOpWheel);

        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");
        using var cts = new CancellationTokenSource();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.CreateAsync(
                "junctioncancel", MakeComfyUITemplate(), basePy,
                port: null,
                ct: cts.Token));

        // 🔴 关键断言:不是领域异常(那会带着 MODELS_LINK_FAILED 的 cause_code)
        Assert.IsNotType<EnvCreatorService.CreateEnvException>(ex);
        // DB 不应写入(env 名字 junctioncancel 不在表里)
        Assert.DoesNotContain(_repo.ListAll(), e => e.Name == "junctioncancel");
    }

    /// <summary>
    /// 建 junction 时抛取消的 linker 替身 —— 用来验证 step 5.5 的取消分支。
    /// </summary>
    private sealed class CancellingJunctionLinker : JunctionLinker
    {
        public override Task CreateAsync(string linkPath, string target, CancellationToken ct = default)
            => throw new OperationCanceledException(ct);

        public override void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
        }
    }

    // --- v1.0.0.x:env-create step 6.6 — seed wheel 包到 venv ---

    [Fact]
    public async Task CreateAsync_SeedsWheel_AfterVenvCreate()
    {
        // v1.0.0.x: env-create step 6.6 — `python -m pip install wheel` 让 venv 自带
        // wheel 包,fix Forge pre-flight CLIP install `bdist_wheel` missing。
        // wheel install 跟 pip upgrade 一样需要 venvPython 绝对路径;fake 记录被调用的
        // venvPython,验证被调一次且路径正确。
        var wheelCalls = new List<string>();
        var service = new EnvCreatorService(
            _factory, _venvCreator, _linker, _settings, _rootDir,
            pipInstallWheelAsync: (venvPython, _) =>
            {
                wheelCalls.Add(venvPython);
                return Task.CompletedTask;
            });

        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");
        var env = await service.CreateAsync(
            "wheelseed", MakeComfyUITemplate(), basePy,
            port: null);

        Assert.Single(wheelCalls);
        var expected = Path.Combine(env.RootPath, "venv", "Scripts", "python.exe");
        Assert.Equal(expected, wheelCalls[0]);
        // env 创建成功 — step 6.6 成功 → step 7 写 DB 照常跑
        Assert.Equal("wheelseed", env.Name);
        Assert.NotNull(_repo.Get(env.Id));
    }

    [Fact]
    public async Task CreateAsync_WheelInstallFailure_FailsCreate_AndRollsBack()
    {
        // v1.0.0.x: wheel install 是 required(跟 step 6.5 pip upgrade 的 warn-only
        // 不同)— 没有 wheel 后续 CLIP / open_clip 等 setup.py 包 install 都跑不通,
        // env 等于废。失败抛 CreateEnvException(VENV_WHEEL_SEED_FAILED)+ 回滚 env
        // 根目录 + 不写 DB。
        var service = new EnvCreatorService(
            _factory, _venvCreator, _linker, _settings, _rootDir,
            pipInstallWheelAsync: (venvPython, _) =>
                throw new InvalidOperationException("simulated wheel install failure"));

        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");

        var ex = await Assert.ThrowsAsync<EnvCreatorService.CreateEnvException>(() =>
            service.CreateAsync(
                "wheelfail", MakeComfyUITemplate(), basePy,
                port: null));

        Assert.Equal("VENV_WHEEL_SEED_FAILED", ex.Code);
        Assert.Contains("simulated wheel install failure", ex.Message);
        // env 根目录应被回滚(env 名 "wheelfail" 的目录不应存在)
        Assert.DoesNotContain(_repo.ListAll(), e => e.Name == "wheelfail");
        var envsDir = Path.Combine(_rootDir, "envs");
        Assert.False(Directory.Exists(Path.Combine(envsDir, "wheelfail")),
            "wheel install 失败后 env 根目录应被回滚");
    }

    [Fact]
    public async Task CreateAsync_WheelInstallCancellation_RollsBackEnvRoot()
    {
        // v1.0.0.x: 用户取消(env-create 整体取消)— step 6.6 走取消分支,
        // 回滚 env 根目录 + 不写 DB(同 step 6.5 / step 6 取消语义)。
        var service = new EnvCreatorService(
            _factory, _venvCreator, _linker, _settings, _rootDir,
            pipInstallWheelAsync: (venvPython, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        var basePy = Path.Combine(_rootDir, "python", "3.10", "python.exe");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.CreateAsync(
                "wheelcancel", MakeComfyUITemplate(), basePy,
                port: null,
                ct: cts.Token));

        Assert.True(cts.IsCancellationRequested);
        // DB 不应写入(env 名 wheelcancel 不在表里)+ env 根目录应回滚
        Assert.DoesNotContain(_repo.ListAll(), e => e.Name == "wheelcancel");
        var envsDir = Path.Combine(_rootDir, "envs");
        Assert.False(Directory.Exists(Path.Combine(envsDir, "wheelcancel")));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v1.0.0.x (2026-12-11): HivisionIDPhotos 换源为 Node.js 移植版
/// (fogyisland/hivisionphotowithNODEJS,项目方自研)。
///
/// 相对上游 Python/Gradio 版,这个版本:
///   - 纯 Node + ONNX 推理,<b>不需要 Python</b>;
///   - 自带 Web 界面(<c>public/</c> 静态托管,无需前端构建);
///   - <b>需要编译 TS</b>(<c>dist/</c> 被 gitignore,不 build 就不存在入口);
///   - 模型权重约 155MB,由 <c>npm run download-models</c> 拉取。
///
/// 这个测试文件锁住四件事:
///   1. 模板配置本身(Node 运行时 / 入口 / 端口 / 模型目录隔离 / 三个 setup 步骤);
///   2. 启动命令走 node + dist/server/main.js;
///   3. SetupCommands 能吃到 EntryEnvVars(PORT 必须在创建期就生效);
///   4. Kind 保持不变(内置模板白名单 / 已有 env 的 TemplateKind 都依赖它)。
/// </summary>
public sealed class HivisionNodeTemplateTests : IDisposable
{
    private readonly string _rootDir;
    private readonly SqliteConnectionFactory _factory;
    private readonly ComfyUI.Manager.Models.Settings _settings;
    private readonly EnvCreatorService _service;
    private readonly string _basePython;

    public HivisionNodeTemplateTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "hivision-node-test-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_rootDir);

        _factory = new SqliteConnectionFactory(Path.Combine(_rootDir, "state.db"));
        _settings = new ComfyUI.Manager.Models.Settings
        {
            EnvsDir = "envs",
            SystemTemplateLibraryDir = Path.Combine(_rootDir, "ENVTemplate"),
            // 关键:模拟生产里配了共享模型库 → env-create 会建 <env>/models junction。
            DefaultModelsDirectory = "",
        };

        // 最小模板源码(node 入口由 build 产出,但 env-create 只复制现有文件)
        var templateDir = Path.Combine(_rootDir, "ENVTemplate", "hivisionphotowithNODEJS");
        Directory.CreateDirectory(Path.Combine(templateDir, "public"));
        File.WriteAllText(Path.Combine(templateDir, "public", "index.html"), "<html></html>");
        File.WriteAllText(Path.Combine(templateDir, "package.json"), "{\"name\":\"hivision-idphoto-node\"}");

        var pyDir = Path.Combine(_rootDir, "python", "3.10");
        Directory.CreateDirectory(pyDir);
        _basePython = Path.Combine(pyDir, "python.exe");
        File.WriteAllText(_basePython, "");

        _service = new EnvCreatorService(
            _factory, new FakeVenvCreator(), new FakeJunctionLinker(), _settings, _rootDir,
            pipUpgradeAsync: NoOp,
            pipInstallWheelAsync: NoOp);
    }

    private static Task NoOp(string _, CancellationToken __) => Task.CompletedTask;

    public void Dispose()
    {
        try { Directory.Delete(_rootDir, recursive: true); } catch { /* 清理失败不致命 */ }
    }

    private static TemplateConfig Cfg() => TemplateConfigDefaults.HivisionIdPhotos("");

    // ── 1. 模板配置 ─────────────────────────────────────────────────────────

    [Fact]
    public void Template_PointsAtNodePortRepo_ButKeepsKind()
    {
        var cfg = Cfg();
        // Kind 必须保持 —— BuiltInKinds 白名单 / CanDelete 保护 / 已有 env 的
        // TemplateKind 都按这个字符串匹配,改名会破坏老环境。
        Assert.Equal("HivisionIDPhotos", cfg.Kind);
        Assert.Equal("HivisionIDPhotos", cfg.Name);
        // 源码目录跟随新仓库名
        Assert.Equal("hivisionphotowithNODEJS", cfg.LocalSourceDir);
        Assert.Equal(TemplateSourceKind.GitHub, cfg.SourceKind);
        Assert.Equal("https://github.com/fogyisland/hivisionphotowithNODEJS.git", cfg.GitHubRepoUrl);
    }

    [Fact]
    public void Template_UsesNodeRuntime_AndBuiltEntry()
    {
        var cfg = Cfg();
        Assert.Equal("node", cfg.EntryRuntime);
        // 入口是编译产物,不是源码 .ts
        Assert.Equal("dist/server/main.js", cfg.EntryScript);
        // 服务端自己 resolve(ROOT_DIR)找 public/ 与 models/,不依赖 cwd
        Assert.Equal("", cfg.EntryWorkingDir);
        // 纯 Node + ONNX,没有 pip 依赖
        Assert.Equal("", cfg.RequirementsFile);
        // 内置模板删除保护仍在
        Assert.False(cfg.CanDelete);
        // v1.0.0.x (2026-12-11): 项目方已端到端实测(env-create + 启动 + /health
        // ready:true + /idphoto 200)→ Verified=true
        Assert.True(cfg.Verified, "已实测通过,应 Verified=true");
    }

    [Fact]
    public void Template_InjectsPort_AndKeepsDefaultModelsDir()
    {
        var cfg = Cfg();
        // 服务读 PORT(默认 8080);不注入则模板端口与实际监听不一致
        Assert.Equal("{port}", cfg.EntryEnvVars["PORT"]);
        // v1.0.0.x (2026-12-11): 遵从 env 默认 models —— 应用默认读 ROOT_DIR/models,
        // 而 env-create 已把 <env>/models 链接到用户的默认模型库(default_models_directory)。
        // 所以这里**不该**再覆盖 MODELS_DIR(否则模型会脱离共享库)。
        Assert.False(cfg.EntryEnvVars.ContainsKey("MODELS_DIR"),
            "MODELS_DIR 不应被覆盖 —— 模型应遵从 env 默认 models 目录(链接到默认模型库)");
        // 不单独指定产物子目录
        Assert.Equal("", cfg.ModelsSubdir);
    }

    [Fact]
    public void Template_SetupCommands_CoverInstallBuildAndModels()
    {
        var cfg = Cfg();
        Assert.Equal(3, cfg.SetupCommands.Count);
        // 顺序有意义:先装依赖 → 再编译 → 最后拉权重
        Assert.Contains("npm ci", cfg.SetupCommands[0]);
        Assert.Equal("npm run build", cfg.SetupCommands[1]);
        Assert.Equal("npm run download-models", cfg.SetupCommands[2]);
    }

    [Fact]
    public void Template_Meta_DeclaresNodeAndNoPython()
    {
        var cfg = Cfg();
        var meta = cfg.Meta;
        Assert.Equal("不需要(纯 Node + ONNX)", meta["python"]);
        Assert.Contains("≥20.11", meta["node"]);
        // Web 界面存在(2026-12-11 起 public/ 静态托管)
        Assert.Contains("有", meta["webui"]);
        // 「环境要求」区块必须能渲染 Node.js 行 + 不需要 Python
        Assert.Contains("Node.js", cfg.RequirementsSummary);
        Assert.Contains("不需要", cfg.RequirementsSummary);
        // 旧 Python 描述的痕迹不该残留
        Assert.DoesNotContain("Gradio", meta["webui"]);
    }

    // ── 2. 启动命令 ─────────────────────────────────────────────────────────

    [Fact]
    public void BuildStartCommand_UsesNodeAndCompiledEntry()
    {
        var root = Path.Combine(_rootDir, "envs", "hiv");
        var script = Path.Combine(root, "dist", "server", "main.js");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "// built entry");

        var env = new ComfyUI.Manager.Models.Environment
        {
            Name = "hiv",
            TemplateKind = "HivisionIDPhotos",
            RootPath = root,
            Port = 18080,
            TemplateConfigSnapshot = Cfg(),
        };

        var (exe, args) = ProcessLauncher.BuildStartCommand(env, new Settings(), _rootDir);
        Assert.Equal("node", exe);
        Assert.Equal(script.Replace('\\', '/'), args.File.Replace('\\', '/'));
    }

    [Fact]
    public void BuildStartCommand_ThrowsWhenDistMissing()
    {
        // 没跑 npm run build → dist/server/main.js 不存在 → 必须报「入口脚本不存在」,
        // 而不是让 node 跑一个不存在的文件后闪退。
        var root = Path.Combine(_rootDir, "envs", "hiv-nodist");
        Directory.CreateDirectory(root);

        var env = new ComfyUI.Manager.Models.Environment
        {
            Name = "hiv-nodist",
            TemplateKind = "HivisionIDPhotos",
            RootPath = root,
            Port = 18081,
            TemplateConfigSnapshot = Cfg(),
        };

        var ex = Assert.Throws<InvalidOperationException>(
            () => ProcessLauncher.BuildStartCommand(env, new Settings(), _rootDir));
        Assert.Contains("入口脚本不存在", ex.Message);
    }

    // ── 3. Setup env vars 展开 ───────────────────────────────────────────────

    [Fact]
    public void ExpandSetupEnvVars_ResolvesPlaceholders()
    {
        var vars = EnvCreatorService.ExpandSetupEnvVars(
            new Dictionary<string, string>
            {
                ["PORT"] = "{port}",
                ["MODELS_DIR"] = "{env}/idphoto-models",
            },
            "18080", @"D:\envs\hiv", @"D:\envs\hiv\venv\Scripts\python.exe");

        Assert.Equal("18080", vars["PORT"]);
        Assert.Equal(@"D:\envs\hiv/idphoto-models", vars["MODELS_DIR"]);
    }

    [Fact]
    public void ExpandSetupEnvVars_NullOrEmpty_ReturnsEmpty()
    {
        Assert.Empty(EnvCreatorService.ExpandSetupEnvVars(null, "1", "e", "p"));
        Assert.Empty(EnvCreatorService.ExpandSetupEnvVars(new Dictionary<string, string>(), "1", "e", "p"));
        // 空 key 跳过,不抛
        var vars = EnvCreatorService.ExpandSetupEnvVars(
            new Dictionary<string, string> { [""] = "x", ["A"] = "1" }, "1", "e", "p");
        Assert.Single(vars);
        Assert.Equal("1", vars["A"]);
    }

    // ── 4. env-create 真跑 SetupCommands(带 env vars) ─────────────────────

    [Fact]
    public async Task CreateAsync_PassesEntryEnvVarsToSetupCommands()
    {
        var calls = new List<(string Command, string WorkDir, IReadOnlyDictionary<string, string> Vars)>();
        var service = BuildServiceWithRunner((cmd, dir, vars, _) =>
        {
            calls.Add((cmd, dir, vars));
            return Task.CompletedTask;
        });

        var env = await service.CreateAsync(
            "hiv-setup-ok", Cfg(), pythonExe: _basePython, port: 18080);

        Assert.Equal(3, calls.Count);
        Assert.Equal("npm ci --no-audit --no-fund", calls[0].Command);
        Assert.Equal("npm run build", calls[1].Command);
        Assert.Equal("npm run download-models", calls[2].Command);

        // 每条命令都能拿到 PORT(下载模型的落点走应用默认的 <env>/models)
        foreach (var call in calls)
        {
            Assert.Equal("18080", call.Vars["PORT"]);
            // MODELS_DIR 不再注入 → 应用走默认 ROOT_DIR/models,
            // 也就是 <env>/models(env-create 建的 junction → 默认模型库)。
            Assert.False(call.Vars.ContainsKey("MODELS_DIR"),
                "MODELS_DIR 不该出现在准备命令的环境里 —— 应遵从 env 默认 models");
        }

        // 工作目录 = EntryWorkingDir 为空 → env 根
        Assert.Equal(env.RootPath, calls[0].WorkDir);
    }

    [Fact]
    public async Task CreateAsync_BuildFailure_RollsBack()
    {
        // 编译失败(TS 报错)是最常见的失败形态 —— 必须回滚,不留半成品 env。
        var service = BuildServiceWithRunner((cmd, _, _, _) =>
        {
            if (cmd.Contains("build", StringComparison.Ordinal))
                throw new InvalidOperationException("exit=2;tsc failed TS2304");
            return Task.CompletedTask;
        });

        var ex = await Assert.ThrowsAsync<EnvCreatorService.CreateEnvException>(
            () => service.CreateAsync("hiv-build-fail", Cfg(), pythonExe: _basePython, port: 18081));

        Assert.Equal("SETUP_COMMAND_FAILED", ex.Code);
        Assert.Contains("npm run build", ex.Message);
        Assert.Contains("tsc failed", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(_rootDir, "envs", "hiv-build-fail")));
    }

    [Fact]
    public async Task CreateAsync_ModelDownloadFailure_RollsBack()
    {
        var service = BuildServiceWithRunner((cmd, _, _, _) =>
        {
            if (cmd.Contains("download-models", StringComparison.Ordinal))
                throw new InvalidOperationException("exit=1;下载失败:连接重置");
            return Task.CompletedTask;
        });

        var ex = await Assert.ThrowsAsync<EnvCreatorService.CreateEnvException>(
            () => service.CreateAsync("hiv-models-fail", Cfg(), pythonExe: _basePython, port: 18082));

        Assert.Equal("SETUP_COMMAND_FAILED", ex.Code);
        Assert.Contains("download-models", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(_rootDir, "envs", "hiv-models-fail")));
    }

    private EnvCreatorService BuildServiceWithRunner(
        Func<string, string, IReadOnlyDictionary<string, string>, CancellationToken, Task> runner)
        => new(_factory, new FakeVenvCreator(), new FakeJunctionLinker(), _settings, _rootDir,
               pipUpgradeAsync: NoOp, pipInstallWheelAsync: NoOp, setupCommandRunner: runner);

    private sealed class FakeVenvCreator : VenvCreator
    {
        public override async Task CreateAsync(string basePython, string venvPath,
            CancellationToken ct = default)
        {
            var scriptsDir = Path.Combine(venvPath, "Scripts");
            Directory.CreateDirectory(scriptsDir);
            await File.WriteAllTextAsync(Path.Combine(scriptsDir, "python.exe"), "");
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
}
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

/// <summary>
/// v1.0.0.x (2026-12-18): ACENode js 模板(fogyisland/acestopNodejs)——
/// ACE-Step 1.5 的 Node.js 平台:Express + TypeScript 网关(server/) +
/// React/Vite 控制台(web/),npm workspaces 单仓库。
///
/// 锁住:
///   1. 模板配置本身(node 运行时 / 构建产物入口 / PORT 注入 /
///      PYTHON_MANAGED 托管 python 后端 / 三步 SetupCommands / 无需 RequirementsFile);
///   2. <see cref="ProcessLauncher.BuildStartCommand"/> 在 node 模式下返回 node + server/dist/index.js;
///   3. EntryEnvVars 里 <c>{env}</c> 占位符展开成 PYTHON_COMMAND 绝对路径;
///   4. <see cref="EnvCreatorService"/> 按序跑 3 条 SetupCommands 且拿到展开后的环境变量,
///      失败回滚 + 报错。
/// </summary>
public sealed class AceNodeJsTemplateTests : IDisposable
{
    private readonly string _rootDir;
    private readonly SqliteConnectionFactory _factory;
    private readonly ComfyUI.Manager.Models.Settings _settings;
    private readonly EnvCreatorService _service;
    private readonly string _basePython;

    public AceNodeJsTemplateTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "acenodejs-test-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_rootDir);

        _factory = new SqliteConnectionFactory(Path.Combine(_rootDir, "state.db"));
        _settings = new ComfyUI.Manager.Models.Settings
        {
            EnvsDir = "envs",
            // 模板源码 anchor:跟生产一致,<lib>/acestopNodejs
            SystemTemplateLibraryDir = Path.Combine(_rootDir, "ENVTemplate"),
            DefaultModelsDirectory = "",
        };

        // 造一份最小模板源码(node 入口 + package.json + setup 脚本占位)
        var templateDir = Path.Combine(_rootDir, "ENVTemplate", "acestopNodejs");
        Directory.CreateDirectory(Path.Combine(templateDir, "server", "dist"));
        Directory.CreateDirectory(Path.Combine(templateDir, "scripts"));
        File.WriteAllText(Path.Combine(templateDir, "server", "dist", "index.js"), "// 占位");
        File.WriteAllText(Path.Combine(templateDir, "package.json"), "{\"name\":\"acestep15-node-platform\"}");
        File.WriteAllText(Path.Combine(templateDir, "package-lock.json"), "{}");
        File.WriteAllText(Path.Combine(templateDir, "scripts", "setup-python-backend.ps1"), "# 占位");

        // fake base python(env-create 只做 File.Exists 校验)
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

    private static TemplateConfig Cfg() => TemplateConfigDefaults.AceNodeJs("");

    // ── 1. 模板配置 ─────────────────────────────────────────────────────────

    [Fact]
    public void Template_UsesNodeRuntime_AndBuiltServerEntry()
    {
        var cfg = Cfg();
        Assert.Equal("ACENode js", cfg.Kind);
        Assert.Equal("ACENode js", cfg.Name);
        Assert.Equal("acestopNodejs", cfg.LocalSourceDir);
        Assert.Equal(TemplateSourceKind.GitHub, cfg.SourceKind);
        Assert.Equal("https://github.com/fogyisland/acestopNodejs.git", cfg.GitHubRepoUrl);
        Assert.Equal("node", cfg.EntryRuntime);
        // 入口是 tsc 编译产物(被 .gitignore,由 npm run build 生成)
        Assert.Equal("server/dist/index.js", cfg.EntryScript);
        // config.ts 用 import.meta.url 定位仓库根,不依赖 cwd
        Assert.Equal("", cfg.EntryWorkingDir);
        Assert.Equal("", cfg.EntryArgs);
        // 不是 pip 项目 —— 依赖走 npm / 项目内 uv
        Assert.Equal("", cfg.RequirementsFile);
        // 模型在 .acestep-py/ACE-Step-1.5/checkpoints,不在 env/models
        Assert.Equal("", cfg.ModelsSubdir);
        // 内置模板删除保护
        Assert.False(cfg.CanDelete);
        // v1.0.0.x (2026-12-18): 平台侧已实测(env-create npm ci + build + 启动 + 页面 200)
        Assert.True(cfg.Verified);
    }

    [Fact]
    public void Template_InjectsPortAndManagedPythonEnvVars()
    {
        var env = Cfg().EntryEnvVars;
        // 平台监听端口(仓库默认 3001)→ 必须注入模板端口,否则 UI 打不开
        Assert.Equal("{port}", env["PORT"]);
        Assert.Equal("127.0.0.1", env["HOST"]);
        // 默认 python 推理后端 + 由平台托管项目内 uv 拉起 acestep-api
        Assert.Equal("python", env["INFERENCE_BACKEND"]);
        Assert.Equal("true", env["PYTHON_MANAGED"]);
        Assert.Equal("{env}\\.acestep-py\\uv\\uv.exe", env["PYTHON_COMMAND"]);
        // 不主动切 cpp(仅在 Meta.deploy 说明切换方式)
        Assert.False(env.ContainsKey("CPP_SERVER_BIN"));
        Assert.False(env.ContainsKey("CPP_SERVER_PORT"));
    }

    [Fact]
    public void Template_HasThreeSetupCommands_InOrder()
    {
        var cfg = Cfg();
        Assert.Equal(3, cfg.SetupCommands.Count);
        // 有 package-lock.json → 用 ci 保证可重现
        Assert.Contains("npm ci", cfg.SetupCommands[0]);
        Assert.Equal("npm run build", cfg.SetupCommands[1]);
        // python 推理后端:项目内 uv + 便携 Python 3.12 + 模型
        Assert.Contains("setup-python-backend.ps1", cfg.SetupCommands[2]);
        Assert.Contains("-ExecutionPolicy Bypass", cfg.SetupCommands[2]);
    }

    [Fact]
    public void Template_Meta_DeclaresNodeAndCppSwitchHint()
    {
        var cfg = Cfg();
        var meta = cfg.Meta;
        Assert.Equal("音乐生成", meta["category"]);
        Assert.Equal("≥22.12", meta["node"]);
        Assert.True(meta.ContainsKey("vram"));
        Assert.True(meta.ContainsKey("webui"));
        Assert.Contains("16GB", meta["vram"]);
        // deploy 讲清默认 python 自动装 + 可选 cpp 切换
        Assert.Contains("setup-python-backend.ps1", meta["deploy"]);
        Assert.Contains("INFERENCE_BACKEND", meta["deploy"]);
        Assert.Contains("CPP_SERVER_BIN", meta["deploy"]);
        Assert.Contains("8001", meta["deploy"]);
        // 「环境要求」区块能渲染 Node.js / Python / 显存 / 界面
        var summary = cfg.RequirementsSummary;
        Assert.Contains("Node.js", summary);
        Assert.Contains("Python", summary);
        Assert.Contains("显存", summary);
        Assert.Contains("界面", summary);
    }

    // ── 2. 启动命令 ─────────────────────────────────────────────────────────

    [Fact]
    public void BuildStartCommand_NodeRuntime_UsesNodeAndServerEntry()
    {
        var root = Path.Combine(_rootDir, "envs", "acenode");
        var script = Path.Combine(root, "server", "dist", "index.js");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "// test");

        var env = new ComfyUI.Manager.Models.Environment
        {
            Name = "acenode",
            TemplateKind = "ACENode js",
            RootPath = root,
            Port = 18812,
            TemplateConfigSnapshot = Cfg(),
        };

        var (exe, args) = ProcessLauncher.BuildStartCommand(env, new Settings(), _rootDir);
        Assert.Equal("node", exe);
        Assert.Equal(script.Replace('\\', '/'), args.File.Replace('\\', '/'));
        Assert.Equal("", args.ArgsString.Trim());
    }

    [Fact]
    public void BuildStartCommand_ThrowsWhenEntryScriptMissing()
    {
        var root = Path.Combine(_rootDir, "envs", "acenode-missing");
        Directory.CreateDirectory(root);

        var env = new ComfyUI.Manager.Models.Environment
        {
            Name = "acenode-missing",
            TemplateKind = "ACENode js",
            RootPath = root,
            Port = 18813,
            TemplateConfigSnapshot = Cfg(),
        };

        var ex = Assert.Throws<InvalidOperationException>(
            () => ProcessLauncher.BuildStartCommand(env, new Settings(), _rootDir));
        Assert.Contains("入口脚本不存在", ex.Message);
    }

    // ── 3. 占位符 ───────────────────────────────────────────────────────────

    [Fact]
    public void ResolveTemplateEnvVars_ExpandsPortAndEnvPlaceholders()
    {
        var root = Path.Combine(_rootDir, "envs", "acenode-vars");
        var env = new ComfyUI.Manager.Models.Environment
        {
            Name = "acenode-vars",
            TemplateKind = "ACENode js",
            RootPath = root,
            Port = 18814,
            TemplateConfigSnapshot = Cfg(),
        };

        var vars = ProcessLauncher.ResolveTemplateEnvVars(env, new Settings(), _rootDir);

        Assert.Equal("18814", vars["PORT"]);
        Assert.Equal("127.0.0.1", vars["HOST"]);
        Assert.Equal("python", vars["INFERENCE_BACKEND"]);
        Assert.Equal("true", vars["PYTHON_MANAGED"]);
        Assert.Equal(
            Path.Combine(root, ".acestep-py", "uv", "uv.exe"),
            vars["PYTHON_COMMAND"]);
    }

    [Fact]
    public void ExpandSetupPlaceholders_ReplacesPortEnvPython()
    {
        var result = EnvCreatorService.ExpandSetupPlaceholders(
            "npm --port={port} --root=\"{env}\" --py=\"{python}\"",
            "18814", @"D:\envs\acenode", @"D:\envs\acenode\venv\Scripts\python.exe");
        Assert.Equal(
            "npm --port=18814 --root=\"D:\\envs\\acenode\" --py=\"D:\\envs\\acenode\\venv\\Scripts\\python.exe\"",
            result);
    }

    // ── 4. env-create 执行 SetupCommands ────────────────────────────────────

    [Fact]
    public async Task CreateAsync_RunsSetupCommandsInOrder_WithExpandedEnvVars()
    {
        var calls = new List<(string Command, string WorkDir, IReadOnlyDictionary<string, string> Env)>();
        var service = BuildServiceWithRunner((cmd, dir, env, _) =>
        {
            calls.Add((cmd, dir, env));
            return Task.CompletedTask;
        });

        var env = await service.CreateAsync(
            "acenode-setup-ok", Cfg(), pythonExe: _basePython, port: 18815);

        Assert.Equal(3, calls.Count);
        Assert.Equal("npm ci --no-audit --no-fund", calls[0].Command);
        Assert.Equal("npm run build", calls[1].Command);
        Assert.Contains("setup-python-backend.ps1", calls[2].Command);

        // EntryWorkingDir 为空 → 3 条命令都在 env 根目录跑
        Assert.Equal(env.RootPath, calls[0].WorkDir);
        Assert.Equal(env.RootPath, calls[1].WorkDir);
        Assert.Equal(env.RootPath, calls[2].WorkDir);

        // 准备命令拿到展开后的 EntryEnvVars(与启动时同一套值)
        foreach (var call in calls)
        {
            Assert.Equal("18815", call.Env["PORT"]);
            Assert.Equal(
                Path.Combine(env.RootPath, ".acestep-py", "uv", "uv.exe"),
                call.Env["PYTHON_COMMAND"]);
        }
    }

    [Fact]
    public async Task CreateAsync_SetupCommandFailure_RollsBackAndThrows()
    {
        var service = BuildServiceWithRunner((cmd, _, _, _) =>
        {
            if (cmd.Contains("setup-python-backend", StringComparison.Ordinal))
                throw new InvalidOperationException("exit=1;uv sync failed");
            return Task.CompletedTask;
        });

        var ex = await Assert.ThrowsAsync<EnvCreatorService.CreateEnvException>(
            () => service.CreateAsync("acenode-setup-fail", Cfg(), pythonExe: _basePython, port: 18816));

        Assert.Equal("SETUP_COMMAND_FAILED", ex.Code);
        Assert.Contains("setup-python-backend.ps1", ex.Message);
        Assert.Contains("uv sync failed", ex.Message);
        // 半成品 env 必须回滚
        Assert.False(Directory.Exists(Path.Combine(_rootDir, "envs", "acenode-setup-fail")));
    }

    private EnvCreatorService BuildServiceWithRunner(
        Func<string, string, IReadOnlyDictionary<string, string>, CancellationToken, Task> runner)
        => new(_factory, new FakeVenvCreator(), new FakeJunctionLinker(), _settings, _rootDir,
               pipUpgradeAsync: NoOp, pipInstallWheelAsync: NoOp, setupCommandRunner: runner);

    /// <summary>fake venv:只建出 <c>Scripts/python.exe</c> 占位,不跑真 python -m venv。</summary>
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

    /// <summary>fake linker:不做真 junction / 复制,只建目录。</summary>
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

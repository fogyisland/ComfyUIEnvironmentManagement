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
/// v1.0.0.x (2026-12-11): GifAnimate 模板(原色 GIF 工坊)+
/// <see cref="TemplateConfig.SetupCommands"/> 通用机制。
///
/// 这个模板引入一个新概念:「源码 clone 下来还不能直接跑」。
/// gifanimatePlatform 的 <c>server/index.mjs</c> 只托管 <c>dist/</c> 静态产物,而
/// <c>dist/</c> 是 Vite build 输出、被 .gitignore 掉,缺失时服务启动即
/// <c>process.exit(1)</c> → 必须在 env-create 末尾跑 <c>npm ci</c> + <c>npm run build</c>。
///
/// 锁住四件事:
///   1. 模板配置本身(node 运行时 / 入口 / PORT 注入 / 构建命令 / 无需 Python);
///   2. <see cref="ProcessLauncher.BuildStartCommand"/> 在 node 模式下返回 node + 脚本;
///   3. SetupCommands 占位符展开;
///   4. <see cref="EnvCreatorService"/> 真的会按序跑 SetupCommands,失败回滚 + 报错。
/// </summary>
public sealed class GifAnimateTemplateTests : IDisposable
{
    private readonly string _rootDir;
    private readonly SqliteConnectionFactory _factory;
    private readonly ComfyUI.Manager.Models.Settings _settings;
    private readonly EnvCreatorService _service;
    private readonly string _basePython;

    public GifAnimateTemplateTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "gifanimate-test-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_rootDir);

        _factory = new SqliteConnectionFactory(Path.Combine(_rootDir, "state.db"));
        _settings = new ComfyUI.Manager.Models.Settings
        {
            EnvsDir = "envs",
            // 模板源码 anchor:跟生产一致,<lib>/gifanimatePlatform
            SystemTemplateLibraryDir = Path.Combine(_rootDir, "ENVTemplate"),
            DefaultModelsDirectory = "",
        };

        // 造一份最小模板源码(node 入口 + package.json)
        var templateDir = Path.Combine(_rootDir, "ENVTemplate", "gifanimatePlatform");
        Directory.CreateDirectory(Path.Combine(templateDir, "server"));
        File.WriteAllText(Path.Combine(templateDir, "server", "index.mjs"), "// entry");
        File.WriteAllText(Path.Combine(templateDir, "package.json"), "{\"name\":\"colortrue-gif-studio\"}");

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

    private static TemplateConfig Cfg() => TemplateConfigDefaults.GifAnimate("");

    // ── 1. 模板配置 ─────────────────────────────────────────────────────────

    [Fact]
    public void Template_UsesNodeRuntime_AndServerEntry()
    {
        var cfg = Cfg();
        Assert.Equal("GifAnimate", cfg.Kind);
        Assert.Equal("gifanimatePlatform", cfg.LocalSourceDir);
        Assert.Equal(TemplateSourceKind.GitHub, cfg.SourceKind);
        Assert.Equal("https://github.com/fogyisland/gifanimatePlatform.git", cfg.GitHubRepoUrl);
        Assert.Equal("node", cfg.EntryRuntime);
        Assert.Equal("server/index.mjs", cfg.EntryScript);
        // server/index.mjs 自己 resolve(import.meta.url, '..') 找 dist/,不依赖 cwd
        Assert.Equal("", cfg.EntryWorkingDir);
        // 不是 pip 项目 —— 全程 Node + 浏览器 wasm
        Assert.Equal("", cfg.RequirementsFile);
        // v1.0.0.x (2026-12-11): 已实测(env-create + build + 启动 + 页面 200)
        Assert.True(cfg.Verified, "已实测通过,应 Verified=true");
        // 内置模板删除保护
        Assert.False(cfg.CanDelete);
    }

    [Fact]
    public void Template_InjectsPortEnvVar()
    {
        // server/index.mjs 读 process.env.PORT(默认 3000)→ 必须注入模板端口,
        // 否则点「启动」分配到的端口跟实际监听端口不一致,UI 打不开。
        Assert.Equal("{port}", Cfg().EntryEnvVars["PORT"]);
    }

    [Fact]
    public void Template_HasNpmSetupCommands_InOrder()
    {
        var cfg = Cfg();
        Assert.Equal(2, cfg.SetupCommands.Count);
        // 有 package-lock.json → 用 ci 保证可重现
        Assert.Contains("npm ci", cfg.SetupCommands[0]);
        Assert.Equal("npm run build", cfg.SetupCommands[1]);
    }

    [Fact]
    public void Template_Meta_DeclaresNodeRequirement_AndNoPython()
    {
        var cfg = Cfg();
        var meta = cfg.Meta;
        Assert.True(meta.ContainsKey("deploy"));
        Assert.Contains("Node.js", meta["deploy"]);
        Assert.Contains("npm", meta["deploy"]);
        Assert.Equal("不需要", meta["python"]);
        Assert.Equal("图像工具", meta["category"]);
        // 「环境要求」区块(Node.js 行)必须能渲染出来
        Assert.Contains("Node.js", cfg.RequirementsSummary);
        Assert.Contains("不需要", cfg.RequirementsSummary);
    }

    // ── 2. 启动命令 ─────────────────────────────────────────────────────────

    [Fact]
    public void BuildStartCommand_NodeRuntime_UsesNodeAndServerScript()
    {
        var root = Path.Combine(_rootDir, "envs", "gif");
        var script = Path.Combine(root, "server", "index.mjs");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "// test");

        var env = new ComfyUI.Manager.Models.Environment
        {
            Name = "gif",
            TemplateKind = "GifAnimate",
            RootPath = root,
            Port = 18712,
            TemplateConfigSnapshot = Cfg(),
        };

        var (exe, args) = ProcessLauncher.BuildStartCommand(env, new Settings(), _rootDir);
        Assert.Equal("node", exe);
        Assert.Equal(script.Replace('\\', '/'), args.File.Replace('\\', '/'));
    }

    [Fact]
    public void BuildStartCommand_ThrowsWhenEntryScriptMissing()
    {
        var root = Path.Combine(_rootDir, "envs", "gif-missing");
        Directory.CreateDirectory(root);

        var env = new ComfyUI.Manager.Models.Environment
        {
            Name = "gif-missing",
            TemplateKind = "GifAnimate",
            RootPath = root,
            Port = 18713,
            TemplateConfigSnapshot = Cfg(),
        };

        var ex = Assert.Throws<InvalidOperationException>(
            () => ProcessLauncher.BuildStartCommand(env, new Settings(), _rootDir));
        Assert.Contains("入口脚本不存在", ex.Message);
    }

    // ── 3. 占位符 ───────────────────────────────────────────────────────────

    [Fact]
    public void ExpandSetupPlaceholders_ReplacesPortEnvPython()
    {
        var result = EnvCreatorService.ExpandSetupPlaceholders(
            "npm --port={port} --root=\"{env}\" --py=\"{python}\"",
            "18712", @"D:\envs\gif", @"D:\envs\gif\venv\Scripts\python.exe");
        Assert.Equal(
            "npm --port=18712 --root=\"D:\\envs\\gif\" --py=\"D:\\envs\\gif\\venv\\Scripts\\python.exe\"",
            result);
    }

    // ── 4. env-create 执行 SetupCommands ────────────────────────────────────

    [Fact]
    public async Task CreateAsync_RunsSetupCommandsInOrder_InEnvRoot()
    {
        var calls = new List<(string Command, string WorkDir)>();
        var service = BuildServiceWithRunner((cmd, dir, _, _) =>
        {
            calls.Add((cmd, dir));
            return Task.CompletedTask;
        });

        var env = await service.CreateAsync(
            "gif-setup-ok", Cfg(), pythonExe: _basePython, port: 18712);

        Assert.Equal(2, calls.Count);
        Assert.Equal("npm ci --no-audit --no-fund", calls[0].Command);
        Assert.Equal("npm run build", calls[1].Command);
        // EntryWorkingDir 为空 → 在 env 根目录跑(dist/ 就在那里被 server 读)
        Assert.Equal(env.RootPath, calls[0].WorkDir);
        Assert.Equal(env.RootPath, calls[1].WorkDir);
    }

    [Fact]
    public async Task CreateAsync_SetupCommandFailure_RollsBackAndThrows()
    {
        var service = BuildServiceWithRunner((cmd, _, _, _) =>
        {
            if (cmd.Contains("build", StringComparison.Ordinal))
                throw new InvalidOperationException("exit=1;vite build failed");
            return Task.CompletedTask;
        });

        var ex = await Assert.ThrowsAsync<EnvCreatorService.CreateEnvException>(
            () => service.CreateAsync("gif-setup-fail", Cfg(), pythonExe: _basePython, port: 18713));

        Assert.Equal("SETUP_COMMAND_FAILED", ex.Code);
        Assert.Contains("npm run build", ex.Message);
        Assert.Contains("vite build failed", ex.Message);
        // 半成品 env 必须回滚 —— 留着只会让用户点启动后看到一堆 Node 报错
        Assert.False(Directory.Exists(Path.Combine(_rootDir, "envs", "gif-setup-fail")));
    }

    [Fact]
    public async Task CreateAsync_NoSetupCommands_SkipsRunner()
    {
        var cfg = Cfg();
        cfg.SetupCommands = new List<string>();

        var callCount = 0;
        var service = BuildServiceWithRunner((_, _, _, _) =>
        {
            callCount++;
            return Task.CompletedTask;
        });

        await service.CreateAsync("gif-no-setup", cfg, pythonExe: _basePython, port: 18714);
        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task CreateAsync_SetupCommandsRun_EvenWhenRequirementsFileEmpty()
    {
        // 显式锁「npm 构建 ≠ pip 依赖」这层语义:RequirementsFile 空不影响 SetupCommands。
        var cfg = Cfg();
        Assert.Equal("", cfg.RequirementsFile);

        var ran = false;
        var service = BuildServiceWithRunner((_, _, _, _) =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        await service.CreateAsync("gif-npm-only", cfg, pythonExe: _basePython, port: 18715);
        Assert.True(ran);
    }

    private EnvCreatorService BuildServiceWithRunner(
        Func<string, string, IReadOnlyDictionary<string, string>, CancellationToken, Task> runner)
        => new(_factory, new FakeVenvCreator(), new FakeJunctionLinker(), _settings, _rootDir,
               pipUpgradeAsync: NoOp, pipInstallWheelAsync: NoOp, setupCommandRunner: runner);

    /// <summary>
    /// fake venv:只建出 <c>Scripts/python.exe</c> 占位,不跑真 <c>python -m venv</c>
    /// (跟 EnvCreatorServiceTests 里的同名 fake 一致)。
    /// </summary>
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
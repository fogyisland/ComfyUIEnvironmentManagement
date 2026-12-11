using System;
using System.IO;
using System.Linq;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v1.0.0.x (2026-12-10): MusicVoiceSplit 模板 + 启动模式扩展(node 运行时 / 模块模式)。
///
/// 这个模板是第一个「入口是 Node 应用、且要把自己拉起的 Python 子进程指向模板 venv」的
/// 模板,所以锁住三件事:
///   1. 模板配置本身(node 运行时 / 工作目录 / 环境变量 / 依赖文件路径);
///   2. <see cref="ProcessLauncher.BuildStartCommand"/> 在 node 模式下返回 node + 正确脚本;
///   3. 环境变量占位符({port} / {env} / {python})正确展开。
/// </summary>
public sealed class MusicVoiceSplitTemplateTests
{
    private static TemplateConfig Cfg() => TemplateConfigDefaults.MusicVoiceSplit("");

    [Fact]
    public void Template_UsesNodeRuntime_AndGatewayEntry()
    {
        var cfg = Cfg();
        Assert.Equal("MusicVoiceSplit", cfg.Kind);
        Assert.Equal("MusicVoiceSplit", cfg.LocalSourceDir);
        Assert.Equal(TemplateSourceKind.GitHub, cfg.SourceKind);
        Assert.Equal("https://github.com/fogyisland/MusicVoiceSplit.git", cfg.GitHubRepoUrl);
        // 入口 = Node 网关脚本(不是 Python 脚本)
        Assert.Equal("node", cfg.EntryRuntime);
        Assert.Equal("nodejs/server/index.mjs", cfg.EntryScript);
        // 工作目录 = nodejs/(网关的 cwd)
        Assert.Equal("nodejs", cfg.EntryWorkingDir);
        // Python 依赖在 server/requirements.txt
        Assert.Equal("server/requirements.txt", cfg.RequirementsFile);
        // v1.0.0.x (2026-12-11): 已实测(网关 HTTP 200 + /api/health engine ready)
        Assert.True(cfg.Verified, "已实测通过,应 Verified=true");
    }

    [Fact]
    public void Template_PointsGatewayAtEnvVenvPython()
    {
        var cfg = Cfg();
        // 网关端口 = 模板端口;引擎用本 env 的 venv python(否则 fallback 到系统 python)
        Assert.Equal("{port}", cfg.EntryEnvVars["MUSICSPLIT_GATEWAY_PORT"]);
        Assert.Equal("{python}", cfg.EntryEnvVars["MUSICSPLIT_PYTHON"]);
    }

    [Fact]
    public void Template_Meta_DeclaresNodeAndFfmpegRequirements()
    {
        var meta = Cfg().Meta;
        Assert.True(meta.ContainsKey("deploy"));
        Assert.Contains("Node.js", meta["deploy"]);
        Assert.Contains("ffmpeg", meta["deploy"]);
        Assert.Equal("音频处理", meta["category"]);
    }

    [Fact]
    public void BuildStartCommand_NodeRuntime_UsesNodeAndScript()
    {
        var env = BuildEnv(new TemplateConfig
        {
            Name = "mvs",
            Kind = "MusicVoiceSplit",
            LocalSourceDir = "MusicVoiceSplit",
            EntryRuntime = "node",
            EntryScript = "nodejs/server/index.mjs",
            EntryWorkingDir = "nodejs",
            EntryArgs = "--port {port}",
            EntryEnvVars = new() { ["MUSICSPLIT_GATEWAY_PORT"] = "{port}" },
        }, root: @"D:\envs\mvs", port: 8711);

        // 入口脚本文件 + 工作目录都必须存在
        var workdir = Path.Combine(env.RootPath!, "nodejs");
        var script = Path.Combine(workdir, "server", "index.mjs");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "// test");

        var (exe, args) = ProcessLauncher.BuildStartCommand(env, new Settings(), @"D:\");
        Assert.Equal("node", exe);
        // 路径分隔符:EntryScript 用 "/" 写,Path.Combine 在 Windows 上产出 "\"
        Assert.Equal(script.Replace('\\', '/'), args.File.Replace('\\', '/'));
        // {port} 已替换
        Assert.Contains("8711", args.ArgsString);
    }

    [Fact]
    public void BuildStartCommand_NodeRuntime_ThrowsWhenScriptMissing()
    {
        var env = BuildEnv(new TemplateConfig
        {
            Name = "mvs",
            Kind = "MusicVoiceSplit",
            EntryRuntime = "node",
            EntryScript = "nodejs/server/index.mjs",
            EntryWorkingDir = "nodejs",
        }, root: @"D:\envs\mvs-missing", port: 8711);

        // 工作目录存在但脚本缺失 → 报「入口脚本不存在」
        Directory.CreateDirectory(Path.Combine(env.RootPath!, "nodejs", "server"));

        var ex = Assert.Throws<InvalidOperationException>(
            () => ProcessLauncher.BuildStartCommand(env, new Settings(), @"D:\"));
        Assert.Contains("入口脚本不存在", ex.Message);
    }

    [Fact]
    public void BuildStartCommand_ModuleMode_UsesDashMMarker()
    {
        var env = BuildEnv(new TemplateConfig
        {
            Name = "mod",
            Kind = "MusicVoiceSplit",
            EntryModule = "musicsplit_server",
            EntryWorkingDir = "server",
            EntryArgs = "--host 127.0.0.1 --port {port}",
        }, root: @"D:\envs\mod", port: 8710);

        // 工作目录必须存在
        Directory.CreateDirectory(Path.Combine(env.RootPath!, "server"));

        var (exe, args) = ProcessLauncher.BuildStartCommand(env, new Settings(), @"D:\");
        Assert.Equal(ProcessLauncher.ModuleEntryMarker, args.File);
        Assert.StartsWith("musicsplit_server", args.ArgsString);
        Assert.Contains("--port 8710", args.ArgsString);
        // exe 仍是 venv python
        Assert.Contains("python.exe", exe);
    }

    [Fact]
    public void ResolveWorkingDirectory_UsesEntryWorkingDir_ForNodeAndModuleModes()
    {
        var env = BuildEnv(new TemplateConfig
        {
            Name = "mvs",
            Kind = "MusicVoiceSplit",
            EntryRuntime = "node",
            EntryScript = "nodejs/server/index.mjs",
            EntryWorkingDir = "nodejs",
        }, root: @"D:\envs\mvs", port: 8711);

        var script = Path.Combine(env.RootPath!, "nodejs", "server", "index.mjs");
        var dir = ProcessLauncher.ResolveWorkingDirectory(env, new Settings(), @"D:\", script);
        Assert.Equal(Path.Combine(@"D:\envs\mvs", "nodejs"), dir);

        // 模块模式:entryFile = "-m" 标记 → 也用 EntryWorkingDir
        var moduleDir = ProcessLauncher.ResolveWorkingDirectory(
            env, new Settings(), @"D:\", ProcessLauncher.ModuleEntryMarker);
        Assert.Equal(Path.Combine(@"D:\envs\mvs", "nodejs"), moduleDir);
    }

    [Fact]
    public void ResolveTemplateEnvVars_ExpandsPortEnvAndPython()
    {
        var env = BuildEnv(new TemplateConfig
        {
            Name = "mvs",
            Kind = "MusicVoiceSplit",
            EntryEnvVars = new()
            {
                ["PORT"] = "{port}",
                ["ROOT"] = "{env}",
                ["PY"] = "{python}",
            },
        }, root: @"D:\envs\mvs", port: 8711);

        var vars = ProcessLauncher.ResolveTemplateEnvVars(env, new Settings(), @"D:\");
        Assert.Equal("8711", vars["PORT"]);
        Assert.Equal(@"D:\envs\mvs", vars["ROOT"]);
        Assert.Contains("python.exe", vars["PY"]);
    }

    [Fact]
    public void ExpandEnvPlaceholder_ReplacesAllThreePlaceholders()
    {
        var result = ProcessLauncher.ExpandEnvPlaceholder(
            "{port}|{env}|{python}", "9000", @"D:\e", @"D:\e\venv\Scripts\python.exe");
        Assert.Equal("9000|D:\\e|D:\\e\\venv\\Scripts\\python.exe", result);
    }

    private static ComfyUI.Manager.Models.Environment BuildEnv(TemplateConfig cfg, string root, int port)
    {
        var env = new ComfyUI.Manager.Models.Environment
        {
            Name = cfg.Name,
            TemplateKind = cfg.Kind,
            RootPath = root,
            Port = port,
            TemplateConfigSnapshot = cfg,
        };
        return env;
    }
}

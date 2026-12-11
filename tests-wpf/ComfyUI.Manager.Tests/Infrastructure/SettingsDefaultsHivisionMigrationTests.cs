using System;
using System.Linq;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Infrastructure;

/// <summary>
/// v1.0.0.x (2026-12-11): <c>SettingsDefaults.Apply</c> 里的 HivisionIDPhotos 换源迁移。
///
/// 背景:模板模板是 seed-only(<c>if (!ContainsKey)</c>)—— 老用户 settings.inf 里
/// 已有的 HivisionIDPhotos 条目不会被覆盖。而本轮把模板从上游 Python/Gradio 版
/// 换成了项目方自研的 Node.js/ONNX 版,执行字段(app.py / entry_runtime=python /
/// LocalSourceDir)全变了。不迁移的话老用户点「启动」会跑一个不存在的 app.py。
///
/// 锁住:
///  1. 旧 Python 配置 → 被迁移成 Node 配置;
///  2. 用户已自定义过(URL 换了 / 入口改了)→ 整体跳过,不覆盖;
///  3. 幂等 —— 连跑两次结果一致;
///  4. 迁移后 Meta 里的 Python/界面描述同步换成 Node 版(不能留 Gradio 痕迹)。
/// </summary>
public sealed class SettingsDefaultsHivisionMigrationTests
{
    private const string ProjectRoot = "D:/proj";

    [Fact]
    public void Apply_LegacyPythonHivision_MigratesToNodeTemplate()
    {
        var s = new Settings();
        // 模拟老用户 settings.inf:上游 Python/Gradio 版全套执行字段
        s.Templates["HivisionIDPhotos"] = new TemplateConfig
        {
            Name = "HivisionIDPhotos",
            Kind = "HivisionIDPhotos",
            LocalSourceDir = "HivisionIDPhotos",
            SourceKind = TemplateSourceKind.GitHub,
            GitHubRepoUrl = "https://github.com/Zeyi-Lin/HivisionIDPhotos.git",
            EntryRuntime = "python",
            EntryScript = "app.py",
            EntryArgs = "--port {port}",
            ModelsSubdir = "models",
            Meta = new()
            {
                ["category"] = "图像处理",
                ["python"] = "3.10+",
                ["webui"] = "Gradio(--port {port})",
            },
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        var cfg = s.Templates["HivisionIDPhotos"];
        // 执行字段全部换成 Node 版
        Assert.Equal("node", cfg.EntryRuntime);
        Assert.Equal("dist/server/main.js", cfg.EntryScript);
        Assert.Equal("hivisionphotowithNODEJS", cfg.LocalSourceDir);
        Assert.Equal("https://github.com/fogyisland/hivisionphotowithNODEJS.git", cfg.GitHubRepoUrl);
        // 模型遵从 env 默认 models(不注入 MODELS_DIR)+ 端口注入
        Assert.Equal("{port}", cfg.EntryEnvVars["PORT"]);
        Assert.False(cfg.EntryEnvVars.ContainsKey("MODELS_DIR"));
        Assert.Equal("", cfg.ModelsSubdir);
        // 三个 setup 步骤
        Assert.Equal(3, cfg.SetupCommands.Count);
        // Meta 同步(不能残留 Python/Gradio 描述)
        Assert.Equal("不需要(纯 Node + ONNX)", cfg.Meta["python"]);
        Assert.DoesNotContain("Gradio", cfg.Meta["webui"]);
        Assert.Contains("hivisionphotowithNODEJS", cfg.Meta["repo"]);
    }

    [Fact]
    public void Apply_CustomizedByUser_IsNotOverwritten()
    {
        // 用户自己 fork 了别的仓库 / 手改了入口 → 不能整体跳过前要先确认它不像旧 Python 版
        var s = new Settings();
        s.Templates["HivisionIDPhotos"] = new TemplateConfig
        {
            Kind = "HivisionIDPhotos",
            LocalSourceDir = "HivisionIDPhotos",
            GitHubRepoUrl = "https://github.com/myfork/HivisionIDPhotos.git",
            EntryRuntime = "python",
            EntryScript = "app.py",
            Meta = new() { ["python"] = "3.11" },
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        var cfg = s.Templates["HivisionIDPhotos"];
        // URL 不是上游 → 整体不迁移
        Assert.Equal("https://github.com/myfork/HivisionIDPhotos.git", cfg.GitHubRepoUrl);
        Assert.Equal("app.py", cfg.EntryScript);
        Assert.Equal("python", cfg.EntryRuntime);
        // 用户自己填的 Meta 也不能被覆盖
        Assert.Equal("3.11", cfg.Meta["python"]);
    }

    [Fact]
    public void Apply_AlreadyNodeTemplate_IsIdempotent()
    {
        // 已是 Node 版(新装用户 / 第二次启动)→ 再跑不应改动
        var s = new Settings();
        s.Templates["HivisionIDPhotos"] = TemplateConfigDefaults.HivisionIdPhotos(ProjectRoot);

        SettingsDefaults.Apply(s, ProjectRoot);
        var first = s.Templates["HivisionIDPhotos"];

        SettingsDefaults.Apply(s, ProjectRoot);
        var second = s.Templates["HivisionIDPhotos"];

        Assert.Equal(first.LocalSourceDir, second.LocalSourceDir);
        Assert.Equal(first.EntryRuntime, second.EntryRuntime);
        Assert.Equal(first.EntryScript, second.EntryScript);
        Assert.Equal(first.SetupCommands.Count, second.SetupCommands.Count);
        Assert.Equal(first.EntryEnvVars["PORT"], second.EntryEnvVars["PORT"]);
        Assert.Equal(first.EntryEnvVars.Count, second.EntryEnvVars.Count);
    }

    [Fact]
    public void Apply_LegacyWithPartialCustomization_StillMigrates()
    {
        // 只改了 EntryArgs(留给用户自定的 CLI 参数)但仍指向上游 → 迁移执行字段,
        // 用户改过的 Meta category 不应被抹
        var s = new Settings();
        s.Templates["HivisionIDPhotos"] = new TemplateConfig
        {
            Kind = "HivisionIDPhotos",
            LocalSourceDir = "HivisionIDPhotos",
            GitHubRepoUrl = "https://github.com/Zeyi-Lin/HivisionIDPhotos.git",
            EntryRuntime = "python",
            EntryScript = "app.py",
            EntryArgs = "--port {port} --custom-flag",
            Meta = new() { ["category"] = "我的自定义分类", ["vram"] = "CPU 即可(轻量)" },
        };

        SettingsDefaults.Apply(s, ProjectRoot);

        var cfg = s.Templates["HivisionIDPhotos"];
        Assert.Equal("node", cfg.EntryRuntime);
        // category 不在迁移覆盖名单里 → 保留用户值
        Assert.Equal("我的自定义分类", cfg.Meta["category"]);
        // vram 在覆盖名单里 → 换成新版
        Assert.Contains("CPU 推理", cfg.Meta["vram"]);
    }

    [Fact]
    public void Apply_NoHivisionEntry_SeedsFreshDefault()
    {
        // 全新用户(settings.inf 无该条目)→ seed 写 Node 版
        var s = new Settings();
        SettingsDefaults.Apply(s, ProjectRoot);

        var cfg = s.Templates["HivisionIDPhotos"];
        Assert.Equal("node", cfg.EntryRuntime);
        Assert.Equal("hivisionphotowithNODEJS", cfg.LocalSourceDir);
        Assert.Equal("https://github.com/fogyisland/hivisionphotowithNODEJS.git", cfg.GitHubRepoUrl);
    }

    [Fact]
    public void Apply_StaleIdphotoModelsOverride_IsRemoved()
    {
        // 早期版本注入过 MODELS_DIR={env}/idphoto-models(模型隔离);
        // 现在改为遵从 env 默认 models → 必须撤回这个覆盖。
        var s = new Settings();
        s.Templates["HivisionIDPhotos"] = TemplateConfigDefaults.HivisionIdPhotos(ProjectRoot);
        s.Templates["HivisionIDPhotos"].EntryEnvVars["MODELS_DIR"] = "{env}/idphoto-models";

        SettingsDefaults.Apply(s, ProjectRoot);

        var cfg = s.Templates["HivisionIDPhotos"];
        Assert.False(cfg.EntryEnvVars.ContainsKey("MODELS_DIR"),
            "指向 idphoto-models 的旧覆盖应被移除,让模型回到 env 默认 models");
        // PORT 不动
        Assert.Equal("{port}", cfg.EntryEnvVars["PORT"]);
    }

    [Fact]
    public void Apply_UserCustomModelDir_IsPreserved()
    {
        // 用户自己把 MODELS_DIR 指到别处(自整理权重目录)→ 尊重其意图,不删
        var s = new Settings();
        s.Templates["HivisionIDPhotos"] = TemplateConfigDefaults.HivisionIdPhotos(ProjectRoot);
        s.Templates["HivisionIDPhotos"].EntryEnvVars["MODELS_DIR"] = @"D:\my-weights\idphoto";

        SettingsDefaults.Apply(s, ProjectRoot);

        var cfg = s.Templates["HivisionIDPhotos"];
        Assert.Equal(@"D:\my-weights\idphoto", cfg.EntryEnvVars["MODELS_DIR"]);
    }
}
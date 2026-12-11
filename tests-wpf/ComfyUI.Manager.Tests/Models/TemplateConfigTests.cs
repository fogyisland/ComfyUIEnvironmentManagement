using System.IO;
using System.Text.Json;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Models;

public class TemplateConfigTests
{
    [Fact]
    public void RoundTrip_AllFields_PreservesValues()
    {
        var original = new TemplateConfig
        {
            Name = "ComfyUI",
            Kind = "ComfyUI",
            LocalSourceDir = "Templates/ComfyUI",
            SourceKind = TemplateSourceKind.GitHub,
            GitHubRepoUrl = "https://github.com/foo/bar.git",
            EntryScript = "main.py",
            EntryArgs = "--port {port} --listen 0.0.0.0",
            ModelsSubdir = "models",
            ExtraJunctionTargets = new System.Collections.Generic.List<string> { "extra1", "extra2" },
            UserExtraArgs = "--preview-method auto",
            Verified = true,                              // v1.0.0.x (2026-08-31) 新字段,确保 round-trip
            RequirementsFile = "requirements_versions.txt", // v1.0.0.x (2026-09-01) 新字段,确保 round-trip
        };

        // Use JsonOptions.Default to mirror production serialization (includes JsonStringEnumConverter).
        var json = JsonSerializer.Serialize(original, JsonOptions.Default);
        var restored = JsonSerializer.Deserialize<TemplateConfig>(json, JsonOptions.Default);

        Assert.NotNull(restored);
        Assert.Equal("ComfyUI", restored!.Name);
        Assert.Equal("ComfyUI", restored.Kind);
        Assert.Equal("Templates/ComfyUI", restored.LocalSourceDir);
        Assert.Equal(TemplateSourceKind.GitHub, restored.SourceKind);
        Assert.Equal("https://github.com/foo/bar.git", restored.GitHubRepoUrl);
        Assert.Equal("main.py", restored.EntryScript);
        Assert.Equal("--port {port} --listen 0.0.0.0", restored.EntryArgs);
        Assert.Equal("models", restored.ModelsSubdir);
        Assert.Equal(2, restored.ExtraJunctionTargets.Count);
        Assert.Equal("--preview-method auto", restored.UserExtraArgs);
        Assert.True(restored.Verified);
        Assert.Equal("requirements_versions.txt", restored!.RequirementsFile);
    }

    [Fact]
    public void DefaultValues_AreEmptyStrings_AndEmptyList()
    {
        var c = new TemplateConfig();
        Assert.Equal("", c.Name);
        Assert.Equal("", c.Kind);
        Assert.Equal("", c.LocalSourceDir);
        Assert.Equal(TemplateSourceKind.Local, c.SourceKind);
        Assert.Equal("", c.GitHubRepoUrl);
        Assert.Equal("", c.EntryScript);
        Assert.Equal("", c.EntryArgs);
        Assert.Equal("models", c.ModelsSubdir); // G5 default
        Assert.Empty(c.ExtraJunctionTargets);
        Assert.Equal("", c.UserExtraArgs);
        Assert.False(c.Verified);
        Assert.Equal("", c.RequirementsFile);  // v1.0.0.x (2026-09-01) RequirementsFile default = ""
    }

    [Fact]
    public void JsonPropertyNames_MatchSpec()
    {
        // spec §3 verbatim property names. Uses JsonOptions.Default so the JsonStringEnumConverter
        // serializes SourceKind as "Local" (string) instead of 0 (int) — matches production settings.json.
        var c = new TemplateConfig { Name = "X", Kind = "X" };
        var json = JsonSerializer.Serialize(c, JsonOptions.Default);
        Assert.Contains("\"name\":\"X\"", json);
        Assert.Contains("\"kind\":\"X\"", json);
        Assert.Contains("\"local_source_dir\":\"\"", json);
        Assert.Contains("\"source_kind\":\"Local\"", json); // default
        Assert.Contains("\"github_repo_url\":\"\"", json);
        Assert.Contains("\"entry_script\":\"\"", json);
        Assert.Contains("\"entry_args\":\"\"", json);
        Assert.Contains("\"models_subdir\":\"models\"", json);
        Assert.Contains("\"extra_junction_targets\":[]", json);
        Assert.Contains("\"user_extra_args\":\"\"", json);
        Assert.Contains("\"meta\":{}", json);
        Assert.Contains("\"verified\":false", json);
        // v1.0.0.x (2026-09-01): RequirementsFile 新字段 — snake_case "requirements_file":""
        Assert.Contains("\"requirements_file\":\"\"", json);
    }

    [Fact]
    public void BackwardCompat_OldJson_NoRequirementsFile_DefaultsToEmpty()
    {
        // v1.0.0.x (2026-09-01): 老 settings.inf 没 "requirements_file" 字段 ——
        // JsonSerializer 默认 "" → 没 button → 零迁移成本(跟 Verified 同 pattern)。
        const string oldJson = """{"name":"ComfyUI","kind":"ComfyUI","local_source_dir":"ComfyUI","entry_script":"main.py","entry_args":"--port {port}","models_subdir":"models","extra_junction_targets":[],"user_extra_args":"","verified":false}""";
        var c = JsonSerializer.Deserialize<TemplateConfig>(oldJson, JsonOptions.Default)!;
        Assert.Equal("", c.RequirementsFile);
    }

    [Fact]
    public void BackwardCompat_OldJson_NoSourceKind_DefaultsToLocal()
    {
        // T2 seeded settings.json has TemplateConfig entries without source_kind/github_repo_url.
        // After T13 adds those fields, deserializing old JSON must still work and default to Local.
        const string oldJson = """{"name":"X","kind":"X","local_source_dir":"x","entry_script":"","entry_args":"","models_subdir":"models","extra_junction_targets":[],"user_extra_args":""}""";
        var c = JsonSerializer.Deserialize<TemplateConfig>(oldJson, JsonOptions.Default)!;
        Assert.Equal(TemplateSourceKind.Local, c.SourceKind);
        Assert.Equal("", c.GitHubRepoUrl);
    }

    [Fact]
    public void BackwardCompat_OldJson_NoVerified_DefaultsToFalse()
    {
        // v1.0.0.x (2026-08-31): 老 settings.inf 没 "verified" 字段 ——
        // JsonSerializer 默认 false → 没绿色 badge,跟项目方 only 决策一致
        // (新模板不自动升级到 verified=true,等项目方手动 ship 时再设)。
        // 还测了 "source_kind" 是 T29 之前老 JSON 里没有的字段(T29+ default Local=0,
        // 缺字段 → default → 零迁移成本)。
        const string oldJson = """{"name":"ComfyUI","kind":"ComfyUI","local_source_dir":"ComfyUI","entry_script":"main.py","entry_args":"--port {port}","models_subdir":"models","extra_junction_targets":[],"user_extra_args":""}""";
        var c = JsonSerializer.Deserialize<TemplateConfig>(oldJson, JsonOptions.Default)!;
        Assert.False(c.Verified);
    }

    [Fact]
    public void JsonPropertyNames_SnakeCase_WithoutExplicitOptions()
    {
        // JsonOptions uses CamelCase globally, but call JsonSerializer.Serialize without options here so
        // the explicit [JsonPropertyName] attributes are the only mapping. Guards against accidental
        // attribute removal for fields whose CamelCase rendering happens to match snake_case (a no-op bug).
        var c = new TemplateConfig { LocalSourceDir = "x", ExtraJunctionTargets = new() { "a" } };
        var json = JsonSerializer.Serialize(c);
        Assert.Contains("local_source_dir", json);
        Assert.Contains("extra_junction_targets", json);
    }

    // --- T16: CanUpdateSource + SourceKindBadge computed properties ---

    [Fact]
    public void CanUpdateSource_LocalBuiltIn_True()
    {
        var cfg = new TemplateConfig { Kind = "ComfyUI", SourceKind = TemplateSourceKind.Local };
        Assert.True(cfg.CanUpdateSource);
    }

    [Fact]
    public void CanUpdateSource_LocalCustom_False()
    {
        var cfg = new TemplateConfig { Kind = "MySwarm", SourceKind = TemplateSourceKind.Local };
        Assert.False(cfg.CanUpdateSource);
    }

    [Fact]
    public void CanUpdateSource_GitHub_True()
    {
        var cfg = new TemplateConfig { Kind = "Anything", SourceKind = TemplateSourceKind.GitHub, GitHubRepoUrl = "https://x" };
        Assert.True(cfg.CanUpdateSource);
    }

    [Fact]
    public void SourceKindBadge_LocalKind_ReturnsGitHubText()
    {
        // v1.0.0.x 用户改回 "[GitHub]" 统一 ——
        // "模板管理的内容就不需要写内置,就写成 github",所有 built-in 统一显示 [GitHub],
        // 不再区分 Local vs GitHub 两种文案。
        var cfg = new TemplateConfig { Kind = "MySwarm", SourceKind = TemplateSourceKind.Local };
        Assert.Equal("[GitHub]", cfg.SourceKindBadge);
    }

    [Fact]
    public void SourceKindBadge_GitHubKind_ReturnsGitHubText()
    {
        var cfg = new TemplateConfig { Kind = "GhTpl", SourceKind = TemplateSourceKind.GitHub, GitHubRepoUrl = "https://x" };
        Assert.Equal("[GitHub]", cfg.SourceKindBadge);
    }

    // --- v1.0.0.x: CanDelete (hides grayed-out Delete button on built-in templates) ---

    [Fact]
    public void CanDelete_BuiltInComfyUI_False()
    {
        var cfg = new TemplateConfig { Kind = "ComfyUI" };
        Assert.False(cfg.CanDelete);
    }

    [Fact]
    public void CanDelete_A1111Kind_NowTrue_TemplateDeprecated()
    {
        // v1.0.0.x: A1111 模板已下线 — Stability-AI/stablediffusion 仓库已从 github 移除。
        // A1111 不再是 built-in,不再受 G13 delete 保护;用户可以在 Settings 面板手动
        // 删除残留的 A1111 entries(DB 启动期也会自动清掉 template_kind='A1111' 行)。
        var cfg = new TemplateConfig { Kind = "A1111" };
        Assert.True(cfg.CanDelete);
    }

    [Fact]
    public void CanDelete_CustomLocal_True()
    {
        var cfg = new TemplateConfig { Kind = "MySwarm", SourceKind = TemplateSourceKind.Local };
        Assert.True(cfg.CanDelete);
    }

    [Fact]
    public void CanDelete_CustomGitHub_True()
    {
        // v1.0.0.x: Forge 现在是 built-in(本地 shipped),不能用作 custom 例子;
        // 改用 "MyVoiceTts" 之类非 built-in kind 测 custom GitHub delete 路径。
        var cfg = new TemplateConfig { Kind = "MyVoiceTts", SourceKind = TemplateSourceKind.GitHub, GitHubRepoUrl = "https://x" };
        Assert.True(cfg.CanDelete);
    }

    [Fact]
    public void CanDelete_EmptyKind_True()
    {
        var cfg = new TemplateConfig { Kind = "" };
        Assert.True(cfg.CanDelete);
    }

    // --- v1.0.0.x: 6 new built-in kinds (G13 delete 保护) ---

    [Fact]
    public void CanDelete_BuiltInForge_False()
    {
        var cfg = new TemplateConfig { Kind = "Forge", SourceKind = TemplateSourceKind.Local };
        Assert.False(cfg.CanDelete);
    }

    [Fact]
    public void CanDelete_BuiltInOpenVoice_False()
    {
        var cfg = new TemplateConfig { Kind = "OpenVoice", SourceKind = TemplateSourceKind.GitHub, GitHubRepoUrl = "https://x" };
        Assert.False(cfg.CanDelete);
    }

    // --- v1.0.0.x (2026-08-29): 4 new built-in video/image-gen kinds (G13 delete 保护) ---

    [Fact]
    public void CanDelete_BuiltInCogVideoX_False()
    {
        var cfg = new TemplateConfig { Kind = "CogVideoX", SourceKind = TemplateSourceKind.GitHub, GitHubRepoUrl = "https://x" };
        Assert.False(cfg.CanDelete);
    }

    [Fact]
    public void CanDelete_BuiltInHivisionIDPhotos_False()
    {
        var cfg = new TemplateConfig { Kind = "HivisionIDPhotos", SourceKind = TemplateSourceKind.GitHub, GitHubRepoUrl = "https://x" };
        Assert.False(cfg.CanDelete);
    }

    // --- v1.0.0.x (2026-08-29): HivisionIDPhotos built-in (G13 delete 保护) ---
    // (Fooocus CanDelete_BuiltInFooocus_False 已删 — T29 2026-09-01)

    // --- v1.0.0.x (2026-09-02) T32: NotDeveloped 派生属性锁 4 个 Verified=false built-in ---

    [Fact]
    public void NotDeveloped_FalseForComfyUI_VerifiedTrue()
    {
        // ComfyUI 是 BuiltInKinds 但 Verified=true(项目方已 dev 验证)→ NotDeveloped=false
        var cfg = new TemplateConfig { Kind = "ComfyUI", Verified = true };
        Assert.False(cfg.NotDeveloped);
    }

    [Fact]
    public void NotDeveloped_FalseForForge_VerifiedTrue()
    {
        // Forge 同上
        var cfg = new TemplateConfig { Kind = "Forge", Verified = true };
        Assert.False(cfg.NotDeveloped);
    }

    [Theory]
    [InlineData("CogVideoX")]
    public void NotDeveloped_TrueForBuiltInUnverified(string kind)
    {
        // v1.0.0.x (2026-12-11): 仅剩 CogVideoX 未实测 → NotDeveloped=true。
        // OpenVoice / HivisionIDPhotos / GifAnimate / MusicVoiceSplit 已实测
        // 通过(Verified=true),不再属于此列。
        var cfg = new TemplateConfig { Kind = kind, Verified = false };
        Assert.True(cfg.NotDeveloped);
    }

    [Theory]
    [InlineData("OpenVoice")]
    [InlineData("HivisionIDPhotos")]
    [InlineData("GifAnimate")]
    [InlineData("MusicVoiceSplit")]
    public void NotDeveloped_FalseForVerifiedBuiltIn(string kind)
    {
        // 已实测通过 → 不进 NotDeveloped 徽标 / 新建环境下拉也不再过滤。
        var cfg = new TemplateConfig { Kind = kind, Verified = true };
        Assert.False(cfg.NotDeveloped);
    }

    [Fact]
    public void NotDeveloped_FalseForCustomKind_NotInBuiltInKinds()
    {
        // 用户自定义 kind(如"MyCustomA1111Like")即使 Verified=false 也不显示
        // "未开发" badge — "未开发"特指项目方未 ship,用户自定义不属于此范畴。
        var cfg = new TemplateConfig { Kind = "MyCustomA1111Like", Verified = false };
        Assert.False(cfg.NotDeveloped);
    }

    // --- v1.0.0.x: Forge 加 built-in repo URL,可走 UpdateAsync ---

    [Fact]
    public void CanUpdateSource_BuiltInForge_True()
    {
        var cfg = new TemplateConfig { Kind = "Forge", SourceKind = TemplateSourceKind.Local };
        Assert.True(cfg.CanUpdateSource);
    }

    // --- v1.0.0.x: 本地目录状态 badge (TemplateManagementView "本地目录为空") ---

    [Fact]
    public void LocalDirExists_AbsolutePathExists_True()
    {
        // v1.0.0.x hotfix:目录非空才算存在,加 .git 子目录模拟已 clone 产物
        var dir = Path.Combine(Path.GetTempPath(), "tmplcfg-test-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        try
        {
            var cfg = new TemplateConfig { LocalSourceDir = dir };
            Assert.True(cfg.LocalDirExists(null));
            Assert.True(cfg.LocalDirExists(""));   // 空 anchor → AppContext.BaseDirectory fallback
            Assert.True(cfg.LocalDirExists(@"D:\some\nonexistent\anchor"));  // absolute path 不看 anchor
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void LocalDirExists_AbsolutePathMissing_False()
    {
        var cfg = new TemplateConfig { LocalSourceDir = @"D:\definitely\not\a\real\dir-" + Path.GetRandomFileName() };
        Assert.False(cfg.LocalDirExists(null));
        Assert.False(cfg.LocalDirExists(@"D:\some\nonexistent\anchor"));
    }

    [Fact]
    public void LocalDirExists_EmptyDirectory_False()
    {
        // v1.0.0.x hotfix: 用户反馈"检查文件不能只检查目录在不在"。
        // 空目录(用户手建 / git clone 中途中断) → 算缺失,badge 显示"本地目录为空"。
        var dir = Path.Combine(Path.GetTempPath(), "tmplcfg-empty-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        try
        {
            var cfg = new TemplateConfig { LocalSourceDir = dir };
            Assert.False(cfg.LocalDirExists(null));
        }
        finally { try { Directory.Delete(dir); } catch { } }
    }

    [Fact]
    public void LocalDirExists_DirectoryWithGitSubdir_True()
    {
        // 标准 git clone 产物 → .git 子目录就足以判定就位(即使其它文件还没完全 clone,
        // 因为 .git 是 clone 第一步产物)。这是 shipped ComfyUI/Forge 等路径的典型形态。
        // v1.0.0.x: A1111 + SwarmUI 模板已下线,不再列入典型形态。
        var dir = Path.Combine(Path.GetTempPath(), "tmplcfg-git-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        try
        {
            var cfg = new TemplateConfig { LocalSourceDir = dir };
            Assert.True(cfg.LocalDirExists(null));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void LocalDirExists_DirectoryWithOneFile_True()
    {
        // 用户手动 copy / 部分下载 — 至少一个文件即判定就位
        var dir = Path.Combine(Path.GetTempPath(), "tmplcfg-onefile-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "README.md"), "fake");
        try
        {
            var cfg = new TemplateConfig { LocalSourceDir = dir };
            Assert.True(cfg.LocalDirExists(null));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void LocalDirExists_DirectoryWithOneSubdirNoGit_True()
    {
        // 子目录(非 .git)算 entry,目录非空 → 就位
        var dir = Path.Combine(Path.GetTempPath(), "tmplcfg-subdir-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "submodule"));
        try
        {
            var cfg = new TemplateConfig { LocalSourceDir = dir };
            Assert.True(cfg.LocalDirExists(null));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void LocalDirExists_RelativePath_WithAnchorThatExists_True()
    {
        var dirName = "tmplcfg-rel-" + Path.GetRandomFileName();
        var anchor = Path.Combine(Path.GetTempPath(), "tmplcfg-anchor-" + Path.GetRandomFileName());
        Directory.CreateDirectory(anchor);
        // 在 anchor 下创建子目录,LocalSourceDir 用子目录名 → resolve = anchor/dirName
        var subDir = Path.Combine(anchor, dirName);
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(Path.Combine(subDir, ".git"));   // 非空
        try
        {
            var cfg = new TemplateConfig { LocalSourceDir = dirName };
            Assert.True(cfg.LocalDirExists(anchor));
        }
        finally { try { Directory.Delete(anchor, recursive: true); } catch { } }
    }

    [Fact]
    public void LocalDirExists_RelativePath_WithMissingAnchor_False()
    {
        var cfg = new TemplateConfig { LocalSourceDir = "OpenVoice" };
        Assert.False(cfg.LocalDirExists(@"D:\this\anchor\does\not\exist-" + Path.GetRandomFileName()));
    }

    [Fact]
    public void LocalDirBadge_ExistsDirectory_ReturnsEmpty_HintStringMatches()
    {
        // v1.0.0.x hotfix:目录非空才算存在,加 .git 子目录
        var dir = Path.Combine(Path.GetTempPath(), "tmplcfg-badge-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        try
        {
            var cfg = new TemplateConfig { LocalSourceDir = dir };
            Assert.Equal("", cfg.LocalDirBadge(null));
            // v1.0.0.x #630: "本地目录为空" → "源码未下载"
            Assert.Equal("源码未下载", TemplateConfig.LocalDirBadgeHint);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void LocalDirBadge_MissingDirectory_ReturnsHint()
    {
        var cfg = new TemplateConfig { LocalSourceDir = @"D:\no\such\dir-" + Path.GetRandomFileName() };
        Assert.Equal(TemplateConfig.LocalDirBadgeHint, cfg.LocalDirBadge(null));
    }

    [Fact]
    public void LocalDirMissing_NotSerialized()
    {
        // 运行时状态 — JsonIgnore
        var cfg = new TemplateConfig
        {
            LocalSourceDir = "ComfyUI",
            LocalDirMissing = true,
        };
        var json = JsonSerializer.Serialize(cfg, JsonOptions.Default);
        Assert.DoesNotContain("local_dir_missing", json);
        var restored = JsonSerializer.Deserialize<TemplateConfig>(json, JsonOptions.Default);
        Assert.NotNull(restored);
        Assert.False(restored!.LocalDirMissing);   // 反序列化回默认 false
    }

    // --- v1.0.0.x: Meta 字典 round-trip + MetaRaw 解析 ---

    [Fact]
    public void Meta_DefaultsToEmptyDictionary()
    {
        var cfg = new TemplateConfig();
        Assert.NotNull(cfg.Meta);
        Assert.Empty(cfg.Meta);
    }

    [Fact]
    public void Meta_RoundTrip_PreservesAllEntries()
    {
        var cfg = new TemplateConfig
        {
            Name = "ComfyUI",
            Kind = "ComfyUI",
            Meta = new System.Collections.Generic.Dictionary<string, string>
            {
                ["category"] = "图像生成",
                ["description"] = "节点式 SD 工作流",
                ["author"] = "comfyanonymous",
                ["repo"] = "https://github.com/comfyanonymous/ComfyUI",
            },
        };
        var json = JsonSerializer.Serialize(cfg, JsonOptions.Default);
        Assert.Contains("\"meta\":", json);
        var restored = JsonSerializer.Deserialize<TemplateConfig>(json, JsonOptions.Default);
        Assert.NotNull(restored);
        Assert.Equal(4, restored!.Meta.Count);
        Assert.Equal("图像生成", restored.Meta["category"]);
        Assert.Equal("节点式 SD 工作流", restored.Meta["description"]);
    }

    [Fact]
    public void MetaRaw_EmptyDict_EmptyString()
    {
        var cfg = new TemplateConfig();
        Assert.Equal("", cfg.MetaRaw);
    }

    [Fact]
    public void MetaRaw_MultiEntry_NewlineJoined()
    {
        var cfg = new TemplateConfig
        {
            Meta = new System.Collections.Generic.Dictionary<string, string>
            {
                ["category"] = "图像生成",
                ["description"] = "描述",
            },
        };
        Assert.Equal("category=图像生成\ndescription=描述", cfg.MetaRaw);
    }

    [Fact]
    public void ParseMetaRaw_NormalLines_Kept()
    {
        var dict = TemplateConfig.ParseMetaRaw("category=图像生成\ndescription=some text");
        Assert.Equal(2, dict.Count);
        Assert.Equal("图像生成", dict["category"]);
        Assert.Equal("some text", dict["description"]);
    }

    [Fact]
    public void ParseMetaRaw_BlankLines_Skipped()
    {
        var dict = TemplateConfig.ParseMetaRaw("\ncategory=A\n\n  \ndescription=B\n");
        Assert.Equal(2, dict.Count);
        Assert.Equal("A", dict["category"]);
        Assert.Equal("B", dict["description"]);
    }

    [Fact]
    public void ParseMetaRaw_NoEquals_Skipped()
    {
        // 用户手抖粘进 "garbage line" / "=no key" — 不抛异常,跳过。
        var dict = TemplateConfig.ParseMetaRaw("category=A\n=orphan\nkeyonly\ndescription=B");
        Assert.Equal(2, dict.Count);
        Assert.True(dict.ContainsKey("category"));
        Assert.True(dict.ContainsKey("description"));
    }

    [Fact]
    public void ParseMetaRaw_ValueContainsEquals_TakesRestAfterFirst()
    {
        // value 里有 = 时,只切第一个 — url query / key=value=more=value 全保留。
        var dict = TemplateConfig.ParseMetaRaw("url=https://x?a=1&b=2");
        Assert.Equal("https://x?a=1&b=2", dict["url"]);
    }

    [Fact]
    public void ParseMetaRaw_RoundTripWithMetaRaw()
    {
        var cfg = new TemplateConfig
        {
            Meta = new System.Collections.Generic.Dictionary<string, string>
            {
                ["category"] = "AI 语音",
                ["notes"] = "tag1,tag2,tag3",  // value 里不含换行 — round-trip 安全
                ["url"] = "https://x?a=1&b=2",  // 含 = 也安全(只切第一个 =)
            },
        };
        var raw = cfg.MetaRaw;
        var parsed = TemplateConfig.ParseMetaRaw(raw);
        Assert.Equal(cfg.Meta.Count, parsed.Count);
        foreach (var kvp in cfg.Meta)
        {
            Assert.Equal(kvp.Value, parsed[kvp.Key]);
        }
    }

    [Fact]
    public void BackwardCompat_OldJson_NoMeta_DefaultsToEmpty()
    {
        // 老 settings.json 没有 meta 字段 → 反序列化后 Meta = 空 dict,不抛。
        const string oldJson = """{"name":"X","kind":"X","local_source_dir":"x","entry_script":"","entry_args":"","models_subdir":"models","extra_junction_targets":[],"user_extra_args":""}""";
        var c = JsonSerializer.Deserialize<TemplateConfig>(oldJson, JsonOptions.Default)!;
        Assert.NotNull(c.Meta);
        Assert.Empty(c.Meta);
    }
}

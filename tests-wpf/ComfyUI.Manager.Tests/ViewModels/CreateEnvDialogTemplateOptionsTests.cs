using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Infrastructure;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// v1.0.0.x (2026-09-02) T32:锁 <see cref="CreateEnvDialogViewModel.TemplateOptions"/>
/// 过滤 NotDeveloped built-in(用户决策 "下拉完全隐藏" — 仅显示 Verified=true built-in
/// + 用户自定义 kind)。
///
/// 跟 <see cref="CreateEnvDialogBuildTemplateConfigTests"/> 用同 BuildVm helper
/// (镜像 ctor + 注入 fake Func delegate)。BuildVm 给 6 个 built-in + 1 个用户自定义
/// 模板目录都存在(默认 <c>LocalDirExists=true</c>),断言 TemplateOptions 数量
/// + 内容。
/// </summary>
public class CreateEnvDialogTemplateOptionsTests
{
    private static Task NoOpWheel(string venvPython, CancellationToken ct) => Task.CompletedTask;

    private static string TempDbPath() =>
        Path.Combine(
            Path.GetTempPath(),
            $"comfy-mgr-t32-{System.Guid.NewGuid():N}.db");

    private (CreateEnvDialogViewModel vm, Settings settings) BuildVm(
        Dictionary<string, TemplateConfig>? templates = null,
        string projectRoot = "C:/fake-root")
    {
        File.AppendAllText(@"C:\tmp\t32_debug.log", $"--- BuildVm start templates={(templates?.Count ?? -1)} ---\n");
        // SystemTemplateLibraryDir 指向一个真实临时目录 + 给每个 template 建子目录
        // → LocalDirExists 返 true(否则 LocalSourceDir = "<Kind>" 找不到,filter 把所有
        // template 都过滤掉,TemplateOptions 永远是空)。
        var systemLib = Path.Combine(Path.GetTempPath(), $"t32-syslib-{System.Guid.NewGuid():N}");
        Directory.CreateDirectory(systemLib);
        var settings = new Settings { SystemTemplateLibraryDir = systemLib };
        if (templates != null)
        {
            foreach (var (k, t) in templates)
            {
                t.Kind = k;
                t.LocalSourceDir = k;  // 相对路径 = <Kind>,跟 default BuiltInKinds 一致
                settings.Templates[k] = t;
                var dir = Path.Combine(systemLib, k);
                Directory.CreateDirectory(dir);
                // LocalDirExists(line 198-199)对**空目录**返 false — 必须放占位文件
                // 才能让 Any() 返 true。.gitkeep 是 Git 标准惯例。
                File.WriteAllText(Path.Combine(dir, ".gitkeep"), "");
            }
        }
        // Debug
        var debugLog = $"[T32 debug] templates.Count={settings.Templates.Count}, systemLib={systemLib}\n";
        foreach (var kvp in settings.Templates)
        {
            var resolved = Path.Combine(systemLib, kvp.Value.LocalSourceDir);
            debugLog += $"  template {kvp.Key} Kind={kvp.Value.Kind} LocalSrc={kvp.Value.LocalSourceDir} Verified={kvp.Value.Verified} DirExists={Directory.Exists(resolved)} NotDeveloped={kvp.Value.NotDeveloped}\n";
        }
        File.WriteAllText(@"C:\tmp\t32_debug.log", debugLog);

        var creator = new EnvCreatorService(
            new SqliteConnectionFactory(TempDbPath()),
            new VenvCreator(), new JunctionLinker(), settings, projectRoot,
            pipInstallWheelAsync: NoOpWheel);
        var vm = new CreateEnvDialogViewModel(creator, settings, projectRoot);
        return (vm, settings);
    }

    [Fact]
    public void TemplateOptions_FiltersOutNotDevelopedBuiltIns()
    {
        // 给 6 个 built-in (2 Verified + 4 未验证) + 1 个用户自定义 — 都 LocalDirExists=true
        var (vm, settings) = BuildVm(templates: new Dictionary<string, TemplateConfig>
        {
            ["ComfyUI"]          = new TemplateConfig { Name = "ComfyUI", Verified = true },
            ["Forge"]            = new TemplateConfig { Name = "Forge", Verified = true },
            ["OpenVoice"]        = new TemplateConfig { Name = "OpenVoice", Verified = false },
            ["HunyuanVideo"]     = new TemplateConfig { Name = "HunyuanVideo", Verified = false },
            ["CogVideoX"]        = new TemplateConfig { Name = "CogVideoX", Verified = false },
            ["HivisionIDPhotos"] = new TemplateConfig { Name = "HivisionIDPhotos", Verified = false },
            ["MyCustom"]         = new TemplateConfig { Name = "MyCustom", Verified = false },
        });

        // 期望:ComfyUI + Forge + MyCustom = 3 项(2 Verified built-in + 用户自定义)
        Assert.Equal(3, vm.TemplateOptions.Count);
        var vmKinds = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var t in vm.TemplateOptions) vmKinds.Add(t.Kind);
        Assert.Contains("ComfyUI", vmKinds);
        Assert.Contains("Forge", vmKinds);
        Assert.Contains("MyCustom", vmKinds);
        Assert.DoesNotContain("OpenVoice", vmKinds);
        Assert.DoesNotContain("HunyuanVideo", vmKinds);
        Assert.DoesNotContain("CogVideoX", vmKinds);
        Assert.DoesNotContain("HivisionIDPhotos", vmKinds);
    }

    [Fact]
    public void TemplateOptions_StillIncludesCustomKind_EvenIfNotVerified()
    {
        // 用户自定义 kind 即使 Verified=false 但 Kind 不在 BuiltInKinds → 仍出现
        var (vm, _) = BuildVm(templates: new Dictionary<string, TemplateConfig>
        {
            ["MyCustomAlpha"] = new TemplateConfig { Name = "MyCustomAlpha", Verified = false },
        });

        Assert.Single(vm.TemplateOptions);
        Assert.Equal("MyCustomAlpha", vm.TemplateOptions[0].Kind);
    }
}
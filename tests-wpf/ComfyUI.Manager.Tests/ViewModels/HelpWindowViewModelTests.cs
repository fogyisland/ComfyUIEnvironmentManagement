using System;
using System.Linq;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// v1.0.0.x (2026-12-09):帮助窗口 VM 契约测试。
///
/// 帮助页是**操作手册** —— 每个功能必须讲清「怎么用」。
/// 这里锁死:
///   1. 业务域都存在且非空;
///   2. 每条功能都有标题、目的说明、至少 2 个操作步骤;
///   3. 所有 RouteKey 都属于已知的 section / window: / cmd: 前缀;
///   4. 点「前往」会以正确 key 回调。
/// </summary>
public sealed class HelpWindowViewModelTests
{
    private static readonly string[] KnownSections =
    {
        "Dashboard", "Environments", "Nodelist", "Workflows", "Models",
        "Templates", "Downloads", "LocalNodes", "BulkUpdate", "Settings", "SystemStatus",
    };

    private static readonly string[] KnownWindowRoutes = { "About", "Courses", "Group", "Donate" };

    private static readonly string[] KnownCommandRoutes =
    {
        "OpenProjectFolder", "OpenLogFolder", "OpenComfySettingsJson",
        "OpenExtraModelPathsYaml", "Spotlight",
    };

    [Fact]
    public void Categories_CoverFiveDomains_AndAreNonEmpty()
    {
        var vm = new HelpWindowViewModel();
        Assert.Equal(5, vm.Categories.Count);
        Assert.All(vm.Categories, c => Assert.NotEmpty(c.Guides));
        Assert.Equal(
            new[] { "env", "node", "res", "sys", "tools" },
            vm.Categories.Select(c => c.Key).ToArray());
    }

    [Fact]
    public void EveryGuide_HasTitlePurposeAndSteps()
    {
        var vm = new HelpWindowViewModel();
        var problems = new System.Collections.Generic.List<string>();

        foreach (var guide in vm.Categories.SelectMany(c => c.Guides))
        {
            if (string.IsNullOrWhiteSpace(guide.Title))
                problems.Add($"[{guide.GetHashCode()}] 缺标题");
            if (string.IsNullOrWhiteSpace(guide.Purpose))
                problems.Add($"{guide.Title}: 缺目的说明(这个功能解决什么问题)");
            if (guide.Steps.Count < 2)
                problems.Add($"{guide.Title}: 操作步骤少于 2 步(操作手册必须讲清怎么做)");
        }

        Assert.True(problems.Count == 0,
            "以下功能说明不完整:\n  " + string.Join("\n  ", problems));
    }

    [Fact]
    public void AllRouteKeys_AreKnown()
    {
        var vm = new HelpWindowViewModel();
        var bad = vm.Categories
            .SelectMany(c => c.Guides)
            .Where(g => g.RouteKey is not null)
            .Where(g => !IsKnownRoute(g.RouteKey!))
            .Select(g => $"{g.Title} -> {g.RouteKey}")
            .ToList();

        Assert.True(bad.Count == 0,
            "以下功能的 RouteKey 在 MainViewModel.OpenHelpTarget 里没有对应分支(点了没反应):\n  " +
            string.Join("\n  ", bad));
    }

    [Fact]
    public void OpenCommand_InvokesCallbackWithRouteKey()
    {
        string? captured = null;
        var vm = new HelpWindowViewModel(key => captured = key);

        var guide = vm.Categories
            .SelectMany(c => c.Guides)
            .First(g => g.RouteKey == "Environments");

        Assert.True(vm.OpenCommand.CanExecute(guide));
        vm.OpenCommand.Execute(guide);

        Assert.Equal("Environments", captured);
    }

    [Fact]
    public void SelectedCategory_SwitchesGuides()
    {
        var vm = new HelpWindowViewModel();
        var tools = vm.Categories.First(c => c.Key == "tools");

        vm.SelectedCategory = tools;

        Assert.Same(tools, vm.SelectedCategory);
        Assert.Same(tools.Guides, vm.SelectedGuides);
        Assert.Equal(tools.Summary, vm.SelectedSummary);
        Assert.Contains("全局搜索", vm.SelectedGuides.Select(g => g.Title));
    }

    [Fact]
    public void CoreWorkflows_AreDocumented()
    {
        // 这几个是用户最常问「怎么弄」的,必须都有操作手册。
        var vm = new HelpWindowViewModel();
        var titles = vm.Categories.SelectMany(c => c.Guides).Select(g => g.Title).ToList();

        foreach (var must in new[]
                 {
                     "创建环境", "启动 / 停止环境", "安装依赖 / 基础环境",
                     "从节点市场安装节点", "下载 / 更新模板源码", "下载模型",
                     "下载 Python 版本", "启用 MCP 服务", "全局搜索",
                 })
        {
            Assert.True(titles.Contains(must), $"缺少核心功能的操作说明: {must}");
        }
    }

    private static bool IsKnownRoute(string key)
    {
        if (KnownSections.Contains(key)) return true;
        if (key.StartsWith(HelpRouteTarget.WindowPrefix, StringComparison.Ordinal))
            return KnownWindowRoutes.Contains(key[HelpRouteTarget.WindowPrefix.Length..]);
        if (key.StartsWith(HelpRouteTarget.CommandPrefix, StringComparison.Ordinal))
            return KnownCommandRoutes.Contains(key[HelpRouteTarget.CommandPrefix.Length..]);
        return false;
    }
}

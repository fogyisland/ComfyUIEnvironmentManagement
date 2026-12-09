using System;
using System.Linq;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// v1.0.0.x (2026-12-09):帮助窗口 VM 契约测试。
///
/// 帮助页是「软件全部功能的可操作索引」—— 内容遗漏或路由键写错,
/// 用户就点不到对应功能。这里锁死:
///   1. 四个功能域都存在且非空;
///   2. 所有 RouteKey 都属于已知的 section / window: / cmd: 前缀;
///   3. 点「打开」会以正确 key 回调。
/// </summary>
public sealed class HelpWindowViewModelTests
{
    /// <summary>MainViewModel 里能处理的路由键(与 OpenHelpTarget 的 switch 保持一致)。</summary>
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
    public void Categories_CoverFourDomains_AndAreNonEmpty()
    {
        var vm = new HelpWindowViewModel();
        Assert.Equal(4, vm.Categories.Count);
        Assert.All(vm.Categories, c => Assert.NotEmpty(c.Items));
        Assert.Equal(
            new[] { "workspace", "resources", "system", "tools" },
            vm.Categories.Select(c => c.Key).ToArray());
    }

    [Fact]
    public void AllRouteKeys_AreKnown()
    {
        var vm = new HelpWindowViewModel();
        var bad = vm.Categories
            .SelectMany(c => c.Items)
            .Where(i => i.RouteKey is not null)
            .Where(i => !IsKnownRoute(i.RouteKey!))
            .Select(i => $"{i.Title} -> {i.RouteKey}")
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

        var item = vm.Categories
            .SelectMany(c => c.Items)
            .First(i => i.RouteKey == "Environments");

        Assert.True(vm.OpenCommand.CanExecute(item));
        vm.OpenCommand.Execute(item);

        Assert.Equal("Environments", captured);
    }

    [Fact]
    public void OpenCommand_HiddenForItemsWithoutRoute()
    {
        var vm = new HelpWindowViewModel();
        var noRoute = vm.Categories
            .SelectMany(c => c.Items)
            .FirstOrDefault(i => i.RouteKey is null);

        Assert.NotNull(noRoute);  // 「保存 / 加载界面环境」走菜单,无直达路由
        Assert.False(vm.OpenCommand.CanExecute(noRoute));
        Assert.False(noRoute.CanOpen);
    }

    [Fact]
    public void SelectedCategory_SwitchesItems()
    {
        var vm = new HelpWindowViewModel();
        var tools = vm.Categories.First(c => c.Key == "tools");

        vm.SelectedCategory = tools;

        Assert.Same(tools, vm.SelectedCategory);
        Assert.Same(tools.Items, vm.SelectedItems);
        Assert.Equal(tools.Summary, vm.SelectedSummary);
        Assert.Contains("关于系统", vm.SelectedItems.Select(i => i.Title));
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

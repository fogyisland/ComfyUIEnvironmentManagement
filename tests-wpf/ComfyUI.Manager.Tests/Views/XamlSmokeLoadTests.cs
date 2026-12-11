using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using ComfyUI.Manager.Views;
using ComfyUI.Manager.Views.TemplateManagement;
using Xunit;
using Xunit.Abstractions;

namespace ComfyUI.Manager.Tests.Views;

/// <summary>
/// 补齐 2026-12-03 字号 token 替换后的运行时验证缺口。
///
/// <para>那轮把 375 处 <c>FontSize="N"</c> 换成 <c>{StaticResource FontSizeX}</c>,
/// 静态校验(key 有定义 / 数值一致)+ 编译都过了,但只有部分视图有专门的 load test。
/// 剩下的视图如果 XAML 解析期 StaticResource 解析失败,只会在真正构造时抛
/// <c>XamlParseException</c> —— 静态扫描和编译都抓不到。</para>
///
/// <para>本测试在一个 STA 线程上逐个构造下列「无参构造 + 此前无 load test」的视图,
/// 并做 Measure/Arrange/UpdateLayout 强制模板实例化。每个视图独立 try/catch,
/// 一个失败不阻断其余。</para>
///
/// <para>⚠️ 只把 <see cref="XamlParseException"/> 及其内部的
/// <c>ResourceReferenceKeyNotFoundException</c> 判为失败 —— 其余异常(例如某视图
/// 构造函数里读 DataContext 触发的空引用)虽记录到输出,但不算 XAML 回归。</para>
/// </summary>
public class XamlSmokeLoadTests
{
    private readonly ITestOutputHelper _output;

    public XamlSmokeLoadTests(ITestOutputHelper output) => _output = output;

    // 无参数构造 + 此前没有专门 load test + 本轮 XAML 有改动。
    private static readonly (string Name, Func<FrameworkElement> Factory)[] Targets =
    {
        ("SpotlightSearchBox", () => new ComfyUI.Manager.Controls.SpotlightSearchBox()),
        ("AboutDialog", () => new AboutDialog()),
        ("BaseEnvProfilePickerView", () => new BaseEnvProfilePickerView()),
        ("BulkUpdateView", () => new BulkUpdateView()),
        ("ComfyUICoursesWindow", () => new ComfyUICoursesWindow()),
        ("ComfyUIGroupQrWindow", () => new ComfyUIGroupQrWindow()),
        ("DonateQrWindow", () => new DonateQrWindow()),
        ("DownloadsView", () => new DownloadsView()),
        ("ErrorBanner", () => new ErrorBanner()),
        ("LocalNodeListView", () => new LocalNodeListView()),
        ("NodeManagementView", () => new NodeManagementView()),
        ("NodelistView", () => new NodelistView()),
        ("RateLimitBanner", () => new RateLimitBanner()),
        ("StatusBar", () => new StatusBar()),
        ("SystemStatusView", () => new SystemStatusView()),
        ("EditTemplateDialog", () => new EditTemplateDialog()),
    };

    [Fact]
    public void AllChangedViews_ParseWithoutXamlException()
    {
        var xamlFailures = new List<string>();
        var otherNotes = new List<string>();
        var loaded = 0;

        var thread = new Thread(() =>
        {
            try
            {
                WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark);
            }
            catch (Exception ex)
            {
                xamlFailures.Add($"资源初始化失败: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            foreach (var (name, factory) in Targets)
            {
                try
                {
                    var element = factory();
                    element.Measure(new Size(1100, 900));
                    element.Arrange(new Rect(0, 0, 1100, 900));
                    element.UpdateLayout();
                    loaded++;
                }
                catch (Exception ex)
                {
                    var chain = DescribeChain(ex);
                    if (IsXamlFailure(ex))
                        xamlFailures.Add($"{name}: {chain}");
                    else
                        otherNotes.Add($"{name}: {chain}");
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        StaJoin.Bounded(thread, context: nameof(AllChangedViews_ParseWithoutXamlException));

        _output.WriteLine($"成功加载并布局 {loaded}/{Targets.Length} 个视图。");
        foreach (var note in otherNotes)
            _output.WriteLine($"[非 XAML 异常，已忽略] {note}");

        Assert.True(xamlFailures.Count == 0,
            $"{xamlFailures.Count} 个视图的 XAML 解析失败:\n  "
            + string.Join("\n  ", xamlFailures));
        Assert.Equal(Targets.Length, loaded);
    }

    /// <summary>
    /// XamlParseException 本身、或 InnerException 链上有 key 未找到 —— 都属于资源解析回归。
    /// </summary>
    private static bool IsXamlFailure(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is XamlParseException) return true;
            var n = e.GetType().Name;
            if (n.Contains("ResourceReferenceKeyNotFound", StringComparison.Ordinal)
                || n.Contains("KeyNotFound", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static string DescribeChain(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null && parts.Count < 4; e = e.InnerException)
            parts.Add($"{e.GetType().Name}: {e.Message}");
        return string.Join(" <- ", parts);
    }
}

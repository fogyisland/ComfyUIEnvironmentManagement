using System;
using System.IO;
using System.Threading;
using System.Windows;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

/// <summary>
/// 诊断用:不弹窗 headless 加载 EnvironmentListView,捕获 XAML 解析异常。
/// 关注操作列(v0.6.10 T4 改为双 WrapPanel 布局)与其他列。
/// 任何 Theme.xaml:141/169 Setter StaticResource 解析失败会在这里抛 XamlParseException,
/// 跟 v0.6.9.2 / v0.6.9.3 SettingsView / GearIconButtonLoadTests 同款根因。
/// </summary>
public class EnvironmentListViewLoadTests
{
    /// <summary>
    /// v1.0.0.x (2026-12-03) 修并行 flaky:WPF 的 <c>PackagePart.GetStream</c> 内部
    /// 维护一个 requested-streams List,多个 STA 线程同时 LoadComponent 时会撞上
    /// "Index was out of range"(.NET 已知问题)。测试本身无并发语义,串行化即可。
    /// </summary>
    private static readonly object StaLoadGate = new();

    [Fact]
    public void EnvironmentListView_Instantiation_DoesNotThrow()
    {
        Exception? caught = null;

        var thread = new Thread(() =>
        {
            try
            {
                lock (StaLoadGate)
                {
                    WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark);
                    var v = new EnvironmentListView();
                    // 强制 layout 让所有 template/style 评估
                    v.Measure(new Size(800, 600));
                    v.Arrange(new Rect(0, 0, 800, 600));
                    v.UpdateLayout();
                }
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        StaJoin.Bounded(thread);

        if (caught is not null)
        {
            throw new Exception(
                $"EnvironmentListView load failed: {caught.GetType().FullName}: {caught.Message}\n" +
                $"--- InnerException ---\n{caught.InnerException}\n" +
                $"--- StackTrace ---\n{caught.StackTrace}",
                caught);
        }
    }

    [Fact]
    public void EnvironmentListView_Instantiation_WithLogFile_DoesNotThrow()
    {
        // 同时写一份 stack dump 到磁盘方便复查
        var logPath = Path.Combine(
            Path.GetTempPath(),
            $"environmentlistview-load-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        Exception? caught = null;

        var thread = new Thread(() =>
        {
            try
            {
                lock (StaLoadGate)
                {
                    WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark);
                    var v = new EnvironmentListView();
                    v.Measure(new Size(800, 600));
                    v.Arrange(new Rect(0, 0, 800, 600));
                    v.UpdateLayout();
                }
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        StaJoin.Bounded(thread);

        if (caught is not null)
        {
            var msg =
                $"EnvironmentListView load FAILED at {DateTime.Now:O}\n" +
                $"Outer: {caught.GetType().FullName}: {caught.Message}\n" +
                $"Stack:\n{caught.StackTrace}\n" +
                $"--- InnerException ---\n" +
                $"{caught.InnerException?.GetType().FullName}: {caught.InnerException?.Message}\n" +
                $"Inner Stack:\n{caught.InnerException?.StackTrace}\n";
            File.WriteAllText(logPath, msg);
            throw new Exception($"EnvironmentListView load failed — see {logPath}\n{msg}", caught);
        }

        // success 也写一行方便对比
        File.WriteAllText(logPath, $"EnvironmentListView loaded OK at {DateTime.Now:O}");
    }

    /// <summary>
    /// v0.6.11+ T3:操作列从 6 列变 5 列,toggle 按钮 (Requirements/BED/ComfyUI-Manager)
    /// 共享 MaterialButton style。验 headless load 不抛 XamlParseException。
    /// </summary>
    [Fact]
    public void EnvironmentListView_FiveColumnToggleRow_DoesNotThrow()
    {
        Exception? caught = null;

        var thread = new Thread(() =>
        {
            try
            {
                WpfTestResources.EnsureLoaded(WpfTestResources.PaletteVariant.Dark);
                var v = new EnvironmentListView();
                v.Measure(new Size(800, 600));
                v.Arrange(new Rect(0, 0, 800, 600));
                v.UpdateLayout();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        StaJoin.Bounded(thread);

        if (caught is not null)
        {
            throw new Exception(
                $"EnvironmentListView 5-col toggle layout load failed: {caught.GetType().FullName}: {caught.Message}",
                caught);
        }
    }
}

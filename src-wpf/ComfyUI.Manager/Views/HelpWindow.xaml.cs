using System;
using System.Windows;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Views;

/// <summary>
/// 「帮助 · 功能总览」窗口 —— v1.0.0.x (2026-12-09)。
/// 左侧功能域导航,右侧功能卡片(覆盖软件全部能力),支持一键跳转到对应页面/窗口/命令。
/// </summary>
public partial class HelpWindow : Window
{
    public HelpWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 弹非模态帮助窗口。<paramref name="openTarget"/> 由 MainViewModel 提供,
    /// 收到 routeKey 后执行跳转(主页面切 section / 打开独立窗口 / 执行菜单命令)。
    /// </summary>
    public static void Show(Window owner, Action<string>? openTarget)
    {
        var vm = new HelpWindowViewModel(openTarget);
        var dlg = new HelpWindow
        {
            Owner = owner,
            DataContext = vm,
        };
        vm.RequestClose += (_, _) => dlg.Close();
        dlg.Show();
        // 居中到屏幕可用区(不跟随 Owner,避免窗口超出屏幕被裁边)
        if (dlg.ActualWidth > 0 && dlg.ActualHeight > 0)
        {
            dlg.Left = Math.Max(0, (SystemParameters.WorkArea.Width - dlg.ActualWidth) / 2);
            dlg.Top = Math.Max(0, (SystemParameters.WorkArea.Height - dlg.ActualHeight) / 2);
        }
        dlg.Activate();
    }
}
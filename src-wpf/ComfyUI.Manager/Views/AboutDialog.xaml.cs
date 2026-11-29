using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Views;

public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 弹非模态 "关于系统" 对话框 — v1.0.0 拆分:只剩系统级信息。
    /// Owner 通常 <c>Application.Current.MainWindow</c>(用于位置关联 + WindowStartupLocation=CenterOwner)。
    /// 二维码 / 课程改独立窗口,见 <see cref="DonateQrWindow"/> / <see cref="ComfyUIGroupQrWindow"/> /
    /// <see cref="ComfyUICoursesWindow"/> — 这几个由主菜单顶级 dropdown 各自触发,不再从此对话框跳。
    ///
    /// projectRoot 参数保留以兼容旧 Show 调用位 — 当前 ctor 已不再读它。
    /// </summary>
    public static void Show(Window owner, string projectRoot)
    {
        _ = projectRoot;   // v1.0.0:VM 不再需要 projectRoot,显式丢弃保持 API 兼容。
        var vm = new AboutDialogViewModel(projectRoot);
        var dlg = new AboutDialog
        {
            Owner = owner,
            DataContext = vm,
        };
        vm.RequestClose += (_, _) => dlg.Close();
        dlg.Show();  // 非模态:不阻塞主窗口
    }

    /// <summary>Hyperlink 点击 → 用默认浏览器/邮件客户端开 URL(http/https/mailto)。</summary>
    private void OnHyperlinkRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        // v1.0.0.x (2026-11-05):新增「作者」行的 mailto: 链接也走这里 —
        // UseShellExecute=true 会按 URI scheme 分发(http→浏览器, mailto→邮件客户端)。
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // 无默认浏览器 / 无邮件客户端 / 组策略拦截 → Win32Exception。这里不能让它冒泡:
            // 未捕获异常会直接把 WPF 进程带崩,而「打不开链接」只是可忽略的小故障。
            MessageBox.Show(
                $"无法打开链接:{e.Uri.AbsoluteUri}\n\n{ex.Message}",
                "打开链接失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}

using System.Windows.Controls;
using System.Windows.Input;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Views;

/// <summary>v1.0.0 T52:模型下载菜单 View。绑 <see cref="DownloadsViewModel"/>。
/// Task 11:重写为 TabControl + 3 状态(当前下载/已完成/失败)+ 顶部 import zone。</summary>
public partial class DownloadsView : UserControl
{
    public DownloadsView()
    {
        InitializeComponent();
    }

    private void OnResetClicked(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is DownloadsViewModel vm) vm.ResetImportCommand.Execute(null);
    }
}

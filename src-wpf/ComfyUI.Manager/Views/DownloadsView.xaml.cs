using System.Windows.Controls;

namespace ComfyUI.Manager.Views;

/// <summary>v1.0.0 T52:模型下载菜单 View。绑 <see cref="ViewModels.DownloadsViewModel"/>。
/// Task 4 只搭壳 (空 Grid + DataContext binding);Task 5 加 3 状态 UI。</summary>
public partial class DownloadsView : UserControl
{
    public DownloadsView()
    {
        InitializeComponent();
    }
}

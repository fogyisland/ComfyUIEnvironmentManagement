using System.Windows.Controls;
using System.Windows.Input;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views.LocalModels;

namespace ComfyUI.Manager.Views;

public sealed partial class LocalModelsView : UserControl
{
    public LocalModelsView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => _vm = e.NewValue as LocalModelsViewModel;
    }

    /// <summary>
    /// v1.0.0 T2:kind chip radio button click handler — RadioButton.Checked 是用户点击触发的源,
    /// 把 sender.Tag (KindChip) 写回 VM.ActiveChip。XAML 的 IsChecked OneWay binding 把 VM 状态
    /// 反射回 RadioButton(选中态高亮),但用户输入走这里 → setter 触发 ApplyFilter。
    /// </summary>
    private void KindChip_Checked(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is KindChip chip && DataContext is LocalModelsViewModel vm)
        {
            vm.ActiveChip = chip;
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-17) T47:T6 ViewMode segmented button click handler — 把 sender.Tag (ViewMode)
    /// 写回 VM.ActiveViewMode。XAML 走 OneWay IsChecked + Checked event pattern(同 KindChip precedent):
    /// VM → RadioButton.IsChecked 用 EnumEqualsConverter OneWay 反射选中态高亮,
    /// RadioButton.Checked → 这里改 VM(ConvertBack 走 Binding.DoNothing)。
    /// 这样不需要在 ConvertBack 拿 RadioButton.Tag 强制转回 enum — RadioButton 的 Tag 早绑
    /// 在 XAML (Tag="{x:Static views:ViewMode.Cards}" 等),handler 拿 sender.Tag cast 即可。
    /// </summary>
    private void ViewModeRadio_Checked(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is ViewMode mode && DataContext is LocalModelsViewModel vm)
        {
            vm.ActiveViewMode = mode;
        }
    }

    // ===== v1.0.0.x #590:Console 面板抽取到 Controls/ConsolePanel.xaml =====
    // auto-scroll + hook/unhook 都在 UserControl 内部,View 只剩 close handler。

    private LocalModelsViewModel? _vm;

    /// <summary>v1.0.0.x (2026-09-17) T46:toolbar 搜索框 ✕ 按钮点击 — 清空 SearchText + 重聚焦。
    /// 直接设 VM.SearchText="" 触发 PropertyChanged → binding 写回 SearchBox.Text;
    /// Focus 让用户连续输入不必再点一次输入框。MouseButtonEventArgs 因为 XAML 用 MouseLeftButtonUp。</summary>
    private void OnClearSearchClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is LocalModelsViewModel vm)
        {
            vm.SearchText = "";
        }
        SearchBox.Focus();
    }

    /// <summary>Console ✕ → 清空日志 + 设 _userHiddenConsole 让 panel 收起。
    /// 下次 Reload 会复位 _userHiddenConsole → panel 自动重新打开。</summary>
    private void OnConsoleCloseRequested(object? sender, System.EventArgs e)
    {
        _vm?.ClearConsoleLog();
    }

    // ===== v1.0.0.x (2026-09-17) T48:删 4 个 stale handler — 引用 T48 删除的类型 / 属性 =====
    /// <summary>之前引用 <c>LocalModelCard.LocalPathOverride</c>(POCO 已删)、
    /// <c>EditLocalPathDialog(ViewModel)</c>(文件已删)、
    /// <c>LocalModelsViewModel.SetOverridePath/GetDefaultFullPath/SelectedCard</c>(VM 已删)。
    /// XAML 里点 toolbar 「🔎 CivitAI 查询」/每卡「📋 复制」「📁 编辑」「卡片 click 选中」
    /// 的 wired 控件是 Task 8(XAML)清理 — 本 task 只清 code-behind 编译错误。
    /// T48 留下的功能范围只有 toolbar「🔄 刷新」+ ContextMenu「📂 打开所在文件夹 / 📋 复制完整路径」
    /// (走 ContextMenu 通用 <c>CommandParameter</c> binding → OpenFolderCommand / CopyFullPathCommand,
    /// 见 Theme.xaml 全局 ContextMenu 资源)。</summary>
}
using System;
using System.Windows;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;

namespace ComfyUI.Manager.Views;

/// <summary>
/// v1.0.0 T51 task 4:模型市场 → 下载到 Models 入口弹窗。code-behind 只承担 2 件事:
/// <list type="bullet">
///   <item>订阅 <see cref="DownloadToModelsDialogViewModel.Closed"/> → 设 <see cref="Window.DialogResult"/> + <see cref="Window.Close"/>;</item>
///   <item><see cref="OnKindRadioClicked"/> 处理 Kind RadioButton Click(Ruling 8 + Ruling 10):
///       <c>Tag={Binding}</c> 存 wrapper,handler 拿 wrapper 设 vm.SelectedKindOption —
///       不用 <c>EnumEqualsConverter</c> 因为它的 <c>ConverterParameter</c> 要求 literal string
///       而且 <c>ConvertBack</c> 返 <c>Binding.DoNothing</c>。视觉选中态走 XAML Style 的
///       <c>MultiBinding + EnumEqualsMultiConverter</c> DataTrigger。</item>
/// </list>
/// </summary>
public partial class DownloadToModelsDialog : Window
{
    public DownloadToModelsDialog(DownloadToModelsDialogViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Closed += () =>
        {
            DialogResult = true;
            Close();
        };
    }

    /// <summary>
    /// Ruling 10:Kind RadioButton Click 入口。从 <c>Tag</c> 拿 wrapper
    /// <see cref="ModelKindOption"/>(不是 enum)写 vm,触发 FinalPathPreview 重算 + INPC。
    /// Click 而非 Checked 是因为 Checked 在 WPF 内部 RadioButton.GroupName 切换时也会
    /// 触发(旧选项 unset + 新选项 set 两次),用 Click 一次就够了。
    /// </summary>
    private void OnKindRadioClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is DownloadToModelsDialogViewModel vm
            && sender is FrameworkElement fe
            && fe.Tag is ModelKindOption opt)
        {
            vm.SelectedKindOption = opt;
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-09-19) T52 v2:Mode RadioButton Click 入口。从 <c>Tag</c> 拿字符串
    /// ("Enqueue"/"Download")转 enum 写 vm.SelectedMode(跟 Ruling 10 同样道理 —
    /// <c>EnumEqualsConverter.ConvertBack</c> 返 <c>Binding.DoNothing</c>,所以必须
    /// Click handler 写 vm,而不能靠 IsChecked binding)。
    /// </summary>
    private void OnModeRadioClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is DownloadToModelsDialogViewModel vm
            && sender is FrameworkElement fe
            && fe.Tag is string modeStr
            && Enum.TryParse<DownloadToModelsDialogViewModel.DownloadMode>(modeStr, out var mode))
        {
            vm.SelectedMode = mode;
        }
    }
}
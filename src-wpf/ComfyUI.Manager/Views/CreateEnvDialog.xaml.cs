using System.Windows;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Microsoft.Win32;

namespace ComfyUI.Manager.Views;

public partial class CreateEnvDialog : Window
{
    public Models.Environment? Result { get; private set; }

    public CreateEnvDialog(CreateEnvDialogViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Closed += result =>
        {
            Result = result;
            DialogResult = result is not null;
            Close();
        };
    }

    public static Models.Environment? Show(
        EnvCreatorService creator,
        Models.Settings settings,
        string projectRoot,
        string? recentBasePythonPath,
        IEnvironmentRepository envRepo)
    {
        var vm = new CreateEnvDialogViewModel(creator, settings, projectRoot, recentBasePythonPath, envRepo: envRepo);
        var dlg = new CreateEnvDialog(vm) { Owner = Application.Current.MainWindow };
        dlg.ShowDialog();
        return dlg.Result;
    }

    private void BrowsePython(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 Python 解释器",
            Filter = "python.exe|python.exe;python3.exe|所有文件|*.*",
        };
        if (dlg.ShowDialog() == true &&
            DataContext is CreateEnvDialogViewModel vm)
        {
            vm.PythonExe = dlg.FileName;
        }
    }

    // v1.0.0.x (2026-11-05):模板源改为随「模板」下拉自动填充的只读展示 ——
    // 用户要求「模板源是从模板管理界面中选择模板,不是目录选择」,移除 BrowseComfyui
    // 目录浏览入口;模板源的权威来源是模板管理界面注册的 TemplateConfig.LocalSourceDir。
}

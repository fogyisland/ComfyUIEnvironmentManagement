using System;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

/// <summary>
/// v1.0.0 T51 task 4:STA-thread headless load test,验证 <see cref="DownloadToModelsDialog"/>
/// XAML 解析成功、converters 资源到位(<c>BoolToVisibility</c> / <c>InverseBoolToVisibility</c> /
/// <c>NullToVisibility</c> / <c>EnumEqualsMultiConverter</c> + brushes + <c>MaterialButton</c>)、
/// <see cref="DownloadToModelsDialogViewModel"/> 注入 + 整个 Kind RadioButton group wiring 通。
///
/// <para>
/// 镜像 <see cref="EnvPickerDialogLoadTests"/> 模式 + <see cref="CatalogEntryPickerDialogLoadTests"/>
/// 经验 —— Ruling 8 把 RadioButton binding 改成 tag 绑定 + Click handler(避免 brief 里
/// <c>EnumEqualsConverter.ConverterParameter={Binding Kind}</c> 的 "Binding not string" 陷阱)。
/// 测试只需要 ctor 不抛 + XAML parse 干净;不调 Show() 因为 Dialog 已经有
/// <c>WindowStartupLocation=CenterOwner</c> + Owner 配 MainWindow 的路径,headless
/// <c>Measure/Arrange</c> 时 Owner 缺失会触发额外 ArgumentException 干扰测试。
/// </para>
/// </summary>
public class DownloadToModelsDialogLoadTests
{
    [Fact]
    public void Constructor_LoadsXamlSuccessfully()
    {
        StaFact.RunOnSTA(() =>
        {
            var entry = new ModelEntry
            {
                Source = ModelSourceKind.CivitAi,
                SourceId = "12345678",
                SourceUrl = "https://civitai.com/models/12345",
                Title = "Test Model",
                Kind = ModelKind.Checkpoint,
            };
            var version = new ModelVersionEntry
            {
                SourceVersionId = "99999",
                Name = "v1",
                Parent = entry,
                PrimaryDownloadUrl = "https://example.invalid/x.safetensors",
            };

            // 用一个 throw 工厂即可 —— STA load test 不触发 StartDownloadCommand,
            // 但 VM ctor 会跑 UpdateFinalPathPreview(),确保 SelectedKindOption 初始选中
            // 走通、FinalPathPreview 算出来。
            var vm = new DownloadToModelsDialogViewModel(
                entry,
                version,
                modelsDirectory: System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "t51-load"),
                downloaderFactory: () => throw new InvalidOperationException("no download"));

            var dlg = new DownloadToModelsDialog(vm);
            Assert.NotNull(dlg);

            // Ruling 8 fix verification:KindOptions[0] (Checkpoint) 应该被 VM 选成
            // SelectedKindOption 因为 entry.Kind = Checkpoint;这个初始选择是 Kind
            // RadioButton group 显示「哪个 chip 高亮」的前置条件。
            Assert.Equal(ModelKind.Checkpoint, vm.SelectedKindOption.Kind);
        });
    }
}
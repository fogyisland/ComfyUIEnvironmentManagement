using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

public class DownloadToModelsDialogViewModelTests : IDisposable
{
    private readonly string _modelsDir;

    public DownloadToModelsDialogViewModelTests()
    {
        _modelsDir = Path.Combine(Path.GetTempPath(), "t51-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_modelsDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_modelsDir, recursive: true); } catch { }
    }

    private static (ModelEntry entry, ModelVersionEntry version) MakeModel(ModelKind kind = ModelKind.Checkpoint)
    {
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345678",
            SourceUrl = "https://civitai.com/models/12345",
            Title = "Test Model",
            Kind = kind,
            NsfwKind = ModelNsfwKind.SFW,
        };
        var version = new ModelVersionEntry
        {
            SourceVersionId = "99999",
            Name = "v1",
            Parent = entry,
            PrimaryDownloadUrl = "https://example.invalid/x.safetensors",
            SizeBytes = 1024,
            Files = new List<ModelFile>
            {
                new() { Name = "m.safetensors", SizeBytes = 1024, IsPrimary = true, DownloadUrl = "https://example.invalid/x.safetensors" },
            }.AsReadOnly(),
        };
        return (entry, version);
    }

    private DownloadToModelsDialogViewModel BuildVm(
        ModelEntry entry, ModelVersionEntry version,
        Func<ModelDownloader> downloaderFactory)
    {
        return new DownloadToModelsDialogViewModel(
            entry, version, _modelsDir,
            downloaderFactory: downloaderFactory,
            civitaiToken: "");
    }

    // v1.0.0.x (2026-09-22) T52 v5 task 2:Subfolder/CustomFileName 测试用的
    // helper — BuildVm 的极简封装(用 throwing factory,不需要真的 downloader)。
    private DownloadToModelsDialogViewModel CreateDialogVm(
        ModelEntry entry, ModelVersionEntry version)
        => BuildVm(entry, version, () => throw new InvalidOperationException("no download"));

    // T52 v5 task 2:test fixtures — 不同 Kind / 不同 Title+VersionName。
    private static (ModelEntry entry, ModelVersionEntry version) ModelWithKindCheckpoint()
    {
        var (e, v) = MakeModel(ModelKind.Checkpoint);
        return (e, v);
    }
    private static (ModelEntry entry, ModelVersionEntry version) ModelWithKindLora()
    {
        var (e, v) = MakeModel(ModelKind.LORA);
        return (e, v);
    }
    private static (ModelEntry entry, ModelVersionEntry version) ModelWithTitleFoo_VerBar()
    {
        // Title/Name 是 init-only — 用新的 model entry + version,直接 overwrite Init dict-style
        var entry = new ModelEntry
        {
            Source = ModelSourceKind.CivitAi,
            SourceId = "12345678",
            SourceUrl = "https://civitai.com/models/12345",
            Title = "Foo",
            Kind = ModelKind.Checkpoint,
            NsfwKind = ModelNsfwKind.SFW,
        };
        var version = new ModelVersionEntry
        {
            SourceVersionId = "99999",
            Name = "Bar",
            Parent = entry,
            PrimaryDownloadUrl = "https://example.invalid/x.safetensors",
            SizeBytes = 1024,
            Files = new List<ModelFile>
            {
                new() { Name = "m.safetensors", SizeBytes = 1024, IsPrimary = true, DownloadUrl = "https://example.invalid/x.safetensors" },
            }.AsReadOnly(),
        };
        return (entry, version);
    }

    /// <summary>真 downloader + URL invalid — 让真实网络失败自然走回 ModelDownloadResult.Success=false。
    /// 50ms HttpClient timeout 防 CI 慢。</summary>
    private static Func<ModelDownloader> FailingFactory()
    {
        return () =>
        {
            var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(50) };
            return new ModelDownloader(http, logger: null, civitaiToken: "");
        };
    }

    [Fact]
    public void Ctor_DefaultKind_IsEntryKind()
    {
        var (entry, version) = MakeModel(ModelKind.LORA);
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException("no download"));
        Assert.Equal(ModelKind.LORA, vm.SelectedKindOption.Kind);
    }

    [Fact]
    public void Ctor_TargetDirectory_ComesFromSettings()
    {
        var (entry, version) = MakeModel();
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException());
        Assert.Equal(_modelsDir, vm.TargetDirectory);
    }

    [Fact]
    public void Ctor_FinalPathPreview_ReflectsSelectedKind()
    {
        var (entry, version) = MakeModel(ModelKind.Checkpoint);
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException());
        Assert.Contains("checkpoints", vm.FinalPathPreview);
    }

    [Fact]
    public void SelectedKindOption_Change_UpdatesFinalPathPreview()
    {
        var (entry, version) = MakeModel(ModelKind.Checkpoint);
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException());
        // 切到 LORA option
        vm.SelectedKindOption = vm.KindOptions.First(o => o.Kind == ModelKind.LORA);
        Assert.Contains("loras", vm.FinalPathPreview);
    }

    [Fact]
    public async Task StartDownload_Failure_SetsErrorMessage()
    {
        var (entry, version) = MakeModel();
        var vm = BuildVm(entry, version, FailingFactory());
        await vm.StartDownloadAsync();
        Assert.False(vm.IsCompleted);
        Assert.NotNull(vm.ErrorMessage);
        Assert.False(vm.IsDownloading);
    }

    // v1.0.0.x (2026-09-19) T52 v2 task 8:SelectedMode 默认 Enqueue(T52 v2 UX 决策)。
    [Fact]
    public void SelectedMode_DefaultsToEnqueue()
    {
        var (entry, version) = MakeModel();
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException("no download"));
        Assert.Equal(DownloadToModelsDialogViewModel.DownloadMode.Enqueue, vm.SelectedMode);
    }

    // v1.0.0.x (2026-09-19) T52 v2 task 8:Enqueue 模式 ConfirmCommand 不启动下载。
    [Fact]
    public void ConfirmCommand_WithEnqueueMode_DoesNotStartDownload()
    {
        var (entry, version) = MakeModel();
        var vm = BuildVm(entry, version, () => throw new InvalidOperationException("no download"));
        vm.SelectedMode = DownloadToModelsDialogViewModel.DownloadMode.Enqueue;
        vm.ConfirmCommand.Execute(null);
        Assert.False(vm.IsDownloading);
        Assert.Null(vm.ErrorMessage);
    }

    // v1.0.0.x (2026-09-22) T52 v5 task 2:Subfolder / CustomFileName UX 字段。
    [Fact]
    public void OtherKind_InKindOptions_IsSelectable()
    {
        var options = ModelKindOption.BuildAll();
        Assert.Contains(options, k => k.DisplayName == "Other" && k.Kind == ModelKind.Unknown);
    }

    [Fact]
    public void Subfolder_DefaultsToSelectedKindSubfolder()
    {
        var (entry, version) = ModelWithKindCheckpoint();
        var vm = CreateDialogVm(entry, version);
        Assert.Equal("checkpoints", vm.Subfolder);  // Checkpoint 默认 subfolder
    }

    [Fact]
    public void CustomFileName_DefaultsToTitleVersionName()
    {
        var (entry, version) = ModelWithTitleFoo_VerBar();
        var vm = CreateDialogVm(entry, version);
        Assert.Equal("Foo-Bar.safetensors", vm.CustomFileName);
    }

    [Fact]
    public void Subfolder_KindSwitch_ResetsToNewKindSubfolder()
    {
        var (entry, version) = ModelWithKindCheckpoint();
        var vm = CreateDialogVm(entry, version);
        // vm.SelectedKindOption = lora option
        vm.SelectedKindOption = ModelKindOption.BuildAll().First(k => k.Kind == ModelKind.LORA);
        Assert.Equal("loras", vm.Subfolder);
    }

    [Fact]
    public void Subfolder_UserEdited_KindSwitchDoesNotOverwrite()
    {
        var (entry, version) = ModelWithKindCheckpoint();
        var vm = CreateDialogVm(entry, version);
        vm.Subfolder = "my-custom";
        // Kind 切换
        vm.SelectedKindOption = ModelKindOption.BuildAll().First(k => k.Kind == ModelKind.LORA);
        Assert.Equal("my-custom", vm.Subfolder);  // 用户改过 → 不重置
    }

    [Fact]
    public void FinalPathPreview_UsesModelsPathHelper_Template()
    {
        var (entry, version) = ModelWithKindLora();
        var vm = CreateDialogVm(entry, version);
        var expected = ModelsPathHelper.BuildTargetPath(
            vm.TargetDirectory, vm.Subfolder, vm.CustomFileName);
        Assert.Equal(expected, vm.FinalPathPreview);
    }
}

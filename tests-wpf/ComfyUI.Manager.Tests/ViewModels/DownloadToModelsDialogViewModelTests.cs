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
}

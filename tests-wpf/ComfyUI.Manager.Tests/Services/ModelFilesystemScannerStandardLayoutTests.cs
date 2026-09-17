using System;
using System.IO;
using System.Linq;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>v1.0.0.x (2026-09-17) T48:rewrite standard layout tests to new <c>Scan()</c> API.
/// 覆盖 ModelFilesystemScanner 对 3-level (<c><kind>/<model>/<file>.ext</c>) +
/// Diffusers (<c>model_index.json</c> subdir) + flat (<c><kind>/<file>.ext</c>) 三种 layout
/// 的识别能力。meta.json 三层布局整链已被 T48 task 1 删除,不再覆盖。</summary>
public class ModelFilesystemScannerStandardLayoutTests : IDisposable
{
    private readonly string _tmp;

    public ModelFilesystemScannerStandardLayoutTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), "ComfyUIMgrModelsStd_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tmp)) Directory.Delete(_tmp, recursive: true);
    }

    // -------- 3-level layout: <kind>/<model>/<file>.ext (per-file per T7) --------

    [Fact]
    public void Scan_3LevelLayout_OneCardPerFile()
    {
        // <checkpoints>/<modela>/<file>.safetensors, b, c → 3 records (T7: 每文件 = 1 卡)
        CreateModelFile("checkpoints", "modela", "modela.safetensors");
        CreateModelFile("checkpoints", "modelb", "modelb.ckpt");
        CreateModelFile("checkpoints", "modelc", "modelc.safetensors");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(3, result.Count);
        Assert.All(result, r =>
        {
            Assert.Equal("Local", r.Source);
            Assert.Equal(ModelKind.Checkpoint, r.Kind);
            Assert.Equal("checkpoints", r.SubfolderName);
        });
        Assert.Contains(result, r => r.Title == "Modela");
        Assert.Contains(result, r => r.Title == "Modelb");
        Assert.Contains(result, r => r.Title == "Modelc");
        Assert.All(result, r => Assert.StartsWith("local:checkpoints/", r.SourceId));
    }

    [Fact]
    public void Scan_MultipleFilesInOneModelDir_OneCardPerFile()
    {
        // T7: 1 个 model dir 含多个 model 文件 → 每个文件 = 1 card,Title = 各自文件名
        var modelDir = Path.Combine(_tmp, "Lora", "animefullfinalpruned");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "animefullfinalpruned.safetensors"), "fake1");
        File.WriteAllText(Path.Combine(modelDir, "animefullfinalpruned_v2.safetensors"), "fake2");
        File.WriteAllText(Path.Combine(modelDir, "extra_weights.pt"), "fake3");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(3, result.Count);
        Assert.All(result, r =>
        {
            Assert.Equal("Local", r.Source);
            Assert.Equal(ModelKind.LORA, r.Kind);
            Assert.Equal("Lora", r.SubfolderName);
        });
        Assert.Contains(result, r => r.Title == "Animefullfinalpruned");
        Assert.Contains(result, r => r.Title == "Animefullfinalpruned V2");
        Assert.Contains(result, r => r.Title == "Extra Weights");
        Assert.Contains(result, r => r.SourceId == "local:lora/animefullfinalpruned");
        Assert.Contains(result, r => r.SourceId == "local:lora/animefullfinalpruned_v2");
        Assert.Contains(result, r => r.SourceId == "local:lora/extra_weights");
    }

    [Fact]
    public void Scan_3LevelLayout_InfersKindCaseInsensitively()
    {
        // PascalCase / lowercase / camelCase 全部命中 KindAliases (T7: SubfolderName = kindName)
        CreateModelFile("CheckPoint", "m1", "m1.safetensors");
        CreateModelFile("Lora", "m2", "m2.safetensors");
        CreateModelFile("VAE", "m3", "m3.safetensors");
        CreateModelFile("controlnet", "m4", "m4.safetensors");
        CreateModelFile("loras", "m5", "m5.safetensors");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(5, result.Count);
        Assert.Equal(ModelKind.Checkpoint, result.Single(r => r.SubfolderName == "CheckPoint").Kind);
        Assert.Equal(ModelKind.LORA,       result.Single(r => r.SubfolderName == "Lora").Kind);
        Assert.Equal(ModelKind.VAE,        result.Single(r => r.SubfolderName == "VAE").Kind);
        Assert.Equal(ModelKind.Controlnet, result.Single(r => r.SubfolderName == "controlnet").Kind);
        Assert.Equal(ModelKind.LORA,       result.Single(r => r.SubfolderName == "loras").Kind);
    }

    [Fact]
    public void Scan_3LevelLayout_DownloadedAtIsFileMtime()
    {
        // T7: 每个文件 = 1 record,DownloadedAt = 该文件自己的 mtime
        var modelDir = Path.Combine(_tmp, "checkpoints", "multi");
        Directory.CreateDirectory(modelDir);
        var oldFile = Path.Combine(modelDir, "old.safetensors");
        var newFile = Path.Combine(modelDir, "new.safetensors");
        File.WriteAllText(oldFile, "old");
        File.WriteAllText(newFile, "new");
        var oldStamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);
        var newStamp = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTime(oldFile, oldStamp);
        File.SetLastWriteTime(newFile, newStamp);

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(2, result.Count);
        // NTFS 不保证 round-trip Kind 一致,只断言 value ticks 相等
        Assert.Equal(oldStamp.Ticks, result.Single(r => r.Title == "Old").DownloadedAt.Ticks);
        Assert.Equal(newStamp.Ticks, result.Single(r => r.Title == "New").DownloadedAt.Ticks);
    }

    [Fact]
    public void Scan_3LevelLayout_TitlePrettyPrinted()
    {
        // PrettyPrint = Replace('-', ' ').Replace('_', ' ').ToLowerInvariant().ToTitleCase()
        CreateModelFile("checkpoints", "animateLight_v1Final", "animateLight_v1Final.safetensors");
        CreateModelFile("checkpoints", "my-cool-model", "my-cool-model.safetensors");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, r => r.Title == "Animatelight V1final");
        Assert.Contains(result, r => r.Title == "My Cool Model");
    }

    [Fact]
    public void Scan_MixedLayout_FlatAnd3LevelInSameKind_NoDuplicates()
    {
        // <Lora>/<sub1>/x.safetensors (3-level) + <Lora>/y.safetensors (flat) → 各 1 record,T7: SourceId 用 filename
        CreateModelFile("Lora", "sub1", "x.safetensors");
        CreateFlatFile("Lora", "y.safetensors");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(2, result.Count);
        var threeLevel = result.Single(r => r.Title == "X");
        var flat = result.Single(r => r.Title == "Y");
        Assert.Equal("local:lora/x", threeLevel.SourceId);
        Assert.Equal("local:lora/y", flat.SourceId);
        Assert.NotEqual(threeLevel.SourceId, flat.SourceId);
        Assert.Equal(ModelKind.LORA, threeLevel.Kind);
        Assert.Equal(ModelKind.LORA, flat.Kind);
        Assert.Equal("Local", threeLevel.Source);
        Assert.Equal("Local", flat.Source);
    }

    [Fact]
    public void Scan_MixedLayout_FlatAnd3LevelSameSourceId_BothReturned()
    {
        // 同文件 <Lora>/foo.safetensors (flat) + <Lora>/someModel/foo.safetensors (3-level, 不同 mtime)
        //   → Scan() 返回 2 records 都 SourceId="local:lora/foo"
        //   → GroupToCards 在 VM 端 dedup 成 1 card(取最新 DownloadedAt),Scan 层直接 2 条
        CreateFlatFile("Lora", "foo.safetensors");
        CreateModelFile("Lora", "someModel", "foo.safetensors");

        var flatStamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);
        var threeStamp = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTime(Path.Combine(_tmp, "Lora", "foo.safetensors"), flatStamp);
        File.SetLastWriteTime(Path.Combine(_tmp, "Lora", "someModel", "foo.safetensors"), threeStamp);

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        // Scan() 返回 2 条 SourceId 相同的 records(VM GroupToCards 端去重 → 1 card)
        Assert.Equal(2, result.Count);
        Assert.All(result, r => Assert.Equal("local:lora/foo", r.SourceId));
        Assert.All(result, r => Assert.Equal("Foo", r.Title));
        Assert.All(result, r => Assert.Equal("Local", r.Source));
        Assert.All(result, r => Assert.Equal(ModelKind.LORA, r.Kind));
        // mtime 各自保留:flat stamp 在直接子文件上,3-level stamp 在子目录文件上
        Assert.Equal(flatStamp.Ticks, result.Single(r => r.FullPath == Path.Combine(_tmp, "Lora", "foo.safetensors")).DownloadedAt.Ticks);
        Assert.Equal(threeStamp.Ticks, result.Single(r => r.FullPath == Path.Combine(_tmp, "Lora", "someModel", "foo.safetensors")).DownloadedAt.Ticks);
    }

    // -------- Flat layout: <kind>/<file>.ext --------

    [Fact]
    public void Scan_FlatLayout_ReturnsOneRecordPerFile()
    {
        // <Lora>/<file1>.safetensors, <file2>.safetensors, <file3>.safetensors → 3 records
        CreateFlatFile("Lora", "animatelcm_sd15.safetensors");
        CreateFlatFile("Lora", "anime_slider_v2.safetensors");
        CreateFlatFile("Lora", "detail_tweaker.safetensors");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(3, result.Count);
        Assert.All(result, r =>
        {
            Assert.Equal("Local", r.Source);
            Assert.Equal(ModelKind.LORA, r.Kind);
            Assert.Equal("Lora", r.SubfolderName);
        });
        Assert.Contains(result, r => r.SourceId == "local:lora/animatelcm_sd15");
        Assert.Contains(result, r => r.SourceId == "local:lora/anime_slider_v2");
        Assert.Contains(result, r => r.SourceId == "local:lora/detail_tweaker");
    }

    [Fact]
    public void Scan_FlatLayout_DownloadedAtIsFileMtime()
    {
        // 2 文件不同 mtime,各取自己的 mtime
        CreateFlatFile("VAE", "ae.safetensors");
        CreateFlatFile("VAE", "animevae.pt");
        var oldStamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);
        var newStamp = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTime(Path.Combine(_tmp, "VAE", "ae.safetensors"), oldStamp);
        File.SetLastWriteTime(Path.Combine(_tmp, "VAE", "animevae.pt"), newStamp);

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(2, result.Count);
        Assert.Equal(oldStamp.Ticks, result.Single(r => r.SubfolderName == "VAE" && r.Title == "Ae").DownloadedAt.Ticks);
        Assert.Equal(newStamp.Ticks, result.Single(r => r.SubfolderName == "VAE" && r.Title == "Animevae").DownloadedAt.Ticks);
    }

    private void CreateModelFile(string kind, string modelName, string fileName)
    {
        var modelDir = Path.Combine(_tmp, kind, modelName);
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, fileName), "fake");
    }

    private void CreateFlatFile(string kind, string fileName)
    {
        var kindDir = Path.Combine(_tmp, kind);
        Directory.CreateDirectory(kindDir);
        File.WriteAllText(Path.Combine(kindDir, fileName), "fake");
    }

    // -------- Preview image sibling scan tests (T10 / spec §12.2) --------

    [Fact]
    public void Scan_PreviewSibling_PngOrJpgAccepted()
    {
        // 1 dir × 1 .safetensors + 1 .png 同 basename → PreviewImagePath = png full path
        CreateModelFile("loras", "mylora", "mylora.safetensors");
        var modelDir = Path.Combine(_tmp, "loras", "mylora");
        File.WriteAllBytes(Path.Combine(modelDir, "mylora.png"), new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        Assert.Equal(Path.Combine(modelDir, "mylora.png"), result[0].PreviewImagePath);
    }

    [Fact]
    public void Scan_PreviewSibling_MultipleSiblings_FirstByDictionaryOrder()
    {
        // 1 dir × model.safetensors + model.gif + model.jpg + model.png + model.webp
        // → PreviewImagePath = model.gif (字典序 first: gif < jpg < png < webp)
        var modelDir = Path.Combine(_tmp, "loras", "multi");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "model.safetensors"), "fake");
        File.WriteAllBytes(Path.Combine(modelDir, "model.png"), new byte[] { 0 });
        File.WriteAllBytes(Path.Combine(modelDir, "model.jpg"), new byte[] { 0 });
        File.WriteAllBytes(Path.Combine(modelDir, "model.webp"), new byte[] { 0 });
        File.WriteAllBytes(Path.Combine(modelDir, "model.gif"), new byte[] { 0 });

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        Assert.Equal(Path.Combine(modelDir, "model.gif"), result[0].PreviewImagePath);
    }

    [Fact]
    public void Scan_PreviewSibling_DifferentExtension_Ignored()
    {
        // 1 dir × model.safetensors + model.txt + model.json → PreviewImagePath = null
        // (非 image ext 跳过,即使同 basename)
        var modelDir = Path.Combine(_tmp, "loras", "notext");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "model.safetensors"), "fake");
        File.WriteAllText(Path.Combine(modelDir, "model.txt"), "notes");
        File.WriteAllText(Path.Combine(modelDir, "model.json"), "{}");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        Assert.Null(result[0].PreviewImagePath);
    }

    [Fact]
    public void Scan_FlatLayout_PreviewImage_AlsoScans()
    {
        // 扁平布局同样走 BuildFlatModel → preview scan 也工作
        var loraDir = Path.Combine(_tmp, "loras");
        Directory.CreateDirectory(loraDir);
        File.WriteAllText(Path.Combine(loraDir, "flat.safetensors"), "fake");
        File.WriteAllBytes(Path.Combine(loraDir, "flat.png"), new byte[] { 0x89 });

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        Assert.Equal(Path.Combine(loraDir, "flat.png"), result[0].PreviewImagePath);
    }

    // -------- v1.0.0.x (2026-09-17) T48:Diffusers 文件夹模型 tests --------
    // Kind 强约束 = 父目录 kind 名(白名单内)— Diffusers subdir 也走父目录 kind

    [Fact]
    public void Scan_DiffusersFolder_KindDirSubdir_WithModelIndexJson_ReturnsSingleRow()
    {
        // <root>/checkpoints/sdxl-base/model_index.json + unet/ + text_encoder/ → 1 record
        // 注意:diffusers 不在白名单,所以子目录的 model_index.json 不会触发 Diffusers 路径
        // 改用 checkpoint 父目录演示:<root>/checkpoints/sdxl-base/model_index.json
        var diffusersDir = Path.Combine(_tmp, "checkpoints", "sdxl-base");
        Directory.CreateDirectory(Path.Combine(diffusersDir, "unet"));
        Directory.CreateDirectory(Path.Combine(diffusersDir, "text_encoder"));
        File.WriteAllText(Path.Combine(diffusersDir, "model_index.json"), "{}");
        File.WriteAllText(Path.Combine(diffusersDir, "unet", "diffusion_pytorch_model.safetensors"), "fake-unet");
        File.WriteAllText(Path.Combine(diffusersDir, "text_encoder", "model.safetensors"), "fake-te");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        var r = result[0];
        // Kind = 父目录 kind 名(Checkpoint),不是 Diffusers
        Assert.Equal(ModelKind.Checkpoint, r.Kind);
        Assert.Equal("Sdxl Base", r.Title);   // BuildDirModel 走 PrettyPrint(dirName) → ToTitleCase
        Assert.Equal(diffusersDir, r.FullPath);
        Assert.Equal("Local", r.Source);
        Assert.Equal("local:checkpoints/sdxl-base", r.SourceId);
        Assert.Equal("checkpoints", r.SubfolderName);
        Assert.Equal("", r.SourceVersionId);
    }

    [Fact]
    public void Scan_DiffusersFolder_NoModelIndexJson_NotDetected()
    {
        // <root>/checkpoints/sdxl-base/unet/model.safetensors 无 model_index.json
        // → 走 T7 per-file 逻辑:unet/model.safetensors 不是 model 顶层,不扫,0 records
        // (T7 只看 modelDir 直接子文件,不递归进 subdir)
        var modelDir = Path.Combine(_tmp, "checkpoints", "sdxl-base");
        Directory.CreateDirectory(Path.Combine(modelDir, "unet"));
        File.WriteAllText(Path.Combine(modelDir, "unet", "model.safetensors"), "fake");
        // 注意 modelDir 直接子无 .safetensors/.ckpt 等 → 0 records

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Empty(result);
    }

    [Fact]
    public void Scan_DiffusersFolder_WithPreviewPng_PreviewImagePathSet()
    {
        // folder 里有 model_index.json + preview.png → PreviewImagePath = preview.png full path
        var diffusersDir = Path.Combine(_tmp, "checkpoints", "sdxl-turbo");
        Directory.CreateDirectory(diffusersDir);
        File.WriteAllText(Path.Combine(diffusersDir, "model_index.json"), "{}");
        File.WriteAllBytes(Path.Combine(diffusersDir, "preview.png"), new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        Assert.Equal(Path.Combine(diffusersDir, "preview.png"), result[0].PreviewImagePath);
    }

    [Fact]
    public void Scan_DiffusersFolder_DownloadedAtIsNewestFileMtime_Recursive()
    {
        // folder 里有 model_index.json + unet/diffusion_pytorch_model.safetensors(mtime=t1)
        //   + text_encoder/model.safetensors(mtime=t2>t1) → DownloadedAt = t2
        var diffusersDir = Path.Combine(_tmp, "checkpoints", "sdxl-base");
        var unetDir = Path.Combine(diffusersDir, "unet");
        var teDir = Path.Combine(diffusersDir, "text_encoder");
        Directory.CreateDirectory(unetDir);
        Directory.CreateDirectory(teDir);
        var indexFile = Path.Combine(diffusersDir, "model_index.json");
        var unetFile = Path.Combine(unetDir, "diffusion_pytorch_model.safetensors");
        var teFile = Path.Combine(teDir, "model.safetensors");
        File.WriteAllText(indexFile, "{}");
        File.WriteAllText(unetFile, "fake-unet");
        File.WriteAllText(teFile, "fake-te");
        var indexStamp = new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Local);  // 最早
        var oldStamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);
        var newStamp = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Local);     // 最晚
        File.SetLastWriteTime(indexFile, indexStamp);
        File.SetLastWriteTime(unetFile, oldStamp);
        File.SetLastWriteTime(teFile, newStamp);

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        Assert.Equal(newStamp.Ticks, result[0].DownloadedAt.Ticks);
    }

    [Fact]
    public void Scan_DiffusersFolder_KindIsParentDir_LoraFolderWithModelIndex()
    {
        // T48 spec §12.1:Kind = 父目录 kind 名 — 即使 subdir 有 model_index.json(原 Diffusers 标识),
        // Kind 仍走父目录。这里父目录是 lora → Kind = LORA
        var diffusersDir = Path.Combine(_tmp, "lora", "sdxl-base");
        var unetDir = Path.Combine(diffusersDir, "unet");
        Directory.CreateDirectory(diffusersDir);
        Directory.CreateDirectory(unetDir);
        File.WriteAllText(Path.Combine(diffusersDir, "model_index.json"), "{}");
        File.WriteAllText(Path.Combine(unetDir, "diffusion_pytorch_model.safetensors"), "fake");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        Assert.Equal(ModelKind.LORA, result[0].Kind);   // 强约束:父目录 kind
        Assert.Equal("Sdxl Base", result[0].Title);     // BuildDirModel PrettyPrint(dirName) → ToTitleCase
        Assert.Equal("lora", result[0].SubfolderName);
        Assert.Equal("local:lora/sdxl-base", result[0].SourceId);
    }
}

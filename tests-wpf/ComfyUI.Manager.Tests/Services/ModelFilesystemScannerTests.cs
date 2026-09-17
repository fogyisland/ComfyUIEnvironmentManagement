using System;
using System.IO;
using System.Linq;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>v1.0.0.x (2026-09-17) T48:rewrite ModelFilesystemScanner tests to new <c>Scan()</c> API.
/// meta.json sidecar 整链已被 T48 task 1 删除。本文件改用 Scan() API + 父目录 kind 白名单
/// (无 meta.json 依赖)+ preview sibling scan (spec §12.2 硬约束)。</summary>
public class ModelFilesystemScannerTests : IDisposable
{
    private readonly string _tmp;

    public ModelFilesystemScannerTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), "ComfyUIMgrModels_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tmp)) Directory.Delete(_tmp, recursive: true);
    }

    [Fact]
    public void Scan_EmptyDir_ReturnsEmpty()
    {
        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);
        Assert.Empty(result);
    }

    [Fact]
    public void Scan_DirDoesNotExist_ReturnsEmpty()
    {
        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(Path.Combine(_tmp, "missing"));
        Assert.Empty(result);
    }

    [Fact]
    public void Scan_NullOrWhitespace_ReturnsEmpty()
    {
        var scanner = new ModelFilesystemScanner();
        Assert.Empty(scanner.Scan(null!));
        Assert.Empty(scanner.Scan(""));
        Assert.Empty(scanner.Scan("   "));
    }

    [Fact]
    public void Scan_OneKindOneFile_ReturnsOneRow()
    {
        var kindDir = Path.Combine(_tmp, "checkpoints");
        Directory.CreateDirectory(kindDir);
        File.WriteAllText(Path.Combine(kindDir, "modela.safetensors"), "fake");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Single(result);
        var r = result[0];
        Assert.Equal("checkpoints", r.SubfolderName);
        Assert.Equal("Local", r.Source);
        Assert.Equal(ModelKind.Checkpoint, r.Kind);
        Assert.Equal("local:checkpoints/modela", r.SourceId);
        Assert.Equal("Modela", r.Title);
    }

    [Fact]
    public void Scan_MultipleKinds_ReturnsAll()
    {
        CreateFlatFile("checkpoints", "modela.safetensors");
        CreateFlatFile("loras", "lorab.safetensors");
        CreateFlatFile("vae", "vaec.safetensors");
        CreateFlatFile("controlnet", "cn.safetensors");
        CreateFlatFile("unet", "unet.safetensors");

        var scanner = new ModelFilesystemScanner();
        var result = scanner.Scan(_tmp);

        Assert.Equal(5, result.Count);
        Assert.All(result, r => Assert.Equal("Local", r.Source));
        Assert.Contains(result, r => r.Kind == ModelKind.Checkpoint);
        Assert.Contains(result, r => r.Kind == ModelKind.LORA);
        Assert.Contains(result, r => r.Kind == ModelKind.VAE);
        Assert.Contains(result, r => r.Kind == ModelKind.Controlnet);
        Assert.Contains(result, r => r.Kind == ModelKind.Diffusers);
    }

    [Fact]
    public void Scan_OnlyAllowedKinds_SkipsOtherDirs()
    {
        // spec §12.1:only checkpoint / controlnet / vae / lora / unet directories scanned
        // (case-insensitive + singular/plural)
        Directory.CreateDirectory(Path.Combine(_tmp, "checkpoint"));        // OK
        Directory.CreateDirectory(Path.Combine(_tmp, "loras"));             // OK
        Directory.CreateDirectory(Path.Combine(_tmp, "VAE"));               // OK (case-insensitive)
        Directory.CreateDirectory(Path.Combine(_tmp, "embeddings"));        // SKIP (not whitelisted)
        Directory.CreateDirectory(Path.Combine(_tmp, "ipadapter"));         // SKIP
        Directory.CreateDirectory(Path.Combine(_tmp, "diffusion_models"));  // SKIP
        Directory.CreateDirectory(Path.Combine(_tmp, "unet"));               // OK

        File.WriteAllBytes(Path.Combine(_tmp, "checkpoint", "a.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_tmp, "loras", "b.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_tmp, "VAE", "c.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_tmp, "embeddings", "d.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_tmp, "ipadapter", "e.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_tmp, "diffusion_models", "f.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_tmp, "unet", "g.safetensors"), new byte[10]);

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Equal(4, rows.Count);  // checkpoint/loras/VAE/unet
        Assert.Contains(rows, r => r.SubfolderName.Equals("checkpoint", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rows, r => r.SubfolderName.Equals("loras", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rows, r => r.SubfolderName.Equals("VAE", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rows, r => r.SubfolderName.Equals("unet", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_FlatLayout_PicksTopLevelFiles()
    {
        Directory.CreateDirectory(Path.Combine(_tmp, "checkpoint"));
        File.WriteAllBytes(Path.Combine(_tmp, "checkpoint", "x.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_tmp, "checkpoint", "y.ckpt"), new byte[10]);

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("checkpoint", r.SubfolderName));
        Assert.All(rows, r => Assert.Equal(ModelKind.Checkpoint, r.Kind));
    }

    [Fact]
    public void Scan_KindComesFromParentDirOnly_NotFromMetadata()
    {
        // spec §12.1:Kind = 父目录 kind 名,与 file 内容 / 子目录 / CivitAI 无关
        Directory.CreateDirectory(Path.Combine(_tmp, "lora"));
        // 即使 lora 目录里有 model_index.json (Diffusers 标识),Kind 仍 = Lora
        var modelDir = Path.Combine(_tmp, "lora", "fakemodel");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "model_index.json"), "{}");
        File.WriteAllBytes(Path.Combine(modelDir, "x.safetensors"), new byte[10]);

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        // lora/fakemodel 有 model_index.json → BuildDirModel → 1 个 row,Kind = Lora(父目录)
        Assert.Single(rows);
        Assert.Equal(ModelKind.LORA, rows[0].Kind);
        Assert.Equal("lora", rows[0].SubfolderName);
    }

    [Fact]
    public void Scan_PreviewSibling_PngFound()
    {
        // spec §12.2:preview 必须就地找 sibling .png/.jpg/.jpeg
        var kindDir = Path.Combine(_tmp, "checkpoint");
        Directory.CreateDirectory(kindDir);
        File.WriteAllBytes(Path.Combine(kindDir, "model.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(kindDir, "model.png"), new byte[] { 0x89 });

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Single(rows);
        Assert.NotNull(rows[0].PreviewImagePath);
        Assert.Equal(Path.Combine(kindDir, "model.png"), rows[0].PreviewImagePath);
    }

    [Fact]
    public void Scan_PreviewSibling_JpgAccepted()
    {
        var kindDir = Path.Combine(_tmp, "lora");
        Directory.CreateDirectory(kindDir);
        File.WriteAllBytes(Path.Combine(kindDir, "model.safetensors"), new byte[10]);
        File.WriteAllBytes(Path.Combine(kindDir, "model.jpg"), new byte[] { 0xFF });

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Single(rows);
        Assert.NotNull(rows[0].PreviewImagePath);
        Assert.EndsWith("model.jpg", rows[0].PreviewImagePath!);
    }

    [Fact]
    public void Scan_PreviewSibling_NoSibling_NullPath()
    {
        // spec §12.2:无 sibling preview → null(从不网络查询)
        var kindDir = Path.Combine(_tmp, "checkpoint");
        Directory.CreateDirectory(kindDir);
        File.WriteAllBytes(Path.Combine(kindDir, "model.safetensors"), new byte[10]);
        // no .png / .jpg / .jpeg sibling

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Single(rows);
        Assert.Null(rows[0].PreviewImagePath);
    }

    [Fact]
    public void Scan_TitlePrettyPrinted()
    {
        // PrettyPrint = Replace('-', ' ').Replace('_', ' ').ToLowerInvariant().ToTitleCase()
        var kindDir = Path.Combine(_tmp, "checkpoints");
        Directory.CreateDirectory(kindDir);
        File.WriteAllText(Path.Combine(kindDir, "my-cool-model.safetensors"), "fake");
        File.WriteAllText(Path.Combine(kindDir, "animateLight_v1Final.safetensors"), "fake");

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Title == "My Cool Model");
        Assert.Contains(rows, r => r.Title == "Animatelight V1final");
    }

    [Fact]
    public void Scan_DownloadedAtIsFileMtime()
    {
        var kindDir = Path.Combine(_tmp, "checkpoints");
        Directory.CreateDirectory(kindDir);
        var oldFile = Path.Combine(kindDir, "old.safetensors");
        var newFile = Path.Combine(kindDir, "new.safetensors");
        File.WriteAllText(oldFile, "old");
        File.WriteAllText(newFile, "new");
        // 用 local DateTime 让 File.GetLastWriteTime 返回的 DateTime Kind 保持 Local 一致
        var oldStamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);
        var newStamp = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTime(oldFile, oldStamp);
        File.SetLastWriteTime(newFile, newStamp);

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Equal(2, rows.Count);
        Assert.Equal(oldStamp.Ticks, rows.Single(r => r.Title == "Old").DownloadedAt.Ticks);
        Assert.Equal(newStamp.Ticks, rows.Single(r => r.Title == "New").DownloadedAt.Ticks);
    }

    [Fact]
    public void Scan_IgnoresNonModelFileExtensions()
    {
        var kindDir = Path.Combine(_tmp, "checkpoints");
        Directory.CreateDirectory(kindDir);
        File.WriteAllText(Path.Combine(kindDir, "model.safetensors"), "fake");
        File.WriteAllText(Path.Combine(kindDir, "readme.txt"), "readme");
        File.WriteAllText(Path.Combine(kindDir, "config.json"), "{}");
        File.WriteAllText(Path.Combine(kindDir, "notes.md"), "notes");

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        // 只扫 .safetensors/.ckpt/.pt/.pth/.bin/.onnx/.gguf — 其他忽略
        Assert.Single(rows);
        Assert.Equal("Model", rows[0].Title);
    }

    [Fact]
    public void Scan_SourceVersionId_IsEmptyForFlatLayout()
    {
        var kindDir = Path.Combine(_tmp, "loras");
        Directory.CreateDirectory(kindDir);
        File.WriteAllText(Path.Combine(kindDir, "foo.safetensors"), "fake");

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Single(rows);
        Assert.Equal("", rows[0].SourceVersionId);   // flat 布局无 version 概念
    }

    [Fact]
    public void Scan_Source_IsLocal()
    {
        var kindDir = Path.Combine(_tmp, "checkpoints");
        Directory.CreateDirectory(kindDir);
        File.WriteAllText(Path.Combine(kindDir, "model.safetensors"), "fake");

        var scanner = new ModelFilesystemScanner();
        var rows = scanner.Scan(_tmp);

        Assert.Single(rows);
        Assert.Equal("Local", rows[0].Source);  // local 模型 Source = "Local"
    }

    private void CreateFlatFile(string kind, string fileName)
    {
        var kindDir = Path.Combine(_tmp, kind);
        Directory.CreateDirectory(kindDir);
        File.WriteAllText(Path.Combine(kindDir, fileName), "fake");
    }
}

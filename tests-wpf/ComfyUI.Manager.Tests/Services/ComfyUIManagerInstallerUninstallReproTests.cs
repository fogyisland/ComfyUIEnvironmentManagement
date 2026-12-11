using System;
using System.IO;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Xunit;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// Repro test for the user-reported "卸载 ComfyUI Manager 没有删除目录" bug.
/// Mocks a real git-clone-like layout (.git + __pycache__ + read-only + hidden + deep nest)
/// to surface which Delete scenario silently fails.
/// </summary>
public sealed class ComfyUIManagerInstallerUninstallReproTests : IDisposable
{
    private readonly string _tempRoot;

    public ComfyUIManagerInstallerUninstallReproTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cmfi-uninst-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private Environment SeedEnv(string id, string root, string venvPath, string? comfyuiSource)
    {
        Directory.CreateDirectory(venvPath);
        return new Environment
        {
            Id = id,
            Name = id,
            RootPath = root,
            ComfyuiSource = comfyuiSource ?? root,
            VenvPath = venvPath,
            Port = 8188,
            Status = "stopped",
        };
    }

    private static string CreateGitLikeLayout(string root)
    {
        var managerDir = Path.Combine(root, "ComfyUI", "custom_nodes", "ComfyUI-Manager");
        Directory.CreateDirectory(managerDir);

        // 1. .git/objects/pack with read-only idx file
        Directory.CreateDirectory(Path.Combine(managerDir, ".git", "objects", "pack"));
        File.WriteAllText(Path.Combine(managerDir, ".git", "HEAD"), "ref: refs/heads/main");
        var packIdx = Path.Combine(managerDir, ".git", "objects", "pack", "pack-abc.idx");
        File.WriteAllText(packIdx, "fake");
        File.SetAttributes(packIdx, FileAttributes.ReadOnly);

        // 2. __pycache__ with hidden+system pyc file
        Directory.CreateDirectory(Path.Combine(managerDir, "__pycache__"));
        var pyc = Path.Combine(managerDir, "__pycache__", "foo.cpython-311.pyc");
        File.WriteAllText(pyc, "");
        File.SetAttributes(pyc, FileAttributes.Hidden | FileAttributes.System);

        // 3. Deep nesting mimicking ComfyUI Manager source tree
        var deep = managerDir;
        for (var i = 0; i < 6; i++)
        {
            deep = Path.Combine(deep, $"subdir-{i}");
            Directory.CreateDirectory(deep);
            File.WriteAllText(Path.Combine(deep, $"file-{i}.py"), "");
        }

        return managerDir;
    }

    [Fact]
    public void Repro_GitLikeLayout_UninstallDeletesDirectory()
    {
        var comfyuiSource = Path.Combine(_tempRoot, "ComfyUI");
        var managerDir = CreateGitLikeLayout(_tempRoot);
        var env = SeedEnv("env-a", _tempRoot, Path.Combine(_tempRoot, "venv"), comfyuiSource);
        var sut = new ComfyUIManagerInstaller(new RequirementsFileInstaller(), gitExe: "git");

        var result = sut.Uninstall(env);

        Assert.True(result.Success, $"reason={result.Reason}");
        Assert.False(Directory.Exists(managerDir), "Manager 目录应被删除");
    }

    [Fact]
    public void Repro_LongPath_UninstallDeletesDirectory()
    {
        // MAX_PATH (260 chars) 边界 — git clone 深嵌套或长文件名可能超过。
        // .NET Directory.Delete 不加 \\?\ 前缀时会抛 PathTooLongException,
        // 老 TryDelete 静默 swallow 后返 Fail 让用户"手动删"。
        var comfyuiSource = Path.Combine(_tempRoot, "ComfyUI");
        var managerDir = Path.Combine(comfyuiSource, "custom_nodes", "ComfyUI-Manager");
        Directory.CreateDirectory(managerDir);

        // 拼一个接近 260 char 边界的深嵌套路径
        var deep = managerDir;
        var segment = new string('x', 30);
        for (var i = 0; i < 4; i++)
        {
            deep = Path.Combine(deep, segment);
            Directory.CreateDirectory(deep);
        }
        File.WriteAllText(Path.Combine(deep, "marker.py"), "");

        var env = SeedEnv("env-a", _tempRoot, Path.Combine(_tempRoot, "venv"), comfyuiSource);
        var sut = new ComfyUIManagerInstaller(new RequirementsFileInstaller(), gitExe: "git");

        var result = sut.Uninstall(env);

        Assert.True(result.Success, $"reason={result.Reason}");
        Assert.False(Directory.Exists(managerDir), "长路径 Manager 目录应被删除");
    }

    [Fact]
    public void Repro_ReadOnlySubdirectory_UninstallDeletesDirectory()
    {
        // Windows:子目录有 ReadOnly attribute 时 Directory.Delete recursive
        // 会"Access denied"。老 TryDelete 只清 file attr,不清 subdir attr。
        var comfyuiSource = Path.Combine(_tempRoot, "ComfyUI");
        var managerDir = Path.Combine(comfyuiSource, "custom_nodes", "ComfyUI-Manager");
        var subDir = Path.Combine(managerDir, "readonly-subdir");
        Directory.CreateDirectory(subDir);
        File.SetAttributes(subDir, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(subDir, "inside.txt"), "");

        var env = SeedEnv("env-a", _tempRoot, Path.Combine(_tempRoot, "venv"), comfyuiSource);
        var sut = new ComfyUIManagerInstaller(new RequirementsFileInstaller(), gitExe: "git");

        var result = sut.Uninstall(env);

        Assert.True(result.Success, $"reason={result.Reason}");
        Assert.False(Directory.Exists(managerDir), "ReadOnly subdir 不应阻塞删除");
    }

    [Fact]
    public void Repro_RealGitClone_InstallThenUninstall_DeletesDirectory()
    {
        // 用真 git clone 一个**本地裸仓库**(不再 clone GitHub):
        // 本用例只验证 "真 git 产出的 .git/objects/pack + index 文件能被 Uninstall 删干净",
        // 跟网络无关 —— 原来打 GitHub 时在 CI / 公司网络下恒红,且缺 git 时直接 return
        // 让用例"静默通过"(假绿)。
        var git = FindGit();
        Assert.NotNull(git);

        var comfyuiSource = Path.Combine(_tempRoot, "ComfyUI");
        var env = SeedEnv("env-a", _tempRoot, Path.Combine(_tempRoot, "venv"), comfyuiSource);
        var sut = new ComfyUIManagerInstaller(new RequirementsFileInstaller(), gitExe: git!);

        // 本地源仓库:init + 一次 commit + clone --bare
        var workDir = Path.Combine(_tempRoot, "src-work");
        var bareDir = Path.Combine(_tempRoot, "src.git");
        Directory.CreateDirectory(workDir);
        RunGit(git!, workDir, "init", "-q");
        RunGit(git!, workDir, "config", "user.email", "test@example.com");
        RunGit(git!, workDir, "config", "user.name", "test");
        File.WriteAllText(Path.Combine(workDir, "readme.txt"), "hello\n");
        RunGit(git!, workDir, "add", "readme.txt");
        RunGit(git!, workDir, "commit", "-q", "-m", "init");
        RunGit(git!, _tempRoot, "clone", "-q", "--bare", workDir, bareDir);

        // 真 git clone 到 <custom_nodes>/ComfyUI-Manager(.git/objects/pack 等真实布局)
        var parentDir = Path.Combine(comfyuiSource, "custom_nodes");
        Directory.CreateDirectory(parentDir);
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = git,
            WorkingDirectory = parentDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("clone");
        psi.ArgumentList.Add("--depth=1");
        // 🔴 v1.0.0.x (2026-12-03):同上 —— 不要用 "file:///" + path。
        // Windows 原生 git 会把 `file:///C:/x` 解析成 `/C:/x`(多前导斜杠)⇒ clone 必失败。
        // 传文件系统路径即可,本地 clone 语义等价。
        psi.ArgumentList.Add(bareDir.Replace('\\', '/'));
        psi.ArgumentList.Add(ComfyUIManagerInstaller.DirName);
        using (var clone = System.Diagnostics.Process.Start(psi))
        {
            Assert.NotNull(clone);
            clone!.WaitForExit(120_000);
            Assert.True(clone.ExitCode == 0, $"git clone exit={clone.ExitCode}: {clone.StandardError.ReadToEnd()}");
        }
        var managerDir = Path.Combine(parentDir, ComfyUIManagerInstaller.DirName);
        Assert.True(Directory.Exists(managerDir), "git clone 后 Manager 目录应存在");

        // 现在调 Uninstall —— 这是用户报告的核心 bug
        var result = sut.Uninstall(env);

        Assert.True(result.Success, $"reason={result.Reason}");
        Assert.False(Directory.Exists(managerDir), "Uninstall 后 Manager 目录应被删除");
    }

    private static void RunGit(string git, string workDir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = git,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
    }

    private static string? FindGit()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git", Arguments = "--version",
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            p.WaitForExit(2000);
            return p.ExitCode == 0 ? "git" : null;
        }
        catch { return null; }
    }
}
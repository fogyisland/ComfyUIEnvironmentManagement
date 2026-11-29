using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Infrastructure;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0.x (2026-11-29):Python 多版本下载器。
///
/// <para><b>为什么不用 embeddable 版</b>:3.10.11 embeddable(11MB)不含
/// <c>ensurepip</c> / <c>venv</c> —— 实测 <c>python -m venv</c> 直接失败。
/// 建 venv 必须用官方完整 installer(25MB),静默安装到
/// <c>&lt;projectRoot&gt;/PythonEnv/&lt;version&gt;/</c>,装完约 150MB。
/// 用户 2026-08-28 的约束仍然成立:这些解释器只做 bootstrap,不装任何包。</para>
///
/// <para><b>安装命令</b>(已实测 exit=0):
/// <c>installer.exe /quiet InstallAllUsers=0 PrependPath=0 Include_test=0 TargetDir=&lt;dir&gt;</c>
/// —— 不改 PATH / 不设默认 / 不需要管理员权限。</para>
/// </summary>
public sealed class PythonVersionDownloader
{
    /// <summary>支持的 minor 版本 → 实际下载的小版本(官方稳定版)。</summary>
    private static readonly IReadOnlyDictionary<string, string> FullVersions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["3.10"] = "3.10.11",
            ["3.11"] = "3.11.9",
            ["3.12"] = "3.12.8",
            ["3.13"] = "3.13.2",
        };

    public static IReadOnlyList<string> SupportedVersions => FullVersions.Keys.ToList();

    private readonly string _projectRoot;
    private readonly AppLogger? _logger;
    private readonly HttpClient _http;

    public PythonVersionDownloader(string projectRoot, AppLogger? logger = null, HttpClient? http = null)
    {
        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _logger = logger;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    /// <summary>PythonEnv 根目录(&lt;projectRoot&gt;/PythonEnv)。</summary>
    public string PythonEnvRoot => Path.Combine(_projectRoot, "PythonEnv");

    /// <summary>某版本的安装目录。</summary>
    public string GetVersionDir(string version) => Path.Combine(PythonEnvRoot, version);

    /// <summary>某版本的 python.exe 路径。</summary>
    public string GetPythonExe(string version) => Path.Combine(GetVersionDir(version), "python.exe");

    /// <summary>该版本是否已下载安装(python.exe + ensurepip 都在)。</summary>
    public bool IsInstalled(string version)
        => File.Exists(GetPythonExe(version))
           && Directory.Exists(Path.Combine(GetVersionDir(version), "Lib", "ensurepip"));

    /// <summary>下载并安装一个版本。幂等:已安装直接返回 Success=true。</summary>
    public async Task<PythonVersionDownloadResult> DownloadAsync(
        string version, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!FullVersions.TryGetValue(version, out var full))
            return PythonVersionDownloadResult.Fail($"不支持的 Python 版本:{version}");

        var targetDir = GetVersionDir(version);
        if (IsInstalled(version))
        {
            progress?.Report($"{version} 已下载: {targetDir}");
            return PythonVersionDownloadResult.Ok(targetDir);
        }

        var fullVersion = full;
        var installerName = $"python-{fullVersion}-amd64.exe";
        var tmpDir = Path.Combine(PythonEnvRoot, ".downloading");
        Directory.CreateDirectory(tmpDir);
        var installerPath = Path.Combine(tmpDir, installerName);

        try
        {
            // 1. 下载官方 installer(带多镜像回退,跟 fetch_python_embeddable.ps1 同款源)
            var urls = new[]
            {
                $"https://www.python.org/ftp/python/{fullVersion}/{installerName}",
                $"https://mirrors.aliyun.com/python/{fullVersion}/{installerName}",
                $"https://mirrors.huaweicloud.com/python/{fullVersion}/{installerName}",
                $"https://mirrors.tuna.tsinghua.edu.cn/python/{fullVersion}/{installerName}",
            };
            Exception? lastError = null;
            var downloaded = false;
            foreach (var url in urls)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    progress?.Report($"下载 {fullVersion} 安装器: {new Uri(url).Host}");
                    using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                    using (var fs = new FileStream(installerPath, FileMode.Create, FileAccess.Write))
                    {
                        await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
                    }
                    if (new FileInfo(installerPath).Length < 10 * 1024 * 1024)
                    {
                        lastError = new IOException($"安装器过小,可能下载不完整: {url}");
                        File.Delete(installerPath);
                        continue;
                    }
                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { lastError = ex; }
            }
            if (!downloaded)
                return PythonVersionDownloadResult.Fail(
                    $"所有镜像下载失败: {lastError?.Message ?? "未知原因"}");

            // 2. 静默安装到目标目录
            progress?.Report($"安装 {fullVersion} 到 {targetDir}(约 1-2 分钟)...");
            var exit = await RunInstallerAsync(installerPath, targetDir, ct).ConfigureAwait(false);
            if (exit != 0)
                return PythonVersionDownloadResult.Fail($"安装器退出码 {exit}");

            // 3. 校验产物(python.exe + ensurepip)
            if (!IsInstalled(version))
                return PythonVersionDownloadResult.Fail("安装完成但 python.exe / ensurepip 缺失");

            _logger?.Info("python-version", $"已安装 Python {version} → {targetDir}");
            progress?.Report($"✓ Python {version} 下载完成: {targetDir}");
            return PythonVersionDownloadResult.Ok(targetDir);
        }
        finally
        {
            // 清理 installer,避免堆积(.downloading 目录保留下次复用)
            try { if (File.Exists(installerPath)) File.Delete(installerPath); } catch { }
        }
    }

    /// <summary>静默安装(Process 后台线程,可取消)。</summary>
    private static async Task<int> RunInstallerAsync(string installer, string targetDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = installer,
            WorkingDirectory = Path.GetDirectoryName(installer)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // 实测可用的一组开关:静默 / 仅当前用户 / 不写 PATH / 不装测试套件 / 指定目录
        foreach (var arg in new[]
                 {
                     "/quiet", "InstallAllUsers=0", "PrependPath=0",
                     "Include_test=0", "SimpleInstall=0", $"TargetDir={targetDir}",
                 })
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 Python 安装器");
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        // 排空 stdout/stderr,避免管道写满导致安装器卡死
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
        return proc.ExitCode;
    }
}

/// <summary>下载结果。</summary>
public sealed record PythonVersionDownloadResult(bool Success, string Message, string? InstallDir = null)
{
    public static PythonVersionDownloadResult Ok(string dir)
        => new(true, $"已安装到 {dir}", dir);
    public static PythonVersionDownloadResult Fail(string msg)
        => new(false, msg);
}

/// <summary>设置页「Python 版本下载」列表的一行(版本 + 是否已安装)。</summary>
public sealed class PythonVersionItem : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isInstalled;
    public PythonVersionItem(string version) => Version = version;
    public string Version { get; }
    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (_isInstalled == value) return;
            _isInstalled = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsInstalled)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Status)));
        }
    }
    public string Status => IsInstalled ? "✓ 已下载" : "未下载";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

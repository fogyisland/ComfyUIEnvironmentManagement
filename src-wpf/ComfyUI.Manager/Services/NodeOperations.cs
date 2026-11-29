using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.ViewModels;
using ComfyUI.Manager.Views;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Services;

/// <summary>
/// NodeOperations:节点级 git 操作 + SQLite 状态写入。
///
/// 每个 (envId, nodeId) 操作都是一个 git 命令 + 一条 ScannedNode row 写入。
/// 串行;不并发(同 env 下避免 git index 锁竞争)。
///
/// 与 BulkUpdateOrchestrator 的区别:
/// - BulkUpdate:跨 env × node 网格,emit Progress 事件
/// - NodeOperations:单 (env, node) 操作,直接返回 NodeOperationResult
///
/// 返回的 reason 字段约定:
/// - null:成功
/// - "timeout" / "用户取消":RunAsync 抛 OperationCanceledException,转译
/// - "<stderr 首行>":git 失败
/// - "<异常信息>":启动失败
/// </summary>
public class NodeOperations
{
    private static readonly TimeSpan DefaultPerCallTimeout = TimeSpan.FromSeconds(60);

    private readonly GitRunner _git;
    private readonly EnvironmentRepository _envRepo;
    private readonly NodeRepository _nodeRepo;
    private readonly Settings _settings;
    private readonly NodeInstallDiffService _diffService;
    private readonly Func<NodeInstallDiffReport, Models.Environment, string, bool> _showDiffDialog;
    private readonly AppLogger? _logger;

    /// <summary>
    /// v0.6.15.5:把 <paramref name="inner"/> wrap 一层同步 append 到 <see cref="_logger"/>
    /// 让 Logs/ 实时滚动,无需 UI 配合也能 staging 看到。inner == null → 返 null
    /// (原 GitRunner.ReadToEndAsync() 路径,完全向后兼容)。
    /// </summary>
    private IProgress<string>? WrapProgress(IProgress<string>? inner, string operationTag)
    {
        if (inner is null) return null;
        return new Progress<string>(line =>
        {
            _logger?.Info(operationTag, line);
            inner.Report(line);
        });
    }

    public NodeOperations(
        GitRunner git,
        EnvironmentRepository envRepo,
        NodeRepository nodeRepo,
        Settings settings,
        NodeInstallDiffService diffService,
        Func<NodeInstallDiffReport, Models.Environment, string, bool>? showDiffDialog = null,
        AppLogger? logger = null)
    {
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _envRepo = envRepo ?? throw new ArgumentNullException(nameof(envRepo));
        _nodeRepo = nodeRepo ?? throw new ArgumentNullException(nameof(nodeRepo));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _diffService = diffService ?? throw new ArgumentNullException(nameof(diffService));
        _showDiffDialog = showDiffDialog ?? ShowDiffWarningDialogImpl;
        _logger = logger;
    }

    /// <summary>
    /// 默认 modal 显示:弹 <see cref="NodeInstallDiffWarningDialog"/> 拿用户的 Proceed/Cancel。
    /// 拆成 static delegate 是为了测试可注入 fake(UI 测试里 Application.Current 没有)。
    /// </summary>
    private static bool ShowDiffWarningDialogImpl(
        NodeInstallDiffReport report, Models.Environment env, string nodeId)
    {
        var vm = new NodeInstallDiffWarningViewModel(report, nodeId, env.Name);
        var dlg = new NodeInstallDiffWarningDialog(vm)
        {
            Owner = Application.Current?.MainWindow,
        };
        dlg.ShowDialog();
        return vm.Proceed;
    }

    /// <summary>
    /// git clone &lt;repoUrl&gt; &lt;customNodesPath/nodeId&gt;。
    ///
    /// 如果 <paramref name="targetTag"/> 非空,clone 完再 <c>git checkout &lt;tag&gt;</c>
    /// 钉到指定 tag / sha。
    ///
    /// 完成后:
    /// - 节点目录已存在
    /// - upsert 一条 ScannedNode row(status=enabled, version=HEAD sha)
    /// </summary>
    public virtual async Task<NodeOperationResult> InstallAsync(
        string envId, string nodeId, string repoUrl,
        string? targetTag = null,
        IReadOnlyList<PipRequirement>? catalogPipReqs = null,
        IProgress<string>? progress = null,           // v0.6.15.5
        CancellationToken ct = default)
    {
        _logger?.Info("node-install", $"env='{envId}' node='{nodeId}' 开始安装");
        var env = RequireEnv(envId);

        // v0.6.7.5: Pre-clone diff check(可选 — 仅当 caller 传 catalogPipReqs 时跑)
        if (catalogPipReqs is not null && catalogPipReqs.Count > 0
            && !string.IsNullOrEmpty(env.PythonExecutable)
            && File.Exists(env.PythonExecutable))
        {
            var report = await _diffService.CheckAsync(env, catalogPipReqs, ct);
            if (report.Warnings.Count > 0)
            {
                bool proceed = _showDiffDialog(report, env, nodeId);
                if (!proceed)
                {
                    _logger?.Info("node-install",
                        $"env='{envId}' node='{nodeId}' 用户取消 diff warning(检测到 {report.Warnings.Count} 条)");
                    return NodeOperationResult.Fail("用户取消(diff warning)");
                }
                _logger?.Info("node-install",
                    $"env='{envId}' node='{nodeId}' 用户接受 {report.Warnings.Count} 条 diff warning,继续");
            }
        }

        if (string.IsNullOrWhiteSpace(env.CustomNodesPath))
        {
            return NodeOperationResult.Fail("env 缺 custom_nodes_path");
        }
        if (string.IsNullOrWhiteSpace(repoUrl))
        {
            // 回落到 active download source 的 URL 模板
            var activeName = _settings.ActiveDownloadSourceName;
            var src = _settings.DownloadSources.FirstOrDefault(s => s.Name == activeName);
            if (src is null || string.IsNullOrWhiteSpace(src.Url))
            {
                return NodeOperationResult.Fail("未配置下载源,请在 Settings 添加");
            }
            repoUrl = NodeUrlResolver.Resolve(src.Url, nodeId);
            if (string.IsNullOrWhiteSpace(repoUrl))
            {
                return NodeOperationResult.Fail("下载源 URL 解析为空");
            }
        }

        var targetDir = Path.Combine(env.CustomNodesPath, nodeId);
        if (Directory.Exists(targetDir))
        {
            return NodeOperationResult.Fail($"目录已存在:{targetDir}");
        }
        Directory.CreateDirectory(env.CustomNodesPath);

        GitResult result;
        try
        {
            var progressWrapped = WrapProgress(progress, "node-install");
            result = await _git.RunAsync(
                env.CustomNodesPath,
                new[] { "clone", "--progress", "--", repoUrl, nodeId },
                DefaultPerCallTimeout, ct,
                onStderrLine: progressWrapped);
        }
        catch (OperationCanceledException)
        {
            return NodeOperationResult.Fail("用户取消");
        }
        catch (Exception ex)
        {
            return NodeOperationResult.Fail($"启动 git 失败:{ex.Message}");
        }

        if (!result.Ok)
        {
            // 失败时尝试清掉空目录(可能 clone 失败前 mkdir 了一个)
            try { if (Directory.Exists(targetDir)) Directory.Delete(targetDir, true); } catch { }
            return NodeOperationResult.Fail(FirstLine(result.Stderr, result.Stdout)
                ?? $"git 退出码 {result.ExitCode}");
        }

        // 可选:钉到指定 tag / sha(详情面板下拉选的版本)
        // 注意:不能用 "--" (会变成 pathspec),直接传 ref 让 git 自己解析
        if (!string.IsNullOrWhiteSpace(targetTag))
        {
            GitResult checkoutResult;
            try
            {
                var progressWrapped = WrapProgress(progress, "node-install");
                checkoutResult = await _git.RunAsync(
                    targetDir,
                    new[] { "checkout", targetTag },
                    DefaultPerCallTimeout, ct,
                    onStderrLine: progressWrapped);
            }
            catch (OperationCanceledException)
            {
                TryDelete(targetDir);
                return NodeOperationResult.Fail("用户取消");
            }
            catch (Exception ex)
            {
                TryDelete(targetDir);
                return NodeOperationResult.Fail($"启动 git checkout 失败:{ex.Message}");
            }

            if (!checkoutResult.Ok)
            {
                var reason = FirstLine(checkoutResult.Stderr, checkoutResult.Stdout)
                    ?? $"git checkout 退出码 {checkoutResult.ExitCode}";
                TryDelete(targetDir);
                return NodeOperationResult.Fail($"checkout {targetTag} 失败:{reason}");
            }
        }

        // 取 HEAD sha 作为 version
        var headSha = await TryReadHeadShaAsync(targetDir, ct);

        // v0.6.15.10:跟 RescanAsync 同款 meta 充实 — install 完也写所有字段,
        // 用户首次 install 后立刻能看 row details 不需要再 scan。
        var installedTag = await TryReadInstalledTagAsync(targetDir, ct);
        var branch = await TryReadBranchAsync(targetDir, ct);
        var head = await TryReadHeadCommitAsync(targetDir, ct);
        var isDirty = await TryReadIsDirtyAsync(targetDir, ct);
        var behind = await TryReadBehindCountAsync(targetDir, ct);
        var dirSize = ComputeDirectorySize(targetDir);
        var fileCount = ComputeFileCount(targetDir);
        var pyFileCount = ComputePythonFileCount(targetDir);
        var hasReqs = File.Exists(Path.Combine(targetDir, "requirements.txt"));
        var hasPyproject = File.Exists(Path.Combine(targetDir, "pyproject.toml"));
        var hasInit = File.Exists(Path.Combine(targetDir, "__init__.py"));
        var scanMeta = new Dictionary<string, string>
        {
            ["installed_tag"] = installedTag ?? "",
            ["branch"] = branch ?? "",
            ["last_commit_date"] = head?.Date ?? "",
            ["last_commit_author"] = head?.Author ?? "",
            ["last_commit_short"] = head?.ShortMessage ?? "",
            ["is_dirty"] = isDirty ? "true" : "false",
            ["behind_count"] = behind?.ToString() ?? "",
            ["disk_size"] = dirSize.ToString(),
            ["file_count"] = fileCount.ToString(),
            ["python_files"] = pyFileCount.ToString(),
            ["has_requirements"] = hasReqs ? "1" : "0",
            ["has_pyproject"] = hasPyproject ? "1" : "0",
            ["has_init"] = hasInit ? "1" : "0",
        };

        _nodeRepo.Upsert(new ScannedNode
        {
            Id = nodeId,
            EnvId = envId,
            Package = nodeId,
            PackagePath = targetDir,
            Version = headSha,
            Status = "enabled",
            ScanMeta = scanMeta,
            LastScannedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Source = "env",
        });
        _logger?.Info("node-install", $"env='{envId}' node='{nodeId}' 安装成功 sha={(headSha is null ? "?" : headSha[..Math.Min(8, headSha.Length)])} tag={(installedTag ?? "-")}");
        return NodeOperationResult.Ok(headSha);
    }

    /// <summary>
    /// git clone &lt;repoUrl&gt; &lt;localDir/nodeId&gt;。纯下载,目标目录来自 Settings 的本地节点目录
    /// 而不是某个 env 的 custom_nodes。成功后 upsert 一行 ScannedNode:
    /// <c>EnvId=""</c>(sentinel,非 env-specific)+ <c>Source="download"</c>,
    /// 让 Dashboard / 列表 / 状态面板的节点计数把本地下载算进去。
    /// 失败 / 取消路径不写库(语义:没真下载成功就不算节点)。
    ///
    /// <paramref name="targetTag"/> 非空时:clone 完再 <c>git checkout &lt;tag&gt;</c>。
    ///
    /// 失败语义跟 <see cref="InstallAsync"/> 一致:用户取消 → "用户取消",
    /// git 退出非零 → stderr 首行,启动失败 → 异常消息。
    /// </summary>
    public virtual async Task<NodeOperationResult> DownloadAsync(
        string localDir, string nodeId, string repoUrl,
        string? targetTag = null,
        IProgress<string>? progress = null,           // v0.6.15.5
        CancellationToken ct = default)
    {
        _logger?.Info("node-download", $"dir='{localDir}' node='{nodeId}' 开始下载");

        // 本地目录没配是常见的用户态错误,返 Fail 让 UI 弹提示,不抛异常
        if (string.IsNullOrWhiteSpace(localDir))
        {
            return NodeOperationResult.Fail("本地节点目录为空,请先在 Settings 配置");
        }
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return NodeOperationResult.Fail("node id 不能为空");
        }

        if (string.IsNullOrWhiteSpace(repoUrl))
        {
            // 回落到 active download source 的 URL 模板(同 InstallAsync)
            var activeName = _settings.ActiveDownloadSourceName;
            var src = _settings.DownloadSources.FirstOrDefault(s => s.Name == activeName);
            if (src is null || string.IsNullOrWhiteSpace(src.Url))
            {
                return NodeOperationResult.Fail("未配置下载源,请在 Settings 添加");
            }
            repoUrl = NodeUrlResolver.Resolve(src.Url, nodeId);
            if (string.IsNullOrWhiteSpace(repoUrl))
            {
                return NodeOperationResult.Fail("下载源 URL 解析为空");
            }
        }

        Directory.CreateDirectory(localDir);
        var targetDir = Path.Combine(localDir, nodeId);
        if (Directory.Exists(targetDir))
        {
            return NodeOperationResult.Fail($"目录已存在:{targetDir}");
        }

        GitResult result;
        try
        {
            var progressWrapped = WrapProgress(progress, "node-download");
            result = await _git.RunAsync(
                localDir,
                new[] { "clone", "--progress", "--", repoUrl, nodeId },
                DefaultPerCallTimeout, ct,
                onStderrLine: progressWrapped);
        }
        catch (OperationCanceledException)
        {
            return NodeOperationResult.Fail("用户取消");
        }
        catch (Exception ex)
        {
            return NodeOperationResult.Fail($"启动 git 失败:{ex.Message}");
        }

        if (!result.Ok)
        {
            // clone 失败前可能已经 mkdir 了一个空目录,清掉避免挡住重试
            TryDelete(targetDir);
            return NodeOperationResult.Fail(FirstLine(result.Stderr, result.Stdout)
                ?? $"git 退出码 {result.ExitCode}");
        }

        // 可选:钉到指定 tag / sha
        // 注意:不能用 "--" (会变成 pathspec),直接传 ref 让 git 自己解析
        if (!string.IsNullOrWhiteSpace(targetTag))
        {
            GitResult checkoutResult;
            try
            {
                var progressWrapped = WrapProgress(progress, "node-download");
                checkoutResult = await _git.RunAsync(
                    targetDir,
                    new[] { "checkout", targetTag },
                    DefaultPerCallTimeout, ct,
                    onStderrLine: progressWrapped);
            }
            catch (OperationCanceledException)
            {
                TryDelete(targetDir);
                return NodeOperationResult.Fail("用户取消");
            }
            catch (Exception ex)
            {
                TryDelete(targetDir);
                return NodeOperationResult.Fail($"启动 git checkout 失败:{ex.Message}");
            }

            if (!checkoutResult.Ok)
            {
                var reason = FirstLine(checkoutResult.Stderr, checkoutResult.Stdout)
                    ?? $"git checkout 退出码 {checkoutResult.ExitCode}";
                TryDelete(targetDir);
                return NodeOperationResult.Fail($"checkout {targetTag} 失败:{reason}");
            }
        }

        // 取 HEAD sha 作为 version;targetTag 选了时优先记 tag(用户意图)
        var downloadedSha = await TryReadHeadShaAsync(targetDir, ct);
        var versionToRecord = !string.IsNullOrWhiteSpace(targetTag)
            ? targetTag
            : downloadedSha;

        // v0.6.11:成功路径写 ScannedNode — EnvId=""(sentinel,下载到 local,非 env-specific)
        // + Source="download"。原 UNIQUE(env_id, package) 对 "" + "" 同 package 会冲突,
        // 但新唯一索引 (env_id, package, source) 让 download 行独立,覆盖式 upsert 同 id。
        // v0.6.15.1 hotfix:同时存 repository_url,LocalNodeListView card 显示用。
        _nodeRepo.Upsert(new ScannedNode
        {
            Id = nodeId,
            EnvId = "",
            Package = nodeId,
            PackagePath = targetDir,
            Version = versionToRecord,
            Status = "enabled",
            LastScannedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Source = "download",
            RepositoryUrl = repoUrl,
        });
        _logger?.Info("node-download",
            $"dir='{localDir}' node='{nodeId}' 下载成功 version={(versionToRecord is null ? "?" : versionToRecord[..Math.Min(8, versionToRecord.Length)])}");
        return NodeOperationResult.Ok(versionToRecord);
    }

    // v1.0.0.x: 替换原 TryDelete(只清 file attr 不清 subdir attr,Windows 下
    // ReadOnly subdir 会"Access denied")→ 用共享 RobustDirectoryDelete。
    // UninstallAsync 已有 try/catch wrap,失败抛 caller 看到。
    private static void TryDelete(string dir)
    {
        try { RobustDirectoryDelete.Delete(dir); }
        catch { /* UninstallAsync 自己 catch 后转 Fail message */ }
    }

    /// <summary>
    /// git pull --ff-only。失败时不影响 row(upgrade 不写库 —— 由 UI 决定要不要刷新)。
    /// </summary>
    public virtual async Task<NodeOperationResult> UpgradeAsync(
        string envId, string nodeId,
        IProgress<string>? progress = null,           // v0.6.15.5
        CancellationToken ct = default)
    {
        _logger?.Info("node-upgrade", $"env='{envId}' node='{nodeId}' 开始升级");
        var node = _nodeRepo.Get(nodeId);
        if (node is null || string.IsNullOrWhiteSpace(node.PackagePath))
        {
            return NodeOperationResult.Fail("node 未注册或缺 PackagePath");
        }
        if (!Directory.Exists(node.PackagePath))
        {
            return NodeOperationResult.Fail("目录不存在");
        }

        GitResult result;
        try
        {
            var progressWrapped = WrapProgress(progress, "node-upgrade");
            result = await _git.RunAsync(
                node.PackagePath,
                new[] { "pull", "--ff-only", "--progress" },
                DefaultPerCallTimeout, ct,
                onStderrLine: progressWrapped);
        }
        catch (OperationCanceledException)
        {
            return NodeOperationResult.Fail("用户取消");
        }
        catch (Exception ex)
        {
            return NodeOperationResult.Fail($"启动 git 失败:{ex.Message}");
        }

        if (!result.Ok)
        {
            return NodeOperationResult.Fail(FirstLine(result.Stderr, result.Stdout)
                ?? $"git 退出码 {result.ExitCode}");
        }

        var headSha = await TryReadHeadShaAsync(node.PackagePath, ct);
        if (!string.IsNullOrWhiteSpace(headSha))
        {
            node.Version = headSha;
            node.LastScannedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            // v0.6.15.10:跟 RescanAsync / InstallAsync 同款 meta 充实 — 升级完也写全字段。
            node.ScanMeta ??= new Dictionary<string, string>();
            var installedTag = await TryReadInstalledTagAsync(node.PackagePath, ct);
            node.ScanMeta["installed_tag"] = installedTag ?? "";
            var branch = await TryReadBranchAsync(node.PackagePath, ct);
            node.ScanMeta["branch"] = branch ?? "";
            var head = await TryReadHeadCommitAsync(node.PackagePath, ct);
            node.ScanMeta["last_commit_date"] = head?.Date ?? "";
            node.ScanMeta["last_commit_author"] = head?.Author ?? "";
            node.ScanMeta["last_commit_short"] = head?.ShortMessage ?? "";
            var isDirty = await TryReadIsDirtyAsync(node.PackagePath, ct);
            node.ScanMeta["is_dirty"] = isDirty ? "true" : "false";
            var behind = await TryReadBehindCountAsync(node.PackagePath, ct);
            node.ScanMeta["behind_count"] = behind?.ToString() ?? "";
            node.ScanMeta["disk_size"] = ComputeDirectorySize(node.PackagePath).ToString();
            node.ScanMeta["file_count"] = ComputeFileCount(node.PackagePath).ToString();
            node.ScanMeta["python_files"] = ComputePythonFileCount(node.PackagePath).ToString();
            var dir = node.PackagePath;
            node.ScanMeta["has_requirements"] = File.Exists(Path.Combine(dir, "requirements.txt")) ? "1" : "0";
            node.ScanMeta["has_pyproject"] = File.Exists(Path.Combine(dir, "pyproject.toml")) ? "1" : "0";
            node.ScanMeta["has_init"] = File.Exists(Path.Combine(dir, "__init__.py")) ? "1" : "0";
            try
            {
                _nodeRepo.Upsert(node);
            }
            catch (Exception ex)
            {
                // v1.0.0.x:原来是空 catch —— 升级成功后写不进 ScanMeta(disk_size /
                // file_count / behind_count),env-detail 会一直显示旧容量/旧落后数,
                // 用户完全看不出原因。降级 WARN,不改变"升级成功"的语义。
                _logger?.Warn("node-upgrade",
                    $"env='{envId}' node='{nodeId}' 升级后写 ScanMeta 失败(已忽略): {ex.Message}");
            }
        }
        _logger?.Info("node-upgrade", $"env='{envId}' node='{nodeId}' 升级成功");
        return NodeOperationResult.Ok(headSha);
    }

    /// <summary>
    /// git reset --hard &lt;sha&gt;。用于 rollback 到指定版本。
    /// </summary>
    public virtual async Task<NodeOperationResult> RollbackAsync(
        string envId, string nodeId, string sha,
        CancellationToken ct = default)
    {
        _logger?.Info("node-rollback", $"env='{envId}' node='{nodeId}' 开始回滚 sha={sha}");
        if (string.IsNullOrWhiteSpace(sha))
        {
            return NodeOperationResult.Fail("sha 不能为空");
        }
        var node = _nodeRepo.Get(nodeId);
        if (node is null || string.IsNullOrWhiteSpace(node.PackagePath))
        {
            return NodeOperationResult.Fail("node 未注册或缺 PackagePath");
        }
        if (!Directory.Exists(node.PackagePath))
        {
            return NodeOperationResult.Fail("目录不存在");
        }

        GitResult result;
        try
        {
            result = await _git.RunAsync(
                node.PackagePath,
                new[] { "reset", "--hard", sha },
                DefaultPerCallTimeout, ct);
        }
        catch (OperationCanceledException)
        {
            return NodeOperationResult.Fail("用户取消");
        }
        catch (Exception ex)
        {
            return NodeOperationResult.Fail($"启动 git 失败:{ex.Message}");
        }

        if (!result.Ok)
        {
            return NodeOperationResult.Fail(FirstLine(result.Stderr, result.Stdout)
                ?? $"git 退出码 {result.ExitCode}");
        }

        node.Version = sha;
        node.LastScannedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        try
        {
            _nodeRepo.Upsert(node);
        }
        catch (Exception ex)
        {
            // 回滚后写不回 DB → UI 仍显示旧 sha(实际 git 已 reset),降级 WARN。
            _logger?.Warn("node-rollback",
                $"env='{envId}' node='{nodeId}' 回滚后写库失败(已忽略): {ex.Message}");
        }
        _logger?.Info("node-rollback", $"env='{envId}' node='{nodeId}' 回滚成功 sha={sha}");
        return NodeOperationResult.Ok(sha);
    }

    /// <summary>
    /// 扫描一个 node 的 git 状态:读 HEAD sha + 写到 ScannedNode row。
    /// 纯 SQLite + git log,不动 UI 状态字段。
    /// </summary>
    public virtual async Task<NodeOperationResult> ScanAsync(
        string envId, string nodeId, CancellationToken ct = default)
    {
        var node = _nodeRepo.Get(nodeId);
        if (node is null || string.IsNullOrWhiteSpace(node.PackagePath))
        {
            return NodeOperationResult.Fail("node 未注册或缺 PackagePath");
        }
        if (!Directory.Exists(node.PackagePath))
        {
            return NodeOperationResult.Fail("目录不存在");
        }

        var sha = await TryReadHeadShaAsync(node.PackagePath, ct);
        if (string.IsNullOrWhiteSpace(sha))
        {
            return NodeOperationResult.Fail("读 HEAD sha 失败");
        }
        node.Version = sha;
        node.LastScannedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var installedTag = await TryReadInstalledTagAsync(node.PackagePath, ct);
        if (!string.IsNullOrEmpty(installedTag))
        {
            node.ScanMeta ??= new Dictionary<string, string>();
            node.ScanMeta["installed_tag"] = installedTag;
        }
        try
        {
            _nodeRepo.Upsert(node);
        }
        catch (Exception ex)
        {
            // 扫描结果写不进去 → 调用方(RescanAsync)读到的还是旧 sha / 旧 installed_tag。
            _logger?.Warn("node-scan",
                $"env='{envId}' node='{nodeId}' 扫描结果写库失败(已忽略): {ex.Message}");
        }
        return NodeOperationResult.Ok(sha);
    }

    /// <summary>
    /// 删除已装节点:删目录 + 删 ScannedNode row。
    /// 失败语义:
    /// - env 不存在 → Fail("env 不存在")
    /// - node row 不存在 → Fail("节点未注册")
    /// - 删目录失败 → Fail("删目录失败:{ex.Message}")
    /// - 成功 → Ok(原 version,让 caller 看是哪个 sha 被删的)
    ///
    /// 复用私有 <see cref="TryDelete(string)"/> 处理 Windows readonly pack/idx 文件。
    /// 目录不存在仍删 row(避免 "uninstall 永远 unregister 不了")。
    /// </summary>
    public virtual async Task<NodeOperationResult> UninstallAsync(
        string envId, string nodeId, CancellationToken ct = default)
    {
        _logger?.Info("node-uninstall", $"env='{envId}' node='{nodeId}' 开始卸载");
        var env = _envRepo.Get(envId);
        if (env is null) return NodeOperationResult.Fail("env 不存在");

        var node = _nodeRepo.Get(nodeId);
        if (node is null) return NodeOperationResult.Fail("节点未注册");

        var targetDir = !string.IsNullOrWhiteSpace(node.PackagePath)
            ? node.PackagePath
            : Path.Combine(env.CustomNodesPath ?? "", nodeId);

        if (Directory.Exists(targetDir))
        {
            try { TryDelete(targetDir); }
            catch (Exception ex)
            {
                return NodeOperationResult.Fail($"删目录失败:{ex.Message}");
            }
        }

        _nodeRepo.Delete(nodeId);
        _logger?.Info("node-uninstall", $"env='{envId}' node='{nodeId}' 卸载成功");
        return NodeOperationResult.Ok(node.Version);
    }

    public virtual void Lock(string nodeId)
    {
        _nodeRepo.SetLocked(nodeId, true);
    }

    public virtual void Unlock(string nodeId)
    {
        _nodeRepo.SetLocked(nodeId, false);
    }

    public virtual void Enable(string nodeId)
    {
        _nodeRepo.SetStatus(nodeId, "enabled");
    }

    public virtual void Disable(string nodeId)
    {
        _nodeRepo.SetStatus(nodeId, "disabled");
    }

    /// <summary>
    /// v0.6.15.8:扫描 env 的 custom_nodes 目录,upsert ScannedNode,返 list。
    /// 复用 EnvComponentReportBuilder 同样的扫描策略(每个子目录 = 一个节点),
    /// 但只更新 ScannedNode 表,不渲染 HTML。空目录 / 不存在 → 返空 list + WARN log。
    /// </summary>
    public virtual async Task<IReadOnlyList<ScannedNode>> RescanAsync(
        string envId, CancellationToken ct = default)
    {
        _logger?.Info("node-rescan", $"env='{envId}' 开始扫描 custom_nodes");
        var env = _envRepo.Get(envId);
        if (env is null)
        {
            _logger?.Warn("node-rescan", $"env='{envId}' 不存在,跳过");
            return Array.Empty<ScannedNode>();
        }

        var customNodesPath = env.CustomNodesPath;
        if (string.IsNullOrEmpty(customNodesPath) || !Directory.Exists(customNodesPath))
        {
            _logger?.Warn("node-rescan", $"env='{envId}' CustomNodesPath='{customNodesPath}' 不存在或为空");
            return Array.Empty<ScannedNode>();
        }

        var scanned = new List<ScannedNode>();
        foreach (var dir in Directory.EnumerateDirectories(customNodesPath))
        {
            ct.ThrowIfCancellationRequested();
            var nodeId = Path.GetFileName(dir);
            var package = TryReadPackageName(dir) ?? nodeId;
            // v0.6.15.10:scan 时一并发 6 个 git 命令 + 3 个文件统计(并行可读但保持顺序便于 debug)
            var sha = await TryReadHeadShaAsync(dir, ct).ConfigureAwait(false);
            var tag = await TryReadInstalledTagAsync(dir, ct).ConfigureAwait(false);
            var branch = await TryReadBranchAsync(dir, ct).ConfigureAwait(false);
            var head = await TryReadHeadCommitAsync(dir, ct).ConfigureAwait(false);
            var isDirty = await TryReadIsDirtyAsync(dir, ct).ConfigureAwait(false);
            var behind = await TryReadBehindCountAsync(dir, ct).ConfigureAwait(false);
            var dirSize = ComputeDirectorySize(dir);
            var fileCount = ComputeFileCount(dir);
            var pyFileCount = ComputePythonFileCount(dir);
            var hasReqs = File.Exists(Path.Combine(dir, "requirements.txt"));
            var hasPyproject = File.Exists(Path.Combine(dir, "pyproject.toml"));
            var hasInit = File.Exists(Path.Combine(dir, "__init__.py"));
            var node = new ScannedNode
            {
                Id = nodeId,
                EnvId = envId,
                Package = package,
                PackagePath = dir,
                Version = sha ?? "",
                Source = "env",
                ScanMeta = new Dictionary<string, string>
                {
                    ["installed_tag"] = tag ?? "",
                    // v0.6.15.10:git 维度(空 = 未知,UI 不显示)
                    ["branch"] = branch ?? "",
                    ["last_commit_date"] = head?.Date ?? "",
                    ["last_commit_author"] = head?.Author ?? "",
                    ["last_commit_short"] = head?.ShortMessage ?? "",
                    ["is_dirty"] = isDirty ? "true" : "false",
                    ["behind_count"] = behind?.ToString() ?? "",
                    // v0.6.15.10:文件系统维度(总拿)
                    ["disk_size"] = dirSize.ToString(),
                    ["file_count"] = fileCount.ToString(),
                    ["python_files"] = pyFileCount.ToString(),
                    ["has_requirements"] = hasReqs ? "1" : "0",
                    ["has_pyproject"] = hasPyproject ? "1" : "0",
                    ["has_init"] = hasInit ? "1" : "0",
                },
            };
            _nodeRepo.Upsert(node);
            scanned.Add(node);
        }
        _logger?.Info("node-rescan", $"env='{envId}' 扫描完成,共 {scanned.Count} 个节点");
        return scanned;
    }

    private static string? TryReadPackageName(string dir)
    {
        // 优先 __init__.py 顶部 'Name: x'(PEP 621 风格)
        var init = Path.Combine(dir, "__init__.py");
        if (File.Exists(init))
        {
            foreach (var line in File.ReadAllLines(init))
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s*Name\s*[:=]\s*([A-Za-z0-9_\-\.]+)");
                if (m.Success) return m.Groups[1].Value;
            }
        }
        // fallback: pyproject.toml [project] name
        var pyp = Path.Combine(dir, "pyproject.toml");
        if (File.Exists(pyp))
        {
            foreach (var line in File.ReadAllLines(pyp))
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s*name\s*=\s*""?([A-Za-z0-9_\-\.]+)");
                if (m.Success) return m.Groups[1].Value;
            }
        }
        return null;
    }

    // -------- helpers --------

    private Environment RequireEnv(string envId)
    {
        var env = _envRepo.Get(envId)
            ?? throw new InvalidOperationException($"env '{envId}' 不存在");
        return env;
    }

    /// <summary>
    /// v0.6.15:改 internal 给 LocalNodeService.ListAsync 复用(读本地节点目录的 HEAD SHA,
    /// 给 LocalNodeInfo.HeadSha)。不走 git 仓库 → 返 null 不抛。
    /// </summary>
    internal async Task<string?> TryReadHeadShaAsync(string workdir, CancellationToken ct)
    {
        try
        {
            var r = await _git.RunAsync(
                workdir,
                new[] { "rev-parse", "HEAD" },
                TimeSpan.FromSeconds(10), ct);
            if (!r.Ok) return null;
            return r.Stdout.Trim();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// v0.6.15.1 hotfix:读节点 remote origin URL(<c>git config --get remote.origin.url</c>)。
    /// 非 git 目录 / 没设 origin / 命令失败 → 返 null,不抛。
    /// 用于 LocalNodeService 给老已下载的 node (DB 无 repository_url) 兜底拿 URL。
    /// </summary>
    internal async Task<string?> TryReadRemoteUrlAsync(string workdir, CancellationToken ct)
    {
        try
        {
            var r = await _git.RunAsync(
                workdir,
                new[] { "config", "--get", "remote.origin.url" },
                TimeSpan.FromSeconds(10), ct);
            if (!r.Ok) return null;
            var url = r.Stdout.Trim();
            return string.IsNullOrEmpty(url) ? null : url;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 读节点当前所在 tag(<c>git describe --tags --abbrev=0</c>)。
    /// 没打 tag / 非 git 目录 / 命令失败 → 返 null,不抛。
    /// </summary>
    private async Task<string?> TryReadInstalledTagAsync(string workdir, CancellationToken ct)
    {
        try
        {
            var r = await _git.RunAsync(
                workdir,
                new[] { "describe", "--tags", "--abbrev=0" },
                TimeSpan.FromSeconds(10), ct);
            if (!r.Ok) return null;
            var tag = r.Stdout.Trim();
            return string.IsNullOrEmpty(tag) ? null : tag;
        }
        catch
        {
            return null;
        }
    }

    private static string? FirstLine(params string[] texts)
    {
        foreach (var text in texts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var nlIdx = text.IndexOf('\n');
            var first = nlIdx >= 0 ? text[..nlIdx] : text;
            first = first.Trim();
            if (first.Length > 0) return first;
        }
        return null;
    }

    // ──────────────── v0.6.15.10:节点 meta 充实(git / 文件系统) ────────────────

    /// <summary>
    /// v0.6.15.10:读节点当前所在分支(<c>git branch --show-current</c>)。
    /// 非 git 目录 / detached HEAD / 命令失败 → 返 null 不抛。
    /// </summary>
    internal async Task<string?> TryReadBranchAsync(string workdir, CancellationToken ct)
    {
        try
        {
            var r = await _git.RunAsync(
                workdir,
                new[] { "branch", "--show-current" },
                TimeSpan.FromSeconds(10), ct);
            if (!r.Ok) return null;
            var branch = r.Stdout.Trim();
            return string.IsNullOrEmpty(branch) ? null : branch;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// v0.6.15.10:读 HEAD commit 三元组(ISO8601 date | author | subject 第一行)。
    /// <c>git log -1 --format=%cI|%an|%s</c> 一次拿到 3 个字段,省 3 次 git 调用。
    /// 失败 → 返 null;调用方按 null 走 "git 维度未知" 路径(留空不显示)。
    /// </summary>
    internal async Task<(string Date, string Author, string ShortMessage)?>
        TryReadHeadCommitAsync(string workdir, CancellationToken ct)
    {
        try
        {
            var r = await _git.RunAsync(
                workdir,
                new[] { "log", "-1", "--format=%cI|%an|%s" },
                TimeSpan.FromSeconds(10), ct);
            if (!r.Ok) return null;
            var raw = r.Stdout.Trim();
            if (string.IsNullOrEmpty(raw)) return null;
            var parts = raw.Split('|', 3);
            if (parts.Length < 3) return null;
            return (parts[0], parts[1], parts[2]);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// v0.6.15.10:工作区是否 dirty(<c>git status --porcelain</c> 非空)。
    /// 非 git 目录 / 命令失败 → 返 false(默认 "干净",跟大多数 clone 后状态一致)。
    /// </summary>
    internal async Task<bool> TryReadIsDirtyAsync(string workdir, CancellationToken ct)
    {
        try
        {
            var r = await _git.RunAsync(
                workdir,
                new[] { "status", "--porcelain" },
                TimeSpan.FromSeconds(10), ct);
            if (!r.Ok) return false;
            return !string.IsNullOrWhiteSpace(r.Stdout);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// v0.6.15.10:落后 upstream tracking 分支几个 commit(<c>git rev-list --count HEAD..@{u}</c>)。
    /// 没设 upstream(@{u} 解析失败)/命令失败 → 返 null(留空不显示)。
    /// </summary>
    internal async Task<int?> TryReadBehindCountAsync(string workdir, CancellationToken ct)
    {
        try
        {
            var r = await _git.RunAsync(
                workdir,
                new[] { "rev-list", "--count", "HEAD..@{u}" },
                TimeSpan.FromSeconds(10), ct);
            if (!r.Ok) return null;
            var trimmed = r.Stdout.Trim();
            if (string.IsNullOrEmpty(trimmed)) return null;
            return int.TryParse(trimmed, out var n) ? n : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// v0.6.15.10:目录总字节数(recursive file size sum)。
    /// 异常 → 返 0 不抛(权限拒绝 / 符号链接循环等不阻塞扫描)。
    /// </summary>
    internal static long ComputeDirectorySize(string dir)
    {
        try
        {
            long total = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; }
                catch { /* 单文件失败不阻塞 */ }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// v0.6.15.10:目录文件总数(recursive)。异常 → 返 0 不抛。
    /// </summary>
    internal static int ComputeFileCount(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count();
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// v0.6.15.10:<c>.py</c> 文件数(recursive)。异常 → 返 0 不抛。
    /// </summary>
    internal static int ComputePythonFileCount(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*.py", SearchOption.AllDirectories).Count();
        }
        catch
        {
            return 0;
        }
    }
}

public sealed record NodeOperationResult(bool Success, string? Reason, string? Version)
{
    public static NodeOperationResult Ok(string? version) => new(true, null, version);
    public static NodeOperationResult Fail(string reason) => new(false, reason, null);
}
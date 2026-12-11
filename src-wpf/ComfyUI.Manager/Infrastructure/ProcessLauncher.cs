using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Infrastructure;

/// <summary>
/// ProcessLauncher:直接 Process.Start 拉 ComfyUI,把 stdout/stderr 写到
/// logs/&lt;env-id&gt;.log 文件,并维护 process_state + environments 状态表。
///
/// 替代了 M5.1 的 PythonLauncher / ServiceConnection 思路 —— WPF 不再依赖
/// 任何 Python control service,每个 env 各自独立启停。
/// </summary>
public sealed class ProcessLauncher : IDisposable
{
    private readonly string _projectRoot;
    private readonly SqliteConnectionFactory _dbFactory;
    private readonly EnvironmentRepository _envRepo;
    private readonly ProcessStateRepository _processStateRepo;
    private readonly AppLogger? _logger;
    /// <summary>
    /// 构造期启动超时快照(秒)。v1.0.0.x (2026-11-05) 起**只**用作兜底:
    /// StartEnvAsync 优先用启动那一刻从磁盘 reload 的
    /// <c>Settings.ComfyUiStartupTimeoutSeconds</c>。
    /// </summary>
    private readonly int _startupTimeoutSeconds;
    /// <summary>
    /// v0.6.7.2 构造期 locale 快照。v1.0.0.x (2026-11-05) 起**只**用作兜底:
    /// StartEnvAsync 优先用启动那一刻从磁盘 reload 的 <c>Settings.ComfyUiLocale</c>
    /// (用户在 Settings 页改完保存后立即生效,不必重启本程序)。
    /// </summary>
    private readonly string _comfyUiLocale;
    /// <summary>
    /// v0.6.7.3 构造期 models 目录快照。v1.0.0.x (2026-11-05) 起**只**用作兜底:
    /// StartEnvAsync 优先用启动那一刻从磁盘 reload 的 <c>Settings.DefaultModelsDirectory</c>
    /// (用户在 Settings 页改了模型目录,下一次启动 env 立刻按新目录重建 junction)。
    /// </summary>
    private readonly string _modelsDirectory;
    private readonly JunctionLinker _linker;
    /// <summary>
    /// v0.6.12 构造期日志父目录快照(Settings.LogDirectory,空则 projectRoot)。
    /// v1.0.0.x (2026-11-05) 起**只**用作兜底 —— 实际生效值由
    /// <see cref="ResolveLogsDir"/> 跟随磁盘上的 settings.inf 实时解析。
    /// </summary>
    private readonly string _logsDirFallback;
    /// <summary><see cref="ResolveLogsDir"/> 的并发保护(多个 env 的日志 reader 线程同时写)。</summary>
    private readonly object _logsDirGate = new();
    /// <summary>当前生效的日志父目录(由 <see cref="ResolveLogsDir"/> 维护)。</summary>
    private string _logsDirEffective;
    /// <summary>上次探测 settings.inf 的时间(UTC),用于限流。</summary>
    private DateTime _logsDirProbedAtUtc = DateTime.MinValue;
    /// <summary>上次看到的 settings.inf 修改时间(UTC);变化 ⇒ 重新 Load。初值 = 未读过。</summary>
    private DateTime _logsDirStampUtc = DateTime.MinValue;
    /// <summary>settings.inf 路径(首次使用时解析,避免构造期就建 config 目录)。</summary>
    private string? _settingsInfPathCache;
    /// <summary>
    /// 日志目录 mtime 探测的最小间隔。<see cref="LogFilePath"/> 是
    /// <see cref="EnvLogRolloverWriter"/> 每一行日志都会调的路径解析器,
    /// 不能每行 stat 一次文件。
    /// </summary>
    private static readonly TimeSpan LogsDirProbeInterval = TimeSpan.FromSeconds(2);
    private readonly NodeStartupErrorDetector? _startupErrorDetector;  // v0.6.15.7: scan captured startup lines for failed node imports
    private readonly NodeRepository? _nodeRepo;  // v0.6.15.7: write ScanMeta["load_error"] on detected failed nodes
    // v1.0.0.x (2026-11-05):写 ComfyUI locale 的落盘器。无状态,构造期建一次。
    private readonly ComfySettingsWriter _comfySettingsWriter = new();
    private readonly Dictionary<string, ProcessEntry> _running = new();
    private readonly object _runningLock = new();
    private bool _disposed;

    public ProcessLauncher(
        string projectRoot,
        SqliteConnectionFactory dbFactory,
        EnvironmentRepository envRepo,
        ProcessStateRepository processStateRepo,
        AppLogger? logger = null,
        int comfyUiStartupTimeoutSeconds = 600,
        string comfyUiLocale = "",
        string modelsDirectory = "",
        JunctionLinker? linker = null,
        string? logsDir = null,
        NodeStartupErrorDetector? startupErrorDetector = null,
        NodeRepository? nodeRepo = null)
    {
        _projectRoot = projectRoot;
        _dbFactory = dbFactory;
        _envRepo = envRepo;
        _processStateRepo = processStateRepo;
        _logger = logger;
        // v0.6.7.1: <=0 视作没配置,回落 600。
        _startupTimeoutSeconds = comfyUiStartupTimeoutSeconds > 0 ? comfyUiStartupTimeoutSeconds : 600;
        // v0.6.7.2: 空 = 不动 ComfyUI 配置(让 ComfyUI 用自身默认);非空就启动前写进
        // <comfyui-root>/user/default/comfy.settings.json 的 Comfy.Locale。
        _comfyUiLocale = comfyUiLocale ?? "";
        // v0.6.7.3 + v0.6.11+ T2:用户配置的全局 models 目录(env-create 时 junction,
        // env-start 时检查并重建)。空 = 不动 models 目录(走独立布局)。
        _modelsDirectory = modelsDirectory ?? "";
        // 默认 real,App 端不传也跑得动;测试可注入 RecordingJunctionLinker。
        _linker = linker ?? new JunctionLinker();
        // v0.6.12: Settings.LogDirectory (Logs 父目录) — null = 用 projectRoot。
        // AppLogger.OperationLogPath 会自己加 Logs 子目录。
        // v1.0.0.x (2026-11-05):降级为兜底值,实际值见 ResolveLogsDir()。
        _logsDirFallback = (logsDir ?? projectRoot).TrimEnd('\\', '/');
        _logsDirEffective = _logsDirFallback;
        // v0.6.15.7: 启动错误检测。null = 老行为(不扫描)。必须两参都给才生效
        // (detector 单飞无 repo → 报找不到节点;repo 单飞无 detector → 无事可做)。
        _startupErrorDetector = startupErrorDetector;
        _nodeRepo = nodeRepo;
    }

    public string ProjectRoot => _projectRoot;

    /// <summary>
    /// v0.6.7.1: 实际生效的启动就绪超时(秒)。对外暴露方便 App / 测试诊断。
    /// </summary>
    public int StartupTimeoutSeconds => _startupTimeoutSeconds;

    /// <summary>
    /// v0.6.17.3:per-env operation log 路径 — 子目录布局
    /// <c>{logsDir}/logs/env/{sanitized envName}/{yyyy-MM-dd}.log</c>。
    ///
    /// 历史:
    /// - v0.6.7.1: <c>{logsDir}/logs/{env-id}.log</c>(单文件,无滚动)
    /// - v0.6.12:  <c>{logsDir}/Logs/operation-{envName}-{date}.log</c>(平面 + 按日切)
    /// - v0.6.17.3: 子目录 <c>{logsDir}/logs/env/{envName}/{date}.log</c>(用户原话:
    ///   "日志目录更改为 logs\env\环境名称\当前日期.log")
    ///
    /// <paramref name="envId"/> 保留参数是向后兼容 —— 当前实现只用 envName。
    /// <paramref name="date"/> 默认 = DateTime.Now(本地时区;测试可显式传固定值)。
    ///
    /// <para>v1.0.0.x (2026-11-05):父目录走 <see cref="ResolveLogsDir"/>,跟随 Settings
    /// 里的日志目录改动(改完不必重启程序)。</para>
    /// </summary>
    public string LogFilePath(string envName, string envId, DateTime? date = null)
    {
        var d = date ?? DateTime.Now;
        return AppLogger.OperationLogPath(envName, d, ResolveLogsDir());
    }

    /// <summary>
    /// v1.0.0.x (2026-11-05):当前生效的「Logs 父目录」。
    ///
    /// <para>定位:locale(<c>_comfyUiLocale</c>)/ models(<c>_modelsDirectory</c>)两次
    /// 「设置页改了不生效」之后统一定调 —— <see cref="ProcessLauncher"/> 是 App 级长生存期
    /// 服务(App 启动构造一次,永不重建),**不得**把 Settings 值冻结在构造期。
    /// 这里改成跟随磁盘上的 settings.inf:用户在 Settings 页改了日志目录,下一次写日志
    /// 就落到新目录。</para>
    ///
    /// <para><b>为什么不是每次调用都 Load</b>:<see cref="LogFilePath"/> 是
    /// <see cref="EnvLogRolloverWriter"/> **每一行日志**都会调用的路径解析器
    /// (ComfyUI 输出可达每秒数十行),每行读一次 settings 不可接受。所以:</para>
    /// <list type="number">
    ///   <item>最多每 <see cref="LogsDirProbeInterval"/> 探测一次;</item>
    ///   <item>探测手段是 settings.inf 的 mtime(一次 stat,微秒级);</item>
    ///   <item>mtime 没变直接返回缓存值;用户点保存会重写文件 ⇒ mtime 变 ⇒ 重新 Load。</item>
    /// </list>
    ///
    /// <para><b>失败语义</b>:stat 失败 / 解析失败都**沿用当前值**并留日志,
    /// 绝不因此把日志写丢或抛异常打断 env 输出读取。</para>
    /// </summary>
    private string ResolveLogsDir()
    {
        var nowUtc = DateTime.UtcNow;
        lock (_logsDirGate)
        {
            if (nowUtc - _logsDirProbedAtUtc < LogsDirProbeInterval) return _logsDirEffective;
            _logsDirProbedAtUtc = nowUtc;

            DateTime stamp;
            try
            {
                stamp = File.GetLastWriteTimeUtc(SettingsInfPath);
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                _logger?.Info("settings",
                    $"读 settings.inf 时间戳失败,沿用当前日志目录 '{_logsDirEffective}': "
                    + $"{ex.GetType().Name}: {ex.Message}");
                return _logsDirEffective;
            }

            if (stamp == _logsDirStampUtc) return _logsDirEffective;
            _logsDirStampUtc = stamp;

            try
            {
                var settings = new SettingsRepository(new LocalDataPaths(_projectRoot)).Load();
                _logsDirEffective = ResolveLogsDirFromSettings(settings);
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                or ArgumentException)
            {
                _logger?.Warn("settings",
                    $"重读日志目录失败,沿用当前值 '{_logsDirEffective}': "
                    + $"{ex.GetType().Name}: {ex.Message}");
            }

            return _logsDirEffective;
        }
    }

    /// <summary>
    /// v1.0.0.x (2026-11-05):启动就绪超时的取值规则 ——
    /// 磁盘上的 <c>Settings.ComfyUiStartupTimeoutSeconds</c> &gt; 0 就用它,
    /// 否则回落构造期快照。抽成静态方法是为了可单测(真正的等待行为没法在单测里跑完)。
    /// </summary>
    internal static int ResolveStartupTimeoutSeconds(Settings? settings, int ctorFallback)
        => settings is not null && settings.ComfyUiStartupTimeoutSeconds > 0
            ? settings.ComfyUiStartupTimeoutSeconds
            : ctorFallback;

    /// <summary>
    /// 与 <c>App.xaml.cs</c> 启动时的推导保持一致:非空(绝对直接用 / 相对按
    /// <see cref="_projectRoot"/> 解析),空则回落构造期值。
    /// </summary>
    private string ResolveLogsDirFromSettings(Settings settings)
    {
        var configured = settings.LogDirectory;
        if (string.IsNullOrWhiteSpace(configured)) return _logsDirFallback;

        var trimmed = configured.Trim();
        var resolved = Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.Combine(_projectRoot, trimmed);
        return resolved.TrimEnd('\\', '/');
    }

    /// <summary>settings.inf 路径 —— 首次使用时解析(<see cref="LocalDataPaths"/> 构造会建目录)。</summary>
    private string SettingsInfPath
        => _settingsInfPathCache ??= new LocalDataPaths(_projectRoot).SettingsInfFile;

    public bool IsRunning(Environment env)
    {
        lock (_runningLock)
        {
            return _running.ContainsKey(env.Id);
        }
    }

    public IReadOnlyList<string> RunningEnvIds
    {
        get
        {
            lock (_runningLock)
            {
                return _running.Keys.ToArray();
            }
        }
    }


    /// <summary>
    /// 启动一个 env。返回时进程已就绪(port 已 listen)、process_state 已写入、
    /// environments.status 已被设为 "running"。
    ///
    /// 抛出:
    /// - ArgumentException:env 缺关键字段(VenvPath / Port 等)
    /// - InvalidOperationException:env 已运行、main.py 找不到
    /// - TimeoutException:配置的超时时间内未就绪(端口未 listen 且未见就绪日志行,进程会被 kill)
    /// - ServiceLaunchException:Process.Start 失败 / 返回 null / 进程提前退出
    /// </summary>
    public Task StartEnvAsync(Environment env, CancellationToken ct = default)
        => StartEnvAsync(env, stageProgress: null, logProgress: null, ct);

    /// <summary>
    /// 重载:带 stage + log progress 报告。
    /// stageProgress 在 3 个里程碑被调用(激活本地环境 / 在环境中启用 / 完成),
    /// logProgress 在每行 stdout/stderr 被调用。
    /// </summary>
    public async Task StartEnvAsync(
        Environment env,
        IProgress<string>? stageProgress,
        IProgress<string>? logProgress,
        CancellationToken ct = default)
    {
        if (env is null) throw new ArgumentNullException(nameof(env));
        if (_disposed) throw new ObjectDisposedException(nameof(ProcessLauncher));

        lock (_runningLock)
        {
            if (_running.ContainsKey(env.Id))
            {
                throw new InvalidOperationException(
                    $"env '{env.Name}' 已在运行中");
            }
        }

        _logger?.Info("env-start", $"env='{env.Name}' 开始启动 port={env.Port}");
        // v0.6.12:per-env 生命周期事件。ComfyUI stdout 只有进程起来了才有输出,
        // 「开始启动」之前这一段用户看不到 — 这里补一行。
        _logger?.WriteOperation(env.Name, $"[env-start] spawning comfui port={env.Port}");

        try
        {
            stageProgress?.Report("stage:激活本地环境");

            // Settings 提前到这(load 一次,Forge / OpenVoice 共享)。
            var settings = new SettingsRepository(new LocalDataPaths(_projectRoot)).Load();
            var (pythonExe, (entryFile, entryArgs)) = BuildStartCommand(env, settings, _projectRoot);

            var port = env.Port
                ?? throw new ArgumentException(
                    $"env '{env.Name}' 未配置 Port", nameof(env));

            if (IsPortInUse("127.0.0.1", port))
            {
                // 🔴 v1.0.0.x (2026-11-03)最终评审 M-3:带上结构化的「端口冲突」标记。
                //   判定方读 IsPortConflict,**不再**匹配消息里的「被占用」三个字
                //   ⇒ 这句文案将来被本地化 / 改写也不会让错误分流静默失效。
                throw new ServiceLaunchException(
                    $"端口 {port} 已被占用,无法启动 env '{env.Name}'", port);
            }

            // v0.6.7.3 + v0.6.11+ T2:启动前检查并重建 Models junction(改 DefaultModelsDirectory 后自动生效)。
            // 失败仅 INFO 日志,不阻塞启动 —— ComfyUI 跑得起来,只是 models 共享不生效。
            // v1.0.0 T5:comfyuiRoot 改从 BuildStartCommand 的 entryFile 派生(<envRoot>/<entryScript>
            // → Path.GetDirectoryName = <envRoot>),而不是老 ResolveMainPy 返回的 <envRoot>/ComfyUI/main.py。
            //
            // 🔴 v1.0.0.x (2026-11-05):目标目录取**刚 reload 的 settings.DefaultModelsDirectory**,
            //   不再用构造期快照 _modelsDirectory。launcher 只在 App 启动时构造一次(App.xaml.cs),
            //   用户改完 Settings 点保存**不会**重建 launcher ⇒ 老代码一直拿启动那一刻的目录,
            //   新目录的 junction 永远建不出来(和 locale「设了不生效」是同一类根因)。
            try
            {
                var comfyUiRootForModels = Path.GetDirectoryName(entryFile)!;
                await EnsureModelsJunctionAsync(
                    comfyUiRootForModels, ct, settings.DefaultModelsDirectory);
            }
            catch (Exception ex)
            {
                _logger?.Info("env-start", $"Models junction 检查失败(继续启动): {ex.Message}");
            }

            // v0.6.7.2 / v1.0.0.x (2026-11-05): 写 ComfyUI UI locale 到
            // <comfyui-root>/user/default/comfy.settings.json。ComfyUI 不接 --lang CLI 参数 ——
            // 只能改这个 json。失败不阻塞启动(用户能看到默认英文),但**必须 WARN 留痕**。
            //
            // 🔴 两处修正(用户 2026-11-05 反馈「界面设了语言,部署的 ComfyUI 没变」):
            //   ① locale 取**刚 reload 的 settings.ComfyUiLocale**,不再用构造期快照的
            //      _comfyUiLocale。launcher 只在 App 启动时构造一次(App.xaml.cs),
            //      用户改完 Settings 点保存**不会**重建 launcher ⇒ 老代码读的永远是
            //      启动那一刻的值 —— 这就是「设了不生效」的根因。
            //   ② 写入路径交给 ApplyComfyUiLocale 统一解析(<envRoot>/ComfyUI 而不是
            //      <envRoot>):和 MainViewModel「打开 comfy.settings.json」用的是同一个
            //      解析器,否则两边指向不同文件,一个写一个读,永远对不上。
            if (!string.IsNullOrWhiteSpace(settings.ComfyUiLocale))
            {
                var effectiveLocale = settings.ComfyUiLocale.Trim();
                try
                {
                    var target = ApplyComfyUiLocale(env, effectiveLocale);
                    _logger?.Info("env-start",
                        $"写入 ComfyUI locale={effectiveLocale} → {target}");
                }
                catch (Exception ex)
                {
                    // 不阻塞启动,但不能再是 INFO(用户会以为写成功)。
                    _logger?.Warn("env-start",
                        $"写 ComfyUI locale={effectiveLocale} 失败(继续启动,ComfyUI 会用自身默认语言): "
                        + $"{ex.GetType().Name}: {ex.Message}");
                    // 让「脚本化启动」(MCP env_start / 自动化)也能拿到失败原因,
                    // 而不是只在日志里留一行 —— 进度面板本来就在展示启动阶段。
                    stageProgress?.Report($"warning:写入 ComfyUI 界面语言失败({effectiveLocale}): {ex.Message}");
                }
            }

            var logPath = LogFilePath(env.Name, env.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                // v1.0.0.x (2026-12-10): 模块 / node 模式用自己的工作目录
                // (脚本模式下 = 入口脚本所在目录,行为不变)。
                WorkingDirectory = ResolveWorkingDirectory(env, settings, _projectRoot, entryFile),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                // v1.0.0.x (2026-09-01) T23a:中文 Windows sys.stdout encoding 默认 GBK,
                // Python 错误消息 UTF-8 字符串 emit GBK bytes → .NET 端按 GBK 解码后写入
                // UTF-8 日志文件 → mojibake。修法:Python 端用 UTF-8(stdout) + .NET 端按 UTF-8
                // 解码(两路并修)。镜像 PythonInterpreterValidator.cs:39-40(已用此 pattern)。
                // 跟 T21 PYTHONUTF8=1 互补 —— 后者修 file I/O(PEP 540),PYTHONIOENCODING
                // 修 stdout/stderr。两 env var 都设 = 完整 UTF-8 chain。
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            // v1.0.0.x (2026-12-10): 模块模式 —— entryFile 是 "-m" 标记,
            // 真正要跑的是 `python -m <module> <args>`;node 模式 —— entryFile 是
            // 脚本路径,exe 已经是 node,参数照旧追加在脚本后面。
            if (string.Equals(entryFile, ModuleEntryMarker, StringComparison.Ordinal))
            {
                psi.ArgumentList.Clear();
                psi.ArgumentList.Add(ModuleEntryMarker);
                foreach (var token in entryArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    psi.ArgumentList.Add(token);
                }
            }
            else
            {
                psi.ArgumentList.Add(entryFile);
                // entryArgs 是一段命令行参数(包含 {port} 已替换的 --port / --listen / UserExtraArgs),
                // 用 ArgumentList.Add 拆分 — 但里面 --preview-method auto 是两个独立 token,所以原样
                // 用空格分隔字符串追加到 ArgumentList。ProcessStartInfo.ArgumentList 会按空格拆。
                foreach (var token in entryArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    psi.ArgumentList.Add(token);
                }
            }
            psi.EnvironmentVariables["PYTHONPATH"] =
                $"{_projectRoot};{Path.Combine(_projectRoot, "src")}";
            // v1.0.0.x (2026-09-01) T23a:PYTHONIOENCODING=utf-8 修 Python stdout/stderr
            // 默认 GBK → UTF-8 编码,跟 .NET 端 StandardOutputEncoding=UTF8 配对。
            // 跟 T21 PYTHONUTF8=1 互补。
            foreach (var kvp in PythonEncodingEnvironmentVariables())
            {
                psi.EnvironmentVariables[kvp.Key] = kvp.Value;
            }

            // v1.0.0.x (2026-12-10): 模板自定义环境变量 ——
            // 让 Node 工具把自己的子进程指向本 env 的 venv
            // (例:MUSICSPLIT_PYTHON={python} → 网关拉起引擎时用模板 venv 的 python)。
            foreach (var kvp in ResolveTemplateEnvVars(env, settings, _projectRoot))
            {
                psi.EnvironmentVariables[kvp.Key] = kvp.Value;
            }

            // v1.0.0.x (2026-08-29):Forge env 启动时附加 env vars,目前只
            // SD_WEBUI_RESTARTING=1 禁用 webui.py 启动后自动打开浏览器 —
            // 用户原话:"他启动后自动打开网页,在这里我们不推荐"。
            // 机制:Forge webui.py 检查 `os.getenv('SD_WEBUI_RESTARTING') != '1'`
            // (A1111 upstream PR #11037 引入的官方机制,原本为 restart 场景,
            // Forge fork 把它扩展到所有启动场景),env var 是 "1" → 跳过整段
            // auto_launch_browser 逻辑 → 不会弹浏览器。用户要用浏览器时
            // 通过我们 app 的 OpenBrowser 按钮(走 BrowserLauncher Chrome fallback)
            // 手动打开,避免 webui.py 自动弹打扰。
            foreach (var kvp in ForgeExtraEnvironmentVariables(env))
            {
                psi.EnvironmentVariables[kvp.Key] = kvp.Value;
            }
            foreach (var kvp in OpenVoiceExtraEnvironmentVariables(env))
            {
                psi.EnvironmentVariables[kvp.Key] = kvp.Value;
            }

            Process? process = null;
            try
            {
                process = Process.Start(psi);
            }
            catch (Exception ex)
            {
                throw new ServiceLaunchException(
                    $"无法启动 python 进程: {ex.Message}", ex);
            }

            if (process is null)
            {
                throw new ServiceLaunchException(
                    $"Process.Start 返回 null(env '{env.Name}')");
            }

            stageProgress?.Report("stage:在环境中启用");

            var entry = new ProcessEntry(process, env.Name, logPath, env.TemplateKind);
            lock (_runningLock)
            {
                _running[env.Id] = entry;
            }

            // 后台 reader + Exited 监听 —— 必须在 WaitForPort 之前挂上,
            // 否则端口 listen 后 stdout 早就写到 pipe 里会丢。
            AttachStdoutReader(entry, logProgress);
            AttachStderrReader(entry, logProgress);
            AttachExitedHandler(env.Id, env.Name, entry);

            try
            {
                // v0.6.7.1: 就绪 = 端口 listen 或 stdout 出现就绪行,任一先到即可。
                // v1.0.0.x (2026-11-05):超时取**刚 reload 的** Settings 值(>0 才用),
                // 否则回落构造期快照 —— 用户在 Settings 改超时后不必重启程序。
                var timeout = TimeSpan.FromSeconds(
                    ResolveStartupTimeoutSeconds(settings, _startupTimeoutSeconds));
                // v1.0.0.x (2026-09-02) T31:Whisper CLI 模板已下线,删 WaitForCliCompletionAsync
                // 分支 — 所有 6 个剩 built-in 都走 HTTP port probe + WaitForReadyAsync。
                await WaitForReadyAsync(entry, "127.0.0.1", port, timeout, ct);
            }
            catch (Exception ex)
            {
                // 没就绪:kill 进程、清空状态、清理 _running
                // v1.0.0.x:原来是裸 catch —— 先记一条 WARN 再原样上抛,便于区分
                // 「端口没等到(超时)」和「WaitForReadyAsync 自身异常」。
                _logger?.Warn("env-start",
                    $"env='{env.Name}' 等待就绪失败,回滚启动: {ex.GetType().Name}: {ex.Message}");
                TryKillProcessTree(process);
                lock (_runningLock)
                {
                    _running.Remove(env.Id);
                }
                throw;
            }

            stageProgress?.Report("stage:完成");

            // v0.6.15.7:5s grace 让 ComfyUI 吐完 startup import errors,再扫描。
            // 不阻塞 StartEnvAsync 返回 — 用户看到「完成」即可操作 UI;
            // ScanMeta 写入异步在后台跑(几行 DB write,可接受)。
            // 两参都给才生效:detector 单飞无 repo 写不进去,repo 单飞无 detector 无事可做。
            if (_startupErrorDetector is not null && _nodeRepo is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), ct);
                        List<string> snapshot;
                        lock (entry.StartupLines)
                        {
                            snapshot = new List<string>(entry.StartupLines);
                        }
                        var errors = _startupErrorDetector.Parse(snapshot);
                        if (errors.Count == 0) return;
                        foreach (var err in errors)
                        {
                            // 用 env_id 跟 id 组合查(同一节点在多 env 都有 ScanMeta 副本)。
                            // 这里 Get(err.PackageName) 是按 id 查 — node id 在不同 env 共享同一 id
                            // (Source="env" 行 id = 节点目录名),不区分 env 写到任意一行足够让 UI 看到。
                            var node = _nodeRepo.Get(err.PackageName);
                            // v0.6.15.7 T9:package name ≠ node id 时 fallback(import error
                            // 报的是 package name,不是 dir name);若无 env scope(legacy 路径)则跳过。
                            if (node is null && env is not null)
                            {
                                node = _nodeRepo.GetByPackageName(env.Id, err.PackageName);
                            }
                            if (node is null)
                            {
                                _logger?.Info("node-startup-fail-skip",
                                    $"package '{err.PackageName}' 不在 env '{env?.Id ?? "?"}' 的节点表里,跳过");
                                continue;
                            }
                            node.ScanMeta ??= new Dictionary<string, string>();
                            node.ScanMeta["load_error"] = err.ErrorMessage;
                            try
                            {
                                _nodeRepo.Upsert(node);
                            }
                            catch (Exception ex)
                            {
                                // v1.0.0.x:原来是空 catch —— 写库失败会让 env-detail 的
                                // 「加载失败」红 badge 静默消失,排查时完全无线索。降级为
                                // WARN:不影响 env 启动(只是 UI 少了标记),但日志里查得到。
                                _logger?.Warn("node-startup-fail",
                                    $"写 load_error 到节点 '{err.PackageName}' 失败(已忽略): {ex.Message}");
                            }
                        }
                        _logger?.Info("node-startup-fail",
                            $"env='{env.Name}' 检测到 {errors.Count} 个加载失败节点:{string.Join(", ", errors.Select(e => e.PackageName))}");
                    }
                    catch (TaskCanceledException) { }
                    catch (Exception ex)
                    {
                        _logger?.Info("node-startup-fail", $"扫描 startup 失败(忽略): {ex.Message}");
                    }
                });
            }

            // 成功路径:写 process_state + environments
            var now = DateTime.UtcNow;
            _processStateRepo.Upsert(new ProcessState
            {
                EnvId = env.Id,
                Pid = process.Id,
                Port = port,
                StartedAt = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            });

            // 更新 env row(用最新状态,避免覆盖其它字段)
            var fresh = _envRepo.Get(env.Id) ?? env;
            fresh.Status = "running";
            fresh.Pid = process.Id;
            try
            {
                _envRepo.Upsert(fresh);
            }
            catch
            {
                // env row 写失败不致命 —— 进程已启动,后续 reload 也能查到 process_state
            }
            _logger?.Info("env-start", $"env='{env.Name}' 启动成功 pid={process.Id} port={port}");
        }
        catch (Exception ex)
        {
            // v1.0.0.x #711 followup:catch 块原 reuse stage 0 label "stage:激活本地环境"
            // 导致 StartEnvAsync_WithStageProgress_ReportsAllStages test 看到 2x 同 label
            // (1x 来自 line 169 try block + 1x 来自这里),失败路径没有专属 label。
            // 改用 "stage:失败" 区分 happy-path stage 0/1/2。
            stageProgress?.Report("stage:失败");
            logProgress?.Report($"[error] {ex.Message}");
            _logger?.Error("env-start", $"env='{env.Name}' 启动失败", ex);
            throw;
        }
    }

    /// <summary>
    /// 停止一个 env。先 CloseMainWindow 优雅退出,等待 timeoutSeconds,
    /// 超时则 kill 整棵进程树。
    ///
    /// 即使 env 在 _running 中找不到(可能进程已意外退出),也会清掉
    /// process_state 行。
    /// </summary>
    public async Task StopEnvAsync(Environment env, int timeoutSeconds = 3,
        CancellationToken ct = default)
    {
        if (env is null) throw new ArgumentNullException(nameof(env));
        if (_disposed) throw new ObjectDisposedException(nameof(ProcessLauncher));

        _logger?.Info("env-stop", $"env='{env.Name}' 停止请求 timeout={timeoutSeconds}s");

        ProcessEntry? entry;
        lock (_runningLock)
        {
            _running.TryGetValue(env.Id, out entry);
            _running.Remove(env.Id);
        }

        if (entry is not null)
        {
            var process = entry.Process;
            try
            {
                if (!process.HasExited)
                {
                    try { process.CloseMainWindow(); } catch { }
                    using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    shutdownCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                    try
                    {
                        await process.WaitForExitAsync(shutdownCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // 超时,fall through to kill
                    }
                }
            }
            catch { }

            if (!process.HasExited)
            {
                TryKillProcessTree(process);
            }
            try { process.Dispose(); } catch { }
        }

        // 清理状态:process_state + env row
        try { _processStateRepo.Delete(env.Id); }
        catch (Exception ex)
        {
            // 删 process_state 失败:进程已死,残留行由下次启动的 EnvStartupReconciler
            // 清掉;但留痕方便排查"为什么重启后还显示 running"。
            _logger?.Warn("env-stop", $"env='{env.Name}' 删除 process_state 失败(已忽略): {ex.Message}");
        }
        try
        {
            var fresh = _envRepo.Get(env.Id) ?? env;
            fresh.Status = "stopped";
            fresh.Pid = null;
            _envRepo.Upsert(fresh);
        }
        catch (Exception ex)
        {
            // 🔴 不能静默:写库失败 → DB 里 env.Status 永远停在 "running",
            // 用户看到「运行中」但进程已死,只能重启 app 才能清掉。
            _logger?.Warn("env-stop",
                $"env='{env.Name}' 回写 status=stopped 失败(DB 可能仍显示 running): {ex.Message}");
        }

        _logger?.Info("env-stop", $"env='{env.Name}' 已停止");
        // v0.6.12:per-env 生命周期事件。stdout/stderr reader 会在 exit 时写一行,
        // 但那是 reader 线程异步写入;用户主动 Stop 时 UI 反馈先到这里 — 写一行立刻看到。
        _logger?.WriteOperation(env.Name, "[env-stop] stopped");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        List<ProcessEntry> toKill;
        lock (_runningLock)
        {
            toKill = _running.Values.ToList();
            _running.Clear();
        }

        foreach (var entry in toKill)
        {
            try { TryKillProcessTree(entry.Process); } catch { }
            try { entry.Process.Dispose(); } catch { }
        }
    }

    // -------- internals --------

    /// <summary>
    /// v1.0.0.x (2026-11-05):ComfyUI 安装根(= <c>main.py</c> 所在目录)。
    ///
    /// <para>🔴 <b>全项目唯一解析器</b>:启动写 locale(<see cref="ProcessLauncher"/>)
    /// 与「打开 comfy.settings.json」(<c>MainViewModel</c>)必须用同一规则,否则
    /// 一个写 A 文件、一个开 B 文件 ⇒ 用户设了语言却看不到变化。</para>
    ///
    /// <para><b>规则</b>:优先用 env 上持久化的 <see cref="Environment.ComfyuiSource"/>
    /// (env-create / 扫描入库时记录的 ComfyUI 源码根 —— 老数据在 shared 布局下它跟
    /// <c>RootPath</c> 不同);未记录时按 v1.0.0 T4 的目录约定派生:</para>
    /// <list type="bullet">
    ///   <item>入口脚本<b>就在</b> env 根下(<c>ComfyUITemplate</c> 这种平铺布局)
    ///         ⇒ 用 env 根;</item>
    ///   <item>入口脚本在子目录里(<c>&lt;envRoot&gt;/ComfyUI/main.py</c>)⇒ 用那个子目录。</item>
    /// </list>
    /// </summary>
    /// <param name="env">目标 env。</param>
    /// <param name="entryFile">启动用的入口脚本绝对路径(<c>BuildStartCommand</c> 返回)。</param>
    public static string ResolveComfyUiRoot(Environment env, string entryFile)
    {
        if (env is null) throw new ArgumentNullException(nameof(env));
        if (string.IsNullOrWhiteSpace(entryFile))
            throw new ArgumentException("entryFile 不能为空", nameof(entryFile));

        if (!string.IsNullOrWhiteSpace(env.ComfyuiSource))
            return Path.GetFullPath(env.ComfyuiSource);

        var entryDir = Path.GetFullPath(Path.GetDirectoryName(entryFile)!);
        var envRoot = string.IsNullOrWhiteSpace(env.RootPath)
            ? null
            : Path.GetFullPath(env.RootPath);
        // 入口就在 env 根下(平铺模板):ComfyUI 根 == env 根。
        if (envRoot is not null
            && string.Equals(
                entryDir.TrimEnd('\\', '/'),
                envRoot.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase))
        {
            return envRoot;
        }
        return entryDir;
    }

    /// <summary>
    /// v1.0.0.x (2026-11-05):把 <paramref name="locale"/> 写进本 env 的
    /// <c>&lt;comfyui-root&gt;/user/default/comfy.settings.json</c>,返回落盘的绝对路径。
    /// 空 locale 直接返回空串(no-op,不动 ComfyUI 配置)。
    /// </summary>
    /// <param name="env">目标 env(模板快照决定 ComfyUI 根解析)。</param>
    /// <param name="locale">locale code,如 "zh"。空 = no-op。</param>
    /// <param name="settings">
    /// 启动那一刻从磁盘 reload 的 Settings(给 <c>BuildStartCommand</c> 兜底
    /// <c>Settings.Templates[Kind]</c> 用)。null = 现场从磁盘读一份。
    /// </param>
    public string ApplyComfyUiLocale(Environment env, string locale, Settings? settings = null)
    {
        if (env is null) throw new ArgumentNullException(nameof(env));
        if (string.IsNullOrWhiteSpace(locale)) return "";

        var effective = settings
            ?? new SettingsRepository(new LocalDataPaths(_projectRoot)).Load();
        // 🔴 这里**只**需要「入口脚本在哪」来定位 ComfyUI 根,不需要 BuildStartCommand 的
        //    整套校验(它会因为入口文件不存在而抛「入口脚本不存在」)。locale 是启动**前**
        //    写配置,env 还没跑过 / 用户手工挪过目录都不该让它崩。
        var entryFile = DeriveEntryFile(env, effective);
        var comfyUiRoot = ResolveComfyUiRoot(env, entryFile);
        _comfySettingsWriter.WriteLocale(comfyUiRoot, locale.Trim());
        return Path.Combine(comfyUiRoot, "user", "default", "comfy.settings.json");
    }

    /// <summary>
    /// v1.0.0.x (2026-11-05):按环境变量约定派生入口脚本**路径**(不校验存在性)。
    /// 与 <see cref="BuildStartCommand"/> 同一套约定:env 根 / 模板快照的
    /// <c>EntryScript</c>(快照缺失时退回 <c>Settings.Templates[Kind]</c>)。
    /// </summary>
    private string DeriveEntryFile(Environment env, Settings settings)
    {
        var snapshot = env.TemplateConfigSnapshot
            ?? settings.Templates.GetValueOrDefault(env.TemplateKind);
        var entryScript = string.IsNullOrWhiteSpace(snapshot?.EntryScript)
            ? "main.py"
            : snapshot!.EntryScript;
        var envRoot = !string.IsNullOrWhiteSpace(env.RootPath)
            ? env.RootPath
            : Path.Combine(
                _projectRoot,
                string.IsNullOrEmpty(settings.EnvsDir) ? "envs" : settings.EnvsDir,
                env.Name);
        return Path.Combine(envRoot, entryScript);
    }

    /// <summary>
    /// v0.6.7.3: 启动前检查 <paramref name="comfyuiRoot"/>/models 是否指向共享 models 目录,
    /// 不一致则删重建。失败仅 INFO 日志,不阻塞启动。
    ///
    /// 触发重建的场景:
    /// - models 目录不存在(独立布局 / 首次共享)
    /// - models 是普通目录而不是 junction(早于 v0.6.7.3 的 env 被设成共享时
    ///   T3 step 5.5 会建 junction;若此前已存在普通目录,需要替换)
    /// - junction 的 target 不等于目标 models 目录(用户在 Settings 改了)
    ///
    /// <para><b>🔴 v1.0.0.x (2026-11-05) 目标目录来源</b>:<paramref name="modelsDirectory"/>
    /// 由 <see cref="StartEnvAsync(Environment, IProgress{string}, IProgress{string}, CancellationToken)"/>
    /// 传**刚从磁盘 reload 的** <c>Settings.DefaultModelsDirectory</c>。传空时才回落到
    /// 构造期快照 <c>_modelsDirectory</c> —— 这样「用户改了设置不重启程序」也能生效,
    /// 而直接调本方法的旧调用方(测试 / 脚本)行为不变。</para>
    /// </summary>
    /// <param name="comfyuiRoot">ComfyUI 源码根(models 目录的父目录)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="modelsDirectory">
    /// 目标共享 models 目录;空 / null → 用构造期快照。两者都空 ⇒ 什么都不做。
    /// </param>
    internal async Task EnsureModelsJunctionAsync(
        string comfyuiRoot,
        CancellationToken ct = default,
        string? modelsDirectory = null)
    {
        var effectiveModelsDir = string.IsNullOrWhiteSpace(modelsDirectory)
            ? _modelsDirectory
            : modelsDirectory.Trim();
        if (string.IsNullOrWhiteSpace(effectiveModelsDir)) return;

        // v1.0.0.x (2026-11-05):相对路径必须按 projectRoot 锚定 —— Path.GetFullPath
        // 对相对路径是按**进程 CWD** 解析的,那会随启动方式(快捷方式 / 命令行)漂移。
        var sharedFull = Path.IsPathRooted(effectiveModelsDir)
            ? Path.GetFullPath(effectiveModelsDir)
            : Path.GetFullPath(Path.Combine(_projectRoot, effectiveModelsDir));
        var modelsLink = Path.Combine(comfyuiRoot, "models");

        bool needsRelink;
        if (!Directory.Exists(modelsLink))
        {
            needsRelink = true;
        }
        else
        {
            string? existingTarget = null;
            try { existingTarget = await _linker.GetTargetAsync(modelsLink, ct); }
            catch { existingTarget = null; }

            needsRelink = existingTarget is null
                || !string.Equals(
                    Path.GetFullPath(existingTarget),
                    sharedFull,
                    StringComparison.OrdinalIgnoreCase);
        }

        if (!needsRelink) return;

        if (Directory.Exists(modelsLink))
        {
            Directory.Delete(modelsLink, recursive: true);
        }
        await _linker.CreateAsync(modelsLink, sharedFull, ct);
        _logger?.Info("env-start", $"重新链接 Models: {modelsLink} → {sharedFull}");
    }

    private void AttachStdoutReader(ProcessEntry entry, IProgress<string>? logProgress = null)
    {
        var process = entry.Process;
        var envName = entry.EnvName;
        var pid = process.Id;
        _ = Task.Run(async () =>
        {
            // v0.6.17.3:rollover helper — 每次写之前重算 logPath(env 跨午夜后自动切到
            // 今天的子目录文件),旧 writer 关闭,新 writer 接上。修用户报告的
            // "上午开 LogViewer 窗口空"bug 的主因:旧实现启动时捕获 logPath 一次,
            // 跨午夜后 env 仍写昨天的文件,LogViewer 今天读到空文件。
            var rollover = new EnvLogRolloverWriter(envName, LogFilePath);
            try
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
                {
                    logProgress?.Report(line);
                    if (IsReadyLine(line)) entry.ReadySignal.TrySetResult();
                    // v0.6.15.7: capture for NodeStartupErrorDetector scan (5s grace 后读)。
                    // 后台线程 reader + 主线程 grace snapshot — 必须 lock,List 非线程安全。
                    lock (entry.StartupLines) entry.StartupLines.Add(line);
                    var ts = DateTime.Now.ToString("HH:mm:ss.fff");
                    await rollover.WriteLineAsync($"[{ts}] [pid {pid}] OUT: {line}");
                }
            }
            catch
            {
                // 进程退出 / reader 取消,忽略
            }
            finally
            {
                rollover.Dispose();
            }
        });
    }

    private void AttachStderrReader(ProcessEntry entry, IProgress<string>? logProgress = null)
    {
        var process = entry.Process;
        var envName = entry.EnvName;
        var pid = process.Id;
        _ = Task.Run(async () =>
        {
            // v0.6.17.3:rollover helper — 同 stdout reader 注释。
            var rollover = new EnvLogRolloverWriter(envName, LogFilePath);
            try
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync()) is not null)
                {
                    logProgress?.Report(line);
                    if (IsReadyLine(line)) entry.ReadySignal.TrySetResult();
                    // v0.6.15.7: capture for NodeStartupErrorDetector scan (5s grace 后读)。
                    // 后台线程 reader + 主线程 grace snapshot — 必须 lock,List 非线程安全。
                    lock (entry.StartupLines) entry.StartupLines.Add(line);
                    var ts = DateTime.Now.ToString("HH:mm:ss.fff");
                    await rollover.WriteLineAsync($"[{ts}] [pid {pid}] ERR: {line}");
                }
            }
            catch
            {
                // 进程退出 / reader 取消,忽略
            }
            finally
            {
                rollover.Dispose();
            }
        });
    }

    private void AttachExitedHandler(string envId, string envName, ProcessEntry entry)
    {
        var process = entry.Process;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            // 意外退出 / Stop 调用之后的退出都会触发。
            // 清掉 _running + process_state + env row,append exit code 到 log。
            lock (_runningLock)
            {
                // StopEnvAsync 会先移除 _running 再等待退出;若已不在表里,
                // 说明 Stop 正在接管清理,避免 DB double-write / clobber 并发重启。
                if (!_running.ContainsKey(envId)) return;
                _running.Remove(envId);
            }
            try
            {
                _processStateRepo.Delete(envId);
            }
            catch { }
            try
            {
                var fresh = _envRepo.Get(envId);
                if (fresh is not null)
                {
                    fresh.Status = "stopped";
                    fresh.Pid = null;
                    _envRepo.Upsert(fresh);
                }
            }
            catch { }

            // v0.6.17.3:exit 写也走 rollover helper,跨午夜 exit 写到当天文件(而不是启动期旧文件)。
            try
            {
                using var rollover = new EnvLogRolloverWriter(envName, LogFilePath);
                int? exitCode = null;
                try { exitCode = process.ExitCode; } catch { }
                rollover.WriteLine(
                    $"[pid {process.Id}] EXIT: env '{envName}' exit code {exitCode?.ToString() ?? "?"}");
            }
            catch { }
            // v0.6.12:per-env 操作日志。意外退出 / 自然退出都在这里统一记一行,跟 StopEnvAsync 的 [env-stop] stopped 区分开。
            int? code = null;
            try { code = process.ExitCode; } catch { }
            _logger?.WriteOperation(envName,
                $"[env-stop] pid={process.Id} exit_code={code?.ToString() ?? "?"}");
        };
    }

    private static async Task WaitForPortAsync(string host, int port,
        TimeSpan timeout, CancellationToken ct)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(timeout);
        while (!deadlineCts.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(host, port, deadlineCts.Token);
                return; // 连上了,端口已 listen
            }
            catch (OperationCanceledException)
            {
                // caller 取消 或 deadline 到期
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                throw new TimeoutException(
                    $"端口 {port} 在 {timeout.TotalSeconds:0}s 内未 listen");
            }
            catch
            {
                // connection refused / 端口未起,重试
            }

            try
            {
                await Task.Delay(500, deadlineCts.Token);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                throw new TimeoutException(
                    $"端口 {port} 在 {timeout.TotalSeconds:0}s 内未 listen");
            }
        }
        throw new TimeoutException(
            $"端口 {port} 在 {timeout.TotalSeconds:0}s 内未 listen");
    }

    /// <summary>
    /// v0.6.7.1: 就绪 = 端口 listen 或 stdout 出现就绪行,任一先到即可。
    /// 之前只等端口且硬编码 30s,ComfyUI 首次启动(编译 kernel / 加载模型)几分钟很常见。
    /// </summary>
    private static async Task WaitForReadyAsync(
        ProcessEntry entry, string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(timeout);

        // 500ms tick:每次检查 ①端口是否 listen ②进程是否已退出 ③readyTask 是否就绪。
        // 任一先到即返回。把检查散在 500ms tick 里,而不是 Task.WhenAny(portTask, delay),
        // 是为了让进程提前退出能即时报错 —— Task.Delay(timeout) 会干等到超时。
        var deadline = DateTime.UtcNow + timeout;
        var portTask = WaitForPortAsyncQuietAsync(host, port, deadlineCts.Token);
        var readyTask = entry.ReadySignal.Task;

        // 就绪行先到时 portTask 仍在轮询;退出前必须 Cancel,否则它会拿着已 Dispose 的
        // token 调 Task.Delay 抛 ObjectDisposedException 变成无人观察的 faulted task。
        try
        {
            while (true)
            {
                if (readyTask.IsCompletedSuccessfully)
                {
                    return;  // 就绪行先到
                }

                if (portTask.IsCompletedSuccessfully)
                {
                    // 端口 task 完成 → 短暂确认(避免 IsCompleted 竞态)
                    if (await portTask.ConfigureAwait(false))
                    {
                        return;
                    }
                    // 端口 task 因异常/取消完成 → 继续等 timeout 到期
                }

                // 进程提前退出 + 端口未 listen + 没有就绪行 → 立刻报错。
                if (entry.Process.HasExited)
                {
                    int? code = null;
                    try { code = entry.Process.ExitCode; } catch { }
                    // v1.0.0.x (2026-08-29):错误信息按 env.TemplateKind 派生显示 —
                    // 之前硬编码 "ComfyUI 进程",对 Forge/OpenVoice/HunyuanVideo 等模板
                    // 用户报错看日志时容易混淆(forge env crash 也说 ComfyUI 进程)。
                    // 空 / ComfyUI / 未识别 TemplateKind → fallback "ComfyUI 进程"
                    // (向后兼容 — 老 env SQLite template_kind 列可能 null)。
                    throw new ServiceLaunchException(
                        $"{entry.ProcessDisplayName} 进程提前退出(exit code {code}),查看日志: {entry.LogFilePath}");
                }

                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                if (DateTime.UtcNow >= deadline)
                {
                    throw new TimeoutException(
                        $"ComfyUI 在 {timeout.TotalSeconds:0}s 内未就绪(端口 {port} 未 listen 且未见就绪日志)。可在设置中调大「ComfyUI 启动就绪超时」。");
                }

                try
                {
                    await Task.Delay(500, deadlineCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // deadline 到期或 caller 取消 — 下一轮检查会抛对应异常
                    if (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }
                    throw new TimeoutException(
                        $"ComfyUI 在 {timeout.TotalSeconds:0}s 内未就绪(端口 {port} 未 listen 且未见就绪日志)。可在设置中调大「ComfyUI 启动就绪超时」。");
                }
            }
        }
        finally
        {
            deadlineCts.Cancel();
            _ = portTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// 包 <see cref="WaitForPortAsync"/>:把 TimeoutException 吃掉,返回 bool
    /// 让 <see cref="WaitForReadyAsync"/> 统一决定报错文案。
    /// </summary>
    private static async Task<bool> WaitForPortAsyncQuietAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            // 不传 timeout:用 ct 的 deadline 控制;WaitForPortAsync 内的 CancelAfter 由外层 cts 管理。
            // 这里直接 await 到 connect 成功或 ct 取消。
            await WaitForPortAsync(host, port, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public static bool IsPortInUse(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(host, port);
            return task.Wait(TimeSpan.FromMilliseconds(500))
                && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// v1.0.0 multi-template T5: 根据 <paramref name="env"/> 的 <see cref="Environment.TemplateKind"/>
    /// 拼接启动命令的 (exe, (entryFile, entryArgs))。
    ///
    /// 优先级: <see cref="Environment.TemplateConfigSnapshot"/> (env 创建时的快照)
    /// → <see cref="Settings.Templates"/>[env.TemplateKind] (向后兼容,老 env 无快照列时用当前 template)。
    ///
    /// 路径约定: <c>&lt;projectRoot&gt;/envs/&lt;envName&gt;/venv/Scripts/python.exe</c>
    /// + <c>&lt;projectRoot&gt;/envs/&lt;envName&gt;/&lt;EntryScript&gt;</c>。
    /// {port} 占位符用 <see cref="Environment.Port"/> 替换;空则回退 "8000"。
    /// </summary>
    /// <returns>
    /// (exe, (entryFile, entryArgsString))。entryArgsString 是空格分隔的命令行参数
    /// 串,调用方按需 Split(' ') 喂给 <see cref="ProcessStartInfo.ArgumentList"/>。
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// env 既无 TemplateConfigSnapshot 也找不到 Settings.Templates[TemplateKind] ——
    /// 即 template 已被用户在 Settings 中删除,且 env row 没快照。
    /// </exception>
    /// <summary>
    /// v1.0.0.x (2026-12-10): 模板自定义环境变量(占位符已展开)。
    /// 快照优先,退回 Settings.Templates[Kind]。
    /// </summary>
    public static Dictionary<string, string> ResolveTemplateEnvVars(
        Environment env, Settings settings, string projectRoot)
    {
        var snapshot = env.TemplateConfigSnapshot
            ?? settings.Templates.GetValueOrDefault(env.TemplateKind);
        if (snapshot is null || snapshot.EntryEnvVars.Count == 0)
            return new Dictionary<string, string>();

        var envRoot = ResolveEnvRoot(env, settings, projectRoot);
        var venvPython = !string.IsNullOrWhiteSpace(env.PythonExecutable) && File.Exists(env.PythonExecutable)
            ? env.PythonExecutable
            : Path.Combine(envRoot, "venv", "Scripts", "python.exe");
        var port = env.Port?.ToString() ?? "8000";

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kvp in snapshot.EntryEnvVars)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key)) continue;
            result[kvp.Key] = ExpandEnvPlaceholder(kvp.Value ?? "", port, envRoot, venvPython);
        }
        return result;
    }

    /// <summary>
    /// v1.0.0.x (2026-12-10): 启动进程的工作目录 ——
    /// 模块 / node 模式用模板指定的 <c>EntryWorkingDir</c>(相对 env 根),
    /// 脚本模式沿用「入口脚本所在目录」(行为不变)。
    /// </summary>
    public static string ResolveWorkingDirectory(
        Environment env, Settings settings, string projectRoot, string entryFile)
    {
        if (string.Equals(entryFile, ModuleEntryMarker, StringComparison.Ordinal))
        {
            var snapshot = env.TemplateConfigSnapshot
                ?? settings.Templates.GetValueOrDefault(env.TemplateKind);
            var envRoot = ResolveEnvRoot(env, settings, projectRoot);
            return ResolveModuleWorkingDir(envRoot, snapshot?.EntryWorkingDir);
        }

        var template = env.TemplateConfigSnapshot
            ?? settings.Templates.GetValueOrDefault(env.TemplateKind);
        if (template is not null
            && string.Equals(template.EntryRuntime, "node", StringComparison.OrdinalIgnoreCase))
        {
            var envRoot = ResolveEnvRoot(env, settings, projectRoot);
            return ResolveModuleWorkingDir(envRoot, template.EntryWorkingDir);
        }

        return Path.GetDirectoryName(entryFile)!;
    }

    /// <summary>
    /// v1.0.0.x (2026-12-10): env 根目录解析(env.RootPath 优先,空则 projectRoot/envs/name)。
    /// </summary>
    public static string ResolveEnvRoot(Environment env, Settings settings, string projectRoot)
        => !string.IsNullOrWhiteSpace(env.RootPath)
            ? env.RootPath
            : Path.Combine(
                projectRoot,
                string.IsNullOrEmpty(settings.EnvsDir) ? "envs" : settings.EnvsDir,
                env.Name);

    /// <summary>
    /// v1.0.0.x (2026-12-10): Python 模块模式在 <see cref="BuildStartCommand"/> 返回值里
    /// 用这个标记占位 <c>args.File</c> —— 调用方看到它就知道要拼 <c>-m &lt;module&gt;</c>
    /// 而不是执行一个脚本文件。
    /// </summary>
    public const string ModuleEntryMarker = "-m";

    /// <summary>
    /// v1.0.0.x (2026-12-10): 解析模块 / node 模式的工作目录。
    /// 相对路径锚到 env 根;空 = env 根本身。
    /// </summary>
    public static string ResolveModuleWorkingDir(string envRoot, string? workdir)
    {
        if (string.IsNullOrWhiteSpace(workdir)) return envRoot;
        return Path.IsPathRooted(workdir) ? workdir : Path.Combine(envRoot, workdir);
    }

    /// <summary>
    /// v1.0.0.x (2026-12-10): 模板自定义环境变量里的占位符替换。
    /// <c>{port}</c> = env 端口;<c>{env}</c> = env 根绝对路径;<c>{python}</c> = venv python 绝对路径。
    /// </summary>
    public static string ExpandEnvPlaceholder(string value, string port, string envRoot, string venvPython)
        => value
            .Replace("{port}", port, StringComparison.Ordinal)
            .Replace("{env}", envRoot, StringComparison.Ordinal)
            .Replace("{python}", venvPython, StringComparison.Ordinal);

    public static (string exe, (string File, string ArgsString) args) BuildStartCommand(
        Environment env, Settings settings, string projectRoot)
    {
        var snapshot = env.TemplateConfigSnapshot
            ?? settings.Templates.GetValueOrDefault(env.TemplateKind)
            ?? throw new InvalidOperationException(
                $"模板 '{env.TemplateKind}' 不存在,可能在 Settings 中已被删除");

        // v1.0.0.x: envRoot 直接用 env.RootPath(env-create 时 EnvCreatorService 存的
        // 绝对路径 = <EnvsDir>/<name>,dev/release 一致)。之前
        // `Path.Combine(projectRoot, "envs", env.Name)` 在 dev build 里 projectRoot
        // = bin/Debug/net8.0-windows 拼出 bin 内的假 envs\faceswap 找不到 main.py
        // → 启动报「入口脚本不存在」(用户 2026-08-26 反馈)。
        // settings.EnvsDir 可能绝对/相对但解析路径仍依赖 projectRoot 锚点,
        // 用 env.RootPath 一行简化,且是 EnvDirectoryScanner 写入的真实位置。
        var envRoot = !string.IsNullOrWhiteSpace(env.RootPath)
            ? env.RootPath
            : Path.Combine(projectRoot, string.IsNullOrEmpty(settings.EnvsDir) ? "envs" : settings.EnvsDir, env.Name);
        // v0.6.7.1: env.PythonExecutable 优先 — 允许用户/测试覆写 python 路径(老行为)。
        // 空/不存在 → 回退到标准 venv layout <envRoot>/venv/Scripts/python.exe。
        var venvPython = !string.IsNullOrWhiteSpace(env.PythonExecutable) && File.Exists(env.PythonExecutable)
            ? env.PythonExecutable
            : Path.Combine(envRoot, "venv", "Scripts", "python.exe");
        var entryScript = Path.Combine(envRoot, snapshot.EntryScript);
        var port = env.Port?.ToString() ?? "8000";
        // v1.0.0.x (2026-12-10): Node 运行时 ——
        // 工具入口是 Node 应用(如 MusicVoiceSplit 的 Web 网关),用 PATH 上的 node 跑,
        // 而不是 env 的 venv python。工作目录由 EntryWorkingDir 指定。
        if (string.Equals(snapshot.EntryRuntime, "node", StringComparison.OrdinalIgnoreCase))
        {
            var nodeWorkdir = ResolveModuleWorkingDir(envRoot, snapshot.EntryWorkingDir);
            if (!Directory.Exists(nodeWorkdir))
                throw new InvalidOperationException(
                    $"工作目录不存在: {nodeWorkdir}(node 运行时需要它作为 cwd)");
            if (!File.Exists(entryScript))
                throw new InvalidOperationException(
                    $"入口脚本不存在: {entryScript}");
            var nodeArgs = snapshot.EntryArgs.Replace("{port}", port);
            if (!string.IsNullOrWhiteSpace(snapshot.UserExtraArgs))
                nodeArgs += " " + snapshot.UserExtraArgs;
            return ("node", (entryScript, nodeArgs));
        }
        // v1.0.0.x (2026-12-10): Python 模块模式(`python -m pkg`)——
        // 入口是包内 __main__.py,用相对 import,直接跑文件会 ImportError。
        // 这种项目没有"入口脚本文件",改用 -m 启动 + 单独指定工作目录
        // (sys.path[0] = cwd,包必须在这个目录下)。
        if (!string.IsNullOrWhiteSpace(snapshot.EntryModule))
        {
            var moduleWorkdir = ResolveModuleWorkingDir(envRoot, snapshot.EntryWorkingDir);
            if (!Directory.Exists(moduleWorkdir))
                throw new InvalidOperationException(
                    $"工作目录不存在: {moduleWorkdir}(entry_module={snapshot.EntryModule} 模式需要它作为 cwd," +
                    "包必须位于该目录下)");
            var moduleArgs = snapshot.EntryModule;
            var moduleExtra = snapshot.EntryArgs.Replace("{port}", port);
            if (!string.IsNullOrWhiteSpace(snapshot.UserExtraArgs))
                moduleExtra += " " + snapshot.UserExtraArgs;
            if (!string.IsNullOrWhiteSpace(moduleExtra))
                moduleArgs += " " + moduleExtra;
            return (venvPython, (ModuleEntryMarker, moduleArgs));
        }
        // Spec §9: 入口脚本不存在时 throw 清晰指示,而不是 spawn python 然后看到
        // "ModuleNotFoundError: No module named 'main.py'" 之类的晦涩错。
        if (!File.Exists(entryScript))
            throw new InvalidOperationException(
                $"入口脚本不存在: {entryScript}");
        var entryArgs = snapshot.EntryArgs.Replace("{port}", port);
        // v1.0.0.x (2026-09-02) T31:Whisper + LTXVideo 纯 CLI 已下线,
        // {models} / {env} 占位符不再使用 — 删两行 Replace。Whisper 模板本身已删
        // (factory 移除),LTXVideo 也已删(uv sync / wrapper generator 整段移除)。
        // 现在所有 6 个剩 built-in 都是 web server 模式,只 {port} 占位符足够。
        if (!string.IsNullOrWhiteSpace(snapshot.UserExtraArgs))
            entryArgs += " " + snapshot.UserExtraArgs;

        // v1.0.0.x (2026-08-29):Forge env 模型目录配置改回 CLI args(标准 A1111 args,
        // Forge fork 保留 — 见 Envs/ForgeUI/modules/cmd_args.py line 27-29 / 36 / 38
        // / 140 + modules/launch_utils.py line 524-527)。Forge fork 不读
        // extra_model_paths.yaml(实测 grep 整个 ForgeUI 目录零引用),之前 eab383d
        // 写的 yaml 方案是死代码 —— 文件写了 Forge 不读,checkpoint 下拉框仍然空。
        //
        // 6 个 per-type 路径从 <see cref="Settings.ForgePaths"/> 派生,任一非空
        // → 拼对应 --*dir CLI arg;空 → 跳过(走 cmd_args.py 内置 default:
        // embeddings=data_path/embeddings;hypernetworks=models_path/hypernetworks;
        // 其他 None = 不挂载)。
        //
        // 历史:eab383d (2026-08-29) 改 yaml 方案时假设 "Forge fork 自己有 read
        // extra_model_paths.yaml 的内置机制(A1111 official yaml 格式支持)" —
        // 实测错误,撤回。回到 CLI args 方案,跟早期
        // project_v1_0_0_x_forge_entry_args_ckpt_dir.md 一致。
        //
        // 边界条件:settings.ForgePaths 全空 → Forge 走 cmd_args.py 内置 default;
        // 用户在 Settings 改了 ForgePaths → 下次 StartEnvAsync 自动反映。
        if (string.Equals(snapshot.Kind, "Forge", StringComparison.Ordinal))
        {
            var fp = settings.ForgePaths ?? new ForgePaths();
            if (!string.IsNullOrWhiteSpace(fp.CheckpointsDir))
                entryArgs += $" --ckpt-dir {fp.CheckpointsDir}";
            if (!string.IsNullOrWhiteSpace(fp.VaeDir))
                entryArgs += $" --vae-dir {fp.VaeDir}";
            if (!string.IsNullOrWhiteSpace(fp.LorasDir))
                entryArgs += $" --lora-dir {fp.LorasDir}";
            if (!string.IsNullOrWhiteSpace(fp.EmbeddingsDir))
                entryArgs += $" --embeddings-dir {fp.EmbeddingsDir}";
            if (!string.IsNullOrWhiteSpace(fp.HypernetworksDir))
                entryArgs += $" --hypernetwork-dir {fp.HypernetworksDir}";
            if (!string.IsNullOrWhiteSpace(fp.ControlnetDir))
                entryArgs += $" --controlnet-dir {fp.ControlnetDir}";
        }

        // v1.0.0.x (2026-08-29):Forge 启动禁用 webui.py 自动开浏览器 —
        // 用户原话:"他启动后自动打开网页,在这里我们不推荐"。
        //
        // 修法:仅靠 SD_WEBUI_RESTARTING=1 env var(A1111 upstream PR #11037 引入的官方
        // 机制,Forge fork 保留),webui.py 检查
        //   if os.getenv('SD_WEBUI_RESTARTING') != '1':
        //       auto_launch_browser = ...
        // env var = "1" → 整段跳过 → 默认 False → 不弹浏览器。
        //
        // 历史(2026-08-29 初版曾加 --no-autolaunch CLI flag):用户参考 webui-user.bat
        // 文档推荐的方式,假设 Forge 用 A1111 的 bool_py2 自定义 argparse action 支持
        // --no-foo 否定形。实测 Forge webui.py fork 移除了这层 action,导致:
        //   webui.py: error: unrecognized arguments: --no-autolaunch  (exit code 2)
        // 整段 webui 启动 fail,env var 还没机会跑。已撤回 — 纯靠 env var 防御。
        // 详见 <see cref="ForgeExtraEnvironmentVariables"/>。

        return (venvPython, (entryScript, entryArgs));
    }

    /// <summary>
    /// v1.0.0.x (2026-08-29):Forge env 启动时附加 env vars,目前只 <c>SD_WEBUI_RESTARTING=1</c>
    /// 禁用 webui.py 启动后自动打开浏览器 — 用户原话:"他启动后自动打开网页,在这里我们不推荐"。
    ///
    /// 机制:Forge webui.py 检查 <c>os.getenv('SD_WEBUI_RESTARTING') != '1'</c>
    /// (A1111 upstream PR #11037 引入的官方机制,原本为 restart 场景设计,Forge fork 把它
    /// 扩展到所有启动场景)。env var 是 "1" → 跳过整段 <c>auto_launch_browser</c> 逻辑 →
    /// 默认 <c>False</c> → 不弹浏览器。用户要用浏览器时,通过我们 app 的 OpenBrowser 按钮
    /// (走 BrowserLauncher Chrome fallback)手动打开,避免 webui.py 自动弹打扰。
    ///
    /// 边界条件:
    /// - <c>env.TemplateKind != "Forge"</c> → 不 set(ComfyUI / OpenVoice / HunyuanVideo 等
    ///   不走 webui.py 的 auto-launch 路径,set 了也无害但浪费)
    /// - <c>env.TemplateKind == null / ""</c> → 不 set(老 env SQLite template_kind 列可能 null,
    ///   兜底走 "ComfyUI" 默认行为)
    /// </summary>
    /// <remarks>
    /// 单独抽 helper 让单元测试可调 — StartEnvAsync 内部 set,集成测试覆盖整个流程成本太高。
    /// </remarks>
    public static IReadOnlyDictionary<string, string> ForgeExtraEnvironmentVariables(Environment env)
    {
        var extras = new Dictionary<string, string>();
        if (string.Equals(env.TemplateKind, "Forge", StringComparison.Ordinal))
        {
            extras["SD_WEBUI_RESTARTING"] = "1";
        }
        return extras;
    }

    /// <summary>
    /// v1.0.0.x (2026-08-31):OpenVoice Gradio UI — <c>demo.launch()</c> 自动读
    /// <c>GRADIO_SERVER_PORT</c> env var 设端口。openvoice_app.py argparse 只接受
    /// <c>--share</c>,不接受 <c>--port</c>;env var 是 zero-modification 路径
    /// (不动 <c>ENVTemplate/OpenVoice/openvoice/openvoice_app.py</c> 上游)。
    /// 镜像 <see cref="ForgeExtraEnvironmentVariables"/> 模式。
    /// </summary>
    /// <remarks>
    /// <c>env.Port == null</c> 兜底 "8000"(<see cref="BuildStartCommand"/> 同 fallback)。
    /// </remarks>
    public static IReadOnlyDictionary<string, string> OpenVoiceExtraEnvironmentVariables(Environment env)
    {
        var extras = new Dictionary<string, string>();
        if (string.Equals(env.TemplateKind, "OpenVoice", StringComparison.Ordinal))
        {
            extras["GRADIO_SERVER_PORT"] = env.Port?.ToString() ?? "8000";
        }
        return extras;
    }

    /// <summary>
    /// v1.0.0.x (2026-09-01) T23a:Python 子进程 stdout/stderr encoding 修复 ——
    /// 中文 Windows <c>sys.stdout.encoding</c> 默认 GBK,Python 错误消息 UTF-8
    /// 字符串 emit GBK bytes,经 .NET <c>Process.StandardOutput.ReadLineAsync</c>
    /// 按 GBK 解码后写入 UTF-8 日志文件 → mojibake。
    /// <para>修法(两路并修,缺一不可):</para>
    /// <list type="number">
    ///   <item><c>PYTHONIOENCODING=utf-8</c> env var(本方法)—— Python 端
    ///   stdout/stderr 用 UTF-8 编码。跟 T21 <see cref="Services.PipProcessHelpers.ApplyUtf8Mode"/> 的
    ///   <c>PYTHONUTF8=1</c>(PEP 540 file I/O)互补 —— 后者修文件读,
    ///   本 env var 修 stdout/stderr。</item>
    ///   <item><see cref="ProcessStartInfo.StandardOutputEncoding"/> =
    ///   <see cref="System.Text.Encoding.UTF8"/> 同 <see cref="ProcessStartInfo.StandardErrorEncoding"/>
    ///   —— .NET 端按 UTF-8 解码。镜像 <c>PythonInterpreterValidator.cs:39-40</c>
    ///   (已用此 pattern)。</item>
    /// </list>
    /// <para>无条件对所有 env kind 生效(跟 TemplateKind 无关)—— encoding 是
    /// 全局 Python concern,不分 kind。</para>
    /// </summary>
    public static IReadOnlyDictionary<string, string> PythonEncodingEnvironmentVariables()
    {
        return new Dictionary<string, string>
        {
            ["PYTHONIOENCODING"] = "utf-8",
        };
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }

    private sealed class ProcessEntry
    {
        public Process Process { get; }
        public string LogFilePath { get; }
        /// <summary>
        /// v0.6.17.3:env 名字给 EnvLogRolloverWriter — 跨午夜时重新算路径用 envName + DateTime.Now,
        /// LogFilePath(启动期固定)只保留给 LogViewer 默认路径。
        /// </summary>
        public string EnvName { get; }
        /// <summary>
        /// v1.0.0.x (2026-08-29):env.TemplateKind copy — 错误信息按模板派生(Forge / OpenVoice
        /// / HunyuanVideo / etc. 各自的进程名)而不硬编码 "ComfyUI"。空 / "ComfyUI" / 未识别
        /// kind → <see cref="ProcessDisplayName"/> fallback "ComfyUI" 兼容老 env。
        /// </summary>
        public string TemplateKind { get; }
        /// <summary>
        /// v1.0.0.x (2026-08-29):错误信息用的进程显示名 — <c>{TemplateKind}</c> 不空且非
        /// "ComfyUI" → "{Kind}"(如 "Forge" / "OpenVoice" / "HunyuanVideo");否则 fallback
        /// "ComfyUI" 兼容老 env(模板为空 / SQLite template_kind 列 null)。
        /// </summary>
        public string ProcessDisplayName { get; }
        /// <summary>
        /// v0.6.15.7: 启动期 stdout/stderr 行缓存,5s grace 后被 NodeStartupErrorDetector 扫描。
        /// AttachStdoutReader / AttachStderrReader 在 <c>lock (StartupLines)</c> 下 Add,
        /// grace 后 new List&lt;string&gt;(StartupLines) 拿快照。
        /// </summary>
        public List<string> StartupLines { get; } = new();
        /// <summary>
        /// v0.6.7.1: stdout/stderr reader 见到就绪行时 TrySetResult。
        /// </summary>
        public TaskCompletionSource ReadySignal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ProcessEntry(Process process, string envName, string logFilePath, string templateKind)
        {
            Process = process;
            EnvName = envName;
            LogFilePath = logFilePath;
            TemplateKind = templateKind ?? "";
            // ProcessDisplayName 派生规则:
            // - 空 / "ComfyUI" → "ComfyUI" (向后兼容 — 老 env 无 template_kind 或 kind 是 ComfyUI)
            // - 其他 kind(Forge / OpenVoice / HunyuanVideo / etc.) → 原样用作显示名
            ProcessDisplayName = string.IsNullOrWhiteSpace(templateKind) || string.Equals(templateKind, "ComfyUI", StringComparison.Ordinal)
                ? "ComfyUI"
                : templateKind;
        }
    }

    /// <summary>
    /// v0.6.7.1: 判断一行 ComfyUI stdout/stderr 是否表示「服务已就绪」。
    /// ComfyUI 各版本就绪行文案不一,这里匹配几个稳定出现的标志串(大小写不敏感)。
    /// </summary>
    public static bool IsReadyLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        return line.Contains("To see the GUI go to", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Starting server", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Application startup complete", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Uvicorn running on", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// v0.6.17.3: per-env 日志 rollover writer —— 每次写之前重算路径,env 跨午夜自动
/// 切到当天的 <c>{logsDir}/logs/env/{envName}/{date}.log</c> 文件。修用户报告的
/// "上午开 LogViewer 窗口空"bug:旧实现启动时捕获路径一次,跨午夜后 env 仍写
/// 昨天的文件,LogViewer 今天读到空文件。
///
/// 用法:AttachStdoutReader / AttachStderrReader / AttachExitedHandler 在 reader
/// 循环里 <c>await rollover.WriteLineAsync(...)</c>,Dispose 时关闭当前 writer。
///
/// 设计选择:
/// - 每次 WriteLine 重算 path 而不是定时器检查:开销极小(< 1μs 字符串拼接)
///   且保证第一行新日期的写出就进新文件,无延迟。
/// - 同一天写复用同一个 writer:减少 IO(每次 open + close 至少 ~10ms)。
/// - 日切原子性:旧 writer Dispose 完毕才 open 新 writer,中间窗口无 IO,LogViewer
///   reader 不会看到 "partial" 行。
/// - 异常隔离:FileStream.Open 抛 → 返回 false 让调用方吃掉,reader 继续跑(不会
///   让一个 IO 抖动拖死整个 stdout reader)。
/// </summary>
internal sealed class EnvLogRolloverWriter : IDisposable
{
    private readonly string _envName;
    private readonly Func<string, string, DateTime?, string> _pathResolver;
    private readonly object _gate = new();
    private DateTime _currentDay;
    private StreamWriter? _writer;
    private string _currentPath = "";
    private bool _disposed;

    /// <summary>
    /// v1.0.0.x (2026-11-05):删掉原来的 <c>logsDir</c> 构造参数 —— 它只被赋值、
    /// 从未被读取,而且那种构造期快照正是「改了设置不生效」的温床。
    /// 路径一律由 <paramref name="pathResolver"/>(= <c>ProcessLauncher.LogFilePath</c>,
    /// 内部实时解析日志根目录)给出。
    /// </summary>
    public EnvLogRolloverWriter(
        string envName,
        Func<string, string, DateTime?, string> pathResolver)
    {
        _envName = envName;
        _pathResolver = pathResolver;
    }

    public void WriteLine(string text)
    {
        if (_disposed) return;
        if (TryRotate()) _writer!.WriteLine(text);
    }

    public async Task WriteLineAsync(string text)
    {
        if (_disposed) return;
        if (TryRotate()) await _writer!.WriteLineAsync(text);
    }

    /// <summary>
    /// 检查日期是否变化,变化则关闭旧 writer + 打开新 writer。返回 writer 是否可用。
    /// </summary>
    private bool TryRotate()
    {
        lock (_gate)
        {
            var now = DateTime.Now;
            var newPath = _pathResolver(_envName, "", now);
            if (_writer is null || newPath != _currentPath)
            {
                _writer?.Dispose();
                _currentPath = newPath;
                var dir = Path.GetDirectoryName(newPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                try
                {
                    _writer = new StreamWriter(new FileStream(
                        newPath,
                        FileMode.Append,
                        FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete))
                    {
                        AutoFlush = true,
                    };
                    _currentDay = now.Date;
                }
                catch
                {
                    _writer = null;
                    return false;
                }
            }
            return _writer is not null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }
}

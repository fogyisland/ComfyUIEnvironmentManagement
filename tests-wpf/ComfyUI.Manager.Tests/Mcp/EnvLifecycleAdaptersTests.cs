using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools.Adapters;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using Xunit;
using EnvModel = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T6 fix round 1 / M2:<b>两个适配器的直接单元测试</b>。
///
/// <para><b>为什么要有这一层</b>:<c>EnvLifecycleToolsTests</c> 里的 fake 替身只能证明
/// <b>tool 层</b>的契约;适配器本身(「原样冒泡 vs 抢先翻译」)是 tool 层看不见的一段,
/// 必须拿<b>真对象</b>直接测:
/// <list type="bullet">
/// <item><description><b>真 <see cref="EnvCreatorService"/></b> ⇒ 它的
/// <c>CreateEnvException</c> 是真异常(不是 fake 抛的)。</description></item>
/// <item><description><b>真 <see cref="ProcessLauncher"/></b>(临时 SQLite + 临时项目根)
/// ⇒ 它抛的是真 <see cref="ServiceLaunchException"/>(端口被占用)。</description></item>
/// </list></para>
///
/// <para><b>进程 / 磁盘边界</b>:本文件<b>不会</b>真的拉起 ComfyUI 进程 ——
/// 两个用例都在进程 spawn <b>之前</b>就抛异常(端口占用检查 / 缺 Port 检查都在
/// <c>Process.Start</c> 之前);临时目录与临时 SQLite 在 <see cref="Dispose"/> 里删干净。</para>
///
/// <para><b>🔴 本文件锁死的三条契约</b>:
/// <list type="number">
/// <item><description><b>I2</b>:适配器<b>不</b> catch <c>CreateEnvException</c> ⇒
/// 冒泡给 <see cref="McpErrorMapper"/> ⇒ <c>ENV_CREATE_FAILED</c> + <c>detail.cause_code</c>;</description></item>
/// <item><description><b>I3</b>:适配器<b>不</b>把 <c>ServiceLaunchException</c> 转成
/// <c>SERVICE_LAUNCH_FAILED</c> ⇒ mapper 的端口分流分支仍然可达(<c>PORT_IN_USE</c>);</description></item>
/// <item><description><b>Ruling 27</b>:适配器不是 <see cref="IDisposable"/>(在
/// <c>EnvLifecycleToolsTests</c> 里用反射钉死)。</description></item>
/// </list></para>
/// </summary>
public sealed class EnvLifecycleAdaptersTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _projectRoot;
    private readonly string _envRoot;

    /// <summary>构造临时环境(临时项目根 + 临时 env 根 + 一个空的 main.py)。</summary>
    public EnvLifecycleAdaptersTests()
    {
        _projectRoot = Path.Combine(Path.GetTempPath(), $"t6-adapters-{Guid.NewGuid():N}");
        _envRoot = Path.Combine(_projectRoot, "envs", "demo");
        Directory.CreateDirectory(_envRoot);

        // BuildStartCommand 要求入口脚本真实存在,否则先抛「入口脚本不存在」。
        File.WriteAllText(Path.Combine(_envRoot, "main.py"), string.Empty);
    }

    /// <summary>清理临时 SQLite + 临时目录。</summary>
    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_projectRoot, recursive: true);
        }
        catch
        {
            // 清理失败不掩盖测试结果。
        }
    }

    // —— EnvCreatorAdapter ————————————————————————————————————————

    /// <summary>
    /// 🔴 I2:适配器<b>原样放行</b>领域异常(不翻译成 <c>McpToolException</c>)——
    /// 这样 <see cref="McpErrorMapper"/> 的 CreateEnvException 分支才能给出
    /// 「粗码 ENV_CREATE_FAILED + 细码 detail.cause_code」。
    /// </summary>
    [Fact]
    public async Task EnvCreatorAdapter_CreateAsync_EmptyName_PropagatesDomainException_Untranslated()
    {
        var adapter = new EnvCreatorAdapter(NewEnvCreatorService());

        var ex = await Assert.ThrowsAsync<EnvCreatorService.CreateEnvException>(
            () => adapter.CreateAsync(
                string.Empty,
                new TemplateConfig { Kind = "ComfyUI", LocalSourceDir = "ComfyUI" },
                null,
                null,
                null,
                CancellationToken.None));

        Assert.Equal("ENV_NAME_INVALID", ex.Code);

        // 冒泡到 mapper 之后:粗粒度稳定码 + 细粒度原因码,两样都不丢。
        var mapped = McpErrorMapper.Map(ex);
        Assert.Equal(McpErrorMapper.EnvCreateFailed, mapped.Code);
        Assert.NotNull(mapped.Detail);
        Assert.Equal("ENV_NAME_INVALID", mapped.Detail!["cause_code"]);
    }

    /// <summary>
    /// 🔴 I2(第二条领域异常路径):模板配置为 null ⇒ <c>TEMPLATE_CONFIG_MISSING</c>,
    /// 同样原样冒泡。
    /// </summary>
    [Fact]
    public async Task EnvCreatorAdapter_CreateAsync_NullTemplateConfig_PropagatesDomainException_Untranslated()
    {
        var adapter = new EnvCreatorAdapter(NewEnvCreatorService());

        var ex = await Assert.ThrowsAsync<EnvCreatorService.CreateEnvException>(
            () => adapter.CreateAsync("demo", null!, null, null, null, CancellationToken.None));

        Assert.Equal("TEMPLATE_CONFIG_MISSING", ex.Code);

        var mapped = McpErrorMapper.Map(ex);
        Assert.Equal(McpErrorMapper.EnvCreateFailed, mapped.Code);
        Assert.Equal("TEMPLATE_CONFIG_MISSING", mapped.Detail!["cause_code"]);
    }

    // —— ProcessLauncherEnvLauncher ————————————————————————————————

    /// <summary>
    /// 🔴 I3:端口被占用时,真 <see cref="ProcessLauncher"/> 抛
    /// <see cref="ServiceLaunchException"/>(消息含「已被占用」)——
    /// 适配器必须<b>原样放行</b>,让 <see cref="McpErrorMapper"/> 分流成
    /// <c>PORT_IN_USE</c>(保留「换个端口重试」这个信号,Ruling 11)。
    /// </summary>
    [Fact]
    public async Task ProcessLauncherEnvLauncher_StartAsync_PortInUse_PropagatesServiceLaunchException()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            using var launcher = NewProcessLauncher();
            var adapter = new ProcessLauncherEnvLauncher(launcher);
            var env = SeedEnv(port);

            var ex = await Assert.ThrowsAsync<ServiceLaunchException>(
                () => adapter.StartAsync(env, CancellationToken.None));

            Assert.Contains("被占用", ex.Message, StringComparison.Ordinal);

            // 适配器没有把它转成 McpToolException(ServiceLaunchFailed)⇒
            // mapper 的端口检测分支仍然可达。
            var mapped = McpErrorMapper.Map(ex);
            Assert.Equal(McpErrorMapper.PortInUse, mapped.Code);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// 端口参数缺失 ⇒ 真 <see cref="ProcessLauncher"/> 抛
    /// <see cref="ArgumentException"/> ⇒ 适配器原样放行 ⇒ mapper 给
    /// <c>INVALID_ARGUMENT</c>(而不是笼统的 SERVICE_LAUNCH_FAILED)。
    /// </summary>
    [Fact]
    public async Task ProcessLauncherEnvLauncher_StartAsync_MissingPort_PropagatesArgumentException()
    {
        using var launcher = NewProcessLauncher();
        var adapter = new ProcessLauncherEnvLauncher(launcher);
        var env = SeedEnv(null);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => adapter.StartAsync(env, CancellationToken.None));

        var mapped = McpErrorMapper.Map(ex);
        Assert.Equal(McpErrorMapper.InvalidArgument, mapped.Code);
    }

    /// <summary>
    /// T6.1:<see cref="ProcessLauncherEnvLauncher.StopAsync"/> 也必须原样放行
    /// <see cref="ArgumentException"/> —— 与 <c>StartAsync</c> 对称。
    ///
    /// <para>🔴 为什么这条重要:两侧不对称时,停止侧的参数错误会被兜底 catch 吞成
    /// <c>SERVICE_LAUNCH_FAILED</c> ⇒ AI 看不到「参数错了」这个<b>可行动</b>的信号,
    /// 只会拿同一个坏 envId 反复重试。</para>
    ///
    /// <para>⚠️ 触发方式:当前 <c>ProcessLauncher.StopEnvAsync</c> 只在
    /// <c>env is null</c> 时抛 <see cref="ArgumentNullException"/>
    /// (<see cref="ArgumentException"/> 的子类)⇒ 用它做触发点。
    /// 这条 catch 的价值是<b>防御性对称</b>:<c>ProcessLauncher</c> 是生产类,
    /// 将来加了参数校验(比如校验 RootPath / VenvPath)就会命中它 ⇒
    /// 没有这条 catch,那时的参数错误会被误报成 SERVICE_LAUNCH_FAILED。</para>
    /// </summary>
    [Fact]
    public async Task ProcessLauncherEnvLauncher_StopAsync_PropagatesArgumentException()
    {
        using var launcher = NewProcessLauncher();
        var adapter = new ProcessLauncherEnvLauncher(launcher);

        var ex = await Assert.ThrowsAsync<ArgumentNullException>(
            () => adapter.StopAsync(null!, 1, CancellationToken.None));

        var mapped = McpErrorMapper.Map(ex);
        Assert.Equal(McpErrorMapper.InvalidArgument, mapped.Code);
    }

    /// <summary>
    /// 日志路径是<b>纯路径计算</b>(不碰进程)—— 适配器把它从
    /// <see cref="ProcessLauncher"/> 转发出来,目录布局是
    /// <c>{logsDir}/Logs/env/{envName}/{yyyy-MM-dd}.log</c>。
    /// </summary>
    [Fact]
    public void ProcessLauncherEnvLauncher_LogFilePath_ReturnsPerEnvLogPath()
    {
        using var launcher = NewProcessLauncher();
        var adapter = new ProcessLauncherEnvLauncher(launcher);

        var path = adapter.LogFilePath("demo", "env-1");

        Assert.Equal(Path.Combine(_projectRoot, "Logs", "env", "demo"), Path.GetDirectoryName(path));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}\.log$", Path.GetFileName(path));
    }

    // —— 内部构造 ————————————————————————————————————————————————

    /// <summary>真环境创建服务(临时 SQLite + 真 VenvCreator / JunctionLinker)。</summary>
    private EnvCreatorService NewEnvCreatorService()
        => new EnvCreatorService(
            _db.Factory,
            new VenvCreator(),
            new JunctionLinker(),
            new Settings(),
            _projectRoot);

    /// <summary>真进程启动器(临时 SQLite)。</summary>
    private ProcessLauncher NewProcessLauncher()
        => new ProcessLauncher(
            _projectRoot,
            _db.Factory,
            new EnvironmentRepository(_db.Factory),
            new ProcessStateRepository(_db.Factory));

    /// <summary>
    /// 造一个「像真的」env:入口脚本真实存在(<c>main.py</c> 已建),
    /// <see cref="EnvModel.TemplateConfigSnapshot"/> 带 EntryScript / EntryArgs
    /// (<c>BuildStartCommand</c> 靠它派生入口)。
    /// </summary>
    private EnvModel SeedEnv(int? port)
    {
        var env = new EnvModel
        {
            Id = "env-1",
            Name = "demo",
            RootPath = _envRoot,
            Port = port,
            Status = "stopped",
            TemplateKind = "ComfyUI",
            TemplateConfigSnapshot = new TemplateConfig
            {
                Kind = "ComfyUI",
                Name = "ComfyUI",
                EntryScript = "main.py",
                EntryArgs = "--port {port} --listen 127.0.0.1",
            },
        };

        new EnvironmentRepository(_db.Factory).Upsert(env);

        return env;
    }
}

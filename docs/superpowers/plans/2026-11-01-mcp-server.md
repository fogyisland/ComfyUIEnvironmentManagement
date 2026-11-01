# MCP Server 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 ComfyUIEnvironmentManagement 的 WPF 进程内嵌入一个 MCP server,由 Settings 的勾选框控制启停,暴露 L1 只读 + L2 写 + L3 破坏性(preview 两步)三层 tool。

**Architecture:** 单进程。Kestrel 绑 `http://127.0.0.1:<port>/mcp`(Streamable HTTP, stateless),tool 适配器直接 `await` 现有 `Services/` / `Data/` 层;需要触达 GUI 的路径走 `Application.Current.Dispatcher.InvokeAsync`。不新建项目、不抽 Core 类库、`Services/`/`Data/` 零改动。

**Tech Stack:** .NET 8 (`net8.0-windows`, `win-x64` RID)、`ModelContextProtocol` 2.3.0、`ModelContextProtocol.AspNetCore` 2.3.0、`Microsoft.AspNetCore.App` FrameworkReference、xUnit 2.9.0、WPF MVVM

**Spec:** `docs/superpowers/specs/2026-11-01-mcp-server-design.md`

---

## Global Constraints

- 目标框架 `net8.0-windows` 与 `RuntimeIdentifier=win-x64` **不得改动**(移除会重新拉 18-RID SQLite native ~25MB)
- **禁止**在任何 MCP tool 里复用 `RelayCommand` —— 其 async lambda 是 `async void`,异常逃逸到 `DispatcherUnhandledException`(`ViewModels/RelayCommand.cs:26`)
- **禁止**在 tool 里 `new Progress<T>(...)` —— 绑定 `SynchronizationContext`;改用同步 `IProgress<T>` 实现
- MCP host 只绑 `127.0.0.1`,`AllowedHosts` 必须是 `localhost;127.0.0.1`(防 DNS rebinding)
- token **禁止**写入 `AppLogger` 日志
- 所有 tool 异常必须经 `McpErrorMapper` 转成结构化错误,**禁止**把 stack trace 泄漏给 AI
- `settings_set` **禁止**写 `mcp_token`
- 破坏性操作(env_delete / node_uninstall / bulk_update)必须走 `*_preview` + 一次性 `confirmToken`
- 禁止 `git add -A`;提交时用精确路径(`feedback_git_add_u_not_all.md`)
- 不 push / 不 publish / 不 rebuild release zip(除非用户明示)
- 叙述与注释用中文;代码标识符保持原样
- 所有 commit 结尾带 `Co-Authored-By: Claude Code <noreply@anthropic.com>`
- 不用 `...` / 省略号代替代码实现;不用桩函数

---

## Task 1: SDK 验证 + csproj 依赖 + Mcp 骨架(可启停的 host)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj`
- Create: `src-wpf/ComfyUI.Manager/Mcp/McpServerHost.cs`
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/HealthTools.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/McpServerHostTests.cs`

**Interfaces:**
- Consumes: 无(首个 task)
- Produces:
  ```csharp
  namespace ComfyUI.Manager.Mcp;

  public sealed class McpServerHost : IAsyncDisposable
  {
      public McpServerHost(int port, string bearerToken, ILoggerSink logger);
      public bool IsRunning { get; }
      public string BaseUrl { get; }   // "http://127.0.0.1:{port}/mcp"
      public Task StartAsync(CancellationToken ct = default);
      public Task StopAsync(CancellationToken ct = default);
      public ValueTask DisposeAsync();
  }
  ```

**Step 1: 先验证 SDK 的真实 API surface(不要凭记忆写)**

下载并检查 `ModelContextProtocol.Core` 2.3.0 的公开类型:

```powershell
$tmp = "$env:TEMP\mcpsdk"; Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $tmp | Out-Null
Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/modelcontextprotocol.core/2.3.0/modelcontextprotocol.core.2.3.0.nupkg" -OutFile "$tmp\core.nupkg"
Expand-Archive "$tmp\core.nupkg" -DestinationPath "$tmp\core"
Get-ChildItem "$tmp\core\lib" -Recurse -Filter *.dll | ForEach-Object { $_.FullName }
```

用 `dotnet` 反射列出关键类型名(需要临时 console 项目),确认:
- tool 特性类名(候选:`McpServerToolAttribute` / `McpServerToolTypeAttribute`,namespace `ModelContextProtocol.Server`)
- `WithTools<T>()` 的 `T` 约束(静态类?实例类?带参数的怎么注入?)
- `McpServerTool.Create(...)` 的委托签名
- `HttpServerSessionMode` 的枚举名与所在 namespace
- `McpServerOptions.ToolCollection` 的类型

**把实际签名写进 `docs/superpowers/specs/2026-11-01-mcp-server-design.md` 的附录**(替换"SDK 验证"占位),后续 task 以此为准。

**Step 2: 写失败的测试(RED)**

`tests-wpf/ComfyUI.Manager.Tests/Mcp/McpServerHostTests.cs`:

```csharp
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

public sealed class McpServerHostTests : IDisposable
{
    private static int _nextPort = 17950;

    private static int FreePort()
    {
        // 递增取一个当前空闲端口,避免并行跑时撞端口
        for (var i = 0; i < 200; i++)
        {
            var port = Interlocked.Increment(ref _nextPort);
            if (port > 65000) Interlocked.Exchange(ref _nextPort, 17950);
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            try { listener.Start(); listener.Stop(); return port; }
            catch (System.Net.Sockets.SocketException) { /* 占用,换下一个 */ }
        }
        throw new InvalidOperationException("找不到空闲端口");
    }

    [Fact]
    public async Task StartAsync_BindsLoopbackOnly_AndServesMcpEndpoint()
    {
        var port = FreePort();
        await using var host = new McpServerHost(port, "test-token", null!);

        await host.StartAsync();

        Assert.True(host.IsRunning);
        Assert.Equal($"http://127.0.0.1:{port}/mcp", host.BaseUrl);

        using var client = new HttpClient();
        var resp = await client.PostAsync(
            host.BaseUrl,
            new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task StartAsync_WithoutToken_RejectsUnauthorized()
    {
        var port = FreePort();
        await using var host = new McpServerHost(port, "secret-token", null!);
        await host.StartAsync();

        using var client = new HttpClient();
        var resp = await client.PostAsync(host.BaseUrl,
            new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
                System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, resp.StatusCode);
    }
```

> ⚠️ **SDK 2.3.0 实证修正(2026-11-01,见 spec 附录 A/B)**:
> - HTTP 请求**必须带 `Accept: application/json, text/event-stream`**,否则返回 **406**。上面两个测试的 `PostAsync` 都要补这个头(用 `HttpRequestMessage` 设 `request.Headers.Add("Accept", "application/json, text/event-stream")`)。
> - `WithTools<T>()` 的 `T` **必须非静态** —— `HealthTools` 要写成 `public sealed class HealthTools`(不是 `static class`)。
> - `WithTools(IEnumerable<Type>)` 在 2.3.0 **是坏的**(注册 0 个 tool)。
> - `WithTools<T>()` 虽能注册,但 **description 恒为空**(SDK 不把 XML `<summary>` 转成 description)⇒ **禁用**;一律走 `McpToolFactory.CreateStatic/CreateInstance` 显式构造 + 显式 description。

```csharp
    [Fact]
    public async Task StopAsync_ReleasesPort()
    {
        var port = FreePort();
        await using var host = new McpServerHost(port, "t", null!);
        await host.StartAsync();
        await host.StopAsync();

        Assert.False(host.IsRunning);
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        await Assert.ThrowsAnyAsync<System.Net.Sockets.SocketException>(async () =>
        {
            listener.Start();
            await Task.Yield();
        });
    }

    public void Dispose() { }
}
```

**Step 3: 跑测试确认失败(RED)**

```powershell
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --configuration Debug --filter "FullyQualifiedName~McpServerHostTests"
```

Expected: 编译失败(`McpServerHost` 不存在)。

**Step 4: csproj 加依赖**

`src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj` 追加:

```xml
  <ItemGroup>
    <PackageReference Include="ModelContextProtocol" Version="2.3.0" />
    <PackageReference Include="ModelContextProtocol.AspNetCore" Version="2.3.0" />
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
```

**Step 5: 实现 `McpServerHost`**

`src-wpf/ComfyUI.Manager/Mcp/McpServerHost.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01):进程内 MCP server 宿主。
///
/// 架构:嵌在 ComfyUI.Manager.exe 里(不是独立进程),由 Settings 的「启用 MCP」勾选框控制。
/// 好处:① 单进程单写者 —— 不会跟 GUI 抢 SQLite 锁;② tool 能触达 GUI,AI 的操作实时可见。
///
/// transport:Streamable HTTP(stateless),只绑 127.0.0.1 —— 不触发 Windows 防火墙弹窗。
/// 鉴权:固定 bearer token,常量时间比较。
/// </summary>
public sealed class McpServerHost : IAsyncDisposable
{
    private readonly int _port;
    private readonly string _bearerToken;
    private readonly ILoggerSink? _logger;
    private WebApplication? _app;
    private CancellationTokenSource? _cts;

    /// <summary>日志出口(避免为了日志把 AppLogger 拖进 MCP 层)。</summary>
    public interface ILoggerSink
    {
        void Warn(string message);
        void Info(string message);
    }

    public McpServerHost(int port, string bearerToken, ILoggerSink? logger)
    {
        if (port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "端口必须在 1024-65535");
        if (string.IsNullOrWhiteSpace(bearerToken))
            throw new ArgumentException("bearerToken 不能为空", nameof(bearerToken));
        _port = port;
        _bearerToken = bearerToken;
        _logger = logger;
    }

    public bool IsRunning => _app is not null;
    public string BaseUrl => $"http://127.0.0.1:{_port}/mcp";

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_app is not null) return;

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(McpServerHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });
        // CreateSlimBuilder 默认不带 console logger —— WPF WinExe 没有 console,避免噪音。
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(o =>
        {
            // 只绑 loopback:不弹防火墙、不暴露到局域网
            o.ListenLocalhost(_port);
        });

        builder.Services.AddMcpServer()
            .WithHttpTransport(options =>
            {
                // stateless:不跟踪 session,无需 per-client 隔离
                options.SessionMode = HttpServerSessionMode.Stateless;
            })
            .WithTools<HealthTools>();

        var app = builder.Build();

        // Host 头白名单 —— 防 DNS rebinding(本地 server 被浏览器经攻击者域名打到)。
        app.Use(async (ctx, next) =>
        {
            var host = ctx.Request.Host.Host;
            if (host is not ("localhost" or "127.0.0.1" or "::1"))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await next();
        });

        // bearer token —— 常量时间比较,防时序侧信道
        app.Use(async (ctx, next) =>
        {
            var header = ctx.Request.Headers.Authorization.ToString();
            const string prefix = "Bearer ";
            var ok = header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                     && CryptographicEquals(header[prefix.Length..], _bearerToken);
            if (!ok)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next();
        });

        app.MapMcp("/mcp");

        await app.StartAsync(ct);

        _app = app;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _logger?.Info($"MCP server 已启动:{BaseUrl}");
    }

    private static bool CryptographicEquals(string a, string b)
    {
        var ba = System.Text.Encoding.UTF8.GetBytes(a);
        var bb = System.Text.Encoding.UTF8.GetBytes(b);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_app is null) return;
        var app = _app;
        _app = null;
        try
        {
            await app.StopAsync(ct);
        }
        finally
        {
            await app.DisposeAsync();
            _cts?.Dispose();
            _cts = null;
            _logger?.Info("MCP server 已停止");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
```

`src-wpf/ComfyUI.Manager/Mcp/Tools/HealthTools.cs`:

```csharp
using ModelContextProtocol.Server;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>
/// v1.0.0.x (2026-11-01):MCP 存活探针 —— AI 连上后第一个该调的 tool。
/// </summary>
[McpServerToolType]
public static class HealthTools
{
    [McpServerTool(Name = "mcp_ping")]
    public static string Ping() => "pong";
}
```

> 🔴 **这段是 Task 1 的【原始草稿】,已被 Task 1 的实证推翻,不要照抄**(Task 1 评审 F2/F4):
> - `public static class HealthTools` —— **静态类不能作类型实参,编译失败 CS0718**。实际实现是 `public sealed class HealthTools`(方法可以是 static)。
> - `[McpServerToolType]` / `[McpServerTool(Name = ...)]` 特性路线 —— **description 恒为空**(SDK 不把 XML 注释变成 description,特性也没有 `Description` 属性)⇒ **已废**。实际实现走 `McpToolFactory.CreateStatic/CreateInstance` 显式构造 descriptor + 显式 description(Ruling 7)。
>
> **实际落地代码**:`src-wpf/ComfyUI.Manager/Mcp/Tools/HealthTools.cs` 与 `Mcp/McpToolFactory.cs`。

> 若 Step 1 验证出的特性名 / `WithTools<T>` 约束与此不同,**以 Step 1 的实证为准**修正本文件与 `McpServerHost`。

**Step 6: 跑测试确认通过(GREEN)**

```powershell
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --configuration Debug --filter "FullyQualifiedName~McpServerHostTests"
```

Expected: 3 passed。

**Step 7: 提交**

```powershell
git add src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj `
        src-wpf/ComfyUI.Manager/Mcp/McpServerHost.cs `
        src-wpf/ComfyUI.Manager/Mcp/Tools/HealthTools.cs `
        tests-wpf/ComfyUI.Manager.Tests/Mcp/McpServerHostTests.cs
git commit -m "feat(mcp): T1 — SDK 依赖 + 进程内 MCP host 骨架(可启停,loopback + token)

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 2: Settings 契约(McpEnabled / McpPort / McpToken)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Models/Settings.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Data/SettingsRepositoryMcpTests.cs`

**Interfaces:**
- Consumes: `SettingsRepository`(`Data/SettingsRepository.cs:68`)、`InfSettingsSerializer`(反射驱动,加属性即自动读写)
- Produces:
  ```csharp
  // Models/Settings.cs
  [JsonPropertyName("mcp_enabled")]  public bool   McpEnabled { get; set; }
  [JsonPropertyName("mcp_port")]     public int    McpPort    { get; set; } = 17890;
  [JsonPropertyName("mcp_token")]    public string McpToken  { get; set; } = "";
  ```

**Step 1: 写失败的测试(RED)**

`tests-wpf/ComfyUI.Manager.Tests/Data/SettingsRepositoryMcpTests.cs`:

```csharp
using System;
using System.IO;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

public sealed class SettingsRepositoryMcpTests : IDisposable
{
    private readonly string _dir;
    private readonly string _infPath;

    public SettingsRepositoryMcpTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "settings-mcp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _infPath = Path.Combine(_dir, "settings.inf");
    }

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    [Fact]
    public void Defaults_McpDisabled_DefaultPort()
    {
        var s = new Settings();
        Assert.False(s.McpEnabled);
        Assert.Equal(17890, s.McpPort);
    }

    [Fact]
    public void RoundTrip_PersistsMcpFields()
    {
        var repo = new SettingsRepository(_infPath);
        repo.Save(new Settings { McpEnabled = true, McpPort = 18000, McpToken = "tok-abc" });

        var loaded = new SettingsRepository(_infPath).Load();

        Assert.True(loaded.McpEnabled);
        Assert.Equal(18000, loaded.McpPort);
        Assert.Equal("tok-abc", loaded.McpToken);
    }

    [Fact]
    public void Load_MissingFile_KeepsMcpDefaults()
    {
        var loaded = new SettingsRepository(_infPath).Load();
        Assert.False(loaded.McpEnabled);
        Assert.Equal(17890, loaded.McpPort);
    }
}
```

**Step 2: 跑测试确认失败(RED)**

```powershell
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --configuration Debug --filter "FullyQualifiedName~SettingsRepositoryMcpTests"
```

Expected: 编译失败(`McpEnabled` 不存在)。

**Step 3: 实现**

`src-wpf/ComfyUI.Manager/Models/Settings.cs` —— 在 `ThemeModeMigrated` 之后追加:

```csharp
    // v1.0.0.x (2026-11-01):MCP 功能开关与配置(Settings 勾选框控制)。
    // McpEnabled = 勾选即启用 MCP server;不勾 = 完全不启用(不监听端口、不起线程)。
    // McpToken 首次启用时生成(RandomNumberGenerator 32 字节 hex),存盘后供 MCP 客户端
    // 配置 Authorization: Bearer <token> 使用 —— 禁止写入日志。
    [JsonPropertyName("mcp_enabled")] public bool McpEnabled { get; set; }
    [JsonPropertyName("mcp_port")] public int McpPort { get; set; } = 17890;
    [JsonPropertyName("mcp_token")] public string McpToken { get; set; } = "";
```

同时在 `Settings.CopyInto` 的「—— 基础 / 显示 ——」段追加:

```csharp
        target.McpEnabled = source.McpEnabled;
        target.McpPort = source.McpPort;
        target.McpToken = source.McpToken;
```

**Step 4: 跑测试确认通过(GREEN)**

```powershell
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --configuration Debug --filter "FullyQualifiedName~SettingsRepositoryMcpTests"
```

Expected: 3 passed。

**Step 5: 提交**

```powershell
git add src-wpf/ComfyUI.Manager/Models/Settings.cs `
        tests-wpf/ComfyUI.Manager.Tests/Data/SettingsRepositoryMcpTests.cs
git commit -m "feat(mcp): T2 — Settings 契约(McpEnabled / McpPort / McpToken)

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 3: 错误契约 McpErrorMapper

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Mcp/McpErrorMapper.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/McpErrorMapperTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  ```csharp
  namespace ComfyUI.Manager.Mcp;

  public sealed record McpError(string Code, string Message, IReadOnlyDictionary<string, string>? Detail = null)
  {
      public override string ToString() => $"{Code}: {Message}";
  }

  public static class McpErrorMapper
  {
      public const string EnvNotFound      = "ENV_NOT_FOUND";
      public const string NodeNotFound     = "NODE_NOT_FOUND";
      public const string EnvCreateFailed  = "ENV_CREATE_FAILED";
      public const string PortInUse        = "PORT_IN_USE";
      public const string GitFailed        = "GIT_FAILED";
      public const string PipFailed        = "PIP_FAILED";
      public const string ConfirmRequired  = "CONFIRM_REQUIRED";
      public const string ConfirmInvalid   = "CONFIRM_INVALID";
      public const string Internal         = "INTERNAL";

      public static McpError Map(Exception ex);
  }
  ```

**Step 1: 写失败的测试(RED)**

```csharp
using System;
using System.Collections.Generic;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

public sealed class McpErrorMapperTests
{
    [Fact]
    public void Map_UnknownException_ReturnsInternal_WithoutStackTrace()
    {
        var ex = new InvalidOperationException("boom");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.Internal, err.Code);
        Assert.DoesNotContain("at ", err.Message);   // 不泄漏 stack
        Assert.DoesNotContain(nameof(InvalidOperationException), err.Message);
    }

    [Fact]
    public void Map_CreateEnvException_ReturnsEnvCreateFailed_WithCode()
    {
        var ex = new CreateEnvException("NO_TEMPLATE", "没有可用模板");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.EnvCreateFailed, err.Code);
        Assert.Contains("没有可用模板", err.Message);
    }

    [Fact]
    public void Map_ServiceLaunchException_ReturnsPortInUse()
    {
        var ex = new ServiceLaunchException("端口 8188 被占用");
        var err = McpErrorMapper.Map(ex);

        Assert.Equal(McpErrorMapper.PortInUse, err.Code);
    }
}
```

> `CreateEnvException` / `ServiceLaunchException` 的实际构造签名以源码为准 —— 实现前先 grep `Services/EnvCreatorService.cs:96` 与 `Infrastructure/ProcessLauncher.cs` 的异常类定义,按真实签名调整测试。

**Step 2: 跑测试确认失败(RED)** —— 编译失败(`McpErrorMapper` 不存在)。

**Step 3: 实现**

`src-wpf/ComfyUI.Manager/Mcp/McpErrorMapper.cs`:

```csharp
using System;
using System.Collections.Generic;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp;

/// <summary>v1.0.0.x (2026-11-01):MCP 结构化错误。</summary>
public sealed record McpError(string Code, string Message, IReadOnlyDictionary<string, string>? Detail = null)
{
    public override string ToString() => $"{Code}: {Message}";
}

/// <summary>
/// v1.0.0.x (2026-11-01):异常 → MCP 结构化错误映射。
///
/// 原则:① 永远不把 stack trace 泄漏给 AI(那是内部实现细节,还会帮攻击者定位);
/// ② 已知异常类型映射到稳定错误码,AI 能据此决定下一步;
/// ③ 未分类异常一律 INTERNAL + 原始 message(不含类型名与堆栈)。
/// </summary>
public static class McpErrorMapper
{
    public const string EnvNotFound     = "ENV_NOT_FOUND";
    public const string NodeNotFound    = "NODE_NOT_FOUND";
    public const string EnvCreateFailed = "ENV_CREATE_FAILED";
    public const string PortInUse       = "PORT_IN_USE";
    public const string GitFailed       = "GIT_FAILED";
    public const string PipFailed       = "PIP_FAILED";
    public const string ConfirmRequired = "CONFIRM_REQUIRED";
    public const string ConfirmInvalid  = "CONFIRM_INVALID";
    public const string Internal        = "INTERNAL";

    public static McpError Map(Exception ex)
    {
        switch (ex)
        {
            case CreateEnvException ce:
                return new McpError(EnvCreateFailed, ce.Message);

            case ServiceLaunchException sle:
                return new McpError(PortInUse, sle.Message);

            case GitOperationException goe:
                return new McpError(GitFailed, goe.Message);

            case RequirementsInstallException rie:
                return new McpError(PipFailed, rie.Message);

            case McpConfirmException mce:
                return new McpError(mce.Code, mce.Message);

            default:
                return new McpError(Internal, ex.Message);
        }
    }
}

/// <summary>v1.0.0.x (2026-11-01):confirmToken 相关异常(由 McpConfirmStore 抛)。</summary>
public sealed class McpConfirmException : Exception
{
    public string Code { get; }
    public McpConfirmException(string code, string message) : base(message) => Code = code;
}
```

> `GitOperationException` / `RequirementsInstallException` 若不存在,删掉对应 case 并在 spec 附录记录(不要为了凑错误码造异常类)。

**Step 4: 跑测试确认通过(GREEN)**

**Step 5: 提交**

```powershell
git add src-wpf/ComfyUI.Manager/Mcp/McpErrorMapper.cs `
        tests-wpf/ComfyUI.Manager.Tests/Mcp/McpErrorMapperTests.cs
git commit -m "feat(mcp): T3 — 结构化错误契约 McpErrorMapper

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 4: L1 只读 tool —— 系统类与市场类(7 个)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/SystemTools.cs`
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/MarketTools.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/SystemToolsTests.cs`

**Interfaces:**
- Consumes:
  - `DashboardService.GetSnapshotAsync(ct)` — `Services/DashboardService.cs:94`
  - `GlobalSearchService.BuildAsync(ct)` — `Services/GlobalSearchService.cs:44` + `Search/SearchIndex.cs:49`
  - `SystemInfoCollector.CollectAsync(ct)` — `Services/SystemInfoCollector.cs:67`
  - `BaseEnvProfileLoader.LoadAsync(ct)` — `Data/BaseEnvProfileLoader.cs:84`
  - `ModelMarketplaceService.LoadAllAsync(query, maxResultsPerSource, sourceFilter, progress, includeNsfw, baseModel, ct)` — `Services/ModelMarketplaceService.cs:53`
  - `WorkflowMarketplaceService.LoadAllAsync(query, maxResultsPerSource, ct)` — `Services/WorkflowMarketplaceService.cs:34`
  - `CatalogRepository.Search(query, limit)` — `Data/CatalogRepository.cs:41`
- Produces: tool 名 `dashboard_snapshot` / `global_search` / `sysinfo` / `base_env_profiles` / `model_search` / `workflow_search` / `catalog_search`

**Step 1: 写失败的测试(RED)** —— 每个 tool 至少 1 例:参数校验 + 空结果不抛。

**Step 2: 跑测试确认失败(RED)**

**Step 3: 实现**

> 🔴 **本段已于 2026-11-01 修订(Task 1 评审 F2/F4)** —— 原文本里的
> `[McpServerToolType]` + `[McpServerTool(Name = ...)]` **特性路线已废**:
> SDK 2.3.0 **不把 XML 注释变成 description**,特性上也**没有** `Description` 属性
> ⇒ 纯特性路线 **description 恒为空**,AI 判断不了 tool 语义 = 功能性缺陷。
> 原文本里「静态类也能工作」的说法**也是错的** —— C# 语言层面静态类不能作类型实参(**CS0718**)。
>
> **权威顺序**:`.superpowers/sdd/2026-11-01-mcp-server/mcp-tool-conventions.md`
> > `task-4-research.md` > 本 plan 的示例文本。
>
> **tool 形状(Ruling 7 / Ruling 12)**:非静态类 + **构造注入** + 标量入参 + **显式 description**。

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ComfyUI.Manager.Mcp.Tools;

/// <summary>v1.0.0.x (2026-11-01):L1 只读 tool —— 系统状态类。
/// 依赖走【构造注入】(不进 JSON schema);其余参数是 AI 传的标量。</summary>
public sealed class SystemTools
{
    private readonly IDashboardService _dashboard;

    public SystemTools(IDashboardService dashboard) => _dashboard = dashboard;

    public async Task<string> DashboardSnapshotAsync(CancellationToken ct)
    {
        var snapshot = await _dashboard.GetSnapshotAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(snapshot, JsonOpts);
    }

    // global_search / sysinfo / base_env_profiles 同形状。

    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };
}
```

注册(Ruling 7 —— **显式给 name + description,description 为空即在注册时抛**):

```csharp
McpToolFactory.CreateInstance<SystemTools>(
    nameof(SystemTools.DashboardSnapshotAsync),
    "dashboard_snapshot",
    "取当前仪表盘快照。返回 JSON 字符串,含环境总数/运行中数量/磁盘占用等。无需参数。");
```

> 其余 SDK 事实(`ToolCollection` 默认 null、`WithTools(IEnumerable<Type>)` 是坏的、
> `WithTools(IEnumerable<McpServerTool>)` 的重载绑定坑)见 **spec 附录 A / 附录 B**。

`MarketTools.cs` 同形状,tool 名 `model_search` / `workflow_search` / `catalog_search`。


**Step 4: 跑测试确认通过(GREEN)**

**Step 5: 提交**

```powershell
git add src-wpf/ComfyUI.Manager/Mcp/Tools/SystemTools.cs `
        src-wpf/ComfyUI.Manager/Mcp/Tools/MarketTools.cs `
        tests-wpf/ComfyUI.Manager.Tests/Mcp/SystemToolsTests.cs
git commit -m "feat(mcp): T4 — L1 只读 tool(系统状态 + 市场搜索,7 个)

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 5: L1 只读 tool —— env / node 类(6 个)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/EnvTools.cs`
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/NodeTools.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/EnvToolsTests.cs`

**Interfaces:**
- Consumes:
  - `EnvironmentRepository.ListAll()` — `Data/EnvironmentRepository.cs:39`
  - `EnvironmentRepository.Get(envId)` — `Data/EnvironmentRepository.cs:65`
  - `EnvComponentReportBuilder.BuildAsync(env, ct)` — `Services/EnvComponentReportBuilder.cs:70`
  - `ProcessLauncher.LogFilePath(envName, envId)` — `Infrastructure/ProcessLauncher.cs:100`
  - `Services/LogTailer.cs`
  - `NodeRepository.ListByEnv(envId)` — `Data/NodeRepository.cs:37`
  - `NodeOperations.RescanAsync(envId, ct)` — `Services/NodeOperations.cs:647`
- Produces: tool 名 `env_list` / `env_get` / `env_component_report` / `env_log_tail` / `node_list` / `node_rescan`

**Step 1-5**:与 Task 4 同形状。`env_get` / `node_list` 目标不存在时抛 `KeyNotFoundException` → 由 `McpErrorMapper` 映射成 `ENV_NOT_FOUND` / `NODE_NOT_FOUND`(若 `McpErrorMapper` 无此分支,在 Task 3 里补 `NotFoundException` case)。

`node_rescan` 会写 DB(重扫 `custom_nodes/`)—— 归 L2 更准确,**放 Task 5 但在 spec 附录标注它有写副作用**。

**Step 5: 提交**

```powershell
git add src-wpf/ComfyUI.Manager/Mcp/Tools/EnvTools.cs `
        src-wpf/ComfyUI.Manager/Mcp/Tools/NodeTools.cs `
        tests-wpf/ComfyUI.Manager.Tests/Mcp/EnvToolsTests.cs
git commit -m "feat(mcp): T5 — L1 只读 tool(env + node,6 个)

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## Task 6: L2 写 tool —— env 生命周期(3 个)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/EnvLifecycleTools.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/EnvLifecycleToolsTests.cs`

**Interfaces:**
- Consumes:
  - `EnvCreatorService.CreateAsync(...)` — `Services/EnvCreatorService.cs:114`
  - `ProcessLauncher.StartEnvAsync(env, ct)` — `Infrastructure/ProcessLauncher.cs:136`
  - `ProcessLauncher.StopEnvAsync(env, timeoutSeconds, ct)` — `Infrastructure/ProcessLauncher.cs:418`
- Produces: tool 名 `env_create` / `env_start` / `env_stop`

**Step 1-3**:同 Task 4 形状。`env_create` 参数 `{ name, templateKind, pythonExe?, port?, notes? }`;`templateConfig` 从 `Settings.Templates[kind]` 取(照抄 `CreateEnvDialogViewModel` 的取值逻辑,不要重造)。`env_start` 返回 `{ port, logFilePath }`。

**Step 4**:跑测试。

**Step 5: 提交**

---

## Task 7: L2 写 tool —— node 生命周期(3 个)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/NodeLifecycleTools.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/NodeLifecycleToolsTests.cs`

**Interfaces:**
- Consumes:
  - `NodeOperations.InstallAsync(...)` — `Services/NodeOperations.cs:104`
  - `NodeOperations.UpgradeAsync(...)` — `:424`
  - `NodeOperations.RollbackAsync(...)` — `:500`
- Produces: tool 名 `node_install` / `node_upgrade` / `node_rollback`

`node_install` 的 `pipRequirements` 传 null 即跳过 diff 检查;`node_rollback` 是 `git reset --hard` —— **不可逆**,归入 Task 8 的 confirm 护栏范围(本 task 先实现,**护栏在 Task 8 补上**,Task 8 完成后 `node_rollback` 才暴露给 AI)。

---

## Task 8: 护栏 —— McpConfirmStore + preview tool(3 个)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Mcp/McpConfirmStore.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/McpConfirmStoreTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  ```csharp
  namespace ComfyUI.Manager.Mcp;

  public sealed class McpConfirmStore
  {
      public McpConfirmStore(TimeSpan? ttl = null);
      public string Issue(string toolName, string targetId, string summary);
      public bool TryConsume(string toolName, string targetId, string token);
      public void Purge();
  }
  ```
  + tool 名 `env_delete_preview` / `node_uninstall_preview` / `bulk_update_preview`

**Step 1: 写失败的测试(RED)** —— 4 条:
- `Issue_Then_TryConsume_Succeeds_AndIsOneShot`(第二次消费失败)
- `TryConsume_WrongTool_Fails`
- `TryConsume_WrongTarget_Fails`
- `TryConsume_Expired_Fails`(用 `TimeProvider` 注入假时间,或把 ttl 设成极短 + `Task.Delay`)

**Step 3: 实现**

```csharp
using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01):破坏性操作的二次确认票据。
///
/// 流程:AI 调 `xxx_preview` → 拿到「将要发生什么」的清单 + 一个 confirmToken →
/// 把清单念给用户 → 用户同意 → AI 调 `xxx(targetId, confirmToken)`。
/// token 一次性(消费即删)、绑定 (tool 名, 目标 id)、有 TTL。
/// </summary>
public sealed class McpConfirmStore
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;

    public McpConfirmStore(TimeSpan? ttl = null) => _ttl = ttl ?? TimeSpan.FromMinutes(5);

    private sealed record Entry(string ToolName, string TargetId, string Token, DateTimeOffset ExpiresAt);

    public string Issue(string toolName, string targetId, string summary)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var key = Key(toolName, targetId);
        _entries[key] = new Entry(toolName, targetId, token, DateTimeOffset.UtcNow.Add(_ttl));
        return token;
    }

    public bool TryConsume(string toolName, string targetId, string token)
    {
        var key = Key(toolName, targetId);
        if (!_entries.TryRemove(key, out var entry)) return false;   // 取出即删 → 一次性
        if (entry.ExpiresAt < DateTimeOffset.UtcNow) return false;
        if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(entry.Token),
                System.Text.Encoding.UTF8.GetBytes(token ?? "")))
        {
            return false;
        }
        return true;
    }

    public void Purge()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _entries) if (kv.Value.ExpiresAt < now) _entries.TryRemove(kv.Key, out _);
    }

    private static string Key(string toolName, string targetId) => $"{toolName}{targetId}";
}
```

`summary` 参数当前未落库 —— **要么用它(把摘要随 token 存进 Entry,`preview` tool 返回摘要),要么删掉这个参数**。实现时选后者(简化)并在 spec 附录记录。

**Step 5: 提交**

---

## Task 9: L3 破坏性 tool(3 个)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/DestructiveTools.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/DestructiveToolsTests.cs`

**Interfaces:**
- Consumes:
  - `EnvDeleterService.DeleteAsync(env, ct)` — `Services/EnvDeleterService.cs:49`
  - `NodeOperations.UninstallAsync(envId, nodeId, ct)` — `Services/NodeOperations.cs:594`
  - `BulkUpdateOrchestrator.StartAsync(jobs, ct, log)` — `Services/BulkUpdateOrchestrator.cs:121`
  - Task 8 的 `McpConfirmStore`
- Produces: tool 名 `env_delete` / `node_uninstall` / `bulk_update`(+ Task 8 的 3 个 preview)

**行为**:`confirmToken` 缺失 → 抛 `McpConfirmException(ConfirmRequired, ...)`;不匹配 → `ConfirmInvalid`。`env_delete` 的 preview 必须返回「将删除:环境名 / 路径 / 节点数」等结构化摘要。

**Step 5: 提交**

---

## Task 10: L2 写 tool —— 依赖 / 基础环境 / 下载 / settings(7 个)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/DependencyTools.cs`
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/DownloadTools.cs`
- Create: `src-wpf/ComfyUI.Manager/Mcp/Tools/SettingsTools.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/DependencyToolsTests.cs`

**Interfaces:**
- Consumes:
  - `RequirementsInstaller.InstallAsync(env, logProgress, ct)` — `Services/RequirementsInstaller.cs:82`
  - `RequirementsUninstaller.UninstallAsync(...)` — `Services/RequirementsUninstaller.cs:65`
  - `BaseEnvInstaller.InstallAsync(envIds, profile, progress, ct)` — `Services/BaseEnvInstaller.cs:94`
  - `ModelDownloader.DownloadAsync(version, modelsDir, log, progress, kindOverride, ct)` — `Services/ModelDownloader.cs:86`
  - `DownloadsQueueService.Enqueue(model, version, kind, targetPath)` — `Services/DownloadsQueueService.cs:162`
  - `SettingsRepository.Load()` / `Save(s)` — `Data/SettingsRepository.cs:68`
- Produces: tool 名 `requirements_install` / `requirements_uninstall` / `base_env_install` / `model_download` / `downloads_enqueue` / `settings_get` / `settings_set`

**`settings_set` 硬约束**:`mcp_token` / `mcp_enabled` **禁止**被 patch 改(防止 AI 关掉 MCP 或改自己的 token)。实现:patch 应用后显式还原这两个字段,并在返回里说明。

**Step 5: 提交**

---

## Task 11: Settings UI —— 「MCP」分区

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml`
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/SettingsMcpSectionTests.cs`

**Interfaces:**
- Consumes: Task 2 的 `Settings` 字段;Task 1 的 `McpServerHost`
- Produces: `SettingsViewModel` 属性 `McpEnabled` / `McpPort` / `McpAddressText` / `McpTokenText` / `McpStatusText` / `CopyMcpTokenCommand`

**Step 1: 写失败的测试(RED)** —— `SettingsViewModel` 的 `McpEnabled` setter:
- 置 true → 调用 host 启动(用 fake host 接口)
- 启动失败 → **回滚为 false** + `McpStatusText` 含错误摘要

**Step 3: 实现**

`SettingsViewModel`:
- 新增 `McpEnabled` / `McpPort` 属性(setter 立即生效 + `MarkDirty` **不**用 —— 走立即保存模式,照 `EnableNsfwInMarketplace` 的写法)
- `McpEnabled` setter:`_mcpHost` 启停 + `_repo.Save(_settings)` + 失败回滚
- `McpTokenText` 只读(掩码显示),`CopyMcpTokenCommand` 写剪贴板
- 端口校验:1024-65535,越界 → 状态文本提示 + 不启动

`SettingsView.xaml`:在「基础」分区之后插入「MCP」分区(结构照现有 section 的 `TextBlock` + `StackPanel` 模式,CheckBox 用 `Style="{StaticResource MaterialCheckBox}"` —— 若无此资源则用裸 `CheckBox`,参照同文件其他 CheckBox 写法)。

**Step 5: 提交**

---

## Task 12: 生命周期接线(App 启动 / 退出 + 资源)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Mcp/McpLifecycleTests.cs`

**Interfaces:**
- Consumes: Task 1 `McpServerHost`、Task 2 `Settings`、Task 11 `SettingsViewModel`
- Produces: 无(纯接线)

**Step 3: 实现**

- `App.xaml.cs`:在 `MainWindow.Show()` **之后**、服务图齐备处读 `settings.McpEnabled` → 生成 token(空则生成)→ 起 host;启动失败只 `logger.Warn`,**不阻断启动**
- `App.OnExit`:`_mcpHost?.StopAsync()` → 再走既有 `EnvExitCleanupService` 流程
- **顺序约束**:MCP host 必须在 `ProcessLauncher` 之后启动(tool 要用它)

**Step 5: 提交**

---

## Task 13: 端到端集成测试 + 发布体积实测 + 文档

**Files:**
- Create: `tests-wpf/ComfyUI.Manager.Tests/Mcp/McpEndToEndTests.cs`
- Create: `release/bloat-audit-functest-2026-10-13/MCP_REPORT.md`
- Modify: `docs/superpowers/specs/2026-11-01-mcp-server-design.md`(附录补 SDK 实证签名)

**Step 1: 端到端测试**

用 SDK 自带 `McpClient` + `HttpClientTransport` 直连真起的 host:

```csharp
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

public sealed class McpEndToEndTests
{
    [Fact]
    public async Task ListTools_ContainsAllL1Tools()
    {
        var port = 17999;
        await using var host = new McpServerHost(port, "tok", null!);
        await host.StartAsync();

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"http://127.0.0.1:{port}/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer tok" },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();

        Assert.Contains(tools, t => t.Name == "env_list");
        Assert.Contains(tools, t => t.Name == "dashboard_snapshot");
    }
}
```

> 具体 `HttpClientTransportOptions` 字段名以 Task 1 的实证为准。

**Step 2: 发布体积实测**

```powershell
scripts/build_release.ps1
```
记录 publish 目录总大小,与 2026-10-12 bloat audit 的基线对比,写进 `MCP_REPORT.md`。

**Step 3: 全量回归**

```powershell
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj --configuration Debug
```
必须**跑出 summary**,且失败数不超过 2026-11-01 修复后的基线。

**Step 4: 提交**

---

## 附:Task 之间的依赖顺序

```
T1 (SDK+骨架) → T2 (Settings) → T3 (错误契约)
                    ↓
        ┌───────────┼───────────┐
     T4(系统/市场) T5(env/node)  T6/T7(写tool)
        └───────────┴───────────┘
                    ↓
              T8 (护栏) → T9 (破坏性tool)
                    ↓
              T10 (其余写tool)
                    ↓
              T11 (Settings UI) → T12 (生命周期) → T13 (集成+体积)
```

---

## 附:本计划未覆盖(留给二期)

- `--mcp-stdio` 命令行模式(兼容只支持 stdio 的老 MCP 客户端)—— 需先验证 `WinExe` 的 stdout 继承行为
- MCP client(让本 app 主动连别的 MCP server)
- resource 订阅 / 主动通知(需 stateful session)
- 远程访问(绑 0.0.0.0 + OAuth)—— 当前明确只做 localhost

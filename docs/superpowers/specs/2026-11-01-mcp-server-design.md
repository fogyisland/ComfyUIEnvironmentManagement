# MCP Server 设计规格 — ComfyUIEnvironmentManagement

**日期**: 2026-11-01
**状态**: 待用户评审
**来源**: 用户决策 2026-11-01 —— 「我们在设置可以勾选 MCP,勾选了 MCP 之后也就是启用 MCP 功能,没有勾选就不启用」

---

## 附录 A — MCP C# SDK 2.3.0 API 实证(2026-11-01,Task 1 Step 1)

由 Task 1 implementer 用**临时反射项目 + 真实 Kestrel 端到端**跑出来的结论,后续所有 task 以此为准。

| 事实 | 结论 |
|---|---|
| **tool 方法的依赖注入** | ✅ SDK **支持 `IServiceProvider` 作为 tool 方法参数** —— 它从 DI 容器自动绑定,**且不会进 JSON input schema**(这是关键:普通服务对象当参数会让 AI 去传它) |
| **tool 方法的参数绑定规则** | 默认**所有参数都是 AI 必填的 JSON schema 字段**。例外(自动绑定、**不进 schema**):`CancellationToken`、`IServiceProvider`、`McpServer`、`IProgress<T>`、`RequestContext<T>`。**具体服务类型当参数会被序列化成 AI 必填字段 —— 绝对禁止** |
| `WithTools<T>()` | `T` **必须是非静态类**(静态类不行,CS0718)。无 generic 约束 |
| **实例类构造注入** | ✅ 也支持:`WithTools<MyTools>()` + `MyTools(IMyDep dep)` → SDK **自动从容器解析构造参数**。但**每次调用都新建 tool 实例**(tool 类不要放状态) |
| `WithTools(IEnumerable<Type>)` | ⚠️ **2.3.0 里是坏的** —— 注册 0 个 tool,别用 |
| `WithToolsFromAssembly(assembly)` | ✅ 可用,扫描 `[McpServerToolType]` 类,静态/实例类都能发现 |
| **tool description** | ⚠️ **XML 注释不会自动变成 description**(实测 `AIFunctionFactory` 返回空)。`McpServerToolAttribute` **没有** `Description` 属性 → 必须用 `McpServerToolCreateOptions.Description` 显式写 |
| `McpServerOptions.ToolCollection` | 类型 `McpServerPrimitiveCollection<McpServerTool>`,**默认是 `null` 不是空集** → `options => options.ToolCollection.Add(x)` 会 NRE,必须先整体 new 出来再赋值 |
| HTTP 客户端请求头 | ⚠️ 必须带 `Accept: application/json, text/event-stream`,否则 **406**;响应体是 **SSE 帧**(`event: message\ndata: {...}`),不是裸 JSON |
| `HttpServerSessionMode` | 命名空间 `ModelContextProtocol.AspNetCore`(不是 `.Server`)。`Stateless` 推荐(不跟踪 session;实测无需 initialize 即可 `tools/list`) |
| `MapMcp("/mcp")` | 路由参数正常,Streamable HTTP 端点挂在该路由 |
| `McpServerTool.Create(...)` | 4 个重载,含 `Create(MethodInfo, Func<RequestContext,object>, options)` —— 可每请求从 `ctx.Services` 解析依赖并显式设 description |

### ⇒ tool 的正确形状(取代 §7 里"静态方法 + 服务参数"的写法)

> ⚠️ **本节已于 2026-11-01 修订**(Task 1 评审发现)。原示例用的是
> `[McpServerToolType]` + `[McpServerTool(Name = ...)]` 特性路线 —— **那条路线已废**:
> SDK **不把 XML `<summary>` 变成 description**,而 `[McpServerTool]` 特性**也没有**
> `Description` 属性 ⇒ 纯特性路线的 **description 恒为空**,AI 判断不了 tool 语义
> = 功能性缺陷。**一律走 `McpToolFactory` 显式构造 descriptor + 显式 description。**

```csharp
// ✅ 正确:非静态类 + 构造注入 + 显式 description
// ⚠️ tool 类必须是【非静态】类 —— C# 语言层面静态类不能作类型实参(CS0718),
//    与 SDK 无关。tool 【方法】可以是 static。
public sealed class SystemTools
{
    private readonly IDashboardService _dashboard;          // 依赖走构造注入

    public SystemTools(IDashboardService dashboard) => _dashboard = dashboard;

    public async Task<string> DashboardSnapshotAsync(CancellationToken ct)
    {
        var snapshot = await _dashboard.GetSnapshotAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(snapshot, JsonOpts);
    }
}

// 注册(Ruling 7:显式给 name + description,description 为空即抛)
McpToolFactory.CreateInstance<SystemTools>(
    nameof(SystemTools.DashboardSnapshotAsync),
    "dashboard_snapshot",
    "取当前仪表盘快照。返回 JSON 字符串,含环境总数/运行中数量/磁盘占用等。无需参数。");
```

**两条注入通道,二选一**:

| 通道 | 形状 | 何时选 |
|---|---|---|
| **构造注入**(首选) | tool 类构造函数收服务,`CreateInstance` 用 `ctx.Services` 造实例 | 依赖在构造期确定 —— **默认选这个**,可测性最好(测试可直接 `new SystemTools(fake)`) |
| `IServiceProvider` 参数 | 静态方法里 `sp.GetRequiredService<T>()` | 依赖要按调用时上下文动态选,或只有静态方法可用 |

两条路都不会把服务对象暴露给 AI(服务对象当参数会被序列化成 AI 必填的 schema 字段)。

**实测验证(2026-11-01,真实 Kestrel + SDK 自带 `McpClient` 端到端)**:

```
# 用特性路线时(已废弃)—— schema 为空、AI 看得见,但 description 恒为空:
TOOL dashboard_snapshot schema={"type":"object","properties":{}} desc=''
CALL: [{"type":"text","text":"{\"tag\":\"dep-ok\"}"}]
```

→ schema 为空(AI 无需传任何字段)、DI 成功解析、调用成功。

- tool 类必须是**非静态类**(注册用的),方法可以是 static —— 用 `IServiceProvider` 参数拿服务
- `IServiceProvider` 参数**不进 JSON schema** → AI 不会看到它
- `CancellationToken` 同样自动绑定且不进 schema
- 其余参数才进 schema,必须是标量 / DTO
- ⚠️ **tool description 不会从 XML 注释自动生成**(实测为空)。`McpServerToolAttribute` 也没有 `Description` 属性 → 若 tool 需要描述,走 `McpServerToolCreateOptions.Description`(即 `McpServerTool.Create(MethodInfo, createTargetFunc, options)` 路线);否则用 `McpServerOptions.ServerInstructions` 给全局说明
- ⚠️ `WithTools<T>()` **每次调用都新建 tool 实例** → tool 类不要放状态,状态放服务层

---

## 附录 B — 已知坑(2026-11-01 实证)

| 坑 | 表现 | 修法 |
|---|---|---|
| **缺 Accept 头** | HTTP **406** | 客户端请求必须带 `Accept: application/json, text/event-stream` |
| **响应体是 SSE 不是裸 JSON** | 拿到的是 `event: message\ndata: {...}\n\n` | 手写测试要按 SSE 解析;或直接用 SDK 的 `McpClient` + `HttpClientTransport` |
| **`WithTools(IEnumerable<Type>)` 是坏的** | 注册 0 个 tool,`ListTools` 返回空 | **改用 `McpToolFactory.CreateStatic/CreateInstance` 显式构造 descriptor**(不要改用 `WithTools<T>()` —— 那条路 description 恒为空,见 Ruling 7) |
| **`WithTools(IEnumerable<McpServerTool>)` 的重载绑定有坑**(Task 1 评审 F1) | `options.WithTools(_tools)` 里的 `_tools` 是 `List<McpServerTool>` ⇒ C# 更优函数成员会选**泛型**重载 `WithTools<TToolType>(...)`,不是 `IEnumerable` 重载。今天靠 SDK 一个**未文档化**的特判才工作;SDK 一改就**静默注册 0 个 tool**(不抛异常,AI 侧只表现为「工具不见了」) | **显式转型**:`.WithTools((IEnumerable<McpServerTool>)_tools)` |
| **服务对象守卫会误伤真实 DTO**(Task 1 评审 F3) | 守卫按命名空间前缀(`Services`/`.Data`/`.ViewModels`)+ 类型名后缀(`Service`/`Repository`/…)判定 ⇒ 仓库里大量 record(`GitResult` / `NodeOperationResult` / `RequirementsInstallResult` / `CreateStepReport` / `ProcessRunResult` …)全被判成服务对象而拒收;同时 `Infrastructure` / `Search` 命名空间(`LogTailer` / `VenvCreator` / `ComfySettingsWriter` / `SearchIndex`)被漏判放行 | 守卫需改为结构化判定(排除 `record` / 已知 DTO 目录)+ 补 `Infrastructure` / `Search` 前缀;**MCP 层自己的 DTO 放独立命名空间** `ComfyUI.Manager.Mcp.Tools` |
| **静态 tool 类** | 编译失败 CS0718 | `T` 必须非静态(方法可以是 static) |
| **`ToolCollection` 默认 null** | `options => options.ToolCollection.Add(x)` → NRE | 先 `o.ToolCollection = new McpServerPrimitiveCollection<McpServerTool>(...)` 再 Add |
| **XML 注释不生成 description** | tool description 恒为空 | 用 `McpServerToolCreateOptions.Description` 显式写 |
| **`WebApplication.CreateSlimBuilder`** | WinExe 里可用,且默认不带 console logger(适合 WPF 宿主) | 优先用它;Kestrel 只绑 `ListenLocalhost(port)` |
| **`ClearProviders()` 会连 ASP.NET Core 内部日志一起清掉** | 排障时看不到 Kestrel 日志 | 需要诊断时改成显式 `AddProvider`,别一刀切 |

---

## 附录 C — SDK 2.3.0 实证签名与契约细节(2026-11-03,T13 补)

> 附录 A 记的是「API 形状」,附录 B 记的是「踩过的坑」。
> 本附录记的是**第三类**:plan 里写错、或压根没写的**精确签名与契约细节** ——
> 全部是 T1-T13 期间**实证**出来的,不是推断。

### C.1 client 侧 API 的真实签名(SDK 2.3.0)

| API | 真实签名 | 要点 |
|---|---|---|
| `HttpClientTransport` ctor | `#ctor(HttpClientTransportOptions, ILoggerFactory)` / `#ctor(HttpClientTransportOptions, HttpClient, ILoggerFactory, Boolean)` | **只有这两个重载** ⇒ 单参 `new HttpClientTransport(options)` 能否编译**取决于 `ILoggerFactory` 是否有默认值** —— XML 文档证明不了 ⇒ **不要赌**,用四参写法 |
| `McpClient.CreateAsync` | `CreateAsync(IClientTransport, McpClientOptions, ILoggerFactory, CancellationToken)` | **四个参数**;只写 `transport` 同上 ⇒ 用完整四参写法 |
| `McpClient.ListToolsAsync` | `(ListToolsRequestParams, CancellationToken)` / `(RequestOptions, CancellationToken)` | 两个重载,无参调用走 `(RequestOptions, CancellationToken)` |
| `McpClient.CallToolAsync` | `(CallToolRequestParams, CancellationToken)` / `(String, IReadOnlyDictionary<String, Object>, IProgress<ProgressNotificationValue>, RequestOptions, CancellationToken)` | 第一个是结构化调用(本项目用的),第二个是便捷调用 |

### C.2 `HttpClientTransportOptions` 的全部字段

| 字段 | 说明 |
|---|---|
| `Endpoint` | 目标 URL(本项目是 `http://127.0.0.1:{port}/mcp`) |
| `AdditionalHeaders` | `IDictionary<string,string>` —— **确实存在**(旧版文档误报「没有」) |
| `TransportMode` | `HttpTransportMode`,默认 `AutoDetect` ⇒ **优先 Streamable HTTP** |
| `ConnectionTimeout` | 连接超时 |
| `KnownSessionId` | 已知 session id(本项目 stateless,用不到) |
| `OAuth` | OAuth 配置 |
| `Name` | transport 名 |
| `OwnsSession` | 是否拥有 session |
| `EnableStandaloneGetStream` | 是否允许独立 GET 流 |
| `MaxReconnectionAttempts` | 重连最大次数 |
| `DefaultReconnectionInterval` | 默认重连间隔 |

### C.3 `HttpTransportMode` 的取值

`AutoDetect`(默认)/ `StreamableHttp` / `Sse` —— 只有这 **3** 个。

### C.4 认证的**正确**做法

```csharp
http.DefaultRequestHeaders.Authorization =
    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
```

⚠️ **不是** `AdditionalHeaders`。虽然 `AdditionalHeaders` 确实存在,
但走 `HttpClient.DefaultRequestHeaders.Authorization` 让 `HttpClient` 直接带上标准
`Authorization` 头 ⇒ 服务端 `ctx.Request.Headers.Authorization` 天然能读到。
T1 已实证这条路可行 ⇒ **不换**。

⚠️ **握手 `params` 必须完整**:只发 `"params":{}` 会让服务端在反序列化后处理阶段抛异常
⇒ 返回 **HTTP 500**(不是 400/406)。完整形态必须带齐三个字段:
`protocolVersion`(如 `"2025-06-18"`)/ `capabilities` / `clientInfo`。
⇒ 这是 T13 e2e 实测出来的(附录 B 未覆盖)。

### C.5 入参 vs 出参的命名 —— **各写各的**

| 方向 | 规则 | 依据 |
|---|---|---|
| **入参**(AI 传给 tool 的参数) | **camelCase** | SDK 用自己的 serializer 绑定 |
| **出参**(tool 返回的 JSON) | **snake_case** | 靠**显式** `[property: JsonPropertyName]` |

🔴 **不是**靠命名策略 —— `McpToolRunner.JsonOpts` **没有设** `PropertyNamingPolicy`。
⇒ 同一个 record 里的对外属性**要么全写 `JsonPropertyName`,要么全不写**
(混着写会出现一半 camelCase 一半 snake_case)。

### C.6 schema 的 `required` 判定

C# 参数**给了默认值 ⇒ 不进 schema 的 `required`** ⇒ 契约上必填的参数**不能给默认值**。
(SDK 从参数是否可选推导 `required`,而 C# 的「可选」= 有默认值 —— 两者语义相反。)

### C.7 tool 实例的构造时机

`McpToolFactory.CreateInstance<TTool>` 的 `createTargetFunc` 是:

```csharp
ctx => ActivatorUtilities.CreateInstance<TTool>(ctx.Services)
```

⇒ **tool 实例是「被调用时」才从 DI 解析的**,不是注册时。

⇒ 由此推出的两条实用结论:

| 做什么 | 需要注册业务服务吗 |
|---|---|
| 只 `ListToolsAsync()` | **不需要** —— 描述符在注册期就已固化,不含服务实例 |
| 真调 `env_list` / `dashboard_snapshot` | **需要** —— `EnvTools` 要 `IEnvironmentRepository` + `EnvComponentReportBuilder` + `AppLogger`;`SystemTools` 要 `IDashboardService` + `IGlobalSearchService` + `SystemInfoCollector` + `BaseEnvProfileLoader` |

⇒ T13 的端到端测试据此只做「层 1」(只列不调)⇒ **零 DI 依赖、不碰数据库**。

---

## 1. 背景与目标

ComfyUIEnvironmentManagement 是 WPF 桌面应用(.NET 8 / MVVM),管理 ComfyUI 环境、节点、模型、工作流。用户希望通过 **MCP(Model Context Protocol)** 让 AI 客户端(Claude Desktop / Claude Code / Cursor 等)直接驱动本应用的既有能力。

**目标**

1. 在 **Settings 里加一个勾选框** 启用/停用 MCP 功能;勾选 = 启用,不勾 = 完全不启用(不监听端口、不起线程、零开销)
2. 暴露 **L1 只读 + L2 写** 两层 tool(用户 2026-11-01 决策:「只读 + 写全套」)
3. 破坏性操作采用 **preview + 执行 两步** 护栏(用户 2026-11-01 决策)
4. 复用现有服务层,**不重写业务逻辑**;GUI 侧尽量零改动
5. 接受 ASP.NET Core 带来的体积代价(用户 2026-11-01 决策),换取官方 SDK 的 Streamable HTTP 传输

**非目标**

- ❌ 不做 MCP client(不主动连别人的 MCP server)
- ❌ 不把 GUI 交互(选模板/选子目录/剪贴板/文件对话框)原样搬进 tool —— 一律改造成「入参 / 返回值」
- ❌ 不做远程访问(只绑 127.0.0.1)
- ❌ 不做多用户 / 权限分级
- ❌ 不改 release zip 打包策略(发布体积变化在实现阶段单独评估)

---

## 2. 架构

### 2.1 进程内单例

```
ComfyUI.Manager.exe (WPF, net8.0-windows, win-x64)
├─ UI 线程
│   ├─ Splash → MainWindow → ViewModel 层
│   └─ Dispatcher
├─ MCP Host (后台,Task)
│   └─ ASP.NET Core Kestrel → http://127.0.0.1:<port>/mcp
│       └─ tool 调用 ──► Application.Current.Dispatcher.InvokeAsync(...)
│                          └─ 同一套 Services / ViewModels
└─ 数据层(单写者)
    └─ state.db / model.db / config/settings.inf
```

**关键性质**

- **单进程单写者** —— 不存在 MCP server 与 GUI 争抢 SQLite 锁的问题(这是本仓库已知的坑:`NodelistIngestor` 并发 `Error 5`)
- **tool 调用可触达 UI** —— AI 的操作在 GUI 里实时可见(环境列表当场长出来、进度条在动),这是"进程内"相对"独立进程"的最大收益
- **无需新项目、无需抽 Core 类库** —— 服务层已足够纯(62 个 Service 中仅 5 个引用 `System.Windows`,其中 3 个是 `Application.Current?.` 空安全)

### 2.2 被否方案

| 方案 | 否决理由 |
|---|---|
| **独立进程 + stdio** | 用户要求 Settings 勾选控制 —— 独立进程无法被 app 的勾选框启停;且 stdio 需要 AI 客户端 spawn,多一份配置 |
| **独立进程 + HTTP** | 同上;且会与 GUI 形成两个 SQLite 写者,撞上本仓库已知的锁竞争 |
| **同 exe 双模式(`--mcp`)** | 需要 `OutputType` 从 `WinExe` 改或另出 exe;stdio 客户端兼容性收益,留待二期评估 |
| **自研 HttpListener transport** | 需自己实现 JSON-RPC over HTTP POST(~200 行胶水),协议边界自己维护;已确认官方 SDK 可用,不值得 |
| **抽 `ComfyUI.Manager.Core` 类库** | 独立进程方案下才需要(避免重复编 XAML)。进程内方案下是纯粹的额外重构,违反「拒绝盲目重构」 |

---

## 3. 依赖与 csproj 改动

`src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj` 新增:

```xml
<ItemGroup>
  <PackageReference Include="ModelContextProtocol" Version="2.3.0" />
  <PackageReference Include="ModelContextProtocol.AspNetCore" Version="2.3.0" />
  <FrameworkReference Include="Microsoft.AspNetCore.App" />
</ItemGroup>
```

**版本依据**(2026-11-01 查 NuGet 实证)
- `ModelContextProtocol` 最新稳定版 = **2.3.0**(2.0.0 / 2.1.0 / 2.2.0 之前)
- 2.3.0 nuspec 声明 `net8.0` 目标框架组 → 与本项目 `net8.0-windows` **兼容**
- 传递依赖:`ModelContextProtocol.Core` 2.3.0 + `Microsoft.Extensions.{Caching,Hosting}.Abstractions` 10.0.13
- 运行时前提:本机已装 `Microsoft.AspNetCore.App 8.0.33` ✅

**已存在的坑(必须遵守)**
- `RuntimeIdentifier=win-x64` 已在 csproj 中锁定 → **不得移除**,否则 restore 会重新拉 18-RID SQLite native(~25MB)
- 引用 ASP.NET Core 会让 self-contained publish **增加约 10-15MB** —— 与 2026-10-12 bloat audit 的瘦身目标相反,已在用户决策中接受;**发布体积需在实现阶段实测并记录**

---

## 4. Settings 契约

### 4.1 新增字段(`Models/Settings.cs`)

| 字段 | 类型 | 默认 | INF key | 说明 |
|---|---|---|---|---|
| `McpEnabled` | `bool` | `false` | `mcp_enabled` | 勾选 = 启用 MCP |
| `McpPort` | `int` | `17890` | `mcp_port` | 本地监听端口 |
| `McpToken` | `string?` | `null` | `mcp_token` | bearer token(见 §6) |

INF 序列化是**反射驱动**的(`InfSettingsSerializer` 按 `[JsonPropertyName]` 遍历),加属性即自动读写,**无需改序列化器**。

### 4.2 Settings UI(`Views/SettingsView.xaml` + `ViewModels/SettingsViewModel.cs`)

新增独立分区「MCP」,放在「基础」之后:

| 控件 | 绑定 | 行为 |
|---|---|---|
| CheckBox「启用 MCP 服务」 | `McpEnabled` | **立即生效**(不参与 `Dirty[]` / `SaveCommand` 脏标记,跟 `EnableNsfwInMarketplace` 同款立即保存模式) |
| TextBox「端口」 | `McpPort` | 同上,立即生效;校验 1024-65535 |
| TextBlock「MCP 地址」 | 只读 | `http://127.0.0.1:<port>/mcp` |
| TextBlock「访问令牌」 | 只读 + 掩码 | 首次启用时生成 |
| Button「复制令牌」 | — | 复制到剪贴板 |
| TextBlock「状态」 | 只读 | 运行中 / 已停止 / 启动失败(错误摘要) |

**立即生效的实现**:`McpEnabled` / `McpPort` 的 setter 直接调 `McpServerHost` 的 `StartAsync()` / `StopAsync()`,并 `settingsRepo.Save(settings)` 落盘。

---

## 5. 生命周期

| 时机 | 行为 |
|---|---|
| **App 启动** | 读 settings → `McpEnabled == true` → 组装完服务图后启动 host(必须在 `MainWindow.Show()` 之后,避免拖慢冷启动) |
| **勾选** | 生成 token(若缺)→ 启动 host → 失败则**回滚勾选状态**并在 UI 显示错误 |
| **取消勾选** | 停 host → 释放端口 → 清 token 缓存(磁盘上的 token 可保留,便于下次复用) |
| **App 退出** | 停 host(释放 Kestrel + 端口)→ 再走既有 `EnvExitCleanupService` 流程 |
| **端口被占** | 启动失败 → UI 显示「端口 N 被占用,请改端口」,**不弹 MessageBox**(启动期弹窗会抢焦点,且 memory 记录了 startup modal dialog 抢 MainWindow 的历史坑) |

---

## 6. 安全模型

| 项 | 决策 | 理由 |
|---|---|---|
| **监听地址** | 只绑 `http://127.0.0.1:<port>/` | 不绑 `0.0.0.0` → **不触发 Windows Defender 防火墙弹窗**;且不暴露到局域网 |
| **Host 头校验** | `AllowedHosts = "localhost;127.0.0.1"` | SDK 文档明确要求:防 DNS rebinding(浏览器经攻击者域名打到本地 server) |
| **鉴权** | `Authorization: Bearer <token>` | token 首次启用时 `RandomNumberGenerator` 生成 32 字节 hex,存 `settings.inf` 的 `mcp_token` |
| **CORS** | **不开** | 只服务原生 MCP client;开 CORS 等于给浏览器开后门 |
| **工具的破坏性** | preview + 执行 两步 | 见 §7.4 |

**token 展示**:Settings 里只读展示 + 「复制」按钮;不写日志(`AppLogger` 严禁打印 token)。

---

## 7. Tool 契约

### 7.1 命名与分层

- 命名:`snake_case`,动词开头(`env_list` / `node_install` / `model_search`)
- 分层:
  - **L1 只读** —— 无副作用,可随时调用
  - **L2 写** —— 有副作用但可逆或低风险
  - **L3 破坏性** —— 不可逆(删目录 / 批量覆盖),**必须走 preview 两步**

### 7.2 L1 只读(13 个)

| tool | 底层 | 入参 | 返回 |
|---|---|---|---|
| `env_list` | `EnvironmentRepository.ListAll()` `Data/EnvironmentRepository.cs:39` | `{includeStopped?}` | `Environment[]` |
| `env_get` | `EnvironmentRepository.Get(envId)` `:65` | `{envId}` | `Environment` |
| `node_list` | `NodeRepository.ListByEnv(envId)` `Data/NodeRepository.cs:37` | `{envId}` | `ScannedNode[]` |
| `node_rescan` | `NodeOperations.RescanAsync(envId, ct)` `Services/NodeOperations.cs:647` | `{envId}` | `ScannedNode[]` |
| `env_component_report` | `EnvComponentReportBuilder.BuildAsync(env, ct)` `Services/EnvComponentReportBuilder.cs:70` | `{envId}` | `EnvComponentReport` |
| `env_log_tail` | `AppLogger.OperationLogPath(envName, date)`(经 `AppLogger.LogDirectory` 反推 baseDir) | `{envId, maxBytes?}`(默认 65536,范围 1-1048576) | `{path, lines[], truncated}` |
| `dashboard_snapshot` | `DashboardService.GetSnapshotAsync(ct)` `Services/DashboardService.cs:94` | `{}` | `DashboardSnapshot` |
| `global_search` | `GlobalSearchService.BuildAsync(ct)` `Services/GlobalSearchService.cs:44` + `Search/SearchIndex.cs:49` | `{query, maxResults?}` | 跨 env/node/settings/command 四类命中 |
| `sysinfo` | `SystemInfoCollector.CollectAsync(ct)` `Services/SystemInfoCollector.cs:67` | `{}` | `SystemInfo`(GPU/CUDA/内存) |
| `catalog_search` | `CatalogRepository.Search(query, limit)` `Data/CatalogRepository.cs:41` | `{query, limit?}` | `CatalogEntry[]` |
| `model_search` | `ModelMarketplaceService.LoadAllAsync(...)` `Services/ModelMarketplaceService.cs:53` | `{query, maxResultsPerSource?, sourceFilter?, includeNsfw?, baseModel?}` | 模型条目 |
| `workflow_search` | `WorkflowMarketplaceService.LoadAllAsync(...)` `Services/WorkflowMarketplaceService.cs:34` | `{query, maxResultsPerSource?}` | 工作流条目 |
| `base_env_profiles` | `BaseEnvProfileLoader.LoadAsync(ct)` `Data/BaseEnvProfileLoader.cs:84` | `{}` | `BaseEnvProfile[]` |

### 7.3 L2 写(13 个)

| tool | 底层 | 关键入参 | 说明 |
|---|---|---|---|
| `env_create` | `EnvCreatorService.CreateAsync(...)` `Services/EnvCreatorService.cs:114` | `{name, templateKind, pythonExe?, port?, notes?}` | 抛 `CreateEnvException(code, message)` → 映射为结构化错误 |
| `env_start` | `ProcessLauncher.StartEnvAsync(env, ct)` `Infrastructure/ProcessLauncher.cs:136` | `{envId}` | 返回 `{port, logFilePath}`;端口占用抛 `ServiceLaunchException` |
| `env_stop` | `ProcessLauncher.StopEnvAsync(env, timeoutSeconds, ct)` `:418` | `{envId, timeoutSeconds?}` | — |
| `env_delete` | `EnvDeleterService.DeleteAsync(env, ct)` `Services/EnvDeleterService.cs:49` | `{envId, confirmToken}` | **L3**,见 §7.4 |
| `node_install` | `NodeOperations.InstallAsync(...)` `Services/NodeOperations.cs:104` | `{envId, nodeId, repoUrl, targetTag?, pipRequirements?}` | git clone;`pipRequirements` 传 null 即跳过 diff 检查 |
| `node_uninstall` | `NodeOperations.UninstallAsync(envId, nodeId, ct)` `:594` | `{envId, nodeId, confirmToken}` | **L3** |
| `node_upgrade` | `NodeOperations.UpgradeAsync(...)` `:424` | `{envId, nodeId}` | `git pull --ff-only` |
| `node_rollback` | `NodeOperations.RollbackAsync(...)` `:500` | `{envId, nodeId, sha}` | `git reset --hard` |
| `requirements_install` | `RequirementsInstaller.InstallAsync(env, logProgress, ct)` `Services/RequirementsInstaller.cs:82` | `{envId}` | Forge 模板自动分流 `:96` |
| `requirements_uninstall` | `RequirementsUninstaller.UninstallAsync(...)` `Services/RequirementsUninstaller.cs:65` | `{envId}` | — |
| `base_env_install` | `BaseEnvInstaller.InstallAsync(envIds, profile, progress, ct)` `Services/BaseEnvInstaller.cs:94` | `{envIds[], profileId}` | 需 BED profile 已装 |
| `model_download` | `ModelDownloader.DownloadAsync(...)` `Services/ModelDownloader.cs:86` | `{modelEntry, modelsDir, kind?}` | — |
| `downloads_enqueue` | `DownloadsQueueService.Enqueue(...)` `Services/DownloadsQueueService.cs:162` | `{model, version, kind, targetPath}` | — |
| `settings_get` / `settings_set` | `SettingsRepository.Load()` / `Save(s)` `Data/SettingsRepository.cs:68` | `{patch}` | `.inf` 格式,注意 `Inf/InfParser.cs`;`settings_set` 须**禁止写 `mcp_token`** |
| `bulk_update` | `BulkUpdateOrchestrator.StartAsync(jobs, ct, log)` `Services/BulkUpdateOrchestrator.cs:121` | `{jobs[], confirmToken}` | **L3** |

### 7.4 L3 破坏性 —— preview + 执行 两步

每个破坏性操作拆成两个 tool:

1. `xxx_preview` —— **只读**,返回一份「将要发生什么」的结构化清单 + 一个 `confirmToken`
2. `xxx` —— 需要带上 `confirmToken` 才执行;token 由 server 生成并短期缓存(如 5 分钟),**一次一用**

**首批的 3 组(共 6 个 tool)**:

| preview tool(只读) | 执行 tool(需 confirmToken) |
|---|---|
| `env_delete_preview` | `env_delete` |
| `node_uninstall_preview` | `node_uninstall` |
| `bulk_update_preview` | `bulk_update` |

> ⚠️ **实现顺序约束**:`node_rollback`(T7 实现,`git reset --hard` 不可逆)**在 T8 的护栏到位前不得注册进 `McpToolRegistry`** —— T8 完成后才暴露给 AI。

`confirmToken` 生成规则:`RandomNumberGenerator` 32 字节 → hex;缓存 key = (tool 名, 目标 id);**命中即删除(一次一用)**。

⚠️ **两个实现陷阱**(见 Ruling 20 / 21):
- **先比对 token 再删票据** —— 若先删后比,任何一次令牌错误的尝试都会**连带作废那张有效票据**(确认流程可被无成本 DoS)。
- **缓存 key 必须带分隔符** —— `$"{toolName}{targetId}"` 无分隔符会让 `("env_delete","abc")` 与 `("env_delet","eabc")` 撞同一 key ⇒ 静默的票据串用。

AI 的自然用法:`env_delete_preview` → 把清单念给用户 → 用户确认 → `env_delete(envId, confirmToken)`。

### 7.5 错误契约

所有 tool 抛出的异常映射为结构化错误,不让原始 stack trace 泄漏到 AI:

```json
{ "error": { "code": "ENV_NOT_FOUND", "message": "环境 xyz 不存在", "detail": { ... } } }
```

错误码表(**首批 —— 与 `Mcp/McpErrorMapper.cs` 的实际实现一致**):

| code | 触发 | 备注 |
|---|---|---|
| `ENV_NOT_FOUND` / `NODE_NOT_FOUND` | 目标 id 不存在 | 由 tool 主动抛 `McpToolException`;`NODE_NOT_FOUND` 也可由 `RepoNotFoundException` 自动映射 |
| `ENV_CREATE_FAILED` | `CreateEnvException` / `VenvCreationException` | `CreateEnvException` 自带的细粒度码(如 `ENV_NAME_INVALID`)放 `detail.cause_code` |
| `ENV_DELETE_FAILED` | `DeleteException` | 细粒度码同样放 `detail.cause_code` |
| `PORT_IN_USE` | `ServiceLaunchException` 且 message 含「被占用」 | ⚠️ 该异常有 **4 个抛出语义**,只有 1/4 是端口问题 ⇒ 见下方说明 |
| `SERVICE_LAUNCH_FAILED` | `ServiceLaunchException` 的其余 3 种语义 | python 起不来 / `Process.Start` 返回 null / 进程提前退出 |
| `RATE_LIMITED` | `RateLimitException` | GitHub API 限流 |
| `GIT_FAILED` / `PIP_FAILED` | git / pip 操作失败 | **保留但不会由映射器自动产生** —— 本仓库无 `GitOperationException` / `RequirementsInstallException`(Ruling 5:不造类)⇒ 由 T4-T10 用 `McpToolException` 主动抛 |
| `CONFIRM_REQUIRED` | 缺 `confirmToken` / token 过期 | `McpConfirmException`(继承 `McpToolException`) |
| `CONFIRM_INVALID` | token 与目标不匹配 | 同上 |
| `INVALID_ARGUMENT` | **参数校验失败**(`ArgumentException` / `ArgumentOutOfRangeException`) | ⚠️ **必须是独立错误码,不能落 `INTERNAL`** —— AI 读到 `INTERNAL` 会理解成「内部坏了,稍后重试」,于是**拿同一个错参数反复重试**;`INVALID_ARGUMENT` 才能让它改参数 |
| `INTERNAL` | 其他未分类异常(记日志,**不外泄 stack**) | `detail.exception` 带异常类型名,**类型名绝不进 `message`** |

### 领域错误码怎么表达(Ruling 15)

`KeyNotFoundException` **区分不了领域**(环境不存在?节点不存在?),所以 tool 用**通用 code-carrying 异常**:

```csharp
// Mcp/McpErrorMapper.cs
public class McpToolException : Exception
{
    public string Code { get; }
    public McpToolException(string code, string message) : base(message) => Code = code;
}

public sealed class McpConfirmException : McpToolException { /* T8 用 */ }
```

`Map` 用**单个 `case McpToolException`** 同时覆盖两者 ⇒ tool 表达领域语义时:

```csharp
var env = _envRepo.Get(envId)
          ?? throw new McpToolException(McpErrorMapper.EnvNotFound, $"环境 {envId} 不存在");
```

### ⚠️ `PORT_IN_USE` 为什么要分流

`ServiceLaunchException` 在 `Infrastructure/ProcessLauncher.cs` 有 **4 个抛出点**,语义各不相同:
端口被占用(L181)/ 无法启动 python 进程(L278)/ `Process.Start` 返回 null(L284)/ 进程提前退出(L762)。

**只有 1/4 是端口问题。** 若无条件映射成 `PORT_IN_USE`,AI 在「python 起不来」的场景会拿到「换个端口重试」的行动建议 ⇒ **反复换端口重试**,比不给错误码更糟。

⇒ 判定依据是 message 含「被占用」(生产文案「已被占用」含该子串)。
**⚠️ 已知脆弱性**:文案本地化 / 改写会静默失配(端口冲突被误报成 `SERVICE_LAUNCH_FAILED`)。彻底修需给 `ServiceLaunchException` 加结构化成员并改 `ProcessLauncher.cs` 的 4 个抛出点 —— 超出一期范围。

### 错误出口(Ruling 16)

tool 方法体**不自己写 try/catch**;统一走 `McpToolRunner`(捕获 → `McpErrorMapper.Map` → 返回 `{"error":{code,message,detail}}`)。`OperationCanceledException` **不吞**(取消不是错误)。

### 7.6 Resource(只读)

`env://list`、`env://{envId}`、`node://{envId}`、`settings://current`、`catalog://entries`、`dashboard://snapshot`

---

## 8. 线程模型

- HTTP 请求在 **后台线程**(Kestrel)到达
- tool 内**直接 await service 方法**(service 层已是 async)
- 需要触达 UI / VM 的操作 → `await Application.Current.Dispatcher.InvokeAsync(...)`
- **禁止**复用 `RelayCommand` —— 其 async lambda 是 `async void`,异常逃逸到 `DispatcherUnhandledException`(`ViewModels/RelayCommand.cs:26`)
- **禁止**在 tool 里 `new Progress<T>(...)` —— 它绑定 `SynchronizationContext`;headless/后台线程下回调跑到 threadpool,改用同步 `IProgress<T>` 实现
- `ProcessLauncher.Dispose()` 会杀所有子进程 → app 退出时先停 MCP host,再走既有退出流程
- `ProcessLauncher` 的 stdout/stderr 走 `IProgress<string>` → tool 层接到内存 ring buffer,供 `env_log_tail` 读

---

## 9. 文件落点

```
src-wpf/ComfyUI.Manager/
├─ Mcp/
│  ├─ McpServerHost.cs          — 启停 Kestrel + MapMcp;token 校验;生命周期
│  ├─ McpToolRegistry.cs        — tool 注册(WithTools<>)与元数据
│  ├─ McpConfirmStore.cs        — confirmToken 签发/校验/过期
│  ├─ McpErrorMapper.cs         — 异常 → 结构化错误
│  └─ Tools/
│     ├─ EnvTools.cs            — env_* / base_env_*
│     ├─ NodeTools.cs           — node_* / requirements_*
│     ├─ MarketTools.cs         — model_* / workflow_* / downloads_* / catalog_*
│     └─ SystemTools.cs         — dashboard_* / global_search / sysinfo / settings_*
├─ Models/Settings.cs           — McpEnabled / McpPort / McpToken
├─ ViewModels/SettingsViewModel.cs — 勾选框属性 + 启停调用
├─ Views/SettingsView.xaml      — 「MCP」分区 UI
└─ App.xaml.cs                  — 启动期按 settings 拉起 host
```

`Services/` / `Data/` / `Models/` **不改**(除 Settings 加字段)—— tool 层是薄适配器。

---

## 10. 测试策略

| 层 | 覆盖 | 手段 |
|---|---|---|
| **单元** | 每个 tool 的入参校验 + 结果映射;`McpConfirmStore` 的签发/校验/过期/一次性 | xUnit,与既有 `tests-wpf/` 同构 |
| **契约** | `McpServerHost` 启停、端口占用、token 拒绝、停后释放端口 | 起真实 Kestrel + `HttpClientTransport` 客户端(`ModelContextProtocol` 自带 client) |
| **集成** | 用 SDK 的 `McpClient` 走 HTTP → `ListToolsAsync()` → 逐个 `InvokeAsync` 只读 tool,断言返回结构 | 端到端跑真实 DB(临时目录) |
| **回归** | 全量 xUnit 不新增失败 | 与 2026-11-01 基线(2515 通过 / 25 失败 → 修复后)对比 |

**注意**:ASP.NET Core 的 `WebApplicationFactory` 需要 `Microsoft.AspNetCore.Mvc.Testing`,首批不引入 —— 改用 SDK 自带 `McpClient` + `HttpClientTransport` 直连,避免新增测试依赖。

---

## 11. 风险与缓解

| 风险 | 等级 | 缓解 |
|---|---|---|
| **发布体积 +10-15MB** | 中 | 已由用户接受;实现阶段**实测** self-contained publish 体积并在报告里给出数字。若超预期,可降级为 `PublishTrimmed` 或把 ASP.NET Core 依赖标为可选 |
| **端口冲突** | 中 | 启动失败 → UI 提示改端口,不弹窗;提供端口设置项 |
| **AI 误调破坏性 tool** | 中 | preview 两步 + 一次性 confirmToken;`settings_set` 禁写 token |
| **tool 调用与 GUI 操作并发** | 中 | 同进程 → 共享 `Dispatcher`;写操作统一走 Dispatcher 串行化 |
| **SDK 2.3.0 是新 API,可能有 breaking change** | 低 | 版本锁定 `2.3.0`;tool 层是薄适配器,升级成本集中在 `McpServerHost` |
| **`ModelKind.Unknown` 等契约被误用** | 低 | tool 层复用 `ModelKindExtensions`,不自行映射 |
| **MCP 客户端对 Streamable HTTP 支持度不一** | 低 | Claude Desktop / Claude Code / Cursor 均支持;stdio 兼容留二期 |

---

## 12. 分期

**一期(本规格)**:进程内 HTTP MCP server + Settings 勾选 + L1 全部 + L2 全部 + preview 护栏 + 错误契约 + resource

**二期(候选)**:
- `--mcp-stdio` 命令行模式(兼容只支持 stdio 的老客户端)—— 需评估 `WinExe` 的 stdout 继承行为
- MCP client(让 app 主动连别的 MCP server)
- 资源订阅 / 主动通知(需要 stateful session)

---

## 13. 决策记录(Rulings)

> ⚠️ **本节已于 2026-11-01 补齐**(Task 1 评审发现:代码与测试多处引用「Ruling 2」「Ruling 7」,而这里只列了 Ruling 1-4 且内容不同 —— **后续 task 只读 spec 会被误导**)。
> 完整 ledger(含每条的成本与依据)见 `.superpowers/sdd/2026-11-01-mcp-server/progress.md`。
> ⚠️ **注意**:`.superpowers/sdd/` 被 gitignore ⇒ **本节是 Ruling 的唯一入库权威来源**,必须与 ledger 保持同步。

### 13.1 原始决策(设计期)

- **Ruling 1** — MCP server 住在 WPF 进程内,不用独立进程。依据:用户要求 Settings 勾选控制启停;且避免本仓库已知的 SQLite 并发锁问题。代价:引入 ASP.NET Core 依赖(+10-15MB),已由用户接受。
- **Ruling 3** — 不抽 `ComfyUI.Manager.Core` 类库。依据:进程内方案下不需要,属「盲目重构」。
- **Ruling 4** — tool 层不碰 ViewModel 的 `RelayCommand`,直接 await service。依据:`async void` 异常逃逸,见 §8。
- **Ruling 5** — 不为凑错误码造异常类;只映射真实存在的异常。依据:CLAUDE.md「杜绝桩函数」。成本:无。

### 13.2 实现期实证后修订(SDK 2.3.0 实证 + Task 1 评审)

- **Ruling 2(修订)** — **tool 方法参数只允许标量 / DTO;服务依赖绝不作为方法参数**(那会被序列化进 JSON schema,变成 AI 必填字段)。最终形状 = **非静态 tool 类 + 构造注入**(首选)或 `IServiceProvider` 参数。依据:SDK 2.3.0 实证。成本:无。
- **Ruling 6** — `node_rescan` 归 **L2**(它重扫 `custom_nodes/` 并 upsert `state.db`),不是只读。
- **Ruling 7** — **tool description 必须显式给**。SDK 2.3.0 **不把 XML `<summary>` 变成 description**,`[McpServerTool]` 特性**也没有** `Description` 属性 ⇒ 纯特性路线 description 恒为空 = 功能性缺陷。**一律走 `McpToolFactory.CreateStatic/CreateInstance` 显式构造 + 显式 description**(description 为空即在注册时抛)。代价:每个 tool 多写一句 description(本来就该写)。
- **Ruling 8** — HTTP 客户端必须带 `Accept: application/json, text/event-stream`,否则 **406**;响应体是 **SSE 帧**不是裸 JSON ⇒ 手写测试用 SDK 自带 `McpClient` + `HttpClientTransport`。
- **Ruling 9** — plan 文件的代码围栏必须成对(见 §附录 A 的维护提示)。
- **Ruling 10** — `mcp_token` 存**明文**,与仓库既有 5 个 token 同惯例(`civitai_api_token` / `huggingface_api_token` / `modelscope_api_token` / `github_token` / `nodelist_api_token`)⇒ **不引入 DPAPI**。理由:另起加密层会与既有 5 个 token 的存储方式不一致,属超范围改动。
- **Ruling 11** — `ServiceLaunchException` 在 `ProcessLauncher` 有 **4 个抛出语义**(端口占用 / python 起不来 / `Process.Start` 返回 null / 进程提前退出)⇒ **不能无条件映射 `PORT_IN_USE`**(会让 AI 在错误场景反复换端口)⇒ 按 message 含「被占用」分流,否则 `SERVICE_LAUNCH_FAILED`。已知脆弱性:文案本地化会静默失配(已写进代码注释)。
- **Ruling 12 / 17** — **写 tool 的依赖用「MCP 层窄接口 + 生产适配器」**。理由:5 个写路径服务是 `sealed`(`EnvCreatorService` / `ProcessLauncher` / `EnvDeleterService` / `DownloadsQueueService` / `BulkUpdateOrchestrator`)⇒ Moq 打不了、`virtual` 也救不了(sealed 不可派生)。**否决**:① Moq+virtual(sealed 无解)② 去 `sealed`(改生产类公开契约,影响面更大)③ 直接依赖具体类(17 个写 tool 的成功路径全无覆盖)④ `Func<>` 委托(丢类型安全)。仓库既有模式就是为 fakes 而生接口(`IModelSource` / `IWorkflowSource` / `IBrowserLauncher` / `IDashboardService` / `IGlobalSearchService` …)。
- **Ruling 13** — `model_search` 的 NSFW **必须尊重 `Settings.EnableNsfwInMarketplace`**(服务层 `includeNsfw` 默认 `true`,但应用默认 `false`)⇒ tool 参数用 `bool?`,`null` = 跟随用户设置,显式传值 = 覆盖。
- **Ruling 14** — **tool 清单的单一来源是 `Mcp/Tools/McpToolRegistry.cs`**;**不要改 `McpServerHost.CreateDefaultTools()`** —— Task 1 的测试有硬断言 `Assert.Equal(2, host.ToolCount)`。T12 装配时用 `new McpServerHost(..., McpToolRegistry.CreateAll(), configureServices)`。
- **Ruling 15** — 新增通用 **code-carrying 异常 `McpToolException(code, message)`**,`McpConfirmException` 继承它 ⇒ tool 才能表达 `ENV_NOT_FOUND` 这类领域码(`KeyNotFoundException` 区分不了领域)。`Map` 用单个 `case McpToolException` 覆盖两者。
- **Ruling 16** — **错误出口统一走 `McpToolRunner`**(捕获 → `McpErrorMapper.Map` → 返回 `{"error":{code,message,detail}}`);`OperationCanceledException` **不吞**(取消不是错误)。理由:错误契约只有一个出口,不会各 tool 各写一套;stack trace 不会逃到 AI 面前。

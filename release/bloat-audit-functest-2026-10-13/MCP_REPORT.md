# MCP 发布体积实测报告 —— ComfyUIEnvironmentManagement

**实测日期**: 2026-11-03(T13)
**SDK**: .NET SDK `10.0.102`(两侧同一份 —— 见下文「可复现性」)
**结论一句话**: MCP 让 self-contained publish **净增 25.82 MB**(dll+exe 口径)——
比 spec §12 风险表里 D5 决策预期的「+10-15MB」**超出约 11 MB**。
多出来的部分**全部可归因**:ASP.NET Core 共享框架被整体拉进来(20.05 MB),
而 MCP SDK 闭包(3 个本体 dll + 1 个直接依赖 dll)只有 2.12 MiB。

⚠️ **单位口径**:本报告全文标注的「MB」一律指 **MiB(2^20 = 1,048,576 B)**,
例:§1.1 的「164.26 MB」= 172,242,552 B ÷ 2^20。
本次更正新增/改写的数字**统一写「MiB」**,以免与上述沿用口径混淆。

---

## 0. 方法(为什么这个数字可信)

### 0.1 单变量成立 —— 基点是「第一个 MCP commit 的父」

| 侧 | 源码位置 | commit | 用途 |
|---|---|---|---|
| **无 MCP** | `D:/Temp/mcp-baseline-publish`(独立 worktree) | `44df0e94a` | 基点 |
| **有 MCP** | `D:/ToolDevelop/ComfyUI`(主仓库当前工作树) | `b3ae25c8f` | 实测对象 |

`44df0e94a` 是**第一个 MCP commit `84242e714` 的父**(已用 `git log --oneline -1 84242e714^` 核实)
⇒ 两端**只差 MCP 这一个变量**,且**只差 1 个 commit**。

⚠️ **没有**用 `D:/Temp/baseline-bloat`(那个 worktree 已损坏,190 个文件状态为 `D`,
含全部 WPF 编译必需的 XAML ⇒ publish 必然失败)。
⚠️ 也**没有**用 2026-09-22 的 `release/staging/` 旧产物当基线 —— 那中间隔了 13 个
非 MCP commit(T47/T48/T50/T51/T52/T55-T59 …),差值里会混进大量非 MCP 增量。

### 0.2 依赖隔离核实(csproj 全量 diff)

基点 `44df0e94a` 的 `PackageReference`:
```
Microsoft.Data.Sqlite 8.0.0
System.Management     8.0.0
```

当前 HEAD 的 `PackageReference` = **同上两项,一模一样**,加上:
```xml
<PackageReference Include="ModelContextProtocol" Version="2.3.0" />
<PackageReference Include="ModelContextProtocol.AspNetCore" Version="2.3.0" />
<FrameworkReference Include="Microsoft.AspNetCore.App" />
```

⇒ **其余依赖完全相同** ⇒ 体积差值**不是上界,而是精确的 MCP 净增**。

### 0.3 两条 publish 命令(原文,参数逐字一致)

```bash
# 「无 MCP」侧
cd D:/Temp/mcp-baseline-publish
dotnet publish src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj \
  -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false \
  -o D:/temp/mcp-baseline-out

# 「有 MCP」侧
cd D:/ToolDevelop/ComfyUI
dotnet publish src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj \
  -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false \
  -o D:/temp/mcp-current-out
```

⚠️ `-p:PublishSingleFile=false` 两侧都带 —— 与 `scripts/build_release.ps1:52-55` 现有口径一致。
⚠️ `-c Release` / `-r win-x64` / `--self-contained true` 两侧**逐字一致** ⇒ 体积可比。
⚠️ 两个输出目录都在 `D:/temp/` 下,**都不是 `release/` 下的路径** ⇒ 既有产物未被覆盖。

### 0.4 🔴 没有跑 `scripts/build_release.ps1`(Ruling 59)

该脚本会**重新打包 release zip** ⇒ 违反「不 rebuild release zip」的全局约束,
而且会把工作区里其它未完成的东西一起打进去。
本报告**全部数字**来自上面两条裸 `dotnet publish`,输出到临时目录。
⇒ **本次没有重建 release zip,没有 publish,没有 push。**

### 0.5 基线 worktree 的健康体检

```bash
git worktree add --detach D:/Temp/mcp-baseline-publish 44df0e94a
cd D:/Temp/mcp-baseline-publish && git status --porcelain
```

实测输出**为空** ⇒ **0 个 `D` 状态文件** ⇒ 新建的 worktree 完好
(与 `D:/Temp/baseline-bloat` 的 190 个 `D` 形成对比)。
关键资源抽查全部在位:
`src-wpf/ComfyUI.Manager/App.xaml` / `MainWindow.xaml` / `Resources/Theme.xaml` / `CHANGELOG.md`。
⇒ 基点 csproj 引用的每一个资源都在该 commit 里 ⇒ 不需要任何补救步骤。

### 0.6 可复现性

| 项 | 值 |
|---|---|
| `dotnet --version`(两侧各跑一次) | `10.0.102` / `10.0.102` —— **同一份 SDK** |
| 机器 | Windows 11 Enterprise 10.0.26300 |
| publish 配置 | `-c Release -r win-x64 --self-contained true -p:PublishSingleFile=false` |
| 基点 build/publish 退出码 | `0` |
| 当前侧 build/publish 退出码 | `0` |

---

## 1. 体积数字

### 1.1 主口径 —— `*.dll` + `*.exe` 总和

| 侧 | 文件数 | 总大小 | 输出目录 |
|---|---|---|---|
| 无 MCP(`44df0e94a`) | 468 | 172,242,552 B = **164.26 MB** | `D:/temp/mcp-baseline-out` |
| 有 MCP(`b3ae25c8f`) | 610 | 199,321,488 B = **190.09 MB** | `D:/temp/mcp-current-out` |
| **总差值** | **+142** | **+27,078,936 B = +25.82 MB** | — |

### 1.2 辅口径 —— 整个输出目录(所有文件)

| 侧 | 文件数 | 总大小 |
|---|---|---|
| 无 MCP | 480 | 177,289,689 B = 169.08 MB |
| 有 MCP | 623 | 204,479,954 B = 195.01 MB |
| **差值** | **+143** | **+27,190,265 B = +25.93 MB** |

⇒ 两个口径一致(25.82 / 25.93 MB)⇒ 差值**不是**由某几个异常大文件造成的,
是**均匀铺开**的 142 个新文件。

### 1.3 与 D5 决策预期的对照

| 项 | 值 |
|---|---|
| D5 决策预期(spec §12 风险表 / Ruling 1) | **+10-15 MB** |
| **实测** | **+25.82 MB** |
| 超出 | **约 +11 MB(≈ 预期上限的 1.7 倍)** |

⇒ 🔴 **超出预期,必须解释清楚多出来的部分是什么**(见 §2)。

---

## 2. 多出来的部分是什么 —— 逐个新增 dll 的清单

**这是本报告最有说服力的部分**:142 个新增文件,**每一个**都能归因到
ASP.NET Core / Kestrel / ModelContextProtocol —— **没有第二个变量**。

### 2.1 按来源归类

| 来源 | 文件数 | 总大小 | 说明 |
|---|---|---|---|
| `Microsoft.AspNetCore.*` | **86** | 21,028,504 B = **20.05 MB** | ASP.NET Core 共享框架主体(★ 大头) |
| `Microsoft.Extensions.*`(**不含** `Microsoft.Extensions.AI.Abstractions.dll`,见下行) | 46 | 3,504,968 B = 3.34 MiB | 共享框架的 DI / Configuration / Logging / Hosting 等 |
| **`ModelContextProtocol*`** | **3** | **1,541,632 B = 1.47 MiB** | ★ **MCP SDK 本体**(`Core` 1.24 MiB + `AspNetCore` 145 KB + 门面 89 KB) |
| **`Microsoft.Extensions.AI.Abstractions.dll`** | **1** | **681,272 B = 0.65 MiB** | ★ **MCP SDK 闭包成员** —— `ModelContextProtocol.Core` 的**直接依赖**(`deps.json` 实测),且**基线侧不存在** ⇒ 属 MCP 引入 |
| `aspnetcorev2_inprocess.dll` | 1 | 383,512 B = 0.37 MB | ASP.NET Core 进程内运行时 native |
| `Microsoft.Net.Http.Headers.dll` | 1 | 223,536 B = 0.21 MB | 共享框架依赖 |
| `System.Threading.RateLimiting.dll` | 1 | 166,200 B = 0.16 MB | 共享框架依赖 |
| `Microsoft.JSInterop.dll` | 1 | 145,680 B = 0.14 MB | 共享框架依赖 |
| `System.IO.Pipelines.dll` | 1 | 77,136 B = 0.07 MB | MCP Core 的直接依赖 |
| `System.Net.ServerSentEvents.dll` | 1 | 41,256 B = 0.04 MB | MCP Core 的直接依赖 |
| **合计** | **142** | **≈ 26.51 MB** | |

⇒ ★ **MCP SDK 闭包 = `ModelContextProtocol*` 3 个 + `Microsoft.Extensions.AI.Abstractions.dll` 1 个
= 4 个 dll / 2,222,904 B = 2.12 MiB** —— 这才是「MCP 代码」的真实成本。

⚠️ **闭包边界**:`Microsoft.Extensions.AI.Abstractions.dll` 计入闭包的依据是
`ModelContextProtocol.Core` 的 `deps.json` 依赖声明 + **基线侧不存在该文件**
⇒ 它是 MCP **带进来**的,不是 ASP.NET Core 共享框架自带的。
表末另有 `System.IO.Pipelines.dll`(77,136 B)与 `System.Net.ServerSentEvents.dll`(41,256 B)
同样标为「MCP Core 的直接依赖」,二者**单列、不计入**上面的闭包。

🔴 **为什么这两个不计入闭包**(归因必须唯一,否则会重复计算):
`deps.json` 实测显示,`System.IO.Pipelines` **同时**被 `System.Text.Json/10.0.13` 依赖 ——
而 `System.Text.Json` 是 **ASP.NET Core 共享框架带来的新版**(它替换了 .NET 8 自带版,
见 §2.2 的「反向差值」表)。
⇒ 这两个 dll 是 **MCP 与 ASP.NET Core 共用**的 ⇒ 归给任一方都会与另一方的分区**重复**
⇒ ⇒ 故**单列**,既不计入「MCP 闭包」,也不计入「ASP.NET Core 传递依赖」的分组行。
⇒ 📌 **口径结论**:「MCP SDK 闭包 = 4 个 dll / 2.12 MiB」是**保守口径**
　　(即**只算 MCP 独占引入**的部分)⇒ 若按「MCP 的所有直接依赖」算则是 6 个 / 2.23 MiB,
　　但那会把共用项算两遍 ⇒ **本报告统一用 4 个的保守口径**。

⇒ 🔴 **归因结论**:
- **MCP SDK 闭包只有 2.12 MiB**(4 个 dll)—— 这才是「MCP 代码」的真实成本。
- **其余约 24 MB 全部是 ASP.NET Core 共享框架**(`FrameworkReference Microsoft.AspNetCore.App` 引入),
  因为 Streamable HTTP transport 跑在 Kestrel 上,必须带 ASP.NET Core。
- ⇒ **D5 决策的 +10-15MB 预期,低估了 ASP.NET Core 共享框架的完整成本**
  —— 那 10-15MB 大概只估了 `Microsoft.AspNetCore.App` 里「用到的那几个 dll」,
  而 self-contained publish 会把**整个共享框架**都拷进来(MVC / Blazor Components /
  SignalR / Identity / Authentication / RateLimiting / StaticFiles …),
  包括本项目**根本不碰**的 MVC、Razor、Blazor Components。

### 2.2 一个反向的差值(不归因于 MCP 代码)

有 4 个文件**两侧都有但大小变了**:

| 文件 | 基点 | 当前 | 差值 | 归因 |
|---|---|---|---|---|
| `ComfyUI.Manager.dll` | 2,056,704 B | 2,458,624 B | **+401,920 B (+392 KB)** | ★ **MCP 自己的代码**(33 个 tool + 错误契约 + DI 接线 + Settings UI) |
| `System.Text.Json.dll` | 1,501,456 B | 676,648 B | **−824,808 B (−805 KB)** | ASP.NET Core 共享框架自带**新版**(10.x)替换了 .NET 8 自带版 |
| `System.Diagnostics.DiagnosticSource.dll` | 416,056 B | 191,784 B | −224,272 B (−219 KB) | 同上 |
| `System.Text.Encodings.Web.dll` | 133,432 B | 65,832 B | −67,600 B (−66 KB) | 同上 |
| **净变化** | | | **−714,760 B (−698 KB)** | |

⇒ ⇒ 这 3 个**缩小**的文件是 ASP.NET Core 共享框架带来的**版本替换**
(共享框架里的 10.x 版本比 .NET 8 self-contained 自带的 8.x 版本小)。
⇒ 🔴 **已明确指出**:这 3 个文件的变化**归因于 ASP.NET Core,不是 MCP 代码**,
但它们是**负贡献**(让总差值变小),不会污染「MCP 净增」的结论。

### 2.3 完整新增文件清单(142 个,逐个文件名 + 大小)

| 文件 | 大小(B) | 大小(KB) |
|---|---|---|
| `aspnetcorev2_inprocess.dll` | 383,512 | 374.5 |
| `Microsoft.AspNetCore.Antiforgery.dll` | 121,096 | 118.3 |
| `Microsoft.AspNetCore.Authentication.Abstractions.dll` | 67,848 | 66.3 |
| `Microsoft.AspNetCore.Authentication.BearerToken.dll` | 71,944 | 70.3 |
| `Microsoft.AspNetCore.Authentication.Cookies.dll` | 112,904 | 110.3 |
| `Microsoft.AspNetCore.Authentication.Core.dll` | 92,424 | 90.3 |
| `Microsoft.AspNetCore.Authentication.dll` | 157,960 | 154.3 |
| `Microsoft.AspNetCore.Authentication.OAuth.dll` | 100,656 | 98.3 |
| `Microsoft.AspNetCore.Authorization.dll` | 108,808 | 106.3 |
| `Microsoft.AspNetCore.Authorization.Policy.dll` | 80,136 | 78.3 |
| `Microsoft.AspNetCore.Components.Authorization.dll` | 55,608 | 54.3 |
| `Microsoft.AspNetCore.Components.dll` | 825,656 | 806.3 |
| `Microsoft.AspNetCore.Components.Endpoints.dll` | 723,208 | 706.3 |
| `Microsoft.AspNetCore.Components.Forms.dll` | 96,520 | 94.3 |
| `Microsoft.AspNetCore.Components.Server.dll` | 866,576 | 846.3 |
| `Microsoft.AspNetCore.Components.Web.dll` | 391,440 | 382.3 |
| `Microsoft.AspNetCore.Connections.Abstractions.dll` | 67,848 | 66.3 |
| `Microsoft.AspNetCore.CookiePolicy.dll` | 55,560 | 54.3 |
| `Microsoft.AspNetCore.Cors.dll` | 92,472 | 90.3 |
| `Microsoft.AspNetCore.Cryptography.Internal.dll` | 108,808 | 106.3 |
| `Microsoft.AspNetCore.Cryptography.KeyDerivation.dll` | 47,368 | 46.3 |
| `Microsoft.AspNetCore.DataProtection.Abstractions.dll` | 51,464 | 50.3 |
| `Microsoft.AspNetCore.DataProtection.dll` | 432,440 | 422.3 |
| `Microsoft.AspNetCore.DataProtection.Extensions.dll` | 47,376 | 46.3 |
| `Microsoft.AspNetCore.Diagnostics.Abstractions.dll` | 35,128 | 34.3 |
| `Microsoft.AspNetCore.Diagnostics.dll` | 452,880 | 442.3 |
| `Microsoft.AspNetCore.Diagnostics.HealthChecks.dll` | 51,472 | 50.3 |
| `Microsoft.AspNetCore.dll` | 112,904 | 110.3 |
| `Microsoft.AspNetCore.HostFiltering.dll` | 47,368 | 46.3 |
| `Microsoft.AspNetCore.Hosting.Abstractions.dll` | 43,272 | 42.3 |
| `Microsoft.AspNetCore.Hosting.dll` | 461,064 | 450.3 |
| `Microsoft.AspNetCore.Hosting.Server.Abstractions.dll` | 31,024 | 30.3 |
| `Microsoft.AspNetCore.Html.Abstractions.dll` | 43,272 | 42.3 |
| `Microsoft.AspNetCore.Http.Abstractions.dll` | 321,800 | 314.3 |
| `Microsoft.AspNetCore.Http.Connections.Common.dll` | 55,600 | 54.3 |
| `Microsoft.AspNetCore.Http.Connections.dll` | 325,896 | 318.3 |
| `Microsoft.AspNetCore.Http.dll` | 301,320 | 294.3 |
| `Microsoft.AspNetCore.Http.Extensions.dll` | 698,632 | 682.3 |
| `Microsoft.AspNetCore.Http.Features.dll` | 71,992 | 70.3 |
| `Microsoft.AspNetCore.Http.Results.dll` | 248,112 | 242.3 |
| `Microsoft.AspNetCore.HttpLogging.dll` | 198,968 | 194.3 |
| `Microsoft.AspNetCore.HttpOverrides.dll` | 80,184 | 78.3 |
| `Microsoft.AspNetCore.HttpsPolicy.dll` | 51,464 | 50.3 |
| `Microsoft.AspNetCore.Identity.dll` | 547,080 | 534.3 |
| `Microsoft.AspNetCore.Localization.dll` | 67,848 | 66.3 |
| `Microsoft.AspNetCore.Localization.Routing.dll` | 31,024 | 30.3 |
| `Microsoft.AspNetCore.Metadata.dll` | 30,984 | 30.3 |
| `Microsoft.AspNetCore.Mvc.Abstractions.dll` | 264,464 | 258.3 |
| `Microsoft.AspNetCore.Mvc.ApiExplorer.dll` | 133,432 | 130.3 |
| `Microsoft.AspNetCore.Mvc.Core.dll` | 1,960,248 | 1914.3 |
| `Microsoft.AspNetCore.Mvc.Cors.dll` | 51,464 | 50.3 |
| `Microsoft.AspNetCore.Mvc.DataAnnotations.dll` | 104,760 | 102.3 |
| `Microsoft.AspNetCore.Mvc.dll` | 43,272 | 42.3 |
| `Microsoft.AspNetCore.Mvc.Formatters.Json.dll` | 30,984 | 30.3 |
| `Microsoft.AspNetCore.Mvc.Formatters.Xml.dll` | 121,104 | 118.3 |
| `Microsoft.AspNetCore.Mvc.Localization.dll` | 51,512 | 50.3 |
| `Microsoft.AspNetCore.Mvc.Razor.dll` | 243,984 | 238.3 |
| `Microsoft.AspNetCore.Mvc.RazorPages.dll` | 452,872 | 442.3 |
| `Microsoft.AspNetCore.Mvc.TagHelpers.dll` | 280,888 | 274.3 |
| `Microsoft.AspNetCore.Mvc.ViewFeatures.dll` | 723,248 | 706.3 |
| `Microsoft.AspNetCore.OutputCaching.dll` | 260,408 | 254.3 |
| `Microsoft.AspNetCore.RateLimiting.dll` | 96,520 | 94.3 |
| `Microsoft.AspNetCore.Razor.dll` | 67,848 | 66.3 |
| `Microsoft.AspNetCore.Razor.Runtime.dll` | 71,944 | 70.3 |
| `Microsoft.AspNetCore.RequestDecompression.dll` | 51,472 | 50.3 |
| `Microsoft.AspNetCore.ResponseCaching.Abstractions.dll` | 31,024 | 30.3 |
| `Microsoft.AspNetCore.ResponseCaching.dll` | 149,816 | 146.3 |
| `Microsoft.AspNetCore.ResponseCompression.dll` | 84,240 | 82.3 |
| `Microsoft.AspNetCore.Rewrite.dll` | 219,448 | 214.3 |
| `Microsoft.AspNetCore.Routing.Abstractions.dll` | 59,664 | 58.3 |
| `Microsoft.AspNetCore.Routing.dll` | 825,608 | 806.3 |
| `Microsoft.AspNetCore.Server.HttpSys.dll` | 641,288 | 626.3 |
| `Microsoft.AspNetCore.Server.IIS.dll` | 678,152 | 662.3 |
| `Microsoft.AspNetCore.Server.IISIntegration.dll` | 51,504 | 50.3 |
| `Microsoft.AspNetCore.Server.Kestrel.Core.dll` | 2,312,464 | 2258.3 |
| `Microsoft.AspNetCore.Server.Kestrel.dll` | 35,128 | 34.3 |
| `Microsoft.AspNetCore.Server.Kestrel.Transport.NamedPipes.dll` | 141,584 | 138.3 |
| `Microsoft.AspNetCore.Server.Kestrel.Transport.Quic.dll` | 239,920 | 234.3 |
| `Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.dll` | 166,152 | 162.3 |
| `Microsoft.AspNetCore.Session.dll` | 92,464 | 90.3 |
| `Microsoft.AspNetCore.SignalR.Common.dll` | 88,376 | 86.3 |
| `Microsoft.AspNetCore.SignalR.Core.dll` | 493,840 | 482.3 |
| `Microsoft.AspNetCore.SignalR.dll` | 39,184 | 38.3 |
| `Microsoft.AspNetCore.SignalR.Protocols.Json.dll` | 84,272 | 82.3 |
| `Microsoft.AspNetCore.StaticFiles.dll` | 166,192 | 162.3 |
| `Microsoft.AspNetCore.WebSockets.dll` | 76,088 | 74.3 |
| `Microsoft.AspNetCore.WebUtilities.dll` | 256,264 | 250.3 |
| `Microsoft.Extensions.AI.Abstractions.dll` | 681,272 | 665.3 |
| `Microsoft.Extensions.Caching.Abstractions.dll` | 36,648 | 35.8 |
| `Microsoft.Extensions.Caching.Memory.dll` | 96,560 | 94.3 |
| `Microsoft.Extensions.Configuration.Abstractions.dll` | 27,432 | 26.8 |
| `Microsoft.Extensions.Configuration.Binder.dll` | 88,328 | 86.3 |
| `Microsoft.Extensions.Configuration.CommandLine.dll` | 47,368 | 46.3 |
| `Microsoft.Extensions.Configuration.dll` | 92,424 | 90.3 |
| `Microsoft.Extensions.Configuration.EnvironmentVariables.dll` | 39,184 | 38.3 |
| `Microsoft.Extensions.Configuration.FileExtensions.dll` | 51,512 | 50.3 |
| `Microsoft.Extensions.Configuration.Ini.dll` | 47,368 | 46.3 |
| `Microsoft.Extensions.Configuration.Json.dll` | 51,504 | 50.3 |
| `Microsoft.Extensions.Configuration.KeyPerFile.dll` | 43,312 | 42.3 |
| `Microsoft.Extensions.Configuration.UserSecrets.dll` | 47,368 | 46.3 |
| `Microsoft.Extensions.Configuration.Xml.dll` | 63,760 | 62.3 |
| `Microsoft.Extensions.DependencyInjection.Abstractions.dll` | 64,808 | 63.3 |
| `Microsoft.Extensions.DependencyInjection.dll` | 219,448 | 214.3 |
| `Microsoft.Extensions.Diagnostics.Abstractions.dll` | 29,992 | 29.3 |
| `Microsoft.Extensions.Diagnostics.dll` | 71,952 | 70.3 |
| `Microsoft.Extensions.Diagnostics.HealthChecks.Abstractions.dll` | 43,272 | 42.3 |
| `Microsoft.Extensions.Diagnostics.HealthChecks.dll` | 112,904 | 110.3 |
| `Microsoft.Extensions.Features.dll` | 47,368 | 46.3 |
| `Microsoft.Extensions.FileProviders.Abstractions.dll` | 22,312 | 21.8 |
| `Microsoft.Extensions.FileProviders.Composite.dll` | 35,080 | 34.3 |
| `Microsoft.Extensions.FileProviders.Embedded.dll` | 76,080 | 74.3 |
| `Microsoft.Extensions.FileProviders.Physical.dll` | 92,432 | 90.3 |
| `Microsoft.Extensions.FileSystemGlobbing.dll` | 100,616 | 98.3 |
| `Microsoft.Extensions.Hosting.Abstractions.dll` | 53,032 | 51.8 |
| `Microsoft.Extensions.Hosting.dll` | 153,912 | 150.3 |
| `Microsoft.Extensions.Http.dll` | 190,768 | 186.3 |
| `Microsoft.Extensions.Identity.Core.dll` | 448,776 | 438.3 |
| `Microsoft.Extensions.Identity.Stores.dll` | 88,328 | 86.3 |
| `Microsoft.Extensions.Localization.Abstractions.dll` | 35,120 | 34.3 |
| `Microsoft.Extensions.Localization.dll` | 59,704 | 58.3 |
| `Microsoft.Extensions.Logging.Abstractions.dll` | 65,832 | 64.3 |
| `Microsoft.Extensions.Logging.Configuration.dll` | 47,376 | 46.3 |
| `Microsoft.Extensions.Logging.Console.dll` | 158,000 | 154.3 |
| `Microsoft.Extensions.Logging.Debug.dll` | 35,080 | 34.3 |
| `Microsoft.Extensions.Logging.dll` | 100,656 | 98.3 |
| `Microsoft.Extensions.Logging.EventLog.dll` | 47,416 | 46.3 |
| `Microsoft.Extensions.Logging.EventSource.dll` | 63,800 | 62.3 |
| `Microsoft.Extensions.Logging.TraceSource.dll` | 39,224 | 38.3 |
| `Microsoft.Extensions.ObjectPool.dll` | 43,272 | 42.3 |
| `Microsoft.Extensions.Options.ConfigurationExtensions.dll` | 39,176 | 38.3 |
| `Microsoft.Extensions.Options.DataAnnotations.dll` | 39,176 | 38.3 |
| `Microsoft.Extensions.Options.dll` | 64,296 | 62.8 |
| `Microsoft.Extensions.Primitives.dll` | 43,816 | 42.8 |
| `Microsoft.Extensions.WebEncoders.dll` | 39,176 | 38.3 |
| `Microsoft.JSInterop.dll` | 145,680 | 142.3 |
| `Microsoft.Net.Http.Headers.dll` | 223,536 | 218.3 |
| `ModelContextProtocol.AspNetCore.dll` | 148,480 | 145 |
| `ModelContextProtocol.Core.dll` | 1,302,016 | 1271.5 |
| `ModelContextProtocol.dll` | 91,136 | 89 |
| `System.IO.Pipelines.dll` | 77,136 | 75.3 |
| `System.Net.ServerSentEvents.dll` | 41,256 | 40.3 |
| `System.Threading.RateLimiting.dll` | 166,200 | 162.3 |

**基线侧独有文件:0 个** ⇒ 没有任何文件因 MCP 而消失
(除 §2.2 里那 3 个「同文件不同大小」的版本替换)。

---

## 3. Kestrel / ASP.NET Core native 依赖清单

| 文件 | 大小 | 作用 |
|---|---|---|
| `aspnetcorev2_inprocess.dll` | 383,512 B | ASP.NET Core 进程内运行时(**唯一的 native**) |
| `Microsoft.AspNetCore.Server.Kestrel.Core.dll` | 2,312,464 B | Kestrel 核心(最大单文件) |
| `Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.dll` | 166,152 B | Kestrel 的 socket 传输(本项目用 `ListenLocalhost`) |
| `Microsoft.AspNetCore.Server.Kestrel.Transport.NamedPipes.dll` | 141,584 B | 命名管道传输(本项目不用) |
| `Microsoft.AspNetCore.Server.Kestrel.Transport.Quic.dll` | 239,920 B | HTTP/3 QUIC(本项目不用) |
| `Microsoft.AspNetCore.Server.Kestrel.dll` | 35,128 B | Kestrel 门面 |
| `Microsoft.AspNetCore.Server.HttpSys.dll` | 641,288 B | http.sys 传输(本项目不用) |
| `Microsoft.AspNetCore.Server.IIS.dll` | 678,152 B | IIS 集成(本项目不用) |
| `Microsoft.AspNetCore.Server.IISIntegration.dll` | 51,504 B | IIS 集成(本项目不用) |

⇒ 🔴 **可裁剪空间(仅作记录,本 task 未实施)**:
Kestrel 只用 `ListenLocalhost` ⇒ socket 传输是唯一必需的;
`Quic` / `NamedPipes` / `HttpSys` / `IIS` / `IISIntegration` 五个传输实现
(≈ **1,757,648 B ≈ 1.68 MB**)在本项目里**永远不会被加载**。
ASP.NET Core 侧同理 —— MVC / Razor / Blazor Components / SignalR / Identity
(单 `Microsoft.AspNetCore.Mvc.Core.dll` 就 1.96 MB)全都不需要。
⚠️ 这些**不能**靠 `<PublishTrimmed>` 简单解决(WPF + 反射 + DI 的 trim 风险很高),
但**如果**将来要做 ASP.NET Core 侧瘦身,这里是清单。

---

## 4. MCP 引入的依赖清单

### 4.1 直接新增(2 个 PackageReference + 1 个 FrameworkReference)

| 包 / 引用 | 版本 | 用途 |
|---|---|---|
| `ModelContextProtocol` | **2.3.0** | `AddMcpServer` / `McpServerTool` 描述符 / `McpClient` / `HttpClientTransport` |
| `ModelContextProtocol.AspNetCore` | **2.3.0** | Streamable HTTP transport + `MapMcp` + `WithHttpTransport` |
| `FrameworkReference Microsoft.AspNetCore.App` | (随 SDK) | `WebApplication` / `CreateSlimBuilder` / Kestrel |

🔒 **锁 2.3.0**:SDK 2.x 有 breaking change,升级成本集中在 `McpServerHost.cs`。

### 4.2 传递依赖(来自 NuGet 包元数据)

`ModelContextProtocol 2.3.0`:
```
ModelContextProtocol.Core                2.3.0
Microsoft.Extensions.Caching.Abstractions 10.0.13
Microsoft.Extensions.Hosting.Abstractions 10.0.13
```

`ModelContextProtocol.AspNetCore 2.3.0`:
```
ModelContextProtocol                     2.3.0
```

`ModelContextProtocol.Core 2.3.0`(net8.0 目标):
```
Microsoft.Extensions.AI.Abstractions       10.11.0
Microsoft.Extensions.Logging.Abstractions 10.0.13
System.IO.Pipelines                       10.0.13
System.Net.ServerSentEvents               10.0.13
```

⚠️ 注意 `Microsoft.Extensions.* 10.x` —— SDK 2.3.0 的传递依赖指向 **10.x**,
而本项目目标框架是 `net8.0-windows`。**实测两侧 publish 均 exit code 0**,编译与运行正常
(包内 `net8.0` 资产被正确选中),故此处不做任何版本改动。

---

## 5. 与 spec §12 风险表的对照 —— 需要决策

spec §12 风险表原文:

> | **发布体积 +10-15MB** | 中 | 已由用户接受;实现阶段**实测** self-contained publish 体积并在报告里给出数字。若超预期,可降级为 `PublishTrimmed` 或把 ASP.NET Core 依赖标为可选 |

⇒ 🔴 **实测 25.82 MB 确实「超预期」** ⇒ 按 spec 自己写的处置路径,有两个选项:

| 选项 | 收益 | 代价 / 风险 |
|---|---|---|
| **A. 接受 25.82 MB** | 零改动,官方 SDK + Streamable HTTP 一步到位 | 安装包 +25.82 MB(相对 169 MB 基线 = **+15.3%**) |
| **B. 降级 / 瘦身** | 可能省下 ~5-8 MB | ① `PublishTrimmed` 对 WPF + 反射 + DI 风险高(需实测);② 换掉 ASP.NET Core ⇒ 放弃官方 Streamable HTTP transport,自己实现 HTTP 层 —— **代价远大于收益** |

### 📌 给协调者 / 用户的建议

**建议 A(接受)**。理由:

1. **MCP SDK 闭包只有 2.12 MiB**(4 个 dll,见 §2.1)—— 真正的「MCP 成本」就是这个数。
2. 多出的 24 MB 是 **ASP.NET Core 共享框架的完整拷贝**,而不是 MCP 造成的
   ⇒ 即便将来去掉 MCP、只要还用 ASP.NET Core,这些 dll 也得在。
3. 相对整个安装包(`release/staging/ComfyUIManagement/` = **331.73 MB**),
   +25.82 MB 占 **7.8%** —— 不是灾难性体积。
4. 瘦身路线的**风险收益比很差**:要省的那几 MB 分散在十几个「其实不加载但没法安全裁」的 dll 里
   ⇒ 要么 trim 出兼容性问题,要么自研 HTTP 层。

⚠️ **但这是用户的决策范畴**(D5 决策是用户 2026-11-01 拍的,预期值已过时),
本报告只负责把数字摆出来。

### ✅ 决策结果(2026-11-03,用户已拍板)

⇒ **用户选择「A. 接受现状」** —— 不动 `csproj`、不做 `PublishTrimmed`、不改部署形态。

| 项 | 值 |
|---|---|
| **决定** | **接受 +25.93 MB** |
| **占 staging(331.73 MB)比例** | **+7.8%** |
| **MCP 自身成本** | **2.12 MiB**(4 个 dll,保守口径,见 §2.1) |
| **余下约 24 MB** | ASP.NET Core 共享框架整包 —— 由 `FrameworkReference Microsoft.AspNetCore.App` 引入 |
| **风险** | **0**(零代码改动) |

⇒ 📌 **作为已知取舍记录在案**:后续版本若要减小体积,入口是
　　① 换 `self-contained=false`(需预装 .NET 8 Desktop Runtime,改变部署形态);
　　② 换掉 ASP.NET Core ⇒ 放弃官方 Streamable HTTP transport,自研 HTTP 层
　　　(⇒ MCP 自身反而只需 2.12 MiB)。
⇒ ⚠️ 本次**不做**上述任何一项。


---

## 6. 复现步骤(供验证)

```bash
# ① 建基点 worktree(在 D:/Temp 下,**不要**建在主仓库里)
cd D:/ToolDevelop/ComfyUI
git worktree add --detach D:/Temp/mcp-baseline-publish 44df0e94a

# ② 体检:必须 0 个 D
cd D:/Temp/mcp-baseline-publish && git status --porcelain

# ③ 两侧 publish(参数逐字一致)
cd D:/Temp/mcp-baseline-publish
dotnet publish src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj \
  -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false \
  -o D:/temp/mcp-baseline-out

cd D:/ToolDevelop/ComfyUI
dotnet publish src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj \
  -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false \
  -o D:/temp/mcp-current-out

# ④ 量 dll+exe 总和
#    PowerShell:
#    Get-ChildItem D:/temp/mcp-{baseline,current}-out -Recurse -File |
#      Where-Object { $_.Extension -in '.dll','.exe' } |
#      Measure-Object -Property Length -Sum
```

⚠️ **不要**跑 `scripts/build_release.ps1`(Ruling 59)。
⚠️ **不要**把 publish 产物提交进 git(在 `D:/temp/` 下,天然不在仓库内)。

---

## 7. 与既有 bloat audit 的关系

本目录(`release/bloat-audit-functest-2026-10-13/`)是 2026-10-12/13 那轮 bloat audit 的目录。
本报告是**同一主题下的新增一环**:那一轮瘦身的是「dotnet publish 把 18 个 RID 的
SQLite native 都拷进来」这类问题(T2.4 把 `runtimes/` 从 24.42 MB 压到 0);
本轮量的是**功能引入**(MCP)带来的**净增**,两者口径不同、互不冲突。

⚠️ 一条相关的历史教训(T2.4 / Ruling 1「0 行为影响」已被证伪):
**体积数字必须实测,不能靠估算** —— 本报告的 D5 预期 +10-15MB 就被实测证伪了(+25.82 MB)。

---

**报告生成**:2026-11-03 · T13
**基点 commit**:`44df0e94a` · **实测侧 commit**:`b3ae25c8f`
**SDK**:`10.0.102`

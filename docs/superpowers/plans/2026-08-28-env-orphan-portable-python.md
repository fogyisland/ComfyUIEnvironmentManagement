# EnvOrphanReaper 识别 shipped-portable-python 启动的 env 进程

## Context

当前 `EnvOrphanReaper`(`src-wpf/ComfyUI.Manager/Services/EnvOrphanReaper.cs:106-122`)
只用 `EnvPortProbe.IsEnvProcessOwned(pid, envRootPath)` 判定 port 监听者是否属于本 env,
内部只看 `Process.MainModule.FileName` 的目录是否在 `envRootPath` 下(`EnvPortProbe.cs:95-112`)。

**已知漏判 1**(注释承认,`EnvPortProbe.cs:17-20`):SwarmUI 用 `cmd.exe + .bat` 包装,
MainModule 给的是 `C:\Windows\System32\cmd.exe`,不在 envRootPath 下 → skip。

**新发现的漏判 2**:用 shipped-portable-python(`<projectRoot>/python/python.exe`,
EnvCreatorService 不会用它启动 env——`EnvCreatorService.cs:221` 用 `<venv>/Scripts/python.exe`,
但用户/历史某次可能手动启动过)跑 `<envRoot>/main.py` 的进程。MainModule 给的是
`D:\ToolDevelop\ComfyUI\python\python.exe`,**不在** `<envRoot>` 下,但 CommandLine
含 `<envRoot>/main.py`,**就是我们的 env 进程**。

**用户原话**:
> "内置的 python 系统很小,也只是用来创建 venv 的,不要让他变得奇大无比。他只是基础的环境"
(解释 shipped portable 的设计意图:小,不装包,只用来 venv-bootstrap)

> "我们不是启动会检测吗" (期望 Reaper 在启动期杀掉这种孤儿)

> 用户选了 **「识别为本 app 进程,杀掉」**(AskUserQuestion 已确认)。

**症状重现**:
- `state.db`:env `faceswap` port=7000 status=stopped root=`D:\ToolDevelop\ComfyUI\Envs\faceswap`
- PID 37732:python.exe exe=`D:\ToolDevelop\ComfyUI\python\python.exe` cmd=`D:\ToolDevelop\ComfyUI\Envs\faceswap\main.py --port 7000 --listen 0.0.0.0`
- dev build 启动后,Reaper 跑过但未 kill(PID 仍存活,port 7000 仍占用)

**为什么这是 hotfix**:Reaper 设计意图(line 21-22)是"清理上次 app 崩溃 / hard-kill /
断电导致 env.Status 没翻 stopped 但进程仍监听 port 的孤儿"。当前漏判的进程**正是这种
孤儿**——只是用了 shipped portable python 而非 env 内 venv python。Reaper 漏掉它,
后续启动会冲突(env 创建时 "port in use" 报错)。

## Architecture

扩展 `EnvPortProbe` 判定逻辑,从 **单维度 EXE 路径**升级为 **双维度启发式**:
EXE 在 envRootPath 下 **OR** EXE 是 shipped-portable-python **AND** CommandLine 引用 envRootPath。

新增最小 P/Invoke 读进程 CommandLine(Win32 `GetCommandLine` 不行——只能读本进程;
跨进程必须走 `NtQueryInformationProcess` + `ReadProcessMemory` 读 PEB,
或 WMI `Win32_Process.CommandLine`)。**选 WMI**——简单一个数量级,且 EnvPortProbe.cs:11-14
的注释明确说"RTL_USER_PROCESS_PARAMETERS offset 不稳定,改 heuristic"是已知失败路径,
WMI 是 Windows 官方 stable 接口。

判定函数复用现有 seam(`Func<int, string, bool> EnvOwnerCheck`),不破坏测试 seam。
`IsEnvProcessOwned` 内部加 WMI 调用 + 新判定分支。

**不动**:`ProcessLauncher` 选择 python 的逻辑(line 832-836)——它仍是 venv 内 python 优先;
Reaper 扩展只是 catch "用户手动启动 portable" 的孤儿,**不**改变正常启动路径。

## Tech Stack

- C# 12 / .NET 8 WPF
- `System.Diagnostics.Process` + `System.Management` (WMI Win32_Process)
- xUnit(已有 `EnvOrphanReaperTests` + `EnvPortProbeTests` 套 pattern)
- 现有 seam:`Func<int, string, bool> EnvOwnerCheck`(`EnvOrphanReaper.cs:62`)

## Spec

无独立 spec 文件——本 plan 是从用户反馈 + 现场调查直接落地的 hotfix,
设计讨论嵌入本 plan 的"Decision Log"。

## Global Constraints

1. **fail-safe**:任何 WMI 异常(进程已退出 / 权限不足 / WMI 服务不可用)→ `IsEnvProcessOwned` 返回 false,
   Reaper skip,**不上抛**。沿 `EnvPortProbe.cs:88` "失败一律 false" 原则。
2. **测试 seam 不破**:`Func<int, string, bool> EnvOwnerCheck` 必须保留注入能力,
   单元测试可绕过 WMI。
3. **不引入新 nuget 依赖**:`System.Management` 已在 .NET 8 BCL,直接用。
4. **不修改 ProcessLauncher**:正常 env 启动仍走 env 内 venv python。
5. **不修改 EnvStartupStopper / EnvStartupReconciler**:它们看 DB 状态,跟 Reaper 的
   port-based 启发式正交。
6. **SwarmUI cmd.exe 例外维持**:Reaper 注释 line 17-20 已承认此退化,不修。

---

## Task 1: EnvPortProbe 加 GetProcessCommandLine(Win32 WMI)

**Files**:
- Modify: `src-wpf/ComfyUI.Manager/Services/EnvPortProbe.cs`
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Services/EnvPortProbeTests.cs`

**Interfaces**:
- New static method: `public static string? GetProcessCommandLine(int pid)` 
  (null = 进程不存在 / 权限不足 / WMI 失败,**绝不抛**)
- Internal seam: `internal static Func<int, string?> CommandLineLookup { get; set; } = GetProcessCommandLine;`
  让单元测试不用真 WMI。

**Steps**:

- [ ] **Step 1.1: 写失败测试**

```csharp
[Theory]
[InlineData(0)]
[InlineData(-1)]
public void GetProcessCommandLine_InvalidPid_ReturnsNull(int pid)
{
    Assert.Null(EnvPortProbe.GetProcessCommandLine(pid));
}

[Fact]
public void GetProcessCommandLine_NonexistentPid_ReturnsNull()
{
    // 极不可能存在的 pid(高位 + 已知 dead 区间)
    Assert.Null(EnvPortProbe.GetProcessCommandLine(999_999_999));
}
```

- [ ] **Step 1.2: 跑测试 → 期望 FAIL**(`GetProcessCommandLine` 不存在 → CS0117)

- [ ] **Step 1.3: 实现 Win32 WMI 实现**

`EnvPortProbe.cs` 顶部加:
```csharp
using System.Management;
```

加 `CommandLineLookup` 测试 seam:
```csharp
internal static Func<int, string?> CommandLineLookup { get; set; } = GetProcessCommandLine;
```

加方法:
```csharp
/// <summary>
/// v1.0.0.x: 跨进程读 CommandLine — WMI Win32_Process.CommandLine。
/// 失败(进程不存在 / 权限 / WMI down / 任何异常)→ null,绝不上抛。
/// 启动期 Reaper 路径必须 fail-safe(line 21-22 fail-safe 原则)。
/// </summary>
public static string? GetProcessCommandLine(int pid)
{
    if (pid <= 0) return null;
    var lookup = CommandLineLookup;
    try
    {
        return lookup(pid);
    }
    catch
    {
        return null;
    }
}

private static string? DefaultGetProcessCommandLine(int pid)
{
    using var searcher = new ManagementObjectSearcher(
        $"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
    using var results = searcher.Get();
    foreach (ManagementObject obj in results)
    {
        var cmd = obj["CommandLine"]?.ToString();
        if (!string.IsNullOrEmpty(cmd)) return cmd;
    }
    return null;
}
```

注意:`CommandLineLookup` 默认 delegate **不直接等于** `DefaultGetProcessCommandLine`(防递归);
**default 实现由 static field 初始化时绑定**:

```csharp
internal static Func<int, string?> CommandLineLookup { get; set; } = DefaultGetProcessCommandLine;
```

- [ ] **Step 1.4: 跑测试 → PASS**

- [ ] **Step 1.5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/EnvPortProbe.cs tests-wpf/ComfyUI.Manager.Tests/Services/EnvPortProbeTests.cs
git commit -m "feat(probe): #orphan-portable GetProcessCommandLine WMI helper + fail-safe"
```

## Task 2: IsEnvProcessOwned 扩展 shipped-portable 启发式

**Files**:
- Modify: `src-wpf/ComfyUI.Manager/Services/EnvPortProbe.cs`
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Services/EnvPortProbeTests.cs`

**Decision Logic**:
判定 pid 属于 envRootPath,**满足以下任一即 true**:
1. **现有规则**:`proc.MainModule.FileName` 的目录在 `envRootPath` 下(7/8 built-in + SwarmUI 例外)
2. **新规则**:EXE 路径在 shipped-portable-python 目录(`<projectRoot>/python/`)下
   **AND** CommandLine 包含 `envRootPath`(含 trailing slash + case-insensitive)
3. **未来扩展预留**(本次不实现):Settings.PythonVenvBaseline 路径下的 python 启动 env

**Steps**:

- [ ] **Step 2.1: 写失败测试**

```csharp
[Fact]
public void IsEnvProcessOwned_ShippedPortablePythonWithEnvMainPy_OwnedByEnv()
{
    // 真场景重现:PID 37732 形态
    // 设 injected CommandLineLookup 返回 portable python + env 内 main.py
    var envRoot = @"D:\ToolDevelop\ComfyUI\Envs\faceswap";
    var portablePython = @"D:\ToolDevelop\ComfyUI\python\python.exe";
    var cmdLine = $@"""{portablePython}"" {envRoot}\main.py --port 7000";
    
    // MainModule 给的 exe 路径 = portable(不在 envRoot 下) → 老路径 false
    // CommandLine 含 envRoot → 新路径 true
    
    // 由于测试跑在 Linux/Mac 会跳过 Windows MainModule,改用 injected seam
    // 重构 Task 2.3 让 IsEnvProcessOwned 也走 ExePathLookup seam
    // (详见 Task 2.3 seam 扩展)
}
```

(实际写时,需要先把 IsEnvProcessOwned 改成走 seam。见 Task 2.3。)

- [ ] **Step 2.2: 写核心失败测试(seam 注入)**

测试 seam 扩展后(Step 2.3 完成),写:
```csharp
[Fact]
public void IsEnvProcessOwned_PortablePythonCommandLineContainsEnvRoot_ReturnsTrue()
{
    EnvPortProbe.ExePathLookup = pid => @"D:\ToolDevelop\ComfyUI\python\python.exe";
    EnvPortProbe.CommandLineLookup = pid => 
        $@"""D:\ToolDevelop\ComfyUI\python\python.exe"" D:\ToolDevelop\ComfyUI\Envs\faceswap\main.py --port 7000";
    
    var envRoot = @"D:\ToolDevelop\ComfyUI\Envs\faceswap";
    Assert.True(EnvPortProbe.IsEnvProcessOwned(Environment.ProcessId, envRoot));
}

[Fact]
public void IsEnvProcessOwned_PortablePythonCommandLineDoesNotContainEnvRoot_ReturnsFalse()
{
    EnvPortProbe.ExePathLookup = pid => @"D:\ToolDevelop\ComfyUI\python\python.exe";
    EnvPortProbe.CommandLineLookup = pid =>
        $@"""D:\ToolDevelop\ComfyUI\python\python.exe"" D:\OtherProject\main.py --port 7000";
    
    var envRoot = @"D:\ToolDevelop\ComfyUI\Envs\faceswap";
    Assert.False(EnvPortProbe.IsEnvProcessOwned(Environment.ProcessId, envRoot));
}

[Fact]
public void IsEnvProcessOwned_PortablePythonCommandLineLookupReturnsNull_FailsSafe()
{
    EnvPortProbe.ExePathLookup = pid => @"D:\ToolDevelop\ComfyUI\python\python.exe";
    EnvPortProbe.CommandLineLookup = _ => null;  // WMI 失败
    
    var envRoot = @"D:\ToolDevelop\ComfyUI\Envs\faceswap";
    Assert.False(EnvPortProbe.IsEnvProcessOwned(Environment.ProcessId, envRoot));  // fail-safe false
}
```

- [ ] **Step 2.3: 扩展 seam + 实现新判定**

`EnvPortProbe.cs`:

```csharp
// 测试 seam:pid → exe 路径。null → 走 Process.GetProcessById + MainModule。
internal static Func<int, string?>? ExePathLookup { get; set; }

public static bool IsEnvProcessOwned(int pid, string envRootPath)
{
    if (pid <= 0 || string.IsNullOrEmpty(envRootPath)) return false;
    
    string? exePath;
    try
    {
        exePath = (ExePathLookup is null)
            ? GetExePathByPid(pid)  // 默认实现,封装 MainModule
            : ExePathLookup(pid);
    }
    catch
    {
        return false;
    }
    
    if (string.IsNullOrEmpty(exePath)) return false;
    var procDir = Path.GetDirectoryName(exePath);
    if (string.IsNullOrEmpty(procDir)) return false;
    
    // 规则 1:现有 — procDir 在 envRootPath 下
    if (PathStartsWith(procDir, envRootPath)) return true;
    
    // 规则 2 (v1.0.0.x):EXE 是 shipped-portable-python + CommandLine 引用 envRootPath
    if (IsShippedPortablePython(exePath))
    {
        var cmdLine = GetProcessCommandLine(pid);
        if (!string.IsNullOrEmpty(cmdLine) && ContainsPath(cmdLine, envRootPath))
            return true;
    }
    
    return false;
}

private static string? GetExePathByPid(int pid)
{
    try
    {
        using var proc = Process.GetProcessById(pid);
        return proc.MainModule?.FileName;
    }
    catch
    {
        return null;
    }
}

/// <summary>
/// shipped-portable-python 路径判定:EXE 路径的父目录 == "python" 且其 parent == projectRoot。
/// projectRoot 推断:EXE 路径是 &lt;root&gt;/python/python.exe(Windows) 或 &lt;root&gt;/python/bin/python.exe(Linux)。
/// 简化:直接看 "python\python.exe"(Win) / "python/bin/python.exe"(Linux) 末段。
/// </summary>
private static bool IsShippedPortablePython(string exePath)
{
    if (string.IsNullOrEmpty(exePath)) return false;
    var fileName = Path.GetFileName(exePath);
    if (!string.Equals(fileName, "python.exe", StringComparison.OrdinalIgnoreCase)) return false;
    // 父目录必须是 "python"(兼容 Windows + WSL)
    var parentDir = Path.GetFileName(Path.GetDirectoryName(exePath)?.TrimEnd(
        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    return string.Equals(parentDir, "python", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 在 text 中查找路径(Windows 大小写不敏感 + 接受 path 后跟 \ / " ' 或行尾)。
/// 避免 "D:\Envs\env1extra" 误匹配 envRoot="D:\Envs\env1"。
/// </summary>
internal static bool ContainsPath(string text, string path)
{
    if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(path)) return false;
    var idx = text.IndexOf(path, StringComparison.OrdinalIgnoreCase);
    if (idx < 0) return false;
    // boundary check:path 后必须是 \ / " ' 空白 或 text 结尾
    var after = idx + path.Length;
    if (after >= text.Length) return true;
    char next = text[after];
    return next == Path.DirectorySeparatorChar
        || next == Path.AltDirectorySeparatorChar
        || next == '"' || next == '\'' || char.IsWhiteSpace(next);
}
```

- [ ] **Step 2.4: 跑测试 → PASS**(含 Task 1 的 4 个 + 本 Task 的 3 个 = 7 new)

- [ ] **Step 2.5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/EnvPortProbe.cs tests-wpf/ComfyUI.Manager.Tests/Services/EnvPortProbeTests.cs
git commit -m "feat(probe): IsEnvProcessOwned shipped-portable-python heuristic + CommandLine check"
```

## Task 3: Reaper 集成 + 端到端测试

**Files**:
- Modify: `src-wpf/ComfyUI.Manager/Services/EnvOrphanReaper.cs`(注释更新 + 新场景处理)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Services/EnvOrphanReaperTests.cs`(端到端测试)

**Steps**:

- [ ] **Step 3.1: 写端到端测试**

```csharp
[Fact]
public async Task Reap_PortablePythonWithEnvMainPy_StopperCalled()
{
    // 真场景:PID 37732 = portable python + env main.py
    // Reaper 走全 seam(ExePathLookup 给 portable, CommandLineLookup 给 env cmdline)
    var envRoot = @"D:\Envs\faceswap";
    var (svc, repo) = MakeService();
    var env = MakeEnv("faceswap", envRoot, port: 7000);
    repo.Upsert(env);
    
    svc.ListeningPidLookup = _ => 1234;
    svc.ExePathLookup = _ => @"D:\ToolDevelop\ComfyUI\python\python.exe";
    svc.CommandLineLookup = _ => 
        $@"""D:\ToolDevelop\ComfyUI\python\python.exe"" {envRoot}\main.py --port 7000";
    int stoppedPid = -1;
    svc.Stopper = (e, _, _) => { stoppedPid = e.Pid ?? -1; return Task.CompletedTask; };
    
    var reaped = await svc.ReapOrphansAsync();
    
    Assert.Equal(1, reaped);
    Assert.Equal(1234, stoppedPid);
    Assert.Equal("stopped", repo.Get("faceswap")!.Status);
}
```

需要在 `EnvOrphanReaper` 暴露 `ExePathLookup` / `CommandLineLookup` seam(同 `EnvOwnerCheck` pattern)。

- [ ] **Step 3.2: Reaper 注释更新 + seam 暴露**

`EnvOrphanReaper.cs`:

```csharp
// v1.0.0.x hotfix:EXE 不在 env.RootPath 下时,也用 shipped-portable + CommandLine
// 启发式兜底(见 EnvPortProbe.IsEnvProcessOwned 规则 2)。
// 不破坏现有 EnvOwnerCheck seam,新增 ExePathLookup + CommandLineLookup seam。

public Func<int, string?>? ExePathLookup { get; set; }
public Func<int, string?>? CommandLineLookup { get; set; }

// ReapOrphansAsync 内,在调 ownerCheck 前注入到 EnvPortProbe
var probe = EnvPortProbe.WithExePathLookup(ExePathLookup)
                       .WithCommandLineLookup(CommandLineLookup);
var ownerCheck = EnvOwnerCheck ?? probe.IsEnvProcessOwned;
```

但需要重构 `EnvPortProbe` 让 `IsEnvProcessOwned` 不直接读 static seam,而是走 instance。
**简化方案**:Reaper 在调 `ownerCheck` 之前,**临时把 EnvPortProbe 的 static seam 设为
注入值**,Reaper 结束后还原。看起难看,但避免重构 probe 签名。

**更优方案**(最终采用):
给 `EnvPortProbe` 加两个 helper:
```csharp
internal static IDisposable PushExePathLookup(Func<int, string?>? lookup)
    => new ScopedLookup(() => ExePathLookup = lookup, () => ExePathLookup = null);
```

但 IDisposable 配 static mutable 太糟。**最终方案**:`EnvPortProbe.IsEnvProcessOwned`
的 seam 重构成读 instance field,**`EnvPortProbe` 改成 instance class**——不行,
整个调用链改太多。

**采纳方案 C(实际实现)**:Reaper 直接在调 ownerCheck 前**临时设置** static seam,
Reaper 循环结束后**释放**:
```csharp
var prevExe = EnvPortProbe.ExePathLookup;
var prevCmd = EnvPortProbe.CommandLineLookup;
try
{
    EnvPortProbe.ExePathLookup = ExePathLookup;
    EnvPortProbe.CommandLineLookup = CommandLineLookup;
    var ownerCheck = EnvOwnerCheck ?? EnvPortProbe.IsEnvProcessOwned;
    // ... 既有循环
}
finally
{
    EnvPortProbe.ExePathLookup = prevExe;
    EnvPortProbe.CommandLineLookup = prevCmd;
}
```

静态 mutable + try/finally,Reaper 单例调用频率低(启动期一次),可接受。

(测试 seam 默认 null → EnvPortProbe 走 Process.MainModule 默认实现,无 static pollution。)

- [ ] **Step 3.3: 跑测试 → PASS**(既有 14 + 新 1 = 15 Reaper tests)

- [ ] **Step 3.4: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/EnvOrphanReaper.cs tests-wpf/ComfyUI.Manager.Tests/Services/EnvOrphanReaperTests.cs
git commit -m "feat(reaper): portable-python orphan reaping via CommandLine heuristic"
```

## Task 4: 验证 + 手动 reproduce + 记忆写入

**Steps**:

- [ ] **Step 4.1: 全测试套**

```bash
cd D:\ToolDevelop\ComfyUI
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "EnvOrphanReaperTests|EnvPortProbeTests"
dotnet test tests-wpf/ComfyUI.Manager.Tests/   # full suite
```

- [ ] **Step 4.2: dev build 手动 reproduce**

```powershell
# Kill 当前 dev build
Get-Process -Name "ComfyUI.Manager" | Stop-Process -Force

# 重启 dev build
Start-Process -FilePath "D:\ToolDevelop\ComfyUI\src-wpf\ComfyUI.Manager\bin\Debug\net8.0-windows\ComfyUI.Manager.exe" `
    -WorkingDirectory "D:\ToolDevelop\ComfyUI\src-wpf\ComfyUI.Manager\bin\Debug\net8.0-windows"

# 等 5 秒,检查 port 7000
Get-NetTCPConnection -LocalPort 7000 -ErrorAction SilentlyContinue | Select LocalPort, OwningProcess
# 期望:无输出(port 已释放)

# 检查 DB 状态
python -c "
import sqlite3
conn = sqlite3.connect(r'D:\ToolDevelop\ComfyUI\config\state.db')
for row in conn.execute(\"SELECT id, name, port, status, pid FROM environments WHERE port = 7000\"):
    print(row)
"
# 期望:status=stopped, pid=None
```

- [ ] **Step 4.3: 写 memory 条目**

`C:\Users\徐鹏\.claude\projects\D--ToolDevelop-ComfyUI\memory\project_v1_0_0_x_orphan_portable_python.md`:

```markdown
---
name: v1-0-0-x-orphan-portable-python
description: EnvOrphanReaper 加 shipped-portable-python + CommandLine 启发式;覆盖用户手动跑 portable 启 env 进程的场景
metadata:
  type: project
  originSessionId: 8e0289e2-3f7f-4530-9102-b7fab5eb31a8
  modified: 2026-08-28T...
---

# v1.0.0.x EnvOrphanReaper shipped-portable + CommandLine 启发式 (SHIP-READY)

用户原话:
- "内置的 python 系统很小,也只是用来创建 venv 的,不要让他变得奇大无比。他只是基础的环境"
- "我们不是启动会检测吗" (期望 Reaper 杀掉这种孤儿)

## 场景
PID 37732:python.exe exe=`D:\ToolDevelop\ComfyUI\python\python.exe`(shipped portable)
+ cmd=`D:\ToolDevelop\ComfyUI\Envs\faceswap\main.py --port 7000`
= 孤儿(env.Status=stopped 但进程仍监听),但 EXE 在 env RootPath 外 → 老 Reaper 跳过。

## 修复
`EnvPortProbe.IsEnvProcessOwned` 加规则 2:
EXE 是 shipped-portable(<root>/python/python.exe) + CommandLine 引用 envRootPath → 算本 app。

新测试 seam:
- `EnvPortProbe.CommandLineLookup` (Win32 WMI Win32_Process.CommandLine)
- `EnvPortProbe.ExePathLookup` (替代直接 Process.GetProcessById,便于单元测试)

Reaper 注入 seam:try/finally 临时设置 static seam,循环结束还原。

## 测试 (7 new)
- `GetProcessCommandLine_InvalidPid_ReturnsNull` (×2)
- `GetProcessCommandLine_NonexistentPid_ReturnsNull`
- `IsEnvProcessOwned_PortablePythonCommandLineContainsEnvRoot_ReturnsTrue`
- `IsEnvProcessOwned_PortablePythonCommandLineDoesNotContainEnvRoot_ReturnsFalse`
- `IsEnvProcessOwned_PortablePythonCommandLineLookupReturnsNull_FailsSafe`
- `Reap_PortablePythonWithEnvMainPy_StopperCalled`

## Why
用户手动启 portable python 跑 env → 进程孤儿 → Reaper 漏判 → 后续 port in use 冲突。

## How to apply
- shipped-portable 路径判定:EXE 末段 == python.exe 且父目录 == "python"
- CommandLine 路径边界:用 `ContainsPath` (boundary char \ / " ' whitespace)
- WMI 失败 → null → fail-safe false(Reaper skip)
```

更新 MEMORY.md index 行:`- [v1.0.0.x EnvOrphanReaper shipped-portable + CommandLine](project_v1_0_0_x_orphan_portable_python.md) — SHIP-READY 2026-08-28;7 tests`。

- [ ] **Step 4.4: Commit memory**

```bash
git add .claude/  # memory 不在 git 内,跳过
# memory 文件直接 Write 到 MEMORY 系统,无需 commit
```

## Decision Log

| 决策 | 选择 | 理由 |
|---|---|---|
| 进程 CommandLine 怎么读 | WMI `Win32_Process.CommandLine` | 比 `NtQueryInformationProcess + ReadProcessMemory` PEB 简单一个数量级;注释承认 PEB offset 不稳;WMI 是 Windows 官方 stable 接口;**不需要新 nuget 依赖**(`System.Management` 在 BCL) |
| 判定维度 | EXE 路径 **OR** (EXE 是 shipped-portable **AND** CommandLine 引用 envRootPath) | 既有 7/8 模板不动;只补漏;最小 blast radius |
| shipped-portable 路径判定 | EXE 末段 = `python.exe` 且父目录名 = `python` | 不依赖 projectRoot 反推(避免绝对路径硬编码);兼容 Windows + WSL |
| WMI 异常处理 | try/catch → null → fail-safe false | 沿 `EnvPortProbe.cs:88` 原则;启动期不能 throw |
| Seam 设计 | Reaper 在 ownerCheck 循环外 try/finally 临时设 EnvPortProbe static seam | 避免重构 probe 签名(instance class 会波及其他 caller);Reaper 启动期单次调用,static mutable 风险低 |
| ProcessLauncher 改不改 | 不改 | Reaper 扩展是兜底,不改变正常启动路径(env 内 venv python 优先) |

## Out of Scope

- **不修 SwarmUI cmd.exe 已知漏判**(`EnvPortProbe.cs:17-20` 已承认)——本次只补 portable-python 新场景
- **不扩展到 Settings.PythonVenvBaseline 路径下的 python**——本次 ship-ready 就够,后续若用户改 venv_baseline 启 env 再扩
- **不修改 EnvStartupStopper / EnvStartupReconciler**——它们看 DB 状态,跟 port-based 正交
- **不优化 WMI 性能**——Reaper 启动期一次调用,无 hot path 风险
- **不改 ship portable python 的 size policy**——用户原话是说"小,不装包",不是要改 shipped portable 本身
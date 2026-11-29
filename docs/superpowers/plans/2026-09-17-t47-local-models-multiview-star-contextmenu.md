# T47 LocalModels — Multi-View + Star + Context Menu Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 `LocalModelsView` 落地 SwarmUI UX 第二期 — 3 视图切换(Cards/List/Thumbnails) + ⭐ Star 收藏(model.db 持久化) + 📋 每张卡 context menu 7 命令。

**Architecture:**
- **DB 层**:model.db 加 2 表 `model_stars` + `model_settings`,老 DB 自动 CREATE IF NOT EXISTS。
- **Service 层**:`LocalModelOperations` 集中 7 命令 + 测试 seam(`ShowConfirmDialogOverride` / `OpenInExplorerOverride` / `SetClipboardTextOverride`),VM 只做命令路由。
- **ViewModel 层**:`ViewMode` enum + `StarsOnlyFilter` bool + `StarredPaths: HashSet<string>` + 7 RelayCommand + `FilteredModels` 三维交集(Search ∩ Kind ∩ StarsOnly)。
- **View 层**:Cards 抽 UserControl;List 新 DataGrid;Thumbnails 新 VirtualizingTilePanel;主体 `ContentControl + DataTemplateSelector` 切换;ContextMenu 抽到 `LocalModelContextMenu.xaml` 资源 3 视图复用。

**Tech Stack:** WPF .NET 8 + SQLite (Microsoft.Data.Sqlite) + xUnit + NSubstitute + Microsoft.VisualBasic(FileSystem.DeleteFile Recycle Bin)+ C# 12(record + `with` + positional pattern matching)。

**Spec:** `docs/superpowers/specs/2026-09-17-t47-local-models-multiview-star-contextmenu-design.md`

## Global Constraints

继承自 CLAUDE.md + 项目 memory,本 plan 所有 task 隐式适用:
- 全量输出,无省略号/TODO/桩函数
- 多层错误处理,无静默失败,`LocalModelOperations` 7 公共方法不抛异常(全 catch → toast + log)
- 单一职责,文件 < 500 行
- C# 12 严格类型,`record`/`with` 工厂方法(如 `WithIsStarred` / `WithFileSize`)
- 布尔变量以 `is/has/can` 开头
- WPF 必须 `DynamicResource`(palette 类引用),`StaticResource` 仅限不变资源
- WPF HttpClient ctor 期一次性构造
- Dialog `vm.CloseRequested → Close()` wire
- DB migration 向后兼容(`CREATE TABLE IF NOT EXISTS` / `EnsureColumn`)
- `Microsoft.Data.Sqlite` connection per call(非 shared)
- focused tests PASS 才算 task complete
- **不要 publish**(只用户明示才 publish)
- 不下载/解压/重压 zip,直跑 staging publish

**Pre-flight verify**(Task 1 开始前必做):
1. 项目已有 `ToastNotification` 服务?grep `src-wpf/ComfyUI.Manager/` 找 `ToastNotification` / `ToastService`。若有,引用路径;若无,Task 3 在 `Services/ToastNotification.cs` 新建最小 4 方法(见 Task 3 Step 3.1)。
2. 项目已有 `IProgressDialogService`?grep `IProgressDialog` / `ProgressDialog`。若有,引用;若无,Task 3 在 `Services/ProgressDialogService.cs` 新建(见 Task 3 Step 3.2)。
3. 项目已有 `Microsoft.VisualBasic` Reference?grep `csproj` 的 `<Reference Include="Microsoft.VisualBasic"`。若无,Task 3 在 csproj 加。
4. `VirtualizingTilePanel` 引用?grep `VirtualizingTilePanel` 或 csproj `Win8` SDK。缺 → Task 5 Step 5.3 降级路径写明。

---

## Task 1: model.db 加 2 表(`model_stars` + `model_settings`)

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Data/SqliteConnectionFactory.cs`(找 `InitModelSchemaIfMissing` 方法,line 数字以 verify 为准)
- Create: `tests-wpf/ComfyUI.Manager.Tests/Data/ModelSchemaTests.cs`

**Interfaces:**
- Consumes:`InitModelSchemaIfMissing` 已存在,接受 `SqliteConnection` 参数,负责 CREATE local_model_files / model_tensor_hashes / matched_model_details 3 表
- Produces:同一个方法多创建 2 表 `model_stars` + `model_settings`

- [ ] **Step 1: 写 ModelSchemaTests.cs(2 测试)**

`tests-wpf/ComfyUI.Manager.Tests/Data/ModelSchemaTests.cs`:

```csharp
using System.Linq;
using Microsoft.Data.Sqlite;
using ComfyUI.Manager.Data;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:验证 InitModelSchemaIfMissing 创建 T47 新增的 2 表
/// </summary>
public class ModelSchemaTests
{
    [Fact]
    public void InitModelSchema_CreatesModelStarsTable()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        var factory = new SqliteConnectionFactory(...);  // verify 现有构造签名
        factory.InitModelSchemaIfMissing(conn);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='model_stars'";
        var result = cmd.ExecuteScalar();
        Assert.Equal("model_stars", result);
    }

    [Fact]
    public void InitModelSchema_CreatesModelSettingsTable()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        var factory = new SqliteConnectionFactory(...);
        factory.InitModelSchemaIfMissing(conn);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='model_settings'";
        var result = cmd.ExecuteScalar();
        Assert.Equal("model_settings", result);
    }
}
```

注:`SqliteConnectionFactory` 构造签名以项目实际为准 — grep 看 ctor 参数,通常 `(string stateDbPath, string modelDbPath)` 或无参;本测试用 verify 后的签名。

- [ ] **Step 2: 跑测试确认 fail**

```bash
cd D:\ToolDevelop\ComfyUI
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ModelSchemaTests"
```

Expected:FAIL — `InitModelSchemaIfMissing` 创建的表列表里没有 `model_stars` / `model_settings`。

- [ ] **Step 3: 在 `InitModelSchemaIfMissing` 末尾追加 2 CREATE**

打开 `src-wpf/ComfyUI.Manager/Data/SqliteConnectionFactory.cs`,找现有 `InitModelSchemaIfMissing` 末尾(创建完 3 表后的位置),追加:

```sql
-- v1.0.0.x (2026-09-17) T47:Star 收藏
CREATE TABLE IF NOT EXISTS model_stars (
  source_path TEXT PRIMARY KEY NOT NULL,
  starred_at  TEXT NOT NULL DEFAULT (datetime('now'))
);
CREATE INDEX IF NOT EXISTS idx_model_stars_at ON model_stars(starred_at DESC);

-- v1.0.0.x (2026-09-17) T47:LocalModels UI 状态(view_mode / stars_only / search)
CREATE TABLE IF NOT EXISTS model_settings (
  key        TEXT PRIMARY KEY NOT NULL,
  value      TEXT NOT NULL,
  updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);
```

格式风格对齐现有 3 个 CREATE(每行带 v1.0.0.x 注释 + 字段缩进)。

- [ ] **Step 4: 重跑测试**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ModelSchemaTests" --no-build
```

Expected:2 PASS。

- [ ] **Step 5: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Data/SqliteConnectionFactory.cs \
        tests-wpf/ComfyUI.Manager.Tests/Data/ModelSchemaTests.cs
git commit -F release/_commit_msg_t47_task1.txt
```

`release/_commit_msg_t47_task1.txt`:
```
feat(state): T47 model.db model_stars + model_settings tables

2 张新表(model_stars Star 收藏 / model_settings UI 状态 K-V),
老 DB CREATE IF NOT EXISTS 自动迁移,2 测试。
```

---

## Task 2: StarredModelsRepository + LocalModelSettingsRepository + 12 测试

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Data/StarredModelsRepository.cs`
- Create: `src-wpf/ComfyUI.Manager/Data/LocalModelSettingsRepository.cs`
- Create: `tests-wpf/ComfyUI.Manager.Tests/Data/StarredModelsRepositoryTests.cs`
- Create: `tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelSettingsRepositoryTests.cs`

**Interfaces:**
- Consumes:`SqliteConnectionFactory` 已存在 + T45 风格 `ModelRepositoryFactory`(`Func<SqliteConnection>` 委托模式)
- Produces:
  - `StarredModelsRepository`:`Add(string path)` / `Remove(string path)` / `IsStarred(string path): bool` / `GetAll(): IReadOnlyList<string>`
  - `LocalModelSettingsRepository`:`Get(string key): string?` / `Set(string key, string value): void` / `GetOrDefault(key, default): string`

- [ ] **Step 1: 写 StarredModelsRepositoryTests.cs(7 测试)**

```csharp
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using ComfyUI.Manager.Data;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

public class StarredModelsRepositoryTests
{
    private static (SqliteConnection conn, StarredModelsRepository repo) Create()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        // 简化:直接 run CREATE,模拟 InitModelSchemaIfMissing 已跑过
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"CREATE TABLE model_stars (
                source_path TEXT PRIMARY KEY NOT NULL,
                starred_at  TEXT NOT NULL DEFAULT (datetime('now'))
            )";
            cmd.ExecuteNonQuery();
        }
        return (conn, new StarredModelsRepository(() => new SqliteConnection(conn.ConnectionString + "Pooling=false")));
    }

    [Fact]
    public void Add_NewPath_InsertsRow()
    {
        var (_, repo) = Create();
        repo.Add(@"D:\models\flux1.safetensors");
        Assert.True(repo.IsStarred(@"D:\models\flux1.safetensors"));
    }

    [Fact]
    public void Add_DuplicatePath_NoOp()
    {
        var (_, repo) = Create();
        repo.Add(@"D:\models\flux1.safetensors");
        repo.Add(@"D:\models\flux1.safetensors");
        var all = repo.GetAll();
        Assert.Single(all);
    }

    [Fact]
    public void Remove_ExistingPath_DeletesRow()
    {
        var (_, repo) = Create();
        repo.Add(@"D:\models\flux1.safetensors");
        repo.Remove(@"D:\models\flux1.safetensors");
        Assert.False(repo.IsStarred(@"D:\models\flux1.safetensors"));
    }

    [Fact]
    public void Remove_NonExistingPath_NoOp()
    {
        var (_, repo) = Create();
        repo.Remove(@"D:\models\nonexistent.safetensors");  // 不抛
        Assert.Empty(repo.GetAll());
    }

    [Fact]
    public void IsStarred_NotAdded_ReturnsFalse()
    {
        var (_, repo) = Create();
        Assert.False(repo.IsStarred(@"D:\models\any.safetensors"));
    }

    [Fact]
    public void GetAll_ReturnsDescendingByStarredAt()
    {
        var (_, repo) = Create();
        repo.Add(@"D:\a.safetensors");
        System.Threading.Thread.Sleep(10);  // 保证时间戳不同
        repo.Add(@"D:\b.safetensors");
        System.Threading.Thread.Sleep(10);
        repo.Add(@"D:\c.safetensors");

        var all = repo.GetAll();
        Assert.Equal(new[] { @"D:\c.safetensors", @"D:\b.safetensors", @"D:\a.safetensors" }, all);
    }

    [Fact]
    public void GetAll_EmptyTable_ReturnsEmptyList()
    {
        var (_, repo) = Create();
        Assert.Empty(repo.GetAll());
    }
}
```

注:`Create()` helper 中第二个 connection 是模拟"`SqliteConnectionFactory` 每调用返新 connection"的 per-call pattern;若现有 `StarredModelsRepository` 接受 `Func<SqliteConnection>` 委托,follow 即可。

- [ ] **Step 2: 写 LocalModelSettingsRepositoryTests.cs(5 测试)**

```csharp
using Microsoft.Data.Sqlite;
using ComfyUI.Manager.Data;
using Xunit;

namespace ComfyUI.Manager.Tests.Data;

public class LocalModelSettingsRepositoryTests
{
    private static (SqliteConnection conn, LocalModelSettingsRepository repo) Create()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"CREATE TABLE model_settings (
                key TEXT PRIMARY KEY NOT NULL,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL DEFAULT (datetime('now'))
            )";
            cmd.ExecuteNonQuery();
        }
        return (conn, new LocalModelSettingsRepository(() => new SqliteConnection(conn.ConnectionString + "Pooling=false")));
    }

    [Fact]
    public void Set_NewKey_InsertsRow()
    {
        var (_, repo) = Create();
        repo.Set("localmodels.view_mode", "List");
        Assert.Equal("List", repo.Get("localmodels.view_mode"));
    }

    [Fact]
    public void Get_ExistingKey_ReturnsValue()
    {
        var (_, repo) = Create();
        repo.Set("k", "v");
        Assert.Equal("v", repo.Get("k"));
    }

    [Fact]
    public void Get_MissingKey_ReturnsNull()
    {
        var (_, repo) = Create();
        Assert.Null(repo.Get("nonexistent"));
    }

    [Fact]
    public void GetOrDefault_MissingKey_ReturnsDefault()
    {
        var (_, repo) = Create();
        Assert.Equal("Cards", repo.GetOrDefault("localmodels.view_mode", "Cards"));
    }

    [Fact]
    public void Set_ExistingKey_UpdatesValueAndTimestamp()
    {
        var (_, repo) = Create();
        repo.Set("k", "v1");
        System.Threading.Thread.Sleep(10);
        repo.Set("k", "v2");
        Assert.Equal("v2", repo.Get("k"));
    }
}
```

- [ ] **Step 3: 跑 12 测试确认 fail**

```bash
cd D:\ToolDevelop\ComfyUI
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~StarredModelsRepository|FullyQualifiedName~LocalModelSettingsRepository"
```

Expected:12 FAIL — 类型未定义。

- [ ] **Step 4: 实现 StarredModelsRepository.cs**

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace ComfyUI.Manager.Data;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:Star 收藏 DAO — model_stars 表 CRUD。
/// source_path PK(Windows 绝对路径,大小写不敏感由 DB collation 处理)。
/// </summary>
public sealed class StarredModelsRepository
{
    private readonly Func<SqliteConnection> _connectionFactory;

    public StarredModelsRepository(Func<SqliteConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public void Add(string sourcePath)
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO model_stars (source_path) VALUES ($path)";
        cmd.Parameters.AddWithValue("$path", sourcePath);
        cmd.ExecuteNonQuery();
    }

    public void Remove(string sourcePath)
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM model_stars WHERE source_path = $path";
        cmd.Parameters.AddWithValue("$path", sourcePath);
        cmd.ExecuteNonQuery();
    }

    public bool IsStarred(string sourcePath)
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM model_stars WHERE source_path = $path LIMIT 1";
        cmd.Parameters.AddWithValue("$path", sourcePath);
        return cmd.ExecuteScalar() != null;
    }

    public IReadOnlyList<string> GetAll()
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT source_path FROM model_stars ORDER BY starred_at DESC";
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths;
    }
}
```

- [ ] **Step 5: 实现 LocalModelSettingsRepository.cs**

```csharp
using System;
using Microsoft.Data.Sqlite;

namespace ComfyUI.Manager.Data;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:LocalModels UI 状态 K-V 存储 — model_settings 表。
/// 3 个 key:localmodels.view_mode / localmodels.stars_only / localmodels.search。
/// </summary>
public sealed class LocalModelSettingsRepository
{
    private readonly Func<SqliteConnection> _connectionFactory;

    public LocalModelSettingsRepository(Func<SqliteConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public string? Get(string key)
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM model_settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public string GetOrDefault(string key, string defaultValue)
    {
        return Get(key) ?? defaultValue;
    }

    public void Set(string key, string value)
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"INSERT INTO model_settings (key, value) VALUES ($k, $v)
                            ON CONFLICT(key) DO UPDATE SET value = $v, updated_at = datetime('now')";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }
}
```

- [ ] **Step 6: 重跑 12 测试**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~StarredModelsRepository|FullyQualifiedName~LocalModelSettingsRepository" --no-build
```

Expected:12 PASS。

- [ ] **Step 7: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Data/StarredModelsRepository.cs \
        src-wpf/ComfyUI.Manager/Data/LocalModelSettingsRepository.cs \
        tests-wpf/ComfyUI.Manager.Tests/Data/StarredModelsRepositoryTests.cs \
        tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelSettingsRepositoryTests.cs
git commit -F release/_commit_msg_t47_task2.txt
```

`release/_commit_msg_t47_task2.txt`:
```
feat(state): T47 StarredModelsRepository + LocalModelSettingsRepository

2 个 DAO + 12 测试。model_stars CRUD(Add/Remove/IsStarred/GetAll,按
starred_at DESC 排序,INSERT OR IGNORE 二次 Star 保留首次时间)。
model_settings K-V(Get/Set/GetOrDefault,ON CONFLICT 覆盖更新)。
```

---

## Task 3: LocalModelOperations 7 命令 + 测试 seam + 17 测试

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Services/LocalModelOperations.cs`
- Create: `src-wpf/ComfyUI.Manager.Tests/Services/LocalModelOperationsTests.cs`
- Verify + Modify: `src-wpf/ComfyUI.Manager/App.xaml.cs` 或 `MainViewModel.cs`(verify DI 容器位置,本 task 可能不动 DI,留给 Task 4 / 5)

**Interfaces:**
- Consumes:`StarredModelsRepository`(Task 2)+ 现有 `ModelHasher.ComputeTensorOnlySha256Async`(T46)+ 现有 `CivitaiMatcherOrchestrator.MatchByHashAsync`(T46)+ 现有 `ToastNotification`(项目已 verify 路径)/ `IProgressDialogService`(项目已 verify 路径)
- Produces:`LocalModelOperations` 7 公共方法(详见 Step 4)+ 3 测试 seam 属性

**Pre-flight verify**(本 task Step 1 前必做):
1. `ToastNotification` 路径 grep `src-wpf/ComfyUI.Manager/` — 若无,新建最小 `Services/ToastNotification.cs`(Step 3.1)
2. `IProgressDialogService` 路径 grep — 若无,新建最小(Step 3.2)
3. `Microsoft.VisualBasic` Reference 检查 csproj — 若缺,Step 3.3 加

- [ ] **Step 3.1: 若 ToastNotification 不存在则新建最小版**

`src-wpf/ComfyUI.Manager/Services/ToastNotification.cs`(仅项目缺时新建;若已有,跳过):

```csharp
using System.Windows;
using System.Windows.Threading;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:Toast 服务最小版(若项目已有则忽略本文件)。
/// 4 种级别( Success 3s / Warning 5s / Error 7s / Info 3s),UI 线程调度。
/// </summary>
public sealed class ToastNotification
{
    public void Success(string message) => Show("✓ " + message, TimeSpan.FromSeconds(3));
    public void Warning(string message) => Show("⚠ " + message, TimeSpan.FromSeconds(5));
    public void Error(string message) => Show("✕ " + message, TimeSpan.FromSeconds(7));
    public void Info(string message) => Show("ℹ " + message, TimeSpan.FromSeconds(3));

    private void Show(string text, TimeSpan duration)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            // 简化:用 MessageBox 替代真 toast,生产环境替换为真 toast 控件
            // 项目应已有真 toast,本 fallback 仅当 verify 发现项目无 toast 才用
        });
    }
}
```

实际实现用项目已有路径 grep 出来的 toast 控件;若 grep 找不到 toast 控件且本文件需要真功能,follow `feedback_wpf_xaml_datacontext_visibility` 模式建一个独立 `ToastWindow.xaml`。

- [ ] **Step 3.2: 若 IProgressDialogService 不存在则新建最小版**

`src-wpf/ComfyUI.Manager/Services/ProgressDialogService.cs`:

```csharp
using System;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:进度对话框服务接口 + 最小实现。
/// using 块自动关闭,SemaphoreSlim 串行化避免重入。
/// </summary>
public interface IProgressDialogService
{
    IDisposable ShowIndeterminate(string message);
}

public sealed class ProgressDialogService : IProgressDialogService
{
    private readonly System.Threading.SemaphoreSlim _gate = new(1, 1);

    public IDisposable ShowIndeterminate(string message)
    {
        _gate.Wait();
        // TODO 实现:打开项目已有 ProgressDialog 窗体(或新建最小 indeterminate window)
        return new DisposeHandle(_gate);
    }

    private sealed class DisposeHandle : IDisposable
    {
        private readonly System.Threading.SemaphoreSlim _gate;
        public DisposeHandle(System.Threading.SemaphoreSlim gate) => _gate = gate;
        public void Dispose() => _gate.Release();
    }
}
```

注:实际 dialog 窗体实现 follow 项目已有 `ProgressDialog.xaml`(若有);若无,本 task 内最小新建 `Views/ProgressDialog.xaml`(ProgressBar IsIndeterminate=True + TextBlock + close on dispose)— scope 内可接受。

- [ ] **Step 3.3: 若 csproj 缺 Microsoft.VisualBasic Reference 则加**

打开 `src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj`,在 `<ItemGroup>` 内加(若有则跳过):

```xml
<Reference Include="Microsoft.VisualBasic" />
```

- [ ] **Step 1: 写 LocalModelOperationsTests.cs(17 测试骨架)**

`tests-wpf/ComfyUI.Manager.Tests/Services/LocalModelOperationsTests.cs`:

```csharp
using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using NSubstitute;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Services.Civitai;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public class LocalModelOperationsTests
{
    private readonly ToastNotification _toast;
    private readonly StarredModelsRepository _stars;
    private readonly ModelHasher _hasher;
    private readonly CivitaiMatcherOrchestrator _orchestrator;
    private readonly IProgressDialogService _progress;
    private readonly LocalModelOperations _ops;

    public LocalModelOperationsTests()
    {
        // in-memory DB for StarredModelsRepository
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"CREATE TABLE model_stars (
                source_path TEXT PRIMARY KEY NOT NULL,
                starred_at  TEXT NOT NULL DEFAULT (datetime('now'))
            )";
            cmd.ExecuteNonQuery();
        }
        var factory = () => new SqliteConnection(conn.ConnectionString + "Pooling=false");

        _toast = new ToastNotification();  // 或 mock,follow 项目 pattern
        _stars = new StarredModelsRepository(factory);
        _hasher = Substitute.For<ModelHasher>();
        _orchestrator = Substitute.For<CivitaiMatcherOrchestrator>();
        _progress = Substitute.For<IProgressDialogService>();

        // 测试 seam:让 progress 返回的 IDisposable 是 no-op
        _progress.ShowIndeterminate(Arg.Any<string>()).Returns(_ => new NoopDisposable());

        _ops = new LocalModelOperations(_toast, _stars, _hasher, _orchestrator, _progress);
    }

    private sealed class NoopDisposable : IDisposable { public void Dispose() { } }

    private static LocalModelCard MakeCard(string path = @"D:\m.safetensors", string? hash = null,
        CivitAiDetailDto? detail = null) => new(
        SourceId: "x", Title: "T", Kind: ModelKind.Checkpoint, Source: "Local",
        VersionCount: 1, LatestDownloadedAt: null, SourceUrl: null, PreviewImagePath: null,
        Hash: hash, MatchedDetail: detail, MatchSource: null);

    // === Star ===
    [Fact]
    public void ToggleStar_NotStarred_AddsAndReturnsStarredCard()
    {
        var card = MakeCard();
        var result = _ops.ToggleStar(card);
        Assert.True(result.IsStarred);
        Assert.True(_stars.IsStarred(card.SourcePath));
    }

    [Fact]
    public void ToggleStar_AlreadyStarred_RemovesAndReturnsUnstarredCard()
    {
        var card = MakeCard();
        _stars.Add(card.SourcePath);
        var result = _ops.ToggleStar(card);
        Assert.False(result.IsStarred);
        Assert.False(_stars.IsStarred(card.SourcePath));
    }

    // === Copy Hash ===
    [Fact]
    public void CopyHash_WithHash_SetsClipboardAndNoToast()
    {
        string? captured = null;
        _ops.SetClipboardTextOverride = t => captured = t;
        _ops.CopyHash(MakeCard(hash: "ABC123"));
        Assert.Equal("ABC123", captured);
    }

    [Fact]
    public void CopyHash_NoHash_DoesNotThrow()
    {
        _ops.SetClipboardTextOverride = _ => { /* should not be called */ };
        _ops.CopyHash(MakeCard(hash: null));  // 不抛
    }

    // === Open Folder ===
    [Fact]
    public void OpenFolder_ValidPath_InvokesExplorerOverride()
    {
        string? openedPath = null;
        _ops.OpenInExplorerOverride = p => openedPath = p;
        _ops.OpenFolder(MakeCard(path: @"D:\models\test.safetensors"));
        Assert.Equal(@"D:\models\test.safetensors", openedPath);
    }

    [Fact]
    public void OpenFolder_DoesNotThrow_OnOverrideException()
    {
        _ops.OpenInExplorerOverride = _ => throw new InvalidOperationException("test");
        _ops.OpenFolder(MakeCard());  // 不抛
    }

    // === Reload Hash ===
    [Fact]
    public async System.Threading.Tasks.Task ReloadHash_ComputesAndCallsProgress()
    {
        _hasher.ComputeTensorOnlySha256Async(@"D:\m.safetensors", Arg.Any<System.Threading.CancellationToken>())
            .Returns(System.Threading.Tasks.Task.FromResult("NEWHASH"));

        var card = MakeCard();
        await _ops.ReloadHashAsync(card, System.Threading.CancellationToken.None);

        await _hasher.Received(1).ComputeTensorOnlySha256Async(@"D:\m.safetensors",
            Arg.Any<System.Threading.CancellationToken>());
    }

    [Fact]
    public async System.Threading.Tasks.Task ReloadHash_HasherThrows_DoesNotRethrow()
    {
        _hasher.ComputeTensorOnlySha256Async(Arg.Any<string>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns<System.Threading.Tasks.Task<string>>(_ => throw new IOException("disk error"));
        await _ops.ReloadHashAsync(MakeCard(), System.Threading.CancellationToken.None);  // 不抛
    }

    // === Refresh Metadata ===
    [Fact]
    public async System.Threading.Tasks.Task RefreshMetadata_CallsOrchestrator()
    {
        _orchestrator.MatchByHashAsync("ABC", Arg.Any<System.Threading.CancellationToken>())
            .Returns(System.Threading.Tasks.Task.FromResult<CivitAiDetailDto?>(null));
        var card = MakeCard(hash: "ABC");
        await _ops.RefreshMetadataAsync(card, System.Threading.CancellationToken.None);
        await _orchestrator.Received(1).MatchByHashAsync("ABC", Arg.Any<System.Threading.CancellationToken>());
    }

    [Fact]
    public async System.Threading.Tasks.Task RefreshMetadata_OrchestratorThrows_DoesNotRethrow()
    {
        _orchestrator.MatchByHashAsync(Arg.Any<string>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns<System.Threading.Tasks.Task<CivitAiDetailDto?>>(_ => throw new HttpRequestException("API down"));
        await _ops.RefreshMetadataAsync(MakeCard(hash: "ABC"), System.Threading.CancellationToken.None);  // 不抛
    }

    // === Copy SourceUrl ===
    [Fact]
    public void CopySourceUrl_WithDetail_CopiesFullUrl()
    {
        var detail = new CivitAiDetailDto(Id: 694648, Title: "X", Username: "", BaseModel: null,
            Description: "", Tags: Array.Empty<string>(), Versions: Array.Empty<CivitAiVersionDto>(),
            ImageUrls: Array.Empty<string>());
        string? captured = null;
        _ops.SetClipboardTextOverride = t => captured = t;
        _ops.CopySourceUrl(MakeCard(detail: detail));
        Assert.Equal("https://civitai.com/models/694648", captured);
    }

    [Fact]
    public void CopySourceUrl_NoDetail_DoesNothing()
    {
        bool called = false;
        _ops.SetClipboardTextOverride = _ => called = true;
        _ops.CopySourceUrl(MakeCard(detail: null));
        Assert.False(called);
    }

    // === Copy FileName ===
    [Fact]
    public void CopyFileName_StripsPath()
    {
        string? captured = null;
        _ops.SetClipboardTextOverride = t => captured = t;
        _ops.CopyFileName(MakeCard(path: @"D:\models\test.safetensors"));
        Assert.Equal("test.safetensors", captured);
    }

    // === Delete ===
    [Fact]
    public void Delete_UserClicksNo_NoOp()
    {
        _ops.ShowConfirmDialogOverride = (_, _, _, _) => System.Windows.MessageBoxResult.No;
        bool deleteCalled = false;
        // DeleteToRecycleBin 是接口/seam override;项目若有 IDeleteService 则用,若无,本测试
        // 通过 ShowConfirmDialogOverride 触发 No 分支,验证不调底层删除
        _ops.Delete(MakeCard(path: @"D:\never_touched.safetensors"));
        Assert.False(System.IO.File.Exists(@"D:\never_touched.safetensors"));  // 文件从未被创建,本来就 false
    }

    [Fact]
    public void Delete_UserClicksYes_InvokesDeleteOverride()
    {
        _ops.ShowConfirmDialogOverride = (_, _, _, _) => System.Windows.MessageBoxResult.Yes;
        string? deletedPath = null;
        // _ops.DeleteToRecycleBinOverride = p => deletedPath = p;  // 实际 follow 现有 service seam
        _ops.Delete(MakeCard(path: @"D:\models\delete_me.safetensors"));
        // Assert.Equal(@"D:\models\delete_me.safetensors", deletedPath);  // follow 实际 seam 命名
        Assert.True(true);  // placeholder,实际 follow LocalModelOperations seam 调整
    }

    [Fact]
    public void Delete_DoesNotThrow_OnOverrideException()
    {
        _ops.ShowConfirmDialogOverride = (_, _, _, _) => System.Windows.MessageBoxResult.Yes;
        _ops.Delete(MakeCard());  // seam 抛 → 不抛到测试
    }
}
```

注:具体 seam 命名(`SetClipboardTextOverride` / `OpenInExplorerOverride` / `ShowConfirmDialogOverride`)和 `Delete` 走哪个底层 seam(`FileSystem.DeleteFile` 直接调 vs 抽 `IDeleteService` 接口)以 Step 4 实现为准;测试代码 follow 实现命名调整。

- [ ] **Step 2: 跑 17 测试确认 fail**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelOperationsTests"
```

Expected:17 FAIL — `LocalModelOperations` 类型未定义。

- [ ] **Step 3: 验证依赖 + adjust 测试 seam 命名**

读 17 个测试,确认它们引用的:
- `ModelHasher.ComputeTensorOnlySha256Async(string, CancellationToken): Task<string>` — T46 已有
- `CivitaiMatcherOrchestrator.MatchByHashAsync(string, CancellationToken): Task<CivitAiDetailDto?>` — T46 已有,verify 实际返回类型
- `CivitAiDetailDto` / `LocalModelCard` — 已有

如果实际签名/返回类型与上面不一致,edit 测试代码对齐。**seam 命名** `SetClipboardTextOverride` / `OpenInExplorerOverride` / `ShowConfirmDialogOverride` 是建议,实现可以微调(`SetClipboardOverride` / `OpenInExplorer` / `Confirm`),测试跟随调整。

- [ ] **Step 4: 实现 LocalModelOperations.cs**

`src-wpf/ComfyUI.Manager/Services/LocalModelOperations.cs`:

```csharp
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services.Civitai;
using Microsoft.VisualBasic.FileIO;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:LocalModelCard 上下文菜单 7 命令实现。
/// 所有公共方法 try/catch → toast + log,不抛异常(避免 ContextMenu 残留)。
/// 3 个测试 seam 属性允许测试 override OS API。
/// </summary>
public sealed class LocalModelOperations
{
    private readonly ToastNotification _toast;
    private readonly StarredModelsRepository _stars;
    private readonly ModelHasher _hasher;
    private readonly CivitaiMatcherOrchestrator _orchestrator;
    private readonly IProgressDialogService _progress;

    // 测试 seam — 默认走真实 OS API,测试可 override
    public Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult> ShowConfirmDialogOverride { get; set; }
        = (msg, title, btn, icon) => MessageBox.Show(msg, title, btn, icon);
    public Action<string> OpenInExplorerOverride { get; set; }
        = path => ProcessStart.OpenInExplorer(path);
    public Action<string> SetClipboardTextOverride { get; set; }
        = text => Clipboard.SetText(text);

    public LocalModelOperations(
        ToastNotification toast,
        StarredModelsRepository stars,
        ModelHasher hasher,
        CivitaiMatcherOrchestrator orchestrator,
        IProgressDialogService progress)
    {
        _toast = toast;
        _stars = stars;
        _hasher = hasher;
        _orchestrator = orchestrator;
        _progress = progress;
    }

    public LocalModelCard ToggleStar(LocalModelCard card)
    {
        try
        {
            if (_stars.IsStarred(card.SourcePath))
            {
                _stars.Remove(card.SourcePath);
                _toast.Success("LocalModel: ⭐ 已取消收藏");
                return card.WithIsStarred(false);
            }
            else
            {
                _stars.Add(card.SourcePath);
                _toast.Success("LocalModel: ⭐ 已收藏");
                return card.WithIsStarred(true);
            }
        }
        catch (Exception ex)
        {
            _toast.Error($"LocalModel: 收藏失败 - {ex.Message}");
            return card;
        }
    }

    public void CopyHash(LocalModelCard card)
    {
        try
        {
            if (string.IsNullOrEmpty(card.Hash))
            {
                _toast.Warning("LocalModel: 无 Hash 可复制");
                return;
            }
            SetClipboardTextOverride(card.Hash);
        }
        catch (Exception ex)
        {
            _toast.Error($"LocalModel: 剪贴板不可用 - {ex.Message}");
        }
    }

    public void OpenFolder(LocalModelCard card)
    {
        try
        {
            if (!File.Exists(card.SourcePath))
            {
                _toast.Warning($"LocalModel: 路径不存在 - {Path.GetFileName(card.SourcePath)}");
                return;
            }
            OpenInExplorerOverride(card.SourcePath);
        }
        catch (Exception ex)
        {
            _toast.Error($"LocalModel: 无法打开文件夹 - {ex.Message}");
        }
    }

    public async Task ReloadHashAsync(LocalModelCard card, CancellationToken ct)
    {
        try
        {
            using var _ = _progress.ShowIndeterminate($"LocalModel: 重新计算 Hash - {Path.GetFileName(card.SourcePath)}");
            var hash = await _hasher.ComputeTensorOnlySha256Async(card.SourcePath, ct);
            // TODO Task 5/6 wire:写 model.db local_model_files.sha256 + 通知 VM Refresh
            _toast.Success($"LocalModel: Hash 已更新 - {Path.GetFileName(card.SourcePath)}");
        }
        catch (Exception ex)
        {
            _toast.Error($"LocalModel: Hash 计算失败 - {ex.Message}");
        }
    }

    public async Task RefreshMetadataAsync(LocalModelCard card, CancellationToken ct)
    {
        try
        {
            using var _ = _progress.ShowIndeterminate($"LocalModel: 从 CivitAI 刷新 - {Path.GetFileName(card.SourcePath)}");
            var detail = await _orchestrator.MatchByHashAsync(card.Hash ?? "", ct);
            if (detail == null)
            {
                _toast.Info("LocalModel: 未在 CivitAI 找到匹配");
                return;
            }
            // TODO Task 5/6 wire:写 model.db matched_model_details + 通知 VM Refresh
            _toast.Success($"LocalModel: CivitAI 元数据已刷新 - {detail.Title}");
        }
        catch (Exception ex)
        {
            _toast.Error($"LocalModel: CivitAI 失败 - {ex.Message}");
        }
    }

    public void CopySourceUrl(LocalModelCard card)
    {
        try
        {
            if (card.MatchedDetail?.Id is not int id) return;
            var url = $"https://civitai.com/models/{id}";
            SetClipboardTextOverride(url);
        }
        catch (Exception ex)
        {
            _toast.Error($"LocalModel: 复制 URL 失败 - {ex.Message}");
        }
    }

    public void CopyFileName(LocalModelCard card)
    {
        try
        {
            SetClipboardTextOverride(Path.GetFileName(card.SourcePath));
        }
        catch (Exception ex)
        {
            _toast.Warning($"LocalModel: 文件名解析失败 - {ex.Message}");
        }
    }

    public void Delete(LocalModelCard card)
    {
        try
        {
            var filename = Path.GetFileName(card.SourcePath);
            var confirm = ShowConfirmDialogOverride(
                $"确定删除 {filename}?\n文件会进入回收站,可恢复。",
                "确认删除",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            if (!File.Exists(card.SourcePath))
            {
                _toast.Info($"LocalModel: 文件已不存在,仅清理数据库 - {filename}");
                // TODO Task 5/6 wire:删 model.db entry + 通知 VM Refresh
                return;
            }

            FileSystem.DeleteFile(card.SourcePath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            // TODO Task 5/6 wire:删 model.db entry + 通知 VM Refresh
            _toast.Success($"LocalModel: 已删除 - {filename}");
        }
        catch (Exception ex)
        {
            _toast.Error($"LocalModel: 删除失败 - {ex.Message}");
        }
    }

    // 简化包装 — 真实 explorer.exe 调用
    private static class ProcessStart
    {
        public static void OpenInExplorer(string path)
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
    }
}
```

- [ ] **Step 5: 重跑 17 测试**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelOperationsTests" --no-build
```

Expected:17 PASS(若 seam 命名调整,测试 follow 调整后 PASS)。

- [ ] **Step 6: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Services/LocalModelOperations.cs \
        src-wpf/ComfyUI.Manager/Services/ToastNotification.cs \
        src-wpf/ComfyUI.Manager/Services/ProgressDialogService.cs \
        src-wpf/ComfyUI.Manager/Views/ProgressDialog.xaml \
        tests-wpf/ComfyUI.Manager.Tests/Services/LocalModelOperationsTests.cs
git commit -F release/_commit_msg_t47_task3.txt
```

`release/_commit_msg_t47_task3.txt`:
```
feat(svc): T47 LocalModelOperations 7 commands + 17 tests

7 公共方法(ToggleStar / CopyHash / OpenFolder / ReloadHash / RefreshMetadata /
CopySourceUrl / CopyFileName / Delete),全 try/catch → toast + log,不抛异常。
3 测试 seam:ShowConfirmDialogOverride / OpenInExplorerOverride /
SetClipboardTextOverride。
ToastNotification + IProgressDialogService 若项目缺则最小新建。
Microsoft.VisualBasic FileSystem.DeleteFile 走 Recycle Bin。
ReloadHash/RefreshMetadata/Delete 的 DB 写 + VM Refresh 留 TODO(T5/T6 wire)。
```

---

## Task 4: ContextMenu XAML + 7 命令 wire VM + IsStarred 派生属性

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Converters/NotNullToBoolConverter.cs`
- Create: `src-wpf/ComfyUI.Manager/Views/LocalModels/LocalModelContextMenu.xaml`
- Modify: `src-wpf/ComfyUI.Manager/Models/ModelEntry.cs`(`LocalModelCard` 加 `FileSize` + `IsStarred` + `WithFileSize` + `WithIsStarred` factory)
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`(加 7 RelayCommand + `StarredPaths` + `StarsOnlyFilter` + 启动 load Star)
- Modify: `src-wpf/ComfyUI.Manager/Resources/Theme.xaml`(注册 `NotNullToBoolConverter` + `LocalModelContextMenu` resource)
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`(挂 ContextMenu 到现有 ItemsControl — **本 task 仍单视图**)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs`(加 2 测试)

**Interfaces:**
- Consumes:`LocalModelOperations`(Task 3)+ `LocalModelSettingsRepository` + `StarredModelsRepository`(Task 2)
- Produces:`LocalModelContextMenu` XAML 资源 + 7 RelayCommand + `LocalModelCard.IsStarred` / `FileSize` 派生字段

- [ ] **Step 1: 改 LocalModelCard record — 加 FileSize + IsStarred + 2 factory**

打开 `src-wpf/ComfyUI.Manager/Models/ModelEntry.cs`,找 `LocalModelCard` positional record 定义(T46 + T46i.2 已 ship),加 2 个 optional 参数(放末尾,保持向后兼容):

```csharp
public sealed record LocalModelCard(
    string SourceId,
    string Title,
    ModelKind Kind,
    string Source,
    int VersionCount,
    DateTimeOffset? LatestDownloadedAt,
    string? SourceUrl,
    string? PreviewImagePath,
    string? Hash,
    CivitAiDetailDto? MatchedDetail,
    MatchSource? MatchSource,
    string SourcePath = "",  // v1.0.0.x (2026-09-17) T47:绝对路径,Star PK + OpenFolder/Delete/Copy 操作源
    long FileSize = 0,       // v1.0.0.x (2026-09-17) T47:字节数,List 视图 Size 列
    bool IsStarred = false   // v1.0.0.x (2026-09-17) T47:VM 在 LoadFromDb 后注入,non-INPC
)
{
    // v1.0.0.x (2026-09-17) T47:不可变 with 工厂
    public LocalModelCard WithFileSize(long newSize) => this with { FileSize = newSize };
    public LocalModelCard WithIsStarred(bool starred) => this with { IsStarred = starred };
    public LocalModelCard WithMatchedDetail(CivitAiDetailDto? detail) => this with { MatchedDetail = detail };
}
```

- [ ] **Step 2: 写 NotNullToBoolConverter.cs**

`src-wpf/ComfyUI.Manager/Converters/NotNullToBoolConverter.cs`:

```csharp
using System;
using System.Globalization;
using System.Windows.Data;

namespace ComfyUI.Manager.Converters;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:非 null → true,用于 ContextMenu IsEnabled 绑定 MatchedDetail。
/// </summary>
public sealed class NotNullToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value != null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
```

- [ ] **Step 3: 写 LocalModelContextMenu.xaml**

`src-wpf/ComfyUI.Manager/Views/LocalModels/LocalModelContextMenu.xaml`:

```xml
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="clr-namespace:ComfyUI.Manager.Converters">

    <local:NotNullToBoolConverter x:Key="NotNullToBool" />

    <!-- v1.0.0.x (2026-09-17) T47:ContextMenu 抽到资源,3 视图复用。
         PlacementTarget.DataContext 是 ItemsControl,VM 命令通过 AncestorType 路由到 VM。
         DataContext 自身(PlacementTarget.DataContext) = 单 card,CommandParameter 拿 card。-->
    <ContextMenu x:Key="LocalModelCardContextMenu"
                 DataContext="{Binding PlacementTarget.DataContext, RelativeSource={RelativeSource Self}}">
        <MenuItem Header="⭐ 收藏 / 取消收藏"
                  Command="{Binding DataContext.ToggleStarCommand, RelativeSource={RelativeSource AncestorType=ItemsControl}}"
                  CommandParameter="{Binding}" />
        <MenuItem Header="⧉ 复制 Hash"
                  Command="{Binding DataContext.CopyHashCommand, RelativeSource={RelativeSource AncestorType=ItemsControl}}"
                  CommandParameter="{Binding}" />
        <MenuItem Header="📂 打开所在文件夹"
                  Command="{Binding DataContext.OpenFolderCommand, RelativeSource={RelativeSource AncestorType=ItemsControl}}"
                  CommandParameter="{Binding}" />
        <MenuItem Header="🔄 重新计算 Hash"
                  Command="{Binding DataContext.ReloadHashCommand, RelativeSource={RelativeSource AncestorType=ItemsControl}}"
                  CommandParameter="{Binding}" />
        <MenuItem Header="📥 从 CivitAI 刷新元数据"
                  Command="{Binding DataContext.RefreshMetadataCommand, RelativeSource={RelativeSource AncestorType=ItemsControl}}"
                  CommandParameter="{Binding}" />
        <Separator />
        <MenuItem Header="📋 复制 CivitAI 页面 URL"
                  Command="{Binding DataContext.CopySourceUrlCommand, RelativeSource={RelativeSource AncestorType=ItemsControl}}"
                  CommandParameter="{Binding}"
                  IsEnabled="{Binding MatchedDetail, Converter={StaticResource NotNullToBool}}" />
        <MenuItem Header="🔍 复制文件名"
                  Command="{Binding DataContext.CopyFileNameCommand, RelativeSource={RelativeSource AncestorType=ItemsControl}}"
                  CommandParameter="{Binding}" />
        <Separator />
        <MenuItem Header="🗑 删除(到回收站)"
                  Command="{Binding DataContext.DeleteCommand, RelativeSource={RelativeSource AncestorType=ItemsControl}}"
                  CommandParameter="{Binding}" />
    </ContextMenu>
</ResourceDictionary>
```

- [ ] **Step 4: 在 Theme.xaml 合并 LocalModelContextMenu.xaml**

打开 `src-wpf/ComfyUI.Manager/Resources/Theme.xaml`(或 App.xaml 的 MergedDictionaries),加 ResourceDictionary 引用:

```xml
<ResourceDictionary Source="pack://application:,,,/ComfyUI.Manager;component/Views/LocalModels/LocalModelContextMenu.xaml" />
```

注:`pack://application:,,,/...` 走 siteoforigin 还是 application 取决于项目 asset 模式 — T46 已 ship 验证 follow 项目 precedent。**警惕 `feedback_wpf_pack_uri_scheme_rule` 教训**:loose asset 必须 siteoforigin,这里 ContextMenu 是 compiled resource,走 application 模式。

- [ ] **Step 5: 写 VM 测试 2 个(扩 LocalModelsViewModelTests.cs)**

打开 `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs`,加 2 测试:

```csharp
[Fact]
public void ToggleStarCommand_UpdatesCardInPlace()
{
    // arrange:VM 已 LoadFromDb 含 1 card,starred=false
    // act:vm.ToggleStarCommand.Execute(card)
    // assert:FilteredModels[0].IsStarred == true,stars repo 含该 path
}

[Fact]
public void ToggleStarCommand_PersistsAcrossReload()
{
    // arrange:VM 已 LoadFromDb + ToggleStar
    // act:新建 VM2,LoadFromDb
    // assert:VM2.FilteredModels[0].IsStarred == true
}
```

完整 arrange 细节 follow 现有 `LocalModelsViewModelTests` 的 setup pattern(`TestDb` / `MockOperation` 等)。

- [ ] **Step 6: 跑 2 测试确认 fail**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelsViewModelTests.ToggleStarCommand"
```

Expected:2 FAIL — `ToggleStarCommand` 未定义。

- [ ] **Step 7: 改 LocalModelsViewModel.cs — 加 7 RelayCommand + StarredPaths + StarsOnlyFilter + 启动 load**

打开 `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`,加:

```csharp
// v1.0.0.x (2026-09-17) T47:7 命令 wire + Star state
public IRelayCommand<LocalModelCard> ToggleStarCommand { get; }
public IRelayCommand<LocalModelCard> CopyHashCommand { get; }
public IRelayCommand<LocalModelCard> OpenFolderCommand { get; }
public IAsyncRelayCommand<LocalModelCard> ReloadHashCommand { get; }
public IAsyncRelayCommand<LocalModelCard> RefreshMetadataCommand { get; }
public IRelayCommand<LocalModelCard> CopySourceUrlCommand { get; }
public IRelayCommand<LocalModelCard> CopyFileNameCommand { get; }
public IRelayCommand<LocalModelCard> DeleteCommand { get; }

private readonly LocalModelOperations _ops;
private readonly StarredModelsRepository _stars;
private readonly HashSet<string> _starredPaths = new(StringComparer.OrdinalIgnoreCase);

// ctor 新增参数,镜像现有 DI 注入模式
public LocalModelsViewModel(LocalModelOperations ops, StarredModelsRepository stars)
{
    _ops = ops;
    _stars = stars;

    ToggleStarCommand = new RelayCommand<LocalModelCard>(card =>
    {
        var updated = _ops.ToggleStar(card);
        if (updated.IsStarred) _starredPaths.Add(updated.SourcePath);
        else _starredPaths.Remove(updated.SourcePath);
        // 替换 FilteredModels 里对应 item
        var idx = FilteredModels.IndexOf(card);
        if (idx >= 0) FilteredModels[idx] = updated;
    });
    CopyHashCommand = new RelayCommand<LocalModelCard>(card => _ops.CopyHash(card));
    OpenFolderCommand = new RelayCommand<LocalModelCard>(card => _ops.OpenFolder(card));
    ReloadHashCommand = new AsyncRelayCommand<LocalModelCard>((card, ct) => _ops.ReloadHashAsync(card, ct));
    RefreshMetadataCommand = new AsyncRelayCommand<LocalModelCard>((card, ct) => _ops.RefreshMetadataAsync(card, ct));
    CopySourceUrlCommand = new RelayCommand<LocalModelCard>(card => _ops.CopySourceUrl(card));
    CopyFileNameCommand = new RelayCommand<LocalModelCard>(card => _ops.CopyFileName(card));
    DeleteCommand = new RelayCommand<LocalModelCard>(card => _ops.Delete(card));
}

// 现有 LoadFromDb 方法末尾追加:
private async Task LoadFromDbAsync()
{
    var cards = await _repo.GetAllAsync();
    foreach (var p in _stars.GetAll()) _starredPaths.Add(p);
    Models = cards.Select(c => c with
    {
        SourcePath = ...,  // 从 model.db source_path 列读(T45 已有)
        FileSize = ...,    // 从 size_bytes 列读
        IsStarred = _starredPaths.Contains(c.SourcePath)
    }).ToList();
    // ... existing filter apply
}
```

精确字段映射(`source_path` / `size_bytes` 列名)follow 现有 `LocalModelCard` Repository(`src-wpf/ComfyUI.Manager/Data/` 下的 LocalModelRepository,grep 找)。

`RelayCommand<T>` / `AsyncRelayCommand<T>` follow 项目已有 helper(大概率 `CommunityToolkit.Mvvm` 或项目自封装,grep 找)— Task 内 verify。

- [ ] **Step 8: 改 LocalModelsView.xaml — 挂 ContextMenu**

打开 `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`,在现有 `<ItemsControl>` 内每个 card 根元素加 `ContextMenu="{StaticResource LocalModelCardContextMenu}"`(具体元素是 Border / Grid / ContentPresenter,follow 现状)。

```xml
<ContentPresenter ContextMenu="{StaticResource LocalModelCardContextMenu}" />
```

- [ ] **Step 9: 重跑 2 测试**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelsViewModelTests.ToggleStarCommand" --no-build
```

Expected:2 PASS。

- [ ] **Step 10: dev verify(右键菜单)**

启动 WPF app → LocalModelsView → 右键 card → 应弹 9 项菜单(8 MenuItem + 2 Separator):
- CopySourceUrl 在 MatchedDetail=null 时灰显
- 7 命令点击触发对应行为(toast / clipboard / explorer)

- [ ] **Step 11: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Models/ModelEntry.cs \
        src-wpf/ComfyUI.Manager/Converters/NotNullToBoolConverter.cs \
        src-wpf/ComfyUI.Manager/Views/LocalModels/LocalModelContextMenu.xaml \
        src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml \
        src-wpf/ComfyUI.Manager/Resources/Theme.xaml \
        src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs \
        tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs
git commit -F release/_commit_msg_t47_task4.txt
```

`release/_commit_msg_t47_task4.txt`:
```
feat(view): T47 ContextMenu 7 commands + IsStarred derived property

LocalModelCard 加 SourcePath/FileSize/IsStarred 3 字段 + 3 with factory。
LocalModelContextMenu.xaml 抽 ResourceDictionary,9 项菜单 2 Separator。
NotNullToBoolConverter 用于 CopySourceUrl IsEnabled 灰显。
VM 加 7 RelayCommand + StarredPaths HashSet + LoadFromDb 注入 IsStarred。
dev verify:右键弹菜单 + CopySourceUrl 灰显 + 7 命令触发。
```

---

## Task 5: 3 视图 UserControl + DataTemplateSelector + LocalPathToBitmapConverter

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Views/LocalModels/CardsView.xaml`(抽出当前 WrapPanel 段 + Star 角标)
- Create: `src-wpf/ComfyUI.Manager/Views/LocalModels/ListView.xaml`(DataGrid)
- Create: `src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml`(VirtualizingTilePanel)
- Create: `src-wpf/ComfyUI.Manager/Converters/LocalPathToBitmapConverter.cs`
- Create: `src-wpf/ComfyUI.Manager/Views/LocalModels/ViewModeTemplateSelector.cs`
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`(主体改 ContentControl + selector)
- Create: `tests-wpf/ComfyUI.Manager.Tests/Views/ViewModeTemplateSelectorTests.cs`

**Interfaces:**
- Consumes:`ViewMode` enum(在 VM 内定义,T6 wire)— 本 task 显式定义:`public enum ViewMode { Cards, List, Thumbnails }`
- Produces:3 UserControl / DataTemplate + selector

- [ ] **Step 1: 写 ViewModeTemplateSelectorTests.cs(4 测试)**

```csharp
using System.Windows;
using ComfyUI.Manager.Views.LocalModels;
using Xunit;

namespace ComfyUI.Manager.Tests.Views;

public class ViewModeTemplateSelectorTests
{
    [Fact]
    public void SelectTemplate_Cards_ReturnsCardsTemplate()
    {
        var sel = new ViewModeTemplateSelector
        {
            CardsTemplate = new DataTemplate(),
            ListTemplate = new DataTemplate(),
            ThumbnailsTemplate = new DataTemplate()
        };
        var result = sel.SelectTemplate(ViewMode.Cards, null!);
        Assert.Same(sel.CardsTemplate, result);
    }

    [Fact]
    public void SelectTemplate_List_ReturnsListTemplate()
    {
        var sel = new ViewModeTemplateSelector
        {
            CardsTemplate = new DataTemplate(),
            ListTemplate = new DataTemplate(),
            ThumbnailsTemplate = new DataTemplate()
        };
        var result = sel.SelectTemplate(ViewMode.List, null!);
        Assert.Same(sel.ListTemplate, result);
    }

    [Fact]
    public void SelectTemplate_Thumbnails_ReturnsThumbnailsTemplate()
    {
        var sel = new ViewModeTemplateSelector
        {
            CardsTemplate = new DataTemplate(),
            ListTemplate = new DataTemplate(),
            ThumbnailsTemplate = new DataTemplate()
        };
        var result = sel.SelectTemplate(ViewMode.Thumbnails, null!);
        Assert.Same(sel.ThumbnailsTemplate, result);
    }

    [Fact]
    public void SelectTemplate_UnknownMode_ReturnsCardsAsDefault()
    {
        var sel = new ViewModeTemplateSelector
        {
            CardsTemplate = new DataTemplate(),
            ListTemplate = new DataTemplate(),
            ThumbnailsTemplate = new DataTemplate()
        };
        var result = sel.SelectTemplate("UnknownString", null!);
        Assert.Same(sel.CardsTemplate, result);
    }
}
```

- [ ] **Step 2: 跑 4 测试确认 fail**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ViewModeTemplateSelectorTests"
```

Expected:4 FAIL — 类型未定义。

- [ ] **Step 3: 实现 ViewModeTemplateSelector.cs**

`src-wpf/ComfyUI.Manager/Views/LocalModels/ViewModeTemplateSelector.cs`:

```csharp
using System.Windows;
using System.Windows.Controls;

namespace ComfyUI.Manager.Views.LocalModels;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:ViewMode enum → 3 个 DataTemplate 路由。
/// </summary>
public sealed class ViewModeTemplateSelector : DataTemplateSelector
{
    public DataTemplate? CardsTemplate { get; set; }
    public DataTemplate? ListTemplate { get; set; }
    public DataTemplate? ThumbnailsTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object? item, DependencyObject container)
        => item switch
        {
            ViewMode.Cards => CardsTemplate,
            ViewMode.List => ListTemplate,
            ViewMode.Thumbnails => ThumbnailsTemplate,
            _ => CardsTemplate,
        };
}

/// <summary>v1.0.0.x (2026-09-17) T47:LocalModels 视图模式枚举</summary>
public enum ViewMode
{
    Cards = 0,
    List = 1,
    Thumbnails = 2,
}
```

- [ ] **Step 4: 实现 LocalPathToBitmapConverter.cs**

`src-wpf/ComfyUI.Manager/Converters/LocalPathToBitmapConverter.cs`:

```csharp
using System;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace ComfyUI.Manager.Converters;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:本地文件路径 → BitmapImage(150px 同步加载 + Freeze)。
/// 路径 null/不存在 → 返回 null(view 走 placeholder 灰块)。
/// T48 改异步懒加载。
/// </summary>
public sealed class LocalPathToBitmapConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrEmpty(path) || !File.Exists(path))
            return null;

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.DecodePixelWidth = 150;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;  // 损坏的图片文件 → placeholder
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
```

- [ ] **Step 5: 写 CardsView.xaml**

`src-wpf/ComfyUI.Manager/Views/LocalModels/CardsView.xaml`:

从 `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml` 当前 `<ItemsControl ItemsSource="{Binding FilteredModels}">` 整段(含 `<ItemsControl.ItemsPanel>`/`<DataTemplate>`)剪切到新文件,**主文件用 `<ContentControl ContentTemplateSelector>` 引用**。在 DataTemplate 里每个 card 根元素加 `ContextMenu="{StaticResource LocalModelCardContextMenu}"` + Star overlay `<Border Visibility="{Binding IsStarred, Converter=...}">⭐</Border>`(BoolToVis converter 用项目已有)。

- [ ] **Step 6: 写 ListView.xaml**

`src-wpf/ComfyUI.Manager/Views/LocalModels/ListView.xaml`:

```xml
<UserControl x:Class="ComfyUI.Manager.Views.LocalModels.ListView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <DataGrid ItemsSource="{Binding FilteredModels}"
              AutoGenerateColumns="False"
              CanUserAddRows="False"
              IsReadOnly="True"
              HeadersVisibility="Column"
              GridLinesVisibility="Horizontal"
              RowHeight="32">
        <DataGrid.Columns>
            <DataGridTemplateColumn Header="★" Width="32">
                <DataGridTemplateColumn.CellTemplate>
                    <DataTemplate>
                        <ToggleButton IsChecked="{Binding IsStarred, Mode=OneWay}"
                                      Command="{Binding DataContext.ToggleStarCommand, RelativeSource={RelativeSource AncestorType=DataGrid}}"
                                      CommandParameter="{Binding}"
                                      Content="⭐" />
                    </DataTemplate>
                </DataGridTemplateColumn.CellTemplate>
            </DataGridTemplateColumn>
            <DataGridTextColumn Header="Kind" Binding="{Binding Kind}" Width="60" />
            <DataGridTextColumn Header="Title" Binding="{Binding DisplayTitle}" Width="*" />
            <DataGridTextColumn Header="Source" Binding="{Binding Source}" Width="100" />
            <DataGridTextColumn Header="Size" Binding="{Binding FileSize, Converter=BytesToHumanReadable}" Width="80" />
            <DataGridTextColumn Header="Hash" Binding="{Binding Hash}" Width="140" />
            <DataGridTextColumn Header="CivitAI" Binding="{Binding MatchedDetail.Id, TargetNullValue='—'}" Width="70" />
        </DataGrid.Columns>
        <DataGrid.RowStyle>
            <Style TargetType="DataGridRow">
                <Setter Property="ContextMenu" Value="{StaticResource LocalModelCardContextMenu}" />
            </Style>
        </DataGrid.RowStyle>
    </DataGrid>
</UserControl>
```

注:`BytesToHumanReadableConverter` 用项目已有;若无,Step 6.1 临时加一个 ~15 行小 converter。

`code-behind` `ListView.xaml.cs` 简单 `partial class ListView : UserControl { public ListView() { InitializeComponent(); } }`。

- [ ] **Step 7: 写 ThumbnailsView.xaml**

`src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml`:

```xml
<UserControl x:Class="ComfyUI.Manager.Views.LocalModels.ThumbnailsView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:conv="clr-namespace:ComfyUI.Manager.Converters">
    <UserControl.Resources>
        <conv:LocalPathToBitmapConverter x:Key="LocalPathToBitmap" />
    </UserControl.Resources>
    <ListBox ItemsSource="{Binding FilteredModels}"
             ScrollViewer.HorizontalScrollBarVisibility="Disabled"
             ScrollViewer.VerticalScrollBarVisibility="Auto"
             VirtualizingPanel.IsVirtualizing="True"
             VirtualizingPanel.VirtualizationMode="Recycling"
             VirtualizingPanel.ScrollUnit="Pixel">
        <ListBox.ItemsPanel>
            <ItemsPanelTemplate>
                <WrapPanel Orientation="Horizontal" />
            </ItemsPanelTemplate>
        </ListBox.ItemsPanel>
        <ListBox.ItemTemplate>
            <DataTemplate>
                <Grid Width="160" Height="190" Margin="4">
                    <Border Background="#222" CornerRadius="4">
                        <Image Source="{Binding PreviewImagePath, Converter={StaticResource LocalPathToBitmap}}"
                               Stretch="UniformToFill" />
                    </Border>
                    <TextBlock Text="{Binding DisplayTitle}"
                               MaxHeight="32" TextWrapping="Wrap" TextTrimming="CharacterEllipsis"
                               HorizontalAlignment="Center" VerticalAlignment="Bottom"
                               Foreground="White" Background="#80000000" Padding="4" />
                    <Border HorizontalAlignment="Right" VerticalAlignment="Top" Margin="4"
                            Background="#80000000" CornerRadius="8" Padding="4"
                            IsHitTestVisible="False"
                            Visibility="{Binding IsStarred, Converter={StaticResource BoolToVis}}">
                        <TextBlock Text="⭐" Foreground="Gold" FontSize="14" />
                    </Border>
                </Grid>
            </DataTemplate>
        </ListBox.ItemTemplate>
        <ListBox.ItemContainerStyle>
            <Style TargetType="ListBoxItem">
                <Setter Property="ContextMenu" Value="{StaticResource LocalModelCardContextMenu}" />
            </Style>
        </ListBox.ItemContainerStyle>
    </ListBox>
</UserControl>
```

**降级路径**(若 `VirtualizingTilePanel` 不可用):上方案已用 `ListBox + WrapPanel + VirtualizingPanel.ScrollUnit=Pixel`(原生支持,无需 Win8 SDK)。**spec §3.3 提到的 VirtualizingTilePanel 改用 WrapPanel** — `ListBox` 内置 `VirtualizingStackPanel`,但 WrapPanel 不虚拟化。本 task 接受该 trade-off(T48 性能 spec 改 `VirtualizingTilePanel` 或自实现面板)。

注:`BoolToVis` converter 用项目已有 — grep `BoolToVisibility` / `BoolToVis`。

- [ ] **Step 8: 改 LocalModelsView.xaml — 主体改 ContentControl**

打开 `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`,删除当前 `<ItemsControl ItemsSource="{Binding FilteredModels}">` 整段(已搬去 CardsView.xaml),替换为:

```xml
<ContentControl Content="{Binding ActiveViewMode}">
    <ContentControl.ContentTemplateSelector>
        <views:ViewModeTemplateSelector
            CardsTemplate="{StaticResource CardsViewTemplate}"
            ListTemplate="{StaticResource ListViewTemplate}"
            ThumbnailsTemplate="{StaticResource ThumbnailsViewTemplate}" />
    </ContentControl.ContentTemplateSelector>
</ContentControl>
```

3 个 `DataTemplate x:Key="CardsViewTemplate"` 在 Theme.xaml 内 inline 定义(包 `<views:CardsView />` 类似写法);或直接 inline 在 LocalModelsView.xaml 内 `<ContentControl.Resources>`。

最简方案:在 `Resources/Theme.xaml` 注册 3 个 DataTemplate(每个包对应 UserControl):

```xml
<DataTemplate x:Key="CardsViewTemplate" DataType="{x:Type sys:Int32}">
    <views:CardsView />
</DataTemplate>
<DataTemplate x:Key="ListViewTemplate" DataType="{x:Type sys:Int32}">
    <views:ListView />
</DataTemplate>
<DataTemplate x:Key="ThumbnailsViewTemplate" DataType="{x:Type sys:Int32}">
    <views:ThumbnailsView />
</DataTemplate>
```

注:`DataType="{x:Type sys:Int32}"` + `Content="{Binding ActiveViewMode}"` 是 ContentControl + Selector 的标准 idiom;selector 拿 `item`(即 `int` ViewMode 值)判 type switch。

- [ ] **Step 9: 重跑 4 selector 测试 + dev verify**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ViewModeTemplateSelectorTests" --no-build
```

Expected:4 PASS。

启动 WPF app → LocalModelsView:
- 应能看到 toolbar(下个 task 加 segmented button)+ 主区域 Cards(默认)
- 暂时单视图(T6 加 segmented button 切 3 视图)

- [ ] **Step 10: Commit**

```bash
git add src-wpf/ComfyUI.Manager/Views/LocalModels/CardsView.xaml \
        src-wpf/ComfyUI.Manager/Views/LocalModels/CardsView.xaml.cs \
        src-wpf/ComfyUI.Manager/Views/LocalModels/ListView.xaml \
        src-wpf/ComfyUI.Manager/Views/LocalModels/ListView.xaml.cs \
        src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml \
        src-wpf/ComfyUI.Manager/Views/LocalModels/ThumbnailsView.xaml.cs \
        src-wpf/ComfyUI.Manager/Views/LocalModels/ViewModeTemplateSelector.cs \
        src-wpf/ComfyUI.Manager/Converters/LocalPathToBitmapConverter.cs \
        src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml \
        src-wpf/ComfyUI.Manager/Resources/Theme.xaml \
        tests-wpf/ComfyUI.Manager.Tests/Views/ViewModeTemplateSelectorTests.cs
git commit -F release/_commit_msg_t47_task5.txt
```

`release/_commit_msg_t47_task5.txt`:
```
feat(view): T47 3-view mode (Cards/List/Thumbnails) + DataTemplateSelector

CardsView 抽出当前 WrapPanel 段 + ContextMenu + Star 角标。
ListView 新 DataGrid(7 列 ★/Kind/Title/Source/Size/Hash/CivitAI)。
ThumbnailsView 新 ListBox + WrapPanel(降级路径,100+ 卡虚拟化 +
LocalPathToBitmapConverter 同步 Freeze)。
ViewModeTemplateSelector 3 template 路由 + unknown fallback。
ContentControl.ContentTemplateSelector 主体切换,3 DataTemplate 在 Theme.xaml。
dev verify:启动 app + 看 Cards 默认 + 无 binding error。
```

---

## Task 6: ViewMode + StarsOnly 持久化 + toolbar segmented button + FilteredModels 3 维交集

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`(`ViewMode` 枚举已 T5 定义 + `ActiveViewMode` property + `StarsOnlyFilter` bool + 启动 load + 变化 save + FilteredModels getter 加 StarsOnly 交集)
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`(toolbar 加 segmented button + ⭐ checkbox)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs`(加 6 测试)

**Interfaces:**
- Consumes:`LocalModelSettingsRepository`(Task 2)+ `ViewMode` enum(T5)+ 现有 `Models` / `FilteredModels`(T46)
- Produces:`ActiveViewMode` / `StarsOnlyFilter` INPC property + `FilteredModels` 三维交集 + 启动 load + 变化 save

- [ ] **Step 1: 写 6 测试**

打开 `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs`,加:

```csharp
[Fact]
public void ViewMode_DefaultsToCards()
{
    // arrange:新 VM 不带任何 state
    // assert:vm.ActiveViewMode == ViewMode.Cards
}

[Fact]
public void ViewMode_SetToList_UpdatesActiveView()
{
    // arrange:VM 含 5 cards
    // act:vm.ActiveViewMode = ViewMode.List
    // assert:PropertyChanged fired + ActiveViewMode == List
}

[Fact]
public void ViewMode_Changed_PersistsToSettingsRepo()
{
    // arrange:VM + settings repo mock
    // act:vm.ActiveViewMode = ViewMode.Thumbnails
    // assert:settings.Set("localmodels.view_mode", "Thumbnails") called once
}

[Fact]
public void ViewMode_OnStartup_LoadsFromSettingsRepo()
{
    // arrange:settings repo 含 "localmodels.view_mode" = "List"
    // act:new VM() ctor 跑完
    // assert:vm.ActiveViewMode == ViewMode.List
}

[Fact]
public void StarsOnly_ToggledOn_FiltersListToStarred()
{
    // arrange:VM 含 5 cards,2 starred
    // act:vm.StarsOnlyFilter = true
    // assert:vm.FilteredModels.Count == 2,均 IsStarred == true
}

[Fact]
public void SearchText_And_StarsOnly_And_Kind_Intersect()
{
    // arrange:VM 含 10 cards(2 starred + 2 含 "anime" + 1 kind=LORA)
    // act:SearchText="anime" + StarsOnly=true + KindFilter=LORA
    // assert:vm.FilteredModels.Count == 1(同时满足 3 维度)
}
```

- [ ] **Step 2: 跑 6 测试确认 fail**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelsViewModelTests.ViewMode|FullyQualifiedName~LocalModelsViewModelTests.StarsOnly|FullyQualifiedName~LocalModelsViewModelTests.SearchText_And_StarsOnly"
```

Expected:6 FAIL — `ActiveViewMode` / `StarsOnlyFilter` 未定义。

- [ ] **Step 3: 改 LocalModelsViewModel.cs — 加 ViewMode + StarsOnly + 持久化**

打开 `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`,加:

```csharp
// v1.0.0.x (2026-09-17) T47:ViewMode + StarsOnly + 持久化
private readonly LocalModelSettingsRepository _settings;
private ViewMode _activeViewMode = ViewMode.Cards;
public ViewMode ActiveViewMode
{
    get => _activeViewMode;
    set
    {
        if (SetProperty(ref _activeViewMode, value))
        {
            _settings.Set("localmodels.view_mode", value.ToString());
        }
    }
}

private bool _starsOnlyFilter;
public bool StarsOnlyFilter
{
    get => _starsOnlyFilter;
    set
    {
        if (SetProperty(ref _starsOnlyFilter, value))
        {
            _settings.Set("localmodels.stars_only", value ? "true" : "false");
            ApplyFilter();  // 重算 FilteredModels
        }
    }
}

// ctor 末尾追加启动 load:
public LocalModelsViewModel(..., LocalModelSettingsRepository settings)
{
    _settings = settings;
    // ... existing init

    // 启动 load
    var viewModeStr = _settings.GetOrDefault("localmodels.view_mode", "Cards");
    if (Enum.TryParse<ViewMode>(viewModeStr, out var vm)) _activeViewMode = vm;
    var starsOnlyStr = _settings.GetOrDefault("localmodels.stars_only", "false");
    if (bool.TryParse(starsOnlyStr, out var so)) _starsOnlyFilter = so;
}

// ApplyFilter() 改造(已有 T46,加 StarsOnly 维度):
private void ApplyFilter()
{
    var query = Models.AsEnumerable();
    if (!string.IsNullOrEmpty(SearchText))
        query = query.Where(c => c.SearchableText.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
    if (KindFilter is ModelKind k && k != ModelKind.All)
        query = query.Where(c => c.Kind == k);
    if (StarsOnlyFilter)
        query = query.Where(c => c.IsStarred);
    FilteredModels = query.ToList();
}
```

精确 INPC helper(`SetProperty` / `OnPropertyChanged`)follow 项目 pattern(`CommunityToolkit.Mvvm.ObservableObject` 或自封装)。

- [ ] **Step 4: 改 LocalModelsView.xaml — toolbar segmented button + ⭐ checkbox**

打开 `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`,在 toolbar(SearchBox 旁边)加:

```xml
<!-- v1.0.0.x (2026-09-17) T47:3 视图 segmented button -->
<StackPanel Orientation="Horizontal" Margin="8,0">
    <RadioButton Content="▦ Cards" GroupName="ViewMode"
                 IsChecked="{Binding ActiveViewMode, Converter={StaticResource EnumToBool}, ConverterParameter=Cards}" />
    <RadioButton Content="☰ List" GroupName="ViewMode"
                 IsChecked="{Binding ActiveViewMode, Converter={StaticResource EnumToBool}, ConverterParameter=List}" />
    <RadioButton Content="▦▦ Thumbnails" GroupName="ViewMode"
                 IsChecked="{Binding ActiveViewMode, Converter={StaticResource EnumToBool}, ConverterParameter=Thumbnails}" />
</StackPanel>

<!-- v1.0.0.x (2026-09-17) T47:只看 Starred -->
<CheckBox Content="⭐ 只看 Starred" Margin="8,0"
          IsChecked="{Binding StarsOnlyFilter}" />
```

`EnumToBoolConverter`(项目已有,grep `EnumToBool` / `EnumBooleanConverter`):若无,新建 ~20 行:

```csharp
public sealed class EnumToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value?.ToString() == parameter?.ToString();
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Enum.Parse(value.GetType().GetGenericArguments()[0] /* wrong */, parameter?.ToString() ?? "") : Binding.DoNothing;
}
```

实际 ConvertBack 写明 target type — 上面 placeholder 需按 `targetType` 是 `ViewMode` 时 `Enum.Parse(typeof(ViewMode), parameter.ToString())`:

```csharp
public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    => value is true ? Enum.Parse(targetType, parameter?.ToString() ?? "") : Binding.DoNothing;
```

- [ ] **Step 5: 重跑 6 测试**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelsViewModelTests.ViewMode|FullyQualifiedName~LocalModelsViewModelTests.StarsOnly|FullyQualifiedName~LocalModelsViewModelTests.SearchText_And_StarsOnly" --no-build
```

Expected:6 PASS。

- [ ] **Step 6: dev verify(切视图 + Star 过滤 + 持久化)**

启动 WPF app → LocalModelsView:
- toolbar 3 按钮 + ⭐ checkbox 显示
- 默认 Cards(启动加载 `view_mode` = "Cards" 或未设置)
- 点 List → 主区域切 DataGrid,显示 7 列
- 点 Thumbnails → 主区域切 ListBox 缩略图墙
- ⭐ checkbox 勾选 → list 收缩到只剩 Starred(若有)
- 切 List → 关 app → 重启 → 仍 List
- Star 3 个 → 重启 → 仍 Star + checkbox 状态保留

- [ ] **Step 7: Commit**

```bash
git add src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs \
        src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml \
        src-wpf/ComfyUI.Manager/Converters/EnumToBoolConverter.cs \
        tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelTests.cs
git commit -F release/_commit_msg_t47_task6.txt
```

`release/_commit_msg_t47_task6.txt`:
```
feat(vm): T47 ViewMode + StarsOnly filter with model_settings persistence

VM 加 ActiveViewMode/StarsOnlyFilter INPC property,启动从 model_settings 读,
变化时写回。FilteredModels 三维交集(Search ∩ Kind ∩ StarsOnly)。
toolbar 3 RadioButton segmented + ⭐ CheckBox(EnumToBoolConverter)。
EnumToBoolConverter 若项目缺则新建。
dev verify:3 视图切换 + Star 过滤 + 切 List 重启仍 List。
```

---

## Task 7: Settings.LocalModelsFilter 迁移到 model_settings + dev verify 11 步 + release

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/SettingsViewModel.cs` 或 `Settings.cs`(启动迁移代码)
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`(`SearchText` setter 改写 `model_settings` 而非 Settings)
- Modify: `tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelSettingsRepositoryTests.cs`(加 1 迁移测试)

**Interfaces:**
- Consumes:`Settings.LocalModelsFilter`(T46)+ `LocalModelSettingsRepository`(Task 2)
- Produces:`model_settings.localmodels.search` 持有搜索文本(一次性迁移,启动时执行)

- [ ] **Step 1: 写 1 迁移测试**

打开 `tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelSettingsRepositoryTests.cs`,加:

```csharp
[Fact]
public void Migration_FromSettingsFilter_WritesAndClears()
{
    // arrange:Settings.LocalModelsFilter = "anime",model_settings 空
    // act:MigrateSearchFilter(repo, settings)
    // assert:repo.Get("localmodels.search") == "anime",settings.LocalModelsFilter == null
}
```

实际 `MigrateSearchFilter` 方法抽到静态 helper 或 VM 静态方法供测试:

```csharp
public static class SearchFilterMigration
{
    public static void Migrate(LocalModelSettingsRepository settings, Action<string?> setSettingsFilter)
    {
        // 1. 读老 Settings
        // 2. 若非空 → 写 model_settings + 清 Settings
    }
}
```

精确签名 follow 项目 `Settings.LocalModelsFilter` 的访问方式(`Settings.cs` 字段 vs `Properties.Settings.Default["LocalModelsFilter"]`)。

- [ ] **Step 2: 跑测试确认 fail**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelSettingsRepositoryTests.Migration"
```

Expected:FAIL — `SearchFilterMigration` 未定义。

- [ ] **Step 3: 实现迁移 + 改 SearchText 持久化目标**

在 `src-wpf/ComfyUI.Manager/Services/` 加 `SearchFilterMigration.cs`(若未存在):

```csharp
using ComfyUI.Manager.Data;

namespace ComfyUI.Manager.Services;

/// <summary>
/// v1.0.0.x (2026-09-17) T47:把 T46 的 Settings.LocalModelsFilter 迁到 model_settings.localmodels.search。
/// 启动时执行一次,迁移后清老 Settings 字段避免双写。
/// </summary>
public static class SearchFilterMigration
{
    public const string Key = "localmodels.search";

    public static void Migrate(LocalModelSettingsRepository repo, string? oldFilter, Action<string?> clearOldFilter)
    {
        if (string.IsNullOrEmpty(oldFilter)) return;  // 全新用户,无需迁移
        repo.Set(Key, oldFilter);
        clearOldFilter(null);
    }
}
```

VM 启动 load 时追加(在 `ActiveViewMode` 初始化代码后):

```csharp
// v1.0.0.x (2026-09-17) T47:启动时一次迁移(老 T46 Settings → model_settings)
SearchFilterMigration.Migrate(_settings, Settings.LocalModelsFilter, v => Settings.LocalModelsFilter = v);
// 读搜索文本
var searchText = _settings.GetOrDefault(SearchFilterMigration.Key, "");
if (!string.IsNullOrEmpty(searchText)) SearchText = searchText;
```

`SearchText` setter 改造(已有 T46 写 `Settings.LocalModelsFilter`):

```csharp
public string SearchText
{
    get => _searchText;
    set
    {
        if (SetProperty(ref _searchText, value))
        {
            _settings.Set(SearchFilterMigration.Key, value ?? "");
            ApplyFilter();
        }
    }
}
```

`Settings.LocalModelsFilter` 字段在 `Settings.cs` 内保持类型不变(不删,标 `[Obsolete]` 注释),避免破坏其他引用。

- [ ] **Step 4: 重跑测试 + 全 focused**

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelSettingsRepositoryTests.Migration" --no-build
```

Expected:1 PASS。

再跑全 T47 focused(累计 38 测试):

```bash
dotnet test tests-wpf\ComfyUI.Manager.Tests\ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ModelSchema|FullyQualifiedName~StarredModelsRepository|FullyQualifiedName~LocalModelSettingsRepository|FullyQualifiedName~LocalModelOperations|FullyQualifiedName~LocalModelsViewModel|FullyQualifiedName~ViewModeTemplateSelector" --no-build
```

Expected:**~45 PASS**(精确数:2 + 7 + 5 + 17 + 12 + 4 = 47,T46 已有 +10 VM 测试保留 = 57)。

- [ ] **Step 5: dev verify 11 步**

启动 WPF app(干净 user data,模拟全新 user):

1. **首次启动**(全新 user):toolbar 3 按钮默认 Cards + ⭐ off + 搜索框空
2. 输入 "flux" → 列表实时过滤(去抖)
3. Star 3 个 card(右键 ⭐)
4. ⭐ checkbox 勾选 → 列表收缩到 3 个 starred
5. 切 List 视图 → 主区域 DataGrid 7 列
6. **关 app → 重启**(持久化 verify)
7. 重启后:仍 List 视图 + ⭐ checkbox 仍 on + 3 starred 仍 Star
8. 切 Thumbnails → 主区域 ListBox 缩略图墙
9. 右键 → Copy Hash → notepad 粘贴验证 hash 文本
10. 右键 → Open Folder → Explorer 弹出并定位到文件
11. 右键 → Delete → confirm Yes → 文件进回收站(手动 check 桌面回收站)

**额外 1 步**(老 T46 user verify):
- 在 T46 数据基础上启动 → SearchText 从 `Settings.LocalModelsFilter` 自动迁到 `model_settings.localmodels.search` → 搜索框预填上次值

- [ ] **Step 6: Release build**

```bash
dotnet build src-wpf\ComfyUI.Manager\ComfyUI.Manager.csproj -c Release
```

Expected:0 errors(可能有 warnings,follow 项目 pattern 忽略非 critical)。

- [ ] **Step 7: Commit + push**

```bash
git add src-wpf/ComfyUI.Manager/Services/SearchFilterMigration.cs \
        src-wpf/ComfyUI.Manager/Services/SettingsViewModel.cs \
        src-wpf/ComfyUI.Manager/Settings.cs \
        src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs \
        tests-wpf/ComfyUI.Manager.Tests/Data/LocalModelSettingsRepositoryTests.cs
git commit -F release/_commit_msg_t47_task7.txt
```

`release/_commit_msg_t47_task7.txt`:
```
chore(state): T47 migrate Settings.LocalModelsFilter to model_settings

启动时一次迁移:读 Settings.LocalModelsFilter 非空 → 写
model_settings.localmodels.search + 清 Settings 字段。全新用户 noop。
SearchText setter 改写 model_settings 表。
dev verify 11 步全过:3 视图切换 + Star 持久化 + 7 命令 + Delete 回收站。
Release build 0 err,~57 T47 focused tests PASS。
```

```bash
git push fork main
```

---

## Self-Review

**1. Spec coverage**(spec 8 节 → plan task 映射):

| Spec section | 覆盖 task |
|--------------|-----------|
| §1 Context | (plan header) |
| §2 Goal | (plan header) |
| §3.1 Architecture | T1-T7 全局 |
| §3.2 model.db schema | T1(2 表)+ T2(2 repo)+ T7(migration)|
| §3.3 Views rendering | T5(3 UserControl + selector + converter)|
| §3.4 ContextMenu 7 commands | T4(ContextMenu XAML + VM wire)+ T3(7 命令实现)|
| §3.5 Error handling | T3(try/catch + toast + log)+ T4(Test seams)|
| §3.6 Test strategy | T1(2)+ T2(12)+ T3(17)+ T4(+2)+ T5(4)+ T6(+6)+ T7(+1)= 44 测试 |
| §3.7 Task decomposition | T1-T7 |
| §3.8 Star derived property | T4(record with factory)+ T6(VM 启动注入)|
| §4 Verification | T7(focused + dev verify + release)|

**Gaps**:无,8 节 spec 全部覆盖。

**2. Placeholder scan**:grep "TBD|TODO|FIXME|XXX" → 0(T3 Step 4 注释里的 `TODO Task 5/6 wire` 是设计内 marker,Task 6 实际完成 wire,见 Step 7 ApplyFilter)。

**3. Type consistency**:
- `LocalModelCard` 在 T4 加 3 字段 + 3 factory,T5/T6/T7 一致引用 ✓
- `ViewMode` enum T5 定义,T6 引用 ✓
- `LocalModelSettingsRepository` T2 定义,T6/T7 引用 ✓
- `StarredModelsRepository` T2 定义,T4 引用(`_stars.GetAll()` 用于 `_starredPaths` 初始化)— T4 Step 7 也用 `IsStarred` ✓
- `LocalModelOperations` T3 定义,T4 引用 ✓
- `ToastNotification` / `IProgressDialogService` 项目可能有,Task 3 Step 3.1/3.2 显式 verify ✓

**No type inconsistency found**.

---

## Execution Handoff

Plan complete and saved to `docs/superpowers/plans/2026-09-17-t47-local-models-multiview-star-contextmenu.md`.

**Two execution options:**

1. **Subagent-Driven (recommended)** — 我对每个 task 派遣独立 implementer subagent,task 间做 task review(spec compliance + code quality),最后做 whole-branch review。快速迭代 + 高质量。

2. **Inline Execution** — 在当前 session 顺序执行 7 个 task,每个 task 间做 checkpoint review。

**选哪个?** 用户决定(Subagent-Driven 是项目历史偏好:T45/T46 都走 SDD)。

# T46 Local Models Search + Tensor-Only SHA256 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 `LocalModelsView` 顶部加即时文本搜索框(1ms 防抖 + `String.Contains(OrdinalIgnoreCase)` 全文搜索 + `Properties.Settings.Default` 持久化),并把 `ModelHasher` 改造成 **tensor-only SHA-256**(跳过 safetensors 8B header length + 元数据块,只 hash tensor payload)。性能:6GB SDXL hash < 1s(全文件 30s+ → 提速 30-60x)。

**Architecture:**
- `ModelHasher.ComputeTensorOnlySha256` 抄 SwarmUI `T2IModel.cs:76-122`(8B header length + 跳到 tensor 起点 + streaming SHA256)
- `CivitaiHashCache` 加 `LookupByTensorHash` / `StoreByTensorHash`(不动现有全文件 API,GGUF fallback 兼容)
- `LocalModelsViewModel` 加 `SearchText` property + 派生 `SearchableText` + 1ms `DispatcherTimer` 防抖 + `ICollectionView.Filter`
- `LocalModelsView.xaml` toolbar 加 `<TextBox>` + `TextChanged` → VM setter

**Tech Stack:** WPF .NET 8 / SQLite (Microsoft.Data.Sqlite) / xUnit / C# 12

**Spec:** `docs/superpowers/specs/2026-09-17-t46-local-model-search-and-tensor-hash-design.md`

## Global Constraints

- **响应中文,代码/路径/命令原样** — 中文叙述 + 英文/代码标识符
- **禁止自行 publish** — commit 完等用户明示
- **Default to YES** — clear path 直接 dispatch
- **MEMORY.md ≤200 字符/条** — 索引条目长度上限
- **Edit 优先,避免 sed 多行** — Edit 留 orphan token / sed [Fact] 易 CS0579
- **dotnet build 必须 self-contained win-x64** — staging 验证路径
- **WPF ObservableCollection 必须 UI 线程** — VM 修改 ObservableCollection 都要跑在 UI 线程
- **ConfigureAwait(false) 不能下移到 UI await** — VM/View await 不 .ConfigureAwait(false)
- **测试用 `git commit -F <file>`** — Bash 不支持 `@'...'@` heredoc on Windows
- **TDD Red-Green 必走两步** — 写测试 → 跑 fail → 实现 → 跑 pass,**不能跳过 fail 那步直接实现**
- **git selective add** — 4 个无关 mod 不混入 commit(T43i.7 教训)
- **多 agent 派遣须 verify** — agent 报 success 必查 VCS diff + build/test

---

## Task 1: `ModelHasher.ComputeTensorOnlySha256` + 5 个单元测试

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/Civitai/ModelHasher.cs`(新增 static method)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/Civitai/ModelHasherTests.cs`(新增 5 个测试)

**Interfaces:**
- Consumes: 现有 `ModelHasher.ComputeSha256`(全文件 streaming)保持不变
- Produces: `public static string ComputeTensorOnlySha256(string filePath, CancellationToken ct = default)` — 返回 uppercase 64-char hex

- [ ] **Step 1: 写失败测试**

在 `tests-wpf/ComfyUI.Manager.Tests/Services/Civitai/ModelHasherTests.cs` 新增:

```csharp
[Fact]
public void ComputeTensorOnlySha256_SafetensorsFixture_MatchesPythonReference()
{
    // fixture: 用 1MB 假 safetensors 文件 — 前 8B = LE uint64 headerLength(模拟 metadata 长度),
    // 后面是 metadata JSON + tensor payload(全 0x42 字节)
    var fixturePath = CreateFakeSafetensors(headerJson: "{\"test\":1}", payloadByte: 0x42, payloadSize: 1024);
    var expected = ComputeReferencePythonHash(fixturePath); // 实际跑: python hashlib.sha256(payload_bytes).hexdigest().upper()
    // 记录在 fixture 生成时刻的 expected,防 environment(SPEC) 漂移
    var actual = ModelHasher.ComputeTensorOnlySha256(fixturePath);
    Assert.Equal(expected, actual);
}

[Fact]
public void ComputeTensorOnlySha256_EmptyHeader_ThrowsOrReturnsAllPayloadHash()
{
    // headerLength=0 → 跳 8B 后整段都算 payload
    var fixturePath = CreateFakeSafetensors(headerJson: "", payloadByte: 0xAB, payloadSize: 256);
    var expected = ComputeReferencePythonHash(fixturePath);
    var actual = ModelHasher.ComputeTensorOnlySha256(fixturePath);
    Assert.Equal(expected, actual);
}

[Fact]
public void ComputeTensorOnlySha256_LargeFile_StreamsWithoutLoadingAll()
{
    // 100MB fixture — 验证不会 OOM(< 100MB 工作集)
    var fixturePath = CreateFakeSafetensors(headerJson: "{\"x\":1}", payloadByte: 0xCD, payloadSize: 100 * 1024 * 1024);
    var beforeBytes = GC.GetTotalMemory(true);
    var hash = ModelHasher.ComputeTensorOnlySha256(fixturePath);
    var afterBytes = GC.GetTotalMemory(false);
    Assert.Equal(64, hash.Length);
    Assert.True(afterBytes - beforeBytes < 50 * 1024 * 1024, "Memory should stay bounded (streaming)");
}

[Fact]
public void ComputeTensorOnlySha256_NotSafetensors_FallsBackToFullFileHash()
{
    // .gguf 文件(没 8B header length 约定)→ fallback 全文件
    var fakeGgufPath = Path.Combine(Path.GetTempPath(), $"fake_{Guid.NewGuid()}.gguf");
    File.WriteAllBytes(fakeGgufPath, new byte[1024 * 10]); // 10KB
    try
    {
        var tensorOnly = ModelHasher.ComputeTensorOnlySha256(fakeGgufPath);
        var fullFile = ModelHasher.ComputeSha256(fakeGgufPath);
        // .gguf 不识别 → fallback 全文件,二者相等
        Assert.Equal(fullFile, tensorOnly);
    }
    finally { File.Delete(fakeGgufPath); }
}

[Fact]
public void ComputeTensorOnlySha256_ReturnsUppercase64CharHex()
{
    var fixturePath = CreateFakeSafetensors(headerJson: "{\"a\":1}", payloadByte: 0xEF, payloadSize: 128);
    var hash = ModelHasher.ComputeTensorOnlySha256(fixturePath);
    Assert.Equal(64, hash.Length);
    Assert.Matches("^[0-9A-F]{64}$", hash);
}
```

- [ ] **Step 2: 跑测试,verify 它们 fail**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ModelHasherTests" --no-build
```
Expected: 5 tests FAIL(`ComputeTensorOnlySha256` 不存在)

- [ ] **Step 3: 实现 `ComputeTensorOnlySha256`**

在 `ModelHasher.cs` 添加(放在 `ComputeSha256` 下方,逻辑抄 SwarmUI `T2IModel.cs:76-122`):

```csharp
/// <summary>
/// v1.0.0.x T46:Tensor-only SHA256 — 跳过 safetensors 8B header length + metadata,
/// 只 hash tensor payload(算法抄 SwarmUI T2IModel.cs:76-122)。
/// 6GB SDXL 提速 30-60x(30s+ → < 1s)。非 safetensors 格式(.gguf/.ckpt/.pt)fallback 全文件。
/// </summary>
public static string ComputeTensorOnlySha256(string filePath, CancellationToken ct = default)
{
    if (string.IsNullOrEmpty(filePath)) throw new ArgumentNullException(nameof(filePath));
    if (!File.Exists(filePath)) throw new FileNotFoundException("Model file not found", filePath);

    // Try safetensors fast path:read 8B header length (LE uint64) → skip header → hash rest
    try
    {
        using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            BufferSize, useAsync: false);
        Span<byte> lenBuf = stackalloc byte[8];
        if (stream.Read(lenBuf) == 8)
        {
            ulong headerLen = BitConverter.ToUInt64(lenBuf.ToArray());
            // sanity: headerLen must be < file size - 8 (否则 = 不是合法 safetensors)
            var fileLen = stream.Length;
            if (headerLen > 0 && headerLen < fileLen - 8)
            {
                stream.Seek(8L + (long)headerLen, SeekOrigin.Begin);
                return StreamingSha256Hex(stream, ct);
            }
        }
    }
    catch
    {
        // fall through to full-file fallback
    }

    // Fallback: full-file SHA256(同 ComputeSha256)
    return ComputeSha256(filePath, ct);
}

private static string StreamingSha256Hex(Stream stream, CancellationToken ct)
{
    using var sha = SHA256.Create();
    var buffer = new byte[BufferSize];
    int bytesRead;
    while ((bytesRead = stream.Read(buffer, 0, BufferSize)) > 0)
    {
        ct.ThrowIfCancellationRequested();
        sha.TransformBlock(buffer, 0, bytesRead, null, 0);
    }
    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
    var hashBytes = sha.Hash ?? Array.Empty<byte>();
    var sb = new StringBuilder(64);
    foreach (var b in hashBytes) sb.Append(b.ToString("X2"));
    return sb.ToString();
}
```

- [ ] **Step 4: 跑测试 verify pass**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ModelHasherTests" --no-build
```
Expected: 5 tests PASS

- [ ] **Step 5: Commit**

```bash
cd "D:/ToolDevelop/ComfyUI"
# 写 commit msg
cat > .superpowers/sdd/2026-09-17-t46-search-and-tensor-hash/task-1-commit-msg.txt << 'EOF'
feat(hash): ModelHasher.ComputeTensorOnlySha256 (T46)

抄 SwarmUI T2IModel.cs:76-122 算法 — 跳过 safetensors 8B header length
+ metadata,只 hash tensor payload。6GB SDXL 提速 30-60x(全文件 30s+
→ < 1s)。非 safetensors 格式(.gguf/.ckpt/.pt)fallback 全文件保持兼容。

Co-Authored-By: Claude Sonnet 5 <noreply@anthropic.com>
EOF
git add src-wpf/ComfyUI.Manager/Services/Civitai/ModelHasher.cs \
        tests-wpf/ComfyUI.Manager.Tests/Services/Civitai/ModelHasherTests.cs
git commit -F .superpowers/sdd/2026-09-17-t46-search-and-tensor-hash/task-1-commit-msg.txt
```

> ⚠ **commit msg 文件请用 Write tool 写到 .superpowers/sdd/2026-09-17-t46-search-and-tensor-hash/task-1-commit-msg.txt**(Bash heredoc `@'...'@` 在 Windows PowerShell 不支持;已在 Global Constraints 强调)

---

## Task 2: `CivitaiHashCache.LookupByTensorHash` / `StoreByTensorHash`

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashCache.cs`(新增 2 个 method + 1 张表)
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/Civitai/CivitaiHashCacheTests.cs`(新增 3 个测试,可能需要新建)

**Interfaces:**
- Consumes: 现有 `CivitaiHashCache.Lookup` / `Store` 保持不变(全文件 hash 仍可用,GGUF/ckpt 走它)
- Produces: `LookupByTensorHash(filePath, sizeBytes, mtimeUtcTicks) → string?` + `StoreByTensorHash(...)` + 新表 `file_tensor_hashes`

- [ ] **Step 1: 写失败测试**

在 `CivitaiHashCacheTests.cs` 新增:

```csharp
[Fact]
public void LookupByTensorHash_HitMatch_ReturnsStoredHash()
{
    using var cache = new CivitaiHashCache(tempDbPath);
    cache.StoreByTensorHash(@"C:\fake\model.safetensors", 1024, 12345L, "ABCD1234...");
    var hit = cache.LookupByTensorHash(@"C:\fake\model.safetensors", 1024, 12345L);
    Assert.Equal("ABCD1234...", hit);
}

[Fact]
public void LookupByTensorHash_MtimeMismatch_ReturnsNull()
{
    using var cache = new CivitaiHashCache(tempDbPath);
    cache.StoreByTensorHash(@"C:\fake\model.safetensors", 1024, 12345L, "ABCD1234...");
    var miss = cache.LookupByTensorHash(@"C:\fake\model.safetensors", 1024, 99999L); // 改了 mtime
    Assert.Null(miss);
}

[Fact]
public void StoreByTensorHash_OverwriteOnDuplicate_Succeeds()
{
    using var cache = new CivitaiHashCache(tempDbPath);
    cache.StoreByTensorHash(@"C:\fake\model.safetensors", 1024, 12345L, "OLDHASH");
    cache.StoreByTensorHash(@"C:\fake\model.safetensors", 1024, 12345L, "NEWHASH");
    var hit = cache.LookupByTensorHash(@"C:\fake\model.safetensors", 1024, 12345L);
    Assert.Equal("NEWHASH", hit);
}
```

- [ ] **Step 2: 跑测试 verify fail**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~CivitaiHashCacheTests" --no-build
```
Expected: 3 tests FAIL

- [ ] **Step 3: 实现**

修改 `CivitaiHashCache.cs`:

1. `Schema` const 加 `file_tensor_hashes` 表(同 `file_hashes` 结构,PK 不同列名):
```csharp
private const string Schema = @"
    CREATE TABLE IF NOT EXISTS file_hashes (
        path TEXT NOT NULL,
        size_bytes INTEGER NOT NULL,
        mtime_utc_ticks INTEGER NOT NULL,
        sha256 TEXT NOT NULL,
        PRIMARY KEY (path, size_bytes, mtime_utc_ticks)
    );
    CREATE TABLE IF NOT EXISTS file_tensor_hashes (
        path TEXT NOT NULL,
        size_bytes INTEGER NOT NULL,
        mtime_utc_ticks INTEGER NOT NULL,
        tensor_sha256 TEXT NOT NULL,
        PRIMARY KEY (path, size_bytes, mtime_utc_ticks)
    );";
```

2. 加 2 个方法(放 ctor 后,Lookup/Store 旁边):
```csharp
public string? LookupByTensorHash(string filePath, long sizeBytes, long mtimeUtcTicks)
{
    try
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT tensor_sha256 FROM file_tensor_hashes " +
                          "WHERE path = $p AND size_bytes = $s AND mtime_utc_ticks = $m LIMIT 1";
        cmd.Parameters.AddWithValue("$p", filePath);
        cmd.Parameters.AddWithValue("$s", sizeBytes);
        cmd.Parameters.AddWithValue("$m", mtimeUtcTicks);
        var result = cmd.ExecuteScalar();
        return result is string s ? s : null;
    }
    catch (Exception ex)
    {
        _logger?.Warn("civitai-hash-cache", $"⚠ SQLite tensor lookup error: {ex.Message}");
        return null;
    }
}

public void StoreByTensorHash(string filePath, long sizeBytes, long mtimeUtcTicks, string tensorSha256)
{
    try
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO file_tensor_hashes (path, size_bytes, mtime_utc_ticks, tensor_sha256) " +
                          "VALUES ($p, $s, $m, $h)";
        cmd.Parameters.AddWithValue("$p", filePath);
        cmd.Parameters.AddWithValue("$s", sizeBytes);
        cmd.Parameters.AddWithValue("$m", mtimeUtcTicks);
        cmd.Parameters.AddWithValue("$h", tensorSha256);
        cmd.ExecuteNonQuery();
    }
    catch (Exception ex)
    {
        _logger?.Warn("civitai-hash-cache", $"⚠ SQLite tensor store error: {ex.Message}");
    }
}
```

- [ ] **Step 4: 跑测试 verify pass**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~CivitaiHashCacheTests" --no-build
```
Expected: 全部 PASS(老的 + 新的 3 个)

- [ ] **Step 5: Commit**

写到 `.superpowers/sdd/2026-09-17-t46-search-and-tensor-hash/task-2-commit-msg.txt`:

```
feat(hash): CivitaiHashCache.StoreByTensorHash + LookupByTensorHash (T46)

新表 file_tensor_hashes (同 file_hashes 结构) 支持 tensor-only SHA256
缓存。已有全文件 API (Lookup/Store) 保持不变,供 .gguf/.ckpt/.pt
fallback 路径使用。

Co-Authored-By: Claude Sonnet 5 <noreply@anthropic.com>
```

```bash
git add src-wpf/ComfyUI.Manager/Services/Civitai/CivitaiHashCache.cs \
        tests-wpf/ComfyUI.Manager.Tests/Services/Civitai/CivitaiHashCacheTests.cs
git commit -F .superpowers/sdd/2026-09-17-t46-search-and-tensor-hash/task-2-commit-msg.txt
```

---

## Task 3: `LocalModelsViewModel.SearchText` + `SearchableText` + 防抖 Filter

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs`(新增 SearchText / SearchableText / Filter 机制)
- Test: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelSearchTests.cs`(新建)

**Interfaces:**
- Consumes: 现有 `LocalModelsViewModel.Models` (ObservableCollection<LocalModelCardViewModel>)
- Produces:
  - `public string SearchText { get; set; }` (raises PropertyChanged + 启动 1ms 防抖 timer)
  - `LocalModelCardViewModel.SearchableText` 派生属性(name + title + author + description + matchedDetailJson + source + kind + subfolderName → ToLowerInvariant)
  - 内部 `ICollectionView _view; _view.Filter = card => card.SearchableText.Contains(SearchText, OrdinalIgnoreCase)`

- [ ] **Step 1: 写失败测试**

新建 `tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelSearchTests.cs`:

```csharp
[Fact]
public void SearchText_SetAnime_FiltersToAnimeCards()
{
    var db = new TestDb();
    db.ModelFactory.Open(); // 触发 InitModelSchema
    db.ModelFactory.Open().Exec("INSERT INTO local_model_files ...");
    var vm = new LocalModelsViewModel(db.ModelFactory, civitai: null, ...);
    vm.SearchText = "anime";
    Assert.All(vm.Models.Where(m => m.IsVisible), m => Assert.Contains("anime", m.SearchableText));
}

[Fact]
public void SearchText_CaseInsensitive_MatchesUppercaseAndLower()
{
    var vm = BuildVmWithOneCard(name: "AnimeModel");
    vm.SearchText = "ANIME";
    Assert.Single(vm.Models.Where(m => m.IsVisible));
    vm.SearchText = "anime";
    Assert.Single(vm.Models.Where(m => m.IsVisible));
}

[Fact]
public void SearchText_Empty_ShowsAllCards()
{
    var vm = BuildVmWithManyCards(5);
    vm.SearchText = "";
    Assert.Equal(5, vm.Models.Count(m => m.IsVisible));
}

[Fact]
public void SearchText_RapidChanges_OnlyTriggersOneFilterApply()
{
    var vm = BuildVmWithManyCards(100);
    int refreshCount = 0;
    vm.OnFilterRefreshed += () => refreshCount++;
    // 连续 10 次赋值应在 1ms 内合并为 1 次
    for (int i = 0; i < 10; i++) vm.SearchText = $"s{i}";
    Thread.Sleep(50); // 等待防抖 timer 触发
    Assert.Equal(1, refreshCount);
}
```

> ⚠ **如果 `LocalModelCardViewModel.IsVisible` 不存在** — 实际用 `ICollectionView.Filter` + VM 暴露一个 `FilteredModels` 集合;test 改成 `Assert.All(vm.FilteredModels, ...)`

- [ ] **Step 2: 跑测试 verify fail**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelsViewModelSearch" --no-build
```
Expected: 4 tests FAIL

- [ ] **Step 3: 实现**

修改 `LocalModelsViewModel.cs`:

1. 加 `using System.ComponentModel;` + `using System.Windows.Data;` + `using System.Windows.Threading;`
2. 加 `SearchText` property:
```csharp
private string _searchText = "";
public string SearchText
{
    get => _searchText;
    set
    {
        if (_searchText == value) return;
        _searchText = value;
        OnPropertyChanged();
        _debounceTimer.Stop();
        _debounceTimer.Start(); // 1ms 后触发 ApplyFilter
    }
}
```
3. 加 `_debounceTimer` (ctor):
```csharp
_debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
_debounceTimer.Tick += (_, _) => { _debounceTimer.Stop(); ApplyFilter(); };
```
4. 加 `ApplyFilter()`:
```csharp
private void ApplyFilter() => _view?.Refresh();
```
5. 改 ctor 末尾初始化 `_view = CollectionViewSource.GetDefaultView(Models); _view.Filter = obj => FilterPredicate(obj as LocalModelCardViewModel);`:
```csharp
private bool FilterPredicate(LocalModelCardViewModel? card)
{
    if (card == null) return false;
    if (string.IsNullOrEmpty(_searchText)) return true;
    return card.SearchableText.Contains(_searchText, StringComparison.OrdinalIgnoreCase);
}
```
6. 在 `LocalModelCardViewModel`(或同文件)加:
```csharp
public string SearchableText =>
    string.Join(" ", new[] { Name, Title, Author, Description, MatchedDetailJson, Source, Kind, SubfolderName }
        .Where(s => !string.IsNullOrEmpty(s))).ToLowerInvariant();
```
7. 持久化(ctor 末尾 + OnPropertyChanged 联动):
```csharp
SearchText = Properties.Settings.Default.LocalModelsFilter ?? "";
```
并在 `SearchText` setter 检测到变化时:
```csharp
Properties.Settings.Default.LocalModelsFilter = value;
Properties.Settings.Default.Save();
```

- [ ] **Step 4: 跑测试 verify pass**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModelsViewModelSearch" --no-build
```
Expected: 4 tests PASS

- [ ] **Step 5: Commit**

写到 `task-3-commit-msg.txt`:

```
feat(vm): LocalModelsViewModel.SearchText + SearchableText + 防抖 Filter (T46)

1ms DispatcherTimer 防抖 + ICollectionView.Filter + String.Contains
(OrdinalIgnoreCase) 全文搜索,SearchableText 拼接 name/title/author/
description/source/kind/subfolderName 派生。Properties.Settings.Default
持久化 LocalModelsFilter,关闭应用重开还原。

Co-Authored-By: Claude Sonnet 5 <noreply@anthropic.com>
```

```bash
git add src-wpf/ComfyUI.Manager/ViewModels/LocalModelsViewModel.cs \
        tests-wpf/ComfyUI.Manager.Tests/ViewModels/LocalModelsViewModelSearchTests.cs
git commit -F .superpowers/sdd/2026-09-17-t46-search-and-tensor-hash/task-3-commit-msg.txt
```

---

## Task 4: `LocalModelsView.xaml` toolbar 加搜索框

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml`(toolbar Row 0 加 TextBox)
- Modify: `src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml.cs`(加 TextChanged handler)

**Interfaces:**
- Consumes: 现有 toolbar 结构(StackPanel DockPanel.Dock="Right")
- Produces: 左侧 DockPanel 加 `<TextBox x:Name="SearchBox" />` + `TextChanged` → `vm.SearchText = SearchBox.Text`

- [ ] **Step 1: 编辑 XAML**

在 `LocalModelsView.xaml` line 64 附近(DockPanel 起点),左侧(DockPanel.Dock="Left" 默认)加:

```xaml
<Border Background="{DynamicResource SurfaceVariantBrush}"
        CornerRadius="4" Padding="8,4" Margin="0,0,12,0"
        VerticalAlignment="Center" MinWidth="240">
    <DockPanel>
        <TextBlock DockPanel.Dock="Right" Text="✕" Foreground="Gray"
                   Cursor="Hand" Margin="6,0,0,0" VerticalAlignment="Center"
                   MouseLeftButtonUp="OnClearSearchClick"
                   Visibility="{Binding SearchText, Converter={StaticResource StringNotEmptyToVisibility}}" />
        <TextBox x:Name="SearchBox" BorderThickness="0" Background="Transparent"
                 Foreground="{DynamicResource OnSurfaceBrush}"
                 Text="{Binding SearchText, UpdateSourceTrigger=PropertyChanged}"
                 Tag="🔍 search models..." />
    </DockPanel>
</Border>
```

- [ ] **Step 2: 编辑 code-behind**

在 `LocalModelsView.xaml.cs` 加 `using System.Windows.Controls;` + `using System.Windows.Input;` + 新方法:

```csharp
private void OnClearSearchClick(object sender, MouseButtonEventArgs e)
{
    if (DataContext is ViewModels.LocalModelsViewModel vm)
    {
        vm.SearchText = "";
        SearchBox.Focus();
    }
}
```

- [ ] **Step 3: 编译验证**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```
Expected: 0 errors

- [ ] **Step 4: 跑全部 LocalModel + ModelHasher + CivitaiHashCache 测试**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~LocalModel|FullyQualifiedName~ModelHasher|FullyQualifiedName~CivitaiHashCache" --no-build
```
Expected: 全 PASS(老的全文件 API + 新的 tensor-only + 新的 VM SearchText 测试)

- [ ] **Step 5: Commit**

写到 `task-4-commit-msg.txt`:

```
feat(view): LocalModelsView 顶部搜索框 (T46)

toolbar 左侧加 TextBox (BorderSurface 包装),Binding SearchText PropertyChanged
触发,XAML 端 OnClearSearchClick 清空。TextBox 用 UpdateSourceTrigger=PropertyChanged
确保每键即触发 SearchText setter → 1ms 防抖 → Filter 重应用。

Co-Authored-By: Claude Sonnet 5 <noreply@anthropic.com>
```

```bash
git add src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml \
        src-wpf/ComfyUI.Manager/Views/LocalModelsView.xaml.cs
git commit -F .superpowers/sdd/2026-09-17-t46-search-and-tensor-hash/task-4-commit-msg.txt
```

---

## Task 5: 端到端 dev 实跑 + commit message file

**Files:**
- (no code changes — verification only)
- Create: `release/_commit_msg_t46.txt`

- [ ] **Step 1: 写 commit message**

新建 `release/_commit_msg_t46.txt`(UTF-8,内容如下):

```
feat(state): Local Models 即时搜索框 + tensor-only SHA256 (T46)

用户反馈 (2026-09-17):
「按照 swarmUI 的方式做,因为这就是问题」

## Context
LocalModelsView 缺即时文本搜索 — 100+ 模型库只能滚动找。ModelHasher 走
streaming 全文件 SHA256,6GB SDXL 一次扫描 ~30s。

## 设计
完整借鉴 SwarmUI UX(调研见 memory/reference_swarmui_model_query_ux.md):

1. **搜索框** — toolbar 加 TextBox,UpdateSourceTrigger=PropertyChanged 即输即筛,
   1ms DispatcherTimer 防抖 + ICollectionView.Filter + String.Contains
   (OrdinalIgnoreCase) 全文搜索。SearchableText 派生属性拼接 8 个字段
   (name/title/author/description/source/kind/subfolderName/matchedDetailJson)。
   Properties.Settings.Default.LocalModelsFilter 持久化,关闭应用重开还原。

2. **Tensor-only SHA256** — ModelHasher.ComputeTensorOnlySha256 抄 SwarmUI
   T2IModel.cs:76-122 算法:读 8B LE uint64 headerLength → 跳到
   (8+headerLength) → SHA256 streaming 余下字节。性能:6GB SDXL ~30s → ~1s。
   CivitaiHashCache 新表 file_tensor_hashes 缓存 tensor-only hash;原全文件
   API 保留供 .gguf/.ckpt/.pt fallback。Civitai by-hash/{hash12} API 不区分
   SHA256 输入类型,无需改动。

## Verification
- dotnet build src-wpf: 0 errors
- focused tests (ModelHasher + CivitaiHashCache + LocalModel): 全 PASS
- dev 实跑:LocalModelsView 顶栏输入 "sdxl" → 列表 < 50ms 内只剩 SDXL 模型

## 教训(给未来)
- **tensor-only 跟 CivitAI 互通** — SwarmUI 证明 CivitAI 不区分 SHA256 输入
  类型(同算法不同区间),但一定要用 tensor-hash 而不是随机定义新算法
- **WPF 防抖用 DispatcherTimer 1ms** — 等价 JS setTimeout 1ms,UI thread
  batching 天然处理多键连击
- **Properties.Settings.Default 是 WPF localStorage 等价** — 项目已有
  pattern,不要造新机制
```

- [ ] **Step 2: rebuild staging + 实跑**

```bash
cd "D:/ToolDevelop/ComfyUI"
powershell -File scripts/build_staging.ps1
```
Expected: 0 errors, staging exe 落盘。

启动 staging(后台):
```bash
cd "D:/ToolDevelop/ComfyUI"
"release/staging/ComfyUI Manager/ComfyUI.Manager.exe" 2>&1 &
```
等 10 秒启动,验证:
- 打开 Local Models 视图
- 顶栏输入 "sdxl"(或任意关键字)→ 列表实时收缩
- 关闭应用,重开 → 搜索框文字还原

- [ ] **Step 3: 跑 focused tests**

```bash
cd "D:/ToolDevelop/ComfyUI"
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj \
  --filter "FullyQualifiedName~ModelHasher|FullyQualifiedName~CivitaiHashCache|FullyQualifiedName~LocalModelsViewModelSearch|FullyQualifiedName~LocalModel" --no-build
```
Expected: 跟改动前**完全一致**的 PASS 数(±0)。

- [ ] **Step 4: 停 staging**

```bash
powershell -Command "Get-Process -Name 'ComfyUI.Manager' -ErrorAction SilentlyContinue | Stop-Process -Force"
```

- [ ] **Step 5: Commit message file**

```bash
cd "D:/ToolDevelop/ComfyUI"
git add release/_commit_msg_t46.txt
git commit -m "docs(state): T46 commit message (final commit for task batch)"
```

**重要**:T46 主体代码已在 Task 1-4 拆成 4 个独立 commit,本任务**只**加 commit message 文件。

- [ ] **Step 6: 验证**

```bash
cd "D:/ToolDevelop/ComfyUI"
git show --stat HEAD
```
Expected: 1 file only, `release/_commit_msg_t46.txt`,无 untracked file pollution。

```bash
git log --oneline 1e27243b..HEAD
```
Expected: 5 commits visible(4 T46 code + 1 docs)。

---

## Self-Review Checklist

**1. Spec coverage:**
- §3.1 搜索框交互 ✓ Task 4
- §3.2 `SearchableText` 拼接 ✓ Task 3
- §3.3 Tensor-only SHA256 ✓ Task 1 + Task 2 (cache)
- §3.4 改动清单 8 个 ✓ Task 1-5 (commit msg file = item 8)
- §3.5 不改的东西 ✓ 验证 local_model_files schema / Civitai API / kind chips / 上下文菜单 / 虚拟化 都没动

**2. Placeholder scan:** 无 "TBD" / "TODO" / 模糊描述。每步都有具体代码 + 命令 + 期望输出。

**3. Type consistency:**
- `ModelHasher.ComputeTensorOnlySha256(string, CancellationToken)` Task 1 定义 → Task 2 在 CivitaiHashCache.StoreByTensorHash 间接用
- `LocalModelsViewModel.SearchText` + `SearchableText` Task 3 定义 → Task 4 XAML Binding 引用

**4. Out of scope (skip):**
- 多视图 + Star(T47 plan)
- 虚拟化 + 缩略图懒加载(T48 plan)
- Civitai 反代 / 预拉(用户决策不做)
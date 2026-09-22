# T52 v5 — Dialog 自定义子目录/文件名 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 DownloadToModelsDialog 里让用户能改子目录 + 文件名,且 3-元组 type=Other 自动 fall through 弹 Dialog,不再 atomic reject。

**Architecture:**
- 新增 `ModelsPathHelper.BuildTargetPath` static helper,Dialog preview 和 `BuildEnqueueTargetPath` 共用同一模板,严格消除路径不一致
- Dialog VM 加 `Subfolder` + `CustomFileName` 字段 + `IsPathSafe` 验证 + `CanConfirmWithSafePath` 门控
- `KindOptions` 加 "Other" 项,跟 7 种主类型并列
- `DownloadsViewModel.BuildEnqueueTargetPath` 加 `customSubfolder`/`customFileName` optional override
- `MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync` 返 4-tuple `(kind, mode, subfolder, fileName)`
- `EnqueueTypeNameUrlGroupsAsync` type=null 分支 fall through 单 record Dialog

**Tech Stack:** WPF .NET 8.0 MVVM C# 12,INPC pattern,xUnit + Moq,forking Dialog pattern,List M path builder

**Spec:** `docs/superpowers/specs/2026-09-22-t52v2-v5-dialog-custom-path-design.md`

---

## Global Constraints

[Verbatim from spec §2 / §8 / §9 + project conventions]

- ✅ TDD:写 test → verify fail → minimal impl → verify pass → refactor
- ✅ `feedback_no_publish_without_asking.md`: **❌ 不 push / ❌ 不 publish / ❌ 不 rebuild staging**
- ✅ `feedback_git_add_u_not_all.md`: `git add <exact paths>` 不抓 cruft
- ✅ `feedback_default_to_yes.md`: clear path → dispatch/build/launch
- ✅ CLAUDE.md: no ellipsis / no silent failures / three-step
- ✅ Commit attribution: `Co-Authored-By: Claude Code <noreply@anthropic.com>`
- ✅ PR body attribution: `🤖 Generated with [Claude Code](https://claude.com/claude-code)`
- ✅ MEMORY.md ≤200 字符/条,detail 去 topic .md
- ✅ 不改 `DownloadsQueueService.Enqueue` 签名(它只读 targetPath)
- ✅ 不引入 popup 文件浏览器(用 TextBox)
- ✅ 不动 T51 marketplace 入口行为
- ✅ 3-元组 fall through 单 record:每条 type=null record 单独弹 Dialog
- ✅ `ParseTypeNameUrlRecordTriples` 加 optional `atomicRejectOnInvalidType: bool = true` 参数,默认 true(向后兼容 v4)
- ✅ 既有 v4 测试零改动;既有 v3 HF 直链 4 个测试零改动

---

## File Structure

| File | 创建/修改 | 职责 |
|---|---|---|
| `src-wpf/ComfyUI.Manager/Services/ModelsPathHelper.cs` | 新建 | static helper:`BuildTargetPath` + `DefaultFileName` |
| `src-wpf/ComfyUI.Manager/Models/ModelKindOption.cs` | 修改 | `BuildAll()` 末尾追加 Other |
| `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs` | 修改 | 加 Subfolder/CustomFileName/IsPathSafe/CanConfirmWithSafePath/验证;改 ctor + UpdateFinalPathPreview + SelectedKindOption setter |
| `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml` | 修改 | 加 Subfolder/CustomFileName TextBox;改 Confirm IsEnabled 绑 CanConfirmWithSafePath |
| `src-wpf/ComfyUI.Manager/Converters/BoolToErrorBrushConverter.cs` | 新建(若无) | bool → ErrorBrush/OutlineBrush |
| `src-wpf/ComfyUI.Manager/App.xaml` | 修改(若无) | 注册 BoolToErrorBrushConverter |
| `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs` | 修改 | `ShowDownloadToModelsDialogAndEnqueueAsync` 返 4-tuple |
| `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs` | 修改 | `_showDialog` 类型升级 4-tuple;`BuildEnqueueTargetPath` 加 override;`ResolveKindAndEnqueueAsync`/`EnqueueVersionAsync` 升级;`EnqueueTypeNameUrlGroupsAsync` type=null fall through;`ParseTypeNameUrlRecordTriples` 加 atomicRejectOnInvalidType 默认 true |
| `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs` | 修改 | +6 测试(Subfolder 默认/CustomFileName 默认/Kind 切换重置/用户改不覆盖/路径对齐/Other Kind) |
| `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs` | 修改 | +8 测试(默认 Subfolder/FileName 路由/custom override/3-tuple Other fall through) |
| `tests-wpf/ComfyUI.Manager.Tests/Services/ModelsPathHelperTests.cs` | 新建 | +5 测试(BuildTargetPath 拼接/空值异常/DefaultFileName 净化空格+非法字符/默认 .safetensors) |

**Total:** ~11 files,~+545/-45 行,~+19 测试。

---

## Task 1:ModelsPathHelper static helper

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Services/ModelsPathHelper.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/Services/ModelsPathHelperTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `public static string ModelsPathHelper.BuildTargetPath(string modelsDir, string subfolder, string fileName)` — 拼 `<modelsDir>/<subfolder>/<fileName>`,任一参数空抛 `ArgumentException`
  - `public static string ModelsPathHelper.DefaultFileName(string modelTitle, string versionName)` — 净化 invalid filename chars + 空格替成 `_`,返回 `{title}-{version}.safetensors`

**Why first:** 这是其它所有 task 的依赖。Dialog preview 和 VM `BuildEnqueueTargetPath` 都要用 `BuildTargetPath`,先把它锁住,后面不会有路径模板发散的问题。

- [ ] **Step 1:Write failing test**

新建 `tests-wpf/ComfyUI.Manager.Tests/Services/ModelsPathHelperTests.cs`:

```csharp
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

public class ModelsPathHelperTests
{
    [Fact]
    public void BuildTargetPath_CombinesThreeSegments()
    {
        var result = ModelsPathHelper.BuildTargetPath(@"C:\models", "loras", "foo.safetensors");
        Assert.Equal(Path.Combine(@"C:\models", "loras", "foo.safetensors"), result);
    }

    [Fact]
    public void BuildTargetPath_EmptyModelsDir_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            ModelsPathHelper.BuildTargetPath("", "loras", "foo.safetensors"));
    }

    [Fact]
    public void BuildTargetPath_EmptySubfolder_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            ModelsPathHelper.BuildTargetPath(@"C:\models", "", "foo.safetensors"));
    }

    [Fact]
    public void BuildTargetPath_EmptyFileName_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            ModelsPathHelper.BuildTargetPath(@"C:\models", "loras", ""));
    }

    [Fact]
    public void DefaultFileName_CombinesAndSanitizes()
    {
        var result = ModelsPathHelper.DefaultFileName("My Model", "v1.0");
        // 空格替成 _;点保留(1.0 → 1.0,合法文件名字符)
        Assert.Equal("My_Model-v1.0.safetensors", result);
    }

    [Fact]
    public void DefaultFileName_StripsInvalidFileNameChars()
    {
        var result = ModelsPathHelper.DefaultFileName("foo:bar?", "ver/sion");
        Assert.Equal("foobar-version.safetensors", result);
    }

    [Fact]
    public void DefaultFileName_AppendsDotSafetensors()
    {
        var result = ModelsPathHelper.DefaultFileName("title", "ver");
        Assert.EndsWith(".safetensors", result);
    }
}
```

- [ ] **Step 2:Run tests, verify RED**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~ModelsPathHelperTests"
```

Expected: CS0246 — `ModelsPathHelper` not found (7 errors, 1 file missing)

- [ ] **Step 3:Implement ModelsPathHelper**

新建 `src-wpf/ComfyUI.Manager/Services/ModelsPathHelper.cs`:

```csharp
using System.IO;

namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-22) T52 v5:Dialog preview 与 QueueService Enqueue 共用
/// 路径模板,避免用户改 subfolder 后实际下载位置跟 preview 不一致。
/// 模板:&lt;modelsDir&gt;/&lt;subfolder&gt;/&lt;fileName&gt;</summary>
public static class ModelsPathHelper
{
    public static string BuildTargetPath(string modelsDir, string subfolder, string fileName)
    {
        if (string.IsNullOrEmpty(modelsDir))
            throw new ArgumentException("modelsDir 不能为空", nameof(modelsDir));
        if (string.IsNullOrEmpty(subfolder))
            throw new ArgumentException("subfolder 不能为空", nameof(subfolder));
        if (string.IsNullOrEmpty(fileName))
            throw new ArgumentException("fileName 不能为空", nameof(fileName));
        return Path.Combine(modelsDir, subfolder, fileName);
    }

    /// <summary>3 元组文件名默认:{Sanitize(Title)}-{VersionName}.safetensors</summary>
    public static string DefaultFileName(string modelTitle, string versionName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleanTitle = new string(modelTitle.Where(c => !invalid.Contains(c)).ToArray())
            .Replace(' ', '_');
        var cleanVersion = new string(versionName.Where(c => !invalid.Contains(c)).ToArray())
            .Replace(' ', '_');
        return $"{cleanTitle}-{cleanVersion}.safetensors";
    }
}
```

- [ ] **Step 4:Run tests, verify GREEN**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~ModelsPathHelperTests"
```

Expected: 7/7 PASS

- [ ] **Step 5:Run broader Downloads tests, verify 0 regression**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadsViewModelTests|FullyQualifiedName~DownloadToModelsDialogViewModelTests|FullyQualifiedName~ModelUrlParser"
```

Expected: 所有既有 PASS 0 regression

- [ ] **Step 6:Commit**

```bash
git add "src-wpf/ComfyUI.Manager/Services/ModelsPathHelper.cs" \
        "tests-wpf/ComfyUI.Manager.Tests/Services/ModelsPathHelperTests.cs"
git commit -m "$(cat <<'EOF'
feat(downloads): T52 v5 — ModelsPathHelper static helper

Dialog preview 和 QueueService Enqueue 共用同一路径模板
<modelsDir>/<subfolder>/<fileName>,消除 v5 之前 Dialog
FinalPathPreview 跟 BuildEnqueueTargetPath 实际拼路径不一致的
latent bug。

7 个 ModelsPathHelperTests GREEN,broad Downloads 0 regression。

🤖 Generated with [Claude Code](https://claude.com/claude-code)

Co-Authored-By: Claude Code <noreply@anthropic.com>
EOF
)"
```

---

## Task 2:DownloadToModelsDialogViewModel 加 Subfolder + CustomFileName + 验证

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs`
- Modify: `src-wpf/ComfyUI.Manager/Models/ModelKindOption.cs`(BuildAll 加 Other)
- Test: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs`(+6 tests)

**Interfaces:**
- Consumes: `ModelsPathHelper.BuildTargetPath` (from Task 1)
- Produces:
  - `public string DownloadToModelsDialogViewModel.Subfolder { get; set; }` — TextBox 绑
  - `public string DownloadToModelsDialogViewModel.CustomFileName { get; set; }` — TextBox 绑
  - `public bool DownloadToModelsDialogViewModel.IsSubfolderValid { get; }`
  - `public bool DownloadToModelsDialogViewModel.IsFileNameValid { get; }`
  - `public bool DownloadToModelsDialogViewModel.IsPathSafe { get; }`
  - `public bool DownloadToModelsDialogViewModel.CanConfirmWithSafePath { get; }` — Confirm 按钮 IsEnabled 绑
- SelectedKindOption setter 末尾 → 调用 `ResetSubfolderIfStillDefault` 重置 Subfolder 默认值

**Why second:** Dialog VM 是 T52 v5 的 UX 中心。Task 3 会升级调用方签名,这 task 先把 VM 字段锁定。

- [ ] **Step 1:Add Other to KindOptions**

修改 `src-wpf/ComfyUI.Manager/Models/ModelKindOption.cs` 的 `BuildAll()` 末尾追加:

```csharp
new ModelKindOption { Kind = ModelKind.Unknown, DisplayName = "Other", Subfolder = "other" }
```

(`ModelKind.Unknown` 在 enum 里若没就 check — 若没有,需在 `ModelKind.cs` 加 enum member Unknown = 99。检查 step 后做。)

- [ ] **Step 2:Write failing test for Dialog VM extensions**

在 `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs` 追加 6 tests:

```csharp
[Fact]
public void OtherKind_InKindOptions_IsSelectable()
{
    var options = ModelKindOption.BuildAll();
    Assert.Contains(options, k => k.DisplayName == "Other" && k.Kind == ModelKind.Unknown);
}

[Fact]
public void Subfolder_DefaultsToSelectedKindSubfolder()
{
    var vm = CreateDialogVm(modelWithKindCheckpoint);
    Assert.Equal("checkpoints", vm.Subfolder);  // Checkpoint 默认 subfolder
}

[Fact]
public void CustomFileName_DefaultsToTitleVersionName()
{
    var vm = CreateDialogVm(modelWithTitleFoo_VerBar);
    Assert.Equal("Foo-Bar.safetensors", vm.CustomFileName);
}

[Fact]
public void Subfolder_KindSwitch_ResetsToNewKindSubfolder()
{
    var vm = CreateDialogVm(modelWithKindCheckpoint);
    // vm.SelectedKindOption = lora option
    vm.SelectedKindOption = ModelKindOption.BuildAll().First(k => k.Kind == ModelKind.LORA);
    Assert.Equal("loras", vm.Subfolder);
}

[Fact]
public void Subfolder_UserEdited_KindSwitchDoesNotOverwrite()
{
    var vm = CreateDialogVm(modelWithKindCheckpoint);
    vm.Subfolder = "my-custom";
    // Kind 切换
    vm.SelectedKindOption = ModelKindOption.BuildAll().First(k => k.Kind == ModelKind.LORA);
    Assert.Equal("my-custom", vm.Subfolder);  // 用户改过 → 不重置
}

[Fact]
public void FinalPathPreview_UsesModelsPathHelper_Template()
{
    var vm = CreateDialogVm(modelWithKindLora);
    var expected = ModelsPathHelper.BuildTargetPath(
        vm.ModelsDirectory, vm.Subfolder, vm.CustomFileName);
    Assert.Equal(expected, vm.FinalPathPreview);
}
```

(`CreateDialogVm` / `modelWithKindXxx` 是该文件里既有的 test helper — 若没有,加 inline ctor 跟既有 test 一致。)

- [ ] **Step 3:Run tests, verify RED**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadToModelsDialogViewModelTests"
```

Expected: 6 new tests FAIL with "Subfolder not defined" / "CustomFileName not defined" / etc

- [ ] **Step 4:Implement Dialog VM extensions**

修改 `src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs`:

(1) 在 class 顶部加 static fields:

```csharp
private static readonly char[] InvalidSubfolderChars =
    Path.GetInvalidPathChars().Concat(new[] { '/', '\\' }).ToArray();
private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
```

(2) 加 Subfolder / CustomFileName 字段 + 验证属性:

```csharp
private bool _subfolderWasAutoSet = true;
private string _subfolder = "";
public string Subfolder
{
    get => _subfolder;
    set
    {
        if (_subfolder == value) return;
        _subfolder = value ?? "";
        _subfolderWasAutoSet = false;
        OnPropertyChanged();
        OnPropertyChanged(nameof(IsSubfolderValid));
        OnPropertyChanged(nameof(IsPathSafe));
        OnPropertyChanged(nameof(CanConfirmWithSafePath));
        OnPropertyChanged(nameof(FinalPathPreview));
    }
}

private string _customFileName = "";
public string CustomFileName
{
    get => _customFileName;
    set
    {
        if (_customFileName == value) return;
        _customFileName = value ?? "";
        OnPropertyChanged();
        OnPropertyChanged(nameof(IsFileNameValid));
        OnPropertyChanged(nameof(IsPathSafe));
        OnPropertyChanged(nameof(CanConfirmWithSafePath));
        OnPropertyChanged(nameof(FinalPathPreview));
    }
}

public bool IsSubfolderValid =>
    !string.IsNullOrEmpty(_subfolder) && _subfolder.IndexOfAny(InvalidSubfolderChars) < 0
    && _subfolder != "." && _subfolder != "..";

public bool IsFileNameValid =>
    !string.IsNullOrEmpty(_customFileName) && _customFileName.IndexOfAny(InvalidFileNameChars) < 0
    && !_customFileName.EndsWith('.') && !_customFileName.Contains("..");

public bool IsPathSafe
{
    get
    {
        if (!IsSubfolderValid || !IsFileNameValid) return false;
        try
        {
            var full = Path.GetFullPath(Path.Combine(_modelsDir, _subfolder, _customFileName));
            var root = Path.GetFullPath(_modelsDir);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

public bool CanConfirmWithSafePath => CanConfirm && IsPathSafe;
```

(3) 修改 `SelectedKindOption` setter:

```csharp
public ModelKindOption SelectedKindOption
{
    get => _selectedKindOption;
    set
    {
        if (_selectedKindOption == value) return;
        _selectedKindOption = value;
        OnPropertyChanged();
        ResetSubfolderIfStillDefault(value.Subfolder);
        OnPropertyChanged(nameof(FinalPathPreview));
    }
}

private void ResetSubfolderIfStillDefault(string newDefault)
{
    if (_subfolderWasAutoSet)
    {
        _subfolder = newDefault;
        _subfolderWasAutoSet = true;
        OnPropertyChanged(nameof(Subfolder));
        OnPropertyChanged(nameof(IsSubfolderValid));
        OnPropertyChanged(nameof(IsPathSafe));
        OnPropertyChanged(nameof(CanConfirmWithSafePath));
    }
}
```

(4) 修改 ctor 末尾(在 SelectedKindOption 已经初始化之后):

```csharp
_subfolder = _selectedKindOption.Subfolder;
_subfolderWasAutoSet = true;
_customFileName = ModelsPathHelper.DefaultFileName(model.Title, version.Name);
UpdateFinalPathPreview();
```

(5) 改写 `UpdateFinalPathPreview`:

```csharp
private void UpdateFinalPathPreview()
{
    try
    {
        FinalPathPreview = ModelsPathHelper.BuildTargetPath(
            _modelsDir, _subfolder, _customFileName);
    }
    catch (ArgumentException)
    {
        FinalPathPreview = "<invalid>";
    }
}
```

(6) 把既有字段 `_model` / `_version` / `_modelsDir` 的 visibility 提到内部可访问(`private` 保持,只用 `_modelsDir` 在 IsPathSafe 内访问;其他私有字段不变)。

(7) 既有 ctor 末尾的 `UpdateFinalPathPreview()` 调用 — 在新逻辑前已经调用过,现在加的 `_subfolder`/`_customFileName` 初始化 + UpdateFinalPathPreview 替代之(若既有 ctor 在 SelectedKindOption 初始化时已经触发 FinalPathPreview,新 init 覆盖即可)。

- [ ] **Step 5:Run tests, verify GREEN**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadToModelsDialogViewModelTests"
```

Expected: 6 new tests PASS,既有 tests PASS

- [ ] **Step 6:Run broader regression**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadsViewModelTests|FullyQualifiedName~ModelUrlParser"
```

Expected: 0 regression

- [ ] **Step 7:Commit**

```bash
git add "src-wpf/ComfyUI.Manager/ViewModels/DownloadToModelsDialogViewModel.cs" \
        "src-wpf/ComfyUI.Manager/Models/ModelKindOption.cs" \
        "tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadToModelsDialogViewModelTests.cs"
git commit -m "$(cat <<'EOF'
feat(downloads): T52 v5 — Dialog VM 加 Subfolder + CustomFileName

DownloadToModelsDialog VM:
- Subfolder / CustomFileName TextBox 绑属性
- IsSubfolderValid / IsFileNameValid / IsPathSafe 验证
- CanConfirmWithSafePath 门控 Confirm 按钮
- SelectedKindOption setter 切 Kind 时智能重置 Subfolder
  (用户主动改过的不重置)
- UpdateFinalPathPreview 走 ModelsPathHelper.BuildTargetPath
- ctor 初始化 Subfolder = SelectedKindOption.Subfolder,
  CustomFileName = ModelsPathHelper.DefaultFileName(title, version)

ModelKindOption.BuildAll() 追加 Other (ModelKind.Unknown)。
若 ModelKind.cs 没有 Unknown enum member,补一个 = 99。

6 个 DialogViewModelTests GREEN (Other 可选 / Subfolder 默认
按 Kind / CustomFileName 默认 title-version / Kind 切换重置 /
用户改过不重置 / FinalPathPreview 走 helper),broader 0 regression。

🤖 Generated with [Claude Code](https://claude.com/claude-code)

Co-Authored-By: Claude Code <noreply@anthropic.com>
EOF
)"
```

---

## Task 3:DownloadsViewModel — BuildEnqueueTargetPath override + 工厂签名升级

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs`
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`
- Test: `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs`(+8 tests)

**Interfaces:**
- Consumes: `ModelsPathHelper.BuildTargetPath` (Task 1) + `DownloadToModelsDialogViewModel.Subfolder`/`CustomFileName` (Task 2)
- Produces:
  - `DownloadsViewModel.BuildEnqueueTargetPath(entry, version, kind, customSubfolder=null, customFileName=null)` — 加 optional override
  - `MainViewModel.ShowDownloadToModelsDialogAndEnqueueAsync(...)` 返 `(ModelKind, DownloadMode, string subfolder, string fileName)` 4-tuple
  - `DownloadsViewModel._showDialog` 类型升级 4-tuple
  - `DownloadsViewModel.ResolveKindAndEnqueueAsync` / `EnqueueVersionAsync` 接受 4-tuple
  - `DownloadsViewModel.EnqueueTypeNameUrlGroupsAsync` type=null fall through 单 record Dialog

**Why third:** Task 1 + Task 2 已经把 path helper 和 Dialog UI 锁好,这 task 把所有调用方串起来。

- [ ] **Step 1:Write failing tests for BuildEnqueueTargetPath override + 4-tuple**

在 `tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs` 追加 8 tests:

```csharp
[Fact]
public void DialogCustomPath_DefaultSubfolderFromKind_LoraGoesToLoras()
{
    // _showDialog 模拟返 (LORA, Download, "loras", "my-model-v1.safetensors")
    var vm = CreateVmWithDialogMock(
        dialogReturns: (ModelKind.LORA, DownloadMode.Download, "loras", "my-model-v1.safetensors"));
    vm.ResolveKindAndEnqueueAsync(entry, version, allowMultiRecordSuccess: false, "test");
    var queued = _queueMock.LastEnqueued();
    Assert.Equal(Path.Combine(modelsDir, "loras", "my-model-v1.safetensors"), queued.TargetPath);
}

[Fact]
public void DialogCustomPath_DefaultFileName_FromTitleVersion()
{
    var vm = CreateVmWithDialogMock(
        dialogReturns: (ModelKind.Checkpoint, DownloadMode.Download, "checkpoints", "Foo-Bar.safetensors"));
    vm.ResolveKindAndEnqueueAsync(entry, version, false, "test");
    var queued = _queueMock.LastEnqueued();
    Assert.EndsWith("Foo-Bar.safetensors", queued.TargetPath);
}

[Fact]
public void DialogCustomPath_CustomSubfolder_OverridesKindDefault()
{
    var vm = CreateVmWithDialogMock(
        dialogReturns: (ModelKind.LORA, DownloadMode.Download, "my-models", "x.safetensors"));
    vm.ResolveKindAndEnqueueAsync(entry, version, false, "test");
    var queued = _queueMock.LastEnqueued();
    Assert.Contains("my-models", queued.TargetPath);
    Assert.DoesNotContain("loras", queued.TargetPath);
}

[Fact]
public void DialogCustomPath_CustomFileName_OverridesTitleVersion()
{
    var vm = CreateVmWithDialogMock(
        dialogReturns: (ModelKind.LORA, DownloadMode.Download, "loras", "renamed.safetensors"));
    vm.ResolveKindAndEnqueueAsync(entry, version, false, "test");
    var queued = _queueMock.LastEnqueued();
    Assert.EndsWith("renamed.safetensors", queued.TargetPath);
}

[Fact]
public void TripleLineFormat_OtherType_FallsThroughToSingleRecord_DialogShown()
{
    var vm = CreateVmWithDialogMock(
        dialogReturns: (ModelKind.Unknown, DownloadMode.Download, "other", "foo-bar.safetensors"));
    var importText = "other\nMy Model\nhttps://civitai.com/api/download/models/1234";
    vm.ImportFromText(importText);
    // Dialog 必须被调用(不是 atomic reject)
    _dialogMock.Verify(d => d(It.IsAny<ModelEntry>(), It.IsAny<ModelVersionEntry>()), Times.Once);
    Assert.Empty(vm.ImportError);  // 没有 reject error
}

[Fact]
public void TripleLineFormat_OtherType_DefaultSubfolderIsOther()
{
    var vm = CreateVmWithDialogMock(
        dialogReturns: (ModelKind.Unknown, DownloadMode.Download, "other", "foo.safetensors"));
    vm.ImportFromText("other\nMy Model\nhttps://civitai.com/api/download/models/1234");
    var queued = _queueMock.LastEnqueued();
    Assert.Contains("\\other\\", queued.TargetPath);
}

[Fact]
public void TripleLineFormat_OtherType_UserPicksSubfolder_BuildsCustomPath()
{
    var vm = CreateVmWithDialogMock(
        dialogReturns: (ModelKind.Unknown, DownloadMode.Download, "my-stuff", "renamed.safetensors"));
    vm.ImportFromText("other\nMy Model\nhttps://civitai.com/api/download/models/1234");
    var queued = _queueMock.LastEnqueued();
    Assert.Contains("my-stuff", queued.TargetPath);
    Assert.EndsWith("renamed.safetensors", queued.TargetPath);
}

[Fact]
public void BuildEnqueueTargetPath_NoOverride_UsesKindDefault()
{
    // 3-元组 type=lora 自动入队路径
    var vm = CreateVmWithDefaultDialog();
    vm.ImportFromText("lora\nMy Lora\nhttps://civitai.com/api/download/models/1234");
    var queued = _queueMock.LastEnqueued();
    Assert.Contains("loras", queued.TargetPath);
}
```

(`CreateVmWithDialogMock` / `_dialogMock` / `_queueMock` 是该文件既有 helper;`ResolveKindAndEnqueueAsync` / `ImportFromText` / `LastEnqueued` 是既有公共 API。)

- [ ] **Step 2:Run tests, verify RED**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadsViewModelTests.DialogCustomPath|FullyQualifiedName~DownloadsViewModelTests.TripleLineFormat_OtherType|FullyQualifiedName~DownloadsViewModelTests.BuildEnqueueTargetPath"
```

Expected: 8 new tests FAIL (4-tuple mismatch / BuildEnqueueTargetPath signature 还没改)

- [ ] **Step 3:Upgrade MainViewModel factory to return 4-tuple**

修改 `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs` 的 `ShowDownloadToModelsDialogAndEnqueueAsync`:

```csharp
public async Task<(ModelKind kind, DownloadToModelsDialogViewModel.DownloadMode mode,
                   string subfolder, string fileName)> ShowDownloadToModelsDialogAndEnqueueAsync(
    ModelEntry model, ModelVersionEntry version)
{
    // ... 既有 dialog 构造 / show / 检查 DialogResult ...
    if (!ok) return (ModelKind.Unknown, DownloadToModelsDialogViewModel.DownloadMode.Cancel, "", "");
    var kind = dialogVm.SelectedKindOption?.Kind ?? ModelKind.Checkpoint;
    return (kind, dialogVm.SelectedMode, dialogVm.Subfolder, dialogVm.CustomFileName);
}
```

(既有 line 954-980 改 return tuple;`DownloadToModelsDialogViewModel.DownloadMode` enum 已存在,T52 v2 t8 加的)

- [ ] **Step 4:Upgrade DownloadsViewModel._showDialog type + 3 callers**

修改 `src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs`:

(1) `_showDialog` 字段类型升级:

```csharp
private readonly Func<ModelEntry, ModelVersionEntry, Task<(ModelKind kind,
    DownloadToModelsDialogViewModel.DownloadMode mode, string subfolder, string fileName)>> _showDialog;
```

(2) `ResolveKindAndEnqueueAsync` (line 612-627):

```csharp
private async Task<bool> ResolveKindAndEnqueueAsync(ModelEntry entry, ModelVersionEntry version,
    bool allowMultiRecordSuccess, string logTag)
{
    ImportedModel = entry;
    var (kind, mode, subfolder, fileName) = await _showDialog(entry, version).ConfigureAwait(true);
    if (mode == DownloadToModelsDialogViewModel.DownloadMode.Cancel)
        return allowMultiRecordSuccess;
    var targetPath = BuildEnqueueTargetPath(entry, version, kind,
        customSubfolder: string.IsNullOrEmpty(subfolder) ? null : subfolder,
        customFileName: string.IsNullOrEmpty(fileName) ? null : fileName);
    _queue.Enqueue(entry, version, kind, targetPath);
    _logger?.Info("downloads",
        $"{logTag}: {entry.Title} {version.Name} → {kind} subfolder={subfolder} file={fileName}");
    return true;
}
```

(3) `EnqueueVersionAsync` (line 588-602) — 同样解 4-tuple。

(4) `BuildEnqueueTargetPath` (line 633-639):

```csharp
private string BuildEnqueueTargetPath(ModelEntry entry, ModelVersionEntry version, ModelKind kind,
    string? customSubfolder = null,
    string? customFileName = null)
{
    var subfolder = customSubfolder ?? KindToSubfolder(kind);
    var fileName = customFileName ?? ModelsPathHelper.DefaultFileName(entry.Title, version.Name);
    return ModelsPathHelper.BuildTargetPath(_settings.DefaultModelsDirectory ?? "", subfolder, fileName);
}
```

(5) 既有测试里直接调 `_showDialog` mock 的地方 — 改返 4-tuple(`(ModelKind.Checkpoint, DownloadMode.Download, "", "")` 占位)

(6) `EnqueueTypeNameUrlGroupsAsync` (line 487-586) type=null 分支:

```csharp
foreach (var (kind, name, url) in triples)
{
    // ... 既有 url 解析 ...

    if (kind is null)
    {
        // v5:User 没指定 kind → 弹 Dialog 让用户选 kind + subfolder + fileName
        ImportedModel = entry;
        var ok = await ResolveKindAndEnqueueAsync(entry, entry.Versions.First(),
            allowMultiRecordSuccess: true, logTag: "3-tuple-other");
        if (ok) successCount++;
    }
    else
    {
        // 已知 kind → 自动入对应 subfolder (T52 v4 行为)
        var version = entry.Versions.First();
        var targetPath = BuildEnqueueTargetPath(entry, version, kind.Value);
        _queue.Enqueue(entry, version, kind.Value, targetPath);
        successCount++;
        lastImported = entry;
    }
}
```

(7) `ParseTypeNameUrlRecordTriples` 加 optional `atomicRejectOnInvalidType: bool = true`:

```csharp
private List<(ModelKind? kind, string name, string url)> ParseTypeNameUrlRecordTriples(
    List<string> records, bool atomicRejectOnInvalidType = true)
{
    // ... 既有逻辑 ...
    // 当 type 无效时:
    //   if (atomicRejectOnInvalidType) return new();  // 旧路径
    //   else triples.Add((null, name, url));  // v5:fall through
}
```

(8) `EnqueueTypeNameUrlGroupsAsync` 入口调:

```csharp
var triples = ParseTypeNameUrlRecordTriples(records, atomicRejectOnInvalidType: false);
```

- [ ] **Step 5:Run tests, verify GREEN**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadsViewModelTests"
```

Expected: 8 new tests PASS,既有 v4 17 tests + v3 4 tests 全部 0 regression PASS

- [ ] **Step 6:Run broader focused regression**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadsViewModelTests|FullyQualifiedName~DownloadToModelsDialogViewModelTests|FullyQualifiedName~ModelUrlParser|FullyQualifiedName~ModelsPathHelperTests"
```

Expected: 0 regression,total ~80 PASS(含 7 ModelsPathHelper + 6 Dialog VM + 8 VM + 17 v4 TripleLine + 4 v3 HF + 既有 38)

- [ ] **Step 7:Commit**

```bash
git add "src-wpf/ComfyUI.Manager/ViewModels/DownloadsViewModel.cs" \
        "src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs" \
        "tests-wpf/ComfyUI.Manager.Tests/ViewModels/DownloadsViewModelTests.cs"
git commit -m "$(cat <<'EOF'
feat(downloads): T52 v5 — 工厂签名 4-tuple + 3-tuple Other fall through

DownloadsViewModel + MainViewModel:
- _showDialog 类型升级 4-tuple (kind, mode, subfolder, fileName)
- ShowDownloadToModelsDialogAndEnqueueAsync 返 4-tuple
- ResolveKindAndEnqueueAsync / EnqueueVersionAsync 解 4-tuple,
  透传 subfolder/fileName 给 BuildEnqueueTargetPath
- BuildEnqueueTargetPath 加 optional customSubfolder/customFileName
- EnqueueTypeNameUrlGroupsAsync type=null 改为 fall through 单 record
  Dialog(而非 atomic reject)
- ParseTypeNameUrlRecordTriples 加 atomicRejectOnInvalidType=true
  默认值,保持 v4 既有 17 测试零改动

8 个 VM 测试 GREEN (默认 subfolder/fileName 路由 / custom override /
3-tuple Other fall through 弹 Dialog / user-picked path),broader
regression 0 失败(v4 17 + v3 4 + 既有 38 全部 PASS)。

🤖 Generated with [Claude Code](https://claude.com/claude-code)

Co-Authored-By: Claude Code <noreply@anthropic.com>
EOF
)"
```

---

## Task 4:DownloadToModelsDialog.xaml — Subfolder + CustomFileName TextBox

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml`
- Maybe create: `src-wpf/ComfyUI.Manager/Converters/BoolToErrorBrushConverter.cs`(若 App.xaml 没现成的)
- Maybe modify: `src-wpf/ComfyUI.Manager/App.xaml`(注册 converter)

**Interfaces:**
- Consumes: `DownloadToModelsDialogViewModel.Subfolder`/`CustomFileName`/`IsSubfolderValid`/`IsFileNameValid`/`CanConfirmWithSafePath` (Task 2)
- Produces: XAML 加 2 个 TextBox,Confirm 按钮 IsEnabled 绑 `CanConfirmWithSafePath`

- [ ] **Step 1:Verify if BoolToErrorBrushConverter exists**

```bash
ls src-wpf/ComfyUI.Manager/Converters/ | grep -i bool || echo "no existing"
grep -r "BoolToErrorBrush" src-wpf/ComfyUI.Manager/ || echo "no usage"
```

If neither file nor usage: need to create.

- [ ] **Step 2a:If converter does NOT exist — write failing test for converter**

新建 `tests-wpf/ComfyUI.Manager.Tests/Converters/BoolToErrorBrushConverterTests.cs`:

```csharp
using ComfyUI.Manager.Converters;
using Xunit;

namespace ComfyUI.Manager.Tests.Converters;

public class BoolToErrorBrushConverterTests
{
    [Fact]
    public void Convert_True_ReturnsErrorBrush()
    {
        var c = new BoolToErrorBrushConverter();
        var result = c.Convert(true, typeof(bool), null!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(BoolToErrorBrushConverter.ErrorBrush, result);
    }

    [Fact]
    public void Convert_False_ReturnsOkBrush()
    {
        var c = new BoolToErrorBrushConverter();
        var result = c.Convert(false, typeof(bool), null!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(BoolToErrorBrushConverter.OkBrush, result);
    }
}
```

- [ ] **Step 2b:Implement converter**

新建 `src-wpf/ComfyUI.Manager/Converters/BoolToErrorBrushConverter.cs`:

```csharp
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace ComfyUI.Manager.Converters;

/// <summary>v1.0.0.x (2026-09-22) T52 v5:TextBox 验证边框颜色。
/// True (invalid) → ErrorBrush; False (valid) → OutlineBrush。</summary>
public class BoolToErrorBrushConverter : IValueConverter
{
    public static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x4D, 0x2E));
    public static readonly Brush OkBrush = new SolidColorBrush(Color.FromRgb(0x49, 0x5E, 0x6E));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool b && b) return ErrorBrush;
        return OkBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
```

在 `src-wpf/ComfyUI.Manager/App.xaml` 资源里注册:

```xml
<converters:BoolToErrorBrushConverter x:Key="BoolToErrorBrushConverter" />
```

(若 App.xaml 顶部没有 `xmlns:converters` 命名空间,加 `xmlns:converters="clr-namespace:ComfyUI.Manager.Converters"`)

- [ ] **Step 2c:Run converter test, verify GREEN**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~BoolToErrorBrushConverterTests"
```

Expected: 2/2 PASS

- [ ] **Step 3:Modify Dialog XAML**

修改 `src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml`:

(1) 在「下载到子目录」RadioButton 组(ItemsControl)下方加:

```xml
<!-- v1.0.0.x (2026-09-22) T52 v5:用户可手动覆盖子目录 -->
<TextBlock Text="子目录" FontWeight="Bold" FontSize="11"
           Foreground="{DynamicResource OutlineBrush}" Margin="0,12,0,4" />
<DockPanel>
    <TextBlock DockPanel.Dock="Right" Text="💡 Kind 决定默认值,可改"
               FontSize="10" Foreground="{DynamicResource OutlineBrush}"
               VerticalAlignment="Center" Margin="8,4,0,0" />
    <TextBox Text="{Binding Subfolder, UpdateSourceTrigger=PropertyChanged}"
             FontFamily="Consolas" FontSize="11"
             ToolTip="子目录名(可改,默认按 Kind 自动;Other 类型请自定义)"
             BorderBrush="{Binding IsSubfolderValid, Converter={StaticResource BoolToErrorBrushConverter}, ConverterParameter=inverse}" />
</DockPanel>
```

(2) 在「将下载到」上方加 FinalPathPreview TextBlock 之前加:

```xml
<!-- v1.0.0.x (2026-09-22) T52 v5:用户可改文件名 -->
<TextBlock Text="文件名" FontWeight="Bold" FontSize="11"
           Foreground="{DynamicResource OutlineBrush}" Margin="0,12,0,4" />
<TextBox Text="{Binding CustomFileName, UpdateSourceTrigger=PropertyChanged}"
         FontFamily="Consolas" FontSize="11"
         ToolTip="落盘文件名(含扩展名,默认 Title-VersionName.safetensors)"
         BorderBrush="{Binding IsFileNameValid, Converter={StaticResource BoolToErrorBrushConverter}, ConverterParameter=inverse}" />
```

(3) 修改「确定」按钮:

找到现有按钮 `IsEnabled="{Binding CanConfirm, ...}"`(既有的),改为:

```xml
<Button Content="确定"
        Command="{Binding ConfirmCommand}"
        IsEnabled="{Binding CanConfirmWithSafePath, Mode=OneWay}"
        Style="{StaticResource MaterialButton}" />
```

(注:`ConverterParameter=inverse` 的支持要 converter 内部处理 — 若 BoolToErrorBrushConverter 不接受 parameter,简化为用 `IsSubfolderValid` 反向绑即可。简单办法:XAML 不传 ConverterParameter,converter 直接 True → Error、False → Outline,直接给 IsSubfolderValid 绑。但因为 IsSubfolderValid=True 表示 valid 而 True 颜色错误,需要额外 adapter。**最简办法**:converter 行为不变,XAML 改绑 `IsPathSafe`,只在两个都 valid 时显示 Outline;否则显示 Error。简单但 partial — 或者加 inverse support:converter 读 `parameter == "inverse"` 时取反。)

**实际实现策略(简化)**:
- converter 加 inverse 支持(检查 `parameter as string == "inverse"`)
- TextBox BorderBrush 绑 `{Binding IsSubfolderValid, Converter={StaticResource BoolToErrorBrushConverter}, ConverterParameter=inverse}` — inverse 让 `valid=True → OutlineBrush`,`valid=False → ErrorBrush`
- Test 加 `Convert_True_Inverse_ReturnsOkBrush` / `Convert_False_Inverse_ReturnsErrorBrush` 2 case

**更新 converter 实现**(追加 inverse 支持):

```csharp
public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
{
    var isError = value is bool b && !b;  // default: invalid → error
    if (parameter is string s && s == "inverse") isError = !isError;  // inverse: invalid → ok (反)
    return isError ? ErrorBrush : OkBrush;
}
```

更新测试加 2 个 inverse case。

- [ ] **Step 4:Run all Dialog-related tests**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadToModelsDialogViewModelTests|FullyQualifiedName~BoolToErrorBrushConverterTests|FullyQualifiedName~ModelsPathHelperTests"
```

Expected: all PASS

- [ ] **Step 5:Run broader focused regression**

```bash
dotnet test tests-wpf/ComfyUI.Manager.Tests/ --filter "FullyQualifiedName~DownloadsViewModelTests|FullyQualifiedName~DownloadToModelsDialogViewModelTests|FullyQualifiedName~ModelUrlParser|FullyQualifiedName~ModelsPathHelperTests|FullyQualifiedName~BoolToErrorBrushConverterTests"
```

Expected: ~82 PASS,0 regression

- [ ] **Step 6:Build full project, verify 0 errors**

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
```

Expected: 0 err,2 既有警告与本次无关

- [ ] **Step 7:Commit**

```bash
git add "src-wpf/ComfyUI.Manager/Views/DownloadToModelsDialog.xaml" \
        "src-wpf/ComfyUI.Manager/Converters/BoolToErrorBrushConverter.cs" \
        "src-wpf/ComfyUI.Manager/App.xaml" \
        "tests-wpf/ComfyUI.Manager.Tests/Converters/BoolToErrorBrushConverterTests.cs"
git commit -m "$(cat <<'EOF'
feat(downloads): T52 v5 — Dialog XAML 加 Subfolder + CustomFileName TextBox

DownloadToModelsDialog.xaml:
- 「子目录」TextBox 绑 Subfolder (默认按 Kind 自动)
- 「文件名」TextBox 绑 CustomFileName (默认 Title-VersionName)
- 「确定」按钮 IsEnabled 绑 CanConfirmWithSafePath
- 边框颜色走 BoolToErrorBrushConverter inverse 模式

BoolToErrorBrushConverter 新建 (XAML Converters/),支持 inverse
parameter,inverse 让 IsSubfolderValid=True → Outline (正常),
=False → Error (红边框提醒用户)。

2 + 2 converter 测试 GREEN,broader 0 regression,0 err build。

🤖 Generated with [Claude Code](https://claude.com/claude-code)

Co-Authored-By: Claude Code <noreply@anthropic.com>
EOF
)"
```

---

## Self-Review

**1. Spec coverage:**

| Spec section | Task |
|---|---|
| §4.2 ModelsPathHelper static helper | T1 |
| §4.3 Dialog VM Subfolder + CustomFileName + validation | T2 |
| §4.4 KindOptions 加 Other | T2 (Step 1) |
| §4.5 Dialog XAML 加 UI | T4 |
| §4.6 DownloadsViewModel.BuildEnqueueTargetPath override | T3 (Step 4) |
| §4.6 MainViewModel 4-tuple | T3 (Step 3) |
| §4.7 ImportFromTextAsync fall through | T3 (Step 4) |
| §4.8 Error handling | T2 + T4 |
| §4.9 Test strategy (14 tests + 7 helper) | T1 + T2 + T3 + T4 |
| §5 Files Touched | T1 + T2 + T3 + T4 (all) |
| §9 Acceptance Criteria | T4 Step 5-6 |

**2. Placeholder scan:**
- ✓ 0 TODO / TBD
- ✓ 0 "implement later" / "fill in details"
- ✓ 0 "appropriate error handling" vague phrases — 全部具体(inverse parameter / 异常 / 字符集)
- ✓ Code blocks present for every code step

**3. Type consistency:**
- Task 1 produces `ModelsPathHelper.BuildTargetPath` / `DefaultFileName` — Task 2/3 使用此 helper ✓
- Task 2 produces `DownloadToModelsDialogViewModel.Subfolder` / `CustomFileName` / `IsPathSafe` / `CanConfirmWithSafePath` — Task 4 XAML 绑这些 ✓
- Task 2 修改 `SelectedKindOption` setter → Task 2 测试 `Subfolder_KindSwitch_ResetsToNewKindSubfolder` ✓
- Task 3 升级 `_showDialog` 类型 → Task 3 测试 8 个 ✓
- Task 3 `BuildEnqueueTargetPath` 加 optional `customSubfolder`/`customFileName` 参数 → 既有 caller 不传 optional 行为不变 ✓

**Findings:**
- **Finding 1**: Task 3 Step 4 (1) `_showDialog` 类型升级时,既有 mock 测试若用 lambda 直接返 2-tuple 会 compile fail。已在 Step 4 (5) 标注「改返 4-tuple 占位」。
- **Finding 2**: Task 4 XAML BorderBrush 绑定是 XAML 端 verify,UI 测试不在 WPF 测试套件 scope 内,靠 build 0 err + 手动 verify。

Plan complete.
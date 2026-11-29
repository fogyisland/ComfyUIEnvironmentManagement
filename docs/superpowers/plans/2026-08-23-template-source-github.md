# TemplateSource GitHub + Local-directory support — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development.

**Goal:** Add support for two template source kinds in the "添加模板" dialog: GitHub repository (clone on add + per-card update button) and local directory (no update button). v1.0.0 multi-template (T1-T12) shipped with single LocalSourceDir string field; this plan extends it to support both source types.

**Architecture:** New `TemplateSourceKind { Local, GitHub }` enum on TemplateConfig. New `GitHubRepoUrl` field. EditTemplateDialog gains SourceKind ComboBox with conditional UI (Local shows LocalSourceDir+Browse; GitHub shows GitHubRepoUrl+auto-derived LocalSourceDir readonly). TemplateSourceUpdater gains `CloneAsync(repoUrl, targetDir)` for add-time clone + reuses existing `UpdateAsync` for per-card update. TemplateManagementView's per-card "更新源码" button Visibility binds to SourceKind=GitHub (hidden for Local, not disabled).

**Tech Stack:** WPF .NET 8 / C# 12 / xUnit. Existing JsonOptions (JsonStringEnumConverter + snake_case [JsonPropertyName]). Existing TemplateSourceUpdater GitRunner. Existing EnumEqualsVisibilityConverter for Visibility binding.

**Spec:** Brainstorming session 2026-08-23 with user; classified Bounded; 4-task follow-up to v1.0.0 multi-template (commit `2a6f96f`).

## Global Constraints

- **G1**: Snapshot is the source of truth at runtime; Settings.Templates is the source at edit time. New GitHubRepoUrl is in the snapshot too.
- **G6**: Old settings.json (without `source_kind` field) deserializes as `SourceKind=Local` (default), `GitHubRepoUrl=""`. Backward compat verified by `BackwardCompat_OldJson_NoSourceKind_DefaultsToLocal` test.
- **G14**: `IProgress<string>` pattern for long ops. Logs to AppLogger subsystem `template-source-update`.
- **G16**: No emoji in any UI string, button text, sidebar text, comment, or commit message body.
- **G17**: Test count budget — pre-existing baseline 1721+ PASS / 2-4 FAIL pre-existing flaky / 6 SKIP. No new regressions.
- **G18**: YAGNI — only ComfyUI + A1111 built-ins; no SwarmUI/Forge/SD.Next; no GitHub PAT field (deferred to v1.0.1+); no git URL auto-clone at app start (clone only on add or update).

---

## Task Structure (4 tasks, in dependency order)

### Task 13: TemplateConfig SourceKind + GitHubRepoUrl
- Add `TemplateSourceKind` enum + 2 new fields to TemplateConfig
- 4 tests (extend 3 existing + 1 new backward-compat test)
- File: `src-wpf/ComfyUI.Manager/Models/TemplateConfig.cs`
- File: `tests-wpf/ComfyUI.Manager.Tests/Models/TemplateConfigTests.cs`

### Task 15: TemplateSourceUpdater.CloneAsync (FIRST — T14 depends on it)
- Add `CloneAsync(repoUrl, targetDir, progress, ct)` method
- Validates empty repoUrl + non-empty targetDir + target must NOT exist
- 3 tests (empty URL → Fail, target exists → Fail, smoke)
- File: `src-wpf/ComfyUI.Manager/Services/TemplateSourceUpdater.cs`
- File: `tests-wpf/ComfyUI.Manager.Tests/Services/TemplateSourceUpdaterTests.cs`

### Task 14: EditTemplateDialog SourceKind UI + Clone-on-Save (depends on T13 + T15)
- Add SourceKind ComboBox; conditional UI per SourceKind
- INPC proxy SourceKind + GitHubRepoUrl (T10 R1 RaiseFor pattern)
- CanSave branches: Local→LocalSourceDir non-empty; GitHub→GitHubRepoUrl non-empty + URL prefix valid
- SaveCommand GitHub mode → call CloneAsync via injected Func test seam; failure rolls back Save
- ~6 new tests (CanSave branches, SaveCommand GitHub happy path, SaveCommand GitHub failure rollback)
- Files: `ViewModels/EditTemplateDialogViewModel.cs`, `Views/TemplateManagement/EditTemplateDialog.xaml`, `Views/TemplateManagement/EditTemplateDialog.xaml.cs`, `Tests/ViewModels/EditTemplateDialogViewModelTests.cs`

### Task 16: TemplateManagementView Local-vs-GitHub branching (depends on T13 + T15)
- TemplateManagementViewModel.UpdateSourceCommand: Local → Fail("本地目录模板无远程源"); GitHub → UpdateAsync(LocalSourceDir, GitHubRepoUrl)
- TemplateManagementView.xaml: "更新源码" button Visibility binds to `EnumEqualsVisibility=GitHub` (hides, not disables, for Local)
- Card row SourceKind badge (text "[GitHub]" / "[本地]" — G16 no emoji)
- 2 tests (UpdateSourceCommand_LocalKind_Fail, UpdateSourceCommand_GitHubKind_CallsUpdateAsync with mock updater)
- Files: `ViewModels/TemplateManagementViewModel.cs`, `Views/TemplateManagement/TemplateManagementView.xaml`

---

## Final review + shipping

- 4 implementer dispatches + 4 task reviews + 1 final whole-branch review
- After final review: invoke `superpowers:finishing-a-development-branch` skill
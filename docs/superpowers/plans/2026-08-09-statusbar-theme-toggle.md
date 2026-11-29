# v0.6.9.3 状态栏 + 齿轮按钮 + 太阳/月亮主题切换

> **For agentic workers:** REQUIRED SUB-SKILL: Use `superpowers:subagent-driven-development` (recommended) or `superpowers:executing-plans` to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 给 ComfyUI Manager 主窗口加底部状态栏(版本号 + 当前页名),把设置入口改成齿轮图标按钮(顶部右上角 + 侧栏底部双入口),主题切换从 ComboBox 改为齿轮旁的太阳/月亮图标按钮,Light ↔ Dark 双向切换。

**Architecture:**
- **状态栏**:新增 `Controls/StatusBar.xaml`(UserControl)+ `StatusBarViewModel`,绑定 `AppVersionInfo.Current` + `MainViewModel.CurrentSection`(通过 converter 把 enum 翻成本地化名)。绑定放 MainWindow 底部第 4 行(在 ErrorBanner 上方)。
- **齿轮按钮**:抽 `Controls/GearIconButton`(Path geometry 绘制齿轮)+ `Controls/SunMoonIconButton`(Path 同时画太阳/月亮,IsChecked=true → 太阳,=false → 月亮)。两个入口共用一个 `RelayCommand` 跳 `MainViewModel.ShowSettingsCommand`。
- **主题切换**:抽 `Controls/ThemeToggleButton`(齿轮旁的 32×32 圆按钮),点击直接调 `IThemeService.Apply` 切 Light/Dark。不依赖 SettingsViewModel 也不持久化(默认行为:点击立即切,跨重启恢复 = 启动时读 settings.json 的 ThemeMode,G5 既有契约)。
- **本地化名**:抽 `MainSectionNameProvider`(纯函数 `GetName(MainSection)`),中英映射走 `Strings.resx` + `Strings.zh-CN.resx`,状态栏 + 齿轮旁 tooltip + Spotlight 命中显示共用。

**Tech Stack:** WPF .NET 8 / C# 12 · xUnit · hand-rolled MVVM · `Path` geometry SVG-style · `DynamicResource` 主题色 · 现有 `IThemeService` / `AppVersionInfo` / `MainViewModel.CurrentSection`

**base SHA:** `1945b4b`(v0.6.9.2 SHIP-READY)

---

## Context

v0.6.9 双主题上线后,Settings 页里仍保留一个"主题模式" ComboBox(Light/Dark/FollowSystem 三选),用户测试反馈「在这里将设置改为齿轮按钮,另外 黑白风格 通过 太阳 月亮图标转换」— 把冗长的 3 项 ComboBox 简化为 1 个 toggle 按钮(图标自动反映当前状态:Dark 模式显示太阳 = "点一下变亮",Light 模式显示月亮 = "点一下变暗")。同时「为当前的窗口添加状态栏」要求底栏显示版本 + 当前页。

两件事一起做,因为都改 MainWindow.xaml + MainViewModel,而且齿轮按钮的位置(顶部右上角)会影响现有顶部 Menu 的布局 → 同一个 XAML commit 改完。

**沿用既有契约:**
- `IThemeService.Apply(ThemeMode)` 已有 ThemeChanging/Applied event + cross-fade overlay(MainWindow.OnThemeChanging 已订阅),新按钮直接复用,无需改 ThemeService
- `MainViewModel.ShowSettingsCommand` 已有,齿轮按钮 `Command="{Binding ShowSettingsCommand}"` 即可
- `MainViewModel.CurrentSection` 已有 setter,ShowDashboard/ShowCatalog 等都同步,状态栏自然跟随
- `AppVersionInfo.Current` 已有,版本号直接读这个属性
- `SectionEqualityToBoolConverter` 已有但反向(enum → bool)不需要新增,状态栏用 `MainSectionNameProvider.GetName(section)` 静态方法翻

---

## Global Constraints

| # | Constraint | Source |
|---|---|---|
| G1 | 顶部 Menu(文件/设置/工具/关于)+ 6+1=7 侧栏 RadioButton 全部保留;**新增**齿轮按钮(顶部右上角 + 侧栏底部)替代 ComboBox,行为不变 | 用户原话 |
| G2 | 太阳/月亮图标用 `<Path>` + Geometry 数据绘制(不引第三方),颜色跟 `DynamicResource OnSurfaceBrush` 走主题色 | 用户原话"太阳 月亮图标" |
| G3 | 状态栏只显示 2 项:版本号(vX.Y.Z)+ 当前页中文名;布局 `HorizontalAlignment=Right` 单行;无状态指示器 | 用户选"极简" |
| G4 | 主题切换不引持久化改动:启动时已有 Settings.ThemeMode(默认 Dark,follow-system 启动时由 ThemeService.ResolveMode 解析),点击 ThemeToggleButton 立即调 `IThemeService.Apply(Light|Dark)` 切,不写 settings.json;跨重启恢复 = 启动期 ThemeService.Apply(settings.ThemeMode) 已有逻辑 | 沿用 G5 持久化约定 |
| G5 | 所有颜色/Brush 必须 `DynamicResource`,v0.6.9.2 hotfix 教训:任何 Setter Value 不能直接 `{StaticResource}`(参 `feedback_wpf_style_setter_dynamic_resource.md`) | 主题切换可工作 |
| G6 | 单元测试覆盖 VM/Service/纯逻辑;不为新 WPF Window/UserControl 写脆弱 STA 测试(除新增 IconButton 的 load test — 复用 SettingsViewLoadTests 同款 EnsureApplicationResources 模式) | `feedback_wpf_dialog_close_requested.md` 教训 |
| G7 | 状态栏/齿轮按钮/Sun-Moon 图标全部进 resx (`Strings.resx` + `Strings.zh-CN.resx`),不硬编码中文(中文 fallback = zh-CN,XAML 直接调静态类静态方法) | `feedback_workflow.md` i18n 推迟教训 |
| G8 | 文案 key 命名:`StatusBar_*` / `GearButton_*` / `ThemeToggle_*` / `SectionName_*` | 命名一致 |
| G9 | 不新增第三方依赖 | 项目惯例 |
| G10 | 每个 task 完成后跑相关测试 + 全套 `dotnet test` + Release 构建,精确文件名暂存单独 commit | SDD 流程 |

---

## Task Breakdown

### Task 1: MainSectionNameProvider + resx 本地化

**Files:**
- Create: `src-wpf/ComfyUI.Manager/ViewModels/MainSectionNameProvider.cs`(~50 行,静态类 `GetName(MainSection)` 走 Strings 资源)
- Modify: `src-wpf/ComfyUI.Manager/Resources/Strings.resx`(+ 7 keys: `SectionName_Dashboard` / `SectionName_Environments` / `SectionName_Catalog` / `SectionName_BaseEnv` / `SectionName_Settings` / `SectionName_BulkUpdate` / `SectionName_SystemStatus`)
- Modify: `src-wpf/ComfyUI.Manager/Resources/Strings.zh-CN.resx`(同上 7 keys 中文)
- Modify: `src-wpf/ComfyUI.Manager/Resources/Strings.Designer.cs`(若 resx 是 designer-generated)
- Create test: `tests-wpf/.../ViewModels/MainSectionNameProviderTests.cs`(~7 测试)

**Key decisions:**
- 静态类 + `static string GetName(MainSection)` 直接返回中文(默认 resx = 中文跟当前所有页面文案一致)
- zh-CN 资源文件中文跟默认 resx 一致(简化)
- 7 个 enum → 中文映射:Dashboard=主页 / Environments=环境 / Catalog=节点目录 / BaseEnv=基础环境 / Settings=设置 / BulkUpdate=批量更新 / SystemStatus=系统状态
- 后续可加 zh-CN fallback(zh-CN 不存在 key 时回退到默认 resx)— 沿用现有 WPF resx 行为

**Commit:** `feat(wpf): add MainSectionNameProvider for status bar`

---

### Task 2: StatusBar UserControl + ViewModel

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Views/StatusBar.xaml`(~30 行,DockPanel 左 spacer 右 DockPanel[Dock=Right]含 2 个 TextBlock:当前页名 + 版本号])
- Create: `src-wpf/ComfyUI.Manager/Views/StatusBar.xaml.cs`(~10 行,空 ctor + InitializeComponent)
- Create: `src-wpf/ComfyUI.Manager/ViewModels/StatusBarViewModel.cs`(~60 行,`CurrentSectionName` + `Version` 双 property;ctor 接 `MainViewModel`(订阅 CurrentSection PropertyChanged) + 静态读 `AppVersionInfo.Current`)
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`(+ `StatusBar` property 在 ctor 末尾 new StatusBarViewModel(this);StatusBarViewModel 订阅 `PropertyChanged` 同步 `CurrentSectionName`)
- Modify: `src-wpf/ComfyUI.Manager/MainWindow.xaml`(新增第 4 行 Grid.Row="3" Auto Height 含 StatusBar;Grid.RowDefinitions 由 3 行变 4 行,ErrorBanner 挪到 Row=2,StatusBar 到 Row=3)
- Modify: `src-wpf/ComfyUI.Manager/MainWindow.xaml.cs`(无改动,StatusBar DataContext 通过 XAML `DataContext="{Binding StatusBar}"` 走 MVVM)
- Modify: `src-wpf/ComfyUI.Manager/Resources/Theme.xaml`(+ `StatusBarBackgroundBrush` 在 Palette.Light/Dark 各加一个颜色映射,StatusBar xaml 用 `Background="{DynamicResource StatusBarBackgroundBrush}"`)
- Modify: `src-wpf/ComfyUI.Manager/Themes/Palette.Light.xaml` + `Palette.Dark.xaml`(各加一行 `<SolidColorBrush x:Key="StatusBarBackgroundBrush" Color="..."/>` + `<SolidColorBrush x:Key="StatusBarForegroundBrush" Color="..."/>`)
- Create test: `tests-wpf/.../ViewModels/StatusBarViewModelTests.cs`(~5 测试:初始 / CurrentSection 变更同步 / Version 始终 = AppVersionInfo.Current / 订阅释放)

**Key decisions:**
- `StatusBarViewModel` 订阅 `MainViewModel.PropertyChanged`,`CurrentSection` 变 → `CurrentSectionName = MainSectionNameProvider.GetName(section)`;订阅同时注册 dispose hook 释放(MainViewModel 长生命周期 → StatusBarViewModel 也长生命周期,实际不释放但留接口)
- 版本号 `Version = AppVersionInfo.Current`(static),property 不变
- StatusBar 高度 = 24,字号 = FontSizeSmall,背景比 SurfaceBrush 略深一点(Dark=#252525 / Light=#EEEAF3)区分主内容
- 状态栏文字颜色用 `StatusBarForegroundBrush`(Dark=OnSurfaceBrush 同色 / Light=OnSurfaceBrush 同色),左 spacer 把"页名 + 版本"挤到右边
- `MainViewModel` 顶部新加 `public StatusBarViewModel StatusBar { get; }`,ctor 接 `this` 让 VM 订阅自己;不需要 setter
- `CurrentSectionName` 初始值 = `_currentSection = MainSection.Environments` 时的中文 → "环境",立即触发 `OnCurrentSectionChanged`

**Commit:** `feat(wpf): add StatusBar showing version + current page`

---

### Task 3: GearIconButton UserControl(顶部 + 侧栏双入口)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Controls/GearIconButton.xaml`(~40 行,`<Button>` + `<Path>` geometry 画齿轮 8 齿,`Background="Transparent"` + hover/pressed 走 DynamicResource)
- Create: `src-wpf/ComfyUI.Manager/Controls/GearIconButton.xaml.cs`(~10 行,空 ctor)
- Modify: `src-wpf/ComfyUI.Manager/MainWindow.xaml`(侧栏 StackPanel 底部追加 `<controls:GearIconButton Command="{Binding ShowSettingsCommand}" ToolTip="设置" />`;顶部 Menu 右侧改 Grid 包 Menu + 新 GearIconButton)
- Modify: `src-wpf/ComfyUI.Manager/Resources/Theme.xaml`(+ `Style` 复用 MaterialButton 但去背景变 Transparent)
- Create test: `tests-wpf/.../Controls/GearIconButtonLoadTests.cs`(~1 STA load test 沿用 SettingsViewLoadTests 同款 EnsureApplicationResources)

**Key decisions:**
- 齿轮 Path data:`M12,8 L16,8 L17,11 L20,12 L17,13 L16,16 L12,16 L11,13 L8,12 L11,11 Z`(简化 8 齿,ViewBox 24x24)
- 侧栏 GearIconButton:Width=32 Height=32 HorizontalAlignment=Right Margin="0,8,0,0"
- 顶部 GearIconButton:放在 Menu 旁边独立 Grid column,DockPanel=Right
- 双入口行为:都绑 `ShowSettingsCommand`,不弹确认 dialog,直接进 Settings 页(ShowSettings 内已切 CurrentSection=Settings)
- 不传 CommandParameter,XAML 直接 `Command="{Binding ShowSettingsCommand}"` 复用 RelayCommand

**Commit:** `feat(wpf): add gear icon button (top bar + sidebar)`

---

### Task 4: SunMoonIconButton + ThemeToggleButton(齿轮旁的 32×32 toggle)

**Files:**
- Create: `src-wpf/ComfyUI.Manager/Controls/SunMoonIconButton.xaml`(~60 行,`<ToggleButton>` + `<Path>` geometry 太阳或月亮依赖 IsChecked + VisualStateManager 或 2 个 Path Visibility 切换)
- Create: `src-wpf/ComfyUI.Manager/Controls/SunMoonIconButton.xaml.cs`(~50 行,`IsChecked` 变化 → `OnIconChanged` 切太阳/月亮;外露 `Command` 属性供 XAML 绑;`CommandParameter="Light|Dark"` 跟随 IsChecked 自动填)
- Create: `src-wpf/ComfyUI.Manager/Controls/ThemeToggleButton.xaml`(~30 行,横向 StackPanel: GearIconButton + SunMoonIconButton,共享同一 Style 透明背景 32x32)
- Create: `src-wpf/ComfyUI.Manager/Controls/ThemeToggleButton.xaml.cs`(~20 行,接 `IThemeService` from `App.ThemeService` 跟 ThemeService.Current 同步 IsChecked 初始态;订阅 `Applied` event 反向同步)
- Modify: `src-wpf/ComfyUI.Manager/MainWindow.xaml`(顶部 GearIconButton 旁边加 ThemeToggleButton;**删除** Menu 里"设置 → 设置..." 子项 → "设置" 主菜单项保留但只留 About + Donate 等次要项;**保留** Menu 入口不删因为 MenuItem.Header="_设置(_S)" 跟 OS 菜单 mnemonic 习惯不冲突,只是不绑 ShowSettingsCommand 让齿轮独占入口)
- Modify: `src-wpf/ComfyUI.Manager/Resources/Strings.resx`(+ 4 keys: `ThemeToggle_Tooltip_Light` / `ThemeToggle_Tooltip_Dark` / `StatusBar_VersionPrefix` / `StatusBar_PagePrefix`(可选))
- Modify: `src-wpf/ComfyUI.Manager/Resources/Strings.zh-CN.resx`(同上)
- Create test: `tests-wpf/.../Controls/ThemeToggleButtonTests.cs`(~4 测试:初始 IsChecked 跟 ThemeService.Current / click 调 Apply 切对 mode / Applied event 同步 IsChecked / 2 次 click 切回原 mode)

**Key decisions:**
- `SunMoonIconButton.IsChecked=true` → 显示太阳(代表 Light 模式,即"当前是 Light"),点击会切到 Dark
- `SunMoonIconButton.IsChecked=false` → 显示月亮(代表 Dark 模式,即"当前是 Dark"),点击会切到 Light
- 实际逻辑反转:`IsChecked=true (Light)` 时 click 应 Apply(Dark);`IsChecked=false (Dark)` 时 click 应 Apply(Light) — SunMoonIconButton 内部用 `CommandParameter` 翻成 next-mode 字符串
- `ThemeToggleButton.Command` = new RelayCommand 通过 App.ThemeService.Apply 切 mode;`CommandParameter` = "Light"|"Dark" 字符串(由 SunMoonIconButton.OnClick 反向计算)
- Tooltip = `ThemeToggle_Tooltip_Light` (当前是 Light,点击切到 Dark) / `ThemeToggle_Tooltip_Dark` (当前是 Dark,点击切到 Light)
- ThemeService.Apply 已有 ThemeChanging event 触 cross-fade,新按钮不需要重写视觉过渡
- 太阳 Path:`M12,4 a8,8 0 1,0 0,16 a8,8 0 1,0 0,-16 Z M12,2 v3 M12,19 v3 M2,12 h3 M19,12 h3 M4.5,4.5 l2,2 M17.5,17.5 l2,2 M4.5,19.5 l2,-2 M17.5,6.5 l2,-2`(圆 + 8 条光线)viewBox 24x24
- 月亮 Path:`M21,12 a9,9 0 1,1 -9,-9 a7,7 0 0,0 9,9 Z`(新月形)viewBox 24x24
- Path 颜色走 `{DynamicResource OnSurfaceBrush}`,光照 hover 走 `{DynamicResource PrimaryBrush}`

**Commit:** `feat(wpf): add sun/moon theme toggle button`

---

### Task 5: MainWindow.xaml 整合 + 删除 ComboBox 主题入口 + 全套测试

**Files:**
- Modify: `src-wpf/ComfyUI.Manager/MainWindow.xaml`(顶层 Grid:加第 4 行 StatusBar;顶部 Menu + ThemeToggleButton 改 Grid DockPanel;侧栏 StackPanel 底部追加 GearIconButton;SettingsView 跳转 2 路径仍走 ShowSettingsCommand)
- Modify: `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml`(line 18-20 **删除** ComboBox 主题模式入口,因为 ThemeToggleButton 现在是唯一入口 — 删除"主题模式" TextBlock + ComboBox)
- Modify: `src-wpf/ComfyUI.Manager/ViewModels/SettingsViewModel.cs`(**保留** ThemeModes property + ThemeMode property + Apply 触发逻辑,因为 SettingsViewModel 启动时仍会调 ThemeService.Apply(_settings.ThemeMode) — 不能删;只是 UI 上不暴露)
- Modify: `src-wpf/ComfyUI.Manager/Resources/Theme.xaml`(审计 3 pattern:`Setter Property= Value="{StaticResource`、`Setter Value="{StaticResource`、`TargetName= Value="{StaticResource" — 任何全 `DynamicResource` 改,G5)
- Create test: `tests-wpf/.../Views/MainWindowLayoutTests.cs`(~2 STA load test:顶部布局 / 侧栏布局)
- Create test: `tests-wpf/.../ViewModels/MainViewModelStatusBarTests.cs`(~3 测试:StatusBar property 暴露 / 初始化值正确)

**Key decisions:**
- SettingsView 删除 ComboBox 但 ThemeMode property 保留 — 启动期 ThemeService.Apply 仍由 SettingsViewModel ctor 内部触发(持久化恢复),不依赖 UI 暴露
- 顶部 Menu 仍保留 "设置(_S)" 主菜单项,但里面的 "设置..." 子项移除(齿轮取代);保留 "_关于(_H)" 不动
- MainWindow 顶部布局:Grid 分 2 列(Menu 左 + ThemeToggleButton 右),都用 HorizontalAlignment=Dock
- 侧栏底部 GearIconButton:在最后一个 RadioButton(系统状态)后 StackPanel 内追加,不另起 Grid
- StatusBar 高度 = 24,放在 ErrorBanner 之上
- 不引新依赖,跟 v0.6.9 风格统一

**Commit:** `feat(wpf): integrate status bar + gear toggle into MainWindow`

---

### Task 6: GUI 烟测 + 状态写入 MEMORY

**Files:**
- 无新增 source file
- Modify: `D:\ToolDevelop\ComfyUI\.claude\projects\D--ToolDevelop-ComfyUI\memory\MEMORY.md`(+ v0.6.9.3 入口一行)
- Modify: `D:\ToolDevelop\ComfyUI\.claude\projects\D--ToolDevelop-ComfyUI\memory\project_v0_6_9_3_statusbar_theme_toggle.md`(NEW,完整 SDD 概要)
- Modify: `D:\ToolDevelop\ComfyUI\.claude\projects\D--ToolDevelop-ComfyUI\memory\feedback_wpf_statusbar_section_name.md`(NEW,小条目:静态 enum → 中文映射走 resx,状态栏 + Spotlight + 任何"当前页名"显示统一走 MainSectionNameProvider)

**Verification(End-to-end GUI 烟测):**
1. 启动 staging → 主界面有 24px 状态栏(右下角"环境 v0.6.9.3")
2. 切换 7 侧栏入口 → 状态栏当前页名实时跟随
3. 点顶部齿轮按钮 → 跳 Settings 页 + 状态栏变成"设置"
4. 点侧栏底部齿轮按钮 → 同上
5. 顶部点太阳/月亮 → 主题切换 + cross-fade(300ms)+ 状态栏/侧栏颜色跟切
6. 再点一次切回原主题
7. Settings 页打开 → 无 ComboBox 主题入口,版本信息仍在
8. 全套 `dotnet test` PASS

**Commit:** `docs(wpf): v0.6.9.3 status bar + theme toggle SDD record`

---

## Critical files (full list)

**新增:**
- `src-wpf/ComfyUI.Manager/ViewModels/MainSectionNameProvider.cs`
- `src-wpf/ComfyUI.Manager/ViewModels/StatusBarViewModel.cs`
- `src-wpf/ComfyUI.Manager/Views/StatusBar.xaml` + `.xaml.cs`
- `src-wpf/ComfyUI.Manager/Controls/GearIconButton.xaml` + `.xaml.cs`
- `src-wpf/ComfyUI.Manager/Controls/SunMoonIconButton.xaml` + `.xaml.cs`
- `src-wpf/ComfyUI.Manager/Controls/ThemeToggleButton.xaml` + `.xaml.cs`

**修改:**
- `src-wpf/ComfyUI.Manager/MainWindow.xaml`(Grid 4 行;顶部 Menu + ThemeToggleButton;侧栏底部 GearIconButton)
- `src-wpf/ComfyUI.Manager/ViewModels/MainViewModel.cs`(+ `StatusBar` property)
- `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml`(line 18-20 ComboBox 主题模式删除)
- `src-wpf/ComfyUI.Manager/Resources/Theme.xaml`(审计 Setter 全 DynamicResource)
- `src-wpf/ComfyUI.Manager/Resources/Strings.resx`(+ 11 keys:7 SectionName + 2 ThemeToggle + 1 StatusBar_VersionPrefix + 1 GearButton_Tooltip)
- `src-wpf/ComfyUI.Manager/Resources/Strings.zh-CN.resx`(同上)
- `src-wpf/ComfyUI.Manager/Themes/Palette.Light.xaml` + `Palette.Dark.xaml`(+ StatusBarBackgroundBrush / StatusBarForegroundBrush)

**测试新增(~22 测试):**
- `tests-wpf/.../ViewModels/MainSectionNameProviderTests.cs`(7)
- `tests-wpf/.../ViewModels/StatusBarViewModelTests.cs`(5)
- `tests-wpf/.../Controls/GearIconButtonLoadTests.cs`(1 STA)
- `tests-wpf/.../Controls/ThemeToggleButtonTests.cs`(4)
- `tests-wpf/.../Views/MainWindowLayoutTests.cs`(2 STA)
- `tests-wpf/.../ViewModels/MainViewModelStatusBarTests.cs`(3)

---

## Verification (end-to-end GUI smoke)

按 8 步测试覆盖:

1. **启动 + 状态栏**:迁移旧设置后启动 → Splash → 主界面底部有 24px 状态栏,右下角显示"环境 v0.6.9.3"(启动默认页 = Dashboard 但 CurrentSection=Environments 残留 → 显示"环境",这是 MainViewModel 默认 field 值;任务 2 用 ShowDashboard 触发刷新让状态栏立刻变成"主页")
2. **状态栏跟随切页**:点 7 个侧栏入口 → 状态栏当前页名实时同步(主页/环境/节点目录/基础环境/设置/批量更新/系统状态)
3. **齿轮按钮 → 设置(顶部)**:点顶部右上角齿轮 → 跳设置页 + 状态栏变成"设置"
4. **齿轮按钮 → 设置(侧栏)**:点侧栏底部齿轮 → 同上
5. **太阳/月亮切换主题**:当前 Dark(默认)→ 显示月亮 → 点击 → 主题切 Light(300ms cross-fade 已有)→ 按钮图标变太阳;再点 → 切回 Dark
6. **持久化**:重启应用确认主题恢复(Settings.ThemeMode 持久化已有契约;按钮不写盘但启动期 ThemeService.Apply 读盘)
7. **Settings 页**:打开 → 无 ComboBox 主题入口,但 Languages / 其他设置项正常;SettingsViewModel.ThemeMode setter 仍触发 Apply(代码路径保留,UI 入口移除)
8. **主题切换回归**:Settings 仍可调语言切 zh-CN → 状态栏页名翻译(本任务未做 i18n,但不影响功能)

**自动化测试:**
- `dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -v minimal` → 0 errors / 0 warnings
- `dotnet test tests-wpf/ComfyUI.Manager.Tests/ -v minimal --no-build` → 基线 742 + ~22 新 = ~764 PASS / 2 known FAIL / 1 SKIP
- `dotnet publish src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Release -r win-x64 --self-contained true -o "release/staging/ComfyUI Manager" -v minimal` → 成功
- `git status --short` → 只 pre-existing `?? full-suite.log` + `?? tools/` + 本任务新文件
- 走 SDD G7(无 v-bump / 无 zip — UI 改造是 hotfix 级,不打 release)

---

## Risks

| 风险 | 缓解 |
|---|---|
| ThemeToggleButton 写死 Light/Dark 字符串,ThemeMode 加新枚举值(比如 HighContrast)后忘改 | ThemeService.Apply 已有 enum-fallback-Dark;按钮 CommandParameter 字符串解析走 enum.TryParse,失败 no-op |
| 状态栏 CurrentSection 初始值残留 MainViewModel 默认 `MainSection.Environments` 而不是 Dashboard | 任务 5 加测试断言 Loaded 后 ShowDashboard 触发,StatusBarViewModel 收到 PropertyChanged → 状态栏立刻同步成"主页" |
| SunMoonIconButton 的 Path geometry 渲染失败(v0.6.9.2 同款 Setter StaticResource 失败) | 任务 4 走 v0.6.9.2 教训:所有 Setter Property Value 强制 DynamicResource + 加 STA load test |
| 侧栏底部 GearIconButton 跟 "系统状态" RadioButton 太近容易误点 | GearIconButton 加 Margin="0,16,0,0" + ToolTip "设置" |
| ThemeToggleButton 不写盘 → 用户切了切回默认主题,但 settings.json 还是旧值 | 显式契约:按钮点击不持久化(用户原话只要"切换");SettingsViewModel 内部 ThemeMode setter 仍持久化(启动期保留路径),用户从 Settings 改才会落盘 |
| 状态栏颜色在 Dark/Light 下对比度不够 | StatusBarBackgroundBrush 比 SurfaceBrush 略深 / 略浅(各 5%),不引新语义层;FontSizeSmall 字号保证可读 |
| 顶部 Menu + ThemeToggleButton 横排 Windows 200% 缩放下重叠 | 顶部 Grid 用 DockPanel + HorizontalAlignment,DockPanel.LastChildFill=false;新按钮 32x32 固定不变;Menu 不限宽,溢出显示 ellipsis |
| 状态栏 DataContext 订阅 MainViewModel.PropertyChanged 但不 unsubscribe → Memory leak | MainViewModel 长生命周期 → StatusBarVM 也长生命周期;Dispose 钩子留接口,实际 MainWindow 关闭时一起释放 |
| 测试用 Application.Current.Resources 在多次跑测试时残留 | 沿用 SettingsViewLoadTests 的 `_resourcesLoaded` static flag + `lock` 幂等闭锁 |

---

## Critical Files for Implementation (priority order)

1. `src-wpf/ComfyUI.Manager/ViewModels/MainSectionNameProvider.cs` — 静态本地化入口
2. `src-wpf/ComfyUI.Manager/ViewModels/StatusBarViewModel.cs` — 状态栏 VM
3. `src-wpf/ComfyUI.Manager/Views/StatusBar.xaml` — 底部状态栏 UI
4. `src-wpf/ComfyUI.Manager/Controls/GearIconButton.xaml` — 齿轮图标
5. `src-wpf/ComfyUI.Manager/Controls/SunMoonIconButton.xaml` — 太阳/月亮图标
6. `src-wpf/ComfyUI.Manager/Controls/ThemeToggleButton.xaml` — 齿轮 + SunMoon 组合
7. `src-wpf/ComfyUI.Manager/MainWindow.xaml` — 整合 + 4 行 Grid + 顶部横排 + 侧栏底部
8. `src-wpf/ComfyUI.Manager/Views/SettingsView.xaml` — 删除 ComboBox

---

## Execution choice

**Recommended: Subagent-Driven Development**
- 6 task × (implementer + reviewer) ≈ 12 dispatch + 1 final whole-branch review
- Per-task review gate(sonnet implementer + sonnet reviewer,Task 5 涉及 XAML 整合 + 多文件协调用 mid-tier)
- 预计 6 commits on main(T1-T6)
- T1+T2 单元测试覆盖核心逻辑(MainSectionNameProvider / StatusBarViewModel)
- T3+T4 控件逻辑可单元测试 + STA load test
- T5 XAML 整合编译 verify + 既有测试 PASS + STA load test
- T6 MEMORY 写入 + GUI smoke

(Plan agent left out: 用户已确认 3 决策(极简状态栏 / 双齿轮入口 / SVG 几何图标),spec 完整,无需额外 design pass。下一步进入 spec 阶段 → SDD dispatch。)
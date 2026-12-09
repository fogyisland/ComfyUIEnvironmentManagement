# Changelog

## v1.0.0 (2026-12-09) — 帮助 · 操作手册
- 新增「帮助 · 操作手册」窗口(主菜单 `帮助(_H)` / 快捷键 `F1`):
  **每个功能怎么用** —— 左侧按业务域分组,右侧逐条展开
  「前置条件 → 操作步骤(编号) → 结果 → 注意事项」。
  - 5 个业务域 / 15 条操作说明:
    - 环境(4):创建环境、启动停止、安装依赖与基础环境、扫描导入
    - 节点(2):从节点市场安装、管理本地节点
    - 资源(4):下载更新模板源码、下载模型、浏览模型市场、批量更新
    - 设置与系统(4):配置应用设置、下载 Python 版本、启用 MCP、查看系统状态
    - 工具与快捷入口(4):全局搜索、打开项目文件、保存加载界面环境、关于与赞助
  - 每条右侧带「前往」按钮,可边看步骤边跳到对应页面操作
- 入口:主菜单「_帮助(_H)」→「功能总览...」,快捷键 F1
- 新增 `HelpWindowViewModelTests`(6 个):业务域完整性、每条功能必须有
  「标题 + 目的 + 至少 2 步操作」、RouteKey 必须命中 OpenHelpTarget 分支、
  核心工作流(创建环境/启动/装依赖/装节点/模板/模型/Python/MCP/搜索)必须有文档。
- 修复 4 处全量并行 flaky(状态与集合是两步):DownloadsQueueServiceTests ×3、
  EnvStartStatusViewModelDispatchTests ×2、EnvironmentListViewLoadTests(STA 串行化)

## v1.0.0 (2026-12-03) — UI 重塑
- 主题重做:Material You 淡紫粉白 → 中性暖灰画布 + 纯白面板 + 单色青绿强调
  (`Primary` Light `#2F6F62` / Dark `#5FBFAC`)。新增 `AccentButton` 主操作按钮,
  按钮从「灰色 3D 渐变」改扁平 1px 描边。
- 侧栏重构:纯黑/纯白实心选中块 → 强调色淡底 + 左侧 3px 指示条;补回品牌区;
  按「工作区 / 资源 / 系统」分组;删掉重复的齿轮按钮与悬浮箭头;加 `Ctrl+K` 提示。
- 修复:侧栏搜索框固定 300px 被 220px 侧栏裁成一条线 → 改为撑满 + 几何放大镜图标。
- 修复:模型市场页标题误写成「模型下载」(与侧栏/状态栏不一致,无法区分两页)。
- 修复:模型市场 loading 遮罩 `#80000000` 半透明黑盖住整块内容区,且与空态文案叠加
  → 改画布色蒙层 + 新增 `IsEmptyAndNotBusy`,空态只在加载结束且无结果时显示。
- 修复:工作流页「排序」选中 chip 渲染成纯黑块(文字不可见)→ 现为强调色 chip。
- 修复:批量更新空态文案被三列等宽布局裁切右侧 → 加 `TextWrapping` + `MaxWidth`。
- 修复:全仓 49 处把 `OutlineBrush`(边框灰)当文字色用 → 统一为 `OnSurfaceVariantBrush`,
  这是界面整体「发灰发虚」的根因。
- 修复:「未验证」徽标与「已验证可运行」同用绿色(语义矛盾)→ 未验证改中性灰。
- 修复:`ui-preferences.inf` 的 `last_view_name` 只写不读(重启永远回 Dashboard)
  → `MainWindow.OnLoaded` 按名字恢复上次页面(实测重启回到「系统状态」)。
- 修复:设置页表单挤在左侧 640px 窄列、右侧大片空白 → 居中 980 容器 + 分区标题分隔线 +
  输入框宽度统一(短字段 360 / 长路径撑满)。
- 统一页面标题层级(20px SemiBold)、圆角(4/6/10 三档)、字重。
- 侧栏常驻搜索框删除(用户决定,侧栏空间宝贵):改为 `Ctrl+K` 全局浮层 ——
  跨满窗口的居中搜索面板 + 半透明遮罩 + 焦点自动进入输入框,Esc / 点遮罩关闭;
  侧栏底部保留可点击的「搜索 Ctrl+K」入口,避免功能不可发现。
  顺带修复 `Spotlight` 懒构造导致首次 Ctrl+K 无响应(绑定拿到 null 引用)。

## v1.0.0 (2026-11-06)
- 品牌更名 ComfyUI Manager → ComfyUIManagement,发布形态改为单文件压缩(一个 exe + native DLL)
- 顶层目录重构:ComfyUI/ → ComfyUITemplate/,python/ → Embeded/python/,data/ → Data/,logs/ → logs/,语言资源 → languages/
- 首启动向导(FirstRunWizard)6 步:安装路径 / Python / ComfyUI 模板 / 目录设定 / 确认
- MCP server(进程内,Kestrel + Streamable HTTP)
  - 补齐 spec §7.6 的 6 个 Resource(`env://list` / `env://{envId}` / `node://{envId}` /
    `settings://current` / `catalog://entries` / `dashboard://snapshot`);用显式
    `WithReadResourceHandler` 绕开 SDK 2.3.0 对 `env://{envId}` authority 占位符
    无法绑定(实测 envId 会被换成 DI 里的 ProjectRoot)的缺陷
  - `settings://current` 与 settings_get tool 共用脱敏快照,6 个凭据字段不外泄
- 模板库新增 6 个 AI 音乐生成模板(用户要求,均 Verified=false + Meta 写清真实部署要求):
  ACE-Step v1 / ACE-Step 1.5(需 Python 3.11-3.12+uv)/ SongGeneration(腾讯 AI Lab,
  官方仓库已删除 → 用保留镜像 fork + 手动下权重)/ DiffRhythm v1 / DiffRhythm 2
  (谛韵,ASLP,官方无 WebUI 仅 CLI + espeak-ng)/ YuE(乐,YuE2,需 Python 3.12+24GB)。
  8GB 显卡仅能跑部分低配模式,详情见各模板 Meta.deploy/vram/python/webui
- 新增 scripts/deploy_openvoice.ps1:OpenVoice 环境一键部署+验证(幂等)——
  模板系统只 clone 源码 + 建空 venv,脚本补齐 torch(CUDA12.1/CPU)、依赖、
  452MB checkpoints 权重(HF myshell-ai/OpenVoice)、cwd 与 GRADIO_SERVER_PORT,
  末尾 HTTP 探测 Gradio UI 存活。用法:powershell -File scripts/deploy_openvoice.ps1
  - 实测修正(逐项踩坑并固化):本机 PyPI/pytorch.org 需 Clash Verge 代理、
    HuggingFace 直连超时 → 脚本全局设 HF_ENDPOINT=https://hf-mirror.com;
    PowerShell 5.1 无 ProcessStartInfo.ArgumentList、$Args 是自动变量不能当参数名;
    cmd /c 会把 >= / < 当重定向符,pip 参数必须走 Start-Process 的字符串 Arguments;
    native 模块探测必须 cmd /c 吞 stderr,否则 $ErrorActionPreference=Stop 下
    python traceback 会误抛异常;新版 hf CLI 用 `hf download ... --include checkpoints/*`
    (旧 huggingface-cli download 的第二个位置参数被当文件名 → 404);
    langid/eng_to_ipa/jieba 在 PyPI 上的 wheel 是坏的(只有 dist-info)→ 强制源码重建;
    gradio 必须 3.48.0(app 用 gr.Audio(info=...) 等 3.x 参数),并配套钉
    starlette==0.27.0 / fastapi==0.104.1 / pydantic==2.6.4(新版会让页面 500 →
    gradio localhost 自检失败);torch 2.5.1+cu121;wavmark 水印模型预下载到 HF 缓存;
    启动前清空系统代理(死代理会让 localhost 自检误报需 share=True)。
    实测结果:Gradio UI http://127.0.0.1:7865/ HTTP 200。
- OpenVoice 实测部署通过 → 标记 Verified=true(项目方已验证可运行):
  TemplateConfigDefaults.OpenVoice 工厂 + SettingsDefaults.VerifiedBuiltInKinds
  白名单(老 settings.inf 里的 OpenVoice 也自动升级为 true),模板管理卡片显示绿色 ✓。
- 新增「应用设置 → Python 版本下载」独立区块:+ 每行右侧「下载」按钮,把完整 Python
  (3.10.11/3.11.9/3.12.8/3.13.2 官方 installer 静默安装,约 150MB/套)装到
  `PythonEnv/<版本>/`。实测 embeddable 版(11MB)无 ensurepip/venv,不能建 venv,故用完整版。
  下载后自动登记为解释器并设为 active —— 新建环境直接用该版本建 venv。
  PythonEnv/ 已加入 .gitignore(纯本地运行时产物,不入库)。
- 节点市场改走 nodelist 云同步,本地模型拆独立 model.db
- 修复:节点目录 LocalNodes 与 localnodes 仅大小写不同 → Windows 上是同一目录
  - 单节点下载目标改为 LocalNodeDownloads,避免与批量常用节点源互相污染
- 修复:启动期路径探测的日志目录推荐值与 Settings 默认值不一致(Logs vs logs)
- 修复:发布脚本在单文件形态下不再留下空的 languages/(satellite DLL 已打进 bundle)
- 修复:robocopy 失败(退出码 ≥8)不再被静默放过
- 修复:「关于系统」新增作者信息,Hyperlink 打开失败时降级为提示框而非崩进程
- 修复:版本号单一真源改为 pyproject.toml(Python 侧/csproj/errors.json 全部对齐 1.0.0)
- 修复:本地模型缓存迁移(state.db 15 列 → model.db 12 列)按列交集复制,321 行不再卡住
- 修复:settings 里旧绝对路径 `<root>\LocalNodes` 也迁移到 LocalNodeDownloads
- 修复:启动期两个占位 workflow source(CommunityJson / OpenArt,endpoint 在 spec 阶段
  就是 TBD、实际是 example.com)默认禁用,不再每次启动刷 404;
  dev build 复用 release 预填 catalog-cache.db,catalog_search / catalog://entries 有数据
- 清理:删除 3 个未接线面板(DepPanel / VersionPanel / HistoryDialog)及其命令全是
  `TODO(M5.2-T7)` 占位弹框的 DepRepository / VersionRepository / 对应 Model;
  `version_history` / `dep_records` 两张表保留(老库有数据,本轮不做 DDL 迁移)
- 清理:节点管理页 `ToggleCommand` 空壳(CanExecute 恒 false、无 XAML 绑定)删除
- 清理:5 处会丢状态的空 catch 升级为 WARN 日志(节点 load_error 写库、升级后 ScanMeta
  写库、回滚后写库、扫描结果写库、env 意外退出后回写 status=stopped)
- 清理:根目录 24 个调试残留(mcp*/red_run*/full-suite*/set*/test-*.log)删除,
  `.gitignore` 重写(未跟踪未忽略项 1753 → 37)

## v0.6.11 (2026-08-11)
- env-list 4 按钮 → 2 toggle(Requirements + BED)
- toolbar 基础环境部署 按钮删除
- STA load test + 全套验

## v0.6.10 (2026-08-10)
- env 两行按钮布局
- Chrome browser fallback
- 全局默认 Models 路径
- env 两行按钮 polish

## v0.6.9 (2026-08-09)
- UI Modernization:双主题 + Dashboard + Spotlight + 动效
- MaterialTextBox + CatalogTile Setter 修复(StaticResource → DynamicResource)

## v0.6.8 (2026-08-09)
- Splash 启动画面(900×540,3s + 800ms 渐变)
- AI 生成静态启动图

## v0.6.7 (2026-08-07)
- 组件报告 + 启动超时可配置
- 节点安装 diff 扫描 + 降级警告

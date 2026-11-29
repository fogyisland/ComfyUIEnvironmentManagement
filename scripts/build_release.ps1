# scripts/build_release.ps1
# v1.0.0 release build — WPF-only zip, no Python service.
# Output: release/ComfyUIManagement-v1.0.0-win-x64.zip
#
# v1.0.0 目录结构重构 — 顶层目录含义:
#   1. <root>                  = app exe + .dll(根目录就是应用)
#   2. <root>/ComfyUITemplate  = ComfyUI 源模板(shared 布局,供新建 env 时复制/junction)
#   3. <root>/Python           = portable Python(保证 venv 能起来)
#   4. <root>/Embeded    = git-portable 等内嵌工具
#   5. <root>/Workflow   = 工作流市场下载目录(运行期自动创建)
#   7. <root>/Envs       = 用户创建的环境
#   9. <root>/languages  = 卫星资源 DLL(每个 culture 一个子目录)
#  10. <root>/Logs       = 应用日志
#  11. <root>/Data       = catalog-cache.db(随包发布,走预填)
#  12. <root>/assets     = icon / splash / receiveMark.jpg
param(
    [string]$Version = "1.0.0",
    [string]$OutputDir = "release"
)

$ErrorActionPreference = "Stop"
$Root = Resolve-Path "$PSScriptRoot/.."
$StageDir = Join-Path $Root "$OutputDir/staging"
$ZipPath = Join-Path $Root "$OutputDir/ComfyUIManagement-v$Version-win-x64.zip"

Write-Host "=== v1.0.0 release build v$Version (WPF-only) ===" -ForegroundColor Cyan

# 1. 清理 staging
Write-Host "[1/8] Cleaning staging..." -ForegroundColor Yellow
if (Test-Path $StageDir) {
    # 容忍 Defender 扫描时锁住的大模型文件 —— robocopy /MIR 会负责把 ComfyUITemplate/ 同步到源状态
    Remove-Item -Recurse -Force $StageDir -ErrorAction SilentlyContinue
    # 再尝试清理任何残留目录(可能因为锁而被跳过)
    if (Test-Path $StageDir) { Remove-Item -Recurse -Force $StageDir -ErrorAction SilentlyContinue }
}
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null
$AppDir = Join-Path $StageDir "ComfyUIManagement"
New-Item -ItemType Directory -Path $AppDir -Force | Out-Null

# 2. dotnet publish self-contained
Write-Host "[2/8] Publishing WPF..." -ForegroundColor Yellow
# Tier 2.2+2.3 bloat audit (2026-10-12):先清整个 win-x64/ 父目录 —— dotnet build
# 不清 SDK 残留 BCL DLLs (PresentationFramework 16M, System.Windows.Forms 13M 等,
# 累计 ~150M)。只清 publish/ 子目录会留下父目录残留 → Release bin 372M 而非应有 ~220M。
# 先删父目录再让 dotnet publish 重新生成 publish/ 子目录,父子两级都干净。
# LocalNodes/ 在 Release config 不存在(写到 Debug),无需 -Exclude defense。
$WinX64Dir = Join-Path $Root "src-wpf/ComfyUI.Manager/bin/Release/net8.0-windows/win-x64"
if (Test-Path $WinX64Dir) { Remove-Item -Recurse -Force $WinX64Dir }

$PublishDir = Join-Path $Root "src-wpf/ComfyUI.Manager/bin/Release/net8.0-windows/win-x64/publish"
if (Test-Path $PublishDir) { Remove-Item -Recurse -Force $PublishDir }
# v1.0.0.x (2026-11-05) A 方案:单文件压缩发布。默认 true(148MB 运行时 DLL
# bundle 进 exe 并压缩 ~77MB,staging 331MB → ~268MB);设 PUBLISH_SINGLE_FILE=0 回退多 DLL。
# native DLL(WPF wpfgfx/D3DCompiler、SQLite e_sqlite3、aspnetcorev2_inprocess)按
# .NET 单文件机制留在 exe 旁边,无法打包,属预期。
# - AppContext.BaseDirectory 单文件下仍指 exe 所在目录 → config/Data/Envs 读写不受影响
# - 不开 PublishTrimmed:WPF + 反射-heavy(VMB/JsonSerializer/ASP.NET)trim 不安全
# - ⚠️ 切换单文件/多文件形态后必须完整冒烟:首启动 FirstRunWizard 要弹
#   (config/ 内不得带 firstrun.inf)、sidebar 生效、环境创建可用
$PublishSingleFile = if ($env:PUBLISH_SINGLE_FILE -eq "0") { "false" } else { "true" }

dotnet publish "$Root/src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=$PublishSingleFile `
    -o $PublishDir | Out-Null
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# 3. 复制 WPF 输出到 AppDir
Write-Host "[3/8] Copying WPF output..." -ForegroundColor Yellow
Copy-Item -Recurse -Force "$PublishDir/*" $AppDir

# 4. satellite resource assemblies → languages/<culture>/
# 只有 **多文件发布** 才需要这一步:publish 会把 <culture>/ 子目录散在根下,而 v1.0.0 的
# 顶层目录约定要求语言资源在 languages/ 下(App.xaml.cs ResolveSatelliteAssemblyFromLanguagesDir
# 把 .NET 的默认查找路径重定向到这里)。
# 单文件发布(PublishSingleFile=true,现在的默认)会把 satellite DLL 一起 bundle 进 exe,
# publish 输出里**根本没有** <culture>/ 目录(实测),这一步就成了空转 —— 保留目录创建
# 反而留下一个空的 languages/。所以先探测:没有 culture 目录就跳过。
Write-Host "[4/8] Moving satellite resource assemblies to languages/..." -ForegroundColor Yellow
# v1.0.0.x:用户决策"删除 languages 里面除了中文和英文之外的其他语言" ——
# 只保留 zh* + en*(用户界面只显示中文/英文)。
# 注意 en 默认是 fallback culture,publish 输出通常没有 en/ 目录(直接走 default Resources)。
$KeepCultures = @("zh", "zh-CN", "zh-Hans", "zh-Hant", "en", "en-US")
$CultureDirs = @(Get-ChildItem -Path $AppDir -Directory | Where-Object {
    # 卫星 culture 子目录(BCP 47 形态):"zh" / "zh-CN" / "en-US" / "zh-Hans" / "zh-Hant"
    # — language(2 lowercase) + 可选 script([A-Z][a-z]{3},e.g. Hans/Hant/Cyrl)
    #   或 region(2 uppercase 或 3 digits,e.g. CN/TW/419)
    # 跳过非 culture 顶层目录(Embeded/ENVTemplate/assets 等)
    $_.Name -match '^[a-z]{2}(-[A-Z][a-z]{3}|-[A-Z]{2}|-[0-9]{3})?$'
})
if ($CultureDirs.Count -eq 0) {
    Write-Host "  no <culture>/ dirs in publish output — single-file bundle carries satellite DLLs; skipping" -ForegroundColor DarkGray
} else {
    $LanguagesDir = Join-Path $AppDir "languages"
    New-Item -ItemType Directory -Path $LanguagesDir -Force | Out-Null
    foreach ($cultureDir in $CultureDirs) {
        if ($KeepCultures -contains $cultureDir.Name) {
            # keep → move to languages/
            $targetDir = Join-Path $LanguagesDir $cultureDir.Name
            New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
            Get-ChildItem -Path $cultureDir.FullName -File | Move-Item -Destination $targetDir -Force
            Remove-Item -Path $cultureDir.FullName -Recurse -Force
            Write-Host "  moved $($cultureDir.Name)/ → languages/$($cultureDir.Name)/" -ForegroundColor DarkGray
        } else {
            # not in keep list → delete(避免 cs/de/es/fr/it/ja/ko/pl/pt-BR/ru/tr 污染顶层目录结构)
            $size = (Get-ChildItem $cultureDir.FullName -Recurse -File -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum
            Remove-Item -Path $cultureDir.FullName -Recurse -Force
            Write-Host ("  pruned culture: {0}/ ({1:N1} MB)" -f $cultureDir.Name, ($size/1MB))
        }
    }
}

# 5. 复制 portable Python(v1.0.0.x:python/ → Embeded/python/,跟 git-portable 同级)
# 用户原话"将 python 移动到 Embeded 目录下" — 顶级目录变干净,Python + git 都归到 Embeded/。
Write-Host "[5/8] Copying portable Python to Embeded/python/..." -ForegroundColor Yellow
if (-not (Test-Path "$Root/python")) {
    throw "portable python/ 目录不存在:需要在 venv 中跑过 comfy-mgr install 才能用 WPF 自检"
}
$EmbededDir = Join-Path $AppDir "Embeded"
New-Item -ItemType Directory -Path $EmbededDir -Force | Out-Null
Copy-Item -Recurse -Force "$Root/python" (Join-Path $EmbededDir "python")

# 5.5. v1.0.0.x (2026-09-05) T41+:prune Python 副本的明显冗余(保留全部 stdlib 子目录)。
# 理由:env-create 流程用 venv 创建 venv + pip install,需要 stdlib 完整可用(运行时 import)。
# 只删以下非 runtime 大件:test 套件 / IDE / 文档 / 缓存 / 3rd-party site-packages。
# 实测 162 MB → ~45 MB(节省 ~117 MB),`python -m venv` + `pip --version` 验证通过。
Write-Host "[5.5/8] Pruning Python redundant dirs (keep all stdlib)..." -ForegroundColor Yellow
$PythonDst = Join-Path $EmbededDir "python"
$PruneRedundant = @(
    # Lib/ 子目录(非 stdlib module,纯开发/测试/文档/缓存)
    "Lib/test",            # 60.9 MB - unit test 套件
    "Lib/__pycache__",     # 9.1 MB  - bytecode 缓存(首次运行自动重建)
    "Lib/site-packages",   # 17.8 MB - 3rd-party(venv 自管 site-packages)
    "Lib/idlelib",         # 4.5 MB  - IDLE IDE
    "Lib/unittest",        # 3.3 MB  - test framework(venv runtime 不用)
    "Lib/distutils",       # 2.6 MB  - deprecated(Python 3.12+ 移除)
    "Lib/tkinter",         # 2.1 MB  - GUI 工具包(venv 不用)
    "Lib/pydoc_data",      # 2.1 MB  - help 文档数据
    "Lib/lib2to3",         # 1.3 MB  - Python 2→3 converter(legacy)
    # 顶层目录
    "Doc",                 # 8.9 MB  - .chm 文档
    "tcl",                 # 6.7 MB  - Tcl/Tk 工具包(不用 tkinter GUI)
    "Scripts",             # 1.1 MB  - pre-built scripts(venv 内部自管)
    "include",             # 0.7 MB  - C headers(build extensions 用,runtime 不用)
    "Tools",               # 0.6 MB  - IDLE IDE
    "share"                # 0.4 MB  - locale data 备份
)
$SavedRedundant = 0
foreach ($sub in $PruneRedundant) {
    $p = Join-Path $PythonDst $sub
    if (Test-Path $p) {
        $size = (Get-ChildItem -Path $p -Recurse -File -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum
        Remove-Item -Recurse -Force $p -ErrorAction SilentlyContinue
        $SavedRedundant += $size
        Write-Host ("  pruned: $sub ({0:N1} MB)" -f ($size/1MB))
    }
}
Write-Host ("  total saved (redundant): {0:N1} MB" -f ($SavedRedundant/1MB))

# 6. git-portable:缺失则 fetch,再复制到 zip(v1.0.0:bin/ → Embeded/)
Write-Host "[6/8] Ensuring git-portable..." -ForegroundColor Yellow
if (-not (Test-Path "$Root/bin/git-portable/cmd/git.exe")) {
    Write-Host "  git-portable missing, fetching..." -ForegroundColor Yellow
    & "$Root/scripts/fetch_git_portable.ps1" -ProjectRoot $Root
    if ($LASTEXITCODE -ne 0) { throw "fetch_git_portable.ps1 failed" }
}
New-Item -ItemType Directory -Path (Join-Path $AppDir "Embeded") -Force | Out-Null
Copy-Item -Recurse -Force "$Root/bin/git-portable" (Join-Path $AppDir "Embeded/git-portable")

# 6.5: fetch ComfyUI source template(幂等)
# v1.0.0+:模板目录从 ComfyUI/ → ComfyUITemplate/(避免用户误以为是"已安装的 ComfyUI")
Write-Host "[6.5/8] Ensuring ComfyUI template..." -ForegroundColor Yellow
if (-not (Test-Path "$Root/ComfyUITemplate/main.py")) {
    Write-Host "  ComfyUI template missing, fetching..." -ForegroundColor Yellow
    & "$Root/scripts/fetch_comfyui_template.ps1" -ProjectRoot $Root
    if ($LASTEXITCODE -ne 0) { throw "fetch_comfyui_template.ps1 failed" }
}
if (-not (Test-Path (Join-Path $AppDir "ENVTemplate"))) {
    New-Item -ItemType Directory -Path (Join-Path $AppDir "ENVTemplate") -Force | Out-Null
}
# v1.0.0.x (2026-09-05):staging 默认只带 ComfyUI 模板,用户原话"默认情况下只提供comfyui 模板"。
# 之前 ENVTemplate/CogVideoX + Forge + HivisionIDPhotos + HunyuanVideo + OpenVoice 都带,体积大且用户用不上。
# 通过 /XF 文件 + /XD 目录排除 ComfyUI 之外的所有 template 子目录。
$RoboExcludeDirs = @("models", "output", "input", "__pycache__", "custom_nodes", "localnodes", "user", "temp", ".git")
# 优先级 1:dev 已有 ComfyUITemplate/ (user dev sync 过)
if (Test-Path (Join-Path $Root "ComfyUITemplate")) {
    $TemplateSource = Join-Path $Root "ComfyUITemplate"
    Write-Host "  using dev ComfyUITemplate/ as ENVTemplate source" -ForegroundColor DarkGray
}
# 优先级 2:dev ENVTemplate/ 里有 ComfyUI/ (旧 layout)
else {
    # 尝试 fetch (网络可能拦截) — 失败时容错不 throw,留空 ENVTemplate/ 让 wizard 提示
    $envTemplateComfyui = Join-Path $Root "ENVTemplate\ComfyUI"
    if (Test-Path (Join-Path $envTemplateComfyui "main.py")) {
        # 临时在 $Root 建 ComfyUITemplate 软链式拷贝点 → 走 robocopy 路径
        $linkDir = Join-Path $Root "_build_envtemplate_link"
        if (Test-Path $linkDir) { Remove-Item -Recurse -Force $linkDir }
        New-Item -ItemType Junction -Path $linkDir -Target $envTemplateComfyui | Out-Null
        $TemplateSource = $linkDir
        Write-Host "  using dev ENVTemplate/ComfyUI/ via junction" -ForegroundColor DarkGray
    } else {
        Write-Warning "  ENVTemplate source not found (no ComfyUITemplate/, no ENVTemplate/ComfyUI/main.py); skipping — wizard will report missing templates"
        $TemplateSource = $null
    }
}

if ($null -ne $TemplateSource -and (Test-Path $TemplateSource)) {
    # v1.0.0.x (2026-09-05):share layout ——
    # 用户原话"envtemplate 是模板文件目录 不是吧所有文件拷贝过来"。
    # 之前直接 mirror ComfyUI 源根到 ENVTemplate/ → 错的:
    #   - TemplatePathResolver.Resolve 期望 <SystemTemplateLibraryDir>/<Kind>/<LocalSourceDir>
    #     = <projectRoot>/ENVTemplate/ComfyUI/<files>
    #   - 模板 metadata 存 settings.Templates["ComfyUI"].LocalSourceDir
    #   - SystemTemplateLibraryDir 默认 = <projectRoot>/ENVTemplate
    #   - 所以 ComfyUI 源要拷到 <projectRoot>/ENVTemplate/ComfyUI/(share layout 嵌套 kind 子目录)
    # 修改:staging 拷到 ENVTemplate/ComfyUI/(目录名固定 "ComfyUI" = dev 默认 kind)
    $RoboExcludeFiles = @("*.pyc", "*.safetensors", "*.ckpt", "*.pt", "*.pth", "*.bin", "*.gguf")
    $EnvTemplateComfyuiDst = Join-Path $AppDir "ENVTemplate\ComfyUI"
    robocopy $TemplateSource $EnvTemplateComfyuiDst /MIR `
        /XD $RoboExcludeDirs `
        /XF $RoboExcludeFiles `
        /NJH /NJS /NDL /NFL /NC /NS | Out-Null
    # 🔴 robocopy 正常退出码 0-7(1=有复制、2=有额外项、3=1+2、4/5/6/7=需额外参数)。
    # >=8 才是真失败(8=部分文件失败、16=致命错误、≥16 更严重)。PowerShell 的
    # $ErrorActionPreference=Stop 对 native command **不生效**,不检查就会带着残缺的
    # ENVTemplate/ 继续打包,用户运行时才发现模板缺文件。
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy ENVTemplate failed (exit $LASTEXITCODE): $TemplateSource → $EnvTemplateComfyuiDst"
    }
    Write-Host "  ENVTemplate/ComfyUI synced (robocopy exit $LASTEXITCODE)" -ForegroundColor DarkGray
}

# 清理 junction 临时目录
$linkDir = Join-Path $Root "_build_envtemplate_link"
if (Test-Path $linkDir) { Remove-Item -Recurse -Force $linkDir }

# 7. 预填 catalog-cache.db(v1.0.0:data/ → Data/)
Write-Host "[7/8] Pre-filling catalog-cache.db..." -ForegroundColor Yellow
$AppDataDir = Join-Path $AppDir "Data"
New-Item -ItemType Directory -Path $AppDataDir -Force | Out-Null
$CatalogDb = Join-Path $AppDataDir "catalog-cache.db"
if (-not (Test-Path $CatalogDb) -or $env:REBUILD_CATALOG -eq "1") {
    # python 把进度写到 stderr,PowerShell native-command mode 会把 stderr 当 ErrorRecord
    # 在 $ErrorActionPreference=Stop 下第一条 stderr 行就终止脚本
    # 临时切到 Continue 避免触发 Stop,然后用 cmd.exe 调 python 完全绕过 PS error classification
    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    cmd.exe /c "python `"$Root/scripts/prefill_catalog_cache.py`" `"$CatalogDb`" 2>&1"
    $pyExit = $LASTEXITCODE
    $ErrorActionPreference = $prevPref
    # v1.0.0.x (2026-09-05) T41+:prefill 失败不 throw,只 log warning ——
    # 公司网络常拦截 github raw(ltdrdata catalog fetch)。用户决策"先不跑节点的 prefill":
    # 让 build 继续到 step 8 zip,空 catalog-cache.db 让 C# 启动时 live fetch。
    # 设 FORCE_PREFILL=1 才强制 fail-fast(默认 skip-on-error,继续 build)。
    if ($pyExit -ne 0) {
        if ($env:FORCE_PREFILL -eq "1") {
            throw "prefill_catalog_cache.py failed (exit $pyExit)"
        }
        Write-Warning "prefill_catalog_cache.py failed (exit $pyExit) — skipping catalog pre-fill (set FORCE_PREFILL=1 to fail-fast)"
        Write-Warning "  C# runtime will live-fetch catalog on startup; release zip still buildable."
        # Remove partial db if any so C# can recreate schema cleanly
        if (Test-Path $CatalogDb) { Remove-Item -Force $CatalogDb -ErrorAction SilentlyContinue }
    } else {
        Write-Host "  catalog-cache.db pre-filled" -ForegroundColor DarkGray
    }
} else {
    Write-Host "  catalog-cache.db exists, skipping (set REBUILD_CATALOG=1 to force)" -ForegroundColor DarkGray
}

# 7.5: v1.0.0 运行期 extras(README + uninstall + startmenu 快捷方式)
Write-Host "[7.5/8] Emitting extras..." -ForegroundColor Yellow
& "$Root/tools/build_release_extras.ps1" -AppDir $AppDir -Version $Version
if ($LASTEXITCODE -ne 0) { throw "build_release_extras.ps1 failed" }

# 7.6: v1.0.0 sidebar.inf seed — release 包内置 <exeDir>/config/sidebar.inf,
# 跟 ui-preferences.json 同目录(发布 seed,非用户可变)。用户编辑后重启生效。
# 仓库根 config/sidebar.inf 是单一 source-of-truth,csproj 也用它拷到 dev 输出。
Write-Host "[7.6/8] Seeding config/sidebar.inf..." -ForegroundColor Yellow
$AppConfigDir = Join-Path $AppDir "config"
New-Item -ItemType Directory -Path $AppConfigDir -Force | Out-Null
Copy-Item -Force "$Root/config/sidebar.inf" (Join-Path $AppConfigDir "sidebar.inf")

# 7.7: v1.0.0.x (2026-09-05) 创建必须存在的运行时目录 ——
# 用户原话"当前必须存在的路径:localnodes docs" + "还差一个 Logs 目录"
# + "globalnodesdir 中的目录是 nodes 当前 staging 目录也没有" ——
# localnodes/:本地常用节点批量源(EnvListVM.InstallLocalNodesCommand 复制从这里开始);
# docs/:运行时生成的 wiki / dashboard 数据(用户元数据存放点);
# logs/:SettingsDefaults.LogsSubdir(小写,与 Apply seed 的 Settings.LogDirectory 同源)。
#        AppLogger 会在此目录下再建 Logs/ 子目录写日志 —— 名字必须跟 Apply 一致,
#        否则 Settings.LogDirectory 指向 <root>/logs 但包里只有 <root>/Logs,启动即路径错位。
# Nodes/:globalnodesdir 默认指向的目录 — 全局 catalog 节点下载存储,
# SettingsDefaults.GlobalNodesSubdir = "Nodes"。
# 即使空也要建,避免首次启动运行时 mkdir fail。
# v1.0.0.x (2026-09-05):用户决策"节点太大,还是不要带好了,到时候直接安装"
# —— 不预装 ComfyUI-Manager(192 MB),用户首次运行通过 Catalog / Node 市场
# 下载安装。
# 注:Catalog 单节点下载目录(SettingsDefaults.LocalNodesSubdir = "LocalNodeDownloads")
# 不预建 —— App.xaml.cs 启动时 Directory.CreateDirectory 兜底。
Write-Host "[7.7/8] Creating required runtime dirs (localnodes, docs, logs, Nodes)..." -ForegroundColor Yellow
$RequiredDirs = @("localnodes", "docs", "logs", "Nodes")
foreach ($d in $RequiredDirs) {
    $dirPath = Join-Path $AppDir $d
    if (-not (Test-Path $dirPath)) {
        New-Item -ItemType Directory -Path $dirPath -Force | Out-Null
        Write-Host "  created: $d/"
    }
}

# 7.8: v1.0.0.x (2026-11-05) FirstRunWizard 触发保证 —— config/ 内绝不带 firstrun.inf。
# FirstRunDetector.IsFirstRun 以 <exeDir>/config/firstrun.inf 存在性为准:
# 文件不存在 → 首启动弹 6 步向导;存在 → 直接进主界面。
# 若发布包误带 firstrun.inf(例如从 dev config/ 或旧 staging 全量拷 config 时),
# 用户第一次运行就不会见到初始化向导(端口/路径设定全部跳过)——
# 这正是 2026-11-05 singlefilePublish 冒烟时踩过的坑:手工拷目录时把 firstrun.inf 带进去了。
$StaleFirstRunInf = Join-Path $AppConfigDir "firstrun.inf"
if (Test-Path $StaleFirstRunInf) {
    Remove-Item -Force $StaleFirstRunInf
    Write-Warning "  removed stale config/firstrun.inf (发布包不得预带,否则首启动向导不弹)"
} else {
    Write-Host "  config/firstrun.inf absent → FirstRunWizard will show on first launch" -ForegroundColor DarkGray
}
# 8. 顶层目录放 .gitkeep 占位,保证解压后所有顶层目录都在(用户目录结构 spec 完整)
#    Workflow/Envs/Models 是运行期自动创建的空目录
Write-Host "[8/8] Finalizing + compressing..." -ForegroundColor Yellow
Copy-Item -Force "$Root/README.md" $AppDir
if (Test-Path "$Root/LICENSE") { Copy-Item -Force "$Root/LICENSE" $AppDir }

# 顶层目录 placeholder(localnodes + docs + logs + Nodes 已在 step 7.7 创建,这里只放 .gitkeep 占位
# 保证解压后所有顶层目录都在 — 用户目录结构 spec 完整)
$topDirs = @("Workflow", "Envs", "Models", "localnodes", "docs", "logs", "Nodes")
foreach ($d in $topDirs) {
    $dir = Join-Path $AppDir $d
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    "" | Set-Content (Join-Path $dir ".gitkeep")
}

if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
# v1.0.0.x (2026-09-05):默认不产 zip ——
# 用户原话"不需要发布 zip,只发布 staging"。staging 目录可直接 double-click ComfyUI.Manager.exe 跑,
# 绿色软件发布不需要中间 zip(下载后还要 unzip,体验差)。
# 设 BUILD_ZIP=1 显式生成 zip(用于测试 zip 解压兼容性时)。
if ($env:BUILD_ZIP -eq "1") {
    Compress-Archive -Path "$AppDir/*" -DestinationPath $ZipPath -CompressionLevel Optimal
    $Size = (Get-Item $ZipPath).Length / 1MB
    Write-Host "✓ Built $ZipPath ($([math]::Round($Size, 1)) MB)" -ForegroundColor Green
    Write-Host "Unzip and run 'ComfyUIManagement\ComfyUI.Manager.exe' to test." -ForegroundColor Green
} else {
    Write-Host "  default no-zip mode (set BUILD_ZIP=1 to enable Compress-Archive)" -ForegroundColor DarkGray
    $Size = (Get-ChildItem $AppDir -Recurse -File | Measure-Object -Property Length -Sum).Sum / 1MB
    Write-Host "✓ Built $AppDir ($([math]::Round($Size, 1)) MB) — staging only (no zip)" -ForegroundColor Green
    Write-Host "Run 'ComfyUIManagement\ComfyUI.Manager.exe' directly." -ForegroundColor Green
}

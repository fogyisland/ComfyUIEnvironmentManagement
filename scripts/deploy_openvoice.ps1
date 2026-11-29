# scripts/deploy_openvoice.ps1
# v1.0.0.x (2026-11-29): OpenVoice 环境部署 + 验证(幂等,可重跑)。
#
# 背景:OpenVoice 是 MyShell 的零样本声音克隆 Gradio app,模板系统只负责
# clone 源码 + 建空 venv —— 它还需要三样模板系统不提供的东西:
#   1) torch(setup.py / requirements.txt 都不含 torch 本体)
#   2) checkpoints 权重(452MB,app 启动即加载,缺了立刻崩)
#   3) 正确的 cwd(env 根,因为 app 用相对路径 'checkpoints/...')
# 本脚本把这些固化成一步到位的部署,并在末尾做 HTTP 存活验证。
#
# 用法(从仓库根):
#   powershell -ExecutionPolicy Bypass -File scripts/deploy_openvoice.ps1
# 可选参数:
#   -SkipDownload      跳过权重下载(已下过)
#   -CpuOnly           强制 CPU torch(默认探测到 NVIDIA 就用 CUDA 12.1)
#   -LaunchAndExit     部署完启动 Gradio 并保持运行(默认只做 HTTP 探测后关闭)
#   -Port 7865         Gradio 端口(默认 7865,与模板默认一致)

param(
    [switch]$SkipDownload,
    [switch]$CpuOnly,
    [switch]$LaunchAndExit,
    [int]$Port = 7865
)

$ErrorActionPreference = "Stop"
$Root = (Resolve-Path "$PSScriptRoot/..").Path

# ---- 配置(与 TemplateConfigDefaults.OpenVoice + settings.inf 对齐)----
$TemplateSource = Join-Path $Root "ENVTemplate/OpenVoice"
$EnvsDir        = Join-Path $Root "Envs"
$EnvRoot        = Join-Path $EnvsDir "openvoice"
$VenvPython     = Join-Path $EnvRoot "venv/Scripts/python.exe"
$BasePython     = Join-Path $Root "Python/python.exe"      # 随包 3.10.6
$CheckpointsDir = Join-Path $EnvRoot "checkpoints"
$AppEntry       = Join-Path $EnvRoot "openvoice/openvoice_app.py"
$RepoId         = "myshell-ai/OpenVoice"
$LogDir         = Join-Path $Root "logs"

# 全局走 HF 镜像:huggingface.co 直连在本机超时。必须在顶部设置 ——
# 否则权重已下载走 skip 分支时不会设,app 内 wavmark 的 hf_hub_download 仍直连。
$env:HF_ENDPOINT = "https://hf-mirror.com"
$env:PYTHONIOENCODING = "utf-8"

function Write-Step($msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  [OK] $msg" -ForegroundColor Green }
function Write-Skip($msg) { Write-Host "  [SKIP] $msg" -ForegroundColor DarkGray }
# native python 的 stderr(traceback)在 $ErrorActionPreference=Stop 下会被 PS 当异常抛,
# 探测类调用必须用 cmd /c 包裹把 stderr 重定向掉,只看 exit code。
function Test-PyModule([string]$module) {
    cmd /c "`"$VenvPython`" -c `"import $module`" 1>nul 2>nul"
    return ($LASTEXITCODE -eq 0)
}
function Get-PyVersion([string]$module) {
    $o = cmd /c "`"$VenvPython`" -c `"import $module; print($module.__version__)`" 2>nul"
    return ($o | Select-Object -Last 1)
}
# pip 装包统一走 Start-Process:参数按数组逐个传(避免 cmd 把 >= / < 当重定向符),
# stdout/stderr 重定向到日志(避免 $ErrorActionPreference=Stop 把 pip warning 当异常)。
function Invoke-Pip([string[]]$PipArgs, [string]$WorkDir = "") {
    $out = Join-Path $LogDir "pip-out.log"
    $err = Join-Path $LogDir "pip-err.log"
    if (-not (Test-Path $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $VenvPython
    $psi.WorkingDirectory = if ($WorkDir) { $WorkDir } else { $Root }
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    # PS 5.1 是 .NET Framework,ProcessStartInfo 没有 ArgumentList —— 用 Arguments。
    # 不经 cmd.exe,所以 >= / < 只是普通字符(不会被当重定向符)。
    $quoted = @("-m", "pip") + $PipArgs | ForEach-Object {
        if ($_ -match '\s') { '"' + $_ + '"' } else { $_ }
    }
    $psi.Arguments = $quoted -join ' '
    $proc = [System.Diagnostics.Process]::Start($psi)
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()
    [System.IO.File]::WriteAllText($out, $stdoutTask.GetAwaiter().GetResult())
    [System.IO.File]::WriteAllText($err, $stderrTask.GetAwaiter().GetResult())
    if ($proc.ExitCode -ne 0) {
        Write-Host "  [pip 失败] stderr 尾部:" -ForegroundColor Red
        Get-Content $err -Tail 12 -ErrorAction SilentlyContinue
        throw "pip 退出码 $($proc.ExitCode)"
    }
}

if (-not (Test-Path $TemplateSource)) {
    throw "模板源码不存在: $TemplateSource —— 请先在模板管理页下载 OpenVoice 源码"
}
if (-not (Test-Path $BasePython)) {
    throw "基础 Python 不存在: $BasePython"
}

# ---- 1. env 根目录 + 源码复制(幂等)----
Write-Step "1. 准备 env 根目录"
if (-not (Test-Path $EnvRoot)) { New-Item -ItemType Directory -Path $EnvRoot -Force | Out-Null }
# 只复制缺失项,不覆盖用户已改的文件
Get-ChildItem -Path $TemplateSource -Force | ForEach-Object {
    $dst = Join-Path $EnvRoot $_.Name
    if (-not (Test-Path $dst)) {
        Copy-Item -LiteralPath $_.FullName -Destination $dst -Recurse -Force
    }
}
Write-Ok "env 根 = $EnvRoot"

# ---- 2. venv(幂等)----
Write-Step "2. venv"
if (-not (Test-Path $VenvPython)) {
    Write-Host "  创建 venv (python -m venv)..." -ForegroundColor Yellow
    & $BasePython -m venv (Join-Path $EnvRoot "venv")
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $VenvPython)) {
        throw "venv 创建失败"
    }
    Write-Ok "venv 已创建"
} else {
    Write-Skip "venv 已存在"
}
# 升级 pip
Invoke-Pip -PipArgs @("install", "--upgrade", "pip", "--quiet")
Write-Ok ("pip " + (& $VenvPython -m pip --version))

# ---- 3. torch(幂等)----
Write-Step "3. torch"
$torchOk = Test-PyModule "torch"
if ($torchOk) {
    Write-Skip ("torch 已安装: " + (Get-PyVersion "torch"))
} else {
    $hasGpu = $false
    if (-not $CpuOnly) {
        $smi = Get-Command nvidia-smi -ErrorAction SilentlyContinue
        if ($smi) { $hasGpu = $true }
    }
    if ($hasGpu) {
        Write-Host "  安装 torch CUDA 12.1 (~2.5GB)..." -ForegroundColor Yellow
        Invoke-Pip -PipArgs @("install", "torch", "torchaudio", "--index-url", "https://download.pytorch.org/whl/cu121", "--quiet")
    } else {
        Write-Host "  安装 torch CPU (~200MB)..." -ForegroundColor Yellow
        Invoke-Pip -PipArgs @("install", "torch", "torchaudio", "--index-url", "https://download.pytorch.org/whl/cpu", "--quiet")
    }
    if (-not (Test-PyModule "torch")) { throw "torch 安装失败" }
    Write-Ok ("torch 已安装: " + (Get-PyVersion "torch"))
}

# ---- 4. 依赖(幂等,修钉死版本)----
Write-Step "4. 依赖"
# requirements.txt 钉死 numpy==1.22.0 + gradio==3.48.0 —— 在 Py3.10 + 新 torch 下
# numpy 1.22 能用,但 gradio 3.48 太老且与新版 pydantic 冲突;这里装实际可用的组合。
# 核心:librosa / langid / gradio / eng_to_ipa / inflect / unidecode / pypinyin /
#       cn2an / jieba / pydub / faster-whisper / whisper-timestamped / wavmark
$coreModules = @("gradio", "langid", "librosa", "wavmark", "whisper_timestamped", "eng_to_ipa", "jieba", "unidecode", "faster_whisper")
$depsOk = $true
foreach ($m in $coreModules) { if (-not (Test-PyModule $m)) { $depsOk = $false; break } }
if ($depsOk) {
    Write-Skip "核心依赖已安装"
} else {
    Write-Host "  安装依赖(gradio 4.x + 核心包)..." -ForegroundColor Yellow
    # 实测修正(2026-11-29):
    #  - gradio 必须 3.48.0:app 用了 gr.Audio(info=...) 等 3.x 参数,4.x 已移除 → 启动崩
    #  - huggingface_hub<1:2.x 移除了 HfFolder,gradio 3.48 import 会崩
    #  - whisper_timestamped 依赖 openai-whisper 提供 'whisper' 模块
    #  - faster-whisper>=1.0:0.9.0 把 av 钉到无 Windows wheel 的旧版 → 源码编译失败
    #  - starlette/fastapi/pydantic 必须配成 gradio 3.48 同代:新版 starlette 的
    #    TemplateResponse 签名变了 → 页面 500 → gradio localhost 自检失败;
    #    新版 pydantic 的 FieldInfo 没有 in_ → fastapi 启动崩。
    $pkgs = @(
        "gradio==3.48.0", "huggingface_hub==0.26.5",
        "starlette==0.27.0", "fastapi==0.104.1", "pydantic==2.6.4", "librosa==0.9.1",
        "langid==1.1.6", "eng_to_ipa==0.0.2", "inflect==7.0.0",
        "unidecode==1.3.7", "pypinyin==0.50.0", "cn2an==0.5.22", "jieba==0.42.1",
        "pydub==0.25.1", "faster-whisper>=1.0,<2", "whisper-timestamped>=1.15,<2",
        "openai-whisper", "wavmark==0.0.3", "soundfile", "numpy<2"
    )
    Invoke-Pip -PipArgs (@("install", "--quiet") + $pkgs)

    # langid / eng_to_ipa / jieba 的 1.1.6 / 0.0.2 / 0.42.1 wheel 在 PyPI 上是坏的
    # (只有 dist-info + CLI,没有可 import 的模块)—— 强制从 sdist 重建。
    foreach ($broken in @("langid:1.1.6", "eng_to_ipa:0.0.2", "jieba:0.42.1")) {
        $nm, $ver = $broken.Split(":")
        if (-not (Test-PyModule $nm)) {
            Write-Host "  修复坏 wheel: $nm $ver (从源码重建)..." -ForegroundColor Yellow
            Invoke-Pip -PipArgs @("install", "--force-reinstall", "--no-deps",
                "--no-binary", $nm, "--no-cache-dir", "$nm==$ver")
        }
    }

    $depsOk = $true
    foreach ($m in $coreModules) { if (-not (Test-PyModule $m)) { $depsOk = $false; break } }
    if (-not $depsOk) { throw "依赖安装失败" }
    Write-Ok "依赖已安装"
}
# pip install -e .(让 openvoice 包可 import)
if (-not (Test-PyModule "openvoice")) {
    Write-Host "  pip install -e . (让 openvoice 可 import)..." -ForegroundColor Yellow
    Invoke-Pip -PipArgs @("install", "-e", ".", "--no-deps", "--quiet") -WorkDir $EnvRoot
}
Write-Ok "源码包已注册"

# ---- 5. 权重(幂等,~452MB)----
Write-Step "5. 权重(checkpoints)"
$enCkpt = Join-Path $CheckpointsDir "base_speakers/EN/checkpoint.pth"
$zhCkpt = Join-Path $CheckpointsDir "base_speakers/ZH/checkpoint.pth"
$cvCkpt = Join-Path $CheckpointsDir "converter/checkpoint.pth"
if ((Test-Path $enCkpt) -and (Test-Path $zhCkpt) -and (Test-Path $cvCkpt)) {
    Write-Skip "权重已存在"
} elseif ($SkipDownload) {
    throw "权重缺失但指定了 -SkipDownload"
} else {
    Write-Host "  从 HuggingFace 下载 $RepoId 的 checkpoints (~452MB)..." -ForegroundColor Yellow
    if (-not (Get-Command huggingface-cli -ErrorAction SilentlyContinue)) {
        Invoke-Pip -PipArgs @("install", "huggingface_hub[cli]", "--quiet")
    }
    # huggingface.co 直连在本机超时 —— 走 hf-mirror.com 镜像(实测可达)。
    $env:HF_ENDPOINT = "https://hf-mirror.com"
    # 新版 hub CLI 命令是 `hf download`;第二个位置参数是文件名而非子目录,
    # 必须用 --include 过滤。GBK 控制台编码会崩在 ⚠ 字符上 → PYTHONIOENCODING=utf-8。
    # stderr 里有 requests 依赖 warning,用 cmd /c 重定向避免被当作异常。
    $env:PYTHONIOENCODING = "utf-8"
    $hfOut = Join-Path $LogDir "hf-download.out"
    $hfErr = Join-Path $LogDir "hf-download.err"
    cmd /c "hf download $RepoId --local-dir `"$EnvRoot`" --include `"checkpoints/*`" 1>`"$hfOut`" 2>`"$hfErr`""
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  [HF 下载失败] stderr 尾部:" -ForegroundColor Red
        Get-Content $hfErr -Tail 12 -ErrorAction SilentlyContinue
        throw "权重下载失败(退出码 $LASTEXITCODE)"
    }
    if (-not (Test-Path $enCkpt)) { throw "权重下载失败:EN checkpoint 不存在" }
    Write-Ok "权重已下载到 $CheckpointsDir"
}

# wavmark 在 app 启动时会从 HF 拉一个水印模型(直连 huggingface.co 超时)——
# 先走镜像预下载到 hub 缓存,启动即可离线命中。
Write-Step "5.5 wavmark 水印模型"
$wavmarkFile = "step59000_snr39.99_pesq4.35_BERP_none0.30_mean1.81_std1.81.model.pkl"
$cached = Join-Path $env:USERPROFILE ".cache\huggingface\hub\models--M4869--WavMark"
if (Test-Path $cached) {
    Write-Skip "wavmark 模型已在缓存"
} else {
    Write-Host "  预下载 wavmark 模型到 HF 缓存..." -ForegroundColor Yellow
    $wmOut = Join-Path $LogDir "wavmark.out"
    $wmErr = Join-Path $LogDir "wavmark.err"
    $pyCmd = "from huggingface_hub import hf_hub_download; hf_hub_download('M4869/WavMark', '$wavmarkFile')"
    cmd /c "`"$VenvPython`" -c `"$pyCmd`" 1>`"$wmOut`" 2>`"$wmErr`""
    if ($LASTEXITCODE -ne 0) {
        Get-Content $wmErr -Tail 10 -ErrorAction SilentlyContinue
        throw "wavmark 模型预下载失败"
    }
    Write-Ok "wavmark 模型已缓存"
}

# ---- 6. 启动验证 ----
Write-Step "6. 启动验证"
Push-Location $EnvRoot
try {
    $env:GRADIO_SERVER_PORT = "$Port"
    # gradio 3.48 的 localhost 自检走 requests,系统代理(127.0.0.1:10808,常没在跑)
    # 会让 127.0.0.1 探测失败并误报 "share=True required"。权重已在本地,清掉代理即可。
    $env:HTTP_PROXY = ""; $env:HTTPS_PROXY = ""; $env:ALL_PROXY = ""
    $env:http_proxy = ""; $env:https_proxy = ""; $env:all_proxy = ""
    $env:NO_PROXY = "*"; $env:no_proxy = "*"
    $logOut = Join-Path $LogDir "openvoice-launch.out"
    $logErr = Join-Path $LogDir "openvoice-launch.err"
    if (-not (Test-Path $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }
    $proc = Start-Process -FilePath $VenvPython `
        -ArgumentList @((Join-Path $EnvRoot "openvoice/openvoice_app.py")) `
        -WorkingDirectory $EnvRoot -PassThru `
        -RedirectStandardOutput $logOut -RedirectStandardError $logErr -WindowStyle Hidden
    Write-Host "  已启动 pid=$($proc.Id),等待 Gradio 就绪(最多 120s)..." -ForegroundColor Yellow

    $ready = $false
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        if ($proc.HasExited) { break }
        try {
            $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/" -TimeoutSec 3 -UseBasicParsing
            if ($r.StatusCode -eq 200) { $ready = $true; break }
        } catch { }
        Start-Sleep -Seconds 2
    }

    if ($ready) {
        Write-Ok "Gradio UI 可达: http://127.0.0.1:$Port/  (HTTP 200)"
        Write-Host "  日志: $logOut / $logErr" -ForegroundColor DarkGray
    } else {
        Write-Host "  [FAIL] Gradio 未就绪 —— 日志尾部:" -ForegroundColor Red
        if (Test-Path $logErr) { Get-Content $logErr -Tail 30 }
        if (Test-Path $logOut) { Get-Content $logOut -Tail 15 }
        if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
        throw "OpenVoice 启动验证失败"
    }

    if (-not $LaunchAndExit) {
        # 探活成功 → 关掉进程(验证模式)
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Write-Ok "验证完成,已关闭测试进程(用 -LaunchAndExit 保持运行)"
    } else {
        Write-Ok "保持运行: pid=$($proc.Id)  http://127.0.0.1:$Port/"
    }
} finally { Pop-Location }

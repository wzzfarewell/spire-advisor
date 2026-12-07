<#
Start the SpireAdvisor local TCP inference server on Windows.
Auto-discovers *.pt checkpoints in ..\models\ (and auto-switches between character models when multiple are present)
unless -Ckpt or -Model is passed.
Creates ~/.spireadvisor/venv (or isolated ~/.spireadvisor/py311 portable Python 3.11 if Python is missing)
and installs torch + numpy on first run.

Usage:
    powershell -NoProfile -ExecutionPolicy Bypass -File server\start_server.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File server\start_server.ps1 -Model silent
    powershell -NoProfile -ExecutionPolicy Bypass -File server\start_server.ps1 -Model defect
    powershell -NoProfile -ExecutionPolicy Bypass -File server\start_server.ps1 -Ckpt models\silent-19m-ema.pt -Device auto
#>
param(
    [string]$Ckpt = "",
    [string]$Model = "auto",
    [string]$ModelsDir = "",
    [string]$ExtraModelsDirs = "",
    [string]$VocabDir = "",
    [int]$Port = 47800,
    [string]$Device = "auto",
    [ValidateSet("ema", "online")][string]$Weights = "ema",
    [string]$Bind = "127.0.0.1",
    [ValidateSet("ckpt", "free", "mask", "teach")][string]$RulesMode = "ckpt",
    [switch]$NoUxGuard,
    [switch]$NoAutoSwitch,
    [int]$ParentPid = 0,
    [string]$Log = "",
    [string]$Python = ""
)

$ErrorActionPreference = "Stop"

# Ensure Unicode output & Python UTF-8/unbuffered mode across CP936/CP437/CP65001 and redirected pipes.
$env:PYTHONUTF8 = "1"
$env:PYTHONUNBUFFERED = "1"
$utf8Out = New-Object System.Text.UTF8Encoding($false)
$OutputEncoding = $utf8Out
try {
    [Console]::OutputEncoding = $utf8Out
} catch {
    # Non-interactive or redirected host without console handle: safe to ignore.
}

$serverDir = $PSScriptRoot
$repoDir = (Resolve-Path -LiteralPath (Join-Path $serverDir "..")).Path
$serverPy = Join-Path $serverDir "advisor_server.py"
$reqTxt = Join-Path $serverDir "requirements.txt"

$verLabel = "v1.7.4 / STS2 v0.114.0"
foreach ($candManifest in @(
    (Join-Path $repoDir "SpireAdvisor.json"),
    (Join-Path $repoDir "mod\SpireAdvisor\SpireAdvisor.json"),
    (Join-Path $repoDir "mod\SpireAdvisor.json")
)) {
    if (Test-Path -LiteralPath $candManifest) {
        try {
            $mObj = Get-Content -LiteralPath $candManifest -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($mObj.version -and $mObj.min_game_version) {
                $verLabel = "v$($mObj.version) / STS2 v$($mObj.min_game_version)"
                break
            }
        } catch {}
    }
}

$modeDesc = switch ($Model.ToLowerInvariant()) {
    "auto"        { "自动扫描 models\ 下的 .pt 权重并按角色自动热切换" }
    "silent"      { "仅使用静默猎手 (Silent) 权重" }
    "defect"      { "仅使用故障机器人 (Defect) 权重" }
    "ironclad"    { "仅使用铁甲战士 (Ironclad) 权重" }
    "regent"      { "仅使用储君 (Regent) 权重" }
    "necrobinder" { "仅使用亡灵契约师 (Necrobinder) 权重" }
    "necro"       { "仅使用亡灵契约师 (Necrobinder) 权重" }
    "fool"        { "仅使用愚者 (Fool) 权重" }
    default       { "指定模型选择器: $Model" }
}
if ($Ckpt) { $modeDesc = "指定权重文件: $Ckpt" }

try {
    $Host.UI.RawUI.WindowTitle = "SpireAdvisor 推理服务 ($modeDesc)"
} catch {}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  SpireAdvisor 本地 AI 推理服务 ($verLabel)" -ForegroundColor Cyan
Write-Host "  模式：$modeDesc"
Write-Host "  首次运行会自动准备 Python 环境并安装 torch/numpy，请耐心等待。"
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ""

if (-not (Test-Path -LiteralPath $serverPy)) {
    Write-Host "[错误] 未找到服务端主程序: $serverPy" -ForegroundColor Red
    Write-Host "       请确认已完整解压压缩包（不要直接在压缩软件内双击运行）。" -ForegroundColor Yellow
    exit 2
}

if (-not $VocabDir) {
    if ($env:SPIREADVISOR_VOCAB_DIR) { $VocabDir = $env:SPIREADVISOR_VOCAB_DIR }
    else { $VocabDir = Join-Path $repoDir "vocab" }
}

if (-not $ModelsDir) {
    if ($env:SPIREADVISOR_MODELS_DIR) { $ModelsDir = $env:SPIREADVISOR_MODELS_DIR }
    else { $ModelsDir = Join-Path $repoDir "models" }
}

if (-not $Ckpt -and $env:SPIREADVISOR_CKPT) {
    $Ckpt = $env:SPIREADVISOR_CKPT
}

if ($Ckpt) {
    if (-not (Test-Path -LiteralPath $Ckpt)) {
        Write-Host "[SA_STAGE] NO_MODELS"
        Write-Host "[错误] 指定的权重文件不存在: $Ckpt" -ForegroundColor Red
        exit 2
    }
} else {
    $extraDirList = @($ExtraModelsDirs -split [IO.Path]::PathSeparator | Where-Object { $_ -and $_.Trim().Length -gt 0 } | ForEach-Object { $_.Trim() })
    $allModelDirs = @($ModelsDir) + $extraDirList
    $pts = @()
    foreach ($md in $allModelDirs) {
        $pts += @(Get-ChildItem -LiteralPath $md -Filter "*.pt" -File -ErrorAction SilentlyContinue)
    }
    $pts = @($pts | Sort-Object Name)
    if ($pts.Count -eq 0) {
        Write-Host "[SA_STAGE] NO_MODELS"
        Write-Host "[提示] 未在 models\ 目录中找到任何 .pt 模型权重文件！" -ForegroundColor Yellow
        Write-Host "  目录位置: $ModelsDir"
        Write-Host "  请从 GitHub Release 下载 .pt 权重： https://github.com/YuuLuo/spirenet/releases"
        Write-Host "  （支持全 6 角色 19M EMA 新权重及 v2.0 权重：Ironclad / Silent / Defect / Regent / Necrobinder / Fool，同一角色只放一个文件），"
        Write-Host "  直接放入上面的 models\ 文件夹中（支持同时放多个角色权重，会自动识别切换），"
        Write-Host "  然后重新双击【启动推理服务.bat】即可。"
        Write-Host ""
        [Console]::Error.WriteLine("No .pt model checkpoint found in $ModelsDir. Download weights from https://github.com/YuuLuo/spirenet/releases and place the .pt file(s) in models\, or pass -Ckpt <path>.")
        exit 2
    }
    if ($Model -and $Model.ToLowerInvariant() -ne "auto") {
        $sel = $Model.ToLowerInvariant()
        $matched = @($pts | Where-Object {
            $n = $_.Name.ToLowerInvariant()
            if ($sel -eq "silent") { $n -match "silent|s25|s34|s35" }
            elseif ($sel -eq "defect") { $n -match "defect|robot" }
            elseif ($sel -eq "ironclad") { $n -match "ironclad|s49|warrior" }
            elseif ($sel -eq "regent") { $n -match "regent" }
            elseif ($sel -eq "necrobinder" -or $sel -eq "necro") { $n -match "necrobinder|necro" }
            elseif ($sel -eq "fool") { $n -match "fool|s44" }
            else { $n.Contains($sel) }
        })
        if ($matched.Count -eq 0) {
            Write-Host "[SA_STAGE] NO_MODELS"
            Write-Host "[提示] 未在 models\ 目录中找到匹配 '$Model' 的 .pt 模型权重文件！" -ForegroundColor Yellow
            Write-Host "  目录位置: $ModelsDir"
            Write-Host ("  当前目录中的权重: " + (($pts | ForEach-Object { $_.Name }) -join ", "))
            Write-Host "  请放入对应的 .pt 权重，或直接双击【启动推理服务.bat】自动识别。"
            Write-Host ""
            exit 2
        }
    }
}

function Invoke-Native {
    param(
        [string]$Exe,
        [string[]]$Arguments
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        & $Exe @Arguments | Out-Host
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
}

function Invoke-NativeQuiet {
    param(
        [string]$Exe,
        [string[]]$Arguments
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $null = & $Exe @Arguments 2>&1
        return $LASTEXITCODE
    } catch {
        return 1
    } finally {
        $ErrorActionPreference = $prev
    }
}

function Enter-BootstrapLock {
    param(
        [string]$HomeRoot,
        [int]$TimeoutSec = 180
    )
    New-Item -ItemType Directory -Force -Path $HomeRoot | Out-Null
    $lockPath = Join-Path $HomeRoot ".bootstrap.lock"
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSec)
    $loggedWait = $false
    while ($true) {
        try {
            $fs = New-Object System.IO.FileStream(
                $lockPath,
                [System.IO.FileMode]::OpenOrCreate,
                [System.IO.FileAccess]::ReadWrite,
                [System.IO.FileShare]::None
            )
            try {
                $fs.SetLength(0)
                $infoBytes = [System.Text.Encoding]::UTF8.GetBytes("pid=$PID time=$([DateTime]::UtcNow.ToString('o'))`n")
                $fs.Write($infoBytes, 0, $infoBytes.Length)
                $fs.Flush()
            } catch {}
            return $fs
        } catch [System.IO.IOException] {
            if ([DateTime]::UtcNow -ge $deadline) {
                Write-Host "[警告] 等待环境初始化锁超时 (${TimeoutSec}s)，继续尝试: $lockPath" -ForegroundColor Yellow
                return $null
            }
            if (-not $loggedWait) {
                Write-Host "[提示] 检测到另一个 SpireAdvisor 实例正在初始化 Python 环境，等待其完成..." -ForegroundColor Yellow
                $loggedWait = $true
            }
            Start-Sleep -Milliseconds 500
        }
    }
}

function Exit-BootstrapLock {
    param([System.IO.FileStream]$LockStream)
    if ($null -ne $LockStream) {
        try { $LockStream.Dispose() } catch {}
    }
}

function Test-IsWindowsStoreStub {
    param([string]$PathStr)
    if (-not $PathStr) { return $true }
    return ($PathStr -match "(?i)\\Microsoft\\WindowsApps\\")
}

function Test-PythonSupportsVenv {
    param([string[]]$CmdParts)
    if (-not $CmdParts -or $CmdParts.Count -eq 0) { return $false }
    $exe = $CmdParts[0]
    if ((Test-IsWindowsStoreStub $exe) -or (-not (Test-Path -LiteralPath $exe))) { return $false }
    $argsList = @()
    if ($CmdParts.Count -gt 1) { $argsList += $CmdParts[1..($CmdParts.Count - 1)] }
    $argsList += @("-X", "utf8", "-u", "-c", "import sys, struct, venv, ssl; v = sys.version_info[:2]; raise SystemExit(0 if (struct.calcsize('P') == 8 and (3, 10) <= v <= (3, 13)) else 1)")
    return ((Invoke-NativeQuiet -Exe $exe -Arguments $argsList) -eq 0)
}

function Test-PythonEnvHealthy {
    param(
        [string]$PyExe,
        [switch]$RequireWheelRange
    )
    if (-not (Test-Path -LiteralPath $PyExe)) { return $false }
    $check = if ($RequireWheelRange) {
        "import sys, struct, ssl, pip; v = sys.version_info[:2]; raise SystemExit(0 if (struct.calcsize('P') == 8 and (3, 10) <= v <= (3, 13)) else 1)"
    } else {
        "import sys, struct, ssl, pip; raise SystemExit(0 if (struct.calcsize('P') == 8 and sys.version_info >= (3, 10)) else 1)"
    }
    return ((Invoke-NativeQuiet -Exe $PyExe -Arguments @("-X", "utf8", "-u", "-c", $check)) -eq 0)
}

function Test-PythonHasDeps {
    param([string]$PyExe)
    if (-not (Test-Path -LiteralPath $PyExe)) { return $false }
    return ((Invoke-NativeQuiet -Exe $PyExe -Arguments @("-X", "utf8", "-u", "-c", "import sys, torch, numpy; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)")) -eq 0)
}

function Get-RequirementsHash {
    param([string]$ReqFile)
    if (Test-Path -LiteralPath $ReqFile) {
        try { return (Get-FileHash -Algorithm SHA256 -LiteralPath $ReqFile).Hash.ToLowerInvariant() } catch {}
    }
    return "unknown"
}

function Get-DepsSentinelPath {
    param([string]$PyExe)
    $pyParent = Split-Path -Parent $PyExe
    if ((Split-Path -Leaf $pyParent) -ieq "Scripts") {
        $envRoot = Split-Path -Parent $pyParent
    } else {
        $envRoot = $pyParent
    }
    return (Join-Path $envRoot ".deps_ready")
}

function Write-DepsSentinel {
    param([string]$PyExe, [string]$ReqFile)
    try {
        $sentinel = Get-DepsSentinelPath -PyExe $PyExe
        $hash = Get-RequirementsHash -ReqFile $ReqFile
        [IO.File]::WriteAllText($sentinel, $hash + "`n", $utf8Out)
    } catch {}
}

function Test-EnvDepsReady {
    param([string]$PyExe, [string]$ReqFile)
    if (-not (Test-PythonHasDeps -PyExe $PyExe)) { return $false }
    $sentinel = Get-DepsSentinelPath -PyExe $PyExe
    $wantHash = Get-RequirementsHash -ReqFile $ReqFile
    if (Test-Path -LiteralPath $sentinel) {
        try {
            $gotHash = (Get-Content -LiteralPath $sentinel -Raw -Encoding UTF8).Trim()
            if ($gotHash -eq $wantHash) { return $true }
            return $false
        } catch {
            return $false
        }
    }
    # Upgrade path from older installs without sentinel: deps verified healthy, record sentinel now.
    Write-DepsSentinel -PyExe $PyExe -ReqFile $ReqFile
    return $true
}

function Clear-PipEnvOverrides {
    Remove-Item Env:PIP_REQUIRE_VIRTUALENV -ErrorAction SilentlyContinue
    Remove-Item Env:PIP_USER -ErrorAction SilentlyContinue
    Remove-Item Env:PIP_CONFIG_FILE -ErrorAction SilentlyContinue
}

function Find-BasePython {
    $pyLauncher = Join-Path $env:SystemRoot "py.exe"
    if (Test-Path -LiteralPath $pyLauncher) {
        # Prefer Python 3.11 / 3.12 / 3.10 / 3.13 (best 64-bit PyTorch wheel coverage), then generic -3.
        foreach ($tag in @("-3.11", "-3.12", "-3.10", "-3.13", "-3")) {
            if (Test-PythonSupportsVenv @($pyLauncher, $tag)) {
                return ,@($pyLauncher, $tag)
            }
        }
    }

    foreach ($cmdName in @("python", "python3")) {
        $cmds = @(Get-Command $cmdName -All -CommandType Application -ErrorAction SilentlyContinue)
        foreach ($c in $cmds) {
            if ($c.Source -and (Test-PythonSupportsVenv @($c.Source))) {
                return ,@($c.Source)
            }
        }
    }

    # Also probe standard Windows Python installation directories (for users who did not check "Add to PATH").
    $probeGlobs = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Python\Python3*\python.exe"),
        "C:\Python3*\python.exe",
        (Join-Path $env:ProgramFiles "Python3*\python.exe")
    )
    $foundPaths = @()
    foreach ($glob in $probeGlobs) {
        $foundPaths += @(Get-Item -Path $glob -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | ForEach-Object { $_.FullName })
    }
    foreach ($p in $foundPaths) {
        if (Test-PythonSupportsVenv @($p)) {
            return ,@($p)
        }
    }
    return $null
}

function Install-PortablePython {
    param([string]$BaseDir)
    $pyDir = Join-Path $BaseDir "py311"
    $pyExe = Join-Path $pyDir "python.exe"
    if (Test-PythonEnvHealthy -PyExe $pyExe) {
        return $pyExe
    }

    Write-Host "[SA_STAGE] INSTALLING_PYTHON"
    Write-Host "[安装] 未检测到可用的本机 Python 3.10~3.13 (64位)，正在自动下载绿色便携版 Python 3.11（约 11 MB，免安装不改系统）..." -ForegroundColor Cyan

    New-Item -ItemType Directory -Force -Path $BaseDir | Out-Null
    $urls = @(
        "https://mirrors.huaweicloud.com/python/3.11.9/python-3.11.9-embed-amd64.zip",
        "https://mirrors.aliyun.com/python-release/windows/python-3.11.9-embed-amd64.zip",
        "https://www.python.org/ftp/python/3.11.9/python-3.11.9-embed-amd64.zip"
    )
    # Official python.org SHA-256 for python-3.11.9-embed-amd64.zip (verified against release sigstore bundle)
    $expectedPySha256 = "009d6bf7e3b2ddca3d784fa09f90fe54336d5b60f0e0f305c37f400bf83cfd3b"

    $tmpArchive = Join-Path $BaseDir "_portable_python.zip"
    $tmpExtract = Join-Path $BaseDir "_portable_extract"
    Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue

    $curlExe = Join-Path $env:SystemRoot "System32\curl.exe"
    $downloaded = $false
    foreach ($u in $urls) {
        Write-Host "  [下载] $u" -ForegroundColor DarkGray
        $gotFile = $false
        if (Test-Path -LiteralPath $curlExe) {
            try {
                $rc = Invoke-Native -Exe $curlExe -Arguments @("-fsSL", "--ssl-no-revoke", "--retry", "1", "--connect-timeout", "10", "--speed-limit", "65536", "--speed-time", "10", "--max-time", "120", "-o", $tmpArchive, $u)
                if ($rc -eq 0 -and (Test-Path -LiteralPath $tmpArchive) -and ((Get-Item -LiteralPath $tmpArchive).Length -gt 8000000)) {
                    $gotFile = $true
                }
            } catch {
                Write-Host "  [提示] curl 下载失败，尝试 Invoke-WebRequest 回退: $($_.Exception.Message)" -ForegroundColor Yellow
            }
            if (-not $gotFile) {
                Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue
            }
        }

        if (-not $gotFile) {
            try {
                $prevProg = $ProgressPreference
                $ProgressPreference = 'SilentlyContinue'
                try {
                    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
                    Invoke-WebRequest -Uri $u -OutFile $tmpArchive -UseBasicParsing -TimeoutSec 90
                } finally {
                    $ProgressPreference = $prevProg
                }
                if ((Test-Path -LiteralPath $tmpArchive) -and ((Get-Item -LiteralPath $tmpArchive).Length -gt 8000000)) {
                    $gotFile = $true
                }
            } catch {
                Write-Host "  [提示] 下载源失败，尝试下一个镜像: $($_.Exception.Message)" -ForegroundColor Yellow
            }
        }

        if ($gotFile) {
            $actualSha = ""
            try {
                $actualSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $tmpArchive).Hash.ToLowerInvariant()
            } catch {}
            if ($actualSha -eq $expectedPySha256) {
                $downloaded = $true
                break
            }
            Write-Host "  [警告] 便携版 Python SHA-256 校验不匹配（期望 $($expectedPySha256.Substring(0, 16))...，实际 $actualSha），已删除并切换下一个镜像..." -ForegroundColor Yellow
        }
        Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue
    }

    if (-not $downloaded) {
        Write-Host "[警告] 自动下载便携版 Python 失败（可能网络受限）。" -ForegroundColor Yellow
        return $null
    }

    New-Item -ItemType Directory -Force -Path $tmpExtract | Out-Null
    Write-Host "[安装] 正在解压绿色便携版 Python 3.11..." -ForegroundColor Cyan
    try {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($tmpArchive, $tmpExtract)
    } catch {
        Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "[警告] 解压便携版 Python 失败: $($_.Exception.Message)" -ForegroundColor Yellow
        return $null
    }
    Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue

    # Enable Lib\site-packages & site.main() explicitly in embeddable Python (python311._pth)
    $pthFile = Join-Path $tmpExtract "python311._pth"
    $pthContent = @("python311.zip", ".", "Lib\site-packages", "import site")
    [IO.File]::WriteAllLines($pthFile, $pthContent, [System.Text.Encoding]::ASCII)
    New-Item -ItemType Directory -Force -Path (Join-Path $tmpExtract "Lib\site-packages") | Out-Null

    $stagedPyExe = Join-Path $tmpExtract "python.exe"
    if (-not (Test-Path -LiteralPath $stagedPyExe)) {
        Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue
        return $null
    }

    # Bootstrap pip cleanly directly from PyPI wheel mirrors (zero dependency on bootstrap.pypa.io;
    # extracts pure-Python py3-none-any.whl directly into Lib\site-packages and respects data-requires-python)
    Write-Host "[安装] 正在初始化独立 pip..." -ForegroundColor Cyan
    $bootScript = Join-Path $tmpExtract "_bootstrap_pip.py"
    @'
import hashlib, html, re, sys, urllib.parse, urllib.request, zipfile
from html.parser import HTMLParser
from pathlib import Path

UA = "SpireAdvisor/1.7"
mirrors = [
    "https://mirrors.aliyun.com/pypi/simple/pip/",
    "https://mirrors.cloud.tencent.com/pypi/simple/pip/",
    "https://pypi.org/simple/pip/",
]
whl_path = Path(sys.argv[1])
site_pkgs = Path(sys.argv[2])
site_pkgs.mkdir(parents=True, exist_ok=True)
cur_ver = sys.version_info[:3]

def parse_ver(s: str):
    parts = [int(x) for x in s.split(".") if x.isdigit()]
    while len(parts) < 3:
        parts.append(0)
    return tuple(parts[:3])

def satisfies_requires_python(spec: str) -> bool:
    if not spec or not spec.strip():
        return True
    for raw_clause in html.unescape(spec).split(","):
        clause = raw_clause.strip()
        if not clause:
            continue
        m = re.match(r"^(>=|<=|!=|==|~=|>|<)\s*(\d+(?:\.\d+)*)(\.\*)?$", clause)
        if not m:
            continue
        op, ver_s, wild = m.groups()
        v = parse_ver(ver_s)
        prefix_len = len(ver_s.split("."))
        if op == ">=":
            if cur_ver < v: return False
        elif op == ">":
            if cur_ver <= v: return False
        elif op == "<=":
            if cur_ver > v: return False
        elif op == "<":
            if cur_ver >= v: return False
        elif op == "==":
            if wild:
                if cur_ver[:prefix_len] != v[:prefix_len]: return False
            else:
                if cur_ver != v: return False
        elif op == "!=":
            if wild:
                if cur_ver[:prefix_len] == v[:prefix_len]: return False
            else:
                if cur_ver == v: return False
        elif op == "~=":
            if cur_ver < v: return False
            if prefix_len >= 2 and cur_ver[:prefix_len - 1] != v[:prefix_len - 1]: return False
    return True

class WheelLinkParser(HTMLParser):
    def __init__(self):
        super().__init__()
        self.links = []
    def handle_starttag(self, tag, attrs):
        if tag.lower() != "a":
            return
        d = {k.lower(): (v or "") for k, v in attrs}
        if "data-yanked" in d:
            return
        href = d.get("href", "").strip()
        raw_url, _, frag = href.partition("#")
        if not re.search(r"(?:^|/)pip-\d+(?:\.\d+)*-py3-none-any\.whl$", raw_url):
            return
        m_sha = re.search(r"(?:^|&)sha256=([0-9a-fA-F]{64})(?:&|$)", frag)
        if not m_sha:
            return
        self.links.append((raw_url, d.get("data-requires-python", ""), m_sha.group(1).lower()))

def ver_key(item):
    m = re.search(r"pip-(\d+(?:\.\d+)*)-py3-none-any\.whl$", item[0])
    return tuple(int(x) for x in m.group(1).split(".")) if m else ()

site_root = site_pkgs.resolve()
for base in mirrors:
    try:
        req = urllib.request.Request(base, headers={"User-Agent": UA})
        with urllib.request.urlopen(req, timeout=15) as r:
            body = r.read().decode("utf-8", errors="replace")
        parser = WheelLinkParser()
        parser.feed(body)
        if not parser.links:
            print(f"pip mirror {base} has no hashed pip wheel links; trying next mirror", flush=True)
            continue
        compat = [item for item in parser.links if satisfies_requires_python(item[1])]
        pool = compat if compat else parser.links
        raw_url, _, expected_sha = max(pool, key=ver_key)
        full_url = urllib.parse.urljoin(base, raw_url)
        with urllib.request.urlopen(urllib.request.Request(full_url, headers={"User-Agent": UA}), timeout=60) as wr:
            data = wr.read()
        actual_sha = hashlib.sha256(data).hexdigest().lower()
        if actual_sha != expected_sha:
            print(f"pip mirror {base} sha256 mismatch (expected {expected_sha[:16]}..., got {actual_sha[:16]}...)", flush=True)
            continue
        if len(data) <= 500_000:
            print(f"pip mirror {base} wheel too small ({len(data)} B)", flush=True)
            continue
        whl_path.write_bytes(data)
        with zipfile.ZipFile(whl_path, "r") as zf:
            for member in zf.namelist():
                dest = (site_root / member).resolve()
                if dest != site_root and not dest.is_relative_to(site_root):
                    raise ValueError(f"unsafe wheel member path: {member!r}")
            zf.extractall(site_root)
        sys.exit(0)
    except Exception as e:
        try:
            whl_path.unlink(missing_ok=True)
        except OSError:
            pass
        print(f"pip mirror {base} failed: {e}", flush=True)
sys.exit(1)
'@ | Set-Content -LiteralPath $bootScript -Encoding UTF8

    $pipWhl = Join-Path $tmpExtract "_pip.whl"
    $sitePkgs = Join-Path $tmpExtract "Lib\site-packages"
    $rcPip = Invoke-Native -Exe $stagedPyExe -Arguments @("-X", "utf8", "-u", $bootScript, $pipWhl, $sitePkgs)
    Remove-Item -LiteralPath $bootScript -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $pipWhl -Force -ErrorAction SilentlyContinue

    if ($rcPip -ne 0 -or (-not (Test-PythonEnvHealthy -PyExe $stagedPyExe))) {
        Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "[警告] 便携版 Python 初始化 pip 失败 (exit $rcPip)。" -ForegroundColor Yellow
        return $null
    }

    # Ensure $pyDir does not exist before Move-Item so PowerShell never nests _portable_extract inside $pyDir.
    if (Test-Path -LiteralPath $pyDir) {
        Remove-Item -LiteralPath $pyDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $pyDir) {
        $oldDir = "$pyDir.old.$PID"
        try {
            Move-Item -LiteralPath $pyDir -Destination $oldDir -Force -ErrorAction Stop
            Remove-Item -LiteralPath $oldDir -Recurse -Force -ErrorAction SilentlyContinue
        } catch {
            Write-Host "[警告] 无法替换旧的便携版 Python 目录（可能正被占用）: $pyDir" -ForegroundColor Yellow
            Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue
            return $null
        }
    }
    if (Test-Path -LiteralPath $pyDir) {
        Write-Host "[警告] 旧目录仍存在，中止替换以避免目录嵌套: $pyDir" -ForegroundColor Yellow
        Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue
        return $null
    }

    Move-Item -LiteralPath $tmpExtract -Destination $pyDir -Force
    if (-not (Test-Path -LiteralPath $pyExe)) {
        Write-Host "[警告] 便携版 Python 移动后缺少 python.exe: $pyExe" -ForegroundColor Yellow
        return $null
    }
    Write-Host "[安装] 绿色便携版 Python 3.11 已就绪: $pyExe" -ForegroundColor Green
    return $pyExe
}

function Get-DefaultPyPiSources {
    $list = @()
    if ($env:SPIREADVISOR_PIP_INDEX) {
        $customUrl = $env:SPIREADVISOR_PIP_INDEX.Trim()
        if ($customUrl) {
            if (-not $customUrl.EndsWith("/")) { $customUrl += "/" }
            $customHost = ""
            try { $customHost = ([Uri]$customUrl).Host } catch {}
            $extra = @("-i", $customUrl)
            $list += @{
                Name = if ($customHost) { "自定义镜像 ($customHost)" } else { "自定义镜像" }
                IndexUrl = $customUrl; Host = $customHost; LatencyMs = -1
                WheelUrl = ""; WheelFile = ""; WheelSha = ""; Extra = $extra
            }
        }
    }
    $defaults = @(
        @("阿里云镜像", "https://mirrors.aliyun.com/pypi/simple/", "mirrors.aliyun.com"),
        @("腾讯云镜像", "https://mirrors.cloud.tencent.com/pypi/simple/", "mirrors.cloud.tencent.com"),
        @("清华镜像",   "https://pypi.tuna.tsinghua.edu.cn/simple/", "pypi.tuna.tsinghua.edu.cn"),
        @("华为云镜像", "https://repo.huaweicloud.com/repository/pypi/simple/", "repo.huaweicloud.com"),
        @("中科大镜像", "https://pypi.mirrors.ustc.edu.cn/simple/", "pypi.mirrors.ustc.edu.cn"),
        @("官方 PyPI",  "https://pypi.org/simple/", "pypi.org")
    )
    foreach ($d in $defaults) {
        $list += @{
            Name = $d[0]; IndexUrl = $d[1]; Host = $d[2]; LatencyMs = -1
            WheelUrl = ""; WheelFile = ""; WheelSha = ""
            Extra = @("-i", $d[1])
        }
    }
    return ,$list
}

function Get-RankedPyPiSources {
    param(
        [string]$PyExe,
        [string]$MirrorProbePy,
        [string]$TempDir,
        [switch]$NoWheel
    )
    if (-not (Test-Path -LiteralPath $MirrorProbePy)) {
        return ,(Get-DefaultPyPiSources)
    }
    $probeOut = Join-Path $TempDir "_mirror_probe.txt"
    Remove-Item -LiteralPath $probeOut -Force -ErrorAction SilentlyContinue
    $probeArgs = @("-X", "utf8", "-u", $MirrorProbePy, "probe", "--mode", "pypi", "--out", $probeOut)
    if ($NoWheel) { $probeArgs += "--no-wheel" }

    $rawLines = @()
    try {
        [void](Invoke-NativeQuiet -Exe $PyExe -Arguments $probeArgs)
        if (Test-Path -LiteralPath $probeOut) {
            $rawLines = @([IO.File]::ReadAllLines($probeOut, $utf8Out))
        }
    } catch {
        $rawLines = @()
    } finally {
        Remove-Item -LiteralPath $probeOut -Force -ErrorAction SilentlyContinue
    }

    $parsed = @()
    foreach ($line in $rawLines) {
        if (-not $line) { continue }
        $parts = $line.ToString().Trim().Split("|")
        if ($parts.Count -lt 7) { continue }
        $name = $parts[0]
        $idxUrl = $parts[1]
        $hostName = if ($parts[2] -eq "-") { "" } else { $parts[2] }
        $lat = -1
        [void][int]::TryParse($parts[3], [ref]$lat)
        $wUrl = if ($parts[4] -eq "-") { "" } else { $parts[4] }
        $wFile = if ($parts[5] -eq "-") { "" } else { $parts[5] }
        $wSha = if ($parts[6] -eq "-") { "" } else { $parts[6] }
        $extra = @("-i", $idxUrl)
        $parsed += @{
            Name = $name; IndexUrl = $idxUrl; Host = $hostName; LatencyMs = $lat
            WheelUrl = $wUrl; WheelFile = $wFile; WheelSha = $wSha; Extra = $extra
        }
    }
    if ($parsed.Count -eq 0) {
        return ,(Get-DefaultPyPiSources)
    }
    return ,$parsed
}

function New-NonTorchReqFile {
    param(
        [string]$ReqFile,
        [string]$OutPath
    )
    $kept = @()
    foreach ($raw in (Get-Content -LiteralPath $ReqFile -Encoding UTF8)) {
        $trimmed = $raw.Trim()
        if (-not $trimmed -or $trimmed.StartsWith("#")) { continue }
        if ($trimmed -match "(?i)^torch($|[\s\[<>=!~;])") { continue }
        $kept += $trimmed
    }
    if ($kept.Count -eq 0) {
        return $false
    }
    [IO.File]::WriteAllLines($OutPath, $kept, $utf8Out)
    return $true
}

function Invoke-CurlTorchWheel {
    param(
        [string]$CurlExe,
        [string]$PyExe,
        [string]$MirrorProbePy,
        [hashtable]$Source,
        [string]$WheelDir
    )
    if (-not $Source.WheelUrl -or -not $Source.WheelFile -or -not $Source.WheelSha) { return $null }
    if ($Source.WheelFile -notmatch '^[A-Za-z0-9._+-]+\.whl$' -or $Source.WheelFile.Contains("..")) { return $null }
    if (-not (Test-Path -LiteralPath $CurlExe)) { return $null }

    $finalPath = Join-Path $WheelDir $Source.WheelFile
    $partPath = $finalPath + ".part"
    Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $finalPath -Force -ErrorAction SilentlyContinue

    Write-Host "[SA_PROGRESS] 使用 $($Source.Name) 下载 PyTorch…"
    Write-Host "[下载] 正在通过 $($Source.Name) 下载 $($Source.WheelFile)（若低于 200 KB/s 超过 15 秒将自动切源）..." -ForegroundColor Cyan
    $rc = Invoke-Native -Exe $CurlExe -Arguments @(
        "-fsSL", "--ssl-no-revoke",
        "--connect-timeout", "10",
        "--speed-limit", "204800",
        "--speed-time", "15",
        "--max-time", "600",
        "-o", $partPath,
        $Source.WheelUrl
    )
    if ($rc -ne 0 -or (-not (Test-Path -LiteralPath $partPath))) {
        Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
        Write-Host "[提示] $($Source.Name) 下载 PyTorch 过慢或中断 (curl exit $rc)，自动切换下一个镜像..." -ForegroundColor Yellow
        return $null
    }

    if (Test-Path -LiteralPath $MirrorProbePy) {
        $verifyArgs = @("-X", "utf8", "-u", $MirrorProbePy, "verify", $partPath, "--sha256", $Source.WheelSha)
        $vRc = Invoke-NativeQuiet -Exe $PyExe -Arguments $verifyArgs
        if ($vRc -ne 0) {
            Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
            Write-Host "[提示] $($Source.Name) 下载的 PyTorch 校验失败，自动切换下一个镜像..." -ForegroundColor Yellow
            return $null
        }
    } else {
        $gotSha = ""
        try { $gotSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $partPath).Hash.ToLowerInvariant() } catch {}
        if (((Get-Item -LiteralPath $partPath).Length -lt 5000000) -or ($gotSha -ne $Source.WheelSha.ToLowerInvariant())) {
            Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
            return $null
        }
    }

    Move-Item -LiteralPath $partPath -Destination $finalPath -Force
    Write-Host "[下载] PyTorch 轮子已就绪并校验通过: $($Source.WheelFile)" -ForegroundColor Green
    return $finalPath
}

function Invoke-PipInstallAttempt {
    param(
        [string]$PyExe,
        [string]$ReqFile,
        [hashtable]$Source,
        [string]$LocalTorchWheel = "",
        [string]$NonTorchReqFile = "",
        [switch]$ForceReinstall
    )
    $pipArgs = @("-X", "utf8", "-u", "-m", "pip", "install", "--isolated", "--prefer-binary", "--no-warn-script-location")
    if ($ForceReinstall) {
        $pipArgs += @("--force-reinstall", "--no-cache-dir")
    }
    $pipArgs += @("--timeout", "30", "--retries", "2")
    $pipArgs += $Source.Extra
    if ($LocalTorchWheel -and (Test-Path -LiteralPath $LocalTorchWheel)) {
        $pipArgs += $LocalTorchWheel
        if ($NonTorchReqFile -and (Test-Path -LiteralPath $NonTorchReqFile)) {
            $pipArgs += @("-r", $NonTorchReqFile)
        }
    } else {
        $pipArgs += @("-r", $ReqFile)
    }
    return (Invoke-Native -Exe $PyExe -Arguments $pipArgs)
}

function Install-VenvRequirements {
    param(
        [string]$PyExe,
        [string]$ReqFile,
        [switch]$RepairExisting
    )
    Write-Host "[SA_STAGE] INSTALLING_DEPS"
    Write-Host "[SA_PROGRESS] 正在测速选择最快镜像源…"
    Write-Host "[安装] 正在测速选择最快的 PyPI 镜像源并安装依赖 (torch / numpy)..." -ForegroundColor Cyan

    $sentinel = Get-DepsSentinelPath -PyExe $PyExe
    $envRoot = Split-Path -Parent $sentinel
    Remove-Item -LiteralPath $sentinel -Force -ErrorAction SilentlyContinue
    Clear-PipEnvOverrides

    $mirrorProbePy = Join-Path $serverDir "mirror_probe.py"
    $curlExe = Join-Path $env:SystemRoot "System32\curl.exe"
    $wheelDir = Join-Path $envRoot "_wheel_cache_$PID"
    New-Item -ItemType Directory -Force -Path $wheelDir | Out-Null
    try {
        $torchAlreadyOk = (-not $RepairExisting) -and ((Invoke-NativeQuiet -Exe $PyExe -Arguments @("-X", "utf8", "-u", "-c", "import torch")) -eq 0)
        $sources = Get-RankedPyPiSources -PyExe $PyExe -MirrorProbePy $mirrorProbePy -TempDir $wheelDir -NoWheel:$torchAlreadyOk

        $fastSummary = @($sources | Where-Object { $_.LatencyMs -ge 0 } | Select-Object -First 3 | ForEach-Object { "$($_.Name) ($($_.LatencyMs)ms)" })
        if ($fastSummary.Count -gt 0) {
            Write-Host ("[测速] 可用最快镜像排序: " + ($fastSummary -join " > ")) -ForegroundColor Cyan
        } else {
            Write-Host "[测速] 镜像探测超时，将按国内优先顺序尝试安装。" -ForegroundColor Yellow
        }

        $downloadedWheel = $null
        $wheelSource = $null
        $nonTorchReqPath = Join-Path $wheelDir "_req_other.txt"
        $hasNonTorchReq = New-NonTorchReqFile -ReqFile $ReqFile -OutPath $nonTorchReqPath
        $otherReqArg = if ($hasNonTorchReq) { $nonTorchReqPath } else { "" }

        # Pass 1: Pre-download torch wheel with anti-crawl speed limit (200 KB/s for 15s) via fastest probed mirrors.
        if ((-not $torchAlreadyOk) -and (Test-Path -LiteralPath $curlExe)) {
            foreach ($src in $sources) {
                if (-not $src.WheelUrl) { continue }
                $whl = Invoke-CurlTorchWheel -CurlExe $curlExe -PyExe $PyExe -MirrorProbePy $mirrorProbePy -Source $src -WheelDir $wheelDir
                if ($whl) {
                    $downloadedWheel = $whl
                    $wheelSource = $src
                    break
                }
            }
        }

        if ($downloadedWheel) {
            # Install local verified torch wheel + remaining deps (numpy, etc.) from the fastest mirrors (zero double-download).
            $installOrder = @($wheelSource) + @($sources | Where-Object { $_.IndexUrl -ne $wheelSource.IndexUrl })
            foreach ($src in $installOrder) {
                Write-Host "[SA_PROGRESS] 正在通过 $($src.Name) 安装 PyTorch / NumPy…"
                Write-Host "[安装] 正在使用本地 PyTorch 轮子并通过 $($src.Name) 安装其余依赖..." -ForegroundColor Cyan
                $rc = Invoke-PipInstallAttempt -PyExe $PyExe -ReqFile $ReqFile -Source $src -LocalTorchWheel $downloadedWheel -NonTorchReqFile $otherReqArg -ForceReinstall:$RepairExisting
                if ($rc -eq 0) {
                    if (Test-PythonHasDeps -PyExe $PyExe) {
                        Write-DepsSentinel -PyExe $PyExe -ReqFile $ReqFile
                        return $true
                    }
                    Write-Host "[提示] 检测到依赖残留损坏，正在使用本地 PyTorch 轮子 + --force-reinstall 自愈重装（$($src.Name)）..." -ForegroundColor Yellow
                    $rcRepair = Invoke-PipInstallAttempt -PyExe $PyExe -ReqFile $ReqFile -Source $src -LocalTorchWheel $downloadedWheel -NonTorchReqFile $otherReqArg -ForceReinstall
                    if ($rcRepair -eq 0 -and (Test-PythonHasDeps -PyExe $PyExe)) {
                        Write-DepsSentinel -PyExe $PyExe -ReqFile $ReqFile
                        return $true
                    }
                }
            }
        }

        # Pass 2: Direct pip fallback (covers already-installed torch, very slow networks < 200 KB/s, or missing curl).
        $first = $true
        foreach ($src in $sources) {
            if (-not $first) {
                Write-Host ""
                Write-Host "[提示] 正在切换至 $($src.Name) 重试安装 torch / numpy..." -ForegroundColor Yellow
            }
            $first = $false
            Write-Host "[SA_PROGRESS] 正在通过 $($src.Name) 安装 PyTorch / NumPy…"
            $rc = Invoke-PipInstallAttempt -PyExe $PyExe -ReqFile $ReqFile -Source $src
            if ($rc -eq 0) {
                if (Test-PythonHasDeps -PyExe $PyExe) {
                    Write-DepsSentinel -PyExe $PyExe -ReqFile $ReqFile
                    return $true
                }
                Write-Host "[提示] 检测到依赖残留损坏，正在使用 --force-reinstall --no-cache-dir 自愈重装（$($src.Name)）..." -ForegroundColor Yellow
                $rcRepair = Invoke-PipInstallAttempt -PyExe $PyExe -ReqFile $ReqFile -Source $src -ForceReinstall
                if ($rcRepair -eq 0 -and (Test-PythonHasDeps -PyExe $PyExe)) {
                    Write-DepsSentinel -PyExe $PyExe -ReqFile $ReqFile
                    return $true
                }
            }
        }

        if ($RepairExisting) {
            foreach ($src in $sources) {
                Write-Host ""
                Write-Host "[SA_PROGRESS] 正在通过 $($src.Name) 强制修复依赖…"
                Write-Host "[提示] 正在使用 --force-reinstall --no-cache-dir 强制修复依赖（$($src.Name)）..." -ForegroundColor Yellow
                $whlArg = if ($downloadedWheel) { $downloadedWheel } else { "" }
                $rcRepair = Invoke-PipInstallAttempt -PyExe $PyExe -ReqFile $ReqFile -Source $src -LocalTorchWheel $whlArg -NonTorchReqFile $otherReqArg -ForceReinstall
                if ($rcRepair -eq 0 -and (Test-PythonHasDeps -PyExe $PyExe)) {
                    Write-DepsSentinel -PyExe $PyExe -ReqFile $ReqFile
                    return $true
                }
            }
        }

        return $false
    } finally {
        Remove-Item -LiteralPath $wheelDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Resolve-ServerPython {
    param([string]$Explicit)
    if ($Explicit) {
        if (-not (Test-Path -LiteralPath $Explicit)) {
            Write-Host "[SA_STAGE] NO_PYTHON"
            Write-Host "[错误] 指定的 Python 路径不存在: $Explicit" -ForegroundColor Red
            exit 2
        }
        return $Explicit
    }
    if ($env:SPIREADVISOR_PYTHON) {
        if (-not (Test-Path -LiteralPath $env:SPIREADVISOR_PYTHON)) {
            Write-Host "[SA_STAGE] NO_PYTHON"
            Write-Host "[错误] 环境变量 SPIREADVISOR_PYTHON 指向的路径不存在: $($env:SPIREADVISOR_PYTHON)" -ForegroundColor Red
            exit 2
        }
        return $env:SPIREADVISOR_PYTHON
    }
    foreach ($localCand in @(
        (Join-Path $repoDir ".venv\Scripts\python.exe"),
        (Join-Path $repoDir "venv\Scripts\python.exe")
    )) {
        if (Test-PythonHasDeps -PyExe $localCand) { return $localCand }
    }

    $userBaseDir = if ($env:SPIREADVISOR_HOME) { $env:SPIREADVISOR_HOME } else { Join-Path $env:USERPROFILE ".spireadvisor" }
    $lockStream = Enter-BootstrapLock -HomeRoot $userBaseDir -TimeoutSec 180
    try {
        $portablePyDir = Join-Path $userBaseDir "py311"
        $portablePy = Join-Path $portablePyDir "python.exe"
        $portableInstallFailed = $false

        # 1. Check already-ready isolated portable Python 3.11 (~/.spireadvisor/py311/python.exe)
        if (Test-Path -LiteralPath $portablePy) {
            if (Test-EnvDepsReady -PyExe $portablePy -ReqFile $reqTxt) {
                return $portablePy
            }
            if (Test-PythonEnvHealthy -PyExe $portablePy) {
                Write-Host "[提示] 检测到已有便携版 Python 缺少或损坏 torch/numpy，正在自动补装/修复..." -ForegroundColor Yellow
                if (Install-VenvRequirements -PyExe $portablePy -ReqFile $reqTxt -RepairExisting) {
                    return $portablePy
                }
                $portableInstallFailed = $true
            } else {
                Write-Host "[提示] 检测到便携版 Python 已损坏，正在清理重建: $portablePyDir" -ForegroundColor Yellow
                Remove-Item -LiteralPath $portablePyDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        # 2. Check already-ready user venv (~/.spireadvisor/venv/Scripts/python.exe)
        $userVenvDir = if ($env:SPIREADVISOR_VENV) { $env:SPIREADVISOR_VENV } else { Join-Path $userBaseDir "venv" }
        $userPy = Join-Path $userVenvDir "Scripts\python.exe"
        $skipSystemVenv = $false
        if ($env:SPIREADVISOR_FORCE_PORTABLE_PYTHON -ne "1" -and (Test-Path -LiteralPath $userPy)) {
            if (Test-EnvDepsReady -PyExe $userPy -ReqFile $reqTxt) {
                return $userPy
            }
            $venvAlive = Test-PythonEnvHealthy -PyExe $userPy -RequireWheelRange
            if ($venvAlive) {
                Write-Host "[提示] 检测到已有虚拟环境缺少或损坏 torch/numpy，正在自动补装/修复..." -ForegroundColor Yellow
                if (Install-VenvRequirements -PyExe $userPy -ReqFile $reqTxt -RepairExisting) {
                    return $userPy
                }
                Write-Host "[警告] 已有虚拟环境依赖安装失败，将尝试回退至绿色便携版 Python 3.11..." -ForegroundColor Yellow
                $skipSystemVenv = $true
            } else {
                Write-Host "[提示] 检测到已有虚拟环境已失效，正在清理: $userVenvDir" -ForegroundColor Yellow
                Remove-Item -LiteralPath $userVenvDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        # 3. Try system Python 3.10..3.13 (64-bit) unless forcing portable Python or step 2 already failed
        $basePy = if ($env:SPIREADVISOR_FORCE_PORTABLE_PYTHON -eq "1" -or $skipSystemVenv) { $null } else { Find-BasePython }
        if ($basePy) {
            Write-Host "[SA_STAGE] CREATING_VENV"
            Write-Host "[安装] 正在创建独立 Python 虚拟环境: $userVenvDir" -ForegroundColor Cyan
            $venvArgs = @()
            if ($basePy.Count -gt 1) { $venvArgs += $basePy[1..($basePy.Count - 1)] }
            $venvArgs += @("-X", "utf8", "-u", "-m", "venv", $userVenvDir)
            $rc = Invoke-Native -Exe $basePy[0] -Arguments $venvArgs
            if ($rc -ne 0 -or (-not (Test-Path -LiteralPath $userPy)) -or (-not (Test-PythonEnvHealthy -PyExe $userPy -RequireWheelRange))) {
                Write-Host "[警告] 创建系统 Python 虚拟环境失败 (exit $rc)，正在清理并自动回退至绿色便携版 Python 3.11..." -ForegroundColor Yellow
                Remove-Item -LiteralPath $userVenvDir -Recurse -Force -ErrorAction SilentlyContinue
            } else {
                if (Install-VenvRequirements -PyExe $userPy -ReqFile $reqTxt) {
                    return $userPy
                }
                Write-Host "[警告] 系统 Python 虚拟环境依赖安装失败，将自动回退至绿色便携版 Python 3.11..." -ForegroundColor Yellow
            }
        }

        # 4. Zero-Python / fallback: auto-download isolated ~11 MB portable Python 3.11 + pip, install deps into it
        if ($portableInstallFailed) {
            Write-Host "[SA_STAGE] INSTALL_FAILED"
            Write-Host ""
            Write-Host "[错误] 依赖 torch / numpy 安装失败！" -ForegroundColor Red
            Write-Host "  可能原因：网络连接中断、代理异常或磁盘空间不足。" -ForegroundColor Yellow
            Write-Host "  也可以在命令行手动执行: `"$portablePy`" -X utf8 -u -m pip install --isolated -r `"$reqTxt`""
            exit 1
        }

        $pPy = Install-PortablePython -BaseDir $userBaseDir
        if (-not $pPy) {
            Write-Host "[SA_STAGE] NO_PYTHON"
            Write-Host "[错误] 未检测到可用的 Python 3.10~3.13 (64位)，且自动下载绿色版 Python 失败！" -ForegroundColor Red
            Write-Host "  1) 请检查网络连接后重试，或手动前往 https://www.python.org/downloads/ 安装 Python 3.11 / 3.12（64位）；" -ForegroundColor Yellow
            Write-Host "  2) 安装界面底部务必勾选【Add python.exe to PATH】；" -ForegroundColor Yellow
            Write-Host "  3) 安装完成后点击 HUD【重试】或重新启动游戏即可。" -ForegroundColor Yellow
            Write-Host ""
            [Console]::Error.WriteLine("Python 3.10-3.13 (64-bit) not found and portable Python download failed. Install Python 3.11/3.12 (64-bit) from https://www.python.org/downloads/ (check 'Add python.exe to PATH') or pass -Python <path\to\python.exe>.")
            exit 2
        }

        if (Test-EnvDepsReady -PyExe $pPy -ReqFile $reqTxt) {
            return $pPy
        }
        if (Install-VenvRequirements -PyExe $pPy -ReqFile $reqTxt) {
            return $pPy
        }

        Write-Host "[SA_STAGE] INSTALL_FAILED"
        Write-Host ""
        Write-Host "[错误] 依赖 torch / numpy 安装失败！" -ForegroundColor Red
        Write-Host "  可能原因：网络连接中断、代理异常或磁盘空间不足。" -ForegroundColor Yellow
        Write-Host "  也可以在命令行手动执行: `"$pPy`" -X utf8 -u -m pip install --isolated -r `"$reqTxt`""
        exit 1
    } finally {
        Exit-BootstrapLock -LockStream $lockStream
    }
}

$pythonExe = Resolve-ServerPython -Explicit $Python

Write-Host "[SA_STAGE] STARTING_SERVER"
$argList = @(
    "-X", "utf8", "-u", "-B", $serverPy,
    "--models-dir", $ModelsDir,
    "--vocab-dir", $VocabDir,
    "--weights", $Weights,
    "--host", $Bind,
    "--port", "$Port",
    "--device", $Device,
    "--rules-mode", $RulesMode
)
foreach ($emd in ($ExtraModelsDirs -split [IO.Path]::PathSeparator)) {
    if ($emd -and $emd.Trim().Length -gt 0) {
        $argList += @("--extra-models-dir", $emd.Trim())
    }
}
if ($Ckpt) {
    $argList += @("--ckpt", $Ckpt)
} elseif ($Model -and $Model -ne "auto") {
    $argList += @("--model", $Model)
}
if ($NoUxGuard) { $argList += "--no-ux-guard" }
if ($NoAutoSwitch) { $argList += "--no-auto-switch" }
if ($ParentPid -gt 0) { $argList += @("--parent-pid", "$ParentPid") }
if ($Log) { $argList += @("--log", $Log) }

$exitCode = Invoke-Native -Exe $pythonExe -Arguments $argList
exit $exitCode

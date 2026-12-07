<#
Launch the Modelib.SpireNet Python runner on Windows.
- Priority 1: Reuse existing SpireAdvisor (~/.spireadvisor/py311 or venv) / system Python environment that already has torch + numpy
  (zero extra downloads if SpireAdvisor is installed!).
- Priority 2: Create ~/.spireadvisor/venv from an existing local Python 3.11+ interpreter
  and install torch + numpy using mirror_probe.py fastest-mirror probing + curl SHA-256 verification.
#>
$ErrorActionPreference = "Stop"

$env:PYTHONUTF8 = "1"
$env:PYTHONUNBUFFERED = "1"
$utf8Out = New-Object System.Text.UTF8Encoding($false)
$OutputEncoding = $utf8Out
try { [Console]::OutputEncoding = $utf8Out } catch {}

$runnerDir = $PSScriptRoot
$modDir = (Resolve-Path -LiteralPath (Join-Path $runnerDir "..")).Path
$runnerPy = Join-Path $runnerDir "spirenet_modelib_runner.py"
$reqTxt = Join-Path $runnerDir "requirements.txt"
$mirrorProbePy = Join-Path $runnerDir "mirror_probe.py"
$userBaseDir = if ($env:SPIREADVISOR_HOME) { $env:SPIREADVISOR_HOME } else { Join-Path $env:USERPROFILE ".spireadvisor" }

function Invoke-NativeQuiet {
    param([string]$Exe, [string[]]$Arguments)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $null = & $Exe @Arguments 2>&1
        return $LASTEXITCODE
    } catch { return 1 } finally { $ErrorActionPreference = $prev }
}

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        & $Exe @Arguments | Out-Host
        return $LASTEXITCODE
    } finally { $ErrorActionPreference = $prev }
}

function Test-HasDeps {
    param([string]$PyExe)
    if (-not $PyExe -or (-not (Test-Path -LiteralPath $PyExe))) { return $false }
    return ((Invoke-NativeQuiet -Exe $PyExe -Arguments @("-X", "utf8", "-u", "-c", "import sys, torch, numpy; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)")) -eq 0)
}

function Test-HealthyEnv {
    param([string]$PyExe)
    if (-not $PyExe -or (-not (Test-Path -LiteralPath $PyExe))) { return $false }
    return ((Invoke-NativeQuiet -Exe $PyExe -Arguments @("-X", "utf8", "-u", "-c", "import sys, struct, ssl, pip; v=sys.version_info[:2]; raise SystemExit(0 if (struct.calcsize('P')==8 and (3,10)<=v<=(3,13)) else 1)")) -eq 0)
}

function Find-ReadyPython {
    foreach ($envKey in @("SPIRENET_PYTHON", "SPIREADVISOR_PYTHON", "MODELIB_PYTHON")) {
        $v = [Environment]::GetEnvironmentVariable($envKey)
        if ($v -and (Test-HasDeps $v)) { return $v }
    }
    foreach ($cand in @(
        (Join-Path $userBaseDir "py311\python.exe"),
        (Join-Path $userBaseDir "venv\Scripts\python.exe"),
        (Join-Path $modDir ".venv\Scripts\python.exe")
    )) {
        if (Test-HasDeps $cand) { return $cand }
    }
    return $null
}

function Install-DepsWithMirrors {
    param([string]$PyExe)
    foreach ($v in @("PIP_REQUIRE_VIRTUALENV", "PIP_USER", "PIP_CONFIG_FILE")) { Remove-Item "Env:$v" -ErrorAction SilentlyContinue }
    $wheelDir = Join-Path $userBaseDir "_wheel_cache_modelib_$PID"
    New-Item -ItemType Directory -Force -Path $wheelDir | Out-Null
    try {
        $probeOut = Join-Path $wheelDir "_probe.txt"
        $sources = @()
        if (Test-Path -LiteralPath $mirrorProbePy) {
            [void](Invoke-NativeQuiet -Exe $PyExe -Arguments @("-X", "utf8", "-u", $mirrorProbePy, "probe", "--mode", "pypi", "--out", $probeOut))
            if (Test-Path -LiteralPath $probeOut) {
                foreach ($line in [IO.File]::ReadAllLines($probeOut, $utf8Out)) {
                    $p = $line.Trim().Split("|")
                    if ($p.Count -lt 7) { continue }
                    $h = if ($p[2] -eq "-") { "" } else { $p[2] }
                    $sources += @{
                        Name = $p[0]; IndexUrl = $p[1]; Host = $h
                        WheelUrl = if ($p[4] -eq "-") { "" } else { $p[4] }
                        WheelFile = if ($p[5] -eq "-") { "" } else { $p[5] }
                        WheelSha = if ($p[6] -eq "-") { "" } else { $p[6] }
                        Extra = @("-i", $p[1])
                    }
                }
            }
        }
        if ($sources.Count -eq 0) {
            $sources = @(
                @{ Name = "阿里云镜像"; IndexUrl = "https://mirrors.aliyun.com/pypi/simple/"; Host = "mirrors.aliyun.com"; WheelUrl = ""; WheelFile = ""; WheelSha = ""; Extra = @("-i", "https://mirrors.aliyun.com/pypi/simple/") },
                @{ Name = "腾讯云镜像"; IndexUrl = "https://mirrors.cloud.tencent.com/pypi/simple/"; Host = "mirrors.cloud.tencent.com"; WheelUrl = ""; WheelFile = ""; WheelSha = ""; Extra = @("-i", "https://mirrors.cloud.tencent.com/pypi/simple/") },
                @{ Name = "官方 PyPI"; IndexUrl = "https://pypi.org/simple/"; Host = "pypi.org"; WheelUrl = ""; WheelFile = ""; WheelSha = ""; Extra = @("-i", "https://pypi.org/simple/") }
            )
        }

        $curlExe = Join-Path $env:SystemRoot "System32\curl.exe"
        $whlPath = $null
        if (Test-Path -LiteralPath $curlExe) {
            foreach ($s in $sources) {
                if (-not $s.WheelUrl -or -not $s.WheelFile -or -not $s.WheelSha) { continue }
                if ($s.WheelFile -notmatch '^[A-Za-z0-9._+-]+\.whl$' -or $s.WheelFile.Contains("..")) { continue }
                $part = Join-Path $wheelDir ($s.WheelFile + ".part")
                $final = Join-Path $wheelDir $s.WheelFile
                Write-Host "[Modelib.SpireNet] Downloading $($s.WheelFile) via $($s.Name)..."
                $rc = Invoke-Native -Exe $curlExe -Arguments @("-fsSL", "--ssl-no-revoke", "--connect-timeout", "10", "--speed-limit", "204800", "--speed-time", "15", "--max-time", "600", "-o", $part, $s.WheelUrl)
                if ($rc -eq 0 -and (Test-Path -LiteralPath $part)) {
                    $vArgs = @("-X", "utf8", "-u", $mirrorProbePy, "verify", $part, "--sha256", $s.WheelSha)
                    if ((Invoke-NativeQuiet -Exe $PyExe -Arguments $vArgs) -eq 0) {
                        Move-Item -LiteralPath $part -Destination $final -Force
                        $whlPath = $final
                        break
                    }
                }
                Remove-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
            }
        }

        $otherReq = Join-Path $wheelDir "_req_other.txt"
        $kept = @(Get-Content -LiteralPath $reqTxt -Encoding UTF8 | ForEach-Object { $_.Trim() } | Where-Object { $_ -and (-not $_.StartsWith("#")) -and ($_ -notmatch "(?i)^torch($|[\s\[<>=!~;])") })
        if ($kept.Count -gt 0) { [IO.File]::WriteAllLines($otherReq, $kept, $utf8Out) }

        foreach ($s in $sources) {
            $argsList = @("-X", "utf8", "-u", "-m", "pip", "install", "--isolated", "--prefer-binary", "--no-warn-script-location", "--timeout", "30", "--retries", "2") + $s.Extra
            if ($whlPath -and (Test-Path -LiteralPath $whlPath)) {
                $argsList += $whlPath
                if ($kept.Count -gt 0) { $argsList += @("-r", $otherReq) }
            } else {
                $argsList += @("-r", $reqTxt)
            }
            if ((Invoke-Native -Exe $PyExe -Arguments $argsList) -eq 0 -and (Test-HasDeps $PyExe)) {
                return $true
            }
        }
        return $false
    } finally {
        Remove-Item -LiteralPath $wheelDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$py = Find-ReadyPython
if (-not $py) {
    # Reuse SpireAdvisor's shared bootstrap environment (~/.spireadvisor) under a file lock.
    New-Item -ItemType Directory -Force -Path $userBaseDir | Out-Null
    $lockPath = Join-Path $userBaseDir ".bootstrap.lock"
    $lockFs = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(180)
    while ($null -eq $lockFs) {
        try {
            $lockFs = New-Object System.IO.FileStream($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        } catch [IO.IOException] {
            if ([DateTime]::UtcNow -ge $deadline) { break }
            Start-Sleep -Milliseconds 500
        }
    }
    try {
        $py = Find-ReadyPython
        if (-not $py) {
            $venvPy = Join-Path $userBaseDir "venv\Scripts\python.exe"
            if (Test-HealthyEnv $venvPy) {
                if (Install-DepsWithMirrors $venvPy) { $py = $venvPy }
            }
        }
        if (-not $py) {
            $pyCmd = Get-Command python.exe -ErrorAction SilentlyContinue
            if ($pyCmd -and ($pyCmd.Source -notmatch "(?i)\\Microsoft\\WindowsApps\\")) {
                $venvDir = Join-Path $userBaseDir "venv"
                $venvPy = Join-Path $venvDir "Scripts\python.exe"
                if ((Invoke-Native -Exe $pyCmd.Source -Arguments @("-X", "utf8", "-u", "-m", "venv", $venvDir)) -eq 0 -and (Test-HealthyEnv $venvPy)) {
                    if (Install-DepsWithMirrors $venvPy) { $py = $venvPy }
                }
            }
        }
    } finally {
        if ($null -ne $lockFs) { try { $lockFs.Dispose() } catch {} }
    }
}

if (-not $py) {
    [Console]::Error.WriteLine("[Modelib.SpireNet] Failed to locate or bootstrap Python 3.10-3.13 with torch + numpy. Install Python 3.11/3.12 (64-bit) or set SPIRENET_PYTHON.")
    exit 2
}

$rc = Invoke-Native -Exe $py -Arguments @("-X", "utf8", "-u", $runnerPy)
exit $rc

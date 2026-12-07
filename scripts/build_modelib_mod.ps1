<#
Build and package Modelib.SpireNet (standalone SpireNet observation adapter plugin + 6-role bare-.pt runner
for Modelib >= 0.9.1 with cross-Mod modelib_adapter support).

Shares ../../mod/HostSrc/ (v0.114.0 Calc4 observation encoder), ../../vocab/, and ../../server/ (infer.py, ux_guard.py, mirror_probe.py,
spire/) directly with SpireAdvisor — zero duplicated encoder or inference code.

Usage:
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build_modelib_mod.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build_modelib_mod.ps1 -PackageZip
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build_modelib_mod.ps1 -ModelibDll "<path>\Modelib.dll"
#>
param(
    [string]$ModelibDll = "",
    [string]$RefsDir = "",
    [switch]$PackageZip
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$modSrcRoot = Join-Path $repoDir 'modelib-mod'
$adapterProj = Join-Path $modSrcRoot 'adapter\SpireNetAdapter.csproj'
$manifestSrc = Join-Path $modSrcRoot 'Modelib.SpireNet.json'
$distDir = Join-Path $repoDir 'dist\Modelib.SpireNet'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

if (-not $ModelibDll) {
    $cand = Join-Path (Split-Path -Parent $repoDir) 'modelib\src\Modelib\bin\Release\net9.0\Modelib.dll'
    if (Test-Path -LiteralPath $cand) { $ModelibDll = (Resolve-Path $cand).Path }
}
if (-not $ModelibDll -or (-not (Test-Path -LiteralPath $ModelibDll))) {
    throw "Modelib.dll not found. Build Modelib first or pass -ModelibDll '<path>\Modelib.dll'."
}

# 1. Build standalone SpireNetAdapter.dll against Modelib.dll + shared mod/HostSrc/ (Calc4)
$buildArgs = @(
    'build', $adapterProj, '-c', 'Release',
    '-nodeReuse:false', '-p:UseSharedCompilation=false',
    "-p:ModelibDll=$ModelibDll"
)
if ($RefsDir) { $buildArgs += "-p:Sts2RefsDir=$RefsDir" }
& dotnet @buildArgs | Out-Host
if ($LASTEXITCODE -ne 0) { throw "dotnet build SpireNetAdapter.csproj failed (exit $LASTEXITCODE)" }

$builtDll = Join-Path $modSrcRoot 'adapter\bin\Release\net9.0\SpireNetAdapter.dll'
if (-not (Test-Path -LiteralPath $builtDll)) { throw "Missing built DLL: $builtDll" }

# 2. Stage clean weight-free mod output -> dist\Modelib.SpireNet\
if (Test-Path -LiteralPath $distDir) { Remove-Item -LiteralPath $distDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path `
    (Join-Path $distDir 'adapter'), `
    (Join-Path $distDir 'runner\spire'), `
    (Join-Path $distDir 'vocab\v01131'), `
    (Join-Path $distDir 'models') | Out-Null

Copy-Item -LiteralPath $manifestSrc -Destination (Join-Path $distDir 'Modelib.SpireNet.json')
Copy-Item -LiteralPath (Join-Path $modSrcRoot 'README.md') -Destination (Join-Path $distDir 'README.md')
Copy-Item -LiteralPath (Join-Path $modSrcRoot 'THIRD_PARTY_NOTICES.md') -Destination (Join-Path $distDir 'THIRD_PARTY_NOTICES.md')
Copy-Item -LiteralPath $builtDll -Destination (Join-Path $distDir 'adapter\SpireNetAdapter.dll')

# Runner files (Modelib glue + shared SpireAdvisor infer/ux_guard/mirror_probe/spire)
foreach ($rf in @('launch.ps1', 'launch.sh', 'spirenet_modelib_runner.py', 'spirenet_envelope.py', 'modelib_client.py')) {
    Copy-Item -LiteralPath (Join-Path $modSrcRoot "runner\$rf") -Destination (Join-Path $distDir "runner\$rf")
}
# Ensure launch.sh is strictly LF
$shPath = Join-Path $distDir 'runner\launch.sh'
$shText = [IO.File]::ReadAllText($shPath, $utf8NoBom).Replace("`r`n", "`n")
[IO.File]::WriteAllText($shPath, $shText, $utf8NoBom)

$serverSrc = Join-Path $repoDir 'server'
foreach ($sf in @('infer.py', 'ux_guard.py', 'mirror_probe.py', 'requirements.txt')) {
    Copy-Item -LiteralPath (Join-Path $serverSrc $sf) -Destination (Join-Path $distDir "runner\$sf")
}
Get-ChildItem -LiteralPath (Join-Path $serverSrc 'spire') -Filter '*.py' -File | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $distDir "runner\spire\$($_.Name)")
}

# Full v0.114.0 + v0.113.1 vocab/catalog/removal/localization tables
$vocabSrc = Join-Path $repoDir 'vocab'
foreach ($vf in @('vocab.json', 'catalog.json', 'removal-ratings.json', 'fair-localization-eng.json')) {
    Copy-Item -LiteralPath (Join-Path $vocabSrc $vf) -Destination (Join-Path $distDir "vocab\$vf")
}
foreach ($vf in @('vocab.json', 'catalog.json', 'removal-ratings.json')) {
    Copy-Item -LiteralPath (Join-Path $vocabSrc "v01131\$vf") -Destination (Join-Path $distDir "vocab\v01131\$vf")
}

# Weight-free placeholder
$placeholder = @(
    '请将从 SpireNet GitHub Releases 下载的裸 .pt 权重直接放入以下任一目录（无需 .modelpack）：',
    '  1) %APPDATA%\Modelib\spirenet_models\（推荐，创意工坊更新不会清空）',
    '  2) 本目录（models\）',
    '  3) %LOCALAPPDATA%\SpireAdvisor\models\（若已装 SpireAdvisor，直接共享权重与 Python 环境！）',
    '',
    '权重下载页：https://github.com/YuuLuo/spirenet/releases',
    '支持全部 6 个角色同放并自动热切换与动态协商观测协议（795 / 6939 / 15131 / 16775963 / 33553179）。'
) -join "`r`n"
[IO.File]::WriteAllText((Join-Path $distDir 'models\请把权重放这里.txt'), $placeholder + "`r`n", $utf8NoBom)

# Verify zero transient leaks
$leaks = @(Get-ChildItem -LiteralPath $distDir -Recurse -Force | Where-Object {
    $_.Name -ieq '__pycache__' -or $_.Extension -in @('.pt', '.pyc', '.pyo', '.log', '.pdb') -or $_.Name -ieq 'Modelib.dll' -or $_.Name -ieq 'sts2.dll'
})
if ($leaks.Count -gt 0) {
    throw ("Unexpected files in staged dist\Modelib.SpireNet: " + (($leaks | ForEach-Object { $_.FullName }) -join ', '))
}

$adapterSha = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $distDir 'adapter\SpireNetAdapter.dll')).Hash.ToLowerInvariant()
Write-Host ""
Write-Host "Packaged Modelib.SpireNet -> $distDir" -ForegroundColor Green
Write-Host "  SpireNetAdapter.dll SHA256 (for MODELIB_ADAPTER_SHA256): $adapterSha" -ForegroundColor Cyan

if ($PackageZip) {
    $manifest = Get-Content -LiteralPath $manifestSrc -Raw -Encoding UTF8 | ConvertFrom-Json
    $zipName = "Modelib.SpireNet-v$($manifest.version)-STS2-v$($manifest.min_game_version).zip"
    $zipPath = Join-Path $repoDir "dist\$zipName"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $stageTmp = Join-Path $repoDir "dist\_stage_modelib_spirenet"
    if (Test-Path -LiteralPath $stageTmp) { Remove-Item -LiteralPath $stageTmp -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Join-Path $stageTmp 'Modelib.SpireNet') | Out-Null
    Copy-Item -Path (Join-Path $distDir '*') -Destination (Join-Path $stageTmp 'Modelib.SpireNet') -Recurse -Force
    try {
        [IO.Compression.ZipFile]::CreateFromDirectory($stageTmp, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)
    } finally {
        Remove-Item -LiteralPath $stageTmp -Recurse -Force -ErrorAction SilentlyContinue
    }
    $zItem = Get-Item -LiteralPath $zipPath
    $zSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLowerInvariant()
    Write-Host "  Release ZIP: $zipPath ($($zItem.Length) B, SHA256=$zSha)" -ForegroundColor Green
}

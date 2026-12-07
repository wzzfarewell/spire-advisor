<#
Build SpireAdvisor C# mod into dist\SpireAdvisor\.
NEVER modifies any Slay the Spire 2 installation unless the explicit -Install or -Uninstall switch is passed.

Usage:
    # Build & package only -> dist\SpireAdvisor\
    powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1

    # Explicitly install into Steam Slay the Spire 2 (or pass -GameDir "<path>")
    powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1 -Install

    # Explicitly uninstall (<game>\mods\SpireAdvisor only)
    powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1 -Uninstall
#>
param(
    [switch]$Install,
    [switch]$Uninstall,
    [string]$GameDir = "",
    [switch]$NoBuild,
    [string]$RefsDir = ""
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$proj = Join-Path $repoDir 'mod\SpireAdvisor.csproj'
$dist = Join-Path $repoDir 'dist\SpireAdvisor'
$vocabDir = Join-Path $repoDir 'vocab'
$manifest = Join-Path $repoDir 'mod\SpireAdvisor.json'
$GameVersion = 'v0.114.0'

function Find-SteamGame {
    $candidates = @()
    foreach ($key in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam')) {
        $p = (Get-ItemProperty -Path $key -ErrorAction SilentlyContinue)
        if ($p) {
            $root = if ($p.SteamPath) { $p.SteamPath } else { $p.InstallPath }
            if ($root) {
                $candidates += (Join-Path $root 'steamapps\common\Slay the Spire 2')
                $vdf = Join-Path $root 'steamapps\libraryfolders.vdf'
                if (Test-Path -LiteralPath $vdf) {
                    foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) {
                        $candidates += (Join-Path ($m.Groups[1].Value -replace '\\\\', '\') 'steamapps\common\Slay the Spire 2')
                    }
                }
            }
        }
    }
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $c 'SlayTheSpire2.exe')) {
            return (Resolve-Path $c).Path
        }
    }
    throw "Steam install of Slay the Spire 2 not found; pass -GameDir '<folder with SlayTheSpire2.exe>'."
}

if (-not $NoBuild -and -not $Uninstall) {
    $buildArgs = @('build', $proj, '-c', 'Release', '-nodeReuse:false', '-p:UseSharedCompilation=false')
    if ($RefsDir) {
        $buildArgs += "-p:Sts2RefsDir=$RefsDir"
    }
    & dotnet @buildArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)" }

    if (Test-Path -LiteralPath $dist) { Remove-Item -LiteralPath $dist -Recurse -Force }
    New-Item -ItemType Directory -Force -Path `
        (Join-Path $dist 'vocab'), `
        (Join-Path $dist 'vocab\v01131'), `
        (Join-Path $dist 'server\spire') | Out-Null
    Copy-Item -LiteralPath (Join-Path $repoDir 'mod\bin\Release\net9.0\SpireAdvisor.dll') -Destination $dist
    Copy-Item -LiteralPath $manifest -Destination $dist

    # Bundle full v0.114.0 + v0.113.1 vocab/catalog/removal/localization tables
    foreach ($vf in @('vocab.json', 'catalog.json', 'removal-ratings.json', 'fair-localization-eng.json')) {
        Copy-Item -LiteralPath (Join-Path $vocabDir $vf) -Destination (Join-Path $dist "vocab\$vf")
    }
    foreach ($vf in @('vocab.json', 'catalog.json', 'removal-ratings.json')) {
        Copy-Item -LiteralPath (Join-Path $vocabDir "v01131\$vf") -Destination (Join-Path $dist "vocab\v01131\$vf")
    }

    # Bundle clean local Python inference sidecar (auto-started on game launch, auto-stopped on exit)
    $serverSrc = Join-Path $repoDir 'server'
    foreach ($sf in @('advisor_server.py', 'infer.py', 'mirror_probe.py', 'protocol.py', 'ux_guard.py', 'requirements.txt', 'start_server.ps1', 'start_server.sh')) {
        Copy-Item -LiteralPath (Join-Path $serverSrc $sf) -Destination (Join-Path $dist "server\$sf")
    }
    Get-ChildItem -LiteralPath (Join-Path $serverSrc 'spire') -Filter '*.py' -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $dist "server\spire\$($_.Name)")
    }

    Write-Host "Packaged mod output -> $dist"
    Get-ChildItem -LiteralPath $dist -Recurse -File | ForEach-Object {
        $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLower().Substring(0, 16)
        $rel = $_.FullName.Substring($dist.Length + 1)
        Write-Host ("  {0}  {1,10:N0} B  {2}" -f $sha, $_.Length, $rel)
    }
}

if (-not $Install -and -not $Uninstall) {
    return
}

if (-not $GameDir) { $GameDir = Find-SteamGame }
if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'SlayTheSpire2.exe'))) {
    throw "Not a Slay the Spire 2 directory (SlayTheSpire2.exe missing): $GameDir"
}
$modDir = Join-Path $GameDir 'mods\SpireAdvisor'

if ($Uninstall) {
    if (Test-Path -LiteralPath $modDir) {
        Remove-Item -LiteralPath $modDir -Recurse -Force
        Write-Host "Removed $modDir"
    } else {
        Write-Host "Not installed: $modDir"
    }
    return
}

$ri = Get-Content -LiteralPath (Join-Path $GameDir 'release_info.json') -Raw | ConvertFrom-Json
if ($ri.version -ne $GameVersion) {
    throw "Game version mismatch: installed is $($ri.version), this build targets $GameVersion."
}

# Validate staged build output exists BEFORE touching or deleting existing $modDir.
foreach ($req in @(
    $dist,
    (Join-Path $dist 'SpireAdvisor.dll'),
    (Join-Path $dist 'SpireAdvisor.json')
)) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Build output missing (run without -NoBuild first): $req"
    }
}

$keep = $null
$cfgPath = Join-Path $modDir 'SpireAdvisor.config.json'
if (Test-Path -LiteralPath $cfgPath) { $keep = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 }

$existingModels = Join-Path $modDir 'models'
$modelsBackup = $null
if (Test-Path -LiteralPath $existingModels) {
    $modelsBackup = Join-Path (Split-Path -Parent $modDir) ".SpireAdvisor_models_backup_$PID"
    if (Test-Path -LiteralPath $modelsBackup) { Remove-Item -LiteralPath $modelsBackup -Recurse -Force }
    Move-Item -LiteralPath $existingModels -Destination $modelsBackup -Force
}

try {
    if (Test-Path -LiteralPath $modDir) { Remove-Item -LiteralPath $modDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $modDir | Out-Null
    Copy-Item -Path (Join-Path $dist '*') -Destination $modDir -Recurse -Force
    if ($keep) { [IO.File]::WriteAllText($cfgPath, $keep, (New-Object System.Text.UTF8Encoding($false))) }
} finally {
    if ($modelsBackup -and (Test-Path -LiteralPath $modelsBackup)) {
        New-Item -ItemType Directory -Force -Path $modDir | Out-Null
        $restoredModels = Join-Path $modDir 'models'
        if (Test-Path -LiteralPath $restoredModels) { Remove-Item -LiteralPath $restoredModels -Recurse -Force }
        Move-Item -LiteralPath $modelsBackup -Destination $restoredModels -Force
        Write-Host "Preserved existing models folder -> $restoredModels"
    }
}
Write-Host "Installed SpireAdvisor ($GameVersion) into $modDir"

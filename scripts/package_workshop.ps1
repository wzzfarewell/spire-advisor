<#
Package SpireAdvisor into a ready-to-upload Steam Workshop workspace at workshop\upload\
compatible with Mega Crit's official sts2-mod-uploader (ModUploader.exe).

Output layout:
    workshop\upload\
        workshop.json          # Steam Workshop metadata (rendered from workshop.template.json + description)
        image.png              # Steam Workshop preview image (< 1 MB, copied from workshop\images\workshop_cover.png)
        previews\              # Optional gallery preview images (cleaned on every run)
        mod_id.txt             # Preserved automatically if already present from a previous upload
        content\               # Exact mod payload uploaded to Steam Workshop
            SpireAdvisor.dll
            SpireAdvisor.json
            server\            # Bundled local Python inference sidecar (clean .py/.ps1/.sh only)
            vocab\             # Full v0.114.0 + v0.113.1 compatibility vocab/catalog tables

Usage:
    powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1
    powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1 -DescriptionLang zh -Visibility public
#>
param(
    [switch]$NoBuild,
    [ValidateSet("zh", "en", "both")][string]$DescriptionLang = "zh",
    [ValidateSet("unchanged", "private", "friends_only", "public", "unlisted")][string]$Visibility = "unchanged",
    [string]$ChangeNote = "v1.7.4: Add native-styled real-time win-rate indicator to the left of the run timer in the top bar (toggleable in F11 Settings via show_topbar_winrate, ON by default, works even when F8 hides the main HUD)."
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$buildScript = Join-Path $PSScriptRoot 'build_mod.ps1'
$distDir = Join-Path $repoDir 'dist\SpireAdvisor'
$workshopDir = Join-Path $repoDir 'workshop'
$uploadDir = Join-Path $workshopDir 'upload'
$contentDir = Join-Path $uploadDir 'content'
$previewsDir = Join-Path $uploadDir 'previews'
$coverSrc = Join-Path $workshopDir 'images\workshop_cover.png'
$bannerSrc = Join-Path $workshopDir 'images\workshop_banner_16x9.png'
$templatePath = Join-Path $workshopDir 'workshop.template.json'
$descZhPath = Join-Path $workshopDir 'description_zh.txt'
$descEnPath = Join-Path $workshopDir 'description_en.txt'
$descPaths = switch ($DescriptionLang) {
    'both' { @($descZhPath, $descEnPath) }
    'zh'   { @($descZhPath) }
    'en'   { @($descEnPath) }
}

if (-not $NoBuild) {
    & $buildScript
    if ($LASTEXITCODE -ne 0) { throw "build_mod.ps1 failed" }
}

$requiredDistFiles = @(
    'SpireAdvisor.dll',
    'SpireAdvisor.json',
    'vocab\vocab.json',
    'vocab\catalog.json',
    'vocab\removal-ratings.json',
    'vocab\fair-localization-eng.json',
    'vocab\v01131\vocab.json',
    'vocab\v01131\catalog.json',
    'vocab\v01131\removal-ratings.json',
    'server\advisor_server.py',
    'server\infer.py',
    'server\mirror_probe.py',
    'server\protocol.py',
    'server\ux_guard.py',
    'server\requirements.txt',
    'server\start_server.ps1',
    'server\start_server.sh',
    'server\spire\structured_obs.py',
    'server\spire\public_inputs_v2.py',
    'server\spire\pubv2_rms.py',
    'server\spire\fool_mech.py',
    'server\spire\crystal_mech.py',
    'server\spire\crystal_mech_v2.py',
    'server\spire\class_deck_mech.py',
    'server\spire\combat_tactical_v2.py',
    'server\spire\pile_forecast_v1.py',
    'server\spire\macro_obs_v1.py',
    'server\spire\calc5_inputs.py',
    'server\spire\calc6_inputs.py',
    'server\spire\orb_control_v1.py',
    'server\spire\fool_control_v1.py',
    'server\spire\defect_detail_v1.py',
    'server\spire\ironclad_control_v1.py',
    'server\spire\ironclad_control_v2.py',
    'server\spire\silent_control_v1.py',
    'server\spire\silent_control_v2.py',
    'server\spire\regent_control_v1.py',
    'server\spire\regent_control_v2.py',
    'server\spire\necro_control_v1.py',
    'server\spire\necro_control_v2.py'
)

foreach ($relReq in $requiredDistFiles) {
    $req = Join-Path $distDir $relReq
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Required Workshop packaging input missing: $req"
    }
}
foreach ($req in (@($templatePath) + $descPaths)) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Required Workshop packaging input missing: $req"
    }
}

# Validate ModManifest schema against STS2 v0.114.0 rules
$manifestObj = Get-Content -LiteralPath (Join-Path $distDir 'SpireAdvisor.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($manifestObj.id)) { throw "SpireAdvisor.json missing required 'id'" }
if ($manifestObj.has_dll -ne $true) { throw "SpireAdvisor.json must set has_dll=true" }
$expectedDll = Join-Path $distDir ($manifestObj.id + ".dll")
if (-not (Test-Path -LiteralPath $expectedDll)) { throw "Expected DLL matching manifest id not found: $expectedDll" }

# Preserve existing mod_id.txt if this workspace was already uploaded once
$modIdPath = Join-Path $uploadDir 'mod_id.txt'
$savedModId = if (Test-Path -LiteralPath $modIdPath) { Get-Content -LiteralPath $modIdPath -Raw } else { $null }

if (Test-Path -LiteralPath $contentDir) { Remove-Item -LiteralPath $contentDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $contentDir | Out-Null
Copy-Item -Path (Join-Path $distDir '*') -Destination $contentDir -Recurse -Force

# Strictly purge any transient/generated artifacts from Workshop payload
Get-ChildItem -LiteralPath $contentDir -Recurse -Directory -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -ieq '__pycache__' } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
Get-ChildItem -LiteralPath $contentDir -Recurse -File -Force -ErrorAction SilentlyContinue |
    Where-Object {
        $_.Extension -in @('.pyc', '.pyo', '.log') -or
        $_.Name -ieq 'SpireAdvisor.config.json'
    } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

# Verify all critical bundled files exist in final content/ staging directory
foreach ($relReq in $requiredDistFiles) {
    $staged = Join-Path $contentDir $relReq
    if (-not (Test-Path -LiteralPath $staged)) {
        throw "Staged Workshop content missing required file: $staged"
    }
}

# Render workshop.json from template + selected BBCode description
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$wsObj = Get-Content -LiteralPath $templatePath -Raw -Encoding UTF8 | ConvertFrom-Json
$descParts = foreach ($dp in $descPaths) { [IO.File]::ReadAllText($dp, $utf8NoBom).Trim() }
$descText = $descParts -join "`n`n[hr][/hr]`n`n"
$descBytes = $utf8NoBom.GetByteCount($descText)
if ($descBytes -gt 8000) {
    throw "Workshop description exceeds Steam's 8000 UTF-8 byte limit ($descBytes bytes, $($descText.Length) chars)"
}
$wsObj.description = $descText
if ($Visibility -eq 'unchanged') {
    if ($null -ne $savedModId) {
        $wsObj.visibility = $null
    } else {
        $wsObj.visibility = "private"
    }
} else {
    $wsObj.visibility = $Visibility
}
$wsObj.changeNote = $ChangeNote
$wsJson = $wsObj | ConvertTo-Json -Depth 6
[IO.File]::WriteAllText((Join-Path $uploadDir 'workshop.json'), $wsJson + "`n", $utf8NoBom)

# Copy preview cover image and enforce Steam's strict < 1 MB limit
if (Test-Path -LiteralPath $coverSrc) {
    $coverItem = Get-Item -LiteralPath $coverSrc
    if ($coverItem.Length -ge 1048576) {
        throw "Workshop preview image exceeds Steam's 1 MB limit ($($coverItem.Length) bytes): $coverSrc"
    }
    Copy-Item -LiteralPath $coverSrc -Destination (Join-Path $uploadDir 'image.png') -Force
} else {
    Write-Warning "Cover image not found at $coverSrc; add workshop\images\workshop_cover.png (< 1 MB) before uploading."
}

# Always clean previews/ first, then copy optional gallery banner (natively uploaded by ModUploader v0.2.0)
if (Test-Path -LiteralPath $previewsDir) { Remove-Item -LiteralPath $previewsDir -Recurse -Force }
if (Test-Path -LiteralPath $bannerSrc) {
    $bannerItem = Get-Item -LiteralPath $bannerSrc
    if ($bannerItem.Length -ge 1048576) {
        throw "Workshop gallery banner exceeds Steam's 1 MB limit ($($bannerItem.Length) bytes): $bannerSrc"
    }
    New-Item -ItemType Directory -Force -Path $previewsDir | Out-Null
    Copy-Item -LiteralPath $bannerSrc -Destination (Join-Path $previewsDir '01_showcase.png') -Force
}

if ($null -ne $savedModId) {
    [IO.File]::WriteAllText($modIdPath, $savedModId, $utf8NoBom)
}

# Report packaged summary
$contentFiles = Get-ChildItem -LiteralPath $contentDir -Recurse -File
$contentBytes = ($contentFiles | Measure-Object -Property Length -Sum).Sum
Write-Host ""
Write-Host "Steam Workshop workspace ready -> $uploadDir"
Write-Host ("  content/ : {0} files ({1:N2} MiB)" -f $contentFiles.Count, ($contentBytes / 1MB))
foreach ($f in $contentFiles) {
    $rel = $f.FullName.Substring($uploadDir.Length + 1)
    Write-Host ("    {0,10:N0} B  {1}" -f $f.Length, $rel)
}
foreach ($top in @('workshop.json', 'image.png', 'mod_id.txt')) {
    $p = Join-Path $uploadDir $top
    if (Test-Path -LiteralPath $p) {
        $item = Get-Item -LiteralPath $p
        Write-Host ("  {0,-14} {1,10:N0} B" -f $top, $item.Length)
    }
}
Write-Host ""
Write-Host "Next step: run Mega Crit's sts2-mod-uploader:"
Write-Host "  ModUploader.exe upload -w `"$uploadDir`""

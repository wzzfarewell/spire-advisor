<#
Package Modelib.SpireNet into a ready-to-upload Steam Workshop workspace at workshop-modelib\upload\
compatible with Mega Crit's official sts2-mod-uploader (ModUploader.exe).

Output layout:
    workshop-modelib\upload\
        workshop.json          # Steam Workshop metadata (rendered from workshop-modelib\workshop.template.json)
        image.png              # Steam Workshop preview cover (< 1 MB, 512x512)
        previews\              # Gallery showcase banner (< 1 MB, 1280x720)
        mod_id.txt             # Preserved automatically once published
        content\               # Exact Modelib.SpireNet payload (has_dll=false, has_pck=false, modelib_adapter + modelib_model)

Usage:
    powershell -ExecutionPolicy Bypass -File scripts\package_modelib_workshop.ps1
    powershell -ExecutionPolicy Bypass -File scripts\package_modelib_workshop.ps1 -NoBuild -Visibility public
#>
param(
    [switch]$NoBuild,
    [string]$ModelibDll = "",
    [ValidateSet("zh", "en", "both")][string]$DescriptionLang = "zh",
    [ValidateSet("unchanged", "private", "friends_only", "public", "unlisted")][string]$Visibility = "unchanged",
    [string]$ChangeNote = "v1.6.2: Initial release of standalone Modelib.SpireNet adapter plugin & 6-role Play/Advise model package for Modelib >= 0.10.0 (STS2 v0.114.0)."
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$buildScript = Join-Path $PSScriptRoot 'build_modelib_mod.ps1'
$distDir = Join-Path $repoDir 'dist\Modelib.SpireNet'
$workshopDir = Join-Path $repoDir 'workshop-modelib'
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
    if ($ModelibDll) {
        & $buildScript -ModelibDll $ModelibDll
    } else {
        & $buildScript
    }
    if ($LASTEXITCODE -ne 0) { throw "build_modelib_mod.ps1 failed" }
}

$requiredDistFiles = @(
    'Modelib.SpireNet.json',
    'README.md',
    'THIRD_PARTY_NOTICES.md',
    'adapter\SpireNetAdapter.dll',
    'runner\spirenet_modelib_runner.py',
    'runner\spirenet_envelope.py',
    'runner\modelib_client.py',
    'runner\launch.ps1',
    'runner\launch.sh',
    'runner\infer.py',
    'runner\ux_guard.py',
    'runner\mirror_probe.py',
    'runner\requirements.txt',
    'vocab\vocab.json',
    'vocab\catalog.json',
    'vocab\removal-ratings.json',
    'vocab\fair-localization-eng.json',
    'vocab\v01131\vocab.json',
    'vocab\v01131\catalog.json',
    'vocab\v01131\removal-ratings.json'
)

foreach ($relReq in $requiredDistFiles) {
    $req = Join-Path $distDir $relReq
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Required Modelib.SpireNet Workshop input missing: $req"
    }
}
foreach ($req in (@($templatePath) + $descPaths)) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Required Workshop template/description missing: $req"
    }
}

# Validate ModManifest schema
$manifestObj = Get-Content -LiteralPath (Join-Path $distDir 'Modelib.SpireNet.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifestObj.id -ne 'Modelib.SpireNet') { throw "Unexpected manifest id: $($manifestObj.id)" }
if ($manifestObj.has_dll -ne $false -or $manifestObj.has_pck -ne $false) { throw "Modelib.SpireNet must have has_dll=false and has_pck=false" }
$dep = $manifestObj.dependencies | Where-Object { $_.id -eq 'Modelib' } | Select-Object -First 1
if (-not $dep -or [version]$dep.min_version -lt [version]'0.10.0') {
    throw "Modelib.SpireNet.json must declare dependency Modelib >= 0.10.0"
}

# Preserve existing mod_id.txt if already uploaded once
$modIdPath = Join-Path $uploadDir 'mod_id.txt'
$savedModId = if (Test-Path -LiteralPath $modIdPath) { Get-Content -LiteralPath $modIdPath -Raw } else { $null }

if (Test-Path -LiteralPath $contentDir) { Remove-Item -LiteralPath $contentDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $contentDir | Out-Null
Copy-Item -Path (Join-Path $distDir '*') -Destination $contentDir -Recurse -Force

# Strictly purge transient/forbidden artifacts
Get-ChildItem -LiteralPath $contentDir -Recurse -Directory -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -ieq '__pycache__' } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }

$forbidden = Get-ChildItem -LiteralPath $contentDir -Recurse -File -Force | Where-Object {
    $_.Extension -in @('.pt', '.pdb', '.pyc', '.pyo', '.log') -or
    $_.Name -in @('Modelib.dll', 'sts2.dll', 'sts2.publicized.dll', 'GodotSharp.dll', '0Harmony.dll')
}
if ($forbidden) {
    throw "Forbidden files leaked into Workshop content: $($forbidden.FullName -join ', ')"
}

# Render workshop.json
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$wsObj = Get-Content -LiteralPath $templatePath -Raw -Encoding UTF8 | ConvertFrom-Json
$descParts = foreach ($dp in $descPaths) { [IO.File]::ReadAllText($dp, $utf8NoBom).Trim() }
$descText = $descParts -join "`n`n[hr][/hr]`n`n"
$descBytes = $utf8NoBom.GetByteCount($descText)
if ($descBytes -gt 8000) {
    throw "Workshop description exceeds Steam's 8000 UTF-8 byte limit ($descBytes bytes)"
}
$wsObj.description = $descText
if ($Visibility -eq 'unchanged') {
    if ($null -ne $savedModId) {
        $wsObj.visibility = $null
    } else {
        $wsObj.visibility = "public"
    }
} else {
    $wsObj.visibility = $Visibility
}
$wsObj.changeNote = $ChangeNote
$wsJson = $wsObj | ConvertTo-Json -Depth 6
[IO.File]::WriteAllText((Join-Path $uploadDir 'workshop.json'), $wsJson + "`n", $utf8NoBom)

# Copy cover & banner (< 1 MB)
if (-not (Test-Path -LiteralPath $coverSrc)) { throw "Cover image missing: $coverSrc" }
$coverItem = Get-Item -LiteralPath $coverSrc
if ($coverItem.Length -ge 1048576) { throw "Cover image exceeds 1 MB: $($coverItem.Length) B" }
Copy-Item -LiteralPath $coverSrc -Destination (Join-Path $uploadDir 'image.png') -Force

if (Test-Path -LiteralPath $previewsDir) { Remove-Item -LiteralPath $previewsDir -Recurse -Force }
if (Test-Path -LiteralPath $bannerSrc) {
    $bannerItem = Get-Item -LiteralPath $bannerSrc
    if ($bannerItem.Length -ge 1048576) { throw "Banner image exceeds 1 MB: $($bannerItem.Length) B" }
    New-Item -ItemType Directory -Force -Path $previewsDir | Out-Null
    Copy-Item -LiteralPath $bannerSrc -Destination (Join-Path $previewsDir '01_showcase.png') -Force
}

if ($null -ne $savedModId) {
    [IO.File]::WriteAllText($modIdPath, $savedModId, $utf8NoBom)
}

$contentFiles = Get-ChildItem -LiteralPath $contentDir -Recurse -File
$contentBytes = ($contentFiles | Measure-Object -Property Length -Sum).Sum
$adapterSha = (Get-FileHash -Algorithm SHA256 (Join-Path $contentDir 'adapter\SpireNetAdapter.dll')).Hash.ToLowerInvariant()
Write-Host ""
Write-Host "Modelib.SpireNet Steam Workshop workspace ready -> $uploadDir"
Write-Host ("  content/    : {0} files ({1:N2} MiB)" -f $contentFiles.Count, ($contentBytes / 1MB))
Write-Host ("  adapter SHA : {0}" -f $adapterSha)
Write-Host ("  desc UTF-8  : {0} / 8000 bytes" -f $descBytes)
Write-Host ("  cover/banner: {0:N0} B / {1:N0} B" -f $coverItem.Length, (Get-Item -LiteralPath $bannerSrc).Length)

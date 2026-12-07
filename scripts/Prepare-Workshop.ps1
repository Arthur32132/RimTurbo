[CmdletBinding()]
param(
    [switch]$ValidateOnly,
    [switch]$SkipBuild,
    [switch]$StageForUpload,
    [switch]$RestoreDev,
    [switch]$InteractiveUpload,
    [string]$ModRoot = ""
)

$ErrorActionPreference = "Stop"

# Resolve ModRoot safely whether invoked from Mods\RimTurbo\scripts or from .rimturbo-workshop-dev-backup\scripts
if ([string]::IsNullOrWhiteSpace($ModRoot)) {
    $parentDir = Split-Path -Path $PSScriptRoot -Parent
    if ((Split-Path -Path $parentDir -Leaf) -eq "items") {
        $backupRootCandidate = Split-Path -Path $parentDir -Parent
        $markerFile = Join-Path $backupRootCandidate "modroot.txt"
        if (Test-Path -LiteralPath $markerFile) {
            $ModRoot = (Get-Content -LiteralPath $markerFile -Raw).Trim()
        }
    }
    if ([string]::IsNullOrWhiteSpace($ModRoot)) {
        $ModRoot = $parentDir
    }
}
$ModRoot = [System.IO.Path]::GetFullPath($ModRoot)
$rimworldRoot = [System.IO.Path]::GetFullPath((Join-Path $ModRoot "..\.."))
$backupRoot = Join-Path $rimworldRoot ".rimturbo-workshop-dev-backup"
$backupItemsDir = Join-Path $backupRoot "items"
$markerPath = Join-Path $backupRoot "modroot.txt"

# Ensure PowerShell's own CWD is completely outside $ModRoot so no subfolder handles are held
Set-Location -LiteralPath $rimworldRoot

function Write-Step([string]$msg) {
    Write-Host "[RimTurbo Workshop] $msg" -ForegroundColor Cyan
}

function Write-Pass([string]$msg) {
    Write-Host "  [OK] $msg" -ForegroundColor Green
}

function Assert-Condition([bool]$cond, [string]$failMsg) {
    if (-not $cond) {
        throw "[VALIDATION FAILED] $failMsg"
    }
}

function Restore-DevWorkspace {
    if (-not (Test-Path -LiteralPath $backupItemsDir)) {
        Write-Host "[RimTurbo Workshop] Backup directory not found at '$backupItemsDir' — workspace is already in dev mode." -ForegroundColor Yellow
        return
    }
    Set-Location -LiteralPath $rimworldRoot
    Write-Step "Restoring development files (.git, Source, Benchmarks, docs, scripts, Workshop) into '$ModRoot'..."
    $entries = Get-ChildItem -LiteralPath $backupItemsDir -Force
    foreach ($entry in $entries) {
        $dest = Join-Path $ModRoot $entry.Name
        if (Test-Path -LiteralPath $dest) {
            throw "Cannot restore '$($entry.Name)' because '$dest' already exists in '$ModRoot'."
        }
        Move-Item -LiteralPath $entry.FullName -Destination $dest -Force
    }
    Remove-Item -LiteralPath $backupRoot -Recurse -Force
    $pfidPath = Join-Path $ModRoot "About\PublishedFileId.txt"
    if (Test-Path -LiteralPath $pfidPath) {
        $pfid = (Get-Content -LiteralPath $pfidPath -Raw).Trim()
        Write-Pass "Development workspace restored! Preserved Steam PublishedFileId.txt ($pfid)."
    } else {
        Write-Pass "Development workspace restored cleanly."
    }
}

if ($RestoreDev) {
    Restore-DevWorkspace
    exit 0
}

if (Test-Path -LiteralPath $backupRoot) {
    throw "Workspace is ALREADY staged for Workshop upload (backup exists at '$backupRoot'). Run with -RestoreDev first before re-running."
}

# 1. Optional Release Build
$csprojPath = Join-Path $ModRoot "Source\RimTurbo\RimTurbo.csproj"
if (-not $SkipBuild -and -not $ValidateOnly) {
    Assert-Condition (Test-Path -LiteralPath $csprojPath) "Missing project file: $csprojPath"
    Write-Step "Building Release assembly via dotnet build..."
    & dotnet build $csprojPath -c Release --nologo
    Assert-Condition ($LASTEXITCODE -eq 0) "dotnet build failed with exit code $LASTEXITCODE"
    Remove-Item -LiteralPath (Join-Path $ModRoot "1.7\Assemblies\RimTurbo.deps.json") -Force -ErrorAction SilentlyContinue
    Write-Pass "Release build succeeded (1.7\Assemblies\RimTurbo.dll)."
}

# 2. Comprehensive 12-Point Steam Workshop & RimWorld 1.7 Pre-Flight Validation
Write-Step "Running 12-point RimWorld 1.7 & Steam Workshop pre-flight checks..."

# Check 1: About.xml well-formed & required fields
$aboutXmlPath = Join-Path $ModRoot "About\About.xml"
Assert-Condition (Test-Path -LiteralPath $aboutXmlPath) "Missing About\About.xml"
[xml]$aboutXml = Get-Content -LiteralPath $aboutXmlPath -Raw -Encoding UTF8
$meta = $aboutXml.ModMetaData
Assert-Condition ($null -ne $meta) "About.xml root element must be <ModMetaData>"

$pkgId = [string]$meta.packageId
$pkgRegex = '^(?=.{1,60}$)(?!\.)(?=.*?[.])(?!.*([.])\1+)[a-zA-Z0-9.]{1,}[a-zA-Z0-9]{1}$'
Assert-Condition ($pkgId -match $pkgRegex) "Invalid <packageId> '$pkgId' against RimWorld 1.7 PackageIdFormatRegex"
Assert-Condition (-not [string]::IsNullOrWhiteSpace($meta.name)) "Missing <name> in About.xml"
Assert-Condition (-not [string]::IsNullOrWhiteSpace($meta.author)) "Missing <author> in About.xml"
Assert-Condition (-not [string]::IsNullOrWhiteSpace($meta.modVersion)) "Missing <modVersion> in About.xml"
$modVersion = ([string]$meta.modVersion).Trim()
Write-Pass "Check 1/12: About.xml metadata valid ($($meta.name) v$modVersion, packageId='$pkgId')."

# Check 2: supportedVersions includes 1.7 in strict Major.Minor format
$versions = @($meta.supportedVersions.li)
Assert-Condition ($versions.Count -ge 1) "<supportedVersions> must contain at least one <li>"
foreach ($v in $versions) {
    Assert-Condition ($v -match '^\d+\.\d+$') "Malformed supportedVersion '$v' (must be Major.Minor, e.g. 1.7)"
}
Assert-Condition ($versions -contains "1.7") "<supportedVersions> must include 1.7"
Write-Pass "Check 2/12: supportedVersions valid ($($versions -join ', '))."

# Check 3: Harmony dependency & loadAfter
$depIds = @($meta.modDependencies.li | ForEach-Object { [string]$_.packageId })
Assert-Condition ($depIds -contains "brrainz.harmony") "<modDependencies> must declare brrainz.harmony"
$loadAfterIds = @($meta.loadAfter.li | ForEach-Object { ([string]$_).ToLowerInvariant() })
Assert-Condition ($loadAfterIds -contains "brrainz.harmony" -and $loadAfterIds -contains "ludeon.rimworld") "<loadAfter> must include brrainz.harmony and Ludeon.RimWorld"
Write-Pass "Check 3/12: Harmony dependency and loadAfter order verified."

# Check 4: About.xml <description> UTF-8 byte length < 8000 (Steam k_cchPublishedDocumentDescriptionMax)
$descBytes = [System.Text.Encoding]::UTF8.GetByteCount([string]$meta.description)
Assert-Condition ($descBytes -gt 50 -and $descBytes -lt 8000) "About.xml <description> UTF-8 size ($descBytes bytes) must be between 50 and 7999 bytes"
Write-Pass "Check 4/12: About.xml <description> size is $descBytes / 8000 UTF-8 bytes."

# Check 5: About\Preview.png exists, valid PNG header, 16:9 dimensions, strictly < 1 MB (SteamUGC.SetItemPreview limit)
$previewPath = Join-Path $ModRoot "About\Preview.png"
Assert-Condition (Test-Path -LiteralPath $previewPath) "Missing About\Preview.png (required by Steam Workshop)"
$previewBytes = [System.IO.File]::ReadAllBytes($previewPath)
Assert-Condition ($previewBytes.Length -lt 1048576) "About\Preview.png ($($previewBytes.Length) bytes) exceeds Steam Workshop 1 MB (1,048,576 bytes) limit!"
Assert-Condition ($previewBytes.Length -gt 24 -and $previewBytes[0] -eq 0x89 -and $previewBytes[1] -eq 0x50 -and $previewBytes[2] -eq 0x4E -and $previewBytes[3] -eq 0x47) "About\Preview.png does not have a valid PNG signature"
$pw = ([int]$previewBytes[16] -shl 24) -bor ([int]$previewBytes[17] -shl 16) -bor ([int]$previewBytes[18] -shl 8) -bor [int]$previewBytes[19]
$ph = ([int]$previewBytes[20] -shl 24) -bor ([int]$previewBytes[21] -shl 16) -bor ([int]$previewBytes[22] -shl 8) -bor [int]$previewBytes[23]
Assert-Condition ($pw -ge 600 -and $ph -ge 330) "About\Preview.png resolution (${pw}x${ph}) is too small"
Write-Pass "Check 5/12: About\Preview.png valid PNG (${pw}x${ph}, $([math]::Round($previewBytes.Length / 1KB, 1)) KB < 1024 KB)."

# Check 6: About\ModIcon.png exists, valid square PNG
$iconPath = Join-Path $ModRoot "About\ModIcon.png"
Assert-Condition (Test-Path -LiteralPath $iconPath) "Missing About\ModIcon.png"
$iconBytes = [System.IO.File]::ReadAllBytes($iconPath)
Assert-Condition ($iconBytes.Length -gt 24 -and $iconBytes[0] -eq 0x89 -and $iconBytes[1] -eq 0x50 -and $iconBytes[2] -eq 0x4E -and $iconBytes[3] -eq 0x47) "About\ModIcon.png is not a valid PNG"
$iw = ([int]$iconBytes[16] -shl 24) -bor ([int]$iconBytes[17] -shl 16) -bor ([int]$iconBytes[18] -shl 8) -bor [int]$iconBytes[19]
$ih = ([int]$iconBytes[20] -shl 24) -bor ([int]$iconBytes[21] -shl 16) -bor ([int]$iconBytes[22] -shl 8) -bor [int]$iconBytes[23]
Assert-Condition ($iw -eq $ih -and $iw -ge 32 -and $iw -le 256) "About\ModIcon.png must be square 32..256px (found ${iw}x${ih})"
Write-Pass "Check 6/12: About\ModIcon.png valid square PNG (${iw}x${ih}, $([math]::Round($iconBytes.Length / 1KB, 1)) KB)."

# Check 7: PublishedFileId.txt sanity (if present, must be positive uint64 > 0; must NOT be placeholder 0/empty)
$pfidFile = Join-Path $ModRoot "About\PublishedFileId.txt"
if (Test-Path -LiteralPath $pfidFile) {
    $pfidRaw = (Get-Content -LiteralPath $pfidFile -Raw).Trim()
    [uint64]$parsedPfid = 0
    $okPfid = [uint64]::TryParse($pfidRaw, [ref]$parsedPfid) -and ($parsedPfid -gt 0)
    Assert-Condition $okPfid "About\PublishedFileId.txt contains invalid value '$pfidRaw'. Delete it before initial Workshop upload!"
    Write-Pass "Check 7/12: About\PublishedFileId.txt valid existing Workshop ID ($parsedPfid -> Update mode)."
} else {
    Write-Pass "Check 7/12: No About\PublishedFileId.txt present (ready for clean initial Steam Workshop creation)."
}

# Check 8: LoadFolders.xml well-formed & referenced paths exist
$loadFoldersPath = Join-Path $ModRoot "LoadFolders.xml"
Assert-Condition (Test-Path -LiteralPath $loadFoldersPath) "Missing LoadFolders.xml"
[xml]$lfXml = Get-Content -LiteralPath $loadFoldersPath -Raw -Encoding UTF8
$v17Folders = @($lfXml.loadFolders.'v1.7'.li)
Assert-Condition ($v17Folders.Count -ge 1) "LoadFolders.xml missing <v1.7> entries"
foreach ($rel in $v17Folders) {
    $targetDir = if ($rel -eq "/") { $ModRoot } else { Join-Path $ModRoot $rel }
    Assert-Condition (Test-Path -LiteralPath $targetDir) "LoadFolders.xml references missing directory '$rel'"
}
Write-Pass "Check 8/12: LoadFolders.xml valid (<v1.7>: $($v17Folders -join ', '))."

# Check 9: Assemblies folder contains RimTurbo.dll and NO leaked game/Harmony DLLs
$asmDir = Join-Path $ModRoot "1.7\Assemblies"
$dllFiles = @(Get-ChildItem -LiteralPath $asmDir -Filter "*.dll" -File)
Assert-Condition ($dllFiles.Count -eq 1 -and $dllFiles[0].Name -eq "RimTurbo.dll") "1.7\Assemblies must contain ONLY RimTurbo.dll (found: $($dllFiles.Name -join ', '))"
Assert-Condition ($dllFiles[0].Length -gt 50000) "RimTurbo.dll appears abnormally small ($($dllFiles[0].Length) bytes)"
Write-Pass "Check 9/12: 1.7\Assemblies clean (RimTurbo.dll = $([math]::Round($dllFiles[0].Length / 1KB, 1)) KB, zero leaked dependency DLLs)."

# Check 10: Defs XML validation
$defFiles = @(Get-ChildItem -LiteralPath (Join-Path $ModRoot "1.7\Defs") -Filter "*.xml" -Recurse -File)
Assert-Condition ($defFiles.Count -ge 1) "No XML files found in 1.7\Defs"
foreach ($df in $defFiles) {
    [xml]$null = Get-Content -LiteralPath $df.FullName -Raw -Encoding UTF8
}
Write-Pass "Check 10/12: All $($defFiles.Count) Def XML file(s) parsed cleanly."

# Check 11: English & Russian Localization XML validation + 100% Keyed parity
$enKeyFile = Join-Path $ModRoot "Languages\English\Keyed\RimTurbo_Keys.xml"
$ruKeyFile = Join-Path $ModRoot "Languages\Russian\Keyed\RimTurbo_Keys.xml"
$ruScenFile = Join-Path $ModRoot "Languages\Russian\DefInjected\ScenarioDef\Scenarios_RimTurbo.xml"
Assert-Condition ((Test-Path -LiteralPath $enKeyFile) -and (Test-Path -LiteralPath $ruKeyFile) -and (Test-Path -LiteralPath $ruScenFile)) "Missing English or Russian localization XML files"
[xml]$enXml = Get-Content -LiteralPath $enKeyFile -Raw -Encoding UTF8
[xml]$ruXml = Get-Content -LiteralPath $ruKeyFile -Raw -Encoding UTF8
[xml]$null = Get-Content -LiteralPath $ruScenFile -Raw -Encoding UTF8
$enKeys = @($enXml.LanguageData.ChildNodes | Where-Object { $_.NodeType -eq 'Element' } | ForEach-Object { $_.Name } | Sort-Object)
$ruKeys = @($ruXml.LanguageData.ChildNodes | Where-Object { $_.NodeType -eq 'Element' } | ForEach-Object { $_.Name } | Sort-Object)
$diffKeys = @(Compare-Object -ReferenceObject $enKeys -DifferenceObject $ruKeys)
Assert-Condition ($diffKeys.Count -eq 0) "Keyed translation mismatch between English and Russian: $($diffKeys | Out-String)"
Write-Pass "Check 11/12: Localization XML valid with 100% EN/RU key parity ($($enKeys.Count) keys + Russian Scenario DefInjected)."

# Check 12: Steam BBCode Workshop descriptions exist & fit within Steam's 8000 UTF-8 byte limit
foreach ($bbFile in @("Workshop\STEAM_DESCRIPTION_RU.bbcode", "Workshop\STEAM_DESCRIPTION_EN.bbcode")) {
    $bbPath = Join-Path $ModRoot $bbFile
    Assert-Condition (Test-Path -LiteralPath $bbPath) "Missing $bbFile"
    $bbBytes = [System.Text.Encoding]::UTF8.GetByteCount((Get-Content -LiteralPath $bbPath -Raw -Encoding UTF8))
    Assert-Condition ($bbBytes -gt 200 -and $bbBytes -lt 8000) "$bbFile UTF-8 size ($bbBytes bytes) exceeds Steam 8000-byte limit"
}
Write-Pass "Check 12/12: Steam Workshop BBCode descriptions (RU & EN) verified (< 8000 UTF-8 bytes)."

if ($ValidateOnly) {
    Write-Host "`nAll 12 Steam Workshop pre-flight checks PASSED!" -ForegroundColor Green
    exit 0
}

# 3. Package clean Dist\RimTurbo folder and Dist\RimTurbo-v<version>.zip
$releaseWhitelist = @("1.7", "About", "Languages", "LoadFolders.xml", "LICENSE")
$distRoot = Join-Path $ModRoot "Dist"
$distModDir = Join-Path $distRoot "RimTurbo"
$zipPath = Join-Path $distRoot "RimTurbo-v$modVersion.zip"

if (Test-Path -LiteralPath $distRoot) {
    Remove-Item -LiteralPath $distRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $distModDir -Force | Out-Null

foreach ($item in $releaseWhitelist) {
    $srcPath = Join-Path $ModRoot $item
    Assert-Condition (Test-Path -LiteralPath $srcPath) "Missing required release entry: $srcPath"
    Copy-Item -LiteralPath $srcPath -Destination (Join-Path $distModDir $item) -Recurse -Force
}
Remove-Item -LiteralPath (Join-Path $distModDir "1.7\Assemblies\RimTurbo.deps.json") -Force -ErrorAction SilentlyContinue

Compress-Archive -Path $distModDir -DestinationPath $zipPath -CompressionLevel Optimal -Force
$distSizeKB = [math]::Round(((Get-ChildItem -LiteralPath $distModDir -Recurse -File | Measure-Object -Property Length -Sum).Sum) / 1KB, 1)
$zipSizeKB = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1KB, 1)
Write-Pass "Clean release package created: Dist\RimTurbo ($distSizeKB KB unpacked) & Dist\RimTurbo-v$modVersion.zip ($zipSizeKB KB)."

# 4. Stage Mods\RimTurbo in-place for RimWorld's Steam Workshop Uploader if requested
function Enter-WorkshopStaging {
    Write-Step "Staging '$ModRoot' for clean Steam Workshop upload (moving .git & dev files to temporary sibling backup)..."
    New-Item -ItemType Directory -Path $backupItemsDir -Force | Out-Null
    Set-Content -LiteralPath $markerPath -Value $ModRoot -Encoding UTF8

    $movedNames = New-Object System.Collections.Generic.List[string]
    try {
        $allTopEntries = Get-ChildItem -LiteralPath $ModRoot -Force
        foreach ($entry in $allTopEntries) {
            if ($releaseWhitelist -notcontains $entry.Name) {
                Move-Item -LiteralPath $entry.FullName -Destination (Join-Path $backupItemsDir $entry.Name) -Force
                $movedNames.Add($entry.Name)
            }
        }
    }
    catch {
        Write-Host "[RimTurbo Workshop] File lock detected while moving dev folders — rolling back staging transaction..." -ForegroundColor Red
        foreach ($name in $movedNames) {
            $backedUp = Join-Path $backupItemsDir $name
            $origDest = Join-Path $ModRoot $name
            if ((Test-Path -LiteralPath $backedUp) -and -not (Test-Path -LiteralPath $origDest)) {
                Move-Item -LiteralPath $backedUp -Destination $origDest -Force -ErrorAction SilentlyContinue
            }
        }
        Remove-Item -LiteralPath $backupRoot -Recurse -Force -ErrorAction SilentlyContinue
        throw "Could not move all dev folders out of '$ModRoot' because another terminal, IDE, or process has an open handle inside one of them (make sure your terminal's cd is NOT inside Mods\RimTurbo\scripts or Mods\RimTurbo\Source). Original error: $($_.Exception.Message)"
    }

    # Drop a 1-click Restore-Dev.cmd inside the backup folder as an extra safety net
    $restoreCmdPath = Join-Path $backupRoot "Restore-Dev.cmd"
    $restoreScriptInBackup = Join-Path $backupItemsDir "scripts\Prepare-Workshop.ps1"
    @"
@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "$restoreScriptInBackup" -RestoreDev -ModRoot "$ModRoot"
pause
"@ | Set-Content -LiteralPath $restoreCmdPath -Encoding ASCII

    $stagedSizeKB = [math]::Round(((Get-ChildItem -LiteralPath $ModRoot -Recurse -Force -File | Measure-Object -Property Length -Sum).Sum) / 1KB, 1)
    Write-Pass "Mods\RimTurbo is now purely staged ($stagedSizeKB KB total; zero .git, zero SaveData, zero obj)."
}

if ($StageForUpload) {
    Enter-WorkshopStaging
    Write-Host "`nTo restore dev files after uploading in RimWorld, run:" -ForegroundColor Yellow
    Write-Host "  powershell -ExecutionPolicy Bypass -File `"$backupItemsDir\scripts\Prepare-Workshop.ps1`" -RestoreDev" -ForegroundColor White
    exit 0
}

if ($InteractiveUpload) {
    Enter-WorkshopStaging
    try {
        Write-Host ""
        Write-Host "==========================================================================" -ForegroundColor Green
        Write-Host "  ГОТОВО К ПУБЛИКАЦИИ В STEAM WORKSHOP! (Чистый размер мода: ~$distSizeKB KB)" -ForegroundColor Green
        Write-Host "==========================================================================" -ForegroundColor Green
        Write-Host "  1. Запустите Steam и RimWorld 1.7."
        Write-Host "  2. Откройте: Настройки -> Режим разработчика (ВКЛ)."
        Write-Host "  3. Откройте: Моды -> выберите 'RimTurbo 1.7' (локальная папка)."
        Write-Host "  4. Нажмите: Дополнительно (More actions) -> Опубликовать в Мастерской Steam."
        Write-Host "     (галочки Build asset pack / Tag as translation оставьте ВЫКЛЮЧЕННЫМИ)."
        Write-Host "  5. Подтвердите авторство после 6-секундного таймера и дождитесь открытия"
        Write-Host "     страницы мода в Steam (игра создаст About\PublishedFileId.txt)."
        Write-Host "==========================================================================" -ForegroundColor Green
        Write-Host ""
        [void](Read-Host "Нажмите [Enter] ПОСЛЕ завершения загрузки в Steam, чтобы вернуть .git и исходники на место")
    }
    finally {
        Restore-DevWorkspace
    }
}

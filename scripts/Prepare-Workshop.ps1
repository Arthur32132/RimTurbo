[CmdletBinding()]
param(
    [switch]$ValidateOnly,
    [switch]$SkipBuild,
    [switch]$StageForUpload,
    [switch]$RestoreDev,
    [switch]$InteractiveUpload,
    [switch]$PauseAfterRestore,
    [string]$ModRoot = ""
)

$ErrorActionPreference = "Stop"

function Read-TextTrimmed([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) {
        return ""
    }
    return [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8).Trim()
}

# Resolve ModRoot safely whether invoked from Mods\RimTurbo\scripts, %TEMP%, or .rimturbo-workshop-dev-backup\items\scripts
if ([string]::IsNullOrWhiteSpace($ModRoot)) {
    $parentDir = Split-Path -Path $PSScriptRoot -Parent
    if ((Split-Path -Path $parentDir -Leaf) -eq "items") {
        $backupRootCandidate = Split-Path -Path $parentDir -Parent
        $markerFile = Join-Path $backupRootCandidate "modroot.txt"
        $fromMarker = Read-TextTrimmed $markerFile
        if (-not [string]::IsNullOrWhiteSpace($fromMarker)) {
            $ModRoot = $fromMarker
        }
    }
    if ([string]::IsNullOrWhiteSpace($ModRoot)) {
        $ModRoot = $parentDir
    }
}
$ModRoot = [System.IO.Path]::GetFullPath($ModRoot.TrimEnd('\', '/'))

# Place .rimturbo-workshop-dev-backup in <RimWorld>\ when inside <RimWorld>\Mods\RimTurbo
# (so RimWorld's ModLister never scans Mods\.rimturbo-workshop-dev-backup as a mod),
# or directly alongside $ModRoot when cloned into an external directory.
$modParent = Split-Path -Path $ModRoot -Parent
if ([string]::IsNullOrWhiteSpace($modParent)) {
    throw "ModRoot '$ModRoot' cannot be a drive root."
}
$isInsideModsFolder = ((Split-Path -Path $modParent -Leaf) -ieq "Mods")
$safeWorkingDir = if ($isInsideModsFolder -and -not [string]::IsNullOrWhiteSpace((Split-Path -Path $modParent -Parent))) {
    [System.IO.Path]::GetFullPath((Split-Path -Path $modParent -Parent))
} else {
    [System.IO.Path]::GetFullPath($modParent)
}
$backupRoot = Join-Path $safeWorkingDir ".rimturbo-workshop-dev-backup"
$backupItemsDir = Join-Path $backupRoot "items"
$markerPath = Join-Path $backupRoot "modroot.txt"

$origCallerLocation = (Get-Location).Path
function Restore-CallerLocation {
    if (-not [string]::IsNullOrWhiteSpace($origCallerLocation) -and (Test-Path -LiteralPath $origCallerLocation)) {
        try {
            Set-Location -LiteralPath $origCallerLocation
            [System.IO.Directory]::SetCurrentDirectory($origCallerLocation)
        } catch {}
    }
}

# Ensure BOTH PowerShell's $PWD and the Win32 process CurrentDirectory handle are outside $ModRoot and $backupRoot during staging
Set-Location -LiteralPath $env:TEMP
[System.IO.Directory]::SetCurrentDirectory($env:TEMP)

if (-not ("RimTurboStagingGuard" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public static class RimTurboStagingGuard
{
    public delegate bool ConsoleCtrlDelegate(uint ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handlerRoutine, bool add);

    private static readonly object Sync = new object();

    private static bool IsReplaceableName(string name)
    {
        return string.Equals(name, "Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Desktop.ini", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, ".DS_Store", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Dist", StringComparison.OrdinalIgnoreCase);
    }

    private static ConsoleCtrlDelegate _handler;
    private static string _modRoot;
    private static string _backupRoot;
    private static string _backupItemsDir;
    private static bool _armed;

    public static void Arm(string modRoot, string backupRoot, string backupItemsDir)
    {
        lock (Sync)
        {
            _modRoot = modRoot;
            _backupRoot = backupRoot;
            _backupItemsDir = backupItemsDir;
            _armed = true;
            if (_handler == null)
            {
                _handler = new ConsoleCtrlDelegate(OnConsoleCtrl);
                SetConsoleCtrlHandler(_handler, true);
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            }
        }
    }

    public static int Restore(string modRoot, string backupRoot, string backupItemsDir, out string errorMessage)
    {
        lock (Sync)
        {
            _armed = false;
            return PerformRestoreCore(modRoot, backupRoot, backupItemsDir, out errorMessage);
        }
    }

    private static void OnProcessExit(object sender, EventArgs e)
    {
        lock (Sync)
        {
            if (_armed)
            {
                _armed = false;
                string ignored;
                PerformRestoreCore(_modRoot, _backupRoot, _backupItemsDir, out ignored);
            }
        }
    }

    private static bool OnConsoleCtrl(uint ctrlType)
    {
        lock (Sync)
        {
            if (_armed)
            {
                _armed = false;
                string ignored;
                PerformRestoreCore(_modRoot, _backupRoot, _backupItemsDir, out ignored);
            }
        }
        return false;
    }

    private static int PerformRestoreCore(string modRoot, string backupRoot, string backupItemsDir, out string errorMessage)
    {
        errorMessage = null;
        int movedCount = 0;
        List<string> errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(backupItemsDir) && Directory.Exists(backupItemsDir))
        {
            Directory.CreateDirectory(modRoot);
            FileSystemInfo[] entries = new DirectoryInfo(backupItemsDir).GetFileSystemInfos();
            foreach (FileSystemInfo entry in entries)
            {
                string dest = Path.Combine(modRoot, entry.Name);
                try
                {
                    if (Directory.Exists(dest) || File.Exists(dest))
                    {
                        if (IsReplaceableName(entry.Name))
                        {
                            if (Directory.Exists(dest)) Directory.Delete(dest, true);
                            else File.Delete(dest);
                        }
                        else
                        {
                            errors.Add("Target already exists: " + dest);
                            continue;
                        }
                    }

                    if (entry is DirectoryInfo)
                    {
                        Directory.Move(entry.FullName, dest);
                    }
                    else
                    {
                        File.Move(entry.FullName, dest);
                    }
                    movedCount++;
                }
                catch (Exception ex)
                {
                    errors.Add(entry.Name + ": " + ex.Message);
                }
            }

            if (errors.Count == 0)
            {
                try { Directory.Delete(backupItemsDir, true); } catch { }
            }
        }

        if (errors.Count == 0 && !string.IsNullOrWhiteSpace(backupRoot) && Directory.Exists(backupRoot))
        {
            foreach (string auxFile in new[] { "modroot.txt", "Restore-Dev.cmd" })
            {
                string p = Path.Combine(backupRoot, auxFile);
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }

            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    if (Directory.Exists(backupRoot))
                    {
                        Directory.Delete(backupRoot, true);
                    }
                    break;
                }
                catch
                {
                    Thread.Sleep(40);
                }
            }
        }

        if (errors.Count > 0)
        {
            errorMessage = string.Join("; ", errors);
        }
        return movedCount;
    }
}
"@
}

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

function Test-HasBackedUpItems {
    if (-not (Test-Path -LiteralPath $backupItemsDir)) {
        return $false
    }
    return (@(Get-ChildItem -LiteralPath $backupItemsDir -Force -ErrorAction SilentlyContinue).Count -gt 0)
}

function Restore-DevWorkspace {
    Set-Location -LiteralPath $env:TEMP
    [System.IO.Directory]::SetCurrentDirectory($env:TEMP)
    $hadItems = Test-HasBackedUpItems
    $hadBackupRoot = Test-Path -LiteralPath $backupRoot

    if (-not $hadItems -and -not $hadBackupRoot) {
        Write-Host "[RimTurbo Workshop] Backup directory not found at '$backupRoot' — workspace is already in dev mode." -ForegroundColor Yellow
        return
    }

    if ($hadItems) {
        Write-Step "Restoring development files (.git, Source, Benchmarks, docs, scripts, Workshop) into '$ModRoot'..."
    }

    $restoreErr = $null
    $movedCount = [RimTurboStagingGuard]::Restore($ModRoot, $backupRoot, $backupItemsDir, [ref]$restoreErr)
    if (-not [string]::IsNullOrWhiteSpace($restoreErr)) {
        throw "Partial or failed workspace restore: $restoreErr"
    }

    $pfidPath = Join-Path $ModRoot "About\PublishedFileId.txt"
    if (Test-Path -LiteralPath $pfidPath) {
        $pfid = Read-TextTrimmed $pfidPath
        Write-Pass "Development workspace restored ($movedCount items)! Preserved Steam PublishedFileId.txt ($pfid)."
    } elseif ($hadItems) {
        Write-Pass "Development workspace restored cleanly ($movedCount items)."
    } else {
        Write-Pass "Cleaned up leftover empty staging directory '$backupRoot'."
    }
}

if ($RestoreDev) {
    Restore-DevWorkspace
    if ($PauseAfterRestore -and [Environment]::UserInteractive -and -not [Console]::IsInputRedirected) {
        Write-Host ""
        [void](Read-Host "Нажмите [Enter], чтобы закрыть окно")
    }
    Restore-CallerLocation
    exit 0
}

# Auto-clean empty shell $backupRoot if items were already restored (prevents permanent lockout if Explorer held a view handle)
if ((Test-Path -LiteralPath $backupRoot) -and -not (Test-HasBackedUpItems)) {
    $cleanupErr = $null
    [void][RimTurboStagingGuard]::Restore($ModRoot, $backupRoot, $backupItemsDir, [ref]$cleanupErr)
}

if (Test-HasBackedUpItems) {
    throw "Workspace is ALREADY staged for Workshop upload (active backup exists at '$backupRoot'). Run '$backupRoot\Restore-Dev.cmd' or invoke Prepare-Workshop.ps1 -RestoreDev first."
}

# 1. Optional Release Build
$csprojPath = Join-Path $ModRoot "Source\RimTurbo\RimTurbo.csproj"
$targetDllPath = Join-Path $ModRoot "1.7\Assemblies\RimTurbo.dll"
$outOfPlaceAsmDir = $null

function Test-HasLeakedLocalBuildPath([string]$binaryPath) {
    if (-not (Test-Path -LiteralPath $binaryPath)) {
        return $false
    }
    $rawText = [System.Text.Encoding]::UTF8.GetString([System.IO.File]::ReadAllBytes($binaryPath))
    return [regex]::IsMatch($rawText, '(?i)[a-z]:\\[a-z0-9_.\- ()][^\x00-\x1f"<>|:*?\uFFFD]{2,200}')
}

if (-not $SkipBuild -and -not $ValidateOnly) {
    Assert-Condition (Test-Path -LiteralPath $csprojPath) "Missing project file: $csprojPath"
    $dllLocked = $false
    if (Test-Path -LiteralPath $targetDllPath) {
        try {
            $fs = [System.IO.File]::Open($targetDllPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
            $fs.Dispose()
        }
        catch {
            $dllLocked = $true
        }
    }

    if ($dllLocked) {
        $dllWriteUtc = (Get-Item -LiteralPath $targetDllPath).LastWriteTimeUtc
        $buildInputExts = @(".cs", ".csproj", ".props", ".targets")
        $latestSourceInput = Get-ChildItem -LiteralPath (Join-Path $ModRoot "Source") -Recurse -File |
            Where-Object { $buildInputExts -contains $_.Extension.ToLowerInvariant() -and $_.FullName -notmatch '[\\/](?:bin|obj)[\\/]' } |
            Sort-Object LastWriteTimeUtc -Descending |
            Select-Object -First 1
        $targetPdbPath = Join-Path $ModRoot "1.7\Assemblies\RimTurbo.pdb"
        $hasUnsanitizedPaths = (Test-HasLeakedLocalBuildPath $targetDllPath) -or (Test-HasLeakedLocalBuildPath $targetPdbPath)

        if ($StageForUpload -or $InteractiveUpload) {
            if ($null -ne $latestSourceInput -and $dllWriteUtc -lt $latestSourceInput.LastWriteTimeUtc) {
                throw "1.7\Assemblies\RimTurbo.dll is locked by running RimWorld.exe AND '$($latestSourceInput.Name)' was modified more recently than RimTurbo.dll. Close RimWorld first so the updated assembly can be compiled in-place (or pass -SkipBuild)."
            }
            if ($hasUnsanitizedPaths) {
                throw "1.7\Assemblies\RimTurbo.dll or RimTurbo.pdb is locked by running RimWorld.exe AND still embeds unsanitized local Windows build paths. Close RimWorld first so PathMap-sanitized assemblies can be compiled in-place."
            }
            Write-Host "[RimTurbo Workshop] RimWorld.exe is running (RimTurbo.dll is open, deterministic, and up-to-date) — skipping in-place rebuild." -ForegroundColor Yellow
        }
        else {
            $outOfPlaceAsmDir = Join-Path $env:TEMP ("RimTurbo-StagedAsm-" + [guid]::NewGuid().ToString("N"))
            New-Item -ItemType Directory -Path $outOfPlaceAsmDir -Force | Out-Null
            $msbuildOutArg = "-p:OutputPath=$($outOfPlaceAsmDir.Replace('\', '/'))/"
            Write-Step "1.7\Assemblies\RimTurbo.dll is locked by running RimWorld.exe — building fresh deterministic Release assembly out-of-place for Dist package..."
            & dotnet build $csprojPath -c Release $msbuildOutArg --nologo
            if ($LASTEXITCODE -ne 0) {
                Remove-Item -LiteralPath $outOfPlaceAsmDir -Recurse -Force -ErrorAction SilentlyContinue
                Assert-Condition $false "Out-of-place dotnet build failed with exit code $LASTEXITCODE"
            }
            Remove-Item -LiteralPath (Join-Path $outOfPlaceAsmDir "RimTurbo.deps.json") -Force -ErrorAction SilentlyContinue
            Write-Pass "Out-of-place deterministic Release build succeeded for Dist staging."
        }
    }
    else {
        Write-Step "Building Release assembly via dotnet build..."
        & dotnet build $csprojPath -c Release --nologo
        Assert-Condition ($LASTEXITCODE -eq 0) "dotnet build failed with exit code $LASTEXITCODE"
        Remove-Item -LiteralPath (Join-Path $ModRoot "1.7\Assemblies\RimTurbo.deps.json") -Force -ErrorAction SilentlyContinue
        Write-Pass "Release build succeeded (1.7\Assemblies\RimTurbo.dll)."
    }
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

# Check 7: PublishedFileId.txt sanity (if present, must be positive uint64 > 0; handles empty 0-byte files safely)
$pfidFile = Join-Path $ModRoot "About\PublishedFileId.txt"
if (Test-Path -LiteralPath $pfidFile) {
    $pfidRaw = Read-TextTrimmed $pfidFile
    [uint64]$parsedPfid = 0
    $okPfid = (-not [string]::IsNullOrWhiteSpace($pfidRaw)) -and [uint64]::TryParse($pfidRaw, [ref]$parsedPfid) -and ($parsedPfid -gt 0)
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

# Check 9: Assemblies folder contains ONLY RimTurbo.dll (and optional RimTurbo.pdb) — zero leaked DLLs or stray files
$asmDir = Join-Path $ModRoot "1.7\Assemblies"
Assert-Condition (Test-Path -LiteralPath $asmDir) "Missing 1.7\Assemblies directory"
$asmEntries = @(Get-ChildItem -LiteralPath $asmDir -Force)
$allowedAsmNames = @("RimTurbo.dll", "RimTurbo.pdb")
$unexpectedAsm = @($asmEntries | Where-Object { $allowedAsmNames -notcontains $_.Name })
Assert-Condition ($unexpectedAsm.Count -eq 0) "1.7\Assemblies contains unexpected file(s): $($unexpectedAsm.Name -join ', ')"
$dllFile = Get-Item -LiteralPath (Join-Path $asmDir "RimTurbo.dll") -ErrorAction SilentlyContinue
Assert-Condition ($null -ne $dllFile -and $dllFile.Length -gt 50000) "1.7\Assemblies\RimTurbo.dll is missing or abnormally small"
Write-Pass "Check 9/12: 1.7\Assemblies clean (RimTurbo.dll = $([math]::Round($dllFile.Length / 1KB, 1)) KB, zero leaked dependency or junk files)."

# Check 10: Defs XML validation
$defFiles = @(Get-ChildItem -LiteralPath (Join-Path $ModRoot "1.7\Defs") -Filter "*.xml" -Recurse -File)
Assert-Condition ($defFiles.Count -ge 1) "No XML files found in 1.7\Defs"
foreach ($df in $defFiles) {
    [xml]$null = Get-Content -LiteralPath $df.FullName -Raw -Encoding UTF8
}
Write-Pass "Check 10/12: All $($defFiles.Count) Def XML file(s) parsed cleanly."

# Check 11: English, Russian & Simplified Chinese Localization XML validation + 100% Keyed parity
$enKeyFile = Join-Path $ModRoot "Languages\English\Keyed\RimTurbo_Keys.xml"
$ruKeyFile = Join-Path $ModRoot "Languages\Russian\Keyed\RimTurbo_Keys.xml"
$ruScenFile = Join-Path $ModRoot "Languages\Russian\DefInjected\ScenarioDef\Scenarios_RimTurbo.xml"
$zhKeyFile = Join-Path $ModRoot "Languages\ChineseSimplified\Keyed\RimTurbo_Keys.xml"
$zhScenFile = Join-Path $ModRoot "Languages\ChineseSimplified\DefInjected\ScenarioDef\Scenarios_RimTurbo.xml"
Assert-Condition ((Test-Path -LiteralPath $enKeyFile) -and (Test-Path -LiteralPath $ruKeyFile) -and (Test-Path -LiteralPath $ruScenFile) -and (Test-Path -LiteralPath $zhKeyFile) -and (Test-Path -LiteralPath $zhScenFile)) "Missing English, Russian or Simplified Chinese localization XML files"
[xml]$enXml = Get-Content -LiteralPath $enKeyFile -Raw -Encoding UTF8
[xml]$ruXml = Get-Content -LiteralPath $ruKeyFile -Raw -Encoding UTF8
[xml]$zhXml = Get-Content -LiteralPath $zhKeyFile -Raw -Encoding UTF8
[xml]$null = Get-Content -LiteralPath $ruScenFile -Raw -Encoding UTF8
[xml]$null = Get-Content -LiteralPath $zhScenFile -Raw -Encoding UTF8
$enKeys = @($enXml.LanguageData.ChildNodes | Where-Object { $_.NodeType -eq 'Element' } | ForEach-Object { $_.Name } | Sort-Object)
$ruKeys = @($ruXml.LanguageData.ChildNodes | Where-Object { $_.NodeType -eq 'Element' } | ForEach-Object { $_.Name } | Sort-Object)
$zhKeys = @($zhXml.LanguageData.ChildNodes | Where-Object { $_.NodeType -eq 'Element' } | ForEach-Object { $_.Name } | Sort-Object)
$diffKeys = @(Compare-Object -ReferenceObject $enKeys -DifferenceObject $ruKeys)
Assert-Condition ($diffKeys.Count -eq 0) "Keyed translation mismatch between English and Russian: $($diffKeys | Out-String)"
$diffZhKeys = @(Compare-Object -ReferenceObject $enKeys -DifferenceObject $zhKeys)
Assert-Condition ($diffZhKeys.Count -eq 0) "Keyed translation mismatch between English and Simplified Chinese: $($diffZhKeys | Out-String)"
Write-Pass "Check 11/12: Localization XML valid with 100% EN/RU/ZH key parity ($($enKeys.Count) keys + Russian & Chinese Scenario DefInjected)."

# Check 12: Steam BBCode Workshop descriptions & changelog fit Steam's 8000-byte limit (including CRLF) & have no broken inline [code] tags
foreach ($bbFile in @("Workshop\STEAM_DESCRIPTION_RU.bbcode", "Workshop\STEAM_DESCRIPTION_EN.bbcode", "Workshop\STEAM_DESCRIPTION_ZH.bbcode")) {
    $bbPath = Join-Path $ModRoot $bbFile
    Assert-Condition (Test-Path -LiteralPath $bbPath) "Missing $bbFile"
    $bbText = [System.IO.File]::ReadAllText($bbPath, [System.Text.Encoding]::UTF8)
    $bbCrlfText = ($bbText -replace "`r?`n", "`r`n")
    $bbBytes = [System.Text.Encoding]::UTF8.GetByteCount($bbCrlfText)
    Assert-Condition ($bbBytes -gt 200 -and $bbBytes -lt 8000) "$bbFile CRLF UTF-8 size ($bbBytes bytes) must be between 201 and 7999 bytes"
    $inlineCodeMatch = [regex]::Match($bbText, '(?m)(?:[^\r\n\s]+\s*\[code\]|\[/code\]\s*[^\r\n\s]+)')
    Assert-Condition (-not $inlineCodeMatch.Success) "$bbFile contains inline [code]...[/code] ('$($inlineCodeMatch.Value)') which renders as a broken block box in Steam BBCode"
}
$changelogPath = Join-Path $ModRoot "Workshop\CHANGELOG_v$modVersion.txt"
if (Test-Path -LiteralPath $changelogPath) {
    $clText = ([System.IO.File]::ReadAllText($changelogPath, [System.Text.Encoding]::UTF8) -replace "`r?`n", "`r`n")
    $clBytes = [System.Text.Encoding]::UTF8.GetByteCount($clText)
    Assert-Condition ($clBytes -gt 20 -and $clBytes -lt 8000) "Workshop\CHANGELOG_v$modVersion.txt CRLF UTF-8 size ($clBytes bytes) must be between 21 and 7999 bytes"
}
Write-Pass "Check 12/12: Steam Workshop BBCode descriptions (RU, EN & ZH) and change notes verified (< 8000 UTF-8 bytes, clean BBCode)."

if ($ValidateOnly) {
    Write-Host "`nAll 12 Steam Workshop pre-flight checks PASSED!" -ForegroundColor Green
    Restore-CallerLocation
    exit 0
}

# 3. Package clean Dist\RimTurbo folder and standards-compliant Dist\RimTurbo-v<version>.zip (forward-slash ZIP paths)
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
if ($null -ne $outOfPlaceAsmDir -and (Test-Path -LiteralPath $outOfPlaceAsmDir)) {
    try {
        foreach ($builtFile in @("RimTurbo.dll", "RimTurbo.pdb")) {
            $builtSrc = Join-Path $outOfPlaceAsmDir $builtFile
            if (Test-Path -LiteralPath $builtSrc) {
                Copy-Item -LiteralPath $builtSrc -Destination (Join-Path $distModDir "1.7\Assemblies\$builtFile") -Force
            }
        }
    }
    finally {
        Remove-Item -LiteralPath $outOfPlaceAsmDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Remove-Item -LiteralPath (Join-Path $distModDir "1.7\Assemblies\RimTurbo.deps.json") -Force -ErrorAction SilentlyContinue
Assert-Condition (-not (Test-HasLeakedLocalBuildPath (Join-Path $distModDir "1.7\Assemblies\RimTurbo.dll"))) "Dist\RimTurbo\1.7\Assemblies\RimTurbo.dll contains unsanitized local Windows build paths!"
Assert-Condition (-not (Test-HasLeakedLocalBuildPath (Join-Path $distModDir "1.7\Assemblies\RimTurbo.pdb"))) "Dist\RimTurbo\1.7\Assemblies\RimTurbo.pdb contains unsanitized local Windows build paths!"

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipArchive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $distFiles = @(Get-ChildItem -LiteralPath $distModDir -Recurse -File | Sort-Object FullName)
    foreach ($f in $distFiles) {
        $relInsideMod = $f.FullName.Substring($distModDir.Length).TrimStart('\', '/').Replace('\', '/')
        $entryName = "RimTurbo/$relInsideMod"
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zipArchive,
            $f.FullName,
            $entryName,
            [System.IO.Compression.CompressionLevel]::Optimal
        )
    }
}
finally {
    $zipArchive.Dispose()
}

$distSizeKB = [math]::Round(((Get-ChildItem -LiteralPath $distModDir -Recurse -File | Measure-Object -Property Length -Sum).Sum) / 1KB, 1)
$zipSizeKB = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1KB, 1)
Write-Pass "Clean release package created: Dist\RimTurbo ($distSizeKB KB unpacked) & Dist\RimTurbo-v$modVersion.zip ($zipSizeKB KB, POSIX '/' ZIP paths)."

# 4. Stage Mods\RimTurbo in-place for RimWorld's Steam Workshop Uploader if requested
function Enter-WorkshopStaging {
    if (-not $isInsideModsFolder) {
        Write-Host "[RimTurbo Workshop] NOTE: '$ModRoot' is not inside a 'Mods' folder — RimWorld only lists local mods placed inside '<RimWorld>\Mods\RimTurbo'." -ForegroundColor Yellow
    }
    Write-Step "Staging '$ModRoot' for clean Steam Workshop upload (moving .git & dev files to '$backupRoot')..."
    New-Item -ItemType Directory -Path $backupItemsDir -Force | Out-Null
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($markerPath, $ModRoot, $utf8NoBom)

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
        throw "Could not move all dev folders out of '$ModRoot' because another terminal, IDE, or process has an open handle inside one of them (close any open IDE/Explorer/terminal inside Mods\RimTurbo\Source or Mods\RimTurbo\scripts). Original error: $($_.Exception.Message)"
    }

    # Drop a CWD-isolated, Unicode-safe 1-click Restore-Dev.cmd inside the backup folder as an emergency safety net
    $script:restoreCmdPath = Join-Path $backupRoot "Restore-Dev.cmd"
    $restoreScriptInBackup = Join-Path $backupItemsDir "scripts\Prepare-Workshop.ps1"
    $restoreCmdContent = @(
        "@echo off",
        "chcp 65001 >nul",
        "if /I not `"%~1`"==`"--in-temp`" (",
        "    copy /Y `"%~f0`" `"%TEMP%\RimTurbo-Restore-Runner.cmd`" >nul",
        "    cd /d `"%TEMP%`"",
        "    `"%TEMP%\RimTurbo-Restore-Runner.cmd`" --in-temp",
        ")",
        "title RimTurbo 1.7 - Emergency Dev Workspace Restore",
        "set `"BACKUP_PS1=$restoreScriptInBackup`"",
        "set `"MOD_ROOT=$ModRoot`"",
        "set `"TMP_PS1=%TEMP%\RimTurbo-Restore-%RANDOM%%RANDOM%.ps1`"",
        "copy /Y `"%BACKUP_PS1%`" `"%TMP_PS1%`" >nul",
        "cd /d `"%TEMP%`"",
        "powershell -NoProfile -ExecutionPolicy Bypass -File `"%TMP_PS1%`" -RestoreDev -PauseAfterRestore -ModRoot `"%MOD_ROOT%`"",
        "set `"ERR=%ERRORLEVEL%`"",
        "del /Q `"%TMP_PS1%`" >nul 2>&1",
        "exit /b %ERR%"
    ) -join "`r`n"
    [System.IO.File]::WriteAllText($script:restoreCmdPath, $restoreCmdContent + "`r`n", $utf8NoBom)

    $stagedSizeKB = [math]::Round(((Get-ChildItem -LiteralPath $ModRoot -Recurse -Force -File | Measure-Object -Property Length -Sum).Sum) / 1KB, 1)
    Write-Pass "Mods\RimTurbo is now purely staged ($stagedSizeKB KB total; zero .git, zero SaveData, zero obj)."
}

if ($StageForUpload) {
    Enter-WorkshopStaging
    Write-Host "`nTo restore dev files after uploading in RimWorld, double-click:" -ForegroundColor Yellow
    Write-Host "  $script:restoreCmdPath" -ForegroundColor White
    Write-Host "Or run:" -ForegroundColor Yellow
    Write-Host "  powershell -ExecutionPolicy Bypass -File `"$backupItemsDir\scripts\Prepare-Workshop.ps1`" -RestoreDev" -ForegroundColor White
    exit 0
}

if ($InteractiveUpload) {
    Enter-WorkshopStaging
    [RimTurboStagingGuard]::Arm($ModRoot, $backupRoot, $backupItemsDir)
    try {
        Write-Host ""
        Write-Host "==========================================================================" -ForegroundColor Green
        Write-Host "  ГОТОВО К ПУБЛИКАЦИИ В STEAM WORKSHOP! (Чистый размер мода: ~$distSizeKB KB)" -ForegroundColor Green
        Write-Host "==========================================================================" -ForegroundColor Green
        Write-Host "  1. Запустите клиент Steam и игру RimWorld 1.7."
        Write-Host "  2. Откройте: Настройки (Options) -> Режим разработчика (Development mode: ВКЛ)."
        Write-Host "  3. Откройте: Моды (Mods) -> выберите 'RimTurbo 1.7' (локальная папка)."
        Write-Host "  4. Нажмите: Расширенные настройки... (Advanced...) ->"
        Write-Host "              Загрузить в Мастерскую Steam (Upload to Steam Workshop)"
        Write-Host "     (при обновлении — Обновить в Мастерской Steam / Update on Steam Workshop)."
        Write-Host "  5. В окне подтверждения снимите галочку 'Build asset pack', оставьте"
        Write-Host "     выключенной 'Отметить как перевод' (Tag as translation) и нажмите"
        Write-Host "     Подтвердить (Confirm) -> подождите 6 сек таймера -> Да (Yes)."
        Write-Host "  6. Дождитесь открытия страницы мода в Steam (создастся About\PublishedFileId.txt)."
        Write-Host "--------------------------------------------------------------------------" -ForegroundColor DarkGray
        Write-Host "  Аварийный возврат при сбое питания: $script:restoreCmdPath" -ForegroundColor DarkGray
        Write-Host "==========================================================================" -ForegroundColor Green
        Write-Host ""
        [void](Read-Host "Нажмите [Enter] ПОСЛЕ завершения загрузки в Steam, чтобы вернуть .git и исходники на место")
    }
    finally {
        Restore-DevWorkspace
    }
}
Restore-CallerLocation

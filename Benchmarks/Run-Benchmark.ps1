param(
    [ValidateSet("generate", "generate-multimap", "generate-scenario", "generate-crashlanded", "baseline", "profile", "optimized", "edgecases", "fps", "fps_baseline")]
    [string]$Mode = "baseline",
    [string]$Save = "Bench100_Colony",
    [int]$Ticks = 2500,
    [double]$DurationSeconds = 0,
    [int]$Frames = 1200,
    [int]$Warmup = 150,
    [switch]$Headless,
    [switch]$Windowed,
    [switch]$ProfileOpt,
    [Alias("OptOff")]
    [switch]$DisableOpt,
    [string]$Speed = "",
    [string]$AutoAssign = "",
    [string]$WorldSeed = "",
    [string]$TileFilter = "",
    [string]$BarGroup = "",
    [string]$Tag = "",
    [string]$Language = ""
)

$ErrorActionPreference = "Stop"
$rimworldRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
$benchRoot = $PSScriptRoot
$saveDataDir = Join-Path $benchRoot "SaveData"
$configDir = Join-Path $saveDataDir "Config"
$savesDir = Join-Path $saveDataDir "Saves"
$resultsDir = Join-Path $benchRoot "Results"

$localModsRoot = Join-Path $rimworldRoot "Mods"
$workshopHarmonyDir = [System.IO.Path]::GetFullPath((Join-Path $rimworldRoot "..\..\workshop\content\294100\2009463077"))
$tempHarmonyJunction = Join-Path $localModsRoot "_Harmony_BenchTmp"
$createdHarmonyJunction = $false
if (-not (Test-Path (Join-Path $localModsRoot "Harmony")) -and -not (Test-Path $tempHarmonyJunction) -and (Test-Path $workshopHarmonyDir)) {
    New-Item -ItemType Junction -Path $tempHarmonyJunction -Target $workshopHarmonyDir | Out-Null
    $createdHarmonyJunction = $true
}

New-Item -ItemType Directory -Force -Path $configDir, $savesDir, $resultsDir | Out-Null
Remove-Item -Path (Join-Path $configDir "Mod_*RimTurbo*.xml") -Force -ErrorAction SilentlyContinue

# Write isolated ModsConfig.xml (Vanilla + All 5 DLCs + Harmony + RimTurbo)
$modsConfigPath = Join-Path $configDir "ModsConfig.xml"
@"
<?xml version="1.0" encoding="utf-8"?>
<ModsConfigData>
  <version>1.7.5028 rev893</version>
  <activeMods>
    <li>brrainz.harmony</li>
    <li>ludeon.rimworld</li>
    <li>ludeon.rimworld.royalty</li>
    <li>ludeon.rimworld.ideology</li>
    <li>ludeon.rimworld.biotech</li>
    <li>ludeon.rimworld.anomaly</li>
    <li>ludeon.rimworld.odyssey</li>
    <li>rimturbo.perf17</li>
  </activeMods>
  <knownExpansions>
    <li>ludeon.rimworld.royalty</li>
    <li>ludeon.rimworld.ideology</li>
    <li>ludeon.rimworld.biotech</li>
    <li>ludeon.rimworld.anomaly</li>
    <li>ludeon.rimworld.odyssey</li>
  </knownExpansions>
</ModsConfigData>
"@ | Set-Content -Path $modsConfigPath -Encoding UTF8

# Write isolated silent Prefs.xml
$prefsPath = Join-Path $configDir "Prefs.xml"
$extraPrefsLines = @()
if ($Windowed) {
    $extraPrefsLines += "  <screenWidth>1920</screenWidth>"
    $extraPrefsLines += "  <screenHeight>1080</screenHeight>"
    $extraPrefsLines += "  <fullscreen>False</fullscreen>"
}
if ($DurationSeconds -gt 0) {
    $extraPrefsLines += "  <automaticPauseMode>Never</automaticPauseMode>"
    $extraPrefsLines += "  <autosaveIntervalDays>9999</autosaveIntervalDays>"
}
if (-not [string]::IsNullOrWhiteSpace($Language)) {
    # Full RimWorld language folder name, e.g. -Language "Russian (Russkiy)" -> use the exact folder name shown in Data\Core\Languages
    $extraPrefsLines += "  <langFolderName>$([System.Security.SecurityElement]::Escape($Language))</langFolderName>"
}
$extraPrefsXml = if ($extraPrefsLines.Count -gt 0) { "`r`n" + ($extraPrefsLines -join "`r`n") } else { "" }
@"
<?xml version="1.0" encoding="utf-8"?>
<PrefsData>
  <volumeGame>0</volumeGame>
  <volumeMusic>0</volumeMusic>
  <volumeAmbient>0</volumeAmbient>
  <runInBackground>True</runInBackground>
  <adaptiveTrainingEnabled>False</adaptiveTrainingEnabled>
  <pauseOnLoad>False</pauseOnLoad>
  <devMode>False</devMode>$extraPrefsXml
</PrefsData>
"@ | Set-Content -Path $prefsPath -Encoding UTF8

$renderTag = if ($Headless) { "headless" } elseif ($Windowed) { "windowed" } else { "fullloop" }
$isFpsMode = ($Mode -eq "fps" -or $Mode -eq "fps_baseline")
$autoSuffix = ""
if (-not $Tag) {
    if ($isFpsMode) {
        if ($Speed) { $autoSuffix += "_$Speed" }
        if ($DisableOpt -and $Mode -ne "fps_baseline") { $autoSuffix += "_optoff" }
        if ($ProfileOpt) { $autoSuffix += "_prof" }
    } elseif ($ProfileOpt) {
        $autoSuffix += if ($Mode -eq "profile") { "_opt" } else { "_prof" }
    }
}
$suffix = if ($Tag) { "_$Tag" } else { $autoSuffix }
$outBase = Join-Path $resultsDir "${Mode}_${Save}_${renderTag}${suffix}"

$exePath = Join-Path $rimworldRoot "RimWorld.exe"
$argList = @(
    "`"-savedatafolder=$saveDataDir`"",
    "-NoCrashDialog",
    "-SuppressUnityStubs",
    "-DisableLogStackTraces",
    "-TargetFrameRate=0",
    "`"-rimturbo-bench=$Mode`"",
    "`"-rimturbo-save=$Save`"",
    "`"-rimturbo-ticks=$Ticks`"",
    "`"-rimturbo-warmup=$Warmup`"",
    "`"-rimturbo-out=$outBase`""
)

if ($isFpsMode) {
    $argList += "`"-rimturbo-frames=$Frames`""
}

if ($DurationSeconds -gt 0) {
    $durStr = $DurationSeconds.ToString([System.Globalization.CultureInfo]::InvariantCulture)
    $argList += "`"-rimturbo-duration=$durStr`""
}

if ($Headless) {
    $argList += "-Headless"
} elseif ($Windowed) {
    $argList += "-screen-width", "1920", "-screen-height", "1080", "-screen-fullscreen", "0"
} else {
    $argList += "-NoWindow"
}

if ($DisableOpt) {
    $argList += "-rimturbo-optoff"
}

if ($ProfileOpt) {
    if (-not $DisableOpt -and $Mode -ne "fps_baseline" -and $Mode -ne "baseline") {
        $argList += "-rimturbo-opt"
    }
    if ($Mode -ne "profile") {
        $argList += "-rimturbo-profile"
    }
}

if ($Speed) {
    $argList += "`"-rimturbo-speed=$Speed`""
}

if ($AutoAssign) {
    $argList += "`"-rimturbo-autoassign=$AutoAssign`""
}

if ($WorldSeed) {
    $argList += "`"-rimturbo-worldseed=$WorldSeed`""
}

if ($TileFilter) {
    $argList += "`"-rimturbo-tilefilter=$TileFilter`""
}

if ($BarGroup) {
    $argList += "`"-rimturbo-bargroup=$BarGroup`""
}

$timeoutMs = if ($DurationSeconds -gt 0) { [int]([math]::Ceiling($DurationSeconds + 180) * 1000) } else { 120000 }
$timeoutSec = [int]($timeoutMs / 1000)
$jsonFile = "$outBase.json"
Remove-Item -Path $jsonFile -Force -ErrorAction SilentlyContinue

Write-Host "Launching RimWorld 1.7 [$Mode | $Save | $renderTag]..."
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$timedOutFinal = $false
try {
    $proc = Start-Process -FilePath $exePath -ArgumentList ($argList -join " ") -WorkingDirectory $rimworldRoot -PassThru
    try { $proc.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::AboveNormal } catch {}
    if (-not $proc.WaitForExit($timeoutMs)) {
        Write-Warning "RimWorld process $($proc.Id) exceeded ${timeoutSec}s timeout; terminating and retrying once..."
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
        $sw.Restart()
        $proc = Start-Process -FilePath $exePath -ArgumentList ($argList -join " ") -WorkingDirectory $rimworldRoot -PassThru
        try { $proc.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::AboveNormal } catch {}
        if (-not $proc.WaitForExit($timeoutMs)) {
            Write-Warning "RimWorld retry process $($proc.Id) exceeded ${timeoutSec}s timeout; terminating..."
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
            $timedOutFinal = $true
        }
    }
}
finally {
    $sw.Stop()
    if ($createdHarmonyJunction -and (Test-Path -LiteralPath $tempHarmonyJunction)) {
        try { (Get-Item -LiteralPath $tempHarmonyJunction -Force).Delete() } catch { Remove-Item -LiteralPath $tempHarmonyJunction -Force -ErrorAction SilentlyContinue }
    }
}
Start-Sleep -Milliseconds 1200
$exitCodeStr = if ($timedOutFinal) { "TIMEOUT" } else { "$($proc.ExitCode)" }
Write-Host "RimWorld exited with code $exitCodeStr in $([math]::Round($sw.Elapsed.TotalSeconds, 1))s."

if (Test-Path $jsonFile) {
    Get-Content $jsonFile
}

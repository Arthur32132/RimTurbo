[CmdletBinding()]
param(
    [switch]$MetadataOnly,
    [switch]$SkipBuild,
    [string]$ChangeNote = "",
    [string]$ChangeNoteFile = "",
    [string]$ModRoot = "",
    [string]$RimWorldRoot = ""
)

$ErrorActionPreference = "Stop"

if (-not [string]::IsNullOrEmpty($ChangeNote) -and -not [string]::IsNullOrWhiteSpace($ChangeNoteFile)) {
    throw "Specify either -ChangeNote or -ChangeNoteFile, not both."
}

if ([string]::IsNullOrWhiteSpace($ModRoot)) {
    $ModRoot = Split-Path -Path $PSScriptRoot -Parent
}
$ModRoot = [System.IO.Path]::GetFullPath($ModRoot.TrimEnd('\', '/'))
$rwRoot = if (-not [string]::IsNullOrWhiteSpace($RimWorldRoot)) {
    [System.IO.Path]::GetFullPath($RimWorldRoot.TrimEnd('\', '/'))
} else {
    [System.IO.Path]::GetFullPath((Join-Path $ModRoot "..\.."))
}

if (-not [string]::IsNullOrWhiteSpace($ChangeNoteFile)) {
    $resolvedNotePath = if ([System.IO.Path]::IsPathRooted($ChangeNoteFile)) {
        $ChangeNoteFile
    } else {
        Join-Path $ModRoot $ChangeNoteFile
    }
    if (-not (Test-Path -LiteralPath $resolvedNotePath)) {
        throw "ChangeNoteFile not found: '$resolvedNotePath'."
    }
    $ChangeNote = [System.IO.File]::ReadAllText($resolvedNotePath, [System.Text.Encoding]::UTF8)
}

if (-not [string]::IsNullOrEmpty($ChangeNote)) {
    $noteCrlfBytes = [System.Text.Encoding]::UTF8.GetByteCount(($ChangeNote -replace "`r?`n", "`r`n"))
    if ($noteCrlfBytes -ge 8000) {
        throw "Change note UTF-8 CRLF size ($noteCrlfBytes bytes) exceeds Steam Workshop's 7,999-byte limit."
    }
}

# Safety Check 1: Never touch or interfere with a running RimWorld game session
$runningRw = @(Get-Process -Name "RimWorld*" -ErrorAction SilentlyContinue)
if ($runningRw.Count -gt 0) {
    throw "RimWorld is currently running (PID: $($runningRw.Id -join ', ')). Close RimWorld before running Sync-Workshop-Card.ps1 so SteamAPI does not conflict with an active game session."
}

# Safety Check 2: Ensure Steam client is running
$runningSteam = @(Get-Process -Name "steam" -ErrorAction SilentlyContinue)
if ($runningSteam.Count -eq 0) {
    throw "Steam client is not running. Start Steam and sign into the mod owner account first."
}

$steamworksDll = Join-Path $rwRoot "com.rlabrecque.steamworks.net.dll"
$steamApiDll = Join-Path $rwRoot "steam_api64.dll"
if (-not (Test-Path -LiteralPath $steamworksDll) -or -not (Test-Path -LiteralPath $steamApiDll)) {
    throw "Could not find Steamworks assemblies in '$rwRoot'."
}

$pfidPath = Join-Path $ModRoot "About\PublishedFileId.txt"
if (-not (Test-Path -LiteralPath $pfidPath)) {
    throw "Missing About\PublishedFileId.txt — create the Workshop item once first before syncing."
}
$pfidRaw = [System.IO.File]::ReadAllText($pfidPath, [System.Text.Encoding]::UTF8).Trim()
[uint64]$pfid = 0
if (-not [uint64]::TryParse($pfidRaw, [ref]$pfid) -or $pfid -eq 0) {
    throw "Invalid PublishedFileId '$pfidRaw' in About\PublishedFileId.txt."
}

# Run Prepare-Workshop.ps1 first: validate-only for -MetadataOnly (<0.5s, preserves tracked DLLs), or full Dist packaging for content upload
$prepScript = Join-Path $ModRoot "scripts\Prepare-Workshop.ps1"
$prepArgs = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $prepScript, "-ModRoot", $ModRoot)
if ($MetadataOnly) {
    $prepArgs += "-ValidateOnly"
} elseif ($SkipBuild) {
    $prepArgs += "-SkipBuild"
}
& powershell @prepArgs
if ($LASTEXITCODE -ne 0) {
    throw "Prepare-Workshop.ps1 validation/packaging failed with exit code $LASTEXITCODE."
}

$distModDir = Join-Path $ModRoot "Dist\RimTurbo"
$previewPath = Join-Path $ModRoot "About\Preview.png"
$enBbPath = Join-Path $ModRoot "Workshop\STEAM_DESCRIPTION_EN.bbcode"
$ruBbPath = Join-Path $ModRoot "Workshop\STEAM_DESCRIPTION_RU.bbcode"
$zhBbPath = Join-Path $ModRoot "Workshop\STEAM_DESCRIPTION_ZH.bbcode"
[xml]$aboutXml = Get-Content -LiteralPath (Join-Path $ModRoot "About\About.xml") -Raw -Encoding UTF8
$modTitle = ([string]$aboutXml.ModMetaData.name).Trim()
# Optional per-language Workshop title for the Simplified Chinese ('schinese') page
$zhTitlePath = Join-Path $ModRoot "Workshop\STEAM_TITLE_ZH.txt"
$zhTitle = if (Test-Path -LiteralPath $zhTitlePath) { ([System.IO.File]::ReadAllText($zhTitlePath, [System.Text.Encoding]::UTF8)).Trim() } else { "" }
if ($zhTitle.Length -gt 128) { throw "Workshop\STEAM_TITLE_ZH.txt exceeds Steam's 128-character title limit." }

$tmpDir = Join-Path $env:TEMP ("RimTurbo-UgcSync-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null

try {
    $escapedRwRoot = [System.Security.SecurityElement]::Escape($rwRoot)
    $escapedSwDll = [System.Security.SecurityElement]::Escape($steamworksDll)
    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <UseAppHost>false</UseAppHost>
    <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
    <GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>
    <NoStdLib>true</NoStdLib>
    <NoWarn>1701;1702;CA1416</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="System.Private.CoreLib"><HintPath>$escapedRwRoot\System.Private.CoreLib.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="System.Runtime"><HintPath>$escapedRwRoot\System.Runtime.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="System.Console"><HintPath>$escapedRwRoot\System.Console.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="System.IO.FileSystem"><HintPath>$escapedRwRoot\System.IO.FileSystem.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="System.Threading"><HintPath>$escapedRwRoot\System.Threading.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="System.Threading.Thread"><HintPath>$escapedRwRoot\System.Threading.Thread.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="com.rlabrecque.steamworks.net"><HintPath>$escapedSwDll</HintPath><Private>true</Private></Reference>
  </ItemGroup>
</Project>
"@
    [System.IO.File]::WriteAllText((Join-Path $tmpDir "UgcSync.csproj"), $csproj, [System.Text.Encoding]::UTF8)

    $prog = @'
using System;
using System.IO;
using System.Text;
using System.Threading;
using Steamworks;

class Program
{
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string[] cfg = File.ReadAllLines(args[0], Encoding.UTF8);
        ulong pfidVal = ulong.Parse(cfg[0]);
        string title = cfg[1];
        string previewPath = cfg[2];
        string enPath = cfg[3];
        string ruPath = cfg[4];
        string contentDir = cfg[5]; // empty if MetadataOnly
        string changeNotePath = cfg[6];
        string previewUrlOutPath = cfg[7];
        string zhPath = cfg.Length > 8 ? cfg[8] : "";
        string zhTitle = (cfg.Length > 9 && !string.IsNullOrWhiteSpace(cfg[9])) ? cfg[9].Trim() : title;
        string changeNote = File.Exists(changeNotePath) ? File.ReadAllText(changeNotePath, Encoding.UTF8) : "";

        string enDesc = File.ReadAllText(enPath, Encoding.UTF8);
        string ruDesc = File.ReadAllText(ruPath, Encoding.UTF8);
        string zhDesc = (!string.IsNullOrEmpty(zhPath) && File.Exists(zhPath)) ? File.ReadAllText(zhPath, Encoding.UTF8) : "";

        Environment.SetEnvironmentVariable("SteamAppId", "294100");
        Environment.SetEnvironmentVariable("SteamGameId", "294100");
        if (!SteamAPI.Init())
        {
            Console.Error.WriteLine("[ERROR] SteamAPI.Init() failed. Ensure Steam is running and signed into the account that owns RimWorld (294100) and Workshop item " + pfidVal + ".");
            return 2;
        }

        try
        {
            var appId = new AppId_t(294100u);
            var pfid = new PublishedFileId_t(pfidVal);

            // Pass 1: Russian regional override FIRST (so Pass 2 with content + ChangeNote is always the topmost revision)
            Console.WriteLine("[SteamUGC] Submitting Pass 1/2: language='russian' (regional Russian override)...");
            {
                UGCUpdateHandle_t h1 = SteamUGC.StartItemUpdate(appId, pfid);
                if (!SteamUGC.SetItemUpdateLanguage(h1, "russian")) { Console.Error.WriteLine("SetItemUpdateLanguage(russian) failed"); return 3; }
                if (!SteamUGC.SetItemTitle(h1, title)) { Console.Error.WriteLine("SetItemTitle(russian) failed"); return 3; }
                if (!SteamUGC.SetItemDescription(h1, ruDesc)) { Console.Error.WriteLine("SetItemDescription(russian) failed"); return 3; }

                if (!WaitSubmit(h1, "", out EResult r1, out bool legal1))
                {
                    Console.Error.WriteLine($"[ERROR] Pass 1 SubmitItemUpdate failed: Result={r1}");
                    return 4;
                }
                Console.WriteLine($"  [OK] Pass 1 succeeded (Result={r1}, NeedsWorkshopLegalAgreement={legal1}).");
            }

            // Pass 1b: Simplified Chinese regional override (also before the English content pass)
            if (!string.IsNullOrEmpty(zhDesc))
            {
                Console.WriteLine("[SteamUGC] Submitting Pass 1b: language='schinese' (regional Simplified Chinese override)...");
                UGCUpdateHandle_t hz = SteamUGC.StartItemUpdate(appId, pfid);
                if (!SteamUGC.SetItemUpdateLanguage(hz, "schinese")) { Console.Error.WriteLine("SetItemUpdateLanguage(schinese) failed"); return 3; }
                if (!SteamUGC.SetItemTitle(hz, zhTitle)) { Console.Error.WriteLine("SetItemTitle(schinese) failed"); return 3; }
                if (!SteamUGC.SetItemDescription(hz, zhDesc)) { Console.Error.WriteLine("SetItemDescription(schinese) failed"); return 3; }

                if (!WaitSubmit(hz, "", out EResult rz, out bool legalz))
                {
                    Console.Error.WriteLine($"[ERROR] Pass 1b SubmitItemUpdate failed: Result={rz}");
                    return 4;
                }
                Console.WriteLine($"  [OK] Pass 1b succeeded (Result={rz}, NeedsWorkshopLegalAgreement={legalz}).");
            }

            // Pass 2: English (Steam's universal default/fallback for all non-Russian regions) + Preview.png + optional Content + ChangeNote
            Console.WriteLine($"[SteamUGC] Submitting Pass 2/2: language='english' (global fallback), preview='{previewPath}'" +
                (string.IsNullOrEmpty(contentDir) ? " (metadata + preview only)" : $", content='{contentDir}'"));
            {
                UGCUpdateHandle_t h2 = SteamUGC.StartItemUpdate(appId, pfid);
                if (!SteamUGC.SetItemUpdateLanguage(h2, "english")) { Console.Error.WriteLine("SetItemUpdateLanguage(english) failed"); return 5; }
                if (!SteamUGC.SetItemTitle(h2, title)) { Console.Error.WriteLine("SetItemTitle(english) failed"); return 5; }
                if (!SteamUGC.SetItemDescription(h2, enDesc)) { Console.Error.WriteLine("SetItemDescription(english) failed"); return 5; }
                if (!SteamUGC.SetItemPreview(h2, previewPath)) { Console.Error.WriteLine("SetItemPreview failed"); return 5; }
                if (!string.IsNullOrEmpty(contentDir))
                {
                    if (!SteamUGC.SetItemContent(h2, contentDir)) { Console.Error.WriteLine("SetItemContent failed"); return 5; }
                }

                if (!WaitSubmit(h2, changeNote, out EResult r2, out bool legal2))
                {
                    Console.Error.WriteLine($"[ERROR] Pass 2 SubmitItemUpdate failed: Result={r2}");
                    return 6;
                }
                Console.WriteLine($"  [OK] Pass 2 succeeded (Result={r2}, NeedsWorkshopLegalAgreement={legal2}).");
            }

            // Live Verification across English, Russian, and German (proving global fallback to English)
            int expectedPreviewBytes = (int)new FileInfo(previewPath).Length;
            string normEn = enDesc.Replace("\r\n", "\n").Trim();
            string normRu = ruDesc.Replace("\r\n", "\n").Trim();
            string normZh = zhDesc.Replace("\r\n", "\n").Trim();
            string livePreviewUrl = "";

            string[] verifyLangs = string.IsNullOrEmpty(zhDesc)
                ? new[] { "english", "russian", "german" }
                : new[] { "english", "russian", "schinese", "german" };
            foreach (string queryLang in verifyLangs)
            {
                bool qDone = false;
                EResult qRes = EResult.k_EResultFail;
                SteamUGCDetails_t det = default;
                string queriedPreviewUrl = "";
                PublishedFileId_t[] children = Array.Empty<PublishedFileId_t>();

                var qh = SteamUGC.CreateQueryUGCDetailsRequest(new[] { pfid }, 1);
                SteamUGC.SetReturnLongDescription(qh, true);
                SteamUGC.SetReturnChildren(qh, true);
                SteamUGC.SetLanguage(qh, queryLang);
                SteamUGC.SetAllowCachedResponse(qh, 0);

                using var cr = CallResult<SteamUGCQueryCompleted_t>.Create((res, ioFail) =>
                {
                    qRes = ioFail ? EResult.k_EResultIOFailure : res.m_eResult;
                    if (!ioFail && res.m_eResult == EResult.k_EResultOK && res.m_unNumResultsReturned > 0)
                    {
                        SteamUGC.GetQueryUGCResult(res.m_handle, 0, out det);
                        SteamUGC.GetQueryUGCPreviewURL(res.m_handle, 0, out queriedPreviewUrl, 1024);
                        if (det.m_unNumChildren > 0)
                        {
                            children = new PublishedFileId_t[det.m_unNumChildren];
                            SteamUGC.GetQueryUGCChildren(res.m_handle, 0, children, det.m_unNumChildren);
                        }
                    }
                    SteamUGC.ReleaseQueryUGCRequest(res.m_handle);
                    qDone = true;
                });
                cr.Set(SteamUGC.SendQueryUGCRequest(qh));
                int ticks = 0;
                while (!qDone && ticks < 400)
                {
                    SteamAPI.RunCallbacks();
                    Thread.Sleep(25);
                    ticks++;
                }
                if (!qDone || qRes != EResult.k_EResultOK)
                {
                    Console.Error.WriteLine($"[ERROR] Verification query for '{queryLang}' failed ({qRes}).");
                    return 7;
                }

                string actualTitle = (det.m_rgchTitle ?? "").Trim();
                string rawReturned = det.m_rgchDescription ?? "";
                string[] lines = rawReturned.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                string summaryLine = lines.Length > 1 ? lines[1] : (lines.Length == 1 ? lines[0] : "(empty)");
                string normActual = rawReturned.Replace("\r\n", "\n").Trim();
                string expectedForLang = (queryLang == "russian") ? normRu : (queryLang == "schinese") ? normZh : normEn;
                string expectedTitle = (queryLang == "schinese") ? zhTitle : title;
                bool exactTitleMatch = string.Equals(actualTitle, expectedTitle, StringComparison.Ordinal);
                bool exactDescMatch = string.Equals(normActual, expectedForLang, StringComparison.Ordinal);

                bool hasHarmonyChild = false;
                for (int i = 0; i < children.Length; i++)
                {
                    if (children[i].m_PublishedFileId == 2009463077UL) hasHarmonyChild = true;
                }

                if (!string.IsNullOrWhiteSpace(queriedPreviewUrl))
                {
                    livePreviewUrl = queriedPreviewUrl.Trim();
                }

                Console.WriteLine($"  [VERIFY {queryLang}] Title='{actualTitle}' | Visibility={det.m_eVisibility} | Tags='{det.m_rgchTags}' | HarmonyDep={hasHarmonyChild} | FileSize={det.m_nFileSize} | PreviewSize={det.m_nPreviewFileSize} | ExactDescMatch={exactDescMatch} | Summary={summaryLine}");

                if (!exactTitleMatch)
                {
                    Console.Error.WriteLine($"[ERROR] Live '{queryLang}' Title ('{actualTitle}') != expected ('{expectedTitle}').");
                    return 8;
                }
                if (det.m_nPreviewFileSize != expectedPreviewBytes)
                {
                    Console.Error.WriteLine($"[ERROR] Live PreviewFileSize ({det.m_nPreviewFileSize}) != local Preview.png ({expectedPreviewBytes}).");
                    return 9;
                }
                if (!exactDescMatch)
                {
                    Console.Error.WriteLine($"[ERROR] Live '{queryLang}' description length ({normActual.Length}) did not match expected ({expectedForLang.Length})!");
                    return 10;
                }
                if (!hasHarmonyChild)
                {
                    Console.Error.WriteLine("[ERROR] Harmony (2009463077) is missing from Workshop Required Items (Children)!");
                    return 11;
                }
            }

            File.WriteAllText(previewUrlOutPath, livePreviewUrl, new UTF8Encoding(false));
            return 0;
        }
        finally
        {
            SteamAPI.Shutdown();
        }
    }

    static bool WaitSubmit(UGCUpdateHandle_t handle, string note, out EResult result, out bool needsLegal)
    {
        bool done = false;
        EResult resOut = EResult.k_EResultFail;
        bool legalOut = false;

        using var cr = CallResult<SubmitItemUpdateResult_t>.Create((res, ioFail) =>
        {
            resOut = ioFail ? EResult.k_EResultIOFailure : res.m_eResult;
            legalOut = res.m_bUserNeedsToAcceptWorkshopLegalAgreement;
            done = true;
        });
        SteamAPICall_t call = SteamUGC.SubmitItemUpdate(handle, note);
        cr.Set(call);

        int ticks = 0;
        while (!done && ticks < 2400) // up to 60s
        {
            SteamAPI.RunCallbacks();
            Thread.Sleep(25);
            ticks++;
        }

        result = resOut;
        needsLegal = legalOut;
        return done && result == EResult.k_EResultOK;
    }
}
'@
    [System.IO.File]::WriteAllText((Join-Path $tmpDir "Program.cs"), $prog, [System.Text.Encoding]::UTF8)

    Push-Location $tmpDir
    try {
        & dotnet build -c Release --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to compile temporary SteamUGC sync helper."
        }
        $outDir = Join-Path $tmpDir "bin\Release\net8.0"
        Copy-Item -LiteralPath $steamApiDll -Destination $outDir -Force
        [System.IO.File]::WriteAllText((Join-Path $outDir "steam_appid.txt"), "294100", [System.Text.Encoding]::ASCII)
        $rc = '{"runtimeOptions":{"tfm":"net8.0","rollForward":"LatestMajor","framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}'
        [System.IO.File]::WriteAllText((Join-Path $outDir "UgcSync.runtimeconfig.json"), $rc, [System.Text.Encoding]::UTF8)

        $contentArg = if ($MetadataOnly) { "" } else { $distModDir }
        $noteFile = Join-Path $tmpDir "changenote.txt"
        $previewUrlFile = Join-Path $tmpDir "preview-url.txt"
        $cfgFile = Join-Path $tmpDir "sync-config.txt"
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($noteFile, $ChangeNote, $utf8NoBom)
        [System.IO.File]::WriteAllLines($cfgFile, [string[]]@("$pfid", $modTitle, $previewPath, $enBbPath, $ruBbPath, $contentArg, $noteFile, $previewUrlFile, $zhBbPath, $zhTitle), $utf8NoBom)
        Push-Location $outDir
        try {
            & dotnet UgcSync.dll $cfgFile
            if ($LASTEXITCODE -ne 0) {
                throw "SteamUGC sync exited with code $LASTEXITCODE."
            }
        }
        finally {
            Pop-Location
        }

        if (Test-Path -LiteralPath $previewUrlFile) {
            $cdnUrl = [System.IO.File]::ReadAllText($previewUrlFile, [System.Text.Encoding]::UTF8).Trim()
            if (-not [string]::IsNullOrWhiteSpace($cdnUrl)) {
                $cdnDownload = Join-Path $tmpDir "cdn-preview.png"
                Invoke-WebRequest -Uri $cdnUrl -OutFile $cdnDownload -UseBasicParsing
                $localSha = (Get-FileHash -LiteralPath $previewPath -Algorithm SHA256).Hash
                $cdnSha = (Get-FileHash -LiteralPath $cdnDownload -Algorithm SHA256).Hash
                if ($localSha -ne $cdnSha) {
                    throw "Steam CDN Preview SHA-256 ($cdnSha) did not match local About\Preview.png ($localSha)!"
                }
                Write-Host "  [VERIFY CDN] Preview SHA-256 verified identical on Steam CDN ($localSha)." -ForegroundColor Green
            }
        }
    }
    finally {
        Pop-Location
    }
}
finally {
    Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "[RimTurbo Workshop] Steam Workshop item $pfid successfully updated (RU + ZH regional + EN fallback + Preview.png CDN verified)!" -ForegroundColor Green

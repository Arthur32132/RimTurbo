using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Verse;

namespace RimTurbo.Core;

public static class ModCompatibility
{
    public const string RimTurboHarmonyId = "rimturbo.perf17";

    /// <summary>
    /// True when a multi-floor single-Map Z-level mod (such as dd.Logical Floors, Steam ID 3813239016)
    /// is active where multiple floors (e.g. B2..4F) coexist on a single Verse.Map sharing 2D (X, Z) coordinates.
    /// </summary>
    public static bool MultiFloorSingleMapActive { get; internal set; }

    public static string DetectedMultiFloorModName { get; private set; }

    /// <summary>
    /// True when an incompatible full-simulation multi-threader (such as RimThreaded) is active.
    /// Automatically disables RimTurbo's own parallel worker ticking to prevent unsafe dual-multithreading crashes.
    /// </summary>
    public static bool IncompatibleMultiThreaderActive { get; internal set; }

    public static string DetectedIncompatibleMultiThreaderName { get; private set; }

    public static readonly List<string> DetectedOverlappingPerfMods = new();
    public static readonly List<string> DetectedMajorFrameworkMods = new();
    private static volatile HashSet<MethodBase> _externallyPatchedGenericDefs = new();
    private static volatile bool _externalPatchesDirty;
    private static Dictionary<MethodBase, byte[]> _harmonyStateDict;
    private static Dictionary<MethodInfo, MethodBase> _harmonyOriginalsDict;
    private static HashSet<MethodBase> _harmonyInstallingSet;
    private static bool _harmonyStateResolved;
    private static volatile int _lastSyncedHarmonyStateVer = -1;

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_version")]
    private static extern ref int HarmonyStateDictVersion(Dictionary<MethodBase, byte[]> dict);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_version")]
    private static extern ref int HarmonyOriginalsDictVersion(Dictionary<MethodInfo, MethodBase> dict);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_version")]
    private static extern ref int HarmonyInstallingSetVersion(HashSet<MethodBase> set);

    private static void EnsureHarmonyStateResolved()
    {
        if (_harmonyStateResolved) return;
        _harmonyStateResolved = true;
        try
        {
            Type ssType = typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState", throwOnError: false);
            FieldInfo fState = ssType?.GetField("state", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            _harmonyStateDict = fState?.GetValue(null) as Dictionary<MethodBase, byte[]>;
            FieldInfo fOrig = ssType?.GetField("originals", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            _harmonyOriginalsDict = fOrig?.GetValue(null) as Dictionary<MethodInfo, MethodBase>;
            _harmonyInstallingSet = AppDomain.CurrentDomain.GetData("Harmony.MethodBodyPatching.Installing.v1") as HashSet<MethodBase>;
        }
        catch
        {
            _harmonyStateDict = null;
            _harmonyOriginalsDict = null;
            _harmonyInstallingSet = null;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool TryGetHarmonyPatchSignature(out int sig)
    {
        if (!_harmonyStateResolved) EnsureHarmonyStateResolved();
        Dictionary<MethodBase, byte[]> sDict = _harmonyStateDict;
        Dictionary<MethodInfo, MethodBase> oDict = _harmonyOriginalsDict;
        HashSet<MethodBase> iSet = _harmonyInstallingSet;
        if (sDict == null && oDict == null && iSet == null)
        {
            sig = 0;
            return false;
        }
        int v0 = sDict != null ? HarmonyStateDictVersion(sDict) : 0;
        int v1 = oDict != null ? HarmonyOriginalsDictVersion(oDict) : 0;
        int v2 = iSet != null ? HarmonyInstallingSetVersion(iSet) : 0;
        sig = unchecked(v0 ^ (v1 * 397) ^ (v2 * 7919));
        return true;
    }

    private static readonly (string Token, string DisplayName)[] KnownOverlappingPerfMods =
    {
        ("bs.performance", "Performance Fish"),
        ("performancefish", "Performance Fish"),
        ("krkr.rocketman", "RocketMan"),
        ("taranchuk.performanceoptimizer", "Performance Optimizer"),
        ("arkymn.performanceesmolas", "Performance Esmolas"),
        ("arkymn.slowerpawntickrate", "Slower Pawn Tick Rate"),
        ("dubwise.dubsperformanceanalyzer", "Dubs Performance Analyzer"),
        ("taranchuk.fastergameloading", "Faster Game Loading"),
        ("wowgag", "WOWGAG Performance Patch")
    };

    private static readonly (string Token, string DisplayName)[] KnownMajorFrameworkMods =
    {
        ("ceteam.combatextended", "Combat Extended"),
        ("oskarpotocki.vanillafactionsexpanded.core", "Vanilla Expanded Framework"),
        ("dubwise.dubsbadhygiene", "Dubs Bad Hygiene"),
        ("erdelf.humanoidalienraces", "Humanoid Alien Races"),
        ("smashphil.vehicleframework", "Vehicle Framework"),
        ("mehni.pickupandhaul", "Pick Up And Haul"),
        ("avius.locks", "Locks"),
        ("locks2", "Locks 2"),
        ("avius.prisonlabor", "Prison Labor"),
        ("brrainz.cameraplus", "Camera+"),
        ("brrainz.achtung", "Achtung!"),
        ("sarg.smartspeed", "Smart Speed"),
        ("jaxe.rimhud", "RimHUD"),
        ("orion.hospitality", "Hospitality"),
        ("nals.facialanimation", "[NL] Facial Animation"),
        ("co.uk.epicguru.meleeanimation", "Melee Animation"),
        ("mlie.showmeyourhands", "Show Me Your Hands"),
        ("juanlopez2008.lightsout", "LightsOut"),
        ("kentington.saveourship2", "Save Our Ship 2"),
        ("adaptive.storage.framework", "Adaptive Storage Framework"),
        ("lwm.deepstorage", "LWM's Deep Storage")
    };

    public static bool IsMultiFloorModIdentifier(string packageId, string modName, string assemblyName)
    {
        if (!string.IsNullOrEmpty(packageId))
        {
            if (packageId.Contains("logicalfloors", StringComparison.OrdinalIgnoreCase) ||
                packageId.Contains("dd.logical", StringComparison.OrdinalIgnoreCase) ||
                packageId.Contains("multifloors", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(modName))
        {
            if (modName.Contains("logical floors", StringComparison.OrdinalIgnoreCase) ||
                modName.Contains("logicalfloors", StringComparison.OrdinalIgnoreCase) ||
                modName.Contains("multifloors", StringComparison.OrdinalIgnoreCase) ||
                modName.Contains("multi-floors", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(assemblyName))
        {
            if (assemblyName.Contains("LogicalFloors", StringComparison.OrdinalIgnoreCase) ||
                assemblyName.Contains("MultiFloors", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsIncompatibleMultiThreaderIdentifier(string packageId, string modName, string assemblyName)
    {
        if (!string.IsNullOrEmpty(packageId) && packageId.Contains("rimthreaded", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(modName) && modName.Contains("rimthreaded", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(assemblyName) && assemblyName.Contains("RimThreaded", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static void AddUnique(List<string> target, string item)
    {
        if (string.IsNullOrEmpty(item)) return;
        for (int i = 0; i < target.Count; i++)
        {
            if (string.Equals(target[i], item, StringComparison.OrdinalIgnoreCase)) return;
        }
        target.Add(item);
    }

    public static void DetectLoadedMods()
    {
        MultiFloorSingleMapActive = false;
        DetectedMultiFloorModName = null;
        IncompatibleMultiThreaderActive = false;
        DetectedIncompatibleMultiThreaderName = null;
        DetectedOverlappingPerfMods.Clear();
        DetectedMajorFrameworkMods.Clear();

        try
        {
            List<ModContentPack> runningMods = LoadedModManager.RunningModsListForReading;
            if (runningMods != null)
            {
                for (int i = 0; i < runningMods.Count; i++)
                {
                    ModContentPack mod = runningMods[i];
                    if (mod == null) continue;

                    string pkg = mod.PackageIdPlayerFacing ?? mod.PackageId ?? "";
                    string name = mod.Name ?? "";

                    if (!MultiFloorSingleMapActive && IsMultiFloorModIdentifier(pkg, name, null))
                    {
                        MultiFloorSingleMapActive = true;
                        DetectedMultiFloorModName = !string.IsNullOrWhiteSpace(name) ? $"{name} ({pkg})" : pkg;
                    }

                    if (!IncompatibleMultiThreaderActive && IsIncompatibleMultiThreaderIdentifier(pkg, name, null))
                    {
                        IncompatibleMultiThreaderActive = true;
                        DetectedIncompatibleMultiThreaderName = !string.IsNullOrWhiteSpace(name) ? $"{name} ({pkg})" : pkg;
                    }

                    for (int k = 0; k < KnownOverlappingPerfMods.Length; k++)
                    {
                        string tok = KnownOverlappingPerfMods[k].Token;
                        if ((!string.IsNullOrEmpty(pkg) && pkg.Contains(tok, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrEmpty(name) && name.Contains(KnownOverlappingPerfMods[k].DisplayName, StringComparison.OrdinalIgnoreCase)))
                        {
                            AddUnique(DetectedOverlappingPerfMods, KnownOverlappingPerfMods[k].DisplayName);
                        }
                    }

                    for (int k = 0; k < KnownMajorFrameworkMods.Length; k++)
                    {
                        string tok = KnownMajorFrameworkMods[k].Token;
                        if (!string.IsNullOrEmpty(pkg) && pkg.Contains(tok, StringComparison.OrdinalIgnoreCase))
                        {
                            AddUnique(DetectedMajorFrameworkMods, KnownMajorFrameworkMods[k].DisplayName);
                        }
                    }

                    List<Assembly> modAsms = mod.assemblies?.loadedAssemblies;
                    if (modAsms != null)
                    {
                        for (int a = 0; a < modAsms.Count; a++)
                        {
                            string asmName = modAsms[a]?.GetName().Name;
                            if (!MultiFloorSingleMapActive && IsMultiFloorModIdentifier(null, null, asmName))
                            {
                                MultiFloorSingleMapActive = true;
                                DetectedMultiFloorModName = !string.IsNullOrWhiteSpace(name) ? $"{name} [{asmName}]" : asmName;
                            }
                            if (!IncompatibleMultiThreaderActive && IsIncompatibleMultiThreaderIdentifier(null, null, asmName))
                            {
                                IncompatibleMultiThreaderActive = true;
                                DetectedIncompatibleMultiThreaderName = !string.IsNullOrWhiteSpace(name) ? $"{name} [{asmName}]" : asmName;
                            }
                        }
                    }
                }
            }

            if (!MultiFloorSingleMapActive || !IncompatibleMultiThreaderActive)
            {
                Assembly[] domainAsms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < domainAsms.Length; i++)
                {
                    string asmName = domainAsms[i]?.GetName().Name;
                    if (!MultiFloorSingleMapActive && IsMultiFloorModIdentifier(null, null, asmName))
                    {
                        MultiFloorSingleMapActive = true;
                        DetectedMultiFloorModName = asmName;
                    }
                    if (!IncompatibleMultiThreaderActive && IsIncompatibleMultiThreaderIdentifier(null, null, asmName))
                    {
                        IncompatibleMultiThreaderActive = true;
                        DetectedIncompatibleMultiThreaderName = asmName;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimTurbo 1.7] ModCompatibility detection encountered an exception: {ex.Message}");
        }

        if (MultiFloorSingleMapActive)
        {
            Log.Message($"[RimTurbo 1.7] Multi-floor single-Map mod detected ('{DetectedMultiFloorModName}'): automatically enabling 3D/Z-level safe mode (Waylith door/barrier worker isolation active; 2D cell/path/tick/reservation caches yield to Z-level floor context; non-positional FastStatCache, O(1) Hediff/Gene/Skill/Need lookups & UI remain active).");
        }
        if (IncompatibleMultiThreaderActive)
        {
            Log.Warning($"[RimTurbo 1.7] Incompatible multi-threading mod detected ('{DetectedIncompatibleMultiThreaderName}'): automatically disabling RimTurbo parallel worker ticking to prevent thread conflicts. Remove one of the two multi-threaders for full performance.");
        }
        if (DetectedOverlappingPerfMods.Count > 0 || DetectedMajorFrameworkMods.Count > 0)
        {
            string perfList = DetectedOverlappingPerfMods.Count > 0 ? string.Join(", ", DetectedOverlappingPerfMods) : "none";
            string fwList = DetectedMajorFrameworkMods.Count > 0 ? string.Join(", ", DetectedMajorFrameworkMods) : "none";
            Log.Message($"[RimTurbo 1.7] Compatibility profile — Major frameworks: [{fwList}]; Overlapping performance mods: [{perfList}] (auto-yielding on conflicting Harmony hooks).");
        }
    }

    public static string BuildCompatibilityDiagnosticReport()
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("=== RimTurbo 1.7 Compatibility & Diagnostics Report ===");
        sb.AppendLine($"RimTurbo: v{UI.ChangelogNotifier.CurrentVersion} | RimWorld: {RimWorld.VersionControl.CurrentVersionStringWithRev} | .NET: {Environment.Version} | CPUs: {Environment.ProcessorCount}");
        int modCount = LoadedModManager.RunningModsListForReading?.Count ?? 0;
        bool effParallel = RimTurboMod.OptimizationsActive &&
                           (RimTurboMod.Settings?.enableOptimizations ?? false) &&
                           (RimTurboMod.Settings?.enableParallelTicking ?? false) &&
                           !IncompatibleMultiThreaderActive;
        int effWorkers = effParallel ? TurboSpinPool.WorkerCount : 0;
        sb.AppendLine($"Active Mods: {modCount} | Active: {RimTurboMod.OptimizationsActive} | Master: {RimTurboMod.Settings?.enableOptimizations} | Parallel: {RimTurboMod.Settings?.enableParallelTicking} | Workers: {effWorkers}");
        sb.AppendLine($"MultiFloorSafeMode: {MultiFloorSingleMapActive} ({DetectedMultiFloorModName ?? "none"})");
        sb.AppendLine($"IncompatibleMultiThreader: {IncompatibleMultiThreaderActive} ({DetectedIncompatibleMultiThreaderName ?? "none"})");
        sb.AppendLine($"Detected Frameworks: {(DetectedMajorFrameworkMods.Count > 0 ? string.Join(", ", DetectedMajorFrameworkMods) : "none")}");
        sb.AppendLine($"Overlapping Perf Mods: {(DetectedOverlappingPerfMods.Count > 0 ? string.Join(", ", DetectedOverlappingPerfMods) : "none")}");

        var yielded = new List<string>(24);
        if (FastStatCache.HasExternalOuterStatPatch) yielded.Add("FastStatCache(OuterWorkerDefer)");
        else if (FastStatCache.HasExternalStatWorkerPatch) yielded.Add("FastStatCache(InnerMissDefer)");
        if (FastStatCache.HasExternalUncacheableStatPatch) yielded.Add("FastStatCache(SameTickTTL)");
        if (FastPawnTickPatches.HasExternalParallelBlockingTickPatch) yielded.Add("ParallelPawnStep");
        if (FastPawnTickPatches.HasExternalPatherCellTransitionPatch) yielded.Add("PatherInlineCellTransition");
        if (FastPawnTickPatches.HasExternalSituationalThoughtCreationPatch) yielded.Add("SituationalThoughtsFast");
        if (FastWorkAndSearchPatches.HasExternalCanReachOrDoorPatch) yielded.Add("CanReachCache");
        if (FastWorkAndSearchPatches.HasExternalBillIngredientsPatch) yielded.Add("BillIngredientsFastSkip");
        if (FastWorkAndSearchPatches.HasExternalStoreCellPatch) yielded.Add("StoreCellFastSkip");
        if (FastWorkAndSearchPatches.HasExternalVerbCanHitPatch) yielded.Add("VerbLOSCache");
        if (FastPathFinderPatches.HasExternalPathFinderPatch) yielded.Add("SparsePathFinder");
        if (SpatialChunkIndex.HasExternalDrawPatch) yielded.Add("SpatialDynamicDraw");
        if (OverlayAndSpeedPatches.HasExternalPortraitsPatch) yielded.Add("PortraitsFastCache");
        if (OverlayAndSpeedPatches.HasExternalDrawColonistPatch || UI.ColonistBarGrouping.HasExternalBarOverhaulPatch) yielded.Add("ColonistBarFastDraw");
        if (OverlayAndSpeedPatches.HasExternalMoteProgressBarPatch) yielded.Add("ZoomProgressBarCull");
        if (FastFrameRenderPatches.HasExternalDrawThingLabelPatch) yielded.Add("DrawThingLabelFast");
        if (FastFrameRenderPatches.HasExternalAlertRecalculatePatch) yielded.Add("AlertSameTickGuard");
        if (FastFrameRenderPatches.HasExternalBreakRiskAlertPatch) yielded.Add("BreakRiskSinglePass");
        if (FastModdedLookupsPatches.HasExternalInvisibilityPatch) yielded.Add("InvisibilityFastCache");
        sb.AppendLine($"Auto-Yielded Hooks: {(yielded.Count > 0 ? string.Join(", ", yielded) : "none (100% active)")}");

        List<ModContentPack> running = LoadedModManager.RunningModsListForReading;
        if (running != null && running.Count > 0)
        {
            sb.Append("Mod Load Order (PackageIds): ");
            for (int i = 0; i < running.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(running[i]?.PackageIdPlayerFacing ?? running[i]?.PackageId ?? "?");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static void MarkExternalPatchesDirty()
    {
        _externalPatchesDirty = true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static void FlushExternalPatchFlagsIfDirty()
    {
        if (_externalPatchesDirty || (TryGetHarmonyPatchSignature(out int sig) && sig != _lastSyncedHarmonyStateVer))
        {
            RefreshAllExternalPatchFlags();
        }
    }

    public static void RefreshAllExternalPatchFlags()
    {
        _externalPatchesDirty = false;
        if (_harmonyInstallingSet == null)
        {
            try
            {
                _harmonyInstallingSet = AppDomain.CurrentDomain.GetData("Harmony.MethodBodyPatching.Installing.v1") as HashSet<MethodBase>;
            }
            catch
            {
            }
        }
        if (TryGetHarmonyPatchSignature(out int sig))
        {
            _lastSyncedHarmonyStateVer = sig;
        }
        RefreshExternallyPatchedGenericDefinitions();
        // Refresh work/stat patch flags and clear IL auditor cache FIRST so FastStatCache,
        // FastPawnTickPatches, and ParallelPreTickEngine never re-audit against stale flags/verdicts!
        FastWorkAndSearchPatches.RefreshExternalPatchFlags();
        FastStatCache.RefreshExternalPatchFlags();
        WorkerThreadSafetyAuditor.ClearCache();
        FastReservationCache.RefreshExternalPatchFlags();
        FastPathFinderPatches.RefreshExternalPatchFlags();
        FastThingCompPatches.RefreshExternalPatchFlags();
        FastPawnTickPatches.RefreshExternalPatchFlags();
        FastModdedLookupsPatches.RefreshExternalPatchFlags();
        MapSpatialCache.RefreshExternalPatchFlags();
        SpatialChunkIndex.RefreshExternalPatchFlags();
        FastMapAndWorldPatches.RefreshExternalPatchFlags();
        FastColonyThoughtCache.RefreshExternalPatchFlags();
        ParallelPreTickEngine.RefreshExternalPatchFlags();
        OverlayAndSpeedPatches.RefreshExternalBarPatchFlags();
        FastFrameRenderPatches.RefreshExternalPatchFlags();
        UI.ColonistBarGrouping.RefreshExternalPatchFlags();
    }

    private static MethodBase NormalizeDeclaredMethod(MethodBase method)
    {
        if (method == null) return null;
        try
        {
            return method.GetDeclaredMember() ?? method;
        }
        catch
        {
            return method;
        }
    }

    private static bool TryGetOpenGenericMetadataMethod(MethodBase method, out MethodBase openDef)
    {
        openDef = null;
        if (method == null) return false;
        try
        {
            if (method is MethodInfo mi && mi.IsGenericMethod)
            {
                openDef = NormalizeDeclaredMethod(mi.GetGenericMethodDefinition());
                return openDef != null && !ReferenceEquals(openDef, method);
            }
            Type decl = method.DeclaringType;
            if (decl != null && decl.IsGenericType && !decl.IsGenericTypeDefinition)
            {
                MethodBase resolved = method.Module.ResolveMethod(method.MetadataToken);
                openDef = NormalizeDeclaredMethod(resolved);
                return openDef != null && !ReferenceEquals(openDef, method);
            }
        }
        catch
        {
        }
        return false;
    }

    private static void RefreshExternallyPatchedGenericDefinitions()
    {
        var set = new HashSet<MethodBase>();
        try
        {
            foreach (MethodBase pm in Harmony.GetAllPatchedMethods())
            {
                MethodBase norm = NormalizeDeclaredMethod(pm);
                if (norm == null || !HasDirectExternalHarmonyPatch(norm)) continue;
                if (norm is MethodInfo mi && mi.IsGenericMethod)
                {
                    set.Add(NormalizeDeclaredMethod(mi.GetGenericMethodDefinition()));
                }
                if (norm.DeclaringType != null && norm.DeclaringType.IsGenericType)
                {
                    if (norm.DeclaringType.IsGenericTypeDefinition)
                    {
                        set.Add(norm);
                    }
                    else if (TryGetOpenGenericMetadataMethod(norm, out MethodBase openTypeMethod))
                    {
                        set.Add(openTypeMethod);
                    }
                }
            }
        }
        catch
        {
        }
        _externallyPatchedGenericDefs = set;
    }

    private static bool HasDirectExternalHarmonyPatch(MethodBase method)
    {
        MethodBase norm = NormalizeDeclaredMethod(method);
        if (norm == null) return false;
        Patches info = Harmony.GetPatchInfo(norm);
        if (info == null) return false;
        return HasPatchFromExternalOwner(info.Prefixes) ||
               HasPatchFromExternalOwner(info.Postfixes) ||
               HasPatchFromExternalOwner(info.Transpilers) ||
               HasPatchFromExternalOwner(info.Finalizers) ||
               HasPatchFromExternalOwner(info.InnerPrefixes) ||
               HasPatchFromExternalOwner(info.InnerPostfixes) ||
               HasPatchFromExternalOwner(info.InnerFinalizers);
    }

    public static bool HasExternalHarmonyPatch(MethodBase method)
    {
        MethodBase norm = NormalizeDeclaredMethod(method);
        if (norm == null) return false;
        if (HasDirectExternalHarmonyPatch(norm)) return true;
        if (_externallyPatchedGenericDefs.Contains(norm)) return true;
        if (TryGetOpenGenericMetadataMethod(norm, out MethodBase openDef))
        {
            if (_externallyPatchedGenericDefs.Contains(openDef) || HasDirectExternalHarmonyPatch(openDef))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasDirectExternalPrefixOrTranspiler(MethodBase norm)
    {
        if (norm == null) return false;
        Patches info = Harmony.GetPatchInfo(norm);
        if (info == null) return false;
        return HasPatchFromExternalOwner(info.Prefixes) ||
               HasPatchFromExternalOwner(info.Transpilers) ||
               HasPatchFromExternalOwner(info.InnerPrefixes);
    }

    public static bool HasExternalPrefixOrTranspiler(MethodBase method)
    {
        MethodBase norm = NormalizeDeclaredMethod(method);
        if (norm == null) return false;
        if (HasDirectExternalPrefixOrTranspiler(norm)) return true;
        return TryGetOpenGenericMetadataMethod(norm, out MethodBase openDef) && HasDirectExternalPrefixOrTranspiler(openDef);
    }

    private static bool HasDirectExternalTranspiler(MethodBase norm)
    {
        if (norm == null) return false;
        Patches info = Harmony.GetPatchInfo(norm);
        return info != null && HasPatchFromExternalOwner(info.Transpilers);
    }

    public static bool HasExternalTranspiler(MethodBase method)
    {
        MethodBase norm = NormalizeDeclaredMethod(method);
        if (norm == null) return false;
        if (HasDirectExternalTranspiler(norm)) return true;
        return TryGetOpenGenericMetadataMethod(norm, out MethodBase openDef) && HasDirectExternalTranspiler(openDef);
    }

    private static bool HasDirectExternalPostfix(MethodBase norm)
    {
        if (norm == null) return false;
        Patches info = Harmony.GetPatchInfo(norm);
        return info != null && (HasPatchFromExternalOwner(info.Postfixes) || HasPatchFromExternalOwner(info.InnerPostfixes));
    }

    public static bool HasExternalPostfix(MethodBase method)
    {
        MethodBase norm = NormalizeDeclaredMethod(method);
        if (norm == null) return false;
        if (HasDirectExternalPostfix(norm)) return true;
        return TryGetOpenGenericMetadataMethod(norm, out MethodBase openDef) && HasDirectExternalPostfix(openDef);
    }

    public static bool HasPatchFromExternalOwner(IList<Patch> patches)
    {
        if (patches == null) return false;
        for (int i = 0; i < patches.Count; i++)
        {
            Patch p = patches[i];
            if (p != null && !string.Equals(p.owner, RimTurboHarmonyId, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}

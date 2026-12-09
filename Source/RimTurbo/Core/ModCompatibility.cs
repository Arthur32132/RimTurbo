using System;
using System.Collections.Generic;
using System.Reflection;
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

    public static void DetectLoadedMods()
    {
        MultiFloorSingleMapActive = false;
        DetectedMultiFloorModName = null;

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
                    if (IsMultiFloorModIdentifier(pkg, name, null))
                    {
                        MultiFloorSingleMapActive = true;
                        DetectedMultiFloorModName = !string.IsNullOrWhiteSpace(name) ? $"{name} ({pkg})" : pkg;
                        break;
                    }

                    List<Assembly> modAsms = mod.assemblies?.loadedAssemblies;
                    if (modAsms != null)
                    {
                        for (int a = 0; a < modAsms.Count; a++)
                        {
                            string asmName = modAsms[a]?.GetName().Name;
                            if (IsMultiFloorModIdentifier(null, null, asmName))
                            {
                                MultiFloorSingleMapActive = true;
                                DetectedMultiFloorModName = !string.IsNullOrWhiteSpace(name) ? $"{name} [{asmName}]" : asmName;
                                break;
                            }
                        }
                        if (MultiFloorSingleMapActive) break;
                    }
                }
            }

            if (!MultiFloorSingleMapActive)
            {
                Assembly[] domainAsms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < domainAsms.Length; i++)
                {
                    string asmName = domainAsms[i]?.GetName().Name;
                    if (IsMultiFloorModIdentifier(null, null, asmName))
                    {
                        MultiFloorSingleMapActive = true;
                        DetectedMultiFloorModName = asmName;
                        break;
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
    }

    public static void RefreshAllExternalPatchFlags()
    {
        // Refresh work/stat patch flags and clear IL auditor cache FIRST so FastStatCache,
        // FastPawnTickPatches, and ParallelPreTickEngine never re-audit against stale flags/verdicts!
        FastWorkAndSearchPatches.RefreshExternalPatchFlags();
        FastStatCache.RefreshExternalPatchFlags();
        WorkerThreadSafetyAuditor.ClearCache();
        FastReservationCache.RefreshExternalPatchFlags();
        FastPathFinderPatches.RefreshExternalPatchFlags();
        FastPawnTickPatches.RefreshExternalPatchFlags();
        FastThingCompPatches.RefreshExternalPatchFlags();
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

    public static bool HasExternalHarmonyPatch(MethodBase method)
    {
        if (method == null) return false;
        Patches info = Harmony.GetPatchInfo(method);
        if (info == null) return false;
        return HasPatchFromExternalOwner(info.Prefixes) ||
               HasPatchFromExternalOwner(info.Postfixes) ||
               HasPatchFromExternalOwner(info.Transpilers) ||
               HasPatchFromExternalOwner(info.Finalizers) ||
               HasPatchFromExternalOwner(info.InnerPrefixes) ||
               HasPatchFromExternalOwner(info.InnerPostfixes) ||
               HasPatchFromExternalOwner(info.InnerFinalizers);
    }

    public static bool HasExternalTranspiler(MethodBase method)
    {
        if (method == null) return false;
        Patches info = Harmony.GetPatchInfo(method);
        return info != null && HasPatchFromExternalOwner(info.Transpilers);
    }

    public static bool HasExternalPostfix(MethodBase method)
    {
        if (method == null) return false;
        Patches info = Harmony.GetPatchInfo(method);
        return info != null && (HasPatchFromExternalOwner(info.Postfixes) || HasPatchFromExternalOwner(info.InnerPostfixes));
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

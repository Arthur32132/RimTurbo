using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimTurbo.Core;

public static class FastReservationCache
{
    private sealed class ResIndex
    {
        public readonly HashSet<LocalTargetInfo> ReservedTargets = new(256);
        public bool Dirty = true;
    }

    private static readonly ConditionalWeakTable<ReservationManager, ResIndex> ResTable = new();
    private static readonly ConditionalWeakTable<PhysicalInteractionReservationManager, ResIndex> PhysTable = new();

    private static MethodInfo _miIsReserved;
    private static MethodInfo _miFirstRespectedReserver;
    private static MethodInfo _miTryGetReserver;
    private static MethodInfo _miReservedBy;
    private static MethodInfo _miCanReserve;
    private static MethodInfo _miPhysFirstReserver;
    private static MethodInfo _miPhysIsReservedBy;

    private static volatile bool _extIsReserved;
    private static volatile bool _extFirstRespectedReserver;
    private static volatile bool _extTryGetReserver;
    private static volatile bool _extReservedBy;
    private static volatile bool _extCanReserve;
    private static volatile bool _extPhysFirstReserver;
    private static volatile bool _extPhysIsReservedBy;

    public static void RefreshExternalPatchFlags()
    {
        _extIsReserved = ModCompatibility.HasExternalHarmonyPatch(_miIsReserved);
        _extFirstRespectedReserver = ModCompatibility.HasExternalHarmonyPatch(_miFirstRespectedReserver);
        _extTryGetReserver = ModCompatibility.HasExternalHarmonyPatch(_miTryGetReserver);
        _extReservedBy = ModCompatibility.HasExternalHarmonyPatch(_miReservedBy);
        _extCanReserve = ModCompatibility.HasExternalHarmonyPatch(_miCanReserve);
        _extPhysFirstReserver = ModCompatibility.HasExternalHarmonyPatch(_miPhysFirstReserver);
        _extPhysIsReservedBy = ModCompatibility.HasExternalHarmonyPatch(_miPhysIsReservedBy);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "reservations")]
    private static extern ref List<ReservationManager.Reservation> GetResList(ReservationManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "reservations")]
    private static extern ref List<PhysicalInteractionReservationManager.PhysicalInteractionReservation> GetPhysList(PhysicalInteractionReservationManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    private static extern ref Map GetResMap(ReservationManager instance);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasAnyActiveReservations(Map map)
    {
        ReservationManager rm = map?.reservationManager;
        return rm != null && GetResList(rm).Count > 0;
    }

    public static void Install(Harmony harmony)
    {
        HarmonyMethod deferIfParallel = new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(FastWorkAndSearchPatches.DeferToMainIfInParallelPhasePrefix));

        // ReservationManager mutators -> Reserve always marks ResIndex dirty (without wiping EmptyScannerCache); Releases only invalidate when a reservation is actually removed!
        var resReserve = AccessTools.Method(typeof(ReservationManager), nameof(ReservationManager.Reserve));
        if (resReserve != null)
        {
            harmony.Patch(resReserve,
                prefix: deferIfParallel,
                postfix: new HarmonyMethod(typeof(FastReservationCache), nameof(OnResAddedPostfix)));
        }

        string[] resReleasers =
        {
            nameof(ReservationManager.Release),
            nameof(ReservationManager.ReleaseAllForTarget),
            nameof(ReservationManager.ReleaseClaimedBy),
            nameof(ReservationManager.ReleaseAllClaimedBy)
        };
        foreach (string m in resReleasers)
        {
            var mi = AccessTools.Method(typeof(ReservationManager), m);
            if (mi != null)
            {
                harmony.Patch(mi,
                    prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(CaptureResCountPrefix)),
                    postfix: new HarmonyMethod(typeof(FastReservationCache), nameof(OnResReleasedPostfix)));
            }
        }

        var resExpose = AccessTools.Method(typeof(ReservationManager), nameof(ReservationManager.ExposeData));
        if (resExpose != null)
        {
            harmony.Patch(resExpose, postfix: new HarmonyMethod(typeof(FastReservationCache), nameof(MarkResDirty)));
        }

        // PhysicalInteractionReservationManager mutators
        var physReserve = AccessTools.Method(typeof(PhysicalInteractionReservationManager), nameof(PhysicalInteractionReservationManager.Reserve));
        if (physReserve != null)
        {
            harmony.Patch(physReserve,
                prefix: deferIfParallel,
                postfix: new HarmonyMethod(typeof(FastReservationCache), nameof(OnPhysAddedPostfix)));
        }

        string[] physReleasers =
        {
            nameof(PhysicalInteractionReservationManager.Release),
            nameof(PhysicalInteractionReservationManager.ReleaseAllForTarget),
            nameof(PhysicalInteractionReservationManager.ReleaseClaimedBy),
            nameof(PhysicalInteractionReservationManager.ReleaseAllClaimedBy)
        };
        foreach (string m in physReleasers)
        {
            var mi = AccessTools.Method(typeof(PhysicalInteractionReservationManager), m);
            if (mi != null)
            {
                harmony.Patch(mi,
                    prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(CapturePhysCountPrefix)),
                    postfix: new HarmonyMethod(typeof(FastReservationCache), nameof(OnPhysReleasedPostfix)));
            }
        }

        var physExpose = AccessTools.Method(typeof(PhysicalInteractionReservationManager), nameof(PhysicalInteractionReservationManager.ExposeData));
        if (physExpose != null)
        {
            harmony.Patch(physExpose, postfix: new HarmonyMethod(typeof(FastReservationCache), nameof(MarkPhysDirty)));
        }

        // Fast-path ReservationManager queries
        _miIsReserved = AccessTools.Method(typeof(ReservationManager), nameof(ReservationManager.IsReserved));
        harmony.Patch(
            _miIsReserved,
            prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(IsReservedPrefix)) { priority = Priority.Last });

        _miFirstRespectedReserver = AccessTools.Method(typeof(ReservationManager), nameof(ReservationManager.FirstRespectedReserver));
        harmony.Patch(
            _miFirstRespectedReserver,
            prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(FirstRespectedReserverPrefix)) { priority = Priority.Last });

        _miTryGetReserver = AccessTools.Method(typeof(ReservationManager), nameof(ReservationManager.TryGetReserver));
        harmony.Patch(
            _miTryGetReserver,
            prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(TryGetReserverPrefix)) { priority = Priority.Last });

        _miReservedBy = AccessTools.Method(typeof(ReservationManager), nameof(ReservationManager.ReservedBy), new[] { typeof(LocalTargetInfo), typeof(Pawn), typeof(Job) });
        harmony.Patch(
            _miReservedBy,
            prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(ReservedByPrefix)) { priority = Priority.Last });

        _miCanReserve = AccessTools.Method(typeof(ReservationManager), nameof(ReservationManager.CanReserve));
        harmony.Patch(
            _miCanReserve,
            prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(CanReservePrefix)) { priority = Priority.Last });

        // Fast-path PhysicalInteractionReservationManager queries (called EVERY TICK in JobDriver fail conditions!)
        _miPhysFirstReserver = AccessTools.Method(typeof(PhysicalInteractionReservationManager), nameof(PhysicalInteractionReservationManager.FirstReserverOf));
        harmony.Patch(
            _miPhysFirstReserver,
            prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(PhysFirstReserverPrefix)) { priority = Priority.Last });

        _miPhysIsReservedBy = AccessTools.Method(typeof(PhysicalInteractionReservationManager), nameof(PhysicalInteractionReservationManager.IsReservedBy));
        harmony.Patch(
            _miPhysIsReservedBy,
            prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(PhysIsReservedByPrefix)) { priority = Priority.Last });

        RefreshExternalPatchFlags();
    }

    public static void CaptureResCountPrefix(ReservationManager __instance, out int __state)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        __state = __instance != null ? GetResList(__instance).Count : -1;
    }

    public static void OnResAddedPostfix(ReservationManager __instance, bool __result)
    {
        if (__result && __instance != null && ResTable.TryGetValue(__instance, out ResIndex idx))
        {
            idx.Dirty = true;
        }
    }

    public static void OnResReleasedPostfix(ReservationManager __instance, int __state)
    {
        if (__instance != null && GetResList(__instance).Count != __state)
        {
            FastWorkAndSearchPatches.BumpWorkEpoch();
            if (ResTable.TryGetValue(__instance, out ResIndex idx))
            {
                idx.Dirty = true;
            }
        }
    }

    public static void CapturePhysCountPrefix(PhysicalInteractionReservationManager __instance, out int __state)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        __state = __instance != null ? GetPhysList(__instance).Count : -1;
    }

    public static void OnPhysAddedPostfix(PhysicalInteractionReservationManager __instance)
    {
        if (__instance != null && PhysTable.TryGetValue(__instance, out ResIndex idx))
        {
            idx.Dirty = true;
        }
    }

    public static void OnPhysReleasedPostfix(PhysicalInteractionReservationManager __instance, int __state)
    {
        if (__instance != null && GetPhysList(__instance).Count != __state)
        {
            FastWorkAndSearchPatches.BumpWorkEpoch();
            if (PhysTable.TryGetValue(__instance, out ResIndex idx))
            {
                idx.Dirty = true;
            }
        }
    }

    public static void MarkResDirty(ReservationManager __instance)
    {
        FastWorkAndSearchPatches.BumpWorkEpoch();
        if (__instance != null && ResTable.TryGetValue(__instance, out ResIndex idx))
        {
            idx.Dirty = true;
        }
    }

    public static void MarkPhysDirty(PhysicalInteractionReservationManager __instance)
    {
        FastWorkAndSearchPatches.BumpWorkEpoch();
        if (__instance != null && PhysTable.TryGetValue(__instance, out ResIndex idx))
        {
            idx.Dirty = true;
        }
    }

    public static void EnsureCleanOnMainThread(Map map)
    {
        if (map == null) return;
        ReservationManager rm = map.reservationManager;
        if (rm != null)
        {
            List<ReservationManager.Reservation> list = GetResList(rm);
            if (list.Count > 0)
            {
                ResIndex idx = ResTable.GetOrCreateValue(rm);
                if (idx.Dirty)
                {
                    idx.ReservedTargets.Clear();
                    for (int i = 0; i < list.Count; i++) idx.ReservedTargets.Add(list[i].Target);
                    idx.Dirty = false;
                }
            }
        }

        PhysicalInteractionReservationManager pm = map.physicalInteractionReservationManager;
        if (pm != null)
        {
            List<PhysicalInteractionReservationManager.PhysicalInteractionReservation> pList = GetPhysList(pm);
            if (pList.Count > 0)
            {
                ResIndex pIdx = PhysTable.GetOrCreateValue(pm);
                if (pIdx.Dirty)
                {
                    pIdx.ReservedTargets.Clear();
                    for (int i = 0; i < pList.Count; i++) pIdx.ReservedTargets.Add(pList[i].target);
                    pIdx.Dirty = false;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyReservation(ReservationManager mgr, LocalTargetInfo target)
    {
        List<ReservationManager.Reservation> list = GetResList(mgr);
        if (list.Count == 0) return false;

        ResIndex idx = ResTable.GetOrCreateValue(mgr);
        if (idx.Dirty)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            idx.ReservedTargets.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                idx.ReservedTargets.Add(list[i].Target);
            }
            idx.Dirty = false;
        }
        return idx.ReservedTargets.Contains(target);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyPhysReservation(PhysicalInteractionReservationManager mgr, LocalTargetInfo target)
    {
        List<PhysicalInteractionReservationManager.PhysicalInteractionReservation> list = GetPhysList(mgr);
        if (list.Count == 0) return false;

        ResIndex idx = PhysTable.GetOrCreateValue(mgr);
        if (idx.Dirty)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            idx.ReservedTargets.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                idx.ReservedTargets.Add(list[i].target);
            }
            idx.Dirty = false;
        }
        return idx.ReservedTargets.Contains(target);
    }

    public static bool IsReservedPrefix(ReservationManager __instance, LocalTargetInfo target, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extIsReserved || __instance == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        __result = target.IsValid && HasAnyReservation(__instance, target);
        return false;
    }

    public static bool FirstRespectedReserverPrefix(ReservationManager __instance, LocalTargetInfo target, ref Pawn __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extFirstRespectedReserver || __instance == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (!target.IsValid || !HasAnyReservation(__instance, target))
        {
            __result = null;
            return false;
        }
        return true;
    }

    public static bool TryGetReserverPrefix(ReservationManager __instance, LocalTargetInfo target, out Pawn reserver, ref bool __result)
    {
        reserver = null;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extTryGetReserver || __instance == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (!target.IsValid || !HasAnyReservation(__instance, target))
        {
            __result = false;
            return false;
        }
        return true;
    }

    public static bool ReservedByPrefix(ReservationManager __instance, LocalTargetInfo target, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extReservedBy || __instance == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (!target.IsValid || !HasAnyReservation(__instance, target))
        {
            __result = false;
            return false;
        }
        return true;
    }

    public static bool CanReservePrefix(
        ReservationManager __instance,
        Pawn claimant,
        LocalTargetInfo target,
        int maxPawns,
        int stackCount,
        ReservationLayerDef layer,
        bool ignoreOtherReservations,
        ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extCanReserve || __instance == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (claimant == null) return true;

        Map map = GetResMap(__instance);
        if (!claimant.Spawned || claimant.Map != map || !target.IsValid || target.ThingDestroyed)
        {
            __result = false;
            return false;
        }
        if (target.HasThing && target.Thing.SpawnedOrAnyParentSpawned && target.Thing.MapHeld != map)
        {
            __result = false;
            return false;
        }
        int avail = !target.HasThing ? 1 : target.Thing.stackCount;
        int needed = stackCount == -1 ? avail : stackCount;
        if (needed > avail)
        {
            __result = false;
            return false;
        }
        if (ignoreOtherReservations)
        {
            __result = true;
            return false;
        }

        // O(1) check: if neither physical interaction nor reservation index has target (and no interaction cell reservation), return true immediately!
        if (HasAnyPhysReservation(map.physicalInteractionReservationManager, target))
        {
            return true;
        }
        if (HasAnyReservation(__instance, target))
        {
            return true;
        }
        if (target.HasThing && target.Thing is Building b && b.def.hasInteractionCell)
        {
            if (ModCompatibility.MultiFloorSingleMapActive) return true;
            IntVec3 ic = b.InteractionCell;
            Building edifice = ic.GetEdifice(map);
            LocalTargetInfo checkTarget = edifice != null ? (LocalTargetInfo)edifice : (LocalTargetInfo)ic;
            if (HasAnyReservation(__instance, checkTarget))
            {
                return true;
            }
        }

        __result = true;
        return false;
    }

    public static bool PhysFirstReserverPrefix(PhysicalInteractionReservationManager __instance, LocalTargetInfo target, ref Pawn __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extPhysFirstReserver || __instance == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (!target.IsValid || !HasAnyPhysReservation(__instance, target))
        {
            __result = null;
            return false;
        }
        return true;
    }

    public static bool PhysIsReservedByPrefix(PhysicalInteractionReservationManager __instance, LocalTargetInfo target, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extPhysIsReservedBy || __instance == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (!target.IsValid || !HasAnyPhysReservation(__instance, target))
        {
            __result = false;
            return false;
        }
        return true;
    }
}

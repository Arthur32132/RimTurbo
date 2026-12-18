using System;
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
        public int SyncedListVersion = -1;
        public bool Dirty = true;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    private static extern ref int GetResListVersion(List<ReservationManager.Reservation> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    private static extern ref int GetPhysListVersion(List<PhysicalInteractionReservationManager.PhysicalInteractionReservation> list);

    private static readonly ConditionalWeakTable<ReservationManager, ResIndex> ResTable = new();
    private static readonly ConditionalWeakTable<PhysicalInteractionReservationManager, ResIndex> PhysTable = new();

    private static MethodInfo _miIsReserved;
    private static MethodInfo _miFirstRespectedReserver;
    private static MethodInfo _miTryGetReserver;
    private static MethodInfo _miReservedBy;
    private static MethodInfo _miCanReserve;
    private static MethodInfo _miPhysFirstReserver;
    private static MethodInfo _miPhysIsReservedBy;
    private static MethodInfo _miPhysIsReserved;

    private static volatile bool _extIsReserved;
    private static volatile bool _extFirstRespectedReserver;
    private static volatile bool _extTryGetReserver;
    private static volatile bool _extReservedBy;
    private static volatile bool _extCanReserve;
    private static volatile bool _extPhysFirstReserver;
    private static volatile bool _extPhysIsReservedBy;
    private static volatile bool _extPhysIsReserved;

    public static void RefreshExternalPatchFlags()
    {
        _extIsReserved = ModCompatibility.HasExternalHarmonyPatch(_miIsReserved);
        _extFirstRespectedReserver = ModCompatibility.HasExternalHarmonyPatch(_miFirstRespectedReserver);
        _extTryGetReserver = ModCompatibility.HasExternalHarmonyPatch(_miTryGetReserver);
        _extReservedBy = ModCompatibility.HasExternalHarmonyPatch(_miReservedBy);
        _extPhysFirstReserver = ModCompatibility.HasExternalHarmonyPatch(_miPhysFirstReserver);
        _extPhysIsReservedBy = ModCompatibility.HasExternalHarmonyPatch(_miPhysIsReservedBy);
        _extPhysIsReserved = ModCompatibility.HasExternalHarmonyPatch(_miPhysIsReserved);
        _extCanReserve =
            ModCompatibility.HasExternalHarmonyPatch(_miCanReserve) ||
            _extTryGetReserver ||
            _extPhysIsReserved ||
            _extPhysIsReservedBy ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.InteractionCell))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThingUtility), nameof(ThingUtility.InteractionCellWhenAt)));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> BuildingUsesBaseInteractionCell = new();

    private static bool UsesVanillaInteractionCell(Type buildingType)
    {
        if (buildingType == typeof(Building)) return true;
        return BuildingUsesBaseInteractionCell.GetOrAdd(buildingType, static t =>
        {
            PropertyInfo p = t.GetProperty(nameof(Thing.InteractionCell), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return p?.GetMethod != null && p.GetMethod.DeclaringType == typeof(Thing);
        });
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
        HarmonyMethod deferIfParallel = new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(FastWorkAndSearchPatches.DeferToMainIfInParallelPhasePrefix)) { priority = Priority.First };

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
                    prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(CaptureResCountPrefix)) { priority = Priority.First },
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
                    prefix: new HarmonyMethod(typeof(FastReservationCache), nameof(CapturePhysCountPrefix)) { priority = Priority.First },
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

        _miPhysIsReserved = AccessTools.Method(typeof(PhysicalInteractionReservationManager), nameof(PhysicalInteractionReservationManager.IsReserved));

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
        __state = __instance != null ? GetResListVersion(GetResList(__instance)) : -1;
    }

    public static void OnResAddedPostfix(ReservationManager __instance, bool __result)
    {
        if (__result)
        {
            ParallelPreTickEngine.NotifySameTickWorldMutation();
            if (__instance != null && ResTable.TryGetValue(__instance, out ResIndex idx))
            {
                idx.Dirty = true;
            }
        }
    }

    public static void OnResReleasedPostfix(ReservationManager __instance, int __state)
    {
        if (__instance != null && GetResListVersion(GetResList(__instance)) != __state)
        {
            ParallelPreTickEngine.NotifySameTickWorldMutation();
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
        __state = __instance != null ? GetPhysListVersion(GetPhysList(__instance)) : -1;
    }

    public static void OnPhysAddedPostfix(PhysicalInteractionReservationManager __instance)
    {
        ParallelPreTickEngine.NotifySameTickWorldMutation();
        if (__instance != null && PhysTable.TryGetValue(__instance, out ResIndex idx))
        {
            idx.Dirty = true;
        }
    }

    public static void OnPhysReleasedPostfix(PhysicalInteractionReservationManager __instance, int __state)
    {
        if (__instance != null && GetPhysListVersion(GetPhysList(__instance)) != __state)
        {
            ParallelPreTickEngine.NotifySameTickWorldMutation();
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
            int curVer = GetResListVersion(list);
            if (list.Count > 0)
            {
                ResIndex idx = ResTable.GetOrCreateValue(rm);
                if (idx.Dirty || idx.SyncedListVersion != curVer)
                {
                    idx.ReservedTargets.Clear();
                    for (int i = 0; i < list.Count; i++) idx.ReservedTargets.Add(list[i].Target);
                    idx.SyncedListVersion = curVer;
                    idx.Dirty = false;
                }
            }
            else if (ResTable.TryGetValue(rm, out ResIndex emptyIdx) && (emptyIdx.Dirty || emptyIdx.ReservedTargets.Count > 0))
            {
                emptyIdx.ReservedTargets.Clear();
                emptyIdx.SyncedListVersion = curVer;
                emptyIdx.Dirty = false;
            }
        }

        PhysicalInteractionReservationManager pm = map.physicalInteractionReservationManager;
        if (pm != null)
        {
            List<PhysicalInteractionReservationManager.PhysicalInteractionReservation> pList = GetPhysList(pm);
            int curPVer = GetPhysListVersion(pList);
            if (pList.Count > 0)
            {
                ResIndex pIdx = PhysTable.GetOrCreateValue(pm);
                if (pIdx.Dirty || pIdx.SyncedListVersion != curPVer)
                {
                    pIdx.ReservedTargets.Clear();
                    for (int i = 0; i < pList.Count; i++) pIdx.ReservedTargets.Add(pList[i].target);
                    pIdx.SyncedListVersion = curPVer;
                    pIdx.Dirty = false;
                }
            }
            else if (PhysTable.TryGetValue(pm, out ResIndex emptyPIdx) && (emptyPIdx.Dirty || emptyPIdx.ReservedTargets.Count > 0))
            {
                emptyPIdx.ReservedTargets.Clear();
                emptyPIdx.SyncedListVersion = curPVer;
                emptyPIdx.Dirty = false;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyReservation(ReservationManager mgr, LocalTargetInfo target)
    {
        List<ReservationManager.Reservation> list = GetResList(mgr);
        if (list.Count == 0) return false;

        int curVer = GetResListVersion(list);
        ResIndex idx = ResTable.GetOrCreateValue(mgr);
        if (idx.Dirty || idx.SyncedListVersion != curVer)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            if (!idx.Dirty)
            {
                FastWorkAndSearchPatches.BumpWorkEpoch();
            }
            idx.ReservedTargets.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                idx.ReservedTargets.Add(list[i].Target);
            }
            idx.SyncedListVersion = curVer;
            idx.Dirty = false;
        }
        return idx.ReservedTargets.Contains(target);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyPhysReservation(PhysicalInteractionReservationManager mgr, LocalTargetInfo target)
    {
        List<PhysicalInteractionReservationManager.PhysicalInteractionReservation> list = GetPhysList(mgr);
        if (list.Count == 0) return false;

        int curVer = GetPhysListVersion(list);
        ResIndex idx = PhysTable.GetOrCreateValue(mgr);
        if (idx.Dirty || idx.SyncedListVersion != curVer)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            if (!idx.Dirty)
            {
                FastWorkAndSearchPatches.BumpWorkEpoch();
            }
            idx.ReservedTargets.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                idx.ReservedTargets.Add(list[i].target);
            }
            idx.SyncedListVersion = curVer;
            idx.Dirty = false;
        }
        return idx.ReservedTargets.Contains(target);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldBypassReservationFastPath(bool hasExternalPatch, object instance)
    {
        bool shouldDefer = ParallelPreTickEngine.ShouldDeferToMainThread;
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableWorkGiverOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            hasExternalPatch ||
            instance == null)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (!shouldDefer && !ParallelPreTickEngine.IsMainThreadFast)
        {
            return true;
        }
        return false;
    }

    public static bool IsReservedPrefix(ReservationManager __instance, LocalTargetInfo target, ref bool __result)
    {
        if (ShouldBypassReservationFastPath(_extIsReserved, __instance)) return true;
        __result = target.IsValid && HasAnyReservation(__instance, target);
        return false;
    }

    public static bool FirstRespectedReserverPrefix(ReservationManager __instance, LocalTargetInfo target, ref Pawn __result)
    {
        if (ShouldBypassReservationFastPath(_extFirstRespectedReserver, __instance)) return true;
        if (!target.IsValid || !HasAnyReservation(__instance, target))
        {
            __result = null;
            return false;
        }
        if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
        return true;
    }

    public static bool TryGetReserverPrefix(ReservationManager __instance, LocalTargetInfo target, out Pawn reserver, ref bool __result)
    {
        reserver = null;
        if (ShouldBypassReservationFastPath(_extTryGetReserver, __instance)) return true;
        if (!target.IsValid || !HasAnyReservation(__instance, target))
        {
            __result = false;
            return false;
        }
        if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
        return true;
    }

    public static bool ReservedByPrefix(ReservationManager __instance, LocalTargetInfo target, ref bool __result)
    {
        if (ShouldBypassReservationFastPath(_extReservedBy, __instance)) return true;
        if (!target.IsValid || !HasAnyReservation(__instance, target))
        {
            __result = false;
            return false;
        }
        if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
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
        if (ShouldBypassReservationFastPath(_extCanReserve, __instance)) return true;
        if (claimant == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }

        Map map = GetResMap(__instance);
        if (!claimant.Spawned || claimant.Map != map || !target.IsValid || target.ThingDestroyed)
        {
            __result = false;
            return false;
        }
        // exact vanilla 1.7 CanReserve check (carried/held things must stay reservable)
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
        // CRITICAL: Vanilla ReservationManager.CanReserve mutates per-map List<Pawn> tmpReservers without locking;
        // NEVER fall back into vanilla CanReserve on a parallel PreTick worker thread!
        if (HasAnyPhysReservation(map.physicalInteractionReservationManager, target))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (HasAnyReservation(__instance, target))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (target.HasThing && target.Thing is Building b && b.def.hasInteractionCell)
        {
            if (ModCompatibility.MultiFloorSingleMapActive)
            {
                if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
                return true;
            }
            if (!b.Spawned || b.Map != map)
            {
                // Vanilla CanReserve accesses map.edificeGrid[b.InteractionCell] without checking b.Spawned;
                // return true (__result = true, skip original) safely when unspawned/held rather than crashing EdificeGrid!
                __result = true;
                return false;
            }
            if (ParallelPreTickEngine.ShouldDeferToMainThread && !UsesVanillaInteractionCell(b.GetType()))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            IntVec3 ic = b.InteractionCell;
            if (!ic.InBounds(map))
            {
                __result = true;
                return false;
            }
            Building edifice = ic.GetEdifice(map);
            LocalTargetInfo checkTarget = edifice != null ? (LocalTargetInfo)edifice : (LocalTargetInfo)ic;
            if (HasAnyPhysReservation(map.physicalInteractionReservationManager, checkTarget) ||
                HasAnyReservation(__instance, checkTarget))
            {
                if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
                return true;
            }
        }

        __result = true;
        return false;
    }

    public static bool PhysFirstReserverPrefix(PhysicalInteractionReservationManager __instance, LocalTargetInfo target, ref Pawn __result)
    {
        if (ShouldBypassReservationFastPath(_extPhysFirstReserver, __instance)) return true;
        if (!target.IsValid || !HasAnyPhysReservation(__instance, target))
        {
            __result = null;
            return false;
        }
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            List<PhysicalInteractionReservationManager.PhysicalInteractionReservation> list = GetPhysList(__instance);
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (r != null && r.target == target)
                {
                    __result = r.claimant;
                    return false;
                }
            }
            __result = null;
            return false;
        }
        return true;
    }

    public static bool PhysIsReservedByPrefix(PhysicalInteractionReservationManager __instance, LocalTargetInfo target, ref bool __result)
    {
        if (ShouldBypassReservationFastPath(_extPhysIsReservedBy, __instance)) return true;
        if (!target.IsValid || !HasAnyPhysReservation(__instance, target))
        {
            __result = false;
            return false;
        }
        if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
        return true;
    }
}

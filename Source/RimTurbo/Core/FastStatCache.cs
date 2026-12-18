using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimTurbo.Core;

public static class FastStatCache
{
    private const int L2Size = 1 << 18; // 262,144 slots (4.2 MB, fits inside 14600KF L3 cache)
    private const int L2Mask = L2Size - 1;

    private const int L1Size = 1 << 13; // 8,192 slots per thread (128 KB, fits inside L2 cache)
    private const int L1Mask = L1Size - 1;

    private const int VersionMask = (1 << 16) - 1; // 65,536 version buckets

    internal const byte PosNone = 0;
    internal const byte PosGlowOnly = 1;
    internal const byte PosRoomGlowOutdoors = 2;
    internal const byte PosFullCell = 3;

    private struct SeqCacheSlot
    {
        public uint Seq; // Even = valid, Odd = writing
        public int ExpireTick;
        public int Ttl;
        public ushort Epoch;
        public float Value;
        public ulong Key;
    }

    private struct LocalCacheSlot
    {
        public int ExpireTick;
        public int Ttl;
        public ushort Epoch;
        public float Value;
        public ulong Key;
    }

    public struct PendingStatMiss
    {
        public StatWorker PrevBypassWorker;
        public Thing PrevBypassThing;
        public ulong Key;
        public int TicksGame;
        public int Ttl;
        public int L1Idx;
        public int L2Idx;
        public ushort Epoch;
        public bool Active;
        public bool HasBypassFrame;
        public bool SharedLockTaken;
    }

    private static readonly SeqCacheSlot[] L2 = new SeqCacheSlot[L2Size];
    private static readonly int[] ThingVersions = new int[VersionMask + 1];
    private static readonly int[] RoomVersions = new int[VersionMask + 1];

    [ThreadStatic]
    private static LocalCacheSlot[] _tL1;

    [ThreadStatic]
    private static StatWorker _tBypassImmediateReqWorker;

    [ThreadStatic]
    private static Thing _tBypassImmediateReqThing;

    [ThreadStatic]
    private static bool _tHoldsSharedStatLock;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnterSharedStatLockIfNeeded(ref bool lockTaken)
    {
        if (_tHoldsSharedStatLock)
        {
            return;
        }
        Monitor.Enter(SharedMutableStatLock, ref lockTaken);
        if (lockTaken)
        {
            _tHoldsSharedStatLock = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExitSharedStatLockIfTaken(bool lockTaken)
    {
        if (lockTaken)
        {
            _tHoldsSharedStatLock = false;
            Monitor.Exit(SharedMutableStatLock);
        }
    }

    private static byte[] _statPosKind;
    private static bool[] _statPosSunlightOnly;
    private static bool[] _statNeedsWorkerLock;
    private static bool[] _statUncacheable;
    private static bool[] _statHasExternalPartOrWorker;
    private static bool[] _statNotWorkerSafe;
    private static bool[] _statHasContentsBeauty;
    private static volatile bool _metadataInitialized;
    private static readonly object MetadataLock = new();
    internal static readonly object SharedMutableStatLock = new();

    private static MethodInfo _miGetValueThing;
    private static MethodInfo _miGetValueThingPawn;
    private static MethodInfo _miGetValueReq;
    private static MethodInfo _miGetValueAbstract;
    private static MethodInfo _miGetValueAbstractAbility;
    private static MethodInfo _miGetValueUnfinalized;
    private static MethodInfo _miFinalizeValue;
    private static MethodInfo _miIsDisabledFor;
    private static MethodInfo _miGetBaseValueFor;
    private static MethodInfo _miStatOffsetFromGear;
    private static MethodInfo _miStatFactorFromGear;
    private static MethodInfo _miRelevantGear;
    private static MethodInfo _miStatExtGetValueThing;
    private static MethodInfo _miStatExtGetValueThingPawn;
    private static MethodInfo _miStatExtGetValueAbstract;
    private static MethodInfo _miStatExtGetValueAbstractAbility;
    private static MethodInfo _miGetCapLevel;
    private static volatile bool _hasExternalOuterStatPatch;
    private static volatile bool _hasExternalInnerStatPatch;
    private static volatile bool _hasExternalStatWorkerPatch;
    private static volatile bool _hasExternalGetCapLevelPatch;
    private static volatile bool _hasExternalInnerCapCalcPatch;
    private static volatile bool _hasExternalReqPostfix;
    private static volatile bool _hasExternalThingNonPostfixOrEarlyPatch;
    private static bool _waylithStaleCapHandlerRegistered;

    private delegate bool TryReadCachedCapDelegate(PawnCapacitiesHandler handler, PawnCapacityDef capacity, out float val);
    private delegate object GetOrInitCapElemDelegate(PawnCapacitiesHandler handler, PawnCapacityDef capacity, out int status, out float val);
    private static TryReadCachedCapDelegate _tryReadCachedCap;
    private static GetOrInitCapElemDelegate _getOrInitCapElem;
    private static Action<object, int> _setCapElemStatus;
    private static Action<object, float> _setCapElemValAndCached;
    private static volatile bool _hasExternalReqNonPostfixPatch;
    private static volatile bool _hasAnyExternalStatPartOrWorker;
    private static volatile bool _hasExternalThingCompStatPatch;
    private static volatile bool _hasExternalContentsBeautyPatch;
    private static short[] _defExpectedVanillaStatCompCount;

    // Global epoch bumped on map reload / new game so stale thingIDNumbers never collide across saves
    private static int _globalEpoch = 1;
    private static int _envEpoch = 1;

    internal static ushort GlobalEpoch => (ushort)Volatile.Read(ref _globalEpoch);
    internal static ushort EnvEpoch => (ushort)Volatile.Read(ref _envEpoch);
    internal static int CurrentEnvEpoch => Volatile.Read(ref _envEpoch);
    internal static void BumpGlobalEpoch()
    {
        int next = Interlocked.Increment(ref _globalEpoch);
        if ((ushort)next == 0) Interlocked.Increment(ref _globalEpoch);
    }
    internal static bool HasExternalStatWorkerPatch => _hasExternalStatWorkerPatch;
    internal static bool HasExternalOuterStatPatch => _hasExternalOuterStatPatch;
    internal static bool HasExternalUncacheableStatPatch => _hasExternalReqNonPostfixPatch;

    private static bool IsVerifiedCacheableInnerStatPatch(Patch p)
    {
        if (p == null) return true;
        if (string.Equals(p.owner, ModCompatibility.RimTurboHarmonyId, StringComparison.Ordinal)) return true;
        // Vanilla Expanded Framework (OskarPotocki.VEF) installs pure read-only apparel/weapon equippedStatFactors,
        // monster-attribute, and animal-gene modifiers on StatWorker.GetValueUnfinalized whose inputs are invalidated
        // immediately by FastStatCache's apparel/equipment/hediff/gene hooks + 120t/600t TTL.
        if (string.Equals(p.owner, "OskarPotocki.VEF", StringComparison.Ordinal))
        {
            string declName = p.PatchMethod?.DeclaringType?.FullName;
            if (declName == "VEF.Apparels.VanillaExpandedFramework_StatWorker_GetValueUnfinalized_Transpiler" ||
                declName == "VEF.Monsters.VEF_Monsters_StatWorker_GetValueUnfinalized_Patch" ||
                declName == "VEF.AnimalGenes.VEF_AnimalGenes_StatWorker_GetValueUnfinalized_Patch")
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasUncacheableExternalStatPatch(MethodBase method)
    {
        if (method == null) return false;
        Patches info = Harmony.GetPatchInfo(method);
        if (info == null) return false;
        return HasUncacheableExternalPatchInList(info.Prefixes) ||
               HasUncacheableExternalPatchInList(info.Postfixes) ||
               HasUncacheableExternalPatchInList(info.Transpilers) ||
               HasUncacheableExternalPatchInList(info.Finalizers) ||
               HasUncacheableExternalPatchInList(info.InnerPrefixes) ||
               HasUncacheableExternalPatchInList(info.InnerPostfixes) ||
               HasUncacheableExternalPatchInList(info.InnerFinalizers);
    }

    private static bool HasUncacheableExternalPatchInList(IList<Patch> patches)
    {
        if (patches == null) return false;
        for (int i = 0; i < patches.Count; i++)
        {
            if (!IsVerifiedCacheableInnerStatPatch(patches[i])) return true;
        }
        return false;
    }

    private static bool HasHighPriorityExternalPostfix(MethodBase method)
    {
        Patches info = method != null ? Harmony.GetPatchInfo(method) : null;
        if (info?.Postfixes == null) return false;
        for (int i = 0; i < info.Postfixes.Count; i++)
        {
            Patch p = info.Postfixes[i];
            if (p != null &&
                !string.Equals(p.owner, ModCompatibility.RimTurboHarmonyId, StringComparison.Ordinal) &&
                (p.priority > Priority.Normal || (p.before != null && Array.IndexOf(p.before, ModCompatibility.RimTurboHarmonyId) >= 0)))
            {
                return true;
            }
        }
        return false;
    }

    public static void RefreshExternalPatchFlags()
    {
        if (_miGetValueThing == null) return;
        _hasExternalOuterStatPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miGetValueThing) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetValueThingPawn) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetValueReq) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetValueAbstract) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetValueAbstractAbility) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatExtGetValueThing) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatExtGetValueThingPawn) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatExtGetValueAbstract) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatExtGetValueAbstractAbility);
        bool extHelperPatch =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Trait), nameof(Trait.OffsetOfStat))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Trait), nameof(Trait.MultiplierOfStat))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffStatsUtility), nameof(HediffStatsUtility.GetStatOffsetForSeverity))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffStatsUtility), nameof(HediffStatsUtility.GetStatFactorForSeverity))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Scenario), nameof(Scenario.GetStatFactor)));
        _hasExternalInnerStatPatch =
            extHelperPatch ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetValueUnfinalized) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFinalizeValue) ||
            ModCompatibility.HasExternalHarmonyPatch(_miIsDisabledFor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetBaseValueFor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatOffsetFromGear) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatFactorFromGear) ||
            ModCompatibility.HasExternalHarmonyPatch(_miRelevantGear);
        _hasExternalStatWorkerPatch = _hasExternalOuterStatPatch || _hasExternalInnerStatPatch;
        _hasExternalReqPostfix = ModCompatibility.HasExternalPostfix(_miGetValueReq) || ModCompatibility.HasExternalPostfix(_miGetValueThing);
        _hasExternalThingNonPostfixOrEarlyPatch =
            ModCompatibility.HasExternalPrefixOrTranspiler(_miGetValueThing) ||
            HasHighPriorityExternalPostfix(_miGetValueThing) ||
            HasHighPriorityExternalPostfix(_miGetValueReq);
        Patches reqInfo = _miGetValueReq != null ? Harmony.GetPatchInfo(_miGetValueReq) : null;
        _hasExternalReqNonPostfixPatch =
            _hasExternalThingNonPostfixOrEarlyPatch ||
            extHelperPatch ||
            (reqInfo != null && (ModCompatibility.HasPatchFromExternalOwner(reqInfo.Prefixes) ||
                                 ModCompatibility.HasPatchFromExternalOwner(reqInfo.Transpilers) ||
                                 ModCompatibility.HasPatchFromExternalOwner(reqInfo.InnerPrefixes))) ||
            HasUncacheableExternalStatPatch(_miGetValueUnfinalized) ||
            HasUncacheableExternalStatPatch(_miFinalizeValue) ||
            HasUncacheableExternalStatPatch(_miIsDisabledFor) ||
            HasUncacheableExternalStatPatch(_miGetBaseValueFor) ||
            HasUncacheableExternalStatPatch(_miStatOffsetFromGear) ||
            HasUncacheableExternalStatPatch(_miStatFactorFromGear) ||
            HasUncacheableExternalStatPatch(_miRelevantGear);
        _hasExternalThingCompStatPatch =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThingComp), nameof(ThingComp.GetStatOffset), new[] { typeof(StatDef) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThingComp), nameof(ThingComp.GetStatFactor), new[] { typeof(StatDef) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(CompAffectedByFacilities), nameof(ThingComp.GetStatOffset), new[] { typeof(StatDef) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(CompAffectedByFacilities), nameof(CompAffectedByFacilities.IsFacilityActive))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(CompUniqueWeapon), nameof(ThingComp.GetStatOffset), new[] { typeof(StatDef) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(CompUniqueWeapon), nameof(ThingComp.GetStatFactor), new[] { typeof(StatDef) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(CompFacility), nameof(CompFacility.CanBeActive))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(CompFacility), nameof(CompFacility.StatOffsets)));
        _hasExternalContentsBeautyPatch =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(StatPart_ContentsBeauty), nameof(StatPart.TransformValue), new[] { typeof(StatRequest), typeof(float).MakeByRefType() }));
        _hasExternalGetCapLevelPatch = _miGetCapLevel != null && ModCompatibility.HasExternalHarmonyPatch(_miGetCapLevel);
        _hasExternalInnerCapCalcPatch =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(PawnCapacityUtility), nameof(PawnCapacityUtility.CalculateCapacityLevel))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(PawnCapacityUtility), nameof(PawnCapacityUtility.CalculatePartEfficiency))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(BodyPartDef), nameof(BodyPartDef.GetMaxHealth)));
        _metadataInitialized = false;
        BumpGlobalEpoch();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NeedsContentsBeautyWorkerDefer(int statIdx, Thing t)
    {
        bool[] cb = _statHasContentsBeauty;
        return cb != null && (uint)statIdx < (uint)cb.Length && cb[statIdx] &&
               (_hasExternalContentsBeautyPatch || t is IBeautyContainer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasModdedStatCompOnWorker(Thing t)
    {
        if (_hasExternalThingCompStatPatch || FastThingCompPatches.HasExternalInitializeComps) return true;
        if (t is not ThingWithComps twc) return false;
        ThingDef def = t.def;
        if (def == null || !ReferenceEquals(t.GetType(), def.thingClass)) return true;
        short[] table = _defExpectedVanillaStatCompCount;
        int dIdx = def.index;
        if (table == null || (uint)dIdx >= (uint)table.Length) return true;
        int expCount = table[dIdx];
        if (expCount < 0) return true;
        List<ThingComp> rawComps = FieldAccess.ThingWithCompsList(twc);
        if (rawComps == null)
        {
            return expCount != 0;
        }
        if (rawComps.Count != expCount || FieldAccess.ThingCompListVersion(rawComps) != expCount)
        {
            return true;
        }
        return expCount > 0 && !ReferenceEquals(FieldAccess.ThingWithCompsByTypeLast(twc), rawComps[expCount - 1]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanWarmStatOnWorker(StatDef stat)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableStatCaching || stat == null || _hasExternalStatWorkerPatch) return false;
        if (!_metadataInitialized)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread || ParallelPreTickEngine.InParallelPhase || !ParallelPreTickEngine.IsMainThreadFast) return false;
            EnsureMetadataInitialized();
        }
        int idx = stat.index;
        bool[] uncacheable = _statUncacheable;
        bool[] ext = _statHasExternalPartOrWorker;
        bool[] notSafe = _statNotWorkerSafe;
        if (uncacheable == null || ext == null || notSafe == null ||
            (uint)idx >= (uint)uncacheable.Length ||
            (uint)idx >= (uint)ext.Length ||
            (uint)idx >= (uint)notSafe.Length ||
            uncacheable[idx] ||
            ext[idx] ||
            notSafe[idx])
        {
            return false;
        }
        if (ModCompatibility.MultiFloorSingleMapActive && _statPosKind != null && (uint)idx < (uint)_statPosKind.Length && _statPosKind[idx] != PosNone)
        {
            return false;
        }
        return true;
    }

    internal static byte GetStatPosKind(StatDef stat)
    {
        if (stat == null) return PosNone;
        EnsureMetadataInitialized();
        byte[] pk = _statPosKind;
        int idx = stat.index;
        return pk != null && (uint)idx < (uint)pk.Length ? pk[idx] : PosNone;
    }

    internal static bool IsStatMarkedWorkerUnsafe(StatDef stat)
    {
        if (stat == null) return true;
        EnsureMetadataInitialized();
        int idx = stat.index;
        bool[] notSafe = _statNotWorkerSafe;
        return notSafe == null || (uint)idx >= (uint)notSafe.Length || notSafe[idx];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void BumpEnvEpoch()
    {
        int next = Interlocked.Increment(ref _envEpoch);
        if ((ushort)next == 0) Interlocked.Increment(ref _envEpoch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void BumpRoomVersion(int roomId)
    {
        if (roomId >= 0)
        {
            Interlocked.Increment(ref RoomVersions[roomId & VersionMask]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetThingVersion(Thing t) =>
        t != null ? (int)((uint)Volatile.Read(ref ThingVersions[t.thingIDNumber & VersionMask]) + (uint)GlobalEpoch * 40503u) : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong DiagBuildThingKey(Thing thing, StatDef stat, bool applyPostProcess = true)
    {
        EnsureMetadataInitialized();
        return thing != null && stat != null ? BuildThingKey(thing, stat.index, applyPostProcess, 0UL) : 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanReadPawnCapacityOnWorker(Pawn p, PawnCapacityDef cap)
    {
        if (p?.health == null || cap == null) return false;
        if (p.health.Dead) return true;
        if (_hasExternalGetCapLevelPatch || _tryReadCachedCap == null) return false;
        if (_tryReadCachedCap(p.health.capacities, cap, out _)) return true;
        return !_hasExternalInnerCapCalcPatch &&
               cap.workerClass != null &&
               cap.workerClass.Assembly == typeof(Thing).Assembly &&
               !HasModdedHediffInstance(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanReadOrEvalThingStatOnWorker(Thing thing, StatDef stat, int cacheStaleAfterTicks, int ticksGame)
    {
        if (_hasExternalOuterStatPatch ||
            _hasExternalThingNonPostfixOrEarlyPatch ||
            !RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableStatCaching ||
            thing == null ||
            stat == null ||
            !_metadataInitialized)
        {
            return false;
        }
        Thing targetThing = thing;
        bool isMinifiedInherit = false;
        if (stat.minifiedThingInherits && targetThing is MinifiedThing mt && mt.InnerThing != null)
        {
            targetThing = mt.InnerThing;
            isMinifiedInherit = true;
        }
        if (targetThing.thingIDNumber < 0) return false;
        int statIdx = stat.index;
        bool[] uncacheable = _statUncacheable;
        if (uncacheable == null || (uint)statIdx >= (uint)uncacheable.Length || uncacheable[statIdx]) return false;
        if (ModCompatibility.MultiFloorSingleMapActive && _statPosKind != null && (uint)statIdx < (uint)_statPosKind.Length && _statPosKind[statIdx] != PosNone)
        {
            return false;
        }
        if (CanWarmStatOnWorker(stat) && !NeedsContentsBeautyWorkerDefer(statIdx, targetThing) && !HasModdedStatCompOnWorker(targetThing))
        {
            return true;
        }
        if (cacheStaleAfterTicks <= 0 && !stat.immutable) return false;
        ulong key = BuildThingKey(targetThing, statIdx, applyPostProcess: true, 0);
        if (isMinifiedInherit && _hasExternalReqPostfix)
        {
            key ^= 0x0000100000000000UL;
            if (key == 0UL) key = 1UL;
        }
        int maxAge = cacheStaleAfterTicks > 0 ? cacheStaleAfterTicks : 0;
        int l2Idx = HashSlot(key, L2Mask);
        return (TryReadL2(l2Idx, key, ticksGame, out _, out int exp, out int l2Ttl) && (stat.immutable || (ticksGame - (exp - l2Ttl)) <= maxAge)) ||
               (TryReadL2(l2Idx ^ 1, key, ticksGame, out _, out exp, out l2Ttl) && (stat.immutable || (ticksGame - (exp - l2Ttl)) <= maxAge));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsThingStatCachedInL2(Thing thing, StatDef stat, int ticksGame)
    {
        if (thing == null || stat == null) return false;
        if (!CanWarmStatOnWorker(stat)) return false;
        ulong key = BuildThingKey(thing, stat.index, applyPostProcess: true, 0);
        int l2Idx = HashSlot(key, L2Mask);
        return TryReadL2(l2Idx, key, ticksGame, out _, out _, out _) ||
               TryReadL2(l2Idx ^ 1, key, ticksGame, out _, out _, out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void BumpThingVersion(Thing t)
    {
        if (t != null)
        {
            int idx = t.thingIDNumber & VersionMask;
            Interlocked.Increment(ref ThingVersions[idx]);
        }
    }

    public static void InvalidateThingAndLinkedFacilities(Thing parent)
    {
        if (parent == null) return;
        BumpThingVersion(parent);
        if (parent is ThingWithComps twc)
        {
            List<ThingComp> comps = twc.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    ThingComp comp = comps[i];
                    if (comp is CompFacility fac)
                    {
                        List<Thing> linked = fac.LinkedBuildings;
                        if (linked != null)
                        {
                            for (int j = 0; j < linked.Count; j++)
                            {
                                BumpThingVersion(linked[j]);
                            }
                        }
                    }
                    else if (comp is CompAffectedByFacilities aff)
                    {
                        List<Thing> linked = aff.LinkedFacilitiesListForReading;
                        if (linked != null)
                        {
                            for (int j = 0; j < linked.Count; j++)
                            {
                                BumpThingVersion(linked[j]);
                            }
                        }
                    }
                }
            }
        }
    }

    public static void InvalidateHolderOwner(IThingHolder holder)
    {
        int depth = 0;
        while (holder != null && depth++ < 6)
        {
            if (holder is Pawn_InventoryTracker inv)
            {
                BumpThingVersion(inv.pawn);
                return;
            }
            if (holder is Pawn_CarryTracker carry)
            {
                BumpThingVersion(carry.pawn);
                return;
            }
            if (holder is Pawn_ApparelTracker app)
            {
                BumpThingVersion(app.pawn);
                return;
            }
            if (holder is Pawn_EquipmentTracker eq)
            {
                BumpThingVersion(eq.pawn);
                return;
            }
            if (holder is ThingComp tc)
            {
                InvalidateThingAndLinkedFacilities(tc.parent);
                holder = tc.parent?.ParentHolder;
                continue;
            }
            if (holder is Thing ownerThing)
            {
                InvalidateThingAndLinkedFacilities(ownerThing);
                holder = ownerThing.ParentHolder;
                continue;
            }
            holder = holder.ParentHolder;
        }
    }

    public static void ResetAll()
    {
        int next = Interlocked.Increment(ref _globalEpoch);
        if ((ushort)next == 0) Interlocked.Increment(ref _globalEpoch);
        BumpEnvEpoch();
        // Do NOT Array.Clear(L2): resetting Seq to 0 (even = valid) mid-write breaks SeqLock monotonicity; SeqCacheSlot.Epoch invalidates all L2 entries atomically!
        Array.Clear(ThingVersions, 0, ThingVersions.Length);
        Array.Clear(RoomVersions, 0, RoomVersions.Length);
        RefreshExternalPatchFlags();
    }

    public static void ResetAllCachesGlobal()
    {
        ResetAll();
        OverlayAndSpeedPatches.ResetAll();
        FastFrameRenderPatches.ResetAll();
        FastPawnTickPatches.ResetAll();
        FastModdedLookupsPatches.ResetAll();
        FastColonyThoughtCache.ResetAll();
        FastPathFinderPatches.ResetAll();
        FastWorkAndSearchPatches.ResetAll();
        MapSpatialCache.ResetAll();
        SpatialChunkIndex.ResetAll();
        FastMapAndWorldPatches.ResetAll();
        ParallelPreTickEngine.ResetAll();
        UI.ColonistBarGrouping.ResetAll();
        ModCompatibility.RefreshAllExternalPatchFlags();
    }

    public static void EnsureMetadataInitialized()
    {
        if (_metadataInitialized) return;
        lock (MetadataLock)
        {
            if (_metadataInitialized) return;
            WorkerThreadSafetyAuditor.EnsureReadOnlyVanillaTablesPrewarmed();
            Assembly vanillaAsm = typeof(StatWorker).Assembly;
            List<StatDef> allStats = DefDatabase<StatDef>.AllDefsListForReading;
            int maxIdx = 0;
            for (int i = 0; i < allStats.Count; i++)
            {
                if (allStats[i].index > maxIdx) maxIdx = allStats[i].index;
            }
            int len = maxIdx + 16;
            byte[] posKind = new byte[len];
            bool[] sunlightOnly = new bool[len];
            bool[] needsLock = new bool[len];
            bool[] uncacheable = new bool[len];
            bool[] externalPartOrWorker = new bool[len];
            bool[] notWorkerSafe = new bool[len];
            bool[] hasContentsBeauty = new bool[len];

            bool extSkillNeedPatch =
                ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SkillNeed), nameof(SkillNeed.ValueFor), new[] { typeof(Pawn) })) ||
                ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SkillNeed_BaseBonus), nameof(SkillNeed.ValueFor), new[] { typeof(Pawn) })) ||
                ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SkillNeed_Direct), nameof(SkillNeed.ValueFor), new[] { typeof(Pawn) }));

            for (int i = 0; i < allStats.Count; i++)
            {
                StatDef s = allStats[i];
                int idx = s.index;
                if (idx < 0 || idx >= len) continue;

                StatWorker worker = s.Worker;
                bool hasGlow = false;
                bool hasRoomOrOutdoors = false;
                bool hasFullCell = s == StatDefOf.DeteriorationRate;

                if (worker == null)
                {
                    uncacheable[idx] = true;
                    continue;
                }

                if ((s.skillNeedOffsets != null && s.skillNeedOffsets.Count > 0) ||
                    (s.skillNeedFactors != null && s.skillNeedFactors.Count > 0))
                {
                    if (extSkillNeedPatch)
                    {
                        notWorkerSafe[idx] = true;
                    }
                    else
                    {
                        if (s.skillNeedOffsets != null)
                        {
                            for (int sn = 0; sn < s.skillNeedOffsets.Count; sn++)
                            {
                                Type snt = s.skillNeedOffsets[sn]?.GetType();
                                if (snt != null && snt.Assembly != vanillaAsm) { notWorkerSafe[idx] = true; break; }
                            }
                        }
                        if (!notWorkerSafe[idx] && s.skillNeedFactors != null)
                        {
                            for (int sn = 0; sn < s.skillNeedFactors.Count; sn++)
                            {
                                Type snt = s.skillNeedFactors[sn]?.GetType();
                                if (snt != null && snt.Assembly != vanillaAsm) { notWorkerSafe[idx] = true; break; }
                            }
                        }
                    }
                }

                Type wt = worker.GetType();
                if (wt.Assembly != vanillaAsm)
                {
                    externalPartOrWorker[idx] = true;
                }
                else if (!WorkerThreadSafetyAuditor.IsStatTypeWorkerSafe(wt, out _))
                {
                    notWorkerSafe[idx] = true;
                }
                if (HasMutableStaticCollection(wt))
                {
                    needsLock[idx] = true;
                }
                if (worker is StatWorker_ContainmentStrength ||
                    worker is StatWorker_ColdContainmentBonus ||
                    worker is StatWorker_RoomReadingBonus ||
                    worker is StatWorker_Terror ||
                    worker is StatWorker_PossibleCompOffsets)
                {
                    hasFullCell = true;
                }
                if (worker is StatWorker_PossibleCompOffsets)
                {
                    notWorkerSafe[idx] = true;
                }

                if (s.parts != null)
                {
                    for (int p = 0; p < s.parts.Count; p++)
                    {
                        StatPart part = s.parts[p];
                        if (part == null) continue;
                        Type pt = part.GetType();
                        if (pt.Assembly != vanillaAsm)
                        {
                            externalPartOrWorker[idx] = true;
                        }
                        else if (part is StatPart_ContentsBeauty && pt == typeof(StatPart_ContentsBeauty))
                        {
                            // Vanilla StatPart_ContentsBeauty is a 2-instruction no-op unless req.Thing is IBeautyContainer;
                            // defer only IBeautyContainer things at runtime on workers so Beauty stays PosNone & worker-parallel for 99.9% of map things!
                            hasContentsBeauty[idx] = true;
                            if (_hasExternalContentsBeautyPatch)
                            {
                                notWorkerSafe[idx] = true;
                            }
                        }
                        else if (part is StatPart_OverseerStatOffset || part is StatPart_ContentsBeauty || (!notWorkerSafe[idx] && !WorkerThreadSafetyAuditor.IsStatTypeWorkerSafe(pt, out _)))
                        {
                            notWorkerSafe[idx] = true;
                        }
                        if (HasMutableStaticCollection(pt))
                        {
                            needsLock[idx] = true;
                        }

                        if (part is StatPart_Glow && pt == typeof(StatPart_Glow))
                        {
                            hasGlow = true;
                        }
                        else if ((part is StatPart_RoomStat && pt == typeof(StatPart_RoomStat)) ||
                                 (part is StatPart_Outdoors && pt == typeof(StatPart_Outdoors)))
                        {
                            hasRoomOrOutdoors = true;
                        }
                        else
                        {
                            string ptName = pt.Name;
                            if (part is StatPart_Glow || part is StatPart_RoomStat || part is StatPart_Outdoors ||
                                part is StatPart_Pollution || part is StatPart_NoxiousHaze || part is StatPart_ToxicFallout ||
                                part is StatPart_EnvironmentalEffects || part is StatPart_ArtificialBuildingsNearbyOffset ||
                                part is StatPart_NearHarbingerTree ||
                                ptName.Contains("Room", StringComparison.OrdinalIgnoreCase) ||
                                ptName.Contains("Glow", StringComparison.OrdinalIgnoreCase) ||
                                ptName.Contains("WorkTable", StringComparison.OrdinalIgnoreCase) ||
                                ptName.Contains("Fertility", StringComparison.OrdinalIgnoreCase) ||
                                ptName.Contains("Vacuum", StringComparison.OrdinalIgnoreCase) ||
                                ptName.Contains("Nearby", StringComparison.OrdinalIgnoreCase) ||
                                ptName.Contains("Bed", StringComparison.OrdinalIgnoreCase))
                            {
                                hasFullCell = true;
                            }
                        }
                    }
                }

                if (hasFullCell) posKind[idx] = PosFullCell;
                else if (hasRoomOrOutdoors) posKind[idx] = PosRoomGlowOutdoors;
                else if (hasGlow) posKind[idx] = PosGlowOnly;
            }

            // Scan ConditionalStatAffecters on all GeneDefs & PreceptDefs before transitive propagation!
            bool baseAffecterPatched = ModCompatibility.HasExternalHarmonyPatch(
                AccessTools.Method(typeof(ConditionalStatAffecter), nameof(ConditionalStatAffecter.Applies), new[] { typeof(StatRequest) }));
            bool extInSunlight = ModCompatibility.HasExternalHarmonyPatch(
                AccessTools.Method(typeof(SanguophageUtility), nameof(SanguophageUtility.InSunlight)));
            List<GeneDef> allGenes = DefDatabase<GeneDef>.AllDefsListForReading;
            for (int i = 0; i < allGenes.Count; i++)
            {
                List<ConditionalStatAffecter> affecters = allGenes[i]?.conditionalStatAffecters;
                if (affecters != null && affecters.Count > 0)
                {
                    ApplyConditionalStatAffecterMetadata(affecters, vanillaAsm, baseAffecterPatched, extInSunlight, len, posKind, sunlightOnly, needsLock, externalPartOrWorker, notWorkerSafe);
                }
            }
            List<PreceptDef> allPrecepts = DefDatabase<PreceptDef>.AllDefsListForReading;
            for (int i = 0; i < allPrecepts.Count; i++)
            {
                List<ConditionalStatAffecter> affecters = allPrecepts[i]?.conditionalStatAffecters;
                if (affecters != null && affecters.Count > 0)
                {
                    ApplyConditionalStatAffecterMetadata(affecters, vanillaAsm, baseAffecterPatched, extInSunlight, len, posKind, sunlightOnly, needsLock, externalPartOrWorker, notWorkerSafe);
                }
            }

            // Also collect HediffStage statOffsetEffectMultiplier / statFactorEffectMultiplier edges before fixed-point propagation!
            List<(int targetIdx, int multIdx)> hediffMultEdges = null;
            List<HediffDef> allHediffDefs = DefDatabase<HediffDef>.AllDefsListForReading;
            if (allHediffDefs != null)
            {
                for (int hi = 0; hi < allHediffDefs.Count; hi++)
                {
                    List<HediffStage> stages = allHediffDefs[hi]?.stages;
                    if (stages == null) continue;
                    for (int si = 0; si < stages.Count; si++)
                    {
                        HediffStage st = stages[si];
                        if (st == null) continue;
                        if (st.statOffsetEffectMultiplier != null && st.statOffsets != null && st.statOffsetEffectMultiplier.index >= 0 && st.statOffsetEffectMultiplier.index < len)
                        {
                            for (int k = 0; k < st.statOffsets.Count; k++)
                            {
                                StatDef dst = st.statOffsets[k]?.stat;
                                if (dst != null && dst.index >= 0 && dst.index < len)
                                {
                                    (hediffMultEdges ??= new List<(int, int)>()).Add((dst.index, st.statOffsetEffectMultiplier.index));
                                }
                            }
                        }
                        if (st.statFactorEffectMultiplier != null && st.statFactors != null && st.statFactorEffectMultiplier.index >= 0 && st.statFactorEffectMultiplier.index < len)
                        {
                            for (int k = 0; k < st.statFactors.Count; k++)
                            {
                                StatDef dst = st.statFactors[k]?.stat;
                                if (dst != null && dst.index >= 0 && dst.index < len)
                                {
                                    (hediffMultEdges ??= new List<(int, int)>()).Add((dst.index, st.statFactorEffectMultiplier.index));
                                }
                            }
                        }
                    }
                }
            }

            // Transitive fixed-point propagation across statFactors, postProcessStatFactors, and HediffStage multipliers:
            // If stat A depends on stat B (e.g., PlantWorkSpeed -> WorkSpeedGlobal with StatPart_OverseerStatOffset / StatPart_Glow),
            // A inherits B's worker-safety, external-part, lock, uncacheable, and position-sensitivity flags so workers never throw DeferToMainThreadSignal mid-warm!
            for (int pass = 0; pass < 8; pass++)
            {
                bool changed = false;
                if (hediffMultEdges != null)
                {
                    for (int e = 0; e < hediffMultEdges.Count; e++)
                    {
                        var (tIdx, mIdx) = hediffMultEdges[e];
                        if (PropagateStatDependency(tIdx, mIdx, posKind, sunlightOnly, notWorkerSafe, externalPartOrWorker, needsLock, uncacheable, hasContentsBeauty))
                        {
                            changed = true;
                        }
                    }
                }
                for (int i = 0; i < allStats.Count; i++)
                {
                    StatDef s = allStats[i];
                    int idx = s.index;
                    if (idx < 0 || idx >= len) continue;

                    List<StatDef> factors = s.statFactors;
                    if (factors != null)
                    {
                        for (int f = 0; f < factors.Count; f++)
                        {
                            StatDef dep = factors[f];
                            if (dep == null) continue;
                            int depIdx = dep.index;
                            if (depIdx < 0 || depIdx >= len) continue;
                            if (PropagateStatDependency(idx, depIdx, posKind, sunlightOnly, notWorkerSafe, externalPartOrWorker, needsLock, uncacheable, hasContentsBeauty))
                            {
                                changed = true;
                            }
                        }
                    }

                    List<StatDef> postFactors = s.postProcessStatFactors;
                    if (postFactors != null)
                    {
                        for (int f = 0; f < postFactors.Count; f++)
                        {
                            StatDef dep = postFactors[f];
                            if (dep == null) continue;
                            int depIdx = dep.index;
                            if (depIdx < 0 || depIdx >= len) continue;
                            if (PropagateStatDependency(idx, depIdx, posKind, sunlightOnly, notWorkerSafe, externalPartOrWorker, needsLock, uncacheable, hasContentsBeauty))
                            {
                                changed = true;
                            }
                        }
                    }
                }
                if (!changed) break;
            }

            // Precompute expected vanilla ThingComp count per ThingDef (-1 if any comp overrides modded GetStatOffset/GetStatFactor)
            // so worker threads validate rawComps.Count & _version in O(1) without touching twc.AllComps or t.def.comps!
            List<ThingDef> allThingDefs = DefDatabase<ThingDef>.AllDefsListForReading;
            int maxTdIdx = 0;
            bool anyModdedFacilitySubclass = false;
            for (int i = 0; i < allThingDefs.Count; i++)
            {
                ThingDef tdScan = allThingDefs[i];
                if (tdScan == null) continue;
                if (tdScan.index > maxTdIdx) maxTdIdx = tdScan.index;
                if (!anyModdedFacilitySubclass && tdScan.comps != null)
                {
                    for (int c = 0; c < tdScan.comps.Count; c++)
                    {
                        Type fc = tdScan.comps[c]?.compClass;
                        if (fc != null && fc.Assembly != vanillaAsm && typeof(CompFacility).IsAssignableFrom(fc))
                        {
                            anyModdedFacilitySubclass = true;
                            break;
                        }
                    }
                }
            }
            short[] expectedStatCompCount = new short[maxTdIdx + 16];
            Array.Fill(expectedStatCompCount, (short)-1);
            for (int i = 0; i < allThingDefs.Count; i++)
            {
                ThingDef td = allThingDefs[i];
                if (td == null || td.index < 0 || td.index >= expectedStatCompCount.Length) continue;
                int compCount = td.comps?.Count ?? 0;
                bool hasModdedStatComp = compCount > short.MaxValue;
                if (!hasModdedStatComp && td.comps != null)
                {
                    for (int c = 0; c < compCount; c++)
                    {
                        Type cc = td.comps[c]?.compClass;
                        if (cc == null) continue;
                        if (anyModdedFacilitySubclass && typeof(CompAffectedByFacilities).IsAssignableFrom(cc))
                        {
                            hasModdedStatComp = true;
                            break;
                        }
                        if (cc.Assembly == vanillaAsm) continue;
                        MethodInfo mOff = cc.GetMethod(nameof(ThingComp.GetStatOffset), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(StatDef) }, null);
                        MethodInfo mFac = cc.GetMethod(nameof(ThingComp.GetStatFactor), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(StatDef) }, null);
                        if ((mOff != null && mOff.DeclaringType != typeof(ThingComp)) ||
                            (mFac != null && mFac.DeclaringType != typeof(ThingComp)))
                        {
                            hasModdedStatComp = true;
                            break;
                        }
                    }
                }
                expectedStatCompCount[td.index] = hasModdedStatComp ? (short)-1 : (short)compCount;
            }
            _defExpectedVanillaStatCompCount = expectedStatCompCount;

            bool anyExtPartOrWorker = false;
            for (int i = 0; i < len; i++)
            {
                if (externalPartOrWorker[i])
                {
                    anyExtPartOrWorker = true;
                    break;
                }
            }
            _hasAnyExternalStatPartOrWorker = anyExtPartOrWorker;

            _statPosKind = posKind;
            _statPosSunlightOnly = sunlightOnly;
            _statNeedsWorkerLock = needsLock;
            _statUncacheable = uncacheable;
            _statHasExternalPartOrWorker = externalPartOrWorker;
            _statNotWorkerSafe = notWorkerSafe;
            _statHasContentsBeauty = hasContentsBeauty;
            _metadataInitialized = true;
        }
    }

    private static bool PropagateStatDependency(
        int idx,
        int depIdx,
        byte[] posKind,
        bool[] sunlightOnly,
        bool[] notWorkerSafe,
        bool[] externalPartOrWorker,
        bool[] needsLock,
        bool[] uncacheable,
        bool[] hasContentsBeauty)
    {
        bool changed = false;
        if (notWorkerSafe[depIdx] && !notWorkerSafe[idx]) { notWorkerSafe[idx] = true; changed = true; }
        if (externalPartOrWorker[depIdx] && !externalPartOrWorker[idx]) { externalPartOrWorker[idx] = true; changed = true; }
        if (needsLock[depIdx] && !needsLock[idx]) { needsLock[idx] = true; changed = true; }
        if (uncacheable[depIdx] && !uncacheable[idx]) { uncacheable[idx] = true; changed = true; }
        if (hasContentsBeauty[depIdx] && !hasContentsBeauty[idx]) { hasContentsBeauty[idx] = true; changed = true; }

        byte depPk = posKind[depIdx];
        if (depPk != PosNone)
        {
            byte curPk = posKind[idx];
            if (curPk == PosNone)
            {
                posKind[idx] = depPk;
                sunlightOnly[idx] = (depPk == PosRoomGlowOutdoors && sunlightOnly[depIdx]);
                changed = true;
            }
            else if (depPk > curPk)
            {
                posKind[idx] = depPk;
                if (sunlightOnly[idx]) sunlightOnly[idx] = false;
                changed = true;
            }
            else if (sunlightOnly[idx] && !(depPk == PosRoomGlowOutdoors && sunlightOnly[depIdx]))
            {
                sunlightOnly[idx] = false;
                changed = true;
            }
        }
        return changed;
    }

    private static void ApplyConditionalStatAffecterMetadata(
        List<ConditionalStatAffecter> affecters,
        Assembly vanillaAsm,
        bool baseAffecterPatched,
        bool extInSunlight,
        int len,
        byte[] posKind,
        bool[] sunlightOnly,
        bool[] needsLock,
        bool[] externalPartOrWorker,
        bool[] notWorkerSafe)
    {
        for (int a = 0; a < affecters.Count; a++)
        {
            ConditionalStatAffecter affecter = affecters[a];
            if (affecter == null) continue;
            Type at = affecter.GetType();
            bool isModded = at.Assembly != vanillaAsm;
            bool extApplies = baseAffecterPatched;
            for (Type cur = at; !extApplies && cur != null && cur != typeof(ConditionalStatAffecter); cur = cur.BaseType)
            {
                MethodInfo miApplies = cur.GetMethod(
                    nameof(ConditionalStatAffecter.Applies),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(StatRequest) },
                    null);
                if (miApplies != null && ModCompatibility.HasExternalHarmonyPatch(miApplies))
                {
                    extApplies = true;
                }
            }
            bool hasMutStatic = HasMutableStaticCollection(at);

            byte reqPos = PosNone;
            bool markExt = isModded || extApplies;
            bool markUnsafe = markExt;
            bool isSunlightOnly = false;

            if (at == typeof(ConditionalStatAffecter_InSunlight))
            {
                if (extInSunlight)
                {
                    markExt = true;
                    markUnsafe = true;
                    reqPos = PosFullCell;
                }
                else
                {
                    reqPos = PosRoomGlowOutdoors;
                    isSunlightOnly = !markExt;
                }
            }
            else if (at == typeof(ConditionalStatAffecter_InSpace) ||
                     at == typeof(ConditionalStatAffecter_NotInSpace) ||
                     at == typeof(ConditionalStatAffecter_Clothed) ||
                     at == typeof(ConditionalStatAffecter_Unclothed) ||
                     at == typeof(ConditionalStatAffecter_Child))
            {
                reqPos = PosNone;
            }
            else
            {
                reqPos = PosFullCell;
                markUnsafe = true;
            }

            if (markExt && reqPos < PosFullCell)
            {
                reqPos = PosFullCell;
                isSunlightOnly = false;
            }

            ApplyAffecterStatList(affecter.statOffsets, len, reqPos, isSunlightOnly, hasMutStatic, markExt, markUnsafe, posKind, sunlightOnly, needsLock, externalPartOrWorker, notWorkerSafe);
            ApplyAffecterStatList(affecter.statFactors, len, reqPos, isSunlightOnly, hasMutStatic, markExt, markUnsafe, posKind, sunlightOnly, needsLock, externalPartOrWorker, notWorkerSafe);
        }
    }

    private static void ApplyAffecterStatList(
        List<StatModifier> mods,
        int len,
        byte reqPos,
        bool isSunlightOnly,
        bool markLock,
        bool markExt,
        bool markUnsafe,
        byte[] posKind,
        bool[] sunlightOnly,
        bool[] needsLock,
        bool[] externalPartOrWorker,
        bool[] notWorkerSafe)
    {
        if (mods == null) return;
        for (int m = 0; m < mods.Count; m++)
        {
            StatDef sd = mods[m]?.stat;
            if (sd == null) continue;
            int idx = sd.index;
            if (idx < 0 || idx >= len) continue;
            if (isSunlightOnly)
            {
                if (posKind[idx] == PosNone)
                {
                    posKind[idx] = PosRoomGlowOutdoors;
                    sunlightOnly[idx] = true;
                }
                else if (posKind[idx] == PosGlowOnly)
                {
                    posKind[idx] = PosRoomGlowOutdoors;
                    sunlightOnly[idx] = false;
                }
            }
            else if (reqPos != PosNone)
            {
                if (reqPos > posKind[idx]) posKind[idx] = reqPos;
                sunlightOnly[idx] = false;
            }
            if (markLock) needsLock[idx] = true;
            if (markExt) externalPartOrWorker[idx] = true;
            if (markUnsafe) notWorkerSafe[idx] = true;
        }
    }

    internal static bool HasMutableStaticCollection(Type type)
    {
        while (type != null && type != typeof(object))
        {
            FieldInfo[] fields = type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo f = fields[i];
                if (f.IsLiteral) continue;
                if (f.GetCustomAttribute<ThreadStaticAttribute>() != null) continue;
                Type ft = f.FieldType;
                if (typeof(ICollection).IsAssignableFrom(ft) ||
                    (ft.IsGenericType && (ft.GetGenericTypeDefinition() == typeof(HashSet<>) ||
                                          ft.GetGenericTypeDefinition() == typeof(List<>) ||
                                          ft.GetGenericTypeDefinition() == typeof(Dictionary<,>))))
                {
                    if (f.IsInitOnly && ft.IsGenericType && typeof(Def).IsAssignableFrom(ft.GetGenericArguments()[0]))
                    {
                        continue;
                    }
                    if (type == typeof(ThoughtWorker_Precept_ResettledRecently) && f.IsInitOnly && f.Name == "Levels")
                    {
                        continue;
                    }
                    return true;
                }
            }
            type = type.BaseType;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BuildThingKey(Thing thing, int statIndex, bool applyPostProcess, ulong pawnAux)
    {
        uint tid = (uint)thing.thingIDNumber;
        ushort curGlobalEpoch = GlobalEpoch;
        ushort curEnvEpoch = EnvEpoch;
        ushort ver = (ushort)((uint)Volatile.Read(ref ThingVersions[tid & VersionMask]) + curGlobalEpoch * 40503u);

        ulong locHash = 0UL;
        byte[] posKinds = _statPosKind;
        if (posKinds != null && (uint)statIndex < (uint)posKinds.Length)
        {
            byte pk = posKinds[statIndex];
            Thing locThing = pk == PosNone ? null : (thing.Spawned ? thing : (pk >= PosRoomGlowOutdoors ? thing.SpawnedParentOrMe : null));
            if (locThing != null && locThing.Spawned)
            {
                Map map = locThing.Map;
                IntVec3 pos = locThing.Position;
                if (map != null && (uint)pos.x < (uint)map.Size.x && (uint)pos.z < (uint)map.Size.z)
                {
                    if (pk == PosGlowOnly)
                    {
                        uint glowBits = BitConverter.SingleToUInt32Bits(map.glowGrid.GroundGlowAt(pos));
                        locHash = 0x100000000UL | glowBits;
                    }
                    else if (pk == PosRoomGlowOutdoors)
                    {
                        bool[] sunOnly = _statPosSunlightOnly;
                        if (sunOnly != null && (uint)statIndex < (uint)sunOnly.Length && sunOnly[statIndex])
                        {
                            bool inSun = ModsConfig.BiotechActive && !map.roofGrid.Roofed(pos) && map.skyManager != null && map.skyManager.CurSkyGlow > 0.1f;
                            locHash = inSun ? 0x280000002UL : 0x280000001UL;
                        }
                        else
                        {
                            int roomId = map.regionGrid.GetValidRegionAt_NoRebuild(pos)?.Room?.ID ?? -1;
                            ushort roomVer = roomId >= 0
                                ? (ushort)((uint)Volatile.Read(ref RoomVersions[roomId & VersionMask]) + curEnvEpoch * 40503u)
                                : curEnvEpoch;
                            uint glowBits = BitConverter.SingleToUInt32Bits(map.glowGrid.GroundGlowAt(pos));
                            bool roofed = map.roofGrid.Roofed(pos);
                            uint roofSunBits = (roofed ? 1u : 0u) | ((!roofed && map.skyManager != null && map.skyManager.CurSkyGlow > 0.1f) ? 2u : 0u);
                            locHash = 0x200000000UL | (((ulong)(uint)(roomId & 0x7FFFF) << 34) ^ ((ulong)roomVer << 48) ^ ((ulong)roofSunBits << 32) ^ glowBits);
                        }
                    }
                    else
                    {
                        int roomId = map.regionGrid.GetValidRegionAt_NoRebuild(pos)?.Room?.ID ?? -1;
                        ushort roomVer = roomId >= 0
                            ? (ushort)((uint)Volatile.Read(ref RoomVersions[roomId & VersionMask]) + curEnvEpoch * 40503u)
                            : curEnvEpoch;
                        uint glowBits = BitConverter.SingleToUInt32Bits(map.glowGrid.GroundGlowAt(pos));
                        bool roofed = map.roofGrid.Roofed(pos);
                        uint inBedBit = (thing is Pawn pBed && pBed.InBed()) ? 4u : 0u;
                        uint roofSunBits = (roofed ? 1u : 0u) | ((!roofed && map.skyManager != null && map.skyManager.CurSkyGlow > 0.1f) ? 2u : 0u) | inBedBit;
                        locHash = (0x40000000UL | ((uint)((pos.x & 0x1FF) | ((pos.z & 0x1FF) << 9) | ((map.Index & 0xFF) << 18)) | (roofSunBits << 26))) ^
                                  ((ulong)roomVer << 32) ^
                                  ((ulong)glowBits << 16);
                    }
                }
            }
        }

        ulong k = tid;
        k ^= ((ulong)(ushort)statIndex) << 32;
        k ^= ((ulong)ver) << 48;
        if (applyPostProcess) k ^= 0x0000800000000000UL;
        if (locHash != 0UL) k ^= (locHash * 0x9E3779B97F4A7C15UL);
        if (pawnAux != 0UL) k ^= (pawnAux * 0xBF58476D1CE4E5B9UL);
        k &= 0x7FFFFFFFFFFFFFFFUL;
        return k == 0UL ? 1UL : k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong BuildAbstractKey(Def def, Def stuffDef, int statIndex, bool applyPostProcess, ulong pawnAux)
    {
        ulong defId = ((ulong)def.index)
                    | ((ulong)def.shortHash << 16)
                    | ((ulong)(uint)RuntimeHelpers.GetHashCode(def) << 32)
                    ^ ((ulong)(uint)def.GetType().MetadataToken * 0x9E3779B97F4A7C15UL);
        ulong stuffId = stuffDef != null
            ? (((ulong)stuffDef.index)
               | ((ulong)stuffDef.shortHash << 16)
               | ((ulong)(uint)RuntimeHelpers.GetHashCode(stuffDef) << 32)
               ^ ((ulong)(uint)stuffDef.GetType().MetadataToken * 0xBF58476D1CE4E5B9UL))
            : 0UL;
        ulong k = (defId * 0x9E3779B97F4A7C15UL) ^ (stuffId * 0x94D049BB133111EBUL);
        k ^= ((ulong)(ushort)statIndex) << 32;
        k ^= ((ulong)GlobalEpoch) << 48;
        if (applyPostProcess) k ^= 0x0000400000000000UL;
        if (pawnAux != 0UL) k ^= (pawnAux * 0xD6E8FEB86659FD93UL);
        k |= 0x8000000000000000UL;
        return k == 0x8000000000000000UL ? 0x8000000000000001UL : k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashSlot(ulong key, int mask)
    {
        ulong h = key * 0x9E3779B97F4A7C15UL;
        h ^= h >> 33;
        return (int)(h & (uint)mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadL2(int slotIdx, ulong key, int ticksGame, out float val, out int expireTick, out int ttl)
    {
        ref SeqCacheSlot slot = ref L2[slotIdx];
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) != 0u)
        {
            val = 0f;
            expireTick = 0;
            ttl = 0;
            return false;
        }
        ulong k = slot.Key;
        int exp = slot.ExpireTick;
        int slotTtl = slot.Ttl;
        ushort slotEpoch = slot.Epoch;
        float v = slot.Value;
        if (!System.Runtime.Intrinsics.X86.X86Base.IsSupported)
        {
            Thread.MemoryBarrier();
        }
        uint seq2 = Volatile.Read(ref slot.Seq);
        if (seq1 == seq2 && slotEpoch == GlobalEpoch && k == key && slotTtl > 0 && FieldAccess.IsTickValid(ticksGame, exp, slotTtl))
        {
            val = v;
            expireTick = exp;
            ttl = slotTtl;
            return true;
        }
        val = 0f;
        expireTick = 0;
        ttl = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteL2(int slotIdx, ulong key, float val, int expireTick, int ttl)
    {
        ref SeqCacheSlot slot = ref L2[slotIdx];
        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) != 0u) return;
        if (Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) != cur) return;

        slot.Key = key;
        slot.Value = val;
        slot.ExpireTick = expireTick;
        slot.Ttl = ttl;
        slot.Epoch = GlobalEpoch;
        Volatile.Write(ref slot.Seq, cur + 2u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreComputedStat(in PendingStatMiss miss, float computed)
    {
        if (miss.Epoch != GlobalEpoch) return;
        int expire = miss.TicksGame + miss.Ttl;
        LocalCacheSlot[] l1 = _tL1 ??= new LocalCacheSlot[L1Size];
        ref LocalCacheSlot local = ref l1[miss.L1Idx];
        local.Epoch = miss.Epoch;
        local.Key = miss.Key;
        local.Value = computed;
        local.ExpireTick = expire;
        local.Ttl = miss.Ttl;

        ref SeqCacheSlot pSlot = ref L2[miss.L2Idx];
        int targetSlot = (pSlot.Epoch != miss.Epoch || pSlot.Key == miss.Key || !FieldAccess.IsTickValid(miss.TicksGame, pSlot.ExpireTick, pSlot.Ttl)) ? miss.L2Idx : (miss.L2Idx ^ 1);
        WriteL2(targetSlot, miss.Key, computed, expire, miss.Ttl);
    }

    public static void Install(Harmony harmony)
    {
        _miGetValueThing = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(Thing), typeof(bool), typeof(int) });
        _miGetValueThingPawn = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(Thing), typeof(Pawn), typeof(bool) });
        _miGetValueReq = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(StatRequest), typeof(bool) });
        _miGetValueAbstract = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValueAbstract), new[] { typeof(BuildableDef), typeof(ThingDef) });
        _miGetValueAbstractAbility = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValueAbstract), new[] { typeof(AbilityDef), typeof(Pawn) });
        _miGetValueUnfinalized = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValueUnfinalized), new[] { typeof(StatRequest), typeof(bool) });
        _miFinalizeValue = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.FinalizeValue), new[] { typeof(StatRequest), typeof(float).MakeByRefType(), typeof(bool) });
        _miIsDisabledFor = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.IsDisabledFor), new[] { typeof(Thing) });
        _miGetBaseValueFor = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetBaseValueFor), new[] { typeof(StatRequest) });
        _miStatOffsetFromGear = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.StatOffsetFromGear), new[] { typeof(Thing), typeof(StatDef) });
        _miStatFactorFromGear = AccessTools.Method(typeof(StatWorker), "StatFactorFromGear", new[] { typeof(Thing), typeof(StatDef) });
        _miRelevantGear = AccessTools.Method(typeof(StatWorker), "RelevantGear", new[] { typeof(Pawn), typeof(StatDef) });
        _miStatExtGetValueThing = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue), new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) });
        _miStatExtGetValueThingPawn = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValueForPawn), new[] { typeof(Thing), typeof(StatDef), typeof(Pawn), typeof(bool) });
        _miStatExtGetValueAbstract = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValueAbstract), new[] { typeof(BuildableDef), typeof(StatDef), typeof(ThingDef) });
        _miStatExtGetValueAbstractAbility = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValueAbstract), new[] { typeof(AbilityDef), typeof(StatDef), typeof(Pawn) });

        harmony.Patch(
            _miGetValueThing,
            prefix: new HarmonyMethod(typeof(FastStatCache), nameof(GetValueThingPrefix)) { priority = Priority.Last - 100 },
            postfix: new HarmonyMethod(typeof(FastStatCache), nameof(GetValueThingPostfix)) { priority = Priority.First + 100 },
            finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(GetValueThingFinalizer)));

        harmony.Patch(
            _miGetValueReq,
            prefix: new HarmonyMethod(typeof(FastStatCache), nameof(GetValueReqPrefix)) { priority = Priority.Last - 100 },
            postfix: new HarmonyMethod(typeof(FastStatCache), nameof(GetValueReqPostfix)) { priority = Priority.First + 100 },
            finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(GetValueReqFinalizer)));

        // Exact state-change & game-lifecycle invalidation hooks
        TryPatchInvalidation(harmony, typeof(HediffSet), nameof(HediffSet.DirtyCache), nameof(OnHediffDirty));
        MethodInfo capDirty = AccessTools.Method(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.Notify_CapacityLevelsDirty));
        if (capDirty != null)
        {
            harmony.Patch(capDirty,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(PawnCapacitiesLockPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnCapacitiesDirty)),
                finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(PawnCapacitiesLockFinalizer)));
        }
        MethodInfo capClear = AccessTools.Method(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.Clear));
        if (capClear != null)
        {
            harmony.Patch(capClear,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(PawnCapacitiesLockPrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(PawnCapacitiesLockFinalizer)));
        }
        TryPatchInvalidation(harmony, typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelChanged), nameof(OnApparelChanged));
        TryPatchInvalidation(harmony, typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded), nameof(OnEquipmentChanged));
        TryPatchInvalidation(harmony, typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved), nameof(OnEquipmentChanged));
        TryPatchInvalidation(harmony, typeof(Pawn_GeneTracker), "Notify_GenesChanged", nameof(OnGenesChanged));
        TryPatchInvalidation(harmony, typeof(TraitSet), nameof(TraitSet.GainTrait), nameof(OnTraitsChanged));
        TryPatchInvalidation(harmony, typeof(TraitSet), nameof(TraitSet.RemoveTrait), nameof(OnTraitsChanged));
        TryPatchInvalidation(harmony, typeof(InspirationHandler), nameof(InspirationHandler.TryStartInspiration), nameof(OnInspirationChanged));
        MethodInfo endInsp = AccessTools.Method(typeof(InspirationHandler), nameof(InspirationHandler.EndInspiration), new[] { typeof(Inspiration) });
        if (endInsp != null) harmony.Patch(endInsp, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnInspirationChanged)));

        TryPatchInvalidation(harmony, typeof(CompAffectedByFacilities), nameof(CompAffectedByFacilities.Notify_NewLink), nameof(OnCompParentStateChanged));
        TryPatchInvalidation(harmony, typeof(CompAffectedByFacilities), nameof(CompAffectedByFacilities.Notify_LinkRemoved), nameof(OnCompParentStateChanged));
        TryPatchInvalidation(harmony, typeof(CompAffectedByFacilities), nameof(CompAffectedByFacilities.Notify_FacilityDespawned), nameof(OnCompParentStateChanged));
        TryPatchInvalidation(harmony, typeof(CompPowerTrader), nameof(CompPowerTrader.ResetPowerVars), nameof(OnCompParentStateChanged));
        TryPatchInvalidation(harmony, typeof(CompFlickable), nameof(CompFlickable.DoFlick), nameof(OnCompParentStateChanged));

        MethodInfo statClearForThing = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.ClearCacheForThing));
        if (statClearForThing != null)
        {
            harmony.Patch(statClearForThing,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(StatWorkerCacheLockPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnStatClearForThing)),
                finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(StatWorkerCacheLockFinalizer)));
        }
        MethodInfo statTryClear = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.TryClearCache));
        if (statTryClear != null)
        {
            harmony.Patch(statTryClear,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(StatWorkerCacheLockPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnStatTryClearAll)),
                finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(StatWorkerCacheLockFinalizer)));
        }
        MethodInfo statDeleteCache = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.DeleteStatCache));
        if (statDeleteCache != null)
        {
            harmony.Patch(statDeleteCache,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(StatWorkerCacheLockPrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(StatWorkerCacheLockFinalizer)));
        }

        MethodInfo setPowerOn = AccessTools.PropertySetter(typeof(CompPowerTrader), nameof(CompPowerTrader.PowerOn));
        if (setPowerOn != null)
        {
            harmony.Patch(setPowerOn,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(PowerOnPrefix)),
                postfix: new HarmonyMethod(typeof(FastStatCache), nameof(PowerOnPostfix)));
        }

        // Inventory, carry tracker & building container (CompRelicContainer / CompThingContainer) invalidation
        MethodInfo notifyAdded = AccessTools.Method(typeof(ThingOwner), "NotifyAdded", new[] { typeof(Thing) });
        if (notifyAdded != null) harmony.Patch(notifyAdded, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnThingOwnerItemChanged)));
        MethodInfo notifyMerged = AccessTools.Method(typeof(ThingOwner), "NotifyAddedAndMergedWith", new[] { typeof(Thing), typeof(int) });
        if (notifyMerged != null) harmony.Patch(notifyMerged, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnThingOwnerItemChanged)));
        MethodInfo notifyRemoved = AccessTools.Method(typeof(ThingOwner), "NotifyRemoved", new[] { typeof(Thing) });
        if (notifyRemoved != null) harmony.Patch(notifyRemoved, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnThingOwnerItemChanged)));

        MethodInfo splitOff = AccessTools.Method(typeof(Thing), nameof(Thing.SplitOff), new[] { typeof(int) });
        if (splitOff != null) harmony.Patch(splitOff, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnThingSplitOff)));

        MethodInfo setHitPoints = AccessTools.PropertySetter(typeof(Thing), nameof(Thing.HitPoints));
        if (setHitPoints != null)
        {
            harmony.Patch(setHitPoints,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(HitPointsPrefix)),
                postfix: new HarmonyMethod(typeof(FastStatCache), nameof(HitPointsPostfix)));
        }

        // Room cleanliness / containment / terrain / roof / shape invalidation
        TryPatchInvalidation(harmony, typeof(Room), nameof(Room.Notify_ContainedThingSpawnedOrDespawned), nameof(OnRoomChanged));
        TryPatchInvalidation(harmony, typeof(Room), nameof(Room.Notify_TerrainChanged), nameof(OnRoomChanged));
        TryPatchInvalidation(harmony, typeof(Room), nameof(Room.Notify_RoofChanged), nameof(OnRoomChanged));
        TryPatchInvalidation(harmony, typeof(Room), nameof(Room.Notify_BedTypeChanged), nameof(OnRoomChanged));
        TryPatchInvalidation(harmony, typeof(Room), nameof(Room.Notify_RoomShapeChanged), nameof(OnRoomChanged));

        MethodInfo setPolluted = AccessTools.Method(typeof(PollutionGrid), nameof(PollutionGrid.SetPolluted));
        if (setPolluted != null) harmony.Patch(setPolluted, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnRoofChanged)));

        TryPatchInvalidation(harmony, typeof(Game), nameof(Game.ClearCaches), nameof(OnClearCaches));
        TryPatchInvalidation(harmony, typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld), nameof(OnClearCaches));
        MethodInfo setRoof = AccessTools.Method(typeof(RoofGrid), nameof(RoofGrid.SetRoof));
        if (setRoof != null) harmony.Patch(setRoof, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnRoofChanged)));

        MethodInfo skillLearn = AccessTools.Method(typeof(SkillRecord), nameof(SkillRecord.Learn));
        if (skillLearn != null)
        {
            harmony.Patch(skillLearn,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(SkillLearnPrefix)),
                postfix: new HarmonyMethod(typeof(FastStatCache), nameof(SkillLearnPostfix)));
        }
        MethodInfo skillSetLevel = AccessTools.PropertySetter(typeof(SkillRecord), nameof(SkillRecord.Level));
        if (skillSetLevel != null) harmony.Patch(skillSetLevel, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnSkillLevelMutated)));
        TryPatchInvalidation(harmony, typeof(SkillRecord), nameof(SkillRecord.EnsureMinLevelWithMargin), nameof(OnSkillLevelMutated));
        TryPatchInvalidation(harmony, typeof(Gene), nameof(Gene.OverrideBy), nameof(OnGeneOverridden));
        TryPatchInvalidation(harmony, typeof(CompQuality), nameof(CompQuality.SetQuality), nameof(OnCompQualityOrBiocodeChanged));
        TryPatchInvalidation(harmony, typeof(CompBiocodable), nameof(CompBiocodable.CodeFor), nameof(OnCompQualityOrBiocodeChanged));
        TryPatchInvalidation(harmony, typeof(CompBiocodable), nameof(CompBiocodable.UnCode), nameof(OnCompQualityOrBiocodeChanged));
        TryPatchInvalidation(harmony, typeof(GameConditionManager), nameof(GameConditionManager.RegisterCondition), nameof(OnRoofChanged));
        TryPatchInvalidation(harmony, typeof(GameCondition), nameof(GameCondition.End), nameof(OnRoofChanged));

        // Map-lifecycle & Odyssey Gravship transit invalidation (ConditionalStatAffecter_InSpace / NotInSpace, MapHeld, IThingHolder caskets/pods/shuttles, etc.)
        MethodInfo thingPreSwap = AccessTools.Method(typeof(Thing), "PreSwapMap");
        if (thingPreSwap != null) harmony.Patch(thingPreSwap, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnThingPreSwapMap)));

        MethodInfo thingPostSwap = AccessTools.Method(typeof(Thing), "PostSwapMap");
        if (thingPostSwap != null) harmony.Patch(thingPostSwap, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnThingPostSwapMap)));

        MethodInfo pawnSpawn = AccessTools.Method(typeof(Pawn), nameof(Pawn.SpawnSetup), new[] { typeof(Map), typeof(bool) });
        if (pawnSpawn != null) harmony.Patch(pawnSpawn, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnPawnSpawnSetup)));

        MethodInfo pawnDespawn = AccessTools.Method(typeof(Pawn), nameof(Pawn.DeSpawn), new[] { typeof(DestroyMode) });
        if (pawnDespawn != null) harmony.Patch(pawnDespawn, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnPawnDeSpawn)));

        MethodInfo twcSpawn = AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.SpawnSetup), new[] { typeof(Map), typeof(bool) });
        if (twcSpawn != null) harmony.Patch(twcSpawn, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnThingWithCompsSpawnSetup)));

        MethodInfo twcDespawn = AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.DeSpawn), new[] { typeof(DestroyMode) });
        if (twcDespawn != null) harmony.Patch(twcDespawn, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnThingWithCompsDeSpawn)));

        MethodInfo plainThingSpawn = AccessTools.Method(typeof(Thing), nameof(Thing.SpawnSetup), new[] { typeof(Map), typeof(bool) });
        if (plainThingSpawn != null) harmony.Patch(plainThingSpawn, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnPlainThingSpawnSetup)));

        MethodInfo plainThingDespawn = AccessTools.Method(typeof(Thing), nameof(Thing.DeSpawn), new[] { typeof(DestroyMode) });
        if (plainThingDespawn != null) harmony.Patch(plainThingDespawn, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnPlainThingDeSpawn)));

        Type gravPlacementType = AccessTools.TypeByName("RimWorld.GravshipPlacementUtility");
        MethodInfo gravPostSwap = gravPlacementType != null ? AccessTools.Method(gravPlacementType, "PostSwapMap") : null;
        if (gravPostSwap != null) harmony.Patch(gravPostSwap, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnGravshipPlacementPostSwapMap)));

        Type gravUtilType = AccessTools.TypeByName("RimWorld.GravshipUtility");
        MethodInfo gravGen = gravUtilType != null ? AccessTools.Method(gravUtilType, "GenerateGravship") : null;
        if (gravGen != null) harmony.Patch(gravGen, postfix: new HarmonyMethod(typeof(FastStatCache), nameof(OnGravshipPlacementPostSwapMap)));

        // Prevent concurrent worker threads from racing on PawnCapacitiesHandler's non-thread-safe CacheStatus.Caching state
        // while keeping 99.5% cache hits lock-free (zero SharedMutableStatLock contention across worker cores!).
        InitPawnCapacitiesFastAccessors();
        _miGetCapLevel = AccessTools.Method(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.GetLevel));
        if (_miGetCapLevel != null)
        {
            harmony.Patch(_miGetCapLevel,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(PawnCapacitiesGetLevelPrefix)),
                finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(PawnCapacitiesGetLevelFinalizer)));
        }

        RefreshExternalPatchFlags();
    }

    private static void InitPawnCapacitiesFastAccessors()
    {
        try
        {
            FieldInfo fMap = AccessTools.Field(typeof(PawnCapacitiesHandler), "cachedCapacityLevels");
            MethodInfo mDirty = AccessTools.Method(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.Notify_CapacityLevelsDirty));
            if (fMap == null || mDirty == null) return;
            Type mapType = fMap.FieldType;
            MethodInfo mGetItem = mapType.GetProperty("Item", new[] { typeof(PawnCapacityDef) })?.GetGetMethod();
            if (mGetItem == null) return;
            Type elemType = mGetItem.ReturnType;
            FieldInfo fStatus = elemType.GetField("status", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo fValue = elemType.GetField("value", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fStatus == null || fValue == null) return;

            // 1. TryReadCachedCapDelegate(handler, capacity, out float val) -> bool (lock-free cache hit read)
            {
                var dm = new DynamicMethod(
                    "RimTurbo_TryReadCachedCap",
                    typeof(bool),
                    new[] { typeof(PawnCapacitiesHandler), typeof(PawnCapacityDef), typeof(float).MakeByRefType() },
                    typeof(FastStatCache).Module,
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                LocalBuilder locVal = il.DeclareLocal(typeof(float));
                Label lblMiss = il.DefineLabel();

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Volatile);
                il.Emit(OpCodes.Ldfld, fMap);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblMiss);

                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, mGetItem);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse_S, lblMiss);

                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Volatile);
                il.Emit(OpCodes.Ldfld, fStatus);
                il.Emit(OpCodes.Ldc_I4_2); // CacheStatus.Cached == 2
                il.Emit(OpCodes.Bne_Un_S, lblMiss);

                il.Emit(OpCodes.Ldfld, fValue);
                il.Emit(OpCodes.Stloc, locVal);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, locVal);
                il.Emit(OpCodes.Stind_R4);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(lblMiss);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stind_R4);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);

                _tryReadCachedCap = (TryReadCachedCapDelegate)dm.CreateDelegate(typeof(TryReadCachedCapDelegate));
            }

            // 2. GetOrInitCapElemDelegate(handler, capacity, out int status, out float val) -> object (CacheElement)
            {
                var dm = new DynamicMethod(
                    "RimTurbo_GetOrInitCapElem",
                    typeof(object),
                    new[] { typeof(PawnCapacitiesHandler), typeof(PawnCapacityDef), typeof(int).MakeByRefType(), typeof(float).MakeByRefType() },
                    typeof(FastStatCache).Module,
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                LocalBuilder locMap = il.DeclareLocal(mapType);
                LocalBuilder locEl = il.DeclareLocal(elemType);
                Label lblHaveMap = il.DefineLabel();
                Label lblNullRet = il.DefineLabel();

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fMap);
                il.Emit(OpCodes.Stloc, locMap);
                il.Emit(OpCodes.Ldloc, locMap);
                il.Emit(OpCodes.Brtrue_S, lblHaveMap);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, mDirty);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fMap);
                il.Emit(OpCodes.Stloc, locMap);
                il.Emit(OpCodes.Ldloc, locMap);
                il.Emit(OpCodes.Brfalse_S, lblNullRet);

                il.MarkLabel(lblHaveMap);
                il.Emit(OpCodes.Ldloc, locMap);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, mGetItem);
                il.Emit(OpCodes.Stloc, locEl);
                il.Emit(OpCodes.Ldloc, locEl);
                il.Emit(OpCodes.Brfalse_S, lblNullRet);

                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, locEl);
                il.Emit(OpCodes.Ldfld, fStatus);
                il.Emit(OpCodes.Stind_I4);

                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldloc, locEl);
                il.Emit(OpCodes.Ldfld, fValue);
                il.Emit(OpCodes.Stind_R4);

                il.Emit(OpCodes.Ldloc, locEl);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(lblNullRet);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stind_I4);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stind_R4);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);

                _getOrInitCapElem = (GetOrInitCapElemDelegate)dm.CreateDelegate(typeof(GetOrInitCapElemDelegate));
            }

            // 3. SetCapElemStatus(object elem, int status)
            {
                var dm = new DynamicMethod(
                    "RimTurbo_SetCapElemStatus",
                    typeof(void),
                    new[] { typeof(object), typeof(int) },
                    typeof(FastStatCache).Module,
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, elemType);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Volatile);
                il.Emit(OpCodes.Stfld, fStatus);
                il.Emit(OpCodes.Ret);
                _setCapElemStatus = (Action<object, int>)dm.CreateDelegate(typeof(Action<object, int>));
            }

            // 4. SetCapElemValAndCached(object elem, float val) — writes value BEFORE Volatile status = Cached (2)!
            {
                var dm = new DynamicMethod(
                    "RimTurbo_SetCapElemValAndCached",
                    typeof(void),
                    new[] { typeof(object), typeof(float) },
                    typeof(FastStatCache).Module,
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, elemType);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, fValue);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Volatile);
                il.Emit(OpCodes.Stfld, fStatus);
                il.Emit(OpCodes.Ret);
                _setCapElemValAndCached = (Action<object, float>)dm.CreateDelegate(typeof(Action<object, float>));
            }
            if (!_waylithStaleCapHandlerRegistered)
            {
                _waylithStaleCapHandlerRegistered = true;
                try
                {
                    Waylith.Injection.Injection.RegisterStaleMethodHandler(static _ =>
                    {
                        InitPawnCapacitiesFastAccessors();
                        return false;
                    });
                }
                catch
                {
                }
            }
        }
        catch
        {
            _tryReadCachedCap = null;
            _getOrInitCapElem = null;
            _setCapElemStatus = null;
            _setCapElemValAndCached = null;
        }
    }

    private static bool HasModdedHediffInstance(Pawn p)
    {
        List<Hediff> hediffs = p?.health?.hediffSet?.hediffs;
        if (hediffs == null || hediffs.Count == 0) return false;
        Assembly vanAsm = typeof(Thing).Assembly;
        for (int i = 0; i < hediffs.Count; i++)
        {
            Hediff h = hediffs[i];
            if (h != null && h.GetType().Assembly != vanAsm) return true;
        }
        return false;
    }

    public static void PawnCapacitiesLockPrefix(PawnCapacitiesHandler __instance, out bool __state)
    {
        __state = false;
        if (__instance != null && (RimTurboMod.OptimizationsActive || ParallelPreTickEngine.InParallelPhase || !ParallelPreTickEngine.IsMainThreadFast))
        {
            EnterSharedStatLockIfNeeded(ref __state);
        }
    }

    public static Exception PawnCapacitiesLockFinalizer(Exception __exception, bool __state)
    {
        ExitSharedStatLockIfTaken(__state);
        return __exception;
    }

    public static bool PawnCapacitiesGetLevelPrefix(PawnCapacitiesHandler __instance, PawnCapacityDef capacity, ref float __result, out bool __state)
    {
        __state = false;
        if (__instance == null || capacity == null) return true;

        if (!_hasExternalGetCapLevelPatch && _tryReadCachedCap != null)
        {
            Pawn p = CapacitiesPawn(__instance);
            if (p?.health != null)
            {
                if (p.health.Dead)
                {
                    __result = 0f;
                    return false;
                }
                if (_tryReadCachedCap(__instance, capacity, out float cachedVal))
                {
                    __result = cachedVal;
                    return false;
                }
            }

            // On parallel PreTick workers, defer cache misses when external inner capacity patches (e.g. Isekai GetMaxHealth, CE, EBF) or modded workers/hediffs exist!
            if (ParallelPreTickEngine.ShouldDeferToMainThread &&
                (_hasExternalInnerCapCalcPatch ||
                 capacity.workerClass == null ||
                 capacity.workerClass.Assembly != typeof(Thing).Assembly ||
                 HasModdedHediffInstance(p)))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }

            // Cache miss (~0.5% of calls): acquire global outer lock (zero ABBA deadlocks, zero re-entrant Monitor.Enter) and compute without latching 0.0f on unwind!
            if (RimTurboMod.OptimizationsActive || !ParallelPreTickEngine.IsMainThreadFast)
            {
                EnterSharedStatLockIfNeeded(ref __state);
            }
            if (_tryReadCachedCap(__instance, capacity, out float recheckedVal))
            {
                __result = recheckedVal;
                return false;
            }
            if (p?.health != null)
            {
                object elem = _getOrInitCapElem(__instance, capacity, out int status, out float curVal);
                if (elem != null)
                {
                    if (status == 1) // CacheStatus.Caching
                    {
                        Log.Error($"Detected infinite stat recursion when evaluating {capacity}");
                        __result = 0f;
                        return false;
                    }
                    if (status == 2) // CacheStatus.Cached
                    {
                        __result = curVal;
                        return false;
                    }
                    _setCapElemStatus(elem, 1); // Caching
                    try
                    {
                        float computed = PawnCapacityUtility.CalculateCapacityLevel(p.health.hediffSet, capacity);
                        _setCapElemValAndCached(elem, computed);
                        __result = computed;
                        return false;
                    }
                    catch
                    {
                        _setCapElemStatus(elem, 0); // Uncached — NEVER latches 0.0f Cached!
                        throw;
                    }
                }
            }
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        if (RimTurboMod.OptimizationsActive || !ParallelPreTickEngine.IsMainThreadFast)
        {
            EnterSharedStatLockIfNeeded(ref __state);
        }
        return true;
    }

    public static Exception PawnCapacitiesGetLevelFinalizer(PawnCapacitiesHandler __instance, Exception __exception, bool __state)
    {
        try
        {
            if (__exception != null &&
                __state &&
                !ReferenceEquals(__exception, ParallelPreTickEngine.DeferToMainThreadSignal) &&
                __instance != null &&
                (_hasExternalGetCapLevelPatch || _tryReadCachedCap == null))
            {
                // Fallback guard when external Harmony patches force vanilla GetLevel execution (whose finally block latches CacheStatus.Cached = 0.0f)
                __instance.Notify_CapacityLevelsDirty();
            }
        }
        finally
        {
            ExitSharedStatLockIfTaken(__state);
        }
        return __exception;
    }

    public static void StatWorkerCacheLockPrefix(StatWorker __instance, out bool __state)
    {
        __state = false;
        if (__instance != null && (RimTurboMod.OptimizationsActive || !ParallelPreTickEngine.IsMainThreadFast))
        {
            EnterSharedStatLockIfNeeded(ref __state);
        }
    }

    public static Exception StatWorkerCacheLockFinalizer(StatWorker __instance, Exception __exception, bool __state)
    {
        ExitSharedStatLockIfTaken(__state);
        return __exception;
    }

    private static void TryPatchInvalidation(Harmony harmony, Type targetType, string methodName, string hookName)
    {
        MethodInfo m = AccessTools.Method(targetType, methodName);
        if (m != null)
        {
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(FastStatCache), hookName));
        }
    }

    public static void OnHediffDirty(HediffSet __instance)
    {
        Pawn p = __instance?.pawn;
        if (p != null)
        {
            BumpThingVersion(p);
            FastPawnTickPatches.InvalidatePawnWorkTags(p);
        }
    }

    public static void OnSkillLevelMutated(SkillRecord __instance) => BumpThingVersion(__instance?.Pawn);

    public static void OnGeneOverridden(Gene __instance)
    {
        Pawn p = __instance?.pawn;
        if (p != null)
        {
            BumpThingVersion(p);
            FastPawnTickPatches.InvalidatePawnWorkTags(p);
        }
    }

    public static void OnCompQualityOrBiocodeChanged(ThingComp __instance)
    {
        Thing parent = __instance?.parent;
        if (parent != null)
        {
            InvalidateThingAndLinkedFacilities(parent);
            if (parent.ParentHolder != null)
            {
                InvalidateHolderOwner(parent.ParentHolder);
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    private static extern ref Pawn CapacitiesPawn(PawnCapacitiesHandler instance);

    public static void OnCapacitiesDirty(PawnCapacitiesHandler __instance)
    {
        if (__instance != null) BumpThingVersion(CapacitiesPawn(__instance));
    }

    public static void OnApparelChanged(Pawn_ApparelTracker __instance) => BumpThingVersion(__instance?.pawn);

    public static void OnEquipmentChanged(Pawn_EquipmentTracker __instance) => BumpThingVersion(__instance?.pawn);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    private static extern ref Pawn TraitSetPawn(TraitSet instance);

    public static void OnGenesChanged(Pawn_GeneTracker __instance)
    {
        Pawn p = __instance?.pawn;
        if (p != null)
        {
            BumpThingVersion(p);
            FastPawnTickPatches.InvalidatePawnWorkTags(p);
        }
    }

    public static void OnTraitsChanged(TraitSet __instance)
    {
        if (__instance != null)
        {
            Pawn p = TraitSetPawn(__instance);
            BumpThingVersion(p);
            FastPawnTickPatches.InvalidatePawnWorkTags(p);
        }
    }

    public static void OnInspirationChanged(InspirationHandler __instance) => BumpThingVersion(__instance?.pawn);

    public static void OnCompParentStateChanged(ThingComp __instance) => InvalidateThingAndLinkedFacilities(__instance?.parent);

    public static void OnStatClearForThing(Thing thing) => InvalidateThingAndLinkedFacilities(thing);

    public static void OnStatTryClearAll() => ResetAll();

    public static void PowerOnPrefix(CompPowerTrader __instance, out bool __state) => __state = __instance != null && __instance.PowerOn;

    public static void PowerOnPostfix(CompPowerTrader __instance, bool __state)
    {
        if (__instance != null && __instance.PowerOn != __state)
        {
            ParallelPreTickEngine.NotifySameTickWorldMutation();
            InvalidateThingAndLinkedFacilities(__instance.parent);
        }
    }

    public static void OnThingOwnerItemChanged(ThingOwner __instance, Thing item)
    {
        if (item != null)
        {
            if (item is not Mote && item is not Projectile)
            {
                ParallelPreTickEngine.NotifySameTickWorldMutation();
            }
            BumpThingVersion(item);
        }
        if (__instance != null)
        {
            IThingHolder owner = __instance.Owner;
            InvalidateHolderOwner(owner);
            if (ModsConfig.IdeologyActive && owner is CompRelicContainer crc && crc.parent != null)
            {
                MapSpatialCache.OnThingStyleChanged(crc.parent);
            }
        }
    }

    public static void OnThingSplitOff(Thing __instance, Thing __result)
    {
        ParallelPreTickEngine.NotifySameTickWorldMutation();
        if (__instance != null)
        {
            BumpThingVersion(__instance);
            if (__instance.ParentHolder != null) InvalidateHolderOwner(__instance.ParentHolder);
        }
        if (__result != null && !ReferenceEquals(__result, __instance))
        {
            BumpThingVersion(__result);
        }
    }

    public static void HitPointsPrefix(Thing __instance, out int __state) => __state = __instance?.HitPoints ?? -1;

    public static void HitPointsPostfix(Thing __instance, int __state)
    {
        if (__instance != null && __instance.HitPoints != __state)
        {
            BumpThingVersion(__instance);
            if ((__instance.HitPoints <= 0 || __state <= 0) && __instance.ParentHolder != null)
            {
                InvalidateHolderOwner(__instance.ParentHolder);
            }
            if (__instance.Spawned && __instance.def?.category == ThingCategory.Building)
            {
                Map map = __instance.Map;
                if (map != null)
                {
                    IntVec3 pos = __instance.Position;
                    int roomId = ((uint)pos.x < (uint)map.Size.x && (uint)pos.z < (uint)map.Size.z)
                        ? (map.regionGrid.GetValidRegionAt_NoRebuild(pos)?.Room?.ID ?? -1)
                        : -1;
                    if (roomId >= 0) BumpRoomVersion(roomId);
                    BumpEnvEpoch();
                }
            }
        }
    }

    public static void OnRoomChanged(Room __instance)
    {
        if (__instance != null && __instance.ID >= 0)
        {
            BumpRoomVersion(__instance.ID);
        }
        else
        {
            BumpEnvEpoch();
        }
    }

    public static void OnClearCaches() => ResetAllCachesGlobal();

    public static void OnRoofChanged() => BumpEnvEpoch();

    public static void OnGravshipPlacementPostSwapMap() => BumpEnvEpoch();

    private static void InvalidatePawnAndHeldThings(Pawn p, bool dirtySituationalThoughts)
    {
        if (p == null) return;
        BumpThingVersion(p);
        List<Apparel> worn = p.apparel?.WornApparel;
        if (worn != null)
        {
            for (int i = 0; i < worn.Count; i++) BumpThingVersion(worn[i]);
        }
        List<ThingWithComps> equip = p.equipment?.AllEquipmentListForReading;
        if (equip != null)
        {
            for (int i = 0; i < equip.Count; i++) BumpThingVersion(equip[i]);
        }
        ThingOwner inv = p.inventory?.innerContainer;
        if (inv != null)
        {
            for (int i = 0; i < inv.Count; i++) BumpThingVersion(inv[i]);
        }
        ThingOwner carried = p.carryTracker?.innerContainer;
        if (carried != null)
        {
            for (int i = 0; i < carried.Count; i++) BumpThingVersion(carried[i]);
        }
        FastPawnTickPatches.NotifyPawnMapContextChanged(p, dirtySituationalThoughts);
    }

    private static void InvalidateHolderContents(IThingHolder holder, bool dirtySituationalThoughts, int depth)
    {
        ThingOwner inner = holder?.GetDirectlyHeldThings();
        if (inner == null) return;
        for (int i = 0; i < inner.Count; i++)
        {
            InvalidateThingAndContentsRecursive(inner[i], dirtySituationalThoughts, depth + 1);
        }
    }

    private static void InvalidateThingAndContentsRecursive(Thing t, bool dirtySituationalThoughts, int depth = 0)
    {
        if (t == null) return;
        if (t is Pawn p)
        {
            InvalidatePawnAndHeldThings(p, dirtySituationalThoughts: dirtySituationalThoughts && !p.Dead);
            return;
        }

        InvalidateThingAndLinkedFacilities(t);
        if (depth >= 4) return;

        if (t is IThingHolder directHolder)
        {
            InvalidateHolderContents(directHolder, dirtySituationalThoughts, depth);
        }
        if (t is ThingWithComps twc)
        {
            List<ThingComp> comps = twc.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] is IThingHolder compHolder)
                    {
                        InvalidateHolderContents(compHolder, dirtySituationalThoughts, depth);
                    }
                }
            }
        }
    }

    public static void OnPawnSpawnSetup(Pawn __instance, bool respawningAfterLoad) =>
        InvalidatePawnAndHeldThings(__instance, dirtySituationalThoughts: !respawningAfterLoad && __instance != null && __instance.Spawned && !__instance.Dead);

    public static void OnPawnDeSpawn(Pawn __instance) =>
        InvalidatePawnAndHeldThings(__instance, dirtySituationalThoughts: false);

    public static void OnThingWithCompsSpawnSetup(ThingWithComps __instance, bool respawningAfterLoad)
    {
        if (__instance == null || __instance is Pawn) return;
        InvalidateThingAndContentsRecursive(__instance, dirtySituationalThoughts: !respawningAfterLoad);
    }

    public static void OnThingWithCompsDeSpawn(ThingWithComps __instance)
    {
        if (__instance == null || __instance is Pawn) return;
        InvalidateThingAndContentsRecursive(__instance, dirtySituationalThoughts: false);
    }

    public static void OnPlainThingSpawnSetup(Thing __instance, bool respawningAfterLoad)
    {
        if (__instance == null || __instance is ThingWithComps || __instance is Mote || __instance is Filth || __instance is Projectile) return;
        InvalidateThingAndContentsRecursive(__instance, dirtySituationalThoughts: !respawningAfterLoad);
    }

    public static void OnPlainThingDeSpawn(Thing __instance)
    {
        if (__instance == null || __instance is Mote || __instance is Projectile) return;
        ParallelPreTickEngine.NotifySameTickWorldMutation();
        if (__instance is ThingWithComps || __instance is Filth) return;
        InvalidateThingAndContentsRecursive(__instance, dirtySituationalThoughts: false);
    }

    public static void OnThingPreSwapMap(Thing __instance)
    {
        InvalidateThingAndContentsRecursive(__instance, dirtySituationalThoughts: false);
        SpatialChunkIndex.InvalidateMapIfPresent(__instance?.Map);
    }

    public static void OnThingPostSwapMap(Thing __instance)
    {
        InvalidateThingAndContentsRecursive(__instance, dirtySituationalThoughts: true);
        SpatialChunkIndex.InvalidateMapIfPresent(__instance?.Map);
    }

    public static void SkillLearnPrefix(SkillRecord __instance, out int __state) => __state = __instance.levelInt;

    public static void SkillLearnPostfix(SkillRecord __instance, int __state)
    {
        if (__instance.levelInt != __state)
        {
            BumpThingVersion(__instance.Pawn);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FallbackGetValueThing(StatWorker instance, ref PendingStatMiss state)
    {
        // Single outer SharedMutableStatLock across Main Thread & workers with [ThreadStatic] re-entrant elision
        // (eliminates redundant inner Monitor.Enter(instance) and nested StatA -> StatB -> GetLevel monitor enter/exits).
        if (RimTurboMod.OptimizationsActive || !ParallelPreTickEngine.IsMainThreadFast)
        {
            EnterSharedStatLockIfNeeded(ref state.SharedLockTaken);
        }
        return true;
    }

    public static bool GetValueThingPrefix(
        StatWorker __instance,
        Thing thing,
        bool applyPostProcess,
        ref int cacheStaleAfterTicks,
        ref float __result,
        out PendingStatMiss __state)
    {
        __state = default;
        bool shouldDefer = ParallelPreTickEngine.ShouldDeferToMainThread;
        if (shouldDefer && _hasExternalOuterStatPatch)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableStatCaching || thing == null)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueThing(__instance, ref __state);
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueThing(__instance, ref __state);
        }

        StatDef stat = FieldAccess.StatWorkerStat(__instance);
        if (stat == null)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueThing(__instance, ref __state);
        }

        if (!_metadataInitialized)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            if (!ParallelPreTickEngine.IsMainThreadFast || _tHoldsSharedStatLock)
            {
                return FallbackGetValueThing(__instance, ref __state);
            }
            EnsureMetadataInitialized();
        }
        if (_hasExternalThingNonPostfixOrEarlyPatch)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueThing(__instance, ref __state);
        }

        Thing targetThing = thing;
        bool isMinifiedThingInherit = false;
        if (stat.minifiedThingInherits && targetThing is MinifiedThing mt && mt.InnerThing != null)
        {
            targetThing = mt.InnerThing;
            isMinifiedThingInherit = true;
        }
        if (targetThing.thingIDNumber < 0)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueThing(__instance, ref __state);
        }

        int statIdx = stat.index;
        bool[] uncacheable = _statUncacheable;
        if (uncacheable == null || (uint)statIdx >= (uint)uncacheable.Length || uncacheable[statIdx])
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueThing(__instance, ref __state);
        }
        if (ModCompatibility.MultiFloorSingleMapActive &&
            _statPosKind != null &&
            (uint)statIdx < (uint)_statPosKind.Length &&
            _statPosKind[statIdx] != PosNone)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueThing(__instance, ref __state);
        }

        // Vanilla StatWorker.GetValue(Thing, bool, int) forces applyPostProcess = true whenever !stat.immutable; match key with stored value!
        bool effectivePostProcess = stat.immutable ? applyPostProcess : true;
        ushort curEpoch = GlobalEpoch;
        ulong key = BuildThingKey(targetThing, statIdx, effectivePostProcess, 0);
        if (isMinifiedThingInherit && _hasExternalReqPostfix)
        {
            // Isolate MinifiedThing outer GetValue(Thing) key from InnerThing key so external Req Postfixes never overwrite InnerThing's entry!
            key ^= 0x0000100000000000UL;
            if (key == 0UL) key = 1UL;
        }

        LocalCacheSlot[] l1 = _tL1 ??= new LocalCacheSlot[L1Size];
        int l1Idx = HashSlot(key, L1Mask);
        ref LocalCacheSlot local = ref l1[l1Idx];
        bool extUncacheableThisStat = false;
        int maxAllowedAge;
        bool hasModCompOrExtHook = _hasExternalReqNonPostfixPatch || _hasExternalReqPostfix || _hasAnyExternalStatPartOrWorker || HasModdedStatCompOnWorker(targetThing);
        if (cacheStaleAfterTicks != 0 && !hasModCompOrExtHook && !(Find.TickManager?.Paused == true && _hasExternalStatWorkerPatch))
        {
            // Fast path (~99.9% of calls on unpaused vanilla/verified stats): zero array load, zero bounds check, zero age math!
            if (local.Epoch == curEpoch && local.Key == key && local.Ttl > 0 && FieldAccess.IsTickValid(ticksGame, local.ExpireTick, local.Ttl))
            {
                __result = local.Value;
                return false;
            }
            maxAllowedAge = -1;
        }
        else
        {
            bool[] extArr = _statHasExternalPartOrWorker;
            bool hasModComp = HasModdedStatCompOnWorker(targetThing);
            extUncacheableThisStat = _hasExternalReqNonPostfixPatch ||
                                     _hasExternalReqPostfix ||
                                     hasModComp ||
                                     (extArr != null && (uint)statIdx < (uint)extArr.Length && extArr[statIdx]);
            bool isPausedWithModStat = Find.TickManager?.Paused == true && (extUncacheableThisStat || _hasExternalStatWorkerPatch);
            // When modded stat hooks / modded ThingComps (e.g. ISEKAI RPG Leveling Forge refinement & rune socketing calling LiveMaxHitPoints with cacheStaleAfterTicks = -1 on cacheable MaxHitPoints,
            // or Character Editor / UI dialogs editing stats while Paused where ticksGame does not advance!) request a live bypass,
            // force a fresh recompute (maxAllowedAge = -2 sentinel skips hit and overwrites L1/L2 with the newly computed value!).
            bool forceFreshModRecompute =
                (extUncacheableThisStat && (stat.cacheable ? cacheStaleAfterTicks < 0 : cacheStaleAfterTicks == 0)) ||
                (isPausedWithModStat && cacheStaleAfterTicks <= 0);
            if (!forceFreshModRecompute)
            {
                maxAllowedAge = extUncacheableThisStat
                    ? (cacheStaleAfterTicks >= 0 ? cacheStaleAfterTicks : 0)
                    : (cacheStaleAfterTicks == 0 ? 0 : -1);
                if (local.Epoch == curEpoch &&
                    local.Key == key &&
                    local.Ttl > 0 &&
                    FieldAccess.IsTickValid(ticksGame, local.ExpireTick, local.Ttl) &&
                    (maxAllowedAge < 0 || (ticksGame - (local.ExpireTick - local.Ttl)) <= maxAllowedAge))
                {
                    __result = local.Value;
                    return false;
                }
            }
            else
            {
                maxAllowedAge = -2;
            }
        }

        int l2Idx = HashSlot(key, L2Mask);
        if (maxAllowedAge != -2 &&
            ((TryReadL2(l2Idx, key, ticksGame, out float cached, out int exp, out int l2Ttl) &&
              (maxAllowedAge < 0 || (ticksGame - (exp - l2Ttl)) <= maxAllowedAge)) ||
             (TryReadL2(l2Idx ^ 1, key, ticksGame, out cached, out exp, out l2Ttl) &&
              (maxAllowedAge < 0 || (ticksGame - (exp - l2Ttl)) <= maxAllowedAge))))
        {
            local.Epoch = curEpoch;
            local.Key = key;
            local.Value = cached;
            local.ExpireTick = exp;
            local.Ttl = l2Ttl;
            __result = cached;
            return false;
        }

        int ttl = stat.immutable ? 1000000 : (targetThing is Pawn ? 120 : 600);
        if (cacheStaleAfterTicks > ttl) ttl = cacheStaleAfterTicks;
        else if (cacheStaleAfterTicks >= 0 && extUncacheableThisStat && cacheStaleAfterTicks < ttl) ttl = Math.Max(1, cacheStaleAfterTicks);

        if (shouldDefer)
        {
            bool[] ext = _statHasExternalPartOrWorker;
            bool[] notSafe = _statNotWorkerSafe;
            if (_hasExternalStatWorkerPatch ||
                !_metadataInitialized ||
                ext == null ||
                notSafe == null ||
                (uint)statIdx >= (uint)ext.Length ||
                (uint)statIdx >= (uint)notSafe.Length ||
                ext[statIdx] ||
                notSafe[statIdx] ||
                NeedsContentsBeautyWorkerDefer(statIdx, targetThing) ||
                HasModdedStatCompOnWorker(targetThing))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }

            float computed = EvaluateStatSafe(__instance, StatRequest.For(targetThing), effectivePostProcess, statIdx);
            int expire = ticksGame + ttl;

            local.Epoch = curEpoch;
            local.Key = key;
            local.Value = computed;
            local.ExpireTick = expire;
            local.Ttl = ttl;

            ref SeqCacheSlot pSlot = ref L2[l2Idx];
            int targetSlot = (pSlot.Epoch != curEpoch || pSlot.Key == key || !FieldAccess.IsTickValid(ticksGame, pSlot.ExpireTick, pSlot.Ttl)) ? l2Idx : (l2Idx ^ 1);
            WriteL2(targetSlot, key, computed, expire, ttl);

            __result = computed;
            return false;
        }

        // Main Thread / Waylith worker cache miss: let vanilla GetValue(Thing) -> GetValue(StatRequest, bool) execute all external Harmony patches under per-instance lock!
        if (!stat.immutable && cacheStaleAfterTicks != -1)
        {
            cacheStaleAfterTicks = -1;
        }
        StatWorker prevWorker = _tBypassImmediateReqWorker;
        Thing prevThing = _tBypassImmediateReqThing;
        _tBypassImmediateReqWorker = __instance;
        _tBypassImmediateReqThing = thing;
        __state = new PendingStatMiss
        {
            PrevBypassWorker = prevWorker,
            PrevBypassThing = prevThing,
            Key = key,
            TicksGame = ticksGame,
            Ttl = ttl,
            L1Idx = l1Idx,
            L2Idx = l2Idx,
            Epoch = curEpoch,
            Active = true,
            HasBypassFrame = true
        };
        return FallbackGetValueThing(__instance, ref __state);
    }

    public static void GetValueThingPostfix(float __result, ref PendingStatMiss __state)
    {
        if (!__state.Active) return;
        StoreComputedStat(in __state, __result);
    }

    public static Exception GetValueThingFinalizer(StatWorker __instance, Exception __exception, ref PendingStatMiss __state)
    {
        if (__state.HasBypassFrame)
        {
            _tBypassImmediateReqWorker = __state.PrevBypassWorker;
            _tBypassImmediateReqThing = __state.PrevBypassThing;
        }
        ExitSharedStatLockIfTaken(__state.SharedLockTaken);
        return __exception;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FallbackGetValueReq(StatWorker instance, ref PendingStatMiss state)
    {
        // Single outer SharedMutableStatLock across Main Thread & workers with [ThreadStatic] re-entrant elision.
        if (RimTurboMod.OptimizationsActive || !ParallelPreTickEngine.IsMainThreadFast)
        {
            EnterSharedStatLockIfNeeded(ref state.SharedLockTaken);
        }
        return true;
    }

    public static bool GetValueReqPrefix(
        StatWorker __instance,
        StatRequest req,
        bool applyPostProcess,
        ref float __result,
        out PendingStatMiss __state)
    {
        __state = default;
        bool shouldDefer = ParallelPreTickEngine.ShouldDeferToMainThread;
        if (shouldDefer && _hasExternalOuterStatPatch)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        if (!shouldDefer &&
            _tBypassImmediateReqWorker != null &&
            ReferenceEquals(_tBypassImmediateReqWorker, __instance) &&
            req.HasThing &&
            ReferenceEquals(req.Thing, _tBypassImmediateReqThing))
        {
            _tBypassImmediateReqWorker = null;
            _tBypassImmediateReqThing = null;
            return true;
        }

        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableStatCaching)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueReq(__instance, ref __state);
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueReq(__instance, ref __state);
        }

        StatDef stat = FieldAccess.StatWorkerStat(__instance);
        if (stat == null)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueReq(__instance, ref __state);
        }

        if (!_metadataInitialized)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            if (!ParallelPreTickEngine.IsMainThreadFast || _tHoldsSharedStatLock)
            {
                return FallbackGetValueReq(__instance, ref __state);
            }
            EnsureMetadataInitialized();
        }
        int statIdx = stat.index;
        bool[] uncacheable = _statUncacheable;
        if (uncacheable == null || (uint)statIdx >= (uint)uncacheable.Length || uncacheable[statIdx])
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueReq(__instance, ref __state);
        }
        if (ModCompatibility.MultiFloorSingleMapActive &&
            _statPosKind != null &&
            (uint)statIdx < (uint)_statPosKind.Length &&
            _statPosKind[statIdx] != PosNone)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueReq(__instance, ref __state);
        }

        ushort curEpoch = GlobalEpoch;
        Pawn reqPawn = req.Pawn;
        if (reqPawn != null && reqPawn.thingIDNumber < 0)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueReq(__instance, ref __state);
        }
        ulong pawnAux = reqPawn != null
            ? (((ulong)(uint)GetThingVersion(reqPawn) << 32) | (uint)reqPawn.thingIDNumber)
            : 0UL;

        ulong key;
        int ttl;
        bool effectiveReqPostProcess = applyPostProcess;
        Thing evalTargetThing = null;
        if (req.HasThing)
        {
            Thing t = req.Thing;
            bool isMinifiedInherit = false;
            if (stat.minifiedThingInherits && t is MinifiedThing mt && mt.InnerThing != null)
            {
                isMinifiedInherit = true;
                t = mt.InnerThing;
                req = StatRequest.For(t);
                pawnAux = 0UL;
                if (!stat.immutable) effectiveReqPostProcess = true;
            }
            if (t.thingIDNumber < 0)
            {
                if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
                return FallbackGetValueReq(__instance, ref __state);
            }
            evalTargetThing = t;
            key = BuildThingKey(t, statIdx, effectiveReqPostProcess, pawnAux);
            if (_hasExternalReqPostfix)
            {
                // Isolate pre-Req-Postfix cached values from post-Req-Postfix GetValue(Thing) cached values,
                // and isolate MinifiedThing's outer pre-Req-Postfix key from InnerThing's pre-Req-Postfix key so external Req Postfixes never run twice!
                key ^= isMinifiedInherit ? 0x0000200000000000UL : 0x0000400000000000UL;
                if (key == 0UL) key = 1UL;
            }
            ttl = stat.immutable ? 1000000 : ((t is Pawn || pawnAux != 0UL) ? 120 : 600);
        }
        else if (req.Def != null && req.Faction == null && req.QualityCategory == QualityCategory.Normal)
        {
            key = BuildAbstractKey(req.Def, req.StuffDef, statIdx, applyPostProcess, pawnAux);
            ttl = stat.immutable ? 1000000 : (pawnAux != 0UL ? 60 : 2500);
        }
        else
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return FallbackGetValueReq(__instance, ref __state);
        }

        LocalCacheSlot[] l1 = _tL1 ??= new LocalCacheSlot[L1Size];
        int l1Idx = HashSlot(key, L1Mask);
        ref LocalCacheSlot local = ref l1[l1Idx];
        bool hasReqAgeLimit = _hasExternalReqNonPostfixPatch;
        if (local.Epoch == curEpoch &&
            local.Key == key &&
            local.Ttl > 0 &&
            FieldAccess.IsTickValid(ticksGame, local.ExpireTick, local.Ttl) &&
            (!hasReqAgeLimit || (ticksGame - (local.ExpireTick - local.Ttl)) <= 0))
        {
            __result = local.Value;
            return false;
        }

        int l2Idx = HashSlot(key, L2Mask);
        if ((TryReadL2(l2Idx, key, ticksGame, out float cached, out int exp, out int l2Ttl) &&
             (!hasReqAgeLimit || (ticksGame - (exp - l2Ttl)) <= 0)) ||
            (TryReadL2(l2Idx ^ 1, key, ticksGame, out cached, out exp, out l2Ttl) &&
             (!hasReqAgeLimit || (ticksGame - (exp - l2Ttl)) <= 0)))
        {
            local.Epoch = curEpoch;
            local.Key = key;
            local.Value = cached;
            local.ExpireTick = exp;
            local.Ttl = l2Ttl;
            __result = cached;
            return false;
        }

        if (shouldDefer)
        {
            bool[] ext = _statHasExternalPartOrWorker;
            bool[] notSafe = _statNotWorkerSafe;
            if (_hasExternalStatWorkerPatch ||
                !_metadataInitialized ||
                ext == null ||
                notSafe == null ||
                (uint)statIdx >= (uint)ext.Length ||
                (uint)statIdx >= (uint)notSafe.Length ||
                ext[statIdx] ||
                notSafe[statIdx] ||
                NeedsContentsBeautyWorkerDefer(statIdx, evalTargetThing) ||
                (evalTargetThing != null && HasModdedStatCompOnWorker(evalTargetThing)))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }

            float computed = EvaluateStatSafe(__instance, req, effectiveReqPostProcess, statIdx);
            int expire = ticksGame + ttl;

            local.Epoch = curEpoch;
            local.Key = key;
            local.Value = computed;
            local.ExpireTick = expire;
            local.Ttl = ttl;

            ref SeqCacheSlot pSlot = ref L2[l2Idx];
            int targetSlot = (pSlot.Epoch != curEpoch || pSlot.Key == key || !FieldAccess.IsTickValid(ticksGame, pSlot.ExpireTick, pSlot.Ttl)) ? l2Idx : (l2Idx ^ 1);
            WriteL2(targetSlot, key, computed, expire, ttl);

            __result = computed;
            return false;
        }

        __state = new PendingStatMiss
        {
            Key = key,
            TicksGame = ticksGame,
            Ttl = ttl,
            L1Idx = l1Idx,
            L2Idx = l2Idx,
            Epoch = curEpoch,
            Active = true
        };
        return FallbackGetValueReq(__instance, ref __state);
    }

    public static void GetValueReqPostfix(float __result, ref PendingStatMiss __state)
    {
        if (!__state.Active) return;
        StoreComputedStat(in __state, __result);
    }

    public static Exception GetValueReqFinalizer(StatWorker __instance, Exception __exception, ref PendingStatMiss __state)
    {
        ExitSharedStatLockIfTaken(__state.SharedLockTaken);
        return __exception;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvaluateStatSafe(StatWorker worker, StatRequest req, bool applyPostProcess, int statIdx)
    {
        bool takeLock = _statNeedsWorkerLock != null &&
                        (uint)statIdx < (uint)_statNeedsWorkerLock.Length &&
                        _statNeedsWorkerLock[statIdx];

        if (takeLock)
        {
            bool lockTaken = false;
            try
            {
                EnterSharedStatLockIfNeeded(ref lockTaken);
                float val = worker.GetValueUnfinalized(req, applyPostProcess);
                worker.FinalizeValue(req, ref val, applyPostProcess);
                return val;
            }
            finally
            {
                ExitSharedStatLockIfTaken(lockTaken);
            }
        }
        else
        {
            float val = worker.GetValueUnfinalized(req, applyPostProcess);
            worker.FinalizeValue(req, ref val, applyPostProcess);
            return val;
        }
    }
}

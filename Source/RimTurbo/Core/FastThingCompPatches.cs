using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace RimTurbo.Core;

public static class FastThingCompPatches
{
    private sealed class DefCompSchedule
    {
        public ThingDef Def;
        public Type InstanceType;
        public int ExpectedCompCount;
        public int ExpectedDefCompsVersion;
        public Type[] ExpectedCompTypes;
        public int[] TickIndices;
        public int[] TickIntervalIndices;
        public bool IsThingHolder;
        public bool UsesBaseThingWithCompsTick;
        public bool UsesBaseThingWithCompsInterval;
        public bool UsesBaseUpdateRateTicks;
        public bool UsesStandardIntervalClamp;
        public int MinIntervalRate;
        public int MaxIntervalRate;
    }

    private sealed class RuntimeCompListSchedule
    {
        public int SyncedVersion = -1;
        public DefCompSchedule Schedule;
    }

    private static DefCompSchedule[] _byDefIndex = new DefCompSchedule[16384];
    private static readonly object ByDefIndexLock = new();
    private static readonly DefCompSchedule[] ByDefShortHash = new DefCompSchedule[65536];
    private static readonly ConditionalWeakTable<List<ThingComp>, RuntimeCompListSchedule> RuntimeCompSchedules = new();
    private static readonly ConcurrentDictionary<Type, bool> CompOverridesTick = new();
    private static readonly ConcurrentDictionary<Type, bool> CompOverridesTickInterval = new();
    private static readonly ConcurrentDictionary<Type, (bool baseTick, bool baseInterval, bool baseRate, bool stdClamp, int minRate, int maxRate)> ThingTypeBaseTickInfo = new();

    private static MethodInfo _miThingWithCompsTick;
    private static MethodInfo _miThingWithCompsTickInterval;
    private static MethodInfo _miInitializeComps;
    private static MethodInfo _miThingWithCompsPostMake;
    private static MethodInfo _miGatherableCompTick;
    private static MethodInfo _miThingDoTick;
    private static MethodInfo _miBuildingDoorTick;
    private static MethodInfo _miBuildingDoorFreePassage;
    private static MethodInfo _miFireTick;
    private static MethodInfo _miFireTickInterval;
    private static MethodInfo _miThingUpdateRateTicks;
    private static MethodInfo _miThingMinTickIntervalRate;
    private static MethodInfo _miBuildingMinTickIntervalRate;
    private static MethodInfo _miThingMaxTickIntervalRate;
    private static MethodInfo _miThingUpdateRateTickOffset;
    private static MethodInfo _miAttachBaseCompTick;
    private static MethodInfo _miHoldingPlatformCompTick;
    private static MethodInfo _miEggLayerCompTick;
    private static MethodInfo _miWakeUpDormantCompTick;
    private static MethodInfo _miCanBeDormantCompTick;
    private static MethodInfo _miMechanoidCompTick;
    private static MethodInfo _miOverseerSubjectCompTick;
    private static MethodInfo _miHunterDroneCompTick;
    private static MethodInfo _miHunterDroneCompTickInterval;
    private static MethodInfo _miSentryDroneCompTickInterval;
    private static volatile bool _hasExtThingWithCompsTick;
    private static volatile bool _hasExtThingWithCompsTickInterval;
    private static volatile bool _hasExtInitializeComps;
    private static volatile bool _hasExtGatherableCompTick;
    private static volatile bool _hasExtIdlePawnCompTick;
    private static volatile bool _hasExtIdlePawnCompTickInterval;
    private static volatile bool _hasExtBuildingDoorTick;
    private static volatile bool _hasExtFireTick;
    private static volatile bool _hasExtThingUpdateRate;

    internal static bool HasExternalThingWithCompsTick => _hasExtThingWithCompsTick;
    internal static bool HasExternalThingWithCompsTickInterval => _hasExtThingWithCompsTickInterval;
    internal static bool HasExternalInitializeComps => _hasExtInitializeComps;
    internal static bool HasExternalThingUpdateRate => _hasExtThingUpdateRate;

    public static void RefreshExternalPatchFlags()
    {
        _hasExtThingWithCompsTick =
            ModCompatibility.HasExternalHarmonyPatch(_miThingWithCompsTick) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTick)));
        _hasExtThingWithCompsTickInterval =
            ModCompatibility.HasExternalHarmonyPatch(_miThingWithCompsTickInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTickInterval), new[] { typeof(int) }));
        _hasExtInitializeComps =
            ModCompatibility.HasExternalHarmonyPatch(_miInitializeComps) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingWithCompsPostMake);
        _hasExtGatherableCompTick =
            ModCompatibility.HasExternalHarmonyPatch(_miGatherableCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(RimWorld.CompHasGatherableBodyResource), "Active")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(RimWorld.CompMilkable), "Active")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(RimWorld.CompShearable), "Active")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Suspended))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.Suspended))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(RimWorld.PawnUtility), nameof(RimWorld.PawnUtility.BodyResourceGrowthSpeed)));
        _hasExtIdlePawnCompTick =
            _hasExtGatherableCompTick ||
            ModCompatibility.HasExternalHarmonyPatch(_miAttachBaseCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miHoldingPlatformCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miEggLayerCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWakeUpDormantCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miCanBeDormantCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMechanoidCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miOverseerSubjectCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miHunterDroneCompTick);
        _hasExtIdlePawnCompTickInterval =
            ModCompatibility.HasExternalHarmonyPatch(_miHunterDroneCompTickInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSentryDroneCompTickInterval);
        bool extDoTick = ModCompatibility.HasExternalHarmonyPatch(_miThingDoTick);
        _hasExtBuildingDoorTick =
            extDoTick ||
            ModCompatibility.HasExternalHarmonyPatch(_miBuildingDoorTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miBuildingDoorFreePassage);
        _hasExtFireTick =
            extDoTick ||
            ModCompatibility.HasExternalHarmonyPatch(_miFireTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFireTickInterval);
        _hasExtThingUpdateRate =
            ModCompatibility.HasExternalHarmonyPatch(_miThingUpdateRateTicks) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingMinTickIntervalRate) ||
            ModCompatibility.HasExternalHarmonyPatch(_miBuildingMinTickIntervalRate) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingMaxTickIntervalRate) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingUpdateRateTickOffset);
    }

    public static void Install(Harmony harmony)
    {
        _miThingWithCompsTick = AccessTools.Method(typeof(ThingWithComps), "Tick");
        _miThingWithCompsTickInterval = AccessTools.Method(typeof(ThingWithComps), "TickInterval", new[] { typeof(int) });
        _miInitializeComps = AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps));
        _miThingWithCompsPostMake = AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.PostMake));
        _miGatherableCompTick = AccessTools.Method(typeof(RimWorld.CompHasGatherableBodyResource), nameof(ThingComp.CompTick));
        _miThingDoTick = AccessTools.Method(typeof(Thing), "DoTick");
        _miBuildingDoorTick = AccessTools.Method(typeof(RimWorld.Building_Door), "Tick");
        _miBuildingDoorFreePassage = AccessTools.PropertyGetter(typeof(RimWorld.Building_Door), nameof(RimWorld.Building_Door.FreePassage));
        _miFireTick = AccessTools.Method(typeof(RimWorld.Fire), "Tick");
        _miFireTickInterval = AccessTools.Method(typeof(RimWorld.Fire), "TickInterval", new[] { typeof(int) });
        _miThingUpdateRateTicks = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.UpdateRateTicks));
        _miThingMinTickIntervalRate = AccessTools.PropertyGetter(typeof(Thing), "MinTickIntervalRate");
        _miBuildingMinTickIntervalRate = AccessTools.PropertyGetter(typeof(Building), "MinTickIntervalRate");
        _miThingMaxTickIntervalRate = AccessTools.PropertyGetter(typeof(Thing), "MaxTickIntervalRate");
        _miThingUpdateRateTickOffset = AccessTools.PropertyGetter(typeof(Thing), "UpdateRateTickOffset");
        _miAttachBaseCompTick = AccessTools.Method(typeof(CompAttachBase), nameof(ThingComp.CompTick));
        _miHoldingPlatformCompTick = AccessTools.Method(typeof(RimWorld.CompHoldingPlatformTarget), nameof(ThingComp.CompTick));
        _miEggLayerCompTick = AccessTools.Method(typeof(RimWorld.CompEggLayer), nameof(ThingComp.CompTick));
        _miWakeUpDormantCompTick = AccessTools.Method(typeof(RimWorld.CompWakeUpDormant), nameof(ThingComp.CompTick));
        _miCanBeDormantCompTick = AccessTools.Method(typeof(RimWorld.CompCanBeDormant), nameof(ThingComp.CompTick));
        _miMechanoidCompTick = AccessTools.Method(typeof(RimWorld.CompMechanoid), nameof(ThingComp.CompTick));
        _miOverseerSubjectCompTick = AccessTools.Method(typeof(RimWorld.CompOverseerSubject), nameof(ThingComp.CompTick));
        _miHunterDroneCompTick = AccessTools.Method(typeof(RimWorld.CompHunterDrone), nameof(ThingComp.CompTick));
        _miHunterDroneCompTickInterval = AccessTools.Method(typeof(RimWorld.CompHunterDrone), nameof(ThingComp.CompTickInterval), new[] { typeof(int) });
        _miSentryDroneCompTickInterval = AccessTools.Method(typeof(RimWorld.CompSentryDrone), nameof(ThingComp.CompTickInterval), new[] { typeof(int) });

        harmony.Patch(
            _miThingWithCompsTick,
            prefix: new HarmonyMethod(typeof(FastThingCompPatches), nameof(ThingWithCompsTickPrefix)) { priority = Priority.Last });

        harmony.Patch(
            _miThingWithCompsTickInterval,
            prefix: new HarmonyMethod(typeof(FastThingCompPatches), nameof(ThingWithCompsTickIntervalPrefix)) { priority = Priority.Last });

        RefreshExternalPatchFlags();
    }

    private static bool DoesCompOverrideTick(Type t)
    {
        if (t == typeof(ThingComp)) return false;
        return CompOverridesTick.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(ThingComp.CompTick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return m != null && m.DeclaringType != typeof(ThingComp);
        });
    }

    private static bool DoesCompOverrideTickInterval(Type t)
    {
        if (t == typeof(ThingComp)) return false;
        return CompOverridesTickInterval.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(ThingComp.CompTickInterval), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            return m != null && m.DeclaringType != typeof(ThingComp);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DefCompSchedule GetOrBuildSchedule(ThingWithComps instance, Type instType)
    {
        ThingDef def = instance.def;
        if (def == null) return null;

        List<ThingComp> rawComps = FieldAccess.ThingWithCompsList(instance);
        int count = rawComps?.Count ?? 0;

        ushort defIdx = def.index;
        ushort hash = def.shortHash;
        DefCompSchedule sched = null;
        if (defIdx != ushort.MaxValue)
        {
            DefCompSchedule[] byIdx = System.Threading.Volatile.Read(ref _byDefIndex);
            if (defIdx < byIdx.Length)
            {
                sched = System.Threading.Volatile.Read(ref byIdx[defIdx]);
            }
        }
        else if (hash != 0)
        {
            sched = System.Threading.Volatile.Read(ref ByDefShortHash[hash]);
        }
        else
        {
            return null;
        }

        int defCompsVer = def.comps != null ? FieldAccess.CompPropsListVersion(def.comps) : 0;
        if (sched != null && sched.ExpectedDefCompsVersion == defCompsVer)
        {
            if (!ReferenceEquals(sched.Def, def) ||
                !ReferenceEquals(sched.InstanceType, instType) ||
                sched.ExpectedCompCount != count)
            {
                return GetOrBuildRuntimeSchedule(def, instType, rawComps, count);
            }

            // Tier 1 (O(1), zero loop): verify list _version, first & last comp types
            if (count == 0)
            {
                return sched;
            }
            Type[] expTypes = sched.ExpectedCompTypes;
            if (!_hasExtInitializeComps &&
                FieldAccess.ThingCompListVersion(rawComps) == count &&
                ReferenceEquals(FieldAccess.ThingWithCompsByTypeLast(instance), rawComps[count - 1]) &&
                ReferenceEquals(rawComps[0]?.GetType(), expTypes[0]) &&
                (count <= 2 || ReferenceEquals(rawComps[count >> 1]?.GetType(), expTypes[count >> 1])))
            {
                return sched;
            }

            // Tier 2 (fallback when _version != count or _hasExtInitializeComps or compsByTypeLast differs):
            bool allMatch = true;
            for (int i = 0; i < expTypes.Length; i++)
            {
                if (!ReferenceEquals(rawComps[i]?.GetType(), expTypes[i]))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
            {
                return sched;
            }
            return GetOrBuildRuntimeSchedule(def, instType, rawComps, count);
        }

        return BuildCanonicalScheduleCold(def, defIdx, hash, instType, rawComps, count)
               ?? GetOrBuildRuntimeSchedule(def, instType, rawComps, count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DefCompSchedule GetOrBuildRuntimeSchedule(ThingDef def, Type instType, List<ThingComp> rawComps, int count)
    {
        if (rawComps == null || count <= 0) return null;
        int curVer = FieldAccess.ThingCompListVersion(rawComps);
        if (RuntimeCompSchedules.TryGetValue(rawComps, out RuntimeCompListSchedule box))
        {
            DefCompSchedule cached = box.Schedule;
            if (cached != null && box.SyncedVersion == curVer && cached.ExpectedCompCount == count && ReferenceEquals(cached.InstanceType, instType))
            {
                return cached;
            }
        }
        else
        {
            box = RuntimeCompSchedules.GetOrCreateValue(rawComps);
        }
        var tickIdx = new List<int>(count);
        var intervalIdx = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            ThingComp rc = rawComps[i];
            if (rc == null) return null;
            Type ct = rc.GetType();
            if (DoesCompOverrideTick(ct)) tickIdx.Add(i);
            if (DoesCompOverrideTickInterval(ct)) intervalIdx.Add(i);
        }
        var typeInfo = ThingTypeBaseTickInfo.GetOrAdd(instType, static t =>
        {
            MethodInfo m1 = t.GetMethod("Tick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            MethodInfo m2 = t.GetMethod("TickInterval", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            PropertyInfo pRate = t.GetProperty(nameof(Thing.UpdateRateTicks), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo pMin = t.GetProperty("MinTickIntervalRate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo pMax = t.GetProperty("MaxTickIntervalRate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            bool b1 = m1 != null && (m1.DeclaringType == typeof(ThingWithComps) || m1.DeclaringType == typeof(Entity));
            bool b2 = m2 != null && (m2.DeclaringType == typeof(ThingWithComps) || m2.DeclaringType == typeof(Entity));
            bool bRate = pRate?.GetMethod != null && pRate.GetMethod.DeclaringType == typeof(Thing);
            Type minDecl = pMin?.GetMethod?.DeclaringType;
            Type maxDecl = pMax?.GetMethod?.DeclaringType;
            bool stdMin = minDecl == typeof(Thing) || minDecl == typeof(Building);
            bool stdMax = maxDecl == typeof(Thing);
            int minR = minDecl == typeof(Building) ? 6 : 1;
            int maxR = 15;
            return (b1, b2, bRate, stdMin && stdMax, minR, maxR);
        });
        var built = new DefCompSchedule
        {
            Def = def,
            InstanceType = instType,
            ExpectedCompCount = count,
            TickIndices = tickIdx.Count == 0 ? Array.Empty<int>() : tickIdx.ToArray(),
            TickIntervalIndices = intervalIdx.Count == 0 ? Array.Empty<int>() : intervalIdx.ToArray(),
            IsThingHolder = typeof(IThingHolder).IsAssignableFrom(instType),
            UsesBaseThingWithCompsTick = typeInfo.baseTick,
            UsesBaseThingWithCompsInterval = typeInfo.baseInterval,
            UsesBaseUpdateRateTicks = typeInfo.baseRate,
            UsesStandardIntervalClamp = typeInfo.stdClamp,
            MinIntervalRate = typeInfo.minRate,
            MaxIntervalRate = typeInfo.maxRate
        };
        box.Schedule = built;
        System.Threading.Volatile.Write(ref box.SyncedVersion, curVer);
        return built;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DefCompSchedule BuildCanonicalScheduleCold(
        ThingDef def,
        ushort defIdx,
        ushort hash,
        Type instType,
        List<ThingComp> rawComps,
        int count)
    {
        // Build and publish DefCompSchedule ONLY for canonical (instType == def.thingClass, exact def.comps match).
        // NEVER overwrite a published slot on a mismatched Def or abnormal instType (prevents heap allocation thrashing!).
        if (!ReferenceEquals(instType, def.thingClass))
        {
            return null;
        }
        List<CompProperties> defComps = def.comps;
        int defCompCount = defComps?.Count ?? 0;
        if (count != defCompCount)
        {
            return null;
        }
        for (int i = 0; i < count; i++)
        {
            ThingComp rc = rawComps[i];
            if (rc == null || !ReferenceEquals(rc.GetType(), defComps[i]?.compClass))
            {
                return null;
            }
        }

        Type[] compTypes = count == 0 ? Array.Empty<Type>() : new Type[count];
        List<int> tickIdx = count == 0 ? null : new List<int>(count);
        List<int> intervalIdx = count == 0 ? null : new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            Type ct = rawComps[i].GetType();
            compTypes[i] = ct;
            if (DoesCompOverrideTick(ct)) tickIdx.Add(i);
            if (DoesCompOverrideTickInterval(ct)) intervalIdx.Add(i);
        }

        var typeInfo = ThingTypeBaseTickInfo.GetOrAdd(instType, static t =>
        {
            MethodInfo m1 = t.GetMethod("Tick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            MethodInfo m2 = t.GetMethod("TickInterval", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            PropertyInfo pRate = t.GetProperty(nameof(Thing.UpdateRateTicks), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo pMin = t.GetProperty("MinTickIntervalRate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo pMax = t.GetProperty("MaxTickIntervalRate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            bool b1 = m1 != null && (m1.DeclaringType == typeof(ThingWithComps) || m1.DeclaringType == typeof(Entity));
            bool b2 = m2 != null && (m2.DeclaringType == typeof(ThingWithComps) || m2.DeclaringType == typeof(Entity));
            bool bRate = pRate?.GetMethod != null && pRate.GetMethod.DeclaringType == typeof(Thing);
            Type minDecl = pMin?.GetMethod?.DeclaringType;
            Type maxDecl = pMax?.GetMethod?.DeclaringType;
            bool stdMin = minDecl == typeof(Thing) || minDecl == typeof(Building);
            bool stdMax = maxDecl == typeof(Thing);
            int minR = minDecl == typeof(Building) ? 6 : 1;
            int maxR = 15;
            return (b1, b2, bRate, stdMin && stdMax, minR, maxR);
        });

        var built = new DefCompSchedule
        {
            Def = def,
            InstanceType = instType,
            ExpectedCompCount = count,
            ExpectedDefCompsVersion = defComps != null ? FieldAccess.CompPropsListVersion(defComps) : 0,
            ExpectedCompTypes = compTypes,
            TickIndices = (tickIdx == null || tickIdx.Count == 0) ? Array.Empty<int>() : tickIdx.ToArray(),
            TickIntervalIndices = (intervalIdx == null || intervalIdx.Count == 0) ? Array.Empty<int>() : intervalIdx.ToArray(),
            IsThingHolder = typeof(IThingHolder).IsAssignableFrom(instType),
            UsesBaseThingWithCompsTick = typeInfo.baseTick,
            UsesBaseThingWithCompsInterval = typeInfo.baseInterval,
            UsesBaseUpdateRateTicks = typeInfo.baseRate,
            UsesStandardIntervalClamp = typeInfo.stdClamp,
            MinIntervalRate = typeInfo.minRate,
            MaxIntervalRate = typeInfo.maxRate
        };

        if (defIdx != ushort.MaxValue)
        {
            lock (ByDefIndexLock)
            {
                DefCompSchedule[] curArr = _byDefIndex;
                if (defIdx >= curArr.Length)
                {
                    int newLen = Math.Max((int)defIdx + 1024, curArr.Length * 2);
                    if (newLen > ushort.MaxValue) newLen = ushort.MaxValue;
                    var bigger = new DefCompSchedule[newLen];
                    Array.Copy(curArr, bigger, curArr.Length);
                    curArr = bigger;
                    System.Threading.Volatile.Write(ref _byDefIndex, curArr);
                }
                DefCompSchedule existing = curArr[defIdx];
                if (existing == null || (ReferenceEquals(existing.Def, def) && existing.ExpectedDefCompsVersion != built.ExpectedDefCompsVersion))
                {
                    System.Threading.Volatile.Write(ref curArr[defIdx], built);
                    return built;
                }
                return ReferenceEquals(existing.Def, def) ? existing : null;
            }
        }
        else
        {
            DefCompSchedule prev = System.Threading.Interlocked.CompareExchange(ref ByDefShortHash[hash], built, null);
            if (prev == null)
            {
                return built;
            }
            if (ReferenceEquals(prev.Def, def) && prev.ExpectedDefCompsVersion != built.ExpectedDefCompsVersion)
            {
                System.Threading.Volatile.Write(ref ByDefShortHash[hash], built);
                return built;
            }
            return ReferenceEquals(prev.Def, def) ? prev : null;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_UpdateRateTickOffset")]
    private static extern int CallUpdateRateTickOffset(Thing instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fullness")]
    private static extern ref float GatherableFullnessField(RimWorld.CompHasGatherableBodyResource instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_GatherResourcesIntervalDays")]
    private static extern int CallGatherResourcesIntervalDays(RimWorld.CompHasGatherableBodyResource instance);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsPawnCompIdleNow(ThingComp c, Pawn pawn, bool pawnSpawned)
    {
        if (_hasExtIdlePawnCompTick || c == null) return false;
        Type ct = c.GetType();
        if (ct == typeof(CompAttachBase))
        {
            var cab = (CompAttachBase)c;
            return cab.attachments == null || cab.attachments.Count == 0;
        }
        if (ct == typeof(RimWorld.CompHoldingPlatformTarget))
        {
            if (!pawnSpawned)
            {
                return ReferenceEquals(c.parent, pawn) && (pawn.ParentHolder == null || !pawn.SpawnedOrAnyParentSpawned);
            }
            var hpt = (RimWorld.CompHoldingPlatformTarget)c;
            return hpt.targetHolder == null &&
                   !hpt.isEscaping &&
                   (!Prefs.AdaptiveTrainingEnabled ||
                    pawn.Faction == RimWorld.Faction.OfPlayer ||
                    (!pawn.Downed && pawn.activity == null) ||
                    RimWorld.PlayerKnowledgeDatabase.IsComplete(RimWorld.ConceptDefOf.CapturingEntities) ||
                    !hpt.CanBeCaptured);
        }
        if (ct == typeof(RimWorld.CompEggLayer))
        {
            return !pawn.IsHashIntervalTick(2500);
        }
        if (ct == typeof(RimWorld.CompWakeUpDormant))
        {
            return !pawn.IsHashIntervalTick(250);
        }
        if (ct == typeof(RimWorld.CompOverseerSubject))
        {
            var cos = (RimWorld.CompOverseerSubject)c;
            return FieldAccess.CompOverseerEffect(cos) == null &&
                   (!pawnSpawned || !pawn.IsColonyMech || cos.State == RimWorld.OverseerSubjectState.Overseen);
        }
        if (ct == typeof(RimWorld.CompHunterDrone))
        {
            return !FieldAccess.CompHunterDroneWickStarted((RimWorld.CompHunterDrone)c);
        }
        if (c is RimWorld.CompCanBeDormant cbd)
        {
            if (cbd.wakeUpOnTick != int.MinValue) return false;
            // Vanilla CompCanBeDormant.CompTick calls TickRareWorker() (throwing SleepZ motes while !Awake) every 250 hash-interval ticks!
            if (!cbd.Awake && pawn.IsHashIntervalTick(250)) return false;
            if (ct == typeof(RimWorld.CompCanBeDormant)) return true;
            if (ct == typeof(RimWorld.CompMechanoid)) return !((RimWorld.CompMechanoid)c).Deactivated;
            return false;
        }
        if (ct == typeof(RimWorld.CompMilkable) || ct == typeof(RimWorld.CompShearable))
        {
            var gbr = (RimWorld.CompHasGatherableBodyResource)c;
            return pawn.Faction == null || gbr.Fullness >= 1f || (ct == typeof(RimWorld.CompMilkable) && ((RimWorld.CompMilkable)c).Props.milkFemaleOnly && pawn.gender != Gender.Female);
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsPawnIntervalCompIdleNow(ThingComp c, Pawn pawn, bool pawnSpawned, int delta)
    {
        if (_hasExtIdlePawnCompTickInterval || c == null) return false;
        Type ct = c.GetType();
        if (ct == typeof(RimWorld.CompHunterDrone))
        {
            return !pawnSpawned || pawn.Downed || !pawn.IsHashIntervalTick(30, delta);
        }
        if (ct == typeof(RimWorld.CompSentryDrone))
        {
            return !pawnSpawned || !pawn.IsHashIntervalTick(60, delta);
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWorkerSafeGatherableComp(ThingComp c)
    {
        if (_hasExtGatherableCompTick || c == null) return false;
        Type ct = c.GetType();
        return ct == typeof(RimWorld.CompShearable) || ct == typeof(RimWorld.CompMilkable);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void TickWorkerSafeGatherableCompsInline(Pawn pawn, float precomputedGrowthSpeed)
    {
        if (!pawn.Spawned || pawn.Faction == null || pawn.GetType() != typeof(Pawn)) return;
        List<ThingComp> comps = FieldAccess.ThingWithCompsList(pawn);
        if (comps == null) return;
        int count = comps.Count;
        for (int i = 0; i < count; i++)
        {
            ThingComp c = comps[i];
            if (!IsWorkerSafeGatherableComp(c)) continue;
            if (c is RimWorld.CompMilkable milk && milk.Props.milkFemaleOnly && pawn.gender != Gender.Female) continue;
            var gbr = (RimWorld.CompHasGatherableBodyResource)c;
            int days = CallGatherResourcesIntervalDays(gbr);
            if (days > 0)
            {
                float step = precomputedGrowthSpeed / (60000f * days);
                ref float full = ref GatherableFullnessField(gbr);
                full = UnityEngine.Mathf.Clamp01(full + step);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool PawnHasNoPerTickComps(Pawn pawn, out bool hasWorkerGatherableComp)
    {
        hasWorkerGatherableComp = false;
        List<ThingComp> comps = FieldAccess.ThingWithCompsList(pawn);
        int count = comps?.Count ?? 0;
        if (count == 0) return true;
        bool spawned = pawn.Spawned;
        DefCompSchedule sched = GetOrBuildSchedule(pawn, pawn.GetType());
        if (sched != null)
        {
            int[] indices = sched.TickIndices;
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                if ((uint)idx < (uint)count)
                {
                    ThingComp c = comps[idx];
                    if (IsPawnCompIdleNow(c, pawn, spawned)) continue;
                    if (IsWorkerSafeGatherableComp(c))
                    {
                        hasWorkerGatherableComp = true;
                        continue;
                    }
                    return false;
                }
            }
            return true;
        }
        for (int i = 0; i < count; i++)
        {
            ThingComp c = comps[i];
            if (c == null) continue;
            if (DoesCompOverrideTick(c.GetType()) && !IsPawnCompIdleNow(c, pawn, spawned))
            {
                if (IsWorkerSafeGatherableComp(c))
                {
                    hasWorkerGatherableComp = true;
                    continue;
                }
                return false;
            }
        }
        return true;
    }

    internal static bool DiagGetScheduleClampInfo(ThingWithComps twc, out bool usesStdClamp, out int minRate, out int maxRate, out bool hasIntervalOnly, out int tickOffset)
    {
        usesStdClamp = false;
        minRate = 0;
        maxRate = 0;
        hasIntervalOnly = false;
        tickOffset = 0;
        if (twc == null || twc.def == null) return false;
        DefCompSchedule sched = GetOrBuildSchedule(twc, twc.GetType());
        if (sched == null) return false;
        usesStdClamp = sched.UsesStandardIntervalClamp;
        minRate = sched.MinIntervalRate;
        maxRate = sched.MaxIntervalRate;
        hasIntervalOnly = sched.UsesBaseThingWithCompsTick && sched.TickIndices.Length == 0 && sched.TickIntervalIndices.Length > 0;
        tickOffset = CallUpdateRateTickOffset(twc);
        return true;
    }

    internal static bool TryFastSkipNonPawnNormalTick(Thing t)
    {
        if (ModCompatibility.MultiFloorSingleMapActive || _hasExtThingWithCompsTick || _hasExtThingWithCompsTickInterval) return false;
        if (t == null || t.def.tickerType != TickerType.Normal) return false;

        Type instType = t.GetType();
        if (instType == typeof(RimWorld.Building_Door))
        {
            if (_hasExtBuildingDoorTick) return false;
            RimWorld.Building_Door door = (RimWorld.Building_Door)t;
            if (!FieldAccess.DoorOpenInt(door) &&
                FieldAccess.DoorTicksSinceOpen(door) == 0 &&
                door.FreePassage == FieldAccess.DoorFreePassageCached(door) &&
                !door.IsHashIntervalTick(door.def.building.doorTempEqualizeIntervalClosed))
            {
                DefCompSchedule dSched = GetOrBuildSchedule(door, instType);
                if (dSched != null && !dSched.IsThingHolder && dSched.TickIndices.Length == 0 && dSched.TickIntervalIndices.Length == 0)
                {
                    FieldAccess.DoorTicksOpen(door) = 0;
                    return true;
                }
            }
            return false;
        }

        if (instType == typeof(RimWorld.Fire))
        {
            if (_hasExtFireTick) return false;
            RimWorld.Fire fire = (RimWorld.Fire)t;
            int nextFireDelta = FieldAccess.ThingTickDelta(fire) + 1;
            if (nextFireDelta < 15 && !GenTicks.IsTickInterval(CallUpdateRateTickOffset(fire), 15))
            {
                var sus = FieldAccess.FireSustainer(fire);
                if (sus != null && !sus.Ended) sus.Maintain();
                FieldAccess.ThingTickDelta(fire) = nextFireDelta;
                return true;
            }
            return false;
        }

        if (t is ThingWithComps twc)
        {
            DefCompSchedule sched = GetOrBuildSchedule(twc, instType);
            if (sched == null || sched.IsThingHolder) return false;
            if (sched.UsesBaseThingWithCompsTick && sched.TickIndices.Length == 0)
            {
                if (sched.UsesBaseThingWithCompsInterval && sched.TickIntervalIndices.Length == 0)
                {
                    return true; // Complete 0-op normal tick & interval!
                }

                // Has interval comps only — advance tickDelta inline using O(1) MapSpatialCache camera rect instead of CameraDriver.InViewOf!
                // Exact vanilla Thing.DoTick() clamp: Mathf.Min(Mathf.Max(UpdateRateTicks, MinTickIntervalRate), MaxTickIntervalRate) (Building MinTickIntervalRate == 6!).
                // Respect external UpdateRateTicks/MaxTickIntervalRate mods (e.g. Slower Pawn Tick Rate, RocketMan Time Dilation).
                if (!sched.UsesStandardIntervalClamp || _hasExtThingUpdateRate)
                {
                    return false;
                }
                int nextDelta = FieldAccess.ThingTickDelta(twc) + 1;
                int rate;
                if (!ModCompatibility.MultiFloorSingleMapActive && sched.UsesBaseUpdateRateTicks && twc.Spawned && twc.Map != null)
                {
                    MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(twc.Map);
                    rate = (mData != null && mData.IsCurrentDrawnMap && mData.PaddedCameraRect.Contains(twc.Position))
                        ? mData.CameraUpdateRate
                        : 15;
                }
                else
                {
                    rate = twc.UpdateRateTicks;
                }
                if (rate < sched.MinIntervalRate) rate = sched.MinIntervalRate;
                else if (rate > sched.MaxIntervalRate) rate = sched.MaxIntervalRate;

                if (nextDelta < rate && !GenTicks.IsTickInterval(CallUpdateRateTickOffset(twc), rate))
                {
                    FieldAccess.ThingTickDelta(twc) = nextDelta;
                    return true;
                }
            }
            return false;
        }

        if (t is IThingHolder) return false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void TickCompsInline(ThingWithComps instance)
    {
        List<ThingComp> comps = FieldAccess.ThingWithCompsList(instance);
        int count = comps?.Count ?? 0;
        if (count == 0) return;

        Pawn asPawn = instance as Pawn;
        bool pawnSpawned = asPawn != null && asPawn.Spawned;

        DefCompSchedule sched = GetOrBuildSchedule(instance, instance.GetType());
        if (sched != null)
        {
            int[] indices = sched.TickIndices;
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                if ((uint)idx < (uint)comps.Count)
                {
                    ThingComp c = comps[idx];
                    if (c == null) continue;
                    if (asPawn != null && IsPawnCompIdleNow(c, asPawn, pawnSpawned)) continue;
                    c.CompTick();
                }
            }
            return;
        }

        for (int i = 0; i < comps.Count; i++)
        {
            ThingComp c = comps[i];
            if (c == null) continue;
            if (DoesCompOverrideTick(c.GetType()))
            {
                if (asPawn != null && IsPawnCompIdleNow(c, asPawn, pawnSpawned)) continue;
                c.CompTick();
            }
        }
    }

    public static bool ThingWithCompsTickPrefix(ThingWithComps __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _hasExtThingWithCompsTick) return true;
        TickCompsInline(__instance);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool PawnHasNoIntervalComps(Pawn pawn, int delta = 1)
    {
        if (_hasExtThingWithCompsTickInterval) return false;
        List<ThingComp> comps = FieldAccess.ThingWithCompsList(pawn);
        int count = comps?.Count ?? 0;
        if (count == 0) return true;
        DefCompSchedule sched = GetOrBuildSchedule(pawn, pawn.GetType());
        if (sched != null)
        {
            int[] indices = sched.TickIntervalIndices;
            if (indices.Length == 0) return true;
            bool spawned = pawn.Spawned;
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                if ((uint)idx < (uint)count && !IsPawnIntervalCompIdleNow(comps[idx], pawn, spawned, delta))
                {
                    return false;
                }
            }
            return true;
        }
        bool pawnSpawned = pawn.Spawned;
        for (int i = 0; i < count; i++)
        {
            ThingComp c = comps[i];
            if (c == null) continue;
            if (DoesCompOverrideTickInterval(c.GetType()) && !IsPawnIntervalCompIdleNow(c, pawn, pawnSpawned, delta))
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void TickCompsIntervalInline(ThingWithComps instance, int delta)
    {
        List<ThingComp> comps = FieldAccess.ThingWithCompsList(instance);
        int count = comps?.Count ?? 0;
        if (count == 0) return;

        Pawn asPawn = instance as Pawn;
        bool pawnSpawned = asPawn != null && asPawn.Spawned;

        DefCompSchedule sched = GetOrBuildSchedule(instance, instance.GetType());
        if (sched != null)
        {
            int[] indices = sched.TickIntervalIndices;
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                if ((uint)idx < (uint)comps.Count)
                {
                    ThingComp c = comps[idx];
                    if (c == null) continue;
                    if (asPawn != null && IsPawnIntervalCompIdleNow(c, asPawn, pawnSpawned, delta)) continue;
                    c.CompTickInterval(delta);
                }
            }
            return;
        }

        for (int i = 0; i < comps.Count; i++)
        {
            ThingComp c = comps[i];
            if (c == null) continue;
            if (DoesCompOverrideTickInterval(c.GetType()))
            {
                if (asPawn != null && IsPawnIntervalCompIdleNow(c, asPawn, pawnSpawned, delta)) continue;
                c.CompTickInterval(delta);
            }
        }
    }

    public static bool ThingWithCompsTickIntervalPrefix(ThingWithComps __instance, int delta)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _hasExtThingWithCompsTickInterval) return true;
        TickCompsIntervalInline(__instance, delta);
        return false;
    }
}

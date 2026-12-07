using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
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

    private const byte PosNone = 0;
    private const byte PosGlowOnly = 1;
    private const byte PosRoomGlowOutdoors = 2;
    private const byte PosFullCell = 3;

    private struct SeqCacheSlot
    {
        public uint Seq; // Even = valid, Odd = writing
        public int ExpireTick;
        public int Ttl;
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

    private static readonly SeqCacheSlot[] L2 = new SeqCacheSlot[L2Size];
    private static readonly int[] ThingVersions = new int[VersionMask + 1];

    [ThreadStatic]
    private static LocalCacheSlot[] _tL1;

    private static byte[] _statPosKind;
    private static bool[] _statNeedsWorkerLock;
    private static bool[] _statUncacheable;
    private static volatile bool _metadataInitialized;
    private static readonly object MetadataLock = new();
    internal static readonly object SharedMutableStatLock = new();

    // Global epoch bumped on map reload / new game so stale thingIDNumbers never collide across saves
    private static ushort _globalEpoch = 1;
    private static ushort _envEpoch = 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void BumpEnvEpoch()
    {
        _envEpoch++;
        if (_envEpoch == 0) _envEpoch = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetThingVersion(Thing t) =>
        t != null ? (Volatile.Read(ref ThingVersions[t.thingIDNumber & VersionMask]) ^ _globalEpoch) : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsThingStatCachedInL2(Thing thing, StatDef stat, int ticksGame)
    {
        if (thing == null || stat == null) return true;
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

    public static void ResetAll()
    {
        _globalEpoch++;
        if (_globalEpoch == 0) _globalEpoch = 1;
        BumpEnvEpoch();
        Array.Clear(L2, 0, L2.Length);
        Array.Clear(ThingVersions, 0, ThingVersions.Length);
    }

    public static void ResetAllCachesGlobal()
    {
        ResetAll();
        OverlayAndSpeedPatches.ResetAll();
        FastPawnTickPatches.ResetAll();
        FastColonyThoughtCache.ResetAll();
        FastPathFinderPatches.ResetAll();
        FastWorkAndSearchPatches.ResetAll();
        MapSpatialCache.ResetAll();
        ParallelPreTickEngine.ResetAll();
        UI.ColonistBarGrouping.ResetAll();
    }

    public static void EnsureMetadataInitialized()
    {
        if (_metadataInitialized) return;
        lock (MetadataLock)
        {
            if (_metadataInitialized) return;
            List<StatDef> allStats = DefDatabase<StatDef>.AllDefsListForReading;
            int maxIdx = 0;
            for (int i = 0; i < allStats.Count; i++)
            {
                if (allStats[i].index > maxIdx) maxIdx = allStats[i].index;
            }
            int len = maxIdx + 16;
            byte[] posKind = new byte[len];
            bool[] needsLock = new bool[len];
            bool[] uncacheable = new bool[len];

            for (int i = 0; i < allStats.Count; i++)
            {
                StatDef s = allStats[i];
                int idx = s.index;
                if (idx < 0 || idx >= len) continue;

                StatWorker worker = s.Worker;
                bool hasGlow = false;
                bool hasRoomOrOutdoors = false;
                bool hasFullCell = s == StatDefOf.DeteriorationRate;

                if (worker != null)
                {
                    Type wt = worker.GetType();
                    if (HasMutableStaticCollection(wt))
                    {
                        needsLock[idx] = true;
                    }
                    if (worker is StatWorker_ContainmentStrength ||
                        worker is StatWorker_ColdContainmentBonus ||
                        worker is StatWorker_RoomReadingBonus ||
                        worker is StatWorker_Terror)
                    {
                        hasFullCell = true;
                    }
                }

                if (s.parts != null)
                {
                    for (int p = 0; p < s.parts.Count; p++)
                    {
                        StatPart part = s.parts[p];
                        if (part == null) continue;
                        Type pt = part.GetType();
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
                                ptName.Contains("Room", StringComparison.Ordinal) ||
                                ptName.Contains("Glow", StringComparison.Ordinal) ||
                                ptName.Contains("WorkTable", StringComparison.Ordinal) ||
                                ptName.Contains("Fertility", StringComparison.Ordinal) ||
                                ptName.Contains("Vacuum", StringComparison.Ordinal) ||
                                ptName.Contains("Nearby", StringComparison.Ordinal))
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

            _statPosKind = posKind;
            _statNeedsWorkerLock = needsLock;
            _statUncacheable = uncacheable;
            _metadataInitialized = true;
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
                    // Treat init-only ThoughtUtility style lists as safe only if readonly & Def list
                    if (f.IsInitOnly && ft.IsGenericType && typeof(Def).IsAssignableFrom(ft.GetGenericArguments()[0]))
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
        ushort ver = (ushort)(ThingVersions[tid & VersionMask] ^ _globalEpoch);

        ulong locHash = 0UL;
        byte[] posKinds = _statPosKind;
        if (posKinds != null && (uint)statIndex < (uint)posKinds.Length)
        {
            byte pk = posKinds[statIndex];
            if (pk != PosNone && thing.Spawned)
            {
                Map map = thing.Map;
                IntVec3 pos = thing.Position;
                if (map != null && (uint)pos.x < (uint)map.Size.x && (uint)pos.z < (uint)map.Size.z)
                {
                    if (pk == PosGlowOnly)
                    {
                        uint glowBits = BitConverter.SingleToUInt32Bits(map.glowGrid.GroundGlowAt(pos));
                        locHash = 0x100000000UL | glowBits;
                    }
                    else if (pk == PosRoomGlowOutdoors)
                    {
                        int roomId = map.regionGrid.GetValidRegionAt_NoRebuild(pos)?.Room?.ID ?? -1;
                        uint glowBits = BitConverter.SingleToUInt32Bits(map.glowGrid.GroundGlowAt(pos));
                        uint roofBit = map.roofGrid.Roofed(pos) ? 1u : 0u;
                        locHash = 0x200000000UL | (((ulong)(uint)(roomId & 0xFFFFFF) << 33) ^ ((ulong)roofBit << 32) ^ glowBits);
                    }
                    else
                    {
                        locHash = 0x40000000u | (uint)((pos.x & 0x1FF) | ((pos.z & 0x1FF) << 9) | ((map.Index & 0xFF) << 18));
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
        return k == 0 ? 1UL : k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BuildAbstractKey(Def def, Def stuffDef, int statIndex, bool applyPostProcess, ulong pawnAux)
    {
        ulong k = 0x8000000000000000UL;
        k ^= (uint)def.shortHash;
        k ^= ((ulong)(uint)(stuffDef?.shortHash ?? 0)) << 16;
        k ^= ((ulong)(ushort)statIndex) << 32;
        k ^= ((ulong)_globalEpoch) << 48;
        if (applyPostProcess) k ^= 0x0000400000000000UL;
        if (pawnAux != 0UL) k ^= (pawnAux * 0x94D049BB133111EBUL);
        return k;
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
        float v = slot.Value;
        Thread.MemoryBarrier();
        uint seq2 = Volatile.Read(ref slot.Seq);
        if (seq1 == seq2 && k == key && slotTtl > 0 && FieldAccess.IsTickValid(ticksGame, exp, slotTtl))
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
        // Best-effort atomic claim via odd sequence increment; if another thread is mid-write, skip L2 store safely!
        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) != 0u) return;
        if (Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) != cur) return;

        slot.Key = key;
        slot.Value = val;
        slot.ExpireTick = expireTick;
        slot.Ttl = ttl;
        Volatile.Write(ref slot.Seq, cur + 2u);
    }

    public static void Install(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(Thing), typeof(bool), typeof(int) }),
            prefix: new HarmonyMethod(typeof(FastStatCache), nameof(GetValueThingPrefix)));

        harmony.Patch(
            AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(StatRequest), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(FastStatCache), nameof(GetValueReqPrefix)));

        // Exact state-change & game-lifecycle invalidation hooks
        TryPatchInvalidation(harmony, typeof(HediffSet), nameof(HediffSet.DirtyCache), nameof(OnHediffDirty));
        TryPatchInvalidation(harmony, typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.Notify_CapacityLevelsDirty), nameof(OnCapacitiesDirty));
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
        TryPatchInvalidation(harmony, typeof(StatWorker), nameof(StatWorker.ClearCacheForThing), nameof(OnStatClearForThing));
        TryPatchInvalidation(harmony, typeof(StatWorker), nameof(StatWorker.TryClearCache), nameof(OnStatTryClearAll));
        MethodInfo setPowerOn = AccessTools.PropertySetter(typeof(CompPowerTrader), nameof(CompPowerTrader.PowerOn));
        if (setPowerOn != null)
        {
            harmony.Patch(setPowerOn,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(PowerOnPrefix)),
                postfix: new HarmonyMethod(typeof(FastStatCache), nameof(PowerOnPostfix)));
        }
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

        // Prevent concurrent worker threads from racing on PawnCapacitiesHandler's non-thread-safe CacheStatus.Caching state
        MethodInfo getCapLevel = AccessTools.Method(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.GetLevel));
        if (getCapLevel != null)
        {
            harmony.Patch(getCapLevel,
                prefix: new HarmonyMethod(typeof(FastStatCache), nameof(PawnCapacitiesGetLevelPrefix)),
                finalizer: new HarmonyMethod(typeof(FastStatCache), nameof(PawnCapacitiesGetLevelFinalizer)));
        }
    }

    public static void PawnCapacitiesGetLevelPrefix(PawnCapacitiesHandler __instance, out bool __state)
    {
        __state = false;
        if (ParallelPreTickEngine.InParallelPhase && __instance != null)
        {
            Monitor.Enter(__instance, ref __state);
        }
    }

    public static void PawnCapacitiesGetLevelFinalizer(PawnCapacitiesHandler __instance, bool __state)
    {
        if (__state)
        {
            Monitor.Exit(__instance);
        }
    }

    private static void TryPatchInvalidation(Harmony harmony, Type targetType, string methodName, string hookName)
    {
        MethodInfo m = AccessTools.Method(targetType, methodName);
        if (m != null)
        {
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(FastStatCache), hookName));
        }
    }

    public static void OnHediffDirty(HediffSet __instance) => BumpThingVersion(__instance?.pawn);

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

    public static void OnCompParentStateChanged(ThingComp __instance) => BumpThingVersion(__instance?.parent);

    public static void OnStatClearForThing(Thing thing) => BumpThingVersion(thing);

    public static void OnStatTryClearAll() => ResetAll();

    public static void PowerOnPrefix(CompPowerTrader __instance, out bool __state) => __state = __instance.PowerOn;

    public static void PowerOnPostfix(CompPowerTrader __instance, bool __state)
    {
        if (__instance != null && __instance.PowerOn != __state)
        {
            BumpThingVersion(__instance.parent);
        }
    }

    public static void OnClearCaches() => ResetAllCachesGlobal();

    public static void OnRoofChanged() => BumpEnvEpoch();

    public static void SkillLearnPrefix(SkillRecord __instance, out int __state) => __state = __instance.levelInt;

    public static void SkillLearnPostfix(SkillRecord __instance, int __state)
    {
        if (__instance.levelInt != __state)
        {
            BumpThingVersion(__instance.Pawn);
        }
    }

    public static bool GetValueThingPrefix(StatWorker __instance, Thing thing, bool applyPostProcess, int cacheStaleAfterTicks, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableStatCaching || thing == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        StatDef stat = FieldAccess.StatWorkerStat(__instance);
        if (stat == null) return true;
        if (stat.minifiedThingInherits && thing is MinifiedThing mt && mt.InnerThing != null)
        {
            thing = mt.InnerThing;
        }

        if (!_metadataInitialized) EnsureMetadataInitialized();
        int statIdx = stat.index;
        ushort curEpoch = _globalEpoch;
        ulong key = BuildThingKey(thing, statIdx, applyPostProcess, 0);

        LocalCacheSlot[] l1 = _tL1 ??= new LocalCacheSlot[L1Size];
        int l1Idx = HashSlot(key, L1Mask);
        ref LocalCacheSlot local = ref l1[l1Idx];
        if (local.Epoch == curEpoch && local.Key == key && local.Ttl > 0 && FieldAccess.IsTickValid(ticksGame, local.ExpireTick, local.Ttl))
        {
            __result = local.Value;
            return false;
        }

        int l2Idx = HashSlot(key, L2Mask);
        if (TryReadL2(l2Idx, key, ticksGame, out float cached, out int exp, out int l2Ttl) ||
            TryReadL2(l2Idx ^ 1, key, ticksGame, out cached, out exp, out l2Ttl))
        {
            local.Epoch = curEpoch;
            local.Key = key;
            local.Value = cached;
            local.ExpireTick = exp;
            local.Ttl = l2Ttl;
            __result = cached;
            return false;
        }

        float computed = EvaluateStatSafe(__instance, StatRequest.For(thing), applyPostProcess, statIdx);
        int ttl = stat.immutable ? 1000000 : (thing is Pawn ? 120 : 600);
        if (cacheStaleAfterTicks > ttl) ttl = cacheStaleAfterTicks;
        int expire = ticksGame + ttl;

        local.Epoch = curEpoch;
        local.Key = key;
        local.Value = computed;
        local.ExpireTick = expire;
        local.Ttl = ttl;

        // Place in L2 primary or secondary slot
        ref SeqCacheSlot pSlot = ref L2[l2Idx];
        int targetSlot = (!FieldAccess.IsTickValid(ticksGame, pSlot.ExpireTick, pSlot.Ttl)) ? l2Idx : (l2Idx ^ 1);
        WriteL2(targetSlot, key, computed, expire, ttl);

        __result = computed;
        return false;
    }

    public static bool GetValueReqPrefix(StatWorker __instance, StatRequest req, bool applyPostProcess, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableStatCaching)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        StatDef stat = FieldAccess.StatWorkerStat(__instance);
        if (stat == null || stat.immutable) return true;

        if (!_metadataInitialized) EnsureMetadataInitialized();
        int statIdx = stat.index;
        ushort curEpoch = _globalEpoch;
        Pawn reqPawn = req.Pawn;
        ulong pawnAux = reqPawn != null
            ? (((ulong)(uint)GetThingVersion(reqPawn) << 32) | (uint)reqPawn.thingIDNumber)
            : 0UL;

        ulong key;
        int ttl;
        if (req.HasThing)
        {
            Thing t = req.Thing;
            if (stat.minifiedThingInherits && t is MinifiedThing mt && mt.InnerThing != null)
            {
                t = mt.InnerThing;
            }
            key = BuildThingKey(t, statIdx, applyPostProcess, pawnAux);
            ttl = (t is Pawn || pawnAux != 0UL) ? 120 : 600;
        }
        else if (req.Def != null && req.QualityCategory == QualityCategory.Normal)
        {
            key = BuildAbstractKey(req.Def, req.StuffDef, statIdx, applyPostProcess, pawnAux);
            ttl = pawnAux != 0UL ? 60 : 2500;
        }
        else
        {
            return true;
        }

        LocalCacheSlot[] l1 = _tL1 ??= new LocalCacheSlot[L1Size];
        int l1Idx = HashSlot(key, L1Mask);
        ref LocalCacheSlot local = ref l1[l1Idx];
        if (local.Epoch == curEpoch && local.Key == key && local.Ttl > 0 && FieldAccess.IsTickValid(ticksGame, local.ExpireTick, local.Ttl))
        {
            __result = local.Value;
            return false;
        }

        int l2Idx = HashSlot(key, L2Mask);
        if (TryReadL2(l2Idx, key, ticksGame, out float cached, out int exp, out int l2Ttl) ||
            TryReadL2(l2Idx ^ 1, key, ticksGame, out cached, out exp, out l2Ttl))
        {
            local.Epoch = curEpoch;
            local.Key = key;
            local.Value = cached;
            local.ExpireTick = exp;
            local.Ttl = l2Ttl;
            __result = cached;
            return false;
        }

        float computed = EvaluateStatSafe(__instance, req, applyPostProcess, statIdx);
        int expire = ticksGame + ttl;

        local.Epoch = curEpoch;
        local.Key = key;
        local.Value = computed;
        local.ExpireTick = expire;
        local.Ttl = ttl;

        ref SeqCacheSlot pSlot = ref L2[l2Idx];
        int targetSlot = (!FieldAccess.IsTickValid(ticksGame, pSlot.ExpireTick, pSlot.Ttl)) ? l2Idx : (l2Idx ^ 1);
        WriteL2(targetSlot, key, computed, expire, ttl);

        __result = computed;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvaluateStatSafe(StatWorker worker, StatRequest req, bool applyPostProcess, int statIdx)
    {
        bool takeLock = _statNeedsWorkerLock != null &&
                        (uint)statIdx < (uint)_statNeedsWorkerLock.Length &&
                        _statNeedsWorkerLock[statIdx];

        if (takeLock)
        {
            // Single reentrant lock prevents both concurrent static-collection races AND nested AB-BA lock ordering deadlocks!
            lock (SharedMutableStatLock)
            {
                float val = worker.GetValueUnfinalized(req, applyPostProcess);
                worker.FinalizeValue(req, ref val, applyPostProcess);
                return val;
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

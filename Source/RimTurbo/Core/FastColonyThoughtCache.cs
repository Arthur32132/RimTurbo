using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimTurbo.Core;

public static class FastColonyThoughtCache
{
    private struct MapColonyStats
    {
        public Map Map;
        public int ValidUntilTick;
        public bool HasAnyNonAdultColonist;
        public Pawn FirstJoyousColonist;
        public Pawn SecondJoyousColonist;
        public int BedroomValidUntilTick;
        public Pawn BestBedroomOwner;
        public float BestBedroomScore;
        public Room BestBedroom;
        public Pawn SecondBedroomOwner;
        public float SecondBedroomScore;
        public Room SecondBedroom;
    }

    private struct SeqRoomSpaceSlot
    {
        public uint Seq;
        public int Epoch;
        public int ExpireTick;
        public float Value;
        public ulong Key;
    }

    private struct PreObserveSlot
    {
        public int PawnId;
        public int ValidTick;
        public int MapIndex;
        public IntVec3 Pos;
        public int ObserveEpoch;
        public int ObstacleEpoch;
        public int CandidateCount;
        public bool Overflow;
        public Thing[] Candidates;
    }

    private const int ObserveSlotMask = 0xFFFF;
    private static MapColonyStats[] _mapStats = new MapColonyStats[32];
    private static readonly ConcurrentDictionary<long, (float density, int expireTick)> VeneratedCache = new();
    private static readonly SeqRoomSpaceSlot[] RoomSpaceCache = new SeqRoomSpaceSlot[4096];
    private static readonly PreObserveSlot[] PreObserveCache = new PreObserveSlot[ObserveSlotMask + 1];
    private static PreObserveSlot[] _workerPreObserveSlots = new PreObserveSlot[512];
    private static System.Reflection.MethodInfo _miObserveSurrounding;
    private static System.Reflection.MethodInfo _miPawnGiveObservedThought;
    private static System.Reflection.MethodInfo _miPawnGiveObservedHistoryEvent;
    private static System.Reflection.MethodInfo _miChildrenWithMood;
    private static System.Reflection.MethodInfo _miJoyousPresence;
    private static System.Reflection.MethodInfo _miBedroomJealous;
    private static System.Reflection.MethodInfo _miVeneratedDensity;
    private static System.Reflection.MethodInfo _miMusicalInstrument;
    private static System.Reflection.MethodInfo _miRoomSize;
    private static volatile bool _extObserveSurrounding;
    private static volatile bool _extChildrenWithMood;
    private static volatile bool _extJoyousPresence;
    private static volatile bool _extBedroomJealous;
    private static volatile bool _extVeneratedDensity;
    private static volatile bool _extMusicalInstrument;
    private static volatile bool _extRoomSize;
    private static sbyte[] _defTerrorSourceState = new sbyte[16384];
    private static readonly object TerrorCacheLock = new();
    private static sbyte _anyStuffDefinesTerrorState; // 0 = unknown, 1 = yes, -1 = no

    internal static bool HasExternalRoomSizePatch => _extRoomSize;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool DefCanHaveTerrorSource(ThingDef def)
    {
        if (def == null) return false;
        if (FastStatCache.HasExternalStatWorkerPatch) return true;
        ushort idx = def.index;
        sbyte[] arr = _defTerrorSourceState;
        if ((uint)idx < (uint)arr.Length)
        {
            sbyte st = arr[idx];
            if (st != 0) return st > 0;
        }
        return ComputeDefCanHaveTerrorSourceSlow(def, idx);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ComputeDefCanHaveTerrorSourceSlow(ThingDef def, ushort idx)
    {
        bool canTerror = false;
        StatDef terrorStat = StatDefOf.TerrorSource;
        if (terrorStat != null)
        {
            if (def.StatBaseDefined(terrorStat) || (terrorStat.parts != null && terrorStat.parts.Count > 0))
            {
                canTerror = true;
            }
            else if (def.MadeFromStuff && AnyStuffDefinesTerrorSource(terrorStat))
            {
                canTerror = true;
            }
            else if (def.comps != null)
            {
                for (int i = 0; i < def.comps.Count; i++)
                {
                    System.Type cc = def.comps[i]?.compClass;
                    if (cc == null) continue;
                    var mOff = cc.GetMethod(nameof(ThingComp.GetStatOffset), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, new[] { typeof(StatDef) }, null);
                    if (mOff != null && mOff.DeclaringType != typeof(ThingComp))
                    {
                        canTerror = true;
                        break;
                    }
                }
            }
        }
        if (idx != ushort.MaxValue)
        {
            lock (TerrorCacheLock)
            {
                if (idx >= _defTerrorSourceState.Length)
                {
                    int newLen = System.Math.Min((int)ushort.MaxValue, System.Math.Max((int)idx + 1024, _defTerrorSourceState.Length * 2));
                    var bigger = new sbyte[newLen];
                    System.Array.Copy(_defTerrorSourceState, bigger, _defTerrorSourceState.Length);
                    System.Threading.Volatile.Write(ref _defTerrorSourceState, bigger);
                }
                _defTerrorSourceState[idx] = (sbyte)(canTerror ? 1 : -1);
            }
        }
        return canTerror;
    }

    private static bool AnyStuffDefinesTerrorSource(StatDef terrorStat)
    {
        sbyte st = _anyStuffDefinesTerrorState;
        if (st != 0) return st > 0;
        bool any = false;
        List<ThingDef> allDefs = DefDatabase<ThingDef>.AllDefsListForReading;
        for (int i = 0; i < allDefs.Count; i++)
        {
            ThingDef td = allDefs[i];
            if (td != null && td.IsStuff &&
                ((td.stuffProps?.statOffsets != null && td.stuffProps.statOffsets.StatListContains(terrorStat)) ||
                 (td.stuffProps?.statFactors != null && td.stuffProps.statFactors.StatListContains(terrorStat))))
            {
                any = true;
                break;
            }
        }
        _anyStuffDefinesTerrorState = (sbyte)(any ? 1 : -1);
        return any;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ObserveSlotOf(int id) => (int)(((uint)id * 2654435761u) >> 16);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "RoomCellCountSpaceCurve")]
    private static extern ref SimpleCurve GetRoomSpaceCurve(Need_RoomSize dummy);

    public static void RefreshExternalPatchFlags()
    {
        _extObserveSurrounding =
            ModCompatibility.HasExternalHarmonyPatch(_miObserveSurrounding) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPawnGiveObservedThought) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPawnGiveObservedHistoryEvent) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(TerrorUtility), nameof(TerrorUtility.TryCreateTerrorThought))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(TerrorUtility), nameof(TerrorUtility.RemoveAllTerrorThoughts))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(TerrorUtility), "TakeTopTerrorThoughts"));
        _extChildrenWithMood = ModCompatibility.HasExternalHarmonyPatch(_miChildrenWithMood);
        _extJoyousPresence = ModCompatibility.HasExternalHarmonyPatch(_miJoyousPresence);
        _extBedroomJealous = ModCompatibility.HasExternalHarmonyPatch(_miBedroomJealous);
        _extVeneratedDensity = ModCompatibility.HasExternalHarmonyPatch(_miVeneratedDensity);
        _extMusicalInstrument = ModCompatibility.HasExternalHarmonyPatch(_miMusicalInstrument);
        _extRoomSize = ModCompatibility.HasExternalHarmonyPatch(_miRoomSize);
        lock (TerrorCacheLock)
        {
            System.Array.Clear(_defTerrorSourceState, 0, _defTerrorSourceState.Length);
            _anyStuffDefinesTerrorState = 0;
        }
    }

    public static void ResetAll()
    {
        System.Array.Clear(_mapStats, 0, _mapStats.Length);
        System.Array.Clear(RoomSpaceCache, 0, RoomSpaceCache.Length);
        System.Array.Clear(PreObserveCache, 0, PreObserveCache.Length);
        System.Array.Clear(_workerPreObserveSlots, 0, _workerPreObserveSlots.Length);
        VeneratedCache.Clear();
        lock (TerrorCacheLock)
        {
            System.Array.Clear(_defTerrorSourceState, 0, _defTerrorSourceState.Length);
            _anyStuffDefinesTerrorState = 0;
        }
    }

    public static void RemoveMap(Map map)
    {
        if (map == null) return;
        int mapIdx = map.Index;
        for (int i = 0; i < _mapStats.Length; i++)
        {
            if (_mapStats[i].Map == map || (mapIdx >= 0 && i == mapIdx))
            {
                _mapStats[i] = default;
            }
        }
        System.Array.Clear(RoomSpaceCache, 0, RoomSpaceCache.Length);
        System.Array.Clear(PreObserveCache, 0, PreObserveCache.Length);
        System.Array.Clear(_workerPreObserveSlots, 0, _workerPreObserveSlots.Length);
        VeneratedCache.Clear();
    }

    public static void ReindexSurvivingMaps()
    {
        List<MapColonyStats> survivors = null;
        int maxIdx = -1;
        for (int i = 0; i < _mapStats.Length; i++)
        {
            MapColonyStats st = _mapStats[i];
            if (st.Map == null) continue;
            int newIdx = st.Map.Index;
            if (newIdx >= 0)
            {
                survivors ??= new List<MapColonyStats>(4);
                survivors.Add(st);
                if (newIdx > maxIdx) maxIdx = newIdx;
            }
        }
        if (maxIdx >= _mapStats.Length)
        {
            System.Array.Resize(ref _mapStats, System.Math.Max(maxIdx + 16, _mapStats.Length * 2));
        }
        System.Array.Clear(_mapStats, 0, _mapStats.Length);
        if (survivors != null)
        {
            for (int i = 0; i < survivors.Count; i++)
            {
                MapColonyStats st = survivors[i];
                int newIdx = st.Map.Index;
                if ((uint)newIdx < (uint)_mapStats.Length)
                {
                    _mapStats[newIdx] = st;
                }
            }
        }
        System.Array.Clear(RoomSpaceCache, 0, RoomSpaceCache.Length);
        System.Array.Clear(PreObserveCache, 0, PreObserveCache.Length);
        System.Array.Clear(_workerPreObserveSlots, 0, _workerPreObserveSlots.Length);
        VeneratedCache.Clear();
    }

    internal static bool DiagHasNoPreObserveRefs()
    {
        for (int i = 0; i < PreObserveCache.Length; i++)
        {
            if (PreObserveCache[i].Candidates != null || PreObserveCache[i].PawnId != 0) return false;
        }
        for (int i = 0; i < _workerPreObserveSlots.Length; i++)
        {
            if (_workerPreObserveSlots[i].Candidates != null || _workerPreObserveSlots[i].PawnId != 0) return false;
        }
        return true;
    }

    public static void Install(Harmony harmony)
    {
        // 1. ThoughtWorker_YoungstersMoodBase (YoungstersHappy + YoungstersSad = 200x O(N) scans per 150 ticks!)
        _miChildrenWithMood = AccessTools.Method(typeof(ThoughtWorker_YoungstersMoodBase), "ChildrenWithMoodInColony");
        if (_miChildrenWithMood != null)
        {
            harmony.Patch(_miChildrenWithMood, prefix: new HarmonyMethod(typeof(FastColonyThoughtCache), nameof(ChildrenWithMoodPrefix)) { priority = Priority.Last });
        }

        // 2. ThoughtWorker_JoyousPresence (100x O(N) trait scans per 150 ticks!)
        _miJoyousPresence = AccessTools.Method(typeof(ThoughtWorker_JoyousPresence), "CurrentStateInternal");
        if (_miJoyousPresence != null)
        {
            harmony.Patch(_miJoyousPresence, prefix: new HarmonyMethod(typeof(FastColonyThoughtCache), nameof(JoyousPresencePrefix)) { priority = Priority.Last });
        }

        // 3. ThoughtWorker_BedroomJealous (only scans rooms when a Jealous colonist actually queries it!)
        _miBedroomJealous = AccessTools.Method(typeof(ThoughtWorker_BedroomJealous), "CurrentStateInternal");
        if (_miBedroomJealous != null)
        {
            harmony.Patch(_miBedroomJealous, prefix: new HarmonyMethod(typeof(FastColonyThoughtCache), nameof(BedroomJealousPrefix)) { priority = Priority.Last });
        }

        // 4. PawnUtility.PlayerVeneratedAnimalBodySizePerCapitaOnMapOrCaravan (100x O(N) pawn scans per 150 ticks!)
        _miVeneratedDensity = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.PlayerVeneratedAnimalBodySizePerCapitaOnMapOrCaravan));
        if (_miVeneratedDensity != null)
        {
            harmony.Patch(_miVeneratedDensity,
                prefix: new HarmonyMethod(typeof(FastColonyThoughtCache), nameof(VeneratedDensityPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastColonyThoughtCache), nameof(VeneratedDensityPostfix)) { priority = Priority.Last });
        }

        // 5. PawnObserver.ObserveSurroundingThings fast 89-cell radial scan (eliminates RegionTraverser + LOS/TerrorSource on walls/beds/normal pawns!)
        _miObserveSurrounding = AccessTools.Method(typeof(PawnObserver), "ObserveSurroundingThings");
        _miPawnGiveObservedThought = AccessTools.Method(typeof(Pawn), nameof(Pawn.GiveObservedThought));
        _miPawnGiveObservedHistoryEvent = AccessTools.Method(typeof(Pawn), nameof(Pawn.GiveObservedHistoryEvent));
        if (_miObserveSurrounding != null)
        {
            harmony.Patch(_miObserveSurrounding, prefix: new HarmonyMethod(typeof(FastColonyThoughtCache), nameof(ObserveSurroundingThingsPrefix)) { priority = Priority.Last });
        }

        // 6. ThoughtWorker_MusicalInstrumentListening O(1) skip when map has 0 spawned musical instruments (eliminates 3 ClosestThingReachable calls per pawn!)
        _miMusicalInstrument = AccessTools.Method(typeof(ThoughtWorker_MusicalInstrumentListeningBase), "CurrentStateInternal");
        if (_miMusicalInstrument != null)
        {
            harmony.Patch(_miMusicalInstrument, prefix: new HarmonyMethod(typeof(FastColonyThoughtCache), nameof(MusicalInstrumentListeningPrefix)) { priority = Priority.Last });
        }

        // 7. Need_RoomSize.SpacePerceptibleNow single-rebuild + 100-cell curve-ceiling stop + ObstacleEpoch cell cache
        // (eliminates ~150,000 RegionAndRoomQuery.GetRoom -> TryRebuildDirtyRegionsAndRooms calls per 1500 ticks!)
        _miRoomSize = AccessTools.Method(typeof(Need_RoomSize), nameof(Need_RoomSize.SpacePerceptibleNow));
        if (_miRoomSize != null)
        {
            harmony.Patch(_miRoomSize, prefix: new HarmonyMethod(typeof(FastColonyThoughtCache), nameof(SpacePerceptibleNowPrefix)) { priority = Priority.Last });
        }

        RefreshExternalPatchFlags();
    }

    public static bool SpacePerceptibleNowPrefix(Need_RoomSize __instance, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableRoomAndGlowFastPath || ModCompatibility.MultiFloorSingleMapActive || _extRoomSize || __instance == null)
        {
            return true;
        }

        Pawn pawn = FieldAccess.NeedPawn(__instance);
        if (pawn == null || !pawn.Spawned || pawn.Map == null)
        {
            __result = 1f;
            return false;
        }

        if (!ParallelPreTickEngine.InParallelPhase && !ParallelPreTickEngine.ShouldDeferToMainThread && UnityData.IsInMainThread)
        {
            pawn.Map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        }
        bool hasTick = FieldAccess.TryGetPlayingTicks(out int ticksGame);
        __result = ComputeSpacePerceptibleThreadSafe(pawn, hasTick ? ticksGame : -1);
        return false;
    }

    internal static float ComputeSpacePerceptibleThreadSafe(Pawn pawn, int ticksGame)
    {
        if (pawn == null || !pawn.Spawned) return 1f;
        Map map = pawn.Map;
        if (map == null) return 1f;
        IntVec3 pos = pawn.Position;

        RegionGrid regionGrid = map.regionGrid;
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;

        Room r0 = ((uint)pos.x < (uint)sizeX && (uint)pos.z < (uint)sizeZ)
            ? regionGrid.GetValidRegionAt_NoRebuild(pos)?.District?.Room
            : null;
        if (r0 != null && r0.PsychologicallyOutdoors)
        {
            return 1f;
        }

        MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
        ulong key = ((ulong)(uint)(pos.x & 0x3FF)) |
                    ((ulong)(uint)(pos.z & 0x3FF) << 10) |
                    ((ulong)(byte)map.Index << 20) |
                    0x200000000UL;
        int spaceEpoch = mData != null ? (mData.ObstacleEpoch + FastStatCache.CurrentEnvEpoch * 40503) : 0;
        int slotIdx = (int)(((key * 0x9E3779B97F4A7C15UL) >> 52) & 4095);
        if (ticksGame >= 0 && mData != null)
        {
            ref SeqRoomSpaceSlot cSlot = ref RoomSpaceCache[slotIdx];
            uint seq1 = System.Threading.Volatile.Read(ref cSlot.Seq);
            if ((seq1 & 1u) == 0u)
            {
                ulong k = cSlot.Key;
                int ep = cSlot.Epoch;
                int exp = cSlot.ExpireTick;
                float cachedVal = cSlot.Value;
                if (!System.Runtime.Intrinsics.X86.X86Base.IsSupported)
                {
                    System.Threading.Thread.MemoryBarrier();
                }
                uint seq2 = System.Threading.Volatile.Read(ref cSlot.Seq);
                if (seq1 == seq2 && k == key && ep == spaceEpoch && FieldAccess.IsTickValid(ticksGame, exp, 180))
                {
                    return cachedVal;
                }
            }
        }

        // Collect up to 5 candidate rooms around pawn (exact match to vanilla tempScanRooms)
        Room s0 = r0, s1 = null, s2 = null, s3 = null, s4 = null;
        int sCount = r0 != null ? 1 : 0;
        IntVec3[] radial = GenRadial.RadialPattern;

        for (int i = 1; i < 5; i++)
        {
            IntVec3 adj = pos + radial[i];
            if ((uint)adj.x >= (uint)sizeX || (uint)adj.z >= (uint)sizeZ) continue;
            Room r = regionGrid.GetValidRegionAt_NoRebuild(adj)?.District?.Room;
            if (r != null && !r.IsDoorway && !r.PsychologicallyOutdoors &&
                r != s0 && r != s1 && r != s2 && r != s3)
            {
                switch (sCount)
                {
                    case 0: s0 = r; break;
                    case 1: s1 = r; break;
                    case 2: s2 = r; break;
                    case 3: s3 = r; break;
                    default: s4 = r; break;
                }
                sCount++;
            }
        }

        float val;
        if (sCount == 0)
        {
            val = GetRoomSpaceCurve(null).Evaluate(0f);
        }
        else
        {
            int count = 0;
            int sampleMax = Need_RoomSize.SampleNumCells;
            if (sCount == 1)
            {
                for (int j = 0; j < sampleMax; j++)
                {
                    IntVec3 loc = pos + radial[j];
                    if ((uint)loc.x >= (uint)sizeX || (uint)loc.z >= (uint)sizeZ) continue;
                    if (regionGrid.GetValidRegionAt_NoRebuild(loc)?.District?.Room == s0)
                    {
                        if (++count >= 100) break; // Curve reaches 1.0 ceiling at 100 cells!
                    }
                }
            }
            else
            {
                for (int j = 0; j < sampleMax; j++)
                {
                    IntVec3 loc = pos + radial[j];
                    if ((uint)loc.x >= (uint)sizeX || (uint)loc.z >= (uint)sizeZ) continue;
                    Room lr = regionGrid.GetValidRegionAt_NoRebuild(loc)?.District?.Room;
                    if (lr != null && (lr == s0 || lr == s1 || lr == s2 || lr == s3 || lr == s4))
                    {
                        if (++count >= 100) break;
                    }
                }
            }
            val = count >= 100 ? 1f : GetRoomSpaceCurve(null).Evaluate(count);
        }

        if (ticksGame >= 0 && mData != null)
        {
            ref SeqRoomSpaceSlot cSlot = ref RoomSpaceCache[slotIdx];
            uint cur = System.Threading.Volatile.Read(ref cSlot.Seq);
            if ((cur & 1u) == 0u && System.Threading.Interlocked.CompareExchange(ref cSlot.Seq, cur + 1u, cur) == cur)
            {
                cSlot.Key = key;
                cSlot.Epoch = spaceEpoch;
                cSlot.ExpireTick = ticksGame + 180;
                cSlot.Value = val;
                System.Threading.Volatile.Write(ref cSlot.Seq, cur + 2u);
            }
        }

        return val;
    }

    public static bool MusicalInstrumentListeningPrefix(Pawn p, ref ThoughtState __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extMusicalInstrument || p == null)
        {
            return true;
        }
        Map map = p.MapHeld;
        if (map == null || map.listerThings.ThingsInGroup(ThingRequestGroup.MusicalInstrument).Count == 0)
        {
            __result = ThoughtState.Inactive;
            return false;
        }
        return true;
    }

    private static readonly int NumCellsObserve = GenRadial.NumCellsInRadius(5f);
    [System.ThreadStatic]
    private static Region[] _tObserveBfsQueue;
    [System.ThreadStatic]
    private static HashSet<int> _tObserveReachableRegionIds;

    private static HashSet<int> CollectLocalObserveRegionIds(Region startReg, IntVec3 root)
    {
        HashSet<int> visited = _tObserveReachableRegionIds ??= new HashSet<int>(32);
        visited.Clear();
        if (startReg == null) return visited;

        Region[] queue = _tObserveBfsQueue ??= new Region[128];
        int head = 0, tail = 0;
        visited.Add(startReg.id);
        queue[tail++] = startReg;

        while (head < tail)
        {
            Region cur = queue[head++];
            List<RegionLink> links = cur.links;
            for (int i = 0; i < links.Count; i++)
            {
                Region next = links[i].GetOtherRegion(cur);
                if (next == null || (next.type & RegionType.Set_Passable) == 0) continue;
                if (!visited.Contains(next.id) && root.InHorDistOf(next.extentsClose.ClosestCellTo(root), 5f))
                {
                    visited.Add(next.id);
                    if (tail >= queue.Length)
                    {
                        System.Array.Resize(ref queue, queue.Length * 2);
                        _tObserveBfsQueue = queue;
                    }
                    queue[tail++] = next;
                }
            }
        }
        return visited;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsItemInObservedRegions(Thing item, Map map, RegionGrid rGrid, HashSet<int> visitedIds)
    {
        if (visitedIds.Count == 0) return false;
        Region reg = rGrid.GetValidRegionAt_NoRebuild(item.Position);
        if (reg != null && visitedIds.Contains(reg.id)) return true;

        // Match vanilla RegionListersUpdater.GetTouchableRegions unconditionally (CanRegisterInAdjacentRegions is always true)
        CellRect occ = item.OccupiedRect();
        CellRect rect = occ.ExpandedBy(1);
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        for (int z = rect.minZ; z <= rect.maxZ; z++)
        {
            if ((uint)z >= (uint)sizeZ) continue;
            for (int x = rect.minX; x <= rect.maxX; x++)
            {
                if ((uint)x >= (uint)sizeX) continue;
                IntVec3 cell = new IntVec3(x, 0, z);
                Region adjReg = rGrid.GetValidRegionAt_NoRebuild(cell);
                if (adjReg != null && visitedIds.Contains(adjReg.id) &&
                    (occ.Contains(cell) ||
                     ReachabilityImmediate.CanReachImmediate(cell, item, map, Verse.AI.PathEndMode.Touch, null)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static void EnsureWorkerPreObserveCapacity(int count)
    {
        if (_workerPreObserveSlots.Length < count)
        {
            System.Array.Resize(ref _workerPreObserveSlots, System.Math.Max(count * 2, 1024));
        }
    }

    internal static void PublishWorkerPreObserve(int count, int ticksGame)
    {
        PreObserveSlot[] src = _workerPreObserveSlots;
        int limit = System.Math.Min(count, src.Length);
        for (int i = 0; i < limit; i++)
        {
            ref PreObserveSlot wSlot = ref src[i];
            if (wSlot.ValidTick == ticksGame && wSlot.PawnId != 0)
            {
                PreObserveCache[ObserveSlotOf(wSlot.PawnId)] = wSlot;
                wSlot.PawnId = 0;
                wSlot.ValidTick = -1;
            }
        }
    }

    internal static void PreObserveOnWorker(Pawn pawn, int ticksGame, int workerItemIndex)
    {
        if (_extObserveSurrounding || ModCompatibility.MultiFloorSingleMapActive || pawn == null || !pawn.Spawned || pawn.IsSlave) return;
        PawnObserver obs = pawn.needs?.mood?.observer;
        if (obs == null || FieldAccess.ObserverIntervalsUntilObserve(obs) > 1) return;
        if (!pawn.Awake() || PawnUtility.IsBiologicallyOrArtificiallyBlind(pawn)) return;

        Map map = pawn.Map;
        if (map == null || map.regionAndRoomUpdater.AnythingToRebuild) return;
        MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
        if (mData == null || mData.PreparedTick != ticksGame || mData.HasChimera) return;
        if ((uint)workerItemIndex >= (uint)_workerPreObserveSlots.Length) return;

        IntVec3 root = pawn.Position;
        IntVec3[] radial = GenRadial.RadialPattern;
        CellIndices cellIndices = map.cellIndices;
        ThingGrid thingGrid = map.thingGrid;
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;

        ref PreObserveSlot slot = ref _workerPreObserveSlots[workerItemIndex];
        int candCount = 0;
        bool overflow = false;

        for (int i = 0; i < NumCellsObserve; i++)
        {
            IntVec3 c = root + radial[i];
            if ((uint)c.x >= (uint)sizeX || (uint)c.z >= (uint)sizeZ) continue;

            List<Thing> list = thingGrid.ThingsListAtFast(cellIndices.CellToIndex(c));
            int lCount = list.Count;
            for (int j = 0; j < lCount; j++)
            {
                Thing item = list[j];
                if (item == null || item.Position != c) continue;
                if (item is not Corpse &&
                    !(item.def.IsBuildingArtificial && item is IObservedThoughtGiver) &&
                    !(item is Pawn op && op.GetType() != typeof(Pawn) && item is IObservedThoughtGiver))
                {
                    continue;
                }
                if (!GenSight.LineOfSight(c, root, map, skipFirstCell: true)) continue;

                if (slot.Candidates == null) slot.Candidates = new Thing[16];
                if (candCount < slot.Candidates.Length)
                {
                    slot.Candidates[candCount++] = item;
                }
                else
                {
                    overflow = true;
                    break;
                }
            }
            if (overflow) break;
        }
        if (slot.Candidates != null && candCount < slot.Candidates.Length)
        {
            System.Array.Clear(slot.Candidates, candCount, slot.Candidates.Length - candCount);
        }

        slot.PawnId = pawn.thingIDNumber;
        slot.MapIndex = map.Index;
        slot.Pos = root;
        slot.ObserveEpoch = mData.ObserveEpoch;
        slot.ObstacleEpoch = mData.ObstacleEpoch;
        slot.CandidateCount = candCount;
        slot.Overflow = overflow;
        slot.ValidTick = ticksGame;
    }

    public static bool ObserveSurroundingThingsPrefix(PawnObserver __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || ModCompatibility.MultiFloorSingleMapActive || _extObserveSurrounding || __instance == null)
        {
            return true;
        }

        Pawn pawn = FieldAccess.ObserverPawn(__instance);
        if (pawn == null || !pawn.Spawned || pawn.Map == null)
        {
            return false;
        }

        List<Thought_MemoryObservationTerror> terrorThoughts = FieldAccess.ObserverTerrorThoughts(__instance);
        if (pawn.IsSlave || HasAnyTerrorMemory(pawn))
        {
            TerrorUtility.RemoveAllTerrorThoughts(pawn);
        }
        terrorThoughts.Clear();

        if (PawnUtility.IsBiologicallyOrArtificiallyBlind(pawn) || !pawn.Awake() || pawn.needs?.mood == null)
        {
            return false;
        }

        Map map = pawn.Map;
        IntVec3 root = pawn.Position;
        bool checkTerror = ModsConfig.IdeologyActive && pawn.IsSlave;

        // Consume worker-core pre-scanned observation candidates in O(1) when valid!
        if (!checkTerror && FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
            if (mData != null && !mData.HasChimera)
            {
                ref PreObserveSlot pre = ref PreObserveCache[ObserveSlotOf(pawn.thingIDNumber)];
                if (pre.PawnId == pawn.thingIDNumber &&
                    pre.ValidTick == ticksGame &&
                    pre.MapIndex == map.Index &&
                    pre.Pos == root &&
                    pre.ObserveEpoch == mData.ObserveEpoch &&
                    pre.ObstacleEpoch == mData.ObstacleEpoch &&
                    !pre.Overflow)
                {
                    int cCount = pre.CandidateCount;
                    if (cCount == 0)
                    {
                        return false;
                    }
                    bool preRegionsPrepared = false;
                    RegionGrid rGridPre = null;
                    Region startRegPre = null;
                    HashSet<int> localRegsPre = null;
                    Thing[] cands = pre.Candidates;
                    for (int i = 0; i < cCount; i++)
                    {
                        Thing item = cands[i];
                        if (item == null || !item.Spawned || item.Map != map) continue;
                        if (!preRegionsPrepared)
                        {
                            preRegionsPrepared = true;
                            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                            rGridPre = map.regionGrid;
                            startRegPre = root.GetRegion(map, RegionType.Set_Passable);
                            if (startRegPre == null)
                            {
                                return false;
                            }
                        }
                        if (rGridPre.GetValidRegionAt_NoRebuild(item.Position) != startRegPre)
                        {
                            localRegsPre ??= CollectLocalObserveRegionIds(startRegPre, root);
                            if (!IsItemInObservedRegions(item, map, rGridPre, localRegsPre))
                            {
                                continue;
                            }
                        }
                        if (item is IObservedThoughtGiver giver)
                        {
                            Thought_Memory mem = giver.GiveObservedThought(pawn);
                            if (mem != null)
                            {
                                pawn.needs.mood.thoughts.memories.TryGainMemory(mem);
                            }
                            HistoryEventDef hevDef = giver.GiveObservedHistoryEvent(pawn);
                            if (hevDef != null)
                            {
                                HistoryEvent historyEvent = new HistoryEvent(hevDef, pawn.Named(HistoryEventArgsNames.Doer), item.Named(HistoryEventArgsNames.Subject));
                                Find.HistoryEventsManager.RecordEvent(historyEvent);
                            }
                        }
                    }
                    return false;
                }
            }
        }

        bool regionsPrepared = false;
        RegionGrid regionGrid = null;
        Region startReg = null;
        HashSet<int> localRegs = null;
        bool anomalyActive = ModsConfig.AnomalyActive;

        IntVec3[] radial = GenRadial.RadialPattern;
        CellIndices cellIndices = map.cellIndices;
        ThingGrid thingGrid = map.thingGrid;
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;

        for (int i = 0; i < NumCellsObserve; i++)
        {
            IntVec3 c = root + radial[i];
            if ((uint)c.x >= (uint)sizeX || (uint)c.z >= (uint)sizeZ) continue;

            List<Thing> list = thingGrid.ThingsListAtFast(cellIndices.CellToIndex(c));
            for (int j = 0; j < list.Count; j++)
            {
                Thing item = list[j];
                if (item == null || item.Position != c) continue;

                IObservedThoughtGiver giver = null;
                bool canGiveTerror = false;

                if (item is Pawn otherPawn)
                {
                    bool isChimera = anomalyActive && !otherPawn.Downed && otherPawn.mindState?.duty?.def == DutyDefOf.ChimeraAttack;
                    bool isModdedPawnGiver = otherPawn.GetType() != typeof(Pawn) && otherPawn is IObservedThoughtGiver;
                    if (!isChimera && !isModdedPawnGiver && !checkTerror) continue;
                    if (isChimera || isModdedPawnGiver) giver = otherPawn;
                    canGiveTerror = checkTerror;
                }
                else if (item is Corpse corpse)
                {
                    giver = corpse;
                    canGiveTerror = checkTerror;
                }
                else if (item.def.IsBuildingArtificial)
                {
                    giver = item as IObservedThoughtGiver;
                    canGiveTerror = checkTerror && DefCanHaveTerrorSource(item.def);
                    if (giver == null && !canGiveTerror) continue;
                }
                else
                {
                    continue;
                }

                // Exact visibility & 5-tile passable-region BFS check matching vanilla PawnObserver.ObserveSurroundingThings!
                if (!GenSight.LineOfSight(c, root, map, skipFirstCell: true)) continue;
                if (!regionsPrepared)
                {
                    regionsPrepared = true;
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    regionGrid = map.regionGrid;
                    startReg = root.GetRegion(map, RegionType.Set_Passable);
                    if (startReg == null)
                    {
                        return false;
                    }
                }
                if (regionGrid.GetValidRegionAt_NoRebuild(item.Position) != startReg)
                {
                    localRegs ??= CollectLocalObserveRegionIds(startReg, root);
                    if (!IsItemInObservedRegions(item, map, regionGrid, localRegs))
                    {
                        continue;
                    }
                }

                if (canGiveTerror && TerrorUtility.TryCreateTerrorThought(item, out var terrorThought))
                {
                    terrorThoughts.Add(terrorThought);
                }

                if (giver != null)
                {
                    Thought_Memory mem = giver.GiveObservedThought(pawn);
                    if (mem != null)
                    {
                        pawn.needs.mood.thoughts.memories.TryGainMemory(mem);
                    }
                    HistoryEventDef hevDef = giver.GiveObservedHistoryEvent(pawn);
                    if (hevDef != null)
                    {
                        HistoryEvent historyEvent = new HistoryEvent(hevDef, pawn.Named(HistoryEventArgsNames.Doer), item.Named(HistoryEventArgsNames.Subject));
                        Find.HistoryEventsManager.RecordEvent(historyEvent);
                    }
                }
            }
        }

        if (terrorThoughts.Count > 0)
        {
            foreach (Thought_MemoryObservationTerror top in TerrorUtility.TakeTopTerrorThoughts(terrorThoughts))
            {
                pawn.needs.mood.thoughts.memories.TryGainMemory(top);
            }
            terrorThoughts.Clear();
        }

        return false;
    }

    private static bool HasAnyTerrorMemory(Pawn pawn)
    {
        List<Thought_Memory> mems = pawn.needs?.mood?.thoughts?.memories?.Memories;
        if (mems == null) return false;
        for (int i = 0; i < mems.Count; i++)
        {
            if (mems[i] is Thought_MemoryObservationTerror) return true;
        }
        return false;
    }

    private static MapColonyStats _fallbackEmptyStats;

    internal static bool DiagCanHandleMapStatsSafely(Map map, int ticksGame)
    {
        ref MapColonyStats st = ref GetUpdatedMapStats(map, ticksGame);
        return st.Map == map || map == null || map.Index < 0;
    }

    private static ref MapColonyStats GetUpdatedMapStats(Map map, int ticksGame)
    {
        if (map == null || map.Index < 0)
        {
            _fallbackEmptyStats = default;
            return ref _fallbackEmptyStats;
        }
        int idx = map.Index;
        if (idx >= _mapStats.Length)
        {
            System.Array.Resize(ref _mapStats, System.Math.Max(idx + 16, _mapStats.Length * 2));
        }

        ref MapColonyStats st = ref _mapStats[idx];
        if (st.Map == map && FieldAccess.IsTickValid(ticksGame, st.ValidUntilTick, 60))
        {
            return ref st;
        }

        if (st.Map != map)
        {
            st.BedroomValidUntilTick = -1;
        }
        st.Map = map;
        st.ValidUntilTick = ticksGame + 60;
        st.HasAnyNonAdultColonist = false;
        st.FirstJoyousColonist = null;
        st.SecondJoyousColonist = null;

        List<Pawn> freeCols = map.mapPawns.FreeColonistsSpawned;
        for (int i = 0; i < freeCols.Count; i++)
        {
            Pawn c = freeCols[i];
            if (c == null) continue;
            if (c.RaceProps.Humanlike && !c.DevelopmentalStage.Adult())
            {
                st.HasAnyNonAdultColonist = true;
            }
            if (ModsConfig.AnomalyActive && c.story?.traits != null && c.story.traits.HasTrait(TraitDefOf.Joyous))
            {
                if (st.FirstJoyousColonist == null) st.FirstJoyousColonist = c;
                else if (st.SecondJoyousColonist == null) st.SecondJoyousColonist = c;
            }
        }

        return ref st;
    }

    private static void EnsureBedroomStats(ref MapColonyStats st, Map map, int ticksGame)
    {
        if (st.Map == map && FieldAccess.IsTickValid(ticksGame, st.BedroomValidUntilTick, 120))
        {
            return;
        }

        st.Map = map;
        st.BedroomValidUntilTick = ticksGame + 120;
        st.BestBedroomOwner = null;
        st.BestBedroomScore = float.MinValue;
        st.BestBedroom = null;
        st.SecondBedroomOwner = null;
        st.SecondBedroomScore = float.MinValue;
        st.SecondBedroom = null;

        List<Pawn> playerPawns = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer);
        for (int i = 0; i < playerPawns.Count; i++)
        {
            Pawn p = playerPawns[i];
            if (p == null || p.HostFaction != null || p.ownership == null) continue;
            Room owned = p.ownership.OwnedRoom;
            if (owned == null) continue;

            float score = owned.GetStat(RoomStatDefOf.Impressiveness);
            if (st.BestBedroomOwner == null || score > st.BestBedroomScore)
            {
                if (st.BestBedroom != null && st.BestBedroom != owned)
                {
                    st.SecondBedroomOwner = st.BestBedroomOwner;
                    st.SecondBedroomScore = st.BestBedroomScore;
                    st.SecondBedroom = st.BestBedroom;
                }
                st.BestBedroomOwner = p;
                st.BestBedroomScore = score;
                st.BestBedroom = owned;
            }
            else if (owned != st.BestBedroom && (st.SecondBedroomOwner == null || score > st.SecondBedroomScore))
            {
                st.SecondBedroomOwner = p;
                st.SecondBedroomScore = score;
                st.SecondBedroom = owned;
            }
        }
    }

    public static bool ChildrenWithMoodPrefix(Pawn pawn, ref int __result)
    {
        Map map = pawn?.Map;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extChildrenWithMood || pawn == null || !pawn.Spawned || map == null || map.Index < 0)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        ref MapColonyStats st = ref GetUpdatedMapStats(map, ticksGame);
        if (!st.HasAnyNonAdultColonist)
        {
            __result = 0;
            return false;
        }
        return true;
    }

    public static bool JoyousPresencePrefix(ThoughtWorker_JoyousPresence __instance, Pawn p, ref ThoughtState __result)
    {
        Map map = p?.MapHeld;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extJoyousPresence || __instance?.def?.stages == null || __instance.def.stages.Count == 0 || p == null || map == null || map.Index < 0)
        {
            return true;
        }
        if (!ModsConfig.AnomalyActive || (!p.IsPlayerControlled && !p.IsPrisonerOfColony))
        {
            __result = false;
            return false;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        ref MapColonyStats st = ref GetUpdatedMapStats(map, ticksGame);
        Pawn joy = st.FirstJoyousColonist;
        if (joy == p) joy = st.SecondJoyousColonist;
        if (joy != null && (joy.Dead || !joy.Spawned || joy.Map != map || !joy.IsFreeColonist || joy.story?.traits == null || !joy.story.traits.HasTrait(TraitDefOf.Joyous)))
        {
            st.ValidUntilTick = -1;
            st = ref GetUpdatedMapStats(map, ticksGame);
            joy = st.FirstJoyousColonist;
            if (joy == p) joy = st.SecondJoyousColonist;
        }

        if (joy == null)
        {
            __result = false;
            return false;
        }
        if (!joy.HostileTo(p))
        {
            __result = ThoughtState.ActiveWithReason(__instance.def.stages[0].description.Formatted(joy.Named("PAWN")));
            return false;
        }
        return true;
    }

    public static bool BedroomJealousPrefix(Pawn p, ref ThoughtState __result)
    {
        Map map = p?.Map;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extBedroomJealous || map == null || map.Index < 0)
        {
            return true;
        }
        if (!p.IsColonist || !p.RaceProps.Humanlike)
        {
            __result = false;
            return false;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        ref MapColonyStats st = ref GetUpdatedMapStats(map, ticksGame);
        EnsureBedroomStats(ref st, map, ticksGame);
        if ((st.BestBedroomOwner != null &&
             (st.BestBedroomOwner.Dead || !st.BestBedroomOwner.Spawned || st.BestBedroomOwner.Map != map || st.BestBedroomOwner.HostFaction != null || st.BestBedroomOwner.ownership?.OwnedRoom != st.BestBedroom)) ||
            (st.SecondBedroomOwner != null &&
             (st.SecondBedroomOwner.Dead || !st.SecondBedroomOwner.Spawned || st.SecondBedroomOwner.Map != map || st.SecondBedroomOwner.HostFaction != null || st.SecondBedroomOwner.ownership?.OwnedRoom != st.SecondBedroom)))
        {
            st.BedroomValidUntilTick = -1;
            EnsureBedroomStats(ref st, map, ticksGame);
        }
        if (st.BestBedroomOwner == null)
        {
            __result = false;
            return false;
        }

        Room myRoom = p.ownership?.OwnedRoom;
        float myScore = myRoom != null ? myRoom.GetStat(RoomStatDefOf.Impressiveness) : 0f;

        Pawn rival = st.BestBedroomOwner;
        float rivalScore = st.BestBedroomScore;
        if (myRoom != null && myRoom == st.BestBedroom)
        {
            rival = st.SecondBedroomOwner;
            rivalScore = st.SecondBedroomScore;
        }

        if (rival != null && rivalScore - myScore >= Mathf.Abs(myScore * 0.1f))
        {
            __result = ThoughtState.ActiveWithReason(rival.LabelShort);
        }
        else
        {
            __result = false;
        }
        return false;
    }

    public static bool VeneratedDensityPrefix(Pawn pawn, ref float __result, out long __state)
    {
        __state = 0L;
        Map map = pawn?.Map;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extVeneratedDensity || map == null || map.Index < 0 || pawn.Ideo == null || !pawn.Spawned)
        {
            return true;
        }
        if (pawn.Faction == null || QuestUtility.IsQuestLodger(pawn))
        {
            __result = 0f;
            return false;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        // Non-zero bit 62 prevents (map.Index == 0, Ideo.id == 0) from colliding with __state == 0L sentinel,
        // and encoding pawn.Faction.loadID prevents non-player factions sharing player Ideo from poisoning player colonists!
        long key = (1L << 62) |
                   (((long)(map.Index & 0x3FFF)) << 48) |
                   (((long)(pawn.Faction.loadID & 0xFFFFFF)) << 24) |
                   (uint)(pawn.Ideo.id & 0xFFFFFF);
        if (VeneratedCache.TryGetValue(key, out var entry) && FieldAccess.IsTickValid(ticksGame, entry.expireTick, 60))
        {
            __result = entry.density;
            return false;
        }
        __state = key;
        return true;
    }

    public static void VeneratedDensityPostfix(float __result, long __state)
    {
        if (__state == 0L) return;
        if (FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            VeneratedCache[__state] = (__result, ticksGame + 60);
        }
    }
}

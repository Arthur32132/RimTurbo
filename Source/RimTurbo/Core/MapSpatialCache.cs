using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace RimTurbo.Core;

public static class MapSpatialCache
{
    public sealed class MapData
    {
        public Map Map;
        public int Area;
        public int PreparedTick = -1;

        // Sparse-cleared pawn occupancy grid
        public byte[] PawnCountPerCell;
        public int[] DirtyPawnCellIndices = new int[1024];
        public int DirtyPawnCellCount;

        // Per-cell beauty cache (for cells without multi-tile things): packed atomically as ((ulong)beautyBits << 32) | (uint)expireTick
        public ulong[] CellBeautyPacked;

        // Per-cell style dominance cache: packed atomically as ((ulong)styleValBits << 32) | (uint)wantTag
        public ulong[] CellStylePacked;
        public int StyleEpoch = 1;
        public bool StyleIndexBuilt;
        public bool StyleIndexDirty = true;
        public int[] StyledCellIndices = new int[64];
        public int[] StyledCellPos;
        public int StyledCellCount;

        // Ritual lord, BloodRain, camera rect & constant-think-tree O(1) map flags
        public bool HasActiveRitualLord;
        public bool HasAutoJoinableCaravan;
        public bool HasActiveBloodRain;
        public bool HasSkullspikes;
        public bool SkullspikesDirty = true;
        public bool HasAnySnow;
        public bool HasChimera;
        public Func<IntVec3, bool> BlindSmokeLosValidator;
        public bool IsCurrentDrawnMap;
        public bool IsUltrafastSpeed;
        public CellRect PaddedCameraRect;
        public int CameraUpdateRate = 15;
        public bool IsZoomedOutBeyondClosest;
        public bool HasVacuum;
        public bool HasAnyVacuumExposedPawn;
        public bool HasGravEngine;
        public bool GravEngineDirty = true;
        public bool HasActiveGravEngineOrders;
        public bool HasAlwaysFlee;
        public bool HasActiveGas;
        public bool HasAnyPollution;
        public bool HasAnyHaulSource;
        public int FireCount;
        public bool FireCountDirty = true;
        public int CachedDayTick;
        public int CachedHourInteger;
        public RimWorld.Planet.PlanetTile CachedLocalTicksTile = RimWorld.Planet.PlanetTile.Invalid;
        public long CachedLocalTicksOffset;
        public bool HasCachedLocalTicksOffset;
        public int CachedExpectationIndex;
        public bool HasAnyExtraFactionQuestParts;
        public bool HasAnyPlayerTargets;
        public int ColonistMinX, ColonistMaxX, ColonistMinZ, ColonistMaxZ;
        public Faction SingleNonPlayerFaction;
        public bool HasMultipleNonPlayerFactions;
        public bool PlayerHasZeroHostiles;
        public bool HasActiveThreatToPlayer;
        public int PlayerHostileCount;
        public int HostileMinX, HostileMaxX, HostileMinZ, HostileMaxZ;
        public HostileEntry[] PlayerHostiles = new HostileEntry[64];
        public int HostileEpoch = 1;
        public int ObstacleEpoch = 1;
        public int ObserveEpoch = 1;
        public int MedicalCheckTick = -1;
        public int DownedOrInBedCount;
        public int DownedUnbeddedCount;
        public int MedicalRestInBedCount;
        public int SurgeryQueuedCount;
        public int TendablePawnCount;
        public int ItemChangeEpoch = 1;

        // Cached Building_PlantGrower list
        public readonly List<Building_PlantGrower> PlantGrowers = new(16);
        public int PlantGrowersSyncTick = -999;

        // Per-map terrain steady/freeze metadata (monotone-safe: updated immediately on any terrain write, coalesced rescan after removals)
        public bool TerrainFlagsDirty = true;
        public bool HasAnyThinIce;
        public bool HasAnyTempTerrain;
        public bool HasAnyFreezeableTerrain;
        public bool HasSpecialSteadyTerrain;
        public int ThinIceRescanTick = -1;
        public int TerrainChangeEpoch = 1;
        public int RoomFreezeableCacheTerrEpoch = -1;
        public int RoomFreezeableCacheObstEpoch = -1;
        public readonly Dictionary<int, (int cellCount, bool hasFreezeable)> RoomFreezeableCache = new(16);

        // Per-map ground-truth SnowGrid / SandGrid non-empty flags (immune to vanilla ExposeData leaving TotalDepth == 0 & AddDepth drift!)
        public bool SnowSandFlagsDirty = true;
        public bool HasAnySand;

        // Per-map per-tick precomputed Plant.TickLong metadata
        public int PlantTickPreparedTick = -1;
        public bool PlantTickResting;
        public float PlantTickSkyGlow;
        public float PlantTickOutdoorTemp;
        public float PlantTickMinOutdoorRoomTemp;
        public bool PlantTickHasPollution;
        public bool PlantTickHasVacuum;
        public bool PlantTickHasNoxiousHaze;
        public bool PlantTickHasDrought;
        public bool PlantTickHasAnyBlight;

        // Room StyleDominance cache: key = ((long)roomId << 32) | (uint)ideoId
        public readonly System.Collections.Concurrent.ConcurrentDictionary<long, (float score, int expireTick)> RoomStyleCache = new();

        // Lazily cached BreakdownManager reference so collection queries never scan map.components
        public BreakdownManager CachedBreakdownManager;
        public bool BreakdownManagerResolved;
    }

    public struct HostileEntry
    {
        public IntVec3 Pos;
        public Thing Thing;
    }

    private static readonly object MapArrayLock = new();
    private static MapData[] _byMapIndex = new MapData[32];
    private static Thing _lastDeregStaticThing;
    private static int _epochSeed = 1000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ThingDef, bool> DefHasRelicContainerCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<TerrainDef, bool> TerrainHasStyleDomCache = new();
    private static System.Reflection.MethodInfo _miAverageBeauty;
    private static System.Reflection.MethodInfo _miGetCameraUpdateRate;
    private static System.Reflection.MethodInfo _miGetStyleDomCells;
    private static System.Reflection.MethodInfo _miGetStyleDomThing;
    private static System.Reflection.MethodInfo _miSteadyTick;
    private static System.Reflection.MethodInfo _miDoCellSteady;
    private static System.Reflection.MethodInfo _miTryDoDeteriorate;
    private static System.Reflection.MethodInfo _miSteadyMeltAmountAt;
    private static System.Reflection.MethodInfo _miSteadyProtectedByEdifice;
    private static System.Reflection.MethodInfo _miSteadyDoDeterDamage;
    private static System.Reflection.MethodInfo _miGasDoSteady;
    private static System.Reflection.MethodInfo _miGameCondDoSteady;
    private static System.Reflection.MethodInfo _miFinalDeteriorationRate4;
    private static System.Reflection.MethodInfo _miFinalDeteriorationRate5;
    private static System.Reflection.MethodInfo _miEnvTransformValue;
    private static System.Reflection.MethodInfo _miStatGetValueReq;
    private static System.Reflection.MethodInfo _miStatGetValueThing;
    private static System.Reflection.MethodInfo _miStatGetValueUnfinalized;
    private static System.Reflection.MethodInfo _miStatFinalizeValue;
    private static System.Reflection.MethodInfo _miStatExtGetValue;
    private static volatile bool _extAverageBeauty;
    private static volatile bool _extCameraUpdateRate;
    private static volatile bool _extStyleDominance;
    private static volatile bool _extSteadyEnv;
    private static volatile bool _canSkipZeroEnvDeterioration;
    private static volatile bool _canSkipZeroBaseDeterioration;
    private static byte[] _defZeroBaseDeterCache; // 0 = unknown, 1 = guaranteed zero base deterioration (when Stuff == null), 2 = non-zero / dynamic

    internal static bool HasExternalBeautyPatch => _extAverageBeauty;
    internal static bool HasExternalStyleDominancePatch => _extStyleDominance;
    internal static Thing DiagLastDeregStaticThing => _lastDeregStaticThing;

    public static void RefreshExternalPatchFlags()
    {
        _extAverageBeauty = ModCompatibility.HasExternalHarmonyPatch(_miAverageBeauty);
        _extCameraUpdateRate = ModCompatibility.HasExternalHarmonyPatch(_miGetCameraUpdateRate);
        _extStyleDominance =
            ModCompatibility.HasExternalHarmonyPatch(_miGetStyleDomCells) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetStyleDomThing);
        _extSteadyEnv =
            ModCompatibility.HasExternalHarmonyPatch(_miSteadyTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDoCellSteady) ||
            ModCompatibility.HasExternalHarmonyPatch(_miTryDoDeteriorate) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSteadyMeltAmountAt) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSteadyProtectedByEdifice) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGasDoSteady) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGameCondDoSteady);

        bool extDeterStat =
            _extSteadyEnv ||
            ModCompatibility.HasExternalHarmonyPatch(_miSteadyDoDeterDamage) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFinalDeteriorationRate4) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFinalDeteriorationRate5) ||
            ModCompatibility.HasExternalHarmonyPatch(_miEnvTransformValue) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatGetValueReq) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatGetValueThing) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatGetValueUnfinalized) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatFinalizeValue) ||
            ModCompatibility.HasExternalHarmonyPatch(_miStatExtGetValue);
        bool allPartsMult = false;
        _canSkipZeroEnvDeterioration = !extDeterStat && VerifyVanillaMultiplicativeDeteriorationStat(out allPartsMult);
        _canSkipZeroBaseDeterioration = _canSkipZeroEnvDeterioration && allPartsMult;
        _defZeroBaseDeterCache = null;
    }

    private static bool VerifyVanillaMultiplicativeDeteriorationStat(out bool allPartsMultiplicative)
    {
        allPartsMultiplicative = false;
        try
        {
            StatDef det = StatDefOf.DeteriorationRate;
            if (det == null || det.workerClass != typeof(StatWorker) || det.minValue > 0f || det.postProcessCurve != null) return false;
            List<StatPart> parts = det.parts;
            if (parts == null || parts.Count == 0) return false;
            bool sawEnv = false;
            bool allMult = true;
            for (int i = 0; i < parts.Count; i++)
            {
                StatPart part = parts[i];
                if (part == null) continue;
                if (part is StatPart_EnvironmentalEffects envPart)
                {
                    if (FieldAccess.EnvEffectsProtectedByEdificeFactor(envPart) != 0f) return false;
                    sawEnv = true;
                    continue;
                }
                Type pt = part.GetType();
                bool isKnownMult =
                    pt == typeof(StatPart_Pollution) ||
                    pt == typeof(StatPart_NoxiousHaze) ||
                    pt == typeof(StatPart_ToxicFallout) ||
                    pt == typeof(StatPart_NearHarbingerTree) ||
                    pt == typeof(StatPart_ShamblerCorpse) ||
                    pt == typeof(StatPart_Quality);
                if (!isKnownMult)
                {
                    allMult = false;
                    if (sawEnv) return false;
                }
            }
            allPartsMultiplicative = sawEnv && allMult;
            return sawEnv;
        }
        catch
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsGuaranteedZeroBaseDeterioration(Thing thing)
    {
        if (thing.Stuff != null || thing is Pawn) return false;
        ThingDef def = thing.def;
        int idx = def.index;
        if ((uint)idx >= (uint)ushort.MaxValue)
        {
            return ComputeZeroBaseDeteriorationUncached(def);
        }
        byte[] arr = _defZeroBaseDeterCache;
        if (arr == null || idx >= arr.Length)
        {
            int newLen = Math.Min((int)ushort.MaxValue, Math.Max(idx + 64, Math.Max(DefDatabase<ThingDef>.DefCount + 16, arr?.Length * 2 ?? 512)));
            byte[] next = new byte[newLen];
            if (arr != null) Array.Copy(arr, next, arr.Length);
            arr = _defZeroBaseDeterCache = next;
        }
        byte state = arr[idx];
        if (state != 0) return state == 1;

        bool isZero = ComputeZeroBaseDeteriorationUncached(def);
        arr[idx] = isZero ? (byte)1 : (byte)2;
        return isZero;
    }

    private static bool ComputeZeroBaseDeteriorationUncached(ThingDef def)
    {
        bool isZero = false;
        if (def.GetStatValueAbstract(StatDefOf.DeteriorationRate) <= 0f)
        {
            isZero = true;
            List<CompProperties> comps = def.comps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    Type cc = comps[i]?.compClass;
                    if (cc == null) continue;
                    var m = cc.GetMethod(nameof(ThingComp.GetStatOffset), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, new[] { typeof(StatDef) }, null);
                    if (m != null && m.DeclaringType != typeof(ThingComp))
                    {
                        isZero = false;
                        break;
                    }
                }
            }
        }
        return isZero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSpecialSteadyTerrainDef(TerrainDef td)
    {
        return td != null && (td.meltSnowRadius > 0f || td.heatPerTick > 0f || td.throwFleckChance > 0f || td.igniteRadius > 0f);
    }

    internal static void EnsureTerrainFlags(MapData data, Map map, int ticksGame)
    {
        if (data == null || map == null) return;
        bool needRescan = data.TerrainFlagsDirty ||
                          (data.ThinIceRescanTick >= 0 && (ticksGame >= data.ThinIceRescanTick || ticksGame < data.ThinIceRescanTick - 240));
        if (!needRescan) return;

        data.TerrainFlagsDirty = false;
        data.ThinIceRescanTick = -1;

        TerrainGrid tg = map.terrainGrid;
        if (tg == null)
        {
            data.HasAnyThinIce = false;
            data.HasAnyTempTerrain = false;
            data.HasAnyFreezeableTerrain = false;
            data.HasSpecialSteadyTerrain = false;
            return;
        }

        TerrainDef[] tempGrid = FieldAccess.TerrainGridTempGrid(tg);
        TerrainDef[] topGrid = tg.topGrid;
        TerrainDef[] underGrid = FieldAccess.TerrainGridUnderGrid(tg);
        TerrainDef[] foundationGrid = tg.foundationGrid;
        TerrainDef thinIce = ModsConfig.OdysseyActive ? TerrainDefOf.ThinIce : null;
        int len = topGrid?.Length ?? 0;

        bool anyThinIce = false;
        bool anyTemp = false;
        bool anyFreeze = false;
        bool anySpecial = false;

        for (int i = 0; i < len; i++)
        {
            TerrainDef t = tempGrid != null ? tempGrid[i] : null;
            if (t != null)
            {
                anyTemp = true;
                if (t == thinIce) anyThinIce = true;
            }
            else if (underGrid != null && underGrid[i] == null && foundationGrid != null && foundationGrid[i] != null)
            {
                t = foundationGrid[i];
            }
            else
            {
                t = topGrid[i];
            }

            if (t != null)
            {
                if (!anyFreeze && t.canFreeze) anyFreeze = true;
                if (!anySpecial && IsSpecialSteadyTerrainDef(t)) anySpecial = true;
            }
        }

        data.HasAnyThinIce = anyThinIce;
        data.HasAnyTempTerrain = anyTemp;
        data.HasAnyFreezeableTerrain = anyFreeze;
        data.HasSpecialSteadyTerrain = anySpecial;
    }

    internal static void EnsureSnowSandFlags(MapData data, Map map)
    {
        if (data == null || map == null || !data.SnowSandFlagsDirty) return;
        data.SnowSandFlagsDirty = false;

        bool anySnow = false;
        SnowGrid sg = map.snowGrid;
        if (sg != null)
        {
            var arr = FieldAccess.SnowGridDepthGrid(sg);
            if (arr.IsCreated)
            {
                int len = arr.Length;
                for (int i = 0; i < len; i++)
                {
                    if (arr[i] > 0f)
                    {
                        anySnow = true;
                        break;
                    }
                }
            }
        }
        data.HasAnySnow = anySnow;

        bool anySand = false;
        if (ModsConfig.OdysseyActive && map.sandGrid != null)
        {
            var arr = FieldAccess.SandGridDepthGrid(map.sandGrid);
            if (arr.IsCreated)
            {
                int len = arr.Length;
                for (int i = 0; i < len; i++)
                {
                    if (arr[i] > 0f)
                    {
                        anySand = true;
                        break;
                    }
                }
            }
        }
        data.HasAnySand = anySand;
    }

    private static int NextMapEpochBase()
    {
        int next = Interlocked.Add(ref _epochSeed, 0x10000);
        if (next <= 0 || next > 0x70000000)
        {
            Interlocked.Exchange(ref _epochSeed, 1000);
            next = Interlocked.Add(ref _epochSeed, 0x10000);
        }
        return next;
    }

    public static void ResetAll()
    {
        _lastDeregStaticThing = null;
        lock (MapArrayLock)
        {
            Array.Clear(_byMapIndex, 0, _byMapIndex.Length);
        }
    }

    public static void RemoveMap(Map map)
    {
        if (map == null) return;
        // MEDIUM-2: Despawned things already have Map == null during MapDeiniter.Deinit, so always release the strong ref!
        _lastDeregStaticThing = null;
        lock (MapArrayLock)
        {
            for (int i = 0; i < _byMapIndex.Length; i++)
            {
                if (_byMapIndex[i]?.Map == map)
                {
                    _byMapIndex[i] = null;
                }
            }
            int idx = map.Index;
            if ((uint)idx < (uint)_byMapIndex.Length)
            {
                _byMapIndex[idx] = null;
            }
        }
    }

    public static void ReindexSurvivingMaps()
    {
        _lastDeregStaticThing = null;
        lock (MapArrayLock)
        {
            MapData[] old = _byMapIndex;
            List<MapData> survivors = null;
            int maxIdx = -1;
            for (int i = 0; i < old.Length; i++)
            {
                MapData d = old[i];
                if (d?.Map == null) continue;
                int newIdx = d.Map.Index;
                if (newIdx >= 0)
                {
                    survivors ??= new List<MapData>(4);
                    survivors.Add(d);
                    if (newIdx > maxIdx) maxIdx = newIdx;
                }
            }
            if (maxIdx >= _byMapIndex.Length)
            {
                Array.Resize(ref _byMapIndex, Math.Max(maxIdx + 16, _byMapIndex.Length * 2));
            }
            Array.Clear(_byMapIndex, 0, _byMapIndex.Length);
            if (survivors != null)
            {
                for (int i = 0; i < survivors.Count; i++)
                {
                    MapData d = survivors[i];
                    int newIdx = d.Map.Index;
                    if ((uint)newIdx < (uint)_byMapIndex.Length)
                    {
                        _byMapIndex[newIdx] = d;
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static MapData GetIfPresent(Map map)
    {
        if (map == null) return null;
        int idx = map.Index;
        MapData[] arr = _byMapIndex;
        if ((uint)idx < (uint)arr.Length)
        {
            MapData d = arr[idx];
            if (d != null && d.Map == map) return d;
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static BreakdownManager GetBreakdownManagerFast(Map map)
    {
        if (map == null) return null;
        MapData data = GetOrCreate(map);
        if (data != null)
        {
            if (data.BreakdownManagerResolved)
            {
                return data.CachedBreakdownManager;
            }
            List<MapComponent> comps = map.components;
            if (comps != null && comps.Count > 0)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] is BreakdownManager bm)
                    {
                        data.CachedBreakdownManager = bm;
                        data.BreakdownManagerResolved = true;
                        return bm;
                    }
                }
                if (Scribe.mode == LoadSaveMode.Inactive)
                {
                    data.BreakdownManagerResolved = true;
                }
            }
            return null;
        }
        return map.GetComponent<BreakdownManager>();
    }

    internal static bool HasOnlyExpectedSurvivorSlots(Map expectedSurvivor, int expectedIdx)
    {
        lock (MapArrayLock)
        {
            for (int i = 0; i < _byMapIndex.Length; i++)
            {
                MapData d = _byMapIndex[i];
                if (i == expectedIdx)
                {
                    if (d == null || d.Map != expectedSurvivor) return false;
                }
                else if (d != null && d.Map == expectedSurvivor)
                {
                    return false;
                }
            }
            return true;
        }
    }

    [ThreadStatic]
    private static HashSet<Room> _tVisibleRooms;

    [ThreadStatic]
    private static HashSet<Thing> _tCountedThings;

    [ThreadStatic]
    private static HashSet<Room> _tStyleRooms;

    private static readonly int SampleNumCellsBeauty = GenRadial.NumCellsInRadius(8.9f);
    private static readonly int SampleNumCellsStyle = GenRadial.NumCellsInRadius(24.9f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static MapData GetOrCreate(Map map)
    {
        if (map == null) return null;
        int idx = map.Index;
        if (idx < 0) return null;
        MapData[] arr = _byMapIndex;
        if (idx >= arr.Length)
        {
            lock (MapArrayLock)
            {
                if (idx >= _byMapIndex.Length)
                {
                    Array.Resize(ref _byMapIndex, Math.Max(idx + 16, _byMapIndex.Length * 2));
                }
                arr = _byMapIndex;
            }
        }

        MapData data = arr[idx];
        if (data == null || data.Map != map || data.Area != map.Area)
        {
            lock (MapArrayLock)
            {
                data = _byMapIndex[idx];
                if (data == null || data.Map != map || data.Area != map.Area)
                {
                    int area = map.Area;
                    int epochBase = NextMapEpochBase();
                    data = new MapData
                    {
                        Map = map,
                        Area = area,
                        ObstacleEpoch = epochBase,
                        ObserveEpoch = epochBase,
                        ItemChangeEpoch = epochBase,
                        PawnCountPerCell = new byte[area],
                        CellBeautyPacked = new ulong[area],
                        CellStylePacked = new ulong[area]
                    };
                    Array.Fill(data.CellBeautyPacked, ulong.MaxValue);
                    _byMapIndex[idx] = data;
                }
            }
        }
        return data;
    }

    public static void EnsureMedicalCounts(MapData data, int ticksGame)
    {
        if (data.MedicalCheckTick == ticksGame) return;
        data.MedicalCheckTick = ticksGame;
        int downedOrBed = 0, downedUnbed = 0, medRestBed = 0, surgeryQueued = 0, tend = 0;
        IReadOnlyList<Pawn> allPawns = data.Map.mapPawns.AllPawnsSpawned;
        for (int i = 0; i < allPawns.Count; i++)
        {
            Pawn p = allPawns[i];
            if (p == null || !p.Spawned) continue;
            bool isDowned = p.Downed;
            bool inBed = p.InBed();
            if (isDowned || inBed)
            {
                downedOrBed++;
                if (isDowned && !inBed) downedUnbed++;
                if (inBed && (isDowned || HealthAIUtility.ShouldSeekMedicalRest(p))) medRestBed++;
            }
            Pawn_HealthTracker h = p.health;
            if (h != null)
            {
                if (h.HasHediffsNeedingTend()) tend++;
                if (h.surgeryBills != null && h.surgeryBills.Count > 0) surgeryQueued++;
            }
        }
        data.DownedOrInBedCount = downedOrBed;
        data.DownedUnbeddedCount = downedUnbed;
        data.MedicalRestInBedCount = medRestBed;
        data.SurgeryQueuedCount = surgeryQueued;
        data.TendablePawnCount = tend;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetPreparedExpectationIndex(Map map, out int expIdx)
    {
        if (map != null)
        {
            int idx = map.Index;
            MapData[] arr = _byMapIndex;
            if ((uint)idx < (uint)arr.Length)
            {
                MapData d = arr[idx];
                if (d != null && d.Map == map && d.PreparedTick >= 0)
                {
                    expIdx = d.CachedExpectationIndex;
                    return true;
                }
            }
        }
        expIdx = 0;
        return false;
    }

    public static void PrepareMapForTick(Map map, int ticksGame)
    {
        MapData data = GetOrCreate(map);
        if (data == null || data.PreparedTick == ticksGame) return;
        data.PreparedTick = ticksGame;
        FastPathFinderPatches.PublishCurrentMainTick(ticksGame);

        // 1. Ensure RegionGrid, Reservation sets & WealthWatcher/Expectations are up to date on main thread before any worker thread reads them
        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        FastReservationCache.EnsureCleanOnMainThread(map);
        _ = map.wealthWatcher?.WealthTotal;
        data.CachedExpectationIndex = (Current.ProgramState == ProgramState.Playing && map.wealthWatcher != null)
            ? (ExpectationsUtility.CurrentExpectationFor(map)?.index ?? 0)
            : 0;

        // 2. Sparse-clear previous tick's pawn cell counts & populate current spawned pawns
        byte[] counts = data.PawnCountPerCell;
        int[] dirty = data.DirtyPawnCellIndices;
        int dirtyLen = data.DirtyPawnCellCount;
        for (int i = 0; i < dirtyLen; i++)
        {
            counts[dirty[i]] = 0;
        }
        data.DirtyPawnCellCount = 0;

        IReadOnlyList<Pawn> allPawns = map.mapPawns.AllPawnsSpawned;
        int pawnCount = allPawns.Count;
        if (dirty.Length < pawnCount + 32)
        {
            dirty = data.DirtyPawnCellIndices = new int[Math.Max(pawnCount * 2, 1024)];
        }

        CellIndices cellIndices = map.cellIndices;
        Faction playerFac = Faction.OfPlayerSilentFail;
        bool checkVacExp = ModsConfig.OdysseyActive && HediffDefOf.VacuumExposure != null;
        bool anomalyActive = ModsConfig.AnomalyActive;
        FleshTypeDef normalFlesh = FleshTypeDefOf.Normal;
        bool anyVacExposed = false;
        bool anyChimera = false;
        int cMinX = int.MaxValue, cMaxX = int.MinValue, cMinZ = int.MaxValue, cMaxZ = int.MinValue;
        bool anyPlayer = false;
        Faction singleNonPlayerFac = null;
        bool multiNonPlayerFac = false;
        int dCount = 0;
        for (int i = 0; i < pawnCount; i++)
        {
            Pawn p = allPawns[i];
            if (p == null || !p.Spawned) continue;
            IntVec3 pPos = p.Position;
            int cellIdx = cellIndices.CellToIndex(pPos);
            if ((uint)cellIdx < (uint)counts.Length)
            {
                if (counts[cellIdx] == 0)
                {
                    dirty[dCount++] = cellIdx;
                }
                if (counts[cellIdx] < 250) counts[cellIdx]++;
            }
            if (checkVacExp && !anyVacExposed && p.health?.hediffSet != null &&
                p.health.hediffSet.TryGetHediff(HediffDefOf.VacuumExposure, out Hediff vacHd) && vacHd != null && vacHd.CurStageIndex >= 1)
            {
                anyVacExposed = true;
            }
            if (anomalyActive && !anyChimera)
            {
                FleshTypeDef ft = p.def.race.FleshType;
                if (ft != normalFlesh && p.RaceProps.IsAnomalyEntity && !p.Downed && p.mindState?.duty?.def == DutyDefOf.ChimeraAttack)
                {
                    anyChimera = true;
                }
            }
            Faction pf = p.Faction;
            if (pf != null)
            {
                if (pf == playerFac)
                {
                    anyPlayer = true;
                    if (pPos.x < cMinX) cMinX = pPos.x;
                    if (pPos.x > cMaxX) cMaxX = pPos.x;
                    if (pPos.z < cMinZ) cMinZ = pPos.z;
                    if (pPos.z > cMaxZ) cMaxZ = pPos.z;
                }
                else if (!multiNonPlayerFac)
                {
                    if (singleNonPlayerFac == null) singleNonPlayerFac = pf;
                    else if (singleNonPlayerFac != pf) multiNonPlayerFac = true;
                }
            }
        }
        data.HasAnyVacuumExposedPawn = anyVacExposed;
        data.HasChimera = anyChimera;
        data.SingleNonPlayerFaction = singleNonPlayerFac;
        data.HasMultipleNonPlayerFactions = multiNonPlayerFac;
        data.DirtyPawnCellCount = dCount;
        if (playerFac != null && map.listerBuildings?.allBuildingsColonistCombatTargets != null)
        {
            foreach (Building cb in map.listerBuildings.allBuildingsColonistCombatTargets)
            {
                if (cb == null || !cb.Spawned) continue;
                anyPlayer = true;
                IntVec3 bPos = cb.Position;
                if (bPos.x < cMinX) cMinX = bPos.x;
                if (bPos.x > cMaxX) cMaxX = bPos.x;
                if (bPos.z < cMinZ) cMinZ = bPos.z;
                if (bPos.z > cMaxZ) cMaxZ = bPos.z;
            }
        }
        data.HasAnyPlayerTargets = anyPlayer;
        if (anyPlayer)
        {
            data.ColonistMinX = cMinX;
            data.ColonistMaxX = cMaxX;
            data.ColonistMinZ = cMinZ;
            data.ColonistMaxZ = cMaxZ;
        }

        // 3. Check once per tick if any Lord is running a Ritual / PsychicRitual or CaravanForming
        bool hasRitual = false;
        bool hasAutoCaravan = false;
        List<Lord> lords = map.lordManager?.lords;
        if (lords != null)
        {
            for (int i = 0; i < lords.Count; i++)
            {
                Lord l = lords[i];
                LordToil lt = l?.CurLordToil;
                if (lt is LordToil_Ritual || lt is LordToil_PsychicRitual)
                {
                    hasRitual = true;
                }
                if (l?.LordJob is LordJob_FormAndSendCaravan)
                {
                    hasAutoCaravan = true;
                }
                if (anomalyActive && !anyChimera && lt is LordToil_ChimeraAttack)
                {
                    anyChimera = true;
                }
            }
        }
        if (!hasAutoCaravan && !map.IsPlayerHome)
        {
            List<Pawn> freeCols = map.mapPawns?.FreeColonistsSpawned;
            if (freeCols != null)
            {
                for (int i = 0; i < freeCols.Count; i++)
                {
                    if (freeCols[i]?.CurJob?.exitMapOnArrival == true)
                    {
                        hasAutoCaravan = true;
                        break;
                    }
                }
            }
            if (!hasAutoCaravan && map.Tile.Valid)
            {
                List<RimWorld.Planet.Caravan> caravans = Find.WorldObjects?.Caravans;
                if (caravans != null)
                {
                    for (int i = 0; i < caravans.Count; i++)
                    {
                        RimWorld.Planet.Caravan car = caravans[i];
                        if (car != null && car.Tile == map.Tile && car.autoJoinable)
                        {
                            hasAutoCaravan = true;
                            break;
                        }
                    }
                }
            }
        }
        data.HasChimera = anyChimera;
        data.HasActiveRitualLord = hasRitual;
        data.HasAutoJoinableCaravan = hasAutoCaravan;
        GameConditionManager gcm = map.gameConditionManager;
        data.HasActiveBloodRain = ModsConfig.AnomalyActive &&
                                  gcm != null &&
                                  (gcm.ActiveConditions.Count > 0 || Find.World?.gameConditionManager?.ActiveConditions.Count > 0) &&
                                  gcm.GetActiveCondition<GameCondition_BloodRain>() != null;

        // 4. Precompute camera view rect & zoom rate ONCE per tick (eliminates ~685 CameraDriver.InViewOf / PawnTweener calls per tick!)
        data.IsUltrafastSpeed = Current.Game?.tickManager?.CurTimeSpeed == TimeSpeed.Ultrafast;
        if (WorldRendererUtility.DrawingMap && Find.CurrentMap == map && Find.CameraDriver != null)
        {
            CameraDriver cd = Find.CameraDriver;
            data.IsCurrentDrawnMap = true;
            data.PaddedCameraRect = cd.CurrentViewRect.ExpandedBy(1);
            data.CameraUpdateRate = Math.Clamp((int)(cd.CurrentZoom + 1), 1, 15);
            data.IsZoomedOutBeyondClosest = cd.CurrentZoom != CameraZoomRange.Closest && Find.ScreenshotModeHandler?.Active != true;
        }
        else
        {
            data.IsCurrentDrawnMap = false;
            data.CameraUpdateRate = 15;
            data.IsZoomedOutBeyondClosest = Find.ScreenshotModeHandler?.Active != true;
        }

        // 5. Precompute O(1) ConstantThinkTree & PawnTickInterval map flags once per tick
        data.HasVacuum = ModsConfig.OdysseyActive && map.Biome?.inVacuum == true;
        bool hasGravOrders = false;
        if (ModsConfig.OdysseyActive && ThingDefOf.GravEngine != null)
        {
            if (data.GravEngineDirty)
            {
                data.HasGravEngine = map.listerThings.ThingsOfDef(ThingDefOf.GravEngine).Count > 0;
                data.GravEngineDirty = false;
            }
            if (data.HasGravEngine)
            {
                List<Thing> gravs = map.listerThings.ThingsOfDef(ThingDefOf.GravEngine);
                for (int g = 0; g < gravs.Count; g++)
                {
                    if (gravs[g] is Building_GravEngine bge &&
                        ((bge.pawnsToBoard != null && bge.pawnsToBoard.Count > 0) ||
                         (bge.pawnsToLeave != null && bge.pawnsToLeave.Count > 0)))
                    {
                        hasGravOrders = true;
                        break;
                    }
                }
            }
        }
        else
        {
            data.HasGravEngine = false;
        }
        data.HasActiveGravEngineOrders = hasGravOrders;
        data.HasAlwaysFlee = map.listerThings.ThingsInGroup(ThingRequestGroup.AlwaysFlee).Count > 0;
        data.HasActiveGas = map.gasGrid?.CalculateGasEffects == true;
        data.HasAnyPollution = ModsConfig.BiotechActive && map.pollutionGrid?.TotalPollution > 0;
        data.HasAnyHaulSource = map.haulDestinationManager?.AllHaulSourcesListInPriorityOrder.Count > 0;
        if (ModsConfig.IdeologyActive && ThingDefOf.Skullspike != null)
        {
            if (data.SkullspikesDirty)
            {
                data.HasSkullspikes = map.listerThings.ThingsOfDef(ThingDefOf.Skullspike).Count > 0;
                data.SkullspikesDirty = false;
            }
        }
        else
        {
            data.HasSkullspikes = false;
        }
        EnsureSnowSandFlags(data, map);
        if (data.FireCountDirty)
        {
            data.FireCount = map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count;
            data.FireCountDirty = false;
        }
        RimWorld.Planet.PlanetTile mapTile = map.Tile;
        if (!data.HasCachedLocalTicksOffset || data.CachedLocalTicksTile != mapTile)
        {
            float lon = mapTile.Valid && Find.WorldGrid != null ? Find.WorldGrid.LongLatOf(mapTile).x : 0f;
            data.CachedLocalTicksOffset = GenDate.LocalTicksOffsetFromLongitude(lon);
            data.CachedLocalTicksTile = mapTile;
            data.HasCachedLocalTicksOffset = true;
        }
        int dayTick = (int)GenMath.PositiveMod(GenTicks.TicksAbs + data.CachedLocalTicksOffset, 60000L);
        data.CachedDayTick = dayTick;
        data.CachedHourInteger = dayTick / 2500;
        data.HasAnyExtraFactionQuestParts = (Find.QuestManager?.ExtraFactionQuestParts?.Count ?? 0) > 0;
        FastWorkAndSearchPatches.PopulatePlayerHostilesForTick(map, data);

        if (ModsConfig.IdeologyActive && (!data.StyleIndexBuilt || data.StyleIndexDirty))
        {
            RebuildStyleIndex(data);
        }

        // 6. Refresh PlantGrower building cache every 120 ticks (unsigned handles rollback safely)
        EnsurePlantGrowers(data, map, ticksGame);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static List<Building_PlantGrower> EnsurePlantGrowers(Map map)
    {
        if (map == null) return null;
        int ticksGame = FieldAccess.TryGetPlayingTicks(out int t) ? t : 0;
        return EnsurePlantGrowers(GetOrCreate(map), map, ticksGame);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static List<Building_PlantGrower> EnsurePlantGrowers(MapData data, Map map, int ticksGame)
    {
        if (data == null || map == null) return null;
        if (data.PlantGrowersSyncTick < 0 || (uint)(ticksGame - data.PlantGrowersSyncTick) >= 120u)
        {
            data.PlantGrowersSyncTick = ticksGame >= 0 ? ticksGame : 0;
            data.PlantGrowers.Clear();
            List<Building> bList = map.listerBuildings?.allBuildingsColonist;
            if (bList != null)
            {
                for (int i = 0; i < bList.Count; i++)
                {
                    if (bList[i] is Building_PlantGrower pg)
                    {
                        data.PlantGrowers.Add(pg);
                    }
                }
            }
        }
        return data.PlantGrowers;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void InvalidateCell(Map map, IntVec3 c)
    {
        if (map == null) return;
        int mIdx = map.Index;
        MapData[] arr = _byMapIndex;
        if ((uint)mIdx >= (uint)arr.Length) return;
        MapData data = arr[mIdx];
        if (data == null || data.Map != map) return;
        int cellIdx = map.cellIndices.CellToIndex(c);
        if ((uint)cellIdx < (uint)data.CellBeautyPacked.Length)
        {
            Volatile.Write(ref data.CellBeautyPacked[cellIdx], ulong.MaxValue);
        }
    }

    public static void Install(Harmony harmony)
    {
        // Invalidate per-cell beauty & update live pawn cell counts on ThingGrid / TerrainGrid changes
        harmony.Patch(
            AccessTools.Method(typeof(ThingGrid), "RegisterInCell"),
            postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnThingRegisteredInCell)));

        harmony.Patch(
            AccessTools.Method(typeof(ThingGrid), "DeregisterInCell"),
            postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnThingDeregisteredInCell)));

        harmony.Patch(
            AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrain)),
            postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnTerrainChanged)));

        foreach (string terrainMethod in new[] { "SetFoundation", "RemoveFoundation", "RemoveTopLayer", "SetUnderTerrain", "SetTempTerrain", "RemoveTempTerrain" })
        {
            var tm = AccessTools.Method(typeof(TerrainGrid), terrainMethod);
            if (tm != null)
            {
                harmony.Patch(tm, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnTerrainChanged)));
            }
        }

        var remGravTerr = AccessTools.Method(typeof(TerrainGrid), "RemoveGravshipTerrainUnsafe");
        if (remGravTerr != null)
        {
            harmony.Patch(remGravTerr, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnGravshipTerrainRemoved)));
        }

        var gravPlacementType = AccessTools.TypeByName("RimWorld.GravshipPlacementUtility");
        var gravPostSwap = gravPlacementType != null ? AccessTools.Method(gravPlacementType, "PostSwapMap") : null;
        if (gravPostSwap != null)
        {
            harmony.Patch(gravPostSwap, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnGravshipPostSwapMap)));
        }

        var gravUtilType = AccessTools.TypeByName("RimWorld.GravshipUtility");
        var gravGenerate = gravUtilType != null ? AccessTools.Method(gravUtilType, "GenerateGravship") : null;
        if (gravGenerate != null)
        {
            harmony.Patch(gravGenerate,
                prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnGenerateGravshipPrefix)),
                postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnGenerateGravshipPostfix)));
        }

        var stackChanged = AccessTools.Method(typeof(ListerMergeables), nameof(ListerMergeables.Notify_ThingStackChanged));
        if (stackChanged != null)
        {
            harmony.Patch(stackChanged, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnThingStackChanged)));
        }
        var thingSplitOff = AccessTools.Method(typeof(Thing), nameof(Thing.SplitOff), new[] { typeof(int) });
        if (thingSplitOff != null)
        {
            harmony.Patch(thingSplitOff, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnThingSplitOffPostfix)));
        }

        // Replace BeautyUtility.AverageBeautyPerceptible with our thread-safe cell-cached implementation
        _miAverageBeauty = AccessTools.Method(typeof(BeautyUtility), nameof(BeautyUtility.AverageBeautyPerceptible));
        if (_miAverageBeauty != null)
        {
            harmony.Patch(
                _miAverageBeauty,
                prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(AverageBeautyPerceptiblePrefix)) { priority = Priority.Last });
        }

        // Replace IdeoUtility.GetStyleDominanceFromCellsCenteredOn with our fast room/sparse-index thread-safe implementation
        _miGetStyleDomCells = AccessTools.Method(typeof(IdeoUtility), nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn));
        _miGetStyleDomThing = AccessTools.Method(typeof(IdeoUtility), "GetStyleDominance", new[] { typeof(Thing), typeof(Ideo) });
        if (_miGetStyleDomCells != null)
        {
            harmony.Patch(
                _miGetStyleDomCells,
                prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(GetStyleDominancePrefix)) { priority = Priority.Last });
        }

        var setStyleDef = AccessTools.Method(typeof(ThingStyleHelper), nameof(ThingStyleHelper.SetStyleDef));
        if (setStyleDef != null)
        {
            harmony.Patch(setStyleDef, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnThingStyleChanged)));
        }
        var setStylePrecept = AccessTools.Method(typeof(ThingStyleHelper), nameof(ThingStyleHelper.SetStyleSourcePrecept));
        if (setStylePrecept != null)
        {
            harmony.Patch(setStylePrecept, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnThingStyleChanged)));
        }
        foreach (string ideoStyleMethod in new[]
        {
            nameof(IdeoStyleTracker.SetStyleForThingDef),
            nameof(IdeoStyleTracker.ResetStylesForThingDef),
            nameof(IdeoStyleTracker.ResetStyleForThing),
            nameof(IdeoStyleTracker.CopyTo)
        })
        {
            var mIdeoStyle = AccessTools.Method(typeof(IdeoStyleTracker), ideoStyleMethod);
            if (mIdeoStyle != null)
            {
                harmony.Patch(mIdeoStyle, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(InvalidateAllMapsStyleCaches)));
            }
        }
        foreach (string ideoReformMethod in new[]
        {
            nameof(Ideo.RecachePrecepts),
            nameof(Ideo.RecachePossibleBuildables)
        })
        {
            var mIdeoReform = AccessTools.Method(typeof(Ideo), ideoReformMethod);
            if (mIdeoReform != null)
            {
                harmony.Patch(mIdeoReform, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(InvalidateAllMapsStyleCaches)));
            }
        }

        // Replace GenTicks.GetCameraUpdateRate with O(1) precomputed camera CellRect lookup
        _miGetCameraUpdateRate = AccessTools.Method(typeof(GenTicks), nameof(GenTicks.GetCameraUpdateRate));
        if (_miGetCameraUpdateRate != null)
        {
            harmony.Patch(
                _miGetCameraUpdateRate,
                prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(GetCameraUpdateRatePrefix)) { priority = Priority.Last });
        }

        // Door open/close invalidation for line-of-sight & room caches
        var doorOpened = AccessTools.Method(typeof(MapEvents), nameof(MapEvents.Notify_DoorOpened));
        if (doorOpened != null) harmony.Patch(doorOpened, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnDoorStateChanged)));
        var doorClosed = AccessTools.Method(typeof(MapEvents), nameof(MapEvents.Notify_DoorClosed));
        if (doorClosed != null) harmony.Patch(doorClosed, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnDoorStateChanged)));

        // Fast SteadyEnvironmentEffectsTick (eliminates ~38x/tick redundant TryRebuildDirtyRegionsAndRooms, TerrainAt, empty sandGrid/snowGrid/gasGrid ops!)
        _miSteadyTick = AccessTools.Method(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.SteadyEnvironmentEffectsTick));
        _miDoCellSteady = AccessTools.Method(typeof(SteadyEnvironmentEffects), "DoCellSteadyEffects", new[] { typeof(IntVec3) });
        _miTryDoDeteriorate = AccessTools.Method(typeof(SteadyEnvironmentEffects), "TryDoDeteriorate");
        _miSteadyMeltAmountAt = AccessTools.Method(typeof(SteadyEnvironmentEffects), "MeltAmountAt", new[] { typeof(float) });
        _miSteadyProtectedByEdifice = AccessTools.Method(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.ProtectedByEdifice));
        _miSteadyDoDeterDamage = AccessTools.Method(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.DoDeteriorationDamage));
        _miGasDoSteady = AccessTools.Method(typeof(GasUtility), nameof(GasUtility.DoSteadyEffects));
        _miGameCondDoSteady = AccessTools.Method(typeof(GameConditionManager), nameof(GameConditionManager.DoSteadyEffects));
        _miFinalDeteriorationRate4 = AccessTools.Method(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.FinalDeteriorationRate), new[] { typeof(Thing), typeof(List<string>) });
        _miFinalDeteriorationRate5 = AccessTools.Method(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.FinalDeteriorationRate), new[] { typeof(Thing), typeof(bool), typeof(bool), typeof(TerrainDef), typeof(List<string>) });
        _miEnvTransformValue = AccessTools.Method(typeof(StatPart_EnvironmentalEffects), nameof(StatPart_EnvironmentalEffects.TransformValue));
        _miStatGetValueReq = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(StatRequest), typeof(bool) });
        _miStatGetValueThing = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(Thing), typeof(bool), typeof(int) });
        _miStatGetValueUnfinalized = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValueUnfinalized), new[] { typeof(StatRequest), typeof(bool) });
        _miStatFinalizeValue = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.FinalizeValue));
        _miStatExtGetValue = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue), new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) });
        if (_miSteadyTick != null) harmony.Patch(_miSteadyTick, prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(SteadyEnvironmentEffectsTickPrefix)) { priority = Priority.Last });

        // Track SnowGrid / SandGrid non-empty state accurately across save-loads & runtime writes
        var miSnowAdd = AccessTools.Method(typeof(SnowGrid), nameof(SnowGrid.AddDepth));
        if (miSnowAdd != null) harmony.Patch(miSnowAdd, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnSnowDepthWritten)));
        var miSnowSet = AccessTools.Method(typeof(SnowGrid), nameof(SnowGrid.SetDepth));
        if (miSnowSet != null) harmony.Patch(miSnowSet, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnSnowDepthWritten)));
        var miSnowExp = AccessTools.Method(typeof(SnowGrid), nameof(SnowGrid.ExposeData));
        if (miSnowExp != null) harmony.Patch(miSnowExp, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnSnowExposed)));

        var miSandAdd = AccessTools.Method(typeof(SandGrid), nameof(SandGrid.AddDepth));
        if (miSandAdd != null) harmony.Patch(miSandAdd, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnSandDepthWritten)));
        var miSandSet = AccessTools.Method(typeof(SandGrid), nameof(SandGrid.SetDepth));
        if (miSandSet != null) harmony.Patch(miSandSet, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnSandDepthWritten)));
        var miSandExp = AccessTools.Method(typeof(SandGrid), nameof(SandGrid.ExposeData));
        if (miSandExp != null) harmony.Patch(miSandExp, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnSandExposed)));

        RefreshExternalPatchFlags();
    }

    public static void OnThingSplitOffPostfix(Thing __instance)
    {
        if (__instance == null || __instance.Spawned) return; // Spawned items already fired ListerMergeables.Notify_ThingStackChanged
        OnThingStackChanged(__instance);
    }

    public static void OnThingStackChanged(Thing t)
    {
        if (t == null) return;
        FastStatCache.BumpThingVersion(t);
        FastWorkAndSearchPatches.BumpWorkEpoch();
        Map map = t.Map ?? t.MapHeld;
        if (map != null)
        {
            MapData d = GetOrCreate(map);
            if (d != null) d.ItemChangeEpoch++;
        }
    }

    private static float CalcMeltAmount(float temperature)
    {
        if (temperature < 0f) return 0f;
        if (temperature < 10f) return temperature * temperature * 0.0058f * 0.1f;
        return temperature * 0.0058f;
    }

    public static bool SteadyEnvironmentEffectsTickPrefix(SteadyEnvironmentEffects __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extSteadyEnv || __instance == null) return true;
        Map map = FieldAccess.SteadyEnvMap(__instance);
        if (map == null) return true;

        int ticksGame = Find.TickManager.TicksGame;
        if ((float)ticksGame % 97f == 0f && Rand.Chance(0.02f))
        {
            FieldAccess.CallSteadyRollForRainFire(__instance);
        }

        float outdoorMelt = CalcMeltAmount(map.mapTemperature.OutdoorTemp);
        float snowRate = map.weatherManager.SnowRate;
        float rainRate = map.weatherManager.RainRate;
        float sandRate = map.weatherManager.SandRate;
        FieldAccess.SteadyEnvOutdoorMelt(__instance) = outdoorMelt;
        FieldAccess.SteadyEnvSnowRate(__instance) = snowRate;
        FieldAccess.SteadyEnvRainRate(__instance) = rainRate;
        FieldAccess.SteadyEnvSandRate(__instance) = sandRate;

        MapData mapData = GetOrCreate(map);
        EnsureTerrainFlags(mapData, map, ticksGame);
        EnsureSnowSandFlags(mapData, map);

        int num = UnityEngine.Mathf.CeilToInt(map.Area * 0.0006f);
        int area = map.Area;
        ref int cycleIndex = ref FieldAccess.SteadyEnvCycleIndex(__instance);
        RegionGrid regionGrid = map.regionGrid;
        RoofGrid roofGrid = map.roofGrid;
        TerrainGrid terrainGrid = map.terrainGrid;
        ThingGrid thingGrid = map.thingGrid;
        EdificeGrid edificeGrid = map.edificeGrid;
        SnowGrid snowGrid = map.snowGrid;
        SandGrid sandGrid = ModsConfig.OdysseyActive ? map.sandGrid : null;

        bool hasAnySnow = snowGrid != null && (mapData == null || mapData.HasAnySnow);
        bool needSnow = snowRate > 0.001f || hasAnySnow;
        bool hasAnySand = sandGrid != null && (mapData == null || mapData.HasAnySand);
        bool needSand = sandGrid != null && (sandRate > 0.001f || hasAnySand);
        bool hasSpecialTerrain = mapData == null || mapData.HasSpecialSteadyTerrain;
        bool hasGas = map.gasGrid?.CalculateGasEffects == true;
        GameConditionManager gcm = map.gameConditionManager;
        bool hasGameCond = gcm != null && (gcm.ActiveConditions.Count > 0 || (Find.World?.gameConditionManager?.ActiveConditions.Count > 0));

        bool regionsRebuilt = false;
        if (map.regionAndRoomUpdater.AnythingToRebuild)
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            regionsRebuilt = true;
        }
        else
        {
            regionsRebuilt = true;
        }

        bool anySuperheatedRoom = false;
        IReadOnlyList<Room> allRooms = regionGrid.AllRooms;
        for (int r = 0; r < allRooms.Count; r++)
        {
            Room rm = allRooms[r];
            if (rm != null && !rm.UsesOutdoorTemperature && rm.Temperature > 240f)
            {
                anySuperheatedRoom = true;
                break;
            }
        }

        bool canSkipCellWithoutThings = !needSnow && !needSand && !anySuperheatedRoom && !hasGameCond && !hasGas;
        bool skipZeroEnvDeter = _canSkipZeroEnvDeterioration;
        bool skipZeroBaseDeter = _canSkipZeroBaseDeterioration;

        CellIndices cellIndices = map.cellIndices;
        List<IntVec3> allRandomCells = map.cellsInRandomOrder.GetAll();
        bool destroyedAny = false;

        for (int i = 0; i < num; i++)
        {
            if (cycleIndex >= area)
            {
                cycleIndex = 0;
                if (mapData != null && ((hasAnySnow && snowRate <= 0.001f) || (hasAnySand && sandRate <= 0.001f)))
                {
                    mapData.SnowSandFlagsDirty = true;
                }
            }
            IntVec3 c = allRandomCells[cycleIndex];
            cycleIndex++;

            int cIdx = cellIndices.CellToIndex(c);
            List<Thing> thingList = thingGrid.ThingsListAtFast(cIdx);
            int thingCount = thingList.Count;

            if (canSkipCellWithoutThings)
            {
                bool anyRelevantThing = false;
                for (int tIdx = 0; tIdx < thingCount; tIdx++)
                {
                    Thing t = thingList[tIdx];
                    if (t is Filth || t is Corpse)
                    {
                        anyRelevantThing = true;
                        break;
                    }
                    if (t.def.CanEverDeteriorate)
                    {
                        if (skipZeroBaseDeter && IsGuaranteedZeroBaseDeterioration(t)) continue;
                        anyRelevantThing = true;
                        break;
                    }
                }

                TerrainDef terrainFast = hasSpecialTerrain ? terrainGrid.TerrainAt(cIdx) : null;
                bool cellSpecial = terrainFast != null && IsSpecialSteadyTerrainDef(terrainFast);
                if (!anyRelevantThing && !cellSpecial) continue;

                if (anyRelevantThing || (cellSpecial && terrainFast.heatPerTick > 0f))
                {
                    if (destroyedAny || !regionsRebuilt)
                    {
                        if (map.regionAndRoomUpdater.AnythingToRebuild)
                        {
                            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                        }
                        destroyedAny = false;
                        regionsRebuilt = true;
                    }

                    Room roomFast = regionGrid.GetValidRegionAt_NoRebuild(c)?.Room;
                    if (roomFast != null)
                    {
                        bool usesOutdoorFast = roomFast.UsesOutdoorTemperature;
                        if (anyRelevantThing)
                        {
                            bool roofedFast = roofGrid.Roofed(cIdx);
                            Building edificeFast = null;
                            bool edificeFetched = false;

                            for (int tIdx = thingList.Count - 1; tIdx >= 0; tIdx--)
                            {
                                Thing thing = thingList[tIdx];
                                if (thing is Filth filth)
                                {
                                    if (!roofedFast && thing.def.filth.rainWashes && Rand.Chance(rainRate))
                                    {
                                        filth.ThinFilth();
                                    }
                                    if (filth.DisappearAfterTicks != 0 && filth.TicksSinceThickened > filth.DisappearAfterTicks && !filth.Destroyed)
                                    {
                                        filth.Destroy();
                                    }
                                }
                                else if (thing is Corpse)
                                {
                                    terrainFast ??= terrainGrid.TerrainAt(cIdx);
                                    FieldAccess.CallSteadyTryDoDeteriorate(__instance, thing, roofedFast, usesOutdoorFast, terrainFast);
                                    if (thing.Destroyed) destroyedAny = true;
                                }
                                else if (thing.def.CanEverDeteriorate)
                                {
                                    if (skipZeroBaseDeter && IsGuaranteedZeroBaseDeterioration(thing))
                                    {
                                        continue;
                                    }
                                    terrainFast ??= terrainGrid.TerrainAt(cIdx);
                                    if (skipZeroEnvDeter && thing.Spawned && thing.Position == c && thing.def.deteriorateFromEnvironmentalEffects)
                                    {
                                        if (roofedFast && !usesOutdoorFast && terrainFast.extraDeteriorationFactor == 0f)
                                        {
                                            continue;
                                        }
                                        if (!edificeFetched)
                                        {
                                            edificeFast = edificeGrid[cIdx];
                                            edificeFetched = true;
                                        }
                                        if (edificeFast != null && edificeFast.def.building != null && edificeFast.def.building.preventDeteriorationOnTop)
                                        {
                                            continue;
                                        }
                                    }
                                    FieldAccess.CallSteadyTryDoDeteriorate(__instance, thing, roofedFast, usesOutdoorFast, terrainFast);
                                    if (thing.Destroyed) destroyedAny = true;
                                }
                            }
                        }

                        if (!usesOutdoorFast && cellSpecial && terrainFast.heatPerTick > 0f)
                        {
                            GenTemperature.PushHeat(c, map, terrainFast.heatPerTick * 1666.6666f);
                        }
                    }
                }

                if (cellSpecial)
                {
                    if (terrainFast.throwFleckChance > 0f && Rand.Chance(terrainFast.throwFleckChance))
                    {
                        FleckCreationData dataStatic = FleckMaker.GetDataStatic(c.ToVector3Shifted(), map, terrainFast.fleckData.fleck, terrainFast.fleckData.scaleRange.RandomInRange);
                        dataStatic.velocitySpeed = terrainFast.fleckData.velocitySpeedRange.RandomInRange;
                        dataStatic.velocityAngle = terrainFast.fleckData.velocityAngleRange.RandomInRange;
                        dataStatic.rotationRate = terrainFast.fleckData.rotationSpeedRange.RandomInRange;
                        if (!terrainFast.fleckData.solidTicksRange.IsZeros)
                        {
                            dataStatic.solidTimeOverride = terrainFast.fleckData.solidTicksRange.RandomInRange;
                        }
                        map.flecks.CreateFleck(dataStatic);
                    }
                    if (terrainFast.igniteRadius > 0f)
                    {
                        foreach (IntVec3 item in GenRadial.RadialCellsAround(c, terrainFast.igniteRadius, useCenter: true))
                        {
                            if (item.InBounds(map) && Rand.Chance(0.03f) && Rand.Chance(FireUtility.ChanceToStartFireIn(item, map)))
                            {
                                FireUtility.TryStartFireIn(item, map, 0.1f, null);
                            }
                        }
                    }
                }
                continue;
            }

            if (destroyedAny || !regionsRebuilt)
            {
                if (map.regionAndRoomUpdater.AnythingToRebuild)
                {
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                }
                destroyedAny = false;
                regionsRebuilt = true;
            }

            Room room = regionGrid.GetValidRegionAt_NoRebuild(c)?.Room;
            bool usesOutdoorTemp = room?.UsesOutdoorTemperature ?? false;

            bool roofed = roofGrid.Roofed(cIdx);
            TerrainDef terrain = terrainGrid.TerrainAt(cIdx);

            if (room == null || usesOutdoorTemp)
            {
                if (hasAnySnow && outdoorMelt > 0f && snowGrid.GetDepth(c) > 0f)
                {
                    snowGrid.AddDepth(c, 0f - outdoorMelt);
                }
                if (!roofed)
                {
                    if (snowRate > 0.001f)
                    {
                        __instance.AddFallenSnowAt(c, 0.046f * snowRate);
                        hasAnySnow = true;
                    }
                    if (sandGrid != null)
                    {
                        if (sandRate > 0.001f)
                        {
                            __instance.AddFallenSandAt(c, 0.046f * sandRate);
                            hasAnySand = true;
                        }
                        else if (hasAnySand && sandGrid.GetDepth(c) > 0f)
                        {
                            sandGrid.AddDepth(c, -1f / 180f);
                        }
                    }
                }
                if (hasSpecialTerrain && terrain.meltSnowRadius > 0f && hasAnySnow)
                {
                    WeatherBuildupUtility.AddSnowRadial(c, map, terrain.meltSnowRadius, -0.06f);
                }
            }

            if (room != null)
            {
                Building edifice = null;
                bool edificeFetched = false;
                for (int tIdx = thingList.Count - 1; tIdx >= 0; tIdx--)
                {
                    Thing thing = thingList[tIdx];
                    if (thing is Filth filth)
                    {
                        if (!roofed && thing.def.filth.rainWashes && Rand.Chance(rainRate))
                        {
                            filth.ThinFilth();
                        }
                        if (filth.DisappearAfterTicks != 0 && filth.TicksSinceThickened > filth.DisappearAfterTicks && !filth.Destroyed)
                        {
                            filth.Destroy();
                        }
                    }
                    else if (thing is Corpse)
                    {
                        FieldAccess.CallSteadyTryDoDeteriorate(__instance, thing, roofed, usesOutdoorTemp, terrain);
                        if (thing.Destroyed) destroyedAny = true;
                    }
                    else if (thing.def.CanEverDeteriorate)
                    {
                        if (skipZeroBaseDeter && IsGuaranteedZeroBaseDeterioration(thing))
                        {
                            continue;
                        }
                        if (skipZeroEnvDeter && thing.Spawned && thing.Position == c && thing.def.deteriorateFromEnvironmentalEffects)
                        {
                            if (roofed && !usesOutdoorTemp && terrain.extraDeteriorationFactor == 0f)
                            {
                                continue;
                            }
                            if (!edificeFetched)
                            {
                                edifice = edificeGrid[cIdx];
                                edificeFetched = true;
                            }
                            if (edifice != null && edifice.def.building != null && edifice.def.building.preventDeteriorationOnTop)
                            {
                                continue;
                            }
                        }
                        FieldAccess.CallSteadyTryDoDeteriorate(__instance, thing, roofed, usesOutdoorTemp, terrain);
                        if (thing.Destroyed) destroyedAny = true;
                    }
                }

                if (!usesOutdoorTemp)
                {
                    float temperature = room.Temperature;
                    if (temperature > 0f)
                    {
                        if (hasAnySnow)
                        {
                            float melt = CalcMeltAmount(temperature);
                            if (melt > 0f && snowGrid.GetDepth(c) > 0f)
                            {
                                snowGrid.AddDepth(c, 0f - melt);
                            }
                        }
                        if (temperature > 240f)
                        {
                            float val = Rand.Value;
                            if (val < UnityEngine.Mathf.InverseLerp(240f, 1000f, temperature) * 0.7f && Rand.Chance(FireUtility.ChanceToStartFireIn(c, map)))
                            {
                                FireUtility.TryStartFireIn(c, map, 0.1f, null);
                            }
                            if (val < 0.33f)
                            {
                                FleckMaker.ThrowHeatGlow(c, map, 2.3f);
                            }
                        }
                    }
                    if (hasSpecialTerrain && terrain.heatPerTick > 0f)
                    {
                        GenTemperature.PushHeat(c, map, terrain.heatPerTick * 1666.6666f);
                    }
                    if (hasAnySand && sandGrid.GetDepth(c) > 0f)
                    {
                        sandGrid.AddDepth(c, -1f / 180f);
                    }
                }
            }

            if (hasSpecialTerrain)
            {
                if (terrain.throwFleckChance > 0f && Rand.Chance(terrain.throwFleckChance))
                {
                    FleckCreationData dataStatic = FleckMaker.GetDataStatic(c.ToVector3Shifted(), map, terrain.fleckData.fleck, terrain.fleckData.scaleRange.RandomInRange);
                    dataStatic.velocitySpeed = terrain.fleckData.velocitySpeedRange.RandomInRange;
                    dataStatic.velocityAngle = terrain.fleckData.velocityAngleRange.RandomInRange;
                    dataStatic.rotationRate = terrain.fleckData.rotationSpeedRange.RandomInRange;
                    if (!terrain.fleckData.solidTicksRange.IsZeros)
                    {
                        dataStatic.solidTimeOverride = terrain.fleckData.solidTicksRange.RandomInRange;
                    }
                    map.flecks.CreateFleck(dataStatic);
                }

                if (terrain.igniteRadius > 0f)
                {
                    foreach (IntVec3 item in GenRadial.RadialCellsAround(c, terrain.igniteRadius, useCenter: true))
                    {
                        if (item.InBounds(map) && Rand.Chance(0.03f) && Rand.Chance(FireUtility.ChanceToStartFireIn(item, map)))
                        {
                            FireUtility.TryStartFireIn(item, map, 0.1f, null);
                        }
                    }
                }
            }

            if (hasGameCond)
            {
                gcm.DoSteadyEffects(c, map);
            }
            if (hasGas)
            {
                GasUtility.DoSteadyEffects(c, map);
            }
        }

        return false;
    }

    public static void OnDoorStateChanged(Building_Door door)
    {
        Map map = door?.Map;
        if (map == null) return;
        MapData data = GetOrCreate(map);
        if (data != null)
        {
            data.ObstacleEpoch++;
            if (data.ObstacleEpoch <= 0) data.ObstacleEpoch = 1;
            data.RoomStyleCache.Clear();
        }
    }

    public static bool GetCameraUpdateRatePrefix(Thing thing, ref int __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extCameraUpdateRate || thing == null) return true;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        Map map = thing.Spawned ? thing.Map : thing.MapHeld;
        if (map == null)
        {
            __result = 15;
            return false;
        }

        MapData data = GetOrCreate(map);
        if (data == null || data.PreparedTick != ticksGame) return true;

        if (!data.IsCurrentDrawnMap)
        {
            __result = 15;
            return false;
        }

        IntVec3 pos = thing.Spawned ? thing.Position : thing.PositionHeld;
        __result = data.PaddedCameraRect.Contains(pos) ? data.CameraUpdateRate : 15;
        return false;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    private static extern ref Map ThingGridMap(ThingGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    private static extern ref Map TerrainGridMap(TerrainGrid instance);

    public static void OnThingRegisteredInCell(ThingGrid __instance, Thing t, IntVec3 c)
    {
        if (t == null) return;
        Map map = ThingGridMap(__instance);
        if (t is Pawn && map != null)
        {
            MapData pd = GetOrCreate(map);
            if (pd != null)
            {
                int idx = map.cellIndices.CellToIndex(c);
                if ((uint)idx < (uint)pd.PawnCountPerCell.Length)
                {
                    if (pd.PawnCountPerCell[idx] == 0)
                    {
                        if (pd.DirtyPawnCellCount >= pd.DirtyPawnCellIndices.Length)
                        {
                            Array.Resize(ref pd.DirtyPawnCellIndices, pd.DirtyPawnCellIndices.Length * 2);
                        }
                        pd.DirtyPawnCellIndices[pd.DirtyPawnCellCount++] = idx;
                    }
                    if (pd.PawnCountPerCell[idx] < 250) pd.PawnCountPerCell[idx]++;
                }
            }
            return;
        }
        OnNonPawnCellChanged(map, t, c, isDeregister: false);
    }

    public static void OnThingDeregisteredInCell(ThingGrid __instance, Thing t, IntVec3 c)
    {
        if (t == null) return;
        Map map = ThingGridMap(__instance);
        if (t is Pawn && map != null)
        {
            MapData pd = GetOrCreate(map);
            if (pd != null)
            {
                int idx = map.cellIndices.CellToIndex(c);
                if ((uint)idx < (uint)pd.PawnCountPerCell.Length && pd.PawnCountPerCell[idx] > 0)
                {
                    pd.PawnCountPerCell[idx]--;
                }
            }
            return;
        }
        OnNonPawnCellChanged(map, t, c, isDeregister: true);
    }

    private static void OnNonPawnCellChanged(Map map, Thing t, IntVec3 c, bool isDeregister)
    {
        ThingCategory cat = t.def.category;
        if (isDeregister)
        {
            if (cat != ThingCategory.Projectile && cat != ThingCategory.Mote && cat != ThingCategory.Gas)
            {
                _lastDeregStaticThing = t;
                if (map != null && cat != ThingCategory.Filth)
                {
                    SpatialChunkIndex.BumpStaticThingMoveEpoch(map);
                }
            }
        }
        else if (map != null && c == t.Position)
        {
            bool detectedMove = ReferenceEquals(_lastDeregStaticThing, t);
            if (detectedMove)
            {
                _lastDeregStaticThing = null;
            }
            SpatialChunkIndex.OnStaticThingRegisteredAtPosition(map, t, detectedMove);
        }
        // Separate Filth drops (which happen constantly in combat/dirt) from Haul/Repair/Animal scanner epoch, and ignore filth outside Home area!
        if (cat == ThingCategory.Filth)
        {
            if (map == null || map.areaManager?.Home == null || map.areaManager.Home[c])
            {
                FastWorkAndSearchPatches.BumpCleanFilthEpoch();
            }
        }
        else if (cat != ThingCategory.Mote && cat != ThingCategory.Projectile && cat != ThingCategory.Plant)
        {
            FastWorkAndSearchPatches.BumpWorkEpoch();
        }
        // Only removing an item/corpse/building from a cell can free space in a previously full stockpile!
        if (isDeregister && map != null && (cat == ThingCategory.Item || cat == ThingCategory.Building || t is Corpse))
        {
            MapData d = GetOrCreate(map);
            if (d != null) d.ItemChangeEpoch++;
        }
        if (map != null && (t.def.fillPercent > 0f || t.def.passability == Traversability.Impassable))
        {
            MapData od = GetOrCreate(map);
            if (od != null)
            {
                od.ObstacleEpoch++;
                if (od.ObstacleEpoch <= 0) od.ObstacleEpoch = 1;
            }
        }
        if (map != null && (t is Building_Door || t is IPathFindCostProvider))
        {
            PathFinder pf = map.pathFinder;
            if (pf != null && !FieldAccess.PathFinderDisposed(pf))
            {
                FieldAccess.PathFinderCachedTick(pf) = -1;
            }
        }
        if (BeautyUtility.BeautyRelevant(t.def.category))
        {
            InvalidateCell(map, c);
            if (t.def.category == ThingCategory.Building && map != null)
            {
                MapData data = GetOrCreate(map);
                if (data != null)
                {
                    data.ObstacleEpoch++;
                    if (data.ObstacleEpoch <= 0) data.ObstacleEpoch = 1;
                    if (t is Building_PlantGrower)
                    {
                        data.PlantGrowersSyncTick = -999;
                    }
                }
            }
        }
        if (map != null)
        {
            if (t is Building_PlantGrower)
            {
                MapData pgData = GetOrCreate(map);
                if (pgData != null) pgData.PlantGrowersSyncTick = -999;
            }
            if (t is Fire)
            {
                MapData fData = GetOrCreate(map);
                if (fData != null) fData.FireCountDirty = true;
            }
            if (ModsConfig.OdysseyActive && ThingDefOf.GravEngine != null && t.def == ThingDefOf.GravEngine)
            {
                MapData gData = GetOrCreate(map);
                if (gData != null) gData.GravEngineDirty = true;
            }
            if (t is Corpse || t is IObservedThoughtGiver || (t.def.building != null && !t.def.building.isNaturalRock && FastColonyThoughtCache.DefCanHaveTerrorSource(t.def)))
            {
                MapData obsData = GetOrCreate(map);
                if (obsData != null)
                {
                    obsData.ObserveEpoch++;
                    if (obsData.ObserveEpoch <= 0) obsData.ObserveEpoch = 1;
                }
            }
            if (ModsConfig.IdeologyActive)
            {
                if (ThingDefOf.Skullspike != null && t.def == ThingDefOf.Skullspike)
                {
                    MapData skData = GetOrCreate(map);
                    if (skData != null)
                    {
                        skData.SkullspikesDirty = true;
                        if (!isDeregister) skData.HasSkullspikes = true;
                    }
                }
                if (ThingHasActiveStylePotential(t))
                {
                    MapData stData = GetOrCreate(map);
                    if (stData != null)
                    {
                        UpdateStyledCellIncremental(stData, c);
                        stData.RoomStyleCache.Clear();
                        stData.StyleEpoch = (stData.StyleEpoch + 1) & 0xFFFFF;
                        if (stData.StyleEpoch == 0) stData.StyleEpoch = 1;
                    }
                }
            }
        }
    }

    public static void OnThingStyleChanged(Thing thing)
    {
        if (thing == null) return;
        if (thing.ParentHolder is CompRelicContainer crc && crc.parent != null)
        {
            thing = crc.parent;
        }
        Map map = thing.Map ?? thing.MapHeld;
        if (map == null) return;
        MapData data = GetOrCreate(map);
        if (data != null)
        {
            if (data.StyleIndexBuilt && !data.StyleIndexDirty && thing.Spawned)
            {
                CellRect rect = thing.OccupiedRect();
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    for (int x = rect.minX; x <= rect.maxX; x++)
                    {
                        UpdateStyledCellIncremental(data, new IntVec3(x, 0, z));
                    }
                }
            }
            else
            {
                data.StyleIndexDirty = true;
            }
            data.RoomStyleCache.Clear();
            data.StyleEpoch = (data.StyleEpoch + 1) & 0xFFFFF;
            if (data.StyleEpoch == 0) data.StyleEpoch = 1;
        }
    }

    public static void InvalidateAllMapsStyleCaches()
    {
        MapData[] arr = _byMapIndex;
        for (int i = 0; i < arr.Length; i++)
        {
            MapData data = arr[i];
            if (data == null) continue;
            data.RoomStyleCache.Clear();
            data.StyleIndexDirty = true;
            data.StyleEpoch = (data.StyleEpoch + 1) & 0xFFFFF;
            if (data.StyleEpoch == 0) data.StyleEpoch = 1;
        }
    }

    public static void OnTerrainChanged(TerrainGrid __instance, IntVec3 c)
    {
        Map map = TerrainGridMap(__instance);
        InvalidateCell(map, c);
        MapData data = GetOrCreate(map);
        if (data != null)
        {
            data.TerrainChangeEpoch++;
            if (data.TerrainChangeEpoch <= 0) data.TerrainChangeEpoch = 1;
            TerrainDef td = map != null && c.InBounds(map) ? __instance.TerrainAt(c) : null;
            if (!data.TerrainFlagsDirty)
            {
                TerrainDef tempTd = map != null && c.InBounds(map) ? __instance.TempTerrainAt(c) : null;
                if (tempTd != null)
                {
                    data.HasAnyTempTerrain = true;
                    if (ModsConfig.OdysseyActive && tempTd == TerrainDefOf.ThinIce)
                    {
                        data.HasAnyThinIce = true;
                    }
                }
                else if (data.HasAnyThinIce || data.HasAnyTempTerrain)
                {
                    if (data.ThinIceRescanTick < 0 && FieldAccess.TryGetPlayingTicks(out int tNow))
                    {
                        data.ThinIceRescanTick = tNow + 120;
                    }
                }

                if (td != null)
                {
                    if (td.canFreeze) data.HasAnyFreezeableTerrain = true;
                    if (IsSpecialSteadyTerrainDef(td)) data.HasSpecialSteadyTerrain = true;
                }
            }
            if (ModsConfig.IdeologyActive)
            {
                if (data.StyleIndexBuilt && !data.StyleIndexDirty)
                {
                    UpdateStyledCellIncremental(data, c);
                }
                else
                {
                    if (data.StyledCellCount > 0 || !data.StyleIndexBuilt || TerrainHasStyleDominance(td))
                    {
                        data.StyleIndexDirty = true;
                    }
                }
            }
            data.RoomStyleCache.Clear();
            data.StyleEpoch = (data.StyleEpoch + 1) & 0xFFFFF;
            if (data.StyleEpoch == 0) data.StyleEpoch = 1;
        }
    }

    public static void OnGravshipTerrainRemoved(TerrainGrid __instance, IntVec3 cell) =>
        OnTerrainChanged(__instance, cell);

    public static void OnSnowDepthWritten(SnowGrid __instance, float __1)
    {
        if (__1 <= 0f || __instance == null) return;
        Map map = FieldAccess.SnowGridMap(__instance);
        MapData data = GetOrCreate(map);
        if (data != null) data.HasAnySnow = true;
    }

    public static void OnSnowExposed(SnowGrid __instance)
    {
        if (__instance == null) return;
        Map map = FieldAccess.SnowGridMap(__instance);
        MapData data = GetOrCreate(map);
        if (data != null) data.SnowSandFlagsDirty = true;
    }

    public static void OnSandDepthWritten(SandGrid __instance, float __1)
    {
        if (__1 <= 0f || __instance == null) return;
        Map map = FieldAccess.SandGridMap(__instance);
        MapData data = GetOrCreate(map);
        if (data != null) data.HasAnySand = true;
    }

    public static void OnSandExposed(SandGrid __instance)
    {
        if (__instance == null) return;
        Map map = FieldAccess.SandGridMap(__instance);
        MapData data = GetOrCreate(map);
        if (data != null) data.SnowSandFlagsDirty = true;
    }

    public static void ReindexMap(Map map)
    {
        if (map == null) return;
        RemoveMap(map);
        if (UnityData.IsInMainThread && FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            PrepareMapForTick(map, ticksGame);
        }
        else
        {
            GetOrCreate(map);
        }
    }

    public static void InvalidateMapForGravshipTransit(Map targetMap)
    {
        FastWorkAndSearchPatches.OnGravshipLanded();
        if (targetMap != null)
        {
            SpatialChunkIndex.RemoveMap(targetMap);
            FastColonyThoughtCache.RemoveMap(targetMap);
            FastPathFinderPatches.InvalidateMapForGravshipLanding(targetMap);
            FastMapAndWorldPatches.RemoveMap(targetMap);
            FastFrameRenderPatches.RemoveMap(targetMap);
            ReindexMap(targetMap);
        }
        UI.ColonistBarGrouping.MarkColonistsDirtySafe();
    }

    public static void OnGenerateGravshipPrefix(object __0, out Map __state)
    {
        Thing eng = __0 as Thing;
        __state = eng?.Map ?? eng?.MapHeld;
    }

    public static void OnGenerateGravshipPostfix(Map __state)
    {
        InvalidateMapForGravshipTransit(__state);
    }

    public static void OnGravshipPostSwapMap(object __0, List<Thing> __1)
    {
        Map landingMap = null;
        if (__0 is Gravship gs)
        {
            landingMap = gs.Engine?.Map ?? gs.Engine?.MapHeld;
            if (landingMap == null && gs.Pawns != null)
            {
                foreach (Pawn p in gs.Pawns)
                {
                    landingMap = p?.Map ?? p?.MapHeld;
                    if (landingMap != null) break;
                }
            }
        }
        if (landingMap == null && __1 != null)
        {
            for (int i = 0; i < __1.Count; i++)
            {
                Thing t = __1[i];
                landingMap = t?.Map ?? t?.MapHeld;
                if (landingMap != null) break;
            }
        }
        landingMap ??= Find.CurrentMap;

        InvalidateMapForGravshipTransit(landingMap);
    }

    public static bool AverageBeautyPerceptiblePrefix(IntVec3 root, Map map, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || ModCompatibility.MultiFloorSingleMapActive || _extAverageBeauty)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;
        __result = ComputeAverageBeautyThreadSafe(root, map, ticksGame);
        return false;
    }

    public static float ComputeAverageBeautyThreadSafe(IntVec3 root, Map map, int ticksGame)
    {
        if (map == null || !root.IsValid || !root.InBounds(map))
        {
            return 0f;
        }

        Region rootReg = map.regionGrid.GetValidRegionAt_NoRebuild(root);
        Room rootRoom = rootReg?.Room;
        if (rootRoom == null)
        {
            return 0f;
        }

        MapData data = GetOrCreate(map);
        HashSet<Room> visibleRooms = _tVisibleRooms ??= new HashSet<Room>(8);
        HashSet<Thing> countedMulti = _tCountedThings ??= new HashSet<Thing>(16);
        visibleRooms.Clear();
        countedMulti.Clear();

        visibleRooms.Add(rootRoom);
        if (rootRoom.IsDoorway && rootRoom.FirstRegion != null)
        {
            foreach (Region neighbor in rootRoom.FirstRegion.Neighbors)
            {
                if (neighbor?.Room != null)
                {
                    visibleRooms.Add(neighbor.Room);
                }
            }
        }

        CellIndices cellIndices = map.cellIndices;
        RegionGrid regGrid = map.regionGrid;
        FogGrid fogGrid = map.fogGrid;
        IntVec3[] radial = GenRadial.RadialPattern;
        IntVec3[] adj = GenAdj.AdjacentCells;
        int mapSizeX = map.Size.x;
        int mapSizeZ = map.Size.z;

        float sum = 0f;
        int cellCount = 0;

        for (int i = 0; i < SampleNumCellsBeauty; i++)
        {
            IntVec3 c = root + radial[i];
            if ((uint)c.x >= (uint)mapSizeX || (uint)c.z >= (uint)mapSizeZ)
            {
                continue;
            }
            if (fogGrid.IsFogged(c))
            {
                continue;
            }

            Room cRoom = regGrid.GetValidRegionAt_NoRebuild(c)?.Room;
            if (cRoom == null || !visibleRooms.Contains(cRoom))
            {
                bool adjVisible = false;
                for (int j = 0; j < 8; j++)
                {
                    IntVec3 ac = c + adj[j];
                    if ((uint)ac.x < (uint)mapSizeX && (uint)ac.z < (uint)mapSizeZ)
                    {
                        Room ar = regGrid.GetValidRegionAt_NoRebuild(ac)?.Room;
                        if (ar != null && visibleRooms.Contains(ar))
                        {
                            adjVisible = true;
                            break;
                        }
                    }
                }
                if (!adjVisible) continue;
            }

            sum += EvaluateCellBeautyCached(c, cellIndices.CellToIndex(c), cRoom, map, data, ticksGame, countedMulti);
            cellCount++;
        }

        visibleRooms.Clear();
        countedMulti.Clear();
        return cellCount == 0 ? 0f : (sum / cellCount);
    }

    private static float EvaluateCellBeautyCached(IntVec3 c, int cellIdx, Room cRoom, Map map, MapData data, int ticksGame, HashSet<Thing> countedMulti)
    {
        if (data != null && (uint)cellIdx < (uint)data.CellBeautyPacked.Length)
        {
            ulong packed = Volatile.Read(ref data.CellBeautyPacked[cellIdx]);
            int exp = (int)(uint)packed;
            if (exp >= 0 && FieldAccess.IsTickValid(ticksGame, exp, 600))
            {
                return BitConverter.UInt32BitsToSingle((uint)(packed >> 32));
            }
        }

        float nonFillSum = 0f;
        float fillSum = 0f;
        bool hasFullFill = false;
        bool hasMultiTile = false;
        bool outdoors = cRoom?.PsychologicallyOutdoors ?? true;
        bool roofed = map.roofGrid.Roofed(c);

        List<Thing> list = map.thingGrid.ThingsListAtFast(cellIdx);
        for (int i = 0; i < list.Count; i++)
        {
            Thing thing = list[i];
            if (thing == null || !BeautyUtility.BeautyRelevant(thing.def.category))
            {
                continue;
            }

            bool isMulti = thing.def.size.x > 1 || thing.def.size.z > 1;
            if (isMulti)
            {
                hasMultiTile = true;
                if (!countedMulti.Add(thing))
                {
                    continue;
                }
            }

            SlotGroup sg = thing.GetSlotGroup();
            if (!thing.def.EverHaulable || sg == null || sg.parent == thing || !sg.parent.IgnoreStoredThingsBeauty)
            {
                float b = thing.GetBeauty(outdoors);
                if (thing.def.filth != null && roofed)
                {
                    b *= 0.3f;
                }
                if (thing.def.Fillage == FillCategory.Full)
                {
                    hasFullFill = true;
                    fillSum += b;
                }
                else
                {
                    nonFillSum += b;
                }
            }
        }

        float result;
        if (hasFullFill)
        {
            result = fillSum;
        }
        else
        {
            TerrainDef terr = map.terrainGrid.TerrainAt(cellIdx);
            if (ModsConfig.BiotechActive && !terr.BuildableByPlayer && c.IsPolluted(map))
            {
                nonFillSum += -1f;
            }
            if (outdoors && terr.StatBaseDefined(StatDefOf.BeautyOutdoors))
            {
                result = nonFillSum + terr.GetStatValueAbstract(StatDefOf.BeautyOutdoors);
            }
            else
            {
                result = nonFillSum + terr.GetStatValueAbstract(StatDefOf.Beauty);
            }
        }

        // Only cache cells without multi-tile buildings so deduplication across cells stays 100% exact!
        if (!hasMultiTile && data != null && (uint)cellIdx < (uint)data.CellBeautyPacked.Length)
        {
            ulong newPacked = ((ulong)BitConverter.SingleToUInt32Bits(result) << 32) | (uint)(ticksGame + 600);
            Volatile.Write(ref data.CellBeautyPacked[cellIdx], newPacked);
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DefHasRelicContainer(ThingDef def)
    {
        if (def == null || def.comps == null || def.comps.Count == 0) return false;
        return DefHasRelicContainerCache.GetOrAdd(def, static d => d.HasComp(typeof(CompRelicContainer)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TerrainHasStyleDominance(TerrainDef td)
    {
        if (td == null) return false;
        return TerrainHasStyleDomCache.GetOrAdd(td, static t => t.GetStatValueAbstract(StatDefOf.StyleDominance) != 0f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ThingHasActiveStylePotential(Thing t)
    {
        if (t == null) return false;
        ThingDef def = t.def;
        if (!def.canGenerateDefaultDesignator) return true;
        if (t is ThingWithComps twc)
        {
            if (twc.compStyleable?.styleDef != null) return true;
            if (DefHasRelicContainer(def)) return true;
        }
        return false;
    }

    internal static void EnsureStyleIndexCleanOnMainThread(MapData data)
    {
        if (data != null && (!data.StyleIndexBuilt || data.StyleIndexDirty))
        {
            RebuildStyleIndex(data);
        }
    }

    private static void UpdateStyledCellIncremental(MapData data, IntVec3 c)
    {
        if (!data.StyleIndexBuilt || data.StyleIndexDirty) return;
        Map map = data.Map;
        if (map == null || !c.InBounds(map)) return;
        int[] posArr = data.StyledCellPos;
        if (posArr == null || posArr.Length < data.Area)
        {
            data.StyleIndexDirty = true;
            return;
        }

        int cellIdx = map.cellIndices.CellToIndex(c);
        if ((uint)cellIdx >= (uint)posArr.Length) return;

        bool styled = TerrainHasStyleDominance(map.terrainGrid.TerrainAt(cellIdx));
        if (!styled)
        {
            List<Thing> things = map.thingGrid.ThingsListAtFast(cellIdx);
            int tCount = things.Count;
            for (int j = 0; j < tCount; j++)
            {
                if (ThingHasActiveStylePotential(things[j]))
                {
                    styled = true;
                    break;
                }
            }
        }

        int curPos = posArr[cellIdx];
        if (styled)
        {
            if (curPos < 0)
            {
                int count = data.StyledCellCount;
                int[] indices = data.StyledCellIndices;
                if (count >= indices.Length)
                {
                    Array.Resize(ref indices, Math.Max(indices.Length * 2, 128));
                    data.StyledCellIndices = indices;
                }
                indices[count] = cellIdx;
                posArr[cellIdx] = count;
                data.StyledCellCount = count + 1;
            }
        }
        else if (curPos >= 0)
        {
            int newCount = data.StyledCellCount - 1;
            int[] indices = data.StyledCellIndices;
            if (curPos != newCount && newCount >= 0)
            {
                int movedCell = indices[newCount];
                indices[curPos] = movedCell;
                posArr[movedCell] = curPos;
            }
            posArr[cellIdx] = -1;
            data.StyledCellCount = newCount < 0 ? 0 : newCount;
        }
    }

    private static void RebuildStyleIndex(MapData data)
    {
        Map map = data.Map;
        if (map == null) return;
        int area = data.Area;
        TerrainGrid terrGrid = map.terrainGrid;
        ThingGrid thingGrid = map.thingGrid;
        int[] indices = data.StyledCellIndices;
        int[] posArr = data.StyledCellPos;
        if (posArr == null || posArr.Length != area)
        {
            posArr = data.StyledCellPos = new int[area];
        }
        Array.Fill(posArr, -1);
        int count = 0;

        for (int i = 0; i < area; i++)
        {
            bool styled = TerrainHasStyleDominance(terrGrid.TerrainAt(i));
            if (!styled)
            {
                List<Thing> things = thingGrid.ThingsListAtFast(i);
                int tCount = things.Count;
                for (int j = 0; j < tCount; j++)
                {
                    if (ThingHasActiveStylePotential(things[j]))
                    {
                        styled = true;
                        break;
                    }
                }
            }
            if (styled)
            {
                if (count >= indices.Length)
                {
                    Array.Resize(ref indices, Math.Max(indices.Length * 2, 128));
                    data.StyledCellIndices = indices;
                }
                posArr[i] = count;
                indices[count++] = i;
            }
        }

        data.StyledCellCount = count;
        data.StyleIndexBuilt = true;
        data.StyleIndexDirty = false;
    }

    public static bool GetStyleDominancePrefix(IntVec3 center, IntVec3 rootCell, Map map, Ideo ideo, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableRoomAndGlowFastPath ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extStyleDominance ||
            map == null ||
            ideo == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;
        if (!ParallelPreTickEngine.InParallelPhase && !ParallelPreTickEngine.ShouldDeferToMainThread && UnityData.IsInMainThread)
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        }
        __result = ComputeStyleDominanceFast(center, rootCell, map, ideo, ticksGame);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryComputeRoomExtentsCloseReadOnly(Room room, out int minX, out int maxX, out int minZ, out int maxZ)
    {
        minX = int.MaxValue;
        minZ = int.MaxValue;
        maxX = int.MinValue;
        maxZ = int.MinValue;
        List<District> districts = room.Districts;
        int dCount = districts.Count;
        for (int i = 0; i < dCount; i++)
        {
            List<Region> regions = districts[i].Regions;
            int rCount = regions.Count;
            for (int j = 0; j < rCount; j++)
            {
                CellRect ext = regions[j].extentsClose;
                if (ext.minX < minX) minX = ext.minX;
                if (ext.minZ < minZ) minZ = ext.minZ;
                if (ext.maxX > maxX) maxX = ext.maxX;
                if (ext.maxZ > maxZ) maxZ = ext.maxZ;
            }
        }
        return minX <= maxX;
    }

    public static float ComputeStyleDominanceFast(IntVec3 center, IntVec3 rootCell, Map map, Ideo ideo, int ticksGame)
    {
        Region rootReg = map.regionGrid.GetValidRegionAt_NoRebuild(rootCell);
        Room rootRoom = rootReg?.Room;
        if (rootRoom == null) return 0f;

        MapData data = GetOrCreate(map);
        if (data != null)
        {
            if (!ParallelPreTickEngine.InParallelPhase && !ParallelPreTickEngine.ShouldDeferToMainThread && UnityData.IsInMainThread && (!data.StyleIndexBuilt || data.StyleIndexDirty))
            {
                RebuildStyleIndex(data);
            }
            if (data.StyleIndexBuilt && !data.StyleIndexDirty && data.StyledCellCount == 0)
            {
                return 0f;
            }
        }

        // Fast exact cache when single indoor room fits completely inside the 24.9-radius check circle!
        // CRITICAL-4: Compute extents read-only directly via Districts->Regions (NEVER call Room.ExtentsClose / Room.tmpRegions!).
        if (data != null && !rootRoom.PsychologicallyOutdoors && !rootRoom.IsDoorway && rootRoom.CellCount <= 900 &&
            TryComputeRoomExtentsCloseReadOnly(rootRoom, out int rMinX, out int rMaxX, out int rMinZ, out int rMaxZ))
        {
            int maxDx = Math.Max(Math.Abs(rMinX - center.x), Math.Abs(rMaxX - center.x));
            int maxDz = Math.Max(Math.Abs(rMinZ - center.z), Math.Abs(rMaxZ - center.z));
            if (maxDx * maxDx + maxDz * maxDz <= 615) // <= 24.8^2, AND verify no joined rooms via open doors
            {
                long cacheKey = ((long)rootRoom.ID << 32) | (uint)ideo.id;
                if (data.RoomStyleCache.TryGetValue(cacheKey, out var entry) && FieldAccess.IsTickValid(ticksGame, entry.expireTick, 900))
                {
                    return entry.score;
                }
            }
        }

        HashSet<Room> checkRooms = _tStyleRooms ??= new HashSet<Room>(8);
        checkRooms.Clear();
        FillJoinedRoomsThreadSafe(rootRoom, map, checkRooms);
        if (checkRooms.Count == 0) return 0f;

        float score = 0f;
        RegionGrid regGrid = map.regionGrid;
        FogGrid fogGrid = map.fogGrid;
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;

        // Ultra-fast sparse scan when map has fewer styled cells than a full 1,949-cell radial sweep!
        if (data != null && data.StyleIndexBuilt && !data.StyleIndexDirty && data.StyledCellCount < 600)
        {
            int[] styledCells = data.StyledCellIndices;
            int sCount = data.StyledCellCount;
            int cx = center.x;
            int cz = center.z;
            for (int i = 0; i < sCount; i++)
            {
                int cellIdx = styledCells[i];
                int z = cellIdx / sizeX;
                int x = cellIdx - z * sizeX;
                int dx = x - cx;
                int dz = z - cz;
                if (dx * dx + dz * dz > 620) continue; // exact GenRadial.NumCellsInRadius(24.9f) integer radius^2 = 620.01
                IntVec3 c = new IntVec3(x, 0, z);
                if (fogGrid.IsFogged(c)) continue;
                Room cr = regGrid.GetValidRegionAt_NoRebuild(c)?.Room;
                if (cr != null && checkRooms.Contains(cr))
                {
                    score += EvalCellStyleCached(c, cellIdx, map, data, ideo);
                }
            }
            if (checkRooms.Count == 1 && !rootRoom.PsychologicallyOutdoors && !rootRoom.IsDoorway && rootRoom.CellCount <= 900 &&
                TryComputeRoomExtentsCloseReadOnly(rootRoom, out int sMinX, out int sMaxX, out int sMinZ, out int sMaxZ))
            {
                int maxDx = Math.Max(Math.Abs(sMinX - center.x), Math.Abs(sMaxX - center.x));
                int maxDz = Math.Max(Math.Abs(sMinZ - center.z), Math.Abs(sMaxZ - center.z));
                if (maxDx * maxDx + maxDz * maxDz <= 615)
                {
                    long cacheKey = ((long)rootRoom.ID << 32) | (uint)ideo.id;
                    data.RoomStyleCache[cacheKey] = (score, ticksGame + 900);
                }
            }
            checkRooms.Clear();
            return score;
        }

        int totalRoomCells = 0;
        bool allBoundedRooms = true;
        foreach (Room r in checkRooms)
        {
            if (r.PsychologicallyOutdoors)
            {
                allBoundedRooms = false;
                break;
            }
            totalRoomCells += r.CellCount;
        }

        CellIndices cellIndices = map.cellIndices;
        // If the joined indoor rooms have far fewer cells than 1,949 radial cells, iterate room cells directly!
        if (allBoundedRooms && totalRoomCells < 900)
        {
            foreach (Room r in checkRooms)
            {
                foreach (IntVec3 c in r.Cells)
                {
                    if ((c - center).LengthHorizontalSquared <= 620.01f && !fogGrid.IsFogged(c))
                    {
                        score += EvalCellStyleCached(c, cellIndices.CellToIndex(c), map, data, ideo);
                    }
                }
            }

            if (data != null && checkRooms.Count == 1 && !rootRoom.IsDoorway &&
                TryComputeRoomExtentsCloseReadOnly(rootRoom, out int bMinX, out int bMaxX, out int bMinZ, out int bMaxZ))
            {
                int maxDx = Math.Max(Math.Abs(bMinX - center.x), Math.Abs(bMaxX - center.x));
                int maxDz = Math.Max(Math.Abs(bMinZ - center.z), Math.Abs(bMaxZ - center.z));
                if (maxDx * maxDx + maxDz * maxDz <= 615)
                {
                    long cacheKey = ((long)rootRoom.ID << 32) | (uint)ideo.id;
                    data.RoomStyleCache[cacheKey] = (score, ticksGame + 900);
                }
            }
        }
        else
        {
            IntVec3[] radial = GenRadial.RadialPattern;
            for (int i = 0; i < SampleNumCellsStyle; i++)
            {
                IntVec3 c = center + radial[i];
                if ((uint)c.x >= (uint)sizeX || (uint)c.z >= (uint)sizeZ || fogGrid.IsFogged(c))
                {
                    continue;
                }
                Room cr = regGrid.GetValidRegionAt_NoRebuild(c)?.Room;
                if (cr != null && checkRooms.Contains(cr))
                {
                    score += EvalCellStyleCached(c, cellIndices.CellToIndex(c), map, data, ideo);
                }
            }
        }

        checkRooms.Clear();
        return score;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool DoesIdeoHaveStyleCategoryForDef(Ideo ideo, ThingDef def)
    {
        if (ideo == null || def == null) return false;
        IdeoManager im = Find.IdeoManager;
        if (im != null && im.classicMode)
        {
            List<StyleCategoryDef> selected = im.selectedStyleCategories;
            if (selected != null)
            {
                for (int i = 0; i < selected.Count; i++)
                {
                    List<ThingDefStyle> styles = selected[i]?.thingDefStyles;
                    if (styles == null) continue;
                    for (int j = 0; j < styles.Count; j++)
                    {
                        if (styles[j].ThingDef == def) return true;
                    }
                }
            }
        }
        List<ThingStyleCategoryWithPriority> cats = ideo.thingStyleCategories;
        if (cats != null)
        {
            for (int i = 0; i < cats.Count; i++)
            {
                List<ThingDefStyle> styles = cats[i]?.category?.thingDefStyles;
                if (styles == null) continue;
                for (int j = 0; j < styles.Count; j++)
                {
                    if (styles[j].ThingDef == def) return true;
                }
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float GetThingStyleDominanceFast(Thing t, Ideo ideo)
    {
        if (t == null) return 0f;
        ThingDef def = t.def;
        if (t is ThingWithComps twc)
        {
            if (DefHasRelicContainer(def))
            {
                CompRelicContainer relic = twc.TryGetComp<CompRelicContainer>();
                if (relic != null && relic.Full)
                {
                    CompStyleable cs = (relic.ContainedThing as ThingWithComps)?.compStyleable;
                    if (cs?.SourcePrecept?.ideo != null)
                    {
                        float statVal = t.GetStatValue(StatDefOf.StyleDominance);
                        return cs.SourcePrecept.ideo == ideo ? statVal : (0f - statVal);
                    }
                }
            }
            ThingStyleDef styleDef = twc.compStyleable?.styleDef;
            if (styleDef != null)
            {
                float statVal = t.GetStatValue(StatDefOf.StyleDominance);
                ThingStyleDef ideoStyle;
                if (ParallelPreTickEngine.ShouldDeferToMainThread)
                {
                    // CRITICAL-4: NEVER call ideo.GetStyleFor(def) on workers (mutates IdeoStyleTracker.styleForThingDef Dictionary & static StyleCategoryDef.tmpAvailableStyles!).
                    IdeoStyleTracker tracker = ideo.style;
                    if (tracker == null) return 0f - statVal;
                    Dictionary<ThingDef, StyleCategoryPair> dict = FieldAccess.IdeoStyleForThingDef(tracker);
                    if (dict != null && dict.TryGetValue(def, out StyleCategoryPair pair))
                    {
                        ideoStyle = pair?.styleDef;
                    }
                    else if (DoesIdeoHaveStyleCategoryForDef(ideo, def))
                    {
                        // Vanilla StyleForThingDef would populate styleForThingDef.Add(def, pair); defer ONCE to Main Thread.
                        throw ParallelPreTickEngine.DeferToMainThreadSignal;
                    }
                    else
                    {
                        // No style category of this Ideo styles `def`: vanilla returns null without mutating styleForThingDef!
                        ideoStyle = null;
                    }
                }
                else if (!UnityData.IsInMainThread)
                {
                    IdeoStyleTracker tracker = ideo.style;
                    Dictionary<ThingDef, StyleCategoryPair> dict = tracker != null ? FieldAccess.IdeoStyleForThingDef(tracker) : null;
                    ideoStyle = (dict != null && dict.TryGetValue(def, out StyleCategoryPair pair)) ? pair?.styleDef : null;
                }
                else
                {
                    ideoStyle = ideo.GetStyleFor(def);
                }
                return ideoStyle == styleDef ? statVal : (0f - statVal);
            }
        }
        if (!def.canGenerateDefaultDesignator)
        {
            float statVal = t.GetStatValue(StatDefOf.StyleDominance);
            if (ideo.cachedPossibleBuildables.Contains(def) ||
                (t.StyleSourcePrecept != null && ideo.PreceptsListForReading.Contains(t.StyleSourcePrecept)))
            {
                return statVal;
            }
            return 0f - statVal;
        }
        return 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvalCellStyleCached(IntVec3 c, int cellIdx, Map map, MapData data, Ideo ideo)
    {
        int wantTag = 0;
        if (data != null && (uint)cellIdx < (uint)data.CellStylePacked.Length)
        {
            wantTag = ((ideo.id & 0x7FF) << 20) | (data.StyleEpoch & 0xFFFFF);
            if (wantTag == 0) wantTag = 1;
            ulong packed = Volatile.Read(ref data.CellStylePacked[cellIdx]);
            if ((int)(uint)packed == wantTag)
            {
                return BitConverter.UInt32BitsToSingle((uint)(packed >> 32));
            }
        }

        float val = 0f;
        TerrainDef terrain = map.terrainGrid.TerrainAt(cellIdx);
        if (TerrainHasStyleDominance(terrain))
        {
            if (ideo.cachedPossibleBuildables.Contains(terrain))
            {
                val += terrain.GetStatValueAbstract(StatDefOf.StyleDominance);
            }
            else if (!terrain.canGenerateDefaultDesignator)
            {
                val -= terrain.GetStatValueAbstract(StatDefOf.StyleDominance);
            }
        }
        List<Thing> things = map.thingGrid.ThingsListAtFast(cellIdx);
        int tCount = things.Count;
        for (int i = 0; i < tCount; i++)
        {
            val += GetThingStyleDominanceFast(things[i], ideo);
        }

        if (wantTag != 0)
        {
            ulong newPacked = ((ulong)BitConverter.SingleToUInt32Bits(val) << 32) | (uint)wantTag;
            Volatile.Write(ref data.CellStylePacked[cellIdx], newPacked);
        }
        return val;
    }

    private static void FillJoinedRoomsThreadSafe(Room rootRoom, Map map, HashSet<Room> rooms)
    {
        rooms.Add(rootRoom);
        if (!rootRoom.IsDoorway || rootRoom.FirstRegion == null)
        {
            return;
        }
        foreach (Region neighbor in rootRoom.FirstRegion.Neighbors)
        {
            if (neighbor?.Room != null)
            {
                rooms.Add(neighbor.Room);
            }
        }
    }
}

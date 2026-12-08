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

        // Ritual lord, BloodRain, camera rect & constant-think-tree O(1) map flags
        public bool HasActiveRitualLord;
        public bool HasAutoJoinableCaravan;
        public bool HasActiveBloodRain;
        public bool IsCurrentDrawnMap;
        public bool IsUltrafastSpeed;
        public CellRect PaddedCameraRect;
        public int CameraUpdateRate = 15;
        public bool HasVacuum;
        public bool HasAnyVacuumExposedPawn;
        public bool HasGravEngine;
        public bool HasActiveGravEngineOrders;
        public bool HasAlwaysFlee;
        public bool HasActiveGas;
        public bool HasAnyPollution;
        public bool HasAnyHaulSource;
        public int FireCount;
        public int CachedDayTick;
        public int CachedExpectationIndex;
        public bool HasAnyPlayerTargets;
        public int ColonistMinX, ColonistMaxX, ColonistMinZ, ColonistMaxZ;
        public bool PlayerHasZeroHostiles;
        public int PlayerHostileCount;
        public int HostileMinX, HostileMaxX, HostileMinZ, HostileMaxZ;
        public HostileEntry[] PlayerHostiles = new HostileEntry[64];
        public int ObstacleEpoch = 1;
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

        // Room StyleDominance cache: key = ((long)roomId << 32) | (uint)ideoId
        public readonly System.Collections.Concurrent.ConcurrentDictionary<long, (float score, int expireTick)> RoomStyleCache = new();
    }

    public struct HostileEntry
    {
        public IntVec3 Pos;
        public Thing Thing;
    }

    private static MapData[] _byMapIndex = new MapData[32];
    private static int _epochSeed = 1000;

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
        lock (_byMapIndex)
        {
            Array.Clear(_byMapIndex, 0, _byMapIndex.Length);
        }
    }

    public static void RemoveMap(Map map)
    {
        if (map == null) return;
        lock (_byMapIndex)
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
            lock (_byMapIndex)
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
            lock (_byMapIndex)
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
        bool checkVacExp = ModsConfig.OdysseyActive && map.Biome?.inVacuum == true && HediffDefOf.VacuumExposure != null;
        bool anyVacExposed = false;
        int cMinX = int.MaxValue, cMaxX = int.MinValue, cMinZ = int.MaxValue, cMaxZ = int.MinValue;
        bool anyPlayer = false;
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
            if (checkVacExp && !anyVacExposed && p.RaceProps.Humanlike && p.health?.hediffSet?.HasHediff(HediffDefOf.VacuumExposure) == true)
            {
                anyVacExposed = true;
            }
            if (playerFac != null && p.Faction == playerFac)
            {
                anyPlayer = true;
                if (pPos.x < cMinX) cMinX = pPos.x;
                if (pPos.x > cMaxX) cMaxX = pPos.x;
                if (pPos.z < cMinZ) cMinZ = pPos.z;
                if (pPos.z > cMaxZ) cMaxZ = pPos.z;
            }
        }
        data.HasAnyVacuumExposedPawn = anyVacExposed;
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
            }
        }
        data.HasActiveRitualLord = hasRitual;
        data.HasAutoJoinableCaravan = hasAutoCaravan;
        data.HasActiveBloodRain = ModsConfig.AnomalyActive &&
                                  map.gameConditionManager?.ActiveConditions.Count > 0 &&
                                  map.gameConditionManager.GetActiveCondition<GameCondition_BloodRain>() != null;

        // 4. Precompute camera view rect & zoom rate ONCE per tick (eliminates ~685 CameraDriver.InViewOf / PawnTweener calls per tick!)
        data.IsUltrafastSpeed = Current.Game?.tickManager?.CurTimeSpeed == TimeSpeed.Ultrafast;
        if (WorldRendererUtility.DrawingMap && Find.CurrentMap == map && Find.CameraDriver != null)
        {
            CameraDriver cd = Find.CameraDriver;
            data.IsCurrentDrawnMap = true;
            data.PaddedCameraRect = cd.CurrentViewRect.ExpandedBy(1);
            data.CameraUpdateRate = Math.Clamp((int)(cd.CurrentZoom + 1), 1, 15);
        }
        else
        {
            data.IsCurrentDrawnMap = false;
            data.CameraUpdateRate = 15;
        }

        // 5. Precompute O(1) ConstantThinkTree & PawnTickInterval map flags once per tick
        data.HasVacuum = ModsConfig.OdysseyActive && map.Biome?.inVacuum == true;
        bool hasGrav = false;
        bool hasGravOrders = false;
        if (ModsConfig.OdysseyActive && ThingDefOf.GravEngine != null)
        {
            List<Thing> gravs = map.listerThings.ThingsOfDef(ThingDefOf.GravEngine);
            hasGrav = gravs.Count > 0;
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
        data.HasGravEngine = hasGrav;
        data.HasActiveGravEngineOrders = hasGravOrders;
        data.HasAlwaysFlee = map.listerThings.ThingsInGroup(ThingRequestGroup.AlwaysFlee).Count > 0;
        data.HasActiveGas = map.gasGrid?.CalculateGasEffects == true;
        data.HasAnyPollution = ModsConfig.BiotechActive && map.pollutionGrid?.TotalPollution > 0;
        data.HasAnyHaulSource = map.haulDestinationManager?.AllHaulSourcesListInPriorityOrder.Count > 0;
        data.FireCount = map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count;
        data.CachedDayTick = GenLocalDate.DayTick(map);
        FastWorkAndSearchPatches.PopulatePlayerHostilesForTick(map, data);

        // 6. Refresh PlantGrower building cache every 120 ticks (unsigned handles rollback safely)
        if ((uint)(ticksGame - data.PlantGrowersSyncTick) >= 120u)
        {
            data.PlantGrowersSyncTick = ticksGame;
            data.PlantGrowers.Clear();
            List<Building> bList = map.listerBuildings.allBuildingsColonist;
            for (int i = 0; i < bList.Count; i++)
            {
                if (bList[i] is Building_PlantGrower pg)
                {
                    data.PlantGrowers.Add(pg);
                }
            }
        }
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

        // Replace BeautyUtility.AverageBeautyPerceptible with our thread-safe cell-cached implementation
        harmony.Patch(
            AccessTools.Method(typeof(BeautyUtility), nameof(BeautyUtility.AverageBeautyPerceptible)),
            prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(AverageBeautyPerceptiblePrefix)) { priority = Priority.Last });

        // Replace IdeoUtility.GetStyleDominanceFromCellsCenteredOn with our fast room/thread-safe implementation
        harmony.Patch(
            AccessTools.Method(typeof(IdeoUtility), nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn)),
            prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(GetStyleDominancePrefix)) { priority = Priority.Last });

        // Replace GenTicks.GetCameraUpdateRate with O(1) precomputed camera CellRect lookup
        harmony.Patch(
            AccessTools.Method(typeof(GenTicks), nameof(GenTicks.GetCameraUpdateRate)),
            prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(GetCameraUpdateRatePrefix)) { priority = Priority.Last });

        // Door open/close invalidation for line-of-sight & room caches
        var doorOpened = AccessTools.Method(typeof(MapEvents), nameof(MapEvents.Notify_DoorOpened));
        if (doorOpened != null) harmony.Patch(doorOpened, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnDoorStateChanged)));
        var doorClosed = AccessTools.Method(typeof(MapEvents), nameof(MapEvents.Notify_DoorClosed));
        if (doorClosed != null) harmony.Patch(doorClosed, postfix: new HarmonyMethod(typeof(MapSpatialCache), nameof(OnDoorStateChanged)));

        // Fast SteadyEnvironmentEffectsTick (eliminates ~38x/tick redundant TryRebuildDirtyRegionsAndRooms, TerrainAt, empty sandGrid/snowGrid/gasGrid ops!)
        var steadyTick = AccessTools.Method(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.SteadyEnvironmentEffectsTick));
        if (steadyTick != null) harmony.Patch(steadyTick, prefix: new HarmonyMethod(typeof(MapSpatialCache), nameof(SteadyEnvironmentEffectsTickPrefix)) { priority = Priority.Last });
    }

    public static void OnThingStackChanged(Thing t)
    {
        if (t == null) return;
        FastStatCache.BumpThingVersion(t);
        FastWorkAndSearchPatches.BumpWorkEpoch();
        Map map = t.Map;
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
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || __instance == null) return true;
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

        // Rebuild dirty regions ONCE before the 38-cell sweep instead of inside every c.GetRoom(map) call!
        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

        int num = UnityEngine.Mathf.CeilToInt(map.Area * 0.0006f);
        int area = map.Area;
        ref int cycleIndex = ref FieldAccess.SteadyEnvCycleIndex(__instance);
        RegionGrid regionGrid = map.regionGrid;
        RoofGrid roofGrid = map.roofGrid;
        TerrainGrid terrainGrid = map.terrainGrid;
        ThingGrid thingGrid = map.thingGrid;
        SnowGrid snowGrid = map.snowGrid;
        SandGrid sandGrid = ModsConfig.OdysseyActive ? map.sandGrid : null;
        bool hasGas = map.gasGrid?.CalculateGasEffects == true;
        GameConditionManager gcm = map.gameConditionManager;
        bool hasGameCond = gcm != null && (gcm.ActiveConditions.Count > 0 || (Find.World?.gameConditionManager?.ActiveConditions.Count > 0));
        CellIndices cellIndices = map.cellIndices;
        MapCellsInRandomOrder randomCells = map.cellsInRandomOrder;
        bool destroyedAny = false;

        for (int i = 0; i < num; i++)
        {
            if (cycleIndex >= area)
            {
                cycleIndex = 0;
            }
            IntVec3 c = randomCells.Get(cycleIndex);
            cycleIndex++;

            int cIdx = cellIndices.CellToIndex(c);
            if (destroyedAny)
            {
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                destroyedAny = false;
            }
            Room room = regionGrid.GetValidRegionAt_NoRebuild(c)?.Room;
            bool roofed = roofGrid.Roofed(cIdx);
            TerrainDef terrain = terrainGrid.TerrainAt(cIdx);
            bool usesOutdoorTemp = room?.UsesOutdoorTemperature ?? false;

            if (room == null || usesOutdoorTemp)
            {
                if (outdoorMelt > 0f && snowGrid.GetDepth(c) > 0f)
                {
                    snowGrid.AddDepth(c, 0f - outdoorMelt);
                }
                if (!roofed)
                {
                    if (snowRate > 0.001f)
                    {
                        __instance.AddFallenSnowAt(c, 0.046f * snowRate);
                    }
                    if (sandGrid != null)
                    {
                        if (sandRate > 0.001f)
                        {
                            __instance.AddFallenSandAt(c, 0.046f * sandRate);
                        }
                        else if (sandGrid.GetDepth(c) > 0f)
                        {
                            sandGrid.AddDepth(c, -1f / 180f);
                        }
                    }
                }
                if (terrain.meltSnowRadius > 0f)
                {
                    WeatherBuildupUtility.AddSnowRadial(c, map, terrain.meltSnowRadius, -0.06f);
                }
            }

            if (room != null)
            {
                List<Thing> thingList = thingGrid.ThingsListAtFast(cIdx);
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
                    else if (thing.def.CanEverDeteriorate || thing is Corpse)
                    {
                        FieldAccess.CallSteadyTryDoDeteriorate(__instance, thing, roofed, usesOutdoorTemp, terrain);
                        if (thing.Destroyed) destroyedAny = true;
                    }
                }

                if (!usesOutdoorTemp)
                {
                    float temperature = room.Temperature;
                    if (temperature > 0f)
                    {
                        float melt = CalcMeltAmount(temperature);
                        if (melt > 0f && snowGrid.GetDepth(c) > 0f)
                        {
                            snowGrid.AddDepth(c, 0f - melt);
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
                    if (terrain.heatPerTick > 0f)
                    {
                        GenTemperature.PushHeat(c, map, terrain.heatPerTick * 1666.6666f);
                    }
                    if (sandGrid != null && sandGrid.GetDepth(c) > 0f)
                    {
                        sandGrid.AddDepth(c, -1f / 180f);
                    }
                }
            }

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
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || thing == null) return true;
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
                    data.RoomStyleCache.Clear();
                    data.StyleEpoch = (data.StyleEpoch + 1) & 0xFFFFF;
                    if (data.StyleEpoch == 0) data.StyleEpoch = 1;
                    if (t is Building_PlantGrower)
                    {
                        data.PlantGrowersSyncTick = -999;
                    }
                }
            }
        }
    }

    public static void OnTerrainChanged(TerrainGrid __instance, IntVec3 c)
    {
        Map map = TerrainGridMap(__instance);
        InvalidateCell(map, c);
        MapData data = GetOrCreate(map);
        if (data != null)
        {
            data.RoomStyleCache.Clear();
            data.StyleEpoch = (data.StyleEpoch + 1) & 0xFFFFF;
            if (data.StyleEpoch == 0) data.StyleEpoch = 1;
        }
    }

    public static void OnGravshipTerrainRemoved(TerrainGrid __instance, IntVec3 cell) =>
        OnTerrainChanged(__instance, cell);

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
            FastColonyThoughtCache.RemoveMap(targetMap);
            FastPathFinderPatches.InvalidateMapForGravshipLanding(targetMap);
            ReindexMap(targetMap);
        }
        Find.ColonistBar?.MarkColonistsDirty();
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
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || ModCompatibility.MultiFloorSingleMapActive)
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

    public static bool GetStyleDominancePrefix(IntVec3 center, IntVec3 rootCell, Map map, Ideo ideo, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableRoomAndGlowFastPath || ModCompatibility.MultiFloorSingleMapActive || map == null || ideo == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;
        __result = ComputeStyleDominanceFast(center, rootCell, map, ideo, ticksGame);
        return false;
    }

    public static float ComputeStyleDominanceFast(IntVec3 center, IntVec3 rootCell, Map map, Ideo ideo, int ticksGame)
    {
        Region rootReg = map.regionGrid.GetValidRegionAt_NoRebuild(rootCell);
        Room rootRoom = rootReg?.Room;
        if (rootRoom == null) return 0f;

        MapData data = GetOrCreate(map);

        // Fast exact cache when single indoor room fits completely inside the 24.9-radius check circle!
        if (data != null && !rootRoom.PsychologicallyOutdoors && !rootRoom.IsDoorway && rootRoom.CellCount <= 900)
        {
            CellRect ext = rootRoom.ExtentsClose;
            int maxDx = Math.Max(Math.Abs(ext.minX - center.x), Math.Abs(ext.maxX - center.x));
            int maxDz = Math.Max(Math.Abs(ext.minZ - center.z), Math.Abs(ext.maxZ - center.z));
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

        RegionGrid regGrid = map.regionGrid;
        FogGrid fogGrid = map.fogGrid;
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;

        // If the joined indoor rooms have far fewer cells than 1,949 radial cells, iterate room cells directly!
        if (allBoundedRooms && totalRoomCells < 900)
        {
            foreach (Room r in checkRooms)
            {
                foreach (IntVec3 c in r.Cells)
                {
                    if ((c - center).LengthHorizontalSquared <= 620.01f && !fogGrid.IsFogged(c))
                    {
                        score += EvalCellStyleCached(c, map, data, ideo);
                    }
                }
            }

            if (data != null && checkRooms.Count == 1 && !rootRoom.IsDoorway)
            {
                CellRect ext = rootRoom.ExtentsClose;
                int maxDx = Math.Max(Math.Abs(ext.minX - center.x), Math.Abs(ext.maxX - center.x));
                int maxDz = Math.Max(Math.Abs(ext.minZ - center.z), Math.Abs(ext.maxZ - center.z));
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
                    score += EvalCellStyleCached(c, map, data, ideo);
                }
            }
        }

        checkRooms.Clear();
        return score;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvalCellStyleCached(IntVec3 c, Map map, MapData data, Ideo ideo)
    {
        int cellIdx = map.cellIndices.CellToIndex(c);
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
        if (ideo.cachedPossibleBuildables.Contains(terrain))
        {
            val += terrain.GetStatValueAbstract(StatDefOf.StyleDominance);
        }
        else if (!terrain.canGenerateDefaultDesignator)
        {
            val -= terrain.GetStatValueAbstract(StatDefOf.StyleDominance);
        }
        List<Thing> things = map.thingGrid.ThingsListAtFast(cellIdx);
        for (int i = 0; i < things.Count; i++)
        {
            val += GetThingStyleDominanceDelegate(things[i], ideo);
        }

        if (wantTag != 0)
        {
            ulong newPacked = ((ulong)BitConverter.SingleToUInt32Bits(val) << 32) | (uint)wantTag;
            Volatile.Write(ref data.CellStylePacked[cellIdx], newPacked);
        }
        return val;
    }

    private static readonly Func<Thing, Ideo, float> GetThingStyleDominanceDelegate =
        AccessTools.Method(typeof(IdeoUtility), "GetStyleDominance", new[] { typeof(Thing), typeof(Ideo) })
            .CreateDelegate<Func<Thing, Ideo, float>>();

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

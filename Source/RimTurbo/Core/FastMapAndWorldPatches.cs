using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using UnityEngine;
using Verse;

namespace RimTurbo.Core;

public static class FastMapAndWorldPatches
{
    // --- External Harmony patch flags (refreshed at startup & ExecuteWhenFinished) ---
    private static MethodInfo _miTempTerrainTick;
    private static MethodInfo _miTempTerrainDoCell;
    private static MethodInfo _miFreezeDoCell;
    private static MethodInfo _miFreezeWater;
    private static MethodInfo _miFreezeMelt;
    private static MethodInfo _miFreezeCanEver;
    private static volatile bool _extTempTerrain;

    private static MethodInfo _miWindTick;
    private static MethodInfo _miWindBaseSpeed;
    private static MethodInfo _miWindGetAllConds;
    private static volatile bool _extWindTick;

    private static MethodInfo _miPlantTickLong;
    private static MethodInfo _miThingWithCompsTickLong;
    private static MethodInfo _miPlantCheckLeafless;
    private static MethodInfo _miPlantMakeLeafless;
    private static MethodInfo _miPlantGrowthRate;
    private static MethodInfo _miPlantGrowthPerTick;
    private static MethodInfo _miPlantFactorFert;
    private static MethodInfo _miPlantFactorLight;
    private static MethodInfo _miPlantFactorTemp;
    private static MethodInfo _miPlantFactorHaze;
    private static MethodInfo _miPlantFactorDrought;
    private static MethodInfo _miPlantCurrentlyCultivated;
    private static MethodInfo _miPlantLeaflessThresh;
    private static MethodInfo _miPlantDyingDmg;
    private static MethodInfo _miPlantDyingLight;
    private static MethodInfo _miPlantDyingVac;
    private static MethodInfo _miPlantDyingTerrTags;
    private static MethodInfo _miPlantDyingPol;
    private static MethodInfo _miPlantDyingNoPol;
    private static MethodInfo _miPlantResting;
    private static MethodInfo _miPlantHasEnoughLight;
    private static MethodInfo _miPlantUtilGrowthSeason;
    private static MethodInfo _miPlantUtilFert;
    private static MethodInfo _miPlantUtilLight;
    private static MethodInfo _miPlantUtilTemp;
    private static MethodInfo _miThingAmbientTemp;
    private static MethodInfo _miTryGetTempForCell;
    private static MethodInfo _miGetVacuum;
    private static MethodInfo _miNoxiousHaze;
    private static MethodInfo _miGlowGridGround;
    private static MethodInfo _miFertilityAt;
    private static MethodInfo _miFertilityCalcAt;
    private static volatile bool _extPlantTickLong;

    private static MethodInfo _miFleckMgrTick;
    private static MethodInfo _miFleckSysStaticTick;
    private static MethodInfo _miFleckSysThrownTick;
    private static MethodInfo _miFleckSysSplashTick;
    private static MethodInfo _miFleckStaticInterval;
    private static MethodInfo _miFleckThrownInterval;
    private static MethodInfo _miFleckSplashInterval;
    private static volatile bool _extFleckTick;

    private static MethodInfo _miWildPlantTick;
    private static MethodInfo _miWildPlantTickInternal;
    private static MethodInfo _miWildPlantDesiredAt;
    private static MethodInfo _miWildPlantBaseDesiredAt;
    private static MethodInfo _miWildPlantCheckSpawn;
    private static MethodInfo _miWildPlantGoodCaveRoof;
    private static MethodInfo _miWildPlantCanRegrow;
    private static volatile bool _extWildPlant;

    private static MethodInfo _miWildAnimalTick;
    private static MethodInfo _miWildAnimalDesiredDensity;
    private static MethodInfo _miWildAnimalDesiredWeight;
    private static MethodInfo _miWildAnimalEcoFull;
    private static MethodInfo _miWildAnimalCurrentWeight;
    private static MethodInfo _miWildAnimalSpawnAt;
    private static volatile bool _extWildAnimal;

    private static MethodInfo _miRitualDateTick;
    private static MethodInfo _miRitualDateCurRel;
    private static MethodInfo _miRitualDateOccurs;
    private static MethodInfo _miRitualTrigBaseTick;
    private static volatile bool _extRitualDateTick;

    private static MethodInfo _miIdeoTick;
    private static MethodInfo _miPreceptTick;
    private static MethodInfo _miPreceptRoleTick;
    private static MethodInfo _miPreceptRoleSingleRecache;
    private static MethodInfo _miPreceptRoleMultiRecache;
    private static MethodInfo _miPreceptRitualTick;
    private static volatile bool _extIdeoTick;
    private static volatile bool _extPreceptRoleFast;
    private static volatile bool _extPreceptRitualFast;

    private static MethodInfo _miWorldObjectsTick;
    private static MethodInfo _miWorldObjectDoTick;
    private static MethodInfo _miWorldObjectTick;
    private static MethodInfo _miWorldObjectTickInterval;
    private static MethodInfo _miMapParentTickInterval;
    private static MethodInfo _miMapParentCheckRemove;
    private static MethodInfo _miSettlementTickInterval;
    private static MethodInfo _miSettlementTraderTick;
    private static MethodInfo _miSettlementCheckDefeated;
    private static MethodInfo _miWorldObjCompTick;
    private static MethodInfo _miWorldObjCompTickInterval;
    private static MethodInfo _miFormCaravanTickInterval;
    private static MethodInfo _miTimedDetectTickInterval;
    private static volatile bool _extWorldObjectsTick;

    private static MethodInfo _miWorldPathGridTick;
    private static MethodInfo _miWorldPathRecalc1;
    private static MethodInfo _miWorldPathRecalc2;
    private static volatile bool _extWorldPathGridTick;

    private static MethodInfo _miWorldPawnGCAccumulate;
    private static MethodInfo _miWorldPawnGCCriticalReason;
    private static MethodInfo _miWorldPawnGCPass;
    private static MethodInfo _miWorldPawnGCAddRels;
    private static MethodInfo _miWorldPawnGCAddMems;
    private static MethodInfo _miPawnUtilIsLeader;
    private static MethodInfo _miPawnUtilIsKidnapped;
    private static MethodInfo _miPawnUtilForSale;
    private static MethodInfo _miTrainableBonds;
    private static MethodInfo _miPlayLogAnyConcerns;
    private static MethodInfo _miBattleLogAnyConcerns;
    private static MethodInfo _miTaleMgrAnyConcerns;
    private static MethodInfo _miQuestReserved;
    private static MethodInfo _miQuestPartReservesPawn;
    private static MethodInfo _miQuestReservesPawn;
    private static MethodInfo _miQuestMgrIsReservedPawn;
    private static MethodInfo _miQuestGenWasGenerated;
    private static volatile bool _extWorldPawnGC;
    private static volatile bool _extQuestPartReserves;

    private static MethodInfo _miQuestMgrTick;
    private static MethodInfo _miQuestTick;
    private static MethodInfo _miQuestPartBaseTick;
    private static MethodInfo _miSubquestGenTick;
    private static MethodInfo _miSubquestGenCanGen;
    private static MethodInfo _miSubquestGenTryGen;
    private static MethodInfo _miSubquestGravTick;
    private static MethodInfo _miSubquestGravCanGen;
    private static MethodInfo _miSubquestGravTryGen;
    private static MethodInfo _miQuestGetSubquests;
    private static volatile bool _extQuestMgrTick;
    private static volatile bool _extSubquestGenFast;

    private static MethodInfo _miMapCompUtilTick;
    private static MethodInfo _miMapCompBaseTick;
    private static volatile bool _extMapCompTick;

    private static MethodInfo _miPowerNetTick;
    private static MethodInfo _miPowerNetGainRate;
    private static MethodInfo _miPowerNetStored;
    private static MethodInfo _miPowerNetChangeStored;
    private static MethodInfo _miElecDisabled;
    private static volatile bool _extPowerNetTick;

    // --- Compiled zero-alloc delegate for draining TempTerrainManager.terrainToRemove (internal struct TerrainRemoveTick) ---
    private static Action<TempTerrainManager, int> _drainExpiredTempTerrains;

    // --- Fast FieldRef delegates for closed generics (.NET 8 UnsafeAccessor doesn't bind closed generics) ---
    private static readonly AccessTools.FieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>> GetFleckStaticGametime =
        AccessTools.FieldRefAccess<FleckSystemBase<FleckStatic>, List<FleckStatic>>("dataGametime");
    private static readonly AccessTools.FieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>> GetFleckThrownGametime =
        AccessTools.FieldRefAccess<FleckSystemBase<FleckThrown>, List<FleckThrown>>("dataGametime");
    private static readonly AccessTools.FieldRef<FleckSystemBase<FleckSplash>, List<FleckSplash>> GetFleckSplashGametime =
        AccessTools.FieldRefAccess<FleckSystemBase<FleckSplash>, List<FleckSplash>>("dataGametime");
    private static readonly AccessTools.FieldRef<List<MapComponent>, int> GetMapCompListVersion =
        AccessTools.FieldRefAccess<List<MapComponent>, int>("_version");
    private static readonly AccessTools.FieldRef<List<WorldObjectComp>, int> GetWorldObjCompListVersion =
        AccessTools.FieldRefAccess<List<WorldObjectComp>, int>("_version");

    // --- WindManager per-frame shader flush state ---
    private static bool _swayDirty = true;
    private static Map _lastPushedSwayMap;
    private static float _lastPushedSwayHead = float.NaN;
    private static int _lastPushedSwayMatCount = -1;

    // --- WorldPathGrid O(1) day-change guard ---
    private static Game _lastPathGridGame;
    private static WorldPathGrid _lastPathGridInstance;
    private static int _lastPathGridDayIndex = int.MinValue;
    private static int _lastPathGridLayerCount = -1;

    // --- Ideo flat tick plan cache (indexed by ideo.id: zero CWT, zero GetType, zero ConcurrentDictionary, zero stale mutation flags!) ---
    private sealed class IdeoTickPlan
    {
        public Ideo Owner;
        public int SourceCount;
        public Precept_RoleSingle[] SingleRoles;
        public Precept_RoleMulti[] MultiRoles;
        public Precept_Ritual[] DateOnlyRituals;
        public int[] DateOnlyRitualTriggerCounts;
        public Precept[] AlwaysTickPrecepts;
    }

    private static IdeoTickPlan[] _ideoPlans = new IdeoTickPlan[32];
    private static readonly ConcurrentDictionary<Type, bool> PreceptOverridesTickCache = new();

    // --- MapComponent active-tick cache (version-tracked via List._version!) ---
    private sealed class MapCompTickCache
    {
        public Map Map;
        public List<MapComponent> SourceList;
        public int SourceVersion;
        public int SourceCount;
        public MapComponent[] Active;
    }

    private static MapCompTickCache[] _mapCompCaches = new MapCompTickCache[32];
    private static readonly ConcurrentDictionary<Type, bool> MapCompOverridesTickCache = new();

    // --- WorldObjectDef O(1) inert-without-map cache (indexed by def.index) ---
    // Kind: 0 = unknown, 1 = non-inert, 2 = inert mapless (no dynamic comp checks), 3 = inert mapless (check FormCaravanComp / TimedDetectionRaids)
    private struct WoDefInertInfo
    {
        public byte Kind;
        public byte ExpectedCompCount;
        public sbyte FormCaravanCompIdx;
        public sbyte TimedDetectionIdx;
        public Type[] ExpectedCompTypes;
    }

    private static WoDefInertInfo[] _woDefInertCache;
    private static readonly ConcurrentDictionary<Type, byte> InertWorldCompKindCache = new();
    private static readonly ConcurrentDictionary<Type, bool> MapParentTypeInertWithoutMapCache = new();
    private static readonly ConcurrentDictionary<Type, bool> RitualTriggerOverridesTickCache = new();

    // --- Reused scratch sets for WorldPawnGC (main-thread only, cleared after each GC pass) ---
    private static readonly HashSet<Pawn> GcFactionLeaders = new(32);
    private static readonly HashSet<Pawn> GcKidnappedPawns = new(32);
    private static readonly HashSet<Pawn> GcPlayLogPawns = new(256);
    private static readonly HashSet<Pawn> GcBattleLogPawns = new(512);
    private static readonly HashSet<Pawn> GcActiveTalePawns = new(256);
    private static readonly List<Tale> GcUnknownActiveTales = new(8);
    private static readonly List<LogEntry> GcUnknownPlayLogEntries = new(8);
    private static readonly List<QuestPart> GcReservingQuestParts = new(16);
    private static readonly ConcurrentDictionary<Type, bool> QuestPartOverridesReservesPawnCache = new();
    private static readonly ConcurrentDictionary<Type, bool> QuestPartOverridesTickCache = new();

    private sealed class ActiveQuestPlan
    {
        public List<QuestPart> SourceList;
        public int SourceVersion;
        public int SourceCount;
        public QuestPartActivable[] TickableParts;
    }

    private static readonly Dictionary<Quest, ActiveQuestPlan> ActiveQuestPlans = new(32, ReferenceEqualityComparer.Instance);
    private static readonly HashSet<Quest> TickedActiveQuestsScratch = new(32, ReferenceEqualityComparer.Instance);
    private static List<Quest> _histListRef;
    private static int _histListVer = -1;
    private static int _histListCount = -1;
    private static int _histNextActionTick = int.MinValue;
    private static int _histLastCheckedTick = int.MaxValue;

    // --- Diagnostics for tests ---
    internal static int DiagWindShaderFlushCount;
    internal static int DiagWorldPawnGCFastPassCount;

    public static void ResetAll()
    {
        _swayDirty = true;
        _lastPushedSwayMap = null;
        _lastPushedSwayHead = float.NaN;
        _lastPushedSwayMatCount = -1;

        _lastPathGridGame = null;
        _lastPathGridInstance = null;
        _lastPathGridDayIndex = int.MinValue;
        _lastPathGridLayerCount = -1;

        Array.Clear(_ideoPlans, 0, _ideoPlans.Length);
        Array.Clear(_mapCompCaches, 0, _mapCompCaches.Length);
        _woDefInertCache = null;

        _histListRef = null;
        _histListVer = -1;
        _histListCount = -1;
        _histNextActionTick = int.MinValue;
        _histLastCheckedTick = int.MaxValue;
        ActiveQuestPlans.Clear();

        ClearGcScratch();
    }

    public static void RemoveMap(Map map)
    {
        if (map == null) return;
        if (_lastPushedSwayMap == map)
        {
            _lastPushedSwayMap = null;
            _swayDirty = true;
        }
        int idx = map.Index;
        if ((uint)idx < (uint)_mapCompCaches.Length)
        {
            _mapCompCaches[idx] = null;
        }
        for (int i = 0; i < _mapCompCaches.Length; i++)
        {
            if (_mapCompCaches[i]?.Map == map)
            {
                _mapCompCaches[i] = null;
            }
        }
    }

    public static void ReindexSurvivingMaps()
    {
        List<MapCompTickCache> survivors = null;
        int maxIdx = -1;
        for (int i = 0; i < _mapCompCaches.Length; i++)
        {
            MapCompTickCache c = _mapCompCaches[i];
            if (c?.Map == null) continue;
            int newIdx = c.Map.Index;
            if (newIdx >= 0)
            {
                survivors ??= new List<MapCompTickCache>(4);
                survivors.Add(c);
                if (newIdx > maxIdx) maxIdx = newIdx;
            }
        }
        if (maxIdx >= _mapCompCaches.Length)
        {
            Array.Resize(ref _mapCompCaches, Math.Max(maxIdx + 16, _mapCompCaches.Length * 2));
        }
        Array.Clear(_mapCompCaches, 0, _mapCompCaches.Length);
        if (survivors != null)
        {
            for (int i = 0; i < survivors.Count; i++)
            {
                MapCompTickCache c = survivors[i];
                int newIdx = c.Map.Index;
                if ((uint)newIdx < (uint)_mapCompCaches.Length)
                {
                    _mapCompCaches[newIdx] = c;
                }
            }
        }
    }

    private static void ClearGcScratch()
    {
        GcFactionLeaders.Clear();
        GcKidnappedPawns.Clear();
        GcPlayLogPawns.Clear();
        GcBattleLogPawns.Clear();
        GcActiveTalePawns.Clear();
        GcUnknownActiveTales.Clear();
        GcUnknownPlayLogEntries.Clear();
        GcReservingQuestParts.Clear();
    }

    public static void RefreshExternalPatchFlags()
    {
        _extTempTerrain =
            ModCompatibility.HasExternalHarmonyPatch(_miTempTerrainTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miTempTerrainDoCell) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFreezeDoCell) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFreezeWater) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFreezeMelt) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFreezeCanEver);

        _extWindTick =
            ModCompatibility.HasExternalHarmonyPatch(_miWindTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWindBaseSpeed) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWindGetAllConds);

        _extPlantTickLong =
            ModCompatibility.HasExternalHarmonyPatch(_miPlantTickLong) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingWithCompsTickLong) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantCheckLeafless) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantMakeLeafless) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantGrowthRate) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantGrowthPerTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantFactorFert) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantFactorLight) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantFactorTemp) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantFactorHaze) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantFactorDrought) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantCurrentlyCultivated) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantLeaflessThresh) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantDyingDmg) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantDyingLight) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantDyingVac) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantDyingTerrTags) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantDyingPol) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantDyingNoPol) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantResting) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantHasEnoughLight) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantUtilGrowthSeason) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantUtilFert) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantUtilLight) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlantUtilTemp) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingAmbientTemp) ||
            ModCompatibility.HasExternalHarmonyPatch(_miTryGetTempForCell) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetVacuum) ||
            ModCompatibility.HasExternalHarmonyPatch(_miNoxiousHaze) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGlowGridGround) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFertilityAt) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFertilityCalcAt);

        _extFleckTick =
            ModCompatibility.HasExternalHarmonyPatch(_miFleckMgrTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFleckSysStaticTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFleckSysThrownTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFleckSysSplashTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFleckStaticInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFleckThrownInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFleckSplashInterval);

        _extWildPlant =
            ModCompatibility.HasExternalHarmonyPatch(_miWildPlantTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildPlantTickInternal) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildPlantDesiredAt) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildPlantBaseDesiredAt) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildPlantCheckSpawn) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildPlantGoodCaveRoof) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildPlantCanRegrow) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFertilityAt) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFertilityCalcAt);

        _extWildAnimal =
            ModCompatibility.HasExternalHarmonyPatch(_miWildAnimalTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildAnimalDesiredDensity) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildAnimalDesiredWeight) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildAnimalEcoFull) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildAnimalCurrentWeight) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWildAnimalSpawnAt);

        _extRitualDateTick =
            ModCompatibility.HasExternalHarmonyPatch(_miRitualDateTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miRitualDateCurRel) ||
            ModCompatibility.HasExternalHarmonyPatch(_miRitualDateOccurs) ||
            ModCompatibility.HasExternalHarmonyPatch(_miRitualTrigBaseTick);

        _extIdeoTick =
            ModCompatibility.HasExternalHarmonyPatch(_miIdeoTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPreceptTick);

        _extPreceptRoleFast =
            _extIdeoTick ||
            ModCompatibility.HasExternalHarmonyPatch(_miPreceptRoleTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPreceptRoleSingleRecache) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPreceptRoleMultiRecache);

        _extPreceptRitualFast =
            _extIdeoTick ||
            _extRitualDateTick ||
            ModCompatibility.HasExternalHarmonyPatch(_miPreceptRitualTick);

        _extWorldObjectsTick =
            ModCompatibility.HasExternalHarmonyPatch(_miWorldObjectsTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldObjectDoTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldObjectTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldObjectTickInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapParentTickInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapParentCheckRemove) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSettlementTickInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSettlementTraderTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSettlementCheckDefeated) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldObjCompTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldObjCompTickInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFormCaravanTickInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(_miTimedDetectTickInterval);

        _extWorldPathGridTick =
            ModCompatibility.HasExternalHarmonyPatch(_miWorldPathGridTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldPathRecalc1) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldPathRecalc2);

        _extWorldPawnGC =
            ModCompatibility.HasExternalHarmonyPatch(_miWorldPawnGCAccumulate) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldPawnGCCriticalReason) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldPawnGCPass) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldPawnGCAddRels) ||
            ModCompatibility.HasExternalHarmonyPatch(_miWorldPawnGCAddMems) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPawnUtilIsLeader) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPawnUtilIsKidnapped) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPawnUtilForSale) ||
            ModCompatibility.HasExternalHarmonyPatch(_miTrainableBonds) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPlayLogAnyConcerns) ||
            ModCompatibility.HasExternalHarmonyPatch(_miBattleLogAnyConcerns) ||
            ModCompatibility.HasExternalHarmonyPatch(_miTaleMgrAnyConcerns) ||
            ModCompatibility.HasExternalHarmonyPatch(_miQuestReserved);
        _extQuestPartReserves =
            ModCompatibility.HasExternalHarmonyPatch(_miQuestPartReservesPawn) ||
            ModCompatibility.HasExternalHarmonyPatch(_miQuestReservesPawn) ||
            ModCompatibility.HasExternalHarmonyPatch(_miQuestMgrIsReservedPawn) ||
            ModCompatibility.HasExternalHarmonyPatch(_miQuestGenWasGenerated);

        _extQuestMgrTick =
            ModCompatibility.HasExternalHarmonyPatch(_miQuestMgrTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miQuestTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miQuestPartBaseTick);
        _extSubquestGenFast =
            ModCompatibility.HasExternalHarmonyPatch(_miSubquestGenTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSubquestGenCanGen) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSubquestGenTryGen) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSubquestGravTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSubquestGravCanGen) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSubquestGravTryGen) ||
            ModCompatibility.HasExternalHarmonyPatch(_miQuestGetSubquests) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Game), nameof(Game.AnyPlayerHomeMap)));

        _extMapCompTick =
            ModCompatibility.HasExternalHarmonyPatch(_miMapCompUtilTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapCompBaseTick);

        _extPowerNetTick =
            ModCompatibility.HasExternalHarmonyPatch(_miPowerNetTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPowerNetGainRate) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPowerNetStored) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPowerNetChangeStored) ||
            ModCompatibility.HasExternalHarmonyPatch(_miElecDisabled);
    }

    public static void Install(Harmony harmony)
    {
        // 1. TempTerrainManager.Tick & FreezeManager (Odyssey)
        _drainExpiredTempTerrains = BuildDrainTempTerrainDelegate();
        _miTempTerrainTick = AccessTools.Method(typeof(TempTerrainManager), nameof(TempTerrainManager.Tick));
        _miTempTerrainDoCell = AccessTools.Method(typeof(TempTerrainManager), "DoCellSteadyEffects", new[] { typeof(IntVec3) });
        _miFreezeDoCell = AccessTools.Method(typeof(FreezeManager), nameof(FreezeManager.DoCellSteadyEffects));
        _miFreezeWater = AccessTools.Method(typeof(FreezeManager), "DoWaterFreezing");
        _miFreezeMelt = AccessTools.Method(typeof(FreezeManager), "DoIceMelting");
        _miFreezeCanEver = AccessTools.Method(typeof(FreezeManager), nameof(FreezeManager.CanEverFreeze));
        if (_miTempTerrainTick != null && _drainExpiredTempTerrains != null)
        {
            harmony.Patch(_miTempTerrainTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(TempTerrainTickPrefix)) { priority = Priority.Last });
        }

        // 2. WindManager.WindManagerTick + Map.MapUpdate once-per-frame shader flush
        _miWindTick = AccessTools.Method(typeof(WindManager), nameof(WindManager.WindManagerTick));
        _miWindBaseSpeed = AccessTools.Method(typeof(WindManager), "BaseWindSpeedAt");
        _miWindGetAllConds = AccessTools.Method(typeof(GameConditionManager), nameof(GameConditionManager.GetAllGameConditionsAffectingMap));
        if (_miWindTick != null)
        {
            harmony.Patch(_miWindTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(WindManagerTickPrefix)) { priority = Priority.Last });
            MethodInfo miMapUpdate = AccessTools.Method(typeof(Map), nameof(Map.MapUpdate));
            if (miMapUpdate != null)
            {
                harmony.Patch(miMapUpdate,
                    prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(MapUpdateFlushSwayPrefix)));
            }
        }

        // 3. Plant.TickLong
        _miPlantTickLong = AccessTools.Method(typeof(Plant), nameof(Plant.TickLong));
        _miThingWithCompsTickLong = AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.TickLong));
        _miPlantCheckLeafless = AccessTools.Method(typeof(Plant), "CheckMakeLeafless");
        _miPlantMakeLeafless = AccessTools.Method(typeof(Plant), nameof(Plant.MakeLeafless));
        _miPlantGrowthRate = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.GrowthRate));
        _miPlantGrowthPerTick = AccessTools.PropertyGetter(typeof(Plant), "GrowthPerTick");
        _miPlantFactorFert = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.GrowthRateFactor_Fertility));
        _miPlantFactorLight = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.GrowthRateFactor_Light));
        _miPlantFactorTemp = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.GrowthRateFactor_Temperature));
        _miPlantFactorHaze = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.GrowthRateFactor_NoxiousHaze));
        _miPlantFactorDrought = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.GrowthRateFactor_Drought));
        _miPlantCurrentlyCultivated = AccessTools.Method(typeof(Plant), "CurrentlyCultivated");
        _miPlantLeaflessThresh = AccessTools.PropertyGetter(typeof(Plant), "LeaflessTemperatureThresh");
        _miPlantDyingDmg = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.CurrentDyingDamagePerTick));
        _miPlantDyingLight = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.DyingBecauseExposedToLight));
        _miPlantDyingVac = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.DyingBecauseExposedToVacuum));
        _miPlantDyingTerrTags = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.DyingBecauseOfTerrainTags));
        _miPlantDyingPol = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.DyingFromPollution));
        _miPlantDyingNoPol = AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.DyingFromNoPollution));
        _miPlantResting = AccessTools.PropertyGetter(typeof(Plant), "Resting");
        _miPlantHasEnoughLight = AccessTools.PropertyGetter(typeof(Plant), "HasEnoughLightToGrow");
        _miPlantUtilGrowthSeason = AccessTools.Method(typeof(PlantUtility), nameof(PlantUtility.GrowthSeasonNow), new[] { typeof(IntVec3), typeof(Map), typeof(ThingDef) });
        _miPlantUtilFert = AccessTools.Method(typeof(PlantUtility), nameof(PlantUtility.GrowthRateFactorFor_Fertility));
        _miPlantUtilLight = AccessTools.Method(typeof(PlantUtility), nameof(PlantUtility.GrowthRateFactorFor_Light));
        _miPlantUtilTemp = AccessTools.Method(typeof(PlantUtility), nameof(PlantUtility.GrowthRateFactorFor_Temperature));
        _miThingAmbientTemp = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.AmbientTemperature));
        _miTryGetTempForCell = AccessTools.Method(typeof(GenTemperature), nameof(GenTemperature.TryGetTemperatureForCell));
        _miGetVacuum = AccessTools.Method(typeof(VacuumUtility), nameof(VacuumUtility.GetVacuum));
        _miNoxiousHaze = AccessTools.Method(typeof(NoxiousHazeUtility), nameof(NoxiousHazeUtility.IsExposedToNoxiousHaze), new[] { typeof(Thing), typeof(IntVec3), typeof(Map) });
        _miGlowGridGround = AccessTools.Method(typeof(GlowGrid), nameof(GlowGrid.GroundGlowAt), new[] { typeof(IntVec3), typeof(bool), typeof(bool) });
        _miFertilityAt = AccessTools.Method(typeof(FertilityGrid), nameof(FertilityGrid.FertilityAt), new[] { typeof(IntVec3) });
        _miFertilityCalcAt = AccessTools.Method(typeof(FertilityGrid), "CalculateFertilityAt", new[] { typeof(IntVec3) });
        if (_miPlantTickLong != null)
        {
            harmony.Patch(_miPlantTickLong,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(PlantTickLongPrefix)) { priority = Priority.Last });
        }

        // 4. FleckManager.FleckManagerTick
        _miFleckMgrTick = AccessTools.Method(typeof(FleckManager), nameof(FleckManager.FleckManagerTick));
        _miFleckSysStaticTick = AccessTools.Method(typeof(FleckSystemBase<FleckStatic>), "Tick");
        _miFleckSysThrownTick = AccessTools.Method(typeof(FleckSystemBase<FleckThrown>), "Tick");
        _miFleckSysSplashTick = AccessTools.Method(typeof(FleckSystemBase<FleckSplash>), "Tick");
        _miFleckStaticInterval = AccessTools.Method(typeof(FleckStatic), nameof(FleckStatic.TimeInterval));
        _miFleckThrownInterval = AccessTools.Method(typeof(FleckThrown), nameof(FleckThrown.TimeInterval));
        _miFleckSplashInterval = AccessTools.Method(typeof(FleckSplash), nameof(FleckSplash.TimeInterval));
        if (_miFleckMgrTick != null)
        {
            harmony.Patch(_miFleckMgrTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(FleckManagerTickPrefix)) { priority = Priority.Last });
        }

        // 5. WildPlantSpawner.WildPlantSpawnerTickInternal
        _miWildPlantTick = AccessTools.Method(typeof(WildPlantSpawner), nameof(WildPlantSpawner.WildPlantSpawnerTick));
        _miWildPlantTickInternal = AccessTools.Method(typeof(WildPlantSpawner), "WildPlantSpawnerTickInternal");
        _miWildPlantDesiredAt = AccessTools.Method(typeof(WildPlantSpawner), nameof(WildPlantSpawner.GetDesiredPlantsCountAt));
        _miWildPlantBaseDesiredAt = AccessTools.Method(typeof(WildPlantSpawner), nameof(WildPlantSpawner.GetBaseDesiredPlantsCountAt));
        _miWildPlantCheckSpawn = AccessTools.Method(typeof(WildPlantSpawner), nameof(WildPlantSpawner.CheckSpawnWildPlantAt));
        _miWildPlantGoodCaveRoof = AccessTools.Method(typeof(WildPlantSpawner), "GoodRoofForCavePlant");
        _miWildPlantCanRegrow = AccessTools.Method(typeof(WildPlantSpawner), "CanRegrowAt");
        if (_miWildPlantTickInternal != null)
        {
            harmony.Patch(_miWildPlantTickInternal,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(WildPlantSpawnerTickInternalPrefix)) { priority = Priority.Last });
        }

        // 6. WildAnimalSpawner.WildAnimalSpawnerTick
        _miWildAnimalTick = AccessTools.Method(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.WildAnimalSpawnerTick));
        _miWildAnimalDesiredDensity = AccessTools.PropertyGetter(typeof(WildAnimalSpawner), "DesiredAnimalDensity");
        _miWildAnimalDesiredWeight = AccessTools.PropertyGetter(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight");
        _miWildAnimalEcoFull = AccessTools.PropertyGetter(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.AnimalEcosystemFull));
        _miWildAnimalCurrentWeight = AccessTools.PropertyGetter(typeof(WildAnimalSpawner), "CurrentTotalAnimalWeight");
        _miWildAnimalSpawnAt = AccessTools.Method(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.SpawnRandomWildAnimalAt));
        if (_miWildAnimalTick != null)
        {
            harmony.Patch(_miWildAnimalTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(WildAnimalSpawnerTickPrefix)) { priority = Priority.Last });
        }

        // 7. RitualObligationTrigger_Date.Tick & Ideo.IdeoTick
        _miRitualDateTick = AccessTools.Method(typeof(RitualObligationTrigger_Date), nameof(RitualObligationTrigger_Date.Tick));
        _miRitualDateCurRel = AccessTools.Method(typeof(RitualObligationTrigger_Date), nameof(RitualObligationTrigger_Date.CurrentTickRelative));
        _miRitualDateOccurs = AccessTools.Method(typeof(RitualObligationTrigger_Date), nameof(RitualObligationTrigger_Date.OccursOnTick));
        _miRitualTrigBaseTick = AccessTools.Method(typeof(RitualObligationTrigger), nameof(RitualObligationTrigger.Tick));
        if (_miRitualDateTick != null)
        {
            harmony.Patch(_miRitualDateTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(RitualDateTickPrefix)) { priority = Priority.Last });
        }

        _miIdeoTick = AccessTools.Method(typeof(Ideo), nameof(Ideo.IdeoTick));
        _miPreceptTick = AccessTools.Method(typeof(Precept), nameof(Precept.Tick));
        _miPreceptRoleTick = AccessTools.Method(typeof(Precept_Role), nameof(Precept_Role.Tick));
        _miPreceptRoleSingleRecache = AccessTools.Method(typeof(Precept_RoleSingle), nameof(Precept_RoleSingle.RecacheActivity));
        _miPreceptRoleMultiRecache = AccessTools.Method(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.RecacheActivity));
        _miPreceptRitualTick = AccessTools.Method(typeof(Precept_Ritual), nameof(Precept_Ritual.Tick));
        if (_miIdeoTick != null)
        {
            harmony.Patch(_miIdeoTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(IdeoTickPrefix)) { priority = Priority.Last });
            MethodInfo miAddP = AccessTools.Method(typeof(Ideo), nameof(Ideo.AddPrecept));
            if (miAddP != null) harmony.Patch(miAddP, postfix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(InvalidateIdeoTickCache)));
            MethodInfo miRemP = AccessTools.Method(typeof(Ideo), nameof(Ideo.RemovePrecept));
            if (miRemP != null) harmony.Patch(miRemP, postfix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(InvalidateIdeoTickCache)));
            MethodInfo miExpP = AccessTools.Method(typeof(Ideo), nameof(Ideo.ExposeData));
            if (miExpP != null) harmony.Patch(miExpP, postfix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(InvalidateIdeoTickCache)));
            MethodInfo miCopyP = AccessTools.Method(typeof(Ideo), nameof(Ideo.CopyTo));
            if (miCopyP != null) harmony.Patch(miCopyP, postfix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(InvalidateIdeoTickCacheCopyTo)));
            MethodInfo miRecacheP = AccessTools.Method(typeof(Ideo), nameof(Ideo.RecachePrecepts));
            if (miRecacheP != null) harmony.Patch(miRecacheP, postfix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(InvalidateIdeoTickCache)));
        }

        // 8. WorldObjectsHolder.WorldObjectsHolderTick (inert mapless/stockless vanilla Settlement skip)
        _miWorldObjectsTick = AccessTools.Method(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick));
        _miWorldObjectDoTick = AccessTools.Method(typeof(WorldObject), nameof(WorldObject.DoTick));
        _miWorldObjectTick = AccessTools.Method(typeof(WorldObject), "Tick");
        _miWorldObjectTickInterval = AccessTools.Method(typeof(WorldObject), "TickInterval", new[] { typeof(int) });
        _miMapParentTickInterval = AccessTools.Method(typeof(MapParent), "TickInterval", new[] { typeof(int) });
        _miMapParentCheckRemove = AccessTools.Method(typeof(MapParent), nameof(MapParent.CheckRemoveMapNow));
        _miSettlementTickInterval = AccessTools.Method(typeof(Settlement), "TickInterval", new[] { typeof(int) });
        _miSettlementTraderTick = AccessTools.Method(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.TraderTrackerTick));
        _miSettlementCheckDefeated = AccessTools.Method(typeof(SettlementDefeatUtility), nameof(SettlementDefeatUtility.CheckDefeated));
        _miWorldObjCompTick = AccessTools.Method(typeof(WorldObjectComp), nameof(WorldObjectComp.CompTick));
        _miWorldObjCompTickInterval = AccessTools.Method(typeof(WorldObjectComp), nameof(WorldObjectComp.CompTickInterval), new[] { typeof(int) });
        _miFormCaravanTickInterval = AccessTools.Method(typeof(FormCaravanComp), nameof(FormCaravanComp.CompTickInterval), new[] { typeof(int) });
        _miTimedDetectTickInterval = AccessTools.Method(typeof(TimedDetectionRaids), nameof(TimedDetectionRaids.CompTickInterval), new[] { typeof(int) });
        if (_miWorldObjectsTick != null)
        {
            harmony.Patch(_miWorldObjectsTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(WorldObjectsHolderTickPrefix)) { priority = Priority.Last });
        }

        // 9. WorldPathGrid.WorldPathGridTick (O(1) day guard with layer/preview invalidation)
        _miWorldPathGridTick = AccessTools.Method(typeof(WorldPathGrid), nameof(WorldPathGrid.WorldPathGridTick));
        _miWorldPathRecalc1 = AccessTools.Method(typeof(WorldPathGrid), nameof(WorldPathGrid.RecalculateLayerPerceivedPathCosts), new[] { typeof(PlanetLayer) });
        _miWorldPathRecalc2 = AccessTools.Method(typeof(WorldPathGrid), nameof(WorldPathGrid.RecalculateLayerPerceivedPathCosts), new[] { typeof(PlanetLayer), typeof(int?) });
        if (_miWorldPathGridTick != null)
        {
            harmony.Patch(_miWorldPathGridTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(WorldPathGridTickPrefix)) { priority = Priority.Last });
            MethodInfo miLayerAdded = AccessTools.Method(typeof(WorldPathGrid), "OnPlanetLayerAdded");
            if (miLayerAdded != null)
            {
                harmony.Patch(miLayerAdded, postfix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(InvalidateWorldPathGridGuard)));
            }
            if (_miWorldPathRecalc2 != null)
            {
                harmony.Patch(_miWorldPathRecalc2, postfix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(InvalidateWorldPathGridGuard)));
            }
        }

        // 10. WorldPawnGC.AccumulatePawnGCData (O(P + M) critical pawn pre-index)
        _miWorldPawnGCAccumulate = AccessTools.Method(typeof(WorldPawnGC), "AccumulatePawnGCData", new[] { typeof(Dictionary<Pawn, string>) });
        _miWorldPawnGCCriticalReason = AccessTools.Method(typeof(WorldPawnGC), "GetCriticalPawnReason", new[] { typeof(Pawn) });
        _miWorldPawnGCPass = AccessTools.Method(typeof(WorldPawnGC), nameof(WorldPawnGC.PawnGCPass));
        _miWorldPawnGCAddRels = AccessTools.Method(typeof(WorldPawnGC), nameof(WorldPawnGC.AddAllRelationships));
        _miWorldPawnGCAddMems = AccessTools.Method(typeof(WorldPawnGC), nameof(WorldPawnGC.AddAllMemories));
        _miPawnUtilIsLeader = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.IsFactionLeader));
        _miPawnUtilIsKidnapped = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.IsKidnappedPawn));
        _miPawnUtilForSale = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.ForSaleBySettlement));
        _miTrainableBonds = AccessTools.Method(typeof(TrainableUtility), nameof(TrainableUtility.GetAllColonistBondsFor));
        _miPlayLogAnyConcerns = AccessTools.Method(typeof(PlayLog), nameof(PlayLog.AnyEntryConcerns));
        _miBattleLogAnyConcerns = AccessTools.Method(typeof(BattleLog), nameof(BattleLog.AnyEntryConcerns));
        _miTaleMgrAnyConcerns = AccessTools.Method(typeof(TaleManager), nameof(TaleManager.AnyActiveTaleConcerns));
        _miQuestReserved = AccessTools.Method(typeof(QuestUtility), nameof(QuestUtility.IsReservedByQuestOrQuestBeingGenerated));
        _miQuestPartReservesPawn = AccessTools.Method(typeof(QuestPart), nameof(QuestPart.QuestPartReserves), new[] { typeof(Pawn) });
        _miQuestReservesPawn = AccessTools.Method(typeof(Quest), nameof(Quest.QuestReserves), new[] { typeof(Pawn) });
        _miQuestMgrIsReservedPawn = AccessTools.Method(typeof(QuestManager), nameof(QuestManager.IsReservedByAnyQuest), new[] { typeof(Pawn) });
        _miQuestGenWasGenerated = AccessTools.Method(typeof(QuestGen), nameof(QuestGen.WasGeneratedForQuestBeingGenerated), new[] { typeof(Pawn) });
        if (_miWorldPawnGCAccumulate != null)
        {
            harmony.Patch(_miWorldPawnGCAccumulate,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(AccumulatePawnGCDataPrefix)) { priority = Priority.Last });
        }

        // 11. QuestManager.QuestManagerTick
        _miQuestMgrTick = AccessTools.Method(typeof(QuestManager), nameof(QuestManager.QuestManagerTick));
        _miQuestTick = AccessTools.Method(typeof(Quest), nameof(Quest.QuestTick));
        _miQuestPartBaseTick = AccessTools.Method(typeof(QuestPartActivable), nameof(QuestPartActivable.QuestPartTick));
        _miSubquestGenTick = AccessTools.Method(typeof(QuestPart_SubquestGenerator), nameof(QuestPart_SubquestGenerator.QuestPartTick));
        _miSubquestGenCanGen = AccessTools.PropertyGetter(typeof(QuestPart_SubquestGenerator), "CanGenerateSubquest");
        _miSubquestGenTryGen = AccessTools.Method(typeof(QuestPart_SubquestGenerator), "TryGenerateSubquest");
        _miSubquestGravTick = AccessTools.Method(typeof(QuestPart_SubquestGenerator_Gravcores), nameof(QuestPart_SubquestGenerator_Gravcores.QuestPartTick));
        _miSubquestGravCanGen = AccessTools.PropertyGetter(typeof(QuestPart_SubquestGenerator_Gravcores), "CanGenerateSubquest");
        _miSubquestGravTryGen = AccessTools.Method(typeof(QuestPart_SubquestGenerator_Gravcores), "TryGenerateSubquest");
        _miQuestGetSubquests = AccessTools.Method(typeof(QuestUtility), nameof(QuestUtility.GetSubquests));
        if (_miQuestMgrTick != null)
        {
            harmony.Patch(_miQuestMgrTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(QuestManagerTickPrefix)) { priority = Priority.Last });
        }

        // 12. MapComponentUtility.MapComponentTick (List._version tracked; WorldComponentTick intentionally left vanilla as it gave ~0ms speedup)
        _miMapCompUtilTick = AccessTools.Method(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick));
        _miMapCompBaseTick = AccessTools.Method(typeof(MapComponent), nameof(MapComponent.MapComponentTick));
        if (_miMapCompUtilTick != null)
        {
            harmony.Patch(_miMapCompUtilTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(MapComponentTickPrefix)) { priority = Priority.Last });
        }

        // 13. PowerNet.PowerNetTick
        _miPowerNetTick = AccessTools.Method(typeof(PowerNet), nameof(PowerNet.PowerNetTick));
        _miPowerNetGainRate = AccessTools.Method(typeof(PowerNet), nameof(PowerNet.CurrentEnergyGainRate));
        _miPowerNetStored = AccessTools.Method(typeof(PowerNet), nameof(PowerNet.CurrentStoredEnergy));
        _miPowerNetChangeStored = AccessTools.Method(typeof(PowerNet), "ChangeStoredEnergy");
        _miElecDisabled = AccessTools.Method(typeof(GameConditionManager), nameof(GameConditionManager.ElectricityDisabled));
        if (_miPowerNetTick != null)
        {
            harmony.Patch(_miPowerNetTick,
                prefix: new HarmonyMethod(typeof(FastMapAndWorldPatches), nameof(PowerNetTickPrefix)) { priority = Priority.Last });
        }

        RefreshExternalPatchFlags();
    }

    // =========================================================================
    // 1. TempTerrainManager.Tick & FreezeManager (Odyssey)
    // =========================================================================

    private static Action<TempTerrainManager, int> BuildDrainTempTerrainDelegate()
    {
        try
        {
            FieldInfo fQueue = AccessTools.Field(typeof(TempTerrainManager), "terrainToRemove");
            FieldInfo fMap = AccessTools.Field(typeof(TempTerrainManager), "map");
            FieldInfo fTerrainGrid = AccessTools.Field(typeof(Map), nameof(Map.terrainGrid));
            MethodInfo mRemoveTemp = AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.RemoveTempTerrain), new[] { typeof(IntVec3), typeof(bool), typeof(bool) });
            if (fQueue == null || fMap == null || fTerrainGrid == null || mRemoveTemp == null) return null;

            Type qType = fQueue.FieldType; // PriorityQueue<TerrainRemoveTick, int>
            PropertyInfo pCount = qType.GetProperty("Count");
            MethodInfo mGetCount = pCount?.GetGetMethod();
            MethodInfo mPeek = qType.GetMethod("Peek", Type.EmptyTypes);
            MethodInfo mDequeue = qType.GetMethod("Dequeue", Type.EmptyTypes);
            if (mGetCount == null || mPeek == null || mDequeue == null) return null;

            Type elemType = mPeek.ReturnType; // internal struct TerrainRemoveTick
            FieldInfo fTick = elemType.GetField("tick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo fCell = elemType.GetField("cell", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fTick == null || fCell == null) return null;

            DynamicMethod dm = new("RimTurbo_DrainExpiredTempTerrains", typeof(void), new[] { typeof(TempTerrainManager), typeof(int) }, typeof(TempTerrainManager), skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locQueue = il.DeclareLocal(qType);
            LocalBuilder locTg = il.DeclareLocal(typeof(TerrainGrid));
            LocalBuilder locElem = il.DeclareLocal(elemType);

            Label lblDone = il.DefineLabel();
            Label lblLoopCheck = il.DefineLabel();

            // locQueue = arg0.terrainToRemove; if (locQueue == null || locQueue.Count == 0) return;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fQueue);
            il.Emit(OpCodes.Stloc, locQueue);
            il.Emit(OpCodes.Ldloc, locQueue);
            il.Emit(OpCodes.Brfalse, lblDone);
            il.Emit(OpCodes.Ldloc, locQueue);
            il.Emit(OpCodes.Callvirt, mGetCount);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ble, lblDone);

            // locTg = arg0.map.terrainGrid;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fMap);
            il.Emit(OpCodes.Ldfld, fTerrainGrid);
            il.Emit(OpCodes.Stloc, locTg);

            // while (locQueue.Count > 0 && locQueue.Peek().tick <= ticksGame)
            il.MarkLabel(lblLoopCheck);
            il.Emit(OpCodes.Ldloc, locQueue);
            il.Emit(OpCodes.Callvirt, mGetCount);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ble, lblDone);

            il.Emit(OpCodes.Ldloc, locQueue);
            il.Emit(OpCodes.Callvirt, mPeek);
            il.Emit(OpCodes.Stloc, locElem);
            il.Emit(OpCodes.Ldloca, locElem);
            il.Emit(OpCodes.Ldfld, fTick);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Bgt, lblDone);

            // locTg.RemoveTempTerrain(locQueue.Dequeue().cell, false, false);
            il.Emit(OpCodes.Ldloc, locTg);
            il.Emit(OpCodes.Ldloc, locQueue);
            il.Emit(OpCodes.Callvirt, mDequeue);
            il.Emit(OpCodes.Stloc, locElem);
            il.Emit(OpCodes.Ldloca, locElem);
            il.Emit(OpCodes.Ldfld, fCell);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, mRemoveTemp);
            il.Emit(OpCodes.Br, lblLoopCheck);

            il.MarkLabel(lblDone);
            il.Emit(OpCodes.Ret);

            return (Action<TempTerrainManager, int>)dm.CreateDelegate(typeof(Action<TempTerrainManager, int>));
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimTurbo 1.7] Could not compile DrainExpiredTempTerrains helper (falling back to vanilla TempTerrainManager.Tick): {ex.Message}");
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TerrainDef FastTerrainAt(TerrainDef[] tempGrid, TerrainDef[] underGrid, TerrainDef[] foundGrid, TerrainDef[] topGrid, int idx)
    {
        TerrainDef t = tempGrid[idx];
        if (t != null) return t;
        if (underGrid[idx] == null && foundGrid[idx] != null) return foundGrid[idx];
        return topGrid[idx] ?? TerrainDefOf.Soil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FastSurroundedByWater(IntVec3 c, Map map, TerrainDef[] tempGrid, TerrainDef[] underGrid, TerrainDef[] foundGrid, TerrainDef[] topGrid, CellIndices indices)
    {
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        int x = c.x;
        int z = c.z;
        if (z + 1 < sizeZ && !FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, indices.CellToIndex(x, z + 1)).IsWater) return false;
        if (x + 1 < sizeX && !FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, indices.CellToIndex(x + 1, z)).IsWater) return false;
        if (z - 1 >= 0 && !FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, indices.CellToIndex(x, z - 1)).IsWater) return false;
        if (x - 1 >= 0 && !FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, indices.CellToIndex(x - 1, z)).IsWater) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FastSurroundedByIce(IntVec3 c, Map map, TerrainDef[] tempGrid, TerrainDef[] underGrid, TerrainDef[] foundGrid, TerrainDef[] topGrid, CellIndices indices, TerrainDef thinIce)
    {
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        int x = c.x;
        int z = c.z;
        if (z + 1 < sizeZ && FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, indices.CellToIndex(x, z + 1)) != thinIce) return false;
        if (x + 1 < sizeX && FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, indices.CellToIndex(x + 1, z)) != thinIce) return false;
        if (z - 1 >= 0 && FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, indices.CellToIndex(x, z - 1)) != thinIce) return false;
        if (x - 1 >= 0 && FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, indices.CellToIndex(x - 1, z)) != thinIce) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float FastCellTemperature(IntVec3 c, Map map, Room room)
    {
        if (room != null) return room.Temperature;
        GenTemperature.TryGetTemperatureForCell(c, map, out float temp);
        return temp;
    }

    public static bool TempTerrainTickPrefix(TempTerrainManager __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extTempTerrain || _drainExpiredTempTerrains == null || __instance == null)
            return true;

        Map map = FieldAccess.TempTerrainMgrMap(__instance);
        if (map == null) return true;

        int area = map.Area;
        int num = Mathf.CeilToInt(area * 0.0006f);
        ref int cycleIndex = ref FieldAccess.TempTerrainMgrCycleIndex(__instance);
        int ticksGame = Find.TickManager.TicksGame;
        FreezeManager fm = ModsConfig.OdysseyActive ? FieldAccess.TempTerrainMgrFreezeMgr(__instance) : null;

        if (fm == null || area <= 0)
        {
            if (area > 0)
            {
                int ci = cycleIndex;
                for (int i = 0; i < num; i++)
                {
                    if (ci >= area) ci = 0;
                    ci++;
                }
                cycleIndex = ci;
            }
            _drainExpiredTempTerrains(__instance, ticksGame);
            return false;
        }

        MapSpatialCache.MapData mapData = MapSpatialCache.GetOrCreate(map);
        MapSpatialCache.EnsureTerrainFlags(mapData, map, ticksGame);

        bool anyFreeze = mapData == null || mapData.HasAnyFreezeableTerrain;
        bool anyThinIce = mapData == null || mapData.HasAnyThinIce;

        // Exact temperature short-circuit: when there is NO ThinIce AND OutdoorTemp > -7C, only an indoor cold room (<= -7C)
        // that actually contains freezeable terrain can freeze. Cache per-Room freezeable presence, cleared on ANY TerrainChangeEpoch or ObstacleEpoch change!
        if (!anyThinIce && anyFreeze && map.mapTemperature.OutdoorTemp > -7f)
        {
            if (map.regionAndRoomUpdater.AnythingToRebuild)
            {
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
            bool anyColdRoomWithFreezeable = false;
            IReadOnlyList<Room> allRooms = map.regionGrid.AllRooms;
            int terrEpoch = mapData?.TerrainChangeEpoch ?? 0;
            int obstEpoch = mapData?.ObstacleEpoch ?? 0;
            if (mapData != null && (mapData.RoomFreezeableCacheTerrEpoch != terrEpoch || mapData.RoomFreezeableCacheObstEpoch != obstEpoch))
            {
                mapData.RoomFreezeableCache.Clear();
                mapData.RoomFreezeableCacheTerrEpoch = terrEpoch;
                mapData.RoomFreezeableCacheObstEpoch = obstEpoch;
            }
            TerrainGrid tgCheck = map.terrainGrid;
            for (int r = 0; r < allRooms.Count; r++)
            {
                Room rm = allRooms[r];
                if (rm != null && !rm.UsesOutdoorTemperature && rm.Temperature <= -7f)
                {
                    if (mapData != null && tgCheck != null)
                    {
                        int cellCount = rm.CellCount;
                        if (!mapData.RoomFreezeableCache.TryGetValue(rm.ID, out var entry) || entry.cellCount != cellCount)
                        {
                            bool hasFr = false;
                            foreach (IntVec3 rc in rm.Cells)
                            {
                                if (tgCheck.TerrainAt(rc).canFreeze)
                                {
                                    hasFr = true;
                                    break;
                                }
                            }
                            entry = (cellCount, hasFr);
                            mapData.RoomFreezeableCache[rm.ID] = entry;
                        }
                        if (entry.hasFreezeable)
                        {
                            anyColdRoomWithFreezeable = true;
                            break;
                        }
                    }
                    else
                    {
                        anyColdRoomWithFreezeable = true;
                        break;
                    }
                }
            }
            if (!anyColdRoomWithFreezeable)
            {
                anyFreeze = false;
            }
        }

        if (!anyFreeze && !anyThinIce)
        {
            int ci = cycleIndex;
            for (int i = 0; i < num; i++)
            {
                if (ci >= area) ci = 0;
                ci++;
            }
            cycleIndex = ci;
            _drainExpiredTempTerrains(__instance, ticksGame);
            return false;
        }

        TerrainGrid tg = map.terrainGrid;
        TerrainDef[] tempGrid = FieldAccess.TerrainGridTempGrid(tg);
        TerrainDef[] topGrid = tg.topGrid;
        TerrainDef[] underGrid = FieldAccess.TerrainGridUnderGrid(tg);
        TerrainDef[] foundGrid = tg.foundationGrid;
        TerrainDef thinIce = TerrainDefOf.ThinIce;
        CellIndices indices = map.cellIndices;
        RegionGrid regionGrid = map.regionGrid;
        List<IntVec3> allCells = map.cellsInRandomOrder.GetAll();
        List<IntVec3> tmpCells = FieldAccess.FreezeMgrTmpCells(fm);
        bool regionsReady = false;

        for (int i = 0; i < num; i++)
        {
            if (cycleIndex >= area)
            {
                cycleIndex = 0;
            }
            IntVec3 c = allCells[cycleIndex];
            cycleIndex++;
            int cIdx = indices.CellToIndex(c);

            Room room = null;
            bool roomFetched = false;
            float cellTemp = 0f;

            // 1. DoWaterFreezing: check terrain.canFreeze FIRST (O(1) array read) before touching Room/Temperature!
            if (anyFreeze)
            {
                TerrainDef terr = FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, cIdx);
                if (terr.canFreeze)
                {
                    if (!regionsReady)
                    {
                        if (map.regionAndRoomUpdater.AnythingToRebuild)
                        {
                            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                        }
                        regionsReady = true;
                    }
                    room = regionGrid.GetValidRegionAt_NoRebuild(c)?.Room;
                    cellTemp = FastCellTemperature(c, map, room);
                    roomFetched = true;

                    if (cellTemp <= -7f && !FastSurroundedByWater(c, map, tempGrid, underGrid, foundGrid, topGrid, indices))
                    {
                        float chance = 0.003f * (cellTemp / -5f);
                        WaterBody waterBody = c.GetWaterBody(map);
                        if (waterBody != null && waterBody.numCellsCanFreeze > 0)
                        {
                            chance += (1f - chance) * Mathf.Pow((float)waterBody.numCellsFrozen / (float)waterBody.numCellsCanFreeze, 10f);
                        }
                        if (FastSurroundedByIce(c, map, tempGrid, underGrid, foundGrid, topGrid, indices, thinIce))
                        {
                            chance = 1f;
                        }
                        if (Rand.Chance(chance))
                        {
                            tmpCells.Clear();
                            int radCount = GenRadial.NumCellsInRadius(2.9f);
                            for (int r = 0; r < radCount; r++)
                            {
                                IntVec3 item = c + GenRadial.RadialPattern[r];
                                if (!item.InBounds(map)) continue;
                                int itemIdx = indices.CellToIndex(item);
                                if (!FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, itemIdx).canFreeze) continue;
                                if (regionGrid.GetValidRegionAt_NoRebuild(item)?.Room != room) continue;
                                if (!FastSurroundedByWater(item, map, tempGrid, underGrid, foundGrid, topGrid, indices))
                                {
                                    tmpCells.Add(item);
                                }
                            }
                            for (int j = 0; j < tmpCells.Count; j++)
                            {
                                tg.SetTempTerrain(tmpCells[j], thinIce);
                            }
                            if (tmpCells.Count > 0)
                            {
                                anyThinIce = true;
                                regionsReady = false;
                            }
                        }
                    }
                }
            }

            // 2. DoIceMelting: ONLY runs when the map actually has ThinIce!
            if (anyThinIce)
            {
                if (!regionsReady)
                {
                    if (map.regionAndRoomUpdater.AnythingToRebuild)
                    {
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    }
                    regionsReady = true;
                }
                if (!roomFetched)
                {
                    room = regionGrid.GetValidRegionAt_NoRebuild(c)?.Room;
                    cellTemp = FastCellTemperature(c, map, room);
                }

                if (cellTemp >= 2f && Rand.Chance(0.001f * ((cellTemp + 5f) / 5f)))
                {
                    tmpCells.Clear();
                    int radCount = GenRadial.NumCellsInRadius(2.9f);
                    for (int r = 0; r < radCount; r++)
                    {
                        IntVec3 item = c + GenRadial.RadialPattern[r];
                        if (!item.InBounds(map)) continue;
                        int itemIdx = indices.CellToIndex(item);
                        // Check ThinIce FIRST before expensive room lookup!
                        if (FastTerrainAt(tempGrid, underGrid, foundGrid, topGrid, itemIdx) != thinIce) continue;
                        if (regionGrid.GetValidRegionAt_NoRebuild(item)?.Room != room) continue;
                        if (!FastSurroundedByIce(item, map, tempGrid, underGrid, foundGrid, topGrid, indices, thinIce))
                        {
                            tmpCells.Add(item);
                        }
                    }
                    for (int j = 0; j < tmpCells.Count; j++)
                    {
                        tg.RemoveTempTerrain(tmpCells[j]);
                    }
                    if (tmpCells.Count > 0)
                    {
                        regionsReady = false;
                    }
                }
            }
        }

        _drainExpiredTempTerrains(__instance, ticksGame);
        return false;
    }

    // =========================================================================
    // 2. WindManager.WindManagerTick + Map.MapUpdate once-per-frame shader flush
    // =========================================================================

    public static bool WindManagerTickPrefix(WindManager __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extWindTick || __instance == null) return true;
        Map map = FieldAccess.WindMgrMap(__instance);
        if (map == null) return true;

        float curWindFactor = map.weatherManager.CurWindSpeedFactor;
        float windSpeed = FieldAccess.CallWindMgrBaseWindSpeedAt(__instance, Find.TickManager.TicksAbs) * curWindFactor;
        float minWind = map.weatherManager.CurWindSpeedOffset;

        GameConditionManager mapGcm = map.gameConditionManager;
        GameConditionManager worldGcm = Find.World?.gameConditionManager;
        if ((mapGcm != null && mapGcm.ActiveConditions.Count > 0) || (worldGcm != null && worldGcm.ActiveConditions.Count > 0))
        {
            List<GameCondition> tmpConds = FieldAccess.WindMgrTempConditions(__instance);
            tmpConds.Clear();
            mapGcm.GetAllGameConditionsAffectingMap(map, tmpConds);
            for (int i = 0; i < tmpConds.Count; i++)
            {
                float mw = tmpConds[i].MinWindSpeed();
                if (mw > minWind) minWind = mw;
            }
        }

        if (minWind > 0f)
        {
            float rangeMin = 0.04f * curWindFactor;
            float rangeMax = 2f * curWindFactor;
            float adjusted = (windSpeed - rangeMin) / (rangeMax - rangeMin) * (rangeMax - minWind);
            windSpeed = minWind + adjusted;
        }

        List<Thing> windSources = map.listerThings.ThingsInGroup(ThingRequestGroup.WindSource);
        for (int j = 0; j < windSources.Count; j++)
        {
            CompWindSource comp = windSources[j].TryGetComp<CompWindSource>();
            if (comp != null && comp.wind > windSpeed)
            {
                windSpeed = comp.wind;
            }
        }

        FieldAccess.WindMgrCachedWindSpeed(__instance) = windSpeed;

        ref float plantSwayHead = ref FieldAccess.WindMgrPlantSwayHead(__instance);
        if (Prefs.PlantWindSway)
        {
            plantSwayHead += Mathf.Min(windSpeed, 1f);
        }
        else
        {
            plantSwayHead = 0f;
        }

        // Defer GPU Material.SetFloat(SwayHead) from 35x/frame (per tick) to 1x/frame in Map.MapUpdate!
        if (Find.CurrentMap == map)
        {
            _swayDirty = true;
        }
        return false;
    }

    public static void MapUpdateFlushSwayPrefix(Map __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extWindTick || __instance == null || __instance.Disposed) return;
        if (!WorldRendererUtility.DrawingMap || Find.CurrentMap != __instance) return;

        WindManager wm = __instance.windManager;
        if (wm == null) return;
        float sway = FieldAccess.WindMgrPlantSwayHead(wm);
        List<Material> mats = FieldAccess.WindMgrPlantMaterials(null);
        if (mats == null) return;

        int matCount = mats.Count;
        if (_swayDirty || _lastPushedSwayMap != __instance || _lastPushedSwayHead != sway || _lastPushedSwayMatCount != matCount)
        {
            int propId = ShaderPropertyIDs.SwayHead;
            for (int i = 0; i < matCount; i++)
            {
                mats[i].SetFloat(propId, sway);
            }
            _swayDirty = false;
            _lastPushedSwayMap = __instance;
            _lastPushedSwayHead = sway;
            _lastPushedSwayMatCount = matCount;
            DiagWindShaderFlushCount++;
        }
    }

    // =========================================================================
    // 3. Plant.TickLong (Exact typeof(Plant) fused single-lookup fast path)
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RefreshMinOutdoorRoomTemp(MapSpatialCache.MapData data, Map map)
    {
        float outTemp = map.mapTemperature.OutdoorTemp;
        data.PlantTickOutdoorTemp = outTemp;
        float minOutRoomTemp = outTemp;
        IReadOnlyList<Room> allRooms = map.regionGrid?.AllRooms;
        if (allRooms != null)
        {
            for (int r = 0; r < allRooms.Count; r++)
            {
                Room rm = allRooms[r];
                if (rm != null && rm.UsesOutdoorTemperature)
                {
                    float rt = rm.Temperature;
                    if (rt < minOutRoomTemp) minOutRoomTemp = rt;
                }
            }
        }
        data.PlantTickMinOutdoorRoomTemp = minOutRoomTemp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PreparePlantTickForMap(MapSpatialCache.MapData data, Map map, int ticksGame)
    {
        data.PlantTickPreparedTick = ticksGame;

        PlanetTile mapTile = map.Tile;
        if (!data.HasCachedLocalTicksOffset || data.CachedLocalTicksTile != mapTile)
        {
            float lon = mapTile.Valid && Find.WorldGrid != null ? Find.WorldGrid.LongLatOf(mapTile).x : 0f;
            data.CachedLocalTicksOffset = GenDate.LocalTicksOffsetFromLongitude(lon);
            data.CachedLocalTicksTile = mapTile;
            data.HasCachedLocalTicksOffset = true;
        }
        int dayTick = (int)GenMath.PositiveMod(GenTicks.TicksAbs + data.CachedLocalTicksOffset, 60000L);
        float dayPct = dayTick / 60000f;
        data.PlantTickResting = dayPct < 0.25f || dayPct > 0.8f;
        data.PlantTickSkyGlow = map.skyManager.CurSkyGlow;
        RefreshMinOutdoorRoomTemp(data, map);
        data.PlantTickHasPollution = ModsConfig.BiotechActive && map.pollutionGrid != null && map.pollutionGrid.TotalPollution > 0;
        data.PlantTickHasVacuum = ModsConfig.OdysseyActive && map.Biome?.inVacuum == true;

        GameConditionManager gcm = map.gameConditionManager;
        if (gcm != null && (gcm.ActiveConditions.Count > 0 || (Find.World?.gameConditionManager?.ActiveConditions.Count > 0)))
        {
            GameCondition nh = ModsConfig.BiotechActive ? gcm.GetActiveCondition(GameConditionDefOf.NoxiousHaze) : null;
            data.PlantTickHasNoxiousHaze = nh != null && !nh.HiddenByOtherCondition(map);
            data.PlantTickHasDrought = ModsConfig.OdysseyActive && gcm.ConditionIsActive(GameConditionDefOf.Drought);
        }
        else
        {
            data.PlantTickHasNoxiousHaze = false;
            data.PlantTickHasDrought = false;
        }

        data.PlantTickHasAnyBlight = ThingDefOf.Blight != null && map.listerThings.ThingsOfDef(ThingDefOf.Blight).Count > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCurrentlyCultivatedFast(PlantProperties pp, Map map, IntVec3 c, int cIdx)
    {
        if (!pp.Sowable) return false;
        if (map.zoneManager.ZoneAt(c) is Zone_Growing) return true;
        Building ed = map.edificeGrid[cIdx];
        return ed != null && ed.def.building != null && ed.def.building.SupportsPlants;
    }

    public static bool PlantTickLongPrefix(Plant __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extPlantTickLong) return true;
        if (__instance == null || __instance.GetType() != typeof(Plant) || !__instance.Spawned) return true;

        Map map = __instance.Map;
        if (map == null) return true;

        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
        if (data == null) return true;

        bool rebuiltRooms = false;
        if (map.regionAndRoomUpdater.AnythingToRebuild)
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            rebuiltRooms = true;
        }

        int ticksGame = Find.TickManager.TicksGame;
        if (data.PlantTickPreparedTick != ticksGame)
        {
            PreparePlantTickForMap(data, map, ticksGame);
        }
        else if (rebuiltRooms)
        {
            RefreshMinOutdoorRoomTemp(data, map);
        }

        ThingDef def = __instance.def;
        PlantProperties pp = def.plant;
        IntVec3 c = __instance.Position;
        int cIdx = map.cellIndices.CellToIndex(c);
        RegionGrid regionGrid = map.regionGrid;

        bool hasPollution = data.PlantTickHasPollution;
        bool polluted = hasPollution && map.pollutionGrid.IsPolluted(c);
        float minOutdoorRoomTemp = data.PlantTickMinOutdoorRoomTemp;

        Room room = null;
        bool roomFetched = false;

        // 1. CheckMakeLeafless (exact vanilla logic, skipping room/temp/RNG when all outdoor rooms are >= minGrowthTemperature - 10f!)
        if (pp.RequiresNoPollution && polluted)
        {
            __instance.MakeLeafless(Plant.LeaflessCause.Pollution);
        }
        else if (pp.RequiresPollution && !polluted)
        {
            __instance.MakeLeafless(Plant.LeaflessCause.NoPollution);
        }
        else if (minOutdoorRoomTemp < pp.minGrowthTemperature - 10f)
        {
            room = regionGrid.GetValidRegionAt_NoRebuild(c)?.Room;
            roomFetched = true;
            if (room != null && room.UsesOutdoorTemperature)
            {
                float thresh = pp.minGrowthTemperature + Rand.RangeSeeded(-18f, -10f, __instance.thingIDNumber ^ 0x31F3A5C1);
                if (room.Temperature < thresh)
                {
                    __instance.MakeLeafless(Plant.LeaflessCause.Cold);
                }
            }
        }

        if (__instance.Destroyed)
        {
            return false;
        }

        // 2. base.TickLong() (ThingWithComps.TickLong)
        List<ThingComp> comps = FieldAccess.ThingWithCompsList(__instance);
        if (comps != null)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                comps[i].CompTickLong();
            }
            if (__instance.Destroyed || !__instance.Spawned)
            {
                return false;
            }
        }

        // 3. Single lookup for roof & glow (reused for GrowthRateFactor_Light AND HasEnoughLightToGrow!)
        bool roofed = map.roofGrid.Roofed(cIdx);
        float glow = (!roofed && data.PlantTickSkyGlow >= 1f)
            ? data.PlantTickSkyGlow
            : map.glowGrid.GroundGlowAt(c);
        float lightFactor = PlantUtility.GrowthRateFactorFor_Light(def, glow);

        // 4. Growth update (completely skipped when mature, sowing, resting/night, or zero light!)
        ref float growthInt = ref FieldAccess.PlantGrowthInt(__instance);
        bool hasVacuum = data.PlantTickHasVacuum;
        float vac = -1f;

        if (!data.PlantTickResting && growthInt >= 0.0001f && growthInt <= 0.999f && lightFactor > 0f)
        {
            if (!roomFetched)
            {
                room = regionGrid.GetValidRegionAt_NoRebuild(c)?.Room;
                roomFetched = true;
            }

            bool hasRoomOrAdj;
            bool gotTemp;
            float cellTemp;
            if (room != null)
            {
                hasRoomOrAdj = true;
                gotTemp = true;
                cellTemp = room.Temperature;
            }
            else
            {
                hasRoomOrAdj = c.GetRoomOrAdjacent(map, RegionType.Set_All) != null;
                gotTemp = GenTemperature.TryGetTemperatureForCell(c, map, out float tRes);
                cellTemp = gotTemp ? tRes : 21f;
            }

            if (hasRoomOrAdj && cellTemp > pp.minGrowthTemperature && cellTemp < pp.maxGrowthTemperature)
            {
                bool blockedByVac = false;
                if (hasVacuum && !pp.vacuumResistant)
                {
                    vac = c.GetVacuum(map);
                    if (vac >= 0.5f) blockedByVac = true;
                }

                if (!blockedByVac)
                {
                    bool blighted = data.PlantTickHasAnyBlight && pp.Blightable && c.GetFirstBlight(map) != null;
                    if (!blighted)
                    {
                        float fertFactor = 1f;
                        if (!pp.completelyIgnoreFertility)
                        {
                            Building ed = map.edificeGrid[cIdx];
                            float fert;
                            if (ed != null && ed.def.AffectsFertility)
                            {
                                fert = ed.def.fertility;
                            }
                            else
                            {
                                fert = map.terrainGrid.TerrainAt(cIdx).fertility;
                                if (polluted && fert > 0.5f) fert = 0.5f;
                            }
                            fertFactor = fert * pp.fertilitySensitivity + (1f - pp.fertilitySensitivity);
                        }

                        float tempFactor = gotTemp ? PlantUtility.GrowthRateFactorFor_Temperature(def, cellTemp) : 1f;

                        float hazeFactor = 1f;
                        if (data.PlantTickHasNoxiousHaze)
                        {
                            if (!roofed || (room != null && room.PsychologicallyOutdoors))
                            {
                                hazeFactor = 0.5f;
                            }
                        }

                        float droughtFactor = 1f;
                        if (data.PlantTickHasDrought && !pp.cavePlant)
                        {
                            bool supportedByEdifice = false;
                            if (pp.Sowable)
                            {
                                Building ed = map.edificeGrid[cIdx];
                                if (ed != null && ed.def.building != null && ed.def.building.SupportsPlants)
                                {
                                    supportedByEdifice = true;
                                }
                            }
                            if (!supportedByEdifice)
                            {
                                droughtFactor = 0.3f;
                            }
                        }

                        float growthRate = fertFactor * tempFactor * lightFactor * hazeFactor * droughtFactor;
                        if (growthRate != 0f)
                        {
                            float oldGrowth = growthInt;
                            growthInt += (1f / (60000f * pp.growDays) * growthRate) * 2000f;
                            if (growthInt > 1f) growthInt = 1f;
                            if ((growthInt > 0.999f || (int)(oldGrowth * 10f) != (int)(growthInt * 10f)) && IsCurrentlyCultivatedFast(pp, map, c, cIdx))
                            {
                                map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Things);
                            }
                        }
                    }
                }
            }
        }

        // 5. Unlit ticks & Age
        ref int unlitTicks = ref FieldAccess.PlantUnlitTicks(__instance);
        if (lightFactor <= 0.001f)
        {
            unlitTicks += 2000;
        }
        else
        {
            unlitTicks = 0;
        }

        ref int ageInt = ref FieldAccess.PlantAgeInt(__instance);
        ageInt += 2000;

        // 6. Dying check (single-pass inline CurrentDyingDamagePerTick!)
        float dyingDmg = 0f;
        if (pp.LimitedLifespan && ageInt > pp.LifespanTicks)
        {
            dyingDmg = 0.005f;
        }
        if (!pp.diesToLight && pp.dieIfNoSunlight && unlitTicks > 450000)
        {
            if (0.005f > dyingDmg) dyingDmg = 0.005f;
        }
        bool dyingLight = false;
        if (pp.diesToLight)
        {
            float glowNoCave = map.glowGrid.GroundGlowAt(c, ignoreCavePlants: true);
            if (glowNoCave > 0f)
            {
                dyingLight = true;
                float dmgL = FieldAccess.PlantDyingDmgLightRange(null).LerpThroughRange(glowNoCave);
                if (dmgL > dyingDmg) dyingDmg = dmgL;
            }
        }
        bool dyingVac = false;
        if (hasVacuum && !pp.vacuumResistant)
        {
            if (vac < 0f) vac = c.GetVacuum(map);
            if (vac >= 0.5f)
            {
                dyingVac = true;
                float dmgV = 1f * vac;
                if (dmgV > dyingDmg) dyingDmg = dmgV;
            }
        }
        if ((pp.RequiresNoPollution && polluted) || (pp.RequiresPollution && !polluted))
        {
            float dmgP = FieldAccess.PlantPollutionDmgRange(null).RandomInRangeSeeded(c.GetHashCode());
            if (dmgP > dyingDmg) dyingDmg = dmgP;
        }
        if (pp.WildTerrainTags.Count > 0)
        {
            List<string> tags = map.terrainGrid.TerrainAt(cIdx).tags;
            bool overlap = false;
            if (tags != null)
            {
                for (int t = 0; t < tags.Count; t++)
                {
                    if (pp.WildTerrainTags.Contains(tags[t]))
                    {
                        overlap = true;
                        break;
                    }
                }
            }
            if (!overlap && 0.005f > dyingDmg) dyingDmg = 0.005f;
        }

        if (dyingDmg > 0f)
        {
            bool isCrop = __instance.IsCrop;
            bool harvestableNow = __instance.HarvestableNow;
            int dmgInt = Mathf.CeilToInt(dyingDmg * 2000f);
            __instance.TakeDamage(new DamageInfo(DamageDefOf.Rotting, dmgInt));
            if (__instance.Destroyed && !pp.skipDeteriorationMessage)
            {
                if (isCrop && pp.Harvestable && MessagesRepeatAvoider.MessageShowAllowed("MessagePlantDiedOfRot-" + def.defName, 240f))
                {
                    string key = harvestableNow
                        ? ((!ModsConfig.BiotechActive || !polluted) ? "MessagePlantDiedOfRot_LeftUnharvested" : "MessagePlantDiedOfRot_PollutedTerrain")
                        : (dyingLight ? "MessagePlantDiedOfRot_ExposedToLight" : ((!dyingVac) ? "MessagePlantDiedOfRot" : "MessagePlantDiedOfRot_ExposedToVacuum"));
                    Messages.Message(key.Translate(__instance.GetCustomLabelNoCount(includeHp: false)), new TargetInfo(c, map), MessageTypeDefOf.NegativeEvent);
                }
                return false;
            }
        }

        FieldAccess.PlantCachedLabelMouseover(__instance) = null;

        if (pp.dropLeaves && MoteMaker.MakeStaticMote(Vector3.zero, map, ThingDefOf.Mote_Leaf) is MoteLeaf moteLeaf)
        {
            float sizeLerp = pp.visualSizeRange.LerpThroughRange(growthInt);
            float treeHeight = def.graphicData.drawSize.x * sizeLerp;
            Vector3 randOffset = Rand.InsideUnitCircleVec3 * FieldAccess.PlantLeafSpawnRadius(null);
            moteLeaf.Initialize(
                c.ToVector3Shifted() +
                Vector3.up * Rand.Range(FieldAccess.PlantLeafSpawnYMin(null), FieldAccess.PlantLeafSpawnYMax(null)) +
                randOffset +
                Vector3.forward * def.graphicData.shadowData.offset.z,
                Rand.Value * 2000.TicksToSeconds(),
                randOffset.z > 0f,
                treeHeight);
        }

        return false;
    }

    // =========================================================================
    // 4. FleckManager.FleckManagerTick (Zero-copy Span in-place struct tick)
    // =========================================================================

    public static bool FleckManagerTickPrefix(FleckManager __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extFleckTick || __instance == null) return true;

        Map map = __instance.parent;
        Dictionary<Type, FleckSystem> systems = FieldAccess.FleckMgrSystems(__instance);
        if (systems == null) return true;

        const float dt = 1f / 60f;
        foreach (FleckSystem sys in systems.Values)
        {
            if (sys == null) continue;
            Type st = sys.GetType();
            if (st == typeof(FleckSystemThrown))
            {
                List<FleckThrown> list = GetFleckThrownGametime((FleckSystemBase<FleckThrown>)sys);
                int curCount = list.Count;
                if (curCount == 0) continue;
                Span<FleckThrown> span = CollectionsMarshal.AsSpan(list);
                int writeEnd = curCount;
                for (int i = curCount - 1; i >= 0; i--)
                {
                    bool remove = span[i].TimeInterval(dt, map);
                    if (list.Count != curCount)
                    {
                        int appended = list.Count - curCount;
                        if (writeEnd < curCount && appended > 0)
                        {
                            span = CollectionsMarshal.AsSpan(list);
                            for (int a = 0; a < appended; a++)
                            {
                                span[writeEnd + a] = span[curCount + a];
                            }
                            list.RemoveRange(writeEnd + appended, curCount - writeEnd);
                        }
                        writeEnd += appended;
                        curCount = list.Count;
                        if (remove && i < list.Count)
                        {
                            list.RemoveAt(i);
                            writeEnd--;
                            curCount--;
                        }
                        span = CollectionsMarshal.AsSpan(list);
                        continue;
                    }
                    if (remove)
                    {
                        writeEnd--;
                        if (i != writeEnd) span[i] = span[writeEnd];
                    }
                }
                if (writeEnd < curCount) list.RemoveRange(writeEnd, curCount - writeEnd);
            }
            else if (st == typeof(FleckSystemStatic))
            {
                List<FleckStatic> list = GetFleckStaticGametime((FleckSystemBase<FleckStatic>)sys);
                int count = list.Count;
                if (count == 0) continue;
                Span<FleckStatic> span = CollectionsMarshal.AsSpan(list);
                int writeEnd = count;
                for (int i = count - 1; i >= 0; i--)
                {
                    if (span[i].TimeInterval(dt, map))
                    {
                        writeEnd--;
                        if (i != writeEnd) span[i] = span[writeEnd];
                    }
                }
                if (writeEnd < count) list.RemoveRange(writeEnd, count - writeEnd);
            }
            else if (st == typeof(FleckSystemSplash))
            {
                List<FleckSplash> list = GetFleckSplashGametime((FleckSystemBase<FleckSplash>)sys);
                int count = list.Count;
                if (count == 0) continue;
                Span<FleckSplash> span = CollectionsMarshal.AsSpan(list);
                int writeEnd = count;
                for (int i = count - 1; i >= 0; i--)
                {
                    if (span[i].TimeInterval(dt, map))
                    {
                        writeEnd--;
                        if (i != writeEnd) span[i] = span[writeEnd];
                    }
                }
                if (writeEnd < count) list.RemoveRange(writeEnd, count - writeEnd);
            }
            else
            {
                sys.Tick();
            }
        }

        return false;
    }

    // =========================================================================
    // 5. WildPlantSpawner.WildPlantSpawnerTickInternal (Single fertility/roof/biome lookup)
    // =========================================================================

    public static bool WildPlantSpawnerTickInternalPrefix(WildPlantSpawner __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extWildPlant || __instance == null)
            return true;

        Map map = FieldAccess.WildPlantSpawnerMap(__instance);
        if (map == null) return true;

        int area = map.Area;
        int num = Mathf.CeilToInt(area * 0.0001f);
        float currentPlantDensityFactor = __instance.CurrentPlantDensityFactor;
        FieldAccess.CallWildPlantCacheDesired(__instance);
        int checkDuration = 10000;
        float cachedChanceFromDensity = __instance.CachedChanceFromDensity;

        bool haveIgnoreFert = FieldAccess.CallWildPlantHaveIgnoreFert(__instance);
        SimpleCurve overrideCurve = __instance.OverrideDensityForFertilityCurve;
        bool hasRealOverrideCurve = overrideCurve != null && !(overrideCurve.PointsCount == 1 && overrideCurve.Points[0].y < 0f);

        ref int cycleIndex = ref FieldAccess.WildPlantSpawnerCycleIndex(__instance);
        ref float desiredPlants = ref FieldAccess.WildPlantDesiredPlants(__instance);
        ref float desiredPlantsTmp = ref FieldAccess.WildPlantDesiredPlantsTmp(__instance);
        ref int nonZeroFert = ref FieldAccess.WildPlantNonZeroFert(__instance);
        ref int nonZeroFertTmp = ref FieldAccess.WildPlantNonZeroFertTmp(__instance);

        List<IntVec3> allCells = map.cellsInRandomOrder.GetAll();
        CellIndices indices = map.cellIndices;
        EdificeGrid edificeGrid = map.edificeGrid;
        TerrainGrid terrainGrid = map.terrainGrid;
        RoofGrid roofGrid = map.roofGrid;
        PollutionGrid pollutionGrid = ModsConfig.BiotechActive ? map.pollutionGrid : null;
        bool hasPollution = pollutionGrid != null && pollutionGrid.TotalPollution > 0;

        for (int i = 0; i < num; i++)
        {
            if (cycleIndex >= area)
            {
                desiredPlants = desiredPlantsTmp;
                desiredPlantsTmp = 0f;
                nonZeroFert = nonZeroFertTmp;
                nonZeroFertTmp = 0;
                cycleIndex = 0;
            }

            IntVec3 cell = allCells[cycleIndex];
            int cIdx = indices.CellToIndex(cell);

            // Compute fertility ONCE (instead of 4x in vanilla!)
            float fert;
            TerrainDef terrain = null;
            Building ed = edificeGrid[cIdx];
            if (ed != null && ed.def.AffectsFertility)
            {
                fert = ed.def.fertility;
            }
            else
            {
                terrain = terrainGrid.TerrainAt(cIdx);
                fert = terrain.fertility;
                if (hasPollution && pollutionGrid.IsPolluted(cell) && fert > 0.5f)
                {
                    fert = 0.5f;
                }
            }

            // Compute roof & biome ONCE (instead of 2-3x in vanilla!)
            RoofDef roof = roofGrid.RoofAt(cIdx);
            bool goodCaveRoof = roof != null && roof.isNatural;
            BiomeDef biome = map.BiomeAt(cell);

            // Exact GetDesiredPlantsCountAt + GetBaseDesiredPlantsCountAt
            float effFert = (fert <= 0f && haveIgnoreFert) ? 1f : fert;
            float baseDesired = fert;
            if (goodCaveRoof) baseDesired *= 0.5f;
            if (haveIgnoreFert && baseDesired <= 0f)
            {
                terrain ??= terrainGrid.TerrainAt(cIdx);
                if (terrain.IsWater) baseDesired = 0.1f;
            }
            float densityMult = biome.plantDensity * currentPlantDensityFactor * effFert;
            desiredPlantsTmp += Mathf.Min(baseDesired * densityMult, 1f);

            if (fert > 0f)
            {
                nonZeroFertTmp++;
            }

            float mtb = goodCaveRoof ? 130f : biome.wildPlantRegrowDays;
            float overrideDensity = hasRealOverrideCurve ? overrideCurve.Evaluate(fert) : -1f;
            if (Rand.Chance(overrideDensity > 0f ? overrideDensity : cachedChanceFromDensity) &&
                Rand.MTBEventOccurs(mtb, 60000f, checkDuration) &&
                (roof == null || goodCaveRoof))
            {
                __instance.CheckSpawnWildPlantAt(cell, currentPlantDensityFactor, desiredPlants);
            }

            cycleIndex++;
        }

        return false;
    }

    // =========================================================================
    // 6. WildAnimalSpawner.WildAnimalSpawnerTick (Compute DesiredAnimalDensity ONCE)
    // =========================================================================

    public static bool WildAnimalSpawnerTickPrefix(WildAnimalSpawner __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extWildAnimal || __instance == null) return true;
        if (Find.TickManager.TicksGame % 1213 != 0) return false;

        Map map = FieldAccess.WildAnimalSpawnerMap(__instance);
        if (map == null) return true;

        float desiredDensity = FieldAccess.CallWildAnimalDesiredDensity(__instance);
        float desiredWeight = desiredDensity == 0f ? 0f : map.Area / (10000f / desiredDensity);
        if (FieldAccess.CallWildAnimalCurrentWeight(__instance) < desiredWeight &&
            Rand.Chance(0.026955556f * desiredDensity) &&
            RCellFinder.TryFindRandomPawnEntryCell(
                out IntVec3 result,
                map,
                CellFinder.EdgeRoadChance_Animal,
                allowFogged: true,
                (IntVec3 cell) => map.reachability.CanReachMapEdge(cell, TraverseParms.For(TraverseMode.NoPassClosedDoors).WithFenceblocked(forceFenceblocked: true))))
        {
            __instance.SpawnRandomWildAnimalAt(result, canFlyIn: true);
        }

        return false;
    }

    // =========================================================================
    // 7. RitualObligationTrigger_Date.Tick & Ideo.IdeoTick
    // =========================================================================

    public static bool RitualDateTickPrefix(RitualObligationTrigger_Date __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extRitualDateTick || __instance == null) return true;
        if (__instance.ritual == null || __instance.ritual.isAnytime) return false;

        // Exact mathematical equivalence:
        // CurrentTickRelative() = (int)(TicksAbs % 3600000 + localOffset)
        // OccursOnTick()        = triggerDaysSinceStartOfYear * 60000 + (int)localOffset
        // Since |localOffset| <= 30000, the localOffset cancels identically, so equality holds
        // iff TicksAbs % 3600000 == triggerDaysSinceStartOfYear * 60000 (1 tick per 3,600,000!).
        if (GenTicks.TicksAbs % 3600000 != __instance.triggerDaysSinceStartOfYear * 60000)
        {
            return false;
        }
        return true;
    }

    public static void InvalidateIdeoTickCache(Ideo __instance)
    {
        if (__instance == null) return;
        int id = __instance.id;
        if ((uint)id < (uint)_ideoPlans.Length)
        {
            _ideoPlans[id] = null;
        }
    }

    public static void InvalidateIdeoTickCacheCopyTo(Ideo __instance, Ideo ideo)
    {
        InvalidateIdeoTickCache(__instance);
        InvalidateIdeoTickCache(ideo);
    }

    private static bool PreceptTypeOverridesTick(Type t)
    {
        return PreceptOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(Precept.Tick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return m != null && m.DeclaringType != typeof(Precept);
        });
    }

    private static bool RitualTriggerTypeOverridesTick(Type t)
    {
        return RitualTriggerOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(RitualObligationTrigger.Tick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return m != null && m.DeclaringType != typeof(RitualObligationTrigger);
        });
    }

    private static IdeoTickPlan BuildIdeoTickPlan(Ideo ideo, List<Precept> precepts)
    {
        List<Precept_RoleSingle> singles = null;
        List<Precept_RoleMulti> multis = null;
        List<Precept_Ritual> dateOnlyRituals = null;
        List<int> dateOnlyTrigCounts = null;
        List<Precept> alwaysTick = null;

        for (int i = 0; i < precepts.Count; i++)
        {
            Precept p = precepts[i];
            if (p == null) continue;
            Type pt = p.GetType();
            if (!PreceptTypeOverridesTick(pt)) continue;

            if (pt == typeof(Precept_RoleSingle))
            {
                (singles ??= new List<Precept_RoleSingle>(4)).Add((Precept_RoleSingle)p);
            }
            else if (pt == typeof(Precept_RoleMulti))
            {
                (multis ??= new List<Precept_RoleMulti>(4)).Add((Precept_RoleMulti)p);
            }
            else if (pt == typeof(Precept_Ritual))
            {
                Precept_Ritual pr = (Precept_Ritual)p;
                bool hasCustomTickingTrig = false;
                List<RitualObligationTrigger> trigs = pr.obligationTriggers;
                if (trigs != null)
                {
                    for (int t = 0; t < trigs.Count; t++)
                    {
                        RitualObligationTrigger trig = trigs[t];
                        if (trig == null) continue;
                        Type tt = trig.GetType();
                        if (tt != typeof(RitualObligationTrigger_Date) && RitualTriggerTypeOverridesTick(tt))
                        {
                            hasCustomTickingTrig = true;
                            break;
                        }
                    }
                }
                if (hasCustomTickingTrig)
                {
                    (alwaysTick ??= new List<Precept>(2)).Add(pr);
                }
                else
                {
                    (dateOnlyRituals ??= new List<Precept_Ritual>(16)).Add(pr);
                    (dateOnlyTrigCounts ??= new List<int>(16)).Add(trigs?.Count ?? 0);
                }
            }
            else
            {
                (alwaysTick ??= new List<Precept>(2)).Add(p);
            }
        }

        return new IdeoTickPlan
        {
            Owner = ideo,
            SourceCount = precepts.Count,
            SingleRoles = singles != null ? singles.ToArray() : Array.Empty<Precept_RoleSingle>(),
            MultiRoles = multis != null ? multis.ToArray() : Array.Empty<Precept_RoleMulti>(),
            DateOnlyRituals = dateOnlyRituals != null ? dateOnlyRituals.ToArray() : Array.Empty<Precept_Ritual>(),
            DateOnlyRitualTriggerCounts = dateOnlyTrigCounts != null ? dateOnlyTrigCounts.ToArray() : Array.Empty<int>(),
            AlwaysTickPrecepts = alwaysTick != null ? alwaysTick.ToArray() : Array.Empty<Precept>()
        };
    }

    public static bool IdeoTickPrefix(Ideo __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extIdeoTick || __instance == null) return true;

        List<Precept> precepts = FieldAccess.IdeoPrecepts(__instance);
        if (precepts != null && precepts.Count > 0)
        {
            int id = __instance.id;
            if (id < 0) return true;
            if (id >= _ideoPlans.Length)
            {
                Array.Resize(ref _ideoPlans, Math.Max(id + 16, _ideoPlans.Length * 2));
            }

            IdeoTickPlan plan = _ideoPlans[id];
            if (plan == null || plan.Owner != __instance || plan.SourceCount != precepts.Count)
            {
                plan = BuildIdeoTickPlan(__instance, precepts);
                _ideoPlans[id] = plan;
            }

            bool allowRoleFast = !_extPreceptRoleFast;
            Precept_RoleSingle[] singles = plan.SingleRoles;
            Precept_RoleMulti[] multis = plan.MultiRoles;
            if (singles.Length > 0)
            {
                int believers = allowRoleFast ? __instance.ColonistBelieverCountCached : 0;
                for (int i = 0; i < singles.Length; i++)
                {
                    Precept_RoleSingle rs = singles[i];
                    if (allowRoleFast && rs.ChosenPawnValue == null)
                    {
                        bool active = FieldAccess.PreceptRoleActive(rs);
                        PreceptDef pd = rs.def;
                        bool wouldDeactivate = active && pd.deactivationBelieverCount >= 0 && believers <= pd.deactivationBelieverCount && !pd.leaderRole;
                        bool wouldActivate = !active && pd.activationBelieverCount >= 0 && (believers >= pd.activationBelieverCount || pd.leaderRole);
                        if (!wouldDeactivate && !wouldActivate) continue;
                    }
                    rs.Tick();
                }
            }
            for (int i = 0; i < multis.Length; i++)
            {
                Precept_RoleMulti rm = multis[i];
                if (allowRoleFast && rm.chosenPawns.Count == 0) continue;
                rm.Tick();
            }

            Precept_Ritual[] rituals = plan.DateOnlyRituals;
            if (rituals.Length > 0)
            {
                bool allowRitualFast = !_extPreceptRitualFast;
                int ticksAbs = GenTicks.TicksAbs;
                bool isDayStartTick = !allowRitualFast || (ticksAbs % 60000 == 0);
                bool verifyTriggers = (ticksAbs & 255) == 0;
                int[] trigCounts = verifyTriggers ? plan.DateOnlyRitualTriggerCounts : null;
                for (int i = 0; i < rituals.Length; i++)
                {
                    Precept_Ritual pr = rituals[i];
                    if (verifyTriggers && (pr.obligationTriggers?.Count ?? 0) != trigCounts[i])
                    {
                        _ideoPlans[id] = null;
                        pr.Tick();
                        continue;
                    }
                    if (allowRitualFast && !isDayStartTick)
                    {
                        List<RitualObligation> obls = pr.activeObligations;
                        if (obls == null || obls.Count == 0) continue;
                    }
                    pr.Tick();
                }
            }

            Precept[] others = plan.AlwaysTickPrecepts;
            for (int i = 0; i < others.Length; i++)
            {
                others[i].Tick();
            }
        }

        if (FieldAccess.IdeoColonistBelieverCountCached(__instance) == -1)
        {
            __instance.RecacheColonistBelieverCount();
        }
        return false;
    }

    // =========================================================================
    // 8. WorldObjectsHolder.WorldObjectsHolderTick (O(1) inert mapless MapParent / Settlement skip)
    // =========================================================================

    private static bool MapParentTypeIsInertWithoutMap(Type woType)
    {
        return MapParentTypeInertWithoutMapCache.GetOrAdd(woType, static t =>
        {
            if (!typeof(MapParent).IsAssignableFrom(t)) return false;
            MethodInfo mTick = t.GetMethod("Tick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (mTick != null && mTick.DeclaringType != typeof(WorldObject)) return false;
            MethodInfo mInterval = t.GetMethod("TickInterval", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            if (mInterval != null &&
                mInterval.DeclaringType != typeof(WorldObject) &&
                mInterval.DeclaringType != typeof(MapParent) &&
                mInterval.DeclaringType != typeof(Settlement))
            {
                return false;
            }
            MethodInfo mGetChild = t.GetMethod(nameof(IThingHolder.GetChildHolders), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(List<IThingHolder>) }, null);
            if (mGetChild != null &&
                mGetChild.DeclaringType != typeof(MapParent) &&
                mGetChild.DeclaringType != typeof(Settlement))
            {
                return false;
            }
            MethodInfo mGetDirect = t.GetMethod(nameof(IThingHolder.GetDirectlyHeldThings), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (mGetDirect != null && mGetDirect.DeclaringType != typeof(MapParent))
            {
                return false;
            }
            return true;
        });
    }

    // Returns: 0 = non-inert / unknown, 1 = always inert without map, 2 = FormCaravanComp (check !anyActiveThreatLastTick),
    //          3 = TimedDetectionRaids (check !DetectionCountdownStarted && !NextRaidCountdownActiveAndVisible so ResetCountdown() runs once mapless!)
    private static byte GetInertWorldCompKind(Type compType)
    {
        return InertWorldCompKindCache.GetOrAdd(compType, static t =>
        {
            if (t == typeof(AbandonComp) ||
                t == typeof(TradeRequestComp) ||
                t == typeof(EnterCooldownComp))
            {
                return 1;
            }
            if (t == typeof(FormCaravanComp)) return 2;
            if (t == typeof(TimedDetectionRaids)) return 3;

            MethodInfo mTick = t.GetMethod("CompTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            MethodInfo mInterval = t.GetMethod("CompTickInterval", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            bool hasTick = mTick != null && mTick.DeclaringType != typeof(WorldObjectComp);
            bool hasInterval = mInterval != null && mInterval.DeclaringType != typeof(WorldObjectComp);
            return (!hasTick && !hasInterval) ? (byte)1 : (byte)0;
        });
    }

    private static WoDefInertInfo GetWoDefInertInfo(WorldObjectDef def)
    {
        int idx = def.index;
        WoDefInertInfo[] arr = _woDefInertCache;
        if (arr == null || idx >= arr.Length)
        {
            int newLen = Math.Max(idx + 32, Math.Max(DefDatabase<WorldObjectDef>.DefCount + 8, arr?.Length * 2 ?? 64));
            WoDefInertInfo[] next = new WoDefInertInfo[newLen];
            if (arr != null) Array.Copy(arr, next, arr.Length);
            arr = _woDefInertCache = next;
        }
        WoDefInertInfo info = arr[idx];
        if (info.Kind != 0) return info;

        info.Kind = 1; // default: non-inert
        info.FormCaravanCompIdx = -1;
        info.TimedDetectionIdx = -1;
        if (def.worldObjectClass != null && MapParentTypeIsInertWithoutMap(def.worldObjectClass))
        {
            List<WorldObjectCompProperties> defComps = def.comps;
            int compCount = defComps?.Count ?? 0;
            bool allInert = compCount <= 255;
            sbyte fcIdx = -1;
            sbyte tdrIdx = -1;
            Type[] expectedTypes = compCount > 0 ? new Type[compCount] : Array.Empty<Type>();
            for (int i = 0; i < compCount && allInert; i++)
            {
                Type cc = defComps[i]?.compClass;
                if (cc == null) { allInert = false; break; }
                byte ck = GetInertWorldCompKind(cc);
                if (ck == 0) { allInert = false; break; }
                expectedTypes[i] = cc;
                if (ck == 2)
                {
                    if (fcIdx >= 0 || i > 127) { allInert = false; break; }
                    fcIdx = (sbyte)i;
                }
                else if (ck == 3)
                {
                    if (tdrIdx >= 0 || i > 127) { allInert = false; break; }
                    tdrIdx = (sbyte)i;
                }
            }
            if (allInert)
            {
                info.Kind = (fcIdx >= 0 || tdrIdx >= 0) ? (byte)3 : (byte)2;
                info.ExpectedCompCount = (byte)compCount;
                info.FormCaravanCompIdx = fcIdx;
                info.TimedDetectionIdx = tdrIdx;
                info.ExpectedCompTypes = expectedTypes;
            }
        }
        arr[idx] = info;
        return info;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsInertMaplessWorldObject(WorldObject wo)
    {
        if (wo == null || wo.def == null) return false;
        WoDefInertInfo info = GetWoDefInertInfo(wo.def);
        if (info.Kind <= 1) return false;
        if (wo.GetType() != wo.def.worldObjectClass) return false;

        MapParent mp = wo as MapParent;
        if (mp == null || mp.HasMap) return false;
        if (mp is Settlement s && s.trader != null)
        {
            if (s.trader.GetType() != typeof(Settlement_TraderTracker) || FieldAccess.SettlementTraderStock(s.trader) != null)
            {
                return false;
            }
        }

        List<WorldObjectComp> comps = FieldAccess.WorldObjectComps(mp);
        int count = comps?.Count ?? 0;
        if (count != info.ExpectedCompCount) return false;
        // InitializeComps() only calls comps.Add() count times -> _version == count iff never mutated since creation!
        if (count > 0 && GetWorldObjCompListVersion(comps) != count)
        {
            Type[] expectedTypes = info.ExpectedCompTypes;
            for (int i = 0; i < count; i++)
            {
                WorldObjectComp c = comps[i];
                if (c == null || c.GetType() != expectedTypes[i]) return false;
            }
        }

        if (info.Kind == 3)
        {
            if (info.FormCaravanCompIdx >= 0 &&
                (comps[info.FormCaravanCompIdx] is not FormCaravanComp fcc || FieldAccess.FormCaravanAnyThreatLast(fcc)))
            {
                return false;
            }
            // HIGH-2: Never skip mapless TimedDetectionRaids while countdown is active so ResetCountdown() runs once!
            if (info.TimedDetectionIdx >= 0 &&
                (comps[info.TimedDetectionIdx] is not TimedDetectionRaids tdr || tdr.DetectionCountdownStarted || tdr.NextRaidCountdownActiveAndVisible))
            {
                return false;
            }
        }
        return true;
    }

    public static bool WorldObjectsHolderTickPrefix(WorldObjectsHolder __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extWorldObjectsTick || __instance == null) return true;

        List<WorldObject> worldObjects = FieldAccess.WorldObjectsList(__instance);
        List<WorldObject> tmp = FieldAccess.WorldObjectsTmpList(null);
        tmp.Clear();
        tmp.AddRange(worldObjects);

        for (int i = 0; i < tmp.Count; i++)
        {
            WorldObject wo = tmp[i];
            if (IsInertMaplessWorldObject(wo)) continue;
            wo.DoTick();
        }
        return false;
    }

    // =========================================================================
    // 9. WorldPathGrid.WorldPathGridTick (O(1) day-change guard with layer/preview invalidation)
    // =========================================================================

    public static void InvalidateWorldPathGridGuard()
    {
        _lastPathGridDayIndex = int.MinValue;
    }

    public static bool WorldPathGridTickPrefix(WorldPathGrid __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extWorldPathGridTick || __instance == null) return true;
        WorldGrid wg = Find.WorldGrid;
        if (wg == null) return true;

        Game game = Current.Game;
        int dayIndex = GenTicks.TicksAbs / 60000;
        int layerCount = wg.PlanetLayers.Count;
        if (game == _lastPathGridGame && __instance == _lastPathGridInstance && dayIndex == _lastPathGridDayIndex && layerCount == _lastPathGridLayerCount)
        {
            return false;
        }
        _lastPathGridGame = game;
        _lastPathGridInstance = __instance;
        _lastPathGridDayIndex = dayIndex;
        _lastPathGridLayerCount = layerCount;
        return true;
    }

    // =========================================================================
    // 10. WorldPawnGC.AccumulatePawnGCData (O(P + M) critical pawn pre-index)
    // =========================================================================

    public static bool AccumulatePawnGCDataPrefix(WorldPawnGC __instance, Dictionary<Pawn, string> keptPawns, ref IEnumerable __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extWorldPawnGC || __instance == null || keptPawns == null) return true;
        if (FieldAccess.WorldPawnGCLogDotgraph(__instance) != null) return true;

        __result = FastAccumulatePawnGCData(__instance, keptPawns);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyColonistBondFast(Pawn pet)
    {
        List<DirectPawnRelation> rels = pet.relations?.DirectRelations;
        if (rels == null) return false;
        PawnRelationDef bondDef = PawnRelationDefOf.Bond;
        for (int i = 0; i < rels.Count; i++)
        {
            DirectPawnRelation r = rels[i];
            if (r.def == bondDef && r.otherPawn != null && r.otherPawn.IsColonist)
            {
                return true;
            }
        }
        return false;
    }

    private static IEnumerable FastAccumulatePawnGCData(WorldPawnGC gc, Dictionary<Pawn, string> keptPawns)
    {
        DiagWorldPawnGCFastPassCount++;
        ClearGcScratch();

        try
        {
            WorldPawns wp = Find.WorldPawns;
            bool playing = Current.ProgramState == ProgramState.Playing;

            // Pre-index O(F + Log + Battles + Tales) ONCE per GC pass instead of O(P * (F + Log + Battles + Tales))!
            List<Faction> allFactions = Find.FactionManager?.AllFactionsListForReading;
            if (allFactions != null)
            {
                for (int i = 0; i < allFactions.Count; i++)
                {
                    Faction f = allFactions[i];
                    if (f == null) continue;
                    if (f.leader != null) GcFactionLeaders.Add(f.leader);
                    List<Pawn> kidnapped = f.kidnapped?.KidnappedPawnsListForReading;
                    if (kidnapped != null)
                    {
                        for (int k = 0; k < kidnapped.Count; k++)
                        {
                            if (kidnapped[k] != null) GcKidnappedPawns.Add(kidnapped[k]);
                        }
                    }
                }
            }

            if (playing)
            {
                List<LogEntry> playEntries = Find.PlayLog?.AllEntries;
                if (playEntries != null)
                {
                    for (int i = 0; i < playEntries.Count; i++)
                    {
                        LogEntry entry = playEntries[i];
                        if (entry == null) continue;
                        Type et = entry.GetType();
                        if (et == typeof(PlayLogEntry_Interaction) ||
                            et == typeof(PlayLogEntry_InteractionSinglePawn) ||
                            et == typeof(PlayLogEntry_InteractionWithMany))
                        {
                            IEnumerable<Thing> concerns = entry.GetConcerns();
                            if (concerns != null)
                            {
                                foreach (Thing th in concerns)
                                {
                                    if (th is Pawn p) GcPlayLogPawns.Add(p);
                                }
                            }
                        }
                        else
                        {
                            // Modded LogEntry subclass: fall back to virtual entry.Concerns(pawn) for 100% parity!
                            GcUnknownPlayLogEntries.Add(entry);
                        }
                    }
                }

                List<Battle> battles = Find.BattleLog?.Battles;
                if (battles != null)
                {
                    for (int i = 0; i < battles.Count; i++)
                    {
                        Battle b = battles[i];
                        if (b == null) continue;
                        HashSet<Pawn> bConcerns = FieldAccess.BattleConcerns(b);
                        if (bConcerns != null)
                        {
                            foreach (Pawn bp in bConcerns)
                            {
                                if (bp != null) GcBattleLogPawns.Add(bp);
                            }
                        }
                    }
                }

                List<Tale> tales = Find.TaleManager?.AllTalesListForReading;
                if (tales != null)
                {
                    for (int i = 0; i < tales.Count; i++)
                    {
                        Tale tale = tales[i];
                        if (tale == null || tale.Unused) continue;
                        Type tt = tale.GetType();
                        if (tt == typeof(Tale_SinglePawn) || tt == typeof(Tale_SinglePawnAndDef))
                        {
                            Pawn tp = FieldAccess.TaleSinglePawnData((Tale_SinglePawn)tale)?.pawn;
                            if (tp != null) GcActiveTalePawns.Add(tp);
                        }
                        else if (tt == typeof(Tale_DoublePawn) || tt == typeof(Tale_DoublePawnAndDef) || tt == typeof(Tale_DoublePawnKilledBy))
                        {
                            Tale_DoublePawn dp = (Tale_DoublePawn)tale;
                            Pawn tp1 = FieldAccess.TaleDoubleFirstPawnData(dp)?.pawn;
                            if (tp1 != null) GcActiveTalePawns.Add(tp1);
                            Pawn tp2 = FieldAccess.TaleDoubleSecondPawnData(dp)?.pawn;
                            if (tp2 != null) GcActiveTalePawns.Add(tp2);
                        }
                        else
                        {
                            // Tale_SinglePawnAndThing, Tale_SinglePawnAndTrader, Tale_DoublePawnAndTrader, and any modded Tale subclass!
                            GcUnknownActiveTales.Add(tale);
                        }
                    }
                }
            }

            HashSet<Pawn> forceKept = wp.ForcefullyKeptPawns;
            bool questGenWorking = QuestGen.Working;
            bool useFlatQuestParts = !_extQuestPartReserves;
            if (useFlatQuestParts)
            {
                List<Quest> activeQuests = Find.QuestManager?.ActiveQuestsListForReading;
                if (activeQuests != null)
                {
                    for (int i = 0; i < activeQuests.Count; i++)
                    {
                        CollectReservingQuestParts(activeQuests[i]);
                    }
                }
                if (QuestGen.quest != null)
                {
                    CollectReservingQuestParts(QuestGen.quest);
                }
            }
            bool checkQuests = useFlatQuestParts
                ? (GcReservingQuestParts.Count > 0 || questGenWorking)
                : ((Find.QuestManager?.ActiveQuestsListForReading?.Count ?? 0) > 0 || questGenWorking || QuestGen.quest != null);
            bool hasUnknownTales = GcUnknownActiveTales.Count > 0;
            bool hasUnknownPlayLog = GcUnknownPlayLogEntries.Count > 0;

            List<Pawn> allPawns = wp.AllPawnsAliveOrDead;
            for (int i = 0; i < allPawns.Count; i++)
            {
                Pawn pawn = allPawns[i];
                if (pawn == null || pawn.Discarded) continue;

                string reason = GetCriticalPawnReasonFast(
                    pawn, wp, forceKept, playing, checkQuests, useFlatQuestParts, questGenWorking, hasUnknownTales, hasUnknownPlayLog);
                if (!reason.NullOrEmpty())
                {
                    keptPawns[pawn] = reason;
                }
            }

            // Exact vanilla RandomlyKept selection (up to 10 alive humanlikes with exact seed ^ 0x3A73ECFD)
            int randomlyKept = 0;
            List<Pawn> alivePawns = wp.AllPawnsAlive;
            for (int i = 0; i < alivePawns.Count && randomlyKept < 10; i++)
            {
                Pawn p = alivePawns[i];
                if (p != null && p.RaceProps.Humanlike && !keptPawns.ContainsKey(p) && Rand.ChanceSeeded(0.25f, p.thingIDNumber ^ 0x3A73ECFD))
                {
                    keptPawns[p] = "RandomlyKept";
                    randomlyKept++;
                }
            }
        }
        finally
        {
            ClearGcScratch();
        }

        Pawn[] criticalPawns = new Pawn[keptPawns.Count];
        keptPawns.Keys.CopyTo(criticalPawns, 0);

        for (int i = 0; i < criticalPawns.Length; i++)
        {
            gc.AddAllRelationships(criticalPawns[i], keptPawns);
            yield return null;
        }
        for (int i = 0; i < criticalPawns.Length; i++)
        {
            gc.AddAllMemories(criticalPawns[i], keptPawns);
            yield return null;
        }
    }

    private static void CollectReservingQuestParts(Quest quest)
    {
        if (quest == null || quest.Historical) return;
        List<QuestPart> parts = FieldAccess.QuestParts(quest);
        if (parts == null) return;
        for (int i = 0; i < parts.Count; i++)
        {
            QuestPart part = parts[i];
            if (part == null) continue;
            bool overrides = QuestPartOverridesReservesPawnCache.GetOrAdd(part.GetType(), static t =>
            {
                MethodInfo m = t.GetMethod(nameof(QuestPart.QuestPartReserves), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Pawn) }, null);
                return m != null && m.DeclaringType != typeof(QuestPart);
            });
            if (overrides)
            {
                GcReservingQuestParts.Add(part);
            }
        }
    }

    private static string GetCriticalPawnReasonFast(
        Pawn pawn,
        WorldPawns wp,
        HashSet<Pawn> forceKept,
        bool playing,
        bool checkQuests,
        bool useFlatQuestParts,
        bool questGenWorking,
        bool hasUnknownTales,
        bool hasUnknownPlayLog)
    {
        if (pawn.RaceProps.Humanlike && PawnUtility.EverBeenColonistOrTameAnimal(pawn))
            return "Colonist";
        if (pawn.RaceProps.Animal && HasAnyColonistBondFast(pawn))
            return "BondedAnimal";
        if (PawnGenerator.IsBeingGenerated(pawn))
            return "Generating";
        if (GcFactionLeaders.Contains(pawn))
            return "FactionLeader";
        if (GcKidnappedPawns.Contains(pawn))
            return "Kidnapped";
        if (pawn.IsCaravanMember())
            return "CaravanMember";
        if (PawnUtility.IsTravelingInTransportPodWorldObject(pawn))
            return "TransportPod";
        if (pawn.ParentHolder is Settlement_TraderTracker)
            return "ForSale";
        if (forceKept.Contains(pawn))
            return "ForceKept";
        if (pawn.SpawnedOrAnyParentSpawned)
            return "Spawned";
        if (!pawn.Corpse.DestroyedOrNull())
            return "CorpseExists";
        if (pawn.RaceProps.Humanlike && playing)
        {
            if (GcPlayLogPawns.Contains(pawn))
                return "InPlayLog";
            if (hasUnknownPlayLog)
            {
                for (int i = 0; i < GcUnknownPlayLogEntries.Count; i++)
                {
                    if (GcUnknownPlayLogEntries[i].Concerns(pawn)) return "InPlayLog";
                }
            }
            if (GcBattleLogPawns.Contains(pawn))
                return "InBattleLog";
        }
        if (playing)
        {
            if (GcActiveTalePawns.Contains(pawn))
                return "InActiveTale";
            if (hasUnknownTales)
            {
                for (int i = 0; i < GcUnknownActiveTales.Count; i++)
                {
                    if (GcUnknownActiveTales[i].Concerns(pawn)) return "InActiveTale";
                }
            }
        }
        if (checkQuests)
        {
            if (useFlatQuestParts)
            {
                for (int i = 0; i < GcReservingQuestParts.Count; i++)
                {
                    if (GcReservingQuestParts[i].QuestPartReserves(pawn))
                    {
                        return "ReservedByQuest";
                    }
                }
                if (questGenWorking && QuestGen.WasGeneratedForQuestBeingGenerated(pawn))
                {
                    return "ReservedByQuest";
                }
            }
            else if (QuestUtility.IsReservedByQuestOrQuestBeingGenerated(pawn))
            {
                return "ReservedByQuest";
            }
        }
        if (wp.PawnSourced(pawn))
            return "CompPawnSource";
        return null;
    }

    // =========================================================================
    // 11. QuestManager.QuestManagerTick (30-day historical gate, O(active ticking parts), zero-alloc SubquestGenerator)
    // =========================================================================

    private static bool DoesQuestPartOverrideTick(Type t)
    {
        return QuestPartOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(QuestPartActivable.QuestPartTick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return m != null && m.DeclaringType != typeof(QuestPartActivable);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyPlayerHomeMapFast()
    {
        if (Faction.OfPlayerSilentFail == null) return false;
        List<Map> maps = Current.Game?.Maps;
        if (maps == null) return false;
        for (int i = 0; i < maps.Count; i++)
        {
            if (maps[i].IsPlayerHome) return true;
        }
        if (ModsConfig.OdysseyActive)
        {
            for (int j = 0; j < maps.Count; j++)
            {
                if (GravshipUtility.PlayerHasGravEngine(maps[j])) return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CountSubquestsFast(QuestManager mgr, Quest parent, out int successfulCount, out int pendingCount)
    {
        successfulCount = 0;
        pendingCount = 0;
        List<Quest> all = mgr.questsInDisplayOrder;
        for (int i = 0; i < all.Count; i++)
        {
            Quest q = all[i];
            if (q != null && q.parent == parent)
            {
                QuestState st = q.State;
                if (st == QuestState.EndedSuccess) successfulCount++;
                else if (st == QuestState.Ongoing || st == QuestState.NotYetAccepted) pendingCount++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryFastTickSubquestGenerator(QuestPartActivable qpa, QuestManager mgr, int ticksGame)
    {
        if (_extSubquestGenFast) return false;
        Type pt = qpa.GetType();
        if (pt == typeof(QuestPart_SubquestGenerator_RelicHunt) || pt == typeof(QuestPart_SubquestGenerator_ArchonexusVictory))
        {
            QuestPart_SubquestGenerator sg = (QuestPart_SubquestGenerator)qpa;
            if (sg.subquestDefs.Count == 0) return true;
            CountSubquestsFast(mgr, sg.quest, out int succCount, out int pendCount);
            if (sg.maxSuccessfulSubquests > 0 && succCount >= sg.maxSuccessfulSubquests)
            {
                return false; // Let vanilla QuestPartTick call Complete()
            }
            if (!HasAnyPlayerHomeMapFast()) return true;

            ref int? curInt = ref FieldAccess.SubquestGenCurrentInterval(sg);
            if (curInt.HasValue)
            {
                int nextVal = curInt.Value - 1;
                if (nextVal >= 0)
                {
                    curInt = nextVal;
                    return true;
                }
                return false; // Firing tick -> delegate to vanilla sg.QuestPartTick()
            }

            bool canGen = pendCount < sg.maxActiveSubquests &&
                          (sg.maxSuccessfulSubquests < 0 || succCount + pendCount < sg.maxSuccessfulSubquests);
            if (!canGen)
            {
                return true;
            }
            return false; // Roll interval.RandomInRange in vanilla sg.QuestPartTick()
        }

        if (pt == typeof(QuestPart_SubquestGenerator_Gravcores))
        {
            QuestPart_SubquestGenerator_Gravcores gc = (QuestPart_SubquestGenerator_Gravcores)qpa;
            if (gc.subquestDefs.Count == 0 || !HasAnyPlayerHomeMapFast()) return true;

            bool givenFirst = FieldAccess.SubquestGravcoresGivenFirst(gc);
            int minTime = givenFirst ? 900000 : 300000;
            float lastTick = FieldAccess.SubquestGravcoresLastTick(gc);
            if ((float)ticksGame - lastTick < (float)minTime)
            {
                return true;
            }

            bool anyGravEngine = false;
            List<Map> maps = Current.Game?.Maps;
            if (maps != null && ThingDefOf.GravEngine != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    if (map.listerThings.ThingsOfDef(ThingDefOf.GravEngine).Count > 0 &&
                        map.listerBuildings.ColonistsHaveBuilding(ThingDefOf.GravEngine))
                    {
                        anyGravEngine = true;
                        break;
                    }
                }
            }
            if (!anyGravEngine)
            {
                return true;
            }

            CountSubquestsFast(mgr, gc.quest, out int gcSucc, out int gcPend);
            bool baseCanGen = gcPend < gc.maxActiveSubquests &&
                              (gc.maxSuccessfulSubquests < 0 || gcSucc + gcPend < gc.maxSuccessfulSubquests);
            if (!baseCanGen)
            {
                return true;
            }
            return false;
        }

        return false;
    }

    private static ActiveQuestPlan GetOrBuildActiveQuestPlan(Quest aq, List<QuestPart> parts, int curVer)
    {
        if (ActiveQuestPlans.TryGetValue(aq, out ActiveQuestPlan plan) &&
            ReferenceEquals(plan.SourceList, parts) &&
            plan.SourceVersion == curVer &&
            plan.SourceCount == parts.Count)
        {
            return plan;
        }

        int tickableCount = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i] is QuestPartActivable qpa && DoesQuestPartOverrideTick(qpa.GetType()))
            {
                tickableCount++;
            }
        }

        QuestPartActivable[] arr = tickableCount == 0 ? Array.Empty<QuestPartActivable>() : new QuestPartActivable[tickableCount];
        if (tickableCount > 0)
        {
            int w = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                if (parts[i] is QuestPartActivable qpa && DoesQuestPartOverrideTick(qpa.GetType()))
                {
                    arr[w++] = qpa;
                }
            }
        }

        if (plan == null)
        {
            plan = new ActiveQuestPlan();
            ActiveQuestPlans[aq] = plan;
        }
        plan.SourceList = parts;
        plan.SourceVersion = curVer;
        plan.SourceCount = parts.Count;
        plan.TickableParts = arr;
        return plan;
    }

    private static void TickActiveQuestFast(Quest aq, QuestManager mgr, int ticksGame)
    {
        if (aq.Historical || (aq.TicksUntilExpiry == 0 && aq.State == QuestState.NotYetAccepted && !FieldAccess.QuestCleanedUp(aq)))
        {
            aq.QuestTick();
            return;
        }

        List<QuestPart> parts = FieldAccess.QuestParts(aq);
        int curVer = FieldAccess.QuestPartListVersion(parts);
        ActiveQuestPlan plan = GetOrBuildActiveQuestPlan(aq, parts, curVer);
        QuestPartActivable[] tickables = plan.TickableParts;

        for (int i = 0; i < tickables.Length; i++)
        {
            QuestPartActivable qpa = tickables[i];
            if (qpa.State == QuestPartState.Enabled)
            {
                try
                {
                    if (!TryFastTickSubquestGenerator(qpa, mgr, ticksGame))
                    {
                        qpa.QuestPartTick();
                    }
                }
                catch (Exception value)
                {
                    Log.Error($"Exception ticking QuestPart: {value}");
                }
                if (aq.Historical)
                {
                    break;
                }
                if (FieldAccess.QuestPartListVersion(parts) != curVer)
                {
                    int liveIdx = parts.IndexOf(qpa);
                    if (liveIdx >= 0)
                    {
                        for (int rem = liveIdx + 1; rem < parts.Count; rem++)
                        {
                            if (parts[rem] is QuestPartActivable { State: QuestPartState.Enabled } remQpa)
                            {
                                try
                                {
                                    remQpa.QuestPartTick();
                                }
                                catch (Exception value)
                                {
                                    Log.Error($"Exception ticking QuestPart: {value}");
                                }
                                if (aq.Historical)
                                {
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        for (int rem = 0; rem < parts.Count; rem++)
                        {
                            if (parts[rem] is QuestPartActivable { State: QuestPartState.Enabled } remQpa)
                            {
                                bool alreadyTicked = false;
                                for (int prev = 0; prev <= i; prev++)
                                {
                                    if (ReferenceEquals(tickables[prev], remQpa))
                                    {
                                        alreadyTicked = true;
                                        break;
                                    }
                                }
                                if (alreadyTicked) continue;
                                try
                                {
                                    remQpa.QuestPartTick();
                                }
                                catch (Exception value)
                                {
                                    Log.Error($"Exception ticking QuestPart: {value}");
                                }
                                if (aq.Historical)
                                {
                                    break;
                                }
                            }
                        }
                    }
                    break;
                }
            }
        }
    }

    public static bool QuestManagerTickPrefix(QuestManager __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extQuestMgrTick || __instance == null) return true;
        TickManager tm = Find.TickManager;
        if (tm == null) return true;
        int ticksGame = tm.TicksGame;

        List<Quest> historical = FieldAccess.QuestMgrHistorical(__instance);
        int curHistVer = FieldAccess.QuestListVersion(historical);
        int curHistCount = historical.Count;
        if (!ReferenceEquals(historical, _histListRef) ||
            curHistVer != _histListVer ||
            curHistCount != _histListCount ||
            ticksGame < _histLastCheckedTick ||
            ticksGame >= _histNextActionTick)
        {
            int minDue = int.MaxValue;
            for (int i = 0; i < historical.Count; i++)
            {
                Quest hq = historical[i];
                if (hq == null) continue;
                if (!hq.Historical || !FieldAccess.QuestCleanedUp(hq))
                {
                    hq.QuestTick();
                }
                if (!hq.Historical || !FieldAccess.QuestCleanedUp(hq))
                {
                    minDue = int.MinValue;
                    continue;
                }
                if (FieldAccess.QuestParts(hq).Count > 0)
                {
                    if ((long)ticksGame - hq.cleanupTick >= 1800000L)
                    {
                        hq.QuestTick();
                    }
                    if (FieldAccess.QuestParts(hq).Count > 0)
                    {
                        long dueLong = (long)hq.cleanupTick + 1800000L;
                        int due = dueLong > int.MaxValue ? int.MaxValue : (dueLong < int.MinValue ? int.MinValue : (int)dueLong);
                        if (due < minDue) minDue = due;
                    }
                }
            }
            _histListRef = historical;
            _histListVer = FieldAccess.QuestListVersion(historical);
            _histListCount = historical.Count;
            _histNextActionTick = minDue;
            _histLastCheckedTick = ticksGame;
        }
        else
        {
            _histLastCheckedTick = ticksGame;
        }

        List<Quest> active = FieldAccess.QuestMgrActive(__instance);
        if (ActiveQuestPlans.Count > active.Count * 4 + 64)
        {
            ActiveQuestPlans.Clear();
        }

        bool anyBecameHistorical = false;
        TickedActiveQuestsScratch.Clear();
        try
        {
            for (int j = 0; j < active.Count; j++)
            {
                Quest aq = active[j];
                if (aq == null)
                {
                    anyBecameHistorical = true;
                    continue;
                }
                if (!TickedActiveQuestsScratch.Add(aq))
                {
                    continue;
                }
                TickActiveQuestFast(aq, __instance, ticksGame);
                if (j < active.Count && ReferenceEquals(active[j], aq))
                {
                    if (aq.Historical)
                    {
                        ActiveQuestPlans.Remove(aq);
                        if (!historical.Contains(aq))
                        {
                            historical.Add(aq);
                        }
                        active[j] = null;
                        anyBecameHistorical = true;
                    }
                }
                else
                {
                    int actualIdx = active.IndexOf(aq);
                    if (actualIdx >= 0)
                    {
                        if (aq.Historical)
                        {
                            ActiveQuestPlans.Remove(aq);
                            if (!historical.Contains(aq))
                            {
                                historical.Add(aq);
                            }
                            active[actualIdx] = null;
                            anyBecameHistorical = true;
                        }
                    }
                    else
                    {
                        ActiveQuestPlans.Remove(aq);
                    }
                    // Active list shifted mid-tick (e.g. QuestManager.Remove): restart scan from 0 safely via TickedActiveQuestsScratch
                    j = -1;
                }
            }
        }
        finally
        {
            TickedActiveQuestsScratch.Clear();
        }

        if (anyBecameHistorical)
        {
            // Compact in-place without delegate allocation
            int write = 0;
            for (int k = 0; k < active.Count; k++)
            {
                if (active[k] != null)
                {
                    if (write != k) active[write] = active[k];
                    write++;
                }
            }
            if (write < active.Count)
            {
                active.RemoveRange(write, active.Count - write);
            }
        }

        return false;
    }

    // =========================================================================
    // 12. MapComponentUtility.MapComponentTick (List._version tracked active cache)
    // =========================================================================

    private static bool MapCompTypeOverridesTick(Type t)
    {
        return MapCompOverridesTickCache.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(MapComponent.MapComponentTick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return m != null && m.DeclaringType != typeof(MapComponent);
        });
    }

    public static bool MapComponentTickPrefix(Map map)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extMapCompTick || UI.LagInspector.IsSampling || map == null) return true;

        List<MapComponent> comps = map.components;
        if (comps == null) return false;

        int idx = map.Index;
        if (idx < 0) return true;
        if (idx >= _mapCompCaches.Length)
        {
            Array.Resize(ref _mapCompCaches, Math.Max(idx + 16, _mapCompCaches.Length * 2));
        }

        int ver = GetMapCompListVersion(comps);
        MapCompTickCache cache = _mapCompCaches[idx];
        if (cache == null || cache.Map != map || cache.SourceList != comps || cache.SourceVersion != ver || cache.SourceCount != comps.Count)
        {
            int count = 0;
            for (int i = 0; i < comps.Count; i++)
            {
                MapComponent mc = comps[i];
                if (mc != null && MapCompTypeOverridesTick(mc.GetType())) count++;
            }
            MapComponent[] active = count == 0 ? Array.Empty<MapComponent>() : new MapComponent[count];
            int w = 0;
            for (int i = 0; i < comps.Count; i++)
            {
                MapComponent mc = comps[i];
                if (mc != null && MapCompTypeOverridesTick(mc.GetType())) active[w++] = mc;
            }
            cache = new MapCompTickCache { Map = map, SourceList = comps, SourceVersion = ver, SourceCount = comps.Count, Active = active };
            _mapCompCaches[idx] = cache;
        }

        MapComponent[] arr = cache.Active;
        for (int i = 0; i < arr.Length; i++)
        {
            try
            {
                arr[i].MapComponentTick();
            }
            catch (Exception ex)
            {
                Log.Error(ex.ToString());
            }
            if (GetMapCompListVersion(comps) != ver)
            {
                // Rare: a MapComponent mutated map.components mid-tick; invalidate cache so next tick rebuilds immediately.
                _mapCompCaches[idx] = null;
                ver = GetMapCompListVersion(comps);
            }
        }
        return false;
    }

    // =========================================================================
    // 13. PowerNet.PowerNetTick (Single-pass fused powerComps loop)
    // =========================================================================

    public static bool PowerNetTickPrefix(PowerNet __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extPowerNetTick || __instance == null) return true;

        List<CompPowerTrader> powerComps = __instance.powerComps;
        List<CompPowerBattery> batteryComps = __instance.batteryComps;
        bool unlimited = DebugSettings.unlimitedPower;

        float gainRate = unlimited ? 100000f : 0f;
        int powerCount = powerComps.Count;
        bool anyPowerOff = false;

        if (!unlimited)
        {
            for (int i = 0; i < powerCount; i++)
            {
                CompPowerTrader cpt = powerComps[i];
                if (cpt.PowerOn)
                {
                    gainRate += cpt.EnergyOutputPerTick;
                }
                else
                {
                    anyPowerOff = true;
                }
            }
        }
        else
        {
            for (int i = 0; i < powerCount; i++)
            {
                if (!powerComps[i].PowerOn)
                {
                    anyPowerOff = true;
                    break;
                }
            }
        }

        float stored = 0f;
        int batCount = batteryComps.Count;
        for (int i = 0; i < batCount; i++)
        {
            CompPowerBattery bat = batteryComps[i];
            if (!bat.StunnedByEMP) stored += bat.StoredEnergy;
        }

        Map map = __instance.Map;
        bool elecDisabled = map != null &&
                            (map.gameConditionManager.ActiveConditions.Count > 0 ||
                             (Find.World?.gameConditionManager?.ActiveConditions.Count > 0)) &&
                            map.gameConditionManager.ElectricityDisabled(map);

        if (stored + gainRate >= -1E-07f && !elecDisabled)
        {
            float effStored = (batCount <= 0 || !(stored >= 0.1f)) ? stored : (stored - 5f);
            if (anyPowerOff && effStored + gainRate >= 0f)
            {
                List<CompPowerTrader> wantingOn = FieldAccess.PowerNetWantingOn(null);
                wantingOn.Clear();
                for (int i = 0; i < powerCount; i++)
                {
                    CompPowerTrader cpt = powerComps[i];
                    if (!cpt.PowerOn && FlickUtility.WantsToBeOn(cpt.parent) && !cpt.parent.IsBrokenDown())
                    {
                        wantingOn.Add(cpt);
                    }
                }
                int wantCount = wantingOn.Count;
                if (wantCount > 0)
                {
                    int interval = 200 / wantCount;
                    if (interval < 30) interval = 30;
                    if (Find.TickManager.TicksGame % interval == 0)
                    {
                        int toTurnOn = Mathf.Max(1, Mathf.RoundToInt(wantCount * 0.05f));
                        for (int j = 0; j < toTurnOn; j++)
                        {
                            CompPowerTrader chosen = wantingOn.RandomElement();
                            if (!chosen.PowerOn && gainRate + stored >= 0f - (chosen.EnergyOutputPerTick + 1E-07f))
                            {
                                chosen.PowerOn = true;
                                gainRate += chosen.EnergyOutputPerTick;
                            }
                        }
                    }
                }
            }

            if (batCount > 0)
            {
                FieldAccess.CallPowerNetChangeStoredEnergy(__instance, gainRate);
            }
        }
        else if (Find.TickManager.TicksGame % 20 == 0)
        {
            List<CompPowerTrader> shutdowns = FieldAccess.PowerNetPotentialShutdown(null);
            shutdowns.Clear();
            for (int k = 0; k < powerCount; k++)
            {
                CompPowerTrader cpt = powerComps[k];
                if (cpt.PowerOn && cpt.EnergyOutputPerTick < 0f)
                {
                    shutdowns.Add(cpt);
                }
            }
            if (shutdowns.Count > 0)
            {
                int toTurnOff = Mathf.Max(1, Mathf.RoundToInt(shutdowns.Count * 0.05f));
                for (int l = 0; l < toTurnOff; l++)
                {
                    shutdowns.RandomElement().PowerOn = false;
                }
            }
        }

        return false;
    }
}

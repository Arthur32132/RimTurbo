using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimTurbo.Core;

public static class FastWorkAndSearchPatches
{
    private const int ReachCacheSize = 1 << 15; // 32,768 slots (512 KB)
    private const int ReachCacheMask = ReachCacheSize - 1;

    private struct ReachSlot
    {
        public ulong Key;
        public int Epoch;
        public int ExpireTick;
        public bool Result;
    }

    private static readonly ReachSlot[] ReachCache = new ReachSlot[ReachCacheSize];
    private static readonly ushort[] PawnReachEpoch = new ushort[4096];
    private static int _reachEpoch = 1;

    private const int EmptyScanMask = 4095;
    private struct EmptyScanSlot
    {
        public ulong Key;
        public int Epoch;
        public int ExpireTick;
    }
    private static readonly EmptyScanSlot[] EmptyScannerCache = new EmptyScanSlot[EmptyScanMask + 1];
    private static int _workEpoch = 1;
    private static int _cleanFilthEpoch = 1;
    [ThreadStatic]
    private static ulong _pendingNegKey;
    [ThreadStatic]
    private static int _pendingNegTick;
    [ThreadStatic]
    private static int _pendingNegEpoch;
    [ThreadStatic]
    private static int _inJobGiverWorkTryIssueDepth;
    [ThreadStatic]
    private static WorkGiver_DoBill _cachedDoBillGiver;
    [ThreadStatic]
    private static Pawn _cachedDoBillPawn;
    [ThreadStatic]
    private static Thing _cachedDoBillThing;
    [ThreadStatic]
    private static int _cachedDoBillTick;
    [ThreadStatic]
    private static Job _cachedDoBillJob;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearDoBillJobHandoff()
    {
        _cachedDoBillGiver = null;
        _cachedDoBillPawn = null;
        _cachedDoBillThing = null;
        _cachedDoBillTick = -1;
        _cachedDoBillJob = null;
    }

    private static readonly List<IntVec3> SharedGrowCellsBuffer = new(2048);
    private static readonly List<int> SharedGrowSegmentBoundaries = new(32);
    private static readonly GrowerSegmentedCellEnumerable SharedGrowEnumerable = new(SharedGrowCellsBuffer, SharedGrowSegmentBoundaries, isShared: true);
    private static bool _sharedGrowBufferInUse;

    private static readonly List<Thing> SharedBillGiversBuffer = new(64);
    private static readonly ReentrantThingListEnumerable SharedBillGiversEnumerable = new(SharedBillGiversBuffer);
    private static bool _sharedBillBufferInUse;

    private static MethodInfo _miTryFindCastPosition;
    private static MethodInfo _miTryFindBestBillIngredients;
    private static MethodInfo _miTryFindBestBillIngredientsInSet;
    private static MethodInfo _miTryRebuildDirtyRegions;
    private static MethodInfo _miBestAttackTarget;
    private static MethodInfo _miShouldIgnoreNoncombatant;
    private static MethodInfo _miFriendlyFireCone;
    private static Func<IAttackTarget, IAttackTargetSearcher, Verb, float> _friendlyFireConeVanilla;
    private static MethodInfo _miAttackTargetCanSee;
    private static MethodInfo _miGetShootingTargetScore;
    private static MethodInfo _miEnemiesAreNearby;
    private static MethodInfo _miGrowthSeasonNowCell;
    private static MethodInfo _miClosestGlobal;
    private static MethodInfo _miClosestGlobalReachable;
    private static MethodInfo _miClosestReachable;
    private static MethodInfo _miRegionwiseBfs;
    private static MethodInfo _miIsForbiddenThingPawn;
    private static MethodInfo _miGrowerPotentialWorkCells;
    private static MethodInfo _miGrowerPotentialWorkCellsMoveNext;
    private static MethodInfo _miGrowerHarvestHasJobOnCell;
    private static MethodInfo _miGrowerSowJobOnCell;
    private static MethodInfo _miPathFinderNotifyReservation;
    private static MethodInfo _miPathFinderGatherData;
    private static MethodInfo _miHostilityResponse;
    private static MethodInfo _miCheckForAutoAttack;
    private static MethodInfo _miShouldStartFleeing;
    private static MethodInfo _miFindOxygen;
    private static MethodInfo _miGravship;
    private static MethodInfo _miAnimalFlee;
    private static MethodInfo _miCanReach;
    private static MethodInfo _miVerbCanHitTargetFrom;
    private static MethodInfo _miPawnBlockingPathAt;
    private static MethodInfo _miTryFindBestBetterStoreCellFor;
    private static MethodInfo _miPawnCanUseWorkGiver;
    private static MethodInfo _miDoBillShouldSkip;
    private static MethodInfo _miScannerPotentialWorkThings;
    private static MethodInfo _miThingIsUsableBillGiver;
    private static MethodInfo _miDoBillJobOnThing;
    private static MethodInfo _miScannerHasJobOnThing;
    private static MethodInfo _miDoBillStartOrResume;
    private static MethodInfo _miDoBillTryStartNew;
    private static volatile bool _extTryFindCastPosition;
    private static volatile bool _extTryFindBestBillIngredients;
    private static volatile bool _extTryRebuildDirtyRegions;
    private static volatile bool _extBestAttackTargetFull;
    private static volatile bool _extShouldIgnoreNoncombatant;
    private static volatile bool _extFriendlyFireCone;
    private static volatile bool _extAttackTargetCanSee;
    private static volatile bool _extEnemiesAreNearby;
    private static volatile bool _extGrowthSeasonNowCell;
    private static volatile bool _extClosestGlobal;
    private static volatile bool _extClosestGlobalReachable;
    private static volatile bool _extClosestReachable;
    private static volatile bool _extIsForbiddenThingPawn;
    private static volatile bool _extGrowerPotentialWorkCells;
    private static volatile bool _extGrowerHarvestHasJob;
    private static volatile bool _extGrowerSowJobOnCell;
    private static volatile bool _extPathFinderNotifyReservation;
    private static volatile bool _extPathFinderGatherData;
    private static volatile bool _extHostilityResponse;
    private static volatile bool _extCheckForAutoAttack;
    private static volatile bool _extShouldStartFleeing;
    private static volatile bool _extFindOxygen;
    private static volatile bool _extGravship;
    private static volatile bool _extAnimalFlee;
    private static volatile bool _extCanReach;
    private static volatile bool _extCanReachImmediate;
    private static volatile bool _extVerbCanHitTargetFrom;
    private static volatile bool _extPawnBlockingPathAt;
    private static volatile bool _extTryFindBestBetterStoreCellFor;
    private static volatile bool _extPawnCanUseWorkGiver;
    private static volatile bool _extDoBillShouldSkip;
    private static volatile bool _extScannerPotentialWorkThings;
    private static volatile bool _extThingIsUsableBillGiver;
    private static volatile bool _extDoBillJobOnThing;

    internal static bool HasExternalEnemiesAreNearbyPatch => _extEnemiesAreNearby;
    internal static bool HasExternalCanReachOrDoorPatch => _extCanReach;
    internal static bool HasExternalCanReachImmediatePatch => _extCanReachImmediate;
    internal static bool HasExternalBillIngredientsPatch => _extTryFindBestBillIngredients;
    internal static bool HasExternalStoreCellPatch => _extTryFindBestBetterStoreCellFor;
    internal static bool HasExternalVerbCanHitPatch => _extVerbCanHitTargetFrom;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ThingDef, byte> DefCombatCompFlagsCache = new();

    [ThreadStatic]
    private static int _tBestTargetFastDepth;
    [ThreadStatic]
    private static List<IAttackTarget> _tBestPotentialTargets;
    [ThreadStatic]
    private static List<IAttackTarget> _tBestShootableTargets;
    [ThreadStatic]
    private static List<float> _tBestShootableScores;
    [ThreadStatic]
    private static ulong[] _tBestDistSortKeys;

    private struct MeleeTargetSearchContext
    {
        public IAttackTargetSearcher Searcher;
        public Thing SearcherThing;
        public Pawn SearcherPawn;
        public Faction SearcherFac;
        public Verse.AI.Group.Lord SearcherLord;
        public Verb Verb;
        public Map Map;
        public MapSpatialCache.MapData MapData;
        public FogGrid FogGrid;
        public RoofGrid RoofGrid;
        public CellIndices CellIndices;
        public IntVec3 SearcherPos;
        public int MapSizeX;
        public int MapSizeZ;
        public TargetScanFlags Flags;
        public Predicate<Thing> Validator;
        public float MinDistSq;
        public IntVec3 Locus;
        public bool CheckLocus;
        public float MaxLocusDistSq;
        public bool CanTakeCloserThanMinRange;
        public bool OnlyTargetMachines;
        public bool CheckExplosive;
        public bool CheckFogged;
        public bool CheckGasLos;
        public bool SearcherInSmoke;
        public Func<IntVec3, bool> LosValidator;
        public bool CanBashDoors;
        public bool CanBashFences;
        public bool HasDutyRadius;
        public IntVec3 DutyFocus;
        public float DutyRadiusSq;
        public float MaxMeleeDistSq;
        public IAttackTarget FloodResult;
    }

    [ThreadStatic]
    private static MeleeTargetSearchContext _tMeleeCtx;
    private static readonly Predicate<Thing> _meleeClosestValidator = MeleeClosestValidatorCore;
    private static readonly Predicate<IntVec3> _meleeFloodPassCheck = MeleeFloodPassCheckCore;
    private static readonly Func<IntVec3, bool> _meleeFloodProcessor = MeleeFloodProcessorCore;

    private struct EnemiesNearbyBfsContext
    {
        public Pawn Pawn;
        public IntVec3 PawnPos;
        public TraverseParms Tp;
        public float MaxDistSq;
        public int MaxCount;
        public int Count;
        public bool HasMaxDist;
        public bool Invisible;
    }

    [ThreadStatic]
    private static EnemiesNearbyBfsContext _tEnemiesCtx;
    private static readonly RegionEntryPredicate _enemiesEntryPred = EnemiesNearbyEntryCore;
    private static readonly RegionProcessor _enemiesRegionProc = EnemiesNearbyProcCore;

    public static void RefreshExternalPatchFlags()
    {
        _extTryFindCastPosition = ModCompatibility.HasExternalHarmonyPatch(_miTryFindCastPosition);
        _extTryFindBestBillIngredients =
            ModCompatibility.HasExternalHarmonyPatch(_miTryFindBestBillIngredients) ||
            ModCompatibility.HasExternalHarmonyPatch(_miTryFindBestBillIngredientsInSet) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestIngredientsHelper")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestBillIngredientsInSet_AllowMix")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestIngredientsInSet_NoMixHelper")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestBillIngredientsInSet_NoMix"));
        _extTryRebuildDirtyRegions = ModCompatibility.HasExternalHarmonyPatch(_miTryRebuildDirtyRegions);
        _extShouldIgnoreNoncombatant = ModCompatibility.HasExternalHarmonyPatch(_miShouldIgnoreNoncombatant);
        _extFriendlyFireCone = ModCompatibility.HasExternalHarmonyPatch(_miFriendlyFireCone);
        _extAttackTargetCanSee = ModCompatibility.HasExternalHarmonyPatch(_miAttackTargetCanSee);
        _extBestAttackTargetFull =
            ModCompatibility.HasExternalHarmonyPatch(_miBestAttackTarget) ||
            _extShouldIgnoreNoncombatant ||
            _extFriendlyFireCone ||
            _extAttackTargetCanSee ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetShootingTargetScore);
        _extEnemiesAreNearby = ModCompatibility.HasExternalHarmonyPatch(_miEnemiesAreNearby);
        _extGrowthSeasonNowCell = ModCompatibility.HasExternalHarmonyPatch(_miGrowthSeasonNowCell);
        _extClosestGlobal = ModCompatibility.HasExternalHarmonyPatch(_miClosestGlobal);
        _extClosestGlobalReachable = ModCompatibility.HasExternalHarmonyPatch(_miClosestGlobalReachable);
        _extClosestReachable = ModCompatibility.HasExternalHarmonyPatch(_miClosestReachable) ||
                               ModCompatibility.HasExternalHarmonyPatch(_miRegionwiseBfs);
        _extIsForbiddenThingPawn =
            ModCompatibility.HasExternalHarmonyPatch(_miIsForbiddenThingPawn) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ForbidUtility), nameof(ForbidUtility.CaresAboutForbidden), new[] { typeof(Pawn), typeof(bool) }));
        _extGrowerPotentialWorkCells =
            ModCompatibility.HasExternalHarmonyPatch(_miGrowerPotentialWorkCells) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGrowerPotentialWorkCellsMoveNext) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(WorkGiver_Grower), "ExtraRequirements")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(WorkGiver_GrowerSow), "ExtraRequirements"));
        _extGrowerHarvestHasJob = ModCompatibility.HasExternalHarmonyPatch(_miGrowerHarvestHasJobOnCell);
        _extGrowerSowJobOnCell = ModCompatibility.HasExternalHarmonyPatch(_miGrowerSowJobOnCell);
        _extPathFinderNotifyReservation = ModCompatibility.HasExternalHarmonyPatch(_miPathFinderNotifyReservation);
        _extPathFinderGatherData = ModCompatibility.HasExternalHarmonyPatch(_miPathFinderGatherData);
        _extHostilityResponse = ModCompatibility.HasExternalHarmonyPatch(_miHostilityResponse);
        _extCheckForAutoAttack = ModCompatibility.HasExternalHarmonyPatch(_miCheckForAutoAttack);
        _extShouldStartFleeing = ModCompatibility.HasExternalHarmonyPatch(_miShouldStartFleeing);
        _extFindOxygen = ModCompatibility.HasExternalHarmonyPatch(_miFindOxygen);
        _extGravship = ModCompatibility.HasExternalHarmonyPatch(_miGravship);
        _extAnimalFlee = ModCompatibility.HasExternalHarmonyPatch(_miAnimalFlee);
        // Yield faction-shared Reachability.CanReach cache when Building_Door.PawnCanOpen is patched (e.g. Locks, Locks 2, Hospitality, Prison Labor)
        // because individual pawns in the same faction can have distinct per-door lock permissions!
        _extCanReach =
            ModCompatibility.HasExternalHarmonyPatch(_miCanReach) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Building_Door), nameof(Building_Door.PawnCanOpen), new[] { typeof(Pawn) }));
        _extCanReachImmediate =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ReachabilityImmediate), nameof(ReachabilityImmediate.CanReachImmediate), new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(Map), typeof(PathEndMode), typeof(Pawn) }));
        // Yield Verb.CanHitTargetFrom LOS cache when mods patch TryFindShootLineFromTo / CanHitCellFromCellIgnoringRange / Available (e.g. VEF, Combat Extended).
        _extVerbCanHitTargetFrom =
            ModCompatibility.HasExternalHarmonyPatch(_miVerbCanHitTargetFrom) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Verb), nameof(Verb.TryFindShootLineFromTo))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Verb), "CanHitCellFromCellIgnoringRange")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Verb), nameof(Verb.Available)));
        _extPawnBlockingPathAt = ModCompatibility.HasExternalHarmonyPatch(_miPawnBlockingPathAt);
        // Yield StoreUtility unstorable short-circuit when storage mods patch worker/IsGoodStoreCell/NoStorageBlockersIn (e.g. Pick Up And Haul, Adaptive Storage, Deep Storage, VFE Factory).
        _extTryFindBestBetterStoreCellFor =
            ModCompatibility.HasExternalHarmonyPatch(_miTryFindBestBetterStoreCellFor) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(StoreUtility), "TryFindBestBetterStoreCellForWorker")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(StoreUtility), nameof(StoreUtility.IsGoodStoreCell))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(StoreUtility), "NoStorageBlockersIn"));
        _extPawnCanUseWorkGiver = ModCompatibility.HasExternalHarmonyPatch(_miPawnCanUseWorkGiver);
        _extDoBillShouldSkip = ModCompatibility.HasExternalHarmonyPatch(_miDoBillShouldSkip);
        _extScannerPotentialWorkThings = ModCompatibility.HasExternalHarmonyPatch(_miScannerPotentialWorkThings);
        _extThingIsUsableBillGiver = ModCompatibility.HasExternalHarmonyPatch(_miThingIsUsableBillGiver);
        _extDoBillJobOnThing =
            ModCompatibility.HasExternalHarmonyPatch(_miDoBillJobOnThing) ||
            ModCompatibility.HasExternalHarmonyPatch(_miScannerHasJobOnThing) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDoBillStartOrResume) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDoBillTryStartNew);
        bool extGenAdj = false;
        foreach (System.Reflection.MethodInfo gm in AccessTools.GetDeclaredMethods(typeof(GenAdjFast)))
        {
            if (ModCompatibility.HasExternalHarmonyPatch(gm))
            {
                extGenAdj = true;
                break;
            }
        }
        _extGenAdjFast = extGenAdj;
    }

    // Region-level EnemiesAreNearby cache + lock-free Seq-guarded Verb.CanHitTargetFrom aiming cache
    private const int EnemiesCacheMask = 4095;
    private static readonly ReachSlot[] EnemiesNearbyCache = new ReachSlot[EnemiesCacheMask + 1];

    private struct SeqCanHitSlot
    {
        public uint Seq;
        public int Epoch;
        public int ExpireTick;
        public bool Result;
        public ulong Key;
    }
    private const int CanHitCacheMask = 8191;
    private static readonly SeqCanHitSlot[] CanHitTargetCache = new SeqCanHitSlot[CanHitCacheMask + 1];
    private static readonly ReachSlot[] CanSeeCache = new ReachSlot[CanHitCacheMask + 1];
    private static readonly UnstorableSlot[] NoAutoTargetCache = new UnstorableSlot[4096];
    private static bool _inDirectCanSee;

    private sealed class ReentrantThingListEnumerable : IEnumerable<Thing>
    {
        private readonly List<Thing> _buffer;

        public ReentrantThingListEnumerable(List<Thing> buffer)
        {
            _buffer = buffer;
        }

        public IEnumerator<Thing> GetEnumerator() => new Enumerator(_buffer);
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class Enumerator : IEnumerator<Thing>
        {
            private readonly List<Thing> _list;
            private readonly bool _ownsSharedFlag;
            private int _index = -1;
            private Thing _current;

            public Enumerator(List<Thing> list)
            {
                if (!_sharedBillBufferInUse)
                {
                    _sharedBillBufferInUse = true;
                    _ownsSharedFlag = true;
                    _list = list;
                }
                else
                {
                    _ownsSharedFlag = false;
                    _list = new List<Thing>(list);
                }
            }

            public Thing Current => _current;
            object IEnumerator.Current => _current;

            public bool MoveNext()
            {
                int next = _index + 1;
                if (next >= _list.Count) return false;
                _index = next;
                _current = _list[next];
                return true;
            }

            public void Reset() => _index = -1;

            public void Dispose()
            {
                if (_ownsSharedFlag)
                {
                    _sharedBillBufferInUse = false;
                }
            }
        }
    }

    private sealed class GrowerSegmentedCellEnumerable : IEnumerable<IntVec3>, IEnumerator<IntVec3>
    {
        private readonly List<IntVec3> _cells;
        private readonly List<int> _boundaries;
        private readonly bool _isShared;
        private bool _enumeratorActive;
        private ThingDef _savedOuterWantedDef;
        private int _index = -1;
        private int _boundaryCursor;
        private IntVec3 _current;

        public GrowerSegmentedCellEnumerable(List<IntVec3> cells, List<int> boundaries, bool isShared)
        {
            _cells = cells;
            _boundaries = boundaries;
            _isShared = isShared;
        }

        public IntVec3 Current => _current;
        object IEnumerator.Current => _current;

        public IEnumerator<IntVec3> GetEnumerator()
        {
            if (_enumeratorActive)
            {
                // Reentrant GetEnumerator on the same enumerable instance: clone snapshot safely!
                return new GrowerSegmentedCellEnumerable(new List<IntVec3>(_cells), new List<int>(_boundaries), isShared: false).GetEnumerator();
            }
            _enumeratorActive = true;
            if (_isShared) _sharedGrowBufferInUse = true;
            else _savedOuterWantedDef = GrowerWantedPlantDef(null);
            _index = -1;
            _boundaryCursor = 0;
            GrowerWantedPlantDef(null) = null;
            return this;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public bool MoveNext()
        {
            int next = _index + 1;
            if (next >= _cells.Count)
            {
                GrowerWantedPlantDef(null) = null;
                return false;
            }
            while (_boundaryCursor < _boundaries.Count && next >= _boundaries[_boundaryCursor])
            {
                GrowerWantedPlantDef(null) = null;
                _boundaryCursor++;
            }
            _index = next;
            _current = _cells[next];
            return true;
        }

        public void Reset()
        {
            _index = -1;
            _boundaryCursor = 0;
            GrowerWantedPlantDef(null) = null;
        }

        public void Dispose()
        {
            _enumeratorActive = false;
            if (_isShared)
            {
                _sharedGrowBufferInUse = false;
                GrowerWantedPlantDef(null) = null;
            }
            else
            {
                GrowerWantedPlantDef(null) = _savedOuterWantedDef;
                _savedOuterWantedDef = null;
            }
        }
    }

    // Reusable distance-sort buffers for ClosestThing_Global (main thread, non-reentrant with depth fallback)
    [ThreadStatic]
    private static int _closestDepth;
    [ThreadStatic]
    private static ulong[] _tSortKeys;
    [ThreadStatic]
    private static Thing[] _tSortThings;
    [ThreadStatic]
    private static Thing _tBestTargetSearcher;
    [ThreadStatic]
    private static float _tBestTargetMaxDistSq;
    [ThreadStatic]
    private static int[] _tConeStamp;
    [ThreadStatic]
    private static int _tConeStampId;

    // Unstorable / full-stockpile simple def cache
    private const int UnstorableMask = 4095;
    private struct UnstorableSlot
    {
        public ulong Key;
        public int Epoch;
        public int ExpireTick;
    }
    private static readonly UnstorableSlot[] UnstorableCache = new UnstorableSlot[UnstorableMask + 1];
    private static int _storageEpoch = 1;

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "wantedPlantDef")]
    private static extern ref ThingDef GrowerWantedPlantDef(WorkGiver_Grower dummy);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExtraRequirements")]
    private static extern bool CallGrowerExtraRequirements(WorkGiver_Grower instance, IPlantToGrowSettable settable, Pawn pawn);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "working")]
    private static extern ref bool ReachabilityWorking(Reachability instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    private static extern ref Map ReachabilityMap(Reachability instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawnsInAggroMentalState")]
    private static extern ref HashSet<Pawn> AttackCacheAggroPawns(AttackTargetsCache instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "factionlessHumanlikes")]
    private static extern ref HashSet<Pawn> AttackCacheFactionless(AttackTargetsCache instance);

    public static void Install(Harmony harmony)
    {
        // 1. ForbidUtility.IsForbidden(Thing, Pawn) fast-path
        _miIsForbiddenThingPawn = AccessTools.Method(typeof(ForbidUtility), nameof(ForbidUtility.IsForbidden), new[] { typeof(Thing), typeof(Pawn) });
        if (_miIsForbiddenThingPawn != null)
        {
            harmony.Patch(
                _miIsForbiddenThingPawn,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(IsForbiddenThingPawnPrefix)) { priority = Priority.Last });
        }

        // 2. WorkGiver_Grower.PotentialWorkCellsGlobal pre-filtered IList<IntVec3>
        _miGrowerPotentialWorkCells = AccessTools.Method(typeof(WorkGiver_Grower), nameof(WorkGiver_Grower.PotentialWorkCellsGlobal));
        _miGrowerPotentialWorkCellsMoveNext = _miGrowerPotentialWorkCells != null ? AccessTools.EnumeratorMoveNext(_miGrowerPotentialWorkCells) : null;
        _miGrowerHarvestHasJobOnCell = AccessTools.Method(typeof(WorkGiver_GrowerHarvest), nameof(WorkGiver_GrowerHarvest.HasJobOnCell));
        _miGrowerSowJobOnCell = AccessTools.Method(typeof(WorkGiver_GrowerSow), nameof(WorkGiver_GrowerSow.JobOnCell));
        if (_miGrowerPotentialWorkCells != null)
        {
            harmony.Patch(
                _miGrowerPotentialWorkCells,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(GrowerPotentialWorkCellsPrefix)) { priority = Priority.Last });
        }

        // 3. Spatial 16x16 chunk-indexed & distance-sorted GenClosest.ClosestThing_Global, ClosestThing_Global_Reachable & ClosestThingReachable!
        _miClosestGlobal = AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global));
        _miClosestGlobalReachable = AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global_Reachable));
        _miClosestReachable = AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable));
        _miRegionwiseBfs = AccessTools.Method(typeof(GenClosest), nameof(GenClosest.RegionwiseBFSWorker));

        harmony.Patch(
            _miClosestGlobal,
            prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ClosestThingGlobalPrefix)) { priority = Priority.Last });

        harmony.Patch(
            _miClosestGlobalReachable,
            prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ClosestThingGlobalReachablePrefix)) { priority = Priority.Last },
            postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ClosestThingGlobalReachablePostfix)) { priority = Priority.Last });

        harmony.Patch(
            _miClosestReachable,
            prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ClosestThingReachablePrefix)) { priority = Priority.Last },
            postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ClosestThingReachablePostfix)) { priority = Priority.Last });

        // 4. Full Reachability.CanReach cache (including Thing targets, invalidated on ReachabilityCache.Clear*)
        _miCanReach = AccessTools.Method(typeof(Reachability), nameof(Reachability.CanReach), new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseParms) });
        if (_miCanReach != null)
        {
            harmony.Patch(
                _miCanReach,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(CanReachPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(CanReachPostfix)) { priority = Priority.Last });
        }

        var clearReach = AccessTools.Method(typeof(Reachability), nameof(Reachability.ClearCache));
        if (clearReach != null)
        {
            harmony.Patch(clearReach, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(BumpReachEpoch)));
        }
        foreach (string clearMethod in new[] { nameof(ReachabilityCache.Clear), nameof(ReachabilityCache.ClearForHostile) })
        {
            var mi = AccessTools.Method(typeof(ReachabilityCache), clearMethod);
            if (mi != null) harmony.Patch(mi, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(BumpReachEpoch)));
        }
        var clearForPawn = AccessTools.Method(typeof(ReachabilityCache), nameof(ReachabilityCache.ClearFor), new[] { typeof(Pawn) });
        if (clearForPawn != null)
        {
            harmony.Patch(clearForPawn, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnReachClearForPawn)));
        }

        // 5. PawnUtility.EnemiesAreNearby O(1) AttackTargetsCache + Region BFS cache fast-path
        _miEnemiesAreNearby = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.EnemiesAreNearby));
        _miGrowthSeasonNowCell = AccessTools.Method(typeof(PlantUtility), nameof(PlantUtility.GrowthSeasonNow), new[] { typeof(IntVec3), typeof(Map), typeof(ThingDef) });
        harmony.Patch(
            _miEnemiesAreNearby,
            prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(EnemiesAreNearbyPrefix)) { priority = Priority.Last },
            postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(EnemiesAreNearbyPostfix)) { priority = Priority.Last });

        // 5b. Verb.CanHitTargetFrom short-TTL aiming raycast cache during active firefights
        _miVerbCanHitTargetFrom = AccessTools.Method(typeof(Verb), nameof(Verb.CanHitTargetFrom));
        if (_miVerbCanHitTargetFrom != null)
        {
            harmony.Patch(_miVerbCanHitTargetFrom,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(VerbCanHitTargetFromPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(VerbCanHitTargetFromPostfix)) { priority = Priority.Last });
        }

        // 5c. Guard Pawn_MeleeVerbs, GenConstruct, ItemAvailability, IdeoUtility & RegionTraverser non-concurrent caches during multi-core parallel pre-tick!
        HarmonyMethod deferToMainPrefix = new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DeferToMainIfInParallelPhasePrefix));
        var chooseMelee = AccessTools.Method(typeof(Pawn_MeleeVerbs), "ChooseMeleeVerb");
        if (chooseMelee != null)
        {
            harmony.Patch(chooseMelee, prefix: deferToMainPrefix);
        }
        var getAvailMelee = AccessTools.Method(typeof(Pawn_MeleeVerbs), nameof(Pawn_MeleeVerbs.GetUpdatedAvailableVerbsList));
        if (getAvailMelee != null)
        {
            harmony.Patch(getAvailMelee, prefix: deferToMainPrefix);
        }
        foreach (System.Reflection.MethodInfo mi in AccessTools.GetDeclaredMethods(typeof(GenConstruct)))
        {
            if (mi.Name == nameof(GenConstruct.CanConstruct) || mi.Name.StartsWith("CanGetResources", StringComparison.Ordinal))
            {
                harmony.Patch(mi, prefix: deferToMainPrefix);
            }
        }
        var itemAvail = AccessTools.Method(typeof(ItemAvailability), nameof(ItemAvailability.ThingsAvailableAnywhere));
        if (itemAvail != null)
        {
            harmony.Patch(itemAvail, prefix: deferToMainPrefix);
        }
        var ideoAboutToDo = AccessTools.Method(typeof(IdeoUtility), nameof(IdeoUtility.Notify_PawnAboutToDo_Job));
        if (ideoAboutToDo != null)
        {
            harmony.Patch(ideoAboutToDo, prefix: deferToMainPrefix);
        }
        foreach (System.Reflection.MethodInfo mi in AccessTools.GetDeclaredMethods(typeof(RegionTraverser)))
        {
            if (mi.Name == nameof(RegionTraverser.BreadthFirstTraverse))
            {
                harmony.Patch(mi, prefix: deferToMainPrefix);
            }
        }
        var coreFloodFill = AccessTools.Method(
            typeof(FloodFiller),
            nameof(FloodFiller.FloodFill),
            new[] { typeof(IntVec3), typeof(Predicate<IntVec3>), typeof(Func<IntVec3, int, bool>), typeof(int), typeof(bool), typeof(IEnumerable<IntVec3>) });
        if (coreFloodFill != null)
        {
            harmony.Patch(coreFloodFill, prefix: deferToMainPrefix);
        }
        var regDangerFor = AccessTools.Method(typeof(Region), nameof(Region.DangerFor));
        if (regDangerFor != null)
        {
            harmony.Patch(regDangerFor, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DeferToMainIfInParallelPhasePrefix)) { priority = Priority.First });
        }
        _miTryRebuildDirtyRegions = AccessTools.Method(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms));
        if (_miTryRebuildDirtyRegions != null)
        {
            harmony.Patch(_miTryRebuildDirtyRegions, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(TryRebuildDirtyRegionsPrefix)));
        }
        var roomUpdateStats = AccessTools.Method(typeof(Room), "UpdateRoomStatsAndRole");
        if (roomUpdateStats != null)
        {
            harmony.Patch(roomUpdateStats, prefix: deferToMainPrefix);
        }
        var roomContainedGetter = AccessTools.PropertyGetter(typeof(Room), nameof(Room.ContainedAndAdjacentThings));
        if (roomContainedGetter != null)
        {
            harmony.Patch(roomContainedGetter, prefix: deferToMainPrefix);
        }
        var roomThingCount = AccessTools.Method(typeof(Room), nameof(Room.ThingCount));
        if (roomThingCount != null)
        {
            harmony.Patch(roomThingCount, prefix: deferToMainPrefix);
        }
        var haulReplaceFrame = AccessTools.Method(typeof(JobDriver_HaulToContainer), "TryReplaceWithFrame");
        if (haulReplaceFrame != null)
        {
            harmony.Patch(haulReplaceFrame, prefix: deferToMainPrefix);
        }
        var haulNextDest = AccessTools.Method(typeof(Toils_Haul), nameof(Toils_Haul.TryGetNextDestinationFromQueue));
        if (haulNextDest != null)
        {
            harmony.Patch(haulNextDest, prefix: deferToMainPrefix);
        }
        var vacBurnPart = AccessTools.Method(typeof(VacuumUtility), nameof(VacuumUtility.TryGetVacuumBurnablePart));
        if (vacBurnPart != null)
        {
            harmony.Patch(vacBurnPart, prefix: deferToMainPrefix);
        }
        var vacRoomAirtight = AccessTools.Method(typeof(VacuumUtility), nameof(VacuumUtility.IsRoomAirtight));
        if (vacRoomAirtight != null)
        {
            harmony.Patch(vacRoomAirtight, prefix: deferToMainPrefix);
        }
        var wealthForceRecount = AccessTools.Method(typeof(WealthWatcher), nameof(WealthWatcher.ForceRecount));
        if (wealthForceRecount != null)
        {
            harmony.Patch(wealthForceRecount, prefix: deferToMainPrefix);
        }
        var beautyRoomGetScore = AccessTools.Method(typeof(RoomStatWorker_Beauty), nameof(RoomStatWorker_Beauty.GetScore));
        if (beautyRoomGetScore != null)
        {
            harmony.Patch(beautyRoomGetScore, prefix: deferToMainPrefix);
        }
        // Layer-3 safety net: Priority.First ensures Pawn_RelationsTracker graph properties & OpinionOf (SimplePool<List<Pawn>> / static tmpSocialThoughts)
        // and cold-path mutators ALWAYS defer to Main Thread before any body or external mod patch can execute on a worker thread!
        HarmonyMethod deferFirstPrefix = new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DeferToMainIfInParallelPhasePrefix)) { priority = Priority.First };
        var relFamily = AccessTools.PropertyGetter(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.FamilyByBlood));
        if (relFamily != null) harmony.Patch(relFamily, prefix: deferFirstPrefix);
        var relPotentially = AccessTools.PropertyGetter(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.PotentiallyRelatedPawns));
        if (relPotentially != null) harmony.Patch(relPotentially, prefix: deferFirstPrefix);
        var relRelated = AccessTools.PropertyGetter(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.RelatedPawns));
        if (relRelated != null) harmony.Patch(relRelated, prefix: deferFirstPrefix);
        var relOpinion = AccessTools.Method(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.OpinionOf), new[] { typeof(Pawn) });
        if (relOpinion != null) harmony.Patch(relOpinion, prefix: deferFirstPrefix);
        var recalcLifeStage = AccessTools.Method(typeof(Pawn_AgeTracker), "RecalculateLifeStageIndex");
        if (recalcLifeStage != null) harmony.Patch(recalcLifeStage, prefix: deferFirstPrefix);
        var getPlayerGravEngine = AccessTools.Method(typeof(GravshipUtility), nameof(GravshipUtility.GetPlayerGravEngine_NewTemp), new[] { typeof(Map) });
        if (getPlayerGravEngine != null) harmony.Patch(getPlayerGravEngine, prefix: deferFirstPrefix);
        var reachMapEdge = AccessTools.Method(typeof(Reachability), nameof(Reachability.CanReachMapEdge), new[] { typeof(IntVec3), typeof(TraverseParms) });
        if (reachMapEdge != null) harmony.Patch(reachMapEdge, prefix: deferFirstPrefix);
        var canExitCaravan = AccessTools.Method(typeof(RimWorld.Planet.CaravanExitMapUtility), nameof(RimWorld.Planet.CaravanExitMapUtility.CanExitMapAndJoinOrCreateCaravanNow), new[] { typeof(Pawn) });
        if (canExitCaravan != null) harmony.Patch(canExitCaravan, prefix: deferFirstPrefix);
        var ticksAbsStartCache = AccessTools.Method(typeof(RimWorld.ConfiguredTicksAbsAtGameStartCache), nameof(RimWorld.ConfiguredTicksAbsAtGameStartCache.Cache));
        if (ticksAbsStartCache != null) harmony.Patch(ticksAbsStartCache, prefix: deferFirstPrefix);

        // CRITICAL-2 / CRITICAL-4 / CRITICAL-5 / HIGH-7: Priority.First worker-deferral guards for shared-object lazy caches & instance scratch buffers!
        var roomRegionsGetter = AccessTools.PropertyGetter(typeof(Room), nameof(Room.Regions));
        if (roomRegionsGetter != null) harmony.Patch(roomRegionsGetter, prefix: deferFirstPrefix);
        var traitsSortedGetter = AccessTools.PropertyGetter(typeof(TraitSet), nameof(TraitSet.TraitsSorted));
        if (traitsSortedGetter != null) harmony.Patch(traitsSortedGetter, prefix: deferFirstPrefix);

        var distOpenRoof = AccessTools.Method(typeof(District), nameof(District.OpenRoofCountStopAt), new[] { typeof(int) });
        if (distOpenRoof != null)
            harmony.Patch(distOpenRoof, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DistrictOpenRoofCountStopAtWorkerGuardPrefix)) { priority = Priority.First });
        var distExposedVac = AccessTools.Method(typeof(District), nameof(District.ExposedVacuumCount), new[] { typeof(int) });
        if (distExposedVac != null)
            harmony.Patch(distExposedVac, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DistrictExposedVacuumCountWorkerGuardPrefix)) { priority = Priority.First });
        var distCellCount = AccessTools.PropertyGetter(typeof(District), nameof(District.CellCount));
        if (distCellCount != null)
            harmony.Patch(distCellCount, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DistrictCellCountWorkerGuardPrefix)) { priority = Priority.First });
        var roomOpenRoof = AccessTools.PropertyGetter(typeof(Room), nameof(Room.OpenRoofCount));
        if (roomOpenRoof != null)
            harmony.Patch(roomOpenRoof, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(RoomOpenRoofCountWorkerGuardPrefix)) { priority = Priority.First });
        var roomExposedStop = AccessTools.Method(typeof(Room), "ExposedCountStopAt", new[] { typeof(int) });
        if (roomExposedStop != null)
            harmony.Patch(roomExposedStop, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(RoomExposedCountStopAtWorkerGuardPrefix)) { priority = Priority.First });
        var roomCellCount = AccessTools.PropertyGetter(typeof(Room), nameof(Room.CellCount));
        if (roomCellCount != null)
            harmony.Patch(roomCellCount, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(RoomCellCountWorkerGuardPrefix)) { priority = Priority.First });
        var ideoPrefXeno = AccessTools.PropertyGetter(typeof(Ideo), nameof(Ideo.PreferredXenotypes));
        if (ideoPrefXeno != null)
            harmony.Patch(ideoPrefXeno, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(IdeoPreferredXenotypesWorkerGuardPrefix)) { priority = Priority.First });
        var ideoPrefCustXeno = AccessTools.PropertyGetter(typeof(Ideo), nameof(Ideo.PreferredCustomXenotypes));
        if (ideoPrefCustXeno != null)
            harmony.Patch(ideoPrefCustXeno, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(IdeoPreferredCustomXenotypesWorkerGuardPrefix)) { priority = Priority.First });
        var tileTempRetrieve = AccessTools.Method(typeof(RimWorld.Planet.TileTemperaturesComp), "RetrieveCachedData", new[] { typeof(RimWorld.Planet.PlanetTile) });
        if (tileTempRetrieve != null)
            harmony.Patch(tileTempRetrieve, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(TileTempRetrieveCachedDataWorkerGuardPrefix)) { priority = Priority.First });
        var ideoStyleForDef = AccessTools.Method(typeof(IdeoStyleTracker), nameof(IdeoStyleTracker.StyleForThingDef), new[] { typeof(ThingDef), typeof(Precept) });
        if (ideoStyleForDef != null)
            harmony.Patch(ideoStyleForDef, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(IdeoStyleForThingDefWorkerGuardPrefix)) { priority = Priority.First });
        var ideoVenerated = AccessTools.PropertyGetter(typeof(Ideo), nameof(Ideo.VeneratedAnimals));
        if (ideoVenerated != null)
            harmony.Patch(ideoVenerated, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(IdeoVeneratedAnimalsWorkerGuardPrefix)) { priority = Priority.First });
        var ideoReqScars = AccessTools.PropertyGetter(typeof(Ideo), nameof(Ideo.RequiredScars));
        if (ideoReqScars != null)
            harmony.Patch(ideoReqScars, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(IdeoRequiredScarsWorkerGuardPrefix)) { priority = Priority.First });
        var ideoObligations = AccessTools.PropertyGetter(typeof(Ideo), nameof(Ideo.ObligationsActive));
        if (ideoObligations != null)
            harmony.Patch(ideoObligations, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(IdeoObligationsActiveWorkerGuardPrefix)) { priority = Priority.First });
        var distNeighbors = AccessTools.PropertyGetter(typeof(District), nameof(District.Neighbors));
        if (distNeighbors != null)
            harmony.Patch(distNeighbors, prefix: deferFirstPrefix);
        var regCellCount = AccessTools.PropertyGetter(typeof(Region), nameof(Region.CellCount));
        if (regCellCount != null)
            harmony.Patch(regCellCount, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(RegionCellCountWorkerGuardPrefix)) { priority = Priority.First });

        // Thread-local GenAdjFast during ParallelPreTickEngine.InParallelPhase (eliminates shared static resultList/working race in FailOnCannotTouch & GenTemperature!)
        _miGenAdj8Cell = AccessTools.Method(typeof(GenAdjFast), nameof(GenAdjFast.AdjacentCells8Way), new[] { typeof(IntVec3) });
        _miGenAdj8Rect = AccessTools.Method(typeof(GenAdjFast), nameof(GenAdjFast.AdjacentCells8Way), new[] { typeof(IntVec3), typeof(Rot4), typeof(IntVec2) });
        _miGenAdjCardCell = AccessTools.Method(typeof(GenAdjFast), nameof(GenAdjFast.AdjacentCellsCardinal), new[] { typeof(IntVec3) });
        _miGenAdjCardRect = AccessTools.Method(typeof(GenAdjFast), nameof(GenAdjFast.AdjacentCellsCardinal), new[] { typeof(IntVec3), typeof(Rot4), typeof(IntVec2) });
        if (_miGenAdj8Cell != null)
            harmony.Patch(_miGenAdj8Cell, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(GenAdjFast8WayCellPrefix)) { priority = Priority.First });
        if (_miGenAdj8Rect != null)
            harmony.Patch(_miGenAdj8Rect, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(GenAdjFast8WayRectPrefix)) { priority = Priority.First });
        if (_miGenAdjCardCell != null)
            harmony.Patch(_miGenAdjCardCell, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(GenAdjFastCardinalCellPrefix)) { priority = Priority.First });
        if (_miGenAdjCardRect != null)
            harmony.Patch(_miGenAdjCardRect, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(GenAdjFastCardinalRectPrefix)) { priority = Priority.First });

        // 6. PawnUtility.PawnBlockingPathAt O(1) PawnCountPerCell fast-path
        _miPawnBlockingPathAt = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.PawnBlockingPathAt));
        if (_miPawnBlockingPathAt != null)
        {
            harmony.Patch(
                _miPawnBlockingPathAt,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(PawnBlockingPathAtPrefix)) { priority = Priority.Last });
        }

        // 7. StoreUtility.TryFindBestBetterStoreCellFor fast-skip when no SlotGroup accepts or all accepting stockpiles are full
        _miTryFindBestBetterStoreCellFor = AccessTools.Method(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterStoreCellFor));
        if (_miTryFindBestBetterStoreCellFor != null)
        {
            harmony.Patch(
                _miTryFindBestBetterStoreCellFor,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(TryFindBestBetterStoreCellForPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(TryFindBestBetterStoreCellForPostfix)) { priority = Priority.Last });
        }

        var slotGroupChanged = AccessTools.Method(typeof(ListerHaulables), nameof(ListerHaulables.Notify_SlotGroupChanged));
        if (slotGroupChanged != null)
        {
            harmony.Patch(slotGroupChanged, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnSlotGroupChanged)));
        }
        var haulPrioChanged = AccessTools.Method(typeof(HaulDestinationManager), nameof(HaulDestinationManager.Notify_HaulDestinationChangedPriority));
        if (haulPrioChanged != null)
        {
            harmony.Patch(haulPrioChanged, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnSlotGroupChanged)));
        }
        var storageSettingsChanged = AccessTools.Method(typeof(StorageSettings), "TryNotifyChanged");
        if (storageSettingsChanged != null)
        {
            harmony.Patch(storageSettingsChanged, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnSlotGroupChanged)));
        }
        var setForbiddenSetter = AccessTools.PropertySetter(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden));
        if (setForbiddenSetter != null)
        {
            harmony.Patch(setForbiddenSetter, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnForbiddenOrFogChanged)));
        }
        var unfogWorker = AccessTools.Method(typeof(FogGrid), "UnfogWorker");
        if (unfogWorker != null)
        {
            harmony.Patch(unfogWorker, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnForbiddenOrFogChanged)));
        }

        // 8. JobGiver_Work.PawnCanUseWorkGiver fast-skip + strict TryIssueJobPackage scope for _pendingNegKey ([H-6])
        var tryIssueWork = AccessTools.Method(typeof(JobGiver_Work), "TryIssueJobPackage");
        if (tryIssueWork != null)
        {
            harmony.Patch(tryIssueWork,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(JobGiverWorkTryIssuePrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(JobGiverWorkTryIssueFinalizer)));
        }
        var giverPrioritized = AccessTools.Method(typeof(JobGiver_Work), "GiverTryGiveJobPrioritized");
        if (giverPrioritized != null)
        {
            harmony.Patch(giverPrioritized,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ClearPendingNegKeyHook)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ClearPendingNegKeyFinalizer)));
        }
        _miPawnCanUseWorkGiver = AccessTools.Method(typeof(JobGiver_Work), "PawnCanUseWorkGiver");
        if (_miPawnCanUseWorkGiver != null)
        {
            harmony.Patch(_miPawnCanUseWorkGiver,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(PawnCanUseWorkGiverPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(PawnCanUseWorkGiverPostfix)) { priority = Priority.Last });
        }

        // 9. WorkGiver_DoBill fast def-indexed ShouldSkip, PotentialWorkThingsGlobal & single-entry JobOnThing handoff
        _miDoBillShouldSkip = AccessTools.Method(typeof(WorkGiver_DoBill), nameof(WorkGiver_DoBill.ShouldSkip));
        if (_miDoBillShouldSkip != null)
        {
            harmony.Patch(_miDoBillShouldSkip, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DoBillShouldSkipPrefix)) { priority = Priority.Last });
        }

        _miScannerPotentialWorkThings = AccessTools.Method(typeof(WorkGiver_Scanner), nameof(WorkGiver_Scanner.PotentialWorkThingsGlobal));
        if (_miScannerPotentialWorkThings != null)
        {
            harmony.Patch(_miScannerPotentialWorkThings, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ScannerPotentialWorkThingsPrefix)) { priority = Priority.Last });
        }

        _miThingIsUsableBillGiver = AccessTools.Method(typeof(WorkGiver_DoBill), nameof(WorkGiver_DoBill.ThingIsUsableBillGiver));
        _miDoBillJobOnThing = AccessTools.Method(typeof(WorkGiver_DoBill), nameof(WorkGiver_DoBill.JobOnThing));
        _miScannerHasJobOnThing = AccessTools.Method(typeof(WorkGiver_Scanner), nameof(WorkGiver_Scanner.HasJobOnThing));
        _miDoBillStartOrResume = AccessTools.Method(typeof(WorkGiver_DoBill), "StartOrResumeBillJob");
        _miDoBillTryStartNew = AccessTools.Method(typeof(WorkGiver_DoBill), nameof(WorkGiver_DoBill.TryStartNewDoBillJob));
        if (_miDoBillJobOnThing != null)
        {
            harmony.Patch(_miDoBillJobOnThing,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DoBillJobOnThingPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(DoBillJobOnThingPostfix)) { priority = Priority.Last });
        }

        _miTryFindBestBillIngredients = AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestBillIngredients");
        _miTryFindBestBillIngredientsInSet = AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestBillIngredientsInSet");
        if (_miTryFindBestBillIngredients != null)
        {
            harmony.Patch(_miTryFindBestBillIngredients, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(TryFindBestBillIngredientsPrefix)) { priority = Priority.Last });
        }

        // 10. ConstantThinkTree O(1) fast-skips (SelfDefenseUtility.ShouldStartFleeing, FindOxygen, Gravship, AnimalFlee)
        _miShouldStartFleeing = AccessTools.Method(typeof(SelfDefenseUtility), nameof(SelfDefenseUtility.ShouldStartFleeing));
        if (_miShouldStartFleeing != null)
        {
            harmony.Patch(_miShouldStartFleeing, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ShouldStartFleeingPrefix)) { priority = Priority.Last });
        }

        _miFindOxygen = AccessTools.Method(typeof(JobGiver_FindOxygen), "TryGiveJob");
        if (_miFindOxygen != null)
        {
            harmony.Patch(_miFindOxygen, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(FindOxygenTryGiveJobPrefix)) { priority = Priority.Last });
        }

        _miGravship = AccessTools.Method(typeof(JobGiver_BoardOrLeaveGravship), "TryGiveJob");
        if (_miGravship != null)
        {
            harmony.Patch(_miGravship, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(GravshipTryGiveJobPrefix)) { priority = Priority.Last });
        }

        _miAnimalFlee = AccessTools.Method(typeof(JobGiver_AnimalFlee), "TryGiveJob");
        if (_miAnimalFlee != null)
        {
            harmony.Patch(_miAnimalFlee, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(AnimalFleeTryGiveJobPrefix)) { priority = Priority.Last });
        }

        // Invalidate empty-scanner cache on designation, building-damage, and area changes
        var addDes = AccessTools.Method(typeof(DesignationManager), nameof(DesignationManager.AddDesignation));
        if (addDes != null) harmony.Patch(addDes, prefix: deferToMainPrefix, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(BumpWorkEpoch)));
        var remDes = AccessTools.Method(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation));
        if (remDes != null) harmony.Patch(remDes, prefix: deferToMainPrefix, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(BumpWorkEpoch)));
        var bldgDmg = AccessTools.Method(typeof(ListerBuildingsRepairable), nameof(ListerBuildingsRepairable.Notify_BuildingTookDamage));
        if (bldgDmg != null) harmony.Patch(bldgDmg, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(BumpWorkEpoch)));
        var unforbidHaul = AccessTools.Method(typeof(ListerHaulables), nameof(ListerHaulables.Notify_Unforbidden));
        if (unforbidHaul != null) harmony.Patch(unforbidHaul, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(BumpWorkEpoch)));
        var areaDirty = AccessTools.Method(typeof(Area), "MarkDirty");
        if (areaDirty != null) harmony.Patch(areaDirty, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnAreaMarkedDirty)));
        var mapDeinit = AccessTools.Method(typeof(MapDeiniter), nameof(MapDeiniter.Deinit));
        if (mapDeinit != null) harmony.Patch(mapDeinit, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnMapDeinited)));
        var deinitRemoveMap = AccessTools.Method(typeof(Game), nameof(Game.DeinitAndRemoveMap), new[] { typeof(Map), typeof(bool) });
        if (deinitRemoveMap != null) harmony.Patch(deinitRemoveMap, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnMapRemovedPostIndexShift)));

        // MEDIUM-1: Immediate mid-tick invalidation of PlayerHasZeroHostiles / HasActiveThreatToPlayer / Hostile bounds on AttackTargetsCache changes!
        HarmonyMethod atcTargetMutatedPostfix = new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnAttackTargetsCacheTargetMutated));
        var atcRegister = AccessTools.Method(typeof(AttackTargetsCache), "RegisterTarget", new[] { typeof(IAttackTarget) });
        if (atcRegister != null) harmony.Patch(atcRegister, postfix: atcTargetMutatedPostfix);
        var atcUpdate = AccessTools.Method(typeof(AttackTargetsCache), nameof(AttackTargetsCache.UpdateTarget), new[] { typeof(IAttackTarget) });
        if (atcUpdate != null) harmony.Patch(atcUpdate, postfix: atcTargetMutatedPostfix);
        var atcFactionHostility = AccessTools.Method(typeof(AttackTargetsCache), nameof(AttackTargetsCache.Notify_FactionHostilityChanged), new[] { typeof(Faction), typeof(Faction) });
        if (atcFactionHostility != null) harmony.Patch(atcFactionHostility, postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(OnAttackTargetsCacheHostilityChanged)));

        // 11. PathFinderMapData.GatherData zero-alloc fast-path + vanilla AreaSource.areaToDeltas clear fix + non-Blueprint Notify_Reservation filter
        _miPathFinderGatherData = AccessTools.Method(typeof(PathFinderMapData), nameof(PathFinderMapData.GatherData));
        if (_miPathFinderGatherData != null)
        {
            harmony.Patch(_miPathFinderGatherData,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(PathFinderGatherDataPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(PathFinderGatherDataPostfix)) { priority = Priority.Last });
        }
        _miPathFinderNotifyReservation = AccessTools.Method(typeof(PathFinderMapData), "Notify_Reservation");
        if (_miPathFinderNotifyReservation != null)
        {
            harmony.Patch(_miPathFinderNotifyReservation,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(PathFinderNotifyReservationPrefix)) { priority = Priority.Last });
        }

        // 12. JobGiver_ConfigurableHostilityResponse & AttackTargetFinder.BestAttackTarget spatial fast-skips
        _miHostilityResponse = AccessTools.Method(typeof(JobGiver_ConfigurableHostilityResponse), "TryGiveJob");
        if (_miHostilityResponse != null)
        {
            harmony.Patch(_miHostilityResponse, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(HostilityResponseTryGiveJobPrefix)) { priority = Priority.Last });
        }

        _miBestAttackTarget = AccessTools.Method(typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestAttackTarget));
        if (_miBestAttackTarget != null)
        {
            harmony.Patch(_miBestAttackTarget,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(BestAttackTargetPrefix)) { priority = Priority.Last },
                finalizer: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(BestAttackTargetFinalizer)));
        }

        _miShouldIgnoreNoncombatant = AccessTools.Method(typeof(AttackTargetFinder), "ShouldIgnoreNoncombatant");
        if (_miShouldIgnoreNoncombatant != null)
        {
            harmony.Patch(_miShouldIgnoreNoncombatant, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(ShouldIgnoreNoncombatantPrefix)) { priority = Priority.Last });
        }

        _miFriendlyFireCone = AccessTools.Method(typeof(AttackTargetFinder), "FriendlyFireConeTargetScoreOffset");
        if (_miFriendlyFireCone != null)
        {
            _friendlyFireConeVanilla = (Func<IAttackTarget, IAttackTargetSearcher, Verb, float>)Delegate.CreateDelegate(
                typeof(Func<IAttackTarget, IAttackTargetSearcher, Verb, float>), _miFriendlyFireCone);
            harmony.Patch(_miFriendlyFireCone, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(FriendlyFireConeTargetScoreOffsetPrefix)) { priority = Priority.Last });
        }

        _miGetShootingTargetScore = AccessTools.Method(typeof(AttackTargetFinder), "GetShootingTargetScore");

        // 13. JobDriver_Wait.CheckForAutoAttack O(1) spatial fast-skip (eliminates 9-cell GetThingList loops every 4 ticks on idle/waiting pawns & animals!)
        _miCheckForAutoAttack = AccessTools.Method(typeof(JobDriver_Wait), "CheckForAutoAttack");
        if (_miCheckForAutoAttack != null)
        {
            harmony.Patch(_miCheckForAutoAttack, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(CheckForAutoAttackPrefix)) { priority = Priority.Last });
        }

        // 14. Exact Branch-and-Bound CastPositionFinder.TryFindCastPosition (eliminates 90%+ of TryRebuildDirtyRegionsAndRooms & CanReach on combat raids!)
        _miTryFindCastPosition = AccessTools.Method(typeof(CastPositionFinder), nameof(CastPositionFinder.TryFindCastPosition));
        if (_miTryFindCastPosition != null)
        {
            harmony.Patch(_miTryFindCastPosition, prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(TryFindCastPositionPrefix)) { priority = Priority.Last });
        }

        // 15. AttackTargetFinder.CanSee ObstacleEpoch-invalidated cache + BlindSmoke zero-gas fast-path
        _miAttackTargetCanSee = AccessTools.Method(typeof(AttackTargetFinder), nameof(AttackTargetFinder.CanSee));
        if (_miAttackTargetCanSee != null)
        {
            harmony.Patch(_miAttackTargetCanSee,
                prefix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(AttackTargetCanSeePrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastWorkAndSearchPatches), nameof(AttackTargetCanSeePostfix)) { priority = Priority.Last });
        }

        RefreshExternalPatchFlags();
    }

    public static bool ShouldIgnoreNoncombatantPrefix(Thing searcherThing, IAttackTarget t, TargetScanFlags flags, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableCombatTargetCaching || ModCompatibility.MultiFloorSingleMapActive || _extShouldIgnoreNoncombatant)
        {
            return true;
        }
        if (t is not Pawn pawn)
        {
            __result = false;
            return false;
        }
        if (pawn.IsCombatant())
        {
            __result = false;
            return false;
        }
        if ((flags & TargetScanFlags.IgnoreNonCombatants) != TargetScanFlags.None)
        {
            __result = true;
            return false;
        }
        // Skip expensive cross-map LineOfSightToThing on non-combatants strictly outside BestAttackTarget's maxDist!
        if (searcherThing != null && searcherThing == _tBestTargetSearcher && _tBestTargetMaxDistSq > 0f &&
            (pawn.Position - searcherThing.Position).LengthHorizontalSquared > _tBestTargetMaxDistSq)
        {
            __result = true;
            return false;
        }
        return true;
    }

    public static bool FriendlyFireConeTargetScoreOffsetPrefix(IAttackTarget target, IAttackTargetSearcher searcher, Verb verb, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableCombatTargetCaching || ModCompatibility.MultiFloorSingleMapActive || _extFriendlyFireCone || searcher == null || target == null)
        {
            return true;
        }
        if (searcher.Thing is not Pawn pawn || (int)pawn.RaceProps.intelligence < 1 || pawn.RaceProps.IsMechanoid || verb is not Verb_Shoot verbShoot)
        {
            __result = 0f;
            return false;
        }
        ThingDef defaultProjectile = verbShoot.verbProps.defaultProjectile;
        if (defaultProjectile == null || defaultProjectile.projectile.flyOverhead)
        {
            __result = 0f;
            return false;
        }

        Map map = pawn.Map;
        if (map == null)
        {
            return true;
        }

        Thing searcherThing = searcher.Thing;
        Thing targetThing = (Thing)target;

        // Obtain exact ShootLine directly without ShotReport.HitReportFor's CoverGiverSet heap allocation, 4x GetStatValue calls & gas iterator!
        if (!verb.TryFindShootLineFromTo(verb.caster.Position, targetThing, out ShootLine shootLine))
        {
            shootLine = new ShootLine(IntVec3.Invalid, IntVec3.Invalid);
        }
        IntVec3 src = shootLine.Source;
        IntVec3 lineDest = shootLine.Dest;
        float radius = UnityEngine.Mathf.Max(VerbUtility.CalculateAdjustedForcedMiss(verb.verbProps.ForcedMissRadius, lineDest - src), 1.5f);

        int area = map.Area;
        int[] stamps = _tConeStamp;
        if (stamps == null || stamps.Length < area)
        {
            stamps = _tConeStamp = new int[Math.Max(area, 65536)];
            _tConeStampId = 1;
        }
        int stamp = ++_tConeStampId;
        if (stamp <= 0)
        {
            Array.Clear(stamps, 0, stamps.Length);
            stamp = _tConeStampId = 1;
        }

        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        ThingGrid thingGrid = map.thingGrid;
        UnityEngine.Vector3 srcShifted = src.ToVector3Shifted();

        IntVec3[] radial = GenRadial.RadialPattern;
        int radialCount = GenRadial.NumCellsInRadius(radius);
        float totalScore = 0f;

        for (int r = 0; r < radialCount; r++)
        {
            IntVec3 dest = lineDest + radial[r];
            if ((uint)dest.x >= (uint)sizeX || (uint)dest.z >= (uint)sizeZ)
            {
                continue;
            }

            // Exact inline GenSight.PointsOnLineOfSight(src, dest) + TakeWhile(CanBeSeenOverFast) + Distinct()
            bool sideOnEqual = (src.x != dest.x) ? (src.x < dest.x) : (src.z < dest.z);
            int dx = Math.Abs(dest.x - src.x);
            int dz = Math.Abs(dest.z - src.z);
            int x = src.x;
            int z = src.z;
            int n = 1 + dx + dz;
            int xInc = (dest.x > src.x) ? 1 : -1;
            int zInc = (dest.z > src.z) ? 1 : -1;
            int error = dx - dz;
            dx *= 2;
            dz *= 2;

            while (n > 0)
            {
                if ((uint)x >= (uint)sizeX || (uint)z >= (uint)sizeZ)
                {
                    break;
                }
                IntVec3 c = new IntVec3(x, 0, z);
                if (!c.CanBeSeenOverFast(map))
                {
                    break;
                }

                int cellIdx = z * sizeX + x;
                if (stamps[cellIdx] != stamp)
                {
                    stamps[cellIdx] = stamp;
                    int dSq = (x - src.x) * (x - src.x) + (z - src.z) * (z - src.z);
                    if (dSq > 25)
                    {
                        List<Thing> thingList = thingGrid.ThingsListAtFast(cellIdx);
                        int tCount = thingList.Count;
                        if (tCount > 0)
                        {
                            float interceptFactor = -1f;
                            for (int i = 0; i < tCount; i++)
                            {
                                Thing thing = thingList[i];
                                if (thing is IAttackTarget && thing != targetThing)
                                {
                                    if (interceptFactor < 0f)
                                    {
                                        interceptFactor = dSq >= 144 ? 1f : VerbUtility.InterceptChanceFactorFromDistance(srcShifted, c);
                                        if (interceptFactor <= 0f) break;
                                    }
                                    float basePts = (thing == searcherThing) ? 40f : ((thing is not Pawn) ? 10f : (thing.def.race.Animal ? 7f : 18f));
                                    basePts *= interceptFactor;
                                    basePts = (!searcherThing.HostileTo(thing)) ? (basePts * -1f) : (basePts * 0.6f);
                                    totalScore += basePts;
                                }
                            }
                        }
                    }
                }

                if (error > 0 || (error == 0 && sideOnEqual))
                {
                    x += xInc;
                    error -= dz;
                }
                else
                {
                    z += zInc;
                    error += dx;
                }
                n--;
            }
        }

        __result = totalScore;
        return false;
    }

    public static bool AttackTargetCanSeePrefix(Thing seer, Thing target, Func<IntVec3, bool> validator, ref bool __result, out ulong __state)
    {
        __state = 0UL;
        if (_inDirectCanSee ||
            !RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableCombatTargetCaching ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extAttackTargetCanSee ||
            ParallelPreTickEngine.ShouldDeferToMainThread ||
            ParallelPreTickEngine.InParallelPhase ||
            !UnityData.IsInMainThread ||
            seer == null ||
            target == null ||
            !seer.Spawned ||
            !target.Spawned)
        {
            return true;
        }

        Map map = seer.Map;
        if (map == null || target.Map != map || seer.def.size.x != 1 || seer.def.size.z != 1 || target.def.size.x != 1 || target.def.size.z != 1)
        {
            return true;
        }

        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }
        MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
        if (mData == null) return true;

        bool liveHasGas = mData.HasActiveGas || (map.gasGrid != null && map.gasGrid.CalculateGasEffects);
        bool canIgnoreValidator = validator == null ||
                                  (!liveHasGas && validator.Method.DeclaringType?.DeclaringType == typeof(AttackTargetFinder));
        if (!canIgnoreValidator)
        {
            return true;
        }

        IntVec3 sPos = seer.Position;
        IntVec3 tPos = target.Position;
        ulong key = ((ulong)(uint)(sPos.x & 0x3FF)) |
                    ((ulong)(uint)(sPos.z & 0x3FF) << 10) |
                    ((ulong)(uint)(tPos.x & 0x3FF) << 20) |
                    ((ulong)(uint)(tPos.z & 0x3FF) << 30) |
                    ((ulong)(byte)map.Index << 40) |
                    0x1000000000000UL;

        int idx = (int)(((key * 0x9E3779B97F4A7C15UL) >> 51) & CanHitCacheMask);
        ref ReachSlot slot = ref CanSeeCache[idx];
        if (slot.Key == key && slot.Epoch == mData.ObstacleEpoch && FieldAccess.IsTickValid(ticksGame, slot.ExpireTick, 20))
        {
            __result = slot.Result;
            return false;
        }

        if (validator != null)
        {
            // Zero gas on map -> run CanSee with validator=null (eliminates ~20 per-cell delegate calls per raycast!)
            _inDirectCanSee = true;
            try
            {
                bool res = AttackTargetFinder.CanSee(seer, target, null);
                slot.Key = key;
                slot.Epoch = mData.ObstacleEpoch;
                slot.ExpireTick = ticksGame + 20;
                slot.Result = res;
                __result = res;
                return false;
            }
            finally
            {
                _inDirectCanSee = false;
            }
        }

        __state = key;
        return true;
    }

    public static void AttackTargetCanSeePostfix(Thing seer, bool __result, ulong __state)
    {
        if (__state == 0UL || seer?.Map == null) return;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return;
        MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(seer.Map);
        if (mData == null) return;
        int idx = (int)(((__state * 0x9E3779B97F4A7C15UL) >> 51) & CanHitCacheMask);
        ref ReachSlot slot = ref CanSeeCache[idx];
        slot.Key = __state;
        slot.Epoch = mData.ObstacleEpoch;
        slot.ExpireTick = ticksGame + 20;
        slot.Result = __result;
    }

    public static bool TryFindCastPositionPrefix(CastPositionRequest newReq, ref IntVec3 dest, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableCombatTargetCaching ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extTryFindCastPosition ||
            DebugViewSettings.drawCastPositionSearch ||
            newReq.verb == null ||
            newReq.caster == null ||
            newReq.target == null ||
            newReq.caster.Map == null)
        {
            return true;
        }

        Pawn caster = newReq.caster;
        Thing target = newReq.target;
        Verb verb = newReq.verb;
        Map map = caster.Map;
        IntVec3 casterLoc = caster.Position;
        IntVec3 targetLoc = target.Position;

        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        RegionGrid regionGrid = map.regionGrid;

        bool hasAvoidGrid = caster.TryGetAvoidGrid(out AvoidGrid avGrid, onlyIfLordAllows: false);
        if (hasAvoidGrid)
        {
            _ = avGrid.Grid; // Ensure regenerated if dirty
        }

        int maxRegions = newReq.maxRegions;
        int inRadiusMark = 0;
        if (maxRegions > 0)
        {
            Region rootReg = regionGrid.GetValidRegionAt_NoRebuild(casterLoc);
            if (rootReg == null)
            {
                return true;
            }
            inRadiusMark = Rand.Int;
            RegionTraverser.MarkRegionsBFS(rootReg, null, maxRegions, inRadiusMark);
            if (newReq.maxRangeFromLocus > 0.01f)
            {
                Region locusReg = regionGrid.GetValidRegionAt_NoRebuild(newReq.locus);
                if (locusReg == null)
                {
                    return true;
                }
                if (locusReg.mark != inRadiusMark)
                {
                    inRadiusMark = Rand.Int;
                    RegionTraverser.BreadthFirstTraverse(rootReg, null, delegate(Region r)
                    {
                        r.mark = inRadiusMark;
                        maxRegions++;
                        return r == locusReg;
                    });
                }
            }
        }

        CellRect cellRect = CellRect.WholeMap(map);
        if (newReq.maxRangeFromCaster > 0.01f)
        {
            int r1 = UnityEngine.Mathf.CeilToInt(newReq.maxRangeFromCaster);
            cellRect.ClipInsideRect(new CellRect(casterLoc.x - r1, casterLoc.z - r1, r1 * 2 + 1, r1 * 2 + 1));
        }
        int r2 = UnityEngine.Mathf.CeilToInt(newReq.maxRangeFromTarget);
        cellRect.ClipInsideRect(new CellRect(targetLoc.x - r2, targetLoc.z - r2, r2 * 2 + 1, r2 * 2 + 1));
        if (newReq.maxRangeFromLocus > 0.01f)
        {
            int r3 = UnityEngine.Mathf.CeilToInt(newReq.maxRangeFromLocus);
            cellRect.ClipInsideRect(new CellRect(newReq.locus.x - r3, newReq.locus.z - r3, r3 * 2 + 1, r3 * 2 + 1));
        }

        IntVec3 bestSpot = IntVec3.Invalid;
        float bestSpotPref = 0.001f;
        float maxCasterSq = newReq.maxRangeFromCaster * newReq.maxRangeFromCaster;
        float maxTargetSq = newReq.maxRangeFromTarget * newReq.maxRangeFromTarget;
        float maxLocusSq = newReq.maxRangeFromLocus * newReq.maxRangeFromLocus;
        float rangeFromTarget = (casterLoc - targetLoc).LengthHorizontal;
        float rangeFromTargetSq = (casterLoc - targetLoc).LengthHorizontalSquared;
        float optimalRangeSq = verb.EffectiveRange * 0.8f * (verb.verbProps.range * 0.8f);
        if (optimalRangeSq < 0.01f || targetLoc == casterLoc)
        {
            return true;
        }
        bool aiAvoidCover = caster.kindDef.aiAvoidCover;
        float maxBaseScore = newReq.wantCoverFromTarget ? 0.85f : 0.3f;
        TraverseParms reachTp = TraverseParms.For(caster, Danger.Some);

        void EvalCell(IntVec3 c)
        {
            float dTargSq = (c - targetLoc).LengthHorizontalSquared;
            if (maxTargetSq > 0.01f && maxTargetSq < 250000f && dTargSq > maxTargetSq) return;
            if (maxLocusSq > 0.01f && (c - newReq.locus).LengthHorizontalSquared > maxLocusSq) return;

            float dCasterSq = (c - casterLoc).LengthHorizontalSquared;
            if (maxCasterSq > 0.01f && dCasterSq > maxCasterSq) return;

            // Exact mathematical upper-bound branch-and-bound pruning before touching map grids/Reachability/raycasts!
            if (!aiAvoidCover && bestSpot.IsValid)
            {
                float dCaster = UnityEngine.Mathf.Sqrt(dCasterSq);
                if (rangeFromTarget > 100f)
                {
                    dCaster -= rangeFromTarget - 100f;
                    if (dCaster < 0f) dCaster = 0f;
                }
                float opt = 0.7f + 0.3f * (1f - UnityEngine.Mathf.Abs(dTargSq - optimalRangeSq) / optimalRangeSq);
                if (dTargSq < 25f) opt *= 0.5f;
                float upper = maxBaseScore * UnityEngine.Mathf.Pow(0.967f, dCaster) * opt;
                if (dCasterSq > rangeFromTargetSq) upper *= 0.4f;
                if (hasAvoidGrid)
                {
                    byte b = avGrid[c];
                    upper *= UnityEngine.Mathf.Max(0.1f, (37.5f - b) / 37.5f);
                }
                if (upper + 0.0001f < bestSpotPref) return;
            }

            if (newReq.validator != null && !newReq.validator(c)) return;

            if (maxRegions > 0)
            {
                Region reg = regionGrid.GetValidRegionAt_NoRebuild(c);
                if (reg == null || reg.mark != inRadiusMark) return;
            }

            if (!c.WalkableBy(map, caster) || (casterLoc != c && !c.InAllowedArea(caster))) return;

            // Compute exact preference BEFORE expensive CanReach / CanHitTargetFrom raycast!
            bool noPassThrough = true;
            List<Thing> list = map.thingGrid.ThingsListAtFast(c);
            for (int i = 0; i < list.Count; i++)
            {
                Thing t = list[i];
                if (t is Fire f && f.parent == null) return;
                if (t.def.passability == Traversability.PassThroughOnly) noPassThrough = false;
            }

            float pref = 0.3f;
            if (aiAvoidCover)
            {
                pref += 8f - CoverUtility.TotalSurroundingCoverScore(c, map);
            }
            if (newReq.wantCoverFromTarget)
            {
                pref += CoverUtility.CalculateOverallBlockChance(c, targetLoc, map) * 0.55f;
            }
            float distMove = UnityEngine.Mathf.Sqrt(dCasterSq);
            if (rangeFromTarget > 100f)
            {
                distMove -= rangeFromTarget - 100f;
                if (distMove < 0f) distMove = 0f;
            }
            pref *= UnityEngine.Mathf.Pow(0.967f, distMove);
            float rangeMult = 0.7f + 0.3f * (1f - UnityEngine.Mathf.Abs(dTargSq - optimalRangeSq) / optimalRangeSq);
            if (dTargSq < 25f) rangeMult *= 0.5f;
            pref *= rangeMult;
            if (dCasterSq > rangeFromTargetSq) pref *= 0.4f;
            if (!noPassThrough) pref *= 0.4f;
            if (hasAvoidGrid)
            {
                byte b = avGrid[c];
                pref *= UnityEngine.Mathf.Max(0.1f, (37.5f - b) / 37.5f);
            }

            if (pref < bestSpotPref) return;

            if (!map.pawnDestinationReservationManager.CanReserve(c, caster)) return;
            if (!map.reachability.CanReach(casterLoc, c, PathEndMode.OnCell, reachTp)) return;
            if (!verb.CanHitTargetFrom(c, target)) return;
            if (PawnUtility.KnownDangerAt(c, map, caster)) return;

            bestSpot = c;
            bestSpotPref = pref;
        }

        if (newReq.preferredCastPosition.HasValue && newReq.preferredCastPosition.Value.IsValid)
        {
            EvalCell(newReq.preferredCastPosition.Value);
            if (bestSpot.IsValid && bestSpotPref > 0.001f)
            {
                dest = newReq.preferredCastPosition.Value;
                __result = true;
                return false;
            }
        }

        EvalCell(casterLoc);
        if (bestSpotPref >= 1.0)
        {
            dest = casterLoc;
            __result = true;
            return false;
        }

        float slope = -1f / CellLine.Between(targetLoc, casterLoc).Slope;
        CellLine cellLine = new CellLine(targetLoc, slope);
        bool above = cellLine.CellIsAbove(casterLoc);

        foreach (IntVec3 c in cellRect)
        {
            if (cellLine.CellIsAbove(c) == above)
            {
                EvalCell(c);
            }
        }
        if (bestSpot.IsValid && bestSpotPref > 0.33f)
        {
            dest = bestSpot;
            __result = true;
            return false;
        }

        foreach (IntVec3 c in cellRect)
        {
            if (cellLine.CellIsAbove(c) != above)
            {
                EvalCell(c);
            }
        }
        if (bestSpot.IsValid)
        {
            dest = bestSpot;
            __result = true;
            return false;
        }

        dest = casterLoc;
        __result = false;
        return false;
    }

    public static void ResetAll()
    {
        BumpReachEpoch();
        BumpWorkEpoch();
        BumpCleanFilthEpoch();
        _storageEpoch++;
        if (_storageEpoch <= 0) _storageEpoch = 1;
        Array.Clear(ReachCache, 0, ReachCache.Length);
        Array.Clear(PawnReachEpoch, 0, PawnReachEpoch.Length);
        Array.Clear(EmptyScannerCache, 0, EmptyScannerCache.Length);
        Array.Clear(EnemiesNearbyCache, 0, EnemiesNearbyCache.Length);
        Array.Clear(CanHitTargetCache, 0, CanHitTargetCache.Length);
        Array.Clear(CanSeeCache, 0, CanSeeCache.Length);
        Array.Clear(NoAutoTargetCache, 0, NoAutoTargetCache.Length);
        Array.Clear(UnstorableCache, 0, UnstorableCache.Length);
        SharedBillGiversBuffer.Clear();
        SharedGrowCellsBuffer.Clear();
        SharedGrowSegmentBoundaries.Clear();
        _sharedGrowBufferInUse = false;
        _sharedBillBufferInUse = false;
        ClearDoBillJobHandoff();
        RefreshExternalPatchFlags();
    }

    public static bool PathFinderNotifyReservationPrefix(ReservationManager.Reservation reservation)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extPathFinderNotifyReservation || reservation == null) return true;
        Thing t = reservation.Target.Thing;
        return t is Blueprint || t is Frame;
    }

    public static bool PathFinderGatherDataPrefix(PathFinderMapData __instance, IEnumerable<PathRequest> requests, ref bool __result, out bool __state)
    {
        __state = false;
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extPathFinderGatherData || __instance == null)
        {
            __state = __instance != null && RimTurboMod.Settings.enableOptimizations && FieldAccess.PathMapDataLastGatherTick(__instance) != GenTicks.TicksGame;
            return true;
        }

        int ticksGame = GenTicks.TicksGame;
        ref int lastGatherTick = ref FieldAccess.PathMapDataLastGatherTick(__instance);
        if (lastGatherTick == ticksGame)
        {
            __result = false;
            return false;
        }

        if (lastGatherTick < 0)
        {
            // Initial map ComputeAll runs once on first pathfind; Postfix clears any initial areaToDeltas
            __state = true;
            return true;
        }

        Map map = FieldAccess.PathMapDataMap(__instance);
        List<CellRect> rectDeltas = FieldAccess.PathMapDataCellRectDeltas(__instance);
        List<IntVec3> cellDeltas = FieldAccess.PathMapDataCellDeltas(__instance);
        HashSet<IntVec3> cellDeltaSet = FieldAccess.PathMapDataCellDeltaSet(__instance);

        if (rectDeltas.Count > 0)
        {
            for (int i = 0; i < rectDeltas.Count; i++)
            {
                foreach (IntVec3 cell in rectDeltas[i].Cells)
                {
                    if (cell.InBounds(map) && cellDeltaSet.Add(cell))
                    {
                        cellDeltas.Add(cell);
                    }
                }
            }
            rectDeltas.Clear();
        }

        // If > 512 cells changed simultaneously (e.g. massive explosion/terrain bulk edit), fall back to Parallel.ForEach
        if (cellDeltas.Count > 512)
        {
            __state = true;
            return true;
        }

        bool anySourceChanged = false;
        List<IPathFinderDataSource> sources = FieldAccess.PathMapDataSources(__instance);
        for (int i = 0; i < sources.Count; i++)
        {
            if (sources[i].UpdateIncrementally(requests, cellDeltas))
            {
                anySourceChanged = true;
            }
        }

        ClearAppliedAreaDeltas(__instance);

        bool anyChanged = anySourceChanged || cellDeltas.Count > 0;
        if (anyChanged &&
            !anySourceChanged &&
            cellDeltas.Count <= 256 &&
            sources.Count == 13 &&
            requests is IList<PathRequest> &&
            map?.pathFinder != null &&
            FastPathFinderPatches.TryPatchCachedGridsIncrementally(map.pathFinder, __instance, cellDeltas))
        {
            anyChanged = false;
        }

        if (cellDeltas.Count > 0)
        {
            cellDeltas.Clear();
            cellDeltaSet.Clear();
        }
        lastGatherTick = ticksGame;
        __result = anyChanged;
        return false;
    }

    public static void PathFinderGatherDataPostfix(PathFinderMapData __instance, bool __state)
    {
        if (__state && __instance != null && FieldAccess.PathMapDataLastGatherTick(__instance) == GenTicks.TicksGame)
        {
            ClearAppliedAreaDeltas(__instance);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearAppliedAreaDeltas(PathFinderMapData mapData)
    {
        AreaSource areaSrc = FieldAccess.PathMapDataAreas(mapData);
        if (areaSrc == null) return;
        Dictionary<Area, List<IntVec3>> areaDeltas = FieldAccess.AreaSourceDeltas(areaSrc);
        if (areaDeltas != null && areaDeltas.Count > 0)
        {
            foreach (var kv in areaDeltas)
            {
                if (kv.Value != null && kv.Value.Count > 0)
                {
                    kv.Value.Clear();
                }
            }
        }
    }

    public static bool HostilityResponseTryGiveJobPrefix(JobGiver_ConfigurableHostilityResponse __instance, Pawn pawn, ref Job __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableCombatTargetCaching || ModCompatibility.MultiFloorSingleMapActive || _extHostilityResponse || pawn?.Map == null)
        {
            return true;
        }
        Pawn_PlayerSettings ps = pawn.playerSettings;
        if (ps == null || !ps.UsesConfigurableHostilityResponse)
        {
            __result = null;
            return false;
        }
        if (ps.hostilityResponse == HostilityResponseMode.Ignore || pawn.Downed)
        {
            __result = null;
            return false;
        }
        // Avoid reallocating & pooling an identical continuation FleeAndCower job every 30 ticks while already fleeing!
        if (ps.hostilityResponse == HostilityResponseMode.Flee &&
            pawn.CurJob != null &&
            pawn.CurJob.def == JobDefOf.FleeAndCower &&
            pawn.CurJob.jobGiver == __instance)
        {
            __result = null;
            return false;
        }
        if (ps.hostilityResponse == HostilityResponseMode.Attack &&
            pawn.Faction == Faction.OfPlayer &&
            FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(pawn.Map);
            if (data != null && data.PreparedTick == ticksGame)
            {
                if (data.PlayerHasZeroHostiles)
                {
                    __result = null;
                    return false;
                }
                IntVec3 pos = pawn.Position;
                if (pos.x < data.HostileMinX - 21 || pos.x > data.HostileMaxX + 21 ||
                    pos.z < data.HostileMinZ - 21 || pos.z > data.HostileMaxZ + 21)
                {
                    __result = null;
                    return false;
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyOtherPawnIn3x3(MapSpatialCache.MapData data, Map map, IntVec3 pos)
    {
        byte[] counts = data.PawnCountPerCell;
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        int px = pos.x;
        int pz = pos.z;
        int centerIdx = pz * sizeX + px;
        if ((uint)centerIdx < (uint)counts.Length && counts[centerIdx] > 1) return true;

        int minX = px > 0 ? px - 1 : 0;
        int maxX = px + 1 < sizeX ? px + 1 : sizeX - 1;
        int minZ = pz > 0 ? pz - 1 : 0;
        int maxZ = pz + 1 < sizeZ ? pz + 1 : sizeZ - 1;
        for (int z = minZ; z <= maxZ; z++)
        {
            int row = z * sizeX;
            for (int x = minX; x <= maxX; x++)
            {
                if (x == px && z == pz) continue;
                int idx = row + x;
                if ((uint)idx < (uint)counts.Length && counts[idx] > 0) return true;
            }
        }
        return false;
    }

    public static bool CheckForAutoAttackPrefix(JobDriver_Wait __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableCombatTargetCaching || ModCompatibility.MultiFloorSingleMapActive || _extCheckForAutoAttack || __instance == null)
        {
            return true;
        }
        Pawn pawn = __instance.pawn;
        if (pawn == null || !pawn.Spawned || pawn.Map == null) return false;
        if (!pawn.kindDef.canMeleeAttack || pawn.Downed || pawn.stances.FullBodyBusy || pawn.IsShambler)
        {
            return false;
        }

        Map map = pawn.Map;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }
        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
        if (data == null || data.PreparedTick != ticksGame) return true;

        Faction fac = pawn.Faction;
        if (fac == null && !pawn.InMentalState)
        {
            // MEDIUM-3: O(1) 3x3 PawnCountPerCell check preserves melee retaliation for wild men vs mechanoids,
            // hunting predators, and hostileToAll entities whenever ANY other pawn is adjacent!
            Job waitJob = __instance.job;
            if ((waitJob == null || waitJob.def != JobDefOf.Wait_Combat) && !HasAnyOtherPawnIn3x3(data, map, pawn.Position))
            {
                __instance.collideWithPawns = false;
                return false;
            }
            return true;
        }

        if (fac == Faction.OfPlayer &&
            !pawn.InMentalState &&
            !PrisonBreakUtility.IsPrisonBreaking(pawn) &&
            (!ModsConfig.IdeologyActive || !SlaveRebellionUtility.IsRebelling(pawn)))
        {
            IntVec3 pos = pawn.Position;
            bool possibleAdjHostile = !data.PlayerHasZeroHostiles &&
                                      pos.x >= data.HostileMinX - 1 && pos.x <= data.HostileMaxX + 1 &&
                                      pos.z >= data.HostileMinZ - 1 && pos.z <= data.HostileMaxZ + 1;
            if (!possibleAdjHostile && data.FireCount == 0)
            {
                __instance.collideWithPawns = false;
                Job job = __instance.job;
                if (job == null || job.def != JobDefOf.Wait_Combat || !job.canUseRangedWeapon ||
                    (pawn.drafter != null && !pawn.drafter.FireAtWill) ||
                    pawn.WorkTagIsDisabled(WorkTags.Violent) ||
                    pawn.IsCarryingPawn())
                {
                    return false;
                }
                if (data.PlayerHasZeroHostiles)
                {
                    return false;
                }
                Verb verb = pawn.CurrentEffectiveVerb;
                if (verb != null && !verb.verbProps.IsMeleeAttack)
                {
                    ulong autoKey = ((ulong)(uint)pawn.thingIDNumber << 24) |
                                    ((ulong)(uint)(pos.x & 0x3FF) << 12) |
                                    ((ulong)(uint)(pos.z & 0x3FF) << 2) |
                                    ((uint)map.Index & 3u);
                    if (autoKey == 0UL) autoKey = 1UL;
                    int autoEpoch = data.ObstacleEpoch ^ (data.HostileEpoch * 397);
                    ref UnstorableSlot noSlot = ref NoAutoTargetCache[pawn.thingIDNumber & 4095];
                    if (noSlot.Key == autoKey && noSlot.Epoch == autoEpoch && FieldAccess.IsTickValid(ticksGame, noSlot.ExpireTick, 12))
                    {
                        return false;
                    }

                    TargetScanFlags flags = TargetScanFlags.NeedLOSToAll | TargetScanFlags.NeedThreat | TargetScanFlags.NeedAutoTargetable;
                    if (verb.IsIncendiary_Ranged()) flags |= TargetScanFlags.NeedNonBurning;
                    Thing target = (Thing)AttackTargetFinder.BestShootTargetFromCurrentPosition(pawn, flags);
                    if (target != null)
                    {
                        pawn.TryStartAttack(target);
                        __instance.collideWithPawns = true;
                    }
                    else
                    {
                        noSlot.Key = autoKey;
                        noSlot.Epoch = autoEpoch;
                        noSlot.ExpireTick = ticksGame + 12;
                    }
                }
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetCombatCompFlags(Thing thing)
    {
        if (thing is not ThingWithComps twc) return 0;
        ThingDef def = twc.def;
        int defCount = def.comps?.Count ?? 0;
        List<ThingComp> comps = twc.AllComps;
        if (comps == null || comps.Count == 0) return 0;
        if (comps.Count != defCount) return 7; // Dynamic comp added by mod: check all 3 comps via TryGetComp
        return DefCombatCompFlagsCache.GetOrAdd(def, static d =>
        {
            byte mask = 0;
            if (d.HasComp(typeof(CompExplosive))) mask |= 1;
            if (d.HasComp(typeof(CompCanBeDormant))) mask |= 2;
            if (d.HasComp(typeof(CompInitiatable))) mask |= 4;
            return mask;
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAutoTargetableFast(IAttackTarget target, Thing thing, byte compFlags)
    {
        if ((compFlags & 2) != 0)
        {
            CompCanBeDormant cbd = thing.TryGetComp<CompCanBeDormant>();
            if (cbd != null && !cbd.Awake) return false;
        }
        if ((compFlags & 4) != 0)
        {
            CompInitiatable ci = thing.TryGetComp<CompInitiatable>();
            if (ci != null && !ci.Initiated) return false;
        }
        if (thing is Pawn p && p.RaceProps.IsMechanoid && !p.Awake()) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanReachAttackTargetFast(Thing searcherThing, Pawn searcherPawn, Thing target, Map map, bool canBashDoors, bool canBashFences)
    {
        if (searcherPawn != null)
        {
            return searcherPawn.CanReach(target, PathEndMode.Touch, Danger.Some, canBashDoors, canBashFences);
        }
        TraverseMode mode = canBashDoors ? TraverseMode.PassDoors : TraverseMode.NoPassClosedDoors;
        return map.reachability.CanReach(searcherThing.Position, target, PathEndMode.Touch, TraverseParms.For(mode));
    }

    private static float ComputeFriendlyFireBlastOffsetFast(IAttackTarget target, IAttackTargetSearcher searcher, Verb verb, Map map)
    {
        float ffRadius = verb.verbProps.ai_AvoidFriendlyFireRadius;
        if (ffRadius <= 0f) return 0f;
        Thing searcherThing = searcher.Thing;
        Thing targetThing = target.Thing;
        IntVec3 pos = targetThing.Position;
        int num = GenRadial.NumCellsInRadius(ffRadius);
        IntVec3[] radial = GenRadial.RadialPattern;
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        ThingGrid thingGrid = map.thingGrid;
        float score = 0f;
        for (int i = 0; i < num; i++)
        {
            IntVec3 c = pos + radial[i];
            if ((uint)c.x >= (uint)sizeX || (uint)c.z >= (uint)sizeZ) continue;
            bool needLos = true;
            List<Thing> list = thingGrid.ThingsListAtFast(c.z * sizeX + c.x);
            int lCount = list.Count;
            for (int j = 0; j < lCount; j++)
            {
                Thing item = list[j];
                if (item is not IAttackTarget || item == targetThing) continue;
                if (needLos)
                {
                    if (!GenSight.LineOfSight(pos, c, map, skipFirstCell: true)) break;
                    needLos = false;
                }
                float pts = (item == searcherThing) ? 40f : ((item is not Pawn) ? 10f : (item.def.race.Animal ? 7f : 18f));
                score = (!searcherThing.HostileTo(item)) ? (score - pts) : (score + pts * 0.6f);
            }
        }
        return score;
    }

    private static float ComputeShootingTargetScoreFast(IAttackTarget target, Thing targetThing, IAttackTargetSearcher searcher, Thing searcherThing, Verb verb, Map map, int ticksGame)
    {
        IntVec3 tPos = targetThing.Position;
        IntVec3 sPos = searcherThing.Position;
        float score = 60f;
        score -= UnityEngine.Mathf.Min((tPos - sPos).LengthHorizontal, 40f);
        if (target.TargetCurrentlyAimingAt == searcherThing)
        {
            score += 10f;
        }
        if (searcher.LastAttackedTarget == targetThing && ticksGame - searcher.LastAttackTargetTick <= 300)
        {
            score += 40f;
        }
        score -= CoverUtility.CalculateOverallBlockChance(tPos, sPos, map) * 10f;
        if (targetThing is Pawn pawn)
        {
            if (!pawn.IsCombatant()) score -= 50f;
            else if (pawn.DevelopmentalStage.Juvenile()) score -= 25f;
            if (verb.verbProps.ai_TargetHasRangedAttackScoreOffset != 0f && pawn.CurrentEffectiveVerb != null && pawn.CurrentEffectiveVerb.verbProps.Ranged)
            {
                score += verb.verbProps.ai_TargetHasRangedAttackScoreOffset;
            }
            if (pawn.Downed)
            {
                score -= 50f;
            }
        }
        if (verb.verbProps.ai_AvoidFriendlyFireRadius > 0f)
        {
            score += ComputeFriendlyFireBlastOffsetFast(target, searcher, verb, map);
        }
        float coneOffset = 0f;
        if (FriendlyFireConeTargetScoreOffsetPrefix(target, searcher, verb, ref coneOffset))
        {
            coneOffset = _friendlyFireConeVanilla != null ? _friendlyFireConeVanilla(target, searcher, verb) : 0f;
        }
        score += coneOffset;
        return score * target.TargetPriorityFactor;
    }

    private static bool ValidateAttackTargetFast(
        IAttackTarget t,
        Thing thing,
        float distSq,
        IAttackTargetSearcher searcher,
        Thing searcherThing,
        Pawn searcherPawn,
        Faction searcherFac,
        Verse.AI.Group.Lord searcherLord,
        Verb verb,
        Map map,
        FogGrid fogGrid,
        RoofGrid roofGrid,
        TargetScanFlags flags,
        Predicate<Thing> validator,
        float minDistSq,
        IntVec3 locus,
        bool checkLocus,
        float maxLocusDistSq,
        bool canTakeCloserThanMinRange,
        bool onlyTargetMachines,
        bool checkExplosive,
        bool checkFogged,
        bool checkGasLos,
        bool searcherInSmoke,
        Func<IntVec3, bool> losValidator,
        bool checkIgnoreNonCombatant,
        bool needReachable,
        bool canBashDoors,
        bool canBashFences)
    {
        if (t == searcher || thing == null) return false;
        IntVec3 tPos = thing.Position;
        if (minDistSq > 0f && distSq < minDistSq) return false;
        if (!canTakeCloserThanMinRange)
        {
            float minR = verb.verbProps.EffectiveMinRange(thing, searcherThing);
            if (minR > 0f && distSq < minR * minR) return false;
        }
        if (checkLocus)
        {
            int ldx = tPos.x - locus.x;
            int ldz = tPos.z - locus.z;
            if ((float)(ldx * ldx + ldz * ldz) > maxLocusDistSq) return false;
        }

        Pawn tPawn = t as Pawn;
        if (onlyTargetMachines && tPawn != null && tPawn.RaceProps.IsFlesh) return false;
        if ((flags & TargetScanFlags.NeedNonBurning) != TargetScanFlags.None && thing.IsBurning()) return false;

        if (checkFogged)
        {
            if (thing.def.size.x == 1 && thing.def.size.z == 1)
            {
                if (fogGrid.IsFogged(tPos)) return false;
            }
            else
            {
                bool anyUnfogged = false;
                CellRect occ = thing.OccupiedRect();
                for (int z = occ.minZ; z <= occ.maxZ && !anyUnfogged; z++)
                {
                    for (int x = occ.minX; x <= occ.maxX; x++)
                    {
                        if (!fogGrid.IsFogged(new IntVec3(x, 0, z)))
                        {
                            anyUnfogged = true;
                            break;
                        }
                    }
                }
                if (!anyUnfogged) return false;
            }
        }

        if ((flags & TargetScanFlags.NeedNotUnderThickRoof) != TargetScanFlags.None)
        {
            RoofDef roof = roofGrid.RoofAt(tPos);
            if (roof != null && roof.isThickRoof) return false;
        }

        if (!searcherThing.HostileTo(thing)) return false;

        bool needThreat = (flags & TargetScanFlags.NeedThreat) != TargetScanFlags.None;
        bool needAuto = (flags & TargetScanFlags.NeedAutoTargetable) != TargetScanFlags.None;
        if ((needThreat || needAuto) && t.ThreatDisabled(searcher)) return false;

        byte compFlags = (needAuto || checkExplosive) ? GetCombatCompFlags(thing) : (byte)0;
        if (needAuto && !IsAutoTargetableFast(t, thing, compFlags)) return false;
        if ((flags & TargetScanFlags.NeedActiveThreat) != TargetScanFlags.None && !GenHostility.IsActiveThreatTo(t, searcherFac)) return false;

        if (checkExplosive && (compFlags & 1) != 0)
        {
            CompExplosive compExp = thing.TryGetComp<CompExplosive>();
            if (compExp != null && compExp.wickStarted) return false;
        }

        if (searcherLord != null && !searcherLord.LordJob.ValidateAttackTarget(searcherPawn, thing)) return false;

        if (checkIgnoreNonCombatant && tPawn != null && !tPawn.IsCombatant())
        {
            if ((flags & TargetScanFlags.IgnoreNonCombatants) != TargetScanFlags.None) return false;
            if (!GenSight.LineOfSightToThing(searcherThing.Position, tPawn, map)) return false;
        }

        if (validator != null && !validator(thing)) return false;

        if ((flags & TargetScanFlags.NeedLOSToAll) != TargetScanFlags.None)
        {
            if (checkGasLos && (searcherInSmoke || map.gasGrid.DensityAt(tPos, GasType.BlindSmoke) > 0))
            {
                return false;
            }
            if (!AttackTargetFinder.CanSee(searcherThing, thing, losValidator))
            {
                if (tPawn != null)
                {
                    if ((flags & TargetScanFlags.NeedLOSToPawns) != TargetScanFlags.None) return false;
                }
                else if ((flags & TargetScanFlags.NeedLOSToNonPawns) != TargetScanFlags.None)
                {
                    return false;
                }
            }
        }

        if (needReachable && !CanReachAttackTargetFast(searcherThing, searcherPawn, thing, map, canBashDoors, canBashFences))
        {
            return false;
        }

        return true;
    }

    public static bool BestAttackTargetPrefix(
        IAttackTargetSearcher searcher,
        TargetScanFlags flags,
        Predicate<Thing> validator,
        float minDist,
        float maxDist,
        IntVec3 locus,
        float maxTravelRadiusFromLocus,
        bool canBashDoors,
        bool canTakeTargetsCloserThanEffectiveMinRange,
        bool canBashFences,
        bool onlyRanged,
        ref IAttackTarget __result,
        out (Thing prevSearcher, float prevMaxDistSq) __state)
    {
        __state = (_tBestTargetSearcher, _tBestTargetMaxDistSq);
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableCombatTargetCaching ||
            ModCompatibility.MultiFloorSingleMapActive ||
            searcher == null)
        {
            return true;
        }

        Thing searcherThing = searcher.Thing;
        if (searcherThing == null || !searcherThing.Spawned || searcherThing.Map == null)
        {
            return true;
        }

        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }

        // HIGH-5: Yield BEFORE spatial early-out whenever any external combat mod patches BestAttackTarget / CanSee / ShouldIgnoreNoncombatant / FriendlyFireCone / GetShootingTargetScore!
        if (_extBestAttackTargetFull)
        {
            return true;
        }

        if (maxDist < 500f)
        {
            _tBestTargetSearcher = searcherThing;
            _tBestTargetMaxDistSq = maxDist * maxDist + 0.01f;
        }

        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }

        Map map = searcherThing.Map;
        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
        Pawn searcherPawn = searcher as Pawn;
        Faction fac = searcherThing.Faction;

        // 1. O(1) spatial bounding-box early-out for short-range scans (player & raiders)
        if (maxDist < 500f && data != null && data.PreparedTick == ticksGame)
        {
            bool specialAggro = searcherPawn != null &&
                (searcherPawn.InAggroMentalState ||
                 PrisonBreakUtility.IsPrisonBreaking(searcherPawn) ||
                 (ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(searcherPawn)));

            if (!specialAggro)
            {
                if (fac == Faction.OfPlayer)
                {
                    if (data.PlayerHasZeroHostiles)
                    {
                        __result = null;
                        return false;
                    }
                    int pad = (int)Math.Ceiling(maxDist) + 2;
                    IntVec3 pos = searcherThing.Position;
                    if (pos.x < data.HostileMinX - pad || pos.x > data.HostileMaxX + pad ||
                        pos.z < data.HostileMinZ - pad || pos.z > data.HostileMaxZ + pad)
                    {
                        __result = null;
                        return false;
                    }
                    int hCount = data.PlayerHostileCount;
                    if (hCount >= 0)
                    {
                        float maxAllowedSq = (maxDist + 1.5f) * (maxDist + 1.5f);
                        MapSpatialCache.HostileEntry[] hArr = data.PlayerHostiles;
                        bool anyInDist = false;
                        for (int i = 0; i < hCount; i++)
                        {
                            if ((hArr[i].Pos - pos).LengthHorizontalSquared <= maxAllowedSq)
                            {
                                anyInDist = true;
                                break;
                            }
                        }
                        if (!anyInDist)
                        {
                            __result = null;
                            return false;
                        }
                    }
                }
                else if (fac != null && maxDist < 65f && fac.HostileTo(Faction.OfPlayer) &&
                         data.PlayerHostileCount >= 0 &&
                         !data.HasMultipleNonPlayerFactions && data.SingleNonPlayerFaction == fac)
                {
                    AttackTargetsCache atc = map.attackTargetsCache;
                    if (atc != null && AttackCacheAggroPawns(atc).Count == 0 && AttackCacheFactionless(atc).Count == 0 && map.listerBuildings.allBuildingsNonColonist.Count == 0)
                    {
                        if (!data.HasAnyPlayerTargets)
                        {
                            __result = null;
                            return false;
                        }
                        int pad = (int)Math.Ceiling(maxDist) + 2;
                        IntVec3 pos = searcherThing.Position;
                        if (pos.x < data.ColonistMinX - pad || pos.x > data.ColonistMaxX + pad ||
                            pos.z < data.ColonistMinZ - pad || pos.z > data.ColonistMaxZ + pad)
                        {
                            __result = null;
                            return false;
                        }
                    }
                }
            }
        }

        // 2. Full zero-allocation single-pass Ranged BestAttackTarget (eliminates 4-6 closures/call, duplicate innerValidator/CanSee/CanReach/CanHitTargetFrom & out-of-range scans!)
        if (_tBestTargetFastDepth > 0)
        {
            return true;
        }

        Verb verb = searcher.CurrentEffectiveVerb;
        if (verb == null)
        {
            return true; // Let vanilla log the exact error
        }

        bool isRangedBranch = (!verb.verbProps.IsMeleeAttack || onlyRanged) && (searcherPawn == null || !searcherPawn.InAggroMentalState);
        if (!isRangedBranch)
        {
            return ExecuteZeroAllocMeleeBestAttackTarget(
                searcher, searcherThing, searcherPawn, fac, verb, map, data, ticksGame,
                flags, validator, minDist, maxDist, locus, maxTravelRadiusFromLocus,
                canBashDoors, canTakeTargetsCloserThanEffectiveMinRange, canBashFences,
                ref __result);
        }

        _tBestTargetFastDepth++;
        try
        {
            List<IAttackTarget> rawPotential = map.attackTargetsCache.GetPotentialTargetsFor(searcher);
            int rawCount = rawPotential.Count;
            if (rawCount == 0)
            {
                __result = null;
                return false;
            }

            List<IAttackTarget> candidates = _tBestPotentialTargets ??= new List<IAttackTarget>(256);
            candidates.Clear();
            for (int i = 0; i < rawCount; i++)
            {
                candidates.Add(rawPotential[i]);
            }

            bool onlyTargetMachines = verb.IsEMP();
            float minDistSq = minDist * minDist;
            float maxDistSq = maxDist >= 9999f ? float.MaxValue : (maxDist * maxDist);
            float effRange = verb.EffectiveRange;
            float maxLocusDist = maxTravelRadiusFromLocus + effRange;
            float maxLocusDistSq = maxLocusDist * maxLocusDist;
            bool checkLocus = maxTravelRadiusFromLocus < 9999f;

            bool hasGas = data == null || data.PreparedTick != ticksGame || data.HasActiveGas || (map.gasGrid != null && map.gasGrid.CalculateGasEffects);
            bool checkGasLos = hasGas &&
                               (flags & TargetScanFlags.LOSBlockableByGas) != TargetScanFlags.None &&
                               (verb.EquipmentSource == null || !verb.EquipmentSource.TryGetComp<CompUniqueWeapon>(out CompUniqueWeapon uw) || !uw.IgnoreAccuracyMaluses);
            Func<IntVec3, bool> losValidator = null;
            bool searcherInSmoke = false;
            if (checkGasLos)
            {
                if (data != null)
                {
                    losValidator = data.BlindSmokeLosValidator ??= (IntVec3 c) => !c.AnyGas(map, GasType.BlindSmoke);
                }
                else
                {
                    losValidator = (IntVec3 c) => !c.AnyGas(map, GasType.BlindSmoke);
                }
                searcherInSmoke = map.gasGrid.DensityAt(searcherThing.Position, GasType.BlindSmoke) > 0;
            }

            IntVec3 sPos = searcherThing.Position;
            int searcherSizePad = (searcherThing.def.size.x == 1 && searcherThing.def.size.z == 1)
                ? 0
                : Math.Max(searcherThing.def.size.x, searcherThing.def.size.z);
            float baseShootRange = effRange < 1.5f ? 2.5f : effRange;
            float baseShootRangeSq = (baseShootRange + searcherSizePad + 0.01f) * (baseShootRange + searcherSizePad + 0.01f);

            bool needReachable = (flags & TargetScanFlags.NeedReachable) != TargetScanFlags.None;
            bool needReachIfCantHit = (flags & TargetScanFlags.NeedReachableIfCantHitFromMyPos) != TargetScanFlags.None;
            bool checkExplosive = searcherThing.def.race != null && (int)searcherThing.def.race.intelligence >= 2;
            bool checkFogged = (searcherPawn != null && searcherPawn.IsColonist) || fac == Faction.OfPlayer;
            Verse.AI.Group.Lord searcherLord = searcherPawn?.GetLord();
            FogGrid fogGrid = map.fogGrid;
            RoofGrid roofGrid = map.roofGrid;

            // Pass 1: Check ONLY targets within weapon shooting range — validate, test CanHitTargetFrom, and score in ONE single pass!
            List<IAttackTarget> shootTargets = _tBestShootableTargets ??= new List<IAttackTarget>(32);
            List<float> shootScores = _tBestShootableScores ??= new List<float>(32);
            shootTargets.Clear();
            shootScores.Clear();
            float bestScore = 0f;
            IAttackTarget bestScoreTarget = null;

            ulong[] sortKeys = _tBestDistSortKeys;
            if (sortKeys == null || sortKeys.Length < rawCount)
            {
                sortKeys = _tBestDistSortKeys = new ulong[Math.Max(rawCount * 2, 256)];
            }
            int pass2Count = 0;

            for (int i = 0; i < rawCount; i++)
            {
                IAttackTarget t = candidates[i];
                if (t == searcher) continue;
                Thing thing = t.Thing;
                if (thing == null) continue;
                IntVec3 tPos = thing.Position;
                int dx = tPos.x - sPos.x;
                int dz = tPos.z - sPos.z;
                int distSqInt = dx * dx + dz * dz;
                float distSq = (float)distSqInt;
                if (distSq > maxDistSq) continue;

                float rangeLimSq = (thing.def.size.x == 1 && thing.def.size.z == 1)
                    ? baseShootRangeSq
                    : (baseShootRange + searcherSizePad + Math.Max(thing.def.size.x, thing.def.size.z) + 1f) *
                      (baseShootRange + searcherSizePad + Math.Max(thing.def.size.x, thing.def.size.z) + 1f);

                if (distSq <= rangeLimSq)
                {
                    if (ValidateAttackTargetFast(
                            t, thing, distSq, searcher, searcherThing, searcherPawn, fac, searcherLord,
                            verb, map, fogGrid, roofGrid, flags, validator, minDistSq, locus, checkLocus,
                            maxLocusDistSq, canTakeTargetsCloserThanEffectiveMinRange, onlyTargetMachines,
                            checkExplosive, checkFogged, checkGasLos, searcherInSmoke, losValidator,
                            checkIgnoreNonCombatant: true, needReachable, canBashDoors, canBashFences))
                    {
                        if (verb.CanHitTargetFrom(sPos, thing))
                        {
                            float score = ComputeShootingTargetScoreFast(t, thing, searcher, searcherThing, verb, map, ticksGame);
                            shootTargets.Add(t);
                            shootScores.Add(score);
                            if (bestScoreTarget == null || score > bestScore)
                            {
                                bestScoreTarget = t;
                                bestScore = score;
                            }
                        }
                        else if (shootTargets.Count == 0)
                        {
                            // Valid target in range that we cannot shoot from current pos -> candidate for Pass 2 (mark high bit = already validated!)
                            sortKeys[pass2Count++] = ((ulong)(uint)distSqInt << 20) | 0x80000UL | (uint)i;
                        }
                    }
                }
                else if (shootTargets.Count == 0)
                {
                    // Out of shooting range -> defer full validation to Pass 2 only if no shootable target exists!
                    sortKeys[pass2Count++] = ((ulong)(uint)distSqInt << 20) | (uint)i;
                }
            }

            int shootCount = shootTargets.Count;
            if (shootCount > 0)
            {
                if (bestScore < 1f || shootCount == 1)
                {
                    __result = bestScoreTarget;
                }
                else
                {
                    float cutoff = bestScore - 30f;
                    float totalWeight = 0f;
                    for (int i = 0; i < shootCount; i++)
                    {
                        float s = shootScores[i];
                        if (s >= cutoff)
                        {
                            totalWeight += UnityEngine.Mathf.InverseLerp(cutoff, bestScore, s);
                        }
                    }
                    if (totalWeight <= 0f)
                    {
                        __result = bestScoreTarget;
                    }
                    else
                    {
                        float pick = Rand.Value * totalWeight;
                        float acc = 0f;
                        IAttackTarget chosen = bestScoreTarget;
                        for (int i = 0; i < shootCount; i++)
                        {
                            float s = shootScores[i];
                            if (s >= cutoff)
                            {
                                float w = UnityEngine.Mathf.InverseLerp(cutoff, bestScore, s);
                                if (w > 0f)
                                {
                                    acc += w;
                                    if (acc >= pick)
                                    {
                                        chosen = shootTargets[i];
                                        break;
                                    }
                                }
                            }
                        }
                        __result = chosen;
                    }
                }
                shootTargets.Clear();
                shootScores.Clear();
                candidates.Clear();
                return false;
            }

            // Pass 2: Zero shootable targets from current position -> exact closest valid target with ascending distance sort & O(1) early stop!
            if (pass2Count == 0)
            {
                __result = null;
                candidates.Clear();
                return false;
            }

            Array.Sort(sortKeys, 0, pass2Count);
            IAttackTarget closest = null;
            bool extraReachCheck = needReachIfCantHit && !needReachable;

            for (int k = 0; k < pass2Count; k++)
            {
                ulong packed = sortKeys[k];
                int origIdx = (int)(packed & 0x7FFFFUL);
                bool alreadyValidated = (packed & 0x80000UL) != 0UL;
                IAttackTarget t = candidates[origIdx];
                Thing thing = t.Thing;
                if (alreadyValidated)
                {
                    if (!extraReachCheck || CanReachAttackTargetFast(searcherThing, searcherPawn, thing, map, canBashDoors, canBashFences))
                    {
                        closest = t;
                        break;
                    }
                }
                else
                {
                    float distSq = (float)(packed >> 20);
                    if (ValidateAttackTargetFast(
                            t, thing, distSq, searcher, searcherThing, searcherPawn, fac, searcherLord,
                            verb, map, fogGrid, roofGrid, flags, validator, minDistSq, locus, checkLocus,
                            maxLocusDistSq, canTakeTargetsCloserThanEffectiveMinRange, onlyTargetMachines,
                            checkExplosive, checkFogged, checkGasLos, searcherInSmoke, losValidator,
                            checkIgnoreNonCombatant: true, needReachable || extraReachCheck, canBashDoors, canBashFences))
                    {
                        closest = t;
                        break;
                    }
                }
            }

            candidates.Clear();
            __result = closest;
            return false;
        }
        finally
        {
            _tBestTargetFastDepth--;
        }
    }

    private static bool ValidateMeleeTargetCore(ref MeleeTargetSearchContext ctx, IAttackTarget t, Thing thing)
    {
        if (t == ctx.Searcher || thing == null) return false;
        if (!ctx.SearcherThing.HostileTo(thing)) return false;

        IntVec3 tPos = thing.Position;
        if (ctx.HasDutyRadius)
        {
            int ddx = tPos.x - ctx.DutyFocus.x;
            int ddz = tPos.z - ctx.DutyFocus.z;
            if ((float)(ddx * ddx + ddz * ddz) > ctx.DutyRadiusSq) return false;
        }

        int dx = tPos.x - ctx.SearcherPos.x;
        int dz = tPos.z - ctx.SearcherPos.z;
        float distSq = (float)(dx * dx + dz * dz);

        return ValidateAttackTargetFast(
            t, thing, distSq, ctx.Searcher, ctx.SearcherThing, ctx.SearcherPawn, ctx.SearcherFac, ctx.SearcherLord,
            ctx.Verb, ctx.Map, ctx.FogGrid, ctx.RoofGrid, ctx.Flags, ctx.Validator, ctx.MinDistSq, ctx.Locus, ctx.CheckLocus,
            ctx.MaxLocusDistSq, ctx.CanTakeCloserThanMinRange, ctx.OnlyTargetMachines,
            ctx.CheckExplosive, ctx.CheckFogged, ctx.CheckGasLos, ctx.SearcherInSmoke, ctx.LosValidator,
            checkIgnoreNonCombatant: true, needReachable: false, ctx.CanBashDoors, ctx.CanBashFences);
    }

    private static bool MeleeClosestValidatorCore(Thing x)
    {
        if (x is not IAttackTarget t) return false;
        return ValidateMeleeTargetCore(ref _tMeleeCtx, t, x);
    }

    private static bool MeleeFloodPassCheckCore(IntVec3 x)
    {
        ref MeleeTargetSearchContext ctx = ref _tMeleeCtx;
        int dx = x.x - ctx.SearcherPos.x;
        int dz = x.z - ctx.SearcherPos.z;
        if ((float)(dx * dx + dz * dz) > ctx.MaxMeleeDistSq) return false;
        if (!x.WalkableBy(ctx.Map, ctx.SearcherPawn)) return false;

        int cellIdx = ctx.CellIndices.CellToIndex(x);
        Building edifice = ctx.Map.edificeGrid[cellIdx];
        if (edifice != null)
        {
            if (!ctx.CanBashDoors && edifice is Building_Door door && !door.CanPhysicallyPass(ctx.SearcherPawn))
            {
                return false;
            }
            if (!ctx.CanBashFences && edifice.def.IsFence && ctx.SearcherPawn.FenceBlocked)
            {
                return false;
            }
        }
        if ((ctx.MapData == null || (uint)cellIdx >= (uint)ctx.MapData.PawnCountPerCell.Length || ctx.MapData.PawnCountPerCell[cellIdx] != 0) &&
            PawnUtility.AnyPawnBlockingPathAt(x, ctx.SearcherPawn, actAsIfHadCollideWithPawnsJob: true))
        {
            return false;
        }
        return true;
    }

    private static bool MeleeFloodProcessorCore(IntVec3 x)
    {
        ref MeleeTargetSearchContext ctx = ref _tMeleeCtx;
        Map map = ctx.Map;
        Pawn searcherPawn = ctx.SearcherPawn;
        IntVec3[] adj = GenAdj.AdjacentCells;
        int sx = ctx.MapSizeX;
        int sz = ctx.MapSizeZ;
        CellIndices ci = ctx.CellIndices;
        ThingGrid tg = map.thingGrid;

        for (int i = 0; i < 8; i++)
        {
            IntVec3 c = x + adj[i];
            if ((uint)c.x >= (uint)sx || (uint)c.z >= (uint)sz) continue;
            if (!ReachabilityImmediate.CanReachImmediate(x, c, map, PathEndMode.Touch, searcherPawn)) continue;

            List<Thing> things = tg.ThingsListAtFast(ci.CellToIndex(c));
            int tCount = things.Count;
            for (int j = 0; j < tCount; j++)
            {
                Thing thing = things[j];
                if (thing is IAttackTarget at &&
                    ValidateMeleeTargetCore(ref ctx, at, thing) &&
                    ReachabilityImmediate.CanReachImmediate(c, thing, map, PathEndMode.Touch, searcherPawn) &&
                    (searcherPawn.CanReachImmediate(thing, PathEndMode.Touch) || map.attackTargetReservationManager.CanReserve(searcherPawn, at)))
                {
                    ctx.FloodResult = at;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool ExecuteZeroAllocMeleeBestAttackTarget(
        IAttackTargetSearcher searcher,
        Thing searcherThing,
        Pawn searcherPawn,
        Faction fac,
        Verb verb,
        Map map,
        MapSpatialCache.MapData data,
        int ticksGame,
        TargetScanFlags flags,
        Predicate<Thing> validator,
        float minDist,
        float maxDist,
        IntVec3 locus,
        float maxTravelRadiusFromLocus,
        bool canBashDoors,
        bool canTakeTargetsCloserThanEffectiveMinRange,
        bool canBashFences,
        ref IAttackTarget __result)
    {
        if (searcherPawn == null) return true;

        _tBestTargetFastDepth++;
        MeleeTargetSearchContext prevCtx = _tMeleeCtx;
        try
        {
            bool hasGas = data == null || data.PreparedTick != ticksGame || data.HasActiveGas || (map.gasGrid != null && map.gasGrid.CalculateGasEffects);
            bool checkGasLos = hasGas &&
                               (flags & TargetScanFlags.LOSBlockableByGas) != TargetScanFlags.None &&
                               (verb.EquipmentSource == null || !verb.EquipmentSource.TryGetComp<CompUniqueWeapon>(out CompUniqueWeapon uw) || !uw.IgnoreAccuracyMaluses);
            Func<IntVec3, bool> losValidator = null;
            bool searcherInSmoke = false;
            if (checkGasLos)
            {
                losValidator = data != null
                    ? (data.BlindSmokeLosValidator ??= (IntVec3 c) => !c.AnyGas(map, GasType.BlindSmoke))
                    : (IntVec3 c) => !c.AnyGas(map, GasType.BlindSmoke);
                searcherInSmoke = map.gasGrid.DensityAt(searcherThing.Position, GasType.BlindSmoke) > 0;
            }

            float effRange = verb.EffectiveRange;
            float maxLocusDist = maxTravelRadiusFromLocus + effRange;
            PawnDuty duty = searcherPawn.mindState?.duty;
            bool hasDutyRadius = duty != null && duty.radius > 0f && !searcherPawn.InMentalState;
            float maxMeleeDist = UnityEngine.Mathf.Min(maxDist, 30f);

            _tMeleeCtx = new MeleeTargetSearchContext
            {
                Searcher = searcher,
                SearcherThing = searcherThing,
                SearcherPawn = searcherPawn,
                SearcherFac = fac,
                SearcherLord = searcherPawn.GetLord(),
                Verb = verb,
                Map = map,
                MapData = (data != null && data.PreparedTick == ticksGame) ? data : null,
                FogGrid = map.fogGrid,
                RoofGrid = map.roofGrid,
                CellIndices = map.cellIndices,
                SearcherPos = searcherThing.Position,
                MapSizeX = map.Size.x,
                MapSizeZ = map.Size.z,
                Flags = flags,
                Validator = validator,
                MinDistSq = minDist * minDist,
                Locus = locus,
                CheckLocus = maxTravelRadiusFromLocus < 9999f,
                MaxLocusDistSq = maxLocusDist * maxLocusDist,
                CanTakeCloserThanMinRange = canTakeTargetsCloserThanEffectiveMinRange,
                OnlyTargetMachines = verb.IsEMP(),
                CheckExplosive = searcherThing.def.race != null && (int)searcherThing.def.race.intelligence >= 2,
                CheckFogged = searcherPawn.IsColonist || fac == Faction.OfPlayer,
                CheckGasLos = checkGasLos,
                SearcherInSmoke = searcherInSmoke,
                LosValidator = losValidator,
                CanBashDoors = canBashDoors,
                CanBashFences = canBashFences,
                HasDutyRadius = hasDutyRadius,
                DutyFocus = hasDutyRadius ? duty.focus.Cell : default,
                DutyRadiusSq = hasDutyRadius ? (duty.radius * duty.radius) : 0f,
                MaxMeleeDistSq = maxMeleeDist * maxMeleeDist,
                FloodResult = null
            };

            IAttackTarget attackTarget2 = (IAttackTarget)GenClosest.ClosestThingReachable(
                searcherThing.Position,
                map,
                ThingRequest.ForGroup(ThingRequestGroup.AttackTarget),
                PathEndMode.Touch,
                TraverseParms.For(searcherPawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors, alwaysUseAvoidGrid: false, canBashFences),
                maxDist,
                _meleeClosestValidator,
                null,
                0,
                (maxDist > 800f) ? (-1) : 40);

            if (attackTarget2 != null && PawnUtility.ShouldCollideWithPawns(searcherPawn))
            {
                // When ClosestThingReachable searched all regions (maxDist > 800f), attackTarget2 is provably the globally closest reachable valid target.
                // If even attackTarget2 is > (maxMeleeDist + 16) tiles away, no valid target (even huge multi-tile structures) can exist within 30 tiles!
                float target2DistSq = (searcherPawn.Position - attackTarget2.Thing.Position).LengthHorizontalSquared;
                float skipFloodThresh = maxMeleeDist + 16f;
                if (maxDist <= 800f || target2DistSq <= skipFloodThresh * skipFloodThresh)
                {
                    _tMeleeCtx.FloodResult = null;
                    map.floodFiller.FloodFill(searcherPawn.Position, _meleeFloodPassCheck, _meleeFloodProcessor, int.MaxValue, rememberParents: false, null);
                    IAttackTarget attackTarget3 = _tMeleeCtx.FloodResult;
                    if (attackTarget3 != null)
                    {
                        float d2 = UnityEngine.Mathf.Sqrt(target2DistSq);
                        float d3 = (searcherPawn.Position - attackTarget3.Thing.Position).LengthHorizontal;
                        if (UnityEngine.Mathf.Abs(d2 - d3) < 50f)
                        {
                            attackTarget2 = attackTarget3;
                        }
                    }
                }
            }

            __result = attackTarget2;
            return false;
        }
        finally
        {
            _tMeleeCtx = prevCtx;
            _tBestTargetFastDepth--;
        }
    }

    public static void BestAttackTargetFinalizer((Thing prevSearcher, float prevMaxDistSq) __state)
    {
        _tBestTargetSearcher = __state.prevSearcher;
        _tBestTargetMaxDistSq = __state.prevMaxDistSq;
    }

    public static void BumpWorkEpoch()
    {
        _workEpoch++;
        if (_workEpoch <= 0) _workEpoch = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasActiveInternalRebellionLord(Map map)
    {
        List<Verse.AI.Group.Lord> lords = map?.lordManager?.lords;
        if (lords == null || lords.Count == 0) return false;
        bool checkSlave = ModsConfig.IdeologyActive;
        for (int i = 0; i < lords.Count; i++)
        {
            Verse.AI.Group.LordJob job = lords[i]?.LordJob;
            if (job is LordJob_PrisonBreak || (checkSlave && job is LordJob_SlaveRebellion))
            {
                return true;
            }
        }
        return false;
    }

    internal static void PopulatePlayerHostilesForTick(Map map, MapSpatialCache.MapData data)
    {
        Faction player = Faction.OfPlayerSilentFail;
        AttackTargetsCache atc = map?.attackTargetsCache;
        if (player == null || atc == null)
        {
            data.PlayerHasZeroHostiles = false;
            data.HasActiveThreatToPlayer = false;
            data.PlayerHostileCount = 0;
            return;
        }

        HashSet<IAttackTarget> facHostiles = atc.TargetsHostileToFaction(player);
        HashSet<Pawn> aggro = AttackCacheAggroPawns(atc);
        HashSet<Pawn> factionless = AttackCacheFactionless(atc);
        List<Verse.AI.Group.Lord> lords = map.lordManager?.lords;
        bool checkSlave = ModsConfig.IdeologyActive;
        int rebellionPawnCap = 0;
        if (lords != null && lords.Count > 0)
        {
            for (int i = 0; i < lords.Count; i++)
            {
                Verse.AI.Group.Lord lord = lords[i];
                Verse.AI.Group.LordJob job = lord?.LordJob;
                if (job is LordJob_PrisonBreak || (checkSlave && job is LordJob_SlaveRebellion))
                {
                    rebellionPawnCap += lord.ownedPawns?.Count ?? 0;
                }
            }
        }
        int maxPossible = facHostiles.Count + aggro.Count + factionless.Count + rebellionPawnCap;
        if (maxPossible == 0)
        {
            data.PlayerHasZeroHostiles = true;
            data.HasActiveThreatToPlayer = false;
            data.PlayerHostileCount = 0;
            data.HostileMinX = int.MaxValue;
            data.HostileMaxX = int.MinValue;
            data.HostileMinZ = int.MaxValue;
            data.HostileMaxZ = int.MinValue;
            return;
        }

        data.PlayerHasZeroHostiles = false;
        if (data.PlayerHostiles.Length < maxPossible)
        {
            data.PlayerHostiles = new MapSpatialCache.HostileEntry[Math.Max(maxPossible * 2, 128)];
        }

        MapSpatialCache.HostileEntry[] arr = data.PlayerHostiles;
        int n = 0;
        int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
        bool anyActiveThreat = false;

        foreach (IAttackTarget t in facHostiles)
        {
            Thing th = t?.Thing;
            if (th == null || !th.Spawned) continue;
            if (!anyActiveThreat && GenHostility.IsActiveThreatToPlayer(t))
            {
                anyActiveThreat = true;
            }
            IntVec3 p = th.Position;
            if (p.x < minX) minX = p.x;
            if (p.x > maxX) maxX = p.x;
            if (p.z < minZ) minZ = p.z;
            if (p.z > maxZ) maxZ = p.z;
            arr[n++] = new MapSpatialCache.HostileEntry { Pos = p, Thing = th };
        }
        foreach (Pawn pwn in aggro)
        {
            if (pwn == null || !pwn.Spawned) continue;
            if (!anyActiveThreat && GenHostility.IsActiveThreatToPlayer(pwn))
            {
                anyActiveThreat = true;
            }
            IntVec3 p = pwn.Position;
            if (p.x < minX) minX = p.x;
            if (p.x > maxX) maxX = p.x;
            if (p.z < minZ) minZ = p.z;
            if (p.z > maxZ) maxZ = p.z;
            arr[n++] = new MapSpatialCache.HostileEntry { Pos = p, Thing = pwn };
        }
        foreach (Pawn pwn in factionless)
        {
            if (pwn == null || !pwn.Spawned) continue;
            if (!anyActiveThreat && GenHostility.IsActiveThreatToPlayer(pwn))
            {
                anyActiveThreat = true;
            }
            IntVec3 p = pwn.Position;
            if (p.x < minX) minX = p.x;
            if (p.x > maxX) maxX = p.x;
            if (p.z < minZ) minZ = p.z;
            if (p.z > maxZ) maxZ = p.z;
            arr[n++] = new MapSpatialCache.HostileEntry { Pos = p, Thing = pwn };
        }
        if (rebellionPawnCap > 0 && lords != null)
        {
            for (int l = 0; l < lords.Count; l++)
            {
                Verse.AI.Group.Lord lord = lords[l];
                Verse.AI.Group.LordJob job = lord?.LordJob;
                if (job is not LordJob_PrisonBreak && !(checkSlave && job is LordJob_SlaveRebellion)) continue;
                List<Pawn> owned = lord.ownedPawns;
                if (owned == null) continue;
                for (int i = 0; i < owned.Count; i++)
                {
                    Pawn pwn = owned[i];
                    if (pwn == null || !pwn.Spawned || pwn.Map != map || facHostiles.Contains(pwn) || aggro.Contains(pwn) || factionless.Contains(pwn)) continue;
                    if (!anyActiveThreat && GenHostility.IsActiveThreatToPlayer(pwn))
                    {
                        anyActiveThreat = true;
                    }
                    IntVec3 p = pwn.Position;
                    if (p.x < minX) minX = p.x;
                    if (p.x > maxX) maxX = p.x;
                    if (p.z < minZ) minZ = p.z;
                    if (p.z > maxZ) maxZ = p.z;
                    arr[n++] = new MapSpatialCache.HostileEntry { Pos = p, Thing = pwn };
                }
            }
        }

        data.PlayerHostileCount = n;
        data.HasActiveThreatToPlayer = anyActiveThreat;
        if (n == 0)
        {
            data.PlayerHasZeroHostiles = true;
            data.HostileMinX = int.MaxValue;
            data.HostileMaxX = int.MinValue;
            data.HostileMinZ = int.MaxValue;
            data.HostileMaxZ = int.MinValue;
        }
        else
        {
            data.HostileMinX = minX;
            data.HostileMaxX = maxX;
            data.HostileMinZ = minZ;
            data.HostileMaxZ = maxZ;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvalidateHostileSnapshot(MapSpatialCache.MapData data, bool invalidateHostiles, bool invalidatePlayer)
    {
        if (invalidateHostiles)
        {
            data.PlayerHasZeroHostiles = false;
            data.HasActiveThreatToPlayer = true;
            data.PlayerHostileCount = -1;
            data.HostileMinX = -1000000000;
            data.HostileMaxX = 1000000000;
            data.HostileMinZ = -1000000000;
            data.HostileMaxZ = 1000000000;
        }
        if (invalidatePlayer)
        {
            data.HasAnyPlayerTargets = true;
            data.ColonistMinX = -1000000000;
            data.ColonistMaxX = 1000000000;
            data.ColonistMinZ = -1000000000;
            data.ColonistMaxZ = 1000000000;
        }
        data.HostileEpoch++;
        if (data.HostileEpoch <= 0) data.HostileEpoch = 1;
    }

    public static void OnAttackTargetsCacheTargetMutated(AttackTargetsCache __instance, IAttackTarget __0)
    {
        if (__instance == null) return;
        Map map = FieldAccess.AttackTargetsCacheMap(__instance);
        if (map == null) return;
        MapSpatialCache.MapData data = MapSpatialCache.GetIfPresent(map);
        if (data == null) return;

        Thing th = __0?.Thing;
        if (th == null)
        {
            InvalidateHostileSnapshot(data, invalidateHostiles: true, invalidatePlayer: true);
            return;
        }
        Faction player = Faction.OfPlayerSilentFail;
        bool affectsHostiles = player == null ||
                               th.HostileTo(player) ||
                               (th is Pawn tp && (tp.InAggroMentalState ||
                                                  (tp.Faction == null && tp.RaceProps.Humanlike) ||
                                                  tp.kindDef.hostileToAll));
        bool affectsPlayer = player != null && th.Faction == player;
        if (affectsHostiles || affectsPlayer)
        {
            InvalidateHostileSnapshot(data, affectsHostiles, affectsPlayer);
        }
    }

    public static void OnAttackTargetsCacheHostilityChanged(AttackTargetsCache __instance)
    {
        if (__instance == null) return;
        Map map = FieldAccess.AttackTargetsCacheMap(__instance);
        if (map == null) return;
        MapSpatialCache.MapData data = MapSpatialCache.GetIfPresent(map);
        if (data == null) return;

        // MEDIUM-1: Faction hostility change can immediately make any faction hostile/friendly mid-tick!
        InvalidateHostileSnapshot(data, invalidateHostiles: true, invalidatePlayer: true);
    }

    public static bool FindOxygenTryGiveJobPrefix(Pawn pawn, ref Job __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extFindOxygen || pawn?.Map == null) return true;
        if (!ModsConfig.OdysseyActive ||
            HediffDefOf.VacuumExposure == null ||
            pawn.health?.hediffSet == null ||
            !pawn.health.hediffSet.TryGetHediff(HediffDefOf.VacuumExposure, out Hediff hd) ||
            hd == null ||
            hd.CurStageIndex < 1)
        {
            __result = null;
            return false;
        }
        return true;
    }

    public static bool GravshipTryGiveJobPrefix(Pawn pawn, ref Job __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extGravship || pawn?.Map == null) return true;
        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(pawn.Map);
        if (data != null && FieldAccess.TryGetPlayingTicks(out int ticksGame) && data.PreparedTick == ticksGame && !data.HasActiveGravEngineOrders)
        {
            __result = null;
            return false;
        }
        return true;
    }

    public static bool AnimalFleeTryGiveJobPrefix(Pawn pawn, ref Job __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extAnimalFlee || pawn?.Map == null) return true;
        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(pawn.Map);
        if (data == null || !FieldAccess.TryGetPlayingTicks(out int ticksGame) || data.PreparedTick != ticksGame) return true;

        if (pawn.Faction == null)
        {
            if (!data.HasAlwaysFlee && data.FireCount < 60)
            {
                __result = null;
                return false;
            }
        }
        else if (pawn.Faction == Faction.OfPlayer && !pawn.InAggroMentalState)
        {
            if (!data.HasAlwaysFlee)
            {
                if (data.PlayerHasZeroHostiles)
                {
                    __result = null;
                    return false;
                }
                IntVec3 pos = pawn.Position;
                if (pos.x < data.HostileMinX - 18 || pos.x > data.HostileMaxX + 18 ||
                    pos.z < data.HostileMinZ - 18 || pos.z > data.HostileMaxZ + 18)
                {
                    __result = null;
                    return false;
                }
            }
        }
        return true;
    }

    public static bool ShouldStartFleeingPrefix(Pawn pawn, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableCombatTargetCaching || ModCompatibility.MultiFloorSingleMapActive || _extShouldStartFleeing || pawn?.Map == null)
        {
            return true;
        }

        Map map = pawn.Map;
        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
        bool mapPrepared = data != null && FieldAccess.TryGetPlayingTicks(out int ticksGame) && data.PreparedTick == ticksGame;

        if (!mapPrepared || data.HasAlwaysFlee)
        {
            List<Thing> alwaysFlee = map.listerThings.ThingsInGroup(ThingRequestGroup.AlwaysFlee);
            for (int i = 0; i < alwaysFlee.Count; i++)
            {
                if (FleeUtility.ShouldFleeFrom(alwaysFlee[i], pawn, checkDistance: true, checkLOS: false))
                {
                    __result = true;
                    return false;
                }
            }
        }

        if (mapPrepared &&
            pawn.Faction == Faction.OfPlayer &&
            !pawn.InMentalState &&
            !PrisonBreakUtility.IsPrisonBreaking(pawn) &&
            (!ModsConfig.IdeologyActive || !SlaveRebellionUtility.IsRebelling(pawn)))
        {
            if (data.PlayerHasZeroHostiles)
            {
                __result = false;
                return false;
            }

            IntVec3 pos = pawn.Position;
            if (pos.x < data.HostileMinX - 8 || pos.x > data.HostileMaxX + 8 ||
                pos.z < data.HostileMinZ - 8 || pos.z > data.HostileMaxZ + 8)
            {
                __result = false;
                return false;
            }

            MapSpatialCache.HostileEntry[] hArr = data.PlayerHostiles;
            int hCount = data.PlayerHostileCount;
            if (hCount < 0)
            {
                return true;
            }
            bool anyWithin8 = false;
            Thing matchedHostile = null;
            for (int i = 0; i < hCount; i++)
            {
                ref MapSpatialCache.HostileEntry he = ref hArr[i];
                if ((he.Pos - pos).LengthHorizontalSquared <= 64 &&
                    he.Thing != null &&
                    he.Thing.Spawned &&
                    FleeUtility.ShouldFleeFrom(he.Thing, pawn, checkDistance: true, checkLOS: true))
                {
                    anyWithin8 = true;
                    matchedHostile = he.Thing;
                    break;
                }
            }
            if (!anyWithin8)
            {
                __result = false;
                return false;
            }
            Region rPawn = map.regionGrid.GetValidRegionAt_NoRebuild(pos);
            Region rHostile = matchedHostile != null ? map.regionGrid.GetValidRegionAt_NoRebuild(matchedHostile.Position) : null;
            if (rPawn != null && rHostile != null && rPawn.District != null && rPawn.District == rHostile.District)
            {
                __result = true;
                return false;
            }
            return true;
        }

        AttackTargetsCache atc = map.attackTargetsCache;
        if (atc != null && pawn.Faction != null && !pawn.InMentalState &&
            !PrisonBreakUtility.IsPrisonBreaking(pawn) &&
            (!ModsConfig.IdeologyActive || !SlaveRebellionUtility.IsRebelling(pawn)))
        {
            IntVec3 pos = pawn.Position;
            bool anyWithin8 = false;
            foreach (IAttackTarget it in atc.TargetsHostileToFaction(pawn.Faction))
            {
                Thing t = it?.Thing;
                if (t != null && t.Spawned && (t.Position - pos).LengthHorizontalSquared <= 64 &&
                    FleeUtility.ShouldFleeFrom(t, pawn, checkDistance: true, checkLOS: true))
                {
                    anyWithin8 = true;
                    break;
                }
            }
            if (!anyWithin8)
            {
                foreach (Pawn agg in AttackCacheAggroPawns(atc))
                {
                    if (agg != null && agg.Spawned && (agg.Position - pos).LengthHorizontalSquared <= 64 &&
                        FleeUtility.ShouldFleeFrom(agg, pawn, checkDistance: true, checkLOS: true))
                    {
                        anyWithin8 = true;
                        break;
                    }
                }
            }
            if (!anyWithin8)
            {
                foreach (Pawn fl in AttackCacheFactionless(atc))
                {
                    if (fl != null && fl.Spawned && (fl.Position - pos).LengthHorizontalSquared <= 64 &&
                        FleeUtility.ShouldFleeFrom(fl, pawn, checkDistance: true, checkLOS: true))
                    {
                        anyWithin8 = true;
                        break;
                    }
                }
            }
            if (!anyWithin8)
            {
                __result = false;
                return false;
            }
        }

        return true;
    }

    private static bool UsesOnlyFixedBillGiverDefs(WorkGiverDef d) =>
        d.fixedBillGiverDefs != null &&
        !d.billGiversAllHumanlikes &&
        !d.billGiversAllMechanoids &&
        !d.billGiversAllAnimals &&
        !d.billGiversAllHumanlikesCorpses &&
        !d.billGiversAllMechanoidsCorpses &&
        !d.billGiversAllAnimalsCorpses;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAnyReadyBillForPawn(IBillGiver bg, Thing bgThing, Pawn pawn, WorkTypeDef workType, int ticksGame, bool forced = false)
    {
        BillStack stack = bg.BillStack;
        int count = stack.Count;
        if (count == 0) return false;

        if (forced || FloatMenuMakerMap.makingFor == pawn || FloatMenuMakerMap.currentProvider != null)
        {
            return stack.AnyShouldDoNow;
        }
        if (bgThing is ThingWithComps twc && twc.TryGetComp<CompRefuelable>() is CompRefuelable refuel && !refuel.HasFuel)
        {
            return stack.AnyShouldDoNow;
        }

        for (int i = 0; i < count; i++)
        {
            Bill bill = stack[i];
            if (!bill.ShouldDoNow()) continue;
            if (!bill.CompletableEver) return true; // Allow RemoveIncompletableBills to run immediately
            if (ticksGame <= bill.nextTickToSearchForIngredients) continue;
            if (bill.recipe.requiredGiverWorkType != null && bill.recipe.requiredGiverWorkType != workType) continue;
            if (!bill.PawnAllowedToStartAnew(pawn)) continue;
            if (bill.recipe.FirstSkillRequirementPawnDoesntSatisfy(pawn) != null) continue;
            return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBillIngredientStackCandidate(Thing item, IntVec3 billGiverPos, float radiusSq, Pawn pawn)
    {
        return item != null &&
               item.Spawned &&
               (float)(item.Position - billGiverPos).LengthHorizontalSquared < radiusSq &&
               !item.IsForbidden(pawn) &&
               pawn.CanReserve(item);
    }

    public static bool TryFindBestBillIngredientsPrefix(
        Bill bill,
        Pawn pawn,
        Thing billGiver,
        List<ThingCount> chosen,
        List<IngredientCount> missingIngredients,
        ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableWorkGiverOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extTryFindBestBillIngredients ||
            missingIngredients != null ||
            bill?.recipe?.ingredients == null ||
            bill.GetType().Assembly != typeof(Bill).Assembly ||
            pawn?.Map == null ||
            billGiver == null ||
            !billGiver.Spawned ||
            billGiver is Pawn ||
            billGiver is Building_WorkTableAutonomous)
        {
            return true;
        }

        Map map = pawn.Map;
        var haulSources = map.haulDestinationManager?.AllHaulSourcesListForReading;
        if (haulSources != null && haulSources.Count > 0)
        {
            return true;
        }

        IntVec3 billGiverPos = billGiver.Position;
        float searchRadius = bill.ingredientSearchRadius;
        float radiusSq = searchRadius * searchRadius;
        ListerThings lister = map.listerThings;
        ThingFilter billFilter = bill.ingredientFilter;
        bool allowMix = bill.recipe.allowMixingIngredients;
        bool takeEntireStacks = bill.recipe.ignoreIngredientCountTakeEntireStacks;
        IngredientValueGetter valGetter = allowMix ? bill.recipe.IngredientValueGetter : null;
        List<IngredientCount> ingredients = bill.recipe.ingredients;

        for (int i = 0; i < ingredients.Count; i++)
        {
            IngredientCount ic = ingredients[i];
            float baseCount = ic.GetBaseCount();
            if (baseCount <= 0f) continue;

            if (ic.IsFixedIngredient)
            {
                ThingDef fixedDef = ic.FixedIngredient;
                List<Thing> list = lister.ThingsOfDef(fixedDef);
                int cnt = list.Count;
                if (cnt == 0)
                {
                    chosen?.Clear();
                    __result = false;
                    return false;
                }
                if (takeEntireStacks)
                {
                    bool anyValid = false;
                    for (int k = 0; k < cnt; k++)
                    {
                        if (IsBillIngredientStackCandidate(list[k], billGiverPos, radiusSq, pawn))
                        {
                            anyValid = true;
                            break;
                        }
                    }
                    if (!anyValid)
                    {
                        chosen?.Clear();
                        __result = false;
                        return false;
                    }
                }
                else if (!allowMix)
                {
                    int req = ic.CountRequiredOfFor(fixedDef, bill.recipe, bill);
                    int total = 0;
                    for (int k = 0; k < cnt && total < req; k++)
                    {
                        Thing item = list[k];
                        if (IsBillIngredientStackCandidate(item, billGiverPos, radiusSq, pawn))
                        {
                            total += item.stackCount;
                        }
                    }
                    if (total < req)
                    {
                        chosen?.Clear();
                        __result = false;
                        return false;
                    }
                }
                else if (valGetter != null)
                {
                    float vpu = valGetter.ValuePerUnitOf(fixedDef);
                    if (vpu <= 0f)
                    {
                        chosen?.Clear();
                        __result = false;
                        return false;
                    }
                    float needed = baseCount - 0.0001f;
                    float totalVal = 0f;
                    for (int k = 0; k < cnt && totalVal < needed; k++)
                    {
                        Thing item = list[k];
                        if (IsBillIngredientStackCandidate(item, billGiverPos, radiusSq, pawn))
                        {
                            totalVal += item.stackCount * vpu;
                        }
                    }
                    if (totalVal < needed)
                    {
                        chosen?.Clear();
                        __result = false;
                        return false;
                    }
                }
            }
            else
            {
                if (!allowMix)
                {
                    bool anySatisfiableDef = false;
                    foreach (ThingDef td in ic.filter.AllowedThingDefs)
                    {
                        if (billFilter != null && !billFilter.Allows(td)) continue;
                        List<Thing> list = lister.ThingsOfDef(td);
                        int cnt = list.Count;
                        if (cnt == 0) continue;
                        if (takeEntireStacks)
                        {
                            for (int k = 0; k < cnt; k++)
                            {
                                if (IsBillIngredientStackCandidate(list[k], billGiverPos, radiusSq, pawn))
                                {
                                    anySatisfiableDef = true;
                                    break;
                                }
                            }
                            if (anySatisfiableDef) break;
                            continue;
                        }
                        int req = ic.CountRequiredOfFor(td, bill.recipe, bill);
                        int total = 0;
                        for (int k = 0; k < cnt && total < req; k++)
                        {
                            Thing item = list[k];
                            if (IsBillIngredientStackCandidate(item, billGiverPos, radiusSq, pawn))
                            {
                                total += item.stackCount;
                            }
                        }
                        if (total >= req)
                        {
                            anySatisfiableDef = true;
                            break;
                        }
                    }
                    if (!anySatisfiableDef)
                    {
                        chosen?.Clear();
                        __result = false;
                        return false;
                    }
                }
                else
                {
                    float needed = baseCount - 0.0001f;
                    float totalVal = 0f;
                    bool anyFound = false;
                    foreach (ThingDef td in ic.filter.AllowedThingDefs)
                    {
                        if (billFilter != null && !billFilter.Allows(td)) continue;
                        List<Thing> list = lister.ThingsOfDef(td);
                        int cnt = list.Count;
                        if (cnt == 0) continue;
                        if (takeEntireStacks || valGetter == null)
                        {
                            for (int k = 0; k < cnt; k++)
                            {
                                if (IsBillIngredientStackCandidate(list[k], billGiverPos, radiusSq, pawn))
                                {
                                    anyFound = true;
                                    totalVal = needed;
                                    break;
                                }
                            }
                            if (anyFound) break;
                            continue;
                        }
                        float vpu = valGetter.ValuePerUnitOf(td);
                        if (vpu <= 0f) continue;
                        for (int k = 0; k < cnt && totalVal < needed; k++)
                        {
                            Thing item = list[k];
                            if (IsBillIngredientStackCandidate(item, billGiverPos, radiusSq, pawn))
                            {
                                anyFound = true;
                                totalVal += item.stackCount * vpu;
                            }
                        }
                        if (totalVal >= needed) break;
                    }
                    if (!anyFound || (!takeEntireStacks && valGetter != null && totalVal < needed))
                    {
                        chosen?.Clear();
                        __result = false;
                        return false;
                    }
                }
            }
        }
        return true;
    }

    public static bool DoBillShouldSkipPrefix(WorkGiver_DoBill __instance, Pawn pawn, bool forced, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableWorkGiverOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extDoBillShouldSkip ||
            _extThingIsUsableBillGiver ||
            __instance == null ||
            __instance.GetType() != typeof(WorkGiver_DoBill) ||
            pawn?.Map == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        Map map = pawn.Map;
        WorkGiverDef d = __instance.def;
        WorkTypeDef wt = d.workType;
        if (UsesOnlyFixedBillGiverDefs(d))
        {
            List<ThingDef> defs = d.fixedBillGiverDefs;
            for (int i = 0; i < defs.Count; i++)
            {
                List<Thing> things = map.listerThings.ThingsOfDef(defs[i]);
                for (int j = 0; j < things.Count; j++)
                {
                    Thing t = things[j];
                    if (t is IBillGiver bg && bg != pawn && HasAnyReadyBillForPawn(bg, t, pawn, wt, ticksGame, forced))
                    {
                        __result = false;
                        return false;
                    }
                }
            }
            __result = true;
            return false;
        }

        List<Thing> all = map.listerThings.ThingsInGroup(ThingRequestGroup.PotentialBillGiver);
        for (int i = 0; i < all.Count; i++)
        {
            Thing t = all[i];
            if (t is IBillGiver bg && bg != pawn && HasAnyReadyBillForPawn(bg, t, pawn, wt, ticksGame, forced) && __instance.ThingIsUsableBillGiver(t))
            {
                __result = false;
                return false;
            }
        }
        __result = true;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBenchPreFilterReady(IBillGiver bg, Thing t, Pawn pawn, bool canPreFilterBench)
    {
        if (!canPreFilterBench) return true;
        if (t.IsBurning() || !bg.UsableForBillsAfterFueling() || !pawn.CanReserve(t)) return false;
        if (t.def.hasInteractionCell && !pawn.CanReserveSittableOrSpot(t.InteractionCell, t)) return false;
        return true;
    }

    public static bool ScannerPotentialWorkThingsPrefix(WorkGiver_Scanner __instance, Pawn pawn, ref IEnumerable<Thing> __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableWorkGiverOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extScannerPotentialWorkThings ||
            _extThingIsUsableBillGiver ||
            __instance == null ||
            pawn?.Map == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        if (__instance.GetType() != typeof(WorkGiver_DoBill))
        {
            return true;
        }
        WorkGiver_DoBill doBill = (WorkGiver_DoBill)__instance;

        bool useSharedBill = !_sharedBillBufferInUse && _closestDepth == 0;
        List<Thing> billBuf = useSharedBill ? SharedBillGiversBuffer : new List<Thing>(16);
        billBuf.Clear();
        Map map = pawn.Map;
        WorkGiverDef d = doBill.def;
        WorkTypeDef wt = d.workType;
        bool canPreFilterBench = !_extDoBillJobOnThing && FloatMenuMakerMap.makingFor != pawn && FloatMenuMakerMap.currentProvider == null;

        if (UsesOnlyFixedBillGiverDefs(d))
        {
            List<ThingDef> defs = d.fixedBillGiverDefs;
            for (int i = 0; i < defs.Count; i++)
            {
                List<Thing> things = map.listerThings.ThingsOfDef(defs[i]);
                for (int j = 0; j < things.Count; j++)
                {
                    Thing t = things[j];
                    if (t is IBillGiver bg && bg != pawn && HasAnyReadyBillForPawn(bg, t, pawn, wt, ticksGame) && IsBenchPreFilterReady(bg, t, pawn, canPreFilterBench))
                    {
                        billBuf.Add(t);
                    }
                }
            }
        }
        else
        {
            List<Thing> all = map.listerThings.ThingsInGroup(ThingRequestGroup.PotentialBillGiver);
            for (int i = 0; i < all.Count; i++)
            {
                Thing t = all[i];
                if (t is IBillGiver bg && bg != pawn && HasAnyReadyBillForPawn(bg, t, pawn, wt, ticksGame) && doBill.ThingIsUsableBillGiver(t) && IsBenchPreFilterReady(bg, t, pawn, canPreFilterBench))
                {
                    billBuf.Add(t);
                }
            }
        }

        __result = useSharedBill ? SharedBillGiversEnumerable : billBuf;
        return false;
    }

    public static bool DoBillJobOnThingPrefix(WorkGiver_DoBill __instance, Pawn pawn, Thing thing, bool forced, ref Job __result)
    {
        if (_closestDepth == 0 && _cachedDoBillJob != null)
        {
            Job cached = _cachedDoBillJob;
            bool match =
                _inJobGiverWorkTryIssueDepth > 0 &&
                !forced &&
                RimTurboMod.Settings.enableOptimizations &&
                RimTurboMod.Settings.enableWorkGiverOptimizations &&
                !ModCompatibility.MultiFloorSingleMapActive &&
                !_extDoBillJobOnThing &&
                !_extTryFindBestBillIngredients &&
                FloatMenuMakerMap.makingFor == null &&
                FloatMenuMakerMap.currentProvider == null &&
                __instance != null &&
                __instance.GetType() == typeof(WorkGiver_DoBill) &&
                ReferenceEquals(__instance, _cachedDoBillGiver) &&
                ReferenceEquals(pawn, _cachedDoBillPawn) &&
                ReferenceEquals(thing, _cachedDoBillThing) &&
                thing != null &&
                thing.Spawned &&
                !thing.Destroyed &&
                FieldAccess.TryGetPlayingTicks(out int ticksGame) &&
                ticksGame == _cachedDoBillTick;

            ClearDoBillJobHandoff();
            if (match)
            {
                __result = cached;
                return false;
            }
        }
        return true;
    }

    public static void DoBillJobOnThingPostfix(WorkGiver_DoBill __instance, Pawn pawn, Thing thing, bool forced, Job __result)
    {
        if (__result != null &&
            _closestDepth > 0 &&
            _inJobGiverWorkTryIssueDepth > 0 &&
            !forced &&
            RimTurboMod.Settings.enableOptimizations &&
            RimTurboMod.Settings.enableWorkGiverOptimizations &&
            !ModCompatibility.MultiFloorSingleMapActive &&
            !_extDoBillJobOnThing &&
            !_extTryFindBestBillIngredients &&
            FloatMenuMakerMap.makingFor == null &&
            FloatMenuMakerMap.currentProvider == null &&
            __instance != null &&
            __instance.GetType() == typeof(WorkGiver_DoBill) &&
            thing != null &&
            thing.Spawned &&
            !thing.Destroyed &&
            FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            _cachedDoBillGiver = __instance;
            _cachedDoBillPawn = pawn;
            _cachedDoBillThing = thing;
            _cachedDoBillTick = ticksGame;
            _cachedDoBillJob = __result;
        }
    }

    public static void JobGiverWorkTryIssuePrefix()
    {
        _pendingNegKey = 0UL;
        ClearDoBillJobHandoff();
        _inJobGiverWorkTryIssueDepth++;
    }

    public static Exception JobGiverWorkTryIssueFinalizer(Exception __exception)
    {
        _pendingNegKey = 0UL;
        ClearDoBillJobHandoff();
        if (_inJobGiverWorkTryIssueDepth > 0)
        {
            _inJobGiverWorkTryIssueDepth--;
        }
        return __exception;
    }

    public static void ClearPendingNegKeyHook()
    {
        _pendingNegKey = 0UL;
        ClearDoBillJobHandoff();
    }

    public static Exception ClearPendingNegKeyFinalizer(Exception __exception)
    {
        _pendingNegKey = 0UL;
        ClearDoBillJobHandoff();
        return __exception;
    }

    public static bool PawnCanUseWorkGiverPrefix(Pawn pawn, WorkGiver giver, ref bool __result, out ulong __state)
    {
        _pendingNegKey = 0UL;
        ClearDoBillJobHandoff();
        __state = 0UL;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extPawnCanUseWorkGiver || pawn?.Map == null || giver == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        Map map = pawn.Map;
        if (giver is WorkGiver_Warden && map.mapPawns.PrisonersOfColonySpawnedCount == 0)
        {
            __result = false;
            return false;
        }

        if (giver is WorkGiver_HaulMechToCharger)
        {
            if (!ModsConfig.BiotechActive || map.mapPawns.SpawnedColonyMechs.Count == 0)
            {
                __result = false;
                return false;
            }
        }
        else if (giver is WorkGiver_TakeEntityToHoldingPlatform)
        {
            if (!ModsConfig.AnomalyActive ||
                map.listerThings.ThingsInGroup(ThingRequestGroup.HoldingPlatformTarget).Count == 0 ||
                map.listerThings.ThingsInGroup(ThingRequestGroup.EntityHolder).Count == 0)
            {
                __result = false;
                return false;
            }
        }
        else if (giver is WorkGiver_Tend ||
                 giver is WorkGiver_RescueDowned ||
                 giver is WorkGiver_FeedPatient ||
                 giver is WorkGiver_VisitSickPawn ||
                 giver is WorkGiver_TakeToBedToOperate ||
                 giver is Workgiver_AdministerHemogen)
        {
            if (giver.GetType().Assembly == typeof(WorkGiver).Assembly &&
                Find.TickManager?.Paused != true &&
                FloatMenuMakerMap.makingFor == null)
            {
                if (giver is Workgiver_AdministerHemogen &&
                    (!ModsConfig.BiotechActive || ThingDefOf.HemogenPack == null || map.listerThings.ThingsOfDef(ThingDefOf.HemogenPack).Count == 0))
                {
                    __result = false;
                    return false;
                }

                MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
                if (data != null)
                {
                    MapSpatialCache.EnsureMedicalCounts(data, ticksGame);
                    if ((giver is WorkGiver_Tend && data.TendablePawnCount == 0) ||
                        (giver is WorkGiver_RescueDowned && data.DownedUnbeddedCount == 0) ||
                        ((giver is WorkGiver_FeedPatient || giver is WorkGiver_VisitSickPawn || giver is Workgiver_AdministerHemogen) && data.MedicalRestInBedCount == 0) ||
                        (giver is WorkGiver_TakeToBedToOperate && data.SurgeryQueuedCount == 0))
                    {
                        __result = false;
                        return false;
                    }
                }
            }
        }

        if (_inJobGiverWorkTryIssueDepth > 0 &&
            !ModCompatibility.MultiFloorSingleMapActive &&
            pawn.carryTracker?.CarriedThing == null &&
            pawn.HostFaction == null &&
            pawn.GetLord() == null &&
            (pawn.mindState?.maxDistToSquadFlag ?? 0f) <= 0f &&
            IsEmptyCacheableScanner(giver))
        {
            int reqEpoch = giver is WorkGiver_CleanFilth ? _cleanFilthEpoch : _workEpoch;
            ulong negKey = BuildEmptyScannerKey(pawn, giver);
            int slotIdx = (int)((negKey * 0x9E3779B97F4A7C15UL >> 52) & EmptyScanMask);
            ref EmptyScanSlot slot = ref EmptyScannerCache[slotIdx];
            if (slot.Key == negKey && slot.Epoch == reqEpoch && FieldAccess.IsTickValid(ticksGame, slot.ExpireTick, 25))
            {
                __result = false;
                return false;
            }
            // NEVER arm _pendingNegKey before PawnCanUseWorkGiver actually succeeds! Pass via __state to Postfix ([H-6]).
            __state = negKey;
            _pendingNegTick = ticksGame;
            _pendingNegEpoch = reqEpoch;
        }

        return true;
    }

    public static void PawnCanUseWorkGiverPostfix(WorkGiver giver, bool __result, ulong __state)
    {
        _pendingNegKey = 0UL;
        if (__result &&
            __state != 0UL &&
            _inJobGiverWorkTryIssueDepth > 0 &&
            giver is WorkGiver_Scanner scanner &&
            scanner.def?.scanThings == true &&
            !scanner.AllowUnreachable)
        {
            _pendingNegKey = __state;
        }
    }

    internal static bool DiagIsEmptyCacheableScanner(WorkGiver giver) => IsEmptyCacheableScanner(giver);

    internal static ulong DiagBuildEmptyScannerKey(Pawn pawn, WorkGiver giver) => BuildEmptyScannerKey(pawn, giver);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsEmptyCacheableScanner(WorkGiver giver) =>
        giver != null &&
        giver.GetType().Assembly == typeof(WorkGiver).Assembly &&
        giver is not WorkGiver_InteractAnimal &&
        (giver is WorkGiver_Haul ||
         giver is WorkGiver_Repair ||
         giver is WorkGiver_CleanFilth ||
         giver is WorkGiver_Merge ||
         giver is WorkGiver_Slaughter);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetColonyReachGroup(Map map, IntVec3 pos)
    {
        if (!ParallelPreTickEngine.InParallelPhase && !ParallelPreTickEngine.ShouldDeferToMainThread && UnityData.IsInMainThread && map.regionAndRoomUpdater.AnythingToRebuild)
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        }
        Region reg = map.regionGrid.GetValidRegionAt_NoRebuild(pos);
        District dist = reg != null && reg.type.Passable() ? reg.District : null;
        return dist?.ID ?? -1;
    }

    private static ulong BuildEmptyScannerKey(Pawn pawn, WorkGiver giver)
    {
        Map map = pawn.Map;
        int distId = GetColonyReachGroup(map, pawn.Position);
        int areaId = pawn.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap?.ID ?? -1;
        int facId = pawn.Faction?.loadID ?? -1;
        int skillLvl = giver is WorkGiver_GatherAnimalBodyResources
            ? (pawn.skills?.GetSkill(SkillDefOf.Animals)?.Level ?? 0)
            : 0;
        bool manip = pawn.health?.capacities?.CapableOf(PawnCapacityDefOf.Manipulation) ?? true;
        FloatRange safeTemp = pawn.SafeTemperatureRange();
        int safeMinQ = (int)Math.Round(safeTemp.min);
        int safeMaxQ = (int)Math.Round(safeTemp.max);
        int vacProtectionQ = 0;
        if (ModsConfig.OdysseyActive && map.Biome?.inVacuum == true)
        {
            float vacRes = StatDefOf.VacuumResistance != null ? pawn.GetStatValue(StatDefOf.VacuumResistance) : 0f;
            vacProtectionQ = (Math.Clamp((int)Math.Round(vacRes * 20f), 0, 20) << 1) |
                             (pawn.ConcernedByVacuum ? 0 : 1);
        }

        const ulong mul = 0x9E3779B97F4A7C15UL;
        ulong k = (uint)giver.def.shortHash;
        k = (k ^ (uint)(distId + 1)) * mul;
        k = (k ^ (uint)(areaId + 1)) * mul;
        k = (k ^ (uint)map.Index) * mul;
        k = (k ^ (uint)pawn.NormalMaxDanger()) * mul;
        k = (k ^ (uint)skillLvl) * mul;
        k = (k ^ (uint)(facId + 1)) * mul;
        k = (k ^ (manip ? 1UL : 0UL)) * mul;
        k = (k ^ (((ulong)(uint)(safeMinQ + 4096) << 16) | (uint)(safeMaxQ + 4096))) * mul;
        if (vacProtectionQ != 0)
        {
            k = (k ^ (uint)vacProtectionQ) * mul;
        }
        // When per-pawn door permissions exist (Locks, Locks 2, Hospitality, Prison Labor), isolate EmptyScannerCache per pawn!
        if (_extCanReach)
        {
            k = (k ^ (uint)pawn.thingIDNumber) * mul;
        }
        k ^= k >> 33;
        return k == 0UL ? 1UL : k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordNegativeScanIfPending(ulong capturedKey)
    {
        if (capturedKey == 0UL) return;
        if (FieldAccess.TryGetPlayingTicks(out int ticksGame) && _pendingNegTick == ticksGame)
        {
            int slotIdx = (int)((capturedKey * 0x9E3779B97F4A7C15UL >> 52) & EmptyScanMask);
            ref EmptyScanSlot slot = ref EmptyScannerCache[slotIdx];
            slot.Key = capturedKey;
            slot.Epoch = _pendingNegEpoch;
            slot.ExpireTick = ticksGame + 25;
        }
    }

    public static void OnForbiddenOrFogChanged()
    {
        BumpWorkEpoch();
        BumpCleanFilthEpoch();
    }

    public static void BumpCleanFilthEpoch()
    {
        _cleanFilthEpoch++;
        if (_cleanFilthEpoch <= 0) _cleanFilthEpoch = 1;
    }

    internal static int CurrentReachEpoch => _reachEpoch;
    internal static int CurrentWorkEpoch => _workEpoch;
    internal static int CurrentCleanFilthEpoch => _cleanFilthEpoch;
    internal static int CurrentStorageEpoch => _storageEpoch;

    public static void OnGravshipLanded()
    {
        BumpReachEpoch();
        BumpWorkEpoch();
        BumpCleanFilthEpoch();
        _storageEpoch++;
        if (_storageEpoch <= 0) _storageEpoch = 1;
    }

    public static void OnAreaMarkedDirty()
    {
        BumpWorkEpoch();
        BumpCleanFilthEpoch();
        OnSlotGroupChanged();
    }

    public static void OnMapDeinited(Map map)
    {
        MapSpatialCache.RemoveMap(map);
        SpatialChunkIndex.RemoveMap(map);
        FastFrameRenderPatches.RemoveMap(map);
        FastMapAndWorldPatches.RemoveMap(map);
        FastColonyThoughtCache.RemoveMap(map);
        FastPawnTickPatches.OnMapDeinited();
        FastModdedLookupsPatches.OnMapDeinited();
        ParallelPreTickEngine.OnMapDeinited();
        OverlayAndSpeedPatches.OnMapDeinited();
        if (map?.pathFinder != null)
        {
            FastPathFinderPatches.OnPathFinderDisposed(map.pathFinder);
        }
        Array.Clear(CanSeeCache, 0, CanSeeCache.Length);
        Array.Clear(CanHitTargetCache, 0, CanHitTargetCache.Length);
        Array.Clear(NoAutoTargetCache, 0, NoAutoTargetCache.Length);
        Array.Clear(EnemiesNearbyCache, 0, EnemiesNearbyCache.Length);
        OnAreaMarkedDirty();
        BumpReachEpoch();
        FastStatCache.BumpEnvEpoch();
    }

    /// <summary>
    /// HIGH-6: Postfix on Game.DeinitAndRemoveMap(Map, bool) running AFTER maps.Remove(map) shifts surviving Map.Index values.
    /// Compacts &amp; re-indexes surviving map cache slots across all map-indexed caches so surviving maps never strand multi-MB arrays!
    /// </summary>
    public static void OnMapRemovedPostIndexShift(Map map)
    {
        MapSpatialCache.ReindexSurvivingMaps();
        SpatialChunkIndex.ReindexSurvivingMaps();
        FastFrameRenderPatches.ReindexSurvivingMaps();
        FastMapAndWorldPatches.ReindexSurvivingMaps();
        FastColonyThoughtCache.ReindexSurvivingMaps();
        OverlayAndSpeedPatches.OnMapDeinited();
        Array.Clear(CanSeeCache, 0, CanSeeCache.Length);
        Array.Clear(CanHitTargetCache, 0, CanHitTargetCache.Length);
        Array.Clear(NoAutoTargetCache, 0, NoAutoTargetCache.Length);
        Array.Clear(EnemiesNearbyCache, 0, EnemiesNearbyCache.Length);
        OnAreaMarkedDirty();
        BumpReachEpoch();
        FastStatCache.BumpEnvEpoch();
    }

    public static void BumpReachEpoch()
    {
        _reachEpoch++;
        if (_reachEpoch <= 0) _reachEpoch = 1;
    }

    public static void OnReachClearForPawn(Pawn p)
    {
        if (p != null)
        {
            PawnReachEpoch[p.thingIDNumber & 4095]++;
        }
    }

    // --- 1. Fast ForbidUtility.IsForbidden ---
    public static bool IsForbiddenThingPawnPrefix(Thing t, Pawn pawn, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extIsForbiddenThingPawn || t == null || pawn == null)
        {
            return true;
        }

        Map map = pawn.MapHeld;
        if (map == null) return true;

        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame) || data == null || data.PreparedTick != ticksGame || data.HasActiveRitualLord)
        {
            return true;
        }
        if (pawn.GetLord() != null)
        {
            return true;
        }

        if (!ForbidUtility.CaresAboutForbidden(pawn, cellTarget: false))
        {
            __result = false;
            return false;
        }
        if ((t.Spawned || t.SpawnedParentOrMe != pawn) && t.PositionHeld.IsForbidden(pawn))
        {
            __result = true;
            return false;
        }
        if (t.IsForbidden(pawn.Faction) || t.IsForbidden(pawn.HostFaction))
        {
            __result = true;
            return false;
        }

        __result = false;
        return false;
    }

    // --- 2. Pre-filtered WorkGiver_Grower.PotentialWorkCellsGlobal ---
    public static bool GrowerPotentialWorkCellsPrefix(WorkGiver_Grower __instance, Pawn pawn, ref IEnumerable<IntVec3> __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extGrowerPotentialWorkCells || pawn?.Map == null)
        {
            return true;
        }

        Type giverType = __instance.GetType();
        bool isHarvest = giverType == typeof(WorkGiver_GrowerHarvest);
        bool isSow = !isHarvest && giverType == typeof(WorkGiver_GrowerSow);
        if (!isHarvest && !isSow)
        {
            return true;
        }

        Map map = pawn.Map;
        Danger maxDanger = pawn.NormalMaxDanger();
        bool useShared = !_sharedGrowBufferInUse;
        ThingDef savedWanted = GrowerWantedPlantDef(null);
        List<IntVec3> cellBuf = useShared ? SharedGrowCellsBuffer : new List<IntVec3>(256);
        List<int> segBuf = useShared ? SharedGrowSegmentBoundaries : new List<int>(16);
        cellBuf.Clear();
        segBuf.Clear();

        try
        {
            List<Building_PlantGrower> growers = MapSpatialCache.EnsurePlantGrowers(map);
            if (growers != null && growers.Count > 0)
            {
                for (int i = 0; i < growers.Count; i++)
                {
                    Building_PlantGrower pg = growers[i];
                    if (pg == null || pg.Destroyed || !pg.Spawned) continue;
                    GrowerWantedPlantDef(null) = null;
                    if (!CallGrowerExtraRequirements(__instance, pg, pawn) || pg.IsForbidden(pawn) || !pawn.CanReach(pg, PathEndMode.OnCell, maxDanger) || pg.IsBurning())
                    {
                        continue;
                    }
                    int before = cellBuf.Count;
                    bool isVanillaGrowerClass = pg.GetType() == typeof(Building_PlantGrower);
                    ThingDef wanted = isSow
                        ? (GrowerWantedPlantDef(null) ?? ((IPlantToGrowSettable)pg).GetPlantDefToGrow())
                        : ((IPlantToGrowSettable)pg).GetPlantDefToGrow();
                    foreach (IntVec3 c in pg.OccupiedRect())
                    {
                        if (!isVanillaGrowerClass || FilterGrowCell(c, map, wanted, isHarvest, isSow, checkSeasonPerCell: false))
                        {
                            cellBuf.Add(c);
                        }
                    }
                    if (cellBuf.Count > before)
                    {
                        segBuf.Add(cellBuf.Count);
                    }
                }
            }

            List<Zone> zones = map.zoneManager.AllZones;
            if (zones.Count > 0)
            {
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
            for (int i = 0; i < zones.Count; i++)
            {
                if (zones[i] is not Zone_Growing growZone) continue;
                List<IntVec3> zCells = growZone.cells;
                if (zCells.Count == 0) continue;

                GrowerWantedPlantDef(null) = null;
                if (!CallGrowerExtraRequirements(__instance, growZone, pawn) || growZone.ContainsStaticFire)
                {
                    continue;
                }

                // [H-4] Never reject an entire Zone_Growing based on zCells[0]'s reachability or temperature alone:
                // if a greenhouse wall or cold room covers zCells[0], check whether any cell in the zone is reachable and in growth season!
                bool anyReachable = false;
                for (int r = 0; r < zCells.Count; r++)
                {
                    if (pawn.CanReach(zCells[r], PathEndMode.OnCell, maxDanger))
                    {
                        anyReachable = true;
                        break;
                    }
                }
                if (!anyReachable)
                {
                    continue;
                }

                bool isVanillaZoneClass = growZone.GetType() == typeof(Zone_Growing);
                ThingDef wanted = isSow
                    ? (GrowerWantedPlantDef(null) ?? ((IPlantToGrowSettable)growZone).GetPlantDefToGrow())
                    : ((IPlantToGrowSettable)growZone).GetPlantDefToGrow();
                int before = cellBuf.Count;
                for (int j = 0; j < zCells.Count; j++)
                {
                    IntVec3 c = zCells[j];
                    if (!isVanillaZoneClass || FilterGrowCell(c, map, wanted, isHarvest, isSow, checkSeasonPerCell: true))
                    {
                        cellBuf.Add(c);
                    }
                }
                if (cellBuf.Count > before)
                {
                    segBuf.Add(cellBuf.Count);
                }
            }
        }
        finally
        {
            GrowerWantedPlantDef(null) = useShared ? null : savedWanted;
        }

        if (useShared)
        {
            __result = SharedGrowEnumerable;
        }
        else
        {
            __result = new GrowerSegmentedCellEnumerable(cellBuf, segBuf, isShared: false);
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FilterGrowCell(IntVec3 c, Map map, ThingDef wanted, bool isHarvest, bool isSow, bool checkSeasonPerCell)
    {
        List<Thing> list = map.thingGrid.ThingsListAtFast(map.cellIndices.CellToIndex(c));
        if (isHarvest)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Plant plant && (_extGrowerHarvestHasJob || (plant.HarvestableNow && plant.LifeStage == PlantLifeStage.Mature)))
                {
                    return true;
                }
            }
            return false;
        }

        if (isSow && wanted != null)
        {
            if (!_extGrowerSowJobOnCell)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    Thing th = list[i];
                    if (th.def == wanted && !(th is Plant && c.GetFirstBlight(map) != null))
                    {
                        return false;
                    }
                }
            }
            if (checkSeasonPerCell)
            {
                Room room = !_extGrowthSeasonNowCell ? map.regionGrid.GetValidRegionAt_NoRebuild(c)?.Room : null;
                if (room != null)
                {
                    float temp = room.Temperature;
                    PlantProperties pp = wanted.plant;
                    if (!(temp > pp.minGrowthTemperature && temp < pp.maxGrowthTemperature))
                    {
                        return false;
                    }
                }
                else if (!PlantUtility.GrowthSeasonNow(c, map, wanted))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // --- 3. Distance-Sorted GenClosest.ClosestThing_Global, ClosestThing_Global_Reachable & ClosestThingReachable ---
    public static bool ClosestThingGlobalPrefix(
        IntVec3 center,
        IEnumerable searchSet,
        float maxDistance,
        Predicate<Thing> validator,
        Func<Thing, float> priorityGetter,
        bool lookInHaulSources,
        ref Thing __result)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        if (_closestDepth == 0)
        {
            _pendingNegKey = 0UL;
            ClearDoBillJobHandoff();
        }
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableHaulAndStorageIndex || ModCompatibility.MultiFloorSingleMapActive || _extClosestGlobal)
        {
            return true;
        }
        if (_closestDepth > 0 || searchSet == null)
        {
            return true;
        }

        // 16x16 spatial chunk fast-path for List<Thing> / HashSet<Thing> / List<Building> (expanding rings >= 160 for map-managed or >= 512 ad-hoc when priorityGetter == null; bounded chunk-box >= 64 when priorityGetter != null!)
        if (SpatialChunkIndex.IsSupportedCollectionForGlobal(searchSet, priorityGetter != null, out Map inferredMap))
        {
            _closestDepth++;
            bool handled;
            Thing chunkBest;
            try
            {
                handled = SpatialChunkIndex.TrySearchClosestCollection(
                    center,
                    inferredMap,
                    searchSet,
                    checkReachability: false,
                    reachUseSpawnedParent: false,
                    PathEndMode.None,
                    default,
                    maxDistance,
                    validator,
                    priorityGetter,
                    lookInHaulSources,
                    careAboutHaulSourceEnabled: false,
                    allowHaulableInventory: true,
                    out chunkBest);
            }
            finally
            {
                _closestDepth--;
            }
            if (handled)
            {
                __result = chunkBest;
                return false;
            }
        }

        if (priorityGetter != null || validator == null)
        {
            return true;
        }

        ulong[] keys = _tSortKeys ??= new ulong[1024];
        Thing[] things = _tSortThings ??= new Thing[1024];
        float maxDistSq = maxDistance * maxDistance;
        int count = 0;
        uint ord = 0;

        if (searchSet is IReadOnlyList<Thing> list)
        {
            int n = list.Count;
            if (n == 0) { __result = null; return false; }
            if (n < 6) return true;
            EnsureSortCapacity(ref keys, ref things, n);
            for (int i = 0; i < n; i++)
            {
                Thing t = list[i];
                if (t == null || (!t.Spawned && !HaulAIUtility.IsInHaulableInventory(t))) continue;
                int dSq = (center - t.PositionHeld).LengthHorizontalSquared;
                if (dSq <= maxDistSq)
                {
                    keys[count] = ((ulong)(uint)dSq << 32) | ord++;
                    things[count] = t;
                    count++;
                }
            }
        }
        else if (searchSet is IList<IAttackTarget> atkList)
        {
            int n = atkList.Count;
            if (n == 0) { __result = null; return false; }
            if (n < 4) return true;
            EnsureSortCapacity(ref keys, ref things, n);
            for (int i = 0; i < n; i++)
            {
                Thing t = atkList[i]?.Thing;
                if (t == null || (!t.Spawned && !HaulAIUtility.IsInHaulableInventory(t))) continue;
                int dSq = (center - t.PositionHeld).LengthHorizontalSquared;
                if (dSq <= maxDistSq)
                {
                    keys[count] = ((ulong)(uint)dSq << 32) | ord++;
                    things[count] = t;
                    count++;
                }
            }
        }
        else if (searchSet is HashSet<Thing> set)
        {
            int n = set.Count;
            if (n == 0) { __result = null; return false; }
            EnsureSortCapacity(ref keys, ref things, n);
            foreach (Thing t in set)
            {
                if (t == null || (!t.Spawned && !HaulAIUtility.IsInHaulableInventory(t))) continue;
                int dSq = (center - t.PositionHeld).LengthHorizontalSquared;
                if (dSq <= maxDistSq)
                {
                    keys[count] = ((ulong)(uint)dSq << 32) | ord++;
                    things[count] = t;
                    count++;
                }
            }
        }
        else
        {
            return true;
        }

        if (count == 0)
        {
            __result = null;
            return false;
        }

        if (count > 1)
        {
            Array.Sort(keys, things, 0, count);
        }

        _closestDepth++;
        Thing chosen = null;
        try
        {
            for (int i = 0; i < count; i++)
            {
                Thing candidate = things[i];
                Thing localWinner = null;
                if (validator(candidate))
                {
                    localWinner = candidate;
                }
                if (lookInHaulSources && candidate is IHaulSource hs)
                {
                    ThingOwner held = hs.GetDirectlyHeldThings();
                    if (held != null)
                    {
                        for (int m = 0; m < held.Count; m++)
                        {
                            Thing ht = held[m];
                            if (validator(ht))
                            {
                                localWinner = ht;
                            }
                        }
                    }
                }
                if (localWinner != null)
                {
                    chosen = localWinner;
                    break;
                }
            }
        }
        finally
        {
            Array.Clear(things, 0, count);
            _closestDepth--;
        }

        __result = chosen;
        return false;
    }

    public static bool ClosestThingGlobalReachablePrefix(
        IntVec3 center,
        Map map,
        IEnumerable<Thing> searchSet,
        PathEndMode peMode,
        TraverseParms traverseParams,
        float maxDistance,
        Predicate<Thing> validator,
        Func<Thing, float> priorityGetter,
        bool canLookInHaulableSources,
        ref Thing __result,
        out ulong __state)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        ulong capturedPending = _closestDepth == 0 ? _pendingNegKey : 0UL;
        if (_closestDepth == 0)
        {
            _pendingNegKey = 0UL;
            ClearDoBillJobHandoff();
        }
        __state = capturedPending;

        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extClosestGlobalReachable || map == null)
        {
            return true;
        }
        if (_closestDepth > 0 || searchSet == null)
        {
            return true;
        }

        // 16x16 spatial chunk fast-path for List<Thing> / HashSet<Thing> / List<Building> (expanding rings >= 160 for map-managed or >= 512 ad-hoc when priorityGetter == null; bounded chunk-box >= 64 when priorityGetter != null!)
        if (SpatialChunkIndex.IsSupportedCollection(map, searchSet, priorityGetter != null, out _))
        {
            bool careEnabledChunk = canLookInHaulableSources && traverseParams.pawn != null && traverseParams.pawn.IsColonist;

            _closestDepth++;
            bool handled;
            Thing chunkBest;
            try
            {
                handled = SpatialChunkIndex.TrySearchClosestCollection(
                    center,
                    map,
                    searchSet,
                    checkReachability: true,
                    reachUseSpawnedParent: true,
                    peMode,
                    traverseParams,
                    maxDistance,
                    validator,
                    priorityGetter,
                    canLookInHaulableSources,
                    careEnabledChunk,
                    allowHaulableInventory: false,
                    out chunkBest);
            }
            finally
            {
                _closestDepth--;
            }
            if (handled)
            {
                __state = 0UL;
                if (chunkBest == null) RecordNegativeScanIfPending(capturedPending);
                __result = chunkBest;
                return false;
            }
        }

        if (priorityGetter != null)
        {
            return true;
        }

        ulong[] keys = _tSortKeys ??= new ulong[1024];
        Thing[] things = _tSortThings ??= new Thing[1024];
        float maxDistSq = maxDistance * maxDistance;
        int count = 0;
        uint ord = 0;

        if (searchSet is IReadOnlyList<Thing> list)
        {
            int n = list.Count;
            if (n == 0) { __state = 0UL; RecordNegativeScanIfPending(capturedPending); __result = null; return false; }
            if (n < 5) return true;
            EnsureSortCapacity(ref keys, ref things, n);
            for (int i = 0; i < n; i++)
            {
                Thing t = list[i];
                if (t == null || !t.Spawned) continue;
                int dSq = (center - t.Position).LengthHorizontalSquared;
                if (dSq <= maxDistSq)
                {
                    keys[count] = ((ulong)(uint)dSq << 32) | ord++;
                    things[count] = t;
                    count++;
                }
            }
        }
        else if (searchSet is ICollection<Thing> col)
        {
            int n = col.Count;
            if (n == 0) { __state = 0UL; RecordNegativeScanIfPending(capturedPending); __result = null; return false; }
            if (n < 5) return true;
            EnsureSortCapacity(ref keys, ref things, n);
            foreach (Thing t in col)
            {
                if (t == null || !t.Spawned) continue;
                int dSq = (center - t.Position).LengthHorizontalSquared;
                if (dSq <= maxDistSq)
                {
                    keys[count] = ((ulong)(uint)dSq << 32) | ord++;
                    things[count] = t;
                    count++;
                }
            }
        }
        else
        {
            return true;
        }

        __state = 0UL;
        if (count == 0)
        {
            RecordNegativeScanIfPending(capturedPending);
            __result = null;
            return false;
        }

        if (count > 1)
        {
            Array.Sort(keys, things, 0, count);
        }

        bool hasHaulSrc = canLookInHaulableSources;
        bool careEnabled = hasHaulSrc && traverseParams.pawn != null && traverseParams.pawn.IsColonist;

        _closestDepth++;
        Thing best = null;
        try
        {
            Reachability reach = map.reachability;
            for (int i = 0; i < count; i++)
            {
                Thing cand = things[i];
                if (reach.CanReach(center, cand.SpawnedParentOrMe, peMode, traverseParams))
                {
                    Thing localWinner = null;
                    if (validator == null || validator(cand))
                    {
                        localWinner = cand;
                    }
                    if (hasHaulSrc && cand is IHaulSource hs && (!careEnabled || hs.HaulSourceEnabled))
                    {
                        ThingOwner held = hs.GetDirectlyHeldThings();
                        if (held != null)
                        {
                            for (int m = 0; m < held.Count; m++)
                            {
                                Thing ht = held[m];
                                if (validator == null || validator(ht))
                                {
                                    localWinner = ht;
                                }
                            }
                        }
                    }
                    if (localWinner != null)
                    {
                        best = localWinner;
                        break;
                    }
                }
            }
        }
        finally
        {
            Array.Clear(things, 0, count);
            _closestDepth--;
        }

        if (best == null) RecordNegativeScanIfPending(capturedPending);
        __result = best;
        return false;
    }

    public static void ClosestThingGlobalReachablePostfix(Thing __result, ulong __state)
    {
        if (__state != 0UL && __result == null)
        {
            RecordNegativeScanIfPending(__state);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsKnownValidatorEquivalentSubset(Map map, ThingRequest thingReq, IEnumerable<Thing> customGlobalSearchSet, Predicate<Thing> validator)
    {
        if (validator == null || customGlobalSearchSet == null) return false;
        if (ReferenceEquals(customGlobalSearchSet, SharedBillGiversEnumerable)) return true;
        if (thingReq.group == ThingRequestGroup.BuildingArtificial)
        {
            ListerBuildingsRepairable lbr = map.listerBuildingsRepairable;
            if (lbr != null)
            {
                if (customGlobalSearchSet is List<Thing> lt)
                {
                    Dictionary<Faction, List<Thing>> rep = FieldAccess.ListerRepairablesLists(lbr);
                    if (rep != null)
                    {
                        foreach (KeyValuePair<Faction, List<Thing>> kv in rep)
                        {
                            if (ReferenceEquals(kv.Value, lt)) return true;
                        }
                    }
                }
                else if (customGlobalSearchSet is HashSet<Thing> hsRep)
                {
                    Dictionary<Faction, HashSet<Thing>> repSet = FieldAccess.ListerRepairablesSets(lbr);
                    if (repSet != null)
                    {
                        foreach (KeyValuePair<Faction, HashSet<Thing>> kv in repSet)
                        {
                            if (ReferenceEquals(kv.Value, hsRep)) return true;
                        }
                    }
                }
            }
            if (customGlobalSearchSet is HashSet<Thing> hsBm)
            {
                BreakdownManager bm = MapSpatialCache.GetBreakdownManagerFast(map);
                if (bm != null && ReferenceEquals(hsBm, bm.brokenDownThings)) return true;
            }
        }
        return false;
    }

    public static bool ClosestThingReachablePrefix(
        IntVec3 root,
        Map map,
        ThingRequest thingReq,
        PathEndMode peMode,
        TraverseParms traverseParams,
        float maxDistance,
        Predicate<Thing> validator,
        IEnumerable<Thing> customGlobalSearchSet,
        int searchRegionsMin,
        int searchRegionsMax,
        bool forceAllowGlobalSearch,
        RegionType traversableRegionTypes,
        bool ignoreEntirelyForbiddenRegions,
        bool lookInHaulSources,
        ref Thing __result,
        out ulong __state)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        ulong capturedPending = _closestDepth == 0 ? _pendingNegKey : 0UL;
        if (_closestDepth == 0)
        {
            _pendingNegKey = 0UL;
            ClearDoBillJobHandoff();
        }
        __state = capturedPending;

        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extClosestReachable || map == null)
        {
            return true;
        }
        if (ignoreEntirelyForbiddenRegions || traversableRegionTypes != RegionType.Set_Passable || _closestDepth > 0)
        {
            return true;
        }
        if (thingReq.group == ThingRequestGroup.Everything || thingReq.group == ThingRequestGroup.Nothing || !root.InBounds(map))
        {
            return true;
        }
        if (traverseParams.mode == TraverseMode.PassAllDestroyableThings ||
            traverseParams.mode == TraverseMode.PassAllDestroyablePlayerOwnedThings ||
            traverseParams.mode == TraverseMode.PassAllDestroyableThingsNotWater)
        {
            return true;
        }

        bool allowGlobal = searchRegionsMax < 0 || forceAllowGlobalSearch;
        if (!allowGlobal && (customGlobalSearchSet != null || (!thingReq.IsUndefined && !thingReq.CanBeFoundInRegion)))
        {
            return true;
        }

        // If a region-searchable thingReq AND customGlobalSearchSet are both supplied, vanilla runs RegionwiseBFSWorker on thingReq FIRST —
        // UNLESS searchRegionsMax < 0 and customGlobalSearchSet is a known exact validator-equivalent subset of thingReq!
        bool isSubsetWithRegionReq = !thingReq.IsUndefined && thingReq.CanBeFoundInRegion && customGlobalSearchSet != null;
        if (isSubsetWithRegionReq &&
            !(searchRegionsMax < 0 && IsKnownValidatorEquivalentSubset(map, thingReq, customGlobalSearchSet, validator)))
        {
            return true;
        }

        // Vanilla ClosestThingReachable only searches IHaulSources inside RegionwiseBFSWorker, not ClosestThing_Global.
        // Yield directly when lookInHaulSources is requested on a region-searchable path (no stale HasAnyHaulSource cache!).
        if (lookInHaulSources && (!allowGlobal || (!thingReq.IsUndefined && thingReq.CanBeFoundInRegion)))
        {
            return true;
        }

        IEnumerable<Thing> candidates = customGlobalSearchSet ?? (!thingReq.IsUndefined ? map.listerThings.ThingsMatching(thingReq) : null);

        // 16x16 spatial chunk expanding-ring fast-path for List<Thing> / HashSet<Thing> / List<Building> (>= 160 map-managed or >= 512 ad-hoc)
        if (allowGlobal &&
            !isSubsetWithRegionReq &&
            SpatialChunkIndex.IsSupportedCollection(map, candidates, hasPriorityGetter: false, out int chunkCandCount) &&
            (thingReq.IsUndefined || !thingReq.CanBeFoundInRegion || chunkCandCount <= 1200))
        {
            _closestDepth++;
            bool handled;
            Thing chunkBest;
            try
            {
                handled = SpatialChunkIndex.TrySearchClosestCollection(
                    root,
                    map,
                    candidates,
                    checkReachability: true,
                    reachUseSpawnedParent: false,
                    peMode,
                    traverseParams,
                    maxDistance,
                    validator,
                    priorityGetter: null,
                    lookInHaulSources: false,
                    careAboutHaulSourceEnabled: false,
                    allowHaulableInventory: true,
                    out chunkBest);
            }
            finally
            {
                _closestDepth--;
            }
            if (handled)
            {
                __state = 0UL;
                if (chunkBest == null) RecordNegativeScanIfPending(capturedPending);
                __result = chunkBest;
                return false;
            }
        }

        int totalCount = -1;
        IReadOnlyList<Thing> roList = candidates as IReadOnlyList<Thing>;
        ICollection<Thing> col = null;
        if (roList != null)
        {
            totalCount = roList.Count;
        }
        else if (ReferenceEquals(candidates, SharedBillGiversEnumerable) && !_sharedBillBufferInUse)
        {
            roList = SharedBillGiversBuffer;
            totalCount = SharedBillGiversBuffer.Count;
        }
        else if (candidates is ICollection<Thing> c)
        {
            col = c;
            totalCount = c.Count;
        }
        else if (candidates != null && allowGlobal)
        {
            // Materialize bounded yield-return WorkGiver_Scanner iterators directly into our distance-sort buffer, avoiding wasted 30-region BFS!
            ulong[] keys = _tSortKeys ??= new ulong[1280];
            Thing[] things = _tSortThings ??= new Thing[1280];
            EnsureSortCapacity(ref keys, ref things, 1280);
            float maxDistSq = maxDistance * maxDistance;
            int count = 0;
            uint ord = 0;
            bool anySeen = false;
            bool overflow = false;

            foreach (Thing t in candidates)
            {
                anySeen = true;
                if (t == null) continue;
                bool spawned = t.Spawned;
                if (!spawned && !HaulAIUtility.IsInHaulableInventory(t)) continue;
                int dSq = (root - (spawned ? t.Position : t.PositionHeld)).LengthHorizontalSquared;
                if (dSq <= maxDistSq)
                {
                    if (count >= 1200)
                    {
                        overflow = true;
                        break;
                    }
                    keys[count] = ((ulong)(uint)dSq << 32) | ord++;
                    things[count] = t;
                    count++;
                }
            }

            if (overflow)
            {
                Array.Clear(things, 0, count);
                return true;
            }
            if (!anySeen || count == 0)
            {
                __state = 0UL;
                RecordNegativeScanIfPending(capturedPending);
                __result = null;
                return false;
            }
            if (count > 1)
            {
                Array.Sort(keys, things, 0, count);
            }

            _closestDepth++;
            Thing bestIter = null;
            try
            {
                Reachability reach = map.reachability;
                for (int i = 0; i < count; i++)
                {
                    Thing cand = things[i];
                    if (reach.CanReach(root, cand, peMode, traverseParams) && (validator == null || validator(cand)))
                    {
                        bestIter = cand;
                        break;
                    }
                }
            }
            finally
            {
                Array.Clear(things, 0, count);
                _closestDepth--;
            }

            __state = 0UL;
            if (bestIter == null) RecordNegativeScanIfPending(capturedPending);
            __result = bestIter;
            return false;
        }

        if (totalCount >= 0)
        {
            if (totalCount == 0)
            {
                __state = 0UL;
                RecordNegativeScanIfPending(capturedPending);
                __result = null;
                return false;
            }

            // Covers both global searches (<= 1200, including 400+ haulables!) and bounded searches (<= 900)
            if ((allowGlobal && totalCount <= 1200) || (!allowGlobal && totalCount <= 900))
            {
                ulong[] keys = _tSortKeys ??= new ulong[1024];
                Thing[] things = _tSortThings ??= new Thing[1024];
                EnsureSortCapacity(ref keys, ref things, totalCount);

                float maxDistSq = maxDistance * maxDistance;
                int count = 0;
                uint ord = 0;

                if (roList != null)
                {
                    for (int i = 0; i < totalCount; i++)
                    {
                        Thing t = roList[i];
                        if (t == null) continue;
                        bool spawned = t.Spawned;
                        if (!spawned && (!allowGlobal || !HaulAIUtility.IsInHaulableInventory(t))) continue;
                        int dSq = (root - (spawned ? t.Position : t.PositionHeld)).LengthHorizontalSquared;
                        if (dSq <= maxDistSq)
                        {
                            keys[count] = ((ulong)(uint)dSq << 32) | ord++;
                            things[count] = t;
                            count++;
                        }
                    }
                }
                else
                {
                    foreach (Thing t in col)
                    {
                        if (t == null) continue;
                        bool spawned = t.Spawned;
                        if (!spawned && (!allowGlobal || !HaulAIUtility.IsInHaulableInventory(t))) continue;
                        int dSq = (root - (spawned ? t.Position : t.PositionHeld)).LengthHorizontalSquared;
                        if (dSq <= maxDistSq)
                        {
                            keys[count] = ((ulong)(uint)dSq << 32) | ord++;
                            things[count] = t;
                            count++;
                        }
                    }
                }

                if (count == 0)
                {
                    __state = 0UL;
                    RecordNegativeScanIfPending(capturedPending);
                    __result = null;
                    return false;
                }

                if (!allowGlobal)
                {
                    // [H-7] Strictly honor searchRegionsMax when !allowGlobal:
                    // Only resolve via Euclidean fast-path while the closest sorted candidates lie inside rRoot itself (0 region hops).
                    // As soon as any candidate is outside rRoot (e.g. across a dividing wall requiring N region transitions),
                    // stop BEFORE calling validator on out-of-region items and delegate cleanly to vanilla RegionwiseBFSWorker!
                    if (searchRegionsMax <= 0)
                    {
                        Array.Clear(things, 0, count);
                        return true;
                    }
                    Region rRoot = map.regionGrid.GetValidRegionAt_NoRebuild(root);
                    if (rRoot == null || (rRoot.type & RegionType.Set_Passable) == 0 || (!rRoot.IsDoorway && !rRoot.Allows(traverseParams, isDestination: true)))
                    {
                        Array.Clear(things, 0, count);
                        return true;
                    }

                    if (count > 1)
                    {
                        Array.Sort(keys, things, 0, count);
                    }

                    _closestDepth++;
                    Thing sameRegBest = null;
                    bool hitOutOfRootRegion = false;
                    try
                    {
                        Reachability reach = map.reachability;
                        for (int i = 0; i < count; i++)
                        {
                            Thing cand = things[i];
                            if ((root - cand.Position).LengthHorizontalSquared >= maxDistSq) continue;
                            Region rCand = map.regionGrid.GetValidRegionAt_NoRebuild(cand.Position);
                            if (rCand != rRoot)
                            {
                                hitOutOfRootRegion = true;
                                break;
                            }
                            if (reach.CanReach(root, cand, peMode, traverseParams) && (validator == null || validator(cand)))
                            {
                                sameRegBest = cand;
                                break;
                            }
                        }
                    }
                    finally
                    {
                        Array.Clear(things, 0, count);
                        _closestDepth--;
                    }

                    if (sameRegBest != null || !hitOutOfRootRegion)
                    {
                        __state = 0UL;
                        if (sameRegBest == null) RecordNegativeScanIfPending(capturedPending);
                        __result = sameRegBest;
                        return false;
                    }

                    return true;
                }

                if (count > 1)
                {
                    Array.Sort(keys, things, 0, count);
                }

                _closestDepth++;
                Thing best = null;
                try
                {
                    Reachability reach = map.reachability;
                    // Preserve vanilla RegionwiseBFSWorker 0-hop same-region priority so pawns never pick a cross-wall target over a same-room target!
                    Region rLocal = (isSubsetWithRegionReq && searchRegionsMin <= 0 && count > 1)
                        ? map.regionGrid.GetValidRegionAt_NoRebuild(root)
                        : null;
                    if (rLocal != null && (rLocal.type & RegionType.Set_Passable) != 0)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            Thing cand = things[i];
                            if (!cand.Spawned || !thingReq.Accepts(cand)) continue;
                            Region rCand = map.regionGrid.GetValidRegionAt_NoRebuild(cand.Position);
                            if (rCand != rLocal &&
                                !(peMode == PathEndMode.InteractionCell && cand.def.hasInteractionCell &&
                                  cand.InteractionCell.InBounds(map) && map.regionGrid.GetValidRegionAt_NoRebuild(cand.InteractionCell) == rLocal))
                            {
                                continue;
                            }
                            if (reach.CanReach(root, cand, peMode, traverseParams) && (validator == null || validator(cand)))
                            {
                                best = cand;
                                break;
                            }
                        }
                    }

                    if (best == null)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            Thing cand = things[i];
                            if (isSubsetWithRegionReq && !thingReq.Accepts(cand)) continue;
                            if (reach.CanReach(root, cand, peMode, traverseParams) && (validator == null || validator(cand)))
                            {
                                best = cand;
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    Array.Clear(things, 0, count);
                    _closestDepth--;
                }

                __state = 0UL;
                if (best == null) RecordNegativeScanIfPending(capturedPending);
                __result = best;
                return false;
            }
        }

        return true;
    }

    public static void ClosestThingReachablePostfix(Thing __result, ulong __state)
    {
        if (__state != 0UL && __result == null)
        {
            RecordNegativeScanIfPending(__state);
        }
    }

    private static void EnsureSortCapacity(ref ulong[] keys, ref Thing[] things, int needed)
    {
        if (keys.Length < needed)
        {
            int newCap = Math.Max(needed * 2, 2048);
            keys = _tSortKeys = new ulong[newCap];
            things = _tSortThings = new Thing[newCap];
        }
    }

    // --- 4. Full Reachability.CanReach Cache (Cells + Things!) ---
    public static bool CanReachPrefix(
        Reachability __instance,
        IntVec3 start,
        LocalTargetInfo dest,
        PathEndMode peMode,
        TraverseParms traverseParams,
        ref bool __result,
        out ulong __state)
    {
        __state = 0UL;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableWorkGiverOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extCanReach)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }
        if (ReachabilityWorking(__instance) || !dest.IsValid)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread && dest.IsValid)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        Map map = ReachabilityMap(__instance);
        if (map == null || !start.InBounds(map) || !dest.Cell.InBounds(map))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }
        if (traverseParams.pawn != null && (!traverseParams.pawn.Spawned || traverseParams.pawn.Map != map))
        {
            __result = false;
            return false;
        }
        if (dest.HasThing && dest.Thing.MapHeld != map)
        {
            __result = false;
            return false;
        }

        if (_extCanReachImmediate && ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        if (ReachabilityImmediate.CanReachImmediate(start, dest, map, peMode, traverseParams.pawn))
        {
            __result = true;
            return false;
        }

        if (map.regionAndRoomUpdater.AnythingToRebuild)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            if (!ParallelPreTickEngine.InParallelPhase && UnityData.IsInMainThread)
            {
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
        }

        // Vanilla Reachability.CanUseCache returns false for water-avoiding modes because shallow water does not split 12x12 regions!
        if (traverseParams.mode == TraverseMode.NoPassClosedDoorsOrWater ||
            traverseParams.mode == TraverseMode.PassAllDestroyableThingsNotWater)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        Region rStart = map.regionGrid.GetValidRegionAt_NoRebuild(start);
        bool fenceRestricted = traverseParams.fenceBlocked && !traverseParams.canBashFences;
        if (rStart == null || !rStart.type.Passable() || (fenceRestricted && rStart.type == RegionType.Fence))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        Region rDest = map.regionGrid.GetValidRegionAt_NoRebuild(dest.Cell);
        bool unrestrictedDanger = traverseParams.maxDanger == Danger.Deadly ||
                                  (traverseParams.pawn != null && traverseParams.pawn.Position == start);
        if (!fenceRestricted && unrestrictedDanger && rStart.District != null)
        {
            if (rDest != null && rDest.type.Passable() && rStart.District == rDest.District &&
                (peMode == PathEndMode.OnCell || peMode == PathEndMode.Touch || peMode == PathEndMode.ClosestTouch))
            {
                __result = true;
                return false;
            }
            if ((rDest == null || !rDest.type.Passable()) &&
                (peMode == PathEndMode.Touch || peMode == PathEndMode.ClosestTouch) &&
                (!dest.HasThing || (dest.Thing.def.size.x == 1 && dest.Thing.def.size.z == 1)))
            {
                // Cardinal neighbors of a 1x1 cell are never corners, and a RegionType.Normal region in rStart.District shares the exact same Room/Danger!
                District startDist = rStart.District;
                IntVec3 dc = dest.Cell;
                int mapX = map.Size.x;
                int mapZ = map.Size.z;
                RegionGrid rg = map.regionGrid;
                if ((dc.z + 1 < mapZ && rg.GetValidRegionAt_NoRebuild(new IntVec3(dc.x, 0, dc.z + 1)) is { type: RegionType.Normal } rn && rn.District == startDist) ||
                    (dc.x + 1 < mapX && rg.GetValidRegionAt_NoRebuild(new IntVec3(dc.x + 1, 0, dc.z)) is { type: RegionType.Normal } re && re.District == startDist) ||
                    (dc.z - 1 >= 0 && rg.GetValidRegionAt_NoRebuild(new IntVec3(dc.x, 0, dc.z - 1)) is { type: RegionType.Normal } rs && rs.District == startDist) ||
                    (dc.x - 1 >= 0 && rg.GetValidRegionAt_NoRebuild(new IntVec3(dc.x - 1, 0, dc.z)) is { type: RegionType.Normal } rw && rw.District == startDist))
                {
                    __result = true;
                    return false;
                }
            }
            if (peMode == PathEndMode.InteractionCell && dest.HasThing && dest.Thing.Spawned)
            {
                IntVec3 ic = dest.Thing.InteractionCell;
                if (ic.InBounds(map))
                {
                    Region rIc = map.regionGrid.GetValidRegionAt_NoRebuild(ic);
                    if (rIc != null && rIc.type == RegionType.Normal && rIc.District == rStart.District)
                    {
                        __result = true;
                        return false;
                    }
                }
            }
        }

        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        // Build exact dest token: ONLY RegionType.Normal passable 1x1 cells/things safely share region-level reachability;
        // ImpassableFreeAirExchange (deep water), Fence, Portal, multi-tile, and null-region cells key by exact cell/thing!
        uint destToken;
        if (dest.HasThing)
        {
            Thing dt = dest.Thing;
            if (rDest != null && rDest.type == RegionType.Normal && dt.def.passability != Traversability.Impassable && dt.def.size.x == 1 && dt.def.size.z == 1 && peMode != PathEndMode.InteractionCell)
            {
                destToken = (uint)rDest.id;
            }
            else
            {
                destToken = 0x80000000u | (uint)((dt.thingIDNumber ^ (dest.Cell.x * 73856093) ^ (dest.Cell.z * 19349663) ^ (dt.Rotation.AsInt * 83492791)) & 0x7FFFFFFF);
            }
        }
        else if (rDest != null && rDest.type == RegionType.Normal)
        {
            destToken = (uint)rDest.id;
        }
        else
        {
            destToken = 0x40000000u | (uint)map.cellIndices.CellToIndex(dest.Cell);
        }

        ulong key = BuildReachKey(map, rStart.id, destToken, peMode, traverseParams);
        int idx = (int)((key * 0x9E3779B97F4A7C15UL >> 49) & ReachCacheMask);
        ref ReachSlot slot = ref ReachCache[idx];
        if (slot.Key == key && slot.Epoch == _reachEpoch && FieldAccess.IsTickValid(ticksGame, slot.ExpireTick, 90))
        {
            __result = slot.Result;
            return false;
        }

        // Never enter stateful Reachability.CanReach BFS concurrently during the multi-core worker phase!
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }

        __state = key;
        return true;
    }

    public static void CanReachPostfix(bool __result, ulong __state)
    {
        if (__state == 0UL) return;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return;
        int idx = (int)((__state * 0x9E3779B97F4A7C15UL >> 49) & ReachCacheMask);
        ref ReachSlot slot = ref ReachCache[idx];
        slot.Key = __state;
        slot.Epoch = _reachEpoch;
        slot.ExpireTick = ticksGame + 90;
        slot.Result = __result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong BuildReachKey(Map map, int startRegId, uint destToken, PathEndMode peMode, TraverseParms tp)
    {
        // Collision-free 64-bit multiplicative mix: preserves full 32-bit startRegId (>= 1M regions) and full 32-bit destToken without bit overlap!
        const ulong m1 = 0x9E3779B97F4A7C15UL;
        const ulong m2 = 0xBF58476D1CE4E5B9UL;
        int mapIdx = map?.Index ?? 0;
        ulong k = (((ulong)(uint)startRegId << 32) | destToken) * m1;
        uint flags = (uint)(byte)mapIdx |
                     ((uint)(byte)peMode << 8) |
                     ((uint)(byte)tp.mode << 12) |
                     ((uint)(byte)tp.maxDanger << 16) |
                     (tp.canBashDoors ? (1u << 20) : 0u) |
                     (tp.canBashFences ? (1u << 21) : 0u) |
                     (tp.fenceBlocked ? (1u << 22) : 0u) |
                     (tp.alwaysUseAvoidGrid ? (1u << 23) : 0u);
        k = (k ^ flags) * m2;

        Pawn p = tp.pawn;
        if (p != null)
        {
            uint pawnId = (uint)p.thingIDNumber;
            uint pVer = PawnReachEpoch[pawnId & 4095];
            k ^= (((ulong)pVer << 32) | pawnId) * m1;
            if (tp.maxDanger < Danger.Deadly && map != null && p.Spawned && p.Map == map)
            {
                int pawnRegId = map.regionGrid.GetValidRegionAt_NoRebuild(p.Position)?.id ?? -1;
                k = (k ^ (uint)(pawnRegId + 1)) * m2;
            }
        }
        k ^= k >> 32;
        return k == 0UL ? 1UL : k;
    }

    // --- 5. PawnUtility.EnemiesAreNearby O(1) Fast-Path + Region BFS Cache (Peaceful + Active Combat!) ---
    public static bool EnemiesAreNearbyPrefix(Pawn pawn, int regionsToScan, bool passDoors, float maxDistance, int maxCount, bool invisible, ref bool __result, out ulong __state)
    {
        __state = 0UL;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableCombatTargetCaching || ModCompatibility.MultiFloorSingleMapActive || _extEnemiesAreNearby || pawn?.Map == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        Faction fac = pawn.Faction;
        if (fac == null || pawn.InAggroMentalState || PrisonBreakUtility.IsPrisonBreaking(pawn) || (ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(pawn)))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }

        Map map = pawn.Map;
        AttackTargetsCache atc = map.attackTargetsCache;
        if (atc == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }

        HashSet<IAttackTarget> hostiles = atc.TargetsHostileToFaction(fac);
        if (hostiles.Count == 0 &&
            AttackCacheAggroPawns(atc).Count == 0 &&
            AttackCacheFactionless(atc).Count == 0 &&
            !(fac == Faction.OfPlayer && HasActiveInternalRebellionLord(map)))
        {
            __result = false;
            return false;
        }

        if (!pawn.Spawned || !FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }

        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
        if (fac == Faction.OfPlayer && data != null && data.PreparedTick == ticksGame)
        {
            if (data.PlayerHasZeroHostiles)
            {
                __result = false;
                return false;
            }
            if (maxDistance > 0f && maxDistance < 5000f)
            {
                int rad = (int)Math.Ceiling(maxDistance);
                IntVec3 pPos = pawn.Position;
                if (pPos.x < data.HostileMinX - rad || pPos.x > data.HostileMaxX + rad ||
                    pPos.z < data.HostileMinZ - rad || pPos.z > data.HostileMaxZ + rad)
                {
                    __result = false;
                    return false;
                }
            }
        }

        Region rPawn = map.regionGrid.GetValidRegionAt_NoRebuild(pawn.Position);
        if (rPawn == null)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }

        bool fenceBlocked = !passDoors && pawn.FenceBlocked;

        // During raids: if maxCount == 1 & regionsToScan >= 9 & !fenceBlocked, check if any hostile is in the same District within 15 tiles
        if (maxCount == 1 && regionsToScan >= 9 && !fenceBlocked)
        {
            District dPawn = rPawn.District;
            if (dPawn != null)
            {
                float maxAllowedSq = maxDistance > 0f ? Math.Min(225f, maxDistance * maxDistance) : 225f;
                IntVec3 pPos = pawn.Position;
                foreach (IAttackTarget target in hostiles)
                {
                    Thing t = target?.Thing;
                    if (t == null || !t.Spawned) continue;
                    if ((t.Position - pPos).LengthHorizontalSquared <= maxAllowedSq)
                    {
                        Region rTarg = map.regionGrid.GetValidRegionAt_NoRebuild(t.Position);
                        if (rTarg != null && rTarg.District == dPawn && t.HostileTo(pawn) && (invisible || t is not Pawn tp || !tp.IsPsychologicallyInvisible()))
                        {
                            __result = true;
                            return false;
                        }
                    }
                }
            }
        }

        int enemiesEpoch = data != null ? (_reachEpoch ^ (data.HostileEpoch * 397)) : _reachEpoch;

        // Cache region-level EnemiesAreNearby BFS results when maxDistance <= 0f (e.g. MindStateTickInterval 18/24-region scans!)
        if (maxDistance <= 0f && !PrisonBreakUtility.IsPrisonBreaking(pawn) && (!ModsConfig.IdeologyActive || !SlaveRebellionUtility.IsRebelling(pawn)))
        {
            ulong eKey = (uint)rPawn.id |
                         ((ulong)(ushort)(fac.loadID & 0xFFFF) << 20) |
                         ((ulong)(byte)(regionsToScan & 0xFF) << 36) |
                         ((ulong)(byte)(maxCount & 0x3F) << 44) |
                         ((ulong)(byte)map.Index << 50);
            if (passDoors) eKey ^= 0x1000000000000000UL;
            if (invisible) eKey ^= 0x2000000000000000UL;
            if (fenceBlocked) eKey ^= 0x4000000000000000UL;
            if (eKey == 0UL) eKey = 1UL;

            int eIdx = (int)(((eKey * 0x9E3779B97F4A7C15UL) >> 52) & EnemiesCacheMask);
            ref ReachSlot eSlot = ref EnemiesNearbyCache[eIdx];
            if (eSlot.Key == eKey && eSlot.Epoch == enemiesEpoch && FieldAccess.IsTickValid(ticksGame, eSlot.ExpireTick, 45))
            {
                __result = eSlot.Result;
                return false;
            }
            __state = eKey;
        }

        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }

        // Zero-allocation BFS fallback (eliminates 2 closures + display class per EnemiesAreNearby cache miss!)
        EnemiesNearbyBfsContext prevEnemiesCtx = _tEnemiesCtx;
        try
        {
            _tEnemiesCtx = new EnemiesNearbyBfsContext
            {
                Pawn = pawn,
                PawnPos = pawn.Position,
                Tp = passDoors ? TraverseParms.For(TraverseMode.PassDoors) : TraverseParms.For(pawn),
                MaxDistSq = maxDistance > 0f ? (maxDistance * maxDistance) : 0f,
                MaxCount = maxCount,
                Count = 0,
                HasMaxDist = maxDistance > 0f,
                Invisible = invisible
            };
            RegionTraverser.BreadthFirstTraverse(pawn.Position, map, _enemiesEntryPred, _enemiesRegionProc, regionsToScan);
            __result = _tEnemiesCtx.Count >= maxCount;
            if (__state != 0UL)
            {
                int eIdx = (int)(((__state * 0x9E3779B97F4A7C15UL) >> 52) & EnemiesCacheMask);
                ref ReachSlot eSlot = ref EnemiesNearbyCache[eIdx];
                eSlot.Key = __state;
                eSlot.Epoch = enemiesEpoch;
                eSlot.ExpireTick = ticksGame + 45;
                eSlot.Result = __result;
                __state = 0UL;
            }
            return false;
        }
        finally
        {
            _tEnemiesCtx = prevEnemiesCtx;
        }
    }

    private static bool EnemiesNearbyEntryCore(Region from, Region to)
    {
        return to.Allows(_tEnemiesCtx.Tp, isDestination: false);
    }

    private static bool EnemiesNearbyProcCore(Region r)
    {
        ref EnemiesNearbyBfsContext ctx = ref _tEnemiesCtx;
        List<Thing> list = r.ListerThings.ThingsInGroup(ThingRequestGroup.AttackTarget);
        int len = list.Count;
        Pawn pawn = ctx.Pawn;
        IntVec3 pPos = ctx.PawnPos;
        bool hasMaxDist = ctx.HasMaxDist;
        float maxDistSq = ctx.MaxDistSq;
        bool invisible = ctx.Invisible;
        for (int i = 0; i < len; i++)
        {
            Thing thing = list[i];
            if ((!hasMaxDist || (thing.Position - pPos).LengthHorizontalSquared <= maxDistSq) &&
                thing.HostileTo(pawn) &&
                (invisible || thing is not Pawn pawn2 || !pawn2.IsPsychologicallyInvisible()))
            {
                ctx.Count++;
            }
        }
        return ctx.Count >= ctx.MaxCount;
    }

    public static void EnemiesAreNearbyPostfix(Pawn pawn, bool __result, ulong __state)
    {
        if (__state == 0UL) return;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return;
        MapSpatialCache.MapData data = MapSpatialCache.GetIfPresent(pawn?.Map);
        int enemiesEpoch = data != null ? (_reachEpoch ^ (data.HostileEpoch * 397)) : _reachEpoch;
        int eIdx = (int)(((__state * 0x9E3779B97F4A7C15UL) >> 52) & EnemiesCacheMask);
        ref ReachSlot eSlot = ref EnemiesNearbyCache[eIdx];
        eSlot.Key = __state;
        eSlot.Epoch = enemiesEpoch;
        eSlot.ExpireTick = ticksGame + 45;
        eSlot.Result = __result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BuildCanHitKey(Verb verb, Thing caster, Map map, MapSpatialCache.MapData mData, IntVec3 root, LocalTargetInfo targ)
    {
        int casterVer = FastStatCache.GetThingVersion(caster);
        IntVec3 destCell = targ.Cell;
        int targId = targ.HasThing ? targ.Thing.thingIDNumber : 0;
        int targRot = targ.HasThing ? targ.Thing.Rotation.AsInt : 0;
        bool targInvis = targ.Pawn != null && targ.Pawn.IsPsychologicallyInvisible();

        ulong key = (uint)RuntimeHelpers.GetHashCode(verb);
        ulong coords = (ulong)(uint)(root.x & 0x1FF) |
                       ((ulong)(uint)(root.z & 0x1FF) << 9) |
                       ((ulong)(uint)(destCell.x & 0x1FF) << 18) |
                       ((ulong)(uint)(destCell.z & 0x1FF) << 27) |
                       ((ulong)(uint)(targRot & 3) << 36);
        key ^= coords * 0x9E3779B97F4A7C15UL;
        key ^= ((ulong)(uint)targId << 32) ^ ((ulong)(ushort)casterVer << 16) ^ (uint)map.Index;
        if (targInvis) key ^= 0x8000000000000000UL ^ ((ulong)(uint)mData.HostileEpoch * 0xBF58476D1CE4E5B9UL);
        return key == 0UL ? 1UL : key;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadCachedCanHitThreadSafe(Verb verb, IntVec3 root, LocalTargetInfo targ, int ticksGame, out bool canHit)
    {
        canHit = false;
        if (ModCompatibility.MultiFloorSingleMapActive || _extVerbCanHitTargetFrom || verb is not Verb_LaunchProjectile || verb.verbProps?.mustCastOnOpenGround == true || !targ.IsValid) return false;
        Thing caster = verb.caster;
        Map map = caster?.Map;
        if (map == null) return false;
        MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
        if (mData == null || mData.HasActiveGas || (map.gasGrid != null && map.gasGrid.CalculateGasEffects)) return false;

        ulong key = BuildCanHitKey(verb, caster, map, mData, root, targ);
        int slotIdx = (int)(((key * 0xBF58476D1CE4E5B9UL) >> 51) & CanHitCacheMask);
        ref SeqCanHitSlot slot = ref CanHitTargetCache[slotIdx];

        uint seq1 = System.Threading.Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) != 0u) return false;
        ulong k = slot.Key;
        int ep = slot.Epoch;
        int exp = slot.ExpireTick;
        bool res = slot.Result;
        System.Threading.Thread.MemoryBarrier();
        uint seq2 = System.Threading.Volatile.Read(ref slot.Seq);
        if (seq1 == seq2 && k == key && ep == mData.ObstacleEpoch && FieldAccess.IsTickValid(ticksGame, exp, 24))
        {
            canHit = res;
            return true;
        }
        return false;
    }

    [ThreadStatic]
    private static List<IntVec3> _tGenAdjResult;

    private static System.Reflection.MethodInfo _miGenAdj8Cell;
    private static System.Reflection.MethodInfo _miGenAdj8Rect;
    private static System.Reflection.MethodInfo _miGenAdjCardCell;
    private static System.Reflection.MethodInfo _miGenAdjCardRect;
    private static volatile bool _extGenAdjFast;

    internal static bool HasExternalGenAdjFastPatch => _extGenAdjFast;

    public static bool GenAdjFast8WayCellPrefix(IntVec3 root, ref List<IntVec3> __result)
    {
        bool shouldDefer = ParallelPreTickEngine.ShouldDeferToMainThread;
        if (!shouldDefer && ParallelPreTickEngine.IsMainThreadFast) return true;
        if (_extGenAdjFast)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        List<IntVec3> list = _tGenAdjResult ??= new List<IntVec3>(24);
        list.Clear();
        for (int i = 0; i < 8; i++)
        {
            list.Add(root + GenAdj.AdjacentCells[i]);
        }
        __result = list;
        return false;
    }

    public static bool GenAdjFast8WayRectPrefix(IntVec3 thingCenter, Rot4 thingRot, IntVec2 thingSize, ref List<IntVec3> __result)
    {
        bool shouldDefer = ParallelPreTickEngine.ShouldDeferToMainThread;
        if (!shouldDefer && ParallelPreTickEngine.IsMainThreadFast) return true;
        if (_extGenAdjFast)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (thingSize.x == 1 && thingSize.z == 1)
        {
            return GenAdjFast8WayCellPrefix(thingCenter, ref __result);
        }
        List<IntVec3> list = _tGenAdjResult ??= new List<IntVec3>(24);
        list.Clear();
        GenAdj.AdjustForRotation(ref thingCenter, ref thingSize, thingRot);
        int num = thingCenter.x - (thingSize.x - 1) / 2 - 1;
        int num2 = num + thingSize.x + 1;
        int num3 = thingCenter.z - (thingSize.z - 1) / 2 - 1;
        int num4 = num3 + thingSize.z + 1;
        IntVec3 item = new IntVec3(num - 1, 0, num3);
        do { item.x++; list.Add(item); } while (item.x < num2);
        do { item.z++; list.Add(item); } while (item.z < num4);
        do { item.x--; list.Add(item); } while (item.x > num);
        do { item.z--; list.Add(item); } while (item.z > num3 + 1);
        __result = list;
        return false;
    }

    public static bool GenAdjFastCardinalCellPrefix(IntVec3 root, ref List<IntVec3> __result)
    {
        bool shouldDefer = ParallelPreTickEngine.ShouldDeferToMainThread;
        if (!shouldDefer && ParallelPreTickEngine.IsMainThreadFast) return true;
        if (_extGenAdjFast)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        List<IntVec3> list = _tGenAdjResult ??= new List<IntVec3>(24);
        list.Clear();
        for (int i = 0; i < 4; i++)
        {
            list.Add(root + GenAdj.CardinalDirections[i]);
        }
        __result = list;
        return false;
    }

    public static bool GenAdjFastCardinalRectPrefix(IntVec3 thingCenter, Rot4 thingRot, IntVec2 thingSize, ref List<IntVec3> __result)
    {
        bool shouldDefer = ParallelPreTickEngine.ShouldDeferToMainThread;
        if (!shouldDefer && ParallelPreTickEngine.IsMainThreadFast) return true;
        if (_extGenAdjFast)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (thingSize.x == 1 && thingSize.z == 1)
        {
            return GenAdjFastCardinalCellPrefix(thingCenter, ref __result);
        }
        List<IntVec3> list = _tGenAdjResult ??= new List<IntVec3>(24);
        list.Clear();
        GenAdj.AdjustForRotation(ref thingCenter, ref thingSize, thingRot);
        int num = thingCenter.x - (thingSize.x - 1) / 2 - 1;
        int num2 = num + thingSize.x + 1;
        int num3 = thingCenter.z - (thingSize.z - 1) / 2 - 1;
        int num4 = num3 + thingSize.z + 1;
        IntVec3 item = new IntVec3(num, 0, num3);
        do { item.x++; list.Add(item); } while (item.x < num2 - 1);
        item.x++;
        do { item.z++; list.Add(item); } while (item.z < num4 - 1);
        item.z++;
        do { item.x--; list.Add(item); } while (item.x > num + 1);
        item.x--;
        do { item.z--; list.Add(item); } while (item.z > num3 + 1);
        __result = list;
        return false;
    }

    public static void DeferToMainIfInParallelPhasePrefix()
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void DistrictOpenRoofCountStopAtWorkerGuardPrefix(District __instance, int threshold)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null)
        {
            int cnt = FieldAccess.DistrictCachedOpenRoofCount(__instance);
            if (cnt == -1 || (cnt < threshold && FieldAccess.DistrictCachedOpenRoofState(__instance) != null))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
        }
    }

    public static void DistrictExposedVacuumCountWorkerGuardPrefix(District __instance, int threshold)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null)
        {
            int cnt = FieldAccess.DistrictCachedExposedCount(__instance);
            if (cnt == -1 || (cnt < threshold && FieldAccess.DistrictCachedExposedState(__instance) != null))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
        }
    }

    public static void DistrictCellCountWorkerGuardPrefix(District __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.DistrictCachedCellCount(__instance) == -1)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void RoomOpenRoofCountWorkerGuardPrefix(Room __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.RoomCachedOpenRoofCount(__instance) == -1)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void RoomExposedCountStopAtWorkerGuardPrefix(Room __instance, int threshold)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null)
        {
            int cachedThresh = FieldAccess.RoomCachedExposedThreshold(__instance);
            if (!(cachedThresh > 0 && cachedThresh <= threshold))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
        }
    }

    private static readonly Func<RimWorld.Planet.TileTemperaturesComp, System.Collections.IDictionary> GetTileTempCacheDict =
        BuildDictFieldGetter<RimWorld.Planet.TileTemperaturesComp>("cache");
    private static readonly Func<RimWorld.Planet.TileTemperaturesComp, System.Collections.IDictionary> GetTileTempUsedSlotsDict =
        BuildDictFieldGetter<RimWorld.Planet.TileTemperaturesComp>("usedSlots");
    private static readonly Func<object, int> GetTileTempTickCachesNeedReset = BuildCachedTileTempResetTickGetter();

    private static Func<object, int> BuildCachedTileTempResetTickGetter()
    {
        Type t = typeof(RimWorld.Planet.TileTemperaturesComp).GetNestedType("CachedTileTemperatureData", BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo fi = t != null ? AccessTools.Field(t, "tickCachesNeedReset") : null;
        if (fi == null || fi.FieldType != typeof(int)) return null;
        var dm = new System.Reflection.Emit.DynamicMethod(
            "RimTurbo_Get_CachedTileTemp_tickCachesNeedReset",
            typeof(int),
            new[] { typeof(object) },
            typeof(FastWorkAndSearchPatches).Module,
            skipVisibility: true);
        System.Reflection.Emit.ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, t);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, fi);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
    }

    private static Func<T, System.Collections.IDictionary> BuildDictFieldGetter<T>(string fieldName)
    {
        FieldInfo fi = AccessTools.Field(typeof(T), fieldName);
        if (fi == null) return null;
        var dm = new System.Reflection.Emit.DynamicMethod(
            $"RimTurbo_Get_{typeof(T).Name}_{fieldName}",
            typeof(System.Collections.IDictionary),
            new[] { typeof(T) },
            typeof(FastWorkAndSearchPatches).Module,
            skipVisibility: true);
        System.Reflection.Emit.ILGenerator il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, fi);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Func<T, System.Collections.IDictionary>)dm.CreateDelegate(typeof(Func<T, System.Collections.IDictionary>));
    }

    public static void TileTempRetrieveCachedDataWorkerGuardPrefix(RimWorld.Planet.TileTemperaturesComp __instance, RimWorld.Planet.PlanetTile tile)
    {
        if (!ParallelPreTickEngine.ShouldDeferToMainThread) return;
        if (__instance == null || !tile.Valid || GetTileTempCacheDict == null || GetTileTempUsedSlotsDict == null)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        PlanetLayerDef layerDef = tile.LayerDef;
        System.Collections.IDictionary cacheDict = GetTileTempCacheDict(__instance);
        System.Collections.IDictionary usedDict = GetTileTempUsedSlotsDict(__instance);
        if (layerDef == null ||
            cacheDict == null ||
            usedDict == null ||
            !cacheDict.Contains(layerDef) ||
            !usedDict.Contains(layerDef) ||
            cacheDict[layerDef] is not Array arr ||
            (uint)tile.tileId >= (uint)arr.Length)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        object entry = arr.GetValue(tile.tileId);
        if (entry == null ||
            GetTileTempTickCachesNeedReset == null ||
            !FieldAccess.TryGetPlayingTicks(out int ticksNow) ||
            GetTileTempTickCachesNeedReset(entry) <= ticksNow)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void RoomCellCountWorkerGuardPrefix(Room __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.RoomCachedCellCount(__instance) == -1)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void IdeoPreferredXenotypesWorkerGuardPrefix(Ideo __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.IdeoCachedPreferredXenotypes(__instance) == null)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void IdeoPreferredCustomXenotypesWorkerGuardPrefix(Ideo __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.IdeoCachedPreferredCustomXenotypes(__instance) == null)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void IdeoStyleForThingDefWorkerGuardPrefix(IdeoStyleTracker __instance, ThingDef thing)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && thing != null)
        {
            Dictionary<ThingDef, StyleCategoryPair> dict = FieldAccess.IdeoStyleForThingDef(__instance);
            if (dict == null || !dict.ContainsKey(thing))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
        }
    }

    public static void IdeoVeneratedAnimalsWorkerGuardPrefix(Ideo __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.IdeoCachedVeneratedAnimals(__instance) == null)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void IdeoRequiredScarsWorkerGuardPrefix(Ideo __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.IdeoRequiredScarsCached(__instance) == -1)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void IdeoObligationsActiveWorkerGuardPrefix(Ideo __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.IdeoColonistBelieverCountCached(__instance) == -1)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void RegionCellCountWorkerGuardPrefix(Region __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && FieldAccess.RegionCachedCellCount(__instance) == -1)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static bool TryRebuildDirtyRegionsPrefix(RegionAndRoomUpdater __instance)
    {
        if (__instance == null) return true;
        if (ModCompatibility.MultiFloorSingleMapActive)
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }
        Map map = FieldAccess.RegionUpdaterMap(__instance);
        bool initialized = FieldAccess.RegionUpdaterInitialized(__instance);
        bool anyDirty = map != null && map.regionDirtyer.AnyDirty;
        if (initialized && !anyDirty)
        {
            if (RimTurboMod.Settings.enableOptimizations && !_extTryRebuildDirtyRegions)
            {
                return false;
            }
            return true;
        }
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
        return true;
    }

    // --- 5b. Ranged Verb.CanHitTargetFrom Aiming Cache (Eliminates per-tick duplicate ShootLine raycasts during Stance_Warmup!) ---
    public static bool VerbCanHitTargetFromPrefix(Verb __instance, IntVec3 root, LocalTargetInfo targ, ref bool __result, out ulong __state)
    {
        __state = 0UL;
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableCombatTargetCaching ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extVerbCanHitTargetFrom ||
            ParallelPreTickEngine.ShouldDeferToMainThread ||
            ParallelPreTickEngine.InParallelPhase ||
            !UnityData.IsInMainThread ||
            __instance is not Verb_LaunchProjectile ||
            !targ.IsValid)
        {
            return true;
        }

        Thing caster = __instance.caster;
        Map map = caster?.Map;
        if (map == null || !caster.Spawned || root != caster.Position || !FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }

        if (__instance.verbProps?.mustCastOnOpenGround == true)
        {
            return true;
        }

        MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
        if (mData == null || mData.HasActiveGas || (map.gasGrid != null && map.gasGrid.CalculateGasEffects))
        {
            return true;
        }

        ulong key = BuildCanHitKey(__instance, caster, map, mData, root, targ);
        int slotIdx = (int)(((key * 0xBF58476D1CE4E5B9UL) >> 51) & CanHitCacheMask);
        ref SeqCanHitSlot slot = ref CanHitTargetCache[slotIdx];
        uint seq1 = System.Threading.Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            ulong k = slot.Key;
            int ep = slot.Epoch;
            int exp = slot.ExpireTick;
            bool res = slot.Result;
            System.Threading.Thread.MemoryBarrier();
            if (System.Threading.Volatile.Read(ref slot.Seq) == seq1 && k == key && ep == mData.ObstacleEpoch && FieldAccess.IsTickValid(ticksGame, exp, 24))
            {
                __result = res;
                return false;
            }
        }

        __state = key;
        return true;
    }

    public static void VerbCanHitTargetFromPostfix(Verb __instance, bool __result, ulong __state)
    {
        if (__state == 0UL) return;
        Map map = __instance?.caster?.Map;
        if (map == null || !FieldAccess.TryGetPlayingTicks(out int ticksGame)) return;
        MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
        if (mData == null) return;

        int slotIdx = (int)(((__state * 0xBF58476D1CE4E5B9UL) >> 51) & CanHitCacheMask);
        ref SeqCanHitSlot slot = ref CanHitTargetCache[slotIdx];
        uint cur = System.Threading.Volatile.Read(ref slot.Seq);
        if ((cur & 1u) != 0u) return;
        if (System.Threading.Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) != cur) return;
        slot.Key = __state;
        slot.Epoch = mData.ObstacleEpoch;
        slot.ExpireTick = ticksGame + 24;
        slot.Result = __result;
        System.Threading.Volatile.Write(ref slot.Seq, cur + 2u);
    }

    // --- 6. PawnUtility.PawnBlockingPathAt O(1) ShouldCollideWithPawns + PawnCountPerCell Fast-Path ---
    public static bool PawnBlockingPathAtPrefix(IntVec3 c, Pawn forPawn, bool forPathFinder, ref Pawn __result)
    {
        if (forPathFinder || !UnityData.IsInMainThread || ModCompatibility.MultiFloorSingleMapActive)
        {
            return true;
        }
        if (!RimTurboMod.Settings.enableOptimizations || _extPawnBlockingPathAt || forPawn?.Map == null)
        {
            return true;
        }
        if (!PawnUtility.ShouldCollideWithPawns(forPawn))
        {
            __result = null;
            return false;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            return true;
        }

        Map map = forPawn.Map;
        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
        if (data == null || data.PreparedTick != ticksGame) return true;

        int cellIdx = map.cellIndices.CellToIndex(c);
        if ((uint)cellIdx < (uint)data.PawnCountPerCell.Length)
        {
            byte cnt = data.PawnCountPerCell[cellIdx];
            if (cnt == 0 || (cnt == 1 && forPawn.Spawned && forPawn.Position == c))
            {
                __result = null;
                return false;
            }
        }
        return true;
    }

    public static void OnSlotGroupChanged()
    {
        _storageEpoch++;
        if (_storageEpoch <= 0) _storageEpoch = 1;
        BumpWorkEpoch();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ThingDef, bool> DefCustomAllowStackWithCache = new();

    private static bool DefHasCustomAllowStackWithComp(ThingDef def)
    {
        if (def?.comps == null || def.comps.Count == 0) return false;
        return DefCustomAllowStackWithCache.GetOrAdd(def, static d =>
        {
            List<CompProperties> comps = d.comps;
            if (comps == null) return false;
            for (int i = 0; i < comps.Count; i++)
            {
                Type cc = comps[i]?.compClass;
                if (cc == null || cc == typeof(ThingComp)) continue;
                MethodInfo m = cc.GetMethod(nameof(ThingComp.AllowStackWith), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Thing) }, null);
                if (m != null && m.DeclaringType != typeof(ThingComp))
                {
                    return true;
                }
            }
            return false;
        });
    }

    // --- 7. StoreUtility.TryFindBestBetterStoreCellFor Fast-Skip for Unaccepted or Full-Stockpile Simple Resource Defs ---
    public static bool TryFindBestBetterStoreCellForPrefix(
        Thing t,
        Pawn carrier,
        Map map,
        StoragePriority currentPriority,
        Faction faction,
        out IntVec3 foundCell,
        ref bool __result,
        out ulong __state)
    {
        __state = 0UL;
        foundCell = IntVec3.Invalid;
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableHaulAndStorageIndex ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extTryFindBestBetterStoreCellFor ||
            t == null ||
            map == null)
        {
            return true;
        }

        ThingDef def = t.def;
        Type thingType = t.GetType();
        if ((thingType == typeof(Thing) || thingType == typeof(ThingWithComps)) &&
            !def.MadeFromStuff &&
            !DefHasCustomAllowStackWithComp(def) &&
            !def.HasComp(typeof(CompQuality)) &&
            !def.HasComp(typeof(CompIngredients)) &&
            !def.HasComp(typeof(CompBiocodable)) &&
            (carrier == null || carrier.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap == null) &&
            FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            bool hasCarrier = carrier != null;
            MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
            int combinedEpoch = (_storageEpoch * 397) ^ (mData?.ItemChangeEpoch ?? 0) ^ (_workEpoch * 7919);
            int distId = t.Spawned
                ? GetColonyReachGroup(map, t.Position)
                : (carrier?.Spawned == true ? GetColonyReachGroup(map, carrier.Position) : 0);

            byte rotStage = (t is ThingWithComps twcRot && twcRot.GetComp<CompRottable>() is CompRottable rot)
                ? (byte)((int)rot.Stage + 1)
                : (byte)0;
            byte hpPct = (!def.useHitPoints || t.MaxHitPoints <= 0)
                ? (byte)101
                : (byte)UnityEngine.Mathf.Clamp(UnityEngine.Mathf.RoundToInt((float)t.HitPoints * 100f / t.MaxHitPoints), 0, 100);
            Danger carrierDanger = carrier?.NormalMaxDanger() ?? Danger.Deadly;

            ulong uKey = def.shortHash |
                         ((ulong)(ushort)(distId & 0xFFFF) << 16) |
                         ((ulong)(ushort)(faction?.loadID ?? 0xFFFF) << 32) |
                         ((ulong)(byte)currentPriority << 48) |
                         ((ulong)(byte)map.Index << 52) |
                         ((ulong)(byte)carrierDanger << 58);
            ulong extra = ((ulong)hpPct) | ((ulong)rotStage << 8) | (hasCarrier ? 0x10000UL : 0UL);
            uKey ^= extra * 0xBF58476D1CE4E5B9UL;
            if (hasCarrier) uKey |= 0x8000000000000000UL;
            else uKey &= 0x7FFFFFFFFFFFFFFFUL;
            if (uKey == 0UL) uKey = 1UL;

            int uIdx = (int)(((uKey * 0x9E3779B97F4A7C15UL) >> 52) & UnstorableMask);
            ref UnstorableSlot uSlot = ref UnstorableCache[uIdx];
            if (uSlot.Key == uKey && uSlot.Epoch == combinedEpoch && FieldAccess.IsTickValid(ticksGame, uSlot.ExpireTick, 30))
            {
                __result = false;
                return false;
            }

            List<SlotGroup> groups = map.haulDestinationManager.AllGroupsListInPriorityOrder;
            bool anyAccepts = false;
            for (int i = 0; i < groups.Count; i++)
            {
                SlotGroup sg = groups[i];
                StoragePriority prio = sg.Settings.Priority;
                if ((int)prio <= (int)currentPriority) break;
                if ((sg.parent is not Thing pt || pt.Faction == faction) && sg.parent.HaulDestinationEnabled && sg.Settings.AllowedToAccept(t))
                {
                    anyAccepts = true;
                    break;
                }
            }

            if (!anyAccepts)
            {
                uSlot.Key = uKey;
                uSlot.Epoch = combinedEpoch;
                uSlot.ExpireTick = ticksGame + 30;
                __result = false;
                return false;
            }

            // [C-3] Only record full-stockpile Postfix rejections into shared UnstorableCache when carrier == null AND
            // no temporary reservations are active on the map (personal carrier / reservation rejections must NEVER poison shared UnstorableCache!).
            if (!hasCarrier && !FastReservationCache.HasAnyActiveReservations(map))
            {
                __state = uKey;
            }
        }

        return true;
    }

    public static void TryFindBestBetterStoreCellForPostfix(Map map, bool __result, ulong __state)
    {
        if (__state == 0UL || __result || map == null || (__state & 0x8000000000000000UL) != 0UL) return;
        if (FastReservationCache.HasAnyActiveReservations(map)) return;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return;

        MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
        int combinedEpoch = (_storageEpoch * 397) ^ (mData?.ItemChangeEpoch ?? 0) ^ (_workEpoch * 7919);
        int uIdx = (int)(((__state * 0x9E3779B97F4A7C15UL) >> 52) & UnstorableMask);
        ref UnstorableSlot uSlot = ref UnstorableCache[uIdx];
        uSlot.Key = __state;
        uSlot.Epoch = combinedEpoch;
        uSlot.ExpireTick = ticksGame + 20;
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimTurbo.Core;

internal static class FieldAccess
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetPlayingTicks(out int ticksGame)
    {
        if (Current.ProgramState == ProgramState.Playing)
        {
            TickManager tm = Current.Game?.tickManager;
            if (tm != null)
            {
                ticksGame = tm.TicksGame;
                return true;
            }
        }
        ticksGame = -1;
        return false;
    }

    /// <summary>
    /// Bounded TTL check: returns true iff ticksGame is in [expireTick - maxTtl, expireTick].
    /// Rejects both forward expiration (ticksGame &gt; expireTick) AND backward save-reload rollback (ticksGame &lt; expireTick - maxTtl).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsTickValid(int ticksGame, int expireTick, int maxTtl) =>
        (uint)(expireTick - ticksGame) <= (uint)maxTtl;

    // Thing
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tickDelta")]
    public static extern ref int ThingTickDelta(Thing instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "mapIndexOrState")]
    public static extern ref sbyte ThingMapIndexOrState(Thing instance);

    // TickList & TickManager
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "realTimeToTickThrough")]
    public static extern ref float TickManagerRealTimeToTickThrough(TickManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "curTimeSpeed")]
    public static extern ref TimeSpeed TickManagerCurSpeed(TickManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tickType")]
    public static extern ref TickerType TickListType(TickList instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "thingLists")]
    public static extern ref List<List<Thing>> TickListBuckets(TickList instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "thingsToRegister")]
    public static extern ref List<Thing> TickListToRegister(TickList instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "thingsToDeregister")]
    public static extern ref List<Thing> TickListToDeregister(TickList instance);

    // StatWorker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "stat")]
    public static extern ref StatDef StatWorkerStat(StatWorker instance);

    // VerbTracker & Verb
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "verbs")]
    public static extern ref List<Verb> VerbTrackerVerbs(VerbTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "state")]
    public static extern ref VerbState VerbStateField(Verb instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "maintainedEffecters")]
    public static extern ref List<Tuple<Effecter, TargetInfo, TargetInfo>> VerbMaintainedEffecters(Verb instance);

    // Pawn_GeneTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "xenogenes")]
    public static extern ref List<Gene> GeneTrackerXenogenes(Pawn_GeneTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "endogenes")]
    public static extern ref List<Gene> GeneTrackerEndogenes(Pawn_GeneTracker instance);

    // Need_Beauty & Need_Mood
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    public static extern ref Pawn NeedPawn(Need instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastInstantBeautyCheckTick")]
    public static extern ref int NeedBeautyLastTick(Need_Beauty instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastInstantBeauty")]
    public static extern ref float NeedBeautyLastVal(Need_Beauty instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastInstantMoodCheckTick")]
    public static extern ref int NeedMoodLastTick(Need_Mood instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastInstantMood")]
    public static extern ref float NeedMoodLastVal(Need_Mood instance);

    // SituationalThoughtHandler
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "thoughtsDirty")]
    public static extern ref bool SituationalThoughtsDirty(SituationalThoughtHandler instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedThoughts")]
    public static extern ref List<Thought_Situational> SituationalCachedThoughts(SituationalThoughtHandler instance);

    // Pawn_PathFollower
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    public static extern ref Pawn PatherPawn(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "moving")]
    public static extern ref bool PatherMoving(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastMovedTick")]
    public static extern ref int PatherLastMovedTick(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedMovePercentage")]
    public static extern ref float PatherCachedMovePct(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedWillCollideNextCell")]
    public static extern ref bool PatherCachedCollideNext(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "destination")]
    public static extern ref LocalTargetInfo PatherDestination(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "peMode")]
    public static extern ref PathEndMode PatherPeMode(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastBlocker")]
    public static extern ref Pawn PatherLastBlocker(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastCell")]
    public static extern ref IntVec3 PatherLastCell(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cellsUntilClamor")]
    public static extern ref int PatherCellsUntilClamor(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastEnteredCellTick")]
    public static extern ref int PatherLastEnteredCellTick(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "foundPathWhichCollidesWithPawns")]
    public static extern ref int PatherFoundPathCollidesTick(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "foundPathWithDanger")]
    public static extern ref int PatherFoundPathDangerTick(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetupMoveIntoNextCell")]
    public static extern void CallPatherSetupMoveIntoNextCell(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PatherArrived")]
    public static extern void CallPatherArrived(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TrySetNewPathRequest")]
    public static extern void CallPatherTrySetNewPathRequest(Pawn_PathFollower instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CostToMoveIntoCell")]
    public static extern float CallPatherCostToMoveIntoCell(Pawn_PathFollower instance, IntVec3 c);

    // JobDriver
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "wantBeginNextToil")]
    public static extern ref bool DriverWantBeginNextToil(JobDriver instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "curToilIndex")]
    public static extern ref int DriverCurToilIndex(JobDriver instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "toils")]
    public static extern ref List<Toil> DriverToils(JobDriver instance);

    // Building_Door
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "openInt")]
    public static extern ref bool DoorOpenInt(Building_Door instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "unloadEverything")]
    public static extern ref bool InventoryUnloadEverything(Pawn_InventoryTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksSinceOpen")]
    public static extern ref int DoorTicksSinceOpen(Building_Door instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksOpen")]
    public static extern ref int DoorTicksOpen(Building_Door instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "freePassageWhenClearedReachabilityCache")]
    public static extern ref bool DoorFreePassageCached(Building_Door instance);

    // Pawn_JobTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "jobsGivenThisTick")]
    public static extern ref int JobsGivenThisTick(Pawn_JobTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "jobsGivenThisTickTextual")]
    public static extern ref string JobsGivenThisTickTextual(Pawn_JobTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastTickFinalized")]
    public static extern ref int JobTrackerLastTickFinalized(Pawn_JobTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "jobsGivenRecentTicks")]
    public static extern ref List<int> JobsGivenRecentTicks(Pawn_JobTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "jobsGivenRecentTicksTextual")]
    public static extern ref List<string> JobsGivenRecentTicksTextual(Pawn_JobTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryFindAndStartJob")]
    public static extern void CallJobTrackerTryFindAndStartJob(Pawn_JobTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "FinalizeTick")]
    public static extern void CallJobTrackerFinalizeTick(Pawn_JobTracker instance);

    // Pawn sustainers, drawer, flight, observer
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "drawer")]
    public static extern ref Pawn_DrawTracker PawnDrawerField(Pawn instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sustainerAmbient")]
    public static extern ref Verse.Sound.Sustainer PawnSustainerAmbient(Pawn instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sustainerMoving")]
    public static extern ref Verse.Sound.Sustainer PawnSustainerMoving(Pawn instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "flightCooldownTicks")]
    public static extern ref int FlightCooldownTicks(Pawn_FlightTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "playing")]
    public static extern ref AnimationDef FlightPlaying(Pawn_FlightTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    public static extern ref Pawn ObserverPawn(PawnObserver instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "terrorThoughts")]
    public static extern ref List<Thought_MemoryObservationTerror> ObserverTerrorThoughts(PawnObserver instance);

    // WorldPawns
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "gc")]
    public static extern ref RimWorld.Planet.WorldPawnGC WorldPawnsGC(RimWorld.Planet.WorldPawns instance);

    // StunHandler & StaggerHandler
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "adaptationTicksLeft")]
    public static extern ref Dictionary<DamageDef, int> StunAdaptationTicksLeft(StunHandler instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "staggerTicksLeft")]
    public static extern ref int StaggerTicksLeftField(StaggerHandler instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "staggerEffectTicksLeft")]
    public static extern ref int StaggerEffectTicksLeftField(StaggerHandler instance);

    // Pawn_InteractionsTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "wantsRandomInteract")]
    public static extern ref bool InteractionsWantsRandom(Pawn_InteractionsTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastInteractionTime")]
    public static extern ref int InteractionsLastTime(Pawn_InteractionsTracker instance);

    // Pawn_IdeoTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "certaintyInt")]
    public static extern ref float IdeoCertaintyInt(Pawn_IdeoTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastCacheId")]
    public static extern ref int IdeoLastCacheId(Pawn_IdeoTracker instance);

    // Thought_Situational
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "curStageIndex")]
    public static extern ref int SituationalThoughtStageIndex(Thought_Situational instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "reason")]
    public static extern ref string SituationalThoughtReason(Thought_Situational instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Notify_BecameActive")]
    public static extern void CallThoughtNotifyBecameActive(Thought_Situational instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Notify_BecameInactive")]
    public static extern void CallThoughtNotifyBecameInactive(Thought_Situational instance);

    // Mote, MoteThrown & SubEffecter_Sprayer
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastMaintainTick")]
    public static extern ref int MoteLastMaintainTick(Mote instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "currentAnimationTick")]
    public static extern ref int MoteCurrentAnimationTick(Mote instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "skidSpeedMultiplierPerTick")]
    public static extern ref float MoteSkidSpeedMult(Mote instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "velocity")]
    public static extern ref UnityEngine.Vector3 MoteThrownVelocity(MoteThrown instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "mote")]
    public static extern ref Mote SprayerMote(SubEffecter_Sprayer instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sustainer")]
    public static extern ref Verse.Sound.Sustainer FireSustainer(Fire instance);

    // PathFinder & PathFinderMapData & AreaSource
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map PathFinderMap(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "mapData")]
    public static extern ref PathFinderMapData PathFinderMapDataField(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "gridJobOutputs")]
    public static extern ref Queue<PathFinder.GridJobOutput> PathFinderGridJobOutputs(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "disposed")]
    public static extern ref bool PathFinderDisposed(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "workQueue")]
    public static extern ref List<PathRequest> PathFinderWorkQueue(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tmpCurrentWork")]
    public static extern ref List<PathRequest> PathFinderTmpCurrentWork(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedDoors")]
    public static extern ref List<Thing> PathFinderCachedDoors(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedPawns")]
    public static extern ref List<Pawn> PathFinderCachedPawns(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedTick")]
    public static extern ref int PathFinderCachedTick(PathFinder instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "EnsureDoorsPawnsCached")]
    public static extern void CallPathFinderEnsureDoorsPawnsCached(PathFinder instance);

    // GlowGrid
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "anyDirtyLight")]
    public static extern ref bool GlowGridAnyDirtyLight(GlowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "anyDirtyCell")]
    public static extern ref bool GlowGridAnyDirtyCell(GlowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "hasRunInitially")]
    public static extern ref bool GlowGridHasRunInitially(GlowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "dirtyCells")]
    public static extern ref Unity.Collections.LowLevel.Unsafe.UnsafeBitArray GlowGridDirtyCells(GlowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lights")]
    public static extern ref Unity.Collections.NativeList<Verse.Glow.GlowLight> GlowGridLights(GlowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "accumulatedGlow")]
    public static extern ref Unity.Collections.NativeArray<UnityEngine.Color32> GlowGridAccumulated(GlowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "accumulatedGlowNoCavePlants")]
    public static extern ref Unity.Collections.NativeArray<UnityEngine.Color32> GlowGridAccumulatedNoCave(GlowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "indices")]
    public static extern ref CellIndices GlowGridIndices(GlowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map PathMapDataMap(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastGatherTick")]
    public static extern ref int PathMapDataLastGatherTick(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cellDeltas")]
    public static extern ref List<IntVec3> PathMapDataCellDeltas(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cellDeltaSet")]
    public static extern ref HashSet<IntVec3> PathMapDataCellDeltaSet(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cellRectDeltas")]
    public static extern ref List<CellRect> PathMapDataCellRectDeltas(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sources")]
    public static extern ref List<IPathFinderDataSource> PathMapDataSources(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "areas")]
    public static extern ref AreaSource PathMapDataAreas(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "areaToDeltas")]
    public static extern ref Dictionary<Area, List<IntVec3>> AreaSourceDeltas(AreaSource instance);

    // Ability
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "inCooldown")]
    public static extern ref bool AbilityInCooldown(Ability instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "wasCastingOnPrevTick")]
    public static extern ref bool AbilityWasCastingPrev(Ability instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "warmupEffecter")]
    public static extern ref Effecter AbilityWarmupEffecter(Ability instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "maintainedEffecters")]
    public static extern ref List<Tuple<Effecter, TargetInfo, TargetInfo>> AbilityMaintainedEffecters(Ability instance);

    // Stance_Warmup
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sustainer")]
    public static extern ref Verse.Sound.Sustainer WarmupSustainer(Stance_Warmup instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "effecter")]
    public static extern ref Effecter WarmupEffecter(Stance_Warmup instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "aimLineMote")]
    public static extern ref Mote WarmupAimLineMote(Stance_Warmup instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "aimChargeMote")]
    public static extern ref Mote WarmupAimChargeMote(Stance_Warmup instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "aimTargetMote")]
    public static extern ref Mote WarmupAimTargetMote(Stance_Warmup instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "targetStartedDowned")]
    public static extern ref bool WarmupTargetStartedDowned(Stance_Warmup instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "needsReInitAfterLoad")]
    public static extern ref bool WarmupNeedsReInit(Stance_Warmup instance);

    // MentalBreaker & MentalFitGenerator
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksUntilCanDoMentalBreak")]
    public static extern ref int MentalBreakerTicksUntil(MentalBreaker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksUntilCanDoMentalFit")]
    public static extern ref int MentalFitTicksUntil(MentalFitGenerator instance);

    // Pawn_RoyaltyTracker, Pawn_PsychicEntropyTracker, Pawn_StyleTracker, Pawn_GuiltTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "titles")]
    public static extern ref List<RoyalTitle> RoyaltyTitles(Pawn_RoyaltyTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "heirs")]
    public static extern ref Dictionary<Faction, Pawn> RoyaltyHeirs(Pawn_RoyaltyTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "factionPermits")]
    public static extern ref List<FactionPermit> RoyaltyPermits(Pawn_RoyaltyTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "currentEntropy")]
    public static extern ref float PsychicCurrentEntropy(Pawn_PsychicEntropyTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksSinceLastMote")]
    public static extern ref int PsychicTicksSinceMote(Pawn_PsychicEntropyTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lookChangeDesired")]
    public static extern ref bool StyleLookChangeDesired(Pawn_StyleTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "guiltyTicksLeft")]
    public static extern ref int GuiltTicksLeft(Pawn_GuiltTracker instance);

    // Pawn_RecordsTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "records")]
    public static extern ref DefMap<RecordDef, float> RecordsDefMap(Pawn_RecordsTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "battleActive")]
    public static extern ref Battle RecordsBattleActive(Pawn_RecordsTracker instance);

    // SteadyEnvironmentEffects
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map SteadyEnvMap(SteadyEnvironmentEffects instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cycleIndex")]
    public static extern ref int SteadyEnvCycleIndex(SteadyEnvironmentEffects instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "outdoorMeltAmount")]
    public static extern ref float SteadyEnvOutdoorMelt(SteadyEnvironmentEffects instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "snowRate")]
    public static extern ref float SteadyEnvSnowRate(SteadyEnvironmentEffects instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "rainRate")]
    public static extern ref float SteadyEnvRainRate(SteadyEnvironmentEffects instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sandRate")]
    public static extern ref float SteadyEnvSandRate(SteadyEnvironmentEffects instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RollForRainFire")]
    public static extern void CallSteadyRollForRainFire(SteadyEnvironmentEffects instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryDoDeteriorate")]
    public static extern void CallSteadyTryDoDeteriorate(SteadyEnvironmentEffects instance, Thing t, bool roofed, bool roomUsesOutdoorTemperature, TerrainDef terrain);

    // PawnTweener & Pawn_DrawTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    public static extern ref Pawn TweenerPawn(PawnTweener instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tweenedPos")]
    public static extern ref UnityEngine.Vector3 TweenerPos(PawnTweener instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastTickSpringPos")]
    public static extern ref UnityEngine.Vector3 TweenerLastSpringPos(PawnTweener instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastDrawFrame")]
    public static extern ref int TweenerLastDrawFrame(PawnTweener instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastDrawTick")]
    public static extern ref int TweenerLastDrawTick(PawnTweener instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    public static extern ref Pawn DrawTrackerPawn(Pawn_DrawTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "jitterer")]
    public static extern ref JitterHandler DrawTrackerJitterer(Pawn_DrawTracker instance);

    // DynamicDrawManager, SubEffecter_Sustainer & SubEffecter_InteractSymbol
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map DynDrawMap(DynamicDrawManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "drawThings")]
    public static extern ref List<Thing> DynDrawThings(DynamicDrawManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "drawingNow")]
    public static extern ref bool DynDrawingNow(DynamicDrawManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sustainer")]
    public static extern ref Verse.Sound.Sustainer SubEffecterSustainerField(SubEffecter_Sustainer instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "interactMote")]
    public static extern ref Mote SubEffecterInteractMote(SubEffecter_InteractSymbol instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksUntilMote")]
    public static extern ref int SprayerContTicksUntilMote(SubEffecter_SprayerContinuous instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "moteCount")]
    public static extern ref int SprayerContMoteCount(SubEffecter_SprayerContinuous instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksUntilMote")]
    public static extern ref int DrifterContTicksUntilMote(SubEffecter_DrifterEmoteContinuous instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksUntilSound")]
    public static extern ref int SoundIntermTicksUntil(SubEffecter_SoundIntermittent instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastSpawnedTicks")]
    public static extern ref int SprayerChanceLastSpawned(SubEffecter_SprayerChance instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksUntilMote")]
    public static extern ref int SprayerChanceTicksUntil(SubEffecter_SprayerChance instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lifespanMaxTicks")]
    public static extern ref int SprayerChanceLifespanMax(SubEffecter_SprayerChance instance);

    // Pawn_CallTracker & Pawn_AgeTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksToNextCall")]
    public static extern ref int CallTrackerTicksToNext(Pawn_CallTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lifeStageChange")]
    public static extern ref bool AgeLifeStageChange(Pawn_AgeTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "nextGrowthCheckTick")]
    public static extern ref long AgeNextGrowthCheckTick(Pawn_AgeTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "progressToNextBiologicalTick")]
    public static extern ref float AgeProgressToNextBioTick(Pawn_AgeTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ageBiologicalTicksInt")]
    public static extern ref long AgeBioTicksInt(Pawn_AgeTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "initializedAgeReversalDemand")]
    public static extern ref bool AgeInitReversalDemand(Pawn_AgeTracker instance);

    // ColonistBar & WorkGiver_TakeToPen
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedDrawLocs")]
    public static extern ref List<UnityEngine.Vector2> BarCachedDrawLocs(ColonistBar instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "colonistsToHighlight")]
    public static extern ref List<Pawn> BarColonistsToHighlight(ColonistBar instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "targetRoamingAnimals")]
    public static extern ref bool TakeToPenTargetRoaming(WorkGiver_TakeToPen instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fogGrid")]
    public static extern ref Unity.Collections.NativeBitArray FogGridBits(FogGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "depthGrid")]
    public static extern ref Unity.Collections.NativeArray<float> SnowGridDepths(SnowGrid instance);

    // RegionAndRoomUpdater
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map RegionUpdaterMap(RegionAndRoomUpdater instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "initialized")]
    public static extern ref bool RegionUpdaterInitialized(RegionAndRoomUpdater instance);

    // StunHandler & StaggerHandler
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "stunTicksLeft")]
    public static extern ref int StunTicksLeftField(StunHandler instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "empEffecter")]
    public static extern ref Effecter StunEmpEffecter(StunHandler instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "disableRotation")]
    public static extern ref bool StunDisableRotation(StunHandler instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "staggerMoveSpeedFactor")]
    public static extern ref float StaggerMoveSpeedFactorField(StaggerHandler instance);

    // PawnObserver & PawnRecentMemory & Needs
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "intervalsUntilObserve")]
    public static extern ref int ObserverIntervalsUntilObserve(PawnObserver instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastLightTick")]
    public static extern ref int RecentMemLastLightTick(PawnRecentMemory instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastOutdoorTick")]
    public static extern ref int RecentMemLastOutdoorTick(PawnRecentMemory instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "curLevelInt")]
    public static extern ref float NeedCurLevelInt(Need instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsFrozen")]
    public static extern bool CallNeedIsFrozen(Need instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastRestTick")]
    public static extern ref int NeedRestLastRestTick(Need_Rest instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastRestEffectiveness")]
    public static extern ref float NeedRestLastRestEff(Need_Rest instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksAtZero")]
    public static extern ref int NeedRestTicksAtZero(Need_Rest instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastEffectiveDelta")]
    public static extern ref float NeedOutdoorsLastDelta(Need_Outdoors instance);

    // Pawn_IdeoTracker & HediffComp_Infecter
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "pawnAgeCertaintyCurve")]
    public static extern ref SimpleCurve IdeoAgeCertaintyCurve(Pawn_IdeoTracker dummy);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ticksUntilInfect")]
    public static extern ref int InfecterTicksUntil(HediffComp_Infecter instance);

    // Pawn_DraftController & AutoUndrafter & Pawn_SkillTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "autoUndrafter")]
    public static extern ref AutoUndrafter DraftAutoUndrafter(Pawn_DraftController instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastNonWaitingTick")]
    public static extern ref int AutoUndrafterLastNonWaitingTick(AutoUndrafter instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastXpSinceMidnightResetTimestamp")]
    public static extern ref int SkillTrackerLastXpReset(Pawn_SkillTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CanGainXP")]
    public static extern bool CallSkillTrackerCanGainXp(Pawn_SkillTracker instance);

    // JobDriver_AttackStatic
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "startedIncapacitated")]
    public static extern ref bool AttackStaticStartedIncap(JobDriver_AttackStatic instance);

    // TerrainGrid & TempTerrainManager & FreezeManager
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tempGrid")]
    public static extern ref TerrainDef[] TerrainGridTempGrid(TerrainGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "underGrid")]
    public static extern ref TerrainDef[] TerrainGridUnderGrid(TerrainGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map TempTerrainMgrMap(TempTerrainManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "freezeManager")]
    public static extern ref FreezeManager TempTerrainMgrFreezeMgr(TempTerrainManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cycleIndex")]
    public static extern ref int TempTerrainMgrCycleIndex(TempTerrainManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tmpCellsToAffect")]
    public static extern ref List<IntVec3> FreezeMgrTmpCells(FreezeManager instance);

    // WindManager
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map WindMgrMap(WindManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "plantMaterials")]
    public static extern ref List<UnityEngine.Material> WindMgrPlantMaterials(WindManager dummy);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedWindSpeed")]
    public static extern ref float WindMgrCachedWindSpeed(WindManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "plantSwayHead")]
    public static extern ref float WindMgrPlantSwayHead(WindManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tempAllGameConditionsAffectingMap")]
    public static extern ref List<GameCondition> WindMgrTempConditions(WindManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BaseWindSpeedAt")]
    public static extern float CallWindMgrBaseWindSpeedAt(WindManager instance, int ticksAbs);

    // Plant & ThingWithComps
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "comps")]
    public static extern ref List<ThingComp> ThingWithCompsList(ThingWithComps instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "compsByTypeLast")]
    public static extern ref ThingComp ThingWithCompsByTypeLast(ThingWithComps instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "growthInt")]
    public static extern ref float PlantGrowthInt(Plant instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ageInt")]
    public static extern ref int PlantAgeInt(Plant instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "unlitTicks")]
    public static extern ref int PlantUnlitTicks(Plant instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "madeLeaflessTick")]
    public static extern ref int PlantMadeLeaflessTick(Plant instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedLabelMouseover")]
    public static extern ref string PlantCachedLabelMouseover(Plant instance);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "LeafSpawnRadius")]
    public static extern ref float PlantLeafSpawnRadius(Plant dummy);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "LeafSpawnYMin")]
    public static extern ref float PlantLeafSpawnYMin(Plant dummy);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "LeafSpawnYMax")]
    public static extern ref float PlantLeafSpawnYMax(Plant dummy);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "DyingDamagePerTickBecauseExposedToLight")]
    public static extern ref FloatRange PlantDyingDmgLightRange(Plant dummy);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "PollutionDamagePerTickRange")]
    public static extern ref FloatRange PlantPollutionDmgRange(Plant dummy);

    // StatPart_EnvironmentalEffects
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "protectedByEdificeFactor")]
    public static extern ref float EnvEffectsProtectedByEdificeFactor(StatPart_EnvironmentalEffects instance);

    // FleckManager
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "systems")]
    public static extern ref Dictionary<Type, FleckSystem> FleckMgrSystems(FleckManager instance);

    // WildPlantSpawner & WildAnimalSpawner
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map WildPlantSpawnerMap(WildPlantSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cycleIndex")]
    public static extern ref int WildPlantSpawnerCycleIndex(WildPlantSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "calculatedWholeMapNumDesiredPlants")]
    public static extern ref float WildPlantDesiredPlants(WildPlantSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "calculatedWholeMapNumDesiredPlantsTmp")]
    public static extern ref float WildPlantDesiredPlantsTmp(WildPlantSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "calculatedWholeMapNumNonZeroFertilityCells")]
    public static extern ref int WildPlantNonZeroFert(WildPlantSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "calculatedWholeMapNumNonZeroFertilityCellsTmp")]
    public static extern ref int WildPlantNonZeroFertTmp(WildPlantSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CacheWholeMapNumDesiredPlants")]
    public static extern void CallWildPlantCacheDesired(WildPlantSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_HaveAnyPlantsWhichIgnoreFertility")]
    public static extern bool CallWildPlantHaveIgnoreFert(WildPlantSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map WildAnimalSpawnerMap(WildAnimalSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_DesiredAnimalDensity")]
    public static extern float CallWildAnimalDesiredDensity(WildAnimalSpawner instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_CurrentTotalAnimalWeight")]
    public static extern float CallWildAnimalCurrentWeight(WildAnimalSpawner instance);

    // Ideo & Precept_Role
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "precepts")]
    public static extern ref List<Precept> IdeoPrecepts(Ideo instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "colonistBelieverCountCached")]
    public static extern ref int IdeoColonistBelieverCountCached(Ideo instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "active")]
    public static extern ref bool PreceptRoleActive(Precept_Role instance);

    // WorldObjectsHolder, WorldObject, FormCaravanComp, Settlement_TraderTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "worldObjects")]
    public static extern ref List<RimWorld.Planet.WorldObject> WorldObjectsList(RimWorld.Planet.WorldObjectsHolder instance);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "tmpWorldObjects")]
    public static extern ref List<RimWorld.Planet.WorldObject> WorldObjectsTmpList(RimWorld.Planet.WorldObjectsHolder dummy);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "comps")]
    public static extern ref List<RimWorld.Planet.WorldObjectComp> WorldObjectComps(RimWorld.Planet.WorldObject instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "anyActiveThreatLastTick")]
    public static extern ref bool FormCaravanAnyThreatLast(RimWorld.Planet.FormCaravanComp instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "stock")]
    public static extern ref ThingOwner<Thing> SettlementTraderStock(RimWorld.Planet.Settlement_TraderTracker instance);

    // WorldPawnGC, Battle, Tale_SinglePawn, Tale_DoublePawn
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "logDotgraph")]
    public static extern ref System.Text.StringBuilder WorldPawnGCLogDotgraph(RimWorld.Planet.WorldPawnGC instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "concerns")]
    public static extern ref HashSet<Pawn> BattleConcerns(Battle instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawnData")]
    public static extern ref TaleData_Pawn TaleSinglePawnData(Tale_SinglePawn instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "firstPawnData")]
    public static extern ref TaleData_Pawn TaleDoubleFirstPawnData(Tale_DoublePawn instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "secondPawnData")]
    public static extern ref TaleData_Pawn TaleDoubleSecondPawnData(Tale_DoublePawn instance);

    // QuestManager & Quest
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "historicalQuests")]
    public static extern ref List<Quest> QuestMgrHistorical(QuestManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "activeQuests")]
    public static extern ref List<Quest> QuestMgrActive(QuestManager instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cleanedUp")]
    public static extern ref bool QuestCleanedUp(Quest instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "parts")]
    public static extern ref List<QuestPart> QuestParts(Quest instance);

    // PowerNet
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "partsWantingPowerOn")]
    public static extern ref List<CompPowerTrader> PowerNetWantingOn(PowerNet dummy);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "potentialShutdownParts")]
    public static extern ref List<CompPowerTrader> PowerNetPotentialShutdown(PowerNet dummy);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ChangeStoredEnergy")]
    public static extern void CallPowerNetChangeStoredEnergy(PowerNet instance, float extra);

    // SnowGrid & SandGrid
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map SnowGridMap(SnowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "depthGrid")]
    public static extern ref Unity.Collections.NativeArray<float> SnowGridDepthGrid(SnowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "totalDepth")]
    public static extern ref double SnowGridTotalDepth(SnowGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map SandGridMap(SandGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "depthGrid")]
    public static extern ref Unity.Collections.NativeArray<float> SandGridDepthGrid(SandGrid instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "totalDepth")]
    public static extern ref double SandGridTotalDepth(SandGrid instance);

    // WorldPathGrid
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "layerAllPathCostsRecalculatedDayOfYear")]
    public static extern ref Dictionary<RimWorld.Planet.PlanetLayer, int> WorldPathGridDayMap(RimWorld.Planet.WorldPathGrid instance);

    // Pawn_NeedsTracker & Pawn_SkillTracker
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "needs")]
    public static extern ref List<Need> NeedsTrackerList(Pawn_NeedsTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    public static extern ref Pawn NeedsTrackerPawn(Pawn_NeedsTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    public static extern ref Pawn SkillTrackerPawn(Pawn_SkillTracker instance);

    // Pawn_GeneTracker lazy-cache fields (CRITICAL-1)
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedGenes")]
    public static extern ref List<Gene> GeneTrackerCachedGenes(Pawn_GeneTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedGenesAffectAge")]
    public static extern ref bool? GeneTrackerCachedGenesAffectAge(Pawn_GeneTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedHasCustomXenotype")]
    public static extern ref bool? GeneTrackerCachedHasCustomXenotype(Pawn_GeneTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedTattoosVisible")]
    public static extern ref bool? GeneTrackerCachedTattoosVisible(Pawn_GeneTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "hasCachedWaterCost")]
    public static extern ref bool GeneTrackerHasCachedWaterCost(Pawn_GeneTracker instance);

    // SkillRecord & Pawn disabled-work lazy-cache fields (CRITICAL-1)
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "aptitudeCached")]
    public static extern ref int? SkillRecordAptitudeCached(SkillRecord instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedTotallyDisabled")]
    public static extern ref BoolUnknown SkillRecordCachedTotallyDisabled(SkillRecord instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedPermanentlyDisabled")]
    public static extern ref BoolUnknown SkillRecordCachedPermanentlyDisabled(SkillRecord instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedDisabledWorkTypes")]
    public static extern ref List<WorkTypeDef> PawnCachedDisabledWorkTypes(Pawn instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedDisabledWorkTypesPermanent")]
    public static extern ref List<WorkTypeDef> PawnCachedDisabledWorkTypesPermanent(Pawn instance);

    // District & Room lazy-cache fields (CRITICAL-4 / CRITICAL-5)
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedOpenRoofCount")]
    public static extern ref int DistrictCachedOpenRoofCount(District instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedOpenRoofState")]
    public static extern ref IEnumerator<IntVec3> DistrictCachedOpenRoofState(District instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedExposedCount")]
    public static extern ref int DistrictCachedExposedCount(District instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedExposedState")]
    public static extern ref IEnumerator<IntVec3> DistrictCachedExposedState(District instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedCellCount")]
    public static extern ref int DistrictCachedCellCount(District instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedOpenRoofCount")]
    public static extern ref int RoomCachedOpenRoofCount(Room instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedExposedCount")]
    public static extern ref int RoomCachedExposedCount(Room instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedExposedThreshold")]
    public static extern ref int RoomCachedExposedThreshold(Room instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedCellCount")]
    public static extern ref int RoomCachedCellCount(Room instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tmpRegions")]
    public static extern ref List<Region> RoomTmpRegions(Room instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedCellCount")]
    public static extern ref int RegionCachedCellCount(Region instance);

    // IdeoStyleTracker & Ideo lazy-cache fields (CRITICAL-4 / HIGH-7)
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "styleForThingDef")]
    public static extern ref Dictionary<ThingDef, StyleCategoryPair> IdeoStyleForThingDef(IdeoStyleTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedPreferredXenotypes")]
    public static extern ref List<XenotypeDef> IdeoCachedPreferredXenotypes(Ideo instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedPreferredCustomXenotypes")]
    public static extern ref List<CustomXenotype> IdeoCachedPreferredCustomXenotypes(Ideo instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedVeneratedAnimals")]
    public static extern ref List<ThingDef> IdeoCachedVeneratedAnimals(Ideo instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "requiredScarsCached")]
    public static extern ref int IdeoRequiredScarsCached(Ideo instance);

    // AttackTargetsCache.map (MEDIUM-1)
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    public static extern ref Map AttackTargetsCacheMap(AttackTargetsCache instance);

    // Official .NET 10 CLR monomorphic zero-UB direct field accessors for List<T>._version (single mov instruction, no __Canon lookup!)
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int HediffListVersion(List<Hediff> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int GeneListVersion(List<Gene> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int NeedListVersion(List<Need> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int SkillListVersion(List<SkillRecord> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int ThingListVersion(List<Thing> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int ThingHashSetVersion(HashSet<Thing> set);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int BuildingListVersion(List<Building> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int ThingCompListVersion(List<ThingComp> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "listsByGroup")]
    public static extern ref List<Thing>[] ListerThingsListsByGroup(ListerThings instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "listsByDef")]
    public static extern ref Dictionary<ThingDef, List<Thing>> ListerThingsListsByDef(ListerThings instance);

    // ListerMergeables & ListerBuildingsRepairable (Block B1)
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "mergeables")]
    public static extern ref List<Thing> ListerMergeablesList(ListerMergeables instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "repairables")]
    public static extern ref Dictionary<Faction, List<Thing>> ListerRepairablesLists(ListerBuildingsRepairable instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "repairablesSet")]
    public static extern ref Dictionary<Faction, HashSet<Thing>> ListerRepairablesSets(ListerBuildingsRepairable instance);

    // Quest & QuestPart_SubquestGenerator (Block B4)
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int QuestListVersion(List<Quest> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int QuestPartListVersion(List<QuestPart> list);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "currentInterval")]
    public static extern ref int? SubquestGenCurrentInterval(QuestPart_SubquestGenerator instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastSubquestTick")]
    public static extern ref float SubquestGravcoresLastTick(QuestPart_SubquestGenerator_Gravcores instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "givenFirstSubquest")]
    public static extern ref bool SubquestGravcoresGivenFirst(QuestPart_SubquestGenerator_Gravcores instance);

    // Block C4: Pawn_InfectionVectorTracker & ThingComp idle fields
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pathways")]
    public static extern ref Dictionary<InfectionPathwayDef, InfectionPathway> InfectionTrackerPathways(Pawn_InfectionVectorTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "effect")]
    public static extern ref Effecter CompOverseerEffect(CompOverseerSubject instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "wickStarted")]
    public static extern ref bool CompHunterDroneWickStarted(CompHunterDrone instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    public static extern ref int CompPropsListVersion(List<CompProperties> list);
}

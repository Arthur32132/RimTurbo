using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Sound;

namespace RimTurbo.Core;

public static class FastPawnTickPatches
{
    private static readonly ConcurrentDictionary<Type, bool> GeneOverridesTick = new();
    private static readonly ConcurrentDictionary<Type, bool> GeneOverridesTickInterval = new();
    private static readonly ConcurrentDictionary<Type, bool> HediffOverridesTick = new();
    private static readonly ConcurrentDictionary<Type, bool> HediffOverridesTickInterval = new();
    private static readonly ConcurrentDictionary<Type, bool> HediffCompOverridesPostTick = new();
    private static readonly ConcurrentDictionary<Type, bool> HediffCompOverridesPostTickInterval = new();
    private static readonly ConcurrentDictionary<Type, bool> AbilityOverridesTick = new();
    private static readonly ConcurrentDictionary<Type, bool> AbilityCompOverridesTick = new();
    private static readonly ConcurrentDictionary<Type, bool> VerbOverridesTick = new();
    private static readonly Func<PawnRenderer, System.Collections.IList> GetRendererEffecterPairs = BuildEffecterPairsGetter();

    private static bool[] _thoughtWorkerNeedsLock;
    private static bool[] _thoughtRequiresMainThread;
    private static volatile bool _thoughtMetaInitialized;
    private static readonly object ThoughtMetaLock = new();

    private const int PawnSlotMask = 0xFFFF;

    private struct PawnHeldTickCache
    {
        public uint Seq;
        public int PawnId;
        public int Version;
        public int CarryCount;
        public int InvCount;
        public int ValidUntilTick;
        public byte NormalOrHolderMask; // bit0=apparel, bit1=eq, bit2=carry, bit3=inv
        public byte RareOrLongMask;     // bit0=apparel, bit1=eq, bit2=carry, bit3=inv
    }

    private struct CleanHealthSlot
    {
        public uint Seq;
        public int PawnId;
        public int Version;
        public int HediffCount;
        public int ValidUntilTick;
        public bool NeedsPerTick;
        public bool HasPureCounterHediffs;
        public bool NeedsIntervalHediff;
        public bool HasIntervalCounterHediff;
    }

    private struct RaceHediffGiverEntry
    {
        public HediffGiver Giver;
        public byte Kind; // 1 = Hypothermia, 2 = Heat, 3 = Bleeding, 4 = Other
    }

    private static readonly ConcurrentDictionary<ThingDef, RaceHediffGiverEntry[]> RaceHediffGiverCache = new();

    private struct SeqComfyTempSlot
    {
        public uint Seq;
        public int PawnId;
        public int Version;
        public int ExpireTick;
        public float Min;
        public float Max;
    }

    private struct WorkTagCacheSlot
    {
        public uint Seq;
        public int PawnId;
        public int Epoch;
        public int ValidUntilTick;
        public WorkTags Tags;
    }

    private struct GeneTickSlot
    {
        public uint Seq;
        public int PawnId;
        public int Version;
        public int XenogeneCount;
        public int EndogeneCount;
        public int ValidUntilTick;
        public bool HasTickingGene;
        public bool HasIntervalTickingGene;
    }

    private struct ApplicableThoughtsSlot
    {
        public uint Seq;
        public int PawnId;
        public int Version;
        public int IdeoId;
        public int RoleEpoch;
        public int ContextKey;
        public int ExpireTick;
        public ThoughtDef[] Defs;
    }

    private struct PreEvalThoughtsSlot
    {
        public int PawnId;
        public ushort Epoch;
        public int Version;
        public int ContextKey;
        public int ValidTick;
        public ThoughtDef[] Defs;
        public ThoughtState[] States;
        public byte[] Evaluated; // 1 = valid in States[], 0 = evaluate on main thread
    }

    private struct EffecterHediffSlot
    {
        public uint Seq;
        public int PawnId;
        public int Version;
        public bool HasEffecterHediff;
    }

    private struct PawnEquipSlot
    {
        public uint Seq;
        public int PawnId;
        public int EquipThingId;
        public CompEquippable Comp;
    }

    private struct PawnMoveTicksSlot
    {
        public uint Seq;
        public int PawnId;
        public int Version;
        public int StateKey;
        public int ExpireTick;
        public float CardinalTicks;
        public float DiagonalTicks;
    }

    private static readonly PawnHeldTickCache[] HeldTickCache = new PawnHeldTickCache[PawnSlotMask + 1];
    private static readonly PawnEquipSlot[] EquipCompCache = new PawnEquipSlot[PawnSlotMask + 1];
    private static readonly PawnMoveTicksSlot[] MoveTicksCache = new PawnMoveTicksSlot[PawnSlotMask + 1];
    private static readonly CleanHealthSlot[] HealthCleanCache = new CleanHealthSlot[PawnSlotMask + 1];
    private static readonly SeqComfyTempSlot[] ComfyTempCache = new SeqComfyTempSlot[PawnSlotMask + 1];
    private static readonly WorkTagCacheSlot[] WorkTagsCache = new WorkTagCacheSlot[PawnSlotMask + 1];
    private static readonly GeneTickSlot[] GeneCache = new GeneTickSlot[PawnSlotMask + 1];
    private static readonly int[] LastThoughtUpdateTick = new int[PawnSlotMask + 1];
    private static readonly int[] LastThoughtUpdatePawnId = new int[PawnSlotMask + 1];
    private static readonly ApplicableThoughtsSlot[] ApplicableThoughtsCache = new ApplicableThoughtsSlot[PawnSlotMask + 1];
    private static readonly PreEvalThoughtsSlot[] PreEvalThoughtsCache = new PreEvalThoughtsSlot[PawnSlotMask + 1];
    private static PreEvalThoughtsSlot[] _workerPreEvalSlots = new PreEvalThoughtsSlot[512];
    private static readonly EffecterHediffSlot[] EffecterHediffCache = new EffecterHediffSlot[PawnSlotMask + 1];
    private static readonly ConcurrentDictionary<Type, bool> PreceptOverridesSituationThoughts = new();

    private static int _workTagsEpoch = 1;
    private static int _activeEffecterHoldersCount;

    [ThreadStatic]
    private static bool[] _tPresentThoughts;
    [ThreadStatic]
    private static int[] _tPreEvalIndexByDef;
    [ThreadStatic]
    private static List<Hediff> _tTickingHediffs;
    [ThreadStatic]
    private static List<Thought> _tAllMoodThoughts;
    [ThreadStatic]
    private static List<ThoughtDef> _tFilteredThoughts;
    [ThreadStatic]
    private static float[] _tMoodOffsets;
    [ThreadStatic]
    private static bool[] _tMoodConsumed;
    [ThreadStatic]
    private static bool _tInTotalMoodOffset;
    [ThreadStatic]
    private static bool _tInUpdateMoodThoughts;
    [ThreadStatic]
    private static bool _tInHealthTick;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    private static extern ref Pawn RendererPawn(PawnRenderer instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    private static extern ref Pawn InteractionsPawn(Pawn_InteractionsTracker instance);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotOf(int id) => (int)(((uint)id * 2654435761u) >> 16);

    private static bool _constTreesChecked;
    private static ThinkTreeDef _vanillaHumanConstant;
    private static ThinkTreeDef _vanillaAnimalConstant;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    private static extern ref Pawn JobTrackerPawn(Pawn_JobTracker instance);

    private static MethodInfo _miPawnTick;
    private static MethodInfo _miPawnTickInterval;
    private static MethodInfo _miUpdateAllMoodThoughts;
    private static MethodInfo _miTotalMoodOffset;
    private static MethodInfo _miCheckCurrentToilEndOrFail;
    private static MethodInfo _miThingOwnerDoTick;
    private static MethodInfo _miCombinedDisabledWorkTags;
    private static MethodInfo _miJobTrackerFinalizeTick;
    private static MethodInfo _miTryInteractRandomly;
    private static MethodInfo _miDetermineConstThinkTree;
    private static MethodInfo _miCostToMoveIntoCell;
    private static MethodInfo _miComfyTempRange;

    private static volatile bool _extPawnTickAnyPatch;
    private static volatile bool _extPawnTickTranspiler;
    private static volatile bool _extPawnTickIntervalTranspiler;
    private static volatile bool _extUpdateMoodTranspiler;
    private static volatile bool _extTotalMoodTranspiler;
    private static volatile bool _extCheckCurrentToilEndOrFail;
    private static volatile bool _extThingOwnerDoTick;
    private static volatile bool _extPawnGetChildHolders;
    private static volatile bool _extCombinedDisabledWorkTags;
    private static volatile bool _extJobTrackerFinalizeTick;
    private static volatile bool _extTryInteractRandomly;
    private static volatile bool _extDetermineConstThinkTree;
    private static volatile bool _extCostToMoveIntoCell;
    private static volatile bool _extComfyTempRange;

    // Per-tick sub-tracker external patch flags
    private static volatile bool _extPatherTick;
    private static volatile bool _extVerbsTick;
    private static volatile bool _extRopingTick;
    private static volatile bool _extFlightTick;
    private static volatile bool _extNativeVerbsTick;
    private static volatile bool _extStanceTrackerTick;
    private static volatile bool _extStunHandlerTick;
    private static volatile bool _extStaggerHandlerTick;
    private static volatile bool _extJobTrackerTick;
    private static volatile bool _extHealthTick;
    private static volatile bool _extEquipmentTick;
    private static volatile bool _extAbilitiesTick;
    private static volatile bool _extInventoryTick;
    private static volatile bool _extGeneTick;
    private static volatile bool _extMutantTick;
    private static volatile bool _extEffectersTick;
    private static volatile bool _anyExtPerTickSpecialPatch;

    // Interval sub-tracker external patch flags
    private static volatile bool _extJobInterval;
    private static volatile bool _extHealthInterval;
    private static volatile bool _extMindStateInterval;
    private static volatile bool _extCarryHandsInterval;
    private static volatile bool _extInfectionInterval;
    private static volatile bool _extNeedsInterval;
    private static volatile bool _extApparelInterval;
    private static volatile bool _extInteractionsInterval;
    private static volatile bool _extCallInterval;
    private static volatile bool _extSkillsInterval;
    private static volatile bool _extDraftInterval;
    private static volatile bool _extRelationsInterval;
    private static volatile bool _extPsychicInterval;
    private static volatile bool _extGuestInterval;
    private static volatile bool _extIdeoInterval;
    private static volatile bool _extGeneInterval;
    private static volatile bool _extRoyaltyInterval;
    private static volatile bool _extStyleInterval;
    private static volatile bool _extStyleObserverInterval;
    private static volatile bool _extSurroundingsInterval;
    private static volatile bool _extLearningInterval;
    private static volatile bool _extAgeInterval;
    private static volatile bool _extRecordsInterval;
    private static volatile bool _extRecordTimeUnderRoof;
    private static volatile bool _extGuiltInterval;
    private static volatile bool _extNeedFoodInterval;
    private static volatile bool _extNeedRestInterval;
    private static volatile bool _extNeedOutdoorsInterval;
    private static volatile bool _extNeedMoodInterval;
    private static volatile bool _extNeedInterval;
    private static volatile bool _extNeedIsFrozen;
    private static volatile bool _extCanInitiateRandomInteraction;
    private static volatile bool _extCanReceiveRandomInteraction;
    private static volatile bool _extRecentMemoryInterval;
    private static volatile bool _extBuildingBlocksPawn;
    private static volatile bool _certaintyCurveHasNegative;
    private static readonly ConcurrentDictionary<Type, bool> BuildingOverridesBlocksPawnCache = new();
    private static volatile bool _extHediffGiverBase;
    private static volatile bool _extHediffGiverHypo;
    private static volatile bool _extHediffGiverHeat;
    private static volatile bool _extHediffGiverBleed;
    private static volatile bool _extWaitIntervalFastPath;
    private static volatile bool _extAttackStaticIntervalFastPath;
    private static volatile bool _extPawnTickIntervalAnyPatch;
    private static volatile bool _anyExtIntervalWorkerBlockingPatch;
    private static volatile bool _extPatherCellTransition;
    private static volatile bool _extPatherAtDestOrNeedNewPath;
    private static volatile bool _extTryCreateThought;
    private static volatile bool _extCanGetThought;
    private static volatile bool _extThoughtWorkerCurrentState;
    private static volatile bool _extBleedRateTotal;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CurrentStateInternal")]
    private static extern ThoughtState CallThoughtCurrentStateInternal(ThoughtWorker worker, Pawn p);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedBleedRate")]
    private static extern ref float HediffSetCachedBleedRate(HediffSet set);

    internal static bool HasExternalCheckCurrentToilEndOrFail => _extCheckCurrentToilEndOrFail;
    internal static bool HasExternalPatherCellTransitionPatch => _extPatherCellTransition;
    internal static bool HasExternalPatherAtDestOrNeedNewPathPatch => _extPatherAtDestOrNeedNewPath;
    internal static bool HasExternalSituationalThoughtCreationPatch => _extTryCreateThought || _extCanGetThought;

    internal static bool HasExternalParallelBlockingTickPatch =>
        _extPawnTickAnyPatch || FastThingCompPatches.HasExternalThingWithCompsTick || _extPatherTick || _extStanceTrackerTick || _extStunHandlerTick || _extStaggerHandlerTick || _extJobTrackerTick || _extCheckCurrentToilEndOrFail;

    public static void RefreshExternalPatchFlags()
    {
        _extPawnTickAnyPatch = ModCompatibility.HasExternalHarmonyPatch(_miPawnTick);
        _extPawnTickIntervalAnyPatch = ModCompatibility.HasExternalHarmonyPatch(_miPawnTickInterval);
        _extPawnTickTranspiler = ModCompatibility.HasExternalTranspiler(_miPawnTick);
        _extPawnTickIntervalTranspiler = ModCompatibility.HasExternalTranspiler(_miPawnTickInterval);
        _extUpdateMoodTranspiler = ModCompatibility.HasExternalTranspiler(_miUpdateAllMoodThoughts);
        _extTotalMoodTranspiler = ModCompatibility.HasExternalTranspiler(_miTotalMoodOffset);
        _extCheckCurrentToilEndOrFail = ModCompatibility.HasExternalHarmonyPatch(_miCheckCurrentToilEndOrFail);
        _extThingOwnerDoTick =
            ModCompatibility.HasExternalHarmonyPatch(_miThingOwnerDoTick) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Thing), nameof(Thing.DoTick)));
        _extPawnGetChildHolders = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn), nameof(Pawn.GetChildHolders)));
        _extCombinedDisabledWorkTags = ModCompatibility.HasExternalHarmonyPatch(_miCombinedDisabledWorkTags);
        _extJobTrackerFinalizeTick = ModCompatibility.HasExternalHarmonyPatch(_miJobTrackerFinalizeTick);
        _extTryInteractRandomly = ModCompatibility.HasExternalHarmonyPatch(_miTryInteractRandomly);
        _extDetermineConstThinkTree = ModCompatibility.HasExternalHarmonyPatch(_miDetermineConstThinkTree);
        _extCostToMoveIntoCell =
            ModCompatibility.HasExternalHarmonyPatch(_miCostToMoveIntoCell) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn), "TicksPerMove", new[] { typeof(bool) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Verse.AI.PathGrid), nameof(Verse.AI.PathGrid.CalculatedCostAt))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Building), nameof(Building.PathWalkCostFor))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PathFollower), "GetPawnCellBaseCostOverride"));
        _extComfyTempRange = ModCompatibility.HasExternalHarmonyPatch(_miComfyTempRange);

        _extPatherTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick)));
        _extVerbsTick =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(VerbTracker), nameof(VerbTracker.VerbsTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Verb), nameof(Verb.VerbTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Verb), nameof(Verb.BurstingTick)));
        _extRopingTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_RopeTracker), nameof(Pawn_RopeTracker.RopingTick)));
        _extFlightTick =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_FlightTracker), nameof(Pawn_FlightTracker.FlightTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_FlightTracker), "CheckFlyAnimation"));
        _extNativeVerbsTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_NativeVerbs), nameof(Pawn_NativeVerbs.NativeVerbsTick)));
        _extStanceTrackerTick =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.StanceTrackerTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Stance_Busy), nameof(Stance_Busy.StanceTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Stance_Warmup), nameof(Stance_Warmup.StanceTick)));
        _extStunHandlerTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(StunHandler), nameof(StunHandler.StunHandlerTick)));
        _extStaggerHandlerTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(StaggerHandler), nameof(StaggerHandler.StaggerHandlerTick)));
        _extJobTrackerTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.JobTrackerTick)));
        _extHealthTick =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Hediff), nameof(Hediff.Tick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Hediff), nameof(Hediff.PostTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffWithComps), nameof(HediffWithComps.PostTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffComp), nameof(HediffComp.CompPostTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffComp_TendDuration), nameof(HediffComp_TendDuration.CompPostTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffComp_Disappears), nameof(HediffComp_Disappears.CompPostTick)));
        _extEquipmentTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.EquipmentTrackerTick)));
        _extAbilitiesTick =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.AbilitiesTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Ability), nameof(Ability.AbilityTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(AbilityComp), nameof(AbilityComp.CompTick)));
        _extInventoryTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_InventoryTracker), nameof(Pawn_InventoryTracker.InventoryTrackerTick)));
        _extGeneTick =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GeneTrackerTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Gene), nameof(Gene.Tick)));
        _extMutantTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_MutantTracker), nameof(Pawn_MutantTracker.MutantTrackerTick)));
        _extEffectersTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(PawnRenderer), nameof(PawnRenderer.EffectersTick)));

        _anyExtPerTickSpecialPatch =
            _extVerbsTick || _extRopingTick || _extFlightTick || _extNativeVerbsTick ||
            _extHealthTick || _extEquipmentTick || _extAbilitiesTick || _extInventoryTick ||
            _extGeneTick || _extMutantTick || _extEffectersTick;

        _extJobInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.JobTrackerTickInterval)));
        _extHealthInterval =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Hediff), nameof(Hediff.TickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Hediff), nameof(Hediff.PostTickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffWithComps), nameof(HediffWithComps.PostTickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffComp), nameof(HediffComp.CompPostTickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffComp_Infecter), nameof(HediffComp_Infecter.CompPostTickInterval)));
        _extMindStateInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_MindState), nameof(Pawn_MindState.MindStateTickInterval)));
        _extCarryHandsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_CarryTracker), nameof(Pawn_CarryTracker.CarryHandsTickInterval)));
        _extInfectionInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_InfectionVectorTracker), nameof(Pawn_InfectionVectorTracker.InfectionTickInterval)));
        _extNeedsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.NeedsTrackerTickInterval)));
        _extApparelInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.ApparelTrackerTickInterval)));
        _extInteractionsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.InteractionsTrackerTickInterval)));
        _extCallInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_CallTracker), nameof(Pawn_CallTracker.CallTrackerTickInterval)));
        _extSkillsInterval =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_SkillTracker), nameof(Pawn_SkillTracker.SkillsTickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SkillRecord), nameof(SkillRecord.Interval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SkillRecord), nameof(SkillRecord.Learn)));
        _extDraftInterval =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_DraftController), nameof(Pawn_DraftController.DraftControllerTickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(AutoUndrafter), nameof(AutoUndrafter.AutoUndraftTickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(AutoUndrafter), "ShouldAutoUndraft"));
        _extRelationsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.RelationsTrackerTickInterval)));
        _extPsychicInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PsychicEntropyTracker), nameof(Pawn_PsychicEntropyTracker.PsychicEntropyTrackerTickInterval)));
        _extGuestInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.GuestTrackerTickInterval)));
        _extIdeoInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.IdeoTrackerTickInterval)));
        _extGeneInterval =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GeneTrackerTickInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Gene), nameof(Gene.TickInterval)));
        _extRoyaltyInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.RoyaltyTrackerTickInterval)));
        _extStyleInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_StyleTracker), nameof(Pawn_StyleTracker.StyleTrackerTickInterval)));
        _extStyleObserverInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_StyleObserverTracker), nameof(Pawn_StyleObserverTracker.StyleObserverTickInterval)));
        _extSurroundingsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_SurroundingsTracker), nameof(Pawn_SurroundingsTracker.SurroundingsTrackerTickInterval)));
        _extLearningInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_LearningTracker), nameof(Pawn_LearningTracker.LearningTickInterval)));
        _extAgeInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.AgeTickInterval)));
        _extRecordsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_RecordsTracker), nameof(Pawn_RecordsTracker.RecordsTickInterval)));
        _extRecordTimeUnderRoof =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(RecordWorker_TimeUnderRoof), nameof(RecordWorker.ShouldMeasureTimeNow))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(RecordWorker), nameof(RecordWorker.ShouldMeasureTimeNow)));
        Volatile.Write(ref _cachedTimeRecordEntries, null);
        _extGuiltInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_GuiltTracker), nameof(Pawn_GuiltTracker.GuiltTrackerTickInterval)));

        _extNeedFoodInterval =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Need_Food), nameof(Need_Food.NeedInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Need_Food), nameof(Need_Food.FoodFallPerTickAssumingCategory)));
        _extNeedRestInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Need_Rest), nameof(Need_Rest.NeedInterval)));
        _extNeedOutdoorsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Need_Outdoors), nameof(Need_Outdoors.NeedInterval)));
        _extNeedMoodInterval =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Need_Mood), nameof(Need_Mood.NeedInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Need_Seeker), nameof(Need_Seeker.NeedInterval)));
        _extNeedInterval =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Need_Seeker), nameof(Need_Seeker.NeedInterval))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Need), nameof(Need.NeedInterval)));
        _extNeedIsFrozen =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Need), "IsFrozen")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Need_Food), "IsFrozen"));
        bool extIsInteractionBlocked = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.IsInteractionBlocked)));
        _extCanInitiateRandomInteraction =
            extIsInteractionBlocked ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(JobDriver), nameof(JobDriver.DesiredSocialMode))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SocialInteractionUtility), nameof(SocialInteractionUtility.CanInitiateRandomInteraction))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SocialInteractionUtility), nameof(SocialInteractionUtility.CanInitiateInteraction)));
        _extCanReceiveRandomInteraction =
            extIsInteractionBlocked ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SocialInteractionUtility), nameof(SocialInteractionUtility.CanReceiveRandomInteraction))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SocialInteractionUtility), nameof(SocialInteractionUtility.CanReceiveInteraction)));
        _extRecentMemoryInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(PawnRecentMemory), nameof(PawnRecentMemory.RecentMemoryInterval)));
        _extBuildingBlocksPawn =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Building), nameof(Building.BlocksPawn))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Building_Door), nameof(Building_Door.BlocksPawn))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Building_Door), nameof(Building_Door.PawnCanOpen), new[] { typeof(Pawn) }));
        _extPatherAtDestOrNeedNewPath =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PathFollower), "AtDestinationPosition")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PathFollower), "NeedNewPath"));
        _extPatherCellTransition =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PathFollower), "TryEnterNextPathCell")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PathFollower), "SetupMoveIntoNextCell")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn), "TicksPerMove", new[] { typeof(bool) })) ||
            _extPatherAtDestOrNeedNewPath ||
            _extBuildingBlocksPawn;
        _extTryCreateThought =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SituationalThoughtHandler), "TryCreateThought", new[] { typeof(ThoughtDef) }));
        _extCanGetThought =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThoughtUtility), nameof(ThoughtUtility.CanGetThought), new[] { typeof(Pawn), typeof(ThoughtDef), typeof(bool) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThoughtUtility), nameof(ThoughtUtility.CanGetThought), new[] { typeof(Pawn), typeof(ThoughtDef) }));
        _extThoughtWorkerCurrentState =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThoughtWorker), nameof(ThoughtWorker.CurrentState), new[] { typeof(Pawn) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThoughtWorker), "PostProcessedState", new[] { typeof(ThoughtState) }));
        _extBleedRateTotal =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(HediffSet), nameof(HediffSet.BleedRateTotal))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Hediff), nameof(Hediff.BleedRate))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Hediff_Injury), nameof(Hediff.BleedRate)));
        BuildingOverridesBlocksPawnCache.Clear();
        RefreshCertaintyCurveSign();

        _extHediffGiverBase = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffGiver), nameof(HediffGiver.OnIntervalPassed)));
        _extHediffGiverHypo = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffGiver_Hypothermia), nameof(HediffGiver_Hypothermia.OnIntervalPassed)));
        _extHediffGiverHeat = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffGiver_Heat), nameof(HediffGiver_Heat.OnIntervalPassed)));
        _extHediffGiverBleed = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(HediffGiver_Bleeding), nameof(HediffGiver_Bleeding.OnIntervalPassed)));
        RaceHediffGiverCache.Clear();

        bool extTryStartAttack = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn), nameof(Pawn.TryStartAttack)));
        _extWaitIntervalFastPath =
            extTryStartAttack ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(JobDriver_Wait), "MakeNewToils")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(JobDriver_Wait), nameof(JobDriver_Wait.DecorateWaitToil))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(JobDriver_Wait), "CheckForAutoAttack")) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(CompEquippable), nameof(CompEquippable.PrimaryVerb))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(VerbTracker), nameof(VerbTracker.PrimaryVerb))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Verb), nameof(Verb.Available))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Verb), nameof(Verb.EffectiveRange)));
        _extAttackStaticIntervalFastPath =
            extTryStartAttack ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(JobDriver_AttackStatic), "MakeNewToils"));

        _anyExtIntervalWorkerBlockingPatch =
            _extPawnTickIntervalAnyPatch || _extPawnTickIntervalTranspiler ||
            FastThingCompPatches.HasExternalThingWithCompsTickInterval ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Suspended))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.Suspended))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.Contains), new[] { typeof(Pawn) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.GetSituation), new[] { typeof(Pawn) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(InfectionPathway), nameof(InfectionPathway.TickInterval), new[] { typeof(int) })) ||
            _extJobInterval || _extHealthInterval || _extMindStateInterval || _extCarryHandsInterval ||
            _extInfectionInterval || _extNeedsInterval || _extApparelInterval || _extInteractionsInterval ||
            _extCallInterval || _extSkillsInterval || _extDraftInterval || _extRelationsInterval ||
            _extPsychicInterval || _extGuestInterval || _extIdeoInterval || _extGeneInterval ||
            _extRoyaltyInterval || _extStyleInterval || _extStyleObserverInterval || _extSurroundingsInterval ||
            _extLearningInterval || _extAgeInterval || _extRecordsInterval || _extGuiltInterval;

        _thoughtMetaInitialized = false;
    }

    private static void RefreshCertaintyCurveSign()
    {
        bool hasNeg = false;
        SimpleCurve curve = ConversionTuning.CertaintyPerDayByMoodCurve;
        if (curve != null)
        {
            for (int i = 0; i < curve.PointsCount; i++)
            {
                if (curve[i].y < 0f)
                {
                    hasNeg = true;
                    break;
                }
            }
        }
        _certaintyCurveHasNegative = hasNeg;
    }

    private static bool DoesBuildingOverrideBlocksPawn(Type buildingType)
    {
        return BuildingOverridesBlocksPawnCache.GetOrAdd(buildingType, static t =>
        {
            MethodInfo mi = t.GetMethod(nameof(Building.BlocksPawn), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Pawn) }, null);
            return mi != null && mi.DeclaringType != typeof(Building);
        });
    }

    public static void InvalidateAllWorkTags()
    {
        Interlocked.Increment(ref _workTagsEpoch);
        if (Volatile.Read(ref _workTagsEpoch) <= 0)
        {
            Interlocked.Exchange(ref _workTagsEpoch, 1);
        }
    }

    public static void InvalidatePawnWorkTags(Pawn pawn)
    {
        if (pawn == null) return;
        ref WorkTagCacheSlot slot = ref WorkTagsCache[SlotOf(pawn.thingIDNumber)];
        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = 0;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
        else
        {
            InvalidateAllWorkTags();
        }
    }

    internal static void OnMapDeinited()
    {
        Array.Clear(EquipCompCache, 0, EquipCompCache.Length);
        Array.Clear(PreEvalThoughtsCache, 0, PreEvalThoughtsCache.Length);
        Array.Clear(_workerPreEvalSlots, 0, _workerPreEvalSlots.Length);
    }

    public static void ResetAll()
    {
        InvalidateAllWorkTags();
        Array.Clear(HeldTickCache, 0, HeldTickCache.Length);
        Array.Clear(EquipCompCache, 0, EquipCompCache.Length);
        Array.Clear(MoveTicksCache, 0, MoveTicksCache.Length);
        Array.Clear(HealthCleanCache, 0, HealthCleanCache.Length);
        Array.Clear(ComfyTempCache, 0, ComfyTempCache.Length);
        Array.Clear(WorkTagsCache, 0, WorkTagsCache.Length);
        Array.Clear(GeneCache, 0, GeneCache.Length);
        Array.Clear(LastThoughtUpdateTick, 0, LastThoughtUpdateTick.Length);
        Array.Clear(LastThoughtUpdatePawnId, 0, LastThoughtUpdatePawnId.Length);
        Array.Clear(ApplicableThoughtsCache, 0, ApplicableThoughtsCache.Length);
        Array.Clear(PreEvalThoughtsCache, 0, PreEvalThoughtsCache.Length);
        Array.Clear(_workerPreEvalSlots, 0, _workerPreEvalSlots.Length);
        Array.Clear(EffecterHediffCache, 0, EffecterHediffCache.Length);
        _activeEffecterHoldersCount = 0;
        RefreshExternalPatchFlags();
    }

    public static void Install(Harmony harmony)
    {
        _miPawnTick = AccessTools.Method(typeof(Pawn), "Tick");
        _miPawnTickInterval = AccessTools.Method(typeof(Pawn), "TickInterval", new[] { typeof(int) });

        // 1. Fused Pawn.Tick() & Pawn.TickInterval(int) single-pass replacements
        harmony.Patch(
            _miPawnTick,
            prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(PawnTickPrefix)) { priority = Priority.Last });

        harmony.Patch(
            _miPawnTickInterval,
            prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(PawnTickIntervalPrefix)) { priority = Priority.Last });

        // 2. JobDriver.CheckCurrentToilEndOrFail O(1) bypass when worker core already verified Ongoing this tick!
        _miCheckCurrentToilEndOrFail = AccessTools.Method(typeof(JobDriver), "CheckCurrentToilEndOrFail");
        if (_miCheckCurrentToilEndOrFail != null)
        {
            harmony.Patch(_miCheckCurrentToilEndOrFail,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(CheckCurrentToilEndOrFailPrefix)) { priority = Priority.Last });
        }

        // 3. ThingOwner.DoTick fast-path (for non-pawn containers & fallback holders)
        _miThingOwnerDoTick = AccessTools.Method(typeof(ThingOwner), nameof(ThingOwner.DoTick));
        if (_miThingOwnerDoTick != null)
        {
            harmony.Patch(
                _miThingOwnerDoTick,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(ThingOwnerDoTickPrefix)) { priority = Priority.Last });
        }

        // 4. VerbTracker.VerbsTick fast-path (still benefits turrets & non-pawn verb owners!)
        harmony.Patch(
            AccessTools.Method(typeof(VerbTracker), nameof(VerbTracker.VerbsTick)),
            prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(VerbsTickPrefix)) { priority = Priority.Last });

        // 5. Pawn.CombinedDisabledWorkTags cache
        _miCombinedDisabledWorkTags = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.CombinedDisabledWorkTags));
        if (_miCombinedDisabledWorkTags != null)
        {
            harmony.Patch(_miCombinedDisabledWorkTags,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(CombinedDisabledWorkTagsPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(CombinedDisabledWorkTagsPostfix)) { priority = Priority.Last });
        }

        // 6. Pawn_JobTracker.FinalizeTick O(1) fast-path when no jobs given
        _miJobTrackerFinalizeTick = AccessTools.Method(typeof(Pawn_JobTracker), "FinalizeTick");
        if (_miJobTrackerFinalizeTick != null)
        {
            harmony.Patch(_miJobTrackerFinalizeTick,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(JobTrackerFinalizeTickPrefix)) { priority = Priority.Last });
        }

        // 7. SituationalThoughtHandler.UpdateAllMoodThoughts + ThoughtHandler.TotalMoodOffset
        _miUpdateAllMoodThoughts = AccessTools.Method(typeof(SituationalThoughtHandler), "UpdateAllMoodThoughts");
        if (_miUpdateAllMoodThoughts != null)
        {
            harmony.Patch(_miUpdateAllMoodThoughts,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(UpdateAllMoodThoughtsPrefix)) { priority = Priority.Last });
        }

        _miTotalMoodOffset = AccessTools.Method(typeof(ThoughtHandler), nameof(ThoughtHandler.TotalMoodOffset));
        if (_miTotalMoodOffset != null)
        {
            harmony.Patch(_miTotalMoodOffset,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(TotalMoodOffsetPrefix)) { priority = Priority.Last });
        }

        // 8. Immediate WorkTags & Stat invalidation on Notify_DisabledWorkTypesChanged
        MethodInfo disabledWorkChanged = AccessTools.Method(typeof(Pawn), nameof(Pawn.Notify_DisabledWorkTypesChanged));
        if (disabledWorkChanged != null)
        {
            harmony.Patch(disabledWorkChanged,
                postfix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(OnDisabledWorkTypesChanged)));
        }
        var changeKind = AccessTools.Method(typeof(Pawn), nameof(Pawn.ChangeKind));
        if (changeKind != null)
        {
            harmony.Patch(changeKind, postfix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(OnDisabledWorkTypesChanged)));
        }
        var recalcLifeStage = AccessTools.Method(typeof(Pawn_AgeTracker), "RecalculateLifeStageIndex");
        if (recalcLifeStage != null)
        {
            harmony.Patch(recalcLifeStage, postfix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(OnAgeLifeStageRecalculated)));
        }

        // 9. Fast 6-cell spatial pre-filter for Pawn_InteractionsTracker.TryInteractRandomly
        _miTryInteractRandomly = AccessTools.Method(typeof(Pawn_InteractionsTracker), "TryInteractRandomly");
        if (_miTryInteractRandomly != null)
        {
            harmony.Patch(_miTryInteractRandomly,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(TryInteractRandomlyPrefix)) { priority = Priority.Last });
        }

        // 10. O(1) ConstantThinkTree skip for unmodified HumanlikeConstant / AnimalConstant when all root conditions are provably false
        _miDetermineConstThinkTree = AccessTools.Method(typeof(Pawn_JobTracker), "DetermineNextConstantThinkTreeJob");
        if (_miDetermineConstThinkTree != null)
        {
            harmony.Patch(_miDetermineConstThinkTree,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(DetermineNextConstantThinkTreeJobPrefix)) { priority = Priority.Last });
        }

        // 11. Fast inline Pawn_PathFollower.CostToMoveIntoCell(Pawn, IntVec3) for open/non-door cell transitions
        _miCostToMoveIntoCell = AccessTools.Method(typeof(Pawn_PathFollower), "CostToMoveIntoCell", new[] { typeof(Pawn), typeof(IntVec3) });
        if (_miCostToMoveIntoCell != null)
        {
            harmony.Patch(_miCostToMoveIntoCell,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(CostToMoveIntoCellPrefix)) { priority = Priority.Last });
        }

        // 12. Lock-free GenTemperature.ComfortableTemperatureRange(Pawn) cache (eliminates 8x StatWorker.GetValue calls per pawn every 60 ticks & NormalMaxDanger!)
        _miComfyTempRange = AccessTools.Method(typeof(GenTemperature), nameof(GenTemperature.ComfortableTemperatureRange), new[] { typeof(Pawn) });
        if (_miComfyTempRange != null)
        {
            harmony.Patch(_miComfyTempRange,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(ComfortableTemperatureRangePrefix)) { priority = Priority.Last });
        }

        RefreshExternalPatchFlags();
    }

    public static bool ComfortableTemperatureRangePrefix(Pawn p, ref FloatRange __result)
    {
        bool shouldDefer = ParallelPreTickEngine.ShouldDeferToMainThread;
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableStatCaching ||
            _extComfyTempRange ||
            FastStatCache.HasExternalOuterStatPatch ||
            FastStatCache.HasExternalUncacheableStatPatch ||
            p == null)
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            if (shouldDefer) throw ParallelPreTickEngine.DeferToMainThreadSignal;
            return true;
        }

        int ver = FastStatCache.GetThingVersion(p);
        ref SeqComfyTempSlot slot = ref ComfyTempCache[SlotOf(p.thingIDNumber)];
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int sv = slot.Version;
            int exp = slot.ExpireTick;
            float min = slot.Min;
            float max = slot.Max;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 &&
                pid == p.thingIDNumber &&
                sv == ver &&
                FieldAccess.IsTickValid(ticksGame, exp, 120))
            {
                __result = new FloatRange(min, max);
                return false;
            }
        }

        float cMin = p.GetStatValue(StatDefOf.ComfyTemperatureMin, applyPostProcess: true, 1);
        float cMax = p.GetStatValue(StatDefOf.ComfyTemperatureMax, applyPostProcess: true, 1);
        __result = new FloatRange(cMin, cMax);

        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = p.thingIDNumber;
            slot.Version = ver;
            slot.ExpireTick = ticksGame + 120;
            slot.Min = cMin;
            slot.Max = cMax;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
        return false;
    }

    public static bool CostToMoveIntoCellPrefix(Pawn pawn, IntVec3 c, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extCostToMoveIntoCell ||
            pawn == null ||
            !pawn.Spawned ||
            pawn.Flying ||
            pawn.debugMaxMoveSpeed ||
            (pawn.Downed && pawn.health.CanCrawl))
        {
            return true;
        }

        Map map = pawn.Map;
        if (map == null || !FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;
        if (map.pathing?.For(pawn)?.pathGrid?.GetType() != typeof(Verse.AI.PathGrid)) return true;

        int cIdx = map.cellIndices.CellToIndex(c);
        if ((uint)cIdx >= (uint)map.Area) return true;

        TerrainDef terrain = map.terrainGrid.TerrainAt(cIdx);
        if (terrain == null || terrain.passability == Traversability.Impassable || (terrain.IsWater && pawn.WaterCellCost.HasValue))
        {
            return true;
        }

        List<Thing> things = map.thingGrid.ThingsListAtFast(cIdx);
        int cellCost = terrain.pathCost;
        if (things.Count > 0)
        {
            bool fenceBlocked = pawn.FenceBlocked;
            for (int i = 0; i < things.Count; i++)
            {
                Thing t = things[i];
                if (t is Building_Door) return true;
                ThingDef td = t.def;
                if (td.pathCostIgnoreRepeat) return true;
                if (td.passability == Traversability.Impassable || (fenceBlocked && td.building != null && td.building.isFence))
                {
                    cellCost = 10000;
                    break;
                }
                if (td.pathCost > cellCost)
                {
                    cellCost = td.pathCost;
                }
            }
        }

        Job curJob = pawn.CurJob;
        if (curJob != null)
        {
            Pawn sameAs = pawn.jobs?.curDriver?.locomotionUrgencySameAs;
            if (sameAs != null && sameAs != pawn && sameAs.Spawned)
            {
                return true;
            }
        }

        int snowAdd = WeatherBuildupUtility.MovementTicksAddOn(map.snowGrid.GetCategory(c));
        if (snowAdd > cellCost) cellCost = snowAdd;
        if (ModsConfig.OdysseyActive)
        {
            int sandAdd = WeatherBuildupUtility.MovementTicksAddOn(map.sandGrid.GetCategory(c));
            if (sandAdd > cellCost) cellCost = sandAdd;
        }

        IntVec3 pPos = pawn.Position;
        bool diagonal = c.x != pPos.x && c.z != pPos.z;
        bool roofedPos = map.roofGrid.Roofed(pPos);
        int weatherBits = roofedPos ? 0 : BitConverter.SingleToInt32Bits(map.weatherManager.CurMoveSpeedMultiplier);
        int glowBits = BitConverter.SingleToInt32Bits(map.glowGrid.GroundGlowAt(pPos));
        bool carryingPawn = pawn.carryTracker?.CarriedThing != null && pawn.carryTracker.CarriedThing.def.category == ThingCategory.Pawn;
        bool inRestraints = RestraintsUtility.InRestraints(pawn);
        int stateKey = glowBits ^ (weatherBits * 397) ^ (FastStatCache.EnvEpoch * 16777619) ^ (roofedPos ? 1 : 0) ^ (carryingPawn ? 2 : 0) ^ (inRestraints ? 4 : 0);

        int ver = FastStatCache.GetThingVersion(pawn);
        ref PawnMoveTicksSlot mSlot = ref MoveTicksCache[SlotOf(pawn.thingIDNumber)];
        float baseMoveTicks = -1f;
        uint mSeq = Volatile.Read(ref mSlot.Seq);
        if ((mSeq & 1u) == 0u)
        {
            int pid = mSlot.PawnId;
            int sv = mSlot.Version;
            int sk = mSlot.StateKey;
            int exp = mSlot.ExpireTick;
            float cardCached = mSlot.CardinalTicks;
            float diagCached = mSlot.DiagonalTicks;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref mSlot.Seq) == mSeq && pid == pawn.thingIDNumber && sv == ver && sk == stateKey && FieldAccess.IsTickValid(ticksGame, exp, 15))
            {
                baseMoveTicks = diagonal ? diagCached : cardCached;
            }
        }
        if (baseMoveTicks < 0f)
        {
            float card = pawn.TicksPerMoveCardinal;
            float diag = pawn.TicksPerMoveDiagonal;
            uint cur = Volatile.Read(ref mSlot.Seq);
            if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref mSlot.Seq, cur + 1u, cur) == cur)
            {
                mSlot.PawnId = pawn.thingIDNumber;
                mSlot.Version = ver;
                mSlot.StateKey = stateKey;
                mSlot.CardinalTicks = card;
                mSlot.DiagonalTicks = diag;
                mSlot.ExpireTick = ticksGame + 15;
                Volatile.Write(ref mSlot.Seq, cur + 2u);
            }
            baseMoveTicks = diagonal ? diag : card;
        }

        float num = baseMoveTicks + cellCost;
        Building edifice = map.edificeGrid[cIdx];
        if (edifice != null)
        {
            num += (int)edifice.PathWalkCostFor(pawn);
        }
        if (terrain.tags != null && pawn.kindDef?.moveSpeedFactorByTerrainTag != null && pawn.kindDef.moveSpeedFactorByTerrainTag.Count > 0)
        {
            List<string> tags = terrain.tags;
            var factorMap = pawn.kindDef.moveSpeedFactorByTerrainTag;
            for (int i = 0; i < tags.Count; i++)
            {
                if (factorMap.TryGetValue(tags[i], out float factor))
                {
                    num /= factor;
                }
            }
        }
        if (num > 450f)
        {
            num = 450f;
        }
        if (curJob != null)
        {
            switch (curJob.locomotionUrgency)
            {
                case LocomotionUrgency.Amble:
                    num *= 3f;
                    if (num < 60f) num = 60f;
                    break;
                case LocomotionUrgency.Walk:
                    num *= 2f;
                    if (num < 50f) num = 50f;
                    break;
                case LocomotionUrgency.Sprint:
                    num = Mathf.RoundToInt(num * 0.75f);
                    break;
            }
        }

        __result = Mathf.Max(num, 1f);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanFastSkipConstantThinkTree(Pawn pawn, int ticksGame, MapSpatialCache.MapData data)
    {
        if (ModCompatibility.MultiFloorSingleMapActive) return false;
        if (pawn == null || !pawn.Spawned || pawn.Map == null || pawn.thinker == null) return false;

        ThinkTreeDef tree = pawn.thinker.ConstantThinkTree;
        if (tree == null) return true;

        if (!_constTreesChecked)
        {
            ThinkTreeDef hc = DefDatabase<ThinkTreeDef>.GetNamedSilentFail("HumanlikeConstant");
            if (hc?.thinkRoot?.subNodes?.Count == 3) _vanillaHumanConstant = hc;
            ThinkTreeDef ac = DefDatabase<ThinkTreeDef>.GetNamedSilentFail("AnimalConstant");
            if (ac?.thinkRoot?.subNodes?.Count == 4) _vanillaAnimalConstant = ac;
            _constTreesChecked = true;
        }

        if (tree != _vanillaHumanConstant && tree != _vanillaAnimalConstant) return false;
        if (data == null || data.PreparedTick != ticksGame) return false;

        Lord lord = pawn.GetLord();
        if (lord != null)
        {
            if (tree != _vanillaHumanConstant || pawn.IsPrisoner) return false;
            PawnDuty duty = pawn.mindState?.duty;
            if (duty == null) return false;
            if (duty.def.constantThinkNode != null && !(duty.def == DutyDefOf.AssaultColony && !duty.pickupOpportunisticWeapon))
            {
                return false;
            }
        }

        if (tree == _vanillaHumanConstant)
        {
            if (pawn.Drafted || pawn.InMentalState || !pawn.Awake() || (pawn.Downed && !pawn.health.CanCrawl))
            {
                return true;
            }
            if (pawn.mindState?.knownExploder == null &&
                (!data.HasVacuum || !data.HasAnyVacuumExposedPawn) &&
                !data.HasActiveGravEngineOrders &&
                !data.HasAutoJoinableCaravan &&
                !pawn.Crawling &&
                (data.FireCount == 0 || !pawn.IsBurning()))
            {
                Pawn_PlayerSettings ps = pawn.playerSettings;
                if (ps == null || !ps.UsesConfigurableHostilityResponse || ps.hostilityResponse == HostilityResponseMode.Ignore || pawn.Downed)
                {
                    return true;
                }
                if (ps.hostilityResponse == HostilityResponseMode.Flee &&
                    pawn.CurJob != null &&
                    pawn.CurJob.def == JobDefOf.FleeAndCower &&
                    pawn.CurJob.jobGiver is JobGiver_ConfigurableHostilityResponse)
                {
                    return true;
                }
                if (pawn.Faction == Faction.OfPlayer &&
                    !data.HasAlwaysFlee &&
                    (!pawn.IsSlave || !ModsConfig.IdeologyActive || !SlaveRebellionUtility.IsRebelling(pawn)))
                {
                    if (data.PlayerHasZeroHostiles)
                    {
                        return true;
                    }
                    IntVec3 pPos = pawn.Position;
                    int maxDist = ps.hostilityResponse == HostilityResponseMode.Flee ? 8 : 21;
                    if (pPos.x < data.HostileMinX - maxDist || pPos.x > data.HostileMaxX + maxDist ||
                        pPos.z < data.HostileMinZ - maxDist || pPos.z > data.HostileMaxZ + maxDist)
                    {
                        return true;
                    }
                    int maxDistSq = maxDist * maxDist;
                    MapSpatialCache.HostileEntry[] hArr = data.PlayerHostiles;
                    int hCount = data.PlayerHostileCount;
                    if (hCount < 0)
                    {
                        return false;
                    }
                    bool anyInRange = false;
                    for (int i = 0; i < hCount; i++)
                    {
                        if ((hArr[i].Pos - pPos).LengthHorizontalSquared <= maxDistSq)
                        {
                            anyInRange = true;
                            break;
                        }
                    }
                    if (!anyInRange)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        if (!data.HasActiveGravEngineOrders && !data.HasAutoJoinableCaravan && !data.HasAlwaysFlee)
        {
            if (pawn.Downed || pawn.InMentalState || !pawn.Awake())
            {
                return true;
            }
            if (pawn.Faction == null && data.FireCount < 60)
            {
                return true;
            }
            if (pawn.Faction == Faction.OfPlayer)
            {
                Pawn master = pawn.playerSettings?.RespectedMaster;
                bool canSkipForMaster = master == null ||
                                        (master.Spawned &&
                                         (!pawn.playerSettings.followDrafted || !master.Drafted) &&
                                         (!pawn.playerSettings.followFieldwork || master.mindState?.lastJobTag != JobTag.Fieldwork) &&
                                         pawn.CurJobDef != JobDefOf.Follow &&
                                         pawn.CurJobDef != JobDefOf.FollowClose);
                if (canSkipForMaster)
                {
                    if (pawn.Map.IsPlayerHome || data.PlayerHasZeroHostiles)
                    {
                        return true;
                    }
                    IntVec3 aPos = pawn.Position;
                    if (aPos.x < data.HostileMinX - 19 || aPos.x > data.HostileMaxX + 19 ||
                        aPos.z < data.HostileMinZ - 19 || aPos.z > data.HostileMaxZ + 19)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public static bool DetermineNextConstantThinkTreeJobPrefix(Pawn_JobTracker __instance, ref ThinkResult __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extDetermineConstThinkTree || __instance == null) return true;
        Pawn pawn = JobTrackerPawn(__instance);
        if (pawn == null || !pawn.Spawned || pawn.Map == null || pawn.thinker == null) return true;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;
        MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(pawn.Map);
        if (CanFastSkipConstantThinkTree(pawn, ticksGame, data))
        {
            __result = ThinkResult.NoJob;
            return false;
        }
        return true;
    }

    public static void OnDisabledWorkTypesChanged(Pawn __instance)
    {
        if (__instance != null)
        {
            InvalidatePawnWorkTags(__instance);
            FastStatCache.BumpThingVersion(__instance);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
    private static extern ref Pawn AgeTrackerPawnField(Pawn_AgeTracker tracker);

    public static void OnAgeLifeStageRecalculated(Pawn_AgeTracker __instance)
    {
        if (__instance != null)
        {
            Pawn p = AgeTrackerPawnField(__instance);
            if (p != null)
            {
                InvalidatePawnWorkTags(p);
                FastStatCache.BumpThingVersion(p);
            }
        }
    }

    public static bool TryInteractRandomlyPrefix(Pawn_InteractionsTracker __instance, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || ModCompatibility.MultiFloorSingleMapActive || _extTryInteractRandomly || __instance == null)
        {
            return true;
        }
        if (__instance.InteractedTooRecentlyToInteract())
        {
            __result = false;
            return false;
        }
        Pawn pawn = InteractionsPawn(__instance);
        if (pawn?.Map == null || pawn.Faction == null)
        {
            return true;
        }
        if (pawn.carryTracker?.CarriedThing is Pawn)
        {
            return true;
        }

        Map map = pawn.Map;
        IntVec3 root = pawn.Position;
        MapSpatialCache.MapData mapData = MapSpatialCache.GetOrCreate(map);
        if (mapData != null && FieldAccess.TryGetPlayingTicks(out int ticksGame) && mapData.PreparedTick == ticksGame && root.InBounds(map))
        {
            byte[] counts = mapData.PawnCountPerCell;
            int sx = map.Size.x;
            int sz = map.Size.z;
            int rx = root.x;
            int rz = root.z;
            int rootIdx = rz * sx + rx;
            int zMin = rz - 6; if (zMin < 0) zMin = 0;
            int zMax = rz + 6; if (zMax >= sz) zMax = sz - 1;
            int xMin = rx - 6; if (xMin < 0) xMin = 0;
            int xMax = rx + 6; if (xMax >= sx) xMax = sx - 1;

            ThingGrid thingGrid = map.thingGrid;
            bool checkRecipient = !_extCanReceiveRandomInteraction;
            bool foundCandidate = false;

            // Cross-faction-safe 6-cell circle scan: NEVER filters by other.Faction == pawn.Faction!
            for (int z = zMin; z <= zMax && !foundCandidate; z++)
            {
                int dz = z - rz;
                int remSq = 36 - dz * dz;
                int row = z * sx;
                for (int x = xMin; x <= xMax; x++)
                {
                    int dx = x - rx;
                    if (dx * dx > remSq) continue;
                    int cellIdx = row + x;
                    byte cnt = counts[cellIdx];
                    if (cellIdx == rootIdx ? cnt <= 1 : cnt == 0) continue;

                    List<Thing> things = thingGrid.ThingsListAtFast(cellIdx);
                    for (int k = 0; k < things.Count; k++)
                    {
                        if (things[k] is Pawn other && other != pawn &&
                            (!checkRecipient || (other.RaceProps.Humanlike && !other.Downed && !other.InAggroMentalState && other.Awake())))
                        {
                            foundCandidate = true;
                            break;
                        }
                    }
                    if (foundCandidate) break;
                }
            }

            if (!foundCandidate)
            {
                __result = false;
                return false;
            }
            return true;
        }

        IReadOnlyList<Pawn> allPawns = map.mapPawns.AllPawnsSpawned;
        bool anyWithin6 = false;
        for (int i = 0; i < allPawns.Count; i++)
        {
            Pawn other = allPawns[i];
            if (other != null && other != pawn && other.Spawned && (other.Position - root).LengthHorizontalSquared <= 36)
            {
                anyWithin6 = true;
                break;
            }
        }

        if (!anyWithin6)
        {
            __result = false;
            return false;
        }
        return true;
    }

    // --- Fused Single-Pass Pawn.Tick() & Pawn.TickInterval(int) ---
    public static bool PawnTickPrefix(Pawn __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extPawnTickTranspiler || FastThingCompPatches.HasExternalThingWithCompsTick || __instance == null || __instance.GetType() != typeof(Pawn)) return true;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        ExecuteFusedPawnTick(__instance, ticksGame);
        return false;
    }

    public static bool PawnTickIntervalPrefix(Pawn __instance, int delta)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extPawnTickIntervalTranspiler || FastThingCompPatches.HasExternalThingWithCompsTickInterval || __instance == null || __instance.GetType() != typeof(Pawn)) return true;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        ExecuteFusedPawnTickInterval(__instance, delta, ticksGame);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinalizeTickInline(Pawn_JobTracker jobs, int now)
    {
        if (FieldAccess.JobsGivenThisTick(jobs) == 0)
        {
            List<int> recent = FieldAccess.JobsGivenRecentTicks(jobs);
            ref int lastTick = ref FieldAccess.JobTrackerLastTickFinalized(jobs);
            if (recent.Count == 0)
            {
                lastTick = now;
                return;
            }
            if (now - lastTick >= 10)
            {
                recent.Clear();
                FieldAccess.JobsGivenRecentTicksTextual(jobs).Clear();
                lastTick = now;
                return;
            }
        }
        FieldAccess.CallJobTrackerFinalizeTick(jobs);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JobTrackerTickIntervalInline(Pawn_JobTracker jobs, Pawn pawn, int delta, int ticksGame, MapSpatialCache.MapData mapData)
    {
        if (jobs == null) return;
        if (jobs.GetType() != typeof(Pawn_JobTracker))
        {
            jobs.JobTrackerTickInterval(delta);
            return;
        }
        if (pawn.IsHashIntervalTick(30, delta) && !CanFastSkipConstantThinkTree(pawn, ticksGame, mapData))
        {
            jobs.JobTrackerTickInterval(delta);
            return;
        }

        JobDriver curDriver = jobs.curDriver;
        Job curJob = jobs.curJob;
        if (curDriver == null || curJob == null)
        {
            jobs.JobTrackerTickInterval(delta);
            return;
        }

        if (ticksGame != curJob.startTick &&
            (curJob.intervalScalingTarget != TargetIndex.None ||
             (curJob.expiryInterval > 0 && curJob.startTick + curJob.expiryInterval <= ticksGame && pawn.IsHashIntervalTick(curJob.expiryInterval, delta))))
        {
            jobs.JobTrackerTickInterval(delta);
            return;
        }

        if (!FieldAccess.DriverWantBeginNextToil(curDriver))
        {
            List<Toil> toils = FieldAccess.DriverToils(curDriver);
            int toilIdx = FieldAccess.DriverCurToilIndex(curDriver);
            if ((uint)toilIdx < (uint)toils.Count)
            {
                Toil curToil = toils[toilIdx];
                if (curToil != null && (curToil.preTickIntervalActions != null || curToil.tickIntervalAction != null))
                {
                    try
                    {
                        int startingJobId = curJob.loadID;
                        List<Action<int>> preInterval = curToil.preTickIntervalActions;
                        bool aborted = false;
                        if (preInterval != null)
                        {
                            for (int i = 0; i < preInterval.Count; i++)
                            {
                                preInterval[i](delta);
                                Job nowJob = jobs.curJob;
                                if (nowJob != curJob || nowJob.loadID != startingJobId ||
                                    (uint)FieldAccess.DriverCurToilIndex(curDriver) >= (uint)toils.Count ||
                                    toils[FieldAccess.DriverCurToilIndex(curDriver)] != curToil ||
                                    FieldAccess.DriverWantBeginNextToil(curDriver))
                                {
                                    aborted = true;
                                    break;
                                }
                            }
                        }
                        if (!aborted && curToil.tickIntervalAction != null)
                        {
                            int fastRes = TryCheckFastToilIntervalAction(pawn, curDriver, curJob, curToil, delta, ticksGame, mapData);
                            if (fastRes == 2)
                            {
                                curDriver.collideWithPawns = false;
                            }
                            else if (fastRes == 0)
                            {
                                curToil.tickIntervalAction(delta);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        JobUtility.TryStartErrorRecoverJob(pawn, "Exception in JobDriver tick for pawn " + pawn.ToStringSafe(), ex, curDriver);
                    }
                }
            }
        }

        if (jobs.curJob == null && !pawn.Dead && pawn.mindState.Active)
        {
            FieldAccess.CallJobTrackerTryFindAndStartJob(jobs);
        }
        FinalizeTickInline(jobs, ticksGame);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasNoOtherPawnIn3x3(IntVec3 pos, Map map, MapSpatialCache.MapData mapData)
    {
        byte[] counts = mapData.PawnCountPerCell;
        int sx = map.Size.x;
        int sz = map.Size.z;
        int x0 = pos.x - 1;
        int x1 = pos.x + 1;
        int z0 = pos.z - 1;
        int z1 = pos.z + 1;
        if (x0 < 0) x0 = 0;
        if (x1 >= sx) x1 = sx - 1;
        if (z0 < 0) z0 = 0;
        if (z1 >= sz) z1 = sz - 1;

        int sum = 0;
        for (int z = z0; z <= z1; z++)
        {
            int row = z * sx;
            for (int x = x0; x <= x1; x++)
            {
                sum += counts[row + x];
            }
        }
        return sum <= 1;
    }

    /// <summary>
    /// Fast read-only classifier for vanilla JobDriver_Wait / JobDriver_WaitMaintainPosture / JobDriver_AttackStatic tickIntervalAction.
    /// Returns: 0 = must execute full tickIntervalAction on Main Thread; 1 = guaranteed no-op; 2 = guaranteed no-op + set driver.collideWithPawns = false.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TryCheckFastToilIntervalAction(
        Pawn pawn,
        JobDriver driver,
        Job curJob,
        Toil curToil,
        int delta,
        int ticksGame,
        MapSpatialCache.MapData mapData)
    {
        if (ModCompatibility.MultiFloorSingleMapActive || curToil.preTickIntervalActions != null) return 0;
        Type dt = driver.GetType();
        if ((dt == typeof(JobDriver_Wait) || dt == typeof(JobDriver_WaitMaintainPosture)) && !_extWaitIntervalFastPath)
        {
            if (curJob.forceSleep) return 0;
            bool isWaitCombat = curJob.def == JobDefOf.Wait_Combat;
            if (isWaitCombat && curJob.expiryInterval == -1 && !pawn.Drafted) return 0;

            if (!GenTicks.IsTickIntervalDelta(pawn.thingIDNumber, 4, delta))
            {
                return 1;
            }
            if (!pawn.kindDef.canMeleeAttack ||
                pawn.Downed ||
                (pawn.stances != null && pawn.stances.FullBodyBusy) ||
                pawn.IsCarryingPawn() ||
                pawn.IsShambler ||
                (!pawn.IsPlayerControlled && pawn.IsPsychologicallyInvisible()))
            {
                return 1;
            }
            if (mapData == null || mapData.PreparedTick != ticksGame || !pawn.Spawned || pawn.Map != mapData.Map)
            {
                return 0;
            }

            // If no fires could be beaten by this pawn and no other pawn exists in the 3x3 neighborhood, adjacent loop is provably empty!
            bool mightBeatFire = mapData.FireCount > 0 && pawn.RaceProps.ToolUser && pawn.Faction == Faction.OfPlayer;
            if (mightBeatFire || !HasNoOtherPawnIn3x3(pawn.Position, mapData.Map, mapData))
            {
                return 0;
            }

            if (!isWaitCombat)
            {
                return 2;
            }

            // Wait_Combat ranged auto-attack check: if no ranged attack or no hostile within weapon range, also provably empty!
            if (!curJob.canUseRangedWeapon || (pawn.drafter != null && !pawn.drafter.FireAtWill))
            {
                return 2;
            }
            if (pawn.Faction == Faction.OfPlayer &&
                !pawn.InMentalState &&
                !pawn.IsSlave &&
                !PrisonBreakUtility.IsPrisonBreaking(pawn) &&
                (!ModsConfig.IdeologyActive || !SlaveRebellionUtility.IsRebelling(pawn)))
            {
                if (mapData.PlayerHasZeroHostiles)
                {
                    return 2;
                }
                // Match Pawn.CurrentEffectiveVerb without touching static Pawn_MeleeVerbs lists on worker threads:
                // only fast-path when standing off edifice (no manned turret) and PrimaryEq.PrimaryVerb is directly selected by TryGetAttackVerb.
                if (!pawn.IsColonist)
                {
                    return 0;
                }
                Map m = mapData.Map;
                if (m.edificeGrid[m.cellIndices.CellToIndex(pawn.Position)] != null)
                {
                    return 0;
                }
                Verb effVerb = pawn.equipment?.PrimaryEq?.PrimaryVerb;
                if (effVerb == null || effVerb.GetType().Assembly != typeof(Verb).Assembly || !effVerb.Available() || effVerb.verbProps.onlyManualCast)
                {
                    return 0;
                }
                if (effVerb.verbProps.IsMeleeAttack)
                {
                    return 2;
                }
                int pad = (int)Math.Ceiling(effVerb.EffectiveRange) + 2;
                IntVec3 pPos = pawn.Position;
                if (pPos.x < mapData.HostileMinX - pad || pPos.x > mapData.HostileMaxX + pad ||
                    pPos.z < mapData.HostileMinZ - pad || pPos.z > mapData.HostileMaxZ + pad)
                {
                    return 2;
                }
            }
            return 0;
        }

        if (dt == typeof(JobDriver_AttackStatic) && !_extAttackStaticIntervalFastPath)
        {
            if (pawn.stances == null || !pawn.stances.FullBodyBusy) return 0;
            LocalTargetInfo targA = curJob.targetA;
            if (!targA.IsValid) return 0;
            if (targA.HasThing)
            {
                Thing t = targA.Thing;
                if (t == null || t.Destroyed) return 0;
                if (t is Pawn tp && ((!FieldAccess.AttackStaticStartedIncap((JobDriver_AttackStatic)driver) && tp.Downed) || tp.IsPsychologicallyInvisible()))
                {
                    return 0;
                }
            }
            return 1;
        }

        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanSkipHealth60TickOnWorker(Pawn pawn, Pawn_HealthTracker health, List<Hediff> hediffs, Map map, int ticksGame)
    {
        RaceHediffGiverEntry[] givers = GetRaceHediffGivers(pawn.def);
        int gCount = givers.Length;
        if (gCount > 0)
        {
            bool tempInit = false;
            float ambientTemp = 21f;
            FloatRange comfy = default;
            HediffSet hSet = health.hediffSet;
            int hCount = hediffs.Count;

            for (int i = 0; i < gCount; i++)
            {
                ref RaceHediffGiverEntry entry = ref givers[i];
                if (entry.Kind == 4) return false;
                if (entry.Kind == 1) // Hypothermia
                {
                    if (!tempInit)
                    {
                        if (_extComfyTempRange) return false;
                        Room r = map.regionGrid.GetValidRegionAt_NoRebuild(pawn.Position)?.Room;
                        if (r == null) return false;
                        if (!FastStatCache.IsThingStatCachedInL2(pawn, StatDefOf.ComfyTemperatureMin, ticksGame) ||
                            !FastStatCache.IsThingStatCachedInL2(pawn, StatDefOf.ComfyTemperatureMax, ticksGame))
                        {
                            return false;
                        }
                        ambientTemp = r.Temperature;
                        comfy = pawn.ComfortableTemperatureRange();
                        tempInit = true;
                    }
                    if (ambientTemp < comfy.min - 10f ||
                        (hCount > 0 && hSet.HasHediff((pawn.RaceProps.FleshType == FleshTypeDefOf.Insectoid) ? ((HediffGiver_Hypothermia)entry.Giver).hediffInsectoid : entry.Giver.hediff)))
                    {
                        return false;
                    }
                }
                else if (entry.Kind == 2) // Heat
                {
                    if (!tempInit)
                    {
                        if (_extComfyTempRange) return false;
                        Room r = map.regionGrid.GetValidRegionAt_NoRebuild(pawn.Position)?.Room;
                        if (r == null) return false;
                        if (!FastStatCache.IsThingStatCachedInL2(pawn, StatDefOf.ComfyTemperatureMin, ticksGame) ||
                            !FastStatCache.IsThingStatCachedInL2(pawn, StatDefOf.ComfyTemperatureMax, ticksGame))
                        {
                            return false;
                        }
                        ambientTemp = r.Temperature;
                        comfy = pawn.ComfortableTemperatureRange();
                        tempInit = true;
                    }
                    if (ambientTemp > comfy.max + 10f ||
                        (hCount > 0 && hSet.HasHediff(entry.Giver.hediff)))
                    {
                        return false;
                    }
                }
                else if (entry.Kind == 3) // Bleeding
                {
                    if (hCount > 0)
                    {
                        // Never invoke uncached or externally-patched HediffSet.BleedRateTotal on worker threads (e.g. Isekai static Dictionary compCache race!)
                        float cachedBleed = HediffSetCachedBleedRate(hSet);
                        if (_extBleedRateTotal || cachedBleed < 0f || cachedBleed >= 0.1f || hSet.HasHediff(entry.Giver.hediff))
                        {
                            return false;
                        }
                    }
                }
            }
        }

        if (pawn.story != null)
        {
            List<Trait> allTraits = pawn.story.traits.allTraits;
            for (int tIdx = 0; tIdx < allTraits.Count; tIdx++)
            {
                Trait tr = allTraits[tIdx];
                if (!tr.Suppressed && tr.CurrentData.randomDiseaseMtbDays > 0f)
                {
                    return false;
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AutoUndraftTickIntervalInline(Pawn_DraftController drafter, Pawn pawn, int delta, int ticksGame, MapSpatialCache.MapData mapData)
    {
        if (!GenTicks.IsTickIntervalDelta(100, delta) && pawn.Drafted)
        {
            AutoUndrafter au = FieldAccess.DraftAutoUndrafter(drafter);
            if (au == null)
            {
                drafter.DraftControllerTickInterval(delta);
                return;
            }
            ref int lastNonWait = ref FieldAccess.AutoUndrafterLastNonWaitingTick(au);
            Job curJob = pawn.jobs?.curJob;
            if ((curJob != null && curJob.def != JobDefOf.Wait_Combat) || mapData.HasActiveThreatToPlayer)
            {
                lastNonWait = ticksGame;
            }
            else if (!pawn.IsColonyMech && ticksGame - lastNonWait >= 10000)
            {
                drafter.Drafted = false;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SkillsTickIntervalInline(Pawn_SkillTracker tracker, Pawn pawn, int ticksGame, MapSpatialCache.MapData mapData)
    {
        if (!FieldAccess.CallSkillTrackerCanGainXp(tracker)) return;

        int hour = (mapData != null && mapData.PreparedTick == ticksGame) ? mapData.CachedHourInteger : GenLocalDate.HourInteger(pawn);
        List<SkillRecord> skills = tracker.skills;
        int count = skills.Count;

        if (hour == 0)
        {
            ref int lastReset = ref FieldAccess.SkillTrackerLastXpReset(tracker);
            if (lastReset < 0 || ticksGame - lastReset >= 30000)
            {
                for (int i = 0; i < count; i++)
                {
                    skills[i].xpSinceMidnight = 0f;
                }
                lastReset = ticksGame;
            }
        }

        TraitSet traits = pawn.story?.traits;
        if (ModsConfig.AnomalyActive && traits != null && traits.HasTrait(TraitDefOf.PerfectMemory))
        {
            return;
        }
        float factor = (traits != null && traits.HasTrait(TraitDefOf.GreatMemory)) ? 0.5f : 1f;
        for (int i = 0; i < count; i++)
        {
            SkillRecord sr = skills[i];
            int lvl = sr.levelInt;
            if (lvl < 10 || sr.TotallyDisabled) continue;
            float decay = lvl switch
            {
                10 => -0.1f,
                11 => -0.2f,
                12 => -0.4f,
                13 => -0.6f,
                14 => -1f,
                15 => -1.8f,
                16 => -2.8f,
                17 => -4f,
                18 => -6f,
                19 => -8f,
                20 => -12f,
                _ => 0f
            };
            if (decay != 0f)
            {
                float xp = decay * factor;
                sr.xpSinceLastLevel += xp;
                sr.xpSinceMidnight += xp;
                if (lvl == 20 && sr.xpSinceLastLevel > sr.XpRequiredForLevelUp - 1f)
                {
                    sr.xpSinceLastLevel = sr.XpRequiredForLevelUp - 1f;
                }
                bool leveledDown = false;
                while (sr.xpSinceLastLevel <= -1000f)
                {
                    sr.levelInt--;
                    leveledDown = true;
                    sr.xpSinceLastLevel += sr.XpRequiredForLevelUp;
                    if (sr.levelInt <= 0)
                    {
                        sr.levelInt = 0;
                        sr.xpSinceLastLevel = 0f;
                        break;
                    }
                }
                if (leveledDown)
                {
                    FastStatCache.BumpThingVersion(pawn);
                }
            }
        }
    }

    /// <summary>
    /// Executes pure pawn-local Pawn.TickInterval(delta) work directly on a worker core when no global-mutating
    /// hash intervals or toil interval actions fire on this tick. Zero cross-pawn writes, zero global state writes.
    /// Returns true iff TickInterval(delta) was completely executed and ThingTickDelta was reset to 0.
    /// </summary>
    internal static bool TryExecutePureLocalIntervalOnWorker(
        Pawn pawn,
        JobDriver driver,
        Toil curToil,
        int delta,
        int ticksGame,
        MapSpatialCache.MapData mapData,
        bool hasReverifiableConds = false) =>
        TryExecutePureLocalIntervalOnWorker(pawn, driver, curToil, delta, ticksGame, mapData, hasReverifiableConds, out _, out _);

    internal static bool TryExecutePureLocalIntervalOnWorker(
        Pawn pawn,
        JobDriver driver,
        Toil curToil,
        int delta,
        int ticksGame,
        MapSpatialCache.MapData mapData,
        bool hasReverifiableConds,
        out int prevLastTickFinalized,
        out bool clearedInteractionsWant)
    {
        prevLastTickFinalized = -1;
        clearedInteractionsWant = false;
        if (_anyExtIntervalWorkerBlockingPatch || ModCompatibility.MultiFloorSingleMapActive) return false;
        // Canonical Spawned Pawn (pawn.Spawned && pawn.Map != null && pawn.GetType() == typeof(Pawn)):
        // Thing.Suspended is always false when Spawned, and Pawn.SpawnSetup removes the pawn from Find.WorldPawns
        // (and WorldPawns.PassToWorld rejects Spawned pawns), so IsWorldPawn() and Pawn.Suspended are guaranteed false
        // without calling non-thread-safe Find.WorldPawns.GetSituation / Contains on worker threads!
        if (pawn == null || !pawn.Spawned || pawn.Dead || pawn.GetType() != typeof(Pawn)) return false;
        if (DebugSettings.noAnimals && pawn.IsAnimal) return false;
        if (mapData == null || mapData.PreparedTick != ticksGame) return false;
        if (!FastThingCompPatches.PawnHasNoIntervalComps(pawn, delta)) return false;

        Map map = mapData.Map;
        if (map == null || pawn.Map != map) return false;

        bool is150 = pawn.IsHashIntervalTick(150, delta);
        // Fast O(1) 150-tick reject before doing any toil/health/stat preflight (150-tick runs Needs/MentalBreaker/Psychic on Main Thread!)
        if (is150) return false;
        bool is60 = pawn.IsHashIntervalTick(60, delta);
        bool is100 = pawn.IsHashIntervalTick(100, delta);

        // 1. JobTracker preflight
        Pawn_JobTracker jobs = pawn.jobs;
        if (jobs == null || jobs.GetType() != typeof(Pawn_JobTracker)) return false;
        Job curJob = jobs.curJob;
        if (driver == null || curJob == null || jobs.curDriver != driver || FieldAccess.DriverWantBeginNextToil(driver)) return false;
        if (curToil == null || curToil.preTickIntervalActions != null) return false;
        int fastToilIntervalKind = 0;
        if (curToil.tickIntervalAction != null)
        {
            fastToilIntervalKind = TryCheckFastToilIntervalAction(pawn, driver, curJob, curToil, delta, ticksGame, mapData);
            if (fastToilIntervalKind == 0) return false;
        }
        if (pawn.IsHashIntervalTick(30, delta) && !CanFastSkipConstantThinkTree(pawn, ticksGame, mapData)) return false;
        if (ticksGame != curJob.startTick &&
            (curJob.intervalScalingTarget != TargetIndex.None ||
             (curJob.expiryInterval > 0 && curJob.startTick + curJob.expiryInterval <= ticksGame && pawn.IsHashIntervalTick(curJob.expiryInterval, delta))))
        {
            return false;
        }
        if (FieldAccess.JobsGivenThisTick(jobs) != 0) return false;
        List<int> recentJobs = FieldAccess.JobsGivenRecentTicks(jobs);
        bool clearRecentJobs = recentJobs.Count > 0;
        if (clearRecentJobs && ticksGame - FieldAccess.JobTrackerLastTickFinalized(jobs) < 10) return false;

        // 2. Cheap MindState / Carry / Infection / NamePrompt / Apparel / Interactions / Caller / Relations / Psychic / Royalty / Guilt preflight BEFORE expensive health temp checks!
        Pawn_MindState ms = pawn.mindState;
        if (ms == null) return false;
        if (ms.wantsToTradeWithColony || ms.meleeThreat != null || pawn.InMentalState) return false;
        if (ms.mentalBreaker == null || ms.mentalFitGenerator == null) return false;
        if (FieldAccess.MentalBreakerTicksUntil(ms.mentalBreaker) > 0) return false;
        if (FieldAccess.MentalFitTicksUntil(ms.mentalFitGenerator) > 0) return false;
        if (ms.inspirationHandler != null)
        {
            if (ms.inspirationHandler.Inspired) return false;
            if (is100 && pawn.needs?.mood != null && pawn.needs.mood.CurLevel >= 0.5f)
            {
                if (!FastStatCache.CanReadPawnCapacityOnWorker(pawn, PawnCapacityDefOf.Consciousness)) return false;
                if (pawn.health.capacities.CanBeAwake) return false;
            }
        }
        bool clearCloseHostiles = false;
        if (is100)
        {
            if (!FastWorkAndSearchPatches.HasExternalEnemiesAreNearbyPatch &&
                pawn.Faction == Faction.OfPlayer &&
                !pawn.IsSlave &&
                !pawn.IsPrisoner &&
                mapData.PlayerHasZeroHostiles)
            {
                clearCloseHostiles = true;
            }
            else
            {
                return false;
            }
        }
        if (ms.WillJoinColonyIfRescued) return false;
        if (pawn.IsWildMan() && !ms.WildManEverReachedOutside) return false;
        if (pawn.RaceProps.IsFlesh && pawn.needs?.mood != null && pawn.IsHashIntervalTick(120, delta))
        {
            TerrainDef terr = map.terrainGrid.TerrainAt(map.cellIndices.CellToIndex(pawn.Position));
            if (terr.traversedThought != null || map.weatherManager.CurWeatherLerped.weatherThought != null || mapData.HasActiveGas)
            {
                return false;
            }
        }
        if (ms.enemyTarget is Pawn ep && ep.mindState != null && ep.mindState.lastCombatantTick != ticksGame) return false;

        if (pawn.carryTracker != null && pawn.carryTracker.CarriedThing is Pawn) return false;
        bool doInfectionAge = false;
        if (pawn.RaceProps.Humanlike && pawn.infectionVectors != null && pawn.infectionVectors.PathwaysCount > 0)
        {
            if (pawn.IsHashIntervalTick(600, delta)) return false;
            doInfectionAge = true;
        }
        if (pawn.showNamePromptOnTick == ticksGame) return false;
        Pawn_ApparelTracker app = pawn.apparel;
        if (app != null && (app.AnyApparelLocked || (pawn.IsColonist && pawn.IsHashIntervalTick(60000, delta)))) return false;

        bool isDrafted = pawn.Drafted;
        if (hasReverifiableConds &&
            (isDrafted ||
             curJob.def == JobDefOf.FleeAndCower ||
             (pawn.equipment?.Primary == null && pawn.IsFighting())))
        {
            return false;
        }
        bool clearInteractionsWant = false;
        if (pawn.interactions != null)
        {
            if (!pawn.RaceProps.Humanlike ||
                pawn.Faction == null ||
                pawn.Downed ||
                !pawn.Awake() ||
                (ms.duty != null && ms.duty.SocialModeMax == RandomSocialMode.Off))
            {
                clearInteractionsWant = true;
            }
            else if (isDrafted)
            {
                clearInteractionsWant = true;
                if (is60 && ticksGame > FieldAccess.InteractionsLastTime(pawn.interactions) + 320)
                {
                    return false;
                }
            }
            else
            {
                bool wantsRand = FieldAccess.InteractionsWantsRandom(pawn.interactions);
                if (wantsRand)
                {
                    if (_extCanInitiateRandomInteraction ||
                        pawn.IsHashIntervalTick(91, delta) ||
                        driver.GetType().Assembly != typeof(JobDriver).Assembly)
                    {
                        return false;
                    }
                    RandomSocialMode mode = driver.DesiredSocialMode();
                    if (ms.duty != null && ms.duty.SocialModeMax < mode) mode = ms.duty.SocialModeMax;
                    if (mode <= RandomSocialMode.Quiet)
                    {
                        if (hasReverifiableConds) return false;
                        if (mode == RandomSocialMode.Quiet && is60 && ticksGame > FieldAccess.InteractionsLastTime(pawn.interactions) + 320)
                        {
                            return false;
                        }
                        clearInteractionsWant = true;
                    }
                    else
                    {
                        List<Hediff> intHds = pawn.health?.hediffSet?.hediffs;
                        int intHdCount = intHds?.Count ?? 0;
                        if ((mapData.FireCount > 0 && pawn.IsBurning()) ||
                            (pawn.IsMutant && pawn.mutant.Def.incapableOfSocialInteractions) ||
                            !pawn.ageTracker.CurLifeStage.canInitiateSocialInteraction ||
                            (ModsConfig.AnomalyActive && intHdCount > 0 && pawn.Inhumanized()))
                        {
                            clearInteractionsWant = true;
                        }
                        else if (!FastStatCache.CanReadPawnCapacityOnWorker(pawn, PawnCapacityDefOf.Talking))
                        {
                            return false;
                        }
                        else if (!pawn.health.capacities.CapableOf(PawnCapacityDefOf.Talking))
                        {
                            clearInteractionsWant = true;
                        }
                        else if (pawn.GetLord() != null)
                        {
                            return false;
                        }
                        else if (intHdCount > 0)
                        {
                            for (int hi = 0; hi < intHdCount; hi++)
                            {
                                if (intHds[hi].def.blocksSocialInteraction)
                                {
                                    clearInteractionsWant = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                else if (is60 && ticksGame > FieldAccess.InteractionsLastTime(pawn.interactions) + 320)
                {
                    return false;
                }
            }
        }

        // 3. Health preflight (runs ONLY after cheap O(1) checks above passed!)
        Pawn_HealthTracker health = pawn.health;
        List<Hediff> hediffs = null;
        bool doHealthAge = false;
        bool doHealthCounter = false;
        if (health != null)
        {
            hediffs = health.hediffSet.hediffs;
            int hCount = hediffs.Count;
            if ((hCount > 0 && pawn.IsHashIntervalTick(600, delta)) ||
                pawn.Crawling ||
                health.immunity.ImmunityListForReading.Count > 0)
            {
                return false;
            }
            if (hCount > 0)
            {
                if (health.GetType() != typeof(Pawn_HealthTracker)) return false;
                if ((health.CanBleed && health.hediffSet.BleedRateTotal > 0f) ||
                    (pawn.IsHashIntervalTick(15, delta) && health.hediffSet.HasRegeneration))
                {
                    return false;
                }
                int slotIdx = SlotOf(pawn.thingIDNumber);
                int ver = FastStatCache.GetThingVersion(pawn);
                if (!TryReadCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, hCount, ticksGame, out bool needsPerTick, out _, out bool needsInterval, out bool cachedIntCounter) ||
                    needsPerTick || needsInterval)
                {
                    return false;
                }
                if (cachedIntCounter && !AreIntervalCountersSafeForDelta(hediffs, delta))
                {
                    return false;
                }
                doHealthAge = true;
                doHealthCounter = cachedIntCounter;
            }
            if (is60 && !CanSkipHealth60TickOnWorker(pawn, health, hediffs, map, ticksGame))
            {
                return false;
            }
        }

        // 5. Caller, Skills, Drafter, Relations, Psychic, Guest, Ideo, Genes, Royalty, Style, Surroundings, Learning, Env, Anomaly, Age, Records, Guilt
        Pawn_CallTracker caller = pawn.caller;
        if (caller != null && FieldAccess.CallTrackerTicksToNext(caller) <= delta) return false;

        bool doSkills = pawn.skills != null && pawn.IsHashIntervalTick(200, delta);
        if (doSkills)
        {
            if (pawn.skills.GetType() != typeof(Pawn_SkillTracker)) return false;
            // CRITICAL-1: Preflight-reject worker execution if any level>=10 SkillRecord disable cache is uninitialized
            // (SkillsTickIntervalInline only calls sr.TotallyDisabled on levelInt >= 10, and cached flags never invoke GetDisabledWorkTypes).
            List<SkillRecord> skillsCheck = pawn.skills.skills;
            for (int si = 0; si < skillsCheck.Count; si++)
            {
                SkillRecord srCheck = skillsCheck[si];
                if (srCheck.levelInt >= 10 &&
                    (FieldAccess.SkillRecordCachedTotallyDisabled(srCheck) == BoolUnknown.Unknown ||
                     FieldAccess.SkillRecordCachedPermanentlyDisabled(srCheck) == BoolUnknown.Unknown))
                {
                    return false;
                }
            }
        }

        AutoUndrafter touchUndrafter = null;
        if (pawn.drafter != null && isDrafted)
        {
            if (pawn.Faction != Faction.OfPlayer) return false;
            if (!GenTicks.IsTickIntervalDelta(100, delta))
            {
                AutoUndrafter au = FieldAccess.DraftAutoUndrafter(pawn.drafter);
                if (au == null) return false;
                if (curJob.def != JobDefOf.Wait_Combat || mapData.HasActiveThreatToPlayer)
                {
                    touchUndrafter = au;
                }
                else if (!pawn.IsColonyMech && ticksGame - FieldAccess.AutoUndrafterLastNonWaitingTick(au) >= 10000)
                {
                    return false;
                }
            }
        }

        if (pawn.relations != null &&
            ((!pawn.RaceProps.Animal && pawn.IsHashIntervalTick(1017, delta)) ||
             (pawn.IsAnimal && pawn.IsHashIntervalTick(2500, delta))))
        {
            return false;
        }
        if (ModsConfig.RoyaltyActive && pawn.psychicEntropy != null &&
            (FieldAccess.PsychicCurrentEntropy(pawn.psychicEntropy) > float.Epsilon || is150))
        {
            return false;
        }
        if (pawn.guest != null && pawn.RaceProps.Humanlike && pawn.IsHashIntervalTick(2500, delta)) return false;

        Pawn_IdeoTracker ideo = pawn.ideo;
        if (ideo != null)
        {
            Ideo curIdeo = ideo.Ideo;
            if (curIdeo != null)
            {
                if (curIdeo.currentCacheId != FieldAccess.IdeoLastCacheId(ideo) || pawn.DevelopmentalStage.Baby()) return false;
                if ((FieldAccess.IdeoCertaintyInt(ideo) < 1f || _certaintyCurveHasNegative) && !Find.IdeoManager.classicMode && ModsConfig.BiotechActive && FieldAccess.IdeoAgeCertaintyCurve(null) == null)
                {
                    return false;
                }
            }
        }

        if (pawn.genes != null && ModLister.BiotechInstalled)
        {
            List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(pawn.genes);
            List<Gene> endo = FieldAccess.GeneTrackerEndogenes(pawn.genes);
            if (xeno.Count > 0 || endo.Count > 0)
            {
                GetUpdatedGeneFlags(pawn, ticksGame, xeno, endo, out _, out bool hasIntervalGene);
                if (hasIntervalGene) return false;
            }
        }

        if (pawn.royalty != null && ModsConfig.RoyaltyActive)
        {
            Pawn_RoyaltyTracker rt = pawn.royalty;
            if (FieldAccess.RoyaltyTitles(rt).Count > 0 ||
                FieldAccess.RoyaltyHeirs(rt).Count > 0 ||
                FieldAccess.RoyaltyPermits(rt).Count > 0 ||
                pawn.IsHashIntervalTick(37500, delta))
            {
                return false;
            }
        }
        if (pawn.style != null && ModsConfig.IdeologyActive && !FieldAccess.StyleLookChangeDesired(pawn.style) && pawn.IsHashIntervalTick(2500, delta)) return false;
        if (pawn.styleObserver != null && ModsConfig.IdeologyActive && pawn.Ideo != null && pawn.IsHashIntervalTick(900, delta)) return false;
        if (pawn.surroundings != null && ModsConfig.IdeologyActive && pawn.Ideo != null)
        {
            bool is2500 = pawn.IsHashIntervalTick(2500, delta);
            if ((is60 || is2500) && pawn.Awake())
            {
                HashSet<ThoughtDef> ideoThoughts = pawn.Ideo.cachedPossibleSituationalThoughts;
                if (is2500 && ideoThoughts.Contains(ThoughtDefOf.TreesDesired)) return false;
                if (is60 && (pawn.surroundings.skullspikeSightings.Count > 0 || mapData.HasSkullspikes) &&
                    (ideoThoughts.Contains(ThoughtDefOf.Skullspike_Desired) || ideoThoughts.Contains(ThoughtDefOf.Skullspike_Disapproved)))
                {
                    return false;
                }
            }
        }
        if (ModsConfig.BiotechActive)
        {
            if (pawn.learning != null && !pawn.DevelopmentalStage.Adult()) return false;
            if (mapData.HasAnyPollution && is60) return false;
        }
        if (mapData.HasActiveGas && pawn.IsHashIntervalTick(50, delta)) return false;
        if (pawn.IsHashIntervalTick(3451, delta)) return false;
        if (ModsConfig.OdysseyActive && mapData.HasVacuum && is60) return false;
        if (ModsConfig.AnomalyActive && (pawn.IsMutant || pawn.IsCreepJoiner)) return false;

        // Age preflight (compute new bioTicks & progress before mutating anything!)
        Pawn_AgeTracker age = pawn.ageTracker;
        long newBioTicks = 0L;
        float newAgeProg = 0f;
        bool doAgeUpdate = false;
        if (age != null)
        {
            if (age.GetType() != typeof(Pawn_AgeTracker) ||
                FieldAccess.AgeLifeStageChange(age) ||
                age.lockedLifeStageIndex >= 0 ||
                ticksGame >= FieldAccess.AgeNextGrowthCheckTick(age) ||
                pawn.IsHashIntervalTick(60000, delta) ||
                (FieldAccess.AgeInitReversalDemand(age) && pawn.IsHashIntervalTick(2500, delta)) ||
                (pawn.IsFreeColonist && !pawn.DevelopmentalStage.Adult() && pawn.IsHashIntervalTick(1000, delta)))
            {
                return false;
            }
            long bioTicks = FieldAccess.AgeBioTicksInt(age);
            int oldYears = (int)(bioTicks / 3600000L);
            float bioPerTick = 1f;
            if (pawn.RaceProps.Humanlike && !(ModsConfig.BiotechActive && pawn.ParentHolder is Building_GrowthVat))
            {
                float yearsFloat = bioTicks / 3600000f;
                Difficulty diff = Find.Storyteller.difficulty;
                if (yearsFloat <= 11f) bioPerTick *= diff.childAgingRate;
                else if (yearsFloat >= 20f) bioPerTick *= diff.adultAgingRate;
                else bioPerTick *= Mathf.Lerp(diff.childAgingRate, diff.adultAgingRate, Mathf.InverseLerp(11f, 20f, yearsFloat));
                if (pawn.genes != null)
                {
                    // CRITICAL-1: Preflight-reject worker execution if BiologicalAgeTickFactor / cachedGenes lazy cache is uninitialized!
                    if (ModLister.BiotechInstalled)
                    {
                        bool? aff = FieldAccess.GeneTrackerCachedGenesAffectAge(pawn.genes);
                        if (!aff.HasValue || FieldAccess.GeneTrackerCachedGenes(pawn.genes) == null)
                        {
                            return false;
                        }
                    }
                    bioPerTick *= pawn.genes.BiologicalAgeTickFactor;
                }
            }
            float prog = FieldAccess.AgeProgressToNextBioTick(age) + bioPerTick * delta;
            int addBio = Mathf.FloorToInt(prog);
            if (addBio > 0)
            {
                if ((int)((bioTicks + addBio) / 3600000L) > oldYears)
                {
                    return false; // Birthday tick -> run full AgeTickInterval on Main Thread
                }
                prog -= addBio;
                bioTicks += addBio;
            }
            newBioTicks = bioTicks;
            newAgeProg = prog;
            doAgeUpdate = true;
        }

        bool doRecords = pawn.records != null && pawn.IsHashIntervalTick(80, delta);
        if (doRecords &&
            (hasReverifiableConds ||
             pawn.records.GetType() != typeof(Pawn_RecordsTracker) ||
             pawn.carryTracker == null ||
             mapData.HasAnyExtraFactionQuestParts ||
             pawn.GetPosture().InBed() ||
             !EnsureTimeRecordDefsWorkerSafe()))
        {
            return false;
        }

        Pawn_GuiltTracker guilt = pawn.guilt;
        if (guilt != null && (FieldAccess.GuiltTicksLeft(guilt) > 0 || guilt.awaitingExecution)) return false;

        // --- All preflight checks passed! Commit pure pawn-local mutations atomically ---
        if (fastToilIntervalKind == 2)
        {
            driver.collideWithPawns = false;
        }
        if (clearRecentJobs)
        {
            recentJobs.Clear();
            FieldAccess.JobsGivenRecentTicksTextual(jobs).Clear();
        }
        prevLastTickFinalized = FieldAccess.JobTrackerLastTickFinalized(jobs);
        FieldAccess.JobTrackerLastTickFinalized(jobs) = ticksGame;

        if (doHealthAge)
        {
            if (doHealthCounter)
            {
                TickIntervalCountersInline(hediffs, delta);
            }
            else
            {
                for (int i = 0; i < hediffs.Count; i++)
                {
                    hediffs[i].ageTicks += delta;
                }
            }
        }
        if (doInfectionAge)
        {
            Dictionary<InfectionPathwayDef, InfectionPathway> pathways = FieldAccess.InfectionTrackerPathways(pawn.infectionVectors);
            foreach (KeyValuePair<InfectionPathwayDef, InfectionPathway> kv in pathways)
            {
                kv.Value?.TickInterval(delta);
            }
        }

        if (!pawn.GetPosture().Laying())
        {
            ms.applyBedThoughtsTick = 0;
        }
        if (clearCloseHostiles)
        {
            ms.anyCloseHostilesRecently = false;
        }
        if (ms.droppedWeapon != null && !ms.droppedWeapon.Spawned)
        {
            ms.droppedWeapon = null;
        }
        int dayTick = mapData.CachedDayTick;
        if (dayTick < ms.lastDayInteractionTick)
        {
            ms.interactionsToday = 0;
        }
        ms.lastDayInteractionTick = dayTick;
        if (pawn.equipment?.Primary != null || (pawn.IsFighting() && curJob.def != JobDefOf.Wait_Combat))
        {
            ms.lastCombatantTick = ticksGame;
        }

        if (clearInteractionsWant)
        {
            FieldAccess.InteractionsWantsRandom(pawn.interactions) = false;
            clearedInteractionsWant = true;
        }
        if (caller != null)
        {
            FieldAccess.CallTrackerTicksToNext(caller) -= delta;
        }
        if (doSkills)
        {
            SkillsTickIntervalInline(pawn.skills, pawn, ticksGame, mapData);
        }
        if (touchUndrafter != null)
        {
            FieldAccess.AutoUndrafterLastNonWaitingTick(touchUndrafter) = ticksGame;
        }
        if (ModsConfig.RoyaltyActive && pawn.psychicEntropy != null)
        {
            FieldAccess.PsychicTicksSinceMote(pawn.psychicEntropy) = 0;
        }
        if (ideo != null)
        {
            IdeoTrackerTickIntervalInline(ideo, pawn, delta);
        }
        if (doAgeUpdate)
        {
            FieldAccess.AgeProgressToNextBioTick(age) = newAgeProg;
            FieldAccess.AgeBioTicksInt(age) = newBioTicks;
        }
        if (doRecords)
        {
            RecordsTickIntervalWorkerSafe(pawn.records, pawn, map, curJob);
        }

        FieldAccess.ThingTickDelta(pawn) = 0;
        return true;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TickInterval")]
    private static extern void CallVanillaPawnTickInterval(Pawn instance, int delta);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFastRandomInteractionInitiatorOff(Pawn pawn, MapSpatialCache.MapData mapData, bool mapPrepared)
    {
        if ((!mapPrepared || mapData.FireCount > 0) && pawn.IsBurning()) return true;
        if (pawn.IsMutant && pawn.mutant.Def.incapableOfSocialInteractions) return true;
        if (!pawn.ageTracker.CurLifeStage.canInitiateSocialInteraction) return true;
        List<Hediff> hds = pawn.health.hediffSet.hediffs;
        int hdCount = hds.Count;
        if (ModsConfig.AnomalyActive && hdCount > 0 && pawn.Inhumanized()) return true;
        if (!pawn.health.capacities.CapableOf(PawnCapacityDefOf.Talking)) return true;
        bool hasNonEmptyBlockSources =
            pawn.MentalStateDef != null ||
            hdCount > 0 ||
            (pawn.genes != null && (FieldAccess.GeneTrackerXenogenes(pawn.genes).Count > 0 || FieldAccess.GeneTrackerEndogenes(pawn.genes).Count > 0)) ||
            pawn.GetLord() != null;
        return hasNonEmptyBlockSources && pawn.IsInteractionBlocked(null, isInitiator: true, isRandom: true);
    }

    internal static void ExecuteFusedPawnTickInterval(Pawn pawn, int delta, int ticksGame)
    {
        if (ModCompatibility.MultiFloorSingleMapActive)
        {
            CallVanillaPawnTickInterval(pawn, delta);
            return;
        }
        bool spawned = pawn.Spawned;
        if (DebugSettings.noAnimals && spawned && pawn.IsAnimal)
        {
            pawn.Destroy();
            return;
        }

        FastThingCompPatches.TickCompsIntervalInline(pawn, delta);

        Map curMap = spawned ? pawn.Map : null;
        MapSpatialCache.MapData curMapData = curMap != null ? MapSpatialCache.GetOrCreate(curMap) : null;

        bool suspended = (!spawned || ParallelPreTickEngine.HasExternalPawnSuspendedPatch) && pawn.Suspended;
        if (!suspended)
        {
            if (spawned || !pawn.IsWorldPawn())
            {
                if (_extJobInterval)
                {
                    pawn.jobs?.JobTrackerTickInterval(delta);
                }
                else
                {
                    JobTrackerTickIntervalInline(pawn.jobs, pawn, delta, ticksGame, curMapData);
                }
                if (pawn.Destroyed) return;
                spawned = pawn.Spawned;
            }

            if (!pawn.Dead)
            {
                if (_extHealthInterval)
                {
                    pawn.health?.HealthTickInterval(delta);
                    if (pawn.Destroyed) return;
                    spawned = pawn.Spawned;
                }
                else if (pawn.IsHashIntervalTick(60, delta) || pawn.health.hediffSet.hediffs.Count > 0 || pawn.Crawling || pawn.health.immunity.ImmunityListForReading.Count > 0)
                {
                    HealthTickIntervalInline(pawn.health, pawn, delta, ticksGame);
                    if (pawn.Destroyed) return;
                    spawned = pawn.Spawned;
                }
            }

            if (!pawn.Dead)
            {
                if (_extMindStateInterval)
                {
                    pawn.mindState?.MindStateTickInterval(delta);
                }
                else
                {
                    Map m = spawned ? pawn.Map : null;
                    if (m != curMap)
                    {
                        curMap = m;
                        curMapData = curMap != null ? MapSpatialCache.GetOrCreate(curMap) : null;
                    }
                    MindStateTickIntervalInline(pawn.mindState, pawn, delta, ticksGame, curMapData);
                }
                if (pawn.carryTracker != null && (_extCarryHandsInterval || pawn.carryTracker.CarriedThing is Pawn))
                {
                    pawn.carryTracker.CarryHandsTickInterval(delta);
                }
                if (!pawn.InCryptosleep && pawn.RaceProps.Humanlike && pawn.infectionVectors != null && (_extInfectionInterval || pawn.infectionVectors.PathwaysCount > 0))
                {
                    pawn.infectionVectors.InfectionTickInterval(delta);
                }
                if (pawn.showNamePromptOnTick != -1 && pawn.showNamePromptOnTick == ticksGame)
                {
                    Find.WindowStack.Add(pawn.NamePawnDialog());
                }
            }
        }

        if (!spawned)
        {
            Thing firstParentThing = ThingOwnerUtility.GetFirstParentThing(pawn);
            if (firstParentThing != null)
            {
                PawnUtility.GainComfortFromThingIfPossible(pawn, firstParentThing, delta);
            }
        }

        if (!pawn.Dead && pawn.needs != null)
        {
            if (_extNeedsInterval)
            {
                pawn.needs.NeedsTrackerTickInterval(delta);
            }
            else if (pawn.IsHashIntervalTick(150, delta))
            {
                NeedsTrackerTickIntervalInline(pawn.needs, pawn, delta, ticksGame);
            }
            if (pawn.Destroyed) return;
            spawned = pawn.Spawned;
            suspended = (!spawned || ParallelPreTickEngine.HasExternalPawnSuspendedPatch) && pawn.Suspended;
        }

        if (!suspended && !pawn.Dead)
        {
            Pawn_ApparelTracker app = pawn.apparel;
            if (app != null && (_extApparelInterval || app.AnyApparelLocked || (spawned && !pawn.Dead && pawn.IsColonist && pawn.IsHashIntervalTick(60000, delta))))
            {
                app.ApparelTrackerTickInterval(delta);
            }

            spawned = pawn.Spawned;
            Map postAppMap = spawned ? pawn.Map : null;
            if (postAppMap != curMap)
            {
                curMap = postAppMap;
                curMapData = curMap != null ? MapSpatialCache.GetOrCreate(curMap) : null;
            }

            if (pawn.interactions != null && spawned)
            {
                if (_extInteractionsInterval)
                {
                    pawn.interactions.InteractionsTrackerTickInterval(delta);
                }
                else if (!pawn.RaceProps.Humanlike ||
                         pawn.Faction == null ||
                         pawn.Downed ||
                         !pawn.Awake() ||
                         pawn.InAggroMentalState ||
                         (pawn.mindState?.duty != null && pawn.mindState.duty.SocialModeMax == RandomSocialMode.Off))
                {
                    FieldAccess.InteractionsWantsRandom(pawn.interactions) = false;
                }
                else if (pawn.Drafted)
                {
                    // Drafted caps CurrentSocialMode at Quiet -> always clears wantsRandomInteract, only ticks on 60-tick interval after cooldown
                    FieldAccess.InteractionsWantsRandom(pawn.interactions) = false;
                    if (ticksGame > FieldAccess.InteractionsLastTime(pawn.interactions) + 320 && pawn.IsHashIntervalTick(60, delta))
                    {
                        pawn.interactions.InteractionsTrackerTickInterval(delta);
                    }
                }
                else
                {
                    bool wantsRand = FieldAccess.InteractionsWantsRandom(pawn.interactions);
                    if (wantsRand)
                    {
                        if (_extCanInitiateRandomInteraction || pawn.IsHashIntervalTick(91, delta))
                        {
                            pawn.interactions.InteractionsTrackerTickInterval(delta);
                        }
                        else
                        {
                            RandomSocialMode mode = pawn.jobs?.curDriver != null ? pawn.jobs.curDriver.DesiredSocialMode() : RandomSocialMode.Normal;
                            PawnDuty duty = pawn.mindState?.duty;
                            if (duty != null && duty.SocialModeMax < mode) mode = duty.SocialModeMax;
                            if (pawn.InMentalState)
                            {
                                RandomSocialMode msMax = pawn.MentalState.SocialModeMax();
                                if (msMax < mode) mode = msMax;
                            }
                            if (mode <= RandomSocialMode.Quiet)
                            {
                                FieldAccess.InteractionsWantsRandom(pawn.interactions) = false;
                                if (mode == RandomSocialMode.Quiet &&
                                    ticksGame > FieldAccess.InteractionsLastTime(pawn.interactions) + 320 &&
                                    pawn.IsHashIntervalTick(60, delta))
                                {
                                    pawn.interactions.InteractionsTrackerTickInterval(delta);
                                }
                            }
                            else if (IsFastRandomInteractionInitiatorOff(pawn, curMapData, curMapData != null && curMapData.PreparedTick == ticksGame))
                            {
                                FieldAccess.InteractionsWantsRandom(pawn.interactions) = false;
                            }
                        }
                    }
                    else if (ticksGame > FieldAccess.InteractionsLastTime(pawn.interactions) + 320 && pawn.IsHashIntervalTick(60, delta))
                    {
                        pawn.interactions.InteractionsTrackerTickInterval(delta);
                    }
                }
            }

            Pawn_CallTracker caller = pawn.caller;
            if (caller != null)
            {
                if (_extCallInterval)
                {
                    caller.CallTrackerTickInterval(delta);
                }
                else
                {
                    ref int ticksToNextCall = ref FieldAccess.CallTrackerTicksToNext(caller);
                    if (ticksToNextCall > delta)
                    {
                        ticksToNextCall -= delta;
                    }
                    else
                    {
                        caller.CallTrackerTickInterval(delta);
                    }
                }
            }

            if (pawn.skills != null && (_extSkillsInterval || pawn.IsHashIntervalTick(200, delta)))
            {
                if (_extSkillsInterval)
                {
                    pawn.skills.SkillsTickInterval(delta);
                }
                else
                {
                    SkillsTickIntervalInline(pawn.skills, pawn, ticksGame, spawned ? curMapData : null);
                }
            }

            if (pawn.drafter != null && (_extDraftInterval || pawn.Drafted))
            {
                if (_extDraftInterval || pawn.Faction != Faction.OfPlayer || !spawned)
                {
                    pawn.drafter.DraftControllerTickInterval(delta);
                }
                else
                {
                    if (curMapData != null && curMapData.PreparedTick == ticksGame)
                    {
                        AutoUndraftTickIntervalInline(pawn.drafter, pawn, delta, ticksGame, curMapData);
                    }
                    else
                    {
                        pawn.drafter.DraftControllerTickInterval(delta);
                    }
                }
            }
            if (pawn.relations != null && !pawn.Dead &&
                (_extRelationsInterval ||
                 (!pawn.RaceProps.Animal && pawn.IsHashIntervalTick(1017, delta)) ||
                 (pawn.IsAnimal && pawn.IsHashIntervalTick(2500, delta))))
            {
                pawn.relations.RelationsTrackerTickInterval(delta);
            }

            if (ModsConfig.RoyaltyActive && pawn.psychicEntropy != null)
            {
                Pawn_PsychicEntropyTracker pe = pawn.psychicEntropy;
                if (_extPsychicInterval || FieldAccess.PsychicCurrentEntropy(pe) > float.Epsilon || pawn.IsHashIntervalTick(150, delta))
                {
                    pe.PsychicEntropyTrackerTickInterval(delta);
                }
                else
                {
                    FieldAccess.PsychicTicksSinceMote(pe) = 0;
                }
            }
            if (pawn.guest != null && pawn.RaceProps.Humanlike && (_extGuestInterval || pawn.IsHashIntervalTick(2500, delta)))
            {
                pawn.guest.GuestTrackerTickInterval(delta);
            }
            if (pawn.ideo != null)
            {
                if (_extIdeoInterval)
                {
                    pawn.ideo.IdeoTrackerTickInterval(delta);
                }
                else
                {
                    IdeoTrackerTickIntervalInline(pawn.ideo, pawn, delta);
                }
            }
            if (pawn.genes != null)
            {
                if (_extGeneInterval)
                {
                    pawn.genes.GeneTrackerTickInterval(delta);
                }
                else
                {
                    GeneTrackerTickIntervalInline(pawn.genes, pawn, delta, ticksGame);
                }
            }
            if (pawn.royalty != null && ModsConfig.RoyaltyActive)
            {
                Pawn_RoyaltyTracker rt = pawn.royalty;
                if (_extRoyaltyInterval ||
                    FieldAccess.RoyaltyTitles(rt).Count > 0 ||
                    FieldAccess.RoyaltyHeirs(rt).Count > 0 ||
                    FieldAccess.RoyaltyPermits(rt).Count > 0 ||
                    pawn.IsHashIntervalTick(37500, delta))
                {
                    rt.RoyaltyTrackerTickInterval(delta);
                }
            }
            if (pawn.style != null && ModsConfig.IdeologyActive && (_extStyleInterval || (!FieldAccess.StyleLookChangeDesired(pawn.style) && pawn.IsHashIntervalTick(2500, delta))))
            {
                pawn.style.StyleTrackerTickInterval(delta);
            }

            spawned = pawn.Spawned;
            Map tailMap = spawned ? pawn.Map : null;
            if (tailMap != curMap)
            {
                curMap = tailMap;
                curMapData = curMap != null ? MapSpatialCache.GetOrCreate(curMap) : null;
            }
            MapSpatialCache.MapData mapData = curMapData;
            bool mapPrepared = mapData != null && mapData.PreparedTick == ticksGame;

            if (pawn.styleObserver != null && ModsConfig.IdeologyActive)
            {
                if (_extStyleObserverInterval)
                {
                    pawn.styleObserver.StyleObserverTickInterval(delta);
                }
                else if (pawn.Ideo != null && spawned && pawn.IsHashIntervalTick(900, delta))
                {
                    if (!ModCompatibility.MultiFloorSingleMapActive &&
                        !MapSpatialCache.HasExternalStyleDominancePatch &&
                        mapPrepared &&
                        mapData.StyleIndexBuilt &&
                        !mapData.StyleIndexDirty &&
                        mapData.StyledCellCount == 0 &&
                        pawn.styleObserver.StyleDominanceThoughtIndex == -1)
                    {
                        // Zero styled cells on map and thought index is already -1 -> provable O(1) no-op
                    }
                    else
                    {
                        pawn.styleObserver.StyleObserverTickInterval(delta);
                    }
                }
            }
            if (pawn.surroundings != null && ModsConfig.IdeologyActive)
            {
                if (_extSurroundingsInterval)
                {
                    pawn.surroundings.SurroundingsTrackerTickInterval(delta);
                }
                else if (pawn.Ideo != null)
                {
                    bool is60 = pawn.IsHashIntervalTick(60, delta);
                    bool is2500 = pawn.IsHashIntervalTick(2500, delta);
                    if ((is60 || is2500) && pawn.Awake())
                    {
                        HashSet<ThoughtDef> ideoThoughts = pawn.Ideo.cachedPossibleSituationalThoughts;
                        bool needTrees = is2500 && ideoThoughts.Contains(ThoughtDefOf.TreesDesired);
                        bool needSkull = is60 && spawned &&
                                         (pawn.surroundings.skullspikeSightings.Count > 0 || !mapPrepared || mapData.HasSkullspikes) &&
                                         (ideoThoughts.Contains(ThoughtDefOf.Skullspike_Desired) || ideoThoughts.Contains(ThoughtDefOf.Skullspike_Disapproved));
                        if (needTrees || needSkull)
                        {
                            pawn.surroundings.SurroundingsTrackerTickInterval(delta);
                        }
                    }
                }
            }

            if (ModsConfig.BiotechActive)
            {
                if (pawn.learning != null && (_extLearningInterval || !pawn.DevelopmentalStage.Adult()))
                {
                    pawn.learning.LearningTickInterval(delta);
                }
                if (curMap != null && (!mapPrepared || mapData.HasAnyPollution) && pawn.IsHashIntervalTick(60, delta))
                {
                    PollutionUtility.PawnPollutionTickInterval(pawn, delta);
                }
            }
            if (curMap != null && (!mapPrepared || mapData.HasActiveGas) && pawn.IsHashIntervalTick(50, delta))
            {
                GasUtility.PawnGasEffectsTickInterval(pawn, delta);
            }
            if (curMap != null && pawn.IsHashIntervalTick(3451, delta))
            {
                ToxicUtility.PawnToxicTickInterval(pawn, delta);
            }
            if (ModsConfig.OdysseyActive && curMap != null && (!mapPrepared || mapData.HasVacuum) && pawn.IsHashIntervalTick(60, delta))
            {
                VacuumUtility.PawnVacuumTickInterval(pawn, delta);
            }
            if (ModsConfig.AnomalyActive && pawn.Spawned)
            {
                if (pawn.IsMutant) pawn.mutant?.MutantTrackerTickInterval(delta);
                if (pawn.IsCreepJoiner) pawn.creepjoiner?.TickInterval(delta);
            }
            if (!pawn.IsMutant || !pawn.mutant.Def.disableAging)
            {
                if (_extAgeInterval)
                {
                    pawn.ageTracker?.AgeTickInterval(delta);
                }
                else
                {
                    AgeTickIntervalInline(pawn.ageTracker, pawn, delta, ticksGame);
                }
            }
            if (!pawn.Dead)
            {
                if (_extRecordsInterval)
                {
                    pawn.records?.RecordsTickInterval(delta);
                }
                else if (pawn.IsHashIntervalTick(80, delta))
                {
                    RecordsTickIntervalInline(pawn.records, pawn, mapPrepared ? mapData : null);
                }
            }
        }
        Pawn_GuiltTracker guilt = pawn.guilt;
        if (guilt != null && (_extGuiltInterval || FieldAccess.GuiltTicksLeft(guilt) > 0 || guilt.awaitingExecution || pawn.InAggroMentalState))
        {
            guilt.GuiltTrackerTickInterval(delta);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void IdeoTrackerTickIntervalInline(Pawn_IdeoTracker tracker, Pawn pawn, int delta)
    {
        Ideo curIdeo = tracker.Ideo;
        if (curIdeo == null)
        {
            if (pawn.DevelopmentalStage.Baby())
            {
                FieldAccess.IdeoCertaintyInt(tracker) = 0f;
            }
            return;
        }
        if (curIdeo.currentCacheId != FieldAccess.IdeoLastCacheId(tracker) || pawn.DevelopmentalStage.Baby())
        {
            tracker.IdeoTrackerTickInterval(delta);
            return;
        }
        ref float cert = ref FieldAccess.IdeoCertaintyInt(tracker);
        if ((cert < 1f || _certaintyCurveHasNegative) && !pawn.Destroyed && !pawn.InMentalState && !Find.IdeoManager.classicMode)
        {
            bool deathresting = ModsConfig.BiotechActive && pawn.health.hediffSet.hediffs.Count > 0 && pawn.Deathresting;
            if (!deathresting)
            {
                Need_Mood mood = pawn.needs?.mood;
                if (mood != null)
                {
                    float perDay = ConversionTuning.CertaintyPerDayByMoodCurve.Evaluate(mood.CurLevelPercentage);
                    float offset = perDay / 60000f;
                    float factor = 1f;
                    if (ModsConfig.BiotechActive)
                    {
                        SimpleCurve curve = FieldAccess.IdeoAgeCertaintyCurve(null);
                        if (curve == null)
                        {
                            tracker.IdeoTrackerTickInterval(delta);
                            return;
                        }
                        int lastIdx = curve.PointsCount - 1;
                        float ageYears = pawn.ageTracker.AgeBiologicalYearsFloat;
                        factor = (ageYears >= curve[lastIdx].x) ? curve[lastIdx].y : curve.Evaluate(ageYears);
                    }
                    float adjusted = (offset > 0f) ? (offset / factor) : (offset * factor);
                    cert = Mathf.Clamp01(cert + adjusted * (float)delta);
                }
            }
        }
    }

    private static void NeedsTrackerTickIntervalInline(Pawn_NeedsTracker tracker, Pawn pawn, int delta, int ticksGame)
    {
        List<Need> needs = tracker.AllNeeds;
        int count = needs.Count;
        if (count == 0) return;

        bool spawned = pawn.Spawned;
        Map map = spawned ? pawn.Map : null;
        Room cachedRoom = null;
        bool hasCachedRoom = false;
        if (map != null && !ModCompatibility.MultiFloorSingleMapActive)
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            cachedRoom = map.regionGrid.GetValidRegionAt_NoRebuild(pawn.Position)?.Room;
            hasCachedRoom = true;
        }

        bool canFastFrozen = !_extNeedIsFrozen;
        for (int i = 0; i < count; i++)
        {
            Need need = needs[i];
            Type nt = need.GetType();
            if (canFastFrozen && nt == typeof(Need_Food) && !_extNeedFoodInterval)
            {
                NeedFoodIntervalInline((Need_Food)need, pawn, ticksGame);
            }
            else if (canFastFrozen && nt == typeof(Need_Rest) && !_extNeedRestInterval)
            {
                NeedRestIntervalInline((Need_Rest)need, pawn, ticksGame);
            }
            else if (canFastFrozen && nt == typeof(Need_Outdoors) && !_extNeedOutdoorsInterval && hasCachedRoom)
            {
                NeedOutdoorsIntervalInline((Need_Outdoors)need, tracker, pawn, map, cachedRoom);
            }
            else if (canFastFrozen && nt == typeof(Need_Mood) && !_extNeedMoodInterval && !_extRecentMemoryInterval && hasCachedRoom)
            {
                NeedMoodIntervalInline((Need_Mood)need, pawn, map, cachedRoom, ticksGame);
            }
            else if (canFastFrozen && !_extNeedInterval &&
                     (nt == typeof(Need_Comfort) || nt == typeof(Need_Beauty) || nt == typeof(Need_RoomSize)) &&
                     FieldAccess.CallNeedIsFrozen(need))
            {
                continue;
            }
            else
            {
                need.NeedInterval();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NeedFoodIntervalInline(Need_Food food, Pawn pawn, int ticksGame)
    {
        bool frozen = FieldAccess.CallNeedIsFrozen(food);
        float maxLevel = food.MaxLevel;
        ref float cur = ref FieldAccess.NeedCurLevelInt(food);
        float pct = maxLevel > 0f ? (cur / maxLevel) : 0f;

        if (!frozen)
        {
            float wantEat = pawn.RaceProps.FoodLevelPercentageWantEat;
            HungerCategory cat = (pct <= 0f) ? HungerCategory.Starving
                : (pct < wantEat * 0.4f) ? HungerCategory.UrgentlyHungry
                : (pct < wantEat * 0.8f) ? HungerCategory.Hungry
                : HungerCategory.Fed;

            float fallPerTick;
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            if (hediffs.Count == 0 &&
                (!ModsConfig.BiotechActive || pawn.genes == null || pawn.genes.GenesListForReading.Count == 0) &&
                (!ModsConfig.AnomalyActive || !pawn.IsOnHoldingPlatform) &&
                !pawn.InBed())
            {
                fallPerTick = Need_Food.BaseHungerRate(pawn.ageTracker.CurLifeStage, pawn.def) *
                              cat.HungerMultiplier() *
                              (pawn.story?.traits?.HungerRateFactor ?? 1f);
            }
            else
            {
                fallPerTick = food.FoodFallPerTickAssumingCategory(cat);
            }

            cur = Mathf.Clamp(cur - fallPerTick * 150f, 0f, maxLevel);
            pct = maxLevel > 0f ? (cur / maxLevel) : 0f;
        }

        bool starving = pct <= 0f;
        if (!starving)
        {
            food.lastNonStarvingTick = ticksGame;
        }
        if (!frozen || (ModsConfig.BiotechActive && pawn.health.hediffSet.hediffs.Count > 0 && pawn.Deathresting))
        {
            if (starving)
            {
                float sev = 0.0011325f * Mathf.Lerp(0.8f, 1.2f, Rand.ValueSeeded(pawn.thingIDNumber ^ 0x26EF7A));
                HealthUtility.AdjustSeverity(pawn, HediffDefOf.Malnutrition, sev);
            }
            else if (pawn.health.hediffSet.hediffs.Count > 0)
            {
                float sev = 0.0011325f * Mathf.Lerp(0.8f, 1.2f, Rand.ValueSeeded(pawn.thingIDNumber ^ 0x26EF7A));
                HealthUtility.AdjustSeverity(pawn, HediffDefOf.Malnutrition, 0f - sev);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NeedRestIntervalInline(Need_Rest rest, Pawn pawn, int ticksGame)
    {
        if (FieldAccess.NeedRestTicksAtZero(rest) > 850 ||
            FieldAccess.NeedCurLevelInt(rest) < 0.02f ||
            pawn.ageTracker.CurLifeStage?.involuntarySleepMTBDaysFromRest != null)
        {
            rest.NeedInterval();
            return;
        }

        if (!FieldAccess.CallNeedIsFrozen(rest))
        {
            ref float cur = ref FieldAccess.NeedCurLevelInt(rest);
            int lastRest = FieldAccess.NeedRestLastRestTick(rest);
            int sinceRest = ticksGame - lastRest;
            bool resting = sinceRest <= 1 || (sinceRest <= 15 && ticksGame <= lastRest + pawn.UpdateRateTicks);
            if (resting)
            {
                float eff = FieldAccess.NeedRestLastRestEff(rest) * pawn.GetStatValue(StatDefOf.RestRateMultiplier);
                if (eff > 0f)
                {
                    cur = Mathf.Clamp(cur + 0.005714286f * eff, 0f, 1f);
                }
            }
            else
            {
                float fallMult = cur < 0.01f ? 0.6f : (cur < 0.14f ? 0.3f : (cur < 0.28f ? 0.7f : 1f));
                float hediffFactor = pawn.health.hediffSet.hediffs.Count == 0 ? 1f : pawn.health.hediffSet.RestFallFactor;
                float fall = 1.5833333E-05f * hediffFactor * fallMult * 150f * pawn.GetStatValue(StatDefOf.RestFallRateFactor);
                cur = Mathf.Clamp(cur - fall, 0f, 1f);
            }
        }

        if (FieldAccess.NeedCurLevelInt(rest) < 0.0001f)
        {
            FieldAccess.NeedRestTicksAtZero(rest) += 150;
        }
        else
        {
            FieldAccess.NeedRestTicksAtZero(rest) = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NeedOutdoorsIntervalInline(Need_Outdoors outdoors, Pawn_NeedsTracker tracker, Pawn pawn, Map map, Room cachedRoom)
    {
        if (pawn.Dead || tracker.indoors != null)
        {
            FieldAccess.NeedCurLevelInt(outdoors) = 1f;
            return;
        }
        if (FieldAccess.CallNeedIsFrozen(outdoors)) return;

        float minFloor = 0.2f;
        float delta;
        bool usesOutdoor = cachedRoom != null ? cachedRoom.UsesOutdoorTemperature : pawn.Position.UsesOutdoorTemperature(map);
        RoofDef roofDef = map.roofGrid.RoofAt(pawn.Position);
        if (usesOutdoor)
        {
            delta = (roofDef == null) ? 8f : ((!roofDef.isThickRoof) ? 1f : (-0.4f));
        }
        else if (roofDef == null)
        {
            delta = 5f;
        }
        else if (!roofDef.isThickRoof)
        {
            delta = -0.32f;
        }
        else
        {
            delta = -0.45f;
            minFloor = 0f;
        }

        if (delta < 0f && pawn.InBed())
        {
            delta *= 0.2f;
        }
        delta *= 0.0025f;

        ref float cur = ref FieldAccess.NeedCurLevelInt(outdoors);
        float prev = cur;
        if (delta < 0f)
        {
            cur = Mathf.Clamp(Mathf.Min(prev, Mathf.Max(prev + delta, minFloor)), 0f, 1f);
        }
        else
        {
            cur = Mathf.Clamp(Mathf.Min(prev + delta, 1f), 0f, 1f);
        }
        FieldAccess.NeedOutdoorsLastDelta(outdoors) = cur - prev;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NeedMoodIntervalInline(Need_Mood mood, Pawn pawn, Map map, Room cachedRoom, int ticksGame)
    {
        if (!FieldAccess.CallNeedIsFrozen(mood))
        {
            float instant = mood.CurInstantLevel;
            ref float cur = ref FieldAccess.NeedCurLevelInt(mood);
            if (instant > cur)
            {
                cur = Mathf.Clamp(Mathf.Min(cur + mood.def.seekerRisePerHour * 0.06f, instant), 0f, 1f);
            }
            if (instant < cur)
            {
                cur = Mathf.Clamp(Mathf.Max(cur - mood.def.seekerFallPerHour * 0.06f, instant), 0f, 1f);
            }
        }

        PawnRecentMemory rm = mood.recentMemory;
        if (pawn.Spawned)
        {
            if (map.glowGrid.PsychGlowAt(pawn.Position) != PsychGlow.Dark)
            {
                FieldAccess.RecentMemLastLightTick(rm) = ticksGame;
            }
            if (cachedRoom != null && cachedRoom.PsychologicallyOutdoors)
            {
                FieldAccess.RecentMemLastOutdoorTick(rm) = ticksGame;
            }
        }

        mood.thoughts.ThoughtInterval();
        mood.observer.ObserverInterval();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AgeTickIntervalInline(Pawn_AgeTracker age, Pawn pawn, int delta, int ticksGame)
    {
        if (age == null) return;
        if (age.GetType() != typeof(Pawn_AgeTracker) ||
            FieldAccess.AgeLifeStageChange(age) ||
            age.lockedLifeStageIndex >= 0 ||
            ticksGame >= FieldAccess.AgeNextGrowthCheckTick(age) ||
            pawn.IsHashIntervalTick(60000, delta) ||
            (FieldAccess.AgeInitReversalDemand(age) && pawn.IsHashIntervalTick(2500, delta)) ||
            (pawn.IsFreeColonist && !pawn.DevelopmentalStage.Adult() && pawn.IsHashIntervalTick(1000, delta)))
        {
            age.AgeTickInterval(delta);
            return;
        }

        ref long bioTicks = ref FieldAccess.AgeBioTicksInt(age);
        int oldYears = (int)(bioTicks / 3600000L);
        float bioPerTick = 1f;
        if (pawn.RaceProps.Humanlike && !(ModsConfig.BiotechActive && pawn.ParentHolder is Building_GrowthVat))
        {
            float yearsFloat = bioTicks / 3600000f;
            Difficulty diff = Find.Storyteller.difficulty;
            if (yearsFloat <= 11f)
            {
                bioPerTick *= diff.childAgingRate;
            }
            else if (yearsFloat >= 20f)
            {
                bioPerTick *= diff.adultAgingRate;
            }
            else
            {
                bioPerTick *= Mathf.Lerp(diff.childAgingRate, diff.adultAgingRate, Mathf.InverseLerp(11f, 20f, yearsFloat));
            }
            if (pawn.genes != null)
            {
                bioPerTick *= pawn.genes.BiologicalAgeTickFactor;
            }
        }

        ref float prog = ref FieldAccess.AgeProgressToNextBioTick(age);
        prog += bioPerTick * delta;
        int addBio = Mathf.FloorToInt(prog);
        if (addBio > 0)
        {
            if ((int)((bioTicks + addBio) / 3600000L) > oldYears)
            {
                prog -= bioPerTick * delta;
                age.AgeTickInterval(delta);
                return;
            }
            prog -= addBio;
            bioTicks += addBio;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadCleanHealthSlot(
        int slotIdx,
        int pawnId,
        int ver,
        int hediffCount,
        int ticksGame,
        out bool needsPerTick,
        out bool hasPureCounter,
        out bool needsInterval,
        out bool hasIntervalCounter)
    {
        ref CleanHealthSlot slot = ref HealthCleanCache[slotIdx];
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int sv = slot.Version;
            int hc = slot.HediffCount;
            int vt = slot.ValidUntilTick;
            bool npt = slot.NeedsPerTick;
            bool hpc = slot.HasPureCounterHediffs;
            bool nih = slot.NeedsIntervalHediff;
            bool hic = slot.HasIntervalCounterHediff;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 &&
                pid == pawnId &&
                sv == ver &&
                hc == hediffCount &&
                FieldAccess.IsTickValid(ticksGame, vt, 15))
            {
                needsPerTick = npt;
                hasPureCounter = hpc;
                needsInterval = nih;
                hasIntervalCounter = hic;
                return true;
            }
        }
        needsPerTick = false;
        hasPureCounter = false;
        needsInterval = false;
        hasIntervalCounter = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteCleanHealthSlot(
        int slotIdx,
        int pawnId,
        int ver,
        int hediffCount,
        int validUntilTick,
        bool needsPerTick,
        bool hasPureCounter,
        bool needsInterval,
        bool hasIntervalCounter)
    {
        ref CleanHealthSlot slot = ref HealthCleanCache[slotIdx];
        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = pawnId;
            slot.Version = ver;
            slot.HediffCount = hediffCount;
            slot.NeedsPerTick = needsPerTick;
            slot.HasPureCounterHediffs = hasPureCounter;
            slot.NeedsIntervalHediff = needsInterval;
            slot.HasIntervalCounterHediff = hasIntervalCounter;
            slot.ValidUntilTick = validUntilTick;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
    }

    private static RaceHediffGiverEntry[] GetRaceHediffGivers(ThingDef raceDef)
    {
        return RaceHediffGiverCache.GetOrAdd(raceDef, static def =>
        {
            List<HediffGiverSetDef> sets = def.race?.hediffGiverSets;
            if (sets == null || sets.Count == 0) return Array.Empty<RaceHediffGiverEntry>();

            List<RaceHediffGiverEntry> list = new(8);
            for (int s = 0; s < sets.Count; s++)
            {
                List<HediffGiver> givers = sets[s].hediffGivers;
                if (givers == null) continue;
                for (int g = 0; g < givers.Count; g++)
                {
                    HediffGiver giver = givers[g];
                    if (giver == null) continue;
                    Type gt = giver.GetType();
                    if (!_extHediffGiverBase)
                    {
                        if (gt == typeof(HediffGiver_Hypothermia) && !_extHediffGiverHypo)
                        {
                            list.Add(new RaceHediffGiverEntry { Giver = giver, Kind = 1 });
                            continue;
                        }
                        if (gt == typeof(HediffGiver_Heat) && !_extHediffGiverHeat)
                        {
                            list.Add(new RaceHediffGiverEntry { Giver = giver, Kind = 2 });
                            continue;
                        }
                        if (gt == typeof(HediffGiver_Bleeding) && !_extHediffGiverBleed)
                        {
                            list.Add(new RaceHediffGiverEntry { Giver = giver, Kind = 3 });
                            continue;
                        }
                        MethodInfo mi = gt.GetMethod(nameof(HediffGiver.OnIntervalPassed), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (mi != null && mi.DeclaringType == typeof(HediffGiver))
                        {
                            // Pure empty base OnIntervalPassed (e.g. HediffGiver_Birthday, HediffGiver_BrainInjury, HediffGiver_Event)
                            continue;
                        }
                    }
                    list.Add(new RaceHediffGiverEntry { Giver = giver, Kind = 4 });
                }
            }
            return list.Count == 0 ? Array.Empty<RaceHediffGiverEntry>() : list.ToArray();
        });
    }

    private static void TriggerTraitRandomDisease(Pawn pawn)
    {
        BiomeDef biome = pawn.Tile.Valid ? Find.WorldGrid[pawn.Tile].PrimaryBiome : DefDatabase<BiomeDef>.GetRandom();
        List<IncidentDef> allIncidents = DefDatabase<IncidentDef>.AllDefsListForReading;
        IncidentDef chosen = null;
        float totalWeight = 0f;
        for (int i = 0; i < allIncidents.Count; i++)
        {
            IncidentDef d = allIncidents[i];
            if (d.category != IncidentCategoryDefOf.DiseaseHuman) continue;
            float w = biome.CommonalityOfDisease(d);
            if (w <= 0f) continue;
            totalWeight += w;
            if (Rand.Value * totalWeight < w)
            {
                chosen = d;
            }
        }
        if (chosen == null) return;
        string blockedInfo;
        List<Pawn> list = ((IncidentWorker_Disease)chosen.Worker).ApplyToPawns(Gen.YieldSingle(pawn), out blockedInfo);
        if (PawnUtility.ShouldSendNotificationAbout(pawn))
        {
            if (list.Contains(pawn))
            {
                Find.LetterStack.ReceiveLetter("LetterLabelTraitDisease".Translate(chosen.diseaseIncident.label), "LetterTraitDisease".Translate(pawn.LabelCap, chosen.diseaseIncident.label, pawn.Named("PAWN")).AdjustedFor(pawn), LetterDefOf.NegativeEvent, pawn);
            }
            else if (!blockedInfo.NullOrEmpty())
            {
                Messages.Message(blockedInfo, pawn, MessageTypeDefOf.NeutralEvent);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AreIntervalCountersSafeForDelta(List<Hediff> hediffs, int delta)
    {
        int count = hediffs.Count;
        for (int i = 0; i < count; i++)
        {
            if (hediffs[i] is HediffWithComps hwc && hwc.comps != null)
            {
                List<HediffComp> comps = hwc.comps;
                for (int j = 0; j < comps.Count; j++)
                {
                    if (comps[j] is HediffComp_Infecter inf)
                    {
                        int t = FieldAccess.InfecterTicksUntil(inf);
                        if (t > 0 && t <= delta) return false;
                    }
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TickIntervalCountersInline(List<Hediff> hediffs, int delta)
    {
        int count = hediffs.Count;
        for (int i = 0; i < count; i++)
        {
            Hediff h = hediffs[i];
            h.ageTicks += delta;
            if (h is HediffWithComps hwc && hwc.comps != null)
            {
                List<HediffComp> comps = hwc.comps;
                for (int j = 0; j < comps.Count; j++)
                {
                    if (comps[j] is HediffComp_Infecter inf)
                    {
                        ref int t = ref FieldAccess.InfecterTicksUntil(inf);
                        if (t > 0) t -= delta;
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HealthTickIntervalInline(Pawn_HealthTracker health, Pawn pawn, int delta, int ticksGame)
    {
        if (health == null || health.Dead) return;

        List<Hediff> hediffs = health.hediffSet.hediffs;
        int count = hediffs.Count;
        bool is60 = pawn.IsHashIntervalTick(60, delta);
        bool is600 = count > 0 && pawn.IsHashIntervalTick(600, delta);

        if (!is600 &&
            !pawn.Crawling &&
            health.GetType() == typeof(Pawn_HealthTracker) &&
            health.immunity.ImmunityListForReading.Count == 0 &&
            (!health.CanBleed || health.hediffSet.BleedRateTotal <= 0f) &&
            !(count > 0 && pawn.IsHashIntervalTick(15, delta) && health.hediffSet.HasRegeneration))
        {
            bool cleanInterval = true;
            bool hasIntervalCounter = false;
            if (count > 0)
            {
                int slotIdx = SlotOf(pawn.thingIDNumber);
                int ver = FastStatCache.GetThingVersion(pawn);
                if (TryReadCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, count, ticksGame, out bool needsPerTick, out _, out bool needsInterval, out bool cachedIntCounter))
                {
                    cleanInterval = !needsPerTick && !needsInterval;
                    hasIntervalCounter = cachedIntCounter;
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        Hediff h = hediffs[i];
                        if (h.ShouldRemove)
                        {
                            cleanInterval = false;
                            break;
                        }
                        byte cls = ClassifyHediffInterval(h);
                        if (cls == 2)
                        {
                            cleanInterval = false;
                            break;
                        }
                        if (cls == 1)
                        {
                            hasIntervalCounter = true;
                        }
                    }
                }
            }

            if (cleanInterval && (!hasIntervalCounter || AreIntervalCountersSafeForDelta(hediffs, delta)))
            {
                if (count > 0)
                {
                    if (hasIntervalCounter)
                    {
                        TickIntervalCountersInline(hediffs, delta);
                    }
                    else
                    {
                        for (int i = 0; i < count; i++)
                        {
                            hediffs[i].ageTicks += delta;
                        }
                    }
                }

                if (!is60)
                {
                    return;
                }

                // Fast 60-tick hediffGiverSets + trait disease pass (single ambient temp & comfy temp range, skips no-op Birthday/Event/Hypo/Heat/Bleed!)
                RaceHediffGiverEntry[] givers = GetRaceHediffGivers(pawn.def);
                int gCount = givers.Length;
                if (gCount > 0)
                {
                    bool tempInit = false;
                    float ambientTemp = 21f;
                    FloatRange comfy = default;
                    HediffSet hSet = health.hediffSet;

                    for (int i = 0; i < gCount; i++)
                    {
                        ref RaceHediffGiverEntry entry = ref givers[i];
                        if (entry.Kind == 1) // Hypothermia
                        {
                            if (!tempInit)
                            {
                                ambientTemp = GetFastPawnAmbientTemp(pawn);
                                comfy = pawn.ComfortableTemperatureRange();
                                tempInit = true;
                            }
                            if (ambientTemp < comfy.min - 10f ||
                                (hSet.hediffs.Count > 0 && hSet.HasHediff((pawn.RaceProps.FleshType == FleshTypeDefOf.Insectoid) ? ((HediffGiver_Hypothermia)entry.Giver).hediffInsectoid : entry.Giver.hediff)))
                            {
                                entry.Giver.OnIntervalPassed(pawn, null);
                                if (pawn.Dead) return;
                            }
                        }
                        else if (entry.Kind == 2) // Heat
                        {
                            if (!tempInit)
                            {
                                ambientTemp = GetFastPawnAmbientTemp(pawn);
                                comfy = pawn.ComfortableTemperatureRange();
                                tempInit = true;
                            }
                            if (ambientTemp > comfy.max + 10f ||
                                ambientTemp > comfy.max + 150f ||
                                (hSet.hediffs.Count > 0 && hSet.HasHediff(entry.Giver.hediff)))
                            {
                                entry.Giver.OnIntervalPassed(pawn, null);
                                if (pawn.Dead) return;
                            }
                        }
                        else if (entry.Kind == 3) // Bleeding
                        {
                            if (hSet.BleedRateTotal >= 0.1f ||
                                (hSet.hediffs.Count > 0 && hSet.HasHediff(entry.Giver.hediff)))
                            {
                                entry.Giver.OnIntervalPassed(pawn, null);
                                if (pawn.Dead) return;
                            }
                        }
                        else
                        {
                            entry.Giver.OnIntervalPassed(pawn, null);
                            if (pawn.Dead) return;
                        }
                    }
                }

                if (pawn.story != null && (pawn.Spawned || !pawn.IsWorldPawn()))
                {
                    List<Trait> allTraits = pawn.story.traits.allTraits;
                    for (int tIdx = 0; tIdx < allTraits.Count; tIdx++)
                    {
                        Trait tr = allTraits[tIdx];
                        if (tr.Suppressed) continue;
                        float mtb = tr.CurrentData.randomDiseaseMtbDays;
                        if (mtb > 0f && Rand.MTBEventOccurs(mtb, 60000f, 60f))
                        {
                            TriggerTraitRandomDisease(pawn);
                        }
                    }
                }
                return;
            }
        }

        health.HealthTickInterval(delta);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float GetFastPawnAmbientTemp(Pawn pawn)
    {
        if (pawn.Spawned && !ModCompatibility.MultiFloorSingleMapActive)
        {
            Map map = pawn.Map;
            if (map != null)
            {
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                Room r = map.regionGrid.GetValidRegionAt_NoRebuild(pawn.Position)?.Room;
                if (r != null)
                {
                    return r.Temperature;
                }
            }
        }
        return pawn.AmbientTemperature;
    }

    private struct TimeRecordEntry
    {
        public RecordDef Def;
        public byte Kind; // 1..13 verified vanilla RecordWorkers, 0 = custom/unknown
    }

    private static TimeRecordEntry[] _cachedTimeRecordEntries;
    private static bool _allTimeRecordsWorkerSafe;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EnsureTimeRecordDefsInitialized()
    {
        if (Volatile.Read(ref _cachedTimeRecordEntries) == null)
        {
            BuildTimeRecordEntries();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EnsureTimeRecordDefsWorkerSafe()
    {
        return Volatile.Read(ref _cachedTimeRecordEntries) != null && _allTimeRecordsWorkerSafe;
    }

    private static void BuildTimeRecordEntries()
    {
        List<RecordDef> all = DefDatabase<RecordDef>.AllDefsListForReading;
        List<TimeRecordEntry> tmp = new List<TimeRecordEntry>(16);
        bool allSafe = true;
        for (int i = 0; i < all.Count; i++)
        {
            RecordDef rd = all[i];
            if (rd.type != RecordType.Time) continue;
            Type wt = rd.Worker?.GetType();
            byte kind = 0;
            if (wt == typeof(RecordWorker_TimeAsColonistOrColonyAnimal)) kind = 1;
            else if (wt == typeof(RecordWorker_TimeAsQuestLodger)) kind = 2;
            else if (wt == typeof(RecordWorker_TimeAsChildInColony)) kind = 3;
            else if (wt == typeof(RecordWorker_TimeAsPrisoner)) kind = 4;
            else if (wt == typeof(RecordWorker_TimeDowned)) kind = 5;
            else if (wt == typeof(RecordWorker_TimeDrafted)) kind = 6;
            else if (wt == typeof(RecordWorker_TimeGettingJoy)) kind = 7;
            else if (wt == typeof(RecordWorker_TimeHauling)) kind = 8;
            else if (wt == typeof(RecordWorker_TimeInBed)) kind = 9;
            else if (wt == typeof(RecordWorker_TimeInBedForMedicalReasons)) kind = 10;
            else if (wt == typeof(RecordWorker_TimeInMentalState)) kind = 11;
            else if (wt == typeof(RecordWorker_TimeOnFire)) kind = 12;
            else if (wt == typeof(RecordWorker_TimeUnderRoof) && !_extRecordTimeUnderRoof) kind = 13;
            else allSafe = false;
            tmp.Add(new TimeRecordEntry { Def = rd, Kind = kind });
        }
        _allTimeRecordsWorkerSafe = allSafe;
        Volatile.Write(ref _cachedTimeRecordEntries, tmp.ToArray());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordsTickIntervalWorkerSafe(Pawn_RecordsTracker tracker, Pawn pawn, Map map, Job curJob)
    {
        if (ModCompatibility.MultiFloorSingleMapActive || _extRecordTimeUnderRoof)
        {
            RecordsTickIntervalInline(tracker, pawn, null);
            return;
        }
        TimeRecordEntry[] entries = _cachedTimeRecordEntries;
        DefMap<RecordDef, float> recMap = FieldAccess.RecordsDefMap(tracker);
        bool isPlayer = pawn.Faction == Faction.OfPlayer;
        for (int i = 0; i < entries.Length; i++)
        {
            ref TimeRecordEntry e = ref entries[i];
            bool match = e.Kind switch
            {
                1 => isPlayer && !pawn.IsSlave && !pawn.IsPrisoner, // HasAnyExtraFactionQuestParts == false guaranteed
                2 => false, // HasAnyExtraFactionQuestParts == false guaranteed
                3 => ModsConfig.BiotechActive && pawn.RaceProps.Humanlike && map.IsPlayerHome && pawn.DevelopmentalStage.Juvenile(),
                4 => pawn.IsPrisoner,
                5 => pawn.Downed,
                6 => pawn.Drafted,
                7 => curJob != null && curJob.def.joyKind != null,
                8 => pawn.carryTracker.CarriedThing != null,
                9 => false, // !InBed guaranteed
                10 => false, // !InBed guaranteed
                11 => pawn.InMentalState,
                12 => pawn.IsBurning(),
                13 => map.roofGrid.Roofed(pawn.Position),
                _ => false
            };
            if (match)
            {
                recMap[e.Def] += 80f;
            }
        }
        FieldAccess.RecordsBattleActive(tracker) = tracker.BattleActive;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordsTickIntervalInline(Pawn_RecordsTracker tracker, Pawn pawn, MapSpatialCache.MapData mapData)
    {
        if (tracker == null) return;
        TimeRecordEntry[] entries = _cachedTimeRecordEntries;
        if (entries == null)
        {
            BuildTimeRecordEntries();
            entries = _cachedTimeRecordEntries;
        }
        if (!ModCompatibility.MultiFloorSingleMapActive &&
            !_extRecordTimeUnderRoof &&
            _allTimeRecordsWorkerSafe &&
            mapData != null &&
            !mapData.HasAnyExtraFactionQuestParts &&
            pawn.Spawned &&
            pawn.Map == mapData.Map &&
            pawn.carryTracker != null &&
            !pawn.GetPosture().InBed())
        {
            RecordsTickIntervalWorkerSafe(tracker, pawn, mapData.Map, pawn.CurJob);
            return;
        }
        DefMap<RecordDef, float> recMap = FieldAccess.RecordsDefMap(tracker);
        for (int i = 0; i < entries.Length; i++)
        {
            RecordDef rd = entries[i].Def;
            if (rd.Worker.ShouldMeasureTimeNow(pawn))
            {
                recMap[rd] += 80f;
            }
        }
        FieldAccess.RecordsBattleActive(tracker) = tracker.BattleActive;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MindStateTickIntervalInline(Pawn_MindState ms, Pawn pawn, int delta, int ticksGame, MapSpatialCache.MapData mapData)
    {
        if (ms == null) return;
        if (ModCompatibility.MultiFloorSingleMapActive)
        {
            ms.MindStateTickInterval(delta);
            return;
        }
        if (ms.wantsToTradeWithColony)
        {
            TradeUtility.CheckInteractWithTradersTeachOpportunity(pawn);
        }
        if (ms.meleeThreat != null && !ms.MeleeThreatStillThreat)
        {
            ms.meleeThreat = null;
        }
        if (pawn.InMentalState)
        {
            ms.mentalStateHandler.MentalStateHandlerTickInterval(delta);
        }
        if (FieldAccess.MentalBreakerTicksUntil(ms.mentalBreaker) > 0 || (pawn.IsHashIntervalTick(150, delta) && !pawn.InMentalState))
        {
            ms.mentalBreaker.MentalBreakerTickInterval(delta);
        }
        if (FieldAccess.MentalFitTicksUntil(ms.mentalFitGenerator) > 0 || (pawn.RaceProps.Humanlike && pawn.IsHashIntervalTick(150, delta) && !pawn.InMentalState))
        {
            ms.mentalFitGenerator.TickInterval(delta);
        }
        if (ms.inspirationHandler != null && (ms.inspirationHandler.Inspired || pawn.IsHashIntervalTick(100, delta)))
        {
            ms.inspirationHandler.InspirationHandlerTickInterval(delta);
        }
        if (!pawn.GetPosture().Laying())
        {
            ms.applyBedThoughtsTick = 0;
        }
        if (pawn.IsHashIntervalTick(100, delta))
        {
            if (pawn.Spawned)
            {
                if (!FastWorkAndSearchPatches.HasExternalEnemiesAreNearbyPatch &&
                    !pawn.InMentalState &&
                    pawn.Faction == Faction.OfPlayer &&
                    !pawn.IsSlave &&
                    !pawn.IsPrisoner &&
                    mapData != null && mapData.PreparedTick == ticksGame && mapData.PlayerHasZeroHostiles)
                {
                    ms.anyCloseHostilesRecently = false;
                }
                else
                {
                    int regionsToScan = ms.anyCloseHostilesRecently ? 24 : 18;
                    ms.anyCloseHostilesRecently = PawnUtility.EnemiesAreNearby(pawn, regionsToScan, passDoors: true);
                }
            }
            else
            {
                ms.anyCloseHostilesRecently = false;
            }
        }
        if (ms.WillJoinColonyIfRescued && ms.AnythingPreventsJoiningColonyIfRescued)
        {
            ms.WillJoinColonyIfRescued = false;
        }
        if (pawn.Spawned && pawn.IsWildMan() && !ms.WildManEverReachedOutside)
        {
            District dist = pawn.GetDistrict();
            if (dist != null && dist.TouchesMapEdge)
            {
                ms.WildManEverReachedOutside = true;
            }
        }
        if (pawn.Spawned && pawn.RaceProps.IsFlesh && pawn.needs?.mood != null && pawn.IsHashIntervalTick(120, delta))
        {
            Map map = pawn.Map;
            IntVec3 pos = pawn.Position;
            TerrainDef terrain = pos.GetTerrain(map);
            ThoughtDef travThought = terrain.traversedThought;
            if (travThought != null && (travThought != ThoughtDefOf.SoakingWet || ticksGame - ms.lastSwamTick >= 7500))
            {
                pawn.needs.mood.thoughts.memories.TryGainMemoryFast(travThought);
            }
            WeatherDef curWeather = map.weatherManager.CurWeatherLerped;
            ThoughtDef weathThought = curWeather.weatherThought;
            if (weathThought != null && (weathThought != ThoughtDefOf.SoakingWet || ticksGame - ms.lastSwamTick >= 7500))
            {
                bool roofed = pos.Roofed(map);
                bool singleStage = weathThought.stages.Count == 1;
                if (!roofed || !singleStage)
                {
                    int stage = (!(singleStage || roofed)) ? 1 : 0;
                    pawn.needs.mood.thoughts.memories.TryGainMemoryFast(weathThought, stage);
                }
            }
            if ((mapData == null || mapData.PreparedTick != ticksGame || mapData.HasActiveGas) &&
                pos.GasDensity(map, GasType.RotStink) > 0 &&
                GasUtility.IsAffectedByExposure(pawn))
            {
                ms.lastRotStinkTick = ticksGame;
            }
        }
        if (ms.droppedWeapon != null && !ms.droppedWeapon.Spawned)
        {
            ms.droppedWeapon = null;
        }
        int dayTick = (mapData != null && mapData.PreparedTick == ticksGame) ? mapData.CachedDayTick : GenLocalDate.DayTick(pawn);
        if (dayTick < ms.lastDayInteractionTick)
        {
            ms.interactionsToday = 0;
        }
        ms.lastDayInteractionTick = dayTick;
        if (pawn.equipment?.Primary != null || (pawn.IsFighting() && pawn.CurJob?.def != JobDefOf.Wait_Combat))
        {
            ms.lastCombatantTick = ticksGame;
        }
        if (ms.enemyTarget is Pawn ep && ep.mindState != null)
        {
            ep.mindState.lastCombatantTick = ticksGame;
        }
    }

    public static bool CheckCurrentToilEndOrFailPrefix(JobDriver __instance, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _extCheckCurrentToilEndOrFail || __instance == null) return true;
        Pawn pawn = __instance.pawn;
        if (pawn != null && ParallelPreTickEngine.WasEndCheckPassedThisTick(pawn, __instance))
        {
            __result = false;
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ExecuteFusedPawnTick(Pawn pawn, int ticksGame)
    {
        bool spawned = pawn.Spawned;
        if (DebugSettings.noAnimals && spawned && pawn.IsAnimal)
        {
            pawn.Destroy();
            return;
        }

        // 1. base.Tick() -> ThingWithComps comps with precomputed TickIndices
        FastThingCompPatches.TickCompsInline(pawn);
        if (pawn.Destroyed) return;
        spawned = pawn.Spawned;

        // 2. Rare tick
        if (pawn.IsHashIntervalTick(250))
        {
            pawn.TickRare();
            spawned = pawn.Spawned;
            if (pawn.Destroyed) return;
        }

        bool extSusp = ParallelPreTickEngine.HasExternalPawnSuspendedPatch;
        bool suspended = (!spawned || extSusp) && pawn.Suspended;
        bool isWorldPawn = !spawned && pawn.IsWorldPawn();
        Map map = spawned ? pawn.Map : null;
        MapSpatialCache.MapData mapData = map != null ? MapSpatialCache.GetOrCreate(map) : null;

        if (!suspended)
        {
            if (spawned)
            {
                if (_extPatherTick || ModCompatibility.MultiFloorSingleMapActive)
                {
                    pawn.pather?.PatherTick();
                }
                else
                {
                    PatherTickInline(pawn.pather, pawn, map, mapData, ticksGame);
                }
                if (pawn.Destroyed) return;
                spawned = pawn.Spawned;
                suspended = (!spawned || extSusp) && pawn.Suspended;
                isWorldPawn = !spawned && pawn.IsWorldPawn();
            }

            if (spawned && pawn.verbTracker != null)
            {
                if (_extVerbsTick) pawn.verbTracker.VerbsTick();
                else VerbsTickInline(pawn.verbTracker);
            }

            if (spawned)
            {
                if (pawn.roping != null && (_extRopingTick || pawn.roping.IsRoped || pawn.roping.HasAnyRope))
                {
                    pawn.roping.RopingTick();
                }
                if (pawn.flight != null &&
                    (_extFlightTick ||
                     pawn.Flying ||
                     FieldAccess.FlightCooldownTicks(pawn.flight) > 0 ||
                     FieldAccess.FlightPlaying(pawn.flight) != null ||
                     (pawn.CurJob != null && pawn.CurJob.flying)))
                {
                    pawn.flight.FlightTick();
                    if (pawn.Destroyed) return;
                    spawned = pawn.Spawned;
                }
                if (pawn.natives != null)
                {
                    if (_extNativeVerbsTick) pawn.natives.NativeVerbsTick();
                    else if (_extVerbsTick && pawn.natives.verbTracker != null) pawn.natives.verbTracker.VerbsTick();
                    else if (pawn.natives.verbTracker != null) VerbsTickInline(pawn.natives.verbTracker);
                }
            }

            if (spawned && !suspended && pawn.stances != null)
            {
                if (_extStanceTrackerTick || _extStunHandlerTick || _extStaggerHandlerTick)
                {
                    pawn.stances.StanceTrackerTick();
                }
                else
                {
                    StanceTrackerTickInline(pawn.stances, ticksGame);
                }
                if (pawn.Destroyed) return;
                spawned = pawn.Spawned;
                suspended = (!spawned || extSusp) && pawn.Suspended;
                isWorldPawn = !spawned && pawn.IsWorldPawn();
            }

            if (!suspended && !isWorldPawn && pawn.jobs != null)
            {
                pawn.jobs.JobTrackerTick();
                if (pawn.Destroyed) return;
                spawned = pawn.Spawned;
            }

            if (_extHealthTick)
            {
                pawn.health?.HealthTick();
            }
            else
            {
                HealthTickInline(pawn.health, pawn, ticksGame);
            }
            if (pawn.Destroyed) return;
            spawned = pawn.Spawned;

            // Check NumSelected > 0 & IsSelected FIRST so we never scan hediffs for IsHiddenFromPlayer on unselected pawns!
            if (spawned && pawn.Faction != Faction.OfPlayer)
            {
                Selector sel = Find.Selector;
                if (sel != null && sel.NumSelected > 0 && sel.IsSelected(pawn) && pawn.IsHiddenFromPlayer())
                {
                    sel.Deselect(pawn);
                }
            }

            if (pawn.equipment != null)
            {
                if (_extEquipmentTick || _extVerbsTick) pawn.equipment.EquipmentTrackerTick();
                else EquipmentTrackerTickInline(pawn.equipment);
            }

            if (pawn.abilities != null)
            {
                if (_extAbilitiesTick) pawn.abilities.AbilitiesTick();
                else AbilitiesTickInline(pawn.abilities);
            }

            if (pawn.inventory != null && (_extInventoryTick || FieldAccess.InventoryUnloadEverything(pawn.inventory)))
            {
                pawn.inventory.InventoryTrackerTick();
            }

            if (pawn.genes != null)
            {
                if (_extGeneTick) pawn.genes.GeneTrackerTick();
                else GeneTrackerTickInline(pawn.genes, pawn, ticksGame);
            }

            if (ModsConfig.AnomalyActive && spawned)
            {
                if (pawn.mutant != null)
                {
                    if (_extMutantTick) pawn.mutant.MutantTrackerTick();
                    else if (pawn.IsMutant && _extVerbsTick && pawn.mutant.verbTracker != null) pawn.mutant.verbTracker.VerbsTick();
                    else if (pawn.IsMutant && pawn.mutant.verbTracker != null) VerbsTickInline(pawn.mutant.verbTracker);
                }
                if (mapData == null || mapData.PreparedTick != ticksGame || mapData.HasActiveBloodRain)
                {
                    BloodRainUtility.BloodRainTick(pawn);
                }
            }
        }

        // Sustainers: skip Fogged(map) lookup completely for races with no ambient/moving sounds & null sustainers (e.g. all humanlikes!)
        if (spawned)
        {
            SoundDef sAmb = pawn.RaceProps.soundAmbience;
            SoundDef sMov = pawn.RaceProps.soundMoving;
            ref Sustainer curAmb = ref FieldAccess.PawnSustainerAmbient(pawn);
            ref Sustainer curMov = ref FieldAccess.PawnSustainerMoving(pawn);

            if (sAmb != null || curAmb != null || (sMov != null && pawn.pather != null && FieldAccess.PatherMoving(pawn.pather)) || curMov != null)
            {
                Map curMap = pawn.Map;
                if (curMap != null && !pawn.Position.Fogged(curMap))
                {
                    if (sAmb != null && (curAmb == null || curAmb.Ended))
                    {
                        curAmb = sAmb.TrySpawnSustainer(SoundInfo.InMap(pawn, MaintenanceType.PerTick));
                    }
                    curAmb?.Maintain();

                    if (pawn.pather != null && FieldAccess.PatherMoving(pawn.pather) && sMov != null)
                    {
                        if (curMov == null || curMov.Ended)
                        {
                            curMov = sMov.TrySpawnSustainer(SoundInfo.InMap(pawn, MaintenanceType.PerTick));
                        }
                        curMov?.Maintain();
                    }
                }
            }
        }

        PawnRenderer renderer = FieldAccess.PawnDrawerField(pawn)?.renderer;
        if (renderer != null)
        {
            if (_extEffectersTick)
            {
                renderer.EffectersTick(suspended || isWorldPawn);
            }
            else
            {
                EffectersTickInline(renderer, pawn, suspended || isWorldPawn);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSafeNextEdifice(Building edifice, bool onWorker = false)
    {
        if (edifice == null) return true;
        if (_extBuildingBlocksPawn) return false;
        ThingDef def = edifice.def;
        if (def.passability == Traversability.Impassable || def.IsFence) return false;
        if (edifice is Building_Door door)
        {
            // Never evaluate Door.SlowsPawns/TicksTillFullyOpened (GetStatValue DoorOpenSpeed) off main thread
            if (onWorker || door.GetType() != typeof(Building_Door)) return false;
            return FieldAccess.DoorOpenInt(door) && (!door.SlowsPawns || door.TicksTillFullyOpened <= 0);
        }
        Type bt = edifice.GetType();
        if (bt != typeof(Building) && DoesBuildingOverrideBlocksPawn(bt)) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ComputeMinSafeDistSq(LocalTargetInfo dest, PathEndMode peMode)
    {
        if (!dest.HasThing)
        {
            return peMode == PathEndMode.OnCell ? 0 : 2;
        }
        Thing t = dest.Thing;
        if (t == null || !t.Spawned) return int.MaxValue;
        ThingDef def = t.def;
        IntVec2 sz = def.size;
        int radius = sz.x > sz.z ? sz.x : sz.z;
        if (peMode == PathEndMode.InteractionCell)
        {
            if (def.multipleInteractionCellOffsets != null && def.multipleInteractionCellOffsets.Count > 0)
            {
                return int.MaxValue;
            }
            if (def.hasInteractionCell)
            {
                int ox = Math.Abs(def.interactionCellOffset.x);
                int oz = Math.Abs(def.interactionCellOffset.z);
                int oMax = ox > oz ? ox : oz;
                if (oMax > radius) radius = oMax;
            }
        }
        if (radius <= 1 && peMode != PathEndMode.InteractionCell)
        {
            return peMode == PathEndMode.OnCell ? 0 : 2;
        }
        int reach = peMode == PathEndMode.InteractionCell ? (radius + 2) : ((radius / 2) + 2);
        return 2 * reach * reach;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanShareCellByBodySizeFast(float b1, float b2)
    {
        if (b1 >= 1.5f || b2 >= 1.5f || b1 <= 0f || b2 <= 0f) return false;
        float ratio = b1 / b2;
        if (ratio < 1f) ratio = 1f / ratio;
        return ratio > 3.57f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasNoCollidingPawnAtFast(Pawn forPawn, Job curJob, JobDriver driver, int cellIdx, Map map, int ticksGame, bool standingOnlyAndUseId = false)
    {
        if (forPawn.IsShambler) return false;
        if (!forPawn.kindDef.collidesWithPawns || forPawn.IsSelfShutdown() || InvisibilityUtility.IsPsychologicallyInvisible(forPawn))
        {
            return true;
        }

        bool collideWithNonHostile = curJob != null &&
            (curJob.collideWithPawns || curJob.def.collideWithPawns || (driver != null && driver.collideWithPawns));

        List<Thing> list = map.thingGrid.ThingsListAtFast(cellIdx);
        int lCount = list.Count;
        if (lCount == 0) return true;

        Faction myFac = forPawn.Faction;
        bool mySimple = FastPathFinderPatches.IsSimplePairwiseHostilityPawn(forPawn);
        int myId = forPawn.thingIDNumber;
        float myBodySize = forPawn.BodySize;
        bool myDrafted = forPawn.Drafted;

        for (int i = 0; i < lCount; i++)
        {
            if (list[i] is not Pawn other || other == forPawn || other.Downed || other.Dead) continue;
            if (other.kindDef == null || !other.kindDef.collidesWithPawns) continue;
            if (!other.IsShambler && (other.mindState == null || !other.mindState.anyCloseHostilesRecently)) continue;
            if (other.IsSelfShutdown()) continue;

            if (standingOnlyAndUseId)
            {
                // Exact vanilla PawnBlockedBy: useId skips when forPawn.thingIDNumber < other.thingIDNumber && !other.stances.FullBodyBusyRecently
                // Note: vanilla FullBodyBusyRecently is (ticksGame > lastTickFullBodyBusy + 2), so !FullBodyBusyRecently is (ticksGame <= lastTickFullBodyBusy + 2).
                if (myId < other.thingIDNumber && other.stances != null && ticksGame <= other.stances.lastTickFullBodyBusy + 2)
                {
                    continue;
                }
                Pawn_PathFollower op = other.pather;
                if (op != null && FieldAccess.PatherMoving(op))
                {
                    if ((other.stances == null || !other.stances.FullBodyBusy) || ticksGame - FieldAccess.PatherLastMovedTick(op) <= 60)
                    {
                        continue;
                    }
                }
            }

            if (CanShareCellByBodySizeFast(other.BodySize, myBodySize)) continue;
            if (InvisibilityUtility.IsPsychologicallyInvisible(other)) continue;

            bool sameSimpleFac = mySimple && other.Faction == myFac && FastPathFinderPatches.IsSimplePairwiseHostilityPawn(other);
            if (!sameSimpleFac && other.HostileTo(forPawn))
            {
                return false;
            }

            if (collideWithNonHostile)
            {
                if (myDrafted && other.RaceProps.Animal) continue;
                Job otherJob = other.jobs?.curJob;
                if (otherJob != null && (otherJob.collideWithPawns || otherJob.def.collideWithPawns || (other.jobs.curDriver != null && other.jobs.curDriver.collideWithPawns)))
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Thread-safe read-only check equivalent to Pawn_PathFollower.NeedNewPath().
    /// Returns false ONLY when guaranteed that vanilla NeedNewPath() returns false (zero state mutations).
    /// Returns true conservatively on any edge case so Main Thread vanilla NeedNewPath() handles it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool NeedNewPathReadOnly(
        Pawn pawn,
        Job curJob,
        JobDriver curDriver,
        Pawn_PathFollower pather,
        LocalTargetInfo dest,
        PathEndMode peMode,
        Map map,
        MapSpatialCache.MapData data,
        int ticksGame,
        bool noCollide)
    {
        if (_extPatherAtDestOrNeedNewPath || FastWorkAndSearchPatches.HasExternalCanReachImmediatePatch) return true;
        PawnPath curPath = pather.curPath;
        if (!dest.IsValid || curPath == null || !curPath.Found) return true;
        int nodesLeft = curPath.NodesLeftCount;
        if (nodesLeft == 0) return true;
        if (dest.HasThing && dest.Thing.Map != map) return true;

        IntVec3 pos = pawn.Position;
        IntVec3 destCell = dest.Cell;
        IntVec3 lastNode = curPath.LastNode;
        if ((pos - lastNode).LengthHorizontalSquared <= 225 || (pos - destCell).LengthHorizontalSquared <= 225)
        {
            if (!ReachabilityImmediate.CanReachImmediate(lastNode, dest, map, peMode, pawn)) return true;
        }
        if (curPath.UsedRegionHeuristics && curPath.NodesConsumedCount >= 75) return true;

        if (pather.lastPathedTargetPosition != destCell)
        {
            float distSq = (pos - destCell).LengthHorizontalSquared;
            float thresh = distSq > 900f ? 10f : (distSq > 289f ? 5f : (distSq > 100f ? 3f : (distSq > 49f ? 2f : 0.5f)));
            if ((float)(pather.lastPathedTargetPosition - destCell).LengthHorizontalSquared > thresh * thresh)
            {
                return true;
            }
        }

        PathingContext pc = map.pathing.For(pawn);
        PathGrid pathGrid = pc.pathGrid;
        Building[] edificeArr = map.edificeGrid.InnerArray;
        byte[] pawnCounts = data.PawnCountPerCell;
        CellIndices ci = map.cellIndices;
        int sizeX = map.Size.x;
        int sizeZ = map.Size.z;
        bool canBashFences = curJob != null && curJob.canBashFences;
        int collideWindow = pawn.IsPlayerControlled ? 15 : 100;
        bool checkCollide = !noCollide && (FieldAccess.PatherFoundPathCollidesTick(pather) + collideWindow <= ticksGame);
        bool checkDanger = FieldAccess.PatherFoundPathDangerTick(pather) + 240 <= ticksGame;

        int limit = nodesLeft < 20 ? nodesLeft : 20;
        IntVec3 prev = IntVec3.Invalid;
        for (int i = 0; i < limit; i++)
        {
            IntVec3 c = curPath.Peek(i);
            if ((uint)c.x >= (uint)sizeX || (uint)c.z >= (uint)sizeZ) return true;
            int idx = ci.CellToIndex(c);
            if (!pathGrid.WalkableFast(idx)) return true;
            if (checkCollide && (uint)idx < (uint)pawnCounts.Length && pawnCounts[idx] > 0 &&
                !HasNoCollidingPawnAtFast(pawn, curJob, curDriver, idx, map, ticksGame))
            {
                return true;
            }
            Building ed = edificeArr[idx];
            if (ed != null)
            {
                if (checkDanger && ed.IsDangerousFor(pawn)) return true;
                if (ed is Building_Door) return true;
            }
            if (i != 0 && c.x != prev.x && c.z != prev.z &&
                (PathUtility.BlocksDiagonalMovement(c.x, prev.z, pc, canBashFences) ||
                 PathUtility.BlocksDiagonalMovement(prev.x, c.z, pc, canBashFences)))
            {
                return true;
            }
            prev = c;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PatherTickInline(Pawn_PathFollower pather, Pawn pawn, Map map, MapSpatialCache.MapData data, int ticksGame)
    {
        if (pather == null || pawn.RaceProps.doesntMove || pather.debugDisabled) return;

        bool moving = FieldAccess.PatherMoving(pather);
        if (map != null && data != null && data.PreparedTick == ticksGame)
        {
            IntVec3 pos = pawn.Position;
            int cellIdx = map.cellIndices.CellToIndex(pos);
            bool noCollide = (!pawn.mindState.anyCloseHostilesRecently && !pawn.IsShambler) || pawn.Downed;
            Job curJob = pawn.jobs?.curJob;
            JobDriver curDriver = pawn.jobs?.curDriver;
            bool safeOnCell = noCollide ||
                              ((uint)cellIdx < (uint)data.PawnCountPerCell.Length &&
                               (data.PawnCountPerCell[cellIdx] <= 1 || HasNoCollidingPawnAtFast(pawn, curJob, curDriver, cellIdx, map, ticksGame, standingOnlyAndUseId: true)));

            if (safeOnCell && pawn.stances != null && pawn.stances.FullBodyBusy)
            {
                if (!moving)
                {
                    return;
                }
                IntVec3 busyNext = pather.nextCell;
                if ((uint)busyNext.x < (uint)map.Size.x && (uint)busyNext.z < (uint)map.Size.z &&
                    IsSafeNextEdifice(map.edificeGrid[map.cellIndices.CellToIndex(busyNext)]))
                {
                    FieldAccess.PatherCachedMovePct(pather) = Mathf.Clamp01(1f - (pather.nextCellCostLeft / pather.nextCellCostTotal));
                    return;
                }
            }

            if (!moving)
            {
                if (safeOnCell)
                {
                    if (!(pather.curPath != null && pather.nextCellCostLeft > 0f))
                    {
                        return;
                    }
                }
            }
            else if (safeOnCell &&
                     !_extPatherAtDestOrNeedNewPath &&
                     !FastWorkAndSearchPatches.HasExternalCanReachImmediatePatch &&
                     pawn.stances != null &&
                     !pawn.stances.FullBodyBusy &&
                     pather.curPath != null &&
                     pather.curPathRequest == null)
            {
                LocalTargetInfo dest = FieldAccess.PatherDestination(pather);
                if (dest.IsValid)
                {
                    PathEndMode peMode = FieldAccess.PatherPeMode(pather);
                    int minSafeDistSq = ComputeMinSafeDistSq(dest, peMode);

                    if ((pos - dest.Cell).LengthHorizontalSquared > minSafeDistSq ||
                        !ReachabilityImmediate.CanReachImmediate(pos, dest, map, peMode, pawn))
                    {
                        bool needPathCheckOk = !pawn.IsHashIntervalTick(30) || !NeedNewPathReadOnly(pawn, curJob, curDriver, pather, dest, peMode, map, data, ticksGame, noCollide);
                        if (needPathCheckOk)
                        {
                            IntVec3 next = pather.nextCell;
                            if ((uint)next.x < (uint)map.Size.x && (uint)next.z < (uint)map.Size.z)
                            {
                                int nextIdx = map.cellIndices.CellToIndex(next);
                                bool safeNextPawn = noCollide ||
                                                    ((uint)nextIdx < (uint)data.PawnCountPerCell.Length &&
                                                     (data.PawnCountPerCell[nextIdx] == 0 || HasNoCollidingPawnAtFast(pawn, curJob, curDriver, nextIdx, map, ticksGame)));
                                if (safeNextPawn && IsSafeNextEdifice(map.edificeGrid[nextIdx]))
                                {
                                    float cost = 1f;
                                    if (pawn.stances.stagger.Staggered) cost *= pawn.stances.stagger.StaggerMoveSpeedFactor;
                                    if (pawn.Flying) cost *= pawn.RaceProps.flightSpeedFactor;
                                    float minFloor = pather.nextCellCostTotal / 450f;
                                    if (cost < minFloor) cost = minFloor;

                                    if (pather.nextCellCostLeft > cost + 0.01f)
                                    {
                                        FieldAccess.PatherCachedCollideNext(pather) = false;
                                        FieldAccess.PatherLastBlocker(pather) = null;
                                        pather.curPathJobIsStale = false;
                                        pather.nextCellCostLeft -= cost;
                                        FieldAccess.PatherLastMovedTick(pather) = ticksGame;
                                        FieldAccess.PatherCachedMovePct(pather) = Mathf.Clamp01(1f - (pather.nextCellCostLeft / pather.nextCellCostTotal));
                                        return;
                                    }

                                    // Fast inline cell transition (TryEnterNextPathCell + SetupMoveIntoNextCell) — eliminates 3x redundant blocker/door/collision checks!
                                    // Yield cleanly when mods patch SetupMoveIntoNextCell / TryEnterNextPathCell / AtDestinationPosition / PawnCanOpen (e.g. Dubs Bad Hygiene, LightsOut, VEF, Locks).
                                    if (!_extPatherCellTransition &&
                                        pather.GetType() == typeof(Pawn_PathFollower) &&
                                        pather.nextCellCostLeft > 0f &&
                                        pather.nextCellCostLeft <= cost &&
                                        map.edificeGrid[cellIdx] == null &&
                                        (pawn.roping == null || pawn.roping.Ropees.Count == 0) &&
                                        pather.curPath.NodesLeftCount > 2 &&
                                        (next - dest.Cell).LengthHorizontalSquared > minSafeDistSq)
                                    {
                                        FieldAccess.PatherCachedCollideNext(pather) = false;
                                        FieldAccess.PatherLastBlocker(pather) = null;
                                        pather.curPathJobIsStale = false;
                                        pather.nextCellCostLeft -= cost;

                                        FieldAccess.PatherLastCell(pather) = pos;
                                        pawn.Position = next;
                                        if (pawn.Destroyed || !pawn.Spawned) return;
                                        pather.lastMoveDirection = (next - pos).AngleFlat;
                                        FieldAccess.PatherLastEnteredCellTick(pather) = ticksGame;
                                        if (pawn.RaceProps.Humanlike)
                                        {
                                            ref int clamor = ref FieldAccess.PatherCellsUntilClamor(pather);
                                            clamor--;
                                            if (clamor <= 0)
                                            {
                                                GenClamor.DoClamor(pawn, 7f, ClamorDefOf.Movement);
                                                clamor = 12;
                                                if (pawn.Destroyed || !pawn.Spawned) return;
                                            }
                                        }
                                        pawn.filth.Notify_EnteredNewCell();
                                        if (data.HasAnySnow && pawn.BodySize > 0.9f)
                                        {
                                            map.snowGrid.AddDepth(next, -0.001f);
                                        }

                                        IntVec3 peekNext = pather.curPath.Peek(1);
                                        if (peekNext != next && (uint)peekNext.x < (uint)map.Size.x && (uint)peekNext.z < (uint)map.Size.z)
                                        {
                                            int peekIdx = map.cellIndices.CellToIndex(peekNext);
                                            if (map.edificeGrid[peekIdx] == null && map.pathing.For(pawn).pathGrid.WalkableFast(peekIdx))
                                            {
                                                pather.curPath.ConsumeNextNode();
                                                pather.nextCell = peekNext;
                                                float moveCost = FieldAccess.CallPatherCostToMoveIntoCell(pather, peekNext);
                                                pather.nextCellCostTotal = moveCost;
                                                pather.nextCellCostLeft = Mathf.Max(moveCost + Mathf.Min(pather.nextCellCostLeft, 0f), 1f);
                                                FieldAccess.PatherCachedCollideNext(pather) = !noCollide &&
                                                    (uint)peekIdx < (uint)data.PawnCountPerCell.Length &&
                                                    data.PawnCountPerCell[peekIdx] > 0 &&
                                                    !HasNoCollidingPawnAtFast(pawn, curJob, curDriver, peekIdx, map, ticksGame);
                                                FieldAccess.PatherLastMovedTick(pather) = ticksGame;
                                                FieldAccess.PatherCachedMovePct(pather) = Mathf.Clamp01(1f - (pather.nextCellCostLeft / moveCost));
                                                return;
                                            }
                                        }

                                        FieldAccess.CallPatherSetupMoveIntoNextCell(pather);
                                        FieldAccess.PatherLastMovedTick(pather) = ticksGame;
                                        IntVec3 afterNext = pather.nextCell;
                                        if (FieldAccess.PatherMoving(pather) && pawn.Spawned &&
                                            (uint)afterNext.x < (uint)map.Size.x && (uint)afterNext.z < (uint)map.Size.z &&
                                            IsSafeNextEdifice(map.edificeGrid[map.cellIndices.CellToIndex(afterNext)]))
                                        {
                                            FieldAccess.PatherCachedMovePct(pather) = Mathf.Clamp01(1f - (pather.nextCellCostLeft / pather.nextCellCostTotal));
                                        }
                                        return;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        pather.PatherTick();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StanceTrackerTickInline(Pawn_StanceTracker stances, int ticksGame)
    {
        StunHandler stunner = stances.stunner;
        bool stunTicksActive = FieldAccess.StunTicksLeftField(stunner) > 0;
        if (!stunTicksActive && FieldAccess.StunAdaptationTicksLeft(stunner).Count == 0 && FieldAccess.StunEmpEffecter(stunner) == null)
        {
            FieldAccess.StunDisableRotation(stunner) = false;
        }
        else
        {
            stunner.StunHandlerTick();
        }

        StaggerHandler stagger = stances.stagger;
        if (FieldAccess.StaggerEffectTicksLeftField(stagger) <= 0)
        {
            ref int stagTicks = ref FieldAccess.StaggerTicksLeftField(stagger);
            if (stagTicks > 0)
            {
                stagTicks--;
                if (stagTicks <= 0)
                {
                    FieldAccess.StaggerMoveSpeedFactorField(stagger) = 0.17f;
                }
            }
        }
        else
        {
            stagger.StaggerHandlerTick();
        }

        Stance curStance = stances.curStance;
        Type stType = curStance.GetType();
        if (stType == typeof(Stance_Mobile))
        {
            // No-op StanceTick; only update lastTickFullBodyBusy if stunned/hypnotized
            if (FieldAccess.StunTicksLeftField(stunner) > 0 || (ModsConfig.AnomalyActive && stunner.Hypnotized))
            {
                stances.lastTickFullBodyBusy = ticksGame;
            }
            return;
        }
        if (stType == typeof(Stance_Cooldown))
        {
            Stance_Cooldown cd = (Stance_Cooldown)curStance;
            if (cd.ticksLeft > 1)
            {
                if (FieldAccess.StunTicksLeftField(stunner) <= 0 && (!ModsConfig.AnomalyActive || !stunner.Hypnotized))
                {
                    cd.ticksLeft--;
                }
                stances.lastTickFullBodyBusy = ticksGame;
                return;
            }
        }
        curStance.StanceTick();
        if (stances.FullBodyBusy)
        {
            stances.lastTickFullBodyBusy = ticksGame;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DoesVerbOverrideTick(Verb v)
    {
        Type t = v.GetType();
        if (t == typeof(Verb) || t == typeof(Verb_Shoot) || t == typeof(Verb_MeleeAttackDamage) || t == typeof(Verb_CastAbility))
        {
            return false;
        }
        return VerbOverridesTick.GetOrAdd(t, static type =>
        {
            // BurstingTick() only runs inside Verb.VerbTick() when state == VerbState.Bursting (already handled by VerbStateField(v) == VerbState.Bursting),
            // so idle verbs like Verb_ShootBeam must NOT trigger per-tick specials.
            MethodInfo mTick = type.GetMethod(nameof(Verb.VerbTick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return mTick != null && mTick.DeclaringType != typeof(Verb);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void VerbsTickInline(VerbTracker vt)
    {
        List<Verb> verbs = FieldAccess.VerbTrackerVerbs(vt);
        if (verbs == null) return;
        int count = verbs.Count;
        if (_extVerbsTick)
        {
            for (int i = 0; i < count; i++)
            {
                verbs[i]?.VerbTick();
            }
            return;
        }
        for (int i = 0; i < count; i++)
        {
            Verb v = verbs[i];
            if (v != null &&
                (FieldAccess.VerbStateField(v) == VerbState.Bursting ||
                 FieldAccess.VerbMaintainedEffecters(v).Count > 0 ||
                 DoesVerbOverrideTick(v)))
            {
                v.VerbTick();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CompEquippable GetCachedEquippable(Pawn pawn, ThingWithComps eq)
    {
        int slotIdx = SlotOf(pawn.thingIDNumber);
        ref PawnEquipSlot slot = ref EquipCompCache[slotIdx];
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int eqId = slot.EquipThingId;
            CompEquippable cached = slot.Comp;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 && pid == pawn.thingIDNumber && eqId == eq.thingIDNumber)
            {
                return cached;
            }
        }
        CompEquippable ce = eq.TryGetComp<CompEquippable>();
        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = pawn.thingIDNumber;
            slot.EquipThingId = eq.thingIDNumber;
            slot.Comp = ce;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
        return ce;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EquipmentTrackerTickInline(Pawn_EquipmentTracker eqTracker)
    {
        List<ThingWithComps> eqList = eqTracker.AllEquipmentListForReading;
        int count = eqList.Count;
        if (count == 0) return;
        Pawn pawn = eqTracker.pawn;
        if (count == 1 && pawn != null)
        {
            ThingWithComps eq0 = eqList[0];
            if (eq0.def.tickerType != TickerType.Normal)
            {
                CompEquippable ce0 = GetCachedEquippable(pawn, eq0);
                if (ce0 != null) VerbsTickInline(ce0.verbTracker);
            }
            return;
        }
        for (int i = 0; i < count; i++)
        {
            ThingWithComps eq = eqList[i];
            if (eq.def.tickerType != TickerType.Normal)
            {
                CompEquippable ce = eq.TryGetComp<CompEquippable>();
                if (ce != null)
                {
                    VerbsTickInline(ce.verbTracker);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetUpdatedGeneFlags(
        Pawn pawn,
        int ticksGame,
        List<Gene> xeno,
        List<Gene> endo,
        out bool hasTickingGene,
        out bool hasIntervalTickingGene)
    {
        int xCount = xeno.Count;
        int eCount = endo.Count;
        int ver = FastStatCache.GetThingVersion(pawn);
        int slotIdx = SlotOf(pawn.thingIDNumber);
        ref GeneTickSlot slot = ref GeneCache[slotIdx];
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int sv = slot.Version;
            int xc = slot.XenogeneCount;
            int ec = slot.EndogeneCount;
            int vt = slot.ValidUntilTick;
            bool htg = slot.HasTickingGene;
            bool hitg = slot.HasIntervalTickingGene;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 &&
                pid == pawn.thingIDNumber &&
                sv == ver &&
                xc == xCount &&
                ec == eCount &&
                FieldAccess.IsTickValid(ticksGame, vt, 300))
            {
                hasTickingGene = htg;
                hasIntervalTickingGene = hitg;
                return;
            }
        }

        bool anyTick = false;
        bool anyInterval = false;
        for (int i = 0; i < xCount; i++)
        {
            Gene g = xeno[i];
            if (!anyTick && DoesGeneOverrideTick(g)) anyTick = true;
            if (!anyInterval && DoesGeneNeedTickInterval(g)) anyInterval = true;
        }
        for (int i = 0; i < eCount; i++)
        {
            Gene g = endo[i];
            if (!anyTick && DoesGeneOverrideTick(g)) anyTick = true;
            if (!anyInterval && DoesGeneNeedTickInterval(g)) anyInterval = true;
        }

        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = pawn.thingIDNumber;
            slot.Version = ver;
            slot.XenogeneCount = xCount;
            slot.EndogeneCount = eCount;
            slot.HasTickingGene = anyTick;
            slot.HasIntervalTickingGene = anyInterval;
            slot.ValidUntilTick = ticksGame + 300;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
        hasTickingGene = anyTick;
        hasIntervalTickingGene = anyInterval;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GeneTrackerTickInline(Pawn_GeneTracker gt, Pawn pawn, int ticksGame)
    {
        if (!ModLister.BiotechInstalled) return;
        List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(gt);
        List<Gene> endo = FieldAccess.GeneTrackerEndogenes(gt);
        int xCount = xeno.Count;
        int eCount = endo.Count;
        if (xCount == 0 && eCount == 0) return;

        GetUpdatedGeneFlags(pawn, ticksGame, xeno, endo, out bool hasTickingGene, out _);
        if (!hasTickingGene) return;

        for (int i = xCount - 1; i >= 0; i--)
        {
            Gene g = xeno[i];
            if (g.Active && DoesGeneOverrideTick(g)) g.Tick();
        }
        for (int i = eCount - 1; i >= 0; i--)
        {
            Gene g = endo[i];
            if (g.Active && DoesGeneOverrideTick(g)) g.Tick();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GeneTrackerTickIntervalInline(Pawn_GeneTracker gt, Pawn pawn, int delta, int ticksGame)
    {
        if (!ModLister.BiotechInstalled) return;
        List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(gt);
        List<Gene> endo = FieldAccess.GeneTrackerEndogenes(gt);
        if (xeno.Count > 0 || endo.Count > 0)
        {
            GetUpdatedGeneFlags(pawn, ticksGame, xeno, endo, out _, out bool hasIntervalTickingGene);
            if (hasIntervalTickingGene)
            {
                gt.GeneTrackerTickInterval(delta);
                return;
            }
        }
        if (pawn.Spawned && gt.Xenotype != XenotypeDefOf.Baseliner && pawn.IsHashIntervalTick(300, delta))
        {
            LessonAutoActivator.TeachOpportunity(ConceptDefOf.GenesAndXenotypes, OpportunityType.Important);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HealthTickInline(Pawn_HealthTracker health, Pawn pawn, int ticksGame)
    {
        if (health == null || health.Dead) return;
        List<Hediff> hediffs = health.hediffSet.hediffs;
        int count = hediffs.Count;
        if (count == 0) return;

        int slotIdx = SlotOf(pawn.thingIDNumber);
        int ver = FastStatCache.GetThingVersion(pawn);
        if (TryReadCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, count, ticksGame, out bool needsPerTick, out bool hasPureCounter, out _, out _) &&
            !needsPerTick)
        {
            if (hasPureCounter)
            {
                TickPureCounterHediffsInline(hediffs);
            }
            return;
        }

        List<Hediff> toTick = null;
        bool reentrantHealth = _tInHealthTick;
        bool anyRemovable = false;
        bool anyCounterOnly = false;
        bool anyNon60Interval = false;
        bool anyIntervalCounter = false;
        for (int i = 0; i < count; i++)
        {
            Hediff h = hediffs[i];
            byte kind = ClassifyHediffPerTick(h);
            if (kind == 2)
            {
                toTick ??= reentrantHealth ? new List<Hediff>(8) : (_tTickingHediffs ??= new List<Hediff>(8));
                toTick.Add(h);
            }
            else if (kind == 1)
            {
                anyCounterOnly = true;
            }
            if (!anyNon60Interval)
            {
                byte intCls = ClassifyHediffInterval(h);
                if (intCls == 2) anyNon60Interval = true;
                else if (intCls == 1) anyIntervalCounter = true;
            }
            if (h.ShouldRemove)
            {
                anyRemovable = true;
            }
        }

        if (toTick == null && !anyRemovable)
        {
            WriteCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, count, ticksGame + 15, needsPerTick: false, hasPureCounter: anyCounterOnly, needsInterval: anyNon60Interval, hasIntervalCounter: !anyNon60Interval && anyIntervalCounter);
            if (anyCounterOnly)
            {
                TickPureCounterHediffsInline(hediffs);
            }
            return;
        }

        WriteCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, count, ticksGame + 15, needsPerTick: true, hasPureCounter: false, needsInterval: true, hasIntervalCounter: false);

        if (anyCounterOnly)
        {
            // Also include pure-counter hediffs when full main-thread ticking runs so they never miss a decrement!
            toTick ??= reentrantHealth ? new List<Hediff>(8) : (_tTickingHediffs ??= new List<Hediff>(8));
            for (int i = 0; i < count; i++)
            {
                Hediff h = hediffs[i];
                if (ClassifyHediffPerTick(h) == 1)
                {
                    toTick.Add(h);
                }
            }
        }

        if (toTick != null)
        {
            _tInHealthTick = true;
            try
            {
                for (int i = 0; i < toTick.Count; i++)
                {
                    Hediff h = toTick[i];
                    if (!hediffs.Contains(h)) continue;
                    try
                    {
                        h.Tick();
                        h.PostTick();
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Exception ticking hediff {h.ToStringSafe()}: {ex}");
                        try { health.RemoveHediff(h); } catch (Exception remEx) { Log.Error($"Exception removing faulted hediff {h.ToStringSafe()}: {remEx}"); }
                    }
                    if (health.Dead) return;
                }
            }
            finally
            {
                toTick.Clear();
                if (!reentrantHealth) _tInHealthTick = false;
            }
        }

        for (int num = hediffs.Count - 1; num >= 0; num--)
        {
            Hediff hediff = hediffs[num];
            if (hediff.ShouldRemove)
            {
                health.RemoveHediff(hediff);
            }
        }
    }

    private static Func<PawnRenderer, System.Collections.IList> BuildEffecterPairsGetter()
    {
        try
        {
            FieldInfo effField = AccessTools.Field(typeof(PawnRenderer), "effecters");
            FieldInfo pairsField = effField != null ? AccessTools.Field(effField.FieldType, "pairs") : null;
            if (effField != null && pairsField != null)
            {
                var dm = new System.Reflection.Emit.DynamicMethod("RimTurbo_GetEffecterPairs", typeof(System.Collections.IList), new[] { typeof(PawnRenderer) }, typeof(PawnRenderer), skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                il.Emit(System.Reflection.Emit.OpCodes.Ldflda, effField);
                il.Emit(System.Reflection.Emit.OpCodes.Ldfld, pairsField);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
                return (Func<PawnRenderer, System.Collections.IList>)dm.CreateDelegate(typeof(Func<PawnRenderer, System.Collections.IList>));
            }
        }
        catch
        {
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool PawnNeedsEffectersTick(Pawn pawn)
    {
        PawnRenderer renderer = FieldAccess.PawnDrawerField(pawn)?.renderer;
        if (renderer == null) return false;
        if (_extEffectersTick || pawn.InMentalState) return true;

        int slotIdx = SlotOf(pawn.thingIDNumber);
        int ver = FastStatCache.GetThingVersion(pawn);
        ref EffecterHediffSlot slot = ref EffecterHediffCache[slotIdx];
        bool hasEff = false;
        bool cacheHit = false;
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int sv = slot.Version;
            bool he = slot.HasEffecterHediff;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 && pid == pawn.thingIDNumber && sv == ver)
            {
                hasEff = he;
                cacheHit = true;
            }
        }
        if (!cacheHit)
        {
            List<Hediff> hediffs = pawn.health?.hediffSet?.hediffs;
            if (hediffs != null)
            {
                for (int i = 0; i < hediffs.Count; i++)
                {
                    if (hediffs[i].TryGetComp<HediffComp_Effecter>() != null)
                    {
                        hasEff = true;
                        break;
                    }
                }
            }
            uint cur = Volatile.Read(ref slot.Seq);
            if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
            {
                slot.PawnId = pawn.thingIDNumber;
                slot.Version = ver;
                slot.HasEffecterHediff = hasEff;
                Volatile.Write(ref slot.Seq, cur + 2u);
            }
        }

        if (hasEff) return true;
        if (GetRendererEffecterPairs != null)
        {
            System.Collections.IList pairs = GetRendererEffecterPairs(renderer);
            return pairs != null && pairs.Count > 0;
        }
        return _activeEffecterHoldersCount > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EffectersTickInline(PawnRenderer renderer, Pawn pawn, bool suspendedOrWorld)
    {
        if (GetRendererEffecterPairs != null)
        {
            if (PawnNeedsEffectersTick(pawn))
            {
                renderer.EffectersTick(suspendedOrWorld);
            }
            return;
        }

        if (pawn.InMentalState)
        {
            _activeEffecterHoldersCount = 100;
            renderer.EffectersTick(suspendedOrWorld);
            return;
        }
        if (PawnNeedsEffectersTick(pawn))
        {
            if (_activeEffecterHoldersCount > 0 && pawn.IsHashIntervalTick(15)) _activeEffecterHoldersCount--;
            renderer.EffectersTick(suspendedOrWorld);
        }
    }

    // --- Fast Pawn Held-Item Ticking (Eliminates Thing.DoTick()'s GetChildHolders + 5 ThingOwner.DoTick calls on all pawns!) ---
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetUpdatedHeldCache(Pawn pawn, int ticksGame, out byte normalMask, out byte rareLongMask)
    {
        int hIdx = SlotOf(pawn.thingIDNumber);
        ref PawnHeldTickCache slot = ref HeldTickCache[hIdx];
        int ver = FastStatCache.GetThingVersion(pawn);
        int carryCount = pawn.carryTracker?.innerContainer?.Count ?? 0;
        int invCount = pawn.inventory?.innerContainer?.Count ?? 0;

        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int sv = slot.Version;
            int cc = slot.CarryCount;
            int ic = slot.InvCount;
            int vt = slot.ValidUntilTick;
            byte nm = slot.NormalOrHolderMask;
            byte rlm = slot.RareOrLongMask;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 &&
                pid == pawn.thingIDNumber &&
                sv == ver &&
                cc == carryCount &&
                ic == invCount &&
                FieldAccess.IsTickValid(ticksGame, vt, 60))
            {
                normalMask = nm;
                rareLongMask = rlm;
                return;
            }
        }

        normalMask = 0;
        rareLongMask = 0;
        ClassifyOwner(pawn.apparel?.GetDirectlyHeldThings(), 1, ref normalMask, ref rareLongMask);
        ClassifyOwner(pawn.equipment?.GetDirectlyHeldThings(), 2, ref normalMask, ref rareLongMask);
        ClassifyOwner(pawn.carryTracker?.innerContainer, 4, ref normalMask, ref rareLongMask);
        ClassifyOwner(pawn.inventory?.innerContainer, 8, ref normalMask, ref rareLongMask);

        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = pawn.thingIDNumber;
            slot.Version = ver;
            slot.CarryCount = carryCount;
            slot.InvCount = invCount;
            slot.NormalOrHolderMask = normalMask;
            slot.RareOrLongMask = rareLongMask;
            slot.ValidUntilTick = ticksGame + 60;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
    }

    private static void ClassifyOwner(ThingOwner owner, byte bit, ref byte normalMask, ref byte rareLongMask)
    {
        if (owner == null || owner.dontTickContents || owner.Count == 0) return;
        for (int i = 0; i < owner.Count; i++)
        {
            Thing t = owner[i];
            if (t == null) continue;
            if (t.Destroyed || t.def.tickerType == TickerType.Normal || t is IThingHolder)
            {
                normalMask |= bit;
            }
            else if (t.def.tickerType == TickerType.Rare || t.def.tickerType == TickerType.Long)
            {
                rareLongMask |= bit;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasExtraCompHoldersOrSubclass(Pawn pawn)
    {
        if (_extPawnGetChildHolders || _extThingOwnerDoTick || pawn.GetType() != typeof(Pawn)) return true;
        List<ThingComp> comps = FieldAccess.ThingWithCompsList(pawn);
        if (comps == null) return false;
        for (int i = 0; i < comps.Count; i++)
        {
            if (comps[i] is IThingHolder) return true;
        }
        return false;
    }

    /// <summary>
    /// Verifies instruction-by-instruction that vanilla Pawn.Tick() is a 100% pure no-op on this tick
    /// for an unspawned world pawn (!pawn.Spawned &amp;&amp; !pawn.Dead &amp;&amp; pawn.IsWorldPawn()), avoiding
    /// Pawn.get_Suspended -&gt; WorldPawns.GetSituation scans across all Quests/Factions/Caravans on non-interval ticks!
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanFastSkipUnspawnedWorldPawnTick(Pawn pawn, int ticksGame)
    {
        if (_extPawnTickAnyPatch || FastThingCompPatches.HasExternalThingWithCompsTick || _anyExtPerTickSpecialPatch)
        {
            return false;
        }
        if (pawn.IsHashIntervalTick(250))
        {
            return false;
        }
        if (!FastThingCompPatches.PawnHasNoPerTickComps(pawn, out bool hasGatherComp) || hasGatherComp)
        {
            return false;
        }

        Pawn_HealthTracker health = pawn.health;
        if (health == null) return false;
        List<Hediff> hediffs = health.hediffSet?.hediffs;
        if (hediffs == null) return false;
        int hCount = hediffs.Count;
        if (hCount > 0)
        {
            int slotIdx = SlotOf(pawn.thingIDNumber);
            int ver = FastStatCache.GetThingVersion(pawn);
            if (!TryReadCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, hCount, ticksGame, out bool needsPerTick, out bool hasPureCounter, out _, out _))
            {
                bool needs = false;
                bool pureCounter = false;
                bool anyNon60Interval = false;
                bool anyIntervalCounter = false;
                for (int i = 0; i < hCount; i++)
                {
                    Hediff h = hediffs[i];
                    if (h.ShouldRemove) { needs = true; break; }
                    byte kind = ClassifyHediffPerTick(h);
                    if (kind == 2) { needs = true; break; }
                    if (kind == 1) pureCounter = true;
                    if (!anyNon60Interval)
                    {
                        byte intCls = ClassifyHediffInterval(h);
                        if (intCls == 2) anyNon60Interval = true;
                        else if (intCls == 1) anyIntervalCounter = true;
                    }
                }
                needsPerTick = needs;
                hasPureCounter = !needs && pureCounter;
                WriteCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, hCount, ticksGame + 15, needsPerTick, hasPureCounter, needsInterval: needs || anyNon60Interval, hasIntervalCounter: !needs && !anyNon60Interval && anyIntervalCounter);
            }
            // Pure-counter hediffs (tendTicksLeft / ticksToDisappear) only decrement when !pawn.Suspended;
            // fall back to CallPawnTick so Pawn.Suspended is evaluated normally whenever any counter exists!
            if (needsPerTick || hasPureCounter)
            {
                return false;
            }
        }

        if (pawn.equipment != null)
        {
            List<ThingWithComps> eqs = pawn.equipment.AllEquipmentListForReading;
            int eqCount = eqs.Count;
            if (eqCount == 1)
            {
                ThingWithComps eq0 = eqs[0];
                if (eq0.def.tickerType != TickerType.Normal)
                {
                    CompEquippable ce0 = GetCachedEquippable(pawn, eq0);
                    if (ce0 != null && HasActiveVerb(ce0.verbTracker)) return false;
                }
            }
            else if (eqCount > 1)
            {
                for (int i = 0; i < eqCount; i++)
                {
                    ThingWithComps eq = eqs[i];
                    if (eq.def.tickerType != TickerType.Normal)
                    {
                        CompEquippable ce = eq.TryGetComp<CompEquippable>();
                        if (ce != null && HasActiveVerb(ce.verbTracker)) return false;
                    }
                }
            }
        }

        if (pawn.abilities != null)
        {
            List<Ability> abList = pawn.abilities.AllAbilitiesForReading;
            for (int i = 0; i < abList.Count; i++)
            {
                if (DoesAbilityNeedPerTick(abList[i])) return false;
            }
        }

        if (pawn.inventory != null && FieldAccess.InventoryUnloadEverything(pawn.inventory))
        {
            return false;
        }

        if (ModLister.BiotechInstalled && pawn.genes != null)
        {
            List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(pawn.genes);
            List<Gene> endo = FieldAccess.GeneTrackerEndogenes(pawn.genes);
            if (xeno.Count > 0 || endo.Count > 0)
            {
                GetUpdatedGeneFlags(pawn, ticksGame, xeno, endo, out bool hasTickingGene, out _);
                if (hasTickingGene) return false;
            }
        }

        PawnRenderer renderer = FieldAccess.PawnDrawerField(pawn)?.renderer;
        if (renderer != null)
        {
            // Vanilla Pawn.Tick() passes (suspended || this.IsWorldPawn()) == true to PawnStatusEffecters.EffectersTick,
            // which skips HediffComp_Effecter/CurState scanning and only ticks existing LiveEffecter pairs!
            if (GetRendererEffecterPairs != null)
            {
                System.Collections.IList pairs = GetRendererEffecterPairs(renderer);
                if (pairs != null && pairs.Count > 0) return false;
            }
            else if (PawnNeedsEffectersTick(pawn))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool PawnHasTickableHeldThingThisTick(Pawn pawn, int ticksGame)
    {
        if (ThingOwnerUtility.ContentsSuspended(pawn)) return false;
        if (HasExtraCompHoldersOrSubclass(pawn)) return true;
        GetUpdatedHeldCache(pawn, ticksGame, out byte normalMask, out byte rm);
        if (normalMask != 0) return true;
        if (rm == 0) return false;

        if ((rm & 8) != 0 && OwnerNeedsRareOrLongTickNow(pawn.inventory?.innerContainer)) return true;
        if ((rm & 4) != 0 && OwnerNeedsRareOrLongTickNow(pawn.carryTracker?.innerContainer)) return true;
        if ((rm & 1) != 0 && OwnerNeedsRareOrLongTickNow(pawn.apparel?.GetDirectlyHeldThings())) return true;
        if ((rm & 2) != 0 && OwnerNeedsRareOrLongTickNow(pawn.equipment?.GetDirectlyHeldThings())) return true;
        return false;
    }

    private static bool OwnerNeedsRareOrLongTickNow(ThingOwner owner)
    {
        if (owner == null) return false;
        for (int i = 0; i < owner.Count; i++)
        {
            Thing t = owner[i];
            if (t == null) continue;
            if (t.Destroyed) return true;
            TickerType tt = t.def.tickerType;
            if (tt == TickerType.Rare && t.IsHashIntervalTick(250)) return true;
            if (tt == TickerType.Long && t.IsHashIntervalTick(2000)) return true;
        }
        return false;
    }

    internal static void TickPawnHoldersFast(Pawn pawn, int ticksGame)
    {
        if (pawn.Destroyed || ThingOwnerUtility.ContentsSuspended(pawn)) return;
        if (HasExtraCompHoldersOrSubclass(pawn))
        {
            if (pawn is IThingHolderTickable tickable && !tickable.ShouldTickContents) return;
            // Exact vanilla Thing.DoTick() holder pass: tick each direct/child holder ONCE (owner.DoTick() already recurses into nested IThingHolder things!).
            List<IThingHolder> holders = new List<IThingHolder>(8);
            holders.Add(pawn);
            ((IThingHolder)pawn).GetChildHolders(holders);
            for (int i = 0; i < holders.Count; i++)
            {
                IThingHolder h = holders[i];
                if (h == null) continue;
                ThingOwner owner = h.GetDirectlyHeldThings();
                if (owner != null)
                {
                    owner.DoTick();
                    if (pawn.Destroyed) return;
                }
            }
            return;
        }
        GetUpdatedHeldCache(pawn, ticksGame, out byte normalMask, out byte rareLongMask);
        byte allMask = (byte)(normalMask | rareLongMask);
        if (allMask == 0) return;

        // Tick in exact vanilla GetChildHolders order: inventory, carryTracker, equipment, apparel
        if ((allMask & 8) != 0) TickOwnerSelective(pawn.inventory?.innerContainer, (normalMask & 8) != 0);
        if (pawn.Destroyed) return;
        if ((allMask & 4) != 0) TickOwnerSelective(pawn.carryTracker?.innerContainer, (normalMask & 4) != 0);
        if (pawn.Destroyed) return;
        if ((allMask & 2) != 0) TickOwnerSelective(pawn.equipment?.GetDirectlyHeldThings(), (normalMask & 2) != 0);
        if (pawn.Destroyed) return;
        if ((allMask & 1) != 0) TickOwnerSelective(pawn.apparel?.GetDirectlyHeldThings(), (normalMask & 1) != 0);
    }

    private static void TickOwnerSelective(ThingOwner owner, bool hasNormalOrHolder)
    {
        if (owner == null || owner.dontTickContents) return;
        int count = owner.Count;
        if (count == 0) return;

        bool removeIfDestroyed = owner.removeContentsIfDestroyed;
        for (int i = count - 1; i >= 0; i--)
        {
            if (i >= owner.Count) continue;
            Thing at = owner[i];
            if (at == null) continue;
            if (at.Destroyed)
            {
                if (removeIfDestroyed) owner.Remove(at);
                continue;
            }
            TickerType tt = at.def.tickerType;
            if (tt == TickerType.Never && (!hasNormalOrHolder || at is not IThingHolder))
            {
                continue;
            }
            if (!hasNormalOrHolder)
            {
                if (tt == TickerType.Rare && !at.IsHashIntervalTick(250)) continue;
                if (tt == TickerType.Long && !at.IsHashIntervalTick(2000)) continue;
            }
            at.DoTick();
            if (at.Destroyed && removeIfDestroyed)
            {
                owner.Remove(at);
            }
        }
    }

    internal static bool HasExternalPerTickSpecialPatch => _anyExtPerTickSpecialPatch;

    internal static bool PawnHasNoPerTickSpecials(
        Pawn pawn,
        bool isMoving,
        int ticksGame,
        out byte workerSpecialsMask,
        bool alreadyCheckedPerTickComps = false,
        bool precomputedHasGatherComp = false)
    {
        workerSpecialsMask = 0;
        if (_anyExtPerTickSpecialPatch) return false;

        // 0. Per-tick ThingComps on the Pawn itself + Stun adaptation + active status effecters
        bool hasGatherComp;
        if (alreadyCheckedPerTickComps)
        {
            hasGatherComp = precomputedHasGatherComp;
        }
        else if (!FastThingCompPatches.PawnHasNoPerTickComps(pawn, out hasGatherComp))
        {
            return false;
        }
        if (hasGatherComp) workerSpecialsMask |= 2;
        if (pawn.stances?.stunner != null && FieldAccess.StunAdaptationTicksLeft(pawn.stances.stunner).Count > 0) return false;
        if (PawnNeedsEffectersTick(pawn)) return false;

        // 1. Verbs & equipment bursts/effecters
        if (pawn.verbTracker != null && HasActiveVerb(pawn.verbTracker)) return false;
        if (pawn.natives?.verbTracker != null && HasActiveVerb(pawn.natives.verbTracker)) return false;
        if (pawn.equipment != null)
        {
            List<ThingWithComps> eqs = pawn.equipment.AllEquipmentListForReading;
            int eqCount = eqs.Count;
            if (eqCount == 1)
            {
                CompEquippable ce0 = GetCachedEquippable(pawn, eqs[0]);
                if (ce0 != null && HasActiveVerb(ce0.verbTracker)) return false;
            }
            else
            {
                for (int i = 0; i < eqCount; i++)
                {
                    CompEquippable ce = eqs[i].TryGetComp<CompEquippable>();
                    if (ce != null && HasActiveVerb(ce.verbTracker)) return false;
                }
            }
        }

        // 2. Per-tick hediffs or pending removals (uses CleanHealthCache; pure countdown comps run on worker cores!)
        int slotIdx = SlotOf(pawn.thingIDNumber);
        int ver = FastStatCache.GetThingVersion(pawn);
        List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
        int hCount = hediffs.Count;
        if (hCount > 0)
        {
            if (!TryReadCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, hCount, ticksGame, out bool needsPerTick, out bool hasPureCounter, out _, out _))
            {
                bool needs = false;
                bool pureCounter = false;
                bool anyNon60Interval = false;
                bool anyIntervalCounter = false;
                for (int i = 0; i < hCount; i++)
                {
                    Hediff h = hediffs[i];
                    if (h.ShouldRemove) { needs = true; break; }
                    byte kind = ClassifyHediffPerTick(h);
                    if (kind == 2) { needs = true; break; }
                    if (kind == 1) pureCounter = true;
                    if (!anyNon60Interval)
                    {
                        byte intCls = ClassifyHediffInterval(h);
                        if (intCls == 2) anyNon60Interval = true;
                        else if (intCls == 1) anyIntervalCounter = true;
                    }
                }
                needsPerTick = needs;
                hasPureCounter = !needs && pureCounter;
                WriteCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, hCount, ticksGame + 15, needsPerTick, hasPureCounter, needsInterval: needs || anyNon60Interval, hasIntervalCounter: !needs && !anyNon60Interval && anyIntervalCounter);
            }
            if (needsPerTick) return false;
            if (hasPureCounter) workerSpecialsMask |= 1;
        }

        // 3. Per-tick genes
        if (ModLister.BiotechInstalled && pawn.genes != null)
        {
            List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(pawn.genes);
            List<Gene> endo = FieldAccess.GeneTrackerEndogenes(pawn.genes);
            if (xeno.Count > 0 || endo.Count > 0)
            {
                GetUpdatedGeneFlags(pawn, ticksGame, xeno, endo, out bool hasTickingGene, out _);
                if (hasTickingGene) return false;
            }
        }

        // Note: Held tickable items (ShieldBelt, Smokepop, pocket meals) are decoupled via NeedsHoldersCommit in PostCommit!

        // 4. Abilities: check active casting, warmup effecters, expiration tick of cooldown, or custom per-tick AbilityComps
        if (pawn.abilities != null)
        {
            List<Ability> abList = pawn.abilities.AllAbilitiesForReading;
            for (int i = 0; i < abList.Count; i++)
            {
                if (DoesAbilityNeedPerTick(abList[i])) return false;
            }
        }

        // 5. Roping, flight, mutant verbs, inventory unload, race sustainers
        if (pawn.roping != null && (pawn.roping.IsRoped || pawn.roping.HasAnyRope)) return false;
        if (pawn.flight != null &&
            (_extFlightTick ||
             pawn.Flying ||
             FieldAccess.FlightCooldownTicks(pawn.flight) > 0 ||
             FieldAccess.FlightPlaying(pawn.flight) != null ||
             (pawn.CurJob != null && pawn.CurJob.flying))) return false;
        if (pawn.mutant?.verbTracker != null && HasActiveVerb(pawn.mutant.verbTracker)) return false;
        if (pawn.inventory != null && FieldAccess.InventoryUnloadEverything(pawn.inventory)) return false;

        if (pawn.RaceProps.soundAmbience != null || FieldAccess.PawnSustainerAmbient(pawn) != null) return false;
        if ((isMoving && pawn.RaceProps.soundMoving != null) || FieldAccess.PawnSustainerMoving(pawn) != null) return false;

        return true;
    }

    internal static bool DiagHasActiveVerb(VerbTracker vt) => HasActiveVerb(vt);

    private static bool HasActiveVerb(VerbTracker vt)
    {
        List<Verb> verbs = FieldAccess.VerbTrackerVerbs(vt);
        if (verbs == null || verbs.Count == 0) return false;
        if (_extVerbsTick) return true;
        for (int i = 0; i < verbs.Count; i++)
        {
            Verb v = verbs[i];
            if (v != null &&
                (FieldAccess.VerbStateField(v) == VerbState.Bursting ||
                 FieldAccess.VerbMaintainedEffecters(v).Count > 0 ||
                 DoesVerbOverrideTick(v)))
            {
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AbilitiesTickInline(Pawn_AbilityTracker tracker)
    {
        List<Ability> abList = tracker.AllAbilitiesForReading;
        int count = abList.Count;
        for (int i = 0; i < count; i++)
        {
            Ability ab = abList[i];
            if (DoesAbilityNeedPerTick(ab))
            {
                ab.AbilityTick();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DoesAbilityNeedPerTick(Ability ab)
    {
        if (ab == null) return false;
        if (ab.Casting || FieldAccess.AbilityWasCastingPrev(ab) || FieldAccess.AbilityWarmupEffecter(ab) != null) return true;
        if (FieldAccess.AbilityInCooldown(ab) && ab.CooldownTicksRemaining == 0) return true;
        if (FieldAccess.AbilityMaintainedEffecters(ab).Count > 0) return true;
        if (ab.VerbTracker != null && HasActiveVerb(ab.VerbTracker)) return true;

        Type at = ab.GetType();
        if (at != typeof(Ability))
        {
            bool overrides = AbilityOverridesTick.GetOrAdd(at, static type =>
            {
                MethodInfo m = type.GetMethod(nameof(Ability.AbilityTick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                return m != null && m.DeclaringType != typeof(Ability);
            });
            if (overrides) return true;
        }

        List<AbilityComp> comps = ab.comps;
        if (comps != null)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                Type ct = comps[i].GetType();
                bool compTicks = AbilityCompOverridesTick.GetOrAdd(ct, static type =>
                {
                    MethodInfo m = type.GetMethod(nameof(AbilityComp.CompTick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    return m != null && m.DeclaringType != typeof(AbilityComp);
                });
                if (compTicks) return true;
            }
        }
        return false;
    }

    // --- Harmony Prefixes for Non-Pawn Callers ---
    public static bool ThingOwnerDoTickPrefix(ThingOwner __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extThingOwnerDoTick) return true;
        if (__instance.dontTickContents) return false;
        int count = __instance.Count;
        if (count == 0) return false;

        bool removeIfDestroyed = __instance.removeContentsIfDestroyed;
        for (int i = count - 1; i >= 0; i--)
        {
            if (i >= __instance.Count) continue;
            Thing at = __instance[i];
            if (at == null) continue;
            if (at.Destroyed)
            {
                if (removeIfDestroyed) __instance.Remove(at);
                continue;
            }
            TickerType tt = at.def.tickerType;
            if (tt != TickerType.Never || at is IThingHolder)
            {
                if (tt == TickerType.Rare && at is not IThingHolder && !at.Spawned && !at.IsHashIntervalTick(250)) continue;
                if (tt == TickerType.Long && at is not IThingHolder && !at.Spawned && !at.IsHashIntervalTick(2000)) continue;
                at.DoTick();
                if (at.Destroyed && removeIfDestroyed)
                {
                    __instance.Remove(at);
                }
            }
        }
        return false;
    }

    public static bool VerbsTickPrefix(VerbTracker __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extVerbsTick) return true;
        VerbsTickInline(__instance);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DoesGeneOverrideTick(Gene g)
    {
        Type t = g.GetType();
        if (t == typeof(Gene)) return false;
        return GeneOverridesTick.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(Gene.Tick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return m != null && m.DeclaringType != typeof(Gene);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DoesGeneNeedTickInterval(Gene g)
    {
        if (g.def.mentalBreakMtbDays > 0f && g.def.mentalBreakDef != null) return true;
        Type t = g.GetType();
        if (t == typeof(Gene)) return false;
        return GeneOverridesTickInterval.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(Gene.TickInterval), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            return m != null && m.DeclaringType != typeof(Gene);
        });
    }

    /// <summary>
    /// Returns 0 = no per-tick work, 1 = pure integer countdown only (safe for worker / inline decrement), 2 = full main-thread Tick/PostTick required.
    /// </summary>
    private static byte ClassifyHediffPerTick(Hediff h)
    {
        if (h is HediffWithComps hwc)
        {
            Type ht = hwc.GetType();
            if (ht != typeof(HediffWithComps) && ht != typeof(Hediff_Injury) && ht != typeof(Hediff_MissingPart) && ht != typeof(Hediff_Implant) && ht != typeof(Hediff_AddedPart))
            {
                if (CheckHediffTypeOverrides(ht)) return 2;
            }
            List<HediffComp> comps = hwc.comps;
            byte result = 0;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    HediffComp comp = comps[i];
                    if (comp is HediffComp_TendDuration td)
                    {
                        if (td.tendTicksLeft <= 0 || td.TProps.TendIsPermanent) continue;
                        if (td.GetType() == typeof(HediffComp_TendDuration) && td.tendTicksLeft > 20)
                        {
                            result = 1;
                            continue;
                        }
                        return 2;
                    }
                    if (comp is HediffComp_Disappears dis)
                    {
                        if (dis.GetType() == typeof(HediffComp_Disappears) && dis.Props.requiredMentalState == null && dis.ticksToDisappear > 20)
                        {
                            result = 1;
                            continue;
                        }
                        return 2;
                    }
                    Type ct = comp.GetType();
                    bool compTicks = HediffCompOverridesPostTick.GetOrAdd(ct, static type =>
                    {
                        MethodInfo m = type.GetMethod(nameof(HediffComp.CompPostTick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        return m != null && m.DeclaringType != typeof(HediffComp);
                    });
                    if (compTicks) return 2;
                }
            }
            return result;
        }

        Type t = h.GetType();
        if (t == typeof(Hediff) || t == typeof(Hediff_Injury) || t == typeof(Hediff_MissingPart) || t == typeof(Hediff_Implant) || t == typeof(Hediff_AddedPart))
        {
            return 0;
        }
        return CheckHediffTypeOverrides(t) ? (byte)2 : (byte)0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void TickPureCounterHediffsInline(List<Hediff> hediffs)
    {
        int n = hediffs.Count;
        for (int i = 0; i < n; i++)
        {
            if (hediffs[i] is not HediffWithComps hwc) continue;
            List<HediffComp> comps = hwc.comps;
            if (comps == null) continue;
            for (int j = 0; j < comps.Count; j++)
            {
                HediffComp c = comps[j];
                if (c is HediffComp_Disappears dis)
                {
                    dis.ticksToDisappear--;
                }
                else if (c is HediffComp_TendDuration td && td.tendTicksLeft > 0 && !td.TProps.TendIsPermanent)
                {
                    td.tendTicksLeft--;
                }
            }
        }
    }

    private static bool CheckHediffTypeOverrides(Type t)
    {
        return HediffOverridesTick.GetOrAdd(t, static type =>
        {
            MethodInfo m1 = type.GetMethod(nameof(Hediff.Tick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (m1 != null && m1.DeclaringType != typeof(Hediff)) return true;
            MethodInfo m2 = type.GetMethod(nameof(Hediff.PostTick), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return m2 != null && m2.DeclaringType != typeof(Hediff) && m2.DeclaringType != typeof(HediffWithComps);
        });
    }

    /// <summary>
    /// Returns 0 = pure ageTicks += delta, 1 = ageTicks += delta + HediffComp_Infecter countdown (ticksUntilInfect &gt; 30), 2 = full HealthTickInterval required.
    /// </summary>
    internal static byte ClassifyHediffInterval(Hediff h)
    {
        HediffDef def = h.def;
        if (def.PossibleToDevelopImmunityNaturally() ||
            def.taleOnVisible != null ||
            (def.hediffGivers != null && def.hediffGivers.Count > 0))
        {
            return 2;
        }
        HediffStage stage = h.CurStage;
        if (stage != null &&
            (stage.makeImmuneTo != null ||
             (stage.hediffGivers != null && stage.hediffGivers.Count > 0) ||
             (stage.mentalStateGivers != null && stage.mentalStateGivers.Count > 0) ||
             stage.mentalBreakMtbDays > 0f ||
             stage.vomitMtbDays > 0f ||
             stage.forgetMemoryThoughtMtbDays > 0f ||
             stage.deathMtbDays > 0f ||
             stage.tale != null ||
             stage.destroyPart))
        {
            return 2;
        }

        Type ht = h.GetType();
        if (ht == typeof(Hediff_Injury))
        {
            // Preserve exact BleedingStoppedDueToAge (90,000..180,000 ticks) Notify_HediffChanged transition!
            if (h.ageTicks >= 89800 && h.ageTicks < 180000) return 2;
        }
        else if (ht == typeof(Hediff_MissingPart))
        {
            // CRITICAL-3: Preserve exact Hediff_MissingPart TicksAfterNoLongerFreshPassed (90,000 ticks) Notify_HediffChanged transition!
            if (h.ageTicks >= 89800 && h.ageTicks <= 90000) return 2;
        }
        else if (ht != typeof(Hediff) && ht != typeof(HediffWithComps) && ht != typeof(Hediff_Implant) && ht != typeof(Hediff_AddedPart))
        {
            bool overridesInterval = HediffOverridesTickInterval.GetOrAdd(ht, static type =>
            {
                MethodInfo m1 = type.GetMethod(nameof(Hediff.TickInterval), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                if (m1 != null && m1.DeclaringType != typeof(Hediff)) return true;
                MethodInfo m2 = type.GetMethod(nameof(Hediff.PostTickInterval), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                return m2 != null && m2.DeclaringType != typeof(Hediff) && m2.DeclaringType != typeof(HediffWithComps);
            });
            if (overridesInterval) return 2;
        }

        byte result = 0;
        if (h is HediffWithComps hwc && hwc.comps != null)
        {
            List<HediffComp> comps = hwc.comps;
            for (int i = 0; i < comps.Count; i++)
            {
                HediffComp comp = comps[i];
                if (comp is HediffComp_Infecter inf && comp.GetType() == typeof(HediffComp_Infecter))
                {
                    int t = FieldAccess.InfecterTicksUntil(inf);
                    if (t <= 0) continue; // -2/-3/-4: pure no-op
                    if (t > 30) { result = 1; continue; } // safe countdown across 15-tick TTL window
                    return 2;
                }
                if (comp is HediffComp_TendDuration td && comp.GetType() == typeof(HediffComp_TendDuration))
                {
                    // HediffComp_TendDuration only modifies severity on 200-tick intervals when IsTended && severityPerDayTended != 0
                    if (!td.IsTended || td.TProps.severityPerDayTended == 0f) continue;
                    return 2;
                }
                Type ct = comp.GetType();
                bool compInterval = HediffCompOverridesPostTickInterval.GetOrAdd(ct, static type =>
                {
                    MethodInfo m = type.GetMethod(nameof(HediffComp.CompPostTickInterval), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    return m != null && m.DeclaringType != typeof(HediffComp);
                });
                if (compInterval) return 2;
            }
        }
        return result;
    }

    // --- CombinedDisabledWorkTags Cache ---
    public static bool CombinedDisabledWorkTagsPrefix(Pawn __instance, ref WorkTags __result, ref bool __state)
    {
        __state = false;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extCombinedDisabledWorkTags || __instance == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        int slotIdx = SlotOf(__instance.thingIDNumber);
        ref WorkTagCacheSlot slot = ref WorkTagsCache[slotIdx];
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int ep = slot.Epoch;
            int vt = slot.ValidUntilTick;
            WorkTags tags = slot.Tags;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 &&
                pid == __instance.thingIDNumber &&
                ep == Volatile.Read(ref _workTagsEpoch) &&
                FieldAccess.IsTickValid(ticksGame, vt, 60))
            {
                __result = tags;
                return false;
            }
        }
        __state = true;
        return true;
    }

    public static void CombinedDisabledWorkTagsPostfix(Pawn __instance, WorkTags __result, bool __state)
    {
        if (!__state || __instance == null) return;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return;
        int slotIdx = SlotOf(__instance.thingIDNumber);
        ref WorkTagCacheSlot slot = ref WorkTagsCache[slotIdx];
        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = __instance.thingIDNumber;
            slot.Epoch = Volatile.Read(ref _workTagsEpoch);
            slot.Tags = __result;
            slot.ValidUntilTick = ticksGame + 60;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
    }

    // --- Pawn_JobTracker.FinalizeTick Fast-Path ---
    public static bool JobTrackerFinalizeTickPrefix(Pawn_JobTracker __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extJobTrackerFinalizeTick) return true;
        int given = FieldAccess.JobsGivenThisTick(__instance);
        if (given != 0) return true;

        List<int> recent = FieldAccess.JobsGivenRecentTicks(__instance);
        ref int lastTick = ref FieldAccess.JobTrackerLastTickFinalized(__instance);
        int now = GenTicks.TicksGame;
        int delta = now - lastTick;
        if (delta >= 10)
        {
            recent.Clear();
            FieldAccess.JobsGivenRecentTicksTextual(__instance).Clear();
            lastTick = now;
            return false;
        }
        if (recent.Count == 0)
        {
            lastTick = now;
            return false;
        }
        return true;
    }

    // --- TotalMoodOffset Single-Pass ---
    public static bool TotalMoodOffsetPrefix(ThoughtHandler __instance, ref float __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extTotalMoodTranspiler || __instance == null)
        {
            return true;
        }

        bool reentrant = _tInTotalMoodOffset;
        _tInTotalMoodOffset = true;
        List<Thought> all = reentrant ? new List<Thought>(32) : (_tAllMoodThoughts ??= new List<Thought>(32));
        try
        {
            __instance.GetAllMoodThoughts(all);
            int n = all.Count;
            if (n == 0)
            {
                __result = 0f;
                return false;
            }

            float[] offsets;
            bool[] consumed;
            if (reentrant)
            {
                offsets = new float[n];
                consumed = new bool[n];
            }
            else
            {
                offsets = _tMoodOffsets;
                consumed = _tMoodConsumed;
                if (offsets == null || offsets.Length < n)
                {
                    offsets = _tMoodOffsets = new float[Math.Max(n * 2, 64)];
                    consumed = _tMoodConsumed = new bool[Math.Max(n * 2, 64)];
                }
                else
                {
                    Array.Clear(consumed, 0, n);
                }
            }

            for (int i = 0; i < n; i++)
            {
                offsets[i] = all[i].MoodOffset();
            }

            float total = 0f;
            for (int i = 0; i < n; i++)
            {
                if (consumed[i]) continue;
                Thought groupRep = all[i];
                consumed[i] = true;

                float sumOffsets = offsets[i];
                float curMult = 1f;
                float sumMult = 1f;
                float stackFactor = groupRep.def.stackedEffectMultiplier;
                int groupCount = 1;

                for (int j = i + 1; j < n; j++)
                {
                    if (!consumed[j] && all[j].GroupsWith(groupRep))
                    {
                        consumed[j] = true;
                        sumOffsets += offsets[j];
                        curMult *= stackFactor;
                        sumMult += curMult;
                        groupCount++;
                    }
                }

                total += (sumOffsets / groupCount) * sumMult;
            }

            __result = total;
            return false;
        }
        finally
        {
            all.Clear();
            if (!reentrant) _tInTotalMoodOffset = false;
        }
    }

    // --- SituationalThoughtHandler Parallel Pre-Pass + O(N) Commit ---
    // Gate 1: Strict vetted allowlist of pure vanilla pawn-local ThoughtWorker concrete types.
    // Any modded, social, relations, room-stat, wealth/expectation, quest, or unknown/future DLC worker
    // defaults to mainOnly = true. Every allowlisted type MUST ALSO pass Gate 2 (WorkerThreadSafetyAuditor IL graph audit).
    private static readonly HashSet<Type> VettedWorkerSafeThoughtWorkers = new()
    {
        // Needs (pure reads of pawn.needs.*)
        typeof(ThoughtWorker_NeedFood),
        typeof(ThoughtWorker_NeedRest),
        typeof(ThoughtWorker_NeedJoy),
        typeof(ThoughtWorker_NeedComfort),
        typeof(ThoughtWorker_NeedBeauty),
        typeof(ThoughtWorker_NeedRoomSize),
        typeof(ThoughtWorker_NeedOutdoors),
        typeof(ThoughtWorker_NeedIndoors),
        typeof(ThoughtWorker_NeedLearning),
        typeof(ThoughtWorker_NeedPlay),
        // Apparel & Equipment (pure reads of pawn.apparel / pawn.equipment)
        typeof(ThoughtWorker_DeadMansApparel),
        typeof(ThoughtWorker_DreadLeatherApparel),
        typeof(ThoughtWorker_HumanLeatherApparel),
        typeof(ThoughtWorker_ApparelDamaged),
        typeof(ThoughtWorker_WrongApparelGender),
        typeof(ThoughtWorker_NudistNude),
        typeof(ThoughtWorker_PsychologicallyNude),
        typeof(ThoughtWorker_MasochistWearingCollar),
        typeof(ThoughtWorker_MasochistWearingBodyStrap),
        typeof(ThoughtWorker_WearingColor_Favorite),
        typeof(ThoughtWorker_WearingColor_Ideo),
        typeof(ThoughtWorker_IsCarryingRangedWeapon),
        typeof(ThoughtWorker_IsCarryingIncendiaryWeapon),
        typeof(ThoughtWorker_WeaponTrait),
        typeof(ThoughtWorker_WeaponTraitBonded),
        typeof(ThoughtWorker_WeaponTraitKillNeed),
        // Health, Hediffs, Pain, Drugs, Genes, Skills, State (pure reads of pawn.*)
        typeof(ThoughtWorker_Sick),
        typeof(ThoughtWorker_Hediff),
        typeof(ThoughtWorker_HediffThoughtRandom),
        typeof(ThoughtWorker_MissingTongue),
        typeof(ThoughtWorker_HasAddedBodyPart),
        typeof(ThoughtWorker_MentalState),
        typeof(ThoughtWorker_DrugDesireSatisfied),
        typeof(ThoughtWorker_DrugDesireUnsatisfied),
        typeof(ThoughtWorker_AlwaysActive),
        typeof(ThoughtWorker_KillThirst),
        typeof(ThoughtWorker_GeneticChemicalDependency),
        typeof(ThoughtWorker_DeathrestExhaustion),
        typeof(ThoughtWorker_ChildlikePositivity),
        typeof(ThoughtWorker_PregnancyAttitude),
        typeof(ThoughtWorker_LoveReading),
        typeof(ThoughtWorker_SkillBookPassion),
        typeof(ThoughtWorker_ReadingTome),
        typeof(ThoughtWorker_NeedNeuralSupercharge),
        typeof(ThoughtWorker_AgeReversalDemanded),
        // Local light / indoors / gas / game conditions (non-mutating reads; Cold/Hot & NightOwl excluded due to GenAdjFast/GravshipUtility static scratch lists)
        typeof(ThoughtWorker_Dark),
        typeof(ThoughtWorker_InSunlight),
        typeof(ThoughtWorker_IsIndoorsForUndergrounder),
        typeof(ThoughtWorker_IsUndergroundForUndergrounder),
        typeof(ThoughtWorker_IsOutdoorsForUndergrounder),
        typeof(ThoughtWorker_RotStink),
        typeof(ThoughtWorker_RotStinkLingering),
        typeof(ThoughtWorker_DeadlifeDust),
        typeof(ThoughtWorker_NoxiousHaze),
        typeof(ThoughtWorker_ToxicFallout),
        typeof(ThoughtWorker_GameCondition),
        typeof(ThoughtWorker_Aurora),
        typeof(ThoughtWorker_PsychicDrone),
        typeof(ThoughtWorker_HateChantDrone),
        // Pure pawn-local Precept workers (no colony/social/relations/expectation/GenTemperature scans)
        typeof(ThoughtWorker_Precept_Pain),
        typeof(ThoughtWorker_Precept_HumanLeatherApparel),
        typeof(ThoughtWorker_Precept_AnyBodyPartButHairOrFaceCovered),
        typeof(ThoughtWorker_Precept_FaceCovered),
        typeof(ThoughtWorker_Precept_GroinUncovered),
        typeof(ThoughtWorker_Precept_GroinOrChestUncovered),
        typeof(ThoughtWorker_Precept_GroinChestOrHairUncovered),
        typeof(ThoughtWorker_Precept_GroinChestHairOrFaceUncovered),
        typeof(ThoughtWorker_Precept_HasProsthetic_Count),
        typeof(ThoughtWorker_Precept_HasProsthetic),
        typeof(ThoughtWorker_Precept_HasNoProsthetic),
        typeof(ThoughtWorker_Precept_WearingDesiredApparel),
        typeof(ThoughtWorker_Precept_WieldingNobleOrDespisedWeapon),
        typeof(ThoughtWorker_Precept_Blind),
        typeof(ThoughtWorker_Precept_HalfBlind),
        typeof(ThoughtWorker_Precept_ArtificialBlind),
        typeof(ThoughtWorker_Precept_NonBlind),
        typeof(ThoughtWorker_Precept_IsBloodfeeder),
        typeof(ThoughtWorker_Precept_AlwaysActive),
        typeof(ThoughtWorker_Precept_NonImhumanized),
        typeof(ThoughtWorker_Precept_SlabBed_Preferred),
        typeof(ThoughtWorker_Precept_Skullspike),
        typeof(ThoughtWorker_Precept_Darklight),
        typeof(ThoughtWorker_Precept_Eclipse),
        typeof(ThoughtWorker_StyleDominance),
        typeof(ThoughtWorker_Precept_NoRecentExecution),
        typeof(ThoughtWorker_Precept_NoRecentHumanMeat),
        typeof(ThoughtWorker_Precept_RecentConquest),
        typeof(ThoughtWorker_Precept_NoPsychicRituals),
        typeof(ThoughtWorker_Precept_ResettledRecently),
        typeof(ThoughtWorker_Precept_NoFish)
    };

    private static readonly HashSet<Type> MultiFloorUnsafeThoughtWorkers = new()
    {
        typeof(ThoughtWorker_NeedBeauty),
        typeof(ThoughtWorker_NeedRoomSize),
        typeof(ThoughtWorker_NeedOutdoors),
        typeof(ThoughtWorker_NeedIndoors),
        typeof(ThoughtWorker_Dark),
        typeof(ThoughtWorker_InSunlight),
        typeof(ThoughtWorker_Aurora),
        typeof(ThoughtWorker_IsIndoorsForUndergrounder),
        typeof(ThoughtWorker_IsUndergroundForUndergrounder),
        typeof(ThoughtWorker_IsOutdoorsForUndergrounder),
        typeof(ThoughtWorker_RotStink),
        typeof(ThoughtWorker_RotStinkLingering),
        typeof(ThoughtWorker_DeadlifeDust),
        typeof(ThoughtWorker_NoxiousHaze),
        typeof(ThoughtWorker_ToxicFallout),
        typeof(ThoughtWorker_StyleDominance),
        typeof(ThoughtWorker_Precept_Darklight),
        typeof(ThoughtWorker_Precept_Eclipse),
        typeof(ThoughtWorker_Precept_Skullspike)
    };

    private static byte[] _thoughtWorkerDeferStreak;

    internal static bool IsThoughtDefAllowedOnWorker(ThoughtDef def)
    {
        if (def == null) return false;
        EnsureThoughtMetadataInitialized();
        bool[] mainOnly = _thoughtRequiresMainThread;
        int idx = def.index;
        return mainOnly != null && (uint)idx < (uint)mainOnly.Length && !Volatile.Read(ref mainOnly[idx]);
    }

    public static void EnsureThoughtMetadataInitialized()
    {
        if (_thoughtMetaInitialized) return;
        lock (ThoughtMetaLock)
        {
            if (_thoughtMetaInitialized) return;
            Assembly vanillaAsm = typeof(ThoughtWorker).Assembly;
            bool baseCurrentStatePatched =
                ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThoughtWorker), nameof(ThoughtWorker.CurrentState), new[] { typeof(Pawn) })) ||
                ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(ThoughtWorker), "PostProcessState", new[] { typeof(ThoughtState), typeof(Pawn) }));
            bool preceptCurrentStatePatched = ModCompatibility.HasExternalHarmonyPatch(
                AccessTools.Method(typeof(ThoughtWorker_Precept), "CurrentStateInternal", new[] { typeof(Pawn) }));
            List<ThoughtDef> allDefs = DefDatabase<ThoughtDef>.AllDefsListForReading;
            int maxIdx = 0;
            for (int i = 0; i < allDefs.Count; i++)
            {
                if (allDefs[i].index > maxIdx) maxIdx = allDefs[i].index;
            }
            bool[] needsLock = new bool[maxIdx + 16];
            bool[] mainOnly = new bool[maxIdx + 16];
            // Safe-by-default: EVERY thought def starts as mainOnly = true and is only enabled on workers
            // if it passes BOTH Gate 1 (strict vetted vanilla allowlist) AND Gate 2 (recursive IL call-graph audit)!
            Array.Fill(mainOnly, true);

            bool multiFloor = ModCompatibility.MultiFloorSingleMapActive;
            for (int i = 0; i < allDefs.Count; i++)
            {
                ThoughtDef d = allDefs[i];
                if (d == null || d.index < 0 || d.index >= needsLock.Length || d.Worker == null || d.IsSocial)
                {
                    continue;
                }

                Type wt = d.Worker.GetType();
                if (wt.Assembly != vanillaAsm) continue;
                if (!VettedWorkerSafeThoughtWorkers.Contains(wt)) continue;
                if (multiFloor && MultiFloorUnsafeThoughtWorkers.Contains(wt)) continue;

                MethodInfo mCurState = AccessTools.Method(wt, nameof(ThoughtWorker.CurrentState), new[] { typeof(Pawn) });
                MethodInfo mPostProc = AccessTools.Method(wt, "PostProcessState", new[] { typeof(ThoughtState), typeof(Pawn) });
                MethodInfo mCurInternal = AccessTools.Method(wt, "CurrentStateInternal", new[] { typeof(Pawn) });
                MethodInfo mShouldHave = typeof(ThoughtWorker_Precept).IsAssignableFrom(wt)
                    ? AccessTools.Method(wt, "ShouldHaveThought", new[] { typeof(Pawn) })
                    : null;
                bool extPatched = baseCurrentStatePatched ||
                                  (mShouldHave != null && preceptCurrentStatePatched) ||
                                  ModCompatibility.HasExternalHarmonyPatch(mCurState) ||
                                  ModCompatibility.HasExternalHarmonyPatch(mPostProc) ||
                                  ModCompatibility.HasExternalHarmonyPatch(mCurInternal) ||
                                  ModCompatibility.HasExternalHarmonyPatch(mShouldHave);
                if (extPatched) continue;

                if (FastStatCache.HasMutableStaticCollection(wt)) continue;
                if (!WorkerThreadSafetyAuditor.IsThoughtWorkerGraphSafe(wt, out _))
                {
                    continue;
                }

                mainOnly[d.index] = false;
            }
            _thoughtWorkerNeedsLock = needsLock;
            _thoughtRequiresMainThread = mainOnly;
            _thoughtWorkerDeferStreak = new byte[maxIdx + 16];
            _thoughtMetaInitialized = true;
        }
    }

    internal static void EnsureWorkerPreEvalCapacity(int count)
    {
        if (_workerPreEvalSlots.Length < count)
        {
            Array.Resize(ref _workerPreEvalSlots, Math.Max(count * 2, 1024));
        }
    }

    internal static void PublishWorkerPreEvalThoughts(int count, int ticksGame)
    {
        PreEvalThoughtsSlot[] src = _workerPreEvalSlots;
        int limit = Math.Min(count, src.Length);
        ushort curEpoch = FastStatCache.GlobalEpoch;
        for (int i = 0; i < limit; i++)
        {
            ref PreEvalThoughtsSlot wSlot = ref src[i];
            if (wSlot.ValidTick == ticksGame && wSlot.PawnId != 0 && wSlot.Epoch == curEpoch)
            {
                PreEvalThoughtsCache[SlotOf(wSlot.PawnId)] = wSlot;
                wSlot.PawnId = 0;
                wSlot.ValidTick = -1;
            }
        }
    }

    internal static void PreEvaluateThoughtsOnWorker(Pawn pawn, int ticksGame, int workerItemIndex = -1)
    {
        if (pawn == null) return;
        try
        {
            if (ParallelPreTickEngine.ShouldDeferToMainThread || ParallelPreTickEngine.InParallelPhase || !UnityData.IsInMainThread)
            {
                if (!_thoughtMetaInitialized)
                {
                    return;
                }
            }
            else
            {
                EnsureThoughtMetadataInitialized();
            }
            ThoughtDef[] candidateDefs;
            bool isWorkerCall = ParallelPreTickEngine.ShouldDeferToMainThread || ParallelPreTickEngine.InParallelPhase || !UnityData.IsInMainThread;
            if (isWorkerCall)
            {
                // Never run ThoughtUtility.CanGetThought on worker threads (it can call ExpectationsUtility/WealthWatcher,
                // QuestUtility, and HediffSet.ThoughtNullifyingHediff -> stateful Rand.PushState/PopState!).
                // If ApplicableThoughtsCache missed or external CanGetThought/CurrentState patches exist, defer cleanly to Main Thread.
                if (_extCanGetThought || _extThoughtWorkerCurrentState || !TryGetCachedApplicableNonSocialThoughtDefs(pawn, ticksGame, out candidateDefs))
                {
                    return;
                }
            }
            else
            {
                List<ThoughtDef> nonSocialDefs = ThoughtUtility.situationalNonSocialThoughtDefs;
                candidateDefs = GetApplicableNonSocialThoughtDefs(pawn, nonSocialDefs, ticksGame);
            }
            int n = candidateDefs.Length;
            if (n == 0) return;

            ref PreEvalThoughtsSlot slot = ref (workerItemIndex >= 0 && workerItemIndex < _workerPreEvalSlots.Length
                ? ref _workerPreEvalSlots[workerItemIndex]
                : ref PreEvalThoughtsCache[SlotOf(pawn.thingIDNumber)]);

            if (slot.States == null || slot.States.Length < n)
            {
                slot.States = new ThoughtState[Math.Max(n + 8, 32)];
                slot.Evaluated = new byte[Math.Max(n + 8, 32)];
            }

            bool[] needsLock = _thoughtWorkerNeedsLock;
            bool[] mainOnly = _thoughtRequiresMainThread;
            byte[] deferStreak = _thoughtWorkerDeferStreak;

            for (int i = 0; i < n; i++)
            {
                ThoughtDef def = candidateDefs[i];
                if (def == null)
                {
                    slot.Evaluated[i] = 0;
                    continue;
                }
                int idx = def.index;
                // Fail-closed: any out-of-bounds / dynamically registered ThoughtDef MUST stay on Main Thread!
                if (mainOnly == null || (uint)idx >= (uint)mainOnly.Length || Volatile.Read(ref mainOnly[idx]))
                {
                    slot.Evaluated[i] = 0;
                    continue;
                }

                try
                {
                    ThoughtState st;
                    if (isWorkerCall)
                    {
                        // ApplicableThoughtsCache already verified ThoughtUtility.CanGetThought(pawn, def) == true on Main Thread!
                        // Evaluate CurrentStateInternal + def.invert directly so workers NEVER call CanGetThought / QuestUtility / ExpectationsUtility!
                        ThoughtWorker tw = def.Worker;
                        if (needsLock != null && (uint)idx < (uint)needsLock.Length && needsLock[idx])
                        {
                            lock (FastStatCache.SharedMutableStatLock)
                            {
                                st = CallThoughtCurrentStateInternal(tw, pawn);
                            }
                        }
                        else
                        {
                            st = CallThoughtCurrentStateInternal(tw, pawn);
                        }
                        if (def.invert)
                        {
                            st = st.Active ? ThoughtState.Inactive : ThoughtState.ActiveAtStage(0);
                        }
                    }
                    else if (needsLock != null && (uint)idx < (uint)needsLock.Length && needsLock[idx])
                    {
                        lock (FastStatCache.SharedMutableStatLock)
                        {
                            st = def.Worker.CurrentState(pawn);
                        }
                    }
                    else
                    {
                        st = def.Worker.CurrentState(pawn);
                    }
                    if (isWorkerCall && deferStreak != null && (uint)idx < (uint)deferStreak.Length && Volatile.Read(ref deferStreak[idx]) != 0)
                    {
                        Volatile.Write(ref deferStreak[idx], 0);
                    }
                    slot.States[i] = st;
                    slot.Evaluated[i] = 1;
                }
                catch (Exception ex)
                {
                    if (!ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal))
                    {
                        if ((uint)idx < (uint)mainOnly.Length)
                        {
                            Volatile.Write(ref mainOnly[idx], true);
                        }
                    }
                    else if (isWorkerCall &&
                             !ParallelPreTickEngine.SimulateWorkerDeferForTest &&
                             deferStreak != null &&
                             (uint)idx < (uint)deferStreak.Length &&
                             (uint)idx < (uint)mainOnly.Length)
                    {
                        byte curStreak = Volatile.Read(ref deferStreak[idx]);
                        if (curStreak >= 7)
                        {
                            Volatile.Write(ref mainOnly[idx], true);
                        }
                        else
                        {
                            Volatile.Write(ref deferStreak[idx], (byte)(curStreak + 1));
                        }
                    }
                    slot.Evaluated[i] = 0;
                }
            }

            slot.Defs = candidateDefs;
            slot.Epoch = FastStatCache.GlobalEpoch;
            slot.Version = FastStatCache.GetThingVersion(pawn);
            slot.ContextKey = ComputeApplicableThoughtsContextKey(pawn);
            slot.PawnId = pawn.thingIDNumber;
            Volatile.Write(ref slot.ValidTick, ticksGame);
        }
        catch
        {
            // Any exception in CanGetThought or metadata defers cleanly to Main Thread UpdateAllMoodThoughtsFast
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ComputeApplicableThoughtsContextKey(Pawn pawn)
    {
        if (pawn == null || !pawn.Spawned)
        {
            return -1;
        }
        Map map = pawn.Map;
        if (map == null)
        {
            return -1;
        }
        int expIdx;
        if (ParallelPreTickEngine.ShouldDeferToMainThread)
        {
            if (!MapSpatialCache.TryGetPreparedExpectationIndex(map, out expIdx))
            {
                // Never fall through to ExpectationsUtility.CurrentExpectationFor(map) / WealthWatcher on a worker thread!
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
        }
        else if (!UnityData.IsInMainThread)
        {
            if (!MapSpatialCache.TryGetPreparedExpectationIndex(map, out expIdx))
            {
                expIdx = 0;
            }
        }
        else if (Current.ProgramState == ProgramState.Playing && map.wealthWatcher != null)
        {
            expIdx = ExpectationsUtility.CurrentExpectationFor(map)?.index ?? 0;
        }
        else
        {
            expIdx = 0;
        }
        int stageBits = (int)pawn.DevelopmentalStage & 0xF;
        int mapPart = (map.uniqueID ^ (map.Index << 12)) & 0x7FFFF;
        return (mapPart << 12) | (stageBits << 8) | (expIdx & 0xFF);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void NotifyPawnMapContextChanged(Pawn pawn, bool dirtySituationalThoughts)
    {
        if (pawn == null) return;
        int slot = SlotOf(pawn.thingIDNumber);
        LastThoughtUpdateTick[slot] = -1;
        PreEvalThoughtsCache[slot].ValidTick = -1;
        if (dirtySituationalThoughts && Current.ProgramState == ProgramState.Playing)
        {
            pawn.needs?.mood?.thoughts?.situational?.Notify_SituationalThoughtsDirty();
        }
    }

    public static bool UpdateAllMoodThoughtsPrefix(SituationalThoughtHandler __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extUpdateMoodTranspiler || _extTryCreateThought)
        {
            return true;
        }
        Pawn pawn = __instance.pawn;
        FieldAccess.TryGetPlayingTicks(out int ticksGame);
        if (pawn != null && ticksGame >= 0)
        {
            int slot = SlotOf(pawn.thingIDNumber);
            if (!FieldAccess.SituationalThoughtsDirty(__instance) &&
                LastThoughtUpdatePawnId[slot] == pawn.thingIDNumber &&
                LastThoughtUpdateTick[slot] == ticksGame)
            {
                return false;
            }
        }
        UpdateAllMoodThoughtsFast(__instance, ticksGame);
        return false;
    }

    private static bool DoesPreceptOverrideSituationThoughts(Type t)
    {
        if (t == typeof(Precept)) return false;
        return PreceptOverridesSituationThoughts.GetOrAdd(t, static type =>
        {
            MethodInfo m = type.GetMethod(nameof(Precept.SituationThoughtsToAdd), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return m != null && m.DeclaringType != typeof(Precept);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyPreEvaluatedThoughtState(Thought_Situational ct, ThoughtState state)
    {
        ref int stageIdx = ref FieldAccess.SituationalThoughtStageIndex(ct);
        bool wasActive = stageIdx >= 0;
        if (state.ActiveFor(ct.def))
        {
            stageIdx = state.StageIndexFor(ct.def);
            FieldAccess.SituationalThoughtReason(ct) = state.Reason;
        }
        else
        {
            stageIdx = -1;
        }
        bool nowActive = stageIdx >= 0;
        if (wasActive && !nowActive)
        {
            FieldAccess.CallThoughtNotifyBecameInactive(ct);
        }
        if (!wasActive && nowActive)
        {
            FieldAccess.CallThoughtNotifyBecameActive(ct);
        }
    }

    public static void UpdateAllMoodThoughtsFast(SituationalThoughtHandler handler, int ticksGame = -1)
    {
        EnsureThoughtMetadataInitialized();
        FieldAccess.SituationalThoughtsDirty(handler) = false;
        Pawn pawn = handler.pawn;
        int slotIdx = pawn != null ? (SlotOf(pawn.thingIDNumber)) : 0;
        if (pawn != null && ticksGame >= 0)
        {
            LastThoughtUpdatePawnId[slotIdx] = pawn.thingIDNumber;
            LastThoughtUpdateTick[slotIdx] = ticksGame;
        }

        List<Thought_Situational> cachedThoughts = FieldAccess.SituationalCachedThoughts(handler);
        List<ThoughtDef> nonSocialDefs = ThoughtUtility.situationalNonSocialThoughtDefs;
        bool[] needsLock = _thoughtWorkerNeedsLock;

        bool reentrantMood = _tInUpdateMoodThoughts;
        _tInUpdateMoodThoughts = true;
        try
        {
        int bitLen = needsLock.Length;
        for (int i = 0; i < cachedThoughts.Count; i++)
        {
            int cIdx = cachedThoughts[i].def.index;
            if (cIdx >= bitLen) bitLen = cIdx + 1;
        }
        bool[] present;
        if (reentrantMood)
        {
            present = new bool[bitLen];
        }
        else
        {
            present = _tPresentThoughts;
            if (present == null || present.Length < bitLen)
            {
                present = _tPresentThoughts = new bool[bitLen + 64];
            }
            else
            {
                Array.Clear(present, 0, present.Length);
            }
        }

        ref PreEvalThoughtsSlot preSlot = ref PreEvalThoughtsCache[slotIdx];
        bool hasPreEval = pawn != null &&
                          ticksGame >= 0 &&
                          preSlot.PawnId == pawn.thingIDNumber &&
                          preSlot.Epoch == FastStatCache.GlobalEpoch &&
                          preSlot.Version == FastStatCache.GetThingVersion(pawn) &&
                          preSlot.ContextKey == ComputeApplicableThoughtsContextKey(pawn) &&
                          Volatile.Read(ref preSlot.ValidTick) == ticksGame &&
                          preSlot.Defs != null;

        int[] preMap = null;
        try
        {
        if (hasPreEval)
        {
            if (reentrantMood)
            {
                preMap = new int[bitLen];
                Array.Fill(preMap, -1);
            }
            else
            {
                preMap = _tPreEvalIndexByDef;
                if (preMap == null || preMap.Length < bitLen)
                {
                    preMap = _tPreEvalIndexByDef = new int[bitLen + 64];
                    Array.Fill(preMap, -1);
                }
            }
            ThoughtDef[] pDefs = preSlot.Defs;
            byte[] pEval = preSlot.Evaluated;
            int pLen = pDefs.Length;
            for (int i = 0; i < pLen; i++)
            {
                int dIdx = pDefs[i].index;
                if ((uint)dIdx < (uint)preMap.Length)
                {
                    preMap[dIdx] = (i < pEval.Length && pEval[i] == 1) ? i : -1;
                }
            }
        }

        for (int i = 0; i < cachedThoughts.Count; i++)
        {
            Thought_Situational ct = cachedThoughts[i];
            int idx = ct.def.index;
            if ((uint)idx < (uint)present.Length) present[idx] = true;

            if (preMap != null && (uint)idx < (uint)preMap.Length && preMap[idx] >= 0 && ct.GetType() == typeof(Thought_Situational))
            {
                ApplyPreEvaluatedThoughtState(ct, preSlot.States[preMap[idx]]);
            }
            else
            {
                ct.RecalculateState();
            }
        }
        }
        finally
        {
            if (preMap != null && !reentrantMood && preSlot.Defs != null)
            {
                ThoughtDef[] pDefs = preSlot.Defs;
                for (int i = 0; i < pDefs.Length; i++)
                {
                    int dIdx = pDefs[i].index;
                    if ((uint)dIdx < (uint)preMap.Length) preMap[dIdx] = -1;
                }
            }
        }

        ThoughtDef[] candidateDefs = hasPreEval ? preSlot.Defs : GetApplicableNonSocialThoughtDefs(pawn, nonSocialDefs, ticksGame);
        int defCount = candidateDefs.Length;
        for (int i = 0; i < defCount; i++)
        {
            ThoughtDef def = candidateDefs[i];
            int idx = def.index;
            if ((uint)idx < (uint)present.Length && present[idx])
            {
                continue;
            }

            Thought_Situational created;
            if (hasPreEval && i < preSlot.Evaluated.Length && preSlot.Evaluated[i] == 1)
            {
                ThoughtState preState = preSlot.States[i];
                if (!preState.ActiveFor(def)) continue;
                created = InstantiateActiveSituationalThought(pawn, def);
            }
            else
            {
                created = TryCreateSituationalThoughtFast(pawn, def);
            }

            if (created != null)
            {
                cachedThoughts.Add(created);
                if ((uint)idx < (uint)present.Length) present[idx] = true;
            }
        }

        if (ModsConfig.IdeologyActive && pawn.Ideo != null)
        {
            List<Precept> precepts = pawn.Ideo.PreceptsListForReading;
            for (int i = 0; i < precepts.Count; i++)
            {
                Precept precept = precepts[i];
                if (!DoesPreceptOverrideSituationThoughts(precept.GetType())) continue;

                if (precept is Precept_Role role)
                {
                    if (!role.Active || !pawn.IsFreeNonSlaveColonist) continue;
                    bool checkEmpty = !role.def.leaderRole && role.def.createsRoleEmptyThought &&
                                      (role is Precept_RoleSingle rs ? rs.ChosenPawnValue == null : (role is Precept_RoleMulti rm && rm.chosenPawns.Count == 0));
                    bool checkApparel = role.apparelRequirements != null && role.apparelRequirements.Count > 0 && role.IsAssigned(pawn);
                    if (!checkEmpty && !checkApparel) continue;

                    if (checkEmpty && !checkApparel)
                    {
                        bool alreadyHasEmpty = false;
                        for (int k = 0; k < cachedThoughts.Count; k++)
                        {
                            if (cachedThoughts[k] is Thought_IdeoRoleEmpty re && re.Role == role)
                            {
                                alreadyHasEmpty = true;
                                break;
                            }
                        }
                        if (alreadyHasEmpty) continue;
                    }
                }

                List<Thought_Situational> toAdd = precept.SituationThoughtsToAdd(pawn, cachedThoughts);
                for (int k = 0; k < toAdd.Count; k++)
                {
                    cachedThoughts.Add(toAdd[k]);
                }
            }
        }
        }
        finally
        {
            if (!reentrantMood) _tInUpdateMoodThoughts = false;
        }
    }

    private static bool TryGetCachedApplicableNonSocialThoughtDefs(Pawn pawn, int ticksGame, out ThoughtDef[] defs)
    {
        defs = null;
        if (pawn == null || ticksGame < 0) return false;
        int slotIdx = SlotOf(pawn.thingIDNumber);
        int ver = FastStatCache.GetThingVersion(pawn);
        Ideo ideo = ModsConfig.IdeologyActive ? pawn.Ideo : null;
        int ideoId = ideo?.id ?? -1;
        int roleEpoch = OverlayAndSpeedPatches.CurrentRoleEpoch;
        int contextKey = ComputeApplicableThoughtsContextKey(pawn);

        ref ApplicableThoughtsSlot slot = ref ApplicableThoughtsCache[slotIdx];
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int sv = slot.Version;
            int iid = slot.IdeoId;
            int re = slot.RoleEpoch;
            int ck = slot.ContextKey;
            int exp = slot.ExpireTick;
            ThoughtDef[] cachedDefs = slot.Defs;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 &&
                pid == pawn.thingIDNumber &&
                cachedDefs != null &&
                sv == ver &&
                iid == ideoId &&
                re == roleEpoch &&
                ck == contextKey &&
                FieldAccess.IsTickValid(ticksGame, exp, 1200))
            {
                defs = cachedDefs;
                return true;
            }
        }
        return false;
    }

    internal static ThoughtDef[] GetApplicableNonSocialThoughtDefs(Pawn pawn, List<ThoughtDef> allDefs, int ticksGame)
    {
        if (pawn == null || ticksGame < 0) return allDefs.ToArray();
        if (_extCanGetThought)
        {
            HashSet<ThoughtDef> ideoPossibleLive = ModsConfig.IdeologyActive ? pawn.Ideo?.cachedPossibleSituationalThoughts : null;
            List<ThoughtDef> liveFiltered = _tFilteredThoughts;
            _tFilteredThoughts = null;
            liveFiltered ??= new List<ThoughtDef>(48);
            liveFiltered.Clear();
            try
            {
                for (int i = 0; i < allDefs.Count; i++)
                {
                    ThoughtDef d = allDefs[i];
                    if (d.Worker is ThoughtWorker_Precept && (ideoPossibleLive == null || !ideoPossibleLive.Contains(d))) continue;
                    if (ThoughtUtility.CanGetThought(pawn, d)) liveFiltered.Add(d);
                }
                return liveFiltered.Count == 0 ? Array.Empty<ThoughtDef>() : liveFiltered.ToArray();
            }
            finally
            {
                liveFiltered.Clear();
                _tFilteredThoughts ??= liveFiltered;
            }
        }
        int slotIdx = SlotOf(pawn.thingIDNumber);
        int ver = FastStatCache.GetThingVersion(pawn);
        Ideo ideo = ModsConfig.IdeologyActive ? pawn.Ideo : null;
        int ideoId = ideo?.id ?? -1;
        int roleEpoch = OverlayAndSpeedPatches.CurrentRoleEpoch;
        int contextKey = ComputeApplicableThoughtsContextKey(pawn);

        ref ApplicableThoughtsSlot slot = ref ApplicableThoughtsCache[slotIdx];
        ThoughtDef[] prevDefs = null;
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            int sv = slot.Version;
            int iid = slot.IdeoId;
            int re = slot.RoleEpoch;
            int ck = slot.ContextKey;
            int exp = slot.ExpireTick;
            ThoughtDef[] cachedDefs = slot.Defs;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 && pid == pawn.thingIDNumber && cachedDefs != null)
            {
                if (sv == ver &&
                    iid == ideoId &&
                    re == roleEpoch &&
                    ck == contextKey &&
                    FieldAccess.IsTickValid(ticksGame, exp, 1200))
                {
                    return cachedDefs;
                }
                prevDefs = cachedDefs;
            }
        }

        HashSet<ThoughtDef> ideoPossible = ideo?.cachedPossibleSituationalThoughts;
        List<ThoughtDef> filtered = _tFilteredThoughts;
        _tFilteredThoughts = null;
        filtered ??= new List<ThoughtDef>(48);
        filtered.Clear();
        ThoughtDef[] arr = null;
        try
        {
            int count = allDefs.Count;
            for (int i = 0; i < count; i++)
            {
                ThoughtDef d = allDefs[i];
                if (d.Worker is ThoughtWorker_Precept && (ideoPossible == null || !ideoPossible.Contains(d)))
                {
                    continue;
                }
                if (ThoughtUtility.CanGetThought(pawn, d))
                {
                    filtered.Add(d);
                }
            }

            int fCount = filtered.Count;
            if (prevDefs != null && prevDefs.Length == fCount)
            {
                bool identical = true;
                for (int i = 0; i < fCount; i++)
                {
                    if (!ReferenceEquals(prevDefs[i], filtered[i]))
                    {
                        identical = false;
                        break;
                    }
                }
                if (identical) arr = prevDefs;
            }
            arr ??= (fCount == 0 ? Array.Empty<ThoughtDef>() : filtered.ToArray());
        }
        finally
        {
            filtered.Clear();
            _tFilteredThoughts ??= filtered;
        }

        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = pawn.thingIDNumber;
            slot.Version = ver;
            slot.IdeoId = ideoId;
            slot.RoleEpoch = roleEpoch;
            slot.ContextKey = contextKey;
            slot.ExpireTick = ticksGame + 1200;
            slot.Defs = arr;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
        return arr;
    }

    private static Thought_Situational InstantiateActiveSituationalThought(Pawn pawn, ThoughtDef def)
    {
        try
        {
            Thought_Situational thought = (Thought_Situational)ThoughtMaker.MakeThought(def);
            thought.pawn = pawn;
            if (def.Worker is ThoughtWorker_Precept && pawn.Ideo != null)
            {
                thought.sourcePrecept = pawn.Ideo.GetFirstPreceptAllowingSituationalThought(def);
            }
            thought.RecalculateState();
            return thought;
        }
        catch (Exception ex)
        {
            Log.Error("Exception while instantiating " + def + " thought for pawn " + pawn + ": " + ex);
            return null;
        }
    }

    private static Thought_Situational TryCreateSituationalThoughtFast(Pawn pawn, ThoughtDef def)
    {
        try
        {
            ThoughtState state = def.Worker.CurrentState(pawn);
            if (!state.ActiveFor(def))
            {
                return null;
            }
            return InstantiateActiveSituationalThought(pawn, def);
        }
        catch (Exception ex)
        {
            Log.Error("Exception while recalculating " + def + " thought state for pawn " + pawn + ": " + ex);
            return null;
        }
    }
}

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
    }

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
    private static float[] _tMoodOffsets;
    [ThreadStatic]
    private static bool[] _tMoodConsumed;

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

    private static volatile bool _extPawnTickAnyPatch;
    private static volatile bool _extPawnTickTranspiler;
    private static volatile bool _extPawnTickIntervalTranspiler;
    private static volatile bool _extUpdateMoodTranspiler;
    private static volatile bool _extTotalMoodTranspiler;

    // Per-tick sub-tracker external patch flags
    private static volatile bool _extPatherTick;
    private static volatile bool _extVerbsTick;
    private static volatile bool _extRopingTick;
    private static volatile bool _extFlightTick;
    private static volatile bool _extNativeVerbsTick;
    private static volatile bool _extStanceTrackerTick;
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
    private static volatile bool _extGuiltInterval;

    internal static bool HasExternalParallelBlockingTickPatch =>
        _extPawnTickAnyPatch || FastThingCompPatches.HasExternalThingWithCompsTick || _extPatherTick || _extStanceTrackerTick || _extJobTrackerTick;

    public static void RefreshExternalPatchFlags()
    {
        _extPawnTickAnyPatch = ModCompatibility.HasExternalHarmonyPatch(_miPawnTick);
        _extPawnTickTranspiler = ModCompatibility.HasExternalTranspiler(_miPawnTick);
        _extPawnTickIntervalTranspiler = ModCompatibility.HasExternalTranspiler(_miPawnTickInterval);
        _extUpdateMoodTranspiler = ModCompatibility.HasExternalTranspiler(_miUpdateAllMoodThoughts);
        _extTotalMoodTranspiler = ModCompatibility.HasExternalTranspiler(_miTotalMoodOffset);

        _extPatherTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick)));
        _extVerbsTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(VerbTracker), nameof(VerbTracker.VerbsTick)));
        _extRopingTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_RopeTracker), nameof(Pawn_RopeTracker.RopingTick)));
        _extFlightTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_FlightTracker), nameof(Pawn_FlightTracker.FlightTick)));
        _extNativeVerbsTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_NativeVerbs), nameof(Pawn_NativeVerbs.NativeVerbsTick)));
        _extStanceTrackerTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.StanceTrackerTick)));
        _extJobTrackerTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.JobTrackerTick)));
        _extHealthTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick)));
        _extEquipmentTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.EquipmentTrackerTick)));
        _extAbilitiesTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.AbilitiesTick)));
        _extInventoryTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_InventoryTracker), nameof(Pawn_InventoryTracker.InventoryTrackerTick)));
        _extGeneTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GeneTrackerTick)));
        _extMutantTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_MutantTracker), nameof(Pawn_MutantTracker.MutantTrackerTick)));
        _extEffectersTick = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(PawnRenderer), nameof(PawnRenderer.EffectersTick)));

        _anyExtPerTickSpecialPatch =
            _extVerbsTick || _extRopingTick || _extFlightTick || _extNativeVerbsTick ||
            _extHealthTick || _extEquipmentTick || _extAbilitiesTick || _extInventoryTick ||
            _extGeneTick || _extMutantTick || _extEffectersTick;

        _extJobInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.JobTrackerTickInterval)));
        _extHealthInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTickInterval)));
        _extMindStateInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_MindState), nameof(Pawn_MindState.MindStateTickInterval)));
        _extCarryHandsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_CarryTracker), nameof(Pawn_CarryTracker.CarryHandsTickInterval)));
        _extInfectionInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_InfectionVectorTracker), nameof(Pawn_InfectionVectorTracker.InfectionTickInterval)));
        _extNeedsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.NeedsTrackerTickInterval)));
        _extApparelInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.ApparelTrackerTickInterval)));
        _extInteractionsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.InteractionsTrackerTickInterval)));
        _extCallInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_CallTracker), nameof(Pawn_CallTracker.CallTrackerTickInterval)));
        _extSkillsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_SkillTracker), nameof(Pawn_SkillTracker.SkillsTickInterval)));
        _extDraftInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_DraftController), nameof(Pawn_DraftController.DraftControllerTickInterval)));
        _extRelationsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.RelationsTrackerTickInterval)));
        _extPsychicInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_PsychicEntropyTracker), nameof(Pawn_PsychicEntropyTracker.PsychicEntropyTrackerTickInterval)));
        _extGuestInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.GuestTrackerTickInterval)));
        _extIdeoInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.IdeoTrackerTickInterval)));
        _extGeneInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GeneTrackerTickInterval)));
        _extRoyaltyInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.RoyaltyTrackerTickInterval)));
        _extStyleInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_StyleTracker), nameof(Pawn_StyleTracker.StyleTrackerTickInterval)));
        _extStyleObserverInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_StyleObserverTracker), nameof(Pawn_StyleObserverTracker.StyleObserverTickInterval)));
        _extSurroundingsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_SurroundingsTracker), nameof(Pawn_SurroundingsTracker.SurroundingsTrackerTickInterval)));
        _extLearningInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_LearningTracker), nameof(Pawn_LearningTracker.LearningTickInterval)));
        _extAgeInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_AgeTracker), nameof(Pawn_AgeTracker.AgeTickInterval)));
        _extRecordsInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_RecordsTracker), nameof(Pawn_RecordsTracker.RecordsTickInterval)));
        _extGuiltInterval = ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Pawn_GuiltTracker), nameof(Pawn_GuiltTracker.GuiltTrackerTickInterval)));

        _thoughtMetaInitialized = false;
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
        MethodInfo checkEndOrFail = AccessTools.Method(typeof(JobDriver), "CheckCurrentToilEndOrFail");
        if (checkEndOrFail != null)
        {
            harmony.Patch(checkEndOrFail,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(CheckCurrentToilEndOrFailPrefix)) { priority = Priority.Last });
        }

        // 3. ThingOwner.DoTick fast-path (for non-pawn containers & fallback holders)
        harmony.Patch(
            AccessTools.Method(typeof(ThingOwner), nameof(ThingOwner.DoTick)),
            prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(ThingOwnerDoTickPrefix)) { priority = Priority.Last });

        // 4. VerbTracker.VerbsTick fast-path (still benefits turrets & non-pawn verb owners!)
        harmony.Patch(
            AccessTools.Method(typeof(VerbTracker), nameof(VerbTracker.VerbsTick)),
            prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(VerbsTickPrefix)) { priority = Priority.Last });

        // 5. Pawn.CombinedDisabledWorkTags cache
        MethodInfo workTagsGetter = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.CombinedDisabledWorkTags));
        if (workTagsGetter != null)
        {
            harmony.Patch(workTagsGetter,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(CombinedDisabledWorkTagsPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(CombinedDisabledWorkTagsPostfix)) { priority = Priority.Last });
        }

        // 6. Pawn_JobTracker.FinalizeTick O(1) fast-path when no jobs given
        MethodInfo finalizeTick = AccessTools.Method(typeof(Pawn_JobTracker), "FinalizeTick");
        if (finalizeTick != null)
        {
            harmony.Patch(finalizeTick,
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

        // 9. Fast 6-cell spatial pre-filter for Pawn_InteractionsTracker.TryInteractRandomly
        MethodInfo tryInteractRand = AccessTools.Method(typeof(Pawn_InteractionsTracker), "TryInteractRandomly");
        if (tryInteractRand != null)
        {
            harmony.Patch(tryInteractRand,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(TryInteractRandomlyPrefix)) { priority = Priority.Last });
        }

        // 10. O(1) ConstantThinkTree skip for unmodified HumanlikeConstant / AnimalConstant when all root conditions are provably false
        MethodInfo detConst = AccessTools.Method(typeof(Pawn_JobTracker), "DetermineNextConstantThinkTreeJob");
        if (detConst != null)
        {
            harmony.Patch(detConst,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(DetermineNextConstantThinkTreeJobPrefix)) { priority = Priority.Last });
        }

        // 11. Fast inline Pawn_PathFollower.CostToMoveIntoCell(Pawn, IntVec3) for open/non-door cell transitions
        MethodInfo costToMove = AccessTools.Method(typeof(Pawn_PathFollower), "CostToMoveIntoCell", new[] { typeof(Pawn), typeof(IntVec3) });
        if (costToMove != null)
        {
            harmony.Patch(costToMove,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(CostToMoveIntoCellPrefix)) { priority = Priority.Last });
        }

        // 12. Lock-free GenTemperature.ComfortableTemperatureRange(Pawn) cache (eliminates 8x StatWorker.GetValue calls per pawn every 60 ticks & NormalMaxDanger!)
        MethodInfo comfyTemp = AccessTools.Method(typeof(GenTemperature), nameof(GenTemperature.ComfortableTemperatureRange), new[] { typeof(Pawn) });
        if (comfyTemp != null)
        {
            harmony.Patch(comfyTemp,
                prefix: new HarmonyMethod(typeof(FastPawnTickPatches), nameof(ComfortableTemperatureRangePrefix)) { priority = Priority.Last });
        }

        RefreshExternalPatchFlags();
    }

    public static bool ComfortableTemperatureRangePrefix(Pawn p, ref FloatRange __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableStatCaching || p == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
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
        int stateKey = glowBits ^ (weatherBits * 397) ^ (roofedPos ? 1 : 0) ^ (carryingPawn ? 2 : 0) ^ (inRestraints ? 4 : 0);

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
            float diag = Mathf.Clamp(card * 1.41421f, 1f, 450f);
            if (card >= 450f) diag = pawn.TicksPerMoveDiagonal;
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
        if (terrain.tags != null && pawn.kindDef.moveSpeedFactorByTerrainTag != null && pawn.kindDef.moveSpeedFactorByTerrainTag.Count > 0)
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
                    !pawn.IsSlave)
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
            if (pawn.Faction == Faction.OfPlayer && pawn.playerSettings?.Master == null)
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
        return false;
    }

    public static bool DetermineNextConstantThinkTreeJobPrefix(Pawn_JobTracker __instance, ref ThinkResult __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || __instance == null) return true;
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

    public static bool TryInteractRandomlyPrefix(Pawn_InteractionsTracker __instance, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || ModCompatibility.MultiFloorSingleMapActive || __instance == null)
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

        IntVec3 root = pawn.Position;
        List<Pawn> facPawns = pawn.Map.mapPawns.SpawnedPawnsInFaction(pawn.Faction);
        bool anyWithin6 = false;
        for (int i = 0; i < facPawns.Count; i++)
        {
            Pawn other = facPawns[i];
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
        if (!RimTurboMod.Settings.enableOptimizations || _extPawnTickTranspiler || FastThingCompPatches.HasExternalThingWithCompsTick || __instance == null) return true;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        ExecuteFusedPawnTick(__instance, ticksGame);
        return false;
    }

    public static bool PawnTickIntervalPrefix(Pawn __instance, int delta)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extPawnTickIntervalTranspiler || FastThingCompPatches.HasExternalThingWithCompsTickInterval || __instance == null) return true;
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
                            curToil.tickIntervalAction(delta);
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

    internal static void ExecuteFusedPawnTickInterval(Pawn pawn, int delta, int ticksGame)
    {
        bool spawned = pawn.Spawned;
        if (DebugSettings.noAnimals && spawned && pawn.IsAnimal)
        {
            pawn.Destroy();
            return;
        }

        FastThingCompPatches.TickCompsIntervalInline(pawn, delta);

        bool suspended = pawn.Suspended;
        if (!suspended)
        {
            Map initMap = spawned ? pawn.Map : null;
            MapSpatialCache.MapData initMapData = initMap != null ? MapSpatialCache.GetOrCreate(initMap) : null;

            if (!pawn.IsWorldPawn())
            {
                if (_extJobInterval)
                {
                    pawn.jobs?.JobTrackerTickInterval(delta);
                }
                else
                {
                    JobTrackerTickIntervalInline(pawn.jobs, pawn, delta, ticksGame, initMapData);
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
                    MapSpatialCache.MapData mData = m != null ? MapSpatialCache.GetOrCreate(m) : null;
                    MindStateTickIntervalInline(pawn.mindState, pawn, delta, ticksGame, mData);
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

        if (!pawn.Dead && pawn.needs != null && (_extNeedsInterval || pawn.IsHashIntervalTick(150, delta)))
        {
            pawn.needs.NeedsTrackerTickInterval(delta);
        }

        if (!suspended)
        {
            Pawn_ApparelTracker app = pawn.apparel;
            if (app != null && (_extApparelInterval || app.AnyApparelLocked || (spawned && !pawn.Dead && pawn.IsColonist && pawn.IsHashIntervalTick(60000, delta))))
            {
                app.ApparelTrackerTickInterval(delta);
            }

            if (pawn.interactions != null && spawned)
            {
                if (_extInteractionsInterval)
                {
                    pawn.interactions.InteractionsTrackerTickInterval(delta);
                }
                else
                {
                    bool wantsRand = FieldAccess.InteractionsWantsRandom(pawn.interactions);
                    if (!wantsRand)
                    {
                        if (ticksGame > FieldAccess.InteractionsLastTime(pawn.interactions) + 320 && pawn.IsHashIntervalTick(60, delta))
                        {
                            pawn.interactions.InteractionsTrackerTickInterval(delta);
                        }
                    }
                    else if (pawn.IsHashIntervalTick(91, delta) || pawn.Drafted || pawn.InMentalState || !pawn.Awake())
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
                pawn.skills.SkillsTickInterval(delta);
            }

            if (pawn.drafter != null && (_extDraftInterval || pawn.Drafted))
            {
                pawn.drafter.DraftControllerTickInterval(delta);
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
                Ideo curIdeo = pawn.Ideo;
                if (_extIdeoInterval ||
                    FieldAccess.IdeoCertaintyInt(pawn.ideo) < 1f ||
                    pawn.DevelopmentalStage.Baby() ||
                    (curIdeo != null && curIdeo.currentCacheId != FieldAccess.IdeoLastCacheId(pawn.ideo)))
                {
                    pawn.ideo.IdeoTrackerTickInterval(delta);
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
            if (pawn.styleObserver != null && ModsConfig.IdeologyActive && (_extStyleObserverInterval || (pawn.Ideo != null && spawned && pawn.IsHashIntervalTick(900, delta))))
            {
                pawn.styleObserver.StyleObserverTickInterval(delta);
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
                    if (is60 || is2500)
                    {
                        HashSet<ThoughtDef> ideoThoughts = pawn.Ideo.cachedPossibleSituationalThoughts;
                        if ((is60 && spawned && (ideoThoughts.Contains(ThoughtDefOf.Skullspike_Desired) || ideoThoughts.Contains(ThoughtDefOf.Skullspike_Disapproved))) ||
                            (is2500 && ideoThoughts.Contains(ThoughtDefOf.TreesDesired)))
                        {
                            pawn.surroundings.SurroundingsTrackerTickInterval(delta);
                        }
                    }
                }
            }

            Map curMap = pawn.Spawned ? pawn.Map : null;
            MapSpatialCache.MapData mapData = curMap != null ? MapSpatialCache.GetOrCreate(curMap) : null;
            bool mapPrepared = mapData != null && mapData.PreparedTick == ticksGame;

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
                    RecordsTickIntervalInline(pawn.records, pawn);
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
        out bool needsInterval)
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
                return true;
            }
        }
        needsPerTick = false;
        hasPureCounter = false;
        needsInterval = false;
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
        bool needsInterval)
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
            slot.ValidUntilTick = validUntilTick;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HealthTickIntervalInline(Pawn_HealthTracker health, Pawn pawn, int delta, int ticksGame)
    {
        if (health == null || health.Dead) return;

        // On non-60 intervals, if the pawn has no active interval hediffs, no immunity records, is not crawling/bleeding/regenerating,
        // and is not on the 600-tick natural healing interval, only Hediff.ageTicks += delta is needed!
        if (!pawn.IsHashIntervalTick(60, delta) &&
            !pawn.IsHashIntervalTick(600, delta) &&
            !pawn.Crawling &&
            health.GetType() == typeof(Pawn_HealthTracker) &&
            health.immunity.ImmunityListForReading.Count == 0 &&
            (!health.CanBleed || health.hediffSet.BleedRateTotal < 0.1f) &&
            !(ModsConfig.AnomalyActive && pawn.IsHashIntervalTick(15, delta) && health.hediffSet.HasRegeneration))
        {
            List<Hediff> hediffs = health.hediffSet.hediffs;
            int count = hediffs.Count;
            if (count == 0) return;

            int slotIdx = SlotOf(pawn.thingIDNumber);
            int ver = FastStatCache.GetThingVersion(pawn);
            bool cleanInterval;
            if (TryReadCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, count, ticksGame, out bool needsPerTick, out _, out bool needsInterval))
            {
                cleanInterval = !needsPerTick && !needsInterval;
            }
            else
            {
                cleanInterval = true;
                for (int i = 0; i < count; i++)
                {
                    Hediff h = hediffs[i];
                    if (h.ShouldRemove || DoesHediffNeedNon60Interval(h))
                    {
                        cleanInterval = false;
                        break;
                    }
                }
            }

            if (cleanInterval)
            {
                for (int i = 0; i < count; i++)
                {
                    hediffs[i].ageTicks += delta;
                }
                return;
            }
        }

        health.HealthTickInterval(delta);
    }

    private static RecordDef[] _cachedTimeRecordDefs;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordsTickIntervalInline(Pawn_RecordsTracker tracker, Pawn pawn)
    {
        if (tracker == null) return;
        RecordDef[] timeDefs = _cachedTimeRecordDefs;
        if (timeDefs == null)
        {
            List<RecordDef> all = DefDatabase<RecordDef>.AllDefsListForReading;
            List<RecordDef> tmp = new List<RecordDef>(16);
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].type == RecordType.Time) tmp.Add(all[i]);
            }
            timeDefs = _cachedTimeRecordDefs = tmp.ToArray();
        }
        DefMap<RecordDef, float> map = FieldAccess.RecordsDefMap(tracker);
        for (int i = 0; i < timeDefs.Length; i++)
        {
            RecordDef rd = timeDefs[i];
            if (rd.Worker.ShouldMeasureTimeNow(pawn))
            {
                map[rd] += 80f;
            }
        }
        FieldAccess.RecordsBattleActive(tracker) = tracker.BattleActive;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MindStateTickIntervalInline(Pawn_MindState ms, Pawn pawn, int delta, int ticksGame, MapSpatialCache.MapData mapData)
    {
        if (ms == null) return;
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
                int regionsToScan = ms.anyCloseHostilesRecently ? 24 : 18;
                ms.anyCloseHostilesRecently = PawnUtility.EnemiesAreNearby(pawn, regionsToScan, passDoors: true);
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
        if (!RimTurboMod.Settings.enableOptimizations || __instance == null) return true;
        Pawn pawn = __instance.pawn;
        if (pawn != null && ParallelPreTickEngine.WasEndCheckPassedThisTick(pawn))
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

        // 2. Rare tick
        if (pawn.IsHashIntervalTick(250))
        {
            pawn.TickRare();
            spawned = pawn.Spawned;
            if (pawn.Destroyed) return;
        }

        bool suspended = pawn.Suspended;
        bool isWorldPawn = pawn.IsWorldPawn();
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
                if (pawn.flight != null && (_extFlightTick || pawn.Flying || FieldAccess.FlightCooldownTicks(pawn.flight) > 0 || (pawn.CurJob != null && pawn.CurJob.flying)))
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

            if (spawned && pawn.stances != null)
            {
                pawn.stances.StanceTrackerTick();
            }

            if (!isWorldPawn && pawn.jobs != null)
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

        PawnRenderer renderer = pawn.Drawer?.renderer;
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
    internal static bool IsSafeNextEdifice(Building edifice)
    {
        if (edifice == null) return true;
        ThingDef def = edifice.def;
        if (def.passability == Traversability.Impassable || def.IsFence) return false;
        if (edifice is Building_Door door)
        {
            return FieldAccess.DoorOpenInt(door) && !door.SlowsPawns;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasNoCollidingPawnAtFast(Pawn forPawn, Job curJob, JobDriver driver, int cellIdx, Map map, bool standingOnlyAndUseId = false)
    {
        if (forPawn.IsShambler) return false;
        if (curJob != null && (curJob.collideWithPawns || curJob.def.collideWithPawns || (driver != null && driver.collideWithPawns)))
        {
            return false;
        }

        List<Thing> list = map.thingGrid.ThingsListAtFast(cellIdx);
        Faction myFac = forPawn.Faction;
        bool mySimple = myFac != null && !forPawn.InMentalState && !forPawn.IsSlave && forPawn.HostFaction == null && !forPawn.kindDef.hostileToAll;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is Pawn other && other != forPawn && !other.Downed && !other.Dead)
            {
                if (standingOnlyAndUseId)
                {
                    if (other.pather != null && FieldAccess.PatherMoving(other.pather)) continue;
                    if (other.thingIDNumber > forPawn.thingIDNumber) continue;
                }
                if (mySimple && other.Faction == myFac && !other.InMentalState && !other.IsSlave && other.HostFaction == null && !other.kindDef.hostileToAll)
                {
                    continue;
                }
                if (other.HostileTo(forPawn))
                {
                    return false;
                }
            }
        }
        return true;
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
                               (data.PawnCountPerCell[cellIdx] <= 1 || HasNoCollidingPawnAtFast(pawn, curJob, curDriver, cellIdx, map, standingOnlyAndUseId: true)));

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
                     pawn.stances != null &&
                     !pawn.stances.FullBodyBusy &&
                     pather.curPath != null &&
                     pather.curPathRequest == null &&
                     !pawn.IsHashIntervalTick(30))
            {
                LocalTargetInfo dest = FieldAccess.PatherDestination(pather);
                if (dest.IsValid)
                {
                    PathEndMode peMode = FieldAccess.PatherPeMode(pather);
                    int minSafeDistSq = !dest.HasThing
                        ? (peMode == PathEndMode.OnCell ? 0 : 2)
                        : ((dest.Thing.def.size.x == 1 && dest.Thing.def.size.z == 1) ? 2 : 16);

                    if ((pos - dest.Cell).LengthHorizontalSquared > minSafeDistSq ||
                        !ReachabilityImmediate.CanReachImmediate(pos, dest, map, peMode, pawn))
                    {
                        IntVec3 next = pather.nextCell;
                        if ((uint)next.x < (uint)map.Size.x && (uint)next.z < (uint)map.Size.z)
                        {
                            int nextIdx = map.cellIndices.CellToIndex(next);
                            bool safeNextPawn = noCollide ||
                                                ((uint)nextIdx < (uint)data.PawnCountPerCell.Length &&
                                                 (data.PawnCountPerCell[nextIdx] == 0 || HasNoCollidingPawnAtFast(pawn, curJob, curDriver, nextIdx, map)));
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
                            }
                        }
                    }
                }
            }
        }

        pather.PatherTick();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void VerbsTickInline(VerbTracker vt)
    {
        List<Verb> verbs = FieldAccess.VerbTrackerVerbs(vt);
        if (verbs == null) return;
        int count = verbs.Count;
        for (int i = 0; i < count; i++)
        {
            Verb v = verbs[i];
            if (FieldAccess.VerbStateField(v) == VerbState.Bursting || FieldAccess.VerbMaintainedEffecters(v).Count > 0)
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
        if (TryReadCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, count, ticksGame, out bool needsPerTick, out bool hasPureCounter, out _) &&
            !needsPerTick)
        {
            if (hasPureCounter)
            {
                TickPureCounterHediffsInline(hediffs);
            }
            return;
        }

        List<Hediff> toTick = null;
        bool anyRemovable = false;
        bool anyCounterOnly = false;
        bool anyNon60Interval = false;
        for (int i = 0; i < count; i++)
        {
            Hediff h = hediffs[i];
            byte kind = ClassifyHediffPerTick(h);
            if (kind == 2)
            {
                toTick ??= (_tTickingHediffs ??= new List<Hediff>(8));
                toTick.Add(h);
            }
            else if (kind == 1)
            {
                anyCounterOnly = true;
            }
            if (!anyNon60Interval && DoesHediffNeedNon60Interval(h))
            {
                anyNon60Interval = true;
            }
            if (h.ShouldRemove)
            {
                anyRemovable = true;
            }
        }

        if (toTick == null && !anyRemovable)
        {
            WriteCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, count, ticksGame + 15, needsPerTick: false, hasPureCounter: anyCounterOnly, needsInterval: anyNon60Interval);
            if (anyCounterOnly)
            {
                TickPureCounterHediffsInline(hediffs);
            }
            return;
        }

        WriteCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, count, ticksGame + 15, needsPerTick: true, hasPureCounter: false, needsInterval: true);

        if (anyCounterOnly)
        {
            // Also include pure-counter hediffs when full main-thread ticking runs so they never miss a decrement!
            toTick ??= (_tTickingHediffs ??= new List<Hediff>(8));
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
                        health.RemoveHediff(h);
                    }
                    if (health.Dead) return;
                }
            }
            finally
            {
                toTick.Clear();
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
        PawnRenderer renderer = pawn.Drawer?.renderer;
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

    internal static bool PawnHasTickableHeldThingThisTick(Pawn pawn, int ticksGame)
    {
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
        if (pawn.Suspended) return;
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

    internal static bool PawnHasNoPerTickSpecials(Pawn pawn, bool isMoving, int ticksGame, out byte workerSpecialsMask)
    {
        workerSpecialsMask = 0;
        if (_anyExtPerTickSpecialPatch) return false;

        // 0. Per-tick ThingComps on the Pawn itself + Stun adaptation + active status effecters
        if (!FastThingCompPatches.PawnHasNoPerTickComps(pawn, out bool hasGatherComp)) return false;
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
            if (!TryReadCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, hCount, ticksGame, out bool needsPerTick, out bool hasPureCounter, out _))
            {
                bool needs = false;
                bool pureCounter = false;
                bool anyNon60Interval = false;
                for (int i = 0; i < hCount; i++)
                {
                    Hediff h = hediffs[i];
                    if (h.ShouldRemove) { needs = true; break; }
                    byte kind = ClassifyHediffPerTick(h);
                    if (kind == 2) { needs = true; break; }
                    if (kind == 1) pureCounter = true;
                    if (!anyNon60Interval && DoesHediffNeedNon60Interval(h)) anyNon60Interval = true;
                }
                needsPerTick = needs;
                hasPureCounter = !needs && pureCounter;
                WriteCleanHealthSlot(slotIdx, pawn.thingIDNumber, ver, hCount, ticksGame + 15, needsPerTick, hasPureCounter, needsInterval: needs || anyNon60Interval);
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
        if (pawn.flight != null && (pawn.Flying || FieldAccess.FlightCooldownTicks(pawn.flight) > 0 || (pawn.CurJob != null && pawn.CurJob.flying))) return false;
        if (pawn.mutant?.verbTracker != null && HasActiveVerb(pawn.mutant.verbTracker)) return false;
        if (pawn.inventory != null && FieldAccess.InventoryUnloadEverything(pawn.inventory)) return false;

        if (pawn.RaceProps.soundAmbience != null || FieldAccess.PawnSustainerAmbient(pawn) != null) return false;
        if ((isMoving && pawn.RaceProps.soundMoving != null) || FieldAccess.PawnSustainerMoving(pawn) != null) return false;

        return true;
    }

    private static bool HasActiveVerb(VerbTracker vt)
    {
        List<Verb> verbs = FieldAccess.VerbTrackerVerbs(vt);
        if (verbs == null) return false;
        for (int i = 0; i < verbs.Count; i++)
        {
            Verb v = verbs[i];
            if (FieldAccess.VerbStateField(v) == VerbState.Bursting || FieldAccess.VerbMaintainedEffecters(v).Count > 0)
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
        if (!RimTurboMod.Settings.enableOptimizations) return true;
        if (__instance.dontTickContents) return false;
        int count = __instance.Count;
        if (count == 0) return false;

        bool removeIfDestroyed = __instance.removeContentsIfDestroyed;
        for (int i = count - 1; i >= 0; i--)
        {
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

    private static bool DoesHediffNeedNon60Interval(Hediff h)
    {
        HediffDef def = h.def;
        if (def.PossibleToDevelopImmunityNaturally() || def.taleOnVisible != null) return true;
        HediffStage stage = h.CurStage;
        if (stage != null && (stage.makeImmuneTo != null || stage.forgetMemoryThoughtMtbDays > 0f || stage.deathMtbDays > 0f || stage.tale != null || stage.destroyPart))
        {
            return true;
        }

        Type ht = h.GetType();
        if (ht != typeof(Hediff) && ht != typeof(HediffWithComps) && ht != typeof(Hediff_Injury) && ht != typeof(Hediff_MissingPart) && ht != typeof(Hediff_Implant) && ht != typeof(Hediff_AddedPart))
        {
            bool overridesInterval = HediffOverridesTickInterval.GetOrAdd(ht, static type =>
            {
                MethodInfo m1 = type.GetMethod(nameof(Hediff.TickInterval), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                if (m1 != null && m1.DeclaringType != typeof(Hediff)) return true;
                MethodInfo m2 = type.GetMethod(nameof(Hediff.PostTickInterval), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                return m2 != null && m2.DeclaringType != typeof(Hediff) && m2.DeclaringType != typeof(HediffWithComps);
            });
            if (overridesInterval) return true;
        }

        if (h is HediffWithComps hwc && hwc.comps != null)
        {
            List<HediffComp> comps = hwc.comps;
            for (int i = 0; i < comps.Count; i++)
            {
                Type ct = comps[i].GetType();
                bool compInterval = HediffCompOverridesPostTickInterval.GetOrAdd(ct, static type =>
                {
                    MethodInfo m = type.GetMethod(nameof(HediffComp.CompPostTickInterval), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    return m != null && m.DeclaringType != typeof(HediffComp);
                });
                if (compInterval) return true;
            }
        }
        return false;
    }

    // --- CombinedDisabledWorkTags Cache ---
    public static bool CombinedDisabledWorkTagsPrefix(Pawn __instance, ref WorkTags __result, ref bool __state)
    {
        __state = false;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || __instance == null)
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
        if (!RimTurboMod.Settings.enableOptimizations) return true;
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

        List<Thought> all = _tAllMoodThoughts ??= new List<Thought>(32);
        __instance.GetAllMoodThoughts(all);
        int n = all.Count;
        if (n == 0)
        {
            __result = 0f;
            return false;
        }

        float[] offsets = _tMoodOffsets;
        bool[] consumed = _tMoodConsumed;
        if (offsets == null || offsets.Length < n)
        {
            offsets = _tMoodOffsets = new float[Math.Max(n * 2, 64)];
            consumed = _tMoodConsumed = new bool[Math.Max(n * 2, 64)];
        }
        else
        {
            Array.Clear(consumed, 0, n);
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

        all.Clear();
        __result = total;
        return false;
    }

    // --- SituationalThoughtHandler Parallel Pre-Pass + O(N) Commit ---
    public static void EnsureThoughtMetadataInitialized()
    {
        if (_thoughtMetaInitialized) return;
        lock (ThoughtMetaLock)
        {
            if (_thoughtMetaInitialized) return;
            Assembly vanillaAsm = typeof(ThoughtWorker).Assembly;
            bool baseCurrentStatePatched = ModCompatibility.HasExternalHarmonyPatch(
                AccessTools.Method(typeof(ThoughtWorker), nameof(ThoughtWorker.CurrentState), new[] { typeof(Pawn) }));
            List<ThoughtDef> allDefs = DefDatabase<ThoughtDef>.AllDefsListForReading;
            int maxIdx = 0;
            for (int i = 0; i < allDefs.Count; i++)
            {
                if (allDefs[i].index > maxIdx) maxIdx = allDefs[i].index;
            }
            bool[] needsLock = new bool[maxIdx + 16];
            bool[] mainOnly = new bool[maxIdx + 16];
            for (int i = 0; i < allDefs.Count; i++)
            {
                ThoughtDef d = allDefs[i];
                if (d.index >= 0 && d.index < needsLock.Length && d.Worker != null)
                {
                    Type wt = d.Worker.GetType();
                    if (FastStatCache.HasMutableStaticCollection(wt))
                    {
                        needsLock[d.index] = true;
                    }

                    // Keep ALL modded/externally-patched, room-stat (RoomStatWorker_Beauty.countedThings!), wealth/expectation,
                    // and colony/social/spatial ThoughtWorkers strictly on Main Thread!
                    string wn = wt.Name;
                    MethodInfo mCurInternal = AccessTools.Method(wt, "CurrentStateInternal", new[] { typeof(Pawn) });
                    bool extPatched = baseCurrentStatePatched || ModCompatibility.HasExternalHarmonyPatch(mCurInternal);
                    if (wt.Assembly != vanillaAsm ||
                        extPatched ||
                        d.Worker is ThoughtWorker_RoomImpressiveness ||
                        d.Worker is ThoughtWorker_RoomRequirementsNotMet ||
                        d.Worker is ThoughtWorker_Greedy ||
                        d.Worker is ThoughtWorker_Ascetic ||
                        d.Worker is ThoughtWorker_HospitalPatientRoomStats ||
                        d.Worker is ThoughtWorker_NoThroneroom ||
                        d.Worker is ThoughtWorker_NoPersonalBedroom ||
                        d.Worker is ThoughtWorker_SharedBed ||
                        d.Worker is ThoughtWorker_Expectations ||
                        d.Worker is ThoughtWorker_ExpectationsSlave ||
                        d.Worker is ThoughtWorker_YoungstersMoodBase ||
                        d.Worker is ThoughtWorker_JoyousPresence ||
                        d.Worker is ThoughtWorker_BedroomJealous ||
                        wn.Contains("Room", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Barracks", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Chamber", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Expectation", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Wealth", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Greedy", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Ascetic", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Colony", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Venerated", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Slave", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Social", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Present", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Uniform", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Diversity", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Tree", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("AltarSharing", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("LeaderResentment", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("HasAutomatedTurrets", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("AnimalBodySizePerCapita", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("Child", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("BloodfeederColonist", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("SpaceHabitat", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("IndoorLight", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("OutdoorBlindingLight", StringComparison.OrdinalIgnoreCase) ||
                        wn.Contains("MusicalInstrument", StringComparison.OrdinalIgnoreCase) ||
                        (ModCompatibility.MultiFloorSingleMapActive && (
                            wn.Contains("Beauty", StringComparison.OrdinalIgnoreCase) ||
                            wn.Contains("Style", StringComparison.OrdinalIgnoreCase) ||
                            wn.Contains("Outdoors", StringComparison.OrdinalIgnoreCase) ||
                            wn.Contains("Indoors", StringComparison.OrdinalIgnoreCase) ||
                            wn.Contains("Dark", StringComparison.OrdinalIgnoreCase))))
                    {
                        mainOnly[d.index] = true;
                    }
                }
            }
            _thoughtWorkerNeedsLock = needsLock;
            _thoughtRequiresMainThread = mainOnly;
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
            EnsureThoughtMetadataInitialized();
            List<ThoughtDef> nonSocialDefs = ThoughtUtility.situationalNonSocialThoughtDefs;
            ThoughtDef[] candidateDefs = GetApplicableNonSocialThoughtDefs(pawn, nonSocialDefs, ticksGame);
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

            for (int i = 0; i < n; i++)
            {
                ThoughtDef def = candidateDefs[i];
                int idx = def.index;
                if ((uint)idx < (uint)mainOnly.Length && Volatile.Read(ref mainOnly[idx]))
                {
                    slot.Evaluated[i] = 0;
                    continue;
                }

                try
                {
                    ThoughtState st;
                    if ((uint)idx < (uint)needsLock.Length && needsLock[idx])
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
                    slot.States[i] = st;
                    slot.Evaluated[i] = 1;
                }
                catch (Exception ex)
                {
                    if (!ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal) && (uint)idx < (uint)mainOnly.Length)
                    {
                        Volatile.Write(ref mainOnly[idx], true);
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
        if (ParallelPreTickEngine.InParallelPhase && MapSpatialCache.TryGetPreparedExpectationIndex(map, out int preparedExp))
        {
            expIdx = preparedExp;
        }
        else if (Current.ProgramState == ProgramState.Playing && map.wealthWatcher != null)
        {
            expIdx = ExpectationsUtility.CurrentExpectationFor(map)?.index ?? 0;
        }
        else
        {
            expIdx = 0;
        }
        int mapPart = (map.uniqueID ^ (map.Index << 16)) & 0x7FFFFF;
        return (mapPart << 8) | (expIdx & 0xFF);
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
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableNeedsAndSocialFastPath || _extUpdateMoodTranspiler)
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

        int bitLen = needsLock.Length;
        bool[] present = _tPresentThoughts;
        if (present == null || present.Length < bitLen)
        {
            present = _tPresentThoughts = new bool[bitLen + 64];
        }
        else
        {
            Array.Clear(present, 0, bitLen);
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
        if (hasPreEval)
        {
            preMap = _tPreEvalIndexByDef;
            if (preMap == null || preMap.Length < bitLen)
            {
                preMap = _tPreEvalIndexByDef = new int[bitLen + 64];
                Array.Fill(preMap, -1);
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

        if (preMap != null)
        {
            ThoughtDef[] pDefs = preSlot.Defs;
            for (int i = 0; i < pDefs.Length; i++)
            {
                int dIdx = pDefs[i].index;
                if ((uint)dIdx < (uint)preMap.Length) preMap[dIdx] = -1;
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

    internal static ThoughtDef[] GetApplicableNonSocialThoughtDefs(Pawn pawn, List<ThoughtDef> allDefs, int ticksGame)
    {
        if (pawn == null || ticksGame < 0) return allDefs.ToArray();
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
                sv == ver &&
                iid == ideoId &&
                re == roleEpoch &&
                ck == contextKey &&
                FieldAccess.IsTickValid(ticksGame, exp, 1200) &&
                cachedDefs != null)
            {
                return cachedDefs;
            }
        }

        HashSet<ThoughtDef> ideoPossible = ideo?.cachedPossibleSituationalThoughts;
        List<ThoughtDef> filtered = new(32);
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

        ThoughtDef[] arr = filtered.ToArray();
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

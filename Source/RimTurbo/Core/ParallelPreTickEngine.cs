using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimTurbo.Core;

public static class ParallelPreTickEngine
{
    private enum ParallelOpKind : byte
    {
        FullPawnStepDelay = 1,
        FullPawnStepWalk = 2,
        FullPawnStepSleep = 3,
        PreTickActionsLightCommit = 4,
        VerifyAndWarmOnly = 5,
        WalkWithPreTickActions = 6,
        FullPawnStepCooldown = 7,
        CooldownWithLightCommit = 8,
        FullPawnStepWarmup = 9,
        WarmupWithLightCommit = 10
    }

    [Flags]
    private enum WarmFlags : byte
    {
        None = 0,
        VerifyEndOrFail = 1 << 0,
        MoveStat = 1 << 1,
        WorkStats = 1 << 2,
        IntervalStats = 1 << 3,
        Beauty = 1 << 4,
        Style = 1 << 5,
        SituationalThoughts = 1 << 6,
        RoomSize = 1 << 7
    }

    // Pad each item to a full 64-byte cache line so worker cores never suffer MESI false-sharing stalls on _parallelItems!
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct ParallelPawnWork
    {
        public Pawn Pawn;
        public JobDriver Driver;
        public Toil CurToil;
        public StatDef JobStat;
        public Effecter WorkerEffecter;
        public Verse.Sound.Sustainer WorkerSustainer;
        public float WalkCost;
        public ParallelOpKind Kind;
        public WarmFlags Warm;
        public bool FallbackToMain;
        public bool ReadyForLightCommit;
        public bool NeedsIntervalCommit;
        public bool NeedsHoldersCommit;
        public bool NeedsWarmupSustainerMaintain;
        public bool IsOffscreenEffecter;
        public bool UpdateMovePctOnly;
        public byte WorkerSpecialsMask; // bit 0 = pure-counter hediffs, bit 1 = gatherable body-resource comp
        public bool HasJumpPreTickAction;
        public byte WorkerCommittedIntervalDelta;
        public bool WorkerClearedInteractionsWant;
        public int PrevLastTickFinalized;
    }

    private readonly struct ToilPreActionAccessor
    {
        public readonly byte Kind; // 0 = unknown, 1 = PlaySustainerOrSound, 2 = WithEffect, 3 = JumpIf
        public readonly Func<object, Verse.Sound.Sustainer> GetSustainer;
        public readonly Func<object, Effecter> GetEffecter;
        public readonly Func<object, Func<bool>> GetJumpCond;

        public ToilPreActionAccessor(
            byte kind,
            Func<object, Verse.Sound.Sustainer> getSustainer,
            Func<object, Effecter> getEffecter,
            Func<object, Func<bool>> getJumpCond = null)
        {
            Kind = kind;
            GetSustainer = getSustainer;
            GetEffecter = getEffecter;
            GetJumpCond = getJumpCond;
        }
    }

    private static readonly ConcurrentDictionary<Type, ToilPreActionAccessor> ToilPreActionCache = new();
    private static readonly ConcurrentDictionary<ushort, bool> DefHasMoteEmitterCache = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> ClosureDelegateFieldsCache = new();
    private static readonly ConcurrentDictionary<MethodInfo, bool> MethodWorkerSafeCache = new();
    private static readonly Assembly VanillaAsm = typeof(JobDriver).Assembly;

    private struct ToilSafeSlot
    {
        public uint Seq;
        public int PawnId;
        public JobDriver Driver;
        public Toil CurToil;
        public int GlobalFailCount;
        public int EndCondCount;
        public bool IsSafe;
    }

    private struct EndCheckSlot
    {
        public uint Seq;
        public int PawnId;
        public int JobLoadId;
        public int ToilIndex;
        public int PassedTick;
    }

    private const int PawnSlotMask = 0xFFFF;
    private static readonly EndCheckSlot[] EndCheckCache = new EndCheckSlot[PawnSlotMask + 1];
    private static readonly ToilSafeSlot[] ToilSafeCache = new ToilSafeSlot[PawnSlotMask + 1];

    private static ParallelPawnWork[] _parallelItems = new ParallelPawnWork[512];
    private static int[] _pMainAnchor = new int[512];
    private static int[] _dispatchOrder = new int[512];
    private static int[] _lightDispatchTmp = new int[512];
    private static Thing[] _mainThreadThings = new Thing[4096];
    private static int _currentParallelTick = -1;
    private static int _sameTickWorldMutationTick = -1;
    private static bool _parallelAnySelected;
    private static bool _parallelEnableStats;
    private static bool _parallelEnableNeeds;
    private static volatile bool _inParallelPhase;
    private static volatile bool _simulateWorkerDeferForTest;
    private static volatile bool _anyWorkerDeferPossible;

    internal static bool InParallelPhase
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inParallelPhase;
        set
        {
            _inParallelPhase = value;
            _anyWorkerDeferPossible = value || _simulateWorkerDeferForTest;
        }
    }

    [ThreadStatic]
    internal static bool IsInParallelPreTickWorker;
    [ThreadStatic]
    private static byte _tMainThreadFlag; // 0 = unknown, 1 = main thread, 2 = background thread

    internal static bool SimulateWorkerDeferForTest
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _simulateWorkerDeferForTest;
        set
        {
            _simulateWorkerDeferForTest = value;
            _anyWorkerDeferPossible = _inParallelPhase || value;
        }
    }

    internal static bool ShouldDeferToMainThread
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _anyWorkerDeferPossible && (IsInParallelPreTickWorker || _simulateWorkerDeferForTest);
    }

    internal static bool IsMainThreadFast
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            byte f = _tMainThreadFlag;
            if (f == 0)
            {
                f = UnityData.IsInMainThread ? (byte)1 : (byte)2;
                _tMainThreadFlag = f;
            }
            return f == 1;
        }
    }

    internal static readonly Exception DeferToMainThreadSignal = new("RimTurbo_DeferToMainThread");
    private static readonly Action<int> ExecuteIndexDelegate = ExecuteAtIndex;

    private static readonly Action<Pawn> CallPawnTick =
        AccessTools.Method(typeof(Pawn), "Tick", Type.EmptyTypes).CreateDelegate<Action<Pawn>>();

    private static readonly Action<Pawn, int> CallPawnTickInterval =
        AccessTools.Method(typeof(Pawn), "TickInterval", new[] { typeof(int) }).CreateDelegate<Action<Pawn, int>>();

    private static readonly MethodInfo MiMoteTick = AccessTools.Method(typeof(Mote), "Tick", Type.EmptyTypes);
    private static readonly Action<Mote> CallMoteTick = MiMoteTick.CreateDelegate<Action<Mote>>();
    private static volatile bool _hasExtMoteTick;

    private static readonly MethodInfo MiTickListTick = AccessTools.Method(typeof(TickList), nameof(TickList.Tick));
    private static readonly MethodInfo MiWorldPawnsTick = AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.WorldPawnsTick));
    private static readonly MethodInfo MiWorldPawnsShouldMothball = AccessTools.Method(typeof(WorldPawns), "ShouldMothball");
    private static readonly MethodInfo MiWorldPawnsDefPreventingMothball = AccessTools.Method(typeof(WorldPawns), "DefPreventingMothball");
    private static readonly MethodInfo MiWorldPawnsShouldAutoTendTo = AccessTools.Method(typeof(WorldPawns), "ShouldAutoTendTo");
    private static readonly MethodInfo MiWorldPawnsDoMothball = AccessTools.Method(typeof(WorldPawns), "DoMothballProcessing");
    private static readonly MethodInfo MiWorldPawnsGetSituation = AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.GetSituation));
    private static readonly MethodInfo MiCurrentInstantBeauty = AccessTools.Method(typeof(Need_Beauty), nameof(Need_Beauty.CurrentInstantBeauty));
    private static readonly MethodInfo MiBeautyCurInstantLevel = AccessTools.PropertyGetter(typeof(Need_Beauty), nameof(Need_Beauty.CurInstantLevel));
    private static readonly MethodInfo MiLevelFromBeauty = AccessTools.Method(typeof(Need_Beauty), "LevelFromBeauty");
    private static volatile bool _hasExtTickListTick;
    private static volatile bool _hasExtCurrentInstantBeauty;

    private static readonly MethodInfo MiDriverTick = AccessTools.Method(typeof(JobDriver), nameof(JobDriver.DriverTick));
    private static readonly MethodInfo MiDriverTickInterval = AccessTools.Method(typeof(JobDriver), nameof(JobDriver.DriverTickInterval), new[] { typeof(int) });
    private static readonly MethodInfo MiThingDoTick = AccessTools.Method(typeof(Thing), "DoTick");
    private static readonly MethodInfo MiMoteTimeInterval = AccessTools.Method(typeof(Mote), "TimeInterval", new[] { typeof(float) });
    private static readonly MethodInfo MiMoteAttachedTimeInterval = AccessTools.Method(typeof(MoteAttached), "TimeInterval", new[] { typeof(float) });
    private static readonly MethodInfo MiMoteThrownTimeInterval = AccessTools.Method(typeof(MoteThrown), "TimeInterval", new[] { typeof(float) });
    private static readonly MethodInfo MiPawnUpdateRateTicks = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.UpdateRateTicks));
    private static readonly MethodInfo MiThingUpdateRateTicks = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.UpdateRateTicks));
    private static readonly MethodInfo MiThingMinTickIntervalRate = AccessTools.PropertyGetter(typeof(Thing), "MinTickIntervalRate");
    private static readonly MethodInfo MiThingMaxTickIntervalRate = AccessTools.PropertyGetter(typeof(Thing), "MaxTickIntervalRate");
    private static readonly MethodInfo MiThingUpdateRateTickOffset = AccessTools.PropertyGetter(typeof(Thing), "UpdateRateTickOffset");
    private static readonly MethodInfo MiPawnSuspended = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.Suspended));
    private static readonly MethodInfo MiThingSuspended = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Suspended));
    private static readonly Func<Thing, int> CallThingMinTickIntervalRate =
        MiThingMinTickIntervalRate?.CreateDelegate<Func<Thing, int>>();
    private static readonly Func<Thing, int> CallThingMaxTickIntervalRate =
        MiThingMaxTickIntervalRate?.CreateDelegate<Func<Thing, int>>();
    private static volatile bool _hasExtDriverTick;
    private static volatile bool _hasExtThingDoTick;
    private static volatile bool _hasExtWorldPawnsTick;
    private static volatile bool _hasExtWorldPawnsShouldAutoTend;
    private static volatile bool _hasExtWorldPawnsMothball;
    private static volatile bool _hasExtPawnUpdateRate;
    private static volatile bool _hasExtPawnSuspended;
    private static volatile bool _hasExtWorkerEffecter;

    internal static bool HasExternalPawnSuspendedPatch => _hasExtPawnSuspended;

    public static void RefreshExternalPatchFlags()
    {
        _hasExtWorkerEffecter =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(Effecter), nameof(Effecter.EffectTick), new[] { typeof(TargetInfo), typeof(TargetInfo) })) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SubEffecter_SprayerContinuous), nameof(SubEffecter.SubEffectTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SubEffecter_DrifterEmoteContinuous), nameof(SubEffecter.SubEffectTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SubEffecter_SprayerChance), nameof(SubEffecter.SubEffectTick))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(SubEffecter_SoundIntermittent), nameof(SubEffecter.SubEffectTick)));
        _hasExtMoteTick =
            ModCompatibility.HasExternalHarmonyPatch(MiMoteTick) ||
            ModCompatibility.HasExternalHarmonyPatch(MiMoteTimeInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(MiMoteAttachedTimeInterval) ||
            ModCompatibility.HasExternalHarmonyPatch(MiMoteThrownTimeInterval);
        _hasExtDriverTick =
            ModCompatibility.HasExternalHarmonyPatch(MiDriverTick) ||
            ModCompatibility.HasExternalHarmonyPatch(MiDriverTickInterval);
        _hasExtThingDoTick = ModCompatibility.HasExternalHarmonyPatch(MiThingDoTick);
        _hasExtTickListTick = ModCompatibility.HasExternalHarmonyPatch(MiTickListTick);
        _hasExtPawnUpdateRate =
            ModCompatibility.HasExternalHarmonyPatch(MiPawnUpdateRateTicks) ||
            ModCompatibility.HasExternalHarmonyPatch(MiThingUpdateRateTicks) ||
            ModCompatibility.HasExternalHarmonyPatch(MiThingMinTickIntervalRate) ||
            ModCompatibility.HasExternalHarmonyPatch(MiThingMaxTickIntervalRate) ||
            ModCompatibility.HasExternalHarmonyPatch(MiThingUpdateRateTickOffset);
        _hasExtCurrentInstantBeauty =
            ModCompatibility.HasExternalHarmonyPatch(MiCurrentInstantBeauty) ||
            ModCompatibility.HasExternalHarmonyPatch(MiBeautyCurInstantLevel) ||
            ModCompatibility.HasExternalHarmonyPatch(MiLevelFromBeauty);
        _hasExtWorldPawnsShouldAutoTend = ModCompatibility.HasExternalHarmonyPatch(MiWorldPawnsShouldAutoTendTo);
        _hasExtWorldPawnsTick =
            ModCompatibility.HasExternalHarmonyPatch(MiWorldPawnsTick) ||
            _hasExtWorldPawnsShouldAutoTend ||
            ModCompatibility.HasExternalHarmonyPatch(MiWorldPawnsDoMothball);
        _hasExtWorldPawnsMothball =
            ModCompatibility.HasExternalHarmonyPatch(MiWorldPawnsShouldMothball) ||
            ModCompatibility.HasExternalHarmonyPatch(MiWorldPawnsDefPreventingMothball) ||
            ModCompatibility.HasExternalHarmonyPatch(MiWorldPawnsGetSituation);
        _hasExtPawnSuspended =
            ModCompatibility.HasExternalHarmonyPatch(MiPawnSuspended) ||
            ModCompatibility.HasExternalHarmonyPatch(MiThingSuspended);
        Array.Clear(ToilSafeCache, 0, ToilSafeCache.Length);
        MethodWorkerSafeCache.Clear();
        ValidatedDelegateCache.Clear();
        WorkerThreadSafetyAuditor.ClearCache();
    }

    // WorldPawns fast mothball state (no strong Game ref so unloaded Game graphs are immediately GC-eligible)
    private static readonly List<Pawn> TmpWorldPawns = new(256);
    private static readonly List<Pawn> TmpDeadRemove = new(16);
    private static readonly ConcurrentDictionary<Type, bool> SimpleBaseMoteTypes = new();

    // Diagnostic counters for DeepTickProfiler
    internal static long DiagStepKindCandidate, DiagStepBuilt, DiagVerifyWarmOnly, DiagMainDirect;
    internal static long DiagFullStepDone, DiagLightCommitDone, DiagFallbackEndFail, DiagFallbackStagger, DiagFallbackCatch, DiagWarmCatch;
    internal static long DiagPartitionSwTicks, DiagPostCommitSwTicks, DiagMainPawnSwTicks, DiagMainNonPawnSwTicks, DiagMainNonPawnCalls;
    internal static string DiagFirstCatchError, DiagFirstWarmCatchError;

    public static void OnMapDeinited()
    {
        if (_currentParallelTick >= 0)
        {
            // Mid-tick map removal (e.g. PocketMap / PitGate collapse inside Phase 3 PostCommit):
            // mark world mutated for this tick and NEVER wipe active _parallelItems / _mainThreadThings while Phase 3 is iterating them!
            NotifySameTickWorldMutation();
        }
        else
        {
            _sameTickWorldMutationTick = -1;
            Array.Clear(_parallelItems, 0, _parallelItems.Length);
            Array.Clear(_mainThreadThings, 0, _mainThreadThings.Length);
        }
        Array.Clear(EndCheckCache, 0, EndCheckCache.Length);
        Array.Clear(ToilSafeCache, 0, ToilSafeCache.Length);
        ValidatedDelegateCache.Clear();
    }

    internal static bool DiagHasNoToilSafeCacheRefs()
    {
        for (int i = 0; i < ToilSafeCache.Length; i++)
        {
            if (ToilSafeCache[i].Driver != null || ToilSafeCache[i].CurToil != null) return false;
        }
        return true;
    }

    public static void ResetAll()
    {
        _currentParallelTick = -1;
        _sameTickWorldMutationTick = -1;
        // Cleared transient state
        Array.Clear(EndCheckCache, 0, EndCheckCache.Length);
        Array.Clear(ToilSafeCache, 0, ToilSafeCache.Length);
        Array.Clear(_parallelItems, 0, _parallelItems.Length);
        Array.Clear(_mainThreadThings, 0, _mainThreadThings.Length);
        TmpWorldPawns.Clear();
        TmpDeadRemove.Clear();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CheckCurrentToilEndOrFail")]
    private static extern bool CallCheckCurrentToilEndOrFail(JobDriver instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_UpdateRateTickOffset")]
    private static extern int CallUpdateRateTickOffset(Thing instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawnsAlive")]
    private static extern ref HashSet<Pawn> GetWorldPawnsAlive(WorldPawns instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawnsMothballed")]
    private static extern ref HashSet<Pawn> GetWorldPawnsMothballed(WorldPawns instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawnsDead")]
    private static extern ref HashSet<Pawn> GetWorldPawnsDead(WorldPawns instance);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ShouldMothball")]
    private static extern bool CallShouldMothball(WorldPawns instance, Pawn p);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ShouldAutoTendTo")]
    private static extern bool CallShouldAutoTendTo(WorldPawns instance, Pawn p);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DoMothballProcessing")]
    private static extern void CallDoMothballProcessing(WorldPawns instance);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotOf(int id) => (int)(((uint)id * 2654435761u) >> 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void NotifySameTickWorldMutation()
    {
        int tick = _currentParallelTick;
        if (tick >= 0)
        {
            _sameTickWorldMutationTick = tick;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool WasEndCheckPassedThisTick(Pawn pawn, JobDriver driver)
    {
        int tick = _currentParallelTick;
        if (tick < 0 || _sameTickWorldMutationTick == tick) return false;
        Job job = driver.job;
        if (job == null || FieldAccess.DriverWantBeginNextToil(driver)) return false;

        Thing tA = job.targetA.Thing;
        if (tA != null && tA.Destroyed) return false;
        Thing tB = job.targetB.Thing;
        if (tB != null && tB.Destroyed) return false;
        Thing tC = job.targetC.Thing;
        if (tC != null && tC.Destroyed) return false;

        ref EndCheckSlot ec = ref EndCheckCache[SlotOf(pawn.thingIDNumber)];
        uint seq1 = Volatile.Read(ref ec.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = ec.PawnId;
            int jid = ec.JobLoadId;
            int tidx = ec.ToilIndex;
            int pt = ec.PassedTick;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref ec.Seq) == seq1 &&
                pt == tick &&
                pid == pawn.thingIDNumber &&
                jid == job.loadID &&
                tidx == FieldAccess.DriverCurToilIndex(driver))
            {
                // Consume once atomically so any secondary DriverTick within the same tick still runs fresh checks!
                if (Interlocked.CompareExchange(ref ec.Seq, seq1 + 1u, seq1) == seq1)
                {
                    ec.PassedTick = -1;
                    Volatile.Write(ref ec.Seq, seq1 + 2u);
                    return true;
                }
            }
        }
        return false;
    }

    public static void Install(Harmony harmony)
    {
        MethodInfo miTickListTick = AccessTools.Method(typeof(TickList), nameof(TickList.Tick));
        harmony.Patch(
            miTickListTick,
            prefix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(EnsureMapsPreparedOnTickListPrefix)) { priority = Priority.First });

        harmony.Patch(
            miTickListTick,
            prefix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(TickListTickPrefix)) { priority = Priority.Last });

        harmony.Patch(
            AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.WorldPawnsTick)),
            prefix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(WorldPawnsTickPrefix)) { priority = Priority.Last });

        MethodInfo miThingDestroy = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy), new[] { typeof(DestroyMode) });
        if (miThingDestroy != null)
        {
            harmony.Patch(miThingDestroy, postfix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(OnThingDestroyPostfix)));
        }

        MethodInfo miThingIngested = AccessTools.Method(typeof(Thing), nameof(Thing.Ingested), new[] { typeof(Pawn), typeof(float) });
        if (miThingIngested != null)
        {
            harmony.Patch(miThingIngested, postfix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(OnThingIngestedPostfix)));
        }

        // Cold non-Thing state transitions that can invalidate FailOnDowned/FailOnForbidden/FailOnThingMissingDesignation/FailOnMentalState/Stance_Warmup mid-tick
        HarmonyMethod worldMutPostfix = new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(OnWorldStateMutatedPostfix));
        MethodInfo miMakeDowned = AccessTools.Method(typeof(Pawn_HealthTracker), "MakeDowned");
        if (miMakeDowned != null) harmony.Patch(miMakeDowned, postfix: worldMutPostfix);
        MethodInfo miMakeUndowned = AccessTools.Method(typeof(Pawn_HealthTracker), "MakeUndowned");
        if (miMakeUndowned != null) harmony.Patch(miMakeUndowned, postfix: worldMutPostfix);
        MethodInfo miSetDead = AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.SetDead));
        if (miSetDead != null) harmony.Patch(miSetDead, postfix: worldMutPostfix);

        MethodInfo miSetForbidden = AccessTools.PropertySetter(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden));
        if (miSetForbidden != null)
        {
            harmony.Patch(miSetForbidden,
                prefix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(CaptureForbiddenPrefix)),
                postfix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(OnForbiddenPostfix)));
        }

        MethodInfo miAddDes = AccessTools.Method(typeof(DesignationManager), nameof(DesignationManager.AddDesignation), new[] { typeof(Designation) });
        if (miAddDes != null) harmony.Patch(miAddDes, postfix: worldMutPostfix);
        MethodInfo miRemDes = AccessTools.Method(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation), new[] { typeof(Designation) });
        if (miRemDes != null) harmony.Patch(miRemDes, postfix: worldMutPostfix);

        MethodInfo miStartMental = AccessTools.Method(typeof(MentalStateHandler), nameof(MentalStateHandler.TryStartMentalState));
        if (miStartMental != null)
        {
            harmony.Patch(miStartMental, postfix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(OnBoolResultWorldStateMutatedPostfix)));
        }
        MethodInfo miClearMental = AccessTools.Method(typeof(MentalStateHandler), "ClearMentalStateDirect");
        if (miClearMental != null)
        {
            harmony.Patch(miClearMental,
                prefix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(CaptureMentalStatePrefix)),
                postfix: new HarmonyMethod(typeof(ParallelPreTickEngine), nameof(OnMentalStateClearedPostfix)));
        }
    }

    public static void OnThingDestroyPostfix(Thing __instance)
    {
        if (__instance == null || __instance is Mote || __instance is Projectile) return;
        NotifySameTickWorldMutation();
    }

    public static void OnThingIngestedPostfix()
    {
        NotifySameTickWorldMutation();
    }

    public static void OnWorldStateMutatedPostfix()
    {
        NotifySameTickWorldMutation();
    }

    public static void OnBoolResultWorldStateMutatedPostfix(bool __result)
    {
        if (__result) NotifySameTickWorldMutation();
    }

    public static void CaptureForbiddenPrefix(CompForbiddable __instance, out bool __state)
    {
        __state = __instance != null && __instance.Forbidden;
    }

    public static void OnForbiddenPostfix(CompForbiddable __instance, bool __state)
    {
        if (__instance != null && __instance.Forbidden != __state)
        {
            NotifySameTickWorldMutation();
        }
    }

    public static void CaptureMentalStatePrefix(MentalStateHandler __instance, out bool __state)
    {
        __state = __instance != null && __instance.InMentalState;
    }

    public static void OnMentalStateClearedPostfix(bool __state)
    {
        if (__state) NotifySameTickWorldMutation();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FastShouldMothball(WorldPawns wp, Pawn p)
    {
        if (_hasExtWorldPawnsMothball)
        {
            return CallShouldMothball(wp, p);
        }
        if (p.IsCaravanMember() || PawnUtility.IsTravelingInTransportPodWorldObject(p))
        {
            return false;
        }
        List<Hediff> hediffs = p.health?.hediffSet?.hediffs;
        if (hediffs == null || hediffs.Count == 0)
        {
            return true;
        }
        bool situationFetched = false;
        bool isLowPriority = false;
        for (int i = 0; i < hediffs.Count; i++)
        {
            Hediff h = hediffs[i];
            if (h.def.AlwaysAllowMothball || h.IsPermanent()) continue;
            if (h is Hediff_MissingPart mp && !mp.Bleeding) continue;
            if (!h.def.allowMothballIfLowPriorityWorldPawn) return false;
            if (!situationFetched)
            {
                WorldPawnSituation sit = wp.GetSituation(p);
                isLowPriority = sit == WorldPawnSituation.Free ||
                                sit == WorldPawnSituation.ForSaleBySettlement ||
                                sit == WorldPawnSituation.FactionLeader ||
                                sit == WorldPawnSituation.Kidnapped;
                situationFetched = true;
            }
            if (!isLowPriority) return false;
        }
        return true;
    }

    // --- WorldPawns Fast Mothball ---
    public static bool WorldPawnsTickPrefix(WorldPawns __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _hasExtWorldPawnsTick) return true;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        HashSet<Pawn> pawnsAlive = GetWorldPawnsAlive(__instance);

        if (pawnsAlive.Count > 0)
        {
            TmpWorldPawns.Clear();
            foreach (Pawn p in pawnsAlive) TmpWorldPawns.Add(p);
            bool extAutoTend = _hasExtWorldPawnsShouldAutoTend;
            for (int i = 0; i < TmpWorldPawns.Count; i++)
            {
                Pawn wp = TmpWorldPawns[i];
                try
                {
                    FastDoPawnTick(wp, ticksGame);
                }
                catch (Exception ex)
                {
                    Log.ErrorOnce("Exception ticking world pawn " + wp.ToStringSafe() + ". " + ex, wp.thingIDNumber ^ 0x4475CF1F);
                }
                // Vanilla WorldPawns.ShouldAutoTendTo checks !pawn.Dead && !pawn.Destroyed && pawn.IsHashIntervalTick(7500) first;
                // skip CallShouldAutoTendTo + try/catch on the other 7,499/7,500 ticks when unpatched!
                if (extAutoTend || (wp != null && !wp.Dead && !wp.Destroyed && wp.IsHashIntervalTick(7500)))
                {
                    try
                    {
                        if (CallShouldAutoTendTo(__instance, wp))
                        {
                            TendUtility.DoTend(null, wp, null);
                            GeneUtility.SatisfyChemicalGenes(wp);
                        }
                    }
                    catch (Exception ex2)
                    {
                        Log.ErrorOnce("Exception tending to a world pawn " + wp.ToStringSafe() + ". " + ex2, wp.thingIDNumber ^ 0x85C154);
                    }
                }
            }
            TmpWorldPawns.Clear();
        }

        if (ticksGame % 15000 == 0)
        {
            CallDoMothballProcessing(__instance);
            // Periodically release any stale Driver/Toil references in ToilSafeCache on long single-map campaigns
            Array.Clear(ToilSafeCache, 0, ToilSafeCache.Length);
        }

        if (ticksGame % 250 == 0)
        {
            HashSet<Pawn> pawnsDead = GetWorldPawnsDead(__instance);
            if (pawnsDead.Count > 0)
            {
                TmpDeadRemove.Clear();
                foreach (Pawn item in pawnsDead)
                {
                    if (item == null || item.Discarded)
                    {
                        TmpDeadRemove.Add(item);
                    }
                }
                for (int j = 0; j < TmpDeadRemove.Count; j++)
                {
                    pawnsDead.Remove(TmpDeadRemove[j]);
                }
                TmpDeadRemove.Clear();
            }
        }

        try
        {
            FieldAccess.WorldPawnsGC(__instance)?.WorldPawnGCTick();
        }
        catch (Exception ex3)
        {
            Log.Error("Error in WorldPawnGCTick(): " + ex3);
        }

        return false;
    }

    public static void EnsureMapsPreparedOnTickListPrefix(TickList __instance)
    {
        ModCompatibility.FlushExternalPatchFlagsIfDirty();
        if (!_hasExtTickListTick || !RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive) return;
        if (__instance == null || FieldAccess.TickListType(__instance) != TickerType.Normal) return;
        if (DebugSettings.fastEcology) return;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return;

        List<Map> maps = Find.Maps;
        if (maps == null) return;
        for (int i = 0; i < maps.Count; i++)
        {
            MapSpatialCache.PrepareMapForTick(maps[i], ticksGame);
        }
    }

    // --- Fused Multi-Core TickList.Tick() for TickerType.Normal ---
    public static bool TickListTickPrefix(TickList __instance)
    {
        ModCompatibility.FlushExternalPatchFlagsIfDirty();
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || ModCompatibility.IncompatibleMultiThreaderActive || _hasExtTickListTick) return true;
        if (FieldAccess.TickListType(__instance) != TickerType.Normal) return true;
        if (DebugSettings.fastEcology) return true;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        List<List<Thing>> buckets = FieldAccess.TickListBuckets(__instance);
        if (buckets == null || buckets.Count == 0) return false;
        List<Thing> normalList = buckets[0];

        List<Thing> toReg = FieldAccess.TickListToRegister(__instance);
        if (toReg.Count > 0)
        {
            for (int i = 0; i < toReg.Count; i++) normalList.Add(toReg[i]);
            toReg.Clear();
        }

        List<Thing> toDereg = FieldAccess.TickListToDeregister(__instance);
        if (toDereg.Count > 0)
        {
            for (int i = 0; i < toDereg.Count; i++) normalList.Remove(toDereg[i]);
            toDereg.Clear();
        }

        int count = normalList.Count;
        if (count == 0) return false;

        List<Map> maps = Find.Maps;
        for (int i = 0; i < maps.Count; i++)
        {
            MapSpatialCache.PrepareMapForTick(maps[i], ticksGame);
        }

        if (!RimTurboMod.Settings.enableParallelTicking)
        {
            _currentParallelTick = -1;
            _sameTickWorldMutationTick = -1;
            for (int i = 0; i < normalList.Count; i++)
            {
                Thing t = normalList[i];
                if (t == null || t.Destroyed) continue;
                if (t is Pawn singlePawn)
                {
                    SafeFastPawnDoTick(singlePawn, ticksGame);
                }
                else if (t is Mote singleMote)
                {
                    SafeFastMoteTick(singleMote, ticksGame);
                }
                else if (!FastThingCompPatches.TryFastSkipNonPawnNormalTick(t))
                {
                    SafeDoTick(t);
                }
            }
            return false;
        }

        FastStatCache.EnsureMetadataInitialized();
        FastPawnTickPatches.EnsureTimeRecordDefsInitialized();
        if (RimTurboMod.Settings.enableNeedsAndSocialFastPath)
        {
            FastPawnTickPatches.EnsureThoughtMetadataInitialized();
        }

        if (_parallelItems.Length < count)
        {
            int newCap = Math.Max(count * 2, 1024);
            _parallelItems = new ParallelPawnWork[newCap];
            _pMainAnchor = new int[newCap];
            _dispatchOrder = new int[newCap];
            _lightDispatchTmp = new int[newCap];
        }
        if (_mainThreadThings.Length < count) _mainThreadThings = new Thing[Math.Max(count * 2, 4096)];

        ParallelPawnWork[] pItems = _parallelItems;
        int[] order = _dispatchOrder;
        int[] lightTmp = _lightDispatchTmp;
        Thing[] mItems = _mainThreadThings;
        int pCount = 0;
        int heavyCount = 0;
        int lightCount = 0;
        int mCount = 0;

        int minHumanRate = 15;
        if (ModCompatibility.MultiFloorSingleMapActive)
        {
            minHumanRate = 1;
        }
        else
        {
            for (int i = 0; i < maps.Count; i++)
            {
                MapSpatialCache.MapData md = MapSpatialCache.GetOrCreate(maps[i]);
                if (md != null && md.IsCurrentDrawnMap && md.CameraUpdateRate < minHumanRate)
                {
                    minHumanRate = md.CameraUpdateRate;
                }
            }
            if (minHumanRate < 1) minHumanRate = 1;
        }

        _parallelEnableStats = RimTurboMod.Settings.enableStatCaching;
        _parallelEnableNeeds = RimTurboMod.Settings.enableNeedsAndSocialFastPath;
        _parallelAnySelected = Find.Selector?.NumSelected > 0;
        bool noAnimals = DebugSettings.noAnimals;
        _currentParallelTick = ticksGame;

        bool recording = TurboSpinPool.RecordProfileTimings;
        long tPart0 = recording ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

        // 1. O(1) Partition on Main Thread — Heavy-first dispatch eliminates straggler tail stalls while PostCommit preserves exact original TickList order!
        for (int i = 0; i < count; i++)
        {
            Thing t = normalList[i];
            if (t == null || t.Destroyed) continue;

            if (t is not Pawn pawn)
            {
                if (t is Mote)
                {
                    mItems[mCount++] = t;
                    continue;
                }
                if (FastThingCompPatches.TryFastSkipNonPawnNormalTick(t))
                {
                    continue;
                }
                mItems[mCount++] = t;
                continue;
            }

            if (!pawn.Spawned || pawn.Dead || (_hasExtPawnSuspended && pawn.Suspended) || (noAnimals && pawn.IsAnimal) || pawn.GetType() != typeof(Pawn))
            {
                mItems[mCount++] = pawn;
                continue;
            }

            int idx = pCount++;
            _pMainAnchor[idx] = mCount;
            pItems[idx].Pawn = pawn;
            int nextDelta = FieldAccess.ThingTickDelta(pawn) + 1;
            int minRate = pawn.RaceProps.Animal ? 15 : minHumanRate;
            bool isHeavy = false;
            if (nextDelta >= minRate)
            {
                int ht = ticksGame + pawn.thingIDNumber.HashOffset();
                int mod150 = ht % 150;
                if (mod150 < 0) mod150 = -mod150;
                isHeavy = mod150 < nextDelta;
                if (!isHeavy && nextDelta >= 15)
                {
                    int mod60 = ht % 60;
                    if (mod60 < 0) mod60 = -mod60;
                    isHeavy = mod60 < nextDelta;
                }
            }
            if (isHeavy)
            {
                order[heavyCount++] = idx;
            }
            else
            {
                lightTmp[lightCount++] = idx;
            }
        }

        if (lightCount > 0)
        {
            Array.Copy(lightTmp, 0, order, heavyCount, lightCount);
        }

        if (tPart0 != 0L) DiagPartitionSwTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tPart0;

        // 2. Multi-Core Parallel Classification + Cache Warming + Full/Light Pawn Step across P-cores!
        if (pCount > 0)
        {
            if (pCount >= 20)
            {
                // Wake primary-core workers right before prewarm (~20-35 us) ONLY when actual parallel pawn count >= 20 (zero spurious wakeups on <20 pawn colonies!)
                TurboSpinPool.PreWakeWorkers();
            }
            WorkerThreadSafetyAuditor.EnsureReadOnlyVanillaTablesPrewarmed();
            _ = StorageSettings.EverStorableFixedSettings();
            if (ModsConfig.AnomalyActive && Find.ResearchManager != null)
            {
                FastModdedLookupsPatches.EnsureResearchKnowledgeProjectsPrewarmed(Find.ResearchManager);
            }
            _ = Find.TickManager?.TicksAbs;
            for (int mi = 0; mi < maps.Count; mi++)
            {
                Map m = maps[mi];
                if (m?.mapTemperature != null && m.Tile.Valid)
                {
                    _ = m.mapTemperature.OutdoorTemp;
                }
            }
            FastStatCache.EnsureMetadataInitialized();
            if (_parallelEnableNeeds)
            {
                FastPawnTickPatches.EnsureThoughtMetadataInitialized();
                FastPawnTickPatches.EnsureWorkerPreEvalCapacity(pCount);
                FastColonyThoughtCache.EnsureWorkerPreObserveCapacity(pCount);
            }
            _sameTickWorldMutationTick = -1;
            int lightBatch = lightCount >= 320 ? 10 : (lightCount >= 140 ? 6 : 4);
            InParallelPhase = true;
            try
            {
                TurboSpinPool.ParallelForTwoTier(pCount, heavyCount, 1, lightBatch, ExecuteIndexDelegate);
            }
            finally
            {
                InParallelPhase = false;
                TurboSpinPool.EndPreWake();
            }

            if (_parallelEnableNeeds)
            {
                FastPawnTickPatches.PublishWorkerPreEvalThoughts(pCount, ticksGame);
                FastColonyThoughtCache.PublishWorkerPreObserve(pCount, ticksGame);
            }

            long tCommit0 = recording ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            int[] anchors = _pMainAnchor;
            int mCursor = 0;
            try
            {
                for (int i = 0; i < pCount; i++)
                {
                    int targetM = anchors[i];
                    while (mCursor < targetM)
                    {
                        ExecuteMainThreadThingItem(ref mItems[mCursor++], ticksGame, recording);
                    }

                    ref ParallelPawnWork item = ref pItems[i];
                    if (item.FallbackToMain)
                    {
                        long t0 = recording ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                        SafeFastPawnDoTick(item.Pawn, ticksGame);
                        if (t0 != 0L) DiagMainPawnSwTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    }
                    else
                    {
                        Pawn cPawn = item.Pawn;
                        if (cPawn == null || cPawn.Destroyed) continue;
                        bool cSpawned = cPawn.Spawned;
                        if ((!cSpawned || _hasExtPawnSuspended) && cPawn.Suspended)
                        {
                            // Pawn entered a suspended container (e.g. CryptosleepCasket) earlier in Phase 3: skip spawned/job commits per vanilla Pawn.Tick
                            continue;
                        }
                        bool cDead = cPawn.Dead;
                        if (!cDead && cPawn.stances?.stunner != null && cPawn.stances.stunner.Stunned)
                        {
                            cPawn.stances.stunner.StunHandlerTick();
                            cDead = cPawn.Dead;
                        }

                        bool mutatedThisTick = _sameTickWorldMutationTick == ticksGame;
                        bool warmupCancelled = false;
                        if (mutatedThisTick &&
                            (item.Kind == ParallelOpKind.FullPawnStepWarmup || item.Kind == ParallelOpKind.WarmupWithLightCommit))
                        {
                            warmupCancelled = SafeReverifyWarmupTarget(cPawn);
                            cDead = cPawn.Dead;
                        }
                        if (!warmupCancelled && item.NeedsWarmupSustainerMaintain && !cPawn.Destroyed && !cDead && cPawn.stances?.curStance is Stance_Warmup swMaint)
                        {
                            MaintainWarmupVisuals(swMaint);
                        }
                        if (item.ReadyForLightCommit)
                        {
                            SafeCommitPreTickActionsOnly(cPawn, item.Driver, item.CurToil, ticksGame, warmupCancelled);
                        }
                        else if (cPawn.jobs != null && cPawn.jobs.curDriver != item.Driver && !cDead && (cPawn.Spawned || !cPawn.IsWorldPawn()))
                        {
                            // Pawn was interrupted into a new job earlier in Phase 3 (e.g. damage -> Flee/ExtinguishSelf/Downed): tick the new driver & zero jobsGivenThisTick!
                            cPawn.jobs.JobTrackerTick();
                            cDead = cPawn.Dead;
                        }
                        else if (mutatedThisTick ||
                                 (item.CurToil != null && item.CurToil.defaultCompleteMode == ToilCompleteMode.FinishedBusy && cPawn.stances != null && !cPawn.stances.FullBodyBusy))
                        {
                            SafeReverifyFullStepEndOrFail(cPawn, item.Driver, item.CurToil, item.HasJumpPreTickAction, warmupCancelled);
                            cDead = cPawn.Dead;
                        }
                        if (!item.ReadyForLightCommit && !cPawn.Destroyed && !cDead && cPawn.mindState?.mentalStateHandler?.CurState != null)
                        {
                            bool cSpNow = cPawn.Spawned;
                            FieldAccess.PawnDrawerField(cPawn)?.renderer?.EffectersTick(((!cSpNow || _hasExtPawnSuspended) && cPawn.Suspended) || (!cSpNow && cPawn.IsWorldPawn()));
                        }
                        if (item.NeedsIntervalCommit)
                        {
                            SafeCommitIntervalOnly(cPawn, ticksGame);
                        }
                        else
                        {
                            if (item.WorkerCommittedIntervalDelta > 0 &&
                                cPawn.jobs != null &&
                                (cPawn.jobs.curDriver != item.Driver ||
                                 cPawn.jobs.curJob == null ||
                                 !IsDriverAtToil(item.Driver, item.CurToil) ||
                                 FieldAccess.DriverWantBeginNextToil(item.Driver)) &&
                                !cPawn.Destroyed &&
                                !cPawn.Dead)
                            {
                                bool cSpCatch = cPawn.Spawned;
                                if (!((!cSpCatch || _hasExtPawnSuspended) && cPawn.Suspended) && (cSpCatch || !cPawn.IsWorldPawn()))
                                {
                                    SafeCatchUpWorkerIntervalJobChange(
                                        cPawn,
                                        item.WorkerCommittedIntervalDelta,
                                        item.PrevLastTickFinalized,
                                        item.WorkerClearedInteractionsWant,
                                        ticksGame);
                                }
                            }
                            if (item.NeedsHoldersCommit)
                            {
                                SafeCommitHoldersOnly(cPawn, ticksGame);
                            }
                        }
                    }
                }
                if (tCommit0 != 0L) DiagPostCommitSwTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tCommit0;

                while (mCursor < mCount)
                {
                    ExecuteMainThreadThingItem(ref mItems[mCursor++], ticksGame, recording);
                }
            }
            finally
            {
                _currentParallelTick = -1;
                Array.Clear(pItems, 0, pCount);
                if (mCursor < mCount)
                {
                    Array.Clear(mItems, mCursor, mCount - mCursor);
                }
            }
        }
        else
        {
            TurboSpinPool.EndPreWake();
            _sameTickWorldMutationTick = -1;
            for (int i = 0; i < mCount; i++)
            {
                ExecuteMainThreadThingItem(ref mItems[i], ticksGame, recording);
            }
        }

        _currentParallelTick = -1;
        _sameTickWorldMutationTick = -1;
        if (ticksGame > 0 && ticksGame % 15000 == 0)
        {
            Array.Clear(ToilSafeCache, 0, ToilSafeCache.Length);
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExecuteMainThreadThingItem(ref Thing slot, int ticksGame, bool recording)
    {
        Thing mt = slot;
        slot = null;
        if (mt == null || mt.Destroyed) return;
        if (mt is Pawn mp)
        {
            long t0 = recording ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            SafeFastPawnDoTick(mp, ticksGame);
            if (t0 != 0L) DiagMainPawnSwTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        else if (mt is Mote mm)
        {
            SafeFastMoteTick(mm, ticksGame);
        }
        else
        {
            long t0 = recording ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            SafeDoTick(mt);
            if (t0 != 0L)
            {
                DiagMainNonPawnSwTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                DiagMainNonPawnCalls++;
            }
        }
    }

    private static void ExecuteAtIndex(int dispatchIndex)
    {
        int index = _dispatchOrder[dispatchIndex];
        ref ParallelPawnWork item = ref _parallelItems[index];
        int ticksGame = _currentParallelTick;
        Pawn pawn = item.Pawn;
        if (pawn == null || pawn.Destroyed || pawn.Dead) return;

        IsInParallelPreTickWorker = true;
        try
        {
            if (TryBuildParallelPawnItem(pawn, ticksGame, _parallelAnySelected, _parallelEnableStats, _parallelEnableNeeds, out ParallelPawnWork built, out bool needsMainCommit))
            {
                item = built;
                if (needsMainCommit)
                {
                    item.FallbackToMain = true;
                }
                ExecutePawnWork(ref item, ticksGame, index);
            }
            else
            {
                item.FallbackToMain = true;
            }
        }
        catch
        {
            item.FallbackToMain = true;
        }
        finally
        {
            IsInParallelPreTickWorker = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetPawnRateFast(Pawn pawn, MapSpatialCache.MapData mapData)
    {
        if (_hasExtPawnUpdateRate || pawn.GetType() != typeof(Pawn))
        {
            int extRate = pawn.UpdateRateTicks;
            int minRate = CallThingMinTickIntervalRate != null ? CallThingMinTickIntervalRate(pawn) : 1;
            int maxRate = CallThingMaxTickIntervalRate != null ? CallThingMaxTickIntervalRate(pawn) : 15;
            return extRate < minRate ? minRate : (extRate > maxRate ? maxRate : extRate);
        }
        if (pawn.RaceProps.Animal) return 15;
        if (!ModCompatibility.MultiFloorSingleMapActive)
        {
            if (mapData != null)
            {
                if (!mapData.IsCurrentDrawnMap) return 15;
                return mapData.PaddedCameraRect.Contains(pawn.Position) ? mapData.CameraUpdateRate : 15;
            }
            if (!pawn.Spawned && pawn.MapHeld == null) return 15;
        }
        int rate = pawn.UpdateRateTicks;
        return rate < 1 ? 1 : (rate > 15 ? 15 : rate);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FastDoPawnTick(Pawn pawn, int ticksGame)
    {
        if (_hasExtThingDoTick || pawn.GetType() != typeof(Pawn))
        {
            pawn.DoTick();
            return;
        }
        if (pawn.Destroyed) return;

        // O(1) non-interval fast-path for unspawned world pawns: skips no-op Pawn.Tick() (and its expensive
        // Pawn.get_Suspended -> WorldPawns.GetSituation scan) on all 14/15 non-interval ticks!
        if (!pawn.Spawned &&
            !pawn.Dead &&
            !_hasExtPawnUpdateRate &&
            !_hasExtPawnSuspended &&
            !_hasExtWorldPawnsMothball &&
            !ModCompatibility.MultiFloorSingleMapActive &&
            pawn.IsWorldPawn())
        {
            int wpRate = (pawn.RaceProps.Animal || pawn.ParentHolder == null) ? 15 : GetPawnRateFast(pawn, null);
            int nextDelta = FieldAccess.ThingTickDelta(pawn) + 1;
            bool isInterval = nextDelta >= wpRate || GenTicks.IsTickInterval(CallUpdateRateTickOffset(pawn), wpRate);
            if (FastPawnTickPatches.CanFastSkipUnspawnedWorldPawnTick(pawn, ticksGame))
            {
                if (!isInterval)
                {
                    FieldAccess.ThingTickDelta(pawn) = nextDelta;
                    if (FastPawnTickPatches.PawnHasTickableHeldThingThisTick(pawn, ticksGame))
                    {
                        FastPawnTickPatches.TickPawnHoldersFast(pawn, ticksGame);
                    }
                    return;
                }
                FieldAccess.ThingTickDelta(pawn) = nextDelta;
                CallPawnTickInterval(pawn, nextDelta);
                FieldAccess.ThingTickDelta(pawn) = 0;
                if (!pawn.Destroyed)
                {
                    FastPawnTickPatches.TickPawnHoldersFast(pawn, ticksGame);
                }
                return;
            }
        }

        CallPawnTick(pawn);
        if (pawn.Destroyed) return;

        ref int tickDelta = ref FieldAccess.ThingTickDelta(pawn);
        tickDelta++;
        Map map = pawn.Spawned ? pawn.Map : null;
        int rate = GetPawnRateFast(pawn, map != null ? MapSpatialCache.GetOrCreate(map) : null);

        if (tickDelta >= rate || GenTicks.IsTickInterval(CallUpdateRateTickOffset(pawn), rate))
        {
            CallPawnTickInterval(pawn, tickDelta);
            tickDelta = 0;
        }

        if (!pawn.Destroyed)
        {
            FastPawnTickPatches.TickPawnHoldersFast(pawn, ticksGame);
        }
    }

    private static bool IsSimpleBaseMote(Type t)
    {
        if (t == typeof(MoteThrown) || t == typeof(MoteAttached)) return false;
        return SimpleBaseMoteTypes.GetOrAdd(t, static type =>
        {
            if (typeof(MoteThrown).IsAssignableFrom(type) || typeof(MoteAttached).IsAssignableFrom(type)) return false;
            MethodInfo mTick = type.GetMethod("Tick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (mTick != null && mTick.DeclaringType != typeof(Mote)) return false;
            MethodInfo mInterval = type.GetMethod("TimeInterval", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(float) }, null);
            if (mInterval != null && mInterval.DeclaringType != typeof(Mote)) return false;
            PropertyInfo pEnd = type.GetProperty("EndOfLife", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (pEnd?.GetMethod != null && pEnd.GetMethod.DeclaringType != typeof(Mote)) return false;
            return true;
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SafeFastMoteTick(Mote mote, int ticksGame)
    {
        try
        {
            if (mote.Destroyed) return;
            if (_hasExtMoteTick)
            {
                CallMoteTick(mote);
                return;
            }

            Type mType = mote.GetType();
            bool isSimple = IsSimpleBaseMote(mType);
            bool isOffscreenAttached = false;
            if (!isSimple &&
                !ModCompatibility.MultiFloorSingleMapActive &&
                mType == typeof(MoteAttached) &&
                !mote.def.mote.attachedToHead &&
                mote.Spawned &&
                mote.Map != null)
            {
                MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(mote.Map);
                if (mData != null && mData.PreparedTick == ticksGame &&
                    (!mData.IsCurrentDrawnMap || !mData.PaddedCameraRect.ExpandedBy(4).Contains(mote.Position)))
                {
                    isOffscreenAttached = true;
                }
            }

            if (isSimple || isOffscreenAttached)
            {
                MoteProperties mp = mote.def.mote;
                if (!mp.realTime)
                {
                    float ageSecs = (ticksGame - mote.spawnTick - mote.pausedTicks) * (1f / 60f);
                    if (ageSecs >= mp.Lifespan)
                    {
                        CallMoteTick(mote);
                        return;
                    }
                    if (mp.needsMaintenance)
                    {
                        int lastMaint = FieldAccess.MoteLastMaintainTick(mote);
                        if (ticksGame > lastMaint && (!mp.fadeOutUnmaintained || ticksGame - lastMaint > mp.fadeOutTime.SecondsToTicks()))
                        {
                            CallMoteTick(mote);
                            return;
                        }
                    }
                    if (mp.growthRate != 0f)
                    {
                        float delta = mp.growthRate * (1f / 60f);
                        Vector3 ls = mote.linearScale;
                        mote.linearScale = new Vector3(Mathf.Max(ls.x + delta, 0.0001f), ls.y, Mathf.Max(ls.z + delta, 0.0001f));
                    }
                    if (mp.scalers != null)
                    {
                        mote.curvedScale = mp.scalers.ScaleAtTime(ageSecs);
                    }
                    if (isOffscreenAttached && mote.link1.Linked)
                    {
                        bool activeLink = !mote.link1.Target.ThingDestroyed &&
                                          (mote.detachAfterTicks == -1 || ticksGame - mote.spawnTick < mote.detachAfterTicks);
                        if (activeLink)
                        {
                            mote.link1.UpdateDrawPos();
                            if (mote.link1.rotateWithTarget && mote.link1.Target.Thing != null)
                            {
                                mote.Rotation = mote.link1.Target.Thing.Rotation;
                            }
                        }
                        mote.exactPosition = mote.link1.LastDrawPos + mp.attachedDrawOffset;
                        IntVec3 tp = mote.exactPosition.ToIntVec3();
                        if (mote.Spawned && !tp.InBounds(mote.Map))
                        {
                            mote.Destroy();
                            return;
                        }
                        if (tp != mote.Position)
                        {
                            mote.Position = tp;
                        }
                    }
                }
                if (!mote.animationPaused)
                {
                    FieldAccess.MoteCurrentAnimationTick(mote)++;
                }
                if (mote.paused)
                {
                    mote.pausedTicks++;
                }
                return;
            }

            if (mType == typeof(MoteThrown) && mote.Spawned && mote.Map != null)
            {
                MoteThrown mt = (MoteThrown)mote;
                MoteProperties mp = mt.def.mote;
                if (!mp.realTime && mp.speedPerTime == 0f)
                {
                    const float dt = 1f / 60f;
                    float ageSecs = (ticksGame - mt.spawnTick - mt.pausedTicks) * dt;
                    if (ageSecs < mp.Lifespan)
                    {
                        bool maintOk = true;
                        if (mp.needsMaintenance)
                        {
                            int lastMaint = FieldAccess.MoteLastMaintainTick(mt);
                            if (ticksGame > lastMaint && (!mp.fadeOutUnmaintained || ticksGame - lastMaint > mp.fadeOutTime.SecondsToTicks()))
                            {
                                maintOk = false;
                            }
                        }

                        if (maintOk)
                        {
                            ref Vector3 vel = ref FieldAccess.MoteThrownVelocity(mt);
                            bool flying = mt.airTimeLeft > 0f;
                            bool skidding = !flying && (vel.x * vel.x + vel.z * vel.z) > 0.0001f;
                            Vector3 nextPos = mt.exactPosition;
                            bool sameCellSafe = true;

                            if (flying || skidding)
                            {
                                nextPos = mt.exactPosition + vel * dt;
                                if (new IntVec3(nextPos) != mt.Position)
                                {
                                    sameCellSafe = false;
                                }
                                else if (flying && mt.airTimeLeft <= dt && !mp.landSound.NullOrUndefined())
                                {
                                    sameCellSafe = false;
                                }
                            }

                            if (sameCellSafe)
                            {
                                if (mp.growthRate != 0f)
                                {
                                    float g = mp.growthRate * dt;
                                    Vector3 ls = mt.linearScale;
                                    mt.linearScale = new Vector3(Mathf.Max(ls.x + g, 0.0001f), ls.y, Mathf.Max(ls.z + g, 0.0001f));
                                }
                                if (mp.scalers != null)
                                {
                                    mt.curvedScale = mp.scalers.ScaleAtTime(ageSecs);
                                }
                                if (flying || skidding)
                                {
                                    mt.exactPosition = nextPos;
                                    if (mp.rotateTowardsMoveDirection && vel != default)
                                    {
                                        mt.exactRotation = vel.AngleFlat();
                                    }
                                    else
                                    {
                                        mt.exactRotation += mt.rotationRate * dt;
                                    }
                                    vel += mp.acceleration * dt;
                                    if (mt.airTimeLeft > 0f)
                                    {
                                        mt.airTimeLeft -= dt;
                                        if (mt.airTimeLeft < 0f)
                                        {
                                            mt.airTimeLeft = 0f;
                                        }
                                    }
                                    if (mt.airTimeLeft <= 0f && (vel.x * vel.x + vel.z * vel.z) > 0.0001f)
                                    {
                                        float sm = FieldAccess.MoteSkidSpeedMult(mt);
                                        mt.Speed *= sm;
                                        mt.rotationRate *= sm;
                                        if (mt.Speed < 0.02f)
                                        {
                                            mt.Speed = 0f;
                                        }
                                    }
                                }
                                if (!mt.animationPaused)
                                {
                                    FieldAccess.MoteCurrentAnimationTick(mt)++;
                                }
                                if (mt.paused)
                                {
                                    mt.pausedTicks++;
                                }
                                return;
                            }
                        }
                    }
                }
            }

            CallMoteTick(mote);
        }
        catch (Exception value)
        {
            LogTickException(mote, value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDriverAtToil(JobDriver driver, Toil expectedToil)
    {
        List<Toil> toils = FieldAccess.DriverToils(driver);
        int idx = FieldAccess.DriverCurToilIndex(driver);
        return (uint)idx < (uint)toils.Count && toils[idx] == expectedToil;
    }

    private static bool SafeReverifyWarmupTarget(Pawn pawn)
    {
        if (pawn == null || pawn.Destroyed || pawn.Dead) return false;
        Pawn_StanceTracker stances = pawn.stances;
        if (stances == null || stances.stunner.Stunned || stances.curStance is not Stance_Warmup sw) return false;
        LocalTargetInfo ft = sw.focusTarg;
        if (!ft.HasThing) return false;
        Thing fThing = ft.Thing;
        bool lostLos = sw.verb != null && pawn.Spawned && !sw.verb.CanHitTargetFrom(pawn.Position, ft);
        if (fThing == null || fThing.Destroyed || !fThing.Spawned || lostLos ||
            (!FieldAccess.WarmupTargetStartedDowned(sw) && fThing is Pawn fp && fp.Downed))
        {
            try
            {
                stances.SetStance(new Stance_Mobile());
                return true;
            }
            catch (Exception value)
            {
                LogTickException(pawn, value);
            }
        }
        return false;
    }

    private static void SafeReverifyFullStepEndOrFail(Pawn pawn, JobDriver driver, Toil curToil, bool hasJumpPreTick, bool warmupCancelled)
    {
        if (pawn == null || pawn.Destroyed || pawn.Dead || driver == null || curToil == null) return;
        Pawn_JobTracker jobs = pawn.jobs;
        if (jobs == null || jobs.curDriver != driver || !IsDriverAtToil(driver, curToil) || FieldAccess.DriverWantBeginNextToil(driver)) return;
        bool hasEndConds = (driver.globalFailConditions != null && driver.globalFailConditions.Count > 0) ||
                           (curToil.endConditions != null && curToil.endConditions.Count > 0);
        bool finishedBusyNow = curToil.defaultCompleteMode == ToilCompleteMode.FinishedBusy && pawn.stances != null && !pawn.stances.FullBodyBusy;
        if (!hasEndConds && !hasJumpPreTick && !finishedBusyNow)
        {
            return;
        }
        try
        {
            if (hasEndConds && CallCheckCurrentToilEndOrFail(driver))
            {
                // Vanilla 1.7 JobTrackerTick only zeroes jobsGivenThisTick; FinalizeTick runs solely in JobTrackerTickInterval (calling it per-tick double-counts jobs).
                FieldAccess.JobsGivenThisTick(jobs) = 0;
                FieldAccess.JobsGivenThisTickTextual(jobs) = "";
                return;
            }
            if (finishedBusyNow)
            {
                driver.ReadyForNextToil();
                FieldAccess.JobsGivenThisTick(jobs) = 0;
                FieldAccess.JobsGivenThisTickTextual(jobs) = "";
                return;
            }
            if (hasJumpPreTick)
            {
                List<Action> preActions = curToil.preTickActions;
                if (preActions != null)
                {
                    Job startingJob = jobs.curJob;
                    int startingJobId = startingJob?.loadID ?? -1;
                    for (int i = 0; i < preActions.Count; i++)
                    {
                        Action act = preActions[i];
                        object target = act?.Target;
                        if (target == null) continue;
                        ToilPreActionAccessor acc = ResolveToilPreActionAccessor(target.GetType());
                        if (acc.Kind == 3)
                        {
                            Func<bool> jumpCond = acc.GetJumpCond(target);
                            if (jumpCond != null && jumpCond())
                            {
                                act();
                                Job nowJob = jobs.curJob;
                                if (nowJob != startingJob || (nowJob != null && nowJob.loadID != startingJobId) || !IsDriverAtToil(driver, curToil) || FieldAccess.DriverWantBeginNextToil(driver))
                                {
                                    FieldAccess.JobsGivenThisTick(jobs) = 0;
                                    FieldAccess.JobsGivenThisTickTextual(jobs) = "";
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (Exception driverEx)
        {
            JobUtility.TryStartErrorRecoverJob(pawn, "Exception in JobDriver fixed tick for pawn " + pawn.ToStringSafe(), driverEx, driver);
            FieldAccess.JobsGivenThisTick(jobs) = 0;
            FieldAccess.JobsGivenThisTickTextual(jobs) = "";
        }
    }

    private static void SafeCommitPreTickActionsOnly(Pawn pawn, JobDriver driver, Toil curToil, int ticksGame, bool warmupCancelled)
    {
        if (pawn == null || pawn.Destroyed || pawn.Dead) return;
        bool spawned = pawn.Spawned;
        if ((!spawned || _hasExtPawnSuspended) && pawn.Suspended) return;
        try
        {
            Pawn_JobTracker jobs = pawn.jobs;
            if (jobs != null && (spawned || !pawn.IsWorldPawn()))
            {
                if (!_hasExtDriverTick && driver != null && jobs.curDriver == driver && IsDriverAtToil(driver, curToil) && !FieldAccess.DriverWantBeginNextToil(driver))
                {
                    bool maintainJobMote = false;
                    try
                    {
                        driver.ticksLeftThisToil--;
                        driver.debugTicksSpentThisToil++;
                        bool hasEndConds = (driver.globalFailConditions != null && driver.globalFailConditions.Count > 0) ||
                                           (curToil.endConditions != null && curToil.endConditions.Count > 0);
                        bool endedByReCheck = _sameTickWorldMutationTick == ticksGame && hasEndConds && CallCheckCurrentToilEndOrFail(driver);
                        if (!endedByReCheck)
                        {
                            if (curToil.defaultCompleteMode == ToilCompleteMode.Delay && driver.ticksLeftThisToil <= 0)
                            {
                                driver.ReadyForNextToil();
                            }
                            else if (curToil.defaultCompleteMode == ToilCompleteMode.FinishedBusy && pawn.stances != null && !pawn.stances.FullBodyBusy)
                            {
                                driver.ReadyForNextToil();
                            }
                            else
                            {
                                Job startingJob = jobs.curJob;
                                int startingJobId = startingJob?.loadID ?? -1;
                                List<Action> preActions = curToil.preTickActions;
                                bool changed = false;
                                if (preActions != null)
                                {
                                    for (int i = 0; i < preActions.Count; i++)
                                    {
                                        preActions[i]();
                                        Job nowJob = jobs.curJob;
                                        if (nowJob != startingJob || (nowJob != null && nowJob.loadID != startingJobId) || !IsDriverAtToil(driver, curToil) || FieldAccess.DriverWantBeginNextToil(driver))
                                        {
                                            changed = true;
                                            break;
                                        }
                                    }
                                }
                                if (!changed)
                                {
                                    curToil.tickAction?.Invoke();
                                    Job postTickJob = jobs.curJob;
                                    bool jobChangedInTick = postTickJob != startingJob || (postTickJob != null && postTickJob.loadID != startingJobId);
                                    if (!jobChangedInTick)
                                    {
                                        maintainJobMote = true;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception driverEx)
                    {
                        maintainJobMote = false;
                        JobUtility.TryStartErrorRecoverJob(pawn, "Exception in JobDriver fixed tick for pawn " + pawn.ToStringSafe(), driverEx, driver);
                    }
                    if (maintainJobMote)
                    {
                        driver.job?.mote?.Maintain();
                    }
                    FieldAccess.JobsGivenThisTick(jobs) = 0;
                    FieldAccess.JobsGivenThisTickTextual(jobs) = "";
                }
                else
                {
                    jobs.JobTrackerTick();
                }
            }

            if (!pawn.Destroyed)
            {
                if (pawn.InMentalState)
                {
                    bool spNow = pawn.Spawned;
                    FieldAccess.PawnDrawerField(pawn)?.renderer?.EffectersTick(((!spNow || _hasExtPawnSuspended) && pawn.Suspended) || (!spNow && pawn.IsWorldPawn()));
                }
                FieldAccess.ThingTickDelta(pawn)++;
            }
        }
        catch (Exception value)
        {
            LogTickException(pawn, value);
        }
    }

    private static void SafeCommitHoldersOnly(Pawn pawn, int ticksGame)
    {
        if (pawn == null || pawn.Destroyed) return;
        try
        {
            FastPawnTickPatches.TickPawnHoldersFast(pawn, ticksGame);
        }
        catch (Exception value)
        {
            LogTickException(pawn, value);
        }
    }

    private static void SafeCatchUpWorkerIntervalJobChange(
        Pawn pawn,
        int ivDelta,
        int prevLastTickFinalized,
        bool workerClearedInteractionsWant,
        int ticksGame)
    {
        if (pawn == null || pawn.Destroyed || pawn.Dead) return;
        bool spawned = pawn.Spawned;
        if ((!spawned || _hasExtPawnSuspended) && pawn.Suspended) return;
        try
        {
            Pawn_JobTracker jobs = pawn.jobs;
            if (jobs != null && (spawned || !pawn.IsWorldPawn()))
            {
                // Restore pre-worker lastTickFinalized so vanilla JobTrackerTickInterval -> FinalizeTick() computes num >= 1
                // and never leaks a sticky entry into jobsGivenRecentTicks at UpdateRateTicks == 1!
                FieldAccess.JobTrackerLastTickFinalized(jobs) = prevLastTickFinalized;
                jobs.JobTrackerTickInterval(ivDelta);
            }
            if (!pawn.Destroyed && !pawn.Dead)
            {
                Pawn_MindState ms = pawn.mindState;
                if (ms != null)
                {
                    if (!pawn.GetPosture().Laying())
                    {
                        ms.applyBedThoughtsTick = 0;
                    }
                    if (pawn.equipment?.Primary != null || (pawn.IsFighting() && jobs?.curJob?.def != JobDefOf.Wait_Combat))
                    {
                        ms.lastCombatantTick = ticksGame;
                    }
                }
                if (pawn.interactions != null)
                {
                    if (workerClearedInteractionsWant)
                    {
                        FieldAccess.InteractionsWantsRandom(pawn.interactions) = true;
                    }
                    bool wantsNow = FieldAccess.InteractionsWantsRandom(pawn.interactions);
                    bool shouldRoll60 = pawn.IsHashIntervalTick(60, ivDelta) &&
                                        ticksGame > FieldAccess.InteractionsLastTime(pawn.interactions) + 320 &&
                                        pawn.Awake();
                    if ((wantsNow || shouldRoll60) && !pawn.IsHashIntervalTick(91, ivDelta))
                    {
                        pawn.interactions.InteractionsTrackerTickInterval(ivDelta);
                    }
                }
            }
        }
        catch (Exception value)
        {
            LogTickException(pawn, value);
        }
    }

    private static void SafeCommitIntervalOnly(Pawn pawn, int ticksGame)
    {
        if (pawn == null || pawn.Destroyed) return;
        try
        {
            int delta = FieldAccess.ThingTickDelta(pawn);
            if (delta < 1) delta = 1;
            CallPawnTickInterval(pawn, delta);
            FieldAccess.ThingTickDelta(pawn) = 0;
            if (!pawn.Destroyed)
            {
                FastPawnTickPatches.TickPawnHoldersFast(pawn, ticksGame);
            }
        }
        catch (Exception value)
        {
            LogTickException(pawn, value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SafeFastPawnDoTick(Pawn pawn, int ticksGame)
    {
        try
        {
            FastDoPawnTick(pawn, ticksGame);
        }
        catch (Exception value)
        {
            LogTickException(pawn, value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SafeDoTick(Thing thing)
    {
        try
        {
            thing.DoTick();
        }
        catch (Exception value)
        {
            LogTickException(thing, value);
        }
    }

    private static void LogTickException(Thing thing, Exception value)
    {
        string loc = thing.Spawned ? $" (at {thing.Position})" : "";
        if (Prefs.DevMode)
        {
            Log.Error($"Exception ticking {thing.ToStringSafe()}{loc}: {value}");
        }
        else
        {
            Log.ErrorOnce($"Exception ticking {thing.ToStringSafe()}{loc}. Suppressing further errors. Exception: {value}", thing.thingIDNumber ^ 0x22627165);
        }
    }

    private static ToilPreActionAccessor ResolveToilPreActionAccessor(Type targetType)
    {
        return ToilPreActionCache.GetOrAdd(targetType, static t =>
        {
            if (t.DeclaringType == typeof(ToilJumpConditions))
            {
                FieldInfo fJump = null;
                FieldInfo[] jFields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < jFields.Length; i++)
                {
                    if (jFields[i].FieldType == typeof(Func<bool>))
                    {
                        fJump = jFields[i];
                        break;
                    }
                }
                if (fJump != null)
                {
                    var dm = new System.Reflection.Emit.DynamicMethod("RimTurbo_GetToilJumpCond", typeof(Func<bool>), new[] { typeof(object) }, t, skipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                    il.Emit(System.Reflection.Emit.OpCodes.Castclass, t);
                    il.Emit(System.Reflection.Emit.OpCodes.Ldfld, fJump);
                    il.Emit(System.Reflection.Emit.OpCodes.Ret);
                    return new ToilPreActionAccessor(3, null, null, (Func<object, Func<bool>>)dm.CreateDelegate(typeof(Func<object, Func<bool>>)));
                }
                return default;
            }

            if (t.DeclaringType != typeof(ToilEffects))
            {
                return default;
            }
            FieldInfo fEff = null;
            FieldInfo fSus = null;
            FieldInfo[] fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType == typeof(Effecter)) fEff = fields[i];
                else if (fields[i].FieldType == typeof(Verse.Sound.Sustainer)) fSus = fields[i];
            }
            if (fEff != null)
            {
                var dm = new System.Reflection.Emit.DynamicMethod("RimTurbo_GetToilEffecter", typeof(Effecter), new[] { typeof(object) }, t, skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                il.Emit(System.Reflection.Emit.OpCodes.Castclass, t);
                il.Emit(System.Reflection.Emit.OpCodes.Ldfld, fEff);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
                return new ToilPreActionAccessor(2, null, (Func<object, Effecter>)dm.CreateDelegate(typeof(Func<object, Effecter>)));
            }
            if (fSus != null)
            {
                var dm = new System.Reflection.Emit.DynamicMethod("RimTurbo_GetToilSustainer", typeof(Verse.Sound.Sustainer), new[] { typeof(object) }, t, skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                il.Emit(System.Reflection.Emit.OpCodes.Castclass, t);
                il.Emit(System.Reflection.Emit.OpCodes.Ldfld, fSus);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
                return new ToilPreActionAccessor(1, (Func<object, Verse.Sound.Sustainer>)dm.CreateDelegate(typeof(Func<object, Verse.Sound.Sustainer>)), null);
            }
            return default;
        });
    }

    private static FieldInfo[] GetClosureDelegateFields(Type targetType)
    {
        return ClosureDelegateFieldsCache.GetOrAdd(targetType, static t =>
        {
            FieldInfo[] all = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            List<FieldInfo> delFields = null;
            for (int i = 0; i < all.Length; i++)
            {
                if (typeof(Delegate).IsAssignableFrom(all[i].FieldType))
                {
                    delFields ??= new List<FieldInfo>(2);
                    delFields.Add(all[i]);
                }
            }
            return delFields == null ? Array.Empty<FieldInfo>() : delFields.ToArray();
        });
    }

    private static bool IsMethodDeclaredInSafeVanillaOwner(MethodInfo mi)
    {
        return MethodWorkerSafeCache.GetOrAdd(mi, static m =>
        {
            Type decl = m.DeclaringType;
            if (decl == null || decl.Assembly != VanillaAsm) return false;
            if (ModCompatibility.HasExternalHarmonyPatch(m)) return false;

            Type root = decl;
            while (root.DeclaringType != null) root = root.DeclaringType;
            string rn = root.Name;
            if (root == typeof(Room) ||
                typeof(RoomStatWorker).IsAssignableFrom(root) ||
                root == typeof(WealthWatcher) ||
                root == typeof(QuestUtility) ||
                root == typeof(QuestManager) ||
                root == typeof(RegionTraverser) ||
                root == typeof(FloodFiller) ||
                root == typeof(ItemAvailability) ||
                root == typeof(Pawn_RelationsTracker) ||
                root == typeof(LovePartnerRelationUtility) ||
                rn.Contains("Lord", StringComparison.Ordinal) ||
                rn.Contains("Quest", StringComparison.Ordinal))
            {
                return false;
            }
            return WorkerThreadSafetyAuditor.IsToilPredicateMethodGraphWorkerSafe(m);
        });
    }

    private static readonly object BoxedSafeDelegate = new();
    private static readonly object BoxedUnsafeDelegate = new();
    private static readonly ConditionalWeakTable<Delegate, object> ValidatedDelegateCache = new();

    private static bool IsWorkerSafePredicate(Delegate del, int depth = 0)
    {
        if (del == null || depth > 3) return false;
        if (depth == 0 && ValidatedDelegateCache.TryGetValue(del, out object cachedVerdict))
        {
            return ReferenceEquals(cachedVerdict, BoxedSafeDelegate);
        }

        bool safe;
        if (del.HasSingleTarget)
        {
            safe = IsWorkerSafePredicateSingle(del, depth);
        }
        else
        {
            safe = true;
            Delegate[] invList = del.GetInvocationList();
            for (int i = 0; i < invList.Length; i++)
            {
                if (!IsWorkerSafePredicateSingle(invList[i], depth + 1))
                {
                    safe = false;
                    break;
                }
            }
        }

        if (depth == 0)
        {
            ValidatedDelegateCache.TryAdd(del, safe ? BoxedSafeDelegate : BoxedUnsafeDelegate);
        }
        return safe;
    }

    private static bool IsWorkerSafePredicateSingle(Delegate del, int depth)
    {
        if (del == null || depth > 3) return false;
        if (!IsMethodDeclaredInSafeVanillaOwner(del.Method)) return false;

        object target = del.Target;
        if (target == null) return true;

        Type tt = target.GetType();
        if (tt.Assembly != VanillaAsm) return false;

        FieldInfo[] delFields = GetClosureDelegateFields(tt);
        for (int i = 0; i < delFields.Length; i++)
        {
            if (delFields[i].GetValue(target) is Delegate inner && !IsWorkerSafePredicate(inner, depth + 1))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreToilConditionsWorkerSafe(Pawn pawn, JobDriver driver, Toil curToil)
    {
        if (driver.GetType().Assembly != VanillaAsm) return false;
        int gCount = driver.globalFailConditions?.Count ?? 0;
        int eCount = curToil.endConditions?.Count ?? 0;
        if (gCount == 0 && eCount == 0) return true;

        int slotIdx = SlotOf(pawn.thingIDNumber);
        ref ToilSafeSlot slot = ref ToilSafeCache[slotIdx];
        uint seq1 = Volatile.Read(ref slot.Seq);
        if ((seq1 & 1u) == 0u)
        {
            int pid = slot.PawnId;
            JobDriver cd = slot.Driver;
            Toil ct = slot.CurToil;
            int gc = slot.GlobalFailCount;
            int ec = slot.EndCondCount;
            bool safe = slot.IsSafe;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref slot.Seq) == seq1 &&
                pid == pawn.thingIDNumber &&
                ReferenceEquals(cd, driver) &&
                ReferenceEquals(ct, curToil) &&
                gc == gCount &&
                ec == eCount)
            {
                return safe;
            }
        }

        bool computed = IsWorkerSafeConditionList(driver.globalFailConditions) &&
                        IsWorkerSafeConditionList(curToil.endConditions);

        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = pawn.thingIDNumber;
            slot.Driver = driver;
            slot.CurToil = curToil;
            slot.GlobalFailCount = gCount;
            slot.EndCondCount = eCount;
            slot.IsSafe = computed;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
        return computed;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MarkToilConditionsDeferred(Pawn pawn, JobDriver driver, Toil curToil)
    {
        if (pawn == null || driver == null || curToil == null || _simulateWorkerDeferForTest) return;
        int gCount = driver.globalFailConditions?.Count ?? 0;
        int eCount = curToil.endConditions?.Count ?? 0;
        ref ToilSafeSlot slot = ref ToilSafeCache[SlotOf(pawn.thingIDNumber)];
        uint cur = Volatile.Read(ref slot.Seq);
        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref slot.Seq, cur + 1u, cur) == cur)
        {
            slot.PawnId = pawn.thingIDNumber;
            slot.Driver = driver;
            slot.CurToil = curToil;
            slot.GlobalFailCount = gCount;
            slot.EndCondCount = eCount;
            slot.IsSafe = false;
            Volatile.Write(ref slot.Seq, cur + 2u);
        }
    }

    private static bool IsWorkerSafeConditionList(List<Func<JobCondition>> conds)
    {
        if (conds == null || conds.Count == 0) return true;
        for (int i = 0; i < conds.Count; i++)
        {
            if (!IsWorkerSafePredicate(conds[i])) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNoOpTickAction(JobDriver driver, Toil curToil)
    {
        if (curToil.tickAction == null) return true;
        if (driver.GetType() == typeof(JobDriver_DoBill) && curToil.debugName == "DoRecipeWork")
        {
            Thing targB = driver.job.GetTarget(TargetIndex.B).Thing;
            if (targB is UnfinishedThing && targB.Destroyed) return false;

            Thing targA = driver.job.GetTarget(TargetIndex.A).Thing;
            if (targA is not IBillGiverWithTickAction) return true;
            if (targA is Building_WorkTable wt)
            {
                Type wtType = wt.GetType();
                if ((wtType == typeof(Building_WorkTable) || (wtType == typeof(Building_WorkTable_HeatPush) && !wt.IsHashIntervalTick(30))) &&
                    wt.CanWorkWithoutFuel &&
                    !DefHasMoteEmitterCache.GetOrAdd(wt.def.shortHash, _ => wt.def.HasComp(typeof(CompMoteEmitter))))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryVerifyWorkerSafePreTickActions(
        JobDriver driver,
        Toil curToil,
        Pawn pawn,
        MapSpatialCache.MapData mapData,
        int ticksGame,
        out Effecter workerEff,
        out Verse.Sound.Sustainer workerSus,
        out bool isOffscreen,
        out bool hasJumpPreTick)
    {
        workerEff = null;
        workerSus = null;
        isOffscreen = false;
        hasJumpPreTick = false;
        List<Action> preActions = curToil.preTickActions;
        if (preActions == null || preActions.Count == 0) return true;

        if (driver.GetType() == typeof(JobDriver_Goto) && !driver.job.exitMapOnArrival && preActions.Count == 1)
        {
            return true;
        }

        if (preActions.Count > 6)
        {
            return false;
        }

        isOffscreen = !ModCompatibility.MultiFloorSingleMapActive &&
                      (!mapData.IsCurrentDrawnMap || !mapData.PaddedCameraRect.ExpandedBy(12).Contains(pawn.Position));
        if (isOffscreen &&
            driver.job != null &&
            driver.job.targetA.IsValid &&
            driver.job.targetA.Cell.InBounds(pawn.Map) &&
            (driver.job.targetA.Cell - pawn.Position).LengthHorizontalSquared > 25)
        {
            isOffscreen = false;
        }

        bool pbOrSymbolOffscreen = false;
        if (!ModCompatibility.MultiFloorSingleMapActive)
        {
            if (!mapData.IsCurrentDrawnMap)
            {
                pbOrSymbolOffscreen = true;
            }
            else
            {
                CellRect cam6 = mapData.PaddedCameraRect.ExpandedBy(6);
                bool aNear = cam6.Contains(pawn.Position);
                bool bNear = driver.job != null && driver.job.targetA.IsValid && cam6.Contains(driver.job.targetA.Cell);
                pbOrSymbolOffscreen = !aNear && !bNear;
            }
        }

        for (int i = 0; i < preActions.Count; i++)
        {
            object target = preActions[i]?.Target;
            if (target == null) return false;

            ToilPreActionAccessor acc = ResolveToilPreActionAccessor(target.GetType());
            if (acc.Kind == 1)
            {
                Verse.Sound.Sustainer s = acc.GetSustainer(target);
                if (s == null || s.Ended || s.info.Maintenance != Verse.Sound.MaintenanceType.PerTick || workerSus != null) return false;
                workerSus = s;
            }
            else if (acc.Kind == 2)
            {
                if (_hasExtWorkerEffecter || OverlayAndSpeedPatches.HasExternalProgressBarPatch || OverlayAndSpeedPatches.HasExternalInteractSymbolPatch)
                {
                    return false;
                }
                Effecter eff = acc.GetEffecter(target);
                if (eff == null || workerEff != null) return false;
                List<SubEffecter> children = eff.children;
                for (int c = 0; c < children.Count; c++)
                {
                    SubEffecter child = children[c];
                    if (child is SubEffecter_CameraShake) return false;
                    if (child is SubEffecter_Sustainer ses)
                    {
                        Verse.Sound.Sustainer es = FieldAccess.SubEffecterSustainerField(ses);
                        if (es == null || es.Ended || es.info.Maintenance != Verse.Sound.MaintenanceType.PerTick) return false;
                        continue;
                    }

                    // Always validate concrete SubEffecter type (both on-screen and off-screen) and preserve 3D positional audio!
                    Type ct = child.GetType();
                    SubEffecterDef cDef = child.def;
                    bool drawsOffscreen = (cDef.moteDef != null && cDef.moteDef.drawOffscreen) ||
                                          (cDef.fleckDef != null && cDef.fleckDef.drawOffscreen);

                    if (ct == typeof(SubEffecter_SoundIntermittent))
                    {
                        if (FieldAccess.SoundIntermTicksUntil((SubEffecter_SoundIntermittent)child) <= 1) return false;
                    }
                    else if (ct == typeof(SubEffecter_SprayerContinuous))
                    {
                        if (isOffscreen)
                        {
                            if (drawsOffscreen) return false;
                        }
                        else
                        {
                            var sc = (SubEffecter_SprayerContinuous)child;
                            if (FieldAccess.SprayerContMoteCount(sc) < sc.def.maxMoteCount && FieldAccess.SprayerContTicksUntilMote(sc) <= 1) return false;
                        }
                    }
                    else if (ct == typeof(SubEffecter_DrifterEmoteContinuous))
                    {
                        if (isOffscreen)
                        {
                            if (drawsOffscreen) return false;
                        }
                        else if (FieldAccess.DrifterContTicksUntilMote((SubEffecter_DrifterEmoteContinuous)child) <= 1)
                        {
                            return false;
                        }
                    }
                    else if (ct == typeof(SubEffecter_SprayerChance))
                    {
                        if (isOffscreen && drawsOffscreen) return false;
                        if (!isOffscreen || cDef.soundDef != null)
                        {
                            var sch = (SubEffecter_SprayerChance)child;
                            if (ticksGame >= FieldAccess.SprayerChanceLastSpawned(sch) + cDef.chancePeriodTicks &&
                                ticksGame < FieldAccess.SprayerChanceLifespanMax(sch) &&
                                FieldAccess.SprayerChanceTicksUntil(sch) <= 1)
                            {
                                return false;
                            }
                        }
                    }
                    else if (ct == typeof(SubEffecter_InteractSymbol))
                    {
                        if ((!pbOrSymbolOffscreen || drawsOffscreen) && FieldAccess.SubEffecterInteractMote((SubEffecter_InteractSymbol)child) == null) return false;
                    }
                    else if (ct == typeof(SubEffecter_ProgressBar))
                    {
                        MoteProgressBar pbMote = ((SubEffecter_ProgressBar)child).mote;
                        bool zoomedOutProgressBar =
                            !pbOrSymbolOffscreen &&
                            !drawsOffscreen &&
                            RimTurboMod.Settings.enableFrameOptimizations &&
                            !ModCompatibility.MultiFloorSingleMapActive &&
                            !OverlayAndSpeedPatches.HasExternalMoteProgressBarPatch &&
                            mapData.IsZoomedOutBeyondClosest &&
                            cDef.moteDef?.thingClass == typeof(MoteProgressBar) &&
                            (pbMote == null || !pbMote.alwaysShow);
                        if (pbOrSymbolOffscreen && !drawsOffscreen)
                        {
                            if (pbMote == null || pbMote.Spawned) return false;
                        }
                        else if (zoomedOutProgressBar)
                        {
                            if (pbMote == null || pbMote.Spawned) return false;
                        }
                        else if (pbMote == null || !pbMote.Spawned)
                        {
                            return false;
                        }
                    }
                    else if (ct != typeof(SubEffecter_SprayerTriggered) &&
                             ct != typeof(SubEffecter_DrifterEmoteTriggered) &&
                             ct != typeof(SubEffecter_SoundTriggered))
                    {
                        return false;
                    }
                }
                workerEff = eff;
            }
            else if (acc.Kind == 3)
            {
                Func<bool> jumpCond = acc.GetJumpCond(target);
                if (jumpCond == null || !IsWorkerSafePredicate(jumpCond) || jumpCond()) return false;
                hasJumpPreTick = true;
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepWorkerEffecter(Effecter eff, bool isOffscreen)
    {
        List<SubEffecter> children = eff.children;
        for (int c = 0; c < children.Count; c++)
        {
            SubEffecter child = children[c];
            if (child is SubEffecter_Sustainer ses)
            {
                Verse.Sound.Sustainer es = FieldAccess.SubEffecterSustainerField(ses);
                if (es != null && !es.Ended) es.Maintain();
            }
            else if (child is SubEffecter_SoundIntermittent si)
            {
                FieldAccess.SoundIntermTicksUntil(si)--;
            }
            else if (child is SubEffecter_SprayerChance sch)
            {
                if (!isOffscreen || sch.def.soundDef != null)
                {
                    FieldAccess.SprayerChanceTicksUntil(sch)--;
                }
            }
            else if (!isOffscreen)
            {
                if (child is SubEffecter_SprayerContinuous sc)
                {
                    if (FieldAccess.SprayerContMoteCount(sc) < sc.def.maxMoteCount) FieldAccess.SprayerContTicksUntilMote(sc)--;
                }
                else if (child is SubEffecter_DrifterEmoteContinuous dc)
                {
                    FieldAccess.DrifterContTicksUntilMote(dc)--;
                }
            }
        }
    }

    private static bool TryBuildParallelPawnItem(
        Pawn pawn,
        int ticksGame,
        bool anySelected,
        bool enableStats,
        bool enableNeeds,
        out ParallelPawnWork work,
        out bool needsMainCommit)
    {
        work = default;
        needsMainCommit = true;
        if (!pawn.Spawned || pawn.Dead || (_hasExtPawnSuspended && pawn.Suspended) || pawn.GetType() != typeof(Pawn)) return false;

        Map map = pawn.Map;
        MapSpatialCache.MapData mapData = MapSpatialCache.GetOrCreate(map);

        int nextDelta = FieldAccess.ThingTickDelta(pawn) + 1;
        int rate = GetPawnRateFast(pawn, mapData);
        bool runsInterval = nextDelta >= rate || GenTicks.IsTickInterval(CallUpdateRateTickOffset(pawn), rate);

        Pawn_JobTracker jobs = pawn.jobs;
        JobDriver driver = jobs?.curDriver;
        Toil curToil = null;
        bool validToil = false;
        if (driver != null && !driver.ended && driver.job != null && driver.job == jobs.curJob && !FieldAccess.DriverWantBeginNextToil(driver))
        {
            List<Toil> toils = FieldAccess.DriverToils(driver);
            int toilIdx = FieldAccess.DriverCurToilIndex(driver);
            if ((uint)toilIdx < (uint)toils.Count)
            {
                curToil = toils[toilIdx];
                validToil = curToil != null;
            }
        }

        Pawn_PathFollower pather = pawn.pather;
        bool isMoving = pather != null && FieldAccess.PatherMoving(pather);
        Pawn_StanceTracker stances = pawn.stances;
        bool fullBodyBusy = stances != null && stances.FullBodyBusy;
        bool multiFloor = ModCompatibility.MultiFloorSingleMapActive;
        bool endCondsWorkerSafe = validToil && AreToilConditionsWorkerSafe(pawn, driver, curToil);

        // Try Full Parallel Step or Light PreTickActions-Only Step when not on rare tick (even if runsInterval == true, Phase 1 runs on Worker Core!)
        if (validToil &&
            endCondsWorkerSafe &&
            !multiFloor &&
            !FastPawnTickPatches.HasExternalParallelBlockingTickPatch &&
            !FastPawnTickPatches.HasExternalPerTickSpecialPatch &&
            !pawn.IsHashIntervalTick(250) &&
            !pawn.InMentalState &&
            stances != null &&
            (!anySelected || pawn.Faction == Faction.OfPlayer) &&
            mapData != null &&
            !mapData.HasActiveBloodRain &&
            pather != null &&
            !pather.debugDisabled &&
            FastThingCompPatches.PawnHasNoPerTickComps(pawn, out bool precheckedGatherComp))
        {
            int posIdx = map.cellIndices.CellToIndex(pawn.Position);
            bool noCollide = (!pawn.mindState.anyCloseHostilesRecently && !pawn.IsShambler) || pawn.Downed;
            bool safeOnCell = noCollide ||
                              ((uint)posIdx < (uint)mapData.PawnCountPerCell.Length &&
                               (mapData.PawnCountPerCell[posIdx] <= 1 || FastPawnTickPatches.HasNoCollidingPawnAtFast(pawn, driver.job, driver, posIdx, map, ticksGame, standingOnlyAndUseId: true)));
            if (safeOnCell)
            {
                ParallelOpKind stepKind = 0;
                float walkCost = 0f;
                bool noJobMote = driver.job.mote == null;
                bool hasWarmupSustainer = false;
                Effecter workerEff = null;
                Verse.Sound.Sustainer workerSus = null;
                bool isOffscreenEff = false;
                bool hasJumpPreTick = false;
                bool walkModeOk = curToil.defaultCompleteMode == ToilCompleteMode.PatherArrival ||
                                  curToil.defaultCompleteMode == ToilCompleteMode.Never ||
                                  (curToil.defaultCompleteMode == ToilCompleteMode.Delay && driver.ticksLeftThisToil > 1);

                bool updateMovePctOnly = false;
                if (!fullBodyBusy)
                {
                    bool hasNoOpPreTick = noJobMote &&
                                          IsNoOpTickAction(driver, curToil) &&
                                          TryVerifyWorkerSafePreTickActions(driver, curToil, pawn, mapData, ticksGame, out workerEff, out workerSus, out isOffscreenEff, out hasJumpPreTick);

                    if (hasNoOpPreTick)
                    {
                        if (!isMoving)
                        {
                            if (pather.curPath == null)
                            {
                                if ((curToil.defaultCompleteMode == ToilCompleteMode.Delay && driver.ticksLeftThisToil > 1) ||
                                    curToil.defaultCompleteMode == ToilCompleteMode.Never)
                                {
                                    stepKind = ParallelOpKind.FullPawnStepDelay;
                                }
                            }
                        }
                        else if (walkModeOk && pather.curPath != null && pather.curPathRequest == null)
                        {
                            if (TryCheckMidCellWalkSafe(pawn, driver, pather, map, mapData, ticksGame, noCollide, out walkCost))
                            {
                                stepKind = ParallelOpKind.FullPawnStepWalk;
                            }
                        }
                    }
                    else if (!isMoving && pather.curPath == null)
                    {
                        if (noJobMote &&
                            curToil.preTickActions == null &&
                            curToil.tickAction != null &&
                            curToil.defaultCompleteMode == ToilCompleteMode.Never &&
                            driver.GetType() == typeof(JobDriver_LayDown) &&
                            driver.asleep &&
                            !pawn.IsHashIntervalTick(15) &&
                            !pawn.IsHashIntervalTick(100) &&
                            !pawn.IsHashIntervalTick(211) &&
                            !pawn.IsHashIntervalTick(2500) &&
                            (pawn.mindState == null || pawn.mindState.applyBedThoughtsTick == 0 || ticksGame < pawn.mindState.applyBedThoughtsTick) &&
                            (!FastStatCache.HasExternalOuterStatPatch ||
                             !(driver.job.GetTarget(TargetIndex.A).Thing is Building_Bed sb &&
                               sb.def.statBases != null &&
                               sb.def.statBases.StatListContains(StatDefOf.BedRestEffectiveness))))
                        {
                            stepKind = ParallelOpKind.FullPawnStepSleep;
                        }
                        else if ((curToil.defaultCompleteMode == ToilCompleteMode.Delay && driver.ticksLeftThisToil > 1) ||
                                 curToil.defaultCompleteMode == ToilCompleteMode.Never)
                        {
                            stepKind = ParallelOpKind.PreTickActionsLightCommit;
                        }
                    }
                    else if (isMoving &&
                             walkModeOk &&
                             pather.curPath != null &&
                             pather.curPathRequest == null)
                    {
                        if (TryCheckMidCellWalkSafe(pawn, driver, pather, map, mapData, ticksGame, noCollide, out walkCost))
                        {
                            stepKind = ParallelOpKind.WalkWithPreTickActions;
                        }
                    }
                }
                else if (stances.curStance != null &&
                         !stances.stunner.Stunned &&
                         ((curToil.defaultCompleteMode == ToilCompleteMode.Delay && driver.ticksLeftThisToil > 1) ||
                          curToil.defaultCompleteMode == ToilCompleteMode.Never ||
                          curToil.defaultCompleteMode == ToilCompleteMode.FinishedBusy ||
                          (isMoving && curToil.defaultCompleteMode == ToilCompleteMode.PatherArrival)))
                {
                    bool busyPatherSafe = !isMoving;
                    if (isMoving)
                    {
                        IntVec3 busyNext = pather.nextCell;
                        if ((uint)busyNext.x < (uint)map.Size.x && (uint)busyNext.z < (uint)map.Size.z &&
                            FastPawnTickPatches.IsSafeNextEdifice(map.edificeGrid[map.cellIndices.CellToIndex(busyNext)], onWorker: true))
                        {
                            busyPatherSafe = true;
                            updateMovePctOnly = true;
                        }
                    }
                    if (busyPatherSafe)
                    {
                        Type stType = stances.curStance.GetType();
                        if (stType == typeof(Stance_Cooldown) && ((Stance_Cooldown)stances.curStance).ticksLeft > 1)
                        {
                            stepKind = (curToil.preTickActions == null && curToil.tickAction == null && noJobMote)
                                ? ParallelOpKind.FullPawnStepCooldown
                                : ParallelOpKind.CooldownWithLightCommit;
                        }
                        else if (stType == typeof(Stance_Warmup))
                        {
                            Stance_Warmup sw = (Stance_Warmup)stances.curStance;
                            if (sw.ticksLeft > 1 &&
                                !FieldAccess.WarmupNeedsReInit(sw) &&
                                FieldAccess.WarmupEffecter(sw) == null)
                            {
                                hasWarmupSustainer = FieldAccess.WarmupSustainer(sw) != null ||
                                                     FieldAccess.WarmupAimLineMote(sw) != null ||
                                                     FieldAccess.WarmupAimTargetMote(sw) != null ||
                                                     FieldAccess.WarmupAimChargeMote(sw) != null;
                                stepKind = (curToil.preTickActions == null && curToil.tickAction == null && noJobMote)
                                    ? ParallelOpKind.FullPawnStepWarmup
                                    : ParallelOpKind.WarmupWithLightCommit;
                            }
                        }
                    }
                }

                if (stepKind != 0 && TurboSpinPool.RecordProfileTimings) Interlocked.Increment(ref DiagStepKindCandidate);
                if (stepKind != 0 && FastPawnTickPatches.PawnHasNoPerTickSpecials(pawn, isMoving, ticksGame, out byte workerSpecialsMask, alreadyCheckedPerTickComps: true, precomputedHasGatherComp: precheckedGatherComp))
                {
                    WarmFlags stepWarm = WarmFlags.None;
                    bool canWarmWorkerStats = enableStats && !FastStatCache.HasExternalStatWorkerPatch;
                    bool canWarmSpatialStats = !FastStatCache.HasExternalOuterStatPatch && !FastStatCache.HasExternalUncacheableStatPatch;
                    if (canWarmWorkerStats && isMoving && pather.nextCellCostLeft <= 4f)
                    {
                        stepWarm |= WarmFlags.MoveStat;
                    }
                    if (runsInterval)
                    {
                        bool is150 = pawn.IsHashIntervalTick(150, nextDelta);
                        if (canWarmWorkerStats && (is150 || pawn.IsHashIntervalTick(60, nextDelta)))
                        {
                            stepWarm |= WarmFlags.IntervalStats;
                        }
                        if (enableNeeds)
                        {
                            if (is150)
                            {
                                if (!multiFloor && canWarmSpatialStats && !MapSpatialCache.HasExternalBeautyPatch && !_hasExtCurrentInstantBeauty && pawn.needs?.beauty != null)
                                    stepWarm |= WarmFlags.Beauty;
                                if (!multiFloor && !FastColonyThoughtCache.HasExternalRoomSizePatch && pawn.needs?.roomsize != null)
                                    stepWarm |= WarmFlags.RoomSize;
                                if (!multiFloor && !FastPawnTickPatches.HasExternalSituationalThoughtCreationPatch && pawn.needs?.mood?.thoughts?.situational != null)
                                    stepWarm |= WarmFlags.SituationalThoughts;
                            }
                            if (!multiFloor && canWarmSpatialStats && !MapSpatialCache.HasExternalStyleDominancePatch && ModsConfig.IdeologyActive && pawn.Ideo != null && pawn.IsHashIntervalTick(900, nextDelta))
                            {
                                stepWarm |= WarmFlags.Style;
                            }
                        }
                    }

                    bool needsHolders = FastPawnTickPatches.PawnHasTickableHeldThingThisTick(pawn, ticksGame);
                    needsMainCommit = false;
                    work = new ParallelPawnWork
                    {
                        Pawn = pawn,
                        Driver = driver,
                        CurToil = curToil,
                        WorkerEffecter = workerEff,
                        WorkerSustainer = workerSus,
                        WalkCost = walkCost,
                        Kind = stepKind,
                        Warm = stepWarm,
                        FallbackToMain = false,
                        ReadyForLightCommit = false,
                        NeedsIntervalCommit = runsInterval,
                        NeedsHoldersCommit = needsHolders,
                        NeedsWarmupSustainerMaintain = hasWarmupSustainer,
                        IsOffscreenEffecter = isOffscreenEff,
                        UpdateMovePctOnly = updateMovePctOnly,
                        WorkerSpecialsMask = workerSpecialsMask,
                        HasJumpPreTickAction = hasJumpPreTick
                    };
                    return true;
                }
            }
        }

        // Otherwise pawn commits on Main Thread — pack CheckCurrentToilEndOrFail + Stat/Beauty/Style/SituationalThought work onto Worker Cores!
        WarmFlags flags = WarmFlags.None;
        StatDef jobStat = null;

        if (!multiFloor && !FastPawnTickPatches.HasExternalCheckCurrentToilEndOrFail && validToil && endCondsWorkerSafe &&
            ((driver.globalFailConditions != null && driver.globalFailConditions.Count > 0) ||
             (curToil.endConditions != null && curToil.endConditions.Count > 0)))
        {
            // Never pre-cache VerifyEndOrFail on toil-transition ticks (Delay with ticksLeftThisToil <= 1,
            // Instant, FinishedBusy, Undefined, or PatherArrival nearing cell arrival) so any same-tick
            // transition into an initAction (e.g. FinalizeIngest) always runs fresh main-thread end/fail checks.
            ToilCompleteMode completeMode = curToil.defaultCompleteMode;
            bool nonTransitionToil = completeMode == ToilCompleteMode.Never ||
                                     (completeMode == ToilCompleteMode.Delay && driver.ticksLeftThisToil > 1) ||
                                     (completeMode == ToilCompleteMode.PatherArrival && isMoving && pather.nextCellCostLeft > ComputeCostToPay(pawn, pather) + 0.05f);
            if (nonTransitionToil)
            {
                flags |= WarmFlags.VerifyEndOrFail;
            }
        }

        bool canWarmStats = enableStats && !FastStatCache.HasExternalStatWorkerPatch;
        bool canWarmSpatial = !FastStatCache.HasExternalOuterStatPatch && !FastStatCache.HasExternalUncacheableStatPatch;
        if (canWarmStats && isMoving && pather.nextCellCostLeft <= 4f)
        {
            flags |= WarmFlags.MoveStat;
        }

        if (runsInterval)
        {
            bool is150 = pawn.IsHashIntervalTick(150, nextDelta);
            if (canWarmStats)
            {
                if (is150 || pawn.IsHashIntervalTick(60, nextDelta))
                {
                    flags |= WarmFlags.IntervalStats;
                }
                Job curJob = pawn.CurJob;
                if (curJob != null && pawn.RaceProps.Humanlike)
                {
                    JobDef jd = curJob.def;
                    if (jd == JobDefOf.Repair || jd == JobDefOf.FinishFrame || jd == JobDefOf.Deconstruct || jd == JobDefOf.BuildRoof)
                        jobStat = StatDefOf.ConstructionSpeed;
                    else if (jd == JobDefOf.Sow || jd == JobDefOf.Harvest || jd == JobDefOf.HarvestDesignated || jd == JobDefOf.CutPlant)
                        jobStat = StatDefOf.PlantWorkSpeed;
                    else if (jd == JobDefOf.Research)
                        jobStat = StatDefOf.ResearchSpeed;
                    else if (jd == JobDefOf.DoBill)
                        jobStat = StatDefOf.GeneralLaborSpeed;

                    flags |= WarmFlags.WorkStats;
                }
            }
            if (enableNeeds)
            {
                if (is150)
                {
                    if (!multiFloor && canWarmSpatial && !MapSpatialCache.HasExternalBeautyPatch && !_hasExtCurrentInstantBeauty && pawn.needs?.beauty != null)
                    {
                        flags |= WarmFlags.Beauty;
                    }
                    if (!multiFloor && !FastColonyThoughtCache.HasExternalRoomSizePatch && pawn.needs?.roomsize != null)
                    {
                        flags |= WarmFlags.RoomSize;
                    }
                    if (!multiFloor && !FastPawnTickPatches.HasExternalSituationalThoughtCreationPatch && pawn.needs?.mood?.thoughts?.situational != null)
                    {
                        flags |= WarmFlags.SituationalThoughts;
                    }
                }
                if (!multiFloor && canWarmSpatial && !MapSpatialCache.HasExternalStyleDominancePatch && ModsConfig.IdeologyActive && pawn.Ideo != null && pawn.IsHashIntervalTick(900, nextDelta))
                {
                    flags |= WarmFlags.Style;
                }
            }
        }

        if (flags == WarmFlags.None) return false;

        work = new ParallelPawnWork
        {
            Pawn = pawn,
            Driver = driver,
            CurToil = curToil,
            JobStat = jobStat,
            Kind = ParallelOpKind.VerifyAndWarmOnly,
            Warm = flags
        };
        return true;
    }

    internal static bool DiagHas2DUnsafeWarmFlags(Pawn pawn, int ticksGame)
    {
        if (!TryBuildParallelPawnItem(pawn, ticksGame, anySelected: false, enableStats: true, enableNeeds: true, out ParallelPawnWork work, out _))
        {
            return false;
        }
        return (work.Warm & (WarmFlags.VerifyEndOrFail | WarmFlags.SituationalThoughts | WarmFlags.Beauty | WarmFlags.RoomSize | WarmFlags.Style)) != 0;
    }

    internal static bool DiagHasVerifyEndOrFailFlag(Pawn pawn, int ticksGame)
    {
        if (!TryBuildParallelPawnItem(pawn, ticksGame, anySelected: false, enableStats: true, enableNeeds: true, out ParallelPawnWork work, out _))
        {
            return false;
        }
        return (work.Warm & WarmFlags.VerifyEndOrFail) != 0;
    }

    internal static byte DiagClassifyParallelOpKind(Pawn pawn, int ticksGame)
    {
        if (!TryBuildParallelPawnItem(pawn, ticksGame, anySelected: false, enableStats: true, enableNeeds: true, out ParallelPawnWork work, out _))
        {
            return 0;
        }
        return (byte)work.Kind;
    }

    private static void MaintainWarmupVisuals(Stance_Warmup sw)
    {
        var sus = FieldAccess.WarmupSustainer(sw);
        if (sus != null && !sus.Ended) sus.Maintain();

        Mote lineMote = FieldAccess.WarmupAimLineMote(sw);
        Mote targMote = FieldAccess.WarmupAimTargetMote(sw);
        Mote chgMote = FieldAccess.WarmupAimChargeMote(sw);
        if ((lineMote != null || targMote != null || chgMote != null) && sw.verb?.Caster != null && sw.verb.Caster.Spawned)
        {
            Thing caster = sw.verb.Caster;
            Vector3 targCenter = sw.focusTarg.CenterVector3;
            Vector3 aimDir = targCenter - caster.DrawPos;
            aimDir.y = 0f;
            aimDir.Normalize();
            float exactRot = aimDir.AngleFlat();
            bool stunned = sw.stanceTracker.stunner.Stunned;

            if (lineMote != null)
            {
                lineMote.paused = stunned;
                lineMote.Maintain();
                float? fixedLen = sw.verb.verbProps.aimingLineMoteFixedLength;
                Vector3 tp = fixedLen.HasValue ? (caster.DrawPos + aimDir * fixedLen.Value) : targCenter;
                IntVec3 cell = tp.ToIntVec3();
                ((MoteDualAttached)lineMote).UpdateTargets(caster, new TargetInfo(cell, caster.Map), Vector3.zero, tp - cell.ToVector3Shifted());
            }
            if (targMote != null)
            {
                targMote.paused = stunned;
                targMote.exactPosition = targCenter;
                targMote.exactRotation = exactRot;
                targMote.Maintain();
            }
            if (chgMote != null)
            {
                chgMote.paused = stunned;
                chgMote.exactRotation = exactRot;
                chgMote.exactPosition = caster.Position.ToVector3Shifted() + aimDir * sw.verb.verbProps.aimingChargeMoteOffset;
                chgMote.Maintain();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCheckMidCellWalkSafe(Pawn pawn, JobDriver driver, Pawn_PathFollower pather, Map map, MapSpatialCache.MapData mapData, int ticksGame, bool noCollide, out float walkCost)
    {
        walkCost = 0f;
        if (FastPawnTickPatches.HasExternalPatherAtDestOrNeedNewPathPatch || FastWorkAndSearchPatches.HasExternalCanReachImmediatePatch)
        {
            return false;
        }
        LocalTargetInfo dest = FieldAccess.PatherDestination(pather);
        PathEndMode peMode = FieldAccess.PatherPeMode(pather);
        int minSafeDistSq = FastPawnTickPatches.ComputeMinSafeDistSq(dest, peMode);
        IntVec3 nextCell = pather.nextCell;
        if (dest.IsValid && nextCell.InBounds(map) &&
            ((pawn.Position - dest.Cell).LengthHorizontalSquared > minSafeDistSq ||
             !ReachabilityImmediate.CanReachImmediate(pawn.Position, dest, map, peMode, pawn)))
        {
            if (pawn.IsHashIntervalTick(30) && FastPawnTickPatches.NeedNewPathReadOnly(pawn, driver.job, driver, pather, dest, peMode, map, mapData, ticksGame, noCollide))
            {
                return false;
            }
            int nextIdx = map.cellIndices.CellToIndex(nextCell);
            bool safeNextPawn = noCollide ||
                                ((uint)nextIdx < (uint)mapData.PawnCountPerCell.Length &&
                                 (mapData.PawnCountPerCell[nextIdx] == 0 || FastPawnTickPatches.HasNoCollidingPawnAtFast(pawn, driver.job, driver, nextIdx, map, ticksGame)));
            if (safeNextPawn && FastPawnTickPatches.IsSafeNextEdifice(map.edificeGrid[nextIdx], onWorker: true))
            {
                walkCost = ComputeCostToPay(pawn, pather);
                return pather.nextCellCostLeft > walkCost + 0.05f;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WarmStatIfUncached(Pawn pawn, StatDef stat, int ticksGame)
    {
        if (stat != null && FastStatCache.CanWarmStatOnWorker(stat) && !FastStatCache.IsThingStatCachedInL2(pawn, stat, ticksGame))
        {
            try
            {
                _ = pawn.GetStatValue(stat);
            }
            catch (Exception ex)
            {
                if (TurboSpinPool.RecordProfileTimings)
                {
                    Interlocked.Increment(ref DiagWarmCatch);
                    DiagFirstWarmCatchError ??= $"Stat:{stat.defName}:{ex.GetType().Name}:{ex.Message}";
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeCostToPay(Pawn pawn, Pawn_PathFollower pather)
    {
        float num = 1f;
        if (pawn.stances.stagger.Staggered)
        {
            num *= pawn.stances.stagger.StaggerMoveSpeedFactor;
        }
        if (pawn.Flying)
        {
            num *= pawn.RaceProps.flightSpeedFactor;
        }
        float minFloor = pather.nextCellCostTotal / 450f;
        if (num < minFloor) num = minFloor;
        return num;
    }

    private static void ExecutePawnWork(ref ParallelPawnWork item, int ticksGame, int workIndex)
    {
        Pawn pawn = item.Pawn;
        if (pawn == null || pawn.Destroyed || pawn.Dead) return;

        WarmFlags warm = item.Warm;
        if (warm != WarmFlags.None)
        {
            if ((warm & WarmFlags.VerifyEndOrFail) != 0)
            {
                try
                {
                    Job itemJob = item.Driver?.job;
                    if (itemJob != null && EvaluateEndOrFailReadOnly(item.Driver, item.CurToil))
                    {
                        ref EndCheckSlot ec = ref EndCheckCache[SlotOf(pawn.thingIDNumber)];
                        uint cur = Volatile.Read(ref ec.Seq);
                        if ((cur & 1u) == 0u && Interlocked.CompareExchange(ref ec.Seq, cur + 1u, cur) == cur)
                        {
                            ec.PawnId = pawn.thingIDNumber;
                            ec.JobLoadId = itemJob.loadID;
                            ec.ToilIndex = FieldAccess.DriverCurToilIndex(item.Driver);
                            ec.PassedTick = ticksGame;
                            Volatile.Write(ref ec.Seq, cur + 2u);
                        }
                    }
                }
                catch
                {
                    // Rare main-thread-dependent fail condition -> mark this toil main-thread-only so it never re-throws on subsequent ticks!
                    MarkToilConditionsDeferred(pawn, item.Driver, item.CurToil);
                }
            }

            if ((warm & WarmFlags.MoveStat) != 0) WarmStatIfUncached(pawn, StatDefOf.MoveSpeed, ticksGame);
            if ((warm & WarmFlags.WorkStats) != 0)
            {
                WarmStatIfUncached(pawn, StatDefOf.WorkSpeedGlobal, ticksGame);
                WarmStatIfUncached(pawn, StatDefOf.GlobalLearningFactor, ticksGame);
                if (item.JobStat != null) WarmStatIfUncached(pawn, item.JobStat, ticksGame);
            }
            if ((warm & WarmFlags.IntervalStats) != 0)
            {
                WarmStatIfUncached(pawn, StatDefOf.ComfyTemperatureMin, ticksGame);
                WarmStatIfUncached(pawn, StatDefOf.ComfyTemperatureMax, ticksGame);
                WarmStatIfUncached(pawn, StatDefOf.MaxNutrition, ticksGame);
                if (pawn.RaceProps.Humanlike) WarmStatIfUncached(pawn, StatDefOf.MentalBreakThreshold, ticksGame);
                if (pawn.needs?.rest != null) WarmStatIfUncached(pawn, StatDefOf.RestFallRateFactor, ticksGame);
                if (pawn.needs?.joy != null) WarmStatIfUncached(pawn, StatDefOf.JoyFallRateFactor, ticksGame);
                if (pawn.health?.hediffSet?.hediffs.Count > 0) WarmStatIfUncached(pawn, StatDefOf.InjuryHealingFactor, ticksGame);
            }
            if ((warm & WarmFlags.Beauty) != 0 && !FastStatCache.HasExternalOuterStatPatch && !FastStatCache.HasExternalUncacheableStatPatch)
            {
                try
                {
                    Need_Beauty nb = pawn.needs?.beauty;
                    if (nb != null && FieldAccess.NeedBeautyLastTick(nb) != ticksGame)
                    {
                        float beautyLevel = (!pawn.Spawned || PawnUtility.IsBiologicallyOrArtificiallyBlind(pawn))
                            ? 0.5f
                            : Mathf.Clamp01(nb.def.baseLevel + MapSpatialCache.ComputeAverageBeautyThreadSafe(pawn.Position, pawn.Map, ticksGame) * 0.1f);
                        FieldAccess.NeedBeautyLastVal(nb) = beautyLevel;
                        FieldAccess.NeedBeautyLastTick(nb) = ticksGame;
                    }
                }
                catch (Exception ex)
                {
                    if (TurboSpinPool.RecordProfileTimings)
                    {
                        Interlocked.Increment(ref DiagWarmCatch);
                        DiagFirstWarmCatchError ??= $"Beauty:{ex.GetType().Name}:{ex.Message}";
                    }
                }
            }
            if ((warm & WarmFlags.RoomSize) != 0)
            {
                try
                {
                    _ = FastColonyThoughtCache.ComputeSpacePerceptibleThreadSafe(pawn, ticksGame);
                }
                catch (Exception ex)
                {
                    if (TurboSpinPool.RecordProfileTimings)
                    {
                        Interlocked.Increment(ref DiagWarmCatch);
                        DiagFirstWarmCatchError ??= $"RoomSize:{ex.GetType().Name}:{ex.Message}";
                    }
                }
            }
            if ((warm & WarmFlags.Style) != 0 && pawn.Ideo != null && pawn.Spawned && !FastStatCache.HasExternalOuterStatPatch && !FastStatCache.HasExternalUncacheableStatPatch)
            {
                try
                {
                    _ = MapSpatialCache.ComputeStyleDominanceFast(pawn.Position, pawn.Position, pawn.Map, pawn.Ideo, ticksGame);
                }
                catch (Exception ex)
                {
                    if (TurboSpinPool.RecordProfileTimings)
                    {
                        Interlocked.Increment(ref DiagWarmCatch);
                        DiagFirstWarmCatchError ??= $"Style:{ex.GetType().Name}:{ex.Message}";
                    }
                }
            }
            if ((warm & WarmFlags.SituationalThoughts) != 0)
            {
                try
                {
                    FastPawnTickPatches.PreEvaluateThoughtsOnWorker(pawn, ticksGame, workIndex);
                }
                catch (Exception ex)
                {
                    if (TurboSpinPool.RecordProfileTimings)
                    {
                        Interlocked.Increment(ref DiagWarmCatch);
                        DiagFirstWarmCatchError ??= $"Thoughts:{ex.GetType().Name}:{ex.Message}";
                    }
                }
                try
                {
                    FastColonyThoughtCache.PreObserveOnWorker(pawn, ticksGame, workIndex);
                }
                catch (Exception ex)
                {
                    if (TurboSpinPool.RecordProfileTimings)
                    {
                        Interlocked.Increment(ref DiagWarmCatch);
                        DiagFirstWarmCatchError ??= $"Observe:{ex.GetType().Name}:{ex.Message}";
                    }
                }
            }
        }

        if (item.Kind == ParallelOpKind.VerifyAndWarmOnly) return;

        // Full Parallel Safe Pawn Step (Delay, Walk, Sleep) or Pre-Verified Light Commit!
        // [M-4] Strictly execute ALL read-only / DeferToMainThreadSignal-capable operations BEFORE mutating a single field on pawn!
        bool endCondsEvaluated = false;
        try
        {
            JobDriver driver = item.Driver;
            Toil curToil = item.CurToil;

            // --- Phase A: Read-Only Pre-Flight Checks & Stat Evaluations (Zero Pawn State Mutations!) ---
            if (!EvaluateEndOrFailReadOnly(driver, curToil))
            {
                if (TurboSpinPool.RecordProfileTimings) Interlocked.Increment(ref DiagFallbackEndFail);
                item.FallbackToMain = true;
                return;
            }
            endCondsEvaluated = true;

            StaggerHandler stagger = pawn.stances.stagger;
            if (FieldAccess.StaggerEffectTicksLeftField(stagger) > 0 || FieldAccess.StaggerTicksLeftField(stagger) == 1)
            {
                if (TurboSpinPool.RecordProfileTimings) Interlocked.Increment(ref DiagFallbackStagger);
                item.FallbackToMain = true;
                return;
            }

            Stance_Cooldown verifiedCd = null;
            Stance_Warmup verifiedSw = null;
            bool updateEngageTick = false;
            bool hasSleepRest = false;
            float sleepRestEff = 0f;

            if (item.Kind == ParallelOpKind.CooldownWithLightCommit || item.Kind == ParallelOpKind.FullPawnStepCooldown)
            {
                if (pawn.stances.curStance is Stance_Cooldown cd && cd.ticksLeft > 1 && !pawn.stances.stunner.Stunned)
                {
                    verifiedCd = cd;
                }
                else
                {
                    item.FallbackToMain = true;
                    return;
                }
            }
            else if (item.Kind == ParallelOpKind.WarmupWithLightCommit || item.Kind == ParallelOpKind.FullPawnStepWarmup)
            {
                if (pawn.stances.curStance is Stance_Warmup sw && sw.ticksLeft > 1 && !pawn.stances.stunner.Stunned)
                {
                    LocalTargetInfo ft = sw.focusTarg;
                    if (ft.HasThing)
                    {
                        Thing fThing = ft.Thing;
                        if (fThing == null || !fThing.Spawned || sw.verb == null)
                        {
                            item.FallbackToMain = true;
                            return;
                        }
                        if (!FieldAccess.WarmupTargetStartedDowned(sw) && fThing is Pawn fp && fp.Downed)
                        {
                            item.FallbackToMain = true;
                            return;
                        }
                        if (!FastWorkAndSearchPatches.TryReadCachedCanHitThreadSafe(sw.verb, pawn.Position, ft, ticksGame, out bool canHit) || !canHit)
                        {
                            item.FallbackToMain = true;
                            return;
                        }
                    }
                    verifiedSw = sw;
                    updateEngageTick = pawn.mindState != null && ft == pawn.mindState.enemyTarget;
                }
                else
                {
                    item.FallbackToMain = true;
                    return;
                }
            }
            else if (item.Kind == ParallelOpKind.FullPawnStepSleep)
            {
                if (!driver.job.forceSleep && RestUtility.ShouldWakeUp(pawn))
                {
                    item.FallbackToMain = true;
                    return;
                }
                Need_Rest restNeed = pawn.needs?.rest;
                if (restNeed != null)
                {
                    if (restNeed.GetType() != typeof(Need_Rest))
                    {
                        item.FallbackToMain = true;
                        return;
                    }
                    Building_Bed bed = driver.job.GetTarget(TargetIndex.A).Thing as Building_Bed;
                    if (bed == null || bed.def.statBases == null || !bed.def.statBases.StatListContains(StatDefOf.BedRestEffectiveness))
                    {
                        sleepRestEff = StatDefOf.BedRestEffectiveness.valueIfMissing;
                    }
                    else
                    {
                        if (!FastStatCache.CanReadOrEvalThingStatOnWorker(bed, StatDefOf.BedRestEffectiveness, cacheStaleAfterTicks: 15, ticksGame))
                        {
                            item.FallbackToMain = true;
                            return;
                        }
                        sleepRestEff = bed.GetStatValue(StatDefOf.BedRestEffectiveness, applyPostProcess: true, 15);
                    }
                    hasSleepRest = true;
                }
            }

            float gatherGrowthSpeed = 0f;
            if ((item.WorkerSpecialsMask & 2) != 0)
            {
                // Pre-flight any stat/hunger read used by CompHasGatherableBodyResource before mutating pawn fields
                gatherGrowthSpeed = PawnUtility.BodyResourceGrowthSpeed(pawn);
            }

            // --- Phase B: Atomic Worker State Commit (All Deferrable Checks Passed!) ---
            if (item.WorkerSpecialsMask != 0)
            {
                RunWorkerSpecialsInline(pawn, item.WorkerSpecialsMask, gatherGrowthSpeed);
            }

            if (item.Kind == ParallelOpKind.PreTickActionsLightCommit)
            {
                if (FieldAccess.StaggerTicksLeftField(stagger) > 1) FieldAccess.StaggerTicksLeftField(stagger)--;
                item.ReadyForLightCommit = true;
                if (TurboSpinPool.RecordProfileTimings) Interlocked.Increment(ref DiagLightCommitDone);
                return;
            }

            if (item.Kind == ParallelOpKind.WalkWithPreTickActions)
            {
                Pawn_PathFollower pather = pawn.pather;
                if (FieldAccess.PatherCachedCollideNext(pather)) FieldAccess.PatherCachedCollideNext(pather) = false;
                if (FieldAccess.PatherLastBlocker(pather) != null) FieldAccess.PatherLastBlocker(pather) = null;
                if (pather.curPathJobIsStale) pather.curPathJobIsStale = false;
                pather.nextCellCostLeft -= item.WalkCost;
                FieldAccess.PatherLastMovedTick(pather) = ticksGame;
                FieldAccess.PatherCachedMovePct(pather) = Mathf.Clamp01(1f - (pather.nextCellCostLeft / pather.nextCellCostTotal));

                if (FieldAccess.StaggerTicksLeftField(stagger) > 1) FieldAccess.StaggerTicksLeftField(stagger)--;
                item.ReadyForLightCommit = true;
                if (TurboSpinPool.RecordProfileTimings) Interlocked.Increment(ref DiagLightCommitDone);
                return;
            }

            if (item.Kind == ParallelOpKind.CooldownWithLightCommit)
            {
                if (item.UpdateMovePctOnly)
                {
                    Pawn_PathFollower bp = pawn.pather;
                    FieldAccess.PatherCachedMovePct(bp) = Mathf.Clamp01(1f - (bp.nextCellCostLeft / bp.nextCellCostTotal));
                }
                verifiedCd.ticksLeft--;
                pawn.stances.lastTickFullBodyBusy = ticksGame;
                if (FieldAccess.StaggerTicksLeftField(stagger) > 1) FieldAccess.StaggerTicksLeftField(stagger)--;
                item.ReadyForLightCommit = true;
                if (TurboSpinPool.RecordProfileTimings) Interlocked.Increment(ref DiagLightCommitDone);
                return;
            }

            if (item.Kind == ParallelOpKind.WarmupWithLightCommit || item.Kind == ParallelOpKind.FullPawnStepWarmup)
            {
                if (item.UpdateMovePctOnly)
                {
                    Pawn_PathFollower bp = pawn.pather;
                    FieldAccess.PatherCachedMovePct(bp) = Mathf.Clamp01(1f - (bp.nextCellCostLeft / bp.nextCellCostTotal));
                }
                if (updateEngageTick)
                {
                    pawn.mindState.lastEngageTargetTick = ticksGame;
                }
                verifiedSw.ticksLeft--;
                pawn.stances.lastTickFullBodyBusy = ticksGame;
                if (item.Kind == ParallelOpKind.WarmupWithLightCommit)
                {
                    if (FieldAccess.StaggerTicksLeftField(stagger) > 1) FieldAccess.StaggerTicksLeftField(stagger)--;
                    item.ReadyForLightCommit = true;
                    if (TurboSpinPool.RecordProfileTimings) Interlocked.Increment(ref DiagLightCommitDone);
                    return;
                }
            }
            else if (item.Kind == ParallelOpKind.FullPawnStepCooldown)
            {
                if (item.UpdateMovePctOnly)
                {
                    Pawn_PathFollower bp = pawn.pather;
                    FieldAccess.PatherCachedMovePct(bp) = Mathf.Clamp01(1f - (bp.nextCellCostLeft / bp.nextCellCostTotal));
                }
                verifiedCd.ticksLeft--;
                pawn.stances.lastTickFullBodyBusy = ticksGame;
            }
            else if (item.Kind == ParallelOpKind.FullPawnStepSleep)
            {
                if (hasSleepRest)
                {
                    pawn.needs.rest.TickResting(sleepRestEff);
                }
            }
            else if (item.Kind == ParallelOpKind.FullPawnStepWalk)
            {
                Pawn_PathFollower pather = pawn.pather;
                if (FieldAccess.PatherCachedCollideNext(pather)) FieldAccess.PatherCachedCollideNext(pather) = false;
                if (FieldAccess.PatherLastBlocker(pather) != null) FieldAccess.PatherLastBlocker(pather) = null;
                if (pather.curPathJobIsStale) pather.curPathJobIsStale = false;
                pather.nextCellCostLeft -= item.WalkCost;
                FieldAccess.PatherLastMovedTick(pather) = ticksGame;
                FieldAccess.PatherCachedMovePct(pather) = Mathf.Clamp01(1f - (pather.nextCellCostLeft / pather.nextCellCostTotal));
            }

            if (FieldAccess.StaggerTicksLeftField(stagger) > 1) FieldAccess.StaggerTicksLeftField(stagger)--;
            if (item.WorkerSustainer != null && !item.WorkerSustainer.Ended) item.WorkerSustainer.Maintain();
            if (item.WorkerEffecter != null) StepWorkerEffecter(item.WorkerEffecter, item.IsOffscreenEffecter);
            driver.ticksLeftThisToil--;
            driver.debugTicksSpentThisToil++;
            if (FieldAccess.JobsGivenThisTick(pawn.jobs) != 0)
            {
                FieldAccess.JobsGivenThisTick(pawn.jobs) = 0;
            }
            if (!string.IsNullOrEmpty(FieldAccess.JobsGivenThisTickTextual(pawn.jobs)))
            {
                FieldAccess.JobsGivenThisTickTextual(pawn.jobs) = "";
            }
            FieldAccess.ThingTickDelta(pawn)++;
            bool hasReverifiableConds = (driver.globalFailConditions != null && driver.globalFailConditions.Count > 0) ||
                                        (curToil.endConditions != null && curToil.endConditions.Count > 0) ||
                                        item.HasJumpPreTickAction;
            if (item.NeedsIntervalCommit && curToil.preTickIntervalActions == null)
            {
                try
                {
                    int ivDelta = FieldAccess.ThingTickDelta(pawn);
                    if (ivDelta < 1) ivDelta = 1;
                    if (!pawn.IsHashIntervalTick(150, ivDelta))
                    {
                        MapSpatialCache.MapData mData = pawn.Spawned && pawn.Map != null ? MapSpatialCache.GetOrCreate(pawn.Map) : null;
                        if (FastPawnTickPatches.TryExecutePureLocalIntervalOnWorker(
                                pawn,
                                driver,
                                curToil,
                                ivDelta,
                                ticksGame,
                                mData,
                                hasReverifiableConds,
                                out int prevFinalized,
                                out bool clearedInteract))
                        {
                            item.NeedsIntervalCommit = false;
                            item.WorkerCommittedIntervalDelta = (byte)(ivDelta > 255 ? 255 : ivDelta);
                            item.PrevLastTickFinalized = prevFinalized;
                            item.WorkerClearedInteractionsWant = clearedInteract;
                        }
                    }
                }
                catch
                {
                    // Phase B pawn-tick mutations already committed; leave NeedsIntervalCommit = true for Main Thread (never FallbackToMain!)
                }
            }
            if (TurboSpinPool.RecordProfileTimings) Interlocked.Increment(ref DiagFullStepDone);
        }
        catch (Exception ex)
        {
            if (!endCondsEvaluated)
            {
                MarkToilConditionsDeferred(pawn, item.Driver, item.CurToil);
            }
            if (TurboSpinPool.RecordProfileTimings)
            {
                Interlocked.Increment(ref DiagFallbackCatch);
                DiagFirstCatchError ??= ex.ToString();
            }
            item.FallbackToMain = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunWorkerSpecialsInline(Pawn pawn, byte specialsMask, float gatherGrowthSpeed)
    {
        if ((specialsMask & 2) != 0) FastThingCompPatches.TickWorkerSafeGatherableCompsInline(pawn, gatherGrowthSpeed);
        if ((specialsMask & 1) != 0) FastPawnTickPatches.TickPureCounterHediffsInline(pawn.health.hediffSet.hediffs);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EvaluateEndOrFailReadOnly(JobDriver driver, Toil curToil)
    {
        if (driver is JobDriver_HaulToContainer)
        {
            Job curJob = driver.job;
            if (curJob != null)
            {
                Thing tb = curJob.targetB.Thing;
                Thing tc = curJob.targetC.Thing;
                // JobDriver_HaulToContainer's FailOn delegate mutates job.targetB, job.targetC, and job.targetQueueB
                // when targetB/targetC is unspawned or destroyed (e.g. Blueprint_Build -> Frame); defer to Main Thread!
                if (tb == null || !tb.Spawned || tb.Destroyed || (tc != null && tc.Destroyed))
                {
                    return false;
                }
            }
        }

        List<Func<JobCondition>> gFails = driver.globalFailConditions;
        if (gFails != null)
        {
            for (int i = 0; i < gFails.Count; i++)
            {
                if (gFails[i]() != JobCondition.Ongoing) return false;
            }
        }

        List<Func<JobCondition>> tEnds = curToil.endConditions;
        if (tEnds != null)
        {
            for (int i = 0; i < tEnds.Count; i++)
            {
                if (tEnds[i]() != JobCondition.Ongoing) return false;
            }
        }

        return true;
    }
}

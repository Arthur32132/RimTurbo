using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimTurbo.Core;

public static class FastPathFinderPatches
{
    private sealed class CalcGridTracker
    {
        public readonly int[] DirtyIndices = new int[8192];
        public int Length;
        public bool Initialized;
    }

    private sealed class DoorBlockedTracker
    {
        public Map OwnerMap;
        public readonly int[] DirtyCostIndices = new int[2048];
        public int DirtyCostCount;
        public readonly int[] DirtyBlockedIndices = new int[1024];
        public int DirtyBlockedCount;
        public int Length;
        public bool Initialized;
        public bool ForceFullClear;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RawPriorityQueue
    {
        public int* ElementBuffer;
        public float* PriorityBuffer;
        public int* CountPtr;
        public int Capacity;
    }

    private struct CachedGridMeta
    {
        public Faction Faction;
        public Verse.AI.Group.Lord Lord;
        public bool IsDrafted;
        public bool HasLordOrCustomOrAvoid;
        public int LastComputedCallId;
        public PathFinder.GridJobOutput Output;
    }

    private const ushort ColFlagMoving = 1 << 0;
    private const ushort ColFlagJobCollides = 1 << 1;
    private const ushort ColFlagSimpleFactionMember = 1 << 2;
    private const ushort ColFlagHasPsychInvisibility = 1 << 3;
    private const ushort ColFlagHostileToPlayer = 1 << 4;

    internal struct ColliderSnapshot
    {
        public int ThingId;
        public IntVec3 Position;
        public IntVec3 NextCell;
        public float BodySize;
        public int FactionLoadId;
        public int IndexInJobPawns;
        public ushort Flags;
    }

    internal sealed class ColliderBufferSlot
    {
        public ColliderSnapshot[] Buffer = new ColliderSnapshot[256];
        public int Count;
        public int Tick = -1;
    }

    internal sealed class MapColliderBufferSet
    {
        public readonly ColliderBufferSlot[] Slots = { new ColliderBufferSlot(), new ColliderBufferSlot() };
        public int ActiveSlotIndex;
        public int ActiveFindPathNowCount;
        public int DoorsWarmedCount = -1;
        public int DoorsWarmedExpireTick = -1;
    }

    private static readonly ConcurrentDictionary<IntPtr, CalcGridTracker> CalcTrackers = new();
    private static readonly ConcurrentDictionary<IntPtr, DoorBlockedTracker> DoorTrackers = new();
    private static readonly ConcurrentDictionary<PathFinder, Dictionary<PathFinder.MapGridRequest, CachedGridMeta>> GridMetas = new();
    private static readonly ConcurrentDictionary<Map, MapColliderBufferSet> MapColliders = new();
    private static int _activeFindPathNowGlobal;
    private static int _publishedTicksGame = -1;
    private static int _schedBatchCallId;
    [ThreadStatic]
    private static NativeArray<int> _lastSingleScheduledGrid;
    [ThreadStatic]
    private static bool _forceRecycleForFindPathNow;
    private static volatile bool _lastOptEnabled = true;

    private static readonly FieldInfo FiPathFinderBatches = AccessTools.Field(typeof(PathFinder), "batches");
    private static readonly FieldInfo FiPathFinderImmediateBatch = AccessTools.Field(typeof(PathFinder), "immediateBatch");
    private static readonly FieldInfo FiBatchCalcGrid = FiPathFinderImmediateBatch != null
        ? AccessTools.Field(FiPathFinderImmediateBatch.FieldType, "calcGrid")
        : null;

    private static readonly sbyte[] OffsetX = { 0, 0, 1, -1, 1, 1, -1, -1 };
    private static readonly sbyte[] OffsetZ = { 1, -1, 0, 0, 1, -1, -1, 1 };

    internal static int ActiveMapColliderSetCount => MapColliders.Count;
    internal static bool HasMapColliderSet(Map map) => map != null && MapColliders.ContainsKey(map);
    internal static bool HasGridMetaFor(PathFinder pf) => pf != null && GridMetas.ContainsKey(pf);
    internal static int GetGridMetaCountFor(PathFinder pf) => pf != null && GridMetas.TryGetValue(pf, out var d) ? d.Count : 0;

    private static MethodInfo _miPathFinderTick;
    private static MethodInfo _miFindPathNow;
    private static MethodInfo _miRecycleGridJobData;
    private static MethodInfo _miMapGridRequestFor;
    private static MethodInfo _miScheduleGridJobs;
    private static MethodInfo _miScheduleSingleGridJob;
    private static MethodInfo _miScheduleBatchedPathJobs;
    private static MethodInfo _miForceCompleteScheduledJobs;
    private static MethodInfo _miDoorsBlockedExecute;
    private static MethodInfo _miPathFinderJobExecute;
    private static MethodInfo _miPathGridJobExecute;
    private static Harmony _harmonyInstance;
    private static bool _canPatchScheduleSingleGrid;
    private static bool _scheduleSingleGridPatched;
    private static volatile bool _hasExternalPathFinderPatch;

    internal static bool IsScheduleGridJobTranspilerInstalled => _scheduleSingleGridPatched;
    internal static bool HasExternalPathFinderPatch => _hasExternalPathFinderPatch;

    public static void RefreshExternalPatchFlags()
    {
        bool extSingleGrid = ModCompatibility.HasExternalHarmonyPatch(_miScheduleSingleGridJob);
        _hasExternalPathFinderPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miPathFinderTick) ||
            ModCompatibility.HasExternalHarmonyPatch(_miFindPathNow) ||
            ModCompatibility.HasExternalHarmonyPatch(_miRecycleGridJobData) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapGridRequestFor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miScheduleGridJobs) ||
            extSingleGrid ||
            ModCompatibility.HasExternalHarmonyPatch(_miScheduleBatchedPathJobs) ||
            ModCompatibility.HasExternalHarmonyPatch(_miForceCompleteScheduledJobs) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDoorsBlockedExecute) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPathFinderJobExecute) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPathGridJobExecute);

        if (_harmonyInstance != null && _canPatchScheduleSingleGrid && _miScheduleSingleGridJob != null)
        {
            bool shouldBePatched = !ModCompatibility.MultiFloorSingleMapActive && !extSingleGrid && !_hasExternalPathFinderPatch;
            if (!shouldBePatched && _scheduleSingleGridPatched)
            {
                _harmonyInstance.Unpatch(_miScheduleSingleGridJob, HarmonyPatchType.All, ModCompatibility.RimTurboHarmonyId);
                _scheduleSingleGridPatched = false;
            }
            else if (shouldBePatched && !_scheduleSingleGridPatched)
            {
                _harmonyInstance.Patch(_miScheduleSingleGridJob,
                    transpiler: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(ScheduleGridJobTranspiler)) { priority = Priority.Last },
                    postfix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(ScheduleGridJobPostfix)) { priority = Priority.Last });
                _scheduleSingleGridPatched = true;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsFastPathFinderEnabled() =>
        RimTurboMod.Settings.enableOptimizations &&
        RimTurboMod.Settings.enableWorkGiverOptimizations &&
        !ModCompatibility.MultiFloorSingleMapActive &&
        !_hasExternalPathFinderPatch;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "normalCost")]
    private static extern ref CostSource MapDataNormalCost(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fenceBlockedCost")]
    private static extern ref CostSource MapDataFenceCost(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "buildings")]
    private static extern ref BuildingSource MapDataBuildings(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "water")]
    private static extern ref WaterSource MapDataWater(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fences")]
    private static extern ref FenceSource MapDataFences(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "factions")]
    private static extern ref FactionSource MapDataFactions(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fogged")]
    private static extern ref FogSource MapDataFogged(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "darknessDanger")]
    private static extern ref DarknessSource MapDataDarkness(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "persistentDanger")]
    private static extern ref PersistentDangerSource MapDataPersistDanger(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "perceptual")]
    private static extern ref PerceptualSource MapDataPerceptual(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "areas")]
    private static extern ref AreaSource MapDataAreas(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emptyBitGrid")]
    private static extern ref NativeBitArray MapDataEmptyBitGrid(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emptyUShortGrid")]
    private static extern ref NativeArray<ushort> MapDataEmptyUShortGrid(PathFinderMapData instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emptyByteGrid")]
    private static extern ref NativeArray<byte> MapDataEmptyByteGrid(PathFinderMapData instance);

    internal static long DiagFastPathJobsExecuted;
    internal static long DiagFastDoorJobsExecuted;
    internal static long DiagFastGridJobsExecuted;

    private static bool _bitPtrVerified;
    private static bool _pqLayoutVerified;

    internal static bool BitPtrVerified => _bitPtrVerified;

    private static readonly Func<PathFinder, ICollection> GetScheduledPathJobsList = BuildListGetter("scheduledPathJobs");
    private static readonly Func<PathFinder, ICollection> GetScheduledGridJobsList = BuildListGetter("scheduledGridJobs");
    private static readonly Func<PathFinder, int, JobHandle> GetScheduledPathHandleAt = BuildHandleGetter("scheduledPathJobs");
    private static readonly Func<PathFinder, int, JobHandle> GetScheduledGridHandleAt = BuildHandleGetter("scheduledGridJobs");
    private static readonly Func<PathFinder, PathFinder.MapGridRequest, bool> GridLookupContainsKey = BuildGridLookupContains();
    private static readonly Action<PathFinder, PathFinder.MapGridRequest, PathFinder.GridJobOutput, int> StoreScheduledGridJob = BuildStoreScheduledGridJob();
    private static readonly Action<PathFinder> CallRecycleGridJobData =
        AccessTools.Method(typeof(PathFinder), "RecycleGridJobData")?.CreateDelegate<Action<PathFinder>>();
    private static readonly Action<PathFinder> CallForceCompleteScheduledJobs =
        AccessTools.Method(typeof(PathFinder), "ForceCompleteScheduledJobs")?.CreateDelegate<Action<PathFinder>>();

    private static Func<PathFinder, ICollection> BuildListGetter(string fieldName)
    {
        try
        {
            var fi = AccessTools.Field(typeof(PathFinder), fieldName);
            if (fi != null && typeof(ICollection).IsAssignableFrom(fi.FieldType))
            {
                var dm = new DynamicMethod(
                    "RimTurbo_GetList_" + fieldName,
                    typeof(ICollection),
                    new[] { typeof(PathFinder) },
                    typeof(PathFinder),
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fi);
                il.Emit(OpCodes.Ret);
                return (Func<PathFinder, ICollection>)dm.CreateDelegate(typeof(Func<PathFinder, ICollection>));
            }
        }
        catch
        {
        }
        return null;
    }

    private static Func<PathFinder, int, JobHandle> BuildHandleGetter(string listFieldName)
    {
        try
        {
            var fi = AccessTools.Field(typeof(PathFinder), listFieldName);
            var getItem = fi?.FieldType.GetMethod("get_Item", new[] { typeof(int) });
            var handleFi = getItem != null ? AccessTools.Field(getItem.ReturnType, "handle") : null;
            if (fi != null && getItem != null && handleFi != null && handleFi.FieldType == typeof(JobHandle))
            {
                var dm = new DynamicMethod(
                    "RimTurbo_GetHandle_" + listFieldName,
                    typeof(JobHandle),
                    new[] { typeof(PathFinder), typeof(int) },
                    typeof(PathFinder),
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fi);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, getItem);
                il.Emit(OpCodes.Ldfld, handleFi);
                il.Emit(OpCodes.Ret);
                return (Func<PathFinder, int, JobHandle>)dm.CreateDelegate(typeof(Func<PathFinder, int, JobHandle>));
            }
        }
        catch
        {
        }
        return null;
    }

    private static Func<PathFinder, PathFinder.MapGridRequest, bool> BuildGridLookupContains()
    {
        try
        {
            var fi = AccessTools.Field(typeof(PathFinder), "gridJobLookup");
            var contains = fi?.FieldType.GetMethod("ContainsKey", new[] { typeof(PathFinder.MapGridRequest) });
            if (fi != null && contains != null)
            {
                var dm = new DynamicMethod(
                    "RimTurbo_GridLookupContains",
                    typeof(bool),
                    new[] { typeof(PathFinder), typeof(PathFinder.MapGridRequest) },
                    typeof(PathFinder),
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fi);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, contains);
                il.Emit(OpCodes.Ret);
                return (Func<PathFinder, PathFinder.MapGridRequest, bool>)dm.CreateDelegate(typeof(Func<PathFinder, PathFinder.MapGridRequest, bool>));
            }
        }
        catch
        {
        }
        return null;
    }

    private static Action<PathFinder, PathFinder.MapGridRequest, PathFinder.GridJobOutput, int> BuildStoreScheduledGridJob()
    {
        try
        {
            var structType = typeof(PathFinder).GetNestedType("ScheduledGridJob", BindingFlags.NonPublic);
            var listFi = AccessTools.Field(typeof(PathFinder), "scheduledGridJobs");
            var dictFi = AccessTools.Field(typeof(PathFinder), "gridJobLookup");
            if (structType == null || listFi == null || dictFi == null) return null;

            var fComputed = AccessTools.Field(structType, "computed");
            var fLastAcc = AccessTools.Field(structType, "lastAccessed");
            var fOutput = AccessTools.Field(structType, "output");
            var listAdd = listFi.FieldType.GetMethod("Add", new[] { structType });
            var dictSet = dictFi.FieldType.GetMethod("set_Item", new[] { typeof(PathFinder.MapGridRequest), structType });
            if (fComputed == null || fLastAcc == null || fOutput == null || listAdd == null || dictSet == null) return null;

            var dm = new DynamicMethod(
                "RimTurbo_StoreScheduledGridJob",
                typeof(void),
                new[] { typeof(PathFinder), typeof(PathFinder.MapGridRequest), typeof(PathFinder.GridJobOutput), typeof(int) },
                typeof(PathFinder),
                skipVisibility: true);
            var il = dm.GetILGenerator();
            var loc = il.DeclareLocal(structType);
            il.Emit(OpCodes.Ldloca_S, loc);
            il.Emit(OpCodes.Initobj, structType);

            il.Emit(OpCodes.Ldloca_S, loc);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Stfld, fComputed);

            il.Emit(OpCodes.Ldloca_S, loc);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Stfld, fLastAcc);

            il.Emit(OpCodes.Ldloca_S, loc);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, fOutput);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, listFi);
            il.Emit(OpCodes.Ldloc, loc);
            il.Emit(OpCodes.Callvirt, listAdd);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, dictFi);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, loc);
            il.Emit(OpCodes.Callvirt, dictSet);

            il.Emit(OpCodes.Ret);
            return (Action<PathFinder, PathFinder.MapGridRequest, PathFinder.GridJobOutput, int>)dm.CreateDelegate(
                typeof(Action<PathFinder, PathFinder.MapGridRequest, PathFinder.GridJobOutput, int>));
        }
        catch
        {
        }
        return null;
    }

    private static unsafe bool VerifyBitArrayLayout()
    {
        try
        {
            var testBits = new NativeBitArray(128, Allocator.Persistent);
            var testUnsafe = new UnsafeBitArray(128, Allocator.Persistent);
            try
            {
                testBits.Set(37, true);
                testBits.Set(101, true);
                testUnsafe.Set(19, true);
                testUnsafe.Set(88, true);

                NativeBitArray.ReadOnly ro = testBits.AsReadOnly();
                ulong* ptr = ExtractBitBufferPtr(ro);
                ulong* uPtr = ExtractUnsafeBitBufferPtr(ref testUnsafe);
                return ptr != null &&
                       ptr[0] == (1UL << 37) &&
                       ptr[1] == (1UL << (101 - 64)) &&
                       uPtr != null &&
                       uPtr[0] == (1UL << 19) &&
                       uPtr[1] == (1UL << (88 - 64));
            }
            finally
            {
                testBits.Dispose();
                testUnsafe.Dispose();
            }
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool VerifyPriorityQueueLayout()
    {
        try
        {
            var pq = new NativePriorityQueue<int, float, FloatMinComparer>(16, default, Allocator.Persistent);
            try
            {
                pq.Enqueue(42, 3.5f);
                pq.Enqueue(17, 1.25f);
                ref RawPriorityQueue raw = ref Unsafe.As<NativePriorityQueue<int, float, FloatMinComparer>, RawPriorityQueue>(ref pq);
                if (raw.Capacity != 16 || raw.CountPtr == null || *raw.CountPtr != 2 ||
                    raw.ElementBuffer == null || raw.PriorityBuffer == null ||
                    raw.ElementBuffer[0] != 17 || raw.PriorityBuffer[0] != 1.25f)
                {
                    return false;
                }
                pq.Dequeue(out int e, out float p);
                return e == 17 && p == 1.25f && *raw.CountPtr == 1;
            }
            finally
            {
                pq.Dispose();
            }
        }
        catch
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe ulong* ExtractBitBufferPtr(NativeBitArray.ReadOnly ro)
    {
        if (ro.Length <= 0) return null;
        ulong** headerPtr = *(ulong***)(&ro);
        return headerPtr != null ? *headerPtr : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe ulong* ExtractUnsafeBitBufferPtr(ref UnsafeBitArray bits)
    {
        if (!bits.IsCreated || bits.Length <= 0) return null;
        fixed (UnsafeBitArray* pBits = &bits)
        {
            ulong** headerPtr = *(ulong***)pBits;
            return headerPtr != null ? *headerPtr : null;
        }
    }

    public static void ResetAll()
    {
        CalcTrackers.Clear();
        DoorTrackers.Clear();
        GridMetas.Clear();
        MapColliders.Clear();
        Volatile.Write(ref _publishedTicksGame, -1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void PublishCurrentMainTick(int ticksGame)
    {
        Volatile.Write(ref _publishedTicksGame, ticksGame);
    }

    private static unsafe void RemoveCalcGridTrackerFromBatchObj(object batchObj)
    {
        if (batchObj == null || FiBatchCalcGrid == null) return;
        try
        {
            if (FiBatchCalcGrid.GetValue(batchObj) is NativeArray<PathFinderJob.CalcNode> calcGrid && calcGrid.IsCreated)
            {
                IntPtr ptr = (IntPtr)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(calcGrid);
                if (ptr != IntPtr.Zero)
                {
                    CalcTrackers.TryRemove(ptr, out _);
                }
            }
        }
        catch
        {
        }
    }

    private static void CleanupSinglePathFinder(PathFinder pf, bool beforeNativeDispose)
    {
        if (pf == null) return;
        GridMetas.TryRemove(pf, out _);

        Map map = FieldAccess.PathFinderMap(pf);
        if (map != null)
        {
            MapColliders.TryRemove(map, out _);
            foreach (var kv in DoorTrackers)
            {
                if (ReferenceEquals(kv.Value.OwnerMap, map))
                {
                    DoorTrackers.TryRemove(kv.Key, out _);
                }
            }
        }

        if (beforeNativeDispose)
        {
            try
            {
                if (FiPathFinderImmediateBatch != null)
                {
                    RemoveCalcGridTrackerFromBatchObj(FiPathFinderImmediateBatch.GetValue(pf));
                }
                if (FiPathFinderBatches?.GetValue(pf) is IList batchList)
                {
                    for (int i = 0; i < batchList.Count; i++)
                    {
                        RemoveCalcGridTrackerFromBatchObj(batchList[i]);
                    }
                }
            }
            catch
            {
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckOptTransition(bool enabled)
    {
        if (!enabled)
        {
            if (_lastOptEnabled)
            {
                _lastOptEnabled = false;
                ResetAll();
            }
        }
        else if (!_lastOptEnabled)
        {
            _lastOptEnabled = true;
            ResetAll();
        }
    }

    public static void Install(Harmony harmony)
    {
        _harmonyInstance = harmony;
        _bitPtrVerified = VerifyBitArrayLayout();
        _pqLayoutVerified = VerifyPriorityQueueLayout();

        _miPathFinderTick = AccessTools.Method(typeof(PathFinder), nameof(PathFinder.PathFinderTick));
        if (_miPathFinderTick != null && GetScheduledPathJobsList != null)
        {
            harmony.Patch(_miPathFinderTick, prefix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(PathFinderTickPrefix)) { priority = Priority.Last });
        }

        var pfDispose = AccessTools.Method(typeof(PathFinder), nameof(PathFinder.Dispose));
        if (pfDispose != null)
        {
            harmony.Patch(pfDispose,
                prefix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(OnPathFinderDisposingPrefix)),
                postfix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(OnPathFinderDisposed)));
        }

        _miFindPathNow = AccessTools.Method(
            typeof(PathFinder),
            nameof(PathFinder.FindPathNow),
            new[]
            {
                typeof(IntVec3),
                typeof(LocalTargetInfo),
                typeof(TraverseParms),
                typeof(PathFinderCostTuning?),
                typeof(PathEndMode),
                typeof(PathRequest.IPathGridCustomizer)
            });
        if (_miFindPathNow != null)
        {
            harmony.Patch(_miFindPathNow,
                prefix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(FindPathNowPrefix)),
                finalizer: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(FindPathNowFinalizer)));
        }

        _miRecycleGridJobData = AccessTools.Method(typeof(PathFinder), "RecycleGridJobData");
        if (_miRecycleGridJobData != null)
        {
            harmony.Patch(_miRecycleGridJobData, postfix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(OnRecycleGridJobData)));
        }

        _miMapGridRequestFor = AccessTools.Method(typeof(PathFinder.MapGridRequest), nameof(PathFinder.MapGridRequest.For), new[] { typeof(PathRequest) });
        if (_miMapGridRequestFor != null)
        {
            harmony.Patch(_miMapGridRequestFor, postfix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(MapGridRequestForPostfix)));
        }

        _miScheduleGridJobs = AccessTools.Method(typeof(PathFinder), "ScheduleGridJobs");
        _miScheduleSingleGridJob = AccessTools.Method(typeof(PathFinder), "ScheduleGridJob");
        _miPathGridJobExecute = AccessTools.Method(typeof(PathGridJob), nameof(PathGridJob.Execute));
        if (_bitPtrVerified && GridLookupContainsKey != null && StoreScheduledGridJob != null)
        {
            _canPatchScheduleSingleGrid = _miScheduleSingleGridJob != null;
            if (_miScheduleGridJobs != null)
            {
                harmony.Patch(_miScheduleGridJobs, prefix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(ScheduleGridJobsPrefix)) { priority = Priority.Last });
            }

            if (_canPatchScheduleSingleGrid &&
                !ModCompatibility.MultiFloorSingleMapActive &&
                !ModCompatibility.HasExternalHarmonyPatch(_miScheduleSingleGridJob))
            {
                harmony.Patch(_miScheduleSingleGridJob,
                    transpiler: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(ScheduleGridJobTranspiler)) { priority = Priority.Last },
                    postfix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(ScheduleGridJobPostfix)) { priority = Priority.Last });
                _scheduleSingleGridPatched = true;
            }
        }

        _miScheduleBatchedPathJobs = AccessTools.Method(typeof(PathFinder), "ScheduleBatchedPathJobs");
        if (_miScheduleBatchedPathJobs != null)
        {
            harmony.Patch(_miScheduleBatchedPathJobs, prefix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(ScheduleBatchedPathJobsPrefix)) { priority = Priority.Last });
        }

        _miForceCompleteScheduledJobs = AccessTools.Method(typeof(PathFinder), "ForceCompleteScheduledJobs");
        if (GetScheduledPathJobsList != null && GetScheduledGridJobsList != null && GetScheduledPathHandleAt != null && GetScheduledGridHandleAt != null)
        {
            if (_miForceCompleteScheduledJobs != null)
            {
                harmony.Patch(_miForceCompleteScheduledJobs, prefix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(ForceCompleteScheduledJobsPrefix)) { priority = Priority.Last });
            }
        }

        _miDoorsBlockedExecute = AccessTools.Method(typeof(PathGridDoorsBlockedJob), nameof(PathGridDoorsBlockedJob.Execute));
        if (_miDoorsBlockedExecute != null)
        {
            harmony.Patch(_miDoorsBlockedExecute, prefix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(PathGridDoorsBlockedJobExecutePrefix)) { priority = Priority.Last });
        }

        _miPathFinderJobExecute = AccessTools.Method(typeof(PathFinderJob), nameof(PathFinderJob.Execute));
        if (_miPathFinderJobExecute != null)
        {
            harmony.Patch(_miPathFinderJobExecute, prefix: new HarmonyMethod(typeof(FastPathFinderPatches), nameof(PathFinderJobExecutePrefix)) { priority = Priority.Last });
        }

        RefreshExternalPatchFlags();
    }

    private static void CompleteScheduledHandles(PathFinder pf)
    {
        if (pf == null) return;
        if (GetScheduledPathJobsList != null && GetScheduledGridJobsList != null && GetScheduledPathHandleAt != null && GetScheduledGridHandleAt != null)
        {
            int pCount = GetScheduledPathJobsList(pf).Count;
            int gCount = GetScheduledGridJobsList(pf).Count;
            for (int i = 0; i < pCount; i++)
            {
                GetScheduledPathHandleAt(pf, i).Complete();
            }
            for (int j = 0; j < gCount; j++)
            {
                GetScheduledGridHandleAt(pf, j).Complete();
            }
        }
        else
        {
            CallForceCompleteScheduledJobs?.Invoke(pf);
        }
    }

    public static void OnPathFinderDisposingPrefix(PathFinder __instance)
    {
        if (__instance == null) return;
        // Complete all in-flight Waylith jobs FIRST so no worker thread can re-insert into CalcTrackers/DoorTrackers before native Dispose!
        if (!FieldAccess.PathFinderDisposed(__instance))
        {
            CompleteScheduledHandles(__instance);
        }
        CleanupSinglePathFinder(__instance, beforeNativeDispose: true);
    }

    public static void OnPathFinderDisposed(PathFinder __instance) => CleanupSinglePathFinder(__instance, beforeNativeDispose: false);

    public static void InvalidateMapForGravshipLanding(Map map)
    {
        if (map == null) return;

        if (MapColliders.TryGetValue(map, out var colSet))
        {
            colSet.Slots[0].Tick = -1;
            colSet.Slots[1].Tick = -1;
            colSet.DoorsWarmedCount = -1;
            colSet.DoorsWarmedExpireTick = -1;
        }

        foreach (var kv in DoorTrackers)
        {
            if (ReferenceEquals(kv.Value.OwnerMap, map))
            {
                kv.Value.ForceFullClear = true;
            }
        }

        PathFinder pf = map.pathFinder;
        if (pf == null || FieldAccess.PathFinderDisposed(pf)) return;

        CompleteScheduledHandles(pf);
        CallRecycleGridJobData?.Invoke(pf);
        if (GridMetas.TryGetValue(pf, out var dict))
        {
            dict.Clear();
        }

        FieldAccess.PathFinderCachedTick(pf) = -1;

        PathFinderMapData mapData = FieldAccess.PathFinderMapDataField(pf);
        if (mapData != null)
        {
            FieldAccess.PathMapDataLastGatherTick(mapData) = -1;
        }
    }

    [ThreadStatic]
    private static int _inFindPathNowDepth;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSimplePairwiseHostilityPawn(Pawn p)
    {
        if (p == null || p.Faction == null || p.IsShambler || p.IsMutant || p.InMentalState || p.IsSlave || p.HostFaction != null || p.kindDef == null || p.kindDef.hostileToAll)
        {
            return false;
        }
        // Hunting predators have a 12-tile range check in HostileTo(Thing, Thing) absent from HostileTo(Thing, Faction)
        if (p.CurJobDef == JobDefOf.PredatorHunt) return false;
        // Uncontrolled player-overseer mechs & non-aggressive roamers diverge between HostileTo(Thing, Thing) and HostileTo(Thing, Faction)
        if (ModsConfig.BiotechActive && MechanitorUtility.IsPlayerOverseerSubject(p) && !p.IsColonyMechPlayerControlled) return false;
        if (p.RaceProps?.Roamer == true) return false;
        // Traits with disableHostilityFrom (checked bidirectionally in HostileTo(Thing, Thing))
        List<Trait> traits = p.story?.traits?.allTraits;
        if (traits != null)
        {
            for (int i = 0; i < traits.Count; i++)
            {
                Trait tr = traits[i];
                if (tr != null && !tr.Suppressed && tr.def != null &&
                    (tr.def.disableHostilityFromAnimalType.HasValue || tr.def.disableHostilityFromFaction != null))
                {
                    return false;
                }
            }
        }
        return true;
    }

    public static void FindPathNowPrefix(PathFinder __instance, TraverseParms traverseParms, out object __state)
    {
        __state = null;
        _inFindPathNowDepth++;
        Interlocked.Increment(ref _activeFindPathNowGlobal);
        Map pfMap = __instance != null ? FieldAccess.PathFinderMap(__instance) : null;
        if (pfMap != null)
        {
            MapColliderBufferSet bufSet = MapColliders.GetOrAdd(pfMap, static _ => new MapColliderBufferSet());
            Interlocked.Increment(ref bufSet.ActiveFindPathNowCount);
            __state = bufSet;
        }
        if (FieldAccess.TryGetPlayingTicks(out int nowTicks))
        {
            Volatile.Write(ref _publishedTicksGame, nowTicks);
        }
        _forceRecycleForFindPathNow = false;
        if (!IsFastPathFinderEnabled() || __instance == null || FieldAccess.PathFinderDisposed(__instance))
        {
            return;
        }

        Pawn pawn = traverseParms.pawn;
        Faction wantFac = pawn?.HostFaction ?? pawn?.Faction;
        bool wantDrafted = pawn != null && pawn.Drafted;
        var wantLord = pawn?.GetLord();
        bool wantHasLordGrid = wantLord?.LordJob != null && wantLord.LordJob.GetWalkGrid(pawn).IsCreated;

        // Ensure FactionSource has populated blueprint/frame costs for wantFac even if GatherData already ran earlier this tick for another faction!
        if (wantFac != null)
        {
            PathFinderMapData mapData = FieldAccess.PathFinderMapDataField(__instance);
            if (mapData != null)
            {
                FactionSource facSrc = MapDataFactions(mapData);
                if (facSrc != null && !facSrc.HasFactionData(wantFac))
                {
                    ref int lastGather = ref FieldAccess.PathMapDataLastGatherTick(mapData);
                    if (lastGather >= 0 && lastGather == GenTicks.TicksGame)
                    {
                        lastGather = GenTicks.TicksGame - 1;
                    }
                }
            }
        }

        if (!GridMetas.TryGetValue(__instance, out var metaDict) || metaDict.Count == 0)
        {
            return;
        }

        bool needsRecycle = wantHasLordGrid;
        if (!needsRecycle)
        {
            foreach (var kv in metaDict)
            {
                CachedGridMeta meta = kv.Value;
                if (meta.HasLordOrCustomOrAvoid ||
                    !ReferenceEquals(meta.Faction, wantFac) ||
                    meta.IsDrafted != wantDrafted ||
                    !ReferenceEquals(meta.Lord, wantLord))
                {
                    needsRecycle = true;
                    break;
                }
            }
        }

        if (needsRecycle)
        {
            _forceRecycleForFindPathNow = true;
            // Directly complete any scheduled jobs and recycle gridJobLookup immediately — even when GatherData returns false (same tick or 0 cellDeltas)!
            CompleteScheduledHandles(__instance);
            CallRecycleGridJobData?.Invoke(__instance);
        }
    }

    public static Exception FindPathNowFinalizer(Exception __exception, object __state)
    {
        if (__state is MapColliderBufferSet bufSet)
        {
            Interlocked.Decrement(ref bufSet.ActiveFindPathNowCount);
        }
        Interlocked.Decrement(ref _activeFindPathNowGlobal);
        if (_inFindPathNowDepth > 0) _inFindPathNowDepth--;
        _forceRecycleForFindPathNow = false;
        return __exception;
    }

    public static void OnRecycleGridJobData(PathFinder __instance)
    {
        if (__instance != null && GridMetas.TryGetValue(__instance, out var dict))
        {
            dict.Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RectHasAnyBlueprintOrFrame(Map map, CellRect tb)
    {
        bool hasBlueprints = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).Count > 0;
        bool hasFrames = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame).Count > 0;
        if (!hasBlueprints && !hasFrames)
        {
            return false;
        }
        int mapX = map.Size.x;
        int mapZ = map.Size.z;
        int minX = Math.Max(0, tb.minX);
        int maxX = Math.Min(mapX - 1, tb.maxX);
        int minZ = Math.Max(0, tb.minZ);
        int maxZ = Math.Min(mapZ - 1, tb.maxZ);
        List<Blueprint>[] bpArr = map.blueprintGrid.InnerArray;
        Building[] edArr = map.edificeGrid.InnerArray;
        ThingGrid thingGrid = map.thingGrid;
        for (int z = minZ; z <= maxZ; z++)
        {
            int row = z * mapX;
            for (int x = minX; x <= maxX; x++)
            {
                int idx = row + x;
                List<Blueprint> bps = bpArr[idx];
                if ((bps != null && bps.Count > 0) || edArr[idx] is Frame)
                {
                    return true;
                }
                if (hasFrames)
                {
                    List<Thing> cellThings = thingGrid.ThingsListAtFast(idx);
                    for (int k = 0; k < cellThings.Count; k++)
                    {
                        if (cellThings[k] is Frame)
                        {
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    public static void MapGridRequestForPostfix(PathRequest request, ref PathFinder.MapGridRequest __result)
    {
        if (!IsFastPathFinderEnabled() || request == null)
        {
            return;
        }
        var tp = __result.traverseParams;
        if (tp.targetBuildable.Area > 0)
        {
            Map map = request.map ?? request.pawn?.Map;
            if (map != null && !RectHasAnyBlueprintOrFrame(map, tp.targetBuildable))
            {
                __result.traverseParams = new PathFinder.UnmanagedGridTraverseParams(
                    tp.mode,
                    tp.canBashFences,
                    tp.fenceBlocked,
                    tp.avoidPersistentDanger,
                    tp.avoidDarknessDanger,
                    tp.avoidFog,
                    CellRect.Empty);
            }
        }
    }

    internal static bool TryPatchCachedGridsIncrementally(PathFinder pf, PathFinderMapData mapData, List<IntVec3> cellDeltas)
    {
        if (!IsFastPathFinderEnabled() || _forceRecycleForFindPathNow)
        {
            _forceRecycleForFindPathNow = false;
            return false;
        }
        if (pf == null || mapData == null || GetScheduledGridJobsList == null) return false;
        int schedCount = GetScheduledGridJobsList(pf).Count;
        if (schedCount == 0) return true; // Nothing cached to recycle!

        if (!GridMetas.TryGetValue(pf, out var metaDict) || metaDict.Count != schedCount)
        {
            return false;
        }
        foreach (var kv in metaDict)
        {
            if (kv.Value.HasLordOrCustomOrAvoid || !kv.Value.Output.grid.IsCreated)
            {
                return false;
            }
        }

        Map map = FieldAccess.PathFinderMap(pf);
        if (map == null) return false;
        CellIndices cellIndices = map.cellIndices;
        int numCells = cellIndices.NumGridCells;
        int deltaCount = cellDeltas.Count;

        CostSource normalCost = MapDataNormalCost(mapData);
        CostSource fenceCost = MapDataFenceCost(mapData);
        BuildingSource buildings = MapDataBuildings(mapData);
        WaterSource water = MapDataWater(mapData);
        FenceSource fences = MapDataFences(mapData);
        FactionSource factions = MapDataFactions(mapData);
        FogSource fogged = MapDataFogged(mapData);
        DarknessSource darkness = MapDataDarkness(mapData);
        PersistentDangerSource persistDanger = MapDataPersistDanger(mapData);
        PerceptualSource perceptual = MapDataPerceptual(mapData);
        AreaSource areas = MapDataAreas(mapData);
        ref NativeBitArray emptyBit = ref MapDataEmptyBitGrid(mapData);
        ref NativeArray<ushort> emptyUShort = ref MapDataEmptyUShortGrid(mapData);
        ref NativeArray<byte> emptyByte = ref MapDataEmptyByteGrid(mapData);

        foreach (var kv in metaDict)
        {
            PathFinder.MapGridRequest query = kv.Key;
            CachedGridMeta meta = kv.Value;

            PathGridJob job = default;
            job.traverseParams = query.traverseParams;
            job.tuning = query.tuning;
            job.indicies = cellIndices;
            job.grid = meta.Output.grid;
            job.pathGridDirect = query.traverseParams.fenceBlocked ? fenceCost.Data : normalCost.Data;
            job.building = buildings.Buildings;
            job.buildingDestroyable = buildings.Destroyable;
            job.player = buildings.Player;
            job.water = water.Data;
            job.fence = fences.Data;
            job.factionCosts = factions[meta.Faction];
            job.buildingHitPoints = buildings.Hitpoints;
            job.fogged = fogged.Data;
            job.darknessDanger = darkness.Data;
            job.persistentDanger = persistDanger.Data;
            job.perceptualCost = meta.IsDrafted ? perceptual.CostDrafted : perceptual.CostUndrafted;
            job.lordGrid = emptyBit.AsReadOnly();
            job.allowedGrid = query.allowedArea != null ? areas.DataForArea(query.allowedArea).AsReadOnly() : emptyBit.AsReadOnly();
            job.custom = query.customizer != null ? query.customizer.GetOffsetGrid().AsReadOnly() : emptyUShort.AsReadOnly();
            job.avoidGrid = query.avoidGrid?.Grid ?? emptyByte.AsReadOnly();

            for (int i = 0; i < deltaCount; i++)
            {
                int cIdx = cellIndices.CellToIndex(cellDeltas[i]);
                if ((uint)cIdx < (uint)numCells)
                {
                    job.Execute(cIdx);
                }
            }
        }
        return true;
    }

    public static IEnumerable<CodeInstruction> ScheduleGridJobTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo replacement = AccessTools.Method(typeof(FastPathFinderPatches), nameof(ScheduleOrComputePathGrid));
        foreach (CodeInstruction ci in instructions)
        {
            if (ci.operand is MethodInfo mi &&
                mi.Name == nameof(IJobParallelForExtensions.Schedule) &&
                mi.DeclaringType == typeof(IJobParallelForExtensions) &&
                mi.IsGenericMethod &&
                mi.GetGenericArguments().Length == 1 &&
                mi.GetGenericArguments()[0] == typeof(PathGridJob))
            {
                ci.operand = replacement;
            }
            yield return ci;
        }
    }

    public static JobHandle ScheduleOrComputePathGrid(PathGridJob job, int arrayLength, int innerloopBatchCount, JobHandle dependsOn)
    {
        if (!IsFastPathFinderEnabled())
        {
            _lastSingleScheduledGrid = default;
            return job.Schedule(arrayLength, innerloopBatchCount, dependsOn);
        }
        _lastSingleScheduledGrid = job.grid;
        if (_bitPtrVerified &&
            job.grid.IsCreated &&
            job.grid.Length == arrayLength &&
            arrayLength > 0)
        {
            dependsOn.Complete();
            ComputePathGridFast(ref job, arrayLength);
            return default;
        }
        return job.Schedule(arrayLength, innerloopBatchCount, dependsOn);
    }

    public static void ScheduleGridJobPostfix(PathFinder __instance, PathRequest request)
    {
        NativeArray<int> grid = _lastSingleScheduledGrid;
        _lastSingleScheduledGrid = default;
        if (!IsFastPathFinderEnabled() ||
            !_bitPtrVerified ||
            __instance == null ||
            request == null ||
            !grid.IsCreated)
        {
            return;
        }

        PathFinder.MapGridRequest query = PathFinder.MapGridRequest.For(request);
        bool isDrafted = request.pawn != null && request.pawn.Drafted;
        Faction reqFac = request.RequesterFaction;
        var requesterLord = request.RequesterLord;
        bool hasLordWalkGrid = requesterLord?.LordJob != null && requesterLord.LordJob.GetWalkGrid(request.pawn).IsCreated;

        Dictionary<PathFinder.MapGridRequest, CachedGridMeta> metaDict = GridMetas.GetOrAdd(__instance, static _ => new Dictionary<PathFinder.MapGridRequest, CachedGridMeta>(8));
        metaDict[query] = new CachedGridMeta
        {
            Faction = reqFac,
            Lord = requesterLord,
            IsDrafted = isDrafted,
            HasLordOrCustomOrAvoid = hasLordWalkGrid || query.customizer != null || query.avoidGrid != null,
            LastComputedCallId = _schedBatchCallId,
            Output = new PathFinder.GridJobOutput { grid = grid }
        };
    }

    public static bool ForceCompleteScheduledJobsPrefix(PathFinder __instance)
    {
        if (!IsFastPathFinderEnabled() || __instance == null)
        {
            return true;
        }
        int pCount = GetScheduledPathJobsList(__instance).Count;
        int gCount = GetScheduledGridJobsList(__instance).Count;
        for (int i = 0; i < pCount; i++)
        {
            GetScheduledPathHandleAt(__instance, i).Complete();
        }
        for (int j = 0; j < gCount; j++)
        {
            GetScheduledGridHandleAt(__instance, j).Complete();
        }
        return false;
    }

    public static bool ScheduleGridJobsPrefix(PathFinder __instance, ref JobHandle __result)
    {
        bool opt = IsFastPathFinderEnabled() && _bitPtrVerified;
        if (!opt || __instance == null)
        {
            return true;
        }

        List<PathRequest> currentWork = FieldAccess.PathFinderTmpCurrentWork(__instance);
        int workCount = currentWork.Count;
        if (workCount == 0)
        {
            __result = default;
            return false;
        }

        Map map = FieldAccess.PathFinderMap(__instance);
        PathFinderMapData mapData = FieldAccess.PathFinderMapDataField(__instance);
        Queue<PathFinder.GridJobOutput> outputsQueue = FieldAccess.PathFinderGridJobOutputs(__instance);
        int numCells = map.cellIndices.NumGridCells;
        int ticksGame = GenTicks.TicksGame;
        int callId = ++_schedBatchCallId;

        Dictionary<PathFinder.MapGridRequest, CachedGridMeta> metaDict = GridMetas.GetOrAdd(__instance, static _ => new Dictionary<PathFinder.MapGridRequest, CachedGridMeta>(8));

        for (int i = 0; i < workCount; i++)
        {
            PathRequest req = currentWork[i];
            PathFinder.MapGridRequest query = PathFinder.MapGridRequest.For(req);
            bool isDrafted = req.pawn != null && req.pawn.Drafted;
            Faction reqFac = req.RequesterFaction;
            var reqLord = req.RequesterLord;
            bool hasLordOrCustom = (reqLord?.LordJob != null && reqLord.LordJob.GetWalkGrid(req.pawn).IsCreated) ||
                                   query.customizer != null ||
                                   query.avoidGrid != null;

            if (!GridLookupContainsKey(__instance, query))
            {
                if (!outputsQueue.TryDequeue(out PathFinder.GridJobOutput output))
                {
                    output.Initalize(numCells);
                }
                PathGridJob job = default;
                mapData.ParameterizeGridJob(req, ref query, ref job, ref output);
                ComputePathGridFast(ref job, numCells);
                StoreScheduledGridJob(__instance, query, output, ticksGame);
                metaDict[query] = new CachedGridMeta
                {
                    Faction = reqFac,
                    Lord = reqLord,
                    IsDrafted = isDrafted,
                    HasLordOrCustomOrAvoid = hasLordOrCustom,
                    LastComputedCallId = callId,
                    Output = output
                };
            }
            else if (metaDict.TryGetValue(query, out CachedGridMeta existing) &&
                     existing.LastComputedCallId != callId &&
                     existing.Output.grid.IsCreated &&
                     (existing.IsDrafted != isDrafted ||
                      !ReferenceEquals(existing.Faction, reqFac) ||
                      !ReferenceEquals(existing.Lord, reqLord) ||
                      existing.HasLordOrCustomOrAvoid ||
                      hasLordOrCustom))
            {
                // Refresh cross-tick cached grid whenever Faction, Drafted, or Lord/Custom/Avoid state differs!
                PathFinder.GridJobOutput output = existing.Output;
                PathGridJob job = default;
                mapData.ParameterizeGridJob(req, ref query, ref job, ref output);
                ComputePathGridFast(ref job, numCells);
                metaDict[query] = new CachedGridMeta
                {
                    Faction = reqFac,
                    Lord = reqLord,
                    IsDrafted = isDrafted,
                    HasLordOrCustomOrAvoid = hasLordOrCustom,
                    LastComputedCallId = callId,
                    Output = output
                };
            }
        }

        __result = default;
        return false;
    }

    public static bool ScheduleBatchedPathJobsPrefix(PathFinder __instance)
    {
        bool opt = IsFastPathFinderEnabled();
        CheckOptTransition(opt);
        if (!opt || __instance == null)
        {
            return true;
        }

        List<PathRequest> tmpWork = FieldAccess.PathFinderTmpCurrentWork(__instance);
        if (tmpWork.Count == 0)
        {
            return false;
        }

        Map map = FieldAccess.PathFinderMap(__instance);
        if (map == null)
        {
            return true;
        }
        int ticksGame = GenTicks.TicksGame;
        Volatile.Write(ref _publishedTicksGame, ticksGame);
        MapColliderBufferSet bufSet = MapColliders.GetOrAdd(map, static _ => new MapColliderBufferSet());

        // Snapshot doors/providers/pawns once on Main Thread, warm DoorOpenSpeed in FastStatCache every 90 ticks per map,
        // and build an immutable double-buffered value-type ColliderSnapshot[] per map (zero Pawn references!).
        FieldAccess.CallPathFinderEnsureDoorsPawnsCached(__instance);
        List<Thing> doors = FieldAccess.PathFinderCachedDoors(__instance);
        if (bufSet.DoorsWarmedCount != doors.Count || !FieldAccess.IsTickValid(ticksGame, bufSet.DoorsWarmedExpireTick, 90))
        {
            for (int i = 0; i < doors.Count; i++)
            {
                if (doors[i] is Building_Door bd)
                {
                    _ = bd.TicksToOpenNow;
                }
            }
            bufSet.DoorsWarmedCount = doors.Count;
            bufSet.DoorsWarmedExpireTick = ticksGame + 90;
        }

        List<Pawn> allPawns = FieldAccess.PathFinderCachedPawns(__instance);
        int pTotal = allPawns.Count;
        int writeSlotIdx = (Volatile.Read(ref bufSet.ActiveSlotIndex) ^ 1) & 1;
        ColliderBufferSlot slot = bufSet.Slots[writeSlotIdx];
        ColliderSnapshot[] snaps = slot.Buffer;
        if (snaps.Length < pTotal)
        {
            snaps = slot.Buffer = new ColliderSnapshot[Math.Max(pTotal * 2, 256)];
        }

        Faction playerFac = Faction.OfPlayerSilentFail;
        int colliderCount = 0;
        for (int i = 0; i < pTotal; i++)
        {
            Pawn p = allPawns[i];
            if (p == null || p.Destroyed || p.Discarded || !p.Spawned || p.kindDef == null || !p.kindDef.collidesWithPawns)
            {
                continue;
            }
            if (!PawnUtility.ShouldCollideWithPawns(p))
            {
                continue;
            }

            ushort flags = 0;
            Pawn_PathFollower pather = p.pather;
            bool isMoving = pather != null && FieldAccess.PatherMoving(pather);
            if (isMoving) flags |= ColFlagMoving;

            Job otherJob = p.CurJob;
            if (otherJob != null && (otherJob.collideWithPawns || otherJob.def.collideWithPawns || (p.jobs?.curDriver != null && p.jobs.curDriver.collideWithPawns)))
            {
                flags |= ColFlagJobCollides;
            }

            Faction pFac = p.Faction;
            bool simpleFac = IsSimplePairwiseHostilityPawn(p);
            if (simpleFac) flags |= ColFlagSimpleFactionMember;
            if (InvisibilityUtility.IsPsychologicallyInvisible(p)) flags |= ColFlagHasPsychInvisibility;
            if (playerFac != null && p.HostileTo(playerFac)) flags |= ColFlagHostileToPlayer;

            snaps[colliderCount++] = new ColliderSnapshot
            {
                ThingId = p.thingIDNumber,
                Position = p.Position,
                NextCell = isMoving ? pather.nextCell : p.Position,
                BodySize = p.BodySize,
                FactionLoadId = pFac?.loadID ?? -1,
                IndexInJobPawns = i,
                Flags = flags
            };
        }

        slot.Count = colliderCount;
        Volatile.Write(ref slot.Tick, ticksGame);
        Volatile.Write(ref bufSet.ActiveSlotIndex, writeSlotIdx);

        return true;
    }

    internal static unsafe void ComputePathGridForTest(ref PathGridJob job, int numCells) => ComputePathGridFast(ref job, numCells);

    private static unsafe void ComputePathGridFast(ref PathGridJob job, int numCells)
    {
        int* pPathDirect = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(job.pathGridDirect);
        ushort* pPerceptual = (ushort*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(job.perceptualCost);
        ushort* pFaction = (ushort*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(job.factionCosts);
        ushort* pHitPoints = (ushort*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(job.buildingHitPoints);
        byte* pAvoid = job.avoidGrid.Length > 0 ? (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(job.avoidGrid) : null;
        ushort* pCustom = job.custom.Length > 0 ? (ushort*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(job.custom) : null;
        int* pOut = (int*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(job.grid);

        ulong* pAllowed = ExtractBitBufferPtr(job.allowedGrid);
        ulong* pBuilding = ExtractBitBufferPtr(job.building);
        ulong* pDestroyable = ExtractBitBufferPtr(job.buildingDestroyable);
        ulong* pFence = ExtractBitBufferPtr(job.fence);
        ulong* pLord = ExtractBitBufferPtr(job.lordGrid);
        ulong* pWater = ExtractBitBufferPtr(job.water);
        ulong* pDarkDanger = ExtractBitBufferPtr(job.darknessDanger);
        ulong* pPersistDanger = ExtractBitBufferPtr(job.persistentDanger);
        ulong* pFog = ExtractBitBufferPtr(job.fogged);
        ulong* pPlayer = ExtractBitBufferPtr(job.player);

        TraverseMode mode = job.traverseParams.mode;
        bool passAllDestroyableThings = mode == TraverseMode.PassAllDestroyableThings || mode == TraverseMode.PassAllDestroyableThingsNotWater;
        bool passPlayerDestroyable = mode == TraverseMode.PassAllDestroyablePlayerOwnedThings;
        bool passWater = mode != TraverseMode.NoPassClosedDoorsOrWater && mode != TraverseMode.PassAllDestroyableThingsNotWater;
        bool fenceBlocked = job.traverseParams.fenceBlocked;
        bool canBashFences = job.traverseParams.canBashFences;
        bool avoidPersistentDanger = job.traverseParams.avoidPersistentDanger;
        bool avoidDarknessDanger = job.traverseParams.avoidDarknessDanger;
        bool avoidFog = job.traverseParams.avoidFog;
        CellRect targetBuildable = job.traverseParams.targetBuildable;

        PathFinderCostTuning tuning = job.tuning;
        int costWater = tuning.costWater;
        int costDanger = tuning.costDanger;
        int costOffLord = tuning.costOffLordWalkGrid;
        int costBlockedWallBase = tuning.costBlockedWallBase;
        float costBlockedWallExtra = tuning.costBlockedWallExtraPerHitPoint;
        int costBlockedDoor = tuning.costBlockedDoor;
        float costBlockedDoorExtra = tuning.costBlockedDoorPerHitPoint;

        bool hasAvoid = pAvoid != null;
        bool hasCustom = pCustom != null;
        bool hasAllowed = job.allowedGrid.Length > 0 && pAllowed != null;
        bool hasLord = job.lordGrid.Length > 0 && pLord != null;

        int wordCount = (numCells + 63) >> 6;
        for (int w = 0; w < wordCount; w++)
        {
            int baseIdx = w << 6;
            int count = Math.Min(64, numCells - baseIdx);
            ulong validBits = count == 64 ? ulong.MaxValue : ((1UL << count) - 1UL);

            ulong destroyableMask = 0UL;
            if (fenceBlocked && canBashFences && pFence != null)
            {
                destroyableMask |= pFence[w];
            }
            if (pBuilding != null && pDestroyable != null)
            {
                if (passAllDestroyableThings)
                {
                    destroyableMask |= pBuilding[w] & pDestroyable[w];
                }
                else if (passPlayerDestroyable && pPlayer != null)
                {
                    destroyableMask |= pBuilding[w] & pDestroyable[w] & pPlayer[w];
                }
            }

            ulong waterWord = pWater != null ? pWater[w] : 0UL;
            ulong fenceWord = pFence != null ? pFence[w] : 0UL;
            ulong waterSpecial = (!passWater || costWater >= 0) ? waterWord : 0UL;
            ulong blockFenceMask = (fenceBlocked && !canBashFences) ? fenceWord : 0UL;
            ulong bashFenceCostMask = (fenceBlocked && passAllDestroyableThings) ? fenceWord : 0UL;
            ulong disAllowedMask = hasAllowed ? ~pAllowed[w] : 0UL;
            ulong dangerMask = (avoidPersistentDanger && pPersistDanger != null ? pPersistDanger[w] : 0UL) |
                               (avoidDarknessDanger && pDarkDanger != null ? pDarkDanger[w] : 0UL);
            ulong offLordMask = hasLord ? ~pLord[w] : 0UL;
            ulong fogMask = (avoidFog && pFog != null) ? pFog[w] : 0UL;

            ulong specialMask = (destroyableMask | waterSpecial | blockFenceMask | bashFenceCostMask | disAllowedMask | dangerMask | offLordMask | fogMask) & validBits;

            if (specialMask == 0UL && !hasCustom)
            {
                int end = baseIdx + count;
                if (!hasAvoid)
                {
                    for (int i = baseIdx; i < end; i++)
                    {
                        int d = pPathDirect[i];
                        pOut[i] = d >= 10000 ? 10000 : (d + pPerceptual[i] + pFaction[i]);
                    }
                }
                else
                {
                    for (int i = baseIdx; i < end; i++)
                    {
                        int d = pPathDirect[i];
                        pOut[i] = d >= 10000 ? 10000 : (d + pPerceptual[i] + pFaction[i] + (pAvoid[i] << 3));
                    }
                }
            }
            else
            {
                for (int b = 0; b < count; b++)
                {
                    int idx = baseIdx + b;
                    ulong bit = 1UL << b;

                    int d = pPathDirect[idx];
                    bool isDestroyable = d >= 10000 && (destroyableMask & bit) != 0UL;

                    if (d >= 10000 && !isDestroyable)
                    {
                        pOut[idx] = 10000;
                        continue;
                    }
                    if (hasCustom && pCustom[idx] >= 10000)
                    {
                        pOut[idx] = 10000;
                        continue;
                    }
                    bool isWater = (waterWord & bit) != 0UL;
                    if (!passWater && isWater)
                    {
                        pOut[idx] = 10000;
                        continue;
                    }
                    if ((blockFenceMask & bit) != 0UL)
                    {
                        pOut[idx] = 10000;
                        continue;
                    }

                    int num = isDestroyable
                        ? (costBlockedWallBase + Mathf.RoundToInt((float)(int)pHitPoints[idx] * costBlockedWallExtra))
                        : ((costWater < 0 || !isWater) ? d : costWater);

                    if (costWater <= 0 || !isWater)
                    {
                        num += pPerceptual[idx];
                    }
                    if (hasAvoid)
                    {
                        num += pAvoid[idx] << 3;
                    }
                    if ((disAllowedMask & bit) != 0UL)
                    {
                        num += 600;
                    }
                    if ((bashFenceCostMask & bit) != 0UL)
                    {
                        num += costBlockedDoor + Mathf.RoundToInt((float)(int)pHitPoints[idx] * costBlockedDoorExtra);
                    }
                    num += pFaction[idx];
                    if ((dangerMask & bit) != 0UL)
                    {
                        num += costDanger;
                    }
                    if ((offLordMask & bit) != 0UL)
                    {
                        num += costOffLord;
                    }
                    if ((fogMask & bit) != 0UL)
                    {
                        num += 600;
                    }
                    if (hasCustom)
                    {
                        num += pCustom[idx];
                    }
                    pOut[idx] = num;
                }
            }
        }

        // Exact post-fixup for the 1..N cells inside targetBuildable where factionCosts[idx] is excluded!
        if (targetBuildable.Area > 0)
        {
            int mapX = job.indicies.SizeX;
            int mapZ = job.indicies.SizeZ;
            int minX = Math.Max(0, targetBuildable.minX);
            int maxX = Math.Min(mapX - 1, targetBuildable.maxX);
            int minZ = Math.Max(0, targetBuildable.minZ);
            int maxZ = Math.Min(mapZ - 1, targetBuildable.maxZ);

            for (int z = minZ; z <= maxZ; z++)
            {
                int row = z * mapX;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = row + x;
                    if ((uint)idx >= (uint)numCells) continue;
                    ushort fc = pFaction[idx];
                    if (fc == 0) continue;

                    int w = idx >> 6;
                    ulong bit = 1UL << (idx & 63);
                    int d = pPathDirect[idx];
                    bool isDestroyable = d >= 10000 &&
                                         ((fenceBlocked && canBashFences && pFence != null && (pFence[w] & bit) != 0UL) ||
                                          (pBuilding != null && pDestroyable != null && (pBuilding[w] & pDestroyable[w] & bit) != 0UL &&
                                           (passAllDestroyableThings || (passPlayerDestroyable && pPlayer != null && (pPlayer[w] & bit) != 0UL))));
                    bool passable = (d < 10000 || isDestroyable) &&
                                    (!hasCustom || pCustom[idx] < 10000) &&
                                    (passWater || pWater == null || (pWater[w] & bit) == 0UL) &&
                                    (!(fenceBlocked && !canBashFences) || pFence == null || (pFence[w] & bit) == 0UL);
                    if (passable)
                    {
                        pOut[idx] -= fc;
                    }
                }
            }
        }

        Interlocked.Increment(ref DiagFastGridJobsExecuted);
    }

    public static bool PathFinderTickPrefix(PathFinder __instance)
    {
        bool opt = IsFastPathFinderEnabled();
        CheckOptTransition(opt);
        if (!opt || __instance == null) return true;
        if (FieldAccess.PathFinderDisposed(__instance)) return false;
        if (FieldAccess.PathFinderWorkQueue(__instance).Count == 0 &&
            FieldAccess.PathFinderTmpCurrentWork(__instance).Count == 0 &&
            GetScheduledPathJobsList(__instance).Count == 0)
        {
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanShareCellByBodySizeFast(float b1, float b2)
    {
        if (b1 >= 1.5f || b2 >= 1.5f || b1 <= 0f || b2 <= 0f) return false;
        float ratio = b1 / b2;
        if (ratio < 1f) ratio = 1f / ratio;
        return ratio > 3.57f;
    }

    public static bool PathGridDoorsBlockedJobExecutePrefix(PathGridDoorsBlockedJob __instance)
    {
        bool opt = IsFastPathFinderEnabled();
        CheckOptTransition(opt);
        if (!opt || __instance == null || __instance.map == null) return true;

        ColliderSnapshot[] preFiltered = null;
        int colCnt = -1;
        // CRITICAL: Synchronous PathFinder.FindPathNow never updates MapColliders (ScheduleBatchedPathJobsPrefix does),
        // AND schedules PathGridDoorsBlockedJob onto Unity Job Worker threads (where [ThreadStatic] _inFindPathNowDepth is 0).
        // Use atomic cross-thread ActiveFindPathNowCount + published current tick so workers never consume a stale snapshot!
        if (_inFindPathNowDepth == 0 &&
            Volatile.Read(ref _activeFindPathNowGlobal) == 0 &&
            __instance.pawns is List<Pawn> &&
            MapColliders.TryGetValue(__instance.map, out MapColliderBufferSet bufSet) &&
            Volatile.Read(ref bufSet.ActiveFindPathNowCount) == 0)
        {
            ColliderBufferSlot slot = bufSet.Slots[Volatile.Read(ref bufSet.ActiveSlotIndex)];
            int snapTick = Volatile.Read(ref slot.Tick);
            int curTick = UnityData.IsInMainThread ? GenTicks.TicksGame : Volatile.Read(ref _publishedTicksGame);
            if (snapTick >= 0 && snapTick == curTick)
            {
                preFiltered = slot.Buffer;
                colCnt = slot.Count;
            }
        }
        return !ExecuteDoorBlockedFast(__instance, preFiltered, colCnt);
    }

    private static unsafe bool ExecuteDoorBlockedFast(PathGridDoorsBlockedJob job, ColliderSnapshot[] preFilteredColliders, int colliderCount)
    {
        int numCells = job.providerCost.Length;
        ushort* pCost = (ushort*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(job.providerCost);
        bool* pBlocked = (bool*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(job.blocked);
        if (pCost == null || pBlocked == null || job.blocked.Length != numCells) return false;

        DoorBlockedTracker tracker = DoorTrackers.GetOrAdd((IntPtr)pCost, static _ => new DoorBlockedTracker());
        lock (tracker)
        {
            tracker.OwnerMap = job.map;
            if (!tracker.Initialized || tracker.ForceFullClear || tracker.Length != numCells)
            {
                new Span<ushort>(pCost, numCells).Clear();
                new Span<bool>(pBlocked, numCells).Clear();
                tracker.Length = numCells;
                tracker.Initialized = true;
                tracker.ForceFullClear = false;
                tracker.DirtyCostCount = 0;
                tracker.DirtyBlockedCount = 0;
            }
            else
            {
                int[] dCostArr = tracker.DirtyCostIndices;
                int cCnt = tracker.DirtyCostCount;
                for (int i = 0; i < cCnt; i++) pCost[dCostArr[i]] = 0;
                tracker.DirtyCostCount = 0;

                int[] dBlkArr = tracker.DirtyBlockedIndices;
                int bCnt = tracker.DirtyBlockedCount;
                for (int i = 0; i < bCnt; i++) pBlocked[dBlkArr[i]] = false;
                tracker.DirtyBlockedCount = 0;
            }

            int[] dirtyCost = tracker.DirtyCostIndices;
            int costCount = 0;
            bool overflow = false;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void RecordCostWrite(int idx, ushort val)
            {
                if (val == 0) return;
                if (pCost[idx] == 0)
                {
                    if (costCount < dirtyCost.Length) dirtyCost[costCount++] = idx;
                    else overflow = true;
                }
                pCost[idx] = val;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void RecordCostAdd(int idx, ushort add)
            {
                if (add == 0) return;
                if (pCost[idx] == 0)
                {
                    if (costCount < dirtyCost.Length) dirtyCost[costCount++] = idx;
                    else overflow = true;
                }
                pCost[idx] += add;
            }

            CellIndices cellIndices = job.map.cellIndices;
            int mapX = job.map.Size.x;
            int mapZ = job.map.Size.z;
            Pawn thisPawn = job.pawn;

            if (job.doors is List<Thing> doorList)
            {
                TraverseParms tParms = job.traverseParams;
                PathFinderCostTuning tuning = job.tuning;
                int dCount = doorList.Count;
                for (int i = 0; i < dCount; i++)
                {
                    if (doorList[i] is not Building_Door bd) continue;
                    ushort dCost = PathUtility.GetDoorCost(bd, tParms, thisPawn, tuning);
                    if (dCost == 0) continue;
                    IntVec2 sz = bd.def.size;
                    if (sz.x == 1 && sz.z == 1)
                    {
                        IntVec3 dp = bd.Position;
                        int idx = dp.z * mapX + dp.x;
                        if ((uint)idx < (uint)numCells) RecordCostWrite(idx, dCost);
                    }
                    else
                    {
                        CellRect rect = bd.OccupiedRect();
                        int rMinZ = Math.Max(0, rect.minZ);
                        int rMaxZ = Math.Min(mapZ - 1, rect.maxZ);
                        int rMinX = Math.Max(0, rect.minX);
                        int rMaxX = Math.Min(mapX - 1, rect.maxX);
                        for (int z = rMinZ; z <= rMaxZ; z++)
                        {
                            int row = z * mapX;
                            for (int x = rMinX; x <= rMaxX; x++)
                            {
                                RecordCostWrite(row + x, dCost);
                            }
                        }
                    }
                }
            }
            else if (job.doors != null)
            {
                for (int i = 0; i < job.doors.Count; i++)
                {
                    if (job.doors[i] is not Building_Door bd) continue;
                    ushort dCost = PathUtility.GetDoorCost(bd, job.traverseParams, thisPawn, job.tuning);
                    if (dCost == 0) continue;
                    CellRect rect = bd.OccupiedRect();
                    int rMinZ = Math.Max(0, rect.minZ);
                    int rMaxZ = Math.Min(mapZ - 1, rect.maxZ);
                    int rMinX = Math.Max(0, rect.minX);
                    int rMaxX = Math.Min(mapX - 1, rect.maxX);
                    for (int z = rMinZ; z <= rMaxZ; z++)
                    {
                        int row = z * mapX;
                        for (int x = rMinX; x <= rMaxX; x++)
                        {
                            RecordCostWrite(row + x, dCost);
                        }
                    }
                }
            }

            if (thisPawn != null && job.providers != null)
            {
                if (job.providers is List<IPathFindCostProvider> provList)
                {
                    int prCount = provList.Count;
                    for (int i = 0; i < prCount; i++)
                    {
                        IPathFindCostProvider prov = provList[i];
                        if (prov == null) continue;
                        ushort add = prov.PathFindCostFor(thisPawn);
                        if (add == 0) continue;
                        CellRect rect = prov.GetOccupiedRect();
                        int rMinZ = Math.Max(0, rect.minZ);
                        int rMaxZ = Math.Min(mapZ - 1, rect.maxZ);
                        int rMinX = Math.Max(0, rect.minX);
                        int rMaxX = Math.Min(mapX - 1, rect.maxX);
                        for (int z = rMinZ; z <= rMaxZ; z++)
                        {
                            int row = z * mapX;
                            for (int x = rMinX; x <= rMaxX; x++)
                            {
                                RecordCostAdd(row + x, add);
                            }
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < job.providers.Count; i++)
                    {
                        IPathFindCostProvider prov = job.providers[i];
                        if (prov == null) continue;
                        ushort add = prov.PathFindCostFor(thisPawn);
                        if (add == 0) continue;
                        CellRect rect = prov.GetOccupiedRect();
                        int rMinZ = Math.Max(0, rect.minZ);
                        int rMaxZ = Math.Min(mapZ - 1, rect.maxZ);
                        int rMinX = Math.Max(0, rect.minX);
                        int rMaxX = Math.Min(mapX - 1, rect.maxX);
                        for (int z = rMinZ; z <= rMaxZ; z++)
                        {
                            int row = z * mapX;
                            for (int x = rMinX; x <= rMaxX; x++)
                            {
                                RecordCostAdd(row + x, add);
                            }
                        }
                    }
                }
            }

            tracker.DirtyCostCount = costCount;

            if (colliderCount == 0 || !PawnUtility.ShouldCollideWithPawns(thisPawn) || (preFilteredColliders == null && job.pawns == null))
            {
                if (overflow) tracker.ForceFullClear = true;
                Interlocked.Increment(ref DiagFastDoorJobsExecuted);
                return true;
            }

            Job curJob = thisPawn.CurJob;
            bool collideWithNonHostile = curJob != null &&
                                         (curJob.collideWithPawns || curJob.def.collideWithPawns || (thisPawn.jobs?.curDriver != null && thisPawn.jobs.curDriver.collideWithPawns));
            bool checkDist = !thisPawn.pather.BestPathHadPawnsInTheWayRecently();
            IntVec3 start = job.start;
            IntVec3 dest = job.dest;
            Faction myFac = thisPawn.Faction;
            bool canSkipSameFac = !collideWithNonHostile && IsSimplePairwiseHostilityPawn(thisPawn);

            int[] dirtyBlocked = tracker.DirtyBlockedIndices;
            int blkCount = 0;

            if (preFilteredColliders != null)
            {
                int thisId = thisPawn.thingIDNumber;
                float thisBodySize = thisPawn.BodySize;
                int myFacId = myFac?.loadID ?? -2;
                Faction playerFac = Faction.OfPlayerSilentFail;
                bool thisIsSimplePlayerPawn = canSkipSameFac && playerFac != null && ReferenceEquals(myFac, playerFac);
                bool thisIsShambler = thisPawn.IsShambler;
                IReadOnlyList<Pawn> jobPawns = job.pawns;
                int jobPawnsCount = jobPawns?.Count ?? 0;

                for (int i = 0; i < colliderCount; i++)
                {
                    ref readonly ColliderSnapshot snap = ref preFilteredColliders[i];
                    if (snap.ThingId == thisId) continue;

                    IntVec3 op = snap.Position;
                    int cIdx = op.z * mapX + op.x;
                    if ((uint)cIdx >= (uint)numCells || pBlocked[cIdx]) continue;

                    if (checkDist)
                    {
                        int d1 = Math.Abs(op.x - start.x) + Math.Abs(op.z - start.z);
                        if (d1 > 32)
                        {
                            int d2 = Math.Abs(op.x - dest.x) + Math.Abs(op.z - dest.z);
                            if (d2 > 32) continue;
                        }
                    }

                    if (CanShareCellByBodySizeFast(snap.BodySize, thisBodySize))
                    {
                        continue;
                    }

                    ushort flags = snap.Flags;
                    if (canSkipSameFac && snap.FactionLoadId == myFacId && (flags & ColFlagSimpleFactionMember) != 0)
                    {
                        continue;
                    }

                    bool blocked;
                    if (!thisIsShambler && (flags & ColFlagHasPsychInvisibility) == 0 && thisIsSimplePlayerPawn && (flags & ColFlagSimpleFactionMember) != 0)
                    {
                        // Pure value-type hostility & job-collision evaluation without dereferencing any other Pawn pointer!
                        blocked = (flags & ColFlagHostileToPlayer) != 0 || (collideWithNonHostile && (flags & ColFlagJobCollides) != 0);
                    }
                    else if (!thisIsShambler && (flags & ColFlagHasPsychInvisibility) == 0 && collideWithNonHostile && snap.FactionLoadId == myFacId && (flags & ColFlagSimpleFactionMember) != 0)
                    {
                        blocked = (flags & ColFlagJobCollides) != 0;
                    }
                    else
                    {
                        Pawn other = (uint)snap.IndexInJobPawns < (uint)jobPawnsCount ? jobPawns[snap.IndexInJobPawns] : null;
                        if (other == null || other.thingIDNumber != snap.ThingId || other.Destroyed || other.Discarded || !other.Spawned)
                        {
                            continue;
                        }
                        blocked = PawnUtility.PawnBlockedBy(thisPawn, other, collideOnlyWithStandingPawns: false, collideWithNonHostile, forPathFinder: true);
                    }

                    if (blocked)
                    {
                        pBlocked[cIdx] = true;
                        if (blkCount < dirtyBlocked.Length) dirtyBlocked[blkCount++] = cIdx;
                        else overflow = true;
                    }
                }
            }
            else if (job.pawns is List<Pawn> pawnList)
            {
                int pCount = pawnList.Count;
                for (int i = 0; i < pCount; i++)
                {
                    Pawn other = pawnList[i];
                    if (other == thisPawn || other.Destroyed || other.Discarded || !other.Spawned) continue;

                    IntVec3 op = other.Position;
                    int cIdx = op.z * mapX + op.x;
                    if ((uint)cIdx >= (uint)numCells || pBlocked[cIdx]) continue;

                    if (checkDist)
                    {
                        int d1 = Math.Abs(op.x - start.x) + Math.Abs(op.z - start.z);
                        if (d1 > 32)
                        {
                            int d2 = Math.Abs(op.x - dest.x) + Math.Abs(op.z - dest.z);
                            if (d2 > 32) continue;
                        }
                    }

                    if (canSkipSameFac &&
                        other.Faction == myFac &&
                        IsSimplePairwiseHostilityPawn(other))
                    {
                        continue;
                    }

                    if (PawnUtility.ShouldCollideWithPawns(other) &&
                        PawnUtility.PawnBlockedBy(thisPawn, other, collideOnlyWithStandingPawns: false, collideWithNonHostile, forPathFinder: true))
                    {
                        pBlocked[cIdx] = true;
                        if (blkCount < dirtyBlocked.Length) dirtyBlocked[blkCount++] = cIdx;
                        else overflow = true;
                    }
                }
            }
            else
            {
                int pCount = job.pawns.Count;
                for (int i = 0; i < pCount; i++)
                {
                    Pawn other = job.pawns[i];
                    if (other == thisPawn || other.Destroyed || other.Discarded || !other.Spawned) continue;
                    IntVec3 op = other.Position;
                    int cIdx = cellIndices.CellToIndex(op);
                    if ((uint)cIdx >= (uint)numCells || pBlocked[cIdx]) continue;
                    if (checkDist && Math.Min((op - start).LengthManhattan, (op - dest).LengthManhattan) > 32) continue;
                    if (PawnUtility.ShouldCollideWithPawns(other) &&
                        PawnUtility.PawnBlockedBy(thisPawn, other, collideOnlyWithStandingPawns: false, collideWithNonHostile, forPathFinder: true))
                    {
                        pBlocked[cIdx] = true;
                        if (blkCount < dirtyBlocked.Length) dirtyBlocked[blkCount++] = cIdx;
                        else overflow = true;
                    }
                }
            }

            tracker.DirtyBlockedCount = blkCount;
            if (overflow) tracker.ForceFullClear = true;
            Interlocked.Increment(ref DiagFastDoorJobsExecuted);
            return true;
        }
    }

    public static bool PathFinderJobExecutePrefix(ref PathFinderJob __instance)
    {
        bool opt = IsFastPathFinderEnabled();
        CheckOptTransition(opt);
        if (!opt) return true;
        return !ExecutePathFinderJobFast(ref __instance);
    }

    private static unsafe bool ExecutePathFinderJobFast(ref PathFinderJob job)
    {
        int numCells = job.indices.NumGridCells;
        if (numCells <= 0 || job.calcGrid.Length != numCells) return false;

        PathFinderJob.CalcNode* pCalc = (PathFinderJob.CalcNode*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(job.calcGrid);
        int* pGrid = (int*)job.grid.GetUnsafeReadOnlyPtr();
        ushort* pProv = (ushort*)job.providerCost.GetUnsafeReadOnlyPtr();
        bool* pBlocked = (bool*)job.blocked.GetUnsafeReadOnlyPtr();
        CellConnection* pConn = (CellConnection*)job.connectivity.GetUnsafeReadOnlyPtr();
        if (pCalc == null || pGrid == null || pProv == null || pBlocked == null || pConn == null)
        {
            return false;
        }

        CalcGridTracker tracker = CalcTrackers.GetOrAdd((IntPtr)pCalc, static _ => new CalcGridTracker());
        lock (tracker)
        {
            if (!tracker.Initialized || tracker.Length != numCells)
            {
                new Span<PathFinderJob.CalcNode>(pCalc, numCells).Clear();
                tracker.Length = numCells;
                tracker.Initialized = true;
            }

            int[] dirty = tracker.DirtyIndices;
            int dirtyCap = dirty.Length;
            int dirtyCount = 0;
            bool overflow = false;

            job.frontier.Clear();
            job.path.Clear();
            job.result.Value = default;

            ref RawPriorityQueue rawQ = ref Unsafe.As<NativePriorityQueue<int, float, FloatMinComparer>, RawPriorityQueue>(ref job.frontier);
            bool useRawHeap = _pqLayoutVerified && rawQ.ElementBuffer != null && rawQ.PriorityBuffer != null && rawQ.CountPtr != null && rawQ.Capacity > 0;
            int* qElem = useRawHeap ? rawQ.ElementBuffer : null;
            float* qPrio = useRawHeap ? rawQ.PriorityBuffer : null;
            int qCap = useRawHeap ? rawQ.Capacity : 0;
            int qCount = 0;

            CellIndices indices = job.indices;
            int mapX = indices.SizeX;
            IntVec3 destCell = job.destCell;
            int destIdx = indices.CellToIndex(destCell);
            CellRect destRect = job.destRect;
            bool singleDest = destRect.Area == 1;
            bool canBashFences = job.traverseParams.canBashFences;
            int moveCardinal = job.moveTicksCardinal;
            int moveDiagonal = job.moveTicksDiagonal;
            float hMult = 13f * job.heuristicStrength;
            var buildings = job.buildings;
            var fences = job.fences;
            ulong* pBuildBits = _bitPtrVerified ? ExtractBitBufferPtr(buildings) : null;
            ulong* pFenceBits = (!canBashFences && _bitPtrVerified) ? ExtractBitBufferPtr(fences) : null;
            var excluded = job.excludedRectIndices;

            try
            {
                int startIdx = indices.CellToIndex(job.start);
                if ((uint)startIdx >= (uint)numCells) return true;

                pCalc[startIdx].parentIndex = startIdx;
                pCalc[startIdx].status = PathFinderJob.CalcNode.Status.Open;
                dirty[dirtyCount++] = startIdx;

                if (useRawHeap)
                {
                    qElem[0] = startIdx;
                    qPrio[0] = 0f;
                    qCount = 1;
                }
                else
                {
                    job.frontier.Enqueue(startIdx, 0f);
                }

                int visited = 0;
                sbyte[] offX = OffsetX;
                sbyte[] offZ = OffsetZ;

                while (useRawHeap ? (qCount > 0) : (job.frontier.Count > 0))
                {
                    int element;
                    float priority;
                    if (useRawHeap)
                    {
                        element = qElem[0];
                        priority = qPrio[0];
                        int last = --qCount;
                        if (last > 0)
                        {
                            int moveElem = qElem[last];
                            float movePrio = qPrio[last];
                            int nodeIndex = 0;
                            int child;
                            while ((child = (nodeIndex << 2) + 1) < qCount)
                            {
                                int minElem = qElem[child];
                                float minPrio = qPrio[child];
                                int minIdx = child;
                                int childEnd = child + 4;
                                if (childEnd > qCount) childEnd = qCount;
                                while (++child < childEnd)
                                {
                                    float cPrio = qPrio[child];
                                    if (cPrio < minPrio)
                                    {
                                        minElem = qElem[child];
                                        minPrio = cPrio;
                                        minIdx = child;
                                    }
                                }
                                if (!(movePrio > minPrio))
                                {
                                    break;
                                }
                                qElem[nodeIndex] = minElem;
                                qPrio[nodeIndex] = minPrio;
                                nodeIndex = minIdx;
                            }
                            qElem[nodeIndex] = moveElem;
                            qPrio[nodeIndex] = movePrio;
                        }
                    }
                    else
                    {
                        job.frontier.Dequeue(out element, out priority);
                    }

                    PathFinderJob.CalcNode* curNode = pCalc + element;
                    if (curNode->status == PathFinderJob.CalcNode.Status.Closed || !Mathf.Approximately(priority, curNode->fCost))
                    {
                        continue;
                    }

                    int curZ = Math.DivRem(element, mapX, out int curX);
                    if (singleDest)
                    {
                        if (element == destIdx)
                        {
                            FinalizePathFast(ref job, pCalc, mapX, element);
                            break;
                        }
                    }
                    else
                    {
                        IntVec3 curCell = new IntVec3(curX, 0, curZ);
                        if (destRect.Contains(curCell))
                        {
                            bool isExcluded = false;
                            int excLen = excluded.IsCreated ? excluded.Length : 0;
                            for (int exIdx = 0; exIdx < excLen; exIdx++)
                            {
                                if (excluded[exIdx] == element)
                                {
                                    isExcluded = true;
                                    break;
                                }
                            }
                            if (!isExcluded)
                            {
                                FinalizePathFast(ref job, pCalc, mapX, element);
                                break;
                            }
                        }
                    }

                    if (visited >= numCells)
                    {
                        break;
                    }

                    int curGCost = curNode->gCost;
                    uint connMask = (byte)pConn[element];
                    while (connMask != 0u)
                    {
                        int bit = BitOperations.TrailingZeroCount(connMask);
                        connMask &= connMask - 1u;

                        int nx = curX + offX[bit];
                        int nz = curZ + offZ[bit];
                        int nIdx = nz * mapX + nx;
                        PathFinderJob.CalcNode* nNode = pCalc + nIdx;
                        if (nNode->status == PathFinderJob.CalcNode.Status.Closed)
                        {
                            continue;
                        }

                        ushort prov = pProv[nIdx];
                        int stepCost = prov == ushort.MaxValue ? 10000 : (Math.Max(pGrid[nIdx], (int)prov) + (pBlocked[nIdx] ? 175 : 0));
                        if (stepCost >= 10000)
                        {
                            continue;
                        }

                        if (bit >= 4)
                        {
                            int adj1 = curZ * mapX + nx;
                            ushort p1 = pProv[adj1];
                            int c1 = p1 == ushort.MaxValue ? 10000 : (Math.Max(pGrid[adj1], (int)p1) + (pBlocked[adj1] ? 175 : 0));
                            if (c1 >= 10000) continue;
                            if (pBuildBits != null ? (((pBuildBits[adj1 >> 6] >> (adj1 & 63)) & 1UL) != 0UL) : buildings.IsSet(adj1)) continue;
                            if (!canBashFences && (pFenceBits != null ? (((pFenceBits[adj1 >> 6] >> (adj1 & 63)) & 1UL) != 0UL) : fences.IsSet(adj1))) continue;

                            int adj2 = nz * mapX + curX;
                            ushort p2 = pProv[adj2];
                            int c2 = p2 == ushort.MaxValue ? 10000 : (Math.Max(pGrid[adj2], (int)p2) + (pBlocked[adj2] ? 175 : 0));
                            if (c2 >= 10000) continue;
                            if (pBuildBits != null ? (((pBuildBits[adj2 >> 6] >> (adj2 & 63)) & 1UL) != 0UL) : buildings.IsSet(adj2)) continue;
                            if (!canBashFences && (pFenceBits != null ? (((pFenceBits[adj2 >> 6] >> (adj2 & 63)) & 1UL) != 0UL) : fences.IsSet(adj2))) continue;

                            stepCost += moveDiagonal;
                        }
                        else
                        {
                            stepCost += moveCardinal;
                        }

                        int newG = stepCost + curGCost;
                        PathFinderJob.CalcNode.Status nStatus = nNode->status;
                        if (nStatus != PathFinderJob.CalcNode.Status.None)
                        {
                            if (nNode->gCost <= newG)
                            {
                                continue;
                            }
                        }
                        else
                        {
                            if (dirtyCount < dirtyCap) dirty[dirtyCount++] = nIdx;
                            else overflow = true;

                            int dx = Math.Abs(destCell.x - nx);
                            int dz = Math.Abs(destCell.z - nz);
                            if (dx != 0 || dz != 0)
                            {
                                float octile = (float)(dx + dz) + -0.58579004f * (float)Math.Min(dx, dz);
                                nNode->hCost = octile * hMult;
                            }
                        }

                        float newF = (float)newG + nNode->hCost;
                        if (newF < 0f) newF = 0f;

                        nNode->gCost = newG;
                        nNode->fCost = newF;
                        nNode->parentIndex = element;
                        nNode->status = PathFinderJob.CalcNode.Status.Open;

                        if (useRawHeap)
                        {
                            if (qCount < qCap)
                            {
                                int cur = qCount++;
                                while (cur > 0)
                                {
                                    int parent = (cur - 1) >> 2;
                                    float pVal = qPrio[parent];
                                    if (!(newF < pVal))
                                    {
                                        break;
                                    }
                                    qElem[cur] = qElem[parent];
                                    qPrio[cur] = pVal;
                                    cur = parent;
                                }
                                qElem[cur] = nIdx;
                                qPrio[cur] = newF;
                            }
                            else
                            {
                                *rawQ.CountPtr = qCount;
                                job.frontier.Enqueue(nIdx, newF);
                                qElem = rawQ.ElementBuffer;
                                qPrio = rawQ.PriorityBuffer;
                                qCap = rawQ.Capacity;
                                qCount = *rawQ.CountPtr;
                            }
                        }
                        else
                        {
                            job.frontier.Enqueue(nIdx, newF);
                        }
                    }

                    visited++;
                    curNode->status = PathFinderJob.CalcNode.Status.Closed;
                }
            }
            finally
            {
                if (useRawHeap)
                {
                    *rawQ.CountPtr = 0;
                }
                if (!overflow)
                {
                    for (int i = 0; i < dirtyCount; i++)
                    {
                        pCalc[dirty[i]] = default;
                    }
                }
                else
                {
                    new Span<PathFinderJob.CalcNode>(pCalc, numCells).Clear();
                }
            }

            Interlocked.Increment(ref DiagFastPathJobsExecuted);
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void FinalizePathFast(ref PathFinderJob job, PathFinderJob.CalcNode* pCalc, int mapX, int finalIndex)
    {
        int cur = finalIndex;
        while (true)
        {
            int z = Math.DivRem(cur, mapX, out int x);
            job.path.Add(new IntVec3(x, 0, z));
            int parent = pCalc[cur].parentIndex;
            if (cur == parent)
            {
                break;
            }
            cur = parent;
        }
        job.result.Value = new PathFinderJob.ResultData { pathCost = pCalc[finalIndex].gCost };
    }
}

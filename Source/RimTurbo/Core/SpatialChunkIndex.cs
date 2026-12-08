using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimTurbo.Core;

/// <summary>
/// Per-map 16x16 spatial chunk indexing for:
/// 1) DynamicDrawManager.DrawDynamicThings (incremental static 16x16 chunks + alwaysVisit dynamic/oversized list,
///    O(1) List._version validation, O(1) swap-remove, zero per-frame heap allocations, 100% vanilla parity).
/// 2) GenClosest (ClosestThingReachable / ClosestThing_Global_Reachable / ClosestThing_Global):
///    lazy CSR 16x16 spatial chunk index per hot List&lt;Thing&gt; (O(1) List._version + move-epoch validation,
///    exact expanding Chebyshev ring search with early exit when priorityGetter == null,
///    bounded chunk-box culling when priorityGetter != null &amp;&amp; maxDistance &lt; map bounds).
/// Strictly bypassed whenever ModCompatibility.MultiFloorSingleMapActive == true or an external Harmony patch exists.
/// </summary>
public static class SpatialChunkIndex
{
    public const int ChunkShift = 4;
    public const int ChunkSize = 1 << ChunkShift; // 16
    public const int StaticDrawMargin = 4;        // Covers all <= 4x4 footprint & <= 6.0 drawSize across all 4 rotations
    public const int MinChunkSearchNoPrioCount = 512;      // Below 512, flat scan + Array.Sort beats 2-pass CSR on negative scans
    public const int MinChunkSearchBoundedPrioCount = 64;  // Bounded priorityGetter != null has no Array.Sort fast path
    private const int MaxCachedListsPerMap = 32;

    internal struct VisibleDrawEntry
    {
        public Thing Thing;
        public bool ShadowOnly;
    }

    private struct DrawSlot
    {
        public int ChunkIdx; // -1 = AlwaysVisit, >= 0 = StaticChunks[ChunkIdx]
        public int Index;
    }

    private sealed class DrawChunkGrid
    {
        public Map Map;
        public DynamicDrawManager Manager;
        public List<Thing> DrawThingsList;
        public int MapSizeX;
        public int MapSizeZ;
        public int ChunksX;
        public int ChunksZ;
        public int SyncedListVersion = -1;
        public int SyncedListCount = -1;
        public bool Synced;
        public int DuplicateCount;

        public Thing[][] ChunkItems;
        public int[] ChunkCounts;

        public Thing[] AlwaysItems = new Thing[256];
        public int AlwaysCount;

        public readonly Dictionary<Thing, DrawSlot> Slots = new(1024, ReferenceEqualityComparer.Instance);
    }

    private struct ChunkSearchEntry
    {
        public Thing Thing;
        public int PosX;
        public int PosZ;
        public int OrigIndex;
    }

    private struct DynamicSearchEntry
    {
        public Thing Thing;
        public int OrigIndex;
    }

    private struct TaggedDynamicEntry
    {
        public Thing Thing;
        public int OrigIndex;
        public long DistSq;
        public int Ring;
    }

    private sealed class ListChunkIndex
    {
        public object SourceCollection;
        public int SyncedVersion = -1;
        public int SyncedCount = -1;
        public int SyncedMoveEpoch = -1;
        public int SyncedItemEpoch = -1;
        public bool HasItems;
        public int LastUseClock;
        public int StaticCount;
        public int DynamicCount;
        public int MinNonEmptyCx;
        public int MaxNonEmptyCx;
        public int MinNonEmptyCz;
        public int MaxNonEmptyCz;

        public int[] ChunkStart;
        public int[] ChunkCursor;
        public ChunkSearchEntry[] Entries = Array.Empty<ChunkSearchEntry>();
        public DynamicSearchEntry[] DynamicItems = Array.Empty<DynamicSearchEntry>();
    }

    private sealed class MapSearchCache
    {
        public Map Map;
        public int MapSizeX;
        public int MapSizeZ;
        public int ChunksX;
        public int ChunksZ;
        public int NumChunks;
        public int StaticThingMoveEpoch = 1;
        public int UseClock;
        public readonly ListChunkIndex[] Slots = new ListChunkIndex[MaxCachedListsPerMap];
    }

    private static DrawChunkGrid[] _drawGrids = new DrawChunkGrid[32];
    private static MapSearchCache[] _searchCaches = new MapSearchCache[32];
    private static readonly object GridLock = new();

    private static readonly ConcurrentDictionary<Type, bool> TypeOverridesDrawPosOrSizeCache = new();
    private static readonly Func<Type, bool> ComputeTypeOverridesDrawPosOrSizeDelegate = ComputeTypeOverridesDrawPosOrSize;
    private static readonly ConcurrentDictionary<Type, bool> TypeNeedsPreDrawPhaseCache = new();
    private static readonly Func<Type, bool> ComputeTypeNeedsPreDrawPhaseDelegate = ComputeTypeNeedsPreDrawPhase;

    private static MethodInfo _miDrawDynamicThings;
    private static MethodInfo _miComputeCulledThings;
    private static MethodInfo _miPreDrawVisibleThings;
    private static MethodInfo _miDrawSilhouettes;
    private static MethodInfo _miThingDynamicDrawPhase;
    private static MethodInfo _miThingDynamicDrawPhaseAt;
    private static volatile bool _extDrawPatch;
    private static volatile bool _extDynamicDrawPhasePatch;

    internal static bool HasExternalDrawPatch => _extDrawPatch;

    // Diagnostics for verification & tests
    internal static long DiagChunkDrawFrames;
    internal static long DiagChunkDrawRebuilds;
    internal static long DiagChunkDrawStaticRelocates;
    internal static long DiagChunkSearchHits;
    internal static long DiagChunkSearchBuilds;
    internal static long DiagChunkSearchPrioHits;

    // ThreadStatic scratch buffers for expanding-ring GenClosest search (cleared in finally, guarded by caller _closestDepth == 0)
    [ThreadStatic]
    private static ulong[] _tRingKeys;
    [ThreadStatic]
    private static Thing[] _tRingThings;
    [ThreadStatic]
    private static TaggedDynamicEntry[] _tDynTagged;

    public static void Install(Harmony harmony)
    {
        _miDrawDynamicThings = AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings));
        _miComputeCulledThings = AccessTools.Method(typeof(DynamicDrawManager), "ComputeCulledThings");
        _miPreDrawVisibleThings = AccessTools.Method(typeof(DynamicDrawManager), "PreDrawVisibleThings");
        _miDrawSilhouettes = AccessTools.Method(typeof(DynamicDrawManager), "DrawSilhouettes");
        _miThingDynamicDrawPhase = AccessTools.Method(typeof(Thing), nameof(Thing.DynamicDrawPhase), new[] { typeof(DrawPhase) });
        _miThingDynamicDrawPhaseAt = AccessTools.Method(typeof(Thing), nameof(Thing.DynamicDrawPhaseAt), new[] { typeof(DrawPhase), typeof(Vector3), typeof(bool) });

        MethodInfo miReg = AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.RegisterDrawable), new[] { typeof(Thing) });
        if (miReg != null)
        {
            harmony.Patch(miReg, postfix: new HarmonyMethod(typeof(SpatialChunkIndex), nameof(OnRegisterDrawablePostfix)));
        }

        MethodInfo miDereg = AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DeRegisterDrawable), new[] { typeof(Thing) });
        if (miDereg != null)
        {
            harmony.Patch(miDereg, postfix: new HarmonyMethod(typeof(SpatialChunkIndex), nameof(OnDeRegisterDrawablePostfix)));
        }

        RefreshExternalPatchFlags();
    }

    public static void RefreshExternalPatchFlags()
    {
        _extDrawPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miDrawDynamicThings) ||
            ModCompatibility.HasExternalHarmonyPatch(_miComputeCulledThings) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPreDrawVisibleThings) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDrawSilhouettes);
        _extDynamicDrawPhasePatch =
            ModCompatibility.HasExternalHarmonyPatch(_miThingDynamicDrawPhase) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingDynamicDrawPhaseAt);
    }

    public static void ResetAll()
    {
        lock (GridLock)
        {
            Array.Clear(_drawGrids, 0, _drawGrids.Length);
            Array.Clear(_searchCaches, 0, _searchCaches.Length);
        }
    }

    public static void RemoveMap(Map map)
    {
        if (map == null) return;
        lock (GridLock)
        {
            for (int i = 0; i < _drawGrids.Length; i++)
            {
                if (_drawGrids[i]?.Map == map)
                {
                    _drawGrids[i] = null;
                }
            }
            for (int i = 0; i < _searchCaches.Length; i++)
            {
                if (_searchCaches[i]?.Map == map)
                {
                    _searchCaches[i] = null;
                }
            }
            int idx = map.Index;
            if ((uint)idx < (uint)_drawGrids.Length)
            {
                _drawGrids[idx] = null;
            }
            if ((uint)idx < (uint)_searchCaches.Length)
            {
                _searchCaches[idx] = null;
            }
        }
    }

    /// <summary>
    /// Fast O(1) invalidation when a Thing starts/finishes a Gravship map swap (PreSwapMap / PostSwapMap).
    /// Marks existing grids unsynced &amp; bumps move epoch without allocating.
    /// </summary>
    public static void InvalidateMapIfPresent(Map map)
    {
        if (map == null) return;
        int idx = map.Index;
        DrawChunkGrid[] dArr = _drawGrids;
        if ((uint)idx < (uint)dArr.Length)
        {
            DrawChunkGrid g = dArr[idx];
            if (g != null && g.Map == map)
            {
                g.Synced = false;
            }
        }
        MapSearchCache[] sArr = _searchCaches;
        if ((uint)idx < (uint)sArr.Length)
        {
            MapSearchCache sc = sArr[idx];
            if (sc != null && sc.Map == map)
            {
                sc.StaticThingMoveEpoch++;
                if (sc.StaticThingMoveEpoch <= 0) sc.StaticThingMoveEpoch = 1;
            }
        }
    }

    internal static bool HasCachedDrawGridForMap(Map map)
    {
        if (map == null) return false;
        lock (GridLock)
        {
            for (int i = 0; i < _drawGrids.Length; i++)
            {
                if (_drawGrids[i]?.Map == map) return true;
            }
            return false;
        }
    }

    internal static bool HasCachedSearchCacheForMap(Map map)
    {
        if (map == null) return false;
        lock (GridLock)
        {
            for (int i = 0; i < _searchCaches.Length; i++)
            {
                if (_searchCaches[i]?.Map == map) return true;
            }
            return false;
        }
    }

    internal static (int staticCount, int alwaysCount) GetDrawBucketCountsForTest(Map map)
    {
        if (map == null) return (0, 0);
        int idx = map.Index;
        DrawChunkGrid[] arr = _drawGrids;
        if ((uint)idx >= (uint)arr.Length) return (0, 0);
        DrawChunkGrid g = arr[idx];
        if (g == null || g.Map != map || !g.Synced) return (0, 0);
        int s = 0;
        int[] counts = g.ChunkCounts;
        for (int i = 0; i < counts.Length; i++) s += counts[i];
        return (s, g.AlwaysCount);
    }

    // =========================================================================
    // SUBSYSTEM A: DynamicDrawManager 16x16 Spatial Chunk Grid
    // =========================================================================

    private static bool ComputeTypeOverridesDrawPosOrSize(Type type)
    {
        try
        {
            PropertyInfo pPos = type.GetProperty(nameof(Thing.DrawPos), BindingFlags.Instance | BindingFlags.Public);
            if (pPos?.GetMethod != null && pPos.GetMethod.DeclaringType != typeof(Thing))
            {
                return true;
            }
            PropertyInfo pSize = type.GetProperty(nameof(Thing.DrawSize), BindingFlags.Instance | BindingFlags.Public);
            if (pSize?.GetMethod != null && pSize.GetMethod.DeclaringType != typeof(Thing))
            {
                return true;
            }
            return false;
        }
        catch
        {
            return true; // Fail closed into alwaysVisit
        }
    }

    private static bool ComputeTypeNeedsPreDrawPhase(Type type)
    {
        try
        {
            if (ComputeTypeOverridesDrawPosOrSize(type))
            {
                return true;
            }
            MethodInfo m = type.GetMethod(
                nameof(Thing.DynamicDrawPhaseAt),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(DrawPhase), typeof(Vector3), typeof(bool) },
                null);
            return m == null || m.DeclaringType != typeof(Thing);
        }
        catch
        {
            return true; // Fail closed
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NeedsPreDrawPhase(Thing t)
    {
        if (_extDynamicDrawPhasePatch) return true;
        if (t is Pawn) return true;
        Type type = t.GetType();
        if (ReferenceEquals(type, typeof(ThingWithComps)) ||
            ReferenceEquals(type, typeof(Building)) ||
            ReferenceEquals(type, typeof(Filth)) ||
            ReferenceEquals(type, typeof(Plant)))
        {
            return false;
        }
        return TypeNeedsPreDrawPhaseCache.GetOrAdd(type, ComputeTypeNeedsPreDrawPhaseDelegate);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStaticDrawChunkEligible(Thing t, Map map, int mapSizeX, int mapSizeZ)
    {
        if (t == null || !t.Spawned || t.Map != map) return false;
        ThingDef def = t.def;
        if (def == null || def.drawOffscreen) return false;

        ThingCategory cat = def.category;
        if (cat != ThingCategory.Building &&
            cat != ThingCategory.Item &&
            cat != ThingCategory.Plant &&
            cat != ThingCategory.Filth)
        {
            return false;
        }

        if (def.skyfaller != null || def.projectile != null || def.mote != null)
        {
            return false;
        }

        if (t is Pawn ||
            t is Projectile ||
            t is Skyfaller ||
            t is Mote ||
            t is PawnFlyer ||
            t is Gas ||
            t is IActiveTransporter ||
            t is AttachableThing)
        {
            return false;
        }

        if (def.size.x > 4 || def.size.z > 4) return false;

        GraphicData gd = def.graphicData;
        if (gd != null)
        {
            Vector2 ds = gd.drawSize;
            if (!(ds.x >= 0f && ds.x <= 6f && ds.y >= 0f && ds.y <= 6f))
            {
                return false;
            }
        }

        if (TypeOverridesDrawPosOrSizeCache.GetOrAdd(t.GetType(), ComputeTypeOverridesDrawPosOrSizeDelegate))
        {
            return false;
        }

        IntVec3 pos = t.Position;
        return (uint)pos.x < (uint)mapSizeX && (uint)pos.z < (uint)mapSizeZ;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DrawChunkGrid TryGetDrawGridFast(Map map, DynamicDrawManager mgr)
    {
        if (map == null) return null;
        int idx = map.Index;
        DrawChunkGrid[] arr = _drawGrids;
        if ((uint)idx < (uint)arr.Length)
        {
            DrawChunkGrid g = arr[idx];
            if (g != null && g.Map == map && g.Manager == mgr)
            {
                return g;
            }
        }
        return null;
    }

    private static DrawChunkGrid GetOrCreateDrawGrid(Map map, DynamicDrawManager mgr, List<Thing> drawThings)
    {
        int idx = map.Index;
        if (idx < 0) return null;

        DrawChunkGrid[] arr = _drawGrids;
        if ((uint)idx < (uint)arr.Length)
        {
            DrawChunkGrid existing = arr[idx];
            if (existing != null &&
                existing.Map == map &&
                existing.Manager == mgr &&
                existing.MapSizeX == map.Size.x &&
                existing.MapSizeZ == map.Size.z)
            {
                return existing;
            }
        }

        lock (GridLock)
        {
            if (idx >= _drawGrids.Length)
            {
                Array.Resize(ref _drawGrids, Math.Max(idx + 16, _drawGrids.Length * 2));
            }
            DrawChunkGrid existing = _drawGrids[idx];
            int sx = map.Size.x;
            int sz = map.Size.z;
            if (existing != null &&
                existing.Map == map &&
                existing.Manager == mgr &&
                existing.MapSizeX == sx &&
                existing.MapSizeZ == sz)
            {
                return existing;
            }

            int cx = (sx + ChunkSize - 1) >> ChunkShift;
            int cz = (sz + ChunkSize - 1) >> ChunkShift;
            int totalChunks = cx * cz;
            var created = new DrawChunkGrid
            {
                Map = map,
                Manager = mgr,
                DrawThingsList = drawThings,
                MapSizeX = sx,
                MapSizeZ = sz,
                ChunksX = cx,
                ChunksZ = cz,
                ChunkItems = new Thing[totalChunks][],
                ChunkCounts = new int[totalChunks]
            };
            _drawGrids[idx] = created;
            return created;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddToAlwaysVisit(DrawChunkGrid grid, Thing t, bool recordSlot)
    {
        int idx = grid.AlwaysCount;
        Thing[] arr = grid.AlwaysItems;
        if (idx >= arr.Length)
        {
            arr = new Thing[Math.Max(arr.Length * 2, 256)];
            Array.Copy(grid.AlwaysItems, arr, idx);
            grid.AlwaysItems = arr;
        }
        arr[idx] = t;
        grid.AlwaysCount = idx + 1;
        if (recordSlot)
        {
            grid.Slots[t] = new DrawSlot { ChunkIdx = -1, Index = idx };
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddToStaticChunk(DrawChunkGrid grid, Thing t, int chunkIdx)
    {
        int count = grid.ChunkCounts[chunkIdx];
        Thing[] bucket = grid.ChunkItems[chunkIdx];
        if (bucket == null)
        {
            bucket = new Thing[8];
            grid.ChunkItems[chunkIdx] = bucket;
        }
        else if (count >= bucket.Length)
        {
            Thing[] next = new Thing[bucket.Length * 2];
            Array.Copy(bucket, next, count);
            bucket = grid.ChunkItems[chunkIdx] = next;
        }
        bucket[count] = t;
        grid.ChunkCounts[chunkIdx] = count + 1;
        grid.Slots[t] = new DrawSlot { ChunkIdx = chunkIdx, Index = count };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InsertIntoDrawGrid(DrawChunkGrid grid, Thing t)
    {
        if (t == null) return;
        if (grid.Slots.ContainsKey(t))
        {
            // Rare duplicate registration in drawThings: track in AlwaysVisit and flag DuplicateCount so DeRegister cleanly resyncs.
            grid.DuplicateCount++;
            AddToAlwaysVisit(grid, t, recordSlot: false);
            return;
        }

        if (IsStaticDrawChunkEligible(t, grid.Map, grid.MapSizeX, grid.MapSizeZ))
        {
            IntVec3 pos = t.Position;
            int chunkIdx = ((pos.z >> ChunkShift) * grid.ChunksX) + (pos.x >> ChunkShift);
            AddToStaticChunk(grid, t, chunkIdx);
        }
        else
        {
            AddToAlwaysVisit(grid, t, recordSlot: true);
        }
    }

    private static bool RemoveFromDrawGrid(DrawChunkGrid grid, Thing t)
    {
        if (t == null) return true;
        if (grid.DuplicateCount > 0)
        {
            grid.Synced = false;
            return false;
        }
        if (!grid.Slots.Remove(t, out DrawSlot slot))
        {
            return false;
        }

        if (slot.ChunkIdx < 0)
        {
            int lastIdx = grid.AlwaysCount - 1;
            Thing[] arr = grid.AlwaysItems;
            if (slot.Index != lastIdx)
            {
                Thing moved = arr[lastIdx];
                arr[slot.Index] = moved;
                grid.Slots[moved] = new DrawSlot { ChunkIdx = -1, Index = slot.Index };
            }
            arr[lastIdx] = null;
            grid.AlwaysCount = lastIdx;
        }
        else
        {
            int cIdx = slot.ChunkIdx;
            int lastIdx = grid.ChunkCounts[cIdx] - 1;
            Thing[] bucket = grid.ChunkItems[cIdx];
            if (slot.Index != lastIdx)
            {
                Thing moved = bucket[lastIdx];
                bucket[slot.Index] = moved;
                grid.Slots[moved] = new DrawSlot { ChunkIdx = cIdx, Index = slot.Index };
            }
            bucket[lastIdx] = null;
            grid.ChunkCounts[cIdx] = lastIdx;
        }
        return true;
    }

    private static void RebuildDrawGrid(DrawChunkGrid grid, List<Thing> drawThings)
    {
        grid.Slots.Clear();
        grid.DuplicateCount = 0;

        if (grid.AlwaysCount > 0)
        {
            Array.Clear(grid.AlwaysItems, 0, grid.AlwaysCount);
            grid.AlwaysCount = 0;
        }

        Thing[][] chunks = grid.ChunkItems;
        int[] counts = grid.ChunkCounts;
        for (int c = 0; c < counts.Length; c++)
        {
            int cnt = counts[c];
            if (cnt > 0)
            {
                Array.Clear(chunks[c], 0, cnt);
                counts[c] = 0;
            }
        }

        ReadOnlySpan<Thing> span = CollectionsMarshal.AsSpan(drawThings);
        for (int i = 0; i < span.Length; i++)
        {
            Thing t = span[i];
            if (t != null)
            {
                InsertIntoDrawGrid(grid, t);
            }
        }

        grid.DrawThingsList = drawThings;
        grid.SyncedListVersion = FieldAccess.ThingListVersion(drawThings);
        grid.SyncedListCount = drawThings.Count;
        grid.Synced = true;
        DiagChunkDrawRebuilds++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureDrawGridSynced(DrawChunkGrid grid, List<Thing> drawThings)
    {
        int curVer = FieldAccess.ThingListVersion(drawThings);
        int curCount = drawThings.Count;
        if (!grid.Synced ||
            grid.SyncedListVersion != curVer ||
            grid.SyncedListCount != curCount ||
            !ReferenceEquals(grid.DrawThingsList, drawThings))
        {
            RebuildDrawGrid(grid, drawThings);
        }
    }

    public static void OnRegisterDrawablePostfix(DynamicDrawManager __instance, Thing t)
    {
        if (__instance == null || t == null) return;
        Map map = FieldAccess.DynDrawMap(__instance);
        DrawChunkGrid grid = TryGetDrawGridFast(map, __instance);
        if (grid == null || !grid.Synced) return;

        List<Thing> drawThings = FieldAccess.DynDrawThings(__instance);
        if (drawThings == null)
        {
            grid.Synced = false;
            return;
        }

        int newCount = drawThings.Count;
        if (newCount == grid.SyncedListCount)
        {
            // DrawerType.None or skipped by external prefix: unchanged
            grid.SyncedListVersion = FieldAccess.ThingListVersion(drawThings);
            return;
        }

        if (newCount == grid.SyncedListCount + 1 && ReferenceEquals(drawThings[newCount - 1], t))
        {
            InsertIntoDrawGrid(grid, t);
            grid.SyncedListCount = newCount;
            grid.SyncedListVersion = FieldAccess.ThingListVersion(drawThings);
        }
        else
        {
            grid.Synced = false;
        }
    }

    public static void OnDeRegisterDrawablePostfix(DynamicDrawManager __instance, Thing t)
    {
        if (__instance == null || t == null) return;
        Map map = FieldAccess.DynDrawMap(__instance);
        DrawChunkGrid grid = TryGetDrawGridFast(map, __instance);
        if (grid == null || !grid.Synced) return;

        List<Thing> drawThings = FieldAccess.DynDrawThings(__instance);
        if (drawThings == null)
        {
            grid.Synced = false;
            return;
        }

        int newCount = drawThings.Count;
        if (newCount == grid.SyncedListCount)
        {
            grid.SyncedListVersion = FieldAccess.ThingListVersion(drawThings);
            return;
        }

        if (newCount == grid.SyncedListCount - 1 && RemoveFromDrawGrid(grid, t))
        {
            grid.SyncedListCount = newCount;
            grid.SyncedListVersion = FieldAccess.ThingListVersion(drawThings);
        }
        else
        {
            grid.Synced = false;
        }
    }

    /// <summary>
    /// Called from MapSpatialCache.OnNonPawnCellChanged ONLY when !isDeregister &amp;&amp; c == t.Position.
    /// Zero overhead on moving Pawns (MapSpatialCache returns early before calling OnNonPawnCellChanged).
    /// Handles rare static Thing.Position mutations while spawned without needing a hot Thing.set_Position patch.
    /// </summary>
    public static void OnStaticThingRegisteredAtPosition(Map map, Thing t, bool detectedInPlaceMove)
    {
        if (map == null || t == null) return;

        int mapIdx = map.Index;
        if (detectedInPlaceMove)
        {
            MapSearchCache[] sArr = _searchCaches;
            if ((uint)mapIdx < (uint)sArr.Length)
            {
                MapSearchCache sc = sArr[mapIdx];
                if (sc != null && sc.Map == map)
                {
                    sc.StaticThingMoveEpoch++;
                    if (sc.StaticThingMoveEpoch <= 0) sc.StaticThingMoveEpoch = 1;
                }
            }
        }

        if (t.def.drawerType == DrawerType.MapMeshOnly || t.def.drawerType == DrawerType.None)
        {
            return;
        }

        DrawChunkGrid[] dArr = _drawGrids;
        if ((uint)mapIdx >= (uint)dArr.Length) return;
        DrawChunkGrid grid = dArr[mapIdx];
        if (grid == null || grid.Map != map || !grid.Synced) return;

        if (!grid.Slots.TryGetValue(t, out DrawSlot slot))
        {
            return;
        }

        // Thing is already registered in DynamicDrawManager (NOT a fresh SpawnSetup) -> guaranteed in-place move!
        // Bump search move epoch even for within-chunk moves so cached CSR PosX/PosZ stay 100% exact.
        if (!detectedInPlaceMove)
        {
            MapSearchCache[] sArr = _searchCaches;
            if ((uint)mapIdx < (uint)sArr.Length)
            {
                MapSearchCache sc = sArr[mapIdx];
                if (sc != null && sc.Map == map)
                {
                    sc.StaticThingMoveEpoch++;
                    if (sc.StaticThingMoveEpoch <= 0) sc.StaticThingMoveEpoch = 1;
                }
            }
        }

        if (slot.ChunkIdx < 0)
        {
            return;
        }

        IntVec3 pos = t.Position;
        if ((uint)pos.x >= (uint)grid.MapSizeX || (uint)pos.z >= (uint)grid.MapSizeZ)
        {
            // Moved out of bounds: demote to AlwaysVisit cleanly
            if (RemoveFromDrawGrid(grid, t))
            {
                AddToAlwaysVisit(grid, t, recordSlot: true);
            }
            return;
        }

        int newChunkIdx = ((pos.z >> ChunkShift) * grid.ChunksX) + (pos.x >> ChunkShift);
        if (newChunkIdx == slot.ChunkIdx) return;

        // O(1) relocate from old static chunk to new static chunk
        int oldChunkIdx = slot.ChunkIdx;
        int lastIdx = grid.ChunkCounts[oldChunkIdx] - 1;
        Thing[] oldBucket = grid.ChunkItems[oldChunkIdx];
        if (slot.Index != lastIdx)
        {
            Thing swapped = oldBucket[lastIdx];
            oldBucket[slot.Index] = swapped;
            grid.Slots[swapped] = new DrawSlot { ChunkIdx = oldChunkIdx, Index = slot.Index };
        }
        oldBucket[lastIdx] = null;
        grid.ChunkCounts[oldChunkIdx] = lastIdx;

        AddToStaticChunk(grid, t, newChunkIdx);
        DiagChunkDrawStaticRelocates++;
    }

    internal static void CollectVisibleDrawables(
        DynamicDrawManager mgr,
        Map map,
        List<Thing> drawThings,
        CellRect viewRect,
        CellRect shadowViewRect,
        bool checkShadows,
        ref VisibleDrawEntry[] entries,
        ref Thing[] preDraws,
        out int entryCount,
        out int preDrawCount)
    {
        entryCount = 0;
        preDrawCount = 0;

        int total = drawThings.Count;
        if (total == 0) return;

        DrawChunkGrid grid = GetOrCreateDrawGrid(map, mgr, drawThings);
        if (grid == null) return;
        EnsureDrawGridSynced(grid, drawThings);

        if (entries.Length < total)
        {
            entries = new VisibleDrawEntry[Math.Max(total * 2, 2048)];
        }
        if (preDraws.Length < total)
        {
            preDraws = new Thing[Math.Max(total * 2, 512)];
        }

        CellIndices indices = map.cellIndices;
        int mapSizeX = grid.MapSizeX;
        NativeBitArray fogGrid = FieldAccess.FogGridBits(map.fogGrid);
        bool hasFog = fogGrid.IsCreated;
        NativeArray<float> depthGrid = FieldAccess.SnowGridDepths(map.snowGrid);
        bool hasDepthGrid = depthGrid.IsCreated;

        int vMinX = viewRect.minX;
        int vMaxX = viewRect.maxX;
        int vMinZ = viewRect.minZ;
        int vMaxZ = viewRect.maxZ;
        bool viewEmpty = viewRect.IsEmpty;

        int eCount = 0;
        int pCount = 0;

        // 1. AlwaysVisit bucket (Pawns, Projectiles, Skyfallers, Motes, PawnFlyers, drawOffscreen, oversized, custom DrawPos/DrawSize)
        int alwaysCount = grid.AlwaysCount;
        Thing[] alwaysItems = grid.AlwaysItems;
        for (int i = 0; i < alwaysCount; i++)
        {
            Thing thing = alwaysItems[i];
            if (thing == null) continue;

            bool isPawn = thing is Pawn;
            IntVec3 cell = isPawn ? thing.DrawPos.ToIntVec3() : thing.Position;
            int cellIdx = indices.CellToIndex(cell);
            if (!indices.Contains(cellIdx)) continue;

            ThingDef def = thing.def;
            if (hasFog && !def.seeThroughFog && fogGrid.IsSet(cellIdx)) continue;
            if (def.hideAtSnowOrSandDepth < 1f && hasDepthGrid && depthGrid[cellIdx] > def.hideAtSnowOrSandDepth) continue;

            bool shouldDraw = def.drawOffscreen || (!viewEmpty && viewRect.Overlaps(thing.OccupiedDrawRect()));
            if (shouldDraw)
            {
                entries[eCount++] = new VisibleDrawEntry { Thing = thing, ShadowOnly = false };
                if (isPawn || NeedsPreDrawPhase(thing))
                {
                    preDraws[pCount++] = thing;
                }
            }
            else if (isPawn && checkShadows && def.HasSunShadows && shadowViewRect.Contains(cell))
            {
                entries[eCount++] = new VisibleDrawEntry { Thing = thing, ShadowOnly = true };
            }
        }

        // 2. Visible 16x16 static chunks (expanded by StaticDrawMargin = 4 cells to cover every <= 4x4 / <= 6.0 drawSize thing on viewport edge)
        if (!viewEmpty)
        {
            int chunksX = grid.ChunksX;
            int chunksZ = grid.ChunksZ;
            int minCx = (vMinX - StaticDrawMargin) >> ChunkShift;
            if (minCx < 0) minCx = 0;
            int maxCx = (vMaxX + StaticDrawMargin) >> ChunkShift;
            if (maxCx >= chunksX) maxCx = chunksX - 1;
            int minCz = (vMinZ - StaticDrawMargin) >> ChunkShift;
            if (minCz < 0) minCz = 0;
            int maxCz = (vMaxZ + StaticDrawMargin) >> ChunkShift;
            if (maxCz >= chunksZ) maxCz = chunksZ - 1;

            Thing[][] chunkItems = grid.ChunkItems;
            int[] chunkCounts = grid.ChunkCounts;

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                int chunkMinZ = cz << ChunkShift;
                bool zStrictlyInside = chunkMinZ >= vMinZ && (chunkMinZ + ChunkSize - 1) <= vMaxZ;
                int rowBase = cz * chunksX;

                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    int cIdx = rowBase + cx;
                    int cnt = chunkCounts[cIdx];
                    if (cnt == 0) continue;

                    int chunkMinX = cx << ChunkShift;
                    bool strictlyInside = zStrictlyInside && chunkMinX >= vMinX && (chunkMinX + ChunkSize - 1) <= vMaxX;
                    Thing[] bucket = chunkItems[cIdx];

                    for (int i = 0; i < cnt; i++)
                    {
                        Thing thing = bucket[i];
                        IntVec3 pos = thing.Position;
                        int cellIdx = pos.z * mapSizeX + pos.x;
                        if (!indices.Contains(cellIdx)) continue;

                        ThingDef def = thing.def;
                        if (hasFog && !def.seeThroughFog && fogGrid.IsSet(cellIdx)) continue;
                        if (def.hideAtSnowOrSandDepth < 1f && hasDepthGrid && depthGrid[cellIdx] > def.hideAtSnowOrSandDepth) continue;

                        bool shouldDraw;
                        GraphicData gd = def.graphicData;
                        if (gd == null || (gd.drawSize.x > 0f && gd.drawSize.x <= 1f && gd.drawSize.y > 0f && gd.drawSize.y <= 1f))
                        {
                            shouldDraw = strictlyInside || (pos.x >= vMinX && pos.x <= vMaxX && pos.z >= vMinZ && pos.z <= vMaxZ);
                        }
                        else
                        {
                            shouldDraw = viewRect.Overlaps(thing.OccupiedDrawRect());
                        }

                        if (shouldDraw)
                        {
                            entries[eCount++] = new VisibleDrawEntry { Thing = thing, ShadowOnly = false };
                            if (NeedsPreDrawPhase(thing))
                            {
                                preDraws[pCount++] = thing;
                            }
                        }
                    }
                }
            }
        }

        entryCount = eCount;
        preDrawCount = pCount;
        DiagChunkDrawFrames++;
    }

    /// <summary>
    /// Test &amp; micro-benchmark helper: runs exact 16x16 chunk visibility culling for an explicit CellRect
    /// (without touching Unity draw calls) and writes visible Things to results.
    /// </summary>
    internal static int CollectVisibleThingsForTest(DynamicDrawManager mgr, CellRect viewRect, List<Thing> results)
    {
        results.Clear();
        if (mgr == null) return 0;
        Map map = FieldAccess.DynDrawMap(mgr);
        if (map == null || map.Disposed) return 0;
        List<Thing> drawThings = FieldAccess.DynDrawThings(mgr);
        if (drawThings == null || drawThings.Count == 0) return 0;

        VisibleDrawEntry[] tmpEntries = new VisibleDrawEntry[Math.Max(drawThings.Count, 64)];
        Thing[] tmpPre = new Thing[Math.Max(drawThings.Count, 64)];
        CollectVisibleDrawables(mgr, map, drawThings, viewRect, default, checkShadows: false, ref tmpEntries, ref tmpPre, out int eCount, out _);
        for (int i = 0; i < eCount; i++)
        {
            if (!tmpEntries[i].ShadowOnly && tmpEntries[i].Thing != null)
            {
                results.Add(tmpEntries[i].Thing);
            }
        }
        return results.Count;
    }

    /// <summary>
    /// Zero-alloc test micro-benchmark helper reusing caller buffers.
    /// </summary>
    internal static int CollectVisibleBenchmark(
        DynamicDrawManager mgr,
        CellRect viewRect,
        ref VisibleDrawEntry[] entries,
        ref Thing[] preDraws)
    {
        Map map = FieldAccess.DynDrawMap(mgr);
        List<Thing> drawThings = FieldAccess.DynDrawThings(mgr);
        CollectVisibleDrawables(mgr, map, drawThings, viewRect, default, checkShadows: false, ref entries, ref preDraws, out int eCount, out _);
        return eCount;
    }

    // =========================================================================
    // SUBSYSTEM B: Lazy CSR 16x16 Spatial Chunk Search for GenClosest
    // =========================================================================

    private static MapSearchCache GetOrCreateSearchCache(Map map)
    {
        int idx = map.Index;
        if (idx < 0) return null;

        MapSearchCache[] arr = _searchCaches;
        if ((uint)idx < (uint)arr.Length)
        {
            MapSearchCache existing = arr[idx];
            if (existing != null &&
                existing.Map == map &&
                existing.MapSizeX == map.Size.x &&
                existing.MapSizeZ == map.Size.z)
            {
                return existing;
            }
        }

        lock (GridLock)
        {
            if (idx >= _searchCaches.Length)
            {
                Array.Resize(ref _searchCaches, Math.Max(idx + 16, _searchCaches.Length * 2));
            }
            MapSearchCache existing = _searchCaches[idx];
            int sx = map.Size.x;
            int sz = map.Size.z;
            if (existing != null &&
                existing.Map == map &&
                existing.MapSizeX == sx &&
                existing.MapSizeZ == sz)
            {
                return existing;
            }

            int cx = (sx + ChunkSize - 1) >> ChunkShift;
            int cz = (sz + ChunkSize - 1) >> ChunkShift;
            var created = new MapSearchCache
            {
                Map = map,
                MapSizeX = sx,
                MapSizeZ = sz,
                ChunksX = cx,
                ChunksZ = cz,
                NumChunks = cx * cz
            };
            _searchCaches[idx] = created;
            return created;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStaticSearchEligible(Thing t, Map map, int mapSizeX, int mapSizeZ)
    {
        if (t == null || !t.Spawned || t.Map != map) return false;
        ThingCategory cat = t.def.category;
        if (cat != ThingCategory.Building &&
            cat != ThingCategory.Item &&
            cat != ThingCategory.Plant &&
            cat != ThingCategory.Filth)
        {
            return false;
        }
        if (t is Pawn || t is Projectile || t is Mote || t is Skyfaller || t is PawnFlyer || t is Gas || t is AttachableThing)
        {
            return false;
        }
        IntVec3 pos = t.Position;
        return (uint)pos.x < (uint)mapSizeX && (uint)pos.z < (uint)mapSizeZ;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSupportedCollection(object collection, bool hasPriorityGetter, out int count)
    {
        int minCount = hasPriorityGetter ? MinChunkSearchBoundedPrioCount : MinChunkSearchNoPrioCount;
        if (collection is List<Thing> lt)
        {
            count = lt.Count;
            return count >= minCount;
        }
        if (collection is HashSet<Thing> hs)
        {
            count = hs.Count;
            return count >= minCount;
        }
        if (collection is List<Building> lb)
        {
            count = lb.Count;
            return count >= minCount;
        }
        count = 0;
        return false;
    }

    internal static Map TryInferMapFromCollection(object collection)
    {
        if (collection is List<Thing> lt)
        {
            int lim = lt.Count < 8 ? lt.Count : 8;
            for (int i = 0; i < lim; i++)
            {
                Thing t = lt[i];
                if (t != null && t.Spawned && t.Map != null) return t.Map;
            }
            return null;
        }
        if (collection is HashSet<Thing> hs)
        {
            int seen = 0;
            foreach (Thing t in hs)
            {
                if (t != null && t.Spawned && t.Map != null) return t.Map;
                if (++seen >= 8) break;
            }
            return null;
        }
        if (collection is List<Building> lb)
        {
            int lim = lb.Count < 8 ? lb.Count : 8;
            for (int i = 0; i < lim; i++)
            {
                Building b = lb[i];
                if (b != null && b.Spawned && b.Map != null) return b.Map;
            }
            return null;
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetCollectionVersionAndCount(object collection, out int version, out int count)
    {
        if (collection is List<Thing> lt)
        {
            version = FieldAccess.ThingListVersion(lt);
            count = lt.Count;
            return true;
        }
        if (collection is HashSet<Thing> hs)
        {
            version = FieldAccess.ThingHashSetVersion(hs);
            count = hs.Count;
            return true;
        }
        if (collection is List<Building> lb)
        {
            version = FieldAccess.BuildingListVersion(lb);
            count = lb.Count;
            return true;
        }
        version = 0;
        count = 0;
        return false;
    }

    private static ListChunkIndex GetOrBuildCollectionIndex(
        MapSearchCache cache,
        object collection,
        int curVer,
        int curCount,
        bool trackItemDespawns,
        int curItemEpoch)
    {
        int clock = ++cache.UseClock;
        ListChunkIndex[] slots = cache.Slots;
        ListChunkIndex found = null;
        int emptySlot = -1;
        int lruSlot = 0;
        int lruClock = int.MaxValue;

        for (int i = 0; i < MaxCachedListsPerMap; i++)
        {
            ListChunkIndex s = slots[i];
            if (s == null)
            {
                if (emptySlot < 0) emptySlot = i;
                continue;
            }
            if (ReferenceEquals(s.SourceCollection, collection))
            {
                found = s;
                break;
            }
            if (s.LastUseClock < lruClock)
            {
                lruClock = s.LastUseClock;
                lruSlot = i;
            }
        }

        if (found == null)
        {
            int targetIdx = emptySlot >= 0 ? emptySlot : lruSlot;
            found = slots[targetIdx];
            if (found == null)
            {
                found = new ListChunkIndex
                {
                    ChunkStart = new int[cache.NumChunks + 1],
                    ChunkCursor = new int[cache.NumChunks]
                };
                slots[targetIdx] = found;
            }
            found.SourceCollection = collection;
            found.SyncedVersion = -1;
            found.SyncedCount = -1;
        }

        found.LastUseClock = clock;

        int curMoveEpoch = cache.StaticThingMoveEpoch;

        bool valid = found.SyncedVersion == curVer &&
                     found.SyncedCount == curCount &&
                     found.SyncedMoveEpoch == curMoveEpoch &&
                     (!trackItemDespawns || !found.HasItems || found.SyncedItemEpoch == curItemEpoch);
        if (valid)
        {
            return found;
        }

        RebuildCollectionChunkIndex(cache, found, collection, curVer, curCount, curMoveEpoch, curItemEpoch);
        return found;
    }

    private static void RebuildCollectionChunkIndex(
        MapSearchCache cache,
        ListChunkIndex idx,
        object collection,
        int curVer,
        int curCount,
        int curMoveEpoch,
        int curItemEpoch)
    {
        int numChunks = cache.NumChunks;
        int chunksX = cache.ChunksX;
        int mapSizeX = cache.MapSizeX;
        int mapSizeZ = cache.MapSizeZ;
        Map map = cache.Map;

        int[] chunkStart = idx.ChunkStart;
        int[] chunkCursor = idx.ChunkCursor;
        Array.Clear(chunkCursor, 0, numChunks);

        int staticCount = 0;
        int dynCount = 0;
        bool hasItems = false;

        int minNonEmptyCx = int.MaxValue;
        int maxNonEmptyCx = -1;
        int minNonEmptyCz = int.MaxValue;
        int maxNonEmptyCz = -1;
        DynamicSearchEntry[] dynArr = idx.DynamicItems;

        // Pass 1: count per chunk, track non-empty chunk bounding box & collect dynamic/unspawned items
        if (collection is List<Thing> lt1)
        {
            ReadOnlySpan<Thing> span = CollectionsMarshal.AsSpan(lt1);
            for (int i = 0; i < span.Length; i++)
            {
                CountPass1Item(span[i], i, map, mapSizeX, mapSizeZ, chunksX, chunkCursor,
                    ref hasItems, ref staticCount, ref dynCount, ref dynArr,
                    ref minNonEmptyCx, ref maxNonEmptyCx, ref minNonEmptyCz, ref maxNonEmptyCz);
            }
        }
        else if (collection is HashSet<Thing> hs1)
        {
            int ord = 0;
            foreach (Thing t in hs1)
            {
                CountPass1Item(t, ord++, map, mapSizeX, mapSizeZ, chunksX, chunkCursor,
                    ref hasItems, ref staticCount, ref dynCount, ref dynArr,
                    ref minNonEmptyCx, ref maxNonEmptyCx, ref minNonEmptyCz, ref maxNonEmptyCz);
            }
        }
        else if (collection is List<Building> lb1)
        {
            ReadOnlySpan<Building> span = CollectionsMarshal.AsSpan(lb1);
            for (int i = 0; i < span.Length; i++)
            {
                CountPass1Item(span[i], i, map, mapSizeX, mapSizeZ, chunksX, chunkCursor,
                    ref hasItems, ref staticCount, ref dynCount, ref dynArr,
                    ref minNonEmptyCx, ref maxNonEmptyCx, ref minNonEmptyCz, ref maxNonEmptyCz);
            }
        }

        idx.DynamicItems = dynArr;
        idx.MinNonEmptyCx = minNonEmptyCx;
        idx.MaxNonEmptyCx = maxNonEmptyCx;
        idx.MinNonEmptyCz = minNonEmptyCz;
        idx.MaxNonEmptyCz = maxNonEmptyCz;

        // Clear stale trailing references in dynArr
        if (idx.DynamicCount > dynCount)
        {
            Array.Clear(dynArr, dynCount, idx.DynamicCount - dynCount);
        }
        idx.DynamicCount = dynCount;

        // Prefix sum into ChunkStart & reset ChunkCursor to write positions
        int running = 0;
        for (int c = 0; c < numChunks; c++)
        {
            chunkStart[c] = running;
            int cnt = chunkCursor[c];
            chunkCursor[c] = running;
            running += cnt;
        }
        chunkStart[numChunks] = running;

        // Ensure Entries capacity
        ChunkSearchEntry[] entries = idx.Entries;
        if (entries.Length < staticCount)
        {
            entries = idx.Entries = new ChunkSearchEntry[Math.Max(staticCount * 2, 256)];
        }

        // Pass 2: scatter static items into contiguous CSR chunk spans
        if (staticCount > 0)
        {
            if (collection is List<Thing> lt2)
            {
                ReadOnlySpan<Thing> span = CollectionsMarshal.AsSpan(lt2);
                for (int i = 0; i < span.Length; i++)
                {
                    Thing t = span[i];
                    if (t == null || !IsStaticSearchEligible(t, map, mapSizeX, mapSizeZ)) continue;
                    IntVec3 pos = t.Position;
                    int cIdx = ((pos.z >> ChunkShift) * chunksX) + (pos.x >> ChunkShift);
                    entries[chunkCursor[cIdx]++] = new ChunkSearchEntry { Thing = t, PosX = pos.x, PosZ = pos.z, OrigIndex = i };
                }
            }
            else if (collection is HashSet<Thing> hs2)
            {
                int ord = 0;
                foreach (Thing t in hs2)
                {
                    int curOrd = ord++;
                    if (t == null || !IsStaticSearchEligible(t, map, mapSizeX, mapSizeZ)) continue;
                    IntVec3 pos = t.Position;
                    int cIdx = ((pos.z >> ChunkShift) * chunksX) + (pos.x >> ChunkShift);
                    entries[chunkCursor[cIdx]++] = new ChunkSearchEntry { Thing = t, PosX = pos.x, PosZ = pos.z, OrigIndex = curOrd };
                }
            }
            else if (collection is List<Building> lb2)
            {
                ReadOnlySpan<Building> span = CollectionsMarshal.AsSpan(lb2);
                for (int i = 0; i < span.Length; i++)
                {
                    Thing t = span[i];
                    if (t == null || !IsStaticSearchEligible(t, map, mapSizeX, mapSizeZ)) continue;
                    IntVec3 pos = t.Position;
                    int cIdx = ((pos.z >> ChunkShift) * chunksX) + (pos.x >> ChunkShift);
                    entries[chunkCursor[cIdx]++] = new ChunkSearchEntry { Thing = t, PosX = pos.x, PosZ = pos.z, OrigIndex = i };
                }
            }
        }

        if (idx.StaticCount > staticCount)
        {
            Array.Clear(entries, staticCount, idx.StaticCount - staticCount);
        }

        idx.StaticCount = staticCount;
        idx.HasItems = hasItems;
        idx.SyncedVersion = curVer;
        idx.SyncedCount = curCount;
        idx.SyncedMoveEpoch = curMoveEpoch;
        idx.SyncedItemEpoch = curItemEpoch;
        DiagChunkSearchBuilds++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CountPass1Item(
        Thing t,
        int origIdx,
        Map map,
        int mapSizeX,
        int mapSizeZ,
        int chunksX,
        int[] chunkCursor,
        ref bool hasItems,
        ref int staticCount,
        ref int dynCount,
        ref DynamicSearchEntry[] dynArr,
        ref int minNonEmptyCx,
        ref int maxNonEmptyCx,
        ref int minNonEmptyCz,
        ref int maxNonEmptyCz)
    {
        if (t == null) return;
        if (!hasItems && t.def.category == ThingCategory.Item) hasItems = true;

        if (IsStaticSearchEligible(t, map, mapSizeX, mapSizeZ))
        {
            IntVec3 pos = t.Position;
            int cx = pos.x >> ChunkShift;
            int cz = pos.z >> ChunkShift;
            if (cx < minNonEmptyCx) minNonEmptyCx = cx;
            if (cx > maxNonEmptyCx) maxNonEmptyCx = cx;
            if (cz < minNonEmptyCz) minNonEmptyCz = cz;
            if (cz > maxNonEmptyCz) maxNonEmptyCz = cz;
            chunkCursor[(cz * chunksX) + cx]++;
            staticCount++;
        }
        else
        {
            if (dynCount >= dynArr.Length)
            {
                int nextLen = Math.Max(dynArr.Length * 2, 64);
                DynamicSearchEntry[] next = new DynamicSearchEntry[nextLen];
                if (dynCount > 0) Array.Copy(dynArr, next, dynCount);
                dynArr = next;
            }
            dynArr[dynCount++] = new DynamicSearchEntry { Thing = t, OrigIndex = origIdx };
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ChunkMinDistSq(int centerX, int centerZ, int cx, int cz)
    {
        int minX = cx << ChunkShift;
        int maxX = minX + ChunkSize - 1;
        int dx = centerX < minX ? (minX - centerX) : (centerX > maxX ? (centerX - maxX) : 0);
        int minZ = cz << ChunkShift;
        int maxZ = minZ + ChunkSize - 1;
        int dz = centerZ < minZ ? (minZ - centerZ) : (centerZ > maxZ ? (centerZ - maxZ) : 0);
        return (long)dx * dx + (long)dz * dz;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureRingScratch(ref ulong[] keys, ref Thing[] things, int existingCount, int needed)
    {
        if (keys == null || keys.Length < needed)
        {
            int cap = Math.Max(needed * 2, 256);
            ulong[] nextKeys = new ulong[cap];
            Thing[] nextThings = new Thing[cap];
            if (existingCount > 0 && keys != null && things != null)
            {
                Array.Copy(keys, nextKeys, existingCount);
                Array.Copy(things, nextThings, existingCount);
                Array.Clear(things, 0, existingCount);
            }
            keys = _tRingKeys = nextKeys;
            things = _tRingThings = nextThings;
        }
    }

    private static void InsertionSortRing(ulong[] keys, Thing[] things, int count)
    {
        for (int i = 1; i < count; i++)
        {
            ulong k = keys[i];
            Thing t = things[i];
            int j = i - 1;
            while (j >= 0 && keys[j] > k)
            {
                keys[j + 1] = keys[j];
                things[j + 1] = things[j];
                j--;
            }
            keys[j + 1] = k;
            things[j + 1] = t;
        }
    }

    /// <summary>
    /// Attempts to resolve a GenClosest query over a supported collection (List&lt;Thing&gt;, HashSet&lt;Thing&gt;, List&lt;Building&gt;)
    /// via the per-map 16x16 CSR chunk index.
    /// Returns true if handled (result written to <paramref name="result"/>); returns false to let caller run its direct path.
    /// </summary>
    internal static bool TrySearchClosestCollection(
        IntVec3 center,
        Map map,
        object collection,
        bool checkReachability,
        PathEndMode peMode,
        TraverseParms traverseParams,
        float maxDistance,
        Predicate<Thing> validator,
        Func<Thing, float> priorityGetter,
        bool lookInHaulSources,
        bool careAboutHaulSourceEnabled,
        bool allowHaulableInventory,
        out Thing result)
    {
        result = null;
        int minCount = priorityGetter != null ? MinChunkSearchBoundedPrioCount : MinChunkSearchNoPrioCount;
        if (map == null || !TryGetCollectionVersionAndCount(collection, out int curVer, out int curCount) || curCount < minCount)
        {
            return false;
        }
        if (maxDistance < 0f || float.IsNaN(maxDistance) || float.IsInfinity(maxDistance))
        {
            return false;
        }
        if (!center.InBounds(map))
        {
            return false;
        }

        MapSearchCache cache = GetOrCreateSearchCache(map);
        if (cache == null) return false;

        int chunksX = cache.ChunksX;
        int chunksZ = cache.ChunksZ;
        int numChunks = cache.NumChunks;

        // When priorityGetter != null, NEVER early-exit by ring!
        // Only engage bounded chunk-box culling if maxDistance strictly trims the map (< 75% of chunks).
        int pMinCx = 0, pMaxCx = chunksX - 1, pMinCz = 0, pMaxCz = chunksZ - 1;
        if (priorityGetter != null)
        {
            if (maxDistance >= 5000f)
            {
                return false;
            }
            int rad = Mathf.CeilToInt(maxDistance);
            pMinCx = (center.x - rad) >> ChunkShift;
            if (pMinCx < 0) pMinCx = 0;
            pMaxCx = (center.x + rad) >> ChunkShift;
            if (pMaxCx >= chunksX) pMaxCx = chunksX - 1;
            pMinCz = (center.z - rad) >> ChunkShift;
            if (pMinCz < 0) pMinCz = 0;
            pMaxCz = (center.z + rad) >> ChunkShift;
            if (pMaxCz >= chunksZ) pMaxCz = chunksZ - 1;

            int boxChunks = (pMaxCx - pMinCx + 1) * (pMaxCz - pMinCz + 1);
            if (boxChunks * 4 >= numChunks * 3)
            {
                return false;
            }
        }

        int itemEpoch = 0;
        if (allowHaulableInventory)
        {
            MapSpatialCache.MapData mData = MapSpatialCache.GetOrCreate(map);
            itemEpoch = mData?.ItemChangeEpoch ?? 0;
        }

        ListChunkIndex idx = GetOrBuildCollectionIndex(cache, collection, curVer, curCount, allowHaulableInventory, itemEpoch);
        if (idx.StaticCount == 0)
        {
            // Pure dynamic list (e.g. Pawns): let caller's direct path handle without empty-chunk overhead.
            return false;
        }

        double maxDistSq = (double)maxDistance * maxDistance;
        Reachability reach = checkReachability ? map.reachability : null;

        if (priorityGetter != null)
        {
            result = SearchPriorityBoundedBox(
                center, map, idx, chunksX, pMinCx, pMaxCx, pMinCz, pMaxCz,
                maxDistSq, reach, peMode, traverseParams, validator, priorityGetter,
                lookInHaulSources, careAboutHaulSourceEnabled, allowHaulableInventory);
            DiagChunkSearchPrioHits++;
            return true;
        }

        result = SearchExpandingRingsNoPriority(
            center, cache, idx, maxDistSq, reach, peMode, traverseParams, validator,
            lookInHaulSources, careAboutHaulSourceEnabled, allowHaulableInventory);
        DiagChunkSearchHits++;
        return true;
    }

    private static Thing SearchExpandingRingsNoPriority(
        IntVec3 center,
        MapSearchCache cache,
        ListChunkIndex idx,
        double maxDistSq,
        Reachability reach,
        PathEndMode peMode,
        TraverseParms traverseParams,
        Predicate<Thing> validator,
        bool lookInHaulSources,
        bool careAboutHaulSourceEnabled,
        bool allowHaulableInventory)
    {
        int centerX = center.x;
        int centerZ = center.z;
        int chunksX = cache.ChunksX;
        int chunksZ = cache.ChunksZ;
        int rootCx = centerX >> ChunkShift;
        int rootCz = centerZ >> ChunkShift;

        int neMinCx = idx.MinNonEmptyCx;
        int neMaxCx = idx.MaxNonEmptyCx;
        int neMinCz = idx.MinNonEmptyCz;
        int neMaxCz = idx.MaxNonEmptyCz;
        int maxStaticRing = Math.Max(
            Math.Max(Math.Abs(rootCx - neMinCx), Math.Abs(neMaxCx - rootCx)),
            Math.Max(Math.Abs(rootCz - neMinCz), Math.Abs(neMaxCz - rootCz)));

        int[] chunkStart = idx.ChunkStart;
        ChunkSearchEntry[] entries = idx.Entries;

        // Pre-tag DynamicItems (0 for 95%+ of static lists like Haulables, Buildings, Plants, Filth, Items!)
        int dynCount = idx.DynamicCount;
        int dynValidCount = 0;
        int dynMaxRing = -1;
        TaggedDynamicEntry[] dynTagged = null;
        if (dynCount > 0)
        {
            dynTagged = _tDynTagged;
            if (dynTagged == null || dynTagged.Length < dynCount)
            {
                dynTagged = _tDynTagged = new TaggedDynamicEntry[Math.Max(dynCount * 2, 128)];
            }
            DynamicSearchEntry[] dynItems = idx.DynamicItems;
            for (int i = 0; i < dynCount; i++)
            {
                Thing t = dynItems[i].Thing;
                if (t == null) continue;
                bool spawned = t.Spawned;
                if (!spawned && (!allowHaulableInventory || !HaulAIUtility.IsInHaulableInventory(t))) continue;

                IntVec3 pos = spawned ? t.Position : t.PositionHeld;
                long dx = centerX - pos.x;
                long dz = centerZ - pos.z;
                long dSq = dx * dx + dz * dz;
                if (dSq > maxDistSq || (ulong)dSq > uint.MaxValue) continue;

                int r;
                if ((uint)pos.x < (uint)cache.MapSizeX && (uint)pos.z < (uint)cache.MapSizeZ)
                {
                    int dcx = (pos.x >> ChunkShift) - rootCx;
                    int dcz = (pos.z >> ChunkShift) - rootCz;
                    if (dcx < 0) dcx = -dcx;
                    if (dcz < 0) dcz = -dcz;
                    r = dcx > dcz ? dcx : dcz;
                }
                else
                {
                    r = 0; // Out-of-bounds dynamic item: evaluate in ring 0 so it can never be missed
                }
                if (r > dynMaxRing) dynMaxRing = r;
                dynTagged[dynValidCount++] = new TaggedDynamicEntry
                {
                    Thing = t,
                    OrigIndex = dynItems[i].OrigIndex,
                    DistSq = dSq,
                    Ring = r
                };
            }
        }

        int maxRing = Math.Max(maxStaticRing, dynMaxRing);
        ulong[] ringKeys = _tRingKeys;
        Thing[] ringThings = _tRingThings;
        int maxScratchUsed = 0;
        int ringCount = 0;

        Thing bestThing = null;
        long bestDistSq = long.MaxValue;
        int bestOrigIdx = int.MaxValue;

        try
        {
            for (int ring = 0; ring <= maxRing; ring++)
            {
                if (ring > 0)
                {
                    int minAxisDist = int.MaxValue;
                    if (rootCx - ring >= 0)
                    {
                        int d = centerX - (((rootCx - ring) << ChunkShift) + ChunkSize - 1);
                        if (d < minAxisDist) minAxisDist = d;
                    }
                    if (rootCx + ring < chunksX)
                    {
                        int d = ((rootCx + ring) << ChunkShift) - centerX;
                        if (d < minAxisDist) minAxisDist = d;
                    }
                    if (rootCz - ring >= 0)
                    {
                        int d = centerZ - (((rootCz - ring) << ChunkShift) + ChunkSize - 1);
                        if (d < minAxisDist) minAxisDist = d;
                    }
                    if (rootCz + ring < chunksZ)
                    {
                        int d = ((rootCz + ring) << ChunkShift) - centerZ;
                        if (d < minAxisDist) minAxisDist = d;
                    }
                    if (minAxisDist == int.MaxValue) break;

                    long minRingDistSq = (long)minAxisDist * minAxisDist;
                    if (minRingDistSq > maxDistSq) break;
                    if (bestThing != null && minRingDistSq > bestDistSq) break;
                }

                ringCount = 0;

                if (ring == 0)
                {
                    if (rootCx >= neMinCx && rootCx <= neMaxCx && rootCz >= neMinCz && rootCz <= neMaxCz)
                    {
                        CollectChunkCandidates(
                            rootCx, rootCz, chunksX, centerX, centerZ, maxDistSq, bestThing != null, bestDistSq, bestOrigIdx,
                            chunkStart, entries, ref ringKeys, ref ringThings, ref ringCount);
                    }
                }
                else if (ring <= maxStaticRing)
                {
                    int minCx = rootCx - ring;
                    int maxCx = rootCx + ring;
                    int minCz = rootCz - ring;
                    int maxCz = rootCz + ring;
                    int clampMinCx = minCx < neMinCx ? neMinCx : minCx;
                    int clampMaxCx = maxCx > neMaxCx ? neMaxCx : maxCx;

                    if (minCz >= neMinCz && minCz <= neMaxCz)
                    {
                        for (int cx = clampMinCx; cx <= clampMaxCx; cx++)
                        {
                            CollectChunkCandidates(
                                cx, minCz, chunksX, centerX, centerZ, maxDistSq, bestThing != null, bestDistSq, bestOrigIdx,
                                chunkStart, entries, ref ringKeys, ref ringThings, ref ringCount);
                        }
                    }
                    if (maxCz >= neMinCz && maxCz <= neMaxCz)
                    {
                        for (int cx = clampMinCx; cx <= clampMaxCx; cx++)
                        {
                            CollectChunkCandidates(
                                cx, maxCz, chunksX, centerX, centerZ, maxDistSq, bestThing != null, bestDistSq, bestOrigIdx,
                                chunkStart, entries, ref ringKeys, ref ringThings, ref ringCount);
                        }
                    }
                    int innerMinCz = minCz + 1 < neMinCz ? neMinCz : minCz + 1;
                    int innerMaxCz = maxCz - 1 > neMaxCz ? neMaxCz : maxCz - 1;
                    if (minCx >= neMinCx && minCx <= neMaxCx)
                    {
                        for (int cz = innerMinCz; cz <= innerMaxCz; cz++)
                        {
                            CollectChunkCandidates(
                                minCx, cz, chunksX, centerX, centerZ, maxDistSq, bestThing != null, bestDistSq, bestOrigIdx,
                                chunkStart, entries, ref ringKeys, ref ringThings, ref ringCount);
                        }
                    }
                    if (maxCx >= neMinCx && maxCx <= neMaxCx)
                    {
                        for (int cz = innerMinCz; cz <= innerMaxCz; cz++)
                        {
                            CollectChunkCandidates(
                                maxCx, cz, chunksX, centerX, centerZ, maxDistSq, bestThing != null, bestDistSq, bestOrigIdx,
                                chunkStart, entries, ref ringKeys, ref ringThings, ref ringCount);
                        }
                    }
                }

                // Pull in any DynamicItems whose live chunk ring equals `ring`
                if (dynValidCount > 0 && ring <= dynMaxRing)
                {
                    for (int i = 0; i < dynValidCount; i++)
                    {
                        ref TaggedDynamicEntry de = ref dynTagged[i];
                        if (de.Ring != ring) continue;
                        if (bestThing != null && (de.DistSq > bestDistSq || (de.DistSq == bestDistSq && de.OrigIndex >= bestOrigIdx))) continue;

                        if (ringKeys == null || ringCount >= ringKeys.Length)
                        {
                            EnsureRingScratch(ref ringKeys, ref ringThings, ringCount, ringCount + 32);
                        }
                        ringKeys[ringCount] = ((ulong)(uint)de.DistSq << 32) | (uint)de.OrigIndex;
                        ringThings[ringCount] = de.Thing;
                        ringCount++;
                    }
                }

                if (ringCount == 0) continue;
                if (ringCount > maxScratchUsed) maxScratchUsed = ringCount;

                if (ringCount > 1)
                {
                    if (ringCount <= 32)
                    {
                        InsertionSortRing(ringKeys, ringThings, ringCount);
                    }
                    else
                    {
                        Array.Sort(ringKeys, ringThings, 0, ringCount);
                    }
                }

                for (int i = 0; i < ringCount; i++)
                {
                    ulong key = ringKeys[i];
                    long dSq = (long)(key >> 32);
                    int origIdx = (int)(uint)key;

                    if (bestThing != null && (dSq > bestDistSq || (dSq == bestDistSq && origIdx >= bestOrigIdx)))
                    {
                        break; // Remaining candidates in this ring are strictly farther / worse tie-break
                    }

                    Thing cand = ringThings[i];
                    if (cand == null) continue;
                    if (!cand.Spawned && (!allowHaulableInventory || !HaulAIUtility.IsInHaulableInventory(cand)))
                    {
                        continue;
                    }

                    if (reach != null && !reach.CanReach(center, cand.SpawnedParentOrMe, peMode, traverseParams))
                    {
                        continue;
                    }

                    Thing localWinner = null;
                    if (validator == null || validator(cand))
                    {
                        localWinner = cand;
                    }
                    if (lookInHaulSources && cand is IHaulSource hs && (!careAboutHaulSourceEnabled || hs.HaulSourceEnabled))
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
                        bestThing = localWinner;
                        bestDistSq = dSq;
                        bestOrigIdx = origIdx;
                        break; // First valid candidate in distance-sorted ring is guaranteed best for this ring!
                    }
                }
            }
        }
        finally
        {
            int clearLen = maxScratchUsed > ringCount ? maxScratchUsed : ringCount;
            if (clearLen > 0 && ringThings != null)
            {
                Array.Clear(ringThings, 0, Math.Min(clearLen, ringThings.Length));
            }
            if (dynValidCount > 0 && dynTagged != null)
            {
                Array.Clear(dynTagged, 0, dynValidCount);
            }
        }

        return bestThing;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CollectChunkCandidates(
        int cx,
        int cz,
        int chunksX,
        int centerX,
        int centerZ,
        double maxDistSq,
        bool hasBest,
        long bestDistSq,
        int bestOrigIdx,
        int[] chunkStart,
        ChunkSearchEntry[] entries,
        ref ulong[] ringKeys,
        ref Thing[] ringThings,
        ref int ringCount)
    {
        int cIdx = cz * chunksX + cx;
        int start = chunkStart[cIdx];
        int end = chunkStart[cIdx + 1];
        if (start == end) return;

        long minChunkDistSq = ChunkMinDistSq(centerX, centerZ, cx, cz);
        if (minChunkDistSq > maxDistSq) return;
        if (hasBest && minChunkDistSq > bestDistSq) return;

        int needed = ringCount + (end - start);
        if (ringKeys == null || ringKeys.Length < needed)
        {
            EnsureRingScratch(ref ringKeys, ref ringThings, ringCount, needed);
        }

        for (int i = start; i < end; i++)
        {
            ref ChunkSearchEntry e = ref entries[i];
            long dx = centerX - e.PosX;
            long dz = centerZ - e.PosZ;
            long dSq = dx * dx + dz * dz;
            if (dSq > maxDistSq) continue;
            if (hasBest && (dSq > bestDistSq || (dSq == bestDistSq && e.OrigIndex >= bestOrigIdx))) continue;

            ringKeys[ringCount] = ((ulong)(uint)dSq << 32) | (uint)e.OrigIndex;
            ringThings[ringCount] = e.Thing;
            ringCount++;
        }
    }

    private static Thing SearchPriorityBoundedBox(
        IntVec3 center,
        Map map,
        ListChunkIndex idx,
        int chunksX,
        int minCx,
        int maxCx,
        int minCz,
        int maxCz,
        double maxDistSq,
        Reachability reach,
        PathEndMode peMode,
        TraverseParms traverseParams,
        Predicate<Thing> validator,
        Func<Thing, float> priorityGetter,
        bool lookInHaulSources,
        bool careAboutHaulSourceEnabled,
        bool allowHaulableInventory)
    {
        int centerX = center.x;
        int centerZ = center.z;
        int[] chunkStart = idx.ChunkStart;
        ChunkSearchEntry[] entries = idx.Entries;

        Thing bestThing = null;
        float bestPrio = float.MinValue;
        long bestDistSq = long.MaxValue;
        int bestOrigIdx = int.MaxValue;
        int bestSubIdx = int.MaxValue;

        // 1. Visit EVERY non-empty chunk overlapping [center - ceil(maxDistance), center + ceil(maxDistance)] (NO early exit!)
        int effMinCx = minCx < idx.MinNonEmptyCx ? idx.MinNonEmptyCx : minCx;
        int effMaxCx = maxCx > idx.MaxNonEmptyCx ? idx.MaxNonEmptyCx : maxCx;
        int effMinCz = minCz < idx.MinNonEmptyCz ? idx.MinNonEmptyCz : minCz;
        int effMaxCz = maxCz > idx.MaxNonEmptyCz ? idx.MaxNonEmptyCz : maxCz;
        for (int cz = effMinCz; cz <= effMaxCz; cz++)
        {
            int rowBase = cz * chunksX;
            for (int cx = effMinCx; cx <= effMaxCx; cx++)
            {
                int cIdx = rowBase + cx;
                int start = chunkStart[cIdx];
                int end = chunkStart[cIdx + 1];
                if (start == end) continue;
                if (ChunkMinDistSq(centerX, centerZ, cx, cz) > maxDistSq) continue;

                for (int i = start; i < end; i++)
                {
                    ref ChunkSearchEntry e = ref entries[i];
                    long dx = centerX - e.PosX;
                    long dz = centerZ - e.PosZ;
                    long dSq = dx * dx + dz * dz;
                    if (dSq > maxDistSq) continue;

                    Thing t = e.Thing;
                    if (t == null) continue;
                    if (!t.Spawned && (!allowHaulableInventory || !HaulAIUtility.IsInHaulableInventory(t))) continue;

                    EvaluatePriorityCandidate(
                        t, dSq, e.OrigIndex, center, reach, peMode, traverseParams,
                        validator, priorityGetter, lookInHaulSources, careAboutHaulSourceEnabled,
                        ref bestThing, ref bestPrio, ref bestDistSq, ref bestOrigIdx, ref bestSubIdx);
                }
            }
        }

        // 2. Visit ALL DynamicItems within maxDistance
        int dynCount = idx.DynamicCount;
        if (dynCount > 0)
        {
            DynamicSearchEntry[] dynItems = idx.DynamicItems;
            for (int i = 0; i < dynCount; i++)
            {
                Thing t = dynItems[i].Thing;
                if (t == null) continue;
                bool spawned = t.Spawned;
                if (!spawned && (!allowHaulableInventory || !HaulAIUtility.IsInHaulableInventory(t))) continue;

                IntVec3 pos = spawned ? t.Position : t.PositionHeld;
                long dx = centerX - pos.x;
                long dz = centerZ - pos.z;
                long dSq = dx * dx + dz * dz;
                if (dSq > maxDistSq) continue;

                EvaluatePriorityCandidate(
                    t, dSq, dynItems[i].OrigIndex, center, reach, peMode, traverseParams,
                    validator, priorityGetter, lookInHaulSources, careAboutHaulSourceEnabled,
                    ref bestThing, ref bestPrio, ref bestDistSq, ref bestOrigIdx, ref bestSubIdx);
            }
        }

        return bestThing;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvaluatePriorityCandidate(
        Thing cand,
        long dSq,
        int origIdx,
        IntVec3 center,
        Reachability reach,
        PathEndMode peMode,
        TraverseParms traverseParams,
        Predicate<Thing> validator,
        Func<Thing, float> priorityGetter,
        bool lookInHaulSources,
        bool careAboutHaulSourceEnabled,
        ref Thing bestThing,
        ref float bestPrio,
        ref long bestDistSq,
        ref int bestOrigIdx,
        ref int bestSubIdx)
    {
        if (reach != null && !reach.CanReach(center, cand.SpawnedParentOrMe, peMode, traverseParams))
        {
            return;
        }

        if (validator == null || validator(cand))
        {
            float prio = priorityGetter(cand);
            ConsiderPriorityWinner(cand, prio, dSq, origIdx, 0, ref bestThing, ref bestPrio, ref bestDistSq, ref bestOrigIdx, ref bestSubIdx);
        }

        if (lookInHaulSources && cand is IHaulSource hs && (!careAboutHaulSourceEnabled || hs.HaulSourceEnabled))
        {
            ThingOwner held = hs.GetDirectlyHeldThings();
            if (held != null)
            {
                for (int m = 0; m < held.Count; m++)
                {
                    Thing ht = held[m];
                    if (validator == null || validator(ht))
                    {
                        float prio = priorityGetter(ht);
                        ConsiderPriorityWinner(ht, prio, dSq, origIdx, m + 1, ref bestThing, ref bestPrio, ref bestDistSq, ref bestOrigIdx, ref bestSubIdx);
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConsiderPriorityWinner(
        Thing cand,
        float prio,
        long dSq,
        int origIdx,
        int subIdx,
        ref Thing bestThing,
        ref float bestPrio,
        ref long bestDistSq,
        ref int bestOrigIdx,
        ref int bestSubIdx)
    {
        if (bestThing == null)
        {
            if (prio < float.MinValue) return; // Matches vanilla bestPrio = float.MinValue rejecting -Infinity
        }
        else
        {
            if (Mathf.Approximately(prio, bestPrio))
            {
                if (dSq > bestDistSq) return;
                if (dSq == bestDistSq && (origIdx > bestOrigIdx || (origIdx == bestOrigIdx && subIdx >= bestSubIdx))) return;
            }
            else if (prio < bestPrio)
            {
                return;
            }
        }
        bestThing = cand;
        bestPrio = prio;
        bestDistSq = dSq;
        bestOrigIdx = origIdx;
        bestSubIdx = subIdx;
    }
}

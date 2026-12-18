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
    public const int MinChunkSearchNoPrioCount = 512;        // Below 512, ad-hoc unknown lists use flat scan + Array.Sort to avoid cold CSR build
    public const int MinChunkSearchManagedNoPrioCount = 160; // Map-managed persistent collections stay warm across ticks at >= 160 items
    public const int MinChunkSearchBoundedPrioCount = 64;    // Bounded priorityGetter != null has no Array.Sort fast path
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
        public bool IsMapManaged;
        public int SyncedVersion = -1;
        public int SyncedCount = -1;
        public int SyncedMoveEpoch = -1;
        public int SyncedItemEpoch = -1;
        public int SyncedAllThingsVersion = -1;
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
    private static MethodInfo _miPawnDynamicDrawPhaseAt;
    private static MethodInfo _miThingGetDrawPos;
    private static MethodInfo _miThingGetDrawSize;
    private static MethodInfo _miOccupiedDrawRect;
    private static volatile bool _extDrawPatch;
    private static volatile bool _extDynamicDrawPhasePatch;
    private static volatile bool _extPawnDynamicDrawPhasePatch;

    internal static bool HasExternalDrawPatch => _extDrawPatch;
    internal static bool HasExternalPawnDynamicDrawPhasePatch => _extPawnDynamicDrawPhasePatch;

    // Diagnostics for verification & tests
    internal static long DiagChunkDrawFrames;
    internal static long DiagChunkDrawRebuilds;
    internal static long DiagChunkDrawStaticRelocates;
    internal static long DiagChunkSearchHits;
    internal static long DiagChunkSearchBuilds;
    internal static long DiagChunkSearchPrioHits;

    // ThreadStatic scratch buffers for expanding-ring & bounded-priority GenClosest search (cleared in finally, guarded by caller _closestDepth == 0)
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
        _miPawnDynamicDrawPhaseAt = AccessTools.Method(typeof(Pawn), "DynamicDrawPhaseAt", new[] { typeof(DrawPhase), typeof(Vector3), typeof(bool) });
        _miThingGetDrawPos = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        _miThingGetDrawSize = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawSize));
        _miOccupiedDrawRect = AccessTools.Method(typeof(GenAdj), nameof(GenAdj.OccupiedDrawRect), new[] { typeof(Thing) });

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
        // Note: Postfixes on DynamicDrawManager.DrawDynamicThings (e.g. Camera+ DotDrawer.DrawDots) ALWAYS run even when
        // RimTurbo's DrawDynamicThingsPrefix returns false; only yield on external Prefixes/Transpilers or internal culling hooks!
        _extDrawPatch =
            ModCompatibility.HasExternalPrefixOrTranspiler(_miDrawDynamicThings) ||
            ModCompatibility.HasExternalHarmonyPatch(_miComputeCulledThings) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPreDrawVisibleThings) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDrawSilhouettes) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingGetDrawSize) ||
            ModCompatibility.HasExternalHarmonyPatch(_miOccupiedDrawRect);
        _extDynamicDrawPhasePatch =
            ModCompatibility.HasExternalHarmonyPatch(_miThingDynamicDrawPhase) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingDynamicDrawPhaseAt) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingGetDrawPos);
        Type[] drawPhaseTypes =
        {
            typeof(Corpse),
            typeof(PawnFlyer),
            typeof(Building_HoldingPlatform),
            typeof(Building_GrowthVat),
            typeof(Building_GeneExtractor),
            typeof(Building_GibbetCage),
            typeof(Building_SubcoreScanner)
        };
        bool extOtherDrawPhase =
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(PawnRenderer), nameof(PawnRenderer.DynamicDrawPhaseAt))) ||
            ModCompatibility.HasExternalHarmonyPatch(AccessTools.Method(typeof(PawnRenderer), "ParallelGetPreRenderResults"));
        for (int i = 0; i < drawPhaseTypes.Length && !extOtherDrawPhase; i++)
        {
            MethodInfo miDp = AccessTools.Method(drawPhaseTypes[i], nameof(Thing.DynamicDrawPhaseAt), new[] { typeof(DrawPhase), typeof(Vector3), typeof(bool) });
            if (miDp != null && miDp.DeclaringType == drawPhaseTypes[i] && ModCompatibility.HasExternalHarmonyPatch(miDp))
            {
                extOtherDrawPhase = true;
            }
        }
        _extPawnDynamicDrawPhasePatch =
            _extDynamicDrawPhasePatch ||
            extOtherDrawPhase ||
            ModCompatibility.HasExternalHarmonyPatch(_miPawnDynamicDrawPhaseAt);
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

    public static void ReindexSurvivingMaps()
    {
        lock (GridLock)
        {
            List<DrawChunkGrid> drawSurvivors = null;
            int maxDrawIdx = -1;
            for (int i = 0; i < _drawGrids.Length; i++)
            {
                DrawChunkGrid g = _drawGrids[i];
                if (g?.Map == null) continue;
                int newIdx = g.Map.Index;
                if (newIdx >= 0)
                {
                    drawSurvivors ??= new List<DrawChunkGrid>(4);
                    drawSurvivors.Add(g);
                    if (newIdx > maxDrawIdx) maxDrawIdx = newIdx;
                }
            }
            if (maxDrawIdx >= _drawGrids.Length)
            {
                Array.Resize(ref _drawGrids, Math.Max(maxDrawIdx + 16, _drawGrids.Length * 2));
            }
            Array.Clear(_drawGrids, 0, _drawGrids.Length);
            if (drawSurvivors != null)
            {
                for (int i = 0; i < drawSurvivors.Count; i++)
                {
                    DrawChunkGrid g = drawSurvivors[i];
                    int newIdx = g.Map.Index;
                    if ((uint)newIdx < (uint)_drawGrids.Length)
                    {
                        _drawGrids[newIdx] = g;
                    }
                }
            }

            List<MapSearchCache> searchSurvivors = null;
            int maxSearchIdx = -1;
            for (int i = 0; i < _searchCaches.Length; i++)
            {
                MapSearchCache sc = _searchCaches[i];
                if (sc?.Map == null) continue;
                int newIdx = sc.Map.Index;
                if (newIdx >= 0)
                {
                    searchSurvivors ??= new List<MapSearchCache>(4);
                    searchSurvivors.Add(sc);
                    if (newIdx > maxSearchIdx) maxSearchIdx = newIdx;
                }
            }
            if (maxSearchIdx >= _searchCaches.Length)
            {
                Array.Resize(ref _searchCaches, Math.Max(maxSearchIdx + 16, _searchCaches.Length * 2));
            }
            Array.Clear(_searchCaches, 0, _searchCaches.Length);
            if (searchSurvivors != null)
            {
                for (int i = 0; i < searchSurvivors.Count; i++)
                {
                    MapSearchCache sc = searchSurvivors[i];
                    int newIdx = sc.Map.Index;
                    if ((uint)newIdx < (uint)_searchCaches.Length)
                    {
                        _searchCaches[newIdx] = sc;
                    }
                }
            }
        }
    }

    internal static bool HasNoStrandedMapSlot(Map removedMap, Map survivingMap, int expectedSurvivingIdx)
    {
        lock (GridLock)
        {
            for (int i = 0; i < _drawGrids.Length; i++)
            {
                DrawChunkGrid g = _drawGrids[i];
                if (g == null) continue;
                if (g.Map == removedMap) return false;
                if (g.Map == survivingMap && i != expectedSurvivingIdx) return false;
            }
            for (int i = 0; i < _searchCaches.Length; i++)
            {
                MapSearchCache sc = _searchCaches[i];
                if (sc == null) continue;
                if (sc.Map == removedMap) return false;
                if (sc.Map == survivingMap && i != expectedSurvivingIdx) return false;
            }
            return true;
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

    internal static bool NeedsPreDrawPhaseForTest(Thing t) => t != null && NeedsPreDrawPhase(t);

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
        if (grid.DuplicateCount > 0 || (t.thingIDNumber == -1 && t.def != null && t.def.category != ThingCategory.Mote))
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
        if (drawThings == null || !ReferenceEquals(grid.DrawThingsList, drawThings))
        {
            grid.Synced = false;
            return;
        }

        int curVer = FieldAccess.ThingListVersion(drawThings);
        int newCount = drawThings.Count;
        if (newCount == grid.SyncedListCount && curVer == grid.SyncedListVersion)
        {
            // DrawerType.None or skipped by external prefix with no out-of-band list mutation
            return;
        }

        if (newCount == grid.SyncedListCount + 1 &&
            curVer == grid.SyncedListVersion + 1 &&
            ReferenceEquals(drawThings[newCount - 1], t))
        {
            InsertIntoDrawGrid(grid, t);
            grid.SyncedListCount = newCount;
            grid.SyncedListVersion = curVer;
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
        if (drawThings == null || !ReferenceEquals(grid.DrawThingsList, drawThings))
        {
            grid.Synced = false;
            return;
        }

        int curVer = FieldAccess.ThingListVersion(drawThings);
        int newCount = drawThings.Count;
        if (newCount == grid.SyncedListCount && curVer == grid.SyncedListVersion)
        {
            return;
        }

        if (newCount == grid.SyncedListCount - 1 &&
            curVer == grid.SyncedListVersion + 1 &&
            RemoveFromDrawGrid(grid, t))
        {
            grid.SyncedListCount = newCount;
            grid.SyncedListVersion = curVer;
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
    public static void BumpStaticThingMoveEpoch(Map map)
    {
        if (map == null) return;
        int mapIdx = map.Index;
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

    public static void OnStaticThingRegisteredAtPosition(Map map, Thing t, bool detectedInPlaceMove)
    {
        if (map == null || t == null) return;

        int mapIdx = map.Index;
        if (detectedInPlaceMove)
        {
            BumpStaticThingMoveEpoch(map);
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

        if (entries == null || entries.Length < total)
        {
            entries = new VisibleDrawEntry[Math.Max(total * 2, 2048)];
        }
        if (preDraws == null || preDraws.Length < total)
        {
            preDraws = new Thing[Math.Max(total * 2, 512)];
        }

        CellIndices indices = map.cellIndices;
        int mapSizeX = grid.MapSizeX;
        int numCells = indices.NumGridCells;
        NativeBitArray fogGrid = FieldAccess.FogGridBits(map.fogGrid);
        bool hasFog = fogGrid.IsCreated;
        NativeArray<float> depthGrid = map.snowGrid != null ? FieldAccess.SnowGridDepths(map.snowGrid) : default;
        bool hasDepthGrid = depthGrid.IsCreated;
        int mapSizeZ = grid.MapSizeZ;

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
            ThingDef def = thing.def;
            if ((uint)cell.x >= (uint)mapSizeX || (uint)cell.z >= (uint)mapSizeZ)
            {
                if (def.drawOffscreen)
                {
                    entries[eCount++] = new VisibleDrawEntry { Thing = thing, ShadowOnly = false };
                    if (isPawn || NeedsPreDrawPhase(thing)) preDraws[pCount++] = thing;
                }
                continue;
            }
            int cellIdx = cell.z * mapSizeX + cell.x;
            if ((uint)cellIdx >= (uint)numCells) continue;

            if (hasFog && !def.seeThroughFog && fogGrid.IsSet(cellIdx)) continue;
            if (def.hideAtSnowOrSandDepth < 1f && hasDepthGrid && depthGrid[cellIdx] > def.hideAtSnowOrSandDepth)
            {
                continue;
            }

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
                        if ((uint)cellIdx >= (uint)numCells) continue;

                        ThingDef def = thing.def;
                        if (hasFog && !def.seeThroughFog && fogGrid.IsSet(cellIdx)) continue;
                        if (def.hideAtSnowOrSandDepth < 1f && hasDepthGrid && depthGrid[cellIdx] > def.hideAtSnowOrSandDepth)
                        {
                            continue;
                        }

                        GraphicData gd = def.graphicData;
                        bool isUnitNoOffset = def.size.x == 1 && def.size.z == 1 &&
                            (gd == null || (gd.drawSize.x > 0f && gd.drawSize.x <= 1f &&
                                            gd.drawSize.y > 0f && gd.drawSize.y <= 1f &&
                                            gd.drawOffset == Vector3.zero &&
                                            gd.drawOffsetNorth == null && gd.drawOffsetEast == null &&
                                            gd.drawOffsetSouth == null && gd.drawOffsetWest == null));
                        bool shouldDraw;
                        if (strictlyInside && isUnitNoOffset)
                        {
                            shouldDraw = true;
                        }
                        else if (isUnitNoOffset)
                        {
                            shouldDraw = pos.x >= vMinX && pos.x <= vMaxX && pos.z >= vMinZ && pos.z <= vMaxZ;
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
    private static bool TryExtractSupportedCollectionCount(object collection, out int count)
    {
        if (collection is List<Thing> lt)
        {
            count = lt.Count;
            return true;
        }
        if (collection is HashSet<Thing> hs)
        {
            count = hs.Count;
            return true;
        }
        if (collection is List<Building> lb)
        {
            count = lb.Count;
            return true;
        }
        count = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSupportedCollection(Map map, object collection, bool hasPriorityGetter, out int count)
    {
        if (!TryExtractSupportedCollectionCount(collection, out count))
        {
            return false;
        }
        if (hasPriorityGetter)
        {
            return count >= MinChunkSearchBoundedPrioCount;
        }
        if (count >= MinChunkSearchNoPrioCount)
        {
            return true;
        }
        return count >= MinChunkSearchManagedNoPrioCount && map != null && IsMapManagedCollection(map, collection);
    }

    internal static bool IsSupportedCollectionForGlobal(object collection, bool hasPriorityGetter, out Map inferredMap)
    {
        inferredMap = null;
        if (!TryExtractSupportedCollectionCount(collection, out int count))
        {
            return false;
        }
        if (hasPriorityGetter)
        {
            if (count < MinChunkSearchBoundedPrioCount) return false;
            inferredMap = TryInferMapFromCollection(collection);
            return inferredMap != null;
        }
        if (count >= MinChunkSearchNoPrioCount)
        {
            inferredMap = TryInferMapFromCollection(collection);
            return inferredMap != null;
        }
        if (count < MinChunkSearchManagedNoPrioCount)
        {
            return false;
        }

        // Between 160 and 511 without priorityGetter: ONLY accept persistent map-managed collections (O(1) peek, never O(N) ad-hoc list scan!)
        Map peeked = PeekFirstSpawnedMap(collection);
        if (peeked != null && IsMapManagedCollection(peeked, collection))
        {
            inferredMap = peeked;
            return true;
        }
        return false;
    }

    private static Map PeekFirstSpawnedMap(object collection)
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

    internal static Map TryInferMapFromCollection(object collection)
    {
        if (collection is List<Thing> lt)
        {
            Map inferred = null;
            int lim = lt.Count < 8 ? lt.Count : 8;
            for (int i = 0; i < lim; i++)
            {
                Thing t = lt[i];
                if (t != null && t.Spawned && t.Map != null) { inferred = t.Map; break; }
            }
            if (inferred == null) return null;
            if (IsMapManagedCollection(inferred, lt)) return inferred;
            ReadOnlySpan<Thing> span = CollectionsMarshal.AsSpan(lt);
            for (int i = 0; i < span.Length; i++)
            {
                Thing t = span[i];
                if (t != null)
                {
                    Map tm = t.Spawned ? t.Map : t.MapHeld;
                    if (tm != null && tm != inferred) return null;
                }
            }
            return inferred;
        }
        if (collection is HashSet<Thing> hs)
        {
            Map inferred = null;
            int seen = 0;
            foreach (Thing t in hs)
            {
                if (t != null && t.Spawned && t.Map != null) { inferred = t.Map; break; }
                if (++seen >= 8) break;
            }
            if (inferred == null) return null;
            if (IsMapManagedCollection(inferred, hs)) return inferred;
            foreach (Thing t in hs)
            {
                if (t != null)
                {
                    Map tm = t.Spawned ? t.Map : t.MapHeld;
                    if (tm != null && tm != inferred) return null;
                }
            }
            return inferred;
        }
        if (collection is List<Building> lb)
        {
            Map inferred = null;
            int lim = lb.Count < 8 ? lb.Count : 8;
            for (int i = 0; i < lim; i++)
            {
                Building b = lb[i];
                if (b != null && b.Spawned && b.Map != null) { inferred = b.Map; break; }
            }
            if (inferred == null) return null;
            if (IsMapManagedCollection(inferred, lb)) return inferred;
            ReadOnlySpan<Building> span = CollectionsMarshal.AsSpan(lb);
            for (int i = 0; i < span.Length; i++)
            {
                Building b = span[i];
                if (b != null && b.Map != null && b.Map != inferred) return null;
            }
            return inferred;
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

    internal static bool IsMapManagedCollection(Map map, object collection)
    {
        if (map == null || collection == null) return false;
        if (collection is List<Thing> lt)
        {
            ListerThings lister = map.listerThings;
            if (lister != null)
            {
                if (ReferenceEquals(lt, lister.AllThings)) return true;
                List<Thing>[] byGroup = FieldAccess.ListerThingsListsByGroup(lister);
                if (byGroup != null)
                {
                    for (int i = 0; i < byGroup.Length; i++)
                    {
                        if (ReferenceEquals(byGroup[i], lt)) return true;
                    }
                }
                Dictionary<ThingDef, List<Thing>> byDef = FieldAccess.ListerThingsListsByDef(lister);
                if (byDef != null && lt.Count > 0 && lt[0]?.def != null &&
                    byDef.TryGetValue(lt[0].def, out List<Thing> defList) && ReferenceEquals(defList, lt))
                {
                    return true;
                }
            }
            if (map.listerFilthInHomeArea != null && ReferenceEquals(lt, map.listerFilthInHomeArea.FilthInHomeArea))
            {
                return true;
            }
            if (map.listerMergeables != null && ReferenceEquals(lt, FieldAccess.ListerMergeablesList(map.listerMergeables)))
            {
                return true;
            }
            if (map.listerBuildingsRepairable != null)
            {
                Dictionary<Faction, List<Thing>> rep = FieldAccess.ListerRepairablesLists(map.listerBuildingsRepairable);
                if (rep != null)
                {
                    foreach (KeyValuePair<Faction, List<Thing>> kv in rep)
                    {
                        if (ReferenceEquals(kv.Value, lt)) return true;
                    }
                }
            }
            return false;
        }
        if (collection is HashSet<Thing> hs)
        {
            if (map.listerHaulables != null && ReferenceEquals(hs, map.listerHaulables.ThingsPotentiallyNeedingHauling()))
            {
                return true;
            }
            if (map.listerBuildingsRepairable != null)
            {
                Dictionary<Faction, HashSet<Thing>> repSet = FieldAccess.ListerRepairablesSets(map.listerBuildingsRepairable);
                if (repSet != null)
                {
                    foreach (KeyValuePair<Faction, HashSet<Thing>> kv in repSet)
                    {
                        if (ReferenceEquals(kv.Value, hs)) return true;
                    }
                }
            }
            BreakdownManager bm = MapSpatialCache.GetBreakdownManagerFast(map);
            return bm != null && ReferenceEquals(hs, bm.brokenDownThings);
        }
        if (collection is List<Building> lb)
        {
            ListerBuildings bld = map.listerBuildings;
            return bld != null && (ReferenceEquals(lb, bld.allBuildingsColonist) || ReferenceEquals(lb, bld.allBuildingsNonColonist));
        }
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
            found.IsMapManaged = IsMapManagedCollection(cache.Map, collection);
            found.SyncedVersion = -1;
            found.SyncedCount = -1;
            found.SyncedAllThingsVersion = -1;
        }

        found.LastUseClock = clock;

        int curMoveEpoch = cache.StaticThingMoveEpoch;
        int curAllThingsVer = 0;
        if (!found.IsMapManaged)
        {
            List<Thing> allThings = cache.Map?.listerThings?.AllThings;
            if (allThings != null)
            {
                curAllThingsVer = FieldAccess.ThingListVersion(allThings);
            }
        }

        bool valid = found.SyncedVersion == curVer &&
                     found.SyncedCount == curCount &&
                     found.SyncedMoveEpoch == curMoveEpoch &&
                     (found.IsMapManaged || found.SyncedAllThingsVersion == curAllThingsVer) &&
                     (!trackItemDespawns || !found.HasItems || found.SyncedItemEpoch == curItemEpoch);
        if (valid)
        {
            return found;
        }

        RebuildCollectionChunkIndex(cache, found, collection, curVer, curCount, curMoveEpoch, curItemEpoch, curAllThingsVer);
        return found;
    }

    private static void RebuildCollectionChunkIndex(
        MapSearchCache cache,
        ListChunkIndex idx,
        object collection,
        int curVer,
        int curCount,
        int curMoveEpoch,
        int curItemEpoch,
        int curAllThingsVer)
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
        idx.SyncedAllThingsVersion = curAllThingsVer;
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
        bool reachUseSpawnedParent,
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
        if (!ParallelPreTickEngine.IsMainThreadFast) return false;
        if (map == null || !TryGetCollectionVersionAndCount(collection, out int curVer, out int curCount))
        {
            return false;
        }
        if (priorityGetter != null)
        {
            if (curCount < MinChunkSearchBoundedPrioCount) return false;
        }
        else if (curCount < MinChunkSearchManagedNoPrioCount ||
                 (curCount < MinChunkSearchNoPrioCount && !IsMapManagedCollection(map, collection)))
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
        float maxDistSq = maxDistance * maxDistance;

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
            if ((float)((long)rad * rad) < maxDistSq) rad++;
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

        Reachability reach = checkReachability ? map.reachability : null;

        if (priorityGetter != null)
        {
            result = SearchPriorityBoundedBox(
                center, idx, chunksX, pMinCx, pMaxCx, pMinCz, pMaxCz,
                maxDistSq, reach, reachUseSpawnedParent, peMode, traverseParams, validator, priorityGetter,
                lookInHaulSources, careAboutHaulSourceEnabled, allowHaulableInventory);
            DiagChunkSearchPrioHits++;
            return true;
        }

        result = SearchExpandingRingsNoPriority(
            center, cache, idx, maxDistSq, reach, reachUseSpawnedParent, peMode, traverseParams, validator,
            lookInHaulSources, careAboutHaulSourceEnabled, allowHaulableInventory);
        DiagChunkSearchHits++;
        return true;
    }

    private static Thing SearchExpandingRingsNoPriority(
        IntVec3 center,
        MapSearchCache cache,
        ListChunkIndex idx,
        float maxDistSq,
        Reachability reach,
        bool reachUseSpawnedParent,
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
                if ((float)dSq > maxDistSq || (ulong)dSq >= 2147483648UL) continue;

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
                    if ((float)minRingDistSq > maxDistSq) break;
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

                    if (reach != null)
                    {
                        LocalTargetInfo target = reachUseSpawnedParent ? (LocalTargetInfo)cand.SpawnedParentOrMe : (LocalTargetInfo)cand;
                        if (!reach.CanReach(center, target, peMode, traverseParams))
                        {
                            continue;
                        }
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
        float maxDistSq,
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
        if ((float)minChunkDistSq > maxDistSq) return;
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
            if ((float)dSq > maxDistSq) continue;
            if (hasBest && (dSq > bestDistSq || (dSq == bestDistSq && e.OrigIndex >= bestOrigIdx))) continue;

            ringKeys[ringCount] = ((ulong)(uint)dSq << 32) | (uint)e.OrigIndex;
            ringThings[ringCount] = e.Thing;
            ringCount++;
        }
    }

    private static Thing SearchPriorityBoundedBox(
        IntVec3 center,
        ListChunkIndex idx,
        int chunksX,
        int minCx,
        int maxCx,
        int minCz,
        int maxCz,
        float maxDistSq,
        Reachability reach,
        bool reachUseSpawnedParent,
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

        ulong[] candKeys = _tRingKeys;
        Thing[] candThings = _tRingThings;
        int candCount = 0;

        Thing bestThing = null;
        float bestPrio = float.MinValue;
        float closestDistSq = 2.1474836E+09f;

        try
        {
            // 1. Collect EVERY in-radius static candidate from chunks overlapping [center - rad, center + rad] (NO early exit!)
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
                    if ((float)ChunkMinDistSq(centerX, centerZ, cx, cz) > maxDistSq) continue;

                    int needed = candCount + (end - start);
                    if (candKeys == null || candKeys.Length < needed)
                    {
                        EnsureRingScratch(ref candKeys, ref candThings, candCount, needed);
                    }

                    for (int i = start; i < end; i++)
                    {
                        ref ChunkSearchEntry e = ref entries[i];
                        Thing t = e.Thing;
                        if (t == null) continue;
                        long dSq;
                        if (t.Spawned)
                        {
                            long dx = centerX - e.PosX;
                            long dz = centerZ - e.PosZ;
                            dSq = dx * dx + dz * dz;
                        }
                        else if (allowHaulableInventory && HaulAIUtility.IsInHaulableInventory(t))
                        {
                            IntVec3 pos = t.PositionHeld;
                            long dx = centerX - pos.x;
                            long dz = centerZ - pos.z;
                            dSq = dx * dx + dz * dz;
                        }
                        else
                        {
                            continue;
                        }

                        if ((float)dSq > maxDistSq) continue;

                        // Pack OrigIndex in high 32 bits so sorting restores 100% exact vanilla evaluation order
                        // (required for non-transitive Mathf.Approximately priority chains, sub-item ties & stateful predicates).
                        candKeys[candCount] = ((ulong)(uint)e.OrigIndex << 32) | (uint)dSq;
                        candThings[candCount] = t;
                        candCount++;
                    }
                }
            }

            // 2. Collect ALL in-radius DynamicItems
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
                    if ((float)dSq > maxDistSq) continue;

                    if (candKeys == null || candCount >= candKeys.Length)
                    {
                        EnsureRingScratch(ref candKeys, ref candThings, candCount, candCount + 32);
                    }
                    candKeys[candCount] = ((ulong)(uint)dynItems[i].OrigIndex << 32) | (uint)dSq;
                    candThings[candCount] = t;
                    candCount++;
                }
            }

            if (candCount == 0)
            {
                return null;
            }

            // 3. Sort in-radius survivors by OrigIndex ascending and evaluate with exact vanilla ValidateThing semantics!
            if (candCount > 1)
            {
                if (candCount <= 32)
                {
                    InsertionSortRing(candKeys, candThings, candCount);
                }
                else
                {
                    Array.Sort(candKeys, candThings, 0, candCount);
                }
            }

            for (int i = 0; i < candCount; i++)
            {
                Thing cand = candThings[i];
                float dSq = (float)(uint)candKeys[i];

                if (reach != null)
                {
                    LocalTargetInfo target = reachUseSpawnedParent ? (LocalTargetInfo)cand.SpawnedParentOrMe : (LocalTargetInfo)cand;
                    if (!reach.CanReach(center, target, peMode, traverseParams))
                    {
                        continue;
                    }
                }

                if (validator == null || validator(cand))
                {
                    float prio = priorityGetter(cand);
                    if (!(prio < bestPrio || (Mathf.Approximately(prio, bestPrio) && dSq >= closestDistSq)))
                    {
                        bestThing = cand;
                        closestDistSq = dSq;
                        bestPrio = prio;
                    }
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
                                if (!(prio < bestPrio || (Mathf.Approximately(prio, bestPrio) && dSq >= closestDistSq)))
                                {
                                    bestThing = ht;
                                    closestDistSq = dSq;
                                    bestPrio = prio;
                                }
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            if (candCount > 0 && candThings != null)
            {
                Array.Clear(candThings, 0, Math.Min(candCount, candThings.Length));
            }
        }

        return bestThing;
    }
}

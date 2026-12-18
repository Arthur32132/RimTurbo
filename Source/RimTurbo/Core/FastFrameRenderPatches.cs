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

namespace RimTurbo.Core;

/// <summary>
/// Stage B frame-time / FPS optimizations (100% visual and simulation parity with vanilla):
/// 1) Zero-boxing SilhouetteUtility material &amp; MaterialPropertyBlock cache + inline visible-pawn silhouette
///    drawing inside DrawDynamicThingsPrefix (eliminates the ~83-117 KB/frame maxZoomOut allocation spike and
///    prevents falling back to vanilla ManagedJobParallelFor / 3000-element CullJob at maxZoomOut).
/// 2) Per-map compact active-layer cache for Section.DrawSection &amp; Section.DrawDynamicSections +
///    skipping redundant per-frame RefreshSubMeshBounds in SectionLayer_SunShadows.DrawLayer.
/// 3) Zoom-filtered HasGUIOverlay index for ThingOverlays.ThingOverlaysOnGUI + active-comp skip for
///    Pawn.DrawGUIOverlay (avoids scanning thousands of Closest-zoom-only item stacks at medium/maxZoomOut).
/// Strictly gated by enableOptimizations &amp;&amp; enableFrameOptimizations, bypassed under MultiFloorSingleMapActive,
/// and automatically yields to any external Harmony patch on target or inlined methods.
/// </summary>
public static class FastFrameRenderPatches
{
    // =========================================================================
    // UnsafeAccessors for private vanilla fields (zero reflection overhead)
    // =========================================================================
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "anyLayerDirty")]
    private static extern ref bool SectionAnyLayerDirty(Section instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "layers")]
    private static extern ref List<SectionLayer> SectionLayers(Section instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "dynamic")]
    private static extern ref List<SectionLayer_Dynamic> SectionDynamic(Section instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "map")]
    private static extern ref Map MapDrawLayerMap(MapDrawLayer instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "section")]
    private static extern ref Section SectionLayerSection(SectionLayer instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "affectedPawnsResult")]
    private static extern ref List<Pawn> AlertThoughtAffectedResult(Alert_Thought instance);

    // =========================================================================
    // Harmony MethodInfo handles & external-patch flags
    // =========================================================================
    private static MethodInfo _miDrawSilhouetteJob;
    private static MethodInfo _miDrawSilhouettes;
    private static MethodInfo _miGetCachedSilhouetteData;
    private static MethodInfo _miSilhouetteGetColor;
    private static MethodInfo _miSilhouetteGetAlpha;
    private static MethodInfo _miSilhouetteGetMpb;
    private static MethodInfo _miShouldDrawSilhouette;
    private static MethodInfo _miCanHighlightAny;
    private static MethodInfo _miAdjustScale;
    private static MethodInfo _miDrawGuiSilhouette;
    private static MethodInfo _miShouldDrawPawnDotSilhouette;

    private static MethodInfo _miSectionDrawSection;
    private static MethodInfo _miSectionDrawDynamicSections;
    private static MethodInfo _miMapDrawLayerDrawLayer;
    private static MethodInfo _miMapDrawLayerVisible;
    private static MethodInfo _miSectionDynamicShouldDraw;
    private static MethodInfo _miEdgeShadowsShouldDraw;
    private static Type _sunShadowsType;
    private static MethodInfo _miSunShadowsDrawLayer;
    private static MethodInfo _miSunShadowsShouldDraw;
    private static MethodInfo _miSunShadowsVisible;
    private static MethodInfo _miSunShadowsGetBoundaryRect;
    private static MethodInfo _miMapDrawLayerRefreshBounds;

    private static MethodInfo _miThingOverlaysOnGui;
    private static MethodInfo _miThingDrawGuiOverlay;
    private static MethodInfo _miThingWithCompsDrawGuiOverlay;
    private static MethodInfo _miThingCompDrawGuiOverlay;
    private static MethodInfo _miPawnDrawGuiOverlay;
    private static MethodInfo _miDrawThingLabelVec;
    private static MethodInfo _miDrawThingLabelThing2;
    private static MethodInfo _miDrawThingLabelThing3;

    // Subsystem 4: AlertsReadout & Heavy Vanilla Alert Accelerators
    private static MethodInfo _miAlertRecalculate;
    private static MethodInfo _miBreakRiskExtreme;
    private static MethodInfo _miBreakRiskMajor;
    private static MethodInfo _miBreakRiskMinor;
    private static MethodInfo _miBreakRiskLabel;
    private static MethodInfo _miBreakRiskExplanation;
    private static MethodInfo _miBreakRiskClear;
    private static MethodInfo _miMentalBreakExtreme;
    private static MethodInfo _miMentalBreakMajor;
    private static MethodInfo _miMentalBreakMinor;
    private static MethodInfo _miMentalBreakThreshExtreme;
    private static MethodInfo _miMentalBreakThreshMajor;
    private static MethodInfo _miMentalBreakThreshMinor;
    private static MethodInfo _miMentalBreakBlocked;
    private static MethodInfo _miMentalBreakCurMood;
    private static MethodInfo _miPawnsFinderAliveSpawnedFreeNoSusp;
    private static MethodInfo _miPawnsFinderOffMapAlive;
    private static MethodInfo _miPawnsFinderOffMapAliveOrDead;
    private static MethodInfo _miAlertThoughtAffectedPawns;
    private static MethodInfo _miAlertFireInHomeGetReport;
    private static MethodInfo _miAlertFireInHomeGetter;

    private static volatile bool _extSilhouetteDrawPatch;
    private static volatile bool _extSectionDrawPatch;
    private static volatile bool _extSectionDynamicDrawPatch;
    private static volatile bool _extSunShadowsDrawPatch;
    private static volatile bool _extThingOverlaysPatch;
    private static volatile bool _extPawnDrawGuiOverlayPatch;
    private static volatile bool _extDrawThingLabelPatch;
    private static volatile bool _extAlertRecalculatePatch;
    private static volatile bool _extBreakRiskAlertPatch;
    private static volatile bool _extOffMapPawnsFinderPatch;
    private static volatile bool _extAlertThoughtAffectedPatch;
    private static volatile bool _extAlertFireInHomePatch;

    internal static bool HasExternalSilhouetteDrawPatch => _extSilhouetteDrawPatch;
    internal static bool HasExternalSectionDrawPatch => _extSectionDrawPatch;
    internal static bool HasExternalSectionDynamicDrawPatch => _extSectionDynamicDrawPatch;
    internal static bool HasExternalSunShadowsDrawPatch => _extSunShadowsDrawPatch;
    internal static bool HasExternalThingOverlaysPatch => _extThingOverlaysPatch;
    internal static bool HasExternalPawnDrawGuiOverlayPatch => _extPawnDrawGuiOverlayPatch;
    internal static bool HasExternalDrawThingLabelPatch => _extDrawThingLabelPatch;
    internal static bool HasExternalAlertRecalculatePatch => _extAlertRecalculatePatch;
    internal static bool HasExternalBreakRiskAlertPatch => _extBreakRiskAlertPatch;

    // Diagnostics for live regression tests & micro-benchmarks
    internal static long DiagSilhouettesDrawnFast;
    internal static long DiagFastSectionDraws;
    internal static long DiagFastDynamicSectionDraws;
    internal static long DiagFastSunShadowDraws;
    internal static long DiagFastThingOverlaysFrames;
    internal static long DiagFastPawnGuiOverlayDraws;

    // =========================================================================
    // Subsystem 1: Zero-Boxing Silhouette Cache
    // =========================================================================
    private readonly struct FastSilhouetteKey : IEquatable<FastSilhouetteKey>
    {
        public readonly ThingDef ThingDef;
        public readonly LifeStageDef LifeStageDef;
        public readonly int GraphicIndex;
        public readonly Gender Gender;
        public readonly RotStage RotMode;

        public FastSilhouetteKey(Pawn pawn)
        {
            ThingDef = pawn.def;
            LifeStageDef = pawn.ageTracker.CurLifeStage;
            GraphicIndex = pawn.GetGraphicIndex();
            Gender = pawn.gender;
            RotMode = pawn.mutant?.rotStage ?? RotStage.Fresh;
        }

        public FastSilhouetteKey(Thing thing)
        {
            ThingDef = thing.def;
            LifeStageDef = null;
            GraphicIndex = thing.OverrideGraphicIndex ?? -1;
            Gender = Gender.None;
            RotMode = RotStage.Fresh;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(FastSilhouetteKey other)
        {
            return ReferenceEquals(ThingDef, other.ThingDef) &&
                   ReferenceEquals(LifeStageDef, other.LifeStageDef) &&
                   GraphicIndex == other.GraphicIndex &&
                   Gender == other.Gender &&
                   RotMode == other.RotMode;
        }

        public override bool Equals(object obj) => obj is FastSilhouetteKey other && Equals(other);

        public override int GetHashCode()
        {
            int seed = ThingDef != null ? ThingDef.GetHashCode() : 0;
            if (LifeStageDef != null)
            {
                seed = Gen.HashCombineInt(seed, LifeStageDef.GetHashCode());
            }
            seed = Gen.HashCombineInt(seed, GraphicIndex);
            seed = Gen.HashCombineInt(seed, (int)Gender);
            return Gen.HashCombineInt(seed, (int)RotMode);
        }
    }

    private readonly struct SilhouetteMatPair
    {
        public readonly Material East;
        public readonly Material West;

        public SilhouetteMatPair(Material east, Material west)
        {
            East = east;
            West = west;
        }
    }

    private readonly struct ColorRgbKey : IEquatable<ColorRgbKey>
    {
        public readonly int R;
        public readonly int G;
        public readonly int B;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ColorRgbKey(Color c)
        {
            R = BitConverter.SingleToInt32Bits(c.r);
            G = BitConverter.SingleToInt32Bits(c.g);
            B = BitConverter.SingleToInt32Bits(c.b);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ColorRgbKey other) => R == other.R && G == other.G && B == other.B;

        public override bool Equals(object obj) => obj is ColorRgbKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(R, G, B);
    }

    private sealed class PropBlockEntry
    {
        public readonly MaterialPropertyBlock Block = new();
        public int LastAlphaBits = int.MinValue;
    }

    private static readonly Dictionary<FastSilhouetteKey, SilhouetteMatPair> SilhouetteMatCache = new(512);
    private static readonly Dictionary<ColorRgbKey, PropBlockEntry> SilhouetteMpbCache = new(64);
    private static Func<Thing, Color> _invokeSilhouetteGetColor;
    private static Mesh _cachedUnitPlane;
    private static Mesh _cachedUnitPlaneFlip;
    private static int _lastSilAlphaFrame = -1;
    private static float _lastSilAlpha;
    private static int _lastSilAlphaBits;

    // =========================================================================
    // Subsystem 2: Per-Map Section Compact Active-Layer Cache
    // =========================================================================
    private readonly struct LayerTypeMeta
    {
        public readonly bool OverridesDrawLayer;
        public readonly bool OverridesVisible;

        public LayerTypeMeta(bool overridesDrawLayer, bool overridesVisible)
        {
            OverridesDrawLayer = overridesDrawLayer;
            OverridesVisible = overridesVisible;
        }
    }

    private sealed class SectionCacheEntry
    {
        public Section Section;
        public bool Valid;
        public SectionLayer[] ActiveLayers = Array.Empty<SectionLayer>();
        public byte[] ActiveFlags = Array.Empty<byte>();
        public int ActiveCount;
        public SectionLayer_Dynamic[] ActiveDynamic = Array.Empty<SectionLayer_Dynamic>();
        public int ActiveDynamicCount;
    }

    private sealed class MapSectionCache
    {
        public Map Map;
        public int SectionsX;
        public int SectionsZ;
        public SectionCacheEntry[] Entries;
    }

    private static readonly ConcurrentDictionary<Type, LayerTypeMeta> LayerMetaCache = new();
    private static readonly Func<Type, LayerTypeMeta> ComputeLayerMetaDelegate = ComputeLayerTypeMeta;
    private static MapSectionCache[] _mapSectionCaches = new MapSectionCache[32];
    private static readonly object CacheLock = new();

    // =========================================================================
    // Subsystem 3: Per-Map Zoom-Filtered ThingOverlays Cache + Pawn Comp Cache
    // =========================================================================
    private sealed class MapOverlayCache
    {
        public Map Map;
        public List<Thing> SourceList;
        public int SyncedVersion = -1;
        public int SyncedCount = -1;
        public Thing[] NonClosestItems = Array.Empty<Thing>();
        public int NonClosestCount;
    }

    private static readonly ConcurrentDictionary<Type, bool> CompOverridesGuiOverlayCache = new();
    private static readonly Func<Type, bool> ComputeCompOverridesGuiOverlayDelegate = ComputeCompOverridesGuiOverlay;
    private static readonly ConcurrentDictionary<Type, bool> ThingOverridesGuiOverlayCache = new();
    private static readonly Func<Type, bool> ComputeThingOverridesGuiOverlayDelegate = ComputeThingOverridesGuiOverlay;
    // Flat O(1) def.index table: 0 = unknown, 1 = no GUI overlay comps, -1 = has GUI overlay comps
    private static sbyte[] _pawnDefNoGuiOverlayComps = new sbyte[16384];
    private static MapOverlayCache[] _mapOverlayCaches = new MapOverlayCache[32];

    // Direct-mapped 4096-slot GameFont.Tiny width cache for DrawThingLabelVecPrefix (avoids GenUI.GetWidthCached cross-font pollution & per-call StripTags)
    private struct ThingLabelWidthSlot
    {
        public string Text;
        public int UiScaleBits;
        public byte EffectiveTinyFlag; // 0 = empty, 1 = TinyFontSupported:false, 2 = TinyFontSupported:true
        public float Width;
    }

    private static readonly ThingLabelWidthSlot[] ThingLabelWidthCache = new ThingLabelWidthSlot[4096];

    // =========================================================================
    // Subsystem 4: Alert Same-Tick & Single-Pass Per-Tick Caches
    // =========================================================================
    public sealed class AlertTickStamp
    {
        public int LastTick = int.MinValue;
        public int LastFrame = -10000;
        public int LastInputEpoch = -1;
        public int EligibilityEpoch;
        public byte Eligible; // 0 = unknown, 1 = eligible, 2 = ineligible
    }

    private static volatile int _guiInputEpoch = 1;

    private static readonly ConditionalWeakTable<Alert, AlertTickStamp> AlertRecalcStamps = new();
    private static readonly ConditionalWeakTable<Alert_Thought, AlertTickStamp> AlertThoughtStamps = new();
    private static readonly ConcurrentDictionary<Type, bool> AlertTypeSameTickEligibleCache = new();
    private static readonly Func<Type, bool> ComputeAlertTypeEligibleDelegate = ComputeAlertTypeSameTickEligible;
    private static volatile int _alertEligibilityEpoch = 1;

    private static readonly List<Pawn> BreakRiskExtremeList =
        AccessTools.Field(typeof(BreakRiskAlertUtility), "pawnsAtRiskExtremeResult")?.GetValue(null) as List<Pawn>;
    private static readonly List<Pawn> BreakRiskMajorList =
        AccessTools.Field(typeof(BreakRiskAlertUtility), "pawnsAtRiskMajorResult")?.GetValue(null) as List<Pawn>;
    private static readonly List<Pawn> BreakRiskMinorList =
        AccessTools.Field(typeof(BreakRiskAlertUtility), "pawnsAtRiskMinorResult")?.GetValue(null) as List<Pawn>;
    private static int _breakRiskCachedTick = int.MinValue;
    private static int _breakRiskCachedFrame = -10000;
    private static ushort _breakRiskCachedEpoch;
    private static uint _breakRiskCachedStateSig;

    // =========================================================================
    // Installation & External Patch Detection
    // =========================================================================
    public static void Install(Harmony harmony)
    {
        // Subsystem 1: SilhouetteUtility
        _miDrawSilhouetteJob = AccessTools.Method(typeof(SilhouetteUtility), nameof(SilhouetteUtility.DrawSilhouetteJob), new[] { typeof(Thing), typeof(Matrix4x4) });
        _miDrawSilhouettes = AccessTools.Method(typeof(DynamicDrawManager), "DrawSilhouettes");
        _miGetCachedSilhouetteData = AccessTools.Method(typeof(SilhouetteUtility), "GetCachedSilhouetteData", new[] { typeof(Thing) });
        _miSilhouetteGetColor = AccessTools.Method(typeof(SilhouetteUtility), "GetColor", new[] { typeof(Thing) });
        _miSilhouetteGetAlpha = AccessTools.Method(typeof(SilhouetteUtility), "GetAlpha");
        _miSilhouetteGetMpb = AccessTools.Method(typeof(SilhouetteUtility), "GetCachedMaterialPropertyBlock", new[] { typeof(Color) });
        _miShouldDrawSilhouette = AccessTools.Method(typeof(SilhouetteUtility), nameof(SilhouetteUtility.ShouldDrawSilhouette), new[] { typeof(Thing) });
        _miCanHighlightAny = AccessTools.Method(typeof(SilhouetteUtility), nameof(SilhouetteUtility.CanHighlightAny));
        _miAdjustScale = AccessTools.Method(typeof(SilhouetteUtility), nameof(SilhouetteUtility.AdjustScale), new[] { typeof(float) });
        _miDrawGuiSilhouette = AccessTools.Method(typeof(SilhouetteUtility), nameof(SilhouetteUtility.DrawGUISilhouette), new[] { typeof(Thing) });
        _miShouldDrawPawnDotSilhouette = AccessTools.Method(typeof(SilhouetteUtility), "ShouldDrawPawnDotSilhouette", new[] { typeof(Thing) });

        if (_miSilhouetteGetColor != null)
        {
            _invokeSilhouetteGetColor = _miSilhouetteGetColor.CreateDelegate<Func<Thing, Color>>();
        }
        if (_miDrawSilhouetteJob != null)
        {
            harmony.Patch(_miDrawSilhouetteJob, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(DrawSilhouetteJobPrefix)) { priority = Priority.Last });
        }
        MethodInfo miNotifySilDirty = AccessTools.Method(typeof(SilhouetteUtility), nameof(SilhouetteUtility.NotifyGraphicDirty), new[] { typeof(Thing) });
        if (miNotifySilDirty != null)
        {
            harmony.Patch(miNotifySilDirty, postfix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(OnSilhouetteGraphicDirtyPostfix)));
        }

        // Subsystem 2: Section.DrawSection / DrawDynamicSections / SectionLayer_SunShadows.DrawLayer
        _miSectionDrawSection = AccessTools.Method(typeof(Section), nameof(Section.DrawSection));
        _miSectionDrawDynamicSections = AccessTools.Method(typeof(Section), nameof(Section.DrawDynamicSections), new[] { typeof(CellRect) });
        _miMapDrawLayerDrawLayer = AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer));
        _miMapDrawLayerVisible = AccessTools.PropertyGetter(typeof(MapDrawLayer), nameof(MapDrawLayer.Visible));
        _miSectionDynamicShouldDraw = AccessTools.Method(typeof(SectionLayer_Dynamic), nameof(SectionLayer_Dynamic.ShouldDrawDynamic), new[] { typeof(CellRect) });
        _miEdgeShadowsShouldDraw = AccessTools.Method(typeof(SectionLayer_EdgeShadows), nameof(SectionLayer_Dynamic.ShouldDrawDynamic), new[] { typeof(CellRect) });
        _sunShadowsType = AccessTools.TypeByName("Verse.SectionLayer_SunShadows");
        _miSunShadowsDrawLayer = _sunShadowsType != null ? AccessTools.Method(_sunShadowsType, nameof(MapDrawLayer.DrawLayer)) : null;
        _miSunShadowsShouldDraw = _sunShadowsType != null ? AccessTools.Method(_sunShadowsType, nameof(SectionLayer_Dynamic.ShouldDrawDynamic), new[] { typeof(CellRect) }) : null;
        _miSunShadowsVisible = _sunShadowsType != null ? AccessTools.PropertyGetter(_sunShadowsType, nameof(MapDrawLayer.Visible)) : null;
        _miSunShadowsGetBoundaryRect = _sunShadowsType != null ? AccessTools.Method(_sunShadowsType, nameof(MapDrawLayer.GetBoundaryRect)) : null;
        _miMapDrawLayerRefreshBounds = AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.RefreshSubMeshBounds));

        if (_miSectionDrawSection != null)
        {
            harmony.Patch(_miSectionDrawSection, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(SectionDrawSectionPrefix)) { priority = Priority.Last });
        }
        if (_miSectionDrawDynamicSections != null)
        {
            harmony.Patch(_miSectionDrawDynamicSections, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(SectionDrawDynamicSectionsPrefix)) { priority = Priority.Last });
        }
        if (_miSunShadowsDrawLayer != null)
        {
            harmony.Patch(_miSunShadowsDrawLayer, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(SunShadowsDrawLayerPrefix)) { priority = Priority.Last });
        }

        // Exact Section cache invalidation hooks
        PatchSectionInvalidation(harmony, nameof(Section.RegenerateAllLayers), null);
        PatchSectionInvalidation(harmony, "RegenerateDirtyLayers", null);
        PatchSectionInvalidation(harmony, nameof(Section.RegenerateSingleLayer), new[] { typeof(SectionLayer) });
        PatchSectionInvalidation(harmony, nameof(Section.Dispose), null);
        MethodInfo miTryUpdate = AccessTools.Method(typeof(Section), nameof(Section.TryUpdate), new[] { typeof(CellRect) });
        if (miTryUpdate != null)
        {
            harmony.Patch(miTryUpdate,
                prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(SectionTryUpdatePrefix)),
                postfix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(SectionTryUpdatePostfix)));
        }
        // Catch direct ((SectionLayer)section.GetLayer(t)).Regenerate() calls (e.g. Dubs Bad Hygiene) when a layer transitions subMeshes 0 -> 1
        MethodInfo miGetSubMesh = AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.GetSubMesh), new[] { typeof(Material) });
        if (miGetSubMesh != null)
        {
            harmony.Patch(miGetSubMesh, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(OnMapDrawLayerGetSubMeshPrefix)));
        }
        MethodInfo miUiRootOnGui = AccessTools.Method(typeof(UIRoot), nameof(UIRoot.UIRootOnGUI));
        if (miUiRootOnGui != null)
        {
            harmony.Patch(miUiRootOnGui, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(OnUIRootOnGUIInputTrackPrefix)) { priority = Priority.First });
        }

        // Subsystem 3: ThingOverlays.ThingOverlaysOnGUI & Pawn.DrawGUIOverlay
        _miThingOverlaysOnGui = AccessTools.Method(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI));
        _miThingDrawGuiOverlay = AccessTools.Method(typeof(Thing), nameof(Thing.DrawGUIOverlay));
        _miThingWithCompsDrawGuiOverlay = AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.DrawGUIOverlay));
        _miThingCompDrawGuiOverlay = AccessTools.Method(typeof(ThingComp), nameof(ThingComp.DrawGUIOverlay));
        _miPawnDrawGuiOverlay = AccessTools.Method(typeof(Pawn), nameof(Pawn.DrawGUIOverlay));

        if (_miThingOverlaysOnGui != null)
        {
            harmony.Patch(_miThingOverlaysOnGui, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(ThingOverlaysOnGUIPrefix)) { priority = Priority.Last });
        }
        if (_miPawnDrawGuiOverlay != null)
        {
            harmony.Patch(_miPawnDrawGuiOverlay, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(PawnDrawGUIOverlayPrefix)) { priority = Priority.Last });
        }

        _miDrawThingLabelVec = AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawThingLabel), new[] { typeof(Vector2), typeof(string), typeof(Color) });
        _miDrawThingLabelThing2 = AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawThingLabel), new[] { typeof(Thing), typeof(string) });
        _miDrawThingLabelThing3 = AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawThingLabel), new[] { typeof(Thing), typeof(string), typeof(Color) });
        if (_miDrawThingLabelVec != null)
        {
            harmony.Patch(_miDrawThingLabelVec, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(DrawThingLabelVecPrefix)) { priority = Priority.Last });
        }

        // Subsystem 4: AlertsReadout & Heavy Vanilla Alert Accelerators
        _miAlertRecalculate = AccessTools.Method(typeof(Alert), nameof(Alert.Recalculate));
        if (_miAlertRecalculate != null)
        {
            harmony.Patch(_miAlertRecalculate,
                prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(AlertRecalculatePrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(AlertRecalculatePostfix)));
        }

        _miBreakRiskExtreme = AccessTools.PropertyGetter(typeof(BreakRiskAlertUtility), nameof(BreakRiskAlertUtility.PawnsAtRiskExtreme));
        _miBreakRiskMajor = AccessTools.PropertyGetter(typeof(BreakRiskAlertUtility), nameof(BreakRiskAlertUtility.PawnsAtRiskMajor));
        _miBreakRiskMinor = AccessTools.PropertyGetter(typeof(BreakRiskAlertUtility), nameof(BreakRiskAlertUtility.PawnsAtRiskMinor));
        _miBreakRiskLabel = AccessTools.PropertyGetter(typeof(BreakRiskAlertUtility), nameof(BreakRiskAlertUtility.AlertLabel));
        _miBreakRiskExplanation = AccessTools.PropertyGetter(typeof(BreakRiskAlertUtility), nameof(BreakRiskAlertUtility.AlertExplanation));
        _miBreakRiskClear = AccessTools.Method(typeof(BreakRiskAlertUtility), nameof(BreakRiskAlertUtility.Clear));
        _miMentalBreakExtreme = AccessTools.PropertyGetter(typeof(Verse.AI.MentalBreaker), nameof(Verse.AI.MentalBreaker.BreakExtremeIsImminent));
        _miMentalBreakMajor = AccessTools.PropertyGetter(typeof(Verse.AI.MentalBreaker), nameof(Verse.AI.MentalBreaker.BreakMajorIsImminent));
        _miMentalBreakMinor = AccessTools.PropertyGetter(typeof(Verse.AI.MentalBreaker), nameof(Verse.AI.MentalBreaker.BreakMinorIsImminent));
        _miMentalBreakThreshExtreme = AccessTools.PropertyGetter(typeof(Verse.AI.MentalBreaker), nameof(Verse.AI.MentalBreaker.BreakThresholdExtreme));
        _miMentalBreakThreshMajor = AccessTools.PropertyGetter(typeof(Verse.AI.MentalBreaker), nameof(Verse.AI.MentalBreaker.BreakThresholdMajor));
        _miMentalBreakThreshMinor = AccessTools.PropertyGetter(typeof(Verse.AI.MentalBreaker), nameof(Verse.AI.MentalBreaker.BreakThresholdMinor));
        _miMentalBreakBlocked = AccessTools.PropertyGetter(typeof(Verse.AI.MentalBreaker), nameof(Verse.AI.MentalBreaker.Blocked));
        _miMentalBreakCurMood = AccessTools.PropertyGetter(typeof(Verse.AI.MentalBreaker), nameof(Verse.AI.MentalBreaker.CurMood));
        _miPawnsFinderAliveSpawnedFreeNoSusp = AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllMapsCaravansAndTravellingTransporters_AliveSpawned_FreeColonists_NoSuspended));
        _miPawnsFinderOffMapAlive = AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllCaravansAndTravellingTransporters_Alive));
        _miPawnsFinderOffMapAliveOrDead = AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllCaravansAndTravellingTransporters_AliveOrDead));

        if (BreakRiskExtremeList != null && BreakRiskMajorList != null && BreakRiskMinorList != null)
        {
            if (_miBreakRiskExtreme != null)
                harmony.Patch(_miBreakRiskExtreme, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(BreakRiskExtremePrefix)) { priority = Priority.Last });
            if (_miBreakRiskMajor != null)
                harmony.Patch(_miBreakRiskMajor, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(BreakRiskMajorPrefix)) { priority = Priority.Last });
            if (_miBreakRiskMinor != null)
                harmony.Patch(_miBreakRiskMinor, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(BreakRiskMinorPrefix)) { priority = Priority.Last });
            if (_miBreakRiskLabel != null)
                harmony.Patch(_miBreakRiskLabel, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(BreakRiskAlertLabelPrefix)) { priority = Priority.Last });
            if (_miBreakRiskClear != null)
                harmony.Patch(_miBreakRiskClear, postfix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(OnBreakRiskClearPostfix)));
        }

        _miAlertThoughtAffectedPawns = AccessTools.PropertyGetter(typeof(Alert_Thought), "AffectedPawns");
        if (_miAlertThoughtAffectedPawns != null)
        {
            harmony.Patch(_miAlertThoughtAffectedPawns,
                prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(AlertThoughtAffectedPawnsPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(AlertThoughtAffectedPawnsPostfix)));
        }

        _miAlertFireInHomeGetReport = AccessTools.Method(typeof(Alert_FireInHomeArea), nameof(Alert_FireInHomeArea.GetReport));
        _miAlertFireInHomeGetter = AccessTools.PropertyGetter(typeof(Alert_FireInHomeArea), "FireInHomeArea");
        if (_miAlertFireInHomeGetReport != null)
        {
            harmony.Patch(_miAlertFireInHomeGetReport, prefix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(AlertFireInHomeAreaGetReportPrefix)) { priority = Priority.Last });
        }

        RefreshExternalPatchFlags();
    }

    private static void PatchSectionInvalidation(Harmony harmony, string methodName, Type[] args)
    {
        MethodInfo mi = args == null
            ? AccessTools.Method(typeof(Section), methodName)
            : AccessTools.Method(typeof(Section), methodName, args);
        if (mi != null)
        {
            harmony.Patch(mi, postfix: new HarmonyMethod(typeof(FastFrameRenderPatches), nameof(OnSectionMutatedPostfix)));
        }
    }

    public static void RefreshExternalPatchFlags()
    {
        _extSilhouetteDrawPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miDrawSilhouetteJob) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDrawSilhouettes) ||
            ModCompatibility.HasExternalHarmonyPatch(_miGetCachedSilhouetteData) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSilhouetteGetColor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSilhouetteGetAlpha) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSilhouetteGetMpb) ||
            ModCompatibility.HasExternalHarmonyPatch(_miShouldDrawSilhouette) ||
            ModCompatibility.HasExternalHarmonyPatch(_miCanHighlightAny) ||
            ModCompatibility.HasExternalHarmonyPatch(_miAdjustScale);

        _extSectionDrawPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miSectionDrawSection) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapDrawLayerDrawLayer) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapDrawLayerVisible);

        _extSectionDynamicDrawPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miSectionDrawDynamicSections) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapDrawLayerDrawLayer) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSectionDynamicShouldDraw) ||
            ModCompatibility.HasExternalHarmonyPatch(_miEdgeShadowsShouldDraw) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSunShadowsShouldDraw) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSunShadowsDrawLayer);

        _extSunShadowsDrawPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miSunShadowsDrawLayer) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSunShadowsVisible) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapDrawLayerVisible) ||
            ModCompatibility.HasExternalHarmonyPatch(_miSunShadowsGetBoundaryRect) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapDrawLayerRefreshBounds) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMapDrawLayerDrawLayer);

        _extThingOverlaysPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miThingOverlaysOnGui) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingDrawGuiOverlay) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingWithCompsDrawGuiOverlay) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingCompDrawGuiOverlay);

        _extPawnDrawGuiOverlayPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miPawnDrawGuiOverlay) ||
            ModCompatibility.HasExternalHarmonyPatch(_miThingCompDrawGuiOverlay) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDrawGuiSilhouette) ||
            ModCompatibility.HasExternalHarmonyPatch(_miShouldDrawPawnDotSilhouette) ||
            ModCompatibility.HasExternalHarmonyPatch(_miCanHighlightAny);

        _extDrawThingLabelPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miDrawThingLabelVec) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDrawThingLabelThing2) ||
            ModCompatibility.HasExternalHarmonyPatch(_miDrawThingLabelThing3);

        _extAlertRecalculatePatch = ModCompatibility.HasExternalHarmonyPatch(_miAlertRecalculate);
        AlertTypeSameTickEligibleCache.Clear();
        System.Threading.Interlocked.Increment(ref _alertEligibilityEpoch);

        _extBreakRiskAlertPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miBreakRiskExtreme) ||
            ModCompatibility.HasExternalHarmonyPatch(_miBreakRiskMajor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miBreakRiskMinor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miBreakRiskLabel) ||
            ModCompatibility.HasExternalHarmonyPatch(_miBreakRiskExplanation) ||
            ModCompatibility.HasExternalHarmonyPatch(_miBreakRiskClear) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMentalBreakExtreme) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMentalBreakMajor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMentalBreakMinor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMentalBreakThreshExtreme) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMentalBreakThreshMajor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMentalBreakThreshMinor) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMentalBreakBlocked) ||
            ModCompatibility.HasExternalHarmonyPatch(_miMentalBreakCurMood) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPawnsFinderAliveSpawnedFreeNoSusp);

        _extOffMapPawnsFinderPatch =
            ModCompatibility.HasExternalHarmonyPatch(_miPawnsFinderOffMapAlive) ||
            ModCompatibility.HasExternalHarmonyPatch(_miPawnsFinderOffMapAliveOrDead);

        _extAlertThoughtAffectedPatch = ModCompatibility.HasExternalHarmonyPatch(_miAlertThoughtAffectedPawns);

        _extAlertFireInHomePatch =
            ModCompatibility.HasExternalHarmonyPatch(_miAlertFireInHomeGetReport) ||
            ModCompatibility.HasExternalHarmonyPatch(_miAlertFireInHomeGetter);
    }

    // =========================================================================
    // Lifecycle & Memory Hygiene
    // =========================================================================
    public static void ResetAll()
    {
        lock (CacheLock)
        {
            Array.Clear(_mapSectionCaches, 0, _mapSectionCaches.Length);
            Array.Clear(_mapOverlayCaches, 0, _mapOverlayCaches.Length);
            Array.Clear(_pawnDefNoGuiOverlayComps, 0, _pawnDefNoGuiOverlayComps.Length);
        }
        SilhouetteMatCache.Clear();
        SilhouetteMpbCache.Clear();
        Array.Clear(ThingLabelWidthCache, 0, ThingLabelWidthCache.Length);
        _cachedUnitPlane = null;
        _cachedUnitPlaneFlip = null;
        _lastSilAlphaFrame = -1;
        AlertRecalcStamps.Clear();
        AlertThoughtStamps.Clear();
        _breakRiskCachedTick = int.MinValue;
        _breakRiskCachedFrame = -10000;
        _breakRiskCachedStateSig = 0u;
    }

    public static void RemoveMap(Map map)
    {
        if (map == null) return;
        lock (CacheLock)
        {
            for (int i = 0; i < _mapSectionCaches.Length; i++)
            {
                if (_mapSectionCaches[i]?.Map == map) _mapSectionCaches[i] = null;
            }
            for (int i = 0; i < _mapOverlayCaches.Length; i++)
            {
                if (_mapOverlayCaches[i]?.Map == map) _mapOverlayCaches[i] = null;
            }
            int idx = map.Index;
            if ((uint)idx < (uint)_mapSectionCaches.Length) _mapSectionCaches[idx] = null;
            if ((uint)idx < (uint)_mapOverlayCaches.Length) _mapOverlayCaches[idx] = null;
        }
    }

    public static void ReindexSurvivingMaps()
    {
        lock (CacheLock)
        {
            List<MapSectionCache> secSurvivors = null;
            int maxSecIdx = -1;
            for (int i = 0; i < _mapSectionCaches.Length; i++)
            {
                MapSectionCache sc = _mapSectionCaches[i];
                if (sc?.Map == null) continue;
                int newIdx = sc.Map.Index;
                if (newIdx >= 0)
                {
                    secSurvivors ??= new List<MapSectionCache>(4);
                    secSurvivors.Add(sc);
                    if (newIdx > maxSecIdx) maxSecIdx = newIdx;
                }
            }
            if (maxSecIdx >= _mapSectionCaches.Length)
            {
                Array.Resize(ref _mapSectionCaches, Math.Max(maxSecIdx + 16, _mapSectionCaches.Length * 2));
            }
            Array.Clear(_mapSectionCaches, 0, _mapSectionCaches.Length);
            if (secSurvivors != null)
            {
                for (int i = 0; i < secSurvivors.Count; i++)
                {
                    MapSectionCache sc = secSurvivors[i];
                    int newIdx = sc.Map.Index;
                    if ((uint)newIdx < (uint)_mapSectionCaches.Length) _mapSectionCaches[newIdx] = sc;
                }
            }

            List<MapOverlayCache> ovSurvivors = null;
            int maxOvIdx = -1;
            for (int i = 0; i < _mapOverlayCaches.Length; i++)
            {
                MapOverlayCache oc = _mapOverlayCaches[i];
                if (oc?.Map == null) continue;
                int newIdx = oc.Map.Index;
                if (newIdx >= 0)
                {
                    ovSurvivors ??= new List<MapOverlayCache>(4);
                    ovSurvivors.Add(oc);
                    if (newIdx > maxOvIdx) maxOvIdx = newIdx;
                }
            }
            if (maxOvIdx >= _mapOverlayCaches.Length)
            {
                Array.Resize(ref _mapOverlayCaches, Math.Max(maxOvIdx + 16, _mapOverlayCaches.Length * 2));
            }
            Array.Clear(_mapOverlayCaches, 0, _mapOverlayCaches.Length);
            if (ovSurvivors != null)
            {
                for (int i = 0; i < ovSurvivors.Count; i++)
                {
                    MapOverlayCache oc = ovSurvivors[i];
                    int newIdx = oc.Map.Index;
                    if ((uint)newIdx < (uint)_mapOverlayCaches.Length) _mapOverlayCaches[newIdx] = oc;
                }
            }
        }
    }

    // =========================================================================
    // SUBSYSTEM 1 IMPLEMENTATION: Zero-Boxing Silhouette Fast Path
    // =========================================================================
    internal static void DrawVisiblePawnSilhouettes(Thing[] preDraws, int preDrawCount)
    {
        if (preDrawCount <= 0) return;
        CameraDriver cam = Find.CameraDriver;
        if (cam == null) return;
        Vector3 invFov = cam.InverseFovScale;
        float silAlt = AltitudeLayer.Silhouettes.AltitudeFor();
        bool useFastDraw = !_extSilhouetteDrawPatch && _invokeSilhouetteGetColor != null;

        for (int j = 0; j < preDrawCount; j++)
        {
            if (preDraws[j] is not Pawn pawn) continue;
            if (!pawn.def.drawHighlight) continue;
            if (!SilhouetteUtility.ShouldDrawSilhouette(pawn)) continue;

            PawnRenderer renderer = pawn.Drawer?.renderer;
            Graphic silGraphic = renderer?.SilhouetteGraphic;
            if (silGraphic == null) continue;

            Vector2 ds = silGraphic.drawSize;
            Vector3 s = invFov;
            s.x *= ds.x < 2.5f ? (ds.x + SilhouetteUtility.AdjustScale(ds.x)) : ds.x;
            s.z *= ds.y < 2.5f ? (ds.y + SilhouetteUtility.AdjustScale(ds.y)) : ds.y;
            Vector3 pos = renderer.SilhouettePos;
            pos.y = silAlt;
            Matrix4x4 trs = Matrix4x4.TRS(pos, Quaternion.identity, s);

            if (useFastDraw)
            {
                DrawSilhouetteJobFast(pawn, trs);
            }
            else
            {
                SilhouetteUtility.DrawSilhouetteJob(pawn, trs);
            }
        }
    }

    public static bool DrawSilhouetteJobPrefix(Thing thing, Matrix4x4 trs)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extSilhouetteDrawPatch ||
            _invokeSilhouetteGetColor == null ||
            thing == null)
        {
            return true;
        }

        DrawSilhouetteJobFast(thing, trs);
        return false;
    }

    public static void OnSilhouetteGraphicDirtyPostfix(Thing thing)
    {
        if (thing == null || SilhouetteMatCache.Count == 0) return;
        FastSilhouetteKey key = thing is Pawn pawn ? new FastSilhouetteKey(pawn) : new FastSilhouetteKey(thing);
        SilhouetteMatCache.Remove(key);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float GetSilhouetteAlphaFast(out int alphaBits)
    {
        int curFrame = RealTime.frameCount;
        if (_lastSilAlphaFrame == curFrame)
        {
            alphaBits = _lastSilAlphaBits;
            return _lastSilAlpha;
        }
        _lastSilAlphaFrame = curFrame;
        bool isSil = Prefs.HighlightStyleMode == HighlightStyleMode.Silhouettes;
        CameraDriver cam = Find.CameraDriver;
        float t = Mathf.Clamp01(Mathf.InverseLerp(cam.config.sizeRange.max * 0.84999996f, cam.config.sizeRange.max, cam.ZoomRootSize));
        float alpha = (isSil ? 0.9f : 0.75f) * t;
        _lastSilAlpha = alpha;
        _lastSilAlphaBits = alphaBits = BitConverter.SingleToInt32Bits(alpha);
        return alpha;
    }

    internal static void DrawSilhouetteJobFast(Thing thing, Matrix4x4 trs)
    {
        if (SilhouetteMatCache.Count > 512)
        {
            SilhouetteMatCache.Clear();
        }

        FastSilhouetteKey key = thing is Pawn pawn ? new FastSilhouetteKey(pawn) : new FastSilhouetteKey(thing);
        if (!SilhouetteMatCache.TryGetValue(key, out SilhouetteMatPair pair))
        {
            Graphic srcGraphic = thing is Pawn p ? p.Drawer.renderer.SilhouetteGraphic : thing.Graphic;
            if (srcGraphic == null) return;
            Graphic colored = srcGraphic.GetColoredVersion(ShaderDatabase.Silhouette, Color.white, Color.white);
            pair = new SilhouetteMatPair(colored.MatEast, colored.MatWest);
            SilhouetteMatCache[key] = pair;
        }

        Material mat;
        Mesh mesh;
        if (thing.Rotation == Rot4.West)
        {
            mat = pair.West;
            mesh = _cachedUnitPlaneFlip ??= MeshPool.GridPlaneFlip(Vector2.one);
        }
        else
        {
            mat = pair.East;
            mesh = _cachedUnitPlane ??= MeshPool.GridPlane(Vector2.one);
        }

        Color col = _invokeSilhouetteGetColor(thing);
        float alpha = GetSilhouetteAlphaFast(out int alphaBits);
        ColorRgbKey rgbKey = new ColorRgbKey(col);
        if (!SilhouetteMpbCache.TryGetValue(rgbKey, out PropBlockEntry entry))
        {
            entry = new PropBlockEntry();
            SilhouetteMpbCache[rgbKey] = entry;
        }
        if (entry.LastAlphaBits != alphaBits)
        {
            col.a = alpha;
            entry.Block.SetColor(ShaderPropertyIDs.Color, col);
            entry.LastAlphaBits = alphaBits;
        }

        GenDraw.DrawMeshNowOrLater(mesh, trs, mat, drawNow: false, entry.Block);
        DiagSilhouettesDrawnFast++;
    }

    // =========================================================================
    // SUBSYSTEM 2 IMPLEMENTATION: Section Active-Layer Cache & SunShadows Skip
    // =========================================================================
    private static LayerTypeMeta ComputeLayerTypeMeta(Type type)
    {
        try
        {
            MethodInfo mDraw = type.GetMethod(nameof(MapDrawLayer.DrawLayer), BindingFlags.Instance | BindingFlags.Public);
            bool overridesDraw = mDraw == null || mDraw.DeclaringType != typeof(MapDrawLayer);
            PropertyInfo pVis = type.GetProperty(nameof(MapDrawLayer.Visible), BindingFlags.Instance | BindingFlags.Public);
            bool overridesVis = pVis?.GetMethod == null || pVis.GetMethod.DeclaringType != typeof(MapDrawLayer);
            return new LayerTypeMeta(overridesDraw, overridesVis);
        }
        catch
        {
            return new LayerTypeMeta(true, true);
        }
    }

    private static MapSectionCache GetOrCreateMapSectionCache(Map map)
    {
        int idx = map.Index;
        if (idx < 0) return null;
        MapSectionCache[] arr = _mapSectionCaches;
        if ((uint)idx < (uint)arr.Length)
        {
            MapSectionCache existing = arr[idx];
            if (existing != null && existing.Map == map)
            {
                return existing;
            }
        }

        lock (CacheLock)
        {
            if (idx >= _mapSectionCaches.Length)
            {
                Array.Resize(ref _mapSectionCaches, Math.Max(idx + 16, _mapSectionCaches.Length * 2));
            }
            MapSectionCache existing = _mapSectionCaches[idx];
            if (existing != null && existing.Map == map) return existing;

            int sx = Mathf.CeilToInt(map.Size.x / 17f);
            int sz = Mathf.CeilToInt(map.Size.z / 17f);
            var created = new MapSectionCache
            {
                Map = map,
                SectionsX = sx,
                SectionsZ = sz,
                Entries = new SectionCacheEntry[sx * sz]
            };
            _mapSectionCaches[idx] = created;
            return created;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SectionCacheEntry TryGetSectionEntry(Section section)
    {
        Map map = section.map;
        if (map == null) return null;
        MapSectionCache mc = GetOrCreateMapSectionCache(map);
        if (mc == null) return null;
        int sx = section.botLeft.x / 17;
        int sz = section.botLeft.z / 17;
        if ((uint)sx >= (uint)mc.SectionsX || (uint)sz >= (uint)mc.SectionsZ) return null;
        int flat = sz * mc.SectionsX + sx;
        SectionCacheEntry entry = mc.Entries[flat];
        if (entry == null || !ReferenceEquals(entry.Section, section))
        {
            entry = new SectionCacheEntry { Section = section };
            mc.Entries[flat] = entry;
        }
        return entry;
    }

    private static void InvalidateSection(Section section)
    {
        if (section == null) return;
        Map map = section.map;
        if (map == null) return;
        int idx = map.Index;
        MapSectionCache[] arr = _mapSectionCaches;
        if ((uint)idx >= (uint)arr.Length) return;
        MapSectionCache mc = arr[idx];
        if (mc == null || mc.Map != map) return;
        int sx = section.botLeft.x / 17;
        int sz = section.botLeft.z / 17;
        if ((uint)sx >= (uint)mc.SectionsX || (uint)sz >= (uint)mc.SectionsZ) return;
        SectionCacheEntry entry = mc.Entries[sz * mc.SectionsX + sx];
        if (entry != null)
        {
            entry.Valid = false;
        }
    }

    public static void OnSectionMutatedPostfix(Section __instance) => InvalidateSection(__instance);

    public static void SectionTryUpdatePrefix(Section __instance, out bool __state)
    {
        __state = __instance != null && __instance.dirtyFlags != 0UL;
    }

    public static void SectionTryUpdatePostfix(Section __instance, bool __state)
    {
        if (__state) InvalidateSection(__instance);
    }

    public static void OnMapDrawLayerGetSubMeshPrefix(MapDrawLayer __instance)
    {
        if (__instance is SectionLayer sl && sl.subMeshes.Count == 0)
        {
            Section sec = SectionLayerSection(sl);
            if (sec != null) InvalidateSection(sec);
        }
    }

    public static void OnUIRootOnGUIInputTrackPrefix()
    {
        Event ev = Event.current;
        if (ev != null)
        {
            EventType et = ev.rawType;
            if (et == EventType.MouseDown || et == EventType.MouseUp || et == EventType.KeyDown || et == EventType.KeyUp)
            {
                _guiInputEpoch++;
            }
        }
    }

    private static void RebuildSectionEntry(Section section, SectionCacheEntry entry)
    {
        List<SectionLayer> layers = SectionLayers(section);
        int count = layers.Count;
        if (entry.ActiveLayers.Length < count)
        {
            entry.ActiveLayers = new SectionLayer[count];
            entry.ActiveFlags = new byte[count];
        }
        int activeCount = 0;
        for (int i = 0; i < count; i++)
        {
            SectionLayer layer = layers[i];
            if (layer == null) continue;
            LayerTypeMeta meta = LayerMetaCache.GetOrAdd(layer.GetType(), ComputeLayerMetaDelegate);
            if (meta.OverridesDrawLayer || layer.subMeshes.Count > 0)
            {
                entry.ActiveLayers[activeCount] = layer;
                entry.ActiveFlags[activeCount] = (byte)((meta.OverridesDrawLayer ? 1 : 0) | (meta.OverridesVisible ? 2 : 0));
                activeCount++;
            }
        }
        if (activeCount < entry.ActiveCount)
        {
            Array.Clear(entry.ActiveLayers, activeCount, entry.ActiveCount - activeCount);
        }
        entry.ActiveCount = activeCount;

        List<SectionLayer_Dynamic> dynList = SectionDynamic(section);
        int dynCount = dynList.Count;
        if (entry.ActiveDynamic.Length < dynCount)
        {
            entry.ActiveDynamic = new SectionLayer_Dynamic[dynCount];
        }
        int activeDynCount = 0;
        for (int i = 0; i < dynCount; i++)
        {
            SectionLayer_Dynamic dyn = dynList[i];
            if (dyn == null) continue;
            if (_sunShadowsType != null && ReferenceEquals(dyn.GetType(), _sunShadowsType))
            {
                // SunShadows only draws when it has at least one finalized submesh
                List<LayerSubMesh> sm = dyn.subMeshes;
                bool hasFinalized = false;
                for (int s = 0; s < sm.Count; s++)
                {
                    if (sm[s].finalized) { hasFinalized = true; break; }
                }
                if (hasFinalized)
                {
                    entry.ActiveDynamic[activeDynCount++] = dyn;
                }
            }
            else
            {
                LayerTypeMeta meta = LayerMetaCache.GetOrAdd(dyn.GetType(), ComputeLayerMetaDelegate);
                if (meta.OverridesDrawLayer || dyn.subMeshes.Count > 0)
                {
                    entry.ActiveDynamic[activeDynCount++] = dyn;
                }
            }
        }
        if (activeDynCount < entry.ActiveDynamicCount)
        {
            Array.Clear(entry.ActiveDynamic, activeDynCount, entry.ActiveDynamicCount - activeDynCount);
        }
        entry.ActiveDynamicCount = activeDynCount;
        entry.Valid = true;
    }

    public static bool SectionDrawSectionPrefix(Section __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extSectionDrawPatch ||
            DebugViewSettings.drawSectionEdges ||
            __instance == null ||
            SectionAnyLayerDirty(__instance))
        {
            return true;
        }

        SectionCacheEntry entry = TryGetSectionEntry(__instance);
        if (entry == null) return true;
        if (!entry.Valid)
        {
            RebuildSectionEntry(__instance, entry);
        }

        SectionLayer[] active = entry.ActiveLayers;
        byte[] flags = entry.ActiveFlags;
        int n = entry.ActiveCount;
        for (int i = 0; i < n; i++)
        {
            SectionLayer layer = active[i];
            byte f = flags[i];
            if ((f & 1) != 0)
            {
                layer.DrawLayer();
            }
            else if ((f & 2) == 0 || layer.Visible)
            {
                List<LayerSubMesh> subs = layer.subMeshes;
                int sc = subs.Count;
                for (int s = 0; s < sc; s++)
                {
                    LayerSubMesh sub = subs[s];
                    if (sub.finalized && !sub.disabled)
                    {
                        Graphics.DrawMesh(sub.mesh, Matrix4x4.identity, sub.material, sub.renderLayer);
                    }
                }
            }
        }

        DiagFastSectionDraws++;
        return false;
    }

    public static bool SectionDrawDynamicSectionsPrefix(Section __instance, CellRect view)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extSectionDynamicDrawPatch ||
            __instance == null)
        {
            return true;
        }

        SectionCacheEntry entry = TryGetSectionEntry(__instance);
        if (entry == null) return true;
        if (!entry.Valid)
        {
            RebuildSectionEntry(__instance, entry);
        }

        SectionLayer_Dynamic[] dyn = entry.ActiveDynamic;
        int n = entry.ActiveDynamicCount;
        for (int i = 0; i < n; i++)
        {
            SectionLayer_Dynamic d = dyn[i];
            if (d.ShouldDrawDynamic(view))
            {
                d.DrawLayer();
            }
        }

        DiagFastDynamicSectionDraws++;
        return false;
    }

    public static bool SunShadowsDrawLayerPrefix(SectionLayer_Dynamic __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extSunShadowsDrawPatch ||
            __instance == null)
        {
            return true;
        }

        if (!DebugViewSettings.drawShadows || MapDrawLayerMap(__instance)?.Biome?.disableShadows == true)
        {
            return false;
        }

        List<LayerSubMesh> subs = __instance.subMeshes;
        int count = subs.Count;
        for (int i = 0; i < count; i++)
        {
            LayerSubMesh sub = subs[i];
            if (sub.finalized && !sub.disabled)
            {
                Graphics.DrawMesh(sub.mesh, Matrix4x4.identity, sub.material, sub.renderLayer);
            }
        }

        DiagFastSunShadowDraws++;
        return false;
    }

    // =========================================================================
    // SUBSYSTEM 3 IMPLEMENTATION: ThingOverlays Zoom Filter & Pawn Comp Skip
    // =========================================================================
    private static bool ComputeCompOverridesGuiOverlay(Type type)
    {
        try
        {
            MethodInfo m = type.GetMethod(nameof(ThingComp.DrawGUIOverlay), BindingFlags.Instance | BindingFlags.Public);
            return m == null || m.DeclaringType != typeof(ThingComp);
        }
        catch
        {
            return true;
        }
    }

    private static bool ComputeThingOverridesGuiOverlay(Type type)
    {
        try
        {
            MethodInfo m = type.GetMethod(nameof(Thing.DrawGUIOverlay), BindingFlags.Instance | BindingFlags.Public);
            if (m == null) return true;
            Type decl = m.DeclaringType;
            return decl != typeof(Thing) && decl != typeof(ThingWithComps);
        }
        catch
        {
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsClosestZoomOnlyGuiOverlay(Thing t)
    {
        if (t == null) return false;
        Type type = t.GetType();
        if (ReferenceEquals(type, typeof(Thing)))
        {
            return true;
        }
        if (t is Pawn)
        {
            return false;
        }
        if (!ReferenceEquals(type, typeof(ThingWithComps)) &&
            ThingOverridesGuiOverlayCache.GetOrAdd(type, ComputeThingOverridesGuiOverlayDelegate))
        {
            return false;
        }
        if (t is ThingWithComps twc)
        {
            List<ThingComp> comps = twc.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    ThingComp c = comps[i];
                    if (c != null && CompOverridesGuiOverlayCache.GetOrAdd(c.GetType(), ComputeCompOverridesGuiOverlayDelegate))
                    {
                        return false;
                    }
                }
            }
        }
        return true;
    }

    private static MapOverlayCache GetOrCreateMapOverlayCache(Map map)
    {
        int idx = map.Index;
        if (idx < 0) return null;
        MapOverlayCache[] arr = _mapOverlayCaches;
        if ((uint)idx < (uint)arr.Length)
        {
            MapOverlayCache existing = arr[idx];
            if (existing != null && existing.Map == map) return existing;
        }

        lock (CacheLock)
        {
            if (idx >= _mapOverlayCaches.Length)
            {
                Array.Resize(ref _mapOverlayCaches, Math.Max(idx + 16, _mapOverlayCaches.Length * 2));
            }
            MapOverlayCache existing = _mapOverlayCaches[idx];
            if (existing != null && existing.Map == map) return existing;

            var created = new MapOverlayCache { Map = map };
            _mapOverlayCaches[idx] = created;
            return created;
        }
    }

    private static void EnsureOverlayCacheSynced(MapOverlayCache cache, List<Thing> all)
    {
        int ver = FieldAccess.ThingListVersion(all);
        int cnt = all.Count;
        if (ReferenceEquals(cache.SourceList, all) &&
            cache.SyncedVersion == ver &&
            cache.SyncedCount == cnt)
        {
            return;
        }

        if (cache.NonClosestItems.Length < cnt)
        {
            cache.NonClosestItems = new Thing[Math.Max(cnt, 256)];
        }

        ReadOnlySpan<Thing> span = CollectionsMarshal.AsSpan(all);
        int outCount = 0;
        for (int i = 0; i < span.Length; i++)
        {
            Thing t = span[i];
            if (t != null && !IsClosestZoomOnlyGuiOverlay(t))
            {
                cache.NonClosestItems[outCount++] = t;
            }
        }
        if (outCount < cache.NonClosestCount)
        {
            Array.Clear(cache.NonClosestItems, outCount, cache.NonClosestCount - outCount);
        }
        cache.NonClosestCount = outCount;
        cache.SourceList = all;
        cache.SyncedVersion = ver;
        cache.SyncedCount = cnt;
    }

    public static bool ThingOverlaysOnGUIPrefix()
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extThingOverlaysPatch)
        {
            return true;
        }

        if (Event.current == null || Event.current.type != EventType.Repaint)
        {
            return false;
        }

        Map map = Find.CurrentMap;
        CameraDriver cam = Find.CameraDriver;
        if (map == null || cam == null)
        {
            return false;
        }

        List<Thing> list = map.listerThings.ThingsInGroup(ThingRequestGroup.HasGUIOverlay);
        int totalCount = list.Count;
        if (totalCount == 0)
        {
            DiagFastThingOverlaysFrames++;
            return false;
        }

        CellRect viewRect = cam.CurrentViewRect;
        int minX = viewRect.minX;
        int maxX = viewRect.maxX;
        int minZ = viewRect.minZ;
        int maxZ = viewRect.maxZ;
        CellIndices indices = map.cellIndices;
        int mapX = indices.SizeX;
        int mapZ = indices.SizeZ;
        NativeBitArray fogGrid = FieldAccess.FogGridBits(map.fogGrid);
        bool fogCreated = fogGrid.IsCreated;

        if (cam.CurrentZoom != CameraZoomRange.Closest)
        {
            MapOverlayCache cache = GetOrCreateMapOverlayCache(map);
            if (cache == null) return true;
            EnsureOverlayCacheSynced(cache, list);

            Thing[] items = cache.NonClosestItems;
            int n = cache.NonClosestCount;
            for (int i = 0; i < n; i++)
            {
                Thing thing = items[i];
                if (thing == null || !thing.Spawned) continue;
                IntVec3 pos = thing.Position;
                if (pos.x < minX || pos.x > maxX || pos.z < minZ || pos.z > maxZ) continue;
                if (fogCreated && (uint)pos.x < (uint)mapX && (uint)pos.z < (uint)mapZ && fogGrid.IsSet(pos.z * mapX + pos.x)) continue;
                try
                {
                    thing.DrawGUIOverlay();
                }
                catch (Exception ex)
                {
                    Log.Error("Exception drawing ThingOverlay for " + thing?.ToString() + ": " + ex);
                }
            }
        }
        else
        {
            for (int i = 0; i < list.Count; i++)
            {
                Thing thing = list[i];
                if (thing == null || !thing.Spawned) continue;
                IntVec3 pos = thing.Position;
                if (pos.x < minX || pos.x > maxX || pos.z < minZ || pos.z > maxZ) continue;
                if (fogCreated && (uint)pos.x < (uint)mapX && (uint)pos.z < (uint)mapZ && fogGrid.IsSet(pos.z * mapX + pos.x)) continue;
                try
                {
                    thing.DrawGUIOverlay();
                }
                catch (Exception ex)
                {
                    Log.Error("Exception drawing ThingOverlay for " + thing?.ToString() + ": " + ex);
                }
            }
        }

        DiagFastThingOverlaysFrames++;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DoesPawnDefHaveNoGuiOverlayComps(ThingDef def)
    {
        ushort idx = def.index;
        sbyte[] arr = _pawnDefNoGuiOverlayComps;
        if ((uint)idx < (uint)arr.Length)
        {
            sbyte cached = arr[idx];
            if (cached != 0)
            {
                return cached > 0;
            }
        }
        return ComputePawnDefNoGuiOverlayCompsSlow(def, idx);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ComputePawnDefNoGuiOverlayCompsSlow(ThingDef def, ushort idx)
    {
        bool noGui = true;
        List<CompProperties> props = def.comps;
        if (props != null)
        {
            for (int i = 0; i < props.Count; i++)
            {
                Type ct = props[i]?.compClass;
                if (ct == null || CompOverridesGuiOverlayCache.GetOrAdd(ct, ComputeCompOverridesGuiOverlayDelegate))
                {
                    noGui = false;
                    break;
                }
            }
        }
        if (idx != ushort.MaxValue)
        {
            lock (CacheLock)
            {
                if (idx >= _pawnDefNoGuiOverlayComps.Length)
                {
                    int newLen = Math.Max((int)idx + 1024, _pawnDefNoGuiOverlayComps.Length * 2);
                    if (newLen > ushort.MaxValue) newLen = ushort.MaxValue;
                    var bigger = new sbyte[newLen];
                    Array.Copy(_pawnDefNoGuiOverlayComps, bigger, _pawnDefNoGuiOverlayComps.Length);
                    System.Threading.Volatile.Write(ref _pawnDefNoGuiOverlayComps, bigger);
                }
                _pawnDefNoGuiOverlayComps[idx] = (sbyte)(noGui ? 1 : -1);
            }
        }
        return noGui;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float MeasureThingLabelTinyWidthFast(string text, bool tinySupported)
    {
        byte effTinyFlag = tinySupported ? (byte)2 : (byte)1;
        int uiScaleBits = BitConverter.SingleToInt32Bits(Prefs.UIScale);
        int slotIdx = (int)(((uint)text.GetHashCode() * 2654435761u) >> 20) & 4095;
        ref ThingLabelWidthSlot wSlot = ref ThingLabelWidthCache[slotIdx];
        if (wSlot.EffectiveTinyFlag == effTinyFlag &&
            wSlot.UiScaleBits == uiScaleBits &&
            string.Equals(wSlot.Text, text, StringComparison.Ordinal))
        {
            return wSlot.Width;
        }
        float w = Text.CalcSize(text).x;
        wSlot.Text = text;
        wSlot.UiScaleBits = uiScaleBits;
        wSlot.EffectiveTinyFlag = effTinyFlag;
        wSlot.Width = w;
        return w;
    }

    public static bool DrawThingLabelVecPrefix(Vector2 screenPos, string text, Color textColor)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            _extDrawThingLabelPatch ||
            text == null)
        {
            return true;
        }

        Text.Font = GameFont.Tiny;
        bool tinySupported = Text.TinyFontSupported;
        float x = MeasureThingLabelTinyWidthFast(text, tinySupported);
        float extra = tinySupported ? 4f : 6f;
        float height = tinySupported ? 12f : 16f;
        GUI.DrawTexture(new Rect(screenPos.x - x * 0.5f - extra, screenPos.y, x + extra * 2f, height), TexUI.GrayTextBG);
        GUI.color = textColor;
        Text.Anchor = TextAnchor.UpperCenter;
        Widgets.Label(new Rect(screenPos.x - x * 0.5f, screenPos.y - 3f, x, 999f), text);
        GUI.color = Color.white;
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
        return false;
    }

    public static bool PawnDrawGUIOverlayPrefix(Pawn __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _extPawnDrawGuiOverlayPatch ||
            __instance == null)
        {
            return true;
        }

        __instance.Drawer.ui.DrawPawnGUIOverlay();

        List<ThingComp> comps = __instance.AllComps;
        int compCount = comps.Count;
        if (compCount > 0)
        {
            ThingDef def = __instance.def;
            bool skipAllComps = false;
            // Only trust def.comps cache if AllComps has never been mutated (no in-place replacement/remove/insert) after InitializeComps()
            if (def != null && def.comps != null && compCount == def.comps.Count && FieldAccess.ThingCompListVersion(comps) == compCount)
            {
                skipAllComps = DoesPawnDefHaveNoGuiOverlayComps(def);
            }

            if (!skipAllComps)
            {
                for (int i = 0; i < compCount; i++)
                {
                    ThingComp c = comps[i];
                    if (c != null && CompOverridesGuiOverlayCache.GetOrAdd(c.GetType(), ComputeCompOverridesGuiOverlayDelegate))
                    {
                        c.DrawGUIOverlay();
                    }
                }
            }
        }

        if (Prefs.HighlightStyleMode == HighlightStyleMode.Dots && SilhouetteUtility.CanHighlightAny())
        {
            SilhouetteUtility.DrawGUISilhouette(__instance);
        }

        if (DebugViewSettings.drawPatherState)
        {
            __instance.pather.DrawDebugGUI();
        }

        DiagFastPawnGuiOverlayDraws++;
        return false;
    }

    // =========================================================================
    // SUBSYSTEM 4 IMPLEMENTATION: Heavy Vanilla Alert Accelerators
    // =========================================================================
    private static bool ComputeAlertTypeSameTickEligible(Type t)
    {
        try
        {
            if (t == null ||
                t.Assembly != typeof(Alert).Assembly ||
                typeof(Alert_Critical).IsAssignableFrom(t) ||
                typeof(Alert_Custom).IsAssignableFrom(t))
            {
                return false;
            }
            MethodInfo miReport = t.GetMethod(nameof(Alert.GetReport), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (miReport == null || ModCompatibility.HasExternalHarmonyPatch(miReport))
            {
                return false;
            }
            MethodInfo miLabel = t.GetMethod(nameof(Alert.GetLabel), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (miLabel != null && ModCompatibility.HasExternalHarmonyPatch(miLabel))
            {
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool AlertRecalculatePrefix(Alert __instance, out AlertTickStamp __state)
    {
        __state = null;
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            _extAlertRecalculatePatch ||
            __instance == null ||
            __instance is Alert_Critical)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }
        AlertTickStamp stamp = AlertRecalcStamps.GetOrCreateValue(__instance);
        int eligEpoch = _alertEligibilityEpoch;
        byte elig = stamp.EligibilityEpoch == eligEpoch ? stamp.Eligible : (byte)0;
        if (elig == 0)
        {
            elig = AlertTypeSameTickEligibleCache.GetOrAdd(__instance.GetType(), ComputeAlertTypeEligibleDelegate) ? (byte)1 : (byte)2;
            stamp.Eligible = elig;
            stamp.EligibilityEpoch = eligEpoch;
        }
        if (elig != 1)
        {
            return true;
        }

        int curFrame = RealTime.frameCount;
        int inputEpoch = _guiInputEpoch;
        if (stamp.LastTick == ticksGame &&
            stamp.LastInputEpoch == inputEpoch &&
            (!Find.TickManager.Paused || stamp.LastFrame == curFrame))
        {
            return false;
        }

        __state = stamp;
        return true;
    }

    public static void AlertRecalculatePostfix(AlertTickStamp __state)
    {
        if (__state != null && FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            __state.LastTick = ticksGame;
            __state.LastFrame = RealTime.frameCount;
            __state.LastInputEpoch = _guiInputEpoch;
        }
    }

    public static void OnBreakRiskClearPostfix()
    {
        _breakRiskCachedTick = int.MinValue;
        _breakRiskCachedFrame = -10000;
        _breakRiskCachedStateSig = 0u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ComputeFastColonistMoodSignature()
    {
        uint sig = 2166136261u;
        List<Map> maps = Find.Maps;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                List<Pawn> cols = maps[m]?.mapPawns?.FreeColonistsSpawned;
                if (cols == null) continue;
                ReadOnlySpan<Pawn> span = CollectionsMarshal.AsSpan(cols);
                sig = (sig ^ (uint)span.Length) * 16777619u;
                for (int i = 0; i < span.Length; i++)
                {
                    Pawn p = span[i];
                    if (p == null) continue;
                    int moodBits = p.needs?.mood != null ? BitConverter.SingleToInt32Bits(p.needs.mood.CurLevel) : -1;
                    bool mbBlocked = p.mindState?.mentalBreaker != null && p.mindState.mentalBreaker.Blocked;
                    uint pBits = (uint)moodBits ^
                                 (uint)p.thingIDNumber ^
                                 ((uint)FastStatCache.GetThingVersion(p) * 2654435761u) ^
                                 (p.Downed ? 0x55AA55AAu : 0u) ^
                                 (mbBlocked ? 0x33CC33CCu : 0u) ^
                                 (p.MentalStateDef != null ? (uint)p.MentalStateDef.shortHash : 0u);
                    sig = (sig ^ pBits) * 16777619u;
                }
            }
        }
        RimWorld.Planet.WorldObjectsHolder worldObjs = Current.Game?.World?.worldObjects;
        int caravansCount = worldObjs?.CaravansCount ?? 0;
        int transportersCount = worldObjs?.TravellingTransporters?.Count ?? 0;
        bool hasGravship = Current.Game?.Gravship != null;
        bool checkOffMap = caravansCount > 0 || transportersCount > 0 || hasGravship ||
                           (_extOffMapPawnsFinderPatch && (worldObjs?.AllWorldObjects?.Count ?? 0) > 0);
        sig = (sig ^ (uint)caravansCount ^ ((uint)transportersCount << 16) ^ (hasGravship ? 0x9E3779B9u : 0u)) * 16777619u;
        if (checkOffMap)
        {
            List<Pawn> offMapAlive = PawnsFinder.AllCaravansAndTravellingTransporters_Alive;
            ReadOnlySpan<Pawn> offSpan = CollectionsMarshal.AsSpan(offMapAlive);
            sig = (sig ^ (uint)offSpan.Length) * 16777619u;
            for (int i = 0; i < offSpan.Length; i++)
            {
                Pawn p = offSpan[i];
                if (p == null || !p.IsFreeColonist || p.Suspended) continue;
                int moodBits = p.needs?.mood != null ? BitConverter.SingleToInt32Bits(p.needs.mood.CurLevel) : -1;
                bool mbBlocked = p.mindState?.mentalBreaker != null && p.mindState.mentalBreaker.Blocked;
                uint pBits = (uint)moodBits ^
                             (uint)p.thingIDNumber ^
                             ((uint)FastStatCache.GetThingVersion(p) * 2654435761u) ^
                             (p.Downed ? 0x55AA55AAu : 0u) ^
                             (mbBlocked ? 0x33CC33CCu : 0u) ^
                             (p.MentalStateDef != null ? (uint)p.MentalStateDef.shortHash : 0u);
                sig = (sig ^ pBits) * 16777619u;
            }
        }
        return sig;
    }

    private static void EnsureBreakRiskComputed(int ticksGame, out List<Pawn> extreme, out List<Pawn> major, out List<Pawn> minor)
    {
        extreme = BreakRiskExtremeList;
        major = BreakRiskMajorList;
        minor = BreakRiskMinorList;

        ushort epoch = FastStatCache.GlobalEpoch;
        int curFrame = RealTime.frameCount;
        uint stateSig = ComputeFastColonistMoodSignature();
        if (_breakRiskCachedTick == ticksGame &&
            _breakRiskCachedEpoch == epoch &&
            _breakRiskCachedStateSig == stateSig &&
            (!Find.TickManager.Paused || _breakRiskCachedFrame == curFrame))
        {
            return;
        }

        extreme.Clear();
        major.Clear();
        minor.Clear();

        List<Pawn> colonists = PawnsFinder.AllMapsCaravansAndTravellingTransporters_AliveSpawned_FreeColonists_NoSuspended;
        ReadOnlySpan<Pawn> span = CollectionsMarshal.AsSpan(colonists);
        for (int i = 0; i < span.Length; i++)
        {
            Pawn item = span[i];
            if (item == null || item.Downed || item.MentalStateDef != null) continue;
            Verse.AI.MentalBreaker mb = item.mindState?.mentalBreaker;
            if (mb == null) continue;

            float mood = mb.CurMood;
            float threshMinor = mb.BreakThresholdMinor;
            if (mood >= threshMinor && threshMinor >= 0f)
            {
                continue;
            }
            if (mb.Blocked)
            {
                continue;
            }
            if (mood < threshMinor * (1f / 7f))
            {
                extreme.Add(item);
            }
            else if (mood < threshMinor * 0.5714286f)
            {
                major.Add(item);
            }
            else if (mood < threshMinor)
            {
                minor.Add(item);
            }
        }

        _breakRiskCachedTick = ticksGame;
        _breakRiskCachedFrame = curFrame;
        _breakRiskCachedEpoch = epoch;
        _breakRiskCachedStateSig = stateSig;
    }

    public static bool BreakRiskExtremePrefix(ref List<Pawn> __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableFrameOptimizations || _extBreakRiskAlertPatch)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }
        EnsureBreakRiskComputed(ticksGame, out List<Pawn> extreme, out _, out _);
        __result = extreme;
        return false;
    }

    public static bool BreakRiskMajorPrefix(ref List<Pawn> __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableFrameOptimizations || _extBreakRiskAlertPatch)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }
        EnsureBreakRiskComputed(ticksGame, out _, out List<Pawn> major, out _);
        __result = major;
        return false;
    }

    public static bool BreakRiskMinorPrefix(ref List<Pawn> __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableFrameOptimizations || _extBreakRiskAlertPatch)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }
        EnsureBreakRiskComputed(ticksGame, out _, out _, out List<Pawn> minor);
        __result = minor;
        return false;
    }

    public static bool BreakRiskAlertLabelPrefix(ref string __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableFrameOptimizations || _extBreakRiskAlertPatch)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }
        EnsureBreakRiskComputed(ticksGame, out List<Pawn> extreme, out List<Pawn> major, out List<Pawn> minor);
        int num = extreme.Count;
        string text;
        if (num > 0)
        {
            text = "BreakRiskExtreme".Translate();
        }
        else
        {
            num = major.Count;
            if (num > 0)
            {
                text = "BreakRiskMajor".Translate();
            }
            else
            {
                num = minor.Count;
                text = "BreakRiskMinor".Translate();
            }
        }
        if (num > 1)
        {
            text = text + " x" + num.ToStringCached();
        }
        __result = text;
        return false;
    }

    public static bool AlertThoughtAffectedPawnsPrefix(Alert_Thought __instance, ref List<Pawn> __result, out AlertTickStamp __state)
    {
        __state = null;
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            _extAlertThoughtAffectedPatch ||
            __instance == null)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }

        AlertTickStamp stamp = AlertThoughtStamps.GetOrCreateValue(__instance);
        int curFrame = RealTime.frameCount;
        int inputEpoch = _guiInputEpoch;
        if (stamp.LastTick == ticksGame &&
            stamp.LastInputEpoch == inputEpoch &&
            (!Find.TickManager.Paused || stamp.LastFrame == curFrame))
        {
            __result = AlertThoughtAffectedResult(__instance);
            return false;
        }

        __state = stamp;
        return true;
    }

    public static void AlertThoughtAffectedPawnsPostfix(AlertTickStamp __state)
    {
        if (__state != null && FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            __state.LastTick = ticksGame;
            __state.LastFrame = RealTime.frameCount;
            __state.LastInputEpoch = _guiInputEpoch;
        }
    }

    public static bool AlertFireInHomeAreaGetReportPrefix(ref AlertReport __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            !RimTurboMod.Settings.enableFrameOptimizations ||
            _extAlertFireInHomePatch)
        {
            return true;
        }
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            return true;
        }
        List<Map> maps = Find.Maps;
        if (maps == null)
        {
            return true;
        }
        for (int i = 0; i < maps.Count; i++)
        {
            Map map = maps[i];
            if (map == null) continue;
            MapSpatialCache.MapData md = MapSpatialCache.GetOrCreate(map);
            if (md == null || md.PreparedTick != ticksGame || md.FireCountDirty || md.FireCount > 0)
            {
                return true;
            }
        }
        __result = AlertReport.Inactive;
        return false;
    }

    internal static int GetNonClosestOverlayCountForTest(Map map)
    {
        if (map == null) return -1;
        List<Thing> list = map.listerThings.ThingsInGroup(ThingRequestGroup.HasGUIOverlay);
        MapOverlayCache cache = GetOrCreateMapOverlayCache(map);
        if (cache == null) return -1;
        EnsureOverlayCacheSynced(cache, list);
        return cache.NonClosestCount;
    }

    internal static (int totalLayers, int activeLayers, int activeDynLayers) GetSectionLayerCountsForTest(Section section)
    {
        if (section == null) return (0, 0, 0);
        SectionCacheEntry entry = TryGetSectionEntry(section);
        if (entry == null) return (0, 0, 0);
        if (!entry.Valid) RebuildSectionEntry(section, entry);
        return (SectionLayers(section).Count, entry.ActiveCount, entry.ActiveDynamicCount);
    }

    internal static int GetSilhouetteCacheCountForTest() => SilhouetteMatCache.Count;

    internal static bool IsPawnCompFastSkipEligibleForTest(Pawn pawn)
    {
        if (pawn == null) return false;
        List<ThingComp> comps = pawn.AllComps;
        if (comps == null || pawn.def?.comps == null) return false;
        int compCount = comps.Count;
        return compCount == pawn.def.comps.Count && FieldAccess.ThingCompListVersion(comps) == compCount;
    }

    internal static (int sectionMapCount, int overlayMapCount) GetCachedMapCountsForTest()
    {
        lock (CacheLock)
        {
            int sc = 0;
            for (int i = 0; i < _mapSectionCaches.Length; i++) if (_mapSectionCaches[i] != null) sc++;
            int oc = 0;
            for (int i = 0; i < _mapOverlayCaches.Length; i++) if (_mapOverlayCaches[i] != null) oc++;
            return (sc, oc);
        }
    }
}

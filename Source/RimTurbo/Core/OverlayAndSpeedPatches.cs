using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimTurbo.Work;
using RimWorld;
using RimWorld.Planet;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Glow;

namespace RimTurbo.Core;

[StaticConstructorOnStartup]
public static class OverlayAndSpeedPatches
{
    private const int RoleCacheTtl = 300;
    private const string RimTurboHarmonyId = "rimturbo.perf17";

    private static long _lastOverlayTimestamp;
    private static int _lastOverlayTicks;
    private static int _lastOverlayFrames;
    private static float _displayTps;
    private static float _displayFps;
    private static string _cachedOverlayText;
    private static float _cachedOverlayWidth;
    private static bool _cachedOverlayOpt;
    private static bool _cachedOverlayCompact;
    private static int _cachedOverlayPawns = -1;
    private static LoadedLanguage _cachedOverlayLang;
    private static bool _overlayPointerDown;
    private static bool _overlayDragging;
    private static Vector2 _overlayPressMousePos;
    private static Vector2 _overlayDragOffset;
    private static readonly Func<string> OverlayTipGetter = BuildOverlayTooltip;
    [ThreadStatic]
    private static int _clampVisualTickRateDepth;
    internal static bool ForceOverlayInTest;
    internal static string LastRenderedOverlayText;
    internal static Vector2 LastRenderedOverlayDeviceCenter = new(-1f, -1f);

    private static MethodInfo _miDrawColonist;
    private static MethodInfo _miDrawIcons;
    private static MethodInfo _miDrawPawnLabelVec;
    private static MethodInfo _miDrawPawnLabelRect;
    private static MethodInfo _miColonistBarOnGui;
    private static MethodInfo _miWidgetsThingIcon;
    private static MethodInfo _miMapBeforeOnGui;
    private static MethodInfo _miThingOverlaysOnGui;
    private static MethodInfo _miMouseoverOnGui;
    private static MethodInfo _miGlobalControlsOnGui;
    private static MethodInfo _miDoTimespeedControls;
    private static MethodInfo _miResourceReadoutOnGui;
    private static MethodInfo _miMapGizmoOnGui;
    private static MethodInfo _miMapAfterOnGui;
    private static MethodInfo _miEnvStatsOnGui;
    private static MethodInfo _miMainButtonsOnGui;
    private static MethodInfo _miAlertsOnGui;
    private static MethodInfo _miCfgDrawPawnList;
    private static MethodInfo _miDrawDynamicThings;
    private static MethodInfo _miTickRateMultiplier;
    private static MethodInfo _miPortraitsCacheGet;
    private static MethodInfo _miPreDrawPosCalc;
    private static MethodInfo _miDrawTrackerPostTickVis;
    private static MethodInfo _miPawnPostTickVis;
    private static MethodInfo _miGlowGridUpdateFirst;
    private static MethodInfo _miIdeoGetRole;
    private static MethodInfo _miFireIsBurning;
    private static MethodInfo _miMoodThresholdFor;
    private static MethodInfo _miShouldSpawnMotes;
    private static MethodInfo _miMakeMote;
    private static MethodInfo _miSubEffProgressBar;
    private static MethodInfo _miSubEffInteractSymbol;
    private static MethodInfo _miMoteProgressBarDrawAt;
    private static MethodInfo _miMoteProgressBarOnlyClosest;
    private static Action<ColonistBarColonistDrawer, Rect, Pawn> _invokeDrawIcons;

    private const int ExternalPatchRecheckIntervalFrames = 120;
    private static int _lastExternalPatchCheckFrame = -1000;
    private static bool _externalBarPatchesResolved;
    private static bool _hasExternalDrawColonistPatch;
    private static bool _hasExternalDrawIconsPatch;
    private static bool _hasExternalDrawPawnLabelPatch;
    private static bool _hasExternalColonistBarOnGuiPatch;
    private static bool _hasExternalWeaponThingIconPatch;
    private static bool _hasExternalMapBeforeLayoutPatch;
    private static bool _hasExternalMapAfterLayoutPatch;
    private static bool _hasExternalMainButtonsLayoutPatch;
    private static bool _hasExternalAlertsGuiLayoutPatch;
    private static bool _hasExternalCfgDrawPawnListPatch;
    private static bool _hasExternalDrawDynamicThingsPatch;
    private static bool _hasExternalTickRateMultiplierPatch;
    private static bool _hasExternalPortraitsCacheGetPatch;
    private static bool _hasExternalPreDrawPosPatch;
    private static bool _hasExternalPostTickVisualsPatch;
    private static bool _hasExternalGlowGridPatch;
    private static bool _hasExternalIdeoGetRolePatch;
    private static bool _hasExternalIsBurningPatch;
    private static bool _hasExternalMoodThreshPatch;
    private static bool _hasExternalShouldSpawnMotesPatch;
    private static bool _hasExternalMakeMotePatch;
    private static bool _hasExternalProgressBarPatch;
    private static bool _hasExternalInteractSymbolPatch;
    private static bool _hasExternalMoteProgressBarPatch;

    internal static bool HasExternalDrawColonistPatch => _hasExternalDrawColonistPatch;
    internal static bool HasExternalMoteProgressBarPatch => _hasExternalMoteProgressBarPatch;
    internal static bool HasExternalProgressBarPatch => _hasExternalProgressBarPatch;
    internal static bool HasExternalInteractSymbolPatch => _hasExternalInteractSymbolPatch;
    internal static bool HasExternalDrawIconsPatch => _hasExternalDrawIconsPatch;
    internal static bool HasExternalDrawPawnLabelPatch => _hasExternalDrawPawnLabelPatch;
    internal static bool HasExternalColonistBarOnGuiPatch => _hasExternalColonistBarOnGuiPatch;
    internal static bool HasExternalWeaponThingIconPatch => _hasExternalWeaponThingIconPatch;
    internal static bool HasExternalMapBeforeLayoutPatch => _hasExternalMapBeforeLayoutPatch;
    internal static bool HasExternalPortraitsPatch => _hasExternalPortraitsCacheGetPatch;

    private struct RoleCacheSlot
    {
        public uint Seq;
        public int PawnId;
        public int IdeoId;
        public int Epoch;
        public int ExpireTick;
        public Precept_Role Role;
    }

    private static readonly RoleCacheSlot[] RoleCache = new RoleCacheSlot[4096];
    private static int _roleEpoch = 1;
    internal static int CurrentRoleEpoch => System.Threading.Volatile.Read(ref _roleEpoch);

    // Lazy-initialized ColonistBarColonistDrawer icon textures for zero-alloc ColonistBar rendering
    private static bool _barIconsResolved;
    private static Texture2D _texFormingCaravan;
    private static Texture2D _texMentalNonAggro;
    private static Texture2D _texMentalAggro;
    private static Texture2D _texMedicalRest;
    private static Texture2D _texSleeping;
    private static Texture2D _texFleeing;
    private static Texture2D _texAttacking;
    private static Texture2D _texIdle;
    private static Texture2D _texBurning;
    private static Texture2D _texInspired;
    private static Texture2D _texMoodBG;
    private static Texture2D _texMoodAtlas;
    private static Texture2D _texDeadColonist;
    private static Texture2D _texMoodGradient;

    private enum LazyTipKind : byte
    {
        None = 0,
        Key = 1,
        MentalState = 2,
        Inspired = 3
    }

    private struct FastIconEntry
    {
        public Texture2D Tex;
        public Color Color;
        public LazyTipKind TipKind;
        public string TipKey;
    }

    private static readonly FastIconEntry[] BarIconBuffer = new FastIconEntry[12];

    private struct PawnLabelCacheSlot
    {
        public Pawn Pawn;
        public int PawnId;
        public int TruncateBits;
        public int UiScaleBits;
        public int ExpireFrame;
        public short ExtraKey;
        public byte FontAndFlags;
        public Name NameObj;
        public string RawNick;
        public string Truncated;
        public float Width;
    }

    private struct PortraitFastSlot
    {
        public Pawn Pawn;
        public int PawnId;
        public float ExpireRealtime;
        public float UiScale;
        public PawnHealthState HealthState;
        public RenderTexture Texture;
    }

    private struct MoodThreshFastSlot
    {
        public int PawnId;
        public int Version;
        public int MoodBits;
        public int ExpireTick;
        public ushort Epoch;
        public bool Blocked;
        public MoodThreshold Result;
    }

    private struct ExtraFacIconSlot
    {
        public int PawnId;
        public int ExpireTick;
        public Texture2D Tex;
        public Color Color;
    }

    private struct WeaponIconFastSlot
    {
        public Thing Thing;
        public int ThingId;
        public int Version;
        public int ExpireFrame;
        public bool StackOfOne;
        public Texture Icon;
        public Material Mat;
        public Color Color;
        public Vector2 OffsetFactors;
        public Vector2 TexProportions;
        public float Scale;
        public float Angle;
    }

    private static readonly PawnLabelCacheSlot[] LabelCache = new PawnLabelCacheSlot[8192];
    private static readonly PortraitFastSlot[] PortraitFastCache = new PortraitFastSlot[4096];
    private static readonly MoodThreshFastSlot[] MoodThreshCache = new MoodThreshFastSlot[4096];
    private static readonly ExtraFacIconSlot[] ExtraFacCache = new ExtraFacIconSlot[4096];
    private static readonly WeaponIconFastSlot[] WeaponIconCache = new WeaponIconFastSlot[2048];
    private static readonly int[] MapCaravanLordCheckTick = new int[32];
    private static readonly bool[] MapHasCaravanLord = new bool[32];
    private static readonly Func<GlowGrid, NativeList<LocalGlowArea>> GetGlowPoolList = BuildGlowPoolGetter();

    private static SpatialChunkIndex.VisibleDrawEntry[] _visEntries = new SpatialChunkIndex.VisibleDrawEntry[2048];
    private static Thing[] _preDrawThings = new Thing[512];
    private static bool _inDrawDynamicThings;
    private static volatile Exception _preDrawWorkerException;
    private static readonly Action<int> PreDrawWorkerDelegate = ExecutePreDrawItem;
    private static readonly Func<Map, CellRect, CellRect> GetSunShadowsViewRectDelegate =
        AccessTools.Method("Verse.SectionLayer_SunShadows:GetSunShadowsViewRect", new[] { typeof(Map), typeof(CellRect) })
            ?.CreateDelegate<Func<Map, CellRect, CellRect>>();
    internal static long DiagFastDynamicDrawFrames;

    private static Func<GlowGrid, NativeList<LocalGlowArea>> BuildGlowPoolGetter()
    {
        try
        {
            FieldInfo fGlowPool = AccessTools.Field(typeof(GlowGrid), "glowPool");
            FieldInfo fInnerPool = fGlowPool != null ? AccessTools.Field(fGlowPool.FieldType, "pool") : null;
            if (fGlowPool != null && fInnerPool != null && fInnerPool.FieldType == typeof(NativeList<LocalGlowArea>))
            {
                var dm = new DynamicMethod(
                    "RimTurbo_GetGlowPoolList",
                    typeof(NativeList<LocalGlowArea>),
                    new[] { typeof(GlowGrid) },
                    typeof(GlowGrid),
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fGlowPool);
                il.Emit(OpCodes.Ldfld, fInnerPool);
                il.Emit(OpCodes.Ret);
                return (Func<GlowGrid, NativeList<LocalGlowArea>>)dm.CreateDelegate(typeof(Func<GlowGrid, NativeList<LocalGlowArea>>));
            }
        }
        catch
        {
        }
        return null;
    }

    private static void BumpRoleEpochOnly()
    {
        System.Threading.Interlocked.Increment(ref _roleEpoch);
        if (System.Threading.Volatile.Read(ref _roleEpoch) <= 0)
        {
            System.Threading.Interlocked.Exchange(ref _roleEpoch, 1);
        }
    }

    public static void BumpRoleEpoch()
    {
        BumpRoleEpochOnly();
        FastPawnTickPatches.InvalidateAllWorkTags();
        FastStatCache.BumpGlobalEpoch();
    }

    internal static void OnMapDeinited()
    {
        Array.Clear(LabelCache, 0, LabelCache.Length);
        Array.Clear(PortraitFastCache, 0, PortraitFastCache.Length);
        Array.Clear(WeaponIconCache, 0, WeaponIconCache.Length);
        Array.Fill(MapCaravanLordCheckTick, -1);
    }

    internal static bool DiagCaravanCheckTicksCleared()
    {
        for (int i = 0; i < MapCaravanLordCheckTick.Length; i++)
        {
            if (MapCaravanLordCheckTick[i] != -1) return false;
        }
        return true;
    }

    public static void ResetAll()
    {
        _roleEpoch++;
        if (_roleEpoch <= 0) _roleEpoch = 1;
        Array.Clear(RoleCache, 0, RoleCache.Length);
        Array.Clear(LabelCache, 0, LabelCache.Length);
        Array.Clear(PortraitFastCache, 0, PortraitFastCache.Length);
        Array.Clear(MoodThreshCache, 0, MoodThreshCache.Length);
        Array.Clear(ExtraFacCache, 0, ExtraFacCache.Length);
        Array.Clear(WeaponIconCache, 0, WeaponIconCache.Length);
        Array.Clear(_visEntries, 0, _visEntries.Length);
        Array.Clear(_preDrawThings, 0, _preDrawThings.Length);
        Array.Fill(MapCaravanLordCheckTick, -1);
        _lastOverlayTimestamp = 0L;
        _lastOverlayTicks = 0;
        _lastOverlayFrames = 0;
        _cachedOverlayText = null;
        _overlayPointerDown = false;
        _overlayDragging = false;
        LastRenderedOverlayDeviceCenter = new Vector2(-1f, -1f);
        _externalBarPatchesResolved = false;
        _lastExternalPatchCheckFrame = -1000;
    }

    public static void Install(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TickRateMultiplier)),
            postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(TickRateMultiplierPostfix)) { priority = Priority.Last });

        harmony.Patch(
            AccessTools.Method(typeof(GlobalControlsUtility), nameof(GlobalControlsUtility.DoTimespeedControls)),
            postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(DoTpsOverlayPostfix)));

        var getRole = AccessTools.Method(typeof(Ideo), nameof(Ideo.GetRole), new[] { typeof(Pawn) });
        if (getRole != null)
        {
            harmony.Patch(getRole,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(IdeoGetRolePrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(IdeoGetRolePostfix)));
        }

        // Immediate event-driven RoleCache invalidation on role assign/unassign, actual RecacheActivity state changes & ideo precept rebuilds
        TryPatchPostfix(harmony, typeof(Precept_Role), nameof(Precept_Role.Notify_PawnAssigned), nameof(OnPawnRoleChanged));
        TryPatchPostfix(harmony, typeof(Precept_Role), nameof(Precept_Role.Notify_PawnUnassigned), nameof(OnPawnRoleChanged));
        var miRoleSingleRecache = AccessTools.Method(typeof(Precept_RoleSingle), nameof(Precept_RoleSingle.RecacheActivity));
        if (miRoleSingleRecache != null)
        {
            harmony.Patch(miRoleSingleRecache,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(OnRoleSingleRecachePrefix)),
                postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(OnRoleSingleRecachePostfix)));
        }
        var miRoleMultiRecache = AccessTools.Method(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.RecacheActivity));
        if (miRoleMultiRecache != null)
        {
            harmony.Patch(miRoleMultiRecache,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(OnRoleMultiRecachePrefix)),
                postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(OnRoleMultiRecachePostfix)));
        }
        TryPatchPostfix(harmony, typeof(Ideo), nameof(Ideo.RecachePrecepts), nameof(OnRoleRecached));
        TryPatchPostfix(harmony, typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.SetIdeo), nameof(OnPawnIdeoChanged));

        var isBurningThing = AccessTools.Method(typeof(FireUtility), nameof(FireUtility.IsBurning), new[] { typeof(Thing) });
        if (isBurningThing != null)
        {
            harmony.Patch(isBurningThing, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(IsBurningThingPrefix)) { priority = Priority.Last });
        }

        _miDrawIcons = AccessTools.Method(typeof(ColonistBarColonistDrawer), "DrawIcons", new[] { typeof(Rect), typeof(Pawn) });
        if (_miDrawIcons != null)
        {
            harmony.Patch(_miDrawIcons, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(ColonistBarDrawIconsPrefix)) { priority = Priority.Last });
            _invokeDrawIcons = _miDrawIcons.CreateDelegate<Action<ColonistBarColonistDrawer, Rect, Pawn>>();
        }

        _miDrawColonist = AccessTools.Method(typeof(ColonistBarColonistDrawer), nameof(ColonistBarColonistDrawer.DrawColonist),
            new[] { typeof(Rect), typeof(Pawn), typeof(Map), typeof(bool), typeof(bool) });
        if (_miDrawColonist != null)
        {
            harmony.Patch(_miDrawColonist, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(ColonistBarDrawColonistPrefix)) { priority = Priority.Last });
        }

        _miColonistBarOnGui = AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI));
        if (_miColonistBarOnGui != null)
        {
            harmony.Patch(_miColonistBarOnGui, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(ColonistBarOnGUIPrefix)) { priority = Priority.First });
        }

        var moodThresh = AccessTools.Method(typeof(MoodThresholdExtensions), nameof(MoodThresholdExtensions.CurrentMoodThresholdFor), new[] { typeof(Pawn) });
        if (moodThresh != null)
        {
            harmony.Patch(moodThresh, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(CurrentMoodThresholdForPrefix)) { priority = Priority.Last });
        }

        var shouldSpawnMotes = AccessTools.Method(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), new[] { typeof(IntVec3), typeof(Map), typeof(bool) });
        if (shouldSpawnMotes != null)
        {
            harmony.Patch(shouldSpawnMotes, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(ShouldSpawnMotesAtPrefix)) { priority = Priority.Last });
        }

        // Skip redundant IMGUI EventType.Layout pass on fixed-Rect HUD drawers unless patched by external mods (WindowStackOnGUI & custom MapComponentOnGUI always run Layout!)
        _miMapBeforeOnGui = AccessTools.Method(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_BeforeMainTabs));
        if (_miMapBeforeOnGui != null) harmony.Patch(_miMapBeforeOnGui, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(MapInterfaceBeforeOnGUIPrefix)) { priority = Priority.Last });
        _miMapAfterOnGui = AccessTools.Method(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_AfterMainTabs));
        if (_miMapAfterOnGui != null) harmony.Patch(_miMapAfterOnGui, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(MapInterfaceAfterOnGUIPrefix)) { priority = Priority.Last });
        _miMainButtonsOnGui = AccessTools.Method(typeof(MainButtonsRoot), nameof(MainButtonsRoot.MainButtonsOnGUI));
        if (_miMainButtonsOnGui != null) harmony.Patch(_miMainButtonsOnGui, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(MainButtonsOnGUIPrefix)) { priority = Priority.Last });
        _miAlertsOnGui = AccessTools.Method(typeof(AlertsReadout), nameof(AlertsReadout.AlertsReadoutOnGUI));
        if (_miAlertsOnGui != null) harmony.Patch(_miAlertsOnGui, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(AlertsReadoutOnGUIPrefix)) { priority = Priority.Last });

        // Zero-CalcSize / zero-alloc GenMapUI.DrawPawnLabel (called 150+ times/frame by ColonistBar & PawnUIOverlay!)
        _miDrawPawnLabelVec = AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawPawnLabel),
            new[] { typeof(Pawn), typeof(Vector2), typeof(float), typeof(float), typeof(System.Collections.Generic.Dictionary<string, string>), typeof(GameFont), typeof(bool), typeof(bool) });
        _miDrawPawnLabelRect = AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawPawnLabel),
            new[] { typeof(Pawn), typeof(Rect), typeof(float), typeof(float), typeof(System.Collections.Generic.Dictionary<string, string>), typeof(GameFont), typeof(bool), typeof(bool) });
        if (_miDrawPawnLabelVec != null)
        {
            harmony.Patch(_miDrawPawnLabelVec, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(DrawPawnLabelVecPrefix)) { priority = Priority.Last });
        }

        // Fast ColonistBar South Portrait lookup (invalidated immediately on PortraitsCache.SetDirty / Clear, refreshed every 45 frames for LastUseTime GC!)
        var portGet = AccessTools.Method(typeof(PortraitsCache), nameof(PortraitsCache.Get));
        if (portGet != null)
        {
            harmony.Patch(portGet,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(PortraitsCacheGetPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(PortraitsCacheGetPostfix)));
        }
        TryPatchPostfix(harmony, typeof(PortraitsCache), nameof(PortraitsCache.SetDirty), nameof(OnPortraitDirty));
        TryPatchPostfix(harmony, typeof(PortraitsCache), nameof(PortraitsCache.Clear), nameof(OnPortraitsCleared));

        // Off-screen PawnTweener.PreDrawPosCalculation & Pawn_DrawTracker.ProcessPostTickVisuals fast-paths
        // (eliminates ~190 off-screen PawnCollisionPosOffsetFor 9-cell scans & GetTemperature breath checks per rendered frame!)
        var preDrawPos = AccessTools.Method(typeof(PawnTweener), nameof(PawnTweener.PreDrawPosCalculation));
        if (preDrawPos != null)
        {
            harmony.Patch(preDrawPos, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(PreDrawPosCalculationPrefix)) { priority = Priority.Last });
        }
        var postTickVis = AccessTools.Method(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.ProcessPostTickVisuals));
        if (postTickVis != null)
        {
            harmony.Patch(postTickVis, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(ProcessPostTickVisualsPrefix)) { priority = Priority.Last });
        }

        // Off-screen SubEffecter_Sprayer.MakeMote skip before 95 lines of Rand/Vector3/BodyAngle math when ShouldSpawnMotesAt is guaranteed false!
        var makeMote = AccessTools.Method(typeof(SubEffecter_Sprayer), "MakeMote");
        if (makeMote != null)
        {
            harmony.Patch(makeMote, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(MakeMotePrefix)) { priority = Priority.Last });
        }

        // Sparse dirty-cell GlowGrid.GlowGridUpdate_First fast-path (avoids dispatching 62,500-cell WaylithJobRuntime CombineColorsJob for 1..4096 dirty cells!)
        if (GetGlowPoolList != null)
        {
            var glowUpdate = AccessTools.Method(typeof(GlowGrid), nameof(GlowGrid.GlowGridUpdate_First));
            if (glowUpdate != null)
            {
                harmony.Patch(glowUpdate,
                    prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(GlowGridUpdateFirstPrefix)) { priority = Priority.Last },
                    postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(GlowGridUpdateFirstPostfix)));
            }
        }

        // Off-screen SubEffecter_ProgressBar & SubEffecter_InteractSymbol skip (prevents spawning 80+ off-screen MoteProgressBars in TickList & DynamicDrawManager!)
        var progSubTick = AccessTools.Method(typeof(SubEffecter_ProgressBar), nameof(SubEffecter_ProgressBar.SubEffectTick));
        if (progSubTick != null)
        {
            harmony.Patch(progSubTick,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(SubEffecterProgressBarTickPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(SubEffecterProgressBarTickPostfix)));
        }
        var interactSubTick = AccessTools.Method(typeof(SubEffecter_InteractSymbol), nameof(SubEffecter_InteractSymbol.SubEffectTick));
        if (interactSubTick != null)
        {
            harmony.Patch(interactSubTick, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(SubEffecterInteractSymbolTickPrefix)) { priority = Priority.Last });
        }

        // Drafted ColonistBar weapon icon fast-path (eliminates 65+ CompStyleable/GetIconFor lookups per frame!)
        _miWidgetsThingIcon = AccessTools.Method(typeof(Widgets), nameof(Widgets.ThingIcon),
            new[] { typeof(Rect), typeof(Thing), typeof(float), typeof(Rot4?), typeof(bool), typeof(float), typeof(bool) });
        if (_miWidgetsThingIcon != null)
        {
            harmony.Patch(_miWidgetsThingIcon, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(WidgetsThingIconPrefix)) { priority = Priority.Last });
        }

        // Zero-alloc DynamicDrawManager.DrawDynamicThings culling + TurboSpinPool P-core ParallelPreDraw!
        _miDrawDynamicThings = AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings));
        if (_miDrawDynamicThings != null)
        {
            harmony.Patch(_miDrawDynamicThings, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(DrawDynamicThingsPrefix)) { priority = Priority.Last });
        }

        // Viewport-culled Page_ConfigureStartingPawns.DrawPawnList for 100+ colonist scenarios (culls ~90 off-screen portrait RenderTextures per GUI frame!)
        _miCfgDrawPawnList = AccessTools.Method(typeof(Page_ConfigureStartingPawns), "DrawPawnList", new[] { typeof(Rect) });
        if (_miCfgDrawPawnList != null)
        {
            harmony.Patch(_miCfgDrawPawnList, prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(ConfigureStartingPawnsDrawPawnListPrefix)) { priority = Priority.Last });
        }

        // Prevent Uncapped Speed 4 (20000x TickRateMultiplier) from overflowing float32 weather UV offsets & shader GameSeconds!
        var weatherTick = AccessTools.Method(typeof(WeatherWorker), nameof(WeatherWorker.WeatherTick), new[] { typeof(Map), typeof(float) });
        if (weatherTick != null)
        {
            harmony.Patch(weatherTick,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(BeginVisualTickRateClampPrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(EndVisualTickRateClampFinalizer)));
        }
        var dualPannerTick = AccessTools.Method(typeof(WeatherOverlayDualPanner), nameof(WeatherOverlayDualPanner.TickOverlay), new[] { typeof(Map), typeof(float) });
        if (dualPannerTick != null)
        {
            harmony.Patch(dualPannerTick,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(BeginVisualTickRateClampPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(WeatherDualPannerWrapPostfix)),
                finalizer: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(EndVisualTickRateClampFinalizer)));
        }
        var texPannerType = typeof(WeatherOverlayDualPanner).Assembly.GetType("Verse.TexturePanner");
        var texPannerTick = texPannerType != null ? AccessTools.Method(texPannerType, "Tick") : null;
        if (texPannerTick != null)
        {
            _fiTexPannerPan = AccessTools.Field(texPannerType, "pan");
            _fiTexPannerMat = AccessTools.Field(texPannerType, "material");
            _fiTexPannerPropId = AccessTools.Field(texPannerType, "propertyID");
            harmony.Patch(texPannerTick,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(BeginVisualTickRateClampPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(TexturePannerWrapPostfix)),
                finalizer: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(EndVisualTickRateClampFinalizer)));
        }
        var texPannerCurveType = typeof(WeatherOverlayDualPanner).Assembly.GetType("Verse.TexturePannerSpeedCurve");
        var texPannerCurveTick = texPannerCurveType != null ? AccessTools.Method(texPannerCurveType, "Tick") : null;
        if (texPannerCurveTick != null && texPannerCurveTick.DeclaringType == texPannerCurveType)
        {
            harmony.Patch(texPannerCurveTick,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(BeginVisualTickRateClampPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(TexturePannerWrapPostfix)),
                finalizer: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(EndVisualTickRateClampFinalizer)));
        }
        var realTimeUpdate = AccessTools.Method(typeof(RealTime), nameof(RealTime.Update));
        if (realTimeUpdate != null)
        {
            harmony.Patch(realTimeUpdate,
                prefix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(BeginVisualTickRateClampPrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(EndVisualTickRateClampFinalizer)));
        }

        // Prevent Uncapped Speed 4 multi-hundred-tick frame bursts from burning through TimeSlower's 240-tick forced slowdown
        // inside a single 45ms frame or batching independent letters separated by hundreds of ticks onto the exact same frame!
        var slowerNormal = AccessTools.Method(typeof(TimeSlower), nameof(TimeSlower.SignalForceNormalSpeed));
        if (slowerNormal != null)
        {
            harmony.Patch(slowerNormal, postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(OnSpeed4ForceSlowdownPostfix)));
        }
        var slowerShort = AccessTools.Method(typeof(TimeSlower), nameof(TimeSlower.SignalForceNormalSpeedShort));
        if (slowerShort != null)
        {
            harmony.Patch(slowerShort, postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(OnSpeed4ForceSlowdownPostfix)));
        }
        var receiveLetter = AccessTools.Method(typeof(LetterStack), nameof(LetterStack.ReceiveLetter), new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) });
        if (receiveLetter != null)
        {
            harmony.Patch(receiveLetter, postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), nameof(OnSpeed4ReceiveLetterPostfix)));
        }
    }

    private static void ExecutePreDrawItem(int idx)
    {
        try
        {
            _preDrawThings[idx]?.DynamicDrawPhase(DrawPhase.ParallelPreDraw);
        }
        catch (Exception ex)
        {
            _preDrawWorkerException = ex;
        }
    }

    public static bool DrawDynamicThingsPrefix(DynamicDrawManager __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || __instance == null || _inDrawDynamicThings)
        {
            return true;
        }
        EnsureExternalBarPatchFlags();
        if (_hasExternalDrawDynamicThingsPatch || SpatialChunkIndex.HasExternalDrawPatch)
        {
            return true;
        }

        Map map = FieldAccess.DynDrawMap(__instance);
        if (!DebugViewSettings.drawThingsDynamic || map == null || map.Disposed)
        {
            return false;
        }

        // Fall back cleanly to vanilla when camera is uninitialized, gravship cutscene bounds or single-threaded debug drawing are active;
        // when enableFrameOptimizations is ON and no external silhouette/DrawSilhouettes Harmony patch is present,
        // handle zoomed-out silhouettes inline (zero-alloc, zero-boxing) instead of falling back!
        if (Find.CameraDriver == null ||
            DebugViewSettings.singleThreadedDrawing ||
            WorldComponent_GravshipController.GravshipRenderInProgess)
        {
            return true;
        }
        bool canHighlightAny = SilhouetteUtility.CanHighlightAny();
        if (canHighlightAny && (!RimTurboMod.Settings.enableFrameOptimizations || FastFrameRenderPatches.HasExternalSilhouetteDrawPatch))
        {
            return true;
        }

        List<Thing> drawThings = FieldAccess.DynDrawThings(__instance);
        int total = drawThings.Count;
        if (total == 0)
        {
            return false;
        }

        _inDrawDynamicThings = true;
        FieldAccess.DynDrawingNow(__instance) = true;
        int entryCount = 0;
        int preDrawCount = 0;
        try
        {
            CellRect viewRect = Find.CameraDriver.CurrentViewRect.ExpandedBy(1);
            viewRect.ClipInsideMap(map);
            bool checkShadows = GetSunShadowsViewRectDelegate != null && MatBases.SunShadow?.shader != null && MatBases.SunShadow.shader.isSupported;
            CellRect shadowViewRect = checkShadows ? GetSunShadowsViewRectDelegate(map, viewRect) : default;

            SpatialChunkIndex.CollectVisibleDrawables(
                __instance,
                map,
                drawThings,
                viewRect,
                shadowViewRect,
                checkShadows,
                ref _visEntries,
                ref _preDrawThings,
                out entryCount,
                out preDrawCount);

            SpatialChunkIndex.VisibleDrawEntry[] entries = _visEntries;
            Thing[] preDraws = _preDrawThings;

            if (preDrawCount > 0)
            {
                bool runParallelPreDraw = preDrawCount >= 20 &&
                                          RimTurboMod.Settings.enableParallelTicking &&
                                          !SpatialChunkIndex.HasExternalPawnDynamicDrawPhasePatch &&
                                          TurboSpinPool.WorkerCount > 0;
                if (runParallelPreDraw)
                {
                    TurboSpinPool.PreWakeWorkers();
                }

                for (int i = 0; i < preDrawCount; i++)
                {
                    preDraws[i].DynamicDrawPhase(DrawPhase.EnsureInitialized);
                }

                if (runParallelPreDraw)
                {
                    _preDrawWorkerException = null;
                    int batchSize = Math.Max(1, preDrawCount / (TurboSpinPool.WorkerCount * 4 + 4));
                    TurboSpinPool.ParallelFor(preDrawCount, batchSize, PreDrawWorkerDelegate);
                    Exception workerEx = _preDrawWorkerException;
                    if (workerEx != null)
                    {
                        _preDrawWorkerException = null;
                        Log.Error($"Exception in parallel pre-draw: {workerEx}");
                    }
                }
                else
                {
                    for (int i = 0; i < preDrawCount; i++)
                    {
                        preDraws[i].DynamicDrawPhase(DrawPhase.ParallelPreDraw);
                    }
                }
            }

            for (int j = 0; j < entryCount; j++)
            {
                Thing t = entries[j].Thing;
                try
                {
                    if (!entries[j].ShadowOnly)
                    {
                        t.DynamicDrawPhase(DrawPhase.Draw);
                    }
                    else if (t is Pawn pawn)
                    {
                        pawn.DrawShadowAt(pawn.DrawPos);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"Exception drawing {t}: {ex}");
                }
            }

            if (canHighlightAny &&
                !Find.ScreenshotModeHandler.Active &&
                Prefs.HighlightStyleMode == HighlightStyleMode.Silhouettes)
            {
                FastFrameRenderPatches.DrawVisiblePawnSilhouettes(preDraws, preDrawCount);
            }

            DiagFastDynamicDrawFrames++;
        }
        catch (Exception exOuter)
        {
            Log.Error($"Exception drawing dynamic things: {exOuter}");
        }
        finally
        {
            if (entryCount > 0) Array.Clear(_visEntries, 0, entryCount);
            if (preDrawCount > 0) Array.Clear(_preDrawThings, 0, preDrawCount);
            FieldAccess.DynDrawingNow(__instance) = false;
            _inDrawDynamicThings = false;
            TurboSpinPool.EndPreWake();
        }
        return false;
    }

    private const int ProgressBarStubMagicId = -200294100;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SubEffecter_ProgressBar, MoteProgressBar> OffscreenProgressBarStubs = new();

    internal static bool IsOffscreenProgressBarStub(MoteProgressBar mote)
    {
        return mote != null && mote.thingIDNumber == ProgressBarStubMagicId && FieldAccess.ThingMapIndexOrState(mote) == -2;
    }

    private static MoteProgressBar GetOrCreateOffscreenProgressBarStub(SubEffecter_ProgressBar owner, ThingDef moteDef)
    {
        if (!OffscreenProgressBarStubs.TryGetValue(owner, out MoteProgressBar stub) || stub == null)
        {
            Type moteClass = moteDef?.thingClass;
            Rand.PushState(0x52545042);
            try
            {
                stub = (moteClass == null || moteClass == typeof(MoteProgressBar) || !typeof(MoteProgressBar).IsAssignableFrom(moteClass))
                    ? new MoteProgressBar()
                    : (MoteProgressBar)Activator.CreateInstance(moteClass);
            }
            finally
            {
                Rand.PopState();
            }
            stub.thingIDNumber = ProgressBarStubMagicId;
            FieldAccess.ThingMapIndexOrState(stub) = -2; // Destroyed == true, Spawned == false
            stub.linearScale = new Vector3(0.68f, 1f, 0.12f);
            if (moteDef != null) stub.def = moteDef;
            OffscreenProgressBarStubs.Add(owner, stub);
        }
        else
        {
            stub.thingIDNumber = ProgressBarStubMagicId;
            FieldAccess.ThingMapIndexOrState(stub) = -2;
            if (moteDef != null && stub.def == null) stub.def = moteDef;
        }
        return stub;
    }

    public static bool SubEffecterProgressBarTickPrefix(SubEffecter_ProgressBar __instance, TargetInfo A, TargetInfo B, out MoteProgressBar __state)
    {
        __state = null;
        if (__instance == null) return true;
        MoteProgressBar existing = __instance.mote;
        bool existingIsStub = IsOffscreenProgressBarStub(existing);

        bool cullProgressBar = false;
        if (RimTurboMod.Settings.enableOptimizations && !ModCompatibility.MultiFloorSingleMapActive && !_hasExternalProgressBarPatch)
        {
            if (!IsEffecterTargetVisible(A, B))
            {
                // Truly off-screen / off-map: always cull to per-instance stub (even when alwaysShow == true, preventing off-screen spawn/destroy thrashing!)
                cullProgressBar = true;
            }
            else if (existingIsStub && existing.alwaysShow)
            {
                // On-screen zoomed-out progress bar with alwaysShow == true (e.g. JobDriver_Hack): promote to a real spawned MoteProgressBar!
                __state = existing;
                __instance.mote = null;
                return true;
            }
            else if (RimTurboMod.Settings.enableFrameOptimizations &&
                     !_hasExternalMoteProgressBarPatch &&
                     Find.ScreenshotModeHandler?.Active != true &&
                     Find.CameraDriver != null &&
                     Find.CameraDriver.CurrentZoom != CameraZoomRange.Closest &&
                     __instance.def?.moteDef?.thingClass == typeof(MoteProgressBar) &&
                     (existing == null || !existing.alwaysShow))
            {
                cullProgressBar = true;
            }
        }

        if (!cullProgressBar)
        {
            if (existingIsStub)
            {
                __state = existing;
                __instance.mote = null;
            }
            return true;
        }

        MoteProgressBar stub = GetOrCreateOffscreenProgressBarStub(__instance, __instance.def?.moteDef);
        if (existing != null && !existingIsStub)
        {
            stub.progress = existing.progress;
            stub.offsetZ = existing.offsetZ;
            stub.alwaysShow = existing.alwaysShow;
            if (!existing.Destroyed) existing.Destroy();
        }
        __instance.mote = stub;
        return false;
    }

    public static void SubEffecterProgressBarTickPostfix(SubEffecter_ProgressBar __instance, MoteProgressBar __state)
    {
        if (__state != null && __instance?.mote != null && !ReferenceEquals(__instance.mote, __state))
        {
            __instance.mote.progress = __state.progress;
            __instance.mote.offsetZ = __state.offsetZ;
            __instance.mote.alwaysShow = __state.alwaysShow;
        }
    }

    public static bool SubEffecterInteractSymbolTickPrefix(SubEffecter_InteractSymbol __instance, TargetInfo A, TargetInfo B)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _hasExternalInteractSymbolPatch || __instance == null) return true;
        if (IsEffecterTargetVisible(A, B)) return true;

        ref Mote existing = ref FieldAccess.SubEffecterInteractMote(__instance);
        if (existing != null)
        {
            if (!existing.Destroyed) existing.Destroy();
            existing = null;
        }
        return false;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool IsEffecterTargetVisible(TargetInfo A, TargetInfo B)
    {
        Map map = A.Map ?? B.Map;
        if (map == null || map != Find.CurrentMap) return false;
        if (FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
            if (data != null && data.PreparedTick == ticksGame && data.IsCurrentDrawnMap)
            {
                CellRect cam = data.PaddedCameraRect.ExpandedBy(6);
                bool aNear = A.IsValid && cam.Contains(A.Cell);
                bool bNear = B.IsValid && cam.Contains(B.Cell);
                return aNear || bNear;
            }
        }
        return true;
    }

    public static void GlowGridUpdateFirstPostfix(bool __state)
    {
        if (__state)
        {
            FastStatCache.BumpEnvEpoch();
        }
    }

    internal static unsafe bool GlowGridUpdateFirstPrefix(GlowGrid __instance, out bool __state)
    {
        __state = __instance != null && (FieldAccess.GlowGridAnyDirtyCell(__instance) || FieldAccess.GlowGridAnyDirtyLight(__instance));
        if (!RimTurboMod.Settings.enableOptimizations ||
            ModCompatibility.MultiFloorSingleMapActive ||
            _hasExternalGlowGridPatch ||
            __instance == null ||
            !FastPathFinderPatches.BitPtrVerified ||
            GetGlowPoolList == null ||
            FieldAccess.GlowGridAnyDirtyLight(__instance) ||
            !FieldAccess.GlowGridHasRunInitially(__instance))
        {
            return true;
        }

        ref NativeArray<Color32> accum = ref FieldAccess.GlowGridAccumulated(__instance);
        ref NativeArray<Color32> accumNoCave = ref FieldAccess.GlowGridAccumulatedNoCave(__instance);
        if (!accum.IsCreated || !accumNoCave.IsCreated)
        {
            return false;
        }

        if (!FieldAccess.GlowGridAnyDirtyCell(__instance))
        {
            return false;
        }

        ref UnsafeBitArray dirtyCells = ref FieldAccess.GlowGridDirtyCells(__instance);
        ulong* pDirty = FastPathFinderPatches.ExtractUnsafeBitBufferPtr(ref dirtyCells);
        if (pDirty == null)
        {
            return true;
        }

        CellIndices indices = FieldAccess.GlowGridIndices(__instance);
        int numCells = indices.NumGridCells;
        if (numCells <= 0 || accum.Length != numCells || accumNoCave.Length != numCells)
        {
            return true;
        }

        int wordCount = (numCells + 63) >> 6;
        int totalDirty = 0;
        for (int w = 0; w < wordCount; w++)
        {
            ulong word = pDirty[w];
            if (word != 0UL)
            {
                if (w == wordCount - 1)
                {
                    int rem = numCells - (w << 6);
                    if (rem < 64) word &= (1UL << rem) - 1UL;
                }
                totalDirty += System.Numerics.BitOperations.PopCount(word);
                if (totalDirty > 4096)
                {
                    return true;
                }
            }
        }

        if (totalDirty == 0)
        {
            FieldAccess.GlowGridAnyDirtyCell(__instance) = false;
            return false;
        }

        ref NativeList<GlowLight> lights = ref FieldAccess.GlowGridLights(__instance);
        NativeList<LocalGlowArea> pool = GetGlowPoolList(__instance);
        if (!lights.IsCreated || !pool.IsCreated)
        {
            return true;
        }

        Color32* pGlow = (Color32*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(accum);
        Color32* pGlowNoCave = (Color32*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(accumNoCave);
        int lightCount = lights.Length;
        int mapX = indices.SizeX;

        for (int w = 0; w < wordCount; w++)
        {
            ulong mask = pDirty[w];
            if (mask == 0UL) continue;
            pDirty[w] = 0UL;

            int baseIdx = w << 6;
            while (mask != 0UL)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1UL;
                int cellIdx = baseIdx + bit;
                if (cellIdx >= numCells) break;

                int wz = Math.DivRem(cellIdx, mapX, out int wx);
                IntVec3 world = new IntVec3(wx, 0, wz);
                Color32 sumAll = default;
                Color32 sumNoCave = default;

                for (int j = 0; j < lightCount; j++)
                {
                    GlowLight gl = lights[j];
                    if (gl.AffectedRect.Contains(world))
                    {
                        int localIdx = gl.WorldToLocalIndex(in world);
                        Color32 toAdd = pool[gl.localGlowPoolIndex].colors[localIdx];
                        AddGlowColorsExact(ref sumAll, in toAdd, gl.overlightRadius);
                        if (!gl.isCavePlant)
                        {
                            AddGlowColorsExact(ref sumNoCave, in toAdd, gl.overlightRadius);
                        }
                    }
                }

                pGlow[cellIdx] = sumAll;
                pGlowNoCave[cellIdx] = sumNoCave;
            }
        }

        FieldAccess.GlowGridAnyDirtyCell(__instance) = false;
        return false;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void AddGlowColorsExact(ref Color32 existingSum, in Color32 toAdd, float overlightRadius)
    {
        float alphaDist = (int)toAdd.a;
        ColorInt ci = toAdd.AsColorInt();
        ci.ClampToNonNegative();
        ci.a = 0;
        if (ci.r > 0 || ci.g > 0 || ci.b > 0)
        {
            ColorInt sumInt = existingSum.AsColorInt();
            sumInt += ci;
            if (alphaDist < overlightRadius)
            {
                sumInt.a = 1;
            }
            sumInt.ProjectToColor32Fast(out Color32 projected);
            existingSum = projected;
        }
    }

    public static bool WidgetsThingIconPrefix(Rect rect, Thing thing, float alpha, Rot4? rot, bool stackOfOne, float scale, bool grayscale)
    {
        if (!RimTurboMod.Settings.enableOptimizations ||
            thing == null ||
            !thing.def.IsWeapon ||
            rot.HasValue ||
            scale != 1f ||
            grayscale ||
            thing is MinifiedThing ||
            thing is Blueprint ||
            thing is Frame ||
            (thing.def.graphicData != null && thing.def.graphicData.linkFlags != LinkFlags.None))
        {
            return true;
        }
        EnsureExternalBarPatchFlags();
        if (_hasExternalWeaponThingIconPatch)
        {
            return true;
        }

        Event ev = Event.current;
        if (ev != null && ev.type != EventType.Repaint)
        {
            GUI.color = Color.white;
            return false;
        }

        int curFrame = Time.frameCount;
        int ver = FastStatCache.GetThingVersion(thing);
        ref WeaponIconFastSlot slot = ref WeaponIconCache[thing.thingIDNumber & 2047];

        if (!ReferenceEquals(slot.Thing, thing) ||
            slot.ThingId != thing.thingIDNumber ||
            slot.Version != ver ||
            slot.StackOfOne != stackOfOne ||
            curFrame > slot.ExpireFrame ||
            curFrame < slot.ExpireFrame - 60)
        {
            Texture resolved = Widgets.GetIconFor(thing, new Vector2(rect.width, rect.height), null, stackOfOne,
                out float scale2, out float angle, out _, out Color col, out Material mat);
            if (resolved == null || resolved == BaseContent.BadTex)
            {
                return false;
            }

            ThingDef def = thing.def;
            ThingStyleDef styleDef = thing.StyleDef;
            Vector2 offsetFactors = ((styleDef != null && styleDef.UIIcon != null) || !def.uiIconPath.NullOrEmpty())
                ? def.uiIconOffset
                : Vector2.zero;

            Vector2 texProps = new Vector2(resolved.width, resolved.height);
            if (def.graphicData != null)
            {
                texProps = def.defaultPlacingRot.IsHorizontal ? def.graphicData.drawSize.Rotated() : def.graphicData.drawSize;
            }

            slot.Thing = thing;
            slot.ThingId = thing.thingIDNumber;
            slot.Version = ver;
            slot.ExpireFrame = curFrame + 60;
            slot.StackOfOne = stackOfOne;
            slot.Icon = resolved;
            slot.Mat = mat;
            slot.Color = col;
            slot.OffsetFactors = offsetFactors;
            slot.TexProportions = texProps;
            slot.Scale = scale2;
            slot.Angle = angle;
        }

        if (slot.OffsetFactors.x != 0f || slot.OffsetFactors.y != 0f)
        {
            rect.position += new Vector2(slot.OffsetFactors.x * rect.width, slot.OffsetFactors.y * rect.height);
        }
        GUI.color = slot.Color;
        Widgets.DrawTextureFitted(rect, slot.Icon, slot.Scale, slot.TexProportions, new Rect(0f, 0f, 1f, 1f), slot.Angle, slot.Mat, alpha);
        GUI.color = Color.white;
        return false;
    }

    public static bool MakeMotePrefix(SubEffecter_Sprayer __instance, TargetInfo A, TargetInfo B)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _hasExternalMakeMotePatch || __instance == null || __instance.def == null)
        {
            return true;
        }

        SubEffecterDef def = __instance.def;
        if ((def.moteDef != null && def.moteDef.drawOffscreen) || (def.fleckDef != null && def.fleckDef.drawOffscreen))
        {
            return true;
        }
        if (FieldAccess.SprayerMote(__instance) != null)
        {
            return true;
        }

        Map map = A.Map ?? B.Map;
        if (map == null)
        {
            return false;
        }
        if (map != Find.CurrentMap)
        {
            return false;
        }

        if (FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
            if (data != null && data.PreparedTick == ticksGame && data.IsCurrentDrawnMap)
            {
                CellRect cam = data.PaddedCameraRect.ExpandedBy(10);
                MoteSpawnLocType locType = __instance.EffectiveSpawnLocType;
                if (locType == MoteSpawnLocType.BetweenPositions && A.IsValid && B.IsValid)
                {
                    CellRect span = CellRect.FromLimits(A.Cell, B.Cell);
                    if (!cam.Overlaps(span))
                    {
                        return false;
                    }
                    return true;
                }

                bool aNear = A.IsValid && cam.Contains(A.Cell);
                bool bNear = B.IsValid && cam.Contains(B.Cell);
                if (!aNear && !bNear)
                {
                    return false;
                }
            }
        }
        return true;
    }

    public static bool PreDrawPosCalculationPrefix(PawnTweener __instance)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _hasExternalPreDrawPosPatch || __instance == null) return true;
        int curFrame = RealTime.frameCount;
        if (FieldAccess.TweenerLastDrawFrame(__instance) == curFrame)
        {
            return false;
        }
        Pawn pawn = FieldAccess.TweenerPawn(__instance);
        if (pawn == null || !pawn.Spawned || pawn.GetType() != typeof(Pawn) || WorldComponent_GravshipController.GravshipRenderInProgess)
        {
            return true;
        }
        Map map = pawn.Map;
        if (map != null && FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
            if (data != null && data.PreparedTick == ticksGame && (!data.IsCurrentDrawnMap || !data.PaddedCameraRect.ExpandedBy(4).Contains(pawn.Position)))
            {
                Vector3 shifted = pawn.Position.ToVector3Shifted();
                float mp = pawn.pather != null ? pawn.pather.MovePercentage : 0f;
                Vector3 approx = mp > 0.001f
                    ? (pawn.pather.nextCell.ToVector3Shifted() * mp + shifted * (1f - mp))
                    : shifted;
                FieldAccess.TweenerPos(__instance) = approx;
                FieldAccess.TweenerLastSpringPos(__instance) = approx;
                FieldAccess.TweenerLastDrawFrame(__instance) = curFrame;
                FieldAccess.TweenerLastDrawTick(__instance) = ticksGame;
                return false;
            }
        }
        return true;
    }

    public static bool ProcessPostTickVisualsPrefix(Pawn_DrawTracker __instance, int ticksPassed)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _hasExternalPostTickVisualsPatch || __instance == null) return true;
        Pawn pawn = FieldAccess.DrawTrackerPawn(__instance);
        if (pawn == null || !pawn.Spawned || pawn.GetType() != typeof(Pawn) || WorldComponent_GravshipController.GravshipRenderInProgess)
        {
            return true;
        }
        Map map = pawn.Map;
        if (map != null && FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
            if (data != null && data.PreparedTick == ticksGame && (!data.IsCurrentDrawnMap || !data.PaddedCameraRect.ExpandedBy(4).Contains(pawn.Position)))
            {
                FieldAccess.DrawTrackerJitterer(__instance)?.ProcessPostTickVisuals(ticksPassed);
                __instance.leaner?.ProcessPostTickVisuals(ticksPassed);
                __instance.renderer?.ProcessPostTickVisuals(ticksPassed);
                return false;
            }
        }
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int PortraitSlotIdx(int pawnId) => ((int)(((uint)pawnId * 2654435761u) >> 20)) & 4095;

    public static void OnPortraitDirty(Pawn pawn)
    {
        if (pawn != null)
        {
            ref PortraitFastSlot slot = ref PortraitFastCache[PortraitSlotIdx(pawn.thingIDNumber)];
            slot.Pawn = null;
            slot.PawnId = 0;
        }
    }

    public static void OnPortraitsCleared() => Array.Clear(PortraitFastCache, 0, PortraitFastCache.Length);

    public static bool PortraitsCacheGetPrefix(
        Pawn pawn,
        Vector2 size,
        Rot4 rotation,
        Vector3 cameraOffset,
        float cameraZoom,
        bool supersample,
        bool compensateForUIScale,
        bool renderHeadgear,
        bool renderClothes,
        System.Collections.Generic.IReadOnlyDictionary<Apparel, Color> overrideApparelColors,
        Color? overrideHairColor,
        bool stylingStation,
        PawnHealthState? healthStateOverride,
        ref RenderTexture __result,
        out bool __state)
    {
        __state = false;
        if (!RimTurboMod.Settings.enableOptimizations ||
            _hasExternalPortraitsCacheGetPatch ||
            pawn == null ||
            rotation != Rot4.South ||
            !supersample ||
            !compensateForUIScale ||
            !renderHeadgear ||
            !renderClothes ||
            overrideApparelColors != null ||
            overrideHairColor.HasValue ||
            stylingStation ||
            healthStateOverride.HasValue ||
            pawn.Drawer?.renderer?.flasher?.FlashingNowOrRecently == true ||
            Mathf.Abs(size.x - ColonistBarColonistDrawer.PawnTextureSize.x) > 0.01f ||
            Mathf.Abs(size.y - ColonistBarColonistDrawer.PawnTextureSize.y) > 0.01f ||
            Mathf.Abs(cameraZoom - 1.28205f) > 0.001f ||
            cameraOffset != ColonistBarColonistDrawer.PawnTextureCameraOffset)
        {
            return true;
        }

        float nowTime = Time.time;
        float uiScale = Prefs.UIScale;
        PawnHealthState curHealthState = pawn.health.State;
        ref PortraitFastSlot slot = ref PortraitFastCache[PortraitSlotIdx(pawn.thingIDNumber)];
        if (ReferenceEquals(slot.Pawn, pawn) &&
            slot.PawnId == pawn.thingIDNumber &&
            slot.HealthState == curHealthState &&
            slot.UiScale == uiScale &&
            nowTime <= slot.ExpireRealtime &&
            nowTime >= slot.ExpireRealtime - 0.25f &&
            slot.Texture != null &&
            slot.Texture.IsCreated())
        {
            __result = slot.Texture;
            return false;
        }

        __state = true;
        return true;
    }

    public static void PortraitsCacheGetPostfix(Pawn pawn, RenderTexture __result, bool __state)
    {
        if (!__state || pawn == null || __result == null) return;
        ref PortraitFastSlot slot = ref PortraitFastCache[PortraitSlotIdx(pawn.thingIDNumber)];
        slot.Pawn = pawn;
        slot.PawnId = pawn.thingIDNumber;
        slot.HealthState = pawn.health.State;
        slot.UiScale = Prefs.UIScale;
        slot.ExpireRealtime = Time.time + 0.2f; // Strictly < 1.0s PortraitsCache.CachedPortrait.CacheDuration even across GC/frame spikes!
        slot.Texture = __result;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void EnsureExternalBarPatchFlags()
    {
        int curFrame = RealTime.frameCount;
        if (_externalBarPatchesResolved && curFrame == _lastExternalPatchCheckFrame)
        {
            return;
        }
        _lastExternalPatchCheckFrame = curFrame;
        ModCompatibility.FlushExternalPatchFlagsIfDirty();
        if (!_externalBarPatchesResolved)
        {
            EnsureExternalBarPatchFlagsSlow(curFrame);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void EnsureExternalBarPatchFlagsSlow(int curFrame)
    {
        ComputeExternalBarPatchFlags();
        _lastExternalPatchCheckFrame = curFrame;
        if (StaticConstructorOnStartupUtility.coreStaticAssetsLoaded && !LongEventHandler.AnyEventNowOrWaiting)
        {
            _externalBarPatchesResolved = true;
        }
    }

    public static void RefreshExternalBarPatchFlags()
    {
        ComputeExternalBarPatchFlags();
        _lastExternalPatchCheckFrame = RealTime.frameCount;
        _externalBarPatchesResolved = true;
    }

    private static void ComputeExternalBarPatchFlags()
    {
        _miDrawColonist ??= AccessTools.Method(typeof(ColonistBarColonistDrawer), nameof(ColonistBarColonistDrawer.DrawColonist),
            new[] { typeof(Rect), typeof(Pawn), typeof(Map), typeof(bool), typeof(bool) });
        _miDrawIcons ??= AccessTools.Method(typeof(ColonistBarColonistDrawer), "DrawIcons", new[] { typeof(Rect), typeof(Pawn) });
        _invokeDrawIcons ??= _miDrawIcons?.CreateDelegate<Action<ColonistBarColonistDrawer, Rect, Pawn>>();
        _miDrawPawnLabelVec ??= AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawPawnLabel),
            new[] { typeof(Pawn), typeof(Vector2), typeof(float), typeof(float), typeof(System.Collections.Generic.Dictionary<string, string>), typeof(GameFont), typeof(bool), typeof(bool) });
        _miDrawPawnLabelRect ??= AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawPawnLabel),
            new[] { typeof(Pawn), typeof(Rect), typeof(float), typeof(float), typeof(System.Collections.Generic.Dictionary<string, string>), typeof(GameFont), typeof(bool), typeof(bool) });
        _miColonistBarOnGui ??= AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI));
        _miWidgetsThingIcon ??= AccessTools.Method(typeof(Widgets), nameof(Widgets.ThingIcon),
            new[] { typeof(Rect), typeof(Thing), typeof(float), typeof(Rot4?), typeof(bool), typeof(float), typeof(bool) });
        _miMapBeforeOnGui ??= AccessTools.Method(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_BeforeMainTabs));
        _miThingOverlaysOnGui ??= AccessTools.Method(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI));
        _miMouseoverOnGui ??= AccessTools.Method(typeof(MouseoverReadout), nameof(MouseoverReadout.MouseoverReadoutOnGUI));
        _miGlobalControlsOnGui ??= AccessTools.Method(typeof(GlobalControls), nameof(GlobalControls.GlobalControlsOnGUI));
        _miDoTimespeedControls ??= AccessTools.Method(typeof(GlobalControlsUtility), nameof(GlobalControlsUtility.DoTimespeedControls));
        _miResourceReadoutOnGui ??= AccessTools.Method(typeof(ResourceReadout), nameof(ResourceReadout.ResourceReadoutOnGUI));
        _miMapGizmoOnGui ??= AccessTools.Method(typeof(MapGizmoUtility), nameof(MapGizmoUtility.MapUIOnGUI));
        _miMapAfterOnGui ??= AccessTools.Method(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_AfterMainTabs));
        _miEnvStatsOnGui ??= AccessTools.Method(typeof(EnvironmentStatsDrawer), nameof(EnvironmentStatsDrawer.EnvironmentStatsOnGUI));
        _miMainButtonsOnGui ??= AccessTools.Method(typeof(MainButtonsRoot), nameof(MainButtonsRoot.MainButtonsOnGUI));
        _miAlertsOnGui ??= AccessTools.Method(typeof(AlertsReadout), nameof(AlertsReadout.AlertsReadoutOnGUI));
        _miCfgDrawPawnList ??= AccessTools.Method(typeof(Page_ConfigureStartingPawns), "DrawPawnList", new[] { typeof(Rect) });
        _miDrawDynamicThings ??= AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings));
        _miTickRateMultiplier ??= AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TickRateMultiplier));
        _miPortraitsCacheGet ??= AccessTools.Method(typeof(PortraitsCache), nameof(PortraitsCache.Get));
        _miPreDrawPosCalc ??= AccessTools.Method(typeof(PawnTweener), nameof(PawnTweener.PreDrawPosCalculation));
        _miDrawTrackerPostTickVis ??= AccessTools.Method(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.ProcessPostTickVisuals));
        _miPawnPostTickVis ??= AccessTools.Method(typeof(Pawn), nameof(Pawn.ProcessPostTickVisuals));
        _miGlowGridUpdateFirst ??= AccessTools.Method(typeof(GlowGrid), nameof(GlowGrid.GlowGridUpdate_First));
        _miIdeoGetRole ??= AccessTools.Method(typeof(Ideo), nameof(Ideo.GetRole), new[] { typeof(Pawn) });
        _miFireIsBurning ??= AccessTools.Method(typeof(FireUtility), nameof(FireUtility.IsBurning), new[] { typeof(Thing) });
        _miMoodThresholdFor ??= AccessTools.Method(typeof(MoodThresholdExtensions), nameof(MoodThresholdExtensions.CurrentMoodThresholdFor), new[] { typeof(Pawn) });
        _miShouldSpawnMotes ??= AccessTools.Method(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), new[] { typeof(IntVec3), typeof(Map), typeof(bool) });
        _miMakeMote ??= AccessTools.Method(typeof(SubEffecter_Sprayer), "MakeMote");
        _miSubEffProgressBar ??= AccessTools.Method(typeof(SubEffecter_ProgressBar), nameof(SubEffecter_ProgressBar.SubEffectTick));
        _miSubEffInteractSymbol ??= AccessTools.Method(typeof(SubEffecter_InteractSymbol), nameof(SubEffecter_InteractSymbol.SubEffectTick));
        _miMoteProgressBarDrawAt ??= AccessTools.Method(typeof(MoteProgressBar), "DrawAt", new[] { typeof(Vector3), typeof(bool) });
        _miMoteProgressBarOnlyClosest ??= AccessTools.PropertyGetter(typeof(MoteProgressBar), "OnlyShowForClosestZoom");

        _hasExternalDrawColonistPatch = HasExternalHarmonyPatch(_miDrawColonist);
        _hasExternalDrawIconsPatch = HasExternalHarmonyPatch(_miDrawIcons);
        _hasExternalDrawPawnLabelPatch =
            HasExternalHarmonyPatch(_miDrawPawnLabelVec) ||
            HasExternalHarmonyPatch(_miDrawPawnLabelRect) ||
            HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.LabelShort))) ||
            HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.LabelNoCount))) ||
            HasExternalHarmonyPatch(AccessTools.PropertyGetter(typeof(Entity), nameof(Entity.LabelShortCap)));
        _hasExternalColonistBarOnGuiPatch = HasExternalHarmonyPatch(_miColonistBarOnGui);
        _hasExternalWeaponThingIconPatch = HasExternalHarmonyPatch(_miWidgetsThingIcon);
        _hasExternalMapBeforeLayoutPatch = _hasExternalColonistBarOnGuiPatch ||
                                           HasExternalHarmonyPatch(_miMapBeforeOnGui) ||
                                           HasExternalHarmonyPatch(_miThingOverlaysOnGui) ||
                                           HasExternalHarmonyPatch(_miMouseoverOnGui) ||
                                           HasExternalHarmonyPatch(_miGlobalControlsOnGui) ||
                                           HasExternalHarmonyPatch(_miDoTimespeedControls) ||
                                           HasExternalHarmonyPatch(_miResourceReadoutOnGui) ||
                                           HasExternalHarmonyPatch(_miMapGizmoOnGui);
        _hasExternalMapAfterLayoutPatch = HasExternalHarmonyPatch(_miMapAfterOnGui) || HasExternalHarmonyPatch(_miEnvStatsOnGui);
        _hasExternalMainButtonsLayoutPatch = HasExternalHarmonyPatch(_miMainButtonsOnGui);
        _hasExternalAlertsGuiLayoutPatch = HasExternalHarmonyPatch(_miAlertsOnGui);
        _hasExternalCfgDrawPawnListPatch = HasExternalHarmonyPatch(_miCfgDrawPawnList);
        // Postfixes on DrawDynamicThings (e.g. Camera+ DotDrawer.DrawDots) still execute when our Prefix returns false!
        _hasExternalDrawDynamicThingsPatch = ModCompatibility.HasExternalPrefixOrTranspiler(_miDrawDynamicThings);
        _hasExternalTickRateMultiplierPatch = HasExternalHarmonyPatch(_miTickRateMultiplier);
        _hasExternalPortraitsCacheGetPatch = HasExternalHarmonyPatch(_miPortraitsCacheGet);
        _hasExternalPreDrawPosPatch = HasExternalHarmonyPatch(_miPreDrawPosCalc);
        _hasExternalPostTickVisualsPatch = HasExternalHarmonyPatch(_miDrawTrackerPostTickVis) || HasExternalHarmonyPatch(_miPawnPostTickVis);
        _hasExternalGlowGridPatch = ModCompatibility.HasExternalPrefixOrTranspiler(_miGlowGridUpdateFirst);
        _hasExternalIdeoGetRolePatch = HasExternalHarmonyPatch(_miIdeoGetRole);
        _hasExternalIsBurningPatch = HasExternalHarmonyPatch(_miFireIsBurning);
        _hasExternalMoodThreshPatch = HasExternalHarmonyPatch(_miMoodThresholdFor);
        _hasExternalShouldSpawnMotesPatch = HasExternalHarmonyPatch(_miShouldSpawnMotes);
        _hasExternalMakeMotePatch = HasExternalHarmonyPatch(_miMakeMote);
        _hasExternalProgressBarPatch = HasExternalHarmonyPatch(_miSubEffProgressBar);
        _hasExternalInteractSymbolPatch = HasExternalHarmonyPatch(_miSubEffInteractSymbol);
        _hasExternalMoteProgressBarPatch = HasExternalHarmonyPatch(_miMoteProgressBarDrawAt) || HasExternalHarmonyPatch(_miMoteProgressBarOnlyClosest);
        SpatialChunkIndex.RefreshExternalPatchFlags();
    }

    private static bool HasExternalHarmonyPatch(MethodBase method)
    {
        if (method == null) return false;
        Patches info = Harmony.GetPatchInfo(method);
        if (info == null) return false;
        return HasPatchFromExternalOwner(info.Prefixes) ||
               HasPatchFromExternalOwner(info.Postfixes) ||
               HasPatchFromExternalOwner(info.Transpilers) ||
               HasPatchFromExternalOwner(info.Finalizers) ||
               HasPatchFromExternalOwner(info.InnerPrefixes) ||
               HasPatchFromExternalOwner(info.InnerPostfixes) ||
               HasPatchFromExternalOwner(info.InnerFinalizers);
    }

    private static bool HasPatchFromExternalOwner(IList<Patch> patches)
    {
        if (patches == null) return false;
        for (int i = 0; i < patches.Count; i++)
        {
            Patch p = patches[i];
            if (p != null && !string.Equals(p.owner, RimTurboHarmonyId, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public static bool DrawPawnLabelVecPrefix(
        Pawn pawn,
        Vector2 pos,
        float alpha,
        float truncateToWidth,
        System.Collections.Generic.Dictionary<string, string> truncatedLabelsCache,
        GameFont font,
        bool alwaysDrawBg,
        bool alignCenter)
    {
        if (!RimTurboMod.Settings.enableOptimizations || pawn == null || !alignCenter)
        {
            return true;
        }
        EnsureExternalBarPatchFlags();
        if (_hasExternalDrawPawnLabelPatch)
        {
            return true;
        }

        bool disableTiny = Prefs.DisableTinyText;
        float uiScale = Prefs.UIScale;
        int uiScaleBits = BitConverter.SingleToInt32Bits(uiScale);
        bool mutantTurned = pawn.IsMutant && pawn.mutant.HasTurned;
        byte flags = (byte)(((int)font & 0x7) | (disableTiny ? 0x8 : 0) | (Text.TinyFontSupported ? 0x10 : 0) | (mutantTurned ? 0x20 : 0));
        int truncBits = BitConverter.SingleToInt32Bits(truncateToWidth);
        int curFrame = RealTime.frameCount;
        Name nameObj = pawn.Name;
        string rawNick = nameObj is NameTriple nt ? nt.Nick : (nameObj is NameSingle ns ? ns.Name : nameObj?.ToStringShort);
        short extraKey = nameObj == null
            ? (short)((pawn.kindDef?.shortHash ?? 0) ^ ((pawn.ageTracker?.CurLifeStageIndex ?? 0) << 11) ^ ((int)pawn.gender << 14))
            : (pawn.IsMutant && pawn.mutant?.Def != null ? (short)pawn.mutant.Def.shortHash : (short)0);
        int idx = ((int)((((uint)pawn.thingIDNumber * 2654435761u) ^ ((uint)truncBits * 2246822519u)) >> 19)) & 8191;
        ref PawnLabelCacheSlot slot = ref LabelCache[idx];

        string label;
        float labelWidth;
        if (ReferenceEquals(slot.Pawn, pawn) &&
            slot.PawnId == pawn.thingIDNumber &&
            slot.TruncateBits == truncBits &&
            slot.UiScaleBits == uiScaleBits &&
            slot.ExtraKey == extraKey &&
            slot.FontAndFlags == flags &&
            ReferenceEquals(slot.NameObj, nameObj) &&
            slot.RawNick == rawNick &&
            curFrame <= slot.ExpireFrame &&
            curFrame >= slot.ExpireFrame - 120 &&
            slot.Truncated != null)
        {
            label = slot.Truncated;
            labelWidth = slot.Width;
        }
        else
        {
            GameFont prevFont = Text.Font;
            Text.Font = font;
            string rawLabel = pawn.LabelShortCap;
            if (font == GameFont.Tiny && truncateToWidth >= 9990f)
            {
                float fullW = Text.CalcSize(rawLabel).x;
                if (fullW <= truncateToWidth)
                {
                    if (truncatedLabelsCache != null && !truncatedLabelsCache.ContainsKey(rawLabel))
                    {
                        truncatedLabelsCache.Add(rawLabel, rawLabel);
                    }
                    label = rawLabel;
                    labelWidth = fullW;
                }
                else
                {
                    label = rawLabel.Truncate(truncateToWidth, truncatedLabelsCache);
                    labelWidth = Text.CalcSize(label).x;
                }
            }
            else
            {
                label = rawLabel.Truncate(truncateToWidth, truncatedLabelsCache);
                labelWidth = Text.CalcSize(label).x;
            }
            if (Math.Abs(Math.Round(uiScale) - (double)uiScale) > 1.401298464324817E-45)
            {
                labelWidth += 0.5f;
            }
            if (labelWidth < 20f)
            {
                labelWidth = 20f;
            }
            Text.Font = prevFont;

            slot.Pawn = pawn;
            slot.PawnId = pawn.thingIDNumber;
            slot.TruncateBits = truncBits;
            slot.UiScaleBits = uiScaleBits;
            slot.ExtraKey = extraKey;
            slot.FontAndFlags = flags;
            slot.NameObj = nameObj;
            slot.RawNick = rawNick;
            slot.Truncated = label;
            slot.Width = labelWidth;
            slot.ExpireFrame = curFrame + 120;
        }

        float bgExtra = disableTiny ? 6f : 4f;
        float bgHeight = disableTiny ? 16f : 12f;
        Rect bgRect = new Rect(pos.x - labelWidth * 0.5f - bgExtra, pos.y, labelWidth + bgExtra * 2f, bgHeight);

        GUI.color = new Color(1f, 1f, 1f, alpha);
        Text.Font = font;
        float summaryHealth = pawn.health.summaryHealth.SummaryHealthPercent;
        if (alwaysDrawBg || summaryHealth < 0.999f)
        {
            GUI.DrawTexture(bgRect, TexUI.GrayTextBG);
        }
        if (summaryHealth < 0.999f)
        {
            Widgets.FillableBar(bgRect.ContractedBy(1f), summaryHealth, GenMapUI.OverlayHealthTex, BaseContent.ClearTex, doBorder: false);
        }

        Color nameColor = PawnNameColorUtility.PawnNameColorOf(pawn);
        nameColor.a = alpha;
        GUI.color = nameColor;
        Text.Anchor = TextAnchor.UpperCenter;
        Rect lblRect = new Rect(bgRect.center.x - labelWidth * 0.5f, bgRect.y - 2f, labelWidth, 100f);
        Widgets.Label(lblRect, label);
        if (pawn.Drafted)
        {
            Widgets.DrawLineHorizontal(bgRect.center.x - labelWidth * 0.5f, bgRect.y + 11f + (Text.TinyFontSupported ? 0f : 3f), labelWidth);
        }
        GUI.color = Color.white;
        Text.Anchor = TextAnchor.UpperLeft;
        return false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> MapCompOverridesOnGui = new();

    public static bool MapInterfaceBeforeOnGUIPrefix()
    {
        if (!RimTurboMod.Settings.enableOptimizations || Event.current?.type != EventType.Layout) return true;
        EnsureExternalBarPatchFlags();
        if (_hasExternalMapBeforeLayoutPatch) return true;
        Map curMap = Find.CurrentMap;
        if (curMap?.components != null)
        {
            var comps = curMap.components;
            for (int i = 0; i < comps.Count; i++)
            {
                MapComponent mc = comps[i];
                if (mc != null && MapCompOverridesOnGui.GetOrAdd(mc.GetType(), static t =>
                {
                    var m = t.GetMethod(nameof(MapComponent.MapComponentOnGUI), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    return m != null && m.DeclaringType != typeof(MapComponent);
                }))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static bool MapInterfaceAfterOnGUIPrefix()
    {
        if (!RimTurboMod.Settings.enableOptimizations || Event.current?.type != EventType.Layout) return true;
        EnsureExternalBarPatchFlags();
        return _hasExternalMapAfterLayoutPatch;
    }

    public static bool MainButtonsOnGUIPrefix()
    {
        if (!RimTurboMod.Settings.enableOptimizations || Event.current?.type != EventType.Layout) return true;
        EnsureExternalBarPatchFlags();
        return _hasExternalMainButtonsLayoutPatch;
    }

    public static bool AlertsReadoutOnGUIPrefix()
    {
        if (!RimTurboMod.Settings.enableOptimizations || Event.current?.type != EventType.Layout) return true;
        EnsureExternalBarPatchFlags();
        return _hasExternalAlertsGuiLayoutPatch;
    }

    public static bool ShouldSpawnMotesAtPrefix(IntVec3 loc, Map map, bool drawOffscreen, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _hasExternalShouldSpawnMotesPatch) return true;
        if (map == null || map != Find.CurrentMap || !loc.InBounds(map))
        {
            __result = false;
            return false;
        }
        if (drawOffscreen)
        {
            __result = true;
            return false;
        }
        if (FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
            if (data != null && data.PreparedTick == ticksGame && data.IsCurrentDrawnMap)
            {
                __result = data.PaddedCameraRect.ExpandedBy(4).Contains(loc);
                return false;
            }
        }
        return true;
    }

    public static bool ColonistBarOnGUIPrefix()
    {
        if (!RimTurboMod.Settings.enableOptimizations) return true;
        EnsureExternalBarPatchFlags();
        if (_hasExternalColonistBarOnGuiPatch) return true;
        Event ev = Event.current;
        if (ev == null) return true;
        EventType et = ev.type;
        if (et == EventType.Repaint || et == EventType.MouseDown || et == EventType.MouseUp || ev.rawType == EventType.MouseUp || ReorderableWidget.Dragging)
        {
            return true;
        }
        return false;
    }

    public static bool CurrentMoodThresholdForPrefix(Pawn pawn, ref MoodThreshold __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _hasExternalMoodThreshPatch || pawn == null) return true;
        Pawn_MindState ms = pawn.mindState;
        if (ms == null || pawn.MentalStateDef != null || !ms.mentalBreaker.CanDoRandomMentalBreaks)
        {
            __result = MoodThreshold.None;
            return false;
        }
        Need_Mood mood = pawn.needs?.mood;
        float curMood = mood != null ? mood.CurLevel : 0.5f;
        int moodBits = BitConverter.SingleToInt32Bits(curMood);
        int ver = FastStatCache.GetThingVersion(pawn);
        ushort epoch = FastStatCache.GlobalEpoch;
        bool blocked = ms.mentalStateHandler.MentalBreaksBlocked();
        bool hasTick = FieldAccess.TryGetPlayingTicks(out int ticksGame);
        ref MoodThreshFastSlot mSlot = ref MoodThreshCache[pawn.thingIDNumber & 4095];
        if (hasTick &&
            mSlot.PawnId == pawn.thingIDNumber &&
            mSlot.Version == ver &&
            mSlot.Epoch == epoch &&
            mSlot.Blocked == blocked &&
            mSlot.MoodBits == moodBits &&
            FieldAccess.IsTickValid(ticksGame, mSlot.ExpireTick, 120))
        {
            __result = mSlot.Result;
            return false;
        }

        float minor = pawn.GetStatValue(StatDefOf.MentalBreakThreshold);
        MoodThreshold computed;
        if (curMood >= minor || blocked)
        {
            computed = MoodThreshold.None;
        }
        else if (curMood < minor * (1f / 7f))
        {
            computed = MoodThreshold.Extreme;
        }
        else if (curMood < minor * 0.5714286f)
        {
            computed = MoodThreshold.Major;
        }
        else
        {
            computed = MoodThreshold.Minor;
        }

        if (hasTick)
        {
            mSlot.PawnId = pawn.thingIDNumber;
            mSlot.Version = ver;
            mSlot.Epoch = epoch;
            mSlot.Blocked = blocked;
            mSlot.MoodBits = moodBits;
            mSlot.ExpireTick = ticksGame + 120;
            mSlot.Result = computed;
        }
        __result = computed;
        return false;
    }

    private static void TryPatchPostfix(Harmony harmony, Type targetType, string methodName, string postfixName)
    {
        var mi = AccessTools.Method(targetType, methodName);
        if (mi != null)
        {
            harmony.Patch(mi, postfix: new HarmonyMethod(typeof(OverlayAndSpeedPatches), postfixName));
        }
    }

    public static void OnPawnRoleChanged(Pawn __0)
    {
        BumpRoleEpoch();
        if (__0 != null)
        {
            FastStatCache.BumpThingVersion(__0);
            FastPawnTickPatches.InvalidatePawnWorkTags(__0);
        }
    }

    public static void OnRoleSingleRecachePrefix(Precept_RoleSingle __instance, out (bool active, Pawn pawn) __state)
    {
        __state = __instance != null ? (__instance.Active, __instance.ChosenPawnValue) : default;
    }

    public static void OnRoleSingleRecachePostfix(Precept_RoleSingle __instance, (bool active, Pawn pawn) __state)
    {
        if (__instance != null && (__instance.Active != __state.active || !ReferenceEquals(__instance.ChosenPawnValue, __state.pawn)))
        {
            BumpRoleEpoch();
            if (__state.pawn != null) FastStatCache.BumpThingVersion(__state.pawn);
            Pawn cur = __instance.ChosenPawnValue;
            if (cur != null && !ReferenceEquals(cur, __state.pawn)) FastStatCache.BumpThingVersion(cur);
        }
    }

    public static void OnRoleMultiRecachePrefix(Precept_RoleMulti __instance, out (bool active, int count) __state)
    {
        __state = __instance != null ? (__instance.Active, __instance.chosenPawns?.Count ?? 0) : default;
    }

    public static void OnRoleMultiRecachePostfix(Precept_RoleMulti __instance, (bool active, int count) __state)
    {
        if (__instance != null && (__instance.Active != __state.active || (__instance.chosenPawns?.Count ?? 0) != __state.count))
        {
            BumpRoleEpoch();
        }
    }

    public static void OnRoleRecached() => BumpRoleEpoch();

    public static void OnPawnIdeoChanged(Pawn_IdeoTracker __instance)
    {
        BumpRoleEpochOnly();
        Pawn pawn = __instance != null ? AccessPawnFromIdeoTracker(__instance) : null;
        if (pawn != null)
        {
            FastStatCache.BumpThingVersion(pawn);
            FastPawnTickPatches.InvalidatePawnWorkTags(pawn);
        }
        else
        {
            FastPawnTickPatches.InvalidateAllWorkTags();
            FastStatCache.BumpGlobalEpoch();
        }
    }

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "pawn")]
    private static extern ref Pawn AccessPawnFromIdeoTracker(Pawn_IdeoTracker instance);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "pawnLabelsCache")]
    private static extern ref System.Collections.Generic.Dictionary<string, string> DrawerLabelsCache(ColonistBarColonistDrawer instance);

    private static bool EnsureBarIcons()
    {
        if (_barIconsResolved) return _texSleeping != null && _texMoodBG != null;
        _barIconsResolved = true;
        try
        {
            Type t = typeof(ColonistBarColonistDrawer);
            _texFormingCaravan = AccessTools.Field(t, "Icon_FormingCaravan")?.GetValue(null) as Texture2D;
            _texMentalNonAggro = AccessTools.Field(t, "Icon_MentalStateNonAggro")?.GetValue(null) as Texture2D;
            _texMentalAggro = AccessTools.Field(t, "Icon_MentalStateAggro")?.GetValue(null) as Texture2D;
            _texMedicalRest = AccessTools.Field(t, "Icon_MedicalRest")?.GetValue(null) as Texture2D;
            _texSleeping = AccessTools.Field(t, "Icon_Sleeping")?.GetValue(null) as Texture2D;
            _texFleeing = AccessTools.Field(t, "Icon_Fleeing")?.GetValue(null) as Texture2D;
            _texAttacking = AccessTools.Field(t, "Icon_Attacking")?.GetValue(null) as Texture2D;
            _texIdle = AccessTools.Field(t, "Icon_Idle")?.GetValue(null) as Texture2D;
            _texBurning = AccessTools.Field(t, "Icon_Burning")?.GetValue(null) as Texture2D;
            _texInspired = AccessTools.Field(t, "Icon_Inspired")?.GetValue(null) as Texture2D;
            _texMoodBG = AccessTools.Field(t, "MoodBGTex")?.GetValue(null) as Texture2D;
            _texMoodAtlas = AccessTools.Field(t, "MoodAtlas")?.GetValue(null) as Texture2D;
            _texDeadColonist = AccessTools.Field(t, "DeadColonistTex")?.GetValue(null) as Texture2D;
            _texMoodGradient = AccessTools.Field(t, "MoodGradient")?.GetValue(null) as Texture2D;
        }
        catch
        {
            _texSleeping = null;
        }
        return _texSleeping != null && _texMoodBG != null;
    }

    public static bool ColonistBarDrawColonistPrefix(ColonistBarColonistDrawer __instance, Rect rect, Pawn colonist, Map pawnMap, bool highlight, bool reordering)
    {
        if (!RimTurboMod.Settings.enableOptimizations || __instance == null || colonist == null)
        {
            return true;
        }
        EnsureExternalBarPatchFlags();
        if (_hasExternalDrawColonistPatch || !EnsureBarIcons())
        {
            return true;
        }

        ColonistBar bar = UI.ColonistBarGrouping.TryGetPlayColonistBar();
        if (bar == null) return true;

        float alpha = bar.GetEntryRectAlpha(rect);
        bool showMood = Prefs.VisibleMood && colonist.needs?.mood != null && colonist.mindState.mentalBreaker.CanDoRandomMentalBreaks && !colonist.Dead && !colonist.Downed;
        MoodThreshold moodThreshold = MoodThreshold.None;
        if (_hasExternalMoodThreshPatch)
        {
            moodThreshold = MoodThresholdExtensions.CurrentMoodThresholdFor(colonist);
        }
        else
        {
            CurrentMoodThresholdForPrefix(colonist, ref moodThreshold);
        }
        Color moodColor = moodThreshold != MoodThreshold.None ? moodThreshold.GetColor() : Color.clear;
        moodColor.a *= alpha;

        bool worldSelected = WorldRendererUtility.WorldSelected;
        if (pawnMap == null)
        {
            if (!worldSelected) alpha = Mathf.Min(alpha, 0.4f);
        }
        else if (pawnMap != Find.CurrentMap || worldSelected)
        {
            alpha = Mathf.Min(alpha, 0.4f);
        }
        if (reordering) alpha *= 0.5f;

        Color baseColor = new Color(1f, 1f, 1f, alpha);
        GUI.color = baseColor;

        if (showMood && moodThreshold >= MoodThreshold.Major && alpha >= 1f)
        {
            float exp = moodThreshold.EdgeExpansion();
            if (exp > 0f)
            {
                GUI.color = moodColor;
                Widgets.DrawAtlas(rect.ExpandedBy(exp), _texMoodAtlas);
                GUI.color = baseColor;
            }
        }

        GUI.DrawTexture(rect, ColonistBar.BGTex);
        if (colonist.needs?.mood != null)
        {
            Rect position = rect.ContractedBy(2f);
            float h = position.height * colonist.needs.mood.CurLevelPercentage;
            position.yMin = position.yMax - h;
            position.height = h;
            GUI.DrawTexture(position, _texMoodBG);
        }

        if (showMood && alpha >= 1f)
        {
            float transparency = moodThreshold < MoodThreshold.Major ? 0.1f : 0.15f;
            GUI.color = moodThreshold == MoodThreshold.None ? new Color(0f, 0f, 0f, transparency) : moodColor.ToTransparent(transparency);
            GUI.DrawTexture(rect, BaseContent.WhiteTex);
            GUI.color = baseColor;
        }

        if (highlight)
        {
            int thickness = rect.width <= 22f ? 2 : 3;
            GUI.color = Color.white;
            Widgets.DrawBox(rect, thickness);
            GUI.color = baseColor;
        }

        float barScale = bar.Scale;
        if (!worldSelected)
        {
            Selector sel = Find.Selector;
            if (sel != null && sel.NumSelected > 0 && (colonist.Dead ? sel.SelectedObjects.Contains(colonist.Corpse) : sel.SelectedObjects.Contains(colonist)))
            {
                Rect rect2 = rect.ContractedBy(-2f * barScale);
                Thing target = colonist.Dead ? (Thing)colonist.Corpse : colonist;
                SelectionDrawerUtility.DrawSelectionOverlayOnGUI(target, rect2, 0.4f * barScale, 20f * barScale);
            }
        }
        else if (colonist.IsCaravanMember())
        {
            Caravan car = colonist.GetCaravan();
            if (Find.WorldSelector.IsSelected(car))
            {
                Rect rect2 = rect.ContractedBy(-2f * barScale);
                SelectionDrawerUtility.DrawSelectionOverlayOnGUI(car, rect2, 0.4f * barScale, 20f * barScale);
            }
        }

        Vector2 scaledTexSize = ColonistBarColonistDrawer.PawnTextureSize * barScale;
        Rect texRect = new Rect(rect.x + 1f, rect.y - (scaledTexSize.y - bar.Size.y) - 1f, scaledTexSize.x, scaledTexSize.y).ContractedBy(1f);

        RenderTexture portraitTex = null;
        float nowTime = Time.time;
        float uiScale = Prefs.UIScale;
        PawnHealthState curHealthState = colonist.health.State;
        ref PortraitFastSlot pSlot = ref PortraitFastCache[PortraitSlotIdx(colonist.thingIDNumber)];
        if (colonist.Drawer?.renderer?.flasher?.FlashingNowOrRecently != true &&
            ReferenceEquals(pSlot.Pawn, colonist) &&
            pSlot.PawnId == colonist.thingIDNumber &&
            pSlot.HealthState == curHealthState &&
            pSlot.UiScale == uiScale &&
            nowTime <= pSlot.ExpireRealtime &&
            nowTime >= pSlot.ExpireRealtime - 0.25f &&
            pSlot.Texture != null &&
            pSlot.Texture.IsCreated())
        {
            portraitTex = pSlot.Texture;
        }
        else
        {
            portraitTex = PortraitsCache.Get(colonist, ColonistBarColonistDrawer.PawnTextureSize, Rot4.South, ColonistBarColonistDrawer.PawnTextureCameraOffset, 1.28205f);
        }
        GUI.DrawTexture(texRect, portraitTex);

        // Skip BeginGroup/DrawTexture/EndGroup when MoodThreshold.None (vanilla drew MoodGradient with alpha == 0f!)
        if (showMood && moodThreshold != MoodThreshold.None)
        {
            Rect rect3 = rect.ContractedBy(1f);
            Widgets.BeginGroup(rect3);
            Rect pos2 = rect3.AtZero();
            pos2.yMin = pos2.yMax - 35f;
            GUI.color = moodColor;
            GUI.DrawTexture(pos2, _texMoodGradient);
            GUI.color = baseColor;
            Widgets.EndGroup();
        }

        GUI.color = new Color(1f, 1f, 1f, alpha * 0.8f);
        if (_hasExternalDrawIconsPatch && _invokeDrawIcons != null)
        {
            _invokeDrawIcons(__instance, rect, colonist);
        }
        else
        {
            ColonistBarDrawIconsPrefix(rect, colonist);
        }
        GUI.color = baseColor;

        if (colonist.Dead)
        {
            GUI.DrawTexture(rect, _texDeadColonist);
        }

        Vector2 lblPos = new Vector2(rect.center.x, rect.yMax - 4f * barScale);
        float truncWidth = rect.width + bar.SpaceBetweenColonistsHorizontal - 2f;
        if (_hasExternalDrawPawnLabelPatch)
        {
            GenMapUI.DrawPawnLabel(colonist, lblPos, alpha, truncWidth, DrawerLabelsCache(__instance));
        }
        else
        {
            DrawPawnLabelVecPrefix(colonist, lblPos, alpha, truncWidth, DrawerLabelsCache(__instance), GameFont.Tiny, alwaysDrawBg: true, alignCenter: true);
        }
        Text.Font = GameFont.Small;
        GUI.color = Color.white;
        return false;
    }

    public static bool ColonistBarDrawIconsPrefix(Rect rect, Pawn colonist)
    {
        if (!RimTurboMod.Settings.enableOptimizations || colonist == null) return true;
        EnsureExternalBarPatchFlags();
        if (_hasExternalDrawIconsPatch) return true;
        if (colonist.Dead) return false;
        if (!EnsureBarIcons()) return true;

        int n = 0;
        Job curJob = colonist.CurJob;
        bool attacking = false;
        if (curJob != null)
        {
            JobDef jd = curJob.def;
            if (jd == JobDefOf.AttackMelee || jd == JobDefOf.AttackStatic)
            {
                attacking = true;
            }
            else if (jd == JobDefOf.Wait_Combat && colonist.stances?.curStance is Stance_Busy sb && sb.focusTarg.IsValid)
            {
                attacking = true;
            }
        }

        bool hasPlayingTick = FieldAccess.TryGetPlayingTicks(out int curTicks);
        bool checkFormCaravan = true;
        if (hasPlayingTick && colonist.Spawned && colonist.Map != null)
        {
            Map cMap = colonist.Map;
            int mIdx = cMap.Index;
            if ((uint)mIdx < (uint)MapCaravanLordCheckTick.Length)
            {
                var lords = cMap.lordManager?.lords;
                int lordStamp = (curTicks * 397) ^ (Time.frameCount << 12) ^ ((lords?.Count ?? 0) + 1);
                if (MapCaravanLordCheckTick[mIdx] != lordStamp)
                {
                    bool anyForming = false;
                    if (lords != null)
                    {
                        for (int l = 0; l < lords.Count; l++)
                        {
                            if (lords[l]?.LordJob is LordJob_FormAndSendCaravan)
                            {
                                anyForming = true;
                                break;
                            }
                        }
                    }
                    MapHasCaravanLord[mIdx] = anyForming;
                    MapCaravanLordCheckTick[mIdx] = lordStamp;
                }
                checkFormCaravan = MapHasCaravanLord[mIdx];
            }
        }

        if (checkFormCaravan && colonist.IsFormingCaravan())
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texFormingCaravan, Color = Color.white, TipKind = LazyTipKind.Key, TipKey = "ActivityIconFormingCaravan" };
        }
        if (colonist.InAggroMentalState)
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texMentalAggro, Color = Color.white, TipKind = LazyTipKind.MentalState };
        }
        else if (colonist.InMentalState)
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texMentalNonAggro, Color = Color.white, TipKind = LazyTipKind.MentalState };
        }
        else if (colonist.InBed() && colonist.CurrentBed().Medical)
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texMedicalRest, Color = Color.white, TipKind = LazyTipKind.Key, TipKey = "ActivityIconMedicalRest" };
        }
        else if ((curJob != null && colonist.jobs?.curDriver != null && colonist.jobs.curDriver.asleep) ||
                 (colonist.GetCaravan() != null && colonist.needs?.rest?.Resting == true))
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texSleeping, Color = Color.white, TipKind = LazyTipKind.Key, TipKey = "ActivityIconSleeping" };
        }
        else if (curJob != null && curJob.def == JobDefOf.FleeAndCower)
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texFleeing, Color = Color.white, TipKind = LazyTipKind.Key, TipKey = "ActivityIconFleeing" };
        }
        else if (attacking)
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texAttacking, Color = Color.white, TipKind = LazyTipKind.Key, TipKey = "ActivityIconAttacking" };
        }
        else if (colonist.mindState != null && colonist.mindState.IsIdle && GenDate.DaysPassed >= 1)
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texIdle, Color = Color.white, TipKind = LazyTipKind.Key, TipKey = "ActivityIconIdle" };
        }

        if (colonist.IsBurning())
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texBurning, Color = Color.white, TipKind = LazyTipKind.Key, TipKey = "ActivityIconBurning" };
        }
        if (colonist.Inspired)
        {
            BarIconBuffer[n++] = new FastIconEntry { Tex = _texInspired, Color = Color.white, TipKind = LazyTipKind.Inspired };
        }

        if (colonist.IsSlaveOfColony)
        {
            Texture2D slaveTex = colonist.guest?.GetIcon();
            if (slaveTex != null)
            {
                BarIconBuffer[n++] = new FastIconEntry { Tex = slaveTex, Color = Color.white };
            }
        }
        else
        {
            bool hasRoleIcon = false;
            Ideo ideo = colonist.Ideo;
            if (ideo != null)
            {
                Precept_Role role = ideo.GetRole(colonist);
                if (role != null)
                {
                    BarIconBuffer[n++] = new FastIconEntry { Tex = role.Icon, Color = ideo.Color };
                    hasRoleIcon = true;
                }
            }
            if (!hasRoleIcon)
            {
                Texture2D extraTex = null;
                Color extraCol = Color.white;
                if (hasPlayingTick)
                {
                    ref ExtraFacIconSlot efSlot = ref ExtraFacCache[colonist.thingIDNumber & 4095];
                    if (efSlot.PawnId == colonist.thingIDNumber && FieldAccess.IsTickValid(curTicks, efSlot.ExpireTick, 30))
                    {
                        extraTex = efSlot.Tex;
                        extraCol = efSlot.Color;
                    }
                    else
                    {
                        Faction extraFac = colonist.HasExtraMiniFaction()
                            ? colonist.GetExtraMiniFaction()
                            : (colonist.HasExtraHomeFaction() ? colonist.GetExtraHomeFaction() : null);
                        if (extraFac != null)
                        {
                            extraTex = extraFac.def.FactionIcon;
                            extraCol = extraFac.Color;
                        }
                        efSlot.PawnId = colonist.thingIDNumber;
                        efSlot.ExpireTick = curTicks + 30;
                        efSlot.Tex = extraTex;
                        efSlot.Color = extraCol;
                    }
                }
                else
                {
                    Faction extraFac = colonist.HasExtraMiniFaction()
                        ? colonist.GetExtraMiniFaction()
                        : (colonist.HasExtraHomeFaction() ? colonist.GetExtraHomeFaction() : null);
                    if (extraFac != null)
                    {
                        extraTex = extraFac.def.FactionIcon;
                        extraCol = extraFac.Color;
                    }
                }

                if (extraTex != null)
                {
                    BarIconBuffer[n++] = new FastIconEntry { Tex = extraTex, Color = extraCol };
                }
            }
        }

        if (n == 0) return false;

        ColonistBar bar = UI.ColonistBarGrouping.TryGetPlayColonistBar();
        float scale = bar?.Scale ?? 1f;
        float baseAreaWidth = ColonistBarColonistDrawer.PawnTextureSize.x;
        float iconSize = Mathf.Min(baseAreaWidth / n, 20f) * scale;
        float px = rect.x + 1f;
        float py = rect.yMax - iconSize - 1f;
        bool barHovered = Mouse.IsOver(rect);

        for (int i = 0; i < n; i++)
        {
            ref FastIconEntry entry = ref BarIconBuffer[i];
            Rect iconRect = new Rect(px, py, iconSize, iconSize);
            GUI.color = entry.Color;
            if (entry.Tex != null)
            {
                GUI.DrawTexture(iconRect, entry.Tex);
            }
            if (barHovered && entry.TipKind != LazyTipKind.None && Mouse.IsOver(iconRect))
            {
                string tip = entry.TipKind switch
                {
                    LazyTipKind.Key => entry.TipKey.Translate(),
                    LazyTipKind.MentalState => colonist.MentalStateDef?.LabelCap ?? "",
                    LazyTipKind.Inspired => colonist.InspirationDef?.LabelCap ?? "",
                    _ => null
                };
                if (!string.IsNullOrEmpty(tip))
                {
                    TooltipHandler.TipRegion(iconRect, tip);
                }
            }
            px += iconSize;
        }
        GUI.color = Color.white;
        return false;
    }

    public static bool IsBurningThingPrefix(Thing t, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || ModCompatibility.MultiFloorSingleMapActive || _hasExternalIsBurningPatch || t == null) return true;
        if (t.Destroyed || !t.Spawned)
        {
            __result = false;
            return false;
        }
        Map map = t.Map;
        if (map != null && FieldAccess.TryGetPlayingTicks(out int ticksGame))
        {
            MapSpatialCache.MapData data = MapSpatialCache.GetOrCreate(map);
            if (data != null && data.PreparedTick == ticksGame && !data.FireCountDirty && data.FireCount == 0)
            {
                __result = false;
                return false;
            }
        }
        return true;
    }

    public static bool IdeoGetRolePrefix(Ideo __instance, Pawn p, ref Precept_Role __result, out bool __state)
    {
        __state = false;
        if (!RimTurboMod.Settings.enableOptimizations || _hasExternalIdeoGetRolePatch || __instance == null || p == null) return true;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return true;

        int curEpoch = System.Threading.Volatile.Read(ref _roleEpoch);
        int idx = p.thingIDNumber & 4095;
        ref RoleCacheSlot slot = ref RoleCache[idx];
        uint s1 = System.Threading.Volatile.Read(ref slot.Seq);
        if ((s1 & 1u) == 0u)
        {
            int cachedPawnId = slot.PawnId;
            int cachedIdeoId = slot.IdeoId;
            int cachedEpoch = slot.Epoch;
            int cachedExpire = slot.ExpireTick;
            Precept_Role cachedRole = slot.Role;
            System.Threading.Thread.MemoryBarrier();
            uint s2 = System.Threading.Volatile.Read(ref slot.Seq);
            if (s1 == s2 &&
                cachedPawnId == p.thingIDNumber &&
                cachedIdeoId == __instance.id &&
                cachedEpoch == curEpoch &&
                FieldAccess.IsTickValid(ticksGame, cachedExpire, RoleCacheTtl))
            {
                __result = cachedRole;
                return false;
            }
        }
        __state = true;
        return true;
    }

    public static void IdeoGetRolePostfix(Ideo __instance, Pawn p, Precept_Role __result, bool __state)
    {
        if (!__state || __instance == null || p == null) return;
        if (!FieldAccess.TryGetPlayingTicks(out int ticksGame)) return;

        int curEpoch = System.Threading.Volatile.Read(ref _roleEpoch);
        int idx = p.thingIDNumber & 4095;
        ref RoleCacheSlot slot = ref RoleCache[idx];
        uint s = System.Threading.Volatile.Read(ref slot.Seq);
        if ((s & 1u) == 0u && System.Threading.Interlocked.CompareExchange(ref slot.Seq, s + 1u, s) == s)
        {
            slot.PawnId = p.thingIDNumber;
            slot.IdeoId = __instance.id;
            slot.Epoch = curEpoch;
            slot.Role = __result;
            slot.ExpireTick = ticksGame + RoleCacheTtl;
            System.Threading.Volatile.Write(ref slot.Seq, s + 2u);
        }
    }

    private static FieldInfo _fiTexPannerPan;
    private static FieldInfo _fiTexPannerMat;
    private static FieldInfo _fiTexPannerPropId;
    private static readonly int ShaderIdMainTex = Shader.PropertyToID("_MainTex");
    private static readonly int ShaderIdMainTex2 = Shader.PropertyToID("_MainTex2");

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "worldPan1")]
    private static extern ref Vector2 WeatherDualPan1(WeatherOverlayDualPanner instance);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "worldPan2")]
    private static extern ref Vector2 WeatherDualPan2(WeatherOverlayDualPanner instance);

    public static void BeginVisualTickRateClampPrefix()
    {
        _clampVisualTickRateDepth++;
    }

    public static Exception EndVisualTickRateClampFinalizer(Exception __exception)
    {
        if (_clampVisualTickRateDepth > 0)
        {
            _clampVisualTickRateDepth--;
        }
        return __exception;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool WrapUvVector(ref Vector2 v)
    {
        bool changed = false;
        if (!float.IsFinite(v.x) || Mathf.Abs(v.x) >= 16f)
        {
            v.x = float.IsFinite(v.x) ? (v.x % 1f) : 0f;
            changed = true;
        }
        if (!float.IsFinite(v.y) || Mathf.Abs(v.y) >= 16f)
        {
            v.y = float.IsFinite(v.y) ? (v.y % 1f) : 0f;
            changed = true;
        }
        return changed;
    }

    public static void WeatherDualPannerWrapPostfix(WeatherOverlayDualPanner __instance)
    {
        if (__instance == null) return;
        Material mat = __instance.worldOverlayMat;
        ref Vector2 p1 = ref WeatherDualPan1(__instance);
        if (WrapUvVector(ref p1) && mat != null)
        {
            mat.SetTextureOffset(ShaderIdMainTex, p1);
        }
        ref Vector2 p2 = ref WeatherDualPan2(__instance);
        if (WrapUvVector(ref p2) && mat != null && mat.HasProperty(ShaderIdMainTex2))
        {
            mat.SetTextureOffset(ShaderIdMainTex2, p2);
        }
    }

    public static void TexturePannerWrapPostfix(object __instance)
    {
        if (__instance == null || _fiTexPannerPan == null) return;
        Vector2 pan = (Vector2)_fiTexPannerPan.GetValue(__instance);
        if (WrapUvVector(ref pan))
        {
            _fiTexPannerPan.SetValue(__instance, pan);
            if (_fiTexPannerMat?.GetValue(__instance) is Material mat && _fiTexPannerPropId != null)
            {
                int propId = (int)_fiTexPannerPropId.GetValue(__instance);
                mat.SetTextureOffset(propId, pan);
            }
        }
    }

    public static void TickRateMultiplierPostfix(TickManager __instance, ref float __result)
    {
        if (_clampVisualTickRateDepth > 0)
        {
            if (__result > 15f)
            {
                __result = 15f;
            }
            return;
        }

        // Do not interfere when benchmark runner controls UltraSpeedBoost directly
        if (RimTurboMod.BenchMode != null) return;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableUncappedSpeed4) return;

        if (__instance.CurTimeSpeed == TimeSpeed.Ultrafast && !__instance.slower.ForcedNormalSpeed)
        {
            // When another speed mod (e.g. Smart Speed) patches TickRateMultiplier, respect custom user Speed 4 settings
            // and only uncap when still at vanilla/default 15x!
            if (_hasExternalTickRateMultiplierPatch)
            {
                if (Mathf.Approximately(__result, 15f))
                {
                    __result = 20000f;
                }
            }
            else if (__result >= 15f && __result < 1000f)
            {
                __result = 20000f;
            }
        }
    }

    public static void OnSpeed4ForceSlowdownPostfix()
    {
        if (RimTurboMod.BenchMode != null) return;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableUncappedSpeed4) return;
        TickManager tm = Find.TickManager;
        if (tm != null && tm.CurTimeSpeed == TimeSpeed.Ultrafast)
        {
            FieldAccess.TickManagerRealTimeToTickThrough(tm) = 0f;
        }
    }

    public static void OnSpeed4ReceiveLetterPostfix(Letter let, int delayTicks)
    {
        if (RimTurboMod.BenchMode != null) return;
        if (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableUncappedSpeed4) return;
        if (delayTicks > 0 || let == null || !let.CanShowInLetterStack) return;
        TickManager tm = Find.TickManager;
        if (tm != null && tm.CurTimeSpeed == TimeSpeed.Ultrafast)
        {
            FieldAccess.TickManagerRealTimeToTickThrough(tm) = 0f;
        }
    }

    private static string BuildOverlayTooltip() => WorkAutoAssigner.Tr(
        "RimTurbo_Overlay_Tip",
        "RimTurbo Live Monitor\n\nLeft-click: Open Lag Inspector\nDrag (LMB): Move overlay anywhere\nRight-click: Compact mode / Reset position / Settings");

    private static void OpenOverlayContextMenu()
    {
        RimTurboSettings s = RimTurboMod.Settings;
        if (s == null) return;
        string onStr = WorkAutoAssigner.Tr("RimTurbo_CB_StateOn", "ON");
        string offStr = WorkAutoAssigner.Tr("RimTurbo_CB_StateOff", "OFF");

        var opts = new List<FloatMenuOption>(5)
        {
            new FloatMenuOption(
                WorkAutoAssigner.Tr("RimTurbo_Settings_OpenLagInspector", "Open Lag Inspector"),
                UI.LagInspector.OpenWindow),
            new FloatMenuOption(
                WorkAutoAssigner.TrFmt("RimTurbo_Overlay_MenuCompact", "Compact Mode: {0}", s.compactTpsOverlay ? onStr : offStr),
                () =>
                {
                    s.compactTpsOverlay = !s.compactTpsOverlay;
                    _cachedOverlayText = null;
                    PersistOverlaySettingsSafe();
                })
        };

        if (s.tpsOverlayCustomPos)
        {
            opts.Add(new FloatMenuOption(
                WorkAutoAssigner.Tr("RimTurbo_Settings_OverlayResetPos", "Reset TPS Overlay Position (Dock Bottom-Right)"),
                () =>
                {
                    s.tpsOverlayCustomPos = false;
                    s.tpsOverlayPosX = -1f;
                    s.tpsOverlayPosY = -1f;
                    PersistOverlaySettingsSafe();
                }));
        }

        opts.Add(new FloatMenuOption(
            WorkAutoAssigner.Tr("RimTurbo_Changelog_OpenSettings", "Mod settings"),
            () =>
            {
                Mod rtMod = LoadedModManager.GetMod<RimTurboMod>();
                if (rtMod != null) Find.WindowStack.Add(new Dialog_ModSettings(rtMod));
            }));

        opts.Add(new FloatMenuOption(
            WorkAutoAssigner.Tr("RimTurbo_Overlay_MenuHide", "Hide TPS Overlay"),
            () =>
            {
                s.showTpsOverlay = false;
                PersistOverlaySettingsSafe();
            }));

        Find.WindowStack.Add(new FloatMenu(opts));
    }

    private static void PersistOverlaySettingsSafe()
    {
        try
        {
            if (RimTurboMod.Settings?.Mod?.Content != null)
            {
                RimTurboMod.Settings.Write();
            }
        }
        catch
        {
        }
    }

    public static void DoTpsOverlayPostfix(float leftX, float width, ref float curBaseY)
    {
        RimTurboSettings s = RimTurboMod.Settings;
        if ((RimTurboMod.BenchMode != null && !ForceOverlayInTest) || s == null || !s.showTpsOverlay) return;
        TickManager tm = Find.TickManager;
        if (tm == null) return;

        bool refreshedMetrics = false;
        long now = Stopwatch.GetTimestamp();
        if (_lastOverlayTimestamp == 0L || tm.TicksGame < _lastOverlayTicks)
        {
            _lastOverlayTimestamp = now;
            _lastOverlayTicks = tm.TicksGame;
            _lastOverlayFrames = Time.frameCount;
            refreshedMetrics = true;
        }
        else
        {
            double dt = (now - _lastOverlayTimestamp) / (double)Stopwatch.Frequency;
            if (dt >= 0.5)
            {
                _displayTps = (float)((tm.TicksGame - _lastOverlayTicks) / dt);
                _displayFps = (float)((Time.frameCount - _lastOverlayFrames) / dt);
                _lastOverlayTimestamp = now;
                _lastOverlayTicks = tm.TicksGame;
                _lastOverlayFrames = Time.frameCount;
                refreshedMetrics = true;
            }
        }

        int pawns = Find.CurrentMap?.mapPawns?.AllPawnsSpawnedCount ?? 0;
        LoadedLanguage curLang = LanguageDatabase.activeLanguage;
        if (refreshedMetrics ||
            _cachedOverlayText == null ||
            LastRenderedOverlayText == null ||
            _cachedOverlayOpt != s.enableOptimizations ||
            _cachedOverlayCompact != s.compactTpsOverlay ||
            _cachedOverlayPawns != pawns ||
            !ReferenceEquals(_cachedOverlayLang, curLang))
        {
            _cachedOverlayOpt = s.enableOptimizations;
            _cachedOverlayCompact = s.compactTpsOverlay;
            _cachedOverlayPawns = pawns;
            _cachedOverlayLang = curLang;

            if (s.compactTpsOverlay)
            {
                _cachedOverlayText = WorkAutoAssigner.TrFmt(
                    "RimTurbo_Overlay_CompactFormat",
                    "{0} TPS | {1} FPS",
                    _displayTps.ToString("F0"),
                    _displayFps.ToString("F0"));
            }
            else
            {
                float meanMs = tm.MeanTickTime;
                string status = s.enableOptimizations
                    ? WorkAutoAssigner.Tr("RimTurbo_Overlay_On", "RimTurbo ON")
                    : WorkAutoAssigner.Tr("RimTurbo_Overlay_Off", "RimTurbo OFF");
                _cachedOverlayText = WorkAutoAssigner.TrFmt(
                    "RimTurbo_Overlay_Format",
                    "{0} | TPS: {1} ({2}ms) | FPS: {3} | Pawns: {4}",
                    status,
                    _displayTps.ToString("F0"),
                    meanMs.ToString("F2"),
                    _displayFps.ToString("F0"),
                    pawns);
            }

            GameFont prevF = Text.Font;
            Text.Font = GameFont.Tiny;
            _cachedOverlayWidth = Mathf.Ceil(Text.CalcSize(_cachedOverlayText).x) + 14f;
            Text.Font = prevF;
        }

        string label = _cachedOverlayText;
        LastRenderedOverlayText = label;

        float pillW = Mathf.Clamp(_cachedOverlayWidth, 96f, Mathf.Max(220f, Verse.UI.screenWidth - 16f));
        float pillH = 22f;
        Rect drawRect;
        if (s.tpsOverlayCustomPos && s.tpsOverlayPosX >= 0f && s.tpsOverlayPosY >= 0f)
        {
            float clampedX = Mathf.Clamp(s.tpsOverlayPosX, 4f, Mathf.Max(4f, Verse.UI.screenWidth - pillW - 4f));
            float clampedY = Mathf.Clamp(s.tpsOverlayPosY, 4f, Mathf.Max(4f, Verse.UI.screenHeight - pillH - 4f));
            drawRect = new Rect(clampedX, clampedY, pillW, pillH);
        }
        else
        {
            float rightEdge = leftX + width - 6f;
            drawRect = new Rect(Mathf.Max(4f, rightEdge - pillW), curBaseY - pillH, pillW, pillH);
            curBaseY -= pillH;
        }

        Event ev = Event.current;
        if (ev != null)
        {
            EventType et = ev.type;
            if (et == EventType.Repaint)
            {
                var guiBackend = UnityStubs.Gui.GuiBackend.Current;
                LastRenderedOverlayDeviceCenter = guiBackend != null
                    ? guiBackend.GuiToDevicePoint(drawRect.center)
                    : drawRect.center;
            }
            else if (et == EventType.MouseDown && Mouse.IsOver(drawRect))
            {
                if (ev.button == 0)
                {
                    _overlayPointerDown = true;
                    _overlayDragging = false;
                    _overlayPressMousePos = ev.mousePosition;
                    _overlayDragOffset = ev.mousePosition - new Vector2(drawRect.x, drawRect.y);
                    ev.Use();
                }
                else if (ev.button == 1)
                {
                    Verse.Sound.SoundStarter.PlayOneShotOnCamera(SoundDefOf.Tick_Tiny);
                    OpenOverlayContextMenu();
                    ev.Use();
                }
            }
            else if (et == EventType.MouseDrag && _overlayPointerDown && ev.button == 0)
            {
                if (!_overlayDragging && Vector2.Distance(ev.mousePosition, _overlayPressMousePos) >= 5f)
                {
                    _overlayDragging = true;
                    s.tpsOverlayCustomPos = true;
                }
                if (_overlayDragging)
                {
                    s.tpsOverlayPosX = Mathf.Clamp(ev.mousePosition.x - _overlayDragOffset.x, 4f, Mathf.Max(4f, Verse.UI.screenWidth - pillW - 4f));
                    s.tpsOverlayPosY = Mathf.Clamp(ev.mousePosition.y - _overlayDragOffset.y, 4f, Mathf.Max(4f, Verse.UI.screenHeight - pillH - 4f));
                    drawRect.x = s.tpsOverlayPosX;
                    drawRect.y = s.tpsOverlayPosY;
                }
                ev.Use();
            }
            else if (et == EventType.MouseUp && _overlayPointerDown && ev.button == 0)
            {
                bool wasDragging = _overlayDragging;
                _overlayPointerDown = false;
                _overlayDragging = false;
                if (wasDragging)
                {
                    PersistOverlaySettingsSafe();
                }
                else if (Mouse.IsOver(drawRect))
                {
                    Verse.Sound.SoundStarter.PlayOneShotOnCamera(SoundDefOf.Tick_Tiny);
                    UI.LagInspector.OpenWindow();
                }
                ev.Use();
            }
        }

        bool hovered = Mouse.IsOver(drawRect);
        if (s.tpsOverlayCustomPos || hovered || _overlayDragging)
        {
            Color bg = (hovered || _overlayDragging)
                ? new Color(0.14f, 0.20f, 0.28f, 0.88f)
                : new Color(0.08f, 0.10f, 0.13f, 0.72f);
            Color border = (hovered || _overlayDragging)
                ? new Color(0.55f, 0.76f, 0.96f, 0.85f)
                : new Color(0.32f, 0.36f, 0.42f, 0.55f);
            Widgets.DrawBoxSolidWithOutline(drawRect, bg, border);
        }

        if (hovered && !_overlayDragging)
        {
            TooltipHandler.TipRegion(drawRect, OverlayTipGetter, 14600895);
        }

        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWrap = Text.WordWrap;
        Text.Font = GameFont.Tiny;
        Text.Anchor = s.tpsOverlayCustomPos ? TextAnchor.MiddleCenter : TextAnchor.MiddleRight;
        Text.WordWrap = false;
        Rect textRect = s.tpsOverlayCustomPos ? drawRect : new Rect(drawRect.x, drawRect.y, drawRect.width - 4f, drawRect.height);
        Widgets.Label(textRect, label);
        Text.WordWrap = prevWrap;
        Text.Anchor = prevAnchor;
        Text.Font = prevFont;
    }

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "curPawnIndex")]
    private static extern ref int CfgPageCurPawnIndex(Page_ConfigureStartingPawns instance);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "renderClothes")]
    private static extern ref bool CfgPageRenderClothes(Page_ConfigureStartingPawns instance);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "renderHeadgear")]
    private static extern ref bool CfgPageRenderHeadgear(Page_ConfigureStartingPawns instance);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "reorderableGroupID")]
    private static extern ref int CfgPageReorderGroupId(Page_ConfigureStartingPawns instance);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "scroll")]
    private static extern ref Vector2 CfgPageScroll(Page_ConfigureStartingPawns instance);

    private static readonly Vector2 CfgPawnSelectorPortraitSize = new Vector2(70f, 110f);
    internal static int DiagConfigurePawnsPortraitsDrawnLastRepaint;

    public static bool ConfigureStartingPawnsDrawPawnListPrefix(Page_ConfigureStartingPawns __instance, Rect rect)
    {
        if (!RimTurboMod.Settings.enableOptimizations || __instance == null) return true;
        EnsureExternalBarPatchFlags();
        if (_hasExternalCfgDrawPawnListPatch) return true;
        GameInitData initData = Find.GameInitData;
        List<Pawn> pawns = initData?.startingAndOptionalPawns;
        if (pawns == null || pawns.Count <= 16) return true;

        Rect position = rect;
        position.yMax -= 22f;
        float extraHeader = initData.startingPawnCount < pawns.Count ? 22f : 0f;
        float viewHeight = pawns.Count * 60f + 22f + extraHeader;
        float scrollbarW = viewHeight > position.height ? 16f : 0f;
        Rect viewRect = new Rect(0f, 0f, position.width - scrollbarW, viewHeight);
        Rect rowRect = viewRect;
        rowRect.height = 60f;
        rowRect = rowRect.ContractedBy(4f);

        ref Vector2 scroll = ref CfgPageScroll(__instance);
        ref int curPawnIdx = ref CfgPageCurPawnIndex(__instance);
        ref int reorderGroupId = ref CfgPageReorderGroupId(__instance);
        bool renderClothes = CfgPageRenderClothes(__instance);
        bool renderHeadgear = CfgPageRenderHeadgear(__instance);

        scroll = GUI.BeginScrollView(position, scroll, viewRect);
        EventType evType = Event.current?.type ?? EventType.Ignore;
        if (evType == EventType.Repaint)
        {
            Page_ConfigureStartingPawns pageRef = __instance;
            reorderGroupId = ReorderableWidget.NewGroup(delegate(int from, int to)
            {
                if (TutorSystem.AllowAction("ReorderPawn"))
                {
                    List<Pawn> list = Find.GameInitData.startingAndOptionalPawns;
                    Pawn item = list[from];
                    list.Insert(to, item);
                    list.RemoveAt((from < to) ? from : (from + 1));
                    StartingPawnUtility.ReorderRequests(from, to);
                    TutorSystem.Notify_Event("ReorderPawn");
                    if (to < Find.GameInitData.startingPawnCount && from >= Find.GameInitData.startingPawnCount)
                    {
                        TutorSystem.Notify_Event("ReorderPawnOptionalToStarting");
                    }
                    CfgPageCurPawnIndex(pageRef) = (from < to) ? (to - 1) : to;
                }
            }, ReorderableDirection.Vertical, rect, -1f, null, playSoundOnStartReorder: false);
        }

        DrawCfgPawnListLabel(ref rowRect, "StartingPawnsSelected".Translate());
        float visMinY = scroll.y - 68f;
        float visMaxY = scroll.y + position.height + 68f;
        int portraitsDrawn = 0;

        for (int i = 0; i < pawns.Count; i++)
        {
            if (i == initData.startingPawnCount)
            {
                DrawCfgPawnListLabel(ref rowRect, "StartingPawnsLeftBehind".Translate());
            }

            Pawn pawn = pawns[i];
            Rect outerRect = rowRect.ExpandedBy(4f);
            bool isRowVisible = outerRect.yMax >= visMinY && outerRect.y <= visMaxY;

            if (isRowVisible && pawn != null)
            {
                Widgets.BeginGroup(outerRect);
                Rect innerRect = new Rect(new Vector2(4f, 4f), rowRect.size);
                Widgets.DrawOptionBackground(innerRect, curPawnIdx == i);
                Verse.Sound.MouseoverSounds.DoRegion(innerRect);
                Widgets.BeginGroup(innerRect);
                GUI.color = new Color(1f, 1f, 1f, 0.2f);
                Rect portRect = new Rect(
                    110f - CfgPawnSelectorPortraitSize.x * 0.5f,
                    40f - CfgPawnSelectorPortraitSize.y * 0.5f,
                    CfgPawnSelectorPortraitSize.x,
                    CfgPawnSelectorPortraitSize.y);
                GUI.DrawTexture(
                    portRect,
                    PortraitsCache.Get(pawn, CfgPawnSelectorPortraitSize, Rot4.South, default, 1f, supersample: true, compensateForUIScale: true, renderHeadgear, renderClothes));
                portraitsDrawn++;
                GUI.color = Color.white;

                string nameLbl = !(pawn.Name is NameTriple nt)
                    ? pawn.LabelShort
                    : (string.IsNullOrEmpty(nt.Nick) ? nt.First : nt.Nick);
                Widgets.Label(innerRect.TopPart(0.5f).Rounded(), nameLbl);

                if (pawn.story != null)
                {
                    string titleLbl = Text.CalcSize(pawn.story.TitleCap).x > innerRect.width
                        ? pawn.story.TitleShortCap
                        : pawn.story.TitleCap;
                    Widgets.Label(innerRect.BottomPart(0.5f).Rounded(), titleLbl);
                }

                if (evType == EventType.MouseDown && Mouse.IsOver(innerRect))
                {
                    curPawnIdx = i;
                    Verse.Sound.SoundStarter.PlayOneShotOnCamera(SoundDefOf.Tick_Tiny);
                }
                Widgets.EndGroup();
                Widgets.EndGroup();
            }

            // Always register every slot 0..Count-1 with ReorderableWidget so drag-and-drop indices match pawns[0..Count-1]!
            if (ReorderableWidget.Reorderable(reorderGroupId, outerRect) && isRowVisible)
            {
                Widgets.DrawRectFast(rowRect, Widgets.WindowBGFillColor * new Color(1f, 1f, 1f, 0.5f));
            }
            if (isRowVisible && pawn != null && Mouse.IsOver(rowRect))
            {
                TooltipHandler.TipRegion(rowRect, new TipSignal("DragToReorder".Translate(), pawn.GetHashCode() * 3499));
            }
            rowRect.y += 60f;
        }

        if (evType == EventType.Repaint)
        {
            DiagConfigurePawnsPortraitsDrawnLastRepaint = portraitsDrawn;
        }

        GUI.EndScrollView();
        Rect footerRect = rect;
        footerRect.yMin = position.yMax;
        Color prevColor = GUI.color;
        GUI.color = Color.gray;
        Widgets.Label(footerRect, "DragToReorder".Translate());
        GUI.color = prevColor;
        return false;
    }

    private static void DrawCfgPawnListLabel(ref Rect rect, string label)
    {
        Rect lblRect = rect;
        lblRect.xMin -= 4f;
        lblRect.height = 22f;
        rect.y += 22f;
        string truncated = label.Truncate(lblRect.width);
        Color prev = GUI.color;
        GUI.color = Color.white;
        Widgets.Label(lblRect, truncated);
        GUI.color = prev;
        if (label != truncated)
        {
            TooltipHandler.TipRegion(lblRect, label);
        }
    }
}

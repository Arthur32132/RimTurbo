using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimTurbo.Core;
using RimTurbo.Work;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;
using Verse.Sound;

namespace RimTurbo.UI;

public enum ColonistGroupMode
{
    ByRole = 0,
    ByCombat = 1,
    ByStatus = 2,
    BySquads = 3,
    Vanilla = 4
}

public enum ChipSeverity : byte
{
    Normal = 0,
    Drafted = 1,
    MinorWarn = 2,
    MajorWarn = 3,
    Critical = 4
}

[StaticConstructorOnStartup]
public static class ColonistBarGrouping
{
    // Stable category keys
    public const int KeyRoleAlerts = 10;
    public const int KeyRoleDrafted = 11;
    public const int KeyRoleMedics = 12;
    public const int KeyRoleBuilders = 13;
    public const int KeyRoleFarmers = 14;
    public const int KeyRoleCrafters = 15;
    public const int KeyRoleScholars = 16;
    public const int KeyRoleLogistics = 17;

    public const int KeyCombatAlerts = 20;
    public const int KeyCombatRanged = 21;
    public const int KeyCombatMelee = 22;
    public const int KeyCombatUnarmed = 23;
    public const int KeyCombatPacifist = 24;

    public const int KeyStatusCritical = 30;
    public const int KeyStatusBreakRisk = 31;
    public const int KeyStatusDrafted = 32;
    public const int KeyStatusIdle = 33;
    public const int KeyStatusWorking = 34;
    public const int KeyStatusResting = 35;

    public const int KeySquadBase = 100;
    public const int KeyOtherMapBase = 10_000;
    public const int KeyCaravanBase = 1_000_000;

    private const float BarTopY = 4f;
    private const float BaseChipHeight = 22f;
    private const float ChipGapX = 4f;
    private const float ChipGapY = 3f;
    private const float PortraitTopClearance = 18f;
    private const int AutoCollapseColonistThreshold = 24;

    private static float CurrentChipHeight => Text.TinyFontSupported ? BaseChipHeight : 24f;

    internal sealed class GroupBucket
    {
        public int Key;
        public string Title = "";
        public Map TargetMap;
        public Caravan TargetCaravan;
        public bool IsOffFocusMapOrCaravan;
        public bool IsAlertCategory;
        public ChipSeverity WorstSeverity;
        public Texture2D Icon;
        public readonly List<Pawn> Pawns = new(64);

        // Cached zero-alloc UI rendering fields
        public Rect LastRect;
        public bool IsExpanded;
        public bool IsPinned;
        public readonly Func<string> CachedTipGetter;
        private string _cachedLabel;
        private float _cachedWidth;
        private int _cachedCount = -1;
        private bool _cachedPinState;
        private bool _cachedTinyFont;
        private int _cachedUiScaleBits;
        private string _cachedTitleRef;
        private LoadedLanguage _cachedLang;

        public GroupBucket()
        {
            CachedTipGetter = BuildTooltip;
        }

        private string BuildTooltip() => WorkAutoAssigner.TrFmt(
            "RimTurbo_CB_ChipTip",
            "{0} ({1} colonists)\n\nLeft-click: Show only this group\nShift+Click: Multi-toggle\nCtrl+Click: Select all\nRight-click: Group actions",
            Title,
            Pawns.Count);

        public void Reset(int key, string title, Map map, Caravan caravan, bool offFocus, bool isAlert, Texture2D icon)
        {
            Key = key;
            Title = title ?? "";
            TargetMap = map;
            TargetCaravan = caravan;
            IsOffFocusMapOrCaravan = offFocus;
            IsAlertCategory = isAlert;
            WorstSeverity = ChipSeverity.Normal;
            Icon = icon;
            Pawns.Clear();
            LastRect = default;
            IsExpanded = false;
            IsPinned = false;
        }

        public string GetChipLabelAndWidth(out float width)
        {
            LoadedLanguage curLang = LanguageDatabase.activeLanguage;
            int cnt = Pawns.Count;
            bool tinyOk = Text.TinyFontSupported;
            int scaleBits = BitConverter.SingleToInt32Bits(Prefs.UIScale);
            if (_cachedLabel == null ||
                _cachedCount != cnt ||
                _cachedPinState != IsPinned ||
                _cachedTinyFont != tinyOk ||
                _cachedUiScaleBits != scaleBits ||
                !ReferenceEquals(_cachedLang, curLang) ||
                _cachedTitleRef != Title)
            {
                _cachedTitleRef = Title;
                _cachedCount = cnt;
                _cachedPinState = IsPinned;
                _cachedTinyFont = tinyOk;
                _cachedUiScaleBits = scaleBits;
                _cachedLang = curLang;
                _cachedLabel = IsPinned ? $"* {Title} ({cnt})" : $"{Title} ({cnt})";

                GameFont prev = Text.Font;
                Text.Font = GameFont.Tiny;
                float textW = Text.CalcSize(_cachedLabel).x;
                Text.Font = prev;
                float iconExtra = Icon != null ? 15f : 0f;
                _cachedWidth = Mathf.Ceil(textW + iconExtra + 16f);
            }
            width = _cachedWidth;
            return _cachedLabel;
        }
    }

    // UnsafeAccessors into RimWorld.ColonistBar
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "drawLocsFinder")]
    private static extern ref ColonistBarDrawLocsFinder AccessDrawLocsFinder(ColonistBar bar);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedEntries")]
    private static extern ref List<ColonistBar.Entry> AccessCachedEntries(ColonistBar bar);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedDrawLocs")]
    private static extern ref List<Vector2> AccessCachedDrawLocs(ColonistBar bar);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedReorderableGroups")]
    private static extern ref List<int> AccessCachedReorderableGroups(ColonistBar bar);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedScale")]
    private static extern ref float AccessCachedScale(ColonistBar bar);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "entriesDirty")]
    private static extern ref bool AccessEntriesDirty(ColonistBar bar);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "colonistsToHighlight")]
    private static extern ref List<Pawn> AccessColonistsToHighlight(ColonistBar bar);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawnCountBuffer")]
    private static extern ref string AccessPawnCountBuffer(ScenPart_ConfigPage_ConfigureStartingPawns part);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawnCountChoiceBuffer")]
    private static extern ref string AccessPawnChoiceBuffer(ScenPart_ConfigPage_ConfigureStartingPawns part);

    // Pooled collections (zero per-frame / per-recache allocations)
    private static readonly List<GroupBucket> BucketPool = new(24);
    private static readonly List<GroupBucket> ActiveBuckets = new(16);
    private static readonly List<Pawn> AllOrderedColonists = new(128);
    private static readonly List<Pawn> TmpMapPawns = new(128);
    private static readonly List<Map> TmpMaps = new(8);
    private static readonly List<Caravan> TmpCaravans = new(8);
    private static readonly List<ColonistBar.Entry> TmpAerialVehicleEntries = new(8);
    private static readonly HashSet<int> ExpandedKeys = new();
    private static readonly HashSet<int> PinnedKeys = new();

    // Pre-resolved WorkTypeDef.index -> RoleKey lookup table
    private static bool _workMetaInitialized;
    private static int[] _workIdxToRoleKey = Array.Empty<int>();
    private static List<WorkTypeDef> _specialistWorkDefs = new(24);

    // Lazy vanilla ColonistBar textures for crisp native icons (no missing-glyph Unicode boxes)
    private static bool _iconsResolved;
    private static Texture2D _icoCombat;
    private static Texture2D _icoMedical;
    private static Texture2D _icoAlert;
    private static Texture2D _icoBreak;
    private static Texture2D _icoIdle;
    private static Texture2D _icoSleep;
    private static Texture2D _icoCaravan;

    // State & throttling
    private static bool _initializedForContext;
    private static int _lastFocusMapId = -999;
    private static bool _lastWorldSelected;
    private static ColonistGroupMode _lastMode = (ColonistGroupMode)(-1);
    private static bool _expandAllOverride;
    private static bool _userExplicitlyExpandedAll;
    private static bool _userExplicitlyCollapsed;
    private static bool _userInteractedWithGroups;
    private static int _dismissedAlertCount;
    private static int _pendingJumpExpandedKey;
    private static float _lastHeaderBottomY = BarTopY + BaseChipHeight;
    private static float _nextPeriodicCheckRealtime;
    private static int _lastFastStateHash;
    private static int _lastSlowGroupSignature;
    private static bool _insideCustomRecache;
    private static bool _wasFeatureEnabled = true;

    // Cached mode & expand/collapse button strings
    private static string _cachedModeBtnLabel;
    private static float _cachedModeBtnWidth;
    private static ColonistGroupMode _cachedModeBtnMode = (ColonistGroupMode)(-1);
    private static LoadedLanguage _cachedUiLang;
    private static bool _cachedUiTinyFont;
    private static int _cachedUiScaleBits;
    private static string _cachedToggleBtnLabel;
    private static float _cachedToggleBtnWidth;
    private static int _cachedToggleTotalCount = -1;
    private static bool _cachedToggleIsCollapse;
    private static bool _cachedToggleTinyFont;
    private static int _cachedToggleScaleBits;
    private static string _cachedSearchBtnLabel;
    private static float _cachedSearchBtnWidth;
    private static bool _cachedSearchTinyFont;
    private static int _cachedSearchScaleBits;
    private static LoadedLanguage _cachedSearchLang;
    private static readonly Func<string> ModeBtnTipGetter = BuildModeButtonTooltip;
    private static readonly Func<string> ToggleBtnTipGetter = BuildToggleButtonTooltip;
    private static readonly Func<string> SearchBtnTipGetter = BuildSearchButtonTooltip;

    private static string BuildModeButtonTooltip() => WorkAutoAssigner.TrFmt(
        "RimTurbo_CB_ModeTip",
        "Colonist Bar Portrait Grouping ({0})\n\nClick to switch grouping mode.",
        GetModeShortLabel(RimTurboMod.Settings?.colonistGroupMode ?? ColonistGroupMode.ByRole));

    private static string BuildToggleButtonTooltip() => WorkAutoAssigner.Tr(
        "RimTurbo_CB_BtnExpandCollapseTip",
        "Left-click: Toggle between showing all portraits and collapsing unpinned groups.");

    private static string BuildSearchButtonTooltip() => WorkAutoAssigner.Tr(
        "RimTurbo_CB_SearchTip",
        "Quick-find any colonist across all maps and caravans by name, role, title, or weapon.");

    // Diagnostics & Live Waylith IMGUI test hooks
    internal static Vector2 LastRenderedModeBtnDeviceCenter = new(-1f, -1f);
    internal static Vector2 LastRenderedFirstChipDeviceCenter = new(-1f, -1f);
    internal static Vector2 LastRenderedToggleAllDeviceCenter = new(-1f, -1f);
    internal static Vector2 LastRenderedSearchBtnDeviceCenter = new(-1f, -1f);
    internal static int ActiveGroupsCount => ActiveBuckets.Count;
    internal static int TotalTrackedColonists => AllOrderedColonists.Count;
    internal static float LastHeaderBottomY => _lastHeaderBottomY;
    internal static bool IsExpandAllOverrideActive => _expandAllOverride;
    internal static bool NeedsInitialAutoFocus => _needsInitialAutoFocus;

    private const int ExternalPatchRecheckIntervalFrames = 120;
    private static MethodInfo _miCheckRecacheEntries;
    private static MethodInfo _miColonistBarOnGui;
    private static MethodInfo _miDrawGroupFrame;
    private static MethodInfo _miCalcDrawLocs;
    private static MethodInfo _miReorder;
    private static MethodInfo _miScenEdit;
    private static int _lastExternalPatchCheckFrame = -1000;
    private static bool _externalPatchesResolved;
    private static bool _hasExternalBarOverhaulPatch;
    private static string _externalBarOverhaulOwner;
    private static bool _hasExternalReorderPatch;
    private static bool _hasExternalScenEditPatch;
    private static bool _vehicleHooksResolved;
    private static Action<Map, List<Pawn>> _vehicleRecacheLocal;
    private static Action<List<ColonistBar.Entry>, int> _vehicleRecacheAerial;

    internal static bool HasExternalBarOverhaulPatch => _hasExternalBarOverhaulPatch;
    public static string ExternalBarOverhaulOwner => _externalBarOverhaulOwner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureExternalPatchFlags()
    {
        int curFrame = Time.frameCount;
        if (!_externalPatchesResolved || (uint)(curFrame - _lastExternalPatchCheckFrame) >= ExternalPatchRecheckIntervalFrames)
        {
            EnsureExternalPatchFlagsSlow(curFrame);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnsureExternalPatchFlagsSlow(int curFrame)
    {
        ComputeExternalPatchFlags();
        _lastExternalPatchCheckFrame = curFrame;
        if (StaticConstructorOnStartupUtility.coreStaticAssetsLoaded && !LongEventHandler.AnyEventNowOrWaiting)
        {
            _externalPatchesResolved = true;
        }
    }

    public static void RefreshExternalPatchFlags()
    {
        ComputeExternalPatchFlags();
        _lastExternalPatchCheckFrame = Time.frameCount;
        _externalPatchesResolved = true;
    }

    private static void EnsureVehicleFrameworkHooks()
    {
        if (_vehicleHooksResolved) return;
        _vehicleHooksResolved = true;
        try
        {
            Type tPatch = AccessTools.TypeByName("Vehicles.Patch_Rendering");
            if (tPatch != null)
            {
                MethodInfo mLocal = AccessTools.Method(tPatch, "RecacheLocalVehicleEntries", new[] { typeof(Map), typeof(List<Pawn>) });
                if (mLocal != null && mLocal.IsStatic)
                {
                    _vehicleRecacheLocal = mLocal.CreateDelegate<Action<Map, List<Pawn>>>();
                }
                MethodInfo mAerial = AccessTools.Method(tPatch, "RecacheAerialVehicleEntries", new[] { typeof(List<ColonistBar.Entry>), typeof(int) });
                if (mAerial != null && mAerial.IsStatic)
                {
                    _vehicleRecacheAerial = mAerial.CreateDelegate<Action<List<ColonistBar.Entry>, int>>();
                }
            }
        }
        catch
        {
            _vehicleRecacheLocal = null;
            _vehicleRecacheAerial = null;
        }
    }

    private static string ResolveExternalOwnerDisplayName(string harmonyOwner, MethodInfo patchMethod)
    {
        Assembly asm = patchMethod?.DeclaringType?.Assembly;
        if (asm != null && LoadedModManager.RunningModsListForReading != null)
        {
            List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
            for (int i = 0; i < mods.Count; i++)
            {
                ModContentPack mc = mods[i];
                if (mc?.assemblies?.loadedAssemblies == null) continue;
                if (string.Equals(mc.PackageId, "rimturbo.perf17", StringComparison.OrdinalIgnoreCase)) continue;
                if (mc.assemblies.loadedAssemblies.Contains(asm) && !string.IsNullOrWhiteSpace(mc.Name))
                {
                    return mc.Name;
                }
            }
        }
        return harmonyOwner;
    }

    private static string DetectExternalBarOverhaulOwner()
    {
        // 1. Known full ColonistBar replacement / grouping overhaul mods
        if (ModsConfig.IsActive("derekbickley.ltocolonygroupsfinal")) return "[LTO] Colony Groups";
        if (ModsConfig.IsActive("gurkasalladkrafta.wonderfulgroups")) return "Smart Colony Groups";
        if (ModsConfig.IsActive("nexave.colonygroups")) return "Nexave's Colony Groups";
        if (ModsConfig.IsActive("veltaris.colonistbar")) return "AV Colonist Bar";
        if (ModsConfig.IsActive("owlchemist.owlscolonistbar")) return "Owl's Colonist Bar";
        if (ModsConfig.IsActive("killface.colonistbarkf")) return "Colonist Bar KF";

        // 2. Check CheckRecacheEntries for external bool-returning Prefixes, Postfixes (bar entry reorganizers), or non-VehicleFramework Transpilers
        if (_miCheckRecacheEntries != null)
        {
            Patches info = Harmony.GetPatchInfo(_miCheckRecacheEntries);
            if (info != null)
            {
                if (info.Prefixes != null)
                {
                    for (int i = 0; i < info.Prefixes.Count; i++)
                    {
                        Patch p = info.Prefixes[i];
                        if (p != null && p.owner != "rimturbo.perf17" && p.PatchMethod?.ReturnType == typeof(bool))
                        {
                            return ResolveExternalOwnerDisplayName(p.owner, p.PatchMethod);
                        }
                    }
                }
                if (info.Postfixes != null)
                {
                    for (int i = 0; i < info.Postfixes.Count; i++)
                    {
                        Patch p = info.Postfixes[i];
                        if (p != null && p.owner != "rimturbo.perf17")
                        {
                            return ResolveExternalOwnerDisplayName(p.owner, p.PatchMethod);
                        }
                    }
                }
                if (info.Transpilers != null)
                {
                    for (int i = 0; i < info.Transpilers.Count; i++)
                    {
                        Patch p = info.Transpilers[i];
                        if (p == null || p.owner == "rimturbo.perf17") continue;
                        string asmName = p.PatchMethod?.DeclaringType?.Assembly?.GetName().Name ?? "";
                        if (string.Equals(asmName, "Vehicles", StringComparison.OrdinalIgnoreCase))
                        {
                            EnsureVehicleFrameworkHooks();
                            if (_vehicleRecacheLocal != null) continue;
                        }
                        return ResolveExternalOwnerDisplayName(p.owner, p.PatchMethod);
                    }
                }
            }
        }

        // 3. Check ColonistBarOnGUI ONLY for external bool-returning Prefixes that skip/replace ColonistBarOnGUI
        // (Void prefixes, postfixes, and weapon-icon transpilers like UsefulColonistBar still execute cleanly!)
        if (_miColonistBarOnGui != null)
        {
            Patches guiInfo = Harmony.GetPatchInfo(_miColonistBarOnGui);
            if (guiInfo?.Prefixes != null)
            {
                for (int i = 0; i < guiInfo.Prefixes.Count; i++)
                {
                    Patch p = guiInfo.Prefixes[i];
                    if (p != null && p.owner != "rimturbo.perf17" && p.PatchMethod?.ReturnType == typeof(bool))
                    {
                        return ResolveExternalOwnerDisplayName(p.owner, p.PatchMethod);
                    }
                }
            }
        }

        // 4. Check DrawGroupFrame & CalculateDrawLocs for external bool-returning Prefixes or Transpilers (custom group-frame / bar-layout replacements)
        // (Portrait-only mods like CM Color Coded Mood Bar, UsefulColonistBar, Pawn Badge, and Job In Bar never patch these!)
        string groupFrameOwner = DetectReplacingPatchOwner(_miDrawGroupFrame);
        if (groupFrameOwner != null) return groupFrameOwner;

        string calcLocsOwner = DetectReplacingPatchOwner(_miCalcDrawLocs);
        if (calcLocsOwner != null) return calcLocsOwner;

        return null;
    }

    private static string DetectReplacingPatchOwner(MethodInfo target)
    {
        if (target == null) return null;
        Patches info = Harmony.GetPatchInfo(target);
        if (info == null) return null;
        if (info.Prefixes != null)
        {
            for (int i = 0; i < info.Prefixes.Count; i++)
            {
                Patch p = info.Prefixes[i];
                if (p != null && p.owner != "rimturbo.perf17" && p.PatchMethod?.ReturnType == typeof(bool))
                {
                    return ResolveExternalOwnerDisplayName(p.owner, p.PatchMethod);
                }
            }
        }
        if (info.Transpilers != null)
        {
            for (int i = 0; i < info.Transpilers.Count; i++)
            {
                Patch p = info.Transpilers[i];
                if (p != null && p.owner != "rimturbo.perf17")
                {
                    return ResolveExternalOwnerDisplayName(p.owner, p.PatchMethod);
                }
            }
        }
        return null;
    }

    private static void ComputeExternalPatchFlags()
    {
        _miCheckRecacheEntries ??= AccessTools.Method(typeof(ColonistBar), "CheckRecacheEntries");
        _miColonistBarOnGui ??= AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI));
        _miDrawGroupFrame ??= AccessTools.Method(typeof(ColonistBarColonistDrawer), "DrawGroupFrame", new[] { typeof(int) });
        _miCalcDrawLocs ??= AccessTools.Method(typeof(ColonistBarDrawLocsFinder), nameof(ColonistBarDrawLocsFinder.CalculateDrawLocs), new[] { typeof(List<Vector2>), typeof(float).MakeByRefType(), typeof(int) });
        _miReorder ??= AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.Reorder), new[] { typeof(int), typeof(int), typeof(int) });
        _miScenEdit ??= AccessTools.Method(typeof(ScenPart_ConfigPage_ConfigureStartingPawns), nameof(ScenPart_ConfigPage_ConfigureStartingPawns.DoEditInterface));

        EnsureVehicleFrameworkHooks();
        _externalBarOverhaulOwner = DetectExternalBarOverhaulOwner();
        _hasExternalBarOverhaulPatch = _externalBarOverhaulOwner != null;
        _hasExternalReorderPatch = ModCompatibility.HasExternalHarmonyPatch(_miReorder);
        _hasExternalScenEditPatch = ModCompatibility.HasExternalHarmonyPatch(_miScenEdit);
    }

    public static bool IsBarFeatureEnabled
    {
        get
        {
            if (RimTurboMod.Settings == null || !RimTurboMod.Settings.enableColonistBarGrouping)
            {
                return false;
            }
            EnsureExternalPatchFlags();
            return !_hasExternalBarOverhaulPatch;
        }
    }

    public static void ResetAll()
    {
        ActiveBuckets.Clear();
        for (int i = 0; i < BucketPool.Count; i++)
        {
            BucketPool[i].Pawns.Clear();
            BucketPool[i].TargetMap = null;
            BucketPool[i].TargetCaravan = null;
        }
        AllOrderedColonists.Clear();
        TmpMapPawns.Clear();
        TmpMaps.Clear();
        TmpCaravans.Clear();
        ExpandedKeys.Clear();
        PinnedKeys.Clear();
        _initializedForContext = false;
        _lastFocusMapId = -999;
        _lastWorldSelected = false;
        _lastMode = (ColonistGroupMode)(-1);
        _expandAllOverride = false;
        _userExplicitlyExpandedAll = false;
        _userExplicitlyCollapsed = false;
        _userInteractedWithGroups = false;
        _dismissedAlertCount = 0;
        _pendingJumpExpandedKey = 0;
        _nextPeriodicCheckRealtime = 0f;
        _lastFastStateHash = 0;
        _lastSlowGroupSignature = 0;
        _cachedModeBtnLabel = null;
        _cachedToggleBtnLabel = null;
        _cachedSearchBtnLabel = null;
        _externalPatchesResolved = false;
        _lastExternalPatchCheckFrame = -1000;
        LastRenderedModeBtnDeviceCenter = new Vector2(-1f, -1f);
        LastRenderedFirstChipDeviceCenter = new Vector2(-1f, -1f);
        LastRenderedToggleAllDeviceCenter = new Vector2(-1f, -1f);
        LastRenderedSearchBtnDeviceCenter = new Vector2(-1f, -1f);
    }

    public static void Install(Harmony harmony)
    {
        _miCheckRecacheEntries = AccessTools.Method(typeof(ColonistBar), "CheckRecacheEntries");
        if (_miCheckRecacheEntries != null)
        {
            harmony.Patch(
                _miCheckRecacheEntries,
                prefix: new HarmonyMethod(typeof(ColonistBarGrouping), nameof(CheckRecacheEntriesPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(ColonistBarGrouping), nameof(CheckRecacheEntriesPostfix)));
        }

        _miColonistBarOnGui = AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI));
        if (_miColonistBarOnGui != null)
        {
            harmony.Patch(
                _miColonistBarOnGui,
                prefix: new HarmonyMethod(typeof(ColonistBarGrouping), nameof(ColonistBarOnGUIPrefix)) { priority = Priority.Last });
        }

        var groupFrameRect = AccessTools.Method(typeof(ColonistBarColonistDrawer), "GroupFrameRect", new[] { typeof(int) });
        if (groupFrameRect != null)
        {
            harmony.Patch(
                groupFrameRect,
                postfix: new HarmonyMethod(typeof(ColonistBarGrouping), nameof(GroupFrameRectPostfix)));
        }

        _miReorder = AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.Reorder), new[] { typeof(int), typeof(int), typeof(int) });
        if (_miReorder != null)
        {
            harmony.Patch(
                _miReorder,
                prefix: new HarmonyMethod(typeof(ColonistBarGrouping), nameof(ReorderPrefix)) { priority = Priority.Last });
        }

        var getInOrder = AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.GetColonistsInOrder));
        if (getInOrder != null)
        {
            harmony.Patch(
                getInOrder,
                postfix: new HarmonyMethod(typeof(ColonistBarGrouping), nameof(GetColonistsInOrderPostfix)));
        }

        _miScenEdit = AccessTools.Method(typeof(ScenPart_ConfigPage_ConfigureStartingPawns), nameof(ScenPart_ConfigPage_ConfigureStartingPawns.DoEditInterface));
        if (_miScenEdit != null)
        {
            harmony.Patch(
                _miScenEdit,
                prefix: new HarmonyMethod(typeof(ColonistBarGrouping), nameof(ConfigureStartingPawnsEditPrefix)) { priority = Priority.Last });
        }

        var scenXenoEdit = AccessTools.Method(typeof(ScenPart_ConfigPage_ConfigureStartingPawns_Xenotypes), nameof(ScenPart_ConfigPage_ConfigureStartingPawns_Xenotypes.DoEditInterface));
        if (scenXenoEdit != null && !ModCompatibility.HasExternalHarmonyPatch(scenXenoEdit))
        {
            harmony.Patch(
                scenXenoEdit,
                transpiler: new HarmonyMethod(typeof(ColonistBarGrouping), nameof(LiftScenarioTenCapTranspiler)));
        }
    }

    public static IEnumerable<CodeInstruction> LiftScenarioTenCapTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var list = new List<CodeInstruction>(instructions);
        for (int i = 0; i < list.Count; i++)
        {
            CodeInstruction ci = list[i];
            if (ci.operand is float f && Mathf.Approximately(f, 10f))
            {
                bool beforeNumericField = false;
                for (int k = 1; k <= 3 && i + k < list.Count; k++)
                {
                    if (list[i + k].operand is MethodInfo mi && mi.Name.Contains("TextFieldNumeric", StringComparison.Ordinal))
                    {
                        beforeNumericField = true;
                        break;
                    }
                }
                if (beforeNumericField)
                {
                    ci.operand = 250f;
                }
            }
            yield return ci;
        }
    }

    public static bool ConfigureStartingPawnsEditPrefix(ScenPart_ConfigPage_ConfigureStartingPawns __instance, Listing_ScenEdit listing)
    {
        if (__instance == null || listing == null) return true;
        if (RimTurboMod.Settings != null && (!RimTurboMod.Settings.enableOptimizations || !RimTurboMod.Settings.enableColonistBarGrouping)) return true;
        EnsureExternalPatchFlags();
        if (_hasExternalScenEditPatch) return true;
        Rect scenPartRect = listing.GetScenPartRect(__instance, ScenPart.RowHeight * 2f);
        scenPartRect.height = ScenPart.RowHeight;
        Text.Anchor = TextAnchor.UpperRight;
        Rect rect = new Rect(scenPartRect.x - 200f, scenPartRect.y + ScenPart.RowHeight, 200f, ScenPart.RowHeight);
        rect.xMax -= 4f;
        Widgets.Label(rect, "ScenPart_StartWithPawns_OutOf".Translate());
        Text.Anchor = TextAnchor.UpperLeft;
        Widgets.TextFieldNumeric(scenPartRect, ref __instance.pawnCount, ref AccessPawnCountBuffer(__instance), 1f, 250f);
        scenPartRect.y += ScenPart.RowHeight;

        string choiceCtrlName = "TextField" + scenPartRect.y.ToString("F0") + scenPartRect.x.ToString("F0");
        bool choiceFocused = GUI.GetNameOfFocusedControl() == choiceCtrlName;
        if (__instance.pawnChoiceCount < __instance.pawnCount)
        {
            __instance.pawnChoiceCount = __instance.pawnCount;
            if (!choiceFocused)
            {
                AccessPawnChoiceBuffer(__instance) = __instance.pawnChoiceCount.ToString();
            }
        }
        // Pass min=1f so multi-digit keyboard entry (e.g. typing '1' -> '12' -> '120' when pawnCount=100) never overwrites buffer mid-keystroke!
        Widgets.TextFieldNumeric(scenPartRect, ref __instance.pawnChoiceCount, ref AccessPawnChoiceBuffer(__instance), 1f, 250f);
        choiceFocused = GUI.GetNameOfFocusedControl() == choiceCtrlName;
        if (__instance.pawnChoiceCount < __instance.pawnCount)
        {
            __instance.pawnChoiceCount = __instance.pawnCount;
            if (!choiceFocused)
            {
                AccessPawnChoiceBuffer(__instance) = __instance.pawnChoiceCount.ToString();
            }
        }
        else if (!choiceFocused)
        {
            ref string choiceBuf = ref AccessPawnChoiceBuffer(__instance);
            string canonical = __instance.pawnChoiceCount.ToString();
            if (choiceBuf != canonical)
            {
                choiceBuf = canonical;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ColonistBar TryGetPlayColonistBar()
    {
        return Current.ProgramState == ProgramState.Playing && Find.UIRoot is UIRoot_Play playRoot
            ? playRoot.mapUI?.colonistBar
            : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MarkColonistsDirtySafe()
    {
        TryGetPlayColonistBar()?.MarkColonistsDirty();
    }

    private static bool IsColonistBarVisibleNow()
    {
        if (Current.ProgramState != ProgramState.Playing || Find.UIRoot is not UIRoot_Play) return false;
        if (Verse.UI.screenWidth < 800 || Verse.UI.screenHeight < 500) return false;
        if (Find.TilePicker != null && Find.TilePicker.Active) return false;
        if (Find.PlaySettings == null || !Find.PlaySettings.showColonistBar) return false;
        return true;
    }

    private static void EnsureIcons()
    {
        if (_iconsResolved) return;
        _iconsResolved = true;
        try
        {
            Type t = typeof(ColonistBarColonistDrawer);
            _icoCombat = AccessTools.Field(t, "Icon_Attacking")?.GetValue(null) as Texture2D;
            _icoMedical = AccessTools.Field(t, "Icon_MedicalRest")?.GetValue(null) as Texture2D;
            _icoAlert = AccessTools.Field(t, "Icon_Burning")?.GetValue(null) as Texture2D;
            _icoBreak = AccessTools.Field(t, "Icon_MentalStateNonAggro")?.GetValue(null) as Texture2D;
            _icoIdle = AccessTools.Field(t, "Icon_Idle")?.GetValue(null) as Texture2D;
            _icoSleep = AccessTools.Field(t, "Icon_Sleeping")?.GetValue(null) as Texture2D;
            _icoCaravan = AccessTools.Field(t, "Icon_FormingCaravan")?.GetValue(null) as Texture2D;
        }
        catch
        {
        }
    }

    private static void EnsureWorkMetadata()
    {
        if (_workMetaInitialized) return;
        List<WorkTypeDef> all = DefDatabase<WorkTypeDef>.AllDefsListForReading;
        if (all == null || all.Count == 0) return;

        int maxIndex = 0;
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i] != null && all[i].index > maxIndex) maxIndex = all[i].index;
        }

        _workIdxToRoleKey = new int[maxIndex + 1];
        _specialistWorkDefs.Clear();

        for (int i = 0; i < all.Count; i++)
        {
            WorkTypeDef w = all[i];
            if (w == null || !w.visible) continue;
            int roleKey = MapWorkTypeToRoleKey(w);
            _workIdxToRoleKey[w.index] = roleKey;
            if (roleKey != 0)
            {
                _specialistWorkDefs.Add(w);
            }
        }
        _specialistWorkDefs.Sort((a, b) => b.naturalPriority.CompareTo(a.naturalPriority));
        _workMetaInitialized = true;
    }

    private static int MapWorkTypeToRoleKey(WorkTypeDef w)
    {
        string dn = w.defName;
        if (dn == "Firefighter" || dn == "Patient" || dn == "PatientBedRest" || dn == "BasicWorker" || dn == "Hauling" || dn == "Cleaning")
        {
            return 0; // Universal or logistics fallback
        }
        if (w == WorkTypeDefOf.Doctor || dn == "Doctor" || dn == "Childcare")
        {
            return KeyRoleMedics;
        }
        if (w == WorkTypeDefOf.Construction || w == WorkTypeDefOf.Mining || dn == "Construction" || dn == "Mining")
        {
            return KeyRoleBuilders;
        }
        if (w == WorkTypeDefOf.Growing || w == WorkTypeDefOf.PlantCutting || w == WorkTypeDefOf.Handling || w == WorkTypeDefOf.Hunting ||
            dn == "Growing" || dn == "PlantCutting" || dn == "Handling" || dn == "Hunting")
        {
            return KeyRoleFarmers;
        }
        if (w == WorkTypeDefOf.Smithing || w == WorkTypeDefOf.Crafting || dn == "Smithing" || dn == "Tailoring" || dn == "Crafting" || dn == "Cooking" || dn == "Art")
        {
            return KeyRoleCrafters;
        }
        if (w == WorkTypeDefOf.Research || w == WorkTypeDefOf.Warden || dn == "Research" || dn == "Warden" || dn == "DarkStudy")
        {
            return KeyRoleScholars;
        }
        // Modded/DLC work fallback by relevant skills
        if (w.relevantSkills != null && w.relevantSkills.Count > 0)
        {
            SkillDef sk = w.relevantSkills[0];
            if (sk == SkillDefOf.Medicine) return KeyRoleMedics;
            if (sk == SkillDefOf.Construction || sk == SkillDefOf.Mining) return KeyRoleBuilders;
            if (sk == SkillDefOf.Plants || sk == SkillDefOf.Animals || sk == SkillDefOf.Shooting) return KeyRoleFarmers;
            if (sk == SkillDefOf.Intellectual || sk == SkillDefOf.Social) return KeyRoleScholars;
            return KeyRoleCrafters;
        }
        return 0;
    }

    private static GroupBucket RentBucket(int poolIdx, int key, string title, Map map, Caravan caravan, bool offFocus, bool isAlert, Texture2D icon)
    {
        while (BucketPool.Count <= poolIdx)
        {
            BucketPool.Add(new GroupBucket());
        }
        GroupBucket b = BucketPool[poolIdx];
        b.Reset(key, title, map, caravan, offFocus, isAlert, icon);
        return b;
    }

    public static string GetModeShortLabel(ColonistGroupMode mode) => mode switch
    {
        ColonistGroupMode.ByRole => WorkAutoAssigner.Tr("RimTurbo_CB_Mode_Role", "Roles"),
        ColonistGroupMode.ByCombat => WorkAutoAssigner.Tr("RimTurbo_CB_Mode_Combat", "Combat"),
        ColonistGroupMode.ByStatus => WorkAutoAssigner.Tr("RimTurbo_CB_Mode_Status", "Status"),
        ColonistGroupMode.BySquads => WorkAutoAssigner.Tr("RimTurbo_CB_Mode_Squads", "Squads"),
        _ => WorkAutoAssigner.Tr("RimTurbo_CB_Mode_Vanilla", "Groups: Off")
    };

    public static void SetMode(ColonistGroupMode newMode)
    {
        if (RimTurboMod.Settings == null) return;
        RimTurboMod.Settings.colonistGroupMode = newMode;
        _initializedForContext = false;
        _userInteractedWithGroups = false;
        _dismissedAlertCount = 0;
        _cachedModeBtnLabel = null;
        MarkColonistsDirtySafe();
    }

    public static void ExpandOnlyGroup(int key)
    {
        GroupBucket target = null;
        for (int i = 0; i < ActiveBuckets.Count; i++)
        {
            if (ActiveBuckets[i].Key == key)
            {
                target = ActiveBuckets[i];
                break;
            }
        }

        bool worldBeforeClick = WorldRendererUtility.WorldSelected;
        bool caravanNeedsWorldSelect = target?.TargetCaravan != null &&
                                       (!worldBeforeClick || (Find.WorldSelector != null && !Find.WorldSelector.IsSelected(target.TargetCaravan)));

        if (target != null && (target.TargetCaravan != null || target.IsOffFocusMapOrCaravan))
        {
            if (target.TargetCaravan != null && !worldBeforeClick)
            {
                _pendingJumpExpandedKey = key;
            }
            JumpToBucketMapOrCaravan(target);
        }

        _userInteractedWithGroups = true;
        _expandAllOverride = false;
        _userExplicitlyExpandedAll = false;
        bool wasOnlyUnpinnedExpanded = !caravanNeedsWorldSelect &&
                                       ExpandedKeys.Contains(key) &&
                                       CountExpandedUnpinnedActive() == 1 &&
                                       !PinnedKeys.Contains(key);
        ExpandedKeys.Clear();
        foreach (int pin in PinnedKeys)
        {
            ExpandedKeys.Add(pin);
        }

        if (wasOnlyUnpinnedExpanded)
        {
            _userExplicitlyCollapsed = PinnedKeys.Count == 0;
            if (target != null && target.IsAlertCategory)
            {
                _dismissedAlertCount = target.Pawns.Count;
            }
        }
        else
        {
            _userExplicitlyCollapsed = false;
            ExpandedKeys.Add(key);
            if (target != null && target.IsAlertCategory)
            {
                _dismissedAlertCount = 0;
            }
        }

        MarkColonistsDirtySafe();
    }

    public static void ToggleGroupMulti(int key)
    {
        _userInteractedWithGroups = true;
        if (_expandAllOverride)
        {
            _expandAllOverride = false;
            _userExplicitlyExpandedAll = false;
            ExpandedKeys.Clear();
            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                ExpandedKeys.Add(ActiveBuckets[i].Key);
            }
        }

        if (ExpandedKeys.Contains(key))
        {
            ExpandedKeys.Remove(key);
            PinnedKeys.Remove(key);
            if (ExpandedKeys.Count == 0) _userExplicitlyCollapsed = true;
            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                if (ActiveBuckets[i].Key == key && ActiveBuckets[i].IsAlertCategory)
                {
                    _dismissedAlertCount = ActiveBuckets[i].Pawns.Count;
                }
            }
        }
        else
        {
            _userExplicitlyCollapsed = false;
            ExpandedKeys.Add(key);
            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                if (ActiveBuckets[i].Key == key && ActiveBuckets[i].IsAlertCategory)
                {
                    _dismissedAlertCount = 0;
                }
            }
        }
        MarkColonistsDirtySafe();
    }

    public static void ToggleExpandOrCollapseAll()
    {
        _userInteractedWithGroups = true;
        bool allCurrentlyExpanded = AreAllActiveGroupsExpanded();
        if (allCurrentlyExpanded)
        {
            _expandAllOverride = false;
            _userExplicitlyExpandedAll = false;
            _userExplicitlyCollapsed = PinnedKeys.Count == 0;
            ExpandedKeys.Clear();
            foreach (int pin in PinnedKeys)
            {
                ExpandedKeys.Add(pin);
            }
            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                if (ActiveBuckets[i].IsAlertCategory && !PinnedKeys.Contains(ActiveBuckets[i].Key))
                {
                    _dismissedAlertCount = ActiveBuckets[i].Pawns.Count;
                }
            }
        }
        else
        {
            _expandAllOverride = true;
            _userExplicitlyExpandedAll = true;
            _userExplicitlyCollapsed = false;
            ExpandedKeys.Clear();
            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                ExpandedKeys.Add(ActiveBuckets[i].Key);
            }
            _dismissedAlertCount = 0;
        }
        MarkColonistsDirtySafe();
    }

    private static int CountExpandedUnpinnedActive()
    {
        int c = 0;
        for (int i = 0; i < ActiveBuckets.Count; i++)
        {
            int k = ActiveBuckets[i].Key;
            if ((_expandAllOverride || ExpandedKeys.Contains(k)) && !PinnedKeys.Contains(k))
            {
                c++;
            }
        }
        return c;
    }

    private static bool AreAllActiveGroupsExpanded()
    {
        if (ActiveBuckets.Count == 0) return false;
        if (_expandAllOverride) return true;
        for (int i = 0; i < ActiveBuckets.Count; i++)
        {
            if (!ExpandedKeys.Contains(ActiveBuckets[i].Key)) return false;
        }
        return true;
    }

    public static bool CheckRecacheEntriesPrefix(ColonistBar __instance, out bool __state)
    {
        __state = false;
        if (__instance == null) return true;

        bool enabledNow = IsBarFeatureEnabled;
        if (enabledNow != _wasFeatureEnabled)
        {
            if (!enabledNow)
            {
                ResetAll();
            }
            _wasFeatureEnabled = enabledNow;
            _initializedForContext = false;
            AccessEntriesDirty(__instance) = true;
        }

        if (!enabledNow)
        {
            return true;
        }

        if (RimTurboMod.Settings.colonistGroupMode == ColonistGroupMode.Vanilla)
        {
            __state = AccessEntriesDirty(__instance);
            return true;
        }

        ref bool entriesDirty = ref AccessEntriesDirty(__instance);
        if (!entriesDirty)
        {
            return false;
        }

        // CRITICAL: Clear entriesDirty BEFORE CalculateDrawLocs accesses ColonistBar.Entries to prevent recursion!
        entriesDirty = false;
        _insideCustomRecache = true;
        try
        {
            RebuildGroupedEntriesAndLayout(__instance);
        }
        finally
        {
            _insideCustomRecache = false;
        }
        return false;
    }

    public static void CheckRecacheEntriesPostfix(ColonistBar __instance, bool __state)
    {
        if (!__state || !IsBarFeatureEnabled || __instance == null) return;
        if (RimTurboMod.Settings.colonistGroupMode != ColonistGroupMode.Vanilla) return;
        if (Find.PlaySettings == null || !Find.PlaySettings.showColonistBar) return;

        List<ColonistBar.Entry> entries = AccessCachedEntries(__instance);
        AllOrderedColonists.Clear();
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].pawn != null) AllOrderedColonists.Add(entries[i].pawn);
        }

        ActiveBuckets.Clear();
        if (AllOrderedColonists.Count > 0)
        {
            _lastHeaderBottomY = BarTopY + CurrentChipHeight;
            float yShift = (_lastHeaderBottomY - 21f) + PortraitTopClearance;
            List<Vector2> locs = AccessCachedDrawLocs(__instance);
            for (int i = 0; i < locs.Count; i++)
            {
                Vector2 v = locs[i];
                locs[i] = new Vector2(v.x, v.y + yShift);
            }
        }
    }

    private static void RebuildGroupedEntriesAndLayout(ColonistBar bar)
    {
        EnsureIcons();
        EnsureWorkMetadata();

        List<ColonistBar.Entry> cachedEntries = AccessCachedEntries(bar);
        List<Vector2> cachedDrawLocs = AccessCachedDrawLocs(bar);
        List<int> cachedReorderableGroups = AccessCachedReorderableGroups(bar);
        ref float cachedScale = ref AccessCachedScale(bar);

        cachedEntries.Clear();
        ActiveBuckets.Clear();
        AllOrderedColonists.Clear();

        if (Find.PlaySettings == null || !Find.PlaySettings.showColonistBar || Current.Game == null)
        {
            cachedReorderableGroups.Clear();
            bar.drawer.Notify_RecachedEntries();
            cachedDrawLocs.Clear();
            cachedScale = 1f;
            return;
        }

        ColonistGroupMode mode = RimTurboMod.Settings.colonistGroupMode;
        bool worldSelected = WorldRendererUtility.WorldSelected;
        Map focusMap = worldSelected ? null : Find.CurrentMap;
        int curFocusMapId = focusMap?.uniqueID ?? -1;

        if (!_initializedForContext || _lastMode != mode || _lastFocusMapId != curFocusMapId || _lastWorldSelected != worldSelected)
        {
            _initializedForContext = true;
            _lastMode = mode;
            _lastFocusMapId = curFocusMapId;
            _lastWorldSelected = worldSelected;
            _dismissedAlertCount = 0;
            ExpandedKeys.Clear();
            foreach (int pin in PinnedKeys) ExpandedKeys.Add(pin);
            _expandAllOverride = false;
            _userExplicitlyExpandedAll = false;
            _userExplicitlyCollapsed = false;
            if (_pendingJumpExpandedKey != 0)
            {
                ExpandedKeys.Add(_pendingJumpExpandedKey);
                _pendingJumpExpandedKey = 0;
                _needsInitialAutoFocus = false;
                _userInteractedWithGroups = true;
            }
            else
            {
                _needsInitialAutoFocus = true;
                _userInteractedWithGroups = false;
            }
        }
        else
        {
            _pendingJumpExpandedKey = 0;
        }

        int poolCursor = 0;
        TmpMaps.Clear();
        if (Find.Maps != null)
        {
            TmpMaps.AddRange(Find.Maps);
            TmpMaps.SortBy(static x => !x.IsPlayerHome, static x => x.uniqueID);
        }

        TmpCaravans.Clear();
        if (Find.WorldObjects?.Caravans != null)
        {
            List<Caravan> rawCars = Find.WorldObjects.Caravans;
            for (int c = 0; c < rawCars.Count; c++)
            {
                if (rawCars[c] != null && rawCars[c].IsPlayerControlled)
                {
                    TmpCaravans.Add(rawCars[c]);
                }
            }
            TmpCaravans.SortBy(static x => x.ID);
        }

        bool hasMultipleContexts = (TmpMaps.Count + TmpCaravans.Count) > 1;
        int focusMapColonistCount = 0;

        // First process focusMap (if viewing a map) so active-map categories always come first on the bar!
        if (focusMap != null)
        {
            CollectMapColonistsExactVanilla(focusMap, TmpMapPawns);
            focusMapColonistCount = TmpMapPawns.Count;
            BuildFocusMapCategoryBuckets(mode, focusMap, TmpMapPawns, ref poolCursor);
        }

        // Next process any other maps (or all maps when viewing the World Planet)
        for (int m = 0; m < TmpMaps.Count; m++)
        {
            Map map = TmpMaps[m];
            if (map == null || map == focusMap) continue;

            CollectMapColonistsExactVanilla(map, TmpMapPawns);
            if (TmpMapPawns.Count == 0 && !hasMultipleContexts) continue;

            string mapShort = GetShortMapName(map);
            string mapTitle = WorkAutoAssigner.TrFmt("RimTurbo_CB_Grp_MapFmt", "Map: {0}", mapShort);
            GroupBucket mb = RentBucket(poolCursor++, KeyOtherMapBase + map.uniqueID, mapTitle, map, null, offFocus: true, isAlert: false, icon: null);
            for (int p = 0; p < TmpMapPawns.Count; p++)
            {
                Pawn pawn = TmpMapPawns[p];
                mb.Pawns.Add(pawn);
                AllOrderedColonists.Add(pawn);
                ChipSeverity sev = EvaluatePawnSeverity(pawn, out _);
                if (sev > mb.WorstSeverity) mb.WorstSeverity = sev;
            }
            ActiveBuckets.Add(mb);
        }

        // Next process player Caravans
        for (int c = 0; c < TmpCaravans.Count; c++)
        {
            Caravan car = TmpCaravans[c];
            TmpMapPawns.Clear();
            List<Pawn> carPawns = car.PawnsListForReading;
            for (int i = 0; i < carPawns.Count; i++)
            {
                Pawn p = carPawns[i];
                if (p != null && (p.IsColonist || p.IsColonySubhumanPlayerControlled))
                {
                    TmpMapPawns.Add(p);
                }
            }
            if (TmpMapPawns.Count == 0) continue;
            PlayerPawnsDisplayOrderUtility.Sort(TmpMapPawns);

            string carName = string.IsNullOrWhiteSpace(car.LabelCap) ? $"#{car.ID}" : car.LabelCap.Truncate(56f);
            string carTitle = WorkAutoAssigner.TrFmt("RimTurbo_CB_Grp_CaravanFmt", "Caravan: {0}", carName);
            GroupBucket cb = RentBucket(poolCursor++, KeyCaravanBase + car.ID, carTitle, null, car, offFocus: !worldSelected, isAlert: false, icon: _icoCaravan);
            for (int p = 0; p < TmpMapPawns.Count; p++)
            {
                Pawn pawn = TmpMapPawns[p];
                cb.Pawns.Add(pawn);
                AllOrderedColonists.Add(pawn);
                ChipSeverity sev = EvaluatePawnSeverity(pawn, out _);
                if (sev > cb.WorstSeverity) cb.WorstSeverity = sev;
            }
            ActiveBuckets.Add(cb);
        }

        // Next process any Vehicle Framework AerialVehicleInFlight world objects
        if (_vehicleRecacheAerial != null)
        {
            TmpAerialVehicleEntries.Clear();
            try
            {
                _vehicleRecacheAerial(TmpAerialVehicleEntries, 0);
                int lastVehicleGrp = int.MinValue;
                GroupBucket avBucket = null;
                int avIdx = 0;
                for (int i = 0; i < TmpAerialVehicleEntries.Count; i++)
                {
                    ColonistBar.Entry ve = TmpAerialVehicleEntries[i];
                    Pawn vp = ve.pawn;
                    if (vp == null || AllOrderedColonists.Contains(vp)) continue;
                    if (avBucket == null || ve.group != lastVehicleGrp)
                    {
                        lastVehicleGrp = ve.group;
                        avIdx++;
                        string avTitle = WorkAutoAssigner.TrFmt("RimTurbo_CB_Grp_CaravanFmt", "Caravan: {0}", $"#{avIdx}");
                        avBucket = RentBucket(poolCursor++, KeyCaravanBase + 900_000 + avIdx, avTitle, null, null, offFocus: !worldSelected, isAlert: false, icon: _icoCaravan);
                        ActiveBuckets.Add(avBucket);
                    }
                    avBucket.Pawns.Add(vp);
                    AllOrderedColonists.Add(vp);
                    ChipSeverity sev = EvaluatePawnSeverity(vp, out _);
                    if (sev > avBucket.WorstSeverity) avBucket.WorstSeverity = sev;
                }
            }
            catch
            {
            }
            finally
            {
                TmpAerialVehicleEntries.Clear();
            }
        }

        TmpMapPawns.Clear();
        TmpMaps.Clear();
        TmpCaravans.Clear();
        for (int i = poolCursor; i < BucketPool.Count; i++)
        {
            GroupBucket unused = BucketPool[i];
            unused.Pawns.Clear();
            unused.TargetMap = null;
            unused.TargetCaravan = null;
            unused.Icon = null;
        }

        // Apply smart initial auto-focus when entering a map or switching modes, or fallback if non-collapsed active bucket vanished
        int relevantCount = worldSelected ? AllOrderedColonists.Count : focusMapColonistCount;
        if (relevantCount == 0)
        {
            // Viewing an empty focus map (e.g. Odyssey GravshipLandingMarker while all 70+ colonists are still inside Current.Game.Gravship.Pawns)
            // or World Planet while all colonists are in Gravship flight: do NOT burn _needsInitialAutoFocus and do NOT latch _expandAllOverride = true from 0 <= 24!
            if (!_userExplicitlyExpandedAll && !_userExplicitlyCollapsed)
            {
                _needsInitialAutoFocus = true;
                _expandAllOverride = false;
            }
        }
        else if (_needsInitialAutoFocus)
        {
            _needsInitialAutoFocus = false;
            if (relevantCount <= AutoCollapseColonistThreshold && (!worldSelected || AllOrderedColonists.Count <= AutoCollapseColonistThreshold))
            {
                _expandAllOverride = true;
                _userExplicitlyExpandedAll = false;
            }
            else
            {
                _expandAllOverride = false;
                _userExplicitlyExpandedAll = false;
                SelectDefaultAutoFocusBucket(worldSelected);
            }
        }
        else if (_expandAllOverride && !_userExplicitlyExpandedAll && relevantCount > AutoCollapseColonistThreshold)
        {
            // Colony on focus map crossed above AutoCollapseColonistThreshold (e.g. Gravship landed 70 pawns onto a GravAnchor base that had <= 24 stay-behind pawns):
            // release auto-threshold expansion and auto-focus the default active group!
            _expandAllOverride = false;
            ExpandedKeys.Clear();
            foreach (int pin in PinnedKeys) ExpandedKeys.Add(pin);
            SelectDefaultAutoFocusBucket(worldSelected);
        }
        else if (!_userExplicitlyCollapsed && !_expandAllOverride)
        {
            if (!_userInteractedWithGroups && relevantCount > 0 && relevantCount <= AutoCollapseColonistThreshold && (!worldSelected || AllOrderedColonists.Count <= AutoCollapseColonistThreshold))
            {
                _expandAllOverride = true;
                _userExplicitlyExpandedAll = false;
            }
            else
            {
                bool anyActiveExpanded = false;
                for (int i = 0; i < ActiveBuckets.Count; i++)
                {
                    if (ExpandedKeys.Contains(ActiveBuckets[i].Key) || PinnedKeys.Contains(ActiveBuckets[i].Key))
                    {
                        anyActiveExpanded = true;
                        break;
                    }
                }
                if (!anyActiveExpanded && ActiveBuckets.Count > 0)
                {
                    if (relevantCount > 0 && relevantCount <= AutoCollapseColonistThreshold && AllOrderedColonists.Count <= AutoCollapseColonistThreshold)
                    {
                        _expandAllOverride = true;
                        _userExplicitlyExpandedAll = false;
                        _userInteractedWithGroups = false;
                    }
                    else
                    {
                        SelectDefaultAutoFocusBucket(worldSelected);
                    }
                }
            }
        }

        // Auto-expand critical Alerts group if enabled and new critical emergency arises
        if (RimTurboMod.Settings.autoExpandAlertGroup && !_expandAllOverride)
        {
            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                GroupBucket b = ActiveBuckets[i];
                if (!b.IsAlertCategory || b.Pawns.Count == 0) continue;
                if (b.Pawns.Count > _dismissedAlertCount && b.WorstSeverity >= ChipSeverity.MajorWarn)
                {
                    _dismissedAlertCount = 0;
                    ExpandedKeys.Add(b.Key);
                }
            }
        }

        // Set IsPinned & IsExpanded BEFORE ComputeChipBarLayout so '* ' pinned widths wrap accurately!
        for (int i = 0; i < ActiveBuckets.Count; i++)
        {
            GroupBucket b = ActiveBuckets[i];
            b.IsPinned = PinnedKeys.Contains(b.Key);
            b.IsExpanded = _expandAllOverride || b.IsPinned || ExpandedKeys.Contains(b.Key);
        }

        // Compute Group Chip Bar row count before shifting portrait Y positions
        ComputeChipBarLayout(Verse.UI.screenWidth);

        // Populate dense 0..K-1 cachedEntries for expanded buckets ONLY
        int renderGroupIdx = 0;
        for (int i = 0; i < ActiveBuckets.Count; i++)
        {
            GroupBucket b = ActiveBuckets[i];
            if (!b.IsExpanded) continue;

            if (b.Pawns.Count > 0)
            {
                for (int p = 0; p < b.Pawns.Count; p++)
                {
                    cachedEntries.Add(new ColonistBar.Entry(b.Pawns[p], b.TargetMap, renderGroupIdx));
                }
                renderGroupIdx++;
            }
            else if (b.TargetMap != null && hasMultipleContexts)
            {
                cachedEntries.Add(new ColonistBar.Entry(null, b.TargetMap, renderGroupIdx));
                renderGroupIdx++;
            }
        }

        cachedReorderableGroups.Clear();
        for (int i = 0; i < cachedEntries.Count; i++)
        {
            cachedReorderableGroups.Add(-1);
        }

        bar.drawer.Notify_RecachedEntries();

        if (cachedEntries.Count == 0 || renderGroupIdx == 0)
        {
            cachedDrawLocs.Clear();
            cachedScale = 1f;
        }
        else
        {
            AccessDrawLocsFinder(bar).CalculateDrawLocs(cachedDrawLocs, out cachedScale, renderGroupIdx);
            if (ActiveBuckets.Count > 0)
            {
                float yShift = (_lastHeaderBottomY - 21f) + PortraitTopClearance;
                for (int i = 0; i < cachedDrawLocs.Count; i++)
                {
                    Vector2 v = cachedDrawLocs[i];
                    cachedDrawLocs[i] = new Vector2(v.x, v.y + yShift);
                }
            }
        }

        _lastFastStateHash = ComputeFastStateHash();
        _lastSlowGroupSignature = ComputeSlowGroupSignature();
    }

    private static bool _needsInitialAutoFocus;

    private static void SelectDefaultAutoFocusBucket(bool worldSelected)
    {
        if (worldSelected)
        {
            // On the World Planet, prioritize player Caravans over 100 dimmed off-focus map portraits!
            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                if (ActiveBuckets[i].TargetCaravan != null)
                {
                    ExpandedKeys.Add(ActiveBuckets[i].Key);
                    return;
                }
            }
            if (ActiveBuckets.Count > 0 && ActiveBuckets[0].Pawns.Count <= AutoCollapseColonistThreshold)
            {
                ExpandedKeys.Add(ActiveBuckets[0].Key);
            }
            return;
        }

        int firstFocusIdx = -1;
        int firstSubThresholdOrAlertIdx = -1;
        int smallestFocusIdx = -1;
        int smallestFocusCount = int.MaxValue;
        int focusBucketCount = 0;
        for (int i = 0; i < ActiveBuckets.Count; i++)
        {
            GroupBucket b = ActiveBuckets[i];
            if (!b.IsOffFocusMapOrCaravan)
            {
                if (firstFocusIdx < 0) firstFocusIdx = i;
                if (firstSubThresholdOrAlertIdx < 0 && (b.IsAlertCategory || b.Pawns.Count <= AutoCollapseColonistThreshold))
                {
                    firstSubThresholdOrAlertIdx = i;
                }
                if (b.Pawns.Count < smallestFocusCount)
                {
                    smallestFocusCount = b.Pawns.Count;
                    smallestFocusIdx = i;
                }
                focusBucketCount++;
            }
        }
        if (firstFocusIdx >= 0)
        {
            // Never auto-expand a >24-pawn non-alert mega-bucket (e.g. 68 Drafted pawns in Combat + 2 pawns in Logistics, or all 70 pawns in a single Combat/Idle bucket)
            // across the entire screen when a compact <=24-pawn group exists or when all pawns are in a single homogeneous >24 bucket!
            GroupBucket fb = ActiveBuckets[firstFocusIdx];
            if (fb.IsAlertCategory || fb.Pawns.Count <= AutoCollapseColonistThreshold)
            {
                ExpandedKeys.Add(fb.Key);
            }
            else if (focusBucketCount > 1)
            {
                int chosenIdx = firstSubThresholdOrAlertIdx >= 0 ? firstSubThresholdOrAlertIdx : smallestFocusIdx;
                if (chosenIdx >= 0)
                {
                    ExpandedKeys.Add(ActiveBuckets[chosenIdx].Key);
                }
            }
        }
    }

    private static void CollectMapColonistsExactVanilla(Map map, List<Pawn> outPawns)
    {
        outPawns.Clear();
        if (map?.mapPawns == null) return;

        outPawns.AddRange(map.mapPawns.FreeColonists);
        outPawns.AddRange(map.mapPawns.ColonySubhumansControllable);

        List<Thing> corpses = map.listerThings?.ThingsInGroup(ThingRequestGroup.Corpse);
        if (corpses != null)
        {
            for (int i = 0; i < corpses.Count; i++)
            {
                if (corpses[i] is Corpse c && !c.IsDessicated())
                {
                    Pawn inner = c.InnerPawn;
                    if (inner != null && inner.IsColonist && !outPawns.Contains(inner))
                    {
                        outPawns.Add(inner);
                    }
                }
            }
        }

        IReadOnlyList<Pawn> allSpawned = map.mapPawns.AllPawnsSpawned;
        if (allSpawned != null)
        {
            for (int i = 0; i < allSpawned.Count; i++)
            {
                if (allSpawned[i]?.carryTracker?.CarriedThing is Corpse carriedCorpse &&
                    !carriedCorpse.IsDessicated() &&
                    carriedCorpse.InnerPawn != null &&
                    carriedCorpse.InnerPawn.IsColonist &&
                    !outPawns.Contains(carriedCorpse.InnerPawn))
                {
                    outPawns.Add(carriedCorpse.InnerPawn);
                }
            }
        }

        if (_vehicleRecacheLocal != null)
        {
            try
            {
                int countBeforeVeh = outPawns.Count;
                _vehicleRecacheLocal(map, outPawns);
                // Deduplicate any vehicle crew pawn already present
                for (int i = outPawns.Count - 1; i >= countBeforeVeh; i--)
                {
                    Pawn vp = outPawns[i];
                    if (vp == null || outPawns.IndexOf(vp) < i)
                    {
                        outPawns.RemoveAt(i);
                    }
                }
            }
            catch
            {
            }
        }

        int maxOrder = 0;
        for (int i = 0; i < outPawns.Count; i++)
        {
            int d = outPawns[i].playerSettings?.displayOrder ?? 0;
            if (d > maxOrder) maxOrder = d;
        }
        for (int i = 0; i < outPawns.Count; i++)
        {
            Pawn p = outPawns[i];
            if (p.playerSettings != null && p.playerSettings.displayOrder == -9999999)
            {
                p.playerSettings.displayOrder = ++maxOrder;
            }
        }

        PlayerPawnsDisplayOrderUtility.Sort(outPawns);
    }

    private static void BuildFocusMapCategoryBuckets(ColonistGroupMode mode, Map map, List<Pawn> pawns, ref int poolCursor)
    {
        int n = pawns.Count;
        if (n == 0) return;

        if (mode == ColonistGroupMode.BySquads)
        {
            int squadSize = Mathf.Clamp(RimTurboMod.Settings.squadSize, 10, 50);
            int squadCount = (n + squadSize - 1) / squadSize;
            for (int s = 0; s < squadCount; s++)
            {
                string title = WorkAutoAssigner.TrFmt("RimTurbo_CB_Grp_SquadFmt", "Squad {0}", s + 1);
                GroupBucket sb = RentBucket(poolCursor++, KeySquadBase + s, title, map, null, offFocus: false, isAlert: false, icon: null);
                int start = s * squadSize;
                int end = Math.Min(n, start + squadSize);
                for (int i = start; i < end; i++)
                {
                    Pawn p = pawns[i];
                    sb.Pawns.Add(p);
                    AllOrderedColonists.Add(p);
                    ChipSeverity sev = EvaluatePawnSeverity(p, out _);
                    if (sev > sb.WorstSeverity) sb.WorstSeverity = sev;
                }
                ActiveBuckets.Add(sb);
            }
            return;
        }

        bool sepAlerts = RimTurboMod.Settings.separateAlertGroup;

        if (mode == ColonistGroupMode.ByCombat)
        {
            GroupBucket bAlerts = RentBucket(poolCursor++, KeyCombatAlerts, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Alerts", "Alerts"), map, null, false, true, _icoAlert);
            GroupBucket bRanged = RentBucket(poolCursor++, KeyCombatRanged, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Ranged", "Ranged"), map, null, false, false, _icoCombat);
            GroupBucket bMelee = RentBucket(poolCursor++, KeyCombatMelee, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Melee", "Melee"), map, null, false, false, null);
            GroupBucket bUnarmed = RentBucket(poolCursor++, KeyCombatUnarmed, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Unarmed", "Unarmed"), map, null, false, false, null);
            GroupBucket bPacifist = RentBucket(poolCursor++, KeyCombatPacifist, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Pacifist", "Non-Combat"), map, null, false, false, null);

            for (int i = 0; i < n; i++)
            {
                Pawn p = pawns[i];
                ChipSeverity sev = EvaluatePawnSeverity(p, out bool isCriticalEmergency);
                GroupBucket dest;
                if (sepAlerts && isCriticalEmergency)
                {
                    dest = bAlerts;
                }
                else
                {
                    dest = ClassifyCombatBucket(p, bRanged, bMelee, bUnarmed, bPacifist);
                }
                dest.Pawns.Add(p);
                if (sev > dest.WorstSeverity) dest.WorstSeverity = sev;
            }

            CommitNonEmptyBucket(bAlerts);
            CommitNonEmptyBucket(bRanged);
            CommitNonEmptyBucket(bMelee);
            CommitNonEmptyBucket(bUnarmed);
            CommitNonEmptyBucket(bPacifist);
            return;
        }

        if (mode == ColonistGroupMode.ByStatus)
        {
            GroupBucket bCrit = RentBucket(poolCursor++, KeyStatusCritical, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Critical", "Critical"), map, null, false, true, _icoAlert);
            GroupBucket bBreak = RentBucket(poolCursor++, KeyStatusBreakRisk, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_BreakRisk", "Break Risk"), map, null, false, true, _icoBreak);
            GroupBucket bDraft = RentBucket(poolCursor++, KeyStatusDrafted, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Drafted", "Combat"), map, null, false, false, _icoCombat);
            GroupBucket bIdle = RentBucket(poolCursor++, KeyStatusIdle, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Idle", "Idle"), map, null, false, false, _icoIdle);
            GroupBucket bWork = RentBucket(poolCursor++, KeyStatusWorking, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Working", "Working"), map, null, false, false, null);
            GroupBucket bRest = RentBucket(poolCursor++, KeyStatusResting, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Resting", "Sleeping"), map, null, false, false, _icoSleep);

            for (int i = 0; i < n; i++)
            {
                Pawn p = pawns[i];
                ChipSeverity sev = EvaluatePawnSeverity(p, out bool isCriticalEmergency);
                GroupBucket dest;
                if (isCriticalEmergency || (p.InBed() && p.CurrentBed()?.Medical == true))
                {
                    dest = bCrit;
                }
                else if (sev == ChipSeverity.MajorWarn || sev == ChipSeverity.MinorWarn)
                {
                    dest = bBreak;
                }
                else if (p.Drafted)
                {
                    dest = bDraft;
                }
                else if (p.jobs?.curDriver != null && p.jobs.curDriver.asleep)
                {
                    dest = bRest;
                }
                else if (p.mindState != null && p.mindState.IsIdle)
                {
                    dest = bIdle;
                }
                else
                {
                    dest = bWork;
                }
                dest.Pawns.Add(p);
                if (sev > dest.WorstSeverity) dest.WorstSeverity = sev;
            }

            CommitNonEmptyBucket(bCrit);
            CommitNonEmptyBucket(bBreak);
            CommitNonEmptyBucket(bDraft);
            CommitNonEmptyBucket(bIdle);
            CommitNonEmptyBucket(bWork);
            CommitNonEmptyBucket(bRest);
            return;
        }

        // Default: ColonistGroupMode.ByRole
        GroupBucket rAlerts = RentBucket(poolCursor++, KeyRoleAlerts, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Alerts", "Alerts"), map, null, false, true, _icoAlert);
        GroupBucket rDrafted = RentBucket(poolCursor++, KeyRoleDrafted, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Drafted", "Combat"), map, null, false, false, _icoCombat);
        GroupBucket rMedics = RentBucket(poolCursor++, KeyRoleMedics, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Medics", "Medics"), map, null, false, false, _icoMedical);
        GroupBucket rBuilders = RentBucket(poolCursor++, KeyRoleBuilders, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Builders", "Builders"), map, null, false, false, null);
        GroupBucket rFarmers = RentBucket(poolCursor++, KeyRoleFarmers, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Farmers", "Farming"), map, null, false, false, null);
        GroupBucket rCrafters = RentBucket(poolCursor++, KeyRoleCrafters, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Crafters", "Crafting"), map, null, false, false, null);
        GroupBucket rScholars = RentBucket(poolCursor++, KeyRoleScholars, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Scholars", "Research"), map, null, false, false, null);
        GroupBucket rLogistics = RentBucket(poolCursor++, KeyRoleLogistics, WorkAutoAssigner.Tr("RimTurbo_CB_Grp_Logistics", "Logistics"), map, null, false, false, null);

        bool manualPriorities = Current.Game?.playSettings?.useWorkPriorities == true;

        for (int i = 0; i < n; i++)
        {
            Pawn p = pawns[i];
            ChipSeverity sev = EvaluatePawnSeverity(p, out bool isCriticalEmergency);
            GroupBucket dest;
            if (p.Drafted)
            {
                dest = rDrafted;
            }
            else if (sepAlerts && (isCriticalEmergency || sev >= ChipSeverity.MajorWarn))
            {
                dest = rAlerts;
            }
            else
            {
                int roleKey = ClassifyPawnRoleKey(p, manualPriorities);
                dest = roleKey switch
                {
                    KeyRoleMedics => rMedics,
                    KeyRoleBuilders => rBuilders,
                    KeyRoleFarmers => rFarmers,
                    KeyRoleCrafters => rCrafters,
                    KeyRoleScholars => rScholars,
                    KeyRoleDrafted => rDrafted,
                    _ => rLogistics
                };
            }
            dest.Pawns.Add(p);
            if (sev > dest.WorstSeverity) dest.WorstSeverity = sev;
        }

        CommitNonEmptyBucket(rAlerts);
        CommitNonEmptyBucket(rDrafted);
        CommitNonEmptyBucket(rMedics);
        CommitNonEmptyBucket(rBuilders);
        CommitNonEmptyBucket(rFarmers);
        CommitNonEmptyBucket(rCrafters);
        CommitNonEmptyBucket(rScholars);
        CommitNonEmptyBucket(rLogistics);
    }

    private static void CommitNonEmptyBucket(GroupBucket b)
    {
        if (b.Pawns.Count == 0) return;
        ActiveBuckets.Add(b);
        for (int i = 0; i < b.Pawns.Count; i++)
        {
            AllOrderedColonists.Add(b.Pawns[i]);
        }
    }

    private static ChipSeverity EvaluatePawnSeverity(Pawn p, out bool isCriticalEmergency)
    {
        isCriticalEmergency = false;
        if (p == null) return ChipSeverity.Normal;
        if (p.Dead || p.Downed || p.InMentalState || p.IsBurning())
        {
            isCriticalEmergency = true;
            return ChipSeverity.Critical;
        }
        if (p.health?.hediffSet != null && (p.health.hediffSet.BleedRateTotal > 0.01f || p.health.HasHediffsNeedingTendByPlayer()))
        {
            if (p.health.hediffSet.BleedRateTotal > 0.01f || p.health.hediffSet.HasTendableNonInjuryNonMissingPartHediff())
            {
                isCriticalEmergency = true;
                return ChipSeverity.Critical;
            }
        }

        MoodThreshold mt = MoodThreshold.None;
        if (Core.OverlayAndSpeedPatches.CurrentMoodThresholdForPrefix(p, ref mt))
        {
            mt = MoodThresholdExtensions.CurrentMoodThresholdFor(p);
        }
        if (mt >= MoodThreshold.Extreme)
        {
            return ChipSeverity.MajorWarn;
        }
        if (mt == MoodThreshold.Major)
        {
            return ChipSeverity.MajorWarn;
        }
        if (mt == MoodThreshold.Minor)
        {
            return ChipSeverity.MinorWarn;
        }
        if (p.Drafted)
        {
            return ChipSeverity.Drafted;
        }
        return ChipSeverity.Normal;
    }

    private static GroupBucket ClassifyCombatBucket(Pawn p, GroupBucket bRanged, GroupBucket bMelee, GroupBucket bUnarmed, GroupBucket bPacifist)
    {
        if (p == null || p.Dead || p.DevelopmentalStage.Baby() || p.WorkTagIsDisabled(WorkTags.Violent))
        {
            return bPacifist;
        }
        if (p.IsColonySubhumanPlayerControlled && p.equipment?.Primary == null)
        {
            return bMelee; // Ghouls fight in melee natively
        }

        ThingWithComps primary = p.equipment?.Primary;
        bool brawler = p.story?.traits != null && p.story.traits.HasTrait(TraitDefOf.Brawler);
        bool shieldBlocksRanged = false;
        if (p.apparel != null)
        {
            List<Apparel> worn = p.apparel.WornApparel;
            for (int a = 0; a < worn.Count; a++)
            {
                if (worn[a].def.IsShieldThatBlocksRanged)
                {
                    shieldBlocksRanged = true;
                    break;
                }
            }
        }

        if (primary == null)
        {
            return (brawler || shieldBlocksRanged) ? bMelee : bUnarmed;
        }
        if (primary.def.IsRangedWeapon && !brawler && !shieldBlocksRanged)
        {
            return bRanged;
        }
        return bMelee;
    }

    private static int ClassifyPawnRoleKey(Pawn p, bool manualPriorities)
    {
        if (p == null || p.Dead) return KeyRoleLogistics;
        if (p.DevelopmentalStage.Baby()) return KeyRoleLogistics;
        if (p.IsColonySubhumanPlayerControlled && (p.workSettings == null || !p.workSettings.EverWork))
        {
            return !p.WorkTagIsDisabled(WorkTags.Violent) ? KeyRoleDrafted : KeyRoleLogistics;
        }
        if (p.workSettings == null || !p.workSettings.EverWork || !p.workSettings.Initialized)
        {
            return KeyRoleLogistics;
        }

        int bestPrio = 99;
        float bestSkillScore = -1f;
        int bestRoleKey = 0;

        Pawn_SkillTracker skills = p.skills;
        for (int i = 0; i < _specialistWorkDefs.Count; i++)
        {
            WorkTypeDef w = _specialistWorkDefs[i];
            int prio = p.workSettings.GetPriority(w);
            if (prio <= 0 || prio > bestPrio) continue;
            if (p.WorkTypeIsDisabled(w)) continue;

            float skScore = 0f;
            if (skills != null && w.relevantSkills != null && w.relevantSkills.Count > 0)
            {
                skScore = skills.AverageOfRelevantSkillsFor(w);
                Passion pas = skills.MaxPassionOfRelevantSkillsFor(w);
                if (pas == Passion.Major) skScore += 1.5f;
                else if (pas == Passion.Minor) skScore += 0.75f;
            }

            if (prio < bestPrio || skScore > bestSkillScore + 0.01f)
            {
                bestPrio = prio;
                bestSkillScore = skScore;
                bestRoleKey = (uint)w.index < (uint)_workIdxToRoleKey.Length ? _workIdxToRoleKey[w.index] : 0;
            }
        }

        if (bestRoleKey == 0)
        {
            return KeyRoleLogistics;
        }

        // In simple checkmark mode (where all active works share priority 3), keep unskilled generalists (< 5) in Logistics
        if (!manualPriorities && bestSkillScore < 4.5f)
        {
            return KeyRoleLogistics;
        }
        // In manual 1-4 mode, if a colonist only has [3]-[4] passion training while Hauling/Cleaning is [1], they are a dedicated Logistics worker!
        if (manualPriorities && bestPrio >= 3)
        {
            int haulPrio = WorkTypeDefOf.Hauling != null && !p.WorkTypeIsDisabled(WorkTypeDefOf.Hauling)
                ? p.workSettings.GetPriority(WorkTypeDefOf.Hauling)
                : 0;
            int cleanPrio = WorkTypeDefOf.Cleaning != null && !p.WorkTypeIsDisabled(WorkTypeDefOf.Cleaning)
                ? p.workSettings.GetPriority(WorkTypeDefOf.Cleaning)
                : 0;
            if ((haulPrio > 0 && haulPrio < bestPrio) || (cleanPrio > 0 && cleanPrio < bestPrio))
            {
                return KeyRoleLogistics;
            }
        }

        return bestRoleKey;
    }

    private static string GetShortMapName(Map map)
    {
        if (map == null) return "?";
        string label = map.Parent?.LabelCap;
        if (!string.IsNullOrWhiteSpace(label))
        {
            return label.Length > 16 ? label.Substring(0, 15) + "…" : label;
        }
        return $"#{map.Index + 1}";
    }

    private static int ComputeFastStateHash()
    {
        unchecked
        {
            int h = 17;
            h = h * 31 + (WorldRendererUtility.WorldSelected ? 1 : 0);
            h = h * 31 + (Find.CurrentMap?.uniqueID ?? -1);
            h = h * 31 + (int)RimTurboMod.Settings.colonistGroupMode;
            for (int i = 0; i < AllOrderedColonists.Count; i++)
            {
                Pawn p = AllOrderedColonists[i];
                if (p == null) continue;
                int bits = (p.Drafted ? 1 : 0) |
                           (p.Dead ? 2 : 0) |
                           (p.Downed ? 4 : 0) |
                           (p.InMentalState ? 8 : 0);
                h = h * 31 + ((p.thingIDNumber << 4) ^ bits);
            }
            return h;
        }
    }

    private static int ComputeSlowGroupSignature()
    {
        unchecked
        {
            int h = 23;
            ColonistGroupMode mode = RimTurboMod.Settings.colonistGroupMode;
            bool manual = Current.Game?.playSettings?.useWorkPriorities == true;
            h = h * 31 + (manual ? 1 : 0);
            h = h * 31 + (RimTurboMod.Settings.separateAlertGroup ? 2 : 0);

            for (int i = 0; i < AllOrderedColonists.Count; i++)
            {
                Pawn p = AllOrderedColonists[i];
                if (p == null) continue;
                ChipSeverity sev = EvaluatePawnSeverity(p, out bool crit);
                int sub = ((int)sev << 1) | (crit ? 1 : 0);
                if (mode == ColonistGroupMode.ByRole)
                {
                    sub = (sub << 8) ^ ClassifyPawnRoleKey(p, manual);
                }
                else if (mode == ColonistGroupMode.ByCombat)
                {
                    int wId = p.equipment?.Primary?.thingIDNumber ?? 0;
                    int combatCode = GetCombatRoleSignature(p);
                    sub = (sub << 8) ^ (wId << 3) ^ combatCode;
                }
                else if (mode == ColonistGroupMode.ByStatus)
                {
                    bool asleep = p.jobs?.curDriver != null && p.jobs.curDriver.asleep;
                    bool idle = p.mindState != null && p.mindState.IsIdle;
                    bool medBed = p.InBed() && p.CurrentBed()?.Medical == true;
                    sub = (sub << 4) ^ (asleep ? 1 : 0) ^ (idle ? 2 : 0) ^ (medBed ? 4 : 0);
                }
                h = h * 31 + (p.thingIDNumber ^ sub);
            }
            return h;
        }
    }

    private static void CheckDynamicGroupStateOnRepaint(ColonistBar bar)
    {
        if (RimTurboMod.Settings.colonistGroupMode == ColonistGroupMode.Vanilla) return;
        if (ReorderableWidget.Dragging) return;
        if (AccessEntriesDirty(bar)) return;

        int fastHash = ComputeFastStateHash();
        if (fastHash != _lastFastStateHash)
        {
            bar.MarkColonistsDirty();
            return;
        }

        float now = Time.unscaledTime;
        if (now >= _nextPeriodicCheckRealtime || now < _nextPeriodicCheckRealtime - 2f)
        {
            _nextPeriodicCheckRealtime = now + 0.5f;
            int slowSig = ComputeSlowGroupSignature();
            if (slowSig != _lastSlowGroupSignature)
            {
                bar.MarkColonistsDirty();
            }
        }
    }

    private static int GetCombatRoleSignature(Pawn p)
    {
        if (p == null || p.Dead || p.DevelopmentalStage.Baby() || p.WorkTagIsDisabled(WorkTags.Violent)) return 0;
        if (p.IsColonySubhumanPlayerControlled && p.equipment?.Primary == null) return 2;
        ThingWithComps primary = p.equipment?.Primary;
        bool brawler = p.story?.traits != null && p.story.traits.HasTrait(TraitDefOf.Brawler);
        bool shieldBlocksRanged = false;
        if (p.apparel != null)
        {
            List<Apparel> worn = p.apparel.WornApparel;
            for (int a = 0; a < worn.Count; a++)
            {
                if (worn[a].def.IsShieldThatBlocksRanged)
                {
                    shieldBlocksRanged = true;
                    break;
                }
            }
        }
        if (primary == null) return (brawler || shieldBlocksRanged) ? 2 : 3;
        return (primary.def.IsRangedWeapon && !brawler && !shieldBlocksRanged) ? 1 : 2;
    }

    private static Rect _modeBtnRect;
    private static Rect _toggleAllBtnRect;
    private static Rect _searchBtnRect;
    private static bool _showToggleAllBtn;
    private static bool _showSearchBtn;

    internal static IReadOnlyList<Pawn> TrackedColonistsReadOnly => AllOrderedColonists;

    public static void OpenQuickSearch()
    {
        if (Find.WindowStack == null) return;
        Dialog_ColonistQuickSearch existing = Find.WindowStack.WindowOfType<Dialog_ColonistQuickSearch>();
        if (existing != null)
        {
            existing.Close(doCloseSound: true);
            return;
        }
        Find.WindowStack.Add(new Dialog_ColonistQuickSearch());
    }

    private static void ComputeChipBarLayout(int screenWidth)
    {
        ColonistGroupMode mode = RimTurboMod.Settings.colonistGroupMode;
        LoadedLanguage curLang = LanguageDatabase.activeLanguage;
        bool tinyOk = Text.TinyFontSupported;
        int scaleBits = BitConverter.SingleToInt32Bits(Prefs.UIScale);
        float chipH = CurrentChipHeight;

        if (_cachedModeBtnLabel == null ||
            _cachedModeBtnMode != mode ||
            _cachedUiTinyFont != tinyOk ||
            _cachedUiScaleBits != scaleBits ||
            !ReferenceEquals(_cachedUiLang, curLang))
        {
            _cachedUiLang = curLang;
            _cachedModeBtnMode = mode;
            _cachedUiTinyFont = tinyOk;
            _cachedUiScaleBits = scaleBits;
            string shortMode = GetModeShortLabel(mode);
            _cachedModeBtnLabel = WorkAutoAssigner.TrFmt("RimTurbo_CB_ModeBtn", "[{0}]", shortMode);
            GameFont prev = Text.Font;
            Text.Font = GameFont.Tiny;
            _cachedModeBtnWidth = Mathf.Ceil(Text.CalcSize(_cachedModeBtnLabel).x + 14f);
            Text.Font = prev;
        }

        if (mode == ColonistGroupMode.Vanilla)
        {
            float x = (screenWidth - _cachedModeBtnWidth) * 0.5f;
            _modeBtnRect = new Rect(Mathf.Round(x), BarTopY, _cachedModeBtnWidth, chipH);
            _showToggleAllBtn = false;
            _showSearchBtn = false;
            _lastHeaderBottomY = BarTopY + chipH;
            return;
        }

        _showToggleAllBtn = ActiveBuckets.Count > 0;
        _showSearchBtn = AllOrderedColonists.Count > 0;
        bool allExpanded = AreAllActiveGroupsExpanded();
        int totalCnt = AllOrderedColonists.Count;
        if (_showToggleAllBtn && (
            _cachedToggleBtnLabel == null ||
            _cachedToggleTotalCount != totalCnt ||
            _cachedToggleIsCollapse != allExpanded ||
            _cachedToggleTinyFont != tinyOk ||
            _cachedToggleScaleBits != scaleBits ||
            !ReferenceEquals(_cachedUiLang, curLang)))
        {
            _cachedToggleTotalCount = totalCnt;
            _cachedToggleIsCollapse = allExpanded;
            _cachedToggleTinyFont = tinyOk;
            _cachedToggleScaleBits = scaleBits;
            _cachedToggleBtnLabel = allExpanded
                ? WorkAutoAssigner.Tr("RimTurbo_CB_BtnCollapseAll", "Hide")
                : WorkAutoAssigner.TrFmt("RimTurbo_CB_BtnExpandAll", "All ({0})", totalCnt);
            GameFont prev = Text.Font;
            Text.Font = GameFont.Tiny;
            _cachedToggleBtnWidth = Mathf.Ceil(Text.CalcSize(_cachedToggleBtnLabel).x + 14f);
            Text.Font = prev;
        }

        if (_showSearchBtn && (
            _cachedSearchBtnLabel == null ||
            _cachedSearchTinyFont != tinyOk ||
            _cachedSearchScaleBits != scaleBits ||
            !ReferenceEquals(_cachedSearchLang, curLang)))
        {
            _cachedSearchLang = curLang;
            _cachedSearchTinyFont = tinyOk;
            _cachedSearchScaleBits = scaleBits;
            _cachedSearchBtnLabel = WorkAutoAssigner.Tr("RimTurbo_CB_SearchBtn", "Find");
            GameFont prev = Text.Font;
            Text.Font = GameFont.Tiny;
            _cachedSearchBtnWidth = Mathf.Ceil(Text.CalcSize(_cachedSearchBtnLabel).x + 14f);
            Text.Font = prev;
        }

        float maxBarWidth = Mathf.Clamp(screenWidth - 400f, 360f, 1680f);
        int toggleIdx = _showToggleAllBtn ? (1 + ActiveBuckets.Count) : -1;
        int searchIdx = _showSearchBtn ? (1 + ActiveBuckets.Count + (_showToggleAllBtn ? 1 : 0)) : -1;
        int totalItems = 1 + ActiveBuckets.Count + (_showToggleAllBtn ? 1 : 0) + (_showSearchBtn ? 1 : 0);

        // First pass: assign rows and compute per-row widths for crisp horizontal centering
        int curRow = 0;
        float curRowW = 0f;
        Span<float> rowWidths = stackalloc float[8];
        Span<int> itemRows = stackalloc int[Math.Min(totalItems, 64)];
        Span<float> itemWidths = stackalloc float[Math.Min(totalItems, 64)];

        int clampedItems = Math.Min(totalItems, 64);
        for (int idx = 0; idx < clampedItems; idx++)
        {
            float w;
            if (idx == 0)
            {
                w = _cachedModeBtnWidth;
            }
            else if (idx <= ActiveBuckets.Count)
            {
                ActiveBuckets[idx - 1].GetChipLabelAndWidth(out w);
            }
            else if (idx == toggleIdx)
            {
                w = _cachedToggleBtnWidth;
            }
            else
            {
                w = _cachedSearchBtnWidth;
            }

            if (curRowW > 0f && curRowW + ChipGapX + w > maxBarWidth && curRow < 7)
            {
                rowWidths[curRow] = curRowW;
                curRow++;
                curRowW = w;
            }
            else
            {
                curRowW = curRowW > 0f ? (curRowW + ChipGapX + w) : w;
            }

            itemRows[idx] = curRow;
            itemWidths[idx] = w;
        }
        rowWidths[curRow] = curRowW;
        int rowCount = curRow + 1;

        // Second pass: place exact centered Rects per row
        int activeRow = -1;
        float cursorX = 0f;
        for (int idx = 0; idx < clampedItems; idx++)
        {
            int r = itemRows[idx];
            if (r != activeRow)
            {
                activeRow = r;
                cursorX = Mathf.Round((screenWidth - rowWidths[r]) * 0.5f);
            }
            float y = BarTopY + r * (chipH + ChipGapY);
            float w = itemWidths[idx];
            Rect itemRect = new Rect(cursorX, y, w, chipH);
            cursorX += w + ChipGapX;

            if (idx == 0)
            {
                _modeBtnRect = itemRect;
            }
            else if (idx <= ActiveBuckets.Count)
            {
                ActiveBuckets[idx - 1].LastRect = itemRect;
            }
            else if (idx == toggleIdx)
            {
                _toggleAllBtnRect = itemRect;
            }
            else if (idx == searchIdx)
            {
                _searchBtnRect = itemRect;
            }
        }

        _lastHeaderBottomY = BarTopY + rowCount * chipH + (rowCount - 1) * ChipGapY;
    }

    public static bool ColonistBarOnGUIPrefix(ColonistBar __instance)
    {
        if (__instance == null) return true;

        bool enabledNow = IsBarFeatureEnabled;
        if (enabledNow != _wasFeatureEnabled)
        {
            if (!enabledNow)
            {
                ResetAll();
            }
            _wasFeatureEnabled = enabledNow;
            _initializedForContext = false;
            __instance.MarkColonistsDirty();
        }

        if (!enabledNow || !IsColonistBarVisibleNow())
        {
            return true;
        }

        Event ev = Event.current;
        if (ev == null || ev.type == EventType.Layout)
        {
            return true;
        }

        if (ev.type == EventType.Repaint && !_insideCustomRecache)
        {
            CheckDynamicGroupStateOnRepaint(__instance);
        }

        // Ensure cachedEntries & ActiveBuckets are up-to-date
        _ = __instance.Entries;

        if (AllOrderedColonists.Count == 0 && ActiveBuckets.Count == 0)
        {
            return true;
        }

        ComputeChipBarLayout(Verse.UI.screenWidth);
        bool consumedClick = DrawAndHandleChipBar(__instance, ev);
        return !consumedClick;
    }

    private static bool DrawAndHandleChipBar(ColonistBar bar, Event ev)
    {
        EventType et = ev.type;
        bool isRepaint = et == EventType.Repaint;
        bool isMouseDown = et == EventType.MouseDown;
        bool isMouseUp = et == EventType.MouseUp;

        if (isRepaint)
        {
            var guiBackend = UnityStubs.Gui.GuiBackend.Current;
            LastRenderedModeBtnDeviceCenter = guiBackend != null ? guiBackend.GuiToDevicePoint(_modeBtnRect.center) : _modeBtnRect.center;
            LastRenderedFirstChipDeviceCenter = ActiveBuckets.Count > 0
                ? (guiBackend != null ? guiBackend.GuiToDevicePoint(ActiveBuckets[0].LastRect.center) : ActiveBuckets[0].LastRect.center)
                : new Vector2(-1f, -1f);
            LastRenderedToggleAllDeviceCenter = _showToggleAllBtn
                ? (guiBackend != null ? guiBackend.GuiToDevicePoint(_toggleAllBtnRect.center) : _toggleAllBtnRect.center)
                : new Vector2(-1f, -1f);
            LastRenderedSearchBtnDeviceCenter = _showSearchBtn
                ? (guiBackend != null ? guiBackend.GuiToDevicePoint(_searchBtnRect.center) : _searchBtnRect.center)
                : new Vector2(-1f, -1f);
        }

        // Handle clicks BEFORE Repaint & BEFORE vanilla portrait / dragBox / map clicks
        if (isMouseDown || isMouseUp)
        {
            if (Mouse.IsOver(_modeBtnRect))
            {
                if (isMouseDown && (ev.button == 0 || ev.button == 1))
                {
                    SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                    OpenModeDropdownMenu();
                    AbortMapDragBoxes();
                }
                ev.Use();
                return true;
            }

            if (_showToggleAllBtn && Mouse.IsOver(_toggleAllBtnRect))
            {
                if (isMouseDown && ev.button == 0)
                {
                    SoundDefOf.Tick_High.PlayOneShotOnCamera();
                    ToggleExpandOrCollapseAll();
                    AbortMapDragBoxes();
                }
                ev.Use();
                return true;
            }

            if (_showSearchBtn && Mouse.IsOver(_searchBtnRect))
            {
                if (isMouseDown && (ev.button == 0 || ev.button == 1))
                {
                    SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                    OpenQuickSearch();
                    AbortMapDragBoxes();
                }
                ev.Use();
                return true;
            }

            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                GroupBucket b = ActiveBuckets[i];
                if (!Mouse.IsOver(b.LastRect)) continue;

                if (isMouseDown)
                {
                    AbortMapDragBoxes();
                    if (ev.button == 1)
                    {
                        SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                        OpenGroupContextMenu(b);
                    }
                    else if (ev.button == 0)
                    {
                        if (ev.control || ev.command)
                        {
                            SelectGroupPawns(b, append: ev.shift, draft: false);
                        }
                        else if (ev.shift)
                        {
                            SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                            ToggleGroupMulti(b.Key);
                        }
                        else
                        {
                            SoundDefOf.Tick_High.PlayOneShotOnCamera();
                            ExpandOnlyGroup(b.Key);
                        }
                    }
                }
                ev.Use();
                return true;
            }
        }

        if (!isRepaint) return false;

        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;
        Color prevColor = GUI.color;
        List<Pawn> highlights = AccessColonistsToHighlight(bar);

        try
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            Text.WordWrap = false;

            // 1. Mode Button
            DrawSingleChip(
                bar,
                _modeBtnRect,
                _cachedModeBtnLabel,
                icon: null,
                bgCol: new Color(0.11f, 0.14f, 0.19f, 0.88f),
                borderCol: new Color(0.45f, 0.62f, 0.82f, 0.8f),
                accentCol: Color.clear,
                alertHighlight: false);

            if (Mouse.IsOver(_modeBtnRect))
            {
                TooltipHandler.TipRegion(_modeBtnRect, ModeBtnTipGetter, 14600801);
            }

            // 2. Category / Squad / Map / Caravan Chips
            for (int i = 0; i < ActiveBuckets.Count; i++)
            {
                GroupBucket b = ActiveBuckets[i];
                string lbl = b.GetChipLabelAndWidth(out _);
                bool hasAlertHover = false;
                if (highlights != null && highlights.Count > 0 && !b.IsExpanded)
                {
                    for (int h = 0; h < highlights.Count; h++)
                    {
                        if (b.Pawns.Contains(highlights[h]))
                        {
                            hasAlertHover = true;
                            break;
                        }
                    }
                }

                GetChipColors(b, out Color bg, out Color border, out Color accent);
                DrawSingleChip(bar, b.LastRect, lbl, b.Icon, bg, border, accent, hasAlertHover);

                if (Mouse.IsOver(b.LastRect))
                {
                    TooltipHandler.TipRegion(b.LastRect, b.CachedTipGetter, 14600810 + b.Key);
                }
            }

            // 3. Expand All / Hide All Button
            if (_showToggleAllBtn)
            {
                DrawSingleChip(
                    bar,
                    _toggleAllBtnRect,
                    _cachedToggleBtnLabel,
                    icon: null,
                    bgCol: new Color(0.14f, 0.16f, 0.19f, 0.84f),
                    borderCol: new Color(0.42f, 0.45f, 0.50f, 0.72f),
                    accentCol: Color.clear,
                    alertHighlight: false);

                if (Mouse.IsOver(_toggleAllBtnRect))
                {
                    TooltipHandler.TipRegion(_toggleAllBtnRect, ToggleBtnTipGetter, 14600802);
                }
            }

            // 4. Quick Colonist Search Button
            if (_showSearchBtn)
            {
                DrawSingleChip(
                    bar,
                    _searchBtnRect,
                    _cachedSearchBtnLabel,
                    icon: null,
                    bgCol: new Color(0.12f, 0.16f, 0.21f, 0.86f),
                    borderCol: new Color(0.44f, 0.58f, 0.74f, 0.78f),
                    accentCol: Color.clear,
                    alertHighlight: false);

                if (Mouse.IsOver(_searchBtnRect))
                {
                    TooltipHandler.TipRegion(_searchBtnRect, SearchBtnTipGetter, 14600803);
                }
            }
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
            GUI.color = prevColor;
        }
        return false;
    }

    private static void GetChipColors(GroupBucket b, out Color bg, out Color border, out Color accent)
    {
        accent = b.WorstSeverity switch
        {
            ChipSeverity.Critical => new Color(0.95f, 0.22f, 0.22f, 0.95f),
            ChipSeverity.MajorWarn => new Color(0.96f, 0.58f, 0.14f, 0.95f),
            ChipSeverity.MinorWarn => new Color(0.92f, 0.82f, 0.22f, 0.90f),
            ChipSeverity.Drafted => new Color(0.32f, 0.75f, 0.98f, 0.92f),
            _ => Color.clear
        };

        if (b.IsExpanded)
        {
            bg = b.WorstSeverity == ChipSeverity.Critical
                ? new Color(0.42f, 0.14f, 0.14f, 0.94f)
                : new Color(0.22f, 0.34f, 0.48f, 0.94f);
            border = b.WorstSeverity == ChipSeverity.Critical
                ? new Color(1f, 0.42f, 0.42f, 0.98f)
                : new Color(0.68f, 0.85f, 1f, 0.96f);
        }
        else
        {
            bg = b.WorstSeverity == ChipSeverity.Critical
                ? new Color(0.28f, 0.10f, 0.10f, 0.86f)
                : (b.IsOffFocusMapOrCaravan
                    ? new Color(0.11f, 0.12f, 0.14f, 0.72f)
                    : new Color(0.13f, 0.15f, 0.18f, 0.84f));
            border = b.WorstSeverity == ChipSeverity.Critical
                ? new Color(0.85f, 0.28f, 0.28f, 0.88f)
                : new Color(0.38f, 0.42f, 0.48f, 0.68f);
        }
    }

    private static void DrawSingleChip(
        ColonistBar bar,
        Rect rect,
        string label,
        Texture2D icon,
        Color bgCol,
        Color borderCol,
        Color accentCol,
        bool alertHighlight)
    {
        float msgAlpha = bar.GetEntryRectAlpha(rect);
        bool hovered = Mouse.IsOver(rect);
        if (hovered)
        {
            bgCol = new Color(
                Mathf.Min(1f, bgCol.r + 0.09f),
                Mathf.Min(1f, bgCol.g + 0.09f),
                Mathf.Min(1f, bgCol.b + 0.11f),
                Mathf.Min(1f, bgCol.a + 0.08f));
            borderCol = new Color(
                Mathf.Min(1f, borderCol.r + 0.18f),
                Mathf.Min(1f, borderCol.g + 0.18f),
                Mathf.Min(1f, borderCol.b + 0.18f),
                1f);
        }

        bgCol.a *= msgAlpha;
        borderCol.a *= msgAlpha;

        Widgets.DrawBoxSolid(rect, bgCol);
        if (accentCol.a > 0.01f)
        {
            accentCol.a *= msgAlpha;
            Widgets.DrawBoxSolid(new Rect(rect.x + 1f, rect.yMax - 3f, rect.width - 2f, 2f), accentCol);
        }

        GUI.color = alertHighlight ? new Color(1f, 1f, 1f, msgAlpha) : borderCol;
        Widgets.DrawBox(rect, alertHighlight ? 2 : 1);

        Rect textRect = rect;
        if (icon != null)
        {
            GUI.color = new Color(1f, 1f, 1f, 0.92f * msgAlpha);
            Rect icoRect = new Rect(rect.x + 5f, rect.y + (rect.height - 13f) * 0.5f, 13f, 13f);
            GUI.DrawTexture(icoRect, icon);
            textRect.xMin += 15f;
        }

        GUI.color = new Color(0.96f, 0.97f, 0.99f, msgAlpha);
        Widgets.Label(textRect, label);
    }

    private static void AbortMapDragBoxes()
    {
        if (Find.Selector?.dragBox != null) Find.Selector.dragBox.active = false;
        if (Find.Selector?.gotoController?.Active == true) Find.Selector.gotoController.Deactivate();
        if (Find.WorldSelector?.dragBox != null) Find.WorldSelector.dragBox.active = false;
    }

    public static bool CanDraftColonistNow(Pawn p)
    {
        if (p == null || p.Dead || p.Downed || !p.Spawned || p.InMentalState || p.Deathresting) return false;
        if (p.DevelopmentalStage.Baby()) return false;
        if (!p.IsColonistPlayerControlled && !p.IsColonySubhumanPlayerControlled) return false;
        if (p.drafter == null || !p.drafter.ShowDraftGizmo) return false;
        Lord lord = p.GetLord();
        if (lord != null && !lord.AllowsDrafting(p)) return false;
        return true;
    }

    private static void PersistSettingsSafe()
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

    private static void JumpToBucketMapOrCaravan(GroupBucket b)
    {
        if (b.TargetCaravan != null)
        {
            if (WorldRendererUtility.WorldSelected)
            {
                Find.WorldSelector?.ClearSelection();
                Find.WorldSelector?.Select(b.TargetCaravan);
                Find.WorldCameraDriver?.JumpTo(b.TargetCaravan.Tile);
            }
            else if (b.Pawns.Count > 0)
            {
                CameraJumper.TryJumpAndSelect(b.Pawns[0]);
            }
        }
        else if (b.TargetMap != null)
        {
            if (!CameraJumper.TryHideWorld() && Find.CurrentMap != b.TargetMap)
            {
                SoundDefOf.MapSelected.PlayOneShotOnCamera();
            }
            Current.Game.CurrentMap = b.TargetMap;
        }
    }

    internal static int SelectGroupPawns(GroupBucket b, bool append, bool draft, bool? setDraftState = null)
    {
        if (b == null) return 0;
        if (b.TargetCaravan != null)
        {
            CameraJumper.TryJumpAndSelect(b.TargetCaravan);
            return b.Pawns.Count;
        }
        if (b.TargetMap != null && (WorldRendererUtility.WorldSelected || Find.CurrentMap != b.TargetMap))
        {
            CameraJumper.TryHideWorld();
            Current.Game.CurrentMap = b.TargetMap;
        }

        Selector sel = Find.Selector;
        if (sel == null) return 0;
        if (!append) sel.ClearSelection();

        int selectedCount = 0;
        for (int i = 0; i < b.Pawns.Count; i++)
        {
            Pawn p = b.Pawns[i];
            if (p == null) continue;
            if (setDraftState.HasValue)
            {
                if (setDraftState.Value)
                {
                    if (!p.Drafted && CanDraftColonistNow(p))
                    {
                        p.drafter.Drafted = true;
                    }
                }
                else if (p.Drafted && p.drafter != null)
                {
                    p.drafter.Drafted = false;
                }
            }
            else if (draft && !p.Drafted && CanDraftColonistNow(p))
            {
                p.drafter.Drafted = true;
            }

            Thing target = (p.Dead && p.Corpse != null && p.Corpse.Spawned) ? (Thing)p.Corpse : p;
            if (target.Spawned && !sel.IsSelected(target))
            {
                sel.Select(target, playSound: false, forceDesignatorDeselect: true);
                selectedCount++;
            }
        }

        if (selectedCount > 0)
        {
            SoundDefOf.ThingSelected.PlayOneShotOnCamera();
        }
        MarkColonistsDirtySafe();
        return selectedCount;
    }

    public static void OpenModeDropdownMenu()
    {
        int sqSize = Mathf.Clamp(RimTurboMod.Settings?.squadSize ?? 20, 10, 50);
        string onStr = WorkAutoAssigner.Tr("RimTurbo_CB_StateOn", "ON");
        string offStr = WorkAutoAssigner.Tr("RimTurbo_CB_StateOff", "OFF");

        var opts = new List<FloatMenuOption>
        {
            new FloatMenuOption(
                WorkAutoAssigner.Tr("RimTurbo_CB_Menu_ModeRole", "Group by Role / Work Specialization"),
                () => { SetMode(ColonistGroupMode.ByRole); PersistSettingsSafe(); }),
            new FloatMenuOption(
                WorkAutoAssigner.Tr("RimTurbo_CB_Menu_ModeCombat", "Group by Combat / Weapon Type"),
                () => { SetMode(ColonistGroupMode.ByCombat); PersistSettingsSafe(); }),
            new FloatMenuOption(
                WorkAutoAssigner.Tr("RimTurbo_CB_Menu_ModeStatus", "Group by Status & Mood"),
                () => { SetMode(ColonistGroupMode.ByStatus); PersistSettingsSafe(); }),
            new FloatMenuOption(
                WorkAutoAssigner.TrFmt("RimTurbo_CB_Menu_ModeSquads", "Group into Fixed Squads ({0})", sqSize),
                () => { SetMode(ColonistGroupMode.BySquads); PersistSettingsSafe(); }),
            new FloatMenuOption(
                WorkAutoAssigner.Tr("RimTurbo_CB_Menu_ModeVanilla", "Ungrouped (Vanilla Colonist Bar)"),
                () => { SetMode(ColonistGroupMode.Vanilla); PersistSettingsSafe(); }),
            new FloatMenuOption(
                WorkAutoAssigner.TrFmt(
                    "RimTurbo_CB_Menu_SepAlerts",
                    "Separate \"Alerts\" Priority Group: {0}",
                    RimTurboMod.Settings.separateAlertGroup ? onStr : offStr),
                () =>
                {
                    RimTurboMod.Settings.separateAlertGroup = !RimTurboMod.Settings.separateAlertGroup;
                    _dismissedAlertCount = 0;
                    MarkColonistsDirtySafe();
                    PersistSettingsSafe();
                }),
            new FloatMenuOption(
                WorkAutoAssigner.TrFmt(
                    "RimTurbo_CB_Menu_AutoAlerts",
                    "Auto-Expand Critical Alerts: {0}",
                    RimTurboMod.Settings.autoExpandAlertGroup ? onStr : offStr),
                () =>
                {
                    RimTurboMod.Settings.autoExpandAlertGroup = !RimTurboMod.Settings.autoExpandAlertGroup;
                    _dismissedAlertCount = 0;
                    MarkColonistsDirtySafe();
                    PersistSettingsSafe();
                }),
            new FloatMenuOption(
                WorkAutoAssigner.Tr("RimTurbo_CB_Menu_QuickSearch", "Find Colonist..."),
                OpenQuickSearch)
        };
        Find.WindowStack.Add(new FloatMenu(opts));
    }

    private static void OpenGroupContextMenu(GroupBucket b)
    {
        var opts = new List<FloatMenuOption>(6);
        int groupKey = b.Key;

        if (b.TargetCaravan != null)
        {
            opts.Add(new FloatMenuOption(
                WorkAutoAssigner.TrFmt("RimTurbo_CB_Ctx_SelectCaravan", "Select caravan: {0}", b.TargetCaravan.LabelCap),
                () => JumpToBucketMapOrCaravan(b)));
        }
        else
        {
            if (b.TargetMap != null && (WorldRendererUtility.WorldSelected || Find.CurrentMap != b.TargetMap))
            {
                opts.Add(new FloatMenuOption(
                    WorkAutoAssigner.TrFmt("RimTurbo_CB_Ctx_JumpMap", "Switch to map: {0}", GetShortMapName(b.TargetMap)),
                    () => JumpToBucketMapOrCaravan(b)));
            }

            if (b.Pawns.Count > 0)
            {
                int count = b.Pawns.Count;
                opts.Add(new FloatMenuOption(
                    WorkAutoAssigner.TrFmt("RimTurbo_CB_Ctx_SelectAll", "Select all in group ({0})", count),
                    () => SelectGroupPawns(b, append: false, draft: false)));

                opts.Add(new FloatMenuOption(
                    WorkAutoAssigner.TrFmt("RimTurbo_CB_Ctx_AddSelect", "Add group to selection ({0})", count),
                    () => SelectGroupPawns(b, append: true, draft: false)));

                int draftCapable = 0;
                int currentlyDrafted = 0;
                for (int i = 0; i < b.Pawns.Count; i++)
                {
                    Pawn p = b.Pawns[i];
                    if (p != null)
                    {
                        if (p.Drafted && p.drafter != null) currentlyDrafted++;
                        if (CanDraftColonistNow(p)) draftCapable++;
                    }
                }

                if (draftCapable > 0)
                {
                    opts.Add(new FloatMenuOption(
                        WorkAutoAssigner.TrFmt("RimTurbo_CB_Ctx_SelectDraft", "Select & Draft all ({0})", draftCapable),
                        () => SelectGroupPawns(b, append: false, draft: true, setDraftState: true)));
                }
                if (currentlyDrafted > 0)
                {
                    opts.Add(new FloatMenuOption(
                        WorkAutoAssigner.TrFmt("RimTurbo_CB_Ctx_Undraft", "Undraft all in group ({0})", currentlyDrafted),
                        () => SelectGroupPawns(b, append: false, draft: false, setDraftState: false)));
                }
            }
        }

        bool pinned = PinnedKeys.Contains(groupKey);
        opts.Add(new FloatMenuOption(
            pinned
                ? WorkAutoAssigner.Tr("RimTurbo_CB_Ctx_Unpin", "Unpin group")
                : WorkAutoAssigner.Tr("RimTurbo_CB_Ctx_Pin", "Pin group always expanded"),
            () =>
            {
                _userInteractedWithGroups = true;
                if (PinnedKeys.Contains(groupKey))
                {
                    PinnedKeys.Remove(groupKey);
                }
                else
                {
                    PinnedKeys.Add(groupKey);
                    ExpandedKeys.Add(groupKey);
                }
                MarkColonistsDirtySafe();
            }));

        Find.WindowStack.Add(new FloatMenu(opts));
    }

    public static void GroupFrameRectPostfix(ref Rect __result)
    {
        if (!IsBarFeatureEnabled) return;
        if (ActiveBuckets.Count == 0 && AllOrderedColonists.Count == 0) return;

        float minTop = _lastHeaderBottomY + 2f;
        if (__result.yMin < minTop && __result.yMax > minTop + 4f)
        {
            __result.yMin = minTop;
        }
    }

    public static bool ReorderPrefix(ColonistBar __instance, int from, int to, int entryGroup)
    {
        if (!IsBarFeatureEnabled || _hasExternalReorderPatch || __instance == null || RimTurboMod.Settings.colonistGroupMode == ColonistGroupMode.Vanilla)
        {
            return true;
        }

        List<ColonistBar.Entry> cachedEntries = AccessCachedEntries(__instance);
        int num = 0;
        Pawn movedPawn = null;
        Pawn targetPawn = null;
        Pawn lastInGroup = null;
        for (int i = 0; i < cachedEntries.Count; i++)
        {
            if (cachedEntries[i].group == entryGroup && cachedEntries[i].pawn != null)
            {
                if (num == from) movedPawn = cachedEntries[i].pawn;
                if (num == to) targetPawn = cachedEntries[i].pawn;
                lastInGroup = cachedEntries[i].pawn;
                num++;
            }
        }

        if (from == to || to == from + 1 || movedPawn?.playerSettings == null || lastInGroup?.playerSettings == null || movedPawn == targetPawn)
        {
            return false;
        }

        // Sort ALL tracked colonists by their true global displayOrder (NOT transient status/role bucket order!)
        // so reordering within one group never scrambles Work/Schedule/Squad order of uninvolved groups.
        TmpMapPawns.Clear();
        TmpMapPawns.AddRange(AllOrderedColonists);
        PlayerPawnsDisplayOrderUtility.Sort(TmpMapPawns);

        int curIdx = TmpMapPawns.IndexOf(movedPawn);
        if (curIdx >= 0)
        {
            TmpMapPawns.RemoveAt(curIdx);
            int insertIdx = targetPawn != null
                ? TmpMapPawns.IndexOf(targetPawn)
                : (TmpMapPawns.IndexOf(lastInGroup) + 1);
            insertIdx = Mathf.Clamp(insertIdx < 0 ? TmpMapPawns.Count : insertIdx, 0, TmpMapPawns.Count);
            TmpMapPawns.Insert(insertIdx, movedPawn);

            for (int i = 0; i < TmpMapPawns.Count; i++)
            {
                Pawn p = TmpMapPawns[i];
                if (p?.playerSettings != null)
                {
                    p.playerSettings.displayOrder = i;
                }
            }
        }
        TmpMapPawns.Clear();

        __instance.MarkColonistsDirty();
        MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
        return false;
    }

    public static void GetColonistsInOrderPostfix(List<Pawn> __result)
    {
        if (!IsBarFeatureEnabled || RimTurboMod.Settings.colonistGroupMode == ColonistGroupMode.Vanilla) return;
        if (__result == null || AllOrderedColonists.Count == 0) return;
        if (Find.PlaySettings == null || !Find.PlaySettings.showColonistBar) return;

        // If 0 portraits are visible OR the only expanded group has no spawned map pawns (e.g. a Dead corpse or Caravan),
        // fall back to AllOrderedColonists so ',' and '.' hotkeys never go dead while living colonists exist on the map!
        bool hasAnySpawned = false;
        for (int i = 0; i < __result.Count; i++)
        {
            Pawn p = __result[i];
            if (p != null && p.Spawned && p.def.selectable)
            {
                hasAnySpawned = true;
                break;
            }
        }
        if (hasAnySpawned) return;

        if (__result.Count == 0)
        {
            __result.AddRange(AllOrderedColonists);
        }
        else
        {
            for (int i = 0; i < AllOrderedColonists.Count; i++)
            {
                Pawn p = AllOrderedColonists[i];
                if (p != null && !__result.Contains(p))
                {
                    __result.Add(p);
                }
            }
        }
    }
}

public sealed class Dialog_ColonistQuickSearch : Window
{
    private const string SearchControlName = "RimTurbo_QuickSearchField";
    private string _query = "";
    private Vector2 _scrollPos;
    private bool _focusedOnce;
    private readonly List<Pawn> _matches = new(64);

    public override Vector2 InitialSize => new Vector2(460f, 430f);

    public Dialog_ColonistQuickSearch()
    {
        doCloseX = true;
        draggable = true;
        absorbInputAroundWindow = false;
        closeOnClickedOutside = true;
        forcePause = false;
        preventCameraMotion = false;
        layer = WindowLayer.Dialog;
    }

    protected override void SetInitialSizeAndPosition()
    {
        base.SetInitialSizeAndPosition();
        float topY = Mathf.Clamp(ColonistBarGrouping.LastHeaderBottomY + 12f, 36f, Verse.UI.screenHeight - windowRect.height - 24f);
        windowRect = new Rect(
            Mathf.Round((Verse.UI.screenWidth - windowRect.width) * 0.5f),
            Mathf.Round(topY),
            windowRect.width,
            windowRect.height);
    }

    public static bool MatchesQuery(Pawn p, string query)
    {
        if (p == null) return false;
        if (string.IsNullOrWhiteSpace(query)) return true;

        string q = query.Trim();
        if (!string.IsNullOrEmpty(p.LabelShort) && p.LabelShort.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (p.Name != null && p.Name.ToStringFull.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (p.story != null && !string.IsNullOrEmpty(p.story.TitleShort) && p.story.TitleShort.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (p.equipment?.Primary != null && p.equipment.Primary.LabelShort.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (p.CurJobDef != null && !string.IsNullOrEmpty(p.CurJobDef.reportString) && p.CurJobDef.reportString.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (p.Map?.Parent?.LabelCap != null && p.Map.Parent.LabelCap.ToString().IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        Caravan car = p.GetCaravan();
        if (car != null && !string.IsNullOrEmpty(car.LabelCap) && car.LabelCap.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (p.Drafted && ("drafted".IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || "призван".IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
        if (p.Downed && ("downed".IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || "ранен".IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
        return false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;

        try
        {
            float y = inRect.y;
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(inRect.x, y, inRect.width, 24f),
                WorkAutoAssigner.Tr("RimTurbo_CB_SearchTitle", "Quick-Find Colonist"));
            y += 26f;

            // Search input field + Clear button
            Rect inputRect = new Rect(inRect.x, y, inRect.width - 68f, 28f);
            GUI.SetNextControlName(SearchControlName);
            _query = Widgets.TextField(inputRect, _query ?? "");
            if (!_focusedOnce)
            {
                _focusedOnce = true;
                Verse.UI.FocusControl(SearchControlName, this);
            }

            if (Widgets.ButtonText(new Rect(inputRect.xMax + 6f, y, 62f, 28f),
                WorkAutoAssigner.Tr("RimTurbo_CB_SearchClear", "Clear")))
            {
                _query = "";
            }
            y += 34f;

            // Collect matches across all tracked colonists (fallback to FreeColonists if vanilla mode)
            _matches.Clear();
            IReadOnlyList<Pawn> source = ColonistBarGrouping.TrackedColonistsReadOnly;
            if (source == null || source.Count == 0)
            {
                source = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists;
            }
            if (source != null)
            {
                for (int i = 0; i < source.Count; i++)
                {
                    Pawn p = source[i];
                    if (MatchesQuery(p, _query))
                    {
                        _matches.Add(p);
                    }
                }
            }

            // Enter jumps to top match immediately
            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown && (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) && _matches.Count > 0)
            {
                JumpToPawn(_matches[0], draft: false);
                ev.Use();
                Close(doCloseSound: false);
                return;
            }

            Text.Font = GameFont.Tiny;
            GUI.color = new Color(0.75f, 0.80f, 0.86f);
            Widgets.Label(new Rect(inRect.x, y, inRect.width, 18f),
                WorkAutoAssigner.TrFmt("RimTurbo_CB_SearchHint", "Matches: {0}  |  LMB / Enter: Jump & select  |  RMB: Select & draft", _matches.Count));
            GUI.color = Color.white;
            y += 20f;

            Rect listOuter = new Rect(inRect.x, y, inRect.width, inRect.yMax - y);
            Widgets.DrawMenuSection(listOuter);
            Rect listInner = listOuter.ContractedBy(4f);

            float rowH = 30f;
            Rect viewRect = new Rect(0f, 0f, listInner.width - 16f, Math.Max(listInner.height, _matches.Count * rowH));
            Widgets.BeginScrollView(listInner, ref _scrollPos, viewRect);

            for (int i = 0; i < _matches.Count; i++)
            {
                Pawn p = _matches[i];
                Rect row = new Rect(0f, i * rowH, viewRect.width, rowH - 2f);
                if (Mouse.IsOver(row)) Widgets.DrawHighlight(row);
                else if ((i & 1) == 1) Widgets.DrawLightHighlight(row);

                Color nameCol = Color.white;
                if (p.Dead || p.Downed || p.InMentalState) nameCol = new Color(1f, 0.45f, 0.45f);
                else if (p.Drafted) nameCol = new Color(0.45f, 0.85f, 1f);

                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = nameCol;
                string nameTxt = p.LabelShortCap;
                if (p.story != null && !string.IsNullOrEmpty(p.story.TitleShortCap))
                {
                    nameTxt += " — " + p.story.TitleShortCap;
                }
                Widgets.Label(new Rect(row.x + 6f, row.y, row.width * 0.58f, row.height), nameTxt);

                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = new Color(0.78f, 0.82f, 0.88f);
                string rightInfo = p.equipment?.Primary != null
                    ? p.equipment.Primary.LabelShortCap
                    : (p.GetCaravan() != null ? p.GetCaravan().LabelCap : (p.Map?.Parent?.LabelCap.ToString() ?? ""));
                Widgets.Label(new Rect(row.x + row.width * 0.60f, row.y, row.width * 0.38f, row.height), rightInfo);
                GUI.color = Color.white;

                if (ev != null && ev.type == EventType.MouseDown && Mouse.IsOver(row))
                {
                    if (ev.button == 0)
                    {
                        JumpToPawn(p, draft: false);
                        ev.Use();
                        Close(doCloseSound: false);
                        return;
                    }
                    if (ev.button == 1)
                    {
                        JumpToPawn(p, draft: true);
                        ev.Use();
                        Close(doCloseSound: false);
                        return;
                    }
                }
            }

            Widgets.EndScrollView();
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
    }

    private static void JumpToPawn(Pawn p, bool draft)
    {
        if (p == null) return;
        if (draft && !p.Dead && !p.Downed && p.drafter != null && !p.InMentalState && !p.DevelopmentalStage.Baby())
        {
            p.drafter.Drafted = true;
        }
        CameraJumper.TryJumpAndSelect(p);
        SoundDefOf.ThingSelected.PlayOneShotOnCamera();
    }
}

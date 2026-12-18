using System;
using System.Collections.Generic;
using RimTurbo.UI;
using RimTurbo.Work;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimTurbo;

public enum RimTurboSettingsPreset : byte
{
    Balanced = 0,
    MaxTps = 1,
    MaxCompat = 2
}

public class RimTurboSettings : ModSettings
{
    public bool enableOptimizations = true;
    public bool enableParallelTicking = true;
    public bool enableStatCaching = true;
    public bool enableWorkGiverOptimizations = true;
    public bool enableHaulAndStorageIndex = true;
    public bool enableNeedsAndSocialFastPath = true;
    public bool enableRoomAndGlowFastPath = true;
    public bool enableCombatTargetCaching = true;
    public bool enableFrameOptimizations = true;
    public bool enableColonistBarGrouping = true;
    public ColonistGroupMode colonistGroupMode = ColonistGroupMode.ByRole;
    public bool separateAlertGroup = true;
    public bool autoExpandAlertGroup = true;
    public int squadSize = 20;
    public bool showWorkTabAutoAssignButton = true;
    public bool enableUncappedSpeed4 = true;
    public bool showTpsOverlay = true;
    public bool compactTpsOverlay = false;
    public bool tpsOverlayCustomPos = false;
    public float tpsOverlayPosX = -1f;
    public float tpsOverlayPosY = -1f;
    public int maxWorkerThreads = 0; // 0 = auto (Environment.ProcessorCount)
    public bool showChangelogLetter = true;
    public string lastSeenChangelogVersion = "";
    public List<string> lockedAutoAssignWorkDefs = new List<string>();
    public List<string> lockedAutoAssignPawnKeys = new List<string>();

    private Vector2 _scrollPos;
    private float _lastViewHeight = 640f;

    public void ApplyPreset(RimTurboSettingsPreset preset)
    {
        enableOptimizations = true;
        enableStatCaching = true;
        enableWorkGiverOptimizations = true;
        enableHaulAndStorageIndex = true;
        enableNeedsAndSocialFastPath = true;
        enableRoomAndGlowFastPath = true;
        enableCombatTargetCaching = true;
        enableFrameOptimizations = true;

        switch (preset)
        {
            case RimTurboSettingsPreset.MaxTps:
                enableParallelTicking = true;
                maxWorkerThreads = 0;
                enableUncappedSpeed4 = true;
                enableColonistBarGrouping = true;
                if (colonistGroupMode == ColonistGroupMode.Vanilla) colonistGroupMode = ColonistGroupMode.ByRole;
                separateAlertGroup = true;
                autoExpandAlertGroup = true;
                showWorkTabAutoAssignButton = true;
                showTpsOverlay = true;
                break;

            case RimTurboSettingsPreset.MaxCompat:
                enableParallelTicking = false;
                maxWorkerThreads = 1;
                enableUncappedSpeed4 = false;
                break;

            default: // Balanced (Defaults)
                enableParallelTicking = true;
                maxWorkerThreads = 0;
                enableUncappedSpeed4 = true;
                enableColonistBarGrouping = true;
                colonistGroupMode = ColonistGroupMode.ByRole;
                separateAlertGroup = true;
                autoExpandAlertGroup = true;
                squadSize = 20;
                showWorkTabAutoAssignButton = true;
                showTpsOverlay = true;
                compactTpsOverlay = false;
                tpsOverlayCustomPos = false;
                tpsOverlayPosX = -1f;
                tpsOverlayPosY = -1f;
                break;
        }

        if (RimTurboMod.BenchMode == null)
        {
            RimTurboMod.OptimizationsActive = enableOptimizations;
        }
        Core.TurboSpinPool.ApplyRuntimeOptimizationState(
            enableOptimizations &&
            enableParallelTicking &&
            !Core.ModCompatibility.IncompatibleMultiThreaderActive &&
            maxWorkerThreads != 1 &&
            RimTurboMod.OptimizationsActive);
        ColonistBarGrouping.MarkColonistsDirtySafe();
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref enableOptimizations, "enableOptimizations", true);
        Scribe_Values.Look(ref enableParallelTicking, "enableParallelTicking", true);
        Scribe_Values.Look(ref enableStatCaching, "enableStatCaching", true);
        Scribe_Values.Look(ref enableWorkGiverOptimizations, "enableWorkGiverOptimizations", true);
        Scribe_Values.Look(ref enableHaulAndStorageIndex, "enableHaulAndStorageIndex", true);
        Scribe_Values.Look(ref enableNeedsAndSocialFastPath, "enableNeedsAndSocialFastPath", true);
        Scribe_Values.Look(ref enableRoomAndGlowFastPath, "enableRoomAndGlowFastPath", true);
        Scribe_Values.Look(ref enableCombatTargetCaching, "enableCombatTargetCaching", true);
        Scribe_Values.Look(ref enableFrameOptimizations, "enableFrameOptimizations", true);
        Scribe_Values.Look(ref enableColonistBarGrouping, "enableColonistBarGrouping", true);
        Scribe_Values.Look(ref colonistGroupMode, "colonistGroupMode", ColonistGroupMode.ByRole);
        Scribe_Values.Look(ref separateAlertGroup, "separateAlertGroup", true);
        Scribe_Values.Look(ref autoExpandAlertGroup, "autoExpandAlertGroup", true);
        Scribe_Values.Look(ref squadSize, "squadSize", 20);
        Scribe_Values.Look(ref showWorkTabAutoAssignButton, "showWorkTabAutoAssignButton", true);
        Scribe_Values.Look(ref enableUncappedSpeed4, "enableUncappedSpeed4", true);
        Scribe_Values.Look(ref showTpsOverlay, "showTpsOverlay", true);
        Scribe_Values.Look(ref compactTpsOverlay, "compactTpsOverlay", false);
        Scribe_Values.Look(ref tpsOverlayCustomPos, "tpsOverlayCustomPos", false);
        Scribe_Values.Look(ref tpsOverlayPosX, "tpsOverlayPosX", -1f);
        Scribe_Values.Look(ref tpsOverlayPosY, "tpsOverlayPosY", -1f);
        Scribe_Values.Look(ref maxWorkerThreads, "maxWorkerThreads", 0);
        Scribe_Values.Look(ref showChangelogLetter, "showChangelogLetter", true);
        Scribe_Values.Look(ref lastSeenChangelogVersion, "lastSeenChangelogVersion", "");
        Scribe_Collections.Look(ref lockedAutoAssignWorkDefs, "lockedAutoAssignWorkDefs", LookMode.Value);
        Scribe_Collections.Look(ref lockedAutoAssignPawnKeys, "lockedAutoAssignPawnKeys", LookMode.Value);
        if (lastSeenChangelogVersion == null) lastSeenChangelogVersion = "";
        lockedAutoAssignWorkDefs ??= new List<string>();
        lockedAutoAssignPawnKeys ??= new List<string>();
    }

    public void DoWindowContents(Rect inRect)
    {
        bool needsScrollbar = _lastViewHeight > inRect.height;
        Rect viewRect = new Rect(0f, 0f, needsScrollbar ? (inRect.width - 18f) : inRect.width, Mathf.Max(_lastViewHeight, inRect.height));
        Widgets.BeginScrollView(inRect, ref _scrollPos, viewRect);

        Listing_Standard listing = new Listing_Standard();
        listing.Begin(viewRect);
        bool prevMaster = enableOptimizations;
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Master", "Enable RimTurbo 1.7 Master Switch"),
            ref enableOptimizations,
            WorkAutoAssigner.Tr("RimTurbo_Settings_MasterDesc", "Master toggle for all RimTurbo simulation & multi-core optimizations."));
        if (prevMaster != enableOptimizations)
        {
            if (RimTurboMod.BenchMode == null)
            {
                RimTurboMod.OptimizationsActive = enableOptimizations;
            }
            Core.TurboSpinPool.ApplyRuntimeOptimizationState(enableOptimizations && enableParallelTicking && !Core.ModCompatibility.IncompatibleMultiThreaderActive && maxWorkerThreads != 1 && RimTurboMod.OptimizationsActive);
            if (!enableOptimizations)
            {
                ColonistBarGrouping.ResetAll();
            }
            ColonistBarGrouping.MarkColonistsDirtySafe();
        }
        listing.GapLine();
        // Quick Settings Presets Bar
        Rect presetRow = listing.GetRect(28f);
        float pBtnW = (presetRow.width - 12f) / 3f;
        if (Widgets.ButtonText(new Rect(presetRow.x, presetRow.y, pBtnW, 26f),
            WorkAutoAssigner.Tr("RimTurbo_Settings_PresetMaxTps", "Preset: Max TPS (100+)")))
        {
            ApplyPreset(RimTurboSettingsPreset.MaxTps);
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
        }
        if (Widgets.ButtonText(new Rect(presetRow.x + pBtnW + 6f, presetRow.y, pBtnW, 26f),
            WorkAutoAssigner.Tr("RimTurbo_Settings_PresetBalanced", "Preset: Balanced (Default)")))
        {
            ApplyPreset(RimTurboSettingsPreset.Balanced);
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
        }
        if (Widgets.ButtonText(new Rect(presetRow.x + (pBtnW + 6f) * 2f, presetRow.y, pBtnW, 26f),
            WorkAutoAssigner.Tr("RimTurbo_Settings_PresetCompat", "Preset: 300+ Mods Safe")))
        {
            ApplyPreset(RimTurboSettingsPreset.MaxCompat);
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
        }
        listing.Gap(4f);
        bool prevParallel = enableParallelTicking;
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Parallel", "Multi-Core Parallel Pre-Tick & Pawn Subsystem Batching"),
            ref enableParallelTicking,
            WorkAutoAssigner.Tr("RimTurbo_Settings_ParallelDesc", "Parallelizes thread-safe pawn & map computations across CPU cores (e.g. 14600KF P-cores) with deterministic commit."));
        if (prevParallel != enableParallelTicking)
        {
            Core.TurboSpinPool.ApplyRuntimeOptimizationState(enableOptimizations && enableParallelTicking && !Core.ModCompatibility.IncompatibleMultiThreaderActive && maxWorkerThreads != 1 && RimTurboMod.OptimizationsActive);
        }
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Stats", "Dirty-Tracked / Same-Tick Stat Value Cache"),
            ref enableStatCaching,
            WorkAutoAssigner.Tr("RimTurbo_Settings_StatsDesc", "Eliminates redundant StatWorker recomputations within ticks and across unchanged pawn/thing states."));
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Work", "WorkGiver, Bill & Sparse PathFinder Acceleration"),
            ref enableWorkGiverOptimizations,
            WorkAutoAssigner.Tr("RimTurbo_Settings_WorkDesc", "Accelerates JobGiver_Work, WorkGiver_DoBill, PathFinder A*, growing, cleaning, and reachability pre-filtering."));
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Haul", "Spatial Haulables & Stockpile Priority Index"),
            ref enableHaulAndStorageIndex,
            WorkAutoAssigner.Tr("RimTurbo_Settings_HaulDesc", "Replaces O(N*M) haulable and stockpile cell scans with indexed spatial & priority lookups."));
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Needs", "Needs, Mood, Thoughts & Social Fast-Paths"),
            ref enableNeedsAndSocialFastPath,
            WorkAutoAssigner.Tr("RimTurbo_Settings_NeedsDesc", "Optimizes ThoughtHandler, Precept thoughts, Pawn_InteractionsTracker, and CombinedDisabledWorkTags without changing behavior."));
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Room", "Room Stats & Glow / Environment Fast-Paths"),
            ref enableRoomAndGlowFastPath,
            WorkAutoAssigner.Tr("RimTurbo_Settings_RoomDesc", "Caches clean room stats and accelerates SteadyEnvironmentEffects and cell beauty/style queries."));
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Combat", "Combat, Friendly-Fire Cone & Target Search Acceleration"),
            ref enableCombatTargetCaching,
            WorkAutoAssigner.Tr("RimTurbo_Settings_CombatDesc", "Accelerates AttackTargetFinder, zero-alloc friendly-fire cone scoring, and line-of-sight target scanning during large raids."));
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Frame", "Frame-Time & Rendering Fast-Paths (Silhouettes, Sections, Overlays)"),
            ref enableFrameOptimizations,
            WorkAutoAssigner.Tr("RimTurbo_Settings_FrameDesc", "Eliminates zoomed-out silhouette allocation spikes, skips empty map mesh layers, and filters off-zoom GUI overlays with 100% visual parity."));
        listing.GapLine();

        bool prevBarGroup = enableColonistBarGrouping;
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_PortraitGroups", "Enable Smart Colonist Bar Portrait Grouping"),
            ref enableColonistBarGrouping,
            WorkAutoAssigner.Tr("RimTurbo_Settings_PortraitGroupsDesc", "Groups colonist portraits into compact clickable category tabs (Roles, Combat, Status, Squads) so 100+ portraits stay large and don't block half the screen."));
        if (prevBarGroup != enableColonistBarGrouping)
        {
            if (!enableColonistBarGrouping)
            {
                ColonistBarGrouping.ResetAll();
            }
            else if (colonistGroupMode == ColonistGroupMode.Vanilla)
            {
                colonistGroupMode = ColonistGroupMode.ByRole;
            }
            ColonistBarGrouping.MarkColonistsDirtySafe();
        }
        if (enableColonistBarGrouping)
        {
            ColonistBarGrouping.RefreshExternalPatchFlags();
            if (ColonistBarGrouping.HasExternalBarOverhaulPatch)
            {
                Color prevGuiCol = GUI.color;
                GUI.color = new Color(1f, 0.85f, 0.35f);
                listing.Label(WorkAutoAssigner.TrFmt(
                    "RimTurbo_Settings_PortraitGroupsConflict",
                    "Note: Colonist Bar Grouping is currently yielding to another colonist-bar overhaul mod ({0}).",
                    ColonistBarGrouping.ExternalBarOverhaulOwner ?? "External Mod"));
                GUI.color = prevGuiCol;
            }

            bool prevSepAlerts = separateAlertGroup;
            listing.CheckboxLabeled(
                WorkAutoAssigner.Tr("RimTurbo_Settings_SepAlerts", "Separate \"Alerts\" Priority Group on Colonist Bar"),
                ref separateAlertGroup,
                WorkAutoAssigner.Tr("RimTurbo_Settings_SepAlertsDesc", "Separates downed, bleeding, burning, or severe break-risk colonists into a dedicated Alerts priority group."));
            if (prevSepAlerts != separateAlertGroup)
            {
                ColonistBarGrouping.MarkColonistsDirtySafe();
            }

            bool prevAutoAlerts = autoExpandAlertGroup;
            listing.CheckboxLabeled(
                WorkAutoAssigner.Tr("RimTurbo_Settings_AutoAlerts", "Auto-Expand Critical \"Alerts\" Group on Colonist Bar"),
                ref autoExpandAlertGroup,
                WorkAutoAssigner.Tr("RimTurbo_Settings_AutoAlertsDesc", "Automatically reveals downed, bleeding, burning, or mental-break colonists even when all other portrait groups are collapsed."));
            if (prevAutoAlerts != autoExpandAlertGroup)
            {
                ColonistBarGrouping.MarkColonistsDirtySafe();
            }

            string modeName = ColonistBarGrouping.GetModeShortLabel(colonistGroupMode);
            string modeBtnText = WorkAutoAssigner.TrFmt("RimTurbo_Settings_GroupModeLabel", "Portrait Grouping Mode: {0}", modeName);
            if (listing.ButtonText(modeBtnText))
            {
                ColonistBarGrouping.OpenModeDropdownMenu();
            }

            int clampedSq = Mathf.Clamp(squadSize, 10, 50);
            listing.Label(WorkAutoAssigner.TrFmt("RimTurbo_Settings_SquadSize", "Fixed Squad Size (Squads mode): {0} colonists", clampedSq));
            int newSq = Mathf.RoundToInt(listing.Slider(clampedSq, 10f, 50f));
            if (newSq != squadSize)
            {
                squadSize = newSq;
                ColonistBarGrouping.MarkColonistsDirtySafe();
            }
        }

        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_WorkTabBtn", "Show \"Auto-Assign\" Button in Work Tab"),
            ref showWorkTabAutoAssignButton,
            WorkAutoAssigner.Tr("RimTurbo_Settings_WorkTabBtnDesc", "Adds a smart mathematical Auto-Assign button to the Work tab header to distribute [1]-[4] priorities across specialists."));
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Speed4", "Uncapped Speed 4 (Ultrafast Boost)"),
            ref enableUncappedSpeed4,
            WorkAutoAssigner.Tr("RimTurbo_Settings_Speed4Desc", "Removes the 900 TPS cap on Speed 4 so fast CPUs can push maximum TPS while maintaining smooth FPS."));
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_Overlay", "Show Live TPS & ms/tick Overlay in Bottom-Right"),
            ref showTpsOverlay,
            WorkAutoAssigner.Tr("RimTurbo_Settings_OverlayDesc", "Displays live TPS, ms/tick, FPS, and active pawn count above the time speed controls."));
        if (showTpsOverlay)
        {
            listing.CheckboxLabeled(
                WorkAutoAssigner.Tr("RimTurbo_Settings_OverlayCompact", "Compact TPS Overlay Mode"),
                ref compactTpsOverlay,
                WorkAutoAssigner.Tr("RimTurbo_Settings_OverlayCompactDesc", "Shows a compact \"TPS | FPS\" badge instead of the full status line. Left-click the overlay to open Lag Inspector, drag to move, right-click for quick menu."));
            if (tpsOverlayCustomPos)
            {
                if (listing.ButtonText(WorkAutoAssigner.Tr("RimTurbo_Settings_OverlayResetPos", "Reset TPS Overlay Position (Dock Bottom-Right)")))
                {
                    tpsOverlayCustomPos = false;
                    tpsOverlayPosX = -1f;
                    tpsOverlayPosY = -1f;
                    SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                }
            }
        }
        listing.CheckboxLabeled(
            WorkAutoAssigner.Tr("RimTurbo_Settings_ChangelogNotify", "Notify About Changes After Mod Updates"),
            ref showChangelogLetter,
            WorkAutoAssigner.Tr("RimTurbo_Settings_ChangelogNotifyDesc", "After a RimTurbo update, a single letter with a short list of changes appears in the letter stack on the right. No sound, the game is not paused."));

        // Tools Row: Lag Inspector + Changelog + Diagnostics
        Rect toolsRow = listing.GetRect(30f);
        float tBtnW = (toolsRow.width - 12f) / 3f;
        if (Widgets.ButtonText(new Rect(toolsRow.x, toolsRow.y, tBtnW, 28f),
            WorkAutoAssigner.Tr("RimTurbo_Settings_OpenLagInspector", "Open Lag Inspector")))
        {
            LagInspector.OpenWindow();
        }
        if (Widgets.ButtonText(new Rect(toolsRow.x + tBtnW + 6f, toolsRow.y, tBtnW, 28f),
            WorkAutoAssigner.Tr("RimTurbo_Settings_ChangelogOpen", "Open Changelog")))
        {
            Find.WindowStack.Add(new Dialog_RimTurboChangelog(null, false));
        }
        if (Widgets.ButtonText(new Rect(toolsRow.x + (tBtnW + 6f) * 2f, toolsRow.y, tBtnW, 28f),
            WorkAutoAssigner.Tr("RimTurbo_Settings_CopyDiag", "Copy Compatibility & Diagnostics Report")))
        {
            GUIUtility.systemCopyBuffer = LagInspector.BuildFullInspectorReport();
            try
            {
                if (RimWorld.MessageTypeDefOf.TaskCompletion != null)
                {
                    Messages.Message(
                        WorkAutoAssigner.Tr("RimTurbo_Settings_CopyDiagDone", "RimTurbo compatibility & diagnostics report copied to clipboard."),
                        RimWorld.MessageTypeDefOf.TaskCompletion,
                        historical: false);
                }
            }
            catch
            {
            }
        }
        listing.Gap();
        int maxTotalThreads = Core.TurboSpinPool.MaxSupportedWorkers + 1;
        string threadLabel = maxWorkerThreads <= 0
            ? WorkAutoAssigner.TrFmt(
                "RimTurbo_Settings_ThreadsAuto",
                "Simulation Threads: Auto ({0} P-core threads = Main + {1} workers)",
                Core.TurboSpinPool.AutoWorkerCount + 1,
                Core.TurboSpinPool.AutoWorkerCount)
            : (maxWorkerThreads == 1
                ? WorkAutoAssigner.Tr("RimTurbo_Settings_ThreadsOne", "Simulation Threads: 1 (Main Thread Only)")
                : WorkAutoAssigner.TrFmt(
                    "RimTurbo_Settings_ThreadsCustom",
                    "Simulation Threads: {0} (Main + {1} workers)",
                    maxWorkerThreads,
                    maxWorkerThreads - 1));
        listing.Label(threadLabel);
        int prevMaxThreads = maxWorkerThreads;
        maxWorkerThreads = Mathf.RoundToInt(listing.Slider(maxWorkerThreads, 0f, maxTotalThreads));
        if (prevMaxThreads != maxWorkerThreads)
        {
            Core.TurboSpinPool.ApplyRuntimeOptimizationState(enableOptimizations && enableParallelTicking && !Core.ModCompatibility.IncompatibleMultiThreaderActive && maxWorkerThreads != 1 && RimTurboMod.OptimizationsActive);
        }
        _lastViewHeight = listing.CurHeight + 12f;
        listing.End();
        Widgets.EndScrollView();
    }
}

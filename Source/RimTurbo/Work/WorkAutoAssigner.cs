using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimTurbo.Work;

public enum WorkAssignPreset
{
    Balanced = 0,
    StrictTps = 1,
    PassionGrowth = 2
}

public struct AutoAssignResult
{
    public int ColonistCount;
    public int SkippedLockedPawns;
    public int SkippedLockedWorkTypes;
    public int VisibleWorkTypeCount;
    public int CapableWorkTypeCount;
    public int WorkTypesWithPriorityOne;
    public int TotalActiveAssignments;
    public float AverageActiveWorksPerPawn;
}

public static class WorkAutoAssigner
{
    private const int MaxStoredPawnLocks = 256;
    internal static Vector2 LastRenderedButtonDeviceCenter;
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "table")]
    private static extern ref PawnTable GetPawnTable(MainTabWindow_PawnTable instance);

    public static string GetPawnLockKey(Pawn p)
    {
        if (p == null) return "";
        int worldId = Find.World?.info?.persistentRandomValue ?? 0;
        return worldId.ToString() + ":" + p.thingIDNumber.ToString();
    }

    public static bool IsPawnLocked(Pawn p)
    {
        List<string> list = RimTurboMod.Settings?.lockedAutoAssignPawnKeys;
        if (p == null || list == null || list.Count == 0) return false;
        string key = GetPawnLockKey(p);
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], key, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static void SetPawnLocked(Pawn p, bool locked, bool persist = true)
    {
        RimTurboSettings s = RimTurboMod.Settings;
        if (p == null || s == null) return;
        s.lockedAutoAssignPawnKeys ??= new List<string>();
        string key = GetPawnLockKey(p);
        bool exists = s.lockedAutoAssignPawnKeys.Contains(key);
        if (locked && !exists)
        {
            if (s.lockedAutoAssignPawnKeys.Count >= MaxStoredPawnLocks)
            {
                s.lockedAutoAssignPawnKeys.RemoveAt(0);
            }
            s.lockedAutoAssignPawnKeys.Add(key);
            if (persist) PersistLockSettingsSafe();
        }
        else if (!locked && exists)
        {
            s.lockedAutoAssignPawnKeys.Remove(key);
            if (persist) PersistLockSettingsSafe();
        }
    }

    public static bool IsWorkTypeLocked(WorkTypeDef w)
    {
        List<string> list = RimTurboMod.Settings?.lockedAutoAssignWorkDefs;
        if (w == null || string.IsNullOrEmpty(w.defName) || list == null || list.Count == 0) return false;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], w.defName, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static void SetWorkTypeLocked(WorkTypeDef w, bool locked, bool persist = true)
    {
        RimTurboSettings s = RimTurboMod.Settings;
        if (w == null || string.IsNullOrEmpty(w.defName) || s == null) return;
        s.lockedAutoAssignWorkDefs ??= new List<string>();
        bool exists = s.lockedAutoAssignWorkDefs.Contains(w.defName);
        if (locked && !exists)
        {
            s.lockedAutoAssignWorkDefs.Add(w.defName);
            if (persist) PersistLockSettingsSafe();
        }
        else if (!locked && exists)
        {
            s.lockedAutoAssignWorkDefs.Remove(w.defName);
            if (persist) PersistLockSettingsSafe();
        }
    }

    public static void ClearAllLocks(bool persist = true)
    {
        RimTurboSettings s = RimTurboMod.Settings;
        if (s == null) return;
        s.lockedAutoAssignWorkDefs?.Clear();
        s.lockedAutoAssignPawnKeys?.Clear();
        if (persist) PersistLockSettingsSafe();
    }

    public static int CountActiveLocksForCurrentMap(out int lockedPawnsOnMap, out int lockedWorks)
    {
        lockedPawnsOnMap = 0;
        lockedWorks = RimTurboMod.Settings?.lockedAutoAssignWorkDefs?.Count ?? 0;
        List<Pawn> mapCols = Find.CurrentMap?.mapPawns?.FreeColonists;
        if (mapCols != null)
        {
            for (int i = 0; i < mapCols.Count; i++)
            {
                if (IsPawnLocked(mapCols[i])) lockedPawnsOnMap++;
            }
        }
        return lockedPawnsOnMap + lockedWorks;
    }

    private static void PersistLockSettingsSafe()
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

    public static void Install(Harmony harmony)
    {
        var doWindow = AccessTools.Method(typeof(MainTabWindow_Work), nameof(MainTabWindow_Work.DoWindowContents));
        if (doWindow != null)
        {
            harmony.Patch(doWindow, postfix: new HarmonyMethod(typeof(WorkAutoAssigner), nameof(OnWorkTabDoWindowContentsPostfix)));
        }
    }

    public static string Tr(string key, string fallback) =>
        key.CanTranslate() ? key.Translate().Resolve() : fallback;

    public static string TrFmt(string key, string fallbackFormat, params NamedArgument[] args)
    {
        if (key.CanTranslate())
        {
            return key.Translate(args).Resolve();
        }
        object[] raw = new object[args.Length];
        for (int i = 0; i < args.Length; i++) raw[i] = args[i].arg;
        return string.Format(fallbackFormat, raw);
    }

    public static Rect GetAutoAssignButtonRect(Rect rect)
    {
        GameFont prevFont = Text.Font;
        try
        {
            Text.Font = GameFont.Small;
            // Dynamically avoid overlapping ManualPriorities checkbox (x=5..145+) while staying strictly left of "<= HigherPriority" (x=370), above PawnTable (y+40)
            float manualEndX = "ManualPriorities".CanTranslate()
                ? Mathf.Clamp(5f + Text.CalcSize("ManualPriorities".Translate()).x + 34f, 152f, 200f)
                : 155f;
            float maxAvailWidth = Mathf.Max(80f, rect.width - manualEndX - 8f);
            float btnWidth = Mathf.Min(Mathf.Min(195f, 358f - manualEndX), maxAvailWidth);
            return new Rect(rect.x + manualEndX, rect.y + 4f, btnWidth, 28f);
        }
        finally
        {
            Text.Font = prevFont;
        }
    }

    public static void OnWorkTabDoWindowContentsPostfix(MainTabWindow_Work __instance, Rect rect)
    {
        if (RimTurboMod.Settings != null && !RimTurboMod.Settings.showWorkTabAutoAssignButton)
        {
            return;
        }
        if (Event.current == null || Event.current.type == EventType.Layout)
        {
            return;
        }

        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;

        try
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;

            Rect btnRect = GetAutoAssignButtonRect(rect);
            if (Event.current.type == EventType.Repaint)
            {
                LastRenderedButtonDeviceCenter = UnityStubs.Gui.GuiBackend.Current != null
                    ? UnityStubs.Gui.GuiBackend.Current.GuiToDevicePoint(btnRect.center)
                    : btnRect.center;
            }

            string btnLabel = Tr("RimTurbo_AutoAssignBtn", "Auto-Assign");
            if (Mouse.IsOver(btnRect))
            {
                TooltipHandler.TipRegion(btnRect, () =>
                {
                    string baseTip = Tr(
                        "RimTurbo_AutoAssignTip",
                        "Automatically calculate and assign optimal 1-4 work priorities for all colonists.\n\nLeft-click: Balanced Optimization\nRight-click: Choose preset");
                    int totalLocks = CountActiveLocksForCurrentMap(out int lp, out int lw);
                    if (totalLocks > 0)
                    {
                        return baseTip + "\n\n" + TrFmt("RimTurbo_AutoAssignLocksTip", "Active locks: {0} colonists, {1} work types (protected from Auto-Assign).", lp, lw);
                    }
                    return baseTip;
                }, 14600771);
            }

            // Right-click opens preset menu
            if (Event.current.type == EventType.MouseDown && Event.current.button == 1 && Mouse.IsOver(btnRect))
            {
                Event.current.Use();
                OpenPresetMenu(__instance);
                return;
            }

            if (Widgets.ButtonText(btnRect, btnLabel))
            {
                ExecuteFromUI(__instance, WorkAssignPreset.Balanced);
            }
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
    }

    private static void OpenPresetMenu(MainTabWindow_Work window)
    {
        int totalLocks = CountActiveLocksForCurrentMap(out int lp, out int lw);
        string locksLabel = totalLocks > 0
            ? TrFmt("RimTurbo_AutoAssignMenuLocksCount", "Freeze Colonists & Work Types ({0} locked)...", totalLocks)
            : Tr("RimTurbo_AutoAssignMenuLocks", "Freeze Colonists & Work Types...");

        var options = new List<FloatMenuOption>(6)
        {
            new FloatMenuOption(
                Tr("RimTurbo_AutoAssignPreset_Balanced", "Balanced Optimization (Recommended)"),
                () => ExecuteFromUI(window, WorkAssignPreset.Balanced)),
            new FloatMenuOption(
                Tr("RimTurbo_AutoAssignPreset_StrictTps", "Strict Specialization (Max TPS for 50-100+ pawns)"),
                () => ExecuteFromUI(window, WorkAssignPreset.StrictTps)),
            new FloatMenuOption(
                Tr("RimTurbo_AutoAssignPreset_Passion", "Passion & Skill Growth"),
                () => ExecuteFromUI(window, WorkAssignPreset.PassionGrowth)),
            new FloatMenuOption(
                locksLabel,
                () => Find.WindowStack.Add(new Dialog_WorkAutoAssignLocks(window)))
        };

        // 1-click lock/unlock for currently selected colonists on the map
        List<Pawn> selPawns = Find.Selector?.SelectedPawns;
        if (selPawns != null && selPawns.Count > 0)
        {
            var selColonists = new List<Pawn>(selPawns.Count);
            bool allLocked = true;
            for (int i = 0; i < selPawns.Count; i++)
            {
                Pawn sp = selPawns[i];
                if (sp != null && (sp.IsColonist || sp.IsSlaveOfColony) && !sp.Dead)
                {
                    selColonists.Add(sp);
                    if (!IsPawnLocked(sp)) allLocked = false;
                }
            }
            if (selColonists.Count > 0)
            {
                bool targetLock = !allLocked;
                string quickLbl = targetLock
                    ? TrFmt("RimTurbo_AutoAssignLockSelected", "Freeze Selected Colonists ({0})", selColonists.Count)
                    : TrFmt("RimTurbo_AutoAssignUnlockSelected", "Unfreeze Selected Colonists ({0})", selColonists.Count);
                options.Add(new FloatMenuOption(quickLbl, () =>
                {
                    for (int i = 0; i < selColonists.Count; i++)
                    {
                        SetPawnLocked(selColonists[i], targetLock, persist: false);
                    }
                    PersistLockSettingsSafe();
                    SoundDefOf.Checkbox_TurnedOn.PlayOneShotOnCamera();
                }));
            }
        }

        Find.WindowStack.Add(new FloatMenu(options));
    }

    internal static void ExecuteFromUI(MainTabWindow_Work window, WorkAssignPreset preset)
    {
        PawnTable table = window != null ? GetPawnTable(window) : null;
        IEnumerable<Pawn> sourcePawns = table?.PawnsListForReading
            ?? (IEnumerable<Pawn>)Find.CurrentMap?.mapPawns?.FreeColonists;

        AutoAssignResult res = AssignOptimalPriorities(sourcePawns, preset, ensureManualPrioritiesEnabled: true);
        table?.SetDirty();

        if (res.ColonistCount <= 0)
        {
            SoundDefOf.ClickReject.PlayOneShotOnCamera();
            Messages.Message(
                Tr("RimTurbo_AutoAssignNoPawns", "RimTurbo: No capable colonists found to assign work priorities."),
                MessageTypeDefOf.RejectInput,
                historical: false);
            return;
        }

        SoundDefOf.Checkbox_TurnedOn.PlayOneShotOnCamera();
        string avgStr = res.AverageActiveWorksPerPawn.ToString("F1");
        Messages.Message(
            TrFmt("RimTurbo_AutoAssignDone",
                "RimTurbo: Assigned optimal priorities for {0} colonists ({1} work types covered with [1], avg {2} active works/pawn).",
                res.ColonistCount,
                res.WorkTypesWithPriorityOne,
                avgStr),
            MessageTypeDefOf.TaskCompletion,
            historical: false);
    }

    private enum WorkCategory : byte
    {
        UniversalEmergency = 0, // Firefighter, Patient
        PatientBedRest = 1,     // PatientBedRest
        BasicSwitch = 2,        // BasicWorker
        Hauling = 3,            // Hauling
        Cleaning = 4,           // Cleaning
        Specialist = 5          // All skilled / specialist work types
    }

    public static AutoAssignResult AssignOptimalPriorities(
        IEnumerable<Pawn> candidatePawns,
        WorkAssignPreset preset = WorkAssignPreset.Balanced,
        bool ensureManualPrioritiesEnabled = true,
        bool ignoreVisibilityFilter = false)
    {
        AutoAssignResult summary = default;
        if (candidatePawns == null) return summary;

        // 1. Enable numerical 1-4 priorities if currently in simple checkmark mode
        if (ensureManualPrioritiesEnabled && Current.Game?.playSettings != null && !Current.Game.playSettings.useWorkPriorities)
        {
            Current.Game.playSettings.useWorkPriorities = true;
            foreach (Pawn item in PawnsFinder.AllMapsWorldAndTemporary_Alive)
            {
                if (item.Faction == Faction.OfPlayer && item.workSettings != null)
                {
                    item.workSettings.Notify_UseWorkPrioritiesChanged();
                }
            }
        }

        // 2. Collect valid non-baby worker pawns and ensure workSettings are initialized
        var pawns = new List<Pawn>(128);
        foreach (Pawn p in candidatePawns)
        {
            if (p == null || p.Dead || p.Destroyed || p.DevelopmentalStage.Baby() || p.workSettings == null)
            {
                continue;
            }
            if (!p.workSettings.EverWork)
            {
                if ((!p.IsColonist && !p.IsSlaveOfColony) || p.IsPrisoner || p.IsColonySubhumanPlayerControlled)
                {
                    continue;
                }
                p.workSettings.EnableAndInitializeIfNotAlreadyInitialized();
                if (!p.workSettings.EverWork)
                {
                    continue;
                }
            }
            if (IsPawnLocked(p))
            {
                summary.SkippedLockedPawns++;
                continue;
            }
            pawns.Add(p);
        }

        int nPawns = pawns.Count;
        summary.ColonistCount = nPawns;
        if (nPawns == 0) return summary;

        // 3. Collect all visible WorkTypeDefs (ordered by naturalPriority descending, matching Work Tab left-to-right!)
        List<WorkTypeDef> allDefs = DefDatabase<WorkTypeDef>.AllDefsListForReading;
        var workTypes = new List<WorkTypeDef>(allDefs.Count);
        for (int i = 0; i < allDefs.Count; i++)
        {
            WorkTypeDef w = allDefs[i];
            if (w == null || !w.visible) continue;
            if (!ignoreVisibilityFilter && !w.VisibleNow()) continue;
            workTypes.Add(w);
        }
        workTypes.Sort((a, b) => b.naturalPriority.CompareTo(a.naturalPriority));

        int nWorks = workTypes.Count;
        summary.VisibleWorkTypeCount = nWorks;
        if (nWorks == 0) return summary;

        var categories = new WorkCategory[nWorks];
        var specIndices = new List<int>(nWorks);
        int doctorWorkIdx = -1;
        int huntingWorkIdx = -1;
        int haulingWorkIdx = -1;
        int cleaningWorkIdx = -1;
        int basicWorkIdx = -1;
        int plantCutWorkIdx = -1;
        int smithingWorkIdx = -1;
        int craftingWorkIdx = -1;
        int childcareWorkIdx = -1;

        for (int j = 0; j < nWorks; j++)
        {
            WorkTypeDef w = workTypes[j];
            WorkCategory cat = ClassifyWorkType(w);
            categories[j] = cat;
            if (w == WorkTypeDefOf.Doctor || w.defName == "Doctor") doctorWorkIdx = j;
            if (w == WorkTypeDefOf.Hunting || w.defName == "Hunting") huntingWorkIdx = j;
            if (w == WorkTypeDefOf.PlantCutting || w.defName == "PlantCutting") plantCutWorkIdx = j;
            if (w == WorkTypeDefOf.Smithing || w.defName == "Smithing") smithingWorkIdx = j;
            if (w == WorkTypeDefOf.Crafting || w.defName == "Crafting") craftingWorkIdx = j;
            if (w.defName == "Childcare") childcareWorkIdx = j;
            if (w == WorkTypeDefOf.Hauling || w.defName == "Hauling" || (cat == WorkCategory.Hauling && haulingWorkIdx < 0)) haulingWorkIdx = j;
            if (w.defName == "Cleaning" || (cat == WorkCategory.Cleaning && cleaningWorkIdx < 0)) cleaningWorkIdx = j;
            if (w.defName == "BasicWorker" || (cat == WorkCategory.BasicSwitch && basicWorkIdx < 0)) basicWorkIdx = j;
            if (cat == WorkCategory.Specialist) specIndices.Add(j);
        }

        // Collect Ideology Gauranlen-connected pawns so their exclusive tree-pruning PlantCutting obligation is never zeroed out
        HashSet<Pawn> gauranlenConnectedPawns = null;
        if (ModsConfig.IdeologyActive && plantCutWorkIdx >= 0 && Current.Game != null && Find.Maps != null)
        {
            List<Map> maps = Find.Maps;
            for (int m = 0; m < maps.Count; m++)
            {
                List<Thing> dryadSpawners = maps[m]?.listerThings?.ThingsInGroup(ThingRequestGroup.DryadSpawner);
                if (dryadSpawners == null) continue;
                for (int d = 0; d < dryadSpawners.Count; d++)
                {
                    CompTreeConnection tc = dryadSpawners[d].TryGetComp<CompTreeConnection>();
                    if (tc != null && tc.Connected && tc.DesiredConnectionStrength > 0f && tc.ConnectedPawn != null)
                    {
                        (gauranlenConnectedPawns ??= new HashSet<Pawn>(4)).Add(tc.ConnectedPawn);
                    }
                }
            }
        }

        // 4. Precompute pawn physical/stat vectors, exact hunting weapon readiness, & capability/obligation matrices
        bool[,] capable = new bool[nPawns, nWorks];
        bool[,] exclusiveObligation = new bool[nPawns, nWorks];
        float[,] rawSkill = new float[nPawns, nWorks];
        Passion[,] maxPassion = new Passion[nPawns, nWorks];
        float[,] fitness = new float[nPawns, nWorks];
        float[,] utility = new float[nPawns, nWorks];
        int[,] assigned = new int[nPawns, nWorks];

        float[] manipVec = new float[nPawns];
        float[] sightVec = new float[nPawns];
        float[] moveVec = new float[nPawns];
        float[] talkVec = new float[nPawns];
        float[] workSpeedVec = new float[nPawns];
        bool[] hasRangedWeapon = new bool[nPawns];
        bool[] isBrawlerOrShielded = new bool[nPawns];
        bool anyArmedCapableHunter = false;

        for (int i = 0; i < nPawns; i++)
        {
            Pawn p = pawns[i];
            PawnCapacitiesHandler caps = p.health?.capacities;
            manipVec[i] = caps != null ? Mathf.Clamp(caps.GetLevel(PawnCapacityDefOf.Manipulation), 0.15f, 1.6f) : 1f;
            sightVec[i] = caps != null ? Mathf.Clamp(caps.GetLevel(PawnCapacityDefOf.Sight), 0.15f, 1.5f) : 1f;
            moveVec[i] = caps != null ? Mathf.Clamp(caps.GetLevel(PawnCapacityDefOf.Moving), 0.15f, 1.6f) : 1f;
            talkVec[i] = caps != null ? Mathf.Clamp(caps.GetLevel(PawnCapacityDefOf.Talking), 0.15f, 1.5f) : 1f;
            workSpeedVec[i] = Mathf.Clamp(p.GetStatValue(StatDefOf.WorkSpeedGlobal), 0.35f, 1.85f);

            // Match exact vanilla WorkGiver_HunterHunt.ShouldSkip + Alert_HunterHasShieldAndRangedWeapon / Brawler checks!
            // (Excludes Frag Grenades, Molotovs, EMP/Smoke Launchers, Incendiary Launchers, and any IsShieldThatBlocksRanged apparel)
            bool validHuntWeapon = p.equipment != null && WorkGiver_HunterHunt.HasHuntingWeapon(p);
            bool brawler = p.story?.traits != null && p.story.traits.HasTrait(TraitDefOf.Brawler);
            bool shieldBlocksRanged = p.equipment != null && p.apparel != null && WorkGiver_HunterHunt.HasShieldAndRangedWeapon(p);
            if (!shieldBlocksRanged && p.apparel != null)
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
            hasRangedWeapon[i] = validHuntWeapon && !brawler && !shieldBlocksRanged;
            isBrawlerOrShielded[i] = brawler || shieldBlocksRanged;

            // Detect pawn-bound exclusive DLC work obligations that no other colonist can perform on their behalf
            if (gauranlenConnectedPawns != null && plantCutWorkIdx >= 0 && gauranlenConnectedPawns.Contains(p))
            {
                exclusiveObligation[i, plantCutWorkIdx] = true;
            }
            if (ModsConfig.BiotechActive)
            {
                if (MechanitorUtility.IsMechanitor(p))
                {
                    if (smithingWorkIdx >= 0) exclusiveObligation[i, smithingWorkIdx] = true; // WorkGiver_RepairMech & MechGestator
                    if (craftingWorkIdx >= 0) exclusiveObligation[i, craftingWorkIdx] = true; // SubcoreEncoder mechanitorOnlyRecipe
                }
                if (childcareWorkIdx >= 0 && HediffDefOf.Lactating != null && p.health?.hediffSet?.HasHediff(HediffDefOf.Lactating) == true)
                {
                    exclusiveObligation[i, childcareWorkIdx] = true;
                }
            }
        }

        int[] capableCountPerWork = new int[nWorks];
        for (int j = 0; j < nWorks; j++)
        {
            WorkTypeDef w = workTypes[j];
            int capCnt = 0;
            for (int i = 0; i < nPawns; i++)
            {
                Pawn p = pawns[i];
                if (IsPawnCapableOfWorkType(p, w))
                {
                    capable[i, j] = true;
                    capCnt++;
                    if (j == huntingWorkIdx && hasRangedWeapon[i])
                    {
                        anyArmedCapableHunter = true;
                    }
                }
            }
            capableCountPerWork[j] = capCnt;
            if (capCnt > 0) summary.CapableWorkTypeCount++;
        }
        if (huntingWorkIdx >= 0 && capableCountPerWork[huntingWorkIdx] > 0 && !anyArmedCapableHunter)
        {
            summary.CapableWorkTypeCount--; // Hunting intentionally left without [1] when nobody can hunt
        }

        // 5. Build continuous multi-factor Fitness Matrix F[i, j] for specialist work types
        float minorPassionBonus = preset == WorkAssignPreset.PassionGrowth ? 3.8f : 2.2f;
        float majorPassionBonus = preset == WorkAssignPreset.PassionGrowth ? 7.5f : 4.5f;

        for (int i = 0; i < nPawns; i++)
        {
            Pawn p = pawns[i];
            float sumFit = 0f;
            int fitCount = 0;

            for (int s = 0; s < specIndices.Count; s++)
            {
                int j = specIndices[s];
                if (!capable[i, j])
                {
                    fitness[i, j] = -1e6f;
                    continue;
                }

                WorkTypeDef w = workTypes[j];
                float skill = EvaluateEffectiveSkill(p, w, j == huntingWorkIdx);
                Passion passion = (p.skills != null && w.relevantSkills != null && w.relevantSkills.Count > 0)
                    ? p.skills.MaxPassionOfRelevantSkillsFor(w)
                    : Passion.None;

                rawSkill[i, j] = skill;
                maxPassion[i, j] = passion;

                float pBonus = passion == Passion.Major ? majorPassionBonus : (passion == Passion.Minor ? minorPassionBonus : 0f);
                float capMult = ComputeCapacityMultiplier(w, manipVec[i], sightVec[i], moveVec[i], talkVec[i]);
                float spdMult = (j == huntingWorkIdx || w.defName == "Warden" || w.defName == "Handling" || w.defName == "Childcare")
                    ? Mathf.Lerp(1f, workSpeedVec[i], 0.35f)
                    : workSpeedVec[i];

                // +2.0 base offset so 0-skill passionate/fast pawns remain strictly positive and distinguishable
                float f = (skill + pBonus + 2.0f) * capMult * spdMult;

                if (j == huntingWorkIdx)
                {
                    if (isBrawlerOrShielded[i])
                    {
                        f -= 25f;
                    }
                    else if (hasRangedWeapon[i])
                    {
                        f += 6.5f;
                    }
                    else if (anyArmedCapableHunter)
                    {
                        f -= 14f;
                    }
                }

                fitness[i, j] = f;
                sumFit += f;
                fitCount++;
            }

            // Ricardian comparative advantage: blend absolute skill output (72%) with personal relative strength (28%)
            float meanFit = fitCount > 0 ? (sumFit / fitCount) : 0f;
            for (int s = 0; s < specIndices.Count; s++)
            {
                int j = specIndices[s];
                if (!capable[i, j])
                {
                    utility[i, j] = -1e6f;
                }
                else
                {
                    float u = 0.72f * fitness[i, j] + 0.28f * (fitness[i, j] - meanFit);
                    if (exclusiveObligation[i, j])
                    {
                        u += 8.0f;
                    }
                    utility[i, j] = u;
                }
            }
        }

        // 6. Phase 1: Scarcity-ordered mandatory [1] coverage + proportional quota fill with convex load penalty
        int[] pawnPrio1Load = new int[nPawns];
        int[] workPrio1Count = new int[nWorks];
        float[] colMaxSkill = new float[nWorks];

        for (int s = 0; s < specIndices.Count; s++)
        {
            int j = specIndices[s];
            float maxS = 0f;
            for (int i = 0; i < nPawns; i++)
            {
                if (capable[i, j] && rawSkill[i, j] > maxS) maxS = rawSkill[i, j];
            }
            colMaxSkill[j] = maxS;
        }

        var scarcityOrder = new List<int>(specIndices);
        scarcityOrder.Sort((a, b) =>
        {
            int cmp = capableCountPerWork[a].CompareTo(capableCountPerWork[b]);
            return cmp != 0 ? cmp : workTypes[b].naturalPriority.CompareTo(workTypes[a].naturalPriority);
        });

        float loadLambda = nPawns <= 4 ? 1.4f : (preset == WorkAssignPreset.StrictTps ? 4.2f : 3.2f);

        // Mandatory pass: every specialist WorkType with >= 1 capable pawn gets its top specialist at Priority 1!
        for (int idx = 0; idx < scarcityOrder.Count; idx++)
        {
            int j = scarcityOrder[idx];
            if (capableCountPerWork[j] == 0) continue;
            if (j == huntingWorkIdx && !anyArmedCapableHunter) continue;

            int bestPawn = -1;
            float bestScore = float.NegativeInfinity;
            for (int i = 0; i < nPawns; i++)
            {
                if (!capable[i, j]) continue;
                if (j == huntingWorkIdx && anyArmedCapableHunter && !hasRangedWeapon[i]) continue;

                float pen = loadLambda * pawnPrio1Load[i] * pawnPrio1Load[i];
                float score = utility[i, j] - pen;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestPawn = i;
                }
            }

            // Fallback if hunting weapon filter skipped everyone (shouldn't happen when anyArmedCapableHunter is accurate)
            if (bestPawn < 0)
            {
                for (int i = 0; i < nPawns; i++)
                {
                    if (!capable[i, j]) continue;
                    float score = utility[i, j] - loadLambda * pawnPrio1Load[i] * pawnPrio1Load[i];
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestPawn = i;
                    }
                }
            }

            if (bestPawn >= 0)
            {
                assigned[bestPawn, j] = 1;
                pawnPrio1Load[bestPawn]++;
                workPrio1Count[j]++;
            }
        }

        // Compute target [1] quotas Q_j per specialist work type
        int[] targetQuotas = new int[nWorks];
        for (int s = 0; s < specIndices.Count; s++)
        {
            int j = specIndices[s];
            if (capableCountPerWork[j] == 0) continue;
            float share = GetWorkforceShare(workTypes[j]);
            if (preset == WorkAssignPreset.StrictTps) share *= 0.85f;
            int maxCap = Math.Max(1, Mathf.CeilToInt(nPawns * 0.22f));
            int q = Math.Clamp(Mathf.RoundToInt(nPawns * share), 1, Math.Min(capableCountPerWork[j], maxCap));
            targetQuotas[j] = q;
        }

        int maxSpecOnesPerPawn = nPawns <= 2 ? nWorks
            : (nPawns <= 5 ? 5
            : (nPawns <= 12 ? 3
            : (preset == WorkAssignPreset.StrictTps && nPawns >= 30 ? 1 : 2)));

        // Iterative global marginal-gain quota fill
        while (true)
        {
            int bestI = -1, bestJ = -1;
            float bestGain = float.NegativeInfinity;

            for (int s = 0; s < specIndices.Count; s++)
            {
                int j = specIndices[s];
                if (workPrio1Count[j] >= targetQuotas[j]) continue;
                WorkTypeDef w = workTypes[j];
                bool botchSensitive = IsBotchSensitiveWork(w);

                for (int i = 0; i < nPawns; i++)
                {
                    if (!capable[i, j] || assigned[i, j] != 0) continue;
                    if (pawnPrio1Load[i] >= maxSpecOnesPerPawn) continue;
                    if (j == huntingWorkIdx && (!hasRangedWeapon[i] || isBrawlerOrShielded[i])) continue;

                    if (botchSensitive && nPawns >= 8 && maxPassion[i, j] == Passion.None)
                    {
                        float minAcceptable = Math.Min(6f, colMaxSkill[j] * 0.55f);
                        if (rawSkill[i, j] < minAcceptable) continue;
                    }

                    float gain = utility[i, j] - loadLambda * pawnPrio1Load[i] * pawnPrio1Load[i];
                    if (gain > bestGain)
                    {
                        bestGain = gain;
                        bestI = i;
                        bestJ = j;
                    }
                }
            }

            if (bestI < 0 || bestJ < 0) break;
            assigned[bestI, bestJ] = 1;
            pawnPrio1Load[bestI]++;
            workPrio1Count[bestJ]++;
        }

        // 7. Phase 2: 2-Opt Pairwise Assignment Swap Refinement (maximizes pure colony skill output at identical per-pawn load!)
        for (int pass = 0; pass < 6; pass++)
        {
            bool improved = false;
            for (int s1 = 0; s1 < specIndices.Count; s1++)
            {
                int j1 = specIndices[s1];
                for (int s2 = s1 + 1; s2 < specIndices.Count; s2++)
                {
                    int j2 = specIndices[s2];
                    bool j1Botch = IsBotchSensitiveWork(workTypes[j1]);
                    bool j2Botch = IsBotchSensitiveWork(workTypes[j2]);
                    for (int i1 = 0; i1 < nPawns; i1++)
                    {
                        if (assigned[i1, j1] != 1 || assigned[i1, j2] == 1 || !capable[i1, j2] || exclusiveObligation[i1, j1]) continue;
                        if (j2 == huntingWorkIdx && (!hasRangedWeapon[i1] || isBrawlerOrShielded[i1])) continue;
                        if (j2Botch && nPawns >= 8 && maxPassion[i1, j2] == Passion.None && rawSkill[i1, j2] < Math.Min(6f, colMaxSkill[j2] * 0.55f)) continue;

                        for (int i2 = 0; i2 < nPawns; i2++)
                        {
                            if (i1 == i2 || assigned[i2, j2] != 1 || assigned[i2, j1] == 1 || !capable[i2, j1] || exclusiveObligation[i2, j2]) continue;
                            if (j1 == huntingWorkIdx && (!hasRangedWeapon[i2] || isBrawlerOrShielded[i2])) continue;
                            if (j1Botch && nPawns >= 8 && maxPassion[i2, j1] == Passion.None && rawSkill[i2, j1] < Math.Min(6f, colMaxSkill[j1] * 0.55f)) continue;

                            float curSum = fitness[i1, j1] + fitness[i2, j2];
                            float swapSum = fitness[i1, j2] + fitness[i2, j1];
                            if (swapSum > curSum + 0.15f)
                            {
                                assigned[i1, j1] = 0;
                                assigned[i2, j2] = 0;
                                assigned[i1, j2] = 1;
                                assigned[i2, j1] = 1;
                                improved = true;
                                break;
                            }
                        }
                    }
                }
            }
            if (!improved) break;
        }

        // 8. Phase 3: Secondary Backups [2] & Passion Learners [3]
        int[] pawnTotalSpecLoad = new int[nPawns];
        for (int i = 0; i < nPawns; i++) pawnTotalSpecLoad[i] = pawnPrio1Load[i];

        int maxBackupsPerPawn = nPawns <= 4 ? 8 : (preset == WorkAssignPreset.StrictTps ? 2 : 3);
        for (int s = 0; s < specIndices.Count; s++)
        {
            int j = specIndices[s];
            if (capableCountPerWork[j] <= workPrio1Count[j]) continue;

            WorkTypeDef w = workTypes[j];
            bool botchSensitive = IsBotchSensitiveWork(w);
            int backupTarget = Math.Clamp(Mathf.CeilToInt(targetQuotas[j] * 0.65f), 1, 6);

            for (int b = 0; b < backupTarget; b++)
            {
                int bestI = -1;
                float bestScore = float.NegativeInfinity;
                for (int i = 0; i < nPawns; i++)
                {
                    if (!capable[i, j] || assigned[i, j] != 0) continue;
                    if (pawnTotalSpecLoad[i] - pawnPrio1Load[i] >= maxBackupsPerPawn) continue;
                    if (j == huntingWorkIdx && (!hasRangedWeapon[i] || isBrawlerOrShielded[i])) continue;
                    if (botchSensitive && nPawns >= 10 && maxPassion[i, j] == Passion.None && rawSkill[i, j] < Math.Min(5f, colMaxSkill[j] * 0.45f))
                    {
                        continue;
                    }

                    float score = utility[i, j] - 1.8f * pawnTotalSpecLoad[i];
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestI = i;
                    }
                }
                if (bestI < 0) break;
                assigned[bestI, j] = 2;
                pawnTotalSpecLoad[bestI]++;
            }
        }

        // Passion [3] assignments for skill growth (without polluting WorkGiver scan lists with 0-passion low-skill works)
        int maxSpecTotalPerPawn = nPawns <= 4 ? nWorks : (preset == WorkAssignPreset.StrictTps ? 3 : (preset == WorkAssignPreset.PassionGrowth ? 6 : 4));
        for (int i = 0; i < nPawns; i++)
        {
            for (int s = 0; s < specIndices.Count; s++)
            {
                int j = specIndices[s];
                if (!capable[i, j] || assigned[i, j] != 0) continue;
                if (pawnTotalSpecLoad[i] >= maxSpecTotalPerPawn) continue;
                if (j == huntingWorkIdx && (!hasRangedWeapon[i] || isBrawlerOrShielded[i])) continue;

                Passion pas = maxPassion[i, j];
                if (pas == Passion.None) continue;

                WorkTypeDef w = workTypes[j];
                if (preset == WorkAssignPreset.StrictTps)
                {
                    if (pas == Passion.Major && rawSkill[i, j] >= 4f)
                    {
                        assigned[i, j] = 3;
                        pawnTotalSpecLoad[i]++;
                    }
                }
                else if (preset == WorkAssignPreset.PassionGrowth)
                {
                    assigned[i, j] = (pas == Passion.Major && pawnTotalSpecLoad[i] <= 2) ? 2 : 3;
                    pawnTotalSpecLoad[i]++;
                }
                else // Balanced
                {
                    if (pas == Passion.Major || (pas == Passion.Minor && (!IsBotchSensitiveWork(w) || rawSkill[i, j] >= 4f)))
                    {
                        assigned[i, j] = 3;
                        pawnTotalSpecLoad[i]++;
                    }
                }
            }
        }

        // Guarantee pawn-exclusive DLC obligations (Gauranlen pruning, Mechanitor repair/gestation, Lactating breastfeeding) remain active at [1..2]
        for (int i = 0; i < nPawns; i++)
        {
            for (int s = 0; s < specIndices.Count; s++)
            {
                int j = specIndices[s];
                if (!capable[i, j] || !exclusiveObligation[i, j]) continue;
                int cur = assigned[i, j];
                if (cur == 0 || cur > 2)
                {
                    if (cur == 0) pawnTotalSpecLoad[i]++;
                    if (pawnPrio1Load[i] == 0)
                    {
                        assigned[i, j] = 1;
                        pawnPrio1Load[i]++;
                        workPrio1Count[j]++;
                    }
                    else
                    {
                        assigned[i, j] = 2;
                    }
                }
            }
        }

        // 9. Phase 4: Universal Emergencies, PatientBedRest, BasicWorker, and Dedicated + Fallback Logistics (Hauling & Cleaning)
        int dedicatedHaulers = 0;
        int dedicatedCleaners = 0;

        for (int i = 0; i < nPawns; i++)
        {
            bool isPrimaryDoctor = doctorWorkIdx >= 0 && assigned[i, doctorWorkIdx] == 1 && workPrio1Count[doctorWorkIdx] > 0;

            for (int j = 0; j < nWorks; j++)
            {
                if (!capable[i, j]) continue;
                WorkCategory cat = categories[j];
                if (cat == WorkCategory.UniversalEmergency)
                {
                    assigned[i, j] = 1;
                }
                else if (cat == WorkCategory.PatientBedRest)
                {
                    // Primary doctors tend bleeding patients [1] before resting for minor bruises [2] (unless lone colonist)
                    assigned[i, j] = (isPrimaryDoctor && nPawns > 1) ? 2 : 1;
                }
            }

            // Colonists with 0 specialist [1]s become Dedicated Logistics Specialists ([1] in Hauling/Cleaning/BasicWorker)!
            if (pawnPrio1Load[i] == 0)
            {
                if (basicWorkIdx >= 0 && capable[i, basicWorkIdx])
                {
                    assigned[i, basicWorkIdx] = 1;
                }
                bool canHaul = haulingWorkIdx >= 0 && capable[i, haulingWorkIdx];
                bool canClean = cleaningWorkIdx >= 0 && capable[i, cleaningWorkIdx];
                if (canHaul && canClean)
                {
                    // Balance ~60% primary Haulers (faster movers) and ~40% primary Cleaners
                    if (dedicatedHaulers * 2 <= dedicatedCleaners * 3)
                    {
                        assigned[i, haulingWorkIdx] = 1;
                        assigned[i, cleaningWorkIdx] = 2;
                        dedicatedHaulers++;
                    }
                    else
                    {
                        assigned[i, cleaningWorkIdx] = 1;
                        assigned[i, haulingWorkIdx] = 2;
                        dedicatedCleaners++;
                    }
                }
                else if (canHaul)
                {
                    assigned[i, haulingWorkIdx] = 1;
                    dedicatedHaulers++;
                }
                else if (canClean)
                {
                    assigned[i, cleaningWorkIdx] = 1;
                    dedicatedCleaners++;
                }
            }
        }

        // Guarantee every capable logistics/basic column ALSO has at least target [1]s (even in small colonies where everyone had a specialist [1]!)
        int minHaulOnes = haulingWorkIdx >= 0 && capableCountPerWork[haulingWorkIdx] > 0 ? Math.Max(1, Mathf.RoundToInt(nPawns * 0.10f)) : 0;
        int minCleanOnes = cleaningWorkIdx >= 0 && capableCountPerWork[cleaningWorkIdx] > 0 ? Math.Max(1, Mathf.RoundToInt(nPawns * 0.06f)) : 0;
        int minBasicOnes = basicWorkIdx >= 0 && capableCountPerWork[basicWorkIdx] > 0 ? Math.Max(1, Mathf.RoundToInt(nPawns * 0.08f)) : 0;

        EnsureLogisticsPriorityOnes(assigned, capable, pawnPrio1Load, moveVec, workTypes, nPawns, haulingWorkIdx, ref dedicatedHaulers, minHaulOnes);
        EnsureLogisticsPriorityOnes(assigned, capable, pawnPrio1Load, moveVec, workTypes, nPawns, cleaningWorkIdx, ref dedicatedCleaners, minCleanOnes);
        int basicOnes = CountPriorityOnes(assigned, nPawns, basicWorkIdx);
        EnsureLogisticsPriorityOnes(assigned, capable, pawnPrio1Load, moveVec, workTypes, nPawns, basicWorkIdx, ref basicOnes, minBasicOnes);

        // Fill remaining BasicWorker / Hauling / Cleaning fallback priorities
        for (int i = 0; i < nPawns; i++)
        {
            for (int j = 0; j < nWorks; j++)
            {
                if (!capable[i, j] || assigned[i, j] != 0) continue;
                WorkCategory cat = categories[j];
                if (cat == WorkCategory.BasicSwitch)
                {
                    assigned[i, j] = (preset == WorkAssignPreset.StrictTps && nPawns >= 30 && pawnPrio1Load[i] >= 2) ? 0 : 2;
                }
                else if (cat == WorkCategory.Hauling)
                {
                    if (preset == WorkAssignPreset.StrictTps && nPawns >= 30 && dedicatedHaulers >= 8 && pawnTotalSpecLoad[i] >= 2)
                    {
                        assigned[i, j] = 0;
                    }
                    else
                    {
                        assigned[i, j] = 3;
                    }
                }
                else if (cat == WorkCategory.Cleaning)
                {
                    if (preset == WorkAssignPreset.StrictTps && nPawns >= 25 && dedicatedCleaners >= 5 && pawnPrio1Load[i] >= 1)
                    {
                        assigned[i, j] = 0;
                    }
                    else
                    {
                        assigned[i, j] = 4;
                    }
                }
            }

            // Safety net: ensure no capable pawn is left completely idle without any non-emergency work
            bool hasAnyNonEmerg = false;
            for (int j = 0; j < nWorks; j++)
            {
                if (assigned[i, j] > 0 && categories[j] != WorkCategory.UniversalEmergency && categories[j] != WorkCategory.PatientBedRest)
                {
                    hasAnyNonEmerg = true;
                    break;
                }
            }
            if (!hasAnyNonEmerg)
            {
                int bestFallbackJ = -1;
                float bestF = float.NegativeInfinity;
                for (int j = 0; j < nWorks; j++)
                {
                    if (!capable[i, j] || categories[j] == WorkCategory.UniversalEmergency || categories[j] == WorkCategory.PatientBedRest) continue;
                    float f = categories[j] == WorkCategory.Specialist ? fitness[i, j] : 5f;
                    if (f > bestF)
                    {
                        bestF = f;
                        bestFallbackJ = j;
                    }
                }
                if (bestFallbackJ >= 0) assigned[i, bestFallbackJ] = 1;
            }
        }

        // 10. Commit all priorities cleanly to Pawn_WorkSettings (respecting locked work types & clearing stale hidden/disabled works)
        int totalActive = 0;
        bool[] workLocked = new bool[nWorks];
        for (int j = 0; j < nWorks; j++)
        {
            if (IsWorkTypeLocked(workTypes[j]))
            {
                workLocked[j] = true;
                summary.SkippedLockedWorkTypes++;
            }
        }

        for (int i = 0; i < nPawns; i++)
        {
            Pawn p = pawns[i];
            for (int j = 0; j < nWorks; j++)
            {
                WorkTypeDef w = workTypes[j];
                if (workLocked[j])
                {
                    if (p.workSettings.GetPriority(w) > 0) totalActive++;
                    continue;
                }
                int prio = capable[i, j] ? assigned[i, j] : 0;
                if (prio > 0) totalActive++;
                if (p.workSettings.GetPriority(w) != prio)
                {
                    p.workSettings.SetPriority(w, prio);
                }
            }
            for (int k = 0; k < allDefs.Count; k++)
            {
                WorkTypeDef w = allDefs[k];
                if (w == null || IsWorkTypeLocked(w)) continue;
                if (((w.visible && !ignoreVisibilityFilter && !w.VisibleNow()) || p.WorkTypeIsDisabled(w)) &&
                    p.workSettings.GetPriority(w) != 0)
                {
                    p.workSettings.SetPriority(w, 0);
                }
            }
        }

        int coveredWithOne = 0;
        for (int j = 0; j < nWorks; j++)
        {
            if (CountPriorityOnes(assigned, nPawns, j) > 0) coveredWithOne++;
        }

        summary.WorkTypesWithPriorityOne = coveredWithOne;
        summary.TotalActiveAssignments = totalActive;
        summary.AverageActiveWorksPerPawn = (float)totalActive / nPawns;
        return summary;
    }

    private static int CountPriorityOnes(int[,] assigned, int nPawns, int workIdx)
    {
        if (workIdx < 0) return 0;
        int cnt = 0;
        for (int i = 0; i < nPawns; i++)
        {
            if (assigned[i, workIdx] == 1) cnt++;
        }
        return cnt;
    }

    private static void EnsureLogisticsPriorityOnes(
        int[,] assigned,
        bool[,] capable,
        int[] pawnPrio1Load,
        float[] moveVec,
        List<WorkTypeDef> workTypes,
        int nPawns,
        int workIdx,
        ref int currentOnes,
        int targetMinOnes)
    {
        if (workIdx < 0) return;
        int targetNatPrio = workTypes[workIdx].naturalPriority;
        int nWorks = workTypes.Count;
        currentOnes = CountPriorityOnes(assigned, nPawns, workIdx);
        while (currentOnes < targetMinOnes)
        {
            int bestI = -1;
            float bestScore = float.NegativeInfinity;
            for (int i = 0; i < nPawns; i++)
            {
                if (!capable[i, workIdx] || assigned[i, workIdx] == 1) continue;
                bool starvesLowerNatPrioSpec = false;
                for (int j = 0; j < nWorks; j++)
                {
                    if (assigned[i, j] == 1 && workTypes[j].naturalPriority < targetNatPrio)
                    {
                        starvesLowerNatPrioSpec = true;
                        break;
                    }
                }
                // Prefer least specialist-loaded and fastest-moving colonists without starving lower-naturalPriority [1] duties like Research
                float score = moveVec[i] * 3f - pawnPrio1Load[i] * 5f - (starvesLowerNatPrioSpec ? 20f : 0f) - (assigned[i, workIdx] == 2 ? 0f : 1f);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestI = i;
                }
            }
            if (bestI < 0) break;
            assigned[bestI, workIdx] = 1;
            pawnPrio1Load[bestI]++;
            currentOnes++;
        }
    }

    private static WorkCategory ClassifyWorkType(WorkTypeDef w)
    {
        string dn = w.defName;
        if (w == WorkTypeDefOf.Firefighter || dn == "Firefighter" || dn == "Patient")
        {
            return WorkCategory.UniversalEmergency;
        }
        if (dn == "PatientBedRest")
        {
            return WorkCategory.PatientBedRest;
        }
        if (dn == "BasicWorker")
        {
            return WorkCategory.BasicSwitch;
        }
        if (w == WorkTypeDefOf.Hauling || dn == "Hauling" || dn == "HaulingUrgent")
        {
            return WorkCategory.Hauling;
        }
        if (dn == "Cleaning")
        {
            return WorkCategory.Cleaning;
        }
        if (w.relevantSkills == null || w.relevantSkills.Count == 0)
        {
            if ((w.workTags & WorkTags.Cleaning) != 0) return WorkCategory.Cleaning;
            if ((w.workTags & WorkTags.Hauling) != 0) return WorkCategory.Hauling;
            if (w.alwaysStartActive) return WorkCategory.BasicSwitch;
        }
        return WorkCategory.Specialist;
    }

    public static bool IsPawnCapableOfWorkType(Pawn p, WorkTypeDef w)
    {
        if (p == null || w == null || p.WorkTypeIsDisabled(w))
        {
            return false;
        }
        // Do not wipe out work schedules of temporarily downed, anesthetized, or deathresting colonists
        if (p.Downed || (ModsConfig.BiotechActive && p.Deathresting) || !(p.health?.capacities?.CanBeAwake ?? true))
        {
            return true;
        }
        List<WorkGiverDef> givers = w.workGiversByPriority;
        if (givers == null || givers.Count == 0)
        {
            return true;
        }
        PawnCapacitiesHandler caps = p.health?.capacities;
        if (caps == null)
        {
            return true;
        }
        for (int i = 0; i < givers.Count; i++)
        {
            List<PawnCapacityDef> reqCaps = givers[i].requiredCapacities;
            bool giverCapable = true;
            if (reqCaps != null)
            {
                for (int j = 0; j < reqCaps.Count; j++)
                {
                    if (!caps.CapableOf(reqCaps[j]))
                    {
                        giverCapable = false;
                        break;
                    }
                }
            }
            if (giverCapable)
            {
                return true;
            }
        }
        return false;
    }

    private static float EvaluateEffectiveSkill(Pawn p, WorkTypeDef w, bool isHunting)
    {
        if (p.skills == null) return 3f;
        if (isHunting)
        {
            float shoot = p.skills.GetSkill(SkillDefOf.Shooting)?.Level ?? 0f;
            float anim = p.skills.GetSkill(SkillDefOf.Animals)?.Level ?? 0f;
            return shoot * 0.68f + anim * 0.32f;
        }
        if (w.relevantSkills != null && w.relevantSkills.Count > 0)
        {
            return p.skills.AverageOfRelevantSkillsFor(w);
        }
        return 5f;
    }

    private static float ComputeCapacityMultiplier(WorkTypeDef w, float manip, float sight, float move, float talk)
    {
        string dn = w.defName;
        if (dn == "Warden" || dn == "Childcare" || dn == "Handling")
        {
            return 0.45f * talk + 0.35f * manip + 0.20f * move;
        }
        if (w == WorkTypeDefOf.Growing || w == WorkTypeDefOf.Mining || w == WorkTypeDefOf.PlantCutting || w == WorkTypeDefOf.Construction || w == WorkTypeDefOf.Hunting || dn == "Fishing")
        {
            return 0.50f * manip + 0.25f * sight + 0.25f * move;
        }
        return 0.65f * manip + 0.35f * sight;
    }

    private static bool IsBotchSensitiveWork(WorkTypeDef w)
    {
        string dn = w.defName;
        return w == WorkTypeDefOf.Doctor ||
               w == WorkTypeDefOf.Construction ||
               w == WorkTypeDefOf.Smithing ||
               dn == "Cooking" ||
               dn == "Tailoring" ||
               dn == "Art" ||
               dn == "Warden";
    }

    private static float GetWorkforceShare(WorkTypeDef w)
    {
        string dn = w.defName;
        return dn switch
        {
            "Growing" => 0.12f,
            "Construction" => 0.10f,
            "Research" => 0.09f,
            "Doctor" => 0.08f,
            "Crafting" => 0.08f,
            "Cooking" => 0.07f,
            "Mining" => 0.07f,
            "PlantCutting" => 0.07f,
            "Tailoring" => 0.06f,
            "Smithing" => 0.06f,
            "Hunting" => 0.06f,
            "Childcare" => 0.06f,
            "Handling" => 0.05f,
            "Warden" => 0.05f,
            "Fishing" => 0.05f,
            "DarkStudy" => 0.05f,
            "Art" => 0.04f,
            _ => 0.06f
        };
    }
}

public sealed class Dialog_WorkAutoAssignLocks : Window
{
    private readonly MainTabWindow_Work _workWindow;
    private Vector2 _scrollPawns;
    private Vector2 _scrollWorks;

    public override Vector2 InitialSize => new Vector2(640f, 520f);

    public Dialog_WorkAutoAssignLocks(MainTabWindow_Work workWindow)
    {
        _workWindow = workWindow;
        doCloseX = true;
        draggable = true;
        absorbInputAroundWindow = true;
        closeOnClickedOutside = true;
        forcePause = false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;

        try
        {
            float y = inRect.y;
            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(inRect.x, y, inRect.width, 30f),
                WorkAutoAssigner.Tr("RimTurbo_Locks_Title", "Auto-Assign — Freeze Colonists & Work Types"));
            y += 32f;

            Text.Font = GameFont.Tiny;
            GUI.color = new Color(0.78f, 0.82f, 0.88f);
            Widgets.Label(new Rect(inRect.x, y, inRect.width, 28f),
                WorkAutoAssigner.Tr("RimTurbo_Locks_Desc", "Checked colonists and work columns keep their exact manual priorities when Auto-Assign runs. Saved in Mod Settings (zero .rws save data)."));
            GUI.color = Color.white;
            y += 32f;

            float footerH = 34f;
            float colsH = inRect.yMax - y - footerH - 8f;
            float colW = (inRect.width - 12f) * 0.5f;

            Rect leftRect = new Rect(inRect.x, y, colW, colsH);
            Rect rightRect = new Rect(inRect.x + colW + 12f, y, colW, colsH);

            DrawColonistColumn(leftRect);
            DrawWorkTypeColumn(rightRect);

            // Footer buttons
            float fy = inRect.yMax - 30f;
            Text.Font = GameFont.Small;
            if (Widgets.ButtonText(new Rect(inRect.x, fy, 150f, 28f),
                WorkAutoAssigner.Tr("RimTurbo_Locks_ClearAll", "Clear All Locks")))
            {
                WorkAutoAssigner.ClearAllLocks();
                SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
            }

            if (Widgets.ButtonText(new Rect(inRect.xMax - 276f, fy, 160f, 28f),
                WorkAutoAssigner.Tr("RimTurbo_Locks_ApplyNow", "Apply Auto-Assign")))
            {
                WorkAutoAssigner.ExecuteFromUI(_workWindow, WorkAssignPreset.Balanced);
            }

            if (Widgets.ButtonText(new Rect(inRect.xMax - 108f, fy, 108f, 28f), "Close".Translate()))
            {
                Close();
            }
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
    }

    private void DrawColonistColumn(Rect rect)
    {
        Widgets.DrawMenuSection(rect);
        Rect inner = rect.ContractedBy(6f);

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = new Color(0.75f, 0.88f, 1f);
        Widgets.Label(new Rect(inner.x, inner.y, inner.width, 22f),
            WorkAutoAssigner.Tr("RimTurbo_Locks_ColPawns", "Colonists (current map)"));
        GUI.color = Color.white;

        List<Pawn> colonists = Find.CurrentMap?.mapPawns?.FreeColonists;
        Rect listRect = new Rect(inner.x, inner.y + 26f, inner.width, inner.height - 26f);
        if (colonists == null || colonists.Count == 0)
        {
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.gray;
            Widgets.Label(listRect, "-");
            GUI.color = Color.white;
            return;
        }

        float rowH = 26f;
        Rect viewRect = new Rect(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, colonists.Count * rowH));
        Widgets.BeginScrollView(listRect, ref _scrollPawns, viewRect);
        for (int i = 0; i < colonists.Count; i++)
        {
            Pawn p = colonists[i];
            if (p == null) continue;
            Rect row = new Rect(0f, i * rowH, viewRect.width, rowH - 2f);
            if ((i & 1) == 1) Widgets.DrawLightHighlight(row);
            bool locked = WorkAutoAssigner.IsPawnLocked(p);
            bool prev = locked;
            string lbl = p.LabelShortCap + (p.story != null && !string.IsNullOrEmpty(p.story.TitleShortCap) ? $" ({p.story.TitleShortCap})" : "");
            Widgets.CheckboxLabeled(row, lbl, ref locked);
            if (locked != prev)
            {
                WorkAutoAssigner.SetPawnLocked(p, locked);
            }
        }
        Widgets.EndScrollView();
    }

    private void DrawWorkTypeColumn(Rect rect)
    {
        Widgets.DrawMenuSection(rect);
        Rect inner = rect.ContractedBy(6f);

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = new Color(0.75f, 0.88f, 1f);
        Widgets.Label(new Rect(inner.x, inner.y, inner.width, 22f),
            WorkAutoAssigner.Tr("RimTurbo_Locks_ColWorks", "Work Columns (global)"));
        GUI.color = Color.white;

        List<WorkTypeDef> allDefs = DefDatabase<WorkTypeDef>.AllDefsListForReading;
        var visible = new List<WorkTypeDef>(allDefs.Count);
        for (int i = 0; i < allDefs.Count; i++)
        {
            WorkTypeDef w = allDefs[i];
            if (w != null && w.visible) visible.Add(w);
        }
        visible.Sort((a, b) => b.naturalPriority.CompareTo(a.naturalPriority));

        Rect listRect = new Rect(inner.x, inner.y + 26f, inner.width, inner.height - 26f);
        float rowH = 26f;
        Rect viewRect = new Rect(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, visible.Count * rowH));
        Widgets.BeginScrollView(listRect, ref _scrollWorks, viewRect);
        for (int i = 0; i < visible.Count; i++)
        {
            WorkTypeDef w = visible[i];
            Rect row = new Rect(0f, i * rowH, viewRect.width, rowH - 2f);
            if ((i & 1) == 1) Widgets.DrawLightHighlight(row);
            bool locked = WorkAutoAssigner.IsWorkTypeLocked(w);
            bool prev = locked;
            string lbl = !string.IsNullOrEmpty(w.labelShort) ? w.labelShort.CapitalizeFirst() : w.defName;
            Widgets.CheckboxLabeled(row, lbl, ref locked);
            if (locked != prev)
            {
                WorkAutoAssigner.SetWorkTypeLocked(w, locked);
            }
        }
        Widgets.EndScrollView();
    }
}

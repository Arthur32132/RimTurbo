using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimTurbo.Benchmarks;

public static class DeepTickProfiler
{
    private const int MaxProbes = 256;
    private static readonly string[] ProbeNames = new string[MaxProbes];
    private static readonly long[] TotalStopwatchTicks = new long[MaxProbes];
    private static readonly long[] TotalCalls = new long[MaxProbes];
    private static int _probeCount;
    private static bool _installed;
    private static volatile bool _recording;

    private static readonly ConcurrentDictionary<string, (long ticks, long calls)> StatTimings = new();
    private static readonly ConcurrentDictionary<string, (long ticks, long calls)> WorkGiverTimings = new();
    private static readonly ConcurrentDictionary<string, (long ticks, long calls)> MapCompTimings = new();
    private static readonly ConcurrentDictionary<string, (long ticks, long calls)> WorldCompTimings = new();
    private static readonly ConcurrentDictionary<string, (long ticks, long calls)> QuestPartTimings = new();

    private static MethodInfo _prefixTemplate;
    private static MethodInfo _postfixTemplate;

    public static void BeginRecording()
    {
        Array.Clear(TotalStopwatchTicks, 0, MaxProbes);
        Array.Clear(TotalCalls, 0, MaxProbes);
        StatTimings.Clear();
        WorkGiverTimings.Clear();
        MapCompTimings.Clear();
        WorldCompTimings.Clear();
        QuestPartTimings.Clear();
        RimTurbo.Core.TurboSpinPool.ProfileStopwatchTicks = 0;
        RimTurbo.Core.TurboSpinPool.ProfileCalls = 0;
        RimTurbo.Core.TurboSpinPool.RecordProfileTimings = true;
        RimTurbo.Core.ParallelPreTickEngine.DiagStepKindCandidate = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagStepBuilt = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagVerifyWarmOnly = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagMainDirect = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagFullStepDone = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagLightCommitDone = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagFallbackEndFail = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagFallbackStagger = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagFallbackCatch = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagWarmCatch = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagPartitionSwTicks = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagPostCommitSwTicks = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagMainPawnSwTicks = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagMainNonPawnSwTicks = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagMainNonPawnCalls = 0;
        RimTurbo.Core.ParallelPreTickEngine.DiagFirstCatchError = null;
        RimTurbo.Core.ParallelPreTickEngine.DiagFirstWarmCatchError = null;
        RimTurbo.Core.FastPathFinderPatches.DiagFastPathJobsExecuted = 0;
        RimTurbo.Core.FastPathFinderPatches.DiagFastDoorJobsExecuted = 0;
        RimTurbo.Core.FastPathFinderPatches.DiagFastGridJobsExecuted = 0;
        _recording = true;
    }

    public static void EndRecording()
    {
        _recording = false;
        RimTurbo.Core.TurboSpinPool.RecordProfileTimings = false;
    }

    public static void SetRecordingPaused(bool paused)
    {
        _recording = !paused;
        RimTurbo.Core.TurboSpinPool.RecordProfileTimings = !paused;
    }

    public static void Install(Harmony harmony)
    {
        if (_installed) return;
        _installed = true;
        Log.Message("[RimTurbo Profiler] Installing deep tick & frame subsystem probes...");

        // Top-level Tick & Frame
        AddProbe(harmony, typeof(TickManager), "DoSingleTick");
        AddProbe(harmony, typeof(Map), "MapPreTick");
        AddProbe(harmony, typeof(Map), "MapPostTick");
        AddProbe(harmony, typeof(Map), "MapUpdate");
        AddProbe(harmony, typeof(TickList), "Tick");

        // MapPreTick / MapPostTick / World / MapUpdate subsystems
        AddProbe(harmony, typeof(ItemAvailability), "Tick");
        AddProbe(harmony, typeof(ListerHaulables), "ListerHaulablesTick");
        AddProbe(harmony, typeof(AutoBuildRoofAreaSetter), "AutoBuildRoofAreaSetterTick_First");
        AddProbe(harmony, typeof(RoofCollapseBufferResolver), "CollapseRoofsMarkedToCollapse");
        AddProbe(harmony, typeof(WindManager), "WindManagerTick");
        AddProbe(harmony, typeof(TemporaryThingDrawer), "Tick");
        AddProbe(harmony, typeof(PathFinder), "PathFinderTick");
        AddProbe(harmony, typeof(MapTemperature), "MapTemperatureTick");
        AddProbe(harmony, typeof(WildAnimalSpawner), "WildAnimalSpawnerTick");
        AddProbe(harmony, typeof(WildPlantSpawner), "WildPlantSpawnerTick");
        AddProbe(harmony, typeof(PowerNetManager), "PowerNetsTick");
        AddProbe(harmony, typeof(SteadyEnvironmentEffects), "SteadyEnvironmentEffectsTick");
        AddProbe(harmony, typeof(SteadyEnvironmentEffects), "TryDoDeteriorate");
        AddProbe(harmony, typeof(TempTerrainManager), "Tick");
        AddProbe(harmony, typeof(GasGrid), "Tick");
        AddProbe(harmony, typeof(PollutionGrid), "PollutionTick");
        AddProbe(harmony, typeof(DeferredSpawner), "DeferredSpawnerTick");
        AddProbe(harmony, typeof(Verse.AI.Group.LordManager), "LordManagerTick");
        AddProbe(harmony, typeof(PassingShipManager), "PassingShipManagerTick");
        AddProbe(harmony, typeof(DebugCellDrawer), "DebugDrawerTick");
        AddProbe(harmony, typeof(VoluntarilyJoinableLordsStarter), "VoluntarilyJoinableLordsStarterTick");
        AddProbe(harmony, typeof(GameConditionManager), "GameConditionManagerTick");
        AddProbe(harmony, typeof(WeatherManager), "WeatherManagerTick");
        AddProbe(harmony, typeof(ResourceCounter), "ResourceCounterTick");
        AddProbe(harmony, typeof(WeatherDecider), "WeatherDeciderTick");
        AddProbe(harmony, typeof(FireWatcher), "FireWatcherTick");
        AddProbe(harmony, typeof(WaterBodyTracker), "Tick");
        AddProbe(harmony, typeof(FleckManager), "FleckManagerTick");
        AddProbe(harmony, typeof(EffecterMaintainer), "EffecterMaintainerTick");
        AddProbe(harmony, typeof(MapComponentUtility), "MapComponentTick");
        AddProbe(harmony, typeof(RimWorld.Planet.World), "WorldTick");
        AddProbe(harmony, typeof(RimWorld.Planet.World), "WorldPostTick");
        AddProbe(harmony, typeof(RimWorld.Planet.WorldPawns), "WorldPawnsTick");
        AddProbe(harmony, typeof(RimWorld.Planet.WorldPawnGC), "WorldPawnGCTick");
        AddProbe(harmony, typeof(FactionManager), "FactionManagerTick");
        AddProbe(harmony, typeof(RimWorld.Planet.WorldObjectsHolder), "WorldObjectsHolderTick");
        AddProbe(harmony, typeof(RimWorld.Planet.WorldPathGrid), "WorldPathGridTick");
        AddProbe(harmony, typeof(RimWorld.Planet.WorldComponentUtility), "WorldComponentTick");
        AddProbe(harmony, typeof(IdeoManager), "IdeoManagerTick");
        AddProbe(harmony, typeof(Storyteller), "StorytellerTick");
        AddProbe(harmony, typeof(QuestManager), "QuestManagerTick");
        AddProbe(harmony, typeof(Quest), "QuestTick");
        AddProbe(harmony, typeof(History), "HistoryTick");
        AddProbe(harmony, typeof(Autosaver), "AutosaverTick");
        AddProbe(harmony, typeof(GameComponentUtility), "GameComponentTick");
        AddProbe(harmony, typeof(GlowGrid), "GlowGridUpdate_First");
        AddProbe(harmony, typeof(RegionAndRoomUpdater), "TryRebuildDirtyRegionsAndRooms");
        AddProbe(harmony, typeof(DynamicDrawManager), "DrawDynamicThings");
        AddProbe(harmony, typeof(MapDrawer), "MapMeshDrawerUpdate_First");
        AddProbe(harmony, typeof(MapDrawer), "DrawMapMesh");
        AddProbe(harmony, typeof(UIRoot_Play), "UIRootOnGUI");
        AddProbe(harmony, typeof(UIRoot_Play), "UIRootUpdate");
        AddProbe(harmony, typeof(ColonistBar), "ColonistBarOnGUI");
        AddProbe(harmony, typeof(ThingOverlays), "ThingOverlaysOnGUI");
        AddProbe(harmony, typeof(ResourceReadout), "ResourceReadoutOnGUI");

        // Frame & Render subsystem probes (RimWorld 1.7 verified signatures)
        AddProbe(harmony, typeof(Root_Play), "Update");
        AddProbe(harmony, typeof(CameraDriver), "Update");
        AddProbe(harmony, typeof(PawnRenderer), "RenderPawnAt");
        AddProbe(harmony, typeof(PawnRenderer), "ParallelPreRenderPawnAt");
        AddProbe(harmony, typeof(PawnRenderTree), "EnsureInitialized");
        AddProbe(harmony, typeof(PawnRenderTree), "Draw");
        AddProbe(harmony, typeof(DynamicDrawManager), "PreDrawVisibleThings");
        AddProbe(harmony, typeof(DynamicDrawManager), "ComputeCulledThings");
        AddProbe(harmony, typeof(OverlayDrawer), "DrawAllOverlays");
        AddProbe(harmony, typeof(FleckManager), "FleckManagerDraw");
        AddProbe(harmony, typeof(FleckManager), "FleckManagerUpdate");
        AddProbe(harmony, typeof(Section), "RegenerateSingleLayer");
        AddProbe(harmony, typeof(Section), "RegenerateDirtyLayers");
        AddProbe(harmony, typeof(Section), "DrawSection");
        AddProbe(harmony, typeof(Section), "DrawDynamicSections");
        AddProbe(harmony, typeof(MapInterface), "MapInterfaceOnGUI_BeforeMainTabs");
        AddProbe(harmony, typeof(MapInterface), "MapInterfaceOnGUI_AfterMainTabs");
        AddProbe(harmony, typeof(MapInterface), "MapInterfaceUpdate");
        AddProbe(harmony, typeof(AlertsReadout), "AlertsReadoutUpdate");
        AddProbe(harmony, typeof(AlertsReadout), "AlertsReadoutOnGUI");
        AddProbe(harmony, typeof(PawnUIOverlay), "DrawPawnGUIOverlay");
        AddProbe(harmony, typeof(SelectionDrawer), "DrawSelectionOverlays");
        AddProbe(harmony, typeof(WeatherManager), "DrawAllWeather");
        AddProbe(harmony, typeof(WeatherManager), "WeatherManagerUpdate");
        AddProbe(harmony, typeof(SkyManager), "SkyManagerUpdate");
        AddProbe(harmony, typeof(PostTickVisuals), "ProcessPostTickVisuals");

        // Per-component / QuestPart breakdown (only in profile mode!)
        PatchComponentSubclasses(harmony);

        // Pawn core lifecycle
        AddProbe(harmony, typeof(Pawn), "Tick");
        AddProbe(harmony, typeof(Pawn), "TickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn), "TickRare");
        AddProbe(harmony, typeof(Plant), "TickLong");
        AddProbe(harmony, typeof(Mote), "Tick");
        AddProbe(harmony, typeof(Pawn_JobTracker), "DetermineNextConstantThinkTreeJob");
        AddProbe(harmony, typeof(RimTurbo.Core.MapSpatialCache), "PrepareMapForTick");
        AddProbe(harmony, typeof(PawnRenderTree), "ParallelPreDraw");
        AddProbe(harmony, typeof(PawnRenderer), "EffectersTick", new[] { typeof(bool) });

        // Pawn per-tick & interval trackers
        AddProbe(harmony, typeof(Pawn_PathFollower), "PatherTick");
        AddProbe(harmony, typeof(Pawn_JobTracker), "JobTrackerTick");
        AddProbe(harmony, typeof(Pawn_JobTracker), "JobTrackerTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_HealthTracker), "HealthTick");
        AddProbe(harmony, typeof(Pawn_HealthTracker), "HealthTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_MindState), "MindStateTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_NeedsTracker), "NeedsTrackerTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_InteractionsTracker), "InteractionsTrackerTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_RelationsTracker), "RelationsTrackerTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_SkillTracker), "SkillsTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_ApparelTracker), "ApparelTrackerTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_EquipmentTracker), "EquipmentTrackerTick");
        AddProbe(harmony, typeof(Pawn_InventoryTracker), "InventoryTrackerTick");
        AddProbe(harmony, typeof(Pawn_GeneTracker), "GeneTrackerTick");
        AddProbe(harmony, typeof(Pawn_GeneTracker), "GeneTrackerTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_IdeoTracker), "IdeoTrackerTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_StyleObserverTracker), "StyleObserverTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(Pawn_SurroundingsTracker), "SurroundingsTrackerTickInterval", new[] { typeof(int) });
        AddProbe(harmony, typeof(VerbTracker), "VerbsTick");
        AddProbe(harmony, typeof(Pawn_StanceTracker), "StanceTrackerTick");

        // AI, Work, Hauling, Storage, Pathing, Stats, Combat
        AddProbe(harmony, typeof(JobGiver_Work), "TryIssueJobPackage");
        AddProbe(harmony, typeof(Need_Mood), "NeedInterval");
        AddProbe(harmony, typeof(ThoughtHandler), "GetAllMoodThoughts");
        AddProbe(harmony, typeof(Pawn), "get_CombinedDisabledWorkTags");
        AddProbe(harmony, typeof(HaulAIUtility), "PawnCanAutomaticallyHaulFast_NewTemp");
        AddProbe(harmony, typeof(StoreUtility), "TryFindBestBetterStorageFor");
        AddProbe(harmony, typeof(StoreUtility), "TryFindBestBetterStoreCellFor");
        AddProbe(harmony, typeof(Reachability), "CanReach", new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseParms) });
        MethodInfo closestReach = AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable));
        if (closestReach != null)
        {
            RegisterProbeName("GenClosest.ClosestThingReachable");
            harmony.Patch(closestReach,
                prefix: new HarmonyMethod(typeof(DeepTickProfiler), nameof(ClosestPrefix)),
                postfix: new HarmonyMethod(typeof(DeepTickProfiler), nameof(ClosestPostfix)));
        }
        AddProbe(harmony, typeof(GenClosest), "ClosestThing_Global_Reachable");
        AddProbe(harmony, typeof(AttackTargetFinder), "BestAttackTarget");
        AddProbe(harmony, typeof(GenSight), "LineOfSight", new[] { typeof(IntVec3), typeof(IntVec3), typeof(Map), typeof(bool), typeof(Func<IntVec3, bool>), typeof(int), typeof(int) });
        AddProbe(harmony, typeof(Room), "GetStat");

        // Detailed StatWorker breakdown
        MethodInfo statGetVal = AccessTools.Method(typeof(StatWorker), "GetValue", new[] { typeof(StatRequest), typeof(bool) });
        if (statGetVal != null)
        {
            int statProbeId = RegisterProbeName("StatWorker.GetValue(StatRequest)");
            harmony.Patch(statGetVal,
                prefix: new HarmonyMethod(typeof(DeepTickProfiler), nameof(StatPrefix)),
                postfix: new HarmonyMethod(typeof(DeepTickProfiler), nameof(StatPostfix)));
        }

        MethodInfo statGetValThing = AccessTools.Method(typeof(StatWorker), "GetValue", new[] { typeof(Thing), typeof(bool), typeof(int) });
        if (statGetValThing != null)
        {
            AddProbeMethod(harmony, statGetValThing, "StatWorker.GetValue(Thing)");
        }

        // Detailed WorkGiver NonScanJob + HasJobOnThing / PotentialWorkThingsGlobal breakdown
        PatchWorkGiverScanners(harmony);

        Log.Message($"[RimTurbo Profiler] Installed {_probeCount} subsystem probes.");
    }

    private static int RegisterProbeName(string name)
    {
        if (_probeCount >= MaxProbes) return -1;
        int id = _probeCount++;
        ProbeNames[id] = name;
        return id;
    }

    private static readonly Dictionary<MethodBase, int> MethodToProbeId = new();

    private static void AddProbe(Harmony harmony, Type type, string methodName, Type[] parameters = null)
    {
        if (type == null) return;
        MethodInfo method = parameters != null
            ? AccessTools.Method(type, methodName, parameters)
            : AccessTools.Method(type, methodName);
        if (method == null)
        {
            Log.Warning($"[RimTurbo Profiler] Skipping missing probe target {type.Name}.{methodName}");
            return;
        }
        AddProbeMethod(harmony, method, $"{type.Name}.{methodName}");
    }

    private static void AddProbeMethod(Harmony harmony, MethodInfo method, string label)
    {
        if (_probeCount >= MaxProbes || MethodToProbeId.ContainsKey(method)) return;
        int id = RegisterProbeName(label);
        if (id < 0) return;
        MethodToProbeId[method] = id;

        _prefixTemplate ??= AccessTools.Method(typeof(DeepTickProfiler), nameof(GenericPrefix));
        _postfixTemplate ??= AccessTools.Method(typeof(DeepTickProfiler), nameof(GenericPostfix));

        try
        {
            harmony.Patch(method,
                prefix: new HarmonyMethod(_prefixTemplate),
                postfix: new HarmonyMethod(_postfixTemplate));
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimTurbo Profiler] Could not patch {label}: {ex.Message}");
        }
    }

    private static void PatchComponentSubclasses(Harmony harmony)
    {
        MethodInfo mcPre = AccessTools.Method(typeof(DeepTickProfiler), nameof(CompTickPrefix));
        MethodInfo mcPost = AccessTools.Method(typeof(DeepTickProfiler), nameof(MapCompTickPostfix));
        MethodInfo wcPost = AccessTools.Method(typeof(DeepTickProfiler), nameof(WorldCompTickPostfix));
        MethodInfo qpPost = AccessTools.Method(typeof(DeepTickProfiler), nameof(QuestPartTickPostfix));

        foreach (Type t in GenTypes.AllSubclassesNonAbstract(typeof(MapComponent)))
        {
            MethodInfo m = t.GetMethod("MapComponentTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (m != null)
            {
                try { harmony.Patch(m, prefix: new HarmonyMethod(mcPre), postfix: new HarmonyMethod(mcPost)); } catch { }
            }
        }
        foreach (Type t in GenTypes.AllSubclassesNonAbstract(typeof(RimWorld.Planet.WorldComponent)))
        {
            MethodInfo m = t.GetMethod("WorldComponentTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (m != null)
            {
                try { harmony.Patch(m, prefix: new HarmonyMethod(mcPre), postfix: new HarmonyMethod(wcPost)); } catch { }
            }
        }
        foreach (Type t in GenTypes.AllSubclassesNonAbstract(typeof(QuestPartActivable)))
        {
            MethodInfo m = t.GetMethod("QuestPartTick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (m != null)
            {
                try { harmony.Patch(m, prefix: new HarmonyMethod(mcPre), postfix: new HarmonyMethod(qpPost)); } catch { }
            }
        }
    }

    public static void CompTickPrefix(out long __state)
    {
        __state = _recording ? Stopwatch.GetTimestamp() : 0L;
    }

    public static void MapCompTickPostfix(object __instance, long __state)
    {
        if (__state == 0L || !_recording || __instance == null) return;
        long elapsed = Stopwatch.GetTimestamp() - __state;
        string key = __instance.GetType().Name;
        MapCompTimings.AddOrUpdate(key, (elapsed, 1L), (_, prev) => (prev.ticks + elapsed, prev.calls + 1L));
    }

    public static void WorldCompTickPostfix(object __instance, long __state)
    {
        if (__state == 0L || !_recording || __instance == null) return;
        long elapsed = Stopwatch.GetTimestamp() - __state;
        string key = __instance.GetType().Name;
        WorldCompTimings.AddOrUpdate(key, (elapsed, 1L), (_, prev) => (prev.ticks + elapsed, prev.calls + 1L));
    }

    public static void QuestPartTickPostfix(object __instance, long __state)
    {
        if (__state == 0L || !_recording || __instance == null) return;
        long elapsed = Stopwatch.GetTimestamp() - __state;
        string key = __instance.GetType().Name;
        QuestPartTimings.AddOrUpdate(key, (elapsed, 1L), (_, prev) => (prev.ticks + elapsed, prev.calls + 1L));
    }

    private static void PatchWorkGiverScanners(Harmony harmony)
    {
        MethodInfo pawnCanUse = AccessTools.Method(typeof(JobGiver_Work), "PawnCanUseWorkGiver");
        if (pawnCanUse != null)
        {
            AddProbeMethod(harmony, pawnCanUse, "JobGiver_Work.PawnCanUseWorkGiver");
        }

        // Patch WorkGiver_DoBill.TryFindBestBillIngredients which is notoriously expensive with many bills & colonists
        MethodInfo doBillIng = AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestBillIngredients");
        if (doBillIng != null)
        {
            AddProbeMethod(harmony, doBillIng, "WorkGiver_DoBill.TryFindBestBillIngredients");
        }

        MethodInfo doBillJob = AccessTools.Method(typeof(WorkGiver_DoBill), "JobOnThing");
        if (doBillJob != null)
        {
            AddProbeMethod(harmony, doBillJob, "WorkGiver_DoBill.JobOnThing");
        }
    }

    public static void GenericPrefix(MethodBase __originalMethod, out long __state)
    {
        __state = _recording ? Stopwatch.GetTimestamp() : 0L;
    }

    public static void GenericPostfix(MethodBase __originalMethod, long __state)
    {
        if (__state == 0L || !_recording) return;
        long elapsed = Stopwatch.GetTimestamp() - __state;
        if (MethodToProbeId.TryGetValue(__originalMethod, out int id))
        {
            Interlocked.Add(ref TotalStopwatchTicks[id], elapsed);
            Interlocked.Increment(ref TotalCalls[id]);
        }
    }

    private static readonly FieldInfo StatDefField = AccessTools.Field(typeof(StatWorker), "stat");

    public static void StatPrefix(out long __state)
    {
        __state = _recording ? Stopwatch.GetTimestamp() : 0L;
    }

    public static void ClosestPrefix(out long __state)
    {
        __state = _recording ? Stopwatch.GetTimestamp() : 0L;
    }

    public static void ClosestPostfix(ThingRequest thingReq, IEnumerable<Thing> customGlobalSearchSet, long __state)
    {
        if (__state == 0L || !_recording) return;
        long elapsed = Stopwatch.GetTimestamp() - __state;
        for (int i = 0; i < _probeCount; i++)
        {
            if (ProbeNames[i] == "GenClosest.ClosestThingReachable")
            {
                Interlocked.Add(ref TotalStopwatchTicks[i], elapsed);
                Interlocked.Increment(ref TotalCalls[i]);
                break;
            }
        }
        string key = thingReq.singleDef != null
            ? $"Def:{thingReq.singleDef.defName}"
            : (customGlobalSearchSet != null ? $"Custom+{thingReq.group}" : $"Group:{thingReq.group}");
        WorkGiverTimings.AddOrUpdate(key,
            (elapsed, 1L),
            (_, prev) => (prev.ticks + elapsed, prev.calls + 1L));
    }

    public static void StatPostfix(StatWorker __instance, long __state)
    {
        if (__state == 0L || !_recording) return;
        long elapsed = Stopwatch.GetTimestamp() - __state;
        // Probe index for StatWorker.GetValue(StatRequest)
        for (int i = 0; i < _probeCount; i++)
        {
            if (ProbeNames[i] == "StatWorker.GetValue(StatRequest)")
            {
                Interlocked.Add(ref TotalStopwatchTicks[i], elapsed);
                Interlocked.Increment(ref TotalCalls[i]);
                break;
            }
        }
        StatDef stat = StatDefField?.GetValue(__instance) as StatDef;
        string key = stat?.defName ?? __instance.GetType().Name;
        StatTimings.AddOrUpdate(key,
            (elapsed, 1L),
            (_, prev) => (prev.ticks + elapsed, prev.calls + 1L));
    }

    public static void WriteReport(string outputPath, int measuredGameTicks, int measuredFrames, double totalWallMs = 0.0)
    {
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        double doSingleTickMs = 0.0;
        double rootPlayUpdateMs = 0.0;
        double uiRootOnGuiMs = 0.0;
        for (int i = 0; i < _probeCount; i++)
        {
            if (ProbeNames[i] == "TickManager.DoSingleTick")
            {
                doSingleTickMs = TotalStopwatchTicks[i] * ticksToMs;
            }
            else if (ProbeNames[i] == "Root_Play.Update")
            {
                rootPlayUpdateMs = TotalStopwatchTicks[i] * ticksToMs;
            }
            else if (ProbeNames[i] == "UIRoot_Play.UIRootOnGUI")
            {
                uiRootOnGuiMs = TotalStopwatchTicks[i] * ticksToMs;
            }
        }
        double frameBaseMs = totalWallMs > 0.001 ? totalWallMs : Math.Max(0.001, rootPlayUpdateMs + uiRootOnGuiMs);
        double tickDenomMs = doSingleTickMs > 0.001 ? doSingleTickMs : 1.0;
        int safeFrames = Math.Max(1, measuredFrames);
        int safeTicks = Math.Max(1, measuredGameTicks);

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("# RimTurbo 1.7 Deep Subsystem Profile");
        sb.AppendLine($"- Measured Game Ticks: `{measuredGameTicks}`");
        sb.AppendLine($"- Measured Frames: `{measuredFrames}`");
        sb.AppendLine($"- Total Frame Wall Time: `{frameBaseMs:F2} ms` (`{frameBaseMs / safeFrames:F4} ms/frame`, `Root_Play.Update={rootPlayUpdateMs / safeFrames:F4} ms/frame`, `UIRootOnGUI={uiRootOnGuiMs / safeFrames:F4} ms/frame`)");
        sb.AppendLine($"- Total `DoSingleTick` CPU Time: `{doSingleTickMs:F2} ms` (`{(measuredGameTicks > 0 ? doSingleTickMs / safeTicks : 0.0):F4} ms/tick`, `{doSingleTickMs / safeFrames:F4} ms/frame`)");
        sb.AppendLine($"- Parallel Diag: `StepCand={RimTurbo.Core.ParallelPreTickEngine.DiagStepKindCandidate}, StepBuilt={RimTurbo.Core.ParallelPreTickEngine.DiagStepBuilt}, VerifyWarm={RimTurbo.Core.ParallelPreTickEngine.DiagVerifyWarmOnly}, MainDirect={RimTurbo.Core.ParallelPreTickEngine.DiagMainDirect}, FullDone={RimTurbo.Core.ParallelPreTickEngine.DiagFullStepDone}, LightDone={RimTurbo.Core.ParallelPreTickEngine.DiagLightCommitDone}, EndFail={RimTurbo.Core.ParallelPreTickEngine.DiagFallbackEndFail}, Stagger={RimTurbo.Core.ParallelPreTickEngine.DiagFallbackStagger}, Catch={RimTurbo.Core.ParallelPreTickEngine.DiagFallbackCatch}, WarmCatch={RimTurbo.Core.ParallelPreTickEngine.DiagWarmCatch}`");
        sb.AppendLine($"- TickList Phases: `Partition={RimTurbo.Core.ParallelPreTickEngine.DiagPartitionSwTicks * ticksToMs:F2}ms, PostCommit={RimTurbo.Core.ParallelPreTickEngine.DiagPostCommitSwTicks * ticksToMs:F2}ms, MainPawns={RimTurbo.Core.ParallelPreTickEngine.DiagMainPawnSwTicks * ticksToMs:F2}ms, MainNonPawns={RimTurbo.Core.ParallelPreTickEngine.DiagMainNonPawnSwTicks * ticksToMs:F2}ms ({RimTurbo.Core.ParallelPreTickEngine.DiagMainNonPawnCalls} calls)`");
        sb.AppendLine($"- Sparse PathFinder Jobs: `FastPathJobs={RimTurbo.Core.FastPathFinderPatches.DiagFastPathJobsExecuted}, FastDoorJobs={RimTurbo.Core.FastPathFinderPatches.DiagFastDoorJobsExecuted}, FastGridJobs={RimTurbo.Core.FastPathFinderPatches.DiagFastGridJobsExecuted}`");
        if (RimTurbo.Core.ParallelPreTickEngine.DiagFirstCatchError != null)
        {
            sb.AppendLine($"- Parallel First Catch: `{RimTurbo.Core.ParallelPreTickEngine.DiagFirstCatchError.Replace('\r', ' ').Replace('\n', ' ')}`");
        }
        if (RimTurbo.Core.ParallelPreTickEngine.DiagFirstWarmCatchError != null)
        {
            sb.AppendLine($"- Parallel First Warm Catch: `{RimTurbo.Core.ParallelPreTickEngine.DiagFirstWarmCatchError.Replace('\r', ' ').Replace('\n', ' ')}`");
        }
        string auditRejects = RimTurbo.Core.WorkerThreadSafetyAuditor.GetRejectSampleSummary(32);
        if (!string.IsNullOrEmpty(auditRejects))
        {
            sb.AppendLine($"- Auditor Rejects: `{auditRejects}`");
        }
        sb.AppendLine();
        sb.AppendLine("## Subsystem Breakdown (Sorted by Total Frame Time)");
        sb.AppendLine("| Subsystem | Total ms | ms / frame | % of Frame | Calls / frame | ms / tick | % of DoSingleTick | Calls | us / call |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");

        var rows = new List<(string name, double totalMs, long calls)>();
        if (RimTurbo.Core.TurboSpinPool.ProfileCalls > 0)
        {
            rows.Add(("TurboSpinPool.ParallelFor (MainThread Wall)", RimTurbo.Core.TurboSpinPool.ProfileStopwatchTicks * ticksToMs, RimTurbo.Core.TurboSpinPool.ProfileCalls));
        }
        for (int i = 0; i < _probeCount; i++)
        {
            if (string.IsNullOrEmpty(ProbeNames[i]) || TotalCalls[i] == 0) continue;
            rows.Add((ProbeNames[i], TotalStopwatchTicks[i] * ticksToMs, TotalCalls[i]));
        }

        foreach (var r in rows.OrderByDescending(x => x.totalMs))
        {
            double msPerFrame = r.totalMs / safeFrames;
            double pctFrame = (r.totalMs / frameBaseMs) * 100.0;
            double callsPerFrame = (double)r.calls / safeFrames;
            double msPerTick = measuredGameTicks > 0 ? r.totalMs / safeTicks : 0.0;
            double pctTick = doSingleTickMs > 0.001 ? (r.totalMs / tickDenomMs) * 100.0 : 0.0;
            double usPerCall = (r.totalMs * 1000.0) / Math.Max(1, r.calls);
            sb.AppendLine($"| `{r.name}` | {r.totalMs:F2} | {msPerFrame:F4} | {pctFrame:F1}% | {callsPerFrame:F2} | {msPerTick:F4} | {pctTick:F1}% | {r.calls} | {usPerCall:F2} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Top 25 Most Expensive StatDefs (`StatWorker.GetValue(StatRequest)`)");
        sb.AppendLine("| StatDef | Total ms | ms / tick | % of DoSingleTick | Calls | Calls / tick | us / call |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");

        foreach (var kv in StatTimings.OrderByDescending(k => k.Value.ticks).Take(25))
        {
            double totalMs = kv.Value.ticks * ticksToMs;
            double msPerTick = measuredGameTicks > 0 ? totalMs / safeTicks : 0.0;
            double pct = doSingleTickMs > 0.001 ? (totalMs / tickDenomMs) * 100.0 : 0.0;
            double callsPerTick = measuredGameTicks > 0 ? (double)kv.Value.calls / safeTicks : 0.0;
            double usPerCall = (totalMs * 1000.0) / Math.Max(1, kv.Value.calls);
            sb.AppendLine($"| `{kv.Key}` | {totalMs:F2} | {msPerTick:F4} | {pct:F1}% | {kv.Value.calls} | {callsPerTick:F1} | {usPerCall:F2} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Top 20 `ClosestThingReachable` Search Queries");
        sb.AppendLine("| Query | Total ms | ms / tick | % of DoSingleTick | Calls | Calls / tick | us / call |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        foreach (var kv in WorkGiverTimings.OrderByDescending(k => k.Value.ticks).Take(20))
        {
            double totalMs = kv.Value.ticks * ticksToMs;
            double msPerTick = measuredGameTicks > 0 ? totalMs / safeTicks : 0.0;
            double pct = doSingleTickMs > 0.001 ? (totalMs / tickDenomMs) * 100.0 : 0.0;
            double callsPerTick = measuredGameTicks > 0 ? (double)kv.Value.calls / safeTicks : 0.0;
            double usPerCall = (totalMs * 1000.0) / Math.Max(1, kv.Value.calls);
            sb.AppendLine($"| `{kv.Key}` | {totalMs:F2} | {msPerTick:F4} | {pct:F1}% | {kv.Value.calls} | {callsPerTick:F1} | {usPerCall:F2} |");
        }

        AppendTimingTable(sb, "MapComponentTick Breakdown", MapCompTimings, ticksToMs, measuredGameTicks, tickDenomMs);
        AppendTimingTable(sb, "WorldComponentTick Breakdown", WorldCompTimings, ticksToMs, measuredGameTicks, tickDenomMs);
        AppendTimingTable(sb, "QuestPartActivable.QuestPartTick Breakdown", QuestPartTimings, ticksToMs, measuredGameTicks, tickDenomMs);

        string outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }
        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
        Log.Message($"[RimTurbo Profiler] Wrote profile report to {outputPath}");
    }

    private static void AppendTimingTable(
        StringBuilder sb,
        string title,
        ConcurrentDictionary<string, (long ticks, long calls)> map,
        double ticksToMs,
        int measuredGameTicks,
        double doSingleTickMs)
    {
        if (map.IsEmpty) return;
        sb.AppendLine();
        sb.AppendLine($"## {title}");
        sb.AppendLine("| Component | Total ms | ms / tick | % of DoSingleTick | Calls | Calls / tick | us / call |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        foreach (var kv in map.OrderByDescending(k => k.Value.ticks).Take(25))
        {
            double totalMs = kv.Value.ticks * ticksToMs;
            double msPerTick = totalMs / Math.Max(1, measuredGameTicks);
            double pct = (totalMs / doSingleTickMs) * 100.0;
            double callsPerTick = (double)kv.Value.calls / Math.Max(1, measuredGameTicks);
            double usPerCall = (totalMs * 1000.0) / Math.Max(1, kv.Value.calls);
            sb.AppendLine($"| `{kv.Key}` | {totalMs:F2} | {msPerTick:F4} | {pct:F1}% | {kv.Value.calls} | {callsPerTick:F1} | {usPerCall:F2} |");
        }
    }
}

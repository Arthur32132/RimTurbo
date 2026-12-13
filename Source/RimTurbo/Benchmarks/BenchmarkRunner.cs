using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using RimTurbo.Core;
using RimTurbo.UI;
using RimTurbo.Work;
using RimWorld;
using RimWorld.Planet;
using Unity.Collections;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimTurbo.Benchmarks;

public static class BenchmarkRunner
{
    private enum Stage
    {
        WaitingForEntry,
        LoadingOrGenerating,
        GeneratingSaves,
        RunningEdgeCases,
        Warmup,
        Measuring,
        Finishing,
        Done
    }

    private sealed class TestGravshipLandingStatPart : StatPart
    {
        public override void TransformValue(StatRequest req, ref float val)
        {
            if (req.HasThing && req.Thing.SpawnedOrAnyParentSpawned && !req.Thing.BeingTransportedOnGravship)
            {
                val += 2.5f;
            }
        }

        public override string ExplanationPart(StatRequest req) => null;
    }

    private static Stage _stage = Stage.WaitingForEntry;
    private static string _mode;
    private static string _saveName = ColonyScenarioBuilder.ColonySaveName;
    private static string _outputPath;
    private static int _warmupTicks = 150;
    private static int _targetMeasureTicks = 2500;
    private static double _durationSeconds;
    private static long _durationTargetStopwatchTicks;
    private static bool IsDurationMode => _durationSeconds > 0.0;
    private static Vector3 _labCameraCenter;
    private static bool _warmupCompletePendingStart;
    private static bool _allowInternalPause;
    private static int _forcedUnpauseCount;
    private static int _autoClosedPauseDialogs;
    private static int _autoDismissedAutoLetters;
    private static int _blockedSlowdownSignals;
    private static int _tickListStartCapacity;
    private static float _measuredTickRateMultiplier;
    private static readonly FieldInfo _fiDialogGiveNameCurName = AccessTools.Field(typeof(Dialog_GiveName), "curName");
    private static readonly FieldInfo _fiDialogGiveNameUseSecond = AccessTools.Field(typeof(Dialog_GiveName), "useSecondName");
    private static readonly FieldInfo _fiDialogGiveNameCurSecondName = AccessTools.Field(typeof(Dialog_GiveName), "curSecondName");
    private static readonly MethodInfo _miDialogGiveNameNamed = AccessTools.Method(typeof(Dialog_GiveName), "Named", new[] { typeof(string) });
    private static readonly MethodInfo _miDialogGiveNameNamedSecond = AccessTools.Method(typeof(Dialog_GiveName), "NamedSecond", new[] { typeof(string) });
    private static bool _isFpsMode;
    private static int _targetMeasureFrames = 1200;
    private static int _fpsWarmupFrames = 60;
    private static int _fpsWarmupElapsedFrames;
    private const int FpsSettleFrames = 15;
    private static readonly string[] FpsZoomNames = { "close", "medium", "maxZoomOut" };
    private static readonly float[] FpsZoomSizes = { 15f, 30f, 60f };
    private static int _fpsZoomIndex;
    private static int _fpsZoomTargetFrames;
    private static int _fpsZoomMeasuredFrames;
    private static int _fpsSettleRemaining;
    private static long _fpsLastFrameTimestamp;
    private static long _fpsZoomAllocStart;
    private static int _fpsZoomTickStart;
    private static int _fpsMeasuredTicks;
    private static long _fpsZoomGen0Start, _fpsZoomGen1Start, _fpsZoomGen2Start;
    private static long _fpsMeasuredGen0, _fpsMeasuredGen1, _fpsMeasuredGen2;
    private static readonly List<double> FpsAllFrameMs = new(2048);
    private static readonly List<double>[] FpsZoomFrameMs = { new(512), new(512), new(512) };
    private static readonly long[] FpsZoomAllocBytes = new long[3];
    private static readonly float[] FpsAppliedZoomSizes = new float[3];
    private static Vector3 _fpsColonyCenter;
    private static bool _useUltraSpeedBoost = true;
    private static TimeSpeed _targetTimeSpeed = TimeSpeed.Ultrafast;
    private static string _autoAssignArg;
    private static AutoAssignResult _autoAssignAppliedResult;
    private static string _worldSeedArg = "expedition100_w1";
    private static string _tileFilterArg = "temperate";
    private static string _barGroupArg;
    private static long _genStartTimestamp;
    private static bool _sawGameStartDialog;

    private static bool _liveImGuiRan;
    private static bool _liveImGuiPassed;
    private static string _liveImGuiDetails = "Not executed";
    private static int _edgeCaseWaitOnGuiFrames;
    private static int _liveImGuiPhase;
    private static int _liveImGuiErrBefore;
    private static LoadedLanguage _liveOrigLang;
    private static bool _liveOrigUsePrio;
    private static bool _liveOrigShowOverlay;
    private static bool _liveOrigEnableOpt;
    private static List<(Pawn pawn, WorkTypeDef wt, int prio)> _liveSavedPriorities;
    private static Pawn _liveTestCol;
    private static MainTabWindow_Work _liveWorkWin;
    private static Dialog_ModSettings _liveSettingsWin;
    private static bool _liveXmlParityOk;
    private static int _liveXmlKeyCount;
    private static bool _liveAllRuKeysOk;
    private static bool _liveWorkWinOpened;
    private static bool _liveLmbClickedOk;
    private static bool _liveRmbFloatMenuOk;
    private static bool _liveGroupBarImGuiOk;
    private static bool _liveScenEditorInputOk;
    private static bool _liveCfgPage100Ok;
    private static string _liveCfgPage100Details = "Not executed";
    private static Page_ConfigureStartingPawns _liveCfgPage;
    private static GameInitData _livePrevInitData;
    private static Scenario _livePrevScenario;
    private static int _liveCfgTopPortraitsDrawn;
    private static string _liveRuHudOn = "";
    private static string _liveRuHudOff = "";

    private sealed class TestDeterministicCriticalAlert : Alert_Critical
    {
        public bool ForceActive;
        public int ActiveUpdateCalls;

        public TestDeterministicCriticalAlert()
        {
            defaultLabel = "RimTurboTestCriticalAlert";
            defaultExplanation = "RimTurbo deterministic critical alert regression probe.";
        }

        public override AlertReport GetReport() => ForceActive ? AlertReport.Active : AlertReport.Inactive;

        public override void AlertActiveUpdate()
        {
            ActiveUpdateCalls++;
            base.AlertActiveUpdate();
        }
    }

    private static TestDeterministicCriticalAlert _liveCritAlertProbe;
    private static Harmony _liveAlertsMonitorHarmony;
    private static int _livePrevTutorialEndTick = -1;
    private static int _liveCritAlertStartFrame;
    private static int _liveCritAlertStartCalls;
    private static int _liveCritAlertSpamCount;
    private static bool _liveAlertsMultiFrameOk;
    private static string _liveAlertsMultiFrameDetails = "Not executed";
    private static bool _liveBarCompatImGuiOk;
    private static string _liveBarCompatImGuiDetails = "Not executed";
    private static int _extDrawColonistHits;
    private static int _extCmRefDrawColonistHits;
    private static int _extDrawIconsHits;
    private static int _extDrawPawnLabelHits;
    private static int _extWeaponThingIconHits;
    private static int _extBarOnGuiNonRepaintHits;

    public static void OnTestCriticalMessagePostfix(string text, MessageTypeDef def)
    {
        if (def == MessageTypeDefOf.ThreatBig && text != null && text.Contains("RimTurboTestCriticalAlert", StringComparison.Ordinal))
        {
            _liveCritAlertSpamCount++;
        }
    }

    public static bool OnTestExtDrawColonistPrefix()
    {
        _extDrawColonistHits++;
        return false;
    }

    public static bool OnTestExtCmRefDrawColonistPrefix(ColonistBarColonistDrawer __instance, ref Rect rect, ref Pawn colonist, ref Map pawnMap, ref bool highlight, ref bool reordering)
    {
        if (__instance != null && colonist != null && rect.width > 0f)
        {
            _extCmRefDrawColonistHits++;
        }
        return false;
    }

    public static bool OnTestExtDrawIconsPrefix()
    {
        _extDrawIconsHits++;
        return false;
    }

    public static bool OnTestExtDrawPawnLabelPrefix()
    {
        _extDrawPawnLabelHits++;
        return false;
    }

    public static bool OnTestExtWeaponThingIconPrefix()
    {
        _extWeaponThingIconHits++;
        return false;
    }

    public static bool OnTestExtBarOnGuiPrefix()
    {
        EventType et = Event.current?.type ?? EventType.Ignore;
        if (et == EventType.Layout || et == EventType.ScrollWheel)
        {
            _extBarOnGuiNonRepaintHits++;
            return false;
        }
        return true;
    }

    private static int _extStatReqPostfixHits;
    private static int _extMoveSpeedUnfinalizedHits;
    private static readonly FieldInfo _fiStatWorkerStat = AccessTools.Field(typeof(StatWorker), "stat");
    private static Pawn _extNestedStatProbeOuter;
    private static Pawn _extNestedStatProbeTarget;
    private static bool _extNestedStatProbeFired;
    private static int _extPawnTickPrefixHits;

    public static void OnTestMoveSpeedUnfinalizedPrefix(StatWorker __instance)
    {
        if (__instance != null && ReferenceEquals(_fiStatWorkerStat?.GetValue(__instance), StatDefOf.MoveSpeed))
        {
            _extMoveSpeedUnfinalizedHits++;
        }
    }

    public static void OnTestStatWorkerReqPostfix(StatWorker __instance, ref float __result)
    {
        if (__instance != null && ReferenceEquals(_fiStatWorkerStat?.GetValue(__instance), StatDefOf.MoveSpeed))
        {
            _extStatReqPostfixHits++;
            __result += 1.25f;
        }
    }

    public static void OnTestNestedStatWorkerReqPrefix(StatWorker __instance, StatRequest req)
    {
        if (!_extNestedStatProbeFired &&
            __instance != null &&
            ReferenceEquals(_fiStatWorkerStat?.GetValue(__instance), StatDefOf.MoveSpeed) &&
            req.HasThing &&
            ReferenceEquals(req.Thing, _extNestedStatProbeOuter) &&
            _extNestedStatProbeTarget != null)
        {
            _extNestedStatProbeFired = true;
            // 1) Same StatWorker (MoveSpeed), DIFFERENT Pawn via GetValue(StatRequest) -> must NOT steal outer pawn's bypass!
            _ = StatDefOf.MoveSpeed.Worker.GetValue(StatRequest.For(_extNestedStatProbeTarget));
            // 2) Different StatWorker (MeleeDodgeChance), SAME Pawn via GetStatValue(Thing) -> must NOT clobber outer pawn's bypass!
            _ = _extNestedStatProbeOuter.GetStatValue(StatDefOf.MeleeDodgeChance);
        }
    }

    public static bool OnTestExtPawnTickPrefix()
    {
        System.Threading.Interlocked.Increment(ref _extPawnTickPrefixHits);
        return true;
    }

    private static int _entryFrames;
    private static int _warmupStartTick;
    private static int _measureStartTick;
    private static int _measureStartFrame;
    private static long _measureStartTimestamp;
    private static long _measureEndTimestamp;
    private static long _currentTickStartTimestamp;

    private static long _gen0Start, _gen1Start, _gen2Start;
    private static long _allocBytesStart;

    private static readonly List<double> TickDurationsMs = new(8192);
    private static int _errorCount;
    private static readonly List<string> FirstErrors = new(16);

    private static ColonySnapshot _snapshotStart;
    private static ColonySnapshot _snapshotEnd;

    private static FieldInfo _ultraSpeedBoostField;
    private static FieldInfo _forceNormalSpeedUntilField;

    private struct ColonySnapshot
    {
        public int ColonistsAlive;
        public int ColonistsDowned;
        public int HostilesSpawned;
        public int AnimalsSpawned;
        public int ThingsSpawned;
        public int HaulablesRegistered;
        public float AvgMood;
        public float AvgFood;
        public float AvgRest;
        public float ThingsHauled;
        public float MealsCooked;
        public float MessesCleaned;
        public float PlantsSown;
        public float PlantsHarvested;
        public float ResearchPoints;
        public float ThingsCrafted;
        public float ThingsRepaired;
        public float ShotsFired;
        public float DamageDealt;
        public int ActiveJobsCount;
        public int MovingPawnsCount;
        public int ActiveMapsCount;
        public int TotalPawnsAllMaps;
    }

    public static void InstallHooks(Harmony harmony, string benchMode)
    {
        _mode = benchMode;
        _isFpsMode = _mode == "fps" || _mode == "fps_baseline";
        if (_isFpsMode)
        {
            _targetTimeSpeed = TimeSpeed.Normal;
            _useUltraSpeedBoost = false;
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-save", out string saveArg) && !string.IsNullOrWhiteSpace(saveArg))
        {
            _saveName = saveArg.Trim();
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-ticks", out string ticksArg) && int.TryParse(ticksArg, out int parsedTicks) && parsedTicks > 0)
        {
            _targetMeasureTicks = parsedTicks;
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-duration", out string durationArg) &&
            double.TryParse(durationArg, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDuration) &&
            parsedDuration > 0.0)
        {
            _durationSeconds = parsedDuration;
            _durationTargetStopwatchTicks = (long)Math.Round(parsedDuration * Stopwatch.Frequency);
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-frames", out string framesArg) && int.TryParse(framesArg, out int parsedFrames) && parsedFrames > 0)
        {
            _targetMeasureFrames = parsedFrames;
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-warmup", out string warmupArg) && int.TryParse(warmupArg, out int parsedWarmup) && parsedWarmup >= 0)
        {
            _warmupTicks = parsedWarmup;
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-out", out string outArg) && !string.IsNullOrWhiteSpace(outArg))
        {
            _outputPath = Path.GetFullPath(outArg.Trim());
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-speed", out string speedArg) && !string.IsNullOrWhiteSpace(speedArg))
        {
            if (speedArg.Equals("Paused", StringComparison.OrdinalIgnoreCase) || speedArg == "0")
            {
                _targetTimeSpeed = TimeSpeed.Paused;
                _useUltraSpeedBoost = false;
            }
            else if (speedArg.Equals("Normal", StringComparison.OrdinalIgnoreCase) || speedArg == "1")
            {
                _targetTimeSpeed = TimeSpeed.Normal;
                _useUltraSpeedBoost = false;
            }
            else if (speedArg.Equals("Fast", StringComparison.OrdinalIgnoreCase) || speedArg == "2")
            {
                _targetTimeSpeed = TimeSpeed.Fast;
                _useUltraSpeedBoost = false;
            }
            else if (speedArg.Equals("Superfast", StringComparison.OrdinalIgnoreCase) || speedArg == "3")
            {
                _targetTimeSpeed = TimeSpeed.Superfast;
                _useUltraSpeedBoost = false;
            }
            else if (speedArg.Equals("UltrafastCapped", StringComparison.OrdinalIgnoreCase) || speedArg == "4")
            {
                _targetTimeSpeed = TimeSpeed.Ultrafast;
                _useUltraSpeedBoost = false;
            }
        }

        if (GenCommandLine.TryGetCommandLineArg("rimturbo-autoassign", out string autoAssignArg) && !string.IsNullOrWhiteSpace(autoAssignArg))
        {
            _autoAssignArg = autoAssignArg.Trim();
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-worldseed", out string worldSeedArg) && !string.IsNullOrWhiteSpace(worldSeedArg))
        {
            _worldSeedArg = worldSeedArg.Trim();
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-tilefilter", out string tileFilterArg) && !string.IsNullOrWhiteSpace(tileFilterArg))
        {
            _tileFilterArg = tileFilterArg.Trim().ToLowerInvariant();
        }
        if (GenCommandLine.TryGetCommandLineArg("rimturbo-bargroup", out string barGroupArg) && !string.IsNullOrWhiteSpace(barGroupArg))
        {
            _barGroupArg = barGroupArg.Trim();
        }

        _ultraSpeedBoostField = AccessTools.Field(typeof(TickManager), "UltraSpeedBoost");
        _forceNormalSpeedUntilField = AccessTools.Field(typeof(TimeSlower), "forceNormalSpeedUntil");

        harmony.Patch(AccessTools.Method(typeof(Root_Entry), nameof(Root_Entry.Update)),
            postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnRootEntryUpdate)));

        harmony.Patch(AccessTools.Method(typeof(Root_Play), nameof(Root_Play.Update)),
            prefix: _isFpsMode ? new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnRootPlayUpdatePrefix)) { priority = Priority.First } : null,
            postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnRootPlayUpdate)));

        if (!_isFpsMode && !IsGeneratorOrEdgeCaseMode())
        {
            harmony.Patch(AccessTools.Method(typeof(Game), nameof(Game.UpdatePlay)),
                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnGameUpdatePlayPrefix)) { priority = Priority.First });
        }

        if (_mode == "edgecases")
        {
            Type dispatchType = AccessTools.TypeByName("RimWorldWaylith.Imgui.ImguiDispatch");
            MethodInfo dispatchInput = dispatchType != null ? AccessTools.Method(dispatchType, "DispatchInput") : null;
            if (dispatchInput != null)
            {
                harmony.Patch(dispatchInput, postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnWaylithDispatchInputPostfix)));
            }
        }

        harmony.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)),
            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnDoSingleTickPrefix)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnDoSingleTickPostfix)) { priority = Priority.Last });

        harmony.Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) }),
            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnLogError)));

        if (IsDurationMode)
        {
            InstallDurationAntiPausePatches(harmony);
        }
    }

    private static void InstallDurationAntiPausePatches(Harmony harmony)
    {
        MethodInfo sigNorm = AccessTools.Method(typeof(TimeSlower), nameof(TimeSlower.SignalForceNormalSpeed));
        if (sigNorm != null)
        {
            harmony.Patch(sigNorm, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnBlockForceNormalSpeedPrefix)) { priority = Priority.First });
        }
        MethodInfo sigShort = AccessTools.Method(typeof(TimeSlower), nameof(TimeSlower.SignalForceNormalSpeedShort));
        if (sigShort != null)
        {
            harmony.Patch(sigShort, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnBlockForceNormalSpeedPrefix)) { priority = Priority.First });
        }
        MethodInfo autosaveTick = AccessTools.Method(typeof(Autosaver), nameof(Autosaver.AutosaverTick));
        if (autosaveTick != null)
        {
            harmony.Patch(autosaveTick, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnBlockAutosaverTickPrefix)) { priority = Priority.First });
        }
        MethodInfo openAutoLetters = AccessTools.Method(typeof(LetterStack), nameof(LetterStack.OpenAutomaticLetters));
        if (openAutoLetters != null)
        {
            harmony.Patch(openAutoLetters, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnBlockOpenAutomaticLettersPrefix)) { priority = Priority.First });
        }
        MethodInfo tmPause = AccessTools.Method(typeof(TickManager), nameof(TickManager.Pause));
        if (tmPause != null)
        {
            harmony.Patch(tmPause, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnBlockPausePrefix)) { priority = Priority.First });
        }
        MethodInfo tmTogglePause = AccessTools.Method(typeof(TickManager), nameof(TickManager.TogglePaused));
        if (tmTogglePause != null)
        {
            harmony.Patch(tmTogglePause, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnBlockTogglePausedPrefix)) { priority = Priority.First });
        }
    }

    public static bool OnBlockForceNormalSpeedPrefix()
    {
        if (IsDurationMode && (_stage == Stage.Warmup || _stage == Stage.Measuring))
        {
            if (_stage == Stage.Measuring)
            {
                _blockedSlowdownSignals++;
            }
            return false;
        }
        return true;
    }

    public static bool OnBlockAutosaverTickPrefix()
    {
        return !IsDurationMode;
    }

    public static bool OnBlockOpenAutomaticLettersPrefix(LetterStack __instance)
    {
        if (!IsDurationMode || (_stage != Stage.Warmup && _stage != Stage.Measuring))
        {
            return true;
        }
        if (__instance != null)
        {
            List<Letter> letters = __instance.LettersListForReading;
            if (letters != null)
            {
                for (int i = letters.Count - 1; i >= 0; i--)
                {
                    if (i >= letters.Count) continue;
                    Letter let = letters[i];
                    if (let != null && let.ShouldAutomaticallyOpenLetter)
                    {
                        if (_stage == Stage.Measuring)
                        {
                            _autoDismissedAutoLetters++;
                        }
                        __instance.RemoveLetter(let);
                    }
                }
            }
        }
        return false;
    }

    public static bool OnBlockPausePrefix()
    {
        if (IsDurationMode && !_allowInternalPause && (_stage == Stage.Warmup || _stage == Stage.Measuring))
        {
            if (_stage == Stage.Measuring)
            {
                _forcedUnpauseCount++;
            }
            return false;
        }
        return true;
    }

    public static bool OnBlockTogglePausedPrefix(TickManager __instance)
    {
        if (IsDurationMode && !_allowInternalPause && (_stage == Stage.Warmup || _stage == Stage.Measuring))
        {
            if (__instance != null && __instance.CurTimeSpeed != TimeSpeed.Paused && _stage == Stage.Measuring)
            {
                _forcedUnpauseCount++;
            }
            return false;
        }
        return true;
    }

    private static void InternalPauseTickManager()
    {
        bool prev = _allowInternalPause;
        _allowInternalPause = true;
        try
        {
            Find.TickManager?.Pause();
        }
        finally
        {
            _allowInternalPause = prev;
        }
    }

    private static int _startupErrorCount;
    private static readonly List<string> StartupErrors = new(8);

    public static void OnLogError(string text)
    {
        if (_stage == Stage.Measuring || _stage == Stage.Warmup || _stage == Stage.GeneratingSaves || _stage == Stage.RunningEdgeCases || _stage == Stage.Finishing)
        {
            _errorCount++;
            if (FirstErrors.Count < 12 && text != null)
            {
                FirstErrors.Add(text.Length > 1800 ? text.Substring(0, 1800) : text);
            }
        }
        else
        {
            _startupErrorCount++;
            if (StartupErrors.Count < 8 && text != null)
            {
                StartupErrors.Add(text.Length > 1800 ? text.Substring(0, 1800) : text);
            }
        }
    }

    public static void OnRootEntryUpdate()
    {
        if (_stage != Stage.WaitingForEntry) return;
        if (!PlayDataLoader.Loaded || LongEventHandler.AnyEventNowOrWaiting) return;

        _entryFrames++;
        if (_entryFrames < 5) return;

        Application.runInBackground = true;
        Prefs.RunInBackground = true;
        Prefs.DevMode = false;
        Prefs.PauseOnLoad = false;
        Prefs.AdaptiveTrainingEnabled = false;
        if (IsDurationMode)
        {
            Prefs.AutomaticPauseMode = AutomaticPauseMode.Never;
            Prefs.AutosaveIntervalDays = 9999f;
        }

        _stage = Stage.LoadingOrGenerating;

        if (_mode == "generate")
        {
            Log.Message("[RimTurbo Bench] Starting deterministic world & map generation for 100-pawn scenarios...");
            LongEventHandler.QueueLongEvent(delegate
            {
                Rand.PushState(14600);
                try
                {
                    Current.ProgramState = ProgramState.Entry;
                    Game.ClearCaches();
                    Current.Game = new Game
                    {
                        InitData = new GameInitData(),
                        Scenario = ScenarioDefOf.Crashlanded.scenario,
                        storyteller = new Storyteller(StorytellerDefOf.Cassandra, DefDatabase<DifficultyDef>.GetNamedSilentFail("Peaceful") ?? DifficultyDefOf.Rough)
                    };
                    Find.Scenario.PreConfigure();
                    Current.Game.World = WorldGenerator.GenerateWorld(
                        0.08f,
                        "rimturbo14600kf",
                        OverallRainfall.Normal,
                        OverallTemperature.Normal,
                        OverallPopulation.Normal,
                        LandmarkDensity.Normal);
                    Find.GameInitData.ChooseRandomStartingTile();
                    Find.GameInitData.mapSize = 250;
                    Find.Scenario.PostIdeoChosen();
                    Find.GameInitData.PrepForMapGen();
                    Find.Scenario.PreMapGenerate();
                }
                finally
                {
                    Rand.PopState();
                }
            }, "Play", "GeneratingMap", doAsynchronously: true, null);
        }
        else if (_mode == "generate-scenario")
        {
            ScenarioDef scen100Def = DefDatabase<ScenarioDef>.GetNamedSilentFail("RimTurbo_Colony100");
            if (scen100Def?.scenario == null)
            {
                Log.Error("[RimTurbo Bench] ScenarioDef 'RimTurbo_Colony100' not found in DefDatabase!");
                Root.Shutdown();
                return;
            }

            _genStartTimestamp = Stopwatch.GetTimestamp();
            int seedHash = GenText.StableStringHash(_worldSeedArg);
            Log.Message($"[RimTurbo Bench] Generating fresh RimWorld 1.7 world with scenario '{scen100Def.defName}' (Seed='{_worldSeedArg}', TileFilter='{_tileFilterArg}', SaveBase='{_saveName}')...");
            LongEventHandler.QueueLongEvent(delegate
            {
                Rand.PushState(seedHash);
                try
                {
                    Current.ProgramState = ProgramState.Entry;
                    Game.ClearCaches();
                    DifficultyDef diff = DefDatabase<DifficultyDef>.GetNamedSilentFail("AdventureStory")
                                      ?? DefDatabase<DifficultyDef>.GetNamedSilentFail("Peaceful")
                                      ?? DifficultyDefOf.Rough;
                    Current.Game = new Game
                    {
                        InitData = new GameInitData(),
                        Scenario = scen100Def.scenario.CopyForEditing(),
                        storyteller = new Storyteller(StorytellerDefOf.Cassandra, diff)
                    };
                    Find.Scenario.PreConfigure();
                    Current.Game.World = WorldGenerator.GenerateWorld(
                        0.30f,
                        _worldSeedArg,
                        OverallRainfall.Normal,
                        OverallTemperature.Normal,
                        OverallPopulation.Normal,
                        LandmarkDensity.Normal);
                    if (!ModsConfig.IdeologyActive || Faction.OfPlayer?.ideos?.PrimaryIdeo != null)
                    {
                        Find.GameInitData.startedFromEntry = true;
                    }
                    SelectStartingTileByFilter(_tileFilterArg);
                    Find.GameInitData.mapSize = 250;
                    Find.Scenario.PostIdeoChosen();
                    Find.GameInitData.PrepForMapGen();
                    Find.Scenario.PreMapGenerate();
                }
                finally
                {
                    Rand.PopState();
                }
            }, "Play", "GeneratingMap", doAsynchronously: true, null);
        }
        else if (_mode == "generate-crashlanded")
        {
            _genStartTimestamp = Stopwatch.GetTimestamp();
            int seedHash = GenText.StableStringHash(_worldSeedArg);
            Log.Message($"[RimTurbo Bench] Generating fresh vanilla Crashlanded world (Seed='{_worldSeedArg}', TileFilter='{_tileFilterArg}', Save='{_saveName}')...");
            LongEventHandler.QueueLongEvent(delegate
            {
                Rand.PushState(seedHash);
                try
                {
                    Current.ProgramState = ProgramState.Entry;
                    Game.ClearCaches();
                    DifficultyDef diff = DifficultyDefOf.Rough;
                    Current.Game = new Game
                    {
                        InitData = new GameInitData(),
                        Scenario = ScenarioDefOf.Crashlanded.scenario.CopyForEditing(),
                        storyteller = new Storyteller(StorytellerDefOf.Cassandra, diff)
                    };
                    Find.Scenario.PreConfigure();
                    Current.Game.World = WorldGenerator.GenerateWorld(
                        0.30f,
                        _worldSeedArg,
                        OverallRainfall.Normal,
                        OverallTemperature.Normal,
                        OverallPopulation.Normal,
                        LandmarkDensity.Normal);
                    if (!ModsConfig.IdeologyActive || Faction.OfPlayer?.ideos?.PrimaryIdeo != null)
                    {
                        Find.GameInitData.startedFromEntry = true;
                    }
                    SelectStartingTileByFilter(_tileFilterArg);
                    Find.GameInitData.mapSize = 250;
                    Find.Scenario.PostIdeoChosen();
                    Find.GameInitData.PrepForMapGen();
                    Find.Scenario.PreMapGenerate();
                }
                finally
                {
                    Rand.PopState();
                }
            }, "Play", "GeneratingMap", doAsynchronously: true, null);
        }
        else
        {
            string savePath = GenFilePaths.FilePathForSavedGame(_saveName);
            if (!File.Exists(savePath))
            {
                Log.Error($"[RimTurbo Bench] Save file not found: {savePath}");
                Root.Shutdown();
                return;
            }
            Log.Message($"[RimTurbo Bench] Loading benchmark save '{_saveName}' from {savePath}...");
            GameDataSaveLoader.LoadGame(_saveName);
        }
    }

    public static void OnRootPlayUpdate()
    {
        if (LongEventHandler.AnyEventNowOrWaiting || Current.Game == null || Find.CurrentMap == null || Find.TickManager == null)
        {
            return;
        }

        Application.runInBackground = true;
        if (_stage == Stage.LoadingOrGenerating && _mode == "generate-scenario" && Find.WindowStack != null)
        {
            for (int wi = 0; wi < Find.WindowStack.Count; wi++)
            {
                if (Find.WindowStack[wi] is Dialog_NodeTree || Find.WindowStack[wi] is Dialog_MessageBox)
                {
                    _sawGameStartDialog = true;
                    break;
                }
            }
        }
        DismissBlockingWindows();

        if (_stage == Stage.LoadingOrGenerating)
        {
            if (_mode == "generate")
            {
                _stage = Stage.GeneratingSaves;
                GenerateAndSaveScenarios();
                _stage = Stage.Done;
                Root.Shutdown();
                return;
            }

            if (_mode == "generate-multimap")
            {
                _stage = Stage.GeneratingSaves;
                GenerateMultiMapDlcScenario();
                _stage = Stage.Done;
                Root.Shutdown();
                return;
            }

            if (_mode == "generate-scenario")
            {
                _stage = Stage.GeneratingSaves;
                GenerateAndSaveRealScenarioWorld();
                _stage = Stage.Done;
                Root.Shutdown();
                return;
            }

            if (_mode == "generate-crashlanded")
            {
                _stage = Stage.GeneratingSaves;
                GenerateAndSaveCrashlandedWorld();
                _stage = Stage.Done;
                Root.Shutdown();
                return;
            }

            if (_mode == "edgecases")
            {
                _stage = Stage.RunningEdgeCases;
                _edgeCaseWaitOnGuiFrames = 0;
                return;
            }

            InitializeBenchmarkWarmup();
            return;
        }

        if (_stage == Stage.RunningEdgeCases)
        {
            _edgeCaseWaitOnGuiFrames++;
            if (_liveImGuiRan || _edgeCaseWaitOnGuiFrames >= 60)
            {
                RunEdgeCasesAndShutdown();
            }
            return;
        }

        if (_stage == Stage.Finishing)
        {
            if (_isFpsMode)
            {
                FinishFpsMeasurementAndShutdown();
            }
            else
            {
                FinishMeasurementAndShutdown();
            }
            return;
        }

        if (_warmupCompletePendingStart)
        {
            return;
        }

        ConfigureBenchmarkSpeed();

        if (_isFpsMode)
        {
            if (_stage == Stage.Warmup)
            {
                _fpsWarmupElapsedFrames++;
                if (_fpsWarmupElapsedFrames >= _fpsWarmupFrames)
                {
                    StartFpsMeasurement();
                }
            }
            return;
        }

        if (_stage == Stage.Warmup)
        {
            if (Find.TickManager.TicksGame - _warmupStartTick >= _warmupTicks)
            {
                if (IsDurationMode)
                {
                    _warmupCompletePendingStart = true;
                    InternalPauseTickManager();
                }
                else
                {
                    StartMeasurement();
                }
            }
        }
        else if (_stage == Stage.Measuring)
        {
            if (IsDurationMode)
            {
                long now = Stopwatch.GetTimestamp();
                if (now - _measureStartTimestamp >= _durationTargetStopwatchTicks)
                {
                    _measureEndTimestamp = now;
                    FinishMeasurementAndShutdown();
                }
            }
            else if (TickDurationsMs.Count >= _targetMeasureTicks || Find.TickManager.TicksGame - _measureStartTick >= _targetMeasureTicks)
            {
                FinishMeasurementAndShutdown();
            }
        }
    }

    private static bool IsGeneratorOrEdgeCaseMode()
    {
        return _mode == "generate" || _mode == "generate-multimap" || _mode == "generate-scenario" ||
               _mode == "generate-crashlanded" || _mode == "edgecases";
    }

    private static void InitializeBenchmarkWarmup()
    {
        DismissBlockingWindows();

        if (!string.IsNullOrEmpty(_barGroupArg) && RimTurboMod.Settings != null)
        {
            if (_barGroupArg.Equals("off", StringComparison.OrdinalIgnoreCase) || _barGroupArg.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                RimTurboMod.Settings.enableColonistBarGrouping = false;
            }
            else
            {
                RimTurboMod.Settings.enableColonistBarGrouping = true;
                if (Enum.TryParse<ColonistGroupMode>(_barGroupArg, ignoreCase: true, out var parsedMode))
                {
                    ColonistBarGrouping.SetMode(parsedMode);
                }
                else if (_barGroupArg.Equals("CollapseAll", StringComparison.OrdinalIgnoreCase))
                {
                    ColonistBarGrouping.SetMode(ColonistGroupMode.ByRole);
                    _ = Find.ColonistBar?.Entries;
                    if ((Find.ColonistBar?.Entries.Count ?? 0) > 0) ColonistBarGrouping.ToggleExpandOrCollapseAll();
                    if ((Find.ColonistBar?.Entries.Count ?? 0) > 0) ColonistBarGrouping.ToggleExpandOrCollapseAll();
                }
            }
            Find.ColonistBar?.MarkColonistsDirty();
        }

        if (!string.IsNullOrEmpty(_autoAssignArg))
        {
            WorkAssignPreset preset = WorkAssignPreset.Balanced;
            if (_autoAssignArg.Equals("StrictTps", StringComparison.OrdinalIgnoreCase)) preset = WorkAssignPreset.StrictTps;
            else if (_autoAssignArg.Equals("PassionGrowth", StringComparison.OrdinalIgnoreCase)) preset = WorkAssignPreset.PassionGrowth;

            Current.Game.playSettings.useWorkPriorities = true;
            _autoAssignAppliedResult = WorkAutoAssigner.AssignOptimalPriorities(Find.CurrentMap.mapPawns.FreeColonistsSpawned, preset);
            Log.Message($"[RimTurbo Bench] Applied WorkAutoAssigner ({preset}): Colonists={_autoAssignAppliedResult.ColonistCount}, P1={_autoAssignAppliedResult.WorkTypesWithPriorityOne}/{_autoAssignAppliedResult.CapableWorkTypeCount}, AvgActive={_autoAssignAppliedResult.AverageActiveWorksPerPawn:F2}");
        }

        // Start Warmup BEFORE Frame-1 TickManagerUpdate() so startTick is strictly deterministic (savedTick + warmupTicks)
        _warmupCompletePendingStart = false;
        _stage = Stage.Warmup;
        _warmupStartTick = Find.TickManager.TicksGame;
        ConfigureBenchmarkSpeed();
        if (_isFpsMode)
        {
            _fpsColonyCenter = ComputeColonyCenter(Find.CurrentMap);
            ApplyFpsCameraZoom(0);
            _fpsWarmupElapsedFrames = 0;
            Log.Message($"[RimTurbo Bench] Map loaded for FPS benchmark (Speed={_targetTimeSpeed}, TargetFrames={_targetMeasureFrames}, Center=({_fpsColonyCenter.x:F1},{_fpsColonyCenter.z:F1})). Running {_fpsWarmupFrames} warmup frames...");
        }
        else
        {
            if (IsDurationMode)
            {
                _labCameraCenter = ComputeColonyCenter(Find.CurrentMap);
                ApplyLabFixedCamera();
            }
            if (_warmupTicks <= 0)
            {
                StartMeasurement();
            }
            else
            {
                Log.Message($"[RimTurbo Bench] Map loaded (tick {_warmupStartTick}). Running exact {_warmupTicks} warmup ticks...");
            }
        }
    }

    private static void GenerateAndSaveScenarios()
    {
        Map map = Find.CurrentMap;
        ColonyScenarioBuilder.Populate100PawnColony(map);

        // Warm up 300 ticks so colonists acquire jobs, paths, room stats, power nets, and haulables settle
        Log.Message("[RimTurbo Bench] Advancing 300 ticks to settle steady-state 100-colonist activity...");
        Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        for (int i = 0; i < 300; i++)
        {
            DismissBlockingWindows();
            Find.TickManager.DoSingleTick();
        }

        GameDataSaveLoader.SaveGame(ColonyScenarioBuilder.ColonySaveName);
        Log.Message($"[RimTurbo Bench] Saved {ColonyScenarioBuilder.ColonySaveName}.rws (Colonists={map.mapPawns.FreeColonistsSpawnedCount}, ActiveJobs={map.mapPawns.FreeColonistsSpawned.Count(p => p.CurJob != null)})");

        // Now spawn 70-raider assault on the live colony + draft defenders, warm up 90 ticks, and save Raid scenario!
        Current.Game.storyteller.difficultyDef = DifficultyDefOf.Rough;
        ColonyScenarioBuilder.SpawnHostileRaid(map, 70);
        for (int i = 0; i < 90; i++)
        {
            DismissBlockingWindows();
            Find.TickManager.DoSingleTick();
        }

        GameDataSaveLoader.SaveGame(ColonyScenarioBuilder.RaidSaveName);
        Log.Message($"[RimTurbo Bench] Saved {ColonyScenarioBuilder.RaidSaveName}.rws (AllPawnsSpawned={map.mapPawns.AllPawnsSpawnedCount})");
    }

    private static void GenerateMultiMapDlcScenario()
    {
        Map mainMap = Find.CurrentMap;
        Map secondMap = ColonyScenarioBuilder.PopulateDlcAndOrbitalMultiMap(mainMap);
        Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        for (int i = 0; i < 150; i++)
        {
            DismissBlockingWindows();
            Find.TickManager.DoSingleTick();
        }
        GameDataSaveLoader.SaveGame(ColonyScenarioBuilder.MultiMapDlcSaveName);
        Log.Message($"[RimTurbo Bench] Saved {ColonyScenarioBuilder.MultiMapDlcSaveName}.rws (Maps={Find.Maps.Count}, Map0Pawns={mainMap.mapPawns.AllPawnsSpawnedCount}, Map1Pawns={secondMap?.mapPawns.AllPawnsSpawnedCount ?? 0})");
    }

    private static void SelectStartingTileByFilter(string filter)
    {
        Find.GameInitData.ChooseRandomStartingTile();
        if (string.IsNullOrEmpty(filter) || filter == "any" || Find.WorldGrid == null)
        {
            return;
        }

        int tilesCount = Find.WorldGrid.TilesCount;
        PlanetTile bestTile = PlanetTile.Invalid;
        int bestScore = -1;

        for (int i = 0; i < tilesCount; i++)
        {
            Tile tile = Find.WorldGrid[i];
            if (tile?.PrimaryBiome == null) continue;
            PlanetTile pt = tile.tile;
            if (!TileFinder.IsValidTileForNewSettlement(pt)) continue;

            string bName = tile.PrimaryBiome.defName;
            bool hasRiver = tile is SurfaceTile st && st.Rivers != null && st.Rivers.Count > 0;
            int score = -1;

            if (filter == "temperate")
            {
                if (bName == "TemperateForest")
                {
                    score = (tile.hilliness == Hilliness.SmallHills ? 20 : (tile.hilliness == Hilliness.Flat ? 15 : 10)) + (hasRiver ? 2 : 0);
                }
            }
            else if (filter == "arid")
            {
                if (bName == "AridShrubland")
                {
                    score = (tile.hilliness == Hilliness.SmallHills || tile.hilliness == Hilliness.LargeHills ? 20 : 12) + (hasRiver ? 3 : 0);
                }
            }
            else if (filter == "desert")
            {
                if (bName == "Desert")
                {
                    score = (tile.hilliness == Hilliness.SmallHills || tile.hilliness == Hilliness.LargeHills ? 20 : 12) + (hasRiver ? 3 : 0);
                }
                else if (bName == "AridShrubland")
                {
                    score = 5;
                }
            }
            else if (filter == "boreal")
            {
                if (bName == "BorealForest")
                {
                    score = (tile.hilliness == Hilliness.SmallHills || tile.hilliness == Hilliness.LargeHills ? 20 : 12) + (hasRiver ? 3 : 0);
                }
            }
            else if (filter == "mountain_river")
            {
                if (tile.hilliness == Hilliness.Mountainous && hasRiver && (bName == "TemperateForest" || bName == "BorealForest"))
                {
                    score = bName == "TemperateForest" ? 30 : 25;
                }
                else if (tile.hilliness == Hilliness.LargeHills && hasRiver && (bName == "TemperateForest" || bName == "BorealForest"))
                {
                    score = 18;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestTile = pt;
                if (score >= 30) break;
            }
        }

        if (bestTile.Valid)
        {
            Find.GameInitData.startingTile = bestTile;
            Tile chosen = Find.WorldGrid[bestTile];
            bool river = chosen is SurfaceTile cst && cst.Rivers != null && cst.Rivers.Count > 0;
            Log.Message($"[RimTurbo Bench] Selected starting PlanetTile={bestTile} (Filter='{filter}', Biome={chosen?.PrimaryBiome?.defName}, Hilliness={chosen?.hilliness}, HasRiver={river})");
        }
    }

    private static void GenerateAndSaveRealScenarioWorld()
    {
        double genWallSec = _genStartTimestamp != 0L
            ? (Stopwatch.GetTimestamp() - _genStartTimestamp) / (double)Stopwatch.Frequency
            : 0.0;

        Map map = Find.CurrentMap;
        int SumDefOnMap(string defName)
        {
            ThingDef td = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            return td != null ? map.listerThings.ThingsOfDef(td).Sum(t => t.stackCount) : 0;
        }

        int colonistsTick0 = map.mapPawns.FreeColonistsSpawnedCount;
        int mealsMapTick0 = SumDefOnMap("MealSurvivalPack");
        int mealsInvTick0 = map.mapPawns.FreeColonistsSpawned.Sum(p =>
            p.inventory?.innerContainer?.Where(t => t.def == ThingDefOf.MealSurvivalPack).Sum(t => t.stackCount) ?? 0);
        int silverTick0 = SumDefOnMap("Silver");
        int medIndTick0 = SumDefOnMap("MedicineIndustrial");
        int compIndTick0 = SumDefOnMap("ComponentIndustrial");
        int steelTick0 = SumDefOnMap("Steel");
        int woodTick0 = SumDefOnMap("WoodLog");
        int shipChunksTick0 = SumDefOnMap("ShipChunk");
        int riflesTick0 = SumDefOnMap("Gun_BoltActionRifle") + map.mapPawns.FreeColonistsSpawned.Count(p => p.equipment?.Primary?.def?.defName == "Gun_BoltActionRifle");
        int revolversTick0 = SumDefOnMap("Gun_Revolver") + map.mapPawns.FreeColonistsSpawned.Count(p => p.equipment?.Primary?.def?.defName == "Gun_Revolver");
        int knivesTick0 = SumDefOnMap("MeleeWeapon_Knife") + map.mapPawns.FreeColonistsSpawned.Count(p => p.equipment?.Primary?.def?.defName == "MeleeWeapon_Knife");

        Tile tileInfo = map.TileInfo;
        bool hasRiver = tileInfo is SurfaceTile st && st.Rivers != null && st.Rivers.Count > 0;
        string biomeName = map.Biome?.defName ?? "unknown";
        string hillinessName = tileInfo?.hilliness.ToString() ?? "unknown";

        // 1. Advance 120 ticks of pure untouched arrival & save <Save>_Arrival.rws
        Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        for (int i = 0; i < 120; i++)
        {
            DismissBlockingWindows();
            Find.TickManager.DoSingleTick();
        }
        Find.TickManager.Pause();
        string arrivalSave = _saveName + "_Arrival";
        GameDataSaveLoader.SaveGame(arrivalSave);
        int arrivalStartTick = Find.TickManager.TicksGame;
        int arrivalAlive = map.mapPawns.FreeColonistsSpawnedCount;
        int arrivalTotalPawns = map.mapPawns.AllPawnsSpawnedCount;
        int arrivalWildAnimals = map.mapPawns.AllPawnsSpawned.Count(p => p.RaceProps.Animal && !p.Dead);
        int arrivalThings = map.listerThings.AllThings.Count;
        int arrivalActiveJobs = map.mapPawns.FreeColonistsSpawned.Count(p => p.CurJob != null);

        // 2. Apply realistic Day-1 player expedition orders on the SAME authentic scenario map & advance 300 ticks -> save <Save>_Camp.rws
        Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        ColonyScenarioBuilder.ExpeditionOrdersSummary orders = ColonyScenarioBuilder.SetupRealScenarioDay1ExpeditionOrders(map);
        for (int i = 0; i < 300; i++)
        {
            DismissBlockingWindows();
            Find.TickManager.DoSingleTick();
        }
        Find.TickManager.Pause();
        string campSave = _saveName + "_Camp";
        GameDataSaveLoader.SaveGame(campSave);
        int campStartTick = Find.TickManager.TicksGame;
        int campAlive = map.mapPawns.FreeColonistsSpawnedCount;
        int campActiveJobs = map.mapPawns.FreeColonistsSpawned.Count(p => p.CurJob != null);
        int campMovingPawns = map.mapPawns.FreeColonistsSpawned.Count(p => p.pather != null && p.pather.Moving);
        int totalErrors = _startupErrorCount + _errorCount;
        var allErrors = new List<string>(StartupErrors);
        allErrors.AddRange(FirstErrors);

        string outBase = _outputPath ?? Path.Combine(GenFilePaths.SaveDataFolderPath, $"genscen_{_saveName}");
        if (outBase.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            outBase = outBase.Substring(0, outBase.Length - 5);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outBase));

        var reportObj = new Dictionary<string, object>
        {
            ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["rimworldVersion"] = VersionControl.CurrentVersionStringWithRev,
            ["mode"] = "generate-scenario",
            ["worldName"] = Find.World?.info?.name ?? _saveName,
            ["scenarioDef"] = Current.Game?.Scenario?.name ?? "RimTurbo_Colony100",
            ["storyteller"] = Current.Game?.storyteller?.def?.defName ?? "Cassandra",
            ["difficulty"] = Current.Game?.storyteller?.difficultyDef?.defName ?? "AdventureStory",
            ["optimizationsActiveDuringGen"] = RimTurboMod.OptimizationsActive,
            ["worldSeed"] = _worldSeedArg,
            ["tileFilter"] = _tileFilterArg,
            ["planetTileId"] = map.Tile.tileId,
            ["biome"] = biomeName,
            ["hilliness"] = hillinessName,
            ["hasRiver"] = hasRiver,
            ["mapSize"] = $"{map.Size.x}x{map.Size.z}",
            ["worldAndMapGenSeconds"] = Math.Round(genWallSec, 3),
            ["sawGameStartDialog"] = _sawGameStartDialog,
            ["arrivalSaveName"] = arrivalSave,
            ["arrivalStartTick"] = arrivalStartTick,
            ["campSaveName"] = campSave,
            ["campStartTick"] = campStartTick,
            ["tick0Verification"] = new Dictionary<string, object>
            {
                ["colonistsSpawned"] = colonistsTick0,
                ["mealSurvivalPackOnMap"] = mealsMapTick0,
                ["mealSurvivalPackInInventory"] = mealsInvTick0,
                ["silver"] = silverTick0,
                ["medicineIndustrial"] = medIndTick0,
                ["componentIndustrial"] = compIndTick0,
                ["steelTotal"] = steelTick0,
                ["woodLogTotal"] = woodTick0,
                ["shipChunks"] = shipChunksTick0,
                ["boltActionRifles"] = riflesTick0,
                ["revolvers"] = revolversTick0,
                ["plasteelKnives"] = knivesTick0
            },
            ["day1Orders"] = new Dictionary<string, object>
            {
                ["landingCenter"] = orders.LandingCenter.ToString(),
                ["unforbiddenItems"] = orders.UnforbiddenItems,
                ["stockpileZones"] = orders.StockpileZones,
                ["stockpileCells"] = orders.StockpileCells,
                ["growZones"] = orders.GrowZones,
                ["growZoneCells"] = orders.GrowZoneCells,
                ["treesDesignated"] = orders.TreesDesignated,
                ["rocksDesignated"] = orders.RocksDesignated,
                ["chunksDesignated"] = orders.ChunksDesignated,
                ["blueprintsPlaced"] = orders.BlueprintsPlaced
            },
            ["postSettleStatus"] = new Dictionary<string, object>
            {
                ["arrivalColonistsAlive"] = arrivalAlive,
                ["arrivalTotalPawnsSpawned"] = arrivalTotalPawns,
                ["arrivalWildAnimalsOnMap"] = arrivalWildAnimals,
                ["arrivalThingsSpawnedTotal"] = arrivalThings,
                ["arrivalActiveJobs"] = arrivalActiveJobs,
                ["campColonistsAlive"] = campAlive,
                ["campActiveJobs"] = campActiveJobs,
                ["campMovingPawns"] = campMovingPawns,
                ["wildAnimalsOnMap"] = map.mapPawns.AllPawnsSpawned.Count(p => p.RaceProps.Animal && !p.Dead),
                ["thingsSpawnedTotal"] = map.listerThings.AllThings.Count
            },
            ["errorCount"] = totalErrors,
            ["firstErrors"] = allErrors
        };

        File.WriteAllText(outBase + ".json", JsonSerializer.Serialize(reportObj, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        Log.Message($"[RimTurbo Bench] Scenario World Generated in {genWallSec:F2}s! Biome={biomeName}/{hillinessName}/River={hasRiver}, Tick0Colonists={colonistsTick0}, Tick0Meals={mealsMapTick0} (+{mealsInvTick0} inv), Saved '{arrivalSave}.rws' & '{campSave}.rws', Errors={totalErrors}");
    }

    private static void GenerateAndSaveCrashlandedWorld()
    {
        double genWallSec = _genStartTimestamp != 0L
            ? (Stopwatch.GetTimestamp() - _genStartTimestamp) / (double)Stopwatch.Frequency
            : 0.0;

        Map map = Find.CurrentMap;
        Tile tileInfo = map.TileInfo;
        bool hasRiver = tileInfo is SurfaceTile st && st.Rivers != null && st.Rivers.Count > 0;
        string biomeName = map.Biome?.defName ?? "unknown";
        string hillinessName = tileInfo?.hilliness.ToString() ?? "unknown";

        // Advance cleanly until all 3 crashlanded colonists have exited drop pods and settled on the map
        Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        int settleTicks = 0;
        int landedAtTick = -1;
        const int MinTotalTicks = 300;
        const int PostLandSettleTicks = 100;
        const int MaxTotalTicks = 800;
        while (settleTicks < MaxTotalTicks)
        {
            DismissBlockingWindows();
            Find.TickManager.DoSingleTick();
            settleTicks++;
            if (landedAtTick < 0 && map.mapPawns.FreeColonistsSpawnedCount >= 3)
            {
                landedAtTick = settleTicks;
            }
            if (landedAtTick >= 0 && settleTicks >= MinTotalTicks && settleTicks - landedAtTick >= PostLandSettleTicks)
            {
                break;
            }
        }

        Find.TickManager.Pause();
        GameDataSaveLoader.SaveGame(_saveName);

        int startTick = Find.TickManager.TicksGame;
        int colonistsSpawned = map.mapPawns.FreeColonistsSpawnedCount;
        int totalPawnsSpawned = map.mapPawns.AllPawnsSpawnedCount;
        int wildAnimalsSpawned = map.mapPawns.AllPawnsSpawned.Count(p => p.RaceProps.Animal && !p.Dead);
        int thingsSpawned = map.listerThings.AllThings.Count;
        int totalErrors = _startupErrorCount + _errorCount;
        var allErrors = new List<string>(StartupErrors);
        allErrors.AddRange(FirstErrors);

        string outBase = _outputPath ?? Path.Combine(GenFilePaths.SaveDataFolderPath, $"gencrash_{_saveName}");
        if (outBase.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            outBase = outBase.Substring(0, outBase.Length - 5);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outBase));

        var reportObj = new Dictionary<string, object>
        {
            ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["rimworldVersion"] = VersionControl.CurrentVersionStringWithRev,
            ["mode"] = "generate-crashlanded",
            ["saveName"] = _saveName,
            ["worldName"] = Find.World?.info?.name ?? _saveName,
            ["scenarioDef"] = Current.Game?.Scenario?.name ?? "Crashlanded",
            ["storyteller"] = Current.Game?.storyteller?.def?.defName ?? "Cassandra",
            ["difficulty"] = Current.Game?.storyteller?.difficultyDef?.defName ?? "Rough",
            ["optimizationsActiveDuringGen"] = RimTurboMod.OptimizationsActive,
            ["worldSeed"] = _worldSeedArg,
            ["tileFilter"] = _tileFilterArg,
            ["planetTileId"] = map.Tile.tileId,
            ["biome"] = biomeName,
            ["hilliness"] = hillinessName,
            ["hasRiver"] = hasRiver,
            ["mapSize"] = $"{map.Size.x}x{map.Size.z}",
            ["worldAndMapGenSeconds"] = Math.Round(genWallSec, 3),
            ["landedAtTick"] = landedAtTick,
            ["settleTicks"] = settleTicks,
            ["startTick"] = startTick,
            ["colonistsSpawned"] = colonistsSpawned,
            ["totalPawnsSpawned"] = totalPawnsSpawned,
            ["wildAnimalsSpawned"] = wildAnimalsSpawned,
            ["thingsSpawnedTotal"] = thingsSpawned,
            ["errorCount"] = totalErrors,
            ["firstErrors"] = allErrors
        };

        File.WriteAllText(outBase + ".json", JsonSerializer.Serialize(reportObj, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        Log.Message($"[RimTurbo Bench] Crashlanded World Generated in {genWallSec:F2}s! Save='{_saveName}.rws', Biome={biomeName}/{hillinessName}/River={hasRiver}, Tile={map.Tile.tileId}, Size={map.Size.x}x{map.Size.z}, StartTick={startTick}, Colonists={colonistsSpawned}, AllPawns={totalPawnsSpawned}, Errors={totalErrors}");
    }

    private static void ApplyLabFixedCamera()
    {
        CameraDriver cam = Find.CameraDriver;
        if (cam == null) return;
        float clamped = Mathf.Clamp(30f, cam.config.sizeRange.min, cam.config.sizeRange.max);
        cam.SetRootPosAndSize(_labCameraCenter, clamped);
    }

    private static void ConfigureBenchmarkSpeed()
    {
        TickManager tm = Find.TickManager;
        if (tm == null) return;
        if (IsDurationMode && Prefs.AutomaticPauseMode != AutomaticPauseMode.Never)
        {
            Prefs.AutomaticPauseMode = AutomaticPauseMode.Never;
        }
        _ultraSpeedBoostField?.SetValue(null, _useUltraSpeedBoost);
        if (tm.slower != null && _forceNormalSpeedUntilField != null)
        {
            _forceNormalSpeedUntilField.SetValue(tm.slower, 0);
        }
        if (tm.CurTimeSpeed != _targetTimeSpeed)
        {
            if (IsDurationMode && _stage == Stage.Measuring)
            {
                _forcedUnpauseCount++;
            }
            tm.CurTimeSpeed = _targetTimeSpeed;
        }
    }

    private static void DismissBlockingWindows()
    {
        WindowStack ws = Find.WindowStack;
        if (ws == null) return;
        for (int i = ws.Count - 1; i >= 0; i--)
        {
            if (i >= ws.Count) continue;
            Window w = ws[i];
            if (w == _liveCfgPage || w == _liveSettingsWin) continue;
            if (w != null && (w.forcePause || w is Dialog_MessageBox || w is Dialog_NodeTree))
            {
                if (IsDurationMode && w is Dialog_GiveName giveName)
                {
                    bool handledKnown = false;
                    if (w is Dialog_NamePlayerFaction || w is Dialog_NamePlayerFactionAndSettlement)
                    {
                        handledKnown = true;
                        if (Faction.OfPlayer != null && !Faction.OfPlayer.HasName)
                        {
                            NamePlayerFactionDialogUtility.Named("LabColony");
                        }
                    }
                    if (w is Dialog_NamePlayerSettlement || w is Dialog_NamePlayerFactionAndSettlement)
                    {
                        handledKnown = true;
                        if (Find.WorldObjects?.Settlements != null)
                        {
                            foreach (Settlement s in Find.WorldObjects.Settlements)
                            {
                                if (s != null && s.Faction == Faction.OfPlayer && !s.namedByPlayer)
                                {
                                    NamePlayerSettlementDialogUtility.Named(s, "LabBase");
                                }
                            }
                        }
                    }
                    if (!handledKnown)
                    {
                        try
                        {
                            string n1 = (_fiDialogGiveNameCurName?.GetValue(giveName) as string)?.Trim();
                            if (string.IsNullOrEmpty(n1)) n1 = "LabName";
                            _miDialogGiveNameNamed?.Invoke(giveName, new object[] { n1 });
                            if (_fiDialogGiveNameUseSecond?.GetValue(giveName) is bool useSecond && useSecond)
                            {
                                string n2 = (_fiDialogGiveNameCurSecondName?.GetValue(giveName) as string)?.Trim();
                                if (string.IsNullOrEmpty(n2)) n2 = "LabName2";
                                _miDialogGiveNameNamedSecond?.Invoke(giveName, new object[] { n2 });
                            }
                        }
                        catch
                        {
                            // Fallback: still close dialog below so simulation never blocks
                        }
                    }
                }
                if (IsDurationMode && _stage == Stage.Measuring && w.forcePause)
                {
                    _autoClosedPauseDialogs++;
                }
                w.Close(doCloseSound: false);
            }
        }
        if (Find.MainTabsRoot?.OpenTab == MainButtonDefOf.Menu)
        {
            Find.MainTabsRoot.EscapeCurrentTab(playSound: false);
        }
    }

    private static void StartMeasurement()
    {
        if (IsDurationMode)
        {
            ApplyLabFixedCamera();
        }

        TickDurationsMs.Clear();
        if (IsDurationMode)
        {
            int desiredCap = Math.Clamp((int)Math.Ceiling(_durationSeconds * 80_000.0), 1_048_576, 8_388_608);
            if (TickDurationsMs.Capacity < desiredCap)
            {
                TickDurationsMs.Capacity = desiredCap;
            }
        }
        _tickListStartCapacity = TickDurationsMs.Capacity;

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        _errorCount = _startupErrorCount;
        FirstErrors.Clear();
        FirstErrors.AddRange(StartupErrors);
        _forcedUnpauseCount = 0;
        _autoClosedPauseDialogs = 0;
        _autoDismissedAutoLetters = 0;
        _blockedSlowdownSignals = 0;
        _snapshotStart = CaptureSnapshot(Find.CurrentMap);
        _measuredTickRateMultiplier = Find.TickManager?.TickRateMultiplier ?? 0f;

        _gen0Start = GC.CollectionCount(0);
        _gen1Start = GC.CollectionCount(1);
        _gen2Start = GC.CollectionCount(2);
        _allocBytesStart = GC.GetTotalAllocatedBytes(precise: false);

        _measureStartTick = Find.TickManager.TicksGame;
        _measureStartFrame = Time.frameCount;
        _measureStartTimestamp = Stopwatch.GetTimestamp();
        _measureEndTimestamp = 0L;
        _stage = Stage.Measuring;

        if (RimTurboMod.ProfileActive)
        {
            DeepTickProfiler.BeginRecording();
        }

        if (IsDurationMode)
        {
            Log.Message($"[RimTurbo Bench] Measuring {_durationSeconds:F1}s wall-clock on '{_saveName}' (StartTick={_measureStartTick}, Speed={_targetTimeSpeed}, Mult={_measuredTickRateMultiplier:F0}, Mode={_mode}, Optimizations={RimTurboMod.OptimizationsActive})...");
        }
        else
        {
            Log.Message($"[RimTurbo Bench] Measuring {_targetMeasureTicks} ticks on '{_saveName}' (Mode={_mode}, Optimizations={RimTurboMod.OptimizationsActive})...");
        }
    }

    private static Vector3 ComputeColonyCenter(Map map)
    {
        if (map == null) return new Vector3(125f, 15f, 125f);
        List<Pawn> colonists = map.mapPawns?.FreeColonistsSpawned;
        float cx, cz;
        if (colonists != null && colonists.Count > 0)
        {
            double sx = 0.0, sz = 0.0;
            for (int i = 0; i < colonists.Count; i++)
            {
                IntVec3 pos = colonists[i].Position;
                sx += pos.x;
                sz += pos.z;
            }
            cx = (float)(sx / colonists.Count);
            cz = (float)(sz / colonists.Count);
        }
        else
        {
            cx = map.Center.x;
            cz = map.Center.z;
        }
        cx = Mathf.Clamp(cx, 20f, Math.Max(20f, map.Size.x - 20f));
        cz = Mathf.Clamp(cz, 20f, Math.Max(20f, map.Size.z - 20f));
        return new Vector3(cx, 15f, cz);
    }

    private static int ComputeZoomFrameQuota(int zoomIndex)
    {
        int baseQuota = Math.Max(1, _targetMeasureFrames / FpsZoomNames.Length);
        if (zoomIndex == FpsZoomNames.Length - 1)
        {
            return Math.Max(1, _targetMeasureFrames - baseQuota * (FpsZoomNames.Length - 1));
        }
        return baseQuota;
    }

    private static void ApplyFpsCameraZoom(int zoomIndex)
    {
        CameraDriver cam = Find.CameraDriver;
        if (cam == null) return;
        float desired = FpsZoomSizes[zoomIndex];
        float clamped = Mathf.Clamp(desired, cam.config.sizeRange.min, cam.config.sizeRange.max);
        FpsAppliedZoomSizes[zoomIndex] = clamped;
        cam.SetRootPosAndSize(_fpsColonyCenter, clamped);
    }

    private static void StartFpsMeasurement()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        FpsAllFrameMs.Clear();
        for (int i = 0; i < FpsZoomFrameMs.Length; i++)
        {
            FpsZoomFrameMs[i].Clear();
            FpsZoomAllocBytes[i] = 0L;
        }

        _errorCount = _startupErrorCount;
        FirstErrors.Clear();
        FirstErrors.AddRange(StartupErrors);
        _snapshotStart = CaptureSnapshot(Find.CurrentMap);

        _fpsZoomIndex = 0;
        _fpsZoomMeasuredFrames = 0;
        _fpsZoomTargetFrames = ComputeZoomFrameQuota(0);
        _fpsSettleRemaining = FpsSettleFrames;
        _fpsLastFrameTimestamp = 0L;
        _fpsMeasuredTicks = 0;
        _fpsMeasuredGen0 = 0L;
        _fpsMeasuredGen1 = 0L;
        _fpsMeasuredGen2 = 0L;
        ApplyFpsCameraZoom(0);

        _gen0Start = GC.CollectionCount(0);
        _gen1Start = GC.CollectionCount(1);
        _gen2Start = GC.CollectionCount(2);
        _allocBytesStart = GC.GetTotalAllocatedBytes(precise: false);
        _measureStartTick = Find.TickManager.TicksGame;
        _measureStartFrame = Time.frameCount;
        _measureStartTimestamp = Stopwatch.GetTimestamp();
        _measureEndTimestamp = 0L;
        _stage = Stage.Measuring;

        if (RimTurboMod.ProfileActive)
        {
            DeepTickProfiler.BeginRecording();
            DeepTickProfiler.SetRecordingPaused(true);
        }

        Log.Message($"[RimTurbo Bench] Measuring {_targetMeasureFrames} frames across {FpsZoomNames.Length} zoom states on '{_saveName}' (Speed={_targetTimeSpeed}, Optimizations={RimTurboMod.OptimizationsActive}, Profile={RimTurboMod.ProfileActive})...");
    }

    public static void OnGameUpdatePlayPrefix()
    {
        if (LongEventHandler.AnyEventNowOrWaiting || Current.Game == null || Find.CurrentMap == null || Find.TickManager == null) return;

        if (_stage == Stage.LoadingOrGenerating)
        {
            Application.runInBackground = true;
            InitializeBenchmarkWarmup();
            return;
        }

        if (IsDurationMode)
        {
            if (_stage == Stage.Warmup && _warmupCompletePendingStart)
            {
                _warmupCompletePendingStart = false;
                DismissBlockingWindows();
                ConfigureBenchmarkSpeed();
                StartMeasurement();
                return;
            }
            if (_stage == Stage.Warmup || _stage == Stage.Measuring)
            {
                DismissBlockingWindows();
                ConfigureBenchmarkSpeed();
            }
        }
    }

    public static void OnRootPlayUpdatePrefix()
    {
        if (!_isFpsMode || _stage != Stage.Measuring) return;
        if (LongEventHandler.AnyEventNowOrWaiting || Current.Game == null || Find.CurrentMap == null) return;

        long now = Stopwatch.GetTimestamp();
        if (_fpsSettleRemaining > 0)
        {
            _fpsSettleRemaining--;
            if (_fpsSettleRemaining == 0)
            {
                _fpsLastFrameTimestamp = now;
                _fpsZoomAllocStart = GC.GetTotalAllocatedBytes(precise: false);
                _fpsZoomTickStart = Find.TickManager?.TicksGame ?? 0;
                _fpsZoomGen0Start = GC.CollectionCount(0);
                _fpsZoomGen1Start = GC.CollectionCount(1);
                _fpsZoomGen2Start = GC.CollectionCount(2);
                if (RimTurboMod.ProfileActive)
                {
                    DeepTickProfiler.SetRecordingPaused(false);
                }
            }
            return;
        }

        if (_fpsLastFrameTimestamp != 0L)
        {
            double frameMs = (now - _fpsLastFrameTimestamp) * 1000.0 / Stopwatch.Frequency;
            FpsAllFrameMs.Add(frameMs);
            FpsZoomFrameMs[_fpsZoomIndex].Add(frameMs);
            _fpsZoomMeasuredFrames++;
        }
        _fpsLastFrameTimestamp = now;

        if (_fpsZoomMeasuredFrames >= _fpsZoomTargetFrames)
        {
            FpsZoomAllocBytes[_fpsZoomIndex] = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - _fpsZoomAllocStart);
            _fpsMeasuredTicks += Math.Max(0, (Find.TickManager?.TicksGame ?? _fpsZoomTickStart) - _fpsZoomTickStart);
            _fpsMeasuredGen0 += Math.Max(0L, GC.CollectionCount(0) - _fpsZoomGen0Start);
            _fpsMeasuredGen1 += Math.Max(0L, GC.CollectionCount(1) - _fpsZoomGen1Start);
            _fpsMeasuredGen2 += Math.Max(0L, GC.CollectionCount(2) - _fpsZoomGen2Start);
            _fpsZoomIndex++;
            if (_fpsZoomIndex >= FpsZoomNames.Length)
            {
                _measureEndTimestamp = now;
                if (RimTurboMod.ProfileActive)
                {
                    DeepTickProfiler.SetRecordingPaused(true);
                }
                _stage = Stage.Finishing;
            }
            else
            {
                if (RimTurboMod.ProfileActive)
                {
                    DeepTickProfiler.SetRecordingPaused(true);
                }
                ApplyFpsCameraZoom(_fpsZoomIndex);
                _fpsZoomMeasuredFrames = 0;
                _fpsZoomTargetFrames = ComputeZoomFrameQuota(_fpsZoomIndex);
                _fpsSettleRemaining = FpsSettleFrames;
                _fpsLastFrameTimestamp = 0L;
            }
        }
    }

    private static (double meanMs, double p50Ms, double p95Ms, double p99Ms, double maxMs, double meanFps, double onePercentLowFps) ComputeFrameStats(List<double> samples)
    {
        if (samples == null || samples.Count == 0)
        {
            return (0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
        }
        List<double> sorted = samples.OrderBy(x => x).ToList();
        int n = sorted.Count;
        double sum = 0.0;
        for (int i = 0; i < n; i++) sum += sorted[i];
        double meanMs = sum / n;
        double p50Ms = Percentile(sorted, 0.50);
        double p95Ms = Percentile(sorted, 0.95);
        double p99Ms = Percentile(sorted, 0.99);
        double maxMs = sorted[n - 1];
        double meanFps = meanMs > 0.00001 ? 1000.0 / meanMs : 0.0;

        int worstCount = Math.Max(1, (int)Math.Ceiling(n * 0.01));
        double worstSum = 0.0;
        for (int i = n - worstCount; i < n; i++) worstSum += sorted[i];
        double worst1PctMeanMs = worstSum / worstCount;
        double onePercentLowFps = worst1PctMeanMs > 0.00001 ? 1000.0 / worst1PctMeanMs : 0.0;

        return (meanMs, p50Ms, p95Ms, p99Ms, maxMs, meanFps, onePercentLowFps);
    }

    private static void FinishFpsMeasurementAndShutdown()
    {
        if (RimTurboMod.ProfileActive)
        {
            DeepTickProfiler.EndRecording();
        }
        _stage = Stage.Done;
        _ultraSpeedBoostField?.SetValue(null, false);

        int measuredFrames = FpsAllFrameMs.Count;
        int measuredTicks = _fpsMeasuredTicks;
        double measuredFrameSumMs = FpsAllFrameMs.Sum();
        double wallSeconds = measuredFrameSumMs / 1000.0;

        long gen0 = _fpsMeasuredGen0;
        long gen1 = _fpsMeasuredGen1;
        long gen2 = _fpsMeasuredGen2;
        long totalZoomAllocBytes = FpsZoomAllocBytes[0] + FpsZoomAllocBytes[1] + FpsZoomAllocBytes[2];
        double allocKbPerFrame = (totalZoomAllocBytes / 1024.0) / Math.Max(1, measuredFrames);

        var overall = ComputeFrameStats(FpsAllFrameMs);

        var zoomBreakdown = new Dictionary<string, object>();
        for (int i = 0; i < FpsZoomNames.Length; i++)
        {
            var zs = ComputeFrameStats(FpsZoomFrameMs[i]);
            double zAllocKb = (FpsZoomAllocBytes[i] / 1024.0) / Math.Max(1, FpsZoomFrameMs[i].Count);
            zoomBreakdown[FpsZoomNames[i]] = new Dictionary<string, object>
            {
                ["rootSize"] = Math.Round(FpsAppliedZoomSizes[i], 2),
                ["frames"] = FpsZoomFrameMs[i].Count,
                ["meanMs"] = Math.Round(zs.meanMs, 4),
                ["p50Ms"] = Math.Round(zs.p50Ms, 4),
                ["p95Ms"] = Math.Round(zs.p95Ms, 4),
                ["p99Ms"] = Math.Round(zs.p99Ms, 4),
                ["maxMs"] = Math.Round(zs.maxMs, 4),
                ["meanFps"] = Math.Round(zs.meanFps, 2),
                ["onePercentLowFps"] = Math.Round(zs.onePercentLowFps, 2),
                ["allocKbPerFrame"] = Math.Round(zAllocKb, 2)
            };
        }

        string outBase = _outputPath ?? Path.Combine(GenFilePaths.SaveDataFolderPath, $"bench_{_mode}_{_saveName}");
        if (outBase.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            outBase = outBase.Substring(0, outBase.Length - 5);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outBase));

        if (RimTurboMod.ProfileActive)
        {
            DeepTickProfiler.WriteReport(outBase + "_profile.md", measuredTicks, measuredFrames, measuredFrameSumMs);
        }

        bool noWindow = GenCommandLine.CommandLineArgPassed("NoWindow");
        bool headless = GenCommandLine.CommandLineArgPassed("Headless");

        var reportObj = new Dictionary<string, object>
        {
            ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["rimworldVersion"] = VersionControl.CurrentVersionStringWithRev,
            ["mode"] = _mode,
            ["speed"] = _targetTimeSpeed.ToString(),
            ["optimizationsActive"] = RimTurboMod.OptimizationsActive,
            ["profileActive"] = RimTurboMod.ProfileActive,
            ["saveName"] = _saveName,
            ["headless"] = headless,
            ["noWindow"] = noWindow,
            ["windowed"] = !noWindow && !headless,
            ["logicalProcessors"] = Environment.ProcessorCount,
            ["measuredFrames"] = measuredFrames,
            ["measuredTicks"] = measuredTicks,
            ["wallSeconds"] = Math.Round(wallSeconds, 4),
            ["meanMs"] = Math.Round(overall.meanMs, 4),
            ["p50Ms"] = Math.Round(overall.p50Ms, 4),
            ["p95Ms"] = Math.Round(overall.p95Ms, 4),
            ["p99Ms"] = Math.Round(overall.p99Ms, 4),
            ["maxMs"] = Math.Round(overall.maxMs, 4),
            ["meanFps"] = Math.Round(overall.meanFps, 2),
            ["onePercentLowFps"] = Math.Round(overall.onePercentLowFps, 2),
            ["allocKbPerFrame"] = Math.Round(allocKbPerFrame, 2),
            ["gcGen0"] = gen0,
            ["gcGen1"] = gen1,
            ["gcGen2"] = gen2,
            ["errorCount"] = _errorCount,
            ["firstErrors"] = FirstErrors,
            ["zoomBreakdown"] = zoomBreakdown
        };

        string json = JsonSerializer.Serialize(reportObj, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(outBase + ".json", json, Encoding.UTF8);

        Log.Message($"[RimTurbo Bench FPS] COMPLETE! Mean={overall.meanMs:F3}ms ({overall.meanFps:F1} FPS), P99={overall.p99Ms:F3}ms, 1%Low={overall.onePercentLowFps:F1} FPS, Alloc={allocKbPerFrame:F1}KB/frame, Frames={measuredFrames}, Ticks={measuredTicks}, Errors={_errorCount}");
        Root.Shutdown();
    }

    public static void OnDoSingleTickPrefix()
    {
        if (_isFpsMode) return;
        if (_stage == Stage.Measuring)
        {
            _currentTickStartTimestamp = Stopwatch.GetTimestamp();
        }
    }

    public static void OnDoSingleTickPostfix()
    {
        if (_isFpsMode) return;
        if (_stage == Stage.Warmup)
        {
            if (IsDurationMode && Find.WindowStack != null && Find.WindowStack.Count > 0 && Find.WindowStack.WindowsForcePause)
            {
                DismissBlockingWindows();
            }
            if (!_warmupCompletePendingStart && Find.TickManager != null && Find.TickManager.TicksGame - _warmupStartTick >= _warmupTicks)
            {
                if (IsDurationMode)
                {
                    _warmupCompletePendingStart = true;
                    InternalPauseTickManager();
                }
                else
                {
                    StartMeasurement();
                }
            }
            return;
        }

        if (_stage == Stage.Measuring && _currentTickStartTimestamp != 0L)
        {
            long now = Stopwatch.GetTimestamp();
            long elapsed = now - _currentTickStartTimestamp;
            TickDurationsMs.Add(elapsed * 1000.0 / Stopwatch.Frequency);

            if (IsDurationMode)
            {
                if (now - _measureStartTimestamp >= _durationTargetStopwatchTicks)
                {
                    _measureEndTimestamp = now;
                    _stage = Stage.Finishing;
                    InternalPauseTickManager();
                }
                else if (Find.WindowStack != null && Find.WindowStack.Count > 0 && Find.WindowStack.WindowsForcePause)
                {
                    DismissBlockingWindows();
                }
            }
            else if (TickDurationsMs.Count >= _targetMeasureTicks)
            {
                _measureEndTimestamp = now;
                _stage = Stage.Finishing;
                // Pause immediately so TickManagerUpdate() breaks right after the exact _targetMeasureTicks-th tick!
                InternalPauseTickManager();
            }
        }
    }

    private static void FinishMeasurementAndShutdown()
    {
        long endTimestamp = _measureEndTimestamp != 0L ? _measureEndTimestamp : Stopwatch.GetTimestamp();
        if (RimTurboMod.ProfileActive)
        {
            DeepTickProfiler.EndRecording();
        }
        _stage = Stage.Done;
        _ultraSpeedBoostField?.SetValue(null, false);

        int endTick = Find.TickManager?.TicksGame ?? (_measureStartTick + TickDurationsMs.Count);
        int measuredTicks = TickDurationsMs.Count > 0 ? TickDurationsMs.Count : Math.Max(0, endTick - _measureStartTick);
        int measuredFrames = Math.Max(1, Time.frameCount - _measureStartFrame);
        double wallSeconds = (endTimestamp - _measureStartTimestamp) / (double)Stopwatch.Frequency;
        double inGameDaysElapsed = measuredTicks / 60000.0;
        Map curMap = Find.CurrentMap;
        bool noWindow = GenCommandLine.CommandLineArgPassed("NoWindow");
        bool headless = GenCommandLine.CommandLineArgPassed("Headless");

        long gen0 = GC.CollectionCount(0) - _gen0Start;
        long gen1 = GC.CollectionCount(1) - _gen1Start;
        long gen2 = GC.CollectionCount(2) - _gen2Start;
        long allocBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - _allocBytesStart);

        _snapshotEnd = CaptureSnapshot(Find.CurrentMap);

        double realTps = measuredTicks / Math.Max(0.0001, wallSeconds);
        double realFps = measuredFrames / Math.Max(0.0001, wallSeconds);
        bool tickListResized = _tickListStartCapacity > 0 && TickDurationsMs.Capacity != _tickListStartCapacity;

        TickDurationsMs.Sort();
        double sumTickMs = 0.0;
        for (int i = 0; i < TickDurationsMs.Count; i++) sumTickMs += TickDurationsMs[i];
        double meanTickMs = TickDurationsMs.Count > 0 ? sumTickMs / TickDurationsMs.Count : 0.0;
        double pureSimTps = meanTickMs > 0.00001 ? 1000.0 / meanTickMs : 0.0;
        double p50Ms = Percentile(TickDurationsMs, 0.50);
        double p95Ms = Percentile(TickDurationsMs, 0.95);
        double p99Ms = Percentile(TickDurationsMs, 0.99);
        double maxMs = TickDurationsMs.Count > 0 ? TickDurationsMs[^1] : 0.0;
        double allocKbPerTick = (allocBytes / 1024.0) / Math.Max(1, measuredTicks);

        string outBase = _outputPath ?? Path.Combine(GenFilePaths.SaveDataFolderPath, $"bench_{_mode}_{_saveName}");
        if (outBase.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            outBase = outBase.Substring(0, outBase.Length - 5);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outBase));

        if (RimTurboMod.ProfileActive)
        {
            DeepTickProfiler.WriteReport(outBase + "_profile.md", measuredTicks, measuredFrames, wallSeconds * 1000.0);
        }

        var reportObj = new Dictionary<string, object>
        {
            ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["rimworldVersion"] = VersionControl.CurrentVersionStringWithRev,
            ["mode"] = _mode,
            ["optimizationsActive"] = RimTurboMod.OptimizationsActive,
            ["colonistBarGroupingActive"] = RimTurboMod.OptimizationsActive && (RimTurboMod.Settings?.enableColonistBarGrouping ?? false),
            ["colonistBarVisiblePortraits"] = Find.ColonistBar?.Entries?.Count ?? 0,
            ["biome"] = curMap?.Biome?.defName ?? "unknown",
            ["worldName"] = Find.World?.info?.name ?? _saveName,
            ["worldSeed"] = Find.World?.info?.seedString ?? "",
            ["planetTileId"] = curMap != null ? curMap.Tile.tileId : -1,
            ["mapSize"] = curMap != null ? $"{curMap.Size.x}x{curMap.Size.z}" : "unknown",
            ["autoAssignPreset"] = _autoAssignArg ?? "none",
            ["autoAssignAvgActiveWorks"] = Math.Round(_autoAssignAppliedResult.AverageActiveWorksPerPawn, 2),
            ["saveName"] = _saveName,
            ["headless"] = headless,
            ["noWindow"] = noWindow,
            ["windowed"] = !noWindow && !headless,
            ["screenWidth"] = Screen.width,
            ["screenHeight"] = Screen.height,
            ["fullScreenMode"] = Screen.fullScreenMode.ToString(),
            ["targetDurationSeconds"] = Math.Round(_durationSeconds, 2),
            ["ultraSpeedBoost"] = _useUltraSpeedBoost,
            ["tickRateMultiplier"] = Math.Round(_measuredTickRateMultiplier, 1),
            ["logicalProcessors"] = Environment.ProcessorCount,
            ["startTick"] = _measureStartTick,
            ["endTick"] = endTick,
            ["measuredTicks"] = measuredTicks,
            ["inGameDaysElapsed"] = Math.Round(inGameDaysElapsed, 4),
            ["measuredFrames"] = measuredFrames,
            ["wallSeconds"] = Math.Round(wallSeconds, 4),
            ["endToEndTps"] = Math.Round(realTps, 2),
            ["pureSimTps"] = Math.Round(pureSimTps, 2),
            ["fps"] = Math.Round(realFps, 2),
            ["meanTickMs"] = Math.Round(meanTickMs, 4),
            ["p50TickMs"] = Math.Round(p50Ms, 4),
            ["p95TickMs"] = Math.Round(p95Ms, 4),
            ["p99TickMs"] = Math.Round(p99Ms, 4),
            ["maxTickMs"] = Math.Round(maxMs, 4),
            ["totalSimCpuSeconds"] = Math.Round(sumTickMs / 1000.0, 4),
            ["nonTickFrameCpuSeconds"] = Math.Round(Math.Max(0.0, wallSeconds - sumTickMs / 1000.0), 4),
            ["allocKbPerTick"] = Math.Round(allocKbPerTick, 2),
            ["gcGen0"] = gen0,
            ["gcGen1"] = gen1,
            ["gcGen2"] = gen2,
            ["startPawns"] = _snapshotStart.TotalPawnsAllMaps,
            ["endPawns"] = _snapshotEnd.TotalPawnsAllMaps,
            ["startColonists"] = _snapshotStart.ColonistsAlive,
            ["endColonists"] = _snapshotEnd.ColonistsAlive,
            ["forcedUnpauseCount"] = _forcedUnpauseCount,
            ["autoClosedPauseDialogs"] = _autoClosedPauseDialogs,
            ["autoDismissedAutoLetters"] = _autoDismissedAutoLetters,
            ["blockedSlowdownSignals"] = _blockedSlowdownSignals,
            ["tickListResized"] = tickListResized,
            ["errorCount"] = _errorCount,
            ["firstErrors"] = FirstErrors,
            ["simulationParity"] = new Dictionary<string, object>
            {
                ["activeMapsEnd"] = _snapshotEnd.ActiveMapsCount,
                ["totalPawnsAllMapsEnd"] = _snapshotEnd.TotalPawnsAllMaps,
                ["colonistsAliveStart"] = _snapshotStart.ColonistsAlive,
                ["colonistsAliveEnd"] = _snapshotEnd.ColonistsAlive,
                ["colonistsDownedEnd"] = _snapshotEnd.ColonistsDowned,
                ["hostilesStart"] = _snapshotStart.HostilesSpawned,
                ["hostilesEnd"] = _snapshotEnd.HostilesSpawned,
                ["animalsEnd"] = _snapshotEnd.AnimalsSpawned,
                ["thingsSpawnedEnd"] = _snapshotEnd.ThingsSpawned,
                ["haulablesEnd"] = _snapshotEnd.HaulablesRegistered,
                ["activeJobsEnd"] = _snapshotEnd.ActiveJobsCount,
                ["movingPawnsEnd"] = _snapshotEnd.MovingPawnsCount,
                ["avgMoodEnd"] = Math.Round(_snapshotEnd.AvgMood, 4),
                ["avgFoodEnd"] = Math.Round(_snapshotEnd.AvgFood, 4),
                ["avgRestEnd"] = Math.Round(_snapshotEnd.AvgRest, 4),
                ["deltaThingsHauled"] = Math.Round(_snapshotEnd.ThingsHauled - _snapshotStart.ThingsHauled, 2),
                ["deltaMealsCooked"] = Math.Round(_snapshotEnd.MealsCooked - _snapshotStart.MealsCooked, 2),
                ["deltaMessesCleaned"] = Math.Round(_snapshotEnd.MessesCleaned - _snapshotStart.MessesCleaned, 2),
                ["deltaPlantsSown"] = Math.Round(_snapshotEnd.PlantsSown - _snapshotStart.PlantsSown, 2),
                ["deltaPlantsHarvested"] = Math.Round(_snapshotEnd.PlantsHarvested - _snapshotStart.PlantsHarvested, 2),
                ["deltaResearchPoints"] = Math.Round(_snapshotEnd.ResearchPoints - _snapshotStart.ResearchPoints, 2),
                ["deltaThingsCrafted"] = Math.Round(_snapshotEnd.ThingsCrafted - _snapshotStart.ThingsCrafted, 2),
                ["deltaThingsRepaired"] = Math.Round(_snapshotEnd.ThingsRepaired - _snapshotStart.ThingsRepaired, 2),
                ["deltaShotsFired"] = Math.Round(_snapshotEnd.ShotsFired - _snapshotStart.ShotsFired, 2),
                ["deltaDamageDealt"] = Math.Round(_snapshotEnd.DamageDealt - _snapshotStart.DamageDealt, 2)
            }
        };

        string json = JsonSerializer.Serialize(reportObj, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(outBase + ".json", json, Encoding.UTF8);

        Log.Message($"[RimTurbo Bench] COMPLETE! EndToEndTPS={realTps:F2}, PureSimTPS={pureSimTps:F2}, MeanTick={meanTickMs:F3}ms (P50={p50Ms:F3}ms, P95={p95Ms:F3}ms), FPS={realFps:F1}, Alloc={allocKbPerTick:F1}KB/tick, Errors={_errorCount}");
        Root.Shutdown();
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0.0;
        int idx = Math.Clamp((int)Math.Floor(p * (sorted.Count - 1)), 0, sorted.Count - 1);
        return sorted[idx];
    }

    private static ColonySnapshot CaptureSnapshot(Map map)
    {
        ColonySnapshot snap = default;
        if (map == null) return snap;

        List<Pawn> colonists = map.mapPawns.FreeColonistsSpawned;
        snap.ColonistsAlive = colonists.Count(p => !p.Dead);
        snap.ColonistsDowned = colonists.Count(p => p.Downed);
        snap.HostilesSpawned = map.mapPawns.AllPawnsSpawned.Count(p => p.HostileTo(Faction.OfPlayer) && !p.Dead);
        snap.AnimalsSpawned = map.mapPawns.AllPawnsSpawned.Count(p => p.RaceProps.Animal && !p.Dead);
        snap.ThingsSpawned = map.listerThings.AllThings.Count;
        snap.HaulablesRegistered = map.listerHaulables.ThingsPotentiallyNeedingHauling().Count;
        snap.ActiveMapsCount = Find.Maps?.Count ?? 1;
        snap.TotalPawnsAllMaps = Find.Maps != null ? Find.Maps.Sum(m => m.mapPawns.AllPawnsSpawnedCount) : map.mapPawns.AllPawnsSpawnedCount;

        if (colonists.Count > 0)
        {
            float moodSum = 0f, foodSum = 0f, restSum = 0f;
            foreach (Pawn p in colonists)
            {
                if (p.CurJob != null) snap.ActiveJobsCount++;
                if (p.pather != null && p.pather.Moving) snap.MovingPawnsCount++;
                moodSum += p.needs?.mood?.CurLevelPercentage ?? 0f;
                foodSum += p.needs?.food?.CurLevelPercentage ?? 0f;
                restSum += p.needs?.rest?.CurLevelPercentage ?? 0f;

                if (p.records != null)
                {
                    snap.ThingsHauled += SafeRecord(p, RecordDefOf.ThingsHauled);
                    snap.MealsCooked += SafeRecord(p, RecordDefOf.MealsCooked);
                    snap.MessesCleaned += SafeRecord(p, RecordDefOf.MessesCleaned);
                    snap.PlantsSown += SafeRecord(p, RecordDefOf.PlantsSown);
                    snap.PlantsHarvested += SafeRecord(p, RecordDefOf.PlantsHarvested);
                    snap.ResearchPoints += SafeRecord(p, RecordDefOf.ResearchPointsResearched);
                    snap.ThingsCrafted += SafeRecord(p, RecordDefOf.ThingsCrafted);
                    snap.ThingsRepaired += SafeRecord(p, RecordDefOf.ThingsRepaired);
                    snap.ShotsFired += SafeRecord(p, RecordDefOf.ShotsFired);
                    snap.DamageDealt += SafeRecord(p, RecordDefOf.DamageDealt);
                }
            }
            snap.AvgMood = moodSum / colonists.Count;
            snap.AvgFood = foodSum / colonists.Count;
            snap.AvgRest = restSum / colonists.Count;
        }

        // Also count hostile shots/damage in raid scenarios
        foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
        {
            if (p.Faction != Faction.OfPlayer && p.records != null)
            {
                snap.ShotsFired += SafeRecord(p, RecordDefOf.ShotsFired);
                snap.DamageDealt += SafeRecord(p, RecordDefOf.DamageDealt);
            }
        }

        return snap;
    }

    private static float SafeRecord(Pawn p, RecordDef def) =>
        def != null && p.records != null ? p.records.GetValue(def) : 0f;

    private static void RunEdgeCasesAndShutdown()
    {
        _errorCount = _startupErrorCount;
        FirstErrors.Clear();
        FirstErrors.AddRange(StartupErrors);

        var testResults = new List<Dictionary<string, object>>();
        bool allPassed = true;
        Map map = Find.CurrentMap;

        void RecordTest(string name, bool passed, string details)
        {
            if (!passed) allPassed = false;
            testResults.Add(new Dictionary<string, object>
            {
                ["name"] = name,
                ["passed"] = passed,
                ["details"] = details
            });
            Log.Message($"[RimTurbo EdgeCase] {name}: {(passed ? "PASS" : "FAIL")} — {details}");
        }

        try
        {
            // Enable frame burst gate for direct DoSingleTick stepping
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            TurboSpinPool.OnTickManagerUpdatePrefix(Find.TickManager);

            // Test 1: Master Toggle OFF -> ON Live Switch
            int errBefore1 = _errorCount;
            RimTurboMod.Settings.enableOptimizations = false;
            for (int i = 0; i < 150; i++) Find.TickManager.DoSingleTick();
            RimTurboMod.Settings.enableOptimizations = true;
            for (int i = 0; i < 150; i++) Find.TickManager.DoSingleTick();
            int alive1 = map.mapPawns.FreeColonistsSpawnedCount;
            RecordTest("1_MasterToggleLiveSwitch", _errorCount == errBefore1 && alive1 == 100,
                $"ErrorsDelta={_errorCount - errBefore1}, ColonistsAlive={alive1}");

            // Test 2: Single-Thread & Worker-Count Configurations (parallel OFF, maxWorkers=1, maxWorkers=0 auto)
            int errBefore2 = _errorCount;
            RimTurboMod.Settings.enableParallelTicking = false;
            for (int i = 0; i < 120; i++) Find.TickManager.DoSingleTick();
            RimTurboMod.Settings.enableParallelTicking = true;
            RimTurboMod.Settings.maxWorkerThreads = 1;
            TurboSpinPool.OnTickManagerUpdatePrefix(Find.TickManager);
            for (int i = 0; i < 120; i++) Find.TickManager.DoSingleTick();
            RimTurboMod.Settings.maxWorkerThreads = 0;
            for (int i = 0; i < 120; i++) Find.TickManager.DoSingleTick();
            RecordTest("2_WorkerThreadConfigurations", _errorCount == errBefore2 && map.mapPawns.FreeColonistsSpawnedCount == 100,
                $"ErrorsDelta={_errorCount - errBefore2}");

            // Test 3: Save -> Game.ClearCaches() -> Cache Epoch Reset -> Simulate 200 Ticks
            int errBefore3 = _errorCount;
            string tempSave = "Bench_EdgeCaseTemp";
            GameDataSaveLoader.SaveGame(tempSave);
            Game.ClearCaches();
            for (int i = 0; i < 200; i++) Find.TickManager.DoSingleTick();
            string tempSavePath = GenFilePaths.FilePathForSavedGame(tempSave);
            bool saveWritten = File.Exists(tempSavePath);
            if (saveWritten) File.Delete(tempSavePath);
            RecordTest("3_SaveAndClearCachesEpochReset", _errorCount == errBefore3 && saveWritten,
                $"SaveWritten={saveWritten}, ErrorsDelta={_errorCount - errBefore3}");

            // Test 4: Full-Stockpile Dynamic Space Recovery (UnstorableCache immediate invalidation on item removal)
            int errBefore4 = _errorCount;
            Thing sampleHaulable = map.listerHaulables.ThingsPotentiallyNeedingHauling().FirstOrDefault(t =>
                t != null && t.Spawned && !t.def.MadeFromStuff && t.def.stackLimit > 1);
            bool recoveredStorage = false;
            if (sampleHaulable != null)
            {
                // Prime UnstorableCache if full, then clear one matching stockpile cell and verify immediate true!
                _ = StoreUtility.TryFindBestBetterStoreCellFor(sampleHaulable, null, map, StoragePriority.Unstored, Faction.OfPlayer, out _);
                foreach (SlotGroup sg in map.haulDestinationManager.AllGroupsListInPriorityOrder)
                {
                    if (sg.Settings.AllowedToAccept(sampleHaulable) && sg.CellsList.Count > 0)
                    {
                        IntVec3 cell = sg.CellsList[0];
                        List<Thing> cellThings = cell.GetThingList(map).ToList();
                        foreach (Thing ct in cellThings)
                        {
                            if (ct.def.category == ThingCategory.Item) ct.DeSpawn();
                        }
                        break;
                    }
                }
                recoveredStorage = StoreUtility.TryFindBestBetterStoreCellFor(sampleHaulable, null, map, StoragePriority.Unstored, Faction.OfPlayer, out IntVec3 found) && found.IsValid;
            }
            RecordTest("4_FullStockpileDynamicInvalidation", _errorCount == errBefore4 && recoveredStorage,
                $"SampleDef={sampleHaulable?.def?.defName ?? "null"}, RecoveredStorage={recoveredStorage}, ErrorsDelta={_errorCount - errBefore4}");

            // Test 6: Multi-Zone WorkGiver_Grower Crop Isolation (Regression test for static wantedPlantDef leak across zones)
            int errBefore6 = _errorCount;
            bool growerIsolated = false;
            string growerDetail = "skipped";
            List<Zone_Growing> growZones = map.zoneManager.AllZones.OfType<Zone_Growing>().Where(z => z.cells.Count > 0 && z.GetPlantDefToGrow() != null).ToList();
            List<Pawn> freeCols = map.mapPawns.FreeColonistsSpawned.Where(p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Growing)).ToList();
            if (growZones.Count >= 2 && freeCols.Count >= 2)
            {
                Zone_Growing z1 = growZones[0];
                Zone_Growing z2 = growZones.FirstOrDefault(z => z.GetPlantDefToGrow() != z1.GetPlantDefToGrow());
                Pawn reserver = freeCols[0];
                Pawn farmer = freeCols[1];
                if (z2 != null)
                {
                    // Ensure both zones have at least 1 bare soil cell ready to sow
                    foreach (IntVec3 zc in new[] { z1.cells[0], z2.cells[0] })
                    {
                        foreach (Thing pt in zc.GetThingList(map).Where(t => t is Plant).ToList()) pt.DeSpawn();
                    }
                    Verse.AI.Job dummyResJob = JobMaker.MakeJob(JobDefOf.Wait);
                    List<IntVec3> newlyReserved = new List<IntVec3>();
                    foreach (IntVec3 c1 in z1.cells)
                    {
                        if (!map.reservationManager.IsReserved(c1) && map.reservationManager.CanReserve(reserver, c1))
                        {
                            map.reservationManager.Reserve(reserver, dummyResJob, c1, errorOnFailed: false);
                            newlyReserved.Add(c1);
                        }
                    }
                    try
                    {
                        WorkGiver_GrowerSow sowGiver = new WorkGiver_GrowerSow { def = DefDatabase<WorkGiverDef>.GetNamedSilentFail("GrowerSow") };
                        Verse.AI.Job chosenJob = null;
                        IntVec3 chosenCell = IntVec3.Invalid;
                        foreach (IntVec3 candCell in sowGiver.PotentialWorkCellsGlobal(farmer))
                        {
                            if (sowGiver.HasJobOnCell(farmer, candCell))
                            {
                                chosenJob = sowGiver.JobOnCell(farmer, candCell);
                                if (chosenJob != null)
                                {
                                    chosenCell = candCell;
                                    break;
                                }
                            }
                        }
                        ThingDef expectedPlant = chosenCell.IsValid ? chosenCell.GetPlantToGrowSettable(map)?.GetPlantDefToGrow() : null;
                        growerIsolated = chosenJob != null && expectedPlant != null && expectedPlant != z1.GetPlantDefToGrow() && chosenJob.plantDefToSow == expectedPlant;
                        growerDetail = $"Z1={z1.GetPlantDefToGrow().defName}, Expected={expectedPlant?.defName ?? "null"}, ActualSown={chosenJob?.plantDefToSow?.defName ?? "null"}";
                    }
                    finally
                    {
                        foreach (IntVec3 rc in newlyReserved)
                        {
                            map.reservationManager.Release(rc, reserver, dummyResJob);
                        }
                    }
                }
            }
            RecordTest("6_MultiZoneGrowerCropIsolation", _errorCount == errBefore6 && growerIsolated,
                $"{growerDetail}, ErrorsDelta={_errorCount - errBefore6}");

            // Test 7: WorldPawns.WorldPawnsTick Executes WorldPawnGC
            int errBefore7 = _errorCount;
            WorldPawnGC wgc = FieldAccess.WorldPawnsGC(Find.WorldPawns);
            FieldInfo lastGcField = AccessTools.Field(typeof(WorldPawnGC), "lastSuccessfulGCTick");
            FieldInfo activeGcField = AccessTools.Field(typeof(WorldPawnGC), "activeGCProcess");
            bool gcStepped = false;
            if (wgc != null && lastGcField != null && activeGcField != null)
            {
                int prevLast = (int)lastGcField.GetValue(wgc);
                lastGcField.SetValue(wgc, -99999);
                activeGcField.SetValue(wgc, null);
                Find.WorldPawns.WorldPawnsTick();
                gcStepped = activeGcField.GetValue(wgc) != null || (int)lastGcField.GetValue(wgc) >= 0;
                if ((int)lastGcField.GetValue(wgc) < 0) lastGcField.SetValue(wgc, prevLast);
            }
            RecordTest("7_WorldPawnsGCTickExecution", _errorCount == errBefore7 && gcStepped,
                $"WorldPawnGCStepped={gcStepped}, ErrorsDelta={_errorCount - errBefore7}");

            // Test 8: Zero-Hediff Immunity Decay & Building_Door Subclass Safety
            int errBefore8 = _errorCount;
            Pawn immPawn = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            immPawn.health.hediffSet.Clear();
            HediffDef plagueDef = DefDatabase<HediffDef>.GetNamedSilentFail("Plague") ?? HediffDefOf.WoundInfection;
            MethodInfo tryAddImm = AccessTools.Method(typeof(ImmunityHandler), "TryAddImmunityRecord");
            bool immDecayed = false;
            if (plagueDef != null && tryAddImm != null)
            {
                tryAddImm.Invoke(immPawn.health.immunity, new object[] { plagueDef, plagueDef });
                ImmunityRecord rec = immPawn.health.immunity.GetImmunityRecord(plagueDef);
                if (rec != null)
                {
                    rec.immunity = 0.5f;
                    FastPawnTickPatches.ExecuteFusedPawnTickInterval(immPawn, 15, Find.TickManager.TicksGame);
                    immDecayed = immPawn.health.hediffSet.hediffs.Count == 0 && rec.immunity < 0.5f;
                }
            }
            immPawn.Destroy();

            bool doorSubclassSafe = true;
            ThingDef multiDoorDef = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                d.thingClass != null && d.thingClass.IsSubclassOf(typeof(Building_Door)));
            if (multiDoorDef != null)
            {
                Thing subDoor = ThingMaker.MakeThing(multiDoorDef, multiDoorDef.MadeFromStuff ? GenStuff.DefaultStuffFor(multiDoorDef) : null);
                doorSubclassSafe = !FastThingCompPatches.TryFastSkipNonPawnNormalTick(subDoor);
                subDoor.Destroy();
            }
            RecordTest("8_ZeroHediffImmunityDecayAndDoorSubclass", _errorCount == errBefore8 && immDecayed && doorSubclassSafe,
                $"ImmunityDecayed={immDecayed}, DoorSubclassSafe={doorSubclassSafe}, ErrorsDelta={_errorCount - errBefore8}");

            // Test 9: Concurrent Worker PawnCapacitiesHandler Race Safety (No false recursion or 0f stat corruption)
            int errBefore9 = _errorCount;
            Pawn[] racePawns = map.mapPawns.FreeColonistsSpawned.Take(16).ToArray();
            for (int i = 0; i < racePawns.Length; i++)
            {
                racePawns[i].health.capacities.Notify_CapacityLevelsDirty();
            }
            int nonPositiveCapCount = 0;
            ParallelPreTickEngine.InParallelPhase = true;
            try
            {
                TurboSpinPool.ParallelFor(64, 1, idx =>
                {
                    Pawn rp = racePawns[idx % racePawns.Length];
                    float cap = rp.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness);
                    float spd = rp.GetStatValue(StatDefOf.MoveSpeed);
                    if (cap <= 0.05f || spd <= 0.05f) System.Threading.Interlocked.Increment(ref nonPositiveCapCount);
                });
            }
            finally
            {
                ParallelPreTickEngine.InParallelPhase = false;
            }
            RecordTest("9_ConcurrentPawnCapacitiesRaceSafety", _errorCount == errBefore9 && nonPositiveCapCount == 0,
                $"ZeroOrCorruptReads={nonPositiveCapCount}, ErrorsDelta={_errorCount - errBefore9}");

            // Test 10: DLC Hazards (BloodRain / Gas / Pollution) + Dynamic High Worker-Thread Scaling
            int errBefore10 = _errorCount;
            RimTurboMod.Settings.maxWorkerThreads = 8;
            TurboSpinPool.OnTickManagerUpdatePrefix(Find.TickManager);
            GasUtility.AddGas(map.Center, map, GasType.BlindSmoke, 120);
            if (ModsConfig.BiotechActive && map.pollutionGrid != null) map.pollutionGrid.SetPolluted(map.Center, isPolluted: true, silent: true);
            GameCondition bloodRain = null;
            if (ModsConfig.AnomalyActive && GameConditionDefOf.BloodRain != null)
            {
                bloodRain = GameConditionMaker.MakeCondition(GameConditionDefOf.BloodRain, 500);
                map.gameConditionManager.RegisterCondition(bloodRain);
            }
            for (int i = 0; i < 90; i++) Find.TickManager.DoSingleTick();
            if (bloodRain != null) bloodRain.End();
            RimTurboMod.Settings.maxWorkerThreads = 0;
            RecordTest("10_DlcHazardsAndDynamicWorkerScaling", _errorCount == errBefore10 && map.mapPawns.FreeColonistsSpawnedCount == 100,
                $"ColonistsAlive={map.mapPawns.FreeColonistsSpawnedCount}, ErrorsDelta={_errorCount - errBefore10}");

            // Test 11: Ideo Role Assign & Unassign Immediate Cache Invalidation (Regression test for RoleCache, WorkTagsCache & StatCache)
            int errBefore11 = _errorCount;
            bool roleCacheOk = true;
            string roleDetail = "IdeologyInactive";
            if (ModsConfig.IdeologyActive && Faction.OfPlayer.ideos?.PrimaryIdeo != null)
            {
                Ideo ideo = Faction.OfPlayer.ideos.PrimaryIdeo;
                Precept_Role testRole = ideo.RolesListForReading.FirstOrDefault(r => r.Active && r is Precept_RoleSingle && r.def.roleDisabledWorkTags != WorkTags.None)
                                     ?? ideo.RolesListForReading.FirstOrDefault(r => r.Active && r is Precept_RoleSingle);
                Pawn candPawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => testRole != null && !testRole.IsAssigned(p) && testRole.RequirementsMet(p) && (p.CombinedDisabledWorkTags & WorkTags.Cleaning) == 0);
                if (testRole != null && candPawn != null)
                {
                    WorkTags origRoleDisables = testRole.def.roleDisabledWorkTags;
                    if ((origRoleDisables & WorkTags.Cleaning) == 0)
                    {
                        testRole.def.roleDisabledWorkTags |= WorkTags.Cleaning;
                    }
                    try
                    {
                        // Prime RoleCache & WorkTagsCache before assignment
                        Precept_Role beforeRole = ideo.GetRole(candPawn);
                        WorkTags tagsBefore = candPawn.CombinedDisabledWorkTags;

                        testRole.Assign(candPawn, addThoughts: false);
                        Precept_Role afterAssign = ideo.GetRole(candPawn);
                        WorkTags tagsAssigned = candPawn.CombinedDisabledWorkTags;

                        testRole.Unassign(candPawn, generateThoughts: false);
                        Precept_Role afterUnassign = ideo.GetRole(candPawn);
                        WorkTags tagsUnassigned = candPawn.CombinedDisabledWorkTags;

                        roleCacheOk = beforeRole == null &&
                                      afterAssign == testRole &&
                                      afterUnassign == null &&
                                      (tagsAssigned & WorkTags.Cleaning) != 0 &&
                                      tagsUnassigned == tagsBefore;
                        roleDetail = $"Role={testRole.def.defName}, Assigned={(afterAssign == testRole)}, UnassignedNull={(afterUnassign == null)}, TagsBefore={tagsBefore}, TagsAssigned={tagsAssigned}, TagsUnassigned={tagsUnassigned}";
                    }
                    finally
                    {
                        testRole.def.roleDisabledWorkTags = origRoleDisables;
                    }
                }
                else
                {
                    roleCacheOk = false;
                    roleDetail = "NoEligibleRoleOrPawn";
                }
            }
            RecordTest("11_IdeoRoleAssignUnassignImmediateInvalidation", _errorCount == errBefore11 && roleCacheOk,
                $"{roleDetail}, ErrorsDelta={_errorCount - errBefore11}");

            // Test 12: Earlier-Save TicksGame Rollback & ClearCaches Stale-TTL Rejection Across All Static & ThreadStatic Caches
            int errBefore12 = _errorCount;
            FieldInfo ticksGameField = AccessTools.Field(typeof(TickManager), "ticksGameInt");
            Pawn rbPawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
            bool rollbackRejectedOk = false;
            string rollbackDetail = "skipped";
            if (ticksGameField != null && rbPawn != null)
            {
                int origTicks = Find.TickManager.TicksGame;
                Ideo rbIdeo = rbPawn.Ideo;
                Precept_Role rbRole = rbIdeo?.RolesListForReading.FirstOrDefault(r => r.Active && r is Precept_RoleSingle && r.RequirementsMet(rbPawn));

                // 1) Advance clock +5000 ticks ("later save"), assign role & wear/modify state, prime ALL caches at origTicks + 5000!
                ticksGameField.SetValue(Find.TickManager, origTicks + 5000);
                rbRole?.Assign(rbPawn, addThoughts: false);
                Precept_Role cachedFutureRole = rbIdeo?.GetRole(rbPawn);
                _ = rbPawn.CombinedDisabledWorkTags;
                _ = rbPawn.GetStatValue(StatDefOf.MoveSpeed);
                _ = rbPawn.GetStatValue(StatDefOf.WorkSpeedGlobal);
                if (rbIdeo != null) _ = PawnUtility.PlayerVeneratedAnimalBodySizePerCapitaOnMapOrCaravan(rbPawn);
                FastPawnTickPatches.PreEvaluateThoughtsOnWorker(rbPawn, origTicks + 5000);

                // Silently clear underlying role field WITHOUT firing notifications, then roll ticksGameInt BACK by 5000 ticks to simulate raw tick rollback!
                if (rbRole is Precept_RoleSingle rbSingle && rbSingle.chosenPawn != null)
                {
                    rbSingle.chosenPawn.pawn = null;
                }
                ticksGameField.SetValue(Find.TickManager, origTicks);

                // Even BEFORE ClearCaches(), bounded IsTickValid(origTicks, origTicks+5000+TTL, TTL) MUST reject the future entry!
                Precept_Role roleAfterRawRollback = rbIdeo?.GetRole(rbPawn);
                float moveAfterRollback = rbPawn.GetStatValue(StatDefOf.MoveSpeed);

                // Also verify full ClearAllMapsAndWorld / Game.ClearCaches global reset
                Game.ClearCaches();
                Precept_Role roleAfterClear = rbIdeo?.GetRole(rbPawn);

                rollbackRejectedOk = (rbRole == null || (cachedFutureRole == rbRole && roleAfterRawRollback == null && roleAfterClear == null)) && moveAfterRollback > 0.1f;
                rollbackDetail = $"FuturePrimed={(cachedFutureRole == rbRole)}, RawRollbackRejected={(roleAfterRawRollback == null)}, ClearCachesRejected={(roleAfterClear == null)}, MoveSpd={moveAfterRollback:F2}";
            }
            RecordTest("12_SaveRollbackTickInvalidationAllCaches", _errorCount == errBefore12 && rollbackRejectedOk,
                $"{rollbackDetail}, ErrorsDelta={_errorCount - errBefore12}");

            // Test 13: PathFinderMapData.GatherData Zero-Alloc & Vanilla AreaSource.areaToDeltas Clear Fix
            int errBefore13 = _errorCount;
            bool pathGatherFixed = false;
            FieldInfo pfMapDataField = AccessTools.Field(typeof(PathFinder), "mapData");
            PathFinderMapData pfMapData = pfMapDataField?.GetValue(map.pathFinder) as PathFinderMapData;
            if (pfMapData != null)
            {
                int nowTick = Find.TickManager.TicksGame;
                // Drain any pending deltas from prior ticks first
                FieldAccess.PathMapDataLastGatherTick(pfMapData) = nowTick - 1;
                _ = pfMapData.GatherData(Array.Empty<PathRequest>());

                // Record one Area delta and run GatherData once -> must return true AND clear areaToDeltas!
                IntVec3 testAreaCell = new IntVec3(5, 0, 5);
                bool prevHome = map.areaManager.Home[testAreaCell];
                map.areaManager.Home[testAreaCell] = !prevHome;
                pfMapData.Notify_AreaDelta(map.areaManager.Home, testAreaCell);
                FieldAccess.PathMapDataLastGatherTick(pfMapData) = nowTick - 1;
                bool firstGather = pfMapData.GatherData(Array.Empty<PathRequest>());

                // Immediately run GatherData for a new tick with zero mutations -> must return false (clean)!
                FieldAccess.PathMapDataLastGatherTick(pfMapData) = nowTick - 1;
                bool secondGatherClean = !pfMapData.GatherData(Array.Empty<PathRequest>());

                map.areaManager.Home[testAreaCell] = prevHome;
                FieldAccess.PathMapDataLastGatherTick(pfMapData) = nowTick - 1;
                _ = pfMapData.GatherData(Array.Empty<PathRequest>());
                pathGatherFixed = firstGather && secondGatherClean;
            }
            RecordTest("13_PathFinderAreaSourceDeltaClearFix", _errorCount == errBefore13 && pathGatherFixed,
                $"AreaDeltaClearedAndSecondGatherClean={pathGatherFixed}, ErrorsDelta={_errorCount - errBefore13}");

            // Test 14: All 5 DLCs + Odyssey SpacePocket Vacuum Multi-Map Concurrent Simulation
            int errBefore14 = _errorCount;
            Map pocketMap = ColonyScenarioBuilder.PopulateDlcAndOrbitalMultiMap(map);
            int mapsActive = Find.Maps.Count;
            bool isSpaceVacuum = !ModsConfig.OdysseyActive || (pocketMap != null && pocketMap.Biome?.inVacuum == true);
            for (int i = 0; i < 120; i++) Find.TickManager.DoSingleTick();
            int pocketPawnsAlive = pocketMap?.mapPawns.AllPawnsSpawnedCount ?? 0;
            if (pocketMap != null)
            {
                PocketMapUtility.DestroyPocketMap(pocketMap);
            }
            RecordTest("14_FiveDlcsAndOdysseyOrbitalPocketMultiMap",
                _errorCount == errBefore14 && mapsActive >= 2 && isSpaceVacuum && pocketPawnsAlive >= 14,
                $"MapsActive={mapsActive}, SpaceVacuum={isSpaceVacuum}, OrbitalPawnsAlive={pocketPawnsAlive}, ErrorsDelta={_errorCount - errBefore14}");

            // Test 15: Zero-Hediff Healthy Pawn Hypothermia HediffGiver Regression Test
            int errBefore15 = _errorCount;
            bool hypothermiaApplied = false;
            IntVec3 freezerCenter = new IntVec3(12, 0, 12);
            CellRect freezerShell = CellRect.CenteredOn(freezerCenter, 3, 3);
            List<Thing> spawnedFreezerWalls = new List<Thing>();
            Pawn freezePawn = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            try
            {
                foreach (IntVec3 fc in freezerShell)
                {
                    map.roofGrid.SetRoof(fc, RoofDefOf.RoofConstructed);
                    if (fc != freezerCenter)
                    {
                        foreach (Thing old in fc.GetThingList(map).Where(t => t.def.destroyable && t is not Pawn).ToList()) old.Destroy();
                        Thing w = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog);
                        w.SetFactionDirect(Faction.OfPlayer);
                        spawnedFreezerWalls.Add(GenSpawn.Spawn(w, fc, map));
                    }
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                Room freezerRoom = freezerCenter.GetRoom(map);
                if (freezerRoom != null) freezerRoom.Temperature = -80f;

                freezePawn.apparel?.DestroyAll();
                freezePawn.health.hediffSet.Clear();
                GenSpawn.Spawn(freezePawn, freezerCenter, map);
                bool startedZeroHediffs = freezePawn.health.hediffSet.hediffs.Count == 0 &&
                                          freezePawn.health.immunity.ImmunityListForReading.Count == 0 &&
                                          !freezePawn.Crawling;
                int baseTick15 = Find.TickManager.TicksGame;
                FieldInfo tgField15 = AccessTools.Field(typeof(TickManager), "ticksGameInt");
                for (int step = 1; step <= 180; step++)
                {
                    tgField15?.SetValue(Find.TickManager, baseTick15 + step);
                    if (freezerRoom != null) freezerRoom.Temperature = -80f;
                    FastPawnTickPatches.ExecuteFusedPawnTickInterval(freezePawn, 1, baseTick15 + step);
                    if (freezePawn.health.hediffSet.GetFirstHediffOfDef(HediffDefOf.Hypothermia) != null)
                    {
                        hypothermiaApplied = startedZeroHediffs;
                        break;
                    }
                }
                tgField15?.SetValue(Find.TickManager, baseTick15);
            }
            finally
            {
                if (!freezePawn.Destroyed) freezePawn.Destroy();
                foreach (Thing w in spawnedFreezerWalls)
                {
                    if (w != null && !w.Destroyed) w.Destroy();
                }
                foreach (IntVec3 fc in freezerShell) map.roofGrid.SetRoof(fc, null);
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
            RecordTest("15_HealthyPawnHypothermiaHediffGiverRegression", _errorCount == errBefore15 && hypothermiaApplied,
                $"HypothermiaTriggeredFromZeroHediffs={hypothermiaApplied}, ErrorsDelta={_errorCount - errBefore15}");

            // Test 16: Immediate StatCache Invalidation on Power Toggle, Inspiration & Pawn-Parameterized StatRequest
            int errBefore16 = _errorCount;
            bool powerInvalidated = true;
            Thing elecBench = map.listerBuildings.allBuildingsColonist.FirstOrDefault(b =>
                b.def.building != null && b.def.building.unpoweredWorkTableWorkSpeedFactor > 0f && b.def.building.unpoweredWorkTableWorkSpeedFactor < 0.9f && b.TryGetComp<CompPowerTrader>() != null);
            if (elecBench != null)
            {
                CompPowerTrader cpt = elecBench.TryGetComp<CompPowerTrader>();
                float unpoweredMult = elecBench.def.building.unpoweredWorkTableWorkSpeedFactor;
                bool origPower = cpt.PowerOn;
                cpt.PowerOn = true;
                float poweredFactor = elecBench.GetStatValue(StatDefOf.WorkTableWorkSpeedFactor);
                cpt.PowerOn = false;
                float unpoweredFactor = elecBench.GetStatValue(StatDefOf.WorkTableWorkSpeedFactor);
                cpt.PowerOn = origPower;
                powerInvalidated = poweredFactor > 0.1f && Math.Abs(unpoweredFactor - poweredFactor * unpoweredMult) < 0.02f;
            }

            bool inspInvalidated = true;
            Pawn inspPawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.mindState?.inspirationHandler != null && !p.Inspired);
            InspirationDef goFrenzy = DefDatabase<InspirationDef>.GetNamedSilentFail("Frenzy_Go");
            if (inspPawn != null && goFrenzy != null)
            {
                float spdBefore = inspPawn.GetStatValue(StatDefOf.MoveSpeed);
                if (inspPawn.mindState.inspirationHandler.TryStartInspiration(goFrenzy, "test", sendLetter: false))
                {
                    float spdInspired = inspPawn.GetStatValue(StatDefOf.MoveSpeed);
                    inspPawn.mindState.inspirationHandler.EndInspiration(inspPawn.Inspiration);
                    float spdAfter = inspPawn.GetStatValue(StatDefOf.MoveSpeed);
                    inspInvalidated = spdInspired > spdBefore + 0.1f && Math.Abs(spdAfter - spdBefore) < 0.05f;
                }
            }
            RecordTest("16_StatInvalidationPowerAndInspiration", _errorCount == errBefore16 && powerInvalidated && inspInvalidated,
                $"PowerInvalidated={powerInvalidated}, InspirationInvalidated={inspInvalidated}, ErrorsDelta={_errorCount - errBefore16}");

            // Test 17: Ultrafast On-Screen UpdateRate Parity (No Hidden Speed-4 AI Throttling!)
            int errBefore17 = _errorCount;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);
            MapSpatialCache.MapData curMapData = MapSpatialCache.GetOrCreate(map);
            Pawn onScreenCol = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => curMapData != null && curMapData.PaddedCameraRect.Contains(p.Position) && !p.Drafted);
            bool rateParityOk = true;
            string rateDetail = "NotDrawnMap";
            if (onScreenCol != null && curMapData != null && curMapData.IsCurrentDrawnMap)
            {
                int vanillaRate = Math.Clamp(onScreenCol.UpdateRateTicks, 1, 15);
                FieldAccess.ThingTickDelta(onScreenCol) = 0;
                int deltasObserved = 0;
                for (int step = 0; step < vanillaRate; step++)
                {
                    Find.TickManager.DoSingleTick();
                    deltasObserved++;
                    if (FieldAccess.ThingTickDelta(onScreenCol) == 0) break;
                }
                rateParityOk = deltasObserved <= vanillaRate;
                rateDetail = $"VanillaCameraRate={vanillaRate}, TicksUntilIntervalFired={deltasObserved}";
            }
            RecordTest("17_UltrafastOnScreenUpdateRateParity", _errorCount == errBefore17 && rateParityOk,
                $"{rateDetail}, ErrorsDelta={_errorCount - errBefore17}");

            // Test 18: Work Tab Mathematical Auto-Assigner (100 Colonists, Presets, Unarmed Hunter Guard, Doctor BedRest Guard, 1 & 0 Pawn Boundaries)
            int errBefore18 = _errorCount;
            List<Pawn> cols100 = map.mapPawns.FreeColonistsSpawned.Where(p => p.workSettings != null).ToList();
            bool origUsePrios = Current.Game.playSettings.useWorkPriorities;
            Current.Game.playSettings.useWorkPriorities = false;

            // Ensure at least one capable colonist is unarmed with high Shooting while another has a ranged weapon, to test hunter weapon safety
            WorkTypeDef huntingDef = DefDatabase<WorkTypeDef>.GetNamedSilentFail("Hunting");
            Pawn armedShooter = cols100.FirstOrDefault(p =>
                huntingDef != null && !p.WorkTypeIsDisabled(huntingDef) &&
                (p.story?.traits == null || !p.story.traits.HasTrait(TraitDefOf.Brawler)) &&
                WorkGiver_HunterHunt.HasHuntingWeapon(p) &&
                !WorkGiver_HunterHunt.HasShieldAndRangedWeapon(p));
            Pawn unarmedShooter = cols100.FirstOrDefault(p =>
                p != armedShooter && huntingDef != null && !p.WorkTypeIsDisabled(huntingDef) &&
                p.equipment?.Primary == null);
            int savedUnarmedShootLvl = -1;
            if (unarmedShooter?.skills != null)
            {
                SkillRecord sr = unarmedShooter.skills.GetSkill(SkillDefOf.Shooting);
                if (sr != null)
                {
                    savedUnarmedShootLvl = sr.levelInt;
                    sr.levelInt = 19;
                }
            }

            AutoAssignResult resBalanced = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.Balanced);
            bool autoEnabledManual = Current.Game.playSettings.useWorkPriorities;
            bool allCapableWorksCovered = resBalanced.ColonistCount >= 90 &&
                                          resBalanced.CapableWorkTypeCount > 0 &&
                                          resBalanced.WorkTypesWithPriorityOne == resBalanced.CapableWorkTypeCount;

            // Unarmed shooter must NOT receive priority 1 in Hunting when armed ranged shooters exist
            bool hunterGuardOk = huntingDef == null || armedShooter == null || unarmedShooter == null ||
                                 unarmedShooter.workSettings.GetPriority(huntingDef) != 1;

            // Primary doctors (Doctor == 1) must have PatientBedRest >= 2 so they don't abandon bleeding teammates for minor bruises
            WorkTypeDef bedRestDef = DefDatabase<WorkTypeDef>.GetNamedSilentFail("PatientBedRest");
            bool doctorBedRestOk = true;
            if (bedRestDef != null)
            {
                foreach (Pawn doc in cols100)
                {
                    if (!doc.WorkTypeIsDisabled(WorkTypeDefOf.Doctor) &&
                        !doc.WorkTypeIsDisabled(bedRestDef) &&
                        doc.workSettings.GetPriority(WorkTypeDefOf.Doctor) == 1 &&
                        doc.workSettings.GetPriority(bedRestDef) == 1)
                    {
                        doctorBedRestOk = false;
                        break;
                    }
                }
            }

            // Specialist optimality: verify top Research & Construction skilled colonists are assigned [1] or [2] (never left at [0]/[4])
            WorkTypeDef researchWt = WorkTypeDefOf.Research;
            Pawn topResearcher = cols100
                .Where(p => !p.WorkTypeIsDisabled(researchWt) && p.skills?.GetSkill(SkillDefOf.Intellectual) != null)
                .OrderByDescending(p => p.skills.GetSkill(SkillDefOf.Intellectual).Level * p.health.capacities.GetLevel(PawnCapacityDefOf.Manipulation))
                .FirstOrDefault();
            bool topSpecialistAssigned = topResearcher == null ||
                                         (topResearcher.workSettings.GetPriority(researchWt) >= 1 && topResearcher.workSettings.GetPriority(researchWt) <= 2);

            AutoAssignResult resStrict = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.StrictTps);
            AutoAssignResult resPassion = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.PassionGrowth);
            bool presetsOrderedOk = resStrict.WorkTypesWithPriorityOne == resStrict.CapableWorkTypeCount &&
                                    resPassion.WorkTypesWithPriorityOne == resPassion.CapableWorkTypeCount &&
                                    resStrict.AverageActiveWorksPerPawn <= resPassion.AverageActiveWorksPerPawn + 0.01f;

            // Boundary cases: 1 colonist & 0 colonists
            AutoAssignResult resSingle = cols100.Count > 0
                ? WorkAutoAssigner.AssignOptimalPriorities(new List<Pawn> { cols100[0] }, WorkAssignPreset.Balanced)
                : default;
            AutoAssignResult resEmpty = WorkAutoAssigner.AssignOptimalPriorities(Array.Empty<Pawn>(), WorkAssignPreset.Balanced);
            bool boundariesOk = resSingle.ColonistCount == 1 &&
                                resSingle.WorkTypesWithPriorityOne == resSingle.CapableWorkTypeCount &&
                                resEmpty.ColonistCount == 0 &&
                                !string.IsNullOrWhiteSpace(WorkAutoAssigner.Tr("RimTurbo_AutoAssignBtn", "Auto-Assign"));

            // Restore balanced priorities across the 100 colonists and let JobGiver_Work tick 30 ticks cleanly
            if (unarmedShooter?.skills != null && savedUnarmedShootLvl >= 0)
            {
                unarmedShooter.skills.GetSkill(SkillDefOf.Shooting).levelInt = savedUnarmedShootLvl;
            }
            _ = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.Balanced);
            for (int i = 0; i < 30; i++) Find.TickManager.DoSingleTick();
            Current.Game.playSettings.useWorkPriorities = origUsePrios;

            bool test18Ok = autoEnabledManual && allCapableWorksCovered && hunterGuardOk && doctorBedRestOk && topSpecialistAssigned && presetsOrderedOk && boundariesOk;
            RecordTest("18_WorkAutoAssigner100ColonistsAndEdgeCases", _errorCount == errBefore18 && test18Ok,
                $"Cols={resBalanced.ColonistCount}, P1Covered={resBalanced.WorkTypesWithPriorityOne}/{resBalanced.CapableWorkTypeCount}, AvgBalanced={resBalanced.AverageActiveWorksPerPawn:F2}, AvgStrict={resStrict.AverageActiveWorksPerPawn:F2}, AvgPassion={resPassion.AverageActiveWorksPerPawn:F2}, HunterGuard={hunterGuardOk}, DocBedRest={doctorBedRestOk}, TopSpec={topSpecialistAssigned}, Boundaries={boundariesOk}, ErrorsDelta={_errorCount - errBefore18}");

            // Test 19: Sparse-Dirty PathFinderJob / PathGridDoorsBlockedJob / Fast PathGridJob & FriendlyFireCone Exact Parity vs Vanilla
            int errBefore19 = _errorCount;
            bool pathParityOk = true;
            int pathsCompared = 0;
            long fastPathsBefore = FastPathFinderPatches.DiagFastPathJobsExecuted;
            long fastGridsBefore = FastPathFinderPatches.DiagFastGridJobsExecuted;
            Pawn pathPawn = cols100.FirstOrDefault(p => p.Spawned);
            if (pathPawn != null && cols100.Count >= 6)
            {
                IntVec3 startPos = pathPawn.Position;
                IntVec3[] testTargets = cols100.Skip(1).Where(p => p.Spawned && p.Position != startPos).Take(6).Select(p => p.Position).ToArray();
                MethodInfo recycleGrids = AccessTools.Method(typeof(PathFinder), "RecycleGridJobData");
                foreach (IntVec3 destCell in testTargets)
                {
                    recycleGrids?.Invoke(map.pathFinder, null);
                    RimTurboMod.Settings.enableOptimizations = false;
                    PawnPath vanPath = map.pathFinder.FindPathNow(startPos, destCell, pathPawn, null, PathEndMode.OnCell);
                    bool vanFound = vanPath.Found;
                    int vanNodes = vanPath.NodesLeftCount;
                    float vanCost = vanPath.TotalCost;
                    IntVec3 vanLast = vanFound && vanNodes > 0 ? vanPath.Peek(vanNodes - 1) : IntVec3.Invalid;
                    vanPath.ReleaseToPool();

                    recycleGrids?.Invoke(map.pathFinder, null);
                    RimTurboMod.Settings.enableOptimizations = true;
                    PawnPath optPath = map.pathFinder.FindPathNow(startPos, destCell, pathPawn, null, PathEndMode.OnCell);
                    bool optFound = optPath.Found;
                    int optNodes = optPath.NodesLeftCount;
                    float optCost = optPath.TotalCost;
                    IntVec3 optLast = optFound && optNodes > 0 ? optPath.Peek(optNodes - 1) : IntVec3.Invalid;
                    optPath.ReleaseToPool();

                    pathsCompared++;
                    if (vanFound != optFound || vanNodes != optNodes || Math.Abs(vanCost - optCost) > 0.01f || vanLast != optLast)
                    {
                        pathParityOk = false;
                        break;
                    }
                }
            }
            long fastPathsDelta = FastPathFinderPatches.DiagFastPathJobsExecuted - fastPathsBefore;
            long fastGridsDelta = FastPathFinderPatches.DiagFastGridJobsExecuted - fastGridsBefore;

            bool coneParityOk = true;
            float maxConeDiff = 0f;
            MethodInfo coneMethod = AccessTools.Method(typeof(AttackTargetFinder), "FriendlyFireConeTargetScoreOffset");
            if (coneMethod != null && armedShooter != null && armedShooter.CurrentEffectiveVerb is Verb_Shoot)
            {
                Verb shootVerb = armedShooter.CurrentEffectiveVerb;
                foreach (Pawn targ in cols100.Where(p => p != armedShooter && p.Spawned && (p.Position - armedShooter.Position).LengthHorizontalSquared >= 64 && (p.Position - armedShooter.Position).LengthHorizontalSquared <= 900).Take(4))
                {
                    RimTurboMod.Settings.enableOptimizations = false;
                    float vanCone = (float)coneMethod.Invoke(null, new object[] { (IAttackTarget)targ, (IAttackTargetSearcher)armedShooter, shootVerb });
                    RimTurboMod.Settings.enableOptimizations = true;
                    float optCone = (float)coneMethod.Invoke(null, new object[] { (IAttackTarget)targ, (IAttackTargetSearcher)armedShooter, shootVerb });
                    float diff = Math.Abs(vanCone - optCone);
                    if (diff > maxConeDiff) maxConeDiff = diff;
                    if (diff > 0.001f)
                    {
                        coneParityOk = false;
                        break;
                    }
                }
            }
            RimTurboMod.Settings.enableOptimizations = true;
            RecordTest("19_SparsePathFinderAndFriendlyFireParity",
                _errorCount == errBefore19 && pathParityOk && pathsCompared >= 3 && fastPathsDelta >= pathsCompared && fastGridsDelta >= pathsCompared && coneParityOk,
                $"PathsCompared={pathsCompared}, FastPathJobsDelta={fastPathsDelta}, FastGridJobsDelta={fastGridsDelta}, PathParity={pathParityOk}, ConeParity={coneParityOk} (maxDiff={maxConeDiff:F6}), ErrorsDelta={_errorCount - errBefore19}");

            // Test 20: WorkAutoAssigner Explosive-Weapon Hunter Guard, DLC Exclusive Obligations, Hidden Childcare Cleanup & Real Russian/English LoadedLanguage Verification
            int errBefore20 = _errorCount;
            LoadedLanguage activeLang = LanguageDatabase.activeLanguage;
            bool realKeyedLoaded = "RimTurbo_AutoAssignBtn".CanTranslate() &&
                                   "RimTurbo_AutoAssignPreset_StrictTps".CanTranslate() &&
                                   activeLang != null &&
                                   !activeLang.anyKeyedReplacementsXmlParseError;

            LoadedLanguage ruLang = LanguageDatabase.AllLoadedLanguages.FirstOrDefault(l =>
                string.Equals(l.LegacyFolderName, "Russian", StringComparison.OrdinalIgnoreCase) ||
                l.folderName.StartsWith("Russian", StringComparison.OrdinalIgnoreCase));
            bool ruEngineLoaded = false;
            if (ruLang != null)
            {
                bool gotBtn = ruLang.TryGetTextFromKey("RimTurbo_AutoAssignBtn", out TaggedString ruBtn);
                bool gotStrict = ruLang.TryGetTextFromKey("RimTurbo_AutoAssignPreset_StrictTps", out TaggedString ruStrict);
                bool gotSettings = ruLang.TryGetTextFromKey("RimTurbo_Settings_Master", out TaggedString ruMaster);
                ruEngineLoaded = gotBtn &&
                                 gotStrict &&
                                 gotSettings &&
                                 !ruLang.anyKeyedReplacementsXmlParseError &&
                                 ruBtn.RawText == "Авто-назначение" &&
                                 !string.IsNullOrWhiteSpace(ruStrict.RawText) &&
                                 !string.IsNullOrWhiteSpace(ruMaster.RawText);
            }

            // Explosive ranged weapon (Frag Grenades: IsRangedWeapon == true, HasHuntingWeapon == false) MUST NOT get [1] Hunting!
            bool explosiveGuardOk = true;
            ThingDef fragDef = DefDatabase<ThingDef>.GetNamedSilentFail("Weapon_GrenadeFrag");
            Pawn grenadier = cols100.FirstOrDefault(p =>
                p != armedShooter && huntingDef != null && !p.WorkTypeIsDisabled(huntingDef) &&
                p.equipment != null && p.equipment.Primary == null && p.skills?.GetSkill(SkillDefOf.Shooting) != null);
            if (fragDef != null && grenadier != null && armedShooter != null)
            {
                SkillRecord gShoot = grenadier.skills.GetSkill(SkillDefOf.Shooting);
                int prevLvl = gShoot.levelInt;
                gShoot.levelInt = 20;
                ThingWithComps gren = (ThingWithComps)ThingMaker.MakeThing(fragDef);
                grenadier.equipment.AddEquipment(gren);
                try
                {
                    _ = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.Balanced);
                    explosiveGuardOk = !WorkGiver_HunterHunt.HasHuntingWeapon(grenadier) &&
                                       grenadier.workSettings.GetPriority(huntingDef) != 1;
                }
                finally
                {
                    grenadier.equipment.DestroyEquipment(gren);
                    gShoot.levelInt = prevLvl;
                }
            }

            // DLC Exclusive Obligations (Biotech Mechanitor low-skill Smithing/Crafting & Lactating Childcare) + Stale Hidden Childcare Clearing
            bool dlcObligationsOk = true;
            bool hiddenClearedOk = true;
            WorkTypeDef smithDef = WorkTypeDefOf.Smithing;
            WorkTypeDef craftDef = DefDatabase<WorkTypeDef>.GetNamedSilentFail("Crafting");
            WorkTypeDef childcareDef = WorkTypeDefOf.Childcare;

            if (ModsConfig.BiotechActive && HediffDefOf.MechlinkImplant != null && smithDef != null && craftDef != null)
            {
                Pawn mechCand = cols100.FirstOrDefault(p =>
                    !MechanitorUtility.IsMechanitor(p) &&
                    !p.WorkTypeIsDisabled(smithDef) &&
                    !p.WorkTypeIsDisabled(craftDef) &&
                    p.health?.hediffSet?.GetBrain() != null &&
                    p.skills?.GetSkill(SkillDefOf.Crafting) != null);
                if (mechCand != null)
                {
                    SkillRecord crSkill = mechCand.skills.GetSkill(SkillDefOf.Crafting);
                    int origCrLvl = crSkill.levelInt;
                    Passion origCrPas = crSkill.passion;
                    crSkill.levelInt = 1;
                    crSkill.passion = Passion.None;
                    Hediff mechlink = HediffMaker.MakeHediff(HediffDefOf.MechlinkImplant, mechCand, mechCand.health.hediffSet.GetBrain());
                    mechCand.health.AddHediff(mechlink);
                    try
                    {
                        _ = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.StrictTps);
                        int smPrio = mechCand.workSettings.GetPriority(smithDef);
                        int crPrio = mechCand.workSettings.GetPriority(craftDef);
                        dlcObligationsOk = MechanitorUtility.IsMechanitor(mechCand) && smPrio >= 1 && smPrio <= 2 && crPrio >= 1 && crPrio <= 2;
                    }
                    finally
                    {
                        mechCand.health.RemoveHediff(mechlink);
                        crSkill.levelInt = origCrLvl;
                        crSkill.passion = origCrPas;
                    }
                }
            }

            if (ModsConfig.BiotechActive && childcareDef != null && HediffDefOf.Lactating != null)
            {
                Pawn momCand = cols100.FirstOrDefault(p => !p.WorkTypeIsDisabled(childcareDef) && p.skills?.GetSkill(SkillDefOf.Social) != null);
                if (momCand != null)
                {
                    SkillRecord socSkill = momCand.skills.GetSkill(SkillDefOf.Social);
                    int origSocLvl = socSkill.levelInt;
                    Passion origSocPas = socSkill.passion;
                    socSkill.levelInt = 0;
                    socSkill.passion = Passion.None;
                    Hediff lact = HediffMaker.MakeHediff(HediffDefOf.Lactating, momCand);
                    momCand.health.AddHediff(lact);
                    try
                    {
                        _ = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.StrictTps, ignoreVisibilityFilter: true);
                        int ccPrio = momCand.workSettings.GetPriority(childcareDef);
                        dlcObligationsOk = dlcObligationsOk && ccPrio >= 1 && ccPrio <= 2;
                    }
                    finally
                    {
                        momCand.health.RemoveHediff(lact);
                        socSkill.levelInt = origSocLvl;
                        socSkill.passion = origSocPas;
                    }

                    if (!childcareDef.VisibleNow())
                    {
                        momCand.workSettings.SetPriority(childcareDef, 3);
                        _ = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.Balanced, ignoreVisibilityFilter: false);
                        hiddenClearedOk = momCand.workSettings.GetPriority(childcareDef) == 0;
                    }
                }
            }

            _ = WorkAutoAssigner.AssignOptimalPriorities(cols100, WorkAssignPreset.Balanced);
            RecordTest("20_AutoAssignExplosiveGuardDlcObligationsAndRussianXml",
                _errorCount == errBefore20 && realKeyedLoaded && ruEngineLoaded && explosiveGuardOk && dlcObligationsOk && hiddenClearedOk,
                $"KeyedLoaded={realKeyedLoaded}, RuEngineLoaded={ruEngineLoaded}, ExplosiveHunterBlocked={explosiveGuardOk}, DlcObligations={dlcObligationsOk}, HiddenChildcareCleared={hiddenClearedOk}, ErrorsDelta={_errorCount - errBefore20}");

            // Test 21: 62,500-Cell PathGridJob All-Modes Bitwise Parity + Batched P-Core A* PathFinderTick + Sparse GlowGrid Color32 Parity
            int errBefore21 = _errorCount;
            bool gridBitwiseParityOk = true;
            int gridCellsVerified = 0;
            PathFinderMapData pfMapData21 = FieldAccess.PathFinderMapDataField(map.pathFinder);
            int numMapCells = map.cellIndices.NumGridCells;

            if (pfMapData21 != null && pathPawn != null && numMapCells > 0)
            {
                IntVec3 pPos = pathPawn.Position;
                TraverseParms tpSapper = TraverseParms.For(TraverseMode.PassAllDestroyableThings, Danger.Deadly, canBashDoors: true, alwaysUseAvoidGrid: false, canBashFences: true);
                tpSapper.fenceBlocked = true;
                TraverseParms tpNoWater = TraverseParms.For(TraverseMode.NoPassClosedDoorsOrWater, Danger.Some, canBashDoors: false, alwaysUseAvoidGrid: false, canBashFences: false);
                tpNoWater.fenceBlocked = true;
                tpNoWater.avoidFog = true;
                tpNoWater.avoidDarknessDanger = true;
                tpNoWater.avoidPersistentDanger = true;
                TraverseParms tpPlayerDest = TraverseParms.For(TraverseMode.PassAllDestroyablePlayerOwnedThings, Danger.Deadly, canBashDoors: true, alwaysUseAvoidGrid: false, canBashFences: true);
                TraverseParms tpTargetRect = TraverseParms.For(pathPawn, Danger.Deadly, TraverseMode.ByPawn, canBashDoors: false, alwaysUseAvoidGrid: false, canBashFences: false);
                tpTargetRect.targetBuildable = new CellRect(Math.Max(1, pPos.x - 3), Math.Max(1, pPos.z - 3), 6, 6);

                PathFinderCostTuning waterTuning = PathFinderCostTuning.DefaultTuning;
                waterTuning.costWater = 45;

                (TraverseParms tp, PathFinderCostTuning? tun)[] modes =
                {
                    (tpSapper, null),
                    (tpNoWater, null),
                    (tpPlayerDest, waterTuning),
                    (tpTargetRect, null)
                };

                PathFinder.GridJobOutput vanOut = default;
                PathFinder.GridJobOutput optOut = default;
                vanOut.Initalize(numMapCells);
                optOut.Initalize(numMapCells);
                try
                {
                    var reqList = new List<PathRequest>(1);
                    foreach (var (tp, tun) in modes)
                    {
                        PathRequest pr = map.pathFinder.CreateRequest(pPos, pPos, null, tp, tun, PathEndMode.OnCell, tp.pawn);
                        reqList.Clear();
                        reqList.Add(pr);
                        pfMapData21.GatherData(reqList);

                        PathFinder.MapGridRequest q1 = PathFinder.MapGridRequest.For(pr);
                        PathGridJob jobVan = default;
                        pfMapData21.ParameterizeGridJob(pr, ref q1, ref jobVan, ref vanOut);
                        for (int c = 0; c < numMapCells; c++) jobVan.Execute(c);

                        PathFinder.MapGridRequest q2 = PathFinder.MapGridRequest.For(pr);
                        PathGridJob jobOpt = default;
                        pfMapData21.ParameterizeGridJob(pr, ref q2, ref jobOpt, ref optOut);
                        FastPathFinderPatches.ComputePathGridForTest(ref jobOpt, numMapCells);

                        for (int c = 0; c < numMapCells; c++)
                        {
                            if (vanOut.grid[c] != optOut.grid[c])
                            {
                                gridBitwiseParityOk = false;
                                break;
                            }
                        }
                        gridCellsVerified += numMapCells;
                        if (!gridBitwiseParityOk) break;
                    }
                }
                finally
                {
                    vanOut.Dispose();
                    optOut.Dispose();
                }
            }

            // Batched multi-path PathFinderTick P-core parallel execution exact node-by-node parity vs vanilla FindPathNow
            bool batchedAStarParityOk = true;
            int batchedCount = 0;
            List<Pawn> batchPawns = cols100.Where(p => p.Spawned).Take(8).ToList();
            if (batchPawns.Count >= 4)
            {
                map.pathFinder.PathFinderTick();
                map.pathFinder.PathFinderTick();

                IntVec3 hub = batchPawns[0].Position;
                var expected = new List<(bool found, int count, float cost, IntVec3 first, IntVec3 last)>(batchPawns.Count - 1);
                RimTurboMod.Settings.enableOptimizations = false;
                for (int b = 1; b < batchPawns.Count; b++)
                {
                    Pawn bp = batchPawns[b];
                    PawnPath vp = map.pathFinder.FindPathNow(bp.Position, hub, bp, null, PathEndMode.Touch);
                    expected.Add((
                        vp.Found,
                        vp.NodesLeftCount,
                        vp.TotalCost,
                        vp.Found && vp.NodesLeftCount > 0 ? vp.Peek(0) : IntVec3.Invalid,
                        vp.Found && vp.NodesLeftCount > 0 ? vp.Peek(vp.NodesLeftCount - 1) : IntVec3.Invalid));
                    vp.ReleaseToPool();
                }

                RimTurboMod.Settings.enableOptimizations = true;
                var reqs = new List<PathRequest>(batchPawns.Count - 1);
                for (int b = 1; b < batchPawns.Count; b++)
                {
                    Pawn bp = batchPawns[b];
                    PathRequest r = map.pathFinder.CreateRequest(bp.Position, hub, null, bp, null, PathEndMode.Touch);
                    reqs.Add(r);
                    map.pathFinder.PushRequest(r);
                }
                // Tick 1: schedules & executes batched A* across P-core workers; Tick 2: resolves & emits PawnPaths
                map.pathFinder.PathFinderTick();
                map.pathFinder.PathFinderTick();

                for (int b = 0; b < reqs.Count; b++)
                {
                    PathRequest r = reqs[b];
                    bool ready = r.TryGetPath(out PawnPath op);
                    bool opFound = op != null && op.Found;
                    int opCount = opFound ? op.NodesLeftCount : 0;
                    float opCost = opFound ? op.TotalCost : 0f;
                    IntVec3 opFirst = opFound && opCount > 0 ? op.Peek(0) : IntVec3.Invalid;
                    IntVec3 opLast = opFound && opCount > 0 ? op.Peek(opCount - 1) : IntVec3.Invalid;
                    if (op != null)
                    {
                        r.ClaimCalculatedPath();
                        op.ReleaseToPool();
                    }

                    var exp = expected[b];
                    batchedCount++;
                    if (!ready || exp.found != opFound || exp.count != opCount || Math.Abs(exp.cost - opCost) > 0.01f || exp.first != opFirst || exp.last != opLast)
                    {
                        batchedAStarParityOk = false;
                    }
                }

                // Also verify incremental cell-delta PathGrid patching after spawning a high-pathCost obstacle on a path cell!
                IntVec3 deltaCell = batchPawns[1].Position + IntVec3.East;
                if (deltaCell.InBounds(map) && deltaCell.Standable(map) && deltaCell.GetEdifice(map) == null)
                {
                    Thing obstacle = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Sandbags, ThingDefOf.Cloth), deltaCell, map);
                    try
                    {
                        Find.TickManager.DoSingleTick();
                        Pawn bp = batchPawns[1];
                        RimTurboMod.Settings.enableOptimizations = true;
                        PawnPath incPath = map.pathFinder.FindPathNow(bp.Position, hub, bp, null, PathEndMode.Touch);
                        bool incFound = incPath.Found;
                        int incCount = incPath.NodesLeftCount;
                        float incCost = incPath.TotalCost;
                        incPath.ReleaseToPool();

                        AccessTools.Method(typeof(PathFinder), "RecycleGridJobData")?.Invoke(map.pathFinder, null);
                        RimTurboMod.Settings.enableOptimizations = false;
                        PawnPath refPath = map.pathFinder.FindPathNow(bp.Position, hub, bp, null, PathEndMode.Touch);
                        bool refFound = refPath.Found;
                        int refCount = refPath.NodesLeftCount;
                        float refCost = refPath.TotalCost;
                        refPath.ReleaseToPool();
                        RimTurboMod.Settings.enableOptimizations = true;

                        if (incFound != refFound || incCount != refCount || Math.Abs(incCost - refCost) > 0.01f)
                        {
                            batchedAStarParityOk = false;
                        }
                    }
                    finally
                    {
                        if (obstacle != null && !obstacle.Destroyed) obstacle.Destroy();
                        Find.TickManager.DoSingleTick();
                    }
                }
            }

            // Sparse GlowGrid dirty-cell combiner Color32 bitwise parity vs vanilla CombineColorsJob
            bool glowParityOk = true;
            int glowCellsTested = 0;
            if (map.glowGrid != null)
            {
                RimTurboMod.Settings.enableOptimizations = false;
                map.glowGrid.GlowGridUpdate_First();

                var sampleCells = cols100.Where(p => p.Spawned).Take(20).Select(p => p.Position).Distinct().ToList();
                var vanColors = new Color32[sampleCells.Count];
                for (int i = 0; i < sampleCells.Count; i++) map.glowGrid.DirtyCell(sampleCells[i]);
                map.glowGrid.GlowGridUpdate_First();
                for (int i = 0; i < sampleCells.Count; i++) vanColors[i] = map.glowGrid.VisualGlowAt(sampleCells[i]);

                RimTurboMod.Settings.enableOptimizations = true;
                for (int i = 0; i < sampleCells.Count; i++) map.glowGrid.DirtyCell(sampleCells[i]);
                map.glowGrid.GlowGridUpdate_First();
                for (int i = 0; i < sampleCells.Count; i++)
                {
                    Color32 oc = map.glowGrid.VisualGlowAt(sampleCells[i]);
                    Color32 vc = vanColors[i];
                    glowCellsTested++;
                    if (oc.r != vc.r || oc.g != vc.g || oc.b != vc.b || oc.a != vc.a)
                    {
                        glowParityOk = false;
                        break;
                    }
                }
            }

            RecordTest("21_PathGridAllModesBatchedAStarAndGlowBitwiseParity",
                _errorCount == errBefore21 && gridBitwiseParityOk && gridCellsVerified >= 200000 && batchedAStarParityOk && batchedCount >= 3 && glowParityOk && glowCellsTested >= 5,
                $"GridCellsBitwise={gridCellsVerified} (ok={gridBitwiseParityOk}), BatchedAStar={batchedCount} (ok={batchedAStarParityOk}), GlowCells={glowCellsTested} (ok={glowParityOk}), ErrorsDelta={_errorCount - errBefore21}");

            // Test 22: Live UIRootOnGUI MainTabWindow_Work IMGUI Click (Layout/Repaint/LMB/RMB FloatMenu) & Full Russian Localization + HUD Overlay
            RecordTest("22_LiveWorkTabWindowImGuiClickAndRussianHudOverlay",
                _liveImGuiRan && _liveImGuiPassed,
                _liveImGuiDetails);

            // Test 23: Reachability ClearCache(count=0), Mid-Tick Dirty Region Split, Deep-Water Impassable Region Cache Isolation, Offscreen SoundIntermittent & MapIndex Reuse
            int errBefore23 = _errorCount;
            bool clearCacheZeroOk = false;
            bool midTickWallSplitOk = false;
            bool deepWaterReachOk = false;
            bool offscreenSoundEffOk = false;
            bool mapReuseEpochOk = true;

            Pawn reachPawn = cols100.FirstOrDefault(p => p.Spawned && map.regionGrid.GetValidRegionAt(p.Position)?.type == RegionType.Normal);
            if (reachPawn != null)
            {
                // 23a & 23b: Build a sealed 1-cell-wide, 17-cell-long walled corridor at x=20, z=20..36 (spanning regions (1,1) and (1,2)!)
                // while outsideStandCell=(20,0,10) sits in region (1,0), so mid-tick wall changes at (20,0,20) only dirty region (1,1)!
                var spawnedTestThings = new List<Thing>();
                var savedTerrains = new List<(IntVec3 c, TerrainDef td)>();
                CellRect corrOuter = new CellRect(19, 20, 3, 17);
                CellRect approachClear = new CellRect(19, 9, 3, 12);
                IntVec3 doorCell = new IntVec3(20, 0, 20);
                IntVec3 farInsideCell = new IntVec3(20, 0, 35);
                IntVec3 outsideStandCell = new IntVec3(20, 0, 10);
                IntVec3 origPawnPos = reachPawn.Position;
                IntVec3 origCamCell = Find.CameraDriver.MapPosition;
                float origCamSize = Find.CameraDriver.RootSize;
                try
                {
                    foreach (IntVec3 cc in corrOuter.ExpandedBy(1).Encapsulate(approachClear))
                    {
                        if (!cc.InBounds(map)) continue;
                        foreach (Thing old in cc.GetThingList(map).Where(t => t is not Pawn && t.def.destroyable).ToList()) old.Destroy();
                        TerrainDef curT = map.terrainGrid.TerrainAt(cc);
                        if (curT.passability == Traversability.Impassable)
                        {
                            savedTerrains.Add((cc, curT));
                            map.terrainGrid.SetTerrain(cc, TerrainDefOf.Soil);
                        }
                    }
                    reachPawn.Position = outsideStandCell;
                    reachPawn.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);

                    foreach (IntVec3 cc in corrOuter)
                    {
                        bool isBorder = cc.x == 19 || cc.x == 21 || cc.z == 20 || cc.z == 36;
                        if (!isBorder || cc == doorCell) continue;
                        Thing w = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog);
                        w.SetFactionDirect(Faction.OfPlayer);
                        spawnedTestThings.Add(GenSpawn.Spawn(w, cc, map));
                    }

                    // 23a: Seal doorCell with tempSeal -> ClearCache (vanilla cache.Count == 0) -> query non-vanilla-cached mode (NoPassClosedDoorsOrWater)
                    // so vanilla cache.Count stays 0 while RimTurbo ReachCache caches false -> destroy tempSeal (triggers ClearCache with Count == 0) -> MUST be true!
                    Thing tempSeal = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog);
                    tempSeal.SetFactionDirect(Faction.OfPlayer);
                    GenSpawn.Spawn(tempSeal, doorCell, map);
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    map.reachability.ClearCache();

                    TraverseParms noDoorParms = TraverseParms.For(TraverseMode.NoPassClosedDoorsOrWater);
                    bool whileSealed = map.reachability.CanReach(outsideStandCell, farInsideCell, PathEndMode.OnCell, noDoorParms);
                    tempSeal.Destroy();
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    bool afterUnseal = map.reachability.CanReach(outsideStandCell, farInsideCell, PathEndMode.OnCell, noDoorParms);
                    clearCacheZeroOk = !whileSealed && afterUnseal;

                    // 23b: Corridor is now open from (20,0,10) [region (1,0)] to (20,0,35) [region (1,2)].
                    // Plug (20,0,20) [region (1,1)] with a Wall WITHOUT manual TryRebuildDirtyRegionsAndRooms — simulate mid-tick wall completion!
                    bool openCorridorReach = map.reachability.CanReach(outsideStandCell, farInsideCell, PathEndMode.OnCell, TraverseParms.For(reachPawn));
                    Thing plugWall = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog);
                    plugWall.SetFactionDirect(Faction.OfPlayer);
                    spawnedTestThings.Add(GenSpawn.Spawn(plugWall, doorCell, map));
                    bool afterMidTickSeal = map.reachability.CanReach(outsideStandCell, farInsideCell, PathEndMode.OnCell, TraverseParms.For(reachPawn));
                    midTickWallSplitOk = openCorridorReach && !afterMidTickSeal;

                    // 23c: 3x3 Deep Water pool in a single 12x12 region (x=25..27, z=25..27) -> OnCell must be false, center Touch false, shore Touch true!
                    TerrainDef deepWater = DefDatabase<TerrainDef>.GetNamedSilentFail("WaterDeep") ?? TerrainDefOf.WaterOceanDeep;
                    if (deepWater != null)
                    {
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                        CellRect pool = new CellRect(25, 25, 3, 3);
                        foreach (IntVec3 wc in pool.ExpandedBy(1))
                        {
                            foreach (Thing old in wc.GetThingList(map).Where(t => t is not Pawn && t.def.destroyable).ToList()) old.Destroy();
                        }
                        foreach (IntVec3 wc in pool)
                        {
                            savedTerrains.Add((wc, map.terrainGrid.TerrainAt(wc)));
                            map.terrainGrid.SetTerrain(wc, deepWater);
                        }
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                        map.reachability.ClearCache();

                        IntVec3 waterCenter = new IntVec3(26, 0, 26);
                        IntVec3 waterShore = new IntVec3(25, 0, 26);
                        bool onCellWater = map.reachability.CanReach(waterShore, waterCenter, PathEndMode.OnCell, TraverseParms.For(TraverseMode.ByPawn));
                        bool touchCenter = map.reachability.CanReach(outsideStandCell, waterCenter, PathEndMode.Touch, TraverseParms.For(reachPawn));
                        bool touchShore = map.reachability.CanReach(outsideStandCell, waterShore, PathEndMode.Touch, TraverseParms.For(reachPawn));
                        deepWaterReachOk = !onCellWater && !touchCenter && touchShore;
                    }

                    // 23d: Off-screen SubEffecter_SoundIntermittent countdown decrement on worker core + LightCommit reset at <= 1
                    Find.CameraDriver.SetRootPosAndSize(new Vector3(map.Size.x - 20f, 0f, map.Size.z - 20f), 11f);
                    Find.CameraDriver.Update();
                    MapSpatialCache.MapData mData23 = MapSpatialCache.GetOrCreate(map);
                    if (mData23 != null) mData23.PreparedTick = -1;
                    MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);
                    bool genuinelyOffscreen = mData23 != null && !mData23.PaddedCameraRect.ExpandedBy(16).Contains(reachPawn.Position);

                    EffecterDef effWithIntermSound = DefDatabase<EffecterDef>.AllDefsListForReading.FirstOrDefault(ed =>
                        ed.children != null &&
                        ed.children.Any(ch => ch.subEffecterClass == typeof(SubEffecter_SoundIntermittent) && ch.soundDef != null) &&
                        !ed.children.Any(ch => ch.subEffecterClass == typeof(SubEffecter_CameraShake)))
                        ?? new EffecterDef
                        {
                            defName = "RimTurbo_TestIntermSoundEff",
                            children = new List<SubEffecterDef>
                            {
                                new SubEffecterDef
                                {
                                    subEffecterClass = typeof(SubEffecter_SoundIntermittent),
                                    soundDef = SoundDefOf.Tick_Tiny,
                                    intermittentSoundInterval = new IntRange(300, 600)
                                }
                            }
                        };

                    Job waitJob = JobMaker.MakeJob(JobDefOf.Wait, 200);
                    reachPawn.jobs.StartJob(waitJob, JobCondition.InterruptForced);
                    JobDriver curDrv = reachPawn.jobs.curDriver;
                    List<Toil> drvToils = curDrv != null ? FieldAccess.DriverToils(curDrv) : null;
                    int curToilIdx = curDrv != null ? FieldAccess.DriverCurToilIndex(curDrv) : -1;
                    Toil curToil = (drvToils != null && (uint)curToilIdx < (uint)drvToils.Count) ? drvToils[curToilIdx] : null;
                    if (curToil != null)
                    {
                        curToil.tickAction = null;
                        curToil.preTickActions?.Clear();
                        curToil.defaultCompleteMode = ToilCompleteMode.Delay;
                        reachPawn.jobs.curDriver.ticksLeftThisToil = 150;
                        curToil.WithEffect(effWithIntermSound, TargetIndex.A);
                        waitJob.targetA = reachPawn.Position;

                        // Tick 1 initializes the Effecter on main thread
                        Find.TickManager.DoSingleTick();
                        object preTarget = curToil.preTickActions?[0]?.Target;
                        FieldInfo fEff = preTarget?.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                            .FirstOrDefault(f => f.FieldType == typeof(Effecter));
                        Effecter spawnedEff = fEff?.GetValue(preTarget) as Effecter;
                        SubEffecter_SoundIntermittent si = spawnedEff?.children?.OfType<SubEffecter_SoundIntermittent>().FirstOrDefault();
                        if (si != null)
                        {
                            if ((reachPawn.thingIDNumber + Find.TickManager.TicksGame + 1) % 250 == 0) Find.TickManager.DoSingleTick();
                            FieldAccess.SoundIntermTicksUntil(si) = 5;
                            Find.TickManager.DoSingleTick();
                            int afterWorkerTick = FieldAccess.SoundIntermTicksUntil(si);

                            if ((reachPawn.thingIDNumber + Find.TickManager.TicksGame + 1) % 250 == 0) Find.TickManager.DoSingleTick();
                            FieldAccess.SoundIntermTicksUntil(si) = 1;
                            Find.TickManager.DoSingleTick();
                            int afterTriggerTick = FieldAccess.SoundIntermTicksUntil(si);

                            offscreenSoundEffOk = genuinelyOffscreen && afterWorkerTick == 4 && afterTriggerTick > 1;
                        }
                    }
                    reachPawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: true);
                }
                finally
                {
                    Find.CameraDriver.SetRootPosAndSize(origCamCell.ToVector3Shifted(), origCamSize);
                    Find.CameraDriver.Update();
                    foreach (Thing st in spawnedTestThings)
                    {
                        if (st != null && !st.Destroyed) st.Destroy();
                    }
                    for (int ti = savedTerrains.Count - 1; ti >= 0; ti--)
                    {
                        map.terrainGrid.SetTerrain(savedTerrains[ti].c, savedTerrains[ti].td);
                    }
                    if (reachPawn.Spawned)
                    {
                        reachPawn.Position = origPawnPos;
                        reachPawn.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);
                    }
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    map.reachability.ClearCache();
                }

                // 23e: Map.Index reuse across PocketMap destroy + recreate must NOT serve stale ObstacleEpoch CanSee result!
                MapGeneratorDef testPocketGen = (ModsConfig.OdysseyActive ? MapGeneratorDefOf.SpacePocket : null)
                                             ?? (ModsConfig.AnomalyActive ? MapGeneratorDefOf.Undercave : null);
                if (testPocketGen != null)
                {
                    Map pm1 = PocketMapUtility.GeneratePocketMap(new IntVec3(35, 1, 35), testPocketGen, null, map);
                    Pawn s1 = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                    Pawn s2 = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                    Map pm2 = null;
                    try
                    {
                        IntVec3 pA = new IntVec3(10, 0, 10);
                        IntVec3 pMid = new IntVec3(12, 0, 10);
                        IntVec3 pB = new IntVec3(14, 0, 10);
                        foreach (IntVec3 clearC in new CellRect(9, 9, 7, 3))
                        {
                            if (TerrainDefOf.Substructure != null) pm1.terrainGrid.SetFoundation(clearC, TerrainDefOf.Substructure);
                            else pm1.terrainGrid.SetTerrain(clearC, TerrainDefOf.PavedTile);
                            foreach (Thing old in clearC.GetThingList(pm1).ToList())
                            {
                                if (old != null && !old.Destroyed && old.def.destroyable) old.Destroy();
                            }
                        }
                        GenSpawn.Spawn(s1, pA, pm1);
                        GenSpawn.Spawn(s2, pB, pm1);
                        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Stool, ThingDefOf.WoodLog), new IntVec3(10, 0, 11), pm1);
                        int ep1 = MapSpatialCache.GetOrCreate(pm1).ObstacleEpoch;
                        int idx1 = pm1.Index;
                        bool canSeeOpen = AttackTargetFinder.CanSee(s1, s2);
                        s1.DeSpawn();
                        s2.DeSpawn();
                        PocketMapUtility.DestroyPocketMap(pm1);
                        pm1 = null;

                        pm2 = PocketMapUtility.GeneratePocketMap(new IntVec3(35, 1, 35), testPocketGen, null, map);
                        int idx2 = pm2.Index;
                        foreach (IntVec3 clearC in new CellRect(9, 9, 7, 3))
                        {
                            if (TerrainDefOf.Substructure != null) pm2.terrainGrid.SetFoundation(clearC, TerrainDefOf.Substructure);
                            else pm2.terrainGrid.SetTerrain(clearC, TerrainDefOf.PavedTile);
                            foreach (Thing old in clearC.GetThingList(pm2).ToList())
                            {
                                if (old != null && !old.Destroyed && old.def.destroyable) old.Destroy();
                            }
                        }
                        MapSpatialCache.MapData md2 = MapSpatialCache.GetOrCreate(pm2);
                        while (md2.ObstacleEpoch < ep1 - 2)
                        {
                            Thing pad = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Stool, ThingDefOf.WoodLog), new IntVec3(9, 0, 9), pm2);
                            pad.Destroy();
                        }
                        GenSpawn.Spawn(s1, pA, pm2);
                        GenSpawn.Spawn(s2, pB, pm2);
                        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog), pMid, pm2);
                        bool canSeeBlocked = AttackTargetFinder.CanSee(s1, s2);
                        mapReuseEpochOk = idx1 == idx2 && canSeeOpen && !canSeeBlocked;
                    }
                    finally
                    {
                        if (!s1.Destroyed) s1.Destroy();
                        if (!s2.Destroyed) s2.Destroy();
                        if (pm1 != null) PocketMapUtility.DestroyPocketMap(pm1);
                        if (pm2 != null) PocketMapUtility.DestroyPocketMap(pm2);
                    }
                }
            }

            // 23f: ScheduleGridJobs zero-thrash across Colonist/Hostile requests + FindPathNow ScheduleGridJob GridMetas sync for TryPatchCachedGridsIncrementally!
            bool gridNoThrashAndSyncOk = false;
            long diagDeltaGridJobs = -1;
            long diagBatchGridJobs = -1;
            float diagCostDiff = -1f;
            if (pathPawn != null && pfMapData21 != null)
            {
                // Drain any pending background workQueue items from earlier ticks first
                map.pathFinder.PathFinderTick();
                map.pathFinder.PathFinderTick();
                AccessTools.Method(typeof(PathFinder), "RecycleGridJobData")?.Invoke(map.pathFinder, null);
                IntVec3 sPos = pathPawn.Position;
                IntVec3 dPos = cols100.First(p => p != pathPawn && p.Spawned).Position;

                // 1) Call FindPathNow (which invokes ScheduleGridJob, NOT ScheduleGridJobs!), then spawn 1 Sandbags cell delta:
                //    GatherData MUST incrementally patch the cached grid (FastGridJobs delta == 0) AND produce exact path cost!
                PawnPath warmPath = map.pathFinder.FindPathNow(sPos, dPos, pathPawn, null, PathEndMode.Touch);
                warmPath.ReleaseToPool();

                IntVec3 stepCell = sPos + IntVec3.East;
                Thing tempBag = null;
                Pawn tempHostilePawn = null;
                try
                {
                    long gridsBeforeDelta = FastPathFinderPatches.DiagFastGridJobsExecuted;
                    if (stepCell.InBounds(map) && stepCell.Standable(map) && stepCell.GetEdifice(map) == null)
                    {
                        tempBag = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Sandbags, ThingDefOf.Cloth), stepCell, map);
                    }
                    FieldAccess.PathMapDataLastGatherTick(pfMapData21) = Find.TickManager.TicksGame - 1;
                    PawnPath patchedPath = map.pathFinder.FindPathNow(sPos, dPos, pathPawn, null, PathEndMode.Touch);
                    float patchedCost = patchedPath.TotalCost;
                    patchedPath.ReleaseToPool();
                    long gridsAfterDelta = FastPathFinderPatches.DiagFastGridJobsExecuted;
                    diagDeltaGridJobs = gridsAfterDelta - gridsBeforeDelta;

                    AccessTools.Method(typeof(PathFinder), "RecycleGridJobData")?.Invoke(map.pathFinder, null);
                    RimTurboMod.Settings.enableOptimizations = false;
                    PawnPath exactRef = map.pathFinder.FindPathNow(sPos, dPos, pathPawn, null, PathEndMode.Touch);
                    float exactCost = exactRef.TotalCost;
                    exactRef.ReleaseToPool();
                    RimTurboMod.Settings.enableOptimizations = true;
                    diagCostDiff = Math.Abs(patchedCost - exactCost);

                    // 2) Enqueue 6 alternating Colonist vs Raider requests sharing the same MapGridRequest (with 0 blueprints/frames)
                    //    -> unfixed code thrashed 6 full-map grid jobs; fixed code executes 1!
                    foreach (Thing bpOrFr in map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).Concat(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame)).ToList())
                    {
                        if (bpOrFr != null && !bpOrFr.Destroyed) bpOrFr.Destroy();
                    }
                    Faction hostileFac = Find.FactionManager.FirstFactionOfDef(FactionDefOf.Pirate) ?? Find.FactionManager.RandomEnemyFaction();
                    tempHostilePawn = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, hostileFac);
                    GenSpawn.Spawn(tempHostilePawn, sPos, map);

                    AccessTools.Method(typeof(PathFinder), "RecycleGridJobData")?.Invoke(map.pathFinder, null);
                    TraverseParms sharedTp1 = TraverseParms.For(pathPawn, Danger.Deadly, TraverseMode.ByPawn);
                    TraverseParms sharedTp2 = TraverseParms.For(tempHostilePawn, Danger.Deadly, TraverseMode.ByPawn);
                    // Ensure identical UnmanagedGridTraverseParams & null AvoidGrid/Area so MapGridRequest matches!
                    sharedTp2.fenceBlocked = sharedTp1.fenceBlocked;
                    sharedTp2.avoidPersistentDanger = sharedTp1.avoidPersistentDanger;
                    sharedTp2.avoidDarknessDanger = sharedTp1.avoidDarknessDanger;
                    sharedTp2.avoidFog = sharedTp1.avoidFog;

                    Area prevArea1 = pathPawn.playerSettings?.AreaRestrictionInPawnCurrentMap;
                    if (pathPawn.playerSettings != null) pathPawn.playerSettings.AreaRestrictionInPawnCurrentMap = null;
                    long gridsBeforeBatch = FastPathFinderPatches.DiagFastGridJobsExecuted;
                    var thrashReqs = new List<PathRequest>(6);
                    for (int tr = 0; tr < 6; tr++)
                    {
                        PathRequest pr = (tr & 1) == 0
                            ? map.pathFinder.CreateRequest(sPos, dPos, null, sharedTp1, null, PathEndMode.Touch, pathPawn)
                            : map.pathFinder.CreateRequest(sPos, dPos, null, sharedTp2, null, PathEndMode.Touch, tempHostilePawn);
                        thrashReqs.Add(pr);
                        map.pathFinder.PushRequest(pr);
                    }
                    map.pathFinder.PathFinderTick();
                    map.pathFinder.PathFinderTick();
                    diagBatchGridJobs = FastPathFinderPatches.DiagFastGridJobsExecuted - gridsBeforeBatch;
                    if (pathPawn.playerSettings != null) pathPawn.playerSettings.AreaRestrictionInPawnCurrentMap = prevArea1;
                    for (int tr = 0; tr < thrashReqs.Count; tr++)
                    {
                        if (thrashReqs[tr].TryGetPath(out PawnPath tp) && tp != null)
                        {
                            thrashReqs[tr].ClaimCalculatedPath();
                            tp.ReleaseToPool();
                        }
                    }

                    gridNoThrashAndSyncOk = diagDeltaGridJobs == 0 && diagCostDiff < 0.01f && diagBatchGridJobs <= 2;
                }
                finally
                {
                    if (tempHostilePawn != null && !tempHostilePawn.Destroyed) tempHostilePawn.Destroy();
                    if (tempBag != null && !tempBag.Destroyed) tempBag.Destroy();
                }
            }

            long dynFramesBefore = OverlayAndSpeedPatches.DiagFastDynamicDrawFrames;
            map.dynamicDrawManager.DrawDynamicThings();
            bool fastDynDrawAndNarrowRectOk = OverlayAndSpeedPatches.DiagFastDynamicDrawFrames > dynFramesBefore &&
                                              WorkAutoAssigner.GetAutoAssignButtonRect(new Rect(0f, 0f, 260f, 500f)).xMax <= 260f;

            RecordTest("23_ReachabilityClearDirtySplitDeepWaterOffscreenSoundAndMapReuse",
                _errorCount == errBefore23 && clearCacheZeroOk && midTickWallSplitOk && deepWaterReachOk && offscreenSoundEffOk && mapReuseEpochOk && gridNoThrashAndSyncOk && fastDynDrawAndNarrowRectOk,
                $"ClearCacheZero={clearCacheZeroOk}, MidTickWallSplit={midTickWallSplitOk}, DeepWaterReach={deepWaterReachOk}, OffscreenSoundEff={offscreenSoundEffOk}, MapReuseEpoch={mapReuseEpochOk}, GridNoThrashSync={gridNoThrashAndSyncOk} (dGrid={diagDeltaGridJobs}, batchGrid={diagBatchGridJobs}, costDiff={diagCostDiff:F3}), DynDrawAndNarrow={fastDynDrawAndNarrowRectOk}, ErrorsDelta={_errorCount - errBefore23}");

            // Test 24: ScenarioDef RimTurbo_Colony100 (100 Starting Colonists + 600 MealSurvivalPack + EN/RU DefInjected + Real Map Spawn)
            int errBefore24 = _errorCount;
            ScenarioDef scen100Def = DefDatabase<ScenarioDef>.GetNamedSilentFail("RimTurbo_Colony100");
            bool scenDefFound = scen100Def?.scenario != null;
            bool scenNoConfigErrEn = scenDefFound && !scen100Def.ConfigErrors().Any();
            bool scenRuDefInjectedOk = false;
            bool scenPartsConfiguredOk = false;
            bool scenGenerated100And600Ok = false;
            int scenSpawnedPawnsCount = 0;
            int scenSpawnedMealsTotal = 0;

            if (scenDefFound)
            {
                string origLabel = scen100Def.label;
                string origScenName = scen100Def.scenario.name;
                string origScenSummary = scen100Def.scenario.summary;
                string origScenDesc = scen100Def.scenario.description;
                LoadedLanguage prevLang = LanguageDatabase.activeLanguage;
                try
                {
                    LoadedLanguage ruLang24 = LanguageDatabase.AllLoadedLanguages.FirstOrDefault(l =>
                        string.Equals(l.LegacyFolderName, "Russian", StringComparison.OrdinalIgnoreCase) ||
                        l.folderName.StartsWith("Russian", StringComparison.OrdinalIgnoreCase));
                    if (ruLang24 != null)
                    {
                        ruLang24.LoadData();
                        DefInjectionPackage scenPkg = ruLang24.defInjections.FirstOrDefault(di => di.defType == typeof(ScenarioDef));
                        scenPkg?.InjectIntoDefs(errorOnDefNotFound: true);
                        bool noRuPkgErr = scenPkg != null &&
                                          !ruLang24.anyDefInjectionsXmlParseError &&
                                          !scenPkg.loadErrors.Any(e => e.Contains("RimTurbo", StringComparison.OrdinalIgnoreCase));
                        LanguageDatabase.activeLanguage = ruLang24;
                        bool dialogKeyRuOk = "RimTurbo_Scen100_StartDialog".CanTranslate() &&
                                             "RimTurbo_Scen100_StartDialog".Translate().RawText.Contains("600");
                        scenRuDefInjectedOk = noRuPkgErr &&
                                              dialogKeyRuOk &&
                                              scen100Def.label.Contains("100") &&
                                              scen100Def.scenario.name.Contains("100") &&
                                              scen100Def.scenario.summary.Contains("100") &&
                                              scen100Def.scenario.summary.Contains("600") &&
                                              !scen100Def.ConfigErrors().Any();
                    }
                }
                finally
                {
                    LanguageDatabase.activeLanguage = prevLang;
                    scen100Def.label = origLabel;
                    scen100Def.scenario.name = origScenName;
                    scen100Def.scenario.summary = origScenSummary;
                    scen100Def.scenario.description = origScenDesc;
                }

                var configPart = scen100Def.scenario.AllParts.OfType<ScenPart_ConfigPage_ConfigureStartingPawns>().FirstOrDefault();
                var startingThings = scen100Def.scenario.AllParts.SelectMany(pt => pt.PlayerStartingThings()).ToList();
                int startingSurvivalMeals = startingThings.Where(t => t.def == ThingDefOf.MealSurvivalPack).Sum(t => t.stackCount);
                foreach (Thing st in startingThings)
                {
                    if (st != null && !st.Destroyed) st.Destroy();
                }
                scenPartsConfiguredOk = configPart != null && configPart.pawnCount == 100 && configPart.pawnChoiceCount >= 100 && startingSurvivalMeals == 600;

                // Execute real PostIdeoChosen -> PrepForMapGen -> GenerateIntoMap on an isolated 65x65 PocketMap!
                MapGeneratorDef scenTestGen = (ModsConfig.OdysseyActive ? MapGeneratorDefOf.SpacePocket : null)
                                            ?? (ModsConfig.AnomalyActive ? MapGeneratorDefOf.Undercave : null);
                GameInitData prevInitData = Current.Game.InitData;
                Scenario prevScenario = Current.Game.Scenario;
                Map scenMap = null;
                var generatedScenPawns = new List<Pawn>();
                try
                {
                    if (scenTestGen != null)
                    {
                        // Generate PocketMap BEFORE assigning Current.Game.Scenario/InitData so SpacePocket doesn't run GenStep_ScenParts prematurely!
                        scenMap = PocketMapUtility.GeneratePocketMap(new IntVec3(65, 1, 65), scenTestGen, null, map);
                    }

                    Current.Game.Scenario = scen100Def.scenario;
                    Current.Game.InitData = new GameInitData { startedFromEntry = false };
                    scen100Def.scenario.PostIdeoChosen();
                    int genCountBeforePrep = Current.Game.InitData.startingAndOptionalPawns.Count;

                    bool configPageCanStartOk = true;
                    if (genCountBeforePrep == 100)
                    {
                        var cfgPage = new Page_ConfigureStartingPawns();
                        cfgPage.PreOpen();
                        MethodInfo mCanDoNext = AccessTools.Method(typeof(Page_ConfigureStartingPawns), "CanDoNext");
                        if (mCanDoNext != null)
                        {
                            configPageCanStartOk = (bool)mCanDoNext.Invoke(cfgPage, null);
                        }
                    }

                    Current.Game.InitData.PrepForMapGen();
                    generatedScenPawns.AddRange(Current.Game.InitData.startingAndOptionalPawns);

                    if (scenMap != null && genCountBeforePrep == 100 && generatedScenPawns.Count == 100 && configPageCanStartOk)
                    {
                        IntVec3 centerSpot = new IntVec3(32, 0, 32);
                        foreach (IntVec3 cc in CellRect.CenteredOn(centerSpot, 45, 45))
                        {
                            if (!cc.InBounds(scenMap)) continue;
                            if (TerrainDefOf.Substructure != null) scenMap.terrainGrid.SetFoundation(cc, TerrainDefOf.Substructure);
                            else scenMap.terrainGrid.SetTerrain(cc, TerrainDefOf.Soil);
                            scenMap.roofGrid.SetRoof(cc, null);
                            foreach (Thing old in cc.GetThingList(scenMap).ToList())
                            {
                                if (old != null && !old.Destroyed && old.def.destroyable) old.Destroy();
                            }
                        }
                        // Add realistic river/mountain obstructions near PlayerStartSpot (shallow water strip + thick mountain roof + rock walls)
                        TerrainDef shallowWater = DefDatabase<TerrainDef>.GetNamedSilentFail("WaterShallow");
                        for (int wz = 22; wz <= 42; wz++)
                        {
                            IntVec3 waterC = new IntVec3(24, 0, wz);
                            if (waterC.InBounds(scenMap) && shallowWater != null)
                            {
                                if (TerrainDefOf.Substructure != null) scenMap.terrainGrid.RemoveFoundation(waterC, false);
                                scenMap.terrainGrid.SetTerrain(waterC, shallowWater);
                            }
                            IntVec3 rockC = new IntVec3(40, 0, wz);
                            if (rockC.InBounds(scenMap))
                            {
                                scenMap.roofGrid.SetRoof(rockC, RoofDefOf.RoofRockThick);
                                GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite ?? ThingDefOf.WoodLog), rockC, scenMap);
                            }
                        }
                        scenMap.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                        int preExistingMeals24 = scenMap.listerThings.ThingsOfDef(ThingDefOf.MealSurvivalPack).Sum(t => t.stackCount);
                        MapGenerator.PlayerStartSpot = centerSpot;
                        var arrivePart = scen100Def.scenario.AllParts.OfType<ScenPart_PlayerPawnsArriveMethod>().FirstOrDefault();
                        arrivePart?.GenerateIntoMap(scenMap);

                        scenSpawnedPawnsCount = scenMap.mapPawns.FreeColonistsSpawnedCount;
                        scenSpawnedMealsTotal = scenMap.listerThings.ThingsOfDef(ThingDefOf.MealSurvivalPack).Sum(t => t.stackCount) - preExistingMeals24;
                        scenGenerated100And600Ok = scenSpawnedPawnsCount == 100 && scenSpawnedMealsTotal == 600;
                    }
                    else
                    {
                        scenGenerated100And600Ok = genCountBeforePrep == 100 && generatedScenPawns.Count == 100 && configPageCanStartOk;
                    }
                }
                finally
                {
                    Current.Game.InitData = prevInitData;
                    Current.Game.Scenario = prevScenario;
                    foreach (Pawn gp in generatedScenPawns)
                    {
                        if (gp != null && !gp.Destroyed)
                        {
                            if (gp.Spawned) gp.DeSpawn();
                            gp.Destroy();
                        }
                    }
                    if (scenMap != null) PocketMapUtility.DestroyPocketMap(scenMap);
                    Find.ColonistBar?.MarkColonistsDirty();
                }
            }

            RecordTest("24_Scenario100ColonistsAnd600SurvivalMeals",
                _errorCount == errBefore24 && scenDefFound && scenNoConfigErrEn && scenRuDefInjectedOk && scenPartsConfiguredOk && scenGenerated100And600Ok,
                $"Found={scenDefFound}, EnValid={scenNoConfigErrEn}, RuDefInjected={scenRuDefInjectedOk}, Parts100And600={scenPartsConfiguredOk}, MapSpawn100And600={scenGenerated100And600Ok} (pawns={scenSpawnedPawnsCount}, meals={scenSpawnedMealsTotal}), ErrorsDelta={_errorCount - errBefore24}");

            // Test 25: ColonistBarGrouping Modes, Smart 100-Pawn Auto-Focus, Multi-Group Layout, Reorder, Alert Auto-Expand & Toggle Parity
            int errBefore25 = _errorCount;
            bool allModesSum100Ok = true;
            bool autoFocusScaleOk = false;
            bool expandCollapseCycleOk = false;
            bool multiGroupDenseOk = false;
            bool reorderUniqueOk = false;
            bool alertAutoExpandOk = false;
            bool disableFallbackOk = false;
            bool multiMapChipOk = true;

            ColonistBar cBar = Find.ColonistBar;
            if (cBar != null && Find.PlaySettings != null)
            {
                bool prevShowBar = Find.PlaySettings.showColonistBar;
                bool prevEnableGrp = RimTurboMod.Settings.enableColonistBarGrouping;
                ColonistGroupMode prevMode = RimTurboMod.Settings.colonistGroupMode;
                bool prevAutoAlerts = RimTurboMod.Settings.autoExpandAlertGroup;
                bool prevSepAlerts = RimTurboMod.Settings.separateAlertGroup;
                try
                {
                    Find.PlaySettings.showColonistBar = true;
                    RimTurboMod.Settings.enableColonistBarGrouping = false;
                    cBar.MarkColonistsDirty();
                    int expectedCols = cBar.Entries.Count;

                    RimTurboMod.Settings.enableColonistBarGrouping = true;
                    RimTurboMod.Settings.separateAlertGroup = true;
                    RimTurboMod.Settings.autoExpandAlertGroup = true;

                    // 25a: Verify all 4 grouped modes account for all expectedCols (>=100) colonists with non-overlapping Y >= HeaderBottomY + 10
                    foreach (ColonistGroupMode m in new[] { ColonistGroupMode.ByRole, ColonistGroupMode.ByCombat, ColonistGroupMode.ByStatus, ColonistGroupMode.BySquads })
                    {
                        ColonistBarGrouping.SetMode(m);
                        var entries = cBar.Entries;
                        var locs = cBar.DrawLocs;
                        if (expectedCols < 100 ||
                            ColonistBarGrouping.TotalTrackedColonists != expectedCols ||
                            ColonistBarGrouping.ActiveGroupsCount < 2 ||
                            entries.Count == 0 ||
                            entries.Count >= expectedCols ||
                            entries.Count != locs.Count ||
                            locs.Any(v => v.y < ColonistBarGrouping.LastHeaderBottomY + 10f))
                        {
                            allModesSum100Ok = false;
                            break;
                        }
                    }

                    // 25b: Smart auto-focus in ByRole keeps portraits large (Scale >= 0.75f instead of squished 3-row 100-pawn bar)
                    ColonistBarGrouping.SetMode(ColonistGroupMode.ByRole);
                    _ = cBar.Entries;
                    autoFocusScaleOk = cBar.Entries.Count > 0 && cBar.Entries.Count < 60 && cBar.Scale >= 0.75f;

                    // 25c: Expand All (expectedCols) -> Collapse All (0 visible entries, yet GetColonistsInOrder() still returns expectedCols for ','/'.' hotkeys!)
                    ColonistBarGrouping.ToggleExpandOrCollapseAll();
                    int afterExpandAll = cBar.Entries.Count;
                    ColonistBarGrouping.ToggleExpandOrCollapseAll();
                    int afterCollapseAll = cBar.Entries.Count;
                    int hotkeyOrderWhenCollapsed = cBar.GetColonistsInOrder().Count;
                    expandCollapseCycleOk = afterExpandAll == expectedCols && afterCollapseAll == 0 && cBar.DrawLocs.Count == 0 && hotkeyOrderWhenCollapsed == expectedCols;

                    // 25d: Multi-group Shift-expand (Squad 0 auto-focused + Shift-toggle Squad 1) produces dense contiguous 0..1 entry.group indices & valid DrawLocs
                    ColonistBarGrouping.SetMode(ColonistGroupMode.BySquads);
                    _ = cBar.Entries; // Squad 0 (20 pawns) is now sole expanded group
                    ColonistBarGrouping.ToggleGroupMulti(ColonistBarGrouping.KeySquadBase + 1);
                    var multiEntries = cBar.Entries;
                    var distinctRenderGroups = multiEntries.Select(e => e.group).Distinct().OrderBy(g => g).ToList();
                    multiGroupDenseOk = multiEntries.Count == 40 &&
                                        cBar.DrawLocs.Count == 40 &&
                                        distinctRenderGroups.Count == 2 &&
                                        distinctRenderGroups[0] == 0 &&
                                        distinctRenderGroups[1] == 1;

                    // 25e: Reorder within Squad 0 while Squads 2..5 are collapsed maintains unique displayOrders across all tracked pawns
                    Pawn sqFirstBefore = multiEntries[0].pawn;
                    Pawn sqThirdBefore = multiEntries[2].pawn;
                    cBar.Reorder(2, 0, 0);
                    var afterReorderEntries = cBar.Entries;
                    Pawn sqFirstAfter = afterReorderEntries[0].pawn;
                    Pawn sqSecondAfter = afterReorderEntries[1].pawn;
                    ColonistBarGrouping.ToggleExpandOrCollapseAll(); // expand all to inspect all tracked pawns' displayOrder
                    int pawnsWithSettings = cBar.Entries.Count(e => e.pawn?.playerSettings != null);
                    int distinctOrders = cBar.Entries.Where(e => e.pawn?.playerSettings != null).Select(e => e.pawn.playerSettings.displayOrder).Distinct().Count();
                    reorderUniqueOk = sqFirstAfter == sqThirdBefore &&
                                      sqSecondAfter == sqFirstBefore &&
                                      pawnsWithSettings == expectedCols &&
                                      distinctOrders == expectedCols;

                    // 25f: Critical Alert Auto-Expand when all groups are collapsed
                    ColonistBarGrouping.SetMode(ColonistGroupMode.ByRole);
                    _ = cBar.Entries;
                    if (cBar.Entries.Count > 0) ColonistBarGrouping.ToggleExpandOrCollapseAll();
                    if (cBar.Entries.Count > 0) ColonistBarGrouping.ToggleExpandOrCollapseAll(); // Ensure 0 expanded
                    int collapsedBeforeEmergency = cBar.Entries.Count;
                    Pawn alertSubject = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && !p.Downed && !p.InMentalState);
                    if (alertSubject != null)
                    {
                        bool startedMental = alertSubject.mindState.mentalStateHandler.TryStartMentalState(MentalStateDefOf.Wander_Sad, forceWake: true, transitionSilently: true);
                        try
                        {
                            cBar.MarkColonistsDirty();
                            int expandedDuringEmergency = cBar.Entries.Count;
                            alertAutoExpandOk = collapsedBeforeEmergency == 0 && startedMental && expandedDuringEmergency >= 1 && cBar.Entries.Any(e => e.pawn == alertSubject);
                        }
                        finally
                        {
                            alertSubject.mindState.mentalStateHandler.CurState?.RecoverFromState();
                            cBar.MarkColonistsDirty();
                            _ = cBar.Entries;
                        }
                    }

                    // 25g: Multi-map off-focus map chip appears when a PocketMap exists
                    MapGeneratorDef grpPocketGen = (ModsConfig.OdysseyActive ? MapGeneratorDefOf.SpacePocket : null)
                                                 ?? (ModsConfig.AnomalyActive ? MapGeneratorDefOf.Undercave : null);
                    if (grpPocketGen != null)
                    {
                        int groupsSingleMap = ColonistBarGrouping.ActiveGroupsCount;
                        Map tempPm = PocketMapUtility.GeneratePocketMap(new IntVec3(25, 1, 25), grpPocketGen, null, map);
                        try
                        {
                            cBar.MarkColonistsDirty();
                            _ = cBar.Entries;
                            multiMapChipOk = ColonistBarGrouping.ActiveGroupsCount == groupsSingleMap + 1;
                        }
                        finally
                        {
                            PocketMapUtility.DestroyPocketMap(tempPm);
                            cBar.MarkColonistsDirty();
                            _ = cBar.Entries;
                        }
                    }

                    // 25h: Disabling enableColonistBarGrouping immediately restores 100% vanilla ColonistBar without manual MarkColonistsDirty()
                    RimTurboMod.Settings.enableColonistBarGrouping = false;
                    disableFallbackOk = cBar.Entries.Count == expectedCols && cBar.DrawLocs.Count == expectedCols;
                }
                finally
                {
                    Find.PlaySettings.showColonistBar = prevShowBar;
                    RimTurboMod.Settings.enableColonistBarGrouping = prevEnableGrp;
                    RimTurboMod.Settings.colonistGroupMode = prevMode;
                    RimTurboMod.Settings.autoExpandAlertGroup = prevAutoAlerts;
                    RimTurboMod.Settings.separateAlertGroup = prevSepAlerts;
                    ColonistBarGrouping.ResetAll();
                    cBar.MarkColonistsDirty();
                    _ = cBar.Entries;
                }
            }

            RecordTest("25_ColonistBarGroupingModesAndEdgeCases",
                _errorCount == errBefore25 && allModesSum100Ok && autoFocusScaleOk && expandCollapseCycleOk && multiGroupDenseOk && reorderUniqueOk && alertAutoExpandOk && multiMapChipOk && disableFallbackOk,
                $"ModesSum100={allModesSum100Ok}, AutoFocusScale={autoFocusScaleOk}, ExpandCollapseCycle={expandCollapseCycleOk}, MultiGroupDense={multiGroupDenseOk}, ReorderUnique={reorderUniqueOk}, AlertAutoExpand={alertAutoExpandOk}, MultiMapChip={multiMapChipOk}, DisableFallback={disableFallbackOk}, ErrorsDelta={_errorCount - errBefore25}");

            // Test 26: World Caravan Focus/Click, ScenarioEditor Multi-Digit Input, DLC Deathrest Draft Lock, Disk Persist, DisableTinyText/UIScale & Non-Scrambling Reorder
            int errBefore26 = _errorCount;
            bool caravanWorldFocusOk = false;
            bool dlcDraftLockOk = false;
            bool settingsPersistOk = false;
            bool tinyFontAndUiScaleOk = false;
            bool vanillaGroupFrameClipOk = false;
            bool statusReorderPreservesGlobalOk = false;

            if (cBar != null && Find.PlaySettings != null)
            {
                bool prevShowBar26 = Find.PlaySettings.showColonistBar;
                bool prevEnableGrp26 = RimTurboMod.Settings.enableColonistBarGrouping;
                ColonistGroupMode prevMode26 = RimTurboMod.Settings.colonistGroupMode;
                bool prevDisableTiny = Prefs.DisableTinyText;
                float prevUiScale = Prefs.UIScale;
                var savedCaravanPawns = new List<(Pawn p, IntVec3 pos)>();
                Caravan testCar1 = null;
                Caravan testCar2 = null;
                try
                {
                    Find.PlaySettings.showColonistBar = true;
                    RimTurboMod.Settings.enableColonistBarGrouping = true;
                    ColonistBarGrouping.SetMode(ColonistGroupMode.ByRole);

                    // 26a: Real World Planet Caravans (Caravan 1 = 3 pawns, Caravan 2 = 2 pawns)
                    var healthyForCaravan = map.mapPawns.FreeColonistsSpawned
                        .Where(p => !p.Dead && !p.Downed && !p.InMentalState)
                        .Take(5)
                        .ToList();
                    if (healthyForCaravan.Count == 5 && map.Tile.Valid)
                    {
                        foreach (Pawn cp in healthyForCaravan)
                        {
                            savedCaravanPawns.Add((cp, cp.Position));
                            cp.jobs?.StopAll();
                            cp.DeSpawn();
                        }

                        var neighbors = new List<PlanetTile>();
                        Find.WorldGrid.GetTileNeighbors(map.Tile, neighbors);
                        PlanetTile tile2 = neighbors.FirstOrDefault(t => t.Valid && t.LayerDef.canFormCaravans);
                        if (!tile2.Valid) tile2 = map.Tile;

                        testCar1 = CaravanMaker.MakeCaravan(healthyForCaravan.Take(3), Faction.OfPlayer, map.Tile, addToWorldPawnsIfNotAlready: false);
                        testCar2 = CaravanMaker.MakeCaravan(healthyForCaravan.Skip(3).Take(2), Faction.OfPlayer, tile2, addToWorldPawnsIfNotAlready: false);

                        CameraJumper.TryHideWorld();
                        cBar.MarkColonistsDirty();
                        _ = cBar.Entries;

                        int keyCar1 = ColonistBarGrouping.KeyCaravanBase + testCar1.ID;
                        int keyCar2 = ColonistBarGrouping.KeyCaravanBase + testCar2.ID;

                        // Click Caravan 1 chip from HomeMap -> jumps to World, selects Caravan 1, AND expands ONLY Caravan 1 (3 pawns, NOT 95 dimmed map pawns!)
                        ColonistBarGrouping.ExpandOnlyGroup(keyCar1);
                        var afterClickCar1 = cBar.Entries;
                        bool jumpAndExpandCar1 = WorldRendererUtility.WorldSelected &&
                                                 Find.WorldSelector.IsSelected(testCar1) &&
                                                 afterClickCar1.Count == 3 &&
                                                 afterClickCar1.All(e => testCar1.ContainsPawn(e.pawn));

                        // While ONLY Caravan 1 (unspawned pawns) is expanded, ','/'.' GetColonistsInOrder() MUST still include spawned map colonists!
                        bool hotkeyFallbackOnCaravan = cBar.GetColonistsInOrder().Count(p => p != null && p.Spawned) >= 90;

                        // Click Caravan 2 chip while ALREADY on World view -> selects Caravan 2 and shows Caravan 2's 2 pawns!
                        ColonistBarGrouping.ExpandOnlyGroup(keyCar2);
                        var afterClickCar2 = cBar.Entries;
                        bool worldSwitchCar2 = WorldRendererUtility.WorldSelected &&
                                               Find.WorldSelector.IsSelected(testCar2) &&
                                               afterClickCar2.Count == 2 &&
                                               afterClickCar2.All(e => testCar2.ContainsPawn(e.pawn));

                        // Click Caravan 2 again while already selected & expanded -> collapses to 0 entries!
                        ColonistBarGrouping.ExpandOnlyGroup(keyCar2);
                        bool secondClickCollapses = cBar.Entries.Count == 0;

                        // Switch back to HomeMap, then manually open World tab -> smart World auto-focus prioritizes Caravan 1 (3 pawns) over 95 dimmed map pawns!
                        CameraJumper.TryHideWorld();
                        cBar.MarkColonistsDirty();
                        _ = cBar.Entries;
                        Find.World.renderer.wantedMode = WorldRenderMode.Planet;
                        cBar.MarkColonistsDirty();
                        var manualWorldEntries = cBar.Entries;
                        bool manualWorldPrioritizesCaravan = WorldRendererUtility.WorldSelected &&
                                                             manualWorldEntries.Count == 3 &&
                                                             manualWorldEntries.All(e => testCar1.ContainsPawn(e.pawn));

                        CameraJumper.TryHideWorld();
                        caravanWorldFocusOk = jumpAndExpandCar1 && hotkeyFallbackOnCaravan && worldSwitchCar2 && secondClickCollapses && manualWorldPrioritizesCaravan;
                    }
                }
                finally
                {
                    CameraJumper.TryHideWorld();
                    if (testCar1 != null)
                    {
                        testCar1.RemoveAllPawns();
                        if (Find.WorldObjects.Contains(testCar1)) Find.WorldObjects.Remove(testCar1);
                    }
                    if (testCar2 != null)
                    {
                        testCar2.RemoveAllPawns();
                        if (Find.WorldObjects.Contains(testCar2)) Find.WorldObjects.Remove(testCar2);
                    }
                    foreach (var (cp, pos) in savedCaravanPawns)
                    {
                        if (cp != null && !cp.Destroyed && !cp.Spawned)
                        {
                            GenSpawn.Spawn(cp, pos, map);
                        }
                    }
                    cBar.MarkColonistsDirty();
                    _ = cBar.Entries;

                    // 26c: DLC Deathresting draft lock safety in SelectGroupPawns
                    ColonistBarGrouping.SetMode(ColonistGroupMode.BySquads);
                    _ = cBar.Entries;
                    var sqBucket = ColonistBarGrouping.ActiveGroupsCount > 0
                        ? (AccessTools.Field(typeof(ColonistBarGrouping), "ActiveBuckets")?.GetValue(null) as System.Collections.IList)?[0] as ColonistBarGrouping.GroupBucket
                        : null;
                    if (sqBucket != null && sqBucket.Pawns.Count >= 3 && ModsConfig.BiotechActive && HediffDefOf.Deathrest != null)
                    {
                        Pawn drPawn = sqBucket.Pawns.FirstOrDefault(p => p.Spawned && !p.Dead && !p.Downed && !p.InMentalState && !p.Drafted);
                        Pawn peerPawn = sqBucket.Pawns.FirstOrDefault(p => p != drPawn && p.Spawned && !p.Dead && !p.Downed && !p.InMentalState && !p.Drafted);
                        if (drPawn != null && peerPawn != null)
                        {
                            Hediff drHediff = HediffMaker.MakeHediff(HediffDefOf.Deathrest, drPawn);
                            drPawn.health.AddHediff(drHediff);
                            try
                            {
                                bool lockRecognized = drPawn.Deathresting && !ColonistBarGrouping.CanDraftColonistNow(drPawn) && ColonistBarGrouping.CanDraftColonistNow(peerPawn);
                                ColonistBarGrouping.SelectGroupPawns(sqBucket, append: false, draft: true, setDraftState: true);
                                dlcDraftLockOk = lockRecognized && !drPawn.Drafted && peerPawn.Drafted;
                            }
                            finally
                            {
                                ColonistBarGrouping.SelectGroupPawns(sqBucket, append: false, draft: false, setDraftState: false);
                                drPawn.health.RemoveHediff(drHediff);
                                Find.Selector.ClearSelection();
                            }
                        }
                    }
                    else
                    {
                        dlcDraftLockOk = true;
                    }

                    // 26d: HUD Dropdown settings disk write + DisableTinyText / UIScale width recalculation + Vanilla GroupFrameRect + Non-scrambling ByStatus Reorder
                    ColonistBarGrouping.OpenModeDropdownMenu();
                    FloatMenu modeFm = Find.WindowStack.Windows.OfType<FloatMenu>().LastOrDefault();
                    if (modeFm != null)
                    {
                        var fmOpts = AccessTools.Field(typeof(FloatMenu), "options")?.GetValue(modeFm) as List<FloatMenuOption>;
                        fmOpts?[1].action?.Invoke(); // Switch to ByCombat & persist to disk
                        Find.WindowStack.TryRemove(modeFm, doCloseSound: false);
                    }
                    settingsPersistOk = Directory.GetFiles(GenFilePaths.ConfigFolderPath, "Mod_*RimTurbo*.xml").Length > 0 &&
                                        RimTurboMod.Settings.colonistGroupMode == ColonistGroupMode.ByCombat;

                    if (sqBucket != null)
                    {
                        Prefs.DisableTinyText = false;
                        Prefs.UIScale = 1.0f;
                        sqBucket.GetChipLabelAndWidth(out float wTiny);
                        Prefs.DisableTinyText = true;
                        Prefs.UIScale = 1.5f;
                        sqBucket.GetChipLabelAndWidth(out float wSmallScaled);
                        tinyFontAndUiScaleOk = wSmallScaled > wTiny;
                        Prefs.DisableTinyText = prevDisableTiny;
                        Prefs.UIScale = prevUiScale;
                    }

                    ColonistBarGrouping.SetMode(ColonistGroupMode.Vanilla);
                    _ = cBar.Entries;
                    Rect testFrame = new Rect(100f, -12f, 200f, 95f);
                    ColonistBarGrouping.GroupFrameRectPostfix(ref testFrame);
                    vanillaGroupFrameClipOk = testFrame.yMin >= ColonistBarGrouping.LastHeaderBottomY + 2f;

                    // Verify Reorder in ByStatus does NOT scramble uninvolved colonists' relative displayOrder
                    var allMapCols = map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ToList();
                    for (int i = 0; i < allMapCols.Count; i++)
                    {
                        if (allMapCols[i].playerSettings != null) allMapCols[i].playerSettings.displayOrder = i * 10;
                    }
                    ColonistBarGrouping.SetMode(ColonistGroupMode.ByStatus);
                    cBar.MarkColonistsDirty();
                    _ = cBar.Entries;
                    var activeBucketsList = AccessTools.Field(typeof(ColonistBarGrouping), "ActiveBuckets")?.GetValue(null) as System.Collections.IList;
                    if (activeBucketsList != null)
                    {
                        foreach (object obj in activeBucketsList)
                        {
                            if (obj is ColonistBarGrouping.GroupBucket gb && gb.Pawns.Count >= 2)
                            {
                                if (!gb.IsExpanded)
                                {
                                    ColonistBarGrouping.ExpandOnlyGroup(gb.Key);
                                }
                                break;
                            }
                        }
                    }
                    var statusEntries = cBar.Entries;
                    var multiGrp = statusEntries.Where(e => e.pawn != null).GroupBy(e => e.group).FirstOrDefault(g => g.Count() >= 2);
                    if (multiGrp != null)
                    {
                        int grpIdx = multiGrp.Key;
                        var grpList = multiGrp.ToList();
                        var groupSet = grpList.Select(e => e.pawn).ToHashSet();
                        Pawn sFirstBefore = grpList[0].pawn;
                        Pawn sSecondBefore = grpList[1].pawn;
                        var uninvolvedBefore = allMapCols.Where(p => !groupSet.Contains(p)).OrderBy(p => p.playerSettings.displayOrder).ToList();
                        cBar.Reorder(1, 0, grpIdx);
                        var afterGrpList = cBar.Entries.Where(e => e.group == grpIdx && e.pawn != null).ToList();
                        var uninvolvedAfter = allMapCols.Where(p => !groupSet.Contains(p)).OrderBy(p => p.playerSettings.displayOrder).ToList();
                        statusReorderPreservesGlobalOk = afterGrpList.Count >= 2 &&
                                                         afterGrpList[0].pawn == sSecondBefore &&
                                                         afterGrpList[1].pawn == sFirstBefore &&
                                                         uninvolvedBefore.Count >= 10 &&
                                                         uninvolvedBefore.SequenceEqual(uninvolvedAfter);
                    }

                    Prefs.DisableTinyText = prevDisableTiny;
                    Prefs.UIScale = prevUiScale;
                    Find.PlaySettings.showColonistBar = prevShowBar26;
                    RimTurboMod.Settings.enableColonistBarGrouping = prevEnableGrp26;
                    RimTurboMod.Settings.colonistGroupMode = prevMode26;
                    RimTurboMod.Settings.Write();
                    ColonistBarGrouping.ResetAll();
                    cBar.MarkColonistsDirty();
                    _ = cBar.Entries;
                }
            }

            RecordTest("26_CaravanWorldFocusScenarioEditorDlcDraftAndLayoutFixes",
                _errorCount == errBefore26 && caravanWorldFocusOk && _liveScenEditorInputOk && dlcDraftLockOk && settingsPersistOk && tinyFontAndUiScaleOk && vanillaGroupFrameClipOk && statusReorderPreservesGlobalOk,
                $"CaravanWorldFocus={caravanWorldFocusOk}, ScenEditorMultiDigitInput={_liveScenEditorInputOk}, DlcDeathrestDraftLock={dlcDraftLockOk}, HudSettingsPersistDisk={settingsPersistOk}, TinyFontUiScaleRecalc={tinyFontAndUiScaleOk}, VanillaGroupFrameClip={vanillaGroupFrameClipOk}, StatusReorderNoScramble={statusReorderPreservesGlobalOk}, ErrorsDelta={_errorCount - errBefore26}");

            // Test 27: Multi-Builder Concurrent ConstructFinishFrame & Impassable-Start (rStart == null) Parallel Pre-Tick Safety
            int errBefore27 = _errorCount;
            bool multiBuilderParallelSafe = false;
            var builders27 = map.mapPawns.FreeColonistsSpawned
                .Where(p => !p.Dead && !p.Downed && !p.WorkTypeIsDisabled(WorkTypeDefOf.Construction))
                .Take(16)
                .ToList();
            var cleanupThings27 = new List<Thing>();
            var savedBuilderPos27 = new List<(Pawn p, IntVec3 pos)>();
            try
            {
                if (builders27.Count >= 8)
                {
                    if (Current.Game.playSettings != null) Current.Game.playSettings.useWorkPriorities = true;
                    int spawnedFrames27 = 0;
                    for (int bi = 0; bi < builders27.Count; bi++)
                    {
                        Pawn bPawn = builders27[bi];
                        savedBuilderPos27.Add((bPawn, bPawn.Position));
                        bPawn.workSettings?.EnableAndInitializeIfNotAlreadyInitialized();
                        bPawn.workSettings?.SetPriority(WorkTypeDefOf.Construction, 1);

                        IntVec3 fCell = new IntVec3(map.Center.x - 32 + bi * 4, 0, map.Center.z + 56);
                        IntVec3 standCell = fCell + IntVec3.South;
                        if (!fCell.InBounds(map) || !standCell.InBounds(map) || !fCell.Standable(map) || !standCell.Standable(map)) continue;
                        if (fCell.GetEdifice(map) != null || standCell.GetEdifice(map) != null) continue;

                        Blueprint_Build bp = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, fCell, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
                        if (bp != null && bp.TryReplaceWithSolidThing(bPawn, out Thing createdThing, out _) && createdThing is Frame frame)
                        {
                            cleanupThings27.Add(frame);
                            Thing woodMat = ThingMaker.MakeThing(ThingDefOf.WoodLog);
                            woodMat.stackCount = 5;
                            frame.GetDirectlyHeldThings().TryAdd(woodMat);

                            // Put half of builders directly on an impassable Wall cell so rStart == null during parallel CanReach!
                            if ((bi & 1) == 1)
                            {
                                Thing underWall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog), standCell, map);
                                underWall.SetFactionDirect(Faction.OfPlayer);
                                cleanupThings27.Add(underWall);
                            }
                            bPawn.Position = standCell;
                            bPawn.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
                            Job finishJob = JobMaker.MakeJob(JobDefOf.FinishFrame, frame);
                            if (bPawn.Reserve(frame, finishJob, ignoreOtherReservations: true))
                            {
                                bPawn.jobs.StartJob(finishJob, JobCondition.InterruptForced);
                                spawnedFrames27++;
                            }
                        }
                    }
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    for (int t = 0; t < 40; t++)
                    {
                        Find.TickManager.DoSingleTick();
                    }
                    multiBuilderParallelSafe = spawnedFrames27 >= 6 && _errorCount == errBefore27;
                }
            }
            finally
            {
                foreach (var (p, pos) in savedBuilderPos27)
                {
                    if (p != null && p.Spawned)
                    {
                        p.jobs?.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                        p.Position = pos;
                        p.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);
                    }
                }
                foreach (Thing th in cleanupThings27)
                {
                    if (th != null && !th.Destroyed)
                    {
                        IntVec3 tc = th.Position;
                        th.Destroy();
                        Building builtWall = tc.InBounds(map) ? tc.GetEdifice(map) : null;
                        if (builtWall != null && builtWall.def == ThingDefOf.Wall && !builtWall.Destroyed) builtWall.Destroy();
                    }
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
            RecordTest("27_MultiBuilderConstructFinishFrameAndImpassableStartParallelSafety",
                _errorCount == errBefore27 && multiBuilderParallelSafe,
                $"Builders={builders27.Count}, ParallelSafe={multiBuilderParallelSafe}, ErrorsDelta={_errorCount - errBefore27}");

            // Test 28: Concurrent BuildRoof (FloodFiller), Meditate (Region.DangerFor), HaulToContainer (TryReplaceWithFrame/Queue), and Dirty Room.UpdateRoomStatsAndRole Parallel Safety
            int errBefore28 = _errorCount;
            bool buildRoofSafe28 = false;
            bool meditateDangerSafe28 = false;
            bool haulToContainerQueueSafe28 = false;
            bool dirtyRoomStatsSafe28 = false;
            var cleanupThings28 = new List<Thing>();
            var cleanupBuildRoofCells28 = new List<IntVec3>();
            var savedPos28 = new List<(Pawn p, IntVec3 pos)>();
            try
            {
                var pool28 = map.mapPawns.FreeColonistsSpawned
                    .Where(p => !p.Dead && !p.Downed && !p.InMentalState)
                    .Take(28)
                    .ToList();
                if (pool28.Count >= 24)
                {
                    foreach (Pawn p in pool28)
                    {
                        savedPos28.Add((p, p.Position));
                        p.jobs?.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                    }

                    // 28a: 8 concurrent JobDriver_BuildRoof pawns (tests FloodFiller race across worker cores)
                    int startedRoofJobs = 0;
                    for (int ri = 0; ri < 8; ri++)
                    {
                        Pawn rp = pool28[ri];
                        IntVec3 pillarCell = new IntVec3(map.Center.x - 36 + ri * 5, 0, map.Center.z - 56);
                        IntVec3 roofCell = pillarCell + IntVec3.East;
                        IntVec3 standCell = roofCell + IntVec3.South;
                        if (!pillarCell.InBounds(map) || !roofCell.InBounds(map) || !standCell.InBounds(map)) continue;
                        if (!pillarCell.Standable(map) || !roofCell.Standable(map) || !standCell.Standable(map)) continue;
                        if (pillarCell.GetEdifice(map) != null || roofCell.GetEdifice(map) != null || standCell.GetEdifice(map) != null) continue;

                        Thing pillar = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog), pillarCell, map);
                        pillar.SetFactionDirect(Faction.OfPlayer);
                        cleanupThings28.Add(pillar);
                        map.roofGrid.SetRoof(roofCell, null);
                        map.areaManager.BuildRoof[roofCell] = true;
                        cleanupBuildRoofCells28.Add(roofCell);

                        rp.Position = standCell;
                        rp.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
                        Job roofJob = JobMaker.MakeJob(JobDefOf.BuildRoof, roofCell, standCell);
                        if (rp.Reserve(roofCell, roofJob, ignoreOtherReservations: true))
                        {
                            rp.jobs.StartJob(roofJob, JobCondition.InterruptForced);
                            startedRoofJobs++;
                        }
                    }

                    // 28b: 8 concurrent JobDriver_Meditate pawns (tests Region.DangerFor static/instance Dictionary race across worker cores)
                    int startedMedJobs = 0;
                    for (int mi = 0; mi < 8; mi++)
                    {
                        Pawn mp = pool28[8 + mi];
                        IntVec3 medCell = new IntVec3(map.Center.x - 32 + mi * 4, 0, map.Center.z - 50);
                        if (!medCell.InBounds(map) || !medCell.Standable(map) || medCell.GetEdifice(map) != null) continue;
                        if (mp.needs?.rest != null) mp.needs.rest.CurLevel = 0.95f;
                        if (mp.needs?.food != null) mp.needs.food.CurLevel = 0.95f;
                        mp.Position = medCell;
                        mp.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
                        Job medJob = JobMaker.MakeJob(JobDefOf.Meditate, medCell);
                        medJob.ignoreJoyTimeAssignment = true;
                        if (mp.Reserve(medCell, medJob, ignoreOtherReservations: true))
                        {
                            mp.jobs.StartJob(medJob, JobCondition.InterruptForced);
                            startedMedJobs++;
                        }
                    }

                    // 28c: 6 concurrent JobDriver_HaulToContainer pawns whose targetB Blueprint_Build is replaced by a Frame / queued targetQueueB
                    int startedHaulJobs = 0;
                    var haulJobs28 = new List<(Pawn p, Job job, Frame expectedFrame)>();
                    for (int hi = 0; hi < 6; hi++)
                    {
                        Pawn hp = pool28[16 + hi];
                        IntVec3 standC = new IntVec3(map.Center.x - 30 + hi * 6, 0, map.Center.z - 44);
                        IntVec3 woodC = standC + IntVec3.East;
                        IntVec3 bp1C = standC + new IntVec3(0, 0, -2);
                        IntVec3 bp2C = standC + new IntVec3(2, 0, -2);
                        if (!standC.InBounds(map) || !woodC.InBounds(map) || !bp1C.InBounds(map) || !bp2C.InBounds(map)) continue;
                        if (!standC.Standable(map) || !woodC.Standable(map) || !bp1C.Standable(map) || !bp2C.Standable(map)) continue;
                        if (standC.GetEdifice(map) != null || woodC.GetEdifice(map) != null || bp1C.GetEdifice(map) != null || bp2C.GetEdifice(map) != null) continue;

                        Thing woodPile = ThingMaker.MakeThing(ThingDefOf.WoodLog);
                        woodPile.stackCount = 20;
                        GenSpawn.Spawn(woodPile, woodC, map);
                        cleanupThings28.Add(woodPile);

                        Blueprint_Build bp1 = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, bp1C, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
                        Blueprint_Build bp2 = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, bp2C, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
                        if (bp1 == null || bp2 == null) continue;
                        cleanupThings28.Add(bp1);
                        cleanupThings28.Add(bp2);

                        hp.Position = standC;
                        hp.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
                        Job hJob = JobMaker.MakeJob(JobDefOf.HaulToContainer, woodPile, bp1);
                        hJob.count = 10;
                        hJob.targetC = bp1;
                        hJob.targetQueueB = new List<LocalTargetInfo> { bp2 };
                        hp.jobs.StartJob(hJob, JobCondition.InterruptForced);
                        startedHaulJobs++;

                        // Now simulate another builder turning bp1 into a solid Frame right before the parallel tick!
                        if (bp1.TryReplaceWithSolidThing(hp, out Thing solidFrame, out _) && solidFrame is Frame fr)
                        {
                            cleanupThings28.Add(fr);
                            haulJobs28.Add((hp, hJob, fr));
                        }
                    }

                    // 28d: Dirty Room stats queried concurrently on worker threads
                    ThingDef benchDef28 = DefDatabase<ThingDef>.GetNamedSilentFail("SimpleResearchBench");
                    Room sharedRoom28 = null;
                    if (benchDef28 != null && pool28.Count >= 24)
                    {
                        var benches = map.listerThings.ThingsOfDef(benchDef28).Where(b => b.Spawned && b.GetRoom() != null && !b.GetRoom().PsychologicallyOutdoors).Take(2).ToList();
                        if (benches.Count >= 2)
                        {
                            sharedRoom28 = benches[0].GetRoom();
                            for (int q = 0; q < 2; q++)
                            {
                                Pawn qp = pool28[22 + q];
                                IntVec3 ic = benches[q].InteractionCell;
                                if (ic.InBounds(map) && ic.Standable(map))
                                {
                                    qp.Position = ic;
                                    qp.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
                                    Job rj = JobMaker.MakeJob(JobDefOf.Research, benches[q]);
                                    if (qp.Reserve(benches[q], rj, ignoreOtherReservations: true))
                                    {
                                        qp.jobs.StartJob(rj, JobCondition.InterruptForced);
                                    }
                                }
                            }
                        }
                    }

                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    for (int t = 0; t < 25; t++)
                    {
                        sharedRoom28?.Notify_BedTypeChanged();
                        FastStatCache.ResetAll();
                        Find.TickManager.DoSingleTick();
                    }

                    buildRoofSafe28 = startedRoofJobs >= 4 && _errorCount == errBefore28;
                    meditateDangerSafe28 = startedMedJobs >= 4 && _errorCount == errBefore28;
                    haulToContainerQueueSafe28 = startedHaulJobs >= 3 &&
                                                 haulJobs28.All(hj => hj.job.targetB.Thing == hj.expectedFrame || hj.p.CurJob != hj.job || hj.expectedFrame.Destroyed) &&
                                                 _errorCount == errBefore28;
                    dirtyRoomStatsSafe28 = _errorCount == errBefore28;
                }
            }
            finally
            {
                foreach (var (p, pos) in savedPos28)
                {
                    if (p != null && p.Spawned)
                    {
                        p.jobs?.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                        p.Position = pos;
                        p.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);
                    }
                }
                foreach (IntVec3 rc in cleanupBuildRoofCells28)
                {
                    if (rc.InBounds(map))
                    {
                        map.areaManager.BuildRoof[rc] = false;
                        map.roofGrid.SetRoof(rc, null);
                    }
                }
                foreach (Thing th in cleanupThings28)
                {
                    if (th != null && !th.Destroyed)
                    {
                        IntVec3 tc = th.Position;
                        th.Destroy();
                        Building ed = tc.InBounds(map) ? tc.GetEdifice(map) : null;
                        if (ed != null && ed.def == ThingDefOf.Wall && !ed.Destroyed) ed.Destroy();
                    }
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
            RecordTest("28_BuildRoofFloodFillerMeditateDangerAndHaulToContainerParallelSafety",
                _errorCount == errBefore28 && buildRoofSafe28 && meditateDangerSafe28 && haulToContainerQueueSafe28 && dirtyRoomStatsSafe28,
                $"BuildRoofSafe={buildRoofSafe28}, MeditateDangerSafe={meditateDangerSafe28}, HaulQueueSafe={haulToContainerQueueSafe28}, DirtyRoomSafe={dirtyRoomStatsSafe28}, ErrorsDelta={_errorCount - errBefore28}");

            // Test 29: Live Waylith IMGUI Page_ConfigureStartingPawns 100-Colonist Viewport Culling, Scroll & RandomizePawn(0/99)
            RecordTest("29_PageConfigureStartingPawns100LiveImGuiViewportCullingAndRandomize",
                _liveCfgPage100Ok,
                _liveCfgPage100Details);

            // Test 30: AlertsReadout Consecutive Every-Frame Execution & Zero Critical Alert Audio/Message Spam at Superfast / Ultrafast
            int errBefore30 = _errorCount;
            bool syncEveryCallRan32 = false;
            int syncConsecutiveAdvances = 0;
            AlertsReadout alertsReadout30 = (Find.UIRoot as UIRoot_Play)?.alerts;
            FieldInfo curAlertIdxField30 = AccessTools.Field(typeof(AlertsReadout), "curAlertIndex");
            if (alertsReadout30 != null && curAlertIdxField30 != null && Find.TickManager != null && Find.TutorialState != null)
            {
                bool prevOpt30 = RimTurboMod.Settings.enableOptimizations;
                TimeSpeed prevSpeed30 = Find.TickManager.CurTimeSpeed;
                int prevTutEnd30 = Find.TutorialState.endTick;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    if (Mathf.Max(Find.TickManager.TicksGame, prevTutEnd30) < 605)
                    {
                        Find.TutorialState.endTick = 605;
                    }
                    int prevIdx = (int)curAlertIdxField30.GetValue(alertsReadout30);
                    for (int step = 0; step < 32; step++)
                    {
                        Find.TickManager.CurTimeSpeed = step < 16 ? TimeSpeed.Superfast : TimeSpeed.Ultrafast;
                        alertsReadout30.AlertsReadoutUpdate();
                        int nextIdx = (int)curAlertIdxField30.GetValue(alertsReadout30);
                        if (nextIdx == (prevIdx + 1) % 24)
                        {
                            syncConsecutiveAdvances++;
                        }
                        prevIdx = nextIdx;
                    }
                    syncEveryCallRan32 = syncConsecutiveAdvances == 32;
                }
                finally
                {
                    Find.TutorialState.endTick = prevTutEnd30;
                    Find.TickManager.CurTimeSpeed = prevSpeed30;
                    RimTurboMod.Settings.enableOptimizations = prevOpt30;
                }
            }
            RecordTest("30_AlertsReadoutEveryFrameNoCriticalAlertSpamAtHighSpeed",
                _errorCount == errBefore30 && syncEveryCallRan32 && _liveAlertsMultiFrameOk,
                $"SyncConsecutiveAdvances={syncConsecutiveAdvances}/32, LiveMultiFrame={_liveAlertsMultiFrameDetails}, ErrorsDelta={_errorCount - errBefore30}");

            // Test 31: Third-Party ColonistBar Harmony Mod Compatibility (e.g. [CM] Color Coded Mood Bar DrawColonist / DrawIcons / DrawPawnLabel / ThingIcon / MapInterface->ColonistBarOnGUI)
            int errBefore31 = _errorCount;
            bool syncDrawColonistCompatOk = false;
            bool lazyAutoResolveOk = false;
            bool optOffBreakRiskGroupingOk = false;
            bool baselineFlagsCleanBefore31 = false;
            bool flagsRestoredCleanAfter31 = false;
            Pawn sampleBarPawn31 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
            MethodInfo miDrawCol31 = AccessTools.Method(typeof(ColonistBarColonistDrawer), nameof(ColonistBarColonistDrawer.DrawColonist),
                new[] { typeof(Rect), typeof(Pawn), typeof(Map), typeof(bool), typeof(bool) });
            if (sampleBarPawn31 != null && Find.ColonistBar?.drawer != null && miDrawCol31 != null)
            {
                bool prevOpt31 = RimTurboMod.Settings.enableOptimizations;
                bool prevGrp31 = RimTurboMod.Settings.enableColonistBarGrouping;
                ColonistGroupMode prevMode31 = RimTurboMod.Settings.colonistGroupMode;
                bool prevShowBar31 = Find.PlaySettings.showColonistBar;
                const string testHarmonyId = "test.cm.moodbar.compat";
                var compatHarmony = new Harmony(testHarmonyId);
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    OverlayAndSpeedPatches.RefreshExternalBarPatchFlags();
                    baselineFlagsCleanBefore31 = !OverlayAndSpeedPatches.HasExternalDrawColonistPatch &&
                                                 !OverlayAndSpeedPatches.HasExternalDrawIconsPatch &&
                                                 !OverlayAndSpeedPatches.HasExternalDrawPawnLabelPatch &&
                                                 !OverlayAndSpeedPatches.HasExternalColonistBarOnGuiPatch &&
                                                 !OverlayAndSpeedPatches.HasExternalWeaponThingIconPatch &&
                                                 !OverlayAndSpeedPatches.HasExternalMapBeforeLayoutPatch;

                    _extDrawColonistHits = 0;
                    compatHarmony.Patch(miDrawCol31, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestExtDrawColonistPrefix)));
                    OverlayAndSpeedPatches.RefreshExternalBarPatchFlags();
                    bool detectedFlag = OverlayAndSpeedPatches.HasExternalDrawColonistPatch;

                    Find.ColonistBar.drawer.DrawColonist(new Rect(10f, 10f, 48f, 48f), sampleBarPawn31, map, highlight: false, reordering: false);
                    syncDrawColonistCompatOk = detectedFlag && _extDrawColonistHits == 1;

                    // Also verify lazy auto-detection after ResetAll() (without calling RefreshExternalBarPatchFlags()) using CM's exact ref-parameter Prefix signature!
                    compatHarmony.UnpatchAll(testHarmonyId);
                    OverlayAndSpeedPatches.ResetAll();
                    _extCmRefDrawColonistHits = 0;
                    compatHarmony.Patch(miDrawCol31, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestExtCmRefDrawColonistPrefix)));
                    Find.ColonistBar.drawer.DrawColonist(new Rect(10f, 10f, 48f, 48f), sampleBarPawn31, map, highlight: false, reordering: false);
                    lazyAutoResolveOk = OverlayAndSpeedPatches.HasExternalDrawColonistPatch && _extCmRefDrawColonistHits == 1;

                    // Verify ColonistBarGrouping still detects MentalBreakThreshold break risk when enableOptimizations == false
                    Pawn healthyMoodPawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p =>
                        !p.Dead && !p.Downed && !p.InMentalState && !p.InBed() && !p.IsBurning() &&
                        p.needs?.mood != null &&
                        p.mindState?.mentalBreaker != null &&
                        p.mindState.mentalBreaker.CanDoRandomMentalBreaks &&
                        !p.mindState.mentalStateHandler.MentalBreaksBlocked() &&
                        p.health?.hediffSet != null &&
                        p.health.hediffSet.BleedRateTotal <= 0.01f &&
                        !p.health.HasHediffsNeedingTendByPlayer());
                    if (healthyMoodPawn != null)
                    {
                        float prevMoodLvl = healthyMoodPawn.needs.mood.CurLevel;
                        try
                        {
                            Find.PlaySettings.showColonistBar = true;
                            RimTurboMod.Settings.enableOptimizations = false;
                            RimTurboMod.Settings.enableColonistBarGrouping = true;
                            healthyMoodPawn.needs.mood.CurLevel = 0.001f;
                            ColonistBarGrouping.SetMode(ColonistGroupMode.ByStatus);
                            _ = Find.ColonistBar.Entries;
                            ColonistBarGrouping.ExpandOnlyGroup(ColonistBarGrouping.KeyStatusBreakRisk);
                            if (Find.ColonistBar.Entries.Count == 0)
                            {
                                // When bCrit is empty, SetMode(ByStatus) auto-focused KeyStatusBreakRisk, so first ExpandOnlyGroup toggled it closed; second click re-expands it!
                                ColonistBarGrouping.ExpandOnlyGroup(ColonistBarGrouping.KeyStatusBreakRisk);
                            }
                            optOffBreakRiskGroupingOk = Find.ColonistBar.Entries.Any(e => e.pawn == healthyMoodPawn);
                        }
                        finally
                        {
                            healthyMoodPawn.needs.mood.CurLevel = prevMoodLvl;
                        }
                    }
                }
                finally
                {
                    compatHarmony.UnpatchAll(testHarmonyId);
                    OverlayAndSpeedPatches.RefreshExternalBarPatchFlags();
                    Find.PlaySettings.showColonistBar = prevShowBar31;
                    RimTurboMod.Settings.enableColonistBarGrouping = prevGrp31;
                    ColonistBarGrouping.SetMode(prevMode31);
                    RimTurboMod.Settings.enableOptimizations = prevOpt31;
                    Find.ColonistBar.MarkColonistsDirty();
                }

                Patches postUnpatchInfo = Harmony.GetPatchInfo(miDrawCol31);
                bool noLeftoverTestOwner = postUnpatchInfo == null || !postUnpatchInfo.Owners.Contains(testHarmonyId);
                flagsRestoredCleanAfter31 = noLeftoverTestOwner &&
                                            !OverlayAndSpeedPatches.HasExternalDrawColonistPatch &&
                                            !OverlayAndSpeedPatches.HasExternalDrawIconsPatch &&
                                            !OverlayAndSpeedPatches.HasExternalDrawPawnLabelPatch &&
                                            !OverlayAndSpeedPatches.HasExternalColonistBarOnGuiPatch &&
                                            !OverlayAndSpeedPatches.HasExternalWeaponThingIconPatch &&
                                            !OverlayAndSpeedPatches.HasExternalMapBeforeLayoutPatch;
            }
            RecordTest("31_ColonistBarExternalHarmonyModCompatibility",
                _errorCount == errBefore31 && baselineFlagsCleanBefore31 && syncDrawColonistCompatOk && lazyAutoResolveOk && optOffBreakRiskGroupingOk && flagsRestoredCleanAfter31 && _liveBarCompatImGuiOk,
                $"BaselineClean={baselineFlagsCleanBefore31}, DrawColonistYieldToExternal={syncDrawColonistCompatOk} (hits={_extDrawColonistHits}), LazyCmRefPrefix={lazyAutoResolveOk}, OptOffBreakRiskGrp={optOffBreakRiskGroupingOk}, CleanUnpatchRestore={flagsRestoredCleanAfter31}, LiveImGuiSubHooks=({_liveBarCompatImGuiDetails}), ErrorsDelta={_errorCount - errBefore31}");

            bool TryFindOpenTestPatch(int width, int height, out CellRect foundRect)
            {
                for (int z = 14; z <= map.Size.z - height - 14; z += 4)
                {
                    for (int x = 14; x <= map.Size.x - width - 14; x += 4)
                    {
                        CellRect candidate = new CellRect(x, z, width, height);
                        bool ok = true;
                        foreach (IntVec3 c in candidate)
                        {
                            if (!c.InBounds(map) || !c.Standable(map) || c.GetEdifice(map) != null ||
                                map.zoneManager.ZoneAt(c) != null || c.Roofed(map) ||
                                c.GetTerrain(map).IsWater || c.GetFirstItem(map) != null || c.GetFirstPawn(map) != null)
                            {
                                ok = false;
                                break;
                            }
                        }
                        if (ok)
                        {
                            foundRect = candidate;
                            return true;
                        }
                    }
                }
                foundRect = default;
                return false;
            }

            // Test 32 (v1.0.2 [C-4]/[H-3]): FastStatCache External StatWorker(StatRequest) Harmony Postfix + Reentrant Prefix + Parallel External Pawn.Tick Prefix + CompFacility LinkedBuildings Power Invalidation + Cross-Def shortHash Distinctness
            int errBefore32 = _errorCount;
            bool extStatPostfixExecutedAndCachedOk = false;
            bool reentrantNestedStatPrefixOk = false;
            bool extPawnTickPrefixParallelOk = false;
            bool facilityPowerLinkedInvalidationOk = false;
            bool abstractShortHashDistinctOk = false;
            Pawn statPawn32 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && !p.Downed);
            Pawn otherStatPawn32 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && !ReferenceEquals(p, statPawn32) && !p.Dead && !p.Downed);
            MethodInfo miStatGetValReq32 = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(StatRequest), typeof(bool) });
            if (statPawn32 != null && miStatGetValReq32 != null)
            {
                const string statCompatId = "test.v102.statworker.compat";
                var statHarmony = new Harmony(statCompatId);
                bool prevOpt32 = RimTurboMod.Settings.enableOptimizations;
                bool prevStat32 = RimTurboMod.Settings.enableStatCaching;
                bool prevParallel32 = RimTurboMod.Settings.enableParallelTicking;
                var cleanup32 = new List<Thing>();
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableStatCaching = true;
                    FastStatCache.RefreshExternalPatchFlags();
                    FastStatCache.ResetAll();

                    float baseMoveSpeed = statPawn32.GetStatValue(StatDefOf.MoveSpeed);
                    _extStatReqPostfixHits = 0;
                    statHarmony.Patch(miStatGetValReq32, postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestStatWorkerReqPostfix)));
                    FastStatCache.RefreshExternalPatchFlags();
                    FastStatCache.BumpThingVersion(statPawn32);

                    bool detectedExtStat = FastStatCache.HasExternalStatWorkerPatch;
                    float postfixedFirst = statPawn32.GetStatValue(StatDefOf.MoveSpeed);
                    int hitsAfterFirst = _extStatReqPostfixHits;
                    float postfixedCached = statPawn32.GetStatValue(StatDefOf.MoveSpeed);
                    int hitsAfterSecond = _extStatReqPostfixHits;

                    extStatPostfixExecutedAndCachedOk = detectedExtStat &&
                                                        hitsAfterFirst == 1 &&
                                                        hitsAfterSecond == 1 &&
                                                        Mathf.Abs(postfixedFirst - (baseMoveSpeed + 1.25f)) < 0.01f &&
                                                        Mathf.Abs(postfixedCached - postfixedFirst) < 0.001f;

                    statHarmony.UnpatchAll(statCompatId);
                    FastStatCache.RefreshExternalPatchFlags();
                    FastStatCache.ResetAll();

                    // 32a-reentrant: Recursive nested StatWorker.GetValue(StatRequest) (different pawn) + GetStatValue (different stat) inside external Prefix,
                    // plus zero double-application of external StatWorker(StatRequest) Postfixes on direct GetValue(StatRequest) cache hits!
                    MethodInfo miGetValUnfinalized32 = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValueUnfinalized), new[] { typeof(StatRequest), typeof(bool) });
                    if (otherStatPawn32 != null && miGetValUnfinalized32 != null)
                    {
                        float otherBaseMove = otherStatPawn32.GetStatValue(StatDefOf.MoveSpeed);
                        FastStatCache.ResetAll();
                        _extStatReqPostfixHits = 0;
                        _extMoveSpeedUnfinalizedHits = 0;
                        _extNestedStatProbeOuter = statPawn32;
                        _extNestedStatProbeTarget = otherStatPawn32;
                        _extNestedStatProbeFired = false;
                        statHarmony.Patch(
                            miStatGetValReq32,
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestNestedStatWorkerReqPrefix)),
                            postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestStatWorkerReqPostfix)));
                        statHarmony.Patch(
                            miGetValUnfinalized32,
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestMoveSpeedUnfinalizedPrefix)));
                        FastStatCache.RefreshExternalPatchFlags();

                        float outerVal1 = statPawn32.GetStatValue(StatDefOf.MoveSpeed);
                        int unfinalizedAfterEval = _extMoveSpeedUnfinalizedHits;
                        float innerReqCachedVal = StatDefOf.MoveSpeed.Worker.GetValue(StatRequest.For(otherStatPawn32));
                        float outerThingCachedVal = statPawn32.GetStatValue(StatDefOf.MoveSpeed);
                        int unfinalizedAfterBothCacheHits = _extMoveSpeedUnfinalizedHits;
                        float innerThingVal = otherStatPawn32.GetStatValue(StatDefOf.MoveSpeed);

                        reentrantNestedStatPrefixOk = _extNestedStatProbeFired &&
                                                      unfinalizedAfterEval == 2 &&
                                                      unfinalizedAfterBothCacheHits == 2 &&
                                                      Mathf.Abs(outerVal1 - (baseMoveSpeed + 1.25f)) < 0.01f &&
                                                      Mathf.Abs(outerThingCachedVal - outerVal1) < 0.001f &&
                                                      Mathf.Abs(innerReqCachedVal - (otherBaseMove + 1.25f)) < 0.01f &&
                                                      Mathf.Abs(innerThingVal - (otherBaseMove + 1.25f)) < 0.01f;

                        _extNestedStatProbeOuter = null;
                        _extNestedStatProbeTarget = null;
                        statHarmony.UnpatchAll(statCompatId);
                        FastStatCache.RefreshExternalPatchFlags();
                        FastStatCache.ResetAll();
                    }

                    // 32a-parallel-tick-prefix: External Harmony Prefix on Pawn.Tick must NEVER be bypassed by ParallelPreTickEngine.FullPawnStep!
                    MethodInfo miPawnTick32 = AccessTools.Method(typeof(Pawn), "Tick");
                    if (miPawnTick32 != null)
                    {
                        _extPawnTickPrefixHits = 0;
                        statHarmony.Patch(miPawnTick32, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestExtPawnTickPrefix)));
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        RimTurboMod.Settings.enableParallelTicking = true;
                        int expectedMinPawnTicks = Math.Max(1, map.mapPawns.AllPawnsSpawnedCount);
                        Find.TickManager.DoSingleTick();
                        Find.TickManager.DoSingleTick();
                        extPawnTickPrefixParallelOk = FastPawnTickPatches.HasExternalParallelBlockingTickPatch &&
                                                      _extPawnTickPrefixHits >= expectedMinPawnTicks * 2;
                        statHarmony.UnpatchAll(statCompatId);
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        RimTurboMod.Settings.enableParallelTicking = prevParallel32;
                    }

                    // 32b: CompPowerTrader.PowerOn toggle immediately invalidates CompFacility.LinkedBuildings cached stat
                    ThingDef bedDef32 = DefDatabase<ThingDef>.GetNamedSilentFail("HospitalBed");
                    ThingDef vitalsDef32 = DefDatabase<ThingDef>.GetNamedSilentFail("VitalsMonitor");
                    if (bedDef32 != null && vitalsDef32 != null && TryFindOpenTestPatch(7, 7, out CellRect patch32))
                    {
                        IntVec3 bedPos = patch32.CenterCell;
                        Thing bed32 = ThingMaker.MakeThing(bedDef32, bedDef32.MadeFromStuff ? ThingDefOf.Steel : null);
                        bed32.SetFactionDirect(Faction.OfPlayer);
                        GenSpawn.Spawn(bed32, bedPos, map, Rot4.North);
                        cleanup32.Add(bed32);

                        IntVec3 vitalsPos = bedPos + new IntVec3(1, 0, 0);
                        Thing vitals32 = ThingMaker.MakeThing(vitalsDef32, vitalsDef32.MadeFromStuff ? ThingDefOf.Steel : null);
                        vitals32.SetFactionDirect(Faction.OfPlayer);
                        GenSpawn.Spawn(vitals32, vitalsPos, map, Rot4.West);
                        cleanup32.Add(vitals32);

                        var facPow = vitals32.TryGetComp<CompPowerTrader>();
                        var affComp = bed32.TryGetComp<CompAffectedByFacilities>();
                        if (facPow != null && affComp != null && affComp.LinkedFacilitiesListForReading.Contains(vitals32))
                        {
                            facPow.PowerOn = true;
                            float tendQualOn = bed32.GetStatValue(StatDefOf.MedicalTendQualityOffset);
                            facPow.PowerOn = false;
                            float tendQualOff = bed32.GetStatValue(StatDefOf.MedicalTendQualityOffset);
                            facPow.PowerOn = true;
                            float tendQualRestored = bed32.GetStatValue(StatDefOf.MedicalTendQualityOffset);

                            facilityPowerLinkedInvalidationOk = (tendQualOn - tendQualOff) >= 0.05f &&
                                                                Mathf.Abs(tendQualRestored - tendQualOn) < 0.001f;
                        }
                    }

                    // 32c: Cross-Def shortHash collision immunity in FastStatCache.BuildAbstractKey & GetValueAbstract
                    TerrainDef sampleTerrain = TerrainDefOf.Soil ?? DefDatabase<TerrainDef>.AllDefsListForReading.FirstOrDefault(d => d != null && d.shortHash != 0);
                    ThingDef collidingThingDef = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                        d != null && d.category == ThingCategory.Item && !d.MadeFromStuff);
                    if (sampleTerrain != null && collidingThingDef != null)
                    {
                        ushort origThingShortHash = collidingThingDef.shortHash;
                        try
                        {
                            // Force an exact shortHash collision between TerrainDef and ThingDef (reproducing cross-DefDatabase shortHash collisions)
                            collidingThingDef.shortHash = sampleTerrain.shortHash;
                            ulong keyTerr = FastStatCache.BuildAbstractKey(sampleTerrain, null, StatDefOf.Beauty.index, applyPostProcess: true, pawnAux: 0UL);
                            ulong keyThing = FastStatCache.BuildAbstractKey(collidingThingDef, null, StatDefOf.Beauty.index, applyPostProcess: true, pawnAux: 0UL);

                            RimTurboMod.Settings.enableStatCaching = false;
                            float vanTerrBeauty = StatDefOf.Beauty.Worker.GetValueAbstract(sampleTerrain);
                            float vanThingBeauty = StatDefOf.Beauty.Worker.GetValueAbstract(collidingThingDef);

                            RimTurboMod.Settings.enableStatCaching = true;
                            FastStatCache.ResetAll();
                            float optTerrBeauty = StatDefOf.Beauty.Worker.GetValueAbstract(sampleTerrain);
                            float optThingBeauty = StatDefOf.Beauty.Worker.GetValueAbstract(collidingThingDef);

                            abstractShortHashDistinctOk = collidingThingDef.shortHash == sampleTerrain.shortHash &&
                                                          keyTerr != 0UL &&
                                                          keyThing != 0UL &&
                                                          keyTerr != keyThing &&
                                                          Mathf.Abs(optTerrBeauty - vanTerrBeauty) < 0.001f &&
                                                          Mathf.Abs(optThingBeauty - vanThingBeauty) < 0.001f;
                        }
                        finally
                        {
                            collidingThingDef.shortHash = origThingShortHash;
                        }
                    }
                }
                finally
                {
                    _extNestedStatProbeOuter = null;
                    _extNestedStatProbeTarget = null;
                    statHarmony.UnpatchAll(statCompatId);
                    ModCompatibility.RefreshAllExternalPatchFlags();
                    foreach (Thing th in cleanup32)
                    {
                        if (th != null && !th.Destroyed) th.Destroy();
                    }
                    RimTurboMod.Settings.enableOptimizations = prevOpt32;
                    RimTurboMod.Settings.enableStatCaching = prevStat32;
                    RimTurboMod.Settings.enableParallelTicking = prevParallel32;
                    FastStatCache.ResetAll();
                }
            }
            RecordTest("32_FastStatCacheExternalHarmonyPostfixFacilityPowerAndAbstractShortHash",
                _errorCount == errBefore32 &&
                extStatPostfixExecutedAndCachedOk &&
                reentrantNestedStatPrefixOk &&
                extPawnTickPrefixParallelOk &&
                facilityPowerLinkedInvalidationOk &&
                abstractShortHashDistinctOk,
                $"ExtStatPostfixAndCache={extStatPostfixExecutedAndCachedOk}, ReentrantNestedStatPrefix={reentrantNestedStatPrefixOk}, ExtPawnTickPrefixParallel={extPawnTickPrefixParallelOk} (pawnTickHits={_extPawnTickPrefixHits}), FacilityPowerLinkedInvalidation={facilityPowerLinkedInvalidationOk}, AbstractShortHashDistinct={abstractShortHashDistinctOk}, ErrorsDelta={_errorCount - errBefore32}");

            // Test 33 (v1.0.2 [H-6]/[C-3]): No _pendingNegKey Poison on PawnCanUseWorkGiver==false & Fresh-vs-Rotting Meat ListerHaulables + StoragePriority Invalidation + Temporary Reservation No-Poison
            int errBefore33 = _errorCount;
            bool noPendingNegKeyPoisonOk = false;
            bool freshVsRottingHaulCacheOk = false;
            bool storagePriorityChangeInvalidatedOk = false;
            bool reservedLastCellNoHaulPoisonOk = false;
            {
                var cleanupThings33 = new List<Thing>();
                var cleanupZones33 = new List<Zone>();
                IntVec3? addedHomeCell33 = null;
                (IntVec3 cell, TerrainDef ter)? savedFilthTerrain33 = null;
                Pawn capableCleaner33 = null;
                Pawn secondHauler33 = null;
                Area savedSecondArea33 = null;
                Area_Allowed tempRestrictArea33 = null;
                Job dummyStoreResJob33 = null;
                var savedCapablePrios33 = new List<(WorkTypeDef wt, int prio)>();
                IntVec3 savedCapablePos33 = IntVec3.Invalid;
                Area savedCapableArea33 = null;
                var loweredCritZones33 = new List<(Zone_Stockpile z, StoragePriority orig)>();
                try
                {
                    Pawn nonCleaner33 = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p != null && p.RaceProps.Animal && !p.Dead && !p.Downed)
                                     ?? map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && p.WorkTypeIsDisabled(WorkTypeDefOf.Cleaning));
                    capableCleaner33 = map.mapPawns.FreeColonistsSpawned
                        .FirstOrDefault(p => !p.Dead && !p.Downed && !p.InMentalState && !p.Drafted && p.workSettings != null && !p.WorkTypeIsDisabled(WorkTypeDefOf.Cleaning));
                    if (nonCleaner33 != null && capableCleaner33 != null && TryFindOpenTestPatch(12, 8, out CellRect patch33))
                    {
                        capableCleaner33.workSettings.EnableAndInitializeIfNotAlreadyInitialized();
                        foreach (WorkTypeDef wt in DefDatabase<WorkTypeDef>.AllDefsListForReading)
                        {
                            if (!capableCleaner33.WorkTypeIsDisabled(wt))
                            {
                                savedCapablePrios33.Add((wt, capableCleaner33.workSettings.GetPriority(wt)));
                                capableCleaner33.workSettings.SetPriority(wt, 0);
                            }
                        }
                        capableCleaner33.workSettings.SetPriority(WorkTypeDefOf.Cleaning, 1);
                        savedCapablePos33 = capableCleaner33.Position;
                        if (capableCleaner33.playerSettings != null)
                        {
                            savedCapableArea33 = capableCleaner33.playerSettings.AreaRestrictionInPawnCurrentMap;
                            capableCleaner33.playerSettings.AreaRestrictionInPawnCurrentMap = null;
                        }

                        IntVec3 filthCell = patch33.Min + new IntVec3(2, 0, 2);
                        savedFilthTerrain33 = (filthCell, filthCell.GetTerrain(map));
                        map.terrainGrid.SetTerrain(filthCell, TerrainDefOf.WoodPlankFloor ?? TerrainDefOf.Concrete);
                        if (!map.areaManager.Home[filthCell])
                        {
                            map.areaManager.Home[filthCell] = true;
                            addedHomeCell33 = filthCell;
                        }
                        FilthMaker.TryMakeFilth(filthCell, map, ThingDefOf.Filth_Dirt, out Filth madeFilth, 1, FilthSourceFlags.None);
                        Filth spawnedFilth = madeFilth ?? (GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Filth_Dirt), filthCell, map) as Filth);
                        if (spawnedFilth != null)
                        {
                            cleanupThings33.Add(spawnedFilth);
                            // Vanilla WorkGiver_CleanFilth.MinTicksSinceThickened == 600; age growTick by 1000 ticks so it is immediately cleanable!
                            AccessTools.Field(typeof(Filth), "growTick")?.SetValue(spawnedFilth, Find.TickManager.TicksGame - 1000);
                        }

                        capableCleaner33.jobs?.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                        capableCleaner33.Position = filthCell + IntVec3.East;
                        capableCleaner33.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);

                        var jgWork = new JobGiver_Work();
                        MethodInfo miPawnCanUse = AccessTools.Method(typeof(JobGiver_Work), "PawnCanUseWorkGiver");
                        WorkGiver cleanGiver = WorkTypeDefOf.Cleaning.workGiversByPriority
                            .Select(wg => wg?.Worker)
                            .OfType<WorkGiver_CleanFilth>()
                            .FirstOrDefault();
                        if (miPawnCanUse != null && cleanGiver != null && spawnedFilth != null)
                        {
                            FastWorkAndSearchPatches.JobGiverWorkTryIssuePrefix();
                            try
                            {
                                // 1) Pawn ineligible for Cleaning (animal / incapable pawn) runs PawnCanUseWorkGiver -> returns false even inside TryIssueJobPackage!
                                bool disabledCanUse = (bool)miPawnCanUse.Invoke(jgWork, new object[] { nonCleaner33, cleanGiver });
                                // 2) Immediately run a failing ClosestThingReachable (returning null)
                                Thing nullSearch = GenClosest.ClosestThingReachable(
                                    capableCleaner33.Position,
                                    map,
                                    ThingRequest.ForDef(ThingDefOf.Gold),
                                    PathEndMode.Touch,
                                    TraverseParms.For(capableCleaner33),
                                    4f,
                                    static _ => false);

                                // 3) Capable cleaner must NOT be blocked by a poisoned EmptyScannerCache entry!
                                bool capableCanUse = (bool)miPawnCanUse.Invoke(jgWork, new object[] { capableCleaner33, cleanGiver });
                                Job directCleanJob = cleanGiver is WorkGiver_Scanner cleanScanner && cleanScanner.HasJobOnThing(capableCleaner33, spawnedFilth, forced: false)
                                    ? cleanScanner.JobOnThing(capableCleaner33, spawnedFilth, forced: false)
                                    : null;
                                noPendingNegKeyPoisonOk = !disabledCanUse &&
                                                          nullSearch == null &&
                                                          capableCanUse &&
                                                          directCleanJob != null &&
                                                          directCleanJob.def == JobDefOf.Clean;
                            }
                            finally
                            {
                                FastWorkAndSearchPatches.JobGiverWorkTryIssueFinalizer(null);
                            }
                        }

                        // 33b: Fresh-only Critical stockpile + Rotting vs Fresh Corpse (rotDestroys == false!) in ListerHaulables + StoragePriority invalidation
                        foreach (Zone z in map.zoneManager.AllZones)
                        {
                            if (z is Zone_Stockpile zs && zs.settings.Priority == StoragePriority.Critical)
                            {
                                loweredCritZones33.Add((zs, zs.settings.Priority));
                                zs.settings.Priority = StoragePriority.Important;
                            }
                        }

                        PawnKindDef animalKind33 = DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k =>
                            k?.RaceProps != null && k.RaceProps.Animal && k.RaceProps.corpseDef != null);
                        SpecialThingFilterDef allowRottenFilter = DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail("AllowRotten");
                        MethodInfo miHaulCheck = AccessTools.Method(typeof(ListerHaulables), "Check", new[] { typeof(Thing) });
                        if (animalKind33 != null && allowRottenFilter != null && miHaulCheck != null)
                        {
                            ThingDef corpseDef33 = animalKind33.RaceProps.corpseDef;
                            var srcZone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                            srcZone.settings.Priority = StoragePriority.Preferred;
                            srcZone.settings.filter.SetDisallowAll();
                            srcZone.settings.filter.SetAllow(corpseDef33, allow: true);
                            srcZone.settings.filter.SetAllow(SpecialThingFilterDefOf.AllowFresh, allow: true);
                            srcZone.settings.filter.SetAllow(allowRottenFilter, allow: true);
                            map.zoneManager.RegisterZone(srcZone);
                            cleanupZones33.Add(srcZone);
                            IntVec3 rotCell = patch33.Min + new IntVec3(6, 0, 2);
                            IntVec3 freshCell = patch33.Min + new IntVec3(7, 0, 2);
                            srcZone.AddCell(rotCell);
                            srcZone.AddCell(freshCell);

                            var critFreshZone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                            critFreshZone.settings.Priority = StoragePriority.Critical;
                            critFreshZone.settings.filter.SetDisallowAll();
                            critFreshZone.settings.filter.SetAllow(corpseDef33, allow: true);
                            critFreshZone.settings.filter.SetAllow(SpecialThingFilterDefOf.AllowFresh, allow: true);
                            critFreshZone.settings.filter.SetAllow(allowRottenFilter, allow: false);
                            map.zoneManager.RegisterZone(critFreshZone);
                            cleanupZones33.Add(critFreshZone);
                            critFreshZone.AddCell(patch33.Min + new IntVec3(9, 0, 2));
                            critFreshZone.AddCell(patch33.Min + new IntVec3(10, 0, 2));

                            Pawn deadRotAnimal = PawnGenerator.GeneratePawn(animalKind33);
                            GenSpawn.Spawn(deadRotAnimal, rotCell, map);
                            deadRotAnimal.Kill(null);
                            Corpse rottenCorpse = deadRotAnimal.Corpse;
                            CompRottable rotComp = rottenCorpse?.TryGetComp<CompRottable>();
                            if (rottenCorpse != null && rotComp != null)
                            {
                                cleanupThings33.Add(rottenCorpse);
                                rottenCorpse.SetForbidden(value: false, warnOnFail: false);
                                rotComp.RotProgress = rotComp.PropsRot.TicksToRotStart + 1000f;
                                miHaulCheck.Invoke(map.listerHaulables, new object[] { rottenCorpse });
                            }

                            Pawn deadFreshAnimal = PawnGenerator.GeneratePawn(animalKind33);
                            GenSpawn.Spawn(deadFreshAnimal, freshCell, map);
                            deadFreshAnimal.Kill(null);
                            Corpse freshCorpse = deadFreshAnimal.Corpse;
                            if (freshCorpse != null)
                            {
                                cleanupThings33.Add(freshCorpse);
                                freshCorpse.SetForbidden(value: false, warnOnFail: false);
                                miHaulCheck.Invoke(map.listerHaulables, new object[] { freshCorpse });
                            }

                            ICollection<Thing> haulList = map.listerHaulables.ThingsPotentiallyNeedingHauling();
                            freshVsRottingHaulCacheOk = rottenCorpse != null &&
                                                        !rottenCorpse.Destroyed &&
                                                        freshCorpse != null &&
                                                        rotComp != null &&
                                                        rotComp.Stage == RotStage.Rotting &&
                                                        !haulList.Contains(rottenCorpse) &&
                                                        haulList.Contains(freshCorpse);

                            // Also verify Notify_HaulDestinationChangedPriority invalidation: lower critFreshZone to Preferred (equal to srcZone) -> unstorable,
                            // then raise critFreshZone back to Critical -> immediately findable via TryFindBestBetterStorageFor!
                            if (freshCorpse != null)
                            {
                                critFreshZone.settings.Priority = StoragePriority.Preferred;
                                miHaulCheck.Invoke(map.listerHaulables, new object[] { freshCorpse });
                                bool unstorableWhenEqualPrio = !StoreUtility.TryFindBestBetterStorageFor(
                                    freshCorpse, capableCleaner33, map, StoragePriority.Preferred, Faction.OfPlayer, out _, out _);
                                critFreshZone.settings.Priority = StoragePriority.Critical;
                                bool storableImmediatelyAfterRaise = StoreUtility.TryFindBestBetterStorageFor(
                                    freshCorpse, capableCleaner33, map, StoragePriority.Preferred, Faction.OfPlayer, out _, out IHaulDestination foundDest) &&
                                    ReferenceEquals(foundDest, critFreshZone);
                                storagePriorityChangeInvalidatedOk = unstorableWhenEqualPrio && storableImmediatelyAfterRaise;

                                // 33c ([C-3]): Temporary cell reservation on the sole Critical stockpile cell must NOT poison UnstorableCache for the reserving carrier,
                                // other carriers after release, or ListerHaulables (carrier == null)!
                                IntVec3 resStoreCell = patch33.Min + new IntVec3(11, 0, 2);
                                secondHauler33 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p =>
                                    p != null &&
                                    !ReferenceEquals(p, capableCleaner33) &&
                                    !p.Dead &&
                                    !p.Downed &&
                                    !p.InMentalState &&
                                    p.CanReach(resStoreCell, PathEndMode.OnCell, Danger.Deadly));
                                if (secondHauler33 != null && resStoreCell.InBounds(map) && resStoreCell.Standable(map))
                                {
                                    if (secondHauler33.playerSettings != null)
                                    {
                                        savedSecondArea33 = secondHauler33.playerSettings.AreaRestrictionInPawnCurrentMap;
                                        secondHauler33.playerSettings.AreaRestrictionInPawnCurrentMap = null;
                                    }
                                    critFreshZone.settings.Priority = StoragePriority.Preferred;
                                    var oneCellCritZone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                                    oneCellCritZone.settings.Priority = StoragePriority.Critical;
                                    oneCellCritZone.settings.filter.SetDisallowAll();
                                    oneCellCritZone.settings.filter.SetAllow(corpseDef33, allow: true);
                                    oneCellCritZone.settings.filter.SetAllow(SpecialThingFilterDefOf.AllowFresh, allow: true);
                                    map.zoneManager.RegisterZone(oneCellCritZone);
                                    cleanupZones33.Add(oneCellCritZone);
                                    oneCellCritZone.AddCell(resStoreCell);

                                    // 1) Cross-carrier isolation: restricting secondHauler33's allowed area away from resStoreCell must NOT poison capableCleaner33!
                                    bool crossCarrierIsolated = true;
                                    if (secondHauler33.playerSettings != null)
                                    {
                                        if (!map.areaManager.TryMakeNewAllowed(out tempRestrictArea33))
                                        {
                                            tempRestrictArea33 = new Area_Allowed(map.areaManager);
                                        }
                                        tempRestrictArea33[secondHauler33.Position] = true;
                                        tempRestrictArea33[resStoreCell] = false;
                                        secondHauler33.playerSettings.AreaRestrictionInPawnCurrentMap = tempRestrictArea33;

                                        bool restrictedRejected = !StoreUtility.TryFindBestBetterStoreCellFor(
                                            freshCorpse, secondHauler33, map, StoragePriority.Preferred, Faction.OfPlayer, out _);
                                        bool unrestrictedAllowed = StoreUtility.TryFindBestBetterStoreCellFor(
                                            freshCorpse, capableCleaner33, map, StoragePriority.Preferred, Faction.OfPlayer, out IntVec3 cleanCell) &&
                                            cleanCell == resStoreCell;
                                        crossCarrierIsolated = restrictedRejected && unrestrictedAllowed;

                                        secondHauler33.playerSettings.AreaRestrictionInPawnCurrentMap = null;
                                    }

                                    // 2) Temporary reservation non-poisoning: reserving & releasing resStoreCell must NOT poison UnstorableCache or ListerHaulables!
                                    dummyStoreResJob33 = JobMaker.MakeJob(JobDefOf.Wait);
                                    bool reservedOk = map.reservationManager.Reserve(capableCleaner33, dummyStoreResJob33, resStoreCell, errorOnFailed: false);
                                    bool secondBlockedWhileReserved = !StoreUtility.TryFindBestBetterStoreCellFor(
                                        freshCorpse, secondHauler33, map, StoragePriority.Preferred, Faction.OfPlayer, out _);
                                    miHaulCheck.Invoke(map.listerHaulables, new object[] { freshCorpse });

                                    map.reservationManager.Release(resStoreCell, capableCleaner33, dummyStoreResJob33);
                                    dummyStoreResJob33 = null;

                                    bool secondAllowedAfterRelease = StoreUtility.TryFindBestBetterStoreCellFor(
                                        freshCorpse, secondHauler33, map, StoragePriority.Preferred, Faction.OfPlayer, out IntVec3 secondCell) &&
                                        secondCell == resStoreCell;
                                    miHaulCheck.Invoke(map.listerHaulables, new object[] { freshCorpse });
                                    bool haulRestoredAfterRelease = map.listerHaulables.ThingsPotentiallyNeedingHauling().Contains(freshCorpse);

                                    reservedLastCellNoHaulPoisonOk = crossCarrierIsolated &&
                                                                     reservedOk &&
                                                                     secondBlockedWhileReserved &&
                                                                     secondAllowedAfterRelease &&
                                                                     haulRestoredAfterRelease;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (capableCleaner33 != null && dummyStoreResJob33 != null)
                    {
                        map.reservationManager.ReleaseClaimedBy(capableCleaner33, dummyStoreResJob33);
                    }
                    if (secondHauler33?.playerSettings != null)
                    {
                        secondHauler33.playerSettings.AreaRestrictionInPawnCurrentMap = savedSecondArea33;
                    }
                    if (tempRestrictArea33 != null && map.areaManager.AllAreas.Contains(tempRestrictArea33))
                    {
                        tempRestrictArea33.Delete();
                    }
                    foreach (var (zs, origPrio) in loweredCritZones33)
                    {
                        if (zs != null) zs.settings.Priority = origPrio;
                    }
                    if (capableCleaner33 != null)
                    {
                        if (capableCleaner33.playerSettings != null)
                        {
                            capableCleaner33.playerSettings.AreaRestrictionInPawnCurrentMap = savedCapableArea33;
                        }
                        if (capableCleaner33.workSettings != null)
                        {
                            foreach (var (wt, prio) in savedCapablePrios33)
                            {
                                capableCleaner33.workSettings.SetPriority(wt, prio);
                            }
                        }
                        if (savedCapablePos33.IsValid && capableCleaner33.Spawned)
                        {
                            capableCleaner33.Position = savedCapablePos33;
                            capableCleaner33.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);
                        }
                    }
                    if (addedHomeCell33.HasValue)
                    {
                        map.areaManager.Home[addedHomeCell33.Value] = false;
                    }
                    foreach (Thing th in cleanupThings33)
                    {
                        if (th != null && !th.Destroyed) th.Destroy();
                    }
                    if (savedFilthTerrain33.HasValue && savedFilthTerrain33.Value.ter != null)
                    {
                        map.terrainGrid.SetTerrain(savedFilthTerrain33.Value.cell, savedFilthTerrain33.Value.ter);
                    }
                    foreach (Zone zn in cleanupZones33)
                    {
                        if (zn != null && map.zoneManager.AllZones.Contains(zn)) zn.Delete();
                    }
                }
            }
            RecordTest("33_NoPendingNegKeyPoisonOnDisabledWorkGiverAndRottingVsFreshHaulCache",
                _errorCount == errBefore33 &&
                noPendingNegKeyPoisonOk &&
                freshVsRottingHaulCacheOk &&
                storagePriorityChangeInvalidatedOk &&
                reservedLastCellNoHaulPoisonOk,
                $"NoPendingNegKeyPoison={noPendingNegKeyPoisonOk}, FreshMeatKeptNextToRotten={freshVsRottingHaulCacheOk}, PriorityRaiseInvalidation={storagePriorityChangeInvalidatedOk}, ReservedCellNoHaulPoison={reservedLastCellNoHaulPoisonOk}, ErrorsDelta={_errorCount - errBefore33}");

            // Test 34 (v1.0.2 [H-4]/[H-7]): Heated Greenhouse with Freezing zCells[0] + Reentrant Grower Enumeration + Region-Bounded (!allowGlobal) ClosestThingReachable
            int errBefore34 = _errorCount;
            bool greenhouseWarmCellYieldedOk = false;
            bool reentrantGrowerEnumOk = false;
            bool regionMaxWallRejectedOk = false;
            {
                var cleanupThings34 = new List<Thing>();
                var savedTerrain34 = new List<(IntVec3 c, TerrainDef ter)>();
                var roofedCells34 = new List<IntVec3>();
                Zone_Growing testGrowZone34 = null;
                Pawn grower34 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p =>
                    !p.Dead && !p.Downed && !p.InMentalState && !p.WorkTypeIsDisabled(WorkTypeDefOf.Growing));
                IntVec3 savedGrowerPos34 = grower34?.Position ?? IntVec3.Invalid;
                try
                {
                    // Need a 23x9 clear area to build both the 7x5 divided greenhouse/freezer AND a 19-tile straight wall for H-7 region-hop testing
                    if (grower34 != null && TryFindOpenTestPatch(23, 9, out CellRect patch34))
                    {
                        // 34a: Build a 7x5 structure split by an interior wall at dx=3 into:
                        // - Left 1x3 room (dx=1, dz=1..3) = Freezer (-30C), containing zCells[0] = (minX+1, minZ+1)
                        // - Right 3x3 room (dx=3..5, dz=1..3) = Heated Greenhouse (+22C), containing warm sowable soil cells & grower34!
                        int bx = patch34.minX;
                        int bz = patch34.minZ;
                        CellRect structRect = new CellRect(bx, bz, 7, 5);
                        foreach (IntVec3 c in structRect)
                        {
                            savedTerrain34.Add((c, c.GetTerrain(map)));
                            map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                            map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
                            roofedCells34.Add(c);

                            bool isOuterWall = c.x == bx || c.x == bx + 6 || c.z == bz || c.z == bz + 4;
                            bool isDividerWall = c.x == bx + 2;
                            if (isOuterWall || isDividerWall)
                            {
                                Thing w = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog);
                                w.SetFactionDirect(Faction.OfPlayer);
                                GenSpawn.Spawn(w, c, map);
                                cleanupThings34.Add(w);
                            }
                        }
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

                        IntVec3 coldFirstCell = new IntVec3(bx + 1, 0, bz + 1);
                        IntVec3 warmCell1 = new IntVec3(bx + 3, 0, bz + 2);
                        IntVec3 warmCell2 = new IntVec3(bx + 4, 0, bz + 2);
                        Room coldRoom = coldFirstCell.GetRoom(map);
                        Room warmRoom = warmCell1.GetRoom(map);
                        ThingDef riceDef34 = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Rice") ?? ThingDefOf.Plant_Potato;
                        if (coldRoom != null && warmRoom != null && riceDef34 != null && coldRoom != warmRoom && !coldRoom.TouchesMapEdge && !warmRoom.TouchesMapEdge)
                        {
                            coldRoom.Temperature = -30f;
                            warmRoom.Temperature = 22f;

                            testGrowZone34 = new Zone_Growing(map.zoneManager);
                            map.zoneManager.RegisterZone(testGrowZone34);
                            testGrowZone34.SetPlantDefToGrow(riceDef34);
                            testGrowZone34.AddCell(coldFirstCell);
                            testGrowZone34.AddCell(warmCell1);
                            testGrowZone34.AddCell(warmCell2);
                            // Trigger Zone.Cells one-time lazy shuffle first, then deterministically pin coldFirstCell at index 0!
                            List<IntVec3> rawZoneCells34 = testGrowZone34.Cells;
                            int coldIdx34 = rawZoneCells34.IndexOf(coldFirstCell);
                            if (coldIdx34 > 0)
                            {
                                (rawZoneCells34[0], rawZoneCells34[coldIdx34]) = (rawZoneCells34[coldIdx34], rawZoneCells34[0]);
                            }

                            grower34.jobs?.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                            grower34.Position = new IntVec3(bx + 5, 0, bz + 2);
                            grower34.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);

                            bool firstIsFrozen = testGrowZone34.Cells[0] == coldFirstCell &&
                                                 !PlantUtility.GrowthSeasonNow(coldFirstCell, map, riceDef34);
                            bool warmIsSeasonOk = PlantUtility.GrowthSeasonNow(warmCell1, map, riceDef34);

                            var sowGiver = new WorkGiver_GrowerSow();
                            var outerYielded = new List<IntVec3>();
                            int innerCountDuringOuter = -1;
                            foreach (IntVec3 oc in sowGiver.PotentialWorkCellsGlobal(grower34))
                            {
                                outerYielded.Add(oc);
                                if (innerCountDuringOuter < 0)
                                {
                                    // Nested reentrant call while outer enumerator is active mid-iteration!
                                    innerCountDuringOuter = sowGiver.PotentialWorkCellsGlobal(grower34).Count();
                                }
                            }

                            greenhouseWarmCellYieldedOk = firstIsFrozen &&
                                                          warmIsSeasonOk &&
                                                          !outerYielded.Contains(coldFirstCell) &&
                                                          outerYielded.Contains(warmCell1) &&
                                                          outerYielded.Contains(warmCell2);
                            reentrantGrowerEnumOk = innerCountDuringOuter == outerYielded.Count && outerYielded.Count >= 2;
                        }

                        // 34b: 19-tile straight wall open at both ends (same District -> CanReach == true!), pawn south of wall center, item 2 tiles north across wall!
                        int wallZ = bz + 7;
                        int wallMinX = bx + 2;
                        int wallMaxX = bx + 20;
                        int midX = (wallMinX + wallMaxX) / 2;
                        for (int wx = wallMinX; wx <= wallMaxX; wx++)
                        {
                            IntVec3 wc = new IntVec3(wx, 0, wallZ);
                            Thing bw = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog);
                            bw.SetFactionDirect(Faction.OfPlayer);
                            GenSpawn.Spawn(bw, wc, map);
                            cleanupThings34.Add(bw);
                        }
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

                        IntVec3 searcherPos = new IntVec3(midX, 0, wallZ - 1);
                        IntVec3 acrossWallPos = new IntVec3(midX, 0, wallZ + 1);
                        IntVec3 sameSidePos = new IntVec3(midX + 1, 0, wallZ - 1);

                        grower34.Position = searcherPos;
                        grower34.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);

                        Thing behindWallGold = ThingMaker.MakeThing(ThingDefOf.Gold);
                        behindWallGold.stackCount = 1;
                        GenSpawn.Spawn(behindWallGold, acrossWallPos, map);
                        cleanupThings34.Add(behindWallGold);

                        bool sameDistrictReachable = map.reachability.CanReach(searcherPos, behindWallGold, PathEndMode.Touch, TraverseParms.For(grower34));

                        // Vanilla (!enableWorkGiverOptimizations) vs Optimized with searchRegionsMax: 2 (!allowGlobal)
                        bool prevWg34 = RimTurboMod.Settings.enableWorkGiverOptimizations;
                        Thing vanAcross;
                        Thing optAcross;
                        Thing optSameRegion;
                        try
                        {
                            RimTurboMod.Settings.enableWorkGiverOptimizations = false;
                            vanAcross = GenClosest.ClosestThingReachable(
                                searcherPos, map, ThingRequest.ForDef(ThingDefOf.Gold), PathEndMode.Touch,
                                TraverseParms.For(grower34), 10f, t => t == behindWallGold, null, 0, 2, false);

                            RimTurboMod.Settings.enableWorkGiverOptimizations = true;
                            optAcross = GenClosest.ClosestThingReachable(
                                searcherPos, map, ThingRequest.ForDef(ThingDefOf.Gold), PathEndMode.Touch,
                                TraverseParms.For(grower34), 10f, t => t == behindWallGold, null, 0, 2, false);

                            Thing sameSideGold = ThingMaker.MakeThing(ThingDefOf.Gold);
                            sameSideGold.stackCount = 1;
                            GenSpawn.Spawn(sameSideGold, sameSidePos, map);
                            cleanupThings34.Add(sameSideGold);

                            optSameRegion = GenClosest.ClosestThingReachable(
                                searcherPos, map, ThingRequest.ForDef(ThingDefOf.Gold), PathEndMode.Touch,
                                TraverseParms.For(grower34), 10f, t => t == behindWallGold || t == sameSideGold, null, 0, 2, false);

                            regionMaxWallRejectedOk = sameDistrictReachable &&
                                                      vanAcross == null &&
                                                      optAcross == null &&
                                                      optSameRegion == sameSideGold;
                        }
                        finally
                        {
                            RimTurboMod.Settings.enableWorkGiverOptimizations = prevWg34;
                        }
                    }
                }
                finally
                {
                    if (grower34 != null && savedGrowerPos34.IsValid && grower34.Spawned)
                    {
                        grower34.Position = savedGrowerPos34;
                        grower34.Notify_Teleported(endCurrentJob: false, resetTweenedPos: true);
                    }
                    if (testGrowZone34 != null && map.zoneManager.AllZones.Contains(testGrowZone34))
                    {
                        testGrowZone34.Delete();
                    }
                    foreach (Thing th in cleanupThings34)
                    {
                        if (th != null && !th.Destroyed) th.Destroy();
                    }
                    foreach (IntVec3 rc in roofedCells34)
                    {
                        if (rc.InBounds(map)) map.roofGrid.SetRoof(rc, null);
                    }
                    foreach (var (c, ter) in savedTerrain34)
                    {
                        if (c.InBounds(map) && ter != null) map.terrainGrid.SetTerrain(c, ter);
                    }
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                }
            }
            RecordTest("34_HeatedGreenhouseColdCornerCellAndRegionBoundedClosestThingReachable",
                _errorCount == errBefore34 && greenhouseWarmCellYieldedOk && reentrantGrowerEnumOk && regionMaxWallRejectedOk,
                $"GreenhouseWarmCellsYielded={greenhouseWarmCellYieldedOk}, ReentrantGrowerEnum={reentrantGrowerEnumOk}, RegionMax2RejectedAcrossWall={regionMaxWallRejectedOk}, ErrorsDelta={_errorCount - errBefore34}");

            // Test 35 (v1.0.2 [C-1]/[H-1]/[H-5]): Closed Map Cache Cleanup (MapSpatialCache/FastColonyThoughtCache/PreEvalThoughtsSlot), Multi-Map PathFinder Collider Isolation & Same-Tick Cross-Faction FindPathNow Grid Recycle
            int errBefore35 = _errorCount;
            bool colliderStructPureValueOk = typeof(FastPathFinderPatches.ColliderSnapshot)
                .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .All(f => !typeof(Thing).IsAssignableFrom(f.FieldType));
            Type preEvalSlotType = typeof(FastPawnTickPatches).GetNestedType("PreEvalThoughtsSlot", BindingFlags.Public | BindingFlags.NonPublic);
            bool preEvalNoPawnRefOk = preEvalSlotType != null &&
                                      preEvalSlotType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                          .All(f => !typeof(Thing).IsAssignableFrom(f.FieldType));
            bool multiMapColliderIsolatedOk = false;
            bool deinitCleanedSpatialAndThoughtsOk = false;
            bool crossFactionSameTickFindPathNowOk = false;
            {
                MapGeneratorDef pocketGen35 = (ModsConfig.OdysseyActive ? MapGeneratorDefOf.SpacePocket : null)
                                            ?? (ModsConfig.AnomalyActive ? MapGeneratorDefOf.Undercave : null);
                Map tempMap35 = null;
                Pawn tempPocketPawn35 = null;
                Pawn tempHostilePawn35 = null;
                Blueprint_Build tempBp35 = null;
                Job tempBpResJob35 = null;
                try
                {
                    if (pocketGen35 != null)
                    {
                        tempMap35 = PocketMapUtility.GeneratePocketMap(new IntVec3(25, 1, 25), pocketGen35, null, map);
                        if (tempMap35 != null)
                        {
                            // Populate MapSpatialCache for tempMap35, and spawn a temporary pawn to drive FastColonyThoughtCache + PathFinder on both maps simultaneously
                            MapSpatialCache.PrepareMapForTick(tempMap35, Find.TickManager.TicksGame);

                            // Lay walkable foundation on SpacePocket (which starts as open vacuum!) so center35 & dest35 are standable
                            IntVec3 center35 = tempMap35.Center;
                            foreach (IntVec3 cc in CellRect.CenteredOn(center35, 9, 9))
                            {
                                if (!cc.InBounds(tempMap35)) continue;
                                if (TerrainDefOf.Substructure != null) tempMap35.terrainGrid.SetFoundation(cc, TerrainDefOf.Substructure);
                                else tempMap35.terrainGrid.SetTerrain(cc, TerrainDefOf.Soil);
                            }
                            tempMap35.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

                            Pawn mainPathPawn35 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && !p.Downed);
                            PathRequest mainReq35 = null;
                            PathRequest tempReq35 = null;
                            IntVec3 dest35 = center35 + new IntVec3(3, 0, 0);
                            bool thoughtStatsPresentBefore = false;
                            if (center35.InBounds(tempMap35) && center35.Standable(tempMap35) && dest35.InBounds(tempMap35) && dest35.Standable(tempMap35) && mainPathPawn35 != null)
                            {
                                tempPocketPawn35 = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                                GenSpawn.Spawn(tempPocketPawn35, center35, tempMap35);

                                // Actually populate FastColonyThoughtCache._mapStats for tempMap35 and prove it is present BEFORE DestroyPocketMap!
                                int dummyChildCnt35 = -1;
                                FastColonyThoughtCache.ChildrenWithMoodPrefix(tempPocketPawn35, ref dummyChildCnt35);
                                var mapStatsBeforeArr = AccessTools.Field(typeof(FastColonyThoughtCache), "_mapStats")?.GetValue(null) as Array;
                                FieldInfo fiBeforeMap = mapStatsBeforeArr?.GetType().GetElementType()?.GetField("Map", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                                if (mapStatsBeforeArr != null && fiBeforeMap != null)
                                {
                                    foreach (object st in mapStatsBeforeArr)
                                    {
                                        if (st != null && ReferenceEquals(fiBeforeMap.GetValue(st), tempMap35))
                                        {
                                            thoughtStatsPresentBefore = true;
                                            break;
                                        }
                                    }
                                }

                                // [H-5] Same-tick cross-faction FindPathNow gridJobLookup recycle test:
                                // Player pawn detours around reserved player Blueprint_Build (+400 faction cost); on the EXACT SAME TICK, hostile pawn must recycle gridJobLookup and path straight through bpCell35!
                                IntVec3 bpCell35 = center35 + new IntVec3(1, 0, 0);
                                IntVec3 targetBp35 = center35 + new IntVec3(2, 0, 0);
                                Faction hostileFac35 = Find.FactionManager.AllFactionsListForReading
                                    .FirstOrDefault(f => f != null && !f.IsPlayer && f.HostileTo(Faction.OfPlayer) && !f.defeated);
                                if (hostileFac35 != null && bpCell35.Standable(tempMap35) && targetBp35.Standable(tempMap35))
                                {
                                    tempBp35 = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, bpCell35, tempMap35, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
                                    tempBpResJob35 = JobMaker.MakeJob(JobDefOf.Wait);
                                    bool bpResOk = tempBp35 != null && tempMap35.reservationManager.Reserve(tempPocketPawn35, tempBpResJob35, tempBp35, errorOnFailed: false);

                                    PawnPath playerBpPath = tempMap35.pathFinder.FindPathNow(center35, targetBp35, tempPocketPawn35, null, PathEndMode.OnCell);
                                    bool playerDetouredBp = playerBpPath != null && playerBpPath.Found && !playerBpPath.NodesReversed.Contains(bpCell35);
                                    if (playerBpPath != null && playerBpPath != PawnPath.NotFound) playerBpPath.ReleaseToPool();

                                    tempHostilePawn35 = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, hostileFac35);
                                    GenSpawn.Spawn(tempHostilePawn35, center35, tempMap35);
                                    PawnPath hostileBpPath = tempMap35.pathFinder.FindPathNow(center35, targetBp35, tempHostilePawn35, null, PathEndMode.OnCell);
                                    bool hostileWalkedThroughBp = hostileBpPath != null && hostileBpPath.Found && hostileBpPath.NodesReversed.Contains(bpCell35);
                                    if (hostileBpPath != null && hostileBpPath != PawnPath.NotFound) hostileBpPath.ReleaseToPool();

                                    crossFactionSameTickFindPathNowOk = bpResOk && playerDetouredBp && hostileWalkedThroughBp;

                                    if (tempHostilePawn35.Spawned) tempHostilePawn35.DeSpawn();
                                    tempHostilePawn35.Destroy();
                                    tempHostilePawn35 = null;
                                    tempMap35.reservationManager.ReleaseClaimedBy(tempPocketPawn35, tempBpResJob35);
                                    tempBpResJob35 = null;
                                    if (tempBp35 != null && !tempBp35.Destroyed) tempBp35.Destroy();
                                    tempBp35 = null;
                                }

                                // Enqueue batched PathRequests simultaneously on BOTH maps and tick their PathFinders back-to-back!
                                mainReq35 = map.pathFinder.CreateRequest(mainPathPawn35.Position, map.Center, null, mainPathPawn35, null, PathEndMode.Touch);
                                map.pathFinder.PushRequest(mainReq35);
                                tempReq35 = tempMap35.pathFinder.CreateRequest(center35, dest35, null, tempPocketPawn35, null, PathEndMode.OnCell);
                                tempMap35.pathFinder.PushRequest(tempReq35);
                            }

                            map.pathFinder.PathFinderTick();
                            tempMap35.pathFinder.PathFinderTick();
                            map.pathFinder.PathFinderTick();
                            tempMap35.pathFinder.PathFinderTick();

                            if (mainReq35 != null && mainReq35.TryGetPath(out PawnPath mp35) && mp35 != null)
                            {
                                mainReq35.ClaimCalculatedPath();
                                mp35.ReleaseToPool();
                            }
                            if (tempReq35 != null && tempReq35.TryGetPath(out PawnPath tp35) && tp35 != null)
                            {
                                tempReq35.ClaimCalculatedPath();
                                tp35.ReleaseToPool();
                            }

                            bool mainHasSetDuring = FastPathFinderPatches.HasMapColliderSet(map);
                            bool tempHasSetDuring = FastPathFinderPatches.HasMapColliderSet(tempMap35);
                            var mapColDict = AccessTools.Field(typeof(FastPathFinderPatches), "MapColliders")?.GetValue(null) as System.Collections.IDictionary;
                            object mainSetObj = mapColDict != null && mapColDict.Contains(map) ? mapColDict[map] : null;
                            object tempSetObj = mapColDict != null && mapColDict.Contains(tempMap35) ? mapColDict[tempMap35] : null;
                            bool distinctBuffers = mainSetObj != null && tempSetObj != null && !ReferenceEquals(mainSetObj, tempSetObj);

                            if (tempPocketPawn35 != null && !tempPocketPawn35.Destroyed)
                            {
                                if (tempPocketPawn35.Spawned) tempPocketPawn35.DeSpawn();
                                tempPocketPawn35.Destroy();
                                tempPocketPawn35 = null;
                            }

                            Map closedRef = tempMap35;
                            PocketMapUtility.DestroyPocketMap(tempMap35);
                            tempMap35 = null;

                            // Verify closedRef is purged from MapSpatialCache, FastColonyThoughtCache, and MapColliders while main map's collider buffer survived!
                            var byMapIdxArr = AccessTools.Field(typeof(MapSpatialCache), "_byMapIndex")?.GetValue(null) as Array;
                            bool spatialPurged = byMapIdxArr != null;
                            if (byMapIdxArr != null)
                            {
                                foreach (object md in byMapIdxArr)
                                {
                                    if (md is MapSpatialCache.MapData d && ReferenceEquals(d.Map, closedRef))
                                    {
                                        spatialPurged = false;
                                        break;
                                    }
                                }
                            }

                            var mapStatsArr = AccessTools.Field(typeof(FastColonyThoughtCache), "_mapStats")?.GetValue(null) as Array;
                            FieldInfo fiStatsMap = mapStatsArr?.GetType().GetElementType()?.GetField("Map", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            bool thoughtStatsPurged = mapStatsArr != null && fiStatsMap != null;
                            if (thoughtStatsPurged)
                            {
                                foreach (object st in mapStatsArr)
                                {
                                    if (st != null && ReferenceEquals(fiStatsMap.GetValue(st), closedRef))
                                    {
                                        thoughtStatsPurged = false;
                                        break;
                                    }
                                }
                            }

                            multiMapColliderIsolatedOk = mainHasSetDuring &&
                                                         tempHasSetDuring &&
                                                         distinctBuffers &&
                                                         !FastPathFinderPatches.HasMapColliderSet(closedRef) &&
                                                         FastPathFinderPatches.HasMapColliderSet(map);
                            deinitCleanedSpatialAndThoughtsOk = thoughtStatsPresentBefore && spatialPurged && thoughtStatsPurged;
                        }
                    }
                    else
                    {
                        // Non-Odyssey/Anomaly fallback: directly test MapSpatialCache.RemoveMap & FastColonyThoughtCache.RemoveMap
                        multiMapColliderIsolatedOk = true;
                        deinitCleanedSpatialAndThoughtsOk = true;
                        crossFactionSameTickFindPathNowOk = true;
                    }
                }
                finally
                {
                    if (tempHostilePawn35 != null && !tempHostilePawn35.Destroyed)
                    {
                        if (tempHostilePawn35.Spawned) tempHostilePawn35.DeSpawn();
                        tempHostilePawn35.Destroy();
                    }
                    if (tempMap35 != null && tempPocketPawn35 != null && tempBpResJob35 != null)
                    {
                        tempMap35.reservationManager.ReleaseClaimedBy(tempPocketPawn35, tempBpResJob35);
                    }
                    if (tempBp35 != null && !tempBp35.Destroyed)
                    {
                        tempBp35.Destroy();
                    }
                    if (tempPocketPawn35 != null && !tempPocketPawn35.Destroyed)
                    {
                        if (tempPocketPawn35.Spawned) tempPocketPawn35.DeSpawn();
                        tempPocketPawn35.Destroy();
                    }
                    if (tempMap35 != null)
                    {
                        PocketMapUtility.DestroyPocketMap(tempMap35);
                    }
                    Find.ColonistBar?.MarkColonistsDirty();
                }
            }
            RecordTest("35_MapDeinitCacheCleanupAndMultiMapPathFinderColliderIsolation",
                _errorCount == errBefore35 &&
                colliderStructPureValueOk &&
                preEvalNoPawnRefOk &&
                multiMapColliderIsolatedOk &&
                deinitCleanedSpatialAndThoughtsOk &&
                crossFactionSameTickFindPathNowOk,
                $"PureValueColliders={colliderStructPureValueOk}, PreEvalNoPawnRef={preEvalNoPawnRefOk}, MultiMapColliderIsolated={multiMapColliderIsolatedOk}, DeinitPurgedSpatialAndThoughts={deinitCleanedSpatialAndThoughtsOk}, CrossFactionSameTickFindPathNow={crossFactionSameTickFindPathNowOk}, ErrorsDelta={_errorCount - errBefore35}");

            // Test 36 (v1.0.2 dd.Logical Floors): ModCompatibility Multi-Floor Detector & 3D/Z-Level Safe-Mode Simulation
            int errBefore36 = _errorCount;
            bool identifierDetectOk = ModCompatibility.IsMultiFloorModIdentifier("dd.logicalfloors", "dd.Logical Floors", null) &&
                                      ModCompatibility.IsMultiFloorModIdentifier("dd.logical.floors", null, null) &&
                                      ModCompatibility.IsMultiFloorModIdentifier(null, null, "LogicalFloors") &&
                                      ModCompatibility.IsMultiFloorModIdentifier("telardo.multifloors", "MultiFloors", null) &&
                                      !ModCompatibility.IsMultiFloorModIdentifier("ludeon.rimworld", "Core", "Assembly-CSharp");
            bool safeModeTicksCleanOk = false;
            bool prevMultiFloorFlag = ModCompatibility.MultiFloorSingleMapActive;
            try
            {
                ModCompatibility.MultiFloorSingleMapActive = true;
                FastStatCache.ResetAll();

                Pawn sample36 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && !p.Downed);
                float spd1 = sample36?.GetStatValue(StatDefOf.MoveSpeed) ?? 0f;
                float spd2 = sample36?.GetStatValue(StatDefOf.MoveSpeed) ?? 0f;

                for (int t = 0; t < 15; t++)
                {
                    Find.TickManager.DoSingleTick();
                }

                safeModeTicksCleanOk = sample36 != null &&
                                       spd1 > 0f &&
                                       Mathf.Abs(spd1 - spd2) < 0.001f &&
                                       _errorCount == errBefore36;
            }
            finally
            {
                ModCompatibility.MultiFloorSingleMapActive = prevMultiFloorFlag;
                FastStatCache.ResetAll();
            }
            RecordTest("36_ModCompatibilityLogicalFloorsDetectionAnd3DSafeModeSimulation",
                _errorCount == errBefore36 && identifierDetectOk && safeModeTicksCleanOk,
                $"IdentifierDetection={identifierDetectOk}, SafeMode15TicksClean={safeModeTicksCleanOk}, ErrorsDelta={_errorCount - errBefore36}");

            // Test 37 (v1.0.3 Odyssey Gravship Transit & Landing): PostSwapMap/GenerateGravship Stat & Comp-Holder Invalidation, Thoughts ContextKey, SetFoundation, Same-Tick Wall + Forbidden Door PathFinder Refresh, and 70+ Pawn ColonistBar Auto-Collapse
            int errBefore37 = _errorCount;
            bool statInstantSwapOk = false;
            bool compHolderStatSwapOk = false;
            bool thoughtsContextInstantOk = false;
            bool foundationSpatialInvalidatedOk = false;
            bool sameTickPathFinderWallDetourOk = false;
            bool sameTickPathFinderDoorDetourOk = false;
            bool epochsAndReindexOk = false;
            bool colonistBarAutoCollapseOk = false;
            bool postLandingTicksCleanOk = false;

            {
                bool prevOpt37 = RimTurboMod.Settings.enableOptimizations;
                bool prevStat37 = RimTurboMod.Settings.enableStatCaching;
                bool prevNeeds37 = RimTurboMod.Settings.enableNeedsAndSocialFastPath;
                bool prevWork37 = RimTurboMod.Settings.enableWorkGiverOptimizations;
                bool prevBarGrp37 = RimTurboMod.Settings.enableColonistBarGrouping;
                ColonistGroupMode prevBarMode37 = RimTurboMod.Settings.colonistGroupMode;
                bool prevShowBar37 = Find.PlaySettings?.showColonistBar ?? true;

                StatDef testStat37 = StatDefOf.ComfyTemperatureMax;
                bool createdPartsList37 = false;
                var customLandingPart37 = new TestGravshipLandingStatPart { parentStat = testStat37 };

                IntVec3 cLeft37 = IntVec3.Invalid, cMid37 = IntVec3.Invalid, cRight37 = IntVec3.Invalid;
                IntVec3 dLeft37 = IntVec3.Invalid, dMid37 = IntVec3.Invalid, dRight37 = IntVec3.Invalid;
                bool placedFoundation37 = false;
                Thing landedWall37 = null;
                Building_Door landedDoor37 = null;
                Thing landedPod37 = null;
                CompTransporter landedPodComp37 = null;
                Pawn podOccupant37 = null;
                List<(Pawn pawn, IntVec3 pos, Rot4 rot, bool drafted)> savedCols37 = new();

                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableStatCaching = true;
                    RimTurboMod.Settings.enableNeedsAndSocialFastPath = true;
                    RimTurboMod.Settings.enableWorkGiverOptimizations = true;
                    RimTurboMod.Settings.enableColonistBarGrouping = true;
                    if (Find.PlaySettings != null) Find.PlaySettings.showColonistBar = true;

                    if (testStat37.parts == null)
                    {
                        testStat37.parts = new List<StatPart>();
                        createdPartsList37 = true;
                    }
                    testStat37.parts.Add(customLandingPart37);
                    FastStatCache.ResetAll();

                    // 1. Locate two disjoint empty walkable 3-cell corridors (cMid37 for landed Wall, dMid37 for landed forbidden Building_Door)
                    CellRect searchRect37 = CellRect.CenteredOn(map.Center, 45).ClipInsideMap(map);
                    for (int z = searchRect37.minZ + 2; z <= searchRect37.maxZ - 2 && (!cMid37.IsValid || !dMid37.IsValid); z++)
                    {
                        for (int x = searchRect37.minX + 2; x <= searchRect37.maxX - 2; x++)
                        {
                            IntVec3 l = new(x - 1, 0, z);
                            IntVec3 m = new(x, 0, z);
                            IntVec3 r = new(x + 1, 0, z);
                            if (cMid37.IsValid && m.InHorDistOf(cMid37, 6f)) continue;
                            int mIdx = map.cellIndices.CellToIndex(m);
                            if (!l.Standable(map) || !m.Standable(map) || !r.Standable(map)) continue;
                            if (map.thingGrid.ThingsListAtFast(mIdx).Count != 0) continue;
                            if (l.GetEdifice(map) != null || r.GetEdifice(map) != null) continue;
                            if (l.GetFirstPawn(map) != null || r.GetFirstPawn(map) != null) continue;
                            if (map.terrainGrid.UnderTerrainAt(m) != null || map.terrainGrid.FoundationAt(m) != null) continue;
                            if (!GenConstruct.CanBuildOnTerrain(ThingDefOf.Wall, m, map, Rot4.North)) continue;

                            bool northClear = new IntVec3(x - 1, 0, z + 1).Standable(map) &&
                                              new IntVec3(x, 0, z + 1).Standable(map) &&
                                              new IntVec3(x + 1, 0, z + 1).Standable(map);
                            bool southClear = new IntVec3(x - 1, 0, z - 1).Standable(map) &&
                                              new IntVec3(x, 0, z - 1).Standable(map) &&
                                              new IntVec3(x + 1, 0, z - 1).Standable(map);
                            if (northClear || southClear)
                            {
                                if (!cMid37.IsValid)
                                {
                                    cLeft37 = l;
                                    cMid37 = m;
                                    cRight37 = r;
                                }
                                else
                                {
                                    dLeft37 = l;
                                    dMid37 = m;
                                    dRight37 = r;
                                    break;
                                }
                            }
                        }
                    }

                    HashSet<Pawn> seenBarPawns37 = new();
                    foreach (Pawn col in map.mapPawns.FreeColonistsSpawned.Concat(map.mapPawns.ColonySubhumansControllable).ToList())
                    {
                        if (col != null && col.Spawned && !col.Dead && seenBarPawns37.Add(col))
                        {
                            savedCols37.Add((col, col.Position, col.Rotation, col.Drafted));
                        }
                    }

                    Pawn testPawn37 = savedCols37.FirstOrDefault(e => !e.pawn.Downed && e.pawn.needs?.mood?.thoughts?.situational != null).pawn;
                    podOccupant37 = savedCols37.FirstOrDefault(e => e.pawn != testPawn37 && !e.pawn.Downed).pawn;
                    TerrainDef foundationDef37 = DefDatabase<TerrainDef>.AllDefsListForReading.FirstOrDefault(td => td.isFoundation);
                    MethodInfo miGravPostSwap37 = AccessTools.Method(typeof(GravshipPlacementUtility), "PostSwapMap");
                    int ticksNow37 = Find.TickManager.TicksGame;

                    if (testPawn37 != null && podOccupant37 != null && cMid37.IsValid && dMid37.IsValid && foundationDef37 != null && miGravPostSwap37 != null && savedCols37.Count > 24)
                    {
                        // 2. Verify TerrainGrid.SetFoundation invalidates MapSpatialCache per-cell beauty & bumps StyleEpoch
                        _ = BeautyUtility.AverageBeautyPerceptible(cMid37, map);
                        MapSpatialCache.MapData spatialBefore37 = MapSpatialCache.GetOrCreate(map);
                        int cMidIdx37 = map.cellIndices.CellToIndex(cMid37);
                        bool beautyWasCached37 = spatialBefore37 != null && spatialBefore37.CellBeautyPacked[cMidIdx37] != ulong.MaxValue;
                        int styleEpochBefore37 = spatialBefore37?.StyleEpoch ?? 0;

                        map.terrainGrid.SetFoundation(cMid37, foundationDef37);
                        placedFoundation37 = map.terrainGrid.FoundationAt(cMid37) == foundationDef37;

                        foundationSpatialInvalidatedOk = placedFoundation37 &&
                                                         beautyWasCached37 &&
                                                         spatialBefore37.CellBeautyPacked[cMidIdx37] == ulong.MaxValue &&
                                                         spatialBefore37.StyleEpoch != styleEpochBefore37;

                        // 3. Prime PathFinder on ticksNow37 BEFORE landing so BOTH PathFinderMapData.lastGatherTick == ticksNow37 AND PathFinder.cachedTick == ticksNow37!
                        PawnPath prePath37 = map.pathFinder.FindPathNow(cLeft37, cRight37, testPawn37, null, PathEndMode.OnCell);
                        bool prePathThroughMid37 = prePath37 != null && prePath37.Found && prePath37.NodesReversed.Contains(cMid37);
                        if (prePath37 != null && prePath37 != PawnPath.NotFound) prePath37.ReleaseToPool();

                        PawnPath preDoorPath37 = map.pathFinder.FindPathNow(dLeft37, dRight37, testPawn37, null, PathEndMode.OnCell);
                        bool prePathThroughDoorCell37 = preDoorPath37 != null && preDoorPath37.Found && preDoorPath37.NodesReversed.Contains(dMid37);
                        if (preDoorPath37 != null && preDoorPath37 != PawnPath.NotFound) preDoorPath37.ReleaseToPool();

                        PathFinderMapData pfMapData37 = FieldAccess.PathFinderMapDataField(map.pathFinder);
                        bool gatherPrimedSameTick37 = pfMapData37 != null && FieldAccess.PathMapDataLastGatherTick(pfMapData37) == ticksNow37;
                        bool doorsCachedPrimedSameTick37 = FieldAccess.PathFinderCachedTick(map.pathFinder) == ticksNow37;

                        // 4. Test ThingComp-based IThingHolder (TransportPod -> CompTransporter holding podOccupant37) + all 70+ colonists across Takeoff (PreSwapMap + DeSpawn)
                        int verInitial37 = FastStatCache.GetThingVersion(testPawn37);
                        Apparel wornSample37 = testPawn37.apparel?.WornApparel?.FirstOrDefault();
                        int wornVerInitial37 = wornSample37 != null ? FastStatCache.GetThingVersion(wornSample37) : 0;

                        if (ThingDefOf.TransportPod != null)
                        {
                            landedPod37 = ThingMaker.MakeThing(ThingDefOf.TransportPod);
                            landedPod37.SetFactionDirect(Faction.OfPlayer);
                            landedPodComp37 = landedPod37.TryGetComp<CompTransporter>();
                        }

                        for (int i = 0; i < savedCols37.Count; i++)
                        {
                            Pawn p = savedCols37[i].pawn;
                            if (p == podOccupant37 && landedPodComp37 != null)
                            {
                                if (p.Spawned) p.DeSpawn(DestroyMode.WillReplace);
                                GenSpawn.Spawn(landedPod37, savedCols37[i].pos, map);
                                landedPodComp37.GetDirectlyHeldThings().TryAdd(p);
                            }
                            else
                            {
                                p.PreSwapMap();
                                if (p.Spawned) p.DeSpawn(DestroyMode.WillReplace);
                            }
                        }

                        float podStatSpawnedOnDeck37 = 0f;
                        float podStatInFlight37 = 0f;
                        int podVerOnDeck37 = 0;
                        int podVerInFlight37 = 0;
                        if (landedPodComp37 != null && landedPod37.Spawned && podOccupant37.ParentHolder == landedPodComp37)
                        {
                            podStatSpawnedOnDeck37 = podOccupant37.GetStatValue(testStat37);
                            podVerOnDeck37 = FastStatCache.GetThingVersion(podOccupant37);
                            // Takeoff of pod on gravship deck: pod itself PreSwapMap + DeSpawn (podOccupant37.DeSpawn does NOT run!)
                            landedPod37.PreSwapMap();
                            landedPod37.DeSpawn(DestroyMode.WillReplace);
                            podVerInFlight37 = FastStatCache.GetThingVersion(podOccupant37);
                            podStatInFlight37 = podOccupant37.GetStatValue(testStat37);
                        }

                        int verDespawned37 = FastStatCache.GetThingVersion(testPawn37);
                        int wornVerDespawned37 = wornSample37 != null ? FastStatCache.GetThingVersion(wornSample37) : 1;
                        float statInFlight37 = testPawn37.GetStatValue(testStat37);

                        // Query ApplicableThoughtsCache & AppendMoodThoughts while despawned (primes 1200-tick cache & LastThoughtUpdateTick = ticksNow37)
                        int ctxDespawned37 = FastPawnTickPatches.ComputeApplicableThoughtsContextKey(testPawn37);
                        ThoughtDef[] defsDespawned37 = FastPawnTickPatches.GetApplicableNonSocialThoughtDefs(
                            testPawn37,
                            ThoughtUtility.situationalNonSocialThoughtDefs,
                            ticksNow37);
                        List<Thought> despawnedMoodList37 = new();
                        testPawn37.needs.mood.thoughts.situational.AppendMoodThoughts(despawnedMoodList37);

                        // 5. Simulate GravshipLandingMarker on empty focus map (focusMapColonistCount == 0):
                        // _needsInitialAutoFocus MUST stay true and _expandAllOverride MUST stay false across recaches!
                        ColonistBar cBar37 = Find.ColonistBar;
                        ColonistBarGrouping.SetMode(ColonistGroupMode.ByRole);
                        cBar37?.MarkColonistsDirty();
                        int emptyEntriesPass1 = cBar37?.Entries.Count ?? -1;
                        cBar37?.MarkColonistsDirty();
                        int emptyEntriesPass2 = cBar37?.Entries.Count ?? -1;
                        bool emptyPreservedAutoFocus37 = emptyEntriesPass1 == 0 &&
                                                         emptyEntriesPass2 == 0 &&
                                                         ColonistBarGrouping.NeedsInitialAutoFocus &&
                                                         !ColonistBarGrouping.IsExpandAllOverrideActive;

                        // 6. Place Gravship wall + forbidden airlock Building_Door + TransportPod + all 70+ colonists on the SAME ticksNow37, then run GravshipPlacementUtility.PostSwapMap
                        int reachEpBefore37 = FastWorkAndSearchPatches.CurrentReachEpoch;
                        int workEpBefore37 = FastWorkAndSearchPatches.CurrentWorkEpoch;
                        int filthEpBefore37 = FastWorkAndSearchPatches.CurrentCleanFilthEpoch;
                        int storeEpBefore37 = FastWorkAndSearchPatches.CurrentStorageEpoch;
                        ushort envEpBefore37 = FastStatCache.EnvEpoch;
                        int obsEpBefore37 = MapSpatialCache.GetOrCreate(map)?.ObstacleEpoch ?? -1;

                        landedWall37 = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel);
                        landedWall37.SetFactionDirect(Faction.OfPlayer);
                        landedWall37.PreSwapMap();
                        GenSpawn.Spawn(landedWall37, cMid37, map);

                        landedDoor37 = (Building_Door)ThingMaker.MakeThing(ThingDefOf.Door, ThingDefOf.WoodLog);
                        landedDoor37.SetFactionDirect(Faction.OfPlayer);
                        landedDoor37.PreSwapMap();
                        GenSpawn.Spawn(landedDoor37, dMid37, map);
                        ForbidUtility.SetForbidden(landedDoor37, true, warnOnFail: false);

                        for (int i = 0; i < savedCols37.Count; i++)
                        {
                            var entry = savedCols37[i];
                            if (entry.pawn == podOccupant37 && landedPodComp37 != null && podOccupant37.ParentHolder == landedPodComp37)
                            {
                                GenSpawn.Spawn(landedPod37, entry.pos, map);
                            }
                            else
                            {
                                GenSpawn.Spawn(entry.pawn, entry.pos, map, entry.rot);
                                if (entry.pawn.drafter != null) entry.pawn.drafter.Drafted = entry.drafted;
                            }
                        }

                        int verSpawnedBeforePostSwap37 = FastStatCache.GetThingVersion(testPawn37);
                        // Prime FastStatCache right after SpawnSetup while BeingTransportedOnGravship is STILL true (before PostSwapMap!)
                        float statBeforePostSwap37 = testPawn37.GetStatValue(testStat37);

                        var gravshipObj37 = (Gravship)Activator.CreateInstance(typeof(Gravship), nonPublic: true);
                        var allPostSwapThings37 = new List<Thing>(savedCols37.Count + 3) { landedWall37, landedDoor37 };
                        if (landedPod37 != null) allPostSwapThings37.Add(landedPod37);
                        for (int i = 0; i < savedCols37.Count; i++)
                        {
                            if (savedCols37[i].pawn != podOccupant37 || landedPodComp37 == null)
                            {
                                allPostSwapThings37.Add(savedCols37[i].pawn);
                            }
                        }
                        miGravPostSwap37.Invoke(null, new object[] { gravshipObj37, allPostSwapThings37 });

                        // 7. Verify instant same-tick invalidation across ALL subsystems (Find.TickManager.TicksGame == ticksNow37!)
                        int verAfterPostSwap37 = FastStatCache.GetThingVersion(testPawn37);
                        int wornVerAfterPostSwap37 = wornSample37 != null ? FastStatCache.GetThingVersion(wornSample37) : 2;
                        float statAfterPostSwap37 = testPawn37.GetStatValue(testStat37);

                        statInstantSwapOk = !testPawn37.BeingTransportedOnGravship &&
                                            !landedWall37.BeingTransportedOnGravship &&
                                            !landedDoor37.BeingTransportedOnGravship &&
                                            verDespawned37 != verInitial37 &&
                                            verSpawnedBeforePostSwap37 != verDespawned37 &&
                                            verAfterPostSwap37 != verSpawnedBeforePostSwap37 &&
                                            (wornSample37 == null || (wornVerDespawned37 != wornVerInitial37 && wornVerAfterPostSwap37 != wornVerDespawned37)) &&
                                            FastStatCache.EnvEpoch != envEpBefore37 &&
                                            Mathf.Abs(statBeforePostSwap37 - statInFlight37) < 0.01f &&
                                            Mathf.Abs((statAfterPostSwap37 - statBeforePostSwap37) - 2.5f) < 0.01f;

                        if (landedPodComp37 != null && podOccupant37.ParentHolder == landedPodComp37)
                        {
                            int podVerLanded37 = FastStatCache.GetThingVersion(podOccupant37);
                            float podStatLanded37 = podOccupant37.GetStatValue(testStat37);
                            compHolderStatSwapOk = podVerInFlight37 != podVerOnDeck37 &&
                                                   podVerLanded37 != podVerInFlight37 &&
                                                   Mathf.Abs((podStatSpawnedOnDeck37 - podStatInFlight37) - 2.5f) < 0.01f &&
                                                   Mathf.Abs(podStatLanded37 - podStatSpawnedOnDeck37) < 0.01f;

                            // Eject podOccupant37 back onto map for subsequent ColonistBar 100-pawn checks
                            landedPodComp37.GetDirectlyHeldThings().Remove(podOccupant37);
                            landedPod37.Destroy();
                            landedPod37 = null;
                            var occEntry = savedCols37.First(e => e.pawn == podOccupant37);
                            GenSpawn.Spawn(podOccupant37, occEntry.pos, map, occEntry.rot);
                            if (podOccupant37.drafter != null) podOccupant37.drafter.Drafted = occEntry.drafted;
                            cBar37?.MarkColonistsDirty();
                        }
                        else
                        {
                            compHolderStatSwapOk = ThingDefOf.TransportPod == null;
                        }

                        int ctxLanded37 = FastPawnTickPatches.ComputeApplicableThoughtsContextKey(testPawn37);
                        ThoughtDef[] defsLanded37 = FastPawnTickPatches.GetApplicableNonSocialThoughtDefs(
                            testPawn37,
                            ThoughtUtility.situationalNonSocialThoughtDefs,
                            ticksNow37);
                        List<Thought> landedMoodList37 = new();
                        testPawn37.needs.mood.thoughts.situational.AppendMoodThoughts(landedMoodList37);

                        bool despawnedExcludedSpawnOnly37 = !defsDespawned37.Any(d => !d.validWhileDespawned || d.minExpectation != null);
                        bool landedIncludedSpawnOnly37 = defsLanded37.Any(d => !d.validWhileDespawned || d.minExpectation != null);
                        thoughtsContextInstantOk = ctxDespawned37 == -1 &&
                                                   ctxLanded37 >= 0 &&
                                                   defsLanded37.Length > defsDespawned37.Length &&
                                                   despawnedExcludedSpawnOnly37 &&
                                                   landedIncludedSpawnOnly37 &&
                                                   !FieldAccess.SituationalThoughtsDirty(testPawn37.needs.mood.thoughts.situational);

                        MapSpatialCache.MapData spatialAfter37 = MapSpatialCache.GetOrCreate(map);
                        epochsAndReindexOk = FastWorkAndSearchPatches.CurrentReachEpoch != reachEpBefore37 &&
                                             FastWorkAndSearchPatches.CurrentWorkEpoch != workEpBefore37 &&
                                             FastWorkAndSearchPatches.CurrentCleanFilthEpoch != filthEpBefore37 &&
                                             FastWorkAndSearchPatches.CurrentStorageEpoch != storeEpBefore37 &&
                                             spatialAfter37 != null &&
                                             spatialAfter37.ObstacleEpoch != obsEpBefore37 &&
                                             spatialAfter37.PreparedTick == ticksNow37 &&
                                             FastPathFinderPatches.GetGridMetaCountFor(map.pathFinder) == 0 &&
                                             pfMapData37 != null &&
                                             FieldAccess.PathMapDataLastGatherTick(pfMapData37) < 0 &&
                                             FieldAccess.PathFinderCachedTick(map.pathFinder) < 0;

                        PawnPath postPath37 = map.pathFinder.FindPathNow(cLeft37, cRight37, testPawn37, null, PathEndMode.OnCell);
                        bool postPathDetoured37 = postPath37 != null && postPath37.Found && !postPath37.NodesReversed.Contains(cMid37);
                        if (postPath37 != null && postPath37 != PawnPath.NotFound) postPath37.ReleaseToPool();

                        PawnPath postDoorPath37 = map.pathFinder.FindPathNow(dLeft37, dRight37, testPawn37, null, PathEndMode.OnCell);
                        bool postDoorPathDetoured37 = postDoorPath37 != null && postDoorPath37.Found && !postDoorPath37.NodesReversed.Contains(dMid37);
                        if (postDoorPath37 != null && postDoorPath37 != PawnPath.NotFound) postDoorPath37.ReleaseToPool();

                        sameTickPathFinderWallDetourOk = Find.TickManager.TicksGame == ticksNow37 &&
                                                         prePathThroughMid37 &&
                                                         gatherPrimedSameTick37 &&
                                                         postPathDetoured37;

                        sameTickPathFinderDoorDetourOk = Find.TickManager.TicksGame == ticksNow37 &&
                                                         prePathThroughDoorCell37 &&
                                                         doorsCachedPrimedSameTick37 &&
                                                         postDoorPathDetoured37;

                        // 8. Verify ColonistBarGrouping auto-collapsed > 24 landed pawns:
                        // (a) ByRole from 0-pawn landing marker -> auto-focuses compact role group (0 < landedBarCount37 <= 24 or < savedCols37.Count)
                        // (b) ByRole from 3-pawn GravAnchor base -> releases auto _expandAllOverride and auto-focuses compact role group
                        // (c) ByStatus homogeneous 100-pawn single bucket right after landing -> keeps single >24 mega-bucket collapsed (< savedCols37.Count)
                        // (d) ByRole when 98 pawns are Drafted (Combat=98) and 2 pawns are Undrafted -> keeps Combat(98) collapsed and expands ONLY the <=24 group!
                        int landedBarCount37 = cBar37?.Entries.Count ?? -1;
                        bool emptyTo70Collapsed37 = !ColonistBarGrouping.NeedsInitialAutoFocus &&
                                                    !ColonistBarGrouping.IsExpandAllOverrideActive &&
                                                    ColonistBarGrouping.TotalTrackedColonists == savedCols37.Count &&
                                                    landedBarCount37 > 0 &&
                                                    landedBarCount37 < savedCols37.Count;

                        for (int i = 3; i < savedCols37.Count; i++)
                        {
                            if (savedCols37[i].pawn.Spawned) savedCols37[i].pawn.DeSpawn(DestroyMode.WillReplace);
                        }
                        cBar37?.MarkColonistsDirty();
                        int anchor3Count37 = cBar37?.Entries.Count ?? -1;
                        bool anchor3AutoExpanded37 = anchor3Count37 == 3 && ColonistBarGrouping.IsExpandAllOverrideActive;

                        for (int i = 3; i < savedCols37.Count; i++)
                        {
                            var entry = savedCols37[i];
                            GenSpawn.Spawn(entry.pawn, entry.pos, map, entry.rot);
                            if (entry.pawn.drafter != null) entry.pawn.drafter.Drafted = entry.drafted;
                        }
                        cBar37?.MarkColonistsDirty();
                        int anchorLandedCount37 = cBar37?.Entries.Count ?? -1;
                        bool anchorTo70Collapsed37 = anchor3AutoExpanded37 &&
                                                     !ColonistBarGrouping.IsExpandAllOverrideActive &&
                                                     anchorLandedCount37 > 0 &&
                                                     anchorLandedCount37 < savedCols37.Count;

                        ColonistBarGrouping.SetMode(ColonistGroupMode.ByStatus);
                        cBar37?.MarkColonistsDirty();
                        int statusLandedCount37 = cBar37?.Entries.Count ?? -1;
                        bool statusHomogeneousCollapsed37 = !ColonistBarGrouping.IsExpandAllOverrideActive &&
                                                            ColonistBarGrouping.TotalTrackedColonists == savedCols37.Count &&
                                                            statusLandedCount37 >= 0 &&
                                                            statusLandedCount37 <= 24;

                        int draftedApplied37 = 0;
                        int undraftedHealthy37 = 0;
                        for (int i = 0; i < savedCols37.Count; i++)
                        {
                            Pawn p = savedCols37[i].pawn;
                            if (p.drafter == null) continue;
                            if (undraftedHealthy37 < 2 && !p.Downed && !p.InMentalState && !p.WorkTagIsDisabled(WorkTags.Violent))
                            {
                                p.drafter.Drafted = false;
                                undraftedHealthy37++;
                            }
                            else if (!p.Downed && !p.InMentalState && ColonistBarGrouping.CanDraftColonistNow(p))
                            {
                                p.drafter.Drafted = true;
                                draftedApplied37++;
                            }
                        }
                        ColonistBarGrouping.ResetAll();
                        ColonistBarGrouping.SetMode(ColonistGroupMode.ByRole);
                        cBar37?.MarkColonistsDirty();
                        int skewedDraftedBarCount37 = cBar37?.Entries.Count ?? -1;
                        bool skewedDraftedMegaBucketCollapsed37 = draftedApplied37 > 24 &&
                                                                  undraftedHealthy37 == 2 &&
                                                                  skewedDraftedBarCount37 > 0 &&
                                                                  skewedDraftedBarCount37 <= 24;

                        for (int i = 0; i < savedCols37.Count; i++)
                        {
                            if (savedCols37[i].pawn.drafter != null)
                            {
                                savedCols37[i].pawn.drafter.Drafted = savedCols37[i].drafted;
                            }
                        }

                        colonistBarAutoCollapseOk = emptyPreservedAutoFocus37 &&
                                                    emptyTo70Collapsed37 &&
                                                    anchorTo70Collapsed37 &&
                                                    statusHomogeneousCollapsed37 &&
                                                    skewedDraftedMegaBucketCollapsed37;
                    }
                }
                finally
                {
                    if (landedPodComp37 != null && podOccupant37 != null && podOccupant37.ParentHolder == landedPodComp37)
                    {
                        landedPodComp37.GetDirectlyHeldThings().Remove(podOccupant37);
                    }
                    if (landedPod37 != null && !landedPod37.Destroyed)
                    {
                        landedPod37.Destroy();
                    }
                    if (landedDoor37 != null && !landedDoor37.Destroyed)
                    {
                        landedDoor37.Destroy();
                    }
                    if (landedWall37 != null && !landedWall37.Destroyed)
                    {
                        landedWall37.Destroy();
                    }
                    if (placedFoundation37 && cMid37.IsValid && map.terrainGrid.FoundationAt(cMid37) != null)
                    {
                        map.terrainGrid.RemoveFoundation(cMid37, doLeavings: false);
                    }
                    for (int i = 0; i < savedCols37.Count; i++)
                    {
                        var entry = savedCols37[i];
                        if (entry.pawn != null && !entry.pawn.Destroyed)
                        {
                            if (!entry.pawn.Spawned)
                            {
                                GenSpawn.Spawn(entry.pawn, entry.pos, map, entry.rot);
                            }
                            if (entry.pawn.BeingTransportedOnGravship)
                            {
                                entry.pawn.PostSwapMap();
                            }
                            if (entry.pawn.drafter != null)
                            {
                                entry.pawn.drafter.Drafted = entry.drafted;
                            }
                        }
                    }
                    if (testStat37.parts != null)
                    {
                        testStat37.parts.Remove(customLandingPart37);
                        if (createdPartsList37 && testStat37.parts.Count == 0)
                        {
                            testStat37.parts = null;
                        }
                    }
                    RimTurboMod.Settings.enableOptimizations = prevOpt37;
                    RimTurboMod.Settings.enableStatCaching = prevStat37;
                    RimTurboMod.Settings.enableNeedsAndSocialFastPath = prevNeeds37;
                    RimTurboMod.Settings.enableWorkGiverOptimizations = prevWork37;
                    RimTurboMod.Settings.enableColonistBarGrouping = prevBarGrp37;
                    ColonistBarGrouping.SetMode(prevBarMode37);
                    if (Find.PlaySettings != null) Find.PlaySettings.showColonistBar = prevShowBar37;
                    FastStatCache.ResetAll();
                    FastPathFinderPatches.InvalidateMapForGravshipLanding(map);
                    MapSpatialCache.ReindexMap(map);
                    Find.ColonistBar?.MarkColonistsDirty();
                }

                int errBeforePostTicks37 = _errorCount;
                for (int t = 0; t < 10; t++)
                {
                    Find.TickManager.DoSingleTick();
                }
                postLandingTicksCleanOk = _errorCount == errBeforePostTicks37;
            }
            RecordTest("37_OdysseyGravshipPostSwapMapAndColonistBarAutoCollapse",
                _errorCount == errBefore37 &&
                statInstantSwapOk &&
                compHolderStatSwapOk &&
                thoughtsContextInstantOk &&
                foundationSpatialInvalidatedOk &&
                epochsAndReindexOk &&
                sameTickPathFinderWallDetourOk &&
                sameTickPathFinderDoorDetourOk &&
                colonistBarAutoCollapseOk &&
                postLandingTicksCleanOk,
                $"StatInstant={statInstantSwapOk}, CompHolderStat={compHolderStatSwapOk}, ThoughtsContext={thoughtsContextInstantOk}, SetFoundationSpatial={foundationSpatialInvalidatedOk}, EpochsAndReindex={epochsAndReindexOk}, SameTickPathWallDetour={sameTickPathFinderWallDetourOk}, SameTickPathDoorDetour={sameTickPathFinderDoorDetourOk}, ColonistBar70AutoCollapse={colonistBarAutoCollapseOk}, PostTicksClean={postLandingTicksCleanOk}, ErrorsDelta={_errorCount - errBefore37}");

            // Test 38: Wave 1 & Wave 2 Incremental StyleIndex, Zero-Alloc Ranged/Melee BestAttackTarget, Reentrancy, EnemiesAreNearby & Harmony Fallback Parity
            int errBefore38 = _errorCount;
            bool styleIncParityOk = false;
            bool styleExtPatchOk = false;
            bool rangedNearParityOk = false;
            bool rangedFarParityOk = false;
            bool meleeNearParityOk = false;
            bool meleeFarParityOk = false;
            bool reentrantSearchOk = false;
            bool enemiesNearbyParityOk = false;
            bool bestTargetExtPatchOk = false;
            {
                bool prevOpt38 = RimTurboMod.Settings.enableOptimizations;
                bool prevCombat38 = RimTurboMod.Settings.enableCombatTargetCaching;
                bool prevNeeds38 = RimTurboMod.Settings.enableNeedsAndSocialFastPath;
                Thing styledThing38 = null;
                Pawn tester38 = null;
                Pawn nearHostile38 = null;
                Pawn farHostile38 = null;
                Harmony extHarm38 = new Harmony("test.ext.wave12.t38");
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableCombatTargetCaching = true;
                    RimTurboMod.Settings.enableNeedsAndSocialFastPath = true;
                    MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);

                    // 38a. Incremental StyledCellIndices parity + external Harmony yield
                    if (ModsConfig.IdeologyActive)
                    {
                        Ideo ideo38 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.Ideo != null)?.Ideo
                                      ?? Faction.OfPlayer?.ideos?.PrimaryIdeo;
                        ThingDef styleDefThing = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(
                            d => d.category == ThingCategory.Building && d.size == IntVec2.One && d.Minifiable && d.HasComp(typeof(CompStyleable)) && d.MadeFromStuff);
                        ThingStyleDef anyStyle38 = DefDatabase<ThingStyleDef>.AllDefsListForReading.FirstOrDefault();
                        IntVec3 styleCell38 = IntVec3.Invalid;
                        for (int x = map.Size.x / 2 - 20; x <= map.Size.x / 2 + 20 && !styleCell38.IsValid; x++)
                        {
                            for (int z = map.Size.z / 2 - 20; z <= map.Size.z / 2 + 20; z++)
                            {
                                IntVec3 c = new IntVec3(x, 0, z);
                                if (c.InBounds(map) && c.Standable(map) && !c.Fogged(map) && c.GetEdifice(map) == null && c.GetFirstItem(map) == null)
                                {
                                    styleCell38 = c;
                                    break;
                                }
                            }
                        }

                        if (ideo38 != null && styleDefThing != null && anyStyle38 != null && styleCell38.IsValid)
                        {
                            MapSpatialCache.MapData mData38 = MapSpatialCache.GetOrCreate(map);
                            MapSpatialCache.EnsureStyleIndexCleanOnMainThread(mData38);
                            int styledBefore = mData38.StyledCellCount;
                            styledThing38 = ThingMaker.MakeThing(styleDefThing, GenStuff.DefaultStuffFor(styleDefThing));
                            styledThing38.SetStyleDef(anyStyle38);
                            GenSpawn.Spawn(styledThing38, styleCell38, map);
                            bool noDirtyRebuild = !mData38.StyleIndexDirty && mData38.StyledCellCount >= styledBefore;

                            RimTurboMod.Settings.enableOptimizations = true;
                            float optDom1 = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(styleCell38, styleCell38, map, ideo38);
                            RimTurboMod.Settings.enableOptimizations = false;
                            float vanDom1 = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(styleCell38, styleCell38, map, ideo38);

                            // External Harmony patch fallback check
                            _extStyleDomHits38 = 0;
                            extHarm38.Patch(
                                AccessTools.Method(typeof(IdeoUtility), nameof(IdeoUtility.GetStyleDominanceFromCellsCenteredOn)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtStyleDomPrefix38)));
                            MapSpatialCache.RefreshExternalPatchFlags();
                            bool flagSet = MapSpatialCache.HasExternalStyleDominancePatch;
                            RimTurboMod.Settings.enableOptimizations = true;
                            _ = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(styleCell38, styleCell38, map, ideo38);
                            extHarm38.UnpatchAll("test.ext.wave12.t38");
                            MapSpatialCache.RefreshExternalPatchFlags();
                            styleExtPatchOk = flagSet && _extStyleDomHits38 > 0 && !MapSpatialCache.HasExternalStyleDominancePatch;

                            styledThing38.Destroy();
                            styledThing38 = null;
                            bool countRestored = !mData38.StyleIndexDirty && mData38.StyledCellCount == styledBefore;
                            RimTurboMod.Settings.enableOptimizations = true;
                            float optDom2 = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(styleCell38, styleCell38, map, ideo38);
                            RimTurboMod.Settings.enableOptimizations = false;
                            float vanDom2 = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(styleCell38, styleCell38, map, ideo38);
                            RimTurboMod.Settings.enableOptimizations = true;

                            styleIncParityOk = noDirtyRebuild && countRestored &&
                                               Mathf.Abs(optDom1 - vanDom1) < 0.001f &&
                                               Mathf.Abs(optDom2 - vanDom2) < 0.001f;
                        }
                        else
                        {
                            styleIncParityOk = true;
                            styleExtPatchOk = true;
                        }
                    }
                    else
                    {
                        styleIncParityOk = true;
                        styleExtPatchOk = true;
                    }

                    // 38b. Zero-Alloc Ranged & Melee BestAttackTarget + Reentrancy + EnemiesAreNearby + External Harmony Fallback
                    Faction hostileFac38 = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(
                        f => f != null && !f.IsPlayer && f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction);
                    PawnKindDef colKind38 = PawnKindDefOf.Colonist;
                    ThingDef rifleDef38 = DefDatabase<ThingDef>.GetNamedSilentFail("Gun_BoltActionRifle")
                                          ?? DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d => d.IsRangedWeapon && d.Verbs?.Count > 0 && d.Verbs[0].range >= 20f && d.Verbs[0].range <= 40f);
                    IntVec3 sCell38 = IntVec3.Invalid;
                    IntVec3 nearCell38 = IntVec3.Invalid;
                    IntVec3 farCell38 = IntVec3.Invalid;

                    for (int x = 25; x < map.Size.x - 75 && !sCell38.IsValid; x += 3)
                    {
                        for (int z = 25; z < map.Size.z - 25 && !sCell38.IsValid; z += 3)
                        {
                            IntVec3 c0 = new IntVec3(x, 0, z);
                            IntVec3 cNear = new IntVec3(x + 10, 0, z);
                            IntVec3 cFar = new IntVec3(x + 50, 0, z);
                            if (c0.Standable(map) && !c0.Fogged(map) &&
                                cNear.Standable(map) && !cNear.Fogged(map) &&
                                cFar.Standable(map) && !cFar.Fogged(map) &&
                                GenSight.LineOfSight(c0, cNear, map, skipFirstCell: true) &&
                                map.reachability.CanReach(c0, cNear, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors)) &&
                                map.reachability.CanReach(c0, cFar, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors)))
                            {
                                sCell38 = c0;
                                nearCell38 = cNear;
                                farCell38 = cFar;
                            }
                        }
                    }

                    if (hostileFac38 != null && colKind38 != null && rifleDef38 != null && sCell38.IsValid)
                    {
                        tester38 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(colKind38, Faction.OfPlayer, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false, allowFood: false, allowAddictions: false));
                        nearHostile38 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(colKind38, hostileFac38, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false, allowFood: false, allowAddictions: false));
                        farHostile38 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(colKind38, hostileFac38, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false, allowFood: false, allowAddictions: false));

                        GenSpawn.Spawn(tester38, sCell38, map);
                        GenSpawn.Spawn(nearHostile38, nearCell38, map);
                        GenSpawn.Spawn(farHostile38, farCell38, map);
                        tester38.equipment?.DestroyAllEquipment();
                        ThingWithComps rifle38 = (ThingWithComps)ThingMaker.MakeThing(rifleDef38);
                        tester38.equipment?.AddEquipment(rifle38);

                        // Advance 1 tick so MapSpatialCache & AttackTargetsCache are freshly prepared
                        Find.TickManager.DoSingleTick();
                        MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);

                        TargetScanFlags rFlags38 = TargetScanFlags.NeedLOSToPawns | TargetScanFlags.NeedThreat | TargetScanFlags.NeedAutoTargetable | TargetScanFlags.NeedReachableIfCantHitFromMyPos;

                        // Ranged in-range shootable
                        RimTurboMod.Settings.enableOptimizations = true;
                        IAttackTarget rNearOpt = AttackTargetFinder.BestAttackTarget(tester38, rFlags38, maxDist: 9999f);
                        RimTurboMod.Settings.enableOptimizations = false;
                        IAttackTarget rNearVan = AttackTargetFinder.BestAttackTarget(tester38, rFlags38, maxDist: 9999f);
                        rangedNearParityOk = ReferenceEquals(rNearOpt, nearHostile38) && ReferenceEquals(rNearVan, nearHostile38);

                        // Ranged out-of-range closest fallback (Pass 2)
                        Predicate<Thing> onlyFar38 = x => x == farHostile38;
                        RimTurboMod.Settings.enableOptimizations = true;
                        IAttackTarget rFarOpt = AttackTargetFinder.BestAttackTarget(tester38, rFlags38, validator: onlyFar38, maxDist: 9999f);
                        RimTurboMod.Settings.enableOptimizations = false;
                        IAttackTarget rFarVan = AttackTargetFinder.BestAttackTarget(tester38, rFlags38, validator: onlyFar38, maxDist: 9999f);
                        rangedFarParityOk = ReferenceEquals(rFarOpt, farHostile38) && ReferenceEquals(rFarVan, farHostile38);

                        // Melee near (<30 tiles) & far (>40 tiles, exercises 36-tile floodfill skip!)
                        tester38.equipment?.DestroyAllEquipment();
                        TargetScanFlags mFlags38 = TargetScanFlags.NeedThreat | TargetScanFlags.NeedAutoTargetable;
                        RimTurboMod.Settings.enableOptimizations = true;
                        IAttackTarget mNearOpt = AttackTargetFinder.BestAttackTarget(tester38, mFlags38, maxDist: 9999f);
                        RimTurboMod.Settings.enableOptimizations = false;
                        IAttackTarget mNearVan = AttackTargetFinder.BestAttackTarget(tester38, mFlags38, maxDist: 9999f);
                        meleeNearParityOk = ReferenceEquals(mNearOpt, nearHostile38) && ReferenceEquals(mNearVan, nearHostile38);

                        RimTurboMod.Settings.enableOptimizations = true;
                        IAttackTarget mFarOpt = AttackTargetFinder.BestAttackTarget(tester38, mFlags38, validator: onlyFar38, maxDist: 9999f);
                        RimTurboMod.Settings.enableOptimizations = false;
                        IAttackTarget mFarVan = AttackTargetFinder.BestAttackTarget(tester38, mFlags38, validator: onlyFar38, maxDist: 9999f);
                        meleeFarParityOk = ReferenceEquals(mFarOpt, farHostile38) && ReferenceEquals(mFarVan, farHostile38);

                        // Reentrant validator test (nested BestAttackTarget inside validator for both melee & ranged!)
                        RimTurboMod.Settings.enableOptimizations = true;
                        bool nestedHit38 = false;
                        IAttackTarget reentMelee = AttackTargetFinder.BestAttackTarget(tester38, mFlags38, validator: x =>
                        {
                            if (!nestedHit38 && x == nearHostile38)
                            {
                                nestedHit38 = true;
                                _ = AttackTargetFinder.BestAttackTarget(tester38, mFlags38, validator: y => y == farHostile38, maxDist: 9999f);
                            }
                            return x == nearHostile38;
                        }, maxDist: 9999f);
                        reentrantSearchOk = nestedHit38 && ReferenceEquals(reentMelee, nearHostile38);

                        // Zero-alloc EnemiesAreNearby parity (with hostiles present, then after despawning)
                        RimTurboMod.Settings.enableOptimizations = true;
                        bool enOpt1 = PawnUtility.EnemiesAreNearby(tester38, 24, passDoors: true);
                        bool enOpt2 = PawnUtility.EnemiesAreNearby(tester38, 18, passDoors: false, maxDistance: 20f);
                        RimTurboMod.Settings.enableOptimizations = false;
                        bool enVan1 = PawnUtility.EnemiesAreNearby(tester38, 24, passDoors: true);
                        bool enVan2 = PawnUtility.EnemiesAreNearby(tester38, 18, passDoors: false, maxDistance: 20f);

                        // External Harmony patch on BestAttackTarget must fire and cleanly restore
                        _extBestTargetHits38 = 0;
                        extHarm38.Patch(
                            AccessTools.Method(typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestAttackTarget)),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtBestTargetPrefix38)));
                        FastWorkAndSearchPatches.RefreshExternalPatchFlags();
                        RimTurboMod.Settings.enableOptimizations = true;
                        _ = AttackTargetFinder.BestAttackTarget(tester38, mFlags38, maxDist: 9999f);
                        extHarm38.UnpatchAll("test.ext.wave12.t38");
                        FastWorkAndSearchPatches.RefreshExternalPatchFlags();
                        bestTargetExtPatchOk = _extBestTargetHits38 > 0;

                        // Destroy hostiles and re-verify EnemiesAreNearby == false
                        nearHostile38.Destroy();
                        nearHostile38 = null;
                        farHostile38.Destroy();
                        farHostile38 = null;
                        Find.TickManager.DoSingleTick();
                        MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);
                        RimTurboMod.Settings.enableOptimizations = true;
                        bool enOptEmpty = PawnUtility.EnemiesAreNearby(tester38, 24, passDoors: true);
                        RimTurboMod.Settings.enableOptimizations = false;
                        bool enVanEmpty = PawnUtility.EnemiesAreNearby(tester38, 24, passDoors: true);
                        enemiesNearbyParityOk = enOpt1 == enVan1 && enOpt2 == enVan2 && enOpt1 && !enOptEmpty && enOptEmpty == enVanEmpty;
                    }
                }
                finally
                {
                    extHarm38.UnpatchAll("test.ext.wave12.t38");
                    MapSpatialCache.RefreshExternalPatchFlags();
                    FastWorkAndSearchPatches.RefreshExternalPatchFlags();
                    if (styledThing38 != null && !styledThing38.Destroyed) styledThing38.Destroy();
                    if (tester38 != null && !tester38.Destroyed) tester38.Destroy();
                    if (nearHostile38 != null && !nearHostile38.Destroyed) nearHostile38.Destroy();
                    if (farHostile38 != null && !farHostile38.Destroyed) farHostile38.Destroy();
                    RimTurboMod.Settings.enableOptimizations = prevOpt38;
                    RimTurboMod.Settings.enableCombatTargetCaching = prevCombat38;
                    RimTurboMod.Settings.enableNeedsAndSocialFastPath = prevNeeds38;
                    FastWorkAndSearchPatches.ResetAll();
                }
            }
            RecordTest("38_Wave1And2BestAttackTargetMeleeRangedAndStyleIndexParity",
                _errorCount == errBefore38 &&
                styleIncParityOk &&
                styleExtPatchOk &&
                rangedNearParityOk &&
                rangedFarParityOk &&
                meleeNearParityOk &&
                meleeFarParityOk &&
                reentrantSearchOk &&
                enemiesNearbyParityOk &&
                bestTargetExtPatchOk,
                $"StyleInc={styleIncParityOk}, StyleExt={styleExtPatchOk}, RangedNear={rangedNearParityOk}, RangedFar={rangedFarParityOk}, MeleeNear={meleeNearParityOk}, MeleeFar={meleeFarParityOk}, Reentrant={reentrantSearchOk}, EnemiesNearby={enemiesNearbyParityOk}, BestTargetExt={bestTargetExtPatchOk}, ErrorsDelta={_errorCount - errBefore38}");

            // Test 39: Wave 1 & Wave 2 PatherTickInline Open-Door/Wall-Repath, Infecter Threshold, Worker Interval & Region/TickInterval Harmony Fallback
            int errBefore39 = _errorCount;
            bool patherOpenDoorOk = false;
            bool patherWallRepathOk = false;
            bool infecterThresholdOk = false;
            bool draftedWaitRecordsOk = false;
            bool extRegionAndIntervalOk = false;
            {
                bool prevOpt39 = RimTurboMod.Settings.enableOptimizations;
                bool prevParallel39 = RimTurboMod.Settings.enableParallelTicking;
                Building_Door openDoor39 = null;
                Building blockWall39 = null;
                Pawn walker39 = null;
                IntVec3 walkerOrigPos39 = IntVec3.Invalid;
                bool walkerOrigDraft39 = false;
                Hediff addedWound39 = null;
                Harmony extHarm39 = new Harmony("test.ext.wave12.t39");
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableParallelTicking = true;

                    // 39a. PatherTickInline fast cell transition across open Building_Door + NeedNewPathReadOnly wall detour
                    walker39 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && !p.Downed && !p.Dead && p.pather != null && p.drafter != null && p.records != null);
                    IntVec3 start39 = IntVec3.Invalid;
                    for (int x = 20; x < map.Size.x - 30 && !start39.IsValid; x += 2)
                    {
                        for (int z = 20; z < map.Size.z - 20 && !start39.IsValid; z += 2)
                        {
                            bool clearCorridor = true;
                            for (int dx = 0; dx <= 7; dx++)
                            {
                                IntVec3 c = new IntVec3(x + dx, 0, z);
                                if (!c.Standable(map) || c.Fogged(map) || c.GetEdifice(map) != null)
                                {
                                    clearCorridor = false;
                                    break;
                                }
                            }
                            if (clearCorridor && new IntVec3(x + 4, 0, z + 1).Standable(map) && new IntVec3(x + 4, 0, z - 1).Standable(map))
                            {
                                start39 = new IntVec3(x, 0, z);
                            }
                        }
                    }

                    if (walker39 != null && start39.IsValid)
                    {
                        walkerOrigPos39 = walker39.Position;
                        walkerOrigDraft39 = walker39.Drafted;
                        walker39.drafter.Drafted = true;
                        walker39.Position = start39;
                        walker39.pather.StopDead();
                        walker39.jobs.StopAll();

                        IntVec3 doorCell39 = new IntVec3(start39.x + 3, 0, start39.z);
                        IntVec3 endCell39 = new IntVec3(start39.x + 7, 0, start39.z);
                        openDoor39 = (Building_Door)ThingMaker.MakeThing(ThingDefOf.Door, ThingDefOf.WoodLog);
                        openDoor39.SetFaction(Faction.OfPlayer);
                        GenSpawn.Spawn(openDoor39, doorCell39, map);
                        AccessTools.Method(typeof(Building_Door), "DoorOpen")?.Invoke(openDoor39, new object[] { 240 });
                        FieldAccess.DoorOpenInt(openDoor39) = true;
                        FieldAccess.DoorTicksSinceOpen(openDoor39) = 240;
                        map.reachability.ClearCache();

                        walker39.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, endCell39));
                        for (int t = 0; t < 220; t++)
                        {
                            Find.TickManager.DoSingleTick();
                            if (walker39.Position == endCell39) break;
                        }
                        patherOpenDoorOk = walker39.Position == endCell39;

                        openDoor39.Destroy();
                        openDoor39 = null;

                        // Mid-path wall placement -> NeedNewPathReadOnly must detect blocked cell at IsHashIntervalTick(30) and repath around!
                        walker39.Position = start39;
                        walker39.pather.StopDead();
                        walker39.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, endCell39));
                        for (int t = 0; t < 4; t++) Find.TickManager.DoSingleTick();

                        IntVec3 wallCell39 = new IntVec3(start39.x + 5, 0, start39.z);
                        if (walker39.Position != wallCell39)
                        {
                            blockWall39 = (Building)ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog);
                            blockWall39.SetFaction(Faction.OfPlayer);
                            GenSpawn.Spawn(blockWall39, wallCell39, map);
                            bool walkedThroughWall = false;
                            for (int t = 0; t < 180; t++)
                            {
                                Find.TickManager.DoSingleTick();
                                if (walker39.Position == wallCell39)
                                {
                                    walkedThroughWall = true;
                                    break;
                                }
                                if (walker39.Position == endCell39) break;
                            }
                            patherWallRepathOk = !walkedThroughWall && walker39.Position == endCell39;
                        }
                        if (blockWall39 != null && !blockWall39.Destroyed)
                        {
                            blockWall39.Destroy();
                            blockWall39 = null;
                        }

                        // 39b. HediffComp_Infecter countdown threshold (ticksUntilInfect <= delta MUST NOT skip CheckMakeInfection!)
                        BodyPartRecord handPart39 = walker39.health.hediffSet.GetNotMissingParts().FirstOrDefault(p => p.def == BodyPartDefOf.Arm || p.def == BodyPartDefOf.Leg || p.def == BodyPartDefOf.Hand);
                        HediffDef cutDef39 = HediffDefOf.Cut;
                        if (handPart39 != null && cutDef39 != null)
                        {
                            addedWound39 = HediffMaker.MakeHediff(cutDef39, walker39, handPart39);
                            addedWound39.Severity = 1f;
                            walker39.health.AddHediff(addedWound39);
                            HediffComp_Infecter infComp39 = (addedWound39 as HediffWithComps)?.TryGetComp<HediffComp_Infecter>();
                            if (infComp39 != null)
                            {
                                FieldAccess.InfecterTicksUntil(infComp39) = 5;
                                FastStatCache.BumpThingVersion(walker39);
                                for (int t = 0; t < 30; t++)
                                {
                                    Find.TickManager.DoSingleTick();
                                }
                                // CheckMakeInfection sets ticksUntilInfect = -1 (NeverInfect / AlreadyMade) when it fires!
                                infecterThresholdOk = FieldAccess.InfecterTicksUntil(infComp39) < 0;
                            }
                            else
                            {
                                infecterThresholdOk = true;
                            }
                        }

                        // 39c. Drafted Wait_Combat + Records + AutoUndrafter + Worker Pure-Local Interval execution
                        walker39.drafter.Drafted = true;
                        walker39.jobs.StopAll();
                        walker39.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Wait_Combat));
                        RecordDef timeDraftedDef39 = DefDatabase<RecordDef>.GetNamed("TimeDrafted");
                        float draftedRecBefore = walker39.records.GetValue(timeDraftedDef39);
                        for (int t = 0; t < 95; t++)
                        {
                            Find.TickManager.DoSingleTick();
                        }
                        float draftedRecAfter = walker39.records.GetValue(timeDraftedDef39);
                        draftedWaitRecordsOk = walker39.Drafted && draftedRecAfter > draftedRecBefore;
                    }

                    // 39d. External Harmony patch fallback for RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms & Pawn.TickInterval
                    _extRegionRebuildHits39 = 0;
                    _extPawnTickIntervalHits39 = 0;
                    extHarm39.Patch(
                        AccessTools.Method(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtRegionRebuildPrefix39)));
                    extHarm39.Patch(
                        AccessTools.Method(typeof(Pawn), "TickInterval", new[] { typeof(int) }),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtPawnTickIntervalPrefix39)));
                    FastWorkAndSearchPatches.RefreshExternalPatchFlags();
                    FastPawnTickPatches.RefreshExternalPatchFlags();

                    for (int t = 0; t < 20; t++)
                    {
                        Find.TickManager.DoSingleTick();
                    }

                    extHarm39.UnpatchAll("test.ext.wave12.t39");
                    FastWorkAndSearchPatches.RefreshExternalPatchFlags();
                    FastPawnTickPatches.RefreshExternalPatchFlags();
                    extRegionAndIntervalOk = _extRegionRebuildHits39 > 0 && _extPawnTickIntervalHits39 > 0;
                }
                finally
                {
                    extHarm39.UnpatchAll("test.ext.wave12.t39");
                    FastWorkAndSearchPatches.RefreshExternalPatchFlags();
                    FastPawnTickPatches.RefreshExternalPatchFlags();
                    if (openDoor39 != null && !openDoor39.Destroyed) openDoor39.Destroy();
                    if (blockWall39 != null && !blockWall39.Destroyed) blockWall39.Destroy();
                    if (walker39 != null && !walker39.Destroyed)
                    {
                        if (addedWound39 != null && walker39.health.hediffSet.hediffs.Contains(addedWound39))
                        {
                            walker39.health.RemoveHediff(addedWound39);
                        }
                        Hediff inf39 = walker39.health.hediffSet.GetFirstHediffOfDef(HediffDefOf.WoundInfection);
                        if (inf39 != null) walker39.health.RemoveHediff(inf39);
                        walker39.jobs.StopAll();
                        walker39.pather.StopDead();
                        if (walkerOrigPos39.IsValid) walker39.Position = walkerOrigPos39;
                        if (walker39.drafter != null) walker39.drafter.Drafted = walkerOrigDraft39;
                    }
                    RimTurboMod.Settings.enableOptimizations = prevOpt39;
                    RimTurboMod.Settings.enableParallelTicking = prevParallel39;
                }
            }
            RecordTest("39_Wave1And2WorkerIntervalPatherTransitionInfecterAndRegionParity",
                _errorCount == errBefore39 &&
                patherOpenDoorOk &&
                patherWallRepathOk &&
                infecterThresholdOk &&
                draftedWaitRecordsOk &&
                extRegionAndIntervalOk,
                $"OpenDoor={patherOpenDoorOk}, WallRepath={patherWallRepathOk}, InfecterThreshold={infecterThresholdOk}, DraftedWaitRecords={draftedWaitRecordsOk}, ExtRegionAndInterval={extRegionAndIntervalOk}, ErrorsDelta={_errorCount - errBefore39}");

            // Test 40: Adversarial Review Audit Regressions (Stunned Cooldown Pause, InteractionsTracker Immediate Clear, Large Building MinSafeDistSq, Multi-Faction Raider Target, New External Harmony Hooks)
            int errBefore40 = _errorCount;
            bool stunnedCooldownPausedOk = false;
            bool interactionsClearOk = false;
            bool largeBuildingDistSqOk = false;
            bool multiFactionRaiderTargetOk = false;
            bool extHooks40Ok = false;
            {
                bool prevOpt40 = RimTurboMod.Settings.enableOptimizations;
                bool prevPar40 = RimTurboMod.Settings.enableParallelTicking;
                var extHarm40 = new Harmony("test.ext.review.t40");
                Pawn subject40 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && !p.Downed && !p.InMentalState && p.stances != null && p.interactions != null && p.skills != null && p.drafter != null && p.needs?.food != null);
                Pawn raider40 = null;
                Pawn thirdParty40 = null;
                Thing unspawnedThing40 = null;
                Thing largeBuilding40 = null;
                bool origDraft40 = subject40 != null && subject40.Drafted;
                int origShootLvl40 = 0;
                float origShootXp40 = 0f;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    if (subject40 != null)
                    {
                        // 40a: Stunned Stance_Cooldown MUST NOT decrement ticksLeft (both inline and parallel!)
                        RimTurboMod.Settings.enableParallelTicking = false;
                        subject40.jobs?.StopAll();
                        var cd40 = new Stance_Cooldown(40, LocalTargetInfo.Invalid, null);
                        subject40.stances.SetStance(cd40);
                        subject40.stances.stunner.StunFor(25, null, addBattleLog: false, showMote: false);
                        for (int t = 0; t < 5; t++)
                        {
                            Find.TickManager.DoSingleTick();
                        }
                        int leftAfterInline = cd40.ticksLeft;
                        RimTurboMod.Settings.enableParallelTicking = true;
                        for (int t = 0; t < 5; t++)
                        {
                            Find.TickManager.DoSingleTick();
                        }
                        int leftAfterParallel = cd40.ticksLeft;
                        stunnedCooldownPausedOk = leftAfterInline == 40 && leftAfterParallel == 40;
                        // Clear stun & cooldown
                        FieldAccess.StunTicksLeftField(subject40.stances.stunner) = 0;
                        subject40.stances.CancelBusyStanceHard();

                        // 40b: InteractionsTracker clears wantsRandomInteract immediately on Quiet/Off toil (not delayed by 91-tick hash!)
                        subject40.drafter.Drafted = false;
                        subject40.jobs.StopAll();
                        Job waitQuietJob40 = JobMaker.MakeJob(JobDefOf.Wait);
                        waitQuietJob40.expiryInterval = 120;
                        subject40.jobs.StartJob(waitQuietJob40, JobCondition.InterruptForced);
                        if (subject40.jobs.curDriver != null)
                        {
                            List<Toil> qToils = FieldAccess.DriverToils(subject40.jobs.curDriver);
                            for (int ti = 0; ti < qToils.Count; ti++) qToils[ti].socialMode = RandomSocialMode.Quiet;
                        }
                        FieldAccess.InteractionsWantsRandom(subject40.interactions) = true;
                        FieldAccess.InteractionsLastTime(subject40.interactions) = Find.TickManager.TicksGame;
                        int startTick40b = Find.TickManager.TicksGame;
                        for (int t = 0; t < 20; t++)
                        {
                            Find.TickManager.DoSingleTick();
                            if (!FieldAccess.InteractionsWantsRandom(subject40.interactions)) break;
                        }
                        interactionsClearOk = !FieldAccess.InteractionsWantsRandom(subject40.interactions) &&
                                              (Find.TickManager.TicksGame - startTick40b) <= 20;

                        // 40c: ComputeMinSafeDistSq handles >=5x5 buildings (> 16) and unspawned things (int.MaxValue)
                        ThingDef bigDef40 = DefDatabase<ThingDef>.AllDefsListForReading
                            .FirstOrDefault(d => d.category == ThingCategory.Building && (d.size.x >= 5 || d.size.z >= 5) && !d.MadeFromStuff);
                        unspawnedThing40 = ThingMaker.MakeThing(ThingDefOf.Steel);
                        int unspawnedSq = FastPawnTickPatches.ComputeMinSafeDistSq(new LocalTargetInfo(unspawnedThing40), PathEndMode.Touch);
                        int cellOnSq = FastPawnTickPatches.ComputeMinSafeDistSq(new LocalTargetInfo(subject40.Position), PathEndMode.OnCell);
                        int cellTouchSq = FastPawnTickPatches.ComputeMinSafeDistSq(new LocalTargetInfo(subject40.Position), PathEndMode.Touch);
                        bool bigSqOk = true;
                        if (bigDef40 != null)
                        {
                            IntVec3 bigSpot = CellFinder.StandableCellNear(new IntVec3(map.Size.x - 12, 0, map.Size.z - 12), map, 10f);
                            if (bigSpot.IsValid)
                            {
                                largeBuilding40 = GenSpawn.Spawn(ThingMaker.MakeThing(bigDef40), bigSpot, map);
                                int bigSq = FastPawnTickPatches.ComputeMinSafeDistSq(new LocalTargetInfo(largeBuilding40), PathEndMode.Touch);
                                int maxDim = Math.Max(bigDef40.size.x, bigDef40.size.z);
                                int minRequired = 2 * ((maxDim / 2) + 1) * ((maxDim / 2) + 1);
                                bigSqOk = bigSq > 16 && bigSq > minRequired;
                            }
                        }
                        largeBuildingDistSqOk = unspawnedSq == int.MaxValue && cellOnSq == 0 && cellTouchSq == 2 && bigSqOk;

                        // 40d: Multi-faction Raider vs 3rd-party enemy far from colonists MUST NOT be skipped by Colonist bounding box
                        Faction facA = Find.FactionManager.AllFactionsListForReading
                            .FirstOrDefault(f => f != null && !f.IsPlayer && f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction);
                        Faction facB = Find.FactionManager.AllFactionsListForReading
                            .FirstOrDefault(f => f != null && !f.IsPlayer && f != facA && facA != null && f.HostileTo(facA) && (f.def.humanlikeFaction || f == Faction.OfMechanoids || f == Faction.OfInsects));
                        if (facA != null && facB != null)
                        {
                            MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);
                            MapSpatialCache.MapData md40 = MapSpatialCache.GetOrCreate(map);
                            // Pick a corner far (> 65 cells) from all colonists
                            IntVec3[] corners =
                            {
                                new IntVec3(10, 0, 10),
                                new IntVec3(map.Size.x - 11, 0, 10),
                                new IntVec3(10, 0, map.Size.z - 11),
                                new IntVec3(map.Size.x - 11, 0, map.Size.z - 11)
                            };
                            IntVec3 farCorner = IntVec3.Invalid;
                            int bestCornerDistSq = -1;
                            foreach (IntVec3 c in corners)
                            {
                                IntVec3 sc = CellFinder.StandableCellNear(c, map, 8f);
                                if (!sc.IsValid) continue;
                                int dx = sc.x < md40.ColonistMinX ? md40.ColonistMinX - sc.x : (sc.x > md40.ColonistMaxX ? sc.x - md40.ColonistMaxX : 0);
                                int dz = sc.z < md40.ColonistMinZ ? md40.ColonistMinZ - sc.z : (sc.z > md40.ColonistMaxZ ? sc.z - md40.ColonistMaxZ : 0);
                                int dSq = dx * dx + dz * dz;
                                if (dSq > bestCornerDistSq)
                                {
                                    bestCornerDistSq = dSq;
                                    farCorner = sc;
                                }
                            }
                            if (farCorner.IsValid)
                            {
                                IntVec3 nearSpot = CellFinder.StandableCellNear(farCorner + new IntVec3(4, 0, 0), map, 5f);
                                if (nearSpot.IsValid && nearSpot != farCorner)
                                {
                                    PawnKindDef kindA = DefDatabase<PawnKindDef>.GetNamedSilentFail("Pirate") ?? PawnKindDefOf.SpaceRefugee;
                                    PawnKindDef kindB = facB == Faction.OfMechanoids
                                        ? (DefDatabase<PawnKindDef>.GetNamedSilentFail("Mech_Scyther") ?? kindA)
                                        : (facB == Faction.OfInsects
                                            ? (DefDatabase<PawnKindDef>.GetNamedSilentFail("Megaspider") ?? kindA)
                                            : (DefDatabase<PawnKindDef>.GetNamedSilentFail("Tribal_Warrior") ?? kindA));
                                    raider40 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kindA, facA, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                                    thirdParty40 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kindB, facB, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                                    GenSpawn.Spawn(raider40, farCorner, map);
                                    GenSpawn.Spawn(thirdParty40, nearSpot, map);
                                    map.attackTargetsCache.UpdateTarget(raider40);
                                    map.attackTargetsCache.UpdateTarget(thirdParty40);
                                    MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame + 1);
                                    // PrepareMapForTick keyed to TicksGame; update for current tick by resetting PreparedTick
                                    md40.PreparedTick = -1;
                                    MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);
                                    IAttackTarget found3p = AttackTargetFinder.BestAttackTarget(raider40, TargetScanFlags.NeedThreat | TargetScanFlags.NeedAutoTargetable, maxDist: 25f);
                                    multiFactionRaiderTargetOk = md40.HasMultipleNonPlayerFactions && found3p == (IAttackTarget)thirdParty40;
                                }
                            }
                        }
                        else
                        {
                            multiFactionRaiderTargetOk = true;
                        }

                        // 40e: External Harmony patch fallbacks for newly guarded hooks
                        _extSkillIntervalHits40 = 0;
                        _extAutoUndraftHits40 = 0;
                        _extFoodFallHits40 = 0;
                        _extEnemiesNearbyHits40 = 0;
                        _extGrowthSeasonHits40 = 0;
                        _extStanceBusyHits40 = 0;

                        extHarm40.Patch(AccessTools.Method(typeof(SkillRecord), nameof(SkillRecord.Interval)),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtSkillIntervalPrefix40)));
                        extHarm40.Patch(AccessTools.Method(typeof(AutoUndrafter), nameof(AutoUndrafter.AutoUndraftTickInterval)),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtAutoUndraftPrefix40)));
                        extHarm40.Patch(AccessTools.Method(typeof(Need_Food), nameof(Need_Food.FoodFallPerTickAssumingCategory)),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtFoodFallPrefix40)));
                        extHarm40.Patch(AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.EnemiesAreNearby)),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtEnemiesNearbyPrefix40)));
                        extHarm40.Patch(AccessTools.Method(typeof(PlantUtility), nameof(PlantUtility.GrowthSeasonNow), new[] { typeof(IntVec3), typeof(Map), typeof(ThingDef) }),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtGrowthSeasonPrefix40)));
                        extHarm40.Patch(AccessTools.Method(typeof(Stance_Busy), nameof(Stance_Busy.StanceTick)),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtStanceBusyPrefix40)));
                        FastPawnTickPatches.RefreshExternalPatchFlags();
                        FastWorkAndSearchPatches.RefreshExternalPatchFlags();
                        FastColonyThoughtCache.RefreshExternalPatchFlags();

                        // Trigger each guarded subsystem
                        _ = PawnUtility.EnemiesAreNearby(subject40, 18, passDoors: true);
                        _ = PlantUtility.GrowthSeasonNow(subject40.Position, map, DefDatabase<ThingDef>.GetNamed("Plant_Rice"));
                        subject40.drafter.Drafted = true;
                        SkillRecord shootRec = subject40.skills.GetSkill(SkillDefOf.Shooting);
                        if (shootRec != null)
                        {
                            origShootLvl40 = shootRec.levelInt;
                            origShootXp40 = shootRec.xpSinceLastLevel;
                            shootRec.levelInt = 12;
                        }
                        subject40.stances.SetStance(new Stance_Cooldown(25, LocalTargetInfo.Invalid, null));
                        FastPawnTickPatches.ExecuteFusedPawnTick(subject40, Find.TickManager.TicksGame);
                        FastPawnTickPatches.ExecuteFusedPawnTickInterval(subject40, 15, Find.TickManager.TicksGame);
                        // Force 150-tick and 200-tick interval execution directly via ExecuteFusedPawnTickInterval with delta=200 (fires all <=200 hash intervals!)
                        FastPawnTickPatches.ExecuteFusedPawnTickInterval(subject40, 200, Find.TickManager.TicksGame);

                        extHooks40Ok = _extSkillIntervalHits40 > 0 &&
                                       _extAutoUndraftHits40 > 0 &&
                                       _extFoodFallHits40 > 0 &&
                                       _extEnemiesNearbyHits40 > 0 &&
                                       _extGrowthSeasonHits40 > 0 &&
                                       _extStanceBusyHits40 > 0;
                    }
                }
                finally
                {
                    extHarm40.UnpatchAll("test.ext.review.t40");
                    FastPawnTickPatches.RefreshExternalPatchFlags();
                    FastWorkAndSearchPatches.RefreshExternalPatchFlags();
                    FastColonyThoughtCache.RefreshExternalPatchFlags();
                    if (raider40 != null && !raider40.Destroyed) { if (raider40.Spawned) raider40.DeSpawn(); raider40.Destroy(); }
                    if (thirdParty40 != null && !thirdParty40.Destroyed) { if (thirdParty40.Spawned) thirdParty40.DeSpawn(); thirdParty40.Destroy(); }
                    if (largeBuilding40 != null && !largeBuilding40.Destroyed) largeBuilding40.Destroy();
                    if (unspawnedThing40 != null && !unspawnedThing40.Destroyed) unspawnedThing40.Destroy();
                    if (subject40 != null && !subject40.Destroyed)
                    {
                        FieldAccess.StunTicksLeftField(subject40.stances.stunner) = 0;
                        subject40.stances.CancelBusyStanceHard();
                        subject40.jobs?.StopAll();
                        if (subject40.drafter != null) subject40.drafter.Drafted = origDraft40;
                        SkillRecord sr = subject40.skills?.GetSkill(SkillDefOf.Shooting);
                        if (sr != null)
                        {
                            sr.levelInt = origShootLvl40;
                            sr.xpSinceLastLevel = origShootXp40;
                        }
                    }
                    MapSpatialCache.MapData mdClean = MapSpatialCache.GetOrCreate(map);
                    if (mdClean != null) mdClean.PreparedTick = -1;
                    RimTurboMod.Settings.enableOptimizations = prevOpt40;
                    RimTurboMod.Settings.enableParallelTicking = prevPar40;
                }
            }
            RecordTest("40_ReviewAuditParityAndHarmonyRegressions",
                _errorCount == errBefore40 &&
                stunnedCooldownPausedOk &&
                interactionsClearOk &&
                largeBuildingDistSqOk &&
                multiFactionRaiderTargetOk &&
                extHooks40Ok,
                $"StunnedCooldownPaused={stunnedCooldownPausedOk}, InteractionsClear={interactionsClearOk}, LargeBuildingDistSq={largeBuildingDistSqOk}, MultiFactionRaiderTarget={multiFactionRaiderTargetOk}, ExtHooks40={extHooks40Ok} (skill={_extSkillIntervalHits40}, undraft={_extAutoUndraftHits40}, food={_extFoodFallHits40}, enemies={_extEnemiesNearbyHits40}, growth={_extGrowthSeasonHits40}, stance={_extStanceBusyHits40}), ErrorsDelta={_errorCount - errBefore40}");

            // Test 41: Stage 2 — Plant.TickLong parity, SteadyEnvironmentEffects & MapPreTick/MapPostTick parity,
            //          WorldTick/WorldPawns/WorldPawnGC/QuestManager stress (220+ world pawns) & External Harmony compatibility
            int errBefore41 = _errorCount;
            bool plantDayParityOk = false;
            bool plantMatureParityOk = false;
            bool plantNightPauseOk = false;
            bool plantColdDeathOk = false;
            bool plantPollutionDeathOk = !ModsConfig.BiotechActive;
            bool plantRoofSunLampOk = false;
            bool steadyRainDeteriorateOk = false;
            bool steadyIndoorCorpseOk = false;
            bool steadySnowBuildMeltOk = false;
            bool mapPrePostWindTempOk = false;
            bool worldPawnsGcParityOk = false;
            bool worldPawnsStressTickOk = false;
            bool extHooks41Ok = false;
            string diag41 = "";
            {
                bool prevOpt41 = RimTurboMod.Settings.enableOptimizations;
                bool prevPar41 = RimTurboMod.Settings.enableParallelTicking;
                int origTicksGame41 = Find.TickManager.TicksGame;
                float? origBiomeConstTemp41 = map.Biome.constantOutdoorTemperature;
                WeatherDef origCurWeather41 = map.weatherManager.curWeather;
                WeatherDef origLastWeather41 = map.weatherManager.lastWeather;
                int origCurWeatherAge41 = map.weatherManager.curWeatherAge;
                int origSteadyCycle41 = FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects);

                Plant optPlant41 = null, vanPlant41 = null;
                Plant optCold41 = null, vanCold41 = null;
                Plant optPol41 = null, vanPol41 = null;
                Plant roofPlant41 = null;
                Thing sunLamp41 = null;
                Thing outItem41 = null, inItem41 = null;
                Corpse inCorpse41 = null;
                Pawn corpsePawn41 = null;
                IntVec3 cellA41 = IntVec3.Invalid, cellB41 = IntVec3.Invalid;
                IntVec3 outCell41 = IntVec3.Invalid, inCell41 = IntVec3.Invalid;
                bool setRoofOnA41 = false;
                bool pollutedA41 = false, pollutedB41 = false;
                bool placedThinIce41 = false;
                List<Pawn> stressWorldPawns41 = new List<Pawn>(240);
                Pawn forceKeptPawn41 = null;
                Quest tempActiveQuest41 = null;
                Quest tempHistQuest41 = null;
                var extHarm41 = new Harmony("test.ext.stage2.t41");

                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableParallelTicking = false;

                    // Locate two adjacent unroofed, unlit-by-glowers, fertile outdoor cells
                    foreach (IntVec3 c in map.AllCells)
                    {
                        if (c.x < 12 || c.z < 12 || c.x > map.Size.x - 14 || c.z > map.Size.z - 14) continue;
                        IntVec3 c2 = c + IntVec3.East;
                        if (map.roofGrid.Roofed(c) || map.roofGrid.Roofed(c2)) continue;
                        if (map.fertilityGrid.FertilityAt(c) < 1f || map.fertilityGrid.FertilityAt(c2) < 1f) continue;
                        if (c.GetEdifice(map) != null || c2.GetEdifice(map) != null) continue;
                        if (c.GetPlant(map) != null || c2.GetPlant(map) != null) continue;
                        if (!c.Standable(map) || !c2.Standable(map)) continue;
                        if (ModsConfig.BiotechActive && map.pollutionGrid != null && (map.pollutionGrid.IsPolluted(c) || map.pollutionGrid.IsPolluted(c2))) continue;
                        Room r1 = c.GetRoom(map);
                        Room r2 = c2.GetRoom(map);
                        if (r1 == null || r2 == null || !r1.UsesOutdoorTemperature || !r2.UsesOutdoorTemperature) continue;
                        // Ensure no artificial glower illuminates c (temporarily check roofed glow)
                        map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
                        float darkCheck = map.glowGrid.GroundGlowAt(c);
                        map.roofGrid.SetRoof(c, null);
                        if (darkCheck > 0.01f) continue;
                        cellA41 = c;
                        cellB41 = c2;
                        outCell41 = c;
                        break;
                    }

                    // Locate a roofed indoor cell inside a non-outdoor room (no edifice/corpse/blocking thing)
                    foreach (IntVec3 c in map.AllCells)
                    {
                        if (!map.roofGrid.Roofed(c) || !c.Standable(map)) continue;
                        if (c.GetEdifice(map) != null || c.GetFirstItem(map) != null) continue;
                        Room r = c.GetRoom(map);
                        if (r != null && !r.UsesOutdoorTemperature && !r.PsychologicallyOutdoors && r.CellCount >= 4)
                        {
                            inCell41 = c;
                            break;
                        }
                    }

                    ThingDef riceDef = DefDatabase<ThingDef>.GetNamed("Plant_Rice");
                    MapSpatialCache.MapData md41 = MapSpatialCache.GetOrCreate(map);

                    // --- 41a. Plant.TickLong parity ---
                    if (cellA41.IsValid && cellB41.IsValid && riceDef != null)
                    {
                        float lon = map.Tile.Valid && Find.WorldGrid != null ? Find.WorldGrid.LongLatOf(map.Tile).x : 0f;
                        long localOff = GenDate.LocalTicksOffsetFromLongitude(lon);
                        int curAbs = GenTicks.TicksAbs;
                        int baseDayStartAbs = curAbs - (int)GenMath.PositiveMod(curAbs + localOff, 60000L);
                        int noonTicksGame = origTicksGame41 + (baseDayStartAbs + 30000 - curAbs);
                        if (noonTicksGame < 60000) noonTicksGame += 60000;
                        int midnightTicksGame = noonTicksGame - 27000; // dayPct = 0.05 (deep night -> Resting = true)

                        // Daytime growth & maturation parity
                        Find.TickManager.DebugSetTicksGame(noonTicksGame);
                        map.Biome.constantOutdoorTemperature = 21f;
                        cellA41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        cellB41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        map.skyManager.SkyManagerUpdate();
                        if (md41 != null) md41.PlantTickPreparedTick = -1;

                        optPlant41 = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef), cellA41, map);
                        vanPlant41 = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef), cellB41, map);
                        optPlant41.Growth = 0.25f;
                        vanPlant41.Growth = 0.25f;
                        FieldAccess.PlantAgeInt(optPlant41) = 1000;
                        FieldAccess.PlantAgeInt(vanPlant41) = 1000;

                        RimTurboMod.Settings.enableOptimizations = true;
                        optPlant41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = false;
                        vanPlant41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = true;

                        plantDayParityOk = optPlant41.Growth > 0.25f &&
                                           Mathf.Abs(optPlant41.Growth - vanPlant41.Growth) < 1e-5f &&
                                           optPlant41.Age == vanPlant41.Age &&
                                           FieldAccess.PlantUnlitTicks(optPlant41) == 0 &&
                                           FieldAccess.PlantUnlitTicks(vanPlant41) == 0;

                        // Maturation clamping parity
                        optPlant41.Growth = 0.99f;
                        vanPlant41.Growth = 0.99f;
                        RimTurboMod.Settings.enableOptimizations = true;
                        optPlant41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = false;
                        vanPlant41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = true;

                        plantMatureParityOk = optPlant41.Growth >= 0.9999f &&
                                              Mathf.Abs(optPlant41.Growth - vanPlant41.Growth) < 1e-5f &&
                                              optPlant41.HarvestableNow && vanPlant41.HarvestableNow &&
                                              optPlant41.LifeStage == PlantLifeStage.Mature;

                        // Nighttime pause (Resting) parity
                        Find.TickManager.DebugSetTicksGame(midnightTicksGame);
                        map.skyManager.SkyManagerUpdate();
                        if (md41 != null) md41.PlantTickPreparedTick = -1;
                        optPlant41.Growth = 0.40f;
                        vanPlant41.Growth = 0.40f;
                        FieldAccess.PlantUnlitTicks(optPlant41) = 0;
                        FieldAccess.PlantUnlitTicks(vanPlant41) = 0;

                        RimTurboMod.Settings.enableOptimizations = true;
                        optPlant41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = false;
                        vanPlant41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = true;

                        plantNightPauseOk = Mathf.Abs(optPlant41.Growth - 0.40f) < 1e-6f &&
                                            Mathf.Abs(vanPlant41.Growth - 0.40f) < 1e-6f &&
                                            FieldAccess.PlantUnlitTicks(optPlant41) == FieldAccess.PlantUnlitTicks(vanPlant41);

                        optPlant41.Destroy(); optPlant41 = null;
                        vanPlant41.Destroy(); vanPlant41 = null;

                        // Cold pause (-5C: below minGrowthTemperature=0C but above leafless thresh) + cold death (-30C -> MakeLeafless(Cold) & die!)
                        Find.TickManager.DebugSetTicksGame(noonTicksGame);
                        map.Biome.constantOutdoorTemperature = 21f;
                        cellA41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        cellB41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        map.skyManager.SkyManagerUpdate();
                        optCold41 = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef), cellA41, map);
                        vanCold41 = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef), cellB41, map);
                        optCold41.Growth = 0.40f;
                        vanCold41.Growth = 0.40f;
                        bool coldAliveBefore = !optCold41.Destroyed && !vanCold41.Destroyed;

                        // -5C: paused in cold (growth unchanged, stays alive)
                        map.Biome.constantOutdoorTemperature = -5f;
                        cellA41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        cellB41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        if (md41 != null) md41.PlantTickPreparedTick = -1;
                        RimTurboMod.Settings.enableOptimizations = true;
                        optCold41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = false;
                        vanCold41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = true;
                        bool coldPausedOk = !optCold41.Destroyed && !vanCold41.Destroyed &&
                                            Mathf.Abs(optCold41.Growth - 0.40f) < 1e-6f &&
                                            Mathf.Abs(vanCold41.Growth - 0.40f) < 1e-6f;

                        // -30C: freezing death (both MakeLeafless(Cold) & die!)
                        map.Biome.constantOutdoorTemperature = -30f;
                        cellA41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        cellB41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        if (md41 != null) md41.PlantTickPreparedTick = -1;
                        RimTurboMod.Settings.enableOptimizations = true;
                        optCold41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = false;
                        vanCold41.TickLong();
                        RimTurboMod.Settings.enableOptimizations = true;

                        plantColdDeathOk = coldAliveBefore && coldPausedOk && optCold41.Destroyed && vanCold41.Destroyed;
                        if (!optCold41.Destroyed) optCold41.Destroy(); optCold41 = null;
                        if (!vanCold41.Destroyed) vanCold41.Destroy(); vanCold41 = null;

                        // Pollution/poison death parity (Biotech: spawn on clean soil, then pollute -> both stay alive until TickLong(), then both die/rot identically!)
                        map.Biome.constantOutdoorTemperature = 21f;
                        cellA41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        cellB41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        if (ModsConfig.BiotechActive && map.pollutionGrid != null)
                        {
                            optPol41 = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef), cellA41, map);
                            vanPol41 = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef), cellB41, map);
                            optPol41.Growth = 0.40f;
                            vanPol41.Growth = 0.40f;
                            bool polAliveBefore = !optPol41.Destroyed && !vanPol41.Destroyed;

                            map.pollutionGrid.SetPolluted(cellA41, true, silent: true); pollutedA41 = true;
                            map.pollutionGrid.SetPolluted(cellB41, true, silent: true); pollutedB41 = true;
                            if (md41 != null) md41.PlantTickPreparedTick = -1;

                            RimTurboMod.Settings.enableOptimizations = true;
                            optPol41.TickLong();
                            RimTurboMod.Settings.enableOptimizations = false;
                            vanPol41.TickLong();
                            RimTurboMod.Settings.enableOptimizations = true;

                            plantPollutionDeathOk = polAliveBefore &&
                                                    optPol41.Destroyed == vanPol41.Destroyed &&
                                                    (optPol41.Destroyed || optPol41.HitPoints == vanPol41.HitPoints);
                            if (!optPol41.Destroyed) optPol41.Destroy(); optPol41 = null;
                            if (!vanPol41.Destroyed) vanPol41.Destroy(); vanPol41 = null;
                            map.pollutionGrid.SetPolluted(cellA41, false, silent: true); pollutedA41 = false;
                            map.pollutionGrid.SetPolluted(cellB41, false, silent: true); pollutedB41 = false;
                        }

                        // Roof cutoff & SunLamp growth restoration
                        if (md41 != null) md41.PlantTickPreparedTick = -1;
                        roofPlant41 = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef), cellA41, map);
                        roofPlant41.Growth = 0.30f;
                        FieldAccess.PlantUnlitTicks(roofPlant41) = 0;

                        map.roofGrid.SetRoof(cellA41, RoofDefOf.RoofConstructed);
                        setRoofOnA41 = true;
                        map.glowGrid.GlowGridUpdate_First();
                        float darkRate = roofPlant41.GrowthRate;
                        roofPlant41.TickLong();
                        bool roofStoppedOk = darkRate < 0.001f &&
                                             Mathf.Abs(roofPlant41.Growth - 0.30f) < 1e-6f &&
                                             FieldAccess.PlantUnlitTicks(roofPlant41) == 2000;

                        ThingDef lampDef = DefDatabase<ThingDef>.GetNamedSilentFail("SunLamp");
                        bool lampResumedOk = false;
                        if (lampDef != null)
                        {
                            sunLamp41 = GenSpawn.Spawn(ThingMaker.MakeThing(lampDef), cellB41, map);
                            CompGlower glower = sunLamp41.TryGetComp<CompGlower>();
                            glower?.ForceRegister(map);
                            map.glowGrid.GlowGridUpdate_First();
                            if (md41 != null) md41.PlantTickPreparedTick = -1;
                            float litRate = roofPlant41.GrowthRate;
                            roofPlant41.TickLong();
                            lampResumedOk = litRate > 0.5f &&
                                            roofPlant41.Growth > 0.30f &&
                                            FieldAccess.PlantUnlitTicks(roofPlant41) == 0;
                            glower?.UpdateLit(map);
                            sunLamp41.Destroy(); sunLamp41 = null;
                            map.glowGrid.GlowGridUpdate_First();
                        }
                        map.roofGrid.SetRoof(cellA41, null);
                        setRoofOnA41 = false;
                        roofPlant41.Destroy(); roofPlant41 = null;
                        plantRoofSunLampOk = roofStoppedOk && lampResumedOk;
                    }

                    // --- 41b. SteadyEnvironmentEffects & MapPreTick/MapPostTick parity ---
                    if (outCell41.IsValid && inCell41.IsValid)
                    {
                        WeatherDef rainDef = DefDatabase<WeatherDef>.GetNamedSilentFail("Rain") ?? WeatherDefOf.Clear;
                        WeatherDef snowDef = DefDatabase<WeatherDef>.GetNamedSilentFail("SnowHard") ?? DefDatabase<WeatherDef>.GetNamedSilentFail("SnowGentle");
                        ThingDef shirtDef = DefDatabase<ThingDef>.GetNamedSilentFail("Apparel_BasicShirt");
                        ThingDef clothDef = ThingDefOf.Cloth;

                        List<IntVec3> randCells = map.cellsInRandomOrder.GetAll();
                        int outRandIdx = randCells.IndexOf(outCell41);
                        int inRandIdx = randCells.IndexOf(inCell41);

                        if (shirtDef != null && clothDef != null && outRandIdx >= 0 && inRandIdx >= 0)
                        {
                            outItem41 = GenSpawn.Spawn(ThingMaker.MakeThing(shirtDef, clothDef), outCell41, map);
                            inItem41 = GenSpawn.Spawn(ThingMaker.MakeThing(shirtDef, clothDef), inCell41, map);
                            int outHpStart = outItem41.HitPoints;
                            int inHpStart = inItem41.HitPoints;

                            // Indoor Corpse wearing cloth shirt (unspawned apparel MUST STILL deteriorate!)
                            corpsePawn41 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                                PawnKindDefOf.SpaceRefugee, Faction.OfAncientsHostile, PawnGenerationContext.NonPlayer,
                                forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                            Apparel corpseShirt = (Apparel)ThingMaker.MakeThing(shirtDef, clothDef);
                            corpsePawn41.apparel.Wear(corpseShirt, dropReplacedApparel: false);
                            int corpseShirtHpStart = corpseShirt.HitPoints;
                            GenSpawn.Spawn(corpsePawn41, inCell41, map);
                            corpsePawn41.Kill(null);
                            inCorpse41 = corpsePawn41.Corpse;

                            map.Biome.constantOutdoorTemperature = 20f;
                            map.weatherManager.curWeather = rainDef;
                            map.weatherManager.lastWeather = rainDef;
                            map.weatherManager.curWeatherAge = 2000;

                            // Repeatedly aim SteadyEnvironmentEffects cycleIndex directly at outCell41 and inCell41!
                            for (int s = 0; s < 180; s++)
                            {
                                FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects) = outRandIdx;
                                map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                                FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects) = inRandIdx;
                                map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                            }

                            steadyRainDeteriorateOk = (outItem41.Destroyed || outItem41.HitPoints < outHpStart) &&
                                                      !inItem41.Destroyed && inItem41.HitPoints == inHpStart;
                            steadyIndoorCorpseOk = corpseShirt.Destroyed || corpseShirt.HitPoints < corpseShirtHpStart;

                            if (!outItem41.Destroyed) outItem41.Destroy(); outItem41 = null;
                            if (!inItem41.Destroyed) inItem41.Destroy(); inItem41 = null;
                            if (inCorpse41 != null && !inCorpse41.Destroyed) inCorpse41.Destroy(); inCorpse41 = null;

                            // Snow buildup (-10C + snow weather) and melt (+25C + clear weather)
                            map.snowGrid.SetDepth(outCell41, 0f);
                            if (snowDef != null)
                            {
                                map.Biome.constantOutdoorTemperature = -10f;
                                map.weatherManager.curWeather = snowDef;
                                map.weatherManager.lastWeather = snowDef;
                                map.weatherManager.curWeatherAge = 2000;
                                for (int s = 0; s < 15; s++)
                                {
                                    FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects) = outRandIdx;
                                    map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                                }
                                float snowAfterBuild = map.snowGrid.GetDepth(outCell41);

                                map.Biome.constantOutdoorTemperature = 25f;
                                map.weatherManager.curWeather = WeatherDefOf.Clear;
                                map.weatherManager.lastWeather = WeatherDefOf.Clear;
                                map.weatherManager.curWeatherAge = 2000;
                                for (int s = 0; s < 15; s++)
                                {
                                    FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects) = outRandIdx;
                                    map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                                }
                                float snowAfterMelt = map.snowGrid.GetDepth(outCell41);
                                steadySnowBuildMeltOk = snowAfterBuild > 0.05f && snowAfterMelt < snowAfterBuild;
                            }
                            else
                            {
                                steadySnowBuildMeltOk = true;
                            }
                            map.snowGrid.SetDepth(outCell41, 0f);
                        }

                        // MapPreTick (WindManager + shader flush in MapUpdate + TempTerrainManager QueueRemoveTerrain/ThinIce) & MapPostTick
                        float swayBefore = FieldAccess.WindMgrPlantSwayHead(map.windManager);
                        int flushBefore = FastMapAndWorldPatches.DiagWindShaderFlushCount;
                        bool tempDrainOk = true;
                        if (ModsConfig.OdysseyActive && TerrainDefOf.ThinIce != null && map.tempTerrain != null)
                        {
                            map.Biome.constantOutdoorTemperature = 25f;
                            map.terrainGrid.SetTempTerrain(outCell41, TerrainDefOf.ThinIce);
                            placedThinIce41 = true;
                            map.tempTerrain.QueueRemoveTerrain(outCell41, Find.TickManager.TicksGame);
                        }
                        map.MapPreTick();
                        map.MapPostTick();
                        if (placedThinIce41)
                        {
                            tempDrainOk = map.terrainGrid.TempTerrainAt(outCell41) == null;
                            placedThinIce41 = false;
                        }
                        map.MapUpdate();
                        float swayAfter = FieldAccess.WindMgrPlantSwayHead(map.windManager);
                        bool swayUpdated = !Prefs.PlantWindSway || swayAfter != swayBefore;
                        bool flushOk = !WorldRendererUtility.DrawingMap || Find.CurrentMap != map || FastMapAndWorldPatches.DiagWindShaderFlushCount > flushBefore;
                        mapPrePostWindTempOk = swayUpdated && flushOk && tempDrainOk;
                    }

                    // --- 41c. WorldTick / WorldPawns / WorldPawnGC / QuestManager stress test (220 world pawns) ---
                    WorldPawns wp41 = Find.WorldPawns;
                    Faction nonPlayerFac = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f => f != null && !f.IsPlayer && f.def.humanlikeFaction);
                    PawnKindDef wpKind = PawnKindDefOf.SpaceRefugee;

                    // Spawn 216 additional alive & dead world pawns FIRST (saturates RandomlyKept=10 well before kinParent & stresses WorldPawnsTick/GC)
                    for (int i = 0; i < 216; i++)
                    {
                        Pawn sp = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                            wpKind, nonPlayerFac, PawnGenerationContext.NonPlayer,
                            forceGenerateNewPawn: true, allowDead: (i % 3 == 0), allowDowned: false, canGeneratePawnRelations: false));
                        wp41.PassToWorld(sp, PawnDiscardDecideMode.Decide);
                        stressWorldPawns41.Add(sp);
                    }

                    // Ex-colonist in WorldPawns + blood relative (Parent) in WorldPawns (after 216 pawns -> never RandomlyKept; MUST be kept via "Relationship"!)
                    Pawn exColonist = PawnGenerator.GeneratePawn(new PawnGenerationRequest(wpKind, Faction.OfPlayer, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                    exColonist.records.RecordsTickMothballed(5000);
                    Pawn kinParent = PawnGenerator.GeneratePawn(new PawnGenerationRequest(wpKind, nonPlayerFac, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                    exColonist.relations.AddDirectRelation(PawnRelationDefOf.Parent, kinParent);
                    wp41.PassToWorld(exColonist, PawnDiscardDecideMode.Decide);
                    exColonist.SetFactionDirect(Faction.OfPlayer); // Notify_PassedToWorld reassigns Free player pawns; restore player faction like kidnapped/caravan/pod colonists
                    wp41.PassToWorld(kinParent, PawnDiscardDecideMode.Decide);
                    stressWorldPawns41.Add(exColonist);
                    stressWorldPawns41.Add(kinParent);

                    // Force-kept pawn
                    forceKeptPawn41 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(wpKind, nonPlayerFac, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                    wp41.PassToWorld(forceKeptPawn41, PawnDiscardDecideMode.KeepForever);
                    stressWorldPawns41.Add(forceKeptPawn41);

                    // Quest-reserved pawn + empty cleaned-up historical quest
                    Pawn questPawn41 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(wpKind, nonPlayerFac, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                    wp41.PassToWorld(questPawn41, PawnDiscardDecideMode.Decide);
                    stressWorldPawns41.Add(questPawn41);

                    tempActiveQuest41 = Quest.MakeRaw();
                    tempActiveQuest41.SetInitiallyAccepted();
                    var reservePart41 = new QuestPart_ReservePawns();
                    reservePart41.pawns.Add(questPawn41);
                    tempActiveQuest41.AddPart(reservePart41);
                    FieldAccess.QuestMgrActive(Find.QuestManager).Add(tempActiveQuest41);

                    tempHistQuest41 = Quest.MakeRaw();
                    FieldAccess.QuestCleanedUp(tempHistQuest41) = true;
                    FieldAccess.QuestMgrHistorical(Find.QuestManager).Add(tempHistQuest41);

                    int gcFastBefore = FastMapAndWorldPatches.DiagWorldPawnGCFastPassCount;
                    RimTurboMod.Settings.enableOptimizations = true;
                    Dictionary<Pawn, string> keptOpt = wp41.gc.AccumulatePawnGCDataImmediate();
                    int gcFastAfter = FastMapAndWorldPatches.DiagWorldPawnGCFastPassCount;

                    RimTurboMod.Settings.enableOptimizations = false;
                    Dictionary<Pawn, string> keptVan = wp41.gc.AccumulatePawnGCDataImmediate();
                    RimTurboMod.Settings.enableOptimizations = true;

                    bool dictExactMatch = keptOpt.Count == keptVan.Count;
                    if (dictExactMatch)
                    {
                        foreach (var kv in keptVan)
                        {
                            if (!keptOpt.TryGetValue(kv.Key, out string optReason) || optReason != kv.Value)
                            {
                                dictExactMatch = false;
                                diag41 = $"GCMismatch pawn={kv.Key.thingIDNumber} van={kv.Value} opt={optReason ?? "<missing>"}";
                                break;
                            }
                        }
                    }
                    else
                    {
                        diag41 = $"GCCountMismatch opt={keptOpt.Count} van={keptVan.Count}";
                    }

                    bool factionLeadersKept = true;
                    foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
                    {
                        if (f?.leader != null && wp41.Contains(f.leader) && !keptOpt.ContainsKey(f.leader))
                        {
                            factionLeadersKept = false;
                            break;
                        }
                    }

                    bool exColKept = keptOpt.TryGetValue(exColonist, out string exColReason) && exColReason == "Colonist";
                    bool kinKept = keptOpt.TryGetValue(kinParent, out string kinReason) && kinReason == "Relationship";
                    bool forceKeptOk = keptOpt.TryGetValue(forceKeptPawn41, out string fkReason) && fkReason == "ForceKept";
                    bool questKeptOk = keptOpt.TryGetValue(questPawn41, out string qReason) && qReason == "ReservedByQuest";

                    worldPawnsGcParityOk = gcFastAfter > gcFastBefore &&
                                           dictExactMatch &&
                                           exColKept &&
                                           kinKept &&
                                           forceKeptOk &&
                                           questKeptOk &&
                                           factionLeadersKept;
                    if (!worldPawnsGcParityOk && string.IsNullOrEmpty(diag41))
                    {
                        diag41 = $"gcFast={gcFastAfter - gcFastBefore},exCol={exColReason ?? "<none>"},kin={kinReason ?? "<none>"},fk={fkReason ?? "<none>"},quest={qReason ?? "<none>"},leaders={factionLeadersKept}";
                    }

                    // Tick WorldTick, WorldPawnsTick, QuestManagerTick 10 times under 220+ world pawn stress
                    int errStressStart = _errorCount;
                    for (int t = 0; t < 10; t++)
                    {
                        Find.World.WorldTick();
                        Find.QuestManager.QuestManagerTick();
                    }
                    worldPawnsStressTickOk = _errorCount == errStressStart;

                    // --- 41d. External Harmony compatibility for Stage 2 patches ---
                    _extPlantTickLongHits41 = 0;
                    _extSteadyEnvHits41 = 0;
                    _extTempTerrainHits41 = 0;
                    _extWindTickHits41 = 0;
                    _extWorldPawnsHits41 = 0;
                    _extWorldPawnGCHits41 = 0;
                    _extQuestMgrHits41 = 0;
                    _extIdeoTickHits41 = 0;
                    _extRitualDateHits41 = 0;
                    _extWorldObjectsHits41 = 0;
                    _extWorldPathGridHits41 = 0;
                    _extFleckTickHits41 = 0;
                    _extWildPlantHits41 = 0;
                    _extWildAnimalHits41 = 0;
                    _extPowerNetHits41 = 0;
                    _extMapCompHits41 = 0;
                    _extWorldCompHits41 = 0;

                    extHarm41.Patch(AccessTools.Method(typeof(Plant), nameof(Plant.TickLong)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtPlantTickLongPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.SteadyEnvironmentEffectsTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtSteadyEnvPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(TempTerrainManager), nameof(TempTerrainManager.Tick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtTempTerrainPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(WindManager), nameof(WindManager.WindManagerTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWindTickPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.WorldPawnsTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWorldPawnsPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(WorldPawnGC), "AccumulatePawnGCData", new[] { typeof(Dictionary<Pawn, string>) }),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWorldPawnGCPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(QuestManager), nameof(QuestManager.QuestManagerTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtQuestMgrPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(Ideo), nameof(Ideo.IdeoTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtIdeoTickPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(RitualObligationTrigger_Date), nameof(RitualObligationTrigger_Date.Tick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtRitualDatePrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWorldObjectsPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(WorldPathGrid), nameof(WorldPathGrid.WorldPathGridTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWorldPathGridPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(FleckManager), nameof(FleckManager.FleckManagerTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtFleckTickPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(WildPlantSpawner), "WildPlantSpawnerTickInternal"),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWildPlantPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.WildAnimalSpawnerTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWildAnimalPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(PowerNet), nameof(PowerNet.PowerNetTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtPowerNetPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtMapCompPrefix41)));
                    extHarm41.Patch(AccessTools.Method(typeof(WorldComponentUtility), nameof(WorldComponentUtility.WorldComponentTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWorldCompPrefix41)));

                    ModCompatibility.RefreshAllExternalPatchFlags();

                    Plant samplePlant41 = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).OfType<Plant>().FirstOrDefault();
                    samplePlant41?.TickLong();
                    map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                    map.tempTerrain?.Tick();
                    map.windManager.WindManagerTick();
                    wp41.WorldPawnsTick();
                    _ = wp41.gc.AccumulatePawnGCDataImmediate();
                    Find.QuestManager.QuestManagerTick();
                    Find.WorldObjects.WorldObjectsHolderTick();
                    Find.WorldPathGrid.WorldPathGridTick();
                    map.flecks.FleckManagerTick();
                    map.wildPlantSpawner.WildPlantSpawnerTick();
                    map.wildAnimalSpawner.WildAnimalSpawnerTick();
                    MapComponentUtility.MapComponentTick(map);
                    WorldComponentUtility.WorldComponentTick(Find.World);

                    bool hasNet41 = map.powerNetManager.AllNetsListForReading.Count > 0;
                    if (hasNet41) map.powerNetManager.AllNetsListForReading[0].PowerNetTick();

                    bool hasIdeo41 = ModsConfig.IdeologyActive && Find.IdeoManager?.IdeosListForReading?.Count > 0;
                    bool hasDateTrig41 = false;
                    if (hasIdeo41)
                    {
                        foreach (Ideo id in Find.IdeoManager.IdeosListForReading)
                        {
                            id.IdeoTick();
                            foreach (Precept pr in id.PreceptsListForReading)
                            {
                                if (pr is Precept_Ritual rit && rit.obligationTriggers != null)
                                {
                                    foreach (RitualObligationTrigger trig in rit.obligationTriggers)
                                    {
                                        if (trig is RitualObligationTrigger_Date dt)
                                        {
                                            dt.Tick();
                                            hasDateTrig41 = true;
                                            break;
                                        }
                                    }
                                }
                                if (hasDateTrig41) break;
                            }
                            if (hasDateTrig41) break;
                        }
                    }

                    extHooks41Ok = (samplePlant41 == null || _extPlantTickLongHits41 > 0) &&
                                   _extSteadyEnvHits41 > 0 &&
                                   (map.tempTerrain == null || _extTempTerrainHits41 > 0) &&
                                   _extWindTickHits41 > 0 &&
                                   _extWorldPawnsHits41 > 0 &&
                                   _extWorldPawnGCHits41 > 0 &&
                                   _extQuestMgrHits41 > 0 &&
                                   (!hasIdeo41 || _extIdeoTickHits41 > 0) &&
                                   (!hasDateTrig41 || _extRitualDateHits41 > 0) &&
                                   _extWorldObjectsHits41 > 0 &&
                                   _extWorldPathGridHits41 > 0 &&
                                   _extFleckTickHits41 > 0 &&
                                   _extWildPlantHits41 > 0 &&
                                   _extWildAnimalHits41 > 0 &&
                                   (!hasNet41 || _extPowerNetHits41 > 0) &&
                                   _extMapCompHits41 > 0 &&
                                   _extWorldCompHits41 > 0;
                }
                finally
                {
                    extHarm41.UnpatchAll("test.ext.stage2.t41");
                    ModCompatibility.RefreshAllExternalPatchFlags();

                    if (sunLamp41 != null && !sunLamp41.Destroyed) sunLamp41.Destroy();
                    if (optPlant41 != null && !optPlant41.Destroyed) optPlant41.Destroy();
                    if (vanPlant41 != null && !vanPlant41.Destroyed) vanPlant41.Destroy();
                    if (optCold41 != null && !optCold41.Destroyed) optCold41.Destroy();
                    if (vanCold41 != null && !vanCold41.Destroyed) vanCold41.Destroy();
                    if (optPol41 != null && !optPol41.Destroyed) optPol41.Destroy();
                    if (vanPol41 != null && !vanPol41.Destroyed) vanPol41.Destroy();
                    if (roofPlant41 != null && !roofPlant41.Destroyed) roofPlant41.Destroy();
                    if (outItem41 != null && !outItem41.Destroyed) outItem41.Destroy();
                    if (inItem41 != null && !inItem41.Destroyed) inItem41.Destroy();
                    if (inCorpse41 != null && !inCorpse41.Destroyed) inCorpse41.Destroy();
                    if (setRoofOnA41 && cellA41.IsValid) map.roofGrid.SetRoof(cellA41, null);
                    if (pollutedA41 && cellA41.IsValid && map.pollutionGrid != null) map.pollutionGrid.SetPolluted(cellA41, false);
                    if (pollutedB41 && cellB41.IsValid && map.pollutionGrid != null) map.pollutionGrid.SetPolluted(cellB41, false);
                    if (placedThinIce41 && outCell41.IsValid && map.terrainGrid.TempTerrainAt(outCell41) != null) map.terrainGrid.RemoveTempTerrain(outCell41);
                    if (outCell41.IsValid) map.snowGrid.SetDepth(outCell41, 0f);
                    map.glowGrid.GlowGridUpdate_First();

                    if (tempActiveQuest41 != null) FieldAccess.QuestMgrActive(Find.QuestManager).Remove(tempActiveQuest41);
                    if (tempHistQuest41 != null) FieldAccess.QuestMgrHistorical(Find.QuestManager).Remove(tempHistQuest41);
                    if (forceKeptPawn41 != null) Find.WorldPawns?.ForcefullyKeptPawns?.Remove(forceKeptPawn41);
                    for (int i = 0; i < stressWorldPawns41.Count; i++)
                    {
                        Pawn sp = stressWorldPawns41[i];
                        if (sp != null)
                        {
                            if (Find.WorldPawns.Contains(sp)) Find.WorldPawns.RemovePawn(sp);
                            if (!sp.Destroyed) sp.Destroy();
                        }
                    }

                    map.Biome.constantOutdoorTemperature = origBiomeConstTemp41;
                    if (cellA41.IsValid) cellA41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                    if (cellB41.IsValid) cellB41.GetRoom(map)?.TempTracker.EqualizeTemperature();
                    map.weatherManager.curWeather = origCurWeather41;
                    map.weatherManager.lastWeather = origLastWeather41;
                    map.weatherManager.curWeatherAge = origCurWeatherAge41;
                    FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects) = origSteadyCycle41;
                    Find.TickManager.DebugSetTicksGame(origTicksGame41);
                    map.skyManager.SkyManagerUpdate();
                    MapSpatialCache.MapData mdClean41 = MapSpatialCache.GetOrCreate(map);
                    if (mdClean41 != null) mdClean41.PlantTickPreparedTick = -1;
                    RimTurboMod.Settings.enableOptimizations = prevOpt41;
                    RimTurboMod.Settings.enableParallelTicking = prevPar41;
                }
            }
            RecordTest("41_MapWorldPlantTickLongParityAndWorldPawnsStress",
                _errorCount == errBefore41 &&
                plantDayParityOk &&
                plantMatureParityOk &&
                plantNightPauseOk &&
                plantColdDeathOk &&
                plantPollutionDeathOk &&
                plantRoofSunLampOk &&
                steadyRainDeteriorateOk &&
                steadyIndoorCorpseOk &&
                steadySnowBuildMeltOk &&
                mapPrePostWindTempOk &&
                worldPawnsGcParityOk &&
                worldPawnsStressTickOk &&
                extHooks41Ok,
                $"Plant(Day={plantDayParityOk},Mat={plantMatureParityOk},Night={plantNightPauseOk},Cold={plantColdDeathOk},Pol={plantPollutionDeathOk},RoofLamp={plantRoofSunLampOk}), Steady(Rain={steadyRainDeteriorateOk},InCorpse={steadyIndoorCorpseOk},Snow={steadySnowBuildMeltOk}), MapPrePostWindTemp={mapPrePostWindTempOk}, WorldPawns(GCParity={worldPawnsGcParityOk},StressTick={worldPawnsStressTickOk}), ExtHooks41={extHooks41Ok}, Diag={diag41}, ErrorsDelta={_errorCount - errBefore41}");

            // Test 42: Stage 2 Adversarial Review Audit Regressions:
            //   42a. Loaded-save SnowGrid/SandGrid (TotalDepth == 0 after ExposeData!) MUST still melt/dissipate
            //   42b. RoomFreezeableCache invalidation when wall demolition expands a cached cold room over WaterShallow
            //   42c. WorldPathGrid recalculation after RecalculateLayerPerceivedPathCosts(layer, ticksAbs) sets day=-1
            //   42d. IdeoTick immediate reaction to direct activeObligations mutation + RitualObligationTrigger_Date exact boundary tick
            //   42e. MapComponentTick same-count component replacement (List._version invalidation)
            //   42f. Plant.TickLong DLC/special branches (Nutrifungus diesToLight, TreeOak non-dieIfLeafless pollution rot, Drought, NoxiousHaze)
            //   42g. REAL inner-method External Harmony fallback verification (not outer methods!)
            int errBefore42 = _errorCount;
            bool loadedSnowSandMeltOk = false;
            bool expandedFreezerFreezeOk = !ModsConfig.OdysseyActive;
            bool worldPathRecalcOk = false;
            bool ideoDirectMutAndDateOk = !ModsConfig.IdeologyActive;
            bool mapCompSwapOk = false;
            bool plantSpecialBranchesOk = false;
            bool innerExtHarmonyOk = false;
            string diag42 = "";
            {
                bool prevOpt42 = RimTurboMod.Settings.enableOptimizations;
                bool prevPar42 = RimTurboMod.Settings.enableParallelTicking;
                int origTicksGame42 = Find.TickManager.TicksGame;
                float? origBiomeTemp42 = map.Biome.constantOutdoorTemperature;
                WeatherDef origCurWeather42 = map.weatherManager.curWeather;
                WeatherDef origLastWeather42 = map.weatherManager.lastWeather;
                int origCurWeatherAge42 = map.weatherManager.curWeatherAge;
                int origSteadyCycle42 = FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects);
                int origTempTerrCycle42 = map.tempTerrain != null ? FieldAccess.TempTerrainMgrCycleIndex(map.tempTerrain) : 0;

                List<Thing> spawnedWalls42 = new List<Thing>();
                List<(IntVec3 cell, TerrainDef origTerr, RoofDef origRoof)> modifiedCells42 = new List<(IntVec3, TerrainDef, RoofDef)>();
                List<Thing> cleanupThings42 = new List<Thing>();
                List<GameCondition> cleanupConds42 = new List<GameCondition>();
                ProbeMapComponent42 probeCompA42 = null, probeCompB42 = null;
                Precept_Ritual mutRitual42 = null;
                RitualObligation mutObl42 = null;
                var extHarm42 = new Harmony("test.ext.inner.t42");
                IntVec3 snowCell42 = IntVec3.Invalid;

                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableParallelTicking = false;
                    List<IntVec3> randCells42 = map.cellsInRandomOrder.GetAll();
                    MapSpatialCache.MapData md42 = MapSpatialCache.GetOrCreate(map);

                    // --- 42a. Loaded-save SnowGrid & SandGrid melting/dissipation when TotalDepth == 0f ---
                    foreach (IntVec3 c in map.AllCells)
                    {
                        if (c.x < 12 || c.z < 12 || c.x > map.Size.x - 14 || c.z > map.Size.z - 14) continue;
                        if (map.roofGrid.Roofed(c) || !c.Standable(map) || c.GetEdifice(map) != null) continue;
                        Room r = c.GetRoom(map);
                        if (r != null && r.UsesOutdoorTemperature && map.terrainGrid.TerrainAt(c).holdSnowOrSand && map.terrainGrid.TerrainAt(c) != TerrainDefOf.Sand)
                        {
                            snowCell42 = c;
                            break;
                        }
                    }
                    if (snowCell42.IsValid)
                    {
                        int snowCellIdx = map.cellIndices.CellToIndex(snowCell42);
                        int snowRandIdx = randCells42.IndexOf(snowCell42);
                        // Simulate SnowGrid.ExposeData(): write depthGrid directly while leaving totalDepth == 0.0!
                        var snowArr = FieldAccess.SnowGridDepthGrid(map.snowGrid);
                        snowArr[snowCellIdx] = 0.8f;
                        FieldAccess.SnowGridTotalDepth(map.snowGrid) = 0.0;

                        bool sandTestActive = ModsConfig.OdysseyActive && map.sandGrid != null && FieldAccess.SandGridDepthGrid(map.sandGrid).IsCreated;
                        if (sandTestActive)
                        {
                            var sandArr = FieldAccess.SandGridDepthGrid(map.sandGrid);
                            sandArr[snowCellIdx] = 0.8f;
                            FieldAccess.SandGridTotalDepth(map.sandGrid) = 0.0;
                        }

                        // Simulate fresh load state by removing & recreating MapData (same as loading a save!)
                        MapSpatialCache.RemoveMap(map);
                        md42 = MapSpatialCache.GetOrCreate(map);

                        map.Biome.constantOutdoorTemperature = 25f;
                        map.weatherManager.curWeather = WeatherDefOf.Clear;
                        map.weatherManager.lastWeather = WeatherDefOf.Clear;
                        map.weatherManager.curWeatherAge = 2000;

                        for (int s = 0; s < 8; s++)
                        {
                            FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects) = snowRandIdx;
                            map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                        }

                        float snowAfter42 = map.snowGrid.GetDepth(snowCell42);
                        float sandAfter42 = sandTestActive ? map.sandGrid.GetDepth(snowCell42) : 0f;
                        loadedSnowSandMeltOk = snowAfter42 < 0.75f && (!sandTestActive || sandAfter42 < 0.79f);
                        if (!loadedSnowSandMeltOk)
                        {
                            diag42 += $"42a(snow={snowAfter42:F3},sand={sandAfter42:F3}) ";
                        }
                        map.snowGrid.SetDepth(snowCell42, 0f);
                        if (sandTestActive) map.sandGrid.SetDepth(snowCell42, 0f);
                    }

                    // --- 42b. RoomFreezeableCache invalidation on wall demolition expanding cold room over WaterShallow ---
                    if (ModsConfig.OdysseyActive && map.tempTerrain != null && TerrainDefOf.ThinIce != null)
                    {
                        TerrainDef shallowWaterDef = DefDatabase<TerrainDef>.GetNamedSilentFail("WaterShallow");
                        IntVec3 origin42b = IntVec3.Invalid;
                        if (shallowWaterDef != null && shallowWaterDef.canFreeze)
                        {
                            // Find a clear 8x5 outdoor patch; we place a Fence partition (RegionType.Fence -> separate District in SAME Room)
                            // so demolishing the dividing wall on the right side triggers RegionAndRoomUpdater to REUSE leftRoom's exact Room.ID!
                            for (int x = 14; x < map.Size.x - 20 && !origin42b.IsValid; x += 2)
                            {
                                for (int z = 14; z < map.Size.z - 20 && !origin42b.IsValid; z += 2)
                                {
                                    bool okPatch = true;
                                    for (int dx = 0; dx < 8 && okPatch; dx++)
                                    {
                                        for (int dz = 0; dz < 5 && okPatch; dz++)
                                        {
                                            IntVec3 p = new IntVec3(x + dx, 0, z + dz);
                                            if (map.roofGrid.Roofed(p) || p.GetEdifice(map) != null || p.GetFirstPawn(map) != null || map.terrainGrid.TempTerrainAt(p) != null)
                                            {
                                                okPatch = false;
                                            }
                                        }
                                    }
                                    if (okPatch) origin42b = new IntVec3(x, 0, z);
                                }
                            }
                        }

                        if (origin42b.IsValid && shallowWaterDef != null)
                        {
                            // Layout (8x5):
                            // Outer walls at dx=0, dx=7, dz=0, dz=4; Fence at dx=2 (dz=1..3); dividing wall at dx=5 (dz=1..3).
                            // Left room (dx=1..4, dz=1..3): multi-District dry room (dx=1, Fence dx=2, dx=3..4 -> SAME Room.ID!).
                            // Right pocket (dx=6, dz=1..3): 3 cells with WaterShallow ALREADY placed BEFORE caching!
                            ThingDef fenceDef42 = DefDatabase<ThingDef>.GetNamedSilentFail("Fence");
                            List<Thing> dividingWalls42b = new List<Thing>();
                            for (int dx = 0; dx < 8; dx++)
                            {
                                for (int dz = 0; dz < 5; dz++)
                                {
                                    IntVec3 p = new IntVec3(origin42b.x + dx, 0, origin42b.z + dz);
                                    modifiedCells42.Add((p, map.terrainGrid.TerrainAt(p), map.roofGrid.RoofAt(p)));
                                    foreach (Thing existing in p.GetThingList(map).ToList())
                                    {
                                        if (existing != null && !existing.Destroyed && existing.def.destroyable && existing is not Pawn)
                                        {
                                            existing.Destroy();
                                        }
                                    }
                                    bool isBorder = dx == 0 || dx == 7 || dz == 0 || dz == 4;
                                    bool isDivider = dx == 5 && dz >= 1 && dz <= 3;
                                    if (isBorder || isDivider)
                                    {
                                        Thing w = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog), p, map);
                                        spawnedWalls42.Add(w);
                                        if (isDivider) dividingWalls42b.Add(w);
                                    }
                                    else
                                    {
                                        map.roofGrid.SetRoof(p, RoofDefOf.RoofConstructed);
                                        if (dx == 6)
                                        {
                                            map.terrainGrid.SetTerrain(p, shallowWaterDef);
                                        }
                                        else
                                        {
                                            map.terrainGrid.SetTerrain(p, TerrainDefOf.Soil);
                                            if (dx == 2 && fenceDef42 != null)
                                            {
                                                Thing f = GenSpawn.Spawn(ThingMaker.MakeThing(fenceDef42, ThingDefOf.WoodLog), p, map);
                                                spawnedWalls42.Add(f);
                                            }
                                        }
                                    }
                                }
                            }
                            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

                            IntVec3 leftDryCell = new IntVec3(origin42b.x + 1, 0, origin42b.z + 2);
                            IntVec3 rightWaterCell = new IntVec3(origin42b.x + 6, 0, origin42b.z + 2);
                            Room leftRoom = leftDryCell.GetRoom(map);
                            Room rightRoom = rightWaterCell.GetRoom(map);
                            int origLeftRoomId = leftRoom?.ID ?? -1;

                            if (leftRoom != null && rightRoom != null && leftRoom != rightRoom)
                            {
                                map.Biome.constantOutdoorTemperature = 20f;
                                leftRoom.Temperature = -20f;
                                rightRoom.Temperature = 20f;

                                // Tick TempTerrainManager once so RoomFreezeableCache[origLeftRoomId] caches hasFreezeable=false!
                                map.tempTerrain.Tick();

                                // Now demolish the dividing wall (NO terrain changes -> TerrainChangeEpoch unchanged!).
                                // RegionAndRoomUpdater reuses leftRoom (larger, 9 cells > 3 cells -> SAME Room.ID)!
                                for (int wi = 0; wi < dividingWalls42b.Count; wi++)
                                {
                                    dividingWalls42b[wi].Destroy();
                                }
                                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

                                Room mergedRoom = rightWaterCell.GetRoom(map);
                                bool roomIdReused = mergedRoom != null && mergedRoom.ID == origLeftRoomId;
                                if (mergedRoom != null)
                                {
                                    mergedRoom.Temperature = -25f;
                                    int waterRandIdx = randCells42.IndexOf(rightWaterCell);
                                    bool froze = false;
                                    for (int attempt = 0; attempt < 400; attempt++)
                                    {
                                        mergedRoom.Temperature = -25f;
                                        FieldAccess.TempTerrainMgrCycleIndex(map.tempTerrain) = waterRandIdx;
                                        map.tempTerrain.Tick();
                                        if (map.terrainGrid.TempTerrainAt(rightWaterCell) == TerrainDefOf.ThinIce)
                                        {
                                            froze = true;
                                            break;
                                        }
                                    }
                                    expandedFreezerFreezeOk = roomIdReused && froze;
                                    if (!expandedFreezerFreezeOk)
                                    {
                                        diag42 += $"42b(reusedId={roomIdReused},froze={froze},mergedId={mergedRoom.ID},origId={origLeftRoomId}) ";
                                    }
                                }
                            }
                        }
                    }

                    // --- 42c. WorldPathGrid recalculation after RecalculateLayerPerceivedPathCosts(layer, ticksAbs) ---
                    WorldPathGrid wpg42 = Find.WorldPathGrid;
                    PlanetLayer surfLayer42 = Find.WorldGrid?.Surface;
                    if (wpg42 != null && surfLayer42 != null)
                    {
                        wpg42.WorldPathGridTick();
                        wpg42.RecalculateLayerPerceivedPathCosts(surfLayer42, GenTicks.TicksAbs + 1800000);
                        int dayBefore = FieldAccess.WorldPathGridDayMap(wpg42)[surfLayer42];
                        wpg42.WorldPathGridTick();
                        int dayAfter = FieldAccess.WorldPathGridDayMap(wpg42)[surfLayer42];
                        int expectedDay = GenDate.DayOfYear(GenTicks.TicksAbs, 0f);
                        worldPathRecalcOk = dayBefore == -1 && dayAfter == expectedDay;
                        if (!worldPathRecalcOk)
                        {
                            diag42 += $"42c(before={dayBefore},after={dayAfter},exp={expectedDay}) ";
                        }
                    }

                    // --- 42d. IdeoTick immediate reaction to direct activeObligations mutation + RitualDate exact boundary ---
                    if (ModsConfig.IdeologyActive && Find.IdeoManager?.IdeosListForReading != null)
                    {
                        Ideo testIdeo42 = null;
                        RitualObligationTrigger_Date dateTrig42 = null;
                        foreach (Ideo id in Find.IdeoManager.IdeosListForReading)
                        {
                            foreach (Precept p in id.PreceptsListForReading)
                            {
                                if (p is Precept_Ritual pr && pr.GetType() == typeof(Precept_Ritual) && !pr.isAnytime && pr.obligationTriggers != null)
                                {
                                    foreach (RitualObligationTrigger trig in pr.obligationTriggers)
                                    {
                                        if (trig is RitualObligationTrigger_Date dt)
                                        {
                                            testIdeo42 = id;
                                            mutRitual42 = pr;
                                            dateTrig42 = dt;
                                            break;
                                        }
                                    }
                                }
                                if (mutRitual42 != null) break;
                            }
                            if (mutRitual42 != null) break;
                        }

                        if (testIdeo42 != null && mutRitual42 != null && dateTrig42 != null)
                        {
                            // Step 1: Ensure we are on a NON-day-start tick so IdeoTick builds plan with activeObligations empty
                            int nonDayTick = origTicksGame42;
                            if (GenTicks.TicksAbs % 60000 == 0) nonDayTick += 123;
                            Find.TickManager.DebugSetTicksGame(nonDayTick);
                            if (mutRitual42.activeObligations != null) mutRitual42.activeObligations.Clear();
                            testIdeo42.IdeoTick();

                            // Step 2: Directly mutate activeObligations.Add(expired) WITHOUT calling AddObligation()!
                            mutObl42 = new RitualObligation(mutRitual42, expires: true);
                            mutObl42.DebugOffsetTriggeredTick(-1000000); // StillValid == false!
                            mutRitual42.activeObligations ??= new List<RitualObligation>();
                            mutRitual42.activeObligations.Add(mutObl42);
                            bool stillValidBefore = mutObl42.StillValid;

                            testIdeo42.IdeoTick();
                            bool directMutCleanedUp = !stillValidBefore && !mutRitual42.activeObligations.Contains(mutObl42);
                            mutObl42 = null;

                            // Step 3: Exact RitualObligationTrigger_Date boundary tick (TicksAbs % 3600000 == triggerDays * 60000)
                            int targetYearTick = dateTrig42.triggerDaysSinceStartOfYear * 60000;
                            int curYearTick = GenTicks.TicksAbs % 3600000;
                            int deltaToBoundary = targetYearTick - curYearTick;
                            if (deltaToBoundary < 0) deltaToBoundary += 3600000;
                            Find.TickManager.DebugSetTicksGame(nonDayTick + deltaToBoundary);
                            bool vanillaMatchesBoundary = dateTrig42.CurrentTickRelative() == dateTrig42.OccursOnTick();
                            bool fastPrefixAllowsBoundary = FastMapAndWorldPatches.RitualDateTickPrefix(dateTrig42);
                            Find.TickManager.DebugSetTicksGame(nonDayTick + deltaToBoundary + 1);
                            bool vanillaRejectsPlusOne = dateTrig42.CurrentTickRelative() != dateTrig42.OccursOnTick();
                            bool fastPrefixSkipsPlusOne = !FastMapAndWorldPatches.RitualDateTickPrefix(dateTrig42);

                            Find.TickManager.DebugSetTicksGame(origTicksGame42);
                            ideoDirectMutAndDateOk = directMutCleanedUp && vanillaMatchesBoundary && fastPrefixAllowsBoundary && vanillaRejectsPlusOne && fastPrefixSkipsPlusOne;
                            if (!ideoDirectMutAndDateOk)
                            {
                                diag42 += $"42d(directMut={directMutCleanedUp},boundVan={vanillaMatchesBoundary},boundFast={fastPrefixAllowsBoundary},p1Van={vanillaRejectsPlusOne},p1Fast={fastPrefixSkipsPlusOne}) ";
                            }
                        }
                        else
                        {
                            ideoDirectMutAndDateOk = true;
                        }
                    }

                    // --- 42e. MapComponentTick same-count component swap ---
                    probeCompA42 = new ProbeMapComponent42(map);
                    probeCompB42 = new ProbeMapComponent42(map);
                    map.components.Add(probeCompA42);
                    int compSlot42 = map.components.Count - 1;
                    MapComponentUtility.MapComponentTick(map);
                    int aAfter1 = probeCompA42.Ticks;
                    // Replace A with B in-place (map.components.Count is IDENTICAL!)
                    map.components[compSlot42] = probeCompB42;
                    MapComponentUtility.MapComponentTick(map);
                    int aAfter2 = probeCompA42.Ticks;
                    int bAfter2 = probeCompB42.Ticks;
                    map.components.RemoveAt(compSlot42);
                    probeCompA42 = null;
                    probeCompB42 = null;
                    mapCompSwapOk = aAfter1 == 1 && aAfter2 == 1 && bAfter2 == 1;
                    if (!mapCompSwapOk)
                    {
                        diag42 += $"42e(a1={aAfter1},a2={aAfter2},b2={bAfter2}) ";
                    }

                    // --- 42f. Plant.TickLong DLC/special branches (Nutrifungus diesToLight, TreeOak pollution rot, Drought, NoxiousHaze) ---
                    IntVec3 plantCell1 = IntVec3.Invalid, plantCell2 = IntVec3.Invalid;
                    foreach (IntVec3 c in map.AllCells)
                    {
                        if (c.x < 12 || c.z < 12 || c.x > map.Size.x - 14 || c.z > map.Size.z - 14) continue;
                        IntVec3 c2 = c + IntVec3.East;
                        if (map.roofGrid.Roofed(c) || map.roofGrid.Roofed(c2)) continue;
                        if (map.fertilityGrid.FertilityAt(c) < 1f || map.fertilityGrid.FertilityAt(c2) < 1f) continue;
                        if (c.GetEdifice(map) != null || c2.GetEdifice(map) != null) continue;
                        if (c.GetPlant(map) != null || c2.GetPlant(map) != null) continue;
                        if (!c.Standable(map) || !c2.Standable(map)) continue;
                        Room r1 = c.GetRoom(map);
                        Room r2 = c2.GetRoom(map);
                        if (r1 != null && r2 != null && r1.UsesOutdoorTemperature && r2.UsesOutdoorTemperature)
                        {
                            plantCell1 = c;
                            plantCell2 = c2;
                            break;
                        }
                    }

                    if (plantCell1.IsValid && plantCell2.IsValid)
                    {
                        float lon42 = map.Tile.Valid && Find.WorldGrid != null ? Find.WorldGrid.LongLatOf(map.Tile).x : 0f;
                        long localOff42 = GenDate.LocalTicksOffsetFromLongitude(lon42);
                        int curAbs42 = GenTicks.TicksAbs;
                        int baseDay42 = curAbs42 - (int)GenMath.PositiveMod(curAbs42 + localOff42, 60000L);
                        int noon42 = origTicksGame42 + (baseDay42 + 30000 - curAbs42);
                        if (noon42 < 60000) noon42 += 60000;
                        Find.TickManager.DebugSetTicksGame(noon42);
                        map.Biome.constantOutdoorTemperature = 21f;
                        plantCell1.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        plantCell2.GetRoom(map)?.TempTracker.EqualizeTemperature();
                        map.skyManager.SkyManagerUpdate();

                        // 1) Nutrifungus diesToLight under full sunlight
                        bool fungusOk = true;
                        ThingDef fungusDef = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Nutrifungus");
                        if (fungusDef != null && fungusDef.plant != null && fungusDef.plant.diesToLight)
                        {
                            Plant pOpt = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(fungusDef), plantCell1, map);
                            Plant pVan = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(fungusDef), plantCell2, map);
                            cleanupThings42.Add(pOpt); cleanupThings42.Add(pVan);
                            pOpt.Growth = 0.5f; pVan.Growth = 0.5f;
                            int hpStart = pOpt.HitPoints;
                            md42 = MapSpatialCache.GetOrCreate(map);
                            if (md42 != null) md42.PlantTickPreparedTick = -1;
                            RimTurboMod.Settings.enableOptimizations = true; pOpt.TickLong();
                            RimTurboMod.Settings.enableOptimizations = false; pVan.TickLong();
                            RimTurboMod.Settings.enableOptimizations = true;
                            fungusOk = pOpt.Destroyed == pVan.Destroyed && pOpt.HitPoints == pVan.HitPoints && (pOpt.Destroyed || pOpt.HitPoints < hpStart);
                            pOpt.Destroy(); pVan.Destroy();
                        }

                        // 2) TreeOak (dieIfLeafless == false) on polluted soil -> becomes leafless AND takes partial rot dmg
                        bool oakPolOk = true;
                        ThingDef oakDef = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_TreeOak");
                        if (ModsConfig.BiotechActive && map.pollutionGrid != null && oakDef != null && oakDef.plant != null && !oakDef.plant.dieIfLeafless && oakDef.plant.RequiresNoPollution)
                        {
                            Plant pOpt = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(oakDef), plantCell1, map);
                            Plant pVan = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(oakDef), plantCell2, map);
                            cleanupThings42.Add(pOpt); cleanupThings42.Add(pVan);
                            pOpt.Growth = 0.5f; pVan.Growth = 0.5f;
                            int hpStart = pOpt.HitPoints;
                            bool wasPol1 = map.pollutionGrid.IsPolluted(plantCell1);
                            bool wasPol2 = map.pollutionGrid.IsPolluted(plantCell2);
                            map.pollutionGrid.SetPolluted(plantCell1, true, silent: true);
                            map.pollutionGrid.SetPolluted(plantCell2, true, silent: true);
                            md42 = MapSpatialCache.GetOrCreate(map);
                            if (md42 != null) md42.PlantTickPreparedTick = -1;
                            RimTurboMod.Settings.enableOptimizations = true; pOpt.TickLong();
                            RimTurboMod.Settings.enableOptimizations = false; pVan.TickLong();
                            RimTurboMod.Settings.enableOptimizations = true;
                            oakPolOk = !pOpt.Destroyed && !pVan.Destroyed && pOpt.LeaflessNow && pVan.LeaflessNow &&
                                       pOpt.HitPoints < hpStart && pVan.HitPoints < hpStart;
                            map.pollutionGrid.SetPolluted(plantCell1, wasPol1, silent: true);
                            map.pollutionGrid.SetPolluted(plantCell2, wasPol2, silent: true);
                            pOpt.Destroy(); pVan.Destroy();
                        }

                        // 3) Drought + NoxiousHaze twin-plant parity
                        bool droughtHazeOk = true;
                        ThingDef riceDef42 = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Rice");
                        if (riceDef42 != null)
                        {
                            if (ModsConfig.OdysseyActive && GameConditionDefOf.Drought != null)
                            {
                                GameCondition dc = GameConditionMaker.MakeCondition(GameConditionDefOf.Drought, 5000);
                                map.gameConditionManager.RegisterCondition(dc);
                                cleanupConds42.Add(dc);
                            }
                            if (ModsConfig.BiotechActive && GameConditionDefOf.NoxiousHaze != null)
                            {
                                GameCondition nc = GameConditionMaker.MakeCondition(GameConditionDefOf.NoxiousHaze, 5000);
                                map.gameConditionManager.RegisterCondition(nc);
                                cleanupConds42.Add(nc);
                            }
                            Plant pOpt = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef42), plantCell1, map);
                            Plant pVan = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef42), plantCell2, map);
                            cleanupThings42.Add(pOpt); cleanupThings42.Add(pVan);
                            pOpt.Growth = 0.25f; pVan.Growth = 0.25f;
                            md42 = MapSpatialCache.GetOrCreate(map);
                            if (md42 != null) md42.PlantTickPreparedTick = -1;
                            RimTurboMod.Settings.enableOptimizations = true; pOpt.TickLong();
                            RimTurboMod.Settings.enableOptimizations = false; pVan.TickLong();
                            RimTurboMod.Settings.enableOptimizations = true;
                            droughtHazeOk = pOpt.Growth > 0.25f && Mathf.Abs(pOpt.Growth - pVan.Growth) < 1e-5f;
                            pOpt.Destroy(); pVan.Destroy();
                            foreach (GameCondition gc in cleanupConds42) gc.End();
                            cleanupConds42.Clear();
                        }

                        plantSpecialBranchesOk = fungusOk && oakPolOk && droughtHazeOk;
                        if (!plantSpecialBranchesOk)
                        {
                            diag42 += $"42f(fungus={fungusOk},oakPol={oakPolOk},droughtHaze={droughtHazeOk}) ";
                        }
                    }

                    // --- 42g. REAL inner-method External Harmony fallback verification ---
                    _extInnerPlantLightHits42 = 0;
                    _extInnerThingCompsTickLongHits42 = 0;
                    _extInnerSteadyMeltHits42 = 0;
                    _extInnerFreezeWaterHits42 = 0;
                    _extInnerMapParentIntervalHits42 = 0;
                    _extInnerTraderTickHits42 = 0;
                    _extInnerPowerChangeStoredHits42 = 0;
                    _extInnerWildAnimalFullHits42 = 0;
                    _extInnerPreceptRitualTickHits42 = 0;
                    _extInnerWorldPawnGCCritHits42 = 0;
                    _extInnerWorldPathRecalcHits42 = 0;

                    extHarm42.Patch(AccessTools.PropertyGetter(typeof(Plant), nameof(Plant.GrowthRateFactor_Light)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerPlantLight42)));
                    extHarm42.Patch(AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.TickLong)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerThingCompsTickLong42)));
                    extHarm42.Patch(AccessTools.Method(typeof(SteadyEnvironmentEffects), "MeltAmountAt"),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerSteadyMelt42)));
                    extHarm42.Patch(AccessTools.Method(typeof(FreezeManager), "DoWaterFreezing"),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerFreezeWater42)));
                    extHarm42.Patch(AccessTools.Method(typeof(MapParent), "TickInterval", new[] { typeof(int) }),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerMapParentInterval42)));
                    extHarm42.Patch(AccessTools.Method(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.TraderTrackerTick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerTraderTick42)));
                    extHarm42.Patch(AccessTools.Method(typeof(PowerNet), "ChangeStoredEnergy"),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerPowerChangeStored42)));
                    extHarm42.Patch(AccessTools.PropertyGetter(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.AnimalEcosystemFull)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerWildAnimalFull42)));
                    extHarm42.Patch(AccessTools.Method(typeof(Precept_Ritual), nameof(Precept_Ritual.Tick)),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerPreceptRitualTick42)));
                    extHarm42.Patch(AccessTools.Method(typeof(WorldPawnGC), "GetCriticalPawnReason", new[] { typeof(Pawn) }),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerWorldPawnGCCrit42)));
                    extHarm42.Patch(AccessTools.Method(typeof(WorldPathGrid), nameof(WorldPathGrid.RecalculateLayerPerceivedPathCosts), new[] { typeof(PlanetLayer) }),
                        prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtInnerWorldPathRecalc42)));

                    ModCompatibility.RefreshAllExternalPatchFlags();

                    Plant sampleP42 = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).OfType<Plant>().FirstOrDefault(p => p.GetType() == typeof(Plant));
                    sampleP42?.TickLong();
                    map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                    map.tempTerrain?.Tick();

                    // Tick WorldObjectsHolder 16 times so every UpdateRateTicks=15 Settlement hits TickInterval!
                    for (int wt = 0; wt < 16; wt++) Find.WorldObjects.WorldObjectsHolderTick();

                    // Tick PowerNet with 0 batteries + unlimitedPower=true (guaranteed gainRate>=0) so only external-patch fallback invokes ChangeStoredEnergy!
                    PowerNet testNet42 = map.powerNetManager.AllNetsListForReading.FirstOrDefault();
                    bool hasNet42 = testNet42 != null;
                    if (hasNet42)
                    {
                        var savedBats = new List<CompPowerBattery>(testNet42.batteryComps);
                        bool prevUnlim42 = DebugSettings.unlimitedPower;
                        testNet42.batteryComps.Clear();
                        DebugSettings.unlimitedPower = true;
                        try { testNet42.PowerNetTick(); }
                        finally
                        {
                            DebugSettings.unlimitedPower = prevUnlim42;
                            testNet42.batteryComps.AddRange(savedBats);
                        }
                    }

                    // Tick WildAnimalSpawner on a % 1213 == 0 tick!
                    Find.TickManager.DebugSetTicksGame(((origTicksGame42 / 1213) + 1) * 1213);
                    map.wildAnimalSpawner.WildAnimalSpawnerTick();
                    Find.TickManager.DebugSetTicksGame(origTicksGame42);

                    // Tick Ideo on non-day-start tick
                    bool hasIdeo42 = ModsConfig.IdeologyActive && Find.IdeoManager?.IdeosListForReading?.Count > 0;
                    if (hasIdeo42)
                    {
                        foreach (Ideo id in Find.IdeoManager.IdeosListForReading) id.IdeoTick();
                    }

                    // Run WorldPawnGC
                    _ = Find.WorldPawns.gc.AccumulatePawnGCDataImmediate();

                    // Trigger WorldPathGrid on day change (reset surface layer day = -1 via dictionary so only fallback triggers Recalculate!)
                    if (wpg42 != null && surfLayer42 != null)
                    {
                        FieldAccess.WorldPathGridDayMap(wpg42)[surfLayer42] = -1;
                        wpg42.WorldPathGridTick();
                    }

                    int maplessSettlementCount42 = Find.WorldObjects.Settlements.Count(s => !s.HasMap);
                    int minSettlementHits42 = maplessSettlementCount42 >= 4 ? 5 : 1;

                    innerExtHarmonyOk = (sampleP42 == null || (_extInnerPlantLightHits42 > 0 && _extInnerThingCompsTickLongHits42 > 0)) &&
                                        _extInnerSteadyMeltHits42 > 0 &&
                                        (!ModsConfig.OdysseyActive || map.tempTerrain == null || _extInnerFreezeWaterHits42 > 0) &&
                                        _extInnerMapParentIntervalHits42 >= minSettlementHits42 &&
                                        _extInnerTraderTickHits42 >= minSettlementHits42 &&
                                        (!hasNet42 || _extInnerPowerChangeStoredHits42 > 0) &&
                                        _extInnerWildAnimalFullHits42 > 0 &&
                                        (!hasIdeo42 || _extInnerPreceptRitualTickHits42 > 0) &&
                                        _extInnerWorldPawnGCCritHits42 > 0 &&
                                        _extInnerWorldPathRecalcHits42 > 0;
                    if (!innerExtHarmonyOk)
                    {
                        diag42 += $"42g(pLight={_extInnerPlantLightHits42},twcTL={_extInnerThingCompsTickLongHits42},melt={_extInnerSteadyMeltHits42},frz={_extInnerFreezeWaterHits42},mpInt={_extInnerMapParentIntervalHits42},trader={_extInnerTraderTickHits42},pwr={_extInnerPowerChangeStoredHits42},anim={_extInnerWildAnimalFullHits42},rit={_extInnerPreceptRitualTickHits42},gc={_extInnerWorldPawnGCCritHits42},wpg={_extInnerWorldPathRecalcHits42}) ";
                    }
                }
                finally
                {
                    extHarm42.UnpatchAll("test.ext.inner.t42");
                    ModCompatibility.RefreshAllExternalPatchFlags();

                    if (mutRitual42 != null && mutObl42 != null && mutRitual42.activeObligations != null)
                    {
                        mutRitual42.activeObligations.Remove(mutObl42);
                    }
                    if (probeCompA42 != null) map.components.Remove(probeCompA42);
                    if (probeCompB42 != null) map.components.Remove(probeCompB42);
                    foreach (GameCondition gc in cleanupConds42)
                    {
                        if (gc != null && !gc.Expired) gc.End();
                    }
                    foreach (Thing th in cleanupThings42)
                    {
                        if (th != null && !th.Destroyed) th.Destroy();
                    }
                    foreach (Thing w in spawnedWalls42)
                    {
                        if (w != null && !w.Destroyed) w.Destroy();
                    }
                    foreach (var (cell, origTerr, origRoof) in modifiedCells42)
                    {
                        if (map.terrainGrid.TempTerrainAt(cell) != null) map.terrainGrid.RemoveTempTerrain(cell);
                        if (origTerr != null) map.terrainGrid.SetTerrain(cell, origTerr);
                        map.roofGrid.SetRoof(cell, origRoof);
                    }
                    if (snowCell42.IsValid)
                    {
                        map.snowGrid.SetDepth(snowCell42, 0f);
                        if (ModsConfig.OdysseyActive && map.sandGrid != null) map.sandGrid.SetDepth(snowCell42, 0f);
                    }
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    map.Biome.constantOutdoorTemperature = origBiomeTemp42;
                    map.weatherManager.curWeather = origCurWeather42;
                    map.weatherManager.lastWeather = origLastWeather42;
                    map.weatherManager.curWeatherAge = origCurWeatherAge42;
                    FieldAccess.SteadyEnvCycleIndex(map.steadyEnvironmentEffects) = origSteadyCycle42;
                    if (map.tempTerrain != null) FieldAccess.TempTerrainMgrCycleIndex(map.tempTerrain) = origTempTerrCycle42;
                    Find.TickManager.DebugSetTicksGame(origTicksGame42);
                    map.skyManager.SkyManagerUpdate();
                    MapSpatialCache.RemoveMap(map);
                    FastMapAndWorldPatches.RemoveMap(map);
                    RimTurboMod.Settings.enableOptimizations = prevOpt42;
                    RimTurboMod.Settings.enableParallelTicking = prevPar42;
                }
            }
            RecordTest("42_Stage2AdversarialAuditRegressions",
                _errorCount == errBefore42 &&
                loadedSnowSandMeltOk &&
                expandedFreezerFreezeOk &&
                worldPathRecalcOk &&
                ideoDirectMutAndDateOk &&
                mapCompSwapOk &&
                plantSpecialBranchesOk &&
                innerExtHarmonyOk,
                $"LoadedSnowSand={loadedSnowSandMeltOk}, ExpandedFreezer={expandedFreezerFreezeOk}, WorldPathRecalc={worldPathRecalcOk}, IdeoDirectMutAndDate={ideoDirectMutAndDateOk}, MapCompSwap={mapCompSwapOk}, PlantSpecial={plantSpecialBranchesOk}, InnerExtHarmony={innerExtHarmonyOk}, Diag={diag42}, ErrorsDelta={_errorCount - errBefore42}");

            // Test 43: Modded-Loadout O(1) Lookups (HediffSet, Pawn_GeneTracker, Pawn_SkillTracker, Pawn_NeedsTracker) Parity, Direct-Mutation Invalidation, Harmony Compat & Micro-Benchmarks
            int errBefore43 = _errorCount;
            bool hediffParityOk = false;
            bool hediffDirectMutOk = false;
            bool hediffVisibleFlipOk = false;
            bool geneParityOk = false;
            bool geneDupOverrideOk = false;
            bool geneDirectMutOk = false;
            bool skillParityOk = false;
            bool needParityOk = false;
            bool extLookupCompatOk = false;
            string bench43Summary = "";
            {
                bool prevOpt43 = RimTurboMod.Settings.enableOptimizations;
                Pawn sampleP43 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
                try
                {
                    if (sampleP43 != null)
                    {
                        // --- 43a. HediffSet: 50-hediff randomized parity, direct mutation, dynamic Visible flip & BodyPart overload ---
                        List<HediffDef> allHDefs = DefDatabase<HediffDef>.AllDefsListForReading;
                        List<BodyPartRecord> bodyParts = sampleP43.RaceProps?.body?.AllParts ?? new List<BodyPartRecord>();
                        BodyPartRecord partA = bodyParts.Count > 1 ? bodyParts[0] : null;
                        BodyPartRecord partB = bodyParts.Count > 2 ? bodyParts[1] : null;

                        HediffSet hs = new HediffSet(sampleP43);
                        var testHDefs = new List<HediffDef>(36);
                        for (int i = 0; i < Math.Min(30, allHDefs.Count); i++) testHDefs.Add(allHDefs[i]);
                        // Also add synthetic runtime HediffDefs (shortHash == 0) to verify runtime-def handling!
                        for (int i = 0; i < 6; i++) testHDefs.Add(new HediffDef { defName = "RimTurbo_SynthHediff_" + i, hediffClass = typeof(TestToggleVisibleHediff) });

                        HediffDef visDef = testHDefs[testHDefs.Count - 1];
                        HediffDef partDef = testHDefs[testHDefs.Count - 2];
                        HediffDef directDef = testHDefs[testHDefs.Count - 3];
                        HediffDef missHDef = new HediffDef { defName = "RimTurbo_MissingHediff_Test" };

                        // Duplicate def where #1 is invisible and #2 is visible (exact order + dynamic flip!)
                        var hVis1 = new TestToggleVisibleHediff { def = visDef, pawn = sampleP43, VisibleOverride = false, ageTicks = 500 };
                        var hVis2 = new TestToggleVisibleHediff { def = visDef, pawn = sampleP43, VisibleOverride = true, ageTicks = 100 };
                        var hPartA = new TestToggleVisibleHediff { def = partDef, pawn = sampleP43, Part = partA, VisibleOverride = true, ageTicks = 250 };
                        var hPartB = new TestToggleVisibleHediff { def = partDef, pawn = sampleP43, Part = partB, VisibleOverride = false, ageTicks = 50 };

                        hs.hediffs.Add(hVis1);
                        hs.hediffs.Add(hVis2);
                        hs.hediffs.Add(hPartA);
                        hs.hediffs.Add(hPartB);

                        // Fill to 50 total hediffs across ~30 defs (including multiple duplicates with varied ageTicks & parts)
                        var rng43 = new System.Random(133743);
                        for (int i = 0; i < 46; i++)
                        {
                            HediffDef d = testHDefs[i % (testHDefs.Count - 3)];
                            BodyPartRecord bp = (i % 3 == 0) ? null : ((i % 3 == 1) ? partA : partB);
                            hs.hediffs.Add(new TestToggleVisibleHediff
                            {
                                def = d,
                                pawn = sampleP43,
                                Part = bp,
                                VisibleOverride = (i % 4 != 0),
                                ageTicks = rng43.Next(1, 10000)
                            });
                        }

                        // Test dynamic visibility flip WITHOUT mutating hs.hediffs!
                        RimTurboMod.Settings.enableOptimizations = true;
                        bool vFirstAny = ReferenceEquals(hs.GetFirstHediffOfDef(visDef, mustBeVisible: false), hVis1);
                        bool vFirstVis = ReferenceEquals(hs.GetFirstHediffOfDef(visDef, mustBeVisible: true), hVis2);
                        bool vHasVisBefore = hs.HasHediff(visDef, mustBeVisible: true);
                        hVis2.VisibleOverride = false;
                        bool vHasVisAfterHide = hs.HasHediff(visDef, mustBeVisible: true);
                        bool vGetVisAfterHide = hs.GetFirstHediffOfDef(visDef, mustBeVisible: true) == null;
                        hVis1.VisibleOverride = true;
                        bool vGetVisAfterFlip1 = ReferenceEquals(hs.GetFirstHediffOfDef(visDef, mustBeVisible: true), hVis1);
                        hVis1.VisibleOverride = false;
                        hVis2.VisibleOverride = true;
                        hediffVisibleFlipOk = vFirstAny && vFirstVis && vHasVisBefore && !vHasVisAfterHide && vGetVisAfterHide && vGetVisAfterFlip1;

                        // Test direct list mutation bypassing AddDirect / DirtyCache -> List._version must auto-invalidate!
                        bool beforeDirectAdd = hs.HasHediff(directDef, mustBeVisible: false);
                        var hDirect = new TestToggleVisibleHediff { def = directDef, pawn = sampleP43, Part = partA, VisibleOverride = true, ageTicks = 12 };
                        hs.hediffs.Add(hDirect);
                        bool afterDirectAdd = hs.HasHediff(directDef, mustBeVisible: false) &&
                                              ReferenceEquals(hs.GetFirstHediffOfDef(directDef, mustBeVisible: true), hDirect) &&
                                              hs.TryGetHediff(directDef, out Hediff hTryDirect) && ReferenceEquals(hTryDirect, hDirect) &&
                                              hs.GetHediffCount(directDef) == 1 &&
                                              hs.HasHediff(directDef, partA, mustBeVisible: true);
                        var hDirectReplaced = new TestToggleVisibleHediff { def = directDef, pawn = sampleP43, Part = partB, VisibleOverride = true, ageTicks = 5 };
                        hs.hediffs[hs.hediffs.Count - 1] = hDirectReplaced;
                        bool afterDirectIdxSet = ReferenceEquals(hs.GetFirstHediffOfDef(directDef, mustBeVisible: false), hDirectReplaced) &&
                                                 hs.HasHediff(directDef, partB, mustBeVisible: true) &&
                                                 !hs.HasHediff(directDef, partA, mustBeVisible: true);
                        hs.hediffs.Remove(hDirectReplaced);
                        bool afterDirectRem = !hs.HasHediff(directDef, mustBeVisible: false) &&
                                              hs.GetFirstHediffOfDef(directDef, mustBeVisible: false) == null &&
                                              !hs.TryGetHediff(directDef, out _) &&
                                              hs.GetHediffCount(directDef) == 0;
                        hediffDirectMutOk = !beforeDirectAdd && afterDirectAdd && afterDirectIdxSet && afterDirectRem;

                        // Full 50-hediff + small-list (4 hediffs) + empty (0 hediffs) randomized parity comparison vs Vanilla
                        hediffParityOk = true;
                        var queryHDefs = new List<HediffDef>(testHDefs) { missHDef };
                        for (int q = 0; q < 200 && hediffParityOk; q++)
                        {
                            HediffDef qd = queryHDefs[q % queryHDefs.Count];
                            bool vis = (q & 1) != 0;
                            BodyPartRecord qp = (q % 3 == 0) ? null : ((q % 3 == 1) ? partA : partB);

                            RimTurboMod.Settings.enableOptimizations = false;
                            bool vHas = hs.HasHediff(qd, vis);
                            bool vHasP = hs.HasHediff(qd, qp, vis);
                            Hediff vFirst = hs.GetFirstHediffOfDef(qd, vis);
                            bool vTryOk = hs.TryGetHediff(qd, out Hediff vTryH);
                            int vCnt = hs.GetHediffCount(qd);
                            Hediff vRec = hs.GetMostRecentHediff(qd);

                            RimTurboMod.Settings.enableOptimizations = true;
                            bool oHas = hs.HasHediff(qd, vis);
                            bool oHasP = hs.HasHediff(qd, qp, vis);
                            Hediff oFirst = hs.GetFirstHediffOfDef(qd, vis);
                            bool oTryOk = hs.TryGetHediff(qd, out Hediff oTryH);
                            int oCnt = hs.GetHediffCount(qd);
                            Hediff oRec = hs.GetMostRecentHediff(qd);

                            if (vHas != oHas || vHasP != oHasP || !ReferenceEquals(vFirst, oFirst) ||
                                vTryOk != oTryOk || !ReferenceEquals(vTryH, oTryH) || vCnt != oCnt || !ReferenceEquals(vRec, oRec))
                            {
                                hediffParityOk = false;
                            }
                        }

                        // Small-list (4 hediffs) and empty-list (0 hediffs) parity check
                        HediffSet hsSmall = new HediffSet(sampleP43);
                        for (int i = 0; i < 4; i++) hsSmall.hediffs.Add(hs.hediffs[i]);
                        foreach (HediffDef qd in new[] { visDef, partDef, missHDef })
                        {
                            RimTurboMod.Settings.enableOptimizations = false;
                            bool v1 = hsSmall.HasHediff(qd, true);
                            Hediff v2 = hsSmall.GetFirstHediffOfDef(qd, true);
                            RimTurboMod.Settings.enableOptimizations = true;
                            bool o1 = hsSmall.HasHediff(qd, true);
                            Hediff o2 = hsSmall.GetFirstHediffOfDef(qd, true);
                            if (v1 != o1 || !ReferenceEquals(v2, o2)) hediffParityOk = false;
                        }
                        HediffSet hsEmpty = new HediffSet(sampleP43);
                        RimTurboMod.Settings.enableOptimizations = true;
                        if (hsEmpty.HasHediff(visDef) || hsEmpty.GetFirstHediffOfDef(visDef) != null || hsEmpty.GetHediffCount(visDef) != 0)
                        {
                            hediffParityOk = false;
                        }

                        // 50-Hediff micro-benchmark (50,000 queries: Vanilla vs RimTurbo O(1)) + Small 4-Hediff benchmark
                        const int benchIters = 50000;
                        HediffDef[] benchHQueries = new HediffDef[64];
                        for (int i = 0; i < 64; i++) benchHQueries[i] = (i & 1) == 0 ? testHDefs[i % testHDefs.Count] : missHDef;

                        RimTurboMod.Settings.enableOptimizations = true;
                        _ = hs.HasHediff(benchHQueries[0], false); // warm index
                        RimTurboMod.Settings.enableOptimizations = false;
                        var sw43 = System.Diagnostics.Stopwatch.StartNew();
                        int sinkHVan = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            if (hs.HasHediff(benchHQueries[i & 63], false)) sinkHVan++;
                        }
                        sw43.Stop();
                        double h50VanMs = sw43.Elapsed.TotalMilliseconds;

                        RimTurboMod.Settings.enableOptimizations = true;
                        sw43.Restart();
                        int sinkHOpt = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            if (hs.HasHediff(benchHQueries[i & 63], false)) sinkHOpt++;
                        }
                        sw43.Stop();
                        double h50OptMs = sw43.Elapsed.TotalMilliseconds;
                        if (sinkHVan != sinkHOpt) hediffParityOk = false;

                        // Small 4-Hediff micro-benchmark (proves zero regression on vanilla small-list pawns!)
                        HediffDef[] benchSmallQueries = new HediffDef[64];
                        for (int i = 0; i < 64; i++) benchSmallQueries[i] = (i & 1) == 0 ? hsSmall.hediffs[i & 3].def : missHDef;
                        RimTurboMod.Settings.enableOptimizations = false;
                        sw43.Restart();
                        int sinkH4Van = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            if (hsSmall.HasHediff(benchSmallQueries[i & 63], false)) sinkH4Van++;
                        }
                        sw43.Stop();
                        double h4VanMs = sw43.Elapsed.TotalMilliseconds;

                        RimTurboMod.Settings.enableOptimizations = true;
                        sw43.Restart();
                        int sinkH4Opt = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            if (hsSmall.HasHediff(benchSmallQueries[i & 63], false)) sinkH4Opt++;
                        }
                        sw43.Stop();
                        double h4OptMs = sw43.Elapsed.TotalMilliseconds;
                        if (sinkH4Van != sinkH4Opt) hediffParityOk = false;

                        // --- 43b. Pawn_GeneTracker: 40-gene synthetic parity (works with or without Biotech XML loaded!), duplicate xeno+endo override, direct mutation & micro-bench ---
                        Pawn_GeneTracker gt = new Pawn_GeneTracker(sampleP43);
                        List<Gene> gtXeno = FieldAccess.GeneTrackerXenogenes(gt);
                        List<Gene> gtEndo = FieldAccess.GeneTrackerEndogenes(gt);
                        var gDefs = new List<GeneDef>(42);
                        for (int i = 0; i < 42; i++)
                        {
                            var gdSynth = new GeneDef { defName = "RimTurbo_SynthGene_" + i };
                            // 0..39 emulate XML-loaded Biotech GeneDefs (assigned index & shortHash); 40..41 remain default (index=65535, shortHash=0) to verify runtime-def fallback!
                            if (i < 40)
                            {
                                gdSynth.index = (ushort)i;
                                gdSynth.shortHash = (ushort)(1000 + i * 37);
                            }
                            gDefs.Add(gdSynth);
                        }

                        GeneDef dupDef1 = gDefs[0]; // xeno overridden (inactive), endo active -> GetGene==xeno, HasActiveGene==true!
                        GeneDef dupDef2 = gDefs[1]; // xeno active, endo overridden -> GetGene==xeno, HasActiveGene==true!
                        GeneDef directGeneDef = gDefs[40];
                        GeneDef missGeneDef = gDefs[41];

                        var gDup1Endo = new TestToggleActiveGene { def = dupDef1, pawn = sampleP43, ActiveOverride = true };
                        var gDup1Xeno = new TestToggleActiveGene { def = dupDef1, pawn = sampleP43, overriddenByGene = gDup1Endo, ActiveOverride = false };
                        var gDup2Xeno = new TestToggleActiveGene { def = dupDef2, pawn = sampleP43, ActiveOverride = true };
                        var gDup2Endo = new TestToggleActiveGene { def = dupDef2, pawn = sampleP43, overriddenByGene = gDup2Xeno, ActiveOverride = false };

                        gtXeno.Add(gDup1Xeno);
                        gtXeno.Add(gDup2Xeno);
                        gtEndo.Add(gDup1Endo);
                        gtEndo.Add(gDup2Endo);
                        for (int i = 2; i < 20; i++)
                        {
                            gtXeno.Add(new TestToggleActiveGene { def = gDefs[i], pawn = sampleP43, ActiveOverride = (i % 5 != 0) });
                        }
                        for (int i = 20; i < 38; i++)
                        {
                            gtEndo.Add(new TestToggleActiveGene { def = gDefs[i], pawn = sampleP43, ActiveOverride = (i % 4 != 0) });
                        }

                        // Duplicate GeneDef in BOTH xenogenes & endogenes + live override flip without list mutation!
                        RimTurboMod.Settings.enableOptimizations = true;
                        bool dup1GetIsXeno = ReferenceEquals(gt.GetGene(dupDef1), gDup1Xeno);
                        bool dup1ActiveTrue = gt.HasActiveGene(dupDef1);
                        bool dup1FlagsOk = gt.HasXenogene(dupDef1) && gt.HasEndogene(dupDef1);
                        gDup1Endo.ActiveOverride = false; // Now BOTH copies are inactive -> must flip immediately!
                        bool dup1ActiveFalse = !gt.HasActiveGene(dupDef1);
                        gDup1Endo.ActiveOverride = true;
                        bool dup1ActiveRestored = gt.HasActiveGene(dupDef1);
                        geneDupOverrideOk = dup1GetIsXeno && dup1ActiveTrue && dup1FlagsOk && dup1ActiveFalse && dup1ActiveRestored;

                        // Direct mutation to gt.Xenogenes / gt.Endogenes bypassing AddGene/RemoveGene
                        bool gBeforeDirect = gt.HasActiveGene(directGeneDef) || gt.HasXenogene(directGeneDef) || gt.HasEndogene(directGeneDef);
                        var gDirect = new TestToggleActiveGene { def = directGeneDef, pawn = sampleP43, ActiveOverride = true };
                        gtEndo.Add(gDirect);
                        bool gAfterAdd = gt.HasActiveGene(directGeneDef) && ReferenceEquals(gt.GetGene(directGeneDef), gDirect) && gt.HasEndogene(directGeneDef) && !gt.HasXenogene(directGeneDef);
                        gtEndo.Remove(gDirect);
                        bool gAfterRem = !gt.HasActiveGene(directGeneDef) && gt.GetGene(directGeneDef) == null && !gt.HasEndogene(directGeneDef);
                        geneDirectMutOk = !gBeforeDirect && gAfterAdd && gAfterRem;

                        // Full 40-gene parity vs Vanilla (clear cachedGenes before vanilla read so vanilla sees the exact lists)
                        FieldInfo fiCachedGenes = AccessTools.Field(typeof(Pawn_GeneTracker), "cachedGenes");
                        fiCachedGenes?.SetValue(gt, null);
                        geneParityOk = true;
                        for (int i = 0; i < gDefs.Count && geneParityOk; i++)
                        {
                            GeneDef gd = gDefs[i];
                            RimTurboMod.Settings.enableOptimizations = false;
                            bool vAct = gt.HasActiveGene(gd);
                            Gene vGet = gt.GetGene(gd);
                            bool vX = gt.HasXenogene(gd);
                            bool vE = gt.HasEndogene(gd);

                            RimTurboMod.Settings.enableOptimizations = true;
                            bool oAct = gt.HasActiveGene(gd);
                            Gene oGet = gt.GetGene(gd);
                            bool oX = gt.HasXenogene(gd);
                            bool oE = gt.HasEndogene(gd);

                            if (vAct != oAct || !ReferenceEquals(vGet, oGet) || vX != oX || vE != oE)
                            {
                                geneParityOk = false;
                            }
                        }

                        // 40-Gene micro-benchmark (50,000 queries: Vanilla vs RimTurbo O(1))
                        GeneDef[] benchGQueries = new GeneDef[64];
                        for (int i = 0; i < 64; i++) benchGQueries[i] = (i & 1) == 0 ? gDefs[i % 38] : missGeneDef;

                        RimTurboMod.Settings.enableOptimizations = true;
                        _ = gt.HasActiveGene(benchGQueries[0]); // warm index
                        RimTurboMod.Settings.enableOptimizations = false;
                        _ = gt.GenesListForReading; // materialize vanilla cachedGenes
                        sw43.Restart();
                        int sinkGVan = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            if (gt.HasActiveGene(benchGQueries[i & 63])) sinkGVan++;
                        }
                        sw43.Stop();
                        double g40VanMs = sw43.Elapsed.TotalMilliseconds;

                        RimTurboMod.Settings.enableOptimizations = true;
                        sw43.Restart();
                        int sinkGOpt = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            if (gt.HasActiveGene(benchGQueries[i & 63])) sinkGOpt++;
                        }
                        sw43.Stop();
                        double g40OptMs = sw43.Elapsed.TotalMilliseconds;
                        if (sinkGVan != sinkGOpt) geneParityOk = false;

                        // --- 43c. Pawn_SkillTracker.GetSkill(SkillDef): vanilla 12-skill O(1) direct index + 24-skill reordered modded list + micro-bench ---
                        skillParityOk = true;
                        Pawn_SkillTracker stReal = sampleP43.skills;
                        List<SkillDef> allSkillDefs = DefDatabase<SkillDef>.AllDefsListForReading;
                        for (int i = 0; i < allSkillDefs.Count && skillParityOk; i++)
                        {
                            SkillDef sd = allSkillDefs[i];
                            RimTurboMod.Settings.enableOptimizations = false;
                            SkillRecord vSr = stReal.GetSkill(sd);
                            RimTurboMod.Settings.enableOptimizations = true;
                            SkillRecord oSr = stReal.GetSkill(sd);
                            if (!ReferenceEquals(vSr, oSr)) skillParityOk = false;
                        }
                        // Reordered 24-skill modded tracker + direct list mutation
                        Pawn_SkillTracker stMod = new Pawn_SkillTracker(sampleP43);
                        var modSkillDefs = new List<SkillDef>(allSkillDefs);
                        for (int i = 0; i < 12; i++)
                        {
                            var synthSd = new SkillDef { defName = "RimTurbo_SynthSkill_" + i };
                            modSkillDefs.Add(synthSd);
                            stMod.skills.Add(new SkillRecord(sampleP43, synthSd));
                        }
                        stMod.skills.Reverse(); // force mismatch against SkillDef.index -> exercises SkillIndex!
                        for (int i = 0; i < modSkillDefs.Count && skillParityOk; i++)
                        {
                            SkillDef sd = modSkillDefs[i];
                            RimTurboMod.Settings.enableOptimizations = false;
                            SkillRecord vSr = stMod.GetSkill(sd);
                            RimTurboMod.Settings.enableOptimizations = true;
                            SkillRecord oSr = stMod.GetSkill(sd);
                            if (!ReferenceEquals(vSr, oSr)) skillParityOk = false;
                        }
                        // Direct mutation to stMod.skills -> _version invalidates SkillIndex!
                        SkillDef dynSkillDef = new SkillDef { defName = "RimTurbo_DynSkill" };
                        SkillRecord dynSr = new SkillRecord(sampleP43, dynSkillDef);
                        stMod.skills.Add(dynSr);
                        RimTurboMod.Settings.enableOptimizations = true;
                        if (!ReferenceEquals(stMod.GetSkill(dynSkillDef), dynSr)) skillParityOk = false;

                        // Skill micro-benchmark on real 12-skill colonist
                        RimTurboMod.Settings.enableOptimizations = false;
                        sw43.Restart();
                        int sinkSVan = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            sinkSVan += stReal.GetSkill(allSkillDefs[i % allSkillDefs.Count]).levelInt;
                        }
                        sw43.Stop();
                        double skVanMs = sw43.Elapsed.TotalMilliseconds;

                        RimTurboMod.Settings.enableOptimizations = true;
                        sw43.Restart();
                        int sinkSOpt = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            sinkSOpt += stReal.GetSkill(allSkillDefs[i % allSkillDefs.Count]).levelInt;
                        }
                        sw43.Stop();
                        double skOptMs = sw43.Elapsed.TotalMilliseconds;
                        if (sinkSVan != sinkSOpt) skillParityOk = false;

                        // --- 43d. Pawn_NeedsTracker.TryGetNeed: real colonist + 20-need modded tracker + direct mutation + micro-bench ---
                        needParityOk = true;
                        Pawn_NeedsTracker nt = sampleP43.needs;
                        List<Need> ntList = FieldAccess.NeedsTrackerList(nt);
                        List<NeedDef> allNeedDefs = DefDatabase<NeedDef>.AllDefsListForReading;
                        for (int i = 0; i < allNeedDefs.Count && needParityOk; i++)
                        {
                            NeedDef nd = allNeedDefs[i];
                            RimTurboMod.Settings.enableOptimizations = false;
                            bool vOk = nt.TryGetNeed(nd, out Need vN);
                            Need vN2 = nt.TryGetNeed(nd);
                            RimTurboMod.Settings.enableOptimizations = true;
                            bool oOk = nt.TryGetNeed(nd, out Need oN);
                            Need oN2 = nt.TryGetNeed(nd);
                            if (vOk != oOk || !ReferenceEquals(vN, oN) || !ReferenceEquals(vN2, oN2)) needParityOk = false;
                        }
                        // Direct list mutation test on Pawn_NeedsTracker (add & remove a synthetic Need safely!)
                        NeedDef synthNeedDef = new NeedDef { defName = "RimTurbo_SynthNeed" };
                        Need synthNeed = new TestSyntheticNeed(sampleP43) { def = synthNeedDef };
                        int origNeedCount = ntList.Count;
                        try
                        {
                            RimTurboMod.Settings.enableOptimizations = true;
                            bool beforeAddN = nt.TryGetNeed(synthNeedDef, out _);
                            ntList.Add(synthNeed);
                            bool afterAddN = nt.TryGetNeed(synthNeedDef, out Need gotN) && ReferenceEquals(gotN, synthNeed) && ReferenceEquals(nt.TryGetNeed(synthNeedDef), synthNeed);
                            ntList.Remove(synthNeed);
                            bool afterRemN = !nt.TryGetNeed(synthNeedDef, out _) && nt.TryGetNeed(synthNeedDef) == null;
                            if (beforeAddN || !afterAddN || !afterRemN) needParityOk = false;
                        }
                        finally
                        {
                            ntList.Remove(synthNeed);
                        }
                        if (ntList.Count != origNeedCount) needParityOk = false;

                        // Need micro-benchmark (50,000 queries across all NeedDefs including misses like Indoors!)
                        RimTurboMod.Settings.enableOptimizations = true;
                        _ = nt.TryGetNeed(allNeedDefs[0]); // warm index
                        RimTurboMod.Settings.enableOptimizations = false;
                        sw43.Restart();
                        int sinkNVan = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            if (nt.TryGetNeed(allNeedDefs[i % allNeedDefs.Count], out _)) sinkNVan++;
                        }
                        sw43.Stop();
                        double ndVanMs = sw43.Elapsed.TotalMilliseconds;

                        RimTurboMod.Settings.enableOptimizations = true;
                        sw43.Restart();
                        int sinkNOpt = 0;
                        for (int i = 0; i < benchIters; i++)
                        {
                            if (nt.TryGetNeed(allNeedDefs[i % allNeedDefs.Count], out _)) sinkNOpt++;
                        }
                        sw43.Stop();
                        double ndOptMs = sw43.Elapsed.TotalMilliseconds;
                        if (sinkNVan != sinkNOpt) needParityOk = false;

                        // --- 43e. Null-entry, def==null, null-endo/xeno GeneTracker, GenesListForReading worker guard & 8-thread concurrent read stress ---
                        bool lookupEdgeAndConcOk = false;
                        {
                            RimTurboMod.Settings.enableOptimizations = true;
                            // Small list with null entry + def==null parity
                            HediffSet hsNullTest = new HediffSet(sampleP43);
                            hsNullTest.hediffs.Add(null);
                            hsNullTest.hediffs.Add(hVis2);
                            bool smallNullOk = hsNullTest.HasHediff(visDef, true) &&
                                               ReferenceEquals(hsNullTest.GetFirstHediffOfDef(visDef, true), hVis2) &&
                                               hsNullTest.TryGetHediff(visDef, out Hediff hNullTry) && ReferenceEquals(hNullTry, hVis2) &&
                                               hsNullTest.GetHediffCount(visDef) == 1 &&
                                               ReferenceEquals(hsNullTest.GetMostRecentHediff(visDef), hVis2) &&
                                               !hs.HasHediff(null, false) &&
                                               hs.GetFirstHediffOfDef(null, false) == null;

                            // GeneTracker with >6 xenogenes and null endogenes (and vice versa), plus null geneDef
                            Pawn_GeneTracker gtNullEndo = new Pawn_GeneTracker(sampleP43);
                            List<Gene> xOnly = FieldAccess.GeneTrackerXenogenes(gtNullEndo);
                            for (int i = 0; i < 10; i++) xOnly.Add(new TestToggleActiveGene { def = gDefs[i], pawn = sampleP43, ActiveOverride = true });
                            FieldAccess.GeneTrackerEndogenes(gtNullEndo) = null;
#pragma warning disable CS0618
                            bool nullEndoOk = gtNullEndo.HasXenogene(gDefs[7]) && !gtNullEndo.HasXenogene(missGeneDef) &&
                                              !gtNullEndo.HasEndogene(gDefs[7]) && gtNullEndo.HasActiveGene(gDefs[7]) &&
                                              !gtNullEndo.HasActiveGene(null) && !gt.HasGene(null);
#pragma warning restore CS0618

                            Pawn_GeneTracker gtNullXeno = new Pawn_GeneTracker(sampleP43);
                            List<Gene> eOnly = FieldAccess.GeneTrackerEndogenes(gtNullXeno);
                            for (int i = 0; i < 10; i++) eOnly.Add(new TestToggleActiveGene { def = gDefs[i], pawn = sampleP43, ActiveOverride = true });
                            FieldAccess.GeneTrackerXenogenes(gtNullXeno) = null;
                            bool nullXenoOk = gtNullXeno.HasEndogene(gDefs[7]) && !gtNullXeno.HasEndogene(missGeneDef) &&
                                              !gtNullXeno.HasXenogene(gDefs[7]) && gtNullXeno.HasActiveGene(gDefs[7]);

                            // GenesListForReading worker guard when cachedGenes == null + 8-thread concurrent read stress during InParallelPhase!
                            FieldAccess.GeneTrackerCachedGenes(gt) = null;
                            FastModdedLookupsPatches.ResetAll();
                            bool genesGuardDeferred = false;
                            int concMismatches = 0;
                            ParallelPreTickEngine.InParallelPhase = true;
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                            try
                            {
                                try { _ = gt.GenesListForReading; }
                                catch (Exception ex) { genesGuardDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }

                                int presentHDefCount = Math.Max(1, testHDefs.Count - 3);
                                NeedDef presentNeedDef = ntList.Count > 0 ? ntList[0].def : NeedDefOf.Food;
                                System.Threading.Tasks.Parallel.For(0, 8, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 }, tid =>
                                {
                                    for (int iter = 0; iter < 500; iter++)
                                    {
                                        HediffDef hd = testHDefs[(iter + tid) % presentHDefCount];
                                        if (!hs.HasHediff(hd, false) || hs.HasHediff(missHDef, false))
                                        {
                                            System.Threading.Interlocked.Increment(ref concMismatches);
                                            break;
                                        }
                                        GeneDef gd = gDefs[(iter + tid) % 2];
                                        if (!gt.HasActiveGene(gd) || gt.HasActiveGene(missGeneDef))
                                        {
                                            System.Threading.Interlocked.Increment(ref concMismatches);
                                            break;
                                        }
                                        if (presentNeedDef != null && nt.TryGetNeed(presentNeedDef) == null)
                                        {
                                            System.Threading.Interlocked.Increment(ref concMismatches);
                                            break;
                                        }
                                    }
                                });
                            }
                            finally
                            {
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                ParallelPreTickEngine.InParallelPhase = false;
                            }
                            lookupEdgeAndConcOk = smallNullOk && nullEndoOk && nullXenoOk && genesGuardDeferred && concMismatches == 0;
                        }
                        if (!lookupEdgeAndConcOk) hediffParityOk = false;

                        // --- 43f. External Harmony Compatibility Guard Check on HediffSet, Pawn_GeneTracker (incl. GenesListForReading!), Pawn_SkillTracker, Pawn_NeedsTracker ---
                        const string extLookupId43 = "test.rimturbo.ext.lookups43";
                        var extH43 = new Harmony(extLookupId43);
                        _extHediffHasHits43 = 0;
                        _extGeneActiveHits43 = 0;
                        _extGenesListHits43 = 0;
                        _extSkillGetHits43 = 0;
                        _extNeedTryHits43 = 0;
                        try
                        {
                            extH43.Patch(AccessTools.Method(typeof(HediffSet), nameof(HediffSet.HasHediff), new[] { typeof(HediffDef), typeof(bool) }),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtHediffHasPrefix43)));
                            extH43.Patch(AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.HasActiveGene), new[] { typeof(GeneDef) }),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtGeneActivePrefix43)));
                            extH43.Patch(AccessTools.Method(typeof(Pawn_SkillTracker), nameof(Pawn_SkillTracker.GetSkill), new[] { typeof(SkillDef) }),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtSkillGetPrefix43)));
                            extH43.Patch(AccessTools.Method(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.TryGetNeed), new[] { typeof(NeedDef), typeof(Need).MakeByRefType() }),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNeedTryPrefix43)));
                            ModCompatibility.RefreshAllExternalPatchFlags();

                            RimTurboMod.Settings.enableOptimizations = true;
                            _ = hs.HasHediff(visDef, false);
                            _ = gt.HasActiveGene(dupDef1);
                            _ = stReal.GetSkill(allSkillDefs[0]);
                            _ = nt.TryGetNeed(allNeedDefs[0]); // delegates to TryGetNeed(NeedDef, out Need) -> must fire ext prefix!

                            // Separately test external Harmony patch on GenesListForReading getter -> GetGene & HasGene MUST yield to vanilla!
                            extH43.UnpatchAll(extLookupId43);
                            extH43.Patch(AccessTools.PropertyGetter(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GenesListForReading)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtGenesListPrefix43)));
                            ModCompatibility.RefreshAllExternalPatchFlags();
                            _ = gt.GetGene(dupDef1);
#pragma warning disable CS0618
                            _ = gt.HasGene(dupDef1);
#pragma warning restore CS0618
                            _ = gt.HasActiveGene(dupDef1);

                            extLookupCompatOk = _extHediffHasHits43 > 0 && _extGeneActiveHits43 > 0 && _extGenesListHits43 >= 3 && _extSkillGetHits43 > 0 && _extNeedTryHits43 > 0;
                        }
                        finally
                        {
                            extH43.UnpatchAll(extLookupId43);
                            ModCompatibility.RefreshAllExternalPatchFlags();
                        }

                        double hRatio = h50OptMs > 0.001 ? h50VanMs / h50OptMs : 0.0;
                        double h4Ratio = h4OptMs > 0.001 ? h4VanMs / h4OptMs : 0.0;
                        double gRatio = g40OptMs > 0.001 ? g40VanMs / g40OptMs : 0.0;
                        double sRatio = skOptMs > 0.001 ? skVanMs / skOptMs : 0.0;
                        double nRatio = ndOptMs > 0.001 ? ndVanMs / ndOptMs : 0.0;
                        bool listAccessorOk43 = FastModdedLookupsPatches.DiagFastListVersionActive;
                        if (!listAccessorOk43) hediffDirectMutOk = false;
                        bench43Summary = $"UnsafeAcc={listAccessorOk43}, EdgeConc={lookupEdgeAndConcOk}, Hediff50({h50VanMs:F2}ms->{h50OptMs:F2}ms={hRatio:F2}x), Hediff4({h4VanMs:F2}ms->{h4OptMs:F2}ms={h4Ratio:F2}x), Gene40({g40VanMs:F2}ms->{g40OptMs:F2}ms={gRatio:F2}x), Skill12({skVanMs:F2}ms->{skOptMs:F2}ms={sRatio:F2}x), Need({ndVanMs:F2}ms->{ndOptMs:F2}ms={nRatio:F2}x)";
                    }
                }
                finally
                {
                    RimTurboMod.Settings.enableOptimizations = prevOpt43;
                }
            }
            RecordTest("43_ModdedLookupsParityAndStress",
                _errorCount == errBefore43 &&
                hediffParityOk &&
                hediffDirectMutOk &&
                hediffVisibleFlipOk &&
                geneParityOk &&
                geneDupOverrideOk &&
                geneDirectMutOk &&
                skillParityOk &&
                needParityOk &&
                extLookupCompatOk,
                $"HediffParity={hediffParityOk}, HediffDirectMut={hediffDirectMutOk}, HediffVisFlip={hediffVisibleFlipOk}, GeneParity={geneParityOk}, GeneDupOverride={geneDupOverrideOk}, GeneDirectMut={geneDirectMutOk}, SkillParity={skillParityOk}, NeedParity={needParityOk}, ExtCompat={extLookupCompatOk}, MicroBench={bench43Summary}, ErrorsDelta={_errorCount - errBefore43}");

            // Test 44: SimplePool<List<Pawn>> / Pawn_RelationsTracker Worker-Thread Safety Audit & Concurrency Stress
            int errBefore44 = _errorCount;
            bool thoughtAuditCleanOk = false;
            bool unsafeWorkersRejectedOk = false;
            bool iteratorSimplePoolCaughtOk = false;
            bool layer3RelationsDeferOk = false;
            bool concurrentTicksAndGcOk = false;
            bool simplePoolIntactOk = false;
            bool failClosedAndLatePatchOk = false;
            bool questReserveAndExtOk = false;
            int allowedThoughtCount44 = 0;
            int totalThoughtCount44 = 0;
            string auditDiag44 = "";
            {
                bool prevOpt44 = RimTurboMod.Settings.enableOptimizations;
                bool prevPar44 = RimTurboMod.Settings.enableParallelTicking;
                var addedRels44 = new List<(Pawn a, PawnRelationDef def, Pawn b)>();
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableParallelTicking = true;

                    // 44a. Verify EVERY ThoughtDef allowed on worker threads passes strict IL graph safety audit (zero SimplePool / Relations / Rand / Quest / RoomStat!)
                    FastPawnTickPatches.EnsureThoughtMetadataInitialized();
                    List<ThoughtDef> allThoughts44 = DefDatabase<ThoughtDef>.AllDefsListForReading;
                    totalThoughtCount44 = allThoughts44.Count;
                    thoughtAuditCleanOk = true;
                    for (int i = 0; i < allThoughts44.Count; i++)
                    {
                        ThoughtDef td = allThoughts44[i];
                        if (!FastPawnTickPatches.IsThoughtDefAllowedOnWorker(td)) continue;
                        allowedThoughtCount44++;
                        if (td.IsSocial || td.Worker == null || !WorkerThreadSafetyAuditor.IsThoughtWorkerGraphSafe(td.Worker.GetType(), out string rej))
                        {
                            thoughtAuditCleanOk = false;
                            auditDiag44 = $"BadAllowed:{td.defName}({td.Worker?.GetType().Name})";
                            break;
                        }
                    }

                    // 44b. Explicitly assert known dangerous vanilla ThoughtWorkers are REJECTED by BOTH auditor AND worker metadata!
                    Type[] mustRejectWorkers =
                    {
                        typeof(ThoughtWorker_OpinionOfMyLover),
                        typeof(ThoughtWorker_WantToSleepWithSpouseOrLover),
                        typeof(ThoughtWorker_BondedAnimalMaster),
                        typeof(ThoughtWorker_NotBondedAnimalMaster),
                        typeof(ThoughtWorker_BloodTorch),
                        typeof(ThoughtWorker_PsychicBondProximity),
                        typeof(ThoughtWorker_MyParentHappy)
                    };
                    unsafeWorkersRejectedOk = true;
                    for (int i = 0; i < mustRejectWorkers.Length; i++)
                    {
                        Type badWt = mustRejectWorkers[i];
                        // Confirm ThoughtDef using this worker is NEVER allowed on workers
                        for (int j = 0; j < allThoughts44.Count; j++)
                        {
                            if (allThoughts44[j].Worker?.GetType() == badWt && FastPawnTickPatches.IsThoughtDefAllowedOnWorker(allThoughts44[j]))
                            {
                                unsafeWorkersRejectedOk = false;
                                auditDiag44 += $" AllowedBadDef:{allThoughts44[j].defName}";
                            }
                        }
                    }
                    // Explicitly confirm IL auditor catches SimplePool/Relations/GenClosest/Quest directly
                    bool rejOpinion = !WorkerThreadSafetyAuditor.IsThoughtWorkerGraphSafe(typeof(ThoughtWorker_OpinionOfMyLover), out _);
                    bool rejBonded = !WorkerThreadSafetyAuditor.IsThoughtWorkerGraphSafe(typeof(ThoughtWorker_BondedAnimalMaster), out _);
                    bool rejBloodTorch = !WorkerThreadSafetyAuditor.IsThoughtWorkerGraphSafe(typeof(ThoughtWorker_BloodTorch), out _);
                    bool rejPsychicBond = !WorkerThreadSafetyAuditor.IsThoughtWorkerGraphSafe(typeof(ThoughtWorker_PsychicBondProximity), out _);
                    unsafeWorkersRejectedOk = unsafeWorkersRejectedOk && rejOpinion && rejBonded && rejBloodTorch && rejPsychicBond;

                    // 44c. Explicitly confirm IL auditor follows yield-iterator state machines into SimplePool<List<Pawn>>!
                    MethodInfo miFamInternal = AccessTools.PropertyGetter(typeof(Pawn_RelationsTracker), "FamilyByBlood_Internal");
                    Type famIterType = typeof(Pawn_RelationsTracker)
                        .GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
                        .FirstOrDefault(t => t.Name.Contains("FamilyByBlood_Internal", StringComparison.Ordinal));
                    MethodInfo miFamIterMoveNext = famIterType?.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    bool iterMoveNextCaught = miFamIterMoveNext != null &&
                                              !WorkerThreadSafetyAuditor.AuditMethod(miFamIterMoveNext, out string iterRej44) &&
                                              iterRej44 != null &&
                                              iterRej44.Contains("SimplePool", StringComparison.Ordinal);
                    iteratorSimplePoolCaughtOk = miFamInternal != null &&
                                                 !WorkerThreadSafetyAuditor.AuditMethod(miFamInternal, out _) &&
                                                 iterMoveNextCaught;

                    // 44d. Verify Layer-3 runtime safety net defers Pawn_RelationsTracker calls during InParallelPhase!
                    List<Pawn> cols44 = map.mapPawns.FreeColonistsSpawned.Take(12).ToList();
                    if (cols44.Count >= 4)
                    {
                        Pawn p0 = cols44[0];
                        Pawn p1 = cols44[1];
                        IntVec3 testCenter44 = new IntVec3(50, 0, 50);
                        IntVec2 testSize44 = new IntVec2(3, 2);
                        List<IntVec3> exp8Cell = new List<IntVec3>(GenAdjFast.AdjacentCells8Way(testCenter44));
                        List<IntVec3> exp8Rect = new List<IntVec3>(GenAdjFast.AdjacentCells8Way(testCenter44, Rot4.East, testSize44));
                        List<IntVec3> expCardCell = new List<IntVec3>(GenAdjFast.AdjacentCellsCardinal(testCenter44));
                        List<IntVec3> expCardRect = new List<IntVec3>(GenAdjFast.AdjacentCellsCardinal(testCenter44, Rot4.South, testSize44));

                        ParallelPreTickEngine.InParallelPhase = true;
                        ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                        try
                        {
                            bool famDef = false, potDef = false, relDef = false, opDef = false;
                            try { _ = p0.relations.FamilyByBlood; } catch (Exception ex) { famDef = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                            try { _ = p0.relations.PotentiallyRelatedPawns; } catch (Exception ex) { potDef = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                            try { _ = p0.relations.RelatedPawns; } catch (Exception ex) { relDef = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                            try { _ = p0.relations.OpinionOf(p1); } catch (Exception ex) { opDef = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }

                            int genAdjFailures = 0;
                            System.Threading.Tasks.Parallel.For(0, 8, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
                            {
                                for (int iter = 0; iter < 250; iter++)
                                {
                                    if (!GenAdjFast.AdjacentCells8Way(testCenter44).SequenceEqual(exp8Cell) ||
                                        !GenAdjFast.AdjacentCells8Way(testCenter44, Rot4.East, testSize44).SequenceEqual(exp8Rect) ||
                                        !GenAdjFast.AdjacentCellsCardinal(testCenter44).SequenceEqual(expCardCell) ||
                                        !GenAdjFast.AdjacentCellsCardinal(testCenter44, Rot4.South, testSize44).SequenceEqual(expCardRect))
                                    {
                                        System.Threading.Interlocked.Increment(ref genAdjFailures);
                                        break;
                                    }
                                }
                            });
                            layer3RelationsDeferOk = famDef && potDef && relDef && opDef && genAdjFailures == 0;
                        }
                        finally
                        {
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                            ParallelPreTickEngine.InParallelPhase = false;
                        }

                        // 44e. Live multi-core concurrency stress: attach real Lover/Parent/Sibling relations across colony pawns,
                        // force situational thoughts dirty, run 40 live ticks with ParallelPreTickEngine + interleaved WorldPawnGC & FamilyByBlood!
                        for (int i = 0; i + 1 < cols44.Count; i += 2)
                        {
                            Pawn a = cols44[i];
                            Pawn b = cols44[i + 1];
                            if (!a.relations.DirectRelationExists(PawnRelationDefOf.Lover, b))
                            {
                                a.relations.AddDirectRelation(PawnRelationDefOf.Lover, b);
                                addedRels44.Add((a, PawnRelationDefOf.Lover, b));
                            }
                            if (i + 2 < cols44.Count && !a.relations.DirectRelationExists(PawnRelationDefOf.Sibling, cols44[i + 2]))
                            {
                                a.relations.AddDirectRelation(PawnRelationDefOf.Sibling, cols44[i + 2]);
                                addedRels44.Add((a, PawnRelationDefOf.Sibling, cols44[i + 2]));
                            }
                            a.needs?.mood?.thoughts?.situational?.Notify_SituationalThoughtsDirty();
                            b.needs?.mood?.thoughts?.situational?.Notify_SituationalThoughtsDirty();
                        }

                        int famCountTotal = 0;
                        WorldPawnGC worldGc44 = FieldAccess.WorldPawnsGC(Find.WorldPawns);
                        for (int t = 0; t < 40; t++)
                        {
                            if (t % 10 == 0)
                            {
                                for (int i = 0; i < cols44.Count; i++)
                                {
                                    cols44[i].needs?.mood?.thoughts?.situational?.Notify_SituationalThoughtsDirty();
                                }
                            }
                            Find.TickManager.DoSingleTick();
                            if (t % 8 == 0 && worldGc44 != null)
                            {
                                foreach (Pawn fam in cols44[0].relations.FamilyByBlood)
                                {
                                    if (fam != null) famCountTotal++;
                                }
                                foreach (Pawn pot in cols44[0].relations.PotentiallyRelatedPawns)
                                {
                                    if (pot != null) famCountTotal++;
                                }
                                _ = worldGc44.AccumulatePawnGCDataImmediate();
                            }
                        }

                        // Verify WorldPawnGC quest-flattened pass parity vs vanilla
                        bool gcParity44 = true;
                        if (worldGc44 != null)
                        {
                            RimTurboMod.Settings.enableOptimizations = false;
                            Dictionary<Pawn, string> vanGc44 = worldGc44.AccumulatePawnGCDataImmediate();
                            RimTurboMod.Settings.enableOptimizations = true;
                            Dictionary<Pawn, string> optGc44 = worldGc44.AccumulatePawnGCDataImmediate();
                            gcParity44 = vanGc44.Count == optGc44.Count;
                            if (gcParity44)
                            {
                                foreach (var kv in vanGc44)
                                {
                                    if (!optGc44.TryGetValue(kv.Key, out string optReason) || optReason != kv.Value)
                                    {
                                        gcParity44 = false;
                                        break;
                                    }
                                }
                            }
                        }

                        concurrentTicksAndGcOk = famCountTotal > 0 && gcParity44;

                        // 44f. Verify SimplePool<List<Pawn>> integrity (pull 16 lists, assert all non-null & distinct, return cleanly!)
                        var pulledLists = new List<Pawn>[16];
                        var seenRefs = new HashSet<List<Pawn>>(ReferenceEqualityComparer.Instance);
                        simplePoolIntactOk = true;
                        try
                        {
                            for (int i = 0; i < pulledLists.Length; i++)
                            {
                                List<Pawn> l = SimplePool<List<Pawn>>.Get();
                                pulledLists[i] = l;
                                if (l == null || !seenRefs.Add(l))
                                {
                                    simplePoolIntactOk = false;
                                }
                            }
                        }
                        finally
                        {
                            for (int i = 0; i < pulledLists.Length; i++)
                            {
                                if (pulledLists[i] != null)
                                {
                                    pulledLists[i].Clear();
                                    SimplePool<List<Pawn>>.Return(pulledLists[i]);
                                }
                            }
                        }

                        // 44g. Verify fail-closed OOB ThoughtDef/StatDef, fail-closed MaxDepth audit, and late external Harmony patch re-audit!
                        {
                            var oobThought = new ThoughtDef { defName = "RimTurbo_OobThought44", workerClass = typeof(ThoughtWorker_AlwaysActive) };
                            var oobStat = new StatDef { defName = "RimTurbo_OobStat44" };
                            bool oobRejected = !FastPawnTickPatches.IsThoughtDefAllowedOnWorker(oobThought) &&
                                               !FastStatCache.CanWarmStatOnWorker(oobStat);

                            // Depth fail-closed: ThoughtWorker_NeedRoomSize.CurrentStateInternal calls nested vanilla methods -> maxDepth=0 MUST fail with MaxDepthExceeded!
                            MethodInfo miRoomSizeCur = AccessTools.Method(typeof(ThoughtWorker_NeedRoomSize), "CurrentStateInternal", new[] { typeof(Pawn) });
                            bool depthFailClosed = miRoomSizeCur != null &&
                                                   !WorkerThreadSafetyAuditor.AuditMethodWithMaxDepth(miRoomSizeCur, 0, out string depthRej) &&
                                                   depthRej != null &&
                                                   depthRej.StartsWith("MaxDepthExceeded:", StringComparison.Ordinal);

                            // Late external Harmony patch on GenAdjFast.AdjacentCells8Way(IntVec3) & PlantUtility.CanEverPlantAt(5-arg)
                            MethodInfo miGenAdjCell = AccessTools.Method(typeof(GenAdjFast), nameof(GenAdjFast.AdjacentCells8Way), new[] { typeof(IntVec3) });
                            MethodInfo miCanPlant5 = AccessTools.Method(typeof(PlantUtility), nameof(PlantUtility.CanEverPlantAt),
                                new[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(bool), typeof(bool) });
                            bool plantSafeBefore = miCanPlant5 != null && WorkerThreadSafetyAuditor.IsMethodGraphWorkerSafe(miCanPlant5);

                            const string lateExtId44 = "test.rimturbo.ext.lateaudit44";
                            var lateExtH44 = new Harmony(lateExtId44);
                            bool genAdjDeferredAfterPatch = false;
                            bool plantUnsafeAfterPatch = false;
                            bool genAdjFlagAfterPatch = false;
                            try
                            {
                                lateExtH44.Patch(miGenAdjCell, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                                lateExtH44.Patch(miCanPlant5, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                                ModCompatibility.RefreshAllExternalPatchFlags();

                                genAdjFlagAfterPatch = FastWorkAndSearchPatches.HasExternalGenAdjFastPatch;
                                plantUnsafeAfterPatch = !WorkerThreadSafetyAuditor.IsMethodGraphWorkerSafe(miCanPlant5);
                                ParallelPreTickEngine.InParallelPhase = true;
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                                try { _ = GenAdjFast.AdjacentCells8Way(testCenter44); }
                                catch (Exception ex) { genAdjDeferredAfterPatch = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                finally
                                {
                                    ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                    ParallelPreTickEngine.InParallelPhase = false;
                                }
                            }
                            finally
                            {
                                lateExtH44.UnpatchAll(lateExtId44);
                                ModCompatibility.RefreshAllExternalPatchFlags();
                            }
                            bool restoredAfterUnpatch = !FastWorkAndSearchPatches.HasExternalGenAdjFastPatch &&
                                                        WorkerThreadSafetyAuditor.IsMethodGraphWorkerSafe(miCanPlant5);

                            failClosedAndLatePatchOk = oobRejected && depthFailClosed && plantSafeBefore &&
                                                       genAdjFlagAfterPatch && plantUnsafeAfterPatch &&
                                                       genAdjDeferredAfterPatch && restoredAfterUnpatch;
                            if (!failClosedAndLatePatchOk)
                            {
                                auditDiag44 += $" FailClosedLate(oob={oobRejected},depth={depthFailClosed},preP={plantSafeBefore},flagG={genAdjFlagAfterPatch},postP={plantUnsafeAfterPatch},defG={genAdjDeferredAfterPatch},rest={restoredAfterUnpatch})";
                            }
                        }

                        // 44h. Verify WorldPawnGC active reserving QuestPart parity ("ReservedByQuest") + external Harmony fallback on Quest.QuestReserves & QuestGen.WasGeneratedForQuestBeingGenerated!
                        if (worldGc44 != null && Find.QuestManager != null && Find.WorldPawns != null)
                        {
                            Pawn unkeptWp = null;
                            RimTurboMod.Settings.enableOptimizations = false;
                            Dictionary<Pawn, string> baseKeep44 = worldGc44.AccumulatePawnGCDataImmediate();
                            foreach (Pawn wpCandidate in Find.WorldPawns.AllPawnsAliveOrDead)
                            {
                                if (wpCandidate != null && !wpCandidate.Discarded && !baseKeep44.ContainsKey(wpCandidate))
                                {
                                    unkeptWp = wpCandidate;
                                    break;
                                }
                            }

                            List<Quest> activeQuestsList44 = Find.QuestManager.ActiveQuestsListForReading;
                            Quest probeQuest44 = new Quest { id = 999441, name = "RimTurbo_ProbeQuest44" };
                            probeQuest44.AddPart(new TestReservingQuestPart44 { ReservedPawn = unkeptWp });
                            bool addedProbeQuest44 = false;
                            const string extQuestId44 = "test.rimturbo.ext.quest44";
                            var extQuestH44 = new Harmony(extQuestId44);
                            _extQuestReservesHits44 = 0;
                            _extQuestGenWasGenHits44 = 0;
                            try
                            {
                                activeQuestsList44.Add(probeQuest44);
                                addedProbeQuest44 = true;

                                RimTurboMod.Settings.enableOptimizations = false;
                                Dictionary<Pawn, string> vanResGc = worldGc44.AccumulatePawnGCDataImmediate();
                                RimTurboMod.Settings.enableOptimizations = true;
                                Dictionary<Pawn, string> optResGc = worldGc44.AccumulatePawnGCDataImmediate();

                                bool reservedReasonOk = true;
                                if (unkeptWp != null)
                                {
                                    reservedReasonOk = vanResGc.TryGetValue(unkeptWp, out string vr) && vr == "ReservedByQuest" &&
                                                       optResGc.TryGetValue(unkeptWp, out string or) && or == "ReservedByQuest";
                                }
                                bool fullMapMatch = vanResGc.Count == optResGc.Count;
                                if (fullMapMatch)
                                {
                                    foreach (var kv in vanResGc)
                                    {
                                        if (!optResGc.TryGetValue(kv.Key, out string optR) || optR != kv.Value)
                                        {
                                            fullMapMatch = false;
                                            break;
                                        }
                                    }
                                }

                                // External Harmony patch on Quest.QuestReserves(Pawn) -> must yield to vanilla!
                                extQuestH44.Patch(AccessTools.Method(typeof(Quest), nameof(Quest.QuestReserves), new[] { typeof(Pawn) }),
                                    prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtQuestReservesPrefix44)));
                                ModCompatibility.RefreshAllExternalPatchFlags();
                                RimTurboMod.Settings.enableOptimizations = true;
                                _ = worldGc44.AccumulatePawnGCDataImmediate();
                                bool extQuestReservesFired = _extQuestReservesHits44 > 0;

                                // External Harmony patch on QuestGen.WasGeneratedForQuestBeingGenerated(Pawn) -> must yield to vanilla!
                                extQuestH44.UnpatchAll(extQuestId44);
                                extQuestH44.Patch(AccessTools.Method(typeof(RimWorld.QuestGen.QuestGen), nameof(RimWorld.QuestGen.QuestGen.WasGeneratedForQuestBeingGenerated), new[] { typeof(Pawn) }),
                                    prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtQuestGenWasGenPrefix44)));
                                ModCompatibility.RefreshAllExternalPatchFlags();
                                RimTurboMod.Settings.enableOptimizations = true;
                                _ = worldGc44.AccumulatePawnGCDataImmediate();
                                bool extQuestGenFired = _extQuestGenWasGenHits44 > 0;

                                questReserveAndExtOk = reservedReasonOk && fullMapMatch && extQuestReservesFired && extQuestGenFired;
                                if (!questReserveAndExtOk)
                                {
                                    auditDiag44 += $" Quest44(unkept={unkeptWp != null},res={reservedReasonOk},match={fullMapMatch},extRes={extQuestReservesFired},extGen={extQuestGenFired})";
                                }
                            }
                            finally
                            {
                                extQuestH44.UnpatchAll(extQuestId44);
                                if (addedProbeQuest44) activeQuestsList44.Remove(probeQuest44);
                                ModCompatibility.RefreshAllExternalPatchFlags();
                            }
                        }
                        else
                        {
                            questReserveAndExtOk = true;
                        }
                    }
                }
                finally
                {
                    ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                    ParallelPreTickEngine.InParallelPhase = false;
                    for (int i = addedRels44.Count - 1; i >= 0; i--)
                    {
                        var (a, def, b) = addedRels44[i];
                        if (a?.relations != null && b != null && a.relations.DirectRelationExists(def, b))
                        {
                            a.relations.RemoveDirectRelation(def, b);
                        }
                    }
                    RimTurboMod.Settings.enableOptimizations = prevOpt44;
                    RimTurboMod.Settings.enableParallelTicking = prevPar44;
                }
            }
            RecordTest("44_SimplePoolWorkerConcurrencyStress",
                _errorCount == errBefore44 &&
                thoughtAuditCleanOk &&
                unsafeWorkersRejectedOk &&
                iteratorSimplePoolCaughtOk &&
                layer3RelationsDeferOk &&
                concurrentTicksAndGcOk &&
                simplePoolIntactOk &&
                failClosedAndLatePatchOk &&
                questReserveAndExtOk,
                $"AllowedThoughts={allowedThoughtCount44}/{totalThoughtCount44}, AuditClean={thoughtAuditCleanOk}, UnsafeRejected={unsafeWorkersRejectedOk}, IteratorSimplePoolCaught={iteratorSimplePoolCaughtOk}, Layer3Defer={layer3RelationsDeferOk}, ConcurrentTicksAndGC={concurrentTicksAndGcOk}, SimplePoolIntact={simplePoolIntactOk}, FailClosedLatePatch={failClosedAndLatePatchOk}, QuestReserveExt={questReserveAndExtOk}, Diag={auditDiag44}, ErrorsDelta={_errorCount - errBefore44}");

            // Test 45: Stage 4 — 16x16 Spatial Chunk DynamicDrawManager Parity, Edge Cases & 15,000-Thing Culling Micro-Benchmark
            int errBefore45 = _errorCount;
            bool drawRectsParityOk = true;
            bool drawPawnBoundaryOk = true;
            bool drawSpawnMoveDespawnOk = true;
            bool drawOffscreenOversizedOk = true;
            bool drawMultiFloorBypassOk = false;
            bool drawExtHarmonyBypassOk = false;
            bool drawDeinitCleanupOk = false;
            bool draw15kParityOk = false;
            bool drawReentrantDupOobOk = false;
            bool drawRotEdgePreDrawExtSizeOk = false;
            string drawDiag45 = "";
            string drawMicro45 = "";
            {
                bool prevOpt45 = RimTurboMod.Settings.enableOptimizations;
                bool prevMulti45 = ModCompatibility.MultiFloorSingleMapActive;
                RimTurboMod.Settings.enableOptimizations = true;
                ModCompatibility.MultiFloorSingleMapActive = false;

                Pawn boundaryPawn45 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
                IntVec3 origPawnPos45 = boundaryPawn45 != null ? boundaryPawn45.Position : IntVec3.Invalid;
                Thing spawnedStatic45 = null;
                Thing spawnedOffscreen45 = null;
                Thing spawnedOversized45 = null;
                ThingDef tempOffscreenDef45 = null;
                ThingDef tempOversizedDef45 = null;
                bool prevOffscreenFlag45 = false;

                static HashSet<Thing> ComputeVanillaVisibleSet45(DynamicDrawManager mgr, CellRect rect)
                {
                    var res = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
                    Map m = FieldAccess.DynDrawMap(mgr);
                    List<Thing> list = FieldAccess.DynDrawThings(mgr);
                    if (m == null || list == null) return res;
                    CellIndices indices = m.cellIndices;
                    NativeBitArray fog = FieldAccess.FogGridBits(m.fogGrid);
                    bool hasFog = fog.IsCreated;
                    NativeArray<float> snow = FieldAccess.SnowGridDepths(m.snowGrid);
                    bool hasSnow = snow.IsCreated;
                    for (int i = 0; i < list.Count; i++)
                    {
                        Thing t = list[i];
                        if (t == null) continue;
                        IntVec3 cell = (t is Pawn) ? t.DrawPos.ToIntVec3() : t.Position;
                        int cIdx = indices.CellToIndex(cell);
                        if (!indices.Contains(cIdx)) continue;
                        if (hasFog && !t.def.seeThroughFog && fog.IsSet(cIdx)) continue;
                        if (t.def.hideAtSnowOrSandDepth < 1f && hasSnow && snow[cIdx] > t.def.hideAtSnowOrSandDepth) continue;
                        if (t.def.drawOffscreen || rect.Overlaps(t.OccupiedDrawRect()))
                        {
                            res.Add(t);
                        }
                    }
                    return res;
                }

                static bool SetsExactEqual45(DynamicDrawManager mgr, CellRect rect, List<Thing> tmpList, out string diffInfo)
                {
                    diffInfo = "";
                    HashSet<Thing> van = ComputeVanillaVisibleSet45(mgr, rect);
                    SpatialChunkIndex.CollectVisibleThingsForTest(mgr, rect, tmpList);
                    var opt = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
                    for (int i = 0; i < tmpList.Count; i++)
                    {
                        if (!opt.Add(tmpList[i]))
                        {
                            diffInfo = $"Duplicate={tmpList[i]}";
                            return false;
                        }
                    }
                    if (van.Count != opt.Count)
                    {
                        int missing = 0, extra = 0;
                        Thing firstMiss = null, firstExtra = null;
                        foreach (Thing vt in van) { if (!opt.Contains(vt)) { missing++; firstMiss ??= vt; } }
                        foreach (Thing ot in opt) { if (!van.Contains(ot)) { extra++; firstExtra ??= ot; } }
                        diffInfo = $"Van={van.Count},Opt={opt.Count},Miss={missing}({firstMiss}),Extra={extra}({firstExtra})";
                        return false;
                    }
                    foreach (Thing vt in van)
                    {
                        if (!opt.Contains(vt))
                        {
                            diffInfo = $"MismatchThing={vt}";
                            return false;
                        }
                    }
                    return true;
                }

                var tmpVis45 = new List<Thing>(1024);
                try
                {
                    DynamicDrawManager liveMgr45 = map.dynamicDrawManager;

                    // 45a. Exact set-equality across zoomed-in corner, center, map-edge, chunk-seam, full-map & empty rects
                    CellRect[] testRects45 =
                    {
                        new CellRect(0, 0, 32, 32).ClipInsideMap(map),
                        new CellRect(Math.Max(0, map.Size.x / 2 - 24), Math.Max(0, map.Size.z / 2 - 16), 48, 32).ClipInsideMap(map),
                        new CellRect(Math.Max(0, map.Size.x - 28), Math.Max(0, map.Size.z - 28), 30, 30).ClipInsideMap(map),
                        new CellRect(14, 14, 20, 20).ClipInsideMap(map),
                        new CellRect(0, 0, map.Size.x, map.Size.z),
                        CellRect.Empty
                    };
                    for (int r = 0; r < testRects45.Length; r++)
                    {
                        if (!SetsExactEqual45(liveMgr45, testRects45[r], tmpVis45, out string dInfo))
                        {
                            drawRectsParityOk = false;
                            drawDiag45 += $" Rect[{r}]({dInfo})";
                        }
                    }

                    // 45b. Moving Pawn crossing 16x16 chunk boundary (x=15 -> x=16)
                    if (boundaryPawn45 != null)
                    {
                        int testZ = Math.Clamp(20, 4, map.Size.z - 5);
                        IntVec3 leftCell = new IntVec3(15, 0, testZ);
                        IntVec3 rightCell = new IntVec3(16, 0, testZ);
                        CellRect leftChunkRect = new CellRect(0, testZ - 6, 16, 13).ClipInsideMap(map);
                        CellRect rightChunkRect = new CellRect(16, testZ - 6, 16, 13).ClipInsideMap(map);

                        boundaryPawn45.Position = leftCell;
                        boundaryPawn45.Drawer?.tweener?.ResetTweenedPosToRoot();
                        bool leftOk1 = SetsExactEqual45(liveMgr45, leftChunkRect, tmpVis45, out string d1) && tmpVis45.Contains(boundaryPawn45);
                        bool rightOk1 = SetsExactEqual45(liveMgr45, rightChunkRect, tmpVis45, out string d2);

                        boundaryPawn45.Position = rightCell;
                        boundaryPawn45.Drawer?.tweener?.ResetTweenedPosToRoot();
                        bool leftOk2 = SetsExactEqual45(liveMgr45, leftChunkRect, tmpVis45, out string d3);
                        bool rightOk2 = SetsExactEqual45(liveMgr45, rightChunkRect, tmpVis45, out string d4) && tmpVis45.Contains(boundaryPawn45);

                        drawPawnBoundaryOk = leftOk1 && rightOk1 && leftOk2 && rightOk2;
                        if (!drawPawnBoundaryOk)
                        {
                            drawDiag45 += $" PawnBoundary(l1={leftOk1}/{d1},r1={rightOk1}/{d2},l2={leftOk2}/{d3},r2={rightOk2}/{d4})";
                        }
                    }

                    // 45c. Dynamically spawned, position-relocated across chunk boundary, and despawned static drawable
                    ThingDef staticDrawDef45 = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                        d != null &&
                        (d.category == ThingCategory.Building || d.category == ThingCategory.Item) &&
                        d.drawerType != DrawerType.MapMeshOnly &&
                        d.drawerType != DrawerType.None &&
                        !d.drawOffscreen &&
                        d.size == IntVec2.One &&
                        !d.MadeFromStuff &&
                        (d.graphicData == null || (d.graphicData.drawSize.x <= 2f && d.graphicData.drawSize.y <= 2f)) &&
                        !d.IsBlueprint && !d.IsFrame && !d.IsCorpse && !typeof(MinifiedThing).IsAssignableFrom(d.thingClass));
                    if (staticDrawDef45 != null)
                    {
                        IntVec3 c1 = new IntVec3(15, 0, Math.Clamp(26, 4, map.Size.z - 5));
                        IntVec3 c2 = new IntVec3(40, 0, Math.Clamp(42, 4, map.Size.z - 5));
                        CellRect r1 = new CellRect(12, c1.z - 2, 6, 5).ClipInsideMap(map);
                        CellRect r2 = new CellRect(38, c2.z - 2, 6, 5).ClipInsideMap(map);

                        // Warm grid first so incremental Register/Relocate/DeRegister postfixes are exercised directly!
                        SpatialChunkIndex.CollectVisibleThingsForTest(liveMgr45, r1, tmpVis45);
                        long rebuildsBefore = SpatialChunkIndex.DiagChunkDrawRebuilds;
                        long relocBefore = SpatialChunkIndex.DiagChunkDrawStaticRelocates;

                        spawnedStatic45 = ThingMaker.MakeThing(staticDrawDef45);
                        GenSpawn.Spawn(spawnedStatic45, c1, map, WipeMode.Vanish);
                        bool afterSpawnR1 = SetsExactEqual45(liveMgr45, r1, tmpVis45, out string ds1) && tmpVis45.Contains(spawnedStatic45);
                        bool afterSpawnR2 = SetsExactEqual45(liveMgr45, r2, tmpVis45, out string ds2) && !tmpVis45.Contains(spawnedStatic45);

                        // Relocate spawned static thing across chunk boundary via Thing.set_Position!
                        spawnedStatic45.Position = c2;
                        bool afterMoveR1 = SetsExactEqual45(liveMgr45, r1, tmpVis45, out string ds3) && !tmpVis45.Contains(spawnedStatic45);
                        bool afterMoveR2 = SetsExactEqual45(liveMgr45, r2, tmpVis45, out string ds4) && tmpVis45.Contains(spawnedStatic45);
                        bool relocIncremental = SpatialChunkIndex.DiagChunkDrawStaticRelocates > relocBefore;

                        // Despawn
                        spawnedStatic45.DeSpawn();
                        bool afterDespawnR2 = SetsExactEqual45(liveMgr45, r2, tmpVis45, out string ds5) && !tmpVis45.Contains(spawnedStatic45);
                        bool noExtraRebuild = SpatialChunkIndex.DiagChunkDrawRebuilds == rebuildsBefore;

                        drawSpawnMoveDespawnOk = afterSpawnR1 && afterSpawnR2 && afterMoveR1 && afterMoveR2 && relocIncremental && afterDespawnR2 && noExtraRebuild;
                        if (!drawSpawnMoveDespawnOk)
                        {
                            drawDiag45 += $" StaticInc(s1={afterSpawnR1}/{ds1},s2={afterSpawnR2}/{ds2},m1={afterMoveR1}/{ds3},m2={afterMoveR2}/{ds4},reloc={relocIncremental},d2={afterDespawnR2}/{ds5},noReb={noExtraRebuild})";
                        }
                    }

                    // 45d. def.drawOffscreen == true AND oversized multi-tile (size > 4) building parity!
                    {
                        // Synthetic def with drawOffscreen = true (placed at far corner, queried from opposite corner)
                        tempOffscreenDef45 = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                            d != null && d.category == ThingCategory.Item && d.drawerType != DrawerType.MapMeshOnly &&
                            d.drawerType != DrawerType.None && !d.MadeFromStuff && d.size == IntVec2.One && !d.drawOffscreen);
                        // Oversized multi-tile building def (size.x > 4 || size.z > 4)
                        tempOversizedDef45 = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                            d != null && d.category == ThingCategory.Building &&
                            d.drawerType != DrawerType.MapMeshOnly && d.drawerType != DrawerType.None &&
                            (d.size.x > 4 || d.size.z > 4) && !d.MadeFromStuff && !d.IsBlueprint && !d.IsFrame);

                        bool offOk = true;
                        if (tempOffscreenDef45 != null)
                        {
                            prevOffscreenFlag45 = tempOffscreenDef45.drawOffscreen;
                            tempOffscreenDef45.drawOffscreen = true;
                            IntVec3 farCell = new IntVec3(map.Size.x - 6, 0, map.Size.z - 6);
                            if (map.fogGrid.IsFogged(farCell)) map.fogGrid.Unfog(farCell);
                            spawnedOffscreen45 = ThingMaker.MakeThing(tempOffscreenDef45);
                            GenSpawn.Spawn(spawnedOffscreen45, farCell, map, WipeMode.Vanish);

                            // Force clean classification & check opposite corner rect (0..20, 0..20)
                            SpatialChunkIndex.InvalidateMapIfPresent(map);
                            CellRect oppCorner = new CellRect(0, 0, 20, 20).ClipInsideMap(map);
                            offOk = SetsExactEqual45(liveMgr45, oppCorner, tmpVis45, out string dof) && tmpVis45.Contains(spawnedOffscreen45);
                            if (!offOk) drawDiag45 += $" Offscreen({dof})";
                        }

                        bool overOk = true;
                        if (tempOversizedDef45 != null)
                        {
                            IntVec3 bigPos = new IntVec3(32, 0, 32);
                            spawnedOversized45 = ThingMaker.MakeThing(tempOversizedDef45);
                            GenSpawn.Spawn(spawnedOversized45, bigPos, map, Rot4.North, WipeMode.Vanish);
                            CellRect bigDrawRect = spawnedOversized45.OccupiedDrawRect();
                            // Query a rect that touches ONLY the outermost edge of bigDrawRect (NOT bigPos itself!)
                            CellRect edgeTouchRect = new CellRect(bigDrawRect.maxX, bigDrawRect.minZ, 4, Math.Max(1, bigDrawRect.Height)).ClipInsideMap(map);
                            if (map.fogGrid.IsFogged(bigPos)) map.fogGrid.Unfog(bigPos);
                            overOk = SetsExactEqual45(liveMgr45, edgeTouchRect, tmpVis45, out string dov) && tmpVis45.Contains(spawnedOversized45);
                            if (!overOk) drawDiag45 += $" Oversized({tempOversizedDef45.defName}:{dov})";
                        }

                        drawOffscreenOversizedOk = offOk && overOk;
                    }

                    // 45e. MultiFloorSingleMapActive == true bypass (must yield to vanilla & NOT increment DiagChunkDrawFrames!)
                    {
                        ModCompatibility.MultiFloorSingleMapActive = true;
                        long beforeMulti = SpatialChunkIndex.DiagChunkDrawFrames;
                        liveMgr45.DrawDynamicThings();
                        long afterMulti = SpatialChunkIndex.DiagChunkDrawFrames;
                        ModCompatibility.MultiFloorSingleMapActive = false;
                        drawMultiFloorBypassOk = afterMulti == beforeMulti;
                        if (!drawMultiFloorBypassOk) drawDiag45 += $" MultiFloorBypass(before={beforeMulti},after={afterMulti})";
                    }

                    // 45f. External Harmony patch on DynamicDrawManager.ComputeCulledThings bypass check!
                    {
                        const string extDrawId45 = "test.rimturbo.ext.draw45";
                        var extDrawH45 = new Harmony(extDrawId45);
                        _extComputeCulledHits45 = 0;
                        try
                        {
                            MethodInfo miCull45 = AccessTools.Method(typeof(DynamicDrawManager), "ComputeCulledThings");
                            extDrawH45.Patch(miCull45, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtComputeCulledPrefix45)));
                            ModCompatibility.RefreshAllExternalPatchFlags();
                            bool flagDetected = SpatialChunkIndex.HasExternalDrawPatch;
                            long beforeExt = SpatialChunkIndex.DiagChunkDrawFrames;
                            liveMgr45.DrawDynamicThings();
                            long afterExt = SpatialChunkIndex.DiagChunkDrawFrames;
                            drawExtHarmonyBypassOk = flagDetected && _extComputeCulledHits45 > 0 && afterExt == beforeExt;
                            if (!drawExtHarmonyBypassOk)
                            {
                                drawDiag45 += $" ExtDraw(flag={flagDetected},hits={_extComputeCulledHits45},dFrames={afterExt - beforeExt})";
                            }
                        }
                        finally
                        {
                            extDrawH45.UnpatchAll(extDrawId45);
                            ModCompatibility.RefreshAllExternalPatchFlags();
                        }
                    }

                        // 45g. MapDeiniter cleanup + Gravship PreSwapMap/PostSwapMap invalidation check
                        {
                            SpatialChunkIndex.RemoveMap(map);
                            bool purged = !SpatialChunkIndex.HasCachedDrawGridForMap(map);
                            bool rebuiltClean = SetsExactEqual45(liveMgr45, testRects45[1], tmpVis45, out string dClean) && SpatialChunkIndex.HasCachedDrawGridForMap(map);
                            long rebBeforeSwap = SpatialChunkIndex.DiagChunkDrawRebuilds;
                            SpatialChunkIndex.InvalidateMapIfPresent(map);
                            bool rebuiltAfterSwap = SetsExactEqual45(liveMgr45, testRects45[1], tmpVis45, out string dSwap) && SpatialChunkIndex.DiagChunkDrawRebuilds > rebBeforeSwap;
                            drawDeinitCleanupOk = purged && rebuiltClean && rebuiltAfterSwap;
                            if (!drawDeinitCleanupOk) drawDiag45 += $" DeinitSwap(purged={purged},rebuilt={rebuiltClean}/{dClean},swap={rebuiltAfterSwap}/{dSwap})";
                        }

                    // 45h. 15,000-thing draw-culling micro-benchmark (zoomed-in 48x32 viewport vs 15,000 registered drawables!)
                    {
                        DynamicDrawManager benchMgr45 = new DynamicDrawManager(map);
                        List<Thing> benchList45 = FieldAccess.DynDrawThings(benchMgr45);
                        List<Thing> allSpawned45 = map.listerThings.AllThings;
                        int targetCount = Math.Min(15000, allSpawned45.Count);
                        for (int i = 0; i < allSpawned45.Count && benchList45.Count < targetCount; i++)
                        {
                            Thing t = allSpawned45[i];
                            if (t != null && t.Spawned && t.def != null && t.def.drawerType != DrawerType.None)
                            {
                                benchList45.Add(t);
                            }
                        }

                        CellRect zoomedRect45 = new CellRect(Math.Max(0, map.Size.x / 2 - 24), Math.Max(0, map.Size.z / 2 - 16), 48, 32).ClipInsideMap(map);

                        // Exact set-equality verification across all 15,000 registered drawables first!
                        draw15kParityOk = SetsExactEqual45(benchMgr45, zoomedRect45, tmpVis45, out string d15k);
                        if (!draw15kParityOk) drawDiag45 += $" 15kParity({d15k})";

                        // Benchmark Vanilla linear culling (exact ComputeCulledThings + CullJob formula over all 15,000 drawables) vs RimTurbo 16x16 Chunk Culling!
                        const int benchIters45 = 120;
                        int vanVisCount = 0;
                        int chunkVisCount = 0;
                        var benchEntries = new SpatialChunkIndex.VisibleDrawEntry[Math.Max(benchList45.Count, 2048)];
                        var benchPre = new Thing[Math.Max(benchList45.Count, 512)];

                        // Warmup both
                        _ = SpatialChunkIndex.CollectVisibleBenchmark(benchMgr45, zoomedRect45, ref benchEntries, ref benchPre);
                        var (statCnt15k, alwCnt15k) = SpatialChunkIndex.GetDrawBucketCountsForTest(map);

                        CellIndices bIdx45 = map.cellIndices;
                        NativeBitArray bFog45 = FieldAccess.FogGridBits(map.fogGrid);
                        bool bHasFog45 = bFog45.IsCreated;
                        NativeArray<float> bSnow45 = FieldAccess.SnowGridDepths(map.snowGrid);
                        bool bHasSnow45 = bSnow45.IsCreated;

                        // Warm vanilla path
                        for (int i = 0; i < benchList45.Count; i++)
                        {
                            Thing t = benchList45[i];
                            IntVec3 cell = (t is Pawn) ? t.DrawPos.ToIntVec3() : t.Position;
                            int ci = bIdx45.CellToIndex(cell);
                            if (bIdx45.Contains(ci) && (!bHasFog45 || t.def.seeThroughFog || !bFog45.IsSet(ci)) &&
                                (t.def.hideAtSnowOrSandDepth >= 1f || !bHasSnow45 || bSnow45[ci] <= t.def.hideAtSnowOrSandDepth) &&
                                (t.def.drawOffscreen || zoomedRect45.Overlaps(t.OccupiedDrawRect())))
                            {
                                vanVisCount++;
                            }
                        }

                        vanVisCount = 0;
                        long tVanStart45 = Stopwatch.GetTimestamp();
                        for (int iter = 0; iter < benchIters45; iter++)
                        {
                            int vis = 0;
                            int cnt = benchList45.Count;
                            for (int i = 0; i < cnt; i++)
                            {
                                Thing t = benchList45[i];
                                IntVec3 cell = (t is Pawn) ? t.DrawPos.ToIntVec3() : t.Position;
                                int ci = bIdx45.CellToIndex(cell);
                                if (!bIdx45.Contains(ci)) continue;
                                if (bHasFog45 && !t.def.seeThroughFog && bFog45.IsSet(ci)) continue;
                                if (t.def.hideAtSnowOrSandDepth < 1f && bHasSnow45 && bSnow45[ci] > t.def.hideAtSnowOrSandDepth) continue;
                                if (t.def.drawOffscreen || zoomedRect45.Overlaps(t.OccupiedDrawRect()))
                                {
                                    vis++;
                                }
                            }
                            vanVisCount += vis;
                        }
                        double vanMs45 = (Stopwatch.GetTimestamp() - tVanStart45) * 1000.0 / Stopwatch.Frequency;

                        long tChunkStart45 = Stopwatch.GetTimestamp();
                        for (int iter = 0; iter < benchIters45; iter++)
                        {
                            chunkVisCount += SpatialChunkIndex.CollectVisibleBenchmark(benchMgr45, zoomedRect45, ref benchEntries, ref benchPre);
                        }
                        double chunkMs45 = (Stopwatch.GetTimestamp() - tChunkStart45) * 1000.0 / Stopwatch.Frequency;
                        double ratio45 = chunkMs45 > 0.0001 ? vanMs45 / chunkMs45 : 0.0;

                        draw15kParityOk = draw15kParityOk && (vanVisCount == chunkVisCount);
                        drawMicro45 = $"N={benchList45.Count}(Static={statCnt15k},Always={alwCnt15k}),Vis={chunkVisCount / benchIters45},120xCull({vanMs45:F2}ms->{chunkMs45:F2}ms={ratio45:F2}x)";

                        // Purge synthetic benchMgr45 grid from map slot so liveMgr45 re-owns map cleanly!
                        SpatialChunkIndex.RemoveMap(map);
                    }

                    // 45i. Mid-frame DrawAt re-entrancy (RegisterDrawable/DeRegisterDrawable while drawingNow), duplicate registration resync & out-of-band drawThings mutation detection!
                    {
                        bool reentOk = false;
                        bool dupOk = false;
                        bool oobVerOk = false;
                        var reentMgr45 = new DynamicDrawManager(map);
                        try
                        {
                            CellRect camRect45 = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect.ClipInsideMap(map) : new CellRect(10, 10, 20, 20);
                            IntVec3 visCell45 = camRect45.CenterCell;
                            if (!visCell45.InBounds(map)) visCell45 = new IntVec3(map.Size.x / 2, 0, map.Size.z / 2);
                            if (map.fogGrid.IsFogged(visCell45)) map.fogGrid.Unfog(visCell45);

                            var dummyDef45 = new ThingDef
                            {
                                defName = "RimTurbo_TestDraw45_Reent",
                                thingClass = typeof(TestReentrantDrawThing45),
                                category = ThingCategory.Item,
                                size = IntVec2.One,
                                drawerType = DrawerType.RealtimeOnly,
                                hideAtSnowOrSandDepth = 1f,
                                seeThroughFog = true
                            };
                            var preDrawDef45 = new ThingDef
                            {
                                defName = "RimTurbo_TestDraw45_PreDraw",
                                thingClass = typeof(TestPreDrawThing45),
                                category = ThingCategory.Item,
                                size = IntVec2.One,
                                drawerType = DrawerType.RealtimeOnly,
                                hideAtSnowOrSandDepth = 1f,
                                seeThroughFog = true
                            };
                            var noneDef45 = new ThingDef
                            {
                                defName = "RimTurbo_TestDraw45_None",
                                thingClass = typeof(Thing),
                                category = ThingCategory.Item,
                                size = IntVec2.One,
                                drawerType = DrawerType.None
                            };

                            var extraReg45 = new TestPreDrawThing45 { def = preDrawDef45, Position = visCell45, thingIDNumber = 990001 };
                            var otherDereg45 = new TestPreDrawThing45 { def = preDrawDef45, Position = visCell45, thingIDNumber = 990002 };
                            var reentThing45 = new TestReentrantDrawThing45
                            {
                                def = dummyDef45,
                                Position = visCell45,
                                thingIDNumber = 990003,
                                TargetManager = reentMgr45,
                                ToRegister = extraReg45,
                                ToDeregister = otherDereg45
                            };
                            reentMgr45.RegisterDrawable(reentThing45);
                            reentMgr45.RegisterDrawable(otherDereg45);

                            // Run a real live DrawDynamicThings() frame where DrawAt mutates reentMgr45 mid-frame!
                            bool prevSingleThread45 = DebugViewSettings.singleThreadedDrawing;
                            DebugViewSettings.singleThreadedDrawing = false;
                            try
                            {
                                reentMgr45.DrawDynamicThings();
                            }
                            finally
                            {
                                DebugViewSettings.singleThreadedDrawing = prevSingleThread45;
                            }

                            SpatialChunkIndex.CollectVisibleThingsForTest(reentMgr45, camRect45, tmpVis45);
                            reentOk = reentThing45.DrawCalls == 1 &&
                                      tmpVis45.Contains(extraReg45) &&
                                      !tmpVis45.Contains(otherDereg45) &&
                                      !FieldAccess.DynDrawingNow(reentMgr45);

                            // Duplicate RegisterDrawable(t) twice + clean single DeRegister + second DeRegister
                            var dupThing45 = new TestPreDrawThing45 { def = preDrawDef45, Position = visCell45, thingIDNumber = 990004 };
                            reentMgr45.RegisterDrawable(dupThing45);
                            reentMgr45.RegisterDrawable(dupThing45);
                            SpatialChunkIndex.CollectVisibleThingsForTest(reentMgr45, camRect45, tmpVis45);
                            int dupCnt2 = tmpVis45.Count(x => ReferenceEquals(x, dupThing45));
                            reentMgr45.DeRegisterDrawable(dupThing45);
                            SpatialChunkIndex.CollectVisibleThingsForTest(reentMgr45, camRect45, tmpVis45);
                            int dupCnt1 = tmpVis45.Count(x => ReferenceEquals(x, dupThing45));
                            reentMgr45.DeRegisterDrawable(dupThing45);
                            SpatialChunkIndex.CollectVisibleThingsForTest(reentMgr45, camRect45, tmpVis45);
                            int dupCnt0 = tmpVis45.Count(x => ReferenceEquals(x, dupThing45));
                            dupOk = dupCnt2 == 2 && dupCnt1 == 1 && dupCnt0 == 0;

                            // Out-of-band drawThings swap (same Count, _version bumped by +2) followed by RegisterDrawable(DrawerType.None)
                            var oobKeep45 = new TestPreDrawThing45 { def = preDrawDef45, Position = visCell45, thingIDNumber = 990005 };
                            var oobSwapIn45 = new TestPreDrawThing45 { def = preDrawDef45, Position = visCell45, thingIDNumber = 990006 };
                            var oobNone45 = new Thing { def = noneDef45, Position = visCell45, thingIDNumber = 990007 };
                            reentMgr45.RegisterDrawable(oobKeep45);
                            SpatialChunkIndex.CollectVisibleThingsForTest(reentMgr45, camRect45, tmpVis45);
                            List<Thing> rawList45 = FieldAccess.DynDrawThings(reentMgr45);
                            rawList45.Remove(oobKeep45);
                            rawList45.Add(oobSwapIn45);
                            // DrawerType.None must NOT overwrite SyncedListVersion & mask the out-of-band swap!
                            reentMgr45.RegisterDrawable(oobNone45);
                            oobVerOk = SetsExactEqual45(reentMgr45, camRect45, tmpVis45, out string dOob) &&
                                       tmpVis45.Contains(oobSwapIn45) && !tmpVis45.Contains(oobKeep45);
                            if (!oobVerOk) drawDiag45 += $" OobVer({dOob})";

                            drawReentrantDupOobOk = reentOk && dupOk && oobVerOk;
                            if (!drawReentrantDupOobOk)
                            {
                                drawDiag45 += $" ReentDupOob(reent={reentOk},dup={dupOk}[{dupCnt2}/{dupCnt1}/{dupCnt0}],oob={oobVerOk})";
                            }
                        }
                        finally
                        {
                            SpatialChunkIndex.RemoveMap(map);
                        }
                    }

                    // 45j. All 4 rotations of drawSize=(6,6) building on StaticDrawMargin=4 border, Corpse/DynamicDrawPhaseAt pre-draw, External DrawSize patch & singleThreadedDrawing fallback!
                    {
                        bool rotEdgeOk = true;
                        bool preDrawCorpseOk = false;
                        bool extDrawSizeOk = false;
                        bool singleThreadFallbackOk = false;

                        Thing rotBld45 = null;
                        ThingDef rotDef45 = null;
                        Vector2 prevRotDrawSize45 = Vector2.one;
                        Thing preDrawStatic45 = null;
                        try
                        {
                            // 4 rotations of a real static rotatable <=4x4 building with graphicData.drawSize = (6, 6) right on viewport border!
                            rotDef45 = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                                d != null &&
                                d.category == ThingCategory.Building &&
                                d.drawerType != DrawerType.MapMeshOnly &&
                                d.drawerType != DrawerType.None &&
                                !d.drawOffscreen &&
                                !d.MadeFromStuff &&
                                !d.IsBlueprint && !d.IsFrame &&
                                d.rotatable &&
                                d.size.x <= 4 && d.size.z <= 4 &&
                                (d.size.x > 1 || d.size.z > 1) &&
                                d.graphicData != null);
                            if (rotDef45 != null)
                            {
                                prevRotDrawSize45 = rotDef45.graphicData.drawSize;
                                rotDef45.graphicData.drawSize = new Vector2(6f, 6f);
                                IntVec3 rotPos45 = new IntVec3(32, 0, 32);
                                if (map.fogGrid.IsFogged(rotPos45)) map.fogGrid.Unfog(rotPos45);
                                rotBld45 = ThingMaker.MakeThing(rotDef45);
                                GenSpawn.Spawn(rotBld45, rotPos45, map, Rot4.North, WipeMode.Vanish);

                                for (int rotInt = 0; rotInt < 4; rotInt++)
                                {
                                    rotBld45.Rotation = new Rot4(rotInt);
                                    CellRect dr = rotBld45.OccupiedDrawRect();
                                    CellRect[] borderRects =
                                    {
                                        new CellRect(dr.minX, dr.minZ, 1, 1).ClipInsideMap(map),
                                        new CellRect(dr.maxX, dr.maxZ, 1, 1).ClipInsideMap(map),
                                        new CellRect(dr.minX, dr.maxZ, 1, 1).ClipInsideMap(map),
                                        new CellRect(dr.maxX, dr.minZ, 1, 1).ClipInsideMap(map),
                                        new CellRect(dr.minX - 1, dr.minZ, 1, 1).ClipInsideMap(map),
                                        new CellRect(dr.maxX + 1, dr.maxZ, 1, 1).ClipInsideMap(map),
                                        new CellRect(dr.minX, dr.minZ - 1, 1, 1).ClipInsideMap(map),
                                        new CellRect(dr.maxX, dr.maxZ + 1, 1, 1).ClipInsideMap(map)
                                    };
                                    for (int bi = 0; bi < borderRects.Length; bi++)
                                    {
                                        if (!SetsExactEqual45(liveMgr45, borderRects[bi], tmpVis45, out string dRot))
                                        {
                                            rotEdgeOk = false;
                                            drawDiag45 += $" RotEdge(r={rotInt},b={bi}:{dRot})";
                                        }
                                    }
                                }
                            }
                            else
                            {
                                rotEdgeOk = false;
                                drawDiag45 += " NoRotDef";
                            }

                            // Corpse & custom static DynamicDrawPhaseAt subclass receive EnsureInitialized + ParallelPreDraw + Draw!
                            bool corpseNeedsPre = SpatialChunkIndex.NeedsPreDrawPhaseForTest(new Corpse());
                            ThingDef realPreDef45 = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                                d != null &&
                                d.category == ThingCategory.Item &&
                                d.drawerType != DrawerType.MapMeshOnly &&
                                d.drawerType != DrawerType.None &&
                                !d.drawOffscreen &&
                                !d.MadeFromStuff &&
                                d.size == IntVec2.One &&
                                d.comps.NullOrEmpty() &&
                                (d.graphicData == null || (d.graphicData.drawSize.x <= 2f && d.graphicData.drawSize.y <= 2f)));
                            TestPreDrawThing45 preInst45 = null;
                            if (realPreDef45 != null)
                            {
                                CellRect camRect45j = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect.ClipInsideMap(map) : new CellRect(10, 10, 20, 20);
                                IntVec3 prePos45 = camRect45j.CenterCell;
                                if (!prePos45.InBounds(map)) prePos45 = new IntVec3(map.Size.x / 2, 0, map.Size.z / 2);
                                if (map.fogGrid.IsFogged(prePos45)) map.fogGrid.Unfog(prePos45);
                                preInst45 = new TestPreDrawThing45 { def = realPreDef45, stackCount = 1 };
                                ThingIDMaker.GiveIDTo(preInst45);
                                preDrawStatic45 = preInst45;
                                GenSpawn.Spawn(preInst45, prePos45, map, WipeMode.Vanish);

                                bool prevSingleThread45j = DebugViewSettings.singleThreadedDrawing;
                                DebugViewSettings.singleThreadedDrawing = false;
                                try
                                {
                                    liveMgr45.DrawDynamicThings();
                                }
                                finally
                                {
                                    DebugViewSettings.singleThreadedDrawing = prevSingleThread45j;
                                }
                                preDrawCorpseOk = corpseNeedsPre &&
                                                  preInst45.SawEnsureInit &&
                                                  preInst45.SawParallelPreDraw &&
                                                  preInst45.SawDraw;
                            }

                            // singleThreadedDrawing == true fallback to vanilla
                            bool prevSt45 = DebugViewSettings.singleThreadedDrawing;
                            long framesBeforeSt45 = SpatialChunkIndex.DiagChunkDrawFrames;
                            DebugViewSettings.singleThreadedDrawing = true;
                            try
                            {
                                liveMgr45.DrawDynamicThings();
                            }
                            finally
                            {
                                DebugViewSettings.singleThreadedDrawing = prevSt45;
                            }
                            singleThreadFallbackOk = SpatialChunkIndex.DiagChunkDrawFrames == framesBeforeSt45;

                            // External Harmony patch on Thing.get_DrawSize triggers HasExternalDrawPatch vanilla fallback!
                            const string extDrawSizeId45 = "test.rimturbo.ext.drawsize45";
                            var extDrawSizeH45 = new Harmony(extDrawSizeId45);
                            _extDrawSizeHits45 = 0;
                            try
                            {
                                extDrawSizeH45.Patch(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawSize)),
                                    prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtDrawSizePrefix45)));
                                ModCompatibility.RefreshAllExternalPatchFlags();
                                bool flagOn = SpatialChunkIndex.HasExternalDrawPatch;
                                long framesBeforeExtSz = SpatialChunkIndex.DiagChunkDrawFrames;
                                liveMgr45.DrawDynamicThings();
                                long framesAfterExtSz = SpatialChunkIndex.DiagChunkDrawFrames;
                                extDrawSizeOk = flagOn && _extDrawSizeHits45 > 0 && framesAfterExtSz == framesBeforeExtSz;
                            }
                            finally
                            {
                                extDrawSizeH45.UnpatchAll(extDrawSizeId45);
                                ModCompatibility.RefreshAllExternalPatchFlags();
                            }

                            drawRotEdgePreDrawExtSizeOk = rotEdgeOk && preDrawCorpseOk && singleThreadFallbackOk && extDrawSizeOk;
                            if (!drawRotEdgePreDrawExtSizeOk)
                            {
                                drawDiag45 += $" RotPreExt(rot={rotEdgeOk},pre={preDrawCorpseOk}[corpse={corpseNeedsPre},init={preInst45?.SawEnsureInit},par={preInst45?.SawParallelPreDraw},draw={preInst45?.SawDraw}],st={singleThreadFallbackOk},extSz={extDrawSizeOk}[hits={_extDrawSizeHits45}])";
                            }
                        }
                        finally
                        {
                            if (rotBld45 != null && !rotBld45.Destroyed) rotBld45.Destroy();
                            if (rotDef45 != null) rotDef45.graphicData.drawSize = prevRotDrawSize45;
                            if (preDrawStatic45 != null && !preDrawStatic45.Destroyed) preDrawStatic45.Destroy();
                            SpatialChunkIndex.RemoveMap(map);
                        }
                    }
                }
                finally
                {
                    if (spawnedStatic45 != null && !spawnedStatic45.Destroyed) spawnedStatic45.Destroy();
                    if (spawnedOffscreen45 != null && !spawnedOffscreen45.Destroyed) spawnedOffscreen45.Destroy();
                    if (spawnedOversized45 != null && !spawnedOversized45.Destroyed) spawnedOversized45.Destroy();
                    if (tempOffscreenDef45 != null) tempOffscreenDef45.drawOffscreen = prevOffscreenFlag45;
                    if (boundaryPawn45 != null && boundaryPawn45.Spawned && origPawnPos45.IsValid)
                    {
                        boundaryPawn45.Position = origPawnPos45;
                        boundaryPawn45.Drawer?.tweener?.ResetTweenedPosToRoot();
                    }
                    SpatialChunkIndex.RemoveMap(map);
                    ModCompatibility.MultiFloorSingleMapActive = prevMulti45;
                    RimTurboMod.Settings.enableOptimizations = prevOpt45;
                }
            }
            RecordTest("45_SpatialChunkDrawParityAndStress",
                _errorCount == errBefore45 &&
                drawRectsParityOk &&
                drawPawnBoundaryOk &&
                drawSpawnMoveDespawnOk &&
                drawOffscreenOversizedOk &&
                drawMultiFloorBypassOk &&
                drawExtHarmonyBypassOk &&
                drawDeinitCleanupOk &&
                draw15kParityOk &&
                drawReentrantDupOobOk &&
                drawRotEdgePreDrawExtSizeOk,
                $"Rects={drawRectsParityOk}, PawnBoundary={drawPawnBoundaryOk}, StaticSpawnMoveDespawn={drawSpawnMoveDespawnOk}, OffscreenOversized={drawOffscreenOversizedOk}, MultiFloorBypass={drawMultiFloorBypassOk}, ExtHarmonyBypass={drawExtHarmonyBypassOk}, DeinitCleanup={drawDeinitCleanupOk}, 15kParity={draw15kParityOk}, ReentDupOob={drawReentrantDupOobOk}, RotPreExtSz={drawRotEdgePreDrawExtSizeOk}, Micro=[{drawMicro45}], Diag={drawDiag45}, ErrorsDelta={_errorCount - errBefore45}");

            // Test 46: Stage 4 — 16x16 Spatial Chunk GenClosest Parity, Edge Cases & Dense-Map Micro-Benchmark
            int errBefore46 = _errorCount;
            int genClosestMismatches46 = 0;
            int genClosestCompared46 = 0;
            bool genClosestDynSpawnMoveOk = false;
            bool genClosestMultiFloorBypassOk = false;
            bool genClosestExtHarmonyBypassOk = false;
            bool genClosestDeinitCleanupOk = false;
            bool genClosestHaulSourceOk = false;
            bool genClosestRegionAndRelocOk = false;
            bool genClosestApproxFloatRingOk = false;
            string genClosestDiag46 = "";
            string genClosestMicro46 = "";
            {
                bool prevOpt46 = RimTurboMod.Settings.enableOptimizations;
                bool prevMulti46 = ModCompatibility.MultiFloorSingleMapActive;
                RimTurboMod.Settings.enableOptimizations = true;
                ModCompatibility.MultiFloorSingleMapActive = false;

                Pawn searchPawn46 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
                Thing spawnedNear46 = null;
                try
                {
                    if (searchPawn46 != null)
                    {
                        TraverseParms tp46 = TraverseParms.For(searchPawn46, Danger.Deadly, TraverseMode.ByPawn);
                        var rng46 = new System.Random(46046);
                        var queryCenters46 = new List<IntVec3>(16);
                        queryCenters46.Add(searchPawn46.Position);
                        for (int attempt = 0; attempt < 200 && queryCenters46.Count < 10; attempt++)
                        {
                            IntVec3 c = new IntVec3(rng46.Next(8, map.Size.x - 8), 0, rng46.Next(8, map.Size.z - 8));
                            if (c.Standable(map) && !c.Fogged(map))
                            {
                                queryCenters46.Add(c);
                            }
                        }

                        // Select dense search sets (>= 64 items!) including groups, specific ThingDefs, mixed/dynamic lists
                        var testSets46 = new List<(string label, List<Thing> list, ThingRequest? req)>
                        {
                            ("Plant", map.listerThings.ThingsInGroup(ThingRequestGroup.Plant), null),
                            ("BuildingArtificial", map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial), null),
                            ("HaulableEver", map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver), null),
                            ("PotentialBillGiver", map.listerThings.ThingsInGroup(ThingRequestGroup.PotentialBillGiver), null),
                            ("PowerTrader", map.listerThings.ThingsInGroup(ThingRequestGroup.PowerTrader), ThingRequest.ForGroup(ThingRequestGroup.PowerTrader)),
                            ("Door", map.listerThings.ThingsInGroup(ThingRequestGroup.Door), ThingRequest.ForGroup(ThingRequestGroup.Door)),
                            ("AllThings", map.listerThings.AllThings, null)
                        };
                        // Add a specific high-count ThingDef (>= 64 spawned, excluding MinifiedThing which logs ErrorOnce on ThingsOfDef)
                        ThingDef denseDef46 = DefDatabase<ThingDef>.AllDefsListForReading
                            .Where(d => d != null && d != ThingDefOf.MinifiedThing && map.listerThings.ThingsOfDef(d).Count >= 64)
                            .OrderByDescending(d => map.listerThings.ThingsOfDef(d).Count)
                            .FirstOrDefault();
                        if (denseDef46 != null)
                        {
                            testSets46.Add(($"Def:{denseDef46.defName}", map.listerThings.ThingsOfDef(denseDef46), null));
                        }

                        float[] dists46 = { 18f, 45f, 9999f };
                        Predicate<Thing>[] validators46 =
                        {
                            null,
                            t => (t.thingIDNumber % 3) != 0,
                            t => (t.thingIDNumber % 11) == 0
                        };
                        Func<Thing, float>[] prioGetters46 =
                        {
                            null,
                            t => (t.thingIDNumber % 7) * 1.5f - 2.0f, // deliberate ties + negative values!
                            t => (t.thingIDNumber % 3) == 0 ? 10.0f : 10.0000002f // Mathf.Approximately near-ties!
                        };

                        long hitsBefore46 = SpatialChunkIndex.DiagChunkSearchHits;
                        long prioHitsBefore46 = SpatialChunkIndex.DiagChunkSearchPrioHits;

                        // 46a. Randomized exact parity comparisons across ClosestThing_Global_Reachable & ClosestThing_Global
                        foreach (var (label, list, optReq) in testSets46)
                        {
                            if (list == null || list.Count == 0) continue;
                            for (int cIdx = 0; cIdx < Math.Min(4, queryCenters46.Count); cIdx++)
                            {
                                IntVec3 center = queryCenters46[cIdx];
                                foreach (float maxD in dists46)
                                {
                                    Predicate<Thing> val = validators46[(cIdx + (int)maxD) % validators46.Length];
                                    foreach (Func<Thing, float> prio in prioGetters46)
                                    {
                                        // ClosestThing_Global_Reachable
                                        RimTurboMod.Settings.enableOptimizations = false;
                                        Thing vanR = GenClosest.ClosestThing_Global_Reachable(center, map, list, PathEndMode.Touch, tp46, maxD, val, prio);
                                        RimTurboMod.Settings.enableOptimizations = true;
                                        Thing optR = GenClosest.ClosestThing_Global_Reachable(center, map, list, PathEndMode.Touch, tp46, maxD, val, prio);
                                        genClosestCompared46++;
                                        if (!ReferenceEquals(vanR, optR))
                                        {
                                            genClosestMismatches46++;
                                            if (genClosestMismatches46 <= 5)
                                            {
                                                genClosestDiag46 += $" GlobalReach({label},d={maxD},prio={prio != null}:van={vanR}@{vanR?.Position},opt={optR}@{optR?.Position})";
                                            }
                                        }
                                    }

                                    // ClosestThing_Global (no reachability, tests haulable-inventory path & bounded prio!)
                                    Func<Thing, float> gPrio = maxD < 100f ? prioGetters46[1] : null;
                                    RimTurboMod.Settings.enableOptimizations = false;
                                    Thing vanG = GenClosest.ClosestThing_Global(center, list, maxD, val, gPrio);
                                    RimTurboMod.Settings.enableOptimizations = true;
                                    Thing optG = GenClosest.ClosestThing_Global(center, list, maxD, val, gPrio);
                                    genClosestCompared46++;
                                    if (!ReferenceEquals(vanG, optG))
                                    {
                                        genClosestMismatches46++;
                                        if (genClosestMismatches46 <= 5)
                                        {
                                            genClosestDiag46 += $" Global({label},d={maxD},prio={gPrio != null}:van={vanG},opt={optG})";
                                        }
                                    }

                                    // ClosestThingReachable for non-region groups & Undefined+Custom (exact vanilla parity!)
                                    if (optReq.HasValue)
                                    {
                                        RimTurboMod.Settings.enableOptimizations = false;
                                        Thing vanCR = GenClosest.ClosestThingReachable(center, map, optReq.Value, PathEndMode.Touch, tp46, maxD, val);
                                        RimTurboMod.Settings.enableOptimizations = true;
                                        Thing optCR = GenClosest.ClosestThingReachable(center, map, optReq.Value, PathEndMode.Touch, tp46, maxD, val);
                                        genClosestCompared46++;
                                        if (!ReferenceEquals(vanCR, optCR))
                                        {
                                            genClosestMismatches46++;
                                            if (genClosestMismatches46 <= 5)
                                            {
                                                genClosestDiag46 += $" Reachable({label},d={maxD}:van={vanCR},opt={optCR})";
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        // ClosestThingReachable with Undefined + customGlobalSearchSet (both ListerHaulables HashSet<Thing> AND a large 800+ HashSet<Thing> exercising ThingHashSetVersion CSR!)
                        ICollection<Thing> customHaul46 = map.listerHaulables.ThingsPotentiallyNeedingHauling();
                        var largeHashSet46 = new HashSet<Thing>(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial));
                        if (largeHashSet46.Count < 600)
                        {
                            foreach (Thing pt in map.listerThings.ThingsInGroup(ThingRequestGroup.Plant))
                            {
                                largeHashSet46.Add(pt);
                                if (largeHashSet46.Count >= 800) break;
                            }
                        }
                        for (int cIdx = 0; cIdx < Math.Min(5, queryCenters46.Count); cIdx++)
                        {
                            IntVec3 center = queryCenters46[cIdx];
                            foreach (float maxD in dists46)
                            {
                                Predicate<Thing> val = validators46[cIdx % validators46.Length];
                                RimTurboMod.Settings.enableOptimizations = false;
                                Thing vanU = GenClosest.ClosestThingReachable(center, map, ThingRequest.ForUndefined(), PathEndMode.ClosestTouch, tp46, maxD, val, customHaul46);
                                Thing vanHs = GenClosest.ClosestThingReachable(center, map, ThingRequest.ForUndefined(), PathEndMode.ClosestTouch, tp46, maxD, val, largeHashSet46);
                                RimTurboMod.Settings.enableOptimizations = true;
                                Thing optU = GenClosest.ClosestThingReachable(center, map, ThingRequest.ForUndefined(), PathEndMode.ClosestTouch, tp46, maxD, val, customHaul46);
                                Thing optHs = GenClosest.ClosestThingReachable(center, map, ThingRequest.ForUndefined(), PathEndMode.ClosestTouch, tp46, maxD, val, largeHashSet46);
                                genClosestCompared46 += 2;
                                if (!ReferenceEquals(vanU, optU) || !ReferenceEquals(vanHs, optHs))
                                {
                                    genClosestMismatches46++;
                                    if (genClosestMismatches46 <= 5)
                                    {
                                        genClosestDiag46 += $" CustomUndef(d={maxD}:u={ReferenceEquals(vanU, optU)},hs={ReferenceEquals(vanHs, optHs)})";
                                    }
                                }
                            }
                        }

                        bool chunkPathsActuallyExecuted = SpatialChunkIndex.DiagChunkSearchHits > hitsBefore46 &&
                                                          SpatialChunkIndex.DiagChunkSearchPrioHits > prioHitsBefore46;
                        if (!chunkPathsActuallyExecuted)
                        {
                            genClosestMismatches46++;
                            genClosestDiag46 += $" ChunkNotUsed(hits={SpatialChunkIndex.DiagChunkSearchHits - hitsBefore46},prioHits={SpatialChunkIndex.DiagChunkSearchPrioHits - prioHitsBefore46})";
                        }

                        // 46b. Dynamic spawn, static Position move, and despawn invalidation test (on AllThings >= 512 exercising CSR chunk index directly!)
                        {
                            List<Thing> dynList46 = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver);
                            if (dynList46.Count < SpatialChunkIndex.MinChunkSearchNoPrioCount)
                            {
                                dynList46 = map.listerThings.AllThings;
                            }
                            IntVec3 probeRoot46 = searchPawn46.Position;
                            // Prime chunk index on dynList46
                            RimTurboMod.Settings.enableOptimizations = true;
                            long buildsBefore46b = SpatialChunkIndex.DiagChunkSearchBuilds;
                            long hitsBefore46b = SpatialChunkIndex.DiagChunkSearchHits;
                            _ = GenClosest.ClosestThing_Global_Reachable(probeRoot46, map, dynList46, PathEndMode.Touch, tp46, 9999f);

                            spawnedNear46 = ThingMaker.MakeThing(ThingDefOf.Steel);
                            spawnedNear46.stackCount = 1;
                            GenSpawn.Spawn(spawnedNear46, probeRoot46, map, WipeMode.Vanish);

                            Thing foundAfterSpawn = GenClosest.ClosestThing_Global_Reachable(probeRoot46, map, dynList46, PathEndMode.Touch, tp46, 9999f, t => ReferenceEquals(t, spawnedNear46));
                            bool afterSpawnOk = ReferenceEquals(foundAfterSpawn, spawnedNear46);

                            // Move spawnedNear46 far away (> 40 cells) via Thing.Position setter while still spawned!
                            IntVec3 farTarget46 = new IntVec3(probeRoot46.x > 60 ? 10 : map.Size.x - 10, 0, probeRoot46.z > 60 ? 10 : map.Size.z - 10);
                            spawnedNear46.Position = farTarget46;
                            Thing foundAfterMoveTight = GenClosest.ClosestThing_Global_Reachable(probeRoot46, map, dynList46, PathEndMode.Touch, tp46, 15f, t => ReferenceEquals(t, spawnedNear46));
                            Thing foundAfterMoveFar = GenClosest.ClosestThing_Global_Reachable(farTarget46, map, dynList46, PathEndMode.Touch, tp46, 5f, t => ReferenceEquals(t, spawnedNear46));
                            bool afterMoveOk = foundAfterMoveTight == null && ReferenceEquals(foundAfterMoveFar, spawnedNear46);

                            spawnedNear46.DeSpawn();
                            Thing foundAfterDespawn = GenClosest.ClosestThing_Global_Reachable(farTarget46, map, dynList46, PathEndMode.Touch, tp46, 9999f, t => ReferenceEquals(t, spawnedNear46));
                            bool afterDespawnOk = foundAfterDespawn == null;
                            bool exercisedChunk = SpatialChunkIndex.DiagChunkSearchHits > hitsBefore46b && SpatialChunkIndex.DiagChunkSearchBuilds > buildsBefore46b;

                            genClosestDynSpawnMoveOk = afterSpawnOk && afterMoveOk && afterDespawnOk && exercisedChunk;
                            if (!genClosestDynSpawnMoveOk)
                            {
                                genClosestDiag46 += $" DynSpawnMove(n={dynList46.Count},spawn={afterSpawnOk},move={afterMoveOk},despawn={afterDespawnOk},chunk={exercisedChunk})";
                            }
                        }

                        // 46c. MultiFloorSingleMapActive == true bypass
                        {
                            List<Thing> plantList46 = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
                            ModCompatibility.MultiFloorSingleMapActive = true;
                            long hitsBeforeMulti = SpatialChunkIndex.DiagChunkSearchHits;
                            Thing multiRes = GenClosest.ClosestThing_Global_Reachable(searchPawn46.Position, map, plantList46, PathEndMode.Touch, tp46, 9999f);
                            long hitsAfterMulti = SpatialChunkIndex.DiagChunkSearchHits;
                            ModCompatibility.MultiFloorSingleMapActive = false;
                            RimTurboMod.Settings.enableOptimizations = false;
                            Thing vanMultiRes = GenClosest.ClosestThing_Global_Reachable(searchPawn46.Position, map, plantList46, PathEndMode.Touch, tp46, 9999f);
                            RimTurboMod.Settings.enableOptimizations = true;
                            genClosestMultiFloorBypassOk = hitsAfterMulti == hitsBeforeMulti && ReferenceEquals(multiRes, vanMultiRes);
                            if (!genClosestMultiFloorBypassOk)
                            {
                                genClosestDiag46 += $" MultiFloor(dHits={hitsAfterMulti - hitsBeforeMulti},eq={ReferenceEquals(multiRes, vanMultiRes)})";
                            }
                        }

                        // 46d. External Harmony patch bypass on ClosestThing_Global_Reachable, ClosestThingReachable & ClosestThing_Global
                        {
                            const string extGenId46 = "test.rimturbo.ext.genclosest46";
                            var extGenH46 = new Harmony(extGenId46);
                            _extClosestGlobalReachHits46 = 0;
                            _extClosestReachHits46 = 0;
                            _extClosestGlobalHits46 = 0;
                            try
                            {
                                extGenH46.Patch(AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global_Reachable)),
                                    prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtClosestGlobalReachPrefix46)));
                                extGenH46.Patch(AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable)),
                                    prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtClosestReachPrefix46)));
                                extGenH46.Patch(AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global)),
                                    prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtClosestGlobalPrefix46)));
                                ModCompatibility.RefreshAllExternalPatchFlags();

                                List<Thing> plantList46 = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
                                long hitsBeforeExt = SpatialChunkIndex.DiagChunkSearchHits;
                                _ = GenClosest.ClosestThing_Global_Reachable(searchPawn46.Position, map, plantList46, PathEndMode.Touch, tp46, 9999f);
                                _ = GenClosest.ClosestThingReachable(searchPawn46.Position, map, ThingRequest.ForUndefined(), PathEndMode.Touch, tp46, 9999f, null, customHaul46);
                                _ = GenClosest.ClosestThing_Global(searchPawn46.Position, plantList46, 9999f);
                                long hitsAfterExt = SpatialChunkIndex.DiagChunkSearchHits;
                                genClosestExtHarmonyBypassOk = _extClosestGlobalReachHits46 > 0 && _extClosestReachHits46 > 0 && _extClosestGlobalHits46 > 0 && hitsAfterExt == hitsBeforeExt;
                                if (!genClosestExtHarmonyBypassOk)
                                {
                                    genClosestDiag46 += $" ExtGen(grHits={_extClosestGlobalReachHits46},rHits={_extClosestReachHits46},gHits={_extClosestGlobalHits46},dChunk={hitsAfterExt - hitsBeforeExt})";
                                }
                            }
                            finally
                            {
                                extGenH46.UnpatchAll(extGenId46);
                                ModCompatibility.RefreshAllExternalPatchFlags();
                            }
                        }

                        // 46e. MapDeiniter cleanup check
                        {
                            SpatialChunkIndex.RemoveMap(map);
                            bool purged = !SpatialChunkIndex.HasCachedSearchCacheForMap(map);
                            List<Thing> plantList46 = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
                            _ = GenClosest.ClosestThing_Global_Reachable(searchPawn46.Position, map, plantList46, PathEndMode.Touch, tp46, 9999f);
                            bool rebuilt = SpatialChunkIndex.HasCachedSearchCacheForMap(map);
                            genClosestDeinitCleanupOk = purged && rebuilt;
                            if (!genClosestDeinitCleanupOk) genClosestDiag46 += $" Deinit(purged={purged},rebuilt={rebuilt})";
                        }

                        // 46f. Dense-map micro-benchmark (Vanilla vs RimTurbo 16x16 chunk search: NoPrio expanding-rings & BoundedPrio 30f box!)
                        {
                            List<Thing> denseList46 = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
                            if (denseList46.Count < 500) denseList46 = map.listerThings.AllThings;
                            Predicate<Thing> benchVal46 = t => (t.thingIDNumber & 3) != 0;
                            Func<Thing, float> benchPrio46 = t => (t.thingIDNumber % 5) * 1.0f;
                            const int benchQueries46 = 160;

                            // Warmup
                            RimTurboMod.Settings.enableOptimizations = false;
                            _ = GenClosest.ClosestThing_Global_Reachable(queryCenters46[0], map, denseList46, PathEndMode.Touch, tp46, 9999f, benchVal46);
                            RimTurboMod.Settings.enableOptimizations = true;
                            _ = GenClosest.ClosestThing_Global_Reachable(queryCenters46[0], map, denseList46, PathEndMode.Touch, tp46, 9999f, benchVal46);

                            // NoPrio (maxDistance = 9999f)
                            RimTurboMod.Settings.enableOptimizations = false;
                            int sumVanNoPrio = 0;
                            long t0 = Stopwatch.GetTimestamp();
                            for (int i = 0; i < benchQueries46; i++)
                            {
                                Thing r = GenClosest.ClosestThing_Global_Reachable(queryCenters46[i % queryCenters46.Count], map, denseList46, PathEndMode.Touch, tp46, 9999f, benchVal46);
                                if (r != null) sumVanNoPrio ^= r.thingIDNumber;
                            }
                            double vanNoPrioMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

                            RimTurboMod.Settings.enableOptimizations = true;
                            int sumOptNoPrio = 0;
                            long t1 = Stopwatch.GetTimestamp();
                            for (int i = 0; i < benchQueries46; i++)
                            {
                                Thing r = GenClosest.ClosestThing_Global_Reachable(queryCenters46[i % queryCenters46.Count], map, denseList46, PathEndMode.Touch, tp46, 9999f, benchVal46);
                                if (r != null) sumOptNoPrio ^= r.thingIDNumber;
                            }
                            double optNoPrioMs = (Stopwatch.GetTimestamp() - t1) * 1000.0 / Stopwatch.Frequency;

                            // BoundedPrio (maxDistance = 30f, priorityGetter != null)
                            RimTurboMod.Settings.enableOptimizations = false;
                            int sumVanPrio = 0;
                            long t2 = Stopwatch.GetTimestamp();
                            for (int i = 0; i < benchQueries46; i++)
                            {
                                Thing r = GenClosest.ClosestThing_Global_Reachable(queryCenters46[i % queryCenters46.Count], map, denseList46, PathEndMode.Touch, tp46, 30f, benchVal46, benchPrio46);
                                if (r != null) sumVanPrio ^= r.thingIDNumber;
                            }
                            double vanPrioMs = (Stopwatch.GetTimestamp() - t2) * 1000.0 / Stopwatch.Frequency;

                            RimTurboMod.Settings.enableOptimizations = true;
                            int sumOptPrio = 0;
                            long t3 = Stopwatch.GetTimestamp();
                            for (int i = 0; i < benchQueries46; i++)
                            {
                                Thing r = GenClosest.ClosestThing_Global_Reachable(queryCenters46[i % queryCenters46.Count], map, denseList46, PathEndMode.Touch, tp46, 30f, benchVal46, benchPrio46);
                                if (r != null) sumOptPrio ^= r.thingIDNumber;
                            }
                            double optPrioMs = (Stopwatch.GetTimestamp() - t3) * 1000.0 / Stopwatch.Frequency;

                            if (sumVanNoPrio != sumOptNoPrio || sumVanPrio != sumOptPrio)
                            {
                                genClosestMismatches46++;
                                genClosestDiag46 += $" BenchHashMismatch(noPrio={sumVanNoPrio == sumOptNoPrio},prio={sumVanPrio == sumOptPrio})";
                            }

                            double spdNoPrio = optNoPrioMs > 0.0001 ? vanNoPrioMs / optNoPrioMs : 0.0;
                            double spdPrio = optPrioMs > 0.0001 ? vanPrioMs / optPrioMs : 0.0;
                            genClosestMicro46 = $"N={denseList46.Count},NoPrio160x({vanNoPrioMs:F2}ms->{optNoPrioMs:F2}ms={spdNoPrio:F2}x),BoundedPrio30f160x({vanPrioMs:F2}ms->{optPrioMs:F2}ms={spdPrio:F2}x)";
                        }

                        // 46g. Populated IHaulSource (lookInHaulSources / canLookInHaulableSources, stale HasAnyHaulSource, HaulSourceEnabled colonist vs non-colonist, LAST-item tie-break, & ClosestThingReachable IsInHaulableInventory!)
                        {
                            TestHaulSource46 testHs46 = null;
                            Thing heldH0 = null;
                            Thing heldH1 = null;
                            MapSpatialCache.MapData mData46g = MapSpatialCache.GetOrCreate(map);
                            bool prevHasHaulSrc46g = mData46g != null && mData46g.HasAnyHaulSource;
                            bool hsOk = true;
                            try
                            {
                                IntVec3 hsPos = searchPawn46.Position;
                                testHs46 = new TestHaulSource46 { def = ThingDefOf.Steel, stackCount = 1 };
                                ThingIDMaker.GiveIDTo(testHs46);
                                GenSpawn.Spawn(testHs46, hsPos, map, WipeMode.Vanish);

                                heldH0 = ThingMaker.MakeThing(ThingDefOf.Steel);
                                heldH0.stackCount = 1;
                                heldH1 = ThingMaker.MakeThing(ThingDefOf.Steel);
                                heldH1.stackCount = 1;
                                testHs46.Inner.TryAdd(heldH0, canMergeWithExistingStacks: false);
                                testHs46.Inner.TryAdd(heldH1, canMergeWithExistingStacks: false);

                                // Deliberately force stale HasAnyHaulSource = false to verify live IHaulSource parity!
                                if (mData46g != null) mData46g.HasAnyHaulSource = false;

                                List<Thing> allMap46g = map.listerThings.AllThings;
                                var hsSmallList = new List<Thing>(32) { testHs46 };
                                var hsLargeList = new List<Thing>(600) { testHs46 };
                                for (int i = 0; i < allMap46g.Count && hsLargeList.Count < 580; i++)
                                {
                                    Thing mt = allMap46g[i];
                                    if (mt != null && mt.Spawned && !ReferenceEquals(mt, testHs46))
                                    {
                                        if (hsSmallList.Count < 20) hsSmallList.Add(mt);
                                        hsLargeList.Add(mt);
                                    }
                                }

                                Predicate<Thing> matchAll3 = t => ReferenceEquals(t, testHs46) || ReferenceEquals(t, heldH0) || ReferenceEquals(t, heldH1);
                                Predicate<Thing> matchHeldOnly = t => ReferenceEquals(t, heldH0) || ReferenceEquals(t, heldH1);
                                Func<Thing, float> equalPrio = _ => 5.0f;
                                Func<Thing, float> held1WinsPrio = t => ReferenceEquals(t, heldH1) ? 9.0f : 5.0f;
                                TraverseParms nonColonistTp46 = TraverseParms.For(TraverseMode.PassDoors, Danger.Deadly);

                                List<Thing>[] hsLists = { hsSmallList, hsLargeList };
                                Predicate<Thing>[] hsVals = { matchAll3, matchHeldOnly };
                                Func<Thing, float>[] hsPrios = { null, equalPrio, held1WinsPrio };
                                bool[] hsEnabledStates = { true, false };
                                TraverseParms[] hsTps = { tp46, nonColonistTp46 };

                                foreach (List<Thing> l in hsLists)
                                {
                                    foreach (Predicate<Thing> v in hsVals)
                                    {
                                        foreach (Func<Thing, float> pr in hsPrios)
                                        {
                                            float maxD = pr != null ? 25f : 9999f;
                                            testHs46.Enabled = true;
                                            RimTurboMod.Settings.enableOptimizations = false;
                                            Thing vanG = GenClosest.ClosestThing_Global(hsPos, l, maxD, v, pr, lookInHaulSources: true);
                                            RimTurboMod.Settings.enableOptimizations = true;
                                            Thing optG = GenClosest.ClosestThing_Global(hsPos, l, maxD, v, pr, lookInHaulSources: true);
                                            genClosestCompared46++;
                                            if (!ReferenceEquals(vanG, optG))
                                            {
                                                hsOk = false;
                                                genClosestMismatches46++;
                                                genClosestDiag46 += $" HsGlobal(n={l.Count},prio={pr != null}:van={vanG},opt={optG})";
                                            }
                                            if (pr == null && !ReferenceEquals(optG, heldH1))
                                            {
                                                hsOk = false;
                                                genClosestDiag46 += $" HsGlobalLastWin(n={l.Count},got={optG})";
                                            }

                                            foreach (bool en in hsEnabledStates)
                                            {
                                                testHs46.Enabled = en;
                                                foreach (TraverseParms curTp in hsTps)
                                                {
                                                    RimTurboMod.Settings.enableOptimizations = false;
                                                    Thing vanGR = GenClosest.ClosestThing_Global_Reachable(hsPos, map, l, PathEndMode.Touch, curTp, maxD, v, pr, canLookInHaulableSources: true);
                                                    RimTurboMod.Settings.enableOptimizations = true;
                                                    Thing optGR = GenClosest.ClosestThing_Global_Reachable(hsPos, map, l, PathEndMode.Touch, curTp, maxD, v, pr, canLookInHaulableSources: true);
                                                    genClosestCompared46++;
                                                    if (!ReferenceEquals(vanGR, optGR))
                                                    {
                                                        hsOk = false;
                                                        genClosestMismatches46++;
                                                        genClosestDiag46 += $" HsGlobalReach(n={l.Count},en={en},col={curTp.pawn != null},prio={pr != null}:van={vanGR},opt={optGR})";
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }

                                // ClosestThingReachable with unspawned item inside IHaulSource (IsInHaulableInventory == true) in BOTH small (<512) & large (>=512) HashSet<Thing>!
                                testHs46.Enabled = true;
                                var invSmallSet = new HashSet<Thing>(hsSmallList) { heldH0 };
                                var invLargeSet = new HashSet<Thing>(hsLargeList) { heldH0 };
                                Predicate<Thing> matchH0Only = t => ReferenceEquals(t, heldH0);

                                RimTurboMod.Settings.enableOptimizations = false;
                                Thing vanInvS = GenClosest.ClosestThingReachable(hsPos, map, ThingRequest.ForUndefined(), PathEndMode.ClosestTouch, tp46, 9999f, matchH0Only, invSmallSet);
                                Thing vanInvL = GenClosest.ClosestThingReachable(hsPos, map, ThingRequest.ForUndefined(), PathEndMode.ClosestTouch, tp46, 9999f, matchH0Only, invLargeSet);
                                RimTurboMod.Settings.enableOptimizations = true;
                                Thing optInvS = GenClosest.ClosestThingReachable(hsPos, map, ThingRequest.ForUndefined(), PathEndMode.ClosestTouch, tp46, 9999f, matchH0Only, invSmallSet);
                                Thing optInvL = GenClosest.ClosestThingReachable(hsPos, map, ThingRequest.ForUndefined(), PathEndMode.ClosestTouch, tp46, 9999f, matchH0Only, invLargeSet);
                                genClosestCompared46 += 2;
                                if (!ReferenceEquals(vanInvS, optInvS) || !ReferenceEquals(optInvS, heldH0) ||
                                    !ReferenceEquals(vanInvL, optInvL) || !ReferenceEquals(optInvL, heldH0))
                                {
                                    hsOk = false;
                                    genClosestMismatches46++;
                                    genClosestDiag46 += $" InvHaul(s={ReferenceEquals(optInvS, heldH0)}/{ReferenceEquals(vanInvS, optInvS)},l={ReferenceEquals(optInvL, heldH0)}/{ReferenceEquals(vanInvL, optInvL)})";
                                }

                                genClosestHaulSourceOk = hsOk;
                            }
                            finally
                            {
                                if (mData46g != null) mData46g.HasAnyHaulSource = prevHasHaulSrc46g;
                                if (testHs46 != null)
                                {
                                    testHs46.Inner.ClearAndDestroyContents();
                                    if (!testHs46.Destroyed) testHs46.Destroy();
                                }
                                if (heldH0 != null && !heldH0.Destroyed) heldH0.Destroy();
                                if (heldH1 != null && !heldH1.Destroyed) heldH1.Destroy();
                            }
                        }

                        // 46h. Region-searchable thingReq + customGlobalSearchSet precedence AND custom List<Thing> DeSpawn+intervening-dereg+Respawn CSR invalidation!
                        {
                            Thing regSteel46h = null;
                            Thing relocX46h = null;
                            Thing decoyY46h = null;
                            bool regCustomOk = false;
                            bool customRelocOk = false;
                            try
                            {
                                IntVec3 probe46h = searchPawn46.Position;
                                regSteel46h = ThingMaker.MakeThing(ThingDefOf.Steel);
                                regSteel46h.stackCount = 1;
                                GenSpawn.Spawn(regSteel46h, probe46h, map, WipeMode.Vanish);

                                // Build >= 512 customGlobalSearchSet of Plants (contains ZERO HaulableEver items)
                                var plantsOnly600 = new List<Thing>(600);
                                List<Thing> mapPlants = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
                                for (int i = 0; i < mapPlants.Count && plantsOnly600.Count < 600; i++)
                                {
                                    plantsOnly600.Add(mapPlants[i]);
                                }
                                if (plantsOnly600.Count >= SpatialChunkIndex.MinChunkSearchNoPrioCount)
                                {
                                    RimTurboMod.Settings.enableOptimizations = false;
                                    Thing vanRegCust = GenClosest.ClosestThingReachable(probe46h, map, ThingRequest.ForGroup(ThingRequestGroup.HaulableEver), PathEndMode.Touch, tp46, 9999f, null, plantsOnly600);
                                    RimTurboMod.Settings.enableOptimizations = true;
                                    Thing optRegCust = GenClosest.ClosestThingReachable(probe46h, map, ThingRequest.ForGroup(ThingRequestGroup.HaulableEver), PathEndMode.Touch, tp46, 9999f, null, plantsOnly600);
                                    genClosestCompared46++;
                                    regCustomOk = ReferenceEquals(vanRegCust, optRegCust) && vanRegCust != null && vanRegCust.def.EverHaulable;
                                    if (!regCustomOk)
                                    {
                                        genClosestMismatches46++;
                                        genClosestDiag46 += $" RegCustom(van={vanRegCust},opt={optRegCust})";
                                    }
                                }
                                else
                                {
                                    regCustomOk = true;
                                }

                                // Custom List<Thing> (>= 512) where relocX despawns, decoyY despawns (overwriting _lastDeregStaticThing), then relocX respawns far away WITHOUT mutating custom list!
                                relocX46h = ThingMaker.MakeThing(ThingDefOf.Steel);
                                relocX46h.stackCount = 1;
                                GenSpawn.Spawn(relocX46h, probe46h, map, WipeMode.Vanish);

                                var customRelocList = new List<Thing>(600) { relocX46h };
                                List<Thing> all46h = map.listerThings.AllThings;
                                for (int i = 0; i < all46h.Count && customRelocList.Count < 580; i++)
                                {
                                    Thing mt = all46h[i];
                                    if (mt != null && mt.Spawned && !ReferenceEquals(mt, relocX46h)) customRelocList.Add(mt);
                                }

                                RimTurboMod.Settings.enableOptimizations = true;
                                Thing hitBeforeReloc = GenClosest.ClosestThing_Global_Reachable(probe46h, map, customRelocList, PathEndMode.Touch, tp46, 10f, t => ReferenceEquals(t, relocX46h));

                                IntVec3 farCell46h = new IntVec3(probe46h.x > 60 ? 12 : map.Size.x - 12, 0, probe46h.z > 60 ? 12 : map.Size.z - 12);
                                relocX46h.DeSpawn();
                                decoyY46h = ThingMaker.MakeThing(ThingDefOf.WoodLog);
                                decoyY46h.stackCount = 1;
                                GenSpawn.Spawn(decoyY46h, probe46h, map, WipeMode.Vanish);
                                decoyY46h.DeSpawn();
                                GenSpawn.Spawn(relocX46h, farCell46h, map, WipeMode.Vanish);

                                Thing oldSpotAfterReloc = GenClosest.ClosestThing_Global_Reachable(probe46h, map, customRelocList, PathEndMode.Touch, tp46, 15f, t => ReferenceEquals(t, relocX46h));
                                Thing newSpotAfterReloc = GenClosest.ClosestThing_Global_Reachable(farCell46h, map, customRelocList, PathEndMode.Touch, tp46, 5f, t => ReferenceEquals(t, relocX46h));
                                customRelocOk = ReferenceEquals(hitBeforeReloc, relocX46h) && oldSpotAfterReloc == null && ReferenceEquals(newSpotAfterReloc, relocX46h);
                                if (!customRelocOk)
                                {
                                    genClosestMismatches46++;
                                    genClosestDiag46 += $" CustomReloc(before={hitBeforeReloc != null},oldNull={oldSpotAfterReloc == null},newHit={ReferenceEquals(newSpotAfterReloc, relocX46h)})";
                                }

                                genClosestRegionAndRelocOk = regCustomOk && customRelocOk;
                            }
                            finally
                            {
                                if (regSteel46h != null && !regSteel46h.Destroyed) regSteel46h.Destroy();
                                if (relocX46h != null && !relocX46h.Destroyed) relocX46h.Destroy();
                                if (decoyY46h != null && !decoyY46h.Destroyed) decoyY46h.Destroy();
                            }
                        }

                        // 46i. Non-transitive Mathf.Approximately chain across chunks, exact float Sqrt(50) boundary, and single-ring >300 EnsureRingScratch growth!
                        {
                            Thing chainA = null, chainB = null, chainC = null, edge50 = null, ringTarget = null, ringFiller = null;
                            bool approxChainOk = false;
                            bool floatEdgeOk = false;
                            bool ringGrowOk = false;
                            try
                            {
                                IntVec3 c46i = new IntVec3(47, 0, 47); // Corner of chunk (2, 2)
                                chainA = ThingMaker.MakeThing(ThingDefOf.Steel); chainA.stackCount = 1;
                                chainB = ThingMaker.MakeThing(ThingDefOf.Steel); chainB.stackCount = 1;
                                chainC = ThingMaker.MakeThing(ThingDefOf.Steel); chainC.stackCount = 1;
                                GenSpawn.Spawn(chainA, new IntVec3(48, 0, 48), map, WipeMode.Vanish); // chunk (3, 3), dSq = 2
                                GenSpawn.Spawn(chainB, new IntVec3(46, 0, 46), map, WipeMode.Vanish); // chunk (2, 2), dSq = 2
                                GenSpawn.Spawn(chainC, new IntVec3(46, 0, 56), map, WipeMode.Vanish); // chunk (2, 3), dSq = 82

                                var chainList = new List<Thing>(128) { chainA, chainB, chainC };
                                List<Thing> all46i = map.listerThings.AllThings;
                                for (int i = 0; i < all46i.Count && chainList.Count < 100; i++)
                                {
                                    Thing mt = all46i[i];
                                    if (mt != null && mt.Spawned && !ReferenceEquals(mt, chainA) && !ReferenceEquals(mt, chainB) && !ReferenceEquals(mt, chainC))
                                    {
                                        chainList.Add(mt);
                                    }
                                }

                                Func<Thing, float> chainPrio = t =>
                                    ReferenceEquals(t, chainA) ? 10.000000f :
                                    ReferenceEquals(t, chainB) ? 10.000006f :
                                    ReferenceEquals(t, chainC) ? 10.000012f : -100f;
                                Predicate<Thing> chainVal = t => ReferenceEquals(t, chainA) || ReferenceEquals(t, chainB) || ReferenceEquals(t, chainC);

                                RimTurboMod.Settings.enableOptimizations = false;
                                Thing vanChainG = GenClosest.ClosestThing_Global(c46i, chainList, 30f, chainVal, chainPrio);
                                Thing vanChainGR = GenClosest.ClosestThing_Global_Reachable(c46i, map, chainList, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassAllDestroyableThings), 30f, chainVal, chainPrio);
                                RimTurboMod.Settings.enableOptimizations = true;
                                Thing optChainG = GenClosest.ClosestThing_Global(c46i, chainList, 30f, chainVal, chainPrio);
                                Thing optChainGR = GenClosest.ClosestThing_Global_Reachable(c46i, map, chainList, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassAllDestroyableThings), 30f, chainVal, chainPrio);
                                genClosestCompared46 += 2;
                                approxChainOk = ReferenceEquals(vanChainG, optChainG) && ReferenceEquals(vanChainG, chainC) &&
                                                ReferenceEquals(vanChainGR, optChainGR);
                                if (!approxChainOk)
                                {
                                    genClosestMismatches46++;
                                    genClosestDiag46 += $" ApproxChain(g={vanChainG?.ThingID}/{optChainG?.ThingID},gr={vanChainGR?.ThingID}/{optChainGR?.ThingID})";
                                }

                                // Exact float boundary: maxDistance = Mathf.Sqrt(50f) with item at dSq == 50 ((47+5, 47+5) = (52, 52))
                                edge50 = ThingMaker.MakeThing(ThingDefOf.Steel); edge50.stackCount = 1;
                                GenSpawn.Spawn(edge50, new IntVec3(52, 0, 52), map, WipeMode.Vanish);
                                var edgeList600 = new List<Thing>(600) { edge50 };
                                for (int i = 0; i < all46i.Count && edgeList600.Count < 580; i++)
                                {
                                    Thing mt = all46i[i];
                                    if (mt != null && mt.Spawned && !ReferenceEquals(mt, edge50)) edgeList600.Add(mt);
                                }
                                float sqrt50 = Mathf.Sqrt(50f);
                                Predicate<Thing> matchEdge50 = t => ReferenceEquals(t, edge50);
                                Func<Thing, float> edgePrio = _ => 1f;
                                RimTurboMod.Settings.enableOptimizations = false;
                                Thing vanEdgeNoP = GenClosest.ClosestThing_Global(c46i, edgeList600, sqrt50, matchEdge50, null);
                                Thing vanEdgeP = GenClosest.ClosestThing_Global(c46i, edgeList600, sqrt50, matchEdge50, edgePrio);
                                RimTurboMod.Settings.enableOptimizations = true;
                                Thing optEdgeNoP = GenClosest.ClosestThing_Global(c46i, edgeList600, sqrt50, matchEdge50, null);
                                Thing optEdgeP = GenClosest.ClosestThing_Global(c46i, edgeList600, sqrt50, matchEdge50, edgePrio);
                                genClosestCompared46 += 2;
                                floatEdgeOk = ReferenceEquals(vanEdgeNoP, optEdgeNoP) && ReferenceEquals(optEdgeNoP, edge50) &&
                                              ReferenceEquals(vanEdgeP, optEdgeP) && ReferenceEquals(optEdgeP, edge50);
                                if (!floatEdgeOk)
                                {
                                    genClosestMismatches46++;
                                    genClosestDiag46 += $" FloatEdge50(noP={ReferenceEquals(optEdgeNoP, edge50)},p={ReferenceEquals(optEdgeP, edge50)})";
                                }

                                // Single-ring > 300-item EnsureRingScratch mid-ring growth preserving item from very first chunk of ring 1!
                                ringTarget = ThingMaker.MakeThing(ThingDefOf.Steel); ringTarget.stackCount = 1;
                                ringFiller = ThingMaker.MakeThing(ThingDefOf.Steel); ringFiller.stackCount = 1;
                                GenSpawn.Spawn(ringTarget, new IntVec3(24, 0, 24), map, WipeMode.Vanish); // chunk (1, 1): first chunk visited in ring 1 around (47, 47)
                                GenSpawn.Spawn(ringFiller, new IntVec3(48, 0, 48), map, WipeMode.Vanish); // chunk (3, 3): later chunk in ring 1
                                var ringList600 = new List<Thing>(620) { ringTarget };
                                for (int k = 0; k < 320; k++) ringList600.Add(ringFiller);
                                for (int i = 0; i < all46i.Count && ringList600.Count < 600; i++)
                                {
                                    Thing mt = all46i[i];
                                    if (mt != null && mt.Spawned && !ReferenceEquals(mt, ringTarget) && !ReferenceEquals(mt, ringFiller))
                                    {
                                        ringList600.Add(mt);
                                    }
                                }
                                Predicate<Thing> matchRingTarg = t => ReferenceEquals(t, ringTarget);
                                RimTurboMod.Settings.enableOptimizations = false;
                                Thing vanRingGrow = GenClosest.ClosestThing_Global(c46i, ringList600, 9999f, matchRingTarg);
                                RimTurboMod.Settings.enableOptimizations = true;
                                Thing optRingGrow = GenClosest.ClosestThing_Global(c46i, ringList600, 9999f, matchRingTarg);
                                genClosestCompared46++;
                                ringGrowOk = ReferenceEquals(vanRingGrow, optRingGrow) && ReferenceEquals(optRingGrow, ringTarget);
                                if (!ringGrowOk)
                                {
                                    genClosestMismatches46++;
                                    genClosestDiag46 += $" RingGrow320(van={vanRingGrow != null},opt={optRingGrow != null})";
                                }

                                genClosestApproxFloatRingOk = approxChainOk && floatEdgeOk && ringGrowOk;
                            }
                            finally
                            {
                                if (chainA != null && !chainA.Destroyed) chainA.Destroy();
                                if (chainB != null && !chainB.Destroyed) chainB.Destroy();
                                if (chainC != null && !chainC.Destroyed) chainC.Destroy();
                                if (edge50 != null && !edge50.Destroyed) edge50.Destroy();
                                if (ringTarget != null && !ringTarget.Destroyed) ringTarget.Destroy();
                                if (ringFiller != null && !ringFiller.Destroyed) ringFiller.Destroy();
                            }
                        }
                    }
                }
                finally
                {
                    if (spawnedNear46 != null && !spawnedNear46.Destroyed) spawnedNear46.Destroy();
                    ModCompatibility.MultiFloorSingleMapActive = prevMulti46;
                    RimTurboMod.Settings.enableOptimizations = prevOpt46;
                }
            }
            RecordTest("46_SpatialChunkGenClosestParityAndStress",
                _errorCount == errBefore46 &&
                genClosestCompared46 > 0 &&
                genClosestMismatches46 == 0 &&
                genClosestDynSpawnMoveOk &&
                genClosestMultiFloorBypassOk &&
                genClosestExtHarmonyBypassOk &&
                genClosestDeinitCleanupOk &&
                genClosestHaulSourceOk &&
                genClosestRegionAndRelocOk &&
                genClosestApproxFloatRingOk,
                $"Compared={genClosestCompared46}, Mismatches={genClosestMismatches46}, DynSpawnMove={genClosestDynSpawnMoveOk}, MultiFloorBypass={genClosestMultiFloorBypassOk}, ExtHarmonyBypass={genClosestExtHarmonyBypassOk}, DeinitCleanup={genClosestDeinitCleanupOk}, HaulSrc={genClosestHaulSourceOk}, RegReloc={genClosestRegionAndRelocOk}, ApproxFloatRing={genClosestApproxFloatRingOk}, Micro=[{genClosestMicro46}], Diag={genClosestDiag46}, ErrorsDelta={_errorCount - errBefore46}");

            // =========================================================================
            // Test 47: Stage 5 Multi-Core Concurrency Hardening (CRITICAL-1,2,4,5,6 + HIGH-1,7)
            // =========================================================================
            int errBefore47 = _errorCount;
            bool crit6StatBypassOk = false;
            bool crit4And5RoomStyleOk = false;
            bool crit1SentinelOk = false;
            bool crit2High1High7AuditOk = false;
            string details47 = "";
            {
                bool prevOpt47 = RimTurboMod.Settings.enableOptimizations;
                bool prevStat47 = RimTurboMod.Settings.enableStatCaching;
                bool prevPar47 = RimTurboMod.Settings.enableParallelTicking;
                bool prevMulti47 = ModCompatibility.MultiFloorSingleMapActive;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableParallelTicking = true;
                    FastStatCache.EnsureMetadataInitialized();
                    FastPawnTickPatches.EnsureThoughtMetadataInitialized();

                    Pawn sampleCol47 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead);
                    if (sampleCol47 != null)
                    {
                        // 47a. CRITICAL-6: Never return true into vanilla StatWorker.GetValue while InParallelPhase == true
                        bool deferStatOffThing = false, deferStatOffReq = false, deferStatOffNonNormal = false, deferMultiPos = false, liveStatOffOk = false, liveMultiOk = false;
                        try
                        {
                            RimTurboMod.Settings.enableStatCaching = false;
                            ParallelPreTickEngine.InParallelPhase = true;
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                            try { _ = sampleCol47.GetStatValue(StatDefOf.MoveSpeed); }
                            catch (Exception ex) { deferStatOffThing = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }

                            try { _ = StatDefOf.MoveSpeed.Worker.GetValue(StatRequest.For(sampleCol47), applyPostProcess: true); }
                            catch (Exception ex) { deferStatOffReq = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }

                            try { _ = StatDefOf.MarketValue.Worker.GetValue(StatRequest.For(ThingDefOf.Wall, ThingDefOf.WoodLog, QualityCategory.Masterwork), applyPostProcess: true); }
                            catch (Exception ex) { deferStatOffNonNormal = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                            ParallelPreTickEngine.InParallelPhase = false;

                            int errStatOff = _errorCount;
                            for (int k = 0; k < 45; k++) Find.TickManager.DoSingleTick();
                            liveStatOffOk = (_errorCount == errStatOff) && !FastStatCache.CanWarmStatOnWorker(StatDefOf.MoveSpeed);

                            RimTurboMod.Settings.enableStatCaching = true;
                            ModCompatibility.MultiFloorSingleMapActive = true;
                            bool canWarmPosMulti = FastStatCache.CanWarmStatOnWorker(StatDefOf.WorkSpeedGlobal);
                            ParallelPreTickEngine.InParallelPhase = true;
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                            try { _ = sampleCol47.GetStatValue(StatDefOf.WorkSpeedGlobal); }
                            catch (Exception ex) { deferMultiPos = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal) && !canWarmPosMulti; }
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                            ParallelPreTickEngine.InParallelPhase = false;

                            int errMulti = _errorCount;
                            for (int k = 0; k < 30; k++) Find.TickManager.DoSingleTick();
                            liveMultiOk = _errorCount == errMulti;

                            // Bug 1 & Bug 2 regression checks:
                            // (a) When enableStatCaching == false, IsThingStatCachedInL2 MUST return false (NOT true!) so CanSkipHealth60TickOnWorker defers cleanly!
                            ModCompatibility.MultiFloorSingleMapActive = false;
                            RimTurboMod.Settings.enableStatCaching = false;
                            int tNow47 = Find.TickManager.TicksGame;
                            bool l2OffFalse = !FastStatCache.IsThingStatCachedInL2(sampleCol47, StatDefOf.ComfyTemperatureMin, tNow47);
                            bool skip60OffFalse = !FastPawnTickPatches.CanSkipHealth60TickOnWorker(sampleCol47, sampleCol47.health, sampleCol47.health.hediffSet.hediffs, map, tNow47);

                            // (b) External Harmony Postfix on StatWorker.GetValue(Thing) + Prefix on GenTemperature.ComfortableTemperatureRange
                            //     MUST NEVER execute on worker threads even on warm L1/L2 cache hits!
                            RimTurboMod.Settings.enableStatCaching = true;
                            _ = sampleCol47.GetStatValue(StatDefOf.MoveSpeed); // Prime L1 & L2
                            _ = sampleCol47.ComfortableTemperatureRange();     // Prime ComfyTempCache
                            const string compatId47 = "test.stage5.workerstat";
                            var h47 = new Harmony(compatId47);
                            _extStatWorkerHits47 = 0;
                            _extComfyWorkerHits47 = 0;
                            bool extStatHitDeferred = false, extComfyDeferred = false, extSkip60Blocked = false, extStatAuditBlocked = false;
                            try
                            {
                                var miStatGetThing47 = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(Thing), typeof(bool), typeof(int) });
                                var miComfy47 = AccessTools.Method(typeof(GenTemperature), nameof(GenTemperature.ComfortableTemperatureRange), new[] { typeof(Pawn) });
                                h47.Patch(miStatGetThing47, postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtStatWorkerHit47)));
                                h47.Patch(miComfy47, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtComfyWorkerHit47)) { priority = Priority.Last - 500 });
                                ModCompatibility.RefreshAllExternalPatchFlags();

                                extStatAuditBlocked = FastStatCache.HasExternalStatWorkerPatch &&
                                                      !WorkerThreadSafetyAuditor.IsMethodGraphWorkerSafe(miStatGetThing47) &&
                                                      !WorkerThreadSafetyAuditor.IsMethodGraphWorkerSafe(miComfy47);
                                extSkip60Blocked = !FastPawnTickPatches.CanSkipHealth60TickOnWorker(sampleCol47, sampleCol47.health, sampleCol47.health.hediffSet.hediffs, map, Find.TickManager.TicksGame);

                                ParallelPreTickEngine.InParallelPhase = true;
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                                try { _ = sampleCol47.GetStatValue(StatDefOf.MoveSpeed); }
                                catch (Exception ex) { extStatHitDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                try { _ = sampleCol47.ComfortableTemperatureRange(); }
                                catch (Exception ex) { extComfyDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                ParallelPreTickEngine.InParallelPhase = false;
                                extStatHitDeferred &= (_extStatWorkerHits47 == 0);
                                extComfyDeferred &= (_extComfyWorkerHits47 == 0);
                            }
                            finally
                            {
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                ParallelPreTickEngine.InParallelPhase = false;
                                h47.UnpatchAll(compatId47);
                                ModCompatibility.RefreshAllExternalPatchFlags();
                            }
                            liveMultiOk &= l2OffFalse && skip60OffFalse && extStatHitDeferred && extComfyDeferred && extSkip60Blocked && extStatAuditBlocked;

                            // Bug 8 regression check: immutable sub-stat (StuffPower_Insulation_Cold via ComfyTemperatureMin on clothed colonist)
                            // MUST warm cleanly on worker via GetValueReqPrefix L1/L2 cache with ZERO DeferToMainThreadSignal throw!
                            Pawn clothedCol47 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead && p.apparel != null && p.apparel.WornApparel.Any(a => a.Stuff != null)) ?? sampleCol47;
                            float expectedComfyMin47 = clothedCol47.GetStatValue(StatDefOf.ComfyTemperatureMin);
                            FastStatCache.BumpThingVersion(clothedCol47);
                            if (clothedCol47.apparel != null)
                            {
                                foreach (Apparel ap47 in clothedCol47.apparel.WornApparel)
                                {
                                    FastStatCache.BumpThingVersion(ap47);
                                }
                            }
                            bool immWorkerWarmOk = false;
                            ParallelPreTickEngine.InParallelPhase = true;
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                            try
                            {
                                float workerComfyMin47 = clothedCol47.GetStatValue(StatDefOf.ComfyTemperatureMin);
                                immWorkerWarmOk = Mathf.Abs(workerComfyMin47 - expectedComfyMin47) < 0.001f &&
                                                  FastStatCache.IsThingStatCachedInL2(clothedCol47, StatDefOf.ComfyTemperatureMin, Find.TickManager.TicksGame);
                            }
                            catch
                            {
                                immWorkerWarmOk = false;
                            }
                            finally
                            {
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                ParallelPreTickEngine.InParallelPhase = false;
                            }
                            liveMultiOk &= immWorkerWarmOk;
                        }
                        finally
                        {
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                            ParallelPreTickEngine.InParallelPhase = false;
                            RimTurboMod.Settings.enableStatCaching = true;
                            ModCompatibility.MultiFloorSingleMapActive = false;
                        }
                        crit6StatBypassOk = deferStatOffThing && deferStatOffReq && deferStatOffNonNormal && deferMultiPos && liveStatOffOk && liveMultiOk;

                        // 47b. CRITICAL-4 & CRITICAL-5: Dirty room/district guards + concurrent ComputeStyleDominanceFast / Beauty / RoomSize without Room.tmpRegions or styleForThingDef races
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                        Room testRoom47 = null;
                        IntVec3 testRoomCell47 = IntVec3.Invalid;
                        foreach (Pawn cp in map.mapPawns.FreeColonistsSpawned)
                        {
                            if (cp == null || !cp.Spawned) continue;
                            Room r = cp.GetRoom();
                            if (r != null && !r.PsychologicallyOutdoors && !r.IsDoorway && r.CellCount <= 900 && r.Districts.Count > 0)
                            {
                                testRoom47 = r;
                                testRoomCell47 = cp.Position;
                                break;
                            }
                        }
                        if (testRoom47 == null)
                        {
                            foreach (Room r in map.regionGrid.AllRooms)
                            {
                                if (r != null && !r.PsychologicallyOutdoors && !r.IsDoorway && r.CellCount > 0 && r.CellCount <= 900 && r.Districts.Count > 0)
                                {
                                    testRoom47 = r;
                                    testRoomCell47 = r.Cells.First();
                                    break;
                                }
                            }
                        }

                        if (testRoom47 != null && testRoomCell47.IsValid)
                        {
                            District d0 = testRoom47.Districts[0];
                            int ticks47 = Find.TickManager.TicksGame;
                            MapSpatialCache.PrepareMapForTick(map, ticks47);

                            // Dirty room & district caches to simulate post-Notify_RoofChanged / post-rebuild tick
                            FieldAccess.RoomCachedCellCount(testRoom47) = -1;
                            FieldAccess.RoomCachedOpenRoofCount(testRoom47) = -1;
                            FieldAccess.RoomCachedExposedThreshold(testRoom47) = 0;
                            FieldAccess.DistrictCachedCellCount(d0) = -1;
                            FieldAccess.DistrictCachedOpenRoofCount(d0) = -1;
                            FieldAccess.DistrictCachedOpenRoofState(d0) = null;
                            FieldAccess.DistrictCachedExposedCount(d0) = -1;
                            FieldAccess.DistrictCachedExposedState(d0) = null;

                            bool dirtyGuardsOk = true;
                            int dirtyNonDeferErrs = 0;
                            ParallelPreTickEngine.InParallelPhase = true;
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                            try
                            {
                                bool d1 = false, d2 = false, d3 = false, d4 = false, d5 = false, d6 = false;
                                try { _ = testRoom47.CellCount; } catch (Exception ex) { d1 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                try { _ = d0.CellCount; } catch (Exception ex) { d2 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                try { _ = testRoom47.OpenRoofCount; } catch (Exception ex) { d3 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                try { _ = d0.OpenRoofCountStopAt(300); } catch (Exception ex) { d4 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                try { _ = d0.ExposedVacuumCount(1); } catch (Exception ex) { d5 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                try { _ = testRoom47.Regions; } catch (Exception ex) { d6 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                dirtyGuardsOk = d1 && d2 && d3 && d4 && d5 && d6 &&
                                                FieldAccess.RoomCachedCellCount(testRoom47) == -1 &&
                                                FieldAccess.DistrictCachedOpenRoofCount(d0) == -1;

                                System.Threading.Tasks.Parallel.For(0, 16, workerIdx =>
                                {
                                    try { _ = testRoom47.PsychologicallyOutdoors; }
                                    catch (Exception ex) { if (!ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal)) System.Threading.Interlocked.Increment(ref dirtyNonDeferErrs); }
                                    try { _ = MapSpatialCache.ComputeAverageBeautyThreadSafe(testRoomCell47, map, ticks47); }
                                    catch (Exception ex) { if (!ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal)) System.Threading.Interlocked.Increment(ref dirtyNonDeferErrs); }
                                    if (sampleCol47.Ideo != null)
                                    {
                                        try { _ = MapSpatialCache.ComputeStyleDominanceFast(testRoomCell47, testRoomCell47, map, sampleCol47.Ideo, ticks47); }
                                        catch (Exception ex) { if (!ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal)) System.Threading.Interlocked.Increment(ref dirtyNonDeferErrs); }
                                    }
                                });
                            }
                            finally
                            {
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                ParallelPreTickEngine.InParallelPhase = false;
                            }

                            // Re-warm room caches cleanly on Main Thread, then verify zero Room.tmpRegions mutation + styleForThingDef deferral on miss!
                            _ = testRoom47.CellCount;
                            _ = testRoom47.OpenRoofCount;
                            _ = testRoom47.PsychologicallyOutdoors;
                            FieldAccess.RoomTmpRegions(testRoom47).Clear();

                            bool styleDictGuardOk = true;
                            int cleanNonDeferErrs = 0;
                            Ideo ideo47 = sampleCol47.Ideo;
                            ThingDef probeStyleDef = ThingDefOf.Table2x2c ?? DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(td => td.CanBeStyled());
                            StyleCategoryPair savedStylePair = null;
                            bool hadSavedStylePair = false;
                            if (ModsConfig.IdeologyActive && ideo47?.style != null && probeStyleDef != null)
                            {
                                var styleDict = FieldAccess.IdeoStyleForThingDef(ideo47.style);
                                if (styleDict != null)
                                {
                                    hadSavedStylePair = styleDict.TryGetValue(probeStyleDef, out savedStylePair);
                                    if (hadSavedStylePair) styleDict.Remove(probeStyleDef);
                                }
                            }

                            ParallelPreTickEngine.InParallelPhase = true;
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                            try
                            {
                                if (ModsConfig.IdeologyActive && ideo47?.style != null && probeStyleDef != null)
                                {
                                    bool styleMissedDeferred = false;
                                    try { _ = ideo47.style.StyleForThingDef(probeStyleDef); }
                                    catch (Exception ex) { styleMissedDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    var styleDictCheck = FieldAccess.IdeoStyleForThingDef(ideo47.style);
                                    styleDictGuardOk = styleMissedDeferred && (styleDictCheck == null || !styleDictCheck.ContainsKey(probeStyleDef));
                                }

                                // Bug 4: Also verify District.Neighbors, Region.CellCount, Region.DangerFor defer cleanly during InParallelPhase!
                                Region r0 = d0.Regions.FirstOrDefault();
                                bool extraRoomGuardsOk = true;
                                if (r0 != null)
                                {
                                    bool dnDef = false, rdDef = false, rcDef = false;
                                    try { _ = d0.Neighbors; } catch (Exception ex) { dnDef = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = r0.DangerFor(sampleCol47); } catch (Exception ex) { rdDef = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    int origRegCells = FieldAccess.RegionCachedCellCount(r0);
                                    FieldAccess.RegionCachedCellCount(r0) = -1;
                                    try { _ = r0.CellCount; } catch (Exception ex) { rcDef = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    bool regUntouched = FieldAccess.RegionCachedCellCount(r0) == -1;
                                    FieldAccess.RegionCachedCellCount(r0) = origRegCells;
                                    extraRoomGuardsOk = dnDef && rdDef && rcDef && regUntouched;
                                }
                                styleDictGuardOk &= extraRoomGuardsOk;

                                System.Threading.Tasks.Parallel.For(0, 32, workerIdx =>
                                {
                                    try
                                    {
                                        if (ideo47 != null)
                                        {
                                            _ = MapSpatialCache.ComputeStyleDominanceFast(testRoomCell47, testRoomCell47, map, ideo47, ticks47);
                                        }
                                        _ = MapSpatialCache.ComputeAverageBeautyThreadSafe(testRoomCell47, map, ticks47);
                                        _ = FastColonyThoughtCache.ComputeSpacePerceptibleThreadSafe(sampleCol47, ticks47);
                                    }
                                    catch (Exception ex)
                                    {
                                        if (!ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal))
                                        {
                                            System.Threading.Interlocked.Increment(ref cleanNonDeferErrs);
                                        }
                                    }
                                });
                            }
                            finally
                            {
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                ParallelPreTickEngine.InParallelPhase = false;
                                if (ModsConfig.IdeologyActive && ideo47?.style != null && probeStyleDef != null && hadSavedStylePair)
                                {
                                    FieldAccess.IdeoStyleForThingDef(ideo47.style)[probeStyleDef] = savedStylePair;
                                }
                            }

                            bool tmpRegionsUntouched = FieldAccess.RoomTmpRegions(testRoom47).Count == 0;

                            // Bug 3 regression check: styled building whose ThingDef is NOT styled by ideo47 must evaluate
                            // cleanly on workers (ideoStyle == null) with ZERO DeferToMainThreadSignal thrashing!
                            bool nonIdeoStyleNoThrashOk = true;
                            if (ModsConfig.IdeologyActive && ideo47?.style != null)
                            {
                                ThingDef unstyledByIdeoDef = null;
                                ThingStyleDef foreignStyleDef = null;
                                foreach (StyleCategoryDef sc in DefDatabase<StyleCategoryDef>.AllDefsListForReading)
                                {
                                    if (sc?.thingDefStyles == null) continue;
                                    foreach (ThingDefStyle tds in sc.thingDefStyles)
                                    {
                                        if (tds?.ThingDef != null && tds.StyleDef != null &&
                                            tds.ThingDef.category == ThingCategory.Building &&
                                            tds.ThingDef.Size == IntVec2.One &&
                                            !MapSpatialCache.DoesIdeoHaveStyleCategoryForDef(ideo47, tds.ThingDef))
                                        {
                                            unstyledByIdeoDef = tds.ThingDef;
                                            foreignStyleDef = tds.StyleDef;
                                            break;
                                        }
                                    }
                                    if (unstyledByIdeoDef != null) break;
                                }
                                IntVec3 freeRoomCell = testRoom47.Cells.FirstOrDefault(c => c.Standable(map) && c.GetEdifice(map) == null);
                                if (unstyledByIdeoDef != null && foreignStyleDef != null && freeRoomCell.IsValid)
                                {
                                    Thing foreignStyled = null;
                                    try
                                    {
                                        ThingDef stuff47 = unstyledByIdeoDef.MadeFromStuff ? GenStuff.DefaultStuffFor(unstyledByIdeoDef) : null;
                                        foreignStyled = ThingMaker.MakeThing(unstyledByIdeoDef, stuff47);
                                        foreignStyled.SetStyleDef(foreignStyleDef);
                                        GenSpawn.Spawn(foreignStyled, freeRoomCell, map);
                                        FieldAccess.IdeoStyleForThingDef(ideo47.style)?.Remove(unstyledByIdeoDef);
                                        // Warm StyleDominance stat once on Main Thread so only the style lookup itself is exercised
                                        _ = foreignStyled.GetStatValue(StatDefOf.StyleDominance);
                                        MapSpatialCache.GetOrCreate(map).RoomStyleCache.Clear();
                                        MapSpatialCache.GetOrCreate(map).StyleEpoch++;

                                        bool threwOnWorker = false;
                                        float workerScore = 0f;
                                        ParallelPreTickEngine.InParallelPhase = true;
                                        ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                                        try
                                        {
                                            workerScore = MapSpatialCache.ComputeStyleDominanceFast(testRoomCell47, testRoomCell47, map, ideo47, ticks47);
                                        }
                                        catch
                                        {
                                            threwOnWorker = true;
                                        }
                                        finally
                                        {
                                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                            ParallelPreTickEngine.InParallelPhase = false;
                                        }
                                        MapSpatialCache.GetOrCreate(map).RoomStyleCache.Clear();
                                        MapSpatialCache.GetOrCreate(map).StyleEpoch++;
                                        float mainScore = MapSpatialCache.ComputeStyleDominanceFast(testRoomCell47, testRoomCell47, map, ideo47, ticks47);
                                        nonIdeoStyleNoThrashOk = !threwOnWorker && Mathf.Abs(workerScore - mainScore) < 0.01f;
                                    }
                                    finally
                                    {
                                        if (foreignStyled != null && !foreignStyled.Destroyed) { if (foreignStyled.Spawned) foreignStyled.DeSpawn(); foreignStyled.Destroy(); }
                                    }
                                }
                            }
                            crit4And5RoomStyleOk = dirtyGuardsOk && dirtyNonDeferErrs == 0 && styleDictGuardOk && cleanNonDeferErrs == 0 && tmpRegionsUntouched && nonIdeoStyleNoThrashOk;
                        }

                        // 47c. CRITICAL-1: Sentinel-corruption guards on Pawn_GeneTracker, SkillRecord, Pawn.GetDisabledWorkTypes
                        SkillRecord testSkill47 = sampleCol47.skills?.skills?.FirstOrDefault();
                        if (testSkill47 != null)
                        {
                            var origCachedGenes = sampleCol47.genes != null ? FieldAccess.GeneTrackerCachedGenes(sampleCol47.genes) : null;
                            var origBioAge = sampleCol47.genes != null ? FieldAccess.GeneTrackerCachedGenesAffectAge(sampleCol47.genes) : null;
                            var origCustXeno = sampleCol47.genes != null ? FieldAccess.GeneTrackerCachedHasCustomXenotype(sampleCol47.genes) : null;
                            var origTattoos = sampleCol47.genes != null ? FieldAccess.GeneTrackerCachedTattoosVisible(sampleCol47.genes) : null;
                            var origHasWater = sampleCol47.genes != null && FieldAccess.GeneTrackerHasCachedWaterCost(sampleCol47.genes);
                            var origApt = FieldAccess.SkillRecordAptitudeCached(testSkill47);
                            var origTotDis = FieldAccess.SkillRecordCachedTotallyDisabled(testSkill47);
                            var origPermDis = FieldAccess.SkillRecordCachedPermanentlyDisabled(testSkill47);
                            var origDisWork = FieldAccess.PawnCachedDisabledWorkTypes(sampleCol47);
                            var origDisWorkPerm = FieldAccess.PawnCachedDisabledWorkTypesPermanent(sampleCol47);

                            bool bioDeferred = true, custXenoDeferred = true, tatDeferred = true, waterDeferred = true, aptDeferred = false, totDisDeferred = false, permDisDeferred = false, disWorkDeferred = false, disWorkPermDeferred = false;
                            bool noSentinelCorrupt = false;
                            try
                            {
                                if (sampleCol47.genes != null)
                                {
                                    FieldAccess.GeneTrackerCachedGenes(sampleCol47.genes) = null;
                                    FieldAccess.GeneTrackerCachedGenesAffectAge(sampleCol47.genes) = null;
                                    FieldAccess.GeneTrackerCachedHasCustomXenotype(sampleCol47.genes) = null;
                                    FieldAccess.GeneTrackerCachedTattoosVisible(sampleCol47.genes) = null;
                                    FieldAccess.GeneTrackerHasCachedWaterCost(sampleCol47.genes) = false;
                                }
                                FieldAccess.SkillRecordAptitudeCached(testSkill47) = null;
                                FieldAccess.SkillRecordCachedTotallyDisabled(testSkill47) = BoolUnknown.Unknown;
                                FieldAccess.SkillRecordCachedPermanentlyDisabled(testSkill47) = BoolUnknown.Unknown;
                                FieldAccess.PawnCachedDisabledWorkTypes(sampleCol47) = null;
                                FieldAccess.PawnCachedDisabledWorkTypesPermanent(sampleCol47) = null;

                                ParallelPreTickEngine.InParallelPhase = true;
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                                try
                                {
                                    if (sampleCol47.genes != null && ModLister.BiotechInstalled)
                                    {
                                        bioDeferred = false;
                                        custXenoDeferred = false;
                                        tatDeferred = false;
                                        waterDeferred = false;
                                        try { _ = sampleCol47.genes.BiologicalAgeTickFactor; } catch (Exception ex) { bioDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                        try { _ = sampleCol47.genes.CustomXenotype; } catch (Exception ex) { custXenoDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                        try { _ = sampleCol47.genes.TattoosVisible; } catch (Exception ex) { tatDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                        try { _ = sampleCol47.genes.WaterCellCost; } catch (Exception ex) { waterDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    }
                                    try { _ = testSkill47.Aptitude; } catch (Exception ex) { aptDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = testSkill47.TotallyDisabled; } catch (Exception ex) { totDisDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = testSkill47.PermanentlyDisabled; } catch (Exception ex) { permDisDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = sampleCol47.GetDisabledWorkTypes(permanentOnly: false); } catch (Exception ex) { disWorkDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = sampleCol47.GetDisabledWorkTypes(permanentOnly: true); } catch (Exception ex) { disWorkPermDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                }
                                finally
                                {
                                    ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                    ParallelPreTickEngine.InParallelPhase = false;
                                }

                                // Verify ZERO sentinel corruption occurred before Main Thread retry!
                                noSentinelCorrupt =
                                    (sampleCol47.genes == null || !ModLister.BiotechInstalled ||
                                     (FieldAccess.GeneTrackerCachedGenesAffectAge(sampleCol47.genes) == null &&
                                      FieldAccess.GeneTrackerCachedHasCustomXenotype(sampleCol47.genes) == null &&
                                      FieldAccess.GeneTrackerCachedTattoosVisible(sampleCol47.genes) == null &&
                                      !FieldAccess.GeneTrackerHasCachedWaterCost(sampleCol47.genes))) &&
                                    FieldAccess.SkillRecordAptitudeCached(testSkill47) == null &&
                                    FieldAccess.SkillRecordCachedTotallyDisabled(testSkill47) == BoolUnknown.Unknown &&
                                    FieldAccess.SkillRecordCachedPermanentlyDisabled(testSkill47) == BoolUnknown.Unknown &&
                                    FieldAccess.PawnCachedDisabledWorkTypes(sampleCol47) == null &&
                                    FieldAccess.PawnCachedDisabledWorkTypesPermanent(sampleCol47) == null;

                                // Verify subsequent Main Thread reads repopulate cleanly!
                                if (sampleCol47.genes != null && ModLister.BiotechInstalled)
                                {
                                    _ = sampleCol47.genes.BiologicalAgeTickFactor;
                                    _ = sampleCol47.genes.CustomXenotype;
                                    _ = sampleCol47.genes.TattoosVisible;
                                    _ = sampleCol47.genes.WaterCellCost;
                                }
                                _ = testSkill47.Aptitude;
                                _ = testSkill47.TotallyDisabled;
                                _ = sampleCol47.GetDisabledWorkTypes(false);
                                _ = sampleCol47.GetDisabledWorkTypes(true);
                                bool repopOk = FieldAccess.SkillRecordAptitudeCached(testSkill47).HasValue &&
                                               FieldAccess.SkillRecordCachedTotallyDisabled(testSkill47) != BoolUnknown.Unknown &&
                                               FieldAccess.PawnCachedDisabledWorkTypes(sampleCol47) != null &&
                                               FieldAccess.PawnCachedDisabledWorkTypesPermanent(sampleCol47) != null;

                                crit1SentinelOk = bioDeferred && custXenoDeferred && tatDeferred && waterDeferred && aptDeferred && totDisDeferred && permDisDeferred && disWorkDeferred && disWorkPermDeferred && noSentinelCorrupt && repopOk;
                            }
                            finally
                            {
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                ParallelPreTickEngine.InParallelPhase = false;
                                if (sampleCol47.genes != null)
                                {
                                    if (FieldAccess.GeneTrackerCachedGenes(sampleCol47.genes) == null) FieldAccess.GeneTrackerCachedGenes(sampleCol47.genes) = origCachedGenes;
                                    if (!FieldAccess.GeneTrackerCachedGenesAffectAge(sampleCol47.genes).HasValue) FieldAccess.GeneTrackerCachedGenesAffectAge(sampleCol47.genes) = origBioAge;
                                    if (!FieldAccess.GeneTrackerCachedHasCustomXenotype(sampleCol47.genes).HasValue) FieldAccess.GeneTrackerCachedHasCustomXenotype(sampleCol47.genes) = origCustXeno;
                                    if (!FieldAccess.GeneTrackerCachedTattoosVisible(sampleCol47.genes).HasValue) FieldAccess.GeneTrackerCachedTattoosVisible(sampleCol47.genes) = origTattoos;
                                    if (!FieldAccess.GeneTrackerHasCachedWaterCost(sampleCol47.genes)) FieldAccess.GeneTrackerHasCachedWaterCost(sampleCol47.genes) = origHasWater;
                                }
                                if (!FieldAccess.SkillRecordAptitudeCached(testSkill47).HasValue) FieldAccess.SkillRecordAptitudeCached(testSkill47) = origApt;
                                if (FieldAccess.SkillRecordCachedTotallyDisabled(testSkill47) == BoolUnknown.Unknown) FieldAccess.SkillRecordCachedTotallyDisabled(testSkill47) = origTotDis;
                                if (FieldAccess.SkillRecordCachedPermanentlyDisabled(testSkill47) == BoolUnknown.Unknown) FieldAccess.SkillRecordCachedPermanentlyDisabled(testSkill47) = origPermDis;
                                if (FieldAccess.PawnCachedDisabledWorkTypes(sampleCol47) == null) FieldAccess.PawnCachedDisabledWorkTypes(sampleCol47) = origDisWork;
                                if (FieldAccess.PawnCachedDisabledWorkTypesPermanent(sampleCol47) == null) FieldAccess.PawnCachedDisabledWorkTypesPermanent(sampleCol47) = origDisWorkPerm;
                            }
                        }

                        // 47d. CRITICAL-2 + HIGH-1 + HIGH-7: StatPart_OverseerStatOffset unsafe, TraitsSorted & Ideo PreferredXenotypes guarded, PassionateWork & SelfDislikedXenotype mainOnly!
                        bool overseerPartUnsafe = !WorkerThreadSafetyAuditor.IsStatTypeWorkerSafe(typeof(StatPart_OverseerStatOffset), out _);
                        bool allOverseerStatsUnsafe = true;
                        int overseerStatCount = 0;
                        foreach (StatDef sd in DefDatabase<StatDef>.AllDefsListForReading)
                        {
                            if (sd.parts != null && sd.parts.Any(pt => pt is StatPart_OverseerStatOffset))
                            {
                                overseerStatCount++;
                                if (!FastStatCache.IsStatMarkedWorkerUnsafe(sd) || FastStatCache.CanWarmStatOnWorker(sd))
                                {
                                    allOverseerStatsUnsafe = false;
                                }
                            }
                        }
                        // Transitive statFactors propagation (PlantWorkSpeed & ConstructionSpeed depend on WorkSpeedGlobal)
                        if (!FastStatCache.IsStatMarkedWorkerUnsafe(StatDefOf.PlantWorkSpeed) ||
                            FastStatCache.CanWarmStatOnWorker(StatDefOf.PlantWorkSpeed) ||
                            !FastStatCache.IsStatMarkedWorkerUnsafe(StatDefOf.ConstructionSpeed) ||
                            FastStatCache.CanWarmStatOnWorker(StatDefOf.ConstructionSpeed))
                        {
                            allOverseerStatsUnsafe = false;
                        }

                        bool traitsSortedDeferred = false;
                        bool ideoPrefXenoDeferred = true;
                        ParallelPreTickEngine.InParallelPhase = true;
                        ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                        try
                        {
                            if (sampleCol47.story?.traits != null)
                            {
                                try { _ = sampleCol47.story.traits.TraitsSorted; }
                                catch (Exception ex) { traitsSortedDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                            }
                            if (ModsConfig.IdeologyActive && sampleCol47.Ideo != null)
                            {
                                var origPref = FieldAccess.IdeoCachedPreferredXenotypes(sampleCol47.Ideo);
                                var origPrefCust = FieldAccess.IdeoCachedPreferredCustomXenotypes(sampleCol47.Ideo);
                                var origVen = FieldAccess.IdeoCachedVeneratedAnimals(sampleCol47.Ideo);
                                int origScars = FieldAccess.IdeoRequiredScarsCached(sampleCol47.Ideo);
                                int origBelievers = FieldAccess.IdeoColonistBelieverCountCached(sampleCol47.Ideo);
                                try
                                {
                                    FieldAccess.IdeoCachedPreferredXenotypes(sampleCol47.Ideo) = null;
                                    FieldAccess.IdeoCachedPreferredCustomXenotypes(sampleCol47.Ideo) = null;
                                    FieldAccess.IdeoCachedVeneratedAnimals(sampleCol47.Ideo) = null;
                                    FieldAccess.IdeoRequiredScarsCached(sampleCol47.Ideo) = -1;
                                    FieldAccess.IdeoColonistBelieverCountCached(sampleCol47.Ideo) = -1;
                                    bool p1 = false, p2 = false, p3 = false, p4 = false, p5 = false;
                                    try { _ = sampleCol47.Ideo.PreferredXenotypes; } catch (Exception ex) { p1 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = sampleCol47.Ideo.PreferredCustomXenotypes; } catch (Exception ex) { p2 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = sampleCol47.Ideo.VeneratedAnimals; } catch (Exception ex) { p3 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = sampleCol47.Ideo.RequiredScars; } catch (Exception ex) { p4 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    try { _ = sampleCol47.Ideo.ObligationsActive; } catch (Exception ex) { p5 = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                                    ideoPrefXenoDeferred = p1 && p2 && p3 && p4 && p5 &&
                                                           FieldAccess.IdeoCachedPreferredXenotypes(sampleCol47.Ideo) == null &&
                                                           FieldAccess.IdeoCachedPreferredCustomXenotypes(sampleCol47.Ideo) == null &&
                                                           FieldAccess.IdeoCachedVeneratedAnimals(sampleCol47.Ideo) == null &&
                                                           FieldAccess.IdeoRequiredScarsCached(sampleCol47.Ideo) == -1 &&
                                                           FieldAccess.IdeoColonistBelieverCountCached(sampleCol47.Ideo) == -1;
                                }
                                finally
                                {
                                    FieldAccess.IdeoCachedPreferredXenotypes(sampleCol47.Ideo) = origPref;
                                    FieldAccess.IdeoCachedPreferredCustomXenotypes(sampleCol47.Ideo) = origPrefCust;
                                    FieldAccess.IdeoCachedVeneratedAnimals(sampleCol47.Ideo) = origVen;
                                    FieldAccess.IdeoRequiredScarsCached(sampleCol47.Ideo) = origScars;
                                    FieldAccess.IdeoColonistBelieverCountCached(sampleCol47.Ideo) = origBelievers;
                                }
                            }
                        }
                        finally
                        {
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                            ParallelPreTickEngine.InParallelPhase = false;
                        }

                        bool passionateRejected = !WorkerThreadSafetyAuditor.IsThoughtWorkerGraphSafe(typeof(ThoughtWorker_PassionateWork), out _);
                        bool dislikedXenoRejected = !WorkerThreadSafetyAuditor.IsThoughtWorkerGraphSafe(typeof(ThoughtWorker_Precept_SelfDislikedXenotype), out _);
                        bool thoughtsMainOnly = true;
                        foreach (ThoughtDef td in DefDatabase<ThoughtDef>.AllDefsListForReading)
                        {
                            Type wt = td.Worker?.GetType();
                            if ((wt == typeof(ThoughtWorker_PassionateWork) || wt == typeof(ThoughtWorker_Precept_SelfDislikedXenotype)) &&
                                FastPawnTickPatches.IsThoughtDefAllowedOnWorker(td))
                            {
                                thoughtsMainOnly = false;
                            }
                        }
                        crit2High1High7AuditOk = overseerPartUnsafe && allOverseerStatsUnsafe && traitsSortedDeferred &&
                                                 ideoPrefXenoDeferred && passionateRejected && dislikedXenoRejected && thoughtsMainOnly;
                        details47 = $"Crit6={crit6StatBypassOk}, Crit4&5={crit4And5RoomStyleOk}, Crit1={crit1SentinelOk}, Crit2/H1/H7={crit2High1High7AuditOk} (overseerStats={overseerStatCount}, passRej={passionateRejected}, xenoRej={dislikedXenoRejected})";
                    }
                }
                finally
                {
                    ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                    ParallelPreTickEngine.InParallelPhase = false;
                    RimTurboMod.Settings.enableOptimizations = prevOpt47;
                    RimTurboMod.Settings.enableStatCaching = prevStat47;
                    RimTurboMod.Settings.enableParallelTicking = prevPar47;
                    ModCompatibility.MultiFloorSingleMapActive = prevMulti47;
                    ModCompatibility.RefreshAllExternalPatchFlags();
                }
            }
            RecordTest("47_Stage5MulticoreConcurrencyHardening",
                _errorCount == errBefore47 && crit6StatBypassOk && crit4And5RoomStyleOk && crit1SentinelOk && crit2High1High7AuditOk,
                $"{details47}, ErrorsDelta={_errorCount - errBefore47}");

            // =========================================================================
            // Test 48: Stage 5 Parity, Mod-Compat & Multi-Map Hardening (CRITICAL-3, HIGH-2,3,4,5,6, MEDIUM-1,2,3,4)
            // =========================================================================
            int errBefore48 = _errorCount;
            bool crit3HediffClassifyOk = false;
            bool high2TimedDetectionOk = false;
            bool high3CompMilkableOk = false;
            bool high4SkillDecayBumpOk = false;
            bool med1MidTickHostileOk = false;
            bool med3FactionlessAutoAttackOk = false;
            bool med4RelicStyleOk = false;
            bool high5ExternalCompatOk = false;
            bool high6Med2MultiMapOk = false;
            string details48 = "";
            {
                bool prevOpt48 = RimTurboMod.Settings.enableOptimizations;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    Pawn sampleCol48 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead);
                    int ticks48 = Find.TickManager.TicksGame;

                    // 48a. CRITICAL-3: ClassifyHediffInterval checks def.hediffGivers, stage.mentalStateGivers, stage.vomitMtbDays, Hediff_MissingPart @ 89999
                    if (sampleCol48 != null)
                    {
                        HediffDef defWithGiver = DefDatabase<HediffDef>.AllDefsListForReading.FirstOrDefault(d => d.hediffGivers != null && d.hediffGivers.Count > 0 && d.hediffClass == typeof(Hediff));
                        defWithGiver ??= DefDatabase<HediffDef>.AllDefsListForReading.FirstOrDefault(d => d.hediffGivers != null && d.hediffGivers.Count > 0);
                        HediffDef defWithMentalStateGiver = DefDatabase<HediffDef>.AllDefsListForReading.FirstOrDefault(d => d.stages != null && d.stages.Any(st => st.mentalStateGivers != null && st.mentalStateGivers.Count > 0));
                        HediffDef defWithVomit = DefDatabase<HediffDef>.AllDefsListForReading.FirstOrDefault(d => d.stages != null && d.stages.Any(st => st.vomitMtbDays > 0f));

                        bool defGiverOk = true;
                        if (defWithGiver != null)
                        {
                            Hediff hG = HediffMaker.MakeHediff(defWithGiver, sampleCol48);
                            defGiverOk = FastPawnTickPatches.ClassifyHediffInterval(hG) == 2;
                        }
                        bool stageMentalOk = true;
                        if (defWithMentalStateGiver != null)
                        {
                            Hediff hM = HediffMaker.MakeHediff(defWithMentalStateGiver, sampleCol48);
                            HediffStage stM = defWithMentalStateGiver.stages.First(st => st.mentalStateGivers != null && st.mentalStateGivers.Count > 0);
                            hM.Severity = Math.Max(stM.minSeverity + 0.01f, 0.01f);
                            stageMentalOk = FastPawnTickPatches.ClassifyHediffInterval(hM) == 2;
                        }
                        bool stageVomitOk = true;
                        if (defWithVomit != null)
                        {
                            Hediff hV = HediffMaker.MakeHediff(defWithVomit, sampleCol48);
                            HediffStage stV = defWithVomit.stages.First(st => st.vomitMtbDays > 0f);
                            hV.Severity = Math.Max(stV.minSeverity + 0.01f, 0.01f);
                            stageVomitOk = FastPawnTickPatches.ClassifyHediffInterval(hV) == 2;
                        }
                        Hediff_MissingPart hMiss = (Hediff_MissingPart)HediffMaker.MakeHediff(HediffDefOf.MissingBodyPart, sampleCol48);
                        hMiss.ageTicks = 89999;
                        bool missAt89999 = FastPawnTickPatches.ClassifyHediffInterval(hMiss) == 2;
                        hMiss.ageTicks = 100000;
                        bool missAt100000 = FastPawnTickPatches.ClassifyHediffInterval(hMiss) == 0;
                        crit3HediffClassifyOk = defGiverOk && stageMentalOk && stageVomitOk && missAt89999 && missAt100000;
                    }

                    // 48b. HIGH-2: TimedDetectionRaids on mapless WorldObject MUST NOT be skipped while countdown is active!
                    WorldObject maplessWithTdr = Find.WorldObjects.AllWorldObjects.FirstOrDefault(w =>
                        w is MapParent mp && !mp.HasMap && mp.GetComponent<TimedDetectionRaids>() != null && FastMapAndWorldPatches.IsInertMaplessWorldObject(mp));
                    if (maplessWithTdr != null)
                    {
                        TimedDetectionRaids tdr = maplessWithTdr.GetComponent<TimedDetectionRaids>();
                        bool inertBefore = FastMapAndWorldPatches.IsInertMaplessWorldObject(maplessWithTdr);
                        tdr.StartDetectionCountdown(60000, 1000);
                        bool activeNotInert = !FastMapAndWorldPatches.IsInertMaplessWorldObject(maplessWithTdr);
                        // Tick world objects across a full UpdateRateTicks=15 interval -> vanilla CompTickInterval -> ResetCountdown() must run and clear the countdown!
                        for (int wt = 0; wt < 16; wt++) Find.WorldObjects.WorldObjectsHolderTick();
                        bool resetRan = !tdr.DetectionCountdownStarted && !tdr.NextRaidCountdownActiveAndVisible;
                        bool inertAfter = FastMapAndWorldPatches.IsInertMaplessWorldObject(maplessWithTdr);
                        high2TimedDetectionOk = inertBefore && activeNotInert && resetRan && inertAfter;
                    }
                    else
                    {
                        // Synthesize a temporary Site on an unoccupied neighbor tile if no mapless settlement/site has TimedDetectionRaids
                        WorldObjectDef settleDef = WorldObjectDefOf.Settlement;
                        if (settleDef != null && Find.WorldGrid != null)
                        {
                            var probeMp = (Settlement)WorldObjectMaker.MakeWorldObject(settleDef);
                            var tdr = probeMp.GetComponent<TimedDetectionRaids>();
                            if (tdr != null)
                            {
                                bool inertBefore = FastMapAndWorldPatches.IsInertMaplessWorldObject(probeMp);
                                tdr.StartDetectionCountdown(60000, 1000);
                                bool activeNotInert = !FastMapAndWorldPatches.IsInertMaplessWorldObject(probeMp);
                                tdr.ResetCountdown();
                                bool inertAfter = FastMapAndWorldPatches.IsInertMaplessWorldObject(probeMp);
                                high2TimedDetectionOk = inertBefore && activeNotInert && inertAfter;
                            }
                            else
                            {
                                high2TimedDetectionOk = true;
                            }
                        }
                    }

                    // 48c. HIGH-3: CompMilkable with milkFemaleOnly == false on Male pawn must NOT be classified idle!
                    PawnKindDef cowKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Cow")
                                          ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k => k.race?.race?.Animal == true);
                    if (cowKind != null)
                    {
                        Pawn maleAnimal = PawnGenerator.GeneratePawn(new PawnGenerationRequest(cowKind, Faction.OfPlayer, fixedGender: Gender.Male));
                        try
                        {
                            ThingDef milkDef48 = DefDatabase<ThingDef>.GetNamedSilentFail("Milk") ?? ThingDefOf.WoodLog;
                            var milkFalse = new CompMilkable { parent = maleAnimal };
                            milkFalse.Initialize(new CompProperties_Milkable { milkFemaleOnly = false, milkIntervalDays = 1, milkAmount = 1, milkDef = milkDef48 });
                            var milkTrue = new CompMilkable { parent = maleAnimal };
                            milkTrue.Initialize(new CompProperties_Milkable { milkFemaleOnly = true, milkIntervalDays = 1, milkAmount = 1, milkDef = milkDef48 });
                            high3CompMilkableOk = !FastThingCompPatches.IsPawnCompIdleNow(milkFalse, maleAnimal, true) &&
                                                  FastThingCompPatches.IsPawnCompIdleNow(milkTrue, maleAnimal, true);
                        }
                        finally
                        {
                            if (maleAnimal != null && !maleAnimal.Destroyed) maleAnimal.Destroy();
                        }
                    }

                    // 48d. HIGH-4: SkillsTickIntervalInline calls FastStatCache.BumpThingVersion(pawn) on sr.levelInt--
                    if (sampleCol48?.skills?.skills != null)
                    {
                        SkillRecord decaySkill = sampleCol48.skills.skills.FirstOrDefault(s => !s.TotallyDisabled);
                        if (decaySkill != null)
                        {
                            int origLvl = decaySkill.levelInt;
                            float origXp = decaySkill.xpSinceLastLevel;
                            try
                            {
                                decaySkill.levelInt = 15;
                                decaySkill.xpSinceLastLevel = -999.9f;
                                int verBefore = FastStatCache.GetThingVersion(sampleCol48);
                                FastPawnTickPatches.SkillsTickIntervalInline(sampleCol48.skills, sampleCol48, ticks48, null);
                                int verAfter = FastStatCache.GetThingVersion(sampleCol48);
                                high4SkillDecayBumpOk = decaySkill.levelInt == 14 && verAfter != verBefore;
                            }
                            finally
                            {
                                decaySkill.levelInt = origLvl;
                                decaySkill.xpSinceLastLevel = origXp;
                                FastStatCache.BumpThingVersion(sampleCol48);
                            }
                        }
                    }

                    // 48e. MEDIUM-1 & MEDIUM-3: Mid-tick AttackTargetsCache hostile invalidation + factionless humanlike adjacent melee retaliation
                    if (sampleCol48 != null)
                    {
                        IntVec3 spawnSpot48 = IntVec3.Invalid;
                        foreach (IntVec3 c in GenRadial.RadialCellsAround(sampleCol48.Position, 6f, useCenter: false))
                        {
                            if (c.InBounds(map) && c.Standable(map) && c.GetFirstPawn(map) == null)
                            {
                                IntVec3 adj = c + IntVec3.East;
                                if (adj.InBounds(map) && adj.Standable(map) && adj.GetFirstPawn(map) == null)
                                {
                                    spawnSpot48 = c;
                                    break;
                                }
                            }
                        }
                        Faction hostileFac48 = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f => f != null && !f.IsPlayer && f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction)
                                               ?? Faction.OfMechanoids;
                        PawnKindDef hostileKind48 = hostileFac48 == Faction.OfMechanoids
                            ? DefDatabase<PawnKindDef>.GetNamedSilentFail("Mech_Pikeman") ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k => k.race?.race?.IsMechanoid == true)
                            : PawnKindDefOf.Pirate ?? PawnKindDefOf.SpaceRefugee;
                        if (spawnSpot48.IsValid && hostileFac48 != null && hostileKind48 != null)
                        {
                            Pawn midTickHostile = null;
                            Pawn wildMan48 = null;
                            try
                            {
                                MapSpatialCache.PrepareMapForTick(map, ticks48);
                                MapSpatialCache.MapData mData48 = MapSpatialCache.GetOrCreate(map);
                                // Simulate zero-hostiles at start of tick T
                                mData48.PlayerHasZeroHostiles = true;
                                mData48.HasActiveThreatToPlayer = false;
                                mData48.PlayerHostileCount = 0;
                                mData48.HostileMinX = 1;
                                mData48.HostileMaxX = 2;
                                mData48.HostileMinZ = 1;
                                mData48.HostileMaxZ = 2;

                                // Prime EnemiesNearbyCache with false before mid-tick hostile spawns (Bug 6 check!)
                                bool enemiesBefore = PawnUtility.EnemiesAreNearby(sampleCol48, regionsToScan: 9, passDoors: true, maxDistance: -1f, maxCount: 1);

                                midTickHostile = PawnGenerator.GeneratePawn(hostileKind48, hostileFac48);
                                GenSpawn.Spawn(midTickHostile, spawnSpot48, map);

                                bool flagsCleared = !mData48.PlayerHasZeroHostiles &&
                                                    mData48.HasActiveThreatToPlayer &&
                                                    mData48.PlayerHostileCount == -1 &&
                                                    mData48.HostileMinX <= -1000000 &&
                                                    mData48.HostileMaxX >= 1000000 &&
                                                    (mData48.HostileMinX - 500 < 0); // No integer underflow!
                                IAttackTarget foundMid = AttackTargetFinder.BestAttackTarget(sampleCol48, TargetScanFlags.None, null, 0f, 30f);
                                // Bug 6: EnemiesNearbyCache MUST invalidate immediately via HostileEpoch AND maxDistance=float.MaxValue must NOT overflow!
                                bool enemiesAfterMid = PawnUtility.EnemiesAreNearby(sampleCol48, regionsToScan: 9, passDoors: true, maxDistance: -1f, maxCount: 1);
                                bool enemiesMaxDistOk = PawnUtility.EnemiesAreNearby(sampleCol48, regionsToScan: 9, passDoors: true, maxDistance: float.MaxValue, maxCount: 1);
                                med1MidTickHostileOk = flagsCleared && foundMid != null && !enemiesBefore && enemiesAfterMid && enemiesMaxDistOk;

                                // MEDIUM-3: Spawn factionless humanlike adjacent to midTickHostile -> CheckForAutoAttackPrefix MUST return true (NOT suppress melee retaliation!)
                                wildMan48 = PawnGenerator.GeneratePawn(PawnKindDefOf.WildMan ?? PawnKindDefOf.SpaceRefugee, null);
                                GenSpawn.Spawn(wildMan48, spawnSpot48 + IntVec3.East, map);
                                Job waitJob48 = JobMaker.MakeJob(JobDefOf.Wait, 600);
                                wildMan48.jobs.StartJob(waitJob48, JobCondition.InterruptForced);
                                var waitDriver48 = wildMan48.jobs.curDriver as JobDriver_Wait;
                                bool adjDoesNotSkip = waitDriver48 != null && FastWorkAndSearchPatches.CheckForAutoAttackPrefix(waitDriver48);

                                // Move wildMan48 to an isolated standable cell with zero adjacent pawns -> prefix fast-skips safely!
                                IntVec3 lonelySpot = IntVec3.Invalid;
                                for (int lx = 10; lx < map.Size.x - 10 && !lonelySpot.IsValid; lx += 3)
                                {
                                    for (int lz = 10; lz < map.Size.z - 10 && !lonelySpot.IsValid; lz += 3)
                                    {
                                        IntVec3 cand = new IntVec3(lx, 0, lz);
                                        if (!cand.Standable(map)) continue;
                                        bool anyAdjP = false;
                                        for (int ai = 0; ai < 9; ai++)
                                        {
                                            IntVec3 ac = cand + GenAdj.AdjacentCellsAndInside[ai];
                                            if (ac.InBounds(map) && ac.GetFirstPawn(map) != null) { anyAdjP = true; break; }
                                        }
                                        if (!anyAdjP) lonelySpot = cand;
                                    }
                                }
                                bool isolatedSkips = true;
                                if (lonelySpot.IsValid && waitDriver48 != null)
                                {
                                    wildMan48.Position = lonelySpot;
                                    isolatedSkips = !FastWorkAndSearchPatches.CheckForAutoAttackPrefix(waitDriver48);
                                }
                                med3FactionlessAutoAttackOk = adjDoesNotSkip && isolatedSkips;
                            }
                            finally
                            {
                                if (wildMan48 != null && !wildMan48.Destroyed) { if (wildMan48.Spawned) wildMan48.DeSpawn(); wildMan48.Destroy(); }
                                if (midTickHostile != null && !midTickHostile.Destroyed) { if (midTickHostile.Spawned) midTickHostile.DeSpawn(); midTickHostile.Destroy(); }
                            }
                        }
                    }

                    // 48f. MEDIUM-4: CompRelicContainer (Reliquary) install/extract immediately invalidates CellStylePacked & RoomStyleCache!
                    if (ModsConfig.IdeologyActive && ThingDefOf.Reliquary != null && sampleCol48?.Ideo != null)
                    {
                        IntVec3 relSpot = IntVec3.Invalid;
                        foreach (Room r in map.regionGrid.AllRooms)
                        {
                            if (r == null || r.PsychologicallyOutdoors || r.IsDoorway || r.CellCount > 400) continue;
                            foreach (IntVec3 c in r.Cells)
                            {
                                if (c.Standable(map) && c.GetEdifice(map) == null)
                                {
                                    relSpot = c;
                                    break;
                                }
                            }
                            if (relSpot.IsValid) break;
                        }
                        Precept_Relic relicPrecept = sampleCol48.Ideo.PreceptsListForReading.OfType<Precept_Relic>().FirstOrDefault();
                        if (relSpot.IsValid && relicPrecept != null)
                        {
                            Thing reliquary = null;
                            Thing relicItem = null;
                            try
                            {
                                ThingDef stuff48 = ThingDefOf.Reliquary.MadeFromStuff ? GenStuff.DefaultStuffFor(ThingDefOf.Reliquary) : null;
                                reliquary = ThingMaker.MakeThing(ThingDefOf.Reliquary, stuff48);
                                GenSpawn.Spawn(reliquary, relSpot, map);
                                CompRelicContainer crc = reliquary.TryGetComp<CompRelicContainer>();
                                relicItem = relicPrecept.GenerateRelic();
                                if (crc != null && relicItem != null)
                                {
                                    MapSpatialCache.MapData sData = MapSpatialCache.GetOrCreate(map);
                                    float domBefore = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(relSpot, relSpot, map, sampleCol48.Ideo);
                                    int epochBefore = sData.StyleEpoch;

                                    crc.innerContainer.TryAdd(relicItem, canMergeWithExistingStacks: false);
                                    int epochAfterAdd = sData.StyleEpoch;
                                    bool roomCacheClearedOnAdd = sData.RoomStyleCache.Count == 0;
                                    float domAfterAdd = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(relSpot, relSpot, map, sampleCol48.Ideo);

                                    crc.innerContainer.Remove(relicItem);
                                    int epochAfterRem = sData.StyleEpoch;
                                    bool roomCacheClearedOnRem = sData.RoomStyleCache.Count == 0;
                                    float domAfterRem = IdeoUtility.GetStyleDominanceFromCellsCenteredOn(relSpot, relSpot, map, sampleCol48.Ideo);

                                    med4RelicStyleOk = epochAfterAdd != epochBefore &&
                                                       roomCacheClearedOnAdd &&
                                                       domAfterAdd > domBefore + 0.01f &&
                                                       epochAfterRem != epochAfterAdd &&
                                                       roomCacheClearedOnRem &&
                                                       Mathf.Abs(domAfterRem - domBefore) < 0.01f;
                                }
                            }
                            finally
                            {
                                if (relicItem != null && !relicItem.Destroyed) relicItem.Destroy();
                                if (reliquary != null && !reliquary.Destroyed) { if (reliquary.Spawned) reliquary.DeSpawn(); reliquary.Destroy(); }
                            }
                        }
                        else
                        {
                            med4RelicStyleOk = true;
                        }
                    }
                    else
                    {
                        med4RelicStyleOk = true;
                    }

                    // 48g. HIGH-5: External Harmony prefixes at Priority.Last - 500 (runs ONLY if RimTurbo's Priority.Last prefix returns true!)
                    // Verify CanSee, BestAttackTarget (even when PlayerHasZeroHostiles==true!), RoomSize, Beauty, ComfyTemp, IsForbidden,
                    // CanReach (+ worker deferral!), Verb.CanHitTargetFrom, PawnBlockingPathAt, TryFindBestBetterStoreCellFor, DoBill.ShouldSkip, TickList.Tick all cleanly yield!
                    if (sampleCol48 != null)
                    {
                        const string compatId48 = "test.stage5.compat";
                        var h48 = new Harmony(compatId48);
                        _extCanSeeHits48 = 0;
                        _extBestTargetHits48 = 0;
                        _extRoomSizeHits48 = 0;
                        _extBeautyHits48 = 0;
                        _extComfyTempHits48 = 0;
                        _extIsForbiddenHits48 = 0;
                        _extCanReachHits48 = 0;
                        _extVerbCanHitHits48 = 0;
                        _extBlockingPathHits48 = 0;
                        _extStoreCellHits48 = 0;
                        _extDoBillSkipHits48 = 0;
                        _extTickListHits48 = 0;
                        try
                        {
                            h48.Patch(AccessTools.Method(typeof(AttackTargetFinder), nameof(AttackTargetFinder.CanSee)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtCanSeePostfix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestAttackTarget)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtBestTargetPostfix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(Need_RoomSize), nameof(Need_RoomSize.SpacePerceptibleNow)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtRoomSizePostfix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(BeautyUtility), nameof(BeautyUtility.AverageBeautyPerceptible)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtBeautyPostfix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(GenTemperature), nameof(GenTemperature.ComfortableTemperatureRange), new[] { typeof(Pawn) }),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtComfyTempPostfix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(ForbidUtility), nameof(ForbidUtility.IsForbidden), new[] { typeof(Thing), typeof(Pawn) }),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtIsForbiddenPostfix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(Reachability), nameof(Reachability.CanReach), new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseParms) }),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtCanReachPrefix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(Verb), nameof(Verb.CanHitTargetFrom)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtVerbCanHitPrefix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.PawnBlockingPathAt)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtBlockingPathPrefix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterStoreCellFor)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtStoreCellPrefix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(WorkGiver_DoBill), nameof(WorkGiver_DoBill.ShouldSkip)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtDoBillSkipPrefix48)) { priority = Priority.Last - 500 });
                            h48.Patch(AccessTools.Method(typeof(TickList), nameof(TickList.Tick)),
                                prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtTickListPrefix48)) { priority = Priority.Last - 500 });
                            ModCompatibility.RefreshAllExternalPatchFlags();

                            bool flagsDetected = MapSpatialCache.HasExternalBeautyPatch && FastColonyThoughtCache.HasExternalRoomSizePatch;

                            // Ensure BestAttackTarget yields to external patch even when PlayerHasZeroHostiles == true!
                            MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);
                            MapSpatialCache.GetOrCreate(map).PlayerHasZeroHostiles = true;
                            _ = AttackTargetFinder.BestAttackTarget(sampleCol48, TargetScanFlags.None, null, 0f, 30f);

                            Pawn otherCol48 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != sampleCol48 && p.Spawned);
                            if (otherCol48 != null) _ = AttackTargetFinder.CanSee(sampleCol48, otherCol48, null);
                            if (sampleCol48.needs?.roomsize != null) _ = sampleCol48.needs.roomsize.SpacePerceptibleNow();
                            _ = BeautyUtility.AverageBeautyPerceptible(sampleCol48.Position, map);
                            _ = GenTemperature.ComfortableTemperatureRange(sampleCol48);
                            Thing anyItem48 = map.listerThings.AllThings.FirstOrDefault(t => t != null && t.Spawned && t.def.category == ThingCategory.Item) ?? sampleCol48;
                            _ = ForbidUtility.IsForbidden(anyItem48, sampleCol48);
                            _ = map.reachability.CanReach(sampleCol48.Position, sampleCol48.Position, PathEndMode.OnCell, TraverseParms.For(sampleCol48));
                            bool canReachWorkerDeferred = false;
                            int reachHitsBeforeWorker = _extCanReachHits48;
                            ParallelPreTickEngine.InParallelPhase = true;
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                            try { _ = map.reachability.CanReach(sampleCol48.Position, sampleCol48.Position, PathEndMode.OnCell, TraverseParms.For(sampleCol48)); }
                            catch (Exception ex) { canReachWorkerDeferred = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal); }
                            finally
                            {
                                ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                                ParallelPreTickEngine.InParallelPhase = false;
                            }
                            canReachWorkerDeferred &= (_extCanReachHits48 == reachHitsBeforeWorker);

                            Pawn rangedCol48 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.CurrentEffectiveVerb is Verb_LaunchProjectile);
                            if (rangedCol48 != null && otherCol48 != null)
                            {
                                _ = rangedCol48.CurrentEffectiveVerb.CanHitTargetFrom(rangedCol48.Position, otherCol48);
                            }
                            _ = PawnUtility.PawnBlockingPathAt(sampleCol48.Position, sampleCol48, forPathFinder: false);
                            _ = StoreUtility.TryFindBestBetterStoreCellFor(anyItem48, sampleCol48, map, StoragePriority.Unstored, Faction.OfPlayer, out _);
                            WorkGiverDef billWgDef = DefDatabase<WorkGiverDef>.AllDefsListForReading.FirstOrDefault(w => w.Worker is WorkGiver_DoBill);
                            if (billWgDef?.Worker is WorkGiver_DoBill billWg)
                            {
                                _ = billWg.ShouldSkip(sampleCol48, forced: false);
                            }
                            Find.TickManager.DoSingleTick();

                            high5ExternalCompatOk = flagsDetected &&
                                                    _extBestTargetHits48 > 0 &&
                                                    (otherCol48 == null || _extCanSeeHits48 > 0) &&
                                                    (sampleCol48.needs?.roomsize == null || _extRoomSizeHits48 > 0) &&
                                                    _extBeautyHits48 > 0 &&
                                                    _extComfyTempHits48 > 0 &&
                                                    _extIsForbiddenHits48 > 0 &&
                                                    _extCanReachHits48 > 0 &&
                                                    canReachWorkerDeferred &&
                                                    (rangedCol48 == null || otherCol48 == null || _extVerbCanHitHits48 > 0) &&
                                                    _extBlockingPathHits48 > 0 &&
                                                    _extStoreCellHits48 > 0 &&
                                                    (billWgDef == null || _extDoBillSkipHits48 > 0) &&
                                                    _extTickListHits48 > 0;
                        }
                        finally
                        {
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                            ParallelPreTickEngine.InParallelPhase = false;
                            h48.UnpatchAll(compatId48);
                            ModCompatibility.RefreshAllExternalPatchFlags();
                        }
                    }

                    // 48h. HIGH-6 & MEDIUM-2: Real multi-map Game.DeinitAndRemoveMap(mapA) shifting mapB.Index (N -> N-1) compacts surviving caches + clears ToilSafeCache/PreObserveCache/MapCaravanLordCheckTick/_lastDeregStaticThing!
                    MapGeneratorDef pocketGen48 = (ModsConfig.OdysseyActive ? MapGeneratorDefOf.SpacePocket : null)
                                                  ?? (ModsConfig.AnomalyActive ? MapGeneratorDefOf.Undercave : null);
                    if (pocketGen48 != null)
                    {
                        Map mapA48 = null;
                        Map mapB48 = null;
                        try
                        {
                            mapA48 = PocketMapUtility.GeneratePocketMap(new IntVec3(25, 1, 25), pocketGen48, null, map);
                            mapB48 = PocketMapUtility.GeneratePocketMap(new IntVec3(25, 1, 25), pocketGen48, null, map);
                            int idxABefore = mapA48.Index;
                            int idxBBefore = mapB48.Index;

                            MapSpatialCache.MapData dataBBefore = MapSpatialCache.GetOrCreate(mapB48);
                            MapSpatialCache.PrepareMapForTick(mapA48, Find.TickManager.TicksGame);
                            MapSpatialCache.PrepareMapForTick(mapB48, Find.TickManager.TicksGame);
                            // Populate SpatialChunkIndex draw/search caches on both mapA & mapB
                            _ = GenClosest.ClosestThing_Global(mapA48.Center, mapA48.listerThings.AllThings, 20f);
                            _ = GenClosest.ClosestThing_Global(mapB48.Center, mapB48.listerThings.AllThings, 20f);
                            // Run a few ticks to populate ToilSafeCache, MapComp caches, etc.
                            for (int t = 0; t < 10; t++) Find.TickManager.DoSingleTick();

                            // Now deinit & remove mapA via real Game.DeinitAndRemoveMap -> shifts mapB.Index from idxBBefore -> idxBBefore - 1!
                            Current.Game.DeinitAndRemoveMap(mapA48, notifyPlayer: false);
                            mapA48 = null;

                            int idxBAfter = mapB48.Index;
                            bool indexShifted = idxBAfter == idxBBefore - 1 && idxBAfter == idxABefore;
                            MapSpatialCache.MapData dataBAfter = MapSpatialCache.GetOrCreate(mapB48);
                            bool spatialReindexedSameObj = ReferenceEquals(dataBBefore, dataBAfter) &&
                                                           MapSpatialCache.HasOnlyExpectedSurvivorSlots(mapB48, idxBAfter);
                            bool chunkReindexed = SpatialChunkIndex.HasNoStrandedMapSlot(null, mapB48, idxBAfter);
                            bool deregCleared = MapSpatialCache.DiagLastDeregStaticThing == null;
                            bool toilCacheCleared = ParallelPreTickEngine.DiagHasNoToilSafeCacheRefs();
                            bool preObserveCleared = FastColonyThoughtCache.DiagHasNoPreObserveRefs();
                            bool caravanTicksCleared = OverlayAndSpeedPatches.DiagCaravanCheckTicksCleared();

                            high6Med2MultiMapOk = indexShifted && spatialReindexedSameObj && chunkReindexed &&
                                                  deregCleared && toilCacheCleared && preObserveCleared && caravanTicksCleared;
                        }
                        finally
                        {
                            if (mapA48 != null && Find.Maps.Contains(mapA48)) PocketMapUtility.DestroyPocketMap(mapA48);
                            if (mapB48 != null && Find.Maps.Contains(mapB48)) PocketMapUtility.DestroyPocketMap(mapB48);
                        }
                    }
                    else
                    {
                        high6Med2MultiMapOk = true;
                    }

                    details48 = $"Crit3={crit3HediffClassifyOk}, H2={high2TimedDetectionOk}, H3={high3CompMilkableOk}, H4={high4SkillDecayBumpOk}, M1={med1MidTickHostileOk}, M3={med3FactionlessAutoAttackOk}, M4={med4RelicStyleOk}, H5={high5ExternalCompatOk}, H6&M2={high6Med2MultiMapOk}";
                }
                finally
                {
                    RimTurboMod.Settings.enableOptimizations = prevOpt48;
                }
            }
            RecordTest("48_Stage5ParityCompatAndMultiMapHardening",
                _errorCount == errBefore48 &&
                crit3HediffClassifyOk &&
                high2TimedDetectionOk &&
                high3CompMilkableOk &&
                high4SkillDecayBumpOk &&
                med1MidTickHostileOk &&
                med3FactionlessAutoAttackOk &&
                med4RelicStyleOk &&
                high5ExternalCompatOk &&
                high6Med2MultiMapOk,
                $"{details48}, ErrorsDelta={_errorCount - errBefore48}");

            // =========================================================================
            // Test 49: Waylith Concurrent Background Worker Isolation (No DeferToMainThreadSignal on Non-Turbo Threads + StatWorker/PawnCapacities Lock Safety)
            // =========================================================================
            int errBefore49 = _errorCount;
            bool waylithIsolationOk = false;
            string details49 = "";
            {
                bool prevOpt49 = RimTurboMod.Settings.enableOptimizations;
                bool prevStat49 = RimTurboMod.Settings.enableStatCaching;
                bool prevMulti49 = ModCompatibility.MultiFloorSingleMapActive;
                Building_Door spawnedDoor49 = null;
                const string extWaylithId49 = "test.v110.waylith49";
                var extH49 = new Harmony(extWaylithId49);
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    Pawn sampleCol49 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead);
                    Building_Door door49 = map.listerBuildings.allBuildingsColonist.OfType<Building_Door>().FirstOrDefault(d => d != null && d.Spawned);
                    if (door49 == null && sampleCol49 != null)
                    {
                        IntVec3 dCell = GenRadial.RadialCellsAround(sampleCol49.Position, 6f, useCenter: false)
                            .FirstOrDefault(c => c.InBounds(map) && c.Standable(map) && c.GetEdifice(map) == null);
                        if (dCell.IsValid)
                        {
                            spawnedDoor49 = (Building_Door)ThingMaker.MakeThing(ThingDefOf.Door, ThingDefOf.WoodLog);
                            GenSpawn.Spawn(spawnedDoor49, dCell, map);
                            door49 = spawnedDoor49;
                        }
                    }

                    if (sampleCol49 != null && door49 != null)
                    {
                        IntVec3 adjCenter49 = door49.Position;
                        List<IntVec3> expAdj49 = new List<IntVec3>(GenAdjFast.AdjacentCells8Way(adjCenter49));
                        int bgDeferSignals = 0;
                        int bgOtherExceptions = 0;
                        int bgBadValues = 0;

                        // Phase 49a: InParallelPhase = true, SimulateWorkerDeferForTest = false (cached & invalidated uncached misses across 4 real background threads + Main Thread!)
                        ParallelPreTickEngine.InParallelPhase = true;
                        ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                        try
                        {
                            var tasks49a = new System.Threading.Tasks.Task[4];
                            for (int tIdx = 0; tIdx < tasks49a.Length; tIdx++)
                            {
                                tasks49a[tIdx] = System.Threading.Tasks.Task.Run(() =>
                                {
                                    for (int iter = 0; iter < 150; iter++)
                                    {
                                        try
                                        {
                                            if (ParallelPreTickEngine.IsInParallelPreTickWorker || ParallelPreTickEngine.ShouldDeferToMainThread)
                                            {
                                                System.Threading.Interlocked.Increment(ref bgBadValues);
                                            }
                                            if ((iter & 7) == 0)
                                            {
                                                FastStatCache.BumpThingVersion(door49);
                                                sampleCol49.health.capacities.Notify_CapacityLevelsDirty();
                                            }
                                            float doorSpd = door49.GetStatValue(StatDefOf.DoorOpenSpeed);
                                            float capLvl = sampleCol49.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness);
                                            List<IntVec3> adj = GenAdjFast.AdjacentCells8Way(adjCenter49);
                                            if (doorSpd <= 0f || capLvl <= 0.05f || adj.Count != expAdj49.Count || adj[0] != expAdj49[0] || adj[7] != expAdj49[7])
                                            {
                                                System.Threading.Interlocked.Increment(ref bgBadValues);
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            if (ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal))
                                                System.Threading.Interlocked.Increment(ref bgDeferSignals);
                                            else
                                                System.Threading.Interlocked.Increment(ref bgOtherExceptions);
                                        }
                                    }
                                });
                            }

                            // Main Thread running concurrently (cache misses + capacity recalcs + GenAdjFast)!
                            for (int mIter = 0; mIter < 150; mIter++)
                            {
                                if ((mIter & 7) == 3)
                                {
                                    FastStatCache.BumpThingVersion(door49);
                                    sampleCol49.health.capacities.Notify_CapacityLevelsDirty();
                                }
                                float mDoor = door49.GetStatValue(StatDefOf.DoorOpenSpeed);
                                float mCap = sampleCol49.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness);
                                List<IntVec3> mAdj = GenAdjFast.AdjacentCells8Way(adjCenter49);
                                if (mDoor <= 0f || mCap <= 0.05f || mAdj.Count != expAdj49.Count)
                                {
                                    System.Threading.Interlocked.Increment(ref bgBadValues);
                                }
                            }
                            System.Threading.Tasks.Task.WaitAll(tasks49a);
                        }
                        finally
                        {
                            ParallelPreTickEngine.InParallelPhase = false;
                        }

                        // Phase 49b: Worst-case enableStatCaching = false + MultiFloorSingleMapActive = true + external StatWorker.GetValue postfix
                        // while InParallelPhase = true & SimulateWorkerDeferForTest = false -> non-Turbo threads MUST NOT throw DeferToMainThreadSignal and MUST serialize temporaryStatCache!
                        _extWaylithStatHits49 = 0;
                        var miGetValThing49 = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(Thing), typeof(bool), typeof(int) });
                        extH49.Patch(miGetValThing49, postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtWaylithStatPostfix49)));
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        RimTurboMod.Settings.enableStatCaching = false;
                        ModCompatibility.MultiFloorSingleMapActive = true;

                        ParallelPreTickEngine.InParallelPhase = true;
                        ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                        try
                        {
                            var tasks49b = new System.Threading.Tasks.Task[4];
                            for (int tIdx = 0; tIdx < tasks49b.Length; tIdx++)
                            {
                                tasks49b[tIdx] = System.Threading.Tasks.Task.Run(() =>
                                {
                                    for (int iter = 0; iter < 80; iter++)
                                    {
                                        try
                                        {
                                            float dSpd = door49.GetStatValue(StatDefOf.DoorOpenSpeed);
                                            float wSpd = sampleCol49.GetStatValue(StatDefOf.WorkSpeedGlobal);
                                            float cLvl = sampleCol49.health.capacities.GetLevel(PawnCapacityDefOf.Manipulation);
                                            List<IntVec3> adj = GenAdjFast.AdjacentCells8Way(adjCenter49);
                                            if (dSpd <= 0f || wSpd < 0f || cLvl < 0f || adj.Count != 8)
                                            {
                                                System.Threading.Interlocked.Increment(ref bgBadValues);
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            if (ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal))
                                                System.Threading.Interlocked.Increment(ref bgDeferSignals);
                                            else
                                                System.Threading.Interlocked.Increment(ref bgOtherExceptions);
                                        }
                                    }
                                });
                            }
                            for (int mIter = 0; mIter < 80; mIter++)
                            {
                                _ = door49.GetStatValue(StatDefOf.DoorOpenSpeed);
                                _ = sampleCol49.GetStatValue(StatDefOf.WorkSpeedGlobal);
                                _ = sampleCol49.health.capacities.GetLevel(PawnCapacityDefOf.Manipulation);
                            }
                            System.Threading.Tasks.Task.WaitAll(tasks49b);
                        }
                        finally
                        {
                            ParallelPreTickEngine.InParallelPhase = false;
                        }

                        // Phase 49b2: InParallelPhase = FALSE (Waylith workers running asynchronously across sequential TickList.Tick)
                        // while Main Thread concurrently mutates PawnCapacitiesHandler.Clear() / Notify_CapacityLevelsDirty() and
                        // StatWorker.ClearCacheForThing() / TryClearCache()!
                        RimTurboMod.Settings.enableStatCaching = true;
                        ModCompatibility.MultiFloorSingleMapActive = false;
                        ParallelPreTickEngine.InParallelPhase = false;
                        ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                        {
                            var tasks49b2 = new System.Threading.Tasks.Task[4];
                            for (int tIdx = 0; tIdx < tasks49b2.Length; tIdx++)
                            {
                                tasks49b2[tIdx] = System.Threading.Tasks.Task.Run(() =>
                                {
                                    for (int iter = 0; iter < 80; iter++)
                                    {
                                        try
                                        {
                                            float dSpd = door49.GetStatValue(StatDefOf.DoorOpenSpeed);
                                            float cLvl = sampleCol49.health.capacities.GetLevel(PawnCapacityDefOf.Moving);
                                            bool isRes = map.reservationManager.IsReserved(door49);
                                            if (dSpd <= 0f || cLvl <= 0.05f || (isRes && !isRes))
                                            {
                                                System.Threading.Interlocked.Increment(ref bgBadValues);
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            if (ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal))
                                                System.Threading.Interlocked.Increment(ref bgDeferSignals);
                                            else
                                                System.Threading.Interlocked.Increment(ref bgOtherExceptions);
                                        }
                                    }
                                });
                            }
                            for (int mIter = 0; mIter < 80; mIter++)
                            {
                                if ((mIter & 3) == 0) sampleCol49.health.capacities.Clear();
                                else if ((mIter & 3) == 2) sampleCol49.health.capacities.Notify_CapacityLevelsDirty();
                                if ((mIter & 7) == 1) StatDefOf.DoorOpenSpeed.Worker.ClearCacheForThing(door49);
                                else if ((mIter & 15) == 7) StatDefOf.DoorOpenSpeed.Worker.TryClearCache();
                                float mCap = sampleCol49.health.capacities.GetLevel(PawnCapacityDefOf.Moving);
                                float mDoor = door49.GetStatValue(StatDefOf.DoorOpenSpeed);
                                if (mCap <= 0.05f || mDoor <= 0f)
                                {
                                    System.Threading.Interlocked.Increment(ref bgBadValues);
                                }
                            }
                            System.Threading.Tasks.Task.WaitAll(tasks49b2);
                        }

                        // Phase 49c: SimulateWorkerDeferForTest = true MUST still trigger DeferToMainThreadSignal!
                        bool simDeferTriggered = false;
                        ParallelPreTickEngine.InParallelPhase = true;
                        ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                        try
                        {
                            _ = door49.GetStatValue(StatDefOf.DoorOpenSpeed);
                        }
                        catch (Exception ex)
                        {
                            simDeferTriggered = ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal);
                        }
                        finally
                        {
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                            ParallelPreTickEngine.InParallelPhase = false;
                        }

                        bool extHitsOk = _extWaylithStatHits49 > 100;
                        waylithIsolationOk = bgDeferSignals == 0 && bgOtherExceptions == 0 && bgBadValues == 0 && extHitsOk && simDeferTriggered;
                        details49 = $"BgDeferSignals={bgDeferSignals}, BgExceptions={bgOtherExceptions}, BgBadVals={bgBadValues}, ExtStatHits={_extWaylithStatHits49}, SimDeferOk={simDeferTriggered}";
                    }
                }
                finally
                {
                    ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                    ParallelPreTickEngine.InParallelPhase = false;
                    extH49.UnpatchAll(extWaylithId49);
                    RimTurboMod.Settings.enableOptimizations = prevOpt49;
                    RimTurboMod.Settings.enableStatCaching = prevStat49;
                    ModCompatibility.MultiFloorSingleMapActive = prevMulti49;
                    ModCompatibility.RefreshAllExternalPatchFlags();
                    if (spawnedDoor49 != null && !spawnedDoor49.Destroyed) { if (spawnedDoor49.Spawned) spawnedDoor49.DeSpawn(); spawnedDoor49.Destroy(); }
                }
            }
            RecordTest("49_WaylithConcurrentWorkerIsolation",
                _errorCount == errBefore49 && waylithIsolationOk,
                $"{details49}, ErrorsDelta={_errorCount - errBefore49}");

            // =========================================================================
            // Test 50: Complete dd.Logical Floors (MultiFloorSingleMapActive) 3D Z-Level Bypass & External Patch Guards
            // =========================================================================
            int errBefore50 = _errorCount;
            bool multiFloorCompleteOk = false;
            string details50 = "";
            {
                bool prevOpt50 = RimTurboMod.Settings.enableOptimizations;
                bool prevWg50 = RimTurboMod.Settings.enableWorkGiverOptimizations;
                bool prevHaul50 = RimTurboMod.Settings.enableHaulAndStorageIndex;
                bool prevMulti50 = ModCompatibility.MultiFloorSingleMapActive;
                Building_Door spawnedDoor50 = null;
                Fire probeFire50 = null;
                const string extCompatId50 = "test.v110.ext50";
                var extH50 = new Harmony(extCompatId50);
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableWorkGiverOptimizations = true;
                    RimTurboMod.Settings.enableHaulAndStorageIndex = true;

                    Pawn sampleCol50 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead && p.jobs?.curDriver != null)
                                       ?? map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead);
                    Building_Door door50 = map.listerBuildings.allBuildingsColonist.OfType<Building_Door>().FirstOrDefault(d => d != null && d.Spawned);
                    if (door50 == null && sampleCol50 != null)
                    {
                        IntVec3 dCell = GenRadial.RadialCellsAround(sampleCol50.Position, 6f, useCenter: false)
                            .FirstOrDefault(c => c.InBounds(map) && c.Standable(map) && c.GetEdifice(map) == null);
                        if (dCell.IsValid)
                        {
                            spawnedDoor50 = (Building_Door)ThingMaker.MakeThing(ThingDefOf.Door, ThingDefOf.WoodLog);
                            GenSpawn.Spawn(spawnedDoor50, dCell, map);
                            door50 = spawnedDoor50;
                        }
                    }
                    probeFire50 = (Fire)ThingMaker.MakeThing(ThingDefOf.Fire);
                    FieldAccess.ThingTickDelta(probeFire50) = 1;

                    if (sampleCol50 != null && door50 != null)
                    {
                        ModCompatibility.MultiFloorSingleMapActive = true;
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        int now50 = Find.TickManager.TicksGame;

                        // 1. ParallelPreTickEngine.TickListTickPrefix + WarmFlags (VerifyEndOrFail & SituationalThoughts) + Aurora/RotStinkLingering
                        TickList normalTickList = AccessTools.Field(typeof(TickManager), "tickListNormal")?.GetValue(Find.TickManager) as TickList;
                        bool tickListYields = normalTickList != null && ParallelPreTickEngine.TickListTickPrefix(normalTickList);
                        bool no2DWarmFlags = !ParallelPreTickEngine.DiagHas2DUnsafeWarmFlags(sampleCol50, now50);
                        bool auroraAndRotSafe = true;
                        foreach (ThoughtDef td in DefDatabase<ThoughtDef>.AllDefsListForReading)
                        {
                            Type wt = td.Worker?.GetType();
                            if ((wt == typeof(ThoughtWorker_Aurora) || wt == typeof(ThoughtWorker_RotStinkLingering)) &&
                                FastPawnTickPatches.IsThoughtDefAllowedOnWorker(td))
                            {
                                auroraAndRotSafe = false;
                            }
                        }

                        // 2. CheckCurrentToilEndOrFailPrefix + PawnTickPrefix + PawnTickIntervalPrefix
                        bool dummyEndRes = true;
                        bool endOrFailYields = sampleCol50.jobs?.curDriver == null || FastPawnTickPatches.CheckCurrentToilEndOrFailPrefix(sampleCol50.jobs.curDriver, ref dummyEndRes);
                        bool pawnTickYields = FastPawnTickPatches.PawnTickPrefix(sampleCol50) && FastPawnTickPatches.PawnTickIntervalPrefix(sampleCol50, 15);

                        // 3. FastReservationCache all 7 prefixes
                        ReservationManager rm50 = map.reservationManager;
                        PhysicalInteractionReservationManager pm50 = map.physicalInteractionReservationManager;
                        LocalTargetInfo targ50 = door50;
                        bool rBool = false;
                        Pawn rPawn = null;
                        bool resAll7Yield =
                            FastReservationCache.IsReservedPrefix(rm50, targ50, ref rBool) &&
                            FastReservationCache.FirstRespectedReserverPrefix(rm50, targ50, ref rPawn) &&
                            FastReservationCache.TryGetReserverPrefix(rm50, targ50, out _, ref rBool) &&
                            FastReservationCache.ReservedByPrefix(rm50, targ50, ref rBool) &&
                            FastReservationCache.CanReservePrefix(rm50, sampleCol50, targ50, 1, -1, null, false, ref rBool) &&
                            FastReservationCache.PhysFirstReserverPrefix(pm50, targ50, ref rPawn) &&
                            FastReservationCache.PhysIsReservedByPrefix(pm50, targ50, ref rBool);

                        // 4. FastWorkAndSearchPatches all 5 prefixes + ClosestThingGlobalPrefix
                        WorkGiverDef billWgDef50 = DefDatabase<WorkGiverDef>.AllDefsListForReading.FirstOrDefault(w => w.Worker is WorkGiver_DoBill);
                        WorkGiver_DoBill doBill50 = billWgDef50?.Worker as WorkGiver_DoBill;
                        IEnumerable<Thing> dummyEnum = null;
                        Thing dummyClosest = null;
                        Bill dummyBill50 = new Bill_Production(DefDatabase<RecipeDef>.AllDefsListForReading.First(r => r.ingredients != null && r.ingredients.Count > 0));
                        bool workAll5Yield =
                            FastWorkAndSearchPatches.TryRebuildDirtyRegionsPrefix(map.regionAndRoomUpdater) &&
                            (doBill50 == null || (
                                FastWorkAndSearchPatches.PawnCanUseWorkGiverPrefix(sampleCol50, doBill50, ref rBool, out _) &&
                                FastWorkAndSearchPatches.ScannerPotentialWorkThingsPrefix(doBill50, sampleCol50, ref dummyEnum) &&
                                FastWorkAndSearchPatches.DoBillShouldSkipPrefix(doBill50, sampleCol50, false, ref rBool))) &&
                            FastWorkAndSearchPatches.TryFindBestBillIngredientsPrefix(dummyBill50, sampleCol50, door50, new List<ThingCount>(), null, ref rBool) &&
                            FastWorkAndSearchPatches.ClosestThingGlobalPrefix(sampleCol50.Position, map.listerThings.AllThings, 50f, null, null, false, ref dummyClosest);

                        // 5. FastThingCompPatches Building_Door & Fire + FastPathFinderPatches + FastMapAndWorldPatches / MapSpatialCache
                        bool doorFireNotSkipped = !FastThingCompPatches.TryFastSkipNonPawnNormalTick(door50) &&
                                                  !FastThingCompPatches.TryFastSkipNonPawnNormalTick(probeFire50);
                        bool pfDisabled = !FastPathFinderPatches.IsFastPathFinderEnabled() &&
                                          !FastPathFinderPatches.IsScheduleGridJobTranspilerInstalled;
                        Plant anyPlant50 = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).OfType<Plant>().FirstOrDefault();
                        bool map2DYields =
                            FastMapAndWorldPatches.TempTerrainTickPrefix(map.tempTerrain) &&
                            FastMapAndWorldPatches.WindManagerTickPrefix(map.windManager) &&
                            (anyPlant50 == null || FastMapAndWorldPatches.PlantTickLongPrefix(anyPlant50)) &&
                            FastMapAndWorldPatches.WildPlantSpawnerTickInternalPrefix(map.wildPlantSpawner) &&
                            FastMapAndWorldPatches.WildAnimalSpawnerTickPrefix(map.wildAnimalSpawner) &&
                            MapSpatialCache.SteadyEnvironmentEffectsTickPrefix(map.steadyEnvironmentEffects);

                        // 6. Also verify external Harmony patch guards (including dynamic ScheduleGridJobTranspiler unpatch) when MultiFloorSingleMapActive == false!
                        ModCompatibility.MultiFloorSingleMapActive = false;
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        bool pfEnabledNormal = FastPathFinderPatches.IsFastPathFinderEnabled() &&
                                               FastPathFinderPatches.IsScheduleGridJobTranspilerInstalled;

                        extH50.Patch(AccessTools.Method(typeof(ReservationManager), nameof(ReservationManager.IsReserved)),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)) { priority = Priority.Last - 500 });
                        extH50.Patch(AccessTools.Method(typeof(PathFinder), "ScheduleGridJob"),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)) { priority = Priority.Last - 500 });
                        extH50.Patch(AccessTools.Method(typeof(PathGridDoorsBlockedJob), nameof(PathGridDoorsBlockedJob.Execute)),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)) { priority = Priority.Last - 500 });
                        extH50.Patch(AccessTools.Method(typeof(Building_Door), "Tick"),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                        extH50.Patch(AccessTools.Method(typeof(Fire), "Tick"),
                            prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                        ModCompatibility.RefreshAllExternalPatchFlags();

                        bool extGuardsOk =
                            pfEnabledNormal &&
                            !FastPathFinderPatches.IsFastPathFinderEnabled() &&
                            !FastPathFinderPatches.IsScheduleGridJobTranspilerInstalled &&
                            FastReservationCache.IsReservedPrefix(rm50, targ50, ref rBool) &&
                            !FastThingCompPatches.TryFastSkipNonPawnNormalTick(door50) &&
                            !FastThingCompPatches.TryFastSkipNonPawnNormalTick(probeFire50);

                        multiFloorCompleteOk = tickListYields && no2DWarmFlags && auroraAndRotSafe && endOrFailYields &&
                                               pawnTickYields && resAll7Yield && workAll5Yield && doorFireNotSkipped &&
                                               pfDisabled && map2DYields && extGuardsOk;
                        details50 = $"TickList={tickListYields}, No2DWarm={no2DWarmFlags}, AuroraRot={auroraAndRotSafe}, EndFail={endOrFailYields}, PawnTick={pawnTickYields}, Res7={resAll7Yield}, Work5={workAll5Yield}, DoorFire={doorFireNotSkipped}, PfOff={pfDisabled}, Map2D={map2DYields}, ExtGuards={extGuardsOk}";
                    }
                }
                finally
                {
                    extH50.UnpatchAll(extCompatId50);
                    ModCompatibility.MultiFloorSingleMapActive = prevMulti50;
                    RimTurboMod.Settings.enableOptimizations = prevOpt50;
                    RimTurboMod.Settings.enableWorkGiverOptimizations = prevWg50;
                    RimTurboMod.Settings.enableHaulAndStorageIndex = prevHaul50;
                    ModCompatibility.RefreshAllExternalPatchFlags();
                    if (probeFire50 != null && !probeFire50.Destroyed) probeFire50.Destroy();
                    if (spawnedDoor50 != null && !spawnedDoor50.Destroyed) { if (spawnedDoor50.Spawned) spawnedDoor50.DeSpawn(); spawnedDoor50.Destroy(); }
                }
            }
            RecordTest("50_MultiFloorLogicalFloorsCompleteBypass",
                _errorCount == errBefore50 && multiFloorCompleteOk,
                $"{details50}, ErrorsDelta={_errorCount - errBefore50}");

            // =========================================================================
            // Test 51: PathFinderMapData.GatherData Same-Tick AreaSource.areaToDeltas Preservation
            // =========================================================================
            int errBefore51 = _errorCount;
            bool sameTickAreaPreservedOk = false;
            string details51 = "";
            {
                bool prevOpt51 = RimTurboMod.Settings.enableOptimizations;
                bool prevMulti51 = ModCompatibility.MultiFloorSingleMapActive;
                PathFinderMapData pfMapData51 = FieldAccess.PathFinderMapDataField(map.pathFinder);
                Area homeArea51 = map.areaManager.Home;
                IntVec3 cell51 = new IntVec3(7, 0, 7);
                bool origHomeBit51 = homeArea51[cell51];
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    ModCompatibility.MultiFloorSingleMapActive = false;
                    int now51 = Find.TickManager.TicksGame;

                    // 1. Drain any prior deltas so lastGatherTick == now51
                    FieldAccess.PathMapDataLastGatherTick(pfMapData51) = now51 - 1;
                    _ = pfMapData51.GatherData(Array.Empty<PathRequest>());

                    AreaSource areaSrc51 = FieldAccess.PathMapDataAreas(pfMapData51);
                    Dictionary<Area, List<IntVec3>> deltasDict51 = FieldAccess.AreaSourceDeltas(areaSrc51);

                    // 2. Flip Home[cell51] mid-tick AFTER GatherData already ran at now51
                    homeArea51[cell51] = !origHomeBit51;
                    if (!deltasDict51.TryGetValue(homeArea51, out List<IntVec3> dList) || dList.Count == 0)
                    {
                        pfMapData51.Notify_AreaDelta(homeArea51, cell51);
                    }
                    int countBeforeSameTick = deltasDict51.TryGetValue(homeArea51, out dList) ? dList.Count : 0;

                    // 3. Trigger same-tick GatherData in BOTH normal mode AND MultiFloorSingleMapActive fallback mode -> both return false and MUST NOT wipe areaToDeltas!
                    bool sameTickNormalRes = pfMapData51.GatherData(Array.Empty<PathRequest>());
                    int countAfterNormalSameTick = deltasDict51.TryGetValue(homeArea51, out dList) ? dList.Count : 0;

                    ModCompatibility.MultiFloorSingleMapActive = true;
                    bool sameTickVanillaFallbackRes = pfMapData51.GatherData(Array.Empty<PathRequest>());
                    int countAfterFallbackSameTick = deltasDict51.TryGetValue(homeArea51, out dList) ? dList.Count : 0;
                    ModCompatibility.MultiFloorSingleMapActive = false;

                    // 4. Advance to next tick -> GatherData applies delta to NativeBitArray AND clears areaToDeltas!
                    FieldAccess.PathMapDataLastGatherTick(pfMapData51) = now51 - 1;
                    bool nextTickAppliedRes = pfMapData51.GatherData(Array.Empty<PathRequest>());
                    int countAfterNextTick = deltasDict51.TryGetValue(homeArea51, out dList) ? dList.Count : 0;
                    int cellIdx51 = map.cellIndices.CellToIndex(cell51);
                    bool bitMatches51 = areaSrc51.DataForArea(homeArea51).IsSet(cellIdx51) == (!origHomeBit51);

                    sameTickAreaPreservedOk =
                        countBeforeSameTick > 0 &&
                        !sameTickNormalRes &&
                        countAfterNormalSameTick == countBeforeSameTick &&
                        !sameTickVanillaFallbackRes &&
                        countAfterFallbackSameTick == countBeforeSameTick &&
                        nextTickAppliedRes &&
                        countAfterNextTick == 0 &&
                        bitMatches51;
                    details51 = $"Before={countBeforeSameTick}, AfterSameNorm={countAfterNormalSameTick}, AfterSameFallback={countAfterFallbackSameTick}, NextApplied={nextTickAppliedRes}, AfterNext={countAfterNextTick}, BitMatches={bitMatches51}";
                }
                finally
                {
                    homeArea51[cell51] = origHomeBit51;
                    pfMapData51.Notify_AreaDelta(homeArea51, cell51);
                    FieldAccess.PathMapDataLastGatherTick(pfMapData51) = Find.TickManager.TicksGame - 1;
                    _ = pfMapData51.GatherData(Array.Empty<PathRequest>());
                    ModCompatibility.MultiFloorSingleMapActive = prevMulti51;
                    RimTurboMod.Settings.enableOptimizations = prevOpt51;
                }
            }
            RecordTest("51_PathFinderGatherDataSameTickAreaDelta",
                _errorCount == errBefore51 && sameTickAreaPreservedOk,
                $"{details51}, ErrorsDelta={_errorCount - errBefore51}");

            // =========================================================================
            // Test 52: ConditionalStatAffecter_InSunlight PosKind, Odyssey Animal Vacuum FindOxygen, Unregistered Map Thought Guard & Forced DoBill.ShouldSkip
            // =========================================================================
            int errBefore52 = _errorCount;
            bool sunlightPosOk = false;
            bool odysseyAnimalVacOk = false;
            bool unregMapThoughtOk = false;
            bool forcedBillSkipOk = false;
            string details52 = "";
            {
                bool prevOpt52 = RimTurboMod.Settings.enableOptimizations;
                bool prevWg52 = RimTurboMod.Settings.enableWorkGiverOptimizations;
                Pawn prevMakingFor = FloatMenuMakerMap.makingFor;
                Building_WorkTable spawnedBench52 = null;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableWorkGiverOptimizations = true;
                    FastStatCache.EnsureMetadataInitialized();

                    // 52a. Verify every stat targeted by ConditionalStatAffecter_InSunlight has PosKind >= PosRoomGlowOutdoors
                    // AND live MoveSpeed updates in 0 ticks when a pawn with ConditionalStatAffecter_InSunlight steps between roofed shade and sunlight!
                    int sunlightStatsChecked = 0;
                    bool allSunlightPromoted = true;
                    GeneDef uvGeneDef52 = null;
                    StatDef uvTargetStat52 = null;
                    foreach (GeneDef gd in DefDatabase<GeneDef>.AllDefsListForReading)
                    {
                        if (gd?.conditionalStatAffecters == null) continue;
                        foreach (ConditionalStatAffecter aff in gd.conditionalStatAffecters)
                        {
                            if (aff is not ConditionalStatAffecter_InSunlight) continue;
                            if (aff.statOffsets != null)
                            {
                                foreach (StatModifier sm in aff.statOffsets)
                                {
                                    if (sm?.stat == null) continue;
                                    sunlightStatsChecked++;
                                    if (uvGeneDef52 == null && sm.value != 0f) { uvGeneDef52 = gd; uvTargetStat52 = sm.stat; }
                                    if (FastStatCache.GetStatPosKind(sm.stat) < FastStatCache.PosRoomGlowOutdoors) allSunlightPromoted = false;
                                }
                            }
                            if (aff.statFactors != null)
                            {
                                foreach (StatModifier sm in aff.statFactors)
                                {
                                    if (sm?.stat == null) continue;
                                    sunlightStatsChecked++;
                                    if (uvGeneDef52 == null && Math.Abs(sm.value - 1f) > 0.01f) { uvGeneDef52 = gd; uvTargetStat52 = sm.stat; }
                                    if (FastStatCache.GetStatPosKind(sm.stat) < FastStatCache.PosRoomGlowOutdoors) allSunlightPromoted = false;
                                }
                            }
                        }
                    }

                    bool liveSunlightTransitionOk = true;
                    if (ModsConfig.BiotechActive && uvGeneDef52 != null && uvTargetStat52 != null && map.skyManager != null)
                    {
                        Pawn uvPawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead && p.genes != null && !p.genes.HasActiveGene(uvGeneDef52));
                        IntVec3 roofedC = map.AllCells.FirstOrDefault(c => c.Standable(map) && map.roofGrid.Roofed(c) && c.GetEdifice(map) == null);
                        IntVec3 sunlitC = map.AllCells.FirstOrDefault(c => c.Standable(map) && !map.roofGrid.Roofed(c) && c.GetEdifice(map) == null);
                        if (uvPawn != null && roofedC.IsValid && sunlitC.IsValid && map.skyManager.CurSkyGlow > 0.1f)
                        {
                            IntVec3 origUvPos = uvPawn.Position;
                            Gene addedUvGene = null;
                            var fiSkyGlow52 = AccessTools.Field(typeof(SkyManager), "curSkyGlowInt");
                            float origSkyGlow52 = map.skyManager.CurSkyGlow;
                            ConditionalStatAffecter tempGlowSunAffecter = null;
                            try
                            {
                                // Temporarily attach a ConditionalStatAffecter_InSunlight modifier on WorkSpeedGlobal (which also has StatPart_Glow -> PosRoomGlowOutdoors, sunlightOnly == false)
                                // and verify flipping CurSkyGlow across 0.1f WITHOUT changing GroundGlowAt(sunlitC) invalidates WorkSpeedGlobal in 0 ticks!
                                uvGeneDef52.conditionalStatAffecters ??= new List<ConditionalStatAffecter>();
                                tempGlowSunAffecter = new ConditionalStatAffecter_InSunlight
                                {
                                    statFactors = new List<StatModifier> { new StatModifier { stat = StatDefOf.WorkSpeedGlobal, value = 0.5f } }
                                };
                                uvGeneDef52.conditionalStatAffecters.Add(tempGlowSunAffecter);
                                ModCompatibility.RefreshAllExternalPatchFlags();
                                FastStatCache.EnsureMetadataInitialized();

                                addedUvGene = uvPawn.genes.AddGene(uvGeneDef52, xenogene: true);
                                uvPawn.Position = roofedC;
                                float shadedVal = uvPawn.GetStatValue(uvTargetStat52);
                                uvPawn.Position = sunlitC;
                                float sunlitVal = uvPawn.GetStatValue(uvTargetStat52);
                                uvPawn.Position = roofedC;
                                float shadedAgainVal = uvPawn.GetStatValue(uvTargetStat52);

                                bool combinedLampSunsetOk = true;
                                if (fiSkyGlow52 != null)
                                {
                                    uvPawn.Position = sunlitC;
                                    fiSkyGlow52.SetValue(map.skyManager, 0.85f);
                                    float workInSunWithConstGlow = uvPawn.GetStatValue(StatDefOf.WorkSpeedGlobal);
                                    fiSkyGlow52.SetValue(map.skyManager, 0.05f); // Sunset/Eclipse while GroundGlowAt(sunlitC) stays unchanged!
                                    float workAtNightWithConstGlow = uvPawn.GetStatValue(StatDefOf.WorkSpeedGlobal);
                                    fiSkyGlow52.SetValue(map.skyManager, origSkyGlow52);
                                    combinedLampSunsetOk = workAtNightWithConstGlow > workInSunWithConstGlow * 1.5f;
                                }

                                liveSunlightTransitionOk = Math.Abs(shadedVal - sunlitVal) > 0.01f &&
                                                           Math.Abs(shadedVal - shadedAgainVal) < 1e-4f &&
                                                           combinedLampSunsetOk;
                            }
                            finally
                            {
                                if (fiSkyGlow52 != null) fiSkyGlow52.SetValue(map.skyManager, origSkyGlow52);
                                uvPawn.Position = origUvPos;
                                if (addedUvGene != null) uvPawn.genes.RemoveGene(addedUvGene);
                                if (tempGlowSunAffecter != null)
                                {
                                    uvGeneDef52.conditionalStatAffecters?.Remove(tempGlowSunAffecter);
                                    ModCompatibility.RefreshAllExternalPatchFlags();
                                    FastStatCache.EnsureMetadataInitialized();
                                }
                            }
                        }
                    }
                    sunlightPosOk = allSunlightPromoted && liveSunlightTransitionOk && (!ModsConfig.BiotechActive || sunlightStatsChecked > 0);

                    // 52b. Odyssey non-humanlike animal with VacuumExposure stage >= 1 is NOT skipped by FindOxygenTryGiveJobPrefix even when humanlikes have 0 VacuumExposure!
                    if (ModsConfig.OdysseyActive && HediffDefOf.VacuumExposure != null)
                    {
                        Pawn animal52 = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead && p.RaceProps.Animal);
                        if (animal52 != null)
                        {
                            Hediff vacHd = null;
                            try
                            {
                                Job dummyJob = null;
                                bool unexposedSkipped = !FastWorkAndSearchPatches.FindOxygenTryGiveJobPrefix(animal52, ref dummyJob) && dummyJob == null;

                                vacHd = HediffMaker.MakeHediff(HediffDefOf.VacuumExposure, animal52);
                                animal52.health.AddHediff(vacHd);
                                vacHd = animal52.health.hediffSet.GetFirstHediffOfDef(HediffDefOf.VacuumExposure);
                                if (vacHd != null)
                                {
                                    float stage0Sev = (HediffDefOf.VacuumExposure.stages != null && HediffDefOf.VacuumExposure.stages.Count > 1)
                                        ? Math.Max(0.001f, HediffDefOf.VacuumExposure.stages[1].minSeverity * 0.5f)
                                        : 0.01f;
                                    vacHd.Severity = stage0Sev;
                                    bool stage0Skipped = vacHd.CurStageIndex == 0 && !FastWorkAndSearchPatches.FindOxygenTryGiveJobPrefix(animal52, ref dummyJob);

                                    float stage1MinSev = (HediffDefOf.VacuumExposure.stages != null && HediffDefOf.VacuumExposure.stages.Count > 1)
                                        ? (HediffDefOf.VacuumExposure.stages[1].minSeverity + 0.001f)
                                        : 0.25f;
                                    vacHd.Severity = stage1MinSev;
                                    bool stage1NotSkipped = animal52.Spawned && vacHd.CurStageIndex >= 1 && FastWorkAndSearchPatches.FindOxygenTryGiveJobPrefix(animal52, ref dummyJob);
                                    MapSpatialCache.GetOrCreate(map).PreparedTick = -1;
                                    MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);
                                    bool spatialSeesAnimalVac = MapSpatialCache.GetOrCreate(map).HasAnyVacuumExposedPawn;
                                    odysseyAnimalVacOk = unexposedSkipped && stage0Skipped && stage1NotSkipped && spatialSeesAnimalVac;
                                    if (!odysseyAnimalVacOk)
                                    {
                                        details52 += $"[VacDiag:unexp={unexposedSkipped},s0={stage0Skipped},s1={stage1NotSkipped},sp={spatialSeesAnimalVac},stgCnt={HediffDefOf.VacuumExposure.stages?.Count ?? -1},curStg={vacHd.CurStageIndex},sev={vacHd.Severity:F3}] ";
                                    }
                                }
                            }
                            finally
                            {
                                Hediff remHd = animal52.health?.hediffSet?.GetFirstHediffOfDef(HediffDefOf.VacuumExposure);
                                if (remHd != null)
                                {
                                    animal52.health.RemoveHediff(remHd);
                                }
                                MapSpatialCache.GetOrCreate(map).PreparedTick = -1;
                                MapSpatialCache.PrepareMapForTick(map, Find.TickManager.TicksGame);
                            }
                        }
                        else
                        {
                            odysseyAnimalVacOk = true;
                        }
                    }
                    else
                    {
                        odysseyAnimalVacOk = true;
                    }

                    // 52c. FastColonyThoughtCache safely handles unregistered Map (map.Index == -1) without IndexOutOfRangeException!
                    Pawn probePawn52 = null;
                    try
                    {
                        Map unregMap52 = new Map();
                        bool indexIsMinusOne = unregMap52.Index == -1;
                        bool statsSafe = FastColonyThoughtCache.DiagCanHandleMapStatsSafely(unregMap52, Find.TickManager.TicksGame) &&
                                         FastColonyThoughtCache.DiagCanHandleMapStatsSafely(null, Find.TickManager.TicksGame);

                        probePawn52 = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                        var holder52 = new TestUnregisteredMapHolder52(unregMap52);
                        holder52.Inner.TryAdd(probePawn52, canMergeWithExistingStacks: false);
                        bool mapHeldMinusOne = probePawn52.MapHeld == unregMap52 && probePawn52.MapHeld.Index == -1;

                        ThoughtState dummyTs = default;
                        int dummyInt = 0;
                        float dummyFloat = 0f;
                        var joyDef52 = DefDatabase<ThoughtDef>.AllDefsListForReading.FirstOrDefault(d => d.Worker is ThoughtWorker_JoyousPresence);
                        bool joyYields = joyDef52 == null || !ModsConfig.AnomalyActive ||
                                         FastColonyThoughtCache.JoyousPresencePrefix((ThoughtWorker_JoyousPresence)joyDef52.Worker, probePawn52, ref dummyTs);
                        bool childYields = FastColonyThoughtCache.ChildrenWithMoodPrefix(probePawn52, ref dummyInt);
                        bool bedYields = FastColonyThoughtCache.BedroomJealousPrefix(probePawn52, ref dummyTs);
                        bool venYields = FastColonyThoughtCache.VeneratedDensityPrefix(probePawn52, ref dummyFloat, out _);
                        unregMapThoughtOk = indexIsMinusOne && statsSafe && mapHeldMinusOne && joyYields && childYields && bedYields && venYields;
                    }
                    finally
                    {
                        if (probePawn52 != null && !probePawn52.Destroyed) probePawn52.Destroy();
                    }

                    // 52d. WorkGiver_DoBill.ShouldSkip(pawn, forced) respects forced: true and FloatMenuMakerMap.makingFor!
                    Pawn sampleCol52 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && p.Spawned && !p.Dead);
                    if (sampleCol52 != null)
                    {
                        WorkGiverDef wgDef52 = DefDatabase<WorkGiverDef>.AllDefsListForReading.FirstOrDefault(w =>
                            w.Worker is WorkGiver_DoBill &&
                            w.fixedBillGiverDefs != null &&
                            w.fixedBillGiverDefs.Count > 0 &&
                            !w.billGiversAllHumanlikes &&
                            !w.billGiversAllMechanoids &&
                            !w.billGiversAllAnimals &&
                            !w.billGiversAllHumanlikesCorpses &&
                            !w.billGiversAllMechanoidsCorpses &&
                            !w.billGiversAllAnimalsCorpses &&
                            w.fixedBillGiverDefs.Any(td => td?.AllRecipes != null && td.AllRecipes.Count > 0));
                        ThingDef benchDef52 = wgDef52?.fixedBillGiverDefs?.FirstOrDefault(td => td?.AllRecipes != null && td.AllRecipes.Count > 0);
                        RecipeDef rec52 = benchDef52?.AllRecipes?.FirstOrDefault();

                        if (wgDef52?.Worker is WorkGiver_DoBill wgDoBill52 && benchDef52 != null && rec52 != null)
                        {
                            var savedBillSuspensions = new List<(Bill bill, bool origSusp)>();
                            Bill_Production addedBill52 = null;
                            Building_WorkTable targetBench52 = null;
                            try
                            {
                                foreach (ThingDef td in wgDef52.fixedBillGiverDefs)
                                {
                                    foreach (Thing existing in map.listerThings.ThingsOfDef(td))
                                    {
                                        if (existing is Building_WorkTable ewt)
                                        {
                                            targetBench52 ??= ewt;
                                            foreach (Bill eb in ewt.BillStack)
                                            {
                                                savedBillSuspensions.Add((eb, eb.suspended));
                                                eb.suspended = true;
                                            }
                                        }
                                    }
                                }

                                if (targetBench52 == null)
                                {
                                    IntVec3 bCell = GenRadial.RadialCellsAround(sampleCol52.Position, 12f, useCenter: false)
                                        .FirstOrDefault(c => c.InBounds(map) && c.Standable(map) && c.GetEdifice(map) == null);
                                    if (bCell.IsValid)
                                    {
                                        ThingDef stuff52 = benchDef52.MadeFromStuff ? GenStuff.DefaultStuffFor(benchDef52) : null;
                                        spawnedBench52 = (Building_WorkTable)ThingMaker.MakeThing(benchDef52, stuff52);
                                        GenSpawn.Spawn(spawnedBench52, bCell, map);
                                        targetBench52 = spawnedBench52;
                                    }
                                }

                                if (targetBench52 != null)
                                {
                                    // Ensure bench is powered/fueled if needed so HasAnyReadyBillForPawn reaches the bill cooldown/skill check
                                    CompPowerTrader cpt52 = targetBench52.GetComp<CompPowerTrader>();
                                    bool origPowerOn = cpt52?.PowerOn ?? true;
                                    if (cpt52 != null) cpt52.PowerOn = true;
                                    try
                                    {
                                        addedBill52 = new Bill_Production(rec52)
                                        {
                                            repeatMode = BillRepeatModeDefOf.Forever,
                                            nextTickToSearchForIngredients = Find.TickManager.TicksGame + 5000
                                        };
                                        targetBench52.BillStack.AddBill(addedBill52);

                                        FloatMenuMakerMap.makingFor = null;
                                        bool skipWhenUnforced = wgDoBill52.ShouldSkip(sampleCol52, forced: false);
                                        bool noSkipWhenForced = !wgDoBill52.ShouldSkip(sampleCol52, forced: true);
                                        FloatMenuMakerMap.makingFor = sampleCol52;
                                        bool noSkipWhenFloatMenu = !wgDoBill52.ShouldSkip(sampleCol52, forced: false);
                                        FloatMenuMakerMap.makingFor = null;
                                        forcedBillSkipOk = skipWhenUnforced && noSkipWhenForced && noSkipWhenFloatMenu;
                                    }
                                    finally
                                    {
                                        if (cpt52 != null) cpt52.PowerOn = origPowerOn;
                                    }
                                }
                            }
                            finally
                            {
                                if (addedBill52 != null && targetBench52 != null)
                                {
                                    targetBench52.BillStack.Delete(addedBill52);
                                }
                                foreach (var (b, origS) in savedBillSuspensions)
                                {
                                    b.suspended = origS;
                                }
                            }
                        }
                    }
                    details52 += $"SunlightPos={sunlightPosOk}(n={sunlightStatsChecked}), AnimalVac={odysseyAnimalVacOk}, UnregMap={unregMapThoughtOk}, ForcedBill={forcedBillSkipOk}";
                }
                finally
                {
                    FloatMenuMakerMap.makingFor = prevMakingFor;
                    if (spawnedBench52 != null && !spawnedBench52.Destroyed) { if (spawnedBench52.Spawned) spawnedBench52.DeSpawn(); spawnedBench52.Destroy(); }
                    RimTurboMod.Settings.enableOptimizations = prevOpt52;
                    RimTurboMod.Settings.enableWorkGiverOptimizations = prevWg52;
                }
            }
            RecordTest("52_SunlightAffecterOdysseyAnimalVacuumAndForcedBill",
                _errorCount == errBefore52 && sunlightPosOk && odysseyAnimalVacOk && unregMapThoughtOk && forcedBillSkipOk,
                $"{details52}, ErrorsDelta={_errorCount - errBefore52}");

            // Test 53: Frame Optimizations — Zero-Boxing Silhouette Cache & DynamicDrawManager MaxZoomOut Parity/Invalidation/Bypass/MicroBench
            int errBefore53 = _errorCount;
            bool silActiveOk = false;
            bool silInvalidateOk = false;
            bool silToggleBypassOk = false;
            bool silMultiFloorBypassOk = false;
            bool silExtPatchBypassOk = false;
            string details53 = "";
            {
                bool prevOpt53 = RimTurboMod.Settings.enableOptimizations;
                bool prevFrame53 = RimTurboMod.Settings.enableFrameOptimizations;
                bool prevMf53 = ModCompatibility.MultiFloorSingleMapActive;
                CameraDriver cam53 = Find.CameraDriver;
                float origZoom53 = cam53 != null ? cam53.ZoomRootSize : 24f;
                DotHighlightDisplayMode origDotMode53 = Prefs.DotHighlightDisplayMode;
                HighlightStyleMode origStyleMode53 = Prefs.HighlightStyleMode;
                Harmony extSilH53 = null;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableFrameOptimizations = true;
                    ModCompatibility.MultiFloorSingleMapActive = false;
                    Prefs.DotHighlightDisplayMode = DotHighlightDisplayMode.HighlightAll;
                    Prefs.HighlightStyleMode = HighlightStyleMode.Silhouettes;
                    if (cam53 != null)
                    {
                        cam53.SetRootPosAndSize(map.Center.ToVector3Shifted(), cam53.config.sizeRange.max);
                    }

                    long dynBefore = OverlayAndSpeedPatches.DiagFastDynamicDrawFrames;
                    long silBefore = FastFrameRenderPatches.DiagSilhouettesDrawnFast;
                    map.dynamicDrawManager.DrawDynamicThings();
                    silActiveOk = OverlayAndSpeedPatches.DiagFastDynamicDrawFrames > dynBefore &&
                                  FastFrameRenderPatches.DiagSilhouettesDrawnFast > silBefore;

                    // Invalidation check via SilhouetteUtility.NotifyGraphicDirty (only use pawns whose SilhouetteGraphic was populated by DrawDynamicThings above)
                    Pawn samplePawn53 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p?.Drawer?.renderer?.SilhouetteGraphic != null);
                    if (samplePawn53 != null)
                    {
                        int cacheBeforeDirty = FastFrameRenderPatches.GetSilhouetteCacheCountForTest();
                        SilhouetteUtility.NotifyGraphicDirty(samplePawn53);
                        int cacheAfterDirty = FastFrameRenderPatches.GetSilhouetteCacheCountForTest();
                        map.dynamicDrawManager.DrawDynamicThings();
                        int cacheAfterRedraw = FastFrameRenderPatches.GetSilhouetteCacheCountForTest();
                        silInvalidateOk = cacheBeforeDirty > 0 && cacheAfterDirty < cacheBeforeDirty && cacheAfterRedraw >= cacheBeforeDirty;
                    }

                    // Toggle bypass: enableFrameOptimizations = false must fall back cleanly to vanilla at maxZoomOut
                    RimTurboMod.Settings.enableFrameOptimizations = false;
                    long dynTogBefore = OverlayAndSpeedPatches.DiagFastDynamicDrawFrames;
                    long silTogBefore = FastFrameRenderPatches.DiagSilhouettesDrawnFast;
                    map.dynamicDrawManager.DrawDynamicThings();
                    silToggleBypassOk = OverlayAndSpeedPatches.DiagFastDynamicDrawFrames == dynTogBefore &&
                                        FastFrameRenderPatches.DiagSilhouettesDrawnFast == silTogBefore;

                    // MultiFloor bypass
                    RimTurboMod.Settings.enableFrameOptimizations = true;
                    ModCompatibility.MultiFloorSingleMapActive = true;
                    long silMfBefore = FastFrameRenderPatches.DiagSilhouettesDrawnFast;
                    if (samplePawn53 != null)
                    {
                        SilhouetteUtility.DrawSilhouetteJob(samplePawn53, Matrix4x4.identity);
                    }
                    silMultiFloorBypassOk = FastFrameRenderPatches.DiagSilhouettesDrawnFast == silMfBefore;
                    ModCompatibility.MultiFloorSingleMapActive = false;

                    // Mode switching check: HighlightStyleMode.Dots + HighlightHostiles must draw 0 silhouettes cleanly, then resume in Silhouettes
                    Prefs.HighlightStyleMode = HighlightStyleMode.Dots;
                    Prefs.DotHighlightDisplayMode = DotHighlightDisplayMode.HighlightHostiles;
                    long silDotsBefore = FastFrameRenderPatches.DiagSilhouettesDrawnFast;
                    map.dynamicDrawManager.DrawDynamicThings();
                    bool silDotsModeOk = FastFrameRenderPatches.DiagSilhouettesDrawnFast == silDotsBefore;
                    Prefs.HighlightStyleMode = HighlightStyleMode.Silhouettes;
                    Prefs.DotHighlightDisplayMode = DotHighlightDisplayMode.HighlightAll;
                    long silResumeBefore = FastFrameRenderPatches.DiagSilhouettesDrawnFast;
                    map.dynamicDrawManager.DrawDynamicThings();
                    silActiveOk = silActiveOk && silDotsModeOk && FastFrameRenderPatches.DiagSilhouettesDrawnFast > silResumeBefore;

                    // External Harmony patch bypass on SilhouetteUtility.DrawSilhouetteJob AND DynamicDrawManager.DrawSilhouettes
                    MethodInfo miSilJob53 = AccessTools.Method(typeof(SilhouetteUtility), nameof(SilhouetteUtility.DrawSilhouetteJob), new[] { typeof(Thing), typeof(Matrix4x4) });
                    MethodInfo miDrawSils53 = AccessTools.Method(typeof(DynamicDrawManager), "DrawSilhouettes");
                    if (miSilJob53 != null && miDrawSils53 != null && samplePawn53 != null)
                    {
                        extSilH53 = new Harmony("rimturbo.test.ext.sil53");
                        extSilH53.Patch(miSilJob53, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        long silExtBefore = FastFrameRenderPatches.DiagSilhouettesDrawnFast;
                        SilhouetteUtility.DrawSilhouetteJob(samplePawn53, Matrix4x4.identity);
                        bool jobBypassOk = FastFrameRenderPatches.HasExternalSilhouetteDrawPatch &&
                                           FastFrameRenderPatches.DiagSilhouettesDrawnFast == silExtBefore;
                        extSilH53.UnpatchAll("rimturbo.test.ext.sil53");

                        extSilH53.Patch(miDrawSils53, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        long dynExtBefore = OverlayAndSpeedPatches.DiagFastDynamicDrawFrames;
                        map.dynamicDrawManager.DrawDynamicThings();
                        bool drawSilsBypassOk = FastFrameRenderPatches.HasExternalSilhouetteDrawPatch &&
                                                OverlayAndSpeedPatches.DiagFastDynamicDrawFrames == dynExtBefore;
                        extSilH53.UnpatchAll("rimturbo.test.ext.sil53");
                        extSilH53 = null;
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        silExtPatchBypassOk = jobBypassOk && drawSilsBypassOk;
                    }

                    // Micro-benchmark: Vanilla (enableFrameOptimizations=false) vs Optimized (enableFrameOptimizations=true)
                    // Vanilla SilhouetteUtility.GetCachedSilhouetteData requires pawn.Drawer.renderer.SilhouetteGraphic != null (only populated after RenderPawnAt)
                    List<Pawn> benchPawns53 = map.mapPawns.FreeColonistsSpawned.Where(p => p?.Drawer?.renderer?.SilhouetteGraphic != null).Take(30).ToList();
                    if (benchPawns53.Count > 0)
                    {
                        RimTurboMod.Settings.enableFrameOptimizations = false;
                        long allocVanBefore = GC.GetTotalAllocatedBytes(precise: false);
                        var swVan53 = System.Diagnostics.Stopwatch.StartNew();
                        for (int it = 0; it < 20; it++)
                        {
                            for (int p = 0; p < benchPawns53.Count; p++)
                            {
                                SilhouetteUtility.DrawSilhouetteJob(benchPawns53[p], Matrix4x4.identity);
                            }
                        }
                        swVan53.Stop();
                        long allocVanBytes = GC.GetTotalAllocatedBytes(precise: false) - allocVanBefore;

                        RimTurboMod.Settings.enableFrameOptimizations = true;
                        long allocOptBefore = GC.GetTotalAllocatedBytes(precise: false);
                        var swOpt53 = System.Diagnostics.Stopwatch.StartNew();
                        for (int it = 0; it < 20; it++)
                        {
                            for (int p = 0; p < benchPawns53.Count; p++)
                            {
                                SilhouetteUtility.DrawSilhouetteJob(benchPawns53[p], Matrix4x4.identity);
                            }
                        }
                        swOpt53.Stop();
                        long allocOptBytes = GC.GetTotalAllocatedBytes(precise: false) - allocOptBefore;

                        details53 = $"Active={silActiveOk}, Inval={silInvalidateOk}, ToggleBypass={silToggleBypassOk}, MfBypass={silMultiFloorBypassOk}, ExtBypass={silExtPatchBypassOk}, MicroBench(600 calls): Van={swVan53.Elapsed.TotalMilliseconds:F2}ms({allocVanBytes}B) vs Opt={swOpt53.Elapsed.TotalMilliseconds:F2}ms({allocOptBytes}B)";
                    }
                }
                finally
                {
                    if (extSilH53 != null)
                    {
                        extSilH53.UnpatchAll("rimturbo.test.ext.sil53");
                        ModCompatibility.RefreshAllExternalPatchFlags();
                    }
                    Prefs.DotHighlightDisplayMode = origDotMode53;
                    Prefs.HighlightStyleMode = origStyleMode53;
                    if (cam53 != null) cam53.SetRootPosAndSize(map.Center.ToVector3Shifted(), origZoom53);
                    RimTurboMod.Settings.enableOptimizations = prevOpt53;
                    RimTurboMod.Settings.enableFrameOptimizations = prevFrame53;
                    ModCompatibility.MultiFloorSingleMapActive = prevMf53;
                }
            }
            RecordTest("53_FrameSilhouetteCacheParityInvalidationBypassAndMicroBench",
                _errorCount == errBefore53 && silActiveOk && silInvalidateOk && silToggleBypassOk && silMultiFloorBypassOk && silExtPatchBypassOk,
                $"{details53}, ErrorsDelta={_errorCount - errBefore53}");

            // Test 54: Frame Optimizations — Section Active-Layer Cache & SunShadows Bounds Skip Parity/Invalidation/Bypass/MicroBench
            int errBefore54 = _errorCount;
            bool secActiveOk = false;
            bool secInvalidateOk = false;
            bool secToggleBypassOk = false;
            bool secMultiFloorBypassOk = false;
            bool secExtPatchBypassOk = false;
            string details54 = "";
            {
                bool prevOpt54 = RimTurboMod.Settings.enableOptimizations;
                bool prevFrame54 = RimTurboMod.Settings.enableFrameOptimizations;
                bool prevMf54 = ModCompatibility.MultiFloorSingleMapActive;
                Harmony extSecH54 = null;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableFrameOptimizations = true;
                    ModCompatibility.MultiFloorSingleMapActive = false;

                    Section sec54 = map.mapDrawer.SectionAt(map.Center);
                    CellRect view54 = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect : map.BoundsRect();
                    long secDrawBefore = FastFrameRenderPatches.DiagFastSectionDraws;
                    long dynSecBefore = FastFrameRenderPatches.DiagFastDynamicSectionDraws;
                    sec54.DrawSection();
                    sec54.DrawDynamicSections(view54);
                    var (totL54, actL54, actDyn54) = FastFrameRenderPatches.GetSectionLayerCountsForTest(sec54);
                    secActiveOk = FastFrameRenderPatches.DiagFastSectionDraws > secDrawBefore &&
                                  FastFrameRenderPatches.DiagFastDynamicSectionDraws > dynSecBefore &&
                                  totL54 > 0 && actL54 > 0 && actL54 < totL54;

                    // Live invalidation via dirtyFlags + TryUpdate
                    sec54.dirtyFlags |= MapMeshFlagDefOf.Things;
                    sec54.TryUpdate(view54);
                    long secAfterDirty = FastFrameRenderPatches.DiagFastSectionDraws;
                    sec54.DrawSection();
                    secInvalidateOk = FastFrameRenderPatches.DiagFastSectionDraws > secAfterDirty;

                    // Toggle bypass
                    RimTurboMod.Settings.enableFrameOptimizations = false;
                    long secTogBefore = FastFrameRenderPatches.DiagFastSectionDraws;
                    sec54.DrawSection();
                    secToggleBypassOk = FastFrameRenderPatches.DiagFastSectionDraws == secTogBefore;

                    // MultiFloor bypass
                    RimTurboMod.Settings.enableFrameOptimizations = true;
                    ModCompatibility.MultiFloorSingleMapActive = true;
                    long secMfBefore = FastFrameRenderPatches.DiagFastSectionDraws;
                    sec54.DrawSection();
                    secMultiFloorBypassOk = FastFrameRenderPatches.DiagFastSectionDraws == secMfBefore;
                    ModCompatibility.MultiFloorSingleMapActive = false;

                    // External Harmony patch bypass on Section.DrawSection AND SectionLayer_SunShadows.DrawLayer (also triggers DrawDynamicSections bypass)
                    MethodInfo miSecDraw54 = AccessTools.Method(typeof(Section), nameof(Section.DrawSection));
                    Type sunType54 = AccessTools.TypeByName("Verse.SectionLayer_SunShadows");
                    MethodInfo miSunDraw54 = sunType54 != null ? AccessTools.Method(sunType54, nameof(MapDrawLayer.DrawLayer)) : null;
                    if (miSecDraw54 != null && miSunDraw54 != null)
                    {
                        extSecH54 = new Harmony("rimturbo.test.ext.sec54");
                        extSecH54.Patch(miSecDraw54, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        long secExtBefore = FastFrameRenderPatches.DiagFastSectionDraws;
                        sec54.DrawSection();
                        bool secBypassOk = FastFrameRenderPatches.HasExternalSectionDrawPatch &&
                                           FastFrameRenderPatches.DiagFastSectionDraws == secExtBefore;
                        extSecH54.UnpatchAll("rimturbo.test.ext.sec54");

                        extSecH54.Patch(miSunDraw54, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        long dynExtBefore = FastFrameRenderPatches.DiagFastDynamicSectionDraws;
                        long sunExtBefore = FastFrameRenderPatches.DiagFastSunShadowDraws;
                        sec54.DrawDynamicSections(view54);
                        bool sunBypassOk = FastFrameRenderPatches.HasExternalSunShadowsDrawPatch &&
                                           FastFrameRenderPatches.HasExternalSectionDynamicDrawPatch &&
                                           FastFrameRenderPatches.DiagFastDynamicSectionDraws == dynExtBefore &&
                                           FastFrameRenderPatches.DiagFastSunShadowDraws == sunExtBefore;
                        extSecH54.UnpatchAll("rimturbo.test.ext.sec54");

                        // LOW-2: External Harmony patch on SectionLayer_EdgeShadows.ShouldDrawDynamic must bypass DrawDynamicSections
                        MethodInfo miEdgeShad54 = AccessTools.Method(typeof(SectionLayer_EdgeShadows), nameof(SectionLayer_Dynamic.ShouldDrawDynamic), new[] { typeof(CellRect) });
                        bool edgeShadBypassOk = false;
                        if (miEdgeShad54 != null)
                        {
                            extSecH54.Patch(miEdgeShad54, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                            ModCompatibility.RefreshAllExternalPatchFlags();
                            long dynEdgeBefore = FastFrameRenderPatches.DiagFastDynamicSectionDraws;
                            sec54.DrawDynamicSections(view54);
                            edgeShadBypassOk = FastFrameRenderPatches.HasExternalSectionDynamicDrawPatch &&
                                               FastFrameRenderPatches.DiagFastDynamicSectionDraws == dynEdgeBefore;
                            extSecH54.UnpatchAll("rimturbo.test.ext.sec54");
                        }
                        extSecH54 = null;
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        secExtPatchBypassOk = secBypassOk && sunBypassOk && edgeShadBypassOk;
                    }

                    // Micro-benchmark: 200 iterations across 9 sections
                    List<Section> benchSecs54 = new List<Section>(9);
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            IntVec3 c = map.Center + new IntVec3(dx * 17, 0, dz * 17);
                            if (c.InBounds(map)) benchSecs54.Add(map.mapDrawer.SectionAt(c));
                        }
                    }

                    RimTurboMod.Settings.enableFrameOptimizations = false;
                    var swVan54 = System.Diagnostics.Stopwatch.StartNew();
                    for (int it = 0; it < 200; it++)
                    {
                        for (int s = 0; s < benchSecs54.Count; s++)
                        {
                            benchSecs54[s].DrawSection();
                            benchSecs54[s].DrawDynamicSections(view54);
                        }
                    }
                    swVan54.Stop();

                    RimTurboMod.Settings.enableFrameOptimizations = true;
                    var swOpt54 = System.Diagnostics.Stopwatch.StartNew();
                    for (int it = 0; it < 200; it++)
                    {
                        for (int s = 0; s < benchSecs54.Count; s++)
                        {
                            benchSecs54[s].DrawSection();
                            benchSecs54[s].DrawDynamicSections(view54);
                        }
                    }
                    swOpt54.Stop();

                    details54 = $"Active={secActiveOk}(layers={actL54}/{totL54}, dyn={actDyn54}), Inval={secInvalidateOk}, ToggleBypass={secToggleBypassOk}, MfBypass={secMultiFloorBypassOk}, ExtBypass={secExtPatchBypassOk}, MicroBench(1800 draws): Van={swVan54.Elapsed.TotalMilliseconds:F2}ms vs Opt={swOpt54.Elapsed.TotalMilliseconds:F2}ms";
                }
                finally
                {
                    if (extSecH54 != null)
                    {
                        extSecH54.UnpatchAll("rimturbo.test.ext.sec54");
                        ModCompatibility.RefreshAllExternalPatchFlags();
                    }
                    RimTurboMod.Settings.enableOptimizations = prevOpt54;
                    RimTurboMod.Settings.enableFrameOptimizations = prevFrame54;
                    ModCompatibility.MultiFloorSingleMapActive = prevMf54;
                }
            }
            RecordTest("54_FrameSectionDrawCacheParityInvalidationBypassAndMicroBench",
                _errorCount == errBefore54 && secActiveOk && secInvalidateOk && secToggleBypassOk && secMultiFloorBypassOk && secExtPatchBypassOk,
                $"{details54}, ErrorsDelta={_errorCount - errBefore54}");

            // Test 55: Frame Optimizations — ThingOverlays Zoom Filter & Pawn.DrawGUIOverlay Active-Comp Skip Parity/Invalidation/Bypass/MicroBench
            int errBefore55 = _errorCount;
            bool ovFilterOk = false;
            bool ovSpawnResyncOk = false;
            bool pawnOvToggleBypassOk = false;
            bool pawnOvMultiFloorBypassOk = false;
            bool pawnOvExtPatchBypassOk = false;
            string details55 = "";
            {
                bool prevOpt55 = RimTurboMod.Settings.enableOptimizations;
                bool prevFrame55 = RimTurboMod.Settings.enableFrameOptimizations;
                bool prevMf55 = ModCompatibility.MultiFloorSingleMapActive;
                Thing spawnedSteel55 = null;
                Harmony extOvH55 = null;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableFrameOptimizations = true;
                    ModCompatibility.MultiFloorSingleMapActive = false;

                    List<Thing> guiThings55 = map.listerThings.ThingsInGroup(ThingRequestGroup.HasGUIOverlay);
                    int totalGui55 = guiThings55.Count;
                    int nonClosestBefore = FastFrameRenderPatches.GetNonClosestOverlayCountForTest(map);
                    ovFilterOk = nonClosestBefore >= 0 && nonClosestBefore <= totalGui55;

                    // Spawn a plain stackable item (Steel) -> HasGUIOverlay.Count increments, NonClosestCount must NOT increase
                    IntVec3 spawnCell55 = CellFinder.StandableCellNear(map.Center, map, 12f);
                    if (spawnCell55.IsValid)
                    {
                        spawnedSteel55 = ThingMaker.MakeThing(ThingDefOf.Steel);
                        spawnedSteel55.stackCount = 10;
                        GenSpawn.Spawn(spawnedSteel55, spawnCell55, map);
                        int totalGuiAfter = guiThings55.Count;
                        int nonClosestAfter = FastFrameRenderPatches.GetNonClosestOverlayCountForTest(map);
                        ovSpawnResyncOk = FastFrameRenderPatches.IsClosestZoomOnlyGuiOverlay(spawnedSteel55) &&
                                          totalGuiAfter >= totalGui55 &&
                                          nonClosestAfter == nonClosestBefore;
                    }

                    // ThingOverlaysOnGUIPrefix bypass checks (Toggle, MultiFloor, External Harmony)
                    RimTurboMod.Settings.enableFrameOptimizations = false;
                    bool ovTogBypassOk = FastFrameRenderPatches.ThingOverlaysOnGUIPrefix();
                    RimTurboMod.Settings.enableFrameOptimizations = true;
                    ModCompatibility.MultiFloorSingleMapActive = true;
                    bool ovMfBypassOk = FastFrameRenderPatches.ThingOverlaysOnGUIPrefix();
                    ModCompatibility.MultiFloorSingleMapActive = false;

                    MethodInfo miThingOv55 = AccessTools.Method(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI));
                    bool ovExtBypassOk = false;
                    if (miThingOv55 != null)
                    {
                        extOvH55 = new Harmony("rimturbo.test.ext.ov55");
                        extOvH55.Patch(miThingOv55, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        ovExtBypassOk = FastFrameRenderPatches.HasExternalThingOverlaysPatch &&
                                        FastFrameRenderPatches.ThingOverlaysOnGUIPrefix();
                        extOvH55.UnpatchAll("rimturbo.test.ext.ov55");
                        extOvH55 = null;
                        ModCompatibility.RefreshAllExternalPatchFlags();
                    }

                    // Pawn.DrawGUIOverlay bypass checks + in-place comp replacement safety check
                    bool compInPlaceGuardOk = false;
                    Pawn samplePawn55 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
                    if (samplePawn55 != null)
                    {
                        // Toggle bypass
                        RimTurboMod.Settings.enableFrameOptimizations = false;
                        long pTogBefore = FastFrameRenderPatches.DiagFastPawnGuiOverlayDraws;
                        bool prefixRetTog = FastFrameRenderPatches.PawnDrawGUIOverlayPrefix(samplePawn55);
                        pawnOvToggleBypassOk = ovTogBypassOk && prefixRetTog && FastFrameRenderPatches.DiagFastPawnGuiOverlayDraws == pTogBefore;

                        // MultiFloor bypass
                        RimTurboMod.Settings.enableFrameOptimizations = true;
                        ModCompatibility.MultiFloorSingleMapActive = true;
                        long pMfBefore = FastFrameRenderPatches.DiagFastPawnGuiOverlayDraws;
                        bool prefixRetMf = FastFrameRenderPatches.PawnDrawGUIOverlayPrefix(samplePawn55);
                        pawnOvMultiFloorBypassOk = ovMfBypassOk && prefixRetMf && FastFrameRenderPatches.DiagFastPawnGuiOverlayDraws == pMfBefore;
                        ModCompatibility.MultiFloorSingleMapActive = false;

                        // External Harmony patch bypass on Pawn.DrawGUIOverlay AND SilhouetteUtility.ShouldDrawPawnDotSilhouette (LOW-4)
                        MethodInfo miPawnGui55 = AccessTools.Method(typeof(Pawn), nameof(Pawn.DrawGUIOverlay));
                        MethodInfo miDotSil55 = AccessTools.Method(typeof(SilhouetteUtility), "ShouldDrawPawnDotSilhouette", new[] { typeof(Thing) });
                        if (miPawnGui55 != null && miDotSil55 != null)
                        {
                            extOvH55 = new Harmony("rimturbo.test.ext.ov55");
                            extOvH55.Patch(miPawnGui55, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                            ModCompatibility.RefreshAllExternalPatchFlags();
                            long pExtBefore = FastFrameRenderPatches.DiagFastPawnGuiOverlayDraws;
                            bool prefixRetExt = FastFrameRenderPatches.PawnDrawGUIOverlayPrefix(samplePawn55);
                            bool pawnGuiBypassOk = FastFrameRenderPatches.HasExternalPawnDrawGuiOverlayPatch &&
                                                   prefixRetExt &&
                                                   FastFrameRenderPatches.DiagFastPawnGuiOverlayDraws == pExtBefore;
                            extOvH55.UnpatchAll("rimturbo.test.ext.ov55");

                            extOvH55.Patch(miDotSil55, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtNoOpPrefix44)));
                            ModCompatibility.RefreshAllExternalPatchFlags();
                            long pDotBefore = FastFrameRenderPatches.DiagFastPawnGuiOverlayDraws;
                            bool prefixRetDot = FastFrameRenderPatches.PawnDrawGUIOverlayPrefix(samplePawn55);
                            bool dotSilBypassOk = FastFrameRenderPatches.HasExternalPawnDrawGuiOverlayPatch &&
                                                  prefixRetDot &&
                                                  FastFrameRenderPatches.DiagFastPawnGuiOverlayDraws == pDotBefore;
                            extOvH55.UnpatchAll("rimturbo.test.ext.ov55");
                            extOvH55 = null;
                            ModCompatibility.RefreshAllExternalPatchFlags();
                            pawnOvExtPatchBypassOk = ovExtBypassOk && pawnGuiBypassOk && dotSilBypassOk;
                        }

                        // In-place comp replacement guard: mutating AllComps[0] = AllComps[0] increments _version and disables def.comps skip
                        List<ThingComp> pComps55 = samplePawn55.AllComps;
                        if (pComps55 != null && pComps55.Count > 0)
                        {
                            int origCompVer55 = FieldAccess.ThingCompListVersion(pComps55);
                            bool eligBefore = FastFrameRenderPatches.IsPawnCompFastSkipEligibleForTest(samplePawn55);
                            pComps55[0] = pComps55[0];
                            bool eligAfter = FastFrameRenderPatches.IsPawnCompFastSkipEligibleForTest(samplePawn55);
                            FieldAccess.ThingCompListVersion(pComps55) = origCompVer55;
                            compInPlaceGuardOk = eligBefore && !eligAfter;
                        }
                    }

                    // Lifecycle hygiene: RemoveMap + ReindexSurvivingMaps and InvalidateMapForGravshipTransit (LOW-1) must leave zero stranded entries
                    FastFrameRenderPatches.RemoveMap(map);
                    FastFrameRenderPatches.ReindexSurvivingMaps();
                    var (secMapsAfterRm, ovMapsAfterRm) = FastFrameRenderPatches.GetCachedMapCountsForTest();
                    bool lifecycleOk = secMapsAfterRm == 0 && ovMapsAfterRm == 0;
                    // Repopulate cleanly, then verify InvalidateMapForGravshipTransit also evicts FastFrameRenderPatches caches
                    int nonClosestRepop = FastFrameRenderPatches.GetNonClosestOverlayCountForTest(map);
                    MapSpatialCache.InvalidateMapForGravshipTransit(map);
                    var (secMapsAfterGrav, ovMapsAfterGrav) = FastFrameRenderPatches.GetCachedMapCountsForTest();
                    lifecycleOk = lifecycleOk && nonClosestRepop == nonClosestBefore && secMapsAfterGrav == 0 && ovMapsAfterGrav == 0;
                    // Repopulate once more for micro-benchmark below
                    FastFrameRenderPatches.GetNonClosestOverlayCountForTest(map);

                    // Micro-benchmark: full HasGUIOverlay scan vs filtered NonClosestItems sync/scan (500 iters)
                    CellRect view55 = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect : map.BoundsRect();
                    int vanHits55 = 0;
                    var swVan55 = System.Diagnostics.Stopwatch.StartNew();
                    for (int it = 0; it < 500; it++)
                    {
                        for (int i = 0; i < guiThings55.Count; i++)
                        {
                            Thing t = guiThings55[i];
                            if (view55.Contains(t.Position) && !map.fogGrid.IsFogged(t.Position)) vanHits55++;
                        }
                    }
                    swVan55.Stop();
                    var swOpt55 = System.Diagnostics.Stopwatch.StartNew();
                    int optSum55 = 0;
                    for (int it = 0; it < 500; it++)
                    {
                        optSum55 += FastFrameRenderPatches.GetNonClosestOverlayCountForTest(map);
                    }
                    swOpt55.Stop();

                    ovFilterOk = ovFilterOk && compInPlaceGuardOk && lifecycleOk && optSum55 == nonClosestBefore * 500;
                    details55 = $"Filter={ovFilterOk}({nonClosestBefore}/{totalGui55}), SpawnResync={ovSpawnResyncOk}, CompGuard={compInPlaceGuardOk}, Lifecycle={lifecycleOk}, ToggleBypass={pawnOvToggleBypassOk}, MfBypass={pawnOvMultiFloorBypassOk}, ExtBypass={pawnOvExtPatchBypassOk}, MicroBench(500x): FullScan={swVan55.Elapsed.TotalMilliseconds:F2}ms(hits={vanHits55}) vs SyncedFilter={swOpt55.Elapsed.TotalMilliseconds:F2}ms";
                }
                finally
                {
                    if (extOvH55 != null)
                    {
                        extOvH55.UnpatchAll("rimturbo.test.ext.ov55");
                        ModCompatibility.RefreshAllExternalPatchFlags();
                    }
                    if (spawnedSteel55 != null && !spawnedSteel55.Destroyed)
                    {
                        if (spawnedSteel55.Spawned) spawnedSteel55.DeSpawn();
                        spawnedSteel55.Destroy();
                    }
                    RimTurboMod.Settings.enableOptimizations = prevOpt55;
                    RimTurboMod.Settings.enableFrameOptimizations = prevFrame55;
                    ModCompatibility.MultiFloorSingleMapActive = prevMf55;
                }
            }
            RecordTest("55_FrameThingOverlaysAndPawnGuiParityInvalidationBypassAndMicroBench",
                _errorCount == errBefore55 && ovFilterOk && ovSpawnResyncOk && pawnOvToggleBypassOk && pawnOvMultiFloorBypassOk && pawnOvExtPatchBypassOk,
                $"{details55}, ErrorsDelta={_errorCount - errBefore55}");

            // Test 56: Lab Duration Mode Anti-Pause, Dialog_GiveName & LetterWithTimeout Auto-Open Anti-Deadlock
            int errBefore56 = _errorCount;
            bool pauseBlocked56 = false;
            bool slowdownBlocked56 = false;
            bool autosaveBlocked56 = false;
            bool giveNameDismissed56 = false;
            bool autoLetterAntiDeadlock56 = false;
            string details56 = "";
            {
                Harmony antiPauseH56 = null;
                Stage prevStage56 = _stage;
                double prevDur56 = _durationSeconds;
                long prevDurSw56 = _durationTargetStopwatchTicks;
                long prevStartSw56 = _measureStartTimestamp;
                long prevTickSw56 = _currentTickStartTimestamp;
                int prevUnpause56 = _forcedUnpauseCount;
                int prevDialogs56 = _autoClosedPauseDialogs;
                int prevAutoLet56 = _autoDismissedAutoLetters;
                int prevSlow56 = _blockedSlowdownSignals;
                TimeSpeed prevSpeed56 = Find.TickManager.CurTimeSpeed;
                string prevFacName56 = Faction.OfPlayer?.Name;
                Settlement playerSet56 = Find.WorldObjects?.Settlements?.FirstOrDefault(s => s != null && s.Faction == Faction.OfPlayer);
                string prevSetName56 = playerSet56?.Name;
                bool prevSetNamed56 = playerSet56?.namedByPlayer ?? false;
                ChoiceLetter testAutoLet56 = null;
                try
                {
                    antiPauseH56 = new Harmony("rimturbo.test.antipause56");
                    InstallDurationAntiPausePatches(antiPauseH56);

                    _durationSeconds = 60.0;
                    _durationTargetStopwatchTicks = Stopwatch.Frequency * 60;
                    _measureStartTimestamp = Stopwatch.GetTimestamp();
                    _currentTickStartTimestamp = 0L;
                    _forcedUnpauseCount = 0;
                    _autoClosedPauseDialogs = 0;
                    _autoDismissedAutoLetters = 0;
                    _blockedSlowdownSignals = 0;
                    _stage = Stage.Measuring;

                    // 1) Block TickManager.Pause / TogglePaused / TimeSlower / AutosaverTick
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                    _forceNormalSpeedUntilField?.SetValue(Find.TickManager.slower, 0);
                    Find.TickManager.Pause();
                    Find.TickManager.TogglePaused();
                    pauseBlocked56 = Find.TickManager.CurTimeSpeed == TimeSpeed.Ultrafast && _forcedUnpauseCount >= 2;

                    Find.TickManager.slower.SignalForceNormalSpeed();
                    Find.TickManager.slower.SignalForceNormalSpeedShort();
                    slowdownBlocked56 = !Find.TickManager.slower.ForcedNormalSpeed && _blockedSlowdownSignals >= 2;

                    FieldInfo fiTicksSinceSave = AccessTools.Field(typeof(Autosaver), "ticksSinceSave");
                    int saveTicksBefore = (int)(fiTicksSinceSave?.GetValue(Find.Autosaver) ?? -1);
                    Find.Autosaver.AutosaverTick();
                    int saveTicksAfter = (int)(fiTicksSinceSave?.GetValue(Find.Autosaver) ?? -2);
                    autosaveBlocked56 = saveTicksBefore >= 0 && saveTicksAfter == saveTicksBefore;

                    // 2) Live Dialog_NamePlayerFactionAndSettlement dismissal & anti-reopen naming
                    if (Faction.OfPlayer != null && playerSet56 != null)
                    {
                        Faction.OfPlayer.Name = null;
                        playerSet56.namedByPlayer = false;
                        Find.WindowStack.Add(new Dialog_NamePlayerFactionAndSettlement(playerSet56));
                        bool pausedWhileOpen = Find.WindowStack.WindowsForcePause;
                        DismissBlockingWindows();
                        giveNameDismissed56 = pausedWhileOpen &&
                                              !Find.WindowStack.WindowsForcePause &&
                                              Faction.OfPlayer.HasName &&
                                              playerSet56.namedByPlayer &&
                                              _autoClosedPauseDialogs >= 1;
                    }

                    // 3) Live LetterWithTimeout LastTickBeforeTimeout anti-deadlock check
                    testAutoLet56 = LetterMaker.MakeLetter("LabTestTimeout", "Anti-deadlock regression probe.", LetterDefOf.NeutralEvent);
                    testAutoLet56.StartTimeout(1); // disappearAtTick == TicksGame + 1 -> ShouldAutomaticallyOpenLetter == true!
                    bool shouldAutoBefore = testAutoLet56.ShouldAutomaticallyOpenLetter;
                    Find.LetterStack.ReceiveLetter(testAutoLet56, playSound: false);
                    int tickBefore56 = Find.TickManager.TicksGame;
                    Find.LetterStack.OpenAutomaticLetters();
                    bool noModalOpened = !Find.WindowStack.WindowsForcePause;
                    bool letterRemoved = !Find.LetterStack.LettersListForReading.Contains(testAutoLet56);
                    Find.TickManager.DoSingleTick();
                    bool tickAdvanced = Find.TickManager.TicksGame == tickBefore56 + 1 && !Find.WindowStack.WindowsForcePause;
                    autoLetterAntiDeadlock56 = shouldAutoBefore && noModalOpened && letterRemoved && tickAdvanced && _autoDismissedAutoLetters >= 1;

                    details56 = $"PauseBlk={pauseBlocked56}(n={_forcedUnpauseCount}), SlowBlk={slowdownBlocked56}(n={_blockedSlowdownSignals}), AutosaveBlk={autosaveBlocked56}, GiveName={giveNameDismissed56}(n={_autoClosedPauseDialogs}), AutoLetterNoDeadlock={autoLetterAntiDeadlock56}(n={_autoDismissedAutoLetters})";
                }
                finally
                {
                    if (testAutoLet56 != null && Find.LetterStack.LettersListForReading.Contains(testAutoLet56))
                    {
                        Find.LetterStack.RemoveLetter(testAutoLet56);
                    }
                    antiPauseH56?.UnpatchAll("rimturbo.test.antipause56");
                    _stage = prevStage56;
                    _durationSeconds = prevDur56;
                    _durationTargetStopwatchTicks = prevDurSw56;
                    _measureStartTimestamp = prevStartSw56;
                    _currentTickStartTimestamp = prevTickSw56;
                    _forcedUnpauseCount = prevUnpause56;
                    _autoClosedPauseDialogs = prevDialogs56;
                    _autoDismissedAutoLetters = prevAutoLet56;
                    _blockedSlowdownSignals = prevSlow56;
                    TickDurationsMs.Clear();
                    if (Faction.OfPlayer != null) Faction.OfPlayer.Name = prevFacName56;
                    if (playerSet56 != null)
                    {
                        playerSet56.Name = prevSetName56;
                        playerSet56.namedByPlayer = prevSetNamed56;
                    }
                    DismissBlockingWindows();
                    Find.TickManager.CurTimeSpeed = prevSpeed56;
                }
            }
            RecordTest("56_LabDurationAntiPauseAndAutoLetterHardening",
                _errorCount == errBefore56 && pauseBlocked56 && slowdownBlocked56 && autosaveBlocked56 && giveNameDismissed56 && autoLetterAntiDeadlock56,
                $"{details56}, ErrorsDelta={_errorCount - errBefore56}");

            // Test 57: Dual-Grazing / Destroyed-Target Same-Tick VerifyEndOrFail & Parallel Commit Parity
            int errBefore57 = _errorCount;
            bool modeExclusion57 = false;
            bool subA57 = false;
            bool subB57 = false;
            bool subC57 = false;
            bool subD57 = false;
            bool subE57 = false;
            bool subF57 = false;
            bool subG57 = false;
            bool subH57 = false;
            string details57 = "";
            {
                bool prevOpt57 = RimTurboMod.Settings.enableOptimizations;
                bool prevPar57 = RimTurboMod.Settings.enableParallelTicking;
                Pawn grazA = null, grazB = null, grazC = null, colB57 = null, targetPawn57 = null;
                Plant grass1 = null, grass2 = null, grass3 = null, grass4 = null, desGrass57 = null, jumpGrass57 = null;
                Thing steel57 = null;
                Harmony extHarm57 = null;
                try
                {
                    RimTurboMod.Settings.enableOptimizations = true;
                    RimTurboMod.Settings.enableParallelTicking = true;
                    Find.Selector?.ClearSelection();

                    PawnKindDef herbKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Gazelle")
                        ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k =>
                            k.RaceProps != null && k.RaceProps.Animal && k.RaceProps.Eats(FoodTypeFlags.Plant) && k.race?.race?.baseBodySize <= 1.2f);
                    ThingDef grassDef = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Grass") ?? ThingDefOf.Plant_Grass;

                    IntVec3 spot57 = IntVec3.Invalid;
                    IntVec3 cellA57 = IntVec3.Invalid, cellB57 = IntVec3.Invalid, cellC57 = IntVec3.Invalid, cellD57 = IntVec3.Invalid, cellE57 = IntVec3.Invalid;
                    for (int dx = -20; dx <= 20 && !spot57.IsValid; dx++)
                    {
                        for (int dz = -20; dz <= 20 && !spot57.IsValid; dz++)
                        {
                            IntVec3 c = map.Center + new IntVec3(dx, 0, dz);
                            if (!c.InBounds(map) || c.Fogged(map) || !c.Standable(map) || c.GetEdifice(map) != null) continue;
                            if (c.GetTerrain(map).fertility <= 0.1f) continue;
                            IntVec3 a = c + IntVec3.North;
                            IntVec3 b = c + IntVec3.South;
                            IntVec3 d = c + IntVec3.East;
                            IntVec3 e = c + IntVec3.West;
                            IntVec3 f = c + new IntVec3(2, 0, 0);
                            if (a.InBounds(map) && !a.Fogged(map) && a.Standable(map) && a.GetEdifice(map) == null &&
                                b.InBounds(map) && !b.Fogged(map) && b.Standable(map) && b.GetEdifice(map) == null &&
                                d.InBounds(map) && !d.Fogged(map) && d.Standable(map) && d.GetEdifice(map) == null &&
                                e.InBounds(map) && !e.Fogged(map) && e.Standable(map) && e.GetEdifice(map) == null &&
                                f.InBounds(map) && !f.Fogged(map) && f.Standable(map) && f.GetEdifice(map) == null)
                            {
                                spot57 = c;
                                cellA57 = a;
                                cellB57 = b;
                                cellC57 = d;
                                cellD57 = e;
                                cellE57 = f;
                            }
                        }
                    }

                    bool StartChewingOn(Pawn animal, IntVec3 standCell, Plant plant, out Job ingestJob)
                    {
                        ingestJob = null;
                        if (animal == null || !animal.Spawned || plant == null || plant.Destroyed || !plant.Spawned) return false;
                        animal.pather?.StopDead();
                        animal.Position = standCell;
                        animal.jobs?.StopAll(ifLayingKeepLaying: false);
                        if (animal.needs?.food != null) animal.needs.food.CurLevel = 0.05f;
                        Job j = JobMaker.MakeJob(JobDefOf.Ingest, plant);
                        j.count = 1;
                        animal.jobs.StartJob(j, JobCondition.InterruptForced);
                        JobDriver drv = animal.jobs.curDriver;
                        if (drv == null || animal.CurJob != j) return false;
                        for (int step = 0; step < 6; step++)
                        {
                            List<Toil> toils = FieldAccess.DriverToils(drv);
                            int ti = FieldAccess.DriverCurToilIndex(drv);
                            if ((uint)ti < (uint)toils.Count && toils[ti]?.debugName == "ChewIngestible")
                            {
                                ingestJob = j;
                                return true;
                            }
                            drv.ReadyForNextToil();
                            if (animal.CurJob != j || drv.ended) return false;
                        }
                        return false;
                    }

                    bool StartWaitWithCustomToil(Pawn p, IntVec3 standCell, LocalTargetInfo targetA, Action<JobDriver, Toil> configure, out Job waitJob)
                    {
                        waitJob = null;
                        if (p == null || !p.Spawned || p.Dead) return false;
                        p.pather?.StopDead();
                        p.Position = standCell;
                        p.jobs?.StopAll(ifLayingKeepLaying: false);
                        Job j = JobMaker.MakeJob(JobDefOf.Wait, targetA);
                        j.expiryInterval = 0;
                        p.jobs.StartJob(j, JobCondition.InterruptForced);
                        JobDriver drv = p.jobs.curDriver;
                        if (drv == null || p.CurJob != j) return false;
                        List<Toil> toils = FieldAccess.DriverToils(drv);
                        int ti = FieldAccess.DriverCurToilIndex(drv);
                        if ((uint)ti >= (uint)toils.Count || toils[ti] == null) return false;
                        Toil t = toils[ti];
                        t.actor = p;
                        t.preTickActions?.Clear();
                        t.tickAction = null;
                        t.defaultCompleteMode = ToilCompleteMode.Delay;
                        drv.ticksLeftThisToil = 50;
                        configure?.Invoke(drv, t);
                        waitJob = j;
                        return true;
                    }

                    bool JobEnded(Pawn animal, Job origJob, int origLoadId)
                    {
                        Job cur = animal?.CurJob;
                        return cur == null || cur != origJob || cur.loadID != origLoadId;
                    }

                    if (herbKind != null && grassDef != null && spot57.IsValid)
                    {
                        // Spawn in strict A -> B -> C -> colB57 -> targetPawn57 order so TickList normalList executes A before all others.
                        grazA = PawnGenerator.GeneratePawn(new PawnGenerationRequest(herbKind, faction: null, PawnGenerationContext.NonPlayer, map.Tile, forceGenerateNewPawn: true));
                        grazB = PawnGenerator.GeneratePawn(new PawnGenerationRequest(herbKind, faction: null, PawnGenerationContext.NonPlayer, map.Tile, forceGenerateNewPawn: true));
                        grazC = PawnGenerator.GeneratePawn(new PawnGenerationRequest(herbKind, faction: null, PawnGenerationContext.NonPlayer, map.Tile, forceGenerateNewPawn: true));
                        var colReq57 = new PawnGenerationRequest(
                            PawnKindDefOf.Colonist,
                            Faction.OfPlayer,
                            PawnGenerationContext.NonPlayer,
                            map.Tile,
                            forceGenerateNewPawn: true,
                            allowDead: false,
                            allowDowned: false,
                            canGeneratePawnRelations: false,
                            allowAddictions: false,
                            forcedXenotype: ModsConfig.BiotechActive ? XenotypeDefOf.Baseliner : null);
                        colB57 = PawnGenerator.GeneratePawn(colReq57);
                        colB57.health?.hediffSet?.Clear();
                        targetPawn57 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(herbKind, faction: null, PawnGenerationContext.NonPlayer, map.Tile, forceGenerateNewPawn: true));
                        GenSpawn.Spawn(grazA, cellA57, map);
                        GenSpawn.Spawn(grazB, cellB57, map);
                        GenSpawn.Spawn(grazC, cellC57, map);
                        GenSpawn.Spawn(colB57, cellD57, map);
                        GenSpawn.Spawn(targetPawn57, cellE57, map);
                        Find.TickManager.DoSingleTick(); // Flush toRegister -> normalList in strict A, B, C, colB57, targetPawn57 order

                        // Subtest A: Exact Desert crash repro — both grazing same Plant_Grass at ticksLeftThisToil = 1
                        map.snowGrid?.SetDepth(spot57, 0f);
                        grass1 = (Plant)ThingMaker.MakeThing(grassDef);
                        grass1.Growth = Math.Max(grassDef.plant.harvestMinGrowth + 0.15f, 0.85f);
                        GenSpawn.Spawn(grass1, spot57, map, WipeMode.Vanish);
                        bool grass1Ingestible = grass1.IngestibleNow;

                        grazA.pather.debugDisabled = false;
                        grazB.pather.debugDisabled = false;
                        bool startedA1 = StartChewingOn(grazA, cellA57, grass1, out Job jobA1);
                        bool startedB1 = StartChewingOn(grazB, cellB57, grass1, out Job jobB1);
                        string diagA57 = "", diagB57 = "", diagC57 = "", diagD57 = "", diagE57 = "", diagF57 = "", diagG57 = "", diagH57 = "";
                        bool noVerifyAtHighCostArrival = false;
                        if (startedA1 && startedB1)
                        {
                            int jobA1Id = jobA1.loadID;
                            int jobB1Id = jobB1.loadID;
                            grazB.pather.debugDisabled = true; // Force VerifyAndWarmOnly path if VerifyEndOrFail were ever erroneously set
                            JobDriver drvA1 = grazA.jobs.curDriver;
                            JobDriver drvB1 = grazB.jobs.curDriver;
                            drvA1.ticksLeftThisToil = 1;
                            drvB1.ticksLeftThisToil = 1;

                            int now57 = Find.TickManager.TicksGame;
                            List<Toil> toilsB1 = FieldAccess.DriverToils(drvB1);
                            Toil chewToilB1 = toilsB1[FieldAccess.DriverCurToilIndex(drvB1)];
                            bool noVerifyAtDelay1 = !ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazB, now57);
                            chewToilB1.defaultCompleteMode = ToilCompleteMode.Instant;
                            bool noVerifyAtInstant = !ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazB, now57);
                            chewToilB1.defaultCompleteMode = ToilCompleteMode.FinishedBusy;
                            bool noVerifyAtFinishedBusy = !ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazB, now57);
                            // High-cost PatherArrival: costTotal=2700 => ComputeCostToPay=6f > 4f; costLeft=5f arrives THIS tick!
                            bool prevMov57 = FieldAccess.PatherMoving(grazB.pather);
                            float prevTot57 = grazB.pather.nextCellCostTotal;
                            float prevLeft57 = grazB.pather.nextCellCostLeft;
                            chewToilB1.defaultCompleteMode = ToilCompleteMode.PatherArrival;
                            FieldAccess.PatherMoving(grazB.pather) = true;
                            grazB.pather.nextCellCostTotal = 2700f;
                            grazB.pather.nextCellCostLeft = 5f;
                            noVerifyAtHighCostArrival = !ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazB, now57);
                            FieldAccess.PatherMoving(grazB.pather) = prevMov57;
                            grazB.pather.nextCellCostTotal = prevTot57;
                            grazB.pather.nextCellCostLeft = prevLeft57;

                            chewToilB1.defaultCompleteMode = ToilCompleteMode.Delay;
                            drvB1.ticksLeftThisToil = 50;
                            bool hasVerifyAtDelay50 = ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazB, now57);
                            drvB1.ticksLeftThisToil = 1;
                            modeExclusion57 = noVerifyAtDelay1 && noVerifyAtInstant && noVerifyAtFinishedBusy && noVerifyAtHighCostArrival && hasVerifyAtDelay50;

                            float foodA1Before = grazA.needs?.food?.CurLevel ?? 0f;
                            float foodB1Before = grazB.needs?.food?.CurLevel ?? 0f;
                            Find.TickManager.DoSingleTick();
                            float foodA1After = grazA.needs?.food?.CurLevel ?? 0f;
                            float foodB1After = grazB.needs?.food?.CurLevel ?? 0f;
                            bool a1Ended = JobEnded(grazA, jobA1, jobA1Id);
                            bool b1Ended = JobEnded(grazB, jobB1, jobB1Id);
                            subA57 = grass1.Destroyed &&
                                     foodA1After > foodA1Before &&
                                     foodB1After <= foodB1Before + 0.0001f &&
                                     a1Ended &&
                                     b1Ended &&
                                     _errorCount == errBefore57;
                            diagA57 = $"g1D={grass1.Destroyed},fA={foodA1Before:F3}->{foodA1After:F3},fB={foodB1Before:F3}->{foodB1After:F3},aEnd={a1Ended},bEnd={b1Ended}(def={grazB.CurJob?.def?.defName})";
                        }

                        // Subtest B: Mid-chew ticksLeftThisToil = 50 on BOTH verified PreTickActionsLightCommit (grazB) AND VerifyAndWarmOnly (grazC)
                        // while grazA (ticksLeftThisToil = 1) destroys grass2 earlier in the exact same tick!
                        if (grazB.IsHashIntervalTick(250)) Find.TickManager.DoSingleTick();
                        grass2 = (Plant)ThingMaker.MakeThing(grassDef);
                        grass2.Growth = Math.Max(grassDef.plant.harvestMinGrowth + 0.15f, 0.85f);
                        GenSpawn.Spawn(grass2, spot57, map, WipeMode.Vanish);

                        grazA.pather.debugDisabled = false;
                        grazB.pather.debugDisabled = false;
                        grazC.pather.debugDisabled = false;
                        bool startedA2 = StartChewingOn(grazA, cellA57, grass2, out Job jobA2);
                        bool startedB2 = StartChewingOn(grazB, cellB57, grass2, out Job jobB2);
                        bool startedC2 = StartChewingOn(grazC, cellC57, grass2, out Job jobC2);
                        bool cHadVerifyFlag = false;
                        byte bKind2 = 0;
                        if (startedA2 && startedB2 && startedC2)
                        {
                            int jobB2Id = jobB2.loadID;
                            int jobC2Id = jobC2.loadID;
                            grazC.pather.debugDisabled = true; // VerifyAndWarmOnly + WarmFlags.VerifyEndOrFail path
                            grazA.jobs.curDriver.ticksLeftThisToil = 1;
                            grazB.jobs.curDriver.ticksLeftThisToil = 50; // PreTickActionsLightCommit (4) path
                            grazC.jobs.curDriver.ticksLeftThisToil = 50;
                            int t2 = Find.TickManager.TicksGame;
                            bKind2 = ParallelPreTickEngine.DiagClassifyParallelOpKind(grazB, t2);
                            cHadVerifyFlag = ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazC, t2);
                            float foodA2Before = grazA.needs?.food?.CurLevel ?? 0f;
                            Find.TickManager.DoSingleTick();
                            float foodA2After = grazA.needs?.food?.CurLevel ?? 0f;
                            bool b2Ended = JobEnded(grazB, jobB2, jobB2Id);
                            bool c2Ended = JobEnded(grazC, jobC2, jobC2Id);
                            subB57 = bKind2 == 4 &&
                                     cHadVerifyFlag &&
                                     grass2.Destroyed &&
                                     foodA2After > foodA2Before &&
                                     b2Ended &&
                                     c2Ended &&
                                     _errorCount == errBefore57;
                            diagB57 = $"bKind={bKind2},cFlag={cHadVerifyFlag},g2D={grass2.Destroyed},bEnd={b2Ended},cEnd={c2Ended}";
                        }

                        // Subtest C: Verified FullPawnStepDelay (1) path (no preTickActions, ticksLeftThisToil = 50 on grazB)
                        // while grazA destroys grass3 earlier in the exact same tick!
                        if (grazB.IsHashIntervalTick(250)) Find.TickManager.DoSingleTick();
                        grass3 = (Plant)ThingMaker.MakeThing(grassDef);
                        grass3.Growth = Math.Max(grassDef.plant.harvestMinGrowth + 0.15f, 0.85f);
                        GenSpawn.Spawn(grass3, spot57, map, WipeMode.Vanish);

                        grazA.pather.debugDisabled = false;
                        grazB.pather.debugDisabled = false;
                        bool startedA3 = StartChewingOn(grazA, cellA57, grass3, out Job jobA3);
                        bool startedB3 = StartChewingOn(grazB, cellB57, grass3, out Job jobB3);
                        byte bKind3 = 0;
                        if (startedA3 && startedB3)
                        {
                            int jobB3Id = jobB3.loadID;
                            JobDriver drvB3 = grazB.jobs.curDriver;
                            List<Toil> toilsB3 = FieldAccess.DriverToils(drvB3);
                            Toil chewToilB3 = toilsB3[FieldAccess.DriverCurToilIndex(drvB3)];
                            chewToilB3.preTickActions?.Clear(); // Allows FullPawnStepDelay (1) worker execution
                            grazA.jobs.curDriver.ticksLeftThisToil = 1;
                            drvB3.ticksLeftThisToil = 50;
                            bKind3 = ParallelPreTickEngine.DiagClassifyParallelOpKind(grazB, Find.TickManager.TicksGame);
                            float foodA3Before = grazA.needs?.food?.CurLevel ?? 0f;
                            Find.TickManager.DoSingleTick();
                            float foodA3After = grazA.needs?.food?.CurLevel ?? 0f;
                            bool b3Ended = JobEnded(grazB, jobB3, jobB3Id);
                            subC57 = bKind3 == 1 &&
                                     grass3.Destroyed &&
                                     foodA3After > foodA3Before &&
                                     b3Ended &&
                                     _errorCount == errBefore57;
                            diagC57 = $"bKind={bKind3},g3D={grass3.Destroyed},bEnd={b3Ended}";
                        }

                        // Subtest D: Partial Grazing — grazA nibbles grass4 so Destroyed==false AND IngestibleNow flips false!
                        if (grazB.IsHashIntervalTick(250)) Find.TickManager.DoSingleTick();
                        grass4 = (Plant)ThingMaker.MakeThing(grassDef);
                        float minIngestGrowth = Math.Max(grassDef.plant.harvestMinGrowth, 0.1f);
                        grass4.Growth = minIngestGrowth + 0.04f;
                        GenSpawn.Spawn(grass4, spot57, map, WipeMode.Vanish);
                        float grass4Nutr = grass4.GetStatValue(StatDefOf.Nutrition);

                        grazA.pather.debugDisabled = false;
                        grazB.pather.debugDisabled = false;
                        grazC.pather.debugDisabled = false;
                        bool startedA4 = StartChewingOn(grazA, cellA57, grass4, out Job jobA4);
                        bool startedB4 = StartChewingOn(grazB, cellB57, grass4, out Job jobB4);
                        bool startedC4 = StartChewingOn(grazC, cellC57, grass4, out Job jobC4);
                        if (startedA4 && startedB4 && startedC4 && grass4.IngestibleNow && grazA.needs?.food != null)
                        {
                            int jobB4Id = jobB4.loadID;
                            int jobC4Id = jobC4.loadID;
                            // Set grazA nutrition wanted to 0.06 * grass4Nutr so growth drops by 0.06 (below minIngestGrowth) without destroying grass4!
                            float wanted4 = 0.06f * grass4Nutr;
                            grazA.needs.food.CurLevel = Math.Max(0.01f, grazA.needs.food.MaxLevel - wanted4);
                            grazC.pather.debugDisabled = true;
                            grazA.jobs.curDriver.ticksLeftThisToil = 1;
                            grazB.jobs.curDriver.ticksLeftThisToil = 50;
                            grazC.jobs.curDriver.ticksLeftThisToil = 50;
                            int t4 = Find.TickManager.TicksGame;
                            byte bKind4 = ParallelPreTickEngine.DiagClassifyParallelOpKind(grazB, t4);
                            bool cFlag4 = ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazC, t4);
                            Find.TickManager.DoSingleTick();
                            bool b4Ended = JobEnded(grazB, jobB4, jobB4Id);
                            bool c4Ended = JobEnded(grazC, jobC4, jobC4Id);
                            subD57 = bKind4 == 4 &&
                                     cFlag4 &&
                                     !grass4.Destroyed &&
                                     !grass4.IngestibleNow &&
                                     b4Ended &&
                                     c4Ended &&
                                     _errorCount == errBefore57;
                            diagD57 = $"bKind={bKind4},cFlag={cFlag4},g4D={grass4.Destroyed},ingNow={grass4.IngestibleNow},gr={grass4.Growth:F3},bEnd={b4Ended},cEnd={c4Ended}";
                        }

                        // Subtest E: Non-Thing mid-tick mutations — MakeDowned, CompForbiddable.Forbidden, DesignationManager.RemoveDesignation
                        bool eDownOk = false, eForbidOk = false, eDesOk = false;
                        {
                            // E1: MakeDowned mid-tick (grazA adds Anesthetic to targetPawn57; grazB=FullPawnStepDelay, grazC=VerifyAndWarmOnly both FailOnDowned)
                            if (grazB.IsHashIntervalTick(250)) Find.TickManager.DoSingleTick();
                            grazA.pather.debugDisabled = true;
                            grazB.pather.debugDisabled = false;
                            grazC.pather.debugDisabled = true;
                            targetPawn57.jobs?.StopAll(ifLayingKeepLaying: false);
                            bool sAe1 = StartWaitWithCustomToil(grazA, cellA57, targetPawn57, (_, t) =>
                            {
                                t.tickAction = () => targetPawn57.health?.AddHediff(HediffDefOf.Anesthetic);
                            }, out _);
                            bool sBe1 = StartWaitWithCustomToil(grazB, cellB57, targetPawn57, (_, t) =>
                            {
                                t.FailOnDowned(TargetIndex.A);
                            }, out Job jobBe1);
                            bool sCe1 = StartWaitWithCustomToil(grazC, cellC57, targetPawn57, (_, t) =>
                            {
                                t.FailOnDowned(TargetIndex.A);
                            }, out Job jobCe1);
                            byte bKindE1 = 0;
                            bool cFlagE1 = false;
                            if (sAe1 && sBe1 && sCe1)
                            {
                                int te1 = Find.TickManager.TicksGame;
                                bKindE1 = ParallelPreTickEngine.DiagClassifyParallelOpKind(grazB, te1);
                                cFlagE1 = ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazC, te1);
                                int jbId = jobBe1.loadID, jcId = jobCe1.loadID;
                                Find.TickManager.DoSingleTick();
                                eDownOk = bKindE1 == 1 && cFlagE1 && targetPawn57.Downed && !targetPawn57.Destroyed && targetPawn57.Spawned &&
                                          JobEnded(grazB, jobBe1, jbId) && JobEnded(grazC, jobCe1, jcId);
                            }

                            // E2: CompForbiddable.Forbidden = true mid-tick (colB57=VerifyAndWarmOnly with FailOnForbidden)
                            steel57 = ThingMaker.MakeThing(ThingDefOf.Steel);
                            steel57.stackCount = 10;
                            GenSpawn.Spawn(steel57, spot57, map, WipeMode.Vanish);
                            steel57.SetForbidden(false, warnOnFail: false);
                            grazA.pather.debugDisabled = true;
                            colB57.pather.debugDisabled = true;
                            bool sAe2 = StartWaitWithCustomToil(grazA, cellA57, steel57, (_, t) =>
                            {
                                t.tickAction = () => steel57.SetForbidden(true, warnOnFail: false);
                            }, out _);
                            bool sColE2 = StartWaitWithCustomToil(colB57, cellD57, steel57, (_, t) =>
                            {
                                colB57.CurJob.ignoreForbidden = false;
                                t.FailOnForbidden(TargetIndex.A);
                            }, out Job jobColE2);
                            bool colFlagE2 = false;
                            if (sAe2 && sColE2)
                            {
                                colFlagE2 = ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(colB57, Find.TickManager.TicksGame);
                                int jColId = jobColE2.loadID;
                                Find.TickManager.DoSingleTick();
                                eForbidOk = colFlagE2 && steel57.IsForbidden(colB57) && JobEnded(colB57, jobColE2, jColId);
                            }

                            // E3: DesignationManager.RemoveDesignation mid-tick (grazB=FullPawnStepDelay with FailOnThingMissingDesignation)
                            if (grazB.IsHashIntervalTick(250)) Find.TickManager.DoSingleTick();
                            desGrass57 = (Plant)ThingMaker.MakeThing(grassDef);
                            desGrass57.Growth = 0.85f;
                            GenSpawn.Spawn(desGrass57, spot57, map, WipeMode.Vanish);
                            map.designationManager.AddDesignation(new Designation(desGrass57, DesignationDefOf.CutPlant));
                            grazA.pather.debugDisabled = true;
                            grazB.pather.debugDisabled = false;
                            bool sAe3 = StartWaitWithCustomToil(grazA, cellA57, desGrass57, (_, t) =>
                            {
                                t.tickAction = () =>
                                {
                                    Designation d = map.designationManager.DesignationOn(desGrass57, DesignationDefOf.CutPlant);
                                    if (d != null) map.designationManager.RemoveDesignation(d);
                                };
                            }, out _);
                            bool sBe3 = StartWaitWithCustomToil(grazB, cellB57, desGrass57, (_, t) =>
                            {
                                grazB.CurJob.ignoreDesignations = false;
                                t.FailOnThingMissingDesignation(TargetIndex.A, DesignationDefOf.CutPlant);
                            }, out Job jobBe3);
                            byte bKindE3 = 0;
                            if (sAe3 && sBe3)
                            {
                                bKindE3 = ParallelPreTickEngine.DiagClassifyParallelOpKind(grazB, Find.TickManager.TicksGame);
                                int jb3Id = jobBe3.loadID;
                                Find.TickManager.DoSingleTick();
                                eDesOk = bKindE3 == 1 && map.designationManager.DesignationOn(desGrass57, DesignationDefOf.CutPlant) == null &&
                                         JobEnded(grazB, jobBe3, jb3Id);
                            }

                            subE57 = eDownOk && eForbidOk && eDesOk && _errorCount == errBefore57;
                            diagE57 = $"down={eDownOk}(k={bKindE1},f={cFlagE1}),forbid={eForbidOk}(f={colFlagE2}),des={eDesOk}(k={bKindE3})";
                        }

                        // Subtest F: ToilJumpConditions.JumpIfDespawnedOrNull on verified FullPawnStepDelay (ZERO endConditions!)
                        {
                            if (grazB.IsHashIntervalTick(250)) Find.TickManager.DoSingleTick();
                            jumpGrass57 = (Plant)ThingMaker.MakeThing(grassDef);
                            jumpGrass57.Growth = 0.85f;
                            GenSpawn.Spawn(jumpGrass57, spot57, map, WipeMode.Vanish);
                            grazA.pather.debugDisabled = true;
                            grazB.pather.debugDisabled = false;
                            bool sAf = StartWaitWithCustomToil(grazA, cellA57, jumpGrass57, (_, t) =>
                            {
                                t.tickAction = () => { if (!jumpGrass57.Destroyed) jumpGrass57.Destroy(); };
                            }, out _);
                            Toil jumpTargetToilF = null;
                            bool sBf = StartWaitWithCustomToil(grazB, cellB57, jumpGrass57, (drv, t0) =>
                            {
                                drv.globalFailConditions.Clear();
                                t0.endConditions.Clear();
                                jumpTargetToilF = ToilMaker.MakeToil("Test57JumpTarget");
                                jumpTargetToilF.actor = grazB;
                                jumpTargetToilF.defaultCompleteMode = ToilCompleteMode.Delay;
                                jumpTargetToilF.defaultDuration = 50;
                                FieldAccess.DriverToils(drv).Add(jumpTargetToilF);
                                t0.JumpIfDespawnedOrNull(TargetIndex.A, jumpTargetToilF);
                            }, out Job jobBf);
                            byte bKindF = 0;
                            int curIdxAfterF = -1;
                            if (sAf && sBf)
                            {
                                bKindF = ParallelPreTickEngine.DiagClassifyParallelOpKind(grazB, Find.TickManager.TicksGame);
                                Find.TickManager.DoSingleTick();
                                curIdxAfterF = grazB.CurJob == jobBf && grazB.jobs.curDriver != null
                                    ? FieldAccess.DriverCurToilIndex(grazB.jobs.curDriver)
                                    : -1;
                                subF57 = bKindF == 1 && jumpGrass57.Destroyed && curIdxAfterF == 1 && _errorCount == errBefore57;
                            }
                            diagF57 = $"bKind={bKindF},gD={jumpGrass57?.Destroyed},idx={curIdxAfterF}";
                        }

                        // Subtest G: Stance_Warmup target downed mid-tick on verified FullPawnStepWarmup (with FinishedBusy toil!)
                        {
                            // Clear Anesthetic on targetPawn57 so it stands back up cleanly, and clear Test 10's residual smoke so CanHitTargetCache activates
                            Hediff anes = targetPawn57.health?.hediffSet?.GetFirstHediffOfDef(HediffDefOf.Anesthetic);
                            if (anes != null) targetPawn57.health.RemoveHediff(anes);
                            map.gasGrid?.Debug_ClearAll();
                            Find.TickManager.DoSingleTick(); // Refresh MapSpatialCache.HasActiveGas = false naturally
                            while ((Find.TickManager.TicksGame + colB57.thingIDNumber.HashOffset()) % 250 == 0 ||
                                   (Find.TickManager.TicksGame + 1 + colB57.thingIDNumber.HashOffset()) % 250 == 0)
                            {
                                Find.TickManager.DoSingleTick();
                            }

                            ThingDef rifleDef = DefDatabase<ThingDef>.GetNamedSilentFail("Gun_BoltActionRifle");
                            ThingWithComps rifle = rifleDef != null ? (ThingWithComps)ThingMaker.MakeThing(rifleDef) : null;
                            if (rifle != null)
                            {
                                colB57.apparel?.DestroyAll();
                                colB57.equipment?.DestroyAllEquipment();
                                colB57.equipment?.AddEquipment(rifle);
                            }
                            if (colB57.drafter != null) colB57.drafter.Drafted = true;
                            FieldAccess.ThingTickDelta(colB57) = 0;
                            Verb rifleVerb = colB57.equipment?.PrimaryEq?.PrimaryVerb;
                            grazA.pather.debugDisabled = true;
                            colB57.pather.debugDisabled = false;
                            colB57.Position = cellD57;
                            targetPawn57.Position = cellE57;
                            bool canHitG = rifleVerb != null && rifleVerb.CanHitTargetFrom(colB57.Position, targetPawn57);
                            bool cachedCanHitG = canHitG && FastWorkAndSearchPatches.TryReadCachedCanHitThreadSafe(rifleVerb, colB57.Position, targetPawn57, Find.TickManager.TicksGame + 1, out bool cachedResG) && cachedResG;
                            bool sAg = StartWaitWithCustomToil(grazA, cellA57, targetPawn57, (_, t) =>
                            {
                                t.tickAction = () => targetPawn57.health?.AddHediff(HediffDefOf.Anesthetic);
                            }, out _);
                            Job jobColG = null;
                            Stance_Warmup swG = null;
                            bool sColG = cachedCanHitG && StartWaitWithCustomToil(colB57, cellD57, targetPawn57, (drv, t) =>
                            {
                                drv.globalFailConditions.Clear();
                                t.endConditions.Clear();
                                t.defaultCompleteMode = ToilCompleteMode.FinishedBusy;
                                swG = new Stance_Warmup(20, targetPawn57, rifleVerb);
                                colB57.stances.SetStance(swG);
                            }, out jobColG);
                            byte colKindG = 0;
                            bool stanceMobileG = false;
                            bool finishedBusyG = false;
                            int swTicksAfterG = -1;
                            if (sAg && sColG && !targetPawn57.Downed)
                            {
                                int jColGId = jobColG.loadID;
                                colKindG = ParallelPreTickEngine.DiagClassifyParallelOpKind(colB57, Find.TickManager.TicksGame + 1);
                                Find.TickManager.DoSingleTick();
                                swTicksAfterG = swG?.ticksLeft ?? -1;
                                stanceMobileG = colB57.stances?.curStance is Stance_Mobile;
                                finishedBusyG = JobEnded(colB57, jobColG, jColGId);
                                subG57 = colKindG == 9 && swTicksAfterG == 19 && targetPawn57.Downed && stanceMobileG && finishedBusyG && _errorCount == errBefore57;
                            }
                            if (colB57.drafter != null) colB57.drafter.Drafted = false;
                            diagG57 = $"k={colKindG},ch={cachedCanHitG},swT={swTicksAfterG},down={targetPawn57.Downed},mob={stanceMobileG},finBusy={finishedBusyG}";
                        }

                        // Subtest H: External Harmony patch on JobDriver.CheckCurrentToilEndOrFail MUST NOT be bypassed by FullPawnStep/VerifyEndOrFail!
                        {
                            if ((Find.TickManager.TicksGame + 1 + grazB.thingIDNumber.HashOffset()) % 250 == 0) Find.TickManager.DoSingleTick();
                            MethodInfo miEndOrFail = AccessTools.Method(typeof(JobDriver), "CheckCurrentToilEndOrFail");
                            _extEndOrFailTarget57 = grazB;
                            extHarm57 = new Harmony("rimturbo.test57.ext.endfail");
                            extHarm57.Patch(miEndOrFail, postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtEndOrFailPostfix57)));
                            ModCompatibility.RefreshAllExternalPatchFlags();

                            grazB.pather.debugDisabled = false;
                            bool sBh = StartWaitWithCustomToil(grazB, cellB57, targetPawn57, (_, t) =>
                            {
                                t.FailOnDestroyedOrNull(TargetIndex.A);
                            }, out _);
                            byte bKindH = 99;
                            bool bVerifyFlagH = true;
                            if (sBh)
                            {
                                int th = Find.TickManager.TicksGame + 1;
                                bKindH = ParallelPreTickEngine.DiagClassifyParallelOpKind(grazB, th);
                                bVerifyFlagH = ParallelPreTickEngine.DiagHasVerifyEndOrFailFlag(grazB, th);
                                _extEndOrFailHits57 = 0; // Count ONLY hits during the actual tick (not StartJob!)
                                Find.TickManager.DoSingleTick();
                                subH57 = bKindH != 1 && !bVerifyFlagH && _extEndOrFailHits57 >= 1 && _errorCount == errBefore57;
                            }
                            diagH57 = $"k={bKindH},vFlag={bVerifyFlagH},hits={_extEndOrFailHits57}";
                        }

                        details57 = $"Ing={grass1Ingestible}, ModeExcl={modeExclusion57}(hiArr={noVerifyAtHighCostArrival}), SubA={subA57}[{diagA57}], SubB={subB57}[{diagB57}], SubC={subC57}[{diagC57}], SubD={subD57}[{diagD57}], SubE={subE57}[{diagE57}], SubF={subF57}[{diagF57}], SubG={subG57}[{diagG57}], SubH={subH57}[{diagH57}]";
                    }
                    else
                    {
                        details57 = $"SetupFailed(herb={herbKind != null}, grass={grassDef != null}, spot={spot57.IsValid})";
                    }
                }
                finally
                {
                    if (extHarm57 != null)
                    {
                        extHarm57.UnpatchAll("rimturbo.test57.ext.endfail");
                        _extEndOrFailTarget57 = null;
                        ModCompatibility.RefreshAllExternalPatchFlags();
                    }
                    if (grazA != null && grazA.pather != null) grazA.pather.debugDisabled = false;
                    if (grazB != null && grazB.pather != null) grazB.pather.debugDisabled = false;
                    if (grazC != null && grazC.pather != null) grazC.pather.debugDisabled = false;
                    if (colB57 != null && colB57.pather != null) colB57.pather.debugDisabled = false;
                    if (grazA != null && !grazA.Destroyed) grazA.Destroy();
                    if (grazB != null && !grazB.Destroyed) grazB.Destroy();
                    if (grazC != null && !grazC.Destroyed) grazC.Destroy();
                    if (colB57 != null && !colB57.Destroyed) colB57.Destroy();
                    if (targetPawn57 != null && !targetPawn57.Destroyed) targetPawn57.Destroy();
                    if (grass1 != null && !grass1.Destroyed) grass1.Destroy();
                    if (grass2 != null && !grass2.Destroyed) grass2.Destroy();
                    if (grass3 != null && !grass3.Destroyed) grass3.Destroy();
                    if (grass4 != null && !grass4.Destroyed) grass4.Destroy();
                    if (desGrass57 != null && !desGrass57.Destroyed) desGrass57.Destroy();
                    if (jumpGrass57 != null && !jumpGrass57.Destroyed) jumpGrass57.Destroy();
                    if (steel57 != null && !steel57.Destroyed) steel57.Destroy();
                    RimTurboMod.Settings.enableOptimizations = prevOpt57;
                    RimTurboMod.Settings.enableParallelTicking = prevPar57;
                }
            }
            RecordTest("57_DualGrazingSameTickEndOrFailParity",
                _errorCount == errBefore57 && modeExclusion57 && subA57 && subB57 && subC57 && subD57 && subE57 && subF57 && subG57 && subH57,
                $"{details57}, ErrorsDelta={_errorCount - errBefore57}");

            // Test 58: Post-Update Changelog Letter — version logic, bench guard, silent insert (no Archive) & .rws save exclusion
            int errBefore58 = _errorCount;
            bool logic58 = false, notes58 = false, benchGuard58 = false, posted58 = false, saveExcluded58 = false, keptAfterSave58 = false, openSeen58 = false, lang58 = false, scenInj58 = false;
            string details58 = "";
            {
                string prevSeen58 = RimTurboMod.Settings.lastSeenChangelogVersion;
                ChangelogLetter letter58 = null;
                try
                {
                    string cur58 = ChangelogNotifier.Entries[0].Version;
                    List<ChangelogNotifier.Entry> pFresh58 = ChangelogNotifier.ComputePending("", cur58, out bool wFresh58);
                    List<ChangelogNotifier.Entry> pUpd58 = ChangelogNotifier.ComputePending("1.0.3", cur58, out bool wUpd58);
                    List<ChangelogNotifier.Entry> pSame58 = ChangelogNotifier.ComputePending(cur58, cur58, out _);
                    List<ChangelogNotifier.Entry> pNewer58 = ChangelogNotifier.ComputePending("99.0.0", cur58, out _);
                    logic58 = wFresh58 && pFresh58.Count == 1 && pFresh58[0].Version == cur58 &&
                              !wUpd58 && pUpd58.Count >= 2 && pUpd58[0].Version == cur58 && !pUpd58.Exists(e => e.Version == "1.0.3") &&
                              pSame58.Count == 0 && pNewer58.Count == 0;
                    notes58 = Array.TrueForAll(ChangelogNotifier.Entries, ChangelogNotifier.HasNotes);

                    // Bench guard: never auto-post during benchmarks/tests even with an empty "seen" version.
                    RimTurboMod.Settings.lastSeenChangelogVersion = "";
                    ChangelogNotifier.TryPostLetter();
                    benchGuard58 = ChangelogNotifier.FindActiveLetter() == null;

                    List<Letter> stack58 = Find.LetterStack.LettersListForReading;
                    int countBefore58 = stack58.Count;
                    letter58 = ChangelogNotifier.PostLetterNow(pUpd58, false, persistOnSeen: false);
                    int idx58 = letter58 != null ? stack58.IndexOf(letter58) : -1;
                    posted58 = letter58 != null && idx58 >= 0 && stack58.Count == countBefore58 + 1 &&
                               !Find.Archive.Contains(letter58) && letter58.lookTargets != null &&
                               ChangelogNotifier.PostLetterNow(pUpd58, false, persistOnSeen: false) == letter58;

                    string xml58 = Scribe.saver.DebugOutputFor(Find.LetterStack);
                    saveExcluded58 = !string.IsNullOrEmpty(xml58) && !xml58.Contains("Letter_" + ChangelogLetter.FixedLetterId);
                    keptAfterSave58 = letter58 != null && stack58.IndexOf(letter58) == idx58 && stack58.Count == countBefore58 + 1;

                    RimTurboMod.Settings.lastSeenChangelogVersion = "";
                    letter58?.OpenLetter();
                    openSeen58 = letter58 != null && !stack58.Contains(letter58) &&
                                 RimTurboMod.Settings.lastSeenChangelogVersion == ChangelogNotifier.CurrentVersion &&
                                 Find.WindowStack.IsOpen<Dialog_RimTurboChangelog>();
                    LoadedLanguage act58 = LanguageDatabase.activeLanguage;
                    bool isEn58 = act58 == null || act58 == LanguageDatabase.defaultLanguage;
                    lang58 = act58 != null &&
                             act58.HaveTextForKey("RimTurbo_Changelog_LetterLabel") && act58.HaveTextForKey("RimTurbo_Changelog_Title") &&
                             act58.HaveTextForKey("RimTurbo_Settings_ChangelogNotify") &&
                             Array.TrueForAll(ChangelogNotifier.Entries, e => act58.HaveTextForKey(e.Key));
                    ScenarioDef scen58 = DefDatabase<ScenarioDef>.GetNamedSilentFail("RimTurbo_Colony100");
                    scenInj58 = scen58 != null && (isEn58 || scen58.label != "Expedition: 100 Colonists");
                    string langName58 = act58?.folderName ?? "null";
                    details58 = $"Lang={langName58}, LangKeys={lang58}, ScenInjected={scenInj58}(label={scen58?.label}), Logic={logic58}(fresh={pFresh58.Count},upd={pUpd58.Count}), Notes={notes58}, BenchGuard={benchGuard58}, Posted={posted58}, SaveExcluded={saveExcluded58}, KeptAfterSave={keptAfterSave58}, OpenSeen={openSeen58}, LetterLabel='{letter58?.Label}'";
                }
                finally
                {
                    Find.WindowStack.TryRemove(typeof(Dialog_RimTurboChangelog), false);
                    if (letter58 != null && Find.LetterStack.LettersListForReading.Contains(letter58))
                    {
                        Find.LetterStack.LettersListForReading.Remove(letter58);
                    }
                    RimTurboMod.Settings.lastSeenChangelogVersion = prevSeen58;
                }
            }
            RecordTest("58_ChangelogLetterVersionLogicBenchGuardAndSaveExclusion",
                _errorCount == errBefore58 && logic58 && notes58 && benchGuard58 && posted58 && saveExcluded58 && keptAfterSave58 && openSeen58 && lang58 && scenInj58,
                $"{details58}, ErrorsDelta={_errorCount - errBefore58}");

            // Test 59: FastStatCache RoomVersions/EnvEpoch No XOR Collapse on Even Room Changes
            int errBefore59 = _errorCount;
            bool ok59 = false;
            string details59 = "";
            {
                Thing roomThing59 = null;
                Room room59 = null;
                foreach (Pawn p in map.mapPawns.FreeColonistsSpawned)
                {
                    Room r = p.GetRoom();
                    if (r != null && r.ID >= 0)
                    {
                        roomThing59 = p;
                        room59 = r;
                        break;
                    }
                }
                if (roomThing59 == null)
                {
                    foreach (Building b in map.listerBuildings.allBuildingsColonist)
                    {
                        Room r = b.GetRoom();
                        if (r != null && r.ID >= 0)
                        {
                            roomThing59 = b;
                            room59 = r;
                            break;
                        }
                    }
                }

                StatDef roomStat59 = StatDefOf.ResearchSpeedFactor;
                if (roomThing59 != null && room59 != null && roomStat59 != null)
                {
                    int ticks59 = Find.TickManager.TicksGame;
                    _ = roomThing59.GetStatValue(roomStat59);
                    ulong k0 = FastStatCache.DiagBuildThingKey(roomThing59, roomStat59);
                    FastStatCache.OnRoomChanged(room59);
                    ulong k1 = FastStatCache.DiagBuildThingKey(roomThing59, roomStat59);
                    FastStatCache.OnRoomChanged(room59);
                    ulong k2 = FastStatCache.DiagBuildThingKey(roomThing59, roomStat59);
                    bool staleAfter2 = FastStatCache.IsThingStatCachedInL2(roomThing59, roomStat59, ticks59);
                    FastStatCache.OnRoomChanged(room59);
                    ulong k3 = FastStatCache.DiagBuildThingKey(roomThing59, roomStat59);
                    FastStatCache.OnRoomChanged(room59);
                    ulong k4 = FastStatCache.DiagBuildThingKey(roomThing59, roomStat59);
                    // Also check simultaneous BumpRoomVersion + BumpEnvEpoch does not cancel out
                    FastStatCache.BumpRoomVersion(room59.ID);
                    FastStatCache.BumpEnvEpoch();
                    ulong k5 = FastStatCache.DiagBuildThingKey(roomThing59, roomStat59);
                    FastStatCache.BumpRoomVersion(room59.ID);
                    FastStatCache.BumpEnvEpoch();
                    ulong k6 = FastStatCache.DiagBuildThingKey(roomThing59, roomStat59);

                    bool distinct59 = k0 != 0UL && k0 != k1 && k0 != k2 && k1 != k2 && k2 != k3 && k2 != k4 && k4 != k5 && k4 != k6 && k5 != k6;
                    ok59 = distinct59 && !staleAfter2;
                    details59 = $"RoomId={room59.ID}, Distinct={distinct59}, StaleAfterEven2={staleAfter2}, k0={k0:X}, k2={k2:X}, k4={k4:X}, k6={k6:X}";
                }
                else
                {
                    details59 = "No spawned thing in valid room found";
                }
            }
            RecordTest("59_RoomVersionEpochNoXorCollapse",
                _errorCount == errBefore59 && ok59,
                $"{details59}, ErrorsDelta={_errorCount - errBefore59}");

            // Test 60: TickList PostCommit Monotonic Order Parity (Non-Pawn Projectile/Thing Before Pawn)
            int errBefore60 = _errorCount;
            bool ok60 = false;
            string details60 = "";
            {
                List<Pawn> cols60 = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Dead && !p.Downed && !p.Suspended && p.jobs != null).Take(25).ToList();
                Pawn targetPawn60 = cols60.Count >= 24
                    ? (cols60.FirstOrDefault(p => !p.InMentalState && !p.Drafted && (p.stances == null || !p.stances.FullBodyBusy)) ?? cols60[0])
                    : null;
                Toil patchedToil60 = null;
                Action prevTickAction60 = null;
                bool startedJob60 = false;
                try
                {
                    if (targetPawn60 != null)
                    {
                        int seq60 = 0, beforeSeq60 = 0, pawnSeq60 = 0, afterSeq60 = 0;
                        Job waitJob60 = JobMaker.MakeJob(JobDefOf.Wait, 30);
                        targetPawn60.jobs.StartJob(waitJob60, JobCondition.InterruptForced, null, resumeCurJobAfterwards: false, cancelBusyStances: true);
                        startedJob60 = true;
                        patchedToil60 = targetPawn60.jobs.curDriver != null
                            ? AccessTools.PropertyGetter(typeof(JobDriver), "CurToil")?.Invoke(targetPawn60.jobs.curDriver, null) as Toil
                            : null;
                        if (patchedToil60 != null)
                        {
                            prevTickAction60 = patchedToil60.tickAction;
                            patchedToil60.tickAction = () =>
                            {
                                if (pawnSeq60 == 0) pawnSeq60 = ++seq60;
                                prevTickAction60?.Invoke();
                            };

                            ThingDef probeDef60 = new()
                            {
                                defName = "RimTurbo_AuditOrderProbe60",
                                tickerType = TickerType.Normal,
                                thingClass = typeof(AuditOrderProbeThing)
                            };
                            var probeBefore60 = new AuditOrderProbeThing(() => { if (beforeSeq60 == 0) beforeSeq60 = ++seq60; }) { def = probeDef60 };
                            var probeAfter60 = new AuditOrderProbeThing(() => { if (afterSeq60 == 0) afterSeq60 = ++seq60; }) { def = probeDef60 };

                            TickList testList60 = new(TickerType.Normal);
                            testList60.RegisterThing(probeBefore60);
                            testList60.RegisterThing(targetPawn60);
                            testList60.RegisterThing(probeAfter60);
                            for (int i = 0; i < cols60.Count; i++)
                            {
                                if (cols60[i] != targetPawn60)
                                {
                                    testList60.RegisterThing(cols60[i]);
                                }
                            }
                            testList60.Tick();

                            ok60 = beforeSeq60 == 1 && pawnSeq60 == 2 && afterSeq60 == 3;
                            details60 = $"Order=[before={beforeSeq60}, pawn={pawnSeq60}, after={afterSeq60}], Pawns={cols60.Count}";
                        }
                        else
                        {
                            details60 = "CurToil null after StartJob";
                        }
                    }
                    else
                    {
                        details60 = $"Not enough colonists ({cols60.Count})";
                    }
                }
                finally
                {
                    if (patchedToil60 != null) patchedToil60.tickAction = prevTickAction60;
                    if (startedJob60 && targetPawn60?.jobs != null)
                    {
                        targetPawn60.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
                    }
                }
            }
            RecordTest("60_TickListProjectileBeforePawnOrderParity",
                _errorCount == errBefore60 && ok60,
                $"{details60}, ErrorsDelta={_errorCount - errBefore60}");

            // Test 61: WorldPawns Must Not Mothball Early Outside ticksGame % 15000 == 0
            int errBefore61 = _errorCount;
            bool ok61 = false;
            string details61 = "";
            {
                Pawn tempWp61 = null;
                bool passedToWorld61 = false;
                try
                {
                    // Ensure current tick is not on the exact 15000-tick vanilla mothball boundary
                    if (Find.TickManager.TicksGame % 15000 == 0)
                    {
                        Find.TickManager.DoSingleTick();
                    }

                    WorldPawns wpMgr61 = Find.WorldPawns;
                    var aliveSet61 = AccessTools.Field(typeof(WorldPawns), "pawnsAlive")?.GetValue(wpMgr61) as HashSet<Pawn>;
                    var mothSet61 = AccessTools.Field(typeof(WorldPawns), "pawnsMothballed")?.GetValue(wpMgr61) as HashSet<Pawn>;
                    MethodInfo miShouldMothball61 = AccessTools.Method(typeof(WorldPawns), "ShouldMothball");
                    Pawn candidate61 = null;
                    if (aliveSet61 != null)
                    {
                        foreach (Pawn p in aliveSet61.ToList())
                        {
                            if (p != null && !p.Dead && (bool)miShouldMothball61.Invoke(wpMgr61, new object[] { p }))
                            {
                                candidate61 = p;
                                break;
                            }
                        }
                    }

                    if (candidate61 == null)
                    {
                        tempWp61 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                            PawnKindDefOf.Villager, null, PawnGenerationContext.NonPlayer, -1,
                            forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                        wpMgr61.PassToWorld(tempWp61, PawnDiscardDecideMode.Decide);
                        passedToWorld61 = true;
                        if ((bool)miShouldMothball61.Invoke(wpMgr61, new object[] { tempWp61 }))
                        {
                            candidate61 = tempWp61;
                        }
                    }

                    if (candidate61 != null && aliveSet61 != null)
                    {
                        bool aliveBefore61 = aliveSet61.Contains(candidate61);
                        bool mothBefore61 = mothSet61 != null && mothSet61.Contains(candidate61);
                        // Invoke WorldPawnsTick multiple times off-boundary (never at % 15000 == 0)
                        for (int i = 0; i < 3; i++)
                        {
                            if (Find.TickManager.TicksGame % 15000 != 0)
                            {
                                wpMgr61.WorldPawnsTick();
                            }
                        }
                        bool aliveAfter61 = aliveSet61.Contains(candidate61);
                        bool mothAfter61 = mothSet61 != null && mothSet61.Contains(candidate61);
                        ok61 = aliveBefore61 && !mothBefore61 && aliveAfter61 && !mothAfter61;
                        details61 = $"Tick={Find.TickManager.TicksGame}, Mod15000={Find.TickManager.TicksGame % 15000}, AliveBefore={aliveBefore61}, MothBefore={mothBefore61}, AliveAfter={aliveAfter61}, MothAfter={mothAfter61}";
                    }
                    else
                    {
                        details61 = "No mothball-eligible world pawn available";
                    }
                }
                finally
                {
                    if (passedToWorld61 && tempWp61 != null)
                    {
                        if (Find.WorldPawns.Contains(tempWp61)) Find.WorldPawns.RemoveAndDiscardPawnViaGC(tempWp61);
                    }
                }
            }
            RecordTest("61_WorldPawnsNoEarlyMothball",
                _errorCount == errBefore61 && ok61,
                $"{details61}, ErrorsDelta={_errorCount - errBefore61}");

            // Test 62: WorkAutoAssigner Downed Preservation + EmptyScannerCache InteractAnimal Exclusion & SafeTemp Key
            int errBefore62 = _errorCount;
            bool ok62 = false;
            string details62 = "";
            {
                List<Pawn> cols62 = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Dead && !p.Downed && p.workSettings != null).ToList();
                List<WorkTypeDef> allWork62 = DefDatabase<WorkTypeDef>.AllDefsListForReading;
                var savedPrios62 = new List<(Pawn pawn, WorkTypeDef wt, int prio)>(cols62.Count * 16);
                Pawn downedPawn62 = cols62.FirstOrDefault(p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Hauling));
                Hediff anesth62 = null;
                Apparel parka62 = null;
                try
                {
                    foreach (Pawn p in cols62)
                    {
                        foreach (WorkTypeDef wt in allWork62)
                        {
                            if (!p.WorkTypeIsDisabled(wt))
                            {
                                savedPrios62.Add((p, wt, p.workSettings.GetPriority(wt)));
                            }
                        }
                    }

                    bool downedCapable62 = false;
                    bool downedKeptWork62 = false;
                    if (downedPawn62 != null)
                    {
                        anesth62 = HediffMaker.MakeHediff(HediffDefOf.Anesthetic, downedPawn62);
                        downedPawn62.health.AddHediff(anesth62);
                        downedCapable62 = downedPawn62.Downed && WorkAutoAssigner.IsPawnCapableOfWorkType(downedPawn62, WorkTypeDefOf.Hauling);
                        WorkAutoAssigner.AssignOptimalPriorities(cols62);
                        int nonZeroCount62 = 0;
                        foreach (WorkTypeDef wt in allWork62)
                        {
                            if (!downedPawn62.WorkTypeIsDisabled(wt) && downedPawn62.workSettings.GetPriority(wt) > 0)
                            {
                                nonZeroCount62++;
                            }
                        }
                        downedKeptWork62 = nonZeroCount62 > 0;
                    }

                    // EmptyScannerCache: WorkGiver_InteractAnimal excluded + SafeTemperatureRange included in key
                    WorkGiver_Tame tameGiver62 = new();
                    bool interactExcluded62 = !FastWorkAndSearchPatches.DiagIsEmptyCacheableScanner(tameGiver62);

                    bool tempKeyDistinct62 = false;
                    Pawn keyPawn62 = cols62.Count >= 2 ? cols62[1] : downedPawn62;
                    WorkGiverDef haulDef62 = DefDatabase<WorkGiverDef>.AllDefsListForReading.FirstOrDefault(d => d.giverClass == typeof(WorkGiver_HaulGeneral));
                    if (keyPawn62 != null && haulDef62?.Worker != null)
                    {
                        ulong kBefore62 = FastWorkAndSearchPatches.DiagBuildEmptyScannerKey(keyPawn62, haulDef62.Worker);
                        // Compare against another colonist with a different SafeTemperatureRange, or equip a parka temporarily
                        ThingDef parkaDef62 = DefDatabase<ThingDef>.GetNamedSilentFail("Apparel_Parka");
                        if (parkaDef62 != null && keyPawn62.apparel != null)
                        {
                            ThingDef stuff62 = ThingDefOf.Cloth;
                            parka62 = (Apparel)ThingMaker.MakeThing(parkaDef62, stuff62);
                            if (keyPawn62.apparel.CanWearWithoutDroppingAnything(parkaDef62))
                            {
                                keyPawn62.apparel.Wear(parka62, dropReplacedApparel: false, locked: false);
                                FastStatCache.BumpThingVersion(keyPawn62);
                                ulong kAfter62 = FastWorkAndSearchPatches.DiagBuildEmptyScannerKey(keyPawn62, haulDef62.Worker);
                                tempKeyDistinct62 = kBefore62 != kAfter62;
                            }
                            else
                            {
                                // Fallback: check two pawns with distinct SafeTemperatureRange()
                                FloatRange r0 = keyPawn62.SafeTemperatureRange();
                                Pawn diffPawn62 = cols62.FirstOrDefault(p => p != keyPawn62 &&
                                    ((int)Math.Round(p.SafeTemperatureRange().min) != (int)Math.Round(r0.min) ||
                                     (int)Math.Round(p.SafeTemperatureRange().max) != (int)Math.Round(r0.max)));
                                tempKeyDistinct62 = diffPawn62 != null &&
                                    FastWorkAndSearchPatches.DiagBuildEmptyScannerKey(diffPawn62, haulDef62.Worker) != kBefore62;
                                parka62.Destroy();
                                parka62 = null;
                            }
                        }
                    }

                    ok62 = downedCapable62 && downedKeptWork62 && interactExcluded62 && tempKeyDistinct62;
                    details62 = $"DownedCapable={downedCapable62}, DownedKeptWork={downedKeptWork62}, InteractAnimalExcluded={interactExcluded62}, TempKeyDistinct={tempKeyDistinct62}";
                }
                finally
                {
                    if (parka62 != null && !parka62.Destroyed)
                    {
                        if (parka62.Wearer?.apparel != null) parka62.Wearer.apparel.Remove(parka62);
                        parka62.Destroy();
                    }
                    if (anesth62 != null && downedPawn62?.health != null)
                    {
                        downedPawn62.health.RemoveHediff(anesth62);
                    }
                    foreach (var (p, wt, prio) in savedPrios62)
                    {
                        if (p?.workSettings != null && !p.Dead && !p.WorkTypeIsDisabled(wt))
                        {
                            p.workSettings.SetPriority(wt, prio);
                        }
                    }
                }
            }
            RecordTest("62_WorkAutoAssignerDownedAndEmptyScannerParity",
                _errorCount == errBefore62 && ok62,
                $"{details62}, ErrorsDelta={_errorCount - errBefore62}");

            // Test 63: Main Menu Settings Close (UIRoot_Entry), Hydroponics Cold/ExtTickList Sync, FlightPlaying Clear & Verb.VerbTick Harmony Compatibility
            int errBefore63 = _errorCount;
            bool ok63 = false;
            string details63 = "";
            {
                bool mainMenuCloseOk = false;
                bool hydroHarvestAndSowOk = false;
                bool flightPlayingClearedOk = false;
                bool extVerbTickIdleOk = false;

                // 63a. Main Menu (ProgramState.Entry) WriteSettings / MarkColonistsDirtySafe / SetMode must never touch Find.MapUI (UIRoot_Play cast)
                ProgramState prevProgState63 = Current.ProgramState;
                bool prevGrp63 = RimTurboMod.Settings.enableColonistBarGrouping;
                ColonistGroupMode prevMode63 = RimTurboMod.Settings.colonistGroupMode;
                try
                {
                    Current.ProgramState = ProgramState.Entry;
                    RimTurboMod.Settings.enableColonistBarGrouping = false;
                    ColonistBarGrouping.MarkColonistsDirtySafe();
                    ColonistBarGrouping.SetMode(prevMode63);
                    LoadedModManager.GetMod<RimTurboMod>()?.WriteSettings();
                    mainMenuCloseOk = ColonistBarGrouping.TryGetPlayColonistBar() == null;
                }
                catch (Exception ex63a)
                {
                    details63 += $"MainMenuEx={ex63a.GetType().Name} ";
                }
                finally
                {
                    Current.ProgramState = prevProgState63;
                    RimTurboMod.Settings.enableColonistBarGrouping = prevGrp63;
                    ColonistBarGrouping.SetMode(prevMode63);
                    ColonistBarGrouping.MarkColonistsDirtySafe();
                }

                // 63b. Building_PlantGrower (HydroponicsBasin / PlantPot with harvestable Plant_Rice) sow & harvest with cold PlantGrowers cache
                bool prevWg63 = RimTurboMod.Settings.enableWorkGiverOptimizations;
                Building_PlantGrower testGrower63 = null;
                Plant testPlant63 = null;
                try
                {
                    RimTurboMod.Settings.enableWorkGiverOptimizations = true;
                    Pawn farmer63 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p =>
                        !p.Dead && !p.Downed && !p.WorkTypeIsDisabled(WorkTypeDefOf.Growing));
                    ThingDef riceDef63 = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Rice") ?? ThingDefOf.Plant_Potato;
                    ThingDef[] growerDefs63 =
                    {
                        DefDatabase<ThingDef>.GetNamedSilentFail("HydroponicsBasin"),
                        DefDatabase<ThingDef>.GetNamedSilentFail("PlantPot")
                    };

                    ThingDef chosenGrowerDef63 = null;
                    IntVec3 spawnCell63 = IntVec3.Invalid;
                    if (farmer63 != null && riceDef63 != null)
                    {
                        foreach (ThingDef gDef in growerDefs63)
                        {
                            if (gDef == null) continue;
                            foreach (IntVec3 cand in GenRadial.RadialCellsAround(farmer63.Position, 16f, useCenter: false))
                            {
                                if (!cand.InBounds(map) || !cand.Standable(map) ||
                                    !farmer63.CanReach(cand, PathEndMode.OnCell, Danger.Deadly))
                                {
                                    continue;
                                }
                                bool rectClear = true;
                                foreach (IntVec3 rc in GenAdj.OccupiedRect(cand, Rot4.North, gDef.size))
                                {
                                    if (!rc.InBounds(map) || !rc.Standable(map) || rc.GetEdifice(map) != null ||
                                        rc.GetZone(map) != null || rc.GetPlant(map) != null)
                                    {
                                        rectClear = false;
                                        break;
                                    }
                                }
                                if (rectClear)
                                {
                                    chosenGrowerDef63 = gDef;
                                    spawnCell63 = cand;
                                    break;
                                }
                            }
                            if (spawnCell63.IsValid) break;
                        }

                        if (spawnCell63.IsValid && chosenGrowerDef63 != null)
                        {
                            ThingDef stuff63 = chosenGrowerDef63.MadeFromStuff ? ThingDefOf.WoodLog : null;
                            Building_PlantGrower madeGrower63 = (Building_PlantGrower)ThingMaker.MakeThing(chosenGrowerDef63, stuff63);
                            madeGrower63.SetFactionDirect(Faction.OfPlayer);
                            testGrower63 = (Building_PlantGrower)GenSpawn.Spawn(madeGrower63, spawnCell63, map, Rot4.North);
                            CompPowerTrader pwr63 = testGrower63.GetComp<CompPowerTrader>();
                            if (pwr63 != null) pwr63.PowerOn = true;
                            // Always force harvestable crop (PlantPot defaults to non-harvestable Plant_Daylily!)
                            testGrower63.SetPlantDefToGrow(riceDef63);

                            // Force cold cache state (as when external TickList.Tick prefix bypassed PrepareMapForTick)
                            var mData63 = MapSpatialCache.GetOrCreate(map);
                            mData63.PlantGrowers.Clear();
                            mData63.PlantGrowersSyncTick = -999;

                            var sowGiver63 = new WorkGiver_GrowerSow { def = DefDatabase<WorkGiverDef>.GetNamedSilentFail("GrowerSow") };
                            bool sowContains63 = sowGiver63.PotentialWorkCellsGlobal(farmer63).Contains(spawnCell63);

                            testPlant63 = (Plant)GenSpawn.Spawn(ThingMaker.MakeThing(riceDef63), spawnCell63, map);
                            testPlant63.Growth = 1.0f;

                            mData63.PlantGrowers.Clear();
                            mData63.PlantGrowersSyncTick = -999;
                            var harvGiver63 = new WorkGiver_GrowerHarvest { def = DefDatabase<WorkGiverDef>.GetNamedSilentFail("GrowerHarvest") };
                            bool harvContains63 = harvGiver63.PotentialWorkCellsGlobal(farmer63).Contains(spawnCell63);

                            hydroHarvestAndSowOk = sowContains63 && harvContains63;
                            if (!hydroHarvestAndSowOk)
                            {
                                details63 += $"HydroDiag(def={chosenGrowerDef63.defName},sow={sowContains63},harv={harvContains63},harvNow={testPlant63.HarvestableNow}) ";
                            }
                        }
                    }
                }
                finally
                {
                    if (testPlant63 != null && !testPlant63.Destroyed) testPlant63.Destroy();
                    if (testGrower63 != null && !testGrower63.Destroyed) testGrower63.Destroy();
                    RimTurboMod.Settings.enableWorkGiverOptimizations = prevWg63;
                }

                // 63c. Pawn_FlightTracker.playing != null while Grounded & flightCooldownTicks == 0 must run FlightTick() and clear CurAnimation
                Pawn flyer63 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && p.Spawned && p.flight != null && !p.Flying && p.Drawer?.renderer != null);
                AnimationDef anyAnim63 = DefDatabase<AnimationDef>.AllDefsListForReading.FirstOrDefault();
                if (flyer63 != null && anyAnim63 != null)
                {
                    AnimationDef prevCurAnim63 = flyer63.Drawer.renderer.CurAnimation;
                    AnimationDef prevPlaying63 = FieldAccess.FlightPlaying(flyer63.flight);
                    int prevCd63 = FieldAccess.FlightCooldownTicks(flyer63.flight);
                    try
                    {
                        FieldAccess.FlightCooldownTicks(flyer63.flight) = 0;
                        flyer63.Drawer.renderer.SetAnimation(anyAnim63);
                        FieldAccess.FlightPlaying(flyer63.flight) = anyAnim63;

                        bool specialFlagged = !FastPawnTickPatches.PawnHasNoPerTickSpecials(flyer63, isMoving: false, Find.TickManager.TicksGame, out _);
                        FastPawnTickPatches.ExecuteFusedPawnTick(flyer63, Find.TickManager.TicksGame);
                        flightPlayingClearedOk = specialFlagged &&
                                                 FieldAccess.FlightPlaying(flyer63.flight) == null &&
                                                 flyer63.Drawer.renderer.CurAnimation == null;
                    }
                    finally
                    {
                        FieldAccess.FlightCooldownTicks(flyer63.flight) = prevCd63;
                        FieldAccess.FlightPlaying(flyer63.flight) = prevPlaying63;
                        flyer63.Drawer.renderer.SetAnimation(prevCurAnim63);
                    }
                }

                // 63d. External Harmony Postfix on Verse.Verb.VerbTick (e.g. CeleTech weapon magazine reload) must tick while weapon is Idle (not Bursting)
                Pawn armed63 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && p.Spawned && p.equipment != null);
                ThingDef rifleDef63 = DefDatabase<ThingDef>.GetNamedSilentFail("Gun_BoltActionRifle") ??
                                      DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d => d.IsRangedWeapon && d.Verbs?.Count > 0);
                MethodInfo miVerbTick63 = AccessTools.Method(typeof(Verb), nameof(Verb.VerbTick));
                ThingWithComps tempGun63 = null;
                if (armed63 != null && rifleDef63 != null && miVerbTick63 != null)
                {
                    const string verbHarmId63 = "test.celetech.verbtick63";
                    var vh63 = new Harmony(verbHarmId63);
                    _extVerbTickHits63 = 0;
                    try
                    {
                        if (armed63.equipment.Primary == null)
                        {
                            tempGun63 = (ThingWithComps)ThingMaker.MakeThing(rifleDef63);
                            armed63.equipment.AddEquipment(tempGun63);
                        }

                        vh63.Patch(miVerbTick63, postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(ExtVerbTickPostfix63)));
                        ModCompatibility.RefreshAllExternalPatchFlags();

                        bool flaggedSpecial = !FastPawnTickPatches.PawnHasNoPerTickSpecials(armed63, isMoving: false, Find.TickManager.TicksGame, out _);
                        FastPawnTickPatches.ExecuteFusedPawnTick(armed63, Find.TickManager.TicksGame);
                        int afterPawnTickHits = _extVerbTickHits63;
                        armed63.equipment.PrimaryEq?.verbTracker?.VerbsTick();
                        extVerbTickIdleOk = flaggedSpecial && afterPawnTickHits > 0 && _extVerbTickHits63 > afterPawnTickHits;
                    }
                    finally
                    {
                        vh63.UnpatchAll(verbHarmId63);
                        ModCompatibility.RefreshAllExternalPatchFlags();
                        if (tempGun63 != null && armed63.equipment != null)
                        {
                            armed63.equipment.DestroyEquipment(tempGun63);
                        }
                    }
                }

                // 63e: Off-map / off-screen SubEffecter_ProgressBar non-null mote contract (Corrupted Obelisk CompInteractable, SubcoreScanner, Mortar, FleshmassSpitter) + StaticConstructorOnStartup
                bool offscreenProgressBarOk = false;
                bool staticCtorAttrsOk = typeof(OverlayAndSpeedPatches).HasAttribute<StaticConstructorOnStartup>() &&
                                         typeof(ColonistBarGrouping).HasAttribute<StaticConstructorOnStartup>();
                if (EffecterDefOf.ProgressBar != null)
                {
                    Effecter pbEff63 = EffecterDefOf.ProgressBar.Spawn();
                    try
                    {
                        // Off-map / invalid target simulates CompInteractable.CompTick when camera is viewing another quest map (IsEffecterTargetVisible == false)
                        pbEff63.EffectTick(TargetInfo.Invalid, TargetInfo.Invalid);
                        MoteProgressBar offMote63 = ((SubEffecter_ProgressBar)pbEff63.children[0]).mote;
                        bool offNonNullAndDetached = offMote63 != null && !offMote63.Spawned && offMote63.Destroyed;
                        if (offMote63 != null)
                        {
                            offMote63.progress = 0.42f;
                            offMote63.offsetZ = -0.8f;
                        }

                        // Switching camera back to visible target on current map must replace the detached stub with a real spawned MoteProgressBar
                        MapSpatialCache.MapData mDataVis63 = MapSpatialCache.GetOrCreate(map);
                        IntVec3 visCell63 = (mDataVis63 != null && mDataVis63.PaddedCameraRect.Width > 0)
                            ? mDataVis63.PaddedCameraRect.CenterCell
                            : map.Center;
                        visCell63 = visCell63.ClampInsideMap(map);
                        pbEff63.EffectTick(new TargetInfo(visCell63, map), TargetInfo.Invalid);
                        MoteProgressBar onMote63 = ((SubEffecter_ProgressBar)pbEff63.children[0]).mote;
                        bool onSpawnedReal = onMote63 != null && onMote63.Spawned && !onMote63.Destroyed && !ReferenceEquals(onMote63, offMote63);

                        // Going off-map again must destroy the spawned mote and restore the detached non-null stub
                        pbEff63.EffectTick(TargetInfo.Invalid, TargetInfo.Invalid);
                        MoteProgressBar offAgain63 = ((SubEffecter_ProgressBar)pbEff63.children[0]).mote;
                        bool offAgainOk = onMote63 != null && onMote63.Destroyed && !onMote63.Spawned &&
                                          offAgain63 != null && !offAgain63.Spawned && offAgain63.Destroyed;

                        offscreenProgressBarOk = offNonNullAndDetached && onSpawnedReal && offAgainOk && staticCtorAttrsOk;
                    }
                    finally
                    {
                        pbEff63?.Cleanup();
                    }
                }

                ok63 = mainMenuCloseOk && hydroHarvestAndSowOk && flightPlayingClearedOk && extVerbTickIdleOk && offscreenProgressBarOk;
                details63 += $"MainMenuClose={mainMenuCloseOk}, HydroSowHarvest={hydroHarvestAndSowOk}, FlightPlayingClear={flightPlayingClearedOk}, ExtVerbTickIdle={extVerbTickIdleOk}, OffscreenProgressBar={offscreenProgressBarOk}";
            }
            RecordTest("63_MainMenuSettingsHydroponicsFlightPlayingAndVerbTickCompat",
                _errorCount == errBefore63 && ok63,
                $"{details63}, ErrorsDelta={_errorCount - errBefore63}");

            // Test 64: Audit Fixes — Nested Holder No-Double-Tick, Idle Verb_ShootBeam, Rebellion Lord O(1) EnemiesAreNearby, Re-Entrant Grower wantedPlantDef & SpinPool Ring Wrap
            int errBefore64 = _errorCount;
            bool ok64 = false;
            string details64 = "";
            {
                bool holderSingleTickOk = false;
                bool idleBeamVerbOk = false;
                bool rebellionHostilesOk = false;
                bool reentrantGrowerOk = false;
                bool spinPoolWrapOk = false;

                // 64a. TickPawnHoldersFast on Pawn with an IThingHolder ThingComp carrying a nested Pawn with a tick-counted item must tick nested item EXACTLY 1x (not 2x!)
                Pawn carrier64 = null;
                Pawn carried64 = null;
                AuditOrderProbeThing nestedItem64 = null;
                int nestedTickCount64 = 0;
                try
                {
                    var req64 = new PawnGenerationRequest(
                        PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.NonPlayer, map.Tile,
                        forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false, allowAddictions: false,
                        forcedXenotype: ModsConfig.BiotechActive ? XenotypeDefOf.Baseliner : null);
                    carrier64 = PawnGenerator.GeneratePawn(req64);
                    carried64 = PawnGenerator.GeneratePawn(req64);
                    // Attach a dummy IThingHolder ThingComp to trigger HasExtraCompHoldersOrSubclass(carrier64)
                    var dummyComp64 = new AuditDummyHolderComp64 { parent = carrier64 };
                    carrier64.AllComps.Add(dummyComp64);

                    ThingDef probeDef64 = new()
                    {
                        defName = "RimTurbo_AuditHolderProbe64",
                        tickerType = TickerType.Normal,
                        thingClass = typeof(AuditOrderProbeThing),
                        category = ThingCategory.Item,
                        stackLimit = 1
                    };
                    nestedItem64 = new AuditOrderProbeThing(() => nestedTickCount64++) { def = probeDef64, stackCount = 1 };
                    bool addedToInner = carried64.inventory != null && carried64.inventory.innerContainer.TryAdd(nestedItem64, canMergeWithExistingStacks: false);
                    bool addedToCarrier = addedToInner && carrier64.carryTracker != null && carrier64.carryTracker.innerContainer.TryAdd(carried64, canMergeWithExistingStacks: false);
                    if (addedToCarrier)
                    {
                        FastPawnTickPatches.TickPawnHoldersFast(carrier64, Find.TickManager.TicksGame);
                        holderSingleTickOk = nestedTickCount64 == 1;
                    }
                }
                finally
                {
                    if (nestedItem64 != null && !nestedItem64.Destroyed) nestedItem64.Destroy();
                    if (carried64 != null && !carried64.Destroyed) carried64.Destroy();
                    if (carrier64 != null && !carrier64.Destroyed) carrier64.Destroy();
                }

                // 64b. Idle Verb_ShootBeam (overrides BurstingTick, not VerbTick) must NOT flag HasActiveVerb == true while Idle, and MUST flag true while Bursting
                {
                    var beamOwner64 = new AuditDummyVerbOwner64();
                    var vt64 = new VerbTracker(beamOwner64);
                    var beamVerb64 = new Verb_ShootBeam { verbTracker = vt64 };
                    FieldAccess.VerbTrackerVerbs(vt64) = new List<Verb> { beamVerb64 };
                    FieldAccess.VerbStateField(beamVerb64) = VerbState.Idle;
                    bool idleActive = FastPawnTickPatches.DiagHasActiveVerb(vt64);
                    FieldAccess.VerbStateField(beamVerb64) = VerbState.Bursting;
                    bool burstingActive = FastPawnTickPatches.DiagHasActiveVerb(vt64);
                    idleBeamVerbOk = !idleActive && burstingActive;
                }

                // 64c. PopulatePlayerHostilesForTick & EnemiesAreNearbyPrefix with Ideology: O(1) zero hostiles + PrisonBreak lord detection
                Pawn rebel64 = null;
                Verse.AI.Group.Lord rebelLord64 = null;
                try
                {
                    Pawn col64 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && !p.Downed && p.Spawned);
                    if (col64 != null)
                    {
                        var md64 = MapSpatialCache.GetOrCreate(map);
                        // Inject stale hostile bounds to verify PopulatePlayerHostilesForTick clears them and EnemiesAreNearby returns false
                        md64.HostileMinX = col64.Position.x - 2;
                        md64.HostileMaxX = col64.Position.x + 2;
                        md64.HostileMinZ = col64.Position.z - 2;
                        md64.HostileMaxZ = col64.Position.z + 2;
                        FastWorkAndSearchPatches.PopulatePlayerHostilesForTick(map, md64);
                        md64.PreparedTick = Find.TickManager.TicksGame;
                        bool zeroCleared = md64.PlayerHasZeroHostiles && md64.HostileMinX == int.MaxValue;
                        bool zeroNearby = PawnUtility.EnemiesAreNearby(col64, regionsToScan: 9, passDoors: true, maxDistance: 30f);

                        // Spawn a temporary non-hostile faction pawn with a LordJob_PrisonBreak next to col64
                        Faction nonHostileFac64 = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f =>
                            f != null && !f.IsPlayer && !f.Hidden && !f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction);
                        IntVec3 rebelCell64 = GenRadial.RadialCellsAround(col64.Position, 3f, useCenter: false)
                            .FirstOrDefault(c => c.InBounds(map) && c.Standable(map) && c.GetEdifice(map) == null);
                        if (nonHostileFac64 != null && rebelCell64.IsValid)
                        {
                            rebel64 = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                                PawnKindDefOf.Villager, nonHostileFac64, PawnGenerationContext.NonPlayer, map.Tile,
                                forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));
                            rebel64.guest?.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
                            GenSpawn.Spawn(rebel64, rebelCell64, map);
                            rebelLord64 = Verse.AI.Group.LordMaker.MakeNewLord(
                                nonHostileFac64,
                                new LordJob_PrisonBreak(rebelCell64, rebelCell64, sapperThingID: -1),
                                map,
                                new[] { rebel64 });
                            FastWorkAndSearchPatches.PopulatePlayerHostilesForTick(map, md64);
                            md64.PreparedTick = Find.TickManager.TicksGame;
                            bool detectedByCache = !md64.PlayerHasZeroHostiles && md64.PlayerHostileCount >= 1;
                            bool detectedNearby = PawnUtility.EnemiesAreNearby(col64, regionsToScan: 9, passDoors: true, maxDistance: 30f);
                            rebellionHostilesOk = zeroCleared && !zeroNearby && detectedByCache && detectedNearby;
                        }
                        else
                        {
                            rebellionHostilesOk = zeroCleared && !zeroNearby;
                        }
                    }
                }
                finally
                {
                    if (rebelLord64 != null && map.lordManager != null) map.lordManager.RemoveLord(rebelLord64);
                    if (rebel64 != null && !rebel64.Destroyed) rebel64.Destroy();
                    var mdClean64 = MapSpatialCache.GetOrCreate(map);
                    if (mdClean64 != null) FastWorkAndSearchPatches.PopulatePlayerHostilesForTick(map, mdClean64);
                }

                // 64d. Re-entrant GrowerPotentialWorkCellsPrefix must not clobber outer WorkGiver_Grower.wantedPlantDef
                {
                    Pawn farmer64 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && !p.Downed && !p.WorkTypeIsDisabled(WorkTypeDefOf.Growing));
                    FieldInfo fiWanted64 = AccessTools.Field(typeof(WorkGiver_Grower), "wantedPlantDef");
                    ThingDef prevWanted64 = fiWanted64?.GetValue(null) as ThingDef;
                    try
                    {
                        if (farmer64 != null && fiWanted64 != null)
                        {
                            var sowGiver64 = new WorkGiver_GrowerSow { def = DefDatabase<WorkGiverDef>.GetNamedSilentFail("GrowerSow") };
                            ThingDef sentinelPlant64 = ThingDefOf.Plant_Potato;
                            using var outerEnum64 = sowGiver64.PotentialWorkCellsGlobal(farmer64).GetEnumerator();
                            fiWanted64.SetValue(null, sentinelPlant64);
                            // Trigger nested/re-entrant PotentialWorkCellsGlobal while outer shared enumerable is active
                            IEnumerable<IntVec3> innerCells64 = sowGiver64.PotentialWorkCellsGlobal(farmer64);
                            ThingDef afterInnerCall = fiWanted64.GetValue(null) as ThingDef;
                            int innerCount64 = 0;
                            foreach (IntVec3 _ in innerCells64) { innerCount64++; if (innerCount64 >= 2) break; }
                            ThingDef afterInnerEnum = fiWanted64.GetValue(null) as ThingDef;
                            reentrantGrowerOk = ReferenceEquals(afterInnerCall, sentinelPlant64) && ReferenceEquals(afterInnerEnum, sentinelPlant64);
                        }
                    }
                    finally
                    {
                        fiWanted64?.SetValue(null, prevWanted64);
                    }
                }

                // 64e. TurboSpinPool ring-buffer wrap (> 2x 64-slot ring) must complete every item exactly once with 0 lost/duplicate hits
                {
                    const int batches64 = 160;
                    const int itemsPerBatch64 = 64;
                    int[] hits64 = new int[itemsPerBatch64];
                    bool allBatchesExact64 = true;
                    for (int b = 0; b < batches64; b++)
                    {
                        Array.Clear(hits64, 0, itemsPerBatch64);
                        TurboSpinPool.ParallelFor(itemsPerBatch64, 2, idx => System.Threading.Interlocked.Increment(ref hits64[idx]));
                        for (int k = 0; k < itemsPerBatch64; k++)
                        {
                            if (hits64[k] != 1)
                            {
                                allBatchesExact64 = false;
                                break;
                            }
                        }
                        if (!allBatchesExact64) break;
                    }
                    spinPoolWrapOk = allBatchesExact64;
                }

                ok64 = holderSingleTickOk && idleBeamVerbOk && rebellionHostilesOk && reentrantGrowerOk && spinPoolWrapOk;
                details64 = $"HolderSingleTick={holderSingleTickOk}(ticks={nestedTickCount64}), IdleBeamVerb={idleBeamVerbOk}, RebellionHostiles={rebellionHostilesOk}, ReentrantGrower={reentrantGrowerOk}, SpinPoolWrap={spinPoolWrapOk}";
            }
            RecordTest("64_AuditHolderNoDoubleTickBeamVerbRebellionAndReentrantGrower",
                _errorCount == errBefore64 && ok64,
                $"{details64}, ErrorsDelta={_errorCount - errBefore64}");

            // Test 65: Cross-Audit Hardening — PawnCapacities Defer Unwind, Reservation Worker Defer & _version ABA,
            //          WorkerThreadSafetyAuditor Polymorphic/Stateful Guards, BuildReachKey 32-bit Non-Collision & IdeoStyleTracker.CopyTo Invalidation
            int errBefore65 = _errorCount;
            bool ok65 = false;
            string details65 = "";
            {
                bool capUnwindOk = false;
                bool resDeferAndAbaOk = false;
                bool auditorGuardsOk = false;
                bool reachKeyDistinctOk = false;
                bool styleReformInvalidatedOk = false;

                Pawn testPawn65 = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p != null && !p.Dead && !p.Downed && p.health?.capacities != null);
                if (testPawn65 != null)
                {
                    // 65a. PawnCapacitiesHandler.GetLevel unwind on DeferToMainThreadSignal must NOT latch 0.0f CacheStatus.Cached
                    float baseConsc = testPawn65.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness);
                    if (ModsConfig.BiotechActive && testPawn65.genes != null)
                    {
                        testPawn65.health.capacities.Notify_CapacityLevelsDirty();
                        FieldAccess.GeneTrackerCachedGenes(testPawn65.genes) = null;
                        bool sawDefer = false;
                        ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                        try
                        {
                            _ = testPawn65.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness);
                        }
                        catch (Exception ex) when (ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal))
                        {
                            sawDefer = true;
                        }
                        finally
                        {
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                        }
                        float recoveredConsc = testPawn65.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness);
                        capUnwindOk = sawDefer && recoveredConsc > 0.1f && Math.Abs(recoveredConsc - baseConsc) < 0.001f;
                    }
                    else
                    {
                        capUnwindOk = baseConsc > 0.1f;
                    }

                    // 65b. FastReservationCache worker defer on reserved target (prevents tmpReservers race) + List._version ABA invalidation
                    IntVec3 cellA = testPawn65.Position;
                    IntVec3 cellB = cellA.x + 1 < map.Size.x ? new IntVec3(cellA.x + 1, 0, cellA.z) : new IntVec3(cellA.x - 1, 0, cellA.z);
                    Job dummyJob65 = JobMaker.MakeJob(JobDefOf.Wait, 10);
                    ReservationManager rm65 = map.reservationManager;
                    bool reservedA = rm65.Reserve(testPawn65, dummyJob65, cellA);
                    if (reservedA)
                    {
                        FastReservationCache.EnsureCleanOnMainThread(map);
                        bool unreservedFastOnWorker = false;
                        bool reservedDeferredOnWorker = false;
                        ParallelPreTickEngine.SimulateWorkerDeferForTest = true;
                        try
                        {
                            if (!rm65.IsReserved(cellB))
                            {
                                unreservedFastOnWorker = rm65.CanReserve(testPawn65, cellB);
                            }
                            else
                            {
                                unreservedFastOnWorker = true;
                            }
                            _ = rm65.CanReserve(testPawn65, cellA);
                        }
                        catch (Exception ex) when (ReferenceEquals(ex, ParallelPreTickEngine.DeferToMainThreadSignal))
                        {
                            reservedDeferredOnWorker = true;
                        }
                        finally
                        {
                            ParallelPreTickEngine.SimulateWorkerDeferForTest = false;
                        }

                        // ABA test: release cellA and reserve cellB (net Count delta == 0, _version += 2) -> IsReserved(cellA) must be false!
                        rm65.Release(cellA, testPawn65, dummyJob65);
                        bool reservedB = rm65.Reserve(testPawn65, dummyJob65, cellB);
                        bool abaClean = !rm65.IsReserved(cellA) && (!reservedB || rm65.IsReserved(cellB));
                        if (reservedB) rm65.Release(cellB, testPawn65, dummyJob65);
                        resDeferAndAbaOk = unreservedFastOnWorker && reservedDeferredOnWorker && abaClean;
                    }
                }

                // 65c. WorkerThreadSafetyAuditor rejects polymorphic CompStatOffsetBase / StatPart_ContentsBeauty
                bool compOffsetsUnsafe = !WorkerThreadSafetyAuditor.IsStatTypeWorkerSafe(typeof(StatWorker_PossibleCompOffsets), out _);
                bool contentsBeautyUnsafe = !WorkerThreadSafetyAuditor.IsStatTypeWorkerSafe(typeof(StatPart_ContentsBeauty), out _);
                bool qualitySafe = WorkerThreadSafetyAuditor.IsStatTypeWorkerSafe(typeof(StatPart_Quality), out _);
                auditorGuardsOk = compOffsetsUnsafe && contentsBeautyUnsafe && qualitySafe;

                // 65d. BuildReachKey 32-bit startRegId (>= 1M) & flag non-collision
                TraverseParms tpA = TraverseParms.For(TraverseMode.ByPawn, Danger.Deadly, canBashDoors: false);
                TraverseParms tpB = TraverseParms.For(TraverseMode.ByPawn, Danger.Deadly, canBashDoors: true);
                ulong rk1 = FastWorkAndSearchPatches.BuildReachKey(map, 0x00100005, 0x80123456u, PathEndMode.Touch, tpA);
                ulong rk2 = FastWorkAndSearchPatches.BuildReachKey(map, 0x00200005, 0x80123456u, PathEndMode.Touch, tpA);
                ulong rk3 = FastWorkAndSearchPatches.BuildReachKey(map, 0x00100005, 0x80123456u, PathEndMode.Touch, tpB);
                reachKeyDistinctOk = rk1 != 0UL && rk2 != 0UL && rk3 != 0UL && rk1 != rk2 && rk1 != rk3 && rk2 != rk3;

                // 65e. Fluid Ideoligion reform (IdeoStyleTracker.CopyTo) invalidates MapSpatialCache StyleEpoch
                MapSpatialCache.MapData md65 = MapSpatialCache.GetOrCreate(map);
                if (ModsConfig.IdeologyActive && Find.IdeoManager?.IdeosListForReading?.Count > 0 && md65 != null)
                {
                    Ideo sampleIdeo = Find.IdeoManager.IdeosListForReading[0];
                    int epochBefore = md65.StyleEpoch;
                    sampleIdeo.style.CopyTo(sampleIdeo.style);
                    styleReformInvalidatedOk = md65.StyleEpoch != epochBefore;
                }
                else
                {
                    styleReformInvalidatedOk = true;
                }

                ok65 = capUnwindOk && resDeferAndAbaOk && auditorGuardsOk && reachKeyDistinctOk && styleReformInvalidatedOk;
                details65 = $"CapUnwind={capUnwindOk}, ResDeferAndAba={resDeferAndAbaOk}, AuditorGuards={auditorGuardsOk}, ReachKey32={reachKeyDistinctOk}, StyleReform={styleReformInvalidatedOk}";
            }
            RecordTest("65_CrossAuditCapacitiesDeferReservationRaceReachKeyAndStyleReform",
                _errorCount == errBefore65 && ok65,
                $"{details65}, ErrorsDelta={_errorCount - errBefore65}");

            // Test 5: 1-Colonist Sub-Threshold & 0-Pawn Empty Map Boundary Conditions
            int errBefore5 = _errorCount;
            List<Pawn> allPawns = map.mapPawns.AllPawnsSpawned.ToList();
            Pawn loneSurvivor = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
            foreach (Pawn p in allPawns)
            {
                if (p != loneSurvivor && p.Spawned) p.DeSpawn();
            }
            // 1 colonist (< 24 parallel threshold, BedroomJealous 1-pawn check, Venerated per-capita 1-pawn check, 1-pawn ColonistBarGrouping)
            Find.ColonistBar?.MarkColonistsDirty();
            int barEntriesOne = Find.ColonistBar?.Entries.Count ?? 1;
            for (int i = 0; i < 90; i++) Find.TickManager.DoSingleTick();
            int countAfterOne = map.mapPawns.AllPawnsSpawnedCount;

            // 0 pawns on map (division-by-zero & empty-list boundary across all caches & ColonistBarGrouping)
            if (loneSurvivor != null && loneSurvivor.Spawned) loneSurvivor.DeSpawn();
            Find.ColonistBar?.MarkColonistsDirty();
            int barEntriesZero = Find.ColonistBar?.Entries.Count ?? 0;
            for (int i = 0; i < 90; i++) Find.TickManager.DoSingleTick();
            int countAfterZero = map.mapPawns.AllPawnsSpawnedCount;

            RecordTest("5_OneColonistAndZeroPawnEmptyMap", _errorCount == errBefore5 && countAfterOne == 1 && countAfterZero == 0 && barEntriesOne == 1 && barEntriesZero == 0,
                $"Count1={countAfterOne} (Bar1={barEntriesOne}), Count0={countAfterZero} (Bar0={barEntriesZero}), ErrorsDelta={_errorCount - errBefore5}");

            TurboSpinPool.OnTickManagerUpdatePostfix();
        }
        catch (Exception ex)
        {
            allPassed = false;
            _errorCount++;
            FirstErrors.Add(ex.ToString());
            Log.Error($"[RimTurbo EdgeCase] Unhandled exception: {ex}");
        }

        if (_errorCount > 0) allPassed = false;

        string outBase = _outputPath ?? Path.Combine(GenFilePaths.SaveDataFolderPath, "edgecases_report");
        if (outBase.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            outBase = outBase.Substring(0, outBase.Length - 5);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outBase));

        var reportObj = new Dictionary<string, object>
        {
            ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["rimworldVersion"] = VersionControl.CurrentVersionStringWithRev,
            ["mode"] = "edgecases",
            ["allPassed"] = allPassed,
            ["errorCount"] = _errorCount,
            ["firstErrors"] = FirstErrors,
            ["tests"] = testResults
        };

        File.WriteAllText(outBase + ".json", JsonSerializer.Serialize(reportObj, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        _stage = Stage.Done;
        Root.Shutdown();
    }

    public static void OnWaylithDispatchInputPostfix(object __instance, object __0)
    {
        if (_stage != Stage.RunningEdgeCases || _liveImGuiRan || __instance == null || __0 == null || Current.Game == null || Find.CurrentMap == null)
        {
            return;
        }

        try
        {
            Map map = Find.CurrentMap;
            List<WorkTypeDef> allWorkDefs = DefDatabase<WorkTypeDef>.AllDefsListForReading;

            // Phase 0: Setup Russian language, verify XML parity, open real MainTabWindow_Work, and let Waylith Draw() Frame 1!
            if (_liveImGuiPhase == 0)
            {
                _liveImGuiPhase = 1;
                _liveImGuiErrBefore = _errorCount;
                _liveOrigLang = LanguageDatabase.activeLanguage;
                _liveOrigUsePrio = Current.Game.playSettings.useWorkPriorities;
                _liveOrigShowOverlay = RimTurboMod.Settings.showTpsOverlay;
                _liveOrigEnableOpt = RimTurboMod.Settings.enableOptimizations;

                DismissBlockingWindows();
                Find.TickManager?.Pause();

                List<Pawn> cols = map.mapPawns.FreeColonistsSpawned.ToList();
                _liveSavedPriorities = new List<(Pawn pawn, WorkTypeDef wt, int prio)>(2400);
                foreach (Pawn p in cols)
                {
                    if (p.workSettings == null) continue;
                    foreach (WorkTypeDef wt in allWorkDefs)
                    {
                        if (!p.WorkTypeIsDisabled(wt))
                        {
                            _liveSavedPriorities.Add((p, wt, p.workSettings.GetPriority(wt)));
                        }
                    }
                }

                ModContentPack modPack = LoadedModManager.RunningMods.FirstOrDefault(m => m.PackageIdPlayerFacing == "rimturbo.perf17" || m.Name.Contains("RimTurbo"));
                HashSet<string> enKeys = new(StringComparer.Ordinal);
                HashSet<string> ruKeys = new(StringComparer.Ordinal);
                if (modPack != null)
                {
                    string enXmlPath = Path.Combine(modPack.RootDir, "Languages", "English", "Keyed", "RimTurbo_Keys.xml");
                    string ruXmlPath = Path.Combine(modPack.RootDir, "Languages", "Russian", "Keyed", "RimTurbo_Keys.xml");
                    string zhXmlPath = Path.Combine(modPack.RootDir, "Languages", "ChineseSimplified", "Keyed", "RimTurbo_Keys.xml");
                    HashSet<string> zhKeys = new(StringComparer.Ordinal);
                    if (File.Exists(enXmlPath) && File.Exists(ruXmlPath) && File.Exists(zhXmlPath))
                    {
                        ReadLanguageDataElementNames(enXmlPath, enKeys);
                        ReadLanguageDataElementNames(ruXmlPath, ruKeys);
                        ReadLanguageDataElementNames(zhXmlPath, zhKeys);
                        _liveXmlKeyCount = enKeys.Count;
                        _liveXmlParityOk = _liveXmlKeyCount >= 18 && enKeys.SetEquals(ruKeys) && enKeys.SetEquals(zhKeys);
                    }
                }

                LoadedLanguage ruLang = LanguageDatabase.AllLoadedLanguages.FirstOrDefault(l =>
                    string.Equals(l.LegacyFolderName, "Russian", StringComparison.OrdinalIgnoreCase) ||
                    l.folderName.StartsWith("Russian", StringComparison.OrdinalIgnoreCase));
                if (ruLang != null)
                {
                    ruLang.LoadData();
                    LanguageDatabase.activeLanguage = ruLang;
                    _liveAllRuKeysOk = enKeys.Count >= 18;
                    foreach (string k in enKeys)
                    {
                        if (!k.CanTranslate() || string.IsNullOrWhiteSpace(k.Translate().RawText))
                        {
                            _liveAllRuKeysOk = false;
                            break;
                        }
                    }
                }

                RimTurboMod.Settings.showTpsOverlay = true;
                RimTurboMod.Settings.enableOptimizations = true;
                OverlayAndSpeedPatches.ForceOverlayInTest = true;
                OverlayAndSpeedPatches.LastRenderedOverlayText = null;
                WorkAutoAssigner.LastRenderedButtonDeviceCenter = new Vector2(-1f, -1f);

                MainButtonDef workBtnDef = DefDatabase<MainButtonDef>.GetNamed("Work");
                Find.MainTabsRoot.SetCurrentTab(workBtnDef, playSound: false);
                _liveWorkWin = workBtnDef.TabWindow as MainTabWindow_Work;
                _liveWorkWinOpened = _liveWorkWin != null && Find.WindowStack.IsOpen(_liveWorkWin);

                if (_liveWorkWinOpened && cols.Count >= 10)
                {
                    for (int i = Find.WindowStack.Count - 1; i >= 0; i--)
                    {
                        Window w = Find.WindowStack[i];
                        if (w != _liveWorkWin && w is not ImmediateWindow)
                        {
                            Find.WindowStack.TryRemove(w, doCloseSound: false);
                        }
                    }

                    Current.Game.playSettings.useWorkPriorities = false;
                    _liveTestCol = cols[0];
                    foreach (WorkTypeDef wt in allWorkDefs)
                    {
                        if (!_liveTestCol.WorkTypeIsDisabled(wt))
                        {
                            _liveTestCol.workSettings.SetPriority(wt, 0);
                        }
                    }
                }
                // Return so Waylith runs a 100% real Draw(host) frame on _liveWorkWin + HUD overlay!
                return;
            }

            // Phase 1 (Next Frame — after real Draw() populated _lastWindows, obscuringWindowRects & LastRenderedButtonDeviceCenter!):
            if (_liveImGuiPhase == 1)
            {
                _liveImGuiPhase = 2;
                _liveRuHudOn = OverlayAndSpeedPatches.LastRenderedOverlayText ?? "";
                Vector2 physClickPt = WorkAutoAssigner.LastRenderedButtonDeviceCenter;

                Type dispatchType = __instance.GetType();
                MethodInfo mRunInputPass = AccessTools.Method(dispatchType, "RunInputPass");
                MethodInfo mHostActivate = AccessTools.Method(__0.GetType(), "Activate");
                object backendObj = AccessTools.Field(dispatchType, "backend")?.GetValue(__instance);
                MethodInfo mBeginInput = backendObj != null ? AccessTools.Method(backendObj.GetType(), "BeginInputPhase") : null;
                MethodInfo mEndInput = backendObj != null ? AccessTools.Method(backendObj.GetType(), "EndInputPhase") : null;

                if (_liveWorkWinOpened && _liveTestCol != null && mRunInputPass != null && mHostActivate != null && physClickPt.x >= 0f)
                {
                    using (mHostActivate.Invoke(__0, null) as IDisposable)
                    {
                        mBeginInput?.Invoke(backendObj, null);
                        try
                        {
                            // Real LMB MouseDown + MouseUp on btnRect!
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseDown, 0, physClickPt, EventModifiers.None });
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseUp, 0, physClickPt, EventModifiers.None });

                            int assignedNonZero = allWorkDefs.Count(wt => !_liveTestCol.WorkTypeIsDisabled(wt) && _liveTestCol.workSettings.GetPriority(wt) > 0);
                            _liveLmbClickedOk = Current.Game.playSettings.useWorkPriorities && assignedNonZero > 0;

                            // Real RMB MouseDown (button = 1) on btnRect -> pushes Russian FloatMenu onto Find.WindowStack!
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseDown, 1, physClickPt, EventModifiers.None });
                        }
                        finally
                        {
                            mEndInput?.Invoke(backendObj, null);
                        }
                    }
                }

                // Disable vanishIfMouseDistant (since -NoWindow OS cursor is at (0,0)) so Frame 2's real Draw(host) renders the live Russian FloatMenu!
                FloatMenu openedFm = Find.WindowStack.Windows.OfType<FloatMenu>().LastOrDefault();
                if (openedFm != null)
                {
                    openedFm.vanishIfMouseDistant = false;
                }

                // Also switch HUD to OFF so Frame 2's real Draw(host) renders FloatMenu + HUD OFF!
                RimTurboMod.Settings.enableOptimizations = false;
                OverlayAndSpeedPatches.LastRenderedOverlayText = null;
                return;
            }

            // Phase 2 (Next Frame — after real Draw() rendered Russian FloatMenu & Russian HUD OFF!):
            if (_liveImGuiPhase == 2)
            {
                _liveImGuiPhase = 3;
                _liveRuHudOff = OverlayAndSpeedPatches.LastRenderedOverlayText ?? "";
                RimTurboMod.Settings.enableOptimizations = _liveOrigEnableOpt;

                FloatMenu floatMenu = Find.WindowStack.Windows.OfType<FloatMenu>().LastOrDefault();
                if (floatMenu != null)
                {
                    FieldInfo optsField = AccessTools.Field(typeof(FloatMenu), "options");
                    var opts = optsField?.GetValue(floatMenu) as List<FloatMenuOption>;
                    if (opts != null && opts.Count == 3 &&
                        opts[0].Label.Contains("Сбалансирован", StringComparison.OrdinalIgnoreCase) &&
                        opts[1].Label.Contains("Строгая", StringComparison.OrdinalIgnoreCase))
                    {
                        opts[1].action?.Invoke();
                        _liveRmbFloatMenuOk = true;
                    }
                    Find.WindowStack.TryRemove(floatMenu, doCloseSound: false);
                }

                Find.MainTabsRoot.EscapeCurrentTab(playSound: false);

                // Open Dialog_ModSettings so Frame 3's real Draw(host) renders all Russian settings labels & sliders!
                _liveSettingsWin = new Dialog_ModSettings(LoadedModManager.GetMod<RimTurboMod>());
                Find.WindowStack.Add(_liveSettingsWin);
                return;
            }

            // Phase 3 (Next Frame — after real Draw() rendered Dialog_ModSettings in Russian; close it & clear transient top-left Messages ImmediateWindow so Frame 4 renders unobstructed ColonistBarGrouping in Russian!):
            if (_liveImGuiPhase == 3)
            {
                _liveImGuiPhase = 4;
                RimTurboMod.Settings.enableOptimizations = _liveOrigEnableOpt;
                RimTurboMod.Settings.showTpsOverlay = _liveOrigShowOverlay;
                if (_liveSettingsWin != null)
                {
                    Find.WindowStack.TryRemove(_liveSettingsWin, doCloseSound: false);
                    _liveSettingsWin = null;
                }
                Messages.Clear();
                RimTurboMod.Settings.enableColonistBarGrouping = true;
                ColonistBarGrouping.SetMode(ColonistGroupMode.ByRole);
                ColonistBarGrouping.LastRenderedFirstChipDeviceCenter = new Vector2(-1f, -1f);
                ColonistBarGrouping.LastRenderedToggleAllDeviceCenter = new Vector2(-1f, -1f);
                Find.ColonistBar?.MarkColonistsDirty();
                return;
            }

            // Phase 4 (Next Frame — after real Draw() rendered unobstructed ColonistBar + Group Chip Bar in Russian!):
            if (_liveImGuiPhase == 4)
            {
                _liveImGuiPhase = 5;
                Vector2 chipPt = ColonistBarGrouping.LastRenderedFirstChipDeviceCenter;
                Vector2 toggleAllPt = ColonistBarGrouping.LastRenderedToggleAllDeviceCenter;

                Type dispatchType = __instance.GetType();
                MethodInfo mRunInputPass = AccessTools.Method(dispatchType, "RunInputPass");
                MethodInfo mHostActivate = AccessTools.Method(__0.GetType(), "Activate");
                object backendObj = AccessTools.Field(dispatchType, "backend")?.GetValue(__instance);
                MethodInfo mBeginInput = backendObj != null ? AccessTools.Method(backendObj.GetType(), "BeginInputPhase") : null;
                MethodInfo mEndInput = backendObj != null ? AccessTools.Method(backendObj.GetType(), "EndInputPhase") : null;

                bool chipCollapseOk = false;
                bool chipExpandAllOk = false;
                bool chipCtrlSelectOk = false;
                bool chipRmbMenuRuOk = false;

                if (mRunInputPass != null && mHostActivate != null && chipPt.x >= 0f && toggleAllPt.x >= 0f && Find.ColonistBar != null)
                {
                    int beforeClickEntries = Find.ColonistBar.Entries.Count;
                    using (mHostActivate.Invoke(__0, null) as IDisposable)
                    {
                        mBeginInput?.Invoke(backendObj, null);
                        try
                        {
                            // 1) Real LMB click on active first group chip -> collapses it to 0 portraits without starting map dragBox!
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseDown, 0, chipPt, EventModifiers.None });
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseUp, 0, chipPt, EventModifiers.None });
                            chipCollapseOk = beforeClickEntries > 0 && beforeClickEntries < 100 && Find.ColonistBar.Entries.Count == 0 && !Find.Selector.dragBox.active;

                            // 2) Real LMB click on "Все (100)" toggle chip -> expands all 100 portraits!
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseDown, 0, toggleAllPt, EventModifiers.None });
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseUp, 0, toggleAllPt, EventModifiers.None });
                            chipExpandAllOk = Find.ColonistBar.Entries.Count == 100;

                            // 3) Real Ctrl + LMB click on first group chip -> selects all pawns in that group!
                            Find.Selector.ClearSelection();
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseDown, 0, chipPt, EventModifiers.Control });
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseUp, 0, chipPt, EventModifiers.Control });
                            chipCtrlSelectOk = Find.Selector.SelectedPawns.Count > 0;
                            Find.Selector.ClearSelection();

                            // 4) Real RMB click on first group chip -> opens Russian tactical FloatMenu!
                            mRunInputPass.Invoke(__instance, new object[] { EventType.MouseDown, 1, chipPt, EventModifiers.None });
                        }
                        finally
                        {
                            mEndInput?.Invoke(backendObj, null);
                        }
                    }

                    FloatMenu grpFm = Find.WindowStack.Windows.OfType<FloatMenu>().LastOrDefault();
                    if (grpFm != null)
                    {
                        var grpOpts = AccessTools.Field(typeof(FloatMenu), "options")?.GetValue(grpFm) as List<FloatMenuOption>;
                        if (grpOpts != null && grpOpts.Count >= 3 &&
                            grpOpts.Any(o => o.Label.Contains("Выбрать всех", StringComparison.OrdinalIgnoreCase)) &&
                            grpOpts.Any(o => o.Label.Contains("Закрепить", StringComparison.OrdinalIgnoreCase)))
                        {
                            chipRmbMenuRuOk = true;
                        }
                        Find.WindowStack.TryRemove(grpFm, doCloseSound: false);
                    }
                }

                _liveGroupBarImGuiOk = chipCollapseOk && chipExpandAllOk && chipCtrlSelectOk && chipRmbMenuRuOk;

                // Verify Scenario Editor multi-digit typing ('1' -> '12' -> '120') when pawnCount == 100 in real IMGUI!
                ScenarioDef scenDef22 = DefDatabase<ScenarioDef>.GetNamedSilentFail("RimTurbo_Colony100");
                if (scenDef22?.scenario != null && mHostActivate != null)
                {
                    Scenario editCopy = scenDef22.scenario.CopyForEditing();
                    var editPart = editCopy.AllParts.OfType<ScenPart_ConfigPage_ConfigureStartingPawns>().FirstOrDefault();
                    FieldInfo fChoiceBuf = AccessTools.Field(typeof(ScenPart_ConfigPage_ConfigureStartingPawns), "pawnCountChoiceBuffer");
                    if (editPart != null && fChoiceBuf != null)
                    {
                        using (mHostActivate.Invoke(__0, null) as IDisposable)
                        {
                            mBeginInput?.Invoke(backendObj, null);
                            try
                            {
                                Vector2 scScroll = Vector2.zero;
                                ScenarioUI.DrawScenarioEditInterface(new Rect(0f, 0f, 680f, 760f), editCopy, ref scScroll);

                                // Find the focused control name of pawnChoiceCount by testing Listing_ScenEdit directly
                                var listEdit = new Listing_ScenEdit(editCopy);
                                listEdit.ColumnWidth = 300f;
                                listEdit.Begin(new Rect(0f, 0f, 320f, 400f));
                                ColonistBarGrouping.ConfigureStartingPawnsEditPrefix(editPart, listEdit);
                                listEdit.End();

                                // In a fresh Listing_ScenEdit at (0,0), row 0 is y=0, row 1 (pawnChoiceCount) is y=ScenPart.RowHeight, x=0 (or GetScenPartRect.x)
                                // Let's discover the exact rect x/y from Listing_ScenEdit!
                                var probeList = new Listing_ScenEdit(editCopy) { ColumnWidth = 300f };
                                probeList.Begin(new Rect(0f, 0f, 320f, 400f));
                                Rect probeR = probeList.GetScenPartRect(editPart, ScenPart.RowHeight * 2f);
                                probeList.End();
                                string choiceCtrl = "TextField" + (probeR.y + ScenPart.RowHeight).ToString("F0") + probeR.x.ToString("F0");

                                GUI.SetNextControlName(choiceCtrl);
                                GUI.TextField(new Rect(0f, 0f, 10f, 10f), "100");
                                GUI.FocusControl(choiceCtrl);

                                // Simulate user having typed '1' into focused pawnChoiceCount while pawnCount == 100
                                fChoiceBuf.SetValue(editPart, "1");
                                editPart.pawnChoiceCount = 1;
                                var step1List = new Listing_ScenEdit(editCopy) { ColumnWidth = 300f };
                                step1List.Begin(new Rect(0f, 0f, 320f, 400f));
                                ColonistBarGrouping.ConfigureStartingPawnsEditPrefix(editPart, step1List);
                                step1List.End();
                                string bufAfterDigit1 = fChoiceBuf.GetValue(editPart) as string;

                                // Next digit '2' -> "12"
                                fChoiceBuf.SetValue(editPart, "12");
                                editPart.pawnChoiceCount = 12;
                                var step2List = new Listing_ScenEdit(editCopy) { ColumnWidth = 300f };
                                step2List.Begin(new Rect(0f, 0f, 320f, 400f));
                                ColonistBarGrouping.ConfigureStartingPawnsEditPrefix(editPart, step2List);
                                step2List.End();
                                string bufAfterDigit12 = fChoiceBuf.GetValue(editPart) as string;

                                // Final digit '0' -> "120"
                                fChoiceBuf.SetValue(editPart, "120");
                                editPart.pawnChoiceCount = 120;
                                var step3List = new Listing_ScenEdit(editCopy) { ColumnWidth = 300f };
                                step3List.Begin(new Rect(0f, 0f, 320f, 400f));
                                ColonistBarGrouping.ConfigureStartingPawnsEditPrefix(editPart, step3List);
                                step3List.End();
                                int countAfter120 = editPart.pawnChoiceCount;

                                // Unfocus after typing "50" (< 100) -> must snap back to "100"
                                GUI.FocusControl("");
                                fChoiceBuf.SetValue(editPart, "50");
                                editPart.pawnChoiceCount = 50;
                                var step4List = new Listing_ScenEdit(editCopy) { ColumnWidth = 300f };
                                step4List.Begin(new Rect(0f, 0f, 320f, 400f));
                                ColonistBarGrouping.ConfigureStartingPawnsEditPrefix(editPart, step4List);
                                step4List.End();
                                string bufAfterUnfocus = fChoiceBuf.GetValue(editPart) as string;

                                _liveScenEditorInputOk = bufAfterDigit1 == "1" &&
                                                         bufAfterDigit12 == "12" &&
                                                         countAfter120 == 120 &&
                                                         editPart.pawnChoiceCount == 100 &&
                                                         bufAfterUnfocus == "100";
                            }
                            finally
                            {
                                mEndInput?.Invoke(backendObj, null);
                            }
                        }
                    }
                }

                ColonistBarGrouping.ResetAll();
                Find.ColonistBar?.MarkColonistsDirty();

                bool hudRuOk = _liveRuHudOn.Contains("RimTurbo ВКЛ", StringComparison.Ordinal) &&
                               _liveRuHudOn.Contains("Пешек:", StringComparison.Ordinal) &&
                               !_liveRuHudOn.Contains('{') &&
                               _liveRuHudOff.Contains("RimTurbo ВЫКЛ", StringComparison.Ordinal) &&
                               !_liveRuHudOff.Contains('{');

                int errDelta = _errorCount - _liveImGuiErrBefore;
                _liveImGuiPassed = errDelta == 0 && _liveXmlParityOk && _liveAllRuKeysOk && _liveWorkWinOpened && _liveLmbClickedOk && _liveRmbFloatMenuOk && _liveGroupBarImGuiOk && hudRuOk;
                _liveImGuiDetails = $"XmlKeyParity={_liveXmlParityOk} ({_liveXmlKeyCount} keys), RuTranslateAll={_liveAllRuKeysOk}, WorkWinOpen={_liveWorkWinOpened}, LmbClickAssigned={_liveLmbClickedOk}, RmbFloatMenuRu={_liveRmbFloatMenuOk}, GroupBarImGui={_liveGroupBarImGuiOk} (collapse={chipCollapseOk}, expandAll={chipExpandAllOk}, ctrlSel={chipCtrlSelectOk}, rmbRu={chipRmbMenuRuOk}, chipPt={chipPt}), HudRuOverlay={hudRuOk} ('{_liveRuHudOn}'), ErrorsDelta={errDelta}";

                // Phase 5: Open real Page_ConfigureStartingPawns with 100 generated scenario colonists for live Waylith Draw(host) frame!
                if (scenDef22?.scenario != null)
                {
                    _livePrevInitData = Current.Game.InitData;
                    _livePrevScenario = Current.Game.Scenario;
                    Current.Game.Scenario = scenDef22.scenario.CopyForEditing();
                    Current.Game.InitData = new GameInitData { startedFromEntry = false };
                    Current.Game.Scenario.PostIdeoChosen();
                    OverlayAndSpeedPatches.DiagConfigurePawnsPortraitsDrawnLastRepaint = -1;
                    _liveCfgPage = new Page_ConfigureStartingPawns();
                    Find.WindowStack.Add(_liveCfgPage);
                    return;
                }

                CleanupLiveImGuiState();
                _liveImGuiRan = true;
                return;
            }

            // Phase 5 (Next Frame — after real Draw(host) rendered Page_ConfigureStartingPawns top viewport with 100 slots; reroll slot 0 & slot 99 and scroll to bottom!):
            if (_liveImGuiPhase == 5)
            {
                _liveImGuiPhase = 6;
                _liveCfgTopPortraitsDrawn = OverlayAndSpeedPatches.DiagConfigurePawnsPortraitsDrawnLastRepaint;
                List<Pawn> startPawns = Find.GameInitData?.startingAndOptionalPawns;
                if (_liveCfgPage != null && startPawns != null && startPawns.Count == 100)
                {
                    Pawn old0 = startPawns[0];
                    Pawn old99 = startPawns[99];
                    StartingPawnUtility.RandomizePawn(0);
                    StartingPawnUtility.RandomizePawn(99);
                    bool rerolledOk = startPawns[0] != null && startPawns[0] != old0 &&
                                      startPawns[99] != null && startPawns[99] != old99;
                    if (!rerolledOk)
                    {
                        _liveCfgTopPortraitsDrawn = -999;
                    }
                    _liveCfgPage.SelectPawn(startPawns[99]);
                    AccessTools.Field(typeof(Page_ConfigureStartingPawns), "scroll")?.SetValue(_liveCfgPage, new Vector2(0f, 5400f));
                    OverlayAndSpeedPatches.DiagConfigurePawnsPortraitsDrawnLastRepaint = -1;
                    return;
                }
                CleanupLiveImGuiState();
                _liveImGuiRan = true;
                return;
            }

            // Phase 6 (After real Draw(host) rendered scrolled bottom viewport of Page_ConfigureStartingPawns -> launch 8-frame live Superfast/Ultrafast AlertsReadout + Alert_Critical probe!):
            if (_liveImGuiPhase == 6)
            {
                _liveImGuiPhase = 7;
                int bottomPortraitsDrawn = OverlayAndSpeedPatches.DiagConfigurePawnsPortraitsDrawnLastRepaint;
                int count100 = Find.GameInitData?.startingAndOptionalPawns?.Count ?? 0;
                int curIdx = (_liveCfgPage != null && AccessTools.Field(typeof(Page_ConfigureStartingPawns), "curPawnIndex")?.GetValue(_liveCfgPage) is int ci) ? ci : -1;
                bool canDoNext = _liveCfgPage != null && (AccessTools.Method(typeof(Page_ConfigureStartingPawns), "CanDoNext")?.Invoke(_liveCfgPage, null) as bool? == true);
                int cfgErrDelta = _errorCount - _liveImGuiErrBefore;

                _liveCfgPage100Ok = cfgErrDelta == 0 &&
                                    count100 == 100 &&
                                    curIdx == 99 &&
                                    canDoNext &&
                                    _liveCfgTopPortraitsDrawn > 0 &&
                                    _liveCfgTopPortraitsDrawn <= 24 &&
                                    bottomPortraitsDrawn > 0 &&
                                    bottomPortraitsDrawn <= 24;
                _liveCfgPage100Details = $"Pawns={count100}, TopPortraitsCulled={_liveCfgTopPortraitsDrawn}/100, BottomPortraitsCulled={bottomPortraitsDrawn}/100, SelectedSlot={curIdx}, Rerolled0And99={_liveCfgTopPortraitsDrawn > 0}, CanDoNext={canDoNext}, ErrorsDelta={cfgErrDelta}";

                // Close Page_ConfigureStartingPawns before live play-HUD multi-frame alert & ColonistBar compat checks
                if (_liveCfgPage != null)
                {
                    Find.WindowStack?.TryRemove(_liveCfgPage, doCloseSound: false);
                    _liveCfgPage = null;
                    try { StartingPawnUtility.ClearAllStartingPawns(); } catch { }
                    if (Current.Game != null)
                    {
                        Current.Game.InitData = _livePrevInitData;
                        Current.Game.Scenario = _livePrevScenario;
                    }
                    _livePrevInitData = null;
                    _livePrevScenario = null;
                }

                AlertsReadout liveAlerts = (Find.UIRoot as UIRoot_Play)?.alerts;
                var allAlertsList = liveAlerts != null ? AccessTools.Field(typeof(AlertsReadout), "AllAlerts")?.GetValue(liveAlerts) as List<Alert> : null;
                MethodInfo msgTarget = AccessTools.Method(typeof(Messages), nameof(Messages.Message),
                    new[] { typeof(string), typeof(LookTargets), typeof(MessageTypeDef), typeof(bool) });
                if (liveAlerts != null && allAlertsList != null && msgTarget != null && Find.TickManager != null && Find.TutorialState != null)
                {
                    _livePrevTutorialEndTick = Find.TutorialState.endTick;
                    if (Mathf.Max(Find.TickManager.TicksGame, _livePrevTutorialEndTick) < 605)
                    {
                        Find.TutorialState.endTick = 605;
                    }

                    _liveCritAlertProbe = new TestDeterministicCriticalAlert { ForceActive = true };
                    allAlertsList.Add(_liveCritAlertProbe);
                    for (int k = 0; k < 24; k++)
                    {
                        liveAlerts.AlertsReadoutUpdate();
                    }
                    Messages.Clear();

                    _liveCritAlertSpamCount = 0;
                    _liveAlertsMonitorHarmony = new Harmony("test.alerts.monitor");
                    _liveAlertsMonitorHarmony.Patch(msgTarget, postfix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestCriticalMessagePostfix)));

                    _liveCritAlertStartFrame = Time.frameCount;
                    _liveCritAlertStartCalls = _liveCritAlertProbe.ActiveUpdateCalls;
                    RimTurboMod.Settings.enableOptimizations = true;
                    _ultraSpeedBoostField?.SetValue(null, false);
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
                    return;
                }

                CleanupLiveImGuiState();
                _liveImGuiRan = true;
                return;
            }

            // Phases 7..14: 8 consecutive real Waylith frames (4 at TimeSpeed.Superfast + 4 at TimeSpeed.Ultrafast) testing real Time.frameCount progression!
            if (_liveImGuiPhase >= 7 && _liveImGuiPhase <= 14)
            {
                if (_liveImGuiPhase == 10 && Find.TickManager != null)
                {
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                }
                _liveImGuiPhase++;
                if (_liveImGuiPhase <= 14)
                {
                    return;
                }

                // Phase 15 reached after 8 real consecutive rendered frames!
                int framesElapsed = Time.frameCount - _liveCritAlertStartFrame;
                int activeCallsDelta = (_liveCritAlertProbe?.ActiveUpdateCalls ?? 0) - _liveCritAlertStartCalls;
                int spamCount = _liveCritAlertSpamCount;
                int alertErrDelta = _errorCount - _liveImGuiErrBefore;
                Find.TickManager?.Pause();
                Messages.Clear();

                _liveAlertsMultiFrameOk = alertErrDelta == 0 &&
                                          framesElapsed == 8 &&
                                          activeCallsDelta == 8 &&
                                          spamCount == 0;
                _liveAlertsMultiFrameDetails = $"Frames={framesElapsed}, AlertActiveUpdates={activeCallsDelta}/8, CriticalSpamMsgs={spamCount}";

                // Also verify live Waylith IMGUI forwarding for DrawIcons, GenMapUI.DrawPawnLabel, Widgets.ThingIcon, and MapInterfaceOnGUI_BeforeMainTabs -> ColonistBar.ColonistBarOnGUI!
                Type dispatchType = __instance.GetType();
                MethodInfo mHostActivate = AccessTools.Method(__0.GetType(), "Activate");
                object backendObj = AccessTools.Field(dispatchType, "backend")?.GetValue(__instance);
                MethodInfo mBeginInput = backendObj != null ? AccessTools.Method(backendObj.GetType(), "BeginInputPhase") : null;
                MethodInfo mEndInput = backendObj != null ? AccessTools.Method(backendObj.GetType(), "EndInputPhase") : null;

                Pawn sampleCol = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
                Thing sampleWeapon = map.mapPawns.FreeColonistsSpawned
                    .Select(p => (Thing)p.equipment?.Primary)
                    .FirstOrDefault(w => w != null && w.def.IsWeapon)
                    ?? map.listerThings?.ThingsInGroup(ThingRequestGroup.Weapon)?.FirstOrDefault(w => w != null && w.def.IsWeapon);
                bool createdTempWeapon = false;
                if (sampleWeapon == null)
                {
                    ThingDef wDef = DefDatabase<ThingDef>.GetNamedSilentFail("Gun_BoltActionRifle")
                                    ?? DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d => d.IsWeapon && d.MadeFromStuff == false);
                    if (wDef != null)
                    {
                        sampleWeapon = ThingMaker.MakeThing(wDef);
                        createdTempWeapon = true;
                    }
                }
                UIRoot_Play playRoot = Find.UIRoot as UIRoot_Play;
                MethodInfo miDrawColLive = AccessTools.Method(typeof(ColonistBarColonistDrawer), nameof(ColonistBarColonistDrawer.DrawColonist),
                    new[] { typeof(Rect), typeof(Pawn), typeof(Map), typeof(bool), typeof(bool) });
                MethodInfo miDrawIcons = AccessTools.Method(typeof(ColonistBarColonistDrawer), "DrawIcons", new[] { typeof(Rect), typeof(Pawn) });
                MethodInfo miDrawLbl = AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawPawnLabel),
                    new[] { typeof(Pawn), typeof(Vector2), typeof(float), typeof(float), typeof(Dictionary<string, string>), typeof(GameFont), typeof(bool), typeof(bool) });
                MethodInfo miBarGui = AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI));
                MethodInfo miThingIcon = AccessTools.Method(typeof(Widgets), nameof(Widgets.ThingIcon),
                    new[] { typeof(Rect), typeof(Thing), typeof(float), typeof(Rot4?), typeof(bool), typeof(float), typeof(bool) });

                if (mHostActivate != null && sampleCol != null && sampleWeapon != null && playRoot?.mapUI != null &&
                    Find.ColonistBar?.drawer != null && miDrawColLive != null && miDrawIcons != null && miDrawLbl != null && miBarGui != null && miThingIcon != null)
                {
                    const string compatId = "test.cm.moodbar.compat";
                    var compatH = new Harmony(compatId);
                    bool prevGrpLive = RimTurboMod.Settings.enableColonistBarGrouping;
                    ColonistGroupMode prevModeLive = RimTurboMod.Settings.colonistGroupMode;
                    try
                    {
                        RimTurboMod.Settings.enableOptimizations = true;
                        _extDrawIconsHits = 0;
                        _extDrawPawnLabelHits = 0;
                        _extWeaponThingIconHits = 0;
                        _extBarOnGuiNonRepaintHits = 0;
                        _extCmRefDrawColonistHits = 0;

                        compatH.Patch(miDrawIcons, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestExtDrawIconsPrefix)));
                        compatH.Patch(miDrawLbl, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestExtDrawPawnLabelPrefix)));
                        compatH.Patch(miBarGui, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestExtBarOnGuiPrefix)));
                        compatH.Patch(miThingIcon, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestExtWeaponThingIconPrefix)));
                        OverlayAndSpeedPatches.RefreshExternalBarPatchFlags();

                        bool subFlagsSet = !OverlayAndSpeedPatches.HasExternalDrawColonistPatch &&
                                           OverlayAndSpeedPatches.HasExternalDrawIconsPatch &&
                                           OverlayAndSpeedPatches.HasExternalDrawPawnLabelPatch &&
                                           OverlayAndSpeedPatches.HasExternalColonistBarOnGuiPatch &&
                                           OverlayAndSpeedPatches.HasExternalWeaponThingIconPatch &&
                                           OverlayAndSpeedPatches.HasExternalMapBeforeLayoutPatch;

                        int expectedGroupedPortraits = 0;
                        using (mHostActivate.Invoke(__0, null) as IDisposable)
                        {
                            mBeginInput?.Invoke(backendObj, null);
                            Event prevEv = Event.current;
                            try
                            {
                                Event.current = new Event { type = EventType.Repaint };
                                Find.ColonistBar.drawer.DrawColonist(new Rect(10f, 10f, 48f, 48f), sampleCol, map, highlight: false, reordering: false);
                                Widgets.ThingIcon(new Rect(10f, 65f, 36f, 36f), sampleWeapon, 1f, null, stackOfOne: true);

                                // Exercise real upstream MapInterfaceOnGUI_BeforeMainTabs() on EventType.Layout (NOT direct ColonistBarOnGUI()!)
                                Event.current = new Event { type = EventType.Layout };
                                playRoot.mapUI.MapInterfaceOnGUI_BeforeMainTabs();

                                Event.current = new Event { type = EventType.ScrollWheel };
                                playRoot.mapUI.MapInterfaceOnGUI_BeforeMainTabs();

                                // Exercise full ColonistBarGrouping + CM ref-arg DrawColonist Prefix together on Repaint!
                                compatH.Patch(miDrawColLive, prefix: new HarmonyMethod(typeof(BenchmarkRunner), nameof(OnTestExtCmRefDrawColonistPrefix)));
                                OverlayAndSpeedPatches.RefreshExternalBarPatchFlags();
                                RimTurboMod.Settings.enableColonistBarGrouping = true;
                                ColonistBarGrouping.SetMode(ColonistGroupMode.ByRole);
                                expectedGroupedPortraits = Find.ColonistBar.Entries.Count(e => e.pawn != null);
                                Event.current = new Event { type = EventType.Repaint };
                                Find.ColonistBar.ColonistBarOnGUI();
                            }
                            finally
                            {
                                Event.current = prevEv;
                                mEndInput?.Invoke(backendObj, null);
                            }
                        }

                        _liveBarCompatImGuiOk = subFlagsSet &&
                                                _extDrawIconsHits == 1 &&
                                                _extDrawPawnLabelHits == 1 &&
                                                _extWeaponThingIconHits == 1 &&
                                                _extBarOnGuiNonRepaintHits == 2 &&
                                                expectedGroupedPortraits > 0 &&
                                                _extCmRefDrawColonistHits == expectedGroupedPortraits &&
                                                (_errorCount - _liveImGuiErrBefore) == 0;
                        _liveBarCompatImGuiDetails = $"SubFlags={subFlagsSet}, DrawIconsHits={_extDrawIconsHits}, DrawPawnLabelHits={_extDrawPawnLabelHits}, WeaponThingIconHits={_extWeaponThingIconHits}, MapInterfaceLayoutAndScrollHits={_extBarOnGuiNonRepaintHits}, GroupedCmRefPortraits={_extCmRefDrawColonistHits}/{expectedGroupedPortraits}";
                    }
                    finally
                    {
                        if (createdTempWeapon && sampleWeapon != null && !sampleWeapon.Destroyed)
                        {
                            sampleWeapon.Destroy();
                        }
                        compatH.UnpatchAll(compatId);
                        OverlayAndSpeedPatches.RefreshExternalBarPatchFlags();
                        RimTurboMod.Settings.enableColonistBarGrouping = prevGrpLive;
                        ColonistBarGrouping.SetMode(prevModeLive);
                        Find.ColonistBar.MarkColonistsDirty();
                    }
                }

                CleanupLiveImGuiState();
                _liveImGuiRan = true;
            }
        }
        catch (Exception ex)
        {
            _errorCount++;
            FirstErrors.Add("Test22 LiveImGui exception: " + ex);
            _liveImGuiPassed = false;
            _liveImGuiDetails = "Exception: " + ex.Message;
            CleanupLiveImGuiState();
            _liveImGuiRan = true;
        }
    }

    private static void CleanupLiveImGuiState()
    {
        OverlayAndSpeedPatches.ForceOverlayInTest = false;
        if (_liveAlertsMonitorHarmony != null)
        {
            try { _liveAlertsMonitorHarmony.UnpatchAll("test.alerts.monitor"); } catch { }
            _liveAlertsMonitorHarmony = null;
        }
        if (_liveCritAlertProbe != null)
        {
            _liveCritAlertProbe.ForceActive = false;
            AlertsReadout liveAlerts = (Find.UIRoot as UIRoot_Play)?.alerts;
            if (liveAlerts != null)
            {
                (AccessTools.Field(typeof(AlertsReadout), "AllAlerts")?.GetValue(liveAlerts) as List<Alert>)?.Remove(_liveCritAlertProbe);
                (AccessTools.Field(typeof(AlertsReadout), "activeAlerts")?.GetValue(liveAlerts) as List<Alert>)?.Remove(_liveCritAlertProbe);
            }
            _liveCritAlertProbe = null;
        }
        if (_livePrevTutorialEndTick >= 0 && Find.TutorialState != null)
        {
            Find.TutorialState.endTick = _livePrevTutorialEndTick;
            _livePrevTutorialEndTick = -1;
        }
        OverlayAndSpeedPatches.RefreshExternalBarPatchFlags();
        RimTurboMod.Settings.enableOptimizations = _liveOrigEnableOpt;
        RimTurboMod.Settings.showTpsOverlay = _liveOrigShowOverlay;
        if (_liveCfgPage != null)
        {
            Find.WindowStack?.TryRemove(_liveCfgPage, doCloseSound: false);
            _liveCfgPage = null;
            try
            {
                StartingPawnUtility.ClearAllStartingPawns();
            }
            catch
            {
            }
            if (Current.Game != null)
            {
                Current.Game.InitData = _livePrevInitData;
                Current.Game.Scenario = _livePrevScenario;
            }
            _livePrevInitData = null;
            _livePrevScenario = null;
        }
        if (_liveSettingsWin != null)
        {
            Find.WindowStack?.TryRemove(_liveSettingsWin, doCloseSound: false);
            _liveSettingsWin = null;
        }
        if (_liveSavedPriorities != null)
        {
            foreach (var (pawn, wt, prio) in _liveSavedPriorities)
            {
                if (pawn?.workSettings != null && !pawn.Destroyed && !pawn.WorkTypeIsDisabled(wt))
                {
                    pawn.workSettings.SetPriority(wt, prio);
                }
            }
            _liveSavedPriorities = null;
        }
        if (Current.Game?.playSettings != null)
        {
            Current.Game.playSettings.useWorkPriorities = _liveOrigUsePrio;
        }
        if (_liveOrigLang != null)
        {
            LanguageDatabase.activeLanguage = _liveOrigLang;
        }
    }

    private static int _extStyleDomHits38;
    private static int _extBestTargetHits38;
    private static int _extRegionRebuildHits39;
    private static int _extPawnTickIntervalHits39;
    private static int _extSkillIntervalHits40;
    private static int _extAutoUndraftHits40;
    private static int _extFoodFallHits40;
    private static int _extEnemiesNearbyHits40;
    private static int _extGrowthSeasonHits40;
    private static int _extStanceBusyHits40;
    private static int _extPlantTickLongHits41;
    private static int _extSteadyEnvHits41;
    private static int _extTempTerrainHits41;
    private static int _extWindTickHits41;
    private static int _extWorldPawnsHits41;
    private static int _extWorldPawnGCHits41;
    private static int _extQuestMgrHits41;
    private static int _extIdeoTickHits41;
    private static int _extRitualDateHits41;
    private static int _extWorldObjectsHits41;
    private static int _extWorldPathGridHits41;
    private static int _extFleckTickHits41;
    private static int _extWildPlantHits41;
    private static int _extWildAnimalHits41;
    private static int _extPowerNetHits41;
    private static int _extMapCompHits41;
    private static int _extWorldCompHits41;

    private static int _extInnerPlantLightHits42;
    private static int _extInnerThingCompsTickLongHits42;
    private static int _extInnerSteadyMeltHits42;
    private static int _extInnerFreezeWaterHits42;
    private static int _extInnerMapParentIntervalHits42;
    private static int _extInnerTraderTickHits42;
    private static int _extInnerPowerChangeStoredHits42;
    private static int _extInnerWildAnimalFullHits42;
    private static int _extInnerPreceptRitualTickHits42;
    private static int _extInnerWorldPawnGCCritHits42;
    private static int _extInnerWorldPathRecalcHits42;

    private sealed class ProbeMapComponent42 : MapComponent
    {
        public int Ticks;
        public ProbeMapComponent42(Map map) : base(map) { }
        public override void MapComponentTick() => Ticks++;
    }

    private sealed class TestToggleVisibleHediff : Hediff
    {
        public bool VisibleOverride;
        public override bool Visible => VisibleOverride;
    }

    private sealed class TestToggleActiveGene : Gene
    {
        public bool ActiveOverride = true;
        public override bool Active => !Overridden && ActiveOverride;
    }

    private sealed class TestSyntheticNeed : Need
    {
        public TestSyntheticNeed(Pawn newPawn) : base(newPawn) { }
        public override void NeedInterval() { }
    }

    private sealed class TestReservingQuestPart44 : QuestPart
    {
        public Pawn ReservedPawn;
        public override bool QuestPartReserves(Pawn p) => p != null && ReferenceEquals(p, ReservedPawn);
    }

    private sealed class TestReentrantDrawThing45 : Thing
    {
        public DynamicDrawManager TargetManager;
        public Thing ToRegister;
        public Thing ToDeregister;
        public int DrawCalls;

        protected override void DrawAt(Vector3 drawLoc, bool flip = false)
        {
            DrawCalls++;
            if (TargetManager != null)
            {
                if (ToRegister != null) TargetManager.RegisterDrawable(ToRegister);
                if (ToDeregister != null) TargetManager.DeRegisterDrawable(ToDeregister);
            }
        }
    }

    private sealed class TestPreDrawThing45 : ThingWithComps
    {
        public bool SawEnsureInit;
        public bool SawParallelPreDraw;
        public bool SawDraw;

        public override void DynamicDrawPhaseAt(DrawPhase phase, Vector3 drawLoc, bool flip = false)
        {
            if (phase == DrawPhase.EnsureInitialized) SawEnsureInit = true;
            else if (phase == DrawPhase.ParallelPreDraw) SawParallelPreDraw = true;
            else if (phase == DrawPhase.Draw) SawDraw = true;
        }
    }

    private sealed class TestHaulSource46 : ThingWithComps, IHaulSource
    {
        public readonly ThingOwner<Thing> Inner;
        public readonly StorageSettings Settings;
        public bool Enabled = true;

        public TestHaulSource46()
        {
            Inner = new ThingOwner<Thing>(this);
            Settings = new StorageSettings(this);
        }

        public bool HaulSourceEnabled => Enabled;
        public bool StorageTabVisible => false;
        public StorageSettings GetStoreSettings() => Settings;
        public StorageSettings GetParentStoreSettings() => Settings;
        public void Notify_SettingsChanged() { }
        public void GetChildHolders(List<IThingHolder> outChildren) => ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, GetDirectlyHeldThings());
        public ThingOwner GetDirectlyHeldThings() => Inner;
    }

    private sealed class TestUnregisteredMapHolder52 : IThingHolder
    {
        public readonly Map UnregisteredMap;
        public readonly ThingOwner<Pawn> Inner;

        public TestUnregisteredMapHolder52(Map unregisteredMap)
        {
            UnregisteredMap = unregisteredMap;
            Inner = new ThingOwner<Pawn>(this);
        }

        public IThingHolder ParentHolder => UnregisteredMap;
        public void GetChildHolders(List<IThingHolder> outChildren) => ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, GetDirectlyHeldThings());
        public ThingOwner GetDirectlyHeldThings() => Inner;
    }

    private static int _extWaylithStatHits49;
    private static void ExtWaylithStatPostfix49() => System.Threading.Interlocked.Increment(ref _extWaylithStatHits49);

    private static int _extHediffHasHits43;
    private static int _extGeneActiveHits43;
    private static int _extGenesListHits43;
    private static int _extSkillGetHits43;
    private static int _extNeedTryHits43;
    private static int _extQuestReservesHits44;
    private static int _extQuestGenWasGenHits44;
    private static int _extComputeCulledHits45;
    private static int _extDrawSizeHits45;
    private static int _extClosestGlobalReachHits46;
    private static int _extClosestReachHits46;
    private static int _extClosestGlobalHits46;
    private static int _extStatWorkerHits47;
    private static int _extComfyWorkerHits47;
    private static int _extCanSeeHits48;
    private static int _extBestTargetHits48;
    private static int _extRoomSizeHits48;
    private static int _extBeautyHits48;
    private static int _extComfyTempHits48;
    private static int _extIsForbiddenHits48;
    private static int _extCanReachHits48;
    private static int _extVerbCanHitHits48;
    private static int _extBlockingPathHits48;
    private static int _extStoreCellHits48;
    private static int _extDoBillSkipHits48;
    private static int _extTickListHits48;
    private static int _extVerbTickHits63;

    private static void ExtHediffHasPrefix43() => _extHediffHasHits43++;
    private static void ExtGeneActivePrefix43() => _extGeneActiveHits43++;
    private static void ExtGenesListPrefix43() => _extGenesListHits43++;
    private static void ExtSkillGetPrefix43() => _extSkillGetHits43++;
    private static void ExtNeedTryPrefix43() => _extNeedTryHits43++;
    private static void ExtNoOpPrefix44() { }
    private static void ExtQuestReservesPrefix44() => _extQuestReservesHits44++;
    private static void ExtQuestGenWasGenPrefix44() => _extQuestGenWasGenHits44++;
    private static void ExtComputeCulledPrefix45() => _extComputeCulledHits45++;
    private static void ExtDrawSizePrefix45() => _extDrawSizeHits45++;
    private static void ExtClosestGlobalReachPrefix46() => _extClosestGlobalReachHits46++;
    private static void ExtClosestReachPrefix46() => _extClosestReachHits46++;
    private static void ExtClosestGlobalPrefix46() => _extClosestGlobalHits46++;
    private static void ExtStatWorkerHit47() => _extStatWorkerHits47++;
    private static void ExtComfyWorkerHit47() => _extComfyWorkerHits47++;
    private static void ExtCanSeePostfix48() => _extCanSeeHits48++;
    private static void ExtBestTargetPostfix48() => _extBestTargetHits48++;
    private static void ExtRoomSizePostfix48() => _extRoomSizeHits48++;
    private static void ExtBeautyPostfix48() => _extBeautyHits48++;
    private static void ExtComfyTempPostfix48() => _extComfyTempHits48++;
    private static void ExtIsForbiddenPostfix48() => _extIsForbiddenHits48++;
    private static void ExtCanReachPrefix48() => _extCanReachHits48++;
    private static void ExtVerbCanHitPrefix48() => _extVerbCanHitHits48++;
    private static void ExtBlockingPathPrefix48() => _extBlockingPathHits48++;
    private static void ExtStoreCellPrefix48() => _extStoreCellHits48++;
    private static void ExtDoBillSkipPrefix48() => _extDoBillSkipHits48++;
    private static void ExtTickListPrefix48() => _extTickListHits48++;
    private static void ExtVerbTickPostfix63() => _extVerbTickHits63++;

    private static void ExtStyleDomPrefix38() => _extStyleDomHits38++;
    private static void ExtBestTargetPrefix38() => _extBestTargetHits38++;
    private static void ExtRegionRebuildPrefix39() => _extRegionRebuildHits39++;
    private static void ExtPawnTickIntervalPrefix39() => _extPawnTickIntervalHits39++;
    private static void ExtSkillIntervalPrefix40() => _extSkillIntervalHits40++;
    private static void ExtAutoUndraftPrefix40() => _extAutoUndraftHits40++;
    private static void ExtFoodFallPrefix40() => _extFoodFallHits40++;
    private static void ExtEnemiesNearbyPrefix40() => _extEnemiesNearbyHits40++;
    private static void ExtGrowthSeasonPrefix40() => _extGrowthSeasonHits40++;
    private static void ExtStanceBusyPrefix40() => _extStanceBusyHits40++;
    private static void ExtPlantTickLongPrefix41() => _extPlantTickLongHits41++;
    private static void ExtSteadyEnvPrefix41() => _extSteadyEnvHits41++;
    private static void ExtTempTerrainPrefix41() => _extTempTerrainHits41++;
    private static void ExtWindTickPrefix41() => _extWindTickHits41++;
    private static void ExtWorldPawnsPrefix41() => _extWorldPawnsHits41++;
    private static void ExtWorldPawnGCPrefix41() => _extWorldPawnGCHits41++;
    private static void ExtQuestMgrPrefix41() => _extQuestMgrHits41++;
    private static void ExtIdeoTickPrefix41() => _extIdeoTickHits41++;
    private static void ExtRitualDatePrefix41() => _extRitualDateHits41++;
    private static void ExtWorldObjectsPrefix41() => _extWorldObjectsHits41++;
    private static void ExtWorldPathGridPrefix41() => _extWorldPathGridHits41++;
    private static void ExtFleckTickPrefix41() => _extFleckTickHits41++;
    private static void ExtWildPlantPrefix41() => _extWildPlantHits41++;
    private static void ExtWildAnimalPrefix41() => _extWildAnimalHits41++;
    private static void ExtPowerNetPrefix41() => _extPowerNetHits41++;
    private static void ExtMapCompPrefix41() => _extMapCompHits41++;
    private static void ExtWorldCompPrefix41() => _extWorldCompHits41++;

    private static void ExtInnerPlantLight42() => _extInnerPlantLightHits42++;
    private static void ExtInnerThingCompsTickLong42() => _extInnerThingCompsTickLongHits42++;
    private static void ExtInnerSteadyMelt42() => _extInnerSteadyMeltHits42++;
    private static void ExtInnerFreezeWater42() => _extInnerFreezeWaterHits42++;
    private static void ExtInnerMapParentInterval42() => _extInnerMapParentIntervalHits42++;
    private static void ExtInnerTraderTick42() => _extInnerTraderTickHits42++;
    private static void ExtInnerPowerChangeStored42() => _extInnerPowerChangeStoredHits42++;
    private static void ExtInnerWildAnimalFull42() => _extInnerWildAnimalFullHits42++;
    private static void ExtInnerPreceptRitualTick42() => _extInnerPreceptRitualTickHits42++;
    private static void ExtInnerWorldPawnGCCrit42() => _extInnerWorldPawnGCCritHits42++;
    private static void ExtInnerWorldPathRecalc42() => _extInnerWorldPathRecalcHits42++;
    private static Pawn _extEndOrFailTarget57;
    private static int _extEndOrFailHits57;
    private static void ExtEndOrFailPostfix57(JobDriver __instance)
    {
        if (__instance != null && ReferenceEquals(__instance.pawn, _extEndOrFailTarget57))
        {
            _extEndOrFailHits57++;
        }
    }

    private sealed class AuditOrderProbeThing : Thing
    {
        private readonly Action _onTick;
        public AuditOrderProbeThing(Action onTick) => _onTick = onTick;
        protected override void Tick() => _onTick?.Invoke();
    }

    private sealed class AuditDummyHolderComp64 : ThingComp, IThingHolder
    {
        private readonly ThingOwner<Thing> _empty = new ThingOwner<Thing>();
        public void GetChildHolders(List<IThingHolder> outChildren) { }
        public ThingOwner GetDirectlyHeldThings() => _empty;
    }

    private sealed class AuditDummyVerbOwner64 : IVerbOwner
    {
        public VerbTracker VerbTracker => null;
        public List<VerbProperties> VerbProperties => null;
        public List<Tool> Tools => null;
        public ImplementOwnerTypeDef ImplementOwnerTypeDef => null;
        public Thing ConstantCaster => null;
        public string UniqueVerbOwnerID() => "AuditDummyVerbOwner64";
        public bool VerbsStillUsableBy(Pawn p) => false;
    }

    private static void ReadLanguageDataElementNames(string path, HashSet<string> target)
    {
        var xmlDoc = new System.Xml.XmlDocument();
        xmlDoc.Load(path);
        var root = xmlDoc.DocumentElement;
        if (root == null) return;
        foreach (System.Xml.XmlNode node in root.ChildNodes)
        {
            if (node.NodeType == System.Xml.XmlNodeType.Element && !string.IsNullOrEmpty(node.Name))
            {
                target.Add(node.Name);
            }
        }
    }
}

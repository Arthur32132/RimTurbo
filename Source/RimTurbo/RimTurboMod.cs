using System;
using HarmonyLib;
using RimTurbo.Benchmarks;
using RimTurbo.Core;
using RimTurbo.UI;
using RimTurbo.Work;
using UnityEngine;
using Verse;

namespace RimTurbo;

public class RimTurboMod : Mod
{
    public static RimTurboSettings Settings { get; private set; }
    public static Harmony HarmonyInstance { get; private set; }
    public static string BenchMode { get; internal set; }
    public static bool OptimizationsActive { get; internal set; }
    public static bool ProfileActive { get; private set; }
    public static ModContentPack ContentPack { get; private set; }

    public RimTurboMod(ModContentPack content) : base(content)
    {
        ContentPack = content;
        Settings = GetSettings<RimTurboSettings>();
        HarmonyInstance = new Harmony(ModCompatibility.RimTurboHarmonyId);

        if (GenCommandLine.TryGetCommandLineArg("rimturbo-bench", out string benchMode) && !string.IsNullOrWhiteSpace(benchMode))
        {
            BenchMode = benchMode.Trim().ToLowerInvariant();
        }

        bool forceOptOff = BenchMode == "generate" || BenchMode == "generate-multimap" || BenchMode == "generate-crashlanded" ||
                           BenchMode == "baseline" || BenchMode == "fps_baseline" || GenCommandLine.CommandLineArgPassed("rimturbo-optoff") ||
                           ((BenchMode == "profile" || BenchMode == "generate-scenario") && !GenCommandLine.CommandLineArgPassed("rimturbo-opt"));

        OptimizationsActive = !forceOptOff && Settings.enableOptimizations;
        ProfileActive = BenchMode == "profile" || GenCommandLine.CommandLineArgPassed("rimturbo-profile");

        Log.Message($"[RimTurbo 1.7] Initializing on .NET {Environment.Version} ({Environment.ProcessorCount} logical CPUs). BenchMode={BenchMode ?? "none"}, OptimizationsActive={OptimizationsActive}, ProfileActive={ProfileActive}");

        if (BenchMode != null)
        {
            BenchmarkRunner.InstallHooks(HarmonyInstance, BenchMode);
        }

        if (ProfileActive)
        {
            DeepTickProfiler.Install(HarmonyInstance);
        }
    }

    internal static void ApplyOptimizationPatches(Harmony harmony)
    {
        SafeInstall("TurboSpinPool", () => TurboSpinPool.Install(harmony));
        SafeInstall("FastStatCache", () => FastStatCache.Install(harmony));
        SafeInstall("FastReservationCache", () => FastReservationCache.Install(harmony));
        SafeInstall("FastThingCompPatches", () => FastThingCompPatches.Install(harmony));
        SafeInstall("FastModdedLookupsPatches", () => FastModdedLookupsPatches.Install(harmony));
        SafeInstall("FastColonyThoughtCache", () => FastColonyThoughtCache.Install(harmony));
        SafeInstall("MapSpatialCache", () => MapSpatialCache.Install(harmony));
        SafeInstall("SpatialChunkIndex", () => SpatialChunkIndex.Install(harmony));
        SafeInstall("FastMapAndWorldPatches", () => FastMapAndWorldPatches.Install(harmony));
        SafeInstall("FastPawnTickPatches", () => FastPawnTickPatches.Install(harmony));
        SafeInstall("FastPathFinderPatches", () => FastPathFinderPatches.Install(harmony));
        SafeInstall("FastWorkAndSearchPatches", () => FastWorkAndSearchPatches.Install(harmony));
        SafeInstall("ParallelPreTickEngine", () => ParallelPreTickEngine.Install(harmony));
        SafeInstall("OverlayAndSpeedPatches", () => OverlayAndSpeedPatches.Install(harmony));
        SafeInstall("FastFrameRenderPatches", () => FastFrameRenderPatches.Install(harmony));
        SafeInstall("WorkAutoAssigner", () => WorkAutoAssigner.Install(harmony));
        SafeInstall("ColonistBarGrouping", () => ColonistBarGrouping.Install(harmony));
        Log.Message("[RimTurbo 1.7] Installed all multi-core, algorithmic, Work UI & ColonistBar Grouping patches.");
    }

    private static void SafeInstall(string moduleName, Action installAction)
    {
        try
        {
            installAction();
        }
        catch (Exception ex)
        {
            Log.Error($"[RimTurbo 1.7] Failed to install module {moduleName}: {ex}");
        }
    }

    public override string SettingsCategory() => "RimTurbo 1.7";

    public override void DoSettingsWindowContents(Rect inRect)
    {
        Settings.DoWindowContents(inRect);
    }

    public override void WriteSettings()
    {
        base.WriteSettings();
        if (BenchMode == null)
        {
            OptimizationsActive = Settings.enableOptimizations;
        }
        TurboSpinPool.ApplyRuntimeOptimizationState(Settings.enableOptimizations && Settings.enableParallelTicking && !ModCompatibility.IncompatibleMultiThreaderActive && Settings.maxWorkerThreads != 1 && OptimizationsActive);
        if (!Settings.enableOptimizations || !Settings.enableColonistBarGrouping)
        {
            ColonistBarGrouping.ResetAll();
            ColonistBarGrouping.MarkColonistsDirtySafe();
        }
    }
}

[StaticConstructorOnStartup]
public static class RimTurboStartup
{
    static RimTurboStartup()
    {
        ModCompatibility.DetectLoadedMods();

        Harmony harmony = RimTurboMod.HarmonyInstance;
        if (harmony != null && (RimTurboMod.OptimizationsActive || RimTurboMod.BenchMode == null))
        {
            RimTurboMod.ApplyOptimizationPatches(harmony);
        }

        // Unobtrusive post-update changelog letter & zero-idle Lag Inspector (UI only, independent of the optimization master switch).
        if (harmony != null && (RimTurboMod.BenchMode == null || RimTurboMod.BenchMode == "edgecases"))
        {
            try
            {
                ChangelogNotifier.Install(harmony);
                LagInspector.Install(harmony);
            }
            catch (Exception ex)
            {
                Log.Error($"[RimTurbo 1.7] Failed to install UI module ChangelogNotifier/LagInspector: {ex}");
            }
        }

        ModCompatibility.RefreshAllExternalPatchFlags();
        // Refresh again after ALL mods' [StaticConstructorOnStartup] and deferred startup hooks have finished,
        // and on Game.FinalizeInit so late patches installed inside GameComponent/MapComponent constructors are 100% detected!
        LongEventHandler.ExecuteWhenFinished(ModCompatibility.RefreshAllExternalPatchFlags);
        if (harmony != null)
        {
            var gameFinInit = AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit));
            if (gameFinInit != null)
            {
                harmony.Patch(gameFinInit, postfix: new HarmonyMethod(typeof(ModCompatibility), nameof(ModCompatibility.RefreshAllExternalPatchFlags)));
            }
        }
    }
}

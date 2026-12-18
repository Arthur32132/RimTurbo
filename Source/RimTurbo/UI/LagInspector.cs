using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimTurbo.Core;
using RimTurbo.Work;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimTurbo.UI;

/// <summary>
/// Lightweight, zero-idle-overhead live TPS &amp; Lag Inspector ("Что тормозит мою колонию?").
/// Sampling hooks early-return on a single static bool when closed and automatically stop on window close.
/// Attributes MapComponent / GameComponent / WorldComponent tick costs directly to their owning ModContentPack.
/// </summary>
public static class LagInspector
{
    public enum SubsystemId : byte
    {
        TotalTick = 0,
        TickListNormal = 1,
        TickListRare = 2,
        TickListLong = 3,
        MapPrePost = 4,
        MapComponents = 5,
        GameComponents = 6,
        WorldComponents = 7,
        WorldPawns = 8,
        QuestManager = 9,
        Storyteller = 10,
        AlertsUpdate = 11,
        RenderDynamic = 12,
        RenderMapMesh = 13,
        Count = 14
    }

    public struct SubsystemSnapshot
    {
        public SubsystemId Id;
        public bool IsFrameMetric;
        public double MeanMs;
        public double PeakMs;
        public double SharePct;
        public int SampleCount;
    }

    public struct ComponentSnapshot
    {
        public string ModName;
        public string ComponentName;
        public string Kind;
        public double MeanMs;
        public double PeakMs;
        public double SharePct;
    }

    public struct ModUsageSnapshot
    {
        public string ModName;
        public string HeaviestComponent;
        public int ComponentCount;
        public double MeanMs;
        public double PeakMs;
        public double SharePct;
    }

    public struct ColonyMetrics
    {
        public int MapsCount;
        public int Colonists;
        public int Animals;
        public int Hostiles;
        public int SpawnedPawns;
        public int SpawnedThings;
        public int Haulables;
        public int Filth;
        public int ActiveBills;
        public int WorldPawnsAlive;
        public int ActiveQuests;
        public int ActiveModsCount;
    }

    private sealed class ComponentSample
    {
        public string ModName;
        public string ShortName;
        public string Kind;
        public long TotalSwTicks;
        public long PeakSwTicks;
        public int Calls;
    }

    private readonly struct ComponentMeta
    {
        public readonly string ModName;
        public readonly string ShortName;
        public readonly string Kind;

        public ComponentMeta(string modName, string shortName, string kind)
        {
            ModName = modName;
            ShortName = shortName;
            Kind = kind;
        }
    }

    private const int SubCount = (int)SubsystemId.Count;
    private const int HistoryCapacity = 240;

    private static readonly double SwTicksToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly long[] SubTotalSwTicks = new long[SubCount];
    private static readonly long[] SubPeakSwTicks = new long[SubCount];
    private static readonly int[] SubSamples = new int[SubCount];
    private static readonly double[] TickMsRing = new double[HistoryCapacity];
    private static readonly double[] TickSortScratch = new double[HistoryCapacity];

    private static readonly Dictionary<Type, ComponentMeta> MetaCache = new(128);
    private static readonly Dictionary<Type, ComponentSample> ComponentSamples = new(128);

    private static bool _installed;
    private static volatile bool _sampling;
    private static int _tickSamplesTotal;
    private static int _frameSamplesTotal;
    private static int _tickRingCursor;
    private static int _tickRingFilled;

    private static long _sampleStartSw;
    private static int _sampleStartGameTick;
    private static int _sampleStartFrame;
    private static long _totalAllocBytesInTicks;
    private static long _currentTickStartSw;
    private static long _currentTickStartAlloc;

    private static bool _extMapCompTickPatch;
    private static bool _extGameCompTickPatch;
    private static bool _extWorldCompTickPatch;
    private static MethodInfo _miMapCompTick;
    private static MethodInfo _miGameCompTick;
    private static MethodInfo _miWorldCompTick;

    // Cached snapshot refreshed every ~0.35s for smooth zero-flicker UI
    private static float _nextSnapshotRefreshRealtime;
    private static double _snapMeanTickMs;
    private static double _snapP95TickMs;
    private static double _snapMaxTickMs;
    private static double _snapTps;
    private static double _snapFps;
    private static double _snapGcKbPerTick;
    private static int _snapTickCount;
    private static readonly List<SubsystemSnapshot> SnapSubsystems = new(SubCount);
    private static readonly List<ModUsageSnapshot> SnapMods = new(32);
    private static readonly List<ComponentSnapshot> SnapComponents = new(64);
    private static ColonyMetrics _snapColony;
    private static readonly List<string> SnapHints = new(12);
    private static readonly List<string> SnapYieldedHooks = new(24);
    private static readonly Dictionary<string, ModUsageSnapshot> ModAggScratch = new(32, StringComparer.Ordinal);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "tickType")]
    private static extern ref TickerType GetTickListType(TickList instance);

    public static bool IsSampling
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _sampling;
    }

    public static int SampledTicks => _snapTickCount;
    public static double MeanTickMs => _snapMeanTickMs;
    public static double P95TickMs => _snapP95TickMs;
    public static double MaxTickMs => _snapMaxTickMs;
    public static double MeasuredTps => _snapTps;
    public static double MeasuredFps => _snapFps;
    public static double GcKbPerTick => _snapGcKbPerTick;
    public static ColonyMetrics LatestColonyMetrics => _snapColony;
    public static IReadOnlyList<SubsystemSnapshot> LatestSubsystems => SnapSubsystems;
    public static IReadOnlyList<ModUsageSnapshot> LatestMods => SnapMods;
    public static IReadOnlyList<ComponentSnapshot> LatestComponents => SnapComponents;
    public static IReadOnlyList<string> LatestHints => SnapHints;
    public static IReadOnlyList<string> LatestYieldedHooks => SnapYieldedHooks;

    public static void Install(Harmony harmony)
    {
        if (_installed || harmony == null) return;
        _installed = true;

        TryPatchPair(harmony, AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)),
            nameof(DoSingleTickPrefix), nameof(DoSingleTickPostfix), Priority.First, Priority.Last);

        TryPatchPair(harmony, AccessTools.Method(typeof(TickList), nameof(TickList.Tick)),
            nameof(TickListPrefix), nameof(TickListPostfix), Priority.First, Priority.Last);

        TryPatchPair(harmony, AccessTools.Method(typeof(Map), nameof(Map.MapPreTick)),
            nameof(MapPrePostPrefix), nameof(MapPrePostPostfix), Priority.First, Priority.Last);

        TryPatchPair(harmony, AccessTools.Method(typeof(Map), nameof(Map.MapPostTick)),
            nameof(MapPrePostPrefix), nameof(MapPrePostPostfix), Priority.First, Priority.Last);

        _miMapCompTick = AccessTools.Method(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick));
        if (_miMapCompTick != null)
        {
            harmony.Patch(_miMapCompTick,
                prefix: new HarmonyMethod(typeof(LagInspector), nameof(MapComponentTickPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(LagInspector), nameof(MapComponentTickPostfix)) { priority = Priority.Last });
        }

        _miGameCompTick = AccessTools.Method(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentTick));
        if (_miGameCompTick != null)
        {
            harmony.Patch(_miGameCompTick,
                prefix: new HarmonyMethod(typeof(LagInspector), nameof(GameComponentTickPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(LagInspector), nameof(GameComponentTickPostfix)) { priority = Priority.Last });
        }

        _miWorldCompTick = AccessTools.Method(typeof(WorldComponentUtility), nameof(WorldComponentUtility.WorldComponentTick));
        if (_miWorldCompTick != null)
        {
            harmony.Patch(_miWorldCompTick,
                prefix: new HarmonyMethod(typeof(LagInspector), nameof(WorldComponentTickPrefix)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(LagInspector), nameof(WorldComponentTickPostfix)) { priority = Priority.Last });
        }

        TryPatchPair(harmony, AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.WorldPawnsTick)),
            nameof(WorldPawnsPrefix), nameof(WorldPawnsPostfix), Priority.First, Priority.Last);

        TryPatchPair(harmony, AccessTools.Method(typeof(QuestManager), nameof(QuestManager.QuestManagerTick)),
            nameof(QuestManagerPrefix), nameof(QuestManagerPostfix), Priority.First, Priority.Last);

        TryPatchPair(harmony, AccessTools.Method(typeof(Storyteller), nameof(Storyteller.StorytellerTick)),
            nameof(StorytellerPrefix), nameof(StorytellerPostfix), Priority.First, Priority.Last);

        TryPatchPair(harmony, AccessTools.Method(typeof(AlertsReadout), nameof(AlertsReadout.AlertsReadoutUpdate)),
            nameof(AlertsUpdatePrefix), nameof(AlertsUpdatePostfix), Priority.First, Priority.Last);

        TryPatchPair(harmony, AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)),
            nameof(RenderDynamicPrefix), nameof(RenderDynamicPostfix), Priority.First, Priority.Last);

        TryPatchPair(harmony, AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.MapMeshDrawerUpdate_First)),
            nameof(RenderMapMeshPrefix), nameof(RenderMapMeshPostfix), Priority.First, Priority.Last);
    }

    private static void TryPatchPair(Harmony harmony, MethodInfo target, string prefixName, string postfixName, int prePrio, int postPrio)
    {
        if (target == null) return;
        harmony.Patch(
            target,
            prefix: new HarmonyMethod(typeof(LagInspector), prefixName) { priority = prePrio },
            postfix: new HarmonyMethod(typeof(LagInspector), postfixName) { priority = postPrio });
    }

    public static void OpenWindow()
    {
        if (Find.WindowStack == null) return;
        Dialog_RimTurboLagInspector existing = Find.WindowStack.WindowOfType<Dialog_RimTurboLagInspector>();
        if (existing != null)
        {
            existing.Close(doCloseSound: true);
            return;
        }
        Find.WindowStack.Add(new Dialog_RimTurboLagInspector());
    }

    public static void StartSampling(bool resetData = false)
    {
        if (resetData)
        {
            ResetData();
        }
        ModCompatibility.RefreshAllExternalPatchFlags();
        _extMapCompTickPatch = ModCompatibility.HasExternalHarmonyPatch(_miMapCompTick);
        _extGameCompTickPatch = ModCompatibility.HasExternalHarmonyPatch(_miGameCompTick);
        _extWorldCompTickPatch = ModCompatibility.HasExternalHarmonyPatch(_miWorldCompTick);
        if (_sampleStartSw == 0L)
        {
            _sampleStartSw = Stopwatch.GetTimestamp();
            _sampleStartGameTick = Find.TickManager?.TicksGame ?? 0;
            _sampleStartFrame = Time.frameCount;
        }
        _sampling = true;
        _nextSnapshotRefreshRealtime = 0f;
    }

    public static void StopSampling()
    {
        _sampling = false;
    }

    public static void ResetData()
    {
        Array.Clear(SubTotalSwTicks, 0, SubCount);
        Array.Clear(SubPeakSwTicks, 0, SubCount);
        Array.Clear(SubSamples, 0, SubCount);
        Array.Clear(TickMsRing, 0, HistoryCapacity);
        ComponentSamples.Clear();
        _tickSamplesTotal = 0;
        _frameSamplesTotal = 0;
        _tickRingCursor = 0;
        _tickRingFilled = 0;
        _totalAllocBytesInTicks = 0L;
        _sampleStartSw = Stopwatch.GetTimestamp();
        _sampleStartGameTick = Find.TickManager?.TicksGame ?? 0;
        _sampleStartFrame = Time.frameCount;
        _snapMeanTickMs = 0.0;
        _snapP95TickMs = 0.0;
        _snapMaxTickMs = 0.0;
        _snapTps = 0.0;
        _snapFps = 0.0;
        _snapGcKbPerTick = 0.0;
        _snapTickCount = 0;
        SnapSubsystems.Clear();
        SnapMods.Clear();
        SnapComponents.Clear();
        _nextSnapshotRefreshRealtime = 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordSub(SubsystemId id, long elapsedSwTicks)
    {
        int i = (int)id;
        SubTotalSwTicks[i] += elapsedSwTicks;
        if (elapsedSwTicks > SubPeakSwTicks[i]) SubPeakSwTicks[i] = elapsedSwTicks;
        SubSamples[i]++;
    }

    private static ComponentMeta ResolveComponentMeta(Type t, string kind)
    {
        if (MetaCache.TryGetValue(t, out ComponentMeta cached))
        {
            return cached;
        }

        string modName = ResolveAssemblyModName(t.Assembly);
        string shortName = t.Name;
        var meta = new ComponentMeta(modName, shortName, kind);
        MetaCache[t] = meta;
        return meta;
    }

    public static string ResolveAssemblyModName(Assembly asm)
    {
        if (asm == null) return "Unknown";
        string asmName = asm.GetName().Name ?? "";
        if (string.Equals(asmName, "Assembly-CSharp", StringComparison.OrdinalIgnoreCase))
        {
            return "RimWorld (Core)";
        }

        List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
        if (mods != null)
        {
            for (int i = 0; i < mods.Count; i++)
            {
                ModContentPack mc = mods[i];
                List<Assembly> loaded = mc?.assemblies?.loadedAssemblies;
                if (loaded != null && loaded.Contains(asm))
                {
                    return !string.IsNullOrWhiteSpace(mc.Name) ? mc.Name : (mc.PackageIdPlayerFacing ?? asmName);
                }
            }
        }
        return string.IsNullOrWhiteSpace(asmName) ? "Unknown" : asmName;
    }

    private static void RecordComponent(Type t, string kind, long elapsedSwTicks)
    {
        if (t == null) return;
        if (!ComponentSamples.TryGetValue(t, out ComponentSample s))
        {
            ComponentMeta meta = ResolveComponentMeta(t, kind);
            s = new ComponentSample
            {
                ModName = meta.ModName,
                ShortName = meta.ShortName,
                Kind = meta.Kind
            };
            ComponentSamples[t] = s;
        }
        s.TotalSwTicks += elapsedSwTicks;
        if (elapsedSwTicks > s.PeakSwTicks) s.PeakSwTicks = elapsedSwTicks;
        s.Calls++;
    }

    // ---------------- Harmony Sampling Hooks (zero cost when _sampling == false) ----------------

    public static void DoSingleTickPrefix()
    {
        if (!_sampling) return;
        _currentTickStartSw = Stopwatch.GetTimestamp();
        _currentTickStartAlloc = GC.GetTotalAllocatedBytes(precise: false);
    }

    public static void DoSingleTickPostfix()
    {
        if (!_sampling || _currentTickStartSw == 0L) return;
        long elapsed = Stopwatch.GetTimestamp() - _currentTickStartSw;
        _currentTickStartSw = 0L;
        long allocDelta = GC.GetTotalAllocatedBytes(precise: false) - _currentTickStartAlloc;
        if (allocDelta > 0L) _totalAllocBytesInTicks += allocDelta;

        RecordSub(SubsystemId.TotalTick, elapsed);
        _tickSamplesTotal++;

        double ms = elapsed * SwTicksToMs;
        TickMsRing[_tickRingCursor] = ms;
        _tickRingCursor = (_tickRingCursor + 1) % HistoryCapacity;
        if (_tickRingFilled < HistoryCapacity) _tickRingFilled++;
    }

    public static void TickListPrefix(out long __state)
    {
        __state = _sampling ? Stopwatch.GetTimestamp() : 0L;
    }

    public static void TickListPostfix(TickList __instance, long __state)
    {
        if (__state == 0L || __instance == null) return;
        long elapsed = Stopwatch.GetTimestamp() - __state;
        TickerType tt = GetTickListType(__instance);
        SubsystemId id = tt switch
        {
            TickerType.Rare => SubsystemId.TickListRare,
            TickerType.Long => SubsystemId.TickListLong,
            _ => SubsystemId.TickListNormal
        };
        RecordSub(id, elapsed);
    }

    public static void MapPrePostPrefix(out long __state)
    {
        __state = _sampling ? Stopwatch.GetTimestamp() : 0L;
    }

    public static void MapPrePostPostfix(long __state)
    {
        if (__state == 0L) return;
        RecordSub(SubsystemId.MapPrePost, Stopwatch.GetTimestamp() - __state);
    }

    public static bool MapComponentTickPrefix(Map map, out long __state)
    {
        if (!_sampling || map == null)
        {
            __state = 0L;
            return true;
        }
        if (_extMapCompTickPatch)
        {
            __state = Stopwatch.GetTimestamp();
            return true;
        }

        __state = 0L;
        long totalStart = Stopwatch.GetTimestamp();
        List<MapComponent> comps = map.components;
        if (comps != null)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                MapComponent mc = comps[i];
                if (mc == null) continue;
                long cStart = Stopwatch.GetTimestamp();
                try
                {
                    mc.MapComponentTick();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
                RecordComponent(mc.GetType(), "MapComp", Stopwatch.GetTimestamp() - cStart);
            }
        }
        RecordSub(SubsystemId.MapComponents, Stopwatch.GetTimestamp() - totalStart);
        return false;
    }

    public static void MapComponentTickPostfix(long __state)
    {
        if (__state == 0L) return;
        RecordSub(SubsystemId.MapComponents, Stopwatch.GetTimestamp() - __state);
    }

    public static bool GameComponentTickPrefix(out long __state)
    {
        if (!_sampling)
        {
            __state = 0L;
            return true;
        }
        if (_extGameCompTickPatch)
        {
            __state = Stopwatch.GetTimestamp();
            return true;
        }

        __state = 0L;
        long totalStart = Stopwatch.GetTimestamp();
        List<GameComponent> comps = Current.Game?.components;
        if (comps != null)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                GameComponent gc = comps[i];
                if (gc == null) continue;
                long cStart = Stopwatch.GetTimestamp();
                try
                {
                    gc.GameComponentTick();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
                RecordComponent(gc.GetType(), "GameComp", Stopwatch.GetTimestamp() - cStart);
            }
        }
        RecordSub(SubsystemId.GameComponents, Stopwatch.GetTimestamp() - totalStart);
        return false;
    }

    public static void GameComponentTickPostfix(long __state)
    {
        if (__state == 0L) return;
        RecordSub(SubsystemId.GameComponents, Stopwatch.GetTimestamp() - __state);
    }

    public static bool WorldComponentTickPrefix(World world, out long __state)
    {
        if (!_sampling || world == null)
        {
            __state = 0L;
            return true;
        }
        if (_extWorldCompTickPatch)
        {
            __state = Stopwatch.GetTimestamp();
            return true;
        }

        __state = 0L;
        long totalStart = Stopwatch.GetTimestamp();
        List<WorldComponent> comps = world.components;
        if (comps != null)
        {
            for (int i = 0; i < comps.Count; i++)
            {
                WorldComponent wc = comps[i];
                if (wc == null) continue;
                long cStart = Stopwatch.GetTimestamp();
                try
                {
                    wc.WorldComponentTick();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
                RecordComponent(wc.GetType(), "WorldComp", Stopwatch.GetTimestamp() - cStart);
            }
        }
        RecordSub(SubsystemId.WorldComponents, Stopwatch.GetTimestamp() - totalStart);
        return false;
    }

    public static void WorldComponentTickPostfix(long __state)
    {
        if (__state == 0L) return;
        RecordSub(SubsystemId.WorldComponents, Stopwatch.GetTimestamp() - __state);
    }

    public static void WorldPawnsPrefix(out long __state) => __state = _sampling ? Stopwatch.GetTimestamp() : 0L;
    public static void WorldPawnsPostfix(long __state) { if (__state != 0L) RecordSub(SubsystemId.WorldPawns, Stopwatch.GetTimestamp() - __state); }

    public static void QuestManagerPrefix(out long __state) => __state = _sampling ? Stopwatch.GetTimestamp() : 0L;
    public static void QuestManagerPostfix(long __state) { if (__state != 0L) RecordSub(SubsystemId.QuestManager, Stopwatch.GetTimestamp() - __state); }

    public static void StorytellerPrefix(out long __state) => __state = _sampling ? Stopwatch.GetTimestamp() : 0L;
    public static void StorytellerPostfix(long __state) { if (__state != 0L) RecordSub(SubsystemId.Storyteller, Stopwatch.GetTimestamp() - __state); }

    public static void AlertsUpdatePrefix(out long __state) => __state = _sampling ? Stopwatch.GetTimestamp() : 0L;
    public static void AlertsUpdatePostfix(long __state)
    {
        if (__state == 0L) return;
        RecordSub(SubsystemId.AlertsUpdate, Stopwatch.GetTimestamp() - __state);
        _frameSamplesTotal++;
    }

    public static void RenderDynamicPrefix(out long __state) => __state = _sampling ? Stopwatch.GetTimestamp() : 0L;
    public static void RenderDynamicPostfix(long __state) { if (__state != 0L) RecordSub(SubsystemId.RenderDynamic, Stopwatch.GetTimestamp() - __state); }

    public static void RenderMapMeshPrefix(out long __state) => __state = _sampling ? Stopwatch.GetTimestamp() : 0L;
    public static void RenderMapMeshPostfix(long __state) { if (__state != 0L) RecordSub(SubsystemId.RenderMapMesh, Stopwatch.GetTimestamp() - __state); }

    // ---------------- Snapshot Computation ----------------

    public static void RefreshSnapshotIfDue(bool force = false)
    {
        float now = Time.unscaledTime;
        if (!force && now < _nextSnapshotRefreshRealtime && now >= _nextSnapshotRefreshRealtime - 2f)
        {
            return;
        }
        _nextSnapshotRefreshRealtime = now + 0.35f;

        _snapTickCount = _tickSamplesTotal;
        double tickDenom = Math.Max(1, _tickSamplesTotal);
        double frameDenom = Math.Max(1, _frameSamplesTotal);

        long totalTickSw = SubTotalSwTicks[(int)SubsystemId.TotalTick];
        _snapMeanTickMs = _tickSamplesTotal > 0 ? (totalTickSw * SwTicksToMs) / tickDenom : (Find.TickManager?.MeanTickTime ?? 0f);
        _snapMaxTickMs = SubPeakSwTicks[(int)SubsystemId.TotalTick] * SwTicksToMs;
        _snapGcKbPerTick = _tickSamplesTotal > 0 ? (_totalAllocBytesInTicks / 1024.0) / tickDenom : 0.0;

        if (_tickRingFilled > 0)
        {
            Array.Copy(TickMsRing, TickSortScratch, _tickRingFilled);
            Array.Sort(TickSortScratch, 0, _tickRingFilled);
            int p95Idx = Math.Min(_tickRingFilled - 1, (int)(_tickRingFilled * 0.95));
            _snapP95TickMs = TickSortScratch[p95Idx];
        }
        else
        {
            _snapP95TickMs = _snapMeanTickMs;
        }

        double elapsedSec = _sampleStartSw > 0L ? (Stopwatch.GetTimestamp() - _sampleStartSw) / (double)Stopwatch.Frequency : 0.0;
        if (elapsedSec >= 0.15)
        {
            int curGameTick = Find.TickManager?.TicksGame ?? _sampleStartGameTick;
            _snapTps = Math.Max(0.0, (curGameTick - _sampleStartGameTick) / elapsedSec);
            _snapFps = Math.Max(0.0, (Time.frameCount - _sampleStartFrame) / elapsedSec);
        }

        // Subsystems breakdown
        SnapSubsystems.Clear();
        double baseTickMs = Math.Max(0.0001, _snapMeanTickMs);
        for (int i = 1; i < SubCount; i++)
        {
            SubsystemId sid = (SubsystemId)i;
            bool isFrame = sid == SubsystemId.AlertsUpdate || sid == SubsystemId.RenderDynamic || sid == SubsystemId.RenderMapMesh;
            int cnt = SubSamples[i];
            double mean = isFrame
                ? (cnt > 0 ? (SubTotalSwTicks[i] * SwTicksToMs) / Math.Max(1, cnt) : 0.0)
                : (_tickSamplesTotal > 0 ? (SubTotalSwTicks[i] * SwTicksToMs) / tickDenom : 0.0);
            double peak = SubPeakSwTicks[i] * SwTicksToMs;
            double share = isFrame ? 0.0 : Math.Min(100.0, (mean / baseTickMs) * 100.0);
            SnapSubsystems.Add(new SubsystemSnapshot
            {
                Id = sid,
                IsFrameMetric = isFrame,
                MeanMs = mean,
                PeakMs = peak,
                SharePct = share,
                SampleCount = cnt
            });
        }
        SnapSubsystems.Sort(static (a, b) =>
        {
            if (a.IsFrameMetric != b.IsFrameMetric) return a.IsFrameMetric ? 1 : -1;
            return b.MeanMs.CompareTo(a.MeanMs);
        });

        // Per-component & Per-mod aggregation
        SnapComponents.Clear();
        ModAggScratch.Clear();
        foreach (KeyValuePair<Type, ComponentSample> kv in ComponentSamples)
        {
            ComponentSample cs = kv.Value;
            double mean = _tickSamplesTotal > 0 ? (cs.TotalSwTicks * SwTicksToMs) / tickDenom : 0.0;
            double peak = cs.PeakSwTicks * SwTicksToMs;
            double share = Math.Min(100.0, (mean / baseTickMs) * 100.0);
            SnapComponents.Add(new ComponentSnapshot
            {
                ModName = cs.ModName,
                ComponentName = cs.ShortName,
                Kind = cs.Kind,
                MeanMs = mean,
                PeakMs = peak,
                SharePct = share
            });

            if (ModAggScratch.TryGetValue(cs.ModName, out ModUsageSnapshot agg))
            {
                agg.MeanMs += mean;
                agg.SharePct = Math.Min(100.0, (agg.MeanMs / baseTickMs) * 100.0);
                agg.ComponentCount++;
                if (mean > agg.PeakMs)
                {
                    agg.PeakMs = mean;
                    agg.HeaviestComponent = cs.ShortName;
                }
                ModAggScratch[cs.ModName] = agg;
            }
            else
            {
                ModAggScratch[cs.ModName] = new ModUsageSnapshot
                {
                    ModName = cs.ModName,
                    HeaviestComponent = cs.ShortName,
                    ComponentCount = 1,
                    MeanMs = mean,
                    PeakMs = mean,
                    SharePct = share
                };
            }
        }
        SnapComponents.Sort(static (a, b) => b.MeanMs.CompareTo(a.MeanMs));
        SnapMods.Clear();
        foreach (ModUsageSnapshot m in ModAggScratch.Values)
        {
            SnapMods.Add(m);
        }
        SnapMods.Sort(static (a, b) => b.MeanMs.CompareTo(a.MeanMs));

        // Live Colony Entity Complexity
        ColonyMetrics cm = default;
        cm.ActiveModsCount = LoadedModManager.RunningModsListForReading?.Count ?? 0;
        List<Map> maps = Find.Maps;
        cm.MapsCount = maps?.Count ?? 0;
        if (maps != null)
        {
            for (int m = 0; m < maps.Count; m++)
            {
                Map map = maps[m];
                if (map == null) continue;
                cm.Colonists += map.mapPawns?.FreeColonistsSpawnedCount ?? 0;
                cm.SpawnedPawns += map.mapPawns?.AllPawnsSpawnedCount ?? 0;
                cm.SpawnedThings += map.listerThings?.AllThings?.Count ?? 0;
                cm.Haulables += map.listerHaulables?.ThingsPotentiallyNeedingHauling()?.Count ?? 0;
                cm.Filth += map.listerFilthInHomeArea?.FilthInHomeArea?.Count ?? 0;

                IReadOnlyList<Pawn> allPawns = map.mapPawns?.AllPawnsSpawned;
                if (allPawns != null)
                {
                    for (int p = 0; p < allPawns.Count; p++)
                    {
                        Pawn pawn = allPawns[p];
                        if (pawn == null) continue;
                        if (pawn.RaceProps?.Animal == true) cm.Animals++;
                        if (pawn.HostileTo(Faction.OfPlayer)) cm.Hostiles++;
                    }
                }

                List<Thing> workTables = map.listerThings?.ThingsInGroup(ThingRequestGroup.BuildingArtificial);
                if (workTables != null)
                {
                    for (int b = 0; b < workTables.Count; b++)
                    {
                        if (workTables[b] is IBillGiver bg && bg.BillStack != null)
                        {
                            cm.ActiveBills += bg.BillStack.Count;
                        }
                    }
                }
            }
        }
        cm.WorldPawnsAlive = Find.WorldPawns?.AllPawnsAlive?.Count ?? 0;
        if (Find.QuestManager?.QuestsListForReading != null)
        {
            List<Quest> qs = Find.QuestManager.QuestsListForReading;
            for (int i = 0; i < qs.Count; i++)
            {
                if (qs[i] != null && qs[i].State == QuestState.Ongoing) cm.ActiveQuests++;
            }
        }
        _snapColony = cm;

        // Yielded Hooks & Smart Recommendations
        CollectYieldedHooks(SnapYieldedHooks);
        BuildActionableHints(SnapHints);
    }

    private static void CollectYieldedHooks(List<string> outList)
    {
        outList.Clear();
        if (FastStatCache.HasExternalOuterStatPatch) outList.Add("FastStatCache (Outer)");
        else if (FastStatCache.HasExternalStatWorkerPatch) outList.Add("FastStatCache (Inner Miss)");
        if (FastStatCache.HasExternalUncacheableStatPatch) outList.Add("FastStatCache (SameTick TTL)");
        if (FastPawnTickPatches.HasExternalParallelBlockingTickPatch) outList.Add("ParallelPawnStep");
        if (FastPawnTickPatches.HasExternalPatherCellTransitionPatch) outList.Add("PatherCellTransition");
        if (FastPawnTickPatches.HasExternalSituationalThoughtCreationPatch) outList.Add("SituationalThoughts");
        if (FastWorkAndSearchPatches.HasExternalCanReachOrDoorPatch) outList.Add("CanReachCache");
        if (FastWorkAndSearchPatches.HasExternalBillIngredientsPatch) outList.Add("BillIngredientsFastSkip");
        if (FastWorkAndSearchPatches.HasExternalStoreCellPatch) outList.Add("StoreCellFastSkip");
        if (FastWorkAndSearchPatches.HasExternalVerbCanHitPatch) outList.Add("VerbLOSCache");
        if (FastPathFinderPatches.HasExternalPathFinderPatch) outList.Add("SparsePathFinder");
        if (SpatialChunkIndex.HasExternalDrawPatch) outList.Add("SpatialDynamicDraw");
        if (OverlayAndSpeedPatches.HasExternalPortraitsPatch) outList.Add("PortraitsFastCache");
        if (ColonistBarGrouping.HasExternalBarOverhaulPatch)
            outList.Add($"ColonistBarGrouping -> {ColonistBarGrouping.ExternalBarOverhaulOwner ?? "External"}");
        else if (OverlayAndSpeedPatches.HasExternalDrawColonistPatch)
            outList.Add("ColonistBarFastDraw");
        if (OverlayAndSpeedPatches.HasExternalMoteProgressBarPatch) outList.Add("ZoomProgressBarCull");
        if (FastFrameRenderPatches.HasExternalDrawThingLabelPatch) outList.Add("DrawThingLabelFast");
        if (FastFrameRenderPatches.HasExternalAlertRecalculatePatch) outList.Add("AlertSameTickGuard");
        if (FastFrameRenderPatches.HasExternalBreakRiskAlertPatch) outList.Add("BreakRiskSinglePass");
        if (FastModdedLookupsPatches.HasExternalInvisibilityPatch) outList.Add("InvisibilityFastCache");
    }

    private static void BuildActionableHints(List<string> hints)
    {
        hints.Clear();
        RimTurboSettings s = RimTurboMod.Settings;

        if (s != null && !s.enableOptimizations)
        {
            hints.Add(WorkAutoAssigner.Tr("RimTurbo_Lag_HintMasterOff",
                "RimTurbo master switch is OFF — enable it in Mod Settings to accelerate simulation & rendering."));
        }
        else if (s != null && (!s.enableParallelTicking || s.maxWorkerThreads == 1) && !ModCompatibility.IncompatibleMultiThreaderActive)
        {
            hints.Add(WorkAutoAssigner.Tr("RimTurbo_Lag_HintParallelOff",
                "Multi-core parallel ticking is currently disabled (Main Thread Only). Enabling Auto P-cores boosts 30+ pawn colonies significantly."));
        }

        if (ModCompatibility.IncompatibleMultiThreaderActive)
        {
            hints.Add(WorkAutoAssigner.TrFmt("RimTurbo_Lag_HintIncompatMt",
                "Incompatible multi-threader detected ({0}): RimTurbo workers are paused. Remove one multi-threader for best stability and speed.",
                ModCompatibility.DetectedIncompatibleMultiThreaderName ?? "External"));
        }

        if (ModCompatibility.DetectedOverlappingPerfMods.Count > 0)
        {
            hints.Add(WorkAutoAssigner.TrFmt("RimTurbo_Lag_HintOverlapPerf",
                "Overlapping performance mod(s) detected: {0}. Disable duplicate StatCache / Alert throttling in the other mod to avoid wasted overhead.",
                string.Join(", ", ModCompatibility.DetectedOverlappingPerfMods)));
        }

        // Check heaviest non-Core mod in component sampling
        for (int i = 0; i < SnapMods.Count; i++)
        {
            ModUsageSnapshot m = SnapMods[i];
            if (m.ModName == "RimWorld (Core)") continue;
            if (m.MeanMs >= 0.25 || m.SharePct >= 10.0)
            {
                hints.Add(WorkAutoAssigner.TrFmt("RimTurbo_Lag_HintHeavyMod",
                    "Heavy mod tick detected: {0} uses {1} ms/tick ({2}% of tick; top: {3}).",
                    m.ModName,
                    m.MeanMs.ToString("F2"),
                    m.SharePct.ToString("F1"),
                    m.HeaviestComponent));
            }
            break;
        }

        if (_snapColony.Haulables >= 1500)
        {
            hints.Add(WorkAutoAssigner.TrFmt("RimTurbo_Lag_HintHaulables",
                "High unhauled item backlog ({0} haulables). Adding shelves/stockpiles or dedicated haulers reduces WorkGiver scan pressure.",
                _snapColony.Haulables));
        }
        if (_snapColony.Filth >= 400)
        {
            hints.Add(WorkAutoAssigner.TrFmt("RimTurbo_Lag_HintFilth",
                "Large amount of home-area filth ({0}). Cleaning crews or rain-clean mechanics reduce beauty & room-stat churn.",
                _snapColony.Filth));
        }
        if (_snapColony.WorldPawnsAlive >= 1500)
        {
            hints.Add(WorkAutoAssigner.TrFmt("RimTurbo_Lag_HintWorldPawns",
                "Many alive World Pawns ({0}) in the save. Keeping world pawn count reasonable improves periodic GC & faction tick spikes.",
                _snapColony.WorldPawnsAlive));
        }
        if (_snapColony.ActiveBills >= 120)
        {
            hints.Add(WorkAutoAssigner.TrFmt("RimTurbo_Lag_HintBills",
                "High active workbench bill count ({0}). Pausing unused bills or restricting ingredient search radii improves crafting tick speed.",
                _snapColony.ActiveBills));
        }

        if (hints.Count == 0)
        {
            hints.Add(WorkAutoAssigner.Tr("RimTurbo_Lag_HintAllGood",
                "Colony health looks great — no major bottleneck warnings detected right now."));
        }
    }

    public static string GetSubsystemDisplayName(SubsystemId id) => id switch
    {
        SubsystemId.TickListNormal => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_Normal", "Pawns, Projectiles & Active Things (Normal Tick)"),
        SubsystemId.TickListRare => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_Rare", "Rare Ticks (every 250 ticks)"),
        SubsystemId.TickListLong => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_Long", "Long Ticks — Plants & Decay (every 2000 ticks)"),
        SubsystemId.MapPrePost => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_Map", "Map Subsystems (Weather, Glow, Haulables, Regions)"),
        SubsystemId.MapComponents => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_MapComp", "MapComponents (Vanilla + Mods)"),
        SubsystemId.GameComponents => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_GameComp", "GameComponents (Vanilla + Mods)"),
        SubsystemId.WorldComponents => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_WorldComp", "WorldComponents (Vanilla + Mods)"),
        SubsystemId.WorldPawns => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_WorldPawns", "World Pawns Simulation"),
        SubsystemId.QuestManager => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_Quests", "Quest Manager"),
        SubsystemId.Storyteller => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_Storyteller", "Storyteller & Incidents"),
        SubsystemId.AlertsUpdate => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_Alerts", "Alerts Readout (per frame)"),
        SubsystemId.RenderDynamic => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_RenderDyn", "Dynamic Draw — Pawns & Items (per frame)"),
        SubsystemId.RenderMapMesh => WorkAutoAssigner.Tr("RimTurbo_Lag_Sub_RenderMesh", "Map Mesh & Sections Update (per frame)"),
        _ => id.ToString()
    };

    public static string BuildFullInspectorReport()
    {
        ModCompatibility.RefreshAllExternalPatchFlags();
        RefreshSnapshotIfDue(force: true);

        var sb = new StringBuilder(2048);
        sb.Append(ModCompatibility.BuildCompatibilityDiagnosticReport());
        sb.AppendLine();
        sb.AppendLine("=== RimTurbo Live Lag Inspector Snapshot ===");
        sb.AppendLine($"Sampled Ticks: {_snapTickCount} | TPS: {_snapTps:F1} | Mean: {_snapMeanTickMs:F2} ms/tick | P95: {_snapP95TickMs:F2} ms | Max: {_snapMaxTickMs:F2} ms | FPS: {_snapFps:F1} | GC: {_snapGcKbPerTick:F1} KB/tick");
        sb.AppendLine($"Colony: Maps={_snapColony.MapsCount}, Colonists={_snapColony.Colonists}, Animals={_snapColony.Animals}, Hostiles={_snapColony.Hostiles}, SpawnedPawns={_snapColony.SpawnedPawns}, Things={_snapColony.SpawnedThings}, Haulables={_snapColony.Haulables}, Filth={_snapColony.Filth}, Bills={_snapColony.ActiveBills}, WorldPawns={_snapColony.WorldPawnsAlive}, Quests={_snapColony.ActiveQuests}");

        if (SnapSubsystems.Count > 0)
        {
            sb.AppendLine("Top Subsystems:");
            int lim = Math.Min(10, SnapSubsystems.Count);
            for (int i = 0; i < lim; i++)
            {
                SubsystemSnapshot ss = SnapSubsystems[i];
                string unit = ss.IsFrameMetric ? "ms/frame" : "ms/tick";
                sb.AppendLine($"  - {GetSubsystemDisplayName(ss.Id)}: {ss.MeanMs:F3} {unit} (peak {ss.PeakMs:F2} ms{(ss.IsFrameMetric ? "" : $", {ss.SharePct:F1}%")})");
            }
        }

        if (SnapMods.Count > 0)
        {
            sb.AppendLine("Top Mods (Component Ticks):");
            int lim = Math.Min(10, SnapMods.Count);
            for (int i = 0; i < lim; i++)
            {
                ModUsageSnapshot m = SnapMods[i];
                sb.AppendLine($"  {i + 1}. {m.ModName}: {m.MeanMs:F3} ms/tick ({m.SharePct:F1}%, {m.ComponentCount} comps, top: {m.HeaviestComponent})");
            }
        }

        if (SnapComponents.Count > 0)
        {
            sb.AppendLine("Top Components:");
            int lim = Math.Min(10, SnapComponents.Count);
            for (int i = 0; i < lim; i++)
            {
                ComponentSnapshot c = SnapComponents[i];
                sb.AppendLine($"  {i + 1}. [{c.ModName}] {c.ComponentName} ({c.Kind}): {c.MeanMs:F3} ms/tick (peak {c.PeakMs:F2} ms)");
            }
        }

        return sb.ToString();
    }
}

public sealed class Dialog_RimTurboLagInspector : Window
{
    private int _selectedTab;
    private Vector2 _scrollSub;
    private Vector2 _scrollMods;
    private Vector2 _scrollHints;

    public override Vector2 InitialSize => new Vector2(760f, 560f);

    public Dialog_RimTurboLagInspector()
    {
        doCloseX = true;
        draggable = true;
        resizeable = false;
        forcePause = false;
        absorbInputAroundWindow = false;
        preventCameraMotion = false;
        closeOnClickedOutside = false;
        layer = WindowLayer.Dialog;
    }

    public override void PreOpen()
    {
        base.PreOpen();
        LagInspector.StartSampling(resetData: true);
    }

    public override void PostClose()
    {
        base.PostClose();
        LagInspector.StopSampling();
    }

    public override void DoWindowContents(Rect inRect)
    {
        LagInspector.RefreshSnapshotIfDue();

        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;

        try
        {
            float y = inRect.y;

            // Title + Live Controls Row
            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleLeft;
            Rect titleRect = new Rect(inRect.x, y, 320f, 30f);
            Widgets.Label(titleRect, WorkAutoAssigner.Tr("RimTurbo_Lag_Title", "RimTurbo — Lag Inspector"));

            Text.Font = GameFont.Small;
            float btnW = 105f;
            float rightX = inRect.xMax;

            Rect settingsBtn = new Rect(rightX - btnW, y + 2f, btnW, 26f);
            if (Widgets.ButtonText(settingsBtn, WorkAutoAssigner.Tr("RimTurbo_Changelog_OpenSettings", "Mod settings")))
            {
                Mod rtMod = LoadedModManager.GetMod<RimTurboMod>();
                if (rtMod != null) Find.WindowStack.Add(new Dialog_ModSettings(rtMod));
            }
            rightX -= btnW + 6f;

            Rect copyBtn = new Rect(rightX - 118f, y + 2f, 118f, 26f);
            if (Widgets.ButtonText(copyBtn, WorkAutoAssigner.Tr("RimTurbo_Lag_BtnCopy", "Copy Report")))
            {
                GUIUtility.systemCopyBuffer = LagInspector.BuildFullInspectorReport();
                SoundDefOf.Tick_High.PlayOneShotOnCamera();
                Messages.Message(
                    WorkAutoAssigner.Tr("RimTurbo_Lag_Copied", "RimTurbo Lag Inspector report copied to clipboard."),
                    MessageTypeDefOf.TaskCompletion,
                    historical: false);
            }
            rightX -= 124f;

            Rect resetBtn = new Rect(rightX - 78f, y + 2f, 78f, 26f);
            if (Widgets.ButtonText(resetBtn, WorkAutoAssigner.Tr("RimTurbo_Lag_BtnReset", "Reset")))
            {
                SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                LagInspector.ResetData();
                LagInspector.RefreshSnapshotIfDue(force: true);
            }
            rightX -= 84f;

            string scanLbl = LagInspector.IsSampling
                ? WorkAutoAssigner.Tr("RimTurbo_Lag_BtnPause", "Pause")
                : WorkAutoAssigner.Tr("RimTurbo_Lag_BtnResume", "Scan");
            Rect scanBtn = new Rect(rightX - 78f, y + 2f, 78f, 26f);
            if (Widgets.ButtonText(scanBtn, scanLbl))
            {
                SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
                if (LagInspector.IsSampling) LagInspector.StopSampling();
                else LagInspector.StartSampling(resetData: false);
            }

            y += 36f;

            // Live KPI Strip
            Rect kpiRect = new Rect(inRect.x, y, inRect.width, 46f);
            Widgets.DrawBoxSolidWithOutline(kpiRect, new Color(0.11f, 0.13f, 0.16f, 0.92f), new Color(0.32f, 0.36f, 0.42f, 0.85f));
            DrawKpiStrip(kpiRect.ContractedBy(6f));
            y += 54f;

            // 3 Tabs Row
            float tabW = (inRect.width - 12f) / 3f;
            DrawTabButton(new Rect(inRect.x, y, tabW, 28f), 0,
                WorkAutoAssigner.Tr("RimTurbo_Lag_TabSubsystems", "Subsystems & Tick"));
            DrawTabButton(new Rect(inRect.x + tabW + 6f, y, tabW, 28f), 1,
                WorkAutoAssigner.Tr("RimTurbo_Lag_TabMods", "Mods & Components"));
            DrawTabButton(new Rect(inRect.x + (tabW + 6f) * 2f, y, tabW, 28f), 2,
                WorkAutoAssigner.Tr("RimTurbo_Lag_TabColony", "Colony & Hints"));
            y += 34f;

            Rect bodyRect = new Rect(inRect.x, y, inRect.width, inRect.yMax - y);
            Widgets.DrawMenuSection(bodyRect);
            Rect inner = bodyRect.ContractedBy(8f);

            switch (_selectedTab)
            {
                case 0:
                    DrawSubsystemsTab(inner);
                    break;
                case 1:
                    DrawModsTab(inner);
                    break;
                default:
                    DrawColonyHintsTab(inner);
                    break;
            }
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
    }

    private void DrawTabButton(Rect rect, int tabIdx, string label)
    {
        bool active = _selectedTab == tabIdx;
        Color bg = active ? new Color(0.22f, 0.34f, 0.48f, 0.96f) : new Color(0.14f, 0.16f, 0.19f, 0.9f);
        Color border = active ? new Color(0.62f, 0.82f, 1f, 0.95f) : new Color(0.35f, 0.38f, 0.44f, 0.8f);
        Widgets.DrawBoxSolidWithOutline(rect, bg, border);
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleCenter;
        GUI.color = active ? Color.white : new Color(0.82f, 0.85f, 0.9f);
        Widgets.Label(rect, label);
        GUI.color = Color.white;
        if (Widgets.ButtonInvisible(rect))
        {
            _selectedTab = tabIdx;
            SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
        }
    }

    private void DrawKpiStrip(Rect rect)
    {
        bool paused = Find.TickManager?.Paused == true;
        int workers = (RimTurboMod.Settings?.enableOptimizations == true &&
                       RimTurboMod.Settings.enableParallelTicking &&
                       !ModCompatibility.IncompatibleMultiThreaderActive &&
                       RimTurboMod.Settings.maxWorkerThreads != 1)
            ? TurboSpinPool.WorkerCount
            : 0;

        float colW = rect.width / 5f;
        DrawKpiCell(new Rect(rect.x, rect.y, colW, rect.height),
            "TPS",
            paused ? WorkAutoAssigner.Tr("RimTurbo_Lag_Paused", "Paused") : LagInspector.MeasuredTps.ToString("F0"),
            paused ? new Color(0.85f, 0.85f, 0.55f) : GetTickHealthColor(LagInspector.MeanTickMs));

        DrawKpiCell(new Rect(rect.x + colW, rect.y, colW, rect.height),
            WorkAutoAssigner.Tr("RimTurbo_Lag_KpiTick", "Mean / P95"),
            $"{LagInspector.MeanTickMs:F2} / {LagInspector.P95TickMs:F2} ms",
            GetTickHealthColor(LagInspector.MeanTickMs));

        DrawKpiCell(new Rect(rect.x + colW * 2f, rect.y, colW, rect.height),
            "FPS",
            LagInspector.MeasuredFps.ToString("F0"),
            LagInspector.MeasuredFps >= 45 ? new Color(0.55f, 0.92f, 0.58f) : new Color(0.95f, 0.78f, 0.35f));

        DrawKpiCell(new Rect(rect.x + colW * 3f, rect.y, colW, rect.height),
            WorkAutoAssigner.Tr("RimTurbo_Lag_KpiGc", "GC / Tick"),
            $"{LagInspector.GcKbPerTick:F1} KB",
            LagInspector.GcKbPerTick < 25 ? new Color(0.75f, 0.9f, 0.98f) : new Color(0.96f, 0.65f, 0.32f));

        DrawKpiCell(new Rect(rect.x + colW * 4f, rect.y, colW, rect.height),
            WorkAutoAssigner.Tr("RimTurbo_Lag_KpiSamples", "Ticks / Workers"),
            $"{LagInspector.SampledTicks} | {workers}W",
            Color.white);
    }

    private static void DrawKpiCell(Rect r, string caption, string val, Color valColor)
    {
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.UpperCenter;
        GUI.color = new Color(0.68f, 0.73f, 0.8f);
        Widgets.Label(new Rect(r.x, r.y, r.width, 16f), caption);

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.LowerCenter;
        GUI.color = valColor;
        Widgets.Label(new Rect(r.x, r.y + 14f, r.width, 20f), val);
        GUI.color = Color.white;
    }

    private static Color GetTickHealthColor(double ms)
    {
        if (ms <= 0.001) return Color.white;
        if (ms < 1.5) return new Color(0.45f, 0.92f, 0.52f);
        if (ms < 4.5) return new Color(0.95f, 0.86f, 0.35f);
        if (ms < 10.0) return new Color(0.98f, 0.58f, 0.22f);
        return new Color(0.96f, 0.32f, 0.30f);
    }

    private void DrawSubsystemsTab(Rect inner)
    {
        IReadOnlyList<LagInspector.SubsystemSnapshot> subs = LagInspector.LatestSubsystems;
        if (Current.ProgramState != ProgramState.Playing)
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(inner, WorkAutoAssigner.Tr("RimTurbo_Lag_LoadGameFirst", "Load a colony save and unpause to see live tick breakdown."));
            return;
        }

        if (LagInspector.SampledTicks == 0 && Find.TickManager?.Paused == true)
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = new Color(1f, 0.86f, 0.42f);
            Widgets.Label(new Rect(inner.x, inner.y, inner.width, 24f),
                WorkAutoAssigner.Tr("RimTurbo_Lag_UnpauseNotice", "Game is paused — unpause for 1–2 seconds to measure live simulation ticks."));
            GUI.color = Color.white;
        }

        float rowH = 26f;
        float totalH = subs.Count * rowH + 64f;
        Rect viewRect = new Rect(0f, 0f, inner.width - 18f, Math.Max(inner.height, totalH));
        Widgets.BeginScrollView(inner, ref _scrollSub, viewRect);

        float y = 2f;
        bool drewFrameHeader = false;
        double maxSimMs = 0.05;
        double maxFrameMs = 0.2;
        for (int i = 0; i < subs.Count; i++)
        {
            if (subs[i].IsFrameMetric) { if (subs[i].MeanMs > maxFrameMs) maxFrameMs = subs[i].MeanMs; }
            else { if (subs[i].MeanMs > maxSimMs) maxSimMs = subs[i].MeanMs; }
        }

        DrawSectionHeader(ref y, viewRect.width, WorkAutoAssigner.Tr("RimTurbo_Lag_HdrSim", "Simulation Subsystems (ms / tick)"));
        for (int i = 0; i < subs.Count; i++)
        {
            LagInspector.SubsystemSnapshot ss = subs[i];
            if (ss.IsFrameMetric && !drewFrameHeader)
            {
                drewFrameHeader = true;
                y += 8f;
                DrawSectionHeader(ref y, viewRect.width, WorkAutoAssigner.Tr("RimTurbo_Lag_HdrFrame", "Rendering & UI (ms / frame)"));
            }

            Rect row = new Rect(0f, y, viewRect.width, rowH - 2f);
            if ((i & 1) == 1) Widgets.DrawLightHighlight(row);

            float nameW = viewRect.width * 0.46f;
            float barW = viewRect.width * 0.24f;
            float statsW = viewRect.width - nameW - barW - 10f;

            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            Widgets.Label(new Rect(row.x + 4f, row.y, nameW - 6f, row.height), LagInspector.GetSubsystemDisplayName(ss.Id));

            double denom = ss.IsFrameMetric ? maxFrameMs : maxSimMs;
            float fillFrac = Mathf.Clamp01((float)(ss.MeanMs / denom));
            Rect barBg = new Rect(row.x + nameW, row.y + 5f, barW, row.height - 10f);
            Widgets.DrawBoxSolid(barBg, new Color(0.08f, 0.09f, 0.11f, 0.85f));
            if (fillFrac > 0.005f)
            {
                Widgets.DrawBoxSolid(new Rect(barBg.x, barBg.y, barBg.width * fillFrac, barBg.height), GetTickHealthColor(ss.MeanMs * 3.0));
            }

            Text.Anchor = TextAnchor.MiddleRight;
            string statStr = ss.IsFrameMetric
                ? $"{ss.MeanMs:F2} ms  (max {ss.PeakMs:F1})"
                : $"{ss.MeanMs:F3} ms  ({ss.SharePct:F0}%)  max {ss.PeakMs:F1}";
            Widgets.Label(new Rect(barBg.xMax + 6f, row.y, statsW, row.height), statStr);

            y += rowH;
        }

        Widgets.EndScrollView();
    }

    private void DrawModsTab(Rect inner)
    {
        IReadOnlyList<LagInspector.ModUsageSnapshot> mods = LagInspector.LatestMods;
        IReadOnlyList<LagInspector.ComponentSnapshot> comps = LagInspector.LatestComponents;
        IReadOnlyList<string> yielded = LagInspector.LatestYieldedHooks;

        float rowH = 23f;
        int topCompShow = Math.Min(25, comps.Count);
        float totalH = 120f + mods.Count * rowH + topCompShow * rowH + Math.Max(1, yielded.Count) * 20f;
        Rect viewRect = new Rect(0f, 0f, inner.width - 18f, Math.Max(inner.height, totalH));
        Widgets.BeginScrollView(inner, ref _scrollMods, viewRect);

        float y = 2f;
        DrawSectionHeader(ref y, viewRect.width, WorkAutoAssigner.Tr("RimTurbo_Lag_HdrTopMods", "Top Mods by Component Tick Time"));
        if (mods.Count == 0)
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.gray;
            Widgets.Label(new Rect(4f, y, viewRect.width - 8f, 22f),
                WorkAutoAssigner.Tr("RimTurbo_Lag_NoModSamples", "Unpause the game to collect per-mod component timings."));
            GUI.color = Color.white;
            y += 24f;
        }
        else
        {
            for (int i = 0; i < mods.Count; i++)
            {
                LagInspector.ModUsageSnapshot m = mods[i];
                Rect row = new Rect(0f, y, viewRect.width, rowH - 1f);
                if ((i & 1) == 1) Widgets.DrawLightHighlight(row);

                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = m.ModName == "RimWorld (Core)" ? new Color(0.8f, 0.85f, 0.92f) : Color.white;
                Widgets.Label(new Rect(4f, y, viewRect.width * 0.56f, rowH), $"{i + 1}. {m.ModName}  ({m.HeaviestComponent})");

                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = GetTickHealthColor(m.MeanMs * 4.0);
                Widgets.Label(new Rect(viewRect.width * 0.58f, y, viewRect.width * 0.40f, rowH),
                    $"{m.MeanMs:F3} ms/tick  ({m.SharePct:F1}%)  [{m.ComponentCount}]");
                GUI.color = Color.white;
                y += rowH;
            }
        }

        y += 8f;
        DrawSectionHeader(ref y, viewRect.width, WorkAutoAssigner.Tr("RimTurbo_Lag_HdrYielded", "RimTurbo Auto-Yielded Hooks (Compatibility)"));
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.MiddleLeft;
        if (yielded.Count == 0)
        {
            GUI.color = new Color(0.55f, 0.92f, 0.58f);
            Widgets.Label(new Rect(4f, y, viewRect.width - 8f, 20f),
                WorkAutoAssigner.Tr("RimTurbo_Lag_AllHooksActive", "All RimTurbo acceleration modules are 100% active (0 yielded hooks)."));
            GUI.color = Color.white;
            y += 22f;
        }
        else
        {
            GUI.color = new Color(1f, 0.85f, 0.4f);
            for (int i = 0; i < yielded.Count; i++)
            {
                Widgets.Label(new Rect(4f, y, viewRect.width - 8f, 20f), "• " + yielded[i]);
                y += 20f;
            }
            GUI.color = Color.white;
        }

        if (topCompShow > 0)
        {
            y += 8f;
            DrawSectionHeader(ref y, viewRect.width, WorkAutoAssigner.Tr("RimTurbo_Lag_HdrTopComps", "Heaviest Individual Components (Top 25)"));
            for (int i = 0; i < topCompShow; i++)
            {
                LagInspector.ComponentSnapshot c = comps[i];
                Rect row = new Rect(0f, y, viewRect.width, rowH - 1f);
                if ((i & 1) == 1) Widgets.DrawLightHighlight(row);

                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(new Rect(4f, y, viewRect.width * 0.62f, rowH), $"[{c.ModName}] {c.ComponentName} ({c.Kind})");

                Text.Anchor = TextAnchor.MiddleRight;
                Widgets.Label(new Rect(viewRect.width * 0.64f, y, viewRect.width * 0.34f, rowH),
                    $"{c.MeanMs:F3} ms  (max {c.PeakMs:F2})");
                y += rowH;
            }
        }

        Widgets.EndScrollView();
    }

    private void DrawColonyHintsTab(Rect inner)
    {
        LagInspector.ColonyMetrics cm = LagInspector.LatestColonyMetrics;
        IReadOnlyList<string> hints = LagInspector.LatestHints;

        float totalH = 220f + hints.Count * 42f;
        Rect viewRect = new Rect(0f, 0f, inner.width - 18f, Math.Max(inner.height, totalH));
        Widgets.BeginScrollView(inner, ref _scrollHints, viewRect);

        float y = 2f;
        DrawSectionHeader(ref y, viewRect.width, WorkAutoAssigner.Tr("RimTurbo_Lag_HdrColony", "Live Colony Complexity"));

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        float halfW = viewRect.width * 0.5f - 6f;
        DrawMetricPair(ref y, halfW, viewRect.width,
            WorkAutoAssigner.TrFmt("RimTurbo_Lag_M_Pawns", "Colonists: {0} | Animals: {1} | Hostiles: {2}", cm.Colonists, cm.Animals, cm.Hostiles),
            WorkAutoAssigner.TrFmt("RimTurbo_Lag_M_Things", "Spawned Things: {0} (Maps: {1})", cm.SpawnedThings, cm.MapsCount));
        DrawMetricPair(ref y, halfW, viewRect.width,
            WorkAutoAssigner.TrFmt("RimTurbo_Lag_M_HaulFilth", "Haulables: {0} | Home Filth: {1}", cm.Haulables, cm.Filth),
            WorkAutoAssigner.TrFmt("RimTurbo_Lag_M_BillsQuests", "Active Bills: {0} | Ongoing Quests: {1}", cm.ActiveBills, cm.ActiveQuests));
        DrawMetricPair(ref y, halfW, viewRect.width,
            WorkAutoAssigner.TrFmt("RimTurbo_Lag_M_WorldPawns", "Alive World Pawns: {0}", cm.WorldPawnsAlive),
            WorkAutoAssigner.TrFmt("RimTurbo_Lag_M_Mods", "Active Mods Loaded: {0}", cm.ActiveModsCount));

        y += 10f;
        DrawSectionHeader(ref y, viewRect.width, WorkAutoAssigner.Tr("RimTurbo_Lag_HdrHints", "Automatic Diagnostics & Recommendations"));

        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.UpperLeft;
        bool prevWrap = Text.WordWrap;
        Text.WordWrap = true;
        for (int i = 0; i < hints.Count; i++)
        {
            string hText = "• " + hints[i];
            float h = Text.CalcHeight(hText, viewRect.width - 14f) + 6f;
            Rect box = new Rect(2f, y, viewRect.width - 4f, h);
            Widgets.DrawBoxSolid(box, new Color(0.14f, 0.16f, 0.20f, 0.72f));
            Widgets.Label(new Rect(box.x + 6f, box.y + 3f, box.width - 12f, box.height - 4f), hText);
            y += h + 5f;
        }
        Text.WordWrap = prevWrap;

        Widgets.EndScrollView();
    }

    private static void DrawMetricPair(ref float y, float halfW, float totalW, string left, string right)
    {
        Widgets.Label(new Rect(4f, y, halfW, 24f), left);
        Widgets.Label(new Rect(halfW + 10f, y, totalW - halfW - 14f, 24f), right);
        y += 24f;
    }

    private static void DrawSectionHeader(ref float y, float width, string title)
    {
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = new Color(0.75f, 0.88f, 1f);
        Widgets.Label(new Rect(2f, y, width - 4f, 22f), title);
        GUI.color = new Color(0.42f, 0.50f, 0.62f, 0.6f);
        Widgets.DrawLineHorizontal(2f, y + 22f, width - 4f);
        GUI.color = Color.white;
        y += 26f;
    }
}

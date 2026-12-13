using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimTurbo.Core;

/// <summary>
/// Zero-GC, thread-safe, List._version-validated O(1) lookup accelerators for hot modded &amp; late-game linear scans:
/// - Verse.HediffSet (HasHediff, GetFirstHediffOfDef, TryGetHediff, GetHediffCount, GetMostRecentHediff)
/// - RimWorld.Pawn_GeneTracker (HasActiveGene, GetGene, HasGene, HasXenogene, HasEndogene + worker lazy-init guard on GenesListForReading)
/// - RimWorld.Pawn_SkillTracker (GetSkill via O(1) SkillDef.index direct slot + versioned fallback for reordered modded lists)
/// - RimWorld.Pawn_NeedsTracker (TryGetNeed(NeedDef, out Need) &amp; TryGetNeed(NeedDef) via direct NeedDef.index array + fallback)
///
/// Small lists stay on a tight inline loop (zero cache/version overhead for vanilla small lists), while large
/// modded/late-game lists resolve in O(1) via immutable 2-tier (L1 pawn-ID direct slot + L2 ConditionalWeakTable) indices.
/// Duplicate-def chains use flat parallel arrays (zero Dictionary/List garbage on rebuild) preserving exact vanilla order.
/// </summary>
public static class FastModdedLookupsPatches
{
    private const int L1Size = 2048;
    private const int L1Mask = L1Size - 1;

    // Small-list cutoffs: below or equal to threshold, tight inline scan beats sidecar lookup & avoids raid injury churn
    private const int SmallHediffThreshold = 8;
    private const int SmallGeneThreshold = 6;
    private const int SmallNeedThreshold = 6;
    private const int SmallReorderedSkillThreshold = 12;

    // Compiled zero-alloc FieldRef fallbacks to System.Collections.Generic.List<T>._version (.NET 10 CoreCLR)
    private static readonly AccessTools.FieldRef<List<Hediff>, int> GetHediffListVersionFallback = TryBuildListVersionAccessor<Hediff>();
    private static readonly AccessTools.FieldRef<List<Gene>, int> GetGeneListVersionFallback = TryBuildListVersionAccessor<Gene>();
    private static readonly AccessTools.FieldRef<List<Need>, int> GetNeedListVersionFallback = TryBuildListVersionAccessor<Need>();
    private static readonly AccessTools.FieldRef<List<SkillRecord>, int> GetSkillListVersionFallback = TryBuildListVersionAccessor<SkillRecord>();

    // Official .NET 10 monomorphic [UnsafeAccessor] direct field read (zero UB type-punning, single mov instruction; falls back automatically if unavailable!)
    private static readonly bool UseUnsafeAccessorVersion = VerifyUnsafeAccessorListVersion();

    private static bool VerifyUnsafeAccessorListVersion()
    {
        try
        {
            var h = new List<Hediff>(2);
            int hv0 = FieldAccess.HediffListVersion(h);
            h.Add(null); h.Add(null); h.RemoveAt(0);
            if (hv0 != 0 || FieldAccess.HediffListVersion(h) != 3) return false;

            var g = new List<Gene>(2);
            int gv0 = FieldAccess.GeneListVersion(g);
            g.Add(null); g.Add(null); g.RemoveAt(0);
            if (gv0 != 0 || FieldAccess.GeneListVersion(g) != 3) return false;

            var n = new List<Need>(2);
            int nv0 = FieldAccess.NeedListVersion(n);
            n.Add(null); n.Add(null); n.RemoveAt(0);
            if (nv0 != 0 || FieldAccess.NeedListVersion(n) != 3) return false;

            var s = new List<SkillRecord>(2);
            int sv0 = FieldAccess.SkillListVersion(s);
            s.Add(null); s.Add(null); s.RemoveAt(0);
            return sv0 == 0 && FieldAccess.SkillListVersion(s) == 3;
        }
        catch
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetHediffListVersion(List<Hediff> list) =>
        UseUnsafeAccessorVersion ? FieldAccess.HediffListVersion(list) : GetHediffListVersionFallback(list);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetGeneListVersion(List<Gene> list) =>
        UseUnsafeAccessorVersion ? FieldAccess.GeneListVersion(list) : GetGeneListVersionFallback(list);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetNeedListVersion(List<Need> list) =>
        UseUnsafeAccessorVersion ? FieldAccess.NeedListVersion(list) : GetNeedListVersionFallback(list);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetSkillListVersion(List<SkillRecord> list) =>
        UseUnsafeAccessorVersion ? FieldAccess.SkillListVersion(list) : GetSkillListVersionFallback(list);

    // --- External Harmony patch flags (independent per target method!) ---
    private static MethodInfo _miHediffHas;
    private static MethodInfo _miHediffHasPart;
    private static MethodInfo _miHediffGetFirst;
    private static MethodInfo _miHediffTryGet;
    private static MethodInfo _miHediffCount;
    private static MethodInfo _miHediffMostRecent;

    private static MethodInfo _miGeneHasActive;
    private static MethodInfo _miGeneGet;
    private static MethodInfo _miGeneHas;
    private static MethodInfo _miGeneHasXeno;
    private static MethodInfo _miGeneHasEndo;
    private static MethodInfo _miGenesListForReading;

    private static MethodInfo _miSkillGet;

    private static MethodInfo _miNeedTryGetOut;
    private static MethodInfo _miNeedTryGetDef;

    private static volatile bool _extHediffHas;
    private static volatile bool _extHediffHasPart;
    private static volatile bool _extHediffGetFirst;
    private static volatile bool _extHediffTryGet;
    private static volatile bool _extHediffCount;
    private static volatile bool _extHediffMostRecent;

    private static volatile bool _extGeneHasActive;
    private static volatile bool _extGeneGet;
    private static volatile bool _extGeneHas;
    private static volatile bool _extGeneHasXeno;
    private static volatile bool _extGeneHasEndo;
    private static volatile bool _extGenesListForReading;

    private static volatile bool _extSkillGet;

    private static volatile bool _extNeedTryGetOut;
    private static volatile bool _extNeedTryGetDef;

    // --- Diagnostic counters for tests ---
    internal static long DiagHediffIndexRebuilds;
    internal static long DiagGeneIndexRebuilds;
    internal static long DiagNeedIndexRebuilds;
    internal static long DiagSkillIndexRebuilds;
    internal static bool DiagFastListVersionActive => UseUnsafeAccessorVersion;

    // =========================================================================
    // Immutable Index Structures (Thread-Safe Publish via Volatile.Write/Read)
    // =========================================================================

    private struct HediffEntry
    {
        public HediffDef Def;
        public Hediff First;
        public int Count;
        public int FirstExtra; // -1 when Count == 1; index into ChainItems/ChainNext preserving exact list order
    }

    private sealed class HediffIndex
    {
        public readonly HediffSet Owner;
        public readonly List<Hediff> SourceList;
        public readonly int Version;
        public readonly int Mask;
        public readonly HediffEntry[] Entries;
        public readonly Hediff[] ChainItems; // null when no duplicate HediffDefs exist
        public readonly int[] ChainNext;     // null when no duplicate HediffDefs exist
        public volatile bool Invalidated;

        public HediffIndex(
            HediffSet owner,
            List<Hediff> sourceList,
            int version,
            HediffEntry[] entries,
            Hediff[] chainItems,
            int[] chainNext)
        {
            Owner = owner;
            SourceList = sourceList;
            Version = version;
            Entries = entries;
            Mask = entries.Length - 1;
            ChainItems = chainItems;
            ChainNext = chainNext;
        }
    }

    private struct GeneEntry
    {
        public GeneDef Def;
        public Gene First;     // First match in [xenogenes..., endogenes...] order (exact GetGene parity!)
        public int FirstExtra; // -1 when count == 1; index into ChainItems/ChainNext preserving exact order
        public byte Flags;     // bit 0 = HasXenogene, bit 1 = HasEndogene
    }

    private sealed class GeneIndex
    {
        public readonly Pawn_GeneTracker Owner;
        public readonly List<Gene> XenoList;
        public readonly List<Gene> EndoList;
        public readonly int XenoVersion;
        public readonly int EndoVersion;
        public readonly int Mask;
        public readonly GeneEntry[] Entries;
        public readonly Gene[] ChainItems; // null when no duplicate GeneDefs exist
        public readonly int[] ChainNext;   // null when no duplicate GeneDefs exist
        public volatile bool Invalidated;

        public GeneIndex(
            Pawn_GeneTracker owner,
            List<Gene> xeno,
            int xenoVer,
            List<Gene> endo,
            int endoVer,
            GeneEntry[] entries,
            Gene[] chainItems,
            int[] chainNext)
        {
            Owner = owner;
            XenoList = xeno;
            XenoVersion = xenoVer;
            EndoList = endo;
            EndoVersion = endoVer;
            Entries = entries;
            Mask = entries.Length - 1;
            ChainItems = chainItems;
            ChainNext = chainNext;
        }
    }

    private struct NeedEntry
    {
        public NeedDef Def;
        public Need First;
    }

    private sealed class NeedIndex
    {
        public readonly Pawn_NeedsTracker Owner;
        public readonly List<Need> SourceList;
        public readonly int Version;
        public readonly Need[] ByIndex;       // Direct O(1) array indexed by NeedDef.index (0 hashing/probing!)
        public readonly NeedEntry[] Overflow; // Only non-null when synthetic/out-of-range NeedDefs exist
        public readonly int OverflowMask;

        public NeedIndex(Pawn_NeedsTracker owner, List<Need> sourceList, int version, Need[] byIndex, NeedEntry[] overflow)
        {
            Owner = owner;
            SourceList = sourceList;
            Version = version;
            ByIndex = byIndex;
            Overflow = overflow;
            OverflowMask = overflow != null ? overflow.Length - 1 : 0;
        }
    }

    private struct SkillEntry
    {
        public SkillDef Def;
        public SkillRecord First;
    }

    private sealed class SkillIndex
    {
        public readonly Pawn_SkillTracker Owner;
        public readonly List<SkillRecord> SourceList;
        public readonly int Version;
        public readonly int Mask;
        public readonly SkillEntry[] Entries;

        public SkillIndex(Pawn_SkillTracker owner, List<SkillRecord> sourceList, int version, SkillEntry[] entries)
        {
            Owner = owner;
            SourceList = sourceList;
            Version = version;
            Entries = entries;
            Mask = entries.Length - 1;
        }
    }

    private static readonly HediffIndex[] HediffL1 = new HediffIndex[L1Size];
    private static readonly ConditionalWeakTable<HediffSet, HediffIndex> HediffL2 = new();

    private static readonly GeneIndex[] GeneL1 = new GeneIndex[L1Size];
    private static readonly ConditionalWeakTable<Pawn_GeneTracker, GeneIndex> GeneL2 = new();

    private static readonly NeedIndex[] NeedL1 = new NeedIndex[L1Size];
    private static readonly ConditionalWeakTable<Pawn_NeedsTracker, NeedIndex> NeedL2 = new();

    private static readonly SkillIndex[] SkillL1 = new SkillIndex[L1Size];
    private static readonly ConditionalWeakTable<Pawn_SkillTracker, SkillIndex> SkillL2 = new();

    private static AccessTools.FieldRef<List<T>, int> TryBuildListVersionAccessor<T>()
    {
        try
        {
            return AccessTools.FieldRefAccess<List<T>, int>("_version");
        }
        catch
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotOfPawnOrObj(Pawn pawn, object owner)
    {
        int id = pawn != null ? pawn.thingIDNumber : -1;
        uint key = id >= 0 ? (uint)id : (uint)RuntimeHelpers.GetHashCode(owner);
        return (int)((key * 2654435761u) >> 21) & L1Mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DefHash(Def def)
    {
        ushort idx = def.index;
        if (idx != ushort.MaxValue)
        {
            return (int)(((uint)idx * 2654435761u) >> 16);
        }
        ushort sh = def.shortHash;
        uint h = sh != 0 ? sh : (uint)RuntimeHelpers.GetHashCode(def);
        return (int)((h * 2654435761u) >> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextPowerOfTwo(int minValue)
    {
        int n = 16;
        while (n < minValue && n < (1 << 20)) n <<= 1;
        return n;
    }

    public static void OnMapDeinited()
    {
        Array.Clear(HediffL1, 0, HediffL1.Length);
        Array.Clear(GeneL1, 0, GeneL1.Length);
        Array.Clear(NeedL1, 0, NeedL1.Length);
        Array.Clear(SkillL1, 0, SkillL1.Length);
    }

    public static void ResetAll()
    {
        OnMapDeinited();
        HediffL2.Clear();
        GeneL2.Clear();
        NeedL2.Clear();
        SkillL2.Clear();
    }

    public static void RefreshExternalPatchFlags()
    {
        _extHediffHas = ModCompatibility.HasExternalHarmonyPatch(_miHediffHas);
        _extHediffHasPart = ModCompatibility.HasExternalHarmonyPatch(_miHediffHasPart);
        _extHediffGetFirst = ModCompatibility.HasExternalHarmonyPatch(_miHediffGetFirst);
        _extHediffTryGet = ModCompatibility.HasExternalHarmonyPatch(_miHediffTryGet);
        _extHediffCount = ModCompatibility.HasExternalHarmonyPatch(_miHediffCount);
        _extHediffMostRecent = ModCompatibility.HasExternalHarmonyPatch(_miHediffMostRecent);

        _extGeneHasActive = ModCompatibility.HasExternalHarmonyPatch(_miGeneHasActive);
        _extGeneGet = ModCompatibility.HasExternalHarmonyPatch(_miGeneGet);
        _extGeneHas = ModCompatibility.HasExternalHarmonyPatch(_miGeneHas);
        _extGeneHasXeno = ModCompatibility.HasExternalHarmonyPatch(_miGeneHasXeno);
        _extGeneHasEndo = ModCompatibility.HasExternalHarmonyPatch(_miGeneHasEndo);
        _extGenesListForReading = ModCompatibility.HasExternalHarmonyPatch(_miGenesListForReading);

        _extSkillGet = ModCompatibility.HasExternalHarmonyPatch(_miSkillGet);

        _extNeedTryGetOut = ModCompatibility.HasExternalHarmonyPatch(_miNeedTryGetOut);
        _extNeedTryGetDef = ModCompatibility.HasExternalHarmonyPatch(_miNeedTryGetDef);
    }

    public static void Install(Harmony harmony)
    {
        bool canReadHediffVer = UseUnsafeAccessorVersion || GetHediffListVersionFallback != null;
        bool canReadGeneVer = UseUnsafeAccessorVersion || GetGeneListVersionFallback != null;
        bool canReadNeedVer = UseUnsafeAccessorVersion || GetNeedListVersionFallback != null;

        // 1. Verse.HediffSet O(1) lookup accelerators + invalidation hooks
        if (canReadHediffVer)
        {
            _miHediffHas = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.HasHediff), new[] { typeof(HediffDef), typeof(bool) });
            _miHediffHasPart = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.HasHediff), new[] { typeof(HediffDef), typeof(BodyPartRecord), typeof(bool) });
            _miHediffGetFirst = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetFirstHediffOfDef), new[] { typeof(HediffDef), typeof(bool) });
            _miHediffTryGet = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.TryGetHediff), new[] { typeof(HediffDef), typeof(Hediff).MakeByRefType() });
            _miHediffCount = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetHediffCount), new[] { typeof(HediffDef) });
            _miHediffMostRecent = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetMostRecentHediff), new[] { typeof(HediffDef) });

            if (_miHediffHas != null)
                harmony.Patch(_miHediffHas, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(HasHediffPrefix)) { priority = Priority.Last });
            if (_miHediffHasPart != null)
                harmony.Patch(_miHediffHasPart, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(HasHediffPartPrefix)) { priority = Priority.Last });
            if (_miHediffGetFirst != null)
                harmony.Patch(_miHediffGetFirst, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(GetFirstHediffOfDefPrefix)) { priority = Priority.Last });
            if (_miHediffTryGet != null)
                harmony.Patch(_miHediffTryGet, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(TryGetHediffPrefix)) { priority = Priority.Last });
            if (_miHediffCount != null)
                harmony.Patch(_miHediffCount, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(GetHediffCountPrefix)) { priority = Priority.Last });
            if (_miHediffMostRecent != null)
                harmony.Patch(_miHediffMostRecent, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(GetMostRecentHediffPrefix)) { priority = Priority.Last });

            MethodInfo mDirty = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.DirtyCache));
            if (mDirty != null) harmony.Patch(mDirty, postfix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(OnHediffSetDirtyOrClear)));
            MethodInfo mClear = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.Clear));
            if (mClear != null) harmony.Patch(mClear, postfix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(OnHediffSetDirtyOrClear)));
            MethodInfo mExpose = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.ExposeData));
            if (mExpose != null) harmony.Patch(mExpose, postfix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(OnHediffSetExposeData)));
        }

        // 2. RimWorld.Pawn_GeneTracker O(1) lookup accelerators + invalidation hooks + worker lazy-init guards (CRITICAL-1)
        _miGenesListForReading = AccessTools.PropertyGetter(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GenesListForReading));
        if (_miGenesListForReading != null)
        {
            // Prevent concurrent worker lazy initialization of Pawn_GeneTracker.cachedGenes!
            harmony.Patch(_miGenesListForReading, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(GenesListForReadingWorkerGuardPrefix)) { priority = Priority.First });
        }

        // CRITICAL-1: Guard ALL vanilla lazy-cache properties BEFORE they write non-null sentinels (false / 0 / empty List)
        // and subsequently trigger GenesListForReadingWorkerGuardPrefix -> permanent cache corruption on Main Thread!
        MethodInfo miBioAgeFactor = AccessTools.PropertyGetter(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.BiologicalAgeTickFactor));
        if (miBioAgeFactor != null)
        {
            harmony.Patch(miBioAgeFactor, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(BiologicalAgeTickFactorWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miCustomXeno = AccessTools.PropertyGetter(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.CustomXenotype));
        if (miCustomXeno != null)
        {
            harmony.Patch(miCustomXeno, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(CustomXenotypeWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miTattoosVisible = AccessTools.PropertyGetter(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.TattoosVisible));
        if (miTattoosVisible != null)
        {
            harmony.Patch(miTattoosVisible, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(TattoosVisibleWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miWaterCellCost = AccessTools.PropertyGetter(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.WaterCellCost));
        if (miWaterCellCost != null)
        {
            harmony.Patch(miWaterCellCost, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(WaterCellCostWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miFactorForDamage = AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.FactorForDamage), new[] { typeof(DamageInfo) });
        if (miFactorForDamage != null)
        {
            harmony.Patch(miFactorForDamage, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(FactorForDamageWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miAddictionFactor = AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.AddictionChanceFactor), new[] { typeof(ChemicalDef) });
        if (miAddictionFactor != null)
        {
            harmony.Patch(miAddictionFactor, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(AddictionChanceFactorWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miSkillAptitude = AccessTools.PropertyGetter(typeof(SkillRecord), nameof(SkillRecord.Aptitude));
        if (miSkillAptitude != null)
        {
            harmony.Patch(miSkillAptitude, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(SkillAptitudeWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miSkillTotallyDisabled = AccessTools.PropertyGetter(typeof(SkillRecord), nameof(SkillRecord.TotallyDisabled));
        if (miSkillTotallyDisabled != null)
        {
            harmony.Patch(miSkillTotallyDisabled, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(SkillTotallyDisabledWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miSkillPermDisabled = AccessTools.PropertyGetter(typeof(SkillRecord), nameof(SkillRecord.PermanentlyDisabled));
        if (miSkillPermDisabled != null)
        {
            harmony.Patch(miSkillPermDisabled, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(SkillPermanentlyDisabledWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miGetDisabledWork = AccessTools.Method(typeof(Pawn), nameof(Pawn.GetDisabledWorkTypes), new[] { typeof(bool) });
        if (miGetDisabledWork != null)
        {
            harmony.Patch(miGetDisabledWork, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(GetDisabledWorkTypesWorkerGuardPrefix)) { priority = Priority.First });
        }
        MethodInfo miJobGetCachedDriver = AccessTools.Method(typeof(Verse.AI.Job), nameof(Verse.AI.Job.GetCachedDriver), new[] { typeof(Pawn) });
        if (miJobGetCachedDriver != null)
        {
            harmony.Patch(miJobGetCachedDriver, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(JobGetCachedDriverWorkerGuardPrefix)) { priority = Priority.First });
        }

        if (canReadGeneVer)
        {
            _miGeneHasActive = AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.HasActiveGene), new[] { typeof(GeneDef) });
            _miGeneGet = AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.GetGene), new[] { typeof(GeneDef) });
            _miGeneHas = AccessTools.Method(typeof(Pawn_GeneTracker), "HasGene", new[] { typeof(GeneDef) });
            _miGeneHasXeno = AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.HasXenogene), new[] { typeof(GeneDef) });
            _miGeneHasEndo = AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.HasEndogene), new[] { typeof(GeneDef) });

            if (_miGeneHasActive != null)
                harmony.Patch(_miGeneHasActive, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(HasActiveGenePrefix)) { priority = Priority.Last });
            if (_miGeneGet != null)
                harmony.Patch(_miGeneGet, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(GetGenePrefix)) { priority = Priority.Last });
            if (_miGeneHas != null)
                harmony.Patch(_miGeneHas, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(HasGenePrefix)) { priority = Priority.Last });
            if (_miGeneHasXeno != null)
                harmony.Patch(_miGeneHasXeno, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(HasXenogenePrefix)) { priority = Priority.Last });
            if (_miGeneHasEndo != null)
                harmony.Patch(_miGeneHasEndo, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(HasEndogenePrefix)) { priority = Priority.Last });

            MethodInfo mNotifyGenes = AccessTools.Method(typeof(Pawn_GeneTracker), "Notify_GenesChanged", new[] { typeof(GeneDef) });
            if (mNotifyGenes != null) harmony.Patch(mNotifyGenes, postfix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(OnGeneTrackerChanged)));
            MethodInfo mGeneExpose = AccessTools.Method(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.ExposeData));
            if (mGeneExpose != null) harmony.Patch(mGeneExpose, postfix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(OnGeneTrackerExposeData)));
        }

        // 3. RimWorld.Pawn_SkillTracker.GetSkill(SkillDef) O(1) direct index + versioned modded fallback
        _miSkillGet = AccessTools.Method(typeof(Pawn_SkillTracker), nameof(Pawn_SkillTracker.GetSkill), new[] { typeof(SkillDef) });
        if (_miSkillGet != null)
        {
            harmony.Patch(_miSkillGet, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(GetSkillPrefix)) { priority = Priority.Last });
        }

        // 4. RimWorld.Pawn_NeedsTracker.TryGetNeed(NeedDef, out Need) & TryGetNeed(NeedDef)
        if (canReadNeedVer)
        {
            _miNeedTryGetOut = AccessTools.Method(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.TryGetNeed), new[] { typeof(NeedDef), typeof(Need).MakeByRefType() });
            _miNeedTryGetDef = AccessTools.Method(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.TryGetNeed), new[] { typeof(NeedDef) });

            if (_miNeedTryGetOut != null)
                harmony.Patch(_miNeedTryGetOut, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(TryGetNeedOutPrefix)) { priority = Priority.Last });
            if (_miNeedTryGetDef != null)
                harmony.Patch(_miNeedTryGetDef, prefix: new HarmonyMethod(typeof(FastModdedLookupsPatches), nameof(TryGetNeedDefPrefix)) { priority = Priority.Last });
        }

        RefreshExternalPatchFlags();
    }

    // =========================================================================
    // 1. Verse.HediffSet Implementation
    // =========================================================================

    public static void OnHediffSetDirtyOrClear(HediffSet __instance)
    {
        if (__instance == null) return;
        int slot = SlotOfPawnOrObj(__instance.pawn, __instance);
        HediffIndex l1 = Volatile.Read(ref HediffL1[slot]);
        if (l1 != null && ReferenceEquals(l1.Owner, __instance))
        {
            l1.Invalidated = true;
            Volatile.Write(ref HediffL1[slot], null);
        }
        if (HediffL2.TryGetValue(__instance, out HediffIndex l2) && l2 != null)
        {
            l2.Invalidated = true;
        }
    }

    public static void OnHediffSetExposeData(HediffSet __instance)
    {
        if (Scribe.mode != LoadSaveMode.Saving)
        {
            OnHediffSetDirtyOrClear(__instance);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static HediffIndex GetOrBuildHediffIndex(HediffSet owner, List<Hediff> hediffs)
    {
        int ver = GetHediffListVersion(hediffs);
        int l1Slot = SlotOfPawnOrObj(owner.pawn, owner);
        HediffIndex idx = Volatile.Read(ref HediffL1[l1Slot]);
        if (idx != null &&
            ReferenceEquals(idx.Owner, owner) &&
            ReferenceEquals(idx.SourceList, hediffs) &&
            idx.Version == ver &&
            !idx.Invalidated)
        {
            return idx;
        }
        return GetOrBuildHediffIndexSlow(owner, hediffs, ver, l1Slot);
    }

    private static HediffIndex GetOrBuildHediffIndexSlow(HediffSet owner, List<Hediff> hediffs, int ver, int l1Slot)
    {
        if (HediffL2.TryGetValue(owner, out HediffIndex l2) &&
            l2 != null &&
            ReferenceEquals(l2.SourceList, hediffs) &&
            l2.Version == ver &&
            !l2.Invalidated)
        {
            Volatile.Write(ref HediffL1[l1Slot], l2);
            return l2;
        }

        int count = hediffs.Count;
        int tableSize = NextPowerOfTwo(Math.Max(16, count * 2));
        int mask = tableSize - 1;
        HediffEntry[] entries = new HediffEntry[tableSize];
        Hediff[] chainItems = null;
        int[] chainNext = null;
        int chainLen = 0;

        // Iterate backwards (count - 1 -> 0): pushing previous First onto chain head yields EXACT 0..count-1 list order with zero Dictionary/List allocations!
        for (int i = count - 1; i >= 0; i--)
        {
            Hediff h = hediffs[i];
            if (h == null) continue;
            HediffDef d = h.def;
            if (d == null) continue;

            int pos = DefHash(d) & mask;
            while (true)
            {
                HediffDef k = entries[pos].Def;
                if (k == null)
                {
                    entries[pos].Def = d;
                    entries[pos].First = h;
                    entries[pos].Count = 1;
                    entries[pos].FirstExtra = -1;
                    break;
                }
                if (ReferenceEquals(k, d))
                {
                    if (chainItems == null)
                    {
                        chainItems = new Hediff[count];
                        chainNext = new int[count];
                    }
                    int node = chainLen++;
                    chainItems[node] = entries[pos].First;
                    chainNext[node] = entries[pos].FirstExtra;
                    entries[pos].First = h;
                    entries[pos].FirstExtra = node;
                    entries[pos].Count++;
                    break;
                }
                pos = (pos + 1) & mask;
            }
        }

        HediffIndex built = new HediffIndex(owner, hediffs, ver, entries, chainItems, chainNext);
        Interlocked.Increment(ref DiagHediffIndexRebuilds);
        if (GetHediffListVersion(hediffs) == ver)
        {
            HediffL2.AddOrUpdate(owner, built);
            Volatile.Write(ref HediffL1[l1Slot], built);
        }
        return built;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindHediffBucket(HediffEntry[] entries, int mask, HediffDef def)
    {
        int pos = DefHash(def) & mask;
        while (true)
        {
            HediffDef k = entries[pos].Def;
            if (ReferenceEquals(k, def)) return pos;
            if (k == null) return -1;
            pos = (pos + 1) & mask;
        }
    }

    public static bool HasHediffPrefix(HediffSet __instance, HediffDef def, bool mustBeVisible, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extHediffHas || __instance == null || def == null) return true;
        List<Hediff> hediffs = __instance.hediffs;
        if (hediffs == null) return true;

        int count = hediffs.Count;
        if (count == 0)
        {
            __result = false;
            return false;
        }
        if (count <= SmallHediffThreshold)
        {
            ReadOnlySpan<Hediff> span = CollectionsMarshal.AsSpan(hediffs);
            for (int i = 0; i < span.Length; i++)
            {
                Hediff h = span[i];
                if (h != null && ReferenceEquals(h.def, def) && (!mustBeVisible || h.Visible))
                {
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }

        HediffIndex idx = GetOrBuildHediffIndex(__instance, hediffs);
        int pos = FindHediffBucket(idx.Entries, idx.Mask, def);
        if (pos < 0)
        {
            __result = false;
            return false;
        }
        if (!mustBeVisible)
        {
            __result = true;
            return false;
        }
        ref HediffEntry e = ref idx.Entries[pos];
        if (e.First.Visible)
        {
            __result = true;
            return false;
        }
        int node = e.FirstExtra;
        if (node >= 0)
        {
            Hediff[] items = idx.ChainItems;
            int[] next = idx.ChainNext;
            while (node >= 0)
            {
                if (items[node].Visible)
                {
                    __result = true;
                    return false;
                }
                node = next[node];
            }
        }
        __result = false;
        return false;
    }

    public static bool HasHediffPartPrefix(HediffSet __instance, HediffDef def, BodyPartRecord bodyPart, bool mustBeVisible, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extHediffHasPart || __instance == null || def == null) return true;
        List<Hediff> hediffs = __instance.hediffs;
        if (hediffs == null) return true;

        int count = hediffs.Count;
        if (count == 0)
        {
            __result = false;
            return false;
        }
        if (count <= SmallHediffThreshold)
        {
            ReadOnlySpan<Hediff> span = CollectionsMarshal.AsSpan(hediffs);
            for (int i = 0; i < span.Length; i++)
            {
                Hediff h = span[i];
                if (h != null && ReferenceEquals(h.def, def) && h.Part == bodyPart && (!mustBeVisible || h.Visible))
                {
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }

        HediffIndex idx = GetOrBuildHediffIndex(__instance, hediffs);
        int pos = FindHediffBucket(idx.Entries, idx.Mask, def);
        if (pos < 0)
        {
            __result = false;
            return false;
        }
        ref HediffEntry e = ref idx.Entries[pos];
        if (e.First.Part == bodyPart && (!mustBeVisible || e.First.Visible))
        {
            __result = true;
            return false;
        }
        int node = e.FirstExtra;
        if (node >= 0)
        {
            Hediff[] items = idx.ChainItems;
            int[] next = idx.ChainNext;
            while (node >= 0)
            {
                Hediff h = items[node];
                if (h.Part == bodyPart && (!mustBeVisible || h.Visible))
                {
                    __result = true;
                    return false;
                }
                node = next[node];
            }
        }
        __result = false;
        return false;
    }

    public static bool GetFirstHediffOfDefPrefix(HediffSet __instance, HediffDef def, bool mustBeVisible, ref Hediff __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extHediffGetFirst || __instance == null || def == null) return true;
        List<Hediff> hediffs = __instance.hediffs;
        if (hediffs == null) return true;

        int count = hediffs.Count;
        if (count == 0)
        {
            __result = null;
            return false;
        }
        if (count <= SmallHediffThreshold)
        {
            ReadOnlySpan<Hediff> span = CollectionsMarshal.AsSpan(hediffs);
            for (int i = 0; i < span.Length; i++)
            {
                Hediff h = span[i];
                if (h != null && ReferenceEquals(h.def, def) && (!mustBeVisible || h.Visible))
                {
                    __result = h;
                    return false;
                }
            }
            __result = null;
            return false;
        }

        HediffIndex idx = GetOrBuildHediffIndex(__instance, hediffs);
        int pos = FindHediffBucket(idx.Entries, idx.Mask, def);
        if (pos < 0)
        {
            __result = null;
            return false;
        }
        ref HediffEntry e = ref idx.Entries[pos];
        if (!mustBeVisible || e.First.Visible)
        {
            __result = e.First;
            return false;
        }
        int node = e.FirstExtra;
        if (node >= 0)
        {
            Hediff[] items = idx.ChainItems;
            int[] next = idx.ChainNext;
            while (node >= 0)
            {
                Hediff h = items[node];
                if (h.Visible)
                {
                    __result = h;
                    return false;
                }
                node = next[node];
            }
        }
        __result = null;
        return false;
    }

    public static bool TryGetHediffPrefix(HediffSet __instance, HediffDef def, out Hediff hediff, ref bool __result)
    {
        hediff = null;
        if (!RimTurboMod.Settings.enableOptimizations || _extHediffTryGet || __instance == null || def == null) return true;
        List<Hediff> hediffs = __instance.hediffs;
        if (hediffs == null) return true;

        int count = hediffs.Count;
        if (count == 0)
        {
            __result = false;
            return false;
        }
        if (count <= SmallHediffThreshold)
        {
            ReadOnlySpan<Hediff> span = CollectionsMarshal.AsSpan(hediffs);
            for (int i = 0; i < span.Length; i++)
            {
                Hediff h = span[i];
                if (h != null && ReferenceEquals(h.def, def))
                {
                    hediff = h;
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }

        HediffIndex idx = GetOrBuildHediffIndex(__instance, hediffs);
        int pos = FindHediffBucket(idx.Entries, idx.Mask, def);
        if (pos < 0)
        {
            __result = false;
            return false;
        }
        hediff = idx.Entries[pos].First;
        __result = true;
        return false;
    }

    public static bool GetHediffCountPrefix(HediffSet __instance, HediffDef def, ref int __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extHediffCount || __instance == null || def == null) return true;
        List<Hediff> hediffs = __instance.hediffs;
        if (hediffs == null) return true;

        int count = hediffs.Count;
        if (count == 0)
        {
            __result = 0;
            return false;
        }
        if (count <= SmallHediffThreshold)
        {
            ReadOnlySpan<Hediff> span = CollectionsMarshal.AsSpan(hediffs);
            int found = 0;
            for (int i = 0; i < span.Length; i++)
            {
                Hediff h = span[i];
                if (h != null && ReferenceEquals(h.def, def)) found++;
            }
            __result = found;
            return false;
        }

        HediffIndex idx = GetOrBuildHediffIndex(__instance, hediffs);
        int pos = FindHediffBucket(idx.Entries, idx.Mask, def);
        __result = pos >= 0 ? idx.Entries[pos].Count : 0;
        return false;
    }

    public static bool GetMostRecentHediffPrefix(HediffSet __instance, HediffDef def, ref Hediff __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extHediffMostRecent || __instance == null || def == null) return true;
        List<Hediff> hediffs = __instance.hediffs;
        if (hediffs == null) return true;

        int count = hediffs.Count;
        if (count == 0)
        {
            __result = null;
            return false;
        }
        if (count <= SmallHediffThreshold)
        {
            ReadOnlySpan<Hediff> span = CollectionsMarshal.AsSpan(hediffs);
            Hediff best = null;
            for (int i = 0; i < span.Length; i++)
            {
                Hediff h = span[i];
                if (h != null && ReferenceEquals(h.def, def) && (best == null || h.ageTicks < best.ageTicks))
                {
                    best = h;
                }
            }
            __result = best;
            return false;
        }

        HediffIndex idx = GetOrBuildHediffIndex(__instance, hediffs);
        int pos = FindHediffBucket(idx.Entries, idx.Mask, def);
        if (pos < 0)
        {
            __result = null;
            return false;
        }
        ref HediffEntry e = ref idx.Entries[pos];
        Hediff bestRec = e.First;
        int node = e.FirstExtra;
        if (node >= 0)
        {
            Hediff[] items = idx.ChainItems;
            int[] next = idx.ChainNext;
            while (node >= 0)
            {
                Hediff h = items[node];
                if (h.ageTicks < bestRec.ageTicks)
                {
                    bestRec = h;
                }
                node = next[node];
            }
        }
        __result = bestRec;
        return false;
    }

    // =========================================================================
    // 2. RimWorld.Pawn_GeneTracker Implementation
    // =========================================================================

    public static void GenesListForReadingWorkerGuardPrefix(Pawn_GeneTracker __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread &&
            __instance != null &&
            FieldAccess.GeneTrackerCachedGenes(__instance) == null)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void BiologicalAgeTickFactorWorkerGuardPrefix(Pawn_GeneTracker __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && ModLister.BiotechInstalled)
        {
            bool? affectsAge = FieldAccess.GeneTrackerCachedGenesAffectAge(__instance);
            if (!affectsAge.HasValue || (affectsAge.Value && FieldAccess.GeneTrackerCachedGenes(__instance) == null))
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
        }
    }

    public static void CustomXenotypeWorkerGuardPrefix(Pawn_GeneTracker __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null)
        {
            if (!FieldAccess.GeneTrackerCachedHasCustomXenotype(__instance).HasValue ||
                FieldAccess.GeneTrackerCachedGenes(__instance) == null)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
        }
    }

    public static void TattoosVisibleWorkerGuardPrefix(Pawn_GeneTracker __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread &&
            __instance != null &&
            !FieldAccess.GeneTrackerCachedTattoosVisible(__instance).HasValue)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void WaterCellCostWorkerGuardPrefix(Pawn_GeneTracker __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread &&
            __instance != null &&
            !FieldAccess.GeneTrackerHasCachedWaterCost(__instance))
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedDamageFactors")]
    private static extern ref Dictionary<DamageDef, float> GeneTrackerCachedDamageFactors(Pawn_GeneTracker instance);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedAddictionChanceFactors")]
    private static extern ref Dictionary<ChemicalDef, float> GeneTrackerCachedAddictionFactors(Pawn_GeneTracker instance);

    public static void FactorForDamageWorkerGuardPrefix(Pawn_GeneTracker __instance, DamageInfo dinfo)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && ModLister.BiotechInstalled && dinfo.Def != null)
        {
            var genes = FieldAccess.GeneTrackerCachedGenes(__instance);
            if (genes == null)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            if (genes.Count > 0)
            {
                var dict = GeneTrackerCachedDamageFactors(__instance);
                if (dict == null || !dict.ContainsKey(dinfo.Def))
                {
                    throw ParallelPreTickEngine.DeferToMainThreadSignal;
                }
            }
        }
    }

    public static void AddictionChanceFactorWorkerGuardPrefix(Pawn_GeneTracker __instance, ChemicalDef chemical)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null && ModLister.BiotechInstalled && chemical != null)
        {
            var genes = FieldAccess.GeneTrackerCachedGenes(__instance);
            if (genes == null)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
            if (genes.Count > 0)
            {
                var dict = GeneTrackerCachedAddictionFactors(__instance);
                if (dict == null || !dict.ContainsKey(chemical))
                {
                    throw ParallelPreTickEngine.DeferToMainThreadSignal;
                }
            }
        }
    }

    public static void SkillAptitudeWorkerGuardPrefix(SkillRecord __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread &&
            __instance != null &&
            !FieldAccess.SkillRecordAptitudeCached(__instance).HasValue)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void SkillTotallyDisabledWorkerGuardPrefix(SkillRecord __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread &&
            __instance != null &&
            (FieldAccess.SkillRecordCachedTotallyDisabled(__instance) == BoolUnknown.Unknown ||
             FieldAccess.SkillRecordCachedPermanentlyDisabled(__instance) == BoolUnknown.Unknown))
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void SkillPermanentlyDisabledWorkerGuardPrefix(SkillRecord __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread &&
            __instance != null &&
            FieldAccess.SkillRecordCachedPermanentlyDisabled(__instance) == BoolUnknown.Unknown)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void JobGetCachedDriverWorkerGuardPrefix(Verse.AI.Job __instance)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread &&
            __instance != null &&
            __instance.GetCachedDriverDirect == null)
        {
            throw ParallelPreTickEngine.DeferToMainThreadSignal;
        }
    }

    public static void GetDisabledWorkTypesWorkerGuardPrefix(Pawn __instance, bool permanentOnly)
    {
        if (ParallelPreTickEngine.ShouldDeferToMainThread && __instance != null)
        {
            if (permanentOnly
                ? FieldAccess.PawnCachedDisabledWorkTypesPermanent(__instance) == null
                : FieldAccess.PawnCachedDisabledWorkTypes(__instance) == null)
            {
                throw ParallelPreTickEngine.DeferToMainThreadSignal;
            }
        }
    }

    public static void OnGeneTrackerChanged(Pawn_GeneTracker __instance)
    {
        if (__instance == null) return;
        int slot = SlotOfPawnOrObj(__instance.pawn, __instance);
        GeneIndex l1 = Volatile.Read(ref GeneL1[slot]);
        if (l1 != null && ReferenceEquals(l1.Owner, __instance))
        {
            l1.Invalidated = true;
            Volatile.Write(ref GeneL1[slot], null);
        }
        if (GeneL2.TryGetValue(__instance, out GeneIndex l2) && l2 != null)
        {
            l2.Invalidated = true;
        }
    }

    public static void OnGeneTrackerExposeData(Pawn_GeneTracker __instance)
    {
        if (Scribe.mode != LoadSaveMode.Saving)
        {
            OnGeneTrackerChanged(__instance);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static GeneIndex GetOrBuildGeneIndex(Pawn_GeneTracker owner, List<Gene> xeno, List<Gene> endo)
    {
        int xv = xeno != null ? GetGeneListVersion(xeno) : 0;
        int ev = endo != null ? GetGeneListVersion(endo) : 0;
        int l1Slot = SlotOfPawnOrObj(owner.pawn, owner);
        GeneIndex idx = Volatile.Read(ref GeneL1[l1Slot]);
        if (idx != null &&
            ReferenceEquals(idx.Owner, owner) &&
            ReferenceEquals(idx.XenoList, xeno) &&
            ReferenceEquals(idx.EndoList, endo) &&
            idx.XenoVersion == xv &&
            idx.EndoVersion == ev &&
            !idx.Invalidated)
        {
            return idx;
        }
        return GetOrBuildGeneIndexSlow(owner, xeno, xv, endo, ev, l1Slot);
    }

    private static GeneIndex GetOrBuildGeneIndexSlow(
        Pawn_GeneTracker owner,
        List<Gene> xeno,
        int xv,
        List<Gene> endo,
        int ev,
        int l1Slot)
    {
        if (GeneL2.TryGetValue(owner, out GeneIndex l2) &&
            l2 != null &&
            ReferenceEquals(l2.XenoList, xeno) &&
            ReferenceEquals(l2.EndoList, endo) &&
            l2.XenoVersion == xv &&
            l2.EndoVersion == ev &&
            !l2.Invalidated)
        {
            Volatile.Write(ref GeneL1[l1Slot], l2);
            return l2;
        }

        int xCount = xeno?.Count ?? 0;
        int eCount = endo?.Count ?? 0;
        int total = xCount + eCount;
        int tableSize = NextPowerOfTwo(Math.Max(16, total * 2));
        int mask = tableSize - 1;
        GeneEntry[] entries = new GeneEntry[tableSize];
        Gene[] chainItems = null;
        int[] chainNext = null;
        int chainLen = 0;

        // Exact vanilla GenesListForReading order: [xenogenes..., endogenes...]!
        // Insert endogenes backwards FIRST, then xenogenes backwards so chain head order is [xeno 0..xCount-1, endo 0..eCount-1]!
        if (eCount > 0)
        {
            InsertGenesIntoTableReverse(endo, eCount, flagBit: 2, total, entries, mask, ref chainItems, ref chainNext, ref chainLen);
        }
        if (xCount > 0)
        {
            InsertGenesIntoTableReverse(xeno, xCount, flagBit: 1, total, entries, mask, ref chainItems, ref chainNext, ref chainLen);
        }

        GeneIndex built = new GeneIndex(owner, xeno, xv, endo, ev, entries, chainItems, chainNext);
        Interlocked.Increment(ref DiagGeneIndexRebuilds);
        int xvAfter = xeno != null ? GetGeneListVersion(xeno) : 0;
        int evAfter = endo != null ? GetGeneListVersion(endo) : 0;
        if (xvAfter == xv && evAfter == ev)
        {
            GeneL2.AddOrUpdate(owner, built);
            Volatile.Write(ref GeneL1[l1Slot], built);
        }
        return built;
    }

    private static void InsertGenesIntoTableReverse(
        List<Gene> list,
        int count,
        byte flagBit,
        int totalCapacity,
        GeneEntry[] entries,
        int mask,
        ref Gene[] chainItems,
        ref int[] chainNext,
        ref int chainLen)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            Gene g = list[i];
            if (g == null) continue;
            GeneDef d = g.def;
            if (d == null) continue;

            int pos = DefHash(d) & mask;
            while (true)
            {
                GeneDef k = entries[pos].Def;
                if (k == null)
                {
                    entries[pos].Def = d;
                    entries[pos].First = g;
                    entries[pos].FirstExtra = -1;
                    entries[pos].Flags = flagBit;
                    break;
                }
                if (ReferenceEquals(k, d))
                {
                    if (chainItems == null)
                    {
                        chainItems = new Gene[totalCapacity];
                        chainNext = new int[totalCapacity];
                    }
                    int node = chainLen++;
                    chainItems[node] = entries[pos].First;
                    chainNext[node] = entries[pos].FirstExtra;
                    entries[pos].First = g;
                    entries[pos].FirstExtra = node;
                    entries[pos].Flags |= flagBit;
                    break;
                }
                pos = (pos + 1) & mask;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindGeneBucket(GeneEntry[] entries, int mask, GeneDef def)
    {
        int pos = DefHash(def) & mask;
        while (true)
        {
            GeneDef k = entries[pos].Def;
            if (ReferenceEquals(k, def)) return pos;
            if (k == null) return -1;
            pos = (pos + 1) & mask;
        }
    }

    public static bool HasActiveGenePrefix(Pawn_GeneTracker __instance, GeneDef geneDef, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extGeneHasActive || _extGenesListForReading || __instance == null) return true;
        if (geneDef == null)
        {
            __result = false;
            return false;
        }
        List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(__instance);
        List<Gene> endo = FieldAccess.GeneTrackerEndogenes(__instance);
        int xCount = xeno?.Count ?? 0;
        int eCount = endo?.Count ?? 0;
        int total = xCount + eCount;
        if (total == 0)
        {
            __result = false;
            return false;
        }
        if (total <= SmallGeneThreshold)
        {
            for (int i = 0; i < xCount; i++)
            {
                Gene g = xeno[i];
                if (g != null && ReferenceEquals(g.def, geneDef) && g.Active)
                {
                    __result = true;
                    return false;
                }
            }
            for (int i = 0; i < eCount; i++)
            {
                Gene g = endo[i];
                if (g != null && ReferenceEquals(g.def, geneDef) && g.Active)
                {
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }

        GeneIndex idx = GetOrBuildGeneIndex(__instance, xeno, endo);
        int pos = FindGeneBucket(idx.Entries, idx.Mask, geneDef);
        if (pos < 0)
        {
            __result = false;
            return false;
        }
        ref GeneEntry e = ref idx.Entries[pos];
        // ALWAYS evaluate Gene.Active live (respects Overridden, minAgeActive, mutant disablesGenes, modded Active overrides!)
        if (e.First.Active)
        {
            __result = true;
            return false;
        }
        int node = e.FirstExtra;
        if (node >= 0)
        {
            Gene[] items = idx.ChainItems;
            int[] next = idx.ChainNext;
            while (node >= 0)
            {
                if (items[node].Active)
                {
                    __result = true;
                    return false;
                }
                node = next[node];
            }
        }
        __result = false;
        return false;
    }

    public static bool GetGenePrefix(Pawn_GeneTracker __instance, GeneDef geneDef, ref Gene __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extGeneGet || _extGenesListForReading || __instance == null || geneDef == null) return true;
        List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(__instance);
        List<Gene> endo = FieldAccess.GeneTrackerEndogenes(__instance);
        int xCount = xeno?.Count ?? 0;
        int eCount = endo?.Count ?? 0;
        int total = xCount + eCount;
        if (total == 0)
        {
            __result = null;
            return false;
        }
        if (total <= SmallGeneThreshold)
        {
            for (int i = 0; i < xCount; i++)
            {
                Gene g = xeno[i];
                if (g != null && ReferenceEquals(g.def, geneDef))
                {
                    __result = g;
                    return false;
                }
            }
            for (int i = 0; i < eCount; i++)
            {
                Gene g = endo[i];
                if (g != null && ReferenceEquals(g.def, geneDef))
                {
                    __result = g;
                    return false;
                }
            }
            __result = null;
            return false;
        }

        GeneIndex idx = GetOrBuildGeneIndex(__instance, xeno, endo);
        int pos = FindGeneBucket(idx.Entries, idx.Mask, geneDef);
        __result = pos >= 0 ? idx.Entries[pos].First : null;
        return false;
    }

    public static bool HasGenePrefix(Pawn_GeneTracker __instance, GeneDef geneDef, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extGeneHas || _extGenesListForReading || __instance == null) return true;
        if (geneDef == null)
        {
            __result = false;
            return false;
        }
        List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(__instance);
        List<Gene> endo = FieldAccess.GeneTrackerEndogenes(__instance);
        int xCount = xeno?.Count ?? 0;
        int eCount = endo?.Count ?? 0;
        int total = xCount + eCount;
        if (total == 0)
        {
            __result = false;
            return false;
        }
        if (total <= SmallGeneThreshold)
        {
            for (int i = 0; i < xCount; i++)
            {
                Gene g = xeno[i];
                if (g != null && ReferenceEquals(g.def, geneDef))
                {
                    __result = true;
                    return false;
                }
            }
            for (int i = 0; i < eCount; i++)
            {
                Gene g = endo[i];
                if (g != null && ReferenceEquals(g.def, geneDef))
                {
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }

        GeneIndex idx = GetOrBuildGeneIndex(__instance, xeno, endo);
        __result = FindGeneBucket(idx.Entries, idx.Mask, geneDef) >= 0;
        return false;
    }

    public static bool HasXenogenePrefix(Pawn_GeneTracker __instance, GeneDef geneDef, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extGeneHasXeno || __instance == null || geneDef == null) return true;
        List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(__instance);
        int xCount = xeno?.Count ?? 0;
        if (xCount == 0)
        {
            __result = false;
            return false;
        }
        if (xCount <= SmallGeneThreshold)
        {
            for (int i = 0; i < xCount; i++)
            {
                Gene g = xeno[i];
                if (g != null && ReferenceEquals(g.def, geneDef))
                {
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }

        List<Gene> endo = FieldAccess.GeneTrackerEndogenes(__instance);
        GeneIndex idx = GetOrBuildGeneIndex(__instance, xeno, endo);
        int pos = FindGeneBucket(idx.Entries, idx.Mask, geneDef);
        __result = pos >= 0 && (idx.Entries[pos].Flags & 1) != 0;
        return false;
    }

    public static bool HasEndogenePrefix(Pawn_GeneTracker __instance, GeneDef geneDef, ref bool __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extGeneHasEndo || __instance == null || geneDef == null) return true;
        List<Gene> endo = FieldAccess.GeneTrackerEndogenes(__instance);
        int eCount = endo?.Count ?? 0;
        if (eCount == 0)
        {
            __result = false;
            return false;
        }
        if (eCount <= SmallGeneThreshold)
        {
            for (int i = 0; i < eCount; i++)
            {
                Gene g = endo[i];
                if (g != null && ReferenceEquals(g.def, geneDef))
                {
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }

        List<Gene> xeno = FieldAccess.GeneTrackerXenogenes(__instance);
        GeneIndex idx = GetOrBuildGeneIndex(__instance, xeno, endo);
        int pos = FindGeneBucket(idx.Entries, idx.Mask, geneDef);
        __result = pos >= 0 && (idx.Entries[pos].Flags & 2) != 0;
        return false;
    }

    // =========================================================================
    // 3. RimWorld.Pawn_SkillTracker.GetSkill(SkillDef)
    // =========================================================================

    public static bool GetSkillPrefix(Pawn_SkillTracker __instance, SkillDef skillDef, ref SkillRecord __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extSkillGet || __instance == null || skillDef == null) return true;
        List<SkillRecord> list = __instance.skills;
        if (list == null) return true;

        int count = list.Count;
        // 99.9% O(1) direct-index hit: Pawn_SkillTracker populates skills in DefDatabase<SkillDef>.AllDefs (index) order!
        int directIdx = skillDef.index;
        if ((uint)directIdx < (uint)count)
        {
            SkillRecord direct = list[directIdx];
            if (direct != null && ReferenceEquals(direct.def, skillDef))
            {
                __result = direct;
                return false;
            }
        }

        // Reordered small skill list: tight linear scan
        if (count <= SmallReorderedSkillThreshold || (!UseUnsafeAccessorVersion && GetSkillListVersionFallback == null))
        {
            for (int i = 0; i < count; i++)
            {
                SkillRecord sr = list[i];
                if (sr != null && ReferenceEquals(sr.def, skillDef))
                {
                    __result = sr;
                    return false;
                }
            }
            // Fall through to vanilla on miss so exact Log.Error + skills[0] parity is preserved!
            return true;
        }

        // Reordered large modded skill list (>12 skills): O(1) version-tracked SkillIndex
        SkillIndex idx = GetOrBuildSkillIndex(__instance, list);
        int pos = DefHash(skillDef) & idx.Mask;
        SkillEntry[] entries = idx.Entries;
        while (true)
        {
            SkillDef k = entries[pos].Def;
            if (ReferenceEquals(k, skillDef))
            {
                __result = entries[pos].First;
                return false;
            }
            if (k == null) return true; // Exact vanilla error log & skills[0] fallback!
            pos = (pos + 1) & idx.Mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SkillIndex GetOrBuildSkillIndex(Pawn_SkillTracker owner, List<SkillRecord> skills)
    {
        int ver = GetSkillListVersion(skills);
        int l1Slot = SlotOfPawnOrObj(FieldAccess.SkillTrackerPawn(owner), owner);
        SkillIndex idx = Volatile.Read(ref SkillL1[l1Slot]);
        if (idx != null && ReferenceEquals(idx.Owner, owner) && ReferenceEquals(idx.SourceList, skills) && idx.Version == ver)
        {
            return idx;
        }
        return GetOrBuildSkillIndexSlow(owner, skills, ver, l1Slot);
    }

    private static SkillIndex GetOrBuildSkillIndexSlow(Pawn_SkillTracker owner, List<SkillRecord> skills, int ver, int l1Slot)
    {
        if (SkillL2.TryGetValue(owner, out SkillIndex l2) && l2 != null && ReferenceEquals(l2.SourceList, skills) && l2.Version == ver)
        {
            Volatile.Write(ref SkillL1[l1Slot], l2);
            return l2;
        }

        int count = skills.Count;
        int tableSize = NextPowerOfTwo(Math.Max(16, count * 2));
        int mask = tableSize - 1;
        SkillEntry[] entries = new SkillEntry[tableSize];
        for (int i = 0; i < count; i++)
        {
            SkillRecord sr = skills[i];
            if (sr == null || sr.def == null) continue;
            SkillDef d = sr.def;
            int pos = DefHash(d) & mask;
            while (true)
            {
                SkillDef k = entries[pos].Def;
                if (k == null)
                {
                    entries[pos].Def = d;
                    entries[pos].First = sr;
                    break;
                }
                if (ReferenceEquals(k, d)) break; // Preserve first match
                pos = (pos + 1) & mask;
            }
        }

        SkillIndex built = new SkillIndex(owner, skills, ver, entries);
        Interlocked.Increment(ref DiagSkillIndexRebuilds);
        if (GetSkillListVersion(skills) == ver)
        {
            SkillL2.AddOrUpdate(owner, built);
            Volatile.Write(ref SkillL1[l1Slot], built);
        }
        return built;
    }

    // =========================================================================
    // 4. RimWorld.Pawn_NeedsTracker.TryGetNeed(NeedDef, out Need) & TryGetNeed(NeedDef)
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NeedIndex GetOrBuildNeedIndex(Pawn_NeedsTracker owner, List<Need> needs)
    {
        int ver = GetNeedListVersion(needs);
        int l1Slot = SlotOfPawnOrObj(FieldAccess.NeedsTrackerPawn(owner), owner);
        NeedIndex idx = Volatile.Read(ref NeedL1[l1Slot]);
        if (idx != null && ReferenceEquals(idx.Owner, owner) && ReferenceEquals(idx.SourceList, needs) && idx.Version == ver)
        {
            return idx;
        }
        return GetOrBuildNeedIndexSlow(owner, needs, ver, l1Slot);
    }

    private static NeedIndex GetOrBuildNeedIndexSlow(Pawn_NeedsTracker owner, List<Need> needs, int ver, int l1Slot)
    {
        if (NeedL2.TryGetValue(owner, out NeedIndex l2) && l2 != null && ReferenceEquals(l2.SourceList, needs) && l2.Version == ver)
        {
            Volatile.Write(ref NeedL1[l1Slot], l2);
            return l2;
        }

        int count = needs.Count;
        int maxDefIdx = DefDatabase<NeedDef>.DefCount;
        if (maxDefIdx < 16) maxDefIdx = 16;
        if (maxDefIdx > 256) maxDefIdx = 256;
        Need[] byIndex = new Need[maxDefIdx];
        NeedEntry[] overflow = null;
        int overflowMask = 0;

        for (int i = 0; i < count; i++)
        {
            Need n = needs[i];
            if (n == null) continue;
            NeedDef d = n.def;
            if (d == null) continue;

            int dIdx = d.index;
            if ((uint)dIdx < (uint)byIndex.Length)
            {
                if (byIndex[dIdx] == null)
                {
                    byIndex[dIdx] = n;
                    continue;
                }
                if (ReferenceEquals(byIndex[dIdx].def, d)) continue; // Preserve first match for duplicate Need of same NeedDef
                // Different NeedDef reusing same index -> fall through into overflow table
            }

            if (overflow == null)
            {
                int tableSize = NextPowerOfTwo(Math.Max(16, count * 2));
                overflow = new NeedEntry[tableSize];
                overflowMask = tableSize - 1;
            }
            int pos = DefHash(d) & overflowMask;
            while (true)
            {
                NeedDef k = overflow[pos].Def;
                if (k == null)
                {
                    overflow[pos].Def = d;
                    overflow[pos].First = n;
                    break;
                }
                if (ReferenceEquals(k, d)) break;
                pos = (pos + 1) & overflowMask;
            }
        }

        NeedIndex built = new NeedIndex(owner, needs, ver, byIndex, overflow);
        Interlocked.Increment(ref DiagNeedIndexRebuilds);
        if (GetNeedListVersion(needs) == ver)
        {
            NeedL2.AddOrUpdate(owner, built);
            Volatile.Write(ref NeedL1[l1Slot], built);
        }
        return built;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Need LookupNeedFast(Pawn_NeedsTracker tracker, List<Need> needs, NeedDef def)
    {
        int count = needs.Count;
        if (count == 0) return null;
        if (count <= SmallNeedThreshold)
        {
            ReadOnlySpan<Need> span = CollectionsMarshal.AsSpan(needs);
            for (int i = 0; i < span.Length; i++)
            {
                Need n = span[i];
                if (n != null && ReferenceEquals(n.def, def)) return n;
            }
            return null;
        }

        NeedIndex idx = GetOrBuildNeedIndex(tracker, needs);
        int dIdx = def.index;
        Need[] byIdx = idx.ByIndex;
        if ((uint)dIdx < (uint)byIdx.Length)
        {
            Need direct = byIdx[dIdx];
            if (direct != null && ReferenceEquals(direct.def, def)) return direct;
            if (idx.Overflow == null) return null;
        }
        NeedEntry[] overflow = idx.Overflow;
        if (overflow == null) return null;
        int mask = idx.OverflowMask;
        int pos = DefHash(def) & mask;
        while (true)
        {
            NeedDef k = overflow[pos].Def;
            if (ReferenceEquals(k, def)) return overflow[pos].First;
            if (k == null) return null;
            pos = (pos + 1) & mask;
        }
    }

    public static bool TryGetNeedOutPrefix(Pawn_NeedsTracker __instance, NeedDef def, out Need need, ref bool __result)
    {
        need = null;
        if (!RimTurboMod.Settings.enableOptimizations || _extNeedTryGetOut || __instance == null || def == null) return true;
        List<Need> needs = FieldAccess.NeedsTrackerList(__instance);
        if (needs == null) return true;

        need = LookupNeedFast(__instance, needs, def);
        __result = need != null;
        return false;
    }

    public static bool TryGetNeedDefPrefix(Pawn_NeedsTracker __instance, NeedDef def, ref Need __result)
    {
        if (!RimTurboMod.Settings.enableOptimizations || _extNeedTryGetDef || _extNeedTryGetOut || __instance == null || def == null) return true;
        List<Need> needs = FieldAccess.NeedsTrackerList(__instance);
        if (needs == null) return true;

        __result = LookupNeedFast(__instance, needs, def);
        return false;
    }
}

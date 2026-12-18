using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimTurbo.Core;

/// <summary>
/// Startup recursive IL call-graph safety verifier for worker-thread execution paths
/// (ThoughtWorker pre-evaluation, JobDriver FailOn/EndOn/JumpIf predicates, and StatWorker warming).
/// Guarantees that no worker thread can transitively reach non-thread-safe pools (SimplePool/FullPool),
/// Pawn_RelationsTracker graph traversals, stateful Verse.Rand, RegionTraverser/FloodFiller/GenClosest,
/// WealthWatcher/RoomStatWorker/QuestUtility, or mutable static scratch collections.
/// </summary>
internal static class WorkerThreadSafetyAuditor
{
    private const int MaxDepth = 24;
    private const int MaxVisitedMethods = 512;

    private static readonly Assembly VanillaAsm = typeof(Thing).Assembly;
    private static readonly Assembly RimTurboAsm = typeof(WorkerThreadSafetyAuditor).Assembly;

    private static readonly OpCode[] SingleByteOpCodes = new OpCode[256];
    private static readonly OpCode[] TwoByteOpCodes = new OpCode[256];

    private static readonly ConcurrentDictionary<MethodBase, bool> SafeMethodCache = new();
    private static readonly ConcurrentDictionary<MethodBase, bool> SafeToilPredicateMethodCache = new();
    private static readonly ConcurrentDictionary<Type, bool> SafeSpecialThingFilterWorkerCache = new();
    private static readonly ConcurrentDictionary<MethodBase, string> RejectReasonCache = new();

    private static readonly MethodInfo MiRandValueAsync = typeof(Rand).GetMethod(nameof(Rand.ValueAsync), BindingFlags.Public | BindingFlags.Static);
    private static readonly MethodInfo MiCanEverPlantAtBool = typeof(PlantUtility).GetMethod(
        nameof(PlantUtility.CanEverPlantAt),
        BindingFlags.Public | BindingFlags.Static,
        null,
        new[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(bool), typeof(bool) },
        null);
    private static readonly MethodInfo MiCanEverPlantAtReport = typeof(PlantUtility).GetMethod(
        nameof(PlantUtility.CanEverPlantAt),
        BindingFlags.Public | BindingFlags.Static,
        null,
        new[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(Thing).MakeByRefType(), typeof(bool), typeof(bool), typeof(bool) },
        null);
    private static readonly MethodInfo MiGetNextHighestTrainability = typeof(TrainableUtility).GetMethod(
        "GetNextHighestTrainability",
        BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static,
        null,
        new[] { typeof(TrainabilityDef) },
        null);
    private static readonly MethodInfo MiGetFirstDirectRelationPawn = typeof(Pawn_RelationsTracker).GetMethod(
        nameof(Pawn_RelationsTracker.GetFirstDirectRelationPawn),
        BindingFlags.Public | BindingFlags.Instance,
        null,
        new[] { typeof(PawnRelationDef), typeof(Predicate<Pawn>) },
        null);
    private static readonly MethodInfo MiTryGetPawnOrCorpseStat = typeof(PawnOrCorpseStatUtility).GetMethod(
        nameof(PawnOrCorpseStatUtility.TryGetPawnOrCorpseStat),
        BindingFlags.Public | BindingFlags.Static,
        null,
        new[] { typeof(StatRequest), typeof(Func<Pawn, float>), typeof(Func<ThingDef, float>), typeof(float).MakeByRefType() },
        null);
    private static readonly MethodInfo MiTileTempRetrieveCachedData = typeof(TileTemperaturesComp).GetMethod(
        "RetrieveCachedData",
        BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
        null,
        new[] { typeof(PlanetTile) },
        null);
    private static readonly MethodInfo MiSkillPermanentlyDisabled = typeof(SkillRecord).GetProperty(
        nameof(SkillRecord.PermanentlyDisabled),
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod();
    private static readonly MethodInfo MiSkillCalcTotallyDisabled = typeof(SkillRecord).GetMethod(
        "CalculateTotallyDisabled",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo MiSkillCalcPermanentlyDisabled = typeof(SkillRecord).GetMethod(
        "CalculatePermanentlyDisabled",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo MiJobMakeDriver = typeof(Job).GetMethod(
        nameof(Job.MakeDriver),
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
        null,
        new[] { typeof(Pawn) },
        null);
    private static readonly MethodInfo MiVerbTrackerAllVerbs = typeof(VerbTracker).GetProperty(
        nameof(VerbTracker.AllVerbs),
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod();
    private static readonly MethodInfo MiVerbTrackerInitVerbsFromZero = typeof(VerbTracker).GetMethod(
        nameof(VerbTracker.InitVerbsFromZero),
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo MiPreceptNobleWeapons = typeof(Precept_Weapon).GetProperty(
        "NobleWeapons",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(nonPublic: true);
    private static readonly MethodInfo MiPreceptDespisedWeapons = typeof(Precept_Weapon).GetProperty(
        "DespisedWeapons",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(nonPublic: true);
    private static readonly MethodInfo MiPreceptRoleIsAssigned = typeof(Precept_Role).GetMethod(
        nameof(Precept_Role.IsAssigned),
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
        null,
        new[] { typeof(Pawn) },
        null);
    private static volatile bool _trainableDefsPrewarmed;
    private static volatile bool _specialThingFilterWorkersPrewarmed;
    private static volatile bool _bodyDefPartTablesPrewarmed;

    internal static void EnsureReadOnlyVanillaTablesPrewarmed()
    {
        if (!_trainableDefsPrewarmed)
        {
            try
            {
                if (MiGetNextHighestTrainability != null && DefDatabase<TrainabilityDef>.DefCount > 0)
                {
                    MiGetNextHighestTrainability.Invoke(null, new object[] { null });
                    _trainableDefsPrewarmed = true;
                }
            }
            catch
            {
                _trainableDefsPrewarmed = false;
            }
        }
        if (!_specialThingFilterWorkersPrewarmed)
        {
            try
            {
                List<SpecialThingFilterDef> all = DefDatabase<SpecialThingFilterDef>.AllDefsListForReading;
                if (all != null && all.Count > 0)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        _ = all[i]?.Worker;
                    }
                    _specialThingFilterWorkersPrewarmed = true;
                }
            }
            catch
            {
                _specialThingFilterWorkersPrewarmed = false;
            }
        }
        if (!_bodyDefPartTablesPrewarmed)
        {
            try
            {
                List<BodyDef> bodies = DefDatabase<BodyDef>.AllDefsListForReading;
                List<BodyPartTagDef> tags = DefDatabase<BodyPartTagDef>.AllDefsListForReading;
                List<BodyPartDef> partDefs = DefDatabase<BodyPartDef>.AllDefsListForReading;
                if (bodies != null && bodies.Count > 0 && tags != null && partDefs != null)
                {
                    for (int bi = 0; bi < bodies.Count; bi++)
                    {
                        BodyDef bd = bodies[bi];
                        if (bd == null) continue;
                        for (int ti = 0; ti < tags.Count; ti++)
                        {
                            BodyPartTagDef tag = tags[ti];
                            if (tag != null) _ = bd.GetPartsWithTag(tag);
                        }
                        for (int pi = 0; pi < partDefs.Count; pi++)
                        {
                            BodyPartDef pd = partDefs[pi];
                            if (pd != null) _ = bd.GetPartsWithDef(pd);
                        }
                    }
                    _bodyDefPartTablesPrewarmed = true;
                }
            }
            catch
            {
                _bodyDefPartTablesPrewarmed = false;
            }
        }
    }

    static WorkerThreadSafetyAuditor()
    {
        FieldInfo[] fields = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].GetValue(null) is not OpCode op) continue;
            ushort val = unchecked((ushort)op.Value);
            if (val < 256)
            {
                SingleByteOpCodes[val] = op;
            }
            else if ((val & 0xFF00) == 0xFE00)
            {
                TwoByteOpCodes[val & 0xFF] = op;
            }
        }
    }

    private const int GroupTrivialHolders = 0;
    private const int GroupJobEndableGetActor = 1;
    private const int GroupBuildableDriverRect = 2;
    private const int GroupPreceptRoleIsAssigned = 3;
    private const int GroupBillGiverUsable = 4;
    private const int HolderGroupCount = 5;

    private static readonly object HolderVerificationLock = new();
    private static int _activeVerificationMask;
    private static int _currentHypothesesUsed;
    private static int _provisionalTrueMask;
    private static readonly int[] ProvisionalDeps = new int[HolderGroupCount];

    private static volatile int _trivialHolderGettersState; // 0 = unknown, 1 = safe, -1 = unsafe
    private static volatile int _jobEndableGetActorState;   // 0 = unknown, 1 = safe, -1 = unsafe
    private static volatile int _buildableDriverRectState;  // 0 = unknown, 1 = safe, -1 = unsafe
    private static volatile int _preceptRoleIsAssignedState; // 0 = unknown, 1 = safe, -1 = unsafe
    private static volatile int _billGiverUsableState;      // 0 = unknown, 1 = safe, -1 = unsafe
    private static volatile HashSet<Assembly> _knownLoadedModAssemblies;

    public static void ClearCache()
    {
        SafeMethodCache.Clear();
        SafeToilPredicateMethodCache.Clear();
        SafeSpecialThingFilterWorkerCache.Clear();
        RejectReasonCache.Clear();
        lock (HolderVerificationLock)
        {
            _trivialHolderGettersState = 0;
            _jobEndableGetActorState = 0;
            _buildableDriverRectState = 0;
            _preceptRoleIsAssignedState = 0;
            _billGiverUsableState = 0;
            if (_activeVerificationMask == 0)
            {
                _provisionalTrueMask = 0;
                Array.Clear(ProvisionalDeps, 0, HolderGroupCount);
                _currentHypothesesUsed = 0;
            }
        }
        _knownLoadedModAssemblies = null;
    }

    public static bool IsMethodGraphWorkerSafe(MethodBase root)
    {
        if (root == null) return false;
        return SafeMethodCache.GetOrAdd(root, static m =>
        {
            bool ok = AnalyzeMethodGraph(m, MaxDepth, allowRootToilClosureDelegateFields: false, out string reason);
            if (!ok && reason != null)
            {
                RejectReasonCache[m] = reason;
            }
            return ok;
        });
    }

    /// <summary>
    /// Variant used strictly by ParallelPreTickEngine.IsWorkerSafePredicateSingle after it explicitly audits every
    /// captured Delegate field on the closure object (e.g. ToilFailConditions.FailOn(Func&lt;bool&gt;) wrappers).
    /// Unaudited delegate invokes anywhere else in the call graph remain strictly rejected!
    /// </summary>
    public static bool IsToilPredicateMethodGraphWorkerSafe(MethodBase root)
    {
        if (root == null) return false;
        return SafeToilPredicateMethodCache.GetOrAdd(root, static m =>
        {
            bool ok = AnalyzeMethodGraph(m, MaxDepth, allowRootToilClosureDelegateFields: true, out string reason);
            if (!ok && reason != null)
            {
                RejectReasonCache[m] = reason;
            }
            return ok;
        });
    }

    internal static string GetRejectSampleSummary(int maxItems = 12)
    {
        if (RejectReasonCache.IsEmpty) return "";
        var sb = new System.Text.StringBuilder();
        int count = 0;
        foreach (KeyValuePair<MethodBase, string> kv in RejectReasonCache)
        {
            if (count > 0) sb.Append("; ");
            sb.Append(kv.Key.DeclaringType?.Name).Append('.').Append(kv.Key.Name).Append("=>").Append(kv.Value);
            if (++count >= maxItems) break;
        }
        return sb.ToString();
    }

    public static bool AuditMethod(MethodBase root, out string rejectReason)
    {
        if (root == null)
        {
            rejectReason = "NullMethod";
            return false;
        }
        bool ok = AnalyzeMethodGraph(root, MaxDepth, allowRootToilClosureDelegateFields: false, out rejectReason);
        SafeMethodCache[root] = ok;
        if (!ok && rejectReason != null)
        {
            RejectReasonCache[root] = rejectReason;
        }
        return ok;
    }

    internal static bool AuditMethodWithMaxDepth(MethodBase root, int maxDepth, out string rejectReason)
    {
        if (root == null)
        {
            rejectReason = "NullMethod";
            return false;
        }
        return AnalyzeMethodGraph(root, maxDepth, allowRootToilClosureDelegateFields: false, out rejectReason, concreteSelfType: null);
    }

    private static bool AuditMethodForConcreteType(MethodBase root, Type concreteSelfType, out string rejectReason)
    {
        if (root == null)
        {
            rejectReason = "NullMethod";
            return false;
        }
        bool ok = AnalyzeMethodGraph(root, MaxDepth, allowRootToilClosureDelegateFields: false, out rejectReason, concreteSelfType: concreteSelfType);
        if (!ok && rejectReason != null)
        {
            RejectReasonCache[root] = rejectReason;
        }
        return ok;
    }

    public static bool IsStatTypeWorkerSafe(Type statWorkerOrPartType, out string rejectReason)
    {
        rejectReason = null;
        if (statWorkerOrPartType == null || statWorkerOrPartType.Assembly != VanillaAsm)
        {
            rejectReason = "NonVanillaAssembly";
            return false;
        }
        if (typeof(StatPart).IsAssignableFrom(statWorkerOrPartType))
        {
            MethodInfo mTransform = statWorkerOrPartType.GetMethod(
                nameof(StatPart.TransformValue),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(StatRequest), typeof(float).MakeByRefType() },
                null);
            if (mTransform != null && mTransform.DeclaringType != typeof(StatPart) && !AuditMethodForConcreteType(mTransform, statWorkerOrPartType, out rejectReason))
            {
                return false;
            }
            return true;
        }
        if (typeof(StatWorker).IsAssignableFrom(statWorkerOrPartType))
        {
            if (statWorkerOrPartType == typeof(StatWorker)) return true;
            MethodInfo mUnfin = statWorkerOrPartType.GetMethod(
                nameof(StatWorker.GetValueUnfinalized),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(StatRequest), typeof(bool) },
                null);
            if (mUnfin != null && mUnfin.DeclaringType != typeof(StatWorker) && !AuditMethodForConcreteType(mUnfin, statWorkerOrPartType, out rejectReason))
            {
                return false;
            }
            MethodInfo mBaseVal = statWorkerOrPartType.GetMethod(
                nameof(StatWorker.GetBaseValueFor),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(StatRequest) },
                null);
            if (mBaseVal != null && mBaseVal.DeclaringType != typeof(StatWorker) && !AuditMethodForConcreteType(mBaseVal, statWorkerOrPartType, out rejectReason))
            {
                return false;
            }
            MethodInfo mDisabled = statWorkerOrPartType.GetMethod(
                nameof(StatWorker.IsDisabledFor),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(Thing) },
                null);
            if (mDisabled != null && mDisabled.DeclaringType != typeof(StatWorker) && !AuditMethodForConcreteType(mDisabled, statWorkerOrPartType, out rejectReason))
            {
                return false;
            }
            MethodInfo mFin = statWorkerOrPartType.GetMethod(
                nameof(StatWorker.FinalizeValue),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(StatRequest), typeof(float).MakeByRefType(), typeof(bool) },
                null);
            if (mFin != null && mFin.DeclaringType != typeof(StatWorker) && !AuditMethodForConcreteType(mFin, statWorkerOrPartType, out rejectReason))
            {
                return false;
            }
            return true;
        }
        return false;
    }

    public static bool IsThoughtWorkerGraphSafe(Type workerType, out string rejectReason)
    {
        rejectReason = null;
        if (workerType == null || workerType.Assembly != VanillaAsm)
        {
            rejectReason = "NonVanillaAssembly";
            return false;
        }

        MethodInfo mCurrentState = workerType.GetMethod(
            nameof(ThoughtWorker.CurrentState),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(Pawn) },
            null);
        if (mCurrentState != null)
        {
            if (ModCompatibility.HasExternalHarmonyPatch(mCurrentState))
            {
                rejectReason = "ExternalHarmonyPatch:ThoughtWorker.CurrentState";
                return false;
            }
            if (mCurrentState.DeclaringType != typeof(ThoughtWorker) &&
                !AuditMethodForConcreteType(mCurrentState, workerType, out rejectReason))
            {
                return false;
            }
        }

        MethodInfo mPostProcessed = typeof(ThoughtWorker).GetMethod(
            "PostProcessedState",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(ThoughtState) },
            null);
        if (mPostProcessed != null && ModCompatibility.HasExternalHarmonyPatch(mPostProcessed))
        {
            rejectReason = "ExternalHarmonyPatch:ThoughtWorker.PostProcessedState";
            return false;
        }

        MethodInfo mPostProcess = workerType.GetMethod(
            "PostProcessState",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(ThoughtState), typeof(Pawn) },
            null);
        if (mPostProcess != null)
        {
            if (ModCompatibility.HasExternalHarmonyPatch(mPostProcess))
            {
                rejectReason = "ExternalHarmonyPatch:ThoughtWorker.PostProcessState";
                return false;
            }
            if (mPostProcess.DeclaringType != typeof(ThoughtWorker) &&
                !AuditMethodForConcreteType(mPostProcess, workerType, out rejectReason))
            {
                return false;
            }
        }

        MethodInfo mCurrentInternal = workerType.GetMethod(
            "CurrentStateInternal",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(Pawn) },
            null);
        if (mCurrentInternal == null)
        {
            rejectReason = "MissingCurrentStateInternal";
            return false;
        }
        if (!AuditMethodForConcreteType(mCurrentInternal, workerType, out rejectReason)) return false;

        return true;
    }

    public static bool IsSpecialThingFilterWorkerSafe(Type workerType)
    {
        if (workerType == null || workerType.Assembly != VanillaAsm) return false;
        return SafeSpecialThingFilterWorkerCache.GetOrAdd(workerType, static wt =>
        {
            if (!typeof(SpecialThingFilterWorker).IsAssignableFrom(wt)) return false;
            MethodInfo mMatches = wt.GetMethod(
                nameof(SpecialThingFilterWorker.Matches),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(Thing) },
                null);
            if (mMatches == null) return false;
            return AuditMethodForConcreteType(mMatches, wt, out _);
        });
    }

    private static bool AnalyzeMethodGraph(MethodBase root, int maxDepth, bool allowRootToilClosureDelegateFields, out string rejectReason, Type concreteSelfType = null)
    {
        rejectReason = null;
        try
        {
            if (root == null || root.DeclaringType == null || root.DeclaringType.Assembly != VanillaAsm)
            {
                rejectReason = "NonVanillaRoot";
                return false;
            }
            bool rootIsToilFailClosure = allowRootToilClosureDelegateFields &&
                                         !root.IsStatic &&
                                         root.DeclaringType != null &&
                                         root.DeclaringType.IsSealed &&
                                         root.DeclaringType.Assembly == VanillaAsm &&
                                         root.DeclaringType.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal);
            var visited = new HashSet<(MethodBase method, bool nonVirtual)>();
            var queue = new Queue<(MethodBase method, int depth, bool nonVirtual)>();
            queue.Enqueue((root, 0, false));
            visited.Add((root, false));

            while (queue.Count > 0)
            {
                if (visited.Count > MaxVisitedMethods)
                {
                    rejectReason = "GraphTooLarge";
                    return false;
                }

                var (method, depth, nonVirtual) = queue.Dequeue();
                if (IsForbiddenMethod(method, out rejectReason))
                {
                    return false;
                }

                // Audited safe boundaries (already protected by RimTurbo thread-safe caches / DeferToMainThreadSignal)
                if (IsAuditedSafeBoundary(method))
                {
                    continue;
                }

                // Reject any direct or transitive method residing in a modded/non-framework assembly.
                // Only recurse into Vanilla Assembly-CSharp methods (BCL / Unity pure helpers don't need IL recursion,
                // except we still checked IsForbiddenMethod above).
                Type decl = method.DeclaringType;
                if (decl == null)
                {
                    continue;
                }
                if (IsModdedAssembly(decl.Assembly))
                {
                    rejectReason = $"ModdedMethodCall:{decl.FullName}.{method.Name}";
                    return false;
                }
                if (decl.Assembly != VanillaAsm)
                {
                    continue;
                }

                if (ModCompatibility.HasExternalHarmonyPatch(method))
                {
                    rejectReason = $"ExternalHarmonyPatch:{decl.Name}.{method.Name}";
                    return false;
                }

                // Resolve concrete overrides for BOTH abstract AND non-abstract virtual template methods
                // on the audited concrete ThoughtWorker / StatWorker / StatPart hierarchy (e.g. ThoughtWorker.PostProcessState,
                // ThoughtWorker_Precept.ShouldHaveThought, StatPart_Curve.AppliesTo/CurveXGetter).
                // Skip redirect when caller explicitly invoked `base.M(...)` via non-virtual `OpCodes.Call`!
                if (!nonVirtual && concreteSelfType != null && method.IsVirtual && !method.IsFinal && !decl.IsInterface && decl.IsAssignableFrom(concreteSelfType))
                {
                    ParameterInfo[] ps = method.GetParameters();
                    Type[] pTypes = new Type[ps.Length];
                    for (int pi = 0; pi < ps.Length; pi++) pTypes[pi] = ps[pi].ParameterType;
                    MethodInfo concreteImpl = concreteSelfType.GetMethod(
                        method.Name,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        pTypes,
                        null);
                    if (concreteImpl != null && !concreteImpl.IsAbstract && concreteImpl.DeclaringType != null)
                    {
                        if (!ReferenceEquals(concreteImpl, method))
                        {
                            if (visited.Add((concreteImpl, false)))
                            {
                                if (depth + 1 > maxDepth)
                                {
                                    rejectReason = $"MaxDepthExceeded:{concreteImpl.DeclaringType.Name}.{concreteImpl.Name}";
                                    return false;
                                }
                                queue.Enqueue((concreteImpl, depth + 1, false));
                            }
                            continue;
                        }
                    }
                }

                if (method.IsAbstract || decl.IsInterface)
                {
                    // 1) StatPart.TransformValue is audited per concrete StatPart attached to StatDef.parts.
                    if (decl == typeof(StatPart) && method.Name == nameof(StatPart.TransformValue))
                    {
                        continue;
                    }
                    // 2) Trivial read-only container/holder property getters (83/83 IThingHolder.ParentHolder, 2/2 ThingOwner.Count,
                    //    5/5 IThingHolderWithDrawnPawn.HeldPawnPosture in vanilla, plus runtime verification of any modded implementations).
                    if (IsVerifiedTrivialHolderGetter(decl, method.Name))
                    {
                        continue;
                    }
                    rejectReason = $"AbstractOrInterfaceDispatch:{decl.Name}.{method.Name}";
                    return false;
                }

                MethodBody body = method.GetMethodBody();
                byte[] il = body?.GetILAsByteArray();
                if (il == null || il.Length == 0)
                {
                    rejectReason = $"MissingMethodBody:{decl.Name}.{method.Name}";
                    return false;
                }

                Module module = method.Module;
                Type[] typeGenArgs = decl.IsGenericType ? decl.GetGenericArguments() : Type.EmptyTypes;
                Type[] methodGenArgs = (method is MethodInfo && method.IsGenericMethod)
                    ? method.GetGenericArguments()
                    : Type.EmptyTypes;
                bool allowAuditedClosureInvokeHere = rootIsToilFailClosure && ReferenceEquals(method, root);
                bool loadedRootClosureDelegateField = false;
                bool methodHasDelegateParam = false;
                ParameterInfo[] methodParams = method.GetParameters();
                for (int pi = 0; pi < methodParams.Length; pi++)
                {
                    if (typeof(Delegate).IsAssignableFrom(methodParams[pi].ParameterType))
                    {
                        methodHasDelegateParam = true;
                        break;
                    }
                }
                PreScanMethodDelegateSources(
                    il,
                    module,
                    decl,
                    typeGenArgs,
                    methodGenArgs,
                    allowAuditedClosureInvokeHere,
                    out bool sawLdftnInMethod,
                    out bool sawNonCacheDelegateSource,
                    out bool sawForeignDelegateSource);
                OpCode prevOp = OpCodes.Nop;

                int offset = 0;
                int len = il.Length;
                while (offset < len)
                {
                    byte b = il[offset++];
                    OpCode op;
                    if (b == 0xFE)
                    {
                        if (offset >= len)
                        {
                            rejectReason = "TruncatedIL";
                            return false;
                        }
                        op = TwoByteOpCodes[il[offset++]];
                    }
                    else
                    {
                        op = SingleByteOpCodes[b];
                    }

                    switch (op.OperandType)
                    {
                        case OperandType.InlineNone:
                            break;

                        case OperandType.ShortInlineBrTarget:
                        case OperandType.ShortInlineI:
                        case OperandType.ShortInlineVar:
                            offset += 1;
                            break;

                        case OperandType.InlineVar:
                            offset += 2;
                            break;

                        case OperandType.InlineBrTarget:
                        case OperandType.InlineI:
                        case OperandType.InlineSig:
                        case OperandType.InlineString:
                        case OperandType.ShortInlineR:
                            if (op == OpCodes.Calli)
                            {
                                rejectReason = $"IndirectCalli (in {decl.Name}.{method.Name})";
                                return false;
                            }
                            offset += 4;
                            break;

                        case OperandType.InlineI8:
                        case OperandType.InlineR:
                            offset += 8;
                            break;

                        case OperandType.InlineSwitch:
                        {
                            if (offset + 4 > len)
                            {
                                rejectReason = "TruncatedSwitch";
                                return false;
                            }
                            int count = BitConverter.ToInt32(il, offset);
                            offset += 4 + (count * 4);
                            break;
                        }

                        case OperandType.InlineField:
                        {
                            if (offset + 4 > len)
                            {
                                rejectReason = "TruncatedField";
                                return false;
                            }
                            int token = BitConverter.ToInt32(il, offset);
                            offset += 4;

                            FieldInfo fi = module.ResolveField(token, typeGenArgs, methodGenArgs);
                            bool isRootClosureDelField = allowAuditedClosureInvokeHere && fi != null && !fi.IsStatic && op == OpCodes.Ldfld &&
                                                         fi.DeclaringType == decl && typeof(Delegate).IsAssignableFrom(fi.FieldType);
                            if (fi != null && (op == OpCodes.Ldfld || op == OpCodes.Ldsfld) &&
                                typeof(Delegate).IsAssignableFrom(fi.FieldType) &&
                                !IsCompilerLambdaCacheField(fi))
                            {
                                sawNonCacheDelegateSource = true;
                                if (!isRootClosureDelField)
                                {
                                    sawForeignDelegateSource = true;
                                }
                            }
                            if (isRootClosureDelField)
                            {
                                loadedRootClosureDelegateField = true;
                            }
                            if (fi != null && !fi.IsStatic && op == OpCodes.Stfld && fi.DeclaringType != null)
                            {
                                Type fDecl = fi.DeclaringType;
                                if (typeof(JobDriver).IsAssignableFrom(fDecl) ||
                                    typeof(Toil).IsAssignableFrom(fDecl) ||
                                    (fDecl == decl && decl.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal)))
                                {
                                    // Stateful FailOn/EndCondition mutating JobDriver, Toil, or captured closure fields
                                    // (e.g. JobDriver_Lessontaking.waitingForTeacherTicks++) would double-increment when re-verified on Main Thread!
                                    rejectReason = $"StatefulJobDriverFieldWrite:{fDecl.Name}.{fi.Name}";
                                    return false;
                                }
                                if (typeof(ThoughtWorker).IsAssignableFrom(fDecl) ||
                                    typeof(StatWorker).IsAssignableFrom(fDecl) ||
                                    typeof(StatPart).IsAssignableFrom(fDecl) ||
                                    typeof(SpecialThingFilterWorker).IsAssignableFrom(fDecl))
                                {
                                    bool isIdempotentDefWorkerInit =
                                        (fDecl == typeof(StatPart) && fi.Name == "parentStat" && method.DeclaringType == typeof(StatDef)) ||
                                        (fDecl == typeof(StatWorker) && fi.Name == "stat" && method.DeclaringType == typeof(StatWorker) && method.Name == "InitSetStat") ||
                                        (fDecl == typeof(ThoughtWorker) && fi.Name == "def" && method.DeclaringType == typeof(ThoughtDef)) ||
                                        (fDecl == typeof(SpecialThingFilterWorker) && method.DeclaringType == typeof(SpecialThingFilterDef));
                                    if (!isIdempotentDefWorkerInit)
                                    {
                                        rejectReason = $"SharedWorkerFieldWrite:{fDecl.Name}.{fi.Name}";
                                        return false;
                                    }
                                }
                            }
                            if (fi != null && !fi.IsStatic && (op == OpCodes.Ldfld || op == OpCodes.Ldflda) && IsMutableInstanceScratchField(fi))
                            {
                                rejectReason = $"MutableInstanceScratch:{fi.DeclaringType?.Name}.{fi.Name}";
                                return false;
                            }
                            if (fi != null && fi.IsStatic)
                            {
                                if (IsForbiddenType(fi.DeclaringType, out rejectReason))
                                {
                                    return false;
                                }
                                if (op == OpCodes.Stsfld && !IsThreadStatic(fi) && !IsCompilerLambdaCacheField(fi))
                                {
                                    rejectReason = $"StaticFieldWrite:{fi.DeclaringType?.Name}.{fi.Name}";
                                    return false;
                                }
                                if ((op == OpCodes.Ldsfld || op == OpCodes.Ldsflda) && IsMutableStaticCollectionField(fi))
                                {
                                    rejectReason = $"MutableStaticCollection:{fi.DeclaringType?.Name}.{fi.Name}";
                                    return false;
                                }
                            }
                            break;
                        }

                        case OperandType.InlineMethod:
                        {
                            if (offset + 4 > len)
                            {
                                rejectReason = "TruncatedMethod";
                                return false;
                            }
                            int token = BitConverter.ToInt32(il, offset);
                            offset += 4;

                            MethodBase callee = module.ResolveMethod(token, typeGenArgs, methodGenArgs);
                            if (callee == null) break;

                            if (op == OpCodes.Ldftn)
                            {
                                sawLdftnInMethod = true;
                            }
                            else if (op == OpCodes.Ldvirtftn || (callee is MethodInfo miRet && typeof(Delegate).IsAssignableFrom(miRet.ReturnType)))
                            {
                                sawNonCacheDelegateSource = true;
                                sawForeignDelegateSource = true;
                            }

                            bool isAuditedClosureDelegateInvoke =
                                allowAuditedClosureInvokeHere &&
                                loadedRootClosureDelegateField &&
                                !methodHasDelegateParam &&
                                !sawForeignDelegateSource &&
                                callee.DeclaringType != null &&
                                typeof(Delegate).IsAssignableFrom(callee.DeclaringType) &&
                                callee.Name == "Invoke";
                            if (!isAuditedClosureDelegateInvoke && IsForbiddenMethod(callee, out rejectReason))
                            {
                                rejectReason = $"{rejectReason} (in {decl.Name}.{method.Name})";
                                return false;
                            }
                            if (isAuditedClosureDelegateInvoke)
                            {
                                loadedRootClosureDelegateField = false;
                            }

                            // 1) Pawn_RelationsTracker.GetFirstDirectRelationPawn(def, null): when caller statically pushes ldnull
                            //    for the optional Predicate<Pawn>, no delegate is invoked — only a read-only directRelations scan.
                            bool isNullPredicateDirectRelationScan =
                                callee == MiGetFirstDirectRelationPawn &&
                                (op == OpCodes.Call || op == OpCodes.Callvirt) &&
                                prevOp == OpCodes.Ldnull &&
                                !methodHasDelegateParam &&
                                !sawNonCacheDelegateSource &&
                                !sawLdftnInMethod &&
                                !ModCompatibility.HasExternalHarmonyPatch(callee);

                            // 2) PawnOrCorpseStatUtility.TryGetPawnOrCorpseStat(req, pawnGetter, defGetter, out stat):
                            //    when the vanilla caller constructs its Func<> delegates inline via ldftn (no Delegate params/fields/returns),
                            //    every ldftn lambda target in this method is ALREADY enqueued & audited by this InlineMethod branch.
                            bool isAuditedInlineStatDelegateHelper =
                                callee == MiTryGetPawnOrCorpseStat &&
                                (op == OpCodes.Call || op == OpCodes.Callvirt) &&
                                sawLdftnInMethod &&
                                !methodHasDelegateParam &&
                                !sawNonCacheDelegateSource &&
                                !ModCompatibility.HasExternalHarmonyPatch(callee);

                            // 3) GenCollection.Any<T>(List<T>, Predicate<T>): pure `list.FindIndex(predicate) != -1` wrapper.
                            //    When the vanilla caller constructs its Predicate<T> inline via ldftn (no Delegate params/fields/returns),
                            //    every ldftn lambda target in this method is ALREADY enqueued & audited by this InlineMethod branch.
                            bool isAuditedInlineListAnyHelper =
                                callee.DeclaringType == typeof(GenCollection) &&
                                callee.Name == nameof(GenCollection.Any) &&
                                callee.GetParameters().Length == 2 &&
                                (op == OpCodes.Call || op == OpCodes.Callvirt) &&
                                sawLdftnInMethod &&
                                !methodHasDelegateParam &&
                                !sawNonCacheDelegateSource &&
                                !ModCompatibility.HasExternalHarmonyPatch(callee) &&
                                !(callee is MethodInfo miAnyGen && miAnyGen.IsGenericMethod &&
                                  ModCompatibility.HasExternalHarmonyPatch(miAnyGen.GetGenericMethodDefinition()));

                            Type calleeDecl = callee.DeclaringType;
                            if (calleeDecl != null && calleeDecl.Assembly == VanillaAsm)
                            {
                                // Follow compiler-generated iterator / enumerator state machines (e.g. FamilyByBlood_Internal)
                                if (op == OpCodes.Newobj && typeof(IEnumerator).IsAssignableFrom(calleeDecl))
                                {
                                    if (!EnqueueStateMachineMethods(calleeDecl, depth + 1, maxDepth, visited, queue, out rejectReason))
                                    {
                                        return false;
                                    }
                                }

                                if (!isNullPredicateDirectRelationScan &&
                                    !isAuditedInlineStatDelegateHelper &&
                                    !isAuditedInlineListAnyHelper &&
                                    !IsAuditedSafeBoundary(callee))
                                {
                                    bool calleeNonVirtual = op == OpCodes.Call;
                                    if (visited.Add((callee, calleeNonVirtual)))
                                    {
                                        if (depth >= maxDepth)
                                        {
                                            rejectReason = $"MaxDepthExceeded:{calleeDecl.Name}.{callee.Name}";
                                            return false;
                                        }
                                        queue.Enqueue((callee, depth + 1, calleeNonVirtual));
                                    }
                                }
                            }
                            else if (calleeDecl != null && calleeDecl.Assembly != RimTurboAsm && IsModdedAssembly(calleeDecl.Assembly))
                            {
                                rejectReason = $"ModdedCallee:{calleeDecl.Name}.{callee.Name}";
                                return false;
                            }
                            else if (calleeDecl != null && calleeDecl.Assembly != VanillaAsm && calleeDecl.Assembly != RimTurboAsm)
                            {
                                // Block BCL higher-order methods (List<T>.Find, Array.Find, Enumerable.Where/Any, etc.)
                                // when invoked with an unaudited Delegate parameter/field!
                                ParameterInfo[] cParams = callee.GetParameters();
                                for (int cp = 0; cp < cParams.Length; cp++)
                                {
                                    Type pt = cParams[cp].ParameterType;
                                    if (typeof(Delegate).IsAssignableFrom(pt) &&
                                        (methodHasDelegateParam || sawNonCacheDelegateSource || !sawLdftnInMethod))
                                    {
                                        rejectReason = $"UnauditedBclDelegateCall:{calleeDecl.Name}.{callee.Name}";
                                        return false;
                                    }
                                }
                            }
                            break;
                        }

                        case OperandType.InlineType:
                        {
                            if (offset + 4 > len)
                            {
                                rejectReason = "TruncatedType";
                                return false;
                            }
                            int token = BitConverter.ToInt32(il, offset);
                            offset += 4;

                            Type resolvedType = module.ResolveType(token, typeGenArgs, methodGenArgs);
                            if (resolvedType != null && IsForbiddenType(resolvedType, out rejectReason))
                            {
                                return false;
                            }
                            break;
                        }

                        case OperandType.InlineTok:
                        {
                            if (offset + 4 > len)
                            {
                                rejectReason = "TruncatedTok";
                                return false;
                            }
                            int token = BitConverter.ToInt32(il, offset);
                            offset += 4;

                            MemberInfo member = module.ResolveMember(token, typeGenArgs, methodGenArgs);
                            if (member is Type mt && IsForbiddenType(mt, out rejectReason))
                            {
                                return false;
                            }
                            if (member != null && IsForbiddenType(member.DeclaringType, out rejectReason))
                            {
                                return false;
                            }
                            break;
                        }

                        default:
                            rejectReason = $"UnknownOperand:{op.Name}";
                            return false;
                    }

                    prevOp = op;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            rejectReason = $"AuditException:{ex.GetType().Name}";
            return false;
        }
    }

    private static void PreScanMethodDelegateSources(
        byte[] il,
        Module module,
        Type decl,
        Type[] typeGenArgs,
        Type[] methodGenArgs,
        bool allowAuditedClosureInvokeHere,
        out bool sawLdftn,
        out bool sawNonCacheDelegateSource,
        out bool sawForeignDelegateSource)
    {
        sawLdftn = false;
        sawNonCacheDelegateSource = false;
        sawForeignDelegateSource = false;
        int off = 0;
        int len = il.Length;
        while (off < len)
        {
            byte b = il[off++];
            OpCode op;
            if (b == 0xFE)
            {
                if (off >= len) return;
                op = TwoByteOpCodes[il[off++]];
            }
            else
            {
                op = SingleByteOpCodes[b];
            }
            if (op == OpCodes.Ldelem_Ref)
            {
                // Conservative: keep tracking via field/method/array loads if array of delegates is ever accessed
            }
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: off += 1; break;
                case OperandType.InlineVar: off += 2; break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.ShortInlineR:
                case OperandType.InlineType:
                case OperandType.InlineTok: off += 4; break;
                case OperandType.InlineI8:
                case OperandType.InlineR: off += 8; break;
                case OperandType.InlineSwitch:
                    if (off + 4 > len) return;
                    off += 4 + (BitConverter.ToInt32(il, off) * 4);
                    break;
                case OperandType.InlineField:
                {
                    if (off + 4 > len) return;
                    int tok = BitConverter.ToInt32(il, off); off += 4;
                    FieldInfo fi = module.ResolveField(tok, typeGenArgs, methodGenArgs);
                    if (fi != null && (op == OpCodes.Ldfld || op == OpCodes.Ldsfld))
                    {
                        if (typeof(Delegate).IsAssignableFrom(fi.FieldType) && !IsCompilerLambdaCacheField(fi))
                        {
                            sawNonCacheDelegateSource = true;
                            bool isRootClosureDelField = allowAuditedClosureInvokeHere && !fi.IsStatic && op == OpCodes.Ldfld && fi.DeclaringType == decl;
                            if (!isRootClosureDelField) sawForeignDelegateSource = true;
                        }
                        else if (fi.FieldType.IsArray && typeof(Delegate).IsAssignableFrom(fi.FieldType.GetElementType()))
                        {
                            sawNonCacheDelegateSource = true;
                            sawForeignDelegateSource = true;
                        }
                    }
                    break;
                }
                case OperandType.InlineMethod:
                {
                    if (off + 4 > len) return;
                    int tok = BitConverter.ToInt32(il, off); off += 4;
                    if (op == OpCodes.Ldftn)
                    {
                        sawLdftn = true;
                    }
                    else if (op == OpCodes.Ldvirtftn)
                    {
                        sawNonCacheDelegateSource = true;
                        sawForeignDelegateSource = true;
                    }
                    else
                    {
                        MethodBase callee = module.ResolveMethod(tok, typeGenArgs, methodGenArgs);
                        if (callee is MethodInfo miRet &&
                            (typeof(Delegate).IsAssignableFrom(miRet.ReturnType) ||
                             (miRet.ReturnType.IsArray && typeof(Delegate).IsAssignableFrom(miRet.ReturnType.GetElementType()))))
                        {
                            sawNonCacheDelegateSource = true;
                            sawForeignDelegateSource = true;
                        }
                    }
                    break;
                }
                default: return;
            }
        }
    }

    private static bool EnqueueStateMachineMethods(
        Type stateMachineType,
        int nextDepth,
        int maxDepth,
        HashSet<(MethodBase method, bool nonVirtual)> visited,
        Queue<(MethodBase method, int depth, bool nonVirtual)> queue,
        out string rejectReason)
    {
        rejectReason = null;
        MethodInfo[] methods = stateMachineType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            if (m.Name == "MoveNext" ||
                m.Name.EndsWith(".Dispose", StringComparison.Ordinal) ||
                m.Name == "Dispose" ||
                m.Name.Contains("Finally", StringComparison.Ordinal))
            {
                if (visited.Add((m, false)))
                {
                    if (nextDepth > maxDepth)
                    {
                        rejectReason = $"MaxDepthExceeded:{stateMachineType.Name}.{m.Name}";
                        return false;
                    }
                    queue.Enqueue((m, nextDepth, false));
                }
            }
        }
        return true;
    }

    private static bool IsVerifiedTrivialHolderGetter(Type decl, string methodName)
    {
        if (decl == typeof(IJobEndable) && methodName == nameof(IJobEndable.GetActor))
        {
            return EvaluateHolderGroup(GroupJobEndableGetActor);
        }
        if (decl == typeof(IBuildableDriver) && methodName == nameof(IBuildableDriver.TryGetBuildableRect))
        {
            return EvaluateHolderGroup(GroupBuildableDriverRect);
        }
        if (decl == typeof(Precept_Role) && methodName == nameof(Precept_Role.IsAssigned))
        {
            return EvaluateHolderGroup(GroupPreceptRoleIsAssigned);
        }
        if (decl == typeof(IBillGiver) && methodName == nameof(IBillGiver.CurrentlyUsableForBills))
        {
            return EvaluateHolderGroup(GroupBillGiverUsable);
        }
        if ((decl == typeof(IThingHolder) && methodName == "get_ParentHolder") ||
            (decl == typeof(ThingOwner) && (methodName == "get_Count" || methodName == "GetAt")) ||
            (decl == typeof(IThingHolderWithDrawnPawn) && methodName == "get_HeldPawnPosture"))
        {
            return EvaluateHolderGroup(GroupTrivialHolders);
        }
        return false;
    }

    private static int GetHolderGroupState(int groupIndex) => groupIndex switch
    {
        GroupTrivialHolders => _trivialHolderGettersState,
        GroupJobEndableGetActor => _jobEndableGetActorState,
        GroupBuildableDriverRect => _buildableDriverRectState,
        GroupPreceptRoleIsAssigned => _preceptRoleIsAssignedState,
        GroupBillGiverUsable => _billGiverUsableState,
        _ => -1
    };

    private static void SetHolderGroupState(int groupIndex, int state)
    {
        switch (groupIndex)
        {
            case GroupTrivialHolders: _trivialHolderGettersState = state; break;
            case GroupJobEndableGetActor: _jobEndableGetActorState = state; break;
            case GroupBuildableDriverRect: _buildableDriverRectState = state; break;
            case GroupPreceptRoleIsAssigned: _preceptRoleIsAssignedState = state; break;
            case GroupBillGiverUsable: _billGiverUsableState = state; break;
        }
    }

    private static bool RunHolderGroupVerification(int groupIndex) => groupIndex switch
    {
        GroupTrivialHolders => VerifyAllLoadedTrivialHolderGetters(),
        GroupJobEndableGetActor => VerifyAllLoadedInterfaceMethodImpls(typeof(IJobEndable), nameof(IJobEndable.GetActor)),
        GroupBuildableDriverRect => VerifyAllLoadedInterfaceMethodImpls(typeof(IBuildableDriver), nameof(IBuildableDriver.TryGetBuildableRect)),
        GroupPreceptRoleIsAssigned => VerifyAllLoadedPreceptRoleIsAssignedImpls(),
        GroupBillGiverUsable => VerifyAllLoadedInterfaceMethodImpls(typeof(IBillGiver), nameof(IBillGiver.CurrentlyUsableForBills)),
        _ => false
    };

    /// <summary>
    /// Cycle-safe co-inductive verifier for polymorphic holder/interface method groups.
    /// Prevents mutual recursion (VerifyAllLoaded* -> VerifySingleHolderGetterImpl -> AnalyzeMethodGraph -> IsVerifiedTrivialHolderGetter)
    /// when a vanilla or modded getter transitively calls back into an interface/abstract getter currently under audit.
    /// Never publishes a global +1 verdict if verification relied on an outer still-unproven group hypothesis.
    /// </summary>
    private static bool EvaluateHolderGroup(int groupIndex)
    {
        int fastState = GetHolderGroupState(groupIndex);
        if (fastState != 0) return fastState > 0;

        lock (HolderVerificationLock)
        {
            int state = GetHolderGroupState(groupIndex);
            if (state != 0) return state > 0;

            int bit = 1 << groupIndex;
            if ((_activeVerificationMask & bit) != 0)
            {
                _currentHypothesesUsed |= bit;
                return true;
            }

            if ((_provisionalTrueMask & bit) != 0 &&
                (ProvisionalDeps[groupIndex] & _activeVerificationMask) == ProvisionalDeps[groupIndex])
            {
                _currentHypothesesUsed |= ProvisionalDeps[groupIndex];
                return true;
            }

            bool isTopLevel = _activeVerificationMask == 0;
            if (isTopLevel)
            {
                _provisionalTrueMask = 0;
                Array.Clear(ProvisionalDeps, 0, HolderGroupCount);
            }

            int savedParentHypotheses = _currentHypothesesUsed;
            _currentHypothesesUsed = 0;
            _activeVerificationMask |= bit;

            bool ok = false;
            int outerDeps = 0;
            try
            {
                ok = RunHolderGroupVerification(groupIndex);
                outerDeps = _currentHypothesesUsed & ~bit;
            }
            finally
            {
                _activeVerificationMask &= ~bit;
                for (int k = 0; k < HolderGroupCount; k++)
                {
                    if ((ProvisionalDeps[k] & bit) != 0)
                    {
                        _provisionalTrueMask &= ~(1 << k);
                        ProvisionalDeps[k] = 0;
                    }
                }
                _currentHypothesesUsed = savedParentHypotheses | (ok ? outerDeps : 0);
                if (isTopLevel)
                {
                    _provisionalTrueMask = 0;
                    Array.Clear(ProvisionalDeps, 0, HolderGroupCount);
                    _currentHypothesesUsed = 0;
                }
            }

            if (!ok)
            {
                SetHolderGroupState(groupIndex, -1);
                return false;
            }

            if (outerDeps == 0)
            {
                SetHolderGroupState(groupIndex, 1);
                return true;
            }

            _provisionalTrueMask |= bit;
            ProvisionalDeps[groupIndex] = outerDeps;
            return true;
        }
    }

    private static bool VerifyAllLoadedInterfaceMethodImpls(Type iface, string methodName)
    {
        try
        {
            var verifiedImpls = new HashSet<MethodInfo>();
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int ai = 0; ai < asms.Length; ai++)
            {
                Assembly asm = asms[ai];
                if (asm == null || asm == RimTurboAsm) continue;
                bool isVanilla = asm == VanillaAsm;
                if (!isVanilla && !IsModdedAssembly(asm)) continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                if (types == null) continue;

                for (int ti = 0; ti < types.Length; ti++)
                {
                    Type t = types[ti];
                    if (t == null || t.IsAbstract || t.IsInterface) continue;
                    if (iface.IsAssignableFrom(t))
                    {
                        if (!VerifyInterfaceGetterImpl(t, iface, methodName, isVanilla, verifiedImpls)) return false;
                    }
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool VerifyAllLoadedPreceptRoleIsAssignedImpls()
    {
        try
        {
            if (MiPreceptRoleIsAssigned == null || ModCompatibility.HasExternalHarmonyPatch(MiPreceptRoleIsAssigned))
            {
                return false;
            }
            var verifiedImpls = new HashSet<MethodInfo>();
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int ai = 0; ai < asms.Length; ai++)
            {
                Assembly asm = asms[ai];
                if (asm == null || asm == RimTurboAsm) continue;
                bool isVanilla = asm == VanillaAsm;
                if (!isVanilla && !IsModdedAssembly(asm)) continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                if (types == null) continue;

                for (int ti = 0; ti < types.Length; ti++)
                {
                    Type t = types[ti];
                    if (t == null || t.IsAbstract || t.IsInterface) continue;
                    if (typeof(Precept_Role).IsAssignableFrom(t))
                    {
                        if (t.ContainsGenericParameters) return false;
                        MethodInfo m = t.GetMethod(
                            nameof(Precept_Role.IsAssigned),
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                            null,
                            new[] { typeof(Pawn) },
                            null);
                        if (m == null || m.IsAbstract || (!verifiedImpls.Contains(m) && (!VerifySingleHolderGetterImpl(m, isVanilla) || !verifiedImpls.Add(m))))
                        {
                            return false;
                        }
                    }
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool VerifyAllLoadedTrivialHolderGetters()
    {
        try
        {
            var verifiedImpls = new HashSet<MethodInfo>();
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int ai = 0; ai < asms.Length; ai++)
            {
                Assembly asm = asms[ai];
                if (asm == null || asm == RimTurboAsm) continue;
                bool isVanilla = asm == VanillaAsm;
                if (!isVanilla && !IsModdedAssembly(asm)) continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                if (types == null) continue;

                for (int ti = 0; ti < types.Length; ti++)
                {
                    Type t = types[ti];
                    if (t == null || t.IsAbstract || t.IsInterface) continue;

                    if (typeof(ThingOwner).IsAssignableFrom(t))
                    {
                        MethodInfo m = t.GetMethod("get_Count", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (m == null || (!verifiedImpls.Contains(m) && (!VerifySingleHolderGetterImpl(m, isVanilla) || !verifiedImpls.Add(m)))) return false;
                        MethodInfo mGetAt = t.GetMethod("GetAt", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                        if (mGetAt == null || (!verifiedImpls.Contains(mGetAt) && (!VerifySingleHolderGetterImpl(mGetAt, isVanilla) || !verifiedImpls.Add(mGetAt)))) return false;
                    }
                    if (typeof(IThingHolder).IsAssignableFrom(t))
                    {
                        if (!VerifyInterfaceGetterImpl(t, typeof(IThingHolder), "get_ParentHolder", isVanilla, verifiedImpls)) return false;
                    }
                    if (typeof(IThingHolderWithDrawnPawn).IsAssignableFrom(t))
                    {
                        if (!VerifyInterfaceGetterImpl(t, typeof(IThingHolderWithDrawnPawn), "get_HeldPawnPosture", isVanilla, verifiedImpls)) return false;
                    }
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool VerifyInterfaceGetterImpl(Type concreteType, Type iface, string getterName, bool isVanilla, HashSet<MethodInfo> verifiedImpls)
    {
        if (concreteType.ContainsGenericParameters)
        {
            // Type.GetInterfaceMap throws on open generic definitions; inspect matching method implementations directly across the hierarchy (fail-closed if none found).
            bool foundAny = false;
            string dotSuffix = "." + getterName;
            for (Type cur = concreteType; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                MethodInfo[] methods = cur.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    if (m.Name == getterName || m.Name.EndsWith(dotSuffix, StringComparison.Ordinal))
                    {
                        foundAny = true;
                        if (!verifiedImpls.Contains(m))
                        {
                            if (!VerifySingleHolderGetterImpl(m, cur.Assembly == VanillaAsm, 0)) return false;
                            verifiedImpls.Add(m);
                        }
                    }
                }
            }
            return foundAny;
        }
        InterfaceMapping map = concreteType.GetInterfaceMap(iface);
        for (int i = 0; i < map.InterfaceMethods.Length; i++)
        {
            if (map.InterfaceMethods[i].Name == getterName)
            {
                MethodInfo target = map.TargetMethods[i];
                if (target == null) return false;
                if (verifiedImpls.Contains(target)) return true;
                if (!VerifySingleHolderGetterImpl(target, isVanilla, 0)) return false;
                verifiedImpls.Add(target);
                return true;
            }
        }
        return true;
    }

    private static bool VerifySingleHolderGetterImpl(MethodInfo impl, bool isVanillaType, int depth = 0)
    {
        if (impl == null || impl.DeclaringType == null || depth > 3) return false;
        if (ModCompatibility.HasExternalHarmonyPatch(impl)) return false;
        if (impl.DeclaringType.Assembly == VanillaAsm)
        {
            return AnalyzeMethodGraph(impl, 6, allowRootToilClosureDelegateFields: false, out _, concreteSelfType: null);
        }
        // For a modded IThingHolder / ThingOwner override, accept ONLY provably pure read-only field/local/branch getters
        // (including safe forwarding getters such as `=> parent?.ParentHolder` or explicit interface property forwarding).
        MethodBody body = impl.GetMethodBody();
        byte[] il = body?.GetILAsByteArray();
        if (il == null || il.Length == 0 || il.Length > 64) return false;
        Module mod = impl.Module;
        Type[] tArgs = impl.DeclaringType.IsGenericType ? impl.DeclaringType.GetGenericArguments() : Type.EmptyTypes;
        Type[] mArgs = impl.IsGenericMethod ? impl.GetGenericArguments() : Type.EmptyTypes;
        int off = 0;
        bool sawLdflda = false;
        while (off < il.Length)
        {
            byte b = il[off++];
            if (b == 0xFE && off >= il.Length) return false;
            OpCode op = b == 0xFE ? TwoByteOpCodes[il[off++]] : SingleByteOpCodes[b];
            if (op == OpCodes.Ldflda) sawLdflda = true;
            if (op == OpCodes.Stfld || op == OpCodes.Stsfld || op == OpCodes.Ldsflda ||
                op == OpCodes.Newobj || op == OpCodes.Throw || op == OpCodes.Calli ||
                op == OpCodes.Cpobj || op == OpCodes.Cpblk || op == OpCodes.Initblk || op == OpCodes.Localloc ||
                op == OpCodes.Stind_Ref || op == OpCodes.Stind_I || op == OpCodes.Stind_I1 || op == OpCodes.Stind_I2 ||
                op == OpCodes.Stind_I4 || op == OpCodes.Stind_I8 || op == OpCodes.Stind_R4 || op == OpCodes.Stind_R8 ||
                op == OpCodes.Stelem || op == OpCodes.Stelem_Ref || op == OpCodes.Stelem_I || op == OpCodes.Stelem_I1 ||
                op == OpCodes.Stelem_I2 || op == OpCodes.Stelem_I4 || op == OpCodes.Stelem_I8 || op == OpCodes.Stelem_R4 || op == OpCodes.Stelem_R8)
            {
                return false;
            }
            if ((op == OpCodes.Stobj || op == OpCodes.Initobj) &&
                (sawLdflda || impl.Name != nameof(IBuildableDriver.TryGetBuildableRect)))
            {
                return false;
            }
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    if (off + 1 > il.Length) return false;
                    off += 1;
                    break;
                case OperandType.InlineVar:
                    if (off + 2 > il.Length) return false;
                    off += 2;
                    break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.ShortInlineR:
                case OperandType.InlineString:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    if (off + 4 > il.Length) return false;
                    off += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    if (off + 8 > il.Length) return false;
                    off += 8;
                    break;
                case OperandType.InlineField:
                {
                    if (off + 4 > il.Length) return false;
                    int tok = BitConverter.ToInt32(il, off); off += 4;
                    FieldInfo fi = mod.ResolveField(tok, tArgs, mArgs);
                    if (fi == null || fi.IsStatic || IsMutableInstanceScratchField(fi)) return false;
                    break;
                }
                case OperandType.InlineMethod:
                {
                    if (off + 4 > il.Length) return false;
                    int tok = BitConverter.ToInt32(il, off); off += 4;
                    if (op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn) return false;
                    MethodBase callee = mod.ResolveMethod(tok, tArgs, mArgs);
                    if (callee is not MethodInfo calleeMi || calleeMi.DeclaringType == null) return false;
                    if (ModCompatibility.HasExternalHarmonyPatch(calleeMi)) return false;
                    bool okBcl = (calleeMi.DeclaringType == typeof(ThingOwner) && calleeMi.Name == "get_Owner") ||
                                 (calleeMi.DeclaringType.IsGenericType && calleeMi.DeclaringType.GetGenericTypeDefinition() == typeof(List<>) && (calleeMi.Name == "get_Count" || calleeMi.Name == "get_Item"));
                    if (okBcl) break;
                    if (calleeMi.DeclaringType.Assembly == VanillaAsm &&
                        (calleeMi.IsAbstract || calleeMi.DeclaringType.IsInterface) &&
                        IsVerifiedTrivialHolderGetter(calleeMi.DeclaringType, calleeMi.Name))
                    {
                        break;
                    }
                    if (calleeMi.DeclaringType.Assembly == VanillaAsm && !calleeMi.IsAbstract && !calleeMi.DeclaringType.IsInterface)
                    {
                        if (!calleeMi.IsVirtual || calleeMi.IsFinal || op == OpCodes.Call)
                        {
                            if (AnalyzeMethodGraph(calleeMi, 4, allowRootToilClosureDelegateFields: false, out _, concreteSelfType: null)) break;
                        }
                    }
                    else if (IsModdedAssembly(calleeMi.DeclaringType.Assembly) && !calleeMi.IsAbstract && !calleeMi.DeclaringType.IsInterface)
                    {
                        if (!calleeMi.IsVirtual || calleeMi.IsFinal || op == OpCodes.Call)
                        {
                            if (VerifySingleHolderGetterImpl(calleeMi, false, depth + 1)) break;
                        }
                    }
                    return false;
                }
                default: return false;
            }
        }
        return true;
    }

    private static readonly string EngineBaseDir = NormalizeDir(AppContext.BaseDirectory);

    private static string NormalizeDir(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        try
        {
            return System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
    }

    private static bool IsMutableInstanceScratchField(FieldInfo fi)
    {
        Type ft = fi.FieldType;
        if (ft.IsArray) return false;
        string fn = fi.Name;
        if (!(fn.StartsWith("tmp", StringComparison.OrdinalIgnoreCase) ||
              fn.StartsWith("temp", StringComparison.OrdinalIgnoreCase) ||
              fn.StartsWith("working", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        if (ft.IsGenericType)
        {
            Type g = ft.GetGenericTypeDefinition();
            return g == typeof(List<>) ||
                   g == typeof(HashSet<>) ||
                   g == typeof(Dictionary<,>) ||
                   g == typeof(Queue<>) ||
                   g == typeof(Stack<>);
        }
        return typeof(System.Collections.ICollection).IsAssignableFrom(ft);
    }

    private static HashSet<Assembly> GetKnownLoadedModAssemblies()
    {
        HashSet<Assembly> cached = _knownLoadedModAssemblies;
        if (cached != null) return cached;
        var set = new HashSet<Assembly>();
        try
        {
            List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
            if (mods != null)
            {
                for (int i = 0; i < mods.Count; i++)
                {
                    List<Assembly> asms = mods[i]?.assemblies?.loadedAssemblies;
                    if (asms == null) continue;
                    for (int a = 0; a < asms.Count; a++)
                    {
                        Assembly ma = asms[a];
                        if (ma != null && ma != VanillaAsm && ma != RimTurboAsm)
                        {
                            set.Add(ma);
                        }
                    }
                }
            }
            if (mods != null && mods.Count > 0)
            {
                _knownLoadedModAssemblies = set;
            }
        }
        catch
        {
        }
        return set;
    }

    internal static bool IsModdedAssembly(Assembly asm)
    {
        if (asm == null || asm == VanillaAsm || asm == RimTurboAsm) return false;
        if (GetKnownLoadedModAssemblies().Contains(asm)) return true;
        if (!asm.IsDynamic && !string.IsNullOrEmpty(EngineBaseDir))
        {
            try
            {
                string loc = asm.Location;
                if (!string.IsNullOrEmpty(loc))
                {
                    string dir = System.IO.Path.GetDirectoryName(loc);
                    if (!string.IsNullOrEmpty(dir) &&
                        string.Equals(NormalizeDir(dir), EngineBaseDir, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }
            catch
            {
            }
        }
        string name = asm.GetName().Name ?? "";
        if (name == "System" ||
            name.StartsWith("System.", StringComparison.Ordinal) ||
            name == "mscorlib" ||
            name == "netstandard" ||
            name.StartsWith("Microsoft.", StringComparison.Ordinal) ||
            name == "UnityEngine" ||
            name.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
            name.StartsWith("Unity.", StringComparison.Ordinal) ||
            name == "UnityStubs" ||
            name == "Waylith" ||
            name.StartsWith("Waylith.", StringComparison.Ordinal) ||
            name.StartsWith("Brutal.", StringComparison.Ordinal) ||
            name.StartsWith("Mono.", StringComparison.Ordinal) ||
            name.StartsWith("MonoMod.", StringComparison.Ordinal) ||
            name == "0Harmony")
        {
            return false;
        }
        return true;
    }

    private static bool IsAuditedSafeBoundary(MethodBase method)
    {
        Type decl = method.DeclaringType;
        if (decl == null) return false;

        // Vanilla thread-safe logging, lock-synchronized reflection caches, idempotent singleton Find.Anomaly, & per-thread profiler
        if (decl == typeof(Log) || decl == typeof(DeepProfiler)) return true;
        if (decl == typeof(GenTypes) && method.Name == nameof(GenTypes.IsSealedWithCache)) return true;
        if (decl == typeof(Find) && method.Name == "get_Anomaly") return true;

        // FastStatCache handles all thread-safe L1/L2 caching, locking, and DeferToMainThreadSignal for StatWorker.GetValue / GetValueAbstract
        // (workers read warm L1/L2 hits lock-free and defer on miss when inner StatWorker patches like VEF exist; yield entry if outer GetStatValue/GetValue is patched!).
        if ((decl == typeof(StatExtension) && method.Name.StartsWith("GetStatValue", StringComparison.Ordinal)) ||
            (decl == typeof(StatWorker) && (method.Name == nameof(StatWorker.GetValue) || method.Name == nameof(StatWorker.GetValueAbstract))))
        {
            return !FastStatCache.HasExternalOuterStatPatch && !ModCompatibility.HasExternalHarmonyPatch(method);
        }
        // FastPawnTickPatches caches ComfortableTemperatureRange safely (yield to Main Thread if outer StatWorker or ComfortableTemperatureRange is externally Harmony-patched!).
        if (decl == typeof(GenTemperature) && method.Name == nameof(GenTemperature.ComfortableTemperatureRange) &&
            !FastStatCache.HasExternalOuterStatPatch &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        // TryRebuildDirtyRegionsPrefix defers cleanly if dirty; read-only when clean (yield if externally patched!).
        if (decl == typeof(RegionAndRoomUpdater) && method.Name == nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms) &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        // PawnCapacitiesHandler.GetLevel is synchronized under Monitor(instance) in FastStatCache during InParallelPhase (yield if externally patched!).
        if (decl == typeof(PawnCapacitiesHandler) && method.Name == nameof(PawnCapacitiesHandler.GetLevel) &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        // FastReservationCache guards ONLY the specific patched read/defer ReservationManager entry points during InParallelPhase (yield if externally patched!).
        if (decl == typeof(ReservationManager) &&
            (method.Name == nameof(ReservationManager.IsReserved) ||
             method.Name == nameof(ReservationManager.FirstRespectedReserver) ||
             method.Name == nameof(ReservationManager.TryGetReserver) ||
             (method.Name == nameof(ReservationManager.ReservedBy) && method.GetParameters().Length == 3) ||
             method.Name == nameof(ReservationManager.CanReserve) ||
             method.Name == nameof(ReservationManager.Reserve) ||
             method.Name == nameof(ReservationManager.Release) ||
             method.Name == nameof(ReservationManager.ReleaseClaimedBy) ||
             method.Name == nameof(ReservationManager.ReleaseAllForTarget) ||
             method.Name == nameof(ReservationManager.ReleaseAllClaimedBy)) &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        // FastModdedLookupsPatches guards Pawn_GeneTracker.GenesListForReading, Job.GetCachedDriver, Pawn.GetDisabledWorkTypes,
        // SkillRecord (TotallyDisabled, PermanentlyDisabled, Aptitude), VerbTracker (AllVerbs, PrimaryVerb),
        // CompEquippableAbility.AbilityForReading, and Precept_Weapon.GetDispositionForWeapon with Priority.First
        // DeferToMainThreadSignal prefixes on cache miss; on cache hit they are pure read-only returns (yield if externally patched!).
        if (((decl == typeof(Pawn_GeneTracker) && method.Name == "get_GenesListForReading") ||
             (decl == typeof(Job) && method.Name == nameof(Job.GetCachedDriver) &&
              MiJobMakeDriver != null && !ModCompatibility.HasExternalHarmonyPatch(MiJobMakeDriver)) ||
             (decl == typeof(Pawn) && (method.Name == nameof(Pawn.GetDisabledWorkTypes) || method.Name == nameof(Pawn.CurrentlyUsableForBills))) ||
             (decl == typeof(Corpse) && method.Name == nameof(Corpse.CurrentlyUsableForBills)) ||
             (decl == typeof(ResearchManager) && method.Name == "get_CurrentAnomalyKnowledgeProjects") ||
             (decl == typeof(SkillRecord) && method.Name == "get_Aptitude") ||
             (decl == typeof(SkillRecord) && method.Name == "get_PermanentlyDisabled" &&
              MiSkillCalcPermanentlyDisabled != null && !ModCompatibility.HasExternalHarmonyPatch(MiSkillCalcPermanentlyDisabled)) ||
             (decl == typeof(VerbTracker) && method.Name == "get_AllVerbs" &&
              MiVerbTrackerInitVerbsFromZero != null && !ModCompatibility.HasExternalHarmonyPatch(MiVerbTrackerInitVerbsFromZero)) ||
             (decl == typeof(CompEquippableAbility) && method.Name == "get_AbilityForReading")) &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        if (((decl == typeof(VacuumUtility) && method.Name == nameof(VacuumUtility.GetVacuum)) ||
             (decl == typeof(CompRefuelable) && method.Name == "get_HasFuel")) &&
            !FastModdedLookupsPatches.HasExternalGetVacuumPatch &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        if (decl == typeof(ResearchProjectDef) && method.Name == nameof(ResearchProjectDef.CanBeResearchedAt) &&
            !FastModdedLookupsPatches.HasExternalCanBeResearchedAtPatch &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        if (decl == typeof(StoreUtility) && method.Name == nameof(StoreUtility.IsValidStorageFor) &&
            !FastModdedLookupsPatches.HasExternalIsValidStorageForPatch &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        if (decl == typeof(SkillRecord) && method.Name == "get_TotallyDisabled" &&
            !ModCompatibility.HasExternalHarmonyPatch(method) &&
            (MiSkillPermanentlyDisabled == null || !ModCompatibility.HasExternalHarmonyPatch(MiSkillPermanentlyDisabled)) &&
            MiSkillCalcTotallyDisabled != null && !ModCompatibility.HasExternalHarmonyPatch(MiSkillCalcTotallyDisabled) &&
            MiSkillCalcPermanentlyDisabled != null && !ModCompatibility.HasExternalHarmonyPatch(MiSkillCalcPermanentlyDisabled))
        {
            return true;
        }
        if (decl == typeof(VerbTracker) && method.Name == "get_PrimaryVerb" &&
            !ModCompatibility.HasExternalHarmonyPatch(method) &&
            MiVerbTrackerAllVerbs != null &&
            !ModCompatibility.HasExternalHarmonyPatch(MiVerbTrackerAllVerbs) &&
            MiVerbTrackerInitVerbsFromZero != null &&
            !ModCompatibility.HasExternalHarmonyPatch(MiVerbTrackerInitVerbsFromZero))
        {
            return true;
        }
        if (decl == typeof(Precept_Weapon) && method.Name == nameof(Precept_Weapon.GetDispositionForWeapon) &&
            !ModCompatibility.HasExternalHarmonyPatch(method) &&
            MiPreceptNobleWeapons != null &&
            !ModCompatibility.HasExternalHarmonyPatch(MiPreceptNobleWeapons) &&
            MiPreceptDespisedWeapons != null &&
            !ModCompatibility.HasExternalHarmonyPatch(MiPreceptDespisedWeapons))
        {
            return true;
        }
        // Cold-path guards: Priority.First DeferToMainIfInParallelPhasePrefix guarantees these never execute on worker threads (yield if externally patched)!
        if (((decl == typeof(Pawn_AgeTracker) && method.Name == "RecalculateLifeStageIndex") ||
             (decl == typeof(GravshipUtility) && method.Name == nameof(GravshipUtility.GetPlayerGravEngine_NewTemp)) ||
             (decl == typeof(CaravanExitMapUtility) && method.Name == nameof(CaravanExitMapUtility.CanExitMapAndJoinOrCreateCaravanNow)) ||
             (decl == typeof(ConfiguredTicksAbsAtGameStartCache) && method.Name == nameof(ConfiguredTicksAbsAtGameStartCache.Cache))) &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        if (decl == typeof(BodyDef) &&
            (method.Name == nameof(BodyDef.GetPartsWithTag) || method.Name == nameof(BodyDef.GetPartsWithDef)) &&
            _bodyDefPartTablesPrewarmed &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        // TileTemperaturesComp.GetOutdoorTemp / GetSeasonalTemp are pre-warmed per active Map on Main Thread before InParallelPhase,
        // and RetrieveCachedData is guarded by Priority.First TileTempRetrieveCachedDataWorkerGuardPrefix on cache miss (yield if externally patched!).
        if (decl == typeof(TileTemperaturesComp) &&
            (method.Name == nameof(TileTemperaturesComp.GetOutdoorTemp) || method.Name == nameof(TileTemperaturesComp.GetSeasonalTemp)) &&
            MiTileTempRetrieveCachedData != null &&
            !ModCompatibility.HasExternalHarmonyPatch(method) &&
            !ModCompatibility.HasExternalHarmonyPatch(MiTileTempRetrieveCachedData))
        {
            return true;
        }
        // Room/District/Region cell-count & open-roof/vacuum getters are protected by Priority.First worker-deferral prefixes when uncached,
        // and pure read-only integer reads when cached (yield to Main Thread if externally Harmony-patched!).
        if (((decl == typeof(Room) && (method.Name == "get_CellCount" || method.Name == "get_OpenRoofCount" || method.Name == "ExposedCountStopAt")) ||
             (decl == typeof(District) && (method.Name == "get_CellCount" || method.Name == nameof(District.OpenRoofCountStopAt) || method.Name == nameof(District.ExposedVacuumCount))) ||
             (decl == typeof(Region) && method.Name == "get_CellCount")) &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }

        // FastWorkAndSearchPatches guards Reachability.CanReach (lock-free cache hit or DeferToMainThreadSignal) and CanReachMapEdge (Priority.First defer), yielding if externally patched!
        if (decl == typeof(Reachability) &&
            (method.Name == nameof(Reachability.CanReach) || method.Name == nameof(Reachability.CanReachMapEdge)) &&
            !ModCompatibility.HasExternalHarmonyPatch(method))
        {
            return true;
        }
        // FastWorkAndSearchPatches provides [ThreadStatic] GenAdjFast lists during InParallelPhase (and defers if externally patched)!
        if (decl == typeof(GenAdjFast) && !FastWorkAndSearchPatches.HasExternalGenAdjFastPatch) return true;
        // PlantUtility.CanEverPlantAt(5-arg bool) always passes writeNoReason: true so every .Translate()/.Formatted() branch is dead;
        // pure read-only terrain/fertility/pollution/thing/edifice checks (yield to Main Thread if externally Harmony-patched!).
        if (method == MiCanEverPlantAtBool &&
            !ModCompatibility.HasExternalHarmonyPatch(MiCanEverPlantAtBool) &&
            !ModCompatibility.HasExternalHarmonyPatch(MiCanEverPlantAtReport))
        {
            return true;
        }
        // TrainableUtility.GetNextHighestTrainability lazily initializes cachedTrainabilityDefs once and never mutates it afterwards;
        // safe read-only once pre-warmed on Main Thread via EnsureReadOnlyVanillaTablesPrewarmed() (yields if externally patched!).
        if (method == MiGetNextHighestTrainability &&
            _trainableDefsPrewarmed &&
            !ModCompatibility.HasExternalHarmonyPatch(MiGetNextHighestTrainability))
        {
            return true;
        }

        return false;
    }

    private static bool IsForbiddenType(Type type, out string reason)
    {
        reason = null;
        if (type == null) return false;

        Type open = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        Type root = open;
        while (root.DeclaringType != null) root = root.DeclaringType;
        if (root.IsGenericType) root = root.GetGenericTypeDefinition();

        // 1. Non-thread-safe static pools (exact root cause of SimplePool<List<Pawn>> corruption!)
        if (root == typeof(SimplePool<>) ||
            root == typeof(FullPool<>) ||
            root == typeof(SimpleLinearPool<>) ||
            root == typeof(JobMaker) ||
            root == typeof(ToilMaker))
        {
            reason = $"NonThreadSafePool:{root.Name}";
            return true;
        }

        // 2. Relations & Social helpers (use SimplePool<List<Pawn>>, static tmpSocialThoughts, non-concurrent caches),
        //    plus cross-pawn StatPart_OverseerStatOffset (reads overseer pawn stats -> cross-worker race on overseer!).
        if (root == typeof(LovePartnerRelationUtility) ||
            root == typeof(SocialInteractionUtility) ||
            root == typeof(PawnRelationUtility) ||
            root == typeof(PawnRelationWorker) ||
            root == typeof(StatPart_OverseerStatOffset))
        {
            reason = $"RelationsOrCrossPawn:{root.Name}";
            return true;
        }

        // 3. Non-thread-safe spatial traversers, room stat builders, wealth/expectation recount, quests, tales, history
        if (root == typeof(RegionTraverser) ||
            root == typeof(FloodFiller) ||
            root == typeof(GenClosest) ||
            root == typeof(RoomStatWorker) ||
            typeof(RoomStatWorker).IsAssignableFrom(root) ||
            root == typeof(WealthWatcher) ||
            root == typeof(ExpectationsUtility) ||
            root == typeof(QuestUtility) ||
            root == typeof(QuestManager) ||
            root == typeof(TaleManager) ||
            root == typeof(HistoryEvent) ||
            root == typeof(HistoryEventsManager) ||
            root == typeof(WorldPawns) ||
            root == typeof(ItemAvailability))
        {
            reason = $"NonThreadSafeSubsystem:{root.Name}";
            return true;
        }

        return false;
    }

    private static bool IsForbiddenMethod(MethodBase method, out string reason)
    {
        reason = null;
        if (method == null) return false;
        Type decl = method.DeclaringType;
        if (decl == null) return false;

        if (IsForbiddenType(decl, out reason))
        {
            return true;
        }

        // Verse.Rand uses non-thread-safe static seed/iterations/stateStack (except pure Rand.ValueAsync!)
        if (decl == typeof(Rand) && method != MiRandValueAsync)
        {
            reason = $"StatefulRand:{method.Name}";
            return true;
        }

        // Unaudited arbitrary Delegate / Func<> / Action invocations (e.g. Toil.activeSkill?.Invoke() in ThoughtWorker_PassionateWork)
        if (typeof(Delegate).IsAssignableFrom(decl) && method.Name == "Invoke")
        {
            reason = $"UnauditedDelegateInvoke:{decl.Name}.{method.Name}";
            return true;
        }

        // Room mutators / RoomStatWorker entry points / tmpRegions / Role lazy-init / uniqueContainedThings scratch buffers
        if (decl == typeof(Room) &&
            (method.Name == nameof(Room.GetStat) ||
             method.Name == "UpdateRoomStatsAndRole" ||
             method.Name == "get_ContainedAndAdjacentThings" ||
             method.Name == nameof(Room.ThingCount) ||
             method.Name == nameof(Room.ContainedThings) ||
             method.Name == nameof(Room.ContainsThing) ||
             method.Name == nameof(Room.ContainedThingsList) ||
             method.Name == "get_ContainedBeds" ||
             method.Name == "get_Regions" ||
             method.Name == "get_ExtentsClose" ||
             method.Name == "get_Role"))
        {
            reason = $"RoomStatOrMutatorAccess:{method.Name}";
            return true;
        }
        if (decl == typeof(District) && method.Name == "get_Neighbors")
        {
            reason = "DistrictUniqueNeighborsScratchRace";
            return true;
        }
        if (decl == typeof(Region) && method.Name == nameof(Region.DangerFor))
        {
            reason = "RegionDangerCacheRace";
            return true;
        }

        // Non-thread-safe instance lazy caches / scratch buffers (TraitSet.tmpTraits, Pawn_GeneTracker, Ideo lazy lists/dicts)
        if (decl == typeof(TraitSet) && method.Name == "get_TraitsSorted")
        {
            reason = "TraitSetTmpTraitsRace";
            return true;
        }
        if (decl == typeof(HediffSet) &&
            (method.Name == nameof(HediffSet.FactorForDamage) ||
             method.Name == nameof(HediffSet.GetCoverageOfNotMissingNaturalParts) ||
             method.Name == nameof(HediffSet.GetMissingPartsCommonAncestors)))
        {
            reason = $"HediffSetScratchOrLazyCacheRace:{method.Name}";
            return true;
        }
        if (decl == typeof(BodyDef) &&
            (method.Name == nameof(BodyDef.GetPartsWithTag) || method.Name == nameof(BodyDef.GetPartsWithDef)) &&
            (!_bodyDefPartTablesPrewarmed || ModCompatibility.HasExternalHarmonyPatch(method)))
        {
            reason = $"BodyDefColdOrPatched:{method.Name}";
            return true;
        }
        if (decl == typeof(Pawn_GeneTracker) &&
            (method.Name == "get_CustomXenotype" ||
             method.Name == "get_TattoosVisible" ||
             method.Name == "get_WaterCellCost" ||
             method.Name == nameof(Pawn_GeneTracker.FactorForDamage) ||
             method.Name == nameof(Pawn_GeneTracker.AddictionChanceFactor)))
        {
            reason = $"GeneTrackerLazyCacheRace:{method.Name}";
            return true;
        }
        // Polymorphic virtual roots with unsafe vanilla/modded overrides & unsynchronized shared lazy caches
        if ((decl == typeof(Thing) && (method.Name == "get_Suspended" || method.Name == nameof(Thing.ClaimableBy))) ||
            (decl == typeof(Entity) && method.Name == "get_LabelShort") ||
            (decl == typeof(Hediff) && method.Name == "get_LabelBase") ||
            (decl == typeof(MapPortal) && method.Name == "IsEnterable") ||
            (decl == typeof(Ability) && method.Name == nameof(Ability.CanApplyOn)) ||
            (decl == typeof(CompAbilityEffect) && method.Name == nameof(CompAbilityEffect.CanApplyOn)) ||
            (decl == typeof(CompFacility) && method.Name == "get_CanBeActive") ||
            (decl == typeof(Precept_Weapon) && (method.Name == "get_NobleWeapons" || method.Name == "get_DespisedWeapons")) ||
            (decl == typeof(ResearchManager) && method.Name == "EnsureKnowledgeProjectsInitialized") ||
            (decl == typeof(Job) && (method.Name == nameof(Job.GetTargetQueue) || method.Name == nameof(Job.MakeDriver))) ||
            decl.Name == "CachedTileTemperatureData")
        {
            reason = $"PolymorphicOrSharedLazyCache:{decl.Name}.{method.Name}";
            return true;
        }
        if (decl == typeof(Ideo) &&
            (method.Name == "get_PreferredXenotypes" ||
             method.Name == "get_PreferredCustomXenotypes" ||
             method.Name == "get_VeneratedAnimals" ||
             method.Name == "get_RequiredScars" ||
             method.Name == "get_ObligationsActive"))
        {
            reason = $"IdeoLazyCacheRace:{method.Name}";
            return true;
        }
        if (decl == typeof(IdeoStyleTracker) && method.Name == nameof(IdeoStyleTracker.StyleForThingDef))
        {
            reason = "IdeoStyleTrackerDictMutation";
            return true;
        }

        // Pawn_RelationsTracker graph traversals (SimplePool<List<Pawn>>), social opinion (tmpSocialThoughts + cachedSocialThoughts), and mutators
        if (decl == typeof(Pawn_RelationsTracker) &&
            (method.Name == "get_FamilyByBlood" ||
             method.Name == "get_FamilyByBlood_Internal" ||
             method.Name == "get_PotentiallyRelatedPawns" ||
             method.Name == "get_RelatedPawns" ||
             method.Name == nameof(Pawn_RelationsTracker.OpinionOf) ||
             method.Name == nameof(Pawn_RelationsTracker.OpinionExplanation) ||
             method.Name == nameof(Pawn_RelationsTracker.SecondaryRomanceChanceFactor) ||
             method.Name == nameof(Pawn_RelationsTracker.CompatibilityWith) ||
             method.Name.StartsWith("Add", StringComparison.Ordinal) ||
             method.Name.StartsWith("Remove", StringComparison.Ordinal) ||
             method.Name.StartsWith("Notify_", StringComparison.Ordinal)))
        {
            reason = $"RelationsUnsafe:{method.Name}";
            return true;
        }

        // Social thought recalculation mutates cachedSocialThoughts & can invoke ThoughtWorker_Incestuous -> SimplePool!
        if (decl == typeof(SituationalThoughtHandler) &&
            (method.Name == nameof(SituationalThoughtHandler.AppendSocialThoughts) ||
             method.Name == "CheckRecalculateSocialThoughts"))
        {
            reason = $"SocialThoughts:{method.Name}";
            return true;
        }

        // GenList.ClearAndPoolValueLists returns to SimplePool<List<V>>
        if (decl == typeof(GenList) && method.Name == nameof(GenList.ClearAndPoolValueLists))
        {
            reason = "GenListSimplePool";
            return true;
        }

        // GenCollection.TakeRandom uses SimplePool<List<T>>
        if (decl == typeof(GenCollection) && method.Name == "TakeRandom")
        {
            reason = "GenCollectionSimplePool";
            return true;
        }

        return false;
    }

    private static bool IsThreadStatic(FieldInfo fi) =>
        fi.GetCustomAttribute<ThreadStaticAttribute>() != null;

    private static bool IsCompilerLambdaCacheField(FieldInfo fi) =>
        fi != null &&
        fi.DeclaringType != null &&
        fi.DeclaringType.Name == "<>c" &&
        fi.Name.StartsWith("<>9__", StringComparison.Ordinal) &&
        typeof(Delegate).IsAssignableFrom(fi.FieldType);

    private static bool IsMutableStaticCollectionField(FieldInfo fi)
    {
        if (fi == null || !fi.IsStatic || fi.IsLiteral || IsThreadStatic(fi)) return false;

        Type decl = fi.DeclaringType;
        if (decl != null)
        {
            if (decl.Assembly == RimTurboAsm) return false;
            if (decl.IsGenericType && decl.GetGenericTypeDefinition() == typeof(DefDatabase<>)) return false;
        }

        Type ft = fi.FieldType;
        if (ft.Namespace == "System.Collections.Concurrent") return false;

        bool isMutableCollectionType = false;
        if (ft.IsGenericType)
        {
            Type g = ft.GetGenericTypeDefinition();
            if (g == typeof(List<>) ||
                g == typeof(HashSet<>) ||
                g == typeof(Dictionary<,>) ||
                g == typeof(Queue<>) ||
                g == typeof(Stack<>))
            {
                isMutableCollectionType = true;
            }
        }
        else if (typeof(ICollection).IsAssignableFrom(ft) && !ft.IsArray)
        {
            isMutableCollectionType = true;
        }

        if (!isMutableCollectionType) return false;

        // Read-only startup-initialized Def tables (e.g. ThoughtUtility.situationalNonSocialThoughtDefs) are safe to read;
        // scratch lists (tmp*, temp*, free*, pool*, working*, counted*, state*) are ALWAYS rejected!
        string name = fi.Name;
        if (name.StartsWith("tmp", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("temp", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("free", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("pool", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("working", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("counted", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("state", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((fi.IsInitOnly && fi.Name.StartsWith("Empty", StringComparison.Ordinal)) ||
            (decl == typeof(ThingDef) && fi.Name == "EmptyVerbPropertiesList") ||
            (decl == typeof(ThoughtWorker_Precept_ResettledRecently) && fi.IsInitOnly && fi.Name == "Levels"))
        {
            // Immutable empty sentinel lists (ThingWithComps.EmptyCompsList, ThingGrid.EmptyThingList, ThingDef.EmptyVerbPropertiesList)
            // and immutable static readonly ThoughtWorker_Precept_ResettledRecently.Levels tuple table
            return false;
        }

        if (fi.IsInitOnly && ft.IsGenericType)
        {
            Type[] args = ft.GetGenericArguments();
            if (args.Length >= 1 && typeof(Def).IsAssignableFrom(args[0]))
            {
                return false;
            }
        }

        return true;
    }
}

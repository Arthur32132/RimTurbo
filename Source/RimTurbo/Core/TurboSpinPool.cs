using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Verse;

namespace RimTurbo.Core;

public static class TurboSpinPool
{
    public static readonly int MaxSupportedWorkers = Math.Clamp(Environment.ProcessorCount - 1, 1, 16);
    public static int AutoWorkerCount { get; private set; } = Math.Clamp(Environment.ProcessorCount >= 16 ? 3 : (Environment.ProcessorCount >= 8 ? 2 : 1), 1, 4);

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct PaddedCounter
    {
        public int Value;
    }

    private sealed class WorkBatch
    {
        public Action<int> Action;
        public Action<int, int> SlottedAction;
        public Exception CapturedException;
        public int TotalItems;
        public int BatchSize;
        public int HeavyBoundary;
        public int LightBatchSize;
        public int ActiveWorkerLimit;
        public int Generation;
        public PaddedCounter NextIndex;
        public PaddedCounter RemainingItems;
        public PaddedCounter ActiveReaders;
    }

    private const int BatchRingMask = 63;
    private static readonly WorkBatch[] BatchRing = CreateBatchRing();
    private static WorkBatch _currentBatch;

    private static Thread[] _workers;
    private static readonly object InitLock = new();
    private static readonly object ParkLock = new();
    private static readonly object ExcessParkLock = new();
    private static volatile bool _preWakeActive;
    private static volatile bool _inFrameTickBurst;
    private static long _lastJobTimestamp;
    // Brief 55us inter-batch spin covers immediate back-to-back micro-dispatches without keeping cores pegged in C0 across sequential tick phases (PostCommit, MapPreTick/Waylith PathFinder, WorldTick), preserving single-core Turbo Boost!
    private static readonly long BurstSpinTicks = Math.Max(1L, Stopwatch.Frequency * 55L / 1_000_000L);
    private static readonly long IdleGraceSpinTicks = Math.Max(1L, Stopwatch.Frequency * 35L / 1_000_000L);
    private static int _parkedCount;
    private static int _excessSleepingMask;
    private static int _jobGeneration;
    private static int _dispatchBusy;
    [ThreadStatic]
    private static bool _inParallelExecution;

    private static WorkBatch[] CreateBatchRing()
    {
        var ring = new WorkBatch[BatchRingMask + 1];
        for (int i = 0; i < ring.Length; i++) ring[i] = new WorkBatch();
        return ring;
    }

    private static ulong _pCoreAffinityMask;
    private static ulong _pCorePrimaryMask;
    private static ulong _workerPrimaryMask;
    private static int _pCorePhysicalCount;
    private static int _pCoreLogicalCount;
    private static bool _isHybridCpu;
    private static int _workerConfigEpoch = 1;
    private static bool _mainThreadConfigured;
    private static bool _timerPeriodSet;
    private static bool _processPriorityPromoted;
    private static uint _origProcessPriorityClass;
    private static UIntPtr _origMainThreadAffinity;
    private static ThreadPriority _origMainThreadPriority = ThreadPriority.Normal;
    private static int _mainThreadManagedId;

    internal static volatile bool RecordProfileTimings;
    internal static long ProfileStopwatchTicks;
    internal static long ProfileCalls;

    public static int WorkerCount => GetDesiredWorkerCount();

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity
    {
        public UIntPtr Mask;
        public ushort Group;
        public ushort Reserved0;
        public ushort Reserved1;
        public ushort Reserved2;
    }

    private const int ProcessPowerThrottling = 4;
    private const int ThreadPowerThrottling = 0;
    private const uint PowerThrottlingExecutionSpeed = 0x1;
    private const int RelationProcessorCore = 0;
    private const int RelationCache = 2;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetPriorityClass(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int infoClass, ref PowerThrottlingState info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadInformation(IntPtr hThread, int infoClass, ref PowerThrottlingState info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

    private static unsafe void DetectHybridPCores()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // 1. Discover L3 cache domains (Group 0) so dual-CCD Ryzen (e.g. 5900X/7950X/9950X) keeps workers inside one L3/CCD!
            Span<ulong> l3Masks = stackalloc ulong[16];
            int l3Count = 0;
            uint cacheLen = 0;
            GetLogicalProcessorInformationEx(RelationCache, IntPtr.Zero, ref cacheLen);
            if (cacheLen > 0 && cacheLen <= 131072)
            {
                IntPtr cBuf = Marshal.AllocHGlobal((int)cacheLen);
                try
                {
                    if (GetLogicalProcessorInformationEx(RelationCache, cBuf, ref cacheLen))
                    {
                        uint cOff = 0;
                        byte* cBase = (byte*)cBuf;
                        while (cOff + 8 <= cacheLen && l3Count < l3Masks.Length)
                        {
                            int rel = *(int*)(cBase + cOff);
                            uint sz = *(uint*)(cBase + cOff + 4);
                            if (sz < 8 || cOff + sz > cacheLen) break;
                            if (rel == RelationCache && sz >= 40 + sizeof(GroupAffinity))
                            {
                                byte level = *(cBase + cOff + 8);
                                ushort gCount = *(ushort*)(cBase + cOff + 38);
                                if (level == 3 && gCount >= 1)
                                {
                                    GroupAffinity ga = *(GroupAffinity*)(cBase + cOff + 40);
                                    if (ga.Group == 0)
                                    {
                                        ulong cm = ga.Mask.ToUInt64();
                                        if (cm != 0UL) l3Masks[l3Count++] = cm;
                                    }
                                }
                            }
                            cOff += sz;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(cBuf);
                }
            }

            // 2. Discover physical cores across BOTH Hybrid Intel (P-cores vs E-cores) AND Non-Hybrid SMT CPUs (Intel 8th-11th Gen i9-10850K, AMD Ryzen 3000-9000/X3D)!
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
            if (len == 0 || len > 65536) return;

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref len)) return;

                byte maxEfficiency = 0;
                byte minEfficiency = 255;
                uint offset = 0;
                byte* basePtr = (byte*)buf;

                while (offset + 8 <= len)
                {
                    int rel = *(int*)(basePtr + offset);
                    uint size = *(uint*)(basePtr + offset + 4);
                    if (size < 8 || offset + size > len) break;
                    if (rel == RelationProcessorCore && size >= 32)
                    {
                        byte eff = *(basePtr + offset + 9);
                        if (eff > maxEfficiency) maxEfficiency = eff;
                        if (eff < minEfficiency) minEfficiency = eff;
                    }
                    offset += size;
                }

                if (minEfficiency <= maxEfficiency)
                {
                    _isHybridCpu = maxEfficiency > minEfficiency;
                    Span<ulong> coreFullMasks = stackalloc ulong[64];
                    int totalMaxEffCores = 0;
                    offset = 0;
                    while (offset + 8 <= len && totalMaxEffCores < coreFullMasks.Length)
                    {
                        int rel = *(int*)(basePtr + offset);
                        uint size = *(uint*)(basePtr + offset + 4);
                        if (size < 8 || offset + size > len) break;
                        if (rel == RelationProcessorCore && size >= 32 + sizeof(GroupAffinity))
                        {
                            byte eff = *(basePtr + offset + 9);
                            ushort groupCount = *(ushort*)(basePtr + offset + 30);
                            if (eff == maxEfficiency && groupCount >= 1)
                            {
                                GroupAffinity ga = *(GroupAffinity*)(basePtr + offset + 32);
                                if (ga.Group == 0)
                                {
                                    ulong m = ga.Mask.ToUInt64();
                                    if (m != 0UL) coreFullMasks[totalMaxEffCores++] = m;
                                }
                            }
                        }
                        offset += size;
                    }

                    // If multiple L3/CCD domains exist, select the L3 domain containing the most max-efficiency physical cores (if >= 4 cores)
                    ulong domainFilter = ulong.MaxValue;
                    if (l3Count > 1 && totalMaxEffCores >= 4)
                    {
                        ulong bestDomain = 0UL;
                        int bestCores = 0;
                        for (int d = 0; d < l3Count; d++)
                        {
                            int cInDomain = 0;
                            for (int c = 0; c < totalMaxEffCores; c++)
                            {
                                if ((coreFullMasks[c] & l3Masks[d]) != 0UL) cInDomain++;
                            }
                            if (cInDomain > bestCores)
                            {
                                bestCores = cInDomain;
                                bestDomain = l3Masks[d];
                            }
                        }
                        if (bestCores >= 4) domainFilter = bestDomain;
                    }

                    ulong pMask = 0UL;
                    ulong pPrimaryMask = 0UL;
                    ulong firstPrimaryBit = 0UL;
                    int pCoresPhysical = 0;
                    int pLogical = 0;
                    for (int c = 0; c < totalMaxEffCores; c++)
                    {
                        ulong m = coreFullMasks[c] & domainFilter;
                        if (m == 0UL) continue;
                        pMask |= m;
                        ulong primaryBit = m & (0UL - m); // One dedicated primary SMT thread per physical core (zero hyperthread sibling contention!)
                        pPrimaryMask |= primaryBit;
                        if (firstPrimaryBit == 0UL) firstPrimaryBit = primaryBit;
                        pCoresPhysical++;
                        pLogical += System.Numerics.BitOperations.PopCount(m);
                    }

                    if (pMask != 0UL && pCoresPhysical >= 2)
                    {
                        _pCoreAffinityMask = pMask;
                        _pCorePrimaryMask = pPrimaryMask != 0UL ? pPrimaryMask : pMask;
                        // Reserve at least 1 primary physical core exclusively away from workers when >= 3 physical cores exist so workers never share an SMT pair with core 0!
                        ulong strippedWorkerMask = pCoresPhysical >= 3 ? (_pCorePrimaryMask & ~firstPrimaryBit) : _pCorePrimaryMask;
                        _workerPrimaryMask = strippedWorkerMask != 0UL ? strippedWorkerMask : _pCorePrimaryMask;
                        _pCorePhysicalCount = pCoresPhysical;
                        _pCoreLogicalCount = pLogical;
                        int maxAuto = _isHybridCpu
                            ? (pCoresPhysical >= 6 ? 4 : Math.Max(1, pCoresPhysical - 1))
                            : (pCoresPhysical >= 8 ? 3 : (pCoresPhysical >= 6 ? 3 : Math.Max(1, pCoresPhysical - 2)));
                        AutoWorkerCount = Math.Clamp(maxAuto, 1, 5);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
        }
    }

    private static void TryPromoteProcessHighQoS()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!RimTurboMod.OptimizationsActive || (RimTurboMod.Settings != null && !RimTurboMod.Settings.enableOptimizations)) return;
        try
        {
            IntPtr hProc = GetCurrentProcess();
            if (RimTurboMod.OptimizationsActive && (RimTurboMod.Settings == null || RimTurboMod.Settings.enableOptimizations))
            {
                uint curPrio = GetPriorityClass(hProc);
                if (curPrio == 0x20u)
                {
                    if (_origProcessPriorityClass == 0u) _origProcessPriorityClass = curPrio;
                    if (SetPriorityClass(hProc, 0x8000u))
                    {
                        _processPriorityPromoted = true;
                    }
                }
                if (!_timerPeriodSet)
                {
                    _timerPeriodSet = true;
                    timeBeginPeriod(1u);
                }
                PowerThrottlingState state = new PowerThrottlingState
                {
                    Version = 1,
                    ControlMask = PowerThrottlingExecutionSpeed,
                    StateMask = 0
                };
                uint sz = (uint)Marshal.SizeOf<PowerThrottlingState>();
                SetProcessInformation(hProc, ProcessPowerThrottling, ref state, sz);
            }
        }
        catch
        {
        }
    }

    private static void TryConfigureSimThread(bool pinToPCores, ThreadPriority targetPriority, bool isMainThread = false, bool preferPrimaryPCore = true)
    {
        try
        {
            if (RimTurboMod.OptimizationsActive && (RimTurboMod.Settings == null || RimTurboMod.Settings.enableOptimizations))
            {
                if (isMainThread)
                {
                    _origMainThreadPriority = Thread.CurrentThread.Priority;
                    _mainThreadManagedId = Thread.CurrentThread.ManagedThreadId;
                }
                if (Thread.CurrentThread.Priority < targetPriority)
                {
                    Thread.CurrentThread.Priority = targetPriority;
                }
            }
        }
        catch
        {
        }

        if (!OperatingSystem.IsWindows()) return;
        if (!RimTurboMod.OptimizationsActive || (RimTurboMod.Settings != null && !RimTurboMod.Settings.enableOptimizations)) return;
        try
        {
            IntPtr hThread = GetCurrentThread();
            PowerThrottlingState state = new PowerThrottlingState
            {
                Version = 1,
                ControlMask = PowerThrottlingExecutionSpeed,
                StateMask = 0
            };
            uint sz = (uint)Marshal.SizeOf<PowerThrottlingState>();
            SetThreadInformation(hThread, ThreadPowerThrottling, ref state, sz);

            ulong primaryMask = isMainThread
                ? _pCorePrimaryMask
                : (_workerPrimaryMask != 0UL ? _workerPrimaryMask : _pCorePrimaryMask);
            ulong mask = (preferPrimaryPCore && primaryMask != 0UL) ? primaryMask : _pCoreAffinityMask;
            if (pinToPCores && mask != 0UL)
            {
                UIntPtr prev = SetThreadAffinityMask(hThread, (UIntPtr)mask);
                if (isMainThread && prev != UIntPtr.Zero && _origMainThreadAffinity == UIntPtr.Zero)
                {
                    _origMainThreadAffinity = prev;
                }
            }
        }
        catch
        {
        }
    }

    public static void ApplyRuntimeOptimizationState(bool enabled)
    {
        Interlocked.Increment(ref _workerConfigEpoch);
        bool masterActive = RimTurboMod.OptimizationsActive && (RimTurboMod.Settings == null || RimTurboMod.Settings.enableOptimizations);
        if (!enabled)
        {
            _inFrameTickBurst = false;
            _preWakeActive = false;

            try
            {
                Thread[] workers = _workers;
                if (workers != null)
                {
                    for (int i = 0; i < workers.Length; i++)
                    {
                        Thread w = workers[i];
                        if (w != null && w.IsAlive)
                        {
                            try { w.Priority = ThreadPriority.Normal; } catch { }
                        }
                    }
                }
            }
            catch
            {
            }

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    if (!masterActive)
                    {
                        if (_timerPeriodSet)
                        {
                            _timerPeriodSet = false;
                            timeEndPeriod(1u);
                        }

                        IntPtr hProc = GetCurrentProcess();
                        if (_processPriorityPromoted && _origProcessPriorityClass != 0u)
                        {
                            _processPriorityPromoted = false;
                            SetPriorityClass(hProc, _origProcessPriorityClass);
                        }

                        PowerThrottlingState defaultState = new PowerThrottlingState
                        {
                            Version = 1,
                            ControlMask = 0,
                            StateMask = 0
                        };
                        uint sz = (uint)Marshal.SizeOf<PowerThrottlingState>();
                        SetProcessInformation(hProc, ProcessPowerThrottling, ref defaultState, sz);
                    }
                    else
                    {
                        TryPromoteProcessHighQoS();
                    }

                    if (_mainThreadConfigured && Thread.CurrentThread.ManagedThreadId == _mainThreadManagedId)
                    {
                        IntPtr hThread = GetCurrentThread();
                        if (!masterActive)
                        {
                            PowerThrottlingState defaultState = new PowerThrottlingState { Version = 1, ControlMask = 0, StateMask = 0 };
                            uint sz = (uint)Marshal.SizeOf<PowerThrottlingState>();
                            SetThreadInformation(hThread, ThreadPowerThrottling, ref defaultState, sz);
                        }
                        if (_origMainThreadAffinity != UIntPtr.Zero)
                        {
                            SetThreadAffinityMask(hThread, _origMainThreadAffinity);
                        }
                    }
                }
                catch
                {
                }
            }

            if (_mainThreadConfigured && Thread.CurrentThread.ManagedThreadId == _mainThreadManagedId)
            {
                _mainThreadConfigured = false;
                try { Thread.CurrentThread.Priority = masterActive ? ThreadPriority.AboveNormal : _origMainThreadPriority; } catch { }
            }
        }
        else
        {
            TryPromoteProcessHighQoS();
            lock (ParkLock)
            {
                Monitor.PulseAll(ParkLock);
            }
            lock (ExcessParkLock)
            {
                Monitor.PulseAll(ExcessParkLock);
            }
            try
            {
                Thread[] workers = _workers;
                if (workers != null)
                {
                    for (int i = 0; i < workers.Length; i++)
                    {
                        Thread w = workers[i];
                        if (w != null && w.IsAlive)
                        {
                            // Keep workers at Normal so spinning workers never preempt Main Thread or WaylithJobRuntime (AboveNormal) pathfinding jobs!
                            try { w.Priority = ThreadPriority.Normal; } catch { }
                        }
                    }
                }
            }
            catch
            {
            }

            if (!_mainThreadConfigured && (_mainThreadManagedId == 0 || Thread.CurrentThread.ManagedThreadId == _mainThreadManagedId))
            {
                _mainThreadConfigured = true;
                TryConfigureSimThread(pinToPCores: true, targetPriority: ThreadPriority.AboveNormal, isMainThread: true);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetDesiredWorkerCount()
    {
        if (ModCompatibility.IncompatibleMultiThreaderActive) return 0;
        int configured = RimTurboMod.Settings?.maxWorkerThreads ?? 0;
        if (configured <= 0) return AutoWorkerCount;
        if (configured == 1) return 0; // maxWorkerThreads == 1 means single-threaded (Main Thread only)
        return Math.Clamp(configured - 1, 1, MaxSupportedWorkers);
    }

    public static void Install(Harmony harmony)
    {
        DetectHybridPCores();
        TryPromoteProcessHighQoS();
        if (RimTurboMod.OptimizationsActive &&
            (RimTurboMod.Settings == null || (RimTurboMod.Settings.enableOptimizations && RimTurboMod.Settings.enableParallelTicking && RimTurboMod.Settings.maxWorkerThreads != 1)))
        {
            EnsureWorkersStarted(GetDesiredWorkerCount());
        }

        Log.Message($"[RimTurbo 1.7] TurboSpinPool ready: AutoWorkers={AutoWorkerCount} (+ Main Thread), Hybrid={_isHybridCpu}, Physical={_pCorePhysicalCount}, Logical={_pCoreLogicalCount}, PrimaryMask=0x{_pCorePrimaryMask:X}, WorkerMask=0x{_workerPrimaryMask:X}");

        harmony.Patch(
            AccessTools.Method(typeof(TickManager), nameof(TickManager.TickManagerUpdate)),
            prefix: new HarmonyMethod(typeof(TurboSpinPool), nameof(OnTickManagerUpdatePrefix)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(TurboSpinPool), nameof(OnTickManagerUpdatePostfix)) { priority = Priority.Last });
    }

    public static void OnTickManagerUpdatePrefix(TickManager __instance)
    {
        bool parallelWanted = RimTurboMod.Settings.enableOptimizations &&
                              RimTurboMod.Settings.enableParallelTicking &&
                              !ModCompatibility.IncompatibleMultiThreaderActive &&
                              RimTurboMod.Settings.maxWorkerThreads != 1 &&
                              RimTurboMod.OptimizationsActive;
        if (!_mainThreadConfigured && parallelWanted)
        {
            _mainThreadConfigured = true;
            TryConfigureSimThread(pinToPCores: true, targetPriority: ThreadPriority.AboveNormal, isMainThread: true);
        }
        if (parallelWanted && __instance != null && !__instance.Paused)
        {
            EnsureWorkersStarted(GetDesiredWorkerCount());
            _inFrameTickBurst = true;
        }
    }

    public static void OnTickManagerUpdatePostfix()
    {
        _inFrameTickBurst = false;
        _preWakeActive = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WakeNeededWorkers(int desiredWorkers)
    {
        if (Volatile.Read(ref _parkedCount) > 0)
        {
            lock (ParkLock)
            {
                Monitor.PulseAll(ParkLock);
            }
        }
        int neededMask = desiredWorkers >= 31 ? int.MaxValue : ((1 << desiredWorkers) - 1);
        if ((Volatile.Read(ref _excessSleepingMask) & neededMask) != 0)
        {
            lock (ExcessParkLock)
            {
                Monitor.PulseAll(ExcessParkLock);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PreWakeWorkers()
    {
        int desired = GetDesiredWorkerCount();
        if (desired <= 0) return;
        _preWakeActive = true;
        Volatile.Write(ref _lastJobTimestamp, Stopwatch.GetTimestamp());
        Thread.MemoryBarrier();
        WakeNeededWorkers(desired);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EndPreWake()
    {
        _preWakeActive = false;
    }

    private static void EnsureWorkersStarted(int neededWorkers)
    {
        if (neededWorkers <= 0) return;
        Thread[] current = _workers;
        if (current != null && current.Length >= neededWorkers) return;

        lock (InitLock)
        {
            current = _workers;
            int prevLen = current?.Length ?? 0;
            if (prevLen >= neededWorkers) return;

            int newLen = Math.Clamp(neededWorkers, AutoWorkerCount, MaxSupportedWorkers);
            Thread[] arr = new Thread[newLen];
            if (current != null)
            {
                Array.Copy(current, arr, prevLen);
            }
            for (int i = prevLen; i < newLen; i++)
            {
                int id = i;
                Thread t = new Thread(() => WorkerLoop(id))
                {
                    Name = $"RimTurboWorker-{id}",
                    IsBackground = true,
                    Priority = ThreadPriority.Normal
                };
                t.Start();
                arr[i] = t;
            }
            _workers = arr;
        }
    }

    public static void ParallelFor(int count, int batchSize, Action<int> body)
    {
        if (count <= 0) return;

        int activeWorkers = GetDesiredWorkerCount();
        if (activeWorkers <= 0 || count < 20 || _inParallelExecution)
        {
            if (!_inParallelExecution) _preWakeActive = false;
            for (int i = 0; i < count; i++) body(i);
            return;
        }

        EnsureWorkersStarted(activeWorkers);
        if (_workers == null || Interlocked.CompareExchange(ref _dispatchBusy, 1, 0) != 0)
        {
            for (int i = 0; i < count; i++) body(i);
            return;
        }

        WorkBatch wb = null;
        long t0 = 0L;
        Exception captured = null;
        try
        {
            _inParallelExecution = true;
            long nowTs = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastJobTimestamp, nowTs);
            t0 = RecordProfileTimings ? nowTs : 0L;

            int chunk = batchSize > 0 ? Math.Clamp(batchSize, 1, 8) : Math.Clamp(count / ((activeWorkers + 1) * 8), 2, 4);

            int nextGen = Volatile.Read(ref _jobGeneration) + 1;
            if (nextGen == 0) nextGen = 1;
            wb = BatchRing[nextGen & BatchRingMask];
            Volatile.Write(ref wb.Generation, 0);
            Thread.MemoryBarrier();
            while (Volatile.Read(ref wb.ActiveReaders.Value) != 0)
            {
                Thread.SpinWait(8);
            }
            wb.Action = body;
            wb.SlottedAction = null;
            wb.CapturedException = null;
            wb.TotalItems = count;
            wb.BatchSize = chunk;
            wb.HeavyBoundary = count;
            wb.LightBatchSize = chunk;
            wb.ActiveWorkerLimit = activeWorkers;
            wb.NextIndex.Value = 0;
            Volatile.Write(ref wb.RemainingItems.Value, count);
            Volatile.Write(ref wb.Generation, nextGen);

            Volatile.Write(ref _currentBatch, wb);
            Volatile.Write(ref _jobGeneration, nextGen);
            Thread.MemoryBarrier();

            WakeNeededWorkers(activeWorkers);

            DrainBatch(wb, 0);
        }
        finally
        {
            if (wb != null)
            {
                int spins = 0;
                while (Volatile.Read(ref wb.RemainingItems.Value) > 0)
                {
                    if (++spins < 4096)
                    {
                        Thread.SpinWait(16);
                    }
                    else
                    {
                        Thread.Yield();
                    }
                }

                Volatile.Write(ref _currentBatch, null);
                Volatile.Write(ref wb.Generation, 0);
                Thread.MemoryBarrier();
                while (Volatile.Read(ref wb.ActiveReaders.Value) != 0)
                {
                    Thread.SpinWait(8);
                }
                captured = Interlocked.Exchange(ref wb.CapturedException, null);
                wb.Action = null;
                wb.SlottedAction = null;
            }
            _preWakeActive = false;
            _inParallelExecution = false;
            Volatile.Write(ref _dispatchBusy, 0);
            long endTs = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastJobTimestamp, endTs);
            if (t0 != 0L)
            {
                Interlocked.Add(ref ProfileStopwatchTicks, endTs - t0);
                Interlocked.Increment(ref ProfileCalls);
            }
        }

        if (captured != null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    public static void ParallelForHeavy(int count, Action<int, int> bodyWithThreadSlot)
    {
        if (count <= 0) return;

        int activeWorkers = GetDesiredWorkerCount();
        if (activeWorkers <= 0 || count < 2 || _inParallelExecution)
        {
            if (!_inParallelExecution) _preWakeActive = false;
            for (int i = 0; i < count; i++) bodyWithThreadSlot(i, 0);
            return;
        }

        EnsureWorkersStarted(activeWorkers);
        if (_workers == null || Interlocked.CompareExchange(ref _dispatchBusy, 1, 0) != 0)
        {
            for (int i = 0; i < count; i++) bodyWithThreadSlot(i, 0);
            return;
        }

        WorkBatch wb = null;
        long t0 = 0L;
        Exception captured = null;
        try
        {
            _inParallelExecution = true;
            int useWorkers = Math.Min(activeWorkers, count - 1);
            long nowTs = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastJobTimestamp, nowTs);
            t0 = RecordProfileTimings ? nowTs : 0L;

            int nextGen = Volatile.Read(ref _jobGeneration) + 1;
            if (nextGen == 0) nextGen = 1;
            wb = BatchRing[nextGen & BatchRingMask];
            Volatile.Write(ref wb.Generation, 0);
            Thread.MemoryBarrier();
            while (Volatile.Read(ref wb.ActiveReaders.Value) != 0)
            {
                Thread.SpinWait(8);
            }
            wb.Action = null;
            wb.SlottedAction = bodyWithThreadSlot;
            wb.CapturedException = null;
            wb.TotalItems = count;
            wb.BatchSize = 1;
            wb.HeavyBoundary = count;
            wb.LightBatchSize = 1;
            wb.ActiveWorkerLimit = useWorkers;
            wb.NextIndex.Value = 0;
            Volatile.Write(ref wb.RemainingItems.Value, count);
            Volatile.Write(ref wb.Generation, nextGen);

            Volatile.Write(ref _currentBatch, wb);
            Volatile.Write(ref _jobGeneration, nextGen);
            Thread.MemoryBarrier();

            WakeNeededWorkers(useWorkers);

            DrainBatch(wb, 0);
        }
        finally
        {
            if (wb != null)
            {
                int spins = 0;
                while (Volatile.Read(ref wb.RemainingItems.Value) > 0)
                {
                    if (++spins < 4096)
                    {
                        Thread.SpinWait(16);
                    }
                    else
                    {
                        Thread.Yield();
                    }
                }

                Volatile.Write(ref _currentBatch, null);
                Volatile.Write(ref wb.Generation, 0);
                Thread.MemoryBarrier();
                while (Volatile.Read(ref wb.ActiveReaders.Value) != 0)
                {
                    Thread.SpinWait(8);
                }
                captured = Interlocked.Exchange(ref wb.CapturedException, null);
                wb.Action = null;
                wb.SlottedAction = null;
            }
            _preWakeActive = false;
            _inParallelExecution = false;
            Volatile.Write(ref _dispatchBusy, 0);
            long endTs = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastJobTimestamp, endTs);
            if (t0 != 0L)
            {
                Interlocked.Add(ref ProfileStopwatchTicks, endTs - t0);
                Interlocked.Increment(ref ProfileCalls);
            }
        }

        if (captured != null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    public static void ParallelForTwoTier(int count, int heavyBoundary, int heavyBatchSize, int lightBatchSize, Action<int> body)
    {
        if (count <= 0) return;

        int activeWorkers = GetDesiredWorkerCount();
        if (activeWorkers <= 0 || count < 20 || _inParallelExecution)
        {
            if (!_inParallelExecution) _preWakeActive = false;
            for (int i = 0; i < count; i++) body(i);
            return;
        }

        EnsureWorkersStarted(activeWorkers);
        if (_workers == null || Interlocked.CompareExchange(ref _dispatchBusy, 1, 0) != 0)
        {
            for (int i = 0; i < count; i++) body(i);
            return;
        }

        WorkBatch wb = null;
        long t0 = 0L;
        Exception captured = null;
        try
        {
            _inParallelExecution = true;
            long nowTs = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastJobTimestamp, nowTs);
            t0 = RecordProfileTimings ? nowTs : 0L;

            int hChunk = heavyBatchSize > 0 ? Math.Clamp(heavyBatchSize, 1, 8) : 1;
            int lChunk = lightBatchSize > 0 ? Math.Clamp(lightBatchSize, 1, 16) : 4;
            int hBound = Math.Clamp(heavyBoundary, 0, count);

            int nextGen = Volatile.Read(ref _jobGeneration) + 1;
            if (nextGen == 0) nextGen = 1;
            wb = BatchRing[nextGen & BatchRingMask];
            Volatile.Write(ref wb.Generation, 0);
            Thread.MemoryBarrier();
            while (Volatile.Read(ref wb.ActiveReaders.Value) != 0)
            {
                Thread.SpinWait(8);
            }
            wb.Action = body;
            wb.SlottedAction = null;
            wb.CapturedException = null;
            wb.TotalItems = count;
            wb.BatchSize = hChunk;
            wb.HeavyBoundary = hBound;
            wb.LightBatchSize = lChunk;
            wb.ActiveWorkerLimit = activeWorkers;
            wb.NextIndex.Value = 0;
            Volatile.Write(ref wb.RemainingItems.Value, count);
            Volatile.Write(ref wb.Generation, nextGen);

            Volatile.Write(ref _currentBatch, wb);
            Volatile.Write(ref _jobGeneration, nextGen);
            Thread.MemoryBarrier();

            WakeNeededWorkers(activeWorkers);

            DrainBatch(wb, 0);
        }
        finally
        {
            if (wb != null)
            {
                int spins = 0;
                while (Volatile.Read(ref wb.RemainingItems.Value) > 0)
                {
                    if (++spins < 4096)
                    {
                        Thread.SpinWait(16);
                    }
                    else
                    {
                        Thread.Yield();
                    }
                }

                Volatile.Write(ref _currentBatch, null);
                Volatile.Write(ref wb.Generation, 0);
                Thread.MemoryBarrier();
                while (Volatile.Read(ref wb.ActiveReaders.Value) != 0)
                {
                    Thread.SpinWait(8);
                }
                captured = Interlocked.Exchange(ref wb.CapturedException, null);
                wb.Action = null;
                wb.SlottedAction = null;
            }
            _preWakeActive = false;
            _inParallelExecution = false;
            Volatile.Write(ref _dispatchBusy, 0);
            long endTs = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastJobTimestamp, endTs);
            if (t0 != 0L)
            {
                Interlocked.Add(ref ProfileStopwatchTicks, endTs - t0);
                Interlocked.Increment(ref ProfileCalls);
            }
        }

        if (captured != null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DrainBatch(WorkBatch wb, int threadSlot)
    {
        Action<int> body = wb.Action;
        Action<int, int> slottedBody = wb.SlottedAction;
        if (body == null && slottedBody == null) return;
        int total = wb.TotalItems;
        int heavyBoundary = wb.HeavyBoundary;
        int heavyChunk = wb.BatchSize;
        int lightChunk = wb.LightBatchSize;
        int tailThresh = lightChunk * 4;

        while (true)
        {
            int cur = Volatile.Read(ref wb.NextIndex.Value);
            if (cur >= total) break;
            int chunk = cur < heavyBoundary
                ? heavyChunk
                : (lightChunk > 2 && total - cur <= tailThresh ? 2 : lightChunk);
            int start = Interlocked.Add(ref wb.NextIndex.Value, chunk) - chunk;
            if (start >= total) break;
            int end = start + chunk;
            if (end > total) end = total;
            int countThisChunk = end - start;

            try
            {
                if (body != null)
                {
                    for (int idx = start; idx < end; idx++)
                    {
                        try
                        {
                            body(idx);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref wb.CapturedException, ex, null);
                        }
                    }
                }
                else
                {
                    for (int idx = start; idx < end; idx++)
                    {
                        try
                        {
                            slottedBody(idx, threadSlot);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref wb.CapturedException, ex, null);
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Add(ref wb.RemainingItems.Value, -countThisChunk);
            }
        }
    }

    private static void WorkerLoop(int workerId)
    {
        int maxPrimaryWorkers = _pCorePhysicalCount > 1 ? (_pCorePhysicalCount - 1) : AutoWorkerCount;
        int maxPCoreWorkers = _pCoreLogicalCount > 2 ? (_pCoreLogicalCount - 2) : AutoWorkerCount;
        TryConfigureSimThread(pinToPCores: workerId < maxPCoreWorkers, targetPriority: ThreadPriority.Normal, isMainThread: false, preferPrimaryPCore: workerId < maxPrimaryWorkers);
        int appliedConfigEpoch = Volatile.Read(ref _workerConfigEpoch);
        int seenGen = Volatile.Read(ref _jobGeneration);
        int checkCounter = 0;

        while (true)
        {
            try
            {
                int curCfg = Volatile.Read(ref _workerConfigEpoch);
                if (curCfg != appliedConfigEpoch)
                {
                    appliedConfigEpoch = curCfg;
                    TryConfigureSimThread(pinToPCores: workerId < maxPCoreWorkers, targetPriority: ThreadPriority.Normal, isMainThread: false, preferPrimaryPCore: workerId < maxPrimaryWorkers);
                }
                int curGen = Volatile.Read(ref _jobGeneration);
                if (curGen != seenGen)
                {
                    seenGen = curGen;
                    checkCounter = 0;
                    WorkBatch wb = Volatile.Read(ref _currentBatch);
                    if (wb != null)
                    {
                        Interlocked.Increment(ref wb.ActiveReaders.Value);
                        _inParallelExecution = true;
                        try
                        {
                            if (Volatile.Read(ref wb.Generation) == curGen &&
                                workerId < wb.ActiveWorkerLimit &&
                                Volatile.Read(ref wb.RemainingItems.Value) > 0)
                            {
                                DrainBatch(wb, workerId + 1);
                            }
                        }
                        finally
                        {
                            _inParallelExecution = false;
                            Interlocked.Decrement(ref wb.ActiveReaders.Value);
                        }
                    }
                }
                else if (workerId < GetDesiredWorkerCount() &&
                         (_preWakeActive || ((++checkCounter & 15) != 0 ||
                          (Stopwatch.GetTimestamp() - Volatile.Read(ref _lastJobTimestamp)) < (_inFrameTickBurst ? BurstSpinTicks : IdleGraceSpinTicks))))
                {
                    Thread.SpinWait(32);
                }
                else if (workerId >= GetDesiredWorkerCount())
                {
                    checkCounter = 0;
                    int bit = 1 << (workerId & 30);
                    lock (ExcessParkLock)
                    {
                        Interlocked.Or(ref _excessSleepingMask, bit);
                        try
                        {
                            while (workerId >= GetDesiredWorkerCount())
                            {
                                Monitor.Wait(ExcessParkLock);
                            }
                        }
                        finally
                        {
                            Interlocked.And(ref _excessSleepingMask, ~bit);
                        }
                    }
                    // Do NOT advance seenGen here: if a new batch incremented _jobGeneration just before pulsing ExcessParkLock,
                    // keeping seenGen allows the awakened worker to immediately observe curGen != seenGen and drain that batch!
                }
                else
                {
                    checkCounter = 0;
                    lock (ParkLock)
                    {
                        Interlocked.Increment(ref _parkedCount);
                        try
                        {
                            if (workerId < GetDesiredWorkerCount() && Volatile.Read(ref _jobGeneration) == seenGen && !_preWakeActive)
                            {
                                Monitor.Wait(ParkLock);
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _parkedCount);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                try
                {
                    WorkBatch wb = Volatile.Read(ref _currentBatch);
                    if (wb != null)
                    {
                        Interlocked.CompareExchange(ref wb.CapturedException, ex, null);
                    }
                }
                catch
                {
                }
            }
        }
    }
}

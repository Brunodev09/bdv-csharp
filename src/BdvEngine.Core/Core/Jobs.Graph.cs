// [wyrdmark-streaming] Jobs v2: a task graph next to Jobs.For — job handles, dependencies, priorities, async jobs with
// main-thread completions, cancellation and frame-phase sync points, on persistent workers, allocation-free in the steady
// state. Doc: docs/native/jobs.md ("Task graph"), docs/native/streaming.md. Gate: tools/check_jobs.cs.
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace BdvEngine;

/// <summary>[wyrdmark-streaming] Queue of a graph job: strict order between queues (every queued High job is picked before a
/// Normal one, every Normal before a Low one). Workers run High/Normal work at the macOS QoS class
/// <see cref="QosClass.UserInitiated"/> and Low work at <see cref="QosClass.Utility"/>, so background work (streaming
/// prefetch, bakes, saves) never competes with the main thread, the GPU submission thread or <see cref="Jobs.For"/>.</summary>
public enum JobPriority : byte
{
    High = 0, Normal = 1, Low = 2
}

/// <summary>[wyrdmark-streaming] A frame phase by which a job must be complete: the engine waits for (and helps run) such jobs
/// there. <see cref="FrameEnd"/>: before this frame renders (<see cref="EngineFrame.End"/>); <see cref="NextFrame"/>: before
/// the next frame's game tick (<see cref="EngineFrame.Begin"/>), so the job overlaps the render. <see cref="Jobs.Sync"/> waits
/// for one explicitly (servers, tools).</summary>
public enum JobSync : byte
{
    None = 0, FrameEnd = 1, NextFrame = 2
}

/// <summary>[wyrdmark-streaming] Where a graph job is. A handle whose record was recycled reads <see cref="Done"/>.</summary>
public enum JobStatus : byte
{
    None = 0, Waiting, Queued, Running, Done, Cancelled, Faulted
}

/// <summary>[wyrdmark-streaming] A struct job (<see cref="Jobs.Run{T}(in T, JobHandle, JobPriority, JobSync)"/>): copied into a
/// per-type pool, so scheduling it allocates nothing.</summary>
public interface IJob
{
    void Execute();
}

/// <summary>[wyrdmark-streaming] A scheduled graph job. Generational: cheap to copy and compare, never dangling (a handle whose
/// record was reused reads as completed). <c>default</c> = <see cref="None"/> = already complete.</summary>
public readonly struct JobHandle : IEquatable<JobHandle>
{
    internal readonly int Id;    // record slot + 1 (0 = none)
    internal readonly int Gen;
    internal JobHandle(int id, int gen)
    {
        Id = id;
        Gen = gen;
    }
    /// <summary>No job: complete, depends on nothing.</summary>
    public static JobHandle None => default;
    public bool IsValid => Id != 0;
    /// <summary>Done, cancelled or faulted (never blocks).</summary>
    public bool IsCompleted => Jobs.IsDone(this);
    public JobStatus Status => Jobs.StatusOf(this);
    /// <summary>Wait until the job completes, helping run queued jobs meanwhile; rethrows its exception (while known).</summary>
    public void Complete() => Jobs.Wait(this);
    /// <summary>Run <paramref name="callback"/>(state) on the main thread once the job completed (at the next
    /// <see cref="Jobs.PumpMain"/>: every <see cref="EngineFrame.Begin"/>). Cached delegate + existing state: no allocation.</summary>
    public JobHandle ThenOnMain(Action<object?> callback, object? state = null)
    {
        Jobs.OnComplete(this, callback, state);
        return this;
    }
    public bool Equals(JobHandle o) => Id == o.Id && Gen == o.Gen;
    public override bool Equals(object? o) => o is JobHandle h && Equals(h);
    public override int GetHashCode() => (Id * 397) ^ Gen;
    public static bool operator ==(JobHandle a, JobHandle b) => a.Equals(b);
    public static bool operator !=(JobHandle a, JobHandle b) => !a.Equals(b);
    public override string ToString() => Id == 0 ? "job(none)" : $"job({Id - 1}#{Gen} {Status})";
}

public static partial class Jobs
{
    // ─────────────────────────────── public API ───────────────────────────────

    /// <summary>Background workers of the task graph (processors − 1, at most 15; <c>BDV_JOBS_GRAPH=n</c> overrides, else
    /// <c>BDV_JOBS</c>; 0 = every job runs inline on the thread that makes it runnable, for debugging). Separate from
    /// <see cref="Workers"/> (Jobs.For's frame-critical pool).</summary>
    public static int GraphWorkers => GInit();

    /// <summary>Run <paramref name="body"/>(<paramref name="state"/>) as a graph job once <paramref name="after"/> is complete.
    /// A cached delegate (static lambda / field) and an existing state object: no allocation.</summary>
    public static JobHandle Run(Action<object?> body, object? state = null, JobHandle after = default, JobPriority priority = JobPriority.Normal, JobSync sync = JobSync.None)
    {
        ArgumentNullException.ThrowIfNull(body);
        var deps = new DepList(after);
        return Schedule(KAction, body, state, null, 0, null, 0, 0, ref deps, priority, sync);
    }

    /// <summary>Run a struct job (copied into a per-type pool: no allocation, no closure) once <paramref name="after"/> is complete.</summary>
    public static JobHandle Run<T>(in T job, JobHandle after = default, JobPriority priority = JobPriority.Normal, JobSync sync = JobSync.None) where T : struct, IJob
    {
        GInit();
        var deps = new DepList(after);
        JobHandle h;
        bool queued;
        lock (_g)
        {
            int slot = StructRunner<T>.I.PutLocked(job);
            h = ScheduleLocked(KStruct, null, null, StructRunner<T>.I, slot, null, 0, 0, ref deps, priority, sync, out queued);
        }
        if (queued)
            WakeAfterRelease();
        return h;
    }

    /// <summary><see cref="For"/> as a graph job: <paramref name="body"/>(start, end) over [0, count) in chunks of
    /// <paramref name="grain"/>, every idle worker joining, once <paramref name="after"/> is complete; the handle completes when
    /// the last chunk finished. (Jobs.For blocks its caller; this does not.)</summary>
    public static JobHandle ScheduleFor(int count, int grain, Action<int, int> body, JobHandle after = default, JobPriority priority = JobPriority.Normal, JobSync sync = JobSync.None)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (grain < 1)
            grain = 1;
        var deps = new DepList(after);
        if (count <= 0)
            return Schedule(KBarrier, null, null, null, 0, null, 0, 1, ref deps, priority, sync);
        return Schedule(KFor, null, null, null, 0, body, count, grain, ref deps, priority, sync);
    }

    /// <summary>A handle that completes when every one of <paramref name="handles"/> did (a barrier: no work of its own).</summary>
    public static JobHandle Combine(JobHandle a, JobHandle b)
    {
        var d = new DepList(a, b);
        return Schedule(KBarrier, null, null, null, 0, null, 0, 1, ref d, JobPriority.High, JobSync.None);
    }
    /// <inheritdoc cref="Combine(JobHandle, JobHandle)"/>
    public static JobHandle Combine(JobHandle a, JobHandle b, JobHandle c)
    {
        var d = new DepList(a, b, c);
        return Schedule(KBarrier, null, null, null, 0, null, 0, 1, ref d, JobPriority.High, JobSync.None);
    }
    /// <inheritdoc cref="Combine(JobHandle, JobHandle)"/>
    public static JobHandle Combine(ReadOnlySpan<JobHandle> handles)
    {
        var d = new DepList(handles);
        return Schedule(KBarrier, null, null, null, 0, null, 0, 1, ref d, JobPriority.High, JobSync.None);
    }

    /// <summary>Done, cancelled or faulted (never blocks). <see cref="JobHandle.None"/> and recycled handles: true.</summary>
    public static bool IsDone(JobHandle h)
    {
        if (h.Id == 0)
            return true;
        var recs = _recs;
        int i = h.Id - 1;
        if ((uint)i >= (uint)recs.Length)
            return true;
        var r = recs[i];
        return Volatile.Read(ref r.Gen) != h.Gen || Volatile.Read(ref r.St) >= (int)JobStatus.Done;
    }

    public static JobStatus StatusOf(JobHandle h)
    {
        if (h.Id == 0)
            return JobStatus.None;
        var recs = _recs;
        int i = h.Id - 1;
        if ((uint)i >= (uint)recs.Length)
            return JobStatus.Done;
        var r = recs[i];
        int st = Volatile.Read(ref r.St);
        return Volatile.Read(ref r.Gen) != h.Gen ? JobStatus.Done : (JobStatus)st;
    }

    /// <summary>Wait for <paramref name="h"/>, helping: the waiting thread runs the job itself when it is queued, else queued jobs
    /// of equal or higher priority, else parks. Rethrows the job's exception as an <see cref="AggregateException"/> while its
    /// record is still known.</summary>
    public static void Wait(JobHandle h)
    {
        if (h.Id == 0)
            return;
        GInit();
        var r = _recs[h.Id - 1];
        int maxPrio = r.Gen == h.Gen ? r.Prio : (int)JobPriority.Low;
        var spin = new SpinWait();
        while (!IsDone(h))
        {
            if (TryRunSpecific(h))
                continue;
            if (TryRunOne(maxPrio, helping: true))
            {
                spin = default;
                continue;
            }
            if (!spin.NextSpinWillYield)
            {
                spin.SpinOnce(sleep1Threshold: -1);
                continue;
            }
            lock (_g)
            {
                if (IsDone(h))
                    break;
                _waiters++;
                Monitor.Wait(_g, 1);
                _waiters--;
            }
        }
        Exception? e = null;
        lock (_g)
        if (r.Gen == h.Gen && r.St == (int)JobStatus.Faulted)
            e = r.Error;
        if (e != null)
            throw new AggregateException("Jobs: a graph job threw", e);
    }

    /// <summary>Cancel <paramref name="h"/>: a job that has not started never runs (it completes as
    /// <see cref="JobStatus.Cancelled"/> at once, releasing its dependents); a running one sees
    /// <see cref="IsCancellationRequested"/> and completes as Cancelled. False when it was already complete.</summary>
    public static bool Cancel(JobHandle h)
    {
        if (h.Id == 0)
            return false;
        lock (_g)
        {
            var r = _recs[h.Id - 1];
            if (r.Gen != h.Gen || r.St >= (int)JobStatus.Done)
                return false;
            r.CancelReq = true;
            if (r.St == (int)JobStatus.Waiting || r.St == (int)JobStatus.Queued)
            {
                // a parallel-for already joined by a worker is Running, so a Queued one has run no chunk
                if (r.Kind == KStruct)
                    r.Runner!.DropLocked(r.RunnerSlot);
                FinishLocked(h.Id - 1, JobStatus.Cancelled);
            }
        }
        WakeAfterRelease();
        return true;
    }

    /// <summary>Inside a graph job's body: true once <see cref="Cancel"/> was called on it (long bodies poll it and return early).</summary>
    public static bool IsCancellationRequested
    {
        get
        {
            int i = t_cur - 1;
            if (i < 0)
                return false;
            var r = _recs[i];
            return r.Gen == t_curGen && Volatile.Read(ref r.CancelReq);
        }
    }

    /// <summary>Run <paramref name="callback"/>(state) on the main thread once <paramref name="h"/> completed (at the next
    /// <see cref="PumpMain"/>; already complete → queued for it now).</summary>
    public static void OnComplete(JobHandle h, Action<object?> callback, object? state = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        GInit();
        lock (_g)
        {
            if (h.Id == 0 || _recs[h.Id - 1].Gen != h.Gen || _recs[h.Id - 1].St >= (int)JobStatus.Done)
            {
                PushMainLocked(callback, state);
                return;
            }
            var r = _recs[h.Id - 1];
            int c = AllocCbLocked();
            _cbFn[c] = callback;
            _cbState[c] = state;
            _cbNext[c] = r.FirstCb;
            r.FirstCb = c;
        }
    }

    /// <summary>Run the main-thread completions queued so far (<see cref="OnComplete"/>). The engine calls it at every
    /// <see cref="EngineFrame.Begin"/>; a game or server loop without an engine frame calls it itself. Returns how many ran.</summary>
    public static int PumpMain()
    {
        if (_mainCount == 0)
            return 0;
        int n;
        Action<object?>?[] fns;
        object?[] sts;
        lock (_g)
        {
            n = _mainCount;
            if (n == 0)
                return 0;
            // swap the double buffer: callbacks queued by the ones we run land in the other one
            fns = _mainFn;
            sts = _mainState;
            _mainFn = _mainFn2;
            _mainState = _mainState2;
            _mainFn2 = fns;
            _mainState2 = sts;
            _mainCount = 0;
        }
        for (int i = 0; i < n; i++)
        {
            var f = fns[i]!;
            var s = sts[i];
            fns[i] = null;
            sts[i] = null;
            try
            {
                f(s);
            }
            catch (Exception e) { ReportFault("main-thread completion", e); }
        }
        Interlocked.Add(ref MainCallbacks, n);
        return n;
    }

    /// <summary>Wait until every job scheduled with <paramref name="sync"/> so far is complete, helping run High / Normal jobs
    /// (jobs with a sync point are queued at Normal priority or higher). The engine calls it at its frame phases.</summary>
    public static void Sync(JobSync sync)
    {
        if (sync == JobSync.None || _syncPending[(int)sync] == 0)
            return;
        var spin = new SpinWait();
        while (Volatile.Read(ref _syncPending[(int)sync]) > 0)
        {
            if (TryRunOne((int)JobPriority.Normal, helping: true))
            {
                spin = default;
                continue;
            }
            if (!spin.NextSpinWillYield)
            {
                spin.SpinOnce(sleep1Threshold: -1);
                continue;
            }
            lock (_g)
            {
                if (_syncPending[(int)sync] == 0)
                    break;
                _waiters++;
                Monitor.Wait(_g, 1);
                _waiters--;
            }
        }
    }

    /// <summary>Statistics: graph jobs scheduled / executed (bodies run) / run by waiting threads / cancelled / faulted, main
    /// completions run.</summary>
    public static long Scheduled, Executed, Helped, CancelledJobs, Faults, MainCallbacks;
    /// <summary>Graph jobs not complete yet (waiting + queued + running).</summary>
    public static int Pending => Volatile.Read(ref _pending);
    /// <summary>Records in the pool (grows only while the number of jobs in flight grows: warm-up).</summary>
    public static int GraphCapacity => _recs.Length;
    /// <summary>Graph worker threads alive now.</summary>
    public static int GraphAlive => Volatile.Read(ref _gAlive);
    /// <summary>The last exception a graph job threw (also logged: the first 8).</summary>
    public static Exception? LastFault;

    /// <summary>The parked graph workers exit now (the next job starts new ones).</summary>
    public static void StopGraphWorkers()
    {
        lock (_gInitLock)
        {
            _gGen++;
            int n = _gAlive;
            if (n > 0)
                _gGo?.Release(n);
        }
    }

    // ─────────────────────────────── internals ───────────────────────────────

    private const byte KAction = 0, KStruct = 1, KFor = 2, KBarrier = 3;

    private sealed class Rec
    {
        public int Gen;              // bumped when the record is reused (handles to the old job then read Done)
        public int St;               // JobStatus (written under _g)
        public int Pending;          // unfinished dependencies (under _g)
        public byte Kind, Prio, Sync;
        public Action<object?>? Body; public object? State;
        public IStructRunner? Runner; public int RunnerSlot;
        public Action<int, int>? ForBody; public int Count, Grain, Chunks, NextChunk, DoneChunks;
        public int FirstEdge = -1, FirstCb = -1;
        public bool CancelReq;
        public Exception? Error;
    }

    private interface IStructRunner
    {
        void Run(int slot); void DropLocked(int slot);
    }
    private sealed class StructRunner<T> : IStructRunner where T : struct, IJob
    {
        public static readonly StructRunner<T> I = new();
        private T[] _items = new T[16];
        private int[] _free = new int[16];
        private int _freeCount, _used;
        public int PutLocked(in T job)
        {
            int s;
            if (_freeCount > 0)
                s = _free[--_freeCount];
            else
            {
                if (_used == _items.Length)
                {
                    Array.Resize(ref _items, _items.Length * 2);
                    Array.Resize(ref _free, _items.Length);
                }
                s = _used++;
            }
            _items[s] = job;
            return s;
        }
        public void Run(int slot)
        {
            T job;
            lock (_g)
            {
                job = _items[slot];
                DropLocked(slot);
            }
            job.Execute();
        }
        public void DropLocked(int slot)
        {
            _items[slot] = default;
            _free[_freeCount++] = slot;
        }
    }

    // up to 3 dependencies inline, or a span (Combine)
    private ref struct DepList
    {
        public JobHandle A, B, C; public int N; public ReadOnlySpan<JobHandle> Span;
        public DepList(JobHandle a)
        {
            A = a;
            N = a.Id != 0 ? 1 : 0;
            if (N == 0)
                A = default;
            Span = default;
            B = C = default;
        }
        public DepList(JobHandle a, JobHandle b)
        {
            A = a;
            B = b;
            C = default;
            N = 2;
            Span = default;
        }
        public DepList(JobHandle a, JobHandle b, JobHandle c)
        {
            A = a;
            B = b;
            C = c;
            N = 3;
            Span = default;
        }
        public DepList(ReadOnlySpan<JobHandle> s)
        {
            A = B = C = default;
            N = -1;
            Span = s;
        }
        public readonly int Count => N >= 0 ? N : Span.Length;
        public readonly JobHandle this[int i] => N >= 0 ? (i == 0 ? A : i == 1 ? B : C) : Span[i];
    }

    private static readonly object _g = new();          // the graph's one lock (critical sections are a few dozen instructions)
    private static Rec[] _recs = Array.Empty<Rec>();
    private static int[] _freeRing = Array.Empty<int>();  // FIFO of free record slots (a completed job's status stays readable for a while)
    private static int _freeHead, _freeCount;
    // dependents: edge pool (from record → dependent slot)
    private static int[] _edgeTo = new int[256], _edgeNext = new int[256], _edgeGen = new int[256];   // gen: a dependent finished early (cancelled) is skipped
    private static int _edgeFree = -1, _edgeUsed;
    // main-thread completions attached to records
    private static Action<object?>?[] _cbFn = new Action<object?>?[64];
    private static object?[] _cbState = new object?[64];
    private static int[] _cbNext = new int[64];
    private static int _cbFree = -1, _cbUsed;
    // the main-thread queue (double-buffered)
    private static Action<object?>?[] _mainFn = new Action<object?>?[64], _mainFn2 = new Action<object?>?[64];
    private static object?[] _mainState = new object?[64], _mainState2 = new object?[64];
    private static volatile int _mainCount;
    // ready queues per priority: ring buffers of (slot | gen << 32)
    private static readonly long[][] _q = { new long[256], new long[256], new long[256] };
    private static readonly int[] _qHead = new int[3], _qCount = new int[3];
    private static readonly int[] _syncPending = new int[3];
    private static int _pending, _waiters;
    // the job a thread runs now (IsCancellationRequested)
    [ThreadStatic] private static int t_cur, t_curGen;
    [ThreadStatic] private static int t_qos;

    // workers
    private static int _gWorkers = -1, _gAlive, _gIdle, _gGen, _gSpawned;
    private static readonly object _gInitLock = new();
    private static SemaphoreSlim? _gGo;
    private static volatile bool _gUnloading;
    private static int _faultLogs;

    private static int GInit()
    {
        if (_gWorkers >= 0)
            return _gWorkers;
        lock (_gInitLock)
        {
            if (_gWorkers >= 0)
                return _gWorkers;
            int n = Math.Clamp(Environment.ProcessorCount - 1, 0, 15);
            if (int.TryParse(Environment.GetEnvironmentVariable("BDV_JOBS"), out int env))
                n = Math.Clamp(env, 0, 63);
            if (int.TryParse(Environment.GetEnvironmentVariable("BDV_JOBS_GRAPH"), out int genv))
                n = Math.Clamp(genv, 0, 63);
            lock (_g)
            {
                if (_recs.Length == 0)
                    GrowRecsLocked(256);
            }
            _gGo = new SemaphoreSlim(0, int.MaxValue);
            var alc = AssemblyLoadContext.GetLoadContext(typeof(Jobs).Assembly);
            if (alc is { IsCollectible: true })
                alc.Unloading += static _ => { _gUnloading = true; StopGraphWorkers(); };
            // frame phases: completions before the game's tick, sync points (the engine's frame hooks are this assembly's own
            // events: no process-wide subscription)
            EngineFrame.Begin += OnFrameBegin;
            EngineFrame.End += OnFrameEnd;
            Volatile.Write(ref _gWorkers, n);
            return n;
        }
    }

    private static void OnFrameBegin()
    {
        Sync(JobSync.NextFrame);
        PumpMain();
    }
    private static void OnFrameEnd() => Sync(JobSync.FrameEnd);

    private static void GrowRecsLocked(int to)
    {
        int old = _recs.Length;
        var recs = new Rec[to];
        Array.Copy(_recs, recs, old);
        for (int i = old; i < to; i++)
            recs[i] = new Rec();
        // the free FIFO: keep its order, then the new slots
        var ring = new int[to];
        for (int k = 0; k < _freeCount; k++)
            ring[k] = _freeRing[(_freeHead + k) % _freeRing.Length];
        for (int i = old; i < to; i++)
            ring[_freeCount++] = i;
        _freeRing = ring;
        _freeHead = 0;
        Volatile.Write(ref _recs, recs);
    }

    private static int AllocRecLocked()
    {
        // keep at least half the pool free: a completed job's status stays readable until ~half the pool cycled
        if (_freeCount <= _recs.Length / 2)
            GrowRecsLocked(_recs.Length * 2);
        int slot = _freeRing[_freeHead];
        _freeHead = (_freeHead + 1) % _freeRing.Length;
        _freeCount--;
        var r = _recs[slot];
        Volatile.Write(ref r.Gen, r.Gen + 1);
        r.St = (int)JobStatus.Waiting;
        r.Pending = 0;
        r.FirstEdge = -1;
        r.FirstCb = -1;
        r.CancelReq = false;
        r.Error = null;
        r.NextChunk = 0;
        r.DoneChunks = 0;
        return slot;
    }

    private static void FreeRecLocked(int slot)
    {
        var r = _recs[slot];
        r.Body = null;
        r.State = null;
        r.ForBody = null;
        r.Runner = null;   // status + error stay (readable until reuse)
        _freeRing[(_freeHead + _freeCount) % _freeRing.Length] = slot;
        _freeCount++;
    }

    private static JobHandle Schedule(byte kind, Action<object?>? body, object? state, IStructRunner? runner, int runnerSlot,
        Action<int, int>? forBody, int count, int grain, ref DepList deps, JobPriority prio, JobSync sync)
    {
        GInit();
        JobHandle h;
        bool queued;
        lock (_g)
            h = ScheduleLocked(kind, body, state, runner, runnerSlot, forBody, count, grain, ref deps, prio, sync, out queued);
        if (queued)
            WakeAfterRelease();
        return h;
    }

    private static JobHandle ScheduleLocked(byte kind, Action<object?>? body, object? state, IStructRunner? runner, int runnerSlot,
        Action<int, int>? forBody, int count, int grain, ref DepList deps, JobPriority prio, JobSync sync, out bool queued)
    {
        if (_recs.Length == 0)
            GrowRecsLocked(256);
        if (sync != JobSync.None && prio == JobPriority.Low)
            prio = JobPriority.Normal;   // sync points help High/Normal only
        int slot = AllocRecLocked();
        var r = _recs[slot];
        r.Kind = kind;
        r.Prio = (byte)prio;
        r.Sync = (byte)sync;
        r.Body = body;
        r.State = state;
        r.Runner = runner;
        r.RunnerSlot = runnerSlot;
        r.ForBody = forBody;
        r.Count = count;
        r.Grain = grain;
        r.Chunks = kind == KFor ? (count + grain - 1) / grain : 0;
        int pend = 0;
        for (int i = 0, n = deps.Count; i < n; i++)
        {
            var d = deps[i];
            if (d.Id == 0)
                continue;
            var dr = _recs[d.Id - 1];
            if (dr.Gen != d.Gen || dr.St >= (int)JobStatus.Done)
                continue;
            int e = AllocEdgeLocked();
            _edgeTo[e] = slot;
            _edgeGen[e] = r.Gen;
            _edgeNext[e] = dr.FirstEdge;
            dr.FirstEdge = e;
            pend++;
        }
        r.Pending = pend;
        _pending++;
        Scheduled++;
        if (sync != JobSync.None)
            _syncPending[(int)sync]++;
        queued = false;
        if (pend == 0)
        {
            if (kind == KBarrier)
                FinishLocked(slot, JobStatus.Done);
            else
            {
                EnqueueLocked(slot);
                queued = true;
            }
        }
        return new JobHandle(slot + 1, r.Gen);
    }

    private static int AllocEdgeLocked()
    {
        if (_edgeFree >= 0)
        {
            int e = _edgeFree;
            _edgeFree = _edgeNext[e];
            return e;
        }
        if (_edgeUsed == _edgeTo.Length)
        {
            Array.Resize(ref _edgeTo, _edgeTo.Length * 2);
            Array.Resize(ref _edgeNext, _edgeTo.Length);
            Array.Resize(ref _edgeGen, _edgeTo.Length);
        }
        return _edgeUsed++;
    }

    private static int AllocCbLocked()
    {
        if (_cbFree >= 0)
        {
            int c = _cbFree;
            _cbFree = _cbNext[c];
            return c;
        }
        if (_cbUsed == _cbFn.Length)
        {
            Array.Resize(ref _cbFn, _cbFn.Length * 2);
            Array.Resize(ref _cbState, _cbFn.Length);
            Array.Resize(ref _cbNext, _cbFn.Length);
        }
        return _cbUsed++;
    }

    private static void PushMainLocked(Action<object?> fn, object? state)
    {
        int n = _mainCount;
        if (n == _mainFn.Length)
        {
            Array.Resize(ref _mainFn, n * 2);
            Array.Resize(ref _mainState, n * 2);
            Array.Resize(ref _mainFn2, n * 2);
            Array.Resize(ref _mainState2, n * 2);
        }
        _mainFn[n] = fn;
        _mainState[n] = state;
        _mainCount = n + 1;
    }

    private static void EnqueueLocked(int slot)
    {
        var r = _recs[slot];
        r.St = (int)JobStatus.Queued;
        long entry = (uint)slot | ((long)r.Gen << 32);
        int p = r.Prio;
        // a parallel-for is queued once per helper it can use: every worker that pops it joins the chunk claiming
        int copies = r.Kind == KFor ? Math.Clamp(r.Chunks, 1, Math.Max(1, _gWorkers)) : 1;
        for (int k = 0; k < copies; k++)
        {
            var q = _q[p];
            if (_qCount[p] == q.Length)
            {
                var nq = new long[q.Length * 2];
                for (int i = 0; i < _qCount[p]; i++)
                    nq[i] = q[(_qHead[p] + i) % q.Length];
                _q[p] = q = nq;
                _qHead[p] = 0;
            }
            q[(_qHead[p] + _qCount[p]) % q.Length] = entry;
            _qCount[p]++;
        }
        Interlocked.Add(ref _wakeWanted, copies);
    }
    private static int _wakeWanted;

    /// <summary>After releasing the lock: wake parked workers for the jobs queued (Dekker with the worker's idle announce).</summary>
    private static void WakeAfterRelease(bool selfTakesOne = false)
    {
        if (_gWorkers == 0)
        {
            DrainInline();
            return;
        }
        if (!_gUnloading && Volatile.Read(ref _gAlive) < _gWorkers)
            GSpawn();
        Interlocked.MemoryBarrier();
        int idle = Volatile.Read(ref _gIdle);
        if (idle <= 0)
        {
            Volatile.Write(ref _wakeWanted, 0);
            return;
        }
        int want = Interlocked.Exchange(ref _wakeWanted, 0);
        // a worker that just finished a job pops the next one itself: wake others only for the rest (a chain hops without a wake-up)
        if (selfTakesOne && --want <= 0)
            return;
        int give = Math.Min(Math.Max(want, 1), idle) - _gGo!.CurrentCount;
        if (give > 0)
            _gGo.Release(give);
    }

    // BDV_JOBS_GRAPH=0: everything runnable runs on the caller, in queue order
    [ThreadStatic] private static bool t_draining;
    private static void DrainInline()
    {
        if (t_draining)
            return;
        t_draining = true;
        try
        {
            while (TryRunOne((int)JobPriority.Low, helping: false))
            {
            }
        }
        finally { t_draining = false; }
    }

    /// <summary>Pop the most urgent queued entry with priority ≤ <paramref name="maxPrio"/> and run it. False when none.</summary>
    private static bool TryRunOne(int maxPrio, bool helping)
    {
        int slot;
        int gen;
        lock (_g)
        {
            if (!PopLocked(maxPrio, out slot, out gen))
                return false;
        }
        Execute(slot, gen, helping);
        return true;
    }

    /// <summary>Under the lock: dequeue the first live entry (stale entries of cancelled / already-claimed jobs are skipped).
    /// Marks a single job Running; a parallel-for becomes Running and stays claimable until its chunks run out.</summary>
    private static bool PopLocked(int maxPrio, out int slot, out int gen)
    {
        for (int p = 0; p <= maxPrio; p++)
        {
            var q = _q[p];
            while (_qCount[p] > 0)
            {
                long e = q[_qHead[p]];
                _qHead[p] = (_qHead[p] + 1) % q.Length;
                _qCount[p]--;
                slot = (int)(uint)e;
                gen = (int)(e >> 32);
                var r = _recs[slot];
                if (r.Gen != gen)
                    continue;
                if (r.Kind == KFor)
                {
                    if (r.St == (int)JobStatus.Queued)
                        r.St = (int)JobStatus.Running;
                    if (r.St != (int)JobStatus.Running || Volatile.Read(ref r.NextChunk) >= r.Chunks)
                        continue;
                    return true;
                }
                if (r.St != (int)JobStatus.Queued)
                    continue;
                r.St = (int)JobStatus.Running;
                return true;
            }
        }
        slot = gen = 0;
        return false;
    }

    /// <summary>The awaited job itself, when it is queued (or a parallel-for with chunks left): claim it and run it here.</summary>
    private static bool TryRunSpecific(JobHandle h)
    {
        int slot = h.Id - 1;
        lock (_g)
        {
            var r = _recs[slot];
            if (r.Gen != h.Gen)
                return false;
            if (r.Kind == KFor)
            {
                if (r.St == (int)JobStatus.Queued)
                    r.St = (int)JobStatus.Running;
                if (r.St != (int)JobStatus.Running || Volatile.Read(ref r.NextChunk) >= r.Chunks)
                    return false;
            }
            else
            {
                if (r.St != (int)JobStatus.Queued)
                    return false;
                r.St = (int)JobStatus.Running;   // its queue entry is now stale
            }
        }
        Execute(slot, h.Gen, helping: true);
        return true;
    }

    private static void Execute(int slot, int gen, bool helping)
    {
        var r = _recs[slot];
        int prevCur = t_cur, prevGen = t_curGen;
        t_cur = slot + 1;
        t_curGen = gen;
        if (!helping)
            SetQos(r.Prio);
        bool finish = true;
        try
        {
            switch (r.Kind)
            {
                case KAction:
                    r.Body!(r.State);
                    Interlocked.Increment(ref Executed);
                    break;
                case KStruct:
                    r.Runner!.Run(r.RunnerSlot);
                    Interlocked.Increment(ref Executed);
                    break;
                case KFor:
                    {
                        var body = r.ForBody!;
                        int count = r.Count, grain = r.Grain, chunks = r.Chunks;
                        finish = false;
                        while (true)
                        {
                            int c = Interlocked.Increment(ref r.NextChunk) - 1;
                            if (c >= chunks)
                                break;
                            int i0 = c * grain, i1 = Math.Min(count, i0 + grain);
                            if (!Volatile.Read(ref r.CancelReq))
                                try
                                {
                                    body(i0, i1);
                                }
                                catch (Exception ex) { Interlocked.CompareExchange(ref r.Error, ex, null); }
                            if (Interlocked.Increment(ref r.DoneChunks) == chunks)
                            {
                                finish = true;
                                Interlocked.Increment(ref Executed);
                            }
                        }
                        break;
                    }
            }
        }
        catch (Exception ex) { r.Error ??= ex; }
        finally { t_cur = prevCur; t_curGen = prevGen; }
        if (helping)
            Interlocked.Increment(ref Helped);
        if (!finish)
            return;
        if (r.Error != null)
            ReportFault("graph job", r.Error);
        lock (_g)
            FinishLocked(slot, r.Error != null ? JobStatus.Faulted : r.CancelReq ? JobStatus.Cancelled : JobStatus.Done);
        WakeAfterRelease(selfTakesOne: !helping && t_inJob);
    }

    /// <summary>Complete a record: status, dependents released (barriers and cancelled waiters complete in turn: a worklist),
    /// completions to the main queue, sync counters, the record freed, waiters woken.</summary>
    private static void FinishLocked(int slot0, JobStatus status0)
    {
        Span<int> work = stackalloc int[64];
        int top = 0;
        work[top++] = slot0;
        var statusFirst = status0;
        List<int>? spill = null;
        while (top > 0 || spill is { Count: > 0 })
        {
            int slot;
            if (top > 0)
                slot = work[--top];
            else
            {
                slot = spill![^1];
                spill.RemoveAt(spill.Count - 1);
            }
            var r = _recs[slot];
            JobStatus st = statusFirst != JobStatus.None ? statusFirst : r.CancelReq ? JobStatus.Cancelled : JobStatus.Done;
            statusFirst = JobStatus.None;   // (the first item is slot0; the rest are released barriers / cancelled waiters)
            Volatile.Write(ref r.St, (int)st);
            if (st == JobStatus.Cancelled)
                CancelledJobs++;
            else if (st == JobStatus.Faulted)
            {
                Faults++;
            }
            for (int e = r.FirstEdge; e >= 0;)
            {
                int to = _edgeTo[e], next = _edgeNext[e], egen = _edgeGen[e];
                _edgeNext[e] = _edgeFree;
                _edgeFree = e;
                var d = _recs[to];
                if (d.Gen == egen && --d.Pending == 0 && d.St == (int)JobStatus.Waiting)
                {
                    if (d.Kind == KBarrier || d.CancelReq)
                    {
                        if (d.Kind == KStruct && d.CancelReq)
                            d.Runner!.DropLocked(d.RunnerSlot);
                        if (top < work.Length)
                            work[top++] = to;
                        else
                            (spill ??= new List<int>()).Add(to);
                    }
                    else
                        EnqueueLocked(to);
                }
                e = next;
            }
            r.FirstEdge = -1;
            for (int c = r.FirstCb; c >= 0;)
            {
                int next = _cbNext[c];
                PushMainLocked(_cbFn[c]!, _cbState[c]);
                _cbFn[c] = null;
                _cbState[c] = null;
                _cbNext[c] = _cbFree;
                _cbFree = c;
                c = next;
            }
            r.FirstCb = -1;
            if (r.Sync != 0)
                _syncPending[r.Sync]--;
            _pending--;
            FreeRecLocked(slot);
        }
        if (_waiters > 0)
            Monitor.PulseAll(_g);
    }

    private static void ReportFault(string what, Exception e)
    {
        LastFault = e;
        if (Interlocked.Increment(ref _faultLogs) <= 8)
            Console.Error.WriteLine($"[jobs] {what} threw: {e}");
    }

    private static void SetQos(int prio)
    {
        int want = prio == (int)JobPriority.Low ? (int)QosClass.Utility : (int)QosClass.UserInitiated;
        if (t_qos == want)
            return;
        t_qos = want;
        ThreadQos.Set((QosClass)want);
    }

    private static void GSpawn()
    {
        lock (_gInitLock)
            while (_gAlive < _gWorkers)
            {
                _gAlive++;
                int gen = _gGen;
                string name = "bdv-graph-" + (_gSpawned++ % 64);
                // [wyrdmark-nav] a native thread on macOS: SetQos (Low → Utility, Normal / High → UserInitiated) only applies there
                // (a .NET thread refuses QoS with EPERM: every graph worker ran at the default class whatever the priority)
                if (!ThreadQos.StartNative(name, QosClass.UserInitiated, () => GraphWorkerLoop(gen)))
                {
                    var t = new Thread(() => GraphWorkerLoop(gen)) { IsBackground = true, Name = name };
                    t.Start();
                }
            }
    }

    private static void GraphWorkerLoop(int gen)
    {
        t_qos = (int)ThreadQos.Current;   // [wyrdmark-nav] what this thread really runs at (a native one starts at UserInitiated)
        t_inJob = true;   // a Jobs.For from inside a graph job runs inline (its pool serves the frame)
        while (true)
        {
            if (Volatile.Read(ref _gGen) != gen)
                break;
            if (TryRunOne((int)JobPriority.Low, helping: false))
                continue;
            Interlocked.Increment(ref _gIdle);
            // re-check after announcing idle (a producer reads _gIdle after its push: one of the two sees the other)
            if (TryRunOne((int)JobPriority.Low, helping: false))
            {
                Interlocked.Decrement(ref _gIdle);
                continue;
            }
            bool got = _gGo!.Wait(IdleExitMs);
            Interlocked.Decrement(ref _gIdle);
            if (Volatile.Read(ref _gGen) != gen)
                break;
            if (!got)
            {
                bool empty;
                lock (_g)
                    empty = _qCount[0] + _qCount[1] + _qCount[2] == 0;
                if (empty)
                    break;
            }
        }
        lock (_gInitLock)
            _gAlive--;
    }
}

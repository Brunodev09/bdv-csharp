// [malleus-crows] Jobs: an allocation-free parallel-for on persistent worker threads, for per-frame data-parallel work.
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace BdvEngine;

/// <summary>
/// [malleus-crows] Allocation-free data-parallel loops for per-frame work (flocking, crowd steering, particle integration,
/// culling lists): <c>Jobs.For(count, grain, body)</c> splits [0, count) into chunks of <paramref name="grain"/> items and runs
/// <c>body(start, end)</c> for each chunk on the calling thread plus a pool of persistent background workers, and returns when
/// every chunk is done. Unlike <c>Parallel.For</c> it allocates nothing per call when <c>body</c> is a cached delegate (a
/// static lambda or a delegate stored in a field), so it can run every frame on a hot path.
///
/// <code>
/// static readonly Action&lt;int, int&gt; _step = (i0, i1) => { for (int i = i0; i &lt; i1; i++) Integrate(i); };   // cached once
/// Jobs.For(birds, 128, _step);            // every frame: no garbage
/// </code>
///
/// <para>Rules: the body must be thread-safe (write only to the items of its own chunk; read shared data that nothing writes
/// during the call). A call from inside a body, or while another thread's call is running, runs serially on the caller (no
/// deadlock, same result). Work below <see cref="MinParallel"/> items, or with a single chunk, runs inline. The first exception
/// thrown by a body is rethrown on the caller after all chunks finished.</para>
/// <para>Scheduling: the caller claims chunks itself and never waits for a worker that has not woken yet (a late worker finds
/// the job closed and parks again, or joins the job open then); a worker preempted inside a chunk is still waited for — per-frame
/// loops of cheap items use <see cref="JobSite"/>, which measures and falls back to serial. Idle workers exit after
/// <see cref="IdleExitMs"/>. <see cref="Workers"/> background threads (processors − 1, at most 15;
/// <c>BDV_JOBS=n</c> overrides, 0 = always serial) start on first use. Gate: <c>tools/check_jobs.cs</c>. Doc:
/// docs/native/jobs.md.</para>
/// </summary>
public static partial class Jobs   // [wyrdmark-streaming] partial: the task graph (handles, dependencies, priorities) is Jobs.Graph.cs
{
    /// <summary>Calls with fewer items than this run inline on the caller.</summary>
    public static int MinParallel = 64;
    /// <summary>Background worker threads (the caller is the extra one).</summary>
    public static int Workers => Init();
    /// <summary>Calls that ran on the workers / inline, and chunks the workers (not the caller) ran — statistics.</summary>
    public static long ParallelCalls, InlineCalls, WorkerChunks;

    private static int _workers = -1;
    private static readonly object _initLock = new();
    private static SemaphoreSlim? _go;
    // the open job: written by the caller before it opens the job, read by workers after they entered it
    private static Action<int, int>? _body;
    private static int _count, _grain, _chunks;
    private static int _next;
    private static int _open, _entered;
    private static Exception? _error;
    private static int _busy;
    [ThreadStatic] private static bool t_inJob;

    private static int Init()
    {
        if (_workers >= 0)
            return _workers;
        lock (_initLock)
        {
            if (_workers >= 0)
                return _workers;
            int n = Math.Clamp(Environment.ProcessorCount - 1, 0, 15);
            if (int.TryParse(Environment.GetEnvironmentVariable("BDV_JOBS"), out int env))
                n = Math.Clamp(env, 0, 63);
            _go = new SemaphoreSlim(0, int.MaxValue);
            // a hot-reloaded engine (live host): its workers exit as soon as its load context unloads, so parked threads never
            // keep the old run alive
            var alc = AssemblyLoadContext.GetLoadContext(typeof(Jobs).Assembly);
            if (alc is { IsCollectible: true })
                alc.Unloading += static _ => { _unloading = true; StopWorkers(); };
            _workers = n;
            return n;
        }
    }

    /// <summary>Run <paramref name="body"/>(start, end) over [0, <paramref name="count"/>) in chunks of <paramref name="grain"/>
    /// items, in parallel; returns when every chunk is done.</summary>
    public static void For(int count, int grain, Action<int, int> body)
    {
        if (count <= 0)
            return;
        if (grain < 1)
            grain = 1;
        int chunks = (count + grain - 1) / grain;
        int workers = Init();
        if (workers > 0 && !_unloading && Volatile.Read(ref _alive) < workers)
            Spawn(workers);
        if (chunks <= 1 || count < MinParallel || workers == 0 || _unloading || t_inJob || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            Interlocked.Increment(ref InlineCalls);
            body(0, count);
            return;
        }
        try
        {
            _body = body;
            _count = count;
            _grain = grain;
            _chunks = chunks;
            _error = null;
            Volatile.Write(ref _next, 0);
            Interlocked.Exchange(ref _open, 1);            // publishes the fields above (full fence)
            int want = Math.Min(workers, chunks - 1);
            int give = Math.Min(want, workers - _go!.CurrentCount);   // permits already pending wake workers too
            if (give > 0)
                _go.Release(give);
            t_inJob = true;
            try
            {
                RunChunks(false);
            }
            finally { t_inJob = false; }
            // every chunk is claimed: close the job, then wait only for workers that are inside it (finishing a chunk)
            Interlocked.Exchange(ref _open, 0);
            var sw = new SpinWait();
            while (Volatile.Read(ref _entered) != 0)
                sw.SpinOnce(sleep1Threshold: -1);
            Interlocked.Increment(ref ParallelCalls);
            var e = _error;
            _body = null;
            _error = null;
            if (e != null)
                throw new AggregateException("Jobs.For: a chunk threw", e);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    /// <summary>The number of chunks <see cref="For"/> splits <paramref name="count"/> items into with <paramref name="grain"/>
    /// (callers that keep one partial result per chunk index <c>start / grain</c>).</summary>
    public static int Chunks(int count, int grain) => count <= 0 ? 0 : (count + Math.Max(1, grain) - 1) / Math.Max(1, grain);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunChunks(bool worker)
    {
        var body = _body;
        if (body == null)
            return;
        int count = _count, grain = _grain, chunks = _chunks;
        while (true)
        {
            int c = Interlocked.Increment(ref _next) - 1;
            if (c >= chunks)
                return;
            int i0 = c * grain, i1 = Math.Min(count, i0 + grain);
            try
            {
                body(i0, i1);
            }
            catch (Exception ex) { Interlocked.CompareExchange(ref _error, ex, null); }
            if (worker)
                Interlocked.Increment(ref WorkerChunks);
        }
    }

    /// <summary>A worker parked this long without a job exits (and is started again by the next call): an idle engine keeps
    /// no threads, and a hot-reloaded engine assembly is not kept alive by its workers.</summary>
    public static int IdleExitMs = 4000;
    private static int _alive, _spawned, _gen;
    private static volatile bool _unloading;
    private static void Spawn(int workers)
    {
        lock (_initLock)
            while (_alive < workers)
            {
                _alive++;
                int gen = _gen;
                string name = "bdv-job-" + (_spawned++ % 64);
                // [wyrdmark-nav] the frame's parallel-for workers at QoS UserInitiated (a native thread on macOS: .NET threads refuse
                // QoS, and Thread.Priority does nothing there); elsewhere the AboveNormal thread as before
                if (!ThreadQos.StartNative(name, QosClass.UserInitiated, () => WorkerLoop(gen)))
                {
                    var t = new Thread(() => WorkerLoop(gen)) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
                    t.Start();
                }
            }
    }
    /// <summary>Worker threads alive now (≤ <see cref="Workers"/>).</summary>
    public static int Alive => Volatile.Read(ref _alive);

    /// <summary>The parked workers exit now instead of after <see cref="IdleExitMs"/> (the next call starts new ones). Called by
    /// itself when the engine's collectible load context unloads (a live host's run ends): the old run is not kept alive by
    /// parked threads.</summary>
    public static void StopWorkers()
    {
        lock (_initLock)
        {
            _gen++;
            int n = _alive;
            if (n > 0)
                _go?.Release(n);
        }
    }

    private static void WorkerLoop(int gen)
    {
        t_inJob = true;   // a body that calls For runs it inline
        while (true)
        {
            if (!_go!.Wait(IdleExitMs) || Volatile.Read(ref _gen) != gen)
            {
                lock (_initLock)
                    _alive--;
                return;
            }
            // enter the open job (Dekker handshake with the caller's close: one of the two sees the other)
            if (Volatile.Read(ref _open) == 0)
                continue;
            Interlocked.Increment(ref _entered);
            if (Volatile.Read(ref _open) == 0)
            {
                Interlocked.Decrement(ref _entered);
                continue;
            }
            try
            {
                RunChunks(true);
            }
            finally { Interlocked.Decrement(ref _entered); }
        }
    }
}

/// <summary>
/// [malleus-crows] An adaptive call site for <see cref="Jobs.For"/>: it runs the loop serially or in parallel, whichever the
/// measurements say is faster here, now. A parallel call is only as fast as its slowest worker: on a busy machine a worker
/// that was preempted inside a chunk makes the caller wait for the scheduler (milliseconds), so per-frame loops of cheap items
/// can lose to the plain loop. The site keeps an estimate of the serial cost per item (every serial run updates it), runs in
/// parallel when <see cref="MinItems"/> is reached, and when a parallel run took longer than the serial estimate × <see
/// cref="Slack"/> (+ <see cref="SlackMs"/>) it backs off to serial for 1, 2, 4 … 64 s; a parallel run that pays resets the
/// back-off. Allocation-free.
/// <code>
/// static readonly JobSite _site = new("crows.kinematics") { MinItems = 256 };
/// _site.For(n, 96, _body);      // every frame
/// </code>
/// </summary>
public sealed class JobSite
{
    public readonly string Name;
    /// <summary>Fewer items always run serially.</summary>
    public int MinItems = 256;
    /// <summary>A parallel run is "slow" past serial estimate × Slack + SlackMs.</summary>
    public double Slack = 1.25, SlackMs = 0.15;
    /// <summary>Estimated serial cost (ms per item, exponential average of the serial runs; seeded by the first one).</summary>
    public double SerialMsPerItem = -1;
    /// <summary>Last measured parallel cost (ms per item).</summary>
    public double ParallelMsPerItem = -1;
    public bool LastParallel
    {
        get; private set;
    }
    public double LastMs
    {
        get; private set;
    }
    public long Runs, ParallelRuns, Backoffs;
    private double _backoffUntil, _backoffS = 1; private long _serialRuns;
    private static readonly double TickMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    public JobSite(string name)
    {
        Name = name;
    }

    /// <summary>True while the site runs serially because parallel runs did not pay.</summary>
    public bool BackedOff => Now() < _backoffUntil;
    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() * TickMs;

    public void For(int count, int grain, Action<int, int> body)
    {
        if (count <= 0)
            return;
        Runs++;
        double t0 = Now();
        bool par = count >= MinItems && Jobs.Workers > 0 && t0 >= _backoffUntil && SerialMsPerItem >= 0;   // the first big run is serial: it seeds the estimate
        if (par)
            Jobs.For(count, grain, body);
        else
            body(0, count);
        double ms = Now() - t0;
        LastParallel = par;
        LastMs = ms;
        if (!par)
        {
            double per = ms / count;
            if (_serialRuns++ == 0)
                return;   // the first run pays the JIT: not a sample
            // asymmetric average: the serial cost is stable and its outliers are upward (preemption), so a faster sample is
            // trusted at once and a slower one only slowly
            SerialMsPerItem = SerialMsPerItem < 0 ? per : per < SerialMsPerItem ? SerialMsPerItem * 0.5 + per * 0.5 : SerialMsPerItem * 0.95 + per * 0.05;
            return;
        }
        ParallelRuns++;
        ParallelMsPerItem = ms / count;
        double serial = SerialMsPerItem < 0 ? double.PositiveInfinity : SerialMsPerItem * count;
        if (ms > serial * Slack + SlackMs)
        {
            Backoffs++;
            _backoffUntil = Now() + _backoffS * 1000;
            _backoffS = Math.Min(64, _backoffS * 2);
        }
        else
            _backoffS = 1;
    }
}

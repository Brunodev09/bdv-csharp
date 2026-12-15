#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-crows] Jobs gate (docs/native/jobs.md): the engine's allocation-free parallel-for on persistent workers.
//
//   dotnet run -c Release tools/check_jobs.cs        (CPU only: the same on every backend; ~10 s)
//
// Checks:
//   1. every index of [0, count) runs exactly once, for many count / grain combinations (1 … 100 000 items);
//   2. the result equals the serial loop (a per-chunk partial sum reduced in chunk order: bit-identical);
//   3. no allocation per call: 5 000 dispatches of a cached delegate allocate (process-wide, all threads) < 64 KB;
//   4. a body calling Jobs.For runs the nested call inline (no deadlock, correct result);
//   5. two threads calling at once: both complete with correct results (one runs inline);
//   6. a throwing chunk: the exception reaches the caller (AggregateException) after all other chunks ran, and the
//      pool keeps working afterwards;
//   7. under a busy machine the caller never waits for workers that have not woken: with all workers parked behind a
//      long job on other threads… (approximated: BDV_JOBS-sized pool, 2 000 tiny calls finish in bounded time);
//   7b. JobSite: parallel while it pays, serial with a back-off when workers are slow, retried after the back-off;
//   7c. an engine copy in a collectible load context (a live host's run): unloading it stops its workers at once, so the
//       context is collected within 0.5 s (the live host's leak check), not after the 4 s idle exit;
//   8. speed: a boids-like neighbour workload (MALLEUS crows) serial vs parallel — reported (the machine is shared).
// [wyrdmark-streaming] the task graph (Jobs v2): G1 random DAG order + once, G2 ScheduleFor in a chain, G3 priorities,
//   G4 main-thread completions, G5 cancellation (queued / running), G6 exceptions, G7 JobSync.FrameEnd, G8 waiting helps,
//   G9 concurrent producers with cross-thread dependencies, G10 0 B steady state (vs Task.Run), 7c also for graph workers.
using System.Diagnostics;
using BdvEngine;
using GateKit;

Console.WriteLine($"Jobs gate — {Jobs.Workers} workers on {Environment.ProcessorCount} processors");

// ── 1 + 2: coverage and equality ──
{
    var rng = new Random(7); int bad = 0, runs = 0; bool equal = true;
    foreach (int count in new[] { 1, 2, 63, 64, 65, 100, 999, 1000, 4096, 6144, 100_000 })
        foreach (int grain in new[] { 1, 7, 32, 64, 96, 128, 1000 })
        {
            var hits = new int[count];
            var data = new float[count]; for (int i = 0; i < count; i++) data[i] = (float)rng.NextDouble();
            int chunks = Jobs.Chunks(count, grain); var part = new double[chunks];
            Jobs.For(count, grain, (i0, i1) => { double s = 0; for (int i = i0; i < i1; i++) { Interlocked.Increment(ref hits[i]); s += data[i] * data[i]; } part[i0 / grain] = s; });
            for (int i = 0; i < count; i++) if (hits[i] != 1) bad++;
            // serial reference with the same chunking (floating-point sums depend on order)
            var refPart = new double[chunks];
            for (int c = 0; c < chunks; c++) { double s = 0; for (int i = c * grain; i < Math.Min(count, (c + 1) * grain); i++) s += data[i] * data[i]; refPart[c] = s; }
            double a = 0, b = 0; for (int c = 0; c < chunks; c++) { a += part[c]; b += refPart[c]; }
            if (a != b) equal = false;
            runs++;
        }
    Gate.Check("coverage: every index once", bad == 0, $"{runs} count×grain runs, {bad} indices missed or repeated");
    Gate.Check("result == serial (bit-identical)", equal, "per-chunk partial sums reduced in chunk order");
}

// ── 3: zero allocation per call ──
{
    var arr = new float[6144];
    Action<int, int> body = (i0, i1) => { for (int i = i0; i < i1; i++) arr[i] = arr[i] * 0.5f + 1; };
    for (int k = 0; k < 200; k++) Jobs.For(arr.Length, 96, body);   // warm (thread starts, JIT)
    long a0 = GC.GetTotalAllocatedBytes(precise: true);
    for (int k = 0; k < 5000; k++) Jobs.For(arr.Length, 96, body);
    long a1 = GC.GetTotalAllocatedBytes(precise: true);
    long bytes = a1 - a0;
    Gate.Check("no allocation per call", bytes < 64 * 1024, $"5 000 calls allocated {bytes} B in all ({bytes / 5000.0:F2} B/call) — Parallel.For: see below");
    long p0 = GC.GetTotalAllocatedBytes(precise: true);
    for (int k = 0; k < 5000; k++) Parallel.For(0, 64, c => { int i0 = c * 96, i1 = Math.Min(arr.Length, i0 + 96); for (int i = i0; i < i1; i++) arr[i] = arr[i] * 0.5f + 1; });
    long p1 = GC.GetTotalAllocatedBytes(precise: true);
    Gate.Info($"(Parallel.For over the same work: {(p1 - p0) / 5000.0:F0} B/call)");
}

// ── 4: nested calls run inline ──
{
    var outer = new int[256]; var inner = new int[256 * 64];
    Jobs.For(256, 8, (i0, i1) =>
    {
        for (int i = i0; i < i1; i++)
        {
            outer[i]++;
            int bse = i * 64;
            Jobs.For(64, 4, (j0, j1) => { for (int j = j0; j < j1; j++) inner[bse + j]++; });
        }
    });
    Gate.Check("nested call runs inline", outer.All(v => v == 1) && inner.All(v => v == 1), "256 outer × 64 inner items, each once");
}

// ── 5: two callers at once ──
{
    var a = new int[50_000]; var b = new int[50_000]; long inline0 = Jobs.InlineCalls;
    var ta = new Thread(() => { for (int k = 0; k < 200; k++) Jobs.For(a.Length, 256, (i0, i1) => { for (int i = i0; i < i1; i++) a[i]++; }); });
    var tb = new Thread(() => { for (int k = 0; k < 200; k++) Jobs.For(b.Length, 256, (i0, i1) => { for (int i = i0; i < i1; i++) b[i]++; }); });
    ta.Start(); tb.Start(); ta.Join(); tb.Join();
    Gate.Check("two concurrent callers", a.All(v => v == 200) && b.All(v => v == 200), $"both complete; {Jobs.InlineCalls - inline0} of 400 calls ran inline (the pool was busy)");
}

// ── 6: exceptions ──
{
    var ran = new int[1000]; Exception? caught = null;
    try { Jobs.For(1000, 10, (i0, i1) => { for (int i = i0; i < i1; i++) ran[i] = 1; if (i0 == 500) throw new InvalidOperationException("boom"); }); }
    catch (AggregateException e) { caught = e.InnerException; }
    int after = 0; Jobs.For(1000, 10, (i0, i1) => { for (int i = i0; i < i1; i++) Interlocked.Increment(ref after); });
    Gate.Check("exception reaches the caller", caught is InvalidOperationException && ran.All(v => v == 1) && after == 1000, $"caught {caught?.GetType().Name ?? "nothing"}; all other chunks ran; pool works after");
}

// ── 7: many tiny calls (the caller never blocks on a sleeping worker) ──
{
    var arr = new float[256]; Action<int, int> body = (i0, i1) => { for (int i = i0; i < i1; i++) arr[i] += 1; };
    var sw = Stopwatch.StartNew();
    for (int k = 0; k < 2000; k++) Jobs.For(arr.Length, 16, body);
    sw.Stop();
    Gate.Check("2 000 tiny calls in bounded time", arr.All(v => v == 2000) && sw.Elapsed.TotalSeconds < 5, $"{sw.Elapsed.TotalMilliseconds:F1} ms ({sw.Elapsed.TotalMilliseconds * 1000 / 2000:F1} µs/call)");
}

// ── 7b: JobSite: parallel when it pays, serial (with back-off) when the workers are slow ──
{
    var arr = new float[4096];
    bool slowWorkers = true;
    Action<int, int> body = (i0, i1) =>
    {
        if (slowWorkers && Thread.CurrentThread.Name?.StartsWith("bdv-job", StringComparison.Ordinal) == true) Thread.Sleep(4);   // a "preempted" worker
        for (int i = i0; i < i1; i++) arr[i] = MathF.Sqrt(arr[i] + i);
    };
    var site = new JobSite("gate") { MinItems = 256 };
    site.For(100, 32, body); bool smallSerial = !site.LastParallel;         // below MinItems; also the JIT run (not a sample)
    site.For(arr.Length, 64, body); bool seedSerial = !site.LastParallel;   // no estimate yet: serial, seeds it
    for (int k = 0; k < 5; k++) site.For(200, 32, body);                    // more serial samples
    // then tries parallel: as soon as a "preempted" worker took part in a run, it was slow → back-off (a run where no worker
    // woke in time is not slow: the caller did every chunk — so try a few times)
    bool triedPar = false; int tries = 0;
    while (site.Backoffs == 0 && tries++ < 20) { site.For(arr.Length, 64, body); triedPar |= site.LastParallel; }
    site.For(arr.Length, 64, body); bool backedOff = !site.LastParallel && site.BackedOff;
    long a0 = GC.GetTotalAllocatedBytes(precise: true); for (int k = 0; k < 1000; k++) site.For(arr.Length, 64, body); long a1 = GC.GetTotalAllocatedBytes(precise: true);
    Gate.Check("JobSite backs off from slow workers", smallSerial && seedSerial && triedPar && backedOff && site.Backoffs >= 1,
        $"small → serial {smallSerial}; seed serial {seedSerial}; tried parallel {triedPar}; then serial under back-off {backedOff} (back-offs {site.Backoffs}); 1 000 runs allocated {a1 - a0} B");
    slowWorkers = false;
    Thread.Sleep(1100);   // the first back-off is 1 s
    site.For(arr.Length, 64, body);
    Gate.Check("JobSite retries after the back-off", site.LastParallel, $"parallel again after 1 s ({site.ParallelMsPerItem * 1e6:F1} ns/item vs serial {site.SerialMsPerItem * 1e6:F1} ns/item)");
}

// ── 7c: a hot-reloaded engine (live host): unloading its collectible load context stops its workers at once ──
// (the live host checks 0.5 s after a run ends that the run's context is gone; parked workers would hold it IdleExitMs)
{
    var weak = RunCollectibleCopy(out int alive, out int workers, out int galive, out int gworkers);
    var sw = Stopwatch.StartNew();
    while (weak.IsAlive && sw.ElapsedMilliseconds < 500) { GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(10); }
    Gate.Check("unloading a collectible engine stops its workers", (alive > 0 || workers == 0) && (galive > 0 || gworkers == 0) && !weak.IsAlive,
        $"{alive} of {workers} For workers and {galive} of {gworkers} graph workers [wyrdmark-streaming] alive in the loaded copy; {(weak.IsAlive ? "STILL LOADED after 500 ms" : $"collected {sw.ElapsedMilliseconds} ms after Unload")} (idle exit alone: {Jobs.IdleExitMs} ms)");
}

#pragma warning disable IL3000, IL2026, IL2075, IL2072   // the gate loads the engine from its file on purpose (never trimmed / single-file)
[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static WeakReference RunCollectibleCopy(out int alive, out int workers, out int galive, out int gworkers)
{
    var alc = new System.Runtime.Loader.AssemblyLoadContext("jobs-gate", isCollectible: true);
    var asm = alc.LoadFromAssemblyPath(typeof(Jobs).Assembly.Location);
    var jt = asm.GetType("BdvEngine.Jobs")!;
    // [wyrdmark-streaming] graph jobs in the copy too: its graph workers must stop on unload as well
    var ht = asm.GetType("BdvEngine.JobHandle")!; var pt = asm.GetType("BdvEngine.JobPriority")!; var st = asm.GetType("BdvEngine.JobSync")!;
    var runM = jt.GetMethods().First(m => m.Name == "Run" && !m.IsGenericMethod);
    var waitM = jt.GetMethod("Wait")!;
    int gran = 0;
    Action<object?> gbody = _ => Interlocked.Increment(ref gran);
    for (int k = 0; k < 40; k++)
    {
        var h = runM.Invoke(null, new object?[] { gbody, null, Activator.CreateInstance(ht), Enum.ToObject(pt, 1), Enum.ToObject(st, 0) });
        waitM.Invoke(null, new[] { h });
    }
    galive = (int)jt.GetProperty("GraphAlive")!.GetValue(null)!;
    gworkers = (int)jt.GetProperty("GraphWorkers")!.GetValue(null)!;
    var forM = jt.GetMethod("For")!;
    var arr = new float[20_000];
    Action<int, int> body = (i0, i1) => { for (int i = i0; i < i1; i++) arr[i] += 1; };
    for (int k = 0; k < 20; k++) forM.Invoke(null, new object[] { arr.Length, 64, body });
    alive = (int)jt.GetProperty("Alive")!.GetValue(null)!;
    workers = (int)jt.GetProperty("Workers")!.GetValue(null)!;
    var w = new WeakReference(alc);
    alc.Unload();
    return w;
}
#pragma warning restore IL3000, IL2026, IL2075, IL2072

// ── 8: speed on a boids-like workload ──
{
    const int N = 3000; var rng = new Random(3);
    var px = new float[N]; var py = new float[N]; var pz = new float[N]; var outv = new float[N];
    for (int i = 0; i < N; i++) { px[i] = (float)rng.NextDouble() * 120; py[i] = (float)rng.NextDouble() * 40; pz[i] = (float)rng.NextDouble() * 120; }
    Action<int, int> body = (i0, i1) =>
    {
        for (int i = i0; i < i1; i++)
        {
            float sx = 0; int n = 0;
            for (int j = Math.Max(0, i - 48); j < Math.Min(N, i + 48); j++) { float dx = px[j] - px[i], dy = py[j] - py[i], dz = pz[j] - pz[i]; float d2 = dx * dx + dy * dy + dz * dz; if (d2 < 49) { sx += MathF.Sqrt(d2); n++; } }
            outv[i] = n > 0 ? sx / n : 0;
        }
    };
    for (int k = 0; k < 50; k++) { body(0, N); Jobs.For(N, 96, body); }
    double Best(Action a) { double best = double.MaxValue; for (int r = 0; r < 7; r++) { var s = Stopwatch.StartNew(); for (int k = 0; k < 50; k++) a(); s.Stop(); best = Math.Min(best, s.Elapsed.TotalMilliseconds / 50); } return best; }
    double serial = Best(() => body(0, N)), par = Best(() => Jobs.For(N, 96, body));
    Gate.Info($"boids-like 3 000 birds × 96 neighbours: serial {serial:F3} ms, Jobs.For {par:F3} ms (×{serial / par:F1}; shared machine, best of 7)");
    Gate.Check("parallel not slower than serial", par <= serial * 1.1, $"{par:F3} ≤ 1.1 × {serial:F3} ms");
}

// ═════════════════════ [wyrdmark-streaming] Jobs v2: the task graph (handles, dependencies, priorities, async) ═════════════════════
Gate.Blank();
Gate.Info($"task graph — {Jobs.GraphWorkers} graph workers");

// ── G1: a random DAG: every job runs once, after all of its dependencies ──
{
    const int N = 6000; var rng = new Random(11);
    var seq = new int[N]; var runs = new int[N]; int counter = 0;
    var deps = new int[N][]; var handles = new JobHandle[N];
    var bodies = new Action<object?>[N];
    for (int i = 0; i < N; i++)
    {
        int nd = i == 0 ? 0 : rng.Next(0, Math.Min(4, i) + 1);
        deps[i] = new int[nd]; for (int k = 0; k < nd; k++) deps[i][k] = rng.Next(Math.Max(0, i - 300), i);
        int me = i;
        bodies[i] = _ => { Interlocked.Increment(ref runs[me]); seq[me] = Interlocked.Increment(ref counter); if ((me & 7) == 0) Thread.SpinWait(200); };
    }
    var prios = new[] { JobPriority.High, JobPriority.Normal, JobPriority.Low };
    for (int i = 0; i < N; i++)
    {
        var d = deps[i];
        JobHandle after = d.Length switch
        {
            0 => default,
            1 => handles[d[0]],
            2 => Jobs.Combine(handles[d[0]], handles[d[1]]),
            3 => Jobs.Combine(handles[d[0]], handles[d[1]], handles[d[2]]),
            _ => Jobs.Combine(d.Select(x => handles[x]).ToArray()),
        };
        handles[i] = Jobs.Run(bodies[i], null, after, prios[i % 3]);
    }
    Jobs.Combine(handles).Complete();
    int order = 0, once = 0;
    for (int i = 0; i < N; i++) { if (runs[i] != 1) once++; foreach (var x in deps[i]) if (seq[x] >= seq[i]) order++; }
    Gate.Check("graph: every job once, after its dependencies", once == 0 && order == 0 && handles.All(h => h.IsCompleted),
        $"{N} jobs, {deps.Sum(d => d.Length)} edges (Combine fan-ins, 3 priorities): {once} not run exactly once, {order} order violations");
}

// ── G2: ScheduleFor as a graph node: sees its dependency's output, its dependent sees all its chunks ──
{
    var a = new int[50_000]; long sum = 0;
    var fill = Jobs.Run(_ => { for (int i = 0; i < a.Length; i++) a[i] = i & 15; });
    var dbl = Jobs.ScheduleFor(a.Length, 512, (i0, i1) => { for (int i = i0; i < i1; i++) a[i] *= 2; }, fill);
    var tot = Jobs.Run(_ => { long s = 0; foreach (var v in a) s += v; sum = s; }, null, dbl);
    tot.Complete();
    long want = 0; for (int i = 0; i < a.Length; i++) want += (i & 15) * 2;
    var empty = Jobs.ScheduleFor(0, 64, (_, _) => { }, tot);
    empty.Complete();
    Gate.Check("graph: ScheduleFor between Run jobs", sum == want && empty.IsCompleted, $"sum {sum} (want {want}); a 0-item ScheduleFor completes after its dependency");
}

// ── G3: priorities: with every worker busy, queued High jobs start before Low ones ──
{
    int W = Jobs.GraphWorkers;
    if (W > 0)
    {
        using var gate = new ManualResetEventSlim(false);
        int started = 0;
        var blockers = new JobHandle[W];
        for (int i = 0; i < W; i++) blockers[i] = Jobs.Run(_ => { Interlocked.Increment(ref started); gate.Wait(); }, null, default, JobPriority.High);
        var sw0 = Stopwatch.StartNew(); while (Volatile.Read(ref started) < W && sw0.ElapsedMilliseconds < 5000) Thread.Sleep(1);
        var order = new int[100]; int k = 0;
        var hs = new JobHandle[100];
        for (int i = 0; i < 50; i++) { int tag = 1000 + i; hs[i] = Jobs.Run(_ => order[Interlocked.Increment(ref k) - 1] = tag, null, default, JobPriority.Low); }
        for (int i = 0; i < 50; i++) { int tag = i; hs[50 + i] = Jobs.Run(_ => order[Interlocked.Increment(ref k) - 1] = tag, null, default, JobPriority.High); }
        gate.Set();
        Jobs.Combine(hs).Complete(); Jobs.Combine(blockers).Complete();
        int highFirst = order.Take(50).Count(t => t < 1000);
        Gate.Check("graph: High before Low", highFirst >= 50 - W, $"{highFirst} of the first 50 started were High (Low queued first; ≥ {50 - W} required with {W} workers racing)");
    }
    else Gate.Info("G3 skipped: no graph workers (BDV_JOBS_GRAPH=0)");
}

// ── G4: async jobs + main-thread completions ──
{
    int mainId = Environment.CurrentManagedThreadId, cbs = 0, wrongThread = 0, ran = 0;
    Action<object?> body = _ => Interlocked.Increment(ref ran);
    Action<object?> cb = _ => { cbs++; if (Environment.CurrentManagedThreadId != mainId) wrongThread++; };
    var hs = new JobHandle[200];
    for (int i = 0; i < hs.Length; i++) hs[i] = Jobs.Run(body).ThenOnMain(cb);
    Jobs.Combine(hs).Complete();
    int before = cbs;                  // nothing runs callbacks until the pump
    int pumped = Jobs.PumpMain();
    Jobs.OnComplete(JobHandle.None, cb);   // an already-complete handle: queued for the next pump
    pumped += Jobs.PumpMain();
    Gate.Check("graph: main-thread completions", before == 0 && cbs == 201 && wrongThread == 0 && ran == 200 && pumped == 201,
        $"200 async jobs ran; {before} callbacks before PumpMain, {cbs} after (all on the main thread: {wrongThread == 0})");
}

// ── G5: cancellation ──
{
    int W = Jobs.GraphWorkers;
    using var gate = new ManualResetEventSlim(false);
    int started = 0, ranQueued = 0, sawCancel = 0, depRan = 0;
    var blockers = new JobHandle[Math.Max(W, 1)];
    for (int i = 0; i < W; i++) blockers[i] = Jobs.Run(_ => { Interlocked.Increment(ref started); gate.Wait(); }, null, default, JobPriority.High);
    var sw0 = Stopwatch.StartNew(); while (Volatile.Read(ref started) < W && sw0.ElapsedMilliseconds < 5000) Thread.Sleep(1);
    var queued = Jobs.Run(_ => Interlocked.Increment(ref ranQueued), null, default, JobPriority.Low);
    var dep = Jobs.Run(_ => Interlocked.Increment(ref depRan), null, queued);
    bool c1 = Jobs.Cancel(queued);
    var stQ = queued.Status;
    gate.Set(); Jobs.Combine(blockers).Complete();
    dep.Complete();
    // a running job sees the request
    using var inside = new ManualResetEventSlim(false);
    var running = Jobs.Run(_ => { inside.Set(); var t = Stopwatch.StartNew(); while (!Jobs.IsCancellationRequested && t.ElapsedMilliseconds < 3000) Thread.SpinWait(50); if (Jobs.IsCancellationRequested) sawCancel = 1; });
    inside.Wait(3000);
    bool c2 = Jobs.Cancel(running);
    running.Complete();
    bool c3 = Jobs.Cancel(running);   // already complete
    Gate.Check("graph: cancellation", c1 && stQ == JobStatus.Cancelled && ranQueued == 0 && depRan == 1 && c2 && sawCancel == 1 && running.Status == JobStatus.Cancelled && !c3,
        $"queued job cancelled ({stQ}), never ran ({ranQueued}), its dependent still ran ({depRan}); a running job saw IsCancellationRequested ({sawCancel}) → {running.Status}; cancel after completion: {c3}");
}

// ── G6: exceptions ──
{
    long f0 = Jobs.Faults; int depRan = 0; Exception? caught = null;
    var bad = Jobs.Run(_ => throw new InvalidOperationException("graph boom"));
    var dep = Jobs.Run(_ => depRan = 1, null, bad);
    try { bad.Complete(); } catch (AggregateException e) { caught = e.InnerException; }
    dep.Complete();
    var ok = Jobs.Run(_ => { }); ok.Complete();
    Gate.Check("graph: a throwing job", caught is InvalidOperationException && bad.Status == JobStatus.Faulted && depRan == 1 && Jobs.Faults == f0 + 1 && ok.Status == JobStatus.Done,
        $"Complete() rethrew {caught?.GetType().Name ?? "nothing"}; status {bad.Status}; dependent ran {depRan == 1}; faults +{Jobs.Faults - f0}; the graph works after");
}

// ── G7: frame sync points ──
{
    int done = 0;
    var hs = new JobHandle[64];
    for (int i = 0; i < hs.Length; i++) hs[i] = Jobs.Run(_ => { Thread.SpinWait(2000); Interlocked.Increment(ref done); }, null, default, JobPriority.Low, JobSync.FrameEnd);
    Jobs.Sync(JobSync.FrameEnd);
    int at = Volatile.Read(ref done);
    Gate.Check("graph: JobSync.FrameEnd", at == 64 && hs.All(h => h.IsCompleted), $"{at} of 64 FrameEnd jobs complete when Sync(FrameEnd) returned (Low promoted to Normal so the sync can help)");
}

// ── G8: waiting helps (the main thread runs the awaited job when every worker is busy) ──
{
    int W = Jobs.GraphWorkers;
    using var gate = new ManualResetEventSlim(false);
    int started = 0, ranOn = -1;
    var blockers = new JobHandle[Math.Max(W, 1)];
    for (int i = 0; i < W; i++) blockers[i] = Jobs.Run(_ => { Interlocked.Increment(ref started); gate.Wait(); }, null, default, JobPriority.High);
    var sw0 = Stopwatch.StartNew(); while (Volatile.Read(ref started) < W && sw0.ElapsedMilliseconds < 5000) Thread.Sleep(1);
    long h0 = Jobs.Helped;
    var j = Jobs.Run(_ => ranOn = Environment.CurrentManagedThreadId, null, default, JobPriority.High);
    var t = Stopwatch.StartNew(); j.Complete(); double ms = t.Elapsed.TotalMilliseconds;
    gate.Set(); Jobs.Combine(blockers).Complete();
    Gate.Check("graph: Complete() helps", ranOn == Environment.CurrentManagedThreadId && Jobs.Helped > h0 && ms < 100,
        $"every worker blocked: the waiting thread ran the job itself in {ms:F2} ms (helped +{Jobs.Helped - h0})");
}

// ── G9: concurrent producers building chains across threads ──
{
    const int T = 4, C = 3000; long total = 0;
    var last = new JobHandle[T];
    var threads = Enumerable.Range(0, T).Select(ti => new Thread(() =>
    {
        JobHandle prev = default;
        for (int i = 0; i < C; i++)
        {
            JobHandle other; lock (last) other = last[(ti + 1) % T];   // also depend on another producer's latest job
            prev = Jobs.Run(_ => Interlocked.Increment(ref total), null, Jobs.Combine(prev, other), (JobPriority)(i % 3));
            lock (last) last[ti] = prev;
        }
        prev.Complete();
    })).ToArray();
    foreach (var th in threads) th.Start(); foreach (var th in threads) th.Join();
    Jobs.Combine(last).Complete();
    var sw1 = Stopwatch.StartNew(); while (Jobs.Pending > 0 && sw1.ElapsedMilliseconds < 5000) Thread.Sleep(1);
    Gate.Check("graph: concurrent producers", total == T * C && Jobs.Pending == 0, $"{T} threads × {C} chained jobs with cross-thread dependencies: {total} ran, {Jobs.Pending} pending after");
}

// ── G10: allocation-free steady state ──
{
    Action<object?> body = static s => { var a = (int[])s!; Interlocked.Increment(ref a[0]); };
    Action<object?> cb = static s => { };
    Action<int, int> forBody = static (i0, i1) => { };
    var box = new int[1];
    var hs = new JobHandle[64];
    void Round()
    {
        for (int i = 0; i < hs.Length; i++)
            hs[i] = (i % 4) switch
            {
                0 => Jobs.Run(body, box, i > 0 ? hs[i - 1] : default, JobPriority.Normal),
                1 => Jobs.Run(new CountJob { Box = box }, hs[i - 1], JobPriority.High),
                2 => Jobs.ScheduleFor(256, 32, forBody, Jobs.Combine(hs[i - 1], hs[i - 2]), JobPriority.Low),
                _ => Jobs.Run(body, box, hs[i - 1]).ThenOnMain(cb, null),
            };
        Jobs.Combine(hs).Complete();
        Jobs.PumpMain();
    }
    for (int r = 0; r < 300; r++) Round();   // warm: pools, threads, JIT
    long a0 = GC.GetTotalAllocatedBytes(precise: true);
    var sw = Stopwatch.StartNew();
    for (int r = 0; r < 1500; r++) Round();
    sw.Stop();
    long a1 = GC.GetTotalAllocatedBytes(precise: true);
    int jobs = 1500 * (hs.Length + 1 + hs.Length / 4);   // + the Combine barriers
    Gate.Check("graph: no allocation in the steady state", a1 - a0 < 64 * 1024,
        $"{1500 * hs.Length} jobs (Run, struct IJob, ScheduleFor, Combine, ThenOnMain) allocated {a1 - a0} B in all; {sw.Elapsed.TotalMilliseconds * 1000 / (1500 * hs.Length):F2} µs per job; pool {Jobs.GraphCapacity} records");
    // Task.Run over the same shape (reference)
    long t0 = GC.GetTotalAllocatedBytes(precise: true);
    var sw2 = Stopwatch.StartNew();
    for (int r = 0; r < 300; r++) { var ts = new Task[64]; Task? p = null; for (int i = 0; i < 64; i++) ts[i] = p = p == null ? Task.Run(() => Interlocked.Increment(ref box[0])) : p.ContinueWith(_ => Interlocked.Increment(ref box[0])); Task.WaitAll(ts); }
    sw2.Stop();
    long t1 = GC.GetTotalAllocatedBytes(precise: true);
    Gate.Info($"(Task.Run + ContinueWith chains, same count: {(t1 - t0) / (300.0 * 64):F0} B and {sw2.Elapsed.TotalMilliseconds * 1000 / (300 * 64):F2} µs per task)");
}

return Gate.Report("Jobs gate: all checks passed", "Jobs gate FAILED");

// [wyrdmark-streaming] a struct job (G10)
struct CountJob : IJob { public int[] Box; public void Execute() => Interlocked.Increment(ref Box[0]); }


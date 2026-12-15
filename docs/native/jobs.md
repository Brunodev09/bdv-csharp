# Jobs: allocation-free data-parallel loops for per-frame work, and a task graph

`src/BdvEngine.Core/Core/Jobs.cs` (`Jobs.For`, `JobSite`, tagged `[malleus-crows]`) and `Jobs.Graph.cs` (the task graph, Jobs v2,
tagged `[wyrdmark-streaming]`, section *Task graph* below). Gate: `dotnet run -c Release tools/check_jobs.cs` (CPU only:
identical on every backend).

## Why

The engine had no job system: per-frame data-parallel work used `Parallel.For`, which allocates ~2.5 KB per call
(measured by the gate) and schedules through the shared thread pool (where the streaming and generation tasks queue).
MALLEUS's crows run hundreds to thousands of birds whose flight (boids neighbour sums, integration, banking, the flap
and fold animation) is independent per bird once the frame's goals are chosen: a textbook per-frame parallel loop, which
must not allocate.

## API

```csharp
// cached once (a static lambda or a delegate in a field): the call then allocates nothing
static readonly Action<int, int> _step = (i0, i1) => { for (int k = i0; k < i1; k++) Integrate(list[k]); };

Jobs.For(count, grain: 96, _step);     // [0, count) in chunks of `grain`, on the caller + the workers; returns when done
Jobs.Chunks(count, grain)              // the chunk count (callers that keep one partial result per chunk: index = start / grain)
Jobs.Workers                           // background workers (processors − 1, ≤ 15; BDV_JOBS=n overrides, 0 = always serial)
Jobs.MinParallel = 64                  // fewer items run inline
Jobs.ParallelCalls / InlineCalls / WorkerChunks   // statistics
Jobs.Alive / Jobs.StopWorkers()        // workers alive now; make the parked ones exit now (the next call starts new ones)
```

Rules: the body is thread-safe (writes only its chunk's items; reads data nobody writes during the call). A call from
inside a body, or while another thread's call runs, executes inline on its caller (no deadlock, same result). The first
exception of a body is rethrown on the caller as an `AggregateException` after every other chunk ran; the pool keeps
working.

### Adaptive call sites: `JobSite`

A parallel call is only as fast as its slowest worker. On a busy machine a worker preempted inside a chunk makes the
caller wait for the OS scheduler (milliseconds), so a per-frame loop of cheap items can lose to the plain loop — measured
on this machine at load 90: the crows' kinematics took 0.2 ms serial and 1.8–2.1 ms mean (spikes 44–68 ms) through
`Jobs.For`. `JobSite` picks per call site, from measurements:

```csharp
static readonly JobSite _site = new("crows.kinematics") { MinItems = 256 };
_site.For(n, 96, _body);   // serial below MinItems; parallel while it pays; else serial with a back-off
```

- Serial runs feed an asymmetric average of the serial cost per item (faster samples trusted at once, slower ones slowly:
  serial outliers are preemptions); the first run (JIT) is not a sample, and the first big run is serial to seed it.
- A parallel run slower than serial estimate × `Slack` (1.25) + `SlackMs` (0.15) backs the site off to serial for 1, 2, 4 …
  64 s; a parallel run that pays resets the back-off. `LastParallel`, `LastMs`, `Runs`, `ParallelRuns`, `Backoffs`,
  `BackedOff`, `SerialMsPerItem`, `ParallelMsPerItem` for tools. Allocation-free.

## Design

- Persistent `AboveNormal` background threads parked on one semaphore; a call publishes the job (body, count, grain),
  opens it, releases up to `chunks − 1` workers and **claims chunks itself** with one `Interlocked.Increment` each.
- **The caller never waits for a worker that has not woken.** When every chunk is claimed the caller closes the job and
  waits only for workers *inside* it (finishing their last chunk) — a Dekker handshake (`Interlocked` full fences on the
  open flag and the entered counter) decides for a late worker whether it entered before the close. Workers slow to wake
  cost nothing (a late worker finds the job closed and parks again, or joins the job open at that moment); a worker the OS
  preempts *inside* a chunk still makes the caller wait for it — the case `JobSite` measures and backs off from. Pending permits are capped at the worker count.
- Workers exit after `IdleExitMs` (4 s) without a job and the next call starts them again: an idle engine keeps no
  threads. `Jobs.StopWorkers()` makes the parked workers exit now (a generation counter; the next call starts new ones).
- A hot-reloaded engine (live host): when the engine's collectible load context unloads (`AssemblyLoadContext.Unloading`),
  its workers are stopped at once and no new ones start, so the old run is collectable within the live host's 0.5 s leak
  check instead of after the idle exit (the gate loads an engine copy in a collectible context, runs `Jobs.For` there,
  unloads it and requires it collected within 500 ms).
- No allocation: no tasks, no closures created per call, no `ParallelLoopResult`; the gate measures 0 B over 5 000 calls
  (process-wide, all threads).

## Measured (Apple M4, 10 cores; the machine shared with other agents, load average 30–40)

| | |
|---|---|
| allocation per call | 0 B (`Parallel.For` over the same work: 2 476 B) |
| tiny call (256 items, 16 chunks) | 3.3 µs |
| boids-like 3 000 × 96 neighbours | serial 4.6 ms, Jobs.For 4.2 ms on the loaded machine (the cores were busy) |

MALLEUS crows (`src/Examples/Malleus/Crows`, `CrowsModule.Frame`): the frame's control pass stays serial (state
machines, goal picking, every side effect), then `Jobs.For` runs the kinematics of the flying and orbiting birds (from 160
birds; fewer run inline), then a serial pass applies the deferred caws, solids and the render push.

## Task graph (Jobs v2, `[wyrdmark-streaming]`)

`Jobs.For` blocks its caller; streaming, bakes, saves and per-frame sim work need jobs that run *while* the frame goes on,
in an order, with priorities. `Core/Jobs.Graph.cs`:

```csharp
JobHandle a = Jobs.Run(static s => Generate((Tile)s!), tile, priority: JobPriority.Low);      // cached delegate + state: 0 B
JobHandle b = Jobs.ScheduleFor(n, 64, _rows, after: a);                                        // a parallel-for node (every idle worker joins)
JobHandle c = Jobs.Run(new BakeJob { … }, after: Jobs.Combine(a, b));                         // struct IJob: pooled per type, 0 B
c.ThenOnMain(static s => Upload((Tile)s!), tile);                                              // completion on the main thread (EngineFrame.Begin)
Jobs.Run(static s => Think((Npc)s!), npc, priority: JobPriority.High, sync: JobSync.FrameEnd);   // done before this frame renders
c.IsCompleted; c.Status; c.Complete(); Jobs.Cancel(c); Jobs.IsCancellationRequested;   Jobs.Sync(JobSync.FrameEnd); Jobs.PumpMain();
```

- **Handles** are generational (record slot + generation): copy freely, never dangling — a recycled record reads Done.
  The status of a completed job (Done / Cancelled / Faulted) stays readable until its record is reused (FIFO, the pool keeps
  at least half its records free).
- **Dependencies**: `after:` one handle, or `Jobs.Combine(a, b[, c])` / `Combine(span)` (a barrier record with no work). A job
  is queued when its last dependency completes; cancelled or faulted dependencies still release it.
- **Priorities**: three ring queues (High, Normal, Low), strict order. Workers switch their macOS QoS class per job: High /
  Normal at `UserInitiated`, Low at `Utility` (streaming never competes with the main thread, the submission thread or
  `Jobs.For`'s AboveNormal frame pool — separate threads on purpose: a 20 ms streaming prepare never delays a frame's parallel-for).
- **Waiting helps**: `Complete()` runs the awaited job on the waiting thread when it is still queued (or joins its
  parallel-for), else runs queued jobs of equal or higher priority, else parks (1 ms timed waits, woken by completions).
- **Async + main thread**: `ThenOnMain` / `Jobs.OnComplete` queue a callback for `Jobs.PumpMain()`, which the engine runs at
  every `EngineFrame.Begin` (servers: their tick raises the same event).
- **Sync points**: `JobSync.FrameEnd` jobs are waited for (and helped) at `EngineFrame.End`, `JobSync.NextFrame` at the next
  `EngineFrame.Begin`; a job with a sync point runs at Normal priority or higher.
- **Cancellation**: a job not started never runs (Cancelled at once); a running one sees `Jobs.IsCancellationRequested`.
- **Exceptions**: caught, counted (`Jobs.Faults`, `LastFault`), the first 8 logged; `Complete()` rethrows an `AggregateException`.
- **Workers**: `GraphWorkers` = processors − 1 (≤ 15; `BDV_JOBS_GRAPH=n`, else `BDV_JOBS`; 0 = everything inline on the thread
  that makes it runnable), started on first use, exit after `IdleExitMs` idle, stopped at once when a hot-reloaded engine's
  collectible load context unloads (as `Jobs.For`'s). A worker that finishes a job and releases one dependent runs it next
  without waking another thread (a chain hops at no wake-up cost).
- A `Jobs.For` called from inside a graph job runs inline (its pool serves the frame); use `ScheduleFor` there.

Measured (check_jobs, M4 10 cores shared with other agents, load 15–30): 0 B over 96 000 steady-state jobs of every kind
(Task.Run + ContinueWith: ~200 B per task); ~2 µs per job in dependent chains of 64 (scheduling + hand-over); a 6 000-job
random DAG with 12 000 edges runs with 0 order violations.

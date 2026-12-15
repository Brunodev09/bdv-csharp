#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-streaming] World streaming gate (docs/native/streaming.md): WorldStreamer, ChunkStore, GpuUploads.
//
//   dotnet run -c Release tools/check_streaming.cs              (CPU parts + the GPU part on GL)
//   dotnet run -c Release tools/check_streaming.cs -- --webgpu  (the GPU part on WebGPU)
//   … -- --cpu-only   skip the sketch runs      … -- --digest   print the flight digest only (the gate's own child run)
//
// Checks:
//   S1 determinism: a scripted flight (sprint, turns, a fast leg) ends with the same resident set and per-chunk content as a
//      serial reference, for 3 budget / in-flight settings and in a child process with ONE graph worker;
//   S2 budget: main-thread build + release time per frame stays within BudgetMs (one build always runs: frames over budget
//      only when a single build was longer than the budget);
//   S3 cancellation: a teleport mid-flight cancels / discards the stale work; no chunk is ever built while out of range;
//      long prepares see StreamCancel and stop early;
//   S4 no leaks over ≥ 10 000 chunk cycles: builds == releases, payload pool bounded, slots recycled, managed heap flat,
//      ~0 B allocated per frame by the streamer;
//   S5 invalidation + LOD swaps without holes (every chunk of the edited area stays shown every frame);
//   S6 several foci (a server streaming around two players 3 km apart); Ready(radius); NodeStreamLayer nodes stay hidden
//      until their GPU fences (GpuUploads.Custom) are done;
//   S7 ChunkStore: round trip, sections + migrations, removed-instance bitsets + quantized edit tiles exact, background
//      save (main-thread snapshot cost), atomic commit under a simulated crash, corruption isolated to one chunk,
//      concurrent worker reads during writes and saves, reopen after many saves;
//   S8 (sketch, GL or WebGPU) meshes built on worker threads + GpuUploads within its budget render the same pixels as meshes
//      made on the main thread; no GPU call off the main thread; a GLB decoded on a worker (StreamedAssets) and instantiated
//      with fenced uploads renders the same pixels as GlbLoader.Parse.
using System.Diagnostics;
using System.Numerics;
using BdvEngine;
using BdvEngine.Streaming;
using GateKit;

bool cpuOnly = args.Contains("--cpu-only"), digestOnly = args.Contains("--digest");
if (args.Contains("--debug-b")) { var x = Flight.Run(budgetMs: 0.3, maxInFlight: 1, paced: false); Console.WriteLine($"frames {x.Frames} missing {x.Missing} mism {x.Mismatches}"); return 0; }
if (!digestOnly) Console.WriteLine($"Streaming gate — {Jobs.GraphWorkers} graph workers on {Environment.ProcessorCount} processors");

// ═════════════════════════════════ S1: determinism ═════════════════════════════════
{
    var a = Flight.Run(budgetMs: 2, maxInFlight: 0, paced: !digestOnly);
    if (digestOnly) { Console.WriteLine($"DIGEST {a.Digest:X16} chunks {a.Chunks}"); return 0; }
    var b = Flight.Run(budgetMs: 0.3, maxInFlight: 1, paced: false);
    var c = Flight.Run(budgetMs: 12, maxInFlight: 64, paced: false);
    Gate.Check("S1 flight == serial reference", a.Mismatches == 0 && a.Missing == 0 && a.Extra == 0,
        $"{a.Chunks} resident chunks in 3 layers after {a.Frames} frames: {a.Mismatches} content mismatches vs a serial recompute, {a.Missing} wanted but missing, {a.Extra} beyond the keep radius");
    foreach (var (x, nm) in new[] { (b, "b"), (c, "c") })
        if (x.Digest != a.Digest)
        {
            var onlyA = a.Keys.Except(x.Keys).Take(5); var onlyX = x.Keys.Except(a.Keys).Take(5);
            Gate.Info($"run {nm}: {x.Mismatches} mismatches, {x.Missing} missing, {x.Extra} extra; only in a: {string.Join(" | ", onlyA)}; only in {nm}: {string.Join(" | ", onlyX)}");
        }
    Gate.Check("S1 same result for any budget", a.Digest == b.Digest && a.Digest == c.Digest,
        $"digest {a.Digest:X16} (2 ms, default in flight, paced) / {b.Digest:X16} (0.3 ms, 1 in flight) / {c.Digest:X16} (12 ms, 64 in flight)");
    var child = Gate.Exec("dotnet", ["run", "-c", "Release", Path.Combine(Gate.Root, "tools/check_streaming.cs"), "--", "--digest"], Gate.Root,
        new Dictionary<string, string?> { ["BDV_JOBS_GRAPH"] = "1" }, 600);
    string? cd = Gate.Text(child.Output, @"DIGEST ([0-9A-F]{16})");
    Gate.Check("S1 same result with 1 graph worker", cd == a.Digest.ToString("X16"), $"child process BDV_JOBS_GRAPH=1: {cd ?? "no digest: " + child.Output.Trim().Split('\n').LastOrDefault()}");

    // ═════════════════════════════════ S2: budget ═════════════════════════════════
    Gate.Info($"paced flight (2 ms budget, builds 0.05–0.6 ms): streamer frame ms p50 {a.P50:F3} p95 {a.P95:F3} p99 {a.P99:F3} max {a.Max:F3}; work (build + release) p99 {a.WorkP99:F3}; longest single build {a.MaxBuild:F3} ms");
    // (wall-clock on a machine shared with other agents: a build preempted by the OS overshoots without any fault of the
    //  planner — up to 1.5 % of frames are tolerated, the p99 must hold)
    Gate.Check("S2 main-thread work within the budget", a.OverBudgetBeyondSingle <= Math.Max(3, a.Frames * 0.015) && a.WorkP99 <= 2.0 + 0.35,
        $"{a.OverBudget} of {a.Frames} frames over 2 ms + 0.25, {a.OverBudgetBeyondSingle} of them not explained by one build longer than the budget (≤ 1.5 % allowed: preemption); work p99 {a.WorkP99:F3} ms");
    Gate.Check("S2 tight budget still streams", b.Mismatches == 0 && b.Missing == 0, $"0.3 ms budget, 1 prepare in flight (unpaced): settled in {b.Frames} frames, {b.Mismatches} mismatches, {b.Missing} missing (one build per frame minimum)");
}

// ═════════════════════════════════ S3: cancellation ═════════════════════════════════
{
    var r = Teleports.Cancellation();
    Gate.Check("S3 stale work cancelled", r.Cancelled + r.Discarded > 0 && r.OutOfRangeBuilds == 0 && r.EarlyExits > 0,
        $"teleport 5 km mid-flight: {r.Cancelled} running prepares cancelled ({r.EarlyExits} saw StreamCancel and stopped early), {r.Discarded} prepared payloads discarded, {r.OutOfRangeBuilds} builds of out-of-range chunks");
}

// ═════════════════════════════════ S4: leaks over 10k cycles ═════════════════════════════════
{
    var r = Teleports.Leaks();
    Gate.Check("S4 builds == releases (10k+ cycles)", r.Builds >= 10_000 && r.Builds == r.Releases && r.ShownAfterClear == 0,
        $"{r.Builds} builds, {r.Releases} releases, {r.ShownAfterClear} left after Clear(); {r.Teleports} teleports");
    Gate.Check("S4 pools bounded", r.PayloadsCreated <= r.PeakSlots && r.SlotsAfter == 0,
        $"{r.PayloadsCreated} payloads made for {r.Builds} builds (≤ the peak of live chunk slots, {r.PeakSlots}: every other payload was reused); {r.SlotsAfter} slots alive after Clear()");
    Gate.Check("S4 managed heap flat, ~0 B per frame", r.HeapGrowthKB < 512 && r.BytesPerFrame < 256,
        $"heap {r.Heap0KB:F0} → {r.Heap1KB:F0} KB over the second half ({r.HeapGrowthKB:+0;-0} KB); {r.BytesPerFrame:F1} B allocated per streaming frame (callbacks allocation-free)");
}

// ═════════════════════════════════ S5: invalidation + LOD swaps without holes ═════════════════════════════════
{
    var r = Swaps.Run();
    Gate.Check("S5 invalidate without holes", r.HoleFrames == 0 && r.VersionsBumped == r.InArea && r.InArea > 0,
        $"{r.InArea} chunks in the edited area re-prepared at version + 1 and swapped in; frames with a hole: {r.HoleFrames}; swaps {r.Swaps}");
    Gate.Check("S5 LOD changes swap in place", r.LodSwaps > 0 && r.LodHoleFrames == 0 && r.LodMismatch == 0,
        $"walking 400 m: {r.LodSwaps} LOD swaps, {r.LodHoleFrames} frames with a hole, {r.LodMismatch} chunks at a wrong LOD after settling");
}

// ═════════════════════════════════ S6: foci, Ready, node layers + fences ═════════════════════════════════
{
    var r = NodesAndFoci.Run();
    Gate.Check("S6 two foci 3 km apart", r.FocusA && r.FocusB, $"both neighbourhoods resident ({r.Resident} chunks)");
    Gate.Check("S6 Ready(radius)", r.ReadyBefore == false && r.ReadyAfter, $"Ready(200) false while loading, true once settled");
    Gate.Check("S6 nodes hidden until uploaded", r.ShownBeforeFence == 0 && r.NodesShown > 0 && r.NodesAfterClear == 0,
        $"{r.NodesShown} chunk nodes under Root, {r.ShownBeforeFence} visible before their fence was done; {r.NodesAfterClear} left after Clear()");
}

// ═════════════════════════════════ S7: ChunkStore ═════════════════════════════════
StoreTests.Run();

// ═════════════════════════════════ S8: GPU uploads (sketch) ═════════════════════════════════
if (!cpuOnly)
{
    string shot = Gate.TempFile("upload.png");
    var o = Gate.RunSketch("sketches/stream_upload_test.cs", "--shot", shot, "--frames", "90", "--size", "640x400", "--nostats");
    bool pass = Gate.Has(o, "UPLOAD PASS");
    Gate.Check($"S8 worker meshes + budgeted uploads ({Gate.Backend})", pass,
        (Gate.Text(o, @"(UPLOAD (?:PASS|FAIL)[^\n]*)") ?? o.Trim().Split('\n').TakeLast(6).Aggregate("", (s, l) => s + " | " + l)));
    Gate.Check($"S8 streamed GLB == synchronous load ({Gate.Backend})", Gate.Has(o, "GLB PASS"),
        Gate.Text(o, @"(GLB (?:PASS|FAIL)[^\n]*)") ?? "no GLB line (the decode or its uploads did not finish within 120 s)");
}

return Gate.Report("Streaming gate: all checks passed", "Streaming gate FAILED");

// ═════════════════════════════════ the synthetic world ═════════════════════════════════

static class World
{
    // hashed value noise: deterministic, thread-safe, no tables
    static float Hash(int x, int z) { uint h = (uint)(x * 374761393 + z * 668265263); h = (h ^ (h >> 13)) * 1274126177u; return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777216f; }
    public static float Value(float x, float z)
    {
        int xi = (int)MathF.Floor(x), zi = (int)MathF.Floor(z); float fx = x - xi, fz = z - zi;
        fx = fx * fx * (3 - 2 * fx); fz = fz * fz * (3 - 2 * fz);
        float a = Hash(xi, zi), b = Hash(xi + 1, zi), c = Hash(xi, zi + 1), d = Hash(xi + 1, zi + 1);
        return a + (b - a) * fx + (c - a) * fz + (a - b - c + d) * fx * fz;
    }
    public static float Height(float x, float z) => Value(x / 300f, z / 300f) * 60 + Value(x / 70f, z / 70f) * 12 + Value(x / 17f, z / 17f) * 2;

    /// <summary>A chunk's content: a (n+1)² height grid at its LOD, hashed (FNV-1a over the float bits) — what Prepare computes.</summary>
    public static ulong Content(StreamChunk c, float[]? into = null, StreamCancel ct = default, Action? early = null)
    {
        int n = 32 >> Math.Min(c.Lod, 3);
        float step = c.Size / n;
        ulong h = 1469598103934665603UL ^ (ulong)(uint)c.Version * 31 ^ (ulong)(uint)c.Lod * 7;
        for (int j = 0; j <= n; j++)
        {
            if (ct.IsCancelled) { early?.Invoke(); return 0; }
            for (int i = 0; i <= n; i++)
            {
                float y = Height(c.MinX + i * step, c.MinZ + j * step) + c.Version * 0.25f;
                if (into != null) into[j * (n + 1) + i] = y;
                h = (h ^ BitConverter.SingleToUInt32Bits(y)) * 1099511628211UL;
            }
        }
        return h;
    }
}

sealed class Tile { public ulong Hash; public float[] Grid = new float[33 * 33]; public int Lod = -1, Version = -1; public bool Shown; }

static class Flight
{
    public sealed record Result(List<string> Keys, ulong Digest, int Chunks, int Frames, int Mismatches, int Missing, int Extra, double P50, double P95, double P99, double Max,
        double WorkP99, double MaxBuild, int OverBudget, int OverBudgetBeyondSingle);

    /// <summary>Three layers (64 m tiles with 3 LODs to 700 m; 32 m scatter to 300 m; 128 m data-only colliders to 1 km), a
    /// scripted flight: sprint 7.2 m/s with turns for 6 s, a 40 m/s leg, a 180° turn, rest until everything settled.</summary>
    public static Result Run(double budgetMs, int maxInFlight, bool paced)
    {
        var st = new WorldStreamer("flight") { BudgetMs = budgetMs };
        if (maxInFlight > 0) st.MaxInFlight = maxInFlight;
        var shown = new Dictionary<(string, long), ulong>();
        double maxBuild = 0;
        void AddTiles(string id, float size, float radius, float[]? lods, double buildUs)
        {
            st.Add(new StreamLayer<Tile>
            {
                Id = id, ChunkSize = size, Radius = radius, Lods = lods, Prefetch = 1.5f,
                LodHysteresis = 0,   // the final LODs are then a function of the final position only (the digest compares runs)
                Prepare = (c, t, ct) => { t.Hash = World.Content(c, t.Grid, ct); t.Lod = c.Lod; t.Version = c.Version; },
                Build = (c, t, b) =>
                {
                    // simulate main-thread work proportional to the content (0.05–0.6 ms)
                    double us = buildUs * (0.25 + (t.Hash & 7) / 7.0 * 0.75);
                    var sw = Stopwatch.StartNew(); while (sw.Elapsed.TotalMilliseconds * 1000 < us) { }
                    if (sw.Elapsed.TotalMilliseconds > maxBuild) maxBuild = sw.Elapsed.TotalMilliseconds;
                    return true;
                },
                Ready = (c, t) => { shown[(id, c.Key)] = t.Hash; t.Shown = true; },
                Release = (c, t) => { if (t.Shown) shown.Remove((id, c.Key)); t.Shown = false; },
                Reset = t => { t.Hash = 0; t.Lod = -1; t.Shown = false; },
            });
        }
        AddTiles("tiles", 64, 700, new[] { 200f, 420f }, 600);
        AddTiles("scatter", 32, 300, null, 200);
        st.Add(new StreamLayer<Tile> { Id = "colliders", ChunkSize = 128, Radius = 1000, Prepare = (c, t, ct) => t.Hash = World.Content(c, t.Grid, ct), Ready = (c, t) => shown[("colliders", c.Key)] = t.Hash, Release = (c, t) => shown.Remove(("colliders", c.Key)) });

        var pos = new Vector3(100, 0, -40); float yaw = 0.3f;
        var frameMs = new List<double>(); var workMs = new List<double>(); int over = 0, overBeyond = 0;
        double dt = 1 / 60.0; int frames = 0; bool rescanned = false;
        var clock = Stopwatch.StartNew();
        for (double t = 0; ; t += dt)
        {
            float speed = t < 6 ? 7.2f : t < 9 ? 40f : t < 12 ? 7.2f : 0;
            if (t < 6) yaw += (float)(0.25 * Math.Sin(t * 0.9) * dt);
            else if (t >= 9 && t < 10) yaw += (float)(Math.PI * dt);   // turn around
            var fwd = new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
            var vel = fwd * speed;
            pos += vel * (float)dt;
            st.SetFocus(pos, fwd, vel);
            double mb = maxBuild; maxBuild = 0;
            st.Update((float)dt);
            frames++;
            frameMs.Add(st.FrameMs);
            double work = 0; foreach (var L in st.Layers) work += L.Stats.FrameMs;
            workMs.Add(work);
            if (work > budgetMs + 0.25) { over++; if (maxBuild <= budgetMs) overBeyond++; }
            maxBuild = Math.Max(mb, maxBuild);
            if (paced) { double target = frames * dt * 1000; while (clock.Elapsed.TotalMilliseconds < target) Thread.Sleep(1); }
            else if ((frames & 7) == 0) Thread.Yield();   // an unpaced loop must not starve the workers on a loaded machine
            if (t > 12 && !rescanned) { st.Rescan(); rescanned = true; continue; }   // at rest: one scan from the final position
            if (t > 12 && st.Pending == 0) break;
            if (clock.Elapsed.TotalSeconds > 400) { Console.WriteLine("STUCK (400 s): " + st.Describe()); break; }   // (time, not frames: a swapping machine starves the workers)
        }
        // the reference: the wanted set at rest, each chunk recomputed serially
        int mism = 0, missing = 0, extra = 0, chunks = 0;
        ulong dig = 14695981039346656037UL;
        var keys = new List<(string, int, int, int, int, ulong)>();
        foreach (var L0 in st.Layers)
        {
            var L = (StreamLayer<Tile>)L0;
            L.ForEachReady((c, tile) =>
            {
                chunks++;
                float d = RectDist(c, pos);
                // the digest covers the definitive set (inside the load radius); the hysteresis band depends on the path's scan timing
                if (d <= L.Radius) keys.Add((L.Id, c.X, c.Z, c.Lod, c.Version, tile.Hash));
                if (World.Content(c) != tile.Hash) mism++;
                if (d > L.Radius * (1 + L.Hysteresis) + L.ChunkSize * 0.5f) extra++;
            });
            int R = (int)MathF.Ceiling(L.Radius / L.ChunkSize) + 1;
            int ci = (int)MathF.Floor(pos.X / L.ChunkSize), cj = (int)MathF.Floor(pos.Z / L.ChunkSize);
            for (int j = cj - R; j <= cj + R; j++) for (int i = ci - R; i <= ci + R; i++)
                {
                    if (RectDist(new StreamChunk(i, j, L.ChunkSize), pos) > L.Radius) continue;
                    if (!L.TryGet(i, j, out var tile)) missing++;
                    else if (L.Lods != null && tile.Lod != L.LodFor(RectDist(new StreamChunk(i, j, L.ChunkSize), pos), tile.Lod)) mism++;
                }
        }
        keys.Sort();
        foreach (var k in keys)
        {
            foreach (var v in new ulong[] { (ulong)k.Item1.Length, (ulong)(uint)k.Item2, (ulong)(uint)k.Item3, (ulong)k.Item4, (ulong)k.Item5, k.Item6 })
                dig = (dig ^ v) * 1099511628211UL;
        }
        st.Clear();
        frameMs.Sort(); workMs.Sort();
        double P(List<double> l, double q) => l.Count == 0 ? 0 : l[Math.Min(l.Count - 1, (int)(q * l.Count))];
        return new Result(keys.Select(k => $"{k.Item1} {k.Item2},{k.Item3} lod {k.Item4} v{k.Item5} {k.Item6:X}").ToList(), dig, chunks, frames, mism, missing, extra, P(frameMs, 0.5), P(frameMs, 0.95), P(frameMs, 0.99), frameMs.Count > 0 ? frameMs[^1] : 0,
            P(workMs, 0.99), workMs.Count > 0 ? workMs[^1] : 0, over, overBeyond);
    }

    public static float RectDist(StreamChunk c, Vector3 p)
    {
        float dx = MathF.Max(MathF.Max(c.MinX - p.X, 0), p.X - c.MaxX), dz = MathF.Max(MathF.Max(c.MinZ - p.Z, 0), p.Z - c.MaxZ);
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}

static class Teleports
{
    public sealed record CancelResult(long Cancelled, long Discarded, int OutOfRangeBuilds, int EarlyExits);
    public static CancelResult Cancellation()
    {
        var st = new WorldStreamer("cancel") { BudgetMs = 0.5 };
        int outOfRange = 0, early = 0, started = 0, parked = 0, moved = 0;
        Vector3 pos = new(0, 0, 0);
        var L = st.Add(new StreamLayer<Tile>
        {
            Id = "slow", ChunkSize = 32, Radius = 400, Prefetch = 0,
            // a slow prepare (~4 ms) that polls the token. [wyrdmark-terrain] event-based, not timed: the first two prepares
            // hold (polling the token) until the teleport cancels them, and the teleport waits until one of them is running,
            // so a prepare is always mid-flight when it happens however loaded the machine is (a 30 s cap keeps a broken
            // cancel from hanging the gate: it then exits without seeing the token and the check fails)
            Prepare = (c, t, ct) =>
            {
                t.Hash = World.Content(c, t.Grid);
                if (Interlocked.Increment(ref started) <= 2 && Volatile.Read(ref moved) == 0)
                {
                    Interlocked.Increment(ref parked);
                    long cap = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 30;
                    while (!ct.IsCancelled && Stopwatch.GetTimestamp() < cap) Thread.Sleep(1);
                }
                else
                {
                    long end = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 250;   // ~4 ms of "meshing", polling the token
                    while (Stopwatch.GetTimestamp() < end && !ct.IsCancelled) t.Hash = World.Content(c, t.Grid);
                }
                if (ct.IsCancelled) Interlocked.Increment(ref early);
            },
            Build = (c, t, b) => { if (Flight.RectDist(c, pos) > 400 * 1.15f + 16) outOfRange++; return true; },
        });
        // stream at least 8 frames (so some payloads are prepared / built) and until a prepare is held mid-flight
        var wait = Stopwatch.StartNew();
        for (int f = 0; (f < 8 || Volatile.Read(ref parked) == 0) && wait.Elapsed.TotalSeconds < 60; f++) { st.SetFocus(pos); st.Update(); Thread.Sleep(2); }
        Volatile.Write(ref moved, 1);
        pos = new Vector3(5000, 0, 5000);   // teleport: everything queued / preparing / prepared is stale now
        for (int f = 0; f < 4000 && (f < 5 || st.Pending > 0); f++) { st.SetFocus(pos); st.Update(); if (f % 4 == 0) Thread.Sleep(1); }
        var r = new CancelResult(L.Stats.Cancelled, L.Stats.Discarded, outOfRange, early);
        st.Clear();
        return r;
    }

    public sealed record LeakResult(long Builds, long Releases, int ShownAfterClear, int Teleports, int PayloadsCreated, int PeakSlots, int SlotsAfter,
        double Heap0KB, double Heap1KB, double HeapGrowthKB, double BytesPerFrame);
    public static LeakResult Leaks()
    {
        var st = new WorldStreamer("leaks") { BudgetMs = 8 };
        int shown = 0, peak = 0;
        var tiles = st.Add(new StreamLayer<Tile>
        {
            Id = "tiles", ChunkSize = 64, Radius = 500, Prefetch = 0, Lods = new[] { 250f },
            Prepare = static (c, t, ct) => t.Hash = World.Content(c, t.Grid, ct),
            Build = static (c, t, b) => true,
            Ready = (c, t) => { shown++; t.Shown = true; },
            Release = (c, t) => { if (t.Shown) shown--; t.Shown = false; },
        });
        var scatter = st.Add(new StreamLayer<Tile>
        {
            Id = "scatter", ChunkSize = 32, Radius = 260, Prefetch = 0,
            Prepare = static (c, t, ct) => t.Hash = World.Content(c, null, ct),
            Ready = (c, t) => { shown++; t.Shown = true; },
            Release = (c, t) => { if (t.Shown) shown--; t.Shown = false; },
        });
        var spots = new[] { new Vector3(0, 0, 0), new Vector3(3000, 0, 0), new Vector3(3000, 0, 3000), new Vector3(0, 0, 3000), new Vector3(1500, 0, 600) };
        int tp = 0; double heap0 = 0; long alloc0 = 0; int framesB = 0;
        long Builds() => tiles.Stats.Builds + scatter.Stats.Builds;
        while (Builds() < 11_000 && tp < 200)
        {
            var p = spots[tp % spots.Length];
            st.SetFocus(p);
            for (int f = 0, tc0 = Environment.TickCount; Environment.TickCount - tc0 < 120_000; f++)
            {
                st.SetFocus(p); st.Update();
                if (tp >= 10) framesB++;
                if (f > 2 && st.Pending == 0) break;
                if (f % 8 == 0) Thread.Yield();
            }
            tp++;
            if (tp == 10)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                heap0 = GC.GetTotalMemory(true) / 1024.0;
                alloc0 = GC.GetTotalAllocatedBytes(precise: true);
                framesB = 0;
            }
        }
        long alloc1 = GC.GetTotalAllocatedBytes(precise: true);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        double heap1 = GC.GetTotalMemory(true) / 1024.0;
        st.Clear();
        var r = new LeakResult(Builds(), tiles.Stats.Releases + scatter.Stats.Releases, shown, tp, tiles.PayloadsCreated + scatter.PayloadsCreated, tiles.PeakLiveChunks + scatter.PeakLiveChunks,
            tiles.LiveChunks + scatter.LiveChunks, heap0, heap1, heap1 - heap0, framesB > 0 ? (alloc1 - alloc0) / (double)framesB : 0);
        return r;
    }
}

static class Swaps
{
    public sealed record Result(int InArea, int VersionsBumped, int HoleFrames, long Swaps, long LodSwaps, int LodHoleFrames, int LodMismatch);
    public static Result Run()
    {
        var st = new WorldStreamer("swaps") { BudgetMs = 1 };
        var shownBy = new Dictionary<long, int>();   // key → shown count (0 = hole, 2 = overlap)
        var L = st.Add(new StreamLayer<Tile>
        {
            Id = "tiles", ChunkSize = 64, Radius = 500, Prefetch = 0, Lods = new[] { 150f, 320f },
            Prepare = static (c, t, ct) => { t.Hash = World.Content(c, t.Grid, ct); t.Version = c.Version; t.Lod = c.Lod; },
            Build = static (c, t, b) => true,
            Ready = (c, t) => { shownBy[c.Key] = shownBy.GetValueOrDefault(c.Key) + 1; t.Shown = true; },
            Release = (c, t) => { if (t.Shown) shownBy[c.Key] = shownBy.GetValueOrDefault(c.Key) - 1; t.Shown = false; },
        });
        var pos = new Vector3(20, 0, 20);
        // settle at the final position: one scan from exactly here (a layer rescans after ChunkSize / 8 of movement), then wait
        void Settle() { st.Rescan(); var t = Stopwatch.StartNew(); for (int f = 0; t.Elapsed.TotalSeconds < 120; f++) { st.SetFocus(pos); st.Update(); if (f > 2 && st.Pending == 0) break; if (f % 8 == 0) Thread.Yield(); } }
        Settle();
        // edit a 150 m area: every chunk touching it is re-prepared at version + 1
        var area = new List<long>();
        for (int j = -2; j <= 0; j++) for (int i = -2; i <= 0; i++) if (L.TryGet(i, j, out _)) area.Add(StreamChunk.Pack(i, j));   // the chunks touching [-100, 50]²
        st.Invalidate("tiles", -100, -100, 50, 50);
        int holes = 0;
        for (int f = 0, tc0 = Environment.TickCount; Environment.TickCount - tc0 < 120_000; f++)
        {
            st.SetFocus(pos); st.Update();
            foreach (var k in area) if (shownBy.GetValueOrDefault(k) != 1) { holes++; break; }
            if (f > 2 && st.Pending == 0) break;
            if (f % 8 == 0) Thread.Yield();
        }
        int bumped = 0;
        foreach (var k in area) { var (x, z) = StreamChunk.Unpack(k); if (L.TryGet(x, z, out var t) && t.Version == 1) bumped++; }
        long swaps0 = L.Stats.Swaps;
        // walk 400 m: chunks change LOD on both sides; every shown chunk stays shown through its swap
        int lodHoles = 0;
        var tracked = new List<long>(shownBy.Where(kv => kv.Value == 1).Select(kv => kv.Key));
        for (int f = 0; f < 400; f++)
        {
            pos.X += 1f;
            st.SetFocus(pos); st.Update();
            foreach (var k in tracked)
            {
                var (x, z) = StreamChunk.Unpack(k);
                var c = new StreamChunk(x, z, 64);
                if (Flight.RectDist(c, pos) < 500 && shownBy.GetValueOrDefault(k) != 1) { lodHoles++; break; }
            }
            Thread.Sleep(1);
        }
        Settle();
        int wrong = 0;
        L.ForEachReady((c, t) => { if (t.Lod != L.LodFor(Flight.RectDist(c, pos), t.Lod)) wrong++; });
        var r = new Result(area.Count, bumped, holes, swaps0, L.Stats.Swaps - swaps0, lodHoles, wrong);
        st.Clear();
        return r;
    }
}

static class NodesAndFoci
{
    public sealed record Result(bool FocusA, bool FocusB, int Resident, bool ReadyBefore, bool ReadyAfter, int NodesShown, int ShownBeforeFence, int NodesAfterClear);
    public static Result Run()
    {
        var st = new WorldStreamer("nodes") { BudgetMs = 4 };
        var uploaded = new HashSet<SimObject>();
        int shownEarly = 0;
        var nodes = st.Add(new NodeStreamLayer("props", 64, 300)
        {
            PrepareObj = static (c, ct) => World.Content(c, null, ct),
            BuildNode = (c, plan, b) =>
            {
                var n = new SimObject(-1, $"props {c.X},{c.Z}");
                // the node's GPU data: a custom upload marks it (GpuUploads pumped below, 3 per frame)
                b.Await(GpuUploads.Custom(o => uploaded.Add((SimObject)o!), n, 1 << 20));
                return n;
            },
            UpdateNode = (n, d, dt) => { if (n.Visible && !uploaded.Contains(n)) shownEarly++; },
        });
        st.SetFocus(new Vector3(0, 0, 0));
        int fb = st.AddFocus(new StreamFocus(new Vector3(3000, 0, 0)));
        bool readyBefore = true;
        for (int f = 0, tc0 = Environment.TickCount; Environment.TickCount - tc0 < 120_000; f++)
        {
            st.Update(1 / 60f);
            GpuUploads.Pump(double.PositiveInfinity, 3L << 20);
            if (f == 1) readyBefore = st.Ready(200);
            foreach (var ch in st.Root.Children) if (ch.Visible && !uploaded.Contains(ch)) shownEarly++;
            if (f > 2 && st.Pending == 0 && GpuUploads.Queued == 0) break;
            if (f % 8 == 0) Thread.Yield();
        }
        bool a = nodes.TryGet(0, 0, out _) && nodes.TryGet(-1, -1, out _), b = nodes.TryGet(46, 0, out _) && nodes.TryGet(47, -1, out _);
        int shown = st.Root.Children.Count(ch => ch.Visible);
        var r0 = (a, b, nodes.Stats.Resident, readyBefore, st.Ready(200), shown, shownEarly);
        st.Clear();
        return new Result(r0.a, r0.b, r0.Resident, r0.readyBefore, r0.Item5, r0.shown, r0.shownEarly, st.Root.Children.Count);
    }
}

static class StoreTests
{
    public static void Run()
    {
        string dir = Gate.TempFile("store");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);

        // ── round trip with sections, bitsets, quantized tiles, global data ──
        var rng = new Random(5);
        var recs = new Dictionary<(int, int), int[]>();
        var removed = new Dictionary<(int, int), BitSet>();
        var edits = new Dictionary<(int, int), float[]>();
        int bytesIn = 0;
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 1, Seed = 1234, ChunkSize = 64 }))
        {
            s.Section("recs", 1); s.Section("veg.removed", 1); s.Section("terrain.edits", 1);
            for (int k = 0; k < 2500; k++)
            {
                int cx = rng.Next(-78, 78), cz = rng.Next(-78, 78);
                var r = Enumerable.Range(0, rng.Next(1, 30)).Select(_ => rng.Next()).ToArray();
                recs[(cx, cz)] = r;
                s.Write(cx, cz, "recs", w => { w.VarUInt((ulong)r.Length); foreach (var v in r) w.VarInt(v); });
                if (k % 3 == 0)
                {
                    var b = new BitSet(2000); for (int q = 0; q < 4; q++) b.Set(rng.Next(2000));
                    removed[(cx, cz)] = b; s.Write(cx, cz, "veg.removed", b.Write);
                }
                if (k % 7 == 0)
                {
                    var e = new float[65 * 65]; for (int q = 0; q < 200; q++) e[rng.Next(e.Length)] = MathF.Round((float)(rng.NextDouble() * 4 - 2) / 0.01f) * 0.01f;
                    edits[(cx, cz)] = e; s.Write(cx, cz, "terrain.edits", w => w.QuantizedFloats(e, 0.01f));
                }
            }
            s.Global.Write("world", w => { w.String("Midgard"); w.I64(1234); w.VarUInt(4242); });
            var t0 = Stopwatch.StartNew();
            var ticket = s.SaveAsync();
            double callMs = t0.Elapsed.TotalMilliseconds;
            ticket.Wait();
            bytesIn = (int)ticket.BytesWritten;
            Gate.Check("S7 background save", ticket.Ok && callMs < 15, $"{ticket.ChunksWritten} chunks in {ticket.RegionsWritten} regions, {ticket.BytesWritten / 1024.0:F0} KB: SaveAsync returned in {callMs:F2} ms (snapshot {ticket.SnapshotMs:F2} ms), written in the background in {ticket.WriteMs:F0} ms");
        }
        int bad = 0;
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 1 }))
        {
            foreach (var ((cx, cz), r) in recs)
            {
                if (!s.TryRead(cx, cz, "recs", out var rd)) { bad++; continue; }
                int n = rd.Count(); if (n != r.Length) { bad++; continue; }
                for (int i = 0; i < n; i++) if (rd.VarInt() != r[i]) { bad++; break; }
            }
            foreach (var ((cx, cz), b) in removed)
            {
                if (!s.TryRead(cx, cz, "veg.removed", out var rd)) { bad++; continue; }
                var b2 = BitSet.Read(ref rd);
                if (!b.Words.SequenceEqual(b2.Words)) bad++;
            }
            var buf = new float[65 * 65];
            foreach (var ((cx, cz), e) in edits)
            {
                if (!s.TryRead(cx, cz, "terrain.edits", out var rd)) { bad++; continue; }
                rd.QuantizedFloats(buf);
                for (int i = 0; i < e.Length; i++) if (MathF.Abs(buf[i] - e[i]) > 0.0051f) { bad++; break; }
            }
            bool g = s.Global.TryRead("world", out var gr) && gr.String() == "Midgard" && gr.I64() == 1234 && gr.VarUInt() == 4242;
            bool pristine = !s.Has(500, 500) && !s.TryRead(500, 500, "recs", out _);
            Gate.Check("S7 round trip", bad == 0 && g && pristine && s.Seed == 1234,
                $"{recs.Count} chunks of records, {removed.Count} removed-instance bitsets, {edits.Count} quantized 65² edit tiles (exact to 0.005 m), global data, seed: {bad} differences; an unwritten chunk is pristine");
        }

        // ── migrations: recs v1 (varint list) → v2 (count + int32 + a flag) → v3 (+ a string) ──
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 2 }, (st, from, to) => st.Global.Write("upgraded", w => w.VarUInt((ulong)(from * 10 + to)))))
        {
            s.Section("recs", 3)
             .Migrate(1, (ref ChunkReader r, ChunkWriter w) => { int n = r.Count(); w.VarUInt((ulong)n); for (int i = 0; i < n; i++) w.I32((int)r.VarInt()); w.Bool(true); })
             .Migrate(2, (ref ChunkReader r, ChunkWriter w) => { w.Raw(r.All); w.String("v3"); });
            int ok = 0, wrong = 0;
            foreach (var ((cx, cz), r) in recs.Take(300))
            {
                if (!s.TryRead(cx, cz, "recs", out var rd) || rd.Version != 3) { wrong++; continue; }
                int n = rd.Count(); bool same = n == r.Length;
                for (int i = 0; i < n && same; i++) same = rd.I32() == r[i];
                same = same && rd.Bool() && rd.String() == "v3";
                if (same) ok++; else wrong++;
            }
            bool up = s.Global.TryRead("upgraded", out var ur) && ur.VarUInt() == 12;
            s.Save();
            Gate.Check("S7 migrations", wrong == 0 && ok == 300 && s.Migrated >= 300 && up, $"300 chunks read through 1 → 2 → 3 ({s.Migrated} sections upgraded, written back by the next save); schema hook 1 → 2 ran: {up}");
        }
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 2 }))
        {
            s.Section("recs", 3);
            var (cx, cz) = recs.Keys.First();
            bool v3 = s.TryRead(cx, cz, "recs", out var rd) && rd.Version == 3;
            Gate.Check("S7 migrated data persisted", v3 && s.StoredSchema == 2, $"after a reopen the upgraded sections are stored at v3 (stored schema {s.StoredSchema})");
        }

        // ── atomic commit: a save that dies before the manifest leaves the previous save intact ──
        var crash = typeof(ChunkStore).GetField("CrashBeforeCommit", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 2 }))
        {
            s.Section("recs", 3);
            var (cx, cz) = recs.Keys.First();
            s.Write(cx, cz, "recs", w => w.String("NEW — must not survive the crash"));
            s.Write(9999, 9999, "recs", w => w.String("new chunk"));
            crash.SetValue(null, true);
            var t = s.SaveAsync(); t.Wait();
            crash.SetValue(null, false);
            Gate.Info($"(simulated crash: save error = {t.Error?.Message})");
        }
        int leftover = Directory.GetFiles(dir, "r.*").Length;
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 2 }))
        {
            s.Section("recs", 3);
            var (cx, cz) = recs.Keys.First();
            bool old = s.TryRead(cx, cz, "recs", out var rd) && rd.Count() == recs[(cx, cz)].Length;
            bool noNew = !s.Has(9999, 9999);
            int after = Directory.GetFiles(dir, "r.*").Length;
            Gate.Check("S7 crash before commit", old && noNew && after <= leftover, $"previous data intact {old}, the uncommitted chunk absent {noNew}; orphan region files removed at open ({leftover} → {after})");
        }

        // ── corruption: one flipped byte damages one chunk, not the region or the store ──
        string? file = Directory.GetFiles(dir, "r.*.bin").OrderBy(f => new FileInfo(f).Length).Last();
        var bytes = File.ReadAllBytes(file);
        bytes[bytes.Length - 3] ^= 0x5A;   // inside the last chunk's blob
        File.WriteAllBytes(file, bytes);
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 2 }))
        {
            s.Section("recs", 3);
            int readable = 0, unreadable = 0;
            foreach (var (cx, cz) in recs.Keys) { if (s.Has(cx, cz)) readable++; else unreadable++; }
            Gate.Check("S7 corruption isolated", s.Corrupt.Count == 1 && unreadable <= 1 && readable >= recs.Count - 1,
                $"{s.Corrupt.Count} corrupt chunk reported ({(s.Corrupt.Count > 0 ? s.Corrupt[0] : "-")}); {readable} of {recs.Count} chunks still read");
        }

        // ── concurrent reads on workers while the main thread writes and saves ──
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 2 }))
        {
            s.Section("recs", 3); s.Section("stress", 1);
            var keys = recs.Keys.ToArray();
            int readErrors = 0, reads = 0; bool stop = false;
            Action<object?> reader = _ =>
            {
                var rr = new Random(Environment.CurrentManagedThreadId);
                while (!Volatile.Read(ref stop))
                {
                    var (cx, cz) = keys[rr.Next(keys.Length)];
                    try { if (s.TryRead(cx, cz, "stress", out var rd)) { int a = rd.I32(), b = rd.I32(); if (a != -b) Interlocked.Increment(ref readErrors); } }
                    catch { Interlocked.Increment(ref readErrors); }
                    Interlocked.Increment(ref reads);
                }
            };
            var hs = Enumerable.Range(0, 4).Select(_ => Jobs.Run(reader, null, default, JobPriority.Low)).ToArray();
            int saves = 0; var sw = Stopwatch.StartNew();
            for (int it = 0; sw.ElapsedMilliseconds < 1500; it++)
            {
                var (cx, cz) = keys[it % keys.Length];
                s.Write(cx, cz, "stress", w => { w.I32(it); w.I32(-it); });
                if (it % 400 == 0) { s.SaveAsync(); saves++; }
            }
            Volatile.Write(ref stop, true);
            Jobs.Combine(hs).Complete();
            s.Flush();
            Gate.Check("S7 concurrent reads + saves", readErrors == 0 && reads > 1000 && s.LastSave?.Ok == true,
                $"{reads} worker reads during {saves} background saves of main-thread writes: {readErrors} torn / failed reads");
        }
        using (var s = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 2 }))
        {
            s.Section("stress", 1);
            int stress = recs.Keys.Count(k => s.Has(k.Item1, k.Item2, "stress"));
            long total = Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length);
            Gate.Check("S7 reopen after many saves", stress > 0 && Directory.GetFiles(dir, "manifest.tmp").Length == 0,
                $"{stress} chunks with the last stress section; {Directory.GetFiles(dir, "r.*.bin").Length} region files (old generations deleted), {total / 1024.0:F0} KB on disk");
        }
    }
}

#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-streaming] GpuUploads check (tools/check_streaming.cs S8): 200 terrain-like tiles are meshed on graph-worker
// threads (the Mesh CPU-only constructor), uploaded by GpuUploads within a tight per-frame budget and shown only once their
// fence is done; then the same tiles are built on the main thread (lazy upload at the first draw). Both sets must render
// the same pixels, uploads must respect the budget, and no GPU call may happen off the main thread.
//   dotnet run sketches/stream_upload_test.cs -- --shot /tmp/u.png --frames 90 --size 640x400 --nostats
using System.Diagnostics;
using System.Numerics;
using BdvEngine;

const int Nx = 20, Nz = 10, Seg = 24;
const float Size = 8f;
const double BudgetMs = 0.25; const long BudgetBytes = 192 * 1024;

var meshesA = new Mesh?[Nx * Nz];
var nodesA = new SimObject[Nx * Nz];
var fences = new GpuFence[Nx * Nz];
var jobs = new JobHandle[Nx * Nz];
var mats = new Material[4];
SimObject rootA = null!, rootB = null!;
bool queued = false, done = false; int frame = 0, uploadFrames = 0, overBudget = 0, shownEarly = 0;
double maxUploadMs = 0, firstUploadMs = 0, workerMs = 0, mainBuildMs = 0;
long workerMsTicks = 0;
// GLB phase: an exported-asset-like model decoded on a worker (StreamedAssets) vs loaded synchronously
string glbPath = Path.Combine(AppContext.BaseDirectory.Contains("/bin/") ? Directory.GetCurrentDirectory() : Directory.GetCurrentDirectory(), "src/Examples/Netherreign/assets/models/vil_f_fountain.glb");
StreamedAsset? glb = null; SimObject? glbA = null; var glbFences = new List<GpuFence>(); int glbPhase = 0; double glbInstMs = 0;

static (float[] V, ushort[] I) MakeTile(int tx, int tz)
{
    int n = Seg + 1;
    var v = new float[n * n * 8];
    float H(float x, float z) => MathF.Sin(x * 0.37f + tx) * 0.6f + MathF.Cos(z * 0.29f - tz * 0.7f) * 0.5f + MathF.Sin((x + z) * 1.3f) * 0.12f;
    for (int j = 0; j < n; j++)
        for (int i = 0; i < n; i++)
        {
            float x = tx * Size + i * Size / Seg, z = tz * Size + j * Size / Seg;
            float y = H(x, z);
            float hx = H(x - 0.1f, z) - H(x + 0.1f, z), hz = H(x, z - 0.1f) - H(x, z + 0.1f);
            var nr = Vector3.Normalize(new Vector3(hx, 0.2f, hz));
            int o = (j * n + i) * 8;
            v[o] = x; v[o + 1] = y; v[o + 2] = z; v[o + 3] = nr.X; v[o + 4] = nr.Y; v[o + 5] = nr.Z; v[o + 6] = i / (float)Seg; v[o + 7] = j / (float)Seg;
        }
    var idx = new ushort[Seg * Seg * 6]; int k = 0;
    for (int j = 0; j < Seg; j++)
        for (int i = 0; i < Seg; i++)
        {
            ushort a = (ushort)(j * n + i), b = (ushort)(a + 1), c = (ushort)(a + n), d = (ushort)(c + 1);
            idx[k++] = a; idx[k++] = c; idx[k++] = b; idx[k++] = b; idx[k++] = c; idx[k++] = d;
        }
    return (v, idx);
}

Sketch.Run(setup: w =>
{
    w.Camera.Perspective(fovDegrees: 50f, near: 0.5f, far: 400f);
    w.Camera.Position = new Vector3(Nx * Size / 2, 70, Nz * Size / 2 + 60);
    w.Camera.LookAt(new Vector3(Nx * Size / 2, 0, Nz * Size / 2));
    w.Add(new DirectionalLight(new Vector3(-0.4f, -1f, -0.3f)));
    w.Environment.Sky = new Vector3(0.55f, 0.62f, 0.72f);
    w.Environment.Ambient = new Vector3(0.35f, 0.35f, 0.4f);
    mats[0] = Materials.New(color: new Color(107, 140, 77)); mats[1] = Materials.New(color: new Color(140, 128, 97));
    mats[2] = Materials.New(color: new Color(89, 120, 84)); mats[3] = Materials.New(color: new Color(153, 153, 148));
    rootA = new SimObject(w.NextId(), "workerTiles"); rootB = new SimObject(w.NextId(), "mainTiles");
    w.Add(rootA); w.Add(rootB);
    rootB.Visible = false;
    GpuUploads.BudgetMs = BudgetMs; GpuUploads.BudgetBytes = BudgetBytes;
    if (File.Exists(glbPath)) glb = StreamedAssets.Request(glbPath);   // decode queued on a graph worker now
    // [wyrdmark-terrain] event-based end: the shot (and exit) waits until both checks have printed — the worker decode and
    // the fenced uploads finish whenever the shared machine lets them — never before --frames, and at most 120 s (a stuck
    // decode / upload then shows as a missing line, a failure)
    int minFrames = 30; { var av = Environment.GetCommandLineArgs(); int fi = Array.IndexOf(av, "--frames"); if (fi >= 0 && fi + 1 < av.Length) int.TryParse(av[fi + 1], out minFrames); }
    var life = Stopwatch.StartNew();
    Engine.CaptureGate = () => frame >= minFrames && ((done && glbPhase == 3) || life.Elapsed.TotalSeconds > 120);
    // mesh every tile on the graph workers: arrays AND the Mesh object (no GPU call until uploaded)
    for (int t = 0; t < Nx * Nz; t++)
    {
        jobs[t] = Jobs.Run(static s =>
        {
            var (arr, slot) = ((Mesh?[], int))s!;
            long t0 = Stopwatch.GetTimestamp();
            var (v, i) = MakeTile(slot % Nx, slot / Nx);
            arr[slot] = new Mesh(v, i);
            Interlocked.Add(ref Ticks.Worker, Stopwatch.GetTimestamp() - t0);
        }, (meshesA, t), priority: JobPriority.Low);
    }
},
update: (w, dt) =>
{
    frame++;
    // the previous frame's pump
    if (queued && GpuUploads.LastItems > 0)
    {
        uploadFrames++;
        if (uploadFrames > 1) maxUploadMs = Math.Max(maxUploadMs, GpuUploads.LastMs); else firstUploadMs = GpuUploads.LastMs;   // the first pump pays one-time setup
        if (GpuUploads.LastItems > 1 && GpuUploads.LastMs > BudgetMs + 0.25) overBudget++;
    }
    if (!queued && jobs.All(j => j.IsCompleted))
    {
        for (int t = 0; t < meshesA.Length; t++)
        {
            var n = new SimObject(w.NextId(), $"tileA{t}") { Visible = false };
            n.AddComponent(new MeshComponent(meshesA[t]!, mats[t % 4]));
            rootA.AddChild(n);
            nodesA[t] = n;
            fences[t] = GpuUploads.Mesh(meshesA[t]!);
        }
        queued = true;
    }
    if (queued && !done)
    {
        bool all = true;
        for (int t = 0; t < nodesA.Length; t++)
        {
            if (fences[t].IsDone) nodesA[t].Visible = true; else all = false;
            if (nodesA[t].Visible && !meshesA[t]!.IsUploaded) shownEarly++;
        }
        if (all && frame > 5)
        {
            done = true;
            var cam = w.Camera; var env = w.Environment;
            byte[] a = Snapshot.Render(w.Scene, cam, env, 320, 200, transparentBackground: false);
            // the same tiles made on the main thread, drawn (uploaded lazily) by the snapshot
            var sw = Stopwatch.StartNew();
            for (int t = 0; t < Nx * Nz; t++)
            {
                var (v, i) = MakeTile(t % Nx, t / Nx);
                var n = new SimObject(w.NextId(), $"tileB{t}");
                n.AddComponent(new MeshComponent(new Mesh(v, i), mats[t % 4]));
                rootB.AddChild(n);
            }
            mainBuildMs = sw.Elapsed.TotalMilliseconds;
            rootA.Visible = false; rootB.Visible = true;
            byte[] b = Snapshot.Render(w.Scene, cam, env, 320, 200, transparentBackground: false);
            rootA.Visible = true; rootB.Visible = false;
            int diff = 0; for (int k = 0; k < a.Length; k++) if (a[k] != b[k]) diff++;
            int lit = 0; for (int k = 0; k < a.Length; k += 4) if (Math.Abs(a[k] - a[k + 1]) > 8) lit++;   // the tiles are on screen (not just sky)
            int off = BdvEngine.Rhi.RhiGl.OffThreadCalls;
            workerMs = Ticks.Worker * 1000.0 / Stopwatch.Frequency;
            bool ok = diff == 0 && lit > 1000 && overBudget <= 1 && shownEarly == 0 && off == 0 && uploadFrames >= 3;   // (1 frame of wall-clock noise tolerated on a shared machine)
            glbPhase = glb != null ? 1 : 3;
            Console.WriteLine($"UPLOAD {(ok ? "PASS" : "FAIL")}: {Nx * Nz} worker-meshed tiles ({GpuUploads.TotalBytes / 1024} KB) uploaded over {uploadFrames} frames, " +
                $"max {maxUploadMs:F3} ms per frame after the first ({firstUploadMs:F3} ms: one-time setup) (budget {BudgetMs} ms / {BudgetBytes / 1024} KB; {overBudget} frames over), {shownEarly} shown before upload; " +
                $"pixels worker vs main-thread meshes: {diff} bytes differ ({lit} tile pixels); off-thread GPU calls {off}; meshing {workerMs:F1} ms on workers vs {mainBuildMs:F1} ms on the main thread");
        }
    }
    // ── GLB: decoded on a worker, instantiated with fenced uploads, shown only when uploaded; == the synchronous loader ──
    if (glbPhase == 1 && glb!.IsDecoded)
    {
        var sw = Stopwatch.StartNew();
        glbA = glb.Instantiate(w.NextId, glbFences);
        glbInstMs = sw.Elapsed.TotalMilliseconds;
        glbA.Visible = false; glbA.Transform.Position = new Vector3(-500, 0, 0);
        w.Add(glbA);
        glbPhase = 2;
    }
    else if (glbPhase == 2 && glbFences.All(f => f.IsDone))
    {
        glbPhase = 3;
        glbA!.Visible = true; rootA.Visible = false;
        Vector3 mn = new(float.MaxValue), mx = new(float.MinValue);
        foreach (var m in glb!.Glb!.AllMeshes) { mn = Vector3.Min(mn, m.BoundsMin); mx = Vector3.Max(mx, m.BoundsMax); }
        var c = (mn + mx) * 0.5f + new Vector3(-500, 0, 0); float r = Math.Max(0.5f, (mx - mn).Length());
        var cam = new Camera(); cam.Perspective(45f, 0.05f, 200f); cam.Position = c + new Vector3(r * 0.9f, r * 0.55f, r * 1.1f); cam.LookAt(c);
        byte[] a = Snapshot.Render(w.Scene, cam, w.Environment, 320, 240, transparentBackground: false);
        var bytes = File.ReadAllBytes(glbPath);
        var sw = Stopwatch.StartNew();
        var glbB = GlbLoader.Parse(bytes, "fountain_sync", w.NextId);
        double syncMs = sw.Elapsed.TotalMilliseconds;
        glbB.Transform.Position = new Vector3(-500, 0, 0);
        w.Add(glbB);
        glbA.Visible = false;
        byte[] b = Snapshot.Render(w.Scene, cam, w.Environment, 320, 240, transparentBackground: false);
        int diff = 0, peak = 0; for (int k = 0; k < a.Length; k++) { int dd = Math.Abs(a[k] - b[k]); if (dd > 0) diff++; if (dd > peak) peak = dd; }
        int obj = 0; for (int k = 0; k < a.Length; k += 4) if (Math.Abs(a[k] - 140) + Math.Abs(a[k + 1] - 158) + Math.Abs(a[k + 2] - 184) > 30) obj++;
        bool ok = diff == 0 && obj > 500 && glbFences.Count > 0;
        Console.WriteLine($"GLB {(ok ? "PASS" : "FAIL")}: {Path.GetFileName(glbPath)} decoded on a worker in {glb.Glb.DecodeMs:F1} ms ({glb.Glb.AllMeshes.Count()} meshes, {glb.Glb.Bytes / 1024} KB), " +
            $"instantiated on the main thread in {glbInstMs:F2} ms with {glbFences.Count} fenced uploads (synchronous Parse: {syncMs:F1} ms); pixels vs the synchronous loader: {diff} bytes differ (peak {peak}, {obj} model pixels)");
        glbA.Visible = true; rootA.Visible = true; glbB.Visible = false;
    }
});

static class Ticks { public static long Worker; }

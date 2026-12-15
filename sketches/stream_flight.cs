#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-streaming] ENGINE TEST RIG — placeholder geometry (NOT WYRDMARK assets): a synthetic 10 km island streamed by
// the engine WorldStreamer while the camera travels across it, to measure the main thread's streaming cost.
// Layers: terrain tiles 64 m to 1.5 km (3 LODs, CPU meshes made on graph workers, uploaded by GpuUploads within its budget,
// shown when their fences are done), far tiles 512 m to the whole disc, trees (instanced) 64 m to 700 m, rocks 32 m to
// 300 m, collider heightfields 64 m to 192 m (data only).
//
//   dotnet run -c Release sketches/stream_flight.cs -- --fixed-dt 0.016667 --exit-after 1800 --speed 7.2      (sprint, measure)
//   dotnet run -c Release sketches/stream_flight.cs -- --shot rig_flight.png --frames 600 --size 1600x900 --view high
//   args: --speed m/s (7.2 = WYRDMARK sprint) · --view ground|high · --budget ms (streamer) · --upload-budget ms · --seed n
using System.Diagnostics;
using System.Numerics;
using BdvEngine;
using BdvEngine.Gui;
using BdvEngine.Streaming;

var argv = Environment.GetCommandLineArgs();
float Arg(string name, float def) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length && float.TryParse(argv[i + 1], System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def; }
string SArg(string name, string def) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : def; }
float speed = Arg("--speed", 7.2f);
bool high = SArg("--view", "ground") == "high";
Island.Seed = (int)Arg("--seed", 7);

World world = null!;
var streamer = new WorldStreamer("rig") { BudgetMs = Arg("--budget", 2.0f) };
GpuUploads.BudgetMs = Arg("--upload-budget", 1.5f);
Material terrainMat = null!, treeMat = null!, trunkMat = null!, rockMat = null!;
Mesh treeMesh = null!, trunkMesh = null!, rockMesh = null!;
var ui = new Root();
Box hud = null!;
Vector3 pos = new(-1800, 0, -2600), vel;
float yaw = 0.62f, t = 0;
var samples = new List<(double Stream, double Upload, double Frame, int Uploaded)>(4096);
var scanMs = new List<double>(4096);
int frame = 0; long frameT0 = Stopwatch.GetTimestamp();
int gc0 = 0, gc1 = 0, gc2 = 0; long alloc0 = 0;
double hudT = 0;

Sketch.Run(setup: w =>
{
    world = w;
    w.Camera.Perspective(fovDegrees: 62f, near: 0.3f, far: 9000f);
    w.Add(new DirectionalLight(new Vector3(-0.45f, -0.75f, -0.35f)));
    w.Environment.Ambient = new Vector3(0.36f, 0.38f, 0.44f);
    var sky = w.Environment.SkyGradient;
    sky.Enabled = true; sky.Horizon = new Vector3(0.78f, 0.84f, 0.90f); sky.Zenith = new Vector3(0.30f, 0.46f, 0.72f); sky.Ground = new Vector3(0.35f, 0.38f, 0.40f);
    var fog = w.Environment.Fog; fog.Enabled = true; fog.Density = 0.00028f; fog.UseSkyColor = true;

    terrainMat = Materials.New(color: Color.White);
    treeMat = Materials.New(color: new Color(58, 84, 52)); trunkMat = Materials.New(color: new Color(84, 64, 46)); rockMat = Materials.New(color: new Color(128, 124, 118));
    treeMesh = Rig.Cone(7, 2.4f, 9f, 2.2f); trunkMesh = Rig.Cone(5, 0.35f, 2.6f, 0f, 0.3f); rockMesh = Rig.Rock();
    var water = Mesh.Plane(1f);
    var sea = w.Add(water, Materials.New(color: new Color(46, 92, 120))).Scale(30000, 1, 30000).At(0, 0.2f, 0);

    w.Add(streamer.Root);
    var nodeId = new Func<int>(() => w.NextId());

    // ── terrain: near tiles (3 LODs) + far tiles; meshes made on the workers, uploads fenced ──
    void TerrainLayer(string id, float size, float radius, float[]? lods, int seg0, float drop, int order)
    {
        streamer.Add(new StreamLayer<Tile>
        {
            Id = id, ChunkSize = size, Radius = radius, Lods = lods, Order = order, Prefetch = 2f,
            Exists = (x, z) => Island.InDisc(x, z, size),
            // pooled, fixed-size tiles: a worker refills a pooled mesh's vertex array in place; the main thread re-uploads it into
            // the mesh's existing GPU buffer (GpuUploads.MeshVertices) and re-parents a pooled node — no allocation, no new GPU objects
            Prepare = (c, tile, ct) => { if (!Rig.TerrainTile(c, Math.Max(4, seg0 >> c.Lod), drop, ct, tile)) Rig.ReturnMesh(tile); },
            Build = (c, tile, b) =>
            {
                if (tile.Mesh == null) return true;
                // the node travels with its pooled mesh (made once per pooled mesh, re-parented after)
                if (tile.Node == null) { tile.Node = new SimObject(nodeId(), id); tile.Node.AddComponent(new MeshComponent(tile.Mesh, terrainMat)); }
                tile.Node.Visible = false;
                streamer.Root.AddChild(tile.Node);
                b.Await(GpuUploads.MeshVertices(tile.Mesh));
                return true;
            },
            Ready = static (c, tile) => { if (tile.Node != null) tile.Node.Visible = true; },
            Release = static (c, tile) => { tile.Node?.Parent?.RemoveChild(tile.Node); Rig.ReturnMesh(tile); },
            Reset = static tile => Rig.ReturnMesh(tile),
        });
    }
    TerrainLayer("terrain.near", 64, 1500, new[] { 300f, 700f }, 32, 0, 0);
    TerrainLayer("terrain.far", 512, 5600, null, 16, 4f, 3);

    // ── instanced scatter: trees and rocks (matrices on the workers, one shared mesh per kind) ──
    void Scatter(string id, float size, float radius, Mesh[] meshes, Material[] mats, Func<StreamChunk, float[], int> plan, int capacity)
    {
        streamer.Add(new StreamLayer<Instances>
        {
            Id = id, ChunkSize = size, Radius = radius, Prefetch = 2f, Order = 1,
            Exists = (x, z) => Island.InDisc(x, z, size),
            Create = () => new Instances(capacity),
            Prepare = (c, d, ct) => d.Count = plan(c, d.Matrices),
            Build = (c, d, b) =>
            {
                if (d.Count == 0) return true;
                var n = new SimObject(nodeId(), id) { Visible = false };
                for (int k = 0; k < meshes.Length; k++)
                {
                    var imc = new InstancedMeshComponent(meshes[k], mats[k], 0);
                    imc.SetMatrixData(d.Matrices); imc.Count = d.Count;
                    n.AddComponent(imc);
                    b.Await(GpuUploads.Mesh(meshes[k]));   // the shared mesh: queued once, a done fence after
                }
                streamer.Root.AddChild(n);
                d.Node = n;
                return true;
            },
            Ready = static (c, d) => { if (d.Node != null) d.Node.Visible = true; },
            Release = static (c, d) => { d.Node?.Parent?.RemoveChild(d.Node); d.Node = null; },
            Reset = static d => { d.Count = 0; d.Node = null; },
        });
    }
    Scatter("trees", 64, 700, new[] { treeMesh, trunkMesh }, new[] { treeMat, trunkMat }, Rig.PlanTrees, 160);
    Scatter("rocks", 32, 300, new[] { rockMesh }, new[] { rockMat }, Rig.PlanRocks, 24);

    // ── collider heightfields: data only (what physics would read) ──
    streamer.Add(new StreamLayer<float[]>
    {
        Id = "colliders", ChunkSize = 64, Radius = 192, Prefetch = 1f, Order = -1,
        Create = () => new float[65 * 65],
        Prepare = static (c, h, ct) => { for (int j = 0; j <= 64; j++) for (int i = 0; i <= 64; i++) h[j * 65 + i] = Island.Height(c.MinX + i, c.MinZ + j); },
    });

    hud = ui.Add(new Box().Css("position: absolute; left: 14px; top: 14px; padding: 8px 12px; background: rgba(12,14,18,0.62); color: #e9e3d2; font-size: 13px; line-height: 17px; border-radius: 6px; white-space: pre"));
    hud.Text = "streaming…";
    PlaceCamera(w, 0);
    streamer.SetFocus(w.Camera.Position, new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw)), Vector3.Zero);
    // the loader: a big budget until the start area is shown (MALLEUS's pattern)
    double b0 = streamer.BudgetMs; streamer.BudgetMs = 40;
    var sw = Stopwatch.StartNew();
    while (!streamer.Ready(400) && sw.ElapsedMilliseconds < 20000) { streamer.Update(0); GpuUploads.Pump(40, long.MaxValue); Thread.Sleep(1); }
    streamer.BudgetMs = b0;
    Console.WriteLine($"[rig] start area ready in {sw.ElapsedMilliseconds} ms ({streamer.Layers.Sum(l => l.Stats.Resident)} chunks)");
    gc0 = GC.CollectionCount(0); gc1 = GC.CollectionCount(1); gc2 = GC.CollectionCount(2); alloc0 = GC.GetTotalAllocatedBytes();
},
update: (w, dt) =>
{
    long now = Stopwatch.GetTimestamp();
    double frameMs = (now - frameT0) * 1000.0 / Stopwatch.Frequency; frameT0 = now;
    // the last frame's upload pump (the engine ran it after the previous update)
    double up = GpuUploads.LastMs; int upn = GpuUploads.LastItems;
    t += (float)dt;
    PlaceCamera(w, (float)dt);
    var fwd = new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
    streamer.SetFocus(w.Camera.Position, fwd, vel);
    streamer.Update((float)dt);
    frame++;
    if (frame > 60) { samples.Add((streamer.FrameMs, up, frameMs, upn)); scanMs.Add(streamer.ScanMs); }
    hudT += dt;
    if (hudT > 0.5) { hudT = 0; hud.Text = HudText(); }
    ui.Update(w, (float)dt);
    if (Array.IndexOf(argv, "--exit-after") >= 0 && frame == (int)Arg("--exit-after", 0) - 1) Report();
},
hud: w => ui.Render(w));

void PlaceCamera(World w, float dt)
{
    // a gentle S-curve across the island at the given speed, eye height above the ground (or 90 m up for --view high)
    yaw += MathF.Sin(t * 0.07f) * 0.04f * dt;
    var dir = new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
    vel = dir * speed;
    pos += vel * dt;
    float g = MathF.Max(Island.Height(pos.X, pos.Z), 0.2f);
    float eye = high ? 95f : 1.75f;
    pos.Y = g + eye;
    w.Camera.Position = pos;
    var look = pos + dir * 40 + new Vector3(0, high ? -14f : -1.2f, 0);
    w.Camera.LookAt(look);
}

string HudText()
{
    var sb = new System.Text.StringBuilder();
    sb.Append($"ENGINE TEST RIG — placeholder geometry\nWorldStreamer · {speed:0.#} m/s · pos {pos.X:0} {pos.Z:0}\n");
    sb.Append($"main thread: stream {streamer.FrameMs:0.00} ms (budget {streamer.BudgetMs:0.#}) · upload {GpuUploads.LastMs:0.00} ms\n");
    foreach (var L in streamer.Layers) sb.Append($"{L.Id,-13} {L.Stats.Resident,4} shown · {L.Stats.Queued + L.Stats.Preparing + L.Stats.Prepared + L.Stats.Uploading,3} pending · prep {L.Stats.PrepareMsAvg:0.00} ms · build {L.Stats.BuildMsAvg:0.000} ms\n");
    sb.Append($"jobs: {Jobs.GraphWorkers} graph workers · {Jobs.Pending} pending · uploads {GpuUploads.TotalBytes / 1048576.0:0.0} MB");
    return sb.ToString();
}

void Report()
{
    if (samples.Count == 0) return;
    double P(Func<(double, double, double, int), double> f, double q) { var a = samples.Select(f).OrderBy(x => x).ToArray(); return a[Math.Min(a.Length - 1, (int)(q * a.Length))]; }
    double Max(Func<(double, double, double, int), double> f) => samples.Max(f);
    Func<(double, double, double, int), double> main = s => s.Item1 + s.Item2;
    Console.WriteLine($"RIG speed {speed} m/s, {samples.Count} frames: main-thread streaming (streamer + uploads) ms p50 {P(main, 0.5):F3} p95 {P(main, 0.95):F3} p99 {P(main, 0.99):F3} max {Max(main):F3}; " +
        $"streamer p99 {P(s => s.Item1, 0.99):F3}, uploads p99 {P(s => s.Item2, 0.99):F3}; frame interval p50 {P(s => s.Item3, 0.5):F2} p99 {P(s => s.Item3, 0.99):F2} ms; over 2 ms: {samples.Count(s => s.Item1 + s.Item2 > 2.0)}");
    var sc = scanMs.OrderBy(x => x).ToArray();
    Console.WriteLine($"RIG scans: {streamer.Scans} layer scans, scan ms p99 {sc[Math.Min(sc.Length - 1, (int)(0.99 * sc.Length))]:F3} max {sc[^1]:F3} (inside the streamer's time)");
    foreach (var L in streamer.Layers) Console.WriteLine($"RIG layer {L.Id}: {L.Stats} · scans {L.Scans}");
    Console.WriteLine($"RIG GC during the run: gen0 {GC.CollectionCount(0) - gc0}, gen1 {GC.CollectionCount(1) - gc1}, gen2 {GC.CollectionCount(2) - gc2}; {(GC.GetTotalAllocatedBytes() - alloc0) / 1048576.0:F0} MB allocated (worker meshes + the rig), pause total {GC.GetTotalPauseDuration().TotalMilliseconds:F0} ms since start");
    Console.WriteLine($"RIG uploads: {GpuUploads.TotalItems} items, {GpuUploads.TotalBytes / 1048576.0:F1} MB, max {GpuUploads.MaxMs:F3} ms/frame; jobs scheduled {Jobs.Scheduled}, faults {Jobs.Faults}; off-thread GPU calls {BdvEngine.Rhi.RhiGl.OffThreadCalls}");
}

// ───────────────────────────── the synthetic island (placeholder) ─────────────────────────────

sealed class Tile { public Mesh? Mesh; public float[]? Verts; public int Seg; public SimObject? Node; }
sealed class Instances { public float[] Matrices; public int Count; public SimObject? Node; public Instances(int cap) { Matrices = new float[cap * 16]; } }

static class Island
{
    public static int Seed = 7;
    public const float R = 5000;
    static float Hash(int x, int z) { uint h = (uint)(x * 374761393 + z * 668265263 + Seed * 1442695041); h = (h ^ (h >> 13)) * 1274126177u; return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777216f; }
    static float Value(float x, float z)
    {
        int xi = (int)MathF.Floor(x), zi = (int)MathF.Floor(z); float fx = x - xi, fz = z - zi;
        fx = fx * fx * (3 - 2 * fx); fz = fz * fz * (3 - 2 * fz);
        float a = Hash(xi, zi), b = Hash(xi + 1, zi), c = Hash(xi, zi + 1), d = Hash(xi + 1, zi + 1);
        return a + (b - a) * fx + (c - a) * fz + (a - b - c + d) * fx * fz;
    }
    static float Fbm(float x, float z, int oct) { float s = 0, amp = 0.5f, f = 1; for (int o = 0; o < oct; o++) { s += Value(x * f, z * f) * amp; f *= 2.03f; amp *= 0.5f; } return s; }
    public static float Height(float x, float z)
    {
        float d = MathF.Sqrt(x * x + z * z);
        float coast = Math.Clamp((R - d) / 900f, 0, 1); coast = coast * coast * (3 - 2 * coast);
        float hills = Fbm(x / 1400f + 3.1f, z / 1400f - 1.7f, 5);
        float mount = MathF.Max(0, hills - 0.42f) * 520f;
        float ridge = 1 - MathF.Abs(Fbm(x / 420f, z / 420f, 3) * 2 - 1);
        float h = 4 + hills * 70 + mount + ridge * ridge * 22 * Math.Clamp(mount / 60f, 0.2f, 1f) + Fbm(x / 60f, z / 60f, 2) * 3;
        return h * coast - (1 - coast) * 24;
    }
    public static bool InDisc(int i, int j, float size)
    {
        float cx = MathF.Max(MathF.Abs((i + 0.5f) * size) - size * 0.5f, 0), cz = MathF.Max(MathF.Abs((j + 0.5f) * size) - size * 0.5f, 0);
        return cx * cx + cz * cz < (R + 300) * (R + 300);
    }
    public static float Forest(float x, float z) => Math.Clamp((Fbm(x / 380f + 9, z / 380f - 4, 3) - 0.42f) * 3.2f, 0, 1);
    public static float Rand(int a, int b, int k) => Hash(a * 92821 + k, b * 68917 - k * 31);
}

static class Rig
{
    // per tile resolution: a pool of (mesh, vertex array) pairs and one shared index array
    static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentBag<(Mesh, float[], SimObject?)>> s_pools = new();
    static readonly System.Collections.Concurrent.ConcurrentDictionary<int, ushort[]> s_idx = new();
    public static void ReturnMesh(Tile t)
    {
        if (t.Mesh != null && t.Verts != null) s_pools.GetOrAdd(t.Seg, _ => new()).Add((t.Mesh, t.Verts, t.Node));
        t.Mesh = null; t.Verts = null; t.Node = null;
    }

    [ThreadStatic] static int[]? t_ringS;
    static int[] t_ring { get => t_ringS ?? Array.Empty<int>(); set => t_ringS = value; }

    /// <summary>Fill the tile's pooled mesh for chunk c at <paramref name="seg"/> segments (worker). False when cancelled.</summary>
    public static bool TerrainTile(StreamChunk c, int seg, float drop, StreamCancel ct, Tile tile)
    {
        int n = seg + 1;
        int skirt = 4 * seg;
        if (tile.Mesh != null && tile.Seg != seg) ReturnMesh(tile);
        float[] v;
        if (tile.Mesh != null) v = tile.Verts!;
        else if (s_pools.TryGetValue(seg, out var bag) && bag.TryTake(out var pm)) { tile.Mesh = pm.Item1; v = tile.Verts = pm.Item2; tile.Node = pm.Item3; }
        else { v = new float[(n * n + skirt) * 12]; tile.Verts = v; }
        tile.Seg = seg;
        float step = c.Size / seg, e = step * 0.5f;
        void Put(int vi, float x, float z, float y)
        {
            float hx = Island.Height(x - e, z) - Island.Height(x + e, z), hz = Island.Height(x, z - e) - Island.Height(x, z + e);
            var nr = Vector3.Normalize(new Vector3(hx, 2 * e, hz));
            int o = vi * 12;
            v[o] = x; v[o + 1] = y; v[o + 2] = z; v[o + 3] = nr.X; v[o + 4] = nr.Y; v[o + 5] = nr.Z; v[o + 6] = x / 8f; v[o + 7] = z / 8f;
            float h = y + drop, slope = 1 - nr.Y;
            Vector3 col = h < 2.5f ? new(0.76f, 0.70f, 0.52f) : h > 300 ? new(0.92f, 0.93f, 0.96f) : slope > 0.28f ? new(0.46f, 0.44f, 0.41f) : Vector3.Lerp(new(0.36f, 0.50f, 0.24f), new(0.26f, 0.36f, 0.20f), Island.Forest(x, z));
            v[o + 8] = col.X; v[o + 9] = col.Y; v[o + 10] = col.Z; v[o + 11] = 1;
        }
        for (int j = 0; j < n; j++)
        {
            if (ct.IsCancelled) return false;
            for (int i = 0; i < n; i++) { float x = c.MinX + i * step, z = c.MinZ + j * step; Put(j * n + i, x, z, Island.Height(x, z) - drop); }
        }
        // skirts: the edge ring again, pulled down (hides LOD seams)
        int sv = n * n;
        var ring = t_ring.Length >= skirt ? t_ring : (t_ring = new int[skirt]);
        int rc = 0;
        for (int i = 0; i < n; i++) ring[rc++] = i;
        for (int j = 1; j < n; j++) ring[rc++] = j * n + seg;
        for (int i = seg - 1; i >= 0; i--) ring[rc++] = seg * n + i;
        for (int j = seg - 1; j >= 1; j--) ring[rc++] = j * n;
        for (int k = 0; k < rc; k++)
        {
            Array.Copy(v, ring[k] * 12, v, (sv + k) * 12, 12);
            v[(sv + k) * 12 + 1] -= MathF.Max(2, step * 0.8f);
        }
        if (tile.Mesh != null) return true;   // a pooled mesh: its indices are the shared ones
        var idx = s_idx.GetOrAdd(seg, _ => MakeIndices(seg, n, sv, ring.AsSpan(0, rc).ToArray()));
        tile.Mesh = new Mesh(v, idx, colors: true);   // CPU copy kept: the array is refilled in place next time
        return true;
    }

    static ushort[] MakeIndices(int seg, int n, int sv, int[] ring)
    {
        var idx = new ushort[seg * seg * 6 + ring.Length * 6]; int ii = 0;
        for (int j = 0; j < seg; j++)
            for (int i = 0; i < seg; i++)
            {
                ushort a = (ushort)(j * n + i), b = (ushort)(a + 1), cc = (ushort)(a + n), d = (ushort)(cc + 1);
                idx[ii++] = a; idx[ii++] = cc; idx[ii++] = b; idx[ii++] = b; idx[ii++] = cc; idx[ii++] = d;
            }
        for (int k = 0; k < ring.Length; k++)
        {
            ushort a = (ushort)ring[k], b = (ushort)ring[(k + 1) % ring.Length], sa = (ushort)(sv + k), sb = (ushort)(sv + (k + 1) % ring.Length);
            idx[ii++] = a; idx[ii++] = b; idx[ii++] = sa; idx[ii++] = b; idx[ii++] = sb; idx[ii++] = sa;
        }
        return idx;
    }

    public static int PlanTrees(StreamChunk c, float[] m)
    {
        int count = 0, cap = m.Length / 16;
        const int G = 12; float cell = c.Size / G;
        for (int j = 0; j < G; j++)
            for (int i = 0; i < G && count < cap; i++)
            {
                float x = c.MinX + (i + Island.Rand(c.X * G + i, c.Z * G + j, 1)) * cell, z = c.MinZ + (j + Island.Rand(c.X * G + i, c.Z * G + j, 2)) * cell;
                float f = Island.Forest(x, z), h = Island.Height(x, z);
                if (h < 3 || h > 240 || Island.Rand(c.X * G + i, c.Z * G + j, 3) > f) continue;
                float s = 0.7f + Island.Rand(c.X * G + i, c.Z * G + j, 4) * 0.7f;
                var mat = Matrix4x4.CreateScale(s) * Matrix4x4.CreateRotationY(Island.Rand(c.X, c.Z, i + j * G) * 6.28f) * Matrix4x4.CreateTranslation(x, h - 0.3f, z);
                Write(m, count++, mat);
            }
        return count;
    }

    public static int PlanRocks(StreamChunk c, float[] m)
    {
        int count = 0, cap = m.Length / 16;
        for (int k = 0; k < cap; k++)
        {
            if (Island.Rand(c.X, c.Z, 100 + k) > 0.45f) continue;
            float x = c.MinX + Island.Rand(c.X, c.Z, 200 + k) * c.Size, z = c.MinZ + Island.Rand(c.X, c.Z, 300 + k) * c.Size, h = Island.Height(x, z);
            if (h < 1) continue;
            float s = 0.4f + Island.Rand(c.X, c.Z, 400 + k) * 1.6f;
            Write(m, count++, Matrix4x4.CreateScale(s, s * 0.7f, s) * Matrix4x4.CreateRotationY(k) * Matrix4x4.CreateTranslation(x, h - 0.2f * s, z));
        }
        return count;
    }

    static void Write(float[] m, int i, in Matrix4x4 x) => System.Runtime.InteropServices.MemoryMarshal.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(m.AsSpan(i * 16, 16)), in x);

    public static Mesh Cone(int sides, float radius, float height, float y0, float topRadius = 0)
    {
        var v = new List<float>(); var idx = new List<ushort>();
        for (int k = 0; k <= sides; k++)
        {
            float a = k * MathF.Tau / sides, ca = MathF.Cos(a), sa = MathF.Sin(a);
            var nr = Vector3.Normalize(new Vector3(ca, (radius - topRadius) / height, sa));
            v.AddRange(new[] { ca * radius, y0, sa * radius, nr.X, nr.Y, nr.Z, k / (float)sides, 0 });
            v.AddRange(new[] { ca * topRadius, y0 + height, sa * topRadius, nr.X, nr.Y, nr.Z, k / (float)sides, 1 });
        }
        for (int k = 0; k < sides; k++) { ushort a = (ushort)(k * 2), b = (ushort)(a + 1), cc = (ushort)(a + 2), d = (ushort)(a + 3); idx.AddRange(new[] { a, b, cc, cc, b, d }); }
        return new Mesh(v.ToArray(), idx.ToArray());
    }

    public static Mesh Rock()
    {
        var m = Mesh.Sphere(7, 5);
        var v = m.VertexData.ToArray();
        for (int i = 0; i < v.Length / 8; i++) { float k = 0.75f + Island.Rand(i, 3, 9) * 0.5f; v[i * 8] *= k; v[i * 8 + 1] *= k * 0.8f; v[i * 8 + 2] *= k; }
        return new Mesh(v, m.Indices16.ToArray());
    }
}

#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-terrain] A 10 km procedural world on the engine GPU terrain (docs/native/terrain.md).
//   tools/bdv-live sketches/terrain_world.cs --port 5332          (live host)
//   dotnet run sketches/terrain_world.cs -- --shot out.png --spot meadow|ridge|far|top|dig [--debug 1] [--size 1600x900]
//   --bench 300 --spot far                                          (frame times; terrain stats printed as [terrain] lines)
using BdvEngine;
using System.Numerics;

string spot = Arg("--spot", "meadow");
float fly = float.Parse(Arg("--fly", "0"), System.Globalization.CultureInfo.InvariantCulture);
float flyHeight = float.Parse(Arg("--fly-height", "2"), System.Globalization.CultureInfo.InvariantCulture);
int debug = int.Parse(Arg("--debug", "0"));
TerrainComponent? terrain = null;
TerrainData? data = null;
TerrainLayers? layers = null;
var look = new GroundLook();
string wyrd = Arg("--wyrd", "");   // a folder with WYRDMARK's exported ground (layers .bin/.names) + its shader ported to hook parts
var gen = new WorldGen(1451) { Flat = args.Contains("--flat"), Wyrd = wyrd.Length > 0 };

Sketch.Run(title: "terrain world", setup: w =>
{
    var env = w.Environment;
    // --sun x,y,z: the direction TO the sun ([wyrdmark-terrain] a low sun throws long shadows from far casters: the cluster check)
    var toSun = Arg("--sun", "") is { Length: > 0 } sv && sv.Split(',') is [var sx, var sy, var sz]
        ? new Vector3(float.Parse(sx, System.Globalization.CultureInfo.InvariantCulture), float.Parse(sy, System.Globalization.CultureInfo.InvariantCulture), float.Parse(sz, System.Globalization.CultureInfo.InvariantCulture))
        : new Vector3(0.55f, 0.62f, 0.35f);
    env.Sun = new DirectionalLight(-Vector3.Normalize(toSun), new Vector3(3.2f, 3.0f, 2.7f));
    env.Ambient = new Vector3(0.30f, 0.34f, 0.42f);
    env.Sky = new Vector3(0.55f, 0.68f, 0.85f);
    var sky = env.SkyGradient; sky.Enabled = true;
    sky.Horizon = new Vector3(0.78f, 0.84f, 0.90f); sky.Zenith = new Vector3(0.32f, 0.50f, 0.78f); sky.Ground = new Vector3(0.30f, 0.30f, 0.28f);
    env.Fog.Enabled = !args.Contains("--nofog"); env.Fog.Density = 0.00012f;
    var sh = env.Shadows; sh.Enabled = !args.Contains("--noshadow"); sh.Cascades = 3; sh.MaxDistance = 400; sh.Resolution = 2048;
    w.Camera.Perspective(60, 0.5f, 14000f);

    data = new TerrainData(gen);
    terrain = new TerrainComponent(data) { DebugView = debug, Cull = !args.Contains("--nocull"), CoarseFarShadows = !args.Contains("--fullshadow"),
        ShadowClusterSize = float.Parse(Arg("--shadowclusters", "0"), System.Globalization.CultureInfo.InvariantCulture) };   // [wyrdmark-terrain] ≤ 0: one cluster
    if (wyrd.Length > 0)
    {
        // WYRDMARK's own ground: its 35 exported 128 px layers dropped in as they are + its shader.ts on the terrain hook
        var names = File.ReadAllText(Path.Combine(wyrd, "wyrd_ground_layers.names")).Split('\n');
        var wl = new TerrainLayers(128, names.Length, surface: false);
        wl.LoadPacked(File.ReadAllBytes(Path.Combine(wyrd, "wyrd_ground_layers.bin")), names);
        string Part(string k) => File.ReadAllText(Path.Combine(wyrd, "wyrd_ground." + k));
        terrain.Ground = new SurfaceHook("wyrdmark.ground") { Uniforms = Part("uniforms"), FragmentHelpers = Part("helpers"), Fragment = Part("main"), Final = Part("final") };
        var m = terrain.Material;
        m.Set("uGround", wl.Albedo).Set("uTime", 0f).Set("uWet", float.Parse(Arg("--wet", "0"), System.Globalization.CultureInfo.InvariantCulture))
         .Set("uSnow", float.Parse(Arg("--snow", "0"), System.Globalization.CultureInfo.InvariantCulture)).Set("uNight", 0f).Set("uWind", new Vector4(1, 0, 0.3f, 0))
         .Set("uSkyCol", new Vector3(0.45f, 0.55f, 0.7f)).Set("uRefl", 1f).Set("uDebug", 0f).Set("uWetAdd", 0f);
        layers = wl;
    }
    else if (!args.Contains("--plain"))
    {
        var tl = System.Diagnostics.Stopwatch.StartNew();
        var painted = new (byte[] Alb, byte[] Surf)[Painter.Names.Length];
        Parallel.For(0, painted.Length, i => painted[i] = Painter.Paint(Painter.Names[i], 100 + i));
        layers = new TerrainLayers(Painter.S, Painter.Names.Length);
        for (int i = 0; i < painted.Length; i++) layers.Set(i, Painter.Names[i], painted[i].Alb, painted[i].Surf);
        layers.Commit();
        look.SnowLine = 330f; look.Wetness = float.Parse(Arg("--wet", "0"), System.Globalization.CultureInfo.InvariantCulture);
        look.Snow = float.Parse(Arg("--snow", "0"), System.Globalization.CultureInfo.InvariantCulture);
        terrain.Ground = TerrainShading.Standard(layers, look, new[]
        {
            new GroundRule { Layer = "grass" },
            new GroundRule { Layer = "grass_dry", Coverage = "smoothstep(0.6, 0.72, n2 + (n1 - 0.5) * 0.3) * (1.0 - trM0.y) * (1.0 - trM0.w) * (1.0 - 0.6 * smoothstep(40.0, 300.0, trDist))" },
            new GroundRule { Layer = "moss", Mask = 1, MaskMin = 0.3f, MaskMax = 0.6f, Tint = new Vector3(0.9f, 1f, 0.9f) },
            new GroundRule { Layer = "litter", Mask = 1, MaskMin = 0.5f, MaskMax = 0.8f, Patches = 0.45f },
            new GroundRule { Layer = "mud", Mask = 2, MaskMin = 0.2f, MaskMax = 0.5f },
            new GroundRule { Layer = "grass_dry", Mask = 4, MaskMin = 0.2f, MaskMax = 0.5f, Tint = new Vector3(1.08f, 1.0f, 0.82f) },
            new GroundRule { Layer = "dirt", Coverage = "max(smoothstep(0.86, 0.92, grFbm(gWP.xz / 6.0 + 41.0)), smoothstep(0.14, 0.2, trSlope)) * (1.0 - trM0.z)" },
            new GroundRule { Layer = "sand", Mask = 5, MaskMin = 0.25f, MaskMax = 0.55f, SlopeMax = 0.2f },
            new GroundRule { Layer = "gravel", Mask = 6, MaskMin = 0.3f, MaskMax = 0.6f, SlopeMax = 0.25f },
            new GroundRule { Layer = "rock", SlopeMin = 0.24f, SlopeSoft = 0.06f, Triplanar = true, Tile = 5f, Noise = 0.3f, Tint = new Vector3(1.0f, 0.98f, 0.95f) },
            new GroundRule { Layer = "rock", Mask = 3, MaskMin = 0.6f, MaskMax = 0.95f, Triplanar = true, Tile = 6f, Patches = 0.55f },
            new GroundRule { Layer = "dirt", Coverage = "smoothstep(0.15, 0.5, trPaint.w + (n3 - 0.5) * 0.25)", Triplanar = true, Tile = 3f, Tint = new Vector3(1.05f, 0.95f, 0.85f) },
            new GroundRule { Layer = "path", Coverage = "smoothstep(0.35, 0.6, trPaint.z + (n3 - 0.5) * 0.3)", BlendDepth = 0.25f },
            new GroundRule { Layer = "tilled", Coverage = "smoothstep(0.35, 0.6, trPaint.x + (n3 - 0.5) * 0.25)", Detile = false, BlendDepth = 0.2f },
        });
        TerrainShading.Bind(terrain.Material, layers, look);
        Console.WriteLine($"[terrain] ground layers painted + uploaded in {tl.ElapsedMilliseconds} ms");
    }
    var node = new SimObject(w.NextId(), "terrain");
    node.AddComponent(terrain);
    if (!args.Contains("--noterrain")) w.Add(node);
    Place(w.Camera, spot);
    if (Arg("--cam", "") is { Length: > 0 } cs)
    {
        var v = cs.Split(',').Select(t => float.Parse(t, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        float gh = gen.Height(v[0], v[2]);
        w.Camera.Position = new Vector3(v[0], gh + v[1], v[2]); w.Camera.Target = new Vector3(v[3], gen.Height(v[3], v[5]) + v[4], v[5]);
    }
    if (args.Contains("--magenta"))
    {   // seam test: anything not drawn shows pure magenta
        env.Sky = new Vector3(1, 0, 1); sky.Enabled = false; env.Fog.Enabled = false;
    }
    data.Edits.EditedMarkChannel = 3; data.Edits.MaxDelta = 8f;
    int editMode = int.Parse(Arg("--edits", "0"));
    if (editMode == 2) Edits(data);           // before any tile exists: the generator path bakes them
    var sw = System.Diagnostics.Stopwatch.StartNew();
    terrain.Warm(w.Camera);
    if (editMode == 1) Edits(data);           // after: every resident tile is patched in place (CPU copy + GPU sub-rects)
    if (editMode > 0)
        foreach (var (x, z) in new[] { (238.0, 224.0), (222.0, 236.0), (246.0, 242.0), (240.0, 224.0) })
            Console.WriteLine($"[edits] ({x},{z}) gen {gen.Height(x, z):F2} delta {data.Edits.Delta((int)x, (int)z):F2} HeightAt {data.HeightAt(x, z):F2}");
    Console.WriteLine($"[terrain] warm {sw.ElapsedMilliseconds} ms, levels {terrain.Levels}, {terrain.Stats}");
    if (args.Contains("--dump")) Console.WriteLine(terrain.DumpInstances(24));
    if (args.Contains("--selftest")) SelfTest(w, terrain, data);
    if (args.Contains("--coverage")) { var cv = terrain.Coverage(512, 16); Console.WriteLine($"[coverage] holes {cv.Holes} once {cv.Once} overlaps {cv.Overlaps}\n{cv.Map}"); }
    if (args.Contains("--profile"))
    {
        var c = w.Camera; var d = Vector3.Normalize(new Vector3(c.Target.X - c.Position.X, 0, c.Target.Z - c.Position.Z));
        Console.WriteLine($"[profile] cam {c.Position} target {c.Target}");
        for (int i = 0; i <= 40; i++) { var p = c.Position + d * (i * 25f); Console.Write($"{i * 25}:{gen.Height(p.X, p.Z):F1}/{data!.HeightAt(p.X, p.Z):F1}/{terrain.DrawnHeightAt(p.X, p.Z):F1}  "); }
        Console.WriteLine();
    }
    Console.WriteLine($"[terrain] per level: {string.Join(",", terrain.Stats.PerLevel.Take(terrain.Levels))} resident: {string.Join(",", Enumerable.Range(0, terrain.Levels).Select(terrain.ResidentAt))}");
},
update: (w, dt) =>
{
    if (terrain == null) return;
    if (fly > 0)
    {   // sprint / fly over the world along a fixed heading: tiles stream in behind the selection
        var c = w.Camera; var dir = Vector3.Normalize(new Vector3(0.8f, 0, 0.6f));
        var p = c.Position + dir * (float)(fly * dt);
        p.Y = gen.Height(p.X, p.Z) + flyHeight;
        c.Position = p; c.Target = p + dir * 50f + new Vector3(0, -flyHeight * 0.3f, 0);
    }
    if ((Engine.FramesRendered % 60) == 1) Console.WriteLine($"[terrain] f{Engine.FramesRendered} {terrain.Stats}");
    if (Engine.FramesRendered == 3 && args.Contains("--edits"))
        foreach (var (x, z) in new[] { (238.0, 224.0), (222.0, 236.0), (246.0, 242.0), (240.0, 224.0) })
            Console.WriteLine($"[edits] f3 ({x},{z}) drawn {terrain.DrawnHeightAt(x, z):F2} HeightAt {data!.HeightAt(x, z):F2}");
});

// CPU checks of the terrain (tools/check_terrain.cs parses the [selftest] lines)
void SelfTest(World w, TerrainComponent t, TerrainData d)
{
    void Say(string name, bool ok, string detail) => Console.WriteLine($"[selftest] {(ok ? "PASS" : "FAIL")} {name}: {detail}");
    var cam = w.Camera.Position; var rng = new SeededRng(5);
    t.ApplyPendingEdits();
    // 0. the selection covers the ground exactly once (no holes, no overlaps) around the eye — culling off
    t.Cull = false; t.Warm(w.Camera); var cov = t.Coverage(1024, 16); t.Cull = true; t.Warm(w.Camera);
    Say("selection covers every cell exactly once (2 km window, 16 m cells, culling off)", cov.Holes == 0 && cov.Overlaps == 0, $"{cov.Once} once, {cov.Holes} holes, {cov.Overlaps} overlaps");
    var vt = t.VerifyTiles();
    Say("resident tiles (patched in place by edits) == regenerated", vt.MaxDiff == 0 && vt.Tiles > 100, $"{vt.Tiles} tiles, max |diff| {vt.MaxDiff:E2} m");
    // 1. the 1 m queries == what the GPU draws at level 0 (same triangulation), around the eye
    float maxQ = 0; int nq = 0;
    for (int i = 0; i < 400; i++)
    {
        double x = cam.X + (rng.Next() - 0.5) * 60, z = cam.Z + (rng.Next() - 0.5) * 60;
        maxQ = MathF.Max(maxQ, MathF.Abs(d.HeightAt(x, z) - t.DrawnHeightAt(x, z))); nq++;
    }
    Say("HeightAt == drawn level-0 surface", maxQ < 1e-3f, $"{nq} points, max |diff| {maxQ:E2} m");
    // 2. integer points: generator + delta, exactly
    float maxG = 0;
    for (int i = 0; i < 200; i++) { int x = (int)(cam.X + (rng.Next() - 0.5) * 200), z = (int)(cam.Z + (rng.Next() - 0.5) * 200); maxG = MathF.Max(maxG, MathF.Abs(d.HeightAt(x, z) - (gen.Height(x, z) + d.Edits.Delta(x, z)))); }
    Say("HeightAt at grid points == generator + edit delta", maxG == 0, $"max |diff| {maxG:E2}");
    // 3. thread-safe queries: parallel == serial
    int nP = 100000; var xs = new double[nP]; var zs = new double[nP]; var serial = new float[nP]; var par = new float[nP];
    for (int i = 0; i < nP; i++) { xs[i] = cam.X + (rng.Next() - 0.5) * 400; zs[i] = cam.Z + (rng.Next() - 0.5) * 400; }
    for (int i = 0; i < nP; i++) serial[i] = d.HeightAt(xs[i], zs[i]);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    Parallel.For(0, nP, i => par[i] = d.HeightAt(xs[i], zs[i]));
    double pms = sw.Elapsed.TotalMilliseconds;
    int mism = 0; for (int i = 0; i < nP; i++) if (serial[i] != par[i]) mism++;
    Say("parallel HeightAt == serial", mism == 0, $"{nP} queries, {mism} differ, {pms:F1} ms on {Environment.ProcessorCount} cores");
    // 4. physics chunks: 33x33 heights, immutable, ChunkChanged on edits
    int ccx = (int)Math.Floor(cam.X / 32), ccz = (int)Math.Floor(cam.Z / 32);
    var ch = d.Chunk(ccx, ccz); float maxC = 0;
    for (int j = 0; j <= 32; j++) for (int i = 0; i <= 32; i++) maxC = MathF.Max(maxC, MathF.Abs(ch.At(i, j) - d.HeightAt(ccx * 32 + i, ccz * 32 + j)));
    int changed = 0; d.ChunkChanged += (a, b) => { if (a == ccx && b == ccz) changed++; };
    float before = ch.At(10, 10);
    d.Edit(new TerrainEdit(ccx * 32 + 10, ccz * 32 + 10, 1.5, TerrainEditMode.Raise, 0.4f));
    var ch2 = d.Chunk(ccx, ccz);
    Say("physics chunk heights (33x33) == HeightAt; edit publishes a new chunk + ChunkChanged", maxC == 0 && changed == 1 && ch.At(10, 10) == before && ch2.At(10, 10) > before + 0.3f,
        $"max |diff| {maxC:E2}, events {changed}, old {before:F2} kept, new {ch2.At(10, 10):F2}");
    // 5b. ground raycasts (camera collision, picking): straight down and oblique rays land on the surface
    float maxR = 0; int hits = 0;
    for (int i = 0; i < 50; i++)
    {
        var o = new Vector3(cam.X + (float)(rng.Next() - 0.5) * 300, 0, cam.Z + (float)(rng.Next() - 0.5) * 300); o.Y = d.HeightAt(o.X, o.Z) + 40f;
        var dir = Vector3.Normalize(new Vector3((float)(rng.Next() - 0.5), -1f, (float)(rng.Next() - 0.5)));
        if (d.Raycast(o, dir, 500f, out var hp)) { hits++; maxR = MathF.Max(maxR, MathF.Abs(hp.Y - d.HeightAt(hp.X, hp.Z))); }
    }
    Say("ground raycasts land on the surface", hits == 50 && maxR < 0.01f, $"{hits}/50 hits, max |y - HeightAt| {maxR:E2} m");
    // 5. persistence: per chunk and whole, versioned
    var ms = new MemoryStream(); d.Edits.Save(ms); long bytes = ms.Length;
    var snap = d.Edits.Chunks.ToDictionary(c => c, c => d.Edits.SaveChunk(c.Cx, c.Cz));
    ms.Position = 0; var copy = new TerrainData(gen); int loaded = copy.Edits.Load(ms);
    bool same = loaded == snap.Count && snap.All(kv => copy.Edits.SaveChunk(kv.Key.Cx, kv.Key.Cz)!.AsSpan().SequenceEqual(kv.Value));
    Say("edit persistence round trip", same && loaded > 0, $"{loaded} chunks, {bytes} bytes");
    // 6. the renderer follows a whole reload: clear every edit, then load them back — every resident tile regenerates in place
    d.ClearEdits(); t.ApplyPendingEdits(); t.Warm(w.Camera);
    var vClear = t.VerifyTiles(); float clearDiff = MathF.Abs(t.DrawnHeightAt(238, 224) - gen.Height(238, 224));
    ms.Position = 0; d.Edits.Load(ms); d.EditsLoaded(); t.ApplyPendingEdits(); t.Warm(w.Camera);
    var vLoad = t.VerifyTiles(); float loadDiff = MathF.Abs(t.DrawnHeightAt(238, 224) - d.HeightAt(238, 224));
    Say("edits cleared / loaded: resident tiles regenerate in place", vClear.MaxDiff == 0 && vLoad.MaxDiff == 0 && clearDiff < 1e-4f && loadDiff < 1e-4f && t.Settled,
        $"after clear {vClear.Tiles} tiles max |diff| {vClear.MaxDiff:E2} (mound gone: {clearDiff:E2}), after load {vLoad.Tiles} tiles max |diff| {vLoad.MaxDiff:E2} ({loadDiff:E2})");
}

// a pit, a mound, a levelled square, a dirt path and a tilled field near (230, 230)
void Edits(TerrainData d)
{
    for (int i = 0; i < 6; i++) d.Edit(new TerrainEdit(222, 236, 3.5, TerrainEditMode.Lower, 0.6f));
    for (int i = 0; i < 6; i++) d.Edit(new TerrainEdit(238, 224, 4, TerrainEditMode.Raise, 0.5f));
    d.Edit(new TerrainEdit(246, 242, 4, TerrainEditMode.Level) { Square = true, Target = d.HeightAt(246, 242) + 0.8f });
    for (int i = 0; i < 40; i++) d.Edit(TerrainEdit.Paint(205 + i * 1.2, 218 + MathF.Sin(i * 0.25f) * 4, 1.3, 2));
    for (int x = 0; x < 5; x++) for (int z = 0; z < 4; z++) d.Edit(TerrainEdit.Paint(225 + x * 2.2, 250 + z * 2.2, 1.6, 0));
}

void Place(Camera cam, string s)
{
    (Vector3 p, Vector3 t) = s switch
    {
        "ridge" => (new Vector3(3300, 0, 1500), new Vector3(2800, 0, 1000)),
        "far" => (new Vector3(300, 0, -200), new Vector3(1500, 0, 1800)),
        "top" => (new Vector3(0, 0, 0), new Vector3(10, 0, 10)),
        "oblique" => (new Vector3(0, 0, 0), new Vector3(400, 0, 400)),
        "dig" => (new Vector3(205, 0, 205), new Vector3(232, 0, 236)),
        _ => (new Vector3(120, 0, 80), new Vector3(400, 0, 300)),
    };
    float h = gen.Height(p.X, p.Z);
    float up = s == "dig" ? 9 : s == "oblique" ? 400 : s == "top" ? 2500 : s == "far" ? 160 : s == "ridge" ? 60 : 3.0f;
    cam.Position = new Vector3(p.X, h + up, p.Z);
    float th = gen.Height(t.X, t.Z);
    cam.Target = s == "top" ? new Vector3(p.X + 1, 0, p.Z + 1) : new Vector3(t.X, th + (s == "far" ? 0 : 2), t.Z);
}

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }

/// <summary>A 10 km island world: rolling meadows in the middle, forest and fen rings, a mountain ring with ridges, steppe
/// and sea at the rim. Masks: M0 = (meadow, forest, fen, mountain), M1 = (steppe, beach, river, sea).</summary>
sealed class WorldGen : ITerrainProvider
{
    private readonly Noise _n;
    public WorldGen(int seed) { _n = new Noise(seed); }
    public bool Flat;
    /// <summary>WYRDMARK's mask layout (3 layers): aW0 = (hearth, gloam, fen, peaks), aW1 = (steppe, veil, cinder, frost),
    /// aX = (sea, lava, river, forest) — the rig's biomes mapped onto them.</summary>
    public bool Wyrd;
    public int MaskLayers => Wyrd ? 3 : 2;
    public TerrainBounds Bounds => new(-5120, -5120, 5120, 5120, -60, 700);

    public float Height(double x, double z) { Eval(x, z, out float h, Span<float>.Empty); return h; }

    public void Sample(in TerrainGrid g, Span<float> heights, Span<byte> masks)
    {
        Span<float> w = stackalloc float[8];
        int K = MaskLayers;
        for (int j = 0; j < g.Nz; j++)
            for (int i = 0; i < g.Nx; i++)
            {
                int k = j * g.Nx + i;
                Eval(g.X(i), g.Z(j), out float hv, w); heights[k] = hv;
                if (masks.Length > 0 && K == 2)
                {
                    int o = k * 8;
                    for (int c = 0; c < 8; c++) masks[o + c] = (byte)Math.Clamp((int)(w[c] * 255f + 0.5f), 0, 255);
                }
                else if (masks.Length > 0)
                {
                    // meadow → hearth, forest → gloam (+ forest density), fen, mountain → peaks, steppe; sea; river
                    float hearth = w[0] + w[5] * 0.5f, gloam = w[1] * 0.8f, fen = w[2], peaks = w[3], steppe = w[4], sea = w[7];
                    float sum = hearth + gloam + fen + peaks + steppe + sea; if (sum < 1e-4f) { hearth = 1; sum = 1; }
                    Span<float> v = stackalloc float[12];
                    v[0] = hearth / sum; v[1] = gloam / sum; v[2] = fen / sum; v[3] = peaks / sum; v[4] = steppe / sum;
                    v[8] = sea / sum; v[10] = w[6]; v[11] = w[1];
                    int o = k * 12;
                    for (int c = 0; c < 12; c++) masks[o + c] = (byte)Math.Clamp((int)(v[c] * 255f + 0.5f), 0, 255);
                }
            }
    }

    private float Fbm(float x, float z, int oct, float lac = 2.03f, float gain = 0.5f)
    {
        float a = 1, f = 1, s = 0, n = 0;
        for (int o = 0; o < oct; o++) { s += a * _n.Perlin(x * f, z * f); n += a; a *= gain; f *= lac; }
        return s / n;
    }
    private float Ridge(float x, float z, int oct)
    {
        float a = 1, f = 1, s = 0, n = 0, prev = 1;
        for (int o = 0; o < oct; o++) { float r = 1 - MathF.Abs(_n.Perlin(x * f + 17.3f * o, z * f - 9.1f * o)); r *= r; s += a * r * prev; prev = r; n += a; a *= 0.5f; f *= 2.1f; }
        return s / n;
    }
    private void Eval(double xd, double zd, out float h, Span<float> w)
    {
        float x = (float)xd, z = (float)zd;
        if (Flat) { h = 10f + 5f * MathF.Sin(x * 0.01f) * MathF.Sin(z * 0.013f); if (w.Length >= 8) { w.Clear(); w[0] = 1; } return; }
        float r = MathF.Sqrt(x * x + z * z);
        // warped radius: rings that wobble
        float warp = Fbm(x * 0.00035f + 3.1f, z * 0.00035f - 7.7f, 3) * 900f;
        float rr = r + warp;
        float coast = Math.Clamp((4700f - rr) / 500f, -1f, 1f);           // >0 land
        float hills = Fbm(x * 0.0021f, z * 0.0021f, 6) * 28f + Fbm(x * 0.011f + 5, z * 0.011f, 4) * 3.5f;
        float mountainBand = MathF.Exp(-MathF.Pow((rr - 2900f) / 650f, 2));
        float ridges = Ridge(x * 0.0009f, z * 0.0009f, 6);
        float mountains = mountainBand * (ridges * 520f + Fbm(x * 0.004f, z * 0.004f, 5) * 60f);
        float fenBand = MathF.Exp(-MathF.Pow((rr - 1700f) / 280f, 2));
        float baseH = 14f + hills * (1f - fenBand * 0.8f) - fenBand * 9f + mountains;
        float sea = -40f + Fbm(x * 0.002f, z * 0.002f, 4) * 10f;
        float t = Math.Clamp(coast * 0.5f + 0.5f, 0f, 1f); t = t * t * (3 - 2 * t);
        h = sea + (baseH - sea) * t;
        // a river valley winding through the middle
        float rv = MathF.Abs(Fbm(x * 0.0006f + 11f, z * 0.0006f, 3) + (x * 0.00002f));
        float river = Math.Clamp(1f - rv / 0.035f, 0f, 1f) * (1f - mountainBand) * t;
        h -= river * river * (h - 1.5f) * 0.9f;
        if (w.Length < 8) return;
        float forest = Math.Clamp((Fbm(x * 0.003f - 4, z * 0.003f + 9, 4) + 0.15f) * 3f, 0f, 1f) * MathF.Exp(-MathF.Pow((rr - 1100f) / 700f, 2));
        float fen = fenBand * Math.Clamp(1.2f - mountainBand * 2, 0, 1);
        float mountain = Math.Clamp(mountainBand * 1.6f - 0.3f, 0f, 1f);
        float steppe = Math.Clamp((rr - 3600f) / 400f, 0f, 1f) * Math.Clamp((4500f - rr) / 200f, 0f, 1f);
        float seaW = Math.Clamp(1f - t * 1.6f, 0f, 1f);
        float meadow = Math.Clamp(1f - forest - fen - mountain - steppe - seaW, 0f, 1f);
        float beach = Math.Clamp(1f - MathF.Abs(h - 1.0f) / 2.5f, 0f, 1f) * (1f - mountain);
        w[0] = meadow; w[1] = forest; w[2] = fen; w[3] = mountain;
        w[4] = steppe; w[5] = beach; w[6] = river; w[7] = seaW;
    }
}

/// <summary>Painted ground layers for the sketch (game content: WYRDMARK paints its own 35): soft dabs and strokes over
/// tileable noise, height in alpha, normals from that height. 256 px per 2 m tile (128 texels/m).</summary>
static class Painter
{
    public const int S = 256;
    public static readonly string[] Names = { "grass", "grass_dry", "litter", "moss", "dirt", "rock", "snow", "sand", "mud", "gravel", "path", "tilled" };

    public static (byte[] Alb, byte[] Surf) Paint(string name, int seed)
    {
        var n = new Noise(seed);
        var rgb = new Vector3[S * S]; var h = new float[S * S]; var ro = new float[S * S];
        var rng = new SeededRng(seed * 7 + 3);
        float U(int i) => (i % S) / (float)S; float V(int i) => (i / S) / (float)S;
        void Fill(Func<float, float, (Vector3 c, float h, float r)> f)
        { Parallel.For(0, S, y => { for (int x = 0; x < S; x++) { var (c, hh, r) = f(x / (float)S, y / (float)S); rgb[y * S + x] = c; h[y * S + x] = hh; ro[y * S + x] = r; } }); }
        // a soft wrapped dab: colour + height (max-blended height, alpha-blended colour)
        void Dab(float cx, float cy, float rx, float ry, float ang, Vector3 c, float hh, float alpha, float r = -1)
        {
            int ext = (int)MathF.Ceiling(MathF.Max(rx, ry) * S) + 1; float ca = MathF.Cos(ang), sa = MathF.Sin(ang);
            int px = (int)(cx * S), py = (int)(cy * S);
            for (int dy = -ext; dy <= ext; dy++) for (int dx = -ext; dx <= ext; dx++)
                {
                    float fx = (px + dx) / (float)S - cx, fy = (py + dy) / (float)S - cy;
                    float lx = (fx * ca + fy * sa) / rx, ly = (-fx * sa + fy * ca) / ry;
                    float d = lx * lx + ly * ly; if (d > 1) continue;
                    float k = (1 - d); k *= k;
                    int i = (((py + dy) % S + S) % S) * S + ((px + dx) % S + S) % S;
                    float a = alpha * k;
                    rgb[i] = Vector3.Lerp(rgb[i], c, a); h[i] = MathF.Max(h[i], hh * k + h[i] * (1 - k) * 0.6f);
                    if (r >= 0) ro[i] = ro[i] + (r - ro[i]) * a;
                }
        }
        // a blade stroke: from base (x, y) along angle, tapered
        void Blade(float x, float y, float len, float ang, Vector3 c0, Vector3 c1, float width)
        {
            int steps = (int)(len * S * 1.5f) + 2;
            for (int s = 0; s < steps; s++)
            {
                float t = s / (float)(steps - 1);
                float bx = x + MathF.Cos(ang) * len * t, by = y + MathF.Sin(ang) * len * t;
                Dab(bx, by, width * (1 - t * 0.8f), width * (1 - t * 0.8f), 0, Vector3.Lerp(c0, c1, t), 0.35f + 0.65f * t, 0.9f);
            }
        }
        Vector3 C(int hex, float k = 1) => new Vector3(((hex >> 16) & 255) / 255f, ((hex >> 8) & 255) / 255f, (hex & 255) / 255f) * k;
        float R() => (float)rng.Next();
        switch (name)
        {
            case "grass":
            case "grass_dry":
                {
                    bool dry = name == "grass_dry";
                    Vector3 soil = dry ? C(0x6b5a34) : C(0x34401c), lo = dry ? C(0x8a7a3a) : C(0x3d6a1e), hi = dry ? C(0xd6c06a) : C(0x8fbf4a);
                    Fill((u, v) => { float f = n.TileFbm(u, v, 6, 4); return (Vector3.Lerp(soil, lo, 0.4f + f * 0.4f), 0.15f + f * 0.1f, 0.95f); });
                    for (int i = 0; i < 4200; i++)
                    {
                        float x = R(), y = R(); float tone = n.TileFbm(x, y, 3, 3);
                        var c0 = Vector3.Lerp(lo, soil, 0.35f) * (0.8f + R() * 0.3f);
                        var c1 = Vector3.Lerp(lo, hi, 0.3f + tone * 0.6f + R() * 0.2f);
                        Blade(x, y, 0.018f + R() * 0.03f, -MathF.PI / 2 + (R() - 0.5f) * 1.6f, c0, c1, 0.0035f + R() * 0.002f);
                    }
                    if (!dry) for (int i = 0; i < 14; i++) { float x = R(), y = R(); var fc = R() < 0.5f ? C(0xe8e0c8) : C(0xd8c040); for (int k = 0; k < 5; k++) Dab(x + (R() - 0.5f) * 0.02f, y + (R() - 0.5f) * 0.02f, 0.004f, 0.004f, 0, fc, 0.95f, 0.9f); }
                    break;
                }
            case "litter":
                {
                    Fill((u, v) => { float f = n.TileFbm(u, v, 5, 4); return (Vector3.Lerp(C(0x2a1e12), C(0x4a3420), f), 0.1f + f * 0.1f, 0.9f); });
                    for (int i = 0; i < 900; i++)
                    {
                        float hue = R(); var c = hue < 0.35f ? C(0x9a4a1c) : hue < 0.6f ? C(0xb87a2a) : hue < 0.8f ? C(0x6a4a22) : C(0x5a3a1a);
                        c *= 0.75f + R() * 0.4f;
                        Dab(R(), R(), 0.012f + R() * 0.012f, 0.006f + R() * 0.005f, R() * MathF.PI, c, 0.5f + R() * 0.5f, 0.95f, 0.8f);
                    }
                    for (int i = 0; i < 300; i++) Blade(R(), R(), 0.03f + R() * 0.03f, R() * MathF.Tau, C(0x6a5a3a), C(0x8a7a4a), 0.0018f);
                    break;
                }
            case "moss":
                {
                    Fill((u, v) => { float f = n.TileFbm(u, v, 8, 5); float w = n.TileFbm(u + 0.3f, v, 24, 3);
                        return (Vector3.Lerp(C(0x2a3a14), C(0x6a8a2a), f * 0.8f + w * 0.3f), 0.3f + f * 0.4f + w * 0.2f, 0.95f); });
                    for (int i = 0; i < 2600; i++) Dab(R(), R(), 0.006f, 0.006f, 0, Vector3.Lerp(C(0x4a6a1e), C(0x9aba4a), R()), 0.6f + R() * 0.4f, 0.6f);
                    break;
                }
            case "dirt":
            case "path":
                {
                    bool path = name == "path";
                    Fill((u, v) => { float f = n.TileFbm(u, v, 6, 5); float g = n.TileFbm(u, v, 20, 3);
                        var c = Vector3.Lerp(path ? C(0x6a5434) : C(0x4a3420), path ? C(0x8a7050) : C(0x6a5030), f * 0.7f + g * 0.3f);
                        return (c, 0.25f + f * 0.25f + g * 0.1f, 0.92f); });
                    for (int i = 0; i < (path ? 500 : 900); i++) { float r = 0.004f + R() * R() * 0.02f; var c = Vector3.Lerp(C(0x6a6050), C(0xa09080), R()); Dab(R(), R(), r, r * (0.6f + R() * 0.4f), R() * 3f, c, 0.7f + R() * 0.3f, 0.95f, 0.75f); }
                    break;
                }
            case "rock":
                {
                    Fill((u, v) =>
                    {
                        float f = n.TileFbm(u, v, 4, 6); float r = n.TileRidged(u + 0.17f, v, 3, 4); float strata = 0.5f + 0.5f * MathF.Sin(v * MathF.Tau * 6f + f * 4f);
                        float crack = MathF.Pow(r, 6f);
                        var c = Vector3.Lerp(C(0x5a5650), C(0x9a958a), f * 0.6f + strata * 0.25f) * (1f - crack * 0.5f);
                        c = Vector3.Lerp(c, C(0x6a7050), MathF.Max(0, n.TileFbm(u, v, 9, 3) - 0.62f) * 1.5f);
                        return (c, MathF.Max(0f, 0.6f + f * 0.35f - crack * 0.6f), 0.8f);
                    });
                    break;
                }
            case "snow":
                Fill((u, v) => { float f = n.TileFbm(u, v, 5, 5); float w = n.TileFbm(u, v, 16, 3);
                    return (Vector3.Lerp(C(0xb8c4d8), C(0xf2f4f8), 0.55f + f * 0.35f + w * 0.1f), 0.4f + f * 0.4f, 0.75f); });
                break;
            case "sand":
                Fill((u, v) => { float f = n.TileFbm(u, v, 6, 4); float rip = 0.5f + 0.5f * MathF.Sin((v * 14f + n.TileFbm(u, v, 3, 2) * 2.5f) * MathF.Tau);
                    float g = n.TileValue(u, v, 128);
                    return (Vector3.Lerp(C(0xb89a68), C(0xe0c896), f * 0.6f + rip * 0.2f + g * 0.2f), 0.3f + rip * 0.3f + f * 0.2f, 0.9f); });
                break;
            case "mud":
                Fill((u, v) => { float f = n.TileFbm(u, v, 5, 5); float p = MathF.Max(0, 0.45f - n.TileFbm(u + 0.5f, v, 3, 4)) * 3f;
                    return (Vector3.Lerp(C(0x2a2014), C(0x4a3a24), f) * (1f - p * 0.3f), 0.35f + f * 0.3f - p * 0.3f, 0.6f - p * 0.4f); });
                break;
            case "gravel":
                {
                    Fill((u, v) => (C(0x3a342c), 0.1f, 0.9f));
                    for (int i = 0; i < 1600; i++) { float r = 0.006f + R() * 0.012f; var c = Vector3.Lerp(C(0x5a564e), C(0xa8a296), R()); Dab(R(), R(), r, r * (0.6f + R() * 0.4f), R() * 3f, c, 0.6f + R() * 0.4f, 1f, 0.7f); }
                    break;
                }
            case "tilled":
                Fill((u, v) => { float row = 0.5f + 0.5f * MathF.Cos(v * MathF.Tau * 4f); float f = n.TileFbm(u, v, 8, 4);
                    return (Vector3.Lerp(C(0x2a1c10), C(0x5a4028), row * 0.6f + f * 0.4f), row * 0.7f + f * 0.3f, 0.95f); });
                break;
        }
        var alb = new byte[S * S * 4];
        for (int i = 0; i < S * S; i++)
        {
            var c = rgb[i];
            alb[i * 4] = (byte)Math.Clamp((int)(MathF.Pow(Math.Clamp(c.X, 0, 1), 1f) * 255f), 0, 255);
            alb[i * 4 + 1] = (byte)Math.Clamp((int)(MathF.Pow(Math.Clamp(c.Y, 0, 1), 1f) * 255f), 0, 255);
            alb[i * 4 + 2] = (byte)Math.Clamp((int)(MathF.Pow(Math.Clamp(c.Z, 0, 1), 1f) * 255f), 0, 255);
            alb[i * 4 + 3] = (byte)Math.Clamp((int)(Math.Clamp(h[i], 0, 1) * 255f), 0, 255);
        }
        float strength = name is "rock" ? 6f : name is "snow" or "sand" ? 2.5f : 4f;
        var surf = TerrainLayers.SurfaceFromHeight(h, S, strength, ro);
        return (alb, surf);
    }
}

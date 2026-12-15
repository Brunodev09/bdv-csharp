// [wyrdmark-editor] ENGINE TEST RIG (placeholder walls / crates / characters; the terrain heights, biomes, vegetation positions
// and models are WYRDMARK's real ones) — the open world every editor panel is tested on: World Map (the TS mapgen raster, the
// placed locations), Streaming (a WorldStreamer of physics heightfields and vegetation zones, the CDLOD terrain), Physics 3D
// (Jolt heightfields, walls, crates, characters), Instancing (the exported veg as one InstancePool), Navigation (a levelled,
// walled base with agents), the chunk store (the base's terrain edits saved per chunk). Not WYRDMARK's look: biome-tinted
// ground, the veg's swatch colours without the game's material, a sea plane.
using System.Diagnostics;
using System.Text.Json;
using BdvEngine.Editor;
using BdvEngine.Physics3D;
using BdvEngine.Streaming;
using Silk.NET.Maths;

namespace EditorWorldRig;

public static class RigApp
{
    public static int Run(string[] argv)
    {
        var cli = new Cli(argv);
        var game = new RigGame(Js.U32(cli.Num("seed", 1234)), cli.Get("biome") ?? "gloam", cli.Has("still"));
        int w = 1600, h = 900;
        if (cli.Get("size") is { } size && size.Split('x') is [var sw, var sh] && int.TryParse(sw, out var pw) && int.TryParse(sh, out var ph)) (w, h) = (pw, ph);
        string? shot = cli.Get("shot");
        int frames = cli.Int("frames", 240);
        if (shot != null) Engine.CaptureGate = () => game.Frames >= frames;
        new Engine(game, new EngineConfig
        {
            Title = "Open-world editor rig (engine test rig)", Size = new Vector2D<int>(w, h), ShowStats = !cli.Has("nostats") && shot == null,
            CapturePath = shot, CaptureFrame = frames, Editor = cli.Has("editor"),
        }).Run();
        return 0;
    }
}

/// <summary>The rig's state (static so the editor providers below reach it).</summary>
public static class Rig
{
    public static WorldGen Gen = null!;
    public static uint Seed;
    public static TerrainData Terrain = null!;
    public static TerrainComponent TerrainView = null!;
    public static WorldStreamer Streamer = null!;
    public static PhysicsWorld3D Physics = null!;
    public static InstancePool Veg = null!;
    public static NavMesh? Nav;
    public static ChunkStore? Store;
    public static Vector3 Base;
    public static int Zones, Trees, Heightfields;
    public static double ScatterMs;
    public const float BaseHalf = 28f;
}

public sealed class RigGame : Game
{
    private readonly uint _seed; private readonly string _biome; private readonly bool _still;
    public int Frames;
    private int _id = 1000;
    private int NextId() => _id++;
    private List<VegJobDef> _jobs = new();
    private int[] _protoOfDef = Array.Empty<int>();
    private readonly List<PhysicsCharacter> _walkers = new();
    private readonly List<(SimObject Node, PhysicsCharacter C)> _walkerViews = new();
    private readonly List<(SimObject Node, BodyHandle B)> _crates = new();
    private readonly List<NavAgent> _agents = new();
    private readonly Random _rnd = new(7);
    private double _t;

    public RigGame(uint seed, string biome, bool still) { _seed = seed; _biome = biome; _still = still; }

    public override void Init()
    {
        var sw = Stopwatch.StartNew();
        DataTables.Load();
        WorldState.Create(_seed, "rig", "rig");
        Rig.Gen = WorldState.Gen; Rig.Seed = _seed;
        var (bx, bz) = Places.FindBiome(Rig.Gen, _biome);
        Console.WriteLine($"[rig] world {_seed}: {WorldState.Locations.Count} locations; {_biome} at ({bx:0}, {bz:0}) in {sw.ElapsedMilliseconds} ms");

        // ── environment ──
        var env = World.Environment;
        env.Sky = new Vector3(0.58f, 0.68f, 0.8f); env.Ambient = new Vector3(0.36f, 0.39f, 0.44f);
        env.Sun.Direction = -Vector3.Normalize(new Vector3(-0.468f, 0.71f, 0.527f)); env.Sun.Color = new Vector3(1.2f, 1.056f, 0.824f) * 2.2f;
        env.Fog.Enabled = true; env.Fog.Color = new Vector3(0.62f, 0.7f, 0.8f); env.Fog.Density = 0.0009f;
        env.Shadows.Enabled = true; env.Shadows.Cascades = 3; env.Shadows.MaxDistance = 420; env.Shadows.Resolution = 2048;

        // ── terrain: WYRDMARK's generator under the engine CDLOD terrain, a levelled base ──
        Rig.Terrain = new TerrainData(new WyrdTerrain(Rig.Gen));
        float by = (float)Math.Max(2, TerrainQuery.HeightAt(Rig.Gen, bx, bz));
        Rig.Base = new Vector3((float)bx, by, (float)bz);
        Rig.Terrain.Edit(new TerrainEdit(bx, bz, Rig.BaseHalf + 4, TerrainEditMode.Level) { Target = by, Square = true, Amount = 1f });
        for (int k = 0; k < 3; k++) Rig.Terrain.Edit(new TerrainEdit(bx, bz, Rig.BaseHalf + 8, TerrainEditMode.Smooth, 0.5f));
        Rig.TerrainView = new TerrainComponent(Rig.Terrain) { Ground = new SurfaceHook("rig.ground") { Fragment = "albedo = trM0.rgb * (0.82 + 0.18 * (1.0 - trSlope)) * mix(1.0, 0.72, smoothstep(0.35, 0.8, trSlope)); rough = 0.95;" } };
        var tnode = new SimObject(NextId(), "terrain"); tnode.AddComponent(Rig.TerrainView); World.Scene.AddObject(tnode);
        var sea = new SimObject(NextId(), "sea");
        sea.Transform.Position = new Vector3(Rig.Base.X, -0.2f, Rig.Base.Z); sea.Transform.Scale = new Vector3(6000, 1, 6000);
        sea.AddComponent(new MeshComponent(Mesh.Plane(1f), Materials3D.Solid("rig_sea", new Color(40, 90, 130, 210))));
        World.Scene.AddObject(sea);

        // ── chunk store: the base's terrain edits, one "terrain.edit" section per 32 m chunk ──
        var dir = Path.Combine(Path.GetTempPath(), $"bdv-editor-rig-store-{_seed}");
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        Rig.Store = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 1, Seed = _seed, ChunkSize = 32, RegionChunks = 32 });
        Rig.Store.Section("terrain.edit", 1);
        int c0x = (int)Math.Floor((bx - Rig.BaseHalf - 12) / 32), c1x = (int)Math.Floor((bx + Rig.BaseHalf + 12) / 32);
        int c0z = (int)Math.Floor((bz - Rig.BaseHalf - 12) / 32), c1z = (int)Math.Floor((bz + Rig.BaseHalf + 12) / 32);
        for (int cz = c0z; cz <= c1z; cz++) for (int cx = c0x; cx <= c1x; cx++)
            if (Rig.Terrain.Edits.SaveChunk(cx, cz) is { } bytes) Rig.Store.Write(cx, cz, "terrain.edit", bytes);
        Rig.Store.SaveAsync();

        // ── physics ──
        Rig.Physics = new PhysicsWorld3D(new Physics3DSettings { TickRate = 60 }, "rig");
        BuildBase();

        // ── vegetation: every exported veg def as a prototype of one pool; zones scattered by the TS rules on the streamer ──
        Rig.Veg = new InstancePool("wyrdmark.veg (rig)");
        LoadVeg();
        var vnode = new SimObject(NextId(), "vegetation"); vnode.AddComponent(Rig.Veg); World.Scene.AddObject(vnode);

        // ── the streamer: collider heightfields near, vegetation zones far ──
        Rig.Streamer = new WorldStreamer("rig") { BudgetMs = 2.0 };
        Rig.Streamer.Add(new StreamLayer<HfChunk>
        {
            Id = "physics.hf", ChunkSize = 32, Radius = 160, Order = 0,
            Prepare = static (c, d, ct) => { var h = Rig.Terrain.Chunk(c.X, c.Z); d.Data = HeightfieldData.Prepare(new Vector2(c.X * 32, c.Z * 32), 1, 33, h.H); },
            Build = static (c, d, b) => { d.Handle = Rig.Physics.AddHeightfield(d.Data!); Rig.Heightfields++; return true; },
            Release = static (c, d) => { if (d.Handle.IsValid) Rig.Physics.RemoveHeightfield(d.Handle); d.Handle = default; Rig.Heightfields--; },
            Reset = static d => { d.Data = null; d.Handle = default; },
        });
        var jobs = _jobs; var protoOf = _protoOfDef; var seed = _seed;
        Rig.Streamer.Add(new StreamLayer<VegZone>
        {
            Id = "veg.zones", ChunkSize = 64, Radius = 620, Order = 1, Lods = [256],
            Prepare = (c, d, ct) => ScatterZone(c, d, jobs, protoOf, seed),
            Build = static (c, d, b) => { if (d.M.Count > 0) d.Chunk = Rig.Veg.AddChunk(d.M.ToArray(), d.P.ToArray(), key: $"{c.X},{c.Z}"); Rig.Zones++; Rig.Trees += d.M.Count; return true; },
            Release = static (c, d) => { if (d.Chunk.IsValid) { Rig.Trees -= Rig.Veg.CountOf(d.Chunk); Rig.Veg.RemoveChunk(d.Chunk); } d.Chunk = InstanceChunk.None; Rig.Zones--; },
            Reset = static d => { d.M.Clear(); d.P.Clear(); d.Chunk = InstanceChunk.None; },
        });
        World.Scene.AddObject(Rig.Streamer.Root);

        // ── camera: over the base, looking across it into the forest ──
        Camera.Perspective(55, 0.3f, 3000);
        Camera.Position = Rig.Base + new Vector3(-46, 34, 52);
        Camera.Target = Rig.Base + new Vector3(10, 0, -12);
        Rig.Streamer.SetFocus(Camera.Position, Vector3.Normalize(Camera.Target - Camera.Position));
        Rig.Streamer.BudgetMs = 40;   // the start area before the first frame (the loader's budget)
        var ready = Stopwatch.StartNew();
        while (!Rig.Streamer.Ready(200) && ready.ElapsedMilliseconds < 8000) { Rig.Streamer.Update(0.016f); Thread.Sleep(2); }
        Rig.Streamer.BudgetMs = 2.0;
        Rig.TerrainView.Warm(Camera);
        Console.WriteLine($"[rig] ready in {sw.ElapsedMilliseconds} ms: {Rig.Veg.Prototypes.Count} veg prototypes, {Rig.Trees:N0} instances in {Rig.Zones} zones, {Rig.Heightfields} heightfields, {Rig.Physics.BodyCount} bodies, nav {Rig.Nav?.Polys.Count ?? 0} polys");
    }

    private sealed class HfChunk { public HeightfieldData? Data; public HeightfieldHandle Handle; }
    private sealed class VegZone { public readonly List<Matrix4x4> M = new(); public readonly List<int> P = new(); public InstanceChunk Chunk = InstanceChunk.None; }

    private static void ScatterZone(StreamChunk c, VegZone d, List<VegJobDef> jobs, int[] protoOf, uint seed)
    {
        var t0 = Stopwatch.GetTimestamp();
        var outp = Scatter.Zone(Rig.Gen, seed, c.X, c.Z, 64, jobs);
        float bx = Rig.Base.X, bz = Rig.Base.Z, clear = Rig.BaseHalf + 10;
        for (int di = 0; di < outp.Length; di++)
        {
            int proto = protoOf[di];
            if (proto < 0) continue;
            var a = outp[di];
            for (int k = 0; k + Scatter.Stride <= a.Length; k += Scatter.Stride)
            {
                float x = a[k], y = a[k + 1], z = a[k + 2];
                if (MathF.Abs(x - bx) < clear && MathF.Abs(z - bz) < clear) continue;   // the base's clearing
                if (c.Lod > 0 && (di & 1) == 1) continue;                                // far zones: half the small stuff
                float yaw = a[k + 3], s = a[k + 4], tx = a[k + 5], tz = a[k + 6];
                y = Rig.Terrain.HeightAt(x, z) + (y - (float)Rig.Gen.Height(x, z));     // the TS sink, on the drawn surface
                d.M.Add(Matrix4x4.CreateScale(s) * Matrix4x4.CreateRotationX(tx) * Matrix4x4.CreateRotationZ(tz) * Matrix4x4.CreateRotationY(yaw) * Matrix4x4.CreateTranslation(x, y, z));
                d.P.Add(proto);
            }
        }
        Rig.ScatterMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    // ── the base: walls (static), crates (dynamic), characters walking, a nav mesh with agents ──
    private void BuildBase()
    {
        var b = Rig.Base; float H = Rig.BaseHalf;
        var wallMat = Materials.New("rig_wall", new Color(120, 96, 70)).WithPbr(0, 0.9f);
        var crateMat = Materials.New("rig_crate", new Color(170, 130, 80)).WithPbr(0, 0.8f);
        var bodyMat = Materials.New("rig_body", new Color(210, 200, 185)).WithPbr(0, 0.7f);
        // walls: a ring with a gate on the south side, an inner L wall
        var walls = new List<(Vector3 C, Vector3 Half)>
        {
            (new(0, 1.5f, -H), new(H, 1.5f, 0.4f)), (new(-H, 1.5f, 0), new(0.4f, 1.5f, H)), (new(H, 1.5f, 0), new(0.4f, 1.5f, H)),
            (new(-H * 0.6f, 1.5f, H), new(H * 0.4f, 1.5f, 0.4f)), (new(H * 0.6f, 1.5f, H), new(H * 0.4f, 1.5f, 0.4f)),
            (new(-6, 1.5f, -4), new(10, 1.5f, 0.4f)), (new(4, 1.5f, 4), new(0.4f, 1.5f, 8)),
        };
        var cube = Mesh.Cube();
        foreach (var (c, half) in walls)
        {
            var p = b + c;
            Rig.Physics.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(half), p));
            var n = new SimObject(NextId(), "wall"); n.Transform.Position = p; n.Transform.Scale = half * 2; n.AddComponent(new MeshComponent(cube, wallMat)); World.Scene.AddObject(n);
        }
        // crates dropped in a pile
        var crate = PhysicsShape.Box(new Vector3(0.45f));
        for (int i = 0; i < 40; i++)
        {
            var p = b + new Vector3(-12 + (i % 5) * 1.1f, 2 + (i / 5) * 1.05f, 10 + (i % 3) * 0.3f);
            var bh = Rig.Physics.CreateBody(RigidBodyDesc.Dynamic(crate, p, mass: 30) with { ReportContacts = i % 4 == 0, Interpolate = true });
            var n = new SimObject(NextId(), "crate"); n.Transform.Position = p; n.Transform.Scale = new Vector3(0.9f); n.AddComponent(new MeshComponent(cube, crateMat)); World.Scene.AddObject(n);
            _crates.Add((n, bh));
        }
        // characters (Jolt CharacterVirtual)
        var cap = Primitives.Capsule(0.38f, 1.0f).Mesh;
        for (int i = 0; i < 14; i++)
        {
            var p = b + new Vector3(-20 + (i % 7) * 5, 0.2f, -20 + (i / 7) * 30);
            var c = Rig.Physics.CreateCharacter(new CharacterDesc { Radius = 0.38f, Height = 1.76f, Mass = 80 }, p);
            _walkers.Add(c);
            var n = new SimObject(NextId(), $"walker {i}"); n.AddComponent(new MeshComponent(cap, bodyMat)); World.Scene.AddObject(n);
            _walkerViews.Add((n, c));
        }
        // nav: the levelled base as a walkability grid (walls blocked) → polys; agents wander between random points
        float cell = 1f; int nx = (int)(H * 2 / cell), nz = nx;
        var walk = new bool[nx * nz];
        var origin = new Vector3(b.X - H, b.Y, b.Z - H);
        for (int z = 0; z < nz; z++) for (int x = 0; x < nx; x++)
        {
            var wp = new Vector3(origin.X + (x + 0.5f) * cell, 0, origin.Z + (z + 0.5f) * cell);
            bool blocked = false;
            foreach (var (c, half) in walls) { var cc = b + c; if (MathF.Abs(wp.X - cc.X) < half.X + 0.6f && MathF.Abs(wp.Z - cc.Z) < half.Z + 0.6f) { blocked = true; break; } }
            walk[z * nx + x] = !blocked;
        }
        Rig.Nav = NavMeshBuilder.FromGrid(walk, nx, nz, origin + new Vector3(0, 0.02f, 0), cell);
        var agentMat = Materials.New("rig_agent", new Color(240, 160, 80)).WithPbr(0, 0.6f);
        var cone = Primitives.Cone(0.35f, 1.2f).Mesh;
        for (int i = 0; i < 10; i++)
        {
            var n = new SimObject(NextId(), $"agent {i}");
            n.Transform.Position = origin + new Vector3(4 + i * 4.5f, 0, 3 + (i % 3) * 2);
            var a = new NavAgent(Rig.Nav) { Speed = 2.4f + (i % 3) * 0.5f, Radius = 0.35f };
            n.AddComponent(a); n.AddComponent(new MeshComponent(cone, agentMat));
            World.Scene.AddObject(n);
            _agents.Add(a);
        }
    }

    // ── the exported vegetation (port-assets veg manifest), a compact swatch array of the layers it uses ──
    private void LoadVeg()
    {
        var assets = Path.Combine(Paths.TsGame, "port-assets");
        var manPath = Path.Combine(assets, "manifests", "veg.json");
        _jobs = Scatter.JobDefs(Reg.Veg.All());
        var defsSorted = Reg.Veg.All().ToList();
        Js.Sort(defsSorted, (a, b) => string.CompareOrdinal(a.Id, b.Id) < 0 ? -1 : 1);
        _protoOfDef = Enumerable.Repeat(-1, _jobs.Count).ToArray();
        if (!File.Exists(manPath)) { Console.WriteLine($"[rig] no port-assets at {assets}: no vegetation"); return; }
        var veg = JsonDocument.Parse(File.ReadAllText(manPath)).RootElement.GetProperty("veg");
        var sw = Stopwatch.StartNew();
        // pass 1: every def's levels and their mesh parts (the swatch layers they use)
        var used = new SortedSet<int>();
        var protos = new List<(int Def, string Id, List<(float Dist, bool Shadow, List<(Mesh Mesh, bool Foliage, float[] AMat)> Parts)> Levels)>();
        for (int di = 0; di < defsSorted.Count; di++)
        {
            if (!veg.TryGetProperty(defsSorted[di].Id, out var def) || !def.TryGetProperty("lods", out var lods) || lods.GetArrayLength() == 0) continue;
            var levels = new List<(float, bool, List<(Mesh, bool, float[])>)>();
            bool ok = true;
            foreach (var lod in lods.EnumerateArray())
            {
                var file = Path.Combine(assets, lod.GetProperty("file").GetString()!);
                if (!File.Exists(file)) { ok = false; break; }
                var parts = RigGlb.Load(file);
                if (parts.Count == 0) { ok = false; break; }
                foreach (var (_, _, amat) in parts) for (int k = 0; k < amat.Length; k += 3) used.Add((int)MathF.Round(amat[k]));
                levels.Add((lod.GetProperty("dist").GetSingle(), lod.GetProperty("shadow").GetBoolean(), parts));
            }
            if (ok && levels.Count > 0) protos.Add((di, defsSorted[di].Id, levels));
        }
        // the compact swatch array: only the layers these meshes use, aMat.x remapped (no 982-layer upload)
        var swm = JsonDocument.Parse(File.ReadAllText(Path.Combine(assets, "manifests", "swatches.json"))).RootElement.GetProperty("swatches");
        int size = swm.GetProperty("size").GetInt32(), total = swm.GetProperty("layers").GetInt32();
        var raw = File.ReadAllBytes(Path.Combine(assets, swm.GetProperty("rawFile").GetString()!));
        var layers = used.Where(l => l >= 0 && l < total).ToList();
        var remap = new Dictionary<int, int>(); for (int i = 0; i < layers.Count; i++) remap[layers[i]] = i;
        var arr = Texture.CreateArray("rig_swatches", size, size, Math.Max(1, layers.Count), new TextureOptions { Srgb = true, Smooth = true, Mipmaps = true, Wrap = TextureWrap.Repeat, Anisotropy = 4 }, register: false);
        for (int i = 0; i < layers.Count; i++) arr.SetLayer(i, raw.AsSpan(layers[i] * size * size * 4, size * size * 4), regenerateMipmaps: i == layers.Count - 1);
        const string Uni = "uniform sampler2DArray uSwatches;";
        const string Vert = "vMat = aMat; vSwUv = a_uv;";
        const string Frag = "{ vec4 swc = texture(uSwatches, vec3(vSwUv, vMat.x + 0.1)); albedo *= swc.rgb; alpha *= swc.a; emissive += albedo * vMat.y; }";
        var solidHook = new SurfaceHook("rig_veg_solid") { Attributes = "vec3 aMat;", Varyings = "vec3 vMat; vec2 vSwUv;", Uniforms = Uni, Vertex = Vert, Fragment = Frag };
        var foliageHook = new SurfaceHook("rig_veg_foliage") { Attributes = "vec3 aMat;", Varyings = "vec3 vMat; vec2 vSwUv;", Uniforms = Uni, Vertex = Vert, Fragment = Frag };
        var solid = Materials.New("rig_veg_solid", Color.White).WithPbr(0, 0.92f).WithSurfaceHook(solidHook);
        var foliage = Materials.New("rig_veg_foliage", Color.White).WithPbr(0, 0.85f).WithBlend(BlendMode.Cutout).WithSurfaceHook(foliageHook);
        foliage.AlphaCutoff = 0.5f; foliage.AlphaToCoverage = true; foliage.DoubleSided = true;
        solid.Set("uSwatches", arr); foliage.Set("uSwatches", arr);
        // pass 2: complete prototypes into the pool
        int partCount = 0;
        foreach (var (di, id, levels) in protos)
        {
            var proto = new InstancePrototype(id) { Band = 2f };
            foreach (var (dist, shadow, parts) in levels)
            {
                var lv = new InstanceLod(dist) { CastShadows = shadow };
                foreach (var (mesh, fol, amat) in parts)
                {
                    for (int k = 0; k < amat.Length; k += 3) amat[k] = remap.TryGetValue((int)MathF.Round(amat[k]), out var r) ? r : 0;
                    mesh.SetAttribute("aMat", amat, 3);
                    lv.Add(mesh, fol ? foliage : solid);
                    partCount++;
                }
                proto.Levels.Add(lv);
            }
            _protoOfDef[di] = Rig.Veg.AddPrototype(proto);
        }
        Rig.Veg.CascadeRules[0] = new InstanceShadowRule(maxDistance: 150);
        Rig.Veg.CascadeRules[1] = new InstanceShadowRule(minSize: 0.6f);
        Rig.Veg.CascadeRules[2] = new InstanceShadowRule(minSize: 1.5f, minDistance: 130);
        Rig.Veg.LocalLightShadows = false;
        Console.WriteLine($"[rig] veg: {Rig.Veg.Prototypes.Count} of {defsSorted.Count} defs exported, {partCount} mesh parts, {layers.Count} of {total} swatch layers in {sw.ElapsedMilliseconds} ms");
    }

    public override void Update(double dt)
    {
        Frames++;
        _t += dt;
        float fdt = (float)Math.Min(dt, 0.05);
        // the camera drifts around the base (the editor camera can take over: "stream from the editor camera")
        if (!_still)
        {
            float a = (float)(_t * 0.05);
            Camera.Position = Rig.Base + new Vector3(MathF.Cos(a) * 64, 34, MathF.Sin(a) * 64);
            Camera.Target = Rig.Base + new Vector3(0, 2, 0);
        }
        Rig.Streamer.SetFocus(Camera.Position, Vector3.Normalize(Camera.Target - Camera.Position));
        Rig.Streamer.Update(fdt);
        // walkers: a new heading every few seconds, kept inside the base
        for (int i = 0; i < _walkers.Count; i++)
        {
            var c = _walkers[i];
            if ((Frames + i * 37) % 180 == 0 || c.Wish == Vector3.Zero)
            {
                var to = Rig.Base + new Vector3((float)(_rnd.NextDouble() * 2 - 1) * (Rig.BaseHalf - 3), 0, (float)(_rnd.NextDouble() * 2 - 1) * (Rig.BaseHalf - 3));
                var d = to - c.Position; d.Y = 0;
                c.Move(d.LengthSquared() > 0.01f ? Vector3.Normalize(d) * 2.2f : Vector3.Zero, (Frames + i) % 400 == 0 ? 5f : 0f);
            }
        }
        Rig.Physics.Advance(fdt);
        foreach (var (n, c) in _walkerViews) n.Transform.Position = c.InterpolatedPosition(Rig.Physics.Alpha) + new Vector3(0, 0.88f, 0);
        foreach (var (n, b) in _crates)
        {
            Rig.Physics.GetInterpolatedPose(b, out var p, out var q);
            n.Transform.Position = p; n.Transform.Orientation = q; n.Transform.UseOrientation = true;
        }
        foreach (var a in _agents)
            if (a.Arrived || a.PathFailed)
            {
                var to = Rig.Base + new Vector3((float)(_rnd.NextDouble() * 2 - 1) * (Rig.BaseHalf - 2), 0, (float)(_rnd.NextDouble() * 2 - 1) * (Rig.BaseHalf - 2));
                a.SetDestination(to);
            }
    }
}

/// <summary>WYRDMARK's generator as an engine terrain provider: heights at the requested grid, mask 0 = the biome colour of the
/// TS mapgen (blended), alpha = forest.</summary>
public sealed class WyrdTerrain(WorldGen gen) : ITerrainProvider
{
    public int MaskLayers => 1;
    public TerrainBounds Bounds => new(-WorldGen.EdgeR, -WorldGen.EdgeR, WorldGen.EdgeR, WorldGen.EdgeR, -120, 700);
    public float Height(double x, double z) => (float)gen.Height(x, z);
    public void Sample(in TerrainGrid g, Span<float> heights, Span<byte> masks)
    {
        var o = new GenOut();
        for (int j = 0; j < g.Nz; j++)
            for (int i = 0; i < g.Nx; i++)
            {
                int k = j * g.Nx + i;
                var s = gen.Sample(g.X(i), g.Z(j), o);
                heights[k] = (float)s.H;
                if (masks.Length == 0) continue;
                var a = WorldMap.Colors[s.B0]; var b = WorldMap.Colors[s.B1]; double t = s.Blend;
                double r = a.R + (b.R - a.R) * t, gg = a.G + (b.G - a.G) * t, bb = a.B + (b.B - a.B) * t;
                if (s.H < 0) { r *= 0.6; gg *= 0.7; bb = Math.Min(255, bb * 1.05 + 20); }
                if (s.Lava > 0.3) { r = 200; gg = 80; bb = 30; }
                int m = k * 4;
                masks[m] = (byte)(r * 0.8); masks[m + 1] = (byte)(gg * 0.8); masks[m + 2] = (byte)(bb * 0.8); masks[m + 3] = (byte)Math.Clamp(s.Forest * 255, 0, 255);
            }
    }
}

/// <summary>Minimal reader of the exported veg GLBs (POSITION, NORMAL, TEXCOORD_0, COLOR_0, _AMAT, 16/32-bit indices) — the
/// gpuinst rig's reader (E11's GlbLoader custom attributes replace it).</summary>
static class RigGlb
{
    public static List<(Mesh Mesh, bool Foliage, float[] AMat)> Load(string path)
    {
        var b = File.ReadAllBytes(path);
        int jlen = BitConverter.ToInt32(b, 12);
        var j = JsonDocument.Parse(b.AsMemory(20, jlen)).RootElement;
        int binStart = 20 + jlen + 8;
        var acc = j.GetProperty("accessors"); var views = j.GetProperty("bufferViews"); var mats = j.TryGetProperty("materials", out var mm) ? mm : default;
        (int Off, int N, int Ct) At(int a)
        {
            var ac = acc[a]; var bv = views[ac.GetProperty("bufferView").GetInt32()];
            return (binStart + (bv.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0) + (ac.TryGetProperty("byteOffset", out var o2) ? o2.GetInt32() : 0), ac.GetProperty("count").GetInt32(), ac.GetProperty("componentType").GetInt32());
        }
        float[] F(int a, int comps) { var (off, n, _) = At(a); var r = new float[n * comps]; Buffer.BlockCopy(b, off, r, 0, r.Length * 4); return r; }
        uint[] Idx(int a)
        {
            var (off, n, ct) = At(a);
            var r = new uint[n];
            if (ct == 5125) Buffer.BlockCopy(b, off, r, 0, n * 4);
            else if (ct == 5123) for (int i = 0; i < n; i++) r[i] = BitConverter.ToUInt16(b, off + i * 2);
            else for (int i = 0; i < n; i++) r[i] = b[off + i];
            return r;
        }
        var res = new List<(Mesh, bool, float[])>();
        foreach (var mesh in j.GetProperty("meshes").EnumerateArray())
            foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
            {
                var at = prim.GetProperty("attributes");
                if (!at.TryGetProperty("POSITION", out var pa) || !prim.TryGetProperty("indices", out var ia)) continue;
                if (prim.TryGetProperty("extras", out var ex) && ex.TryGetProperty("noMaterial", out _)) continue;
                var pos = F(pa.GetInt32(), 3);
                int n = pos.Length / 3;
                var nrm = at.TryGetProperty("NORMAL", out var na) ? F(na.GetInt32(), 3) : new float[n * 3];
                var uv = at.TryGetProperty("TEXCOORD_0", out var ua) ? F(ua.GetInt32(), 2) : new float[n * 2];
                var col = at.TryGetProperty("COLOR_0", out var ca) ? F(ca.GetInt32(), 3) : Enumerable.Repeat(1f, n * 3).ToArray();
                var amat = at.TryGetProperty("_AMAT", out var aa) ? F(aa.GetInt32(), 3) : new float[n * 3];
                var v = new float[n * 12];
                for (int i = 0; i < n; i++)
                {
                    int o = i * 12;
                    v[o] = pos[i * 3]; v[o + 1] = pos[i * 3 + 1]; v[o + 2] = pos[i * 3 + 2];
                    v[o + 3] = nrm[i * 3]; v[o + 4] = nrm[i * 3 + 1]; v[o + 5] = nrm[i * 3 + 2];
                    v[o + 6] = uv[i * 2]; v[o + 7] = uv[i * 2 + 1];
                    v[o + 8] = col[i * 3]; v[o + 9] = col[i * 3 + 1]; v[o + 10] = col[i * 3 + 2]; v[o + 11] = 1f;
                }
                var m = new Mesh(v, Idx(ia.GetInt32()), skinned: false, colors: true);
                bool foliage = prim.TryGetProperty("material", out var mi) && mats.ValueKind == JsonValueKind.Array && (mats[mi.GetInt32()].GetProperty("name").GetString() ?? "").Contains("foliage");
                res.Add((m, foliage, amat));
            }
        return res;
    }
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  the rig's editor providers (what a game supplies; WYRDMARK's own are in src/Examples/Wyrdmark/EditorExt)
// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════

/// <summary>World Map: the TS mapgen raster of the rig's world, the placed locations, the base.</summary>
public sealed class RigWorldMap : IWorldMapProvider
{
    public string Name => $"rig world · WYRDMARK seed {Rig.Seed}";
    public WorldMapBounds Bounds => new(-(WorldGen.EdgeR + 300), -(WorldGen.EdgeR + 300), WorldGen.EdgeR + 300, WorldGen.EdgeR + 300);
    public string RasterKey => $"rig:{Rig.Seed}";
    public byte[] Raster(string layer, int size) => WorldMap.Rgba(Rig.Gen ?? new WorldGen(1234), size);
    public IEnumerable<WorldMapPin> Pins()
    {
        foreach (var l in WorldState.Locations)
            yield return new WorldMapPin($"{l.Id}#{l.Idx}", Reg.Locations.Get(l.Id)?.Name ?? l.Id, l.X, l.Z, Reg.Locations.Get(l.Id)?.Biome is { Count: > 0 } b ? b[0] : "locations", Target: l);
        yield return new WorldMapPin("base", "the rig's base", Rig.Base.X, Rig.Base.Z, "rig", 0x40ff80u);
    }
    public string? Describe(double x, double z)
    {
        if (Rig.Gen == null) return null;
        var o = Rig.Gen.Sample(x, z, new GenOut());
        return $"{Biomes.Id(o.B0)} · {Rig.Terrain?.HeightAt((float)x, (float)z) ?? (float)o.H:0.0} m";
    }
    public double? HeightAt(double x, double z) => Rig.Terrain != null ? Math.Max(0, Rig.Terrain.HeightAt((float)x, (float)z)) : null;
}

/// <summary>A game debug source (the plumbing every panel offers): the rig's own scatter numbers in Streaming.</summary>
public sealed class RigScatterSource : IWorldDebugSource
{
    public string Name => "rig vegetation scatter (WYRDMARK Scatter.Zone)";
    public string Category => "streaming";
    public IEnumerable<(string Label, string Value)> Stats()
    {
        yield return ("zones", $"{Rig.Zones:N0} resident · {Rig.Trees:N0} instances");
        yield return ("last scatter", $"{Rig.ScatterMs:0.00} ms per 64 m zone (worker)");
        yield return ("heightfields", $"{Rig.Heightfields} chunks of 32 m");
    }
}

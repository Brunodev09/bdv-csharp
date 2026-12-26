#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:project ../src/Examples/Wyrdmark.Sim/Wyrdmark.Sim.csproj
// [wyrdmark-nav] Streamed navigation debug view on WYRDMARK's OWN terrain (Wyrdmark.Sim WorldGen, seed 1234 — the heights are the
// TS game's, bit for bit) with its EXPORTED building pieces (port-assets GLBs drawn; Data/pieces.json collider boxes in Jolt) and
// EXPORTED creatures (port-assets GLBs, rest pose; Data/creatures.json radius / height / run speed / turn rate). A crowd of
// creatures besieges a walled base: round it, and through a trench dug (at --dig seconds) in a raised earthen ridge.
// The ground is drawn flat-shaded from the heights (a debug view, NOT the game's ground look); the overlay is the nav debug draw:
// polygons tinted by area (each rectangle its own shade), walls red, tile crossings yellow, links magenta / orange / cyan,
// agents (circle = body, line = facing, white = the path being walked; orange = immobile > 0.5 s).
//
//   dotnet run -c Release sketches/nav_world.cs -- --shot out.png --frames 600 --size 1600x900 --view top|oblique|gate|trench
//        [--type small|medium|large|huge] [--agents 160] [--dig 6] [--nostats]
using BdvEngine;
using BdvEngine.Navigation;
using BdvEngine.Physics3D;
using System.Numerics;
using System.Text.Json;
using Wyrdmark;

string view = Arg("--view", "oblique"); string typeName = Arg("--type", "medium");
int agentCount = int.Parse(Arg("--agents", "160")); float digAt = float.Parse(Arg("--dig", "6"), System.Globalization.CultureInfo.InvariantCulture);
string portAssets = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    + "/Desktop/Work/bdv-architect/wyrdmark/port-assets";
string dataDir = Path.Combine(FindRoot(), "src/Examples/Wyrdmark/Data");

var gen = new WorldGen(1234);
var (sx, sz) = Places.FindBiome(gen, "hearth");
var origin = new Vector3((float)Math.Round(sx / 32) * 32, 0, (float)Math.Round(sz / 32) * 32);   // the scene, in WYRDMARK world coordinates
Console.WriteLine($"[nav_world] Hearthmeads spot ({sx:F0}, {sz:F0}) → scene origin {origin.X},{origin.Z}");
var terrain = new TerrainData(new WorldGenTerrain(gen));
var physics = new PhysicsWorld3D(new Physics3DSettings { TickRate = 60 });
var nav = new NavWorld(new NavWorldSettings { TileSize = 32, SeaLevel = 0 }) { Terrain = terrain, Physics = physics, Name = "wyrdmark" };
nav.AddType(new NavAgentType { Name = "small", Radius = 0.3f, Height = 1.0f, CellSize = 0.25f, JumpUp = 0.5f });
nav.AddType(new NavAgentType { Name = "medium", Radius = 0.45f, Height = 2.3f, CellSize = 0.25f });
nav.AddType(new NavAgentType { Name = "large", Radius = 0.75f, Height = 2.8f, CellSize = 0.5f });
nav.AddType(new NavAgentType { Name = "huge", Radius = 1.4f, Height = 4.6f, CellSize = 0.5f, JumpDistance = 1.5f, JumpUp = 0.6f });
int drawType = nav.Types.First(t => t.Name == typeName).Index;
var pieces = LoadPieces(Path.Combine(dataDir, "pieces.json"));
var creatures = LoadCreatures(Path.Combine(dataDir, "creatures.json"));
var crowd = new NavCrowd(nav);
var chars = new Dictionary<int, PhysicsCharacter>();
var bodies = new Dictionary<int, SimObject>();
var hf = new Dictionary<(int, int), HeightfieldHandle>();
NavDebugDraw? debug = null;
Font? font = null;
OrbitControls? orbit = null;
bool dug = false; float simT = 0; int frame = 0;
SimObject? groundObj = null;
float ridgeX = origin.X + 48;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 55);
        var (tgt, dist, yaw, pitch) = view switch
        {
            "top" => (origin + new Vector3(0, 0, 0), 170f, -0.0f, 1.45f),
            "gate" => (origin + new Vector3(14, 0, 0), 26f, -1.2f, 0.75f),
            "trench" => (origin + new Vector3(48, 0, 0), 30f, -0.6f, 0.85f),
            _ => (origin + new Vector3(-5, 0, 0), 120f, -0.7f, 0.72f),
        };
        tgt.Y = terrain.HeightAt(tgt.X, tgt.Z);
        orbit = new OrbitControls(target: tgt, distance: dist, yaw: yaw, pitch: pitch) { MaxDistance = 400 };
        w.Camera.AddControls(orbit);
        w.Environment.Sky = new Vector3(0.55f, 0.64f, 0.76f);
        w.Environment.Ambient = new Vector3(0.42f, 0.43f, 0.46f);
        w.Add(new DirectionalLight(new Vector3(-0.45f, -1f, -0.3f)));
        w.Environment.Shadows.Distance = 220f;
        try { font = Font.LoadDefault("nav_world", 40); } catch { font = null; }

        // the earthen ridge (raised +5 m, a terrain edit) across the scene, east of the base
        terrain.Modify(new TerrainRect((int)ridgeX - 3, (int)origin.Z - 400, (int)ridgeX + 3, (int)origin.Z + 400),
            (int ix, int iz, ref float d, Span<byte> p) => { d = MathF.Abs(ix - ridgeX) <= 2.5f ? 5f : 0f; return true; });
        GroundMesh(w, origin, 130, 100);
        for (int cz = (int)MathF.Floor((origin.Z - 100) / 32); cz <= (int)MathF.Floor((origin.Z + 100) / 32); cz++)
            for (int cx = (int)MathF.Floor((origin.X - 130) / 32); cx <= (int)MathF.Floor((origin.X + 130) / 32); cx++)
                hf[(cx, cz)] = physics.AddHeightfield(HeightfieldData.Prepare(new Vector2(cx * 32, cz * 32), 1, 33, terrain.Chunk(cx, cz).H));
        // the walled base: exported stakewalls + the wood gate (east)
        var decoded = new Dictionary<string, GlbDecoded>();
        void Piece(string id, Vector3 at, float yaw)
        {
            PlaceCollider(physics, pieces, id, at, yaw);
            var file = PieceFile(portAssets, id);
            if (file == null) return;
            if (!decoded.TryGetValue(id, out var d)) decoded[id] = d = GlbLoader.Decode(file);
            var fences = new List<GpuFence>();
            var node = GlbLoader.Instantiate(d, w.NextId, fences);
            node.Transform.Position = at; node.Transform.Rotation = new Vector3(0, yaw, 0);
            w.Scene.AddObject(node);
        }
        const float half = 12;
        for (int i = 0; i < 12; i++)
        {
            float u = -half + 1 + i * 2;
            Piece("stakewall", G(origin.X + u, origin.Z - half) - new Vector3(0, 0.2f, 0), 0);
            Piece("stakewall", G(origin.X + u, origin.Z + half) - new Vector3(0, 0.2f, 0), MathF.PI);
            Piece("stakewall", G(origin.X - half, origin.Z + u) - new Vector3(0, 0.2f, 0), MathF.PI / 2);
            if (i != 5 && i != 6) Piece("stakewall", G(origin.X + half, origin.Z + u) - new Vector3(0, 0.2f, 0), -MathF.PI / 2);
        }
        Piece("wood_gate", G(origin.X + half, origin.Z) - new Vector3(0, 0.1f, 0), MathF.PI / 2);
        // a hall inside: exported walls, a door gap
        for (int i = 0; i < 3; i++)
        {
            float u = -2 + i * 2;
            Piece("wood_wall_2x2", G(origin.X + u, origin.Z - 3) - new Vector3(0, 0.1f, 0), 0);
            Piece("wood_wall_2x2", G(origin.X - 3, origin.Z + u) - new Vector3(0, 0.1f, 0), MathF.PI / 2);
            Piece("wood_wall_2x2", G(origin.X + u, origin.Z + 3) - new Vector3(0, 0.1f, 0), 0);
            if (i != 1) Piece("wood_wall_2x2", G(origin.X + 3, origin.Z + u) - new Vector3(0, 0.1f, 0), MathF.PI / 2);
        }
        nav.RequestArea(origin + new Vector3(-5, 0, 0), 110);
        nav.BuildNow();
        Console.WriteLine("[nav_world] " + nav.Describe());

        // the creatures: five WYRDMARK classes west of the base, goals east of the ridge
        string[] roster = ["grimling", "wight", "frostwolf", "bloodtick", "barkbrute", "gloamtroll", "drowned", "skorn_strawman"];
        var glb = new Dictionary<string, GlbDecoded?>();
        for (int k = 0; k < agentCount; k++)
        {
            var c = creatures.First(x => x.Id == roster[k % roster.Length]);
            int type = nav.TypeFor(c.Radius, c.Height);
            var spawn = G(origin.X - 90 + (k % 10) * 3.2f, origin.Z - 32 + (k / 10) * 3.3f);
            int id = crowd.Add(spawn, MathF.PI / 2, NavCrowdParams.For(nav.Types[type], speed: c.Run, turnDegrees: c.Turn, radius: c.Radius, height: c.Height));
            crowd.SetTarget(id, G(origin.X + 72 + (k % 10) * 2.6f, origin.Z - 24 + (k / 10) * 2.6f));
            chars[id] = physics.CreateCharacter(new CharacterDesc { Radius = c.Radius, Height = MathF.Max(c.Height, 2 * c.Radius + 0.1f), Mass = 80 }, spawn + new Vector3(0, 0.05f, 0));
            if (!glb.TryGetValue(c.Id, out var d)) { var f = CreatureFile(portAssets, c.Id); glb[c.Id] = d = f == null ? null : GlbLoader.Decode(f); }
            if (d != null)
            {
                var node = GlbLoader.Instantiate(d, w.NextId, new List<GpuFence>());
                node.Transform.Position = spawn; w.Scene.AddObject(node); bodies[id] = node;
            }
        }
        debug = new NavDebugDraw(w, nav, drawType, crowd);
    },
    update: (w, dt) =>
    {
        float h = 1 / 60f;
        simT += h; frame++;
        if (!dug && simT >= digAt)
        {
            dug = true;
            for (float xx = ridgeX - 5; xx <= ridgeX + 5; xx += 1f)
                for (float zz = origin.Z - 1.5f; zz <= origin.Z + 1.5f; zz += 1f)
                    terrain.Edit(new TerrainEdit(xx, zz, 1.0, TerrainEditMode.Level) { Target = terrain.Provider.Height(xx, zz), Square = true });
            foreach (var ((cx, cz), hh) in hf) if (MathF.Abs(cx * 32 + 16 - ridgeX) < 40) physics.ReplaceHeightfield(hh, HeightfieldData.Prepare(new Vector2(cx * 32, cz * 32), 1, 33, terrain.Chunk(cx, cz).H));
            GroundMesh(w, origin, 130, 100);
            Console.WriteLine($"[nav_world] trench dug at {simT:F1} s");
        }
        foreach (var (id, ch) in chars) crowd.SetPosition(id, ch.Position);
        crowd.Update(h);
        foreach (var (id, ch) in chars)
        {
            var a = crowd[id];
            if (a.State == NavAgentState.OnLink) ch.Teleport(a.LinkPosition, resetVelocity: false);
            else if (a.Landed) ch.Teleport(a.LinkTo, resetVelocity: false);
            else ch.Move(a.Wish, a.WantsHop && ch.Grounded ? 6 : 0);
        }
        physics.Step(h);
        nav.Update();
        foreach (var (id, node) in bodies) { var a = crowd[id]; node.Transform.Position = chars[id].Position; node.Transform.Rotation = new Vector3(0, a.Yaw, 0); }
        debug?.Update();
        if (frame % 120 == 0) Console.WriteLine($"[nav_world] t {simT:F1}s arrived {crowd.Stats.Arrived}/{crowd.Count} walking {crowd.Stats.Walking} crowd {crowd.Stats.UpdateMs:F2} ms, longest immobile {crowd.Stats.MaxImmobile:F2} s; {nav.Describe()}");
    },
    hud: w =>
    {
        if (font == null) return;
        string[] lines =
        [
            $"nav debug view — WYRDMARK terrain (WorldGen 1234, Hearthmeads), EXPORTED pieces + creatures; type '{typeName}' drawn; flat-shaded ground (not the game look)",
            $"t {simT:F1} s  {(dug ? "trench dug" : $"trench digs at {digAt:F0} s")}   arrived {crowd.Stats.Arrived}/{crowd.Count}   crowd {crowd.Stats.UpdateMs:F2} ms   longest immobile {crowd.Stats.MaxImmobile:F2} s",
            $"tiles {nav.Stats.Tiles}  polys {nav.Stats.Polys}  links {nav.Stats.Links}  {nav.Stats.Bytes / 1024} KB   rebuilds {nav.Stats.Rebuilds} (last latency {nav.Stats.RebuildLatencyMs:F1} ms)   build {nav.Stats.BuildMsAvg:F1} ms/tile",
        ];
        for (int i = 0; i < lines.Length; i++) TextRenderer.Draw(font, lines[i], 16, 16 + i * 26, 0.4f, i == 0 ? new Color(255, 220, 150) : Color.White);
    },
    title: "nav world (WYRDMARK)");

Vector3 G(float x, float z) => new(x, terrain.HeightAt(x, z), z);

string Arg(string k, string d) { var a = Environment.GetCommandLineArgs(); for (int i = 0; i + 1 < a.Length; i++) if (a[i] == k) return a[i + 1]; return d; }

static string FindRoot()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !Directory.Exists(Path.Combine(d.FullName, "sketches"))) d = d.Parent;
    return d?.FullName ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/dev/bdv-wm/nav";
}

void GroundMesh(World w, Vector3 o, int hx, int hz)
{
    if (groundObj != null) w.Scene.RemoveObject(groundObj);
    int nx = hx * 2 + 1, nz = hz * 2 + 1;
    var v = new float[nx * nz * 12]; var idx = new uint[(nx - 1) * (nz - 1) * 6];
    for (int j = 0; j < nz; j++)
        for (int i = 0; i < nx; i++)
        {
            float x = o.X - hx + i, z = o.Z - hz + j, y = terrain.HeightAt(x, z);
            var n = terrain.NormalAt(x, z);
            int k = (j * nx + i) * 12;
            v[k] = x; v[k + 1] = y; v[k + 2] = z; v[k + 3] = n.X; v[k + 4] = n.Y; v[k + 5] = n.Z;
            float slope = 1 - n.Y;
            var c = y < 0.2f ? new Vector3(0.55f, 0.52f, 0.40f) : slope > 0.35f ? new Vector3(0.45f, 0.40f, 0.34f) : new Vector3(0.34f, 0.46f, 0.24f);
            v[k + 8] = c.X; v[k + 9] = c.Y; v[k + 10] = c.Z; v[k + 11] = 1;
        }
    int q = 0;
    for (int j = 0; j + 1 < nz; j++)
        for (int i = 0; i + 1 < nx; i++)
        {
            uint a = (uint)(j * nx + i), b = a + 1, c = a + (uint)nx, d = c + 1;
            idx[q++] = a; idx[q++] = c; idx[q++] = d; idx[q++] = a; idx[q++] = d; idx[q++] = b;
        }
    var obj = new SimObject(w.NextId(), "ground");
    var mat = Materials.New(null, Color.White); mat.Roughness = 0.95f;
    obj.AddComponent(new MeshComponent(new Mesh(v, idx, colors: true), mat));
    w.Scene.AddObject(obj);
    groundObj = obj;
}

static string? PieceFile(string pa, string id)
{
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pa, "manifests/pieces.json")));
        if (doc.RootElement.GetProperty("pieces").TryGetProperty(id, out var p)) return Path.Combine(pa, p.GetProperty("file").GetString()!);
    }
    catch { }
    return null;
}

static string? CreatureFile(string pa, string id)
{
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pa, "manifests/creatures.json")));
        if (doc.RootElement.GetProperty("creatures").TryGetProperty(id, out var c)) return Path.Combine(pa, c.GetProperty("builds")[0].GetProperty("file").GetString()!);
    }
    catch { }
    return null;
}

static void PlaceCollider(PhysicsWorld3D w, Dictionary<string, List<(Vector3 C, Vector3 S)>> pieces, string id, Vector3 at, float yaw)
{
    var cb = PhysicsShape.Compound();
    foreach (var (c, s) in pieces[id]) cb.Box(s * 0.5f, c, Quaternion.Identity);
    w.CreateBody(RigidBodyDesc.Static(cb.Build(), at, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw)));
}

static Dictionary<string, List<(Vector3 C, Vector3 S)>> LoadPieces(string path)
{
    var d = new Dictionary<string, List<(Vector3, Vector3)>>();
    using var doc = JsonDocument.Parse(File.ReadAllText(path));
    foreach (var p in doc.RootElement.GetProperty("pieces").EnumerateArray())
    {
        var list = new List<(Vector3, Vector3)>();
        if (p.TryGetProperty("colliders", out var cs))
            foreach (var c in cs.EnumerateArray())
            {
                if (c.TryGetProperty("sensor", out var sn) && sn.ValueKind == JsonValueKind.True) continue;
                var cc = c.GetProperty("c"); var ss = c.GetProperty("s");
                list.Add((new Vector3(cc[0].GetSingle(), cc[1].GetSingle(), cc[2].GetSingle()), new Vector3(ss[0].GetSingle(), ss[1].GetSingle(), ss[2].GetSingle())));
            }
        d[p.GetProperty("id").GetString()!] = list;
    }
    return d;
}

static List<(string Id, float Radius, float Height, float Run, float Turn)> LoadCreatures(string path)
{
    var l = new List<(string, float, float, float, float)>();
    using var doc = JsonDocument.Parse(File.ReadAllText(path));
    foreach (var c in doc.RootElement.GetProperty("creatures").EnumerateArray())
    {
        float F(string k, float def) => c.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : def;
        l.Add((c.GetProperty("id").GetString()!, F("radius", 0.4f), F("height", 1.8f), F("run", 4f), F("turn", 300)));
    }
    return l;
}

/// <summary>WYRDMARK's generator as the engine terrain's provider (heights only: the nav needs no masks).</summary>
sealed class WorldGenTerrain(WorldGen gen) : ITerrainProvider
{
    [ThreadStatic] private static WorldGen? t_gen;
    public int MaskLayers => 0;
    public TerrainBounds Bounds => new(-10500, -10500, 10500, 10500, -60, 400);
    // WorldGen keeps a per-thread temp: one generator per thread keeps Sample thread-safe
    private WorldGen G => t_gen ??= new WorldGen(gen.Seed, gen.Flats);
    public void Sample(in TerrainGrid g, Span<float> h, Span<byte> m) { var w = G; for (int j = 0; j < g.Nz; j++) for (int i = 0; i < g.Nx; i++) h[j * g.Nx + i] = (float)w.Height(g.X(i), g.Z(j)); }
    public float Height(double x, double z) => (float)G.Height(x, z);
}

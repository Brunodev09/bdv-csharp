#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-physics] BdvEngine.Physics3D stress rig — ENGINE TEST RIG, PLACEHOLDER GEOMETRY (primitives) except the ship: WYRDMARK's
// EXPORTED karve (port-assets GLB) drawn as is and collided through OpenHull.FromMesh (a box hull when the export is absent): 200 characters (wandering, jumping, 12 of them crewing a ship), 2,000 static
// colliders (posts and rocks), 300 dynamic debris (respawned when they fall off), streamed 64 m heightfield chunks with 1 m
// samples around a moving focus (prepared on worker threads, edited in place: craters dug every second), and a buoyant ship
// on travelling waves with its crew on deck.
//
//   dotnet run -c Release sketches/physics3d_stress.cs -- --shot out.png --frames 240 --size 1600x900
//   dotnet run -c Release sketches/physics3d_stress.cs -- --bench 900       (no window: physics numbers only, then exit)
using BdvEngine;
using BdvEngine.Physics3D;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

int bench = 0; bool shipView = false;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--bench" && i + 1 < args.Length) bench = int.Parse(args[i + 1]);
    if (args[i] == "--view" && i + 1 < args.Length && args[i + 1] == "ship") shipView = true;   // a close-up that follows the karve
}
OrbitControls? orbit = null;
var rig = new Rig();
if (bench > 0) { rig.Build(null); rig.Bench(bench); return; }

Font? font = null;
Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 55);
        orbit = shipView ? new OrbitControls(target: new Vector3(70, 1, 10), distance: 11, yaw: 2.3f, pitch: 0.38f)
                         : new OrbitControls(target: new Vector3(20, 0, 10), distance: 120, yaw: -0.75f, pitch: 0.62f) { MaxDistance = 200 };
        w.Camera.AddControls(orbit);
        w.Environment.Sky = new Vector3(0.55f, 0.64f, 0.76f);
        w.Environment.Ambient = new Vector3(0.34f, 0.35f, 0.40f);
        w.Add(new DirectionalLight(new Vector3(-0.5f, -1f, -0.35f)));
        w.Environment.Shadows.Distance = 160f;
        try { font = Font.LoadDefault("physics3d_stress", 40); } catch { font = null; }
        rig.Build(w);
    },
    update: (w, dt) => { rig.Frame(w, (float)dt); if (shipView && orbit != null) orbit.Target = rig.ShipFocus; },
    hud: w =>
    {
        if (font == null) return;
        var s = rig.World.Stats;
        string[] lines =
        [
            "ENGINE TEST RIG — placeholder geometry (BdvEngine.Physics3D on Jolt)",
            $"step {s.StepMsAvg:F2} ms  (Jolt {s.SolverMsAvg:F2}, characters {s.CharactersMsAvg:F2} = {s.CharactersMsAvg * 1000 / Math.Max(1, s.Characters):F1} us each, {s.ThreadCount + 1} threads)",
            $"bodies {s.Bodies}  awake {rig.World.ActiveBodyCount}  characters {s.Characters}  heightfield chunks {s.Heightfields}  edits {rig.Edits}  contacts/step {s.ContactEvents}",
            $"ship {rig.ShipSpeed:F1} m/s, crew on deck {rig.CrewOnDeck}/{rig.Crew.Count}",
        ];
        for (int i = 0; i < lines.Length; i++) TextRenderer.Draw(font, lines[i], 16, 16 + i * 26, 0.42f, i == 0 ? new Color(255, 220, 150) : Color.White);
    },
    title: "physics3d stress rig");

sealed partial class Rig
{
    /// <summary>Every POSITION of every primitive in a GLB (float VEC3 accessors; enough for the exported pieces).</summary>
    static Vector3[] GlbPositions(string path)
    {
        var b = File.ReadAllBytes(path);
        int jl = BitConverter.ToInt32(b, 12);
        var j = System.Text.Json.JsonDocument.Parse(new ReadOnlyMemory<byte>(b, 20, jl)).RootElement;
        int bin = 20 + jl + 8;
        var list = new List<Vector3>();
        foreach (var mesh in j.GetProperty("meshes").EnumerateArray())
            foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
            {
                var acc = j.GetProperty("accessors")[prim.GetProperty("attributes").GetProperty("POSITION").GetInt32()];
                var bv = j.GetProperty("bufferViews")[acc.GetProperty("bufferView").GetInt32()];
                int off = bin + (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
                int stride = bv.TryGetProperty("byteStride", out var st) ? st.GetInt32() : 12, count = acc.GetProperty("count").GetInt32();
                for (int i = 0; i < count; i++) list.Add(new Vector3(BitConverter.ToSingle(b, off + i * stride), BitConverter.ToSingle(b, off + i * stride + 4), BitConverter.ToSingle(b, off + i * stride + 8)));
            }
        return list.ToArray();
    }

    public PhysicsWorld3D World = null!;
    const int Chunk = 64, Samples = 65, Ring = 2;    // 5 × 5 chunks around the focus (320 m)
    public readonly List<PhysicsCharacter> Walkers = new(), Crew = new();
    readonly List<(BodyHandle B, SimObject? O, PhysicsShape S)> _debris = new();
    readonly List<(PhysicsCharacter C, SimObject? O)> _shown = new();
    readonly Dictionary<(int, int), (HeightfieldHandle H, SimObject? O)> _chunks = new();
    readonly ConcurrentQueue<((int, int) Key, HeightfieldData Data)> _ready = new();
    readonly HashSet<(int, int)> _pending = new();
    readonly Random _rng = new(11);
    BodyHandle _ship; float _deckY;
    readonly List<(SimObject O, Vector3 Local)> _shipParts = new();
    static readonly Quaternion YtoX = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
    Vector3[] _wish = [];
    World? _w; string _ground = "", _post = "", _rock = "", _wood = "", _crate = "", _body = "", _crewM = "", _water = "";
    public int Edits; public float ShipSpeed; public int CrewOnDeck; public bool Karve;
    public Vector3 ShipFocus => World.GetPosition(_ship) + new Vector3(0, 1.2f, 0);
    Vector2 _focus; long _frame;

    static float Height(float x, float z)
    {
        float h = 3 + MathF.Sin(x * 0.045f) * 2.2f + MathF.Cos(z * 0.038f) * 1.8f + MathF.Sin((x + z) * 0.11f) * 0.4f;
        float bay = MathF.Sqrt((x - 70) * (x - 70) + (z - 10) * (z - 10));      // a sea bay to the east
        return h - 9 * Math.Clamp(1 - (bay - 25) / 30, 0, 1);
    }

    public void Build(World? w)
    {
        _w = w;
        World = new PhysicsWorld3D(new Physics3DSettings(), "stress");
        World.Water = new Waves();
        if (w != null)
        {
            _ground = Materials.Standard("p3.ground", new Color(96, 112, 78)); _post = Materials.Standard("p3.post", new Color(120, 96, 70));
            _rock = Materials.Standard("p3.rock", new Color(132, 130, 124)); _wood = Materials.Standard("p3.wood", new Color(150, 110, 70));
            _crate = Materials.Standard("p3.crate", new Color(186, 150, 96)); _body = Materials.Standard("p3.char", new Color(176, 70, 60));
            _crewM = Materials.Standard("p3.crew", new Color(70, 110, 190)); _water = Materials.Standard("p3.water", new Color(40, 90, 130));
            w.Add(Primitives.Plane(200)).At(80, -0.05f, 10).Material(_water);   // the sea's mean level (the waves are physics-side)
        }
        // terrain chunks around the start focus (synchronously the first time)
        _focus = new Vector2(0, 0);
        for (int cz = -Ring; cz <= Ring; cz++) for (int cx = -Ring; cx <= Ring; cx++) AddChunk((cx, cz), Prepare(cx, cz));
        // 2,000 statics on land
        var post = PhysicsShape.Cylinder(1.2f, 0.22f); var rock = PhysicsShape.Box(new Vector3(0.7f, 0.5f, 0.6f));
        int placed = 0;
        while (placed < 2000)
        {
            float x = _rng.NextSingle() * 150 - 75, z = _rng.NextSingle() * 150 - 75;
            float y = Height(x, z); if (y < 0.5f) continue;
            bool isPost = placed % 2 == 0;
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _rng.NextSingle() * 6);
            World.CreateBody(RigidBodyDesc.Static(isPost ? post : rock, new Vector3(x, y + (isPost ? 1.1f : 0.35f), z), q));
            if (w != null)
            {
                var h = isPost ? w.Add(Primitives.Cylinder()).Scale(0.44f, 2.4f, 0.44f).Material(_post) : w.Add(Primitives.Cube()).Scale(1.4f, 1f, 1.2f).Material(_rock);
                h.At(x, y + (isPost ? 1.1f : 0.35f), z); h.Object.Transform.UseOrientation = true; h.Object.Transform.Orientation = q;
            }
            placed++;
        }
        // 300 debris
        var shapes = new[] { PhysicsShape.Box(new Vector3(0.3f, 0.2f, 0.45f)), PhysicsShape.Sphere(0.25f), PhysicsShape.CapsuleBetween(new(-0.5f, 0, 0), new(0.5f, 0, 0), 0.15f) };
        for (int i = 0; i < 300; i++)
        {
            var s = shapes[i % 3];
            var b = World.CreateBody(RigidBodyDesc.Dynamic(s, DebrisSpawn(), mass: 6 + i % 9) with { ReportContacts = i % 5 == 0 });
            SimObject? o = null;
            if (w != null)
            {
                var h = i % 3 == 0 ? w.Add(Primitives.Cube()).Scale(0.6f, 0.4f, 0.9f) : i % 3 == 1 ? w.Add(Primitives.Sphere()).Scale(0.5f) : w.Add(Primitives.Capsule(0.15f, 1.0f));
                h.Material(_crate); o = h.Object; o.Transform.UseOrientation = true;
            }
            _debris.Add((b, o, s));
        }
        // the ship in the bay + crew: the exported karve when it is on disk
        string dir = Environment.GetEnvironmentVariable("BDV_WYRDMARK_ASSETS") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop/Work/bdv-architect/wyrdmark/port-assets");
        var karve = Directory.Exists(Path.Combine(dir, "glb/pieces")) ? Directory.GetFiles(Path.Combine(dir, "glb/pieces"), "karve.*.glb").FirstOrDefault() : null;
        if (karve != null)
        {
            var hull = OpenHull.FromMesh(GlbPositions(karve), new OpenHullOptions { DeckY = 0.5f, MaxHullY = 2.6f, Sections = 12, Mass = 1800, Draft = 0.42f, FullDepth = 0.85f });
            _deckY = 0.5f; Karve = true;
            _ship = World.CreateBody(RigidBodyDesc.Dynamic(hull.Shape, new Vector3(70, -0.3f, 10), mass: 1800) with { AllowSleep = false, AngularDamping = 0.55f, LinearDamping = 0.02f });
            World.SetBuoyancy(_ship, hull.Buoyancy(damping: 2.4f, drag: 0.06f, lateral: 1.6f, fullDepth: 0.85f));
            if (w != null) { var k = w.Load(karve); k.Object.Transform.UseOrientation = true; _shipParts.Add((k.Object, Vector3.Zero)); }
        }
        else _ship = Ship(World, new Vector3(70, 0.6f, 10), out _deckY);
        if (w != null && !Karve)
        {
            void Part(Vector3 c, Vector3 size) { var p = w.Add(Primitives.Cube()).Scale(size.X, size.Y, size.Z).Material(_wood); p.Object.Transform.UseOrientation = true; _shipParts.Add((p.Object, c)); }
            Part(new(0, _deckY - 0.12f, 0), new(2.8f, 0.24f, 9)); Part(new(1.5f, _deckY + 0.3f, 0), new(0.24f, 1, 9)); Part(new(-1.5f, _deckY + 0.3f, 0), new(0.24f, 1, 9));
            Part(new(0, _deckY + 0.3f, 4.6f), new(3, 1, 0.24f)); Part(new(0, _deckY + 0.3f, -4.6f), new(3, 1, 0.24f)); Part(new(0, -0.2f, 0), new(0.6f, 0.6f, 8.4f));
            Part(new(0, _deckY + 2.5f, 0.5f), new(0.25f, 5, 0.25f));
        }
        for (int i = 0; i < 120; i++) World.Step(1 / 60f);   // let the ship settle
        var desc = new CharacterDesc();
        var sp = World.GetPosition(_ship); var sq = World.GetRotation(_ship);
        int crewN = Karve ? 8 : 12;
        for (int i = 0; i < crewN; i++)
        {
            var lp = Karve ? new Vector3((i % 2) * 0.9f - 0.45f, _deckY + 0.05f, (i / 2) * 1.3f - 2.4f) : new Vector3((i % 3) * 0.8f - 0.8f, _deckY + 0.05f, (i / 3) * 1.8f - 2.7f);
            var c = World.CreateCharacter(desc, sp + Vector3.Transform(lp, sq)); Crew.Add(c); Show(c, _crewM);
        }
        int walkers = 200 - crewN;
        _wish = new Vector3[walkers];
        for (int i = 0; i < walkers; i++)
        {
            float x, z; do { x = _rng.NextSingle() * 100 - 50; z = _rng.NextSingle() * 100 - 50; } while (Height(x, z) < 1);
            var c = World.CreateCharacter(desc, new Vector3(x, Height(x, z) + 0.1f, z)); Walkers.Add(c); Show(c, _body);
            float a = _rng.NextSingle() * MathF.Tau; _wish[i] = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * (1.5f + _rng.NextSingle() * 3);
        }
    }

    void Show(PhysicsCharacter c, string mat)
    {
        SimObject? o = null;
        if (_w != null) o = _w.Add(Primitives.Capsule(0.4f, 1.0f)).Material(mat).Object;
        _shown.Add((c, o));
    }

    Vector3 DebrisSpawn() { float x = _rng.NextSingle() * 40 - 30, z = _rng.NextSingle() * 40 - 25; return new Vector3(x, Height(x, z) + 4 + _rng.NextSingle() * 10, z); }

    static HeightfieldData Prepare(int cx, int cz)
    {
        var h = new float[Samples * Samples];
        for (int z = 0; z < Samples; z++) for (int x = 0; x < Samples; x++) h[z * Samples + x] = Height(cx * Chunk + x, cz * Chunk + z);
        return HeightfieldData.Prepare(new Vector2(cx * Chunk, cz * Chunk), 1, Samples, h);
    }

    void AddChunk((int, int) key, HeightfieldData data)
    {
        var hf = World.AddHeightfield(data);
        _chunks[key] = (hf, MeshChunk(data));
    }

    SimObject? MeshChunk(HeightfieldData d)
    {
        if (_w == null) return null;
        int n = d.Samples, step = 2;
        var g = new Geometry();
        int m = (n - 1) / step + 1;
        for (int z = 0; z < n; z += step) for (int x = 0; x < n; x += step)
            g.AddVertex(new Vector3(d.Origin.X + x, d.Heights[z * n + x], d.Origin.Y + z), Vector3.UnitY, new Vector2(x / (float)n, z / (float)n));
        for (int z = 0; z < m - 1; z++) for (int x = 0; x < m - 1; x++) { int a = z * m + x; g.AddTriangle(a, a + m, a + m + 1); g.AddTriangle(a, a + m + 1, a + 1); }
        g.ComputeNormals();
        return _w.Add(g).Material(_ground).Object;
    }

    void Stream()
    {
        // the focus circles the land (≈ 4 m/s): chunks prepare on workers ahead of it, leave behind it
        float t = _frame / 60f;
        _focus = new Vector2(MathF.Cos(t * 0.05f) * 40, MathF.Sin(t * 0.05f) * 40);
        int fx = (int)MathF.Floor(_focus.X / Chunk), fz = (int)MathF.Floor(_focus.Y / Chunk);
        for (int cz = fz - Ring; cz <= fz + Ring; cz++) for (int cx = fx - Ring; cx <= fx + Ring; cx++)
        {
            var key = (cx, cz);
            if (_chunks.ContainsKey(key) || !_pending.Add(key)) continue;
            int x = cx, z = cz;
            ThreadPool.UnsafeQueueUserWorkItem(_ => _ready.Enqueue(((x, z), Prepare(x, z))), null);
        }
        while (_ready.TryDequeue(out var r)) { _pending.Remove(r.Key); if (!_chunks.ContainsKey(r.Key)) AddChunk(r.Key, r.Data); }
        List<(int, int)>? gone = null;
        foreach (var (k, v) in _chunks) if (Math.Abs(k.Item1 - fx) > Ring + 1 || Math.Abs(k.Item2 - fz) > Ring + 1) (gone ??= new()).Add(k);
        if (gone != null) foreach (var k in gone) { var v = _chunks[k]; World.RemoveHeightfield(v.H); if (v.O != null) _w!.Scene.RemoveObject(v.O); _chunks.Remove(k); }
    }

    void Dig()
    {
        // a 6 m crater 1.5 m deep at a random point near the debris field, in place
        float x = _rng.NextSingle() * 40 - 30, z = _rng.NextSingle() * 40 - 25;
        var key = ((int)MathF.Floor(x / Chunk), (int)MathF.Floor(z / Chunk));
        if (!_chunks.TryGetValue(key, out var ch)) return;
        var d = World.GetHeightfield(ch.H)!;
        int ix = (int)(x - d.Origin.X), iz = (int)(z - d.Origin.Y), r = 3;
        int x0 = Math.Max(0, ix - r), z0 = Math.Max(0, iz - r), x1 = Math.Min(Samples - 1, ix + r), z1 = Math.Min(Samples - 1, iz + r);
        int ww = x1 - x0 + 1, dd = z1 - z0 + 1;
        var hs = new float[ww * dd];
        for (int zz = 0; zz < dd; zz++) for (int xx = 0; xx < ww; xx++)
        {
            float dx = x0 + xx - ix, dz = z0 + zz - iz, f = Math.Clamp(1 - MathF.Sqrt(dx * dx + dz * dz) / r, 0, 1);
            hs[zz * ww + xx] = d.Heights[(z0 + zz) * Samples + x0 + xx] - 1.5f * f * f;
        }
        World.EditHeightfield(ch.H, x0, z0, ww, dd, hs);
        Edits++;
        if (ch.O != null) { _w!.Scene.RemoveObject(ch.O); _chunks[key] = (ch.H, MeshChunk(d)); }
    }

    void Drive()
    {
        for (int i = 0; i < Walkers.Count; i++)
        {
            var c = Walkers[i];
            if ((_frame + i * 13) % 240 == 0) { float a = _rng.NextSingle() * MathF.Tau; _wish[i] = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * (1.5f + _rng.NextSingle() * 3); }
            var p = c.Position;
            if (p.X * p.X + p.Z * p.Z > 55 * 55 || Height(p.X, p.Z) < 0.8f) _wish[i] = Vector3.Normalize(new Vector3(-p.X, 0, -p.Z)) * 3;
            c.Move(_wish[i], (_frame + i * 31) % 300 == 0 ? 5 : 0);
        }
        var q = World.GetRotation(_ship);
        var fwd = Vector3.Transform(Vector3.UnitZ, q);
        World.AddForce(_ship, fwd with { Y = 0 } * (Karve ? 700 : 7000));
        World.AddTorque(_ship, new Vector3(0, Karve ? 900 : 2600, 0));
        for (int i = 0; i < Crew.Count; i++)
        {
            // pace the deck: forward and back along the ship, relative to it
            float s = MathF.Sin(_frame / 60f * 0.6f + i) * (Karve ? 0.5f : 0.8f);
            Crew[i].Move(Vector3.Transform(new Vector3(0, 0, s), q) with { Y = 0 });
        }
        foreach (var (b, _, _) in _debris)
            if (World.GetPosition(b).Y < -25) World.SetPose(b, DebrisSpawn(), Quaternion.Identity);
    }

    public void Frame(World w, float dt)
    {
        _frame++;
        Stream();
        if (_frame % 60 == 0) Dig();
        Drive();
        World.Advance(dt);
        float a = World.Alpha;
        for (int i = 0; i < _debris.Count; i++)
        {
            var (b, o, _) = _debris[i]; if (o == null) continue;
            World.GetInterpolatedPose(b, out var p, out var q); o.Transform.Position = p; o.Transform.Orientation = i % 3 == 2 ? q * YtoX : q;
        }
        foreach (var (c, o) in _shown) if (o != null) o.Transform.Position = c.InterpolatedPosition(a) + new Vector3(0, 0.9f, 0);
        if (_shipParts.Count > 0)
        {
            World.GetInterpolatedPose(_ship, out var sp, out var sq);
            foreach (var (o, local) in _shipParts) { o.Transform.Position = sp + Vector3.Transform(local, sq); o.Transform.Orientation = sq; }
        }
        Measure();
    }

    void Measure()
    {
        ShipSpeed = World.GetLinearVelocity(_ship).Length();
        int on = 0;
        var sp = World.GetPosition(_ship); var inv = Quaternion.Conjugate(World.GetRotation(_ship));
        foreach (var c in Crew) { var lp = Vector3.Transform(c.Position - sp, inv); if (lp.Y > _deckY - 0.3f && MathF.Abs(lp.X) < 1.7f && MathF.Abs(lp.Z) < (Karve ? 5.9f : 4.7f)) on++; }
        CrewOnDeck = on;
    }

    public void Bench(int frames)
    {
        var step = new double[frames]; var chars = new double[frames]; var solver = new double[frames]; var frame = new double[frames];
        for (int i = 0; i < 120; i++) { _frame++; Stream(); Drive(); World.Step(1 / 60f); }
        long a0 = GC.GetTotalAllocatedBytes(true);
        for (int i = 0; i < frames; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            _frame++;
            Stream();
            if (_frame % 60 == 0) Dig();
            Drive();
            World.Step(1 / 60f);
            Measure();
            frame[i] = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            step[i] = World.Stats.StepMs; chars[i] = World.Stats.CharactersMs; solver[i] = World.Stats.SolverMs;
        }
        long a1 = GC.GetTotalAllocatedBytes(true);
        double Med(double[] v) { var c = (double[])v.Clone(); Array.Sort(c); return c[c.Length / 2]; }
        double P90(double[] v) { var c = (double[])v.Clone(); Array.Sort(c); return c[c.Length * 9 / 10]; }
        double Max(double[] v) => v.Max();
        var s = World.Stats;
        Console.WriteLine($"STRESS frames={frames} bodies={s.Bodies} characters={s.Characters} chunks={s.Heightfields} edits={Edits} statics={s.StaticBodies}");
        Console.WriteLine($"STRESS step_med={Med(step):F3} step_p90={P90(step):F3} step_max={Max(step):F3} chars_med={Med(chars):F3} chars_us_each={Med(chars) * 1000 / s.Characters:F1} jolt_med={Med(solver):F3} frame_med={Med(frame):F3} frame_max={Max(frame):F3}");
        Console.WriteLine($"STRESS ship_speed={ShipSpeed:F2} crew_on_deck={CrewOnDeck}/{Crew.Count} awake={World.ActiveBodyCount} alloc_per_frame={(a1 - a0) / (double)frames:F0} threads={s.ThreadCount + 1}");
    }

    static BodyHandle Ship(PhysicsWorld3D w, Vector3 at, out float deckY)
    {
        deckY = 0.35f;
        var cb = PhysicsShape.Compound();
        cb.Box(new Vector3(1.4f, 0.12f, 4.5f), new Vector3(0, deckY - 0.12f, 0), Quaternion.Identity, 400);
        cb.Box(new Vector3(0.12f, 0.5f, 4.5f), new Vector3(1.5f, deckY + 0.3f, 0), Quaternion.Identity, 400);
        cb.Box(new Vector3(0.12f, 0.5f, 4.5f), new Vector3(-1.5f, deckY + 0.3f, 0), Quaternion.Identity, 400);
        cb.Box(new Vector3(1.5f, 0.5f, 0.12f), new Vector3(0, deckY + 0.3f, 4.6f), Quaternion.Identity, 400);
        cb.Box(new Vector3(1.5f, 0.5f, 0.12f), new Vector3(0, deckY + 0.3f, -4.6f), Quaternion.Identity, 400);
        cb.Box(new Vector3(0.3f, 0.3f, 4.2f), new Vector3(0, -0.2f, 0), Quaternion.Identity, 2000);
        cb.Box(new Vector3(0.12f, 2.5f, 0.12f), new Vector3(0, deckY + 2.5f, 0.5f), Quaternion.Identity, 300);
        var shape = PhysicsShape.WithCenterOfMass(cb.Build(), new Vector3(0, -0.4f, 0));
        var ship = w.CreateBody(RigidBodyDesc.Dynamic(shape, at, mass: 3000) with { AllowSleep = false, AngularDamping = 0.8f, LinearDamping = 0.1f });
        var pts = new List<Vector3>();
        for (int i = 0; i < 6; i++) { float z = -4 + i * 1.6f; pts.Add(new(1.3f, -0.3f, z)); pts.Add(new(-1.3f, -0.3f, z)); }
        w.SetBuoyancy(ship, BuoyancyDesc.Hull(pts.ToArray(), volume: 12, fullDepth: 0.8f, damping: 2.4f, drag: 0.15f, lateral: 0.8f));
        return ship;
    }
}

/// <summary>Travelling waves for the rig (the ocean package's CPU wave query plugs in here in the port), thread-safe.</summary>
sealed class Waves : IWaterSurface
{
    public bool Sample(Vector3 p, double t, out WaterSample s)
    {
        const float amp = 0.45f, len = 16, speed = 1.2f;
        float k = 2 * MathF.PI / len, ph = k * (p.X * 0.6f + p.Z * 0.8f) - (float)t * speed * k * 2;
        float k2 = k * 1.7f, ph2 = k2 * (p.X * -0.8f + p.Z * 0.6f) - (float)t * speed * k2 * 1.6f;
        float h = amp * MathF.Sin(ph) + amp * 0.4f * MathF.Sin(ph2);
        float dx = amp * k * 0.6f * MathF.Cos(ph) - amp * 0.4f * k2 * 0.8f * MathF.Cos(ph2), dz = amp * k * 0.8f * MathF.Cos(ph) + amp * 0.4f * k2 * 0.6f * MathF.Cos(ph2);
        s = new WaterSample { Height = h, Normal = Vector3.Normalize(new Vector3(-dx, 1, -dz)), Velocity = new Vector3(0, -amp * speed * k * 2 * MathF.Cos(ph), 0) };
        return true;
    }
}

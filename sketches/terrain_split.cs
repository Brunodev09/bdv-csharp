#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-terrain] Cell split test (tools/check_terrain.cs, part "split"): on a deliberately non-planar field, at thousands
// of random points, the drawn surface (the GPU terrain's exact CPU mirror: its resident tiles + the triangles its grid mesh
// really has), the CPU query (TerrainData.HeightAt), a downward Jolt ray and a CharacterVirtual standing there must agree —
// for the split under test, and disagree by centimetres with the other one (proof the field tests something).
//   dotnet run -c Release sketches/terrain_split.cs -- --split anti|diag --shot out.png
using BdvEngine;
using BdvEngine.Physics3D;
using System.Numerics;

var split = Arg("--split", "anti") == "diag" ? CellSplit.Diagonal : CellSplit.AntiDiagonal;
var other = split == CellSplit.Diagonal ? CellSplit.AntiDiagonal : CellSplit.Diagonal;
int nPoints = int.Parse(Arg("--points", "4000"));
var gen = new Bumps();

Sketch.Run(title: "terrain split", setup: w =>
{
    w.Camera.Perspective(60, 0.3f, 4000f);
    w.Camera.Position = new Vector3(0, gen.Height(0, 0) + 3, 0); w.Camera.Target = new Vector3(30, gen.Height(30, 30), 30);   // every point within level 0
    var data = new TerrainData(gen) { Split = split };
    var odata = new TerrainData(gen) { Split = other };
    var terrain = new TerrainComponent(data) { Camera = w.Camera, DebugView = 1 };
    var node = new SimObject(w.NextId(), "terrain"); node.AddComponent(terrain); w.Add(node);
    terrain.Warm(w.Camera);
    void Say(string name, bool ok, string detail) => Console.WriteLine($"[split] {(ok ? "PASS" : "FAIL")} {name} ({split}): {detail}");
    Console.WriteLine($"[split] info grid mesh split read back from its index buffer: {terrain.GridSplit}");
    Say("the drawn grid mesh has the terrain's split", terrain.GridSplit == split, $"index buffer {terrain.GridSplit}");

    var rng = new SeededRng(split == CellSplit.Diagonal ? 11 : 12);
    var px = new float[nPoints]; var pz = new float[nPoints];
    for (int i = 0; i < nPoints; i++) { px[i] = (float)(rng.Next() * 120 - 60); pz[i] = (float)(rng.Next() * 120 - 60); }

    // 1. the drawn surface (level 0 within 60 m of the eye: 1 m triangles) == the CPU query
    float dDrawn = 0, dOther = 0; int lvl0 = 0;
    for (int i = 0; i < nPoints; i++)
    {
        float q = data.HeightAt(px[i], pz[i]);
        dDrawn = MathF.Max(dDrawn, MathF.Abs(terrain.DrawnHeightAt(px[i], pz[i]) - q));
        dOther = MathF.Max(dOther, MathF.Abs(odata.HeightAt(px[i], pz[i]) - q));
        lvl0++;
    }
    Console.WriteLine($"[split] info the other split differs from this one by up to {dOther * 100:F1} cm on this field");
    Say("drawn surface == CPU query", dDrawn <= 1e-4f && dOther > 0.05f, $"{lvl0} points, max |Δ| {dDrawn:E2} m (other split: {dOther * 100:F1} cm)");

    // 2.–3. Jolt on the terrain's physics chunks (33×33 heights at 1 m from TerrainData.Chunk, built with the terrain's split):
    // EXACT chunks (maxError ≤ 0: Jolt triangle mesh) must sit on the query to 1e-4 m; COMPRESSED chunks (Jolt heightfield,
    // 8 bits per sample at most) within their quantisation — both on THIS split (the other split is centimetres off)
    foreach (var (mode, maxErr) in new[] { ("exact", 0f), ("compressed", 0.002f) })
    {
        var world = new PhysicsWorld3D(new Physics3DSettings { TickRate = 60 });
        var tb = System.Diagnostics.Stopwatch.StartNew();
        var fields = new List<HeightfieldData>();
        for (int cz = -3; cz <= 2; cz++)
            for (int cx = -3; cx <= 2; cx++)
                fields.Add(HeightfieldData.Prepare(new Vector2(cx * 32, cz * 32), 1, TerrainData.ChunkVerts, data.Chunk(cx, cz).H, maxError: maxErr, split: data.HeightfieldSplit));
        double prepMs = tb.Elapsed.TotalMilliseconds / fields.Count;
        foreach (var f in fields) world.AddHeightfield(f);
        float tol = maxErr <= 0 ? 1e-4f : 0.012f;
        float dRay = 0, dRayOther = 0, dMirror = 0; int hits = 0;
        var tr = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < nPoints; i++)
        {
            float q = data.HeightAt(px[i], pz[i]);
            if (!world.Raycast(new Vector3(px[i], q + 5, pz[i]), -Vector3.UnitY, 20, out var hit)) continue;
            hits++;
            dRay = MathF.Max(dRay, MathF.Abs(hit.Point.Y - q));
            dRayOther = MathF.Max(dRayOther, MathF.Abs(hit.Point.Y - odata.HeightAt(px[i], pz[i])));
        }
        double rayUs = tr.Elapsed.TotalMilliseconds * 1000 / nPoints;
        // the field's own CPU mirror (HeightfieldData.HeightAt) == the terrain query, exactly
        foreach (var f in fields) for (int i = 0; i < 200; i++) { float x = f.Origin.X + (float)rng.Next() * 32, z = f.Origin.Y + (float)rng.Next() * 32; dMirror = MathF.Max(dMirror, MathF.Abs(f.HeightAt(x, z) - data.HeightAt(x, z))); }
        Say($"{mode} chunks, HeightfieldData.HeightAt == CPU query", dMirror == 0, $"max |Δ| {dMirror:E2} m");
        Say($"{mode} chunks, downward Jolt rays land on the CPU query", hits == nPoints && dRay <= tol && dRayOther > 0.05f,
            $"{hits}/{nPoints} hits, max |Δ| {dRay:E2} m (tolerance {tol:E0}; vs the other split: {dRayOther * 100:F1} cm); {rayUs:F2} µs per ray, chunk build {prepMs:F3} ms");
        int nChar = Math.Min(nPoints, int.Parse(Arg("--chars", "800")));
        var chars = new PhysicsCharacter[nChar];
        for (int i = 0; i < nChar; i++)
            chars[i] = world.CreateCharacter(new CharacterDesc { Radius = 0.3f, Height = 1.7f, MaxSlopeDegrees = 70 }, new Vector3(px[i], data.HeightAt(px[i], pz[i]) + 0.05f, pz[i]));
        var ts = System.Diagnostics.Stopwatch.StartNew();
        for (int s = 0; s < 30; s++) world.Step(1f / 60);
        double stepMs = ts.Elapsed.TotalMilliseconds / 30;
        float dChar = 0, dCharOther = 0; int grounded = 0;
        for (int i = 0; i < nChar; i++)
        {
            var g = chars[i].GroundPoint;
            if (!float.IsFinite(g.Y)) continue;
            grounded++;
            dChar = MathF.Max(dChar, MathF.Abs(g.Y - data.HeightAt(g.X, g.Z)));
            dCharOther = MathF.Max(dCharOther, MathF.Abs(g.Y - odata.HeightAt(g.X, g.Z)));
        }
        Say($"{mode} chunks, CharacterVirtual ground contacts lie on the CPU query", grounded >= nChar * 0.98 && dChar <= tol,
            $"{grounded}/{nChar} on the ground, max |Δ| {dChar:E2} m (vs the other split: {dCharOther * 100:F1} cm); {stepMs:F2} ms per step for {nChar} characters");
        world.Dispose();
    }
},
update: (w, dt) => { });

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }

/// <summary>A deliberately non-planar field: smooth hills plus a per-grid-point jitter (every cell is a twisted quad, so the
/// two splits differ by centimetres everywhere). Pure, thread-safe.</summary>
sealed class Bumps : ITerrainProvider
{
    public int MaskLayers => 0;
    public TerrainBounds Bounds => new(-1024, -1024, 1024, 1024, -40, 80);
    public float Height(double x, double z)
    {
        int ix = (int)Math.Floor(x), iz = (int)Math.Floor(z);
        uint hsh = (uint)(ix * 73856093) ^ (uint)(iz * 19349663); hsh ^= hsh >> 13; hsh *= 0x5bd1e995; hsh ^= hsh >> 15;
        float jitter = (hsh & 0xFFFF) / 65535f - 0.5f;
        return (float)(12 * Math.Sin(x * 0.031) * Math.Cos(z * 0.027) + 3 * Math.Sin(x * 0.17 + z * 0.11)) + 0.6f * jitter;
    }
    public void Sample(in TerrainGrid g, Span<float> heights, Span<byte> masks)
    {
        for (int j = 0; j < g.Nz; j++) for (int i = 0; i < g.Nx; i++) heights[j * g.Nx + i] = Height(g.X(i), g.Z(j));
    }
}

#:project GateKit/GateKit.csproj
#:project SdfModels/SdfModels.csproj
// SDF sculpting kit gate.
//
//   dotnet run tools/check_sdf.cs                    (GL renders; -- --webgpu for WebGPU; -c Release for release timings)
//
// In-process:
//   1. primitives against analytic distances; operators; the batched SIMD path == the scalar path, bit for bit
//   2. interval bounds (Range) contain every sampled value; Prune()d trees give bit-identical values in their box
//   3. conventions: Sdf.Euler == three.js Euler 'XYZ', FromTo == Quaternion.setFromUnitVectors, ValueNoise == krng.ts
//   4. the Crouching Shadow (malleus session/shadowmodel.ts, ported in tools/SdfModels): vertex / triangle counts and
//      bounds == the TS kit's (tools/baselines/sdf/shadow_r0095.json); every vertex, normal, colour and triangle against
//      the TS build at res 0.015 (shadow_r015_*.bin); culled == unculled bit for bit; deterministic (repeat, 1 thread)
//   5. speed: the full build at res 0.0095 vs the TS kit in V8 / Chrome (budget 2 s); memory allocated
//   6. async: BuildAsync returns at once and gives the same buffers; wrap / refine / clip / sweep / ribbon sanity
// Rendered (sketches/sdf_demo.cs): view-space normals and painted colours, head and body, vs three.js r186 rendering the
// TS kit's meshes (tools/baselines/sdf/ref_r0095_*.png, chrome_ref.mjs); a lit shot; the async build keeps frames coming.
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using BdvEngine;
using GateKit;
using SdfModels;

string baseDir = Path.Combine(Gate.Root, "tools", "baselines", "sdf");
var rng = new Random(1234);
Vector3 RndIn(Vector3 mn, Vector3 mx) => mn + (mx - mn) * new Vector3(rng.NextSingle(), rng.NextSingle(), rng.NextSingle());

// ── 1. primitives, operators, SIMD == scalar ──────────────────────────────────────────────────
{
    float maxErr = 0;
    for (int i = 0; i < 2000; i++)
    {
        var p = RndIn(new(-2), new(2));
        maxErr = MathF.Max(maxErr, MathF.Abs(Sdf.Sphere(new(0.1f, 0.2f, -0.3f), 0.7f).Distance(p) - (Vector3.Distance(p, new(0.1f, 0.2f, -0.3f)) - 0.7f)));
        // capsule = distance to the segment − r
        var a = new Vector3(-0.5f, 0.1f, 0.2f); var b = new Vector3(0.6f, -0.3f, 0.4f);
        float t = Math.Clamp(Vector3.Dot(p - a, b - a) / (b - a).LengthSquared(), 0, 1);
        maxErr = MathF.Max(maxErr, MathF.Abs(Sdf.Capsule(a, b, 0.25f).Distance(p) - (Vector3.Distance(p, a + (b - a) * t) - 0.25f)));
        // box (exact SDF)
        var q = Vector3.Abs(p - new Vector3(0.2f, 0, 0)) - new Vector3(0.5f, 0.3f, 0.4f);
        float bx = Vector3.Max(q, Vector3.Zero).Length() + MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0);
        maxErr = MathF.Max(maxErr, MathF.Abs(Sdf.Box(new(0.2f, 0, 0), new(0.5f, 0.3f, 0.4f)).Distance(p) - bx));
        // torus in XZ
        float tq = MathF.Sqrt(p.X * p.X + p.Z * p.Z) - 1;
        maxErr = MathF.Max(maxErr, MathF.Abs(Sdf.Torus(Vector3.Zero, 1, 0.25f).Distance(p) - (MathF.Sqrt(tq * tq + p.Y * p.Y) - 0.25f)));
        // plane
        maxErr = MathF.Max(maxErr, MathF.Abs(Sdf.Plane(new(0, 2, 0), 0.5f).Distance(p) - (p.Y - 0.5f)));
        // ellipsoid with equal radii == sphere
        maxErr = MathF.Max(maxErr, MathF.Abs(Sdf.Ellipsoid(Vector3.Zero, new(0.6f)).Distance(p) - (p.Length() - 0.6f)));
        // cylinder from a to b (radius 0.3): exact
        var ca = new Vector3(0, -0.5f, 0); var cb = new Vector3(0, 0.7f, 0);
        float rd = new Vector2(p.X, p.Z).Length() - 0.3f, hd = MathF.Abs(p.Y - 0.1f) - 0.6f;
        float cyl = MathF.Min(MathF.Max(rd, hd), 0) + new Vector2(MathF.Max(rd, 0), MathF.Max(hd, 0)).Length();
        maxErr = MathF.Max(maxErr, MathF.Abs(Sdf.Cylinder(ca, cb, 0.3f).Distance(p) - cyl));
    }
    Gate.Check("primitives = analytic distances", maxErr < 2e-5f, $"max |error| {maxErr:E2} over 2000 points × 7 shapes");

    var s1 = Sdf.Sphere(new(-0.3f, 0, 0), 0.4f); var s2 = Sdf.Sphere(new(0.3f, 0, 0), 0.4f);
    var pt = new Vector3(0.05f, 0.31f, 0.02f);
    Gate.Check("operators: | & - and complement",
        (s1 | s2).Distance(pt) == MathF.Min(s1.Distance(pt), s2.Distance(pt)) && (s1 & s2).Distance(pt) == MathF.Max(s1.Distance(pt), s2.Distance(pt))
        && (s1 - s2).Distance(pt) == MathF.Max(s1.Distance(pt), -s2.Distance(pt)) && (-s1).Distance(pt) == -s1.Distance(pt),
        "min / max / max(a, −b) / −a");
    float smooth = Sdf.SmoothUnion(0.2f, s1, s2).Distance(Vector3.Zero), hard = (s1 | s2).Distance(Vector3.Zero);
    Gate.Check("smooth union bulges the joint", smooth < hard - 0.04f, $"at the joint: smooth {smooth:F4} < hard {hard:F4} (k/4 = 0.05)");
}

Sdf[] Zoo()
{
    var rot = Sdf.Euler(25, -40, 70);
    return new[]
    {
        Sdf.Sphere(new(0.1f, 0.2f, 0.3f), 0.4f),
        Sdf.Ellipsoid(new(0.1f, -0.2f, 0), new(0.5f, 0.12f, 0.3f), rot),
        Sdf.Capsule(new(-0.4f, 0, 0), new(0.3f, 0.5f, -0.2f), 0.2f, 0.05f),
        Sdf.CapsuleXZ(new(0, -0.5f, 0), new(0.05f, 0.5f, 0.1f), 0.12f, 0.08f, 1.6f, 0.7f),
        Sdf.RoundBox(new(0, 0.1f, 0), new(0.4f, 0.2f, 0.3f), 0.05f, rot),
        Sdf.Torus(new(0, 0, 0.1f), 0.5f, 0.1f, rot),
        Sdf.Cylinder(new(-0.3f, -0.3f, 0), new(0.4f, 0.2f, 0.1f), 0.15f, 0.03f),
        Sdf.Plane(new(0.3f, 1, -0.2f), 0.1f),
        Sdf.SmoothUnion(0.08f, Sdf.Sphere(new(-0.3f, 0, 0), 0.3f), Sdf.Capsule(new(0, -0.4f, 0), new(0, 0.4f, 0.2f), 0.1f), Sdf.Box(new(0.4f, 0, 0), new(0.2f))),
        Sdf.Box(Vector3.Zero, new(0.4f)).SmoothSubtract(0.05f, Sdf.Sphere(new(0.3f, 0.3f, 0.3f), 0.3f), Sdf.Capsule(new(-1, 0, 0), new(1, 0, 0), 0.1f)),
        Sdf.Sphere(Vector3.Zero, 0.5f).SmoothIntersect(Sdf.Box(new(0.2f, 0, 0), new(0.4f)), 0.1f),
        Sdf.Capsule(new(0.2f, -0.3f, 0), new(0.5f, 0.3f, 0.1f), 0.08f).MirrorX(),
        Sdf.Sphere(Vector3.Zero, 0.45f).Noisy(0.03f, 8, seed: 5, octaves: 3),
        Sdf.Ellipsoid(Vector3.Zero, new(0.4f, 0.3f, 0.2f)).Offset(0.03f),
        Sdf.Torus(Vector3.Zero, 0.4f, 0.1f).Bounded(new(-0.55f, -0.15f, -0.55f), new(0.55f, 0.15f, 0.55f)),
        Sdf.Box(Vector3.Zero, new(0.3f, 0.1f, 0.2f)).Rotate(rot).Translate(0.1f, 0.2f, 0).Scale(1.3f),
        Sdf.Sphere(Vector3.Zero, 0.3f).Stretch(new(1.5f, 0.6f, 1), new(0.1f, 0, 0)),
        Sdf.Sphere(Vector3.Zero, 0.4f).Displace(0.02f, p => 0.02f * MathF.Sin(p.X * 40)),
        Sdf.Field(p => p.Length() - 0.35f),
        ShadowModel.Head().Translate(0, 0.3f, 0),
        ShadowModel.Body().Translate(0, -0.5f, -0.3f),
    };
}

// batched SIMD path == scalar path, bit for bit
{
    int mismatches = 0, total = 0;
    var pts = new Vector3[1003];
    foreach (var f in Zoo())
    {
        for (int i = 0; i < pts.Length; i++) pts[i] = RndIn(new(-1), new(1));
        var d = new float[pts.Length];
        f.Evaluate(pts, d);
        for (int i = 0; i < pts.Length; i++, total++) if (BitConverter.SingleToInt32Bits(d[i]) != BitConverter.SingleToInt32Bits(f.Distance(pts[i]))) mismatches++;
    }
    Gate.Check("SIMD batch == scalar, bit for bit", mismatches == 0, $"{mismatches} of {total} samples differ ({Vector<float>.Count} lanes)");
}

// ── 2. interval bounds and exact pruning ────────────────────────────────────────────────────
{
    int outside = 0, notExact = 0, samples = 0, boxes = 0; long nodesFull = 0, nodesPruned = 0;
    float worst = 0;
    foreach (var f in Zoo())
        for (int bi = 0; bi < 60; bi++)
        {
            float size = bi % 3 == 0 ? 0.6f : bi % 3 == 1 ? 0.12f : 0.025f;
            var c = RndIn(new(-0.8f), new(0.8f));
            var box = new SdfBox(c - RndIn(new(0.2f * size), new(size)), c + RndIn(new(0.2f * size), new(size)));
            var r = f.Range(box);
            var pr = f.Prune(box, out var r2);
            nodesFull += f.NodeCount; nodesPruned += pr.NodeCount; boxes++;
            for (int k = 0; k < 40; k++, samples++)
            {
                var p = k < 8 ? new Vector3((k & 1) != 0 ? box.Max.X : box.Min.X, (k & 2) != 0 ? box.Max.Y : box.Min.Y, (k & 4) != 0 ? box.Max.Z : box.Min.Z)
                              : RndIn(box.Min, box.Max);
                float v = f.Distance(p), vp = pr.Distance(p);
                float slack = 1e-5f * (1 + MathF.Abs(v));
                if (v < r.Lo - slack || v > r.Hi + slack || v < r2.Lo - slack || v > r2.Hi + slack)
                { outside++; worst = MathF.Max(worst, MathF.Max(r.Lo - v, v - r.Hi)); }
                if (BitConverter.SingleToInt32Bits(v) != BitConverter.SingleToInt32Bits(vp)) notExact++;
            }
        }
    Gate.Check("Range contains every sampled value", outside == 0, $"{outside} of {samples} samples outside their box's interval (worst by {worst:E2}); {boxes} boxes");
    Gate.Check("Prune is exact inside its box", notExact == 0, $"{notExact} of {samples} samples differ; nodes {nodesFull} → {nodesPruned} ({100.0 * nodesPruned / nodesFull:F0}%)");
}

// ── 3. conventions ───────────────────────────────────────────────────────────────────────────
{
    // three.js Matrix4.makeRotationFromEuler, order XYZ (column-major te[]): te[0]=c·e, te[4]=−c·f, te[8]=d, …
    float worst = 0;
    for (int i = 0; i < 50; i++)
    {
        float x = rng.NextSingle() * 360 - 180, y = rng.NextSingle() * 360 - 180, z = rng.NextSingle() * 360 - 180;
        const float D = MathF.PI / 180;
        float a = MathF.Cos(x * D), b = MathF.Sin(x * D), c = MathF.Cos(y * D), d = MathF.Sin(y * D), e = MathF.Cos(z * D), f = MathF.Sin(z * D);
        float ae = a * e, af = a * f, be = b * e, bf = b * f;
        // three's R (row r, column k): world = R · local
        float[,] R = { { c * e, -c * f, d }, { af + be * d, ae - bf * d, -b * c }, { bf - ae * d, be + af * d, a * c } };
        var q = Sdf.Euler(x, y, z);
        for (int k = 0; k < 3; k++)
        {
            var col = Vector3.Transform(k == 0 ? Vector3.UnitX : k == 1 ? Vector3.UnitY : Vector3.UnitZ, q);   // R · e_k
            worst = MathF.Max(worst, MathF.Max(MathF.Abs(col.X - R[0, k]), MathF.Max(MathF.Abs(col.Y - R[1, k]), MathF.Abs(col.Z - R[2, k]))));
        }
    }
    Gate.Check("Sdf.Euler == three.js Euler 'XYZ'", worst < 1e-5f, $"max element error {worst:E2} over 50 random triples");
    float ft = 0;
    for (int i = 0; i < 50; i++)
    {
        var u = Vector3.Normalize(RndIn(new(-1), new(1))); var v = Vector3.Normalize(RndIn(new(-1), new(1)));
        ft = MathF.Max(ft, Vector3.Distance(Vector3.Transform(u, Sdf.FromTo(u, v)), v));
    }
    ft = MathF.Max(ft, Vector3.Distance(Vector3.Transform(Vector3.UnitY, Sdf.FromTo(Vector3.UnitY, -Vector3.UnitY)), -Vector3.UnitY));
    Gate.Check("Sdf.FromTo maps from → to", ft < 1e-5f, $"max error {ft:E2} (incl. the antiparallel case)");
    // krng.ts values (node, V8): valueNoise3(x, y, z, seed), hash3(x, y, z, seed)
    (float x, float y, float z, int s, double v)[] vn =
    {
        (0.1f, 0.2f, 0.3f, 0, 0.17556255606065352), (1.5f, -2.25f, 3.75f, 3, 0.4172581708405687), (-7.3f, 4.1f, 0.05f, 11, 0.72007092534813),
        (18.4f, -0.6f, 22.9f, 23, 0.4032187526738843), (-0.001f, -0.002f, -0.003f, 7, 0.8771719417926265), (123.456f, -78.9f, 0.5f, 13, 0.5002598200920494),
    };
    double nerr = vn.Max(t => Math.Abs(ValueNoise.Sample(t.x, t.y, t.z, t.s) - t.v));
    (int x, int y, int z, int s, double v)[] hv = { (0, 0, 0, 0, 0), (1, 2, 3, 4, 0.16966406744904816), (-5, 7, -9, 11, 0.9804612894076854), (1000, -1000, 77, 3, 0.6175740270409733) };
    double herr = hv.Max(t => Math.Abs(ValueNoise.Hash(t.x, t.y, t.z, t.s) - t.v));
    Gate.Check("ValueNoise == krng.ts valueNoise3 / hash3", nerr < 2e-5 && herr < 1e-7, $"noise max error {nerr:E2} (float vs double), hash {herr:E2}");
}

// ── 4. the Crouching Shadow vs the TS kit ───────────────────────────────────────────────────
{
    var refJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(baseDir, "shadow_r0095.json"))).RootElement;
    var (body, head, teeth) = ShadowModel.Parts(0.0095f);
    foreach (var (name, verts, tris, mn, mx) in new[]
    {
        ("body", body.VertexCount, body.TriangleCount, body.Bounds.Min, body.Bounds.Max),
        ("head", head.VertexCount, head.TriangleCount, head.Bounds.Min, head.Bounds.Max),
        ("teeth", teeth.VertexCount, teeth.TriangleCount, teeth.GetBounds().Min, teeth.GetBounds().Max),
    })
    {
        var r = refJson.GetProperty(name);
        int rv = r.GetProperty("verts").GetInt32(), rt = r.GetProperty("tris").GetInt32();
        var rmn = V3(r.GetProperty("min")); var rmx = V3(r.GetProperty("max"));
        float bd = MathF.Max(MaxC(Vector3.Abs(mn - rmn)), MaxC(Vector3.Abs(mx - rmx)));
        Gate.Check($"shadow {name}: counts == TS kit", verts == rv && tris == rt, $"{verts} v / {tris} t (TS {rv} / {rt})");
        Gate.Check($"shadow {name}: bounds == TS kit", bd < 2e-5f, $"max corner Δ {bd:E2} m");
    }

    // vertex-level against the TS build at res 0.015 (stored dump): same cell → same vertex
    var (b15, h15, _) = ShadowModel.Parts(0.015f, o => { o.ShortDiagonal = false; o.FlipV = false; });
    CompareTs("body", b15, Path.Combine(baseDir, "shadow_r015_body.bin"), ShadowModel.BodyMin, 0.015f);
    CompareTs("head", h15, Path.Combine(baseDir, "shadow_r015_head.bin"), ShadowModel.HeadMin, 0.015f * 0.4f);

    // culling + pruning are exact; the build is deterministic
    var (bu, hu, _) = ShadowModel.Parts(0.015f, o => { o.ShortDiagonal = false; o.FlipV = false; o.Culling = false; });
    Gate.Check("culled build == unculled build (bit for bit)", Same(b15, bu) && Same(h15, hu),
        $"body {b15.Stats.DenseBlocks}/{b15.Stats.Blocks} blocks evaluated, head {h15.Stats.DenseBlocks}/{h15.Stats.Blocks}");
    var (b1, h1, _) = ShadowModel.Parts(0.0095f, o => o.MaxThreads = 1);
    var (b2, h2, _) = ShadowModel.Parts(0.0095f);
    Gate.Check("deterministic (repeat, 1 thread vs all)", Same(body, b1) && Same(body, b2) && Same(head, h1) && Same(head, h2),
        $"hash body {Hash(body):X16} head {Hash(head):X16}");
}

// ── 5. speed and memory vs the TS kit ───────────────────────────────────────────────────────
{
    var ts = JsonDocument.Parse(File.ReadAllText(Path.Combine(baseDir, "shadow_r0095.json"))).RootElement;
    var tsTimes = ts.GetProperty("times").EnumerateArray().Select(e => e.GetDouble()).ToArray();
    string chromeFile = Path.Combine(baseDir, "chrome_time_0.0095.json");
    string chrome = "";
    if (File.Exists(chromeFile))
    {
        var c = JsonDocument.Parse(File.ReadAllText(chromeFile)).RootElement;
        var w = c.GetProperty("worker").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        chrome = $", Chrome worker {w.Min():F0}–{w.Max():F0} ms";
    }
    var times = new List<double>(); long alloc = 0;
    for (int i = 0; i < 4; i++)
    {
        long a0 = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        var (b, h, t) = ShadowModel.Parts(0.0095f);
        times.Add(sw.Elapsed.TotalMilliseconds);
        alloc = GC.GetTotalAllocatedBytes(true) - a0;
    }
    times.RemoveAt(0);   // first run warms the JIT
#if DEBUG
    string cfg = "Debug";
#else
    string cfg = "Release";
#endif
    Gate.Check("shadow build < 2 s (TS kit: seconds)", times.Max() < 2000,
        $"{cfg}: {times.Min():F0}–{times.Max():F0} ms on {Environment.ProcessorCount} cores vs TS in V8 {tsTimes.Min():F0}–{tsTimes.Max():F0} ms{chrome} " +
        $"({tsTimes.Min() / times.Min():F0}× faster); allocated {alloc / 1048576.0:F1} MB (V8 heap after build {ts.GetProperty("heapMB").GetDouble():F0} MB)");
    Gate.Info($"SDFTIME {cfg} min={times.Min():F1} max={times.Max():F1} ts_min={tsTimes.Min():F0} alloc_mb={alloc / 1048576.0:F1}");
}

// ── 6. async + the other tools ──────────────────────────────────────────────────────────────
{
    var sw = Stopwatch.StartNew();
    var task = SdfMesher.BuildAsync(ShadowModel.Body(), ShadowModel.BodyMin, ShadowModel.BodyMax, 0.015f, ShadowModel.BodyOptions());
    double callMs = sw.Elapsed.TotalMilliseconds;
    var asyncRes = task.Result;
    var syncRes = SdfMesher.Build(ShadowModel.Body(), ShadowModel.BodyMin, ShadowModel.BodyMax, 0.015f, ShadowModel.BodyOptions());
    Gate.Check("BuildAsync returns at once, same buffers", callMs < 50 && Same(asyncRes, syncRes), $"call {callMs:F2} ms, build {sw.Elapsed.TotalMilliseconds:F0} ms");

    var headF = ShadowModel.Head();
    var wrapped = SdfWrap.Wrap(Sdf.Sphere(Vector3.Zero, 0.2f).Noisy(0.01f, 10), new SdfWrapOptions { A = Vector3.Zero, B = Vector3.Zero, Segments = 32, CapA = 12, CapB = 12, MaxR = 0.5f });
    float wr = wrapped.Positions.Max(p => MathF.Abs(p.Length() - 0.2f));
    Gate.Check("wrap: a closed skin on the surface", wrapped.TriangleCount == 32 * (2 + 2 * 24) && wr < 0.0105f && Volume(wrapped) > 0,
        $"{wrapped.VertexCount} v {wrapped.TriangleCount} t, |r − 0.2| ≤ {wr:F4}, volume {Volume(wrapped):F5} (sphere {4 / 3f * MathF.PI * 0.008f:F5})");
    var refined = SdfWrap.Refine(wrapped, Sdf.Sphere(Vector3.Zero, 0.2f).Noisy(0.01f, 10), p => p.Y > 0.1f);
    Gate.Check("refine: splits the region 1→4", refined.TriangleCount > wrapped.TriangleCount && refined.Positions.All(p => float.IsFinite(p.X)),
        $"{wrapped.TriangleCount} → {refined.TriangleCount} t");
    var clipped = Geometry.Sphere(1, 32, 16).ClipByField(p => p.Y - 0.3f);
    Gate.Check("clip by field: smooth cut on the zero line", clipped.Positions.Min(p => p.Y) > 0.3f - 1e-5f && clipped.Positions.Count(p => MathF.Abs(p.Y - 0.3f) < 1e-5f) >= 32,
        $"{clipped.TriangleCount} t, min y {clipped.Positions.Min(p => p.Y):F5}");
    var sweep = Geometry.Sweep(new[] { new Vector3(0, 0, 0), new Vector3(0.1f, 0.3f, 0), new Vector3(0, 0.6f, 0.1f), new Vector3(-0.1f, 0.9f, 0) },
        new SweepOptions { Radius = t => new Vector2(0.05f * (1 - t) + 0.01f, 0.03f), CapStart = true, CapEnd = true, Twist = t => t });
    Gate.Check("sweep (kit tube): closed, outward", Volume(sweep) > 0 && Open(sweep) == 0, $"{sweep.VertexCount} v {sweep.TriangleCount} t, volume {Volume(sweep):E3}, open edges {Open(sweep)}");
    var rib = Geometry.Ribbon(new[] { new Vector3(0, 0, 0), new Vector3(0.2f, 0.1f, 0), new Vector3(0.4f, 0, 0.1f) }, t => 0.05f);
    Gate.Check("ribbon: two-sided strip", rib.TriangleCount == 2 * 2 * 9 * 2, $"{rib.TriangleCount} t");
    var ao = Geometry.Sphere(0.2f, 32, 16).Translate(0, 0.2f, 0).BakeAO(Sdf.Union(Sdf.Sphere(new(0, 0.2f, 0), 0.2f), Sdf.Plane(Vector3.UnitY, 0)), 0.05f, 1);
    float aoBottom = ao.Colors!.Where((c, i) => ao.Positions[i].Y < 0.03f).Average(c => c.X), aoTop = ao.Colors!.Where((c, i) => ao.Positions[i].Y > 0.37f).Average(c => c.X);
    Gate.Check("BakeAO(field): darker where the floor meets the ball", aoBottom < aoTop - 0.2f, $"bottom {aoBottom:F2}, top {aoTop:F2}");
}

// ── 7. rendered vs three.js r186 (Chrome) ───────────────────────────────────────────────────
{
    string shots = Gate.RunDir;
    foreach (var view in new[] { "head", "body" })
        foreach (var probe in new[] { "normals", "colors" })
        {
            string png = Path.Combine(shots, $"sdf_{view}_{probe}_{Gate.Backend}.png");
            var run = Gate.RunSketch("sketches/sdf_demo.cs", "--view", view, "--probe", probe, "--size", "800x450", "--dpr", "1", "--nostats", "--shot", png);
            if (view == "head" && probe == "normals")
            {
                int frames = Gate.Int(run, @"ASYNC frames=(\d+)");
                Gate.Check("async build: the window keeps rendering", frames >= 1 && Gate.Has(run, "COUNTS body 27670 55428 head 23359 46590"),
                    $"{frames} frames while meshing, max frame {Gate.Float(run, @"maxframe=([\d.]+)"):F1} ms; {Gate.Text(run, @"(BUILD[^\n]*)")}");
            }
            var refPng = Path.Combine(baseDir, $"ref_r0095_{view}_{probe}.png");
            var diff = GateImage.WriteComparison(GateImage.Load(png), GateImage.Load(refPng),
                Path.Combine(shots, $"sdf_{view}_{probe}_diff.png"), Path.Combine(shots, $"sdf_{view}_{probe}_vs_three.png"), "native " + Gate.Backend, "three r186");
            // normals: silhouette pixels and the quad diagonals (native splits along the shorter one) may differ
            bool ok = probe == "normals" ? diff.Within(1.5, 0.4) : diff.Within(0.3, 0.05);
            Gate.Check($"{view} {probe} == three.js r186", ok, diff.ToString());
        }
    string lit = Path.Combine(shots, $"sdf_lit_{Gate.Backend}.png");
    Gate.RunSketch("sketches/sdf_demo.cs", "--view", "head", "--size", "1280x720", "--shot", lit);
    var li = GateImage.Load(lit);
    Gate.Check("lit render shows the creature", li.Crop(0.3f, 0.2f, 0.7f, 0.9f).ChannelSpread() > 0 && li.MeanBrightness() > 2, $"mean {li.MeanBrightness():F1}  → {lit}");
}

return Gate.Report("SDF PASS — the native kit matches the TS sculptures and builds them fast", "SDF FAIL");

// ── helpers ──────────────────────────────────────────────────────────────────────────────────
static float MaxC(Vector3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));
static Vector3 V3(JsonElement a) => new((float)a[0].GetDouble(), (float)a[1].GetDouble(), (float)a[2].GetDouble());
static bool Same(SdfMeshData a, SdfMeshData b) => a.Vertices.AsSpan().SequenceEqual(b.Vertices) && a.Indices.AsSpan().SequenceEqual(b.Indices);
static ulong Hash(SdfMeshData m)
{
    ulong h = 1469598103934665603UL;
    foreach (var f in m.Vertices) h = (h ^ (uint)BitConverter.SingleToInt32Bits(f)) * 1099511628211UL;
    foreach (var i in m.Indices) h = (h ^ i) * 1099511628211UL;
    return h;
}
static float Volume(Geometry g)
{
    double v = 0;
    for (int t = 0; t < g.Indices.Count; t += 3)
        v += Vector3.Dot(g.Positions[g.Indices[t]], Vector3.Cross(g.Positions[g.Indices[t + 1]], g.Positions[g.Indices[t + 2]])) / 6.0;
    return (float)v;
}
static int Open(Geometry g)
{
    // edges used once after welding positions
    var key = new Dictionary<Vector3, int>();
    int Id(Vector3 p) { var q = new Vector3(MathF.Round(p.X * 1e5f), MathF.Round(p.Y * 1e5f), MathF.Round(p.Z * 1e5f)); if (!key.TryGetValue(q, out int i)) key[q] = i = key.Count; return i; }
    var e = new Dictionary<(int, int), int>();
    for (int t = 0; t < g.Indices.Count; t += 3)
        for (int k = 0; k < 3; k++)
        {
            int a = Id(g.Positions[g.Indices[t + k]]), b = Id(g.Positions[g.Indices[t + (k + 1) % 3]]);
            if (a == b) continue;
            var kk = a < b ? (a, b) : (b, a);
            e[kk] = e.GetValueOrDefault(kk) + 1;
        }
    return e.Values.Count(c => c == 1);
}
static void CompareTs(string name, SdfMeshData m, string file, Vector3 min, float r)
{
    var bytes = File.ReadAllBytes(file);
    var u = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes);
    int n = (int)u[0], ni = (int)u[1];
    var f = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan(8));
    var P = f.Slice(0, n * 3).ToArray(); var N = f.Slice(n * 3, n * 3).ToArray(); var C = f.Slice(n * 6, n * 3).ToArray(); var UV = f.Slice(n * 9, n * 2).ToArray();
    var I = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(8 + n * 11 * 4)).ToArray();
    long Key(Vector3 p) { var c = (p - min) / r; return ((long)MathF.Floor(c.Z) * 4096 + (long)MathF.Floor(c.Y)) * 4096 + (long)MathF.Floor(c.X); }
    var map = new Dictionary<long, int>();
    for (int i = 0; i < n; i++) map[Key(new Vector3(P[i * 3], P[i * 3 + 1], P[i * 3 + 2]))] = i;
    double maxD = 0, maxA = 0, maxC = 0, maxUv = 0; int miss = 0, uvTies = 0; var ts = new int[m.VertexCount];
    for (int v = 0; v < m.VertexCount; v++)
    {
        var p = m.Position(v);
        if (!map.TryGetValue(Key(p), out int j)) { miss++; ts[v] = -1; continue; }
        ts[v] = j;
        maxD = Math.Max(maxD, Vector3.Distance(p, new Vector3(P[j * 3], P[j * 3 + 1], P[j * 3 + 2])));
        maxA = Math.Max(maxA, Math.Acos(Math.Clamp(Vector3.Dot(m.Normal(v), new Vector3(N[j * 3], N[j * 3 + 1], N[j * 3 + 2])), -1, 1)) * 180 / Math.PI);
        var c = m.Color(v);
        maxC = Math.Max(maxC, Math.Max(Math.Abs(c.X - C[j * 3]), Math.Max(Math.Abs(c.Y - C[j * 3 + 1]), Math.Abs(c.Z - C[j * 3 + 2]))));
        float duv = Vector2.Distance(m.Uv(v), new Vector2(UV[j * 2], UV[j * 2 + 1]));
        // the tri-planar projection follows the dominant normal axis: where two components tie (float vs double
        // normals) either plane is right — count those apart
        var an = Vector3.Abs(m.Normal(v));
        float hi = MathF.Max(an.X, MathF.Max(an.Y, an.Z)), mid = an.X + an.Y + an.Z - hi - MathF.Min(an.X, MathF.Min(an.Y, an.Z));
        if (duv > 1e-4f && hi - mid < 1e-3f) uvTies++; else maxUv = Math.Max(maxUv, duv);
    }
    var tsTris = new HashSet<(int, int, int)>();
    for (int i = 0; i < ni; i += 3) tsTris.Add(Rot((int)I[i], (int)I[i + 1], (int)I[i + 2]));
    int same = 0;
    for (int i = 0; i < m.Indices.Length; i += 3) if (tsTris.Contains(Rot(ts[m.Indices[i]], ts[m.Indices[i + 1]], ts[m.Indices[i + 2]]))) same++;
    Gate.Check($"shadow {name} @0.015: every vertex == TS kit", miss == 0 && uvTies <= m.VertexCount / 500 && m.VertexCount == n && maxD < 0.002 * r && maxA < 0.5 && maxC < 2e-3 && maxUv < 1e-4,
        $"{m.VertexCount} v (TS {n}), unmatched {miss}; position Δ ≤ {maxD / r:E1} cell, normal Δ ≤ {maxA:F3}°, colour Δ ≤ {maxC:E1}, uv Δ ≤ {maxUv:E1} (+{uvTies} axis ties)");
    Gate.Check($"shadow {name} @0.015: every triangle == TS kit", same == m.TriangleCount && m.TriangleCount == ni / 3,
        $"{same} of {m.TriangleCount} triangles identical with the same winding (TS {ni / 3})");
    static (int, int, int) Rot(int a, int b, int c) => a <= b && a <= c ? (a, b, c) : b <= a && b <= c ? (b, c, a) : (c, a, b);
}

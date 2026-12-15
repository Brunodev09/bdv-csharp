#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Raycaster, decals and surface sampling in a live scene (tools/check_geometry.cs part 9).
//
//   dotnet run sketches/geometry_tools_test.cs -- --shot shots/geometry_tools.png --size 1280x720
//
// Scene: a lumpy sphere (static), 30 instanced crates, a skinned arm bent by its joint, a torus knot strewn with 3000
// instanced pebbles placed by SurfaceSampler, and decals projected where rays from the camera hit the sphere and the
// arm. Prints "TEST <name> ok|FAIL <detail>" lines and "PERF …" timings.
using BdvEngine;
using System.Diagnostics;
using System.Numerics;

var tests = new List<string>();
void Check(string name, bool ok, string detail) { tests.Add(name); Console.WriteLine($"TEST {name} {(ok ? "ok" : "FAIL")} {detail}"); }
SimObject sphere = null!, armNode = null!, elbow = null!, crates = null!, knotNode = null!, hiddenNode = null!;
InstancedMeshComponent crateImc = null!;
int frame = 0;
var crateMats = new List<Matrix4x4>();

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 45, near: 0.05f, far: 100);
        w.Camera.Position = new Vector3(0, 2.2f, 7.5f); w.Camera.Target = new Vector3(0, 0.8f, 0);
        w.Environment.Ambient = new Vector3(0.35f); w.Environment.Sky = new Vector3(0.5f, 0.6f, 0.7f);
        w.Add(new DirectionalLight(new Vector3(-0.4f, -1, -0.5f), new Vector3(1.1f)));
        w.Add(Geometry.Ground(30, 30)).Material(Materials.Standard(new Color(90, 96, 88)));

        var n = new Noise(4);
        var ball = Geometry.Icosahedron(1, 5).Displace((p, nn) => 0.06f * n.Fbm(p * 2.5f)).MergeVertices();
        sphere = new SimObject(w.NextId(), "sphere"); sphere.Transform.Position = new Vector3(0, 1.2f, 0);
        sphere.AddComponent(new MeshComponent(ball.BuildMesh(), Materials.Standard(new Color(180, 170, 150))));
        w.Add(sphere);

        // 30 instanced crates in a ring
        var crateMesh = Geometry.Box(0.4f, 0.4f, 0.4f).BuildMesh();
        crates = new SimObject(w.NextId(), "crates");
        crateImc = new InstancedMeshComponent(crateMesh, MaterialManager.Get(Materials.Standard(new Color(150, 110, 70))), 30);
        for (int i = 0; i < 30; i++)
        {
            float a = i / 30f * MathF.Tau;
            var m = Matrix4x4.CreateRotationY(a * 2) * Matrix4x4.CreateTranslation(MathF.Cos(a) * 3.2f, 0.2f, MathF.Sin(a) * 3.2f);
            crateImc.SetMatrixAt(i, m); crateMats.Add(m);
        }
        crateImc.Count = 30;
        crates.AddComponent(crateImc);
        w.Add(crates);

        // a skinned arm: a capsule along +X weighted to shoulder + elbow joints
        armNode = new SimObject(w.NextId(), "arm"); armNode.Transform.Position = new Vector3(-2.2f, 1.6f, 1.0f);
        w.Add(armNode);
        var shoulder = new SimObject(w.NextId(), "shoulder"); armNode.AddChild(shoulder);
        elbow = new SimObject(w.NextId(), "elbow"); elbow.Transform.Position = new Vector3(0.6f, 0, 0); shoulder.AddChild(elbow);
        var tip = new SimObject(w.NextId(), "tip"); tip.Transform.Position = new Vector3(0.6f, 0, 0); elbow.AddChild(tip);
        var armGeo = Geometry.Cylinder(0.12f, 0.12f, 1.2f, 16, 12).RotateZ(-MathF.PI / 2).Translate(0.6f, 0, 0);
        var (skMesh, skin) = SkinBuilder.Build(armGeo.BuildMesh(), armNode, new[] { shoulder, elbow, tip });
        armNode.AddComponent(new SkinnedMeshComponent(skMesh, Materials.Standard(new Color(200, 160, 140)), skin));

        // a torus knot strewn with pebbles from the surface sampler (weighted to the top half)
        var knot = Geometry.TorusKnot(0.55f, 0.16f, 160, 20);
        knotNode = new SimObject(w.NextId(), "knot"); knotNode.Transform.Position = new Vector3(2.4f, 1.3f, 0.6f);
        knotNode.AddComponent(new MeshComponent(knot.BuildMesh(), Materials.Standard(new Color(70, 90, 120))));
        w.Add(knotNode);
        var sw = Stopwatch.StartNew();
        var sampler = new SurfaceSampler(knot, v => knot.Positions[v].Y > 0 ? 1 : 0.05f);
        var pebbles = new SurfaceSample[3000];
        sampler.SampleParallel(pebbles, seed: 11);
        double sampleMs = sw.Elapsed.TotalMilliseconds;
        var pebMesh = Geometry.Icosahedron(0.018f, 1).BuildMesh();
        var pebImc = new InstancedMeshComponent(pebMesh, MaterialManager.Get(Materials.Standard(new Color(230, 200, 90))), pebbles.Length);
        for (int i = 0; i < pebbles.Length; i++) pebImc.SetMatrixAt(i, Matrix4x4.CreateTranslation(pebbles[i].Position + pebbles[i].Normal * 0.012f));
        pebImc.Count = pebbles.Length;
        knotNode.AddComponent(pebImc);
        int top = pebbles.Count(p => p.Position.Y > 0);
        Console.WriteLine($"PERF sampler build+3000 samples {sampleMs:F2} ms");
        Check("sampler-weights", top > pebbles.Length * 0.85f, $"{top}/{pebbles.Length} pebbles on the weighted top half");

        hiddenNode = new SimObject(w.NextId(), "hidden"); hiddenNode.Transform.Position = new Vector3(0, 1.2f, 3.5f);
        hiddenNode.AddComponent(new MeshComponent(Geometry.Box(1, 1, 0.1f).BuildMesh(), Materials.Standard(Color.White)));
        hiddenNode.Visible = false;
        w.Add(hiddenNode);
    },
    update: (w, dt) =>
    {
        frame++;
        if (frame == 3) RunStatic(w);
        if (frame == 4) elbow.Transform.Rotation = new Vector3(0, 0, 70 * MathF.PI / 180);   // bend the elbow 70°
        if (frame == 7) RunSkinned(w);
    },
    title: "geometry tools");

void RunStatic(World w)
{
    var rc = new Raycaster { Sides = RaycastSides.Both };
    var hits = new List<MeshHit>();
    var c = sphere.WorldMatrix.Translation;
    // through the middle of the sphere: an entry and an exit, nearest first, ~2 m apart
    var ray = new Ray(c + new Vector3(0.0123f, 0.0071f, 5), -Vector3.UnitZ);   // off the icosphere's vertices
    rc.Cast(w.Scene.Root, ray, hits);
    var sh = hits.Where(h => h.Node == sphere).ToList();
    bool sorted = hits.Zip(hits.Skip(1)).All(p => p.First.Distance <= p.Second.Distance);
    Check("ray-enter-exit", sh.Count == 2 && sorted && MathF.Abs(sh[1].Distance - sh[0].Distance - 2) < 0.2f && Vector3.Dot(sh[0].Normal, ray.Direction) < 0 && Vector3.Dot(sh[1].Normal, ray.Direction) < 0,
        $"{sh.Count} sphere hits at {string.Join(", ", sh.Select(h => h.Distance.ToString("F3")))}; normals face the ray; sorted {sorted}");
    var front = new List<MeshHit>(); new Raycaster().Cast(sphere, ray, front);
    Check("ray-material-sides", front.Count == 1 && MathF.Abs(front[0].Distance - sh[0].Distance) < 1e-6f, $"front-sided material (default, three.js behaviour): {front.Count} hit, the entry");
    var picked = BdvEngine.Editor.Picking.Pick(w, ray);
    Check("ray-matches-picking", picked is { } pk && pk.Node == sphere && MathF.Abs(pk.Distance - sh[0].Distance) < 1e-4f, $"nearest {sh[0].Distance:F5} vs editor picking {picked?.Distance:F5}");
    var bary = sh[0].Barycentric;
    var m = sh[0].Mesh; var vd = m.VertexData.ToArray(); int st = m.Stride;
    Vector3 P(int v) => Vector3.Transform(new Vector3(vd[v * st], vd[v * st + 1], vd[v * st + 2]), sphere.WorldMatrix);
    var rebuilt = P(sh[0].A) * bary.X + P(sh[0].B) * bary.Y + P(sh[0].C) * bary.Z;
    Check("ray-barycentric", Vector3.Distance(rebuilt, sh[0].Point) < 1e-4f && MathF.Abs(bary.X + bary.Y + bary.Z - 1) < 1e-5f, $"point from triangle {sh[0].Triangle} corners Δ {Vector3.Distance(rebuilt, sh[0].Point):E1}");
    // near / far
    hits.Clear(); rc.Near = sh[0].Distance + 0.01f; rc.Cast(w.Scene.Root, ray, hits);
    int afterNear = hits.Count(h => h.Node == sphere);
    hits.Clear(); rc.Near = 0; rc.Far = sh[0].Distance - 0.01f; rc.Cast(w.Scene.Root, ray, hits);
    Check("ray-near-far", afterNear == 1 && hits.Count(h => h.Node == sphere) == 0, $"near past the entry → {afterNear} hit; far before it → {hits.Count} hits");
    rc.Far = float.PositiveInfinity;
    // hidden nodes are skipped unless asked
    hits.Clear(); rc.Cast(w.Scene.Root, new Ray(new Vector3(0, 1.2f, 8), -Vector3.UnitZ), hits);
    bool hiddenSkipped = hits.All(h => h.Node != hiddenNode);
    rc.IncludeHidden = true; hits.Clear(); rc.Cast(w.Scene.Root, new Ray(new Vector3(0, 1.2f, 8), -Vector3.UnitZ), hits); rc.IncludeHidden = false;
    Check("ray-hidden", hiddenSkipped && hits[0].Node == hiddenNode, "hidden box skipped; IncludeHidden hits it first");
    // instanced: aim at crate 7
    var target = crateMats[7].Translation;
    var from = new Vector3(target.X * 2.5f, 0.2f, target.Z * 2.5f);
    hits.Clear(); rc.Cast(w.Scene.Root, new Ray(from, Vector3.Normalize(target - from)), hits);
    var ch = hits.FirstOrDefault(h => h.Node == crates);
    Check("ray-instanced", ch.Node != null && ch.Instance == 7 && MathF.Abs(Vector3.Distance(ch.Point, target) - 0.2f) < 0.09f, $"first crate hit: instance {ch.Instance} at {ch.Distance:F3} m");
    // backface culling: from inside the sphere only the far wall would be hit, and it faces away
    rc.Sides = RaycastSides.Front; hits.Clear(); rc.Cast(sphere, new Ray(c, Vector3.Normalize(new Vector3(1, 0.013f, 0.021f))), hits); rc.Sides = RaycastSides.Both;
    var hits2 = new List<MeshHit>(); rc.Cast(sphere, new Ray(c, Vector3.Normalize(new Vector3(1, 0.013f, 0.021f))), hits2);
    Check("ray-backface", hits.Count == 0 && hits2.Count == 1, $"from inside: {hits.Count} with culling, {hits2.Count} without");
    // decal at the sphere hit
    var dg = Decal.Project(sphere.Components.OfType<MeshComponent>().First().Mesh, sphere.WorldMatrix, sh[0].Point, Decal.Facing(sh[0].Normal, 0.5f), new Vector3(0.7f, 0.5f, 0.6f), offset: 0.003f);
    w.Add(dg).Material(Materials.Unlit(new Color(150, 10, 12)));
    Check("decal-on-sphere", dg.TriangleCount > 20, $"{dg.TriangleCount} triangles");
    // perf: rays against the 20k-triangle sphere through the BVH
    var sw = Stopwatch.StartNew(); int n = 0;
    hits.Clear();
    var rr = new Random(3);
    for (int i = 0; i < 10000; i++)
    {
        var o = c + new Vector3(rr.NextSingle() * 2 - 1, rr.NextSingle() * 2 - 1, 4);
        hits.Clear(); n += rc.Cast(sphere, new Ray(o, -Vector3.UnitZ), hits);
    }
    double ms = sw.Elapsed.TotalMilliseconds;
    Console.WriteLine($"PERF raycast 10000 rays x {m.IndexCount / 3} tris: {ms:F1} ms ({n} hits)");
    long a0 = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1000; i++) { hits.Clear(); rc.Cast(sphere, new Ray(c + new Vector3(0.0123f, 0.0071f, 4), -Vector3.UnitZ), hits); }
    long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
    Check("ray-no-alloc", alloc < 1024, $"{alloc} bytes over 1000 casts after warm-up");
}

void RunSkinned(World w)
{
    var rc = new Raycaster { Sides = RaycastSides.Both }; var hits = new List<MeshHit>();
    // the elbow is bent 70°: aim at a point on the front of the skinned forearm (the engine's own CPU skinning,
    // Skin.SkinVertex, says where it is now) — the ray must hit there, and the unbent spot must be empty
    var smc = armNode.Components.OfType<SkinnedMeshComponent>().First();
    var sk = smc.Skin; var vd = smc.Mesh.VertexData.ToArray(); int st = smc.Mesh.Stride;
    int best = -1; float bz = float.MinValue;
    for (int v = 0; v < smc.Mesh.VertexCount; v++)
    {
        float x = vd[v * st], z = vd[v * st + 2];
        if (x > 0.85f && x < 0.95f && z > bz) { bz = z; best = v; }
    }
    var pLocal = new Vector3(vd[best * st], vd[best * st + 1], vd[best * st + 2]);
    var pSk = sk.SkinVertex(pLocal, new[] { (int)vd[best * st + 8], (int)vd[best * st + 9], (int)vd[best * st + 10], (int)vd[best * st + 11] },
                                    new[] { vd[best * st + 12], vd[best * st + 13], vd[best * st + 14], vd[best * st + 15] });
    var pRest = Vector3.Transform(pLocal, armNode.WorldMatrix);
    rc.Cast(w.Scene.Root, new Ray(pSk + new Vector3(0, 0, 2), -Vector3.UnitZ), hits);
    var arm = hits.FirstOrDefault(h => h.Node == armNode);
    var hits2 = new List<MeshHit>();
    rc.Cast(armNode, new Ray(pRest + new Vector3(0, 0, 2), -Vector3.UnitZ), hits2);
    Check("ray-skinned-pose", arm.Node != null && MathF.Abs(arm.Distance - 2) < 0.01f && Vector3.Distance(pSk, pRest) > 0.3f && hits2.Count == 0,
        $"hit the bent forearm {arm.Distance - 2:+0.0000;-0.0000} m from the skinned vertex ({Vector3.Distance(pSk, pRest):F2} m from its rest place, where {hits2.Count} hits)");
    var dg = Decal.Project(Geometry.FromMesh(smc.Mesh), Matrix4x4.Identity, pLocal, Decal.Facing(Vector3.UnitZ), new Vector3(0.2f, 0.2f, 0.3f));
    Check("decal-geometry-api", dg.TriangleCount > 0, $"{dg.TriangleCount} triangles on the rest-pose arm copy");
    Perf(w);
    Console.WriteLine($"TESTS {tests.Count}");
}

// the same workloads as tools/baselines/geometry/perf_three.mjs (three r186 in V8)
void Perf(World w)
{
    var knot = Geometry.TorusKnot(1, 0.3f, 512, 64);
    var node = new SimObject(w.NextId(), "perfknot") { Visible = false };
    node.AddComponent(new MeshComponent(knot.BuildMesh(), Materials.Standard(Color.White)));
    w.Add(node);
    var rc = new Raycaster { IncludeHidden = true }; var hits = new List<MeshHit>();
    var sw = Stopwatch.StartNew();
    rc.Cast(node, new Ray(new Vector3(0, 0, 4), -Vector3.UnitZ), hits);
    double bvhMs = sw.Elapsed.TotalMilliseconds;
    long seed = 1; double Rnd() => (seed = seed * 16807 % 2147483647) / 2147483647.0;
    var rays = new Ray[1000];
    for (int i = 0; i < rays.Length; i++) rays[i] = new Ray(new Vector3((float)(Rnd() * 3 - 1.5), (float)(Rnd() * 3 - 1.5), 4), -Vector3.UnitZ);
    double rayMs = double.MaxValue; int nh = 0;
    for (int rep = 0; rep < 3; rep++)
    {
        sw.Restart(); nh = 0;
        foreach (var r in rays) { hits.Clear(); nh += rc.Cast(node, r, hits); }
        rayMs = Math.Min(rayMs, sw.Elapsed.TotalMilliseconds);
    }
    double buildMs = double.MaxValue, sampleMs = double.MaxValue;
    SurfaceSampler? smp = null;
    var outS = new SurfaceSample[100000];
    for (int rep = 0; rep < 5; rep++)
    {
        sw.Restart(); smp = new SurfaceSampler(knot); buildMs = Math.Min(buildMs, sw.Elapsed.TotalMilliseconds);
        sw.Restart(); smp.Sample(outS, rep); sampleMs = Math.Min(sampleMs, sw.Elapsed.TotalMilliseconds);
    }
    double parMs = double.MaxValue;
    for (int rep = 0; rep < 5; rep++) { sw.Restart(); smp!.SampleParallel(outS, rep); parMs = Math.Min(parMs, sw.Elapsed.TotalMilliseconds); }
    var dpos = knot.Positions[1000];
    var rot = Sdf.Euler(0.3f * 180 / MathF.PI, 0.2f * 180 / MathF.PI, 0.1f * 180 / MathF.PI);
    var mesh = node.Components.OfType<MeshComponent>().First().Mesh;
    Geometry dg = null!; double decalMs = double.MaxValue;
    for (int rep = 0; rep < 5; rep++) { sw.Restart(); dg = Decal.Project(mesh, Matrix4x4.Identity, dpos, rot, new Vector3(0.5f)); decalMs = Math.Min(decalMs, sw.Elapsed.TotalMilliseconds); }
#if DEBUG
    string cfg = "Debug";
#else
    string cfg = "Release";
#endif
    Console.WriteLine($"PERFJSON {{\"config\":\"{cfg}\",\"tris\":{knot.TriangleCount},\"bvhMs\":{bvhMs:F2},\"rays\":{rays.Length},\"rayHits\":{nh},\"rayMs\":{rayMs:F2},\"samplerBuildMs\":{buildMs:F2},\"sampleMs\":{sampleMs:F2},\"sampleParallelMs\":{parMs:F2},\"decalMs\":{decalMs:F2},\"decalTris\":{dg.TriangleCount}}}");
}

#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-perf2] The scene of tools/check_staticmerge.cs: automatic static merging by material (WorldEnvironment.StaticMerge).
// 576 still props (boxes, cylinders, spheres of their own sizes; 3 materials; every 9th one a shared box that instances) on a
// ground under a cascaded sun,
// 6 spinning boxes (never merged: they move), a hooked material (kept out unless Material.StaticMergeable) and a cutout one.
//
//   dotnet run sketches/staticmerge_gate.cs -- --shot out.png --size 960x540 --frames 90 --fixed-dt 0.016667 [--merge] [--cell 32]
//   dotnet run sketches/staticmerge_gate.cs -- --bench 120 --bench-warm-frames 60 [--merge]      (draw calls)
using BdvEngine;
using System.Numerics;

bool merge = args.Contains("--merge");
float cell = float.TryParse(Arg("--cell", "32"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var c) ? c : 32f;
var spinners = new List<SimObject>();
double t = 0;

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Ambient = new Vector3(0.3f); env.Sky = new Vector3(0.5f, 0.6f, 0.75f); env.Fog.Enabled = false;
    env.Sun = new DirectionalLight(-new Vector3(0.5f, 0.8f, 0.3f), new Vector3(1.1f));
    var sh = env.Shadows; sh.Enabled = true; sh.Cascades = 2; sh.MaxDistance = 90; sh.Resolution = 2048;
    env.StaticMerge.Enabled = merge; env.StaticMerge.CellSize = cell;
    w.Camera.Perspective(55, 0.1f, 400f);
    w.Camera.Position = new Vector3(0, 18, 34); w.Camera.LookAt(new Vector3(0, 0, -6));
    var ground = Materials.New("sm_ground", new Color(140, 150, 130)); ground.Roughness = 1;
    w.Add(Primitives.Plane(160)).Material(ground);
    var mats = new[]
    {
        Materials.New("sm_red", new Color(200, 60, 50)), Materials.New("sm_blue", new Color(60, 90, 200)), Materials.New("sm_wood", new Color(150, 110, 70)),
    };
    foreach (var m in mats) { m.Roughness = 0.8f; m.CastShadows = true; }
    var cut = Materials.New("sm_cut", new Color(80, 160, 60)); cut.Blend = BlendMode.Cutout; cut.AlphaCutoff = 0.5f; cut.CastShadows = true;
    var hooked = Materials.New("sm_hooked", new Color(220, 200, 80)); hooked.CastShadows = true;
    hooked.SurfaceHook = new SurfaceHook("sm_hook") { Vertex = "pos.y += 0.0 * pos.x;" };
    var meshes = new[]
    {
        Geometry.Box(1.2f, 1.2f, 1.2f).Translate(0, 0.6f, 0).ToMesh(),
        Geometry.Cylinder(0.5f, 0.6f, 2.2f, 14).Translate(0, 1.1f, 0).ToMesh(),
        Geometry.Sphere(0.7f, 16, 10).Translate(0, 0.7f, 0).ToMesh(),
    };
    var rng = new Random(7);
    for (int i = 0; i < 24; i++)
        for (int j = 0; j < 24; j++)
        {
            float x = -46 + i * 4f + (float)rng.NextDouble(), z = -60 + j * 4f + (float)rng.NextDouble();
            // every prop its own geometry (sizes / segments vary): the unique meshes static merging is for (buildings, rocks,
            // terrain chunks) — they can't instance; every 9th prop shares one mesh (repeated: it keeps instancing)
            int kind = (i + j) % 3;
            float a = 0.8f + (float)rng.NextDouble() * 0.8f, bb = 0.8f + (float)rng.NextDouble() * 1.4f;
            var mesh = (i * 24 + j) % 9 == 0 ? meshes[0]
                     : kind == 0 ? Geometry.Box(a, bb, 1.6f - a * 0.4f).Translate(0, bb * 0.5f, 0).ToMesh()
                     : kind == 1 ? Geometry.Cylinder(0.3f + a * 0.2f, 0.4f + a * 0.2f, bb + 0.6f, 8 + (i + j) % 9).Translate(0, (bb + 0.6f) * 0.5f, 0).ToMesh()
                     : Geometry.Sphere(0.4f + a * 0.3f, 10 + (i * 3 + j) % 9, 6 + j % 6).Translate(0, 0.4f + a * 0.3f, 0).ToMesh();
            var mat = (i * 7 + j) % 23 == 0 ? hooked : (i * 5 + j) % 17 == 0 ? cut : mats[(i * 3 + j) % 3];
            float s = 0.7f + (float)rng.NextDouble() * 0.8f;
            w.Add(mesh, mat).At(x, 0, z).RotateEuler(0, (float)rng.NextDouble() * 6.28f, 0).Scale(s, s * (0.8f + (float)rng.NextDouble() * 0.5f), s);
        }
    for (int k = 0; k < 6; k++) spinners.Add(w.Add(meshes[0], mats[k % 3]).At(-10 + k * 4, 2, 8).Object);
}, update: (w, dt) =>
{
    t += dt;
    for (int k = 0; k < spinners.Count; k++) spinners[k].Transform.Rotation = new Vector3(0, (float)(t * (0.5 + k * 0.2)), 0);
});

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }

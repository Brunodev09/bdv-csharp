#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wave 3 perf] The big stress scene of the WebGPU performance architecture (docs/WEBGPU.md, package 11): N plain
// MeshComponent objects (default 60 000) on a large field, a fraction of them dynamic (default 10 %: they bob and spin
// every frame), M meshes × K materials (each material always on the same mesh, so the scene has K draw buckets), lit by
// the sun with shadows plus a few point lights. GL renders it with the engine's normal path (CPU frustum culling,
// automatic instancing); WebGPU with the same code (and, since package 11, the GPU scene: persistent object data, GPU
// culling, cached static shadows). Deterministic under --fixed-dt (the camera orbits and the dynamic objects move on the
// sketch's own clock).
//
//   dotnet run -c Release sketches/stress_scene.cs -- [--objects 60000] [--dynamic 0.1] [--meshes 48] [--materials 240]
//        [--webgpu] --bench 240 --bench-warm-frames 60 --fixed-dt 0.016667 --nostats --size 1280x720
//   dotnet run sketches/stress_scene.cs -- --shot x.png --frames 30 --fixed-dt 0.016667 --nostats [--still]
//   --still: no camera orbit (the light box and the visible set stay put: steady-state static caching)
using System.Numerics;
using BdvEngine;

var cli = Environment.GetCommandLineArgs();
string? Arg(string k) { int i = Array.IndexOf(cli, k); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
int n = int.TryParse(Arg("--objects"), out var on) ? on : 60000;
float dynFrac = float.TryParse(Arg("--dynamic"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var df) ? df : 0.1f;
int meshCount = int.TryParse(Arg("--meshes"), out var mc) ? mc : 48;
int matCount = int.TryParse(Arg("--materials"), out var kc) ? kc : 240;
bool still = cli.Contains("--still");

var dynamic = new List<(SimObject o, Vector3 basePos, float phase, float speed)>();
double clock = 0;
float field = MathF.Sqrt(n) * 1.2f;   // half-extent of the field (≈ 2.4 m between neighbours)

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 60, near: 0.5f, far: field * 3f);
        w.Camera.Position = new Vector3(field * 0.45f, field * 0.16f, field * 0.45f);
        w.Camera.Target = Vector3.Zero;
        w.Environment.Sky = new Vector3(0.52f, 0.62f, 0.76f);
        w.Environment.Ambient = new Vector3(0.30f, 0.32f, 0.36f);
        w.Environment.Sun.Direction = Vector3.Normalize(new Vector3(0.45f, -0.8f, 0.3f));
        w.Environment.Shadows.Distance = field * 0.35f;
        w.Environment.Shadows.Focus = Vector3.Zero;   // the shadow box stays put while the camera orbits
        w.Add(Primitives.Plane(field * 2.4f)).Material(Materials.Standard("stress_ground", new Color(104, 118, 98)));

        // M distinct meshes (shape × tessellation), K materials each bound to one mesh → K (mesh, material) buckets
        var meshes = new List<Mesh>();
        for (int i = 0; i < meshCount; i++)
        {
            int k = i / 6, seg = 8 + 2 * k;
            meshes.Add((i % 6) switch
            {
                0 => Primitives.Sphere(seg, Math.Max(6, seg * 2 / 3)).Mesh,
                1 => Primitives.Cylinder(0.35f, 0.45f, 1.2f, seg).Mesh,
                2 => Primitives.Cone(0.5f, 1.3f, seg).Mesh,
                3 => Primitives.Torus(0.4f, 0.14f, Math.Max(6, seg / 2), seg + 8).Mesh,
                4 => Primitives.RoundedBox(0.9f, 0.9f + 0.05f * k, 0.9f, 0.08f + 0.01f * (k % 4), 2 + k % 3).Mesh,
                _ => Primitives.Icosphere(0.55f, 1 + k % 3).Mesh,
            });
        }
        var rng = new Random(12345);
        var mats = new List<(Material m, Mesh mesh)>();
        for (int j = 0; j < matCount; j++)
        {
            var c = new Color((byte)rng.Next(50, 250), (byte)rng.Next(50, 250), (byte)rng.Next(50, 250));
            var m = Materials.New($"stress_mat_{j}", c);
            if (j % 3 == 0) m.WithPbr((float)rng.NextDouble(), 0.25f + 0.6f * (float)rng.NextDouble());
            else m.Shading = MaterialShading.Lit;
            m.Roughness = 0.3f + 0.6f * (float)rng.NextDouble();
            mats.Add((m, meshes[j % meshes.Count]));
        }
        int side = (int)MathF.Ceiling(MathF.Sqrt(n));
        float step = field * 2f / side;
        for (int i = 0; i < n; i++)
        {
            var (m, mesh) = mats[rng.Next(mats.Count)];
            float x = -field + (i % side + 0.5f) * step + (float)(rng.NextDouble() - 0.5) * step * 0.5f;
            float z = -field + (i / side + 0.5f) * step + (float)(rng.NextDouble() - 0.5) * step * 0.5f;
            float s = 0.7f + 0.8f * (float)rng.NextDouble();
            var h = w.Add(mesh, m).At(x, 0.6f * s, z).Scale(s);
            h.Object.Transform.Rotation = new Vector3(0, (float)rng.NextDouble() * 6.283f, 0);
            if (rng.NextDouble() < dynFrac) dynamic.Add((h.Object, h.Object.Transform.Position, (float)rng.NextDouble() * 6.283f, 0.6f + (float)rng.NextDouble()));
        }
        w.AddPointLight(new Vector3(0, 4, 0), new Color(255, 200, 150), intensity: 3, range: field * 0.3f);
        w.AddPointLight(new Vector3(field * 0.3f, 4, -field * 0.2f), new Color(150, 200, 255), intensity: 2, range: field * 0.25f);
        Console.WriteLine($"[stress] {n} objects ({dynamic.Count} dynamic), {meshes.Count} meshes, {mats.Count} materials (draw buckets), field ±{field:F0} m");
    },
    update: (w, dt) =>
    {
        clock += dt;
        float t = (float)clock;
        foreach (var (o, p, ph, sp) in dynamic)
        {
            o.Transform.Position = p + new Vector3(0, 0.8f + 0.8f * MathF.Sin(t * sp * 2f + ph), 0);
            o.Transform.Rotation = new Vector3(0, ph + t * sp, 0.3f * MathF.Sin(t + ph));
        }
        if (!still)
        {
            float a = 0.785f + t * 0.15f;
            w.Camera.Position = new Vector3(MathF.Cos(a) * field * 0.64f, field * 0.16f, MathF.Sin(a) * field * 0.64f);
            w.Camera.Target = Vector3.Zero;
        }
    },
    title: "stress scene");

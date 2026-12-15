#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wave 3 perf] Test scene of the WebGPU GPU scene (MeshRenderer.GpuScene, docs/WEBGPU.md package 11), used by
// tools/check_webgpu.cs: a field of ~4 000 objects all around the camera (several meshes, lit / PBR / cutout materials,
// some with a surface hook), a few hundred of them moving across the frustum edges every frame, sun shadows over a box
// smaller than the field (so the light frustum culls too), a moving caster sweeping over static ones.
//   --cull-check     at frame 20: the GPU's per-object visibility (camera + light) against MeshRenderer's CPU frustum test,
//                    printed as GPUCULLCHECK objects=… cam_gpu=… cam_cpu=… light_gpu=… light_cpu=… mismatches=0 PASS
//   (always)         at the last frames: SHADOWCACHE bakes=… hits=… (the static shadow cache's counters)
//   dotnet run sketches/gpuscene_check.cs -- --webgpu --cull-check --shot x.png --frames 40 --fixed-dt 0.016667 --nostats
using System.Numerics;
using BdvEngine;

var cli = Environment.GetCommandLineArgs();
string? Arg(string k) { int i = Array.IndexOf(cli, k); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
bool cullCheck = cli.Contains("--cull-check");
int frames = int.TryParse(Arg("--frames"), out var fr) ? fr : 30;
int frame = 0;
double clock = 0;
var movers = new List<(SimObject o, Vector3 p, float ph)>();
SimObject? sweeper = null;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 60, near: 0.3f, far: 160f);
        w.Camera.Position = new Vector3(4, 9, 22);
        w.Camera.Target = new Vector3(-6, 0, -10);
        w.Environment.Sky = new Vector3(0.5f, 0.6f, 0.74f);
        w.Environment.Ambient = new Vector3(0.32f, 0.33f, 0.38f);
        w.Environment.Sun.Direction = Vector3.Normalize(new Vector3(0.5f, -0.75f, 0.35f));
        w.Environment.Shadows.Distance = 28f;
        w.Environment.Shadows.Focus = new Vector3(-4, 0, -6);
        w.Add(Primitives.Plane(260)).Material(Materials.Standard("gsc_ground", new Color(108, 120, 100)));

        var meshes = new[] { Primitives.Cube().Mesh, Primitives.Sphere(14, 10).Mesh, Primitives.Cylinder(0.4f, 0.5f, 1.4f, 14).Mesh,
                             Primitives.Torus(0.4f, 0.15f, 10, 24).Mesh, Primitives.Cone(0.5f, 1.2f, 12).Mesh, Primitives.Icosphere(0.5f, 1).Mesh };
        var rng = new Random(4242);
        var mats = new List<Material>();
        for (int j = 0; j < 24; j++)
        {
            var m = Materials.New($"gsc_mat_{j}", new Color((byte)rng.Next(60, 250), (byte)rng.Next(60, 250), (byte)rng.Next(60, 250)));
            if (j % 2 == 1) m.Shading = MaterialShading.Lit;
            mats.Add(m);
        }
        // a cutout material (holed shadows) and a surface-hooked one (its own instanced + shadow programs)
        var px = new byte[8 * 8 * 4];
        for (int i = 0; i < 64; i++) { px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = 255; px[i * 4 + 3] = (byte)((i % 8 + i / 8) % 3 == 0 ? 0 : 255); }
        var holes = Texture.Create("gsc_holes", 8, 8, px, TextureOptions.DataTexture);
        var cut = Materials.New("gsc_cutout", new Color(230, 200, 120)).WithMaps(map: holes).WithBlend(BlendMode.Cutout);
        mats.Add(cut);
        var hooked = Materials.New("gsc_hooked", new Color(120, 200, 230)).WithSurfaceHook(new SurfaceHook("gsc_tint") { Fragment = "albedo *= vec3(1.0, 0.8, 0.9);" });
        mats.Add(hooked);
        for (int gx = -32; gx <= 32; gx++)
            for (int gz = -32; gz <= 32; gz++)
            {
                if (gx * gx + gz * gz > 32 * 32) continue;
                var h = w.Add(meshes[rng.Next(meshes.Length)], mats[rng.Next(mats.Count)])
                         .At(gx * 2.4f + (float)rng.NextDouble(), 0.6f, gz * 2.4f + (float)rng.NextDouble()).Scale(0.6f + 0.6f * (float)rng.NextDouble());
                if (rng.Next(12) == 0) movers.Add((h.Object, h.Object.Transform.Position, (float)rng.NextDouble() * 6.283f));
            }
        sweeper = w.Add(Primitives.Cube().Mesh, mats[0]).At(-4, 3, -6).Scale(2.5f, 0.4f, 2.5f).Object;
        Console.WriteLine($"[gsc] {w.Scene.Root.Children.Count} objects, {movers.Count} moving");
    },
    update: (w, dt) =>
    {
        clock += dt;
        frame++;
        float t = (float)clock;
        foreach (var (o, p, ph) in movers) o.Transform.Position = p + new Vector3(3f * MathF.Sin(t * 1.3f + ph), 0.4f * MathF.Sin(t * 2f + ph), 3f * MathF.Cos(t * 0.9f + ph));
        if (sweeper != null) sweeper.Transform.Position = new Vector3(-4 + 9f * MathF.Sin(t * 1.1f), 3f, -6 + 4f * MathF.Cos(t * 0.7f));
        if (cullCheck && frame == 20) GpuSceneDiagnostics.RequestCullCheck();
        if (cullCheck && frame == 22)
        {
            var r = GpuSceneDiagnostics.LastCullCheck;
            bool pass = r != null && r.Contains(" mismatches=0") && !r.Contains("cam_gpu=0 ");
            Console.WriteLine($"GPUCULLCHECK {r ?? "no check ran (GL, or the GPU scene is off)"} {(pass ? "PASS" : "FAIL")}");
        }
        if (frame >= frames - 2) Console.WriteLine($"SHADOWCACHE bakes={GpuSceneDiagnostics.ShadowCacheBakes} hits={GpuSceneDiagnostics.ShadowCacheHits}");
    },
    title: "gpu scene check");

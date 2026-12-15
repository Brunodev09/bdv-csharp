#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Engine-level draw cost: N lit, shadow-casting objects, each with its OWN material (so GL's auto-instancing can't merge
// them), through the engine's real renderer on either backend.
//   dotnet run -c Release sketches/webgpu_scene_bench.cs -- --objects 3000 --bench 300 --bench-warm 2000 --size 1280x720
//   dotnet run -c Release sketches/webgpu_scene_bench.cs -- --objects 3000 --bench 300 --bench-warm 2000 --size 1280x720 --webgpu
// --shared: one material for all (GL instances them; the WebGPU phase-A renderer does not instance yet).
using System.Numerics;
using BdvEngine;

int n = 3000;
int oi = Array.IndexOf(args, "--objects");
if (oi >= 0) n = int.Parse(args[oi + 1]);
bool shared = args.Contains("--shared");
Sketch.Run(setup: w =>
{
    w.Camera.Perspective(fovDegrees: 55);
    float S = MathF.Sqrt(n) * 1.3f;
    w.Camera.Position = new Vector3(S * 0.6f, S * 0.45f, S * 0.6f);
    w.Camera.LookAt(Vector3.Zero);
    w.Environment.Sky = new Vector3(0.45f, 0.55f, 0.7f);
    w.Environment.Shadows.Distance = S * 0.8f;
    w.Environment.Shadows.Focus = Vector3.Zero;
    w.Add(Primitives.Plane(S * 2.2f)).Material(Materials.Standard(new Color(90, 110, 90)));
    var rng = new Random(7);
    string sharedMat = Materials.Pbr(new Color(200, 160, 120), 0.2f, 0.5f);
    var specs = new[] { Primitives.Cube(), Primitives.Sphere(16, 12), Primitives.Cylinder(0.4f, 0.4f, 1, 16), Primitives.Torus(0.35f, 0.12f, 12, 24) };
    for (int i = 0; i < n; i++)
    {
        var c = new Color((byte)rng.Next(60, 255), (byte)rng.Next(60, 255), (byte)rng.Next(60, 255));
        var mat = shared ? sharedMat : (i % 2 == 0 ? Materials.Pbr(c, (float)rng.NextDouble(), 0.3f + 0.6f * (float)rng.NextDouble()) : Materials.Standard(c));
        w.Add(specs[i % specs.Length]).At((float)(rng.NextDouble() * 2 - 1) * S, 0.5f, (float)(rng.NextDouble() * 2 - 1) * S)
         .RotateEuler(0, (float)rng.NextDouble() * 6.28f, 0).Material(mat);
    }
    w.AddPointLight(new Vector3(0, 3, 0), new Color(255, 200, 150), intensity: 6, range: S);
}, title: "scene bench");

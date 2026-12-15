#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-flora] The scenes of tools/check_shadowcount.cs: InstancedMeshComponent.ShadowCount (a shadow range separate
// from the drawn range — three.js swaps InstancedMesh.count per pass) on 4 red pillars under the sun.
//
//   dotnet run sketches/shadowcount_gate.cs -- --shot out.png --size 640x360 --mode default|zero|only|prefix|mixed [--noshadow] [--gl]
//     default  Count 4, ShadowCount null   (draws 4, casts 4)
//     zero     Count 4, ShadowCount 0      (draws 4, casts none)
//     only     Count 0, ShadowCount 4      (draws none, casts 4: a shadow-only caster)
//     prefix   Count 2, ShadowCount 4      (draws the first 2, casts all 4)
//     mixed    two components sharing mesh + material, 2 pillars each: A ShadowCount 0, B default (never auto-batched together)
//     many     20 000 small boxes in one component (parallel staging; --serial forces the single-threaded path)
//     attrs    60 instanced components with a per-instance custom attribute read by a hook (bench: allocation-free draws)
//   [malleus-fixes] two sun cascades, 2 pillars near the camera (cascade 0) and 2 far (cascade 1), the near ones first:
//     cdefault  every pillar casts into both cascades
//     cfar      FarCascadeShadowCount 2: the far cascade draws only instances [0, 2) — the far pillars come first here, so
//               nothing changes (the near pillars' shadows are read from cascade 0)
//     cfar0     FarCascadeShadowCount 0: the far cascade draws none — the far pillars' shadows go, the near ones stay
//     clod      ShadowMesh = a thin post from cascade 1 on: the far pillars cast thin shadows, the near ones full ones
using BdvEngine;
using System.Numerics;

string mode = Arg("--mode", "default");
bool shadows = !args.Contains("--noshadow");

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Ambient = new Vector3(0.25f); env.AmbientGround = null; env.Sky = new Vector3(0.05f, 0.06f, 0.08f); env.Fog.Enabled = false;
    env.Sun = new DirectionalLight(-new Vector3(0.55f, 0.75f, 0.2f), new Vector3(1f));
    var sh = env.Shadows; sh.Enabled = shadows; sh.Strength = 1; sh.MaxDistance = 60; sh.Resolution = 2048;
    w.Camera.Perspective(50, 0.1f, 200f);
    w.Camera.Position = new Vector3(0, 9, 11); w.Camera.LookAt(new Vector3(0, 0, 0));
    var ground = Materials.New("sc_ground", new Color(150, 150, 150)); ground.Roughness = 1;
    w.Add(Primitives.Plane(40)).Material(ground);
    var red = Materials.New("sc_red", new Color(220, 30, 30)); red.Roughness = 1; red.CastShadows = true;
    var mesh = Geometry.Box(0.8f, 2.5f, 0.8f).Translate(0, 1.25f, 0).ToMesh();
    float[] xs = { -4.5f, -1.5f, 1.5f, 4.5f };
    InstancedMeshComponent Comp(int cap, int first)
    {
        var c = new InstancedMeshComponent(mesh, red, cap);
        for (int i = 0; i < cap; i++) c.SetMatrixAt(i, Matrix4x4.CreateTranslation(xs[first + i], 0, 0));
        var n = new SimObject(w.NextId(), "sc_" + first); n.AddComponent(c); w.Add(n);
        return c;
    }
    if (mode.StartsWith('c'))
    {
        // [malleus-fixes] per-cascade casters: far pillars first (the order a game gives FarCascadeShadowCount)
        sh.Cascades = 2; sh.MaxDistance = 80; sh.CascadeBlend = 0.05f; sh.SplitLambda = 0.5f;   // split ≈ 21 m: near pillars in cascade 0, far ones in 1
        w.Camera.Position = new Vector3(0, 14, 16); w.Camera.LookAt(new Vector3(0, 0, -14));
        var c = new InstancedMeshComponent(mesh, red, 4);
        w.Add(Primitives.Plane(240)).At(0, -0.01f, 0).Material(ground);   // ground for the far pillars
        // far ~60 m (well outside the near cascade's box), near ~14 m from the camera
        var at = new[] { new Vector3(-4, 0, -46), new Vector3(4, 0, -46), new Vector3(-3, 0, 0), new Vector3(3, 0, 0) };
        env.Sun = new DirectionalLight(-new Vector3(0.6f, 0.6f, 0.2f), new Vector3(1f));   // a lower sun: longer shadows
        for (int i = 0; i < 4; i++) c.SetMatrixAt(i, Matrix4x4.CreateScale(i < 2 ? 2f : 1f) * Matrix4x4.CreateTranslation(at[i]));   // the far ones big
        if (mode == "cfar") c.FarCascadeShadowCount = 2;
        if (mode == "cfar0") c.FarCascadeShadowCount = 0;
        if (mode == "clod") c.ShadowMesh = Geometry.Box(0.15f, 2.5f, 0.15f).Translate(0, 1.25f, 0).ToMesh();
        var n = new SimObject(w.NextId(), "sc_casc"); n.AddComponent(c); w.Add(n);
        return;
    }
    switch (mode)
    {
        case "zero": { var c = Comp(4, 0); c.Count = 4; c.ShadowCount = 0; break; }
        case "only": { var c = Comp(4, 0); c.Count = 0; c.ShadowCount = 4; break; }
        case "prefix": { var c = Comp(4, 0); c.Count = 2; c.ShadowCount = 4; break; }
        case "many":
        {
            if (args.Contains("--serial")) InstancedMeshComponent.ParallelPrepareMin = int.MaxValue;
            var small = Geometry.Box(0.12f, 0.5f, 0.12f).Translate(0, 0.25f, 0).ToMesh();
            var c = new InstancedMeshComponent(small, red, 20000); uint s = 12345;
            for (int i = 0; i < 20000; i++)
            {
                s = s * 1664525u + 1013904223u; float a = (s >> 8) / 16777216f * 6.2831853f;
                c.SetMatrixAt(i, Matrix4x4.CreateScale(0.6f + (i % 7) * 0.1f) * Matrix4x4.CreateRotationY(a) * Matrix4x4.CreateTranslation(-10 + (i % 141) * 0.142f, 0, -8 + (i / 141) * 0.12f));
            }
            var n = new SimObject(w.NextId(), "sc_many"); n.AddComponent(c); w.Add(n);
            break;
        }
        case "attrs":
        {
            var hook = new SurfaceHook("sc_attrs") { Attributes = "vec4 aSeed;", Vertex = "pos.y *= 0.5 + aSeed.x;" };
            var hm = Materials.New("sc_attr", new Color(200, 60, 40)).WithSurfaceHook(hook); hm.CastShadows = true;
            var small = Geometry.Box(0.3f, 1f, 0.3f).Translate(0, 0.5f, 0).ToMesh();
            for (int k = 0; k < 60; k++)
            {
                var c = new InstancedMeshComponent(small, hm, 40);
                var a = c.SetInstanceAttribute("aSeed", 4);
                for (int i = 0; i < 40; i++) { c.SetMatrixAt(i, Matrix4x4.CreateTranslation(-12 + (k % 10) * 2.6f + (i % 8) * 0.3f, 0, -10 + (k / 10) * 3.2f + (i / 8) * 0.4f)); a.Data[i * 4] = (i * 37 % 11) / 11f; }
                a.MarkDirty();
                var n = new SimObject(w.NextId(), "sc_attrs" + k); n.AddComponent(c); w.Add(n);
            }
            break;
        }
        case "mixed": { var a = Comp(2, 0); a.Count = 2; a.ShadowCount = 0; var b = Comp(2, 2); b.Count = 2; break; }
        default: { var c = Comp(4, 0); c.Count = 4; break; }
    }
});

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }

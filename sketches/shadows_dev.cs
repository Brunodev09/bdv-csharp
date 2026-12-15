#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [shadows] development scene for cascaded sun shadows and point-light shadows.
//   dotnet run sketches/shadows_dev.cs -- --shot out.png [--mode csm|point] [--cascades N] [--pcss] [--gl]
using BdvEngine;
using System.Numerics;

string mode = Arg("--mode", "csm");
int cascades = int.Parse(Arg("--cascades", "2"));
bool pcss = args.Contains("--pcss");
Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Ambient = new Vector3(0.18f, 0.2f, 0.24f);
    var sh = env.Shadows;
    sh.Resolution = 2048;
    if (mode == "csm")
    {
        w.Camera.Perspective(55, 0.1f, 400f);
        w.Camera.Position = new Vector3(0, 3.2f, 9); w.Camera.LookAt(new Vector3(0, 0.6f, -8));
        env.Sun = new DirectionalLight(-new Vector3(0.45f, 0.8f, 0.35f), new Vector3(3f, 2.8f, 2.5f));
        sh.Cascades = cascades; sh.MaxDistance = 100; sh.Strength = 1;
        if (pcss) sh.Filter = ShadowFilter.Pcss;
        w.Add(Primitives.Plane(200)).Material(Materials.New("ground", new Color(122, 138, 96)).WithPbr(0, 1));
        int nb = 0;
        void Box(float x, float z, float sx, float sy, float sz, Color c) =>
            w.Add(Geometry.Box(sx, sy, sz).Translate(0, sy / 2, 0)).At(x, 0, z).Material(Materials.New("box" + nb++, c).WithPbr(0, 0.8f));
        Box(-2, 4, 1, 1, 1, new Color(192, 80, 48)); Box(2.2f, 2, 0.6f, 2.5f, 0.6f, new Color(48, 96, 192)); Box(0, -6, 3, 1.5f, 0.5f, new Color(208, 160, 64));
        Box(-6, -20, 2, 4, 2, new Color(128, 128, 128)); Box(5, -35, 3, 6, 3, new Color(144, 144, 112)); Box(-10, -60, 4, 10, 4, new Color(160, 112, 80));
        var post = Materials.New("post", new Color(106, 74, 48)).WithPbr(0, 1);
        var cyl = Primitives.Cylinder(0.15f, 0.2f, 2f, 8);
        for (int i = 0; i < 12; i++) w.Add(cyl).At(-7 + i * 1.3f, 1, -3 - i * 1.6f).Material(post);
    }
    else
    {
        // a room lit by two shadowed point lights
        w.Camera.Perspective(60, 0.05f, 100f);
        w.Camera.Position = new Vector3(0, 2.2f, 5.5f); w.Camera.LookAt(new Vector3(0, 1f, 0));
        env.Sun = new DirectionalLight(new Vector3(0, -1, 0), Vector3.Zero);
        env.Shadows.Enabled = false;
        env.Ambient = new Vector3(0.02f);
        var wall = Materials.New("wall", new Color(200, 190, 170)).WithPbr(0, 0.9f);
        w.Add(Primitives.Plane(12)).Material(wall);
        w.Add(Geometry.Box(12, 4, 0.2f).Translate(0, 2, 0)).At(0, 0, -3).Material(wall);
        w.Add(Geometry.Box(0.2f, 4, 12).Translate(0, 2, 0)).At(-4, 0, 0).Material(wall);
        w.Add(Geometry.Box(0.2f, 4, 12).Translate(0, 2, 0)).At(4, 0, 0).Material(wall);
        w.Add(Geometry.Box(0.8f, 0.8f, 0.8f).Translate(0, 0.4f, 0)).At(-0.8f, 0, -0.5f).Material(Materials.New("box", new Color(200, 90, 50)).WithPbr(0, 0.7f));
        w.Add(Geometry.Box(0.3f, 1.6f, 0.3f).Translate(0, 0.8f, 0)).At(1.1f, 0, -0.2f).Material(Materials.New("col", new Color(70, 110, 200)).WithPbr(0, 0.7f));
        w.Add(Geometry.Box(1.2f, 0.06f, 0.8f)).At(0.2f, 1.25f, -1.4f).Material(Materials.New("shelf", new Color(120, 90, 60)).WithPbr(0, 0.8f));
        var a = w.AddPointLight(new Vector3(-0.2f, 1.1f, 0.6f), new Color(255, 170, 90), 6f, 9f, LightFalloff.Physical);
        var b = w.AddPointLight(new Vector3(2.4f, 2.4f, -1.6f), new Color(150, 180, 255), 5f, 9f, LightFalloff.Physical);
        foreach (var h in new[] { a, b })
        {
            var lc = h.Object.GetComponent<LightComponent>()!;
            lc.CastShadows = true; lc.ShadowNear = 0.05f; lc.ShadowRadius = 2f; lc.SourceRadius = 0.05f;
        }
        if (pcss) env.Shadows.Point.Filter = ShadowFilter.Pcss;
    }
});

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }

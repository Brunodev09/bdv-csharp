#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Spot-light shadows (LightComponent.CastShadows) — the scene of tools/check_spotshadows.cs.
//
//   dotnet run sketches/spotshadow_test.cs -- --shot out.png            two shadowed spots (a box and a hooked, swaying card)
//   dotnet run sketches/spotshadow_test.cs -- --shot out.png --noshadow  the same lights, unshadowed
//   (add --gl for OpenGL; the default backend is WebGPU)
//
// A grey floor, an orange box and a thin card whose surface hook bends it (its shadow must bend too), lit by two
// shadowed spot lights from the left and the right; the sun is black so every shadow comes from the spots.
using BdvEngine;
using System.Numerics;

bool cast = !args.Contains("--noshadow");
Sketch.Run(setup: w =>
{
    w.Camera.Perspective(50);
    w.Camera.Position = new Vector3(0, 5.5f, 7.5f); w.Camera.LookAt(new Vector3(0, 0, 0.3f));
    w.Environment.Sky = new Vector3(0.02f, 0.02f, 0.03f);
    w.Environment.Ambient = new Vector3(0.03f);
    w.Environment.Shadows.Enabled = false;
    w.Environment.Sun = new DirectionalLight(new Vector3(0, -1, 0), Vector3.Zero);

    w.Add(Primitives.Plane(20)).Material(Materials.New("floor", new Color(200, 200, 200)).WithPbr(0, 0.85f));
    w.Add(Primitives.Cube()).At(-0.6f, 0.5f, 0).Material(Materials.New("box", new Color(220, 110, 50)).WithPbr(0, 0.6f));
    // a hooked caster: the hook bends the card in object space, so the spot shadow must follow the bent shape
    var bend = new SurfaceHook("spotgate_bend") { Vertex = "pos.x += pos.y * pos.y * 0.6;" };
    var card = Materials.New("card", new Color(90, 160, 220)).WithPbr(0, 0.6f).WithSurfaceHook(bend).TwoSided();
    w.Add(Geometry.Box(0.08f, 1.6f, 0.9f, 1, 12, 1).Translate(0, 0.8f, 0)).At(1.4f, 0, 0.2f).Material(card);

    var a = w.AddSpotLight(new Vector3(-3.2f, 3.6f, 1.2f), new Vector3(0.2f, 0, -0.2f), new Color(255, 225, 190), intensity: 70, range: 14, angleDeg: 70, penumbra: 0.25f);
    var b = w.AddSpotLight(new Vector3(3.4f, 3.2f, 1.6f), new Vector3(0.4f, 0, 0f), new Color(170, 200, 255), intensity: 45, range: 14, angleDeg: 60, penumbra: 0.3f);
    foreach (var h in new[] { a, b })
    {
        var lc = h.Object.GetComponent<LightComponent>()!;
        lc.CastShadows = cast;
        lc.ShadowResolution = 1024;
    }
    Console.WriteLine($"spotshadow castShadows={cast}");
});

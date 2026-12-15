#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Texture-budget stress scene — the scene of tools/check_samplers.cs (docs/native/materials.md "Texture budget").
//
//   dotnet run sketches/samplers_test.cs -- --shot out.png                 every frame feature on (cascades, point shadows,
//                                                                           two spot shadows, IBL probe, transmission, skinning)
//   dotnet run sketches/samplers_test.cs -- --shot out.png --mode plain    the same materials, no shadows / probe
//   (add --gl for OpenGL; BDV_SAMPLER_REPORT=1 prints every program's sampler count)
//
// Three materials, each on a static sphere and on a skinned column:
//  * "budget": a physical, transmissive material with every base map (colour, normal, ORM, emissive, alpha), separate
//    roughness + metalness maps and three hook samplers — 10 material textures + the full frame's 6 = 16 fragment
//    samplers: GL 4.1's limit, exactly;
//  * "over": every map of the physical model (13) + a hook sampler = 14 material textures + 6 = 20: over GL's 16 (one
//    budget line, its draws skipped, no crash), within WebGPU's (128 textures, 14 + 2 shared samplers = 16);
//  * a plain lit material (the frame's legacy programs).
using BdvEngine;
using System.Numerics;

string mode = Arg("--mode", "full");
bool full = mode == "full";
// --pipeline: render through the frame pipeline (4× MSAA); --grab: its opaque grab on (one capture feeds the glass too);
// --haze: a transparent heat-haze card that samples SceneTextures.Color (a second reader of the same capture)
bool pipeline = args.Contains("--pipeline"), grab = args.Contains("--grab"), haze = args.Contains("--haze");
// --opaque: no transmissive material anywhere (nothing reads an opaque capture unless --haze)
bool opaque = args.Contains("--opaque");
int frame = 0;

Texture Tex(string name, byte r, byte g, byte b, byte a = 255)
{
    var px = new byte[4 * 4 * 4];
    for (int i = 0; i < 16; i++)
    {
        // a 2×2 checker of the colour and a slightly darker twin, so every map visibly samples
        bool odd = ((i & 3) >> 1 ^ (i >> 3)) != 0;
        px[i * 4] = (byte)(odd ? r * 0.85f : r); px[i * 4 + 1] = (byte)(odd ? g * 0.85f : g); px[i * 4 + 2] = (byte)(odd ? b * 0.85f : b); px[i * 4 + 3] = a;
    }
    return Texture.Create(name, 4, 4, px, new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Wrap = TextureWrap.Repeat });
}

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    w.Camera.Perspective(50);
    w.Camera.Position = new Vector3(0, 3.2f, 8.5f);
    w.Camera.LookAt(new Vector3(0, 1.1f, 0));
    env.Sky = new Vector3(0.05f, 0.06f, 0.08f);
    env.Ambient = new Vector3(0.18f, 0.2f, 0.24f);
    env.Sun = new DirectionalLight(Vector3.Normalize(new Vector3(-0.5f, -1f, -0.4f)), new Vector3(2.2f, 2.0f, 1.8f));
    var sh = env.Shadows;
    sh.Enabled = full;
    sh.Cascades = full ? 2 : 0;
    sh.MaxDistance = 30;
    sh.Resolution = 1024;

    if (full)
    {
        var probe = new EnvironmentProbe(64);
        env.SkyGradient.Enabled = true;
        probe.CaptureSky(env);
        env.Ibl.Probe = probe;
        env.Ibl.Intensity = 0.8f;
        // a shadowed point light and two shadowed spots
        var p = w.AddPointLight(new Vector3(1.8f, 2.6f, 1.6f), new Color(255, 190, 120), 6f, 9f, LightFalloff.Physical);
        var plc = p.Object.GetComponent<LightComponent>()!;
        plc.CastShadows = true; plc.ShadowNear = 0.1f;
        env.Shadows.Point.Resolution = 256;
        foreach (var (pos, dir, col) in new[] {
            (new Vector3(-4f, 4f, 2f), new Vector3(0.5f, -0.8f, -0.3f), new Color(200, 220, 255)),
            (new Vector3(4f, 4.5f, 1f), new Vector3(-0.5f, -0.8f, -0.2f), new Color(255, 230, 200)) })
        {
            var s = w.AddSpotLight(pos, dir, col, intensity: 40, range: 14, angleDeg: 55, penumbra: 0.3f);
            var lc = s.Object.GetComponent<LightComponent>()!;
            lc.CastShadows = true; lc.ShadowResolution = 512;
        }
    }

    w.Add(Primitives.Plane(30)).Material(Materials.New("smp_floor", new Color(150, 150, 150)).WithPbr(0, 0.9f));

    // a glass sphere: transmission in the frame for every program, and the opaque capture it refracts
    var glass = Materials.New("smp_glass", Color.White).WithPhysical(0, 0.05f).WithTransmission(1f, thickness: 1f, attenuationColor: new Vector3(0.7f, 0.9f, 1f), attenuationDistance: 2f);
    if (!opaque) w.Add(Geometry.Sphere(0.6f, 48, 24).ToMesh()).At(0, 0.6f, 2.2f).Material(glass);

    // ── the budget material: 16 fragment samplers on GL under every frame feature ──
    var hook3 = new SurfaceHook("smp_hook3")
    {
        Uniforms = "uniform sampler2D uSmpA; uniform sampler2D uSmpB; uniform sampler2D uSmpC;",
        Fragment = "albedo *= texture(uSmpA, uv).rgb * texture(uSmpB, uv).rgb * texture(uSmpC, uv).rgb;",
    };
    Material Budget(string name)
    {
        var m = Materials.New(name, Color.White).WithPhysical(0.1f, 0.45f)
            .WithMaps(Tex(name + "_map", 230, 120, 70), Tex(name + "_nrm", 128, 128, 255), Tex(name + "_orm", 255, 255, 255), Tex(name + "_em", 40, 20, 10))
            .WithAlphaMap(Tex(name + "_alpha", 255, 255, 255))
            .WithTransmission(0.35f, thickness: 0.4f)
            .WithEmissive(new Vector3(1f, 0.5f, 0.2f), 0.4f)
            .WithSurfaceHook(hook3);
        m.RoughnessMap = Tex(name + "_rough", 255, 230, 255);
        m.MetalnessMap = Tex(name + "_metal", 255, 255, 200);
        m.Set("uSmpA", Tex(name + "_a", 255, 240, 220)).Set("uSmpB", Tex(name + "_b", 240, 255, 240)).Set("uSmpC", Tex(name + "_c", 250, 250, 255));
        return m;
    }

    // ── the over-budget material: 14 material textures (20 with the frame's) ──
    var hook1 = new SurfaceHook("smp_hook1") { Uniforms = "uniform sampler2D uSmpD;", Fragment = "albedo *= texture(uSmpD, uv).rgb;" };
    Material Over(string name)
    {
        var m = Materials.New(name, Color.White).WithPhysical(0.2f, 0.4f)
            .WithMaps(Tex(name + "_map", 60, 200, 90), Tex(name + "_nrm", 128, 128, 255), Tex(name + "_orm", 255, 255, 255), Tex(name + "_em", 10, 30, 10))
            .WithAlphaMap(Tex(name + "_alpha", 255, 255, 255))
            .WithClearcoat(0.6f, 0.2f, Tex(name + "_ccn", 128, 128, 255))
            .WithSheen(new Vector3(0.3f, 0.5f, 0.3f), 0.5f)
            .WithIridescence(0.3f)
            .WithTransmission(0.25f, thickness: 0.3f)
            .WithSpecular(0.9f, new Vector3(1f, 1f, 1f), 1.5f)
            .WithEmissive(new Vector3(0.2f, 1f, 0.3f), 0.3f)
            .WithSurfaceHook(hook1);
        m.RoughnessMap = Tex(name + "_rough", 255, 255, 255);
        m.MetalnessMap = Tex(name + "_metal", 255, 255, 255);
        m.ClearcoatMap = Tex(name + "_cc", 255, 255, 255);
        m.SheenMap = Tex(name + "_sheen", 255, 255, 255);
        m.TransmissionMap = Tex(name + "_trans", 255, 255, 255);
        m.SpecularMap = Tex(name + "_spec", 255, 255, 255);
        m.IridescenceMap = Tex(name + "_irid", 255, 128, 255);
        m.Set("uSmpD", Tex(name + "_d", 255, 255, 255));
        return m;
    }

    var budget = Budget("smp_budget");
    var over = Over("smp_over");
    if (opaque) { budget.Transmission = 0f; over.Transmission = 0f; }
    var plain = Materials.New("smp_plain", new Color(120, 140, 210)).WithPbr(0, 0.5f);

    w.Add(Geometry.Sphere(0.75f, 48, 24).ToMesh()).At(-2.4f, 0.75f, 0).Material(budget);
    w.Add(Geometry.Sphere(0.75f, 48, 24).ToMesh()).At(0f, 0.75f, -0.4f).Material(over);
    w.Add(Geometry.Sphere(0.75f, 48, 24).ToMesh()).At(2.4f, 0.75f, 0).Material(plain);

    // skinned columns with the same materials (skinned programs: the joint buffer in the vertex stage)
    var (skinMesh, _) = Column(0.45f, 2.4f, 8);
    float[] xs = { -3.8f, 1.3f, 4.0f };
    int ci = 0;
    foreach (var m in new[] { budget, over, plain })
    {
        float x = xs[ci++];
        MaterialManager.Register(m);
        var node = new SimObject(w.NextId(), "smp_skin_" + m.Name);
        node.Transform.Position = new Vector3(x, 0, -2.6f);
        var j0 = new SimObject(w.NextId(), "j0"); var j1 = new SimObject(w.NextId(), "j1");
        j1.Transform.Position = new Vector3(0, 1.2f, 0);
        node.AddChild(j0); j0.AddChild(j1);
        w.Add(node);
        var skin = Skin.Bind(node, j0, j1);
        node.AddComponent(new SkinnedMeshComponent(skinMesh, m.Name, skin));
        j1.Transform.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f);
        j1.Transform.UseOrientation = true;
    }
    // screen positions (1280×720) of the objects the gate samples
    void Scr(string n, Vector3 p) { var sp = w.Camera.WorldToScreen(p, 1280, 720, out _); Console.WriteLine(System.FormattableString.Invariant($"SCREEN {n} {sp.X:F0} {sp.Y:F0}")); }
    Scr("budget", new Vector3(-2.4f, 0.75f, 0)); Scr("over", new Vector3(0f, 0.75f, -0.4f)); Scr("plain", new Vector3(2.4f, 0.75f, 0));
    Scr("skin_budget", new Vector3(-3.8f, 1.0f, -2.6f)); Scr("skin_over", new Vector3(1.3f, 1.0f, -2.6f)); Scr("skin_plain", new Vector3(4.0f, 1.0f, -2.6f));
    Scr("glass", new Vector3(0, 0.6f, 2.2f));
    if (pipeline)
    {
        env.Pipeline.Enabled = true;
        env.Pipeline.Msaa = 4;
        env.Pipeline.OpaqueGrab = grab;
    }
    if (haze)
    {
        var hz = Materials.Shader("smp_haze", SceneTextures.Glsl + @"
void main() {
    vec2 uv = bdvSceneUv() + vec2(sin(v_worldPos.y * 9.0) * 0.01, 0.0);
    fragColor = vec4(bdvSceneColor(uv) * vec3(1.0, 0.85, 0.7), 1.0);
}", blend: BlendMode.Alpha, doubleSided: true).Set("u_sceneColor", SceneTextures.Color).Set("u_sceneDepth", SceneTextures.Depth);
        w.Add(Primitives.Plane(1.4f)).At(2.4f, 0.9f, 1.6f).RotateEuler(90, 0, 0).Material(hz);
    }
    Console.WriteLine($"samplers_test mode={mode} pipeline={pipeline} grab={grab} haze={haze}");
},
update: (w, dt) =>
{
    frame++;
    if (frame == 4 || frame == 7) Console.WriteLine($"CAPTURES frame={frame} {SceneCaptureStats.Summary()}");
});

static (Mesh Skinned, Mesh Static) Column(float width, float h, int segs)
{
    var src = Geometry.Box(width, h, width, 1, segs, 1).Translate(0, h / 2, 0).ToMesh();
    var v = src.VertexData;
    int n = src.VertexCount;
    var kv = new float[n * Mesh.SkinnedFloatsPerVertex];
    for (int i = 0; i < n; i++)
    {
        for (int k = 0; k < 8; k++) kv[i * 16 + k] = v[i * src.Stride + k];
        float y = v[i * src.Stride + 1];
        float w1 = Math.Clamp((y - h * 0.4f) / (h * 0.4f), 0f, 1f);
        kv[i * 16 + 8] = 0; kv[i * 16 + 9] = 1;
        kv[i * 16 + 12] = 1 - w1; kv[i * 16 + 13] = w1;
    }
    var idx = src.Indices32.Length > 0 ? src.Indices32.ToArray() : src.Indices16.ToArray().Select(x => (uint)x).ToArray();
    return (new Mesh(kv, idx, skinned: true), src);
}

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }

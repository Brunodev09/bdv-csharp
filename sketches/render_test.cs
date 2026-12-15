#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Fixed scene for tools/check_render.cs. Every flag removes exactly one feature so the gate can
// attribute pixel differences to it. Regions (in screen fractions, after the gate's top crop) are
// printed so the gate doesn't hard-code layout.
//   --nocolors --nonormal --noemissive --fewlights --nooverlay --noflame --nobloom --snapshot <png>
using BdvEngine;
using System.Numerics;

bool Flag(string f) => Environment.GetCommandLineArgs().Contains(f);
string? Arg(string f) { var a = Environment.GetCommandLineArgs(); int i = Array.IndexOf(a, f); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

Sketch.Run(title: "render test", setup: w =>
{
    w.Camera.Perspective(fovDegrees: 60);
    w.Camera.Position = new Vector3(0f, 1.6f, 5.2f);
    w.Camera.LookAt(new Vector3(0, 1.0f, 0));
    var env = w.Environment;
    env.Sky = new Vector3(0.01f, 0.01f, 0.015f);
    env.Ambient = new Vector3(0.06f, 0.06f, 0.08f);
    env.AmbientGround = new Vector3(0.015f, 0.012f, 0.01f);
    env.Sun.Color = Vector3.Zero;
    env.Shadows.Enabled = false;
    env.PostFx.Enabled = true;
    env.PostFx.Bloom.Enabled = !Flag("--nobloom");
    env.PostFx.Bloom.Threshold = 1.0f;

    // Wall with an optional normal map (left half of the frame).
    const int N = 128;
    var px = new byte[N * N * 4];
    for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
    {
        float nx = MathF.Sin(x * 0.35f) * 0.7f, ny = MathF.Cos(y * 0.35f) * 0.7f;
        var n = Vector3.Normalize(new Vector3(nx, ny, 1));
        int o = (y * N + x) * 4;
        px[o] = (byte)((n.X * .5f + .5f) * 255); px[o + 1] = (byte)((n.Y * .5f + .5f) * 255); px[o + 2] = (byte)((n.Z * .5f + .5f) * 255); px[o + 3] = 255;
    }
    var wall = Materials.New("rt_wall", new Color(150, 140, 130)).WithPbr(0, 0.6f);
    if (!Flag("--nonormal")) wall.WithMaps(normal: Texture.Create("rt_n", N, N, px, TextureOptions.Data)).WithUv(new Vector2(3, 2));
    w.Add(Primitives.Cube().Mesh, wall).At(-1.6f, 1.4f, -1f).Scale(2.4f, 2.4f, 0.2f);
    w.Add(Primitives.Plane(14).Mesh, Materials.New("rt_floor", new Color(90, 85, 80)).WithPbr(0, 0.9f));
    w.AddPointLight(new Vector3(-1.2f, 2.2f, 0.4f), new Color(255, 230, 200), 10f, 8f, LightFalloff.Physical);

    // Vertex-coloured quad (right of centre).
    var vc = new float[]
    {
        -0.5f, 0, -0.5f, 0, 1, 0, 0, 0, 1, 0.1f, 0.1f, 1,   0.5f, 0, -0.5f, 0, 1, 0, 1, 0, 0.1f, 1, 0.1f, 1,
         0.5f, 0,  0.5f, 0, 1, 0, 1, 1, 0.1f, 0.2f, 1, 1,  -0.5f, 0,  0.5f, 0, 1, 0, 0, 1, 1, 1, 0.1f, 1,
    };
    bool colors = !Flag("--nocolors");
    float[] verts = colors ? vc : vc.Where((_, i) => i % 12 < 8).ToArray();
    w.Add(new Mesh(verts, new ushort[] { 0, 2, 1, 0, 3, 2 }, colors: colors), Materials.New("rt_vc").WithPbr(0, 0.8f).TwoSided())
        .At(1.3f, 1.2f, 0.8f).Scale(1.1f).RotateEuler(1.2f, 0, 0);
    w.AddPointLight(new Vector3(1.3f, 1.8f, 2.0f), new Color(255, 255, 255), 6f, 6f, LightFalloff.Physical);

    // Emissive bar (centre).
    var glow = Materials.New("rt_glow", new Color(20, 20, 20)).WithPbr(0, 0.5f);
    if (!Flag("--noemissive")) glow.WithEmissive(new Vector3(1.0f, 0.6f, 0.2f), 4f);
    w.Add(Primitives.Cube().Mesh, glow).At(0.1f, 0.45f, 0.9f).Scale(0.25f, 0.9f, 0.25f);

    // 24 small lights along the floor front edge (only 4 with --fewlights).
    int count = Flag("--fewlights") ? 4 : 24;
    for (int i = 0; i < count; i++)
        w.AddPointLight(new Vector3(-3.6f + i * 0.31f, 0.12f, 2.6f), new Color(120, 200, 255), 0.5f, 1.4f, LightFalloff.Physical);

    // Additive GLSL flame (upper right).
    if (!Flag("--noflame"))
    {
        var flame = Materials.Shader("rt_flame", fragment: @"
            void main() {
                float d = length(v_uv - 0.5) * 2.0;
                float a = smoothstep(1.0, 0.0, d);
                fragColor = finalColor(vec3(1.0, 0.45, 0.1) * 2.0 * a, a);
            }", blend: BlendMode.Additive, doubleSided: true);
        w.Add(Primitives.Plane(1).Mesh, flame).At(1.9f, 2.4f, -0.5f).RotateEuler(1.5708f, 0, 0).Scale(0.9f);
    }

    // Overlay blade (lower right, camera space).
    if (!Flag("--nooverlay"))
        w.AddOverlay(Primitives.Cube().Mesh, Materials.New("rt_blade", new Color(220, 220, 230)).WithPbr(0.2f, 0.4f))
            .At(0.3f, -0.25f, -0.8f).Scale(0.05f, 0.5f, 0.02f).RotateEuler(0.3f, 0f, -0.5f);

    // Snapshot of a two-object model on a transparent background.
    var snap = Arg("--snapshot");
    if (snap != null)
    {
        var model = new SimObject(w.NextId(), "snap_model");
        var a = new SimObject(w.NextId(), "a"); a.AddComponent(new MeshComponent(Primitives.Sphere(24, 16).Mesh, Materials.New("rt_snap_a", new Color(200, 150, 80)).WithPbr(1f, 0.3f)));
        var b = new SimObject(w.NextId(), "b"); b.AddComponent(new MeshComponent(Primitives.Cube().Mesh, Materials.New("rt_snap_b", new Color(80, 60, 50)).WithPbr(0f, 0.7f)));
        b.Transform.Position = new Vector3(0, -0.7f, 0); b.Transform.Scale = new Vector3(0.4f, 1.2f, 0.4f);
        model.AddChild(a); model.AddChild(b);
        var img = Snapshot.Icon(model, 96, 192);
        Snapshot.SavePng(snap, img, 96, 192);
        int opaque = 0; for (int i = 3; i < img.Length; i += 4) if (img[i] > 128) opaque++;
        bool cornersClear = img[3] == 0 && img[(96 - 1) * 4 + 3] == 0 && img[(191 * 96) * 4 + 3] == 0;
        Console.WriteLine($"SNAPSHOT coverage={opaque / (96f * 192f):F3} corners_clear={cornersClear}");
    }
    Console.WriteLine("RENDERTEST ready");
});

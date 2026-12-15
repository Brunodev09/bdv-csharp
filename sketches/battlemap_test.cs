#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Battlemap presentation gate (Netherreign / Ruinarch look): straight top-down ortho camera
// (BattlemapSettings.FrameCamera), full-res HDR target with depth → ink outlines on height steps,
// top-down AO, painterly grade, and the night overlay fed by LightPool2D light circles.
// Mirrors netherreign's viewer `view=style` calibration scene.
//
//   dotnet run sketches/battlemap_test.cs -- --shot /tmp/bm.png --size 1600x900 --frames 30
//   flags: --night (darkness 0.9 + light circles)  --off (no battlemap pass)  --zoom 56  --gamma22 (old 2.2 output)  --selftest
using BdvEngine;
using System;
using System.Linq;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
bool Has(string f) => cli.Contains(f);
string? Arg(string f) { int i = Array.IndexOf(cli, f); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
static Vector3 Lin(int hex) { float C(int v) { float c = v / 255f; return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f); } return new(C((hex >> 16) & 255), C((hex >> 8) & 255), C(hex & 255)); }
static Color Srgb(int hex) { var v = Lin(hex); return Color.FromFloats(v.X, v.Y, v.Z, 1f); }
float zoom = float.TryParse(Arg("--zoom"), out var zz) ? zz : 56f;
int frames = 0;

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Sky = Lin(0x0a0a0c);
    // three: HemisphereLight(0xf2f0ff, 0x8a8070, 1.55) + DirectionalLight(0xfff2dc, 2.1) from the north-west, high
    env.Ambient = Lin(0xf2f0ff) * (1.55f / MathF.PI);
    env.AmbientGround = Lin(0x8a8070) * (1.55f / MathF.PI);
    var sunDir = -Vector3.Normalize(new Vector3(-0.36f, 1f, -0.26f));
    w.Add(new DirectionalLight(sunDir, Lin(0xfff2dc) * 2.1f));
    env.Fog.Enabled = false;                 // straight-down ortho: distance fog would become a screen gradient
    env.Shadows.Distance = 30f;
    env.Shadows.Resolution = 4096;
    env.Shadows.Strength = 1f;              // three: shadowed = no direct light

    var fx = env.PostFx;
    fx.Enabled = true;
    fx.Tonemap = TonemapMode.Neutral;
    fx.SrgbOutput = !Has("--gamma22");      // three OutputPass: exact sRGB transfer
    fx.Bloom.Mode = BloomMode.Unreal;
    fx.Bloom.Threshold = 1.0f; fx.Bloom.Intensity = 0.48f; fx.Bloom.Radius = 0.4f;
    var bm = fx.Battlemap;
    bm.Enabled = !Has("--off");
    if (Has("--night"))
    {
        bm.Darkness = 0.9f;
        foreach (var (x, z) in new[] { (1.6f, 0.9f), (-4.6f, 3.6f), (-1.4f, -1f) }) bm.Lights.Add(x, z, 3.2f, Lin(0xffc070), 1.1f, 0.3f);
        bm.Lights.Add(14, 0, 3.5f, Lin(0xff60c0), 1f, 0f);
    }

    string M(string n, int hex) { var m = Materials.New(n, Srgb(hex)); m.Roughness = 1f; m.Metallic = 0f; return m.Name; }   // three: MeshStandardMaterial roughness 1
    w.Add(Primitives.Plane(200)).Material(M("grass", 0x7cb83a));
    w.Add(Primitives.Cube()).At(-9, 0.004f, -3).Scale(8f, 0.008f, 6f).Material(M("dirt", 0x8a6a44));
    // open-roof stone house 7×5 with a south door gap
    void Wall(float x, float z, float sx, float sz) => w.Add(Primitives.Cube()).At(x, 0.3f, z).Scale(sx, 0.6f, sz).Material(M("stone", 0x9a9690));
    Wall(0, -2.5f, 7, 0.24f); Wall(-3.5f, 0, 0.24f, 5); Wall(3.5f, 0, 0.24f, 5);
    Wall(-2.15f, 2.5f, 2.7f, 0.24f); Wall(2.15f, 2.5f, 2.7f, 0.24f); Wall(0, -1.25f, 0.24f, 2.5f);
    w.Add(Primitives.Cube()).At(-1.75f, 0.01f, 0).Scale(3.5f, 0.01f, 5f).Material(M("planks", 0x5c5048));
    w.Add(Primitives.Cube()).At(1.75f, 0.01f, 0).Scale(3.5f, 0.01f, 5f).Material(M("flag", 0x8c8882));
    w.Add(Primitives.Cube()).At(-2.75f, 0.15f, -1.45f).Scale(0.9f, 0.3f, 1.5f).Material(M("bedframe", 0x7a5232));
    w.Add(Primitives.Cube()).At(-2.75f, 0.34f, -1.25f).Scale(0.82f, 0.12f, 1f).Material(M("blanket", 0xc8463a));
    w.Add(Primitives.Cylinder(0.48f, 0.48f, 0.08f, 24)).At(1.95f, 0.7f, 1.15f).Material(M("table", 0x9a7048));
    void Tree(float x, float z, float r)
    {
        var rng = new Random((int)(x * 31 + z * 7));
        for (int i = 0; i < 11; i++)
        {
            float a = (float)rng.NextDouble() * MathF.Tau, d = MathF.Sqrt((float)rng.NextDouble()) * r * 0.62f, cr = r * (0.36f + (float)rng.NextDouble() * 0.2f);
            w.Add(Primitives.Icosphere(1f, 2)).At(x + MathF.Cos(a) * d, 1.1f + (1 - d / r) * 0.45f, z + MathF.Sin(a) * d).Scale(cr, cr * 0.8f, cr).Material(M("leaf", 0x5e9a2c));
        }
    }
    Tree(6, -4, 1.5f); Tree(7.5f, 2, 1.3f); Tree(-7, 3.5f, 1.6f); Tree(5, 5.5f, 1f); Tree(-3.5f, -5, 1.2f);
    foreach (var (rx, rz, rs) in new[] { (-6f, -1f, 0.5f), (4.2f, 3.2f, 0.4f), (9f, -1f, 0.55f) })
        w.Add(Primitives.Icosphere(rs, 1)).At(rx, rs * 0.5f, rz).Scale(1f, 0.7f, 1f).Material(M("rock", 0x8e8a86));
    void Villager(float x, float z, int cloth, int hair)
    {
        w.Add(Primitives.Capsule(0.19f * 1.7f, 0.28f * 1.7f, 4, 12)).At(x, 0.55f * 1.7f, z).Scale(1.25f, 1f, 0.85f).Material(M($"cloth{cloth:x}", cloth));
        w.Add(Primitives.Sphere(16, 12)).At(x, 0.98f * 1.7f, z).Scale(0.34f * 1.7f).Material(M("skin", 0xe8b894));
        w.Add(Primitives.Sphere(16, 12)).At(x, 1.0f * 1.7f + 0.02f, z - 0.03f).Scale(0.37f * 1.7f, 0.2f * 1.7f, 0.37f * 1.7f).Material(M($"hair{hair:x}", hair));
    }
    Villager(1.6f, 0.9f, 0x3a6a3a, 0x8a2c1c); Villager(-4.6f, 3.6f, 0x6a3a6a, 0xe0c060); Villager(-1.4f, -1f, 0x2a3a6a, 0x2a2018);
    // corrupted plot with a glowing pool
    w.Add(Primitives.Cube()).At(14, 0.005f, 0).Scale(6f, 0.01f, 6f).Material(M("corrupt", 0x4a3e60));
    var pool = Materials.New("pool", Srgb(0xff3aa8)); pool.Roughness = 1f;
    pool.Emissive = Lin(0xff2a9a) * 1.6f;
    w.Add(Primitives.Cylinder(0.8f, 0.8f, 0.06f, 32)).At(14, 0.06f, 0).Material(pool.Name);
},
update: (w, dt) =>
{
    frames++;
    w.Environment.PostFx.Battlemap.FrameCamera(w.Camera, 2f, 0.5f, zoom * (Gfx.FramebufferWidth / (float)Math.Max(1, Gfx.WindowWidth)), Gfx.FramebufferWidth, Gfx.FramebufferHeight);
    if (Has("--selftest") && frames == 20)
        Console.WriteLine($"battlemap_test: PASS (lights={w.Environment.PostFx.Battlemap.Lights.Count}, ppu={w.Environment.PostFx.Battlemap.PxPerUnit:0.0})");
});

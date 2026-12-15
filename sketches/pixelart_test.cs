#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Pixel-art presentation gate: oblique orthographic camera (PixelArtSettings.FrameCamera), art-resolution
// HDR target with depth outlines + nearest upscale, cel-shaded light (Environment.ToonBands) and the
// Neutral tonemap. Mirrors nova-roma's viewer `view=style&top=1` calibration scene.
//
//   dotnet run sketches/pixelart_test.cs -- --shot /tmp/px.png --size 1920x1080 --frames 30
//   flags: --off (no pixel art)  --notoon  --pan (scroll the camera to check sub-pixel smoothness)
using BdvEngine;
using System;
using System.Linq;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
bool Has(string f) => cli.Contains(f);
static Vector3 Lin(int hex) { float C(int v) { float c = v / 255f; return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f); } return new(C((hex >> 16) & 255), C((hex >> 8) & 255), C(hex & 255)); }
static Color Srgb(int hex) { var v = Lin(hex); return Color.FromFloats(v.X, v.Y, v.Z, 1f); }   // engine colours are linear
Vector3 focus = new(1, 0, 0);
float t = 0;

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Sky = Lin(0x9cb8d0);
    // three: HemisphereLight(0xbcd4ff, 0x6b5a40, 1.1) → irradiance/π, plus a dim room environment
    env.Ambient = Lin(0xbcd4ff) * (1.1f / MathF.PI) + new Vector3(0.2f);   // + three's RoomEnvironment fill
    env.AmbientGround = Lin(0x6b5a40) * (1.1f / MathF.PI) + new Vector3(0.12f);
    var sunDir = -Vector3.Normalize(new Vector3(-0.55f, 0.75f, -0.38f));   // light travels from the north-west
    w.Add(new DirectionalLight(sunDir, Lin(0xfff0d8) * 2.6f));
    env.Shadows.Distance = 24f;
    env.Shadows.Resolution = 2048;
    env.ToonBands = Has("--notoon") ? 0 : 3;

    var fx = env.PostFx;
    fx.Enabled = true;
    fx.Tonemap = TonemapMode.Neutral;
    fx.Bloom.Mode = BloomMode.Unreal;
    fx.Bloom.Threshold = 1.4f; fx.Bloom.Intensity = 0.35f; fx.Bloom.Radius = 0.3f;
    fx.PixelArt.Enabled = !Has("--off");
    fx.Saturation = 1.08f; fx.Vignette = 0.2f;
    if (Has("--outlinedebug")) fx.PixelArt.OutlineShade = Vector3.Zero;

    string M(string n, int hex) => Materials.Standard(n, Srgb(hex));
    w.Add(Primitives.Plane(120)).Material(M("grass", 0x8aa83c));
    w.Add(Primitives.Cylinder(5f, 5f, 0.02f, 9)).At(-6, 0.01f, 3).Material(M("sand", 0xecd08e));
    w.Add(Primitives.Cube()).At(2, 0.012f, 0).Scale(2.2f, 0.02f, 30f).Material(M("path", 0xc9a46a));

    void House(float x, float z)
    {
        w.Add(Primitives.Cube()).At(x, 0.17f, z).Scale(4.9f, 0.35f, 4.3f).Material(M("plinth", 0xb0a48e));
        w.Add(Primitives.Cube()).At(x, 1.3f, z).Scale(4.6f, 2.6f, 4f).Material(M("plaster", 0xf0e4c4));
        w.Add(Primitives.Cone(3.8f, 1.7f, 4)).At(x, 3.45f, z).RotateEuler(0, MathF.PI / 4, 0).Scale(1f, 1f, 0.75f).Material(M("terracotta", 0xc95a30));
        w.Add(Primitives.Cube()).At(x, 0.9f, z + 2.02f).Scale(1f, 1.8f, 0.15f).Material(M("door", 0x4a2a18));
        w.Add(Primitives.Cube()).At(x + 1.4f, 1.6f, z + 2.02f).Scale(0.6f, 0.6f, 0.12f).Material(M("window", 0x3a2a20));
    }
    void Tree(float x, float z, float s)
    {
        w.Add(Primitives.Cylinder(0.18f * s, 0.28f * s, 2.2f * s, 8)).At(x, 1.1f * s, z).Material(M("trunk", 0x7a4a2a));
        (float cx, float cy, float cz, float r)[] cl = { (0, 3.2f, 0, 1.3f), (0.9f, 2.8f, 0.3f, 1f), (-0.9f, 2.9f, 0.2f, 1.05f), (0.3f, 3.9f, -0.2f, 1f), (-0.4f, 2.5f, 0.8f, 0.9f), (0.5f, 2.4f, 0.9f, 0.85f), (0, 2.6f, -0.8f, 1f) };
        foreach (var c in cl) w.Add(Primitives.Icosphere(1f, 2)).At(x + c.cx * s, c.cy * s, z + c.cz * s).Scale(c.r * s, c.r * 0.85f * s, c.r * s).Material(M("leaf", 0x6f9a34));
    }
    void Chibi(float x, float z, int tunic)
    {
        w.Add(Primitives.Capsule(0.28f, 0.4f, 4, 10)).At(x, 0.62f, z).Material(M($"tunic{tunic:x}", tunic));
        w.Add(Primitives.Sphere(14, 10)).At(x, 1.25f, z).Scale(0.6f).Material(M("skin", 0xe8b890));
        w.Add(Primitives.Sphere(14, 8)).At(x, 1.36f, z).Scale(0.64f, 0.45f, 0.64f).Material(M("bronze", 0xc8a040));
        w.Add(Primitives.Cube()).At(x, 1.7f, z).Scale(0.08f, 0.25f, 0.5f).Material(M("crest", 0xb8322a));
        w.Add(Primitives.Cube()).At(x + 0.38f, 0.7f, z + 0.25f).Scale(0.55f, 0.75f, 0.1f).Material(M("shield", 0xb8322a));
    }
    House(-4, -4); House(7, -5);
    Tree(-9, 1, 1); Tree(9, 3, 0.9f); Tree(-2, 5, 0.8f); Tree(12, -2, 1.1f);
    Chibi(1, 2, 0xb8322a); Chibi(3.5f, 1, 0x4a6a9a);
    foreach (var (rx, rz) in new[] { (-7f, 6f), (5f, 6f), (8f, 7f) })
        w.Add(Primitives.Icosphere(0.7f, 1)).At(rx, 0.45f, rz).Scale(1.2f, 0.8f, 1f).Material(M("rock", 0xb0a48e));
},
update: (w, dt) =>
{
    t += (float)dt;
    var f = Has("--pan") ? focus + new Vector3(t * 0.37f, 0, t * 0.21f) : focus;
    var fx = w.Environment.PostFx.PixelArt;
    if (fx.Enabled) fx.FrameCamera(w.Camera, f, 0.055f, MathF.PI / 4, Gfx.FramebufferWidth, Gfx.FramebufferHeight);
    else
    {
        w.Camera.Perspective(40, 1, 400);
        w.Camera.Target = f;
        w.Camera.Position = f + new Vector3(0, MathF.Sin(MathF.PI / 4), MathF.Cos(MathF.PI / 4)) * 40f;
    }
});

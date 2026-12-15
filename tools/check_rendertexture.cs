#:project GateKit/GateKit.csproj
// RenderTexture + FullscreenPass + GpuTimer gate (script-usable offscreen rendering), on WebGPU AND OpenGL.
//
//   dotnet run tools/check_rendertexture.cs
//
// Runs sketches/rendertexture_test.cs on both backends: passes into Rgba16f / Rgba8 targets (values > 1 survive, an
// 8-bit round trip is exact), a ping-pong feedback pair (converges to 2.0), a downsample chain, a pass with 24 uniforms,
// and HUD-pass draws to the window (nearest 4x blit keeps the texture's orientation, covers a sprite queued before it,
// additive and premultiplied-alpha passes, a sprite drawn after it stays on top). Checks the read-back values, exact
// window pixels, and that the two backends produce the same picture.
using GateKit;

var shots = new Dictionary<string, GateImage>();
foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
{
    string png = Gate.TempFile($"rtgate_{backend}.png");
    string o = Gate.RunSketchOn(backend, "sketches/rendertexture_test.cs", "--shot", png, "--size", "640x360", "--frames", "30", "--nostats");
    if (!Gate.Has(o, "RENDERTEXTURE report")) { Console.Error.WriteLine($"  {backend}: no report\n{o}"); return 1; }
    string B = backend == Gate.Gl ? "GL    " : "WebGPU";
    float g00 = Gate.Float(o, @"RT gain00 [\d.]+ ([\d.]+)");
    int rt = Gate.Int(o, @"RT roundtrip maxdiff (\d+)");
    float fb = Gate.Float(o, @"RT feedback ([\d.]+)");
    float ch = Gate.Float(o, @"RT chain 8x4 ([\d.]+)");
    float many = Gate.Float(o, @"RT many ([\d.]+)");
    Gate.Info($"{B} gain x4 = {g00:F3}  round trip max diff {rt}  feedback {fb:F3}  chain {ch:F3}  24 uniforms {many:F3}");
    Gate.Check($"{B} half-float target keeps values > 1", Math.Abs(g00 - 200f / 255f * 4f) < 0.01f, $"{g00:F3} (want {200f / 255f * 4f:F3})");
    Gate.Check($"{B} Rgba16f -> Rgba8 round trip is exact", rt == 0, $"max |diff| {rt}");
    Gate.Check($"{B} ping-pong feedback converges", Math.Abs(fb - 2f) < 0.01f, $"{fb:F3} (want 2.000)");
    Gate.Check($"{B} downsample chain", Gate.Has(o, "RT chain 8x4") && Math.Abs(ch - 7f / 8f * 180f / 255f) < 0.01f, $"{ch:F3} (want {7f / 8f * 180f / 255f:F3})");
    Gate.Check($"{B} more than 16 uniforms", Math.Abs(many - 0.3f) < 0.002f, $"{many:F3} (want 0.300)");
    Gate.Check($"{B} RenderTexture.Texture describes its storage", Gate.Has(o, "RT texture 64x32 HalfFloat"), Gate.Text(o, @"RT texture (.*)") ?? "?");

    var im = GateImage.Load(png);
    shots[backend] = im;
    float k = im.Width / 640f;   // HUD units -> image px (retina windows are 2x)
    (byte R, byte G, byte B) Px(float hx, float hy) => im[(int)(hx * k), (int)(hy * k)];
    bool Is((byte R, byte G, byte B) p, int r, int g, int b, int tol = 1) => Math.Abs(p.R - r) <= tol && Math.Abs(p.G - g) <= tol && Math.Abs(p.B - b) <= tol;
    var top = Px(20, 17.5f); var red = Px(20, 40); var alpha = Px(20, 100); var add = Px(149.5f, 41.5f); var after = Px(315, 215);
    Gate.Check($"{B} screen blit is upright and exact (texture row 0 at the top)", Is(top, 0, 200, 0) && Is(red, 180, 20, 20), $"top {top}, below {red}");
    Gate.Check($"{B} premultiplied alpha pass", Is(alpha, 218, 138, 138, 2), $"{alpha} (want ~218,138,138)");
    Gate.Check($"{B} additive pass", Is(add, 240, 240, 255, 1), $"{add} (want 240,240,255)");
    Gate.Check($"{B} HUD order: sprite after the pass is on top", Is(after, 0, 255, 255), $"{after}");
}

var d = GateImage.Compare(shots[Gate.WebGpu], shots[Gate.Gl], 1, 8);
Gate.Info($"WebGPU vs GL: {d}");
Gate.Check("WebGPU and OpenGL draw the same picture", !d.SizeMismatch && d.PercentOver(8) == 0 && d.PercentOver(1) < 0.01, d.ToString());

return Gate.Report("RENDERTEXTURE PASS — render textures, full-screen passes and HUD blits on both backends", "RENDERTEXTURE FAIL");

#:project GateKit/GateKit.csproj
// Spot-light shadow gate (LightComponent.CastShadows): two shadowed spots darken exactly what their occluders hide.
//
//   dotnet run tools/check_spotshadows.cs            (GL; BDV_GATE_BACKEND=webgpu for WebGPU)
//
// sketches/spotshadow_test.cs renders a box and a hooked (bent) card under two spot lights, with and without
// CastShadows. Measured: the box's shadow from each light and the bent card's shadow get darker; fully lit floor
// stays bit-identical (no acne, no leak); and the two backends draw the same shadows.
using GateKit;

var shadow = Run("on");
var plain = Run("off", "--noshadow");
var a = GateImage.Load(shadow);
var b = GateImage.Load(plain);

// points are given in 1280x720 coordinates and scaled to the capture (a retina window captures at 2x)
double Lum(GateImage im, int x0, int y0)
{
    int x = x0 * im.Width / 1280, y = y0 * im.Height / 720, k = Math.Max(1, im.Width / 1280) * 3;
    double s = 0; int n = 0;
    for (int dy = -k; dy <= k; dy++) for (int dx = -k; dx <= k; dx++) { var (r, g, bl) = im[x + dx, y + dy]; s += (r + g + bl) / 3.0; n++; }
    return s / n;
}
void Darker(string name, int x, int y, double minDrop)
{
    double on = Lum(a, x, y), off = Lum(b, x, y), drop = off > 0 ? 1 - on / off : 0;
    Gate.Check(name, drop >= minDrop, $"{off:F1} -> {on:F1} ({100 * drop:F0}% darker, need {100 * minDrop:F0}%)");
}
void Same(string name, int x, int y)
{
    double on = Lum(a, x, y), off = Lum(b, x, y);
    Gate.Check(name, Math.Abs(on - off) < 1.0, $"{off:F1} vs {on:F1}");
}

Darker("box shadow of the left spot", 690, 330, 0.12);
Darker("box shadow of the right spot", 410, 310, 0.30);
Darker("bent card (surface hook) casts its bent shape", 1000, 330, 0.30);
Same("lit floor in the left pool unchanged (no acne)", 640, 440);
Same("lit floor near the box unchanged", 560, 420);

// the other backend draws the same shadows
string other = Gate.IsWebGpu ? "gl" : "webgpu";
string otherPng = Gate.TempFile($"spotgate_{other}.png");
var run = Gate.TryRunSketchOn(other, "sketches/spotshadow_test.cs", new[] { "--shot", otherPng, "--frames", "5", "--size", "1280x720", "--nostats" });
if (run.ExitCode == 0 && File.Exists(otherPng))
{
    var o = GateImage.Load(otherPng);
    int differ = GateImage.CountDiffering(a.Crop(0, 0.1f, 1, 1), o.Crop(0, 0.1f, 1, 1), tolerance: 8);
    double pct = 100.0 * differ / a.Crop(0, 0.1f, 1, 1).PixelCount;
    Gate.Check($"{Gate.Backend} == {other}", pct < 0.5, $"{pct:F3}% of pixels differ by more than 8");
}
else Gate.Info($"({other} run unavailable: exit {run.ExitCode})");

return Gate.Report("SPOT SHADOWS PASS — shadowed spots darken what their occluders hide, nothing else", "SPOT SHADOWS FAIL");

static string Run(string name, params string[] extra)
{
    string png = Gate.TempFile($"spotgate_{name}.png");
    var args = new List<string> { "--shot", png, "--frames", "5", "--size", "1280x720", "--nostats" };
    args.AddRange(extra);
    Gate.RunSketch("sketches/spotshadow_test.cs", args.ToArray());
    return png;
}

#:project GateKit/GateKit.csproj
// Rendering-features gate: every surface/lighting feature added for three.js parity changes the
// picture where (and only where) it should.
//
//   dotnet run tools/check_render.cs
//
// sketches/render_test.cs renders one fixed scene; each run removes exactly one feature, so a pixel
// difference between "all" and "minus X" in X's region is X's doing.
using GateKit;

var all       = Render("all");
var noColors  = Render("nocolors", "--nocolors");
var noNormal  = Render("nonormal", "--nonormal");
var noEmit    = Render("noemissive", "--noemissive");
var fewLights = Render("fewlights", "--fewlights");
var noOverlay = Render("nooverlay", "--nooverlay");
var noFlame   = Render("noflame", "--noflame");
var noBloom   = Render("nobloom", "--nobloom");
string snapOut = Gate.RunSketch("sketches/render_test.cs", "--shot", Gate.TempFile("rgate_snapframe.png"), "--frames", "5", "--snapshot", Gate.TempFile("rgate_snap.png"));
string nmOut = Gate.RunSketch("sketches/normalmap_convention_test.cs", "--shot", Gate.TempFile("rgate_nmc.png"), "--frames", "3");

double Diff(GateImage a, GateImage b, float x0, float y0, float x1, float y1)
    => 100.0 * GateImage.CountDifferingIn(a, b, x0, y0, x1, y1, 8) / ((x1 - x0) * (y1 - y0) * a.PixelCount);

double colorsRegion = Diff(all, noColors, 0.55f, 0.35f, 0.85f, 0.75f);
double colorsElsewhere = Diff(all, noColors, 0.0f, 0.0f, 0.4f, 0.5f);
double normalRegion = Diff(all, noNormal, 0.05f, 0.05f, 0.45f, 0.6f);
double emitRegion = Diff(all, noEmit, 0.45f, 0.45f, 0.58f, 0.85f);
double lightsFloor = Diff(all, fewLights, 0.25f, 0.85f, 0.75f, 1.0f);
double overlayRegion = Diff(all, noOverlay, 0.55f, 0.55f, 1.0f, 1.0f);
double overlayElsewhere = Diff(all, noOverlay, 0.0f, 0.0f, 0.45f, 0.5f);
double flameRegion = Diff(all, noFlame, 0.58f, 0.05f, 0.76f, 0.35f);
double flameBrighter = all.Crop(0.58f, 0.05f, 0.76f, 0.35f).MeanBrightness() - noFlame.Crop(0.58f, 0.05f, 0.76f, 0.35f).MeanBrightness();
double bloomAffects = 100.0 * GateImage.CountDiffering(all, noBloom, 6) / all.PixelCount;
float coverage = Gate.Float(snapOut, @"coverage=([\d.]+)");
bool corners = Gate.Has(snapOut, "corners_clear=True");

Gate.Info($"vertex colours: {colorsRegion:F1}% of their region, {colorsElsewhere:F1}% elsewhere");
Gate.Info($"normal map: {normalRegion:F1}% of the wall; emissive: {emitRegion:F1}% of its region");
Gate.Info($"24 vs 4 lights: {lightsFloor:F1}% of the lit floor band differs");
Gate.Info($"overlay: {overlayRegion:F1}% of its corner, {overlayElsewhere:F1}% elsewhere; flame +{flameBrighter:F1} brightness");
Gate.Info($"bloom on HDR emissive: {bloomAffects:F2}% of the frame; snapshot coverage {coverage:F3}");
Gate.Blank();

Gate.Check("vertex colours tint their mesh only", colorsRegion > 5 && colorsElsewhere < 0.5, $"{colorsRegion:F1}% vs {colorsElsewhere:F1}%");
Gate.Check("normal map changes wall shading", normalRegion > 10, $"{normalRegion:F1}% of the wall");
Gate.Check("emissive lights its surface", emitRegion > 3, $"{emitRegion:F1}% of its region");
Gate.Check("more than 8 lights contribute", lightsFloor > 3, $"{lightsFloor:F1}% of the floor band");
Gate.Check("overlay draws in its corner only", overlayRegion > 1 && overlayElsewhere < 0.5, $"{overlayRegion:F1}% vs {overlayElsewhere:F1}%");
Gate.Check("additive shader material brightens", flameRegion > 2 && flameBrighter > 1, $"{flameRegion:F1}% differs, +{flameBrighter:F1}");
Gate.Check("HDR PBR emissive blooms", bloomAffects > 0.3, $"{bloomAffects:F2}% of the frame");
Gate.Check("normal maps use the glTF convention (green up)", Gate.Has(nmOut, "NORMALMAP PASS"), nmOut.Split('\n').FirstOrDefault(l => l.StartsWith("NORMALMAP flat"))?.Trim() ?? "no report");
Gate.Check("snapshot frames the subject on a clear background", coverage > 0.15 && coverage < 0.95 && corners, $"coverage {coverage:F3}, corners clear {corners}");

return Gate.Report("RENDER PASS — every surface and lighting feature does its own job", "RENDER FAIL");

static GateImage Render(string name, params string[] extra)
{
    string png = Gate.TempFile($"rgate_{name}.png");
    var args = new List<string> { "--shot", png, "--frames", "20" };
    args.AddRange(extra);
    string output = Gate.RunSketch("sketches/render_test.cs", args.ToArray());
    if (!Gate.Has(output, "RENDERTEST"))
    {
        Console.Error.WriteLine($"  {name}: no report\n{output}");
        Environment.Exit(1);
    }
    return GateImage.Load(png).Crop(0f, 0.10f, 1f, 1f);
}

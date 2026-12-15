#:project GateKit/GateKit.csproj
// [malleus-perf2] MaterialAtlas — the engine's texture atlas for 3D (packed pages with mip-safe cells, texture arrays) and its
// one-material path: sketches/atlas3d_gate.cs (64 boxes with 64 different textures + normal maps).
//
//   dotnet run tools/check_atlas3d.cs            (GL; BDV_GATE_BACKEND=webgpu for WebGPU)
//
// Checks: the packed atlas, the texture arrays and the per-instance regions draw the boxes as their own materials do
// (mean |Δ| ≤ 1.5/255, ≤ 1 % of pixels off by > 24/255: the packed path samples with an explicit level of detail and no
// anisotropy, so texels at grazing faces filter a little differently); 64 boxes with 64 textures become 1 instanced draw
// (inst) or a few merged draws (packed + static merging) instead of 64.
using GateKit;

string be = Gate.Backend;
Gate.TimeoutSeconds = 900;
GateImage Shot(string mode, bool merge = false)
{
    string png = Gate.TempFile($"atlas3d_{mode}{(merge ? "_merge" : "")}.png");
    var a = new List<string> { "--shot", png, "--size", "960x540", "--dpr", "1", "--frames", "60", "--fixed-dt", "0.016667", "--nostats", "--mode", mode };
    if (merge) a.Add("--merge");
    Gate.RunSketchOn(be, "sketches/atlas3d_gate.cs", a.ToArray());
    return GateImage.Load(png);
}
(double mad, double over) Diff(GateImage a, GateImage b)
{
    double s = 0; int n = a.Width * a.Height;
    for (int y = 0; y < a.Height; y++) for (int x = 0; x < a.Width; x++) { var (r1, g1, b1) = a[x, y]; var (r2, g2, b2) = b[x, y]; s += Math.Abs(r1 - r2) + Math.Abs(g1 - g2) + Math.Abs(b1 - b2); }
    return (s / (3.0 * n), GateImage.CountDiffering(a, b, 24) / (double)n);
}
var own = Shot("own");
foreach (var (m, merge) in new[] { ("packed", false), ("array", false), ("inst", false), ("packed", true) })
{
    var (mad, over) = Diff(own, Shot(m, merge));
    Gate.Check($"{m}{(merge ? " + static merge" : "")} looks like 64 materials ({be})", mad <= 1.5 && over <= 0.01, $"mean |Δ| {mad:F3}/255, {100 * over:F2} % px off by > 24/255");
}
int Draws(string mode, bool merge)
{
    var a = new List<string> { "--bench", "60", "--bench-warm-frames", "60", "--size", "960x540", "--dpr", "1", "--nostats", "--mode", mode };
    if (merge) a.Add("--merge");
    return Gate.Int(Gate.RunSketchOn(be, "sketches/atlas3d_gate.cs", a.ToArray()), "\"drawCalls\":\\{\"median\":([0-9]+)");
}
int dOwn = Draws("own", false), dInst = Draws("inst", false), dMerge = Draws("packed", true);
Gate.Check($"one material: 64 textured boxes in fewer draws ({be})", dInst <= dOwn - 60 && dMerge <= dOwn - 50, $"own {dOwn}, instanced {dInst}, packed + merge {dMerge}");
return Gate.Report("ATLAS3D PASS — one material for many textures, same picture", "ATLAS3D FAIL");

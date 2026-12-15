#:project GateKit/GateKit.csproj
// [malleus-perf2] Solid program variants (no alpha-cutoff discard for materials that never cut) and cutout-last ordering:
// the picture with and without them. Scene: sketches/staticmerge_gate.cs (576 props of 3 opaque materials, a cutout and a
// hooked material, a cascaded sun, spinning boxes), frame 90 at a fixed time step.
//
//   dotnet run tools/check_solid.cs            (BDV_GATE_BACKEND=webgpu for WebGPU)
//
// Checks: solid programs on vs off — visually identical (≤ 0.05 % of pixels off by > 8/255, mean |Δ| ≤ 0.05/255: Metal compiles
// the discard-free program with its own rounding); cutout-last on vs off — pixel-identical; the run-to-run floor (off vs off).
using GateKit;

string be = Gate.Backend;
Gate.TimeoutSeconds = 900;
GateImage Shot(string tag, string solid, string cutout)
{
    Environment.SetEnvironmentVariable("BDV_SOLID_PROGRAMS", solid);
    Environment.SetEnvironmentVariable("BDV_CUTOUT_LAST", cutout);
    string png = Gate.TempFile($"solid_{tag}.png");
    Gate.RunSketchOn(be, "sketches/staticmerge_gate.cs", "--shot", png, "--size", "960x540", "--dpr", "1", "--frames", "90", "--fixed-dt", "0.016667", "--nostats");
    return GateImage.Load(png);
}
(double mad, int n8, int n0) Diff(GateImage a, GateImage b)
{
    double s = 0;
    for (int y = 0; y < a.Height; y++) for (int x = 0; x < a.Width; x++) { var (r1, g1, b1) = a[x, y]; var (r2, g2, b2) = b[x, y]; s += Math.Abs(r1 - r2) + Math.Abs(g1 - g2) + Math.Abs(b1 - b2); }
    return (s / (3.0 * a.Width * a.Height), GateImage.CountDiffering(a, b, 8), GateImage.CountDiffering(a, b, 0));
}
var off = Shot("off", "0", "0");
var off2 = Shot("off2", "0", "0");
var solid = Shot("solid", "1", "0");
var cut = Shot("cutlast", "0", "1");
int n = off.Width * off.Height;
var f = Diff(off, off2);
Gate.Info($"off vs off again: {f.n0} px differ (run-to-run floor)");
var d = Diff(off, solid);
Gate.Check($"solid programs: visually identical ({be})", d.n8 <= n * 0.0005 && d.mad <= 0.05, $"{d.n0} px differ ({100.0 * d.n0 / n:F3} %), {d.n8} by > 8/255, mean |Δ| {d.mad:F4}/255");
var c = Diff(off, cut);
Gate.Check($"cutout last: pixel-identical ({be})", c.n0 <= f.n0, $"{c.n0} px differ (floor {f.n0})");
return Gate.Report("SOLID PASS — discard-free programs and cutout-last keep the picture", "SOLID FAIL");

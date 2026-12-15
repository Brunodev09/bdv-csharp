#:project GateKit/GateKit.csproj
// [malleus-perf2] Automatic static merging by material (WorldEnvironment.StaticMerge, opt-in): sketches/staticmerge_gate.cs.
//
//   dotnet run tools/check_staticmerge.cs            (GL; BDV_GATE_BACKEND=webgpu for WebGPU)
//
// Checks: the merged picture is visually identical to the one-by-one picture (a fixed-dt frame 90, after the props have
// been still for 30 frames: pixels differing by more than 8/255 ≤ 0.2 %, mean absolute difference ≤ 0.1 / 255 — the merged
// vertices are transformed on the CPU, so edges may move by a pixel); the spinning boxes (they move) and the hooked material
// (vertex hook, not StaticMergeable) stay one by one; repeated (mesh, material) pairs keep instancing; draw calls drop.
using GateKit;

string be = Gate.Backend;
Gate.TimeoutSeconds = 900;
string Shot(bool merge, string tag)
{
    string png = Gate.TempFile($"staticmerge_{tag}.png");
    var a = new List<string> { "--shot", png, "--size", "960x540", "--dpr", "1", "--frames", "90", "--fixed-dt", "0.016667", "--nostats" };
    if (merge) a.Add("--merge");
    Gate.RunSketchOn(be, "sketches/staticmerge_gate.cs", a.ToArray());
    return png;
}
var off = GateImage.Load(Shot(false, "off"));
var off2 = GateImage.Load(Shot(false, "off2"));
var on = GateImage.Load(Shot(true, "on"));
int n = off.Width * off.Height;
int selfDiff = GateImage.CountDiffering(off, off2, 0);
int diff8 = GateImage.CountDiffering(off, on, 8), diff0 = GateImage.CountDiffering(off, on, 0);
double mad = 0; for (int y = 0; y < off.Height; y++) for (int x = 0; x < off.Width; x++) { var (r1, g1, b1) = off[x, y]; var (r2, g2, b2) = on[x, y]; mad += Math.Abs(r1 - r2) + Math.Abs(g1 - g2) + Math.Abs(b1 - b2); }
mad /= 3.0 * n;
Gate.Info($"off vs off again: {selfDiff} px differ (run-to-run noise)");
Gate.Check($"merged picture visually identical to one-by-one ({be})", diff8 <= n * 0.002 && mad <= 0.1,
    $"{diff0} px differ at all ({100.0 * diff0 / n:F3} %), {diff8} by > 8/255 ({100.0 * diff8 / n:F3} %), mean |Δ| {mad:F4}/255");
int Draws(bool merge)
{
    var a = new List<string> { "--bench", "120", "--bench-warm-frames", "60", "--size", "960x540", "--dpr", "1", "--nostats" };
    if (merge) a.Add("--merge");
    var outp = Gate.RunSketchOn(be, "sketches/staticmerge_gate.cs", a.ToArray());
    return Gate.Int(outp, "\"drawCalls\":\\{\"median\":([0-9]+)");
}
int dOff = Draws(false), dOn = Draws(true);
Gate.Check($"draw calls drop with merging ({be})", dOn < dOff / 2, $"{dOff} → {dOn}");
return Gate.Report("STATICMERGE PASS — merged static meshes draw the same picture in fewer calls", "STATICMERGE FAIL");

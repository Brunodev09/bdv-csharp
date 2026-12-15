#:project GateKit/GateKit.csproj
// [malleus-flora] InstancedMeshComponent.ShadowCount — the shadow passes draw [0, ShadowCount), the colour passes
// [0, Count) (three.js swaps InstancedMesh.count in onBeforeShadow; MALLEUS trees cast LOD1 shadows for LOD0 trees and
// keep far pools out of the shadow map). Scenes: sketches/shadowcount_gate.cs (4 red pillars under the sun).
//
//   dotnet run tools/check_shadowcount.cs            (GL; BDV_GATE_BACKEND=webgpu or -- --webgpu for WebGPU)
// Also: the parallel staging of big instance uploads [malleus-flora] renders exactly what the serial path renders.
//
// Measured on each render: red pixels (pillars drawn) and shadowed ground pixels (darker than the same view rendered
// without shadows, not red). default = 4 drawn + 4 shadows; zero = 4 drawn, no shadow; only = nothing drawn, the same
// shadows; prefix = half the pillars, all shadows; mixed (two components sharing mesh + material, one casting) = all
// pillars, half the shadows — i.e. the two are not auto-batched into one instanced draw.
using GateKit;

string be = Gate.Backend;
Gate.TimeoutSeconds = 900;   // a loaded machine (many agents) builds + boots a sketch slowly
string Shot(string mode, bool sh, bool serial = false)
{
    string png = Gate.TempFile($"shadowcount_{mode}_{(sh ? "on" : "off")}{(serial ? "_serial" : "")}.png");
    var a = new List<string> { "--shot", png, "--size", "640x360", "--dpr", "1", "--frames", "4", "--nostats", "--mode", mode };
    if (!sh) a.Add("--noshadow");
    if (serial) a.Add("--serial");
    Gate.RunSketchOn(be, "sketches/shadowcount_gate.cs", a.ToArray());
    return png;
}
static bool Red(GateImage im, int x, int y) { var (r, g, b) = im[x, y]; return r > 90 && r > g * 2 && r > b * 2; }
static int Lum(GateImage im, int x, int y) { var (r, g, b) = im[x, y]; return (r * 3 + g * 6 + b) / 10; }

var refOff = GateImage.Load(Shot("default", false));
var modes = new[] { "default", "zero", "only", "prefix", "mixed" };
var red = new Dictionary<string, int>(); var shadow = new Dictionary<string, bool[]>(); var shadowN = new Dictionary<string, int>();
foreach (var m in modes)
{
    var im = GateImage.Load(Shot(m, true));
    int w = im.Width, h = im.Height, nr = 0, ns = 0; var mask = new bool[w * h];
    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
        {
            if (Red(im, x, y)) { nr++; continue; }
            if (Red(refOff, x, y)) continue;   // where the default view has a pillar (its shadow is hidden there)
            if (Lum(im, x, y) < Lum(refOff, x, y) - 18) { mask[y * w + x] = true; ns++; }
        }
    red[m] = nr; shadow[m] = mask; shadowN[m] = ns;
    Gate.Info($"{m}: {nr} red px (pillars), {ns} shadowed ground px");
}
double Iou(bool[] a, bool[] b) { int i = 0, u = 0; for (int k = 0; k < a.Length; k++) { if (a[k] && b[k]) i++; if (a[k] || b[k]) u++; } return u == 0 ? 1 : (double)i / u; }
int D = shadowN["default"], R = red["default"];
Gate.Check("default: pillars drawn and casting", R > 2000 && D > 2000, $"{R} red px, {D} shadow px");
Gate.Check("zero: drawn, casts nothing (ShadowCount 0)", red["zero"] > R * 0.95 && shadowN["zero"] < D * 0.02, $"{red["zero"]} red px, {shadowN["zero"]} shadow px");
Gate.Check("only: nothing drawn, the same shadows (shadow-only caster)", red["only"] < 20 && Iou(shadow["only"], shadow["default"]) > 0.9, $"{red["only"]} red px, shadow IoU {Iou(shadow["only"], shadow["default"]):F3}");
Gate.Check("prefix: draws [0, Count), casts [0, ShadowCount)", red["prefix"] > R * 0.35 && red["prefix"] < R * 0.65 && Iou(shadow["prefix"], shadow["default"]) > 0.9,
    $"{red["prefix"]} red px ({100.0 * red["prefix"] / R:F0}% of default), shadow IoU {Iou(shadow["prefix"], shadow["default"]):F3}");
Gate.Check("mixed: per-component shadow ranges survive auto-batching", red["mixed"] > R * 0.95 && shadowN["mixed"] > D * 0.3 && shadowN["mixed"] < D * 0.7,
    $"{red["mixed"]} red px, {shadowN["mixed"]} shadow px ({100.0 * shadowN["mixed"] / D:F0}% of default)");
// the parallel staging of big uploads (≥ InstancedMeshComponent.ParallelPrepareMin) draws exactly what the serial path draws
var par = GateImage.Load(Shot("many", true)); var ser = GateImage.Load(Shot("many", true, serial: true));
int diffPx = GateImage.CountDiffering(par, ser, 0); int manyRed = 0; for (int y = 0; y < par.Height; y++) for (int x = 0; x < par.Width; x++) if (Red(par, x, y)) manyRed++;
Gate.Check("many (20 000 instances): parallel staging == serial staging", diffPx == 0 && manyRed > 5000, $"{diffPx} px differ, {manyRed} red px");
// [malleus-flora] RhiGl: re-pointing an unchanged vertex attribute no longer bumps the vertex array (whose WebGPU layout was
// rebuilt on every draw of a mesh with per-instance custom attributes: lists, closures and key strings per draw)
{
    var outp = Gate.RunSketchOn(be, "sketches/shadowcount_gate.cs", "--mode", "attrs", "--bench", "240", "--size", "640x360", "--dpr", "1", "--nostats");
    float kb = Gate.Float(outp, "\"allocKBPerFrame\":([0-9.]+)");
    int draws = Gate.Int(outp, "\"drawCalls\":\\{\"median\":([0-9]+)");
    Gate.Check($"attrs: 60 instanced components with custom per-instance attributes draw without garbage ({be})", kb < 8, $"{kb:F1} KB allocated per frame, {draws} draws");
}
// [malleus-fixes] per-cascade casters (MALLEUS full flora shadows): FarCascadeShadowCount and ShadowMesh, two sun cascades;
// shadowed ground px counted in the upper half of the image (the far pillars, cascade 1) and the lower half (cascade 0)
{
    var off = GateImage.Load(Shot("cdefault", false));
    (int Near, int Far, int Red) Count(string m)
    {
        var im = GateImage.Load(Shot(m, true)); int n = 0, f = 0, r = 0;
        for (int y = 0; y < im.Height; y++) for (int x = 0; x < im.Width; x++)
            {
                if (Red(im, x, y)) { r++; continue; }
                if (Red(off, x, y)) continue;
                if (Lum(im, x, y) < Lum(off, x, y) - 18) { if (y < im.Height * 0.5) f++; else n++; }
            }
        Gate.Info($"{m}: near shadow px {n}, far shadow px {f}, red px {r}");
        return (n, f, r);
    }
    var d = Count("cdefault"); var f2 = Count("cfar"); var f0 = Count("cfar0"); var lod = Count("clod");
    Gate.Check("cascades: near and far pillars cast", d.Near > 300 && d.Far > 50, $"near {d.Near}, far {d.Far} shadow px");
    Gate.Check("FarCascadeShadowCount 2 (far pillars first): the same shadows", Math.Abs(f2.Near - d.Near) <= d.Near * 0.02 && Math.Abs(f2.Far - d.Far) <= d.Far * 0.05 + 4, $"near {f2.Near} / {d.Near}, far {f2.Far} / {d.Far}");
    Gate.Check("FarCascadeShadowCount 0: the far cascade casts nothing, the near one all", f0.Far < d.Far * 0.1 && f0.Near > d.Near * 0.95 && f0.Red > d.Red * 0.95, $"far {f0.Far} / {d.Far}, near {f0.Near} / {d.Near}, red {f0.Red}");
    Gate.Check("ShadowMesh from cascade 1: thin far shadows, near ones unchanged", lod.Far < d.Far * 0.6 && lod.Far > 0 && Math.Abs(lod.Near - d.Near) <= d.Near * 0.02, $"far {lod.Far} / {d.Far}, near {lod.Near} / {d.Near}");
}
return Gate.Report("SHADOWCOUNT PASS — instanced shadow ranges independent of the drawn range", "SHADOWCOUNT FAIL");

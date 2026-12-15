#:project GateKit/GateKit.csproj
// Render-parity gate: the renderer features added to match three.js r186 (Snapshot alpha + in-shader output,
// material.side + transparent two-pass, receiveShadow / castShadow, float colours, data textures + sub-updates,
// draw range, PCFShadowMap + normalBias), each diffed against a real three.js render of the same scene, plus the
// engine-only checks (skinned transparent sort, texture arrays / in-place updates, hidden-subtree cost).
//
//   dotnet run tools/check_parity.cs
//
// sketches/parity_test.cs renders the scenes; the three.js references (tools/baselines/three/render_*.png) come from
// threejs-ref/pages/render_*.js (node shot.mjs "http://localhost:5310/?page=render_<scene>&aa=0" … --w=1600 --h=900).
using GateKit;

string tmp = Path.Combine(Path.GetTempPath(), "bdv_parity");
Directory.CreateDirectory(tmp);
string Ref(string name) => Path.Combine(Gate.Root, "tools", "baselines", "three", $"render_{name}.png");

string Run(string tag, params string[] args)
{
    var a = new List<string> { "--offscreen", "--dpr", "1", "--size", "1600x900", "--nostats", "--frames", "4", "--shot", Path.Combine(tmp, tag + ".png") };
    a.AddRange(args);
    string o = Gate.RunSketch("sketches/parity_test.cs", a.ToArray());
    if (!Gate.Has(o, "PARITY")) { Console.Error.WriteLine($"  {tag}: no report\n{o}"); Environment.Exit(1); }
    return o;
}
GateImage Img(string tag) => GateImage.Load(Path.Combine(tmp, tag + ".png"));

// mean / max |Δ| over all three channels
(double mean, int max) Diff(GateImage a, GateImage b)
{
    long sum = 0; int max = 0;
    for (int y = 0; y < a.Height; y++)
        for (int x = 0; x < a.Width; x++)
        {
            var p = a[x, y]; var q = b[x, y];
            int d0 = Math.Abs(p.R - q.R), d1 = Math.Abs(p.G - q.G), d2 = Math.Abs(p.B - q.B);
            sum += d0 + d1 + d2; max = Math.Max(max, Math.Max(d0, Math.Max(d1, d2)));
        }
    return (sum / (3.0 * a.PixelCount), max);
}
static double L((byte R, byte G, byte B) p) => 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B;
string Fmt((double mean, int max) d) => $"mean {d.mean:F2} max {d.max}";

// ── 1. Snapshot alpha + Display output vs a three.js portrait renderer ──
string aNew = Run("alpha", "--scene", "alpha", "--out", Path.Combine(tmp, "alpha_panels.png"));
string aOld = Run("alpha_legacy", "--scene", "alpha", "--legacy", "--out", Path.Combine(tmp, "alpha_panels_legacy.png"));
var tsAlpha = GateImage.Load(Ref("alpha_panels"));
var dAlpha = Diff(tsAlpha, GateImage.Load(Path.Combine(tmp, "alpha_panels.png")));
var dAlphaOld = Diff(tsAlpha, GateImage.Load(Path.Combine(tmp, "alpha_panels_legacy.png")));
int paneNew = Gate.Int(aNew, @"pane=(\d+)"), paneOld = Gate.Int(aOld, @"pane=(\d+)"), opaque = Gate.Int(aNew, @"opaque=(\d+)");

// ── 2. material.side + three's transparent two-pass ──
Run("side", "--scene", "side"); Run("side_legacy", "--scene", "side", "--legacy");
var tsSide = GateImage.Load(Ref("side"));
var dSide = Diff(tsSide, Img("side")); var dSideOld = Diff(tsSide, Img("side_legacy"));

// ── 3. receiveShadow (per material and per object) + per-object castShadow ──
Run("receive", "--scene", "receive"); Run("receive_po", "--scene", "receive", "--perobject");
var dRecv = Diff(GateImage.Load(Ref("receive")), Img("receive"));
var dRecvPo = Diff(Img("receive"), Img("receive_po"));

// ── 4. float colours above 1 (unlit glow + additive decal, ACES filmic) ──
Run("float", "--scene", "float"); Run("float_legacy", "--scene", "float", "--legacy");
var tsFloat = GateImage.Load(Ref("float"));
var dFloat = Diff(tsFloat, Img("float")); var dFloatOld = Diff(tsFloat, Img("float_legacy"));

// ── 5. draw range ──
string rOut = Run("range", "--scene", "range");
var dRange = Diff(GateImage.Load(Ref("range")), Img("range"));

// ── 6. float / R data textures + sub-region update ──
string tOut = Run("texture", "--scene", "texture");
var dTex = Diff(GateImage.Load(Ref("texture")), Img("texture"));

// ── 7. shadows: three PCFShadowMap parity and the thin-brim darkening of the legacy filter ──
Run("shadow", "--scene", "shadow"); Run("shadow_legacy", "--scene", "shadow", "--legacy"); Run("shadow_off", "--scene", "shadow", "--noshadow");
var tsOn = GateImage.Load(Ref("shadow")); var tsOff = GateImage.Load(Ref("shadow_off"));
var csOn = Img("shadow"); var csLeg = Img("shadow_legacy"); var csOff = Img("shadow_off");
var dShadow = Diff(tsOn, csOn); var dShadowLeg = Diff(tsOn, csLeg); var dShadowOff = Diff(tsOff, csOff);
// pixels three leaves fully lit (on/off ≥ 0.985) and what each engine filter does to them; the brim close-up
(double ratio, double darkPct) LitCheck(GateImage eng, int x0, int y0, int x1, int y1)
{
    double sum = 0; int n = 0, dark = 0;
    for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            double lo = L(tsOff[x, y]), ce = L(csOff[x, y]);
            if (lo < 20 || ce < 20 || L(tsOn[x, y]) / lo < 0.985) continue;
            double r = L(eng[x, y]) / ce;
            sum += r; n++; if (r < 0.95) dark++;
        }
    return (n > 0 ? sum / n : 1, n > 0 ? 100.0 * dark / n : 0);
}
var brimThree = LitCheck(csOn, 265, 438, 575, 525); var brimLegacy = LitCheck(csLeg, 265, 438, 575, 525);
var allThree = LitCheck(csOn, 0, 0, 1600, 900); var allLegacy = LitCheck(csLeg, 0, 0, 1600, 900);

// ── 8. skinned transparent sort (engine-only) ──
Run("skinsort", "--scene", "skinsort"); Run("skinsort_nosort", "--scene", "skinsort", "--nosort");
double Redness(GateImage g) { double s = 0; int n = 0; for (int y = 330; y < 700; y++) for (int x = 740; x < 860; x++) { var p = g[x, y]; s += p.R - p.B; n++; } return s / n; }
double redSorted = Redness(Img("skinsort")), redUnsorted = Redness(Img("skinsort_nosort"));

// ── 9. texture API (engine-only) ──
string fOut = Run("texfn", "--scene", "texfn");
var tf = Img("texfn");
bool Near((byte R, byte G, byte B) p, int r, int g, int b) => Math.Abs(p.R - r) < 12 && Math.Abs(p.G - g) < 12 && Math.Abs(p.B - b) < 12;
// plane centres at x = -2.4, -0.8, 0.8, 2.4 (camera z 5, fov 40 → 247 px per unit): screen x 207, 602, 998, 1393
bool texUpdate = Near(tf[207, 450], 0, 255, 0);
bool texDirty = Near(tf[602, 450], 0, 0, 255) && Near(tf[532, 357], 255, 255, 255);   // texels (3..6, 2..5) of 16
bool texArray = Near(tf[998, 450], 255, 255, 0);
bool texMip = Near(tf[1393, 450], 128, 128, 128);

// ── 10. hidden-subtree cost (engine-only) ──
string hOut = Run("hidden", "--scene", "hidden");
float visMs = Gate.Float(hOut, @"visible_ms=([\d.]+)"), hidMs = Gate.Float(hOut, @"hidden_ms=([\d.]+)"), pauseMs = Gate.Float(hOut, @"paused_ms=([\d.]+)");
float lazyErr = Gate.Float(hOut, @"lazy_err=([\deE.+-]+)"), reshowErr = Gate.Float(hOut, @"reshow_err=([\deE.+-]+)");

Gate.Info($"snapshot vs three portrait: new {Fmt(dAlpha)} | legacy {Fmt(dAlphaOld)}; 50% pane alpha {paneNew} (legacy {paneOld})");
Gate.Info($"side: {Fmt(dSide)} (single-pass legacy {Fmt(dSideOld)}); receive: {Fmt(dRecv)}, per-object vs per-material {Fmt(dRecvPo)}");
Gate.Info($"float colours: {Fmt(dFloat)} (byte colours {Fmt(dFloatOld)}); draw range: {Fmt(dRange)}; data textures: {Fmt(dTex)}");
Gate.Info($"shadows vs three: Three filter {Fmt(dShadow)}, legacy {Fmt(dShadowLeg)}, off {Fmt(dShadowOff)}");
Gate.Info($"thin brim lit in three: Three filter keeps {brimThree.ratio:P1} of its light, legacy {brimLegacy.ratio:P1}; three-lit px darkened <95%: {allThree.darkPct:F2}% vs legacy {allLegacy.darkPct:F2}%");
Gate.Info($"skinned ghost over water: red-blue {redSorted:F0} sorted vs {redUnsorted:F0} unsorted; hidden 20k nodes: visible {visMs:F2} ms, hidden {hidMs:F2} ms, paused {pauseMs:F4} ms");
Gate.Blank();

Gate.Check("snapshot matches a three portrait", dAlpha.mean < 1.0 && dAlpha.max <= 16, Fmt(dAlpha));
Gate.Check("snapshot alpha = coverage, not a²", Math.Abs(paneNew - 128) <= 2 && opaque == 255 && Math.Abs(paneOld - 64) <= 2, $"pane {paneNew} (legacy {paneOld}), opaque {opaque}");
Gate.Check("material.side + two-pass vs three", dSide.mean < 1.0 && dSide.max <= 32 && dSideOld.mean > dSide.mean, $"{Fmt(dSide)} vs single-pass {Fmt(dSideOld)}");
Gate.Check("receiveShadow / castShadow vs three", dRecv.mean < 1.5 && dRecv.max <= 24, Fmt(dRecv));
Gate.Check("per-object receive == per-material", dRecvPo.max <= 2, Fmt(dRecvPo));
Gate.Check("float colours vs three", dFloat.mean < 1.0 && dFloat.max <= 4 && dFloatOld.max > 10, $"{Fmt(dFloat)} vs bytes {Fmt(dFloatOld)}");
Gate.Check("draw range vs three", dRange.mean < 0.5 && dRange.max <= 24 && Gate.Has(rOut, "knot 6144/12288"), Fmt(dRange));
Gate.Check("float/R data textures + sub-update", dTex.max <= 2 && Gate.Has(tOut, "handle_same=True"), Fmt(dTex));
Gate.Check("three PCFShadowMap parity", dShadow.mean < 1.5 && dShadowOff.mean < 1.5, $"{Fmt(dShadow)} (lighting alone {Fmt(dShadowOff)})");
Gate.Check("thin shells lit like three", brimThree.ratio > 0.98 && allThree.darkPct < 0.1, $"brim {brimThree.ratio:P1}, darkened {allThree.darkPct:F2}%");
Gate.Check("legacy filter darkens the brim", brimLegacy.ratio < 0.9, $"brim {brimLegacy.ratio:P1} (the reported ~10% darker slopes)");
Gate.Check("skinned transparent sorts with water", redSorted > redUnsorted + 20, $"{redSorted:F0} vs {redUnsorted:F0}");
Gate.Check("texture update/dirty-rect/array/maxlevel", texUpdate && texDirty && texArray && texMip && Gate.Has(fOut, "handle_same=True"),
           $"update {texUpdate}, dirty {texDirty}, array {texArray}, mip {texMip}");
Gate.Check("hidden subtree cheap + lazy matrices", pauseMs < visMs / 50 && hidMs < visMs && lazyErr < 1e-4 && reshowErr < 1e-4,
           $"{visMs:F2} → {hidMs:F2} → {pauseMs:F4} ms, err {lazyErr:G2}/{reshowErr:G2}");

return Gate.Report("PARITY PASS — renderer features match three.js r186", "PARITY FAIL");

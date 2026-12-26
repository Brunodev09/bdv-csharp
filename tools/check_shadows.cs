#:project GateKit/GateKit.csproj
// [shadows] Native shadows against three.js r186 (docs/native/shadows.md).
//
//   dotnet run tools/check_shadows.cs                 (GL; BDV_GATE_BACKEND=webgpu or -- --webgpu for WebGPU)
//   dotnet run tools/check_shadows.cs -- --quick      (skip the pixel stability sweep)
//
// 1. Four scenes of sketches/shadow_gate.cs, each also a three.js page (tools/baselines/three/pages/shadows.js,
//    references ts_shadows_<scene>_{1,0}.png made in Chrome by `node tools/baselines/three/ref.mjs "shadows?scene=…&shadow=1"`):
//      csm      a long field to 100 m under the sun: 2 cascades (three: SunLight, mapSize 2048), boxes near and far,
//               posts, a grazing slab, a fence of thin bars
//      point    a room lit by two shadowed point lights (three: cube-map PointLight shadows, mapSize 512)
//      foliage  400 instanced leaf cards: alpha-cut, swayed in the vertex shader (hook / onBeforeCompile + customDepthMaterial)
//      skinned  a bent two-bone skinned tube under the sun and a shadowed point light
//    Both engines light linearly with no ambient, so on / off = the shadow visibility. Measured per scene: shadowed
//    pixels' overlap (IoU), mean |Δ visibility|, pixels the engine shadows that three leaves lit (acne, leaks) and pixels
//    three shadows that the engine leaves lit (missing casters).
// 2. The other backend draws the same shadows.
// 3. Stability: the camera turns and slides; a fixed ground point stays at the same fraction of a texel in every cascade
//    (whole-texel snapping, constant texel size) — and without snapping it does not (the check is sensitive). Then the
//    pixel test: the shadow visibility of the ground, reprojected to world space, changes between camera steps far less
//    with snapping than without it.
using System.Numerics;
using GateKit;

bool quick = args.Contains("--quick");
bool onlyStability = args.Contains("--stability");   // part 3 alone
string? onlyCase = args.SkipWhile(a => a != "--only").Skip(1).FirstOrDefault();   // part 1, the cases whose label contains this
string shots = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    + "/Desktop/Work/bdv-architect/malleus/shots/native/shadows";
Directory.CreateDirectory(shots);
string refDir = Path.Combine(Gate.Root, "tools/baselines/three");
string be = Gate.Backend;

// ── 1. against three.js ─────────────────────────────────────────────────────────────────────────────────────────────
// thresholds per scene: IoU of shadowed pixels, mean |Δv|, false-shadow % and missing-shadow % (of lit-able pixels)
// (multi-light scenes are compared one light at a time: --light N here, &light=N in three)
// blur: the box-filter radius (px) applied to both visibility images before measuring (1 removes PCF noise).
// Foliage (iou < 0): at 2 × 2048² three's SunLight blurs each leaf's shadow into a blob and closes the ring cut in it
// (top-down: ts_shadows_foliage_1_1.png vs `--scene foliage --top`), so the engine is not asked to match it pixel for
// pixel: it must shadow wherever three does, add no shadow where three is lit, and be at least as close as three to
// the true leaf shadows (a 4 × 4096² render) with the same memory (its default split, λ 0.75).
var cases = new (string label, string scene, int light, int blur, double iou, double mean, double falsePct, double missPct)[]
{
    ("csm", "csm", -1, 1, 0.85, 0.05, 1.0, 1.0),
    ("point A (warm, low)", "point", 0, 1, 0.85, 0.05, 1.0, 1.0),
    ("point B (cold, high)", "point", 1, 1, 0.85, 0.05, 1.0, 1.0),
    ("foliage", "foliage", -1, 1, -1, -1, 2.0, 2.0),
    ("skinned: sun", "skinned", 0, 1, 0.85, 0.05, 1.0, 1.0),
    ("skinned: point", "skinned", 1, 1, 0.85, 0.05, 1.0, 1.0),
};
var nativeOn = new Dictionary<string, (string png, string[] args)>();
foreach (var (label, scene, light, blur, iou, mean, falsePct, missPct) in cases)
{
    if (onlyStability) break;
    if (onlyCase != null && !label.Contains(onlyCase)) continue;
    var lim = (iou, mean, falsePct, missPct);
    // foliage runs the engine's default split (λ 0.75: the same 2 × 2048² as three, more of it near the camera)
    string[] la = light >= 0 ? new[] { "--light", light.ToString() } : lim.iou < 0 ? new[] { "--lambda", "0.75" } : Array.Empty<string>();
    string on = Shot(be, scene, true, la), off = Shot(be, scene, false, la);
    nativeOn[label] = (on, la);
    string sfx = light >= 0 ? $"_{light}" : "";
    string tOn = Path.Combine(refDir, $"ts_shadows_{scene}_1{sfx}.png"), tOff = Path.Combine(refDir, $"ts_shadows_{scene}_0{sfx}.png");
    if (!File.Exists(tOn) || !File.Exists(tOff)) { Gate.Check($"{label}: three.js references", false, $"missing {tOn} — run tools/baselines/three/ref.mjs"); continue; }
    var nOn = GateImage.Load(on); var nOff = GateImage.Load(off);
    var rOn = GateImage.Load(tOn); var rOff = GateImage.Load(tOff);
    var (vn, vt, valid) = Visibility(nOn, nOff, rOn, rOff, blur);
    var m = Compare(vn, vt, valid);
    Gate.Info($"{label}: {m.Valid} lit-able px, shadowed (v < 0.5): engine {m.ShadN} / three {m.ShadT}");
    if (lim.iou >= 0)
    {
        Gate.Check($"{label}: shadows overlap three.js (IoU)", m.Iou >= lim.iou, $"{m.Iou:F3} (need ≥ {lim.iou})");
        Gate.Check($"{label}: mean |Δ visibility|", m.Mean <= lim.mean, $"{m.Mean:F3} (need ≤ {lim.mean})");
    }
    else
    {
        // the same leaves' shadows at a much finer map (4 cascades of 4096² over 30 m, nearly unfiltered) are the truth both
        // engines are measured against: the engine's default must be at least as close to it as three.js is
        string[] fine = { "--cascades", "4", "--res", "4096", "--maxdist", "30", "--soft", "0.5" };
        var fOn = GateImage.Load(Shot(be, scene, true, fine)); var fOff = GateImage.Load(Shot(be, scene, false, fine));
        var (vf, _, okF) = Visibility(fOn, fOff, rOn, rOff, blur);
        double en = 0, et = 0; int nn = 0;
        for (int i = 0; i < vf.Length; i++) { if (!valid[i] || !okF[i]) continue; en += Math.Abs(vn[i] - vf[i]); et += Math.Abs(vt[i] - vf[i]); nn++; }
        en /= Math.Max(1, nn); et /= Math.Max(1, nn);
        Gate.Info($"{label}: IoU {m.Iou:F3}, mean |Δv| {m.Mean:F3} vs three (three blurs the cut leaves: not required)");
        Gate.Check($"{label}: at least as close to the true leaf shadows as three.js", en <= et, $"mean |Δv| to a 4096² × 4 render: engine {en:F4}, three {et:F4}");
    }
    Gate.Check($"{label}: no shadow where three.js is lit (acne, leaks)", m.FalsePct <= lim.falsePct, $"{m.FalsePct:F2}% of px (need ≤ {lim.falsePct}%)");
    Gate.Check($"{label}: no light where three.js is shadowed (missing casters)", m.MissPct <= lim.missPct, $"{m.MissPct:F2}% of px (need ≤ {lim.missPct}%)");
    // three | engine | visibility difference (red: engine darker, green: engine lighter)
    var diff = VisDiff(vn, vt, valid, nOn.Width, nOn.Height);
    GateImage.SideBySide(new[] { rOn, nOn, diff }, new[] { "three.js r186", $"engine ({be})", "visibility: red = engine darker, green = lighter" })
             .SavePng(Path.Combine(shots, $"compare_{scene}{sfx}_{be}.png"));
}

// ── 2. the other backend ────────────────────────────────────────────────────────────────────────────────────────────
string other = Gate.IsWebGpu ? "gl" : "webgpu";
foreach (var (label, scene, light) in new[] { ("csm", "csm", -1), ("point A (warm, low)", "point", 0), ("foliage", "foliage", -1), ("skinned: sun", "skinned", 0) })
{
    if (onlyStability || onlyCase != null) break;
    string png = Gate.TempFile($"shadowgate_{scene}{light}_{other}.png");
    if (!nativeOn.TryGetValue(label, out var mine)) continue;
    var a2 = new List<string> { "--shot", png, "--frames", "5", "--size", "800x450", "--dpr", "1", "--nostats", "--scene", scene };
    a2.AddRange(mine.args);   // the same scene arguments as this backend's capture
    var run = Gate.TryRunSketchOn(other, "sketches/shadow_gate.cs", a2.ToArray());
    if (run.ExitCode != 0 || !File.Exists(png)) { Gate.Info($"({other} run unavailable: exit {run.ExitCode})"); continue; }
    var a = GateImage.Load(mine.png); var b = GateImage.Load(png);
    double pct = 100.0 * GateImage.CountDiffering(a, b, tolerance: 12) / a.PixelCount;
    Gate.Check($"{label}: {be} == {other}", pct < 0.5, $"{pct:F3}% of pixels differ by more than 12");
}

// ── [wyrdmark-bgpu] a dark shadowed point light: keeps its slot (the frame's program variant) but renders no cube faces,
// and the frame equals the same room without that light ─────────────────────────────────────────────────────────────
if (onlyCase == null || "dark".Contains(onlyCase))
{
    string dPng = Gate.TempFile("shadowgate_point_dark1.png"), oPng = Gate.TempFile("shadowgate_point_only0.png");
    string Run2(string png, params string[] x) { var a = new List<string> { "--shot", png, "--frames", "5", "--size", "800x450", "--dpr", "1", "--nostats", "--scene", "point" }; a.AddRange(x); return Gate.RunSketchOn(be, "sketches/shadow_gate.cs", a.ToArray()); }
    string logD = Run2(dPng, "--dark", "1"), logO = Run2(oPng, "--light", "0");
    int fD = int.Parse(Gate.Text(logD, @"\[gate\] pointFaces=(\d+)") ?? "-1"), fO = int.Parse(Gate.Text(logO, @"\[gate\] pointFaces=(\d+)") ?? "-1");
    var gd = GateImage.Load(dPng); var go = GateImage.Load(oPng);
    double pctD = 100.0 * GateImage.CountDiffering(gd, go, tolerance: 4) / gd.PixelCount;
    Gate.Info($"dark point light           : {fD} cube faces (lit one alone: {fO}); {pctD:F3}% px differ from the room without it");
    Gate.Check("a dark shadowed point light renders no cube faces", fD == 6 && fO == 6, $"faces {fD} (lit light alone {fO})");
    Gate.Check("a dark shadowed point light changes nothing in the frame", pctD < 0.1, $"{pctD:F3}% of pixels differ by more than 4");
}

// ── 3. stability ────────────────────────────────────────────────────────────────────────────────────────────────────
if (onlyCase == null)
{
    var (fracSnap, texSnap) = Sweep(false);
    var (fracFree, _) = Sweep(true);
    Gate.Check("cascades keep the texel grid when the camera turns and slides", fracSnap < 0.002 && texSnap,
               $"probe fraction drift {fracSnap:F4} texel (need < 0.002), texel size constant: {texSnap}");
    Gate.Check("the stability probe sees shimmer without snapping", fracFree > 0.05, $"drift {fracFree:F3} texel unsnapped");
}
if (!quick && onlyCase == null)
{
    double snap = PixelShimmer(false), free = PixelShimmer(true);
    Gate.Info($"shadow-edge visibility change between camera steps (world space): snapped {snap:F4}, unsnapped {free:F4}");
    Gate.Check("shadow edges hold still while the camera moves (reprojected ground)", snap * 4 < free && snap < 0.04,
               $"mean |Δv| on edges: snapped {snap:F4} vs unsnapped {free:F4} (need snapped < 0.04 and < unsnapped / 4)");
}

return Gate.Report("SHADOWS PASS — cascades, point cubes, deformed and cut casters match three.js and hold still",
                   "SHADOWS FAIL");

// ── helpers ─────────────────────────────────────────────────────────────────────────────────────────────────────────

static string Shot(string backend, string scene, bool shadows, params string[] extra)
{
    string png = Gate.TempFile($"shadowgate_{scene}_{(shadows ? "on" : "off")}_{string.Join("_", extra).Replace("-", "").Replace(".", "")}.png");
    var a = new List<string> { "--shot", png, "--frames", "5", "--size", "800x450", "--dpr", "1", "--nostats", "--scene", scene };
    if (!shadows) a.Add("--noshadow");
    a.AddRange(extra);
    Gate.RunSketchOn(backend, "sketches/shadow_gate.cs", a.ToArray());
    return png;
}

static double Lum((byte R, byte G, byte B) p) => 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B;

// visibility (on / off) of both engines, 3×3 box-filtered (PCF noise), and the pixels both can measure
static (float[] vn, float[] vt, bool[] valid) Visibility(GateImage nOn, GateImage nOff, GateImage tOn, GateImage tOff, int blur)
{
    int w = nOn.Width, h = nOn.Height;
    var rn = new float[w * h]; var rt = new float[w * h]; var ok = new bool[w * h];
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            double a = Lum(nOff[x, y]), b = Lum(tOff[x, y]);
            int i = y * w + x;
            ok[i] = a >= 8 && b >= 8;
            rn[i] = (float)Math.Clamp(Lum(nOn[x, y]) / Math.Max(a, 1), 0, 1);
            rt[i] = (float)Math.Clamp(Lum(tOn[x, y]) / Math.Max(b, 1), 0, 1);
        }
    return (Blur(rn, ok, w, h, blur), Blur(rt, ok, w, h, blur), ok);
}

static float[] Blur(float[] v, bool[] ok, int w, int h, int rad)
{
    var o = new float[v.Length];
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            float s = 0; int n = 0;
            for (int dy = -rad; dy <= rad; dy++)
                for (int dx = -rad; dx <= rad; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if (xx < 0 || yy < 0 || xx >= w || yy >= h || !ok[yy * w + xx]) continue;
                    s += v[yy * w + xx]; n++;
                }
            o[y * w + x] = n > 0 ? s / n : v[y * w + x];
        }
    return o;
}

static (int Valid, int ShadN, int ShadT, double Iou, double Mean, double FalsePct, double MissPct) Compare(float[] vn, float[] vt, bool[] ok)
{
    int valid = 0, sn = 0, st = 0, inter = 0, uni = 0, fls = 0, miss = 0; double sum = 0;
    for (int i = 0; i < vn.Length; i++)
    {
        if (!ok[i]) continue;
        valid++;
        bool a = vn[i] < 0.5f, b = vt[i] < 0.5f;
        if (a) sn++; if (b) st++;
        if (a && b) inter++; if (a || b) uni++;
        if (vn[i] < 0.5f && vt[i] > 0.9f) fls++;
        if (vt[i] < 0.5f && vn[i] > 0.9f) miss++;
        sum += Math.Abs(vn[i] - vt[i]);
    }
    return (valid, sn, st, uni == 0 ? 1 : inter / (double)uni, valid == 0 ? 0 : sum / valid, 100.0 * fls / Math.Max(1, valid), 100.0 * miss / Math.Max(1, valid));
}

static GateImage VisDiff(float[] vn, float[] vt, bool[] ok, int w, int h)
{
    var rgb = new byte[w * h * 3];
    for (int i = 0; i < vn.Length; i++)
    {
        if (!ok[i]) { rgb[i * 3] = rgb[i * 3 + 1] = rgb[i * 3 + 2] = 20; continue; }
        float d = vn[i] - vt[i];
        byte g = (byte)(60 + 100 * vt[i]);
        rgb[i * 3] = (byte)Math.Clamp(g + (d < 0 ? -d * 400 : 0), 0, 255);
        rgb[i * 3 + 1] = (byte)Math.Clamp(g + (d > 0 ? d * 400 : 0), 0, 255);
        rgb[i * 3 + 2] = g;
    }
    return GateImage.FromRgb(w, h, rgb);
}

// the engine's cascade fit over a camera sweep: largest drift of a fixed ground point's texel fraction, constant texel size
(double drift, bool texelConstant) Sweep(bool nosnap)
{
    var a = new List<string> { "--frames", "40", "--size", "800x450", "--dpr", "1", "--nostats", "--scene", "csm", "--sweep", "12", "--exit-after", "30" };
    if (nosnap) a.Add("--nosnap");
    var run = Gate.TryRunSketchOn(be, "sketches/shadow_gate.cs", a.ToArray());
    var rows = run.Output.Split('\n').Where(l => l.StartsWith("sweep frame=")).ToList();
    if (rows.Count < 6) { Gate.Info($"sweep produced {rows.Count} rows (exit {run.ExitCode})"); return (1, false); }
    double drift = 0; bool tex = true;
    string[]? first = null;
    foreach (var r in rows)
    {
        var parts = r.Split(' ').Where(p => p.StartsWith("c")).Select(p => p[(p.IndexOf('=') + 1)..].Split(',')).ToArray();
        first ??= parts.Select(p => string.Join(",", p)).ToArray();
        for (int c = 0; c < parts.Length; c++)
        {
            var f0 = first[c].Split(',');
            for (int k = 0; k < 2; k++)
            {
                double d = Math.Abs(double.Parse(parts[c][k], System.Globalization.CultureInfo.InvariantCulture) - double.Parse(f0[k], System.Globalization.CultureInfo.InvariantCulture));
                drift = Math.Max(drift, Math.Min(d, 1 - d));
            }
            if (parts[c][2] != f0[2]) tex = false;
        }
    }
    return (drift, tex);
}

// the ground's shadow visibility reprojected to a world grid, compared between camera steps (percent of cells whose
// visibility changes by more than 0.3)
double PixelShimmer(bool nosnap)
{
    var steps = new[] { (0f, 0f), (0.21f, 0.017f), (0.43f, 0.031f), (0.67f, 0.049f), (0.91f, 0.063f) };
    var grids = new List<float[]>();
    // a steep view of the near field (inside cascade 0 in every frame: no cascade switches), 1.25 cm cells
    const int GX = 640, GZ = 720; const float X0 = -4, X1 = 4, Z0 = -6, Z1 = 3;
    foreach (var (yaw, dx) in steps)
    {
        // radius 0: one bilinear compare per pixel — no per-pixel noise, so what changes between frames is the shadow map
        var extra = new List<string> { "--steep", "--soft", "0", "--yaw", yaw.ToString(System.Globalization.CultureInfo.InvariantCulture), "--dx", dx.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (nosnap) extra.Add("--nosnap");
        var on = GateImage.Load(ShotBig(true, extra)); var off = GateImage.Load(ShotBig(false, extra));
        int w = on.Width, h = on.Height;
        var (view, proj) = CamMatrices(yaw, dx, w / (float)h);
        var vp = view * proj;
        var g = new float[GX * GZ];
        for (int iz = 0; iz < GZ; iz++)
            for (int ix = 0; ix < GX; ix++)
            {
                float X = X0 + (X1 - X0) * (ix + 0.5f) / GX, Z = Z0 + (Z1 - Z0) * (iz + 0.5f) / GZ;
                var c = Vector4.Transform(new Vector4(X, 0, Z, 1), vp);
                g[iz * GX + ix] = -1;
                if (c.W <= 0) continue;
                float px = (c.X / c.W * 0.5f + 0.5f) * w - 0.5f, py = (0.5f - c.Y / c.W * 0.5f) * h - 0.5f;
                int xi = (int)MathF.Floor(px), yi = (int)MathF.Floor(py);
                if (xi < 1 || yi < 1 || xi >= w - 2 || yi >= h - 2) continue;
                float fx = px - xi, fy = py - yi;
                double Bi(GateImage im) => (Lum(im[xi, yi]) * (1 - fx) + Lum(im[xi + 1, yi]) * fx) * (1 - fy) + (Lum(im[xi, yi + 1]) * (1 - fx) + Lum(im[xi + 1, yi + 1]) * fx) * fy;
                double o = Bi(off);
                if (o < 14) continue;
                g[iz * GX + ix] = (float)Math.Clamp(Bi(on) / o, 0, 1);
            }
        grids.Add(g);
    }
    // mean |Δv| between consecutive camera steps over the cells on shadow edges (0.05 < v < 0.95 in either frame)
    double sum = 0; long cells = 0;
    for (int k = 1; k < grids.Count; k++)
        for (int i = 0; i < GX * GZ; i++)
        {
            float a = grids[k - 1][i], b = grids[k][i];
            if (a < 0 || b < 0) continue;
            if (!((a > 0.05f && a < 0.95f) || (b > 0.05f && b < 0.95f))) continue;
            cells++;
            sum += Math.Abs(a - b);
        }
    return cells == 0 ? 0 : sum / cells;

    string ShotBig(bool sh, List<string> extra)
    {
        string png = Gate.TempFile($"shadowgate_shimmer_{(sh ? "on" : "off")}_{string.Join("_", extra).Replace("-", "").Replace(".", "")}.png");
        var a = new List<string> { "--shot", png, "--frames", "5", "--size", "1600x900", "--dpr", "1", "--nostats", "--scene", "csm" };
        if (!sh) a.Add("--noshadow");
        a.AddRange(extra);
        Gate.RunSketchOn(be, "sketches/shadow_gate.cs", a.ToArray());
        return png;
    }
}

// the csm scene's --steep camera after --yaw / --dx (as sketches/shadow_gate.cs builds it)
static (Matrix4x4 view, Matrix4x4 proj) CamMatrices(float yawDeg, float dx, float aspect)
{
    var pos = new Vector3(0, 6f, 4f);
    var fwd = Vector3.Normalize(new Vector3(0, 0, -2f) - pos);
    fwd = Vector3.Transform(fwd, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawDeg * MathF.PI / 180f));
    var right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
    pos += right * dx;
    var view = Matrix4x4.CreateLookAt(pos, pos + fwd * 10f, Vector3.UnitY);
    var proj = Matrix4x4.CreatePerspectiveFieldOfView(55f * MathF.PI / 180f, aspect, 0.1f, 400f);
    return (view, proj);
}

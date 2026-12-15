#:project GateKit/GateKit.csproj
// Surface hooks + custom shaders on instanced / skinned meshes — measured on real frames.
//
//   dotnet run tools/check_shaderhooks.cs
//
// 1. Hookless pixels are unchanged: sketches/shaderhook_baseline.cs (old API only) against PNGs captured
//    on the engine BEFORE the hook work (tools/baselines/), plus a no-op hook against no hook.
// 2. One hooked material renders identically as static singles, instanced batches and skinned meshes,
//    for Unlit / Lit / PBR (vertex sway + emissive + discard bands + final tint, shadows included),
//    and the instanced lane collapses draw calls.
// 3. Shadows follow the hook: vertex displacement moves the shadow, a fragment discard cuts it, and
//    ShadowUsesShader = false restores the plain silhouette. Same for a custom vertex stage. The skinned
//    shadow pass honours Material.CastShadows (built-in and hooked).
// 4. A Materials.Shader material on a skinned mesh: rest pose == static mesh, bent pose == the built-in
//    skinned silhouette, in the custom shader's colour.
// 5. Opaque custom-shader materials instance (draw calls collapse, same pixels).
// 6. Program cache: equal hooks share one program set; editing a hook's source recompiles it.
// 7. [malleus-fauna] Interpolation-qualified hook varyings (`flat vec3 v;`, noperspective, smooth) compile and a flat one
//    holds one value per triangle.
// 8. [malleus-providence] SurfaceHook.Compose of hooks whose varying / attribute lists end without ';' compiles and runs
//    (every part's list is terminated before joining).
//
// Sketches are built once and run as compiled apps (dotnet <dll>): ~30 runs in about 2-3 minutes.
using System.Diagnostics;
using System.Text.RegularExpressions;
using GateKit;

const double SameFrac = 0.0005;          // instancing association-order ties (see check_culling)

var hookSketch = Build("sketches/shaderhook_test.cs");
var baseSketch = Build("sketches/shaderhook_baseline.cs");
string tmp = Path.Combine(Path.GetTempPath(), "shaderhook_gate");
Directory.CreateDirectory(tmp);

// ── 1. hookless baseline ─────────────────────────────────────────────────────────────────────
Gate.Info("hookless baseline (old-engine captures in tools/baselines/)");
foreach (var (name, flags) in new[] { ("shaderhook_hookless", Array.Empty<string>()), ("shaderhook_hookless_post", new[] { "--post" }) })
{
    var png = Run(baseSketch, name, flags);
    var refPath = Path.Combine(Gate.Root, "tools", "baselines", name + ".png");
    if (!File.Exists(refPath)) { Gate.Check($"baseline {name}", false, "missing " + refPath); continue; }
    var (frac, peak) = Diff(GateImage.Load(refPath), GateImage.Load(png));
    Gate.Check($"hookless unchanged ({(flags.Length > 0 ? "post" : "ldr")})", frac <= 0.0001, $"{100 * frac:F4}% px differ, peak {peak}");
}

var none = Run(hookSketch, "var_none", "--mode", "variants", "--lane", "static", "--hook", "none");
var noop = Run(hookSketch, "var_noop", "--mode", "variants", "--lane", "static", "--hook", "noop");
{
    var (frac, peak) = Diff(GateImage.Load(none), GateImage.Load(noop));
    Gate.Check("empty hook == no hook", frac <= 0.0001, $"{100 * frac:F4}% px differ, peak {peak}");
}
Gate.Blank();

// ── 2. hooked variants ───────────────────────────────────────────────────────────────────────
Gate.Info("hooked material: static vs instanced vs skinned (Unlit / Lit / PBR rows)");
var calls = new Dictionary<string, int>();
var lanes = new Dictionary<string, string>();
foreach (var lane in new[] { "static", "instanced", "skinned" })
{
    lanes[lane] = RunOut(hookSketch, "var_" + lane, out var outp, "--mode", "variants", "--lane", lane, "--hook", "full");
    calls[lane] = Gate.Int(outp, @"DRAWCALLS=(\d+)");
}
var stat = GateImage.Load(lanes["static"]);
{
    var (d0, _) = Diff(stat, GateImage.Load(none));
    Gate.Check("hook changes the picture", d0 > 0.01, $"{100 * d0:F2}% px differ from hookless");
}
foreach (var lane in new[] { "instanced", "skinned" })
{
    var (frac, peak) = Diff(stat, GateImage.Load(lanes[lane]));
    Gate.Check($"static == {lane}", frac <= SameFrac, $"{100 * frac:F4}% px differ, peak {peak}");
}
Gate.Check("hooked materials instance", calls["instanced"] < calls["static"] / 2,
           $"{calls["static"]} -> {calls["instanced"]} draw calls (skinned {calls["skinned"]})");
Gate.Blank();

// ── 3. shadows follow the hook / custom vertex stage ─────────────────────────────────────────
Gate.Info("shadow pass runs the material's code");
var sh = new Dictionary<string, (int Count, double Cx)>();
foreach (var (n, f) in new (string, string[])[]
{
    ("base", []), ("shift", ["--shift"]), ("optout", ["--shift", "--optout"]), ("cut", ["--cut"]), ("cutopt", ["--cut", "--optout"]),
    ("cbase", ["--custom"]), ("cshift", ["--custom", "--shift"]), ("copt", ["--custom", "--shift", "--optout"]),
})
    sh[n] = Shadow(GateImage.Load(Run(hookSketch, "sh_" + n, ["--mode", "shadow", .. f])));
foreach (var (n, (c, x)) in sh) Gate.Info($"  {n,-7} shadow {c,5} samples, centroid x {x:F0}");
Gate.Check("hook displacement moves the shadow", sh["shift"].Cx - sh["base"].Cx > 60, $"centroid {sh["base"].Cx:F0} -> {sh["shift"].Cx:F0} px");
Gate.Check("opt-out keeps the plain shadow", Math.Abs(sh["optout"].Cx - sh["base"].Cx) < 12, $"centroid {sh["base"].Cx:F0} -> {sh["optout"].Cx:F0} px");
Gate.Check("hook discard cuts the shadow", sh["cut"].Count < sh["base"].Count * 0.7, $"{sh["base"].Count} -> {sh["cut"].Count} samples");
Gate.Check("opt-out casts the uncut shadow", Math.Abs(sh["cutopt"].Count - sh["base"].Count) < sh["base"].Count * 0.03, $"{sh["base"].Count} vs {sh["cutopt"].Count} samples");
Gate.Check("custom vertex stage casts", sh["cshift"].Cx - sh["cbase"].Cx > 60 && Math.Abs(sh["copt"].Cx - sh["cbase"].Cx) < 12,
           $"centroid {sh["cbase"].Cx:F0} -> {sh["cshift"].Cx:F0} (opt-out {sh["copt"].Cx:F0})");
{
    int on = Shadow(GateImage.Load(Run(hookSketch, "ss_on", "--mode", "skinshadow"))).Count;
    int off = Shadow(GateImage.Load(Run(hookSketch, "ss_off", "--mode", "skinshadow", "--noshadow"))).Count;
    int hon = Shadow(GateImage.Load(Run(hookSketch, "ss_hon", "--mode", "skinshadow", "--hooked"))).Count;
    int hoff = Shadow(GateImage.Load(Run(hookSketch, "ss_hoff", "--mode", "skinshadow", "--hooked", "--noshadow"))).Count;
    Gate.Check("skinned shadow honours CastShadows", on > 800 && off < on / 20 && hon > 800 && hoff < hon / 20,
               $"built-in {on} -> {off} samples, hooked {hon} -> {hoff}");
}
Gate.Blank();

// ── 4. custom shader on skinned meshes ───────────────────────────────────────────────────────
Gate.Info("Materials.Shader on a SkinnedMeshComponent");
var cStatic = GateImage.Load(Run(hookSketch, "cs_static", "--mode", "custom", "--lane", "static"));
var cRest = GateImage.Load(Run(hookSketch, "cs_rest", "--mode", "custom", "--lane", "skinned"));
var cBent = GateImage.Load(Run(hookSketch, "cs_bent", "--mode", "custom", "--lane", "skinned", "--bent"));
var cBuiltin = GateImage.Load(Run(hookSketch, "cs_builtin", "--mode", "custom", "--lane", "builtin", "--bent"));
{
    var (frac, peak) = Diff(cStatic, cRest);
    Gate.Check("skinned rest pose == static", frac <= 0.0001, $"{100 * frac:F4}% px differ, peak {peak}");
    var bg = cStatic[2, 2];
    double iou = Iou(cBent, cBuiltin, bg);
    Gate.Check("bent silhouette == built-in skinned", iou >= 0.97, $"IoU {iou:F3}");
    double moved = 1 - Iou(cBent, cRest, bg);
    Gate.Check("joint palette deforms it", moved > 0.2, $"{100 * moved:F0}% of the silhouette moved");
    var (r, g, b) = MeanCovered(cBent, bg);
    Gate.Check("drawn by the custom shader", r > 2 * g && r > 2 * b, $"mean colour ({r:F0}, {g:F0}, {b:F0})");
}
Gate.Blank();

// ── 5. instanced custom shaders ──────────────────────────────────────────────────────────────
Gate.Info("40 copies of one GLSL material");
var ic = RunOut(hookSketch, "ic_on", out var icOut, "--mode", "instcustom");
var icn = RunOut(hookSketch, "ic_off", out var icnOut, "--mode", "instcustom", "--noinst");
{
    int on = Gate.Int(icOut, @"DRAWCALLS=(\d+)"), off = Gate.Int(icnOut, @"DRAWCALLS=(\d+)");
    var (frac, peak) = Diff(GateImage.Load(ic), GateImage.Load(icn));
    Gate.Check("custom shaders instance", on <= 4 && off >= 80, $"{off} -> {on} draw calls (colour + shadow)");
    Gate.Check("same pixels", frac <= SameFrac, $"{100 * frac:F4}% px differ, peak {peak}");
}
Gate.Blank();

// ── 6. program cache ─────────────────────────────────────────────────────────────────────────
Gate.Info("program cache");
var cache = GateImage.Load(RunOut(hookSketch, "cache", out var cacheOut, "--mode", "cache", "--frames", "10"));
{
    int first = Gate.Int(cacheOut, @"HOOKCACHE first=(\d+)"), edited = Gate.Int(cacheOut, @"HOOKCACHE edited=(\d+)");
    Gate.Check("equal hooks share programs", first == 1, $"3 materials, 3 hook objects, {first} program set(s)");
    var left = cache[(int)(cache.Width * 0.30), (int)(cache.Height * 0.52)];
    var mid = cache[(int)(cache.Width * 0.50), (int)(cache.Height * 0.52)];
    Gate.Check("edited source recompiles", edited == 2 && left.G > left.R && mid.R > mid.G,
               $"{edited} program sets; edited cube rgb {left}, untouched cube rgb {mid}");
}

// ── 7. [malleus-fauna] flat / noperspective / smooth hook varyings ─────────────────────────────
Gate.Info("interpolation-qualified varyings");
{
    var im = GateImage.Load(RunOut(hookSketch, "flat", out var flatOut, "--mode", "flat", "--frames", "30"));   // new programs may link asynchronously: give them frames
    // one row through the lower-right triangle of each quad (screen x 30–45 % / 55–70 %, y 62 %): flat = one colour,
    // smooth = a gradient between the vertex colours
    (int Range, int N) Row(double x0, double x1)
    {
        int y = (int)(im.Height * 0.62), lo = int.MaxValue, hi = -1, n = 0;
        for (int x = (int)(im.Width * x0); x < (int)(im.Width * x1); x++) { var (r, g, b) = im[x, y]; int v = r * 3 + g * 5 + b * 7; lo = Math.Min(lo, v); hi = Math.Max(hi, v); n++; }
        return (hi - lo, n);
    }
    var fl = Row(0.30, 0.45); var sm = Row(0.55, 0.70);
    Gate.Check("flat varyings compile", !Regex.IsMatch(flatOut, @"shader_failed=[1-9]|SurfaceGlsl|compile error", RegexOptions.IgnoreCase), "no shader errors in the log");
    Gate.Check("a flat varying holds one value per triangle", fl.Range <= 30 && sm.Range >= 200, $"weighted range along a row: flat {fl.Range}, smooth {sm.Range}");
}

// ── 8. [malleus-providence] composed declaration lists ─────────────────────────────────────────
Gate.Info("composed hooks: declaration lists without a trailing ';'");
{
    var im = GateImage.Load(RunOut(hookSketch, "compose", out var cOut, "--mode", "compose", "--frames", "30"));
    var (r, g, b) = im[im.Width / 2, im.Height / 2];
    Gate.Check("composed lists compile", !Regex.IsMatch(cOut, @"shader_failed=[1-9]|SurfaceGlsl|compile error|does not translate", RegexOptions.IgnoreCase), "no shader errors in the log");
    Gate.Check("composed hook reads both parts' varyings and attributes", g > 200 && r < 40 && b < 40, $"centre rgb ({r}, {g}, {b}), want pure green");
}

return Gate.Report("SHADERHOOKS PASS — hooks and custom shaders work on every lane, shadows follow them, hookless pixels unchanged",
                   "SHADERHOOKS FAIL");

// ── helpers ──────────────────────────────────────────────────────────────────────────────────

static string Build(string sketch)
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("build"); psi.ArgumentList.Add(sketch);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    var m = Regex.Match(o.Result, @"-> (.+\.dll)\s*$", RegexOptions.Multiline | RegexOptions.RightToLeft);
    if (p.ExitCode != 0 || !m.Success)
    {
        Console.Error.WriteLine($"  gate: building {sketch} failed:\n{o.Result}{e.Result}");
        Environment.Exit(1);
    }
    return m.Groups[1].Value.Trim();
}

string Run(string dll, string name, params string[] args) => RunOut(dll, name, out _, args);

string RunOut(string dll, string name, out string output, params string[] args)
{
    string png = Path.Combine(tmp, name + ".png");
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add(dll);
    foreach (var a in args) psi.ArgumentList.Add(a);
    if (!args.Contains("--frames")) { psi.ArgumentList.Add("--frames"); psi.ArgumentList.Add("6"); }
    foreach (var a in new[] { "--shot", png, "--size", "960x540", "--nostats" }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000)) { try { p.Kill(true); } catch { } Console.Error.WriteLine($"  gate: {name} timed out"); Environment.Exit(1); }
    output = o.Result + e.Result;
    if (!File.Exists(png) || p.ExitCode != 0) { Console.Error.WriteLine($"  gate: {name} produced no frame:\n{output}"); Environment.Exit(1); }
    return png;
}

static (double Frac, int Peak) Diff(GateImage a, GateImage b)
    => ((double)GateImage.CountDiffering(a, b, 3) / a.PixelCount, GateImage.PeakDelta(a, b));

// Dark, not-blue ground pixels: the shadow on the warm ground (the pole itself is saturated blue).
static (int Count, double Cx) Shadow(GateImage im)
{
    int n = 0; double sx = 0;
    for (int y = 0; y < im.Height; y += 2)
        for (int x = 0; x < im.Width; x += 2)
        {
            var (r, _, b) = im[x, y];
            if (r < 110 && b <= r + 5) { n++; sx += x; }
        }
    return (n, n > 0 ? sx / n : 0);
}

static bool Covered(GateImage im, int x, int y, (byte R, byte G, byte B) bg)
{
    var (r, g, b) = im[x, y];
    return Math.Abs(r - bg.R) + Math.Abs(g - bg.G) + Math.Abs(b - bg.B) > 30;
}

static double Iou(GateImage a, GateImage b, (byte R, byte G, byte B) bg)
{
    int inter = 0, uni = 0;
    for (int y = 0; y < a.Height; y += 2)
        for (int x = 0; x < a.Width; x += 2)
        {
            bool ca = Covered(a, x, y, bg), cb = Covered(b, x, y, bg);
            if (ca && cb) inter++;
            if (ca || cb) uni++;
        }
    return uni > 0 ? (double)inter / uni : 0;
}

static (double R, double G, double B) MeanCovered(GateImage im, (byte R, byte G, byte B) bg)
{
    double r = 0, g = 0, b = 0; int n = 0;
    for (int y = 0; y < im.Height; y += 2)
        for (int x = 0; x < im.Width; x += 2)
            if (Covered(im, x, y, bg)) { var c = im[x, y]; r += c.R; g += c.G; b += c.B; n++; }
    return n > 0 ? (r / n, g / n, b / n) : (0, 0, 0);
}

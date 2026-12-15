#:project GateKit/GateKit.csproj
// Texture-budget gate (docs/native/materials.md "Program variants and the texture budget"): frame variants, packed shadow
// samplers, budget errors that never crash, WebGPU not capped at GL's 16.
//
//   dotnet run tools/check_samplers.cs        (always renders on BOTH backends: the point is how they differ)
//
// sketches/samplers_test.cs: every frame feature on (2 sun cascades, a shadowed point light, two shadowed spots, an IBL
// probe, a transmissive sphere, skinned meshes) and three materials on a static sphere + a skinned column each:
//  * "budget"  — 10 material textures (5 base maps, roughness + metalness, 3 hook samplers) + the frame's 6 = 16: GL 4.1's
//                limit exactly. Must compile and render on both backends (static and skinned lanes).
//  * "over"    — 14 material textures + 6 = 20. GL: ONE budget line naming the program, the count, the material's and the
//                frame's samplers; its draws skipped; the run does not crash. WebGPU: renders (128 textures per stage, the
//                frame's textures on two shared samplers: 14 + 2 = 16 samplers).
//  * "plain"   — a legacy Pbr material.
// Then the same scene without shadows / probe (--mode plain): the frame declares only the BRDF table + scene colour, so the
// "over" material fits GL's budget (14 + 2 = 16) and renders there too.
// BDV_SAMPLER_REPORT=1: every program's sampler count (GL: the driver's active samplers; WebGPU: textures / samplers of the
// translated layout) is printed and checked.
using GateKit;

const int W = 1280, H = 720;
var shots = new Dictionary<string, (GateImage img, string log, Dictionary<string, (int x, int y)> scr)>();

(GateImage, string, Dictionary<string, (int x, int y)>) Run(string backend, string mode)
{
    string png = Gate.TempFile($"samplers_{mode}_{backend}.png");
    var env = new Dictionary<string, string?>(Gate.BackendEnvironment(backend, Gate.BackendTempDir(backend))) { ["BDV_SAMPLER_REPORT"] = "1" };
    var r = Gate.Exec("dotnet", ["run", "sketches/samplers_test.cs", "--", "--mode", mode, "--shot", png, "--frames", "8", "--size", $"{W}x{H}", "--dpr", "1", "--nostats"],
                      Gate.Root, env, 240);
    Gate.Check($"{backend} {mode}: runs, no crash", r.Ok && File.Exists(png), $"exit {r.ExitCode}{(r.TimedOut ? " (timeout)" : "")}, {r.Seconds:F0} s");
    if (!r.Ok || !File.Exists(png))
    {
        Console.WriteLine(string.Join('\n', r.Output.Split('\n').Where(l => l.Contains("rror") || l.Contains("xception") || l.Contains("budget")).Take(20)));
        return (GateImage.Solid(W, H, 0, 0, 0), r.Output, new());
    }
    var scr = new Dictionary<string, (int x, int y)>();
    foreach (var line in r.Output.Split('\n'))
        if (line.StartsWith("SCREEN ", StringComparison.Ordinal)) { var p = line.Trim().Split(' '); scr[p[1]] = (int.Parse(p[2]), int.Parse(p[3])); }
    return (GateImage.Load(png), r.Output, scr);
}

(double r, double g, double b) Px(GateImage im, (int x, int y) p)
{
    int x = p.x * im.Width / W, y = p.y * im.Height / H, k = Math.Max(2, im.Width / W * 3);
    double R = 0, G = 0, B = 0; int n = 0;
    for (int dy = -k; dy <= k; dy++) for (int dx = -k; dx <= k; dx++) { var (r, g, b) = im[Math.Clamp(x + dx, 0, im.Width - 1), Math.Clamp(y + dy, 0, im.Height - 1)]; R += r; G += g; B += b; n++; }
    return (R / n, G / n, B / n);
}
double Dist((double r, double g, double b) a, (double r, double g, double b) b) => Math.Max(Math.Abs(a.r - b.r), Math.Max(Math.Abs(a.g - b.g), Math.Abs(a.b - b.b)));
string Fmt((double r, double g, double b) c) => $"({c.r:F0},{c.g:F0},{c.b:F0})";

// ── every frame feature on ──
var (gl, glLog, scrGl) = Run("gl", "full");
var (wg, wgLog, scrWg) = Run("webgpu", "full");
var scr = scrGl.Count > 0 ? scrGl : scrWg;
string[] Budget(string log) => log.Split('\n').Where(l => l.Contains("texture budget:", StringComparison.Ordinal)).Select(l => l.Trim()).ToArray();

var glBudget = Budget(glLog);
Gate.Check("GL: one budget line, the over program", glBudget.Length >= 1 && glBudget.All(l => l.Contains("smp_hook1")),
    glBudget.Length == 0 ? "none" : $"{glBudget.Length}: {glBudget[0]}");
if (glBudget.Length > 0)
{
    var l = glBudget[0];
    Gate.Check("GL: names count, limit, material vs frame", l.Contains("needs 20 fragment samplers") && l.Contains("the limit is 16") && l.Contains("material 14") && l.Contains("frame 6")
        && l.Contains("u_shadowCascades") && l.Contains("u_envMap") && l.Contains("uSmpD") && l.Contains("[sun=cascades spots=2 point ibl]"), l.Length > 160 ? l[..160] + "…" : l);
}
Gate.Check("GL: the budget program compiled", !glLog.Contains("smp_hook3") || !Budget(glLog).Any(b => b.Contains("smp_hook3")), "no budget line for smp_hook3");
var wgBudget = Budget(wgLog);
Gate.Check("WebGPU: no budget line, nothing skipped", wgBudget.Length == 0 && Gate.Has(wgLog, "shader_failed=0") && Gate.Has(wgLog, "errors=0"),
    wgBudget.Length == 0 ? Gate.Text(wgLog, @"(shader_failed=\d+)") ?? "?" : wgBudget[0]);

// per-program sampler counts (the report)
var glRep = glLog.Split('\n').Where(l => l.StartsWith("[samplers] gl ", StringComparison.Ordinal)).Select(l => l.Trim()).ToList();
var wgRep = wgLog.Split('\n').Where(l => l.StartsWith("[samplers] webgpu ", StringComparison.Ordinal)).Select(l => l.Trim()).ToList();
foreach (var l in glRep.Where(l => l.Contains("hook_smp"))) Gate.Info(l);
foreach (var l in wgRep.Where(l => l.Contains("hook_smp"))) Gate.Info(l);
// GL counts a program's active samplers over both stages (the skinned program's joint buffer is a vertex sampler); the
// census splits them per stage — the per-stage limit is what the driver enforces
Gate.Check("GL: budget program = 16 fragment samplers", glRep.Any(l => l.Contains("hook_smp_hook3_physical") && l.Contains("_static") && l.EndsWith(": 16 active samplers (fragment 16, vertex 0)"))
    && glRep.Any(l => l.Contains("hook_smp_hook3_physical") && l.Contains("_skinned") && l.EndsWith(": 17 active samplers (fragment 16, vertex 1)")), $"{glRep.Count(l => l.Contains("hook_smp_hook3"))} programs reported");
Gate.Check("WebGPU: over program 20 textures / 16 samplers", wgRep.Any(l => l.Contains("hook_smp_hook1_physical") && l.Contains("fragment textures 20, samplers 16 (2 shared)")),
    wgRep.FirstOrDefault(l => l.Contains("hook_smp_hook1_physical")) ?? "not reported");
Gate.Check("WebGPU: budget program 16 textures / 12 samplers", wgRep.Any(l => l.Contains("hook_smp_hook3_physical") && l.Contains("fragment textures 16, samplers 12 (2 shared)")),
    wgRep.FirstOrDefault(l => l.Contains("hook_smp_hook3_physical")) ?? "not reported");

// one frame variant for every colour program of the frame
var vline = Gate.Text(glLog, @"(\[shaders\][^\n]*)") ?? "";
Gate.Info(vline);
// the physical programs read the probe, the legacy ones never do (SurfaceFrame.For): two keys of ONE frame configuration
var keys = System.Text.RegularExpressions.Regex.Matches(vline, @"\[(sun=[^\]]*)\]:\d+").Select(m => m.Groups[1].Value).ToList();
Gate.Check("GL: one frame configuration (keys)", keys.Count > 0 && keys.All(k => k is "sun=cascades spots=2 point ibl" or "sun=cascades spots=2 point") && keys.Contains("sun=cascades spots=2 point ibl"),
    string.Join(" | ", keys));

// pictures: the objects render (not the floor / sky behind them), GL skips only the over objects, GL == WebGPU elsewhere
var floorGl = Px(gl, (W / 2, H - 40));
foreach (var n in new[] { "budget", "plain", "skin_budget", "skin_plain" })
{
    if (!scr.TryGetValue(n, out var p)) { Gate.Check($"{n}: on screen", false, "no SCREEN line"); continue; }
    var a = Px(gl, p); var b = Px(wg, p);
    Gate.Check($"{n}: renders on both, GL == WebGPU", Dist(a, b) < 10 && (a.r + a.g + a.b) > 30, $"GL {Fmt(a)} WebGPU {Fmt(b)}");
}
if (scr.TryGetValue("budget", out var bp))
{
    var c = Px(gl, bp);
    Gate.Check("budget: its own colour (orange maps)", c.r > c.b + 20, Fmt(c));
}
foreach (var n in new[] { "over", "skin_over" })
{
    if (!scr.TryGetValue(n, out var p)) continue;
    var a = Px(gl, p); var b = Px(wg, p);
    // WebGPU: the green over material; GL: skipped (what is behind it shows instead: not the material's green)
    Gate.Check($"{n}: WebGPU draws it, GL skips it", b.g > b.r + 15 && Dist(a, b) > 15, $"GL {Fmt(a)} WebGPU {Fmt(b)}");
}
// GL == WebGPU outside the over objects (their screen boxes masked)
var masked = new List<(int x0, int y0, int x1, int y1)>();
foreach (var n in new[] { "over", "skin_over" }) if (scr.TryGetValue(n, out var p)) masked.Add(n == "over" ? (p.x - 95, p.y - 95, p.x + 95, p.y + 95) : (p.x - 70, p.y - 160, p.x + 70, p.y + 120));
long diff = 0, total = 0;
for (int y = 0; y < Math.Min(gl.Height, wg.Height); y++)
    for (int x = 0; x < Math.Min(gl.Width, wg.Width); x++)
    {
        int sx = x * W / gl.Width, sy = y * H / gl.Height;
        if (masked.Any(m => sx >= m.x0 && sx <= m.x1 && sy >= m.y0 && sy <= m.y1)) continue;
        total++;
        var (r1, g1, b1) = gl[x, y]; var (r2, g2, b2) = wg[x, y];
        if (Math.Max(Math.Abs(r1 - r2), Math.Max(Math.Abs(g1 - g2), Math.Abs(b1 - b2))) > 8) diff++;
    }
double pct = 100.0 * diff / Math.Max(1, total);
Gate.Check("GL == WebGPU (over objects masked)", pct < 1.0, $"{pct:F3}% of pixels differ by more than 8");

// ── no shadows / probe: the over material fits GL's budget there ──
var (glP, glPLog, _) = Run("gl", "plain");
var (wgP, wgPLog, _) = Run("webgpu", "plain");
Gate.Check("plain frame: no budget line (GL, WebGPU)", Budget(glPLog).Length == 0 && Budget(wgPLog).Length == 0, $"GL {Budget(glPLog).Length}, WebGPU {Budget(wgPLog).Length}");
var plRep = glPLog.Split('\n').Where(l => l.StartsWith("[samplers] gl hook_smp_hook1_physical", StringComparison.Ordinal)).Select(l => l.Trim()).ToList();
foreach (var l in plRep) Gate.Info(l);
Gate.Check("plain frame: over program = 16 on GL", plRep.Count > 0 && plRep.All(l => l.Contains("(fragment 16,")), plRep.FirstOrDefault() ?? "not reported");
if (scr.TryGetValue("over", out var op))
{
    var a = Px(glP, op); var b = Px(wgP, op);
    Gate.Check("plain frame: over renders on both", a.g > a.r + 15 && Dist(a, b) < 10, $"GL {Fmt(a)} WebGPU {Fmt(b)}");
}
var vp = Gate.Text(glPLog, @"(\[shaders\][^\n]*)") ?? "";
Gate.Check("plain frame: its own variant", vp.Contains("keys=[sun=none spots=0]:"), vp.Length > 0 ? vp[(vp.IndexOf("keys=") is int k2 and >= 0 ? k2 : 0)..] : "no [shaders] line");

// ── one opaque capture (the frame pipeline's grab feeds transmission; none when nothing reads it) ──
(int pipe, int trans, int mips, int skipped) Caps(string log)
{
    var lines = log.Split('\n').Where(l => l.StartsWith("CAPTURES ", StringComparison.Ordinal)).ToList();
    if (lines.Count < 2) return (-1, -1, -1, -1);
    int V(string l, string k) => int.Parse(System.Text.RegularExpressions.Regex.Match(l, k + @"=(\d+)").Groups[1].Value);
    return (V(lines[1], "pipeline") - V(lines[0], "pipeline"), V(lines[1], "transmission") - V(lines[0], "transmission"),
            V(lines[1], "mips") - V(lines[0], "mips"), V(lines[1], "skipped") - V(lines[0], "skipped"));   // over 3 frames
}
foreach (var backend in new[] { "gl", "webgpu" })
{
    GateRun PipeRun(string tag, params string[] extra)
    {
        string png = Gate.TempFile($"samplers_pipe_{tag}_{backend}.png");
        var r = Gate.Exec("dotnet", ["run", "sketches/samplers_test.cs", "--", "--mode", "plain", "--pipeline", .. extra, "--shot", png, "--frames", "8", "--size", $"{W}x{H}", "--dpr", "1", "--nostats"],
                          Gate.Root, Gate.BackendEnvironment(backend, Gate.BackendTempDir(backend)), 240);
        return r;
    }
    var own = PipeRun("own");                         // pipeline without its opaque grab: the renderer's own grab
    var both = PipeRun("both", "--grab", "--haze");   // pipeline grab + a haze card reading it + transmission: ONE capture
    var none = PipeRun("none", "--grab", "--opaque"); // grab requested, nothing reads it: no capture
    var cOwn = Caps(own.Output); var cBoth = Caps(both.Output); var cNone = Caps(none.Output);
    Gate.Check($"{backend}: one capture feeds glass + haze", both.Ok && cBoth == (3, 0, 3, 0), $"3 frames: pipeline {cBoth.pipe}, own {cBoth.trans}, mip chains {cBoth.mips}, skipped {cBoth.skipped}");
    Gate.Check($"{backend}: own grab without the pipeline's", own.Ok && cOwn == (0, 3, 3, 0), $"3 frames: pipeline {cOwn.pipe}, own {cOwn.trans}, mip chains {cOwn.mips}");
    Gate.Check($"{backend}: nothing reads it, no capture", none.Ok && cNone == (0, 0, 0, 3), $"3 frames: pipeline {cNone.pipe}, own {cNone.trans}, skipped {cNone.skipped}");
    // the glass refracts the same picture from either capture (the haze card sits elsewhere: compare without it)
    var grabOnly = PipeRun("grab", "--grab");
    string pa = Gate.TempFile($"samplers_pipe_own_{backend}.png"), pb = Gate.TempFile($"samplers_pipe_grab_{backend}.png");
    if (own.Ok && grabOnly.Ok && File.Exists(pa) && File.Exists(pb))
    {
        var d = GateImage.Compare(GateImage.Load(pa), GateImage.Load(pb), 0, 8);
        Gate.Check($"{backend}: same picture from either capture", d.MaxChannelDiff <= 1, $"max channel diff {d.MaxChannelDiff}, {d.PercentOver(0):F3}% differ");
    }
    else Gate.Check($"{backend}: same picture from either capture", false, "runs failed");
}

// comparison strip for the docs / reviewers
string? shotsDir = Environment.GetEnvironmentVariable("BDV_SAMPLERS_SHOTS");
if (shotsDir != null)
{
    Directory.CreateDirectory(shotsDir);
    GateImage.WriteComparison(gl, wg, null, Path.Combine(shotsDir, "samplers_full_gl_vs_webgpu.png"), "GL (OVER SKIPPED)", "WEBGPU", 4, 1);
    GateImage.WriteComparison(glP, wgP, null, Path.Combine(shotsDir, "samplers_plain_gl_vs_webgpu.png"), "GL PLAIN FRAME", "WEBGPU PLAIN FRAME", 4, 1);
}

return Gate.Report("SAMPLERS GATE PASSED: frame variants, budget errors survivable, WebGPU past GL's 16", "SAMPLERS GATE FAILED");

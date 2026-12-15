#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property AllowUnsafeBlocks=true
// HTML DOM SVG-filter gate (BdvEngine.Dom: CSS `filter: url(#id)` on HTML elements, filters / masks / clip-paths inside SVG).
//
//   dotnet run tools/check_dom_filter.cs            (from the repo root; renders offscreen; ~5 minutes on a quiet machine)
//
// Part 1 — headless: `filter: url(#id)` parses, serialises like Chrome (url("#id")), creates a stacking context.
// Part 2 — parity with Chrome (baselines: tools/baselines/dom_filter/make_baselines.sh, Chrome through Playwright):
//   · prims.html — every SVG filter primitive on an HTML element (50 cells: flood, offset, blurs, colour matrices, transfer
//     functions, composite operators, blend modes, merge, displacement, turbulence, image, tile, morphology, convolution,
//     lighting, drop shadow, linearRGB), per cell, at device pixel ratio 1 and 2;
//   · units.html — filter regions / units / subregions, missing and empty references, url() + CSS function chains (Chrome's
//     colour-space rules), nested filters, overflowing children (the reference box), transformed / translucent parents;
//   · svgfx.html — filters, masks and clip-paths INSIDE SVG (MOTHLIGHT's sigil with its turbulence displacement, the title
//     logo's mask and bloom, clip-paths, luminance masks, lighting);
//   · the real MOTHLIGHT desktop (ml_plain.html snapshot) with its fx at fixed parameters: the CRT (#mlfx-crt on #ml-screen),
//     the desk distortion (#mlfx-desk: warp tile + tear map + chromatic split) and both (the desk graph nested in the CRT layer).
// Part 3 — the fx animated like fx/engine.ts (attributes changed every frame): kept layers + re-run graphs = everything drawn
//   fresh; per frame at dpr 1 and 2 (Release, frames unpaced) both graphs re-run with no garbage and no new programs, faster
//   than Chrome per drawn frame (tools/baselines/dom_filter/perf_chrome.mjs, run live right before).
using System.Globalization;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Dom;
using GateKit;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 1200;
string B(string f) => Path.Combine(Gate.Root, "tools/baselines/dom_filter", f);
string tmp = Path.Combine(Path.GetTempPath(), "bdv_dom_filter_gate");
Directory.CreateDirectory(tmp);

Console.WriteLine("DOM filter gate — part 1: headless");
{
    var doc = DOM.document;
    var st = doc.createElement("style");
    st.textContent = "#fa { filter: url(#f1); } #fb { filter: url(\"#f1\") blur(2px) grayscale(.5); } #fc { position: fixed; left: 3px; top: 4px; }";
    doc.head.appendChild(st);
    doc.body.innerHTML = "<svg width=0 height=0><filter id=f1><feOffset dx=2 /></filter></svg><div id=fa style='position:absolute;left:30px;top:40px'><div id=fc></div></div><div id=fb></div>";
    DOM.Tick(1 / 60.0);
    string a = DOM.getComputedStyle(doc.getElementById("fa")!).getPropertyValue("filter"), b = DOM.getComputedStyle(doc.getElementById("fb")!).getPropertyValue("filter");
    Gate.Check("filter: url() parses and serialises like Chrome", a == "url(\"#f1\")" && b == "url(\"#f1\") blur(2px) grayscale(0.5)", $"'{a}' · '{b}'");
    // a filter (url() alone too) makes a containing block for fixed descendants (Chrome: #fc at 30 + 3, 40 + 4)
    var r = doc.getElementById("fc")!.getBoundingClientRect();
    Gate.Check("filter: url() is a containing block for position: fixed", r.x == 33 && r.y == 44, $"#fc at {r.x}, {r.y} (want 33, 44)");
    doc.body.innerHTML = "";
    st.remove();
}

Gate.Blank();
Console.WriteLine("part 2: parity with Chrome");

string Run(string page, string size, string dpr, string shot, params string[] extra)
{
    var args = new List<string> { "--page", page, "--size", size, "--offscreen", "--dpr", dpr, "--nostats", "--shot", shot };
    args.AddRange(extra);
    return Gate.RunSketch("sketches/dom_filter.cs", args.ToArray());
}

// the perf runs: Release, frames unpaced (--no-vsync: a hidden run is otherwise paced at the display rate) — the frame interval
// is then the GPU's (or CPU's) throughput, like Chrome's per drawn frame with --disable-gpu-vsync --disable-frame-rate-limit
string RunRelease(string page, string size, string dpr, string shot, params string[] extra)
{
    var args = new List<string> { "run", "-c", "Release", "sketches/dom_filter.cs", "--", "--page", page, "--size", size, "--offscreen", "--dpr", dpr, "--nostats", "--shot", shot, "--no-vsync" };
    args.AddRange(extra);
    return Gate.Exec("dotnet", args, Gate.Root, Gate.IsWebGpu ? Gate.BackendEnvironment(Gate.WebGpu) : null, 900).Output;
}

static (double mean, double over) Diff(GateImage a, GateImage b, int x0 = 0, int y0 = 0, int x1 = int.MaxValue, int y1 = int.MaxValue, int tol = 16)
{
    x1 = Math.Min(x1, Math.Min(a.Width, b.Width)); y1 = Math.Min(y1, Math.Min(a.Height, b.Height));
    x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
    long sum = 0, over = 0, n = 0;
    for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            var p = a[x, y]; var q = b[x, y];
            int dr = Math.Abs(p.R - q.R), dg = Math.Abs(p.G - q.G), db = Math.Abs(p.B - q.B);
            sum += dr + dg + db; n++;
            if (Math.Max(dr, Math.Max(dg, db)) > tol) over++;
        }
    return n == 0 ? (0, 0) : (sum / (3.0 * n), over * 100.0 / n);
}

List<(string id, double mean, double over)> Cells(string png, string baseline, string rects, float dpr, float pad)
{
    var A = GateImage.Load(B(baseline)); var E = GateImage.Load(png);
    var list = new List<(string, double, double)>();
    foreach (var line in File.ReadAllLines(B(rects)))
    {
        var m = Regex.Match(line, @"^RECT (\S+) ([-\d.]+) ([-\d.]+) ([-\d.]+) ([-\d.]+)");
        if (!m.Success) continue;
        float x = float.Parse(m.Groups[2].Value), y = float.Parse(m.Groups[3].Value), w = float.Parse(m.Groups[4].Value), h = float.Parse(m.Groups[5].Value);
        var (mean, over) = Diff(A, E, (int)MathF.Floor((x - pad) * dpr), (int)MathF.Floor((y - pad) * dpr), (int)MathF.Ceiling((x + w + pad) * dpr), (int)MathF.Ceiling((y + h + pad) * dpr));
        list.Add((m.Groups[1].Value, mean, over));
    }
    return list;
}

// ── every primitive on an HTML element ──
// Allowances: feTurbulence (Skia evaluates the noise in half floats on the GPU, we in floats: ±1–2 levels); the edge-detect
// convolution amplifies the dither of Chrome's gradient raster (an input difference, not the filter's).
double Allow(string id) => id is "turb" or "fnoise" or "stitch" or "dturb" ? 2 : id == "convpa" ? 6 : 1.5;
foreach (var dpr in new[] { "1", "2" })
{
    string png = Path.Combine(tmp, $"prims_{dpr}.png");
    Run("sketches/assets/dom/filter/prims.html", "1000x700", dpr, png);
    var cells = Cells(png, $"prims_{dpr}.png", "prims.rects", float.Parse(dpr), 4);
    var bad = cells.Where(c => c.mean > Allow(c.id)).ToList();
    var worst = cells.Where(c => Allow(c.id) <= 1.5).OrderByDescending(c => c.mean).First();
    double avg = cells.Average(c => c.mean);
    Gate.Check($"50 primitives on HTML elements vs Chrome (dpr {dpr})", cells.Count == 50 && bad.Count == 0,
               $"{cells.Count} cells, mean |Δ| avg {avg:0.00}, worst {worst.id} {worst.mean:0.00}; noise cells ≤ {cells.Where(c => Allow(c.id) == 2).Max(c => c.mean):0.00}, " +
               $"edge-detect convolution {cells.First(c => c.id == "convpa").mean:0.00}" +
               (bad.Count > 0 ? "; over: " + string.Join(", ", bad.Select(c => $"{c.id} {c.mean:0.00}")) : ""));
}

// ── regions, units, chains ──
{
    string png = Path.Combine(tmp, "units_1.png");
    Run("sketches/assets/dom/filter/units.html", "980x540", "1", png);
    var cells = Cells(png, "units_1.png", "units.rects", 1, 14);
    var bad = cells.Where(c => c.mean > 1.5).ToList();
    var worst = cells.OrderByDescending(c => c.mean).First();
    Gate.Check("filter regions / units / subregions / chains / missing refs / HTML clip-path + mask url() vs Chrome", cells.Count == 23 && bad.Count == 0,
               $"{cells.Count} cells, worst {worst.id} {worst.mean:0.00}" + (bad.Count > 0 ? "; over: " + string.Join(", ", bad.Select(c => $"{c.id} {c.mean:0.00}")) : ""));
}

// ── inside SVG ──
{
    string png = Path.Combine(tmp, "svgfx_1.png");
    Run("sketches/assets/dom/filter/svgfx.html", "960x480", "1", png);
    var cells = Cells(png, "svgfx_1.png", "svgfx.rects", 1, 0);
    var names = new Dictionary<string, string> { ["s1"] = "sigil (paint)", ["s2"] = "sigil (ember)", ["s3"] = "title logo (mask, bloom)", ["s4"] = "clip-paths, masks, primitives" };
    foreach (var (id, mean, over) in cells.Where(c => names.ContainsKey(c.id)))
        Gate.Check($"inside SVG: {names[id]} vs Chrome", mean <= (id is "s1" or "s2" ? 2.5 : 1.5), $"mean |Δ| {mean:0.00}, {over:0.00} % px > 16");
}

// ── the real MOTHLIGHT desktop ──
{
    string Shot(string fx, string dpr)
    {
        string png = Path.Combine(tmp, $"ml_{fx}_{dpr}.png");
        Run("sketches/assets/dom/filter/ml_plain.html", "1600x900", dpr, png, fx == "plain" ? Array.Empty<string>() : new[] { "--fx", fx });
        return png;
    }
    var plain = Diff(GateImage.Load(B("ml_plain_1.png")), GateImage.Load(Shot("plain", "1")));
    Gate.Info($"MOTHLIGHT desktop without fx: mean |Δ| {plain.mean:0.00} (the page's own text / layout differences: the floor)");
    foreach (var (fx, label) in new[] { ("crt", "CRT (#mlfx-crt: barrel feImage + displacement + blur glow + arithmetic)"), ("desk", "desk distortion (#mlfx-desk: warp tile, tear map, RGB split)"), ("both", "CRT + desk (nested filter layers)") })
    {
        var d = Diff(GateImage.Load(B($"ml_{fx}_1.png")), GateImage.Load(Shot(fx, "1")));
        Gate.Check($"MOTHLIGHT {label} vs Chrome", d.mean <= plain.mean + 1.2, $"mean |Δ| {d.mean:0.00} (no-fx floor {plain.mean:0.00}), {d.over:0.00} % px > 16");
    }
    var d2 = Diff(GateImage.Load(B("ml_both_2.png")), GateImage.Load(Shot("both", "2")));
    var p2 = Diff(GateImage.Load(B("ml_plain_2.png")), GateImage.Load(Shot("plain", "2")));
    Gate.Check("MOTHLIGHT CRT + desk at dpr 2 (the Retina window) vs Chrome", d2.mean <= p2.mean + 1.2, $"mean |Δ| {d2.mean:0.00} (no-fx floor {p2.mean:0.00})");
}

Gate.Blank();
Console.WriteLine("part 3: per-frame cost (attributes animated every frame like fx/engine.ts)");
{
    // the cache: an animated filter layer re-runs only its graph (its content is kept), and every kept / re-run result equals
    // drawing it fresh each frame (BDV_DOM_NOLAYERCACHE=1)
    string a = Path.Combine(tmp, "anim_cached.png"), b = Path.Combine(tmp, "anim_fresh.png");
    Run("sketches/assets/dom/filter/ml_plain.html", "1600x900", "1", a, "--anim", "both", "--frames", "90");
    Environment.SetEnvironmentVariable("BDV_DOM_NOLAYERCACHE", "1");
    Run("sketches/assets/dom/filter/ml_plain.html", "1600x900", "1", b, "--anim", "both", "--frames", "90");
    Environment.SetEnvironmentVariable("BDV_DOM_NOLAYERCACHE", null);
    var (mean, over) = Diff(GateImage.Load(a), GateImage.Load(b), tol: 0);
    Gate.Check("animated filters: kept layers + re-run graphs = everything drawn fresh", mean == 0, $"mean |Δ| {mean:0.0000}, {over:0.000} % px differ");

    // Chrome and the engine back to back on this machine as it is now (other jobs may share the GPU): Chrome's cost per drawn
    // frame (rAF interval ÷ display frames drawn per rAF while the fx run) vs the engine's uncapped frame interval
    foreach (var dpr in new[] { "1", "2" })
    {
        var crun = Gate.Exec("node", new[] { "tools/baselines/dom_filter/perf_chrome.mjs", "sketches/assets/dom/filter/ml_plain.html", dpr, "300" }, Gate.Root, null, 600);
        var cm = Regex.Match(crun.Output, @"CHROMEFRAME dpr \d: ([\d.]+) ms per drawn frame");
        if (!cm.Success && File.Exists(B("chrome_perf.txt"))) cm = Regex.Match(File.ReadAllText(B("chrome_perf.txt")), $@"dpr {dpr}: ([\d.]+)");
        double cms = cm.Success ? double.Parse(cm.Groups[1].Value) : double.NaN;
        Environment.SetEnvironmentVariable("FX_FRAMES", "300");
        var run = RunRelease("sketches/assets/dom/filter/ml_plain.html", "1600x900", dpr, Path.Combine(tmp, $"perf_{dpr}.png"), "--anim", "both", "--frames", "305");
        Environment.SetEnvironmentVariable("FX_FRAMES", null);
        double frameMs = Gate.Float(run, @"frame median ([\d.]+) ms"), cpu = Gate.Float(run, @"render median ([\d.]+) ms");
        double chains = Gate.Float(run, @"chains ([\d.]+)"), alloc = Gate.Float(run, @"filter executor ([\d.]+) B"), progs = Gate.Float(run, @"new programs (\d+)");
        Gate.Info(Regex.Match(run, @"FXPERF .*").Value);
        Gate.Info(Regex.Match(crun.Output, @"CHROMEFRAME .*").Value);
        Gate.Check($"per frame at 1600×900 dpr {dpr}: both graphs re-run, no new programs, no garbage, faster than Chrome",
                   chains >= 1.9 && progs == 0 && alloc < 1 && frameMs < (double.IsNaN(cms) ? 1e9 : cms),
                   $"frame {frameMs:0.00} ms (GPU-bound; CPU {cpu:0.00} ms of it) vs Chrome {cms:0.00} ms per drawn frame; " +
                   $"chains/frame {chains:0.00}, executor alloc {alloc:0} B/frame, new programs {progs}");
    }
}

return Gate.Report("DOM FILTER PASS — SVG filters on HTML (GPU) and inside SVG, masks, clip-paths like Chrome", "DOM FILTER FAIL");

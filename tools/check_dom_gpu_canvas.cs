#:project GateKit/GateKit.csproj
// GPU canvas gate (dom-gpu): canvas.getGpuContext() — a DOM <canvas> whose drawing buffer is an engine RenderTexture,
// composited by the DOM's GPU painter with no CPU copy — and the WebGPU full-screen-pass latency, on WebGPU AND OpenGL.
//
//   dotnet run tools/check_dom_gpu_canvas.cs [-- --no-latency] [-- --shots <dir>]
//
// 1. sketches/dom_gpu_canvas.cs --mode pixels: 16 cases (1:1, scaled, pixelated, z-order between positioned divs, opacity,
//    a cached opacity group whose canvas changes after its first paint, transform, mix-blend-mode, filter + border-radius,
//    object-fit, a float texture through an 8-bit canvas, alpha:false, premultipliedAlpha:false, a top-down texture, a
//    component's canvas through a ref, a drawing-buffer resize). Each GPU canvas cell must equal the same page with 2D
//    canvases holding the same pixels, pixel for pixel; orientation probes; drawImage(gpuCanvas); no readback while
//    the GPU canvases are shown; WebGPU == GL.
// 2. --mode perf: 6 animated 960x540 GPU canvases: 0 readbacks per frame, CPU per frame vs the interim readback path.
// 3. sketches/gpu_pass_latency.cs: R full-screen passes into ONE target cost what GL pays (render passes merged, clears
//    inside the pass), the blocking 1-pixel readback; numbers for both backends.
using GateKit;
using System.Globalization;
using System.Text.RegularExpressions;

var argv = Environment.GetCommandLineArgs();
bool latency = !argv.Contains("--no-latency");
string? shotsDir = argv.SkipWhile(a => a != "--shots").Skip(1).FirstOrDefault();

var shots = new Dictionary<string, GateImage>();
foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
{
    string B = backend == Gate.Gl ? "GL    " : "WebGPU";
    string png = Gate.TempFile($"gpucanvas_{backend}.png");
    string o = Gate.RunSketchOn(backend, "sketches/dom_gpu_canvas.cs", "--mode", "pixels", "--shot", png, "--size", "1280x720",
        "--offscreen", "--dpr", "1", "--nostats", "--frames", "30");
    if (!Gate.Has(o, "GPUCANVAS report")) { Console.Error.WriteLine($"  {backend}: no report\n{o}"); return 1; }
    var im = GateImage.Load(png);
    shots[backend] = im;
    float k = im.Width / 1280f;
    int worstPeak = 0;
    foreach (Match m in Regex.Matches(o, @"GPUCANVAS cell (.+?) (\d+) (\d+) (\d+) (\d+)\r?\n"))
    {
        string name = m.Groups[1].Value;
        int x = int.Parse(m.Groups[2].Value), y = int.Parse(m.Groups[3].Value), w = int.Parse(m.Groups[4].Value), h = int.Parse(m.Groups[5].Value);
        int peak = 0, over = 0; long sum = 0, n = 0;
        for (int yy = (int)(y * k); yy < (int)((y + h) * k); yy++)
            for (int xx = (int)(x * k); xx < (int)((x + w) * k); xx++)
            {
                var a = im[xx, yy]; var b = im[xx + (int)(640 * k), yy];
                int dv = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
                peak = Math.Max(peak, dv); sum += dv; n++; if (dv > 1) over++;
            }
        worstPeak = Math.Max(worstPeak, peak);
        Gate.Check($"{B} {name,-15} GPU canvas == 2D canvas", peak == 0, $"max |Δ| {peak}, mean {(double)sum / n:F3}, {over} px > 1");
    }
    var probe = Regex.Match(o, @"GPUCANVAS probe top-left (\d+),(\d+),(\d+),(\d+) bottom-left (\d+),(\d+),(\d+)");
    int P(int g) => int.Parse(probe.Groups[g].Value);
    Gate.Check($"{B} upright: the picture's top-left marker is row 0 of the snapshot", probe.Success && P(1) > 200 && P(2) < 30 && P(4) == 255 && !(P(5) > 200 && P(6) < 30), probe.Value);
    // the same probe on screen: the exact 1:1 cell's canvas at (5+15, 4+15), its top-left texel = the red marker
    var px = im[(int)((5 + 15 + 2) * k), (int)((4 + 15 + 2) * k)];
    Gate.Check($"{B} upright on screen", px.R > 200 && px.G < 40 && px.B < 40, $"{px}");
    Gate.Check($"{B} drawImage(gpuCanvas) into a 2D canvas = its pixels", Gate.Int(o, @"drawImage\(gpuCanvas\) maxdiff (\d+)") == 0, Gate.Text(o, @"(drawImage\(gpuCanvas\) maxdiff \d+)") ?? "?");
    Gate.Check($"{B} toDataURL of a GPU canvas", Gate.Has(o, "GPUCANVAS toDataURL ok"), "");
    Gate.Check($"{B} a GPU canvas is an element, not the page's WebGL surface; one context; buffer size = attributes",
        Gate.Has(o, "isWebGLSurface False gpuContext same size 60x40"), Gate.Text(o, @"GPUCANVAS (isWebGLSurface.*)") ?? "?");
    int rb = Gate.Int(o, @"readbacks frames 16-24 (\d+)");
    Gate.Check($"{B} no readback while 16 GPU canvases are shown (8 frames)", rb == 0, $"{rb} readbacks");
    if (shotsDir != null) { Directory.CreateDirectory(shotsDir); im.SavePng(Path.Combine(shotsDir, $"gate_pixels_{backend}.png")); }
}

var d = GateImage.Compare(shots[Gate.WebGpu], shots[Gate.Gl], 1, 8);
Gate.Info($"WebGPU vs GL: {d}");
Gate.Check("WebGPU and OpenGL draw the same page", !d.SizeMismatch && d.PercentOver(8) < 0.05, d.ToString());

// ── perf: zero readbacks per frame, CPU per frame vs the interim readback path ──
foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
{
    string B = backend == Gate.Gl ? "GL    " : "WebGPU";
    var run = Gate.TryRunSketchOn(backend, "sketches/dom_gpu_canvas.cs", ["--mode", "perf", "--size", "1600x900", "--offscreen", "--dpr", "1", "--nostats"], 300);
    string o = run.Output;
    var g = Regex.Match(o, @"GPUCANVAS perf gpu: .*?\(median\) ([\d.]+) ms, content \+ DOM GPU ([\d.]+) ms \(min\) ([\d.]+) \(mean\), readbacks/frame ([\d.]+)");
    var r = Regex.Match(o, @"GPUCANVAS perf readback: .*?\(median\) ([\d.]+) ms, content \+ DOM GPU ([\d.]+) ms \(min\) ([\d.]+) \(mean\), readbacks/frame ([\d.]+)");
    if (!g.Success || !r.Success) { Gate.Check($"{B} perf run", false, o.Length > 600 ? o[^600..] : o); continue; }
    double F(Match m, int i) => double.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture);
    Gate.Info($"{B} 6 animated 960x540 canvases: GPU canvas CPU {F(g, 1):F2} ms/frame, content + DOM GPU {F(g, 2):F3} ms | interim readback path CPU {F(r, 1):F2} ms/frame, content + DOM GPU {F(r, 2):F3} ms");
    Gate.Check($"{B} GPU canvases: 0 readbacks per frame", F(g, 4) == 0, $"{F(g, 4)} per frame (interim path: {F(r, 4)})");
    Gate.Check($"{B} GPU canvas costs less CPU than the readback path", F(g, 1) < F(r, 1), $"{F(g, 1):F2} vs {F(r, 1):F2} ms");
}

// ── full-screen pass latency (both backends) ──
if (latency)
{
    var lat = new Dictionary<string, Dictionary<string, double>>();
    foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
    {
        var run = Gate.TryRunSketchOn(backend, "sketches/gpu_pass_latency.cs", ["--hidden", "--nostats", "--size", "640x360"], 600);
        var v = new Dictionary<string, double>();
        foreach (Match m in Regex.Matches(run.Output, @"PASSLAT (.+?) = ([\d.]+) ms")) v[m.Groups[1].Value] = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        lat[backend] = v;
        foreach (var (key, ms) in v) Gate.Info($"{(backend == Gate.Gl ? "GL    " : "WebGPU")} {key}: {ms:F3} ms");
        var cnt = Regex.Match(run.Output, @"PASSLAT counters: (.*)");
        if (cnt.Success) Gate.Info($"WebGPU {cnt.Groups[1].Value}");
    }
    double W(string b, string key) => lat[b].FirstOrDefault(p => p.Key.StartsWith(key)).Value;
    double oneW = W(Gate.WebGpu, "R=12 noise passes, ONE target"), oneG = W(Gate.Gl, "R=12 noise passes, ONE target");
    double distW = W(Gate.WebGpu, "R=48 noise passes (distinct"), distG = W(Gate.Gl, "R=48 noise passes (distinct");
    Gate.Check("WebGPU: passes into ONE target merge like GL's (per render < 0.4 x a distinct-target pass)", oneW > 0 && oneW < 0.4 * distW, $"{oneW:F3} vs {distW:F3} ms (GL {oneG:F3} vs {distG:F3})");
    Gate.Check("WebGPU: a distinct-target pass costs what GL's does (within 30 %)", distW > 0 && distW < 1.3 * distG, $"{distW:F3} vs GL {distG:F3} ms");
    double syncW = W(Gate.WebGpu, "sync"), syncG = W(Gate.Gl, "sync");
    Gate.Check("WebGPU: a blocking 1-pixel readback waits no 1 ms sleeps (< 1.2 ms)", syncW > 0 && syncW < 1.2, $"{syncW:F3} ms (GL {syncG:F3})");
}

return Gate.Report("DOM GPU CANVAS PASS — GPU canvases in DOM paint order with zero copies, merged passes, both backends", "DOM GPU CANVAS FAIL");

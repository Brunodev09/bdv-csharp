#:project GateKit/GateKit.csproj
// [perf-canvas] Canvas2D GPU raster gate (Chrome's accelerated 2D canvas): a canvas the DOM shows draws on the GPU.
//
//   dotnet run tools/check_canvas_gpu.cs [-- --no-perf]
//
// 1. sketches/canvas_gpu.cs on WebGPU and GL: the scenes of tools/baselines/canvas_gpu/scenes.json drawn twice into DOM
//    canvases — GPU raster (Accelerated = true) and CPU raster (false) — and read back. Compared with Chrome's accelerated
//    canvas and its software canvas on the same scenes (tools/baselines/canvas_gpu/<i>_chromegpu.rgba / _chromesw.rgba, made by
//    mothlight/scripts/port/canvas-gpu-chrome.mjs): the engine's GPU raster must be as close to Chrome's GPU canvas as Chrome's
//    own software canvas is (mean |Δ| per channel, plus 0.25 of slack); the CPU raster stays Chrome's software canvas.
//    Every scene must really be drawn on the GPU (shadows of colour fills included), WebGPU == GL within 1.
// 2. --mode perf: a title-like animated 2400×1350 canvas (KeyArt's pattern): CPU ms per frame, GPU raster vs CPU raster.
using GateKit;
using System.Globalization;
using System.Text.RegularExpressions;

var argv = Environment.GetCommandLineArgs();
bool perf = !argv.Contains("--no-perf");
Gate.TimeoutSeconds = 300;
Console.WriteLine("Canvas2D GPU raster gate — engine GPU / CPU raster vs Chrome's accelerated / software canvas");

string baseDir = Path.Combine(Gate.Root, "tools", "baselines", "canvas_gpu");
var spec = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(baseDir, "scenes.json"))).RootElement.GetProperty("scenes");
var sizes = spec.EnumerateArray().Select(s => (Name: s.GetProperty("name").GetString()!, W: s.GetProperty("w").GetInt32(), H: s.GetProperty("h").GetInt32())).ToList();

static (double mean, int max) Diff(byte[] a, byte[] b)
{
    // premultiplied comparison: what the canvas shows (a transparent pixel's colour does not count)
    long sum = 0; int mx = 0, n = 0;
    for (int i = 0; i < a.Length; i += 4)
    {
        for (int c = 0; c < 4; c++)
        {
            int va = c == 3 ? a[i + 3] : (a[i + c] * a[i + 3] + 127) / 255, vb = c == 3 ? b[i + 3] : (b[i + c] * b[i + 3] + 127) / 255;
            int d = Math.Abs(va - vb); sum += d; mx = Math.Max(mx, d); n++;
        }
    }
    return ((double)sum / n, mx);
}

var gpuOut = new Dictionary<string, List<byte[]>>();
foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
{
    string B = backend == Gate.Gl ? "GL    " : "WebGPU";
    string dir = Gate.TempFile($"canvas_gpu_{backend}");
    Directory.CreateDirectory(dir);
    string o = Gate.RunSketchOn(backend, "sketches/canvas_gpu.cs", "--out", dir, "--size", "1400x1100", "--offscreen", "--dpr", "1", "--nostats", "--exit-after", "12");
    if (!Gate.Has(o, "CANVASGPU done")) { Console.Error.WriteLine($"  {backend}: no report\n{(o.Length > 1500 ? o[^1500..] : o)}"); return 1; }
    var list = new List<byte[]>();
    for (int i = 0; i < sizes.Count; i++)
    {
        var (name, w, h) = sizes[i];
        var eg = File.ReadAllBytes(Path.Combine(dir, $"{i}_gpu.rgba")); var ec = File.ReadAllBytes(Path.Combine(dir, $"{i}_cpu.rgba"));
        var cg = File.ReadAllBytes(Path.Combine(baseDir, $"{i}_chromegpu.rgba")); var cs = File.ReadAllBytes(Path.Combine(baseDir, $"{i}_chromesw.rgba"));
        list.Add(eg);
        bool onGpu = Regex.IsMatch(o, $@"CANVASGPU scene {i} gpu=True");
        var gg = Diff(eg, cg); var cc = Diff(ec, cs); var chrome = Diff(cg, cs); var gc = Diff(eg, ec);
        bool fallbackScene = name.Contains("fallback");
        Gate.Info($"{B} {name}: engine GPU vs Chrome GPU {gg.mean:F3} (max {gg.max}) | engine CPU vs Chrome software {cc.mean:F3} (max {cc.max}) | Chrome GPU vs Chrome software {chrome.mean:F3} (max {chrome.max}) | engine GPU vs CPU {gc.mean:F3}");
        Gate.Check($"{B} {name}: drawn on the GPU" + (fallbackScene ? " (a shadowed fill included)" : ""), onGpu, onGpu ? "GPU raster" : "CPU (fell back)");
        Gate.Check($"{B} {name}: GPU raster ≈ Chrome's GPU canvas (≤ Chrome's own GPU-vs-software noise + 0.25)", gg.mean <= Math.Max(chrome.mean, 0.5) + 0.25,
            $"{gg.mean:F3} vs Chrome's {chrome.mean:F3}");
        Gate.Check($"{B} {name}: CPU raster = Chrome's software canvas (≤ 0.35)", cc.mean <= 0.35, $"{cc.mean:F3}");
    }
    gpuOut[backend] = list;
}
for (int i = 0; i < sizes.Count; i++)
{
    var d = Diff(gpuOut[Gate.WebGpu][i], gpuOut[Gate.Gl][i]);
    Gate.Check($"WebGPU == GL: {sizes[i].Name}", d.max <= 1, $"mean {d.mean:F4} max {d.max}");
}

if (perf)
{
    double Ms(string raster)
    {
        var run = Gate.TryRunSketchOn(Gate.WebGpu, "sketches/canvas_gpu.cs", ["--mode", "perf", "--raster", raster, "--size", "1400x900", "--offscreen", "--dpr", "1", "--nostats", "--exit-after", "340"], 300);
        var m = Regex.Match(run.Output, @"CANVASGPU perf raster (\w+) record/raster ([\d.]+) ms");
        if (!m.Success) { Gate.Check($"perf run ({raster})", false, run.Output.Length > 600 ? run.Output[^600..] : run.Output); return double.NaN; }
        Gate.Check($"perf run ({raster}) drew with the {raster.ToUpperInvariant()} raster", m.Groups[1].Value == raster, m.Groups[1].Value);
        return double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
    }
    double g1 = Ms("gpu"), c1 = Ms("cpu"), g2 = Ms("gpu"), c2 = Ms("cpu");
    double g = Math.Min(g1, g2), c = Math.Min(c1, c2);
    Gate.Info($"title-like 2400×1350 canvas, CPU per frame for its drawing calls: GPU raster {g1:F2} / {g2:F2} ms, CPU raster {c1:F2} / {c2:F2} ms");
    Gate.Check("the GPU raster costs the CPU under 4 ms a frame", g < 4, $"{g:F2} ms");
    Gate.Check("the GPU raster costs the CPU at least 10× less than the CPU raster", g * 10 < c, $"{g:F2} vs {c:F2} ms");
}
return Gate.Report("CANVAS GPU PASS — the GPU raster draws like Chrome's accelerated canvas", "CANVAS GPU FAIL");

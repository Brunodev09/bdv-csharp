#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [perf-canvas] Canvas2D GPU raster: the scenes of tools/baselines/canvas_gpu/scenes.json drawn into DOM canvases twice — GPU
// raster (Accelerated = true) and CPU raster (Accelerated = false) — read back with getImageData and written as raw straight
// RGBA (<out>/<i>_gpu.rgba, <i>_cpu.rgba). tools/check_canvas_gpu.cs compares them with each other and with Chrome's
// accelerated / software canvas (mothlight/scripts/port/canvas-gpu-chrome.mjs, the same scene file).
//   --mode perf [--raster gpu|cpu] --exit-after 340: a title-like animated 2400×1350 canvas (KeyArt pattern), CPU ms per frame.
//
//   dotnet run -c Release sketches/canvas_gpu.cs -- --out <dir> --size 1400x900 --offscreen --dpr 1 --nostats
using System.Globalization;
using System.Text.Json;
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

var cli = Environment.GetCommandLineArgs();
string Arg(string k, string d) => Array.IndexOf(cli, k) is int i && i >= 0 && i + 1 < cli.Length ? cli[i + 1] : d;
string outDir = Arg("--out", "canvas_gpu_out");
string mode = Arg("--mode", "pixels");
string scenesFile = Arg("--scenes", Path.Combine(AppContext.BaseDirectory.Contains("runfile") ? Directory.GetCurrentDirectory() : Directory.GetCurrentDirectory(), "tools/baselines/canvas_gpu/scenes.json"));
Directory.CreateDirectory(outDir);
var doc0 = JsonDocument.Parse(File.ReadAllText(scenesFile)).RootElement;
var sources = new Dictionary<string, Canvas2D>();
var cases = new List<(string Name, JsonElement Cmds, HTMLCanvasElement Gpu, HTMLCanvasElement Cpu)>();
int frame = 0;
double ms0 = 0, ms1 = 0; int n0 = 0, n1 = 0;
HTMLCanvasElement? perfEl = null; Canvas2D? bg = null, spr = null, dot = null;

static double D(JsonElement e) => e.GetDouble();
static string S(JsonElement e) => e.GetString()!;

void Noise(Canvas2D c, int seed)
{
    int w = c.width, h = c.height;
    var id = c.createImageData(w, h); var d = id.data.Bytes; uint s = (uint)(w * seed + h);
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            s = unchecked(s * 1103515245u + 12345u); int k = (y * w + x) * 4;
            d[k] = (byte)(((int)(x * 255.0 / w + (s >> 28))) & 255); d[k + 1] = (byte)(int)(y * 255.0 / h); d[k + 2] = (byte)(((x ^ y) * 9 + (int)(s >> 25)) & 255);
            d[k + 3] = (byte)((x + y) % 7 == 0 ? 0 : (x * 3 + y) % 5 == 0 ? 120 : 255);
        }
    c.putImageData(id, 0, 0);
}

CanvasGradient Grad(Canvas2D g, JsonElement a, string kind)
{
    CanvasGradient gr; int si;
    if (kind == "lin") { gr = g.createLinearGradient(D(a[1]), D(a[2]), D(a[3]), D(a[4])); si = 5; }
    else if (kind == "rad") { gr = g.createRadialGradient(D(a[1]), D(a[2]), D(a[3]), D(a[4]), D(a[5]), D(a[6])); si = 7; }
    else { gr = g.createConicGradient(D(a[1]), D(a[2]), D(a[3])); si = 4; }
    foreach (var st in a[si].EnumerateArray()) gr.addColorStop(D(st[0]), S(st[1]));
    return gr;
}

void Run(Canvas2D g, JsonElement cmds)
{
    foreach (var a in cmds.EnumerateArray())
    {
        string op = S(a[0]);
        switch (op)
        {
            case "noise": Noise(g, a[1].GetInt32()); break;
            case "fillStyle": g.fillStyle = S(a[1]); break;
            case "strokeStyle": g.strokeStyle = S(a[1]); break;
            case "lin": case "rad": case "conic": g.fillStyle = Grad(g, a, op); break;
            case "fillRect": g.fillRect(D(a[1]), D(a[2]), D(a[3]), D(a[4])); break;
            case "clearRect": g.clearRect(D(a[1]), D(a[2]), D(a[3]), D(a[4])); break;
            case "strokeRect": g.strokeRect(D(a[1]), D(a[2]), D(a[3]), D(a[4])); break;
            case "drawImage": g.drawImage(sources[S(a[1])], D(a[2]), D(a[3])); break;
            case "drawImage5": g.drawImage(sources[S(a[1])], D(a[2]), D(a[3]), D(a[4]), D(a[5])); break;
            case "drawImage9": g.drawImage(sources[S(a[1])], D(a[2]), D(a[3]), D(a[4]), D(a[5]), D(a[6]), D(a[7]), D(a[8]), D(a[9])); break;
            case "setTransform": g.setTransform(D(a[1]), D(a[2]), D(a[3]), D(a[4]), D(a[5]), D(a[6])); break;
            case "translate": g.translate(D(a[1]), D(a[2])); break;
            case "rotate": g.rotate(D(a[1])); break;
            case "scale": g.scale(D(a[1]), D(a[2])); break;
            case "save": g.save(); break;
            case "restore": g.restore(); break;
            case "alpha": g.globalAlpha = D(a[1]); break;
            case "gco": g.globalCompositeOperation = S(a[1]); break;
            case "smoothing": g.imageSmoothingEnabled = a[1].GetBoolean(); break;
            case "beginPath": g.beginPath(); break;
            case "closePath": g.closePath(); break;
            case "moveTo": g.moveTo(D(a[1]), D(a[2])); break;
            case "lineTo": g.lineTo(D(a[1]), D(a[2])); break;
            case "quadraticCurveTo": g.quadraticCurveTo(D(a[1]), D(a[2]), D(a[3]), D(a[4])); break;
            case "bezierCurveTo": g.bezierCurveTo(D(a[1]), D(a[2]), D(a[3]), D(a[4]), D(a[5]), D(a[6])); break;
            case "arc": g.arc(D(a[1]), D(a[2]), D(a[3]), D(a[4]), D(a[5])); break;
            case "ellipse": g.ellipse(D(a[1]), D(a[2]), D(a[3]), D(a[4]), D(a[5]), D(a[6]), D(a[7])); break;
            case "rect": g.rect(D(a[1]), D(a[2]), D(a[3]), D(a[4])); break;
            case "fill": g.fill(); break;
            case "stroke": g.stroke(); break;
            case "clip": g.clip(); break;
            case "lineWidth": g.lineWidth = D(a[1]); break;
            case "font": g.font = S(a[1]); break;
            case "fillText": g.fillText(S(a[1]), D(a[2]), D(a[3])); break;
            case "shadow": g.shadowColor = S(a[1]); g.shadowBlur = D(a[2]); g.shadowOffsetX = D(a[3]); g.shadowOffsetY = D(a[4]); break;
            default: throw new InvalidOperationException("unknown op " + op);
        }
    }
}

Sketch.Run(setup: w =>
{
    var st = document.createElement("style");
    st.textContent = "html, body { margin: 0; background: #000; } canvas { position: absolute; display: block; }";
    document.head.appendChild(st);
    if (mode == "perf")
    {
        // KeyArt's pattern at dpr 1.5: backdrop blit, 300 LED dots + squares ('lighter'), 150 motes, 4 rotated wings, 8 glows
        perfEl = (HTMLCanvasElement)document.createElement("canvas"); perfEl.width = 2400; perfEl.height = 1350;
        perfEl.style.setProperty("width", "1400px"); perfEl.style.setProperty("height", "787px");
        document.body.appendChild(perfEl);
        bg = new Canvas2D(2400, 1350); var bgc = bg.getContext("2d");
        var gr = bgc.createLinearGradient(0, 0, 0, 1350); gr.addColorStop(0, "#05080a"); gr.addColorStop(0.5, "#0e1a1e"); gr.addColorStop(1, "#030405");
        bgc.fillStyle = gr; bgc.fillRect(0, 0, 2400, 1350);
        spr = new Canvas2D(1199, 733); Run(spr, doc0.GetProperty("sources").GetProperty("sprite").GetProperty("cmds"));
        dot = new Canvas2D(32, 32); Run(dot, doc0.GetProperty("sources").GetProperty("dot").GetProperty("cmds"));
        perfEl.canvas.Accelerated = Arg("--raster", "gpu") == "gpu";
        return;
    }
    foreach (var s in doc0.GetProperty("sources").EnumerateObject())
    {
        var c = new Canvas2D(s.Value.GetProperty("w").GetInt32(), s.Value.GetProperty("h").GetInt32());
        Run(c, s.Value.GetProperty("cmds"));
        sources[s.Name] = c;
    }
    int i = 0;
    foreach (var sc in doc0.GetProperty("scenes").EnumerateArray())
    {
        int cw = sc.GetProperty("w").GetInt32(), ch = sc.GetProperty("h").GetInt32();
        HTMLCanvasElement Mk(int x, bool gpu)
        {
            var el = (HTMLCanvasElement)document.createElement("canvas"); el.width = cw; el.height = ch;
            el.style.setProperty("left", x + "px"); el.style.setProperty("top", (i * (ch + 10)) + "px");
            el.canvas.Accelerated = gpu;
            document.body.appendChild(el);
            return el;
        }
        cases.Add((sc.GetProperty("name").GetString()!, sc.GetProperty("cmds"), Mk(0, true), Mk(cw + 10, false)));
        i++;
    }
},
update: (w, dt) =>
{
    frame++;
    if (mode == "perf")
    {
        if (frame < 5) return;
        var g = perfEl!.canvas; double t = frame / 60.0;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        g.setTransform(1, 0, 0, 1, 0, 0); g.globalCompositeOperation = "source-over"; g.globalAlpha = 1; g.drawImage(bg!, 0, 0);
        g.setTransform(1.5, 0, 0, 1.5, 0, 0); g.globalCompositeOperation = "lighter";
        for (int k = 0; k < 300; k++)
        {
            double x = (k * 97 % 1600), y = 60 + (k * 53 % 780), r = 1.5 + (k % 3), b = 0.75 + 0.25 * Math.Sin(t * 0.7 + k);
            g.globalAlpha = b * 0.55; g.drawImage(dot!, x - r * 3.5, y - r * 3.5, r * 7, r * 7);
            g.globalAlpha = b; g.fillStyle = k % 2 == 0 ? "rgba(114,218,208,1)" : "rgba(249,192,123,1)"; g.fillRect(x - r / 2, y - r / 2, r, r);
        }
        g.globalCompositeOperation = "source-over";
        for (int k = 0; k < 150; k++) { double z = 0.15 + (k % 10) / 12.0, sz = 2 + z * z * 10; g.globalAlpha = 0.3 + 0.2 * Math.Sin(t + k); g.drawImage(dot!, (k * 131 + t * 9 * z) % 1600, (k * 71 - t * 6 * z + 9000) % 900, sz, sz); }
        g.globalAlpha = 1; g.setTransform(1, 0, 0, 1, 0, 0);
        double a = 0.03 * Math.Sin(t * 1.16);
        for (int k = 0; k < 4; k++)
        {
            g.save(); g.translate(1500 + (k % 2 == 0 ? -27 : 27), 630); g.rotate(k % 2 == 0 ? -a : a); g.scale(0.97, 1); g.translate(-1500 - (k % 2 == 0 ? -27 : 27), -630);
            g.drawImage(spr!, 1500 - 600 + (k % 2) * 3, 630 - 366); g.restore();
        }
        g.globalCompositeOperation = "lighter";
        for (int e = 0; e < 8; e++)
        {
            double ex = 1500 + (e % 2 == 0 ? -333 : 333), ey = 630 + (e < 4 ? -75 : 200), er = e < 4 ? 80 : 35, R1 = er * 4.2, k2 = 0.7 + 0.2 * Math.Sin(t * 1.9 + e);
            var gr = g.createRadialGradient(ex, ey, 0, ex, ey, R1);
            gr.addColorStop(0, $"rgba(255,90,50,{(0.55 * k2).ToString(CultureInfo.InvariantCulture)})"); gr.addColorStop(1, "rgba(120,0,0,0)");
            g.fillStyle = gr; g.fillRect(ex - R1, ey - R1, R1 * 2, R1 * 2);
        }
        g.globalCompositeOperation = "source-over";
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (frame >= 30) { ms0 += ms; n0++; }
        if (frame == 330)
        {
            Console.WriteLine($"CANVASGPU perf raster {(g.IsGpuRaster ? "gpu" : "cpu")} record/raster {ms0 / n0:F3} ms/frame over {n0} frames");
        }
        return;
    }
    if (frame == 4)
        foreach (var c in cases) { Run(c.Gpu.canvas, c.Cmds); Run(c.Cpu.canvas, c.Cmds); }
    if (frame == 8)
    {
        int i = 0;
        foreach (var c in cases)
        {
            bool wasGpu = c.Gpu.canvas.IsGpuRaster;
            var a = c.Gpu.canvas.getImageData(0, 0, c.Gpu.width, c.Gpu.height).data.Bytes;
            var b = c.Cpu.canvas.getImageData(0, 0, c.Cpu.width, c.Cpu.height).data.Bytes;
            File.WriteAllBytes(Path.Combine(outDir, $"{i}_gpu.rgba"), a);
            File.WriteAllBytes(Path.Combine(outDir, $"{i}_cpu.rgba"), b);
            long sum = 0; int mx = 0;
            for (int k = 0; k < a.Length; k++) { int d = Math.Abs(a[k] - b[k]); sum += d; mx = Math.Max(mx, d); }
            Console.WriteLine($"CANVASGPU scene {i} gpu={wasGpu} mean {(double)sum / a.Length:F4} max {mx} {c.Name}");
            i++;
        }
        Console.WriteLine("CANVASGPU done");
    }
},
hud: w => document.render());

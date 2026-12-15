#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [perf-canvas] Canvas2D cost of an animated full-screen poster (MOTHLIGHT's title key art pattern), headless, CPU raster:
// a 2880×1620 canvas redrawn per frame — an opaque backdrop blit, ~300 LED dots + squares ('lighter', scaled drawImage +
// fillRect), 150 dust motes (scaled drawImage, globalAlpha), a moth of 4 rotated/scaled wing sprites at fractional offsets
// (bilinear, AA edges) + shadow + rim + body, 8 radial-gradient glows ('lighter'). Prints ms/frame, MB allocated/frame, GCs,
// and a checksum of the final pixels (the same before/after an optimisation = the same bytes).
//
//   dotnet run -c Release sketches/canvas_anim_bench.cs -- [--frames 60] [--gpublend 1] [--fast 0|1]
using System.Diagnostics;
using BdvEngine;

int frames = 60; bool gpuBlend = false; bool? fast = null; double R = 1.8;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--frames") frames = int.Parse(args[i + 1]);
    if (args[i] == "--gpublend") gpuBlend = args[i + 1] == "1";
    if (args[i] == "--fast") fast = args[i + 1] == "1";
}
if (fast.HasValue) Canvas2D.FastPaths = fast.Value;
const double ArtW = 1600, ArtH = 900;
int W = (int)(ArtW * R), H = (int)(ArtH * R);

uint seed = 12345;
double Rnd() { seed = seed * 1664525u + 1013904223u; return (seed >> 8) / 16777216.0; }

// backdrop: opaque, gradients + rects (built once)
var bg = new Canvas2D(W, H);
{
    var g = bg.getContext("2d");
    var gr = g.createLinearGradient(0, 0, 0, H); gr.addColorStop(0, "#05080a"); gr.addColorStop(0.5, "#0e1a1e"); gr.addColorStop(1, "#030405");
    g.fillStyle = gr; g.fillRect(0, 0, W, H);
    for (int i = 0; i < 400; i++) { g.fillStyle = $"rgba({(int)(Rnd() * 60)},{(int)(Rnd() * 90)},{(int)(Rnd() * 90)},0.5)"; g.fillRect(Rnd() * W, Rnd() * H, 20 + Rnd() * 200, 10 + Rnd() * 80); }
}
// a sprite (dot): radial gradient 32×32
Canvas2D Dot(string rgb)
{
    var c = new Canvas2D(32, 32); var g = c.getContext("2d");
    var gr = g.createRadialGradient(16, 16, 0, 16, 16, 16);
    gr.addColorStop(0, $"rgba({rgb},1)"); gr.addColorStop(0.25, $"rgba({rgb},0.45)"); gr.addColorStop(1, $"rgba({rgb},0)");
    g.fillStyle = gr; g.fillRect(0, 0, 32, 32); return c;
}
var dots = new[] { Dot("38,196,184"), Dot("246,158,52"), Dot("235,240,235") };
// wings: 1439×880 sprites with soft content
double s = 0.74 * R; int ww = (int)Math.Ceiling(1080 * s), wh = (int)Math.Ceiling(660 * s);
Canvas2D Wing(int k)
{
    var c = new Canvas2D(ww, wh); var g = c.getContext("2d");
    g.translate(540 * s, 330 * s); g.scale(k % 2 == 0 ? s : -s, s);
    g.beginPath(); g.moveTo(-10, -20); g.bezierCurveTo(-200, -300, -520, -250, -500, -40); g.bezierCurveTo(-480, 60, -200, 40, -10, 10); g.closePath();
    var gr = g.createLinearGradient(-500, 0, 0, 0); gr.addColorStop(0, "rgba(200,190,170,0.9)"); gr.addColorStop(1, "rgba(240,235,220,1)");
    g.fillStyle = gr; g.fill();
    g.strokeStyle = "rgba(60,40,30,0.6)"; g.lineWidth = 3; g.stroke();
    return c;
}
var wings = new[] { Wing(0), Wing(1), Wing(2), Wing(3) };
var shadow = new Canvas2D(ww, wh); { var g = shadow.getContext("2d"); foreach (var w in wings) g.drawImage(w, 0, 0); g.globalCompositeOperation = "source-in"; g.fillStyle = "#000"; g.fillRect(0, 0, ww, wh); }
var body = new Canvas2D(ww, wh); { var g = body.getContext("2d"); g.fillStyle = "#cdbfa8"; g.beginPath(); g.ellipse(540 * s, 330 * s, 30 * s, 160 * s, 0, 0, Math.PI * 2); g.fill(); }

var leds = new List<(double x, double y, double r, int c, double ph)>();
for (int i = 0; i < 300; i++) leds.Add((Rnd() * ArtW, 60 + Rnd() * (ArtH - 120), 1.5 + Rnd() * 2, (int)(Rnd() * 2), Rnd() * 10));
var motes = new List<(double x, double y, double z, double ph)>();
for (int i = 0; i < 150; i++) motes.Add((Rnd() * ArtW, Rnd() * ArtH, 0.15 + Rnd() * 0.85, Rnd() * 10));

var canvas = new Canvas2D(W, H);
if (gpuBlend) canvas.GpuBlend = true;
string Str(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);

void Frame(double t)
{
    var g = canvas;
    g.setTransform(1, 0, 0, 1, 0, 0); g.globalCompositeOperation = "source-over"; g.globalAlpha = 1;
    g.drawImage(bg, 0, 0);
    g.setTransform(R, 0, 0, R, 0, 0);
    g.globalCompositeOperation = "lighter";
    foreach (var l in leds)
    {
        double b = 0.75 + 0.25 * Math.Sin(t * 0.7 + l.ph);
        double sz = l.r * 7;
        g.globalAlpha = b * 0.55; g.drawImage(dots[l.c], l.x - sz / 2, l.y - sz / 2, sz, sz);
        g.globalAlpha = b; g.fillStyle = l.c == 0 ? "rgba(114,218,208,1)" : "rgba(249,192,123,1)"; g.fillRect(l.x - l.r / 2, l.y - l.r / 2, l.r, l.r);
    }
    g.globalAlpha = 1;
    g.globalCompositeOperation = "source-over";
    foreach (var m in motes)
    {
        double size = 2 + m.z * m.z * 10; double mx = (m.x + t * 7 * m.z) % ArtW, my = (m.y - t * 5 * m.z + ArtH) % ArtH;
        g.globalAlpha = Math.Clamp(0.5 * (0.6 + 0.4 * Math.Sin(t * 2.3 + m.ph * 5)), 0, 1);
        g.drawImage(dots[2], mx - size / 2, my - size / 2, size, size);
    }
    g.globalAlpha = 1;
    // the moth
    g.setTransform(1, 0, 0, 1, 0, 0);
    double a = 0.03 * Math.Sin(t * 1.16), fold = 0.97 + 0.01 * Math.Sin(t);
    double MX = 1000 * R, MY = (418 + Math.Sin(t * 0.9) * 2.5) * R, ox = 540 * s, oy = 330 * s;
    g.save(); g.globalAlpha = 0.85; g.drawImage(shadow, MX - ox + 6, MY - oy + 16); g.restore();
    g.save(); g.globalCompositeOperation = "lighter"; g.globalAlpha = 0.2; g.drawImage(shadow, MX - ox, MY - oy - 8 * s); g.restore();
    void WingAt(Canvas2D img, double hx, double hy, double ang, double sx)
    {
        g.save(); g.translate(MX + hx * s, MY + hy * s); g.rotate(ang); g.scale(sx, 1); g.translate(-(MX + hx * s), -(MY + hy * s));
        g.drawImage(img, MX - ox, MY - oy); g.restore();
    }
    WingAt(wings[2], -18, 4, -a * 0.7, 1 - (1 - fold) * 0.7); WingAt(wings[3], 18, 4, a * 0.7, 1 - (1 - fold) * 0.7);
    WingAt(wings[0], -18, -30, -a, fold); WingAt(wings[1], 18, -30, a, fold);
    g.drawImage(body, MX - ox, MY - oy);
    g.globalCompositeOperation = "lighter";
    for (int e = 0; e < 4; e++)
    {
        double ex = MX + (e % 2 == 0 ? -1 : 1) * (250 - e * 7) * s, ey = MY + (e < 2 ? -56 : 150) * s, er = (e < 2 ? 60 : 26) * s;
        double k = 0.7 + 0.2 * Math.Sin(t * 1.9 + e), R1 = er * 4.2;
        var gr = g.createRadialGradient(ex, ey, 0, ex, ey, R1);
        gr.addColorStop(0, $"rgba(255,90,50,{Str(0.55 * k)})"); gr.addColorStop(0.18, $"rgba(240,30,16,{Str(0.38 * k)})");
        gr.addColorStop(0.45, $"rgba(160,10,6,{Str(0.12 * k)})"); gr.addColorStop(1, "rgba(120,0,0,0)");
        g.fillStyle = gr; g.fillRect(ex - R1, ey - R1, R1 * 2, R1 * 2);
        var core = g.createRadialGradient(ex, ey, 0, ex, ey, er * 0.7);
        core.addColorStop(0, $"rgba(255,210,170,{Str(0.5 * k)})"); core.addColorStop(1, "rgba(255,60,30,0)");
        g.fillStyle = core; g.fillRect(ex - er, ey - er, er * 2, er * 2);
    }
    g.globalCompositeOperation = "source-over";
}

// warm up (JIT)
for (int i = 0; i < 5; i++) Frame(i / 60.0);
GC.Collect(); GC.WaitForPendingFinalizers();
int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
long alloc0 = GC.GetTotalAllocatedBytes(true);
var times = new List<double>();
var sw = new Stopwatch();
var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
for (int i = 0; i < frames; i++)
{
    sw.Restart(); Frame((i + 5) / 60.0); sw.Stop();
    times.Add(sw.Elapsed.TotalMilliseconds);
}
var cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds / frames;
long alloc = GC.GetTotalAllocatedBytes(true) - alloc0;
times.Sort();
ulong h = 1469598103934665603UL;
foreach (var b in canvas.PremultipliedPixels) { h ^= b; h *= 1099511628211UL; }
Console.WriteLine($"[canvas-bench] {W}x{H} frames {frames} median {times[frames / 2]:0.00} ms  p90 {times[frames * 9 / 10]:0.00}  min {times[0]:0.00}  process CPU {cpu:0.00} ms/frame  alloc {alloc / 1048576.0 / frames:0.000} MB/frame  GCs {GC.CollectionCount(0) - g0}/{GC.CollectionCount(1) - g1}/{GC.CollectionCount(2) - g2}  hash {h:x16}  gpublend {gpuBlend} fast {Canvas2D.FastPaths}");

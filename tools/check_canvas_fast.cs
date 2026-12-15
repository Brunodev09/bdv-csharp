#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-perf-ui] Canvas2D fast paths (docs/native/hud.md "Retained layers and Canvas2D fast paths"): the same pixels, byte for byte.
//
//   dotnet run tools/check_canvas_fast.cs            (from the repo root; headless, in-process)
//
// Every scenario is drawn twice on fresh canvases — Canvas2D.FastPaths off (the general raster code, a fresh buffer per call, as before
// the performance pass) and on — and the premultiplied backing stores are compared byte for byte:
//   bicubic   drawImage with imageSmoothingQuality 'high' magnified (×1.6, ×3.7, ×8.4 like the minimap's base map), at fractional
//             offsets, rotated (v changes along a row), from a source sub-rect (clamped taps), through a rounded clip, at globalAlpha;
//   clear     clearRect on whole pixels (memset), off-canvas, scaled, fractional / clipped (the general path);
//   clips     clip() / save() / restore() sequences whose masks are recycled (nested, replaced, restored, re-clipped);
//   layers    destination-in / source-in draws and shadowed strokes twice in a row (the reused layer must start cleared).
// It also times the minimap-like sheet both ways (informational) and checks the steady sheet allocates almost nothing.
using BdvEngine;
using GateKit;

Gate.TimeoutSeconds = 240;
Console.WriteLine("Canvas2D fast paths gate — the same bytes with and without (headless)");

static Canvas2D Src(int w, int h, int seed)
{
    var c = new Canvas2D(w, h);
    var img = c.createImageData(w, h); var d = img.data; uint s = (uint)seed * 2654435761u + 1;
    for (int i = 0; i < w * h; i++)
    {
        s = s * 1664525u + 1013904223u; int x = i % w, y = i / w;
        d[i * 4] = (x * 7 + y * 3 + (int)(s >> 28)) & 255; d[i * 4 + 1] = (x * 2 + y * 11) & 255; d[i * 4 + 2] = (int)(s >> 24) & 255;
        d[i * 4 + 3] = (x + y) % 9 == 0 ? 0 : (x * y) % 5 == 0 ? 128 + (int)(s >> 26) : 255;
    }
    c.putImageData(img, 0, 0);
    return c;
}

int bad = 0;
void Same(string name, Action<Canvas2D> draw, int w = 328, int h = 328)
{
    byte[] Run(bool fast)
    {
        Canvas2D.FastPaths = fast;
        var c = new Canvas2D(w, h);
        draw(c);
        return c.PremultipliedPixels.ToArray();
    }
    var a = Run(false); var b = Run(true);
    Canvas2D.FastPaths = true;
    int diff = 0, maxd = 0;
    for (int i = 0; i < a.Length; i++) { int d = Math.Abs(a[i] - b[i]); if (d > 0) { diff++; maxd = Math.Max(maxd, d); } }
    int nonzero = 0; foreach (var v in b) if (v != 0) nonzero++;
    Gate.Check($"{name}", diff == 0 && nonzero > 0, diff == 0 ? $"{a.Length} bytes equal ({nonzero} non-zero)" : $"{diff} bytes differ, max |Δ| {maxd}");
    if (diff != 0) bad++;
}

var s1 = Src(64, 48, 1); var s2 = Src(41, 37, 2); var big = Src(256, 256, 3);

// ── bicubic ──
foreach (var (sc, ox, oy) in new[] { (1.6, 0.0, 0.0), (3.7, 0.25, 0.75), (8.4, -13.3, 7.1), (2.0, 5.0, 5.0) })
    Same($"bicubic ×{sc} at ({ox}, {oy})", g => { g.fillStyle = "#203040"; g.fillRect(0, 0, 328, 328); g.imageSmoothingEnabled = true; g.imageSmoothingQuality = "high"; g.drawImage(s1, ox, oy, 64 * sc, 48 * sc); });
Same("bicubic rotated 23°", g => { g.imageSmoothingQuality = "high"; g.translate(164, 164); g.rotate(0.4); g.drawImage(s1, -110, -80, 220, 160); });
Same("bicubic source sub-rect (clamped taps)", g => { g.imageSmoothingQuality = "high"; g.drawImage(s2, 5, 3, 17, 21, 10, 10, 300, 250); });
Same("bicubic through a rounded clip, globalAlpha 0.6", g => { g.imageSmoothingQuality = "high"; g.beginPath(); g.roundRect(0, 0, 328, 328, 36); g.clip(); g.globalAlpha = 0.6; g.drawImage(big, -900, -700, 2150, 2150); });
Same("bicubic minimap-like sheet (rotate + translate + scale)", g =>
{
    g.imageSmoothingQuality = "high";
    double c = Math.Cos(0.3) * 0.82, s = Math.Sin(0.3) * 0.82;
    g.setTransform(c, s, -s, c, 164 - 30, 164 + 12); g.drawImage(big, -1050, -1050, 2100, 2100);
});

Same("legacy sampler ('low') unscaled at a fractional offset + a magnified slice (compass tape)", g => { g.drawImage(big, 13.37, 0, 256, 120, 0, 0, 328, 154); g.drawImage(big, 0.25, 0.5); });

Same("text: fills (synthetic bold, smoothing dilation), rotated, stroked, twice in a row (pooled glyph paths)", g =>
{
    g.fillStyle = "#2a1a10"; g.fillRect(0, 0, 328, 328);
    for (int k = 0; k < 2; k++)
    {
        g.font = "bold 26px Georgia, serif"; g.fillStyle = k == 0 ? "#e8b85a" : "#cbb998"; g.textAlign = "center"; g.textBaseline = "middle";
        g.fillText("N E S W", 164, 40 + k * 3.3); g.font = "600 10px serif"; g.fillText("1.2km 340m", 120.25, 80 + k);
        g.save(); g.translate(164, 200); g.rotate(0.3 + k); g.font = "italic 19px serif"; g.fillText("Hearthmeads", 0, 0); g.restore();
        g.lineWidth = 1.5; g.strokeStyle = "#fff0c0"; g.font = "700 30px serif"; g.strokeText("Wyrd", 60, 280 - k * 7);
    }
});

// ── clearRect ──
Same("clearRect whole pixels (full, partial, off-canvas)", g => { g.fillStyle = "#c08040"; g.fillRect(0, 0, 328, 328); g.clearRect(0, 0, 328, 100); g.clearRect(40, 140, 60, 30); g.clearRect(300, 300, 80, 80); g.clearRect(-20, 200, 50, 10); });
Same("clearRect fractional / scaled / negative size", g => { g.fillStyle = "#4080c0"; g.fillRect(0, 0, 328, 328); g.clearRect(10.5, 10.25, 40.5, 20); g.scale(2, 2); g.clearRect(30, 30, 10, 10); g.setTransform(1, 0, 0, 1, 0, 0); g.clearRect(200, 200, -30, -20); });
Same("clearRect inside a clip (general path)", g => { g.fillStyle = "#40c080"; g.fillRect(0, 0, 328, 328); g.beginPath(); g.arc(164, 164, 120, 0, 6.283); g.clip(); g.clearRect(0, 0, 328, 328); g.fillStyle = "#802020"; g.fillRect(100, 100, 50, 50); });

// ── clip masks recycled ──
Same("clip / save / restore sequences", g =>
{
    g.fillStyle = "#222"; g.fillRect(0, 0, 328, 328);
    for (int k = 0; k < 6; k++)
    {
        g.save(); g.beginPath(); g.arc(80 + k * 30, 120, 60 - k * 5, 0, 6.283); g.clip();
        g.fillStyle = $"rgba({40 * k},{200 - 20 * k},120,0.8)"; g.fillRect(0, 0, 328, 328);
        g.save(); g.beginPath(); g.rect(60 + k * 20, 60, 90, 150); g.clip(); g.fillStyle = "#e0d0a0"; g.fillRect(0, 0, 328, 328); g.restore();
        g.beginPath(); g.roundRect(20, 200, 280, 100, 20); g.clip(); g.fillStyle = "rgba(10,10,200,0.4)"; g.fillRect(0, 0, 328, 328);
        g.restore();
    }
    g.beginPath(); g.ellipse(164, 164, 150, 90, 0.3, 0, 6.283); g.clip(); g.fillStyle = "rgba(255,255,255,0.3)"; g.fillRect(0, 0, 328, 328);
});

// ── reused layers ──
Same("destination-in twice + source-in (the layer starts cleared)", g =>
{
    g.imageSmoothingQuality = "high"; g.drawImage(big, 0, 0, 328, 328);
    g.globalCompositeOperation = "destination-in"; g.drawImage(s2, 20, 20, 280, 280); g.drawImage(s1, 40, 10, 250, 300);
    g.globalCompositeOperation = "source-in"; g.fillStyle = "rgba(200,60,40,0.7)"; g.fillRect(50, 50, 200, 200);
});
Same("shadowed strokes twice (the shadow plane is reused)", g =>
{
    g.fillStyle = "#334"; g.fillRect(0, 0, 328, 328);
    g.shadowColor = "#ffcf60"; g.shadowBlur = 18; g.lineWidth = 6; g.strokeStyle = "#ffd870"; g.lineCap = "round";
    g.beginPath(); g.moveTo(40, 40); g.lineTo(280, 200); g.stroke();
    g.shadowBlur = 9; g.shadowOffsetX = 4; g.shadowOffsetY = 6; g.beginPath(); g.moveTo(60, 280); g.lineTo(260, 60); g.stroke();
});

Same("shadows: offset, blur, near the edges, through a clip, globalAlpha, an image, a fill", g =>
{
    g.fillStyle = "#123"; g.fillRect(0, 0, 328, 328);
    g.shadowColor = "rgba(0,0,0,0.75)"; g.shadowBlur = 24; g.shadowOffsetY = 8; g.fillStyle = "#6a5034"; g.fillRect(20, 30, 180, 120);
    g.shadowColor = "#ffcf60"; g.shadowBlur = 3; g.shadowOffsetX = -5; g.shadowOffsetY = 0; g.strokeStyle = "#e8c070"; g.lineWidth = 11;
    g.beginPath(); g.moveTo(-10, 300); g.lineTo(340, 250); g.stroke();
    g.save(); g.beginPath(); g.roundRect(150, 150, 170, 170, 30); g.clip();
    g.globalAlpha = 0.55; g.shadowBlur = 40; g.shadowOffsetX = 12; g.shadowOffsetY = 12; g.drawImage(s1, 160, 160, 128, 96); g.restore();
    g.shadowBlur = 1.2; g.shadowOffsetX = 2; g.shadowOffsetY = 2; g.fillStyle = "rgba(240,226,190,0.95)"; g.beginPath(); g.arc(300, 20, 30, 0, 6.283); g.fill();
    g.shadowBlur = 0; g.shadowOffsetX = 0; g.shadowOffsetY = 3; g.shadowColor = "#000"; g.font = "bold 26px serif"; g.fillStyle = "#e8b85a"; g.fillText("N", 60, 220);
});

// ── [perf-canvas] many shadowed draws in a row (the scratch layers are reused zeroed: only their touched rows cleared) ──
Same("ring text: 40 rotated glyphs with shadowBlur 2, then a shadowed fill and a plain one", g =>
{
    g.fillStyle = "#3a5a8a"; g.beginPath(); g.arc(164, 164, 150, 0, 6.283); g.fill();
    g.save(); g.shadowColor = "rgba(0,0,0,0.6)"; g.shadowBlur = 2; g.shadowOffsetY = 1; g.fillStyle = "#f0e0b0"; g.font = "700 22px serif";
    g.textAlign = "center"; g.textBaseline = "middle";
    for (int k = 0; k < 40; k++) { double a = k * 0.157; g.save(); g.translate(164 + Math.Sin(a) * 120, 164 - Math.Cos(a) * 120); g.rotate(a); g.fillText(((char)('A' + k % 26)).ToString(), 0, 0); g.restore(); }
    g.shadowBlur = 12; g.shadowOffsetX = 6; g.fillStyle = "rgba(200,40,40,0.8)"; g.fillRect(120, 120, 90, 90);
    g.restore(); g.fillStyle = "#fff"; g.fillRect(150, 150, 20, 20);
});

// ── [perf-canvas] drawImage's closure-free direct path: tiny scaled dots, sprites with alpha / lighter, nearest, clips ──
var dotSrc = Src(32, 32, 9);
Same("dots and sprites: sub-pixel / scaled / whole-pixel draws, globalAlpha, lighter, smoothing off, rect + round clips", g =>
{
    g.fillStyle = "#101820"; g.fillRect(0, 0, 328, 328);
    g.setTransform(1.8, 0, 0, 1.8, 0, 0); g.globalCompositeOperation = "lighter";
    for (int k = 0; k < 120; k++) { double sz = 0.4 + (k % 9) * 1.7; g.globalAlpha = 0.2 + (k % 5) * 0.15; g.drawImage(dotSrc, (k * 37 % 170) + 0.31 * k % 1, (k * 23 % 170) + 0.17, sz, sz); }
    g.globalCompositeOperation = "source-over"; g.setTransform(1, 0, 0, 1, 0, 0); g.globalAlpha = 0.7;
    g.drawImage(s1, 10, 200); g.drawImage(s2, 100.5, 210.25); g.globalAlpha = 1;
    g.save(); g.beginPath(); g.rect(150, 150, 120, 90); g.clip(); g.imageSmoothingEnabled = false; g.drawImage(s1, 140, 140, 150, 110); g.restore();
    g.save(); g.beginPath(); g.arc(250, 70, 50, 0, 6.283); g.clip(); g.drawImage(big, 190.5, 10.5, 120, 120); g.globalCompositeOperation = "lighter"; g.drawImage(s2, 200, 30); g.restore();
});

// ── [perf-canvas] large shapes: AAA rows blitted in parallel, gradient rects shaded row-parallel ──
var wing = Src(300, 200, 7);
foreach (bool gpuBlend in new[] { false, true })
{
    string gb = gpuBlend ? " (GPU-canvas blending)" : "";
    Same("rotated, scaled image draws at fractional offsets (legacy bilinear, AA edges)" + gb, g =>
    {
        g.GpuBlend = gpuBlend;
        g.fillStyle = "#102030"; g.fillRect(0, 0, 640, 400);
        for (int k = 0; k < 4; k++)
        {
            g.save(); g.translate(320.3, 200.7); g.rotate(-0.04 + k * 0.03); g.scale(0.97 + k * 0.05, 1); g.translate(-320.3, -200.7);
            g.globalAlpha = k == 3 ? 0.6 : 1; if (k == 2) g.globalCompositeOperation = "lighter";
            g.drawImage(wing, 170.25 + k * 3, 100.75 - k * 2); g.restore();
        }
        g.imageSmoothingEnabled = false; g.setTransform(0.98, 0.17, -0.17, 0.98, 30.5, -20.25); g.drawImage(wing, 200, 150, 280, 190);
    }, 640, 400);
    Same("big gradient rects + path fills (linear, radial, conic, dithered, globalAlpha, lighter, clipped)" + gb, g =>
    {
        g.GpuBlend = gpuBlend;
        var lg = g.createLinearGradient(0, 0, 640, 400); lg.addColorStop(0, "#05080a"); lg.addColorStop(0.5, "rgba(30,90,80,0.8)"); lg.addColorStop(1, "#c08030");
        g.fillStyle = lg; g.fillRect(0, 0, 640, 400);
        var rg = g.createRadialGradient(300, 180, 0, 320, 200, 260); rg.addColorStop(0, "rgba(255,90,50,0.55)"); rg.addColorStop(0.18, "rgba(240,30,16,0.38)"); rg.addColorStop(0.45, "rgba(160,10,6,0.12)"); rg.addColorStop(1, "rgba(120,0,0,0)");
        g.globalCompositeOperation = "lighter"; g.fillStyle = rg; g.fillRect(40, 0, 560, 400); g.globalCompositeOperation = "source-over";
        var cg = g.createConicGradient(0.7, 320, 200); cg.addColorStop(0, "#e0d0a0"); cg.addColorStop(0.5, "rgba(20,40,200,0.5)"); cg.addColorStop(1, "#e0d0a0");
        g.globalAlpha = 0.7; g.fillStyle = cg; g.beginPath(); g.ellipse(320, 200, 280, 170, 0.2, 0, 6.283); g.fill();
        g.globalAlpha = 1; g.save(); g.beginPath(); g.arc(320, 200, 150, 0, 6.283); g.clip();
        g.fillStyle = "rgba(250,240,200,0.45)"; g.beginPath(); g.moveTo(0, 0); g.bezierCurveTo(500, 50, 100, 400, 640, 400); g.lineTo(0, 400); g.fill(); g.restore();
        g.strokeStyle = rg; g.lineWidth = 40; g.beginPath(); g.moveTo(30, 380); g.quadraticCurveTo(320, -100, 610, 380); g.stroke();
    }, 640, 400);
}

// ── cost (informational): a minimap-like sheet, fast paths off / on ──
double Time(bool fast, out long bytes)
{
    Canvas2D.FastPaths = fast;
    var g = new Canvas2D(328, 328); var t = new Canvas2D(328, 328);
    void Sheet(int k)
    {
        g.setTransform(1, 0, 0, 1, 0, 0); g.clearRect(0, 0, 328, 328); g.save(); g.beginPath(); g.roundRect(0, 0, 328, 328, 36); g.clip();
        g.imageSmoothingQuality = "high"; double c = 0.82, o = k * 0.37;
        g.setTransform(c, 0, 0, c, 164 - o, 164); g.drawImage(big, -1050, -1050, 2100, 2100);
        t.setTransform(1, 0, 0, 1, 0, 0); t.clearRect(0, 0, 328, 328); t.setTransform(c, 0, 0, c, 164 - o, 164); t.imageSmoothingQuality = "high";
        t.save(); t.beginPath(); t.rect(-900, -900, 1800, 1800); t.clip(); t.drawImage(s1, -1050, -1050, 2100, 2100); t.restore();
        t.globalCompositeOperation = "destination-in"; t.drawImage(s2, -1000, -1000, 2000, 2000); t.globalCompositeOperation = "source-over";
        g.setTransform(1, 0, 0, 1, 0, 0); g.drawImage(t, 0, 0); g.restore();
    }
    Sheet(0); Sheet(1);
    long a0 = GC.GetAllocatedBytesForCurrentThread(); var sw = System.Diagnostics.Stopwatch.StartNew();
    const int N = 6; for (int k = 0; k < N; k++) Sheet(k + 2);
    bytes = (GC.GetAllocatedBytesForCurrentThread() - a0) / N;
    Canvas2D.FastPaths = true;
    return sw.Elapsed.TotalMilliseconds / N;
}
double slow = Time(false, out long slowB), fast = Time(true, out long fastB);
Gate.Info($"minimap-like sheet: {slow:0.0} ms, {slowB / 1024.0:0} KB / sheet (general) → {fast:0.0} ms, {fastB / 1024.0:0} KB / sheet (fast paths)");
Gate.Check("the sheet allocates almost nothing", fastB < 64 * 1024, $"{fastB / 1024.0:0.0} KB / sheet");
Gate.Check("the sheet is faster", fast < slow, $"{slow:0.0} → {fast:0.0} ms");
return Gate.Report("CANVAS FAST PASS — the fast paths draw the same bytes", "CANVAS FAST FAIL");

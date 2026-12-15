#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-perf3] Canvas2D straight-alpha readback (GetPixels, getImageData, CopyRowsStraight): the table-driven row
// conversion must give exactly the bytes of the per-channel float Unpremul it replaced — on every (c, a) pair, on random
// canvases (opaque, translucent, clear, mixed), on clipped getImageData rectangles and on flipped / partial row copies.
// Also times old vs new on the sizes MALLEUS converts (the hand bell's band, a HUD canvas, a 2048² bake).
//
//   dotnet run -c Release tools/check_unpremul.cs
using System.Diagnostics;
using BdvEngine;
using GateKit;

// the conversion as it was (Chrome's unpremultiply in float32, byte at a time) — the reference
static byte RefUnpremul(int c, int a)
{
    if (a == 255) return (byte)c;
    if (a == 0) return 0;
    float scale = 1f / (a * (1 / 255f));
    float r = c * (1 / 255f) * scale;
    r = r < 0 ? 0 : r > 1 ? 1 : r;
    return (byte)MathF.Round(r * 255f, MidpointRounding.ToEven);
}
static byte[] RefGetPixels(byte[] px, int w, int h)
{
    var o = new byte[w * h * 4];
    for (int i = 0; i < w * h * 4; i += 4)
    {
        int a = px[i + 3]; o[i + 3] = (byte)a;
        if (a == 255) { o[i] = px[i]; o[i + 1] = px[i + 1]; o[i + 2] = px[i + 2]; }
        else if (a != 0) { o[i] = RefUnpremul(px[i], a); o[i + 1] = RefUnpremul(px[i + 1], a); o[i + 2] = RefUnpremul(px[i + 2], a); }
    }
    return o;
}
static byte[] RefImageData(byte[] px, int w, int h, int sx, int sy, int sw, int sh)
{
    var d = new byte[sw * sh * 4];
    for (int y = 0; y < sh; y++)
    {
        int cy = sy + y; if (cy < 0 || cy >= h) continue;
        for (int x = 0; x < sw; x++)
        {
            int cx = sx + x; if (cx < 0 || cx >= w) continue;
            int s = (cy * w + cx) * 4, o = (y * sw + x) * 4; int a = px[s + 3]; d[o + 3] = (byte)a;
            if (a == 255) { d[o] = px[s]; d[o + 1] = px[s + 1]; d[o + 2] = px[s + 2]; }
            else if (a != 0) { d[o] = RefUnpremul(px[s], a); d[o + 1] = RefUnpremul(px[s + 1], a); d[o + 2] = RefUnpremul(px[s + 2], a); }
        }
    }
    return d;
}
static int Diff(byte[] a, byte[] b) { if (a.Length != b.Length) return -1; int n = 0; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) n++; return n; }

Canvas2D Fill(int w, int h, int seed, Func<Random, (byte, byte, byte, byte)> pix)
{
    var c = new Canvas2D(w, h); var px = c.PremultipliedPixels; var r = new Random(seed);
    for (int i = 0; i < w * h * 4; i += 4) { var (R, G, B, A) = pix(r); px[i] = R; px[i + 1] = G; px[i + 2] = B; px[i + 3] = A; }
    c.Invalidate();
    return c;
}
(byte, byte, byte, byte) Premul(Random r) { int a = r.Next(256); return ((byte)r.Next(a + 1), (byte)r.Next(a + 1), (byte)r.Next(a + 1), (byte)a); }
(byte, byte, byte, byte) Any(Random r) => ((byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256));
(byte, byte, byte, byte) Mixed(Random r) { int k = r.Next(4); return k == 0 ? ((byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256), (byte)255) : k == 1 ? ((byte)0, (byte)0, (byte)0, (byte)0) : Premul(r); }
(byte, byte, byte, byte) Opaque(Random r) => ((byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256), (byte)255);

// 1. every (c, a) pair: a 256×256 canvas, pixel (c, a) = (c, 255 − c, c ^ 0x55, a)
{
    var c = new Canvas2D(256, 256); var px = c.PremultipliedPixels;
    for (int a = 0; a < 256; a++) for (int v = 0; v < 256; v++) { int i = (a * 256 + v) * 4; px[i] = (byte)v; px[i + 1] = (byte)(255 - v); px[i + 2] = (byte)(v ^ 0x55); px[i + 3] = (byte)a; }
    c.Invalidate();
    int d = Diff(c.GetPixels(), RefGetPixels(px, 256, 256));
    Gate.Check("unpremul pairs", d == 0, $"all 65536 (c, a) pairs: GetPixels identical to the per-channel Unpremul ({d} bytes differ)");
}
// 2. random canvases, GetPixels (both sizes of the conversion: single thread and the pool) + a reused array
foreach (var (w, h, name, gen) in new (int, int, string, Func<Random, (byte, byte, byte, byte)>)[] {
    (97, 61, "premultiplied", Premul), (300, 77, "any bytes", Any), (512, 200, "mixed", Mixed), (1024, 2048, "mixed (pool)", Mixed), (640, 64, "opaque", Opaque) })
{
    var c = Fill(w, h, w * 31 + h, gen);
    int d = Diff(c.GetPixels(), RefGetPixels(c.PremultipliedPixels, w, h));
    var reuse = new byte[w * h * 4]; Array.Fill(reuse, (byte)0xAB);
    int d2 = Diff(c.GetPixels(reuse), RefGetPixels(c.PremultipliedPixels, w, h));
    Gate.Check($"getpixels {name}", d == 0 && d2 == 0, $"GetPixels {name} {w}×{h}: identical ({d} / reused array {d2} bytes differ)");
}
// 3. getImageData, clipped and not
{
    var c = Fill(120, 90, 7, Mixed);
    int bad = 0, n = 0;
    foreach (var (sx, sy, sw, sh) in new[] { (0, 0, 120, 90), (10, 5, 50, 40), (-20, -10, 60, 50), (100, 80, 40, 30), (-5, 20, 200, 10), (130, 0, 10, 10), (0, -50, 10, 20) })
    {
        var got = c.getImageData(sx, sy, sw, sh).data.Bytes; var want = RefImageData(c.PremultipliedPixels, 120, 90, sx, sy, sw, sh);
        bad += Diff(got, want) == 0 ? 0 : 1; n++;
    }
    Gate.Check("getImageData", bad == 0, $"getImageData: {n - bad}/{n} rectangles identical (inside, clipped on every side, outside)");
}
// 4. CopyRowsStraight: a band of rows, flipped and not, into an array holding other bytes
{
    int w = 75, h = 40; var c = Fill(w, h, 11, Mixed); var want = RefGetPixels(c.PremultipliedPixels, w, h);
    var dst = new byte[w * h * 4]; Array.Fill(dst, (byte)0x5A);
    c.CopyRowsStraight(dst, 5, 30);
    bool ok = true;
    for (int y = 0; y < h; y++) for (int i = 0; i < w * 4; i++) { byte e = y >= 5 && y < 30 ? want[y * w * 4 + i] : (byte)0x5A; if (dst[y * w * 4 + i] != e) ok = false; }
    var dstF = new byte[w * h * 4]; Array.Fill(dstF, (byte)0x5A);
    c.CopyRowsStraight(dstF, 0, h, flipRows: true);
    for (int y = 0; y < h; y++) for (int i = 0; i < w * 4; i++) if (dstF[(h - 1 - y) * w * 4 + i] != want[y * w * 4 + i]) ok = false;
    Gate.Check("CopyRowsStraight", ok, "CopyRowsStraight: rows 5–29 identical, the others untouched; flipped copy identical");
}
// 5. time: old (byte loop) vs new, single thread, on MALLEUS-like sizes
foreach (var (w, h, name, gen) in new (int, int, string, Func<Random, (byte, byte, byte, byte)>)[] { (2048, 256, "bell band (opaque)", Opaque), (96, 144, "HUD flame (mixed)", Mixed), (1024, 1024, "1024² mixed", Mixed) })
{
    var c = Fill(w, h, 3, gen); var o = new byte[w * h * 4];
    for (int k = 0; k < 3; k++) { c.GetPixels(o); RefGetPixels(c.PremultipliedPixels, w, h); }
    int reps = Math.Max(3, 2_000_000 / (w * h));
    var sw = Stopwatch.StartNew(); for (int k = 0; k < reps; k++) RefGetPixels(c.PremultipliedPixels, w, h); double tOld = sw.Elapsed.TotalMilliseconds / reps;
    sw.Restart(); for (int k = 0; k < reps; k++) c.GetPixels(o); double tNew = sw.Elapsed.TotalMilliseconds / reps;
    Gate.Info($"{name} {w}×{h}: old byte loop {tOld:F3} ms · new {tNew:F3} ms ({tOld / Math.Max(1e-6, tNew):F1}×)");
}
return Gate.Report("PASS: canvas readbacks identical", "FAIL: canvas readbacks differ");

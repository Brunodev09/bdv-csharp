#:project GateKit/GateKit.csproj
// [wyrdmark-atmos] Side-by-side board of the WYRDMARK atmos view: Chrome (scripts/port/atmos-cases.mjs) next to the native
// render of the same case (Wyrdmark --view atmos --case <name>), one row per case, with per-row numbers: mean |Δ| (0..255,
// RGB) over the whole frame, over the SKY band (top 45 %, where the stand-in ground never reaches in the horizon / loom /
// zenith cameras) and the mean colour of that band on both sides.
//
//   dotnet run tools/atmos_board.cs -- <out.png> <chrome 1> <native 1> [<chrome 2> <native 2> …] [--crop-sky 0.45] [--width 800]
using GateKit;

var a = args.ToList();
float sky = 0.45f; int width = 800;
int ci = a.IndexOf("--crop-sky"); if (ci >= 0) { sky = float.Parse(a[ci + 1], System.Globalization.CultureInfo.InvariantCulture); a.RemoveRange(ci, 2); }
int wi = a.IndexOf("--width"); if (wi >= 0) { width = int.Parse(a[wi + 1]); a.RemoveRange(wi, 2); }
float[]? crop = null;
int cri = a.IndexOf("--crop"); if (cri >= 0) { crop = a[cri + 1].Split(',').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray(); a.RemoveRange(cri, 2); }
// --max-sky N: the gate — every pair's sky-band mean |Δ| must stay ≤ N (exit 1 otherwise)
double maxSky = double.MaxValue;
int mi = a.IndexOf("--max-sky"); if (mi >= 0) { maxSky = double.Parse(a[mi + 1], System.Globalization.CultureInfo.InvariantCulture); a.RemoveRange(mi, 2); }
if (a.Count < 3) { Console.Error.WriteLine("usage: atmos_board <out.png> <chrome> <native> …"); return 2; }
var rows = new List<GateImage>();
int over = 0;
for (int i = 1; i + 1 < a.Count; i += 2)
{
    var c = GateImage.Load(a[i]); var n = GateImage.Load(a[i + 1]);
    if (crop != null) { c = c.Crop(crop[0], crop[1], crop[2], crop[3]); n = n.Crop(crop[0], crop[1], crop[2], crop[3]); }
    var (all, skyD, cMean, nMean) = Stats(c, n, sky);
    string name = Path.GetFileNameWithoutExtension(a[i + 1]);
    bool ok = skyD <= maxSky; if (!ok) over++;
    Console.WriteLine($"{(maxSky < double.MaxValue ? (ok ? "ok   " : "FAIL ") : "")}{name,-28} mean|Δ| frame {all,5:F1}  sky {skyD,5:F1}   sky mean chrome ({cMean.R:F0},{cMean.G:F0},{cMean.B:F0}) native ({nMean.R:F0},{nMean.G:F0},{nMean.B:F0})");
    rows.Add(GateImage.SideBySide(new[] { c.Downscale(Math.Max(1, c.Width / width)), n.Downscale(Math.Max(1, n.Width / width)) },
        new[] { "CHROME " + Path.GetFileNameWithoutExtension(a[i]), $"NATIVE {name} (stand-in ground) · sky |d| {skyD:F1}" }));
}
Save(rows, a[0]);
if (maxSky < double.MaxValue) Console.WriteLine($"[atmos board] {(over == 0 ? "PASS" : "FAIL")} — {rows.Count} pairs, sky band mean |Δ| ≤ {maxSky} (0..255): {over} over");
return over == 0 ? 0 : 1;

static (double All, double Sky, (double R, double G, double B) C, (double R, double G, double B) N) Stats(GateImage c, GateImage n, float sky)
{
    int w = Math.Min(c.Width, n.Width), h = Math.Min(c.Height, n.Height);
    double all = 0, sk = 0; long na = 0, ns = 0; double cr = 0, cg = 0, cb = 0, nr = 0, ng = 0, nb = 0;
    int hs = (int)(h * sky);
    for (int y = 0; y < h - 24; y++)   // (skip the bottom HUD line of the TS view)
        for (int x = 0; x < w; x++)
        {
            var p = c[x * c.Width / w, y * c.Height / h]; var q = n[x * n.Width / w, y * n.Height / h];
            double d = (Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B)) / 3.0;
            all += d; na++;
            if (y < hs) { sk += d; ns++; cr += p.R; cg += p.G; cb += p.B; nr += q.R; ng += q.G; nb += q.B; }
        }
    return (all / na, sk / Math.Max(1, ns), (cr / ns, cg / ns, cb / ns), (nr / ns, ng / ns, nb / ns));
}

static int Save(List<GateImage> rows, string path)
{
    int w = rows.Max(r => r.Width), h = rows.Sum(r => r.Height + 4);
    var rgb = new byte[w * h * 3];
    int y0 = 0;
    foreach (var r in rows)
    {
        for (int y = 0; y < r.Height; y++) for (int x = 0; x < r.Width; x++)
            {
                var p = r[x, y]; int o = ((y0 + y) * w + x) * 3;
                rgb[o] = p.R; rgb[o + 1] = p.G; rgb[o + 2] = p.B;
            }
        y0 += r.Height + 4;
    }
    GateImage.FromRgb(w, h, rgb).SavePng(path);
    Console.WriteLine($"board {w}x{h} → {path}");
    return 0;
}

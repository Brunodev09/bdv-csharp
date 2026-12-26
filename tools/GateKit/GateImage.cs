using System.IO.Compression;
using StbImageSharp;

namespace GateKit;

/// <summary>
/// A decoded RGB screenshot, plus the comparisons the gates keep needing: how many pixels changed,
/// how bright a region is, how much colour it carries.
///
/// <para>Kept deliberately small. These gates ask coarse questions of a frame — "did the far half
/// change?", "how much of this is clipped to white?" — and a real image library would be a much
/// larger dependency for questions that are a few loops each.</para>
/// </summary>
public sealed partial class GateImage
{
    public int Width { get; }
    public int Height { get; }

    /// <summary>A binary PPM (what <c>Screenshot.PendingPath</c> writes).</summary>
    private static bool IsPpm(string path)
    {
        using var file = File.OpenRead(path);
        return file.ReadByte() == 'P' && file.ReadByte() == '6';
    }

    private static GateImage LoadPpm(string path)
    {
        var bytes = File.ReadAllBytes(path);
        int at = 2;
        int width = ReadNumber(bytes, ref at);
        int height = ReadNumber(bytes, ref at);
        ReadNumber(bytes, ref at);
        at++;
        return FromRgb(width, height, bytes[at..(at + width * height * 3)]);
    }

    private static int ReadNumber(byte[] bytes, ref int at)
    {
        while (bytes[at] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t')
            at++;
        int value = 0;
        while (bytes[at] is >= (byte)'0' and <= (byte)'9')
            value = value * 10 + bytes[at++] - '0';
        return value;
    }

    /// <summary>Tightly packed RGB, top-left origin, 3 bytes per pixel.</summary>
    private readonly byte[] _rgb;

    private GateImage(int w, int h, byte[] rgb) { Width = w; Height = h; _rgb = rgb; }

    public static GateImage Load(string path)
    {
        if (IsPpm(path))
            return LoadPpm(path);
        using var fs = File.OpenRead(path);
        var img = ImageResult.FromStream(fs, ColorComponents.RedGreenBlue);
        return new GateImage(img.Width, img.Height, img.Data);
    }

    public (byte R, byte G, byte B) this[int x, int y]
    {
        get
        {
            int o = (y * Width + x) * 3;
            return (_rgb[o], _rgb[o + 1], _rgb[o + 2]);
        }
    }

    /// <summary>Sub-image in FRACTIONS of the whole (0..1), which is how every gate wants to express
    /// "skip the stats overlay" or "the near half" without hard-coding a resolution.</summary>
    public GateImage Crop(float x0, float y0, float x1, float y1)
    {
        int cx0 = Clamp((int)(x0 * Width), 0, Width - 1), cx1 = Clamp((int)(x1 * Width), 1, Width);
        int cy0 = Clamp((int)(y0 * Height), 0, Height - 1), cy1 = Clamp((int)(y1 * Height), 1, Height);
        int w = Math.Max(cx1 - cx0, 1), h = Math.Max(cy1 - cy0, 1);

        var outRgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            Array.Copy(_rgb, ((cy0 + y) * Width + cx0) * 3, outRgb, y * w * 3, w * 3);
        return new GateImage(w, h, outRgb);
    }

    private static int Clamp(int v, int lo, int hi) => Math.Max(lo, Math.Min(hi, v));

    public int PixelCount => Width * Height;

    /// <summary>Mean of all three channels averaged together, 0..255.</summary>
    public double MeanBrightness()
    {
        long sum = 0;
        for (int i = 0; i < _rgb.Length; i++) sum += _rgb[i];
        return (double)sum / _rgb.Length;
    }

    /// <summary>Fraction of pixels whose darkest channel is at or above <paramref name="level"/> —
    /// i.e. how much of the frame has clipped to white.</summary>
    public double FractionAtLeast(int level)
    {
        int n = 0;
        for (int i = 0; i < _rgb.Length; i += 3)
            if (_rgb[i] >= level && _rgb[i + 1] >= level && _rgb[i + 2] >= level) n++;
        return (double)n / PixelCount;
    }

    /// <summary>Mean gap between the brightest and darkest channel of a pixel: 0 for greyscale,
    /// tens for saturated colour. The cheapest way to ask "is this image still in colour?".</summary>
    public double ChannelSpread()
    {
        long sum = 0;
        for (int i = 0; i < _rgb.Length; i += 3)
        {
            int max = Math.Max(_rgb[i], Math.Max(_rgb[i + 1], _rgb[i + 2]));
            int min = Math.Min(_rgb[i], Math.Min(_rgb[i + 1], _rgb[i + 2]));
            sum += max - min;
        }
        return (double)sum / PixelCount;
    }

    /// <summary>Pixels where the two images differ by more than <paramref name="tolerance"/>
    /// summed across channels. Sizes must match.</summary>
    public static int CountDiffering(GateImage a, GateImage b, int tolerance = 0)
    {
        Require(a, b);
        int n = 0;
        for (int i = 0; i < a._rgb.Length; i += 3)
        {
            int d = Math.Abs(a._rgb[i] - b._rgb[i])
                  + Math.Abs(a._rgb[i + 1] - b._rgb[i + 1])
                  + Math.Abs(a._rgb[i + 2] - b._rgb[i + 2]);
            if (d > tolerance) n++;
        }
        return n;
    }

    /// <summary>Largest single-channel difference between two images.</summary>
    public static int PeakDelta(GateImage a, GateImage b)
    {
        Require(a, b);
        int peak = 0;
        for (int i = 0; i < a._rgb.Length; i++)
            peak = Math.Max(peak, Math.Abs(a._rgb[i] - b._rgb[i]));
        return peak;
    }

    /// <summary>Differing pixels within a fractional sub-rect — "did anything change in the near
    /// half?", which is the question a whole-frame percentage would average away.</summary>
    public static int CountDifferingIn(GateImage a, GateImage b, float x0, float y0, float x1, float y1,
                                       int tolerance = 0)
        => CountDiffering(a.Crop(x0, y0, x1, y1), b.Crop(x0, y0, x1, y1), tolerance);

    private static void Require(GateImage a, GateImage b)
    {
        if (a.Width != b.Width || a.Height != b.Height)
            throw new InvalidOperationException(
                $"gate: image sizes differ ({a.Width}x{a.Height} vs {b.Width}x{b.Height}) — " +
                "the two runs rendered at different resolutions, so any diff would be meaningless.");
    }
}

// ── backend comparisons: stats, diff image, side-by-side strip, PNG writer (tools/check_backends.cs) ──────────────

/// <summary>How two pictures differ. Per pixel the difference is the largest of the three channel differences;
/// <see cref="Over"/>[i] counts pixels whose difference exceeds <see cref="Thresholds"/>[i]. When the sizes differ,
/// the common top-left region is compared and <see cref="SizeMismatch"/> is set.</summary>
public sealed record GateDiff(int WidthA, int HeightA, int WidthB, int HeightB, long Pixels,
                              int[] Thresholds, long[] Over, int MaxChannelDiff, double MeanAbsDiff)
{
    public bool SizeMismatch => WidthA != WidthB || HeightA != HeightB;

    /// <summary>% of the compared pixels whose largest channel difference is &gt; <paramref name="threshold"/>
    /// (must be one of <see cref="Thresholds"/>).</summary>
    public double PercentOver(int threshold)
    {
        int i = Array.IndexOf(Thresholds, threshold);
        if (i < 0) throw new ArgumentException($"gate: threshold {threshold} was not computed ({string.Join(", ", Thresholds)})");
        return Pixels == 0 ? 100 : 100.0 * Over[i] / Pixels;
    }

    /// <summary>Within a tolerance: same size, at most <paramref name="max8"/> % of pixels off by &gt; 8 and at most
    /// <paramref name="max24"/> % off by &gt; 24 (needs thresholds 8 and 24, the defaults).</summary>
    public bool Within(double max8, double max24) => !SizeMismatch && PercentOver(8) <= max8 && PercentOver(24) <= max24;

    public override string ToString()
        => (SizeMismatch ? $"SIZE {WidthA}x{HeightA} vs {WidthB}x{HeightB}; " : "")
         + string.Join(", ", Thresholds.Select(t => $">{t}: {PercentOver(t):F2}%")) + $", max {MaxChannelDiff}, mean {MeanAbsDiff:F2}";
}

public sealed partial class GateImage
{
    /// <summary>Wrap tightly packed RGB (top-left origin, 3 bytes per pixel).</summary>
    public static GateImage FromRgb(int width, int height, byte[] rgb)
    {
        if (rgb.Length != width * height * 3) throw new ArgumentException($"gate: {rgb.Length} bytes is not {width}x{height} RGB");
        return new GateImage(width, height, rgb);
    }

    /// <summary>A solid image.</summary>
    public static GateImage Solid(int width, int height, byte r, byte g, byte b)
    {
        var rgb = new byte[width * height * 3];
        for (int i = 0; i < rgb.Length; i += 3) { rgb[i] = r; rgb[i + 1] = g; rgb[i + 2] = b; }
        return new GateImage(width, height, rgb);
    }

    /// <summary>Compare two pictures: % of pixels whose largest channel difference exceeds each threshold (default
    /// 0, 8 and 24), the largest channel difference, the mean absolute channel difference. Different sizes do not
    /// throw: the common region is compared and the result says <see cref="GateDiff.SizeMismatch"/>.</summary>
    public static GateDiff Compare(GateImage a, GateImage b, params int[] thresholds)
    {
        if (thresholds.Length == 0) thresholds = [0, 8, 24];
        int w = Math.Min(a.Width, b.Width), h = Math.Min(a.Height, b.Height);
        var over = new long[thresholds.Length];
        long sum = 0; int peak = 0;
        for (int y = 0; y < h; y++)
        {
            int oa = y * a.Width * 3, ob = y * b.Width * 3;
            for (int x = 0; x < w; x++, oa += 3, ob += 3)
            {
                int dr = Math.Abs(a._rgb[oa] - b._rgb[ob]), dg = Math.Abs(a._rgb[oa + 1] - b._rgb[ob + 1]), db = Math.Abs(a._rgb[oa + 2] - b._rgb[ob + 2]);
                sum += dr + dg + db;
                int d = Math.Max(dr, Math.Max(dg, db));
                if (d > peak) peak = d;
                for (int i = 0; i < thresholds.Length; i++) if (d > thresholds[i]) over[i]++;
            }
        }
        long px = (long)w * h;
        return new GateDiff(a.Width, a.Height, b.Width, b.Height, px, thresholds, over, peak, px == 0 ? 0 : (double)sum / (px * 3));
    }

    /// <summary>A picture of where two images differ: |a − b| per channel × <paramref name="amplify"/>, over a dim
    /// grey copy of <paramref name="a"/> for orientation. Pixels outside the common region (size mismatch) are magenta.</summary>
    public static GateImage DiffImage(GateImage a, GateImage b, int amplify = 4)
    {
        int W = Math.Max(a.Width, b.Width), H = Math.Max(a.Height, b.Height);
        int w = Math.Min(a.Width, b.Width), h = Math.Min(a.Height, b.Height);
        var o = new byte[W * H * 3];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int oo = (y * W + x) * 3;
                if (x >= w || y >= h) { o[oo] = 255; o[oo + 1] = 0; o[oo + 2] = 255; continue; }
                int oa = (y * a.Width + x) * 3, ob = (y * b.Width + x) * 3;
                int lum = (a._rgb[oa] * 54 + a._rgb[oa + 1] * 183 + a._rgb[oa + 2] * 19) >> 8;
                int bg = lum / 5;
                for (int c = 0; c < 3; c++)
                    o[oo + c] = (byte)Math.Min(255, bg + Math.Abs(a._rgb[oa + c] - b._rgb[ob + c]) * amplify);
            }
        return new GateImage(W, H, o);
    }

    /// <summary>Box-filtered downscale by an integer factor (1 = unchanged), for compact strips.</summary>
    public GateImage Downscale(int factor)
    {
        if (factor <= 1) return this;
        int w = Math.Max(1, Width / factor), h = Math.Max(1, Height / factor);
        var o = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 3; c++)
                {
                    int s = 0;
                    for (int yy = 0; yy < factor; yy++)
                        for (int xx = 0; xx < factor; xx++)
                            s += _rgb[((y * factor + yy) * Width + x * factor + xx) * 3 + c];
                    o[(y * w + x) * 3 + c] = (byte)(s / (factor * factor));
                }
        return new GateImage(w, h, o);
    }

    /// <summary>Panels next to each other (e.g. <c>A | B | diff</c>), each under a caption bar (5×7 pixel font: A–Z,
    /// 0–9 and <c> .:%-_/|&lt;&gt;=()+,#</c>; lower case is drawn as upper case). Panels of different heights are
    /// top-aligned.</summary>
    public static GateImage SideBySide(IReadOnlyList<GateImage> panels, IReadOnlyList<string>? captions = null, int gap = 6)
    {
        const int Scale = 2, Pad = 6;
        int bar = captions == null ? 0 : 7 * Scale + 2 * Pad;
        int W = panels.Sum(p => p.Width) + gap * (panels.Count - 1), H = bar + panels.Max(p => p.Height);
        var img = Solid(W, H, 24, 24, 28);
        int x0 = 0;
        for (int i = 0; i < panels.Count; i++)
        {
            var p = panels[i];
            for (int y = 0; y < p.Height; y++)
                Array.Copy(p._rgb, y * p.Width * 3, img._rgb, ((bar + y) * W + x0) * 3, p.Width * 3);
            if (captions != null && i < captions.Count)
                img.DrawText(x0 + Pad, Pad, captions[i], Scale, 235, 235, 235, maxX: x0 + p.Width - Pad);
            x0 += p.Width + gap;
        }
        return img;
    }

    /// <summary>Compare <paramref name="a"/> and <paramref name="b"/> and write the amplified diff image and/or the
    /// <c>A | B | diff</c> strip (either path may be null). Returns the comparison.</summary>
    public static GateDiff WriteComparison(GateImage a, GateImage b, string? diffPng, string? sideBySidePng,
                                           string labelA = "A", string labelB = "B", int amplify = 4, int downscale = 1)
    {
        var stats = Compare(a, b, 0, 8, 24);
        if (diffPng == null && sideBySidePng == null) return stats;
        var diff = DiffImage(a, b, amplify);
        diff.SavePng(diffPng);
        if (sideBySidePng != null)
        {
            string dl = stats.SizeMismatch ? $"DIFF: SIZE {a.Width}X{a.Height} VS {b.Width}X{b.Height}"
                                           : $"DIFF X{amplify}  >8 {stats.PercentOver(8):F2}%  >24 {stats.PercentOver(24):F2}%  MAX {stats.MaxChannelDiff}";
            SideBySide([a.Downscale(downscale), b.Downscale(downscale), diff.Downscale(downscale)], [labelA, labelB, dl]).SavePng(sideBySidePng);
        }
        return stats;
    }

    // ── text (5×7 bitmap font, for captions only) ───────────────────────────

    private static readonly Dictionary<char, byte[]> Font = new()
    {
        ['A'] = [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11], ['B'] = [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
        ['C'] = [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E], ['D'] = [0x1E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1E],
        ['E'] = [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F], ['F'] = [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
        ['G'] = [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F], ['H'] = [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
        ['I'] = [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E], ['J'] = [0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C],
        ['K'] = [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11], ['L'] = [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
        ['M'] = [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11], ['N'] = [0x11, 0x11, 0x19, 0x15, 0x13, 0x11, 0x11],
        ['O'] = [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E], ['P'] = [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
        ['Q'] = [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D], ['R'] = [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
        ['S'] = [0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E], ['T'] = [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
        ['U'] = [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E], ['V'] = [0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04],
        ['W'] = [0x11, 0x11, 0x11, 0x15, 0x15, 0x15, 0x0A], ['X'] = [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
        ['Y'] = [0x11, 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04], ['Z'] = [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
        ['0'] = [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E], ['1'] = [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
        ['2'] = [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F], ['3'] = [0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E],
        ['4'] = [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02], ['5'] = [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
        ['6'] = [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E], ['7'] = [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
        ['8'] = [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E], ['9'] = [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
        [' '] = [0, 0, 0, 0, 0, 0, 0], ['.'] = [0, 0, 0, 0, 0, 0x0C, 0x0C], [':'] = [0, 0x0C, 0x0C, 0, 0x0C, 0x0C, 0],
        ['%'] = [0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03], ['-'] = [0, 0, 0, 0x1F, 0, 0, 0], ['_'] = [0, 0, 0, 0, 0, 0, 0x1F],
        ['/'] = [0, 0x01, 0x02, 0x04, 0x08, 0x10, 0], ['|'] = [0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
        ['>'] = [0x08, 0x04, 0x02, 0x01, 0x02, 0x04, 0x08], ['<'] = [0x02, 0x04, 0x08, 0x10, 0x08, 0x04, 0x02],
        ['='] = [0, 0, 0x1F, 0, 0x1F, 0, 0], ['('] = [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
        [')'] = [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08], ['+'] = [0, 0x04, 0x04, 0x1F, 0x04, 0x04, 0],
        [','] = [0, 0, 0, 0, 0x0C, 0x04, 0x08], ['#'] = [0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A],
    };

    /// <summary>Draw a caption (5×7 font × <paramref name="scale"/>) with its top-left at (x, y); clipped at
    /// <paramref name="maxX"/> and the image edges.</summary>
    public void DrawText(int x, int y, string text, int scale, byte r, byte g, byte b, int maxX = int.MaxValue)
    {
        maxX = Math.Min(maxX, Width);
        foreach (char ch in text.ToUpperInvariant())
        {
            if (x + 5 * scale > maxX) break;
            if (Font.TryGetValue(ch, out var rows))
                for (int ry = 0; ry < 7; ry++)
                    for (int rx = 0; rx < 5; rx++)
                        if ((rows[ry] >> (4 - rx) & 1) != 0)
                            for (int sy = 0; sy < scale; sy++)
                                for (int sx = 0; sx < scale; sx++)
                                {
                                    int px = x + rx * scale + sx, py = y + ry * scale + sy;
                                    if (px < 0 || py < 0 || px >= Width || py >= Height) continue;
                                    int o = (py * Width + px) * 3;
                                    _rgb[o] = r; _rgb[o + 1] = g; _rgb[o + 2] = b;
                                }
            x += 6 * scale;
        }
    }

    // ── PNG writer (RGB8, adaptive row filters, zlib from the BCL: no engine, no extra package) ──

    /// <summary>Save as an 8-bit RGB PNG (creates the directory). No-op when <paramref name="path"/> is null.</summary>
    public void SavePng(string? path)
    {
        if (path == null) return;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir != null) Directory.CreateDirectory(dir);
        using var fs = File.Create(path);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, Width); WriteBe(ihdr, 4, Height);
        ihdr[8] = 8; ihdr[9] = 2;   // 8 bits, RGB; compression/filter/interlace 0
        WriteChunk(fs, "IHDR", ihdr);

        var zbuf = new MemoryStream();
        using (var z = new ZLibStream(zbuf, CompressionLevel.Optimal, leaveOpen: true))
        {
            int stride = Width * 3;
            var prev = new byte[stride];
            var cur = new byte[stride];
            var best = new byte[stride + 1];
            var trial = new byte[stride + 1];
            for (int y = 0; y < Height; y++)
            {
                Array.Copy(_rgb, y * stride, cur, 0, stride);
                long bestScore = long.MaxValue;
                for (byte f = 0; f <= 4; f++)
                {
                    trial[0] = f;
                    long score = 0;
                    for (int i = 0; i < stride; i++)
                    {
                        int left = i >= 3 ? cur[i - 3] : 0, up = prev[i], ul = i >= 3 ? prev[i - 3] : 0;
                        int pred = f switch { 0 => 0, 1 => left, 2 => up, 3 => (left + up) >> 1, _ => Paeth(left, up, ul) };
                        byte v = (byte)(cur[i] - pred);
                        trial[i + 1] = v;
                        score += v < 128 ? v : 256 - v;
                    }
                    if (score < bestScore) { bestScore = score; Array.Copy(trial, best, stride + 1); }
                }
                z.Write(best, 0, stride + 1);
                (prev, cur) = (cur, prev);
            }
        }
        WriteChunk(fs, "IDAT", zbuf.ToArray());
        WriteChunk(fs, "IEND", []);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteBe(byte[] buf, int at, int v)
    {
        buf[at] = (byte)(v >> 24); buf[at + 1] = (byte)(v >> 16); buf[at + 2] = (byte)(v >> 8); buf[at + 3] = (byte)v;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; WriteBe(len, 0, data.Length);
        s.Write(len);
        var head = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(head);
        s.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFFu, head), data) ^ 0xFFFFFFFFu;
        var c = new byte[4]; WriteBe(c, 0, (int)crc);
        s.Write(c);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc(uint crc, byte[] data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}

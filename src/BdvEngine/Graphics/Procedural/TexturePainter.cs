using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>How a painter operation combines with the pixels already there (canvas
/// <c>globalCompositeOperation</c>).</summary>
public enum PaintBlend
{
    /// <summary>Source-over alpha compositing (the canvas default).</summary>
    Normal,
    /// <summary>Overwrite, alpha included (weighted only by antialiasing coverage and Opacity).</summary>
    Replace,
    Add,
    Subtract,
    Multiply,
    Screen,
    Overlay,
    Darken,
    Lighten,
    /// <summary>Reduce alpha (cut holes for cutout textures).</summary>
    Erase,
}

/// <summary>Which channel(s) to read when converting a painter to a <see cref="FloatMap"/>.</summary>
public enum Channel
{
    R, G, B, A, Luminance
}

/// <summary>
/// A canvas-like RGBA image in memory — the BdvEngine answer to "draw on a 2D canvas, then use it
/// as a <c>CanvasTexture</c>". Pixels are <see cref="Vector4"/> 0..1 (straight alpha, sRGB-encoded
/// colour like a canvas), row 0 = TOP. Shapes are antialiased; with <see cref="Wrap"/> on (the
/// default) anything drawn across an edge continues on the opposite side, so textures stay
/// tileable however you paint them.
/// <code>
/// var p = new TexturePainter(256).Clear(Rgba.Hex("#6b4a2f"));
/// p.FillCircle(128, 128, 60, Rgba.Hex("#e8c070"));
/// p.Line(0, 0, 256, 256, 6, Rgba.Gray(0.1f));
/// p.ToTexture("sign");                          // register for a Material
/// p.SavePng("shots/sign.png");                  // eyeball it
/// </code>
/// All operations return <c>this</c> for chaining. 512² full-image operations take a few ms.
/// </summary>
public sealed class TexturePainter
{
    public int Width
    {
        get;
    }
    public int Height
    {
        get;
    }
    /// <summary>Row-major pixels, index = y·Width + x.</summary>
    public Vector4[] Pixels
    {
        get;
    }
    /// <summary>Wrap drawing and sampling around the edges (tileable). Default true.</summary>
    public bool Wrap { get; set; } = true;
    /// <summary>Composite mode for draw operations.</summary>
    public PaintBlend Blend { get; set; } = PaintBlend.Normal;
    /// <summary>Global alpha multiplier for draw operations (canvas <c>globalAlpha</c>).</summary>
    public float Opacity { get; set; } = 1f;
    /// <summary>True for colour (albedo/emissive) images, false for data (normal maps, ORM, masks).
    /// Decides the default <see cref="TextureOptions"/> in <see cref="ToTexture"/>.</summary>
    public bool IsColor { get; set; } = true;

    /// <summary>New image, transparent black unless <paramref name="fill"/> is given.
    /// <paramref name="height"/> defaults to square.</summary>
    public TexturePainter(int width, int height = 0, Vector4? fill = null)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        Width = width;
        Height = height > 0 ? height : width;
        Pixels = new Vector4[Width * Height];
        if (fill.HasValue)
            Array.Fill(Pixels, fill.Value);
    }

    /// <summary>Load an image file (PNG/JPG/...) to paint over.</summary>
    public static TexturePainter Load(string path)
    {
        using var fs = File.OpenRead(path);
        var img = StbImageSharp.ImageResult.FromStream(fs, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
        var p = new TexturePainter(img.Width, img.Height);
        for (int i = 0; i < p.Pixels.Length; i++)
            p.Pixels[i] = new Vector4(img.Data[4 * i], img.Data[4 * i + 1], img.Data[4 * i + 2], img.Data[4 * i + 3]) / 255f;
        return p;
    }

    /// <summary>Pixel access; coordinates wrap (or clamp when <see cref="Wrap"/> is off).</summary>
    public Vector4 this[int x, int y]
    {
        get => Pixels[Index(x, y)];
        set => Pixels[Index(x, y)] = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Index(int x, int y)
    {
        if (Wrap)
        {
            x %= Width;
            if (x < 0)
                x += Width;
            y %= Height;
            if (y < 0)
                y += Height;
        }
        else
        {
            x = Math.Clamp(x, 0, Width - 1);
            y = Math.Clamp(y, 0, Height - 1);
        }
        return y * Width + x;
    }

    /// <summary>Bilinear sample at uv (0..1, (0,0) = top-left).</summary>
    public Vector4 Sample(float u, float v)
    {
        float x = u * Width - 0.5f, y = v * Height - 0.5f;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        return Vector4.Lerp(Vector4.Lerp(this[x0, y0], this[x0 + 1, y0], fx),
                            Vector4.Lerp(this[x0, y0 + 1], this[x0 + 1, y0 + 1], fx), fy);
    }

    // ── whole-image operations ──────────────────────────────────────────────────────────────

    /// <summary>Set every pixel (ignores <see cref="Blend"/>).</summary>
    public TexturePainter Clear(Vector4 color)
    {
        Array.Fill(Pixels, color);
        return this;
    }

    /// <summary>Paint the whole image with a colour through <see cref="Blend"/> / <see cref="Opacity"/>.</summary>
    public TexturePainter Fill(Vector4 color)
    {
        for (int i = 0; i < Pixels.Length; i++)
            Put(i, color, 1f);
        return this;
    }

    /// <summary>Replace every pixel with <paramref name="f"/>(x, y). <paramref name="parallel"/> runs
    /// rows on all cores — only for pure functions (Noise methods are; a shared Random is not).</summary>
    public TexturePainter Generate(Func<int, int, Vector4> f, bool parallel = false)
    {
        if (parallel)
            Parallel.For(0, Height, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int y) => { int o = y * Width; for (int x = 0; x < Width; x++) Pixels[o + x] = f(x, y); });
        else
        for (int y = 0, o = 0; y < Height; y++)
        for (int x = 0; x < Width; x++, o++)
            Pixels[o] = f(x, y);
        return this;
    }

    /// <summary>Replace every pixel with <paramref name="f"/>(u, v) at pixel centres, u,v ∈ (0,1) —
    /// resolution-independent, and tileable when f is (the <c>Noise.Tile*</c> functions are).</summary>
    public TexturePainter GenerateUV(Func<float, float, Vector4> f, bool parallel = false)
    {
        float iw = 1f / Width, ih = 1f / Height;
        return Generate((x, y) => f((x + 0.5f) * iw, (y + 0.5f) * ih), parallel);
    }

    /// <summary>Blend <paramref name="f"/>(x, y) over every pixel through <see cref="Blend"/> /
    /// <see cref="Opacity"/> — e.g. multiply a noise layer onto a base.</summary>
    public TexturePainter Composite(Func<int, int, Vector4> f, bool parallel = false)
    {
        if (parallel)
            Parallel.For(0, Height, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int y) => { int o = y * Width; for (int x = 0; x < Width; x++) Put(o + x, f(x, y), 1f); });
        else
        for (int y = 0, o = 0; y < Height; y++)
        for (int x = 0; x < Width; x++, o++)
            Put(o, f(x, y), 1f);
        return this;
    }

    /// <summary>Transform every pixel.</summary>
    public TexturePainter Apply(Func<Vector4, Vector4> f)
    {
        for (int i = 0; i < Pixels.Length; i++)
            Pixels[i] = f(Pixels[i]);
        return this;
    }

    /// <summary>Transform every pixel knowing its position.</summary>
    public TexturePainter Apply(Func<int, int, Vector4, Vector4> f)
    {
        for (int y = 0, o = 0; y < Height; y++)
        for (int x = 0; x < Width; x++, o++)
            Pixels[o] = f(x, y, Pixels[o]);
        return this;
    }

    /// <summary>Multiply every pixel (RGBA) by a colour.</summary>
    public TexturePainter Multiply(Vector4 color)
    {
        for (int i = 0; i < Pixels.Length; i++)
            Pixels[i] *= color;
        return this;
    }

    /// <summary>Invert RGB.</summary>
    public TexturePainter Invert()
    {
        for (int i = 0; i < Pixels.Length; i++)
        {
            var p = Pixels[i];
            Pixels[i] = new Vector4(1 - p.X, 1 - p.Y, 1 - p.Z, p.W);
        }
        return this;
    }

    /// <summary>Photoshop-style levels on RGB: remap [black, white] to [0,1], then gamma.</summary>
    public TexturePainter Levels(float black = 0f, float white = 1f, float gamma = 1f)
    {
        float inv = 1f / MathF.Max(white - black, 1e-6f), g = 1f / MathF.Max(gamma, 1e-3f);
        for (int i = 0; i < Pixels.Length; i++)
        {
            var p = Pixels[i];
            Pixels[i] = new Vector4(L(p.X), L(p.Y), L(p.Z), p.W);
        }
        return this;
        float L(float c) => MathF.Pow(Math.Clamp((c - black) * inv, 0f, 1f), g);
    }

    /// <summary>Blend toward greyscale (1 = fully grey).</summary>
    public TexturePainter Desaturate(float amount = 1f)
    {
        for (int i = 0; i < Pixels.Length; i++)
        {
            var p = Pixels[i];
            float l = Rgba.Luminance(p);
            Pixels[i] = new Vector4(p.X + (l - p.X) * amount, p.Y + (l - p.Y) * amount, p.Z + (l - p.Z) * amount, p.W);
        }
        return this;
    }

    /// <summary>Add per-pixel grain of ±<paramref name="amount"/> to RGB (deterministic per seed).</summary>
    public TexturePainter AddNoise(float amount = 0.05f, int seed = 1, bool monochrome = true)
    {
        for (int i = 0; i < Pixels.Length; i++)
        {
            float r = (Noise.U01(Noise.HashU(i, seed, 11)) - 0.5f) * 2f * amount;
            float g = monochrome ? r : (Noise.U01(Noise.HashU(i, seed, 12)) - 0.5f) * 2f * amount;
            float b = monochrome ? r : (Noise.U01(Noise.HashU(i, seed, 13)) - 0.5f) * 2f * amount;
            var p = Pixels[i];
            Pixels[i] = Clamp01(new Vector4(p.X + r, p.Y + g, p.Z + b, p.W));
        }
        return this;
    }

    /// <summary>Gaussian-like blur (three box passes) with roughly <paramref name="radius"/> pixels
    /// of standard deviation. Wraps around the edges when <see cref="Wrap"/> is on (tileable stays
    /// tileable). Cost is independent of the radius.</summary>
    public TexturePainter Blur(float radius)
    {
        int r = BoxRadius(radius);
        if (r <= 0)
            return this;
        var tmp = new Vector4[Pixels.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxH(Pixels, tmp, r);
            BoxV(tmp, Pixels, r);
        }
        return this;
    }

    internal static int BoxRadius(float sigma) => sigma <= 0 ? 0 : Math.Max(1, (int)MathF.Round((-1f + MathF.Sqrt(1f + 4f * sigma * sigma)) / 2f));

    private void BoxH(Vector4[] src, Vector4[] dst, int r)
    {
        int w = Width;
        float inv = 1f / (2 * r + 1);
        bool wrap = Wrap;
        Parallel.For(0, Height, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int y) =>
        {
            int row = y * w;
            var sum = Vector4.Zero;
            for (int k = -r; k <= r; k++)
                sum += src[row + Col(k, w, wrap)];
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = sum * inv;
                sum += src[row + Col(x + r + 1, w, wrap)] - src[row + Col(x - r, w, wrap)];
            }
        });
    }

    private void BoxV(Vector4[] src, Vector4[] dst, int r)
    {
        int w = Width, h = Height;
        float inv = 1f / (2 * r + 1);
        bool wrap = Wrap;
        Parallel.For(0, w, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int x) =>
        {
            var sum = Vector4.Zero;
            for (int k = -r; k <= r; k++)
                sum += src[Col(k, h, wrap) * w + x];
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = sum * inv;
                sum += src[Col(y + r + 1, h, wrap) * w + x] - src[Col(y - r, h, wrap) * w + x];
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Col(int i, int n, bool wrap)
    {
        if (wrap)
        {
            i %= n;
            return i < 0 ? i + n : i;
        }
        return i < 0 ? 0 : i >= n ? n - 1 : i;
    }

    // ── shapes ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Filled rectangle (pixel units, top-left origin), antialiased at fractional edges.</summary>
    public TexturePainter FillRect(float x, float y, float w, float h, Vector4 color)
        => Raster(new RectCov(x, y, x + w, y + h), x, y, x + w, y + h, color);

    /// <summary>Rectangle outline of the given line width, centred on the rectangle's edge.</summary>
    public TexturePainter StrokeRect(float x, float y, float w, float h, float lineWidth, Vector4 color)
    {
        float hw = lineWidth / 2;
        FillRect(x - hw, y - hw, w + lineWidth, lineWidth, color);
        FillRect(x - hw, y + h - hw, w + lineWidth, lineWidth, color);
        FillRect(x - hw, y + hw, lineWidth, h - lineWidth, color);
        FillRect(x + w - hw, y + hw, lineWidth, h - lineWidth, color);
        return this;
    }

    /// <summary>Filled rectangle with rounded corners.</summary>
    public TexturePainter FillRoundRect(float x, float y, float w, float h, float radius, Vector4 color)
    {
        radius = MathF.Max(0, MathF.Min(radius, MathF.Min(w, h) / 2));
        return Raster(new RoundRectCov(x + w / 2, y + h / 2, w / 2, h / 2, radius), x, y, x + w, y + h, color);
    }

    /// <summary>Filled circle.</summary>
    public TexturePainter FillCircle(float cx, float cy, float radius, Vector4 color)
        => Raster(new EllipseCov(cx, cy, radius, radius, 0), cx - radius, cy - radius, cx + radius, cy + radius, color);

    /// <summary>Filled ellipse, optionally rotated (radians).</summary>
    public TexturePainter FillEllipse(float cx, float cy, float rx, float ry, Vector4 color, float rotation = 0)
    {
        float r = MathF.Max(rx, ry);
        return Raster(new EllipseCov(cx, cy, rx, ry, rotation), cx - r, cy - r, cx + r, cy + r, color);
    }

    /// <summary>Circle outline.</summary>
    public TexturePainter StrokeCircle(float cx, float cy, float radius, float lineWidth, Vector4 color)
    {
        float r = radius + lineWidth;
        return Raster(new RingCov(cx, cy, radius, lineWidth / 2), cx - r, cy - r, cx + r, cy + r, color);
    }

    /// <summary>Thick antialiased line with round caps.</summary>
    public TexturePainter Line(float x0, float y0, float x1, float y1, float width, Vector4 color)
    {
        float hw = width / 2 + 1;
        return Raster(new SegmentCov(new Vector2(x0, y0), new Vector2(x1, y1), width / 2),
                      MathF.Min(x0, x1) - hw, MathF.Min(y0, y1) - hw, MathF.Max(x0, x1) + hw, MathF.Max(y0, y1) + hw, color);
    }

    /// <summary>Connected line through points (one shape, so translucent joints don't double up).</summary>
    public TexturePainter Polyline(IReadOnlyList<Vector2> points, float width, Vector4 color, bool closed = false)
    {
        if (points.Count < 2)
            return this;
        var pts = points.ToArray();
        if (closed)
            pts = pts.Append(pts[0]).ToArray();
        float minX = pts.Min(p => p.X), minY = pts.Min(p => p.Y), maxX = pts.Max(p => p.X), maxY = pts.Max(p => p.Y);
        float hw = width / 2 + 1;
        return Raster(new PolylineCov(pts, width / 2), minX - hw, minY - hw, maxX + hw, maxY + hw, color);
    }

    /// <summary>Filled polygon (even-odd rule), antialiased with 4× vertical supersampling.</summary>
    public TexturePainter FillPolygon(IReadOnlyList<Vector2> points, Vector4 color)
    {
        if (points.Count < 3)
            return this;
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var p in points)
        {
            minX = MathF.Min(minX, p.X);
            minY = MathF.Min(minY, p.Y);
            maxX = MathF.Max(maxX, p.X);
            maxY = MathF.Max(maxY, p.Y);
        }
        Range(minX, maxX, Width, out int bx0, out int bx1, out bool wrapX);
        Range(minY, maxY, Height, out int by0, out int by1, out bool wrapY);
        int bw = bx1 - bx0;
        var cov = new float[bw];
        var xs = new List<float>(16);
        int n = points.Count;
        for (int py = by0; py < by1; py++)
        {
            Array.Clear(cov);
            for (int s = 0; s < 4; s++)
            {
                float sy = py + (s + 0.5f) / 4f;
                xs.Clear();
                for (int i = 0, j = n - 1; i < n; j = i++)
                {
                    var a = points[j];
                    var b = points[i];
                    if ((a.Y <= sy && b.Y > sy) || (b.Y <= sy && a.Y > sy))
                        xs.Add(a.X + (sy - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                }
                xs.Sort();
                for (int k = 0; k + 1 < xs.Count; k += 2)
                {
                    float xa = MathF.Max(xs[k], bx0), xb = MathF.Min(xs[k + 1], bx1);
                    if (xb <= xa)
                        continue;
                    int ia = (int)MathF.Floor(xa), ib = (int)MathF.Floor(xb);
                    for (int px = ia; px <= ib && px < bx1; px++)
                    {
                        float c = MathF.Min(px + 1, xb) - MathF.Max(px, xa);
                        if (c > 0)
                            cov[px - bx0] += c * 0.25f;
                    }
                }
            }
            int yy = wrapY ? Col(py, Height, true) : py;
            if (yy < 0 || yy >= Height)
                continue;
            for (int i = 0; i < bw; i++)
            {
                if (cov[i] <= 0)
                    continue;
                int xx = wrapX ? Col(bx0 + i, Width, true) : bx0 + i;
                if (xx < 0 || xx >= Width)
                    continue;
                Put(yy * Width + xx, color, MathF.Min(1f, cov[i]));
            }
        }
        return this;
    }

    // ── gradients ───────────────────────────────────────────────────────────────────────────

    /// <summary>Fill the whole image with a linear gradient from <paramref name="from"/> (t = 0) to
    /// <paramref name="to"/> (t = 1), through <see cref="Blend"/>.</summary>
    public TexturePainter LinearGradient(Gradient gradient, Vector2 from, Vector2 to)
    {
        var d = to - from;
        float inv = 1f / MathF.Max(d.LengthSquared(), 1e-12f);
        return Composite((x, y) => gradient.Evaluate(Vector2.Dot(new Vector2(x + 0.5f, y + 0.5f) - from, d) * inv));
    }

    /// <summary>Radial gradient: t = distance from <paramref name="center"/> / <paramref name="radius"/>.
    /// With <paramref name="clip"/>, only the disc is painted (soft spots, vignettes, glows).</summary>
    public TexturePainter RadialGradient(Gradient gradient, Vector2 center, float radius, bool clip = false)
    {
        float inv = 1f / MathF.Max(radius, 1e-6f);
        if (!clip)
            return Composite((x, y) => gradient.Evaluate(Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), center) * inv));
        return Raster(new RadialCov(center, radius, gradient), center.X - radius, center.Y - radius, center.X + radius, center.Y + radius, Vector4.One);
    }

    // ── images ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Composite another painter at (x, y), scaled, bilinear-sampled, through <see cref="Blend"/>.</summary>
    public TexturePainter DrawImage(TexturePainter src, float x, float y, float scale = 1f)
    {
        float w = src.Width * scale, h = src.Height * scale;
        return Raster(new ImageCov(src, x, y, w, h), x, y, x + w, y + h, Vector4.One);
    }

    /// <summary>Deep copy.</summary>
    public TexturePainter Clone()
    {
        var c = new TexturePainter(Width, Height) { Wrap = Wrap, Blend = Blend, Opacity = Opacity, IsColor = IsColor };
        Array.Copy(Pixels, c.Pixels, Pixels.Length);
        return c;
    }

    // ── export ──────────────────────────────────────────────────────────────────────────────

    /// <summary>One channel (or luminance) as a <see cref="FloatMap"/>.</summary>
    public FloatMap ToFloatMap(Channel channel = Channel.Luminance)
    {
        var m = new FloatMap(Width, Height) { Wrap = Wrap };
        for (int i = 0; i < Pixels.Length; i++)
        {
            var p = Pixels[i];
            m.Data[i] = channel switch
            {
                Channel.R => p.X,
                Channel.G => p.Y,
                Channel.B => p.Z,
                Channel.A => p.W,
                _ => Rgba.Luminance(p),
            };
        }
        return m;
    }

    /// <summary>RGBA8 bytes, row 0 = top (what <see cref="Texture.Create"/> and PNG want).</summary>
    public byte[] ToRgba8()
    {
        var b = new byte[Pixels.Length * 4];
        for (int i = 0; i < Pixels.Length; i++)
        {
            var p = Pixels[i];
            b[4 * i] = ToByte(p.X);
            b[4 * i + 1] = ToByte(p.Y);
            b[4 * i + 2] = ToByte(p.Z);
            b[4 * i + 3] = ToByte(p.W);
        }
        return b;
    }

    /// <summary>Upload as (or update) the texture <paramref name="name"/>. Default options: sRGB colour
    /// (<see cref="TextureOptions.Color"/>) when <see cref="IsColor"/>, else linear data — both
    /// repeat-wrapped, trilinear, anisotropic. Needs the GL context (setup / Init onward).</summary>
    public Texture ToTexture(string name, TextureOptions? options = null)
        => ProceduralTextures.Upload(name, Width, Height, ToRgba8(), options ?? (IsColor ? TextureOptions.Color : TextureOptions.Data));

    /// <summary>Write a PNG (for looking at, or caching to disk).</summary>
    public TexturePainter SavePng(string path)
    {
        PngWriter.SavePng(path, Width, Height, ToRgba8());
        return this;
    }

    // ── internals ───────────────────────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte ToByte(float v) => (byte)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 Clamp01(Vector4 v) => Vector4.Clamp(v, Vector4.Zero, Vector4.One);

    /// <summary>Composite one source colour into pixel <paramref name="i"/> with coverage.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Put(int i, Vector4 s, float coverage)
    {
        float k = coverage * Opacity;
        if (k <= 0f)
            return;
        ref var d = ref Pixels[i];
        float a = s.W * k;
        switch (Blend)
        {
            case PaintBlend.Normal:
                {
                    float outA = a + d.W * (1 - a);
                    if (outA <= 1e-6f)
                    {
                        d = Vector4.Zero;
                        return;
                    }
                    var rgb = (new Vector3(s.X, s.Y, s.Z) * a + new Vector3(d.X, d.Y, d.Z) * d.W * (1 - a)) / outA;
                    d = Clamp01(new Vector4(rgb, outA));
                    return;
                }
            case PaintBlend.Replace:
                d = Clamp01(Vector4.Lerp(d, s, MathF.Min(k, 1f)));
                return;
            case PaintBlend.Erase:
                d.W = Math.Clamp(d.W * (1 - a), 0f, 1f);
                return;
        }
        var D = new Vector3(d.X, d.Y, d.Z);
        var S = new Vector3(s.X, s.Y, s.Z);
        Vector3 r = Blend switch
        {
            PaintBlend.Add => D + S * a,
            PaintBlend.Subtract => D - S * a,
            PaintBlend.Multiply => Vector3.Lerp(D, D * S, a),
            PaintBlend.Screen => Vector3.Lerp(D, Vector3.One - (Vector3.One - D) * (Vector3.One - S), a),
            PaintBlend.Overlay => Vector3.Lerp(D, new Vector3(Ov(D.X, S.X), Ov(D.Y, S.Y), Ov(D.Z, S.Z)), a),
            PaintBlend.Darken => Vector3.Lerp(D, Vector3.Min(D, S), a),
            PaintBlend.Lighten => Vector3.Lerp(D, Vector3.Max(D, S), a),
            _ => D,
        };
        d = Clamp01(new Vector4(r, d.W));

        static float Ov(float b, float t) => b < 0.5f ? 2 * b * t : 1 - 2 * (1 - b) * (1 - t);
    }

    /// <summary>Pixel range to iterate for a shape spanning [lo, hi): wraps when the shape is smaller
    /// than the image, otherwise clamps to the image.</summary>
    private void Range(float lo, float hi, int size, out int a, out int b, out bool wrap)
    {
        a = (int)MathF.Floor(lo);
        b = (int)MathF.Ceiling(hi);
        wrap = Wrap && (b - a) < size;
        if (!wrap)
        {
            a = Math.Max(a, 0);
            b = Math.Min(b, size);
        }
    }

    private interface ICoverage
    {
        /// <summary>Colour and coverage at a pixel centre.</summary>
        float Coverage(float px, float py, ref Vector4 color);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private TexturePainter Raster<T>(T shape, float x0, float y0, float x1, float y1, Vector4 color) where T : struct, ICoverage
    {
        Range(x0, x1, Width, out int ax, out int bx, out bool wx);
        Range(y0, y1, Height, out int ay, out int by, out bool wy);
        for (int py = ay; py < by; py++)
        {
            int yy = wy ? Col(py, Height, true) : py;
            int row = yy * Width;
            for (int px = ax; px < bx; px++)
            {
                var c = color;
                float cov = shape.Coverage(px + 0.5f, py + 0.5f, ref c);
                if (cov <= 0f)
                    continue;
                int xx = wx ? Col(px, Width, true) : px;
                Put(row + xx, c, MathF.Min(cov, 1f));
            }
        }
        return this;
    }

    private readonly struct RectCov(float x0, float y0, float x1, float y1) : ICoverage
    {
        public float Coverage(float px, float py, ref Vector4 color)
        {
            float cx = MathF.Min(px + 0.5f, x1) - MathF.Max(px - 0.5f, x0);
            float cy = MathF.Min(py + 0.5f, y1) - MathF.Max(py - 0.5f, y0);
            return cx <= 0 || cy <= 0 ? 0 : MathF.Min(cx, 1) * MathF.Min(cy, 1);
        }
    }

    private readonly struct RoundRectCov(float cx, float cy, float hx, float hy, float r) : ICoverage
    {
        public float Coverage(float px, float py, ref Vector4 color)
        {
            float qx = MathF.Abs(px - cx) - (hx - r), qy = MathF.Abs(py - cy) - (hy - r);
            float sd = new Vector2(MathF.Max(qx, 0), MathF.Max(qy, 0)).Length() + MathF.Min(MathF.Max(qx, qy), 0) - r;
            return Math.Clamp(0.5f - sd, 0f, 1f);
        }
    }

    private readonly struct EllipseCov(float cx, float cy, float rx, float ry, float rot) : ICoverage
    {
        public float Coverage(float px, float py, ref Vector4 color)
        {
            float dx = px - cx, dy = py - cy;
            if (rot != 0)
            {
                float c = MathF.Cos(-rot), s = MathF.Sin(-rot);
                (dx, dy) = (dx * c - dy * s, dx * s + dy * c);
            }
            float sd;
            if (rx == ry)
                sd = MathF.Sqrt(dx * dx + dy * dy) - rx;
            else
            {
                // Quilez's ellipse distance approximation: k0·(k0−1)/k1.
                float k0 = MathF.Sqrt(dx * dx / (rx * rx) + dy * dy / (ry * ry));
                float k1 = MathF.Sqrt(dx * dx / (rx * rx * rx * rx) + dy * dy / (ry * ry * ry * ry));
                sd = k1 > 1e-9f ? k0 * (k0 - 1) / k1 : -MathF.Min(rx, ry);
            }
            return Math.Clamp(0.5f - sd, 0f, 1f);
        }
    }

    private readonly struct RingCov(float cx, float cy, float r, float hw) : ICoverage
    {
        public float Coverage(float px, float py, ref Vector4 color)
        {
            float d = MathF.Abs(MathF.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy)) - r) - hw;
            return Math.Clamp(0.5f - d, 0f, 1f);
        }
    }

    private readonly struct SegmentCov(Vector2 a, Vector2 b, float hw) : ICoverage
    {
        public float Coverage(float px, float py, ref Vector4 color) => Math.Clamp(0.5f - (SegDist(new Vector2(px, py), a, b) - hw), 0f, 1f);
    }

    private readonly struct PolylineCov(Vector2[] pts, float hw) : ICoverage
    {
        public float Coverage(float px, float py, ref Vector4 color)
        {
            var p = new Vector2(px, py);
            float d = float.MaxValue;
            for (int i = 0; i + 1 < pts.Length; i++)
                d = MathF.Min(d, SegDist(p, pts[i], pts[i + 1]));
            return Math.Clamp(0.5f - (d - hw), 0f, 1f);
        }
    }

    private readonly struct RadialCov(Vector2 c, float r, Gradient g) : ICoverage
    {
        public float Coverage(float px, float py, ref Vector4 color)
        {
            float d = Vector2.Distance(new Vector2(px, py), c);
            color = g.Evaluate(d / r);
            return Math.Clamp(r - d + 0.5f, 0f, 1f);
        }
    }

    private readonly struct ImageCov(TexturePainter src, float x, float y, float w, float h) : ICoverage
    {
        public float Coverage(float px, float py, ref Vector4 color)
        {
            float u = (px - x) / w, v = (py - y) / h;
            if (u < 0 || u > 1 || v < 0 || v > 1)
                return 0;
            bool wrap = src.Wrap;
            src.Wrap = false;           // clamp at the source's own edges
            color = src.Sample(u, v);
            src.Wrap = wrap;
            return 1;
        }
    }

    private static float SegDist(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / MathF.Max(ab.LengthSquared(), 1e-12f), 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }
}

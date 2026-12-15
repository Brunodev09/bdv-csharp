using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>Which tileable noise <see cref="FloatMap.Noise"/> fills with.</summary>
public enum NoiseKind
{
    /// <summary>Blocky-smooth value noise.</summary>
    Value,
    /// <summary>One octave of gradient noise.</summary>
    Perlin,
    /// <summary>Fractal Perlin — clouds, dirt, general variation.</summary>
    Fbm,
    /// <summary>Sharp crests — veins, cracks, marble.</summary>
    Ridged,
    /// <summary>Billowy |noise| sum — smoke, lumpy stone.</summary>
    Turbulence,
    /// <summary>Distance to the nearest Voronoi point — pebbles, scales.</summary>
    Voronoi,
    /// <summary>Distance to the Voronoi cell border — cracked mud, grout.</summary>
    VoronoiEdge,
    /// <summary>A flat random value per Voronoi cell — stained glass, flagstones.</summary>
    Cells,
}

/// <summary>
/// A single-channel float image (heights, masks, roughness, AO), row 0 = top. The data side of
/// procedural texturing: build height with noise, shape it with Remap/Pow/Blur, then turn it into a
/// normal map (<see cref="ToNormalMap"/>), colours (<see cref="Colorize"/>) or an ORM channel.
/// <code>
/// var h = FloatMap.Noise(512, NoiseKind.Fbm, frequency: 4, seed: 3).Remap(0.3f, 0.8f);
/// h.ToNormalMap(depth: 0.03f).ToTexture("rock_n");
/// h.Colorize(Gradient.Of(Rgba.Hex("#3b3530"), Rgba.Hex("#8c8173"))).ToTexture("rock");
/// </code>
/// </summary>
public sealed class FloatMap
{
    public int Width
    {
        get;
    }
    public int Height
    {
        get;
    }
    /// <summary>Row-major values, index = y·Width + x.</summary>
    public float[] Data
    {
        get;
    }
    /// <summary>Wrap sampling, blurring and normal derivation around the edges (tileable).</summary>
    public bool Wrap { get; set; } = true;

    public FloatMap(int width, int height = 0, float fill = 0f)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        Width = width;
        Height = height > 0 ? height : width;
        Data = new float[Width * Height];
        if (fill != 0)
            Array.Fill(Data, fill);
    }

    /// <summary>A tileable noise map normalised to 0..1, generated in parallel.</summary>
    public static FloatMap Noise(int size, NoiseKind kind = NoiseKind.Fbm, int frequency = 4, int octaves = 5,
                                 float gain = 0.5f, int seed = 1, float jitter = 1f)
    {
        var n = new Noise(seed);
        var m = new FloatMap(size);
        Func<float, float, float> f = kind switch
        {
            NoiseKind.Value => (u, v) => n.TileValue(u, v, frequency),
            NoiseKind.Perlin => (u, v) => n.TilePerlin(u, v, frequency) * 0.5f + 0.5f,
            NoiseKind.Fbm => (u, v) => n.TileFbm(u, v, frequency, octaves, gain) * 0.5f + 0.5f,
            NoiseKind.Ridged => (u, v) => n.TileRidged(u, v, frequency, octaves, gain),
            NoiseKind.Turbulence => (u, v) => n.TileTurbulence(u, v, frequency, octaves, gain),
            NoiseKind.Voronoi => (u, v) => MathF.Min(1f, n.TileVoronoi(u, v, frequency, jitter).F1),
            NoiseKind.VoronoiEdge => (u, v) => MathF.Min(1f, n.TileVoronoi(u, v, frequency, jitter).Edge * 2f),
            _ => (u, v) => n.TileVoronoi(u, v, frequency, jitter).Id,
        };
        m.GenerateUV(f, parallel: true);
        return kind is NoiseKind.Perlin or NoiseKind.Fbm ? m.Normalize() : m;
    }

    public float this[int x, int y]
    {
        get => Data[Index(x, y)];
        set => Data[Index(x, y)] = value;
    }

    private int Index(int x, int y)
        => TexturePainter.Col(y, Height, Wrap) * Width + TexturePainter.Col(x, Width, Wrap);

    /// <summary>Bilinear sample at uv (0..1, (0,0) = top-left).</summary>
    public float Sample(float u, float v)
    {
        float x = u * Width - 0.5f, y = v * Height - 0.5f;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        float a = this[x0, y0], b = this[x0 + 1, y0], c = this[x0, y0 + 1], d = this[x0 + 1, y0 + 1];
        return (a + (b - a) * fx) + ((c + (d - c) * fx) - (a + (b - a) * fx)) * fy;
    }

    // ── generation ──────────────────────────────────────────────────────────────────────────

    public FloatMap Fill(float v)
    {
        Array.Fill(Data, v);
        return this;
    }

    /// <summary>Set every value from f(x, y). <paramref name="parallel"/> for pure functions only.</summary>
    public FloatMap Generate(Func<int, int, float> f, bool parallel = false)
    {
        if (parallel)
            Parallel.For(0, Height, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int y) => { int o = y * Width; for (int x = 0; x < Width; x++) Data[o + x] = f(x, y); });
        else
        for (int y = 0, o = 0; y < Height; y++)
        for (int x = 0; x < Width; x++, o++)
            Data[o] = f(x, y);
        return this;
    }

    /// <summary>Set every value from f(u, v) at pixel centres.</summary>
    public FloatMap GenerateUV(Func<float, float, float> f, bool parallel = false)
    {
        float iw = 1f / Width, ih = 1f / Height;
        return Generate((x, y) => f((x + 0.5f) * iw, (y + 0.5f) * ih), parallel);
    }

    /// <summary>Transform every value.</summary>
    public FloatMap Apply(Func<float, float> f)
    {
        for (int i = 0; i < Data.Length; i++)
            Data[i] = f(Data[i]);
        return this;
    }

    // ── shaping ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Minimum and maximum value.</summary>
    public (float Min, float Max) Range()
    {
        float mn = float.MaxValue, mx = float.MinValue;
        foreach (var v in Data)
        {
            if (v < mn)
                mn = v;
            if (v > mx)
                mx = v;
        }
        return (mn, mx);
    }

    /// <summary>Stretch the values to exactly [min, max].</summary>
    public FloatMap Normalize(float min = 0f, float max = 1f)
    {
        var (lo, hi) = Range();
        float k = hi > lo ? (max - min) / (hi - lo) : 0;
        for (int i = 0; i < Data.Length; i++)
            Data[i] = min + (Data[i] - lo) * k;
        return this;
    }

    /// <summary>Linear remap [inMin, inMax] → [outMin, outMax], clamped by default — the "levels" /
    /// contrast knob for masks and heights.</summary>
    public FloatMap Remap(float inMin, float inMax, float outMin = 0f, float outMax = 1f, bool clamp = true)
    {
        float k = 1f / (inMax - inMin == 0 ? 1e-6f : inMax - inMin);
        for (int i = 0; i < Data.Length; i++)
        {
            float t = (Data[i] - inMin) * k;
            if (clamp)
                t = Math.Clamp(t, 0f, 1f);
            Data[i] = outMin + (outMax - outMin) * t;
        }
        return this;
    }

    public FloatMap Clamp(float min = 0f, float max = 1f)
    {
        for (int i = 0; i < Data.Length; i++)
            Data[i] = Math.Clamp(Data[i], min, max);
        return this;
    }
    public FloatMap Invert()
    {
        for (int i = 0; i < Data.Length; i++)
            Data[i] = 1f - Data[i];
        return this;
    }
    public FloatMap Pow(float exponent)
    {
        for (int i = 0; i < Data.Length; i++)
            Data[i] = MathF.Pow(MathF.Max(Data[i], 0f), exponent);
        return this;
    }
    public FloatMap Add(float v)
    {
        for (int i = 0; i < Data.Length; i++)
            Data[i] += v;
        return this;
    }
    public FloatMap Multiply(float v)
    {
        for (int i = 0; i < Data.Length; i++)
            Data[i] *= v;
        return this;
    }

    /// <summary>this += other × weight (same size).</summary>
    public FloatMap Add(FloatMap other, float weight = 1f)
    {
        Same(other);
        for (int i = 0; i < Data.Length; i++)
            Data[i] += other.Data[i] * weight;
        return this;
    }
    public FloatMap Multiply(FloatMap other)
    {
        Same(other);
        for (int i = 0; i < Data.Length; i++)
            Data[i] *= other.Data[i];
        return this;
    }
    public FloatMap Max(FloatMap other)
    {
        Same(other);
        for (int i = 0; i < Data.Length; i++)
            Data[i] = MathF.Max(Data[i], other.Data[i]);
        return this;
    }
    public FloatMap Min(FloatMap other)
    {
        Same(other);
        for (int i = 0; i < Data.Length; i++)
            Data[i] = MathF.Min(Data[i], other.Data[i]);
        return this;
    }
    /// <summary>Blend toward another map by t.</summary>
    public FloatMap Lerp(FloatMap other, float t)
    {
        Same(other);
        for (int i = 0; i < Data.Length; i++)
            Data[i] += (other.Data[i] - Data[i]) * t;
        return this;
    }

    private void Same(FloatMap o)
    {
        if (o.Width != Width || o.Height != Height)
            throw new ArgumentException($"FloatMap sizes differ ({Width}x{Height} vs {o.Width}x{o.Height}).");
    }

    /// <summary>Gaussian-like blur (three box passes, ~<paramref name="radius"/> px standard deviation).</summary>
    public FloatMap Blur(float radius)
    {
        int r = TexturePainter.BoxRadius(radius);
        if (r <= 0)
            return this;
        var tmp = new float[Data.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxH(Data, tmp, r);
            BoxV(tmp, Data, r);
        }
        return this;
    }

    private void BoxH(float[] src, float[] dst, int r)
    {
        int w = Width;
        bool wrap = Wrap;
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, Height, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int y) =>
        {
            int row = y * w;
            float sum = 0;
            for (int k = -r; k <= r; k++)
                sum += src[row + TexturePainter.Col(k, w, wrap)];
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = sum * inv;
                sum += src[row + TexturePainter.Col(x + r + 1, w, wrap)] - src[row + TexturePainter.Col(x - r, w, wrap)];
            }
        });
    }

    private void BoxV(float[] src, float[] dst, int r)
    {
        int w = Width, h = Height;
        bool wrap = Wrap;
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, w, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int x) =>
        {
            float sum = 0;
            for (int k = -r; k <= r; k++)
                sum += src[TexturePainter.Col(k, h, wrap) * w + x];
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = sum * inv;
                sum += src[TexturePainter.Col(y + r + 1, h, wrap) * w + x] - src[TexturePainter.Col(y - r, h, wrap) * w + x];
            }
        });
    }

    /// <summary>
    /// Ambient occlusion estimated from this HEIGHT map: points below their blurred surroundings
    /// (mortar lines, cracks, gaps between stones) darken. Returns a new map, 1 = open, lower =
    /// occluded. <paramref name="radius"/> in pixels.
    /// </summary>
    public FloatMap ToOcclusion(float radius = 8f, float strength = 2f)
    {
        var blurred = Clone().Blur(radius);
        var ao = new FloatMap(Width, Height) { Wrap = Wrap };
        for (int i = 0; i < Data.Length; i++)
            ao.Data[i] = Math.Clamp(1f - MathF.Max(0f, blurred.Data[i] - Data[i]) * strength, 0f, 1f);
        return ao;
    }

    public FloatMap Clone()
    {
        var c = new FloatMap(Width, Height) { Wrap = Wrap };
        Array.Copy(Data, c.Data, Data.Length);
        return c;
    }

    // ── conversion ──────────────────────────────────────────────────────────────────────────

    /// <summary>Treat this as a height field and derive a tangent-space normal map (OpenGL/glTF
    /// convention, green = up the image). <paramref name="depth"/> = relief depth as a fraction of
    /// the texture width (0.01–0.05 typical). Returns a data painter (linear when uploaded).</summary>
    public TexturePainter ToNormalMap(float depth = 0.02f, bool invertGreen = false)
    {
        var bytes = new byte[Width * Height * 4];
        NormalMapGenerator.FromHeight(Data, Width, Height, bytes, depth, Wrap, invertGreen);
        var p = new TexturePainter(Width, Height) { IsColor = false, Wrap = Wrap };
        for (int i = 0; i < p.Pixels.Length; i++)
            p.Pixels[i] = new Vector4(bytes[4 * i], bytes[4 * i + 1], bytes[4 * i + 2], 255) / 255f;
        return p;
    }

    /// <summary>Greyscale image of the (0..1) values.</summary>
    public TexturePainter ToGrayscale(bool isColor = false)
    {
        var p = new TexturePainter(Width, Height) { IsColor = isColor, Wrap = Wrap };
        for (int i = 0; i < Data.Length; i++)
        {
            float v = Data[i];
            p.Pixels[i] = new Vector4(v, v, v, 1);
        }
        return p;
    }

    /// <summary>Map values (0..1) through a colour ramp — height → terrain colours, noise → wood.</summary>
    public TexturePainter Colorize(Gradient ramp)
    {
        var p = new TexturePainter(Width, Height) { Wrap = Wrap };
        for (int i = 0; i < Data.Length; i++)
            p.Pixels[i] = ramp.Evaluate(Data[i]);
        return p;
    }

    /// <summary>Upload as a greyscale data texture (masks, roughness, height for displacement).</summary>
    public Texture ToTexture(string name, TextureOptions? options = null) => ToGrayscale().ToTexture(name, options ?? TextureOptions.Data);

    /// <summary>Write a greyscale PNG (values clamped to 0..1).</summary>
    public FloatMap SavePng(string path)
    {
        ToGrayscale().SavePng(path);
        return this;
    }
}

/// <summary>Helpers that combine maps into the packed textures the PBR shaders read.</summary>
public static class TextureMaps
{
    /// <summary>
    /// Pack glTF ORM: R = ambient occlusion, G = roughness, B = metalness (linear data). Any map may
    /// be null and is replaced by its constant. Material roughness/metallic factors MULTIPLY these
    /// values (glTF semantics), so set them to 1 on a material using an ORM map.
    /// </summary>
    public static TexturePainter PackOrm(FloatMap? occlusion, FloatMap? roughness, FloatMap? metalness,
                                         float occlusionConst = 1f, float roughnessConst = 0.8f, float metalnessConst = 0f)
    {
        var any = occlusion ?? roughness ?? metalness ?? throw new ArgumentException("PackOrm: give at least one map.");
        int w = any.Width, h = any.Height;
        var p = new TexturePainter(w, h) { IsColor = false, Wrap = any.Wrap };
        for (int i = 0; i < w * h; i++)
            p.Pixels[i] = new Vector4(occlusion?.Data[i] ?? occlusionConst, roughness?.Data[i] ?? roughnessConst,
                                      metalness?.Data[i] ?? metalnessConst, 1f);
        return p;
    }
}

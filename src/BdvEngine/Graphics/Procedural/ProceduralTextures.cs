using System.Globalization;
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Uploads runtime-generated pixels as named textures. Re-uploading under the same name updates
/// the SAME <see cref="Texture"/> in place, so materials that already reference the name pick up
/// the new pixels — regenerate a texture while tuning without anything going stale.
/// </summary>
public static class ProceduralTextures
{
    private static readonly Dictionary<string, Texture> _owned = new();

    /// <summary>Create or update the texture <paramref name="name"/> from RGBA8 pixels (row 0 = top)
    /// and register it with <see cref="TextureManager"/>. Needs the GL context.</summary>
    public static Texture Upload(string name, int width, int height, ReadOnlySpan<byte> rgba, TextureOptions options)
    {
        if (_owned.TryGetValue(name, out var tex))
        {
            tex.Upload(width, height, rgba, options);
            return tex;
        }
        tex = Texture.Create(name, width, height, rgba, options);
        _owned[name] = tex;
        return tex;
    }

    /// <summary>A texture previously uploaded through this class, or null.</summary>
    public static Texture? Find(string name) => _owned.TryGetValue(name, out var t) ? t : null;

    /// <summary>Forget (and dispose) every texture uploaded here — between levels or tests.</summary>
    public static void Clear()
    {
        foreach (var t in _owned.Values)
            t.Dispose();
        _owned.Clear();
    }
}

/// <summary>
/// Colour helpers for the procedural painters, which work in <see cref="Vector4"/> RGBA 0..1
/// (straight alpha, sRGB-encoded values like a canvas). <c>Rgba.Hex("#8b5a2b")</c>,
/// <c>Rgba.Rgb(0.5f, 0.3f, 0.2f)</c>, <c>Color.Orange.ToVector4()</c>.
/// </summary>
public static class Rgba
{
    /// <summary>Parse <c>#RGB</c>, <c>#RRGGBB</c> or <c>#RRGGBBAA</c> (the <c>#</c> is optional).</summary>
    public static Vector4 Hex(string hex)
    {
        string s = hex.TrimStart('#');
        if (s.Length == 3)
            s = string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]);
        if (s.Length != 6 && s.Length != 8)
            throw new FormatException($"Rgba.Hex: '{hex}' is not #RGB, #RRGGBB or #RRGGBBAA.");
        float B(int i) => int.Parse(s.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
        return new Vector4(B(0), B(2), B(4), s.Length == 8 ? B(6) : 1f);
    }

    /// <summary>Opaque colour from 0..1 components.</summary>
    public static Vector4 Rgb(float r, float g, float b, float a = 1f) => new(r, g, b, a);

    /// <summary>Opaque grey.</summary>
    public static Vector4 Gray(float v, float a = 1f) => new(v, v, v, a);

    /// <summary>From an engine <see cref="Color"/>.</summary>
    public static Vector4 From(Color c) => c.ToVector4();

    /// <summary>Hue (0..1, wraps), saturation, value → RGB.</summary>
    public static Vector4 Hsv(float h, float s, float v, float a = 1f)
    {
        h = (h - MathF.Floor(h)) * 6f;
        int i = (int)h;
        float f = h - i, p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        return i switch
        {
            0 => new Vector4(v, t, p, a),
            1 => new Vector4(q, v, p, a),
            2 => new Vector4(p, v, t, a),
            3 => new Vector4(p, q, v, a),
            4 => new Vector4(t, p, v, a),
            _ => new Vector4(v, p, q, a),
        };
    }

    /// <summary>Scale RGB, keep alpha (darken / brighten).</summary>
    public static Vector4 Shade(Vector4 c, float k) => new(c.X * k, c.Y * k, c.Z * k, c.W);

    /// <summary>Rec.709 luminance.</summary>
    public static float Luminance(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;
}

/// <summary>
/// A colour ramp — stops at positions 0..1, linearly interpolated (canvas
/// <c>createLinearGradient</c> stops, Blender's ColorRamp). Used by the painter's gradient fills and
/// by <see cref="FloatMap.Colorize"/> to turn a height or noise map into colours.
/// </summary>
public sealed class Gradient
{
    private readonly List<(float T, Vector4 C)> _stops = new();

    public Gradient()
    {
    }

    /// <summary>Stops as (position, colour) pairs.</summary>
    public Gradient(params (float t, Vector4 color)[] stops)
    {
        foreach (var s in stops)
            Add(s.t, s.color);
    }

    /// <summary>Evenly spaced stops.</summary>
    public static Gradient Of(params Vector4[] colors)
    {
        var g = new Gradient();
        for (int i = 0; i < colors.Length; i++)
            g.Add(colors.Length == 1 ? 0 : (float)i / (colors.Length - 1), colors[i]);
        return g;
    }

    /// <summary>Add a stop (kept sorted).</summary>
    public Gradient Add(float t, Vector4 color)
    {
        int i = 0;
        while (i < _stops.Count && _stops[i].T <= t)
            i++;
        _stops.Insert(i, (t, color));
        return this;
    }

    /// <summary>Colour at <paramref name="t"/> (clamped to the end stops).</summary>
    public Vector4 Evaluate(float t)
    {
        if (_stops.Count == 0)
            return Vector4.One;
        if (t <= _stops[0].T)
            return _stops[0].C;
        for (int i = 1; i < _stops.Count; i++)
        {
            if (t <= _stops[i].T)
            {
                var (t0, c0) = _stops[i - 1];
                var (t1, c1) = _stops[i];
                float k = t1 > t0 ? (t - t0) / (t1 - t0) : 1f;
                return Vector4.Lerp(c0, c1, k);
            }
        }
        return _stops[^1].C;
    }
}

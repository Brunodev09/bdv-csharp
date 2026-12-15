namespace BdvEngine.Gui;

/// <summary>
/// [malleus-hud] The shared ramp texture the UI shader samples full CSS gradients from (any number of stops, hard stops,
/// px positions, repeating): one 512-texel row per distinct stop list, premultiplied-interpolated as browsers blend
/// gradient colours, so every gradient on screen draws in the same batch through one texture slot. Rows are made on first
/// use (a row upload) and kept; 256 rows, recycled least-recently-used when full.
/// </summary>
public static class UiGradientRamps
{
    public const int Width = 512, Rows = 256;
    private static Texture? _tex;
    private static readonly byte[] _row = new byte[Width * 4];
    private static readonly byte[] _all = new byte[Width * Rows * 4];   // the CPU copy the row updates are taken from
    private sealed class Entry
    {
        public int Row; public int Used;
    }
    // keyed by the stop list itself (a paint's Stops array; tint / opacity are applied in the shader): no key string per draw
    private static readonly Dictionary<(Color C, float At)[], Entry> _rows = new(ReferenceEqualityComparer.Instance);
    private static int _next, _tick;

    public static Texture? Texture => _tex;

    /// <summary>The ramp row (texture v at the row's centre) for a paint with <see cref="Paint.Stops"/>.</summary>
    internal static float RowV(in Paint p)
    {
        var key = p.Stops!;
        _tick++;
        if (_rows.TryGetValue(key, out var e))
        {
            e.Used = _tick;
            return (e.Row + 0.5f) / Rows;
        }
        if (Gfx.Ctx == null)
            return 0.5f / Rows;
        _tex ??= BdvEngine.Texture.Create("ui.gradient.ramps", Width, Rows, _all,
            new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = false }, register: false);
        int row;
        if (_next < Rows)
            row = _next++;
        else
        {
            (Color C, float At)[]? lru = null;
            int best = int.MaxValue;
            foreach (var (k, v) in _rows)
            if (v.Used < best)
            {
                best = v.Used;
                lru = k;
            }
            row = _rows[lru!].Row;
            _rows.Remove(lru!);
        }
        Fill(p);
        Buffer.BlockCopy(_row, 0, _all, row * Width * 4, Width * 4);
        _tex.UpdateFrom(0, row, Width, 1, _all, Width, regenerateMipmaps: false);
        _rows[key] = new Entry { Row = row, Used = _tick };
        return (row + 0.5f) / Rows;
    }

    /// <summary>Texel i of the row = the stop list at u = (i + 0.5) / Width of the first..last span (the shader maps the
    /// gradient position into that span; repeats wrap inside it). Stored premultiplied.</summary>
    private static void Fill(in Paint p)
    {
        var st = p.Stops!;
        float a = st[0].At, b = st[^1].At, span = MathF.Max(b - a, 1e-6f);
        for (int i = 0; i < Width; i++)
        {
            float t = a + span * (i + 0.5f) / Width;
            var c = p.StopAt(t);
            float al = c.A / 255f;
            _row[i * 4] = (byte)(c.R * al + 0.5f);
            _row[i * 4 + 1] = (byte)(c.G * al + 0.5f);
            _row[i * 4 + 2] = (byte)(c.B * al + 0.5f);
            _row[i * 4 + 3] = c.A;
        }
    }

}

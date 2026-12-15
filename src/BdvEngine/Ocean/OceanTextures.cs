// [wyrdmark-ocean] The ocean's painted detail, generated once at load (no asset files): foam lace, coverage blobs, wind
// streaks, scum; caustic web, capillary ripple normals. Tileable, mipmapped, one RGBA8 2D array (one sampler).
namespace BdvEngine;

internal static class OceanTextures
{
    public const int Size = 512;
    private static Texture? _tex;

    /// <summary>Layer 0: R froth (soft blobs pocked with round bubbles), G coverage blobs, B wind streaks, A scum.
    /// Layer 1: R caustic web, G/B ripple normal xz (128 = flat), A value noise.</summary>
    public static Texture Get()
    {
        if (_tex != null)
            return _tex;
        var data0 = new byte[Size * Size * 4];
        var data1 = new byte[Size * Size * 4];
        var v1 = new Voronoi(22, 11);
        var v2 = new Voronoi(48, 12);
        var vc = new Voronoi(9, 21);
        var n1 = new ValueNoise(8, 13);
        var n2 = new ValueNoise(24, 14);
        var n3 = new ValueNoise(6, 15);
        var n4 = new ValueNoise(32, 16);
        var n5 = new ValueNoise(64, 18);
        var st = new ValueNoise(64, 17);
        var nn = new ValueNoise(16, 19);
        // ripple normal: a sum of periodic sine trains (WYRDMARK's normal map recipe)
        var rng = new SeededRng(4242);
        var comps = new List<(int m, int n, float a, float p)>();
        for (int i = 0; i < 48; i++)
        {
            int r = 3 + (int)MathF.Floor(MathF.Pow((float)rng.Next(), 1.6f) * 22);
            float an = (float)rng.Next() * MathF.Tau;
            int m = (int)MathF.Round(MathF.Cos(an) * r), n = (int)MathF.Round(MathF.Sin(an) * r * 0.8f);
            if (m == 0 && n == 0)
                continue;
            comps.Add((m, n, 1f / MathF.Pow(MathF.Sqrt(m * m + n * n), 1.25f), (float)rng.Next() * MathF.Tau));
        }
        var gx = new float[Size * Size];
        var gy = new float[Size * Size];
        var compArr = comps.ToArray();
        Jobs.For(Size, 8, (y0, y1) =>
        {
            float k = MathF.Tau / Size;
            for (int y = y0; y < y1; y++)
                for (int x = 0; x < Size; x++)
                {
                    float fx = x * 256f / Size, fy = y * 256f / Size;   // the 256-texel recipes, at 512 texels
                    var (a1, _) = v1.At(fx, fy);
                    var (a2, _) = v2.At(fx, fy);
                    float blob = n1.At(fx, fy) * 0.45f + n2.At(fx, fy) * 0.35f + n5.At(fx, fy) * 0.2f;
                    float bub = (0.5f + 0.5f * Math.Clamp((a1 - 0.1f) / 0.28f, 0f, 1f)) * (0.7f + 0.3f * Math.Clamp((a2 - 0.08f) / 0.25f, 0f, 1f));
                    float froth = Math.Clamp((blob - 0.18f) * 1.6f, 0f, 1f) * bub;
                    float cover = n1.At(fx, fy) * 0.65f + n2.At(fx, fy) * 0.35f;
                    float streak = Math.Clamp((st.At(fx * 0.125f, fy) - 0.35f) * 2.2f + (n4.At(fx, fy) - 0.5f) * 0.3f, 0f, 1f);
                    float sv = n3.At(fx, fy) * 0.6f + n4.At(fx, fy) * 0.4f;
                    float scum = Math.Clamp((sv - 0.52f) / 0.08f, 0f, 1f);
                    int i = (y * Size + x) * 4;
                    data0[i] = (byte)MathF.Round(froth * 255);
                    data0[i + 1] = (byte)MathF.Round(cover * 255);
                    data0[i + 2] = (byte)MathF.Round(streak * 255);
                    data0[i + 3] = (byte)MathF.Round(scum * 255);
                    var (c1, c2) = vc.At(fx, fy);
                    float e = MathF.Pow(MathF.Max(0f, 1f - (c2 - c1) * 3.2f), 3.5f);
                    data1[i] = (byte)MathF.Round(e * 255);
                    float dx = 0, dy = 0;
                    foreach (var (m, n, a, p) in compArr)
                    {
                        float c = MathF.Cos(k * (m * x + n * y) * (256f / Size) * (Size / 256f) + p) * a;
                        dx += c * m;
                        dy += c * n;
                    }
                    gx[y * Size + x] = dx;
                    gy[y * Size + x] = dy;
                    data1[i + 3] = (byte)MathF.Round(nn.At(fx, fy) * 255);
                }
        });
        float maxG = 1e-6f;
        for (int i = 0; i < gx.Length; i++)
            maxG = MathF.Max(maxG, MathF.Max(MathF.Abs(gx[i]), MathF.Abs(gy[i])));
        for (int i = 0; i < gx.Length; i++)
        {
            data1[i * 4 + 1] = (byte)MathF.Round(128 + 127 * gx[i] / maxG);
            data1[i * 4 + 2] = (byte)MathF.Round(128 + 127 * gy[i] / maxG);
        }
        var t = Texture.CreateArray("__ocean_art", Size, Size, 2, TextureFormat.RGBA, TexelType.UnsignedByte,
            new TextureOptions { Srgb = false, Mipmaps = true, Smooth = true, Wrap = TextureWrap.Repeat, Anisotropy = 4 }, register: false);   // [ocean4] 4 = surface.ts's (8: twice the taps on grazing water)
        t.UpdateLayerBytes(0, 0, 0, Size, Size, data0, regenerateMipmaps: false);
        t.UpdateLayerBytes(1, 0, 0, Size, Size, data1, regenerateMipmaps: true);
        return _tex = t;
    }

    /// <summary>Periodic Voronoi over the 256-texel tile with G×G jittered cells: (F1, F2) in cell units.</summary>
    private sealed class Voronoi
    {
        private readonly int _g; private readonly float[] _p;
        public Voronoi(int g, int seed)
        {
            _g = g;
            _p = new float[g * g * 2];
            var r = new SeededRng(seed);
            for (int i = 0; i < _p.Length; i++)
                _p[i] = (float)r.Next();
        }
        public (float, float) At(float x, float y)
        {
            float fx = x / 256f * _g, fy = y / 256f * _g;
            int cx = (int)MathF.Floor(fx), cy = (int)MathF.Floor(fy);
            float f1 = 9, f2 = 9;
            for (int j = -1; j <= 1; j++)
                for (int i = -1; i <= 1; i++)
                {
                    int gx = cx + i, gy = cy + j;
                    int wx = ((gx % _g) + _g) % _g, wy = ((gy % _g) + _g) % _g;
                    float px = gx + _p[(wy * _g + wx) * 2], py = gy + _p[(wy * _g + wx) * 2 + 1];
                    float d = MathF.Sqrt((px - fx) * (px - fx) + (py - fy) * (py - fy));
                    if (d < f1)
                    {
                        f2 = f1;
                        f1 = d;
                    }
                    else if (d < f2)
                        f2 = d;
                }
            return (f1, f2);
        }
    }

    /// <summary>Periodic value noise on the 256-texel tile (G cells per tile).</summary>
    private sealed class ValueNoise
    {
        private readonly int _g; private readonly float[] _v;
        public ValueNoise(int g, int seed)
        {
            _g = g;
            _v = new float[g * g];
            var r = new SeededRng(seed);
            for (int i = 0; i < _v.Length; i++)
                _v[i] = (float)r.Next();
        }
        private float V(int a, int b) => _v[(((b % _g) + _g) % _g) * _g + (((a % _g) + _g) % _g)];
        public float At(float x, float y)
        {
            float fx = x / 256f * _g, fy = y / 256f * _g;
            int ix = (int)MathF.Floor(fx), iy = (int)MathF.Floor(fy);
            float tx = fx - ix, ty = fy - iy, sx = tx * tx * (3 - 2 * tx), sy = ty * ty * (3 - 2 * ty);
            return (V(ix, iy) * (1 - sx) + V(ix + 1, iy) * sx) * (1 - sy) + (V(ix, iy + 1) * (1 - sx) + V(ix + 1, iy + 1) * sx) * sy;
        }
    }
}

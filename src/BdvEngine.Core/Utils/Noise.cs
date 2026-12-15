using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>
/// Seeded, deterministic noise. One instance = one seed; every method is pure (thread-safe), so
/// procedural textures can generate rows in parallel.
///
/// <para><b>World-space</b> (for geometry, placement): <see cref="Perlin(float, float)"/>,
/// <see cref="Perlin(float, float, float)"/>, <see cref="Simplex(float, float)"/>,
/// <see cref="Simplex(float, float, float)"/> (≈ −1..1); <see cref="Fbm(Vector3, int, float, float)"/>
/// (≈ −1..1), <see cref="Ridged(Vector3, int, float, float)"/> (0..1),
/// <see cref="Worley(Vector3, float)"/>. The original value noise <see cref="Get"/> /
/// <see cref="Fbm(float, float, int)"/> (0..1) is unchanged.</para>
///
/// <para><b>Tileable</b> (for textures): the <c>Tile*</c> methods take u, v in [0,1) and an integer
/// <c>frequency</c> (features per tile); the result wraps seamlessly at u = 0/1 and v = 0/1 for any
/// octave count, because every octave doubles both frequency and period.</para>
/// </summary>
public sealed class Noise
{
    private readonly int[] _perm = new int[512];
    private readonly int _seed;

    public Noise(int seed)
    {
        _seed = seed;
        for (int i = 0; i < 256; i++)
            _perm[i] = i;
        var rng = new SeededRng(seed);
        for (int i = 255; i > 0; i--)
        {
            int j = rng.NextInt(0, i);
            (_perm[i], _perm[j]) = (_perm[j], _perm[i]);
        }
        for (int i = 0; i < 256; i++)
            _perm[256 + i] = _perm[i];
    }

    /// <summary>The seed this instance was built with.</summary>
    public int Seed => _seed;

    private int Hash(int x, int y) => _perm[(_perm[x & 255] + y) & 511];
    private int Hash3(int x, int y, int z) => _perm[(_perm[(_perm[x & 255] + (y & 255)) & 511] + (z & 255)) & 511];
    private static float Lerp(float a, float b, float t) => a + t * (b - a);
    private static float Smooth(float t) => t * t * t * (t * (t * 6 - 15) + 10);

    // ── original value noise (kept identical) ───────────────────────────────────────────────

    /// <summary>2D value noise, 0..1.</summary>
    public float Get(float x, float y)
    {
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float xf = x - xi, yf = y - yi;
        float sx = Smooth(xf), sy = Smooth(yf);
        float a = Hash(xi, yi) / 255f;
        float b = Hash(xi + 1, yi) / 255f;
        float c = Hash(xi, yi + 1) / 255f;
        float d = Hash(xi + 1, yi + 1) / 255f;
        return Lerp(Lerp(a, b, sx), Lerp(c, d, sx), sy);
    }

    /// <summary>Fractal value noise, 0..1.</summary>
    public float Fbm(float x, float y, int octaves = 4)
    {
        float val = 0f, amp = 0.5f, freq = 1f, max = 0f;
        for (int i = 0; i < octaves; i++)
        {
            val += Get(x * freq, y * freq) * amp;
            max += amp;
            amp *= 0.5f;
            freq *= 2f;
        }
        return val / max;
    }

    // ── gradient (Perlin) noise ─────────────────────────────────────────────────────────────

    // 8 unit gradients at 45° steps. With unit gradients 2D Perlin peaks at ±√½, so results are
    // scaled by √2 into ≈ −1..1.
    private static readonly float[] G2X = { 1, 0.70710678f, 0, -0.70710678f, -1, -0.70710678f, 0, 0.70710678f };
    private static readonly float[] G2Y = { 0, 0.70710678f, 1, 0.70710678f, 0, -0.70710678f, -1, -0.70710678f };

    private static float Grad2(int h, float x, float y)
    {
        h &= 7;
        return G2X[h] * x + G2Y[h] * y;
    }

    /// <summary>2D Perlin (gradient) noise, ≈ −1..1, smooth, zero at integer lattice points.</summary>
    public float Perlin(float x, float y) => PerlinCore(x, y, 0, 0);

    /// <summary>2D Perlin noise that repeats every <paramref name="periodX"/> × <paramref name="periodY"/>
    /// units (integers). Prefer <see cref="TilePerlin"/> for textures.</summary>
    public float PerlinPeriodic(float x, float y, int periodX, int periodY) => PerlinCore(x, y, Math.Max(1, periodX), Math.Max(1, periodY));

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private float PerlinCore(float x, float y, int px, int py)
    {
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float xf = x - xi, yf = y - yi;
        int x0 = xi, x1 = xi + 1, y0 = yi, y1 = yi + 1;
        if (px > 0)
        {
            x0 = Wrap(x0, px);
            x1 = Wrap(x1, px);
        }
        if (py > 0)
        {
            y0 = Wrap(y0, py);
            y1 = Wrap(y1, py);
        }
        float u = Smooth(xf), v = Smooth(yf);
        float n00 = Grad2(Hash(x0, y0), xf, yf);
        float n10 = Grad2(Hash(x1, y0), xf - 1, yf);
        float n01 = Grad2(Hash(x0, y1), xf, yf - 1);
        float n11 = Grad2(Hash(x1, y1), xf - 1, yf - 1);
        return Lerp(Lerp(n00, n10, u), Lerp(n01, n11, u), v) * 1.41421356f;
    }

    private static int Wrap(int v, int p)
    {
        int m = v % p;
        return m < 0 ? m + p : m;
    }

    /// <summary>3D Perlin noise (Ken Perlin's improved noise), ≈ −1..1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Perlin(float x, float y, float z)
    {
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y), zi = (int)MathF.Floor(z);
        float xf = x - xi, yf = y - yi, zf = z - zi;
        float u = Smooth(xf), v = Smooth(yf), w = Smooth(zf);
        float n000 = Grad3(Hash3(xi, yi, zi), xf, yf, zf);
        float n100 = Grad3(Hash3(xi + 1, yi, zi), xf - 1, yf, zf);
        float n010 = Grad3(Hash3(xi, yi + 1, zi), xf, yf - 1, zf);
        float n110 = Grad3(Hash3(xi + 1, yi + 1, zi), xf - 1, yf - 1, zf);
        float n001 = Grad3(Hash3(xi, yi, zi + 1), xf, yf, zf - 1);
        float n101 = Grad3(Hash3(xi + 1, yi, zi + 1), xf - 1, yf, zf - 1);
        float n011 = Grad3(Hash3(xi, yi + 1, zi + 1), xf, yf - 1, zf - 1);
        float n111 = Grad3(Hash3(xi + 1, yi + 1, zi + 1), xf - 1, yf - 1, zf - 1);
        return Lerp(Lerp(Lerp(n000, n100, u), Lerp(n010, n110, u), v),
                    Lerp(Lerp(n001, n101, u), Lerp(n011, n111, u), v), w);
    }

    /// <summary>3D Perlin at a point.</summary>
    public float Perlin(Vector3 p) => Perlin(p.X, p.Y, p.Z);

    private static float Grad3(int hash, float x, float y, float z)
    {
        int h = hash & 15;
        float u = h < 8 ? x : y;
        float v = h < 4 ? y : (h == 12 || h == 14 ? x : z);
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    // ── simplex noise (Gustavson) ───────────────────────────────────────────────────────────

    private static readonly int[] Grad3Table =
        { 1, 1, 0, -1, 1, 0, 1, -1, 0, -1, -1, 0, 1, 0, 1, -1, 0, 1, 1, 0, -1, -1, 0, -1, 0, 1, 1, 0, -1, 1, 0, 1, -1, 0, -1, -1 };

    /// <summary>2D simplex noise, ≈ −1..1 — fewer directional artefacts than Perlin, not tileable.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Simplex(float xin, float yin)
    {
        const float F2 = 0.36602540378f, G2 = 0.2113248654f;
        float s = (xin + yin) * F2;
        int i = (int)MathF.Floor(xin + s), j = (int)MathF.Floor(yin + s);
        float t = (i + j) * G2;
        float x0 = xin - (i - t), y0 = yin - (j - t);
        int i1 = x0 > y0 ? 1 : 0, j1 = x0 > y0 ? 0 : 1;
        float x1 = x0 - i1 + G2, y1 = y0 - j1 + G2, x2 = x0 - 1 + 2 * G2, y2 = y0 - 1 + 2 * G2;
        int ii = i & 255, jj = j & 255;
        float n = 0;
        n += Corner2(x0, y0, _perm[ii + _perm[jj]] % 12);
        n += Corner2(x1, y1, _perm[ii + i1 + _perm[jj + j1]] % 12);
        n += Corner2(x2, y2, _perm[ii + 1 + _perm[jj + 1]] % 12);
        return 70f * n;

        static float Corner2(float x, float y, int gi)
        {
            float t = 0.5f - x * x - y * y;
            if (t < 0)
                return 0;
            t *= t;
            return t * t * (Grad3Table[gi * 3] * x + Grad3Table[gi * 3 + 1] * y);
        }
    }

    /// <summary>3D simplex noise, ≈ −1..1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Simplex(float xin, float yin, float zin)
    {
        const float F3 = 1f / 3f, G3 = 1f / 6f;
        float s = (xin + yin + zin) * F3;
        int i = (int)MathF.Floor(xin + s), j = (int)MathF.Floor(yin + s), k = (int)MathF.Floor(zin + s);
        float t = (i + j + k) * G3;
        float x0 = xin - (i - t), y0 = yin - (j - t), z0 = zin - (k - t);
        int i1, j1, k1, i2, j2, k2;
        if (x0 >= y0)
        {
            if (y0 >= z0)
            {
                i1 = 1;
                j1 = 0;
                k1 = 0;
                i2 = 1;
                j2 = 1;
                k2 = 0;
            }
            else if (x0 >= z0)
            {
                i1 = 1;
                j1 = 0;
                k1 = 0;
                i2 = 1;
                j2 = 0;
                k2 = 1;
            }
            else
            {
                i1 = 0;
                j1 = 0;
                k1 = 1;
                i2 = 1;
                j2 = 0;
                k2 = 1;
            }
        }
        else
        {
            if (y0 < z0)
            {
                i1 = 0;
                j1 = 0;
                k1 = 1;
                i2 = 0;
                j2 = 1;
                k2 = 1;
            }
            else if (x0 < z0)
            {
                i1 = 0;
                j1 = 1;
                k1 = 0;
                i2 = 0;
                j2 = 1;
                k2 = 1;
            }
            else
            {
                i1 = 0;
                j1 = 1;
                k1 = 0;
                i2 = 1;
                j2 = 1;
                k2 = 0;
            }
        }
        float x1 = x0 - i1 + G3, y1 = y0 - j1 + G3, z1 = z0 - k1 + G3;
        float x2 = x0 - i2 + 2 * G3, y2 = y0 - j2 + 2 * G3, z2 = z0 - k2 + 2 * G3;
        float x3 = x0 - 1 + 3 * G3, y3 = y0 - 1 + 3 * G3, z3 = z0 - 1 + 3 * G3;
        int ii = i & 255, jj = j & 255, kk = k & 255;
        float n = 0;
        n += Corner3(x0, y0, z0, _perm[ii + _perm[jj + _perm[kk]]] % 12);
        n += Corner3(x1, y1, z1, _perm[ii + i1 + _perm[jj + j1 + _perm[kk + k1]]] % 12);
        n += Corner3(x2, y2, z2, _perm[ii + i2 + _perm[jj + j2 + _perm[kk + k2]]] % 12);
        n += Corner3(x3, y3, z3, _perm[ii + 1 + _perm[jj + 1 + _perm[kk + 1]]] % 12);
        return 32f * n;

        static float Corner3(float x, float y, float z, int gi)
        {
            float t = 0.6f - x * x - y * y - z * z;
            if (t < 0)
                return 0;
            t *= t;
            return t * t * (Grad3Table[gi * 3] * x + Grad3Table[gi * 3 + 1] * y + Grad3Table[gi * 3 + 2] * z);
        }
    }

    // ── fractal 3D (geometry displacement) ──────────────────────────────────────────────────

    /// <summary>Fractal Brownian motion over 3D Perlin, ≈ −1..1 (normalised by the amplitude sum).
    /// The workhorse for rock / terrain / blob displacement.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Fbm(Vector3 p, int octaves = 5, float lacunarity = 2f, float gain = 0.5f)
    {
        float sum = 0, amp = 1, norm = 0;
        for (int o = 0; o < octaves; o++)
        {
            sum += Perlin(p.X + o * 19.1f, p.Y + o * 7.3f, p.Z + o * 3.7f) * amp;
            norm += amp;
            amp *= gain;
            p *= lacunarity;
        }
        return norm > 0 ? sum / norm : 0;
    }

    /// <summary>Ridged multifractal over 3D Perlin, 0..1 — sharp crests (mountain ridges, cracks).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Ridged(Vector3 p, int octaves = 5, float lacunarity = 2f, float gain = 0.5f)
    {
        float sum = 0, amp = 1, norm = 0;
        for (int o = 0; o < octaves; o++)
        {
            float r = 1f - MathF.Abs(Perlin(p.X + o * 19.1f, p.Y + o * 7.3f, p.Z + o * 3.7f));
            sum += r * r * amp;
            norm += amp;
            amp *= gain;
            p *= lacunarity;
        }
        return norm > 0 ? sum / norm : 0;
    }

    /// <summary>3D cellular (Worley) noise: distance to the nearest feature point, in cell units
    /// (≈ 0..1). Lumpy pebbles, scales, bubbles.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Worley(Vector3 p, float jitter = 1f)
    {
        int xi = (int)MathF.Floor(p.X), yi = (int)MathF.Floor(p.Y), zi = (int)MathF.Floor(p.Z);
        float best = float.MaxValue;
        for (int dz = -1; dz <= 1; dz++)
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = xi + dx, cy = yi + dy, cz = zi + dz;
                    uint h = HashU(cx, cy, cz ^ _seed);
                    var fp = new Vector3(cx + 0.5f + (U01(h) - 0.5f) * jitter,
                                         cy + 0.5f + (U01(h * 0x9E3779B1u + 1) - 0.5f) * jitter,
                                         cz + 0.5f + (U01(h * 0x85EBCA77u + 2) - 0.5f) * jitter);
                    best = MathF.Min(best, Vector3.DistanceSquared(fp, p));
                }
        return MathF.Sqrt(best);
    }

    // ── tileable 2D (textures): u, v in [0,1), integer frequency ────────────────────────────

    /// <summary>Tileable value noise, 0..1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float TileValue(float u, float v, int frequency = 8)
    {
        int f = Math.Max(1, frequency);
        float x = u * f, y = v * f;
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float sx = Smooth(x - xi), sy = Smooth(y - yi);
        int x0 = Wrap(xi, f), x1 = Wrap(xi + 1, f), y0 = Wrap(yi, f), y1 = Wrap(yi + 1, f);
        float a = U01(HashU(x0, y0, _seed)), b = U01(HashU(x1, y0, _seed));
        float c = U01(HashU(x0, y1, _seed)), d = U01(HashU(x1, y1, _seed));
        return Lerp(Lerp(a, b, sx), Lerp(c, d, sx), sy);
    }

    /// <summary>Tileable Perlin noise, ≈ −1..1.</summary>
    public float TilePerlin(float u, float v, int frequency = 8)
    {
        int f = Math.Max(1, frequency);
        return PerlinCore(u * f, v * f, f, f);
    }

    /// <summary>Tileable fBm (Perlin octaves), ≈ −1..1. <paramref name="gain"/> is the amplitude
    /// falloff per octave (0.5 = classic, higher = rougher).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float TileFbm(float u, float v, int frequency = 4, int octaves = 5, float gain = 0.5f)
    {
        int f = Math.Max(1, frequency);
        float sum = 0, amp = 1, norm = 0;
        for (int o = 0; o < octaves; o++)
        {
            // integer lattice offsets per octave decorrelate octaves without breaking the period
            sum += PerlinCore(u * f + o * 17, v * f + o * 31, f, f) * amp;
            norm += amp;
            amp *= gain;
            f *= 2;
        }
        return norm > 0 ? sum / norm : 0;
    }

    /// <summary>Tileable ridged multifractal, 0..1 — veins, cracks, marble lines.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float TileRidged(float u, float v, int frequency = 4, int octaves = 5, float gain = 0.5f)
    {
        int f = Math.Max(1, frequency);
        float sum = 0, amp = 1, norm = 0;
        for (int o = 0; o < octaves; o++)
        {
            float r = 1f - MathF.Abs(PerlinCore(u * f + o * 17, v * f + o * 31, f, f));
            sum += r * r * amp;
            norm += amp;
            amp *= gain;
            f *= 2;
        }
        return norm > 0 ? sum / norm : 0;
    }

    /// <summary>Tileable turbulence (sum of |Perlin|), 0..1 — billowy clouds, smoke, dirt.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float TileTurbulence(float u, float v, int frequency = 4, int octaves = 5, float gain = 0.5f)
    {
        int f = Math.Max(1, frequency);
        float sum = 0, amp = 1, norm = 0;
        for (int o = 0; o < octaves; o++)
        {
            sum += MathF.Abs(PerlinCore(u * f + o * 17, v * f + o * 31, f, f)) * amp;
            norm += amp;
            amp *= gain;
            f *= 2;
        }
        return norm > 0 ? MathF.Min(1f, sum / norm * 1.6f) : 0;
    }

    /// <summary>
    /// Tileable Voronoi / cellular noise on a <paramref name="frequency"/>² grid of jittered feature
    /// points. Returns nearest/second distances, the exact distance to the cell BORDER (uniform-width
    /// grout lines — better than F2−F1), a stable random id per cell, and the cell centre in uv.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public VoronoiSample TileVoronoi(float u, float v, int frequency = 8, float jitter = 1f)
    {
        int f = Math.Max(1, frequency);
        float x = u * f, y = v * f;
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float fx = x - xi, fy = y - yi;

        float f1 = float.MaxValue, f2 = float.MaxValue;
        Vector2 mr = default;
        int mcx = 0, mcy = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                var r = new Vector2(dx, dy) + FeatureOffset(xi + dx, yi + dy, f, jitter) - new Vector2(fx, fy);
                float d = r.LengthSquared();
                if (d < f1)
                {
                    f2 = f1;
                    f1 = d;
                    mr = r;
                    mcx = xi + dx;
                    mcy = yi + dy;
                }
                else if (d < f2)
                    f2 = d;
            }
        // Second pass: exact distance to the nearest Voronoi edge (Quilez).
        float edge = float.MaxValue;
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                int cx = mcx + dx, cy = mcy + dy;
                var r = new Vector2(cx - xi, cy - yi) + FeatureOffset(cx, cy, f, jitter) - new Vector2(fx, fy);
                var diff = r - mr;
                float dl = diff.LengthSquared();
                if (dl < 1e-8f)
                    continue;
                edge = MathF.Min(edge, Vector2.Dot(0.5f * (mr + r), diff / MathF.Sqrt(dl)));
            }
        int wx = Wrap(mcx, f), wy = Wrap(mcy, f);
        var center = new Vector2(x + mr.X, y + mr.Y) / f;
        return new VoronoiSample(MathF.Sqrt(f1), MathF.Sqrt(f2), MathF.Max(0, edge),
                                 U01(HashU(wx, wy, _seed ^ 0x5bd1e995)), new Vector2(Frac(center.X), Frac(center.Y)), wx, wy);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Vector2 FeatureOffset(int cx, int cy, int period, float jitter)
    {
        uint h = HashU(Wrap(cx, period), Wrap(cy, period), _seed);
        return new Vector2(0.5f + (U01(h) - 0.5f) * jitter, 0.5f + (U01(h * 0x9E3779B1u + 0x7F4A7C15u) - 0.5f) * jitter);
    }

    /// <summary>Stable random value in [0,1) for an integer cell — per-brick tints, per-plank
    /// lengths, anything that should be random but repeatable.</summary>
    public float Random01(int x, int y = 0, int salt = 0) => U01(HashU(x, y, _seed + salt * 0x3C6EF372));

    private static float Frac(float v) => v - MathF.Floor(v);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static uint HashU(int x, int y, int z)
    {
        uint h = (uint)x * 0x8DA6B343u ^ (uint)y * 0xD8163841u ^ (uint)z * 0xCB1AB31Fu;
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        h *= 0x846CA68Bu;
        h ^= h >> 16;
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static float U01(uint h) => (h & 0xFFFFFF) / 16777216f;
}

/// <summary>Result of <see cref="Noise.TileVoronoi"/>. Distances are in cell units (1 = one cell).</summary>
/// <param name="F1">Distance to the nearest feature point.</param>
/// <param name="F2">Distance to the second-nearest feature point.</param>
/// <param name="Edge">Distance to the nearest cell border (0 on the border) — threshold it for grout.</param>
/// <param name="Id">Stable random value in [0,1) per cell (tint, height, roughness per stone).</param>
/// <param name="Center">The cell's feature point in uv (wrapped into [0,1)).</param>
/// <param name="CellX">Wrapped integer cell x.</param>
/// <param name="CellY">Wrapped integer cell y.</param>
public readonly record struct VoronoiSample(float F1, float F2, float Edge, float Id, Vector2 Center, int CellX, int CellY);

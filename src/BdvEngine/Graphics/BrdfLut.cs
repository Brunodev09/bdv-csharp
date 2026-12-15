using System.Numerics;

namespace BdvEngine;

/// <summary>
/// The split-sum BRDF table of the physical model, integrated by the engine itself the first time a physical material
/// draws (≈ 10 ms on worker threads, once per run). 32 × 32 texels, RGBA32F, u = N·V, v = perceptual roughness:
/// <list type="bullet">
/// <item>R, G: the directional albedo of the GGX specular lobe (Smith height-correlated visibility) split into the
/// F0 scale and the F90 bias (Karis' split sum) — image-based specular, multiple-scattering energy compensation and the
/// diffuse energy left after specular.</item>
/// <item>B: the directional albedo of the Charlie sheen lobe with Neubelt visibility at that sheen roughness — sheen
/// energy conservation (an exact table instead of a curve fit).</item>
/// </list>
/// Sampled bilinearly, clamped. Texture unit <see cref="SurfaceGlsl.UnitBrdfLut"/>.
/// </summary>
public static class BrdfLut
{
    public const int Size = 32;
    private static Texture? _tex;

    /// <summary>The table (computed and uploaded on first use; needs the GPU context).</summary>
    public static Texture Texture => _tex ??= Build();

    /// <summary>The raw table: <see cref="Size"/>² × RGBA floats, row j = roughness (j + ½) / Size, column i = N·V (i + ½) / Size.</summary>
    public static float[] Compute()
    {
        var data = new float[Size * Size * 4];
        Parallel.For(0, Size, j =>
        {
            float r = (j + 0.5f) / Size;           // perceptual roughness
            float a = r * r;                       // GGX alpha
            for (int i = 0; i < Size; i++)
            {
                float nov = (i + 0.5f) / Size;
                var (sa, sb) = IntegrateGgx(nov, a, 512);
                float sheen = IntegrateSheen(nov, r, 1024);
                int o = (j * Size + i) * 4;
                data[o] = sa;
                data[o + 1] = sb;
                data[o + 2] = sheen;
                data[o + 3] = 1f;
            }
        });
        return data;
    }

    private static Texture Build()
    {
        var t = Texture.CreateData("bdv_brdf_lut", Size, Size, Compute(), TextureFormat.RGBA, halfFloat: false,
            new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp }, register: false);
        return t;
    }

    private static Vector2 Hammersley(int i, int n)
    {
        uint b = (uint)i;
        b = (b << 16) | (b >> 16);
        b = ((b & 0x55555555u) << 1) | ((b & 0xAAAAAAAAu) >> 1);
        b = ((b & 0x33333333u) << 2) | ((b & 0xCCCCCCCCu) >> 2);
        b = ((b & 0x0F0F0F0Fu) << 4) | ((b & 0xF0F0F0F0u) >> 4);
        b = ((b & 0x00FF00FFu) << 8) | ((b & 0xFF00FF00u) >> 8);
        return new Vector2((i + 0.5f) / n, b * 2.3283064365386963e-10f);
    }

    /// <summary>Smith GGX height-correlated visibility V = G / (4 N·L N·V).</summary>
    internal static float SmithV(float a, float nov, float nol)
    {
        float a2 = a * a;
        float gv = nol * MathF.Sqrt(nov * nov * (1 - a2) + a2);
        float gl = nov * MathF.Sqrt(nol * nol * (1 - a2) + a2);
        return 0.5f / MathF.Max(gv + gl, 1e-7f);
    }

    /// <summary>∫ (spec BRDF without F) · N·L split into (1 − Fc) and Fc parts, importance-sampling the GGX normal distribution.</summary>
    internal static (float A, float B) IntegrateGgx(float nov, float a, int n)
    {
        var v = new Vector3(MathF.Sqrt(1 - nov * nov), 0, nov);
        double sa = 0, sb = 0;
        for (int k = 0; k < n; k++)
        {
            var xi = Hammersley(k, n);
            float phi = 2 * MathF.PI * xi.X;
            float cosT = MathF.Sqrt((1 - xi.Y) / (1 + (a * a - 1) * xi.Y));
            float sinT = MathF.Sqrt(1 - cosT * cosT);
            var h = new Vector3(sinT * MathF.Cos(phi), sinT * MathF.Sin(phi), cosT);
            float voh = Vector3.Dot(v, h);
            var l = 2 * voh * h - v;
            float nol = l.Z, noh = h.Z;
            if (nol <= 0 || voh <= 0)
                continue;
            // pdf(L) = D · N·H / (4 V·H); f · N·L / pdf = V_vis · 4 · N·L · V·H / N·H (D cancels)
            float g = SmithV(a, nov, nol) * 4 * nol * voh / noh;
            float fc = MathF.Pow(1 - voh, 5);
            sa += (1 - fc) * g;
            sb += fc * g;
        }
        return ((float)(sa / n), (float)(sb / n));
    }

    /// <summary>Directional albedo of the Charlie sheen lobe (Estevez &amp; Kulla) with Neubelt visibility, uniform hemisphere
    /// sampling (the lobe is wide).</summary>
    internal static float IntegrateSheen(float nov, float r, int n)
    {
        var v = new Vector3(MathF.Sqrt(1 - nov * nov), 0, nov);
        float alpha = MathF.Max(r * r, 1e-4f), inv = 1f / alpha;
        double s = 0;
        for (int k = 0; k < n; k++)
        {
            var xi = Hammersley(k, n);
            float phi = 2 * MathF.PI * xi.X;
            float cosT = xi.Y, sinT = MathF.Sqrt(MathF.Max(0, 1 - cosT * cosT));
            var l = new Vector3(sinT * MathF.Cos(phi), sinT * MathF.Sin(phi), cosT);
            float nol = l.Z;
            if (nol <= 0)
                continue;
            var h = Vector3.Normalize(l + v);
            float noh = h.Z;
            float sin2 = MathF.Max(1 - noh * noh, 0.0078125f);
            float d = (2 + inv) * MathF.Pow(sin2, inv * 0.5f) / (2 * MathF.PI);
            float vis = Math.Clamp(1f / (4f * (nol + nov - nol * nov)), 0f, 1f);
            s += d * vis * nol;
        }
        return (float)Math.Clamp(s * 2 * Math.PI / n, 0, 1);
    }
}

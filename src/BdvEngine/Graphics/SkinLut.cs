using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [malleus-faces] Pre-integrated skin subsurface scattering (Penner &amp; Borshukov, "Pre-Integrated Skin Shading", GPU Pro 2)
/// on d'Eon &amp; Luebke's measured six-Gaussian diffusion profile of human skin (GPU Gems 3, ch. 14). The light a point
/// receives is the diffusion profile integrated over a ring of radius r (the local radius of curvature) lit at angle θ:
/// <code>
///   D(θ, r) = ∫ max(cos(θ + x), 0) · R(2r·sin(x/2)) dx  /  ∫ R(2r·sin(x/2)) dx        (x ∈ [−π, π])
/// </code>
/// so a curved, thin region (nose, ears, lips, the edge of a cheek) lets red light wrap past the terminator while a flat
/// one stays Lambertian; blue scatters least. The table is integrated natively the first time it is used (~20 ms on
/// worker threads) and sampled by a surface hook's <see cref="SurfaceHook.Light"/> code instead of N·L.
///
/// <para>Axes: u = N·L × ½ + ½ (θ from π to 0), v = <see cref="CurvatureRef"/> / r, the curvature normalised so v = 1 is a
/// 2 mm radius (a nostril rim) and v → 0 a flat plane. RGBA16F, <see cref="Width"/> × <see cref="Height"/>, bilinear,
/// clamped. Alpha = the luminance wrap (D − max(cos θ, 0) on green), for shadow softening.</para>
///
/// <para>GLSL (<see cref="Glsl"/>, declare with <c>uniform sampler2D u_skinLut;</c> and bind <see cref="Texture"/>):</para>
/// <code>
///   vec3 d = bdvSkinDiffuse(u_skinLut, NoL, curvatureV);     // replaces max(N·L, 0) for skin, per channel
///   vec3 t = bdvSkinTransmit(thicknessMm);                    // the profile's transmittance through a slab (back light)
///   float v = bdvSkinCurvature(Ngeo, worldPos, scale);        // curvature from screen derivatives → v
/// </code>
/// Gate: <c>tools/check_skin_lut.cs</c>.
/// </summary>
public static class SkinLut
{
    public const int Width = 128, Height = 64;
    /// <summary>Radius (m) at which v = 1.</summary>
    public const float CurvatureRef = 0.002f;

    /// <summary>d'Eon &amp; Luebke's skin profile: variance (mm²) and RGB weight of each Gaussian.</summary>
    public static readonly (float V, Vector3 W)[] Profile =
    {
        (0.0064f, new Vector3(0.233f, 0.455f, 0.649f)),
        (0.0484f, new Vector3(0.100f, 0.336f, 0.344f)),
        (0.187f, new Vector3(0.118f, 0.198f, 0.000f)),
        (0.567f, new Vector3(0.113f, 0.007f, 0.007f)),
        (1.99f, new Vector3(0.358f, 0.004f, 0.000f)),
        (7.41f, new Vector3(0.078f, 0.000f, 0.000f)),
    };

    private static Texture? _tex;
    /// <summary>The table (integrated and uploaded on first use; needs the GPU context).</summary>
    public static Texture Texture => _tex ??= Texture.CreateData("bdv_skin_lut", Width, Height, Compute(), TextureFormat.RGBA, halfFloat: true,
        new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp }, register: false);

    /// <summary>Radius (mm) of row v (0..1, texel centres).</summary>
    public static float RadiusMm(float v) => CurvatureRef * 1000f / MathF.Max(v, 1f / (Height * 4f));

    /// <summary>The raw table: rows v (curvature), columns u (N·L), RGBA floats.</summary>
    public static float[] Compute()
    {
        var data = new float[Width * Height * 4];
        const int S = 720;
        Parallel.For(0, Height, j =>
        {
            float v = (j + 0.5f) / Height;
            float r = RadiusMm(v);
            // the profile around the ring: weights per sample angle (normalised per channel)
            Span<Vector3> w = stackalloc Vector3[S];
            var sum = Vector3.Zero;
            for (int k = 0; k < S; k++)
            {
                float x = -MathF.PI + (k + 0.5f) * (2 * MathF.PI / S);
                float d = 2 * r * MathF.Sin(MathF.Abs(x) * 0.5f);
                var rr = Diffusion(d * d);
                w[k] = rr;
                sum += rr;
            }
            for (int i = 0; i < Width; i++)
            {
                float nol = (i + 0.5f) / Width * 2 - 1;
                float th = MathF.Acos(Math.Clamp(nol, -1, 1));
                var acc = Vector3.Zero;
                for (int k = 0; k < S; k++)
                {
                    float x = -MathF.PI + (k + 0.5f) * (2 * MathF.PI / S);
                    float c = MathF.Cos(th + x);
                    if (c > 0)
                        acc += w[k] * c;
                }
                var dd = acc / sum;
                int o = (j * Width + i) * 4;
                data[o] = dd.X;
                data[o + 1] = dd.Y;
                data[o + 2] = dd.Z;
                data[o + 3] = dd.Y - MathF.Max(nol, 0);
            }
        });
        return data;
    }

    /// <summary>R(d²): the profile at squared distance d² (mm²), per channel (2D Gaussians, each normalised).</summary>
    public static Vector3 Diffusion(float d2)
    {
        var o = Vector3.Zero;
        foreach (var (v, wt) in Profile)
            o += wt * (MathF.Exp(-d2 / (2 * v)) / (2 * MathF.PI * v));
        return o;
    }

    /// <summary>Transmittance of the profile through a slab of thickness d (mm): Σ wᵢ·exp(−d² / 2vᵢ) per channel.</summary>
    public static Vector3 Transmit(float dMm)
    {
        var o = Vector3.Zero;
        float d2 = dMm * dMm;
        foreach (var (v, wt) in Profile)
            o += wt * MathF.Exp(-d2 / (2 * v));
        return o;
    }

    /// <summary>GLSL helpers (fragment stage; the light hook calls them).</summary>
    public const string Glsl = @"
// [malleus-faces] pre-integrated skin (BdvEngine SkinLut)
vec3 bdvSkinDiffuse(sampler2D lut, float NoL, float v) { return texture(lut, vec2(clamp(NoL * 0.5 + 0.5, 0.0, 1.0), clamp(v, 0.0, 1.0))).rgb; }
vec3 bdvSkinTransmit(float dMm) {
    float d2 = dMm * dMm;
    return vec3(0.233, 0.455, 0.649) * exp(-d2 / 0.0128) + vec3(0.100, 0.336, 0.344) * exp(-d2 / 0.0968)
         + vec3(0.118, 0.198, 0.0) * exp(-d2 / 0.374) + vec3(0.113, 0.007, 0.007) * exp(-d2 / 1.134)
         + vec3(0.358, 0.004, 0.0) * exp(-d2 / 3.98) + vec3(0.078, 0.0, 0.0) * exp(-d2 / 14.82);
}
// curvature v (2 mm / radius) from the screen derivatives of a smooth normal and its position, times a bias scale
float bdvSkinCurvature(vec3 n, vec3 p, float scale) {
    float dn = length(fwidth(n)), dp = length(fwidth(p));
    return clamp(dn / max(dp, 1e-6) * 0.002 * scale, 0.0, 1.0);
}
";
}

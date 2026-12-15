// [wyrdmark-ocean] The open-ocean wave spectrum: sea state → JONSWAP + directional spreading over three FFT cascades.
// Pure maths (no GPU): the dedicated server, the CPU wave evaluator and the GPU kernels all derive their waves from this.
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] The state of the sea: what the wind does to the water. Plain public fields (the inspector edits them);
/// change them any time — the spectrum follows smoothly (the random phases never change, only amplitudes), so a storm
/// builds instead of popping. <see cref="FromSeaState"/> maps one 0…1 number (calm … sea storm) onto all of them.
/// </summary>
public sealed class OceanSeaState
{
    /// <summary>Wind speed 10 m above the water (m/s): drives the JONSWAP peak, the spectrum level and the spreading.</summary>
    public float WindSpeed = 7f;
    /// <summary>Direction the wind blows TOWARDS, as an angle in the xz plane (radians; 0 = +x, π/2 = +z).</summary>
    public float WindDirection;
    /// <summary>Distance over which the wind has blown (m). Short fetch = young, short, steep seas; long = big rollers.</summary>
    public float Fetch = 120_000f;
    /// <summary>Art direction: force the spectral peak to this wavelength (m); 0 = from wind and fetch.</summary>
    public float PeakWavelength;
    /// <summary>Art direction: scale the whole spectrum to this rms height (m) of the open sea; 0 = physical level.</summary>
    public float RmsHeight;
    /// <summary>Horizontal displacement ("choppy waves", Tessendorf's λ): sharp crests, broad troughs, folding (foam).</summary>
    public float Choppiness = 1f;
    /// <summary>JONSWAP peak enhancement γ (1 = Pierson-Moskowitz, 3.3 = typical wind sea).</summary>
    public float PeakEnhancement = 3.3f;
    /// <summary>Multiplier of the directional spreading exponent: &lt; 1 = confused cross seas, &gt; 1 = orderly wind waves.</summary>
    public float Directionality = 1f;
    /// <summary>Swell (Horvath 2015): 0 = young wind sea, 1 = long-crested swell (the long waves line up).</summary>
    public float Swell = 0.25f;
    /// <summary>Suppress waves shorter than about this (m) (capillary ripples are left to the detail normals).</summary>
    public float ShortWaveCutoff = 0.02f;

    /// <summary>Copy every field from <paramref name="o"/>.</summary>
    public void CopyFrom(OceanSeaState o)
    {
        WindSpeed = o.WindSpeed;
        WindDirection = o.WindDirection;
        Fetch = o.Fetch;
        PeakWavelength = o.PeakWavelength;
        RmsHeight = o.RmsHeight;
        Choppiness = o.Choppiness;
        PeakEnhancement = o.PeakEnhancement;
        Directionality = o.Directionality;
        Swell = o.Swell;
        ShortWaveCutoff = o.ShortWaveCutoff;
    }

    public OceanSeaState Clone()
    {
        var s = new OceanSeaState();
        s.CopyFrom(this);
        return s;
    }

    /// <summary>True when the spectrum's amplitudes would differ (any field changed by more than a hair).</summary>
    public bool SpectrumDiffers(OceanSeaState o, float eps = 1e-4f) =>
        MathF.Abs(WindSpeed - o.WindSpeed) > eps * 10 || MathF.Abs(AngleDelta(WindDirection, o.WindDirection)) > eps || MathF.Abs(Fetch - o.Fetch) > 1f
        || MathF.Abs(PeakWavelength - o.PeakWavelength) > eps * 10 || MathF.Abs(RmsHeight - o.RmsHeight) > eps || MathF.Abs(Choppiness - o.Choppiness) > eps
        || MathF.Abs(PeakEnhancement - o.PeakEnhancement) > eps || MathF.Abs(Directionality - o.Directionality) > eps || MathF.Abs(Swell - o.Swell) > eps
        || MathF.Abs(ShortWaveCutoff - o.ShortWaveCutoff) > eps * 0.1f;

    internal static float AngleDelta(float a, float b)
    {
        float d = a - b;
        return MathF.Atan2(MathF.Sin(d), MathF.Cos(d));
    }

    /// <summary>Move every field a fraction <paramref name="t"/> towards <paramref name="target"/> (the wind direction the short
    /// way round): weather transitions.</summary>
    public void Approach(OceanSeaState target, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        WindSpeed += (target.WindSpeed - WindSpeed) * t;
        WindDirection += AngleDelta(target.WindDirection, WindDirection) * t;
        Fetch += (target.Fetch - Fetch) * t;
        PeakWavelength += (target.PeakWavelength - PeakWavelength) * t;
        RmsHeight += (target.RmsHeight - RmsHeight) * t;
        Choppiness += (target.Choppiness - Choppiness) * t;
        PeakEnhancement += (target.PeakEnhancement - PeakEnhancement) * t;
        Directionality += (target.Directionality - Directionality) * t;
        Swell += (target.Swell - Swell) * t;
        ShortWaveCutoff += (target.ShortWaveCutoff - ShortWaveCutoff) * t;
    }

    /// <summary>One number for the whole sea (WYRDMARK's <c>SEA.S</c>): 0.1 calm (rms ≈ 0.1 m chop), 0.3 rain (0.4 m),
    /// 0.75 storm (1.7 m, 50–70 m rollers, whitecaps), 1 sea storm (2.7 m, crests 6–8 m).</summary>
    public static OceanSeaState FromSeaState(float s, float windDirection = 0f) => FromSeaState(s, windDirection, new OceanSeaState());

    /// <summary>[wyrdmark-perf-render] <see cref="FromSeaState(float, float)"/> written into <paramref name="into"/> (per-frame callers:
    /// no allocation). Returns it.</summary>
    public static OceanSeaState FromSeaState(float s, float windDirection, OceanSeaState into)
    {
        s = Math.Clamp(s, 0f, 1.1f);
        into.WindSpeed = 3f + 21f * s;
        into.WindDirection = windDirection;
        into.Fetch = 30_000f + 170_000f * s;
        into.PeakWavelength = 7f + 72f * MathF.Pow(s, 0.9f);
        into.RmsHeight = 0.06f + 2.6f * MathF.Pow(s, 1.7f);
        into.Choppiness = 0.8f + 0.45f * s;
        into.PeakEnhancement = 3.3f;
        into.Directionality = 1.15f - 0.35f * s;
        into.Swell = 0.35f - 0.2f * s;
        into.ShortWaveCutoff = 0.015f;
        return into;
    }
}

/// <summary>
/// [wyrdmark-ocean] The ocean's spectral model: three periodic FFT cascades (tiles of <see cref="Sizes"/> metres, non-integer
/// ratios so their repeats never line up), each owning one band of wavenumbers, JONSWAP energy with cos-2s spreading
/// (Mitsuyasu + Horvath's swell), choppy displacement. Everything that must agree between the GPU surface and the CPU
/// queries lives here: the per-mode random numbers (seeded, platform independent), the time-quantised angular frequencies
/// (the sea repeats every <see cref="RepeatPeriod"/> s, so GPU phases stay small floats) and <see cref="H0"/>.
/// </summary>
public sealed class OceanSpectrum
{
    public const double G = 9.81;
    /// <summary>Cascade grid resolution on the GPU.</summary>
    public const int N = 256;
    public const int CascadeCount = 3;
    /// <summary>Tile size of each cascade (m).</summary>
    public static readonly float[] Sizes = { 487f, 113f, 27f };
    /// <summary>Lower wavenumber limit of each cascade's band (rad/m); the upper limit is the next cascade's lower one (the last:
    /// its grid's Nyquist). Low wavenumbers go to the coarser cascade, where they are finely sampled.</summary>
    /// <para>Every edge lies half-way between lattice radii (5.5 Δk of the finer grid; the last: N/2 − ½ Δk), so no mode sits on an
    /// edge and float (GPU) and double (CPU) comparisons always pick the same modes.</para>
    public static readonly float[] KMin = { 0f, 5.5f * MathF.Tau / 113f, 5.5f * MathF.Tau / 27f };
    public static float KMax(int c) => c + 1 < CascadeCount ? KMin[c + 1] : MathF.PI * (N - 1) / Sizes[c];
    /// <summary>Upper wavenumber of the modes a CPU grid of <paramref name="m"/>² keeps in cascade <paramref name="c"/> at
    /// <paramref name="band"/> of its Nyquist (half-way between lattice radii, like every band edge).</summary>
    public static double CpuKMax(int c, int m, float band) => Math.Min(KMax(c), (band * m / 2 - 0.5) * 2 * Math.PI / Sizes[c]);
    /// <summary>The waves repeat after this many seconds (angular frequencies are multiples of 2π / RepeatPeriod).</summary>
    public const double RepeatPeriod = 1024.0;

    public readonly int Seed;
    // per mode, GPU resolution, standard FFT order: Gaussian pair + frequency index m (ω = 2π m / RepeatPeriod)
    private readonly float[] _xi;      // [c][iz][ix] × 2
    private readonly int[] _m;         // [c][iz][ix]

    public OceanSpectrum(int seed = 1337)
    {
        Seed = seed;
        int per = N * N;
        _xi = new float[CascadeCount * per * 2];
        _m = new int[CascadeCount * per];
        for (int c = 0; c < CascadeCount; c++)
            for (int iz = 0; iz < N; iz++)
                for (int ix = 0; ix < N; ix++)
                {
                    int i = c * per + iz * N + ix;
                    // Box-Muller from a counter-based hash (SplitMix64): the same numbers on every platform and thread
                    ulong h = Mix((ulong)(uint)seed * 0x9E3779B97F4A7C15UL ^ ((ulong)i * 0xD1B54A32D192ED03UL));
                    double u1 = ((h >> 11) + 0.5) * (1.0 / 9007199254740992.0);
                    ulong h2 = Mix(h ^ 0x94D049BB133111EBUL);
                    double u2 = (h2 >> 11) * (1.0 / 9007199254740992.0);
                    double r = Math.Sqrt(-2.0 * Math.Log(u1));
                    _xi[i * 2] = (float)(r * Math.Cos(2 * Math.PI * u2));
                    _xi[i * 2 + 1] = (float)(r * Math.Sin(2 * Math.PI * u2));
                    double k = KLength(c, ix, iz);
                    _m[i] = k <= 0 ? 0 : (int)Math.Round(Math.Sqrt(G * k) * RepeatPeriod / (2 * Math.PI));
                }
    }

    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Signed wave index of grid index <paramref name="i"/> (standard FFT order).</summary>
    public static int Signed(int i, int n = N) => i < n / 2 ? i : i - n;
    public static double KLength(int c, int ix, int iz)
    {
        double dk = 2 * Math.PI / Sizes[c];
        double kx = Signed(ix) * dk, kz = Signed(iz) * dk;
        return Math.Sqrt(kx * kx + kz * kz);
    }

    /// <summary>The Gaussian pair of mode (c, ix, iz) (GPU grid indices).</summary>
    public Vector2 Xi(int c, int ix, int iz)
    {
        int i = (c * N * N + iz * N + ix) * 2;
        return new Vector2(_xi[i], _xi[i + 1]);
    }
    /// <summary>Frequency index: ω = 2π m / <see cref="RepeatPeriod"/>.</summary>
    public int M(int c, int ix, int iz) => _m[c * N * N + iz * N + ix];
    /// <summary>The raw per-mode table for GPU upload: RGBA32F texels (ξr, ξi, m, 0), [cascade][z][x].</summary>
    public float[] ModeTable()
    {
        var t = new float[CascadeCount * N * N * 4];
        for (int i = 0; i < CascadeCount * N * N; i++)
        {
            t[i * 4] = _xi[i * 2];
            t[i * 4 + 1] = _xi[i * 2 + 1];
            t[i * 4 + 2] = _m[i];
        }
        return t;
    }

    /// <summary>Spectrum parameters derived from a sea state (what the GPU kernel receives as uniforms).</summary>
    public struct Params
    {
        public double Alpha, OmegaP, Gamma, U, WindCos, WindSin, Cutoff2, Chop, Directionality, Swell, AmpScale;
    }

    public static Params Derive(OceanSeaState s)
    {
        double U = Math.Max(0.5, s.WindSpeed), F = Math.Max(1000.0, s.Fetch);
        double chi = G * F / (U * U);
        double alpha = 0.076 * Math.Pow(chi, -0.22);
        double wp = 22.0 * Math.Pow(G * G / (U * F), 1.0 / 3.0);
        wp = Math.Max(wp, 0.855 * G / U);                         // never older than a fully developed sea
        if (s.PeakWavelength > 0)
            wp = Math.Sqrt(G * 2 * Math.PI / s.PeakWavelength);
        var p = new Params
        {
            Alpha = alpha,
            OmegaP = wp,
            Gamma = Math.Max(1.0, s.PeakEnhancement),
            U = U,
            WindCos = Math.Cos(s.WindDirection),
            WindSin = Math.Sin(s.WindDirection),
            Cutoff2 = (double)s.ShortWaveCutoff * s.ShortWaveCutoff,
            Chop = s.Choppiness,
            Directionality = Math.Max(0.05, s.Directionality),
            Swell = Math.Clamp(s.Swell, 0, 1),
            AmpScale = 1,
        };
        if (s.RmsHeight > 0)
        {
            double v = BandVariance(p);
            p.AmpScale = v > 1e-12 ? s.RmsHeight / Math.Sqrt(v) : 0;
        }
        return p;
    }

    /// <summary>JONSWAP frequency spectrum S(ω) (m²·s), before the amplitude scale.</summary>
    public static double Jonswap(in Params p, double w)
    {
        if (w <= 1e-6)
            return 0;
        double wp = p.OmegaP, sig = w <= wp ? 0.07 : 0.09;
        double r = Math.Exp(-(w - wp) * (w - wp) / (2 * sig * sig * wp * wp));
        double x = wp / w, x2 = x * x;
        return p.Alpha * G * G / (w * w * w * w * w) * Math.Exp(-1.25 * x2 * x2) * Math.Pow(p.Gamma, r);
    }

    /// <summary>Spreading exponent s(ω) of cos^2s(θ/2) (Mitsuyasu, + Horvath's swell term).</summary>
    public static double SpreadS(in Params p, double w)
    {
        double wp = p.OmegaP, q = w / wp;
        double s = q <= 1 ? 6.97 * Math.Pow(q, 4.06) : 9.77 * Math.Pow(q, -2.33 - 1.45 * (p.U * wp / G - 1.17));
        s = s * p.Directionality + 16 * Math.Tanh(wp / Math.Max(w, 1e-4)) * p.Swell * p.Swell;
        return Math.Clamp(s, 0.05, 60);
    }

    /// <summary>ln Γ(x) for x &gt; 0 (shifted Stirling series; the GPU kernel uses the same form).</summary>
    public static double LnGamma(double x)
    {
        double acc = 0;
        while (x < 7)
        {
            acc -= Math.Log(x);
            x += 1;
        }
        double x2 = 1 / (x * x);
        return acc + (x - 0.5) * Math.Log(x) - x + 0.91893853320467274 + (1.0 / 12 - (1.0 / 360 - x2 / 1260) * x2) / x;
    }

    /// <summary>Normalisation of |cos(θ/2)|^(2s) over θ ∈ [−π, π].</summary>
    public static double SpreadNorm(double s) => Math.Exp(2 * LnGamma(s + 1) - LnGamma(2 * s + 1) + (2 * s - 1) * Math.Log(2) - Math.Log(Math.PI));

    /// <summary>Wavenumber spectrum density S(kx, kz) (m⁴) after the amplitude scale is NOT applied (see <see cref="H0"/>).</summary>
    public static double Density(in Params p, double kx, double kz)
    {
        double k = Math.Sqrt(kx * kx + kz * kz);
        if (k < 1e-6)
            return 0;
        double w = Math.Sqrt(G * k);
        double dwdk = G / (2 * w);
        double cosT = (kx * p.WindCos + kz * p.WindSin) / k;
        double s = SpreadS(p, w);
        double c2 = Math.Max(0, 0.5 * (1 + cosT));                   // cos²(θ/2)
        double D = SpreadNorm(s) * Math.Pow(c2, s);
        return Jonswap(p, w) * D * dwdk / k * Math.Exp(-k * k * p.Cutoff2);
    }

    /// <summary>Total height variance of the bands (∫ S(ω) dω over all cascades' wavenumbers, short-wave cutoff included), m².</summary>
    public static double BandVariance(in Params p)
    {
        double k0 = 2 * Math.PI / Sizes[0], k1 = KMax(CascadeCount - 1);
        const int n = 768;
        double lk0 = Math.Log(k0), lk1 = Math.Log(k1), v = 0;
        for (int i = 0; i < n; i++)
        {
            double lk = lk0 + (lk1 - lk0) * (i + 0.5) / n, k = Math.Exp(lk), dk = k * (lk1 - lk0) / n;
            double w = Math.Sqrt(G * k), dwdk = G / (2 * w);
            v += Jonswap(p, w) * dwdk * dk * Math.Exp(-k * k * p.Cutoff2);
        }
        return v;
    }

    /// <summary>Amplitude h0(k) of mode (c, ix, iz) (GPU grid indices): ξ·√(S Δk²)/2 inside the cascade's band, else 0.</summary>
    public Complex H0(in Params p, int c, int ix, int iz)
    {
        double dk = 2 * Math.PI / Sizes[c];
        double kx = Signed(ix) * dk, kz = Signed(iz) * dk;
        double k = Math.Sqrt(kx * kx + kz * kz);
        if (k < KMin[c] || k >= KMax(c) || k <= 0)
            return Complex.Zero;
        double a = Math.Sqrt(Math.Max(0, Density(p, kx, kz))) * dk * 0.5 * p.AmpScale;
        var xi = Xi(c, ix, iz);
        return new Complex(xi.X * a, xi.Y * a);
    }

    /// <summary>Entries of the radial table (<see cref="BuildRadialTable"/>), log-spaced from 2π / Sizes[0] to KMax(last).</summary>
    public const int RadialCount = 2048;
    public static double RadialK0 => 2 * Math.PI / Sizes[0];
    public static double RadialK1 => KMax(CascadeCount - 1) * 1.001;

    /// <summary>The direction-independent part of the spectrum, tabulated over log k (what both the CPU and the GPU kernel
    /// interpolate, so they agree to float rounding): <paramref name="amp"/> = √(S(ω)·dω/dk / k · e^{−k²l²} · Q(s)) · AmpScale / 2
    /// (× Δk of the cascade = the mode amplitude at cos²(θ/2) = 1), <paramref name="spread"/> = s(ω).</summary>
    public static void BuildRadialTable(in Params p, Span<float> amp, Span<float> spread)
    {
        double l0 = Math.Log(RadialK0), l1 = Math.Log(RadialK1);
        for (int i = 0; i < RadialCount; i++)
        {
            double k = Math.Exp(l0 + (l1 - l0) * i / (RadialCount - 1));
            double w = Math.Sqrt(G * k), dwdk = G / (2 * w);
            double s = SpreadS(p, w);
            double d = Jonswap(p, w) * dwdk / k * Math.Exp(-k * k * p.Cutoff2) * SpreadNorm(s);
            amp[i] = (float)(Math.Sqrt(Math.Max(0, d)) * 0.5 * p.AmpScale);
            spread[i] = (float)s;
        }
    }

    /// <summary>Linear interpolation of the radial table at wavenumber <paramref name="k"/> (the shader does the same).</summary>
    public static void Radial(ReadOnlySpan<float> amp, ReadOnlySpan<float> spread, double k, out double a, out double s)
    {
        double l0 = Math.Log(RadialK0), l1 = Math.Log(RadialK1);
        double u = (Math.Log(k) - l0) / (l1 - l0) * (RadialCount - 1);
        if (u <= 0)
        {
            a = amp[0];
            s = spread[0];
            return;
        }
        if (u >= RadialCount - 1)
        {
            a = amp[RadialCount - 1];
            s = spread[RadialCount - 1];
            return;
        }
        int i = (int)u;
        double f = u - i;
        a = amp[i] + (amp[i + 1] - amp[i]) * f;
        s = spread[i] + (spread[i + 1] - spread[i]) * f;
    }

    /// <summary>Slope variance (σ² of ∂h/∂x + ∂h/∂z) of the waves in the octave of wavenumbers [k, 2k): the GPU's far-field
    /// roughness for detail the textures can't resolve. Returned per octave from <paramref name="k0"/> upwards.</summary>
    public static void SlopeVarianceOctaves(in Params p, double k0, Span<float> perOctave)
    {
        for (int o = 0; o < perOctave.Length; o++)
        {
            double a = k0 * Math.Pow(2, o), b = a * 2, v = 0;
            const int n = 24;
            for (int i = 0; i < n; i++)
            {
                double k = a * Math.Pow(b / a, (i + 0.5) / n), dk = k * Math.Log(b / a) / n;
                double w = Math.Sqrt(G * k), dwdk = G / (2 * w);
                v += Jonswap(p, w) * dwdk * dk * k * k * Math.Exp(-k * k * p.Cutoff2);
            }
            perOctave[o] = (float)(v * p.AmpScale * p.AmpScale);
        }
    }
}

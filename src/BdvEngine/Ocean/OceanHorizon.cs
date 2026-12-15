// [ocean4] Terrain occlusion of the sea: the land's horizon around the camera, from the ground the shore / land maps know, so
// sea patches hidden behind hills (a river in the next valley) are not drawn — and with none left, the frame does no ocean
// GPU work at all (no FFT pass).
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [ocean4] The horizon of the land around a camera: for each azimuth ray, the steepest elevation (tangent) of the ground seen
/// so far at increasing distances. Ground heights come from the ocean's own maps (<see cref="OceanShoreMap"/>: ground = sea
/// level − depth), read conservatively (the lowest of the texels around a point; the land map's cells already hold the deepest
/// water of their samples), and each azimuth bin keeps the LOWEST horizon of the rays inside it — so a patch is called hidden
/// only when the land in front of it rises above every point of its water from every direction it spans. Rebuilt when the
/// camera moves more than a metre or a map changes (job workers; a few hundred µs).
/// </summary>
internal sealed class OceanHorizon
{
    public const int Bins = 720, RaysPerBin = 3;
    private const float R0 = 3f, Growth = 1.05f, RMax = 16000f;
    private static readonly float[] Radii = BuildRadii();
    private static float[] BuildRadii()
    {
        var l = new List<float>();
        for (float r = R0; r < RMax; r *= Growth)
            l.Add(r);
        return l.ToArray();
    }
    /// <summary>[bin * K + k] = the steepest ground tangent (h − eye) / r up to Radii[k] along the bin's lowest ray.</summary>
    private readonly float[] _h = new float[Bins * Radii.Length];
    private Vector3 _eye = new(float.NaN);
    private int _vNear = -1, _vFar = -1;
    private OceanShoreMap? _near, _far;
    public bool Valid
    {
        get; private set;
    }
    public double BuildMs
    {
        get; private set;
    }

    private float _sea;
    private Action<int, int>? _buildBins;   // (cached: no per-frame closure / delegate — a lambda capturing Update's parameters
                                            // allocated its closure on every call, early return or not)

    /// <summary>Rebuild for <paramref name="eye"/> when needed (moved &gt; 1 m, or a map changed).</summary>
    public void Update(Vector3 eye, OceanShoreMap? near, OceanShoreMap? far, float seaLevel)
    {
        if (near == null && far == null)
        {
            Valid = false;
            return;
        }
        if (Valid && near == _near && far == _far && (near?.Version ?? 0) == _vNear && (far?.Version ?? 0) == _vFar && MathF.Abs(seaLevel - _sea) < 0.1f && Vector3.DistanceSquared(eye, _eye) < 1f)
            return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _near = near;
        _far = far;
        _vNear = near?.Version ?? 0;
        _vFar = far?.Version ?? 0;
        _eye = eye;
        _sea = seaLevel;
        Jobs.For(Bins, 16, _buildBins ??= BuildBins);
        Valid = true;
        BuildMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private void BuildBins(int b0, int b1)
    {
        int K = Radii.Length;
        Vector3 eye = _eye;
        float sea = _sea;
        Span<float> ray = stackalloc float[K];
        for (int b = b0; b < b1; b++)
        {
            var hb = _h.AsSpan(b * K, K);
            hb.Fill(float.MaxValue);
            for (int q = 0; q < RaysPerBin; q++)
            {
                float a = (b + (q + 0.5f) / RaysPerBin) * MathF.Tau / Bins;
                float dx = MathF.Cos(a), dz = MathF.Sin(a), best = float.MinValue;
                for (int k = 0; k < K; k++)
                {
                    float r = Radii[k];
                    if (Ground(eye.X + dx * r, eye.Z + dz * r, sea, out float g))
                        best = MathF.Max(best, (g - eye.Y) / r);
                    ray[k] = best;
                }
                for (int k = 0; k < K; k++)
                    hb[k] = MathF.Min(hb[k], ray[k]);   // the bin's lowest horizon
            }
        }
    }

    /// <summary>The lowest ground the maps know around (x, z); false where neither map reaches.</summary>
    private bool Ground(float x, float z, float sea, out float g)
    {
        if (_near is { } m && Lowest(m, x, z, out g))
        {
            g = sea - g;
            return true;
        }
        if (_far is { } f && Lowest(f, x, z, out g))
        {
            g = sea - g;
            return true;
        }
        g = 0;
        return false;
    }

    private static bool Lowest(OceanShoreMap m, float x, float z, out float deepest)
    {
        float u = (x - m.Origin.X) / m.CellSize, v = (z - m.Origin.Y) / m.CellSize;
        deepest = 0;
        if (u < 0 || v < 0 || u > m.Width - 1 || v > m.Height - 1)
            return false;
        int i = Math.Min((int)u, m.Width - 2), j = Math.Min((int)v, m.Height - 2), o = j * m.Width + i;
        deepest = MathF.Max(MathF.Max(m.Depth[o], m.Depth[o + 1]), MathF.Max(m.Depth[o + m.Width], m.Depth[o + m.Width + 1]));
        return true;
    }

    /// <summary>The square's water (up to <paramref name="waterTop"/>) is hidden behind the land from every direction it spans.</summary>
    public bool Hidden(float x0, float z0, float x1, float z1, float waterTop)
    {
        if (!Valid || _eye.Y <= waterTop + 0.5f)
            return false;   // (at or below the water: never hidden)
        float ex = _eye.X, ez = _eye.Z;
        if (ex >= x0 && ex <= x1 && ez >= z0 && ez <= z1)
            return false;
        float nx = Math.Clamp(ex, x0, x1) - ex, nz = Math.Clamp(ez, z0, z1) - ez;
        float rNear = MathF.Sqrt(nx * nx + nz * nz);
        float fx = MathF.Max(MathF.Abs(x0 - ex), MathF.Abs(x1 - ex)), fz = MathF.Max(MathF.Abs(z0 - ez), MathF.Abs(z1 - ez));
        float rFar = MathF.Sqrt(fx * fx + fz * fz);
        float waterTan = (waterTop - _eye.Y) / rFar;   // the highest any of its water can appear (camera above it: the farthest)
        // the land strictly in front of the square: the largest sampled radius below rNear
        int K = Radii.Length, k = -1;
        for (int i = 0; i < K && Radii[i] < rNear; i++)
            k = i;
        if (k < 0)
            return false;
        // the azimuths the square spans (its corners; the camera is outside it, so the span is < 180°)
        Span<float> ang = stackalloc float[4] { MathF.Atan2(z0 - ez, x0 - ex), MathF.Atan2(z0 - ez, x1 - ex), MathF.Atan2(z1 - ez, x0 - ex), MathF.Atan2(z1 - ez, x1 - ex) };
        float a0 = ang[0], lo = 0, hi = 0;
        for (int i = 1; i < 4; i++)
        {
            float d = MathF.IEEERemainder(ang[i] - a0, MathF.Tau);
            lo = MathF.Min(lo, d);
            hi = MathF.Max(hi, d);
        }
        int b0 = (int)MathF.Floor((a0 + lo) / MathF.Tau * Bins), b1 = (int)MathF.Floor((a0 + hi) / MathF.Tau * Bins);
        for (int b = b0; b <= b1; b++)
        {
            int bb = ((b % Bins) + Bins) % Bins;
            if (_h[bb * K + k] < waterTan)
                return false;   // land lower than the water's top along this azimuth: visible
        }
        return true;
    }
}

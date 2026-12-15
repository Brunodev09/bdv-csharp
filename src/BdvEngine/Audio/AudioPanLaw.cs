using System.Numerics;

namespace BdvEngine;

/// <summary>How a mono sound is spread over the two output channels. See
/// <see cref="AudioManager.PanLaw"/>.</summary>
public enum AudioPanLaw
{
    /// <summary>OpenAL Soft's own (the default, unchanged): a centred mono sound plays at 0.596 per
    /// channel, a flat pan is a position on a unit arc, stereo clips are spread to ±30°.</summary>
    OpenAL,
    /// <summary>WebAudio's mixing rules: equal-power panning (<c>StereoPannerNode</c>, and
    /// <c>PannerNode</c> with <c>panningModel 'equalpower'</c> for positioned sounds: cos/sin, 0.707
    /// per channel at centre), an unpanned mono sound up-mixed at unity on both channels, stereo clips
    /// straight to left/right. Per-channel levels then match a TS prototype exactly.</summary>
    WebAudio,
}

/// <summary>
/// OpenAL Soft's stereo panning, measured and modelled (alu.cpp, "basic" stereo output — the
/// default, pair-wise mode): the source azimuth is scaled ×1.5 in front (±60° → ±90°, clamped) and
/// decoded through the first-order stereo decoder {W 0.5, Y ±0.2887, X 0.0552} (N3D):
/// L = 0.5 − 0.5·sin a + c·cos a, R = 0.5 + 0.5·sin a + c·cos a, c = 0.0552·√3. The loopback device
/// matches this to 1e-4. <see cref="Solve"/> inverts it: for WebAudio target gains it returns the
/// OpenAL azimuth with the same L/R ratio and the gain that restores the absolute level.
/// </summary>
internal static class PanLawMath
{
    private const double C = 0.0552305643 * 1.7320508075688772;

    /// <summary>Gains for a source at azimuth <paramref name="az"/> (radians, + = right, 0 = ahead).</summary>
    public static (double L, double R) OpenAl(double az)
    {
        double a = Math.Abs(az) < Math.PI / 2 ? Math.CopySign(Math.Min(Math.Abs(az) * 1.5, Math.PI / 2), az) : az;
        double s = Math.Sin(a), c = Math.Cos(a);
        return (0.5 - 0.5 * s + C * c, 0.5 + 0.5 * s + C * c);
    }

    /// <summary>WebAudio equal-power gains for a pan in −1..1 (StereoPanner, mono input).</summary>
    public static (double L, double R) EqualPower(double pan)
    {
        double x = (Math.Clamp(pan, -1, 1) + 1) * 0.5;
        return (Math.Cos(x * Math.PI / 2), Math.Sin(x * Math.PI / 2));
    }

    /// <summary>The OpenAL source azimuth (front half, radians) and gain multiplier that reproduce the
    /// target channel gains (<paramref name="l"/>, <paramref name="r"/>).</summary>
    public static (double Azimuth, double Gain) Solve(double l, double r)
    {
        double sum = l + r;
        if (sum <= 1e-12)
            return (0, 0);
        double q = (r - l) / sum;   // OpenAL: q = sin a' / (1 + 2c cos a'), monotonic on [-π/2, π/2]
        double lo = -Math.PI / 2, hi = Math.PI / 2;
        for (int i = 0; i < 48; i++)
        {
            double m = 0.5 * (lo + hi);
            double f = Math.Sin(m) / (1 + 2 * C * Math.Cos(m));
            if (f < q)
                lo = m;
            else
                hi = m;
        }
        double scaled = 0.5 * (lo + hi);
        double az = Math.Abs(scaled) >= Math.PI / 2 - 1e-9 ? Math.CopySign(Math.PI / 3, scaled) : scaled / 1.5;
        var (al, ar) = OpenAl(az);
        double gain = ar >= al ? r / ar : l / al;
        return (az, gain);
    }

    /// <summary>Unit position (listener frame: +x right, −z ahead) for an azimuth.</summary>
    public static Vector3 Direction(double az) => new((float)Math.Sin(az), 0f, -(float)Math.Cos(az));

    /// <summary>WebAudio PannerNode azimuth (degrees, + = right) of a source relative to the listener,
    /// per the spec's "azimuth and elevation" algorithm.</summary>
    public static double WebAudioAzimuth(Vector3 source, in AudioListenerState lis)
    {
        var sl = source - lis.Position;
        if (sl.LengthSquared() < 1e-12f)
            return 0;
        sl = Vector3.Normalize(sl);
        var fwd = Vector3.Normalize(lis.Forward);
        var right = Vector3.Cross(fwd, lis.Up);
        if (right.LengthSquared() < 1e-12f)
            return 0;
        right = Vector3.Normalize(right);
        var up = Vector3.Cross(right, fwd);
        float upProjection = Vector3.Dot(sl, up);
        var projected = sl - upProjection * up;
        if (projected.LengthSquared() < 1e-12f)
            return 0;
        projected = Vector3.Normalize(projected);
        double azimuth = 180 * Math.Acos(Math.Clamp(Vector3.Dot(projected, right), -1f, 1f)) / Math.PI;
        if (Vector3.Dot(projected, fwd) < 0)
            azimuth = 360 - azimuth;
        azimuth = azimuth >= 0 && azimuth <= 270 ? 90 - azimuth : 450 - azimuth;
        return azimuth;
    }

    /// <summary>WebAudio equal-power PannerNode gains for an azimuth in degrees (mono input).</summary>
    public static (double L, double R) EqualPowerAzimuth(double azimuthDeg)
    {
        double a = Math.Clamp(azimuthDeg, -180, 180);
        if (a < -90)
            a = -180 - a;
        else if (a > 90)
            a = 180 - a;
        double x = (a + 90) / 180;
        return (Math.Cos(x * Math.PI / 2), Math.Sin(x * Math.PI / 2));
    }

    /// <summary>OpenAL's gain for a centred (or unpanned) mono source: 0.5 + c.</summary>
    public static double Centre => 0.5 + C;
}

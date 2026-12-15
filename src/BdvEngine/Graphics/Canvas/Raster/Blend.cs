using System.Runtime.CompilerServices;

namespace BdvEngine.CanvasRaster;

internal enum BlendOp : byte
{
    SourceOver, SourceIn, SourceOut, SourceAtop, DestinationOver, DestinationIn, DestinationOut, DestinationAtop,
    Lighter, Copy, Xor, Multiply, Screen, Overlay, Darken, Lighten, ColorDodge, ColorBurn, HardLight, SoftLight,
    Difference, Exclusion, Hue, Saturation, Color, Luminosity, Clear,
}

/// <summary>Composite-mode maths on premultiplied float colours (Skia raster-pipeline formulas, highp).</summary>
internal static class Blend
{
    public static readonly float[] ByteToFloat = BuildTable();
    private static float[] BuildTable()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++)
            t[i] = i * (1f / 255f);
        return t;
    }

    public static bool TryParse(string s, out BlendOp op)
    {
        switch (s)
        {
            case "source-over":
                op = BlendOp.SourceOver;
                return true;
            case "source-in":
                op = BlendOp.SourceIn;
                return true;
            case "source-out":
                op = BlendOp.SourceOut;
                return true;
            case "source-atop":
                op = BlendOp.SourceAtop;
                return true;
            case "destination-over":
                op = BlendOp.DestinationOver;
                return true;
            case "destination-in":
                op = BlendOp.DestinationIn;
                return true;
            case "destination-out":
                op = BlendOp.DestinationOut;
                return true;
            case "destination-atop":
                op = BlendOp.DestinationAtop;
                return true;
            case "lighter":
            case "plus-lighter":
                op = BlendOp.Lighter;
                return true;
            case "copy":
                op = BlendOp.Copy;
                return true;
            case "xor":
                op = BlendOp.Xor;
                return true;
            case "multiply":
                op = BlendOp.Multiply;
                return true;
            case "screen":
                op = BlendOp.Screen;
                return true;
            case "overlay":
                op = BlendOp.Overlay;
                return true;
            case "darken":
                op = BlendOp.Darken;
                return true;
            case "lighten":
                op = BlendOp.Lighten;
                return true;
            case "color-dodge":
                op = BlendOp.ColorDodge;
                return true;
            case "color-burn":
                op = BlendOp.ColorBurn;
                return true;
            case "hard-light":
                op = BlendOp.HardLight;
                return true;
            case "soft-light":
                op = BlendOp.SoftLight;
                return true;
            case "difference":
                op = BlendOp.Difference;
                return true;
            case "exclusion":
                op = BlendOp.Exclusion;
                return true;
            case "hue":
                op = BlendOp.Hue;
                return true;
            case "saturation":
                op = BlendOp.Saturation;
                return true;
            case "color":
                op = BlendOp.Color;
                return true;
            case "luminosity":
                op = BlendOp.Luminosity;
                return true;
        }
        op = BlendOp.SourceOver;
        return false;
    }

    public static string Name(BlendOp op) => op switch
    {
        BlendOp.SourceOver => "source-over",
        BlendOp.SourceIn => "source-in",
        BlendOp.SourceOut => "source-out",
        BlendOp.SourceAtop => "source-atop",
        BlendOp.DestinationOver => "destination-over",
        BlendOp.DestinationIn => "destination-in",
        BlendOp.DestinationOut => "destination-out",
        BlendOp.DestinationAtop => "destination-atop",
        BlendOp.Lighter => "lighter",
        BlendOp.Copy => "copy",
        BlendOp.Xor => "xor",
        BlendOp.Multiply => "multiply",
        BlendOp.Screen => "screen",
        BlendOp.Overlay => "overlay",
        BlendOp.Darken => "darken",
        BlendOp.Lighten => "lighten",
        BlendOp.ColorDodge => "color-dodge",
        BlendOp.ColorBurn => "color-burn",
        BlendOp.HardLight => "hard-light",
        BlendOp.SoftLight => "soft-light",
        BlendOp.Difference => "difference",
        BlendOp.Exclusion => "exclusion",
        BlendOp.Hue => "hue",
        BlendOp.Saturation => "saturation",
        BlendOp.Color => "color",
        BlendOp.Luminosity => "luminosity",
        _ => "source-over",
    };

    /// <summary>Modes whose result outside the drawn shape is not the destination (Chrome draws them through a full-canvas layer).</summary>
    public static bool IsUnbounded(BlendOp op) => op is BlendOp.SourceIn or BlendOp.SourceOut or BlendOp.DestinationIn or BlendOp.DestinationAtop or BlendOp.Copy;

    public static bool CoverageAsAlpha(BlendOp op) => op is BlendOp.SourceOver or BlendOp.DestinationOver or BlendOp.DestinationOut
        or BlendOp.SourceAtop or BlendOp.Xor or BlendOp.Lighter;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static float Inv(float x) => 1f - x;

    /// <summary>Blend premultiplied src (s, sa) over dst (d, da) in place into d.</summary>
    public static void Apply(BlendOp op, ref float r, ref float g, ref float b, ref float a, float dr, float dg, float db, float da)
    {
        switch (op)
        {
            case BlendOp.SourceOver:
                r = r + dr * Inv(a);
                g = g + dg * Inv(a);
                b = b + db * Inv(a);
                a = a + da * Inv(a);
                return;
            case BlendOp.Copy:
                return;
            case BlendOp.Clear:
                r = g = b = a = 0;
                return;
            case BlendOp.SourceIn:
                r *= da;
                g *= da;
                b *= da;
                a *= da;
                return;
            case BlendOp.SourceOut:
                r *= Inv(da);
                g *= Inv(da);
                b *= Inv(da);
                a *= Inv(da);
                return;
            case BlendOp.SourceAtop:
                r = r * da + dr * Inv(a);
                g = g * da + dg * Inv(a);
                b = b * da + db * Inv(a);
                a = a * da + da * Inv(a);
                return;
            case BlendOp.DestinationOver:
                r = dr + r * Inv(da);
                g = dg + g * Inv(da);
                b = db + b * Inv(da);
                a = da + a * Inv(da);
                return;
            case BlendOp.DestinationIn:
                r = dr * a;
                g = dg * a;
                b = db * a;
                a = da * a;
                return;
            case BlendOp.DestinationOut:
                r = dr * Inv(a);
                g = dg * Inv(a);
                b = db * Inv(a);
                a = da * Inv(a);
                return;
            case BlendOp.DestinationAtop:
                r = dr * a + r * Inv(da);
                g = dg * a + g * Inv(da);
                b = db * a + b * Inv(da);
                a = da * a + a * Inv(da);
                return;
            case BlendOp.Xor:
                r = r * Inv(da) + dr * Inv(a);
                g = g * Inv(da) + dg * Inv(a);
                b = b * Inv(da) + db * Inv(a);
                a = a * Inv(da) + da * Inv(a);
                return;
            case BlendOp.Lighter:
                r = MathF.Min(r + dr, 1);
                g = MathF.Min(g + dg, 1);
                b = MathF.Min(b + db, 1);
                a = MathF.Min(a + da, 1);
                return;
            case BlendOp.Hue:
            case BlendOp.Saturation:
            case BlendOp.Color:
            case BlendOp.Luminosity:
                NonSeparable(op, ref r, ref g, ref b, ref a, dr, dg, db, da);
                return;
        }
        float sa = a;
        r = Sep(op, r, sa, dr, da);
        g = Sep(op, g, sa, dg, da);
        b = Sep(op, b, sa, db, da);
        a = sa + da * Inv(sa);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Sep(BlendOp op, float s, float sa, float d, float da)
    {
        switch (op)
        {
            case BlendOp.Multiply:
                return s * Inv(da) + d * Inv(sa) + s * d;
            case BlendOp.Screen:
                return s + d - s * d;
            case BlendOp.Darken:
                return s + d - MathF.Max(s * da, d * sa);
            case BlendOp.Lighten:
                return s + d - MathF.Min(s * da, d * sa);
            case BlendOp.Difference:
                return s + d - 2 * MathF.Min(s * da, d * sa);
            case BlendOp.Exclusion:
                return s + d - 2 * (s * d);
            case BlendOp.ColorBurn:
                return d == da ? d + s * Inv(da)
                     : s == 0 ? d * Inv(sa)
                     : sa * (da - MathF.Min(da, (da - d) * sa / s)) + s * Inv(da) + d * Inv(sa);
            case BlendOp.ColorDodge:
                return d == 0 ? s * Inv(da)
                     : s == sa ? s + d * Inv(sa)
                     : sa * MathF.Min(da, (d * sa) / (sa - s)) + s * Inv(da) + d * Inv(sa);
            case BlendOp.HardLight:
                return s * Inv(da) + d * Inv(sa) + (2 * s <= sa ? 2 * s * d : sa * da - 2 * (da - d) * (sa - s));
            case BlendOp.Overlay:
                return s * Inv(da) + d * Inv(sa) + (2 * d <= da ? 2 * s * d : sa * da - 2 * (da - d) * (sa - s));
            case BlendOp.SoftLight:
                {
                    float m = da > 0 ? d / da : 0, s2 = 2 * s, m4 = 4 * m;
                    float darkSrc = d * (sa + (s2 - sa) * (1 - m));
                    float darkDst = (m4 * m4 + m4) * (m - 1) + 7 * m;
                    float liteDst = MathF.Sqrt(m) - m;
                    float liteSrc = d * sa + da * (s2 - sa) * (4 * d <= da ? darkDst : liteDst);
                    return s * Inv(da) + d * Inv(sa) + (s2 <= sa ? darkSrc : liteSrc);
                }
        }
        return s + d * Inv(sa);
    }

    private static float Sat(float r, float g, float b) => MathF.Max(r, MathF.Max(g, b)) - MathF.Min(r, MathF.Min(g, b));
    private static float Lum(float r, float g, float b) => r * 0.30f + (g * 0.59f + b * 0.11f);

    private static void SetSat(ref float r, ref float g, ref float b, float s)
    {
        float mn = MathF.Min(r, MathF.Min(g, b)), mx = MathF.Max(r, MathF.Max(g, b)), sat = mx - mn;
        float Scale(float c) => sat == 0 ? 0 : (c - mn) * s / sat;
        r = Scale(r);
        g = Scale(g);
        b = Scale(b);
    }

    private static void SetLum(ref float r, ref float g, ref float b, float l)
    {
        float diff = l - Lum(r, g, b);
        r += diff;
        g += diff;
        b += diff;
    }

    private static void ClipColor(ref float r, ref float g, ref float b, float a)
    {
        float mn = MathF.Min(r, MathF.Min(g, b)), mx = MathF.Max(r, MathF.Max(g, b)), l = Lum(r, g, b);
        float mnScale = l / (l - mn), mxScale = (a - l) / (mx - l);
        bool clipLow = mn < 0 && l != mn, clipHigh = mx > a && l != mx;
        float Ch(float c)
        {
            if (clipLow)
                c = mnScale * (c - l) + l;
            if (clipHigh)
                c = mxScale * (c - l) + l;
            return MathF.Max(c, 0);
        }
        r = Ch(r);
        g = Ch(g);
        b = Ch(b);
    }

    private static void NonSeparable(BlendOp op, ref float r, ref float g, ref float b, ref float a, float dr, float dg, float db, float da)
    {
        float R, G, B;
        switch (op)
        {
            case BlendOp.Hue:
                R = r * a;
                G = g * a;
                B = b * a;
                SetSat(ref R, ref G, ref B, Sat(dr, dg, db) * a);
                SetLum(ref R, ref G, ref B, Lum(dr, dg, db) * a);
                break;
            case BlendOp.Saturation:
                R = dr * a;
                G = dg * a;
                B = db * a;
                SetSat(ref R, ref G, ref B, Sat(r, g, b) * da);
                SetLum(ref R, ref G, ref B, Lum(dr, dg, db) * a);
                break;
            case BlendOp.Color:
                R = r * da;
                G = g * da;
                B = b * da;
                SetLum(ref R, ref G, ref B, Lum(dr, dg, db) * a);
                break;
            default: // Luminosity
                R = dr * a;
                G = dg * a;
                B = db * a;
                SetLum(ref R, ref G, ref B, Lum(r, g, b) * da);
                break;
        }
        ClipColor(ref R, ref G, ref B, a * da);
        r = r * Inv(da) + dr * Inv(a) + R;
        g = g * Inv(da) + dg * Inv(a) + G;
        b = b * Inv(da) + db * Inv(a) + B;
        a = a + da - a * da;
    }

    /// <summary>Skia's store_8888: round(clamp01(v)·255), half up.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ToByte(float v) => (byte)(int)((v <= 0 ? 0 : v >= 1 ? 1 : v) * 255f + 0.5f);

    /// <summary>SkMulDiv255Round.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int MulDiv255Round(int a, int b)
    {
        int p = a * b + 128;
        return (p + (p >> 8)) >> 8;
    }
}

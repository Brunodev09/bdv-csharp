namespace BdvEngine.Gui;

public enum PaintKind : byte
{
    None, Solid, Linear, Radial
}

/// <summary>
/// A fill: nothing, a solid colour, or a 2–3 stop linear / radial gradient. The CSS
/// equivalents are <c>background-color</c> and <c>linear-gradient(...)</c> /
/// <c>radial-gradient(...)</c>, and <see cref="CssParser"/> reads exactly those strings.
/// <code>
/// Paint.Solid(new Color(20, 16, 12))
/// Paint.Linear(180, new Color(42, 32, 24), new Color(14, 11, 9))         // top → bottom
/// Paint.Radial(new Color(255, 160, 40, 120), Color.Transparent)        // centre glow
/// Paint.Parse("linear-gradient(180deg, #2a2018 0%, #3a2c1e 40%, #120e0a 100%)")
/// </code>
/// Angles follow CSS: 0 = towards the top, 90 = towards the right, 180 = towards the bottom.
/// Gradients interpolate in premultiplied space, so fading to a transparent colour never goes grey.
/// </summary>
public readonly struct Paint
{
    public readonly PaintKind Kind;
    public readonly Color A;
    public readonly Color B;
    public readonly Color Mid;
    /// <summary>Position of the middle stop (0..1), or -1 for a 2-stop gradient.</summary>
    public readonly float MidAt;
    /// <summary>Linear: CSS angle in degrees.</summary>
    public readonly float Angle;
    /// <summary>Radial: centre (fractions of the box) and radii (fractions of the box size).</summary>
    public readonly float Cx, Cy, Rx, Ry;

    private Paint(PaintKind kind, Color a, Color b, Color mid, float midAt, float angle,
                  float cx, float cy, float rx, float ry)
    {
        Kind = kind;
        A = a;
        B = b;
        Mid = mid;
        MidAt = midAt;
        Angle = angle;
        Cx = cx;
        Cy = cy;
        Rx = rx;
        Ry = ry;
        Stops = null;
        Repeating = false;
        PxStops = false;
        Shape = 0;
    }

    // ── [malleus-hud] full CSS gradients: any number of stops, px positions, repeating ──
    /// <summary>[malleus-hud] All colour stops (position 0..1, or px along the gradient line when <see cref="PxStops"/>) when
    /// the gradient has more than three stops, hard stops, px positions or repeats; null for the classic 2–3 stop form. The
    /// renderer samples them from a shared ramp texture (<see cref="UiGradientRamps"/>).</summary>
    public readonly (Color C, float At)[]? Stops;
    /// <summary>[malleus-hud] <c>repeating-linear-gradient</c>: the stops repeat with the period last − first.</summary>
    public readonly bool Repeating;
    /// <summary>[malleus-hud] Stop positions are px along the gradient line (else fractions of it).</summary>
    public readonly bool PxStops;
    /// <summary>[malleus-hud] Radial shape: 0 ellipse (Rx, Ry = radii as fractions of the box), 1 circle through the farthest
    /// corner, 2 circle to the closest side (Rx, Ry = those deltas as fractions; the radius resolves in px when drawn).</summary>
    public readonly byte Shape;
    /// <summary>[malleus-hud] A multiplier on every stop (element modulate × opacity) applied when drawn, so fading or tinting a
    /// gradient reuses its stop list (and its ramp row) instead of allocating a new one each frame. White = none.</summary>
    public readonly Color StopTint;

    private Paint(PaintKind kind, (Color C, float At)[] stops, bool repeating, bool px, float angle, float cx, float cy, float rx, float ry, byte shape = 0, Color? tint = null)
    {
        Kind = kind;
        Stops = stops;
        Repeating = repeating;
        PxStops = px;
        Shape = shape;
        StopTint = tint ?? Color.White;
        A = stops[0].C;
        B = stops[^1].C;
        Mid = stops[stops.Length / 2].C;
        MidAt = -1;
        Angle = angle;
        Cx = cx;
        Cy = cy;
        Rx = rx;
        Ry = ry;
    }
    /// <summary>[malleus-hud] A linear gradient with any stops (CSS order and positions; <paramref name="px"/> = px positions).</summary>
    public static Paint LinearStops(float angleDeg, (Color C, float At)[] stops, bool repeating = false, bool px = false)
        => new(PaintKind.Linear, stops, repeating, px, angleDeg, .5f, .5f, .7071f, .7071f);
    /// <summary>[malleus-hud] A radial gradient with any stops.</summary>
    public static Paint RadialStops((Color C, float At)[] stops, float cx = .5f, float cy = .5f, float rx = .7071f, float ry = .7071f, bool repeating = false, byte shape = 0)
        => new(PaintKind.Radial, stops, repeating, false, 0, cx, cy, rx, ry, shape);

    /// <summary>[malleus-hud] The paint's colour at (u, v) of a <paramref name="w"/> × <paramref name="h"/> box (CPU: mask ramps,
    /// tests). Premultiplied interpolation, returned straight.</summary>
    public Color Evaluate(float u, float v, float w, float h)
    {
        if (Kind == PaintKind.None)
            return default;
        if (Kind == PaintKind.Solid)
            return A;
        float t;
        if (Kind == PaintKind.Linear)
        {
            float a = Angle * MathF.PI / 180f;
            float dx = MathF.Sin(a), dy = -MathF.Cos(a);
            float L = MathF.Abs(w * dx) + MathF.Abs(h * dy);
            t = ((u - 0.5f) * w * dx + (v - 0.5f) * h * dy) / MathF.Max(L, 1e-4f) + 0.5f;
            if (PxStops || Repeating)
                t *= L;
        }
        else if (Shape != 0)
        {
            float rpx = Shape == 1 ? MathF.Sqrt(Rx * w * Rx * w + Ry * h * Ry * h) : MathF.Min(Rx * w, Ry * h);
            t = MathF.Sqrt((u - Cx) * w * (u - Cx) * w + (v - Cy) * h * (v - Cy) * h) / MathF.Max(rpx, 1e-4f);
        }
        else
            t = MathF.Sqrt(MathF.Pow((u - Cx) / MathF.Max(Rx, 1e-4f), 2) + MathF.Pow((v - Cy) / MathF.Max(Ry, 1e-4f), 2));
        if (Stops == null)
        {
            t = Math.Clamp(t, 0, 1);
            if (MidAt > 0 && MidAt < 1)
                return t < MidAt ? PremulLerp(A, Mid, t / MidAt) : PremulLerp(Mid, B, (t - MidAt) / (1 - MidAt));
            return PremulLerp(A, B, t);
        }
        return StopAt(t);
    }
    /// <summary>[malleus-hud] The colour of the stop list at gradient position <paramref name="t"/> (fraction, or px with
    /// <see cref="PxStops"/>), repeating when <see cref="Repeating"/>.</summary>
    public Color StopAt(float t)
    {
        var st = Stops!;
        float first = st[0].At, last = st[^1].At;
        if (Repeating && last > first)
        {
            float per = last - first;
            t = first + ((t - first) % per + per) % per;
        }
        if (t <= first)
            return st[0].C;
        if (t >= last)
            return st[^1].C;
        for (int i = 1; i < st.Length; i++)
            if (t <= st[i].At)
            {
                float a0 = st[i - 1].At, a1 = st[i].At;
                return a1 <= a0 ? st[i].C : PremulLerp(st[i - 1].C, st[i].C, (t - a0) / (a1 - a0));
            }
        return st[^1].C;
    }
    private static Color PremulLerp(Color a, Color b, float t)
    {
        float aa = a.A / 255f, ba = b.A / 255f, oa = aa + (ba - aa) * t;
        if (oa <= 0)
            return new Color(0, 0, 0, 0);
        float R = (a.R * aa + (b.R * ba - a.R * aa) * t) / oa, G = (a.G * aa + (b.G * ba - a.G * aa) * t) / oa, Bc = (a.B * aa + (b.B * ba - a.B * aa) * t) / oa;
        return new Color((byte)Math.Clamp(R + 0.5f, 0, 255), (byte)Math.Clamp(G + 0.5f, 0, 255), (byte)Math.Clamp(Bc + 0.5f, 0, 255), (byte)Math.Clamp(oa * 255 + 0.5f, 0, 255));
    }

    public static readonly Paint None = default;

    public static Paint Solid(Color c) => new(PaintKind.Solid, c, c, c, -1, 0, .5f, .5f, .7071f, .7071f);

    public static Paint Linear(float angleDeg, Color from, Color to)
        => new(PaintKind.Linear, from, to, from, -1, angleDeg, .5f, .5f, .7071f, .7071f);

    public static Paint Linear(float angleDeg, Color from, Color mid, Color to, float midAt = 0.5f)
        => new(PaintKind.Linear, from, to, mid, Math.Clamp(midAt, 0.001f, 0.999f), angleDeg, .5f, .5f, .7071f, .7071f);

    /// <summary>Vertical gradient, top colour first — the most common panel fill.</summary>
    public static Paint Vertical(Color top, Color bottom) => Linear(180, top, bottom);

    /// <summary>Radial gradient. Defaults match CSS <c>radial-gradient(a, b)</c>: centred, reaching
    /// the farthest corner.</summary>
    public static Paint Radial(Color inner, Color outer, float cx = 0.5f, float cy = 0.5f,
                               float rx = 0.7071f, float ry = 0.7071f)
        => new(PaintKind.Radial, inner, outer, inner, -1, 0, cx, cy, rx, ry);

    public static Paint Radial(Color inner, Color mid, Color outer, float midAt, float cx = 0.5f, float cy = 0.5f,
                               float rx = 0.7071f, float ry = 0.7071f)
        => new(PaintKind.Radial, inner, outer, mid, Math.Clamp(midAt, 0.001f, 0.999f), 0, cx, cy, rx, ry);

    public static implicit operator Paint(Color c) => Solid(c);

    public static Paint Parse(string css) => CssParser.ParsePaint(css);

    /// <summary>[malleus-sweep] This paint laid over an opaque colour <paramref name="under"/> (the CSS background-color under a
    /// gradient layer): every colour and stop composited over it, so the result is opaque wherever the colour is. Exact for
    /// gradients — CSS interpolates premultiplied colours, and compositing over a uniform colour is linear in them.</summary>
    public Paint Over(Color under)
    {
        if (under.A == 0 || Kind == PaintKind.None)
            return Kind == PaintKind.None ? Solid(under) : this;
        static Color O(Color c, Color u)
        {
            float a = c.A / 255f, ua = u.A / 255f, oa = a + ua * (1 - a);
            if (oa <= 0)
                return new Color(0, 0, 0, 0);
            byte Ch(byte x, byte y) => (byte)Math.Clamp(MathF.Round((x * a + y * ua * (1 - a)) / oa), 0, 255);
            return new Color(Ch(c.R, u.R), Ch(c.G, u.G), Ch(c.B, u.B), (byte)Math.Clamp(MathF.Round(oa * 255), 0, 255));
        }
        if (Kind == PaintKind.Solid)
            return Solid(O(A, under));
        if (Stops != null)
        {
            var st = new (Color C, float At)[Stops.Length];
            for (int i = 0; i < st.Length; i++)
                st[i] = (O(Stops[i].C, under), Stops[i].At);
            return new Paint(Kind, st, Repeating, PxStops, Angle, Cx, Cy, Rx, Ry, Shape, StopTint);
        }
        return new Paint(Kind, O(A, under), O(B, under), O(Mid, under), MidAt, Angle, Cx, Cy, Rx, Ry);
    }

    public bool IsVisible => Kind != PaintKind.None && (Stops != null ? StopTint.A > 0 && AnyStopVisible() : A.A > 0 || B.A > 0 || (MidAt >= 0 && Mid.A > 0));   // [malleus-hud] stop lists: their tint too
    private bool AnyStopVisible()
    {
        foreach (var x in Stops!)
        if (x.C.A > 0)
            return true;
        return false;
    }
    public bool IsGradient => Kind is PaintKind.Linear or PaintKind.Radial;

    /// <summary>Same paint with every stop's alpha multiplied by <paramref name="k"/>.</summary>
    public Paint MulAlpha(float k)
    {
        if (k >= 1f)
            return this;
        if (Stops != null)
            return new(Kind, Stops, Repeating, PxStops, Angle, Cx, Cy, Rx, Ry, Shape, UiColor.MulAlpha(StopTint, k));   // [malleus-hud] no new stop list
        return new(Kind, UiColor.MulAlpha(A, k), UiColor.MulAlpha(B, k), UiColor.MulAlpha(Mid, k), MidAt, Angle, Cx, Cy, Rx, Ry);
    }

    /// <summary>Same paint with every stop channel-multiplied by <paramref name="m"/> (element modulate).</summary>
    public Paint Modulate(Color m)
    {
        if (m.R == 255 && m.G == 255 && m.B == 255 && m.A == 255)
            return this;
        if (Stops != null)
            return new(Kind, Stops, Repeating, PxStops, Angle, Cx, Cy, Rx, Ry, Shape, UiColor.Mul(StopTint, m));   // [malleus-hud] no new stop list
        return new(Kind, UiColor.Mul(A, m), UiColor.Mul(B, m), UiColor.Mul(Mid, m), MidAt, Angle, Cx, Cy, Rx, Ry);
    }

    /// <summary>Blend two paints for transitions. Same kind → per-stop lerp; different kinds snap
    /// at the halfway point (a solid can't smoothly become a gradient's geometry).</summary>
    public static Paint Lerp(in Paint a, in Paint b, float t)
    {
        if (t <= 0f)
            return a;
        if (t >= 1f)
            return b;
        if (a.Stops != null || b.Stops != null)   // [malleus-hud] stop lists: lerp stop by stop when they line up, else snap halfway
        {
            if (a.Stops != null && b.Stops != null && a.Stops.Length == b.Stops.Length && a.Kind == b.Kind && a.Repeating == b.Repeating)
            {
                var st = new (Color, float)[a.Stops.Length];
                for (int i = 0; i < st.Length; i++)
                    st[i] = (UiColor.Lerp(a.Stops[i].C, b.Stops[i].C, t), a.Stops[i].At + (b.Stops[i].At - a.Stops[i].At) * t);
                return new(a.Kind, st, a.Repeating, a.PxStops, a.Angle + (b.Angle - a.Angle) * t, a.Cx + (b.Cx - a.Cx) * t, a.Cy + (b.Cy - a.Cy) * t, a.Rx + (b.Rx - a.Rx) * t, a.Ry + (b.Ry - a.Ry) * t, a.Shape);
            }
            return t < 0.5f ? a : b;
        }
        if (a.Kind == PaintKind.None && b.Kind != PaintKind.None)
            return Lerp(TransparentOf(b), b, t);
        if (b.Kind == PaintKind.None && a.Kind != PaintKind.None)
            return Lerp(a, TransparentOf(a), t);
        if (a.Kind != b.Kind)
        {
            if (a.Kind == PaintKind.Solid)
                return Lerp(AsGradientLike(b, a.A), b, t);
            if (b.Kind == PaintKind.Solid)
                return Lerp(a, AsGradientLike(a, b.A), t);
            return t < 0.5f ? a : b;
        }
        return new(a.Kind, UiColor.Lerp(a.A, b.A, t), UiColor.Lerp(a.B, b.B, t),
            UiColor.Lerp(a.MidAt >= 0 ? a.Mid : UiColor.Lerp(a.A, a.B, 0.5f), b.MidAt >= 0 ? b.Mid : UiColor.Lerp(b.A, b.B, 0.5f), t),
            a.MidAt >= 0 || b.MidAt >= 0 ? (a.MidAt >= 0 ? a.MidAt : 0.5f) + ((b.MidAt >= 0 ? b.MidAt : 0.5f) - (a.MidAt >= 0 ? a.MidAt : 0.5f)) * t : -1,
            a.Angle + (b.Angle - a.Angle) * t, a.Cx + (b.Cx - a.Cx) * t, a.Cy + (b.Cy - a.Cy) * t,
            a.Rx + (b.Rx - a.Rx) * t, a.Ry + (b.Ry - a.Ry) * t);
    }

    private static Paint TransparentOf(in Paint p)
        => new(p.Kind, UiColor.MulAlpha(p.A, 0), UiColor.MulAlpha(p.B, 0), UiColor.MulAlpha(p.Mid, 0), p.MidAt, p.Angle, p.Cx, p.Cy, p.Rx, p.Ry);

    private static Paint AsGradientLike(in Paint shape, Color c)
        => new(shape.Kind, c, c, c, shape.MidAt, shape.Angle, shape.Cx, shape.Cy, shape.Rx, shape.Ry);

    public override string ToString() => Kind switch
    {
        PaintKind.None => "none",
        PaintKind.Solid => UiColor.ToHex(A),
        PaintKind.Linear => $"linear-gradient({Angle}deg, {UiColor.ToHex(A)}, {UiColor.ToHex(B)})",
        _ => $"radial-gradient({UiColor.ToHex(A)}, {UiColor.ToHex(B)})",
    };
}

/// <summary>Colour helpers the UI needs and the engine's <see cref="Color"/> struct doesn't carry.</summary>
public static class UiColor
{
    public static Color Transparent => new(0, 0, 0, 0);

    public static Color Rgba(byte r, byte g, byte b, float alpha01) => new(r, g, b, (byte)Math.Clamp(alpha01 * 255f + 0.5f, 0f, 255f));

    /// <summary>Parse <c>#rgb</c>, <c>#rgba</c>, <c>#rrggbb</c>, <c>#rrggbbaa</c>, <c>rgb()</c>,
    /// <c>rgba()</c>, <c>hsl()</c> or a CSS colour name.</summary>
    public static Color Parse(string s) => CssParser.ParseColor(s);

    public static Color MulAlpha(Color c, float k)
    {
        if (k >= 1f)
            return c;
        if (k <= 0f)
            return new Color(c.R, c.G, c.B, 0);
        return new Color(c.R, c.G, c.B, (byte)(c.A * k + 0.5f));
    }

    public static Color WithAlpha(Color c, byte a) => new(c.R, c.G, c.B, a);
    public static Color WithAlpha(Color c, float a01) => new(c.R, c.G, c.B, (byte)Math.Clamp(a01 * 255f + 0.5f, 0, 255));

    public static Color Mul(Color a, Color b)
    {
        if (b.R == 255 && b.G == 255 && b.B == 255 && b.A == 255)
            return a;
        return new((byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));
    }

    public static Color Lerp(Color a, Color b, float t)
    {
        if (t <= 0f)
            return a;
        if (t >= 1f)
            return b;
        return new((byte)(a.R + (b.R - a.R) * t + 0.5f), (byte)(a.G + (b.G - a.G) * t + 0.5f),
                   (byte)(a.B + (b.B - a.B) * t + 0.5f), (byte)(a.A + (b.A - a.A) * t + 0.5f));
    }

    /// <summary>Lighten (k&gt;0) toward white or darken (k&lt;0) toward black, alpha kept.</summary>
    public static Color Shade(Color c, float k)
    {
        if (k >= 0)
            return Lerp(c, new Color(255, 255, 255, c.A), k);
        return Lerp(c, new Color(0, 0, 0, c.A), -k);
    }

    public static bool Equal(Color a, Color b) => a.R == b.R && a.G == b.G && a.B == b.B && a.A == b.A;

    public static uint Pack(Color c) => (uint)(c.R | (c.G << 8) | (c.B << 16) | (c.A << 24));

    public static string ToHex(Color c) => c.A == 255 ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}";

    public static Color FromHsv(float h, float s, float v, byte a = 255)
    {
        h = ((h % 1f) + 1f) % 1f;
        int i = (int)MathF.Floor(h * 6f);
        float f = h * 6f - i, p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
        (float r, float g, float b) = (i % 6) switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
        return new Color((byte)(r * 255), (byte)(g * 255), (byte)(b * 255), a);
    }
}

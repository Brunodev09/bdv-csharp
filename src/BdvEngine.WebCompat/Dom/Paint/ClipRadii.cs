namespace BdvEngine.Dom.Paint;

/// <summary>[radii] A rounded overflow clip's corner radii (device px, tl / tr / br / bl) in one float — the instances' clip
/// radius slot (<c>Extra</c>) and <see cref="Layout.LayoutBox"/>'s <c>CR</c> / <c>IR</c>. Equal radii are the value itself
/// (≥ 0); different ones are −(code + 1) with code = tl | tr ≪ 5 | br ≪ 10 | bl ≪ 15 | e ≪ 20: 5-bit radii in units of 2^e px
/// (exact below 32 px; an integer below 2^24, so a float holds it exactly). The DOM shader decodes it (clipRadii()).</summary>
internal static class ClipRadii
{
    public static float Pack(float tl, float tr, float br, float bl)
    {
        if (tl == tr && tr == br && br == bl)
            return tl;
        float max = MathF.Max(MathF.Max(tl, tr), MathF.Max(br, bl));
        int e = 0;
        while (max / (1 << e) > 31.25f && e < 15)
            e++;
        int Q(float r) => Math.Clamp((int)MathF.Round(r / (1 << e)), 0, 31);
        int code = Q(tl) | Q(tr) << 5 | Q(br) << 10 | Q(bl) << 15 | e << 20;
        return -(code + 1);
    }

    public static (float tl, float tr, float br, float bl) Unpack(float v)
    {
        if (v >= 0)
            return (v, v, v, v);
        int code = (int)(-v) - 1;
        float u = 1 << ((code >> 20) & 15);
        return ((code & 31) * u, ((code >> 5) & 31) * u, ((code >> 10) & 31) * u, ((code >> 15) & 31) * u);
    }

    public static float Max(float v)
    {
        var (a, b, c, d) = Unpack(v);
        return MathF.Max(MathF.Max(a, b), MathF.Max(c, d));
    }

    /// <summary>The corner radii (packed) of two nested overflow clips as one rounded rect: outer clip a (rect + packed radii)
    /// cut by inner clip b; the result's rect is their intersection. Chrome clips with both, so a corner keeps every arc that
    /// still bites there: per corner of the intersection, each clip whose rounded corner region holds that point gives its
    /// arc's concentric part (its radius less the point's inset — exact for a flush corner and for an evenly inset one, as a
    /// padding box inside a border), and the larger wins; a clip whose corner is not there (its edges run on past it) gives
    /// nothing. So a scroller flush with the bottom of a rounded screen takes the screen's bottom corners, and a list scrolled
    /// half out of a scroller shows square corners where the scroller cuts it.</summary>
    public static float Meet(float ax0, float ay0, float ax1, float ay1, float ra, float bx0, float by0, float bx1, float by1, float rb)
    {
        if (ra == 0 && rb == 0)
            return 0;
        float x0 = MathF.Max(ax0, bx0), y0 = MathF.Max(ay0, by0), x1 = MathF.Min(ax1, bx1), y1 = MathF.Min(ay1, by1);
        var (atl, atr, abr, abl) = Unpack(ra);
        var (btl, btr, bbr, bbl) = Unpack(rb);
        return Pack(MathF.Max(Bite(atl, x0 - ax0, y0 - ay0), Bite(btl, x0 - bx0, y0 - by0)),
                    MathF.Max(Bite(atr, ax1 - x1, y0 - ay0), Bite(btr, bx1 - x1, y0 - by0)),
                    MathF.Max(Bite(abr, ax1 - x1, ay1 - y1), Bite(bbr, bx1 - x1, by1 - y1)),
                    MathF.Max(Bite(abl, x0 - ax0, ay1 - y1), Bite(bbl, x0 - bx0, by1 - y1)));

        // a corner of radius r whose point sits dx, dy inside it (an infinite edge: no corner there)
        static float Bite(float r, float dx, float dy)
        {
            if (!(r > 0))
                return 0;
            float d = MathF.Max(dx, dy);
            return d < r ? r - MathF.Max(0, d) : 0;
        }
    }
}

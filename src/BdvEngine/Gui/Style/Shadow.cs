namespace BdvEngine.Gui;

/// <summary>
/// CSS <c>box-shadow</c> / <c>text-shadow</c>: offset, blur radius, spread, colour, and whether it
/// is drawn inside the box (<c>inset</c>). An outer glow is just a shadow with no offset; an inner
/// glow is an inset one.
/// <code>
/// new Shadow(0, 6, 18, new Color(0, 0, 0, 160))            // drop shadow
/// Shadow.Glow(new Color(255, 190, 90, 120), blur: 14)       // outer glow
/// Shadow.Inner(new Color(201, 161, 74, 60), blur: 10)       // inner glow
/// Shadow.Parse("inset 0 0 12px rgba(201,161,74,.3)")
/// </code>
/// </summary>
public readonly struct Shadow
{
    public readonly float X, Y, Blur, Spread;
    public readonly Color Color;
    public readonly bool Inset;

    public Shadow(float x, float y, float blur, Color color, float spread = 0, bool inset = false)
    {
        X = x;
        Y = y;
        Blur = blur;
        Color = color;
        Spread = spread;
        Inset = inset;
    }

    public static Shadow Glow(Color color, float blur, float spread = 0) => new(0, 0, blur, color, spread);
    public static Shadow Inner(Color color, float blur, float spread = 0, float x = 0, float y = 0) => new(x, y, blur, color, spread, inset: true);
    public static Shadow Drop(float y, float blur, Color color) => new(0, y, blur, color);

    public bool IsVisible => Color.A > 0;

    public Shadow WithAlpha(float k) => new(X, Y, Blur, UiColor.MulAlpha(Color, k), Spread, Inset);
    public Shadow WithColor(Color c) => new(X, Y, Blur, c, Spread, Inset);

    public static Shadow Lerp(in Shadow a, in Shadow b, float t)
    {
        if (t <= 0)
            return a;
        if (t >= 1)
            return b;
        var ca = a.IsVisible ? a.Color : UiColor.MulAlpha(b.Color, 0);
        var cb = b.IsVisible ? b.Color : UiColor.MulAlpha(a.Color, 0);
        var src = a.IsVisible ? a : b;
        var dst = b.IsVisible ? b : a;
        return new(src.X + (dst.X - src.X) * t, src.Y + (dst.Y - src.Y) * t, src.Blur + (dst.Blur - src.Blur) * t,
                   UiColor.Lerp(ca, cb, t), src.Spread + (dst.Spread - src.Spread) * t, dst.Inset);
    }

    public static Shadow Parse(string css) => CssParser.ParseShadow(css);

    public override string ToString() => $"{(Inset ? "inset " : "")}{X}px {Y}px {Blur}px {Spread}px {UiColor.ToHex(Color)}";
}

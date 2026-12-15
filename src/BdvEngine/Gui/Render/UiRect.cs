using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>Axis-aligned rectangle in logical UI pixels (top-left origin, Y down).</summary>
public readonly struct UiRect
{
    public readonly float X, Y, W, H;
    public UiRect(float x, float y, float w, float h)
    {
        X = x;
        Y = y;
        W = w;
        H = h;
    }

    public float Right => X + W;
    public float Bottom => Y + H;
    public float CenterX => X + W * 0.5f;
    public float CenterY => Y + H * 0.5f;
    public Vector2 Center => new(X + W * 0.5f, Y + H * 0.5f);

    public bool Contains(float px, float py) => px >= X && px < X + W && py >= Y && py < Y + H;
    public UiRect Inset(float all) => new(X + all, Y + all, W - 2 * all, H - 2 * all);
    public UiRect Inset(Insets i) => new(X + i.Left, Y + i.Top, W - i.Left - i.Right, H - i.Top - i.Bottom);
    public UiRect Inset(float l, float t, float r, float b) => new(X + l, Y + t, W - l - r, H - t - b);
    public UiRect Offset(float dx, float dy) => new(X + dx, Y + dy, W, H);
    public UiRect Expand(float all) => new(X - all, Y - all, W + 2 * all, H + 2 * all);

    public static UiRect FromTuple((float X, float Y, float W, float H) t) => new(t.X, t.Y, t.W, t.H);
    public static implicit operator UiRect((float X, float Y, float W, float H) t) => new(t.X, t.Y, t.W, t.H);

    public override string ToString() => $"({X:0.#},{Y:0.#} {W:0.#}x{H:0.#})";
}

/// <summary>Per-corner radii (CSS <c>border-radius</c> order: top-left, top-right, bottom-right,
/// bottom-left). Implicit from a float for the uniform case. [malleus-hud] A corner may be elliptical: its vertical radius
/// (<see cref="TopLeftY"/> …, CSS <c>border-radius: a / b</c> or <c>border-top-left-radius: x y</c>) is non-zero; 0 = circular
/// (the vertical radius is the horizontal one). Negative values are percentages (−pct): of the width horizontally, of the
/// height vertically, as in the browser.</summary>
public readonly struct CornerRadii
{
    public readonly float TopLeft, TopRight, BottomRight, BottomLeft;
    /// <summary>[malleus-hud] Vertical radii of elliptical corners (0 = circular).</summary>
    public readonly float TopLeftY, TopRightY, BottomRightY, BottomLeftY;
    public CornerRadii(float all)
    {
        TopLeft = TopRight = BottomRight = BottomLeft = all;
        TopLeftY = TopRightY = BottomRightY = BottomLeftY = 0;
    }
    public CornerRadii(float tl, float tr, float br, float bl)
    {
        TopLeft = tl;
        TopRight = tr;
        BottomRight = br;
        BottomLeft = bl;
        TopLeftY = TopRightY = BottomRightY = BottomLeftY = 0;
    }
    /// <summary>[malleus-hud] Elliptical corners: horizontal then vertical radii (a vertical 0 = circular).</summary>
    public CornerRadii(float tl, float tr, float br, float bl, float tlY, float trY, float brY, float blY)
    {
        TopLeft = tl;
        TopRight = tr;
        BottomRight = br;
        BottomLeft = bl;
        TopLeftY = tlY;
        TopRightY = trY;
        BottomRightY = brY;
        BottomLeftY = blY;
    }

    public static readonly CornerRadii Zero = new(0);
    public static implicit operator CornerRadii(float r) => new(r);

    public bool IsZero => TopLeft == 0 && TopRight == 0 && BottomRight == 0 && BottomLeft == 0;
    public float Max => MathF.Max(MathF.Max(TopLeft, TopRight), MathF.Max(BottomRight, BottomLeft));
    /// <summary>[malleus-hud] Some corner has its own vertical radius.</summary>
    public bool Elliptic => TopLeftY != 0 || TopRightY != 0 || BottomRightY != 0 || BottomLeftY != 0;
    private bool AnyPercent => TopLeft < 0 || TopRight < 0 || BottomRight < 0 || BottomLeft < 0;

    /// <summary>Grow (positive) or shrink every corner, floored at 0 — what a spread shadow or an
    /// inset border does to the radius.</summary>
    public CornerRadii Grow(float d) => !Elliptic
        ? new(MathF.Max(0, TopLeft + d), MathF.Max(0, TopRight + d), MathF.Max(0, BottomRight + d), MathF.Max(0, BottomLeft + d))
        : new(MathF.Max(0, TopLeft + d), MathF.Max(0, TopRight + d), MathF.Max(0, BottomRight + d), MathF.Max(0, BottomLeft + d),
              G(TopLeftY, d), G(TopRightY, d), G(BottomRightY, d), G(BottomLeftY, d));
    private static float G(float y, float d) => y == 0 ? 0 : MathF.Max(1e-3f, y + d);
    public CornerRadii Scale(float k) => !Elliptic ? new(TopLeft * k, TopRight * k, BottomRight * k, BottomLeft * k)
        : new(TopLeft * k, TopRight * k, BottomRight * k, BottomLeft * k, TopLeftY * k, TopRightY * k, BottomRightY * k, BottomLeftY * k);

    /// <summary>Clamp so no corner exceeds half the shorter side (CSS does the same). [malleus-hud] Elliptical corners and
    /// percentages resolve as in the browser: horizontal radii against the width, vertical ones against the height, and all
    /// scaled down together when two corners on a side would overlap.</summary>
    public CornerRadii ClampTo(float w, float h)
    {
        if (!Elliptic && !AnyPercent)
        {
            float m = MathF.Max(0, MathF.Min(w, h) * 0.5f);
            return new(MathF.Min(TopLeft, m), MathF.Min(TopRight, m), MathF.Min(BottomRight, m), MathF.Min(BottomLeft, m));
        }
        float X(float v) => v < 0 ? -v * w * 0.01f : v;
        float Y(float x, float y) => y < 0 ? -y * h * 0.01f : y > 0 ? y : x < 0 ? -x * h * 0.01f : x;
        float x0 = X(TopLeft), x1 = X(TopRight), x2 = X(BottomRight), x3 = X(BottomLeft);
        float y0 = Y(TopLeft, TopLeftY), y1 = Y(TopRight, TopRightY), y2 = Y(BottomRight, BottomRightY), y3 = Y(BottomLeft, BottomLeftY);
        float f = 1;
        if (x0 + x1 > w)
            f = MathF.Min(f, w / (x0 + x1));
        if (x3 + x2 > w)
            f = MathF.Min(f, w / (x3 + x2));
        if (y0 + y3 > h)
            f = MathF.Min(f, h / (y0 + y3));
        if (y1 + y2 > h)
            f = MathF.Min(f, h / (y1 + y2));
        x0 *= f;
        x1 *= f;
        x2 *= f;
        x3 *= f;
        y0 *= f;
        y1 *= f;
        y2 *= f;
        y3 *= f;
        // a corner with no extent on one axis is square (CSS); circular corners stay on the plain path
        static (float, float) Sq(float x, float y) => x <= 0 || y <= 0 ? (0, 0) : (x, y);
        (x0, y0) = Sq(x0, y0);
        (x1, y1) = Sq(x1, y1);
        (x2, y2) = Sq(x2, y2);
        (x3, y3) = Sq(x3, y3);
        if (MathF.Abs(x0 - y0) < 1e-3f && MathF.Abs(x1 - y1) < 1e-3f && MathF.Abs(x2 - y2) < 1e-3f && MathF.Abs(x3 - y3) < 1e-3f)
            return new(x0, x1, x2, x3);
        return new(x0, x1, x2, x3, y0 > 0 ? y0 : 0, y1 > 0 ? y1 : 0, y2 > 0 ? y2 : 0, y3 > 0 ? y3 : 0);
    }

    public static CornerRadii Lerp(CornerRadii a, CornerRadii b, float t)
        => !a.Elliptic && !b.Elliptic
        ? new(a.TopLeft + (b.TopLeft - a.TopLeft) * t, a.TopRight + (b.TopRight - a.TopRight) * t,
              a.BottomRight + (b.BottomRight - a.BottomRight) * t, a.BottomLeft + (b.BottomLeft - a.BottomLeft) * t)
        : new(a.TopLeft + (b.TopLeft - a.TopLeft) * t, a.TopRight + (b.TopRight - a.TopRight) * t,
              a.BottomRight + (b.BottomRight - a.BottomRight) * t, a.BottomLeft + (b.BottomLeft - a.BottomLeft) * t,
              L(a.TopLeft, a.TopLeftY, b.TopLeft, b.TopLeftY, t), L(a.TopRight, a.TopRightY, b.TopRight, b.TopRightY, t),
              L(a.BottomRight, a.BottomRightY, b.BottomRight, b.BottomRightY, t), L(a.BottomLeft, a.BottomLeftY, b.BottomLeft, b.BottomLeftY, t));
    private static float L(float ax, float ay, float bx, float by, float t)
    {
        float a = ay != 0 ? ay : ax, b = by != 0 ? by : bx;
        return a + (b - a) * t;
    }
}

/// <summary>A sub-rectangle of a texture in normalised UV (0..1). Swap V0/V1 to flip a
/// render-target texture that is stored bottom-up.</summary>
public readonly struct UvRect
{
    public readonly float U0, V0, U1, V1;
    public UvRect(float u0, float v0, float u1, float v1)
    {
        U0 = u0;
        V0 = v0;
        U1 = u1;
        V1 = v1;
    }
    public static readonly UvRect Full = new(0, 0, 1, 1);
    public static readonly UvRect FlipY = new(0, 1, 1, 0);
    /// <summary>Cell (col,row) of a cols×rows sprite sheet.</summary>
    public static UvRect Cell(int col, int row, int cols, int rows)
        => new(col / (float)cols, row / (float)rows, (col + 1) / (float)cols, (row + 1) / (float)rows);
    /// <summary>A pixel rectangle of a texW×texH texture.</summary>
    public static UvRect Pixels(float x, float y, float w, float h, float texW, float texH)
        => new(x / texW, y / texH, (x + w) / texW, (y + h) / texH);
}

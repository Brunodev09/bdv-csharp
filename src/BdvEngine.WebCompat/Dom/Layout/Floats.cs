using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [dom-layout] The exclusion space of a block formatting context: the margin boxes of its floats, in the BFC root's
/// border-box coordinates. Floats are placed as high as possible (never above an earlier float), as far left / right as
/// the floats already there allow, below them when they do not fit (CSS 2.1 §9.5.1, Blink's exclusion space); line boxes
/// and block formatting context roots take the space left between them.
/// </summary>
internal sealed class FloatCtx
{
    internal struct F
    {
        public float X0, Y0, X1, Y1; public bool Left;
    }

    public readonly List<F> Floats = new();
    public float LastTop = float.NegativeInfinity;   // a float may not be higher than an earlier one

    public int Count => Floats.Count;

    public void Truncate(int n)
    {
        if (Floats.Count > n)
            Floats.RemoveRange(n, Floats.Count - n);
        LastTop = float.NegativeInfinity;
        foreach (var f in Floats)
            LastTop = MathF.Max(LastTop, f.Y0);
    }

    /// <summary>Free inline range [left, right) for content occupying [y, y + h) between the container edges.</summary>
    public (float left, float right) Range(float y, float h, float cLeft, float cRight)
    {
        float l = cLeft, r = cRight;
        float y1 = y + MathF.Max(h, 0.001f);
        foreach (var f in Floats)
        {
            if (f.Y1 <= y || f.Y0 >= y1 || f.Y1 <= f.Y0)
                continue;
            if (f.Left)
                l = MathF.Max(l, f.X1);
            else
                r = MathF.Min(r, f.X0);
        }
        return (l, r);
    }

    /// <summary>The next float bottom strictly below <paramref name="y"/> (∞ when none).</summary>
    public float NextBottom(float y)
    {
        float b = float.PositiveInfinity;
        foreach (var f in Floats)
        if (f.Y1 > y && f.Y1 < b)
            b = f.Y1;
        return b;
    }

    public float ClearY(Clear c)
    {
        float y = float.NegativeInfinity;
        foreach (var f in Floats)
            if (c == Clear.Both || (c == Clear.Left) == f.Left)
                y = MathF.Max(y, f.Y1);
        return y;
    }

    public float MaxBottom()
    {
        float y = float.NegativeInfinity;
        foreach (var f in Floats)
            y = MathF.Max(y, f.Y1);
        return y;
    }

    /// <summary>Place a float's margin box (w × h) at or below <paramref name="minY"/>; returns its top-left.</summary>
    public (float x, float y) Place(float w, float h, float minY, bool left, float cLeft, float cRight)
    {
        float y = MathF.Max(minY, LastTop);
        for (int guard = 0; guard < 10000; guard++)
        {
            var (l, r) = Range(y, h, cLeft, cRight);
            if (r - l >= w - 0.001f || (l <= cLeft && r >= cRight))
            {
                float x = left ? l : r - w;
                Floats.Add(new F { X0 = x, Y0 = y, X1 = x + w, Y1 = y + h, Left = left });
                LastTop = MathF.Max(LastTop, y);
                return (x, y);
            }
            float nb = NextBottom(y);
            if (float.IsPositiveInfinity(nb))
            {
                float x = left ? l : r - w;
                Floats.Add(new F { X0 = x, Y0 = y, X1 = x + w, Y1 = y + h, Left = left });
                LastTop = MathF.Max(LastTop, y);
                return (x, y);
            }
            y = nb;
        }
        return (cLeft, y);
    }
}

internal static partial class LayoutEngine
{
    // The float context of the block formatting context being laid out (created when its first float is placed) and the
    // root that owns it.
    [ThreadStatic] private static FloatCtx? _fc;
    [ThreadStatic] private static LayoutBox? _fcRoot;

    /// <summary>Is the current BFC float-sensitive (floats placed in it already)?</summary>
    private static bool FloatsActive => _fc != null && _fc.Count > 0;

    private static FloatCtx EnsureFc() => _fc ??= new FloatCtx();

    /// <summary>Origin of a box's border box in its own BFC's coordinates (a BFC root is the origin of its BFC).</summary>
    private static (float x, float y) BfcOrigin(LayoutBox b) => IsBfcRoot(b) ? (0, 0) : (b.BfcX, b.BfcY);

    /// <summary>Mark the boxes between a placed float and its BFC root: their layouts depend on the float context.</summary>
    private static void NoteFloat(LayoutBox f)
    {
        for (var p = f.Parent; p != null; p = p.Parent)
        {
            p.HasFloats = true;
            if (IsBfcRoot(p))
                break;
        }
    }

    /// <summary>Lay out a float (shrink-to-fit in its containing block) and place it in the current BFC at or below
    /// <paramref name="minY"/> (BFC coordinates) between the container edges; sets its X / Y relative to
    /// <paramref name="space"/> (the box whose coordinates its parent uses: the IFC root for floats inside inline content).</summary>
    private static void PlaceFloat(LayoutBox f, float cbW, float cbH, float minY, float cLeft, float cRight, float spaceX, float spaceY)
    {
        LayoutBlockLevel(f, new LayoutConstraint(cbW, cbW, cbH), inFlowBlock: false);
        var fc = EnsureFc();
        if (f.Style.Clear != Clear.None)
            minY = MathF.Max(minY, fc.ClearY(f.Style.Clear));
        float w = f.MarginLeft + f.W + f.MarginRight, h = MathF.Max(0, f.MarginTop + f.H + f.MarginBottom);
        var (x, y) = fc.Place(w, h, minY, f.Style.Float == Float.Left, cLeft, cRight);
        float nx = LUFloor(x + f.MarginLeft - spaceX), ny = LUFloor(y + f.MarginTop - spaceY);
        if (nx != f.X || ny != f.Y)
            Paint.Painter.Invalidate(f);
        f.X = nx;
        f.Y = ny;
        f.BfcX = x + f.MarginLeft;
        f.BfcY = y + f.MarginTop;
        f.RelX = f.RelY = 0;
        NoteFloat(f);
    }
}

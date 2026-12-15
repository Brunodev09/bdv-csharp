using System.Numerics;

namespace BdvEngine.CanvasRaster;

/// <summary>
/// Port of Skia's SkEdgeClipper / SkLineClipper: chops lines, quads and cubics to the clip rect in Y and replaces the
/// parts left/right of the clip with vertical lines on the clip edge (so winding is preserved).
/// </summary>
internal sealed class EdgeClipper
{
    public struct Seg
    {
        public int N; public Vector2 P0, P1, P2, P3;
    }

    public Seg[] Segs = new Seg[32];
    public int Count;
    private float _l, _t, _r, _b;

    public void Begin(float l, float t, float r, float b)
    {
        _l = l;
        _t = t;
        _r = r;
        _b = b;
    }

    private void Append(Seg s)
    {
        if (Count == Segs.Length)
            Array.Resize(ref Segs, Count * 2);
        Segs[Count++] = s;
    }

    private void AppendLine(Vector2 a, Vector2 b) => Append(new Seg { N = 2, P0 = a, P1 = b });

    private void AppendVLine(float x, float y0, float y1, bool reverse)
    {
        if (reverse)
            (y0, y1) = (y1, y0);
        AppendLine(new Vector2(x, y0), new Vector2(x, y1));
    }

    private void AppendQuad(ReadOnlySpan<Vector2> p, bool reverse)
    {
        if (reverse)
            Append(new Seg { N = 3, P0 = p[2], P1 = p[1], P2 = p[0] });
        else
            Append(new Seg { N = 3, P0 = p[0], P1 = p[1], P2 = p[2] });
    }

    private void AppendCubic(ReadOnlySpan<Vector2> p, bool reverse)
    {
        if (reverse)
            Append(new Seg { N = 4, P0 = p[3], P1 = p[2], P2 = p[1], P3 = p[0] });
        else
            Append(new Seg { N = 4, P0 = p[0], P1 = p[1], P2 = p[2], P3 = p[3] });
    }

    private static float PinUnsorted(double v, double a, double b)
    {
        if (a > b)
            (a, b) = (b, a);
        return (float)Math.Clamp(v, a, b);
    }

    private static float SectWithHorizontal(Vector2 p0, Vector2 p1, float y)
    {
        float dy = p1.Y - p0.Y;
        if (Geom.NearlyZeroF(dy))
            return (p0.X + p1.X) * 0.5f;
        double r = p0.X + ((double)y - p0.Y) * ((double)p1.X - p0.X) / ((double)p1.Y - p0.Y);
        return PinUnsorted(r, p0.X, p1.X);
    }

    private static float SectClampWithVertical(Vector2 p0, Vector2 p1, float x)
    {
        float dx = p1.X - p0.X;
        if (Geom.NearlyZeroF(dx))
            return (p0.Y + p1.Y) * 0.5f;
        double r = p0.Y + ((double)x - p0.X) * ((double)p1.Y - p0.Y) / ((double)p1.X - p0.X);
        return PinUnsorted(r, p0.Y, p1.Y);
    }

    // ── lines (SkLineClipper::ClipLine, canCullToTheRight = false) ─────────────────

    public void ClipLine(Vector2 a, Vector2 b)
    {
        Count = 0;
        Span<Vector2> pts = stackalloc Vector2[2] { a, b };
        int i0, i1;
        if (pts[0].Y < pts[1].Y)
        {
            i0 = 0;
            i1 = 1;
        }
        else
        {
            i0 = 1;
            i1 = 0;
        }
        if (pts[i1].Y <= _t)
            return;
        if (pts[i0].Y >= _b)
            return;
        Span<Vector2> tmp = stackalloc Vector2[2] { a, b };
        if (pts[i0].Y < _t)
            tmp[i0] = new Vector2(SectWithHorizontal(a, b, _t), _t);
        if (tmp[i1].Y > _b)
            tmp[i1] = new Vector2(SectWithHorizontal(a, b, _b), _b);
        bool reverse;
        if (pts[0].X < pts[1].X)
        {
            i0 = 0;
            i1 = 1;
            reverse = false;
        }
        else
        {
            i0 = 1;
            i1 = 0;
            reverse = true;
        }
        Span<Vector2> result = stackalloc Vector2[4];
        int lineCount = 1;
        if (tmp[i1].X <= _l)
        {
            result[0] = new Vector2(_l, tmp[0].Y);
            result[1] = new Vector2(_l, tmp[1].Y);
            reverse = false;
        }
        else if (tmp[i0].X >= _r)
        {
            result[0] = new Vector2(_r, tmp[0].Y);
            result[1] = new Vector2(_r, tmp[1].Y);
            reverse = false;
        }
        else
        {
            int r = 0;
            if (tmp[i0].X < _l)
            {
                result[r++] = new Vector2(_l, tmp[i0].Y);
                result[r] = new Vector2(_l, SectClampWithVertical(tmp[0], tmp[1], _l));
            }
            else
                result[r] = tmp[i0];
            r++;
            if (tmp[i1].X > _r)
            {
                result[r++] = new Vector2(_r, SectClampWithVertical(tmp[0], tmp[1], _r));
                result[r] = new Vector2(_r, tmp[i1].Y);
            }
            else
                result[r] = tmp[i1];
            lineCount = r;
        }
        if (reverse)
        for (int i = lineCount; i >= 1; i--)
            AppendLine(result[i], result[i - 1]);
        else
        for (int i = 0; i < lineCount; i++)
            AppendLine(result[i], result[i + 1]);
    }

    // ── quads ─────────────────────────────────────────────────────────────────────

    private static bool SortIncreasingY(Span<Vector2> dst, ReadOnlySpan<Vector2> src, int count)
    {
        if (src[0].Y > src[count - 1].Y)
        {
            for (int i = 0; i < count; i++)
                dst[i] = src[count - 1 - i];
            return true;
        }
        src[..count].CopyTo(dst);
        return false;
    }

    private static bool ChopMonoQuadAt(float c0, float c1, float c2, float target, out float t)
    {
        float A = c0 - c1 - c1 + c2, B = 2 * (c1 - c0), C = c0 - target;
        Span<float> roots = stackalloc float[2];
        int n = Geom.FindUnitQuadRoots(A, B, C, roots);
        t = n > 0 ? roots[0] : 0;
        return n > 0;
    }

    private static int ChopQuadAtXExtrema(ReadOnlySpan<Vector2> src, Span<Vector2> dst)
    {
        Span<Vector2> sw = stackalloc Vector2[3];
        Span<Vector2> dw = stackalloc Vector2[5];
        for (int i = 0; i < 3; i++)
            sw[i] = new Vector2(src[i].Y, src[i].X);
        int n = Geom.ChopQuadAtYExtrema(sw, dw);
        for (int i = 0; i < 3 + 2 * n; i++)
            dst[i] = new Vector2(dw[i].Y, dw[i].X);
        return n;
    }

    public void ClipQuad(ReadOnlySpan<Vector2> src)
    {
        Count = 0;
        float minY = MathF.Min(src[0].Y, MathF.Min(src[1].Y, src[2].Y)), maxY = MathF.Max(src[0].Y, MathF.Max(src[1].Y, src[2].Y));
        if (minY >= _b || maxY <= _t)
            return;
        Span<Vector2> monoY = stackalloc Vector2[5];
        Span<Vector2> monoX = stackalloc Vector2[5];
        int countY = Geom.ChopQuadAtYExtrema(src, monoY);
        for (int y = 0; y <= countY; y++)
        {
            int countX = ChopQuadAtXExtrema(monoY.Slice(y * 2, 3), monoX);
            for (int x = 0; x <= countX; x++)
                ClipMonoQuad(monoX.Slice(x * 2, 3));
        }
    }

    private void ChopQuadInY(Span<Vector2> pts)
    {
        Span<Vector2> tmp = stackalloc Vector2[5];
        if (pts[0].Y < _t)
        {
            if (ChopMonoQuadAt(pts[0].Y, pts[1].Y, pts[2].Y, _t, out float t))
            {
                Geom.ChopQuadAt(pts, tmp, t);
                tmp[2].Y = _t;
                if (tmp[3].Y < _t)
                    tmp[3].Y = _t;
                pts[0] = tmp[2];
                pts[1] = tmp[3];
            }
            else
            for (int i = 0; i < 3; i++)
            if (pts[i].Y < _t)
                pts[i].Y = _t;
        }
        if (pts[2].Y > _b)
        {
            if (ChopMonoQuadAt(pts[0].Y, pts[1].Y, pts[2].Y, _b, out float t))
            {
                Geom.ChopQuadAt(pts, tmp, t);
                if (tmp[1].Y > _b)
                    tmp[1].Y = _b;
                tmp[2].Y = _b;
                pts[1] = tmp[1];
                pts[2] = tmp[2];
            }
            else
            for (int i = 0; i < 3; i++)
            if (pts[i].Y > _b)
                pts[i].Y = _b;
        }
    }

    private void ClipMonoQuad(ReadOnlySpan<Vector2> src)
    {
        Span<Vector2> pts = stackalloc Vector2[3];
        bool reverse = SortIncreasingY(pts, src, 3);
        if (pts[2].Y <= _t || pts[0].Y >= _b)
            return;
        ChopQuadInY(pts);
        if (pts[0].X > pts[2].X)
        {
            (pts[0], pts[2]) = (pts[2], pts[0]);
            reverse = !reverse;
        }
        if (pts[2].X <= _l)
        {
            AppendVLine(_l, pts[0].Y, pts[2].Y, reverse);
            return;
        }
        if (pts[0].X >= _r)
        {
            AppendVLine(_r, pts[0].Y, pts[2].Y, reverse);
            return;
        }
        Span<Vector2> tmp = stackalloc Vector2[5];
        if (pts[0].X < _l)
        {
            if (ChopMonoQuadAt(pts[0].X, pts[1].X, pts[2].X, _l, out float t))
            {
                Geom.ChopQuadAt(pts, tmp, t);
                AppendVLine(_l, tmp[0].Y, tmp[2].Y, reverse);
                tmp[2].X = _l;
                if (tmp[3].X < _l)
                    tmp[3].X = _l;
                pts[0] = tmp[2];
                pts[1] = tmp[3];
            }
            else
            {
                AppendVLine(_l, pts[0].Y, pts[2].Y, reverse);
                return;
            }
        }
        if (pts[2].X > _r)
        {
            if (ChopMonoQuadAt(pts[0].X, pts[1].X, pts[2].X, _r, out float t))
            {
                Geom.ChopQuadAt(pts, tmp, t);
                if (tmp[1].X > _r)
                    tmp[1].X = _r;
                tmp[2].X = _r;
                AppendQuad(tmp[..3], reverse);
                AppendVLine(_r, tmp[2].Y, tmp[4].Y, reverse);
            }
            else
            {
                pts[1].X = MathF.Min(pts[1].X, _r);
                pts[2].X = MathF.Min(pts[2].X, _r);
                AppendQuad(pts, reverse);
            }
        }
        else
            AppendQuad(pts, reverse);
    }

    // ── cubics ────────────────────────────────────────────────────────────────────

    private static int ChopCubicAtXExtrema(ReadOnlySpan<Vector2> src, Span<Vector2> dst)
    {
        Span<Vector2> sw = stackalloc Vector2[4];
        Span<Vector2> dw = stackalloc Vector2[10];
        for (int i = 0; i < 4; i++)
            sw[i] = new Vector2(src[i].Y, src[i].X);
        int n = Geom.ChopCubicAtYExtrema(sw, dw);
        for (int i = 0; i < 4 + 3 * n; i++)
            dst[i] = new Vector2(dw[i].Y, dw[i].X);
        return n;
    }

    public void ClipCubic(ReadOnlySpan<Vector2> src)
    {
        Count = 0;
        float minY = float.MaxValue, maxY = float.MinValue;
        for (int i = 0; i < 4; i++)
        {
            minY = MathF.Min(minY, src[i].Y);
            maxY = MathF.Max(maxY, src[i].Y);
        }
        if (!(maxY > _t && minY < _b))
            return;
        Span<Vector2> monoY = stackalloc Vector2[10];
        Span<Vector2> monoX = stackalloc Vector2[10];
        int countY = Geom.ChopCubicAtYExtrema(src, monoY);
        for (int y = 0; y <= countY; y++)
        {
            int countX = ChopCubicAtXExtrema(monoY.Slice(y * 3, 4), monoX);
            for (int x = 0; x <= countX; x++)
                ClipMonoCubic(monoX.Slice(x * 3, 4));
        }
    }

    /// <summary>t where the monotonic cubic coordinate (0 = x, 1 = y) reaches target (bisection).</summary>
    private static float MonoCubicT(ReadOnlySpan<Vector2> p, float target, bool useY)
    {
        float lo = 0, hi = 1;
        bool increasing = useY ? p[3].Y >= p[0].Y : p[3].X >= p[0].X;
        for (int it = 0; it < 30; it++)
        {
            float mid = (lo + hi) * 0.5f;
            var v = Geom.EvalCubic(p, mid);
            float c = useY ? v.Y : v.X;
            if ((c < target) == increasing)
                lo = mid;
            else
                hi = mid;
        }
        return (lo + hi) * 0.5f;
    }

    private void ChopCubicInY(Span<Vector2> pts)
    {
        Span<Vector2> tmp = stackalloc Vector2[7];
        if (pts[0].Y < _t)
        {
            Geom.ChopCubicAt(pts, tmp, MonoCubicT(pts, _t, true));
            tmp[3].Y = _t;
            if (tmp[4].Y < _t)
                tmp[4].Y = _t;
            if (tmp[5].Y < _t)
                tmp[5].Y = _t;
            pts[0] = tmp[3];
            pts[1] = tmp[4];
            pts[2] = tmp[5];
        }
        if (pts[3].Y > _b)
        {
            Geom.ChopCubicAt(pts, tmp, MonoCubicT(pts, _b, true));
            tmp[3].Y = _b;
            if (tmp[1].Y > _b)
                tmp[1].Y = _b;
            if (tmp[2].Y > _b)
                tmp[2].Y = _b;
            pts[1] = tmp[1];
            pts[2] = tmp[2];
            pts[3] = tmp[3];
        }
    }

    private void ClipMonoCubic(ReadOnlySpan<Vector2> src)
    {
        Span<Vector2> pts = stackalloc Vector2[4];
        bool reverse = SortIncreasingY(pts, src, 4);
        if (pts[3].Y <= _t || pts[0].Y >= _b)
            return;
        ChopCubicInY(pts);
        if (pts[0].X > pts[3].X)
        {
            (pts[0], pts[3]) = (pts[3], pts[0]);
            (pts[1], pts[2]) = (pts[2], pts[1]);
            reverse = !reverse;
        }
        if (pts[3].X <= _l)
        {
            AppendVLine(_l, pts[0].Y, pts[3].Y, reverse);
            return;
        }
        if (pts[0].X >= _r)
        {
            AppendVLine(_r, pts[0].Y, pts[3].Y, reverse);
            return;
        }
        Span<Vector2> tmp = stackalloc Vector2[7];
        if (pts[0].X < _l)
        {
            Geom.ChopCubicAt(pts, tmp, MonoCubicT(pts, _l, false));
            AppendVLine(_l, tmp[0].Y, tmp[3].Y, reverse);
            tmp[3].X = _l;
            if (tmp[4].X < _l)
                tmp[4].X = _l;
            pts[0] = tmp[3];
            pts[1] = tmp[4];
            pts[2] = tmp[5];
        }
        if (pts[3].X > _r)
        {
            Geom.ChopCubicAt(pts, tmp, MonoCubicT(pts, _r, false));
            tmp[3].X = _r;
            if (tmp[2].X > _r)
                tmp[2].X = _r;
            AppendCubic(tmp[..4], reverse);
            AppendVLine(_r, tmp[3].Y, tmp[6].Y, reverse);
        }
        else
            AppendCubic(pts, reverse);
    }
}

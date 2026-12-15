using System.Numerics;

namespace BdvEngine.CanvasRaster;

/// <summary>
/// The HTML canvas path operations with Blink/Skia semantics (CanvasPath.cc + SkPath::arcTo), appending to a
/// <see cref="PathData"/>. Every emitted point is mapped by <c>m</c> (the CTM for the context's current path,
/// identity for a <see cref="CanvasPath"/>). JS doubles are narrowed to float first, as Blink does.
/// </summary>
internal static class PathOps
{
    private const float TwoPi = 2 * MathF.PI;

    private static bool Finite(params double[] v)
    {
        foreach (var d in v)
        if (!double.IsFinite(d))
            return false;
        return true;
    }
    private static float F(double d) => (float)Math.Clamp(d, float.MinValue, float.MaxValue);

    public static void MoveTo(PathData p, in Affine m, double x, double y)
    {
        if (!Finite(x, y))
            return;
        p.MoveTo(m.MapF(new Vector2(F(x), F(y))));
    }

    public static void LineTo(PathData p, in Affine m, double x, double y)
    {
        if (!Finite(x, y))
            return;
        var pt = m.MapF(new Vector2(F(x), F(y)));
        if (!p.HasCurrentPoint)
            p.MoveTo(pt);
        p.LineTo(pt);
    }

    /// <summary>Blink's private LineTo: move-to when there is no current point.</summary>
    private static void LineToDev(PathData p, Vector2 dev)
    {
        if (!p.HasCurrentPoint)
            p.MoveTo(dev);
        else
            p.LineTo(dev);
    }

    public static void QuadTo(PathData p, in Affine m, double cpx, double cpy, double x, double y)
    {
        if (!Finite(cpx, cpy, x, y))
            return;
        var c = m.MapF(new Vector2(F(cpx), F(cpy)));
        if (!p.HasCurrentPoint)
            p.MoveTo(c);
        p.QuadTo(c, m.MapF(new Vector2(F(x), F(y))));
    }

    public static void CubicTo(PathData p, in Affine m, double c1x, double c1y, double c2x, double c2y, double x, double y)
    {
        if (!Finite(c1x, c1y, c2x, c2y, x, y))
            return;
        var c1 = m.MapF(new Vector2(F(c1x), F(c1y)));
        if (!p.HasCurrentPoint)
            p.MoveTo(c1);
        p.CubicTo(c1, m.MapF(new Vector2(F(c2x), F(c2y))), m.MapF(new Vector2(F(x), F(y))));
    }

    public static void ClosePath(PathData p)
    {
        if (!p.IsEmpty)
            p.Close();
    }

    public static void Rect(PathData p, in Affine m, double x, double y, double w, double h)
    {
        if (!Finite(x, y, w, h))
            return;
        float l = F(x), t = F(y), r = F(x + w), b = F(y + h);
        // SkPath::addRect(kCW, start 0): (L,T) (R,T) (R,B) (L,B) close
        p.MoveTo(m.MapF(new Vector2(l, t)));
        p.LineTo(m.MapF(new Vector2(r, t)));
        p.LineTo(m.MapF(new Vector2(r, b)));
        p.LineTo(m.MapF(new Vector2(l, b)));
        p.Close();
    }

    public static void Arc(PathData p, in Affine m, double dx, double dy, double dr, double ds, double de, bool anticlockwise)
    {
        if (!Finite(dx, dy, dr, ds, de))
            return;
        float x = F(dx), y = F(dy), radius = F(dr), start = F(ds), end = F(de);
        if (radius < 0)
            throw new ArgumentOutOfRangeException(nameof(dr), "IndexSizeError: The radius provided is negative.");
        if (radius == 0 || start == end)
        {
            LineToDev(p, m.MapF(new Vector2(x + radius * MathF.Cos(start), y + radius * MathF.Sin(start))));
            return;
        }
        Canonicalize(ref start, ref end);
        float adjEnd = AdjustEndAngle(start, end, anticlockwise);
        AddEllipse(p, m, x, y, radius, radius, start, adjEnd);
    }

    public static void Ellipse(PathData p, in Affine m, double dx, double dy, double drx, double dry, double drot, double ds, double de, bool anticlockwise)
    {
        if (!Finite(dx, dy, drx, dry, drot, ds, de))
            return;
        float x = F(dx), y = F(dy), rx = F(drx), ry = F(dry), rot = F(drot), start = F(ds), end = F(de);
        if (rx < 0 || ry < 0)
            throw new ArgumentOutOfRangeException(nameof(drx), "IndexSizeError: The radius provided is negative.");
        if (rx == 0 || ry == 0 || start == end)
        {
            // degenerate: line to the start point of the (rotated) ellipse
            float cx = rx * MathF.Cos(start), cy = ry * MathF.Sin(start);
            float cr = MathF.Cos(rot), sr = MathF.Sin(rot);
            LineToDev(p, m.MapF(new Vector2(x + cx * cr - cy * sr, y + cx * sr + cy * cr)));
            return;
        }
        Canonicalize(ref start, ref end);
        float adjEnd = AdjustEndAngle(start, end, anticlockwise);
        if (rot == 0)
        {
            AddEllipse(p, m, x, y, rx, ry, start, adjEnd);
            return;
        }
        // Blink transforms the path into the ellipse frame and back; we map the arc's points instead.
        double c = Math.Cos(rot), s = Math.Sin(rot);
        var local = new Affine(c, s, -s, c, x, y);
        AddEllipse(p, m.Multiply(local), 0, 0, rx, ry, start, adjEnd);
    }

    private static void Canonicalize(ref float start, ref float end)
    {
        float ns = start % TwoPi;   // fmodf
        if (ns < 0)
        {
            ns += TwoPi;
            if (ns >= TwoPi)
                ns -= TwoPi;
        }
        float delta = ns - start;
        start = ns;
        end += delta;
    }

    private static float AdjustEndAngle(float start, float end, bool anticlockwise)
    {
        float ne = end;
        if (!anticlockwise && end - start >= TwoPi)
            ne = start + TwoPi;
        else if (anticlockwise && start - end >= TwoPi)
            ne = start - TwoPi;
        else if (!anticlockwise && start > end)
            ne = start + (TwoPi - (start - end) % TwoPi);
        else if (anticlockwise && start < end)
            ne = start - (TwoPi - (end - start) % TwoPi);
        return ne;
    }

    /// <summary>blink::Path::AddEllipse (no rotation): one or two SkPath::arcTo calls on the oval.</summary>
    private static void AddEllipse(PathData p, in Affine m, float x, float y, float rx, float ry, float startRad, float endRad)
    {
        float sweepDeg = Geom.RadToDeg(endRad - startRad);
        float startDeg = Geom.RadToDeg(startRad);
        float l = x - rx, t = y - ry, r = x + rx, b = y + ry;
        if (NearlyEqual(sweepDeg, 360f))
        {
            ArcTo(p, m, l, t, r, b, startDeg, 180f, false);
            ArcTo(p, m, l, t, r, b, startDeg + 180f, 180f, false);
            return;
        }
        if (NearlyEqual(sweepDeg, -360f))
        {
            ArcTo(p, m, l, t, r, b, startDeg, -180f, false);
            ArcTo(p, m, l, t, r, b, startDeg - 180f, -180f, false);
            return;
        }
        ArcTo(p, m, l, t, r, b, startDeg, sweepDeg, false);
    }

    private static bool NearlyEqual(float a, float b, float tol = Geom.NearlyZero) => MathF.Abs(a - b) <= tol;

    /// <summary>SkPath::arcTo(oval, startAngle°, sweepAngle°, forceMoveTo), points mapped by m.</summary>
    public static void ArcTo(PathData p, in Affine m, float l, float t, float r, float b, float startAngle, float sweepAngle, bool forceMoveTo)
    {
        if (r - l < 0 || b - t < 0)
            return;
        if (p.VerbCount == 0)
            forceMoveTo = true;
        float cx = (l + r) * 0.5f, cy = (t + b) * 0.5f, hw = (r - l) * 0.5f, hh = (b - t) * 0.5f;

        void AddPt(PathData path, in Affine mm, Vector2 local, bool force)
        {
            var dev = mm.MapF(local);
            if (force)
            {
                path.MoveTo(dev);
                return;
            }
            if (!path.HasCurrentPoint || !NearlyEqual(path.LastPoint.X, dev.X) || !NearlyEqual(path.LastPoint.Y, dev.Y))
                path.LineTo(dev);
        }

        // arc_is_lone_point
        if (sweepAngle == 0 && (startAngle == 0 || startAngle == 360))
        {
            AddPt(p, m, new Vector2(r, cy), forceMoveTo);
            return;
        }
        if (r - l == 0 && b - t == 0)
        {
            AddPt(p, m, new Vector2(r, t), forceMoveTo);
            return;
        }

        float startRad = Geom.DegToRad(startAngle), stopRad = Geom.DegToRad(startAngle + sweepAngle);
        var startV = new Vector2(Geom.CosSnapToZero(startRad), Geom.SinSnapToZero(startRad));
        var stopV = new Vector2(Geom.CosSnapToZero(stopRad), Geom.SinSnapToZero(stopRad));
        if (startV == stopV)
        {
            float sw = MathF.Abs(sweepAngle);
            if (sw < 360 && sw > 359)
            {
                float deltaRad = MathF.CopySign(1f / 512, sweepAngle);
                do
                {
                    stopRad -= deltaRad;
                    stopV = new Vector2(Geom.CosSnapToZero(stopRad), Geom.SinSnapToZero(stopRad));
                } while (startV == stopV);
            }
        }
        bool ccw = !(sweepAngle > 0);
        if (startV == stopV)
        {
            float endAngle = Geom.DegToRad(startAngle + sweepAngle);
            AddPt(p, m, new Vector2(cx + hw * MathF.Cos(endAngle), cy + hh * MathF.Sin(endAngle)), forceMoveTo);
            return;
        }
        Span<Geom.Conic> conics = stackalloc Geom.Conic[5];
        int count = Geom.BuildUnitArc(startV, stopV, ccw, hw, 0, 0, hh, cx, cy, conics);
        if (count > 0)
        {
            AddPt(p, m, conics[0].P0, forceMoveTo);
            for (int i = 0; i < count; i++)
                p.ConicTo(m.MapF(conics[i].P1), m.MapF(conics[i].P2), conics[i].W);
        }
        else
        {
            AddPt(p, m, new Vector2(hw * stopV.X + cx, hh * stopV.Y + cy), forceMoveTo);
        }
    }

    /// <summary>Canvas arcTo(x1, y1, x2, y2, r) → SkPath::arcTo tangent form.</summary>
    public static void ArcToTangent(PathData p, in Affine m, double dx1, double dy1, double dx2, double dy2, double dr)
    {
        if (!Finite(dx1, dy1, dx2, dy2, dr))
            return;
        float x1 = F(dx1), y1 = F(dy1), x2 = F(dx2), y2 = F(dy2), r = F(dr);
        if (r < 0)
            throw new ArgumentOutOfRangeException(nameof(dr), "IndexSizeError: The radius provided is negative.");
        var p1d = m.MapF(new Vector2(x1, y1));
        if (!p.HasCurrentPoint)
        {
            p.MoveTo(p1d);
            return;
        }
        // Blink compares in user space; the current point is stored in device space here, so map back.
        var inv = m.Invert();
        var cur = inv.MapF(p.LastPoint);
        if (new Vector2(x1, y1) == cur || (x1 == x2 && y1 == y2) || r == 0)
        {
            LineToDev(p, p1d);
            return;
        }
        // SkPath::arcTo(x1,y1,x2,y2,radius) in user space
        double bx = x1 - cur.X, by = y1 - cur.Y, bl = Math.Sqrt(bx * bx + by * by);
        double ax = x2 - x1, ay = y2 - y1, al = Math.Sqrt(ax * ax + ay * ay);
        bx /= bl;
        by /= bl;
        ax /= al;
        ay /= al;
        double cosh = bx * ax + by * ay, sinh = bx * ay - by * ax;
        if (!double.IsFinite(bx) || !double.IsFinite(by) || !double.IsFinite(ax) || !double.IsFinite(ay) || Geom.NearlyZeroF((float)sinh))
        {
            p.LineTo(p1d);
            return;
        }
        float dist = MathF.Abs((float)(r * (1 - cosh) / sinh));
        float xx = x1 - dist * (float)bx, yy = y1 - dist * (float)by;
        var after = new Vector2((float)ax, (float)ay);
        Geom.SetLength(ref after, dist);
        p.LineTo(m.MapF(new Vector2(xx, yy)));
        float weight = MathF.Sqrt((float)(0.5 + cosh * 0.5));
        p.ConicTo(p1d, m.MapF(new Vector2(x1 + after.X, y1 + after.Y)), weight);
    }

    /// <summary>roundRect(x, y, w, h, radii) per the HTML spec (radii: 1–4 numbers or (rx, ry) pairs).</summary>
    public static void RoundRect(PathData p, in Affine m, double x, double y, double w, double h, ReadOnlySpan<(double rx, double ry)> radii)
    {
        if (!Finite(x, y, w, h))
            return;
        if (radii.Length < 1 || radii.Length > 4)
            throw new ArgumentOutOfRangeException(nameof(radii), "RangeError: radii must have 1 to 4 elements.");
        foreach (var rr in radii)
        {
            if (!Finite(rr.rx, rr.ry))
                return;
            if (rr.rx < 0 || rr.ry < 0)
                throw new ArgumentOutOfRangeException(nameof(radii), "RangeError: radius is negative.");
        }
        (double rx, double ry) ul, ur, lr, ll;
        switch (radii.Length)
        {
            case 4:
                ul = radii[0];
                ur = radii[1];
                lr = radii[2];
                ll = radii[3];
                break;
            case 3:
                ul = radii[0];
                ur = ll = radii[1];
                lr = radii[2];
                break;
            case 2:
                ul = lr = radii[0];
                ur = ll = radii[1];
                break;
            default:
                ul = ur = lr = ll = radii[0];
                break;
        }
        // Corner constraint scaling.
        double top = ul.rx + ur.rx, right = ur.ry + lr.ry, bottom = lr.rx + ll.rx, left = ul.ry + ll.ry;
        double scale = Math.Min(Math.Min(Math.Abs(w) / Math.Max(top, 1e-300), Math.Abs(h) / Math.Max(right, 1e-300)),
                                Math.Min(Math.Abs(w) / Math.Max(bottom, 1e-300), Math.Abs(h) / Math.Max(left, 1e-300)));
        if (scale < 1)
        {
            ul = (ul.rx * scale, ul.ry * scale);
            ur = (ur.rx * scale, ur.ry * scale);
            lr = (lr.rx * scale, lr.ry * scale);
            ll = (ll.rx * scale, ll.ry * scale);
        }
        // Negative width/height flip the corners (spec: "If w is negative ... swap").
        if (w < 0)
        {
            x += w;
            w = -w;
            (ul, ur) = (ur, ul);
            (ll, lr) = (lr, ll);
        }
        if (h < 0)
        {
            y += h;
            h = -h;
            (ul, ll) = (ll, ul);
            (ur, lr) = (lr, ur);
        }
        float X = F(x), Y = F(y), W = F(w), H = F(h);
        const float k = Geom.Root2Over2;
        var mm = m;
        Vector2 P(double px, double py) => mm.MapF(new Vector2(F(px), F(py)));
        p.MoveTo(P(X + ul.rx, Y));
        p.LineTo(P(X + W - ur.rx, Y));
        if (ur.rx > 0 || ur.ry > 0)
            p.ConicTo(P(X + W, Y), P(X + W, Y + ur.ry), k);
        p.LineTo(P(X + W, Y + H - lr.ry));
        if (lr.rx > 0 || lr.ry > 0)
            p.ConicTo(P(X + W, Y + H), P(X + W - lr.rx, Y + H), k);
        p.LineTo(P(X + ll.rx, Y + H));
        if (ll.rx > 0 || ll.ry > 0)
            p.ConicTo(P(X, Y + H), P(X, Y + H - ll.ry), k);
        p.LineTo(P(X, Y + ul.ry));
        if (ul.rx > 0 || ul.ry > 0)
            p.ConicTo(P(X, Y), P(X + ul.rx, Y), k);
        p.Close();
        p.MoveTo(P(X, Y));
    }
}

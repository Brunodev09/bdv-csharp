using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A 2D path built pen-style — <c>MoveTo / LineTo / QuadraticCurveTo / BezierCurveTo / Arc /
/// SplineThru</c> — exactly like three.js <c>Path</c> (and canvas). Used for lathe profiles and as
/// the holes of a <see cref="Shape"/>. Named <c>Path2D</c> so it never collides with
/// <c>System.IO.Path</c>.
/// </summary>
public class Path2D : Curve2
{
    /// <summary>The segments, in drawing order.</summary>
    public List<Curve2> Curves { get; } = new();
    /// <summary>Where the pen is.</summary>
    public Vector2 CurrentPoint
    {
        get; set;
    }
    /// <summary>Close the outline automatically in <see cref="GetPoints"/>.</summary>
    public bool AutoClose
    {
        get; set;
    }

    public Path2D()
    {
    }

    /// <summary>A polyline through <paramref name="points"/> (three.js <c>new Path(points)</c>).</summary>
    public Path2D(IEnumerable<Vector2> points) => SetFromPoints(points);

    public Path2D SetFromPoints(IEnumerable<Vector2> points)
    {
        bool first = true;
        foreach (var p in points)
        {
            if (first)
            {
                MoveTo(p.X, p.Y);
                first = false;
            }
            else
                LineTo(p.X, p.Y);
        }
        return this;
    }

    public Path2D MoveTo(float x, float y)
    {
        CurrentPoint = new Vector2(x, y);
        return this;
    }

    public Path2D LineTo(float x, float y)
    {
        Push(new LineCurve2(CurrentPoint, new Vector2(x, y)));
        CurrentPoint = new Vector2(x, y);
        return this;
    }

    public Path2D QuadraticCurveTo(float cpx, float cpy, float x, float y)
    {
        Push(new QuadraticBezierCurve2(CurrentPoint, new Vector2(cpx, cpy), new Vector2(x, y)));
        CurrentPoint = new Vector2(x, y);
        return this;
    }

    public Path2D BezierCurveTo(float cp1x, float cp1y, float cp2x, float cp2y, float x, float y)
    {
        Push(new CubicBezierCurve2(CurrentPoint, new Vector2(cp1x, cp1y), new Vector2(cp2x, cp2y), new Vector2(x, y)));
        CurrentPoint = new Vector2(x, y);
        return this;
    }

    /// <summary>Smooth spline from the current point through <paramref name="points"/>.</summary>
    public Path2D SplineThru(IEnumerable<Vector2> points)
    {
        var pts = new List<Vector2> { CurrentPoint };
        pts.AddRange(points);
        Push(new SplineCurve2(pts));
        CurrentPoint = pts[^1];
        return this;
    }

    /// <summary>Arc centred RELATIVE to the current point (three.js semantics).</summary>
    public Path2D Arc(float x, float y, float radius, float startAngle, float endAngle, bool clockwise = false)
        => AbsEllipse(x + CurrentPoint.X, y + CurrentPoint.Y, radius, radius, startAngle, endAngle, clockwise);

    /// <summary>Arc centred at absolute (x, y). A line joins the pen to the arc's start if needed.</summary>
    public Path2D AbsArc(float x, float y, float radius, float startAngle, float endAngle, bool clockwise = false)
        => AbsEllipse(x, y, radius, radius, startAngle, endAngle, clockwise);

    /// <summary>Elliptical arc centred RELATIVE to the current point.</summary>
    public Path2D Ellipse(float x, float y, float xRadius, float yRadius, float startAngle, float endAngle, bool clockwise = false, float rotation = 0)
        => AbsEllipse(x + CurrentPoint.X, y + CurrentPoint.Y, xRadius, yRadius, startAngle, endAngle, clockwise, rotation);

    /// <summary>Elliptical arc centred at absolute (x, y).</summary>
    public Path2D AbsEllipse(float x, float y, float xRadius, float yRadius, float startAngle, float endAngle, bool clockwise = false, float rotation = 0)
    {
        var curve = new EllipseCurve(x, y, xRadius, yRadius, startAngle, endAngle, clockwise, rotation);
        if (Curves.Count > 0)
        {
            var first = curve.GetPoint(0);
            if (first != CurrentPoint)
                LineTo(first.X, first.Y);
        }
        Push(curve);
        CurrentPoint = curve.GetPoint(1);
        return this;
    }

    /// <summary>Close the outline with a line back to its first point.</summary>
    public Path2D ClosePath()
    {
        if (Curves.Count == 0)
            return this;
        var start = Curves[0].GetPoint(0);
        var end = Curves[^1].GetPoint(1);
        if (start != end)
            LineTo(start.X, start.Y);
        return this;
    }

    private void Push(Curve2 c)
    {
        Curves.Add(c);
        UpdateArcLengths();
        _cum = null;
    }

    /// <summary>
    /// Outline points (three.js <c>CurvePath.getPoints</c>): each curve contributes
    /// <paramref name="divisions"/> segments — ellipses 2×, lines 1, splines × their point count —
    /// with consecutive duplicates removed.
    /// </summary>
    public override List<Vector2> GetPoints(int divisions = 12)
    {
        var pts = new List<Vector2>();
        bool has = false;
        Vector2 last = default;
        foreach (var c in Curves)
        {
            int res = c switch
            {
                EllipseCurve => divisions * 2,
                LineCurve2 => 1,
                SplineCurve2 s => divisions * s.Points.Count,
                _ => divisions,
            };
            foreach (var p in c.GetPoints(res))
            {
                if (has && p == last)
                    continue;
                pts.Add(p);
                last = p;
                has = true;
            }
        }
        if (AutoClose && pts.Count > 1 && pts[^1] != pts[0])
            pts.Add(pts[0]);
        return pts;
    }

    private float[]? _cum;

    /// <summary>Point at t along the whole path, by length (three.js <c>CurvePath.getPoint</c>).</summary>
    public override Vector2 GetPoint(float t)
    {
        if (Curves.Count == 0)
            return CurrentPoint;
        if (_cum == null || _cum.Length != Curves.Count)
        {
            _cum = new float[Curves.Count];
            float s = 0;
            for (int i = 0; i < Curves.Count; i++)
            {
                s += Curves[i].GetLength();
                _cum[i] = s;
            }
        }
        float d = t * _cum[^1];
        for (int i = 0; i < _cum.Length; i++)
        {
            if (_cum[i] >= d)
            {
                float start = i == 0 ? 0 : _cum[i - 1], len = _cum[i] - start;
                return Curves[i].GetPointAt(len <= 0 ? 0 : (d - start) / len);
            }
        }
        return Curves[^1].GetPoint(1);
    }

    public override float GetLength()
    {
        float s = 0;
        foreach (var c in Curves)
            s += c.GetLength();
        return s;
    }
}

/// <summary>
/// A closed 2D outline with optional holes (three.js <c>Shape</c>) — the input to
/// <see cref="Geometry.ShapeFill(Shape, int)"/> and <see cref="Geometry.Extrude"/>. Draw it with the
/// <see cref="Path2D"/> pen methods (counter-clockwise or clockwise, either works), add holes, extrude.
/// <code>
/// var s = Shape.RoundedRect(1, 0.6f, 0.1f).AddHole(Shape.Circle(0.15f));
/// var g = Geometry.Extrude(s, depth: 0.1f, bevelThickness: 0.02f, bevelSize: 0.02f);
/// </code>
/// </summary>
public class Shape : Path2D
{
    /// <summary>Hole outlines (any winding — they're normalised when triangulated).</summary>
    public List<Path2D> Holes { get; } = new();

    public Shape()
    {
    }
    public Shape(IEnumerable<Vector2> points) : base(points) { }

    /// <summary>Add a hole and return this shape (fluent).</summary>
    public Shape AddHole(Path2D hole)
    {
        Holes.Add(hole);
        return this;
    }

    /// <summary>Outline and hole points at <paramref name="divisions"/> per curve.</summary>
    public (List<Vector2> Shape, List<List<Vector2>> Holes) ExtractPoints(int divisions = 12)
        => (GetPoints(divisions), Holes.Select(h => h.GetPoints(divisions)).ToList());

    // Fluent pen methods typed as Shape so chains keep access to Holes.
    public new Shape MoveTo(float x, float y)
    {
        base.MoveTo(x, y);
        return this;
    }
    public new Shape LineTo(float x, float y)
    {
        base.LineTo(x, y);
        return this;
    }
    public new Shape QuadraticCurveTo(float cpx, float cpy, float x, float y)
    {
        base.QuadraticCurveTo(cpx, cpy, x, y);
        return this;
    }
    public new Shape BezierCurveTo(float a, float b, float c, float d, float x, float y)
    {
        base.BezierCurveTo(a, b, c, d, x, y);
        return this;
    }
    public new Shape SplineThru(IEnumerable<Vector2> pts)
    {
        base.SplineThru(pts);
        return this;
    }
    public new Shape Arc(float x, float y, float r, float a0, float a1, bool cw = false)
    {
        base.Arc(x, y, r, a0, a1, cw);
        return this;
    }
    public new Shape AbsArc(float x, float y, float r, float a0, float a1, bool cw = false)
    {
        base.AbsArc(x, y, r, a0, a1, cw);
        return this;
    }
    public new Shape Ellipse(float x, float y, float rx, float ry, float a0, float a1, bool cw = false, float rot = 0)
    {
        base.Ellipse(x, y, rx, ry, a0, a1, cw, rot);
        return this;
    }
    public new Shape AbsEllipse(float x, float y, float rx, float ry, float a0, float a1, bool cw = false, float rot = 0)
    {
        base.AbsEllipse(x, y, rx, ry, a0, a1, cw, rot);
        return this;
    }
    public new Shape ClosePath()
    {
        base.ClosePath();
        return this;
    }

    // ── ready-made outlines ─────────────────────────────────────────────────────────────────

    /// <summary>Axis-aligned rectangle centred on (cx, cy).</summary>
    public static Shape Rect(float width, float height, float cx = 0, float cy = 0)
    {
        float hw = width / 2, hh = height / 2;
        return new Shape().MoveTo(cx - hw, cy - hh).LineTo(cx + hw, cy - hh).LineTo(cx + hw, cy + hh).LineTo(cx - hw, cy + hh).ClosePath();
    }

    /// <summary>Rectangle with rounded corners, centred on (cx, cy).</summary>
    public static Shape RoundedRect(float width, float height, float radius, float cx = 0, float cy = 0)
    {
        float hw = width / 2, hh = height / 2;
        radius = MathF.Max(0, MathF.Min(radius, MathF.Min(hw, hh)));
        if (radius <= 0)
            return Rect(width, height, cx, cy);
        float x0 = cx - hw, x1 = cx + hw, y0 = cy - hh, y1 = cy + hh;
        var s = new Shape().MoveTo(x0 + radius, y0);
        s.LineTo(x1 - radius, y0).AbsArc(x1 - radius, y0 + radius, radius, -MathF.PI / 2, 0);
        s.LineTo(x1, y1 - radius).AbsArc(x1 - radius, y1 - radius, radius, 0, MathF.PI / 2);
        s.LineTo(x0 + radius, y1).AbsArc(x0 + radius, y1 - radius, radius, MathF.PI / 2, MathF.PI);
        s.LineTo(x0, y0 + radius).AbsArc(x0 + radius, y0 + radius, radius, MathF.PI, MathF.PI * 1.5f);
        return s;
    }

    /// <summary>Full circle (an ellipse curve — sampled at 2×divisions when triangulated).</summary>
    public static Shape Circle(float radius, float cx = 0, float cy = 0)
        => new Shape().AbsArc(cx, cy, radius, 0, MathF.PI * 2);

    /// <summary>Closed polygon through the points.</summary>
    public static Shape Polygon(IEnumerable<Vector2> points) => (Shape)new Shape().SetFromPoints(points);

    /// <summary>Regular polygon with <paramref name="sides"/> sides.</summary>
    public static Shape RegularPolygon(int sides, float radius, float rotation = 0)
    {
        var pts = new List<Vector2>();
        for (int i = 0; i < sides; i++)
        {
            float a = rotation + i * MathF.PI * 2 / sides + MathF.PI / 2;
            pts.Add(new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius);
        }
        return Polygon(pts);
    }

    /// <summary>Star with <paramref name="points"/> tips.</summary>
    public static Shape Star(int points, float outerRadius, float innerRadius)
    {
        var pts = new List<Vector2>();
        for (int i = 0; i < points * 2; i++)
        {
            float a = i * MathF.PI / points + MathF.PI / 2;
            float r = i % 2 == 0 ? outerRadius : innerRadius;
            pts.Add(new Vector2(MathF.Cos(a), MathF.Sin(a)) * r);
        }
        return Polygon(pts);
    }
}

/// <summary>2D polygon helpers (three.js <c>ShapeUtils</c>).</summary>
public static class ShapeUtils
{
    /// <summary>Signed area — positive for counter-clockwise (Y-up).</summary>
    public static float Area(IReadOnlyList<Vector2> contour)
    {
        int n = contour.Count;
        double a = 0;
        for (int p = n - 1, q = 0; q < n; p = q++)
            a += (double)contour[p].X * contour[q].Y - (double)contour[q].X * contour[p].Y;
        return (float)(a * 0.5);
    }

    /// <summary>True when the contour winds clockwise (Y-up).</summary>
    public static bool IsClockWise(IReadOnlyList<Vector2> pts) => Area(pts) < 0;

    /// <summary>
    /// Triangulate an outline with holes (earcut). Returns triangle index triples into the
    /// concatenation [contour, hole0, hole1, ...]. Duplicate closing points are removed in place,
    /// as three.js does. Triangles come out counter-clockwise (facing +Z).
    /// </summary>
    public static List<int> TriangulateShape(List<Vector2> contour, List<List<Vector2>> holes)
    {
        RemoveDupEndPts(contour);
        foreach (var h in holes)
            RemoveDupEndPts(h);
        int total = contour.Count + holes.Sum(h => h.Count);
        var data = new double[total * 2];
        int k = 0;
        foreach (var p in contour)
        {
            data[k++] = p.X;
            data[k++] = p.Y;
        }
        var holeIdx = new int[holes.Count];
        int at = contour.Count;
        for (int i = 0; i < holes.Count; i++)
        {
            holeIdx[i] = at;
            at += holes[i].Count;
            foreach (var p in holes[i])
            {
                data[k++] = p.X;
                data[k++] = p.Y;
            }
        }
        var tris = Earcut.Triangulate(data, holeIdx);
        // Earcut's output orientation follows its own normalisation; enforce CCW (+Z) explicitly.
        for (int t = 0; t + 2 < tris.Count; t += 3)
        {
            double ax = data[tris[t] * 2], ay = data[tris[t] * 2 + 1];
            double bx = data[tris[t + 1] * 2], by = data[tris[t + 1] * 2 + 1];
            double cx = data[tris[t + 2] * 2], cy = data[tris[t + 2] * 2 + 1];
            if ((bx - ax) * (cy - ay) - (by - ay) * (cx - ax) < 0)
                (tris[t + 1], tris[t + 2]) = (tris[t + 2], tris[t + 1]);
        }
        return tris;
    }

    /// <summary>Drop a closing point equal to the first, and consecutive duplicates.</summary>
    public static void RemoveDupEndPts(List<Vector2> pts)
    {
        for (int i = pts.Count - 1; i > 0; i--)
            if (Vector2.DistanceSquared(pts[i], pts[i - 1]) < 1e-14f)
                pts.RemoveAt(i);
        while (pts.Count > 2 && Vector2.DistanceSquared(pts[^1], pts[0]) < 1e-14f)
            pts.RemoveAt(pts.Count - 1);
    }
}

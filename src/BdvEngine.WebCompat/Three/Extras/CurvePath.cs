using System.Dynamic;

namespace BdvEngine.Three;

/// <summary>three.js <c>CurvePath</c>: a sequence of connected curves treated as one curve (2D: <c>CurvePath&lt;Vector2&gt;</c>,
/// 3D: <c>CurvePath&lt;Vector3&gt;</c>).</summary>
public class CurvePath<T> : Curve<T> where T : class
{
    public List<Curve<T>> curves = new();
    public bool autoClose;
    public List<double>? cacheLengths;

    public CurvePath()
    {
        type = "CurvePath";
    }

    public void add(Curve<T> curve) => curves.Add(curve);

    /// <summary>Adds a line from the last point back to the first when they differ.</summary>
    public CurvePath<T> closePath()
    {
        var startPoint = curves[0].getPoint(0);
        var endPoint = curves[curves.Count - 1].getPoint(1);
        if (!CurveVec<T>.Equal(startPoint, endPoint))
        {
            Curve<T> line = CurveVec<T>.Is2
                ? (Curve<T>)(object)new LineCurve((Vector2)(object)endPoint, (Vector2)(object)startPoint)
                : (Curve<T>)(object)new LineCurve3((Vector3)(object)endPoint, (Vector3)(object)startPoint);
            curves.Add(line);
        }
        return this;
    }

    public override T getPoint(double t, T? optionalTarget = null)
    {
        double d = t * getLength();
        var curveLengths = getCurveLengths();
        int i = 0;
        while (i < curveLengths.Count)
        {
            if (curveLengths[i] >= d)
            {
                double diff = curveLengths[i] - d;
                var curve = curves[i];
                double segmentLength = curve.getLength();
                double u = segmentLength == 0 ? 0 : 1 - diff / segmentLength;
                return curve.getPointAt(u, optionalTarget);
            }
            i++;
        }
        return null!;   // three returns null (t > 1 or no curves)
    }

    public override double getLength()
    {
        var lens = getCurveLengths();
        return lens.Count == 0 ? double.NaN : lens[lens.Count - 1];   // JS: undefined → NaN
    }

    public override void updateArcLengths()
    {
        needsUpdate = true;
        cacheLengths = null;
        getCurveLengths();
    }

    /// <summary>Cumulative lengths of the curves (cached; recomputed when the curve count changes).</summary>
    public List<double> getCurveLengths()
    {
        if (cacheLengths != null && cacheLengths.Count == curves.Count)
            return cacheLengths;
        var lengths = new List<double>();
        double sums = 0;
        for (int i = 0, l = curves.Count; i < l; i++)
        {
            sums += curves[i].getLength();
            lengths.Add(sums);
        }
        cacheLengths = lengths;
        return lengths;
    }

    public override List<T> getSpacedPoints(double? divisions = null)
    {
        double n = divisions ?? 40;
        var points = new List<T>();
        for (int i = 0; i <= n; i++)
            points.Add(getPoint(i / n));
        if (autoClose)
            points.Add(points[0]);
        return points;
    }

    public override List<T> getPoints(double? divisions = null)
    {
        double n = divisions ?? 12;
        var points = new List<T>();
        T? last = null;
        for (int i = 0; i < curves.Count; i++)
        {
            var curve = curves[i];
            double resolution = curve is EllipseCurve ? n * 2
                : (curve is LineCurve || curve is LineCurve3) ? 1
                : curve is SplineCurve sc ? n * sc.points.Count
                : n;
            var pts = curve.getPoints(resolution);
            for (int j = 0; j < pts.Count; j++)
            {
                var point = pts[j];
                if (last != null && CurveVec<T>.Equal(last, point))
                    continue;   // no consecutive duplicates
                points.Add(point);
                last = point;
            }
        }
        if (autoClose && points.Count > 1 && !CurveVec<T>.Equal(points[points.Count - 1], points[0]))
            points.Add(points[0]);
        return points;
    }

    public override Curve<T> copy(Curve<T> source)
    {
        base.copy(source);
        if (source is CurvePath<T> s)
        {
            curves = new List<Curve<T>>();
            foreach (var c in s.curves)
                curves.Add(c.clone());
            autoClose = s.autoClose;
        }
        return this;
    }
}

/// <summary>three.js <c>Path</c>: a 2D path with a pen API (<c>moveTo</c>, <c>lineTo</c>, curves, arcs).</summary>
public class Path : CurvePath<Vector2>
{
    public Vector2 currentPoint = new();

    public Path(IList<Vector2>? points = null)
    {
        type = "Path";
        if (points != null)
            setFromPoints(points);
    }

    public Path setFromPoints(IList<Vector2> points)
    {
        moveTo(points[0].x, points[0].y);
        for (int i = 1, l = points.Count; i < l; i++)
            lineTo(points[i].x, points[i].y);
        return this;
    }

    public Path moveTo(double x, double y)
    {
        currentPoint.set(x, y);
        return this;
    }

    public Path lineTo(double x, double y)
    {
        var curve = new LineCurve(currentPoint.clone(), new Vector2(x, y));
        curves.Add(curve);
        currentPoint.set(x, y);
        return this;
    }

    public Path quadraticCurveTo(double aCPx, double aCPy, double aX, double aY)
    {
        var curve = new QuadraticBezierCurve(currentPoint.clone(), new Vector2(aCPx, aCPy), new Vector2(aX, aY));
        curves.Add(curve);
        currentPoint.set(aX, aY);
        return this;
    }

    public Path bezierCurveTo(double aCP1x, double aCP1y, double aCP2x, double aCP2y, double aX, double aY)
    {
        var curve = new CubicBezierCurve(currentPoint.clone(), new Vector2(aCP1x, aCP1y), new Vector2(aCP2x, aCP2y), new Vector2(aX, aY));
        curves.Add(curve);
        currentPoint.set(aX, aY);
        return this;
    }

    public Path splineThru(IList<Vector2> pts)
    {
        var npts = new List<Vector2> { currentPoint.clone() };
        npts.AddRange(pts);
        var curve = new SplineCurve(npts);
        curves.Add(curve);
        currentPoint.copy(pts[pts.Count - 1]);
        return this;
    }

    public Path arc(double aX, double aY, double aRadius, double aStartAngle, double aEndAngle, bool aClockwise = false)
    {
        double x0 = currentPoint.x, y0 = currentPoint.y;
        absarc(aX + x0, aY + y0, aRadius, aStartAngle, aEndAngle, aClockwise);
        return this;
    }

    public Path absarc(double aX, double aY, double aRadius, double aStartAngle, double aEndAngle, bool aClockwise = false)
    {
        absellipse(aX, aY, aRadius, aRadius, aStartAngle, aEndAngle, aClockwise);
        return this;
    }

    public Path ellipse(double aX, double aY, double xRadius, double yRadius, double aStartAngle, double aEndAngle, bool aClockwise = false, double aRotation = 0)
    {
        double x0 = currentPoint.x, y0 = currentPoint.y;
        absellipse(aX + x0, aY + y0, xRadius, yRadius, aStartAngle, aEndAngle, aClockwise, aRotation);
        return this;
    }

    public Path absellipse(double aX, double aY, double xRadius, double yRadius, double aStartAngle, double aEndAngle, bool aClockwise = false, double aRotation = 0)
    {
        var curve = new EllipseCurve(aX, aY, xRadius, yRadius, aStartAngle, aEndAngle, aClockwise, aRotation);
        if (curves.Count > 0)
        {
            var firstPoint = curve.getPoint(0);
            if (!firstPoint.equals(currentPoint))
                lineTo(firstPoint.x, firstPoint.y);
        }
        curves.Add(curve);
        var lastPoint = curve.getPoint(1);
        currentPoint.copy(lastPoint);
        return this;
    }

    public override Curve<Vector2> copy(Curve<Vector2> source)
    {
        base.copy(source);
        if (source is Path p)
            currentPoint.copy(p.currentPoint);
        return this;
    }
}

/// <summary>three.js <c>Shape</c>: a closed 2D <see cref="Path"/> with optional <see cref="holes"/>.</summary>
public class Shape : Path
{
    public string uuid = MathUtils.generateUUID();
    public List<Path> holes = new();

    public Shape(IList<Vector2>? points = null) : base(points) { type = "Shape"; }

    public List<List<Vector2>> getPointsHoles(double? divisions = null)
    {
        var holesPts = new List<List<Vector2>>();
        for (int i = 0, l = holes.Count; i < l; i++)
            holesPts.Add(holes[i].getPoints(divisions));
        return holesPts;
    }

    /// <summary>three's <c>{ shape, holes }</c>.</summary>
    public (List<Vector2> shape, List<List<Vector2>> holes) extractPoints(double? divisions = null) => (getPoints(divisions), getPointsHoles(divisions));

    public override Curve<Vector2> copy(Curve<Vector2> source)
    {
        base.copy(source);
        if (source is Shape s)
        {
            holes = new List<Path>();
            foreach (var h in s.holes)
                holes.Add((Path)h.clone());
        }
        return this;
    }

    // Chainable pen API typed as Shape (so `Shape s = new Shape().moveTo(0, 0).lineTo(1, 0);` compiles as in JS).
    public new Shape setFromPoints(IList<Vector2> points)
    {
        base.setFromPoints(points);
        return this;
    }
    public new Shape moveTo(double x, double y)
    {
        base.moveTo(x, y);
        return this;
    }
    public new Shape lineTo(double x, double y)
    {
        base.lineTo(x, y);
        return this;
    }
    public new Shape quadraticCurveTo(double aCPx, double aCPy, double aX, double aY)
    {
        base.quadraticCurveTo(aCPx, aCPy, aX, aY);
        return this;
    }
    public new Shape bezierCurveTo(double aCP1x, double aCP1y, double aCP2x, double aCP2y, double aX, double aY)
    {
        base.bezierCurveTo(aCP1x, aCP1y, aCP2x, aCP2y, aX, aY);
        return this;
    }
    public new Shape splineThru(IList<Vector2> pts)
    {
        base.splineThru(pts);
        return this;
    }
    public new Shape arc(double aX, double aY, double aRadius, double aStartAngle, double aEndAngle, bool aClockwise = false)
    {
        base.arc(aX, aY, aRadius, aStartAngle, aEndAngle, aClockwise);
        return this;
    }
    public new Shape absarc(double aX, double aY, double aRadius, double aStartAngle, double aEndAngle, bool aClockwise = false)
    {
        base.absarc(aX, aY, aRadius, aStartAngle, aEndAngle, aClockwise);
        return this;
    }
    public new Shape ellipse(double aX, double aY, double xRadius, double yRadius, double aStartAngle, double aEndAngle, bool aClockwise = false, double aRotation = 0)
    {
        base.ellipse(aX, aY, xRadius, yRadius, aStartAngle, aEndAngle, aClockwise, aRotation);
        return this;
    }
    public new Shape absellipse(double aX, double aY, double xRadius, double yRadius, double aStartAngle, double aEndAngle, bool aClockwise = false, double aRotation = 0)
    {
        base.absellipse(aX, aY, xRadius, yRadius, aStartAngle, aEndAngle, aClockwise, aRotation);
        return this;
    }
}

/// <summary>three.js <c>ShapePath</c>: collects sub-paths (e.g. from an SVG/font) and turns them into <see cref="Shape"/>s
/// with holes (<see cref="toShapes"/>, fill rule from <c>userData.style.fillRule</c>: "nonzero" (default) or "evenodd").</summary>
public class ShapePath
{
    public string type = "ShapePath";
    public Color color = new();
    public List<Path> subPaths = new();
    public Path? currentPath;
    public dynamic userData = new ExpandoObject();

    public ShapePath moveTo(double x, double y)
    {
        currentPath = new Path();
        subPaths.Add(currentPath);
        currentPath.moveTo(x, y);
        return this;
    }
    public ShapePath lineTo(double x, double y)
    {
        currentPath!.lineTo(x, y);
        return this;
    }
    public ShapePath quadraticCurveTo(double aCPx, double aCPy, double aX, double aY)
    {
        currentPath!.quadraticCurveTo(aCPx, aCPy, aX, aY);
        return this;
    }
    public ShapePath bezierCurveTo(double aCP1x, double aCP1y, double aCP2x, double aCP2y, double aX, double aY)
    {
        currentPath!.bezierCurveTo(aCP1x, aCP1y, aCP2x, aCP2y, aX, aY);
        return this;
    }
    public ShapePath splineThru(IList<Vector2> pts)
    {
        currentPath!.splineThru(pts);
        return this;
    }

    private sealed class Entry
    {
        public Path subPath = null!;
        public List<Vector2> points = null!;
        public Box2 boundingBox = null!;
        public Vector2 interiorPoint = null!;
        public double absArea;
        public double winding;
        public Entry? container;
        public bool exclude;
        public string? role;
    }

    private static bool PointInPolygon(Vector2 p, List<Vector2> polygon)
    {
        bool inside = false;
        int n = polygon.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var a = polygon[i];
            var b = polygon[j];
            if ((a.y > p.y) != (b.y > p.y) && p.x < (b.x - a.x) * (p.y - a.y) / (b.y - a.y) + a.x)
                inside = !inside;
        }
        return inside;
    }

    private static Vector2 GetInteriorPoint(List<Vector2> polygon, Box2 boundingBox)
    {
        var point = boundingBox.getCenter(new Vector2());
        if (PointInPolygon(point, polygon))
            return point;
        double y = point.y;
        var intercepts = new List<double>();
        int n = polygon.Count;
        for (int i = 0; i < n; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % n];
            if ((a.y > y) != (b.y > y))
                intercepts.Add(a.x + (y - a.y) * (b.x - a.x) / (b.y - a.y));
        }
        if (intercepts.Count > 1)
        {
            intercepts = intercepts.OrderBy(v => v).ToList();
            point.x = (intercepts[0] + intercepts[1]) / 2;
        }
        return point;
    }

    private string FillRule()
    {
        object? style = null;
        if (userData is IDictionary<string, object?> d)
            d.TryGetValue("style", out style);
        object? rule = null;
        if (style is IDictionary<string, object?> sd)
            sd.TryGetValue("fillRule", out rule);
        else if (style != null)
            rule = style.GetType().GetProperty("fillRule")?.GetValue(style) ?? style.GetType().GetField("fillRule")?.GetValue(style);
        return rule as string is { Length: > 0 } s ? s : "nonzero";
    }

    /// <summary>Converts the sub-paths into shapes, classifying each closed sub-path as an outer contour or a hole by
    /// containment and the fill rule (three r186 algorithm). <paramref name="isCCW"/> is accepted for older call sites
    /// and ignored, as in three r186.</summary>
    public List<Shape> toShapes(bool isCCW = false)
    {
        string fillRule = FillRule();
        if (fillRule != "nonzero" && fillRule != "evenodd")
        {
            Console.Error.WriteLine("THREE.ShapePath: Fill-rule \"" + fillRule + "\" is not supported, falling back to \"nonzero\".");
            fillRule = "nonzero";
        }
        Func<double, bool> isInside = fillRule == "nonzero" ? (w => w != 0) : (w => (((int)w) & 1) != 0);
        var entries = new List<Entry>();
        foreach (var subPath in subPaths)
        {
            var points = subPath.getPoints();
            if (points.Count < 3)
                continue;
            double area = ShapeUtils.area(points);
            if (area == 0)
                continue;
            var boundingBox = new Box2();
            for (int i = 0; i < points.Count; i++)
                boundingBox.expandByPoint(points[i]);
            entries.Add(new Entry
            {
                subPath = subPath,
                points = points,
                boundingBox = boundingBox,
                interiorPoint = GetInteriorPoint(points, boundingBox),
                absArea = Math.Abs(area),
                winding = area < 0 ? -1 : 1,
            });
        }
        entries = entries.OrderByDescending(e => e.absArea).ToList();   // stable, like Array.prototype.sort
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            double containerWinding = 0;
            for (int j = i - 1; j >= 0; j--)
            {
                var candidate = entries[j];
                if (!candidate.boundingBox.containsBox(entry.boundingBox))
                    continue;
                if (!PointInPolygon(entry.interiorPoint, candidate.points))
                    continue;
                entry.container = candidate.exclude ? candidate.container : candidate;
                containerWinding = candidate.winding;
                entry.winding += containerWinding;
                break;
            }
            if (isInside(entry.winding) == isInside(containerWinding))
                entry.exclude = true;
        }
        foreach (var entry in entries)
        {
            if (entry.exclude)
                continue;
            entry.role = (entry.container == null || entry.container.role == "hole") ? "outer" : "hole";
        }
        var shapes = new List<Shape>();
        var shapeByEntry = new Dictionary<Entry, Shape>();
        foreach (var entry in entries)
        {
            if (entry.exclude || entry.role != "outer")
                continue;
            var shape = new Shape();
            shape.curves = entry.subPath.curves;
            shapes.Add(shape);
            shapeByEntry[entry] = shape;
        }
        foreach (var entry in entries)
        {
            if (entry.exclude || entry.role != "hole")
                continue;
            if (entry.container == null || !shapeByEntry.TryGetValue(entry.container, out var shape))
                continue;
            var hole = new Path();
            hole.curves = entry.subPath.curves;
            shape.holes.Add(hole);
        }
        return shapes;
    }
}

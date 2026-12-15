using System.Text.Json;
using BdvEngine.Three;
using Path = BdvEngine.Three.Path;   // System.IO.Path is imported implicitly

/// <summary>
/// Kit tests: every <see cref="GeoCases"/> geometry, the curve / shape / earcut samples and the noise samples are compared
/// with <c>geo_reference.json</c> written by <c>geo_ref.mjs</c> from three.js r186. Counts, groups, attribute names, index
/// values (sum and order-weighted sum) are exact; float attribute sums use a relative tolerance of 1e-6 (relative to the
/// sum of |values|); curve samples 1e-9; noise 1e-12. Also reports how many float attributes are bit-identical.
/// </summary>
public static class GeoTests
{
    static JsonElement? _ref;
    static int _attrTotal, _attrBitExact;
    static readonly List<string> _notBitExact = new();

    static JsonElement Ref
    {
        get
        {
            if (_ref != null) return _ref.Value;
            string? file = ReferencePath ?? Environment.GetEnvironmentVariable("GEO_REFERENCE") ?? DefaultReference();
            if (file == null)
                foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                {
                    for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                    {
                        var f = System.IO.Path.Combine(d.FullName, "src", "Tests", "geo_reference.json");
                        if (File.Exists(f)) { file = f; break; }
                    }
                    if (file != null) break;
                }
            if (file == null) throw new FileNotFoundException("geo_reference.json not found (run `node src/Tests/geo_ref.mjs`, or set GEO_REFERENCE)");
            _ref = JsonDocument.Parse(File.ReadAllText(file)).RootElement;
            return _ref.Value;
        }
    }

    /// <summary>Explicit reference file (else env GEO_REFERENCE, else the nearest src/Tests/geo_reference.json upward
    /// from the current / base directory).</summary>
    public static string? ReferencePath;
    private static string? DefaultReference([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var f = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(here)!, "ref", "geo_reference.json");
        return File.Exists(f) ? f : null;
    }

    /// <summary>All parity checks as (name, run) pairs — run throws on mismatch. Used by the kit (KitGeoRegistration) and
    /// reusable by an engine gate.</summary>
    public static List<(string name, Action run)> Tests()
    {
        var list = new List<(string name, Action run)>();
        foreach (var (name, make) in GeoCases.All())
        {
            var n = name;
            var m = make;
            list.Add(("geo:" + n, () => CheckGeometry(n, m())));
        }
        list.Add(("geo:case-list-complete", CheckCaseList));
        list.Add(("geo:clone-keeps-type", CheckClone));
        list.Add(("curve:samples", CheckCurves));
        list.Add(("curve:shape-extras", CheckShapeExtras));
        list.Add(("curve:shapepath-toShapes", CheckShapePaths));
        list.Add(("earcut:raw", CheckEarcut));
        list.Add(("noise:simplex+improved", CheckNoise));
        list.Add(("geo:bit-exact-report", () =>
        {
            Console.WriteLine($"     float attributes bit-identical to three: {_attrBitExact}/{_attrTotal}" +
                (_notBitExact.Count > 0 ? " (within tolerance: " + string.Join(", ", _notBitExact) + ")" : ""));
        }));
        return list;
    }

    // ── geometry ───────────────────────────────────────────────────────────────────────────────────

    record Stats(int length, double sum, double sumSq, double wsum, double sumAbs, double wsumAbs, uint hash);

    static Stats ArrayStats(TypedArray arr, bool floatBytes)
    {
        double sum = 0, sumSq = 0, wsum = 0, sumAbs = 0, wsumAbs = 0;
        uint h = 0x811c9dc5;
        for (int i = 0; i < arr.length; i++)
        {
            double v = arr[i];
            sum += v; sumSq += v * v; wsum += (i + 1) * v; sumAbs += Math.Abs(v); wsumAbs += (i + 1) * Math.Abs(v);
            uint bits = floatBytes ? BitConverter.SingleToUInt32Bits((float)v) : (uint)(long)v;
            for (int b = 0; b < 4; b++) { h ^= (bits >> (8 * b)) & 0xff; h *= 16777619; }
        }
        return new Stats(arr.length, sum, sumSq, wsum, sumAbs, wsumAbs, h);
    }

    static void Fail(string msg) => throw new Exception(msg);

    static void Near(string what, double got, double want, double scale, double rel)
    {
        double tol = rel * Math.Max(Math.Max(scale, Math.Abs(want)), 1e-12);
        if (!(Math.Abs(got - want) <= tol)) Fail($"{what}: got {got:R}, want {want:R} (tol {tol:G3})");
    }

    static void Eq<TV>(string what, TV got, TV want)
    {
        if (!EqualityComparer<TV>.Default.Equals(got, want)) Fail($"{what}: got {got}, want {want}");
    }

    static void CheckGeometry(string name, BufferGeometry g)
    {
        var r = Ref.GetProperty("geometries").GetProperty(name);
        Eq("type", g.type, r.GetProperty("type").GetString());
        var pos = g.getAttribute("position");
        Eq("vertexCount", pos?.count ?? 0, r.GetProperty("vertexCount").GetInt32());
        Eq("indexCount", g.index?.count ?? 0, r.GetProperty("indexCount").GetInt32());
        var it = r.GetProperty("indexType");
        Eq("indexType", g.index?.array.GetType().Name, it.ValueKind == JsonValueKind.Null ? null : it.GetString());
        var groups = r.GetProperty("groups").EnumerateArray().Select(x => x.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToList();
        Eq("groups.length", g.groups.Count, groups.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            Eq($"group[{i}].start", (double)g.groups[i].start, groups[i][0]);
            Eq($"group[{i}].count", g.groups[i].count, groups[i][1]);
            Eq($"group[{i}].materialIndex", (double)g.groups[i].materialIndex, groups[i][2]);
        }
        var names = r.GetProperty("attributeNames").EnumerateArray().Select(x => x.GetString()!).ToList();
        Eq("attributeNames", string.Join("/", g.attributes.Keys), string.Join("/", names));
        if (g.index != null)
        {
            var ri = r.GetProperty("index");
            var s = ArrayStats(g.index.array, false);
            Eq("index.length", s.length, ri.GetProperty("length").GetInt32());
            Eq("index.sum", s.sum, ri.GetProperty("sum").GetDouble());
            Eq("index.wsum", s.wsum, ri.GetProperty("wsum").GetDouble());
            Eq("index.hash", s.hash, ri.GetProperty("hash").GetUInt32());
        }
        foreach (var an in names)
        {
            var a = g.getAttribute(an)!;
            var ra = r.GetProperty("attributes").GetProperty(an);
            Eq($"{an}.count", a.count, ra.GetProperty("count").GetInt32());
            Eq($"{an}.itemSize", a.itemSize, ra.GetProperty("itemSize").GetInt32());
            var s = ArrayStats(a.array, true);
            Eq($"{an}.length", s.length, ra.GetProperty("length").GetInt32());
            Near($"{an}.sum", s.sum, ra.GetProperty("sum").GetDouble(), ra.GetProperty("sumAbs").GetDouble(), 1e-6);
            Near($"{an}.sumSq", s.sumSq, ra.GetProperty("sumSq").GetDouble(), ra.GetProperty("sumSq").GetDouble(), 1e-6);
            Near($"{an}.wsum", s.wsum, ra.GetProperty("wsum").GetDouble(), ra.GetProperty("wsumAbs").GetDouble(), 1e-6);
            Near($"{an}.sumAbs", s.sumAbs, ra.GetProperty("sumAbs").GetDouble(), ra.GetProperty("sumAbs").GetDouble(), 1e-6);
            _attrTotal++;
            if (s.hash == ra.GetProperty("hash").GetUInt32()) _attrBitExact++;
            else _notBitExact.Add(name + "." + an);
        }
    }

    static void CheckCaseList()
    {
        var mine = GeoCases.All().Select(c => c.name).ToList();
        var theirs = Ref.GetProperty("geometries").EnumerateObject().Select(p => p.Name).ToList();
        Eq("case names", string.Join(",", mine), string.Join(",", theirs));
        if (mine.Count < 45) Fail("expected at least 45 cases");
    }

    static void CheckClone()
    {
        var s = new SphereGeometry(2, 8, 6);
        var c = s.clone();
        Eq("clone type", c.type, "SphereGeometry");
        Eq("clone params", c.parameters.radius, 2.0);
        Eq("clone count", c.attributes.position.count, s.attributes.position.count);
        var cone = new ConeGeometry(1, 2, 5).clone();
        Eq("cone clone type", cone.type, "ConeGeometry");
        var ex = new ExtrudeGeometry(GeoCases.HeartShape(), new { depth = 2, bevelEnabled = false }).clone();
        Eq("extrude clone depth", ex.parameters.options.depth, 2.0);
        var cv = new CatmullRomCurve3(new List<Vector3> { new(0, 0, 0), new(1, 1, 0), new(2, 0, 1) }, true, "chordal");
        var cc = (CatmullRomCurve3)cv.clone();
        Eq("curve clone", cc.points.Count + cc.curveType + cc.closed, 3 + "chordal" + true);
        var sh = (Shape)GeoCases.HoledShape().clone();
        Eq("shape clone holes", sh.holes.Count, 2);
        Shape chained = new Shape().moveTo(0, 0).lineTo(1, 0).lineTo(1, 1);
        Eq("shape chain", chained.curves.Count, 2);
    }

    // ── curves ─────────────────────────────────────────────────────────────────────────────────────

    static readonly double[] US = { 0, 0.1, 0.25, 0.5, 0.73, 0.9, 1 };

    static List<double> Flat<T>(IEnumerable<T> pts) where T : class
    {
        var r = new List<double>();
        foreach (var p in pts)
        {
            if (p is Vector3 v3) { r.Add(v3.x); r.Add(v3.y); r.Add(v3.z); }
            else if (p is Vector2 v2) { r.Add(v2.x); r.Add(v2.y); }
        }
        return r;
    }

    static Dictionary<string, List<double>> CurveStats<T>(Curve<T> c, bool is3 = false, bool closed = false) where T : class
    {
        var o = new Dictionary<string, List<double>>();
        o["points"] = Flat(c.getPoints(16));
        o["pointsDefault"] = Flat(c.getPoints());
        o["spaced"] = Flat(c.getSpacedPoints(16));
        double len = c.getLength();
        o["length"] = new() { len };
        o["pointAt"] = Flat(US.Select(u => c.getPointAt(u)));
        o["tangent"] = Flat(US.Select(u => c.getTangent(u)));
        o["tangentAt"] = Flat(US.Select(u => c.getTangentAt(u)));
        o["u2t"] = US.Select(u => c.getUtoTmapping(u)).ToList();
        o["u2tDist"] = new() { c.getUtoTmapping(0, len * 0.3) };
        o["lengths20"] = new List<double>(c.getLengths(20));
        if (is3)
        {
            var f = c.computeFrenetFrames(12, closed);
            var all = Flat(f.tangents); all.AddRange(Flat(f.normals)); all.AddRange(Flat(f.binormals));
            o["frenet"] = all;
        }
        return o;
    }

    static CurvePath<Vector3> CurvePath3()
    {
        var cp = new CurvePath<Vector3>();
        cp.add(new LineCurve3(new Vector3(0, 0, 0), new Vector3(2, 1, 0)));
        cp.add(new CubicBezierCurve3(new Vector3(2, 1, 0), new Vector3(3, 3, 1), new Vector3(0, 4, 2), new Vector3(-1, 2, 3)));
        cp.add(new QuadraticBezierCurve3(new Vector3(-1, 2, 3), new Vector3(-2, 0, 2), new Vector3(-0.5, -1, 1)));
        cp.closePath();
        return cp;
    }

    static Path AutoClosePath()
    {
        var p = new Path();
        p.moveTo(0, 0);
        p.lineTo(3, 0);
        p.arc(0, 1, 1, -Math.PI / 2, Math.PI / 2, false);
        p.ellipse(-1, -1, 1, 0.5, 0, Math.PI, true, 0.2);
        p.autoClose = true;
        return p;
    }

    static void CompareArray(string what, IList<double> got, JsonElement want, double rel)
    {
        var w = want.EnumerateArray().Select(x => x.GetDouble()).ToList();
        if (got.Count != w.Count) Fail($"{what}: length {got.Count}, want {w.Count}");
        for (int i = 0; i < w.Count; i++)
        {
            double tol = rel * Math.Max(1, Math.Abs(w[i]));
            if (!(Math.Abs(got[i] - w[i]) <= tol)) Fail($"{what}[{i}]: got {got[i]:R}, want {w[i]:R}");
        }
    }

    static void CompareInts(string what, IList<int> got, JsonElement want)
    {
        var w = want.EnumerateArray().Select(x => x.GetInt32()).ToList();
        if (!got.SequenceEqual(w)) Fail($"{what}: got [{string.Join(",", got.Take(30))}...] ({got.Count}), want [{string.Join(",", w.Take(30))}...] ({w.Count})");
    }

    static void CheckCurves()
    {
        var curves = new List<(string, Dictionary<string, List<double>>)>
        {
            ("ellipse", CurveStats(new EllipseCurve(0.5, -0.2, 3, 1.5, 0.3, 4.5, false, 0.4))),
            ("ellipse_cw", CurveStats(new EllipseCurve(0, 0, 2, 1, 0, Math.PI * 1.5, true, 0))),
            ("arc", CurveStats(new ArcCurve(1, 1, 2, 0, Math.PI, true))),
            ("line", CurveStats(new LineCurve(new Vector2(-1, 2), new Vector2(3, -1)))),
            ("quad", CurveStats(new QuadraticBezierCurve(new Vector2(-10, 0), new Vector2(20, 15), new Vector2(10, 0)))),
            ("cubic", CurveStats(new CubicBezierCurve(new Vector2(-10, 0), new Vector2(-5, 15), new Vector2(20, 15), new Vector2(10, 0)))),
            ("spline", CurveStats(new SplineCurve(new List<Vector2> { new(-10, 0), new(-5, 5), new(0, 0), new(5, -5), new(10, 0) }))),
            ("line3", CurveStats(new LineCurve3(new Vector3(0, 0, 0), new Vector3(1, 2, 3)), true, false)),
            ("quad3", CurveStats(new QuadraticBezierCurve3(new Vector3(-10, 0, 0), new Vector3(20, 15, 0), new Vector3(10, 0, 5)), true, false)),
            ("cubic3", CurveStats(new CubicBezierCurve3(new Vector3(-10, 0, 0), new Vector3(-5, 15, 0), new Vector3(20, 15, 0), new Vector3(10, 0, 0)), true, false)),
            ("catmull_centripetal", CurveStats(GeoCases.KnotCurve(false), true, false)),
            ("catmull_closed", CurveStats(GeoCases.KnotCurve(true), true, true)),
            ("catmull_chordal", CurveStats(new CatmullRomCurve3(GeoCases.KnotCurve(false).points, false, "chordal"), true, false)),
            ("catmull_catmullrom", CurveStats(new CatmullRomCurve3(GeoCases.KnotCurve(false).points, false, "catmullrom", 0.3), true, false)),
            ("shape_holed", CurveStats(GeoCases.HoledShape())),
            ("path_autoclose", CurveStats(AutoClosePath())),
            ("curvepath3", CurveStats(CurvePath3(), true, true)),
        };
        var rc = Ref.GetProperty("curves");
        Eq("curve case count", curves.Count, rc.EnumerateObject().Count());
        foreach (var (name, stats) in curves)
        {
            var r = rc.GetProperty(name);
            foreach (var prop in r.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number) Near($"{name}.{prop.Name}", stats[prop.Name][0], prop.Value.GetDouble(), 1, 1e-9);
                else CompareArray($"{name}.{prop.Name}", stats[prop.Name], prop.Value, 1e-9);
            }
            if (stats.Count != r.EnumerateObject().Count()) Fail($"{name}: stat keys differ");
        }
    }

    static void CheckShapeExtras()
    {
        var r = Ref.GetProperty("shapeExtras");
        var hs = GeoCases.HoledShape();
        var ex = hs.extractPoints(7);
        CompareArray("extractShape", Flat(ex.shape), r.GetProperty("extractShape"), 1e-12);
        var rh = r.GetProperty("extractHoles").EnumerateArray().ToList();
        Eq("holes", ex.holes.Count, rh.Count);
        for (int i = 0; i < rh.Count; i++) CompareArray($"extractHoles[{i}]", Flat(ex.holes[i]), rh[i], 1e-12);
        Near("area", ShapeUtils.area(ex.shape), r.GetProperty("area").GetDouble(), 1, 1e-12);
        Eq("isClockWise", ShapeUtils.isClockWise(ex.shape), r.GetProperty("isClockWise").GetBoolean());
        CompareInts("triangulate", ShapeUtils.triangulateShape(ex.shape, ex.holes).SelectMany(f => f).ToList(), r.GetProperty("triangulate"));
        CompareArray("clonePoints", Flat(((Shape)hs.clone()).getPoints(5)), r.GetProperty("clonePoints"), 1e-12);
    }

    static List<(List<double> points, List<List<double>> holes)> ShapePathCase(string? fillRule, bool nested)
    {
        var sp = new ShapePath();
        if (fillRule != null) sp.userData.style = new { fillRule };
        sp.moveTo(0, 0); sp.lineTo(10, 0); sp.lineTo(10, 10); sp.lineTo(0, 10); sp.lineTo(0, 0);
        if (nested) { sp.moveTo(2, 2); sp.lineTo(8, 2); sp.lineTo(8, 8); sp.lineTo(2, 8); sp.lineTo(2, 2); }
        else { sp.moveTo(2, 2); sp.lineTo(2, 8); sp.lineTo(8, 8); sp.lineTo(8, 2); sp.lineTo(2, 2); }
        sp.moveTo(4, 4); sp.lineTo(6, 4); sp.quadraticCurveTo(6.5, 5, 6, 6); sp.lineTo(4, 6); sp.lineTo(4, 4);
        sp.moveTo(20, 0); sp.lineTo(25, 0); sp.bezierCurveTo(25, 2, 23, 4, 22, 5); sp.lineTo(20, 0);
        return sp.toShapes().Select(s => (Flat(s.getPoints()), s.holes.Select(h => Flat(h.getPoints())).ToList())).ToList();
    }

    static void CheckShapePaths()
    {
        var r = Ref.GetProperty("shapePaths");
        foreach (var (name, got) in new[] { ("nonzero", ShapePathCase(null, false)), ("evenodd", ShapePathCase("evenodd", true)), ("nonzero_same_dir", ShapePathCase(null, true)) })
        {
            var want = r.GetProperty(name).EnumerateArray().ToList();
            Eq($"{name}.shapes", got.Count, want.Count);
            for (int i = 0; i < want.Count; i++)
            {
                CompareArray($"{name}[{i}].points", got[i].points, want[i].GetProperty("points"), 1e-12);
                var wh = want[i].GetProperty("holes").EnumerateArray().ToList();
                Eq($"{name}[{i}].holes", got[i].holes.Count, wh.Count);
                for (int h = 0; h < wh.Count; h++) CompareArray($"{name}[{i}].holes[{h}]", got[i].holes[h], wh[h], 1e-12);
            }
        }
    }

    static void CheckEarcut()
    {
        var r = Ref.GetProperty("earcut");
        var data = new List<double>();
        var holes = new List<int>();
        for (int i = 0; i < 70; i++)
        {
            double a = i / 70.0 * Math.PI * 2, rr = 10 + Math.Sin(i * 0.9) * 2;
            data.Add(Math.Cos(a) * rr); data.Add(Math.Sin(a) * rr);
        }
        holes.Add(data.Count / 2);
        for (int i = 0; i < 12; i++)
        {
            double a = -i / 12.0 * Math.PI * 2;
            data.Add(-4 + Math.Cos(a) * 2); data.Add(Math.Sin(a) * 2);
        }
        holes.Add(data.Count / 2);
        for (int i = 0; i < 9; i++)
        {
            double a = -i / 9.0 * Math.PI * 2;
            data.Add(4 + Math.Cos(a) * 1.5); data.Add(1 + Math.Sin(a) * 1.5);
        }
        CompareInts("ring_holes", Earcut.triangulate(data, holes), r.GetProperty("ring_holes"));
        CompareInts("bowtie", Earcut.triangulate(new double[] { 0, 0, 4, 4, 4, 0, 2, 2, 0, 4, 0, 4, 0, 2 }), r.GetProperty("bowtie"));
        CompareInts("collinear", Earcut.triangulate(new double[] { 0, 0, 1, 0, 2, 0, 3, 0, 3, 3, 2, 3, 2, 1, 1, 1, 1, 3, 0, 3 }), r.GetProperty("collinear"));
        CompareInts("spiral", Earcut.triangulate(new double[] { 0, 0, 10, 0, 10, 10, 2, 10, 2, 4, 6, 4, 6, 6, 4, 6, 4, 8, 8, 8, 8, 2, 0, 2, 5, 5, 0, 10 }), r.GetProperty("spiral"));
        CompareInts("touching", Earcut.triangulate(new double[] { 0, 0, 10, 0, 10, 10, 0, 10, 0, 5, 3, 3, 3, 7 }, new[] { 4 }), r.GetProperty("touching"));
    }

    // ── noise ──────────────────────────────────────────────────────────────────────────────────────

    sealed class Lcg
    {
        double s;
        public Lcg(double seed) { s = seed; }
        public double random() { s = (s * 1664525 + 1013904223) % 4294967296; return s / 4294967296; }
    }

    static void CheckNoise()
    {
        var r = Ref.GetProperty("noise");
        var simplex = new SimplexNoise(new Lcg(12345));   // three's form: an object with random()
        var improved = new ImprovedNoise();
        CompareInts("perm", simplex.perm, r.GetProperty("perm"));
        List<double> s2 = new(), s3 = new(), s4 = new(), imp = new();
        for (int i = 0; i < 40; i++)
        {
            double x = i * 0.37 - 3.1, y = i * 0.91 - 7.3, z = i * 0.53 + 0.25, w = -i * 0.29 + 1.7;
            s2.Add(simplex.noise(x, y));
            s3.Add(simplex.noise3d(x, y, z));
            s4.Add(simplex.noise4d(x, y, z, w));
            imp.Add(improved.noise(x * 1.3, y * 0.7, z * 2.1));
        }
        CompareArray("simplex2", s2, r.GetProperty("simplex2"), 1e-12);
        CompareArray("simplex3", s3, r.GetProperty("simplex3"), 1e-12);
        CompareArray("simplex4", s4, r.GetProperty("simplex4"), 1e-12);
        CompareArray("improved", imp, r.GetProperty("improved"), 1e-12);
        // Func<double> form gives the same table
        var lcg = new Lcg(12345);
        var s = new SimplexNoise(lcg.random);
        if (!s.perm.SequenceEqual(simplex.perm)) Fail("Func<double> random source differs");
    }
}

/// <summary>Kit-only: registers <see cref="GeoTests.Tests"/> with the kit runner.</summary>
internal static class KitGeoRegistration
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Register() => KitTests.All.AddRange(GeoTests.Tests());
}

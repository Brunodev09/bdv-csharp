namespace BdvEngine.Three;

/// <summary>
/// The geometry parity cases, mirrored 1:1 by <c>geo_ref.mjs</c> (three.js r186) which writes the reference stats to
/// <c>geo_reference.json</c>. Same names, same order, same parameters. Reusable by an engine gate:
/// <c>foreach (var (name, make) in GeoCases.All()) { var g = make(); ... }</c>.
/// </summary>
public static class GeoCases
{
    const double PI = Math.PI;
    static Vector2 V2(double x, double y) => new(x, y);
    static Vector3 V3(double x, double y, double z) => new(x, y, z);

    // ── shared shape / curve builders (mirrored in geo_ref.mjs) ───────────────────────────────────

    public static Shape HeartShape()
    {
        var s = new Shape();
        double x = 0, y = 0;
        s.moveTo(x + 5, y + 5);
        s.bezierCurveTo(x + 5, y + 5, x + 4, y, x, y);
        s.bezierCurveTo(x - 6, y, x - 6, y + 7, x - 6, y + 7);
        s.bezierCurveTo(x - 6, y + 11, x - 3, y + 15.4, x + 5, y + 19);
        s.bezierCurveTo(x + 12, y + 15.4, x + 16, y + 11, x + 16, y + 7);
        s.bezierCurveTo(x + 16, y + 7, x + 16, y, x + 10, y);
        s.bezierCurveTo(x + 7, y, x + 5, y + 5, x + 5, y + 5);
        return s;
    }

    public static Shape SquareShape(double size, double ox, double oy)
    {
        var s = new Shape();
        s.moveTo(ox, oy);
        s.lineTo(ox + size, oy);
        s.lineTo(ox + size, oy + size);
        s.lineTo(ox, oy + size);
        s.lineTo(ox, oy);
        return s;
    }

    public static Shape HoledShape()
    {
        var s = new Shape();
        s.moveTo(-2, -1.5);
        s.lineTo(2, -1.5);
        s.quadraticCurveTo(2.6, -1.5, 2.6, -0.9);
        s.lineTo(2.6, 1.2);
        s.bezierCurveTo(2.6, 1.8, 1.5, 2.2, 0, 2.0);
        s.splineThru(new List<Vector2> { V2(-1, 1.9), V2(-2.2, 1.2), V2(-2.5, 0) });
        s.lineTo(-2, -1.5);
        var h1 = new Path();
        h1.absarc(-0.8, 0.2, 0.5, 0, PI * 2, false);
        var h2 = new Path();
        h2.absellipse(1.2, 0.3, 0.6, 0.35, 0, PI * 2, true, 0.3);
        s.holes.Add(h1);
        s.holes.Add(h2);
        return s;
    }

    public static Shape StarShape(double outer, double inner, int n)
    {
        var pts = new List<Vector2>();
        for (int i = 0; i < n * 2; i++)
        {
            double r = i % 2 == 0 ? outer : inner;
            double a = (double)i / (n * 2) * PI * 2;
            pts.Add(V2(Math.Cos(a) * r, Math.Sin(a) * r));
        }
        return new Shape(pts);
    }

    public static List<Vector2> VasePoints()
    {
        var points = new List<Vector2>();
        for (int i = 0; i < 10; i++) points.Add(V2(Math.Sin(i * 0.2) * 10 + 5, (i - 5) * 2));
        return points;
    }

    public static CatmullRomCurve3 KnotCurve(bool closed) => new(new List<Vector3>
    {
        V3(-10, 0, 10), V3(-5, 5, 5), V3(0, 0, 0), V3(5, -5, 5), V3(10, 0, 10), V3(6, 8, -4),
    }, closed);

    public static List<Vector3> ConvexPoints()
    {
        var pts = new List<Vector3>();
        for (int i = 0; i < 30; i++)
            pts.Add(V3(Math.Sin(i * 1.7) * 2 + Math.Cos(i * 0.3), Math.Cos(i * 2.3) * 1.5, Math.Sin(i * 0.7 + 1) * Math.Cos(i * 1.3) * 2.5));
        return pts;
    }

    // ── the cases ────────────────────────────────────────────────────────────────────────────────

    public static List<(string name, Func<BufferGeometry> make)> All() => new()
    {
        ("box_default", () => new BoxGeometry()),
        ("box_segs", () => new BoxGeometry(2, 3, 4, 2, 3, 4)),
        ("plane_default", () => new PlaneGeometry()),
        ("plane_segs", () => new PlaneGeometry(4, 2, 5, 3)),
        ("circle_default", () => new CircleGeometry()),
        ("circle_sector", () => new CircleGeometry(2, 7, 0.5, PI)),
        ("ring_default", () => new RingGeometry()),
        ("ring_arc", () => new RingGeometry(0.3, 2, 9, 4, 0.2, 4)),
        ("sphere_default", () => new SphereGeometry()),
        ("sphere_partial", () => new SphereGeometry(2, 12, 9, 0.3, PI, 0.4, 1.8)),
        ("sphere_cap", () => new SphereGeometry(1.5, 10, 6, 0, PI * 2, 0, PI / 3)),
        ("cylinder_default", () => new CylinderGeometry()),
        ("cylinder_open_arc", () => new CylinderGeometry(0.5, 1.5, 3, 10, 4, true, 0.5, 4)),
        ("cylinder_tapered", () => new CylinderGeometry(0.7, 1.2, 2, 16, 3, false)),
        ("cone_default", () => new ConeGeometry()),
        ("cone_params", () => new ConeGeometry(1.5, 3, 12, 3, false, 0.2, 5)),
        ("torus_default", () => new TorusGeometry()),
        ("torus_arc", () => new TorusGeometry(2, 0.5, 8, 30, PI * 1.5, 0.3, PI)),
        ("torusknot_default", () => new TorusKnotGeometry()),
        ("torusknot_params", () => new TorusKnotGeometry(1.5, 0.3, 100, 12, 3, 5)),
        ("capsule_default", () => new CapsuleGeometry()),
        ("capsule_params", () => new CapsuleGeometry(0.5, 2, 6, 12, 3)),
        ("lathe_default", () => new LatheGeometry()),
        ("lathe_vase", () => new LatheGeometry(VasePoints(), 20, 0.2, PI * 1.7)),
        ("shape_default", () => new ShapeGeometry()),
        ("shape_holed", () => new ShapeGeometry(HoledShape())),
        ("shape_holed_fine", () => new ShapeGeometry(HoledShape(), 30)),
        ("shape_list", () => new ShapeGeometry(new List<Shape> { HeartShape(), SquareShape(3, 20, 0) }, 8)),
        ("shape_star", () => new ShapeGeometry(StarShape(2, 0.8, 7), 4)),
        ("extrude_default", () => new ExtrudeGeometry()),
        ("extrude_holed_bevel", () => new ExtrudeGeometry(HoledShape(), new ExtrudeGeometryOptions { depth = 1.5, bevelEnabled = true, bevelThickness = 0.3, bevelSize = 0.2, bevelOffset = 0.05, bevelSegments = 4, curveSegments = 8 })),
        ("extrude_holed_steps", () => new ExtrudeGeometry(HoledShape(), new ExtrudeGeometryOptions { depth = 2, steps = 3, bevelEnabled = false })),
        ("extrude_path", () => new ExtrudeGeometry(StarShape(0.6, 0.25, 5), new ExtrudeGeometryOptions { steps = 20, bevelEnabled = false, extrudePath = KnotCurve(false) })),
        ("extrude_list_bevel", () => new ExtrudeGeometry(new List<Shape> { HeartShape(), SquareShape(3, 20, 0) }, new ExtrudeGeometryOptions { depth = 3, bevelSegments = 2 })),
        ("extrude_anon", () => new ExtrudeGeometry(HeartShape(), new { depth = 0.5, bevelEnabled = false, curveSegments = 5 })),
        ("tube_default", () => new TubeGeometry()),
        ("tube_open", () => new TubeGeometry(KnotCurve(false), 40, 0.3, 6, false)),
        ("tube_closed", () => new TubeGeometry(KnotCurve(true), 50, 0.25, 8, true)),
        ("edges_box_15", () => new EdgesGeometry(new BoxGeometry(1, 2, 3, 2, 2, 2), 15)),
        ("edges_sphere_15", () => new EdgesGeometry(new SphereGeometry(1, 16, 8), 15)),
        ("edges_extrude", () => new EdgesGeometry(new ExtrudeGeometry(HoledShape(), new ExtrudeGeometryOptions { depth = 1, bevelEnabled = false }))),
        ("wireframe_box", () => new WireframeGeometry(new BoxGeometry(1, 1, 1, 2, 2, 2))),
        ("wireframe_ico", () => new WireframeGeometry(new IcosahedronGeometry(1, 1))),
        ("icosahedron_0", () => new IcosahedronGeometry()),
        ("icosahedron_1", () => new IcosahedronGeometry(1.5, 1)),
        ("icosahedron_2", () => new IcosahedronGeometry(2, 2)),
        ("octahedron_0", () => new OctahedronGeometry()),
        ("octahedron_2", () => new OctahedronGeometry(1.2, 2)),
        ("tetrahedron_0", () => new TetrahedronGeometry()),
        ("tetrahedron_1", () => new TetrahedronGeometry(0.8, 1)),
        ("dodecahedron_0", () => new DodecahedronGeometry()),
        ("dodecahedron_1", () => new DodecahedronGeometry(1.3, 1)),
        ("polyhedron_cube_1", () => new PolyhedronGeometry(
            new double[] { -1, -1, -1, 1, -1, -1, 1, 1, -1, -1, 1, -1, -1, -1, 1, 1, -1, 1, 1, 1, 1, -1, 1, 1 },
            new[] { 2, 1, 0, 0, 3, 2, 0, 4, 7, 7, 3, 0, 0, 1, 5, 5, 4, 0, 1, 2, 6, 6, 5, 1, 2, 3, 7, 7, 6, 2, 4, 5, 6, 6, 7, 4 }, 2, 1)),
        ("roundedbox_default", () => new RoundedBoxGeometry()),
        ("roundedbox_params", () => new RoundedBoxGeometry(2, 1.5, 1, 4, 0.3)),
        ("convex_30", () => new ConvexGeometry(ConvexPoints())),
        ("parametric_default", () => new ParametricGeometry()),
        ("parametric_klein", () => new ParametricGeometry(ParametricFunctions.klein, 25, 25)),
        ("parametric_mobius3d", () => new ParametricGeometry(ParametricFunctions.mobius3d, 20, 10)),
        ("merge_box_sphere_groups", () => BufferGeometryUtils.mergeGeometries(new List<BufferGeometry> { new BoxGeometry(1, 1, 1, 2, 2, 2), new SphereGeometry(0.7, 12, 8).translate(2, 0, 0) }, true)!),
        ("merge_plane_circle", () => BufferGeometryUtils.mergeGeometries(new List<BufferGeometry> { new PlaneGeometry(2, 2, 3, 3), new CircleGeometry(1, 10) })!),
        ("mergevertices_sphere", () => BufferGeometryUtils.mergeVertices(new SphereGeometry(1, 12, 8))),
        ("mergevertices_sphere_pos", () =>
        {
            var g = new SphereGeometry(1, 12, 8);
            g.deleteAttribute("normal");
            g.deleteAttribute("uv");
            return BufferGeometryUtils.mergeVertices(g);
        }),
        ("mergevertices_ico_nonindexed", () => BufferGeometryUtils.mergeVertices(new IcosahedronGeometry(1, 1), 1e-3)),
        ("creased_knot", () => BufferGeometryUtils.toCreasedNormals(new TorusKnotGeometry(1, 0.4, 32, 6), 0.5)),
        ("creased_cylinder", () => BufferGeometryUtils.toCreasedNormals(new CylinderGeometry(1, 1, 2, 8, 2))),
        ("tri_strip", () =>
        {
            var g = new BufferGeometry();
            var pos = new List<double>();
            for (int i = 0; i < 10; i++) { pos.Add(Math.Floor(i / 2.0)); pos.Add(i % 2); pos.Add(0); }
            g.setAttribute("position", new Float32BufferAttribute(pos, 3));
            return BufferGeometryUtils.toTrianglesDrawMode(g, THREE.TriangleStripDrawMode);
        }),
        ("tri_fan", () =>
        {
            var g = new BufferGeometry();
            var pos = new List<double> { 0, 0, 0 };
            for (int i = 0; i < 9; i++) { pos.Add(Math.Cos(i * 0.5)); pos.Add(Math.Sin(i * 0.5)); pos.Add(0); }
            g.setAttribute("position", new Float32BufferAttribute(pos, 3));
            g.setIndex(new List<int> { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 });
            return BufferGeometryUtils.toTrianglesDrawMode(g, THREE.TriangleFanDrawMode);
        }),
        ("merge_groups", () =>
        {
            var g = new BoxGeometry(1, 1, 1, 2, 1, 1);
            foreach (var grp in g.groups) grp.materialIndex = grp.materialIndex % 2;
            return BufferGeometryUtils.mergeGroups(g);
        }),
        ("circle_fractional", () => new CircleGeometry(1, 7.5, 0.1, 5)),
        ("sphere_fractional_overflow", () => new SphereGeometry(1, 10.7, 6.2, 0, PI * 2, 0.5, PI)),
        ("ring_fractional", () => new RingGeometry(0.5, 1.5, 6.5, 2.5)),
        ("lathe_fractional", () => new LatheGeometry(VasePoints(), 7.6, 0, PI * 3)),
        ("tube_fractional_radial", () => new TubeGeometry(KnotCurve(false), 12, 0.4, 5.5, false)),
        ("extrude_fractional_bevel", () => new ExtrudeGeometry(StarShape(1, 0.4, 4), new ExtrudeGeometryOptions { depth = 0.7, bevelSegments = 2.5, curveSegments = 3.5, steps = 2 })),
        ("roundedbox_seg0", () => new RoundedBoxGeometry(1, 2, 3, 0, 0.2)),
        ("capsule_flat", () => new CapsuleGeometry(0.8, -1, 2.7, 5.2, 0)),
    };
}

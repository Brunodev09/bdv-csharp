// Numeric parity of BdvEngine.Three's math, scene graph, cameras, bounds and Raycaster with three.js r186: every case of
// ref/math_ref.mjs, mirrored 1:1 (same names, same code), compared to ref/math_reference.json (1e-6 relative).
using System.Runtime.CompilerServices;
using System.Text.Json;
using BdvEngine.Three;

public static class MathTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        foreach (var (name, fn) in Cases()) KitTests.All.Add(("math:" + name, () => Check(name, fn)));
    }

    public static double MaxDiff;
    private static JsonElement? _ref;
    private static string Here([CallerFilePath] string p = "") => System.IO.Path.GetDirectoryName(p)!;
    private static JsonElement Ref => _ref ??= JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(Here(), "ref", "math_reference.json"))).RootElement.GetProperty("cases");

    private static void Check(string name, Func<List<double>> fn)
    {
        var want = Ref.GetProperty(name).EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Number ? e.GetDouble() : double.NaN).ToArray();
        var got = fn();
        if (got.Count != want.Length) throw new Exception($"{name}: {got.Count} values vs three {want.Length}");
        for (int i = 0; i < got.Count; i++)
        {
            double a = got[i], b = want[i];
            if (double.IsNaN(a) && double.IsNaN(b)) continue;
            double d = Math.Abs(a - b), tol = 1e-6 * Math.Max(1, Math.Abs(b));
            if (!(d <= tol)) throw new Exception($"{name}[{i}]: C# {a:R} vs three {b:R}");
            MaxDiff = Math.Max(MaxDiff, d / Math.Max(1, Math.Abs(b)));
        }
    }

    static List<double> L(params IEnumerable<double>[] parts) { var l = new List<double>(); foreach (var p in parts) l.AddRange(p); return l; }
    static double[] M(Matrix4 m) => m.elements.ToArray();
    static double[] M(Matrix3 m) => m.elements.ToArray();
    static double[] V(Vector3 v) => v.toArray();
    static double[] V(Vector2 v) => v.toArray();
    static double[] V(Quaternion q) => q.toArray();
    static double[] E3(Euler e) => new[] { e.x, e.y, e.z };
    static double[] N(params double[] d) => d;
    static Vector3 v3(double x, double y, double z) => new(x, y, z);
    static readonly string[] Orders = { "XYZ", "YXZ", "ZXY", "ZYX", "YZX", "XZY" };

    public static List<(string, Func<List<double>>)> Cases()
    {
        var c = new List<(string, Func<List<double>>)>();
        void add(string n, Func<List<double>> f) => c.Add((n, f));

        add("m4_compose", () => L(M(new Matrix4().compose(v3(1, -2, 3), new Quaternion().setFromEuler(new Euler(0.3, -0.7, 1.1)), v3(2, 0.5, 1.5)))));
        foreach (var o in Orders) add("m4_euler_" + o, () => L(M(new Matrix4().makeRotationFromEuler(new Euler(0.4, -1.2, 2.3, o)))));
        foreach (var o in Orders) add("euler_from_m4_" + o, () => { var m = new Matrix4().makeRotationFromEuler(new Euler(0.4, -1.2, 2.3, "XYZ")); return L(E3(new Euler().setFromRotationMatrix(m, o))); });
        foreach (var o in Orders) add("quat_euler_" + o, () => L(V(new Quaternion().setFromEuler(new Euler(-0.5, 0.9, 1.7, o)))));
        add("m4_lookAt", () => L(M(new Matrix4().lookAt(v3(4, 3, 6), v3(0, 0.5, 0), v3(0, 1, 0)))));
        add("m4_persp", () => L(M(new PerspectiveCamera(50, 16.0 / 9, 0.1, 500).projectionMatrix)));
        add("m4_ortho", () => L(M(new OrthographicCamera(-4, 6, 3, -2, 0.5, 80).projectionMatrix)));
        add("m4_invert", () => { var m = new Matrix4().compose(v3(1, 2, 3), new Quaternion(0.1, 0.2, 0.3, 0.9).normalize(), v3(1, 2, 3)); return L(M(m.clone().invert()), N(m.determinant())); });
        add("m4_decompose", () => { var m = new Matrix4().set(2, 0.5, 0, 3, -0.3, 1.5, 0.2, -1, 0.1, -0.4, 0.8, 2, 0, 0, 0, 1); Vector3 p = new(), s = new(); var q = new Quaternion(); m.decompose(p, q, s); return L(V(p), V(q), V(s)); });
        add("m4_multiply", () => { var a = new Matrix4().makeRotationY(0.7).setPosition(1, 2, 3); var b = new Matrix4().makeScale(2, 3, 4).multiply(new Matrix4().makeRotationX(-0.4)); return L(M(a.clone().multiply(b)), M(a.clone().premultiply(b))); });
        add("m3_normal", () => L(M(new Matrix3().getNormalMatrix(new Matrix4().compose(v3(1, 2, 3), new Quaternion().setFromAxisAngle(v3(1, 1, 0).normalize(), 0.8), v3(1, 2, 0.5))))));
        add("m3_uv", () => L(M(new Matrix3().setUvTransform(0.25, 0.1, 2, 3, 0.4, 0.5, 0.5))));
        add("quat_ops", () =>
        {
            var a = new Quaternion().setFromAxisAngle(v3(0, 1, 0), 1.2); var b = new Quaternion().setFromAxisAngle(v3(1, 0, 1).normalize(), -0.6);
            return L(V(a.clone().slerp(b, 0.3)), V(a.clone().multiply(b)), V(a.clone().invert()), N(a.angleTo(b)), V(new Quaternion().setFromUnitVectors(v3(1, 0, 0), v3(0, 0.6, 0.8))),
                V(new Quaternion().setFromRotationMatrix(new Matrix4().makeRotationFromEuler(new Euler(2.9, 0.1, -2.5)))), V(a.clone().rotateTowards(b, 0.2)));
        });
        add("vec3_ops", () =>
        {
            var v = v3(1.5, -2, 0.5); var m = new Matrix4().makeRotationFromEuler(new Euler(0.3, 0.2, 0.1)).setPosition(4, 5, 6);
            var q = new Quaternion().setFromEuler(new Euler(1, 2, 3));
            return L(V(v.clone().applyMatrix4(m)), V(v.clone().applyQuaternion(q)), V(v.clone().cross(v3(0.2, 1, -3))), N(v.angleTo(v3(0, 1, 0))),
                V(v.clone().transformDirection(m)), V(v.clone().reflect(v3(0, 1, 0))), V(v.clone().projectOnPlane(v3(0, 0, 1))),
                V(new Vector3().setFromSphericalCoords(2, 0.7, 1.9)), V(new Vector3().setFromCylindricalCoords(3, 0.4, -1)),
                V(v.clone().lerp(v3(9, 9, 9), 0.25)), N(v.manhattanLength()), V(v.clone().clampLength(0.5, 1.2)));
        });
        add("spherical", () => { var s = new Spherical().setFromVector3(v3(-1, 2, 3)); return L(N(s.radius, s.phi, s.theta)); });
        add("color", () =>
        {
            var col = new Color(0xc95a30); var h = new HSL();
            col.getHSL(h);
            return L(N(col.r, col.g, col.b, col.getHex(), h.h, h.s, h.l), new Color().setHSL(0.3, 0.7, 0.4).toArray(), new Color("rgb(255, 128, 0)").toArray(),
                new Color("#abc").toArray(), new Color("hsl(200, 50%, 30%)").toArray(), new Color("skyblue").toArray(),
                new Color(0x808080).lerp(new Color(0xff0000), 0.3).toArray(), col.clone().offsetHSL(0.1, -0.2, 0.1).toArray(),
                new Color().setRGB(0.5, 0.25, 1, THREE.SRGBColorSpace).toArray(), N(new Color(0.2, 0.4, 0.6).getHex()), new Color(0x123456).lerpHSL(new Color(0xfedcba), 0.6).toArray());
        });
        add("mathutils", () =>
        {
            var r = new List<double>();
            MathUtils.seededRandom(42);
            for (int i = 0; i < 5; i++) r.Add(MathUtils.seededRandom());
            r.AddRange(N(MathUtils.euclideanModulo(-7, 3), MathUtils.smoothstep(0.3, 0, 1), MathUtils.smootherstep(0.3, 0, 1), MathUtils.damp(1, 5, 2, 0.1),
                MathUtils.pingpong(3.7, 2), MathUtils.mapLinear(5, 0, 10, -1, 1), MathUtils.inverseLerp(2, 6, 3), MathUtils.degToRad(33), MathUtils.floorPowerOfTwo(100), MathUtils.ceilPowerOfTwo(100)));
            return r;
        });
        add("graph", () =>
        {
            var a = new Group(); var b = new Object3D(); var cc = new Object3D();
            a.position.set(1, 2, 3); a.rotation.set(0.2, 0.4, 0.6); a.scale.set(2, 2, 2);
            b.position.set(-1, 0, 2); b.quaternion.setFromAxisAngle(v3(0, 0, 1), 0.9);
            cc.position.set(0, 1, 0); cc.scale.set(1, 3, 1); cc.lookAt(5, 5, 5);
            a.add(b); b.add(cc); a.updateMatrixWorld(true);
            var wp = cc.getWorldPosition(new Vector3()); var wq = cc.getWorldQuaternion(new Quaternion()); var ws = cc.getWorldScale(new Vector3()); var wd = cc.getWorldDirection(new Vector3());
            var l2w = cc.localToWorld(v3(1, 1, 1)); var w2l = cc.worldToLocal(v3(1, 1, 1));
            var d = new Object3D(); d.position.set(3, 3, 3); a.add(d); d.updateMatrixWorld(); var scene = new Scene(); scene.add(a); scene.attach(d);
            return L(M(cc.matrixWorld), V(wp), V(wq), V(ws), V(wd), V(l2w), V(w2l), V(d.position), V(d.quaternion), V(d.scale));
        });
        add("camera", () =>
        {
            var cam = new PerspectiveCamera(60, 1.5, 0.5, 200); cam.position.set(3, 4, 5); cam.lookAt(0, 1, 0); cam.updateMatrixWorld();
            cam.zoom = 1.3; cam.filmOffset = 0; cam.updateProjectionMatrix();
            var p = v3(0.5, 1.5, -0.5).project(cam); var u = v3(0.2, -0.3, 0.4).unproject(cam);
            var o = new OrthographicCamera(-2, 2, 1, -1, 0.1, 50); o.position.set(0, 10, 0); o.lookAt(0, 0, 0); o.zoom = 2; o.updateProjectionMatrix(); o.updateMatrixWorld();
            return L(M(cam.matrixWorldInverse), M(cam.projectionMatrix), V(p), V(u), M(o.projectionMatrix), M(o.matrixWorldInverse), N(cam.getEffectiveFOV(), cam.getFocalLength()));
        });
        add("bounds", () =>
        {
            var m = new Mesh(new BoxGeometry(1, 2, 3)); m.position.set(1, 1, 1); m.rotation.set(0.5, 0.6, 0.7); m.updateMatrixWorld();
            var b = new Box3().setFromObject(m); var bp = new Box3().setFromObject(m, true); var s = new Sphere(); b.getBoundingSphere(s);
            var g = new SphereGeometry(1.5, 12, 8); g.computeBoundingSphere(); g.computeBoundingBox();
            var fr = new Frustum().setFromProjectionMatrix(new Matrix4().multiplyMatrices(new PerspectiveCamera(50, 1, 0.1, 10).projectionMatrix, new Matrix4()));
            return L(V(b.min), V(b.max), V(bp.min), V(bp.max), V(s.center), N(s.radius), V(g.boundingSphere!.center), N(g.boundingSphere.radius), V(g.boundingBox!.min), V(g.boundingBox.max),
                N(fr.containsPoint(v3(0, 0, -5)) ? 1 : 0, fr.containsPoint(v3(0, 0, 5)) ? 1 : 0, fr.intersectsSphere(new Sphere(v3(5, 0, -5), 3)) ? 1 : 0));
        });
        add("ray_prims", () =>
        {
            var r = new Ray(v3(-3, 0.5, 0.2), v3(1, 0.1, 0.05).normalize());
            var box = new Box3(v3(-1, -1, -1), v3(1, 1, 1)); var sph = new Sphere(v3(0, 0, 0), 1.2);
            var pl = new Plane().setFromNormalAndCoplanarPoint(v3(1, 0, 0), v3(2, 0, 0));
            var t = r.intersectTriangle(v3(0, -2, -2), v3(0, 2, -2), v3(0, 0, 3), false, new Vector3())!;
            var tri = new Triangle(v3(0, 0, 0), v3(2, 0, 0), v3(0, 3, 1));
            return L(V(r.intersectBox(box, new Vector3())!), V(r.intersectSphere(sph, new Vector3())!), V(r.intersectPlane(pl, new Vector3())!), V(t),
                N(r.distanceToPoint(v3(1, 2, 3)), r.distanceSqToSegment(v3(0, 3, 0), v3(0, 3, 4))),
                V(tri.getNormal(new Vector3())), V(tri.getBarycoord(v3(0.5, 0.5, 0.2), new Vector3())!), N(tri.getArea()), V(tri.closestPointToPoint(v3(3, 3, 3), new Vector3())));
        });
        add("raycast", () =>
        {
            var scene = new Scene();
            var box = new Mesh(new BoxGeometry(1, 1, 1), new MeshBasicMaterial()) { name = "box" }; box.position.set(0, 0, 0); box.rotation.y = 0.3; scene.add(box);
            var sph = new Mesh(new SphereGeometry(0.5, 16, 12), new MeshBasicMaterial()) { name = "sphere" }; sph.position.set(0, 0, -3); scene.add(sph);
            var grp = new Group(); grp.position.set(2, 0, 0); scene.add(grp);
            var tor = new Mesh(new TorusGeometry(0.6, 0.2, 8, 24), new MeshBasicMaterial { side = THREE.DoubleSide }) { name = "torus" }; grp.add(tor);
            var inst = new InstancedMesh(new BoxGeometry(0.4, 0.4, 0.4), new MeshBasicMaterial(), 5) { name = "inst" };
            for (int i = 0; i < 5; i++) inst.setMatrixAt(i, new Matrix4().makeTranslation(-2, -1 + i * 0.5, 0)); scene.add(inst);
            var back = new Mesh(new PlaneGeometry(2, 2), new MeshBasicMaterial()) { name = "plane" }; back.position.set(0, 0, -6); scene.add(back);
            scene.updateMatrixWorld(true);
            var rc = new Raycaster(); var outp = new List<double>();
            var names = new List<string> { "box", "sphere", "torus", "inst", "plane" };
            double[][][] rays = { new[] { N(0, 0.1, 5), N(0, 0, -1) }, new[] { N(2, 0.05, 5), N(0, 0, -1) }, new[] { N(-2, 5, 0.05), N(0, -1, 0) }, new[] { N(0.3, 0.2, -10), N(0, 0, 1) }, new[] { N(2.6, 0.02, 3), N(0, 0, -1) } };
            foreach (var rr in rays)
            {
                rc.set(v3(rr[0][0], rr[0][1], rr[0][2]), v3(rr[1][0], rr[1][1], rr[1][2]).normalize());
                var hits = rc.intersectObjects(scene.children, true);
                outp.Add(hits.Count);
                foreach (var h in hits)
                    outp.AddRange(L(N(names.IndexOf(h.@object.name), h.distance), V(h.point), N(h.faceIndex ?? -1, h.instanceId ?? -1), h.uv != null ? V(h.uv) : N(-1, -1), h.normal != null ? V(h.normal) : N(0, 0, 0)));
            }
            var cam = new PerspectiveCamera(50, 1.6, 0.1, 100); cam.position.set(0, 0, 5); cam.updateMatrixWorld();
            rc.setFromCamera(new Vector2(0.1, -0.05), cam);
            outp.AddRange(L(V(rc.ray.origin), V(rc.ray.direction), N(rc.intersectObject(scene, true).Count)));
            return outp;
        });
        add("raycast_points_lines", () =>
        {
            var pts = new Points(new BufferGeometry().setFromPoints(new List<Vector3> { v3(0, 0, 0), v3(0.05, 0.5, 0), v3(3, 0, 0) })) { name = "pts" };
            var line = new Line(new BufferGeometry().setFromPoints(new List<Vector3> { v3(-1, -1, 0), v3(1, 1, 0), v3(1, -1, 0) })) { name = "line" };
            var scene = new Scene(); scene.add(pts, line); scene.updateMatrixWorld(true);
            var rc = new Raycaster(v3(0.02, 0.4, 5), v3(0, 0, -1)); rc.@params.Points.threshold = 0.2; rc.@params.Line.threshold = 0.3;
            var outp = new List<double>();
            foreach (var h in rc.intersectObjects(scene.children)) outp.AddRange(L(N(h.@object.name == "pts" ? 0 : 1, h.distance), V(h.point), N(h.index ?? -1, h.distanceToRay ?? -1)));
            return outp;
        });
        add("orbit", () =>
        {
            var cam = new PerspectiveCamera(50, 1.6, 0.1, 100); cam.position.set(4, 3, 6);
            var c = new OrbitControls(cam); c.target.set(0, 0.5, 0); c.update();
            c.rotateLeft(0.4); c.rotateUp(-0.2);
            var o = L(V(cam.position), V(cam.quaternion));
            c.dollyIn(1.25); o.AddRange(V(cam.position));
            c.dollyOut(1.6); o.AddRange(V(cam.position));
            c.enableDamping = true; c.dampingFactor = 0.1; c.rotateLeft(0.5); for (int i = 0; i < 5; i++) c.update(); o.AddRange(V(cam.position));
            c.enableDamping = false; c.autoRotate = true; c.update(0.5); o.AddRange(V(cam.position));
            c.autoRotate = false; c.minPolarAngle = 0.3; c.maxPolarAngle = 1.2; c.rotateUp(2); o.AddRange(N(c.getPolarAngle(), c.getAzimuthalAngle(), c.getDistance()));
            c.minDistance = 2; c.dollyIn(10); o.Add(c.getDistance());
            c.saveState(); c.rotateLeft(1); c.reset(); o.AddRange(V(cam.position));
            return o;
        });
        add("geometry_ops", () =>
        {
            var g = new BoxGeometry(1, 2, 3).toNonIndexed(); g.computeVertexNormals();
            var g2 = new SphereGeometry(1, 8, 6); g2.applyMatrix4(new Matrix4().makeScale(2, 1, 1)); g2.center(); g2.rotateX(0.3); g2.translate(1, 2, 3); g2.computeBoundingBox();
            var n = g.getAttribute("normal")!; double s = 0; for (int i = 0; i < n.count; i++) s += n.getX(i) * (i + 1) + n.getY(i) * 0.5 + n.getZ(i) * 0.25;
            var p = g2.getAttribute("position")!; double s2 = 0; for (int i = 0; i < p.count; i++) s2 += p.getX(i) * (i % 7) + p.getY(i) - p.getZ(i) * 0.3;
            return L(N(g.getAttribute("position")!.count, s, s2), V(g2.boundingBox!.min), V(g2.boundingBox.max));
        });
        return c;
    }
}

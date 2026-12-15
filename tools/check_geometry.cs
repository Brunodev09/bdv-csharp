#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Procedural geometry + texture gate.
//
//   dotnet run tools/check_geometry.cs
//
// In-process (no window): every generator's vertex/triangle counts against the three.js formulas;
// unit normals; outward winding (positive signed volume, matching the analytic volume) and vertex
// normals agreeing with the winding; watertightness after position-welding; UVs in range; earcut
// area == polygon area minus holes (incl. the z-order-hashed path); curve/frame invariants; mesh
// export (16/32-bit, colour stride, caching); AO bake direction; tileable noise and patterns
// (edge continuity vs interior), normal-map convention, and 512² timings.
//
// Rendered: sketches/geometry_demo.cs with a view-space-normal probe and back-face culling — every
// object's centre pixel must be covered and face the camera (an inside-out mesh shows its far
// wall, whose normal points away); the vertex-colour probe must show the rock's baked AO; and the
// lit frame must differ from the empty floor at every object.
using BdvEngine;
using GateKit;
using System.Diagnostics;
using System.Numerics;
using T3 = BdvEngine.Three;

const float Tau = MathF.PI * 2;

// ── 1. counts (three.js formulas) ──────────────────────────────────────────────────────────
Count("Box(2,3,4 segs)", Geometry.Box(1, 1, 1, 2, 3, 4), 2 * (3 * 4 + 3 * 5 + 5 * 4), 4 * (2 * 3 + 2 * 4 + 4 * 3));
Count("Plane(4x3)", Geometry.Plane(2, 1, 4, 3), 5 * 4, 2 * 4 * 3);
Count("Circle(16)", Geometry.Circle(1, 16), 18, 16);
Count("Ring(16,3)", Geometry.Ring(0.5f, 1, 16, 3), 4 * 17, 2 * 16 * 3);
Count("Sphere(16,8)", Geometry.Sphere(1, 16, 8), 17 * 9, 2 * 16 * 7);
Count("Sphere partial", Geometry.Sphere(1, 16, 8, 0, Tau, 0.3f, 1f), 17 * 9, 2 * 16 * 8);
for (int d = 0; d <= 2; d++)
{
    int k = (d + 1) * (d + 1);
    Count($"Icosahedron(d{d})", Geometry.Icosahedron(1, d), 3 * 20 * k, 20 * k);
    Count($"Octahedron(d{d})", Geometry.Octahedron(1, d), 3 * 8 * k, 8 * k);
    Count($"Tetrahedron(d{d})", Geometry.Tetrahedron(1, d), 3 * 4 * k, 4 * k);
    Count($"Dodecahedron(d{d})", Geometry.Dodecahedron(1, d), 3 * 36 * k, 36 * k);
}
Count("Cylinder(16,3)", Geometry.Cylinder(1, 1, 2, 16, 3), 17 * 4 + 2 * (16 + 17), 2 * 16 * 3 + 2 * 16);
Count("Cylinder open", Geometry.Cylinder(1, 0.5f, 2, 16, 3, openEnded: true), 17 * 4, 2 * 16 * 3);
Count("Cone(16,3)", Geometry.Cone(1, 2, 16, 3), 17 * 4 + (16 + 17), 2 * 16 * 3 - 16 + 16);
Count("Capsule(4,8)", Geometry.Capsule(1, 1, 4, 8), 9 * (4 * 4 + 2), 2 * 8 * (4 * 4 + 1));
Count("Torus(12,48)", Geometry.Torus(1, 0.4f, 12, 48), 13 * 49, 2 * 12 * 48);
Count("TorusKnot(64,8)", Geometry.TorusKnot(1, 0.4f, 64, 8), 65 * 9, 2 * 64 * 8);
var vase = new[] { new Vector2(0, 0), new Vector2(0.5f, 0), new Vector2(0.6f, 0.3f), new Vector2(0.4f, 0.8f),
                   new Vector2(0.3f, 1.0f), new Vector2(0.35f, 1.2f), new Vector2(0.0f, 1.2f) };
Count("Lathe(7pts,12)", Geometry.Lathe(vase, 12), 13 * 7, 2 * 12 * 6);
var helix = new FuncCurve3(t => new Vector3(MathF.Cos(t * 12), t * 2, MathF.Sin(t * 12)));
Count("Tube(20,6)", Geometry.Tube(helix, 20, 0.1f, 6), 21 * 7, 2 * 20 * 6);
Count("RoundedBox(seg 2)", Geometry.RoundedBox(1, 1, 1, 0.1f, 2), 6 * 6 * 6, 12 * 5 * 5);

// ── 2. closed shapes: unit normals, outward winding, volume, watertight, normals vs winding ──
var circle = new FuncCurve3(t => new Vector3(MathF.Cos(t * Tau), 0, MathF.Sin(t * Tau)));
var holed = Shape.Rect(2, 1).AddHole(Shape.Circle(0.25f, -0.5f, 0)).AddHole(Shape.Rect(0.4f, 0.4f, 0.5f, 0));
float holedArea = 2 * 1 - PolyArea(Shape.Circle(0.25f).GetPoints(12)) - 0.16f;
Solid("Box", Geometry.Box(1.5f, 1, 0.5f, 2, 2, 2), 1.5f * 1 * 0.5f, 1e-4f);
// Rounded box = inner box ⊕ sphere: abc + 2r(ab+bc+ca) + πr²(a+b+c) + 4/3πr³, inner side 0.6, r 0.2.
Solid("RoundedBox", Geometry.RoundedBox(1, 1, 1, 0.2f, 3), 0.216f + 0.4f * 1.08f + MathF.PI * 0.04f * 1.8f + 4 / 3f * MathF.PI * 0.008f, 0.01f);
Solid("Sphere(64,32)", Geometry.Sphere(1, 64, 32), 4 / 3f * MathF.PI, 0.01f);
Solid("Icosahedron(d3)", Geometry.Icosahedron(1, 3), 4 / 3f * MathF.PI, 0.05f);
Solid("Octahedron", Geometry.Octahedron(1), 4 / 3f, 1e-3f);
Solid("Tetrahedron", Geometry.Tetrahedron(1), 8 / (9 * MathF.Sqrt(3)), 1e-3f);
Solid("Dodecahedron", Geometry.Dodecahedron(1), 2.785164f, 1e-3f);
Solid("Cylinder(64)", Geometry.Cylinder(0.5f, 0.5f, 2, 64, 2), MathF.PI * 0.25f * 2, 0.01f);
Solid("Cone(64)", Geometry.Cone(0.5f, 2, 64, 2), MathF.PI * 0.25f * 2 / 3, 0.01f);
Solid("Frustum(64)", Geometry.Cylinder(0.3f, 0.6f, 1, 64), MathF.PI / 3 * (0.09f + 0.18f + 0.36f), 0.01f);
Solid("Capsule(8,32)", Geometry.Capsule(0.5f, 1, 8, 32), MathF.PI * 0.25f + 4 / 3f * MathF.PI * 0.125f, 0.02f);
Solid("Torus(32,96)", Geometry.Torus(1, 0.3f, 32, 96), 2 * MathF.PI * MathF.PI * 0.09f, 0.01f);
Solid("TorusKnot", Geometry.TorusKnot(1, 0.3f, 256, 16), float.NaN, 0f);
Solid("Lathe vase", Geometry.Lathe(vase, 48), float.NaN, 0f);
Solid("Extrude no bevel", Geometry.Extrude(holed, depth: 0.5f, bevelEnabled: false), holedArea * 0.5f, 1e-3f);
Solid("Extrude bevel+holes", Geometry.Extrude(holed, depth: 0.5f, bevelThickness: 0.05f, bevelSize: 0.03f, bevelSegments: 3), float.NaN, 0f);
Solid("Extrude star 3 steps", Geometry.Extrude(Shape.Star(5, 1, 0.4f), depth: 0.3f, steps: 3, bevelThickness: 0.04f, bevelSize: 0.04f), float.NaN, 0f);
Solid("Extrude along path", Geometry.Extrude(Shape.RoundedRect(0.2f, 0.1f, 0.03f), steps: 40,
        extrudePath: new CatmullRomCurve3(new[] { new Vector3(0, 0, 0), new Vector3(1, 0.5f, 0), new Vector3(2, 0, 1) })), float.NaN, 0f);
Solid("Tube capped", Geometry.Tube(helix, 200, 0.1f, 12, capped: true), float.NaN, 0f);
Solid("Tube closed (torus)", Geometry.Tube(circle, 128, 0.3f, 24, closed: true), 2 * MathF.PI * MathF.PI * 0.09f, 0.02f);
Solid("Tube tapered", Geometry.Tube(helix, 200, u => 0.05f + 0.1f * u, 12, capped: true), float.NaN, 0f);
Solid("Displaced icosphere", Geometry.Icosahedron(1, 4).Displace((p, n) => 0.2f * new Noise(3).Fbm(p * 2)), float.NaN, 0f);
Solid("Mirrored sphere", Geometry.Sphere(1, 32, 16).Scale(-1, 1, 1), 4 / 3f * MathF.PI, 0.03f);
Solid("Merged + FlatNormals", Geometry.Merge(Geometry.Box(), Geometry.Sphere(0.4f).Translate(3, 0, 0)).FlatNormals(), 1 + 4 / 3f * MathF.PI * 0.064f, 0.03f);
Solid("Box ComputeNormals(30)", Geometry.Box().ComputeNormals(30), 1, 1e-4f);
Solid("Weld + ComputeNormals(180)", Geometry.Box(1, 1, 1, 3, 3, 3).Weld().ComputeNormals(180), 1, 1e-4f);

// ── 3. open shapes: normals agree with winding, uv in range ──
foreach (var (name, g) in new (string, Geometry)[]
{
    ("Plane", Geometry.Plane(2, 1, 4, 3)), ("Ground", Geometry.Ground(4, 4, 2, 2)), ("Circle", Geometry.Circle(1, 24)),
    ("Ring", Geometry.Ring(0.4f, 1, 24, 2)), ("Box", Geometry.Box(1, 2, 3, 2, 2, 2)), ("Sphere", Geometry.Sphere(1, 24, 12)),
    ("Cylinder", Geometry.Cylinder(1, 0.5f, 2, 24, 2)), ("Torus", Geometry.Torus()), ("TorusKnot", Geometry.TorusKnot()),
    ("Lathe", Geometry.Lathe(vase, 24)), ("Tube", Geometry.Tube(helix, 40, 0.1f, 8)), ("Capsule", Geometry.Capsule()),
    ("RoundedBox", Geometry.RoundedBox(1, 0.6f, 0.8f, 0.1f, 3)),
})
{
    var (min, max) = UvRange(g);
    // three.js shifts the pole vertices' u by ±0.5/widthSegments so each pole triangle samples its own column.
    float tu = name == "Sphere" ? 0.5f / 24 + 1e-5f : 1e-5f;
    Gate.Check($"uv in [0,1]: {name}", min.X >= -tu && min.Y >= -1e-5f && max.X <= 1 + tu && max.Y <= 1 + 1e-5f,
               $"u {min.X:F3}..{max.X:F3}  v {min.Y:F3}..{max.Y:F3}");
}
Gate.Check("ShapeFill faces +Z", Agreement(Geometry.ShapeFill(holed)) == 0 && Geometry.ShapeFill(holed).Normals.All(n => n == Vector3.UnitZ), "every triangle CCW seen from +Z");
var gp = Geometry.Plane(1, 1);
Gate.Check("UV v=0 is the TOP edge", gp.Uvs[0] == new Vector2(0, 0) && gp.Positions[0].Y > 0, $"vertex0 {gp.Positions[0]} uv {gp.Uvs[0]}");

// ── 4. earcut: area with holes, orientation, the z-order hashed path ──
Earcut("square − square hole", Shape.Rect(2, 2).AddHole(Shape.Rect(1, 1)), 12);
Earcut("star − circle", Shape.Star(5, 1, 0.4f).AddHole(Shape.Circle(0.15f)), 12);
var comb = new Shape(new[] { new Vector2(0, 0), new Vector2(6, 0), new Vector2(6, 1) }.Concat(
    Enumerable.Range(0, 6).SelectMany(i => new[] { new Vector2(5.8f - i, 1), new Vector2(5.8f - i, 3), new Vector2(5.2f - i, 3), new Vector2(5.2f - i, 1) }))
    .Append(new Vector2(0, 1)));
comb.AddHole(Shape.Rect(1, 0.4f, 1.5f, 0.5f)).AddHole(Shape.Rect(1, 0.4f, 4.5f, 0.5f));
Earcut("concave comb − 2 holes", comb, 12);
var blobN = new Noise(11);
var blob = new Shape(Enumerable.Range(0, 400).Select(i =>
{
    float a = i * Tau / 400; float r = 3 + 0.8f * blobN.Perlin(MathF.Cos(a) * 2 + 5, MathF.Sin(a) * 2 + 5);
    return new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
}));
for (int h = 0; h < 4; h++) blob.AddHole(Shape.RegularPolygon(9, 0.35f + 0.05f * h).Let(s => (Shape)new Shape(s.GetPoints(1).Select(p => p + new Vector2(-1.2f + h * 0.8f, (h % 2) * 0.7f - 0.3f)))));
Earcut("400-pt blob − 4 holes (hashed)", blob, 1);
var dup = new Shape(new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 0), new Vector2(2, 0), new Vector2(2, 2), new Vector2(1, 1), new Vector2(0, 2), new Vector2(0, 0) });
Earcut("duplicates + collinear", dup, 1);

// ── 5. curves ──
var crPts = new[] { new Vector3(0, 0, 0), new Vector3(1, 2, 0), new Vector3(3, 2, 1), new Vector3(4, 0, 3), new Vector3(6, 1, 3) };
foreach (var type in new[] { CatmullRomType.Centripetal, CatmullRomType.Chordal, CatmullRomType.CatmullRom })
{
    var cr = new CatmullRomCurve3(crPts, curveType: type);
    float err = crPts.Select((p, i) => Vector3.Distance(cr.GetPoint(i / (float)(crPts.Length - 1)), p)).Max();
    Gate.Check($"CatmullRom {type} through points", err < 1e-4f, $"max error {err:E1}");
}
var spaced = new CatmullRomCurve3(crPts).GetSpacedPoints(100);
var gaps = spaced.Zip(spaced.Skip(1), Vector3.Distance).ToArray();
float gMean = gaps.Average(), gDev = MathF.Sqrt(gaps.Select(x => (x - gMean) * (x - gMean)).Average());
Gate.Check("GetSpacedPoints equal spacing", gDev / gMean < 0.01f, $"cv {100 * gDev / gMean:F2}%");
var fr = new CatmullRomCurve3(crPts, closed: true).ComputeFrenetFrames(200, closed: true);
float orth = 0;
for (int i = 0; i <= 200; i++)
    orth = MathF.Max(orth, MathF.Max(MathF.Abs(Vector3.Dot(fr.Tangents[i], fr.Normals[i])), MathF.Abs(Vector3.Dot(fr.Normals[i], fr.Binormals[i]))));
Gate.Check("Frenet frames orthonormal", orth < 2e-3f, $"max |dot| {orth:E1}");
Gate.Check("closed frames meet", Vector3.Distance(fr.Normals[0], fr.Normals[200]) < 0.02f, $"|N0 − Nend| {Vector3.Distance(fr.Normals[0], fr.Normals[200]):F4}");
var bez = new CubicBezierCurve3(Vector3.Zero, new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0));
Gate.Check("Bezier tangent analytic ≈ numeric", Vector3.Distance(bez.GetTangent(0.3f), Vector3.Normalize(bez.GetPoint(0.3001f) - bez.GetPoint(0.2999f))) < 1e-2f, "");

// ── 6. geometry ops + export ──
var m16 = Geometry.Box().BuildMesh();
var big = Geometry.Plane(1, 1, 300, 300);
var m32 = big.BuildMesh();
Gate.Check("ToMesh 16-bit when it fits", m16.Indices16.Length == 36 && m16.Indices32.Length == 0 && m16.Stride == 8, $"{m16.Indices16.Length} u16, stride {m16.Stride}");
Gate.Check("ToMesh 32-bit past 65535 verts", big.VertexCount > 65535 && m32.Indices32.Length == big.Indices.Count && m32.Indices16.Length == 0, $"{big.VertexCount} verts → {m32.Indices32.Length} u32");
var colored = Geometry.Sphere(1, 8, 6).SetColor(new Vector4(1, 0.5f, 0.25f, 1)).BuildMesh();
Gate.Check("colours → stride 12, last 4 floats", colored.HasColors && colored.Stride == 12 && colored.VertexData[colored.ColorOffset + 1] == 0.5f, $"stride {colored.Stride}");
var cache = Geometry.Box();
var mA = cache.ToMesh(); var mB = cache.ToMesh(); cache.Translate(1, 0, 0); var mC = cache.ToMesh();
Gate.Check("ToMesh shared until edited", ReferenceEquals(mA, mB) && !ReferenceEquals(mB, mC), "same instance → instancing; edit → new mesh");
var cen = Geometry.Box(2, 4, 6).Translate(5, 5, 5).Center().GetBounds().Center;
Gate.Check("Center()", cen.Length() < 1e-5f, $"{cen}");
var smooth = Geometry.Box().ComputeNormals(180);
Gate.Check("ComputeNormals(180) welds corners", smooth.Normals.All(n => MathF.Abs(MathF.Abs(n.X) - 0.57735f) < 1e-3f), "every box corner → (±1,±1,±1)/√3");
var crisp = Geometry.Box().ComputeNormals(30);
Gate.Check("ComputeNormals(30) keeps box edges", crisp.VertexCount == 24 && crisp.Normals.All(n => MathF.Abs(n.Length() - 1) < 1e-4f && (MathF.Abs(n.X) == 1 || MathF.Abs(n.Y) == 1 || MathF.Abs(n.Z) == 1)), $"{crisp.VertexCount} verts");
var flat = Geometry.Sphere(1, 12, 8).FlatNormals();
int flatV = flat.VertexCount;
flat.MergeVertices();
Gate.Check("FlatNormals + MergeVertices", flatV == 3 * flat.TriangleCount && flat.VertexCount < flatV, $"{flatV} → {flat.VertexCount}");
var buv = Geometry.Box(2, 2, 2).BoxUV(1f);
var (bmin, bmax) = UvRange(buv);
Gate.Check("BoxUV world scale", MathF.Abs(bmax.X - bmin.X - 2) < 1e-4f && MathF.Abs(bmax.Y - bmin.Y - 2) < 1e-4f, $"span {bmax - bmin}");
// AO: a box on the ground — bottom-ring vertices darker than the top face; a cup darker inside.
var aoBox = Geometry.Box(1, 1, 1, 4, 4, 4).PlaceOnGround().BakeAO(48, ground: true);
float aoTop = AvgColor(aoBox, (p, n) => n.Y > 0.9f), aoLow = AvgColor(aoBox, (p, n) => MathF.Abs(n.Y) < 0.1f && p.Y < 0.3f);
Gate.Check("BakeAO: ground contact darkens", aoLow < aoTop - 0.1f, $"top {aoTop:F2}, bottom ring {aoLow:F2}");
var cupPath = new Path2D().MoveTo(0, 0);
cupPath.LineTo(0.5f, 0).LineTo(0.5f, 1).LineTo(0.45f, 1).LineTo(0.45f, 0.05f).LineTo(0, 0.05f);
var cup = Geometry.Lathe(cupPath.GetSpacedPoints(80), 32).BakeAO(48);
float aoIn = AvgColor(cup, (p, n) => p.Y < 0.3f && p.Y > 0.06f && new Vector2(p.X, p.Z).Length() < 0.46f);
float aoOut = AvgColor(cup, (p, n) => p.Y > 0.5f && new Vector2(p.X, p.Z).Length() > 0.49f && new Vector2(n.X, n.Z).Length() > 0.9f);
Gate.Check("BakeAO: cup darker inside", aoIn < aoOut - 0.2f, $"inside {aoIn:F2}, outside {aoOut:F2}");


// ── 6b. three.js r186 parity (BdvEngine.Three is the r186 reference, checked against three itself by check_three)
//        + groups, tangents, interleave, surface sampling, decals, bounds / sphere / ray / frustum maths ──
Gate.Blank();
{
    const double DPI = Math.PI;
    var vase10 = new List<Vector2>(); for (int i = 0; i < 10; i++) vase10.Add(new Vector2(MathF.Sin(i * 0.2f) * 10 + 5, (i - 5) * 2));
    var knot = new List<Vector3> { new(-10, 0, 10), new(-5, 5, 5), new(0, 0, 0), new(5, -5, 5), new(10, 0, 10), new(6, 8, -4) };
    T3.CatmullRomCurve3 TKnot(bool closed) => new(knot.Select(v => new T3.Vector3(v.X, v.Y, v.Z)).ToList(), closed);
    var parity = new (string, Func<Geometry>, Func<T3.BufferGeometry>, float)[]
    {
        ("box", () => Geometry.Box(), () => new T3.BoxGeometry(), 1e-6f),
        ("box segs", () => Geometry.Box(2, 3, 4, 2, 3, 4), () => new T3.BoxGeometry(2, 3, 4, 2, 3, 4), 1e-6f),
        ("plane", () => Geometry.Plane(4, 2, 5, 3), () => new T3.PlaneGeometry(4, 2, 5, 3), 1e-6f),
        ("circle sector", () => Geometry.Circle(2, 7, 0.5f, MathF.PI), () => new T3.CircleGeometry(2, 7, 0.5, DPI), 1e-6f),
        ("ring arc", () => Geometry.Ring(0.3f, 2, 9, 4, 0.2f, 4), () => new T3.RingGeometry(0.3, 2, 9, 4, 0.2, 4), 1e-6f),
        ("sphere", () => Geometry.Sphere(), () => new T3.SphereGeometry(), 1e-6f),
        ("sphere partial", () => Geometry.Sphere(2, 12, 9, 0.3f, MathF.PI, 0.4f, 1.8f), () => new T3.SphereGeometry(2, 12, 9, 0.3, DPI, 0.4, 1.8), 1e-6f),
        ("cylinder", () => Geometry.Cylinder(), () => new T3.CylinderGeometry(), 1e-6f),
        ("cylinder open arc", () => Geometry.Cylinder(0.5f, 1.5f, 3, 10, 4, true, 0.5f, 4), () => new T3.CylinderGeometry(0.5, 1.5, 3, 10, 4, true, 0.5, 4), 1e-6f),
        ("cylinder tapered", () => Geometry.Cylinder(0.7f, 1.2f, 2, 16, 3), () => new T3.CylinderGeometry(0.7, 1.2, 2, 16, 3), 1e-6f),
        ("cone", () => Geometry.Cone(1.5f, 3, 12, 3, false, 0.2f, 5), () => new T3.ConeGeometry(1.5, 3, 12, 3, false, 0.2, 5), 1e-6f),
        ("torus arc", () => Geometry.Torus(2, 0.5f, 8, 30, MathF.PI * 1.5f), () => new T3.TorusGeometry(2, 0.5, 8, 30, DPI * 1.5), 1e-6f),
        ("torus knot", () => Geometry.TorusKnot(), () => new T3.TorusKnotGeometry(), 3e-5f),
        ("icosahedron d1", () => Geometry.Icosahedron(1.5f, 1), () => new T3.IcosahedronGeometry(1.5, 1), 1e-6f),
        ("octahedron d2", () => Geometry.Octahedron(1.2f, 2), () => new T3.OctahedronGeometry(1.2, 2), 1e-6f),
        ("tetrahedron d1", () => Geometry.Tetrahedron(0.8f, 1), () => new T3.TetrahedronGeometry(0.8, 1), 1e-6f),
        ("dodecahedron d1", () => Geometry.Dodecahedron(1.3f, 1), () => new T3.DodecahedronGeometry(1.3, 1), 1e-6f),
        ("lathe partial", () => Geometry.Lathe(vase10, 20, 0.2f, MathF.PI * 1.7f), () => new T3.LatheGeometry(vase10.Select(v => new T3.Vector2(v.X, v.Y)).ToList(), 20, 0.2, DPI * 1.7), 1e-5f),
        // tube frames follow the curve tangents: the engine's are analytic, three's a finite difference (≈ 2e-4 off)
        ("tube", () => Geometry.Tube(new CatmullRomCurve3(knot), 40, 0.3f, 6), () => new T3.TubeGeometry(TKnot(false), 40, 0.3, 6, false), 2e-4f),
    };
    foreach (var (name, mk, tk, tol) in parity) Parity(name, mk(), tk(), tol, normals: !name.StartsWith("lathe"));
    {
        // closed tube: three's tangent at t = 0 and 1 is a one-sided difference, so its first frame is tilted ~1°; the
        // engine's frames close exactly. Same tube within 3 mm on a 20 m curve; the seam meets.
        var tn = Geometry.Tube(new CatmullRomCurve3(knot, closed: true), 50, 0.25f, 8, true); var tt = new T3.TubeGeometry(TKnot(true), 50, 0.25, 8, true);
        var tp = tt.getAttribute("position"); float e = 0;
        for (int i = 0; i < tn.VertexCount; i++) e = MathF.Max(e, Vector3.Distance(tn.Positions[i], new Vector3((float)tp.getX(i), (float)tp.getY(i), (float)tp.getZ(i))));
        float seam = 0; for (int j = 0; j <= 8; j++) seam = MathF.Max(seam, Vector3.Distance(tn.Positions[j], tn.Positions[50 * 9 + j]));
        Gate.Check("three parity: tube closed", tn.VertexCount == tp.count && e < 5e-3f && seam < 1e-4f, $"{tn.VertexCount} v, max Δ {e:E1} m (three's end tangents are one-sided); seam gap {seam:E1}");
    }

    // Extrude: three's output is non-indexed (3 vertices per triangle); the engine's is indexed. Same triangles, in order.
    var holedN = HoledShape();
    var holedT = HoledShapeT();
    var exN = Geometry.Extrude(holedN, depth: 1.5f, bevelThickness: 0.3f, bevelSize: 0.2f, bevelOffset: 0.05f, bevelSegments: 4, curveSegments: 8, smoothAngle: 0);
    var exT = new T3.ExtrudeGeometry(holedT, new T3.ExtrudeGeometryOptions { depth = 1.5, bevelEnabled = true, bevelThickness = 0.3, bevelSize = 0.2, bevelOffset = 0.05, bevelSegments = 4, curveSegments = 8 });
    var exPos = exT.getAttribute("position");
    // the caps' earcut triangles come out in a different order; compare what they cover, group by group
    float capN = 0, capT = 0, sideN = 0, sideT = 0;
    for (int i = 0; i < exN.Indices.Count; i += 3)
    {
        float a = 0.5f * Vector3.Cross(exN.Positions[exN.Indices[i + 1]] - exN.Positions[exN.Indices[i]], exN.Positions[exN.Indices[i + 2]] - exN.Positions[exN.Indices[i]]).Length();
        if (i < exN.Groups[1].Start) capN += a; else sideN += a;
    }
    for (int i = 0; i + 2 < exPos.count; i += 3)
    {
        var A = new Vector3((float)exPos.getX(i), (float)exPos.getY(i), (float)exPos.getZ(i)); var B = new Vector3((float)exPos.getX(i + 1), (float)exPos.getY(i + 1), (float)exPos.getZ(i + 1)); var C = new Vector3((float)exPos.getX(i + 2), (float)exPos.getY(i + 2), (float)exPos.getZ(i + 2));
        float a = 0.5f * Vector3.Cross(B - A, C - A).Length();
        if (i < exT.groups[1].start) capT += a; else sideT += a;
    }
    exT.computeBoundingBox();
    var exB = exN.GetBounds();
    float exBd = MathF.Max(Vector3.Distance(exB.Min, V(exT.boundingBox!.min)), Vector3.Distance(exB.Max, V(exT.boundingBox!.max)));
    Gate.Check("three parity: extrude bevel + holes", exN.Indices.Count == exPos.count && SameGroups(exN, exT) && MathF.Abs(capN - capT) < 1e-4f * capT && MathF.Abs(sideN - sideT) < 1e-4f * sideT && exBd < 1e-5f,
        $"{exN.TriangleCount} triangles (three {exPos.count / 3}), same groups; cap area {capN:F4} vs {capT:F4}, side area {sideN:F4} vs {sideT:F4}, bounds Δ {exBd:E1}; indexed: {exN.VertexCount} vertices vs three's {exPos.count}");

    // curves
    foreach (var type in new[] { (CatmullRomType.Centripetal, "centripetal"), (CatmullRomType.Chordal, "chordal"), (CatmullRomType.CatmullRom, "catmullrom") })
        foreach (bool closed in new[] { false, true })
        {
            var cn = new CatmullRomCurve3(knot, closed, type.Item1, 0.3f);
            var ct = new T3.CatmullRomCurve3(knot.Select(v => new T3.Vector3(v.X, v.Y, v.Z)).ToList(), closed, type.Item2, 0.3);
            float e = 0, et = 0, ef = 0;
            for (int i = 0; i <= 40; i++)
            {
                double u = i / 40.0;
                e = MathF.Max(e, Vector3.Distance(cn.GetPoint((float)u), V(ct.getPoint(u))));
                e = MathF.Max(e, Vector3.Distance(cn.GetPointAt((float)u), V(ct.getPointAt(u))));
                if (!closed || (i > 0 && i < 40)) et = MathF.Max(et, Vector3.Distance(cn.GetTangentAt((float)u), V(ct.getTangentAt(u))));
            }
            var sn = cn.GetSpacedPoints(30); var st = ct.getSpacedPoints(30);
            for (int i = 0; i < sn.Length; i++) e = MathF.Max(e, Vector3.Distance(sn[i], V(st[i])));
            var fn = cn.ComputeFrenetFrames(30, closed); var ft = ct.computeFrenetFrames(30, closed);
            if (!closed) for (int i = 0; i <= 30; i++) ef = MathF.Max(ef, MathF.Max(Vector3.Distance(fn.Normals[i], V(ft.normals[i])), Vector3.Distance(fn.Binormals[i], V(ft.binormals[i]))));
            else ef = MathF.Max(Vector3.Distance(fn.Normals[0], fn.Normals[30]), Vector3.Distance(fn.Tangents[0], fn.Tangents[30]));   // the loop closes
            Gate.Check($"three parity: CatmullRom {type.Item2}{(closed ? " closed" : "")}", e < 5e-5f && et < 1e-3f && ef < 1e-3f && MathF.Abs(cn.GetLength() - (float)ct.getLength()) < 1e-3f,
                $"getPoint/At + spaced points Δ {e:E1} (20 m curve); tangents Δ {et:E1} (analytic vs three's finite difference); {(closed ? "frames close the loop" : "Frenet frames")} Δ {ef:E1}; length {cn.GetLength():F4} vs {ct.getLength():F4}");
        }
    {
        var qn = new QuadraticBezierCurve3(new(0, 0, 0), new(1, 2, 0), new(3, 0, 1)); var qt = new T3.QuadraticBezierCurve3(new(0, 0, 0), new(1, 2, 0), new(3, 0, 1));
        var bn = new CubicBezierCurve3(new(0, 0, 0), new(0, 1, 0), new(1, 1, 2), new(1, 0, 0)); var bt = new T3.CubicBezierCurve3(new(0, 0, 0), new(0, 1, 0), new(1, 1, 2), new(1, 0, 0));
        float e = 0, et = 0;
        for (int i = 0; i <= 20; i++)
        {
            double u = i / 20.0;
            e = MathF.Max(e, Vector3.Distance(qn.GetPoint((float)u), V(qt.getPoint(u)))); e = MathF.Max(e, Vector3.Distance(qn.GetPointAt((float)u), V(qt.getPointAt(u))));
            e = MathF.Max(e, Vector3.Distance(bn.GetPoint((float)u), V(bt.getPoint(u)))); e = MathF.Max(e, Vector3.Distance(bn.GetPointAt((float)u), V(bt.getPointAt(u))));
            et = MathF.Max(et, Vector3.Distance(bn.GetTangentAt((float)u), V(bt.getTangentAt(u))));
        }
        Gate.Check("three parity: Bezier curves", e < 2e-6f && et < 1e-3f, $"quadratic + cubic getPoint / getPointAt Δ {e:E1}; tangents Δ {et:E1} (analytic vs finite difference)");
    }

    // BufferGeometryUtils
    foreach (var (mvName, mvN, mvT) in new (string, Geometry, T3.BufferGeometry)[]
    {
        ("sphere", Geometry.Sphere(1, 12, 8).MergeVertices(), T3.BufferGeometryUtils.mergeVertices(new T3.SphereGeometry(1, 12, 8))),
        ("icosahedron (non-indexed, 1e-3)", Geometry.Icosahedron(1, 1).MergeVertices(1e-3f), T3.BufferGeometryUtils.mergeVertices(new T3.IcosahedronGeometry(1, 1), 1e-3)),
    })
        Parity("mergeVertices " + mvName, mvN, mvT, 1e-6f, normals: true);
    var niN = Geometry.TorusKnot(1, 0.4f, 32, 6).Unindex(); var niT = new T3.TorusKnotGeometry(1, 0.4, 32, 6).toNonIndexed();
    Gate.Check("three parity: toNonIndexed", niN.VertexCount == niT.getAttribute("position").count, $"{niN.VertexCount} vertices");
    var cvN = Geometry.Icosahedron(1, 2).Displace((p, n) => 0.1f * MathF.Sin(p.X * 7)).MergeVertices(); cvN.ComputeNormals();
    var cvT = new T3.BufferGeometry();
    {
        var pos = new List<double>(); foreach (var p in cvN.Positions) { pos.Add(p.X); pos.Add(p.Y); pos.Add(p.Z); }
        cvT.setAttribute("position", new T3.Float32BufferAttribute(pos, 3)); cvT.setIndex(cvN.Indices.ToList()); cvT.computeVertexNormals();
        var tn = cvT.getAttribute("normal"); float e = 0;
        for (int i = 0; i < cvN.VertexCount; i++) e = MathF.Max(e, Vector3.Distance(cvN.Normals[i], new Vector3((float)tn.getX(i), (float)tn.getY(i), (float)tn.getZ(i))));
        Gate.Check("three parity: computeVertexNormals", e < 1e-5f, $"max Δ {e:E1} over {cvN.VertexCount} vertices");
    }
    {
        var g = Geometry.Sphere(1, 16, 12); var tg = g.ComputeTangents();
        var t = new T3.SphereGeometry(1, 16, 12); t.computeTangents(); var ta = t.getAttribute("tangent");
        float e = 0; int wOpp = 0, n = 0;
        for (int i = 0; i < g.VertexCount; i++)
        {
            if (MathF.Abs(g.Positions[i].Y) > 0.999f) continue;   // poles: no u gradient
            n++;
            e = MathF.Max(e, Vector3.Distance(new Vector3(tg[i].X, tg[i].Y, tg[i].Z), new Vector3((float)ta.getX(i), (float)ta.getY(i), (float)ta.getZ(i))));
            if (MathF.Sign(tg[i].W) == -MathF.Sign((float)ta.getW(i))) wOpp++;
        }
        Gate.Check("three parity: computeTangents", e < 1e-4f && wOpp == n, $"tangent xyz Δ ≤ {e:E1}; handedness opposite at {wOpp}/{n} (the engine's v is flipped, so the bitangent is too)");
    }
    var mg = Geometry.MergeWithGroups(Geometry.Box(1, 1, 1, 2, 2, 2), Geometry.Sphere(0.7f, 12, 8).Translate(2, 0, 0));
    var mgT = T3.BufferGeometryUtils.mergeGeometries(new List<T3.BufferGeometry> { new T3.BoxGeometry(1, 1, 1, 2, 2, 2), new T3.SphereGeometry(0.7, 12, 8).translate(2, 0, 0) }, true)!;
    var split = Geometry.Box().SplitByGroups();
    Gate.Check("groups: mergeGeometries(useGroups) + split per material", SameGroups(mg, mgT) && split.Length == 6 && split.All(s => s.Geometry.TriangleCount == 2 && s.Geometry.VertexCount == 4),
        $"{mg.Groups.Count} groups == three; box → {split.Length} parts of 2 triangles");
    var ilv = new float[Geometry.Stride(VertexChannels.Standard | VertexChannels.Tangent) * 24];
    int stride = Geometry.Box().WriteInterleaved(ilv, VertexChannels.Standard | VertexChannels.Tangent);
    Gate.Check("interleave: one buffer, chosen channels", stride == 12 && ilv[12 * 5 + 3] == Geometry.Box().Normals[5].X && MathF.Abs(ilv[12 * 5 + 8] * ilv[12 * 5 + 8] + ilv[12 * 5 + 9] * ilv[12 * 5 + 9] + ilv[12 * 5 + 10] * ilv[12 * 5 + 10] - 1) < 1e-4f,
        $"stride {stride} (pos 3 + normal 3 + uv 2 + tangent 4)");

    // surface sampler: area-proportional, on the surface, weighted, deterministic, fast
    {
        var box = Geometry.Box(1, 2, 3);
        var smp = new SurfaceSampler(box);
        var pts = new SurfaceSample[200_000];
        var sw = Stopwatch.StartNew(); smp.SampleParallel(pts, seed: 5); double ms = sw.Elapsed.TotalMilliseconds;
        var face = new int[6];
        foreach (var p in pts) face[box.Groups.FindIndex(gr => p.Triangle * 3 >= gr.Start && p.Triangle * 3 < gr.Start + gr.Count)]++;
        float[] areas = { 6, 6, 3, 3, 2, 2 };
        float worst = 0; for (int f = 0; f < 6; f++) worst = MathF.Max(worst, MathF.Abs(face[f] / (float)pts.Length - areas[f] / 22) / (areas[f] / 22));
        float off = pts.Max(p => MathF.Min(MathF.Abs(MathF.Abs(p.Position.X) - 0.5f), MathF.Min(MathF.Abs(MathF.Abs(p.Position.Y) - 1), MathF.Abs(MathF.Abs(p.Position.Z) - 1.5f))));
        var again = new SurfaceSample[1000]; smp.Sample(again, seed: 5);
        bool det = again.AsSpan().SequenceEqual(pts.AsSpan(0, 1000));
        var wsmp = new SurfaceSampler(box, v => box.Positions[v].Y > 0 ? 1 : 0);
        var wp = new SurfaceSample[5000]; wsmp.Sample(wp, 3);
        Gate.Check("SurfaceSampler: area-weighted, on the surface", worst < 0.02f && off < 1e-5f, $"face shares within {worst * 100:F1}% of area; off-surface ≤ {off:E1}");
        Gate.Check("SurfaceSampler: weights, deterministic, fast", det && wp.All(p => p.Position.Y > -1 + 1e-4f), $"weight 0 below y=0 → nothing on the bottom face; serial == parallel; 200k samples in {ms:F1} ms");
    }

    // decals: clipped to the box, hugging the surface, uv over the box face; same area as three's DecalGeometry
    {
        var sphere = Geometry.Sphere(1, 64, 32);
        var pos = new Vector3(0.6f, 0.6f, 0.53f); pos = Vector3.Normalize(pos);
        var rot = Decal.Facing(pos, 0.4f); var size = new Vector3(0.5f, 0.3f, 0.6f);
        var d = Decal.Project(sphere, Matrix4x4.Identity, pos, rot, size);
        Matrix4x4.Invert(Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(pos), out var toDecal);
        float inBox = d.Positions.Max(p => { var q = Vector3.Abs(Vector3.Transform(p, toDecal)) - size / 2; return MathF.Max(q.X, MathF.Max(q.Y, q.Z)); });
        float onSurf = d.Positions.Max(p => MathF.Abs(p.Length() - 1));
        var (uvMin, uvMax) = UvRange(d);
        var tMesh = new T3.Mesh(new T3.SphereGeometry(1, 64, 32), new T3.MeshBasicMaterial()); tMesh.updateMatrixWorld();
        var tq = new T3.Quaternion(rot.X, rot.Y, rot.Z, rot.W); var te = new T3.Euler().setFromQuaternion(tq);
        var td = new T3.DecalGeometry(tMesh, new T3.Vector3(pos.X, pos.Y, pos.Z), te, new T3.Vector3(size.X, size.Y, size.Z));
        float areaN = Area(d), areaT = AreaT(td);
        Gate.Check("Decal: inside the box, on the surface, uv 0..1", d.TriangleCount > 50 && inBox < 1e-4f && onSurf < 2e-3f && uvMin.X > -1e-4f && uvMax.X < 1 + 1e-4f && uvMin.Y > -1e-4f && uvMax.Y < 1 + 1e-4f,
            $"{d.TriangleCount} triangles, box excess ≤ {inBox:E1}, |r − 1| ≤ {onSurf:E1}");
        Gate.Check("Decal: same area as three's DecalGeometry", MathF.Abs(areaN - areaT) < 1e-3f * areaT, $"area {areaN:F5} vs three {areaT:F5}");
    }

    // bounds / sphere / ray / frustum maths vs three's Box3 / Sphere / Ray / Frustum
    {
        var r = new Random(77); float e = 0; int mism = 0;
        for (int it = 0; it < 300; it++)
        {
            var pts = Enumerable.Range(0, 12).Select(_ => new Vector3(r.NextSingle() * 4 - 2, r.NextSingle() * 4 - 2, r.NextSingle() * 4 - 2)).ToArray();
            var tp = pts.Select(p => new T3.Vector3(p.X, p.Y, p.Z)).ToList();
            var b = BoundsMath.FromPoints(pts); var tb = new T3.Box3().setFromPoints(tp);
            var s = BoundingSphere.FromPoints(pts); var ts = new T3.Sphere().setFromPoints(tp);
            e = MathF.Max(e, MathF.Max(Vector3.Distance(b.Min, V(tb.min)), Vector3.Distance(s.Center, V(ts.center)) + MathF.Abs(s.Radius - (float)ts.radius)));
            var m = Matrix4x4.CreateFromYawPitchRoll(r.NextSingle(), r.NextSingle(), r.NextSingle()) * Matrix4x4.CreateTranslation(1, 2, 3);
            var tm = new T3.Matrix4(); tm.set(m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43, m.M14, m.M24, m.M34, m.M44);
            var bt = b.Transform(m); var tbt = tb.clone().applyMatrix4(tm);
            e = MathF.Max(e, MathF.Max(Vector3.Distance(bt.Min, V(tbt.min)), Vector3.Distance(bt.Max, V(tbt.max))));
            var q = new Vector3(r.NextSingle() * 6 - 3, r.NextSingle() * 6 - 3, r.NextSingle() * 6 - 3);
            e = MathF.Max(e, MathF.Abs(b.DistanceTo(q) - (float)tb.distanceToPoint(new T3.Vector3(q.X, q.Y, q.Z))));
            var o = new Vector3(r.NextSingle() * 8 - 4, r.NextSingle() * 8 - 4, 5); var dir = Vector3.Normalize(new Vector3(r.NextSingle() - 0.5f, r.NextSingle() - 0.5f, -1));
            var ray = new Ray(o, dir); var tr = new T3.Ray(new T3.Vector3(o.X, o.Y, o.Z), new T3.Vector3(dir.X, dir.Y, dir.Z));
            bool hb = ray.Intersect(b, out float t1); var thb = tr.intersectBox(tb, new T3.Vector3());
            bool hs = ray.Intersect(s, out float t2); var ths = tr.intersectSphere(ts, new T3.Vector3());
            if (hb != (thb != null) || hs != (ths != null)) mism++;
            if (hb && thb != null) e = MathF.Max(e, Vector3.Distance(ray.At(t1), V(thb)));
            if (hs && ths != null) e = MathF.Max(e, Vector3.Distance(ray.At(t2), V(ths)));
            bool ht = ray.IntersectTriangle(pts[0], pts[1], pts[2], false, out float t3, out _, out _); var tht = tr.intersectTriangle(tp[0], tp[1], tp[2], false, new T3.Vector3());
            if (ht != (tht != null)) mism++; else if (ht) e = MathF.Max(e, Vector3.Distance(ray.At(t3), V(tht!)));
            float dsq = ray.DistanceSquaredToSegment(pts[3], pts[4], out _, out _); double tdsq = tr.distanceSqToSegment(tp[3], tp[4]);
            e = MathF.Max(e, MathF.Abs(dsq - (float)tdsq));
            if (b.Intersects(pts[5], pts[6], pts[7]) != tb.intersectsTriangle(new T3.Triangle(tp[5], tp[6], tp[7]))) mism++;
        }
        Gate.Check("Bounds / BoundingSphere / Ray == three's Box3 / Sphere / Ray", e < 1e-4f && mism == 0, $"300 random cases: max Δ {e:E1}, {mism} disagreements (box, sphere, transform, distances, ray hits, triangle tests)");
        var vp = Matrix4x4.CreateLookAt(new(0, 0, 5), Vector3.Zero, Vector3.UnitY) * Matrix4x4.CreatePerspectiveFieldOfView(1, 1.5f, 0.1f, 50);
        var fr2 = new Frustum(vp);
        Gate.Check("Frustum: spheres and points", fr2.Contains(Vector3.Zero) && !fr2.Contains(new Vector3(0, 0, 6)) && fr2.Intersects(new BoundingSphere(new(0, 4, 0), 3)) && !fr2.Intersects(new BoundingSphere(new(40, 0, 0), 1)),
            "inside / behind / overlapping / far off");
    }
}

// ── 7. textures: tileability, normal-map convention, timings ──
var noise = new Noise(5);
foreach (var kind in Enum.GetValues<NoiseKind>())
    Tile($"noise {kind}", FloatMap.Noise(128, kind, frequency: 4, seed: 2).Data, 128);
Tile("noise Fbm 7 octaves", FloatMap.Noise(256, NoiseKind.Fbm, frequency: 3, octaves: 7, seed: 9).Data, 256);
foreach (var (name, f) in new (string, Func<int, SurfaceMaps>)[]
{
    ("Bricks", s => Patterns.Bricks(s, seed: 2)), ("Ashlar", s => Patterns.Ashlar(s, seed: 3)),
    ("Planks", s => Patterns.Planks(s, seed: 4)), ("Planks vertical", s => Patterns.Planks(s, vertical: true, maxJoints: 0, seed: 5)),
    ("Cobbles", s => Patterns.Cobbles(s, seed: 5)), ("Tiles", s => Patterns.Tiles(s, seed: 6)),
    ("Ground", s => Patterns.Ground(s, seed: 7)), ("Metal", s => Patterns.Metal(s, seed: 8)),
})
{
    var m = f(256);
    Tile($"{name} albedo", Lum(m.Albedo), 256);
    Tile($"{name} height", m.Height.Data, 256);
    Tile($"{name} normal", Lum(m.NormalMap()), 256);
}
var painter = new TexturePainter(128).Clear(Rgba.Gray(0.2f));
painter.FillCircle(120, 64, 30, Rgba.Gray(0.9f)).Line(-10, 10, 140, 30, 5, Rgba.Gray(0.6f)).Blur(2);
Tile("painter draws across edges", Lum(painter), 128);
var control = new FloatMap(128).GenerateUV((u, v) => noise.Perlin(u * 5.3f, v * 5.3f));
float ctrl = SeamRatio(control.Data, 128);
Gate.Check("control: non-tileable noise is caught", ctrl > 3f, $"seam/interior {ctrl:F1} (must be large)");

var dome = new FloatMap(64).Generate((x, y) => MathF.Max(0, 1 - ((x - 32) * (x - 32) + (y - 32) * (y - 32)) / 400f));
var dn = dome.ToNormalMap(0.2f);
var above = dn[32, 20]; var right = dn[44, 32]; var centre = dn[32, 32];
Gate.Check("normal map: green = up the image", above.Y > 0.6f && MathF.Abs(above.X - 0.5f) < 0.02f, $"above dome G={above.Y:F2}");
Gate.Check("normal map: red = right", right.X > 0.6f && MathF.Abs(right.Y - 0.5f) < 0.02f, $"right of dome R={right.X:F2}");
Gate.Check("normal map: flat top = (0.5,0.5,1)", MathF.Abs(centre.X - 0.5f) < 0.02f && centre.Z > 0.99f, $"{centre}");
var orm = TextureMaps.PackOrm(new FloatMap(4, 4, 0.3f), new FloatMap(4, 4, 0.6f), null, metalnessConst: 0.9f);
Gate.Check("PackOrm R=AO G=rough B=metal", orm.Pixels[5] == new Vector4(0.3f, 0.6f, 0.9f, 1f), $"{orm.Pixels[5]}");
Gate.Check("Rgba.Hex", Rgba.Hex("#ff8000") == new Vector4(1, 128 / 255f, 0, 1) && Rgba.Hex("#fff") == Vector4.One, "");

Gate.Blank();
foreach (var (name, f) in new (string, Func<object>)[]
{
    ("Bricks", () => Patterns.Bricks(512)), ("Ashlar", () => Patterns.Ashlar(512)), ("Planks", () => Patterns.Planks(512)),
    ("Cobbles", () => Patterns.Cobbles(512)), ("Tiles", () => Patterns.Tiles(512)), ("Ground", () => Patterns.Ground(512)),
    ("Metal", () => Patterns.Metal(512)), ("Fbm noise", () => FloatMap.Noise(512, NoiseKind.Fbm, 4, 6)),
    ("Voronoi edge", () => FloatMap.Noise(512, NoiseKind.VoronoiEdge, 8)),
    ("Normal map", () => FloatMap.Noise(512).ToNormalMap()), ("Blur r8", () => new TexturePainter(512).Blur(8)),
})
{
    f();                                   // warm (JIT, thread pool)
    var sw = Stopwatch.StartNew();
    f();
    double ms = sw.Elapsed.TotalMilliseconds;
    Gate.Check($"512² {name} fast", ms < 400, $"{ms,6:F1} ms");
}
#if DEBUG
Gate.Info("(Debug build — `dotnet run` default. Release is ~3–5× faster: 6–35 ms per 512² map.)");
#endif

// ── 8. rendered: normal probe (winding), colour probe (vertex colours), lit vs empty ──
Gate.Blank();
var normals = Shot("normals", "--probe", "normals", "--noground");
var colors = Shot("colors", "--probe", "colors", "--noground");
var lit = Shot("lit");
var emptyShot = Shot("empty", "--empty");
var objs = normals.Objs;
Gate.Check("probe found every object", objs.Count == 11, $"{objs.Count} OBJ lines");
var nImg = GateImage.Load(normals.Png);
foreach (var (name, u, v) in objs)
{
    var (r, g, b, covered) = Patch(nImg, u, v, 2);
    float nz = b / 255f * 2 - 1;
    Gate.Check($"{name}: visible & facing camera", covered && nz > 0.2f, $"rgb ({r:F0},{g:F0},{b:F0}) → view n.z {nz:F2}");
}
var cImg = GateImage.Load(colors.Png);
var rock = objs.First(o => o.Name == "rock");
var (rockMin, rockMean) = Region(cImg, rock.U, rock.V, 0.05f);
var crate = objs.First(o => o.Name == "crate");
var (crateMin, _) = Region(cImg, crate.U, crate.V, 0.02f);
Gate.Check("vertex colours reach the GPU (rock AO)", rockMin < 200 && rockMean > 150, $"rock min {rockMin:F0}, mean {rockMean:F0}");
Gate.Check("uncoloured mesh stays white", crateMin > 250, $"crate min {crateMin:F0}");
var lImg = GateImage.Load(lit.Png); var eImg = GateImage.Load(emptyShot.Png);
int visibleLit = objs.Count(o => Diff(lImg, eImg, o.U, o.V) > 30);
Gate.Check("lit render shows every object", visibleLit == objs.Count, $"{visibleLit}/{objs.Count} centres differ from the empty floor");


// ── 9. raycaster, decals, sampler in a live scene (sketches/geometry_tools_test.cs) + speed vs three.js r186 in V8 ──
Gate.Blank();
{
    string png = Gate.TempFile($"geometry_tools_{Gate.Backend}.png");
    var run = Gate.RunSketch("sketches/geometry_tools_test.cs", "--size", "1280x720", "--frames", "12", "--shot", png);
    var lines = run.Split('\n').Where(l => l.StartsWith("TEST ")).ToList();
    foreach (var l in lines)
    {
        var parts = l.Split(' ', 4);
        Gate.Check($"live: {parts[1]}", parts[2] == "ok", parts.Length > 3 ? parts[3].Trim() : "");
    }
    Gate.Check("live: every scene test ran", lines.Count >= 13 && Gate.Has(run, "TESTS "), $"{lines.Count} tests → {png}");
    var pj = Gate.Text(run, @"PERFJSON (\{[^\n]*\})");
    string threeFile = Path.Combine(Gate.Root, "tools", "baselines", "geometry", "perf_three.json");
    if (pj != null && File.Exists(threeFile))
    {
        var n = System.Text.Json.JsonDocument.Parse(pj).RootElement; var t = System.Text.Json.JsonDocument.Parse(File.ReadAllText(threeFile)).RootElement;
        double D(System.Text.Json.JsonElement e, string k) => e.GetProperty(k).GetDouble();
        Gate.Check("raycast == three's hits, faster", D(n, "rayHits") == D(t, "rayHits") && D(n, "rayMs") < D(t, "rayMs"),
            $"1000 rays × {D(n, "tris"):F0} triangles: {D(n, "rayMs"):F1} ms ({n.GetProperty("config").GetString()}, BVH built once in {D(n, "bvhMs"):F0} ms) vs three {D(t, "rayMs"):F0} ms; {D(n, "rayHits"):F0} hits both");
        Gate.Check("decal faster than three's DecalGeometry", D(n, "decalMs") < D(t, "decalMs") && Math.Abs(D(n, "decalTris") - D(t, "decalTris")) <= 0.02 * D(t, "decalTris"),
            $"{D(n, "decalMs"):F2} ms vs three {D(t, "decalMs"):F1} ms; {D(n, "decalTris"):F0} vs {D(t, "decalTris"):F0} triangles");
        Gate.Check("surface sampler vs three's MeshSurfaceSampler", D(n, "sampleParallelMs") < D(t, "sampleMs"),
            $"build {D(n, "samplerBuildMs"):F1} ms vs {D(t, "samplerBuildMs"):F1}; 100k samples {D(n, "sampleMs"):F1} ms serial, {D(n, "sampleParallelMs"):F1} ms parallel vs three {D(t, "sampleMs"):F1} ms");
    }
    else Gate.Check("perf numbers", false, pj == null ? "no PERFJSON line" : $"missing {threeFile} (node tools/baselines/geometry/perf_three.mjs)");
}

return Gate.Report("GEOMETRY PASS — generators, earcut, curves, textures and render all check out", "GEOMETRY FAIL");


// ═══ three parity helpers ═══
static Vector3 V(T3.Vector3 v) => new((float)v.x, (float)v.y, (float)v.z);
static void Parity(string name, Geometry g, T3.BufferGeometry t, float tol, bool normals)
{
    tol *= MathF.Max(1, g.GetBounds().Size.Length() * 0.5f);   // float vs double: relative to the model's size
    var pos = t.getAttribute("position"); var nor = t.getAttribute("normal"); var uv = t.getAttribute("uv");
    int n = pos.count; var idx = t.getIndex();
    var ti = new List<int>();
    if (idx != null) for (int i = 0; i < idx.count; i++) ti.Add((int)idx.getX(i)); else for (int i = 0; i < n; i++) ti.Add(i);
    float dp = 0, dn = 0, du = 0;
    if (g.VertexCount == n)
        for (int i = 0; i < n; i++)
        {
            dp = MathF.Max(dp, Vector3.Distance(g.Positions[i], new Vector3((float)pos.getX(i), (float)pos.getY(i), (float)pos.getZ(i))));
            if (normals) dn = MathF.Max(dn, Vector3.Distance(g.Normals[i], new Vector3((float)nor.getX(i), (float)nor.getY(i), (float)nor.getZ(i))));
            du = MathF.Max(du, Vector2.Distance(g.Uvs[i], new Vector2((float)uv.getX(i), 1 - (float)uv.getY(i))));
        }
    bool ok = g.VertexCount == n && g.Indices.SequenceEqual(ti) && dp < tol && dn < tol * 10 && du < 1e-5f && SameGroups(g, t);
    Gate.Check($"three parity: {name}", ok, $"{g.VertexCount} v, {g.TriangleCount} t, same index order; Δ position {dp:E1}{(normals ? $" normal {dn:E1}" : " (normals: see doc)")} uv {du:E1} (v = 1 − v_three); groups {g.Groups.Count}");
}
static bool SameGroups(Geometry g, T3.BufferGeometry t)
    => g.Groups.Count == t.groups.Count && g.Groups.Zip(t.groups).All(p => p.First.Start == p.Second.start && p.First.Count == (int)p.Second.count && p.First.MaterialIndex == p.Second.materialIndex);
static float Area(Geometry g) { double a = 0; for (int i = 0; i < g.Indices.Count; i += 3) a += 0.5 * Vector3.Cross(g.Positions[g.Indices[i + 1]] - g.Positions[g.Indices[i]], g.Positions[g.Indices[i + 2]] - g.Positions[g.Indices[i]]).Length(); return (float)a; }
static float AreaT(T3.BufferGeometry t)
{
    var p = t.getAttribute("position"); double a = 0;
    for (int i = 0; i + 2 < p.count; i += 3)
    {
        var A = new Vector3((float)p.getX(i), (float)p.getY(i), (float)p.getZ(i)); var B = new Vector3((float)p.getX(i + 1), (float)p.getY(i + 1), (float)p.getZ(i + 1)); var C = new Vector3((float)p.getX(i + 2), (float)p.getY(i + 2), (float)p.getZ(i + 2));
        a += 0.5 * Vector3.Cross(B - A, C - A).Length();
    }
    return (float)a;
}
static Shape HoledShape()
{
    var s = new Shape(); s.MoveTo(-2, -1.5f); s.LineTo(2, -1.5f); s.QuadraticCurveTo(2.6f, -1.5f, 2.6f, -0.9f); s.LineTo(2.6f, 1.2f);
    s.BezierCurveTo(2.6f, 1.8f, 1.5f, 2.2f, 0, 2.0f); s.SplineThru(new[] { new Vector2(-1, 1.9f), new Vector2(-2.2f, 1.2f), new Vector2(-2.5f, 0) }); s.LineTo(-2, -1.5f);
    var h1 = new Path2D(); h1.AbsArc(-0.8f, 0.2f, 0.5f, 0, MathF.PI * 2, false);
    var h2 = new Path2D(); h2.AbsEllipse(1.2f, 0.3f, 0.6f, 0.35f, 0, MathF.PI * 2, true, 0.3f);
    s.AddHole(h1); s.AddHole(h2); return s;
}
static T3.Shape HoledShapeT()
{
    var s = new T3.Shape(); s.moveTo(-2, -1.5); s.lineTo(2, -1.5); s.quadraticCurveTo(2.6, -1.5, 2.6, -0.9); s.lineTo(2.6, 1.2);
    s.bezierCurveTo(2.6, 1.8, 1.5, 2.2, 0, 2.0); s.splineThru(new List<T3.Vector2> { new(-1, 1.9), new(-2.2, 1.2), new(-2.5, 0) }); s.lineTo(-2, -1.5);
    var h1 = new T3.Path(); h1.absarc(-0.8, 0.2, 0.5, 0, Math.PI * 2, false);
    var h2 = new T3.Path(); h2.absellipse(1.2, 0.3, 0.6, 0.35, 0, Math.PI * 2, true, 0.3);
    s.holes.Add(h1); s.holes.Add(h2); return s;
}

// ═══ helpers ═══════════════════════════════════════════════════════════════════════════════

static void Count(string name, Geometry g, int verts, int tris)
    => Gate.Check($"count {name}", g.VertexCount == verts && g.TriangleCount == tris,
                  $"{g.VertexCount}/{verts} verts, {g.TriangleCount}/{tris} tris");

static void Solid(string name, Geometry g, float expectedVolume, float relTol)
{
    g.Validate();
    float worstLen = g.Normals.Max(n => MathF.Abs(n.Length() - 1));
    double vol = 0;
    for (int t = 0; t < g.TriangleCount; t++)
    {
        var a = g.Positions[g.Indices[3 * t]]; var b = g.Positions[g.Indices[3 * t + 1]]; var c = g.Positions[g.Indices[3 * t + 2]];
        vol += Vector3.Dot(a, Vector3.Cross(b, c)) / 6.0;
    }
    int open = OpenEdges(g);
    int bad = Agreement(g);
    bool volOk = vol > 0 && (float.IsNaN(expectedVolume) || MathF.Abs((float)vol - expectedVolume) <= relTol * expectedVolume + 1e-6f);
    Gate.Check($"solid {name}", worstLen < 1e-3f && volOk && open == 0 && bad == 0,
               $"vol {vol:F4}{(float.IsNaN(expectedVolume) ? "" : $"/{expectedVolume:F4}")}, open edges {open}, normals vs winding {bad}, |n|−1 {worstLen:E0}");
}

// Edges after welding positions: every directed edge must be matched by exactly one opposite edge.
static int OpenEdges(Geometry g)
{
    var w = g.Clone();
    w.Weld(MathF.Max(w.GetBounds().Size.Length() * 1e-5f, 1e-6f));     // neighbour-aware, drops degenerates
    var edges = new Dictionary<(int, int), int>();
    for (int t = 0; t < w.TriangleCount; t++)
    {
        int a = w.Indices[3 * t], b = w.Indices[3 * t + 1], c = w.Indices[3 * t + 2];
        foreach (var e in new[] { (a, b), (b, c), (c, a) }) edges[e] = edges.GetValueOrDefault(e) + 1;
    }
    int bad = 0;
    foreach (var (e, n) in edges) if (n != 1 || edges.GetValueOrDefault((e.Item2, e.Item1)) != 1) bad++;
    return bad;
}

// Corners whose vertex normal points against the triangle's winding normal (inside-out shading).
static int Agreement(Geometry g)
{
    int bad = 0;
    for (int t = 0; t < g.TriangleCount; t++)
    {
        int ia = g.Indices[3 * t], ib = g.Indices[3 * t + 1], ic = g.Indices[3 * t + 2];
        var fn = Vector3.Cross(g.Positions[ib] - g.Positions[ia], g.Positions[ic] - g.Positions[ia]);
        if (fn.Length() < 1e-9f) continue;
        fn = Vector3.Normalize(fn);
        foreach (int i in new[] { ia, ib, ic }) if (Vector3.Dot(g.Normals[i], fn) <= 0) bad++;
    }
    return bad;
}

static (Vector2, Vector2) UvRange(Geometry g)
    => (new Vector2(g.Uvs.Min(u => u.X), g.Uvs.Min(u => u.Y)), new Vector2(g.Uvs.Max(u => u.X), g.Uvs.Max(u => u.Y)));

static float PolyArea(IReadOnlyList<Vector2> pts) => MathF.Abs(ShapeUtils.Area(pts));

static void Earcut(string name, Shape shape, int divisions)
{
    var (contour, holes) = shape.ExtractPoints(divisions);
    ShapeUtils.RemoveDupEndPts(contour);
    foreach (var h in holes) ShapeUtils.RemoveDupEndPts(h);
    double expected = Math.Abs(ShapeUtils.Area(contour)) - holes.Sum(h => Math.Abs(ShapeUtils.Area(h)));
    int n = contour.Count + holes.Sum(h => h.Count);
    var g = Geometry.ShapeFill(shape, divisions);
    double sum = 0, signed = 0;
    for (int t = 0; t < g.TriangleCount; t++)
    {
        var a = g.Positions[g.Indices[3 * t]]; var b = g.Positions[g.Indices[3 * t + 1]]; var c = g.Positions[g.Indices[3 * t + 2]];
        double s = ((b.X - a.X) * (double)(c.Y - a.Y) - (b.Y - a.Y) * (double)(c.X - a.X)) / 2;
        signed += s; sum += Math.Abs(s);
    }
    int expTris = n + 2 * holes.Count - 2;
    Gate.Check($"earcut {name}", Math.Abs(sum - expected) < 1e-4 * expected && Math.Abs(signed - sum) < 1e-9 + 1e-6 * sum && g.TriangleCount <= expTris && g.TriangleCount >= expTris - 2 * holes.Count - 2,
               $"area {sum:F5}/{expected:F5}, tris {g.TriangleCount} (≤ n+2h−2 = {expTris}; earcut drops collinear bridge points), {n} pts");
}

static float AvgColor(Geometry g, Func<Vector3, Vector3, bool> where)
{
    double s = 0; int n = 0;
    for (int i = 0; i < g.VertexCount; i++)
        if (where(g.Positions[i], g.Normals[i])) { s += g.Colors![i].X; n++; }
    return n == 0 ? float.NaN : (float)(s / n);
}

static float[] Lum(TexturePainter p) => p.Pixels.Select(Rgba.Luminance).ToArray();

// Tileability: each pixel pair straddling the wrap seam (right→left column, bottom→top row) is
// compared with its two neighbouring pairs on either side. Continuous across the wrap ⇒ the seam
// step looks like its neighbours (ratio ≈ 1, or less); a real seam is a step its neighbours don't
// have. Local, so a seam that happens to land on a sharp feature (a plank gap) isn't penalised,
// and floored by a quarter of the global mean step so flat regions can't divide by ~0.
static float SeamRatio(float[] d, int s)
{
    double seam = 0, local = 0, global = 0;
    int ng = 0;
    for (int y = 0; y < s; y++)
    for (int x = 0; x + 1 < s; x++) { global += Math.Abs(d[y * s + x + 1] - d[y * s + x]) + Math.Abs(d[x * s + y] - d[(x + 1) * s + y]); ng += 2; }
    for (int i = 0; i < s; i++)
    {
        float F(int x, int y) => d[((y % s + s) % s) * s + ((x % s + s) % s)];
        seam += Math.Abs(F(s - 1, i) - F(0, i)) + Math.Abs(F(i, s - 1) - F(i, 0));
        local += 0.5 * (Math.Abs(F(s - 2, i) - F(s - 1, i)) + Math.Abs(F(0, i) - F(1, i)))
               + 0.5 * (Math.Abs(F(i, s - 2) - F(i, s - 1)) + Math.Abs(F(i, 0) - F(i, 1)));
    }
    double floor = 0.25 * global / ng * 2 * s;
    return (float)(seam / Math.Max(local, Math.Max(floor, 1e-9)));
}

static void Tile(string name, float[] d, int s)
{
    float r = SeamRatio(d, s);
    Gate.Check($"tileable {name}", r < 2.0f, $"seam/interior {r:F2}");
}

static (string Png, List<(string Name, float U, float V)> Objs) Shot(string tag, params string[] extra)
{
    string png = Path.Combine(Path.GetTempPath(), $"geomgate_{tag}.png");
    var args = new List<string> { "--shot", png, "--size", "1600x900", "--frames", "6" };
    args.AddRange(extra);
    var output = Gate.RunSketch("sketches/geometry_demo.cs", args.ToArray());
    var objs = new List<(string, float, float)>();
    foreach (var line in output.Split('\n'))
    {
        var p = line.Trim().Split(' ');
        if (p.Length == 4 && p[0] == "OBJ")
            objs.Add((p[1], float.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture), float.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture)));
    }
    if (!File.Exists(png)) { Console.Error.WriteLine(output); Environment.Exit(1); }
    return (png, objs);
}

// Mean colour of a (2r+1)² patch and whether every pixel is covered (not the black background).
static (float R, float G, float B, bool Covered) Patch(GateImage img, float u, float v, int r)
{
    int cx = (int)(u * img.Width), cy = (int)(v * img.Height);
    float sr = 0, sg = 0, sb = 0; bool covered = true; int n = 0;
    for (int y = cy - r; y <= cy + r; y++)
    for (int x = cx - r; x <= cx + r; x++)
    {
        var (pr, pg, pb) = img[Math.Clamp(x, 0, img.Width - 1), Math.Clamp(y, 0, img.Height - 1)];
        if (pr + pg + pb < 20) covered = false;
        sr += pr; sg += pg; sb += pb; n++;
    }
    return (sr / n, sg / n, sb / n, covered);
}

static (float Min, float Mean) Region(GateImage img, float u, float v, float half)
{
    float mn = 255, sum = 0; int n = 0;
    int x0 = (int)((u - half) * img.Width), x1 = (int)((u + half) * img.Width);
    int y0 = (int)((v - half) * img.Height), y1 = (int)((v + half) * img.Height);
    for (int y = y0; y <= y1; y++)
    for (int x = x0; x <= x1; x++)
    {
        var (r, g, b) = img[Math.Clamp(x, 0, img.Width - 1), Math.Clamp(y, 0, img.Height - 1)];
        float l = (r + g + b) / 3f;
        if (l < 10) continue;          // background
        mn = MathF.Min(mn, l); sum += l; n++;
    }
    return (mn, n > 0 ? sum / n : 0);
}

static int Diff(GateImage a, GateImage b, float u, float v)
{
    var (r1, g1, b1, _) = Patch(a, u, v, 1);
    var (r2, g2, b2, _) = Patch(b, u, v, 1);
    return (int)(MathF.Abs(r1 - r2) + MathF.Abs(g1 - g2) + MathF.Abs(b1 - b2));
}

static class Ext
{
    public static TOut Let<TIn, TOut>(this TIn x, Func<TIn, TOut> f) => f(x);
}

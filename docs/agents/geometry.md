## Procedural geometry (`Geometry`)

Every model can be built in code, the way three.js does it with `BufferGeometry`. `Geometry` is a
mutable CPU mesh — positions, normals, uvs, optional colours, indices — with three.js-parity
generators, curves, shapes, extrusion, normals tools, AO bakes and UV projection. It converts to a
renderable mesh on `w.Add`.

```csharp
w.Add(Geometry.Box(1, 1, 1).Translate(0, 0.5f, 0)).At(2, 0, 0).Material(mat);   // implicit → MeshSpec
var cup = Geometry.Lathe(profilePoints, 48).ComputeNormals(60);                  // crisp rim, smooth body
var mesh = Geometry.Sphere(0.5f).ToMesh();      // a Mesh; w.Add(mesh) works too
```

**Entry points.** Generators (three.js names, parameters and defaults):

| three.js | BdvEngine |
|---|---|
| `BoxGeometry(w,h,d,ws,hs,ds)` | `Geometry.Box(w, h, d, ws, hs, ds)` |
| `RoundedBoxGeometry` (addon) | `Geometry.RoundedBox(w, h, d, radius, segments)` |
| `PlaneGeometry(w,h,ws,hs)` | `Geometry.Plane(...)` (XY, faces +Z) · `Geometry.Ground(w, d, ...)` (XZ, faces +Y) |
| `CircleGeometry` / `RingGeometry` | `Geometry.Circle(r, seg, θ0, θlen)` / `Geometry.Ring(rIn, rOut, θseg, φseg, ...)` |
| `SphereGeometry(r, ws, hs, φ0, φlen, θ0, θlen)` | `Geometry.Sphere(...)` |
| `Icosahedron/Octahedron/Tetrahedron/DodecahedronGeometry(r, detail)` | same names; `Geometry.Polyhedron(verts, idx, r, detail)` |
| `CylinderGeometry` / `ConeGeometry` / `CapsuleGeometry` | `Geometry.Cylinder(rTop, rBot, h, rs, hs, open, θ0, θlen)` / `Cone(...)` / `Capsule(r, length, capSeg, radialSeg)` |
| `TorusGeometry` / `TorusKnotGeometry` | `Geometry.Torus(r, tube, rs, ts, arc)` / `TorusKnot(r, tube, ts, rs, p, q)` |
| `LatheGeometry(points, seg, φ0, φlen)` | `Geometry.Lathe(points, seg, φ0, φlen)` |
| `ShapeGeometry(shape, curveSegments)` | `Geometry.ShapeFill(shape, curveSegments)` |
| `ExtrudeGeometry(shape, {...})` | `Geometry.Extrude(shape, depth, steps, bevelEnabled, bevelThickness, bevelSize, bevelOffset, bevelSegments, curveSegments, extrudePath, smoothAngle)` |
| `TubeGeometry(path, ts, radius, rs, closed)` | `Geometry.Tube(curve, ts, radius \| u => radius, rs, closed, capped)` |

Unit-sized, engine-oriented, **shared** shortcuts (one GPU buffer per spec, so loops instance):
`Primitives.RoundedBox / Cylinder / Cone / Capsule / Torus (lies flat) / Icosphere`, and
`Primitives.Custom("rock:3", () => MakeRock(3))` for your own geometry.

**Editing** (all chain and return the geometry):

```csharp
g.Translate(x, y, z).RotateX(a).RotateY(a).RotateZ(a).Rotate(quat).Scale(s).Apply(matrix);
g.Center(); g.PlaceOnGround(); g.GetBounds(); g.Clone(); g.Append(other); Geometry.Merge(a, b, c);
g.AddVertex(p, n, uv[, rgba]); g.AddTriangle(a, b, c); g.AddQuad(a, b, c, d);   // hand-built meshes
g.FlipFaces(); g.MakeDoubleSided();                     // inside-out sky dome / two-sided leaf card
```

**Normals.** `ComputeNormals()` is three.js's (area-weighted, per shared index).
`ComputeNormals(creaseDegrees)` welds by POSITION: faces closer than the angle are smoothed, sharper
edges stay hard and vertices split — `ComputeNormals(180)` is fully smooth across UV seams,
`ComputeNormals(30)` keeps a box crisp. `FlatNormals()` for the faceted low-poly look.
`MergeVertices()` dedupes identical vertices; `Weld()` merges by position only (closes seams).

**Displacement / organic shapes.**

```csharp
var n = new Noise(7);
var rock = Geometry.Icosahedron(0.75f, 5)
    .Displace((p, nrm) => 0.22f * n.Fbm(p * 1.7f))     // along the normal, seam-safe, re-smooths
    .Scale(1.25f, 0.8f, 1.05f).PlaceOnGround()
    .BoxUV(0.9f)                                       // world-scale tri-planar UVs
    .BakeAO(samples: 32, ground: true).BakeCavity(0.6f);
// also: g.Warp(p => ...) (bend/twist/taper), g.Jitter(0.02f) (hand-made wobble)
```

**Vertex colours** (multiplied into the material colour by the shaders): `SetColor`, `ColorBy((p, n)
=> rgba)`, `TintBy` (multiplies), `GradientY(bottom, top)`. `BakeAO` ray-casts self-occlusion
(BVH, parallel) with `ground: true` treating the floor as an occluder; `BakeCavity` is an instant
curvature darkening. Both MULTIPLY into existing colours and give co-located vertices the same value.

**UVs.** Generators produce three.js layouts. `BoxUV(repeatsPerMetre)` / `WorldUV(metresPerRepeat)`
(tri-planar per triangle, upright on walls), `PlanarUV(normal, scale)`, `CylindricalUV`, `SphericalUV`
(seams split), `ScaleUV`, `OffsetUV`.

**Gotchas:**

- **three.js defaults, three.js sizes.** `Sphere()` has radius 1 (2 m across), `Plane` stands in XY
  facing +Z (use `Ground` or `.RotateX(-MathF.PI / 2)` for a floor), `Torus` stands in XY. The
  `Primitives.*` shortcuts are the unit-sized, Y-up-friendly ones.
- **V is flipped relative to three.js.** The engine (like glTF) samples image row 0 at v = 0, so
  every generator stores `v = 1 − v_three` — textures appear upright exactly as in three.js. Porting
  hand-written three.js UV code? Flip v too.
- **Counter-clockwise = front**, back faces culled. Every generator is verified outward-facing by
  signed volume and by a rendered normal probe; hand-built triangles must wind CCW seen from outside.
- **`ToMesh()` is cached by content**: the same Mesh comes back until you edit the geometry, so
  `w.Add(geo)` in a loop instances into one draw call. `BuildMesh()` forces a private copy. Indices
  are 16-bit up to 65 535 vertices, 32-bit beyond; colours add 4 floats per vertex.
- Polyhedra are **non-indexed** (three.js parity, 3 vertices per triangle). `Displace`/`ComputeNormals(angle)`
  handle that; call `MergeVertices()` if you want it compact.
- A geometry built in code is not serialised into `.scene.json` (like `HeightmapTerrain`) — keep it in code.

### Curves and shapes

```csharp
var path = new CatmullRomCurve3(points, closed: false);          // centripetal by default
var rope = Geometry.Tube(path, 400, 0.04f, 8, capped: true);
var horn = Geometry.Tube(path, 200, u => 0.3f * (1 - u) + 0.02f, 12);   // tapering radius
path.GetPointAt(0.5f); path.GetTangentAt(0.5f); path.GetSpacedPoints(50); path.ComputeFrenetFrames(100);

var blade = new Shape().MoveTo(-0.02f, 0).LineTo(0.02f, 0).LineTo(0, 1).ClosePath();
var g = Geometry.Extrude(blade, depth: 0.004f, bevelThickness: 0.01f, bevelSize: 0.03f, bevelSegments: 2);
var plate = Geometry.Extrude(Shape.RoundedRect(1, 0.6f, 0.1f).AddHole(Shape.Circle(0.15f)), depth: 0.05f);
```

Curves: `LineCurve3`, `QuadraticBezierCurve3`, `CubicBezierCurve3`, `CatmullRomCurve3`
(`Centripetal | Chordal | CatmullRom` + tension, closed), `FuncCurve3(t => ...)` for anything
analytic (helices), `CurvePath3` to chain. 2D: `Path2D` (named so it never clashes with
`System.IO.Path`) and `Shape` with the canvas pen — `MoveTo / LineTo / QuadraticCurveTo /
BezierCurveTo / Arc / AbsArc / Ellipse / AbsEllipse / SplineThru / ClosePath` — plus `Holes`,
`Shape.Rect / RoundedRect / Circle / Polygon / RegularPolygon / Star`. Triangulation is a port of
mapbox earcut (holes, concave, collinear and duplicate points): `ShapeUtils.TriangulateShape`,
`Earcut.Triangulate`.

- **Lathe profiles run bottom → top** (radius, height) for outward faces; a cup's inner wall coming
  back down faces inward, which is right. Follow with `ComputeNormals(60)` for crisp rims.
- **Extrude bevels grow OUTWARD** by `bevelSize` and add `bevelThickness` before and after the body,
  as in three.js — the solid spans `−bevelThickness .. depth + bevelThickness`. Unlike three.js,
  side walls are smooth-shaded below `smoothAngle` (default 40°; caps always flat); pass 0 for
  three's all-faceted look. `bevelSize` defaults to `bevelThickness − 0.1` like three.js but never
  below half the thickness (three's goes negative on thin bevels).
- **Earcut's triangle count is ≤ points + 2·holes − 2**: it drops collinear points, notably where a
  hole bridge runs along an edge. The covered area is exact.

## Procedural textures

Canvas-style painting, tileable noise, ready-made PBR surfaces — CPU images uploaded as textures.
Everything is **tileable by construction** (integer frequencies, wrap-around drawing), row 0 = top.

```csharp
// Ready-made surfaces: albedo + height→normal + roughness + AO, one call to a material.
string wall  = Patterns.Bricks(512, rows: 8, columns: 4, seed: 2).CreateMaterial("bricks");
string crate = Patterns.Planks(512, planks: 5, maxJoints: 0).CreateMaterial("crate");
w.Add(Geometry.RoundedBox(1, 1, 1, 0.06f, 3)).Material(crate);       // each face gets the full tile
w.Add(Geometry.Box(6, 3, 0.3f).WorldUV(1.5f)).Material(wall);        // one repeat per 1.5 m

// Canvas painter (straight-alpha Vector4 RGBA, antialiased, wraps across edges):
var p = new TexturePainter(256).Clear(Rgba.Hex("#22313f"));
p.FillCircle(128, 128, 60, Rgba.Hex("#e8c070")).Line(0, 0, 256, 256, 6, Rgba.Gray(0.1f));
p.Blend = PaintBlend.Multiply; p.LinearGradient(Gradient.Of(Rgba.Gray(1), Rgba.Gray(0.5f)), new(0, 0), new(0, 256));
p.ToTexture("sign");  p.SavePng("shots/sign.png");

// Noise → maps:
var h = FloatMap.Noise(512, NoiseKind.Fbm, frequency: 4, octaves: 6, seed: 3);   // 0..1, tileable
h.Colorize(new Gradient((0f, Rgba.Hex("#3b3530")), (1f, Rgba.Hex("#a39d92")))).ToTexture("rock");
h.ToNormalMap(depth: 0.03f).ToTexture("rock_n");
TextureMaps.PackOrm(ao, roughness, metalness).ToTexture("rock_orm");
```

- **Patterns**: `Bricks`, `Ashlar` (irregular stone courses), `Planks` (grain, rings, knots, butt
  joints — `maxJoints: 0` for continuous boards), `Cobbles` (Voronoi), `Tiles`, `Ground`
  (two-colour organic mix), `Metal` (brushed, metalness 1). Each returns `SurfaceMaps`: edit
  `Albedo / Height / Roughness / Metalness / Occlusion` freely, then `CreateMaterial(name)`,
  `ToTextures(name)` (`name`, `name_n`, `name_orm`) or `SavePngs(prefix)`.
- **Painter**: `FillRect / FillRoundRect / StrokeRect / FillCircle / FillEllipse / StrokeCircle /
  Line / Polyline / FillPolygon / LinearGradient / RadialGradient / DrawImage / Generate(UV) /
  Composite / Apply / Blur / Levels / Desaturate / AddNoise`, blend modes `Normal, Replace, Add,
  Subtract, Multiply, Screen, Overlay, Darken, Lighten, Erase`, `Opacity`, `TexturePainter.Load(png)`.
- **Noise** (`new Noise(seed)`, every method pure → parallel-safe). Textures: `TileValue /
  TilePerlin / TileFbm / TileRidged / TileTurbulence / TileVoronoi(u, v, frequency)` — u,v in
  [0,1), seamless for any octave count; `TileVoronoi` returns F1, F2, exact border distance `Edge`,
  a per-cell `Id`. Geometry: `Perlin(x,y[,z])`, `Simplex(x,y[,z])`, `Fbm(Vector3)`,
  `Ridged(Vector3)`, `Worley(Vector3)`. `Random01(x, y)` for stable per-cell randomness.
- **Colour space**: painters are sRGB colour by default (`IsColor`); `ToTexture` then uploads with
  `TextureOptions.Color`. Normal, ORM, height and mask maps are created as data and upload linear.
- **Normal maps are OpenGL/glTF convention**: green = UP the image (toward v = 0), like glTF assets.
  `depth` is the relief depth as a fraction of the texture width (0.01–0.05), so a map looks the
  same at any resolution. `invertGreen: true` for DirectX-style.
- **ORM**: R = occlusion, G = roughness, B = metalness. The material's roughness/metallic factors
  multiply the map (glTF), so `CreateMaterial` sets them to 1 when it attaches one.
- **Re-uploading under the same name updates the same `Texture` in place** — materials pick up the
  new pixels; regenerate freely while tuning.
- `Generate(f, parallel: true)` only for pure functions — `Noise` methods are; a shared `Random` isn't.
- Want it upright on a wall? A texture's top row is v = 0, which the generators map to the top of
  each face.

**Measured** (Apple M4, 10 cores, 512²): in **Release** every pattern generates in **8–37 ms**
cold, fBm noise 6–9 ms, a normal map 2–3 ms, the whole bricks set (albedo + normal + ORM + RGBA8
bytes) ~22 ms, 40 antialiased circles + blur on a painter ~4 ms. The default `dotnet run file.cs` is a **Debug** build,
about 3–5× slower (20–150 ms) — fine for setup, but generate once, not per frame. Geometry:
Release `Extrude` with bevel and hole (3.3k tris) 15 ms, 600-segment tube 2–4 ms, 32-sample
`BakeAO` on a 2k-vertex rock 4–13 ms, `ComputeNormals(180)` on 8k vertices ~25 ms. The demo scene
(goblet, sword, rope, crate, rock, knot, 5 polyhedra, 3 textures) builds in 220–440 ms Debug.

**Not covered**: CSG/booleans, mesh simplification, tangent attributes (normal maps use
derivative-based frames, so none are needed), `EdgesGeometry`/wireframes, text geometry,
`ParametricGeometry` (use `FuncCurve3` + `Tube`, or `AddVertex`), GPU texture generation, and
mipmaps for painted textures beyond what the upload generates. Simplex noise is not tileable — use
the `Tile*` functions for textures.

Demos: `dotnet run sketches/geometry_demo.cs -- --shot shots/geometry_demo.png --size 1600x900`
(`--probe normals|colors` renders view-space normals / vertex colours) and
`dotnet run sketches/proctex_demo.cs -- --shot shots/proctex_demo.png --size 1600x900 --save shots/proctex`.

Gate: `dotnet run tools/check_geometry.cs`

# Native geometry: SDF sculpting and the geometry toolkit

Two things live here:

1. **The SDF sculpting kit** (`Sdf`, `SdfMesher`, `SdfWrap`, `ValueNoise`). It is MALLEUS's TypeScript kit
   (`malleus/src/kit/geo/*.ts`) rebuilt as an engine feature. It makes the same shapes, but the design is native:
   block culling, exact per-block pruning, SIMD batches, worker threads and async builds.
2. **The geometry toolkit at three.js r186 parity**: generators, curves, groups, tangents, `SurfaceSampler`, `Decal`,
   `Raycaster`, and the bounds / sphere / ray / frustum maths. It gives three's results through engine-idiomatic,
   struct-based APIs.

Everything is in `namespace BdvEngine` under `src/BdvEngine/Geometry/` (`Sdf/`, `Math/`, plus single files).

There are two gates:

- `dotnet run tools/check_sdf.cs`
- `dotnet run tools/check_geometry.cs`

Each takes `-- --webgpu` (or `BDV_GATE_BACKEND=webgpu`) to run on WebGPU. Both pass on GL and WebGPU.

---

## 1. SDF sculpting

A field is negative inside, positive outside and zero on the surface. You build it from primitives and combine the
pieces. `SdfMesher` then turns it into a mesh.

```csharp
var body = Sdf.SmoothUnion(0.022f,
        Sdf.Capsule(new(0, 0.5f, -0.05f), new(0, 0.78f, 0.03f), 0.085f, 0.07f),          // tapered (round cone)
        Sdf.Sphere(new(0, 0.97f, 0.19f), 0.037f),
        Sdf.Ellipsoid(new(0.08f, 0.92f, 0.1f), new(0.06f, 0.08f, 0.02f), Sdf.Euler(30, 0, -15)))
    .Noisy(0.0035f, 30, seed: 3);                                                          // value-noise skin

var head = skull.SmoothSubtract(0.012f, socketL, socketR, gape)                            // carve
                .Displace(0.0009f, p => wrinkle(p))                                        // any bounded function
                .MirrorX();

SdfMeshData m = SdfMesher.Build(body, min, max, res: 0.0095f, new SdfMeshOptions
{
    Color = (p, n) => SkinColor(p),        // linear RGB per vertex
    AoDistance = 0.03f, AoStrength = 1.2f,  // AO baked from the field into the colours
});
w.Add(m.ToMesh()).Material(skin);           // the vertex arrays are shared, not copied; upload happens at the first draw

// off the main thread: only the GPU upload touches it
var data = await SdfMesher.BuildAsync(body, min, max, 0.0095f, opts);
```

### Primitives (static on `Sdf`)

| Call | Shape |
|---|---|
| `Sphere(c, r)` | sphere (exact) |
| `Ellipsoid(c, radii, rot?)` | ellipsoid, using iq's bound (the TS kit's field) |
| `Capsule(a, b, ra, rb = ra)` | tapered capsule: an exact round cone; a degenerate segment gives a sphere |
| `CapsuleXZ(a, b, ra, rb, sx, sz)` | capsule with an elliptical cross-section (TS `capsuleXZ`) |
| `RoundBox(c, half, r, rot?)`, `Box(c, half, rot?)` | box with rounded edges; sharp box (exact) |
| `Torus(c, R, r, rot?)` | torus in the XZ plane (exact) |
| `Cylinder(a, b, r, rounding = 0)` | capped cylinder between two points, optionally rounded (exact) |
| `Plane(n, d)` | half-space where `dot(n, p) < d` |
| `Field(p => …, lipschitz = 1)` / `Field(fn, batchFn, L)` | any function, with a bound on its gradient |

`rot` is a `Quaternion`. `Sdf.Euler(x°, y°, z°)` reproduces three.js `Euler(…, 'XYZ')`, which is the TS kit's `rot`
argument. `Sdf.FromTo(a, b)` is the shortest rotation from `a` to `b` (three's `setFromUnitVectors`).

### Combining and modifying

| Call | What it does |
|---|---|
| `Sdf.SmoothUnion(k, parts…)`, `a.SmoothUnion(b, k)` | ordered smooth-min fold (TS `U`); `k ≤ 0` gives a hard union |
| `a.SmoothSubtract(k, cuts…)` | subtracts each cut (TS `Sub`) |
| `a.SmoothIntersect(b, k)`, `Sdf.Intersection(…)` | smooth or hard intersection (TS `Inter`) |
| `a \| b`, `a & b`, `a - b`, `-a` | hard union, intersection, subtraction, complement |
| `MirrorX()`, `Mirror(x, y, z)` | symmetry: sculpt one side only |
| `Offset(d)` | inflates the surface and rounds edges |
| `Noisy(amp, freq, seed, octaves)` | value-noise displacement, at most `amp` metres (TS `noisy`) |
| `Displace(max, p => …)` | moves the surface outward by a function bounded by `max` |
| `Bounded(min, max, margin)` | TS `bounded`. Only needed to reproduce a TS model's field: culling is automatic here |
| `Translate`, `Rotate(q[, pivot])`, `Scale(s)`, `Stretch(scale, pivot)` | rigid and uniform transforms stay exact; `Stretch` multiplies the field by the smallest factor |

Evaluating a field:

- `f.Distance(p)` or `f[p]` evaluates one point.
- `f.Evaluate(points, distances)` evaluates any span of points.
- `f.Evaluate(in SdfBatch, Span<float>)` is the SIMD path every node implements.
- `f.Normal(p, h)` gives the gradient.

`f.Range(box)` and `f.Prune(box, out range)` are public, so you can write your own node type.
`ValueNoise.Sample/Hash/Fbm` is the kit's hashed value noise. Its integer arithmetic wraps exactly as the JS does, so
the lattice values match `krng.ts`.

### How the mesher works

1. **Grid.** It uses the TS kit's grid: `n = ceil(size / res) + 1` points per axis. Keep at least 2 cells of margin
   around the surface.
2. **Block culling.** The cells are split into blocks of `BlockSize`³ (8 by default). The blocks are classified
   top-down through an octree of regions with `Range()`, a conservative interval of the field over a box:
   - exact primitives: their value at the centre ± the radius;
   - ellipsoids: interval arithmetic on iq's formula;
   - smooth min / max: both are monotone, so they fold the intervals;
   - noise and displacement: their amplitude bound.

   A region whose interval does not contain 0 is never evaluated. For the Crouching Shadow's body, 564 of 5,168 blocks
   are evaluated.
3. **Exact pruning.** Each surviving block evaluates a copy of the tree pruned to its box. In the ordered smooth-min
   fold `d = smin(d, fᵢ, k)`:
   - a child that is ≥ the running value + k everywhere in the box is dropped, because smin then returns the running
     value exactly;
   - a child that is ≤ the running value − k everywhere restarts the fold, because smin returns that child exactly.

   Both rules are bit-exact (the polynomial smin is exactly min(a, b) once |a − b| ≥ k). The culled build is therefore
   identical to evaluating the whole tree everywhere (`Culling = false`), and the gate checks it.
4. **SIMD + threads.** Each block evaluates its (B+1)³ points as one `Vector<float>` batch (every node has a SIMD
   loop: primitives are generic over struct kernels, so the JIT inlines them), with blocks in parallel. Normals (6
   probes) and AO (4 probes) are batched per block as well.
5. **Deterministic.** Vertices and triangles come out in block order, never in thread order. Every run, and every
   thread count, gives the same buffers.

Painters (`Color`) and custom fields (`Field`, `Displace`) are called from worker threads, in parallel: keep them pure
(no shared `Random`, no writes to shared state).

**[malleus-people] Fully optimised from the first call.** Every node's `Distance` / `Evaluate` / `Eval` and the wrap
mesher's ray march (`SdfWrap.TraceOut`, `RefineOnce`) carry `MethodImplOptions.AggressiveOptimization`. Field builds are
bursts (one head: millions of evaluations within a second, then never again): under tiered JIT those ran at tier 0 (no
inlining, no SIMD) until the call counters promoted them, which is after most of the work. Measured on MALLEUS heads
(Release, 8 parallel builds): 4.7 s → 1.5 s per head; the outputs are bit-identical (the kit selftest's mesher counts and
the people looks/geometry checks are unchanged).

`SdfMeshOptions`:

| Field | Meaning |
|---|---|
| `Color` | the painter, `(p, n) → linear RGB` |
| `AmbientOcclusion`, `AoDistance`, `AoStrength` | the TS AO formula; the result never goes below 0.15 |
| `UvScale` | tri-planar uvs, in metres per uv unit |
| `FlipV` | false (the default) keeps the kit's raw v, which is what generated (DataTexture-style) textures expect; true gives `1 − v` |
| `ShortDiagonal` | true (the default) splits each quad along its shorter diagonal. Counts are the same; set false for the TS split |
| `NormalStep`, `BlockSize`, `Culling`, `MaxThreads` | central-difference step for normals, block size, culling on/off, worker threads |

`SdfMeshData` holds:

- `Vertices`: 12 floats per vertex in `Mesh` layout (position, normal, uv, rgba);
- `Indices`: `uint[]`;
- `Bounds` and `Stats` (grid size, dense blocks, samples, per-stage ms).

Its methods are `ToMesh()` (16-bit indices when they fit) and `ToGeometry()`.

### The rest of the kit

| TS kit | Engine |
|---|---|
| `wrap(opts)` / `traceOut` / `compact` | `SdfWrap.Wrap(f, SdfWrapOptions)` / `SdfWrap.TraceOut` / `Geometry.Compact()`. Rows are traced in parallel |
| `refine(geo, f, origin, region, levels)` | `SdfWrap.Refine(g, f, region, levels)` |
| `conformStrip(…)` | `SdfWrap.ConformStrip(f, origin, points, halfWidth, thickness, nu, nv, maxR)` |
| `bakeAO(geo, f, …)` | `g.BakeAO(Sdf field, distance, strength, min)` (SIMD batches) |
| `clipField(geo, field)` | `g.ClipByField(field)` |
| `tube(pts, {radius, twist, bump, caps, …})` | `Geometry.Sweep(points, SweepOptions)`: parallel-transport frames, an elliptical radius `t → (rx, ry)`, twist, bumps, domed caps |
| `ribbon`, `doubleSide(thick)`, `rod`, `grime` | `Geometry.Ribbon`, `g.MakeDoubleSided(thickness)`, `Geometry.Rod(a, b, ra, rb)`, `g.Grime(amount, seed, freq)` |
| `lathe`, `ball`, `merge`, `xform`, `mirrorGeoX`, `tint`, `setColor`, `displaceNoise` | `Geometry.Lathe`, `Sphere(…).Scale`, `Geometry.Merge`, `Translate / Rotate(Sdf.Euler(…)) / Scale`, `Clone().Scale(-1, 1, 1)` (the winding fixes itself), `TintBy`, `SetColor`, `Displace((p, n) => …ValueNoise…)` |
| `smin` / `smax` | the kernels of `SmoothUnion` / `SmoothSubtract` / `SmoothIntersect` |

### Measured: the Crouching Shadow

MALLEUS `session/shadowmodel.ts` `shadowParts(0.0095)` is ported in `tools/SdfModels/ShadowModel.cs`. The machine is an
Apple M4 with 10 cores, shared with five other agents (load average ≈ 18), so numbers are ranges.

| | Time | Memory |
|---|---|---|
| TS kit, game worker in Chrome (MALLEUS's own figure) | ≈ 17.6 s | — |
| TS kit, headless Chrome 156 (main thread / module worker) | 7.0–7.4 s / 6.9–7.3 s | 49 MB JS heap |
| TS kit, node 25 (V8) | 5.3–7.2 s | 23–31 MB heap after the build |
| **Native, Release** | **61–99 ms** (body ≈ 30 ms + head ≈ 35 ms, each across all cores) | ≈ 19 MB allocated per build |
| Native, Debug (`dotnet run`, the gate's default) | 178–1,025 ms (the high end at load average 18) | — |

Fidelity against the TS build:

- Vertex and triangle counts are **identical**: body 27,670 / 55,428, head 23,359 / 46,590, teeth 702 / 312.
- Bounds agree within 1e-7 m.
- At res 0.015, every vertex matches 1:1:
  - positions within 1e-4 of a cell;
  - normals within 0.034°;
  - colours within 1e-5;
  - every triangle is the same, with the same winding.
- Renders of view-space normals and of painted colours match three.js r186 drawing the TS meshes in Chrome:
  - normals: 0.1–0.5 % of pixels differ by more than 8/255, all on silhouettes and quad diagonals;
  - colours: 0.01–0.02 %.

**No GPU compute path.** The CPU build already takes about 30 ms per part, so a compute version would mostly add
transfer latency. A WebGPU path stays an option if fields grow by orders of magnitude.

---

## 2. Geometry at three.js r186 parity

### Generators

`check_geometry` compares every generator vertex by vertex against BdvEngine.Three, the r186 port that `check_three`
verifies against three.js itself. Positions, normals, uvs, index order and groups are the same, within float
precision, for:

- Box, Plane, Circle, Ring and Sphere, including the partial ones;
- Cylinder, Cone and Torus, including the arcs;
- TorusKnot;
- Icosahedron, Octahedron, Tetrahedron and Dodecahedron, with detail;
- open Tube.

Two conventions differ from three by design: `v = 1 − v_three`, so image textures appear upright, and indices are
32-bit wherever needed.

These differ on purpose, documented here and in the gate:

- **Capsule.** Same shape as three's, but built as a lathe, so it gets twice three's cap rings for the same
  `capSegments`. Existing games depend on that tessellation; pass half the `capSegments` for three's density.
- **Lathe normals.** The engine bisects the two segment normals with equal weights and normalises them. three weights
  them by segment length and leaves the last one un-normalised.
- **Extrude.** Indexed, where three duplicates 3 vertices per triangle (63 % of three's vertex memory in the test).
  Same triangles, groups, areas and bounds. The cap triangles come out of earcut in a different order. `smoothAngle`
  (40° by default) smooths the side walls; pass 0 for three's flat look.
- **ShapeFill / earcut.** Consecutive duplicate points are dropped before triangulation, so there are no degenerate
  triangles.
- **Curves.** Tangents are analytic derivatives; three uses a finite difference, about 2e-4 off, and one-sided at the
  ends of closed curves. On closed curves the engine's Frenet frames therefore meet exactly, while three's first frame
  is tilted by about 1°. A closed `Tube` thus differs from three's by up to 3 mm on a 20 m curve. Points, `GetPointAt`,
  `GetSpacedPoints` and lengths match three to float precision.

### Utilities (BufferGeometryUtils behaviour)

| three.js | Engine |
|---|---|
| `geometry.groups`, `mergeGeometries(list, true)` | `g.Groups` (`GeometryGroup(Start, Count, MaterialIndex)`), `Geometry.MergeWithGroups(parts…)`. Box, Cylinder, Cone and Extrude fill them like three. `g.SplitByGroups()` returns one geometry per material slot, because the engine draws one material per mesh |
| `mergeGeometries(list)` | `Geometry.Merge(parts…)` / `g.Append(other)` |
| `mergeVertices(g, tol)` | `g.MergeVertices(tol)`: three's quantisation and first-use order, so the counts and order are identical. It also drops degenerate triangles |
| `toNonIndexed()` | `g.Unindex()` |
| `computeVertexNormals()` | `g.ComputeNormals()`, identical; plus `ComputeNormals(creaseDegrees)` and `FlatNormals()` |
| `computeTangents()` | `g.ComputeTangents()` returns `Vector4[]`; `g.BuildMesh(tangents: true)` adds a `tangent` attribute. The xyz equals three's; the handedness w is opposite, because the engine's v is flipped |
| `interleave(attributes)` | `g.WriteInterleaved(span, VertexChannels.Position \| Normal \| Uv \| Color \| Tangent)` returns the stride. The engine's `Mesh` is interleaved already |

### SurfaceSampler (MeshSurfaceSampler)

```csharp
var s = new SurfaceSampler(geometry /* or a Mesh */, vertexWeight: v => density[v]);   // area × Σ vertex weights
SurfaceSample p = s.Sample(seed, i);                // pure: (seed, i) → always the same point
s.Sample(span, seed); s.SampleParallel(array, seed);  // serial == parallel
// p.Position, p.Normal (interpolated), p.FaceNormal (three's), p.Uv, p.Color, p.Triangle
```

Triangle choice uses Vose's alias table, which is O(1). three uses a binary search over the cumulative weights.

### Decal (DecalGeometry)

```csharp
var g = Decal.Project(mesh, node.WorldMatrix, hit.Point, Decal.Facing(hit.Normal, spin), new Vector3(0.4f, 0.4f, 0.3f), offset: 0.002f);
w.Add(g).Material(blood);           // world space, hugs the surface; uv spans the box's front face (v flipped like every generator)
```

It clips only the triangles the mesh's cached BVH finds in the box (three walks every triangle), and the output is
indexed, one fan per clipped polygon. `maxAngleDegrees` rejects faces turned away from the projection.
`Decal.Project(Geometry, world, …)` works on a CPU geometry.

### Raycaster (Raycaster.intersectObject)

```csharp
var rc = new Raycaster { Far = 50 };                 // Near, Far, IncludeHidden, Filter, Sides
var hits = new List<MeshHit>();
rc.Cast(w.Scene.Root, ray, hits);                    // every hit, nearest first; or CastFirst(root, ray, out hit)
// MeshHit: Distance, Point, Normal (interpolated, world, facing the ray), FaceNormal, Node, Component, Mesh,
//          Triangle, A, B, C, Barycentric, Uv, Instance (instanced meshes)
```

What it handles:

- static meshes, through a per-mesh BVH cached until the vertex data changes;
- LOD level 0;
- `InstancedMeshComponent`, per instance;
- `SkinnedMeshComponent`, CPU-skinned in the current pose.

`Sides = RaycastSides.Material` (the default) follows each material's `Side`, as three does: front-sided materials are
hit from the front only. `Both`, `Front` and `Back` override it. There is no allocation per cast after warm-up; the
gate checks this.

### Bounds, spheres, rays, frustums (Box3 / Sphere / Ray / Frustum)

- **`BoundsMath`** has extension methods on the engine's `Bounds`:
  - `BoundsMath.Empty`, `IsEmpty`, `FromPoints`;
  - `Encapsulate(p | b)`, `Expand`, `Intersection`, `Contains(b)`;
  - `DistanceTo`, `Transform(m)`, `Translate`, `GetBoundingSphere`;
  - `Intersects(sphere | plane | triangle)`. The triangle test is the exact 13-axis SAT.
- **`BoundingSphere`** is a struct:
  - `FromPoints`, with three's centre and radius, and `FromPointsTight` (Ritter);
  - `Contains`, `DistanceTo`, `Intersects(sphere | bounds | plane)`, `ClampPoint`;
  - `Transform` (radius × the largest scale), `Encapsulate`, `Union`, `GetBounds`.
- **`RayMath`** has extensions on `Ray`:
  - `ClosestPoint`, `DistanceTo`, `DistanceSquaredToSegment`;
  - `Intersect(sphere | bounds | plane)`, `IntersectTriangle(a, b, c, cullBackFaces, out t, out u, out v)`, `Transform`.
- **`FrustumMath`** has extensions on `Frustum`: `Intersects(sphere)`, `Contains(point)`, `GetPlanes`.

The gate checks these against three's Box3, Sphere and Ray on 300 random cases: maximum difference 1e-5, no
disagreements.

### Measured vs three.js r186 in V8

The workload is a 65,536-triangle torus knot. The scripts are `tools/baselines/geometry/perf_three.mjs` (three) and
`sketches/geometry_tools_test.cs` (engine). The engine column is Release; the machine was loaded.

| | three.js r186 | Engine |
|---|---|---|
| 1000 rays, all hits | 2,160 ms (849 hits) | **5–10 ms** (849 hits); the BVH is built once, in 50–170 ms |
| Surface sampler: build / 100k samples | 1.9 / 35 ms | 1.7 / 4.8 ms serial, 5–8 ms parallel |
| 0.5 m decal | 33.6 ms (588 tris) | **0.3–1.6 ms** (586 tris) |

---

## Gates and references

- **`tools/check_sdf.cs`** checks:
  - primitives against analytic distances;
  - SIMD equals scalar, bit for bit;
  - `Range` soundness and `Prune` exactness on 1,260 random boxes over 21 fields;
  - the Euler and FromTo conventions;
  - `ValueNoise` against `krng.ts`;
  - the shadow: counts, bounds, vertex by vertex, triangle by triangle, culled == unculled, determinism, speed against
    TS (budget 2 s), async;
  - wrap, refine, clip, sweep, ribbon, field AO;
  - renders against three.js.
- **`tools/check_geometry.cs`** has the earlier checks, plus:
  - part 6b: generator, curve and utility parity against three r186; groups; interleave; sampler; decal; the
    bounds / ray / frustum maths;
  - part 9: the live raycast, decal and sampler scene, with speed against three.
- **References** (none are needed to run the gates):
  - `node --import ./tools/baselines/sdf/ts_register.mjs tools/baselines/sdf/shadow_ts.mts <res> <reps> <tag>` writes
    TS meshes and stats from the MALLEUS source;
  - `node tools/baselines/sdf/chrome_ref.mjs render <tag> | time <res>` renders with three.js in Chrome, or times the
    build in Chrome through the running MALLEUS Vite server;
  - `node tools/baselines/geometry/perf_three.mjs` times the three.js utilities.

## Not covered

- An SDF GPU compute path. The CPU path is about 30 ms per part; see above.
- three's exact Capsule layout and Lathe normal weighting (see *Generators*).
- `EdgesGeometry` / `WireframeGeometry` and `ParametricGeometry` as native generators. BdvEngine.Three has them; use
  `FuncCurve3` + `Tube` or `AddVertex`.
- Raycasting against points, lines and sprites (three's `Points`, `Line`, `Sprite` raycast).
- A `Layers` mask: the engine has no layers yet. `Raycaster.Filter` takes any predicate.
- `SdfWrap.Wrap` traces rays with scalar evaluation (each ray's steps depend on the previous one). It is parallel across
  rows, but not SIMD.

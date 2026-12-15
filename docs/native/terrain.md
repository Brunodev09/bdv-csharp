# Open-world GPU terrain (`[wyrdmark-terrain]`)

Engine package E2 of the WYRDMARK port (2026-11-26): a terrain for worlds of 10 km and more, drawn from texture arrays by
ONE shared grid mesh, edited in place, queried exactly from any thread. Any game can use it; MALLEUS's 2 km valley
(64 m CPU-meshed chunks) can move onto it.

| Piece | Assembly / file | What |
|---|---|---|
| `TerrainData`, `ITerrainProvider`, `TerrainEdits`, `TerrainEdit` | BdvEngine.Core `Terrain/TerrainData.cs` | the CPU side, no GPU: the game's generator, sparse 1 m edit tiles + brushes, exact `HeightAt` / `NormalAt`, physics chunk heights, binary persistence. A dedicated server / `*.Sim` project uses it alone |
| `TerrainComponent`, `TerrainStats` | BdvEngine `Terrain/TerrainComponent.cs` | CDLOD selection, tile pool in texture arrays, worker generation, in-place edit refresh, instance lists (camera + shadow) |
| `TerrainGlsl` | BdvEngine `Terrain/TerrainGlsl.cs` | the displacement hook, the per-pixel terrain data a ground shader reads, the ground-shading GLSL library |
| `TerrainLayers`, `TerrainShading`, `GroundRule`, `GroundLook` | BdvEngine `Terrain/TerrainShading.cs` | material layers as texture arrays + a data-driven splat hook (the standard ground) |

Gate: `dotnet run tools/check_terrain.cs` (GL) and `BDV_GATE_BACKEND=webgpu dotnet run tools/check_terrain.cs`.
Sketch (the ENGINE TEST RIG — a 10 km procedural island with placeholder painted layers, not WYRDMARK's look):
`dotnet run -c Release sketches/terrain_world.cs -- --spot meadow|ridge|far|dig|oblique [--edits 1] [--debug 1..6]
[--wet 1] [--snow 1] [--fly 15] [--selftest] [--coverage]`.

## 1. Use

```csharp
var data = new TerrainData(new MyWorldGen(seed));             // ITerrainProvider: thread-safe, deterministic, pure
var terrain = new TerrainComponent(data);                      // leafSize 32 (1 m vertices), levels auto, 1024 resident tiles
terrain.Ground = TerrainShading.Standard(layers, look, rules); // or your own SurfaceHook (WYRDMARK ports its ground shader)
TerrainShading.Bind(terrain.Material, layers, look);           // textures + uniforms on the terrain's material
var node = new SimObject(w.NextId(), "terrain"); node.AddComponent(terrain); w.Add(node);
terrain.Warm(w.Camera);                                        // loading screen / teleport: everything the view needs, now

float h = data.HeightAt(x, z);                                 // exact (the 1 m triangles drawn near the eye), any thread
Vector3 n = data.NormalAt(x, z);
var chunk = data.Chunk(cx, cz);                                // 33×33 heights of a 32 m chunk → a physics heightfield
data.ChunkChanged += (cx, cz) => RebuildHeightfield(cx, cz);   // after edits
data.Edit(new TerrainEdit(x, z, 2.5, TerrainEditMode.Lower, 0.5f));               // dig (raise / lower / level / smooth / reset)
data.Edit(TerrainEdit.Paint(x, z, 1.5, channel: 2));                              // paint a 1 m channel (path)
byte[] save = data.Edits.SaveChunk(cx, cz);  data.Edits.LoadChunk(save);  data.EditsLoaded();   // per-chunk saves
```

### The generator (`ITerrainProvider`)

```csharp
public interface ITerrainProvider
{
    int MaskLayers { get; }                    // RGBA8 mask layers per sample (0–4): biome weights, sea/lava/river/forest…
    TerrainBounds Bounds { get; }              // world area (xz) + height range
    void Sample(in TerrainGrid grid, Span<float> heights, Span<byte> masks);   // one call per tile (35×35 samples)
    float Height(double x, double z);          // one point (queries away from cached chunks)
}
```
Coordinates are doubles and always integer metres for the grids the terrain asks for, so a generator that must match the
TS one bit for bit (decision 3 of the proposal) computes exactly what the TS computed. Masks are bilinear in the shader
and blend toward the parent tile in the morph band, so they are seamless across LODs too.

## 2. How it draws (CDLOD on texture arrays)

- **Quadtree**: level-0 nodes are `LeafSize` (32 m), each level doubles; the top level's nodes are the roots (2048 m for
  a 10 km world: 7 levels). A node is a 32 × 32 quad grid; level L is drawn up to `LodRatio × node size` from the eye
  (default 3 → 1 m triangles to 96 m, ~8 px triangles everywhere at 1600×900, 60°).
- **One mesh**: every drawn piece is a *quadrant* (16 × 16 quads + a skirt ring) of the same grid mesh; an instance =
  (node origin, spacing, level, tile slot, parent tile slot, quadrant offset). The camera draw is ONE instanced draw
  (`InstancedMeshComponent`), each shadow view that can see the casters ONE more (a bounded shadow-only component, §5; far
  cascades draw a half-resolution grid). Per-frame CPU work: the
  quadtree walk (~250–450 quadrants, front to back) and, only when the selection changed, small per-instance attribute
  uploads.
- **Tiles in texture arrays**: a node's data is one layer of each array — heights `R32F` (35 × 35: the 33 × 33 vertices +
  a border ring for normals), normals `RG16F`, the provider's masks `RGBA8` (side by side), all sampled by slot index. The
  1 m paint is a page table (one texel per 32 m chunk of the world) into an `RGBA8` array of 33 × 33 pages, one per edited
  chunk. Memory: 24.5 KB per resident tile (1024 tiles = 25 MB) + paint pages.
- **Morphing (no seams, no pops)**: each vertex slides toward the parent grid with distance (`MorphStart`..95 % of the
  level's range); at a level boundary the finer side is fully morphed, so both sides are the same triangles over the same
  samples. Heights interpolate on the cell's split diagonal (`TerrainData.Split`, §5b) — the triangulation `TerrainData.HeightAt` uses, so the
  CPU answer is exactly the surface drawn at level 0. In the fragment shader normals and masks blend to the parent tile by
  the same factor. The gate renders with a magenta sky from three views and finds no magenta inside the terrain.
- **Residency**: a node refines only when its children's tiles are resident (else it draws coarser; skirts hide the
  transient crack). Tiles are requested by the walk (coarse and near first, children prefetched within
  `PrefetchScale × range`), generated on worker threads (`WorkerCount`, `ThreadQos.Utility`; or a host job system through
  `JobRunner`), uploaded on the main thread within `UploadsPerFrame` / `UploadBudgetMs`, evicted least-recently-used.
  Buffers are pooled: streaming allocates nothing per frame.

## 3. Edits: in place, every level

`TerrainData.Edit` applies a brush stroke to the sparse 1 m edit tiles (WYRDMARK semantics: raise/lower by `Amount ·
fall`, level toward a target, 3 × 3 smooth, reset; paint sets its channel and fades the others; deltas clamped to
`Edits.MaxDelta`; `EditedMarkChannel` marks edited ground in a paint channel — WYRDMARK's `aPaint.w`) and publishes the
per-point height change. The terrain then patches **every resident tile of every level** that holds one of those points:
the CPU copy (copy-on-write, so concurrent readers never see half an edit), the height sub-rectangle and the normals
around it (sub-rectangle uploads), the paint pages of the touched chunks. Tiles generated after the edit already contain
it (an edit version per tile), tiles in flight are thrown away and generated again. The gate checks that every resident
tile after in-place edits is identical to a fresh generation and that the picture equals the one rendered with the edits
baked in from the start. Edits persist per 32 m chunk (`SaveChunk` / `LoadChunk`, versioned binary with a migration hook;
an E1 `ChunkStore` section stores the bytes as they are).

Normals of edited sub-rectangles are recomputed on the CPU with the same code the generation uses (that is what makes
in-place == regenerated hold bit for bit). A compute path would need the normal array to be a storage texture (Apple
GPUs lose lossless compression on every terrain pixel's sample) or a buffer→texture copy the RHI does not have yet; the
CPU path costs microseconds per stroke (see §6).

## 4. Ground look

The terrain composes its own hook in front of `Ground`, the game's ground shading. A ground hook's `Fragment` reads:

| global | what |
|---|---|
| `trN` | world normal of the surface (normal tiles, seamless across LODs); `N` is already set to it |
| `trM0 … trM3` | the provider's mask layers (vec4 each) |
| `trPaint` | the 1 m paint (RGBA of the edit tiles), 0 where never painted |
| `trSlope`, `trDist`, `trLevel`, `trMorph` | 1 − n.y, distance to the eye, LOD level, morph factor |

plus everything a surface hook reads (`v_worldPos`, `V`, `u_time`, …) and writes (`albedo`, `rough`, `N`, `ao`,
`emissive`). Lighting, CSM shadows, IBL and fog stay the engine's.

- **`TerrainGlsl.Library`**: `grNoise / grFbm` (WYRDMARK's `vn / fbm2`, bit for bit), `grBlend` (`hm`, height-based
  blending), `grPlanar`, `grRotated` (`tR`), `grDetiled`, `grTri` (`tTri`), `grTri2` (`tTri2`), `grStrataAt` (`strata`),
  `grWhiteout`, `grReflect`. WYRDMARK's ground shader (`src/ground/shader.ts`) ports onto it as is: `vW0 → trM0`,
  `vW1 → trM1`, `vX → trM2` (sea, lava, river, forest), `vPaint → trPaint` (tilled, paved, dirt, edited =
  `EditedMarkChannel 3`), `uGround → TerrainLayers.Albedo`, `gUV = vec2(x, −z) / 2` as before.
- **`TerrainLayers`**: the layers as texture arrays — `Albedo` sRGB rgb + painted height in alpha (trilinear mips, 8×
  aniso) and optionally `Surface` (normal xy, roughness, AO). WYRDMARK's 35 exported 128 px layers drop in unchanged
  (`LoadPacked(bytes, names)` takes the same packed buffer `groundtex.ts` builds; `surface: false` = its look, shaded
  from the terrain normals only).
- **Verified drop-in** (2026-11-26): `tools/terrain/port_ts_ground.py` turns WYRDMARK's `src/ground/shader.ts` into the
  four hook parts with renames only (every formula, constant and layer index is the TS one: `vW0/vW1/vX/vPaint/vWP/vWN` →
  `trM0/trM1/trM2/trPaint/v_worldPos/trN`, `diffuseColor` → `albedo`, `roughnessFactor` → `rough`,
  `totalEmissiveRadiance` → `emissive`, the furrow normal → `N`, the sky reflection added in `Final`); the 35 layers were
  read from the running game (`groundTexture().image.data`, 128 px, exact texels — what port-assets exports) and loaded
  with `LoadPacked`. `sketches/terrain_world.cs --wyrd <dir>` renders WYRDMARK's ground on the engine terrain
  (shots `rig_wyrd_*`: the rig's terrain shapes and biome masks, WYRDMARK's shading and textures). The same-spot side by
  side needs the C# worldgen (port-kernel) behind an `ITerrainProvider`.
- **`TerrainShading.Standard(layers, look, rules)`**: the standard ground for games without their own shader — WYRDMARK's
  techniques as data. Each `GroundRule` (layer, tile size, coverage = mask window × slope window × altitude window ×
  patches, ragged by noise, or any GLSL expression) composites over the ones before it by the painted heights; planar
  layers are de-tiled by a rotated second sample, `Triplanar` rules (cliffs) project three ways with whiteout normals
  and painterly strata; a finer detail copy near the eye, painterly macro colour drift, an altitude snow line (never on
  cliffs), rain wetness (darker, glossier, puddles in hollows reflecting `GroundLook.Sky`), weather snow cover (upward
  faces, hollows first), specular anti-aliasing from the normal's screen-space variance.

## 5. Shadows and collision

- The terrain casts through shadow-only instanced components: the same selection without the camera's frustum culling,
  limited to `ShadowDistance` (default: the cascades' `MaxDistance` × 1.25 + 50 m), cascade 0 with the full grid (identical
  to what it receives, no self-shadowing acne), cascades 1+ with the half-resolution grid. WYRDMARK merged its casters into
  one draw per cascade and rebuilt that mesh on the CPU (~1 ms every 6 frames); here there is no CPU rebuild at all.
- **Bounded casters** (2026-11-27): the caster component carries the union of its quadrants' boxes (skirts included) as
  `InstancedMeshComponent.CullBounds` — an engine option for instances a vertex hook places — so every shadow view culls it
  like any other caster. Before, it was never culled: every spot light and every face of every shadowed point light drew
  the whole caster list (WYRDMARK keeps its fire-shadow light registered while dark, parked at y = −10 km: six cube faces
  of ~470 full-resolution quadrants every frame for nothing). `ShadowClusterSize` (> 0, m) additionally splits the casters
  by world cell, each cell its own bounded component, so a sun cascade draws only the cells its box (extruded toward the
  sun) touches; on WYRDMARK's board that was not a measurable win over one bounded caster (more draws; 256 m cells were
  even slower at peaks_far), so the default is one. The picture is unchanged: `BDV_AB=terrainclusters` (RenderAB) renders
  the same frame with every caster component unculled, and `check_terrain` §6 compares one caster with 256 m cells.
  WYRDMARK board (1600 × 900, WebGPU, in-process A/B alternating every 40 frames, ~500 GPU samples per state, median):
  hearth_noon 23.63 → 22.49 ms, hearth_dusk 24.03 → 23.20, gloam_1010 29.76 → 27.89, coast_1500 28.52 → 27.85,
  peaks_far 18.52 → 17.98; what the terrain casters still cost (vs none): 0.16–0.62 ms.
- Collision: `TerrainData.Chunk(cx, cz)` returns the 33 × 33 heights of a 32 m chunk at 1 m (edits included), immutable
  (an edit publishes a new one and raises `ChunkChanged`); `EnsureChunks(x, z, r)` builds them around a point in parallel.
  Physics (E4) builds its heightfields from them. `HeightAt` / `NormalAt` / `SlopeAt` / `PaintAt` / `MasksAt` are
  thread-safe; queries inside a cached chunk are four array reads.

## 5b. Cell split (`CellSplit`, 2026-11-27)

Grid heights are shared by every path; *between* grid points the surface depends on which diagonal splits each cell, and on
rough ground the two choices differ by centimetres (40 cm worst on the gate's field). WYRDMARK's TS terrain splits along
x + z = 1 everywhere — its mesh index order `(a, c, b), (b, c, d)`, its `TERRAIN.heightAt` (`fx + fz ≤ 1`) and its Rapier
heightfield colliders (measured in Chrome: downward rays agree with the x + z = 1 surface to 0.17 mm, with the other one
only to 45 cm) — so grass roots, tree feet and the player's feet need the same split natively.

```csharp
var data = new TerrainData(gen) { Split = CellSplit.AntiDiagonal };   // default CellSplit.Diagonal: (x, z)–(x+1, z+1), unchanged
var hf = HeightfieldData.Prepare(origin, 1, 33, data.Chunk(cx, cz).H, maxError: 0, split: data.HeightfieldSplit);   // physics
new HeightfieldCollider { …, Split = CellSplit.AntiDiagonal };                     // the component form
TerrainCell.Height(split, h00, h10, h01, h11, fx, fz);                              // the one interpolation every CPU path uses
```

| path | what it does with the split |
|---|---|
| `TerrainData.HeightAt` / `NormalAt` / `SlopeAt` / `Raycast` | `TerrainCell.Height(Split, …)` (normals = central differences of it) |
| `TerrainComponent` grid mesh | index order from `TerrainCell.Triangles(Split)` at EVERY level (and the half-res shadow grid); the vertex shader interpolates morphing vertices with the same expression. Coarser levels split their own (2 m, 4 m …) cells the same way; they are a different surface from the 1 m one anyway (LOD) — only level 0 (1 m, within ~96 m) is the gameplay surface, and morphing stays crack-free for both splits (a fully morphed child lands exactly on its parent's triangles either way). `GridSplit` reads the split back from the mesh's index buffer; `DrawnHeightAt` mirrors what is drawn with it |
| shading normals | unchanged (smooth per-vertex normals from the normal tiles: the same for both splits) |
| Jolt `HeightfieldData` (compressed) | Jolt's heightfield always splits (x, z)–(x+1, z+1). An anti-diagonal chunk is built from the samples turned a quarter turn about +Y inside a `RotatedTranslatedShape` (a proper rotation: no mirroring, so no inside-out winding, normals and materials untouched, sub-shape ids pass through the decorator, CharacterVirtual contacts verified), local coordinates within the chunk |
| Jolt `HeightfieldData` (exact, `maxError ≤ 0`) | a Jolt triangle mesh of the same triangles (any split), vertices chunk-local in a translating decorator |
| `HeightfieldData.HeightAt`, `ShapeGeometry.TriangulateField` (navigation) | the field's `Split` |

Precision: Jolt's heightfield stores ≤ 8 bits per sample per block, so a compressed chunk collides within its
quantisation (8 mm worst on the gate's deliberately rough field, `maxError` 2 mm or 0.1 mm alike — the 8-bit floor);
exact chunks collide on the query to 1e-5 m. Measured (both splits alike, Release, M4 shared): rays 1.7–1.8 µs compressed /
2.9 µs exact; chunk build 0.08–0.13 ms compressed (anti-diagonal +0.05 ms for the turned copy) / 0.67–0.70 ms exact (a
worker); 800 characters 2.5–2.7 ms per step compressed / 3.2 ms exact. The split itself costs nothing at run time (same
triangles, same draws, same shader cost); exact chunks cost ~5× the build and ~1.7× the ray.
WYRDMARK uses the TS split with exact chunks (TS's Rapier field is exact float32 too).

Gate (`check_terrain` part 5, both splits, `sketches/terrain_split.cs`): at 4 000 random points of a twisted field the drawn
surface (the mesh's own triangles over the resident tiles) == the query (0 m), exact Jolt rays 1.1–1.3e-5 m, exact
CharacterVirtual ground contacts 1.1–1.3e-5 m, compressed ≤ 8.1 mm; every Jolt result is 30–43 cm off the other split.
WYRDMARK (`--selftest determinism`): the engine query on the TS split vs TS's own `TERRAIN.heightAt` dump.

## 6. Measured (2026-11-26, Apple M4, the Mac shared by ~6 agents — load average 10–16: ranges, not records)

Native: `sketches/terrain_world.cs`, 1600 × 900, WebGPU, Release, flying 15 m/s at 2 m above the ground (`--fly 15
--fixed-dt 0.016667 --bench 300`), 3 cascades over 400 m, 7 levels over 10 km. Chrome: WYRDMARK in Gloamwood
(`/?quick=1&biome=gloam&tod=12`), headless Chrome on the same Mac, the terrain's functions timed in the page
(`TERRAIN.update`, `buildMesh`, the merged shadow caster's `update`), flying by teleport steps at 15 m/s.

| | WYRDMARK in Chrome | native terrain |
|---|---|---|
| camera draws | 123 (one per shown node) | **1** |
| shadow draws | 3 (one merged caster per cascade, rebuilt on the CPU) | **3** (one per cascade, no CPU rebuild) |
| main-pass triangles | 0.28 M | 0.17 M (1 m within 96 m, ~8 px triangles everywhere) |
| main-thread terrain work, standing | 0.29 ms / frame | 0.15–0.25 ms (the CDLOD walk) |
| main-thread terrain work, flying 15 m/s | **1.23 ms / frame** average (update 0.83 + caster rebuild 0.38, rebuild max 3.6 ms) | **0.16 ms median, 0.39 ms p95** (walk 0.16, uploads 0.02 avg / 0.14 p95) |
| meshes built on the main thread while flying | 104 per 600 frames (BufferGeometry each) | 0 (tiles: 3 sub-image uploads each, 0.14 per frame) |
| garbage | per node: typed arrays + a BufferGeometry | 2.2 KB / frame for the whole sketch, 0 GCs in 300 frames |
| GPU frame (whole sketch: terrain + 3 cascades + sky + post) | — | 4.2 ms median, 9.5 p95 (137 fps uncapped) |
| tile generation (worker) | 4 web workers | 1.4–1.9 ms per 35 × 35 tile per worker thread (the rig's 8-octave generator) |

Whole sketch (terrain + 3 cascades + gradient sky + post) at 1600 × 900: 137–303 fps uncapped depending on the machine's
load, 163 MB Metal memory, 464 MB footprint.

GL fallback: the same pictures and checks; flying 0.33–0.35 ms median but 3.4–7.9 ms p95 — the GL driver synchronises
sub-image uploads into texture arrays the GPU is still reading (WebGPU's queue writes do not).

Gate `check_terrain` (2026-11-26, both backends, all 18 checks pass): coverage 16 384 cells exactly once (0 holes, 0
overlaps); 435 resident tiles after in-place edits identical to regenerated (max |Δ| 0); a whole clear + reload of the
edits regenerates every tile in place (max |Δ| 0); in-place edit picture == baked picture (0 px); `HeightAt` == drawn
level-0 surface (max |Δ| 0) and == generator + delta at grid points; 100 000 parallel queries == serial; ground raycasts
land on the surface (< 1 mm); physics chunks immutable + `ChunkChanged`; persistence round trip; 0 crack (magenta) pixels
in a down, a grazing and a mountain view; 5 draws with terrain vs 1 without (1 camera + 3 cascades); 1.8–2.2 KB garbage
per frame for the whole sketch while flying (0 GCs in 300 frames); terrain main thread 0.33–0.44 ms median in the gate's
Debug build (0.16–0.17 ms in Release).

2026-11-27 (bounded casters): `check_terrain` 41/41 on WebGPU, 39/39 on GL — still 1 + 1 per cascade draws with the default
one bounded caster; with 256 m cells 29 shadow draws for 23 cells × 3 cascades (69 unculled) in the meadow view; 256 m cells
== one caster to the pixel (high sun, low sun, mountain); RenderAB culled == unculled in the same frame (0 px, noise floor 0).

## 7. Hosting on the streaming package (E1)

E1's `WorldStreamer` / Jobs v2 (in its workspace at the time of writing) can host the tile generation after the merge:
`terrain.JobRunner = (work, state) => Jobs.Run(work, state, priority: JobPriority.Low);` — each job pulls the most
important queued tile when it starts (the CDLOD walk re-prioritises every frame), at most `WorkerCount` in flight, and the
terrain's own threads are not started. Edits persist through `ChunkStore` as a section holding `TerrainEdits.SaveChunk`
bytes (`store.Write(cx, cz, "terrain.edit", w => w.Bytes(bytes))`, read back with `LoadChunk` + `EditsLoaded`). A
`StreamLayer` per level (chunk = node size, radius = the level's range × `PrefetchScale`) is the alternative if the
residency should be the streamer's; the CDLOD walk then reads residency from `layer.TryGet`.

## 8. Known gaps

- Selection is on the CPU (a few hundred box tests, ~0.3–0.5 ms in the loaded sketch); a compute walk + indirect draw
  would remove it — worth it only if E3's GPU-driven instancing generalises to arbitrary per-instance data.
- Shadow casters are culled per view by 256 m cell (§5), not per quadrant: a cascade draws every quadrant of a cell it
  touches. Per-quadrant culling would need per-view instance lists (or E3's GPU cull for arbitrary per-instance data).
- Normals of edits are recomputed on the CPU (see §3).
- Caves / overhangs: a heightfield. Cliffs are triplanar-shaded heightfield slopes (as in WYRDMARK).

## [wyrdmark-perf-render] Drawn-tile bounds and the split camera draw (2026-11-28)
Each resident tile keeps the largest byte of every mask channel (computed on the generation worker) and its height range;
`Stats.DrawnMaskMax` / `DrawnHeightMax` fold the camera's drawn tiles and the parents they morph to (`Selected` fires right
after the selection). `SetVariant(groundHook, features)` + `FeatureOf` draw the tiles whose features lie inside a specialised
ground hook's in a second camera draw (a `Material.CreateTwin` of the terrain material: its uniforms are the same block) once
its programs are ready (`Material.PrepareSurfaceHook`); the rest keep `Ground`. `ComposeFor(ground)` gives the material hook a
ground hook draws with. WYRDMARK's use: perfrender.md.

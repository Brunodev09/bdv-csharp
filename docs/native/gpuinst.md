# GPU-driven instancing: `InstancePool` (vegetation-scale instance sets)

`InstancePool` draws a persistent, chunk-addressable set of instances of several prototypes, for example a forest of 100 000
trees of 20 species. Each prototype has up to 8 LOD levels, and each level is one or more mesh parts.

Every view of a render culls every instance on the GPU, one compute pass per pool. The views are the camera, each sun cascade
(or the sun box), each shadowed spot light and each face of each shadowed point light. The same pass also picks the distance
LOD with crossfade bands, applies the per-cascade caster rules and the per-instance hide bits, and compacts the survivors into
indirect arguments. Each material group is then one `MultiDrawIndexedIndirect` per pass. After the first upload, the CPU does
no per-instance work in a frame.

- Gate: `dotnet run tools/check_gpuinst.cs` (`-- --quick` skips the 100 000-instance case).
- Scenes:
  - `sketches/gpuinst_gate.cs`: the gate's test rig.
  - `sketches/gpuinst_forest.cs`: a rig of 100 000 trees, 20 species × 3 LODs + impostors, with an in-engine CPU-LOD
    baseline.
  - `sketches/gpuinst_wyrdmark.cs`: 100 000 of the EXPORTED WYRDMARK trees, from `wyrdmark/port-assets`.
- Code:
  - `3d/InstancePool.cs`: API, storage, planner, CPU reference.
  - `Graphics/Rhi/Engine/RhiInstancePool.cs`: the compute pass.
  - `Core/MeshRenderer.GpuInst.cs`: the renderer lanes.
  - `Core/GpuInstGlsl.cs`: the shader twins.

## Use

```csharp
var pool = new InstancePool("forest", data: ("aTree", 4));      // per-instance data that hooks read by name (vec4 here)
int oak = pool.AddPrototype(new InstancePrototype("oak") { Band = 3f }         // ±3 m crossfade at every boundary
    .Lod(30,   (oakBark0, bark), (oakLeaf0, leaf))                // LOD0 up to 30 m: two parts, two materials
    .Lod(120,  (oakBark1, bark), (oakLeaf1, leaf))
    .Lod(1300, (impostorCard, impostorMat)));                     // the last level's distance is the draw distance
pool.Prototypes[oak].Levels[2].CastShadows = false;               // the impostor casts nothing
var zone = pool.AddChunk(matrices, protoIndices, data);           // a streamed 64 m zone: uploads only its pages
pool.SetHidden(zone, 17, true);                                   // a felled tree, a picked plant: one bit, no rebuild
pool.RemoveChunk(zone);                                           // the zone streams out: nothing re-uploaded
pool.CascadeRules[1] = new InstanceShadowRule(minLod: 1);                                // coarse cascade: LOD1+ casters
pool.CascadeRules[2] = new InstanceShadowRule(minLod: 2, minSize: 1.5f, minDistance: 130); // far cascade: big, far ones
pool.LocalLightRule = new InstanceShadowRule(maxDistance: 60);   // spot / point lights
pool.LodScale = quality;                                          // multiplies every distance
node.AddComponent(pool);
```

| Member | What |
|---|---|
| `InstancePrototype.Levels[l].Within` | the far edge of level l, in metres. It is multiplied by `LodScale`, and also by the instance's scale when `ScaleDistances` is set (the `LodComponent` rule). |
| `.Band` | the crossfade half-width at every boundary and at the draw distance (0 = levels pop) |
| `.LocalBounds` | the local box for culling and size rules (default: the union of the level meshes) |
| `InstanceLod.CastShadows`, `InstancePart.CastShadows` | the level / part casts (and the material must cast) |
| `InstanceLod.Dither` | the engine's crossfade (default on), described below |
| `AddChunk(transforms, prototypes, data, colors, key)` | affine world matrices, one prototype index each, `DataFloats` data floats each, optional colours |
| `SetHidden` / `IsHidden`, `SetTransform`, `SetData`, `SetColor`, `GetTransform` | per-instance edits; only the touched record (64+ B) or bit word is uploaded |
| `SetPrototypeVisible(p, on)` | show / hide every instance of a prototype (WYRDMARK `setReveal`): one flag |
| `CascadeRules[c]`, `SunRule`, `LocalLightRule`, `LocalLightShadows` | which instances each shadow view draws (data, evaluated per instance) |
| `Stats` | instances, chunks, pages, groups, views, reserved capacity, draws, prepare ms; on the CPU path, also entries per view |
| `InstancePoolDiagnostics` | `RequestCheck()` / `LastCheck` (the GPU-vs-CPU check), `ForceCpu`, `MultiDrawCalls` |

Instances are in world space. The owner node's transform is not applied, because a streamed world has no meaningful parent
for its vegetation.

## Shaders: the materials stay theirs

A pool draws with the programs its materials already use (built-in Lit / PBR / Unlit, surface hooks, physical layers, and
their shadow variants), regenerated as GPU-instance twins (`GpuInstGlsl`):

- In the instanced vertex stage, the per-instance inputs `i_model` (5–8), `i_normal` (9–11), `i_color` (13) and every data
  attribute the pool declares (`vec4 aTree;` in a hook's `Attributes`) become globals.
- `bdvGiFetch()` fills them first thing in `main()`. It reads the pool's record buffer, which is a buffer texture on unit 14
  (a read-only storage buffer on WebGPU).
- That buffer is indexed by one per-instance `uint`: the compacted entry the cull wrote (slot in bits 0–23, crossfade
  threshold in 24–30, incoming flag in 31).
- The normal matrix is `transpose(inverse(mat3))`, built from the columns' cross products. It is the value the CPU lanes
  upload, and each instance needs 36 fewer bytes.

So everything a hook does elsewhere works unchanged: wind and sway in `Vertex` (it also runs in every shadow pass),
billboards in `WorldVertex`, translucency in `Light`, and cut-outs with alpha-to-coverage under MSAA.

The twin adds these built-ins (`GPU_INSTANCES` is defined in these programs):

| Built-in | Stage | What |
|---|---|---|
| `i_lod` | vertex | `vec2(threshold, incoming)` |
| `v_giLod` | fragment | the same value |
| `bdvLodKeep(key)` | fragment | whether a fragment with this key belongs to this level |
| `i_proto` | vertex | the prototype index, when the source mentions it (impostor atlases) |

`Materials.Shader` materials (`GlslMeshShader`) have twins too: their instanced and shadow variants, transformed the same
way. Hand-written `MeshShader` subclasses are skipped, reported once.

### Crossfade

In the band around boundary l, at camera distance d, let `t = smoothstep(D − b, D + b, d)`. The outgoing level keeps the
fragments whose key is below `1 − t`, and the incoming level keeps the rest. Coverage is therefore exactly full: no fragment
belongs to both levels, and none belongs to neither.

With `InstanceLod.Dither` the engine uses a 4×4 ordered dither key, so the two levels show complementary pixels. Without it,
a hook can fade on its own key: whole leaves, as MALLEUS does (`bdvLodKeep(leafKey)`).

Shadow views draw one level per instance: the dominant one, raised to the rule's `MinLod`.

## How it works

**Storage (per pool, persistent).**
- Records live in 64-slot pages (a streamed zone of 60–100 instances wastes little). A record is 4 texels (affine matrix ×3 + header), plus colour, plus one texel per data
  attribute.
- A chunk owns a list of pages, so adding a chunk uploads only its pages, and removing one uploads one word.
- A chunk table of generations: a removed chunk's stale records die without being touched.
- A hide bitset with one bit per slot.
- The prototype table: local box, radius, levels, band, cast mask, list offset.

**Geometry.** Every part's mesh joins a draw group keyed by (material, dither, vertex layout). Each group merges its meshes
into one vertex/index buffer (32-bit indices, custom per-vertex attributes concatenated). Every (prototype, level, part) is
one draw entry: a range of that buffer. A group is therefore one `MultiDrawIndexedIndirect` per pass, whatever its number of
species and levels.

**Per render (per renderer: the world, a planar reflection inside it and a probe capture each have their own frame):**

1. **Plan (CPU).** The CPU reserves the compacted-entry capacity without a GPU prefix sum and without any readback:
   - For each live chunk it takes the chunk's world box, the distance range of its instance origins to the camera, its
     scale range, and its histogram of prototypes.
   - For each view that sees the chunk's box, every (prototype, level) the chunk can reach adds that prototype's count to
     the view's list capacity.
   - Those capacities are upper bounds of what the per-instance pass can emit. The lists are packed by a prefix sum on the
     CPU: a few KB of `(base, cap)` per render.
2. **Cull (compute, one thread per slot).** Each thread:
   - checks the chunk generation and the hide bit;
   - computes the world box exactly as `Frustum.TransformBounds` does, and the squared camera distance;
   - picks the level and crossfade band, and the fade code;
   - then, for each view, runs the plane test exactly as `Frustum.Intersects` does (plus the light sphere for point faces)
     and applies the view's caster rule;
   - appends the entry to the (view, prototype, level) list with an atomic, clamped to the planned capacity. Overflow is
     counted (the gate requires 0).
3. **Finalize (compute, one thread per (view, draw entry)).** Each thread writes the `DrawIndexedIndirect` arguments: the
   entry's index range, its list's count and its base as `firstInstance`.
4. **Draw.** For each pass and each group: bind the twin program, the record buffer and the entry stream, then issue one
   `MultiDrawIndexedIndirect` over the group's arguments in that view.

**OpenGL 4.1 (no compute).**
- `CullSlot`, the C# twin of the kernel, runs in parallel on `Jobs`.
- Only the 4-byte entries are uploaded.
- The non-empty ranges are drawn one by one, re-pointing the entry stream per range (GL 4.1 has no base instance).
- The shaders are the same. `BDV_GPUINST=cpu` (or `InstancePoolDiagnostics.ForceCpu`) runs this path on WebGPU too.

## Verified (`tools/check_gpuinst.cs`)

- **Visible sets.** For every view of a render, the GPU's lists equal the CPU reference instance for instance (sorted
  lists, fade codes within one step).
  - Scenarios: default camera, far camera (bands, impostors), top camera, cascade rules, hide bits with chunk churn, a
    hidden prototype, a `Materials.Shader` (custom GLSL) material, a point light (6 faces) plus a spot, no band, 100 000
    instances.
  - Every draw's arguments are checked too, and list overflow must be 0.
  - A mismatch within float rounding of a decision (a plane, a threshold) would count as a "tie"; none has occurred.
- **Pictures.**
  - GPU path == CPU path: the same entries drawn by the same programs; a pixel or two can differ where overlapping
    instances tie in depth.
  - Hide bits hide; the pool casts cascade shadows.
  - The `Materials.Shader` twin draws (GPU == CPU).
  - The colour pass is one draw per material group; allocation is 0.8 KB per frame (the engine's baseline).
- **GL 4.1.** The CPU path draws the WebGPU picture: 0.001 % of pixels differ by more than 8.

## Measured (Apple M4, 1600×900, three cascades; a shared machine at load 18–80, so the ranges are wide)

Test rig `sketches/gpuinst_forest.cs`: 99 200 trees, 20 species × 3 mesh LODs + an impostor card, 64 m chunks over
2.56 km, the camera flying a loop, 240–300-frame `--bench` runs interleaved.

| | InstancePool, compute (WebGPU) | InstancePool, CPU path | one InstancedMeshComponent per (species, LOD, part), CPU refill every 20 m (WYRDMARK's design) |
|---|---|---|---|
| draws per frame (whole scene) | **13** (pools: 3 colour + 6 shadow, each a MultiDrawIndexedIndirect) | 130–166 | 210–282 |
| GPU per frame, median (load ≈ 20) | **0.81–0.87 ms** | 2.6 ms | 3.2–3.8 ms |
| main-thread render, median (load ≈ 20) | 1.7–2.2 ms | 1.3–6.9 ms | 1.9–4.8 ms |
| of which the pool (`mr.gpuinst`: plan + uploads + recording, or the CPU cull) | 0.44 ms (1 600 chunks) | 1.1 ms (cull on `Jobs`) | — (its shadow lane alone: 2.0 ms) |
| CPU time issuing draws (`drawCallMs`) | 0.09 ms | 0.5 ms | 2.0 ms |
| allocation per frame | 0.8–0.9 KB | 1–2 KB | 1.7–4 KB |
| `AddChunk` | 0.5–1.2 µs per instance (100 k in 47–116 ms; the first chunk merges the geometry) | | |

**The exported WYRDMARK trees** (`sketches/gpuinst_wyrdmark.cs`): 99 198 trees of 20 species. The levels are LOD0, LOD1 and
the impostor cards, with the TS distances and shadow flags; 95 draw entries.
- The whole forest is 2 draw groups: **2 colour + 6 shadow draws per frame**.
- GPU lists == the CPU reference (14 809 entries, 0 mismatches).
- Pool preparation takes 0.08–0.41 ms per frame on the GPU path and 1.1–2.4 ms on the CPU / GL path.
- A Gloamwood-like loaded set (15 514 trees within 450 m, 179 chunks) prepares in 0.25 ms.

WYRDMARK in Chrome (Gloamwood, noon, `src/qa/tools/perf.mjs` + a vegetation census):
- 19 859 vegetation instances in the loaded zones; 6 179 drawn by 82 main-pass vegetation draws + 108 shadow draws
  (0.33 M + 0.55 M triangles).
- The CPU LOD fill costs 2.6–11.5 ms when cold and 0.8–8.2 ms when warm.
- Native: the whole vegetation set is 2 groups (the exported `wm/solid` + `wm/foliage` materials), i.e. **2 draws per
  pass**, with no fill at all. Zone arrival is an `AddChunk` (1–3 µs per instance: ≈ 0.1–0.3 ms per 64 m zone).

**Memory** (64-slot pages):
- 16 B per texel per instance slot on the GPU, plus the same CPU mirror. That is 4 texels = 64 B with no colour and no
  data, so 100 000 trees take 6.4 MB on the GPU.
- Per render: 4 B per instance per view it is drawn in (the compacted entries), sized by the planner.
- Chrome's WYRDMARK keeps 64 B per instance in its per-zone matrix caches plus 64 B in the drawn `InstancedMesh` buffers,
  and rebuilds them on the CPU.
- Footprint of the 100 k WYRDMARK-tree sketch after loading: 817–849 MB, including the 982-layer swatch array, the
  engine and the frame targets.
- The transient peak while loading (2–3 GB) is the swatch upload, not the pool (see Limits).

## For the WYRDMARK port (Wyrdmark / Wyrdmark.Sim)

The vegetation view (client `Wyrdmark`) is one `InstancePool` for every veg def: trees, bushes, decor, rocks, ores and logs
(`sketches/gpuinst_wyrdmark.cs` is the working pattern on the exported assets).

**Prototypes.** One prototype per def, plus one per `pickedLods` variant (hidden or shown as picked).
- Levels come from `port-assets/manifests/veg.json`: each LOD's `dist` → `Within`, `shadow` → `CastShadows`, and its GLB's
  two primitives → parts with the port's `wm/solid` and `wm/foliage` materials (surface hooks: swatch array by `aMat.x`,
  wind by `aMat.z`, emissive `aMat.y`, foliage cut-out + A2C + sun translucency).
- All defs share those two materials, so the whole vegetation is **2 draw groups: one multi-draw each per pass**.

**Caster rules.** `kernel/veg.ts` `cascadeFilter` as data:
- `CascadeRules[0] = new(maxDistance: 150)`
- `CascadeRules[1] = new(minSize: 0.6f)`
- `CascadeRules[2] = new(minSize: 1.5f, minDistance: 130)`

Keep vegetation out of the fire cube with `LocalLightShadows = false` (QA K4), or use `LocalLightRule` with a `maxDistance`.

**Zones.** The Sim's 64 m zone scatter (`terrain/scatter.ts` port, prepared on the E1 streamer's workers) hands each zone's
matrices and def indices to the view.
- When a zone builds (main thread): `AddChunk(matrices, protos, key: zoneKey)`, about 1–3 µs per instance.
- When it is released: `RemoveChunk`.

**World state.**
- `WORLD.removedVeg` (felled, cleared) → `SetHidden(chunk, i, true)` when the zone is added and whenever it changes.
- `VEG.hide(inst)` → `SetHidden`; `setReveal(defId, fn)` → `SetPrototypeVisible`; picked plants → `SetHidden`, shown again
  on regrow; location `clears` → `SetHidden` for the instances in the disc.
- The hit wobble (TS patches the instance matrix) → `SetTransform` for the hit tree each frame, which uploads one record.
- Terrain edits (`editDelta`) → `SetTransform` of the instances in the edited rectangle (or remove and re-add the zone).

**Quality setting.** `LodScale` (WYRDMARK `vegSettings` / graphics preset).

Grass is not a pool (35 k tufts in 8 m cells around the camera): it belongs to compute-generated blades per tile.

## Draw order and plan-gated indirect draws (`[wyrdmark-flora]`, board finish 2026-11-27)

- **`InstancePool.DrawOrder`** (`InstanceDrawOrder.NearFirst`, the default, or `Prototype`): the draw entries of a material
  group are level-major — every prototype's LOD 0, then LOD 1, … — so nearer instances reach the depth buffer first and
  early depth testing can reject the hidden fragments of farther cut-out foliage (whose `discard` defeats a tile GPU's
  hidden-surface removal). Set it before the first frame (it re-merges the groups); `BDV_GPUINST_ORDER=proto` restores the
  old order for A/B. Measured on the WYRDMARK board (hearth_noon, `BDV_OVERDRAW`): the colour pass shades 0.7 % fewer
  fragments — the vegetation there is sparse; the order costs nothing.
- **Plan-gated indirect draws**: a group's multi-draw is issued as the runs of entries whose list the CPU planner gave room in
  that view (`ListCap > 0`). An entry with no room cannot hold an instance, and where the API has no multi-draw (wgpu loops it
  per entry on Metal) every empty indirect draw still costs the GPU's command processor and the encoder. WYRDMARK's 106-def
  vegetation at hearth_noon: **96 instead of 1,089 indirect draws a frame** (camera + 3 cascades). The picture is unchanged
  (gate). `InstancePoolDiagnostics.IndirectDraws / IndirectEntries / IndirectCalls` count them; `SkipEmpty = false` (or
  `BDV_GPUINST_SKIPEMPTY=0`) issues every entry (A/B).
- **Empty-gap merge**: a run of live entries is split from the next one only across at least `SkipGap` empty entries
  (shorter stretches are drawn through as empty indirect draws; leading and trailing empties are always trimmed). Near views
  — the camera and the first sun cascade — split at every empty entry (`BDV_GPUINST_SKIPGAP`, default 1); the far shadow
  views — cascades 1+, point and spot faces — at 8 (`InstancePoolDiagnostics.SkipGapFar`, `BDV_GPUINST_SKIPGAP_FAR`).
  Measured on the WYRDMARK board (wgpu on Metal, bench GPU median, interleaved rounds): splitting the near views at every
  empty entry saves 2–3 ms at gloam_1010 (each empty near entry ≈ 4 µs); splitting the far cascades the same way COST
  1–2.5 ms at peaks_far (more multi-draw calls there cost more than the short stretches of empty draws they save; the
  mechanism inside wgpu/Metal is not identified). `SkipGap = 1` everywhere and trim-only (`SkipGap` = a huge number: one call
  per group) are the two A/B ends.
- Gate (`tools/check_gpuinst.cs`): both orders draw the same picture; every-entry and plan-gated draws draw the same picture;
  a frame issues fewer indirect draws than entries; gap 1 and trim-only draw the default picture; trim-only issues no more
  calls and no fewer draws than the default.

## Limits and notes

- Found while testing, not in this package: on WebGPU, `Texture.SetLayer` on a big array (WYRDMARK's 982 × 64² swatch
  array) issues one `queue.writeTexture` per layer.
  - wgpu stages each write separately until the next submit, so the process footprint climbs 1–2.5 GB while those layers
    load (measured), then falls back.
  - The fix belongs to the RHI texture path: route texture uploads through the upload arena (one staging write +
    `CopyBufferToTexture` per layer), or submit every N writes.
  - [wyrdmark-assets] Fixed (docs/native/assets.md §4): the spike was the sRGB array's mip chain (one render pass per layer
    and level), not the writes; sRGB arrays now get compute mips and texture staging is chunked + bounded. Peak 4.8 → 0.3 GB.
- The crossfade dither discards at the END of the fragment stage, after every texture fetch.
  - A discard before the fetches leaves the 2×2 quad's derivatives undefined on Apple's GL. The outgoing level then sampled
    a blurrier mip, and its alpha holes filled in: GL differed from WebGPU on 0.25 % of the pixels, all in band trees.
  - Now GL draws the WebGPU picture (0.001 %).
- Opaque and cut-out materials only. Transparent prototypes are rejected; sort those as `InstancedMeshComponent`s.
- Mirrored instances (negative determinant) are drawn with the default winding.
- `MaxViews` = 64 per render: the camera, 4 cascades, 2 spots and 8 point lights × 6 faces fit.
- The geometry of a draw group must share one vertex layout. Meshes with other layouts form their own groups, automatically.
- Adding a prototype after chunks exist re-merges the groups (fine at load; avoid every frame).

## [wyrdmark-perf-render] Extra culling planes (2026-11-28)
`InstanceView.P6–P11` (inward planes; (0, 0, 0, 1) = none) join P0–P5 in the CPU planner and the GPU cull (`sees`, views now
16 vec4 in the uniform block): the sun cascades' receiver extrusion (shadows.md).

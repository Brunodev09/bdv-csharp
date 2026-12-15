# Native shadows: cascaded sun, point-light cubes, every caster, soft filters

Shadows of the native 3D stack (`MeshRenderer`, `SurfaceGlsl`): a cascaded sun, shadowed point lights in one cube-map
array, shadowed spots, and depth passes that run every caster's own vertex code. three.js r186 (MALLEUS's `SunLight` +
`PointLight.castShadow`) was the quality bar; the design is the engine's own: depth texture ARRAYS (no atlas), compute
culling per cascade on WebGPU, gather-based filters with receiver-plane depth bias, texel-relative biases, staggered
cascades. Gate: `dotnet run tools/check_shadows.cs` (both backends). Code: `Graphics/CascadedShadowMap.cs`,
`Graphics/PointShadowMaps.cs`, `Core/MeshRenderer.Shadows.cs`, `Core/SurfaceGlsl.Shadows.cs`.

## Cascaded sun shadows

```csharp
var sh = w.Environment.Shadows;
sh.Cascades = 2;                 // 0 (default) = the single box around the camera target (unchanged); 1–4 = view cascades
sh.MaxDistance = 100f;           // shadows reach this far along the view (three: sun.shadow.camera.far)
sh.Resolution = 2048;            // per cascade (each one is a layer of a Depth32F texture array)
sh.SplitLambda = 0.75f;          // 0 uniform … 1 logarithmic (three's SunLight: 0.5)
sh.CascadeBlend = 0.12f;         // outer fraction of a cascade that cross-fades into the next
sh.FadeOut = 0.1f;               // fraction of MaxDistance over which shadows fade at the far end
sh.DepthBiasTexels = 1f;         // receiver offset toward the sun, in texels OF THE CASCADE READ (same relative bias everywhere)
sh.NormalBiasTexels = 0.75f;     // normal offset, in texels of that cascade
sh.SoftnessTexels = 2f;          // PCF radius in texels (8 Vogel taps of bilinear compares)
sh.Filter = ShadowFilter.Pcss;   // or ShadowFilter.Three (PCF): contact-hardening soft shadows
sh.LightAngle = 0.53f;           // PCSS: the sun's angular diameter (degrees)
sh.MaxSoftnessTexels = 24f;      // PCSS: widest penumbra (caps the cost)
sh.CasterReach = 0f;             // how far toward the sun casters outside a cascade still count (0 = MaxDistance)
sh.FarCascadeInterval = 1;       // 2–4: cascades after the first re-render every N frames (round-robin)
sh.Strength = 1f;                // as before
```

- **Fitting.** The practical split scheme; each slice is enclosed by its *minimal* bounding sphere (on the view axis,
  equidistant from the near and far corner rings; tighter than the 8-corner centroid), whose radius depends only on the
  camera's field of view, aspect and split distances. The sphere is snapped to whole texels in the light's own basis
  (a function of the sun direction only), so turning or moving the camera moves the cascade by whole texels: static
  shadow edges never crawl. Measured by the gate: a fixed ground point keeps its texel fraction to 0.0002 texel over a
  turning, sliding camera (unsnapped: 0.49), and on a reprojected ground the edge visibility change between camera steps
  is 0.020 snapped vs 0.189 unsnapped.
- **Depth.** Each cascade's box reaches `CasterReach` toward the sun (tall casters outside the view still cast);
  `Depth32F` keeps that long range precise.
- **Selection by containment.** A fragment reads the finest cascade whose box holds it (inset by the filter's reach) and
  cross-fades into the next over the box's outer `CascadeBlend`. The shader uses the matrix each cascade was *rendered*
  with, so a staggered cascade is exact for what it covers; it is re-rendered early when the camera moves its sphere
  past an 8 % slack kept around it.
- **Culling per cascade.** CPU lanes test every caster against each cascade's box. On WebGPU the GPU scene's compute
  cull sorts every plain opaque object into the cascades whose box holds it (outputs 1–4, one indirect draw per bucket
  and cascade): no CPU work per object.
- **Biases in texels.** Every cascade gets the same *relative* depth and normal offset (three's world-unit `normalBias`
  is too small in its far cascade and too large in its near one). The PCF compare is against the **receiver plane**
  (the depth gradient of the surface in the cascade's clip space, per gathered texel), so wide kernels on slopes have no
  acne without a large constant bias (no peter-panning).

## Point-light shadows

```csharp
var lamp = w.AddPointLight(pos, new Color(255, 170, 90), 6f, 9f, LightFalloff.Physical);
var lc = lamp.Object.GetComponent<LightComponent>()!;
lc.CastShadows = true;           // point lights now cast (spots did before)
lc.ShadowNear = 0.15f;           // far = Range
lc.ShadowRadius = 1f;            // PCF radius in cube-face texels
lc.SourceRadius = 0.04f;         // emitter size (PCSS penumbra): candle 0.01, torch 0.05, lantern 0.08
lc.ShadowStrength = 1f;
var ps = w.Environment.Shadows.Point;
ps.MaxLights = 4;                // shadowed point lights per frame (≤ 8), the most relevant in light selection order
ps.Resolution = 512;             // cube face edge, shared
ps.Filter = ShadowFilter.Pcss;   // or Three (PCF)
ps.DepthBiasTexels = 1f; ps.NormalBiasTexels = 0.75f; ps.MaxSoftnessTexels = 16f;
```

- **One cube-map array** (`Depth32F`, 6 layers per light) for every shadowed point light, one `samplerCubeArray` in the
  shaders (unit 31). WebGPU: `texture_cube_array`; GL 4.1: `GL_TEXTURE_CUBE_MAP_ARRAY` (core since 4.0) with
  `GL_TEXTURE_CUBE_MAP_SEAMLESS`. No atlas: the hardware picks the face and, across an edge, the neighbouring face's
  texels — the gather footprint is seamless, so the filter has **no seams** between faces.
- **Six 90° depth passes per light**, each culled against its own frustum, after one range test per light (the candidates
  are gathered once per light, then tested per face; GPU-scene objects through their stored world bounds).
- **Filter.** Each tap gathers the 2×2 footprint and compares it with the receiver *plane* seen along that tap's
  direction (the plane through the receiver, intersected with the tap ray, measured along the tap's face axis): no
  slope acne, no wedge-shaped seams at the face boundaries on the floor. Biases scale with the face texel at the
  receiver's distance.
- **Budget.** Memory = 6 × Resolution² × 4 bytes per light (512²: 6 MB). Cost = up to 6 depth passes per light.
- **Dark lights** ([wyrdmark-bgpu]): a shadowed point or spot light whose `Intensity` ≤ 0 (or black `Color`) keeps its
  shadow slot — the frame's program variant (`BDV_POINT_SHADOWS`), so a game can park a shadow light while it is dark and
  light it later without a compile hitch (three: `castShadow` stays on, `shadow.autoUpdate = false`) — but renders none of
  its passes: it lights nothing, so its map is never read. WYRDMARK's parked fire-shadow light drew all six faces every
  frame before (≈ 2.2 ms of 'shadow: point lights' + 0.8 ms gap at hearth_noon). Gate: `check_shadows -- --only dark`
  (0 faces for the dark light, the frame equal to the room without it). `BDV_SHADOW_DARK_PASSES=1` renders them (A/B).

## Filters

| `Filter` | Sun (cascades) | Point lights | Single box (`Cascades = 0`) |
|---|---|---|---|
| `Legacy` | as `Three` | — | the engine's original 3×3 |
| `Three` (PCF) | 8 Vogel taps (IGN-rotated) of bilinear compares, radius `SoftnessTexels` | 8 taps, radius `ShadowRadius` | three r186 PCFShadowMap |
| `Pcss` | blocker search (8 gathers = 32 depths over `MaxSoftnessTexels`), then 12 taps whose radius follows (receiver − blocker) × the sun's angle | the same with `SourceRadius` × (receiver − blocker) / blocker | as `Three` |

Every tap is one `textureGather` (raw depths) compared in the shader and bilinearly weighted — the result of a
hardware PCF lookup, but the same fetches serve PCSS's blocker search, and one sampler serves both (WebGPU binds a
`Depth32F` texture once, as unfilterable float). Fully lit / fully occluded search regions exit early.

## Every caster in every depth pass

The cascade, point-face and spot passes use the same lanes as the sun's box: static and flagged meshes, the GPU scene,
skinned meshes (posed palettes), `InstancedMeshComponent`s, and each material's shadow program — a `SurfaceHook`'s
`Vertex` / `WorldVertex` (wind sway), a custom shader's vertex stage, the hook's cutting `Fragment` code. Holes found
and filled:

- **Cutouts in the built-in depth programs** ignored the material's uv scale / offset, its colour alpha and its alpha
  map: a tiled or alpha-mapped cutout cast the wrong holes. They now cut exactly what the colour pass shows.
- **`InstancedMeshComponent` ignored `shadowSide`** (it only knew double-sided): Back-side and explicit `ShadowSide`
  materials cast the wrong faces from instanced components.
- three.js parity of the old names: `customDepthMaterial` / `customDistanceMaterial` = nothing to do (the material's
  hook already runs in every depth pass; `Material.ShadowUsesShader = false` casts the plain mesh).

## Shaders

`lightVisibility(i, p, N, L)` (hooks may call it) now also shadows point lights; `cascadeVisibility(p, N, L)` and
`pointShadowVisibility(i, p)` are available to `SurfaceHook.FragmentHelpers`. New frame uniforms (all `u_shadow*`, frame
frequency on WebGPU): `u_shadowCsmCount / VP[4] / Info[4] / Params / Fade / ViewDir / Res`, `u_shadowCascades` (unit 13),
`u_shadowPointCount / A[8] / B[8] / C[8] / Params / Res`, `u_shadowPointMap` (unit 31).

**[integration] Frame variants.** A surface program declares and runs only the shadows its frame has (docs/native/materials.md
§11, `SurfaceFrame`): the sun as none / the box (`u_shadowMap`, unit 2) / the cascades, 0–2 shadowed spots, point shadows on /
off. A frame without a feature compiles no code for it (the helpers above return 1), so its pictures are the pre-merge ones
bit for bit (measured: every `shadow_gate` scene and `spotshadow_test`, before / after the integration, GL and WebGPU, max
channel difference 0). The units moved off the physical model's map units 16 / 17, which they collided with after the merge.

**[integration] Spot shadows: one depth array** (`SpotShadowMaps`, unit 12, `u_shadowSpots` + `u_shadowSpotRes`): a layer
per shadowed spot, each rendering into its own `ShadowResolution`'s corner (the array is as large as the largest), the
separate maps' depth format and WebGPU border ring — identical pictures, one sampler instead of two. The sun box stays a
2D map: a variant declares the box or the cascades, never both, so making it a 1-layer cascade array would save nothing.

## Statistics

`ShadowStats.CpuMs` (main-thread ms of the frame's shadow passes), `GpuMs` (with `ShadowStats.GpuTiming = true` or
`BDV_SHADOW_GPUTIME=1`), `MapBytes`, `CascadesRendered`, `PointFaces`, `Cascades` + `CascadeViewProj[]` + `CascadeTexel[]`.

## Porting MALLEUS's three.js shadows

| three.js r186 | native |
|---|---|
| `new SunLight()` + `castShadow`, 2 cascades | `Shadows.Cascades = 2` (up to 4) |
| `sun.shadow.camera.far` | `Shadows.MaxDistance` |
| `sun.shadow.mapSize` (per cascade) | `Shadows.Resolution` |
| `sun.shadow.radius` r (PCFShadowMap) | `Shadows.SoftnessTexels` ≈ 0.7 r (three's sun kernel is r × r/2 texels: its radius is in units of the 2-wide atlas) |
| `sun.shadow.bias / normalBias` | `DepthBiasTexels` / `NormalBiasTexels` (defaults work for any resolution and distance) |
| `pointLight.castShadow` | `LightComponent.CastShadows` on the point light |
| `pointLight.shadow.mapSize` | `Shadows.Point.Resolution` |
| `pointLight.shadow.camera.near` / `distance` | `ShadowNear` / `Range` |
| `pointLight.shadow.radius` r | `ShadowRadius` = r / 2 (three offsets cube taps by r / mapSize: half a face texel per unit) |
| `customDepthMaterial` / `customDistanceMaterial` with the same `onBeforeCompile` | nothing: the material's `SurfaceHook` runs in every depth pass |
| `renderer.shadowMap.needsUpdate` every other frame | `Shadows.FarCascadeInterval = 2` (cascade 0 stays per frame) |
| — | `Filter = ShadowFilter.Pcss`, `LightAngle`, `SourceRadius`: soft candle / torch shadows three cannot do |

## Measured

Machine: Apple M4, macOS, shared with five other agents (timings are noisy: ranges over 3 runs each; outliers dropped).
Scene: the perf scene of `sketches/shadow_gate.cs` / `pages/shadows.js?perf=1` — 4 000 boxes, 3 000 swaying instanced
leaf cards (hooked, alpha-cut), 12 skinned tubes, a 400 m ground; 1280×720, dpr 1. Both engines: 2 sun cascades of
2048² and 2 shadowed point lights of 512² (MALLEUS's 'high' quality). Native: `--bench 240` (uncapped frame interval,
up to 2 frames in flight), `ShadowStats` for the shadow passes. Chrome (headless, ANGLE on Metal) / three r186: `bench_shadows.mjs`
(every frame waits for the GPU with a 1-pixel readPixels; the shadow pass timed alone between two such waits).

| | three.js r186 in Chrome | native WebGPU | native GL |
|---|---|---|---|
| frame, shadows on | 16.1 – 18.9 ms | 4.4 – 5.2 ms | 4.9 – 5.8 ms |
| frame, shadows off | 6.3 – 7.5 ms | 1.2 – 1.4 ms | 1.3 – 1.6 ms |
| **what shadows cost per frame** (on − off) | **9.8 – 11.4 ms** | **3.2 – 3.8 ms** | 3.6 – 4.2 ms |
| shadow passes, main-thread CPU | 5.8 – 9.8 ms | **0.47 – 0.68 ms** | 1.7 – 2.3 ms |
| shadow passes, GPU | 5.6 – 9.6 ms (incl. CPU, synchronised) | 2.7 – 3.9 ms (timer queries) | 1.0 – 1.2 ms (timer queries) |
| shadow-map memory | 88 MiB (each depth map has an unused RGBA8 colour twin) | **44 MiB** (depth only) | 44 MiB |
| draw calls (whole frame) | 1 748 | 108 | 108 |
| managed allocation / frame | — | 22 KB (RHI per render pass; 2 KB without shadows) | 0.9 KB (= without shadows) |

Per cascade, without point lights (4 000 boxes + 3 000 cards + 12 skinned casters): WebGPU **0.05 ms CPU** (the GPU
scene's compute cull sorts the boxes into the cascades; 2 cascades: 0.10 ms, 4: 0.24 – 0.34 ms) and 0.12 – 0.26 ms GPU;
GL 0.4 – 0.7 ms CPU (every caster culled and its instances uploaded per cascade). `FarCascadeInterval = 2` with 4
cascades: 15 views a frame instead of 16, GPU 2.5 – 3.0 ms instead of 3.8 – 4.9 (timed runs). PCSS (sun + points) costs
+0.5 – 0.8 ms GPU over PCF on WebGPU in this scene (within the noise on GL).

The shadow code allocates nothing per frame (GL: 0.9 KB a frame with or without shadows, the engine's baseline). On
WebGPU each render pass the RHI opens allocates ~1–1.5 KB (pass descriptor, label string, attachment arrays inside
`RhiGl.EnsurePass` / the wgpu wrapper): the 14 shadow passes of this scene add ~20 KB a frame there.

## Gate

`dotnet run tools/check_shadows.cs` (`BDV_GATE_BACKEND=webgpu` for WebGPU; `-- --quick` skips the pixel stability
sweep, `-- --stability` runs only it). The scenes are `sketches/shadow_gate.cs`; the three.js pages
`tools/baselines/three/pages/shadows.js` (references: `node tools/baselines/three/ref.mjs "shadows?scene=csm&shadow=1"`
…; `--light N` / `&light=N` isolate one light). The Chrome perf numbers: `node tools/baselines/three/bench_shadows.mjs`.
Comparison images: `bdv-architect/malleus/shots/native/shadows/compare_*.png` (three | engine | visibility difference).

| check | GL | WebGPU |
|---|---|---|
| csm vs three.js: IoU of shadowed px / mean \|Δv\| / acne / missing | 0.917 / 0.001 / 0 % / 0 % | same |
| point A (warm, low) | 0.974 / 0.001 / 0 % / 0 % | same |
| point B (cold, high) | 0.967 / 0.001 / 0.02 % / 0 % | same |
| skinned: sun / point | 0.933 / 0.971, \|Δv\| ≤ 0.001 | same |
| foliage: distance to a 4 × 4096² truth render (engine / three) | 0.036 / 0.054 | same |
| GL == WebGPU (4 scenes) | 0.000 % px > 12 | 0.000 % |
| texel-grid drift of a fixed point while the camera turns + slides (snapped / unsnapped) | 0.0002 / 0.49 texel | same |
| shadow-edge change between camera steps, reprojected ground (snapped / unsnapped) | 0.020 / 0.189 | 0.020 / 0.190 |

## Instanced shadow ranges [malleus-flora]

`InstancedMeshComponent.ShadowCount` (null = `Count`) gives the shadow passes their own instance range: they draw
`[0, ShadowCount)`, the colour passes `[0, Count)` — what three.js games do by swapping `InstancedMesh.count` in
`onBeforeShadow`. `ShadowCount = 0` keeps a component out of the shadow maps although its material casts (one pool of
several sharing a material); `Count = 0, ShadowCount = n` is a shadow-only caster (MALLEUS trees: LOD1 geometry casts
for the LOD0 trees near the player). Order the instances so both ranges are prefixes. The upload covers the larger
range; components with a `ShadowCount` are never merged by the auto-batcher. Gate: `dotnet run tools/check_shadowcount.cs`
(default / zero / shadow-only / prefix / two components sharing mesh + material).

## Per-cascade casters [malleus-fixes]

Two `InstancedMeshComponent` properties let a caster cost less in the far sun cascades, whose texels are coarse and which
are read only beyond the near cascade's split (MALLEUS's full flora shadows: thousands of plants within 30 m):

```csharp
pool.ShadowMesh = lod1Mesh;            // shadow LOD: drawn instead of Mesh into the cascades from ShadowMeshFromCascade (1) on
pool.ShadowMeshFromCascade = 1;        // the near cascade keeps the full shape; point / spot shadows always draw Mesh
pool.FarCascadeShadowCount = k;        // the far cascades draw [0, k) of the shadow range — the casters whose shadows can
                                       // fall beyond the near cascade's split, ordered first (cascade 0 draws them all)
var split = ShadowStats.CascadeSplits[1];   // the view distance cascade 0 ends at (Splits[0] = near, [Cascades] = the end)
```

Same instance streams and per-instance attributes (the shadow mesh is bound to the component's buffers for its draw).
Gate: `dotnet run tools/check_shadowcount.cs` (modes `cdefault` / `cfar` / `cfar0` / `clod` of `sketches/shadowcount_gate.cs`:
two cascades, near and far pillars; FarCascadeShadowCount 0 drops the far pillars' shadows only, the shadow mesh thins them).

## Known gaps

- **Point faces on WebGPU** cost more GPU time than on GL in the timed runs (~0.1 ms per face, mostly per render
  pass); a face with no casters is still cleared. Six faces per light are six render passes (WebGPU has no layered
  rendering); skipping empty faces and caching static lights' cubes would cut it.
- **`InstancedMeshComponent` casters are culled as a whole** per cascade / face, not per instance (3 000 leaf cards are
  drawn into every view their bounds touch). A game that knows its instances orders them for the far cascades
  (`FarCascadeShadowCount`, above); GPU per-instance culling (compute + indirect, as the GPU scene does for `MeshComponent`s)
  is the general next step.
- ~~**Static-caster caching for cascades**~~ [malleus-perf2]: done — `ShadowSettings.StaticCasterCache` (on by default):
  a cascade rendered again with the same matrix copies its unchanged plain-depth casters from a cache layer and draws only
  the others (docs/native/perf.md §9).
- **Spot lights** keep three's PCF (no PCSS); their maps are the layers of one depth array (unit 12).
- **Alpha-hash cutouts**: `Material` has no alpha-hash mode yet (three's shadow pass ignores it too); when it gets
  one, `DepthShader.Frag` needs the same hashed test.
- **A custom shader's fragment `discard`** (`Materials.Shader`) does not run in the depth pass (its vertex stage does);
  surface hooks do run their cutting fragment code.
- **GL CPU path**: each cascade / face recomputes casters' world bounds and re-uploads instance matrices.

## [wyrdmark-perf-render] Cascade filter taps, dim-sun freeze, receiver culling (2026-11-28)
- `ShadowSettings.CascadeTaps = 5` (with `ShadowFilter.Three`): three.js r186 `PCFShadowMap` exactly — 5 Vogel taps rotated by
  interleaved-gradient noise, each a 2×2 bilinear compare (default 8). A frame-key bit (`SurfaceFrame.Csm5Bit`) rewrites only
  the opted-in programs' source: every other program (MALLEUS) stays byte-identical. With `CascadeBlend = 0` it is three's CSM
  addon (`fade = false`) — WYRDMARK's TS renderer.
- `ShadowSettings.RefreshMinSun`: the cascades re-render only while the sun is brighter (largest channel of colour × intensity);
  below, they keep their maps and matrices and the programs keep their shadow variant (three: `shadow.autoUpdate`).
  `BDV_SHADOW_REFRESH_MIN` overrides it (checks).
- Receiver culling: pool casters whose shadow cannot reach a visible receiver skip the cascades rendered every frame
  (perfrender.md). `BDV_SHADOW_RECV_CULL=0` turns it off.

## Point-light cubes on three's `shadow.autoUpdate` ([wyrdmark-perf-render] round 2)
`LightComponent.ShadowAutoUpdate = false` + `ShadowNeedsUpdate` (three's `shadow.autoUpdate` / `needsUpdate`): the cube renders
only on frames with `ShadowNeedsUpdate` (cleared after), otherwise its slot keeps the cube this light rendered there last —
with the position / near / far it was rendered from (three keeps `shadow.matrix` with its map). A new owner in the slot or a
reallocated cube array (`PointShadowMaps.Generation`) renders anyway; a dark light renders nothing as before. WYRDMARK drives it
as TS lights.ts (every other frame, at once on a new source). A/B: bench toggle `pointcadence`; counter `keptPointCubes`.
Gate: tools/check_perfrender.cs (routes).

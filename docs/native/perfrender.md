# The WYRDMARK world board, cheaper at the same picture (`[wyrdmark-perf-render]`, P3, 2026-11-28)

What the world frame (the 5-spot board: `Wyrdmark --view board --spot …`, 1600 × 900, WebGPU on Apple M4) spent its GPU time on,
what was cut, how each cut keeps the picture, and the switches that bring each back. Gate: `tools/check_perfrender.cs`
(in-frame proofs on the real board). See also gputimeline.md (how the frame was measured) and the per-feature docs linked below.

## Where the frame went (hearth_noon, 8.45 ms before)

| | ms | how it was found |
|---|---|---|
| world colour pass | 4.9 | ground material 1.8 (a constant albedo instead: 3.1), MSAA 4× 1.3 (`--fx msaa=0`), grass 0.9, terrain CSM receive 0.5, sky dome 0.3, fog apply 0.2 |
| the ground's 24-slot marks loop (no live mark) | 0.44 | in-process A/B (`BDV_BENCH_TOGGLE=groundmarks`) |
| froxel fog compute (on the critical path between the shadow passes and the colour pass) | 0.54 | Metal timeline |
| post: DOF 0.6, AO 0.6, bloom 0.35, final 0.3 | | `--look-off` ablations |
| gloam: sun cascade 0 (tree casters) 1.4 | | `WM_EXP_SHRES` (res 1024: −0.6), camera-frustum cull upper bound −0.9 |
| coast: the water 2.2 (SSR 0.5, ripples 0.3, refraction 0.16 …), the ground 2.3 | | `BDV_OCEAN_AB`, ground ablation |

Dead code is a cost of its own here: removing ground biomes / features that the frame never reaches (they sit behind
per-pixel guards that are false everywhere) saved 0.2–0.5 ms, while guarding them with uniforms saved nothing — the
programs' register footprint is sized for every path they contain, and occupancy with it. That is what the variant
machinery below exploits.

## The cuts (each in-process A/B'd; exactness proven in-frame, `tools/check_perfrender.cs`)

| cut | where | exact? | switch back | saved (in-process A/B, ms) |
|---|---|---|---|---|
| ground marks loop bounded by the live slots (`uMarkN`) | Wyrdmark Ground/GroundShader + GroundView | yes (dead slots only `continue`d) | bench toggle `groundmarks` | −0.44 noon |
| sun cascades: three r186 `PCFShadowMap` (5 Vogel taps) + no cross-fade | engine `ShadowSettings.CascadeTaps` (SurfaceFrame `Csm5Bit`), Wyrdmark WmLook | no — TS's filter (CSM addon `fade = false`): shadow edges, ≤ 3 % px, ≤ 24/255 | `WYRDMARK_CSM=engine`, toggle `csm` | −0.13 noon |
| DOF: no near tiles / near layer without a near blur | engine DepthOfField | yes (every tile max was 0, the near layer's coverage 0) | `BDV_DOF_TILES=1`, `doftiles` | −0.06 |
| froxel fog before the shadow passes | engine RenderPipeline (`BeforeShadows`), VolumetricFog (`CanRunEarly`, `AfterShadows`) | yes (the inject reads no cascade when the sun march owns the sun term) | `BDV_VOLFOG_LATE=1`, `foglate` | −0.34 noon / −0.44 gloam |
| post depth re-grab skipped when nothing wrote depth since the opaque grab | engine RenderPipeline + `GpuTexture.DepthWrites` (RhiGl) | yes (same bytes) | `BDV_REGRAB=1`, `regrab` | −0.15 noon |
| SAO in its own kernel (no GTAO code beside it) | engine Gtao | yes | `BDV_AO_SHARED_KERNEL=1`, `aokernel` | −0.10 |
| sun-cascade receiver culling of pool casters | engine MeshRenderer.GpuInst + InstanceView P6–P11 + the GPU cull | yes (only casters whose shadow cannot reach a visible receiver's lookup) | `BDV_SHADOW_RECV_CULL=0`, `recvcull` | −0.43 gloam |
| ground shader variants per tile group | engine TerrainComponent (split draw), Material.PrepareSurfaceHook / CreateTwin; Wyrdmark GroundShader / GroundView | yes | `WYRDMARK_GROUND_VARIANTS=0`, `groundfull` | −0.40 coast (noon: ≈ −0.8, by difference — base → new −2.0 ms minus the other noon cuts' −1.2) |
| water shader variants | engine OceanShader / OceanComponent | yes (≤ 2/255 rounding on 0.04 % px) | `BDV_OCEAN_VARIANTS=0`, `oceanfull` | −0.15 coast |
| upload belt: mapped staging chunks instead of a queue.writeBuffer per submit (lead item 2) | engine Rhi `GpuUploadChunk` (WgpuDevice), RhiGl.Buffers / Async / UniformRing | yes (same copies, same order; in-frame `belt`) | `BDV_WEBGPU_BELT=0`, `belt` | main thread −0.14 board / −0.08 spawn; frame −0.07 / −0.18 |
| sun cascades frozen while the sun is dim (lead item) | engine `ShadowSettings.RefreshMinSun`, Wyrdmark WmLook 0.02 | TS-exact (`shadow.autoUpdate = lightIntensity > 0.02`) | `BDV_SHADOW_REFRESH_MIN` | dungeons / night: the cascades' depth passes (perf-bench: 0.84 ms GPU in the dungeon) |

Toggles: `BDV_BENCH_TOGGLE=<name>:K` (in-process A/B, `Engine.RegisterBenchToggle`) and `BDV_AB=<name>` (in-frame proof,
`RenderAB.Register`).

### Froxel fog before the shadow passes
With `VolumetricFogSettings.SunMarch` and a `VolumetricSunEffect` in the chain the froxels carry no sun term (sun colour 0 in
the inject), so the inject never samples the cascades. `FramePipeline.BeforeShadows` (a new `MeshRenderer.BeforeShadows`
hook, right before the depth passes) then runs the inject + integrate with a stand-in cascade texture — no dependency on
this frame's depth passes — and a tile GPU runs the compute alongside them instead of between them and the colour pass.
After the shadow passes `AfterShadows` fills the march's own copy of the parameters with this frame's cascades.

### Receiver culling of sun casters
A caster entirely outside a camera-frustum plane that the light travels away from throws its shadow further outside: it
can never darken a visible pixel. For the cascades rendered every frame (cascade 0; all of them at `FarCascadeInterval` 1)
the GPU pool cull gets those planes (the far plane at the shadows' reach), each pushed out by (filter radius + normal
offset + 3) texels of the cascade, as extra planes P6–P11 of the view (`InstanceView`, WGSL `sees`). Off with planar
reflections, camera passes with their own camera or the static caster cache (they read the map from elsewhere / later).
Staggered far cascades keep every caster: they are reused next frame under another frustum.

### Shader variants without a main-thread compile
`Material.PrepareSurfaceHook(next)`: every program the material has drawn with so far (colour programs per lane and frame
variant, shadow programs, GPU-instance twins) is made for `next` on a worker thread with the same pipeline states
(`Shader.PrepareInBackground` → `PipelinePrecache.Prepare`: the program and its pipelines are parked and taken at first
use) — it returns true once switching compiles nothing on the main thread. `Material.CreateTwin` gives a second draw of the
same surface its own program while sharing the uniform block.

Ground (WYRDMARK): `GroundShader.Build(layers, mask)` keeps the TS text and leaves out (`#if WM_G_*`) biomes 0–8, lava,
altitude snow, paint (earthworks, paths, tilled, paving, furrows), marks, rain, snow cover and the debug view. The terrain
keeps per-tile mask maxima and heights (`TerrainStats.DrawnMaskMax`, `Tile.MaskMax`, computed on the generation workers);
`TerrainComponent.SetVariant(hook, features)` draws the tiles whose features (with the tile they morph to) lie inside the
variant's with the variant's program in a second camera draw (the far coarse tiles span many biomes and keep the full
shader). The variant = the features of the levels 0–2 tiles, stable for 0.75 s; a frame that needs a block a variant left
out (rain starting, a mark, paint) draws the full shader for every tile at once.

Water: `#if OC_*` around the view from below, the roughness variance loop / the glitter, whitecaps, wind streaks, rain
rings, capillary detail and the region looks' boil / scum / ice; the variant follows the uniforms that gate them.

### Dim sun: cascades frozen (lead item, TS-faithful)
`ShadowSettings.RefreshMinSun` (WYRDMARK 0.02): while the largest channel of the sun's colour × intensity is at or below it, the
cascades keep their last maps and matrices — no depth pass, no pool cull for them — and every program keeps its shadow
variant (TS keeps `castShadow`: no recompile when the light dims). WYRDMARK used to switch `Shadows.Enabled` off at night
(a program variant change); it now keeps them enabled and frozen, as TS.

### Upload belt: no queue.writeBuffer per submit (lead item 2)
`queue.writeBuffer` stages its bytes in a buffer wgpu creates for that one call (a new MTLBuffer on Metal, freed once the
submission is done) and adds a pending-writes command buffer in front of the submission. RhiGl's upload arena made one such
write per submit for its job, the uniform ring one more, the multi-draw args a third. Now (`RhiGl.Buffers.cs`, upload belt)
the job's bytes — the ring's and the args' are arena uploads too — are copied into a recycled `GpuUploadChunk` (new RHI type:
a `MapWrite | CopySrc` buffer created mapped, `WgpuDevice.CreateUploadChunk`): sealed (unmapped) before the submit, `mapAsync`
right after it (wgpu completes it once that submission is done; a flag set by the callback), reused when mapped. Same copies,
same command buffer ahead of the encoder's: the same order as the queue write. Chunks 64 KB–8 MB (best fit; an oversized
loading-burst chunk is left to go idle while a right-sized one fits), ≤ 32 MB held, a chunk idle for 600 jobs is freed;
a bigger job or a belt full of chunks in flight takes the old staging write (`uploadBelt.fallbacks` in the bench line).
GL: no chunks (unchanged). `BDV_WEBGPU_BELT=0` / bench toggle `belt` / RenderAB `belt` (in-frame: the same pixels).

| in-process A/B (`BDV_BENCH_TOGGLE=belt:30`, quiet GPU) | queue writes / frame | main thread (update + render) | frame interval | GPU frame |
|---|---|---|---|---|
| board hearth_noon (3 submits / frame) | 6 → 0 | 0.807 → 0.664 ms | 7.353 → 7.286 ms | 7.351 → 7.264 ms |
| game `--quick hearth` spawn, noon (6 submits / frame, HUD) | 12.1 → 2.3 (the rest: texture writes) | 3.623 → 3.539 ms | 13.161 → 12.984 ms | 13.082 → 12.984 ms |

Fewer submits ("batch the submits"): bench toggle `fewsplits` (`BDV_WEBGPU_SPLIT_COST`, the async split only every 24 passes)
on the spawn route: 6 → 3 submits / frame, frame interval 13.166 → 13.175 ms, GPU frame 13.122 → 13.288 ms, main thread
3.256 → 3.312 ms — the split stretches let the GPU start earlier and cost nothing measurable: the default stays.

## Measured (2026-11-28, quiet GPU, 1600 × 900, one game slot per spot: in-process toggle · Chrome · base build · new build · Chrome)
Frame interval medians (ms). "toggle" = one run with every cut flipped in process (`BDV_BENCH_TOGGLE=doftiles+foglate+regrab+
aokernel+recvcull+oceanfull+groundmarks+groundfull+csm:K`); "base / new" = the `_base-p3` build and this one, back to back;
Chrome = `scripts/port/board.mjs` syncFull, two runs around them. Rounds r3 (K = 30) and r4 (K = 120: some flipped state takes
longer than 30 frames to settle — with K = 30 the toggled "after" ran 0.2–1 ms slower than the new build; with K = 120 within
0.1–0.3 ms).

| spot | base build | **new build** (p95) | toggle before → after | Chrome | new ÷ Chrome | 0.75× target |
|---|---|---|---|---|---|---|
| hearth_noon | 9.38 / 9.70 | **7.33 / 7.38** (7.79) | 8.64 → 7.53 (r4) | 10.34 / 10.33 | **0.71×** | met |
| hearth_dusk | 8.47 | **7.31** (7.70) | 8.62 → 7.57 (r3) | 10.38 | **0.70×** | met |
| gloam_1010 | 10.50 | **9.16** (10.14) | 10.70 → 9.26 (r4) | 11.84 | **0.77×** | misses by 0.28 |
| coast_1500 | 10.83 / 11.16 | **9.87 / 9.05** (10.53 / 9.66) | 11.05 → 9.36 (r4) | 11.56 / 11.50 | **0.79–0.85×** | misses by 0.4–1.2 |
| peaks_far | 9.01 | **6.51** (6.87) | 7.79 → 6.71 (r3) | 11.07 | **0.59×** | met |

(gloam r3 ran under load — load average 9.4, a Chrome run at 15 ms — and is left out.) Raw: scratchpad runs/r3_*, r4_*.

What still misses:
- coast: the water (2.2 ms of GPU in the transparent lane: SSR 0.5, ripples 0.3, refraction 0.16 … — TS's water, faithfully)
  and the ground (2.3 ms: TS's ground with the coast's sand / grass / rock biomes, which its variant must keep) over MSAA 4×
  (1.3 ms at noon; Chrome renders with MSAA 4× too). Coast also varies most between runs (new build 9.05–9.87).
- gloam: sun cascade 0 with the forest's tree casters (0.9 ms after receiver culling; cascade 1 0.34), the world colour 4.4 ms.

## MALLEUS (shares the engine paths)
`Malleus --quick village --bench 600`, Release, every engine-side cut flipped in process (`doftiles+foglate+regrab+aokernel+
recvcull+belt:30`), two runs: frame 13.784 → 13.739 and 14.109 → 14.066 ms, GPU frame 13.915 → 13.902 / 14.104 → 14.068, main
thread 4.525 → 4.317 / 4.667 → 4.411 ms, queue writes 6 → 2 per frame; base vs new builds back to back: 12.44 / 12.43 and
13.92 / 14.14 ms (the GPU frame moved 14.3 → 15.7 ms between the pairs). Not slower. The CSM taps (`CascadeTaps`, default 8) and the dim-sun
freeze (`RefreshMinSun`, default 0 = off) are settings WYRDMARK opts into, the ground variants are WYRDMARK's, the water
variants apply to an `OceanComponent` (MALLEUS has none); MALLEUS's programs are byte-identical (`SurfaceFrame.Csm5Bit` is
added only with 5 taps). `--selftest kernel --offscreen` passes.

## The game routes' GPU idle (lead item 2: "frame span exceeds busy time")
Spawn route (`--quick hearth`, noon, HUD on), 7 frames of Metal command buffers (`BDV_MTL_TIMELINE_DUMP`): 156 command buffers per
frame — 68 passes, 64 `(wgpu internal) Pre Pass`, 16 `Transit`, 8 `Signal` — and 1.65–1.77 ms per frame with no command buffer of the process on the GPU, **none of it
waiting for the CPU**: every command buffer after an idle stretch had been committed 21–33 ms (two frames) earlier. The idle sits
between already-queued command buffers (0.15–0.3 ms after `Pre Pass` ones): wgpu-core records each pass into its own command
buffer and puts the pass's resource transitions in a "Pre Pass" buffer in front of it, and Metal schedules every buffer on its
own. Submit batching cannot change that (it groups the same buffers: `fewsplits` 6 → 3 submits, idle and frame unchanged); the
lever is the pass count — the HUD's 46 offscreen passes (UiCompositor layers, perf-bench rank 1) are two thirds of them.
The main thread's "Submit → WaitPending" samples are the CPU waiting while it runs two frames ahead of a GPU-bound frame.
For contrast, MALLEUS's village: 28 command buffers per frame, 0.02–0.05 ms idle.

## Round 2: the game routes (2026-11-28, ws p3-render2 = main + perf-bench + perf-content)
Routes: `Dev/gamebench.sh` (perf-bench's GameBench `--gbench`, the dumped cameras). GPU-bound everywhere (GPU 8.6–13.4 ms
against 3–4 ms of main thread), so the cuts are GPU passes and memory. Each A/B: base (`_base-p3c`) and new builds alternated
in one game slot, plus the cut's in-process toggle.

### The fire's shadow cube on TS's cadence (TS lights.ts, qa-perf K4)
TS keeps one shadowed point light (the best fire within 28 m) with `shadow.autoUpdate = false` and sets `needsUpdate` on even
frames and when the source changes; three keeps the light's last cube and `shadow.matrix` in between. Natively the cube's six
faces were drawn every frame. Engine: `LightComponent.ShadowAutoUpdate` / `ShadowNeedsUpdate` (three's names; point lights):
off, a slot keeps the cube its light last rendered there (owner + cube generation checked; `PointShadowMaps.Generation`) with
the position / near / far it was rendered from — no faces, no caster gather. WYRDMARK `WmLights.Update` sets them as lights.ts
does. TS-faithful (between refreshes the shadow is one frame old, as in Chrome), not a "same frame" cut.
Switch back: bench toggle / `MeshRenderer.PointCadenceAB` (`pointcadence`), counter `keptPointCubes` in the bench line.

### No sun, no sun march (the dungeon pocket)
`VolumetricSunEffect`: with the sun colour 0 the march adds sun × integral = 0, so the march is not dispatched and the apply
returns the pixel as it is (same image; the debug view keeps the march). Toggle `sundark` (bench + RenderAB), counter
`sunMarchSkipped`.

### Render-side allocations → 0 B / frame
Found with `BDV_ALLOC_PHASES=1` (per render phase: `alloc.world`, `alloc.sh.*`, `alloc.sv.*` bench sections) and
`BDV_ALLOC_DRAWS=1` (per program: bytes inside its draws, `[alloc-draws]` lines; diagnostics only, off by default):
- every cut-out shadow program allocated in `GpuGlslProgram.Bind`: its slots that read a fallback looked the fallback up by a
  formatted string (`$"{dim}/{kind}"`) and the incompatible-slot warning built its once-key (`Name + "/" + slot`) on every check
  — 3.5–4.6 KB / frame in the hut; now a tuple key and a per-program set;
- `WmLights` sorted with `Array.Sort(…, IComparer)` (a `Comparison` per frame): a stable insertion sort (JS sort is stable);
- the sea state the ocean approaches was `new OceanSeaState` per frame (`OceanSeaState.FromSeaState(s, dir, into)`);
- the submission path: a `WgpuCommandBuffer` wrapper per Finish (now recycled after Submit) and a `SubmitJob` per async split
  (pooled).
After: the render phases measure 0.000 KB / frame (hut and raid, HUD off; the HUD's are perf-ui's).

### Command-buffer memory (perf-content's 507 MB): frames in flight 2 → 1
wgpu-native records every pass into its own Metal command buffer plus a "Pre Pass" one; Metal takes each command buffer's
storage (and its encoders' data buffers) from a pool that keeps the most ever alive (malloc census: ~1,800 command-buffer
storages and ~3,900 render-encoder data buffers live, IOAccelerator 534 MB in ~7,100 regions; stable over time — no leak,
autorelease pools around the loops changed nothing, nor did bounding passes within a frame: the largest frame records 152).
Alive at once is what sizes it: up to 542 command buffers (Metal timeline, hut, 170 per frame), i.e. the frames in flight.
EndFrame bounded 2 frames ahead; with 1 (the CPU records the next frame while the GPU runs this one — GPU-bound routes never
starve) IOAccelerator 525 → 353 MB (7,112 → 4,869 regions) and the footprint −200…−300 MB on the hut, at the same frame
interval (in-process `inflight` A/B: spawn 11.57 / 11.62, raid 13.78 / 13.84, hut 11.78 / 11.87, boss 12.48 / 12.43 ms for
1 / 2 frames). `Engine.FramesInFlight` (`BDV_FRAMES_IN_FLIGHT`, default now 1). The rest of the pool is the passes themselves:
fewer passes (perf-ui's HUD: 66 → 20 at spawn on main) shrink it in proportion.

### Round 2 measured (quiet GPU, util 0–3 %; WYRDMARK workspace = main before perf-ui: the OLD HUD is in every number)
Frame interval medians (ms), per route one game slot: base, new, base, new (+ the cut's in-process toggle). Chrome = the lead's
reference (perf-bench's board, also with the HUD).

| route | base | new | Δ | GPU base → new | in-process cut (before → after) | Chrome ref | new ÷ Chrome |
|---|---|---|---|---|---|---|---|
| spawn | 12.47 / 12.40 | 12.43 / 12.34 | −0.05 | 9.73 → 9.71 | — | 10.44 | 1.19× |
| hut | 12.50 / 12.25 | 11.81 / 11.76 | −0.59 | 10.15 → 9.57 | point cadence 12.33 → 11.90 | 10.26 | 1.15× |
| yard | 14.57 / 14.77 | 14.07 / 14.40 | −0.43 | 12.72 → 12.36 | point cadence 15.11 → 14.47 | 11.77 | 1.21× |
| boss | 13.10 / 12.82 | 12.68 / 13.28 | ±0 | 11.21 → 11.20 | — (p95 ≈ 60: the fight's own hitches) | 12.34 | 1.05× |
| sail | 14.86 / 14.67 | 14.78 / 15.94 | (route drifts 13.9–15.9 run to run) | 13.22 → 13.29 | — | 12.70 | ≈ 1.2× |
| dungeon | 10.30 / 10.35 | 9.98 / 10.13 | −0.27 | 7.96 → 7.63 | sun-dark skip 10.55 → 10.33 | 5.61 | 1.79× |
| raid | 14.60 / 14.98 | 14.49 / 14.45 | −0.32 | 12.58 → 12.25 | point cadence 14.74 → 14.48 | 12.71 | 1.14× |

Frames in flight 1 vs 2 in process (same run): spawn 11.57 / 11.62, raid 13.78 / 13.84, hut 11.78 / 11.87, boss 12.55 / 12.59,
yard 14.14 / 14.17, dungeon 9.94 / 9.97, sail 13.92 / 13.90 and 15.26 / 15.23 ms — no cost anywhere.

Memory (footprint tool 8 s after ready, base / new alternated):

| route | IOAccelerator (graphics) | footprint | footprint at the bench end (7 routes) |
|---|---|---|---|
| hut | 550 / 551 → 361 / 362 MB (7,349 → 4,833 regions) | 2,028 / 2,020 → 1,809 / 1,816 MB | hut 2,180 → 1,946 · yard 1,920 → 1,845 · raid 2,125 → 1,892 |
| spawn | 472 → 314 MB | 1,858 → 1,679 MB | dungeon 2,092 → 1,954 · spawn 1,850 → 1,703 · boss 1,933 → 1,695 · sail 1,920 → 1,689 |

### MALLEUS, round 2 (village `--bench 600`, Release)
In process, the round-2 engine cuts together (`inflight+pointcadence+sundark:30`): frame 13.75 → 13.42 ms, GPU frame equal
(13.82 / 13.86). Base / new alternated, two slots: 12.22 / 13.30 / 13.85 / 13.90 and 13.73 / 13.69 / 14.72 / 14.92 ms — the
village's frame drifts 12–15 ms between runs (GPU 13.8 → 17.0), the pairs agree within ±0.2. Memory: IOAccelerator at 24 s
117–120 → 90–101 MB (28 command buffers per frame: little to save), footprints within the runs' ±170 MB spread.
`--selftest kernel --offscreen` passes. Not slower.

### Gates (round 2)
`tools/check_perfrender.cs` gained: the board proofs on the bare world (`--no-locations`: since perf-bench the board builds the
locations, whose props animate between the renders A, A again and B — the base fails the old check the same way), the
sun-march skip proven on the board (`BDV_VOLFOG_SUN_SCALE=0` makes the spot sunless; against the temporal fog's A-A floor), and
the game routes: the hut keeps its cube on TS's off-frames, the dungeon skips the march.

## Not done
- Texture uploads (HUD canvases: 2.3 queue writes / frame on the spawn route) still go through `queue.writeTexture`; the belt
  could carry them too (rows repacked to 256 B, `copyBufferToTexture`, and no `WaitPendingFor` wait: the copy lands in the
  next job, after the encoders in flight).
- Lead item 3 (the opaque grab with no water): what the timeline calls "world: opaque grab" is everything from the grab to the
  next stamp — the MSAA resolve (TransparentAfterResolve: the post chain needs it anyway), the grab's two copies, GTAO's
  compute + composite (`[compute gtao]`) and the transparent lane drawn after it (`[pass fbo12]`; at sea that is the water,
  2.2 ms). Spawn route, no water in view: `[pass fbo12]` 0.32 ms + `[compute gtao]` 0.24 ms. The grab itself is the
  copies (≈ 0.1 ms colour + depth at 1600 × 900), and it has readers without any water: GTAO and DOF read its depth, DOF's
  `TransparentsSharp` its pre-transparent colour, the sun march / TAA its depth (`SceneTextures.DepthName`), so it cannot be
  skipped at the same picture. The exact saving left: resolve the MSAA world straight into the grab texture and let the AO
  composite write the transparent lane's image (TS's pBase: S = A × AO) — one full-screen colour copy (~0.1 ms).

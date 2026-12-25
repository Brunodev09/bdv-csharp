# Native vs browser performance: measuring, mesh memory, loading under load, WebGPU robustness (`[malleus-perf]`)

The MALLEUS perf pass (2026-11-07). The rule it serves: the native game must beat the same game in Chrome on frame time
(CPU and GPU), draw calls, memory, hitches and load time. This doc covers the measuring harness, the engine features the
pass added, and what was measured. Every engine edit is tagged `// [malleus-perf]`.

## 1. Measuring: the same numbers on both sides

**Tool:** `src/Examples/Malleus/tools/perf/perfab.mjs` (doc: `src/Examples/Malleus/tools/perf/README.md`). It runs the native
Release build and the TS game in headless Chrome at the same route and camera, in interleaved A/B rounds, and prints
medians, ranges, per-round ratios and the load average of every run.

What changed in the engine so both sides measure the same things:

| | before | now |
|---|---|---|
| GPU ms/frame (WebGPU) | `RhiGl.GpuFrameMs` = first pass begin → last pass end: idle gaps between submissions, CPU recording time and other processes' work between our command buffers included (the church agent's "10× inflated" timestamps) | the **union of the frame's pass intervals** (render and compute passes; every timed pass gets a begin and an end timestamp): GPU busy time with gaps excluded — what Chrome's `EXT_disjoint_timer_query_webgl2` reports (ANGLE on Metal sums command-buffer GPU durations). The old span stays as `GpuFrameSpanMs` / `gpuSpan` |
| bench GPU samples | the newest resolved value added every frame (the same sample counted several times) | one sample per resolved frame (`RhiGl.GpuFrameSamples`); `gpuP10` = the low tail: a shared GPU only adds time |
| main-thread CPU | `update`, `render` | + `work` = interval − fence wait, per frame |
| hitches | — | `over16ms`, `over33ms`, `p99`, `max` |
| memory | `workingSetMB` (RSS: compressed pages missing), managed heap | `footprintMB` / `footprintPeakMB` (`phys_footprint`, the kernel ledger's lifetime peak: Activity Monitor's number, GPU allocations included on Apple silicon), `residentPeakMB`, `metalMB` (`MTLDevice.currentAllocatedSize`), `meshCpuMB` / `meshGpuMB` — `ProcessMemory` (Core/ProcessMemory.cs) |
| draws per cascade | — | `cascadeDraws` (`ShadowStats.CascadeDraws`) |
| per-pass GPU (`BDV_PIPESTATS=N`, new; or `PipelineStats.GpuTiming`) | each pass's own begin→end span: on a tile GPU consecutive passes overlap and a begin timestamp can be taken long before the work runs (FXAA "7–16 ms", the passes summing to 38 ms in a 17 ms frame) | **end to end**: a pass is charged from the previous pass's end (or its own begin after an idle gap) to its own end; the charges sum to the frame's GPU busy time (`FramePipeline.AttributeEndToEnd`) |

Chrome side (`chrome_frame.js`): the same frame definition (all `requestAnimationFrame` callbacks of one animation frame),
`TIME_ELAPSED` from one frame's first callback to the next, every `renderBufferDirect` of the frame counted (three's
per-render `info.reset` held for the frame, so the shadow maps, FX / viewmodel passes, composer passes and
`onBeforeRender` captures all count), dynamic resolution off, memory as the sum of `footprint` over the browser's whole
process tree (browser + GPU + renderer + utilities), sampled each second.

Facts found while building it:
- The TS game draws its sun shadow map with one directional light (no cascades), every other frame; at the default quick
  hour the sun is down at the village, so pass `--hour 12 --weather clear` for comparisons.
- `wx.capture.cpu` in a bench report is per capture, not per frame: the bench keeps a section's samples only on the frames
  that set it, and the rain-occluder capture runs every 1 s (rain / snow / fog) or 4 s.
- GL has no frame GPU time in the bench: the game's own GL timers hold the single `GL_TIME_ELAPSED` slot.

## 2. Mesh memory (REQUESTS #22)

**API** (`3d/Mesh.cs`, `3d/MeshPacking.cs`):

```csharp
Mesh.DefaultCpuCopy = MeshCpuCopy.Release;      // what a mesh keeps on the CPU once uploaded (default Keep)
Mesh.DefaultGpuFormat = MeshGpuFormat.Compact;  // its GPU vertex layout (default Float32)
mesh.CpuCopy / mesh.GpuFormat                   // per mesh, before its first draw
mesh.ReleaseCpu();  mesh.CpuReleased;  mesh.GpuVertexBytes
MeshMemory.CpuBytes / GpuBytes / GpuSavedBytes / Meshes / Released / Readbacks / Summary()
// env overrides for A/B: BDV_MESH_CPU=keep|release, BDV_MESH_FORMAT=float32|compact|compact8
```

- **Release** drops the interleaved floats and the indices right after the upload. Everything that reads them still works:
  `VertexData`, `Indices16/32`, the auto-batch planner, decals, ray picks, `SurfaceSampler`, `SkeletonBinding` — the first
  read copies the buffers back from the GPU (`glGetBufferSubData`, now on both backends: `GfxContext.GetBufferSubData`), once;
  the copy is then kept. A mesh edited after its upload (`UpdateVertexData`, index updates) keeps its copy from then on.
  Index views no longer hold a reference to their source's vertices.
- **Compact** packs each attribute from the data, never visibly lossy, with no shader change (the vertex fetch converts):
  position float32×3; normal snorm16×4 (≤ 1.5e-5); uv unorm16×2 inside [0, 1], else float16×2 when every value is within
  1/8192, else float32; colour unorm8×4 when every channel is an exact byte, unorm16×4 inside [0, 1], float16×4 within 1/2048
  relative, else float32; joints float16×4 (exact integers ≤ 2048); weights unorm16×4. **Compact8**: 8-bit normals and
  colours (what three.js geometry built with Int8 normals / Uint8 colours stores). Static vertex 32 → 24 B (Compact8: 20 B),
  coloured 48 → 28–40 B, skinned 64 → 40 B. A compact mesh updated after the upload goes back to float32. Lines / points stay
  float32. New RHI vertex formats: `Snorm8x4, Unorm16x2/x4, Snorm16x2/x4, Float16x2/x4` (WebGPU, GL RHI, RhiGl).
- MALLEUS sets Release for the whole game (kernel `Gfx/Renderer.cs`): CPU mesh copies 134 → 29–72 MB (village / church),
  church's ~195 MB of copies gone. Compact stays off there for now: the forest measured 1.3–1.5× the GPU time with it (two
  interleaved rounds at load ~100: 85 / 55 ms vs 61 / 43 ms; p10 60 / 40 vs 38 / 26) with identical pictures, while village and
  church showed no difference; it saves ~15 MB of vertex buffers. Open: find the vertex-fetch cost (instanced foliage,
  16-bit normalized formats through wgpu-hal on Apple GPUs?) before turning it on.
- Gate: `tools/check_meshmemory.cs` (strides, release, exact / bounded readback, update after release, pixels vs float32).

## 3. Loading under load

Native boot was 3–5 s on a quiet machine and 28–331 s under load (load average 25–175 on 10 cores), with Chrome at 10–31 s.
Where it went, under load: world generation on one worker (terrain 2–40 s, roads 8–41 s: one long sequential search),
the content bakes on the thread pool (trees 9–88 s waiting for its workers), pipeline creation on the main thread (0.2–1 s
warm, 9–98 s cold: Metal compiles each new pipeline in its compiler service), and the main thread rendering the loading
screen as fast as it could.

- **`ThreadQos`** (Core/ThreadQos.cs): .NET's `Thread.Priority` does nothing on macOS; the scheduler ranks threads by QoS
  class and a terminal-started process runs everything at the default class. The engine runs its main thread and the GPU
  submission thread at user-interactive (what a foreground app's UI thread and Chrome's renderer threads get); MALLEUS runs
  world generation (`ThreadQos.Run`) and the thread pool's workers (`ThreadQos.SetPool`) at user-initiated while loading.
  `BDV_QOS=0` turns it off.
- **Loading frames paced:** under `--bench`, frames before the app is ready are paced at the display rate (they were
  unpaced: hundreds of loading-screen frames a second took a core and the GPU from the loading itself).
- **Asynchronous pipeline creation** (`RhiGl.AsyncPipelines`, `GpuGlslProgram.TryPipeline`, `BeginDeferrable` /
  `BeginSync` scopes; MALLEUS `--asyncpipelines`): missing pipelines created on workers while a loading screen hides the
  frame. Opt-in, because measured here it does not pay: wgpu-native + Metal did not create pipelines in parallel — 32
  created concurrently took 28 s each (load ~90) against 0.46 s each one after the other (wgpu-hal creates Metal pipelines
  under a device-wide lock).
- **Pipeline precache** (`Rhi/Shaders/PipelinePrecache.cs`, on by default on WebGPU; `BDV_PIPELINE_PRECACHE=0` off): every
  pipeline a run creates is recorded (program GLSL once, then each pipeline state as JSON) next to the shader cache
  (`…/BdvEngine/pipelines/<app>/`); the next start re-creates those programs and pipelines on one background thread
  (user-interactive: Metal compiles at the requester's class) while the app loads, and `Shader` takes the precached program
  with its pipelines. Entries no run used for 3 days are dropped. Church route, load 65–75: main-thread pipeline creation
  4 162 ms → 32 ms (170 pipelines precreated, 130 programs taken); the cold case (27–98 s on the main thread) moves to the
  background thread, overlapping world generation.
- Boot logs `[boot] pipelines N (ms on the main thread, on workers) · meshes … · footprint … (peak …)`.

## 4. WebGPU robustness

- **"Encoder is locked by a previously created render/compute pass"** (the church route, ~1 in 45): wgpu rejects the
  `Finish` of an encoder with a pass still open, and the submit of the rejected buffer aborts the process. The context could
  hand its encoder to the submission thread (an asynchronous split at a pass boundary) while a pass recorded outside it — a
  compute, mip or blit pass, or one whose recorder threw before `End` — was still open. Now: encoders track their open passes
  (`GpuCommandEncoder.PassOpen`, `EndOpenPasses`); an asynchronous split is skipped while one is open; a synchronous submit
  ends them first (reported with the stack); a GL-model draw inside such a pass is skipped and named. The GL-model context
  also reports calls from a thread other than its own (`RhiGl.CheckThread`).
- **"invalid render pass" in `wgpuRenderPassEncoderSetBindGroup`** (the church route, after a compacting collection): a
  null native pass — code still using a pass wrapper after something ended it. The wrappers now check their handle on every
  call (a stale call is dropped and reported with the stack instead of aborting), and ended wrappers cool down in a ring
  before reuse (a stale holder can't record into the next pass). The WebGPU layer was audited for raw pointers into managed
  memory kept across calls: callbacks use `GCHandle`s or `NativeMemory` slots, strings native memory, descriptors are
  converted on the stack per call — none found. `BDV_GC_STRESS=N` (a blocking, compacting, LOH-compacting collection every
  N frames) and `tools/check_gcstress.cs` keep it covered.
- **Frame pacing:** `WgpuDevice.EndFrame` waited through wgpu's blocking poll, which on Metal sleeps 1 ms at a time; a
  busy machine coalesces those sleeps to ~10 ms, so GPU-bound frames were quantised to 10 ms waits (crowd, nave:
  10.0–10.4 ms). It now registers a work-done callback per frame and polls without blocking (0.3 ms spin, then 100 µs naps).
  `BDV_WEBGPU_PRECISE_WAIT=0` restores the old wait.
- **`GpuTimer` never waits for the GPU:** reading the oldest query used `GL_QUERY_RESULT`, which blocks; MALLEUS's per-frame
  sky timer made the main thread wait inside render whenever the shared GPU ran behind (render CPU 12.4 ms vs 5.0 ms of
  thread CPU). A result not yet available skips that frame's sample (`GpuTimer.Skipped`).
- **The skinned crowd "WebGPU 25 ms vs GL 17 ms"** (`--view people --mode crowd`): per-pass GPU time (load 139) had the
  WebGPU world pass at 13.0 ms against GL's 20.3 ms — not a GPU cost. The difference was the frame wait: GL's
  `glClientWaitSync` spins (19.7 ms of thread CPU per frame), WebGPU's wait slept in 1 ms steps coalesced to 10 ms. Fixed by the
  frame-pacing change above. Skinned meshes also take the compact format (joints float16×4, weights unorm16×4: 64 → 40 B).
- **Viewport warnings** (`viewport WxH exceeds the NxN target: clamped`, REQUESTS #21): GL allows any viewport while nothing
  draws; `PassState.Restore` set the screen's viewport while a small target (rain occluder 256², impostor bake 128²) was
  still bound. The clamp is silent now and the warning fires only when a draw is actually clipped by it.

## 5. Shadows (cascades)

Casters are culled per cascade: the CPU lanes test each object against the cascade's light frustum, the GPU scene culls
its records per cascade in compute, skinned meshes per object, instanced components per component bounds (all instances of
a component whose bounds touch the cascade are drawn). The static shadow cache applies to the single sun box only, not to
cascades. Church nave (`--view church --cam nave`): cascade 0 draws 131 casters, cascade 1 173 (re-rendered every other
frame: `FarCascadeInterval` 2); the precinct's merged per-material meshes are unique, so they take the one-by-one lane (268
`depth_only` draws a frame), not the GPU scene (which takes (mesh, material) pairs drawn ≥ `InstanceThreshold` times).

## 6. Gates

`tools/check_meshmemory.cs`, `tools/check_gcstress.cs` (new); GateKit honours `BDV_GATE_TIMEOUT=S` as a floor for every
gate's per-run timeout (a heavily shared machine builds and boots sketches several times slower).

## 7. Perf round 2 (`[malleus-perf2]`, 2026-11-09): a quiet machine, memory, garbage, cold starts

The second pass ran alone on the machine (load 2–8 instead of 25–215): the numbers of §1–§6 were mostly noise. Results,
baseline vs final, per route: `~/dev/bdv-mal/PERF2.md`. In short (MALLEUS, 9 routes, native WebGPU vs Chrome 156): CPU
1.8–3.7× and GPU 1.06–2.4× less per frame, ready 1.6–2.1× sooner, steady footprint 3.9–4.2 GB vs Chrome's 4.2–4.8 GB (was a
tie), walking hitches over 50 ms 0.2 / min vs 9.2; still losing: the loading peak (5.7–6.1 GB vs 4.6–5.1; was 8.2–8.7) and
the GPU-bound deep forest while walking (1–23 % fewer frames). What changed in the engine:

### Diagnostics (all off by default)

| switch | what |
|---|---|
| `BDV_MEM_TRACE=ms` | a background thread prints `[memtrace]` every ms: footprint, managed heap (live / committed), Metal's allocated size, the app's phase (`ProcessMemory.Phase`; MALLEUS sets its loading labels) — where a loading peak comes from |
| `BDV_MESH_TRACK=1` | every mesh remembers its creator; `MeshMemory.KeptReport()` (printed after `--bench`) lists the meshes still holding CPU copies by creator and state |
| `BDV_GPU_TALLY=1` | live GPU bytes by label (buffers, textures with mips / samples), `GpuTally.Report()` (printed after `--bench`) |
| `BDV_SHADER_SALT=x` | every shader module's entry point gets another name (WGSL: a suffix; SPIR-V: `main` → a 4-letter name, same word count): the Metal compiler cache misses — a first launch's pipeline cost, measured without deleting a system cache |
| `WgpuDevice.WrittenBytes / Writes` | bytes / calls handed to queue.writeBuffer / writeTexture (the memory trace prints the rate) |

### Memory

- **2D-array mipmaps in compute** (`RhiMipmaps.GenerateArray`, WebGPU): a 2D array of a storage-capable format (rgba8unorm,
  rgba16float) gets its mip chain from one compute dispatch per level over every layer (two views and one bind group per
  level); `RhiGl.GenerateMipmap` gives such arrays the storage usage. It was a render pass per layer and level with its own
  views and bind group: MALLEUS's tree impostors (two 256-layer arrays) made 3 584 passes and ~4 000 views in one frame, and
  the GPU memory behind them — 3–4 GB of IOAccelerator memory that `MTLDevice.currentAllocatedSize` never showed — was the
  loading's footprint peak (8.2–9.1 GB → 5.3–6.8 GB; the bake 447 → 65 ms). Same filter (the bilinear tap at the destination
  texel's centre = the mean of the 2×2 source texels). The dispatches run on a **scratch** storage array (level 0 copied in,
  levels 1… copied back, one copy per level for all layers — `GpuCommandEncoder.CopyTextureLayers`): a texture with the storage
  usage is not losslessly compressed on Apple GPUs, and sampling the impostor arrays so cost 1.4 ms of GPU a frame in the forest
  (GPU p10 18.9 → 20.3 ms, paired A/B); with the copies it is 19.7 against the render path's 20.0. `BDV_ARRAY_MIPS=storage` /
  `render` select the other two paths (A/B).
- **MeshSimplifier scratch** (`MeshSimplifier.TrimScratch`, `ScratchBytes`): arrays over 32 K elements are reused per thread
  (power-of-two sizes, ≤ 24 per thread) instead of allocated per job and dropped — 4.6 GB of garbage in MALLEUS's first 11 s
  (the largest producer while loading, people and tree LODs). Trimmed by the app after loading and by itself after 4 s idle.
- **Static streams drop their CPU data after the upload** — `MeshAttributeBuffer.ReleaseCpuAfterUpload` (shared interleaved
  buffers) and `MeshAttribute.ReleaseCpuAfterUpload` (own storage), opt-in like `Mesh.CpuCopy`: a people body's part / shape
  / morph stream, a tree's wind / bark / leaf streams. The auto-batcher never merges a mesh whose stream is GPU-only.
- **Font atlas pages** loaded from files drop their decoded RGBA once on the GPU (`AtlasPage.ReleaseAfterUpload`, default on,
  `BDV_ATLAS_KEEP=1` off); a CPU reader (`Rgba`: canvas text, atlas writers) decodes the page again and keeps it.
- **The upload arena shrinks** (`RhiGl.Buffers.cs`): it and its two staging buffers grew to the largest burst (a loading
  frame) and kept that for good; after 601 jobs needing a quarter of it they go back to the needed size.
- **Shader text**: a program's GLSL is kept only until the pipeline precache has written its file; `GlslProgramCache.ClearMemory()`
  is the app's to call once loading is over (MALLEUS does, before its post-load collection).
- **Loading garbage on the LOH** (an app setting, not an engine change): bakes that allocate many 0.1–8 MB arrays per stage
  fill the large-object heap, which only a full collection empties; `System.GC.LOHThreshold` = 8 MB in the app's project
  (`RuntimeHostConfigurationOption`) lets gen 0 free them (MALLEUS: loading peak −0.5 GB, ready +0.6 s, frames unchanged).
- **The pipeline precache's directory** is `…/BdvEngine/pipelines/<app>` as documented (it was `~/Library/Caches/pipelines`,
  shared by every `BDV_SHADER_CACHE` root).

### Cold starts: a pipeline set shipped with the app

`PipelinePrecache.ShippedDir` (or `BDV_PIPELINE_SHIPPED`) and `GlslProgramCache.ShippedRoot` (or `BDV_SHADER_SHIPPED`) point at
read-only copies of the two caches shipped with the app (same files as the user caches). On a first launch — no user manifest —
the precache thread starts from the shipped manifest (and seeds the user cache with it), and GLSL translations missing from the
user cache are read from the shipped set (and copied into it). Without either setting the engine looks for `gpu/pipelines` and
`gpu/shaders` beside the program: `tools/ship_gpu_set.sh <published folder> <program> <args…>` plays a published game once with empty
caches and puts there what it needed (UNDERHOCK: 1.3 s of stalls at the first windows of a first start). `tools/perf/ship_caches.sh` (MALLEUS) makes the set from a run of
the game with a fresh cache root.

### Garbage per frame

- **Canvas2D repainted every frame** (a HUD flame) allocated nothing of its own any more: `ToTexture` with the same name and
  options re-uploads only the dirty rows (it used to re-specify the texture — and allocate a full pixel copy — on every call);
  the staging copy is reused (`GetPixels(byte[]? into)`); the gradient shader, its stop arrays, the solid shader and the
  pipeline blitter are the canvas's own, re-initialised per draw; parsed colours and `CanvasStyle`s are cached by string;
  `CanvasGradient.ResetLinear / ResetRadial` and `addColorStop(double, CssColor)` let a canvas keep its gradients and give
  computed colours without building strings.
- **Asynchronous readback of a `RenderTexture`** (`ReadPixelsAsync(reuse)`), as `RenderTarget` had: no GPU stall.

### Shadow statistics

`ShadowStats.CpuMs` / `GpuMs` are no longer overwritten by the renderers that draw no shadow pass (camera passes, the view
model, reflections): a frame's value is the sum over the renderers that drew shadows, `ShadowStats.Frame` the frame it belongs to.
`--bench` prints them (`shadowCpuMs`, `shadowGpuMs` with `BDV_SHADOW_GPUTIME=1`; MALLEUS village: 0.82 / 0.96 ms).

## 8. Perf round 3 (`[malleus-perf3]`, 2026-11-15): waste, hitches, no change to any picture or behaviour

The third pass (REQUESTS #218) looked for waste only — the user: no worse graphics, no regressions in the rendering
pipeline; "where we're wasting memory, be it like extra draw calls". Every change here gives the same bytes / matrices /
meshes as before (proved by gates or by construction); numbers and screenshots: `~/dev/bdv-mal/perf/PROGRESS.md`.

### Diagnostics (all off by default)

| switch | what |
|---|---|
| `BDV_DUPES=1` (`Rhi.GpuDupes`) | a content hash of every whole texture (level 0, all layers) and buffer upload, per live object; `--bench` prints the groups of live GPU objects with byte-identical contents (the same texture / mesh uploaded twice) and the app frames that made them (a stack walk for uploads ≥ 32 KB) |
| `BDV_DRAWLOG=1` (`Rhi.DrawLog`) | every WebGPU draw of the 60th measured `--bench` frame: pass, program, vertex / index buffers and range, instances, material bind group, a hash of all uniform blocks; the report lists exact repeats (the same draw, same uniforms and textures, same pass) and groups differing only in their uniforms (what instancing could merge) |
| `MALLEUS_SYSPROF=1` (game, `Systems.Run`) | every system's CPU ms as a `--bench` section `sys.<id>`, and a `[sysprof] spike <id> N ms` line for any system taking > 15 ms in one frame |

### Changes

- **Canvas2D straight-alpha readback** (`GetPixels`, `getImageData`, `CopyRowsStraight` → `Canvas2D.UnpremulRow`): a pixel at a
  time as one `uint` — opaque copied whole, clear = 0 — and the colour channels of the others through a 64 KB table filled from
  `Unpremul` itself (so every byte is the same). It was a byte-at-a-time loop with float maths per channel, run under a
  `Parallel.For` on the calling thread: on the main thread, while bakes held the pool, it waited for busy pool threads (MALLEUS:
  the hand bell's band texture stalled a frame 1.6 s at the vigil's start under load). Now single-threaded below 2 M pixels.
  Gate: `tools/check_unpremul.cs` (all 65 536 (c, a) pairs, random canvases, clipped `getImageData`, partial / flipped row copies:
  byte-identical; 1.5–3.3× faster single-threaded).
- **FontFace**: the SDF atlas (1024 × 512 bytes) is allocated by the first glyph baked into it or the first bind, not by the
  constructor (faces drawn from outlines via GlyphCache masks, and faces only read for metrics or fallbacks, never bake one);
  the TTF bytes are shared by every face read from the same file (each face of a `.ttc` read the whole file again).
- **Scene walk**: `SimObject.UpdateWalk` / `Rebake` take a node's local matrix from `Transform.GetMatrixMemo()` — the last
  matrix, while position, rotation / orientation and scale are bit-identical to its inputs (`GetMatrix` is a pure function, so
  the bits are the same); `GetMatrix` itself stays uncached for any thread. Gate: `tools/check_transform_memo.cs` (120 000
  node-frames of random edits — ±0, NaN, Euler / quaternion toggles, values put back, reparenting — world matrices after
  `Scene.Update` and `RebakeMatrices` bit-identical to the unmemoised chain; composing 3 000 local matrices costs 0.59 ms a
  frame at load 50, which the memo skips for every node that did not move — MALLEUS walks ~2 300 nodes a frame).
- **Pipeline precache**: a program the background thread re-creates drops its GLSL sources at once, as `Take` already did
  at hand-over (made from its file: the key is all `Record` needs) — a program waiting unclaimed held ~130 KB of GLSL that
  nothing reads.

### What the waste audit found (MALLEUS, village by day, 2026-11-15)

- **Draw calls**: one frame's 636 WebGPU draws (`BDV_DRAWLOG=1`) hold no exact repeat; 40 (6 %) are the same mesh +
  material + pass drawn one by one with different uniforms — mostly skinned people (each with its own bone palette) and a
  few props drawn three times; the GPU scene already instances what repeats often enough (`InstanceThreshold`, kept so a
  lone object keeps its program and depth values). Nothing empty or hidden is drawn.
- **Duplicate GPU uploads** (`BDV_DUPES=1`): 7.8 MB of 421 MB of hashed textures and 3.0 MB of 197 MB of buffers are
  byte-identical extra copies (two blank Scripture pages before they are written, two kit maps with equal pixels).
- **Managed heap** (GC heap census): sound PCM 547 MB, people prewarm builds 427 MB, the engine 100 MB, the rest under 50 MB
  each — design choices of their systems, not leaks; listed in the perf agent's PROGRESS.md.
- **Uniform uploads**: already change-tracked per block (`GpuGlslProgram.SetUniform` marks a block dirty only when a value
  changes; `Bind` re-sends only dirty blocks); pipelines and bind groups are memoised per program.
- **Pipeline precache on a shared machine**: every run re-creates EVERY pipeline in `~/Library/Caches/BdvEngine/pipelines/
  <app>/manifest.jsonl`, written by every build that ran on the machine (2026-11-15: 936 programs / 1 379 pipelines from
  several MALLEUS workspaces, half the program files untouched for over a day; a village run takes ~140 programs). Footprint
  grows ~2.7–3.0 MB per precached pipeline (r ≥ 0.98 over 30 runs), so a `--bench` footprint / heap sampled while that thread
  still works measures its progress, not the build: compare memory with `BDV_PIPELINE_PRECACHE=0` on both sides. For a
  player (one install) the manifest is that build's own programs plus, for three days after an update, the old version's.
- **Hitches**: the first ~40 s of play hold the long frames (systems' first work: the coven's seals, villagers spawning
  while their bodies are still building, prewarms); the canvas readback, the toys' and funeral props' prewarm were moved off
  the main thread's critical path (above / Villagers/README.md).

## 9. Memory diet (`[malleus-memdiet]`, 2026-11-16): one game ≤ 3 GB, same picture and sound

REQUESTS #224. One MALLEUS game used 6.8 GB of `phys_footprint` (peak 7.1 GB), so only one game fit on a 16 GB Mac. Numbers,
runs and the findings table: `~/dev/bdv-mal/memdiet/PROGRESS.md`.

### Diagnostics (all off by default)

| switch | what |
|---|---|
| `BDV_MEM_CENSUS=5,60,walk290,quit300,every15,shotevery300` | `MemCensus` (Core/MemCensus.cs): at those seconds into play (after `Engine.BenchReadyProbe`), a census — the footprint and the kernel's peak, RSS, the GC's own view (heap, fragmentation, each generation, committed, settings), meshes, the pipeline precache, live programs and pipelines, the GPU tally by owner (`BDV_GPU_TALLY=1`), the app's own counts (`MemCensus.Owners` / `Notes`), and the OS tools' breakdown (`footprint -p`, `vmmap --summary`; `BDV_MEM_TOOLS=0` skips them: they stop the process for a moment). `walk`: a full collection, then a walk of the managed heap from every static field (1–2 s): retained bytes by root, by owner path (collections' internals skipped), by type, and every object over 1 MB with its path. `every`: a one-line sample. `shotevery`: a screenshot (PPM) into `BDV_MEM_SHOTS`. `quit`: `Engine.Quit`. |
| `BDV_GPU_TALLY=1` + `GpuNames` | the GL layer's textures and buffers named by their owner (the engine `Texture`'s name, else the first caller outside the GL / RHI layer) |
| `BDV_MESH_TRACK=1` | the census lists the meshes still holding CPU copies, by creator and state |

### What one game's memory was (MALLEUS, village 10:00, base build)

The order:
1. the pipeline precache re-created other builds' programs (malloc 0.38 → 2.47 GB over a session);
2. the managed heap, 2.2 GB live:
   - sound PCM 557 MB;
   - people prewarmed builds 416 MB;
   - shader text and SPIR-V ~250 MB;
   - mesh CPU copies waiting for their first draw ~160 MB;
   - world data ~90 MB;
3. GPU resources 1.23 GB, real content: textures 866 MB, buffers 308 MB;
4. GC slack 110–250 MB.

### Changes (engine unless noted)

- **Pipeline precache per install** (`PipelinePrecache`).
  - The manifest is shared by every build on the machine (every workspace; a player's previous version for three days after
    an update). A run now precreates only the programs ITS install used in its last `KeepRuns` (40) runs, kept in
    `installs/<id>.txt`; a new install uses the shipped set.
  - `InstallId`: the app sets it (MALLEUS: its project folder); the default is the executable's folder.
  - A precreated pipeline costs ~1–2 MB of process memory (wgpu's shader IR, the Metal libraries, the pipeline state). Before,
    each MALLEUS run on a shared machine re-created up to 1,900 pipelines and only ~100 of them were taken.
  - `BDV_PIPELINE_PER_INSTALL=0`: as before. `ReleaseUnclaimed()`: dispose what nothing took (opt-in).
- **Programs drop their sources** (`GpuGlslProgram`): once its shader modules exist, a program keeps its layout and notes, not
  its four GLSL texts and two SPIR-V blobs. `BDV_PROGRAM_KEEP_SOURCE=1`: as before.
- **The translation memory cache can close** (`GlslProgramCache.ClearMemory(close: true)`). After loading it no longer refills:
  programs made later read the disk cache in ~0.2 ms. It held 150 MB a few minutes into play.
- **Compressed clips** (`EncodedClip`, `SpatialClip.LoadFile`): see audio.md §4. MALLEUS's recordings: 490 MB of float PCM →
  ~38 MB of MP3, bit-identical.
- **`ArrayPack`** (Utils/ArrayPack.cs): exact packing of big 32-bit arrays that wait in memory.
  - How: field transpose, delta for indices, byte planes, Deflate.
  - Result: ×4.4 on MALLEUS's people builds; ~200 MB/s packing and 340 MB/s unpacking on one thread.
  - Gate: `tools/check_arraypack.cs`.
  - The game uses it for the prewarmed bodies that wait far from every priest (People/README.md).
- **`GcHygiene`** (Core/GcHygiene.cs): a game that makes little garbage rarely collects gen 2, so long-lived data that dies
  in play stays committed (MALLEUS: ~250 MB for minutes).
  - The watchdog requests a background gen-2 collection 20 s into play, then every 2 min without a full collection.
  - `Released(bytes)`: systems that drop a lot (≥ 64 MB) ask for one at once.
  - No frame spikes from it in the frame logs. `BDV_GC_HYGIENE=0` / `BDV_GC_WATCH=0`: off.
- **Fonts memory-mapped** (`FontFace`): TTF / TTC files are read through a read-only map. Clean file pages are not in the
  footprint (Arial Unicode, a default fallback, is 22 MB). The bytes become an array only for the OpenType / kern parsers.
  `BDV_FONT_MAP=0`: as before.

### Left, with the reason
- GPU textures (866 MB) are what the picture needs at its designed sizes. Compressed formats (BC7 / ASTC, ~−0.5 GB) are lossy
  and wait for the user's decision; compact vertex formats (#108) too.
- Meshes not drawn yet keep their CPU arrays until their first upload (~160 MB), which happens on the main thread at first
  draw. Unpacking there would hitch.
- The GC's committed slack after a background collection stays until regions empty. Only a blocking compacting collection
  returns it: MALLEUS's post-load one does, behind the loading screen.

## 10. Perf round 4 (`[malleus-perf2]`, 2026-11-15): where the GPU time goes, same-picture techniques, batching and atlases

The fourth pass (REQUESTS #220) measured the GPU frame of MALLEUS on the base M4 by pass and by category, tested the
user's two hypotheses (pixels shaded and then covered; objects drawn while hidden behind nearer geometry) and every other
way to draw the same picture with less work, and added the batching / atlas features the user asked for. Numbers, routes
and the findings table: `~/dev/bdv-mal/perf2/PROGRESS.md`.

### Diagnostics (all off by default; measurement only)

| switch | what |
|---|---|
| `BDV_GPU_PASSES=1` | GPU ms per labelled pass from the frame timer's own timestamps (no extra passes): each sun cascade, point / spot shadows, reflections, the world's colour pass, every frame-graph pass (fx, view model, bloom, post, FXAA), and what runs after the graph (HUD, 2D). The `--bench` line gets `gpuPasses: {label: [median, mean]}`. Charges are end to end (intervals ordered by end, each from the later of its begin and the previous end), so they sum to the frame's busy time. `BDV_GPU_PASSES_DUMP=N` prints the N-th resolved frame's raw intervals. Labels: `RhiGl.SetPassLabel` |
| `BDV_CENSUS=N` | on the N-th measured `--bench` frame the world pass records every draw (owner path, lane, triangles, instances, world bounds, shadow flags), reads the frame's depth back and tests each draw / instance: in the frustum, **hidden** (its bounds lie behind the frame's depth everywhere they would cover — an exact-depth Hi-Z test, conservative), projected pixels; per rendered sun cascade whether its **shadow can land on anything visible** (bounds swept along the sun to twice the shadow distance and grown by the filter reach, vs the view frustum and the depth). Writes `census.jsonl`, `census_summary.txt` and the depth image to `BDV_CENSUS_OUT` (default ./census) |
| `BDV_CENSUS_SKIP=hidden\|hiddenall\|shadow` | from the census frame on, leave out the components it found hidden and casting nothing useful (`hidden`: removing them changes no pixel), every hidden one (`hiddenall`: upper bound, their shadow work goes too) or the ones casting into nothing (`shadow`) — the GPU time a perfect occlusion / caster cull would save, on a still camera |
| `BDV_OVERDRAW=N` | every fragment program writes 1 (and 1 in green when it can discard), every world colour-pass pipeline blends additively (alpha adds 1 for draws that blend in the real frame): the world's HDR target holds fragments per pixel that passed the depth test at their turn and were not discarded — what an immediate-mode GPU shades. Mean / p50 / p95 / p99 / max, the share shaded and then covered, the alpha-tested and blended shares, a histogram and a heat map (`overdraw.png`). Run with `BDV_PIPELINE_PRECACHE=0` (the wrapped programs must not be recorded); the frame shown is meaningless |
| `BDV_SKIP_NODES=regex` | scene nodes whose name matches are left out with their subtrees (colour, shadows, lights): the marginal cost of a category |
| `BDV_GPUTIME=3` | lanes timed in their own passes. **Not a measure on a tile GPU**: every split stores and reloads the targets and cuts hidden-surface removal (158 ms "timed" for a 27 ms frame in the village); kept for immediate-mode GPUs |
| MALLEUS `--nodynres` | a fixed render scale for A/B (dynamic resolution otherwise drops the scale under load: the village bench ran at 0.7 × once) |

### Static merging by material (`WorldEnvironment.StaticMerge`, OPT-IN)

```csharp
var sm = w.Environment.StaticMerge;
sm.Enabled = true;               // off by default (BDV_STATICMERGE=0|1 overrides it for A/B)
sm.CellSize = 64f;               // members are merged per (material, flags, layout, world cell): culling keeps this granularity
sm.StaticFrames = 30;            // a member joins once its transform, mesh, material and flags stayed the same this long
sm.MinMembers = 2; sm.MaxGroupVertices = 1 << 20; sm.MaxBuildVerticesPerFrame = 200_000;
material.StaticMergeable = true; // a hooked material whose code is world-space safe (null = automatic, false = never)
```

The renderer holds every candidate `MeshComponent` back during the scene walk; after it, each intact group draws as ONE
world-space mesh (`Identity` world, the material's own program) and every other member takes its usual lane. A member
that moves, changes mesh / material / shadow flags, hides or leaves breaks its group at once (its members draw one by one
that frame); a group with many newcomers is merged again. Candidates: indexed triangle meshes without skinning, instancing
or a draw range, not mirrored, opaque or cutout, no custom shader, no surface hook unless `StaticMergeable`; custom
per-vertex streams merge along when the members share them. A member's released CPU copy is read back once for the merge
and released again; the merged mesh keeps none. Code: `Core/MeshRenderer.StaticMerge.cs`.

- **Picture: visually identical, not bit-identical** (why it is opt-in): the merged vertices are transformed on the CPU,
  the one-by-one draws on the GPU — positions and normals differ in the last bits, and a merged draw's triangles may share
  2×2 shading quads with another member's (Apple GPUs pack them), which changes texture derivatives along shared edges.
- **What it saves**: draw calls and their encoding (the submission thread), uniform / bind-group work per object. It does
  not save GPU time (the same triangles; a cell drawn whole when any member is visible can even cost more vertices) — see
  the measurements below for when it pays.
- Gate: `dotnet run tools/check_staticmerge.cs` (`sketches/staticmerge_gate.cs`: 576 props, spinning and hooked ones kept
  out; picture vs one by one, draw calls).

### A texture atlas for 3D (`MaterialAtlas`) — one material for many textures

The 2D `Atlas` (sprite sheets → one page, `SpriteBatcher`) now has a 3D sibling, `Graphics/MaterialAtlas.cs`:

```csharp
var atlas = new MaterialAtlas("props", MaterialAtlasKind.Packed, maps: 3);           // albedo, normal, ORM in lockstep
int oak = atlas.Add(AtlasImage.Load("oak.png"), AtlasImage.Load("oak_n.png"), AtlasImage.Load("oak_orm.png"));
int rope = atlas.Add(ropeRgba, tile: true);                                          // procedural pixels, uv wrap inside the region
atlas.Build();
var mat = atlas.CreateMaterial("props");                                              // ONE material (a surface hook)
w.Add(atlas.Bind(chestMesh, oak), mat);                                               // per-vertex region (aAtlas)
atlas.SetInstance(fencePosts, i, oak);                                                // per-instance region (InstancedMeshComponent)
```

| | `Packed` | `Array` |
|---|---|---|
| storage | one 2D page per map; regions in power-of-two cells aligned to their own size, with a gutter of edge (or wrapped) texels | one 2D texture array per map, a layer per image (resampled to the layer size) |
| mips | the GPU's chain: a cell maps to whole texels at every level, so no level mixes two regions; sampling clamps the level to the region and insets by half a texel → no bleed at any distance | each layer's own chain |
| tiling (uv beyond [0, 1]) | wraps inside the region (exact at full resolution, fades into the region's mean where the gutter runs out) | exact (repeat sampler) |
| filtering | explicit level of detail, no anisotropy | the layer's own sampler |
| use for | props, decals, characters' parts — any sizes, uv in [0, 1] | tiling surfaces of one size (walls, floors, bark) |

Meshes that showed different textures now share a material, so they instance (same mesh: per-instance regions), merge
(`StaticMerge` — the atlas material is `StaticMergeable`, the `aAtlas` stream merges along) or share a GPU-scene bucket.
Gate: `dotnet run tools/check_atlas3d.cs` (`sketches/atlas3d_gate.cs`: 64 boxes with 64 textures + normal maps — as 64
materials, packed, array, per-instance; picture and draw calls).

### Cutout last (`WorldEnvironment.CutoutLast`)

The native opaque lanes (GPU scene, instanced batches, singles, receive overrides, instanced components, skinned) draw
their solid materials first and their alpha-tested ones (cutout blend, or a surface hook that discards) after, each group
in its usual order. On a tile GPU, hidden-surface removal shades only the frontmost solid fragment of a pixel whatever the
draw order — but a fragment that can be discarded must be shaded when it arrives, so cutout geometry drawn before the
solid geometry in front of it is shaded for nothing. `BDV_CUTOUT_LAST=0|1` overrides the setting. Never with
RenderOrder-sorted opaque draws (the author's order).

### The cascades' static-caster cache (`ShadowSettings.StaticCasterCache`, OFF by default)

A cascade's depth map is, per texel, the minimum depth over its casters — whatever the order they are drawn in. So the
casters that have not changed for 30 frames (transform, mesh and its vertex data, material, cull faces; instanced
components: matrices, counts, shadow mesh) and draw with the plain depth program (no surface-hook vertex or cutting code,
no custom shader, no alpha test, not skinned, not GPU-scene) are drawn once into a cache layer (`cascade-static-cache`,
the array's size: 32 MB at 2 × 2048²); every later render of that cascade with the same light matrix (bit for bit) and the
same static set (an order-independent signature over the casters and their change counters) copies the layer in instead
of clearing and draws only the other casters on top. The map is the uncached map, texel for texel. A re-fitted cascade
(another matrix), a static caster that moves / changes / leaves, or a caster that turns static re-bakes it (the bake frame
costs one extra store + copy of the layer). The far cascades keep their matrix while the camera stays inside their slack
(staggering, `FarCascadeInterval`), every cascade keeps it while the camera stands still. Off by default: MALLEUS's
casters mostly sway, so the copy cost what the static draws cost (0 ms measured); a scene with still scenery and a still
or slow camera turns it on (`Shadows.StaticCasterCache = true`, or `BDV_SHADOW_STATIC_CACHE=1|0` for A/B); `BDV_AB=shadowcache` proves the picture (below). Code: `Core/MeshRenderer.ShadowCache.cs` (the single sun box has
had the GPU scene's static cache since wave 3).

### The in-run pixel proof (`BDV_AB=<feature>`, `BDV_AB_AT=n1,n2`)

Two runs of a game never give the same frame (crows, clouds, grass sway, the clock): MALLEUS's own routes differ by 7–11 %
of their pixels run to run. So the proof of "same picture" is taken inside one run: at the listed measured `--bench`
frames the engine renders the frame A (as configured), A again (the renderer's own noise floor — 0 px when the frame is
deterministic), then B (the feature flipped), from the same state, and diffs the back buffers (pixels differing in any
channel, largest difference; A, B and an amplified |A − B| image in `BDV_CENSUS_OUT`). Features: `solid` (colour +
depth), `solidcolor`, `soliddepth`, `cutoutlast`, `lightrange`, `shadowcache`, `staticmerge`, `gpuscene`, `gpuoverrides`
(`RenderAB.Register` adds more); ab.txt also counts the pixels differing by more than 2, 8 and 16 / 255. Code: `Core/RenderAB.cs`.

### Light range cut (surface programs)

`lightAt()` now returns a zero radiance before the falloff maths when a point / spot light's range is set and the
fragment is at or beyond it: there `attenuation()` is exactly 0 in both falloff models (the window and three's cutoff
clamp to 0), so the result is the same zero, without the `pow`, cone and source-radius work — per light, per fragment,
in every lit model and hook. A frame uniform (`u_lightRangeCut`) carries the switch: `BDV_LIGHT_RANGE_CUT=0` turns it off,
`BDV_AB=lightrange` proves the picture. (The shader text changed: the shipped shader / pipeline caches must be re-made,
`tools/perf/ship_caches.sh`.)

### Automatic batching on the native path — measured, not built

`WorldEnvironment.AutoBatch` merges runs of draws that share a program and material state into one draw through per-program
"batched" variants (per-item matrices from a buffer texture) — the three.js programs have them; the engine's surface programs
do not, so on native scenes the switch has nothing to batch (and never disabled the GPU scene there: the batcher is only
active with three.js order). What a native version would give, measured on this M4 (§9 numbers): the frame is GPU-bound; on
Apple GPUs, merging two objects' textured triangles into one draw changes texture derivatives along their shared edges
(the hardware packs both into one 2×2 quad), so a pixel-identical batch must keep one sub-draw per object — and WebGPU on
Metal draws a multi-draw as one draw per range: the same number of draws. The ways to fewer draws with the same or a
visually identical picture are already engine features: automatic instancing of repeated (mesh, material) pairs, the GPU
scene's indirect draws, static merging (above, opt-in), and one material for many textures (`MaterialAtlas`).

### Solid program variants: no `discard` where nothing is ever discarded (`BDV_SOLID_PROGRAMS=0` off)

Every engine surface program (Unlit / Lit / Pbr, hooked, physical) and every built-in depth program carried the alpha
cutoff as `if (u_alphaCutoff > 0.0 && alpha < u_alphaCutoff) discard;` — a runtime uniform, so the instruction is in every
compiled fragment function, opaque materials included. To a tile GPU (Apple: hidden-surface removal), a fragment function
that may discard can't be deferred until the tile knows what is in front: each of its fragments that passes the depth test
when it arrives is shaded, also the ones a nearer surface covers later. The overdraw counter (`BDV_OVERDRAW`) measured
2.56 such fragments per pixel in the village and 2.76 in the church — 61–64 % of the colour pass's fragment work shaded
and then covered.

Now a material that never cuts (`EffectiveCutoff == 0`: not a Cutout blend) draws with a **solid** variant of its program —
the frame key's `SurfaceFrame.SolidBit` (36 more keys), `#define BDV_SOLID 1`, the engine's cutoff discard lines removed
from the source (`SurfaceFrame.Strip`); hook code and the alpha-hash discard are left alone — and casts with solid depth
programs (`DepthShader`, `InstancedDepthShader`, `SkinnedDepthShader` with an empty fragment stage). The discard never ran
for these materials, so the picture is the same (proof below: `BDV_AB=solid`); what changes is that the GPU may now
decide visibility before shading. Hooks that always contain a `discard` of their own (MALLEUS: the people's hair pass, the
wildlife skin, impostor cards) stay "may discard" — making such a discard a compile-time choice in the hook is the game's
move. `BDV_SOLID_PROGRAMS=color` / `=depth` keeps only that half (for A/B); gate: `tools/check_solid.cs` (the
static-merge sketch with the solid programs and cutout-last on vs off: 0 px differ).

### Measured (MALLEUS, base M4 8-core GPU, 1280×720 medium, `--nodynres`; details in perf2/PROGRESS.md)

Before = every technique of this round off, after = the defaults; frame = median frame interval (GPU-bound everywhere).

| route | before ms (fps) | after ms (fps) | world colour pass before → after |
|---|---|---|---|
| village 12:00 | 15.5 (65) | 11.2 (90) | 11.6 → 8.1 |
| church precinct from the meadow | 13.0 (77) | 9.1 (110) | 9.2 → 6.3 |
| forest 12:00 | 25.2 (40) | 14.6 (68) | 21.4 → 12.1 |
| village 22:00, torch in hand | 12.5 (80) | 10.0 (100) | 9.0 → 6.5 |
| the peak (high view) | 20.9 (48) | 15.4 (65) | 15.8 → 11.1 |
| crowd viewer (48 people) | 25.1 (40) | 23.0 (44) | 14.6 → 13.4 |

- **Where the frame goes** (before): the world colour pass is 60–85 % of the GPU frame; sun cascades 0.7–1.5 ms (5.6 in the
  crowd viewer); the HUD's CSS filter layers + update-time renders 1.3–1.7 ms; post + FXAA + bloom ~1 ms. Village by marginal
  cost: terrain 3.8 ms, people / animals 2.4, vegetation 1.4, buildings 0.5, sky 0.2.
- **Hypothesis 1 — overdraw — confirmed, and the cause was the engine**: fragments that passed the depth test per pixel:
  village 2.56, church precinct 2.76, inside the church 5.03 (p95 7; 80 % shaded and then covered); every program could
  discard, so the tile GPU shaded them all. The solid programs give the gains above. The crowd viewer gains least: the
  people's own hooks (hair pass, skin, impostors) always contain a `discard`.
- **Hypothesis 2 — hidden objects — small on this GPU**: 21–56 % of in-view triangles lie behind nearer geometry (56 % inside
  the church), but removing every hidden component saved 0 ms in the village and 1.0–1.2 ms at the church precinct (before
  the solid programs, which now reject those fragments anyway); not worth a two-phase occlusion cull's mid-pass Hi-Z build.
- Cutout last −0.4 ms (village); light range cut: exact; cascade static cache 0 (MALLEUS's casters sway); casters that
  shadow nothing visible: 0.
- **Pictures** (in-run proofs at two bench frames per route): solid depth programs, light range cut — pixel-identical; solid
  colour programs — 0.7–7.7 % of pixels differ, 93–96 % of those by at most 2/255, a few on lit edges up to 86/255 (night, the torch's
  rim), the same to the eye at 3× zoom; cutout last — ≤ 0.15 % of pixels (equal-depth ties). Visually identical, not
  bit-identical.
- **Games with dynamic resolution** render at a higher scale once frames are cheaper (MALLEUS's night sky: 94 % → 106–119 %).
  Checks that count pixels in screenshots move with the scale; pin it (`--nodynres`) for such checks.

## 11. MOTHLIGHT memory round (`[perf-mem]`, 2026-12-02): a DOM game's memory, flat over a session

The C# MOTHLIGHT (a fake OS as web pages on `BdvEngine.Dom` + WebAudio) used 1.6–3× the footprint of the TS game in Chrome
(renderer + GPU process) and grew with play: 2.9 GB footprint, 733 MB live managed heap after a winning session
(`qaplay:win`, 100 pages + 3 gates, ~10 real minutes). Found with `BDV_MEM_CENSUS` + its heap walk (the QA driver prints one at
the end: `MOTHLIGHT_QA_MEMEND=walk,audio,hold=<s>`; `BDV_MEM_OWNER_DEPTH=14` for longer owner paths), `dotnet-gcdump`, and
`BaseAudioContext.GraphCensus()` (the audio nodes the graph keeps, by type and state).

### What held the memory (win session, live after a full GC: 733 MB)
1. **WebAudio graph, ~400 MB.** Every finished one-shot chain stayed reachable from the destination: a downstream input kept
   strong references to its disabled (finished) upstream outputs, and a node fed by two finished chains kept its connection
   count (Chrome breaks it when the GC disposes the upstream node) — so it never disabled and held everything after it.
2. **Image snapshots, 51 MB + their GPU textures.** The latest `toDataURL()` of every canvas stayed decoded forever (and its
   texture with it).
3. **HRTF database, 40 MB.** Each of its 3,840 FFT kernels carried 9 KB of per-frame twiddles and transform scratch for 2 KB
   of bins.
4. **Style matched-properties cache, 31–92 MB.** Up to 20,000 computed styles (with their parents') of pages long closed.
5. Smaller: decoded portrait photos 19 MB (an LRU of 48), shader translations 10 MB.
6. GC slack: the LOH held 477 MB with 338 MB of fragmentation (art and audio buffers of 85 KB – 1 MB, born and dying all the
   time).

### Changes (same pixels, same sound)
- **WebAudio node lifetime as Chrome's** (`AudioNode.cs`, `BaseAudioContext.cs`): disabled connections are weak
  (`WeakOutputList`); a collected node is disposed at the next quantum of a realtime context (finalizer → `DisposedOutputs`
  → `DisposeOutput`: Blink's `AudioNodeOutput::DisconnectAll` + `BreakConnectionWithLock`), so the nodes after it disable in
  turn. A 4-minute browse soak: 1,442 → 149 nodes kept; after 30 minutes and 673 page loads: 182.
- **FFT frames** (`FftFrame.cs`): twiddles shared per size, the managed transform's scratch made on first use, kernels trimmed
  (`TrimScratch`: HRTF, reverb partitions, oversampling). HRTF database 40 → 8 MB. Same bins.
- **Canvas snapshots packed** (`ImageRegistry.cs`): see the HTML DOM table (`toDataURL`). `BDV_IMG_PACK=0`: as before.
- **Matched-properties cache**: at 4,096 entries the least recently used half goes (`StyleEngine.TrimMpc`).
- MOTHLIGHT: portrait photo LRU 48 → 16; `GlslProgramCache.ClearMemory(close: true)` 5 s after start (as MALLEUS after loading).
- `DomGpu` keeps no big instance arrays in its spare cached layers (32 spares held 16–21 MB).
- **Sticky boxes** (`Layout/Sticky.cs`): an element removed from the document keeps its layout box, whose parent chain still
  reaches the root, so the sticky registry kept every closed page's sticky header with its subtree (24 MB after 30 minutes);
  it now drops boxes of disconnected elements.
- Image textures (`TextureCache`) get their mip chain the first time a draw samples them minified (a non-minified draw reads
  level 0 either way): −25 % of each image texture drawn at or above its size.

### Where the rest of the footprint is (not changed here, with the owner)
- **GPU, ~380 MB at idle** (Chrome's whole GPU process: ~172 MB): DOM layer render targets (`Layers` pool, 67 MB idle, 116 MB
  at the end of a session), backbuffer + an unused depth buffer (2 × 18 MB), 3 swap-chain drawables (55 MB), uniform rings
  (3 frames × 2 × 4 MB + 8 MB pinned staging), the glyph atlas (16 → 64 MB: it doubles and never evicts), ~63 MB of Metal
  allocations outside the GPU tally (wgpu), Metal command-buffer storage (IOAccelerator, 26–360 MB dirty: sized by the most
  command buffers ever alive; wgpu makes two per pass), filter-graph layers (fx scene: ~500 MB at dpr 2).
- **Native malloc, 87 → ~190 MB**: Metal's command-buffer resource lists (`MTLResourceListPool`, 44 MB), wgpu / naga shader IR
  kept per module (~37 MB), the JIT's arenas (15 MB), OpenAL (5 MB) — `MallocStackLogging=lite` + `malloc_history -allBySize`.
- **Managed, live ~300 MB after a page cycle**: the live DOM and its computed styles (a `ComputedStyle` is ~1.5 KB, flat: 30k
  of them = 45 MB), the audio graph that plays (beds, rooms' convolvers, 44 active sources), fallback-font TTF arrays (13 +
  4.5 MB), the text-shaper cache (30k entries), DOM paint caches.

### GC configuration (MOTHLIGHT: non-concurrent + `GCConserveMemory` 5)
Round 1, six configurations, each a 5-minute browse soak (`qaplay:soak,min=5`: every counted page typed into Veil in a loop, the
takeovers played), alternated, Release, the same build; the knobs as `DOTNET_*` variables (= the runtimeconfig ones):

| GC | footprint, 2nd half (MB) | GC committed, 2nd half (MB) | live at 5 min (MB) | frames > 33 ms | GCs gen0/1/2 | pause total |
|---|---|---|---|---|---|---|
| default (concurrent) | 1419 | 481 | 304 | 232 / 17 446 | 627 / 223 / 31 | 1.55 s |
| default, again | 1382 | 444 | 317 | 230 / 17 447 | 623 / 175 / 31 | 1.60 s |
| `GCLOHThreshold` 1 MB | 1505 | 518 | 327 | 236 / 17 464 | 718 / 183 / 23 | 1.65 s |
| LOH 1 MB + `GCConserveMemory` 5 | 1396 | 440 | 331 | 227 / 17 468 | 724 / 176 / 30 | 1.70 s |
| `GCConserveMemory` 5 | 1350 | 398 | 309 | 231 / 17 447 | 632 / 179 / 40 | 1.58 s |
| **non-concurrent** | **1316** | 477 | 299 | **217** / 17 392 | **252** / 96 / 32 | 1.59 s |

Round 2 (the same soak, alternated, later on a busier machine):

| GC | footprint, 2nd half (MB) | GC committed, 2nd half (MB) | live at 5 min (MB) | frames > 33 ms | GCs gen0/1/2 | pause total |
|---|---|---|---|---|---|---|
| **non-concurrent + `GCConserveMemory` 5** | **1248** | **414** | 295 | 225 / 17 374 | 281 / 112 / 58 | 1.91 s |
| default (concurrent) | 1521 | 564 | 284 | 231 / 17 399 | 646 / 176 / 31 | 1.63 s |
| non-concurrent | 1303 | 480 | 285 | 231 / 17 391 | 254 / 95 / 36 | 1.73 s |

Its full blocking collections (gen 2, sampled once per 30 s): 6–40 ms, 40 ms when compacting; over the 30-minute soak below
median 30 ms, max 79 ms. The frames over 33 ms are page mounts (all configurations alike). Background GC caps the gen-0 budget at 6 MB (`gc.cpp`,
`gen0_max_size` with concurrent GC), so a DOM game's bursts (a page mount, an art piece) trigger a collection every few
MB; blocking GC lets the budget follow the survival rate — 2.5× fewer collections for the same total pause, and the
footprint lowest of the six. QA measured the same effect on the components gate's 2,000-row mount (2.05 → 0.60 ms).
`GCConserveMemory` lowers the committed heap (lets the full collections compact the LOH, whose free space was 70 %
fragmentation after a session); with blocking GC both together gave the lowest footprint, −270 MB against the default in
the same round, for ~0.3 s more pause over 5 minutes.

### Per scene vs Chrome (QA's scenes: 60 Hz, 4 s warm-up + 10 s, footprint at the end; 2 rounds, base / new / Chrome alternated)

| scene | Chrome renderer + GPU (+ browser) | C# before | C# after | after vs Chrome | managed before → after | fps before / after (Chrome) |
|---|---|---|---|---|---|---|
| idle (desktop) | 358 (+56) | 652 | 652 | 1.82× | 126 → 116 | 59.5 / 59.5 (60) |
| veil (LAST SEEN) | 418 (+56) | 718 | 712 | 1.70× | 151 → 140 | 59.6 / 59.5 (60) |
| hearth (search) | 386 (+55) | 744 | 699 | 1.81× | 140 → 134 | 59.6 / 59.7 (60) |
| fx (smoke, CRT, warp) | 504 (+56) | 1561 | 1565 | 3.11× | 147 → 134 | 59.8 / 59.7 (60) |
| scare (demon) | 421 (+56) | 982 | 932 | 2.21× | 234 → 133 | 41.5 / 41.4 (59.7) |
| murmur (200 messages) | 436 (+55) | 709 | 720 | 1.65× | 190 → 172 | 58.7 / 58.8 (60) |
| windows (8 apps) | 641 (+58) | 1110 | 1081 | 1.69× | 220 → 214 | 46.0 / 45.9 (60) |
| title | 550 (+55) | 1284 | 924 | 1.68× | 558 → 366 | 8.7 / 8.4 (60) |

A 14-second scene is the boot's working set, not a session's growth: at idle 380 of the 652 MB are GPU (Metal 297, swap chain
55, IOAccelerator 26) and 87 MB native malloc, against Chrome's whole GPU process of ~172 MB — the gap the requests above
name. The title's drop is the GC configuration (its key art makes 50 MB of garbage a frame).

### 30-minute browse soak (after; `qaplay:soak,min=30`, Release, 673 page loads ≈ every counted page 7 times)

| min | 0 | 5 | 10 | 15 | 20 | 25 | 30 |
|---|---|---|---|---|---|---|---|
| footprint (MB) | 796 | 1255 | 1383 | 1402 | 1784 | 1657 | 1988 |
| live managed after a full GC (MB) | 98 | 277 | 350 | 349 | 428 | 435 | 491 |
| GC committed (MB) | 93 | 430 | 523 | 511 | 624 | 608 | 627 |
| Metal (MB) | 358 | 302 | 281 | 291 | 453 | 405 | 731 |

Flat from the second page cycle (10–15 min); the steps after it follow the game, not a leak: browsing drives the mind to
anxiety 100 / sanity 20 / stalker 88, phase 2 and an encounter by minute ~20 — the GPU's smoke, veins and apparition
targets (Metal 281 → 731 MB) and new sounds (more whisper clips: TS keeps every decoded clip too, 65 MB; more reverb rooms,
58 MB). After 30 minutes the audio graph keeps 182 nodes (57 sources playing). Full blocking collections: median 30 ms,
max 79 ms (48 samples); frames over 33 ms per 30 s: median 19 (page mounts). Before these changes a ~10-minute winning
session reached 2.9 GB with 733 MB live; the same session after: see the table below.

### The winning session, before → after (`qaplay:win`: 100 pages, 3 gates, the transmission; ~10 real minutes, Release)

| at | footprint (MB) | GC committed (MB) | Metal (MB) |
|---|---|---|---|
| 1 min | 1372 → 1161 | 531 → 305 | 288 → 299 |
| 2 min | 1880 → 1055 | 563 → 349 | 466 → 287 |
| 4 min | 2302 → 1374 | 879 → 427 | 485 → 300 |
| 6 min | 2248 → 1535 | 1043 → 495 | 384 → 330 |
| 8 min | 2688 → 1473 | 1261 → 481 | 713 → 385 |
| 10 min | 2301 → 1637 | 1098 → 556 | 428 → 367 |
| **end** | **2855 → 1639** (peak 3622 → 2160) | live **733 → 373** | GPU tally 508 → 298 |

At the end (`footprint`): untagged (GC heap) 1307 → 680 MB; Metal + IOSurface + IOAccelerator 600 → 547 MB; malloc 253 →
252 MB (the GPU backend's, above); LOH 496 MB with 321 MB fragmentation → 242 MB with 126.

### Gates (this workspace, after all changes)
`check_webaudio` PASS (Chrome traces incl. HRTF / convolver, live), `check_dom` (incl. Delvehold's menus), `check_dom_text`,
`check_dom_layout` (incl. sticky), `check_dom_fixes`, `check_dom_filter`, `check_dom_gpu_canvas`, `check_dom_components`
(list2k mount 2.13 ms vs Preact 1.97 — the gate's own process keeps the default GC) — all PASS; MOTHLIGHT full-game state gate
12/12 identical (all 22 modules); `--selftest all` PASS; pixel identity before vs after with the cosmetic RNG seeded
(`--rand 1`, pinned clock, fixed step): LAST SEEN, the desktop, Hearth's search and 8 windows at dpr 1 and 2 — 16/16
max |Δ| 0 (shots in `mothlight/shots/perf-mem/ident`); `SnapPack` round trip bit-exact on the game's snapshots and synthetic
noise / odd sizes (50/50).

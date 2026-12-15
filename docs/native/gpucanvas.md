# GPU canvases and full-screen pass latency (`[dom-gpu]`, 2026-12-01)

Two engine pieces MOTHLIGHT's native effects needed (the fx layer and the HDR + bloom apparitions, rendered with
`FullscreenPass` into `RenderTexture`s): a way to show a render texture inside the DOM without copying it through the CPU,
and an answer to "a stand-alone full-screen pass costs ~0.8 ms more on WebGPU than on GL".

## 1. The GPU canvas (`HTMLCanvasElement.getGpuContext`)

`Dom/Core/GpuCanvas.cs` (API), `Dom/Paint/Painter.GpuCanvas.cs` (paint), hooks in `MediaElements.cs` (`ICanvasSurface`
default members, size reflection), `Painter.cs` (the surface case, `BeforePaint` in `CheckLiveContent`), `ImageRegistry.cs`
(`TextureCache.StampExternal`), `RenderTexture.cs` (`ContentVersion`). AGENTS.md "HTML DOM → GPU canvas" is the reference.

The DOM already showed one kind of GPU canvas — `BdvEngine.Web.WebApp`'s WebGL window canvas, through the internal
`ICanvasSurface`. The GPU canvas is the public, general form of that path:

- **Drawing buffer** = a `RenderTexture` sized by the canvas' `width` / `height` (property or attribute; the IDL setters now
  reflect to the attributes like Chrome's), reallocated and cleared on resize, row 0 = the bottom like a WebGL buffer.
  Or any texture via `setTexture` (render textures tracked, plain textures live, `TextureRows.TopDown` for image textures).
- **Paint**: one image instance in the canvas' content box, textured with the drawing buffer — so z-order, opacity, transforms,
  filters, blend modes, clips and border-radius are the DOM's ordinary machinery, identical to a 2D canvas showing the same
  pixels (the gate proves it pixel for pixel in 16 cases). `object-fit` / `object-position` apply (they did not on the WebApp
  surface before). 1:1 on whole device pixels → `texelFetch`; scaled → bilinear (no mips: Chrome's compositor samples a WebGL
  canvas without them); `alpha: false` = an opaque black quad under the texture.
- **Change tracking**: the DOM treats foreign textures as volatile (stamp −1: drawn live, never kept in a cached layer).
  The canvas gives its texture a content stamp that follows `RenderTexture.ContentVersion` (bumped by `FullscreenPass.Draw`,
  `Clear`, `Resize`, `MarkChanged`, `present()`), refreshed every DOM frame before paint: a cached opacity / filter layer holding
  the canvas stays cached while the content is unchanged and is redrawn the frame it changes.
- **Conversions** (GPU, only when the content changes): straight alpha (`premultipliedAlpha: false`) and a float texture shown
  through an `Rgba8` canvas go through one 8-bit copy, clamped and rounded exactly as an RGBA8 drawing buffer would hold them.
  A float drawing buffer (`format: Rgba16f`) is sampled as float (Chrome's `drawingBufferStorage(RGBA16F)`).
- **Reverse**: `snapshot()` / `toDataURL()` / `ctx2d.drawImage(gpuCanvas)` read back once (blocking).

**Acceptance on MOTHLIGHT** (a scratch copy of the gfx port with `Content/Fx/GpuCanvas.cs` calling `getGpuContext()`
instead of reading the drawing buffer back, run through `scripts/port/gfx/kpair.mjs` against the TS game in Chrome): fx-lab
smoke 0.058, the fx view (calm) 2.973, the apparition gallery (6 GPU canvases) 5.895 mean |Δ| — exactly the readback path's
numbers; the demon face through the GPU canvas == through the readback path, max |Δ| 0 (on the same engine). The game's
residual differences are its own (grain seeds, a frame offset main shows too), not the canvas path.

## 2. The "~0.8 ms per stand-alone pass" on WebGPU

The report: MOTHLIGHT's gfx bench rendered each effect 12× back to back into its canvas, then a 1-pixel blocking readback,
wall / 12 — fx pass 1.06 ms on WebGPU against 0.23 on GL and 0.15–0.21 in Chrome.

Measured (`sketches/gpu_pass_latency.cs`, M4, 960×540 RGBA8, 22 simplex-noise octaves, wall / R, medians; Chrome =
`mothlight/scripts/port/dom-gpu/chrome_passes.mjs`, the same shader in WebGL2):

| | WebGPU before | WebGPU after | GL | Chrome |
|---|---|---|---|---|
| R = 12 passes into ONE target (the bench's method) | 1.00–1.24 | **0.16–0.22** | 0.17 | 0.10 |
| … the GPU's own span for those 12 (Metal command buffers) | 14.9 (30 cbs) | **4.2** (5 cbs) | — | — |
| R = 48 passes into 48 different targets | 0.93–0.96 | 0.93 | 0.95 | 0.91 |
| … GPU span of 12 into 12 targets, per render | 1.0 | 1.0 | — | — |
| R = 48 flat passes (bandwidth only), different targets | 0.09–0.14 | 0.09 | 0.07 | 0.05 |
| 1-pixel draw + blocking readback | 1.45–1.53 | **0.53–0.64** | 0.58 | 0.40 |
| CPU to record one pass | 0.003 | 0.001–0.004 | 0.008 | — |
| submits per frame (1 pass a frame) | 1 | 1 | — | — |

MOTHLIGHT's own bench (`scripts/port/gfx` harness: 12 renders + 1-pixel readback, wall / 12, in the running game with the
fx-lab view; ms per render), WebGPU without → with merged passes, and GL, same run:

| | WebGPU before | WebGPU after | GL | Chrome (gfx report) |
|---|---|---|---|---|
| fx layer 960×540, smoke .41 | 0.97 | **0.39** | 0.38 | 0.15–0.21 |
| fx layer, smoke .78 + dark + heal + red | 1.71 | **0.64** | 0.63 | — |
| fx layer, 12 different targets | 1.10 | 1.11 | 1.07 | — |
| demon face 1520×855 (scene + bloom chain) | 12.97 | 12.96 | 15.71 | 12.1 |
| smoke 1520×855 | 0.89 | 0.88 | 0.73 | 0.6 |

(The remaining gap to Chrome on the fx rows is the harness: the C# run renders the fx-lab view's 24 tiles meanwhile, Chrome's
renders a list view; on equal terms — `chrome_passes.mjs` vs `gpu_pass_latency.cs` — a real pass costs the same.)

What it was **not**: a submit, fence or encoder per pass (one submission per frame, 1–13 µs of CPU per pass), pipeline or bind
group creation (cached), or shader codegen (with distinct targets the same shader costs the same on all three).

What it **was**: GL drivers and ANGLE record framebuffer binds lazily and turn a clear after draws into a clear inside the
render pass, so N passes into one target are ONE render pass; Apple's tile GPU then shades only the last opaque draw of every
pixel (hidden-surface removal). The bench's 12 renders cost one on GL and in Chrome. RhiGl ended the render pass at every bind
(every `FullscreenPass.Draw` saves and restores the framebuffer), so it paid all 12 — the Metal command-buffer timeline showed
12 serial ~1.3 ms passes. The true cost of the pass (different targets) was always the same on WebGPU, GL and Chrome.

Fixes (`Graphics/Rhi/Engine/RhiGl.PassMerge.cs`, `RhiGl.cs`, `RhiGl.Textures.cs`, `WebGpu/WgpuDevice.cs`):
- a render pass stays open across framebuffer binds ("detached") and ends only when something else is recorded (a draw or
  clear into another target, a copy, blit, mip, readback, query, submit); binding its framebuffer back resumes it;
- a whole-target colour clear after draws into the open pass's target is a clear quad inside the pass
  (`RhiMipmaps.ClearQuad`, already used for scissored clears); depth / stencil clears keep the load op;
- blocking readbacks (`Wait` of a buffer map) poll without blocking — 1 ms spin, then 50 µs naps — instead of wgpu-hal's
  Metal wait, which sleeps in 1 ms steps.

`BDV_WEBGPU_PASSMERGE=0` restores a pass per bind; `BDV_WEBGPU_PRECISE_WAIT=0` the blocking wait. Counters:
`Gfx.Rhi.MergedClears`, `Gfx.Rhi.ResumedPasses`. What stays: ~0.02–0.04 ms per separate render pass over GL / Chrome on
bandwidth-only passes (wgpu-native 29 gives every pass its own Metal command buffer plus "Pre Pass" / "Transit" ones —
docs/native/gputimeline.md), and ~0.15–0.25 ms more per blocking readback than Chrome (two submissions + a staging map).

For a frame that renders the fx layer once, the native cost is the true pass cost — the same as Chrome's — and showing it
costs nothing extra (the readback path it replaces read 2 MB back and uploaded it again every frame).

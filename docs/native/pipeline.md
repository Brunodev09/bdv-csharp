# Native frame pipeline: frame graph, MSAA, camera passes, scene grab, fused post, render targets, reflections

The native 3D stack's frame, declared as a graph: the world pass on a multisampled HDR target, camera passes (an FX
layer reading the scene, a first-person view model with its own projection), a scene colour / depth grab for materials,
a post chain fused into as few full-screen passes as its effects allow (bloom on compute shaders), planar reflections,
and render-to-texture into 2D, 2D-array and 3D targets with sync and async readback. three.js r186 (MALLEUS's
`gfx/renderer.ts`: EffectComposer, RenderPass ×3, UnrealBloomPass, ShaderPass, FXAA, Reflector, WebGL3DRenderTarget
bakes) set the quality bar; the design is a native engine's: declared passes and resources, transient targets aliased
by lifetime, compute where it wins, fusion instead of ping-pong.

Code: `src/BdvEngine/Graphics/Pipeline/` (`RenderGraph.cs`, `RenderPipeline.cs`, `PostEffects.cs`, `BloomEffect.cs`,
`SceneTextures.cs`, `PlanarReflection.cs`, `RenderTarget.cs`, `VolumeBake.cs`), the renderer hooks in
`Core/MeshRenderer.Pipeline.cs` (+ a few `[pipeline]` lines in `Core/MeshRenderer.cs`), `Graphics/Rhi/Engine/RhiGl.Pipeline.cs`.
Gate: `dotnet run tools/check_pipeline.cs` (both backends, three.js references, cost table). Sketch:
`sketches/pipeline_test.cs --mode composer|viewmodel|soft|ripple|mirror|volume|targets|dread|vmlit`.

## Turning it on

```csharp
var rp = w.Environment.Pipeline;      // RenderPipelineSettings — off by default: the classic path renders unchanged
rp.Enabled = true;
rp.Msaa = 4;                          // 0/1 off, 2, 4, 8 — rounded down to the device (Apple M-series: 4 on both backends)
rp.RenderScale = 1f;                  // dynamic resolution: the scene at a fraction of the framebuffer, upscaled by post
                                      // (from several frames instead of one: TaaEffect.Upscale, postfx2.md §6b)
rp.OpaqueGrab = false;                // grab the opaque world for refractive materials in the world pass (below)
rp.TransparentAfterResolve = false;   // [wyrdmark-ocean] with MSAA: the transparent lane single-sampled after the resolve (below)
rp.ClearColor = null;                 // null = the environment's Sky
```

With no post effects the frame ends with the environment's `PostFx` tone mapping (`Tonemap`, `Exposure`, `SrgbOutput`
/ `Gamma`). `rp.Stats` holds the last frame's numbers (below).

## A frame

1. **World pass** — the camera's `LayerMask` (default layer 0), into the scene target (Rgba16f + Depth32F, `Msaa`
   samples). Inside it, after the shadow passes and before anything is drawn: the visible **planar reflections**
   (sharing those shadow maps and lights). Between the opaque and transparent lanes: the **opaque grab** when asked.
   The scene target is cleared only then — by the load op of the pass that draws the world, after the shadow and
   reflection passes — so on WebGPU no clear-only pass runs and the target is never reloaded (≈ 20 % of the mirror
   scene's GPU time; `BDV_PIPE_EARLYCLEAR=1` restores the early clear for A/B).
2. **Scene grab** — when a camera pass reads the scene, or a post effect reads depth: the world (transparent surfaces
   included) resolved into `SceneTextures.Color / Depth`.
3. **Camera passes** — in order, drawing their layers over the world's image. They reuse the world pass's selected
   lights and its shadow maps (no light walk, no shadow pass, no GPU-scene churn) and skip, in their scene walk, every
   subtree that holds none of their layers (the world walk records each subtree's layer union).
4. **Resolve** — the MSAA scene into a single-sampled HDR image (when `Msaa` > 1).
5. **Post** — the chain's producers (bloom: compute on WebGPU) and its fused passes; the last one writes the window.

All of it is one `RenderGraph` per frame: passes declare what they read and write; the graph culls passes nothing reads
(a bloom at weight 0, a grab no one samples), gives each transient texture a lifetime and maps transients onto a pool of
physical textures — a texture whose last reader has run is reused by the next transient of the same description (the
bloom's level textures, post intermediates, the MSAA resolve). Steady state allocates nothing; physical textures unused
for 8 frames are released (resizes, quality switches). Declaring, culling and allocating a frame allocates nothing on the heap.

## Layers and camera passes

```csharp
obj.Object.Layers = 1u << 2;                          // SimObject.Layers: bit i = layer i (default 1 = layer 0); not inherited
obj.Object.SetLayersRecursive(1u << 1);               // a whole subtree (a held item)
w.Camera.LayerMask = 1;                                // what the world pass draws (three: camera.layers)

rp.AddPass(new CameraPass("fx", layers: 1u << 2) { ReadsScene = true });               // soft particles, refraction
rp.AddPass(new CameraPass("viewmodel", layers: 1u << 1)
    { FieldOfView = 58, Near = 0.01f, Far = 8, ClearDepth = true });                 // never clips into walls
rp.AddPass(new CameraPass("map", layers: 1u << 4) { Camera = topDownCam });           // any camera
```

`CameraPass`: `Layers`, `Camera` (null = the world camera with `FieldOfView` / `Near` / `Far` overrides, 0 = keep),
`ClearDepth`, `ReadsScene`, `Enabled`. Lights light every layer (three's `light.layers.enableAll()`, what MALLEUS does);
a camera pass's lights and shadows are the world pass's. `Scene.Overlay` (the engine's older view-model layer) still
draws in the world pass.

[malleus-glue2] **State between passes.** Every camera pass (and every `MeshRenderer` render) starts from the engine
defaults of the per-material raw state — colour mask on, depth func LessEqual, no polygon offset, no alpha to coverage,
the add blend equation — and leaves them so: it never inherits what the previous renderer's last draw set. (The world
pass's skinned lane used to end on whatever its last material asked for; a colour-masked shadow-proxy body drawn last
made every opaque draw of the view-model pass write depth and no colour — MALLEUS REQUESTS #40/#70.) Gate:
`check_pipeline` "view-model pass after a colour-masked world draw" (`sketches/pipeline_test.cs --mode vmlit --maskleak`).

## Scene colour and depth for materials (the transmission hook)

`SceneTextures.Color` (linear HDR) and `SceneTextures.Depth` (window depth 0..1 of the world camera) are engine
`Texture`s with a stable identity: give them to a material once.

```csharp
var haze = Materials.Shader("heat_haze", SceneTextures.Glsl + @"
uniform float u_strength;
void main() {
    vec2 uv = bdvSceneUv() + vec2(sin(v_worldPos.y * 9.0 + u_time * 4.0), 0.0) * u_strength;
    float a = bdvSoftFade(v_viewDepth, 0.5);                    // soft against the scene behind
    fragColor = vec4(bdvSceneColor(uv) * a, a);
}", blend: BlendMode.Alpha)
    .Set("u_sceneColor", SceneTextures.Color).Set("u_sceneDepth", SceneTextures.Depth).Set("u_strength", 0.004f);
haze.CustomBlend = new BlendState(BlendFactor.One, BlendFactor.OneMinusSrcAlpha);   // premultiplied
```

- `SceneTextures.Glsl` declares `u_sceneColor`, `u_sceneDepth`, `u_sceneInfo`, `u_sceneDepthProj` and the helpers
  `bdvSceneUv()`, `bdvSceneColor(uv)`, `bdvSceneDepth(uv)`, `bdvViewDistance(depth)`, `bdvSoftFade(fragDistance, softness)`.
  `u_sceneInfo` (1/w, 1/h, valid, log2 w) and `u_sceneDepthProj` are set on every MeshShader program automatically
  (`MeshShader.SetOutput`); `valid` is 1 only inside the passes where the grab holds this frame's scene, so a material
  can fall back (`bdvSoftFade` returns 1 when it is 0). `bdvSceneColor(uv)` reads level 0 explicitly (the grab may carry a
  mip chain for refraction).
- **When it holds what**: in the world pass's transparent lane, the opaque world (`rp.OpaqueGrab = true`) — glass,
  water and **the physical model's transmission** refract what is behind them, never themselves; in a `CameraPass` with
  `ReadsScene`, the whole world pass; in post effects, the world's depth.
- **[integration] One opaque capture.** With `OpaqueGrab` on, the transmissive materials (docs/native/materials.md §2.2)
  refract this same capture — the renderer no longer takes its own grab next to it — and its mip chain is built only when a
  refracting material reads blurred levels. The grab is skipped altogether in a frame where nothing reads it (no
  transmissive draw, no transparent material holding `SceneTextures.Color` / `Depth`). `SceneCaptureStats` (pipeline grabs,
  own grabs, mip chains, skipped) counts them; check_samplers proves one capture per frame for glass + a haze card and the
  same picture from either capture.
- Depth → distance works for any projection: `view distance = −(p.y − n·p.w) / (n·p.z − p.x)` with `n = 2·depth − 1`
  and `p = (M33, M43, M34, M44)` of the projection (`SceneTextures.DepthProj`).
- **`TransparentAfterResolve`** `[wyrdmark-ocean]` (with MSAA, no camera passes): between its opaque and transparent lanes
  the world pass resolves the multisampled colour and reduces the depth to single-sampled (sample 0), then draws the
  transparent lane (and particles, billboards, overlays) single-sampled into the resolved image over that depth; the
  frame's resolve pass is then skipped. The opaque grab becomes two plain copies instead of ending, storing and reloading
  the multisampled pass, and the transparent lane's wide heavy surfaces shade and blend once per pixel: the engine ocean
  at 1600×900, 4× MSAA costs ~40 % less (docs/native/ocean.md). Transparent edges are not multisampled.
  Order between the lanes: the resolve → the opaque grab (plain copies of the resolved colour and depth) → the
  after-opaque effects (GTAO composites onto the resolved colour: its factor is per pixel, so this is
  the multisampled path's picture) → the transparent lane. The froxel fog runs before the world pass draws (BeforeDraw) and
  TAA's jitter is in the projection, so both are unchanged. check_ocean "tar" proves it with TAA + GTAO + froxel fog on both
  backends (the same picture as the multisampled path; GTAO's effect the same).
- MSAA: the grab is the resolve (colour averaged, depth from sample 0, like WebGL's blit). Without MSAA it is a copy, so
  soft particles and refraction work at `Msaa = 0` too (three needs a multisampled target for this).

## The post chain: fused effects

```csharp
var post = rp.Post;                                      // PostChain
post.Add(new BloomEffect { Strength = 0.32f, Radius = 0.6f, Threshold = 0.92f, MaxLuminance = 6, AntiFlicker = true });
var warp = post.Add(new ShaderEffect("warp", EffectStage.Distort, @"
    uniform float $amount;
    vec2 $distort(vec2 uv) { vec2 c = uv - 0.5; return uv + c * $amount * sin(u_time * 1.3 + length(c) * 6.0); }"));
post.Add(new ChromaticAberrationEffect { Amount = 0.002f });
post.Add(new ShaderEffect("dread", EffectStage.Color, dreadGlsl)).Set("vignette", 0.55f).Set("tunnel", 0.2f);
post.Add(new GradeEffect { Saturation = 0.9f, Contrast = 1.06f });
post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
var fxaa = post.Add(new FxaaEffect());                   // with Msaa 0
warp.Set("amount", dread * 0.03f);                       // per frame: a uniform, no allocation
warp.Weight = 0.5f;                                      // blend with its input; 0 = skipped inside the pass
fxaa.Enabled = false;                                    // structural: programs are cached per structure (no recompiles after the first)
```

An effect is a GLSL snippet of one of three kinds — what it reads decides what it can fuse with:

| `EffectStage` | snippet | reads |
|---|---|---|
| `Color` | `vec3 $apply(vec3 c, vec2 uv)` | its input at the pixel (grade, tonemap, vignette, tunnel, fade, grain, bloom composite) |
| `Distort` | `vec2 $distort(vec2 uv)` | its input at a moved coordinate (warp, melt, shake) |
| `Gather` | `vec3 $gather(vec2 uv)` | its input around the pixel through `bdvInput(uv)` (FXAA, chromatic split, blur, sharpen) |

Consecutive effects run as ONE full-screen pass while the pass has the shape `Distort* Gather? (Color | Distort)*`: a new
pass starts only where an effect would have to read the previous effect's output at other pixels (a second Gather, or a
Gather after colour work). Inside a pass the chain keeps sequential semantics exactly — distortions compose in pass
order (the last one moves the coordinate first), a Gather's reads go through the distortions before it, colour effects
see the coordinate their pass would have seen. The gate's MALLEUS-shaped stack — the warp, one gather (chromatic split
+ edge blur + sharpen), bloom, five dread layers (vignette, tunnel, red edge, grain, fade), the grade, AgX + sRGB and the
reality-tear melt over the graded image — is ONE full-screen pass, FXAA a second: twelve effects, two passes (MALLEUS
hand-fused the same work into its grade shader; here any chain of separate effects gets it). The composer gate's chain
in three.js's order (bloom, warp, split, dread, output, FXAA) is three passes where three.js runs six plus the bloom's
composite and copy-back.

- `$` is the effect's own prefix (`e3_`): its uniforms and functions never collide; an effect may appear twice.
  `ShaderEffect.Set(name, …)` takes the name without `$`.
- Built-ins every snippet may use: `u_time`, `u_resolution` (output px), `u_texel` (1 / input size), `u_aspect`,
  `bdvInput(uv)`, `bdvInputLod(uv, lod)`, `bdvLuma(c)`, `bdvHash(p)`; with `UsesDepth`: `bdvDepth(uv)`,
  `bdvViewDistance(depth)`. `u_sceneDepth` is the world pass's depth.
- `Display` / `OutputsDisplay`: after a display-referred effect (`ToneMapEffect`, FXAA) intermediates are 8-bit.
- Built-in effects: `BloomEffect`, `ToneMapEffect` (exposure, three r186's curves — AgX, ACES filmic, Neutral, Reinhard,
  Cineon — and the sRGB / gamma encode), `GradeEffect` (exposure trim, saturation, power contrast around mid-grey, tint,
  split toning), `VignetteEffect`, `ChromaticAberrationEffect`, `GrainEffect`, `FadeEffect`, `SharpenEffect`, `FxaaEffect`
  (three's FXAA quality: luminance neighbourhood, edge search 1/1.5/2/2/2/4 + 8-texel guess, subpixel blend).
- Porting a three.js `ShaderPass`: its `main` body becomes the stage function (`texture2D(tDiffuse, uv)` →
  `bdvInput(uv)`, `vUv` → `uv`), its uniforms get `$`.

### Bloom

`BloomEffect`: three's UnrealBloomPass look — luminosity threshold with a smooth ramp, five Gaussian levels (kernel radii
6/10/14/18/22, σ = radius / 3) from half resolution (`Resolution`), recombined with `3 · Strength · mix(f, 1.2 − f, Radius)`
per level (f = 1, .8, .6, .4, .2) and per-level `Tints`. On WebGPU each level is two compute dispatches: a row and a
column pass that load their line plus the kernel's halo into workgroup memory once and convolve from there; the first
row pass extracts the bright parts straight from the scene (no bright-pass texture). On GL: the same arithmetic in
fragment passes. The recombination is a `Color` stage fused into the next post pass. `FromScene` (default) blooms the
scene, so the composite can sit anywhere in the chain without a pass break. `NanGuard`, `MaxLuminance` (soft cap) and
`AntiFlicker` (four taps) are MALLEUS's bright-pass guards as options.

**[malleus-environment] `ExtraSource` / `ExtraTint`**: extra light added to the scene in the bright-pass extraction
(`FromScene`), before the threshold — a producer earlier in the chain hands its texture over every frame in its `Produce`
(`bloom.ExtraSource = myTex; bloom.ExtraTint = k;`, `RgTexture.None` = none; any resolution, sampled bilinearly). It is
how god rays bloom like three's composer (rays composited before UnrealBloomPass) WITHOUT reading the chain: with
`FromScene = false` the chain must be materialised at the bloom's place — a pass break, one more full-screen RGBA16F
write + read. Both bright-pass paths take it (the WebGPU compute row pass: binding 4 + `p.extra`; the GL fragment pass:
`u_extra` / `u_extraTint`). MALLEUS: `Rend.SetGodRays` + `Rend.GodRaysFeedBloom` (default true; `--rays-split` for A/B).

### Periphery blur `[malleus-dreadlook]`

`PeripheryBlurEffect` (Graphics/Pipeline/PeripheryBlurEffect.cs): the edges of the frame out of focus — tunnel vision, a cheap
peripheral depth of field, a frosted frame. A soft copy of the scene is made by the bloom's own pyramid (`BloomPasses`, the same
WebGPU compute row / column kernels or GL fragment passes) run with no threshold (`Threshold 0`, the NaN guard and a soft cap of 8
kept, four-tap first level) from `Resolution` of the frame (0.25: σ ≈ 8 frame pixels at the first level, twice that at the
second), and a `Color` stage blends it over the picture with a radial mask `Amount · smoothstep(Inner, Inner + Width, r)`,
r = 0.85 · |(uv − ½) · (1 + Stretch · (aspect − 1), 1)|; `Wide` blends toward the second level. It reads the scene, so it fuses
with no pass break: one texture read a pixel (two with `Wide`), where a 16-tap gather over the edges cost MALLEUS ~1 ms GPU at
dread 80. `Amount` 0 (or `Weight` 0): no passes, the composite skipped. `BloomPasses(fx, name)` takes a name so a second pyramid's
passes and GPU timings are its own. Gate: `--playtest dreadlook --dlparts focus` (MALLEUS) — the periphery's local contrast with
the blur on vs off, the centre untouched, and the post pass's GPU ms.

### Your own producer (multi-pass effects: god rays, blur pyramids)

Subclass `PostEffect`, return true from `IsProducer`, declare graph passes in `Produce(PostContext ctx, RgTexture input)`
(`ctx.RenderGraph.Add(pass)`; transients from `RgBuilder.Create`), list what your composite samples in
`DeclareReads(RgBuilder)` and bind it in `Bind(EffectBinder)` with `b.Texture("rays", handle)`. A raster pass draws a
`FullscreenPass` into a graph texture with `ctx.Draw(pass, target)` after `pass.SetTexture("src", ctx, input)`.

## Planar reflections

```csharp
var mirror = w.Add(mesh, PlanarReflection.SurfaceMaterial("hand_mirror")).At(…);   // the surface: local XY plane, +Z faces the viewer
mirror.Object.AddComponent(new PlanarReflection { Tint = new(0.72f, 0.70f, 0.65f), Msaa = 4, ExtraLayers = 1u << 5 });
```

- Rendered inside the world pass (after its shadow passes, sharing their maps and lights), only when the mirror is in
  view and faces the camera, from the camera mirrored in the plane with an **oblique near plane** on the surface
  (Lengyel, in the engine's −w ≤ z ≤ w clip space) pushed `ClipBias` metres behind it.
- **Fitted to the footprint**: the projection is cropped to the mirror's screen bounds and the target is sized to them
  (`ResolutionScale` reflection pixels per screen pixel, `MaxResolution` cap; targets grow in 64-pixel steps and are
  rendered in a corner, so a moving mirror never reallocates). A hand mirror costs a hand mirror's pixels; a wall mirror
  gets 1:1 detail. `FixedResolution = 384` reproduces three's fixed `textureWidth` behaviour exactly.
- `ExtraLayers`: layers only reflections see (MALLEUS's true forms on `MIRROR_LAYER`). The node holding the component is
  hidden in its own reflection.
- `Texture` + `TextureMatrixColumns` for your own surface shader (`textureProj(tex, vec4(dot(c0, p), dot(c1, p), …))`);
  the built-in material overlays `Tint` like three's Reflector.

## Render targets, bakes, readback

```csharp
var portrait = new RenderTarget("portrait", 256, 256, msaa: 4);                       // colour Rgba16f + sampleable depth
portrait.Render(w.Scene, cam, w.Environment);                                          // now; own walk, own lights
var probes = new RenderTarget("probes", 64, 64, layers: 6, kind: RenderTargetKind.Array2D, depth: false);
probes.Render(scene, faceCam[i], env, layer: i, layerMask: 1);
var lut = new RenderTarget("lut", 32, 32, layers: 32, kind: RenderTargetKind.Volume3D, depth: false);
lut.Draw(gradePass.Set("u_z", (z + 0.5f) / 32), z);                                    // a full-screen pass into a slice

var noise = new VolumeBake("cloud_shape", 128, 128, 128, "vec4 bake(vec3 p) { … }", VolumeFormat.Rgba8)
    .Set("u_freq", 4f);
if (!noise.Done) noise.Step(16);                                                       // or noise.Run(): everything now
material.Set("u_shape", noise.Texture);                                                // sampler3D

var req = portrait.ReadPixelsAsync(reuse: req);   // no stall …
if (req.Poll()) Use(req.Data);                    // … a frame or two later
float[] now = portrait.ReadPixels();              // blocking (tests, tools)
```

- `RenderTarget`: `Texture2D` / `Array2D` / `Volume3D`, `Rgba8` / `Rgba16f` / `Rgba32f`, optional depth (a sampleable
  `Depth` texture for 2D), MSAA resolved after each render, `ClearColor`. Colour is linear. GL renders into array layers
  and 3D slices directly; WebGPU renders array layers directly and 3D slices through a 2D image copied into the slice
  (WebGPU has no 2D views of 3D textures).
  [integration] The name is three's too (WebGLRenderTarget's base, the type of `LightShadow.map`): tsnet maps three's
  `RenderTarget` to the port's `BdvEngine.Three.WebGLRenderTarget` (`tools/tsnet/src/clr.ts` RENAMES); the lookup had fallen
  through to this class and broke the tsnet build of nova-roma (`env.ts`: CS0030).
- `VolumeBake`: a function of position into a 3D texture or a 2D array. WebGPU: ONE compute dispatch (GLSL 450 compiled
  to SPIR-V, 4×4×4 groups writing the volume through a storage view; `Step(n)` dispatches a range of slices). GL: a
  fragment pass per slice into the slice itself. Parameters from `Set` are visible to the GLSL by name. `ReadSlice(z)`.
- `GpuReadbackRequest` (`RenderTarget.ReadPixelsAsync`): WebGPU copies into a mapped staging buffer (mapped once the
  copy's command buffer is submitted), GL reads into a pixel-pack buffer behind a fence. Never waits; reusable.

## Stats

`rp.Stats` (`PipelineStats`, allocation-free): per executed pass name, kind (Raster / Compute / Transfer), CPU ms and
(with `GpuTiming`) GPU ms; `FrameCpuMs`; `FrameGpuMs` (with `FrameGpuTiming`: one timer around the whole frame);
`TargetBytes` (graph pool), `UnaliasedBytes` (what the frame's transients would need without aliasing), `GrabBytes`,
`ReflectionBytes`, `TotalBytes`; `Declared` / `PassCount` / `FusedPasses`; `Msaa` (effective). `ToString()` is JSON.
`BDV_PIPE_PROF=1` prints the fused passes' bind / setup / draw CPU split; `BDV_PIPE_ALLOC=1` the bytes any pass allocated.

## Measured

`tools/check_pipeline.cs` on an M4 (macOS, wgpu-native 29 on Metal / Apple's OpenGL 4.1), the machine shared with
five other agents (perf: medians of 150 frames, min of two interleaved rounds).

**Parity with three.js r186 in Chrome** (800×450, dpr 1, the same geometry, colours and passes; mean |Δ| per channel
0–255 / peak; WebGPU and GL alike, GL == WebGPU within 0.003):

| scene | three.js | mean / peak |
|---|---|---|
| composer: bloom + warp + chromatic split + dread + AgX output + FXAA | EffectComposer, UnrealBloomPass, 3 ShaderPasses, OutputPass, FXAA | 0.22 / 52 |
| the same on a 4× MSAA scene | `samples: 4` | 0.21 / 2 |
| view-model pass (FOV 58, near 0.01, depth cleared) | second RenderPass through a child camera | 0.000 / 16 |
| soft particles (FX layer, resolved depth) | MALLEUS's FxPass + GLSL_SOFT | 0.000 / 1 |
| refraction ripple (FX layer, scene colour) | MALLEUS's air_ripple | 0.000 / 31 |
| planar mirror (`FixedResolution = 384`) | Reflector, 384², clipBias 0.003 | 0.000 / 1 |
| 16³ volume bake (+ Data3DTexture, 2D bake) | WebGL3DRenderTarget slices | 0.021 / 1 |

The composer's 0.22: the bloom sums its Gaussian taps exactly where three merges tap pairs into bilinear fetches, and
the fused passes sample the scene once at the composed coordinate where three's ShaderPasses resample half-float
intermediates.

**Cost against Chrome** (1600×900; GPU = the frame's rendering — Chrome: a timer query around `composer.render()`,
native: one timer around the pipeline; CPU = every thread of every process per frame — Chrome's browser, GPU and
renderer processes, the native process; MB = render-target memory — every target Chrome's frame bound as WebGL
allocates it, the native graph pool + grab + reflections):

| scene | Chrome GPU / CPU / MB | native WebGPU | native GL |
|---|---|---|---|
| composer (bloom + 4 effects + FXAA) | 3.05 ms / 3.00 ms / 43.0 | **1.35 / 1.11 / 40.3** | 2.21 / 3.72 / 40.3 |
| view model, 4× MSAA | 4.82 / 2.53 / 153.8 | **0.88 / 0.56 / 76.9** | 1.81 / 4.07 / 76.9 |
| soft particles, 4× MSAA | 3.34 / 2.93 / 164.8 | **1.20 / 0.86 / 93.4** | 3.02 / 5.26 / 93.4 |
| refraction ripple, 4× MSAA | 3.30 / 2.89 / 164.8 | **1.20 / 0.97 / 93.4** | 3.14 / 5.26 / 93.4 |
| planar mirror (fitted, 289×236 at 4× MSAA) | 2.03 / 2.87 / 40.8 | **0.84 / 0.98 / 20.9** | 0.53 / 1.47 / 20.9 |

(Earlier rounds on the same machine: Chrome 3.1–6.5 ms GPU, native WebGPU 0.8–1.6 ms; the order never changed. GL's CPU
column is Apple's OpenGL driver: the WebGPU path is the primary one.)

Where it comes from: the bloom's ten levels are one compute pass (two dispatches per level from workgroup memory, no
bright-pass texture; the composer frame took 2.7 ms of GPU with ten separate compute passes, 1.3 ms with one); the
world target is cleared by its drawing pass's load op after the shadow / reflection passes (−20 % on the mirror scene); the composite, grade and
output fuse into the passes around them; MSAA targets exist once (three's composer gives both of its ping-pong targets
the multisampled colour and depth); the mirror renders its footprint, not a full view. Frame graph overhead: declaring,
culling and allocating a frame, plus its stats, is 0.005–0.04 ms of CPU (the gate's breakdown).

**Allocations**: the pipeline adds nothing per frame to the classic frame of the same scene on GL (composer, soft,
mirror) and on WebGPU (soft, mirror); the composer adds 72 B on WebGPU (`BDV_PIPE_ALLOC=1` prints any pass that
allocates). Fixed on the way, for every
frame of the engine: RhiGl's render-pass descriptors, attachment arrays and labels, the MSAA-resolve and depth-blit
descriptors, the feedback guard's attachment array and wgpu's pass wrappers are reused (the classic WebGPU frame went
from 306 to 114 B).

**Fusion**: the gate's six-effect three.js-order chain is 3 passes; the MALLEUS-shaped twelve-effect stack is 2.
**MSAA**: Apple M4 offers up to 4× on both backends (`Msaa = 8` renders 4×; 2× works on both).

## Merging with the shadows agent's cascades and point shadows (done in the integration)

`MeshRenderer.ImportFrame` (Core/MeshRenderer.Pipeline.cs) copies the world renderer's frame-wide light / shadow state
into a view renderer. With docs/native/shadows.md merged it must also take `_csm` (reference), the contents of
`_csmFrame` (or let FrameParams read `SharedFrame._csmFrame`), `_csmCount`, `_pointMaps` (reference), `_pointInfo[]`,
`_pointLights[]`, `_pointCount`, `_pointParams`; `Dispose` must skip `_csm` / `_pointMaps` when `_borrowedMaps`; and the
shadow block of `RenderRoot` becomes: skip `PrepareCascades` and everything between `ShadowTimingBegin` and
`ShadowTimingEnd` when `SharedFrame != null`, keep the `BindForReading` lines. [integration] All of it is in, plus the spot
array (`_spotMaps` is one `SpotShadowMaps`); the view renderer derives the same frame variant from the imported state, so
its programs are the world pass's (docs/native/materials.md §11). The overlay's frame now carries the probe, hemisphere
axis, scene colour and fog modes too.
**[malleus-kernel]** Under the pipeline the world pass keeps the scene's image-based light (`WorldEnvironment.Ibl`): the
probe was dropped while `ForceHdr` was set (docs/native/materials.md §11).
GL time-elapsed queries don't nest: `PipelineStats.GpuTiming` / `FrameGpuTiming` and `ShadowStats.GpuTiming` should not
be on together (the shadow timer would open inside the world pass's timer); measure one or the other.

## RHI graveyard (deferred GPU destruction) — thread safety `[malleus-demons-b]`

GPU objects released mid-frame (buffers, textures, views, bind groups) are not destroyed at once: `RhiGl.Bury` puts them in a
graveyard emptied after the frame's submit, once the GPU can no longer be reading them. The graveyard is now swapped out
under a lock before it is emptied, and `Bury` takes the same lock: an object buried while the graveyard is being emptied
(re-entrantly from a `Dispose`, or from another thread) lands in the other list and is destroyed at the next submit. Before,
the `foreach` over the list could throw `InvalidOperationException: Collection was modified` inside `Submit` (seen in a
MALLEUS play test at load ≈ 60). No allocation per frame (two lists, swapped).

## [wyrdmark-perf-render] Post depth re-grab skipped when unchanged (2026-11-28)
After the transparent lane the post chain's depth grab copies the resolved depth again — unless nothing wrote it since the
opaque grab copied it (`GpuTexture.DepthWrites`: draws with depth writes into a pass it is attached to, clears, depth blits):
the grab already holds that depth. `BDV_REGRAB=1` keeps the copy; `FramePipeline.SkippedRegrabs` counts the skips.
`MeshRenderer.BeforeShadows`: a hook right before the world pass's shadow passes (the early froxel fog).

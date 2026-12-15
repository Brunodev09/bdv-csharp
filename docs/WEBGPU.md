# WebGPU backend (phase A: foundation · phase B wave 1: the engine's own render path · wave 2: three.js, the DOM, the 2D lane and the HUDs · wave 3: the editor, the performance architecture, device completeness · wave 4: the GL fallback, hosted presenting, the flip)

BdvEngine renders through OpenGL 4.1, which on macOS is Apple's deprecated translation layer over Metal: about
5–9 µs of main-thread CPU per draw in the games, all of it serial with the game (`docs/audits/performance.md`).
Phase A added a **native WebGPU backend** (wgpu-native on Metal — since the upgrade of §10 **v29.0.1.1 through bindings
generated from the WebGPU C API spec**; phase A itself ran on Silk.NET.WebGPU's ≈ 0.19), a thin **RHI** that runs
on WebGPU and on GL, an automatic **GLSL → WebGPU shader path**, and the measurements that justify going on.
**Phase B wave 1** (§8) puts the engine's NORMAL render path on it: World → MeshRenderer / PostProcess / Snapshot,
textures, meshes, render targets and every `Shader` now run on WebGPU through `Gfx.Ctx`, a GL-shaped context
implemented over the RHI (`RhiGl`). **Phase B wave 2** (§11) adds three.js's renderer (Delvehold, the TypeScript games
compiled by tsnet), the DOM / Canvas painters (HTML/CSS UIs) and the 2D lane + the engine's game UI (every game's HUD).
**Phase B wave 3** (§12) adds:
- the editor and the live host;
- the performance architecture (package 11): persistent GPU object data, GPU culling with indirect draws in the normal
  `MeshRenderer` path, cached static shadows, asynchronous submission;
- the remaining device work: stencil, MSAA, wireframe, GPU timer queries, base-instance draws.

§13 was the readiness report for making WebGPU the default. **Wave 4** (§14) did it:
- an automatic GL fallback when WebGPU can't start (probed before any window exists);
- zero-readback presenting for the editor host and the live host (the frame reaches the host's IOSurface on the GPU);
- hot reloads no longer leak GPU memory; no hidden GL context on WebGPU;
- **WebGPU is the default backend** (`GraphicsBackend.Auto`); `--gl` / `BDV_BACKEND=gl` / `GraphicsBackend.Gl` select OpenGL.

| | Command |
|---|---|
| Gate | `dotnet run tools/check_webgpu.cs` |
| GL vs WebGPU, coverage table | `dotnet run tools/check_backends.cs -- [--quick \| --scenes \| --gates \| --only a,b] [--pairs DIR] [--no-build] [--repeat-gl]` (rows include `tsnet:<game>` pages, §11) |
| Any gate on WebGPU | `BDV_GATE_BACKEND=webgpu dotnet run tools/check_x.cs` (or `-- --webgpu`) |
| Engine on WebGPU | the default (wave 4: `GraphicsBackend.Auto`, GL fallback); `--webgpu` / `BDV_BACKEND=webgpu` / `GraphicsBackend.WebGpu` insist (no fallback); `--gl` / `BDV_BACKEND=gl` / `GraphicsBackend.Gl` for OpenGL; `BDV_WEBGPU_RENDERER=phasea` = phase A's `RhiSceneRenderer` instead |
| Fallback gate | `dotnet run tools/check_fallback.cs`; force a failure: `BDV_WEBGPU_FORCE_FAIL=library\|adapter\|limits\|device\|surface\|window\|nobinary` or `BDV_WGPU_LIB=/nonexistent` (§14) |
| Resource picture test | `dotnet run sketches/webgpu_resources.cs -- [--webgpu] --shot x.png --size 1280x720 --offscreen --nostats --frames 12 --fixed-dt 0.016667` |
| Shader cache | `BDV_SHADER_CACHE=<dir>` / `off` (default `~/Library/Caches/BdvEngine/shaders`); `BDV_SHADER_LOG=1` logs each translation |
| Present capture | `--present-capture out.png [--present-capture-frame N]` (or `BDV_PRESENT_CAPTURE` / `_FRAME`): the exact image handed to the OS at present time, from a real window, on both backends |
| `--shot` PNGs | [malleus-environment] opaque on both backends (`PngWriter.Opaque`): the window is composited opaque (alpha mode Auto = Opaque on Metal; GL default framebuffer), so a scene's alpha (a sky dome writing alpha 0 as the god-ray mask) is no longer saved as transparent pixels |
| Picture test | `dotnet run sketches/webgpu_demo.cs -- [--webgpu \| --rhi gl \| --rhi webgpu] --shot x.png` |
| Benchmark | `dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode gpu --objects 50000` |
| RHI smoke test | `dotnet run sketches/webgpu_triangle.cs -- --backend gl\|webgpu --headless --shot x.png` |
| Probes | `dotnet run sketches/webgpu_test.cs -- --mode device \| layout \| storage \| translator \| naga \| shaders --corpus DIR` |
| Bindings | `dotnet run tools/wgpu_bindgen.cs [-- --check \| --abi-check]` (regenerate / verify the wgpu-native bindings, §10) |
| A TS game | `tools/tsnet/tsnet run ~/Desktop/Work/bdv-architect/netherreign [--gl] [host flags] -- --quick 1 --seed 7` (WebGPU by default; docs/TSNET.md §10) |
| Wave 2 knobs | `BDV_WEBGPU_MDI=0` (multi-draws as separate draws), `BDV_SHADERC_O=1` (shaderc -O; default -O0, §11), `BDV_DOM_NOLODSCALE=1` (`BDV_DOM_NOSTARTVAOS` is gone: base-instance draws, §12) |
| GL vs WebGPU benchmark | `dotnet run tools/bench_backends.cs -- [--rows a,b] [--rounds 3] [--dpr 2 \| --dprs 1,2] [--backends gl,webgpu] [--out table.md] [--png chart.png] [--env K=V]` (§12) |
| Editor / live host | `tools/bdv-editor <target>`, `tools/bdv-live <target>` (WebGPU by default; `-- --gl` or `BDV_BACKEND=gl` for OpenGL); `/status` → `presentPath`, `frameCpuMs`, `presentCpuMs`, `run.backend`; `BDV_HOSTED_TRACE=1` (§12, §14) |
| Wave 3 knobs | `BDV_WEBGPU_GPUSCENE=0`, `BDV_WEBGPU_SHADOWCACHE=0`, `BDV_WEBGPU_ASYNC=0` (`_DEPTH=1\|2`, `BDV_WEBGPU_ASYNC_FRAMEEND=0`), `BDV_WEBGPU_UPLOADARENA=0`, `BDV_CONST_ARRAYS=keep`, `BDV_WGPU_SHADER_CHECKS=full\|bounds\|none` (default bounds), `BDV_WEBGPU_GPUTIME=1` (GPU ms in the stats box), `BDV_GPUSCENE_LOG=1`, `BDV_DOM_NOBASEINSTANCE=1` (§12) |

---

## 1. What runs (phase A)

*(Phase A's state, kept for reference. Since phase B wave 1 the engine on WebGPU draws through its normal path — §8;
`RhiSceneRenderer` remains as `BDV_WEBGPU_RENDERER=phasea` and as the `--rhi` demo renderer.)*

- **Device.** `WgpuDevice.CreateHeadless()` / `WgpuDevice.Create(window)`: Apple M4, Metal backend, wgpu-native
  v29.0.1.1, 30–50 ms to create. Features enabled when the adapter has them (`EnabledFeatures`): `IndirectFirstInstance`,
  `Float32Filterable`, `RG11B10UfloatRenderable`, `Depth32FloatStencil8`, `TimestampQuery`, `ClipDistances` (not on
  M4/Metal), and the wgpu-native ones `VertexWritableStorage`, `MultiDrawIndirectCount` (not on Metal), `Immediates`
  (push constants), `AddressModeClampToBorder`; multi-draw-indirect needs no feature any more (wgpu ≥ 25 has it
  everywhere). The adapter's full limits are requested. A surface on the engine's Silk window (a CAMetalLayer installed
  on the NSWindow's content view; HWND / X11 / Wayland handled too), resize reconfigures it; headless = offscreen
  textures + readback.
- **The engine boots on WebGPU** (`--webgpu`): window without a GL context, the game ticks exactly as on GL,
  `RhiSceneRenderer` draws the scene with the engine's **own** surface shaders (lit / PBR / unlit, translated at
  startup in ~30 ms each) and the sun shadow map, `RhiImGui` draws the stats overlay, `--shot` / `--offscreen` /
  `--size` / `--exit-after` / `--fixed-dt` behave as on GL. Covered: static meshes (`MeshComponent`, `LodComponent`),
  up to 32 lights (sun + point + spot, both falloffs), sun shadows (legacy 3×3 and three.js PCF filters, normal bias),
  material colour / texture / normal / ORM / emissive / alpha maps, UV transforms, cutout, alpha and additive blending,
  sides and mirrored transforms, fog, ambient (flat, hemisphere, cube), toon bands, fake env reflections.
  Not yet: everything in §7.
- **GL resource host.** In WebGPU mode a hidden 16×16 GL context stays current: texture loaders, procedural painters,
  font atlases and any unported subsystem keep working unchanged, and `RhiTextureBridge` copies engine textures (all
  mips, sRGB flag, sampling options) to the device on first use. It is how phase B can migrate subsystem by subsystem.
- **The RHI on GL.** The same `RhiSceneRenderer` runs on the RHI's GL backend (`--rhi gl`) and reproduces the
  engine's own GL renderer **to within 1/255** on the demo scene — proof that the translated shaders, the std140
  uniform bridge and the GL backend are faithful.
- **A game on WebGPU**: Netherreign `--quick --seed 7 --webgpu` boots, simulates and draws its 555 static-mesh draws
  with lights and shadows; its terrain shader, instanced/custom-shader objects (18 skipped), texture arrays,
  battlemap post-fx and UI are phase B (`shots/webgpu/netherreign_compare.png`).

Screenshots: `~/Desktop/Work/bdv-architect/netherreign/shots/webgpu/` — `demo_compare.png` (engine GL / engine
WebGPU / RHI on GL / RHI on WebGPU: 1 differing pixel in 921,600 between engine GL and engine WebGPU),
`bench_plain_vs_gpu_driven.png`, `netherreign_compare.png`, `imgui_stats_webgpu.png`, `rhi_tri_{gl,webgpu}.png`.

## 2. The RHI (`src/BdvEngine/Graphics/Rhi/`)

WebGPU-shaped, deliberately thin: the objects are WebGPU's, so the WebGPU backend is a direct mapping and the GL
backend emulates.

| Object | API | WebGPU | GL 4.1 |
|---|---|---|---|
| `GpuDevice` | create*, `WriteBuffer`, `WriteTexture`, `Submit`, `ReadTexture` / `ReadBuffer` (blocking), `EndFrame(maxInFlight)`, `WaitIdle`, `Caps`, `ErrorCount` | device + queue; submission-index pacing (`wgpuDevicePoll`) | immediate uploads; fence ring |
| `GpuBuffer` | vertex / index / uniform / storage / indirect / copy / map | buffer | buffer object |
| `GpuTexture`, `GpuTextureView` | 2D, 2D array, cube, 3D; mips; render target; views of one mip/layer | texture + views | texture; a view = (texture, mip, layer) |
| `GpuSampler` | filters, address modes, LOD, compare, anisotropy | sampler | sampler object |
| `GpuShaderModule` | WGSL, SPIR-V or GLSL per stage | WGSL / SPIR-V (naga) | GLSL shader object |
| `GpuBindGroupLayout`, `GpuBindGroup`, `GpuPipelineLayout` | uniform / storage buffers (dynamic offsets), textures, samplers | 1:1 | (group, binding) → UBO binding points / texture units through each entry's `GlName`; a read-only storage entry with `GlTexels` (`BindGroupLayoutEntry.TexelStorage`) is the whole buffer as a buffer texture on a unit of its own |
| `GpuRenderPipeline`, `GpuComputePipeline` | vertex layouts (incl. stride-0 constant attributes), topology, cull, front face, depth/bias, blend, write masks | 1:1 | program + VAO + state block |
| `GpuCommandEncoder`, `GpuRenderPass`, `GpuComputePass` | passes, draws, indexed, indirect, multi-draw-indirect, viewport/scissor, copies | native encoders | recorded command list, replayed at `Submit` by a state-caching executor |
| `GpuRenderBundleEncoder`, `GpuRenderBundle` | pre-recorded draw streams | render bundles | recorded lists, replayed inline |
| `GpuSurface` + `GpuPresenter` | acquire / present; copy the GL-oriented back buffer to the swap chain | surface | default framebuffer, blit |

Helpers: `UniformRing` (per-frame uniform memory, lock-free appends, one upload per frame, dynamic offsets, rotates
buffers), `RhiHost` (window/headless loop for RHI programs, `--shot`), `RhiImGui`, `ThreadCpu` (per-thread CPU time).

**Conventions** — chosen so one renderer and the engine's GL-era shaders run unchanged on both backends:

1. **GL-in-memory images.** Row 0 is the bottom row on both backends. WebGPU vertex stages end with
   `gl_Position.y = -y; z = (z + w) / 2` (the translator appends it; WGSL calls `WgpuDevice.WgslClip`'s `bdv_clip`),
   and WebGPU pipelines flip `FrontFace`. Consequences, all GL-identical: `gl_FragCoord`, the sign of `dFdy` (the
   engine's cotangent-frame normal mapping and flat shading depend on it), viewport/scissor y from the bottom,
   render-target sampling, depth values (shadow compares), `ReadTexture` row order. Only presenting flips
   (`GpuPresenter`), so the engine renders into an offscreen back buffer and presents it (≈0.1 ms on M4).
2. **Binding model of translated programs** (phase B: one group per update frequency). Group 0 = the frame-frequency
   uniform blocks; group 1 = the material blocks, then the textures + samplers; group 2 = the object-frequency blocks
   (`u_model`, `u_normalMatrix`, `u_joints` …); group 3 = buffer textures as read-only storage buffers (only in the
   pipeline layout of programs that have one). Every block is a dynamic-offset uniform buffer (a window into
   `UniformRing`). A draw re-binds only the groups whose contents changed (`GpuGlslProgram.Bind`'s `bindEpoch`), and a
   uniform write that doesn't change the bytes doesn't dirty its block — so a run of objects with one material binds
   groups 0 and 1 once and only group 2 per draw. GL maps blocks / textures / buffer textures to binding points and
   units by name (`GlName`), unchanged. *(Phase A had all blocks in group 0, textures in 1, storage in 2.)*
3. **Lifetimes.** `Dispose` releases at once; submitted work keeps what it uses alive (wgpu tracks submissions, GL defers
   deletes). No frame-delayed delete queue. Transient per-frame memory goes through `UniformRing`.
4. **Threads.** Encoders and bundle encoders may be recorded on any thread (one per thread); `Submit` on the device's
   thread. The GL backend records anywhere and replays on the GL thread.
   [malleus-glue2] Releasing engine resources (`Mesh.Dispose`, textures, targets) is allowed from any thread on both
   backends: `GfxContext` queues a delete issued off the context's thread (the engine's main thread) and that thread
   deletes it at the start of the next frame (`DrainDeferredDeletes`). On GL a `glDelete*` off the GL thread segfaulted
   (MALLEUS REQUESTS #84); on WebGPU it mutated `RhiGl`'s name tables while the main thread drew (IndexOutOfRange in
   `BindVertexArray`, abort — `RhiGl` is single-threaded, see `CheckThread`). Gate: `check_gcstress` "meshes disposed from
   worker threads while frames render" (GL and `BDV_GATE_BACKEND=webgpu`).
5. **Capabilities, not backends.** Code branches on `Caps.Compute`, `Caps.IndirectFirstInstance`,
   `Caps.MultiDrawIndirect`, `Caps.FirstInstance`, never on the backend type. GL 4.1 has no compute/storage buffers;
   `firstInstance` in direct draws is emulated (instance-rate buffers re-pointed).

**Migration path (phase B).** The renderer moves onto the RHI one subsystem at a time while both backends stay alive:
`GpuGlslProgram` keeps GL's programming model (`SetUniform(name, value)`, sampler = texture unit, `SetUniformArray`,
values persist like program state), so `MeshShader.SetFrame/SetObject`, `SurfaceGlsl.BindMaterial` and the post-fx
shaders port by retargeting their `SetUniform` calls (an `IUniformTarget` shared by `Shader` and `GpuGlslProgram`),
not by rewriting them. `RhiSceneRenderer` is that port done once by hand for the static-mesh path.

## 3. Shaders: GLSL 410 → WebGPU, automatically

The engine and the games are full of GL-style GLSL: the surface shader generator (`SurfaceGlsl`, 9 variants), three.js
ShaderChunks assembled by `ProgramBuilder`, SurfaceHooks injected into the surface shader, `Materials.Shader` /
`GlslMeshShader` materials, game `MeshShader`s, post-fx, sprite/UI/DOM painters. They use loose uniforms, combined
samplers, implicit locations — none of which WebGPU has. Hand-porting is not an option (hundreds of programs, most
generated at runtime), so the path is automatic:

```
GL program (vertex + fragment GLSL 410)
  → shaderc preprocess (resolves #define / #ifdef, three's chunk variants)
  → GlslTranslator (C#, tokenizer + declaration parser):
       loose uniforms → std140 blocks BdvFrame / BdvMaterial / BdvObject (by UniformClassifier), shared by both stages,
         structs hoisted, initialisers kept as defaults
       sampler2D/Cube/Array/Shadow/isampler → texture + sampler pairs (set 1), uses → sampler2D(t, s);
         sampler arrays per element; functions taking samplers specialised per argument
       samplerBuffer / isamplerBuffer / usamplerBuffer → read-only std430 storage buffers (set 2), texelFetch(b, i) →
         b_data[i], textureSize(b) → int(b_data.length()) (see "Buffer textures" below)
       textureSize / texelFetch → samplerless forms; explicit locations; varyings matched by name; gl_PerVertex
         redeclared (no ClipDistance); gl_VertexID/InstanceID → Vulkan names; gl_PointSize dropped (warning)
       vertex epilogue (y flip + depth remap); naga layout workarounds (below)
     → Vulkan flavour (GLSL 450)  → shaderc → SPIR-V → wgpu (naga SPIR-V front end) → Metal
     → GL flavour (GLSL 410, SAME std140 blocks, combined samplers and samplerBuffers kept) → the RHI's GL backend
     → ProgramLayout: blocks (std140 offsets computed in C#, cross-checked against the SPIR-V), textures, storage
       buffers, inputs
  → GpuGlslProgram: GL-style SetUniform on top (CPU block copies, dirty tracking, ring upload, cached bind groups,
    constant vertex slots for attributes a mesh doesn't feed — GL's generic attribute values)
```

Why shaderc (glslang) and not naga's GLSL front end: glslang is the reference compiler and accepted everything; naga's
GLSL front end (also reachable through wgpu-native, tried on the same Vulkan flavour) fails on some of the corpus
(e.g. `Unknown function` on a SurfaceHook's helper). glslang's own "relaxed Vulkan rules" (loose uniforms →
`gl_DefaultUniformBlock`) are reachable too but give no control over block partitioning, and naga 0.19 rejects
combined image samplers anyway, so a source rewrite is needed regardless.

**Coverage.** The corpus is every program the GL backend links (`BDV_DUMP_GLSL=dir` records them) while running ~30
sketches and the four games: **195 programs**, of which **195/195 build WebGPU render pipelines** through the RHI (`webgpu_test --mode shaders`), **195/195 GL flavours compile and link on Apple GL** (`--mode shaders-gl`), and the std140 offsets computed in C# match the SPIR-V reflection for all 195. By origin: 110 three.js programs (ProgramBuilder: MeshStandard/Physical/Lambert/Toon/Basic/Sprite/Points/ShaderMaterial, PMREM, window copies), 31 game shaders (vfx, creatures), 21 SurfaceHook-injected surface shaders, 11 engine surface + depth variants (lit/PBR/unlit × static/instanced/skinned), 9 `GlslMeshShader`/`Materials.Shader` materials, 8 post-fx, sky, particles, billboards, SDF UI, sprites. Rendering (not just validation) is checked by the demo (engine GL vs engine WebGPU: 1 differing pixel in 921,600) and the layout read-back test.

**Automatic batching** (`Core/AutoBatchPlanner.cs`, `Core/MeshRenderer.Batching.cs`, `ProgramBuilder`'s batched
variants) added programs that read per-item data from a GL buffer texture (`uniform highp samplerBuffer bdvItems;`,
`texelFetch(bdvItems, b + k)` in the vertex stage, 4–11 texels per item). The gate's corpus (13 sketches, 100 programs)
has 32 of them; all translate since buffer textures became storage buffers: **100/100 WebGPU pipelines, 100/100 GL
flavours link, 100/100 C# layouts match the SPIR-V** (`check_webgpu` now runs that cross-check on the corpus too).

**Buffer textures** (`samplerBuffer`, `isamplerBuffer`, `usamplerBuffer`). WebGPU has no buffer textures; the
translator turns each into a read-only storage buffer of 16-byte texels:

| GL GLSL | Vulkan flavour (→ WebGPU) | GL flavour |
|---|---|---|
| `uniform samplerBuffer items;` | `layout(std430, set = 2, binding = k) readonly buffer items_buf { vec4 items_data[]; };` (`ivec4` / `uvec4` for the integer variants) | unchanged |
| `texelFetch(items, i)` | `items_data[i]` | unchanged |
| `textureSize(items)` | `int(items_data.length())` | unchanged |
| `f(items, ...)` with `vec4 f(samplerBuffer b, ...)` | `f_items_bdv(...)`: specialised per buffer, like sampler parameters | unchanged |

- `ProgramLayout.StorageBuffers`: name, GLSL type, element type (`vec4`/`ivec4`/`uvec4`, stride 16), stages, binding
  in group 2 (`ProgramLayout.StorageGroup`), and `GlTextureUnit` = `Textures.Count + k`, the unit the GL flavour's
  `samplerBuffer` reads. VS-declared ones first, one binding per name shared by both stages, texture bindings unchanged.
- `GpuGlslProgram.SetStorageBuffer(name, buffer, offset, size)` binds it by the sampler's GLSL name. WebGPU: a
  `ReadOnlyStorage` binding (visibility per stage, buffer usage `Storage`, offset aligned to
  `MinStorageBufferOffsetAlignment`); the RHI's GL backend: the same `GpuBuffer` as an RGBA32F / RGBA32I / RGBA32UI buffer
  texture (`GlTexelBuffer`), whole (GL 4.1 has no `glTexBufferRange`: offset must be 0). Unset ones read a 256-byte
  zero buffer. `SetUniform(name, unit)` on a buffer texture is a no-op (its GL unit comes from the layout).
- Assumptions/caveats: the texels are 4 × 32 bits (what every engine buffer texture uses: `Rgba32f`); an R32F/RG32F
  buffer texture would need a different element type. Out-of-range `texelFetch` returns 0 on GL; WebGPU's robust buffer
  access keeps it in bounds but the value is implementation-defined (a clamped index or 0) — callers must stay in range.
- Errors (reported, never mistranslated): arrays of buffer textures (`buffer-array`), buffer-texture parameters in the
  `Split`/`Combined` sampler-parameter modes (`buffer-param`), `texelFetch`/`textureSize` with other arities
  (`buffer-call`), any other use of the name (`buffer-expression`).
- Checked by `webgpu_test --mode translator` (4 built-in cases: vertex-stage `samplerBuffer`, integer variants +
  `textureSize` next to a texture, function parameters in both stages — each checked on the layout, both flavours (the
  GL one compiled by glslang), SPIR-V reflection, the C# layout cross-check and a WebGPU pipeline — plus the error
  cases) and `--mode storage` (values read back
  through a translated program: VS read, FS read through a function, `isamplerBuffer`, `textureSize`; both backends).
- **Phase B: batched draws on WebGPU need the storage buffer filled.** The pipelines build and the layouts agree, but
  nothing renders batches on WebGPU yet: the item data that `MeshRenderer.Batching` / `ThreeProgram` upload into the GL
  buffer texture (`ItemUnit` 15) must go into a `GpuBuffer` (usage `Storage`) bound with
  `SetStorageBuffer("bdvItems", ...)`; unset, every item reads zeros (degenerate matrices: nothing visible).

**What does not translate (or translates with a caveat)**, from the corpus:
- **Nothing in the corpus is untranslatable.** Semantic notes the translator reports (`TranslationIssue` codes, programs
  affected): `struct-padded` 95 and `uniform-array-padded` 72 (naga workarounds, no semantic change),
  `varying-unused` 28 (dropped VS outputs), `varying-unwritten` 10 (three's MeshBasic declares `vNormal` in the FS
  only: the VS now writes 0, as GL left it undefined), `point-size` 2 (three `PointsMaterial`: `gl_PointSize` dropped,
  points render 1 px — needs quad expansion), `instance-id-base` 1 (`gl_InstanceIndex` includes `firstInstance`).
- **Reported as errors if a future shader uses them** (none in the corpus): non-constant indexing of sampler arrays,
  1D / rect / multisampled samplers, arrays of buffer textures, arrays of 2-row matrices (`mat2[N]`) or 2-row matrices inside uniform
  structs, bool arrays inside uniform structs, whole-array use of a padded struct member, `gl_ClipDistance`,
  interface blocks between stages, multi-dimensional arrays, samplers inside structs, uniform struct constructors.

**naga / WebGPU traps found** (handled; re-measured on naga 29 — see the table after this list and §10):
- naga 0.19 **mis-lays out three std140 shapes in its Metal output, silently** (validation passes, values are wrong):
  arrays whose element is under 16 bytes (`float/int/vec2[N]` — every `u_light*` array), arrays of structs whose
  natural size isn't a multiple of 16 (three's `DirectionalLightShadow`, 24 vs 32 bytes) and 2-row matrices. The
  Vulkan flavour pads them (`vec4[N]` + `.x`/`.xy` at use sites, `float _bdvPad` members, `mat2` as `vec4[2]`);
  offsets and the GL flavour are unchanged. Found by drawing (the lit shader rendered without lights), now covered by
  `webgpu_test --mode layout` (13 shapes read back from the GPU, both backends) and the translator's render probes.
- naga rejects combined image samplers, `OpImage` on a sampled image (→ samplerless `textureSize/texelFetch`), the
  `ClipDistance` capability (→ redeclared `gl_PerVertex`), matrix vertex attributes (→ column inputs) and array/matrix
  varyings (→ one vector per location); a comparison sampler passed through a function parameter only works after
  inlining (→ functions taking samplers are specialised per global argument).
- A depth texture read by a plain `sampler2D` (the engine's shadow map) must be bound as unfilterable-float with a
  non-filtering sampler; `sampler2DShadow` (three) becomes a depth texture + comparison sampler.
- glslang rejects `sampler2D(t, s)` as a function argument ("sampler constructor must appear at point of use").

**naga 29 (wgpu-native v29.0.1.1) vs naga 0.19, both measured by `webgpu_test --mode naga`** (raw GLSL 450, no
translator; std140 values written by the CPU and read back from the GPU; through shaderc's SPIR-V, and on v29 also through
naga's own GLSL front end):

| Construct | 0.19, SPIR-V | 29, SPIR-V | 29, naga GLSL front end | Translator |
|---|---|---|---|---|
| `float/int/vec2[N]` in a std140 block | wrong, silently (stride 4/8) | **still wrong, silently** (same reads) | same | keeps `vec4[N]` + swizzle (`PadSmallArrays`) |
| array of a struct whose size isn't ×16 (three's `DirectionalLightShadow`) | wrong, silently (stride 24) | **still wrong, silently** | same | keeps the `_bdvPad` floats (`PadUniformStructs`) |
| `mat2` / `matCx2` in a std140 block | rejected ("unsupported matrix stride 16") | rejected (same) | rejected (`UnsupportedMatrixWithTwoRowsInStd140`) | keeps `vec4` columns (`TwoRowMatricesAsVec4`) |
| combined image sampler (`sampler2D`) | rejected ("invalid id") | **rejected** (same) | rejected ("variable qualifier" not implemented) | keeps the texture + sampler split |
| `textureSize(sampler2D(t, s), 0)` | accepted | accepted | accepted | samplerless form kept (harmless) |
| comparison sampler through a function parameter (no inlining) | rejected | **rejected** | accepted | keeps per-argument specialisation |
| texture + sampler through a function parameter | accepted | accepted | accepted | — |
| default `gl_PerVertex` (declares ClipDistance) | rejected | **accepted** | accepted | redeclaration kept (harmless) |
| `gl_ClipDistance` written | rejected | rejected (M4/Metal offers no ClipDistances feature) | rejected | still an error |
| matrix vertex attribute (`in mat4`) | rejected | **rejected** | rejected | keeps column inputs |
| array varying (`out vec4 v[2]`) | rejected | **rejected** | accepted | keeps one vector per location |
| `bool` in a uniform block | accepted | accepted | rejected (alignment) | keeps `uint` (harmless) |
| vertex output the fragment stage doesn't read | accepted with the native ShaderUnusedVertexOutput feature | accepted, no feature | — | still dropped (saves locations) |

Two years of naga changed two of these rows. No translator workaround can go: the three std140 rewrites stay, now behind options that default on
(`GlslTranslateOptions.PadSmallArrays` / `PadUniformStructs` / `TwoRowMatricesAsVec4`; `BDV_NAGA_STD140_OFF=arrays,structs,mat2`
turns them off for experiments; the layout test then fails exactly as the table says). Both front ends mis-read the same
shapes the same way, which points at naga's Metal output, not at SPIR-V ingestion — a WGSL or naga-GLSL path would not
avoid it. Combined samplers still do not
work and do not matter: the translator's split costs nothing at run time. The layout read-back test gained a 24-byte
struct array (`LAYOUT checked=15`).

Cost: translate ≈ 2–5 ms per program, shaderc -O ≈ 13–35 ms for both stages (2.6–5 ms at -O0, which also passes
everything); the engine's three surface shaders translate + compile in ~30 ms each at startup. Phase B caches whole
translations on disk (`GlslProgramCache`, §8): a warm launch translates nothing.

## 4. Measurements (Apple M4, Release, uncapped, offscreen 1280×720)

(Phase A numbers, on Silk.NET's wgpu ≈ 0.19. The same benchmarks on wgpu-native v29, side by side with 0.19 on the same
machine and load, and the corrected reading of the multithreading result: §10.)

`sketches/webgpu_bench.cs`: N unique objects (own transform and colour, one of 64 meshes of 12–300 triangles),
orbiting camera, frustum culling (~51% visible). Medians of 240 frames after 60 warm-up frames; *CPU* = main-thread
CPU per frame (`CLOCK_THREAD_CPUTIME_ID`). Machine shared with other sessions (load 5–8), so ±20%.

Main-thread CPU ms per frame (frame time in brackets where it differs). *GL engine-style* = what the engine does today
(`glUniform*` + `glDrawElements*` per object); *GL via RHI* = the RHI's GL backend (UBO ranges, recorded and replayed).
WebGPU *plain* = one dynamic-offset uniform block per draw (what translated GL code does); *plain-ssbo* = object data
in a storage buffer, `firstInstance` = object index (no per-draw binding); *mt-passes* = plain, encoded on 4 worker
threads (one command encoder + render pass each); *mt* = the same with render bundles; *GPU-driven* = a compute shader
frustum-culls all N objects, compacts visible ids per mesh and writes `DrawIndexedIndirect` args (`instanceCount` by
atomics), then one `MultiDrawIndexedIndirect` over the 64 meshes; *gpu-multi* = one indirect record per object;
*static bundles* = all N objects pre-recorded once.

| Objects (visible) | GL engine-style | GL via RHI | WebGPU plain | plain-ssbo | mt-passes: main / workers Σ [wall] | mt (bundles) | **GPU-driven** | gpu-multi | static bundles |
|---|---|---|---|---|---|---|---|---|---|
| 10k (5.1k) | 4.9 | 3.6 | 1.40 | 0.51 | 0.26 / 6.1 [1.9] | 1.06 [2.4] | **0.05** [0.06] | 0.64 | 0.64 |
| 20k (10.2k) | 16.5 | 8.9 | 3.5 | 1.29 | 0.55 / 13.5 [4.6] | 2.8 [6.1] | **0.08** [0.18] | 1.57 | 1.72 |
| 50k (25.3k) | 23.9 | 28.2 | 8.4 | 6.3 | 1.45 / 44 [13.4] | 6.3 [15.2] | **0.25** [1.8] | 4.4 | 4.4 |

Per draw: GL ≈ 0.7–1.6 µs (here with ONE program and no texture binds — the games' draws cost 5–9 µs on GL, see the
audit), WebGPU ≈ 0.27 µs with a dynamic offset per draw, ≈ 0.1 µs without. GPU-driven culling makes the CPU cost
independent of N (0.05–0.25 ms for 10k–50k objects; the GPU culls 50k spheres and draws 25k objects in ~1.8 ms).
`--check` verifies the GPU's visible set equals the CPU's, object for object (gate).

**Multithreaded encoding**: the pattern works — the main thread drops to ≈ 1/6 (it only clears and submits the
workers' command buffers) — but this wgpu serialises recording internally: wall time stays at the single-thread time
and the workers' summed CPU grows with the thread count (1 → 2 workers: 10.5 → 21.5 ms of CPU for the same 11 ms
wall). Bundles are worse (replayed into Metal on the submitting thread). Risk 1.

**The engine itself** (`sketches/webgpu_scene_bench.cs`: N lit, shadow-casting objects with their own materials so GL
can't instance them; the real engine shaders; `--bench 240`, two runs each):

| Objects (draws incl. shadow pass) | engine on GL: render / thread CPU | engine on WebGPU (phase A): render / thread CPU |
|---|---|---|
| 2000 (2775) | 6.9–7.9 / 7.1–8.2 ms | 3.2–3.5 / 3.5–3.6 ms |
| 5000 (6861) | 17.3–25.6 / 19.6–28.9 ms | 6.4–6.6 / 7.0–7.3 ms |

2.2–4× less main-thread CPU on the same scene with the same shaders — before any of phase B's structural wins
(persistent object data, GPU culling, static shadow caching). Caching uniform handles in the phase-A renderer alone
halved its cost; what remains is mostly the GL-style per-draw uniform traffic (risk 2).

## 5. Risks found

1. **wgpu version (resolved: wgpu-native v29.0.1.1, §10).** Phase A ran on the wgpu inside Silk.NET 2.23 (wgpu-core/naga
   ≈ 0.19). The upgrade is done and measured; what remains:
   - **naga still mis-lays out std140 small-element arrays and non-×16 struct arrays, silently**, and now rejects 2-row
     matrices outright. The translator's padding stays (§3 table); `webgpu_test --mode naga` re-measures it on the
     next upgrade (the gate prints its lines).
   - **Combined image samplers are still rejected** (no impact: the translator splits them).
   - **v29 is not faster than 0.19 on Metal for CPU-bound drawing** — 0–15 % slower per draw with dynamic offsets or
     storage buffers, ~25 % slower on `MultiDrawIndexedIndirect` loops, equal for GPU-driven and bundles (§10); the
     engine's own scene through its normal path (wave 1's per-frequency bind groups) takes 2.5 / 6.5 ms instead of
     2.0 / 5.3 ms at 2,000 / 5,000 objects (GL: 5.7 / 14.4 ms; load 6–8), every object having its own material, so the
     material and object groups are rebound per draw. Encoding
     moved from pass end to `CommandEncoder.Finish` (deferred recording), so recording itself is cheap and the cost
     shows up in Finish/Submit. The cure is phase B's data layout, not the wgpu version (§10).
   - **Parallel recording scales on both versions when workers don't rebind shared objects per draw** (≈1.8× at 4
     threads for 50k storage-buffer draws), and on **neither** when every draw rebinds the same bind group with a new
     dynamic offset (wgpu resolves and ref-counts the shared object per call; the uniform ring's atomic cursor adds to
     it). Phase A's reading ("wgpu 0.19 serialises recording internally") was wrong: the serialisation is per shared
     object, not a global lock (§10).
2. **Per-draw CPU now lives in our own code.** With the API cost gone (0.12 µs/draw for wgpu with storage-buffer
   object data), the GL-emulation layer is what costs: name-keyed `SetUniform`, per-draw block copies, dynamic offsets
   (+0.28 µs/draw in wgpu). Caching uniform handles alone halved `RhiSceneRenderer`'s frame. Phase B must move
   per-object/per-material data to persistent GPU buffers indexed by instance, not re-send it per draw.
3. **No border colour, no point size, no `glGenerateMipmap` in WebGPU.** Shadow maps keep a 1-texel border at the
   clear depth (scissored depth pass) to emulate `CLAMP_TO_BORDER`; `gl_PointSize` (three `Points`, 2 programs) needs
   quad expansion; mipmaps need a blit/compute chain (the phase-A bridge copies GL's mips).
4. **Shader compile cost moves to startup**: translate ≈ 2–5 ms + shaderc ≈ 13–35 ms per program (195 programs ≈ 5 s),
   plus a render pipeline per state permutation. Needs an on-disk SPIR-V cache keyed by source hash and pipeline
   pre-warming (three.js programs are generated per material/light count). *Phase B: the cache is done (§8); pipeline
   pre-warming is not.*
5. **Texture interop is one-way and one-shot in phase A** (GL → device copy on first use): dynamic textures (canvas,
   DOM, font atlases that grow, render targets, texture arrays, float textures) need native RHI textures (phase B §1).
   *Phase B: done — engine textures are native GpuTextures on WebGPU (§8).*
6. **Tooling built on GL**: the live host shares a GL surface with its presenter (`Editor/SharedSurfaceGl.cs`), the
   editor viewport renders through GL FBOs, thumbnails use GL. They keep GL until ported (IOSurface-backed Metal
   textures or readback).
7. **Semantics to watch** (documented by the translator as issues): `gl_InstanceIndex` includes `firstInstance`
   (`gl_InstanceID` did not); VS outputs the FS never reads are dropped, FS inputs no VS output writes read 0
   (10 corpus programs); GL's generic vertex attributes become stride-0 constant buffers.
8. **Footprint.** Natives per app output: shaderc 9.5 MB + wgpu-native **7 MB (Release) or 24 MB (Debug builds: the
   debug library)**; only the build machine's RID of shaderc is copied (its package carries 8 RIDs, ~135 MB).
9. **The debug wgpu-native is slow.** Debug builds load it by default (validation, readable errors): it is unoptimised
   Rust, ~65× the per-draw CPU of the release one (20k objects: 2.8 → 181 ms per frame dynamic-offset, 1.1 → 73 ms
   storage-buffer, 0.06 → 0.75 ms GPU-driven). It is **opt-in** (`BDV_WGPU_DEBUG=1`): every build loads the release
   library by default, so a Debug build of a whole game stays usable. Devices print a one-line notice when the debug
   one is loaded.

## 6. Engine integration

- `EngineConfig.GraphicsBackend` (`Rhi.GraphicsBackend.Gl` default | `WebGpu`), `--webgpu` / `--gl`, `BDV_BACKEND=webgpu`.
  `Engine.Run` branches once (`Core/Engine.cs`); everything else is in `Core/Engine.WebGpu.cs`. `Engine.Backend`,
  `Engine.Gpu` expose the choice and the device.
- Everything runs on WebGPU since wave 3 (§12), including the editor (F1, `--editor`, `tools/bdv-editor <t> -- --webgpu`)
  and the live host (`tools/bdv-live <t> -- --webgpu`, or `BDV_BACKEND=webgpu`). A hosted run picks its backend from
  its own arguments.
- Phase B: `Engine.Gpu` is the device; `Gfx.Ctx` the engine's GL-shaped context (on `RhiGl`), `Gfx.Rhi` the emulation.

## 7. Phase B: what must be ported

Sizes are lines touching GL (call sites / file length) today. Estimates are for one agent; packages 1–4 come first
(they make the games render), 5–10 can run in parallel.

| # | Package | What (files: GL call sites / lines) | Est. |
|---|---|---|---|
| 1 | **Textures and render targets** | `Texture` on a `GpuTexture` (sub-rect updates, float/array/cube/depth formats, mip chains by blit), `TextureManager`, `Framebuffer` (48/182), font atlases (`FontAtlas`, `FontFace`: 21), three `RenderTargetGpu` (19/197). Removes the GL resource host for textures. | 4–6 d |
| 2 | **Meshes** | `Mesh` (70/569: VAO/VBO → `GpuBuffer` + vertex layouts), `MeshAttributes` (11), `InstancedMeshComponent` (12), `GLBuffer` (16). | 2–3 d |
| 3 | **Shader bridge in the engine** | `Shader` (28/119) becomes backend-neutral: an `IUniformTarget` that `GpuGlslProgram` implements; the 54 `Shader` subclasses (MeshShader families, post-fx, sprite, DOM) keep their `SetUniform` code. SPIR-V disk cache, pipeline state from `Material` state, handle caching. | 3–4 d |
| 4 | **MeshRenderer on the RHI** | `MeshRenderer` (55/1412): instanced batches (instance-rate buffers), automatic batches (`MeshRenderer.Batching`: item data → a storage buffer through `SetStorageBuffer("bdvItems", ...)`; the batched shaders already translate), skinned palettes (storage buffer), transparency + three order, overlay layer, receive overrides, custom-shader materials and SurfaceHooks (already translate), sky, billboards, `ParticleRenderer` (26/197); shadow pass = `RhiSceneRenderer`'s. | 6–8 d |
| 5 | **Post-processing** | `PostProcess` (29/824), `Bloom` (38/312), `Battlemap` (28/290), `Snapshot` (35/393), 2D `Lighting` (34/341): fullscreen passes on RHI targets (their shaders translate). | 4–5 d |
| 6 | **2D lane and game UI** | `SpriteBatcher` (30/707), `Draw` (28/200), `TileMap` (26/288), `Gui/Render/UiDraw` (36/786), `Gui/Scissor`, `IconCanvas`. | 4–5 d |
| 7 | **DOM / Canvas painters** | `Dom/Paint/DomGpu` (69/1013), `Atlases` (48/255), `Layers` (41/275). | 4–5 d |
| 8 | **three.js renderer** | `WebGLRenderer` (68/1371), `ThreeProgram` (35/590), `WebGLContext` (readPixels etc.). All 110 three programs in the corpus already translate (Standard/Physical/Lambert/Toon/Basic/Sprite/Shader materials, PMREM, shadows), and so do their batched variants (item buffer → storage buffer, as in package 4). | 5–7 d |
| 9 | **Engine shell and tools** | editor (`EditorOverlays` 57/274, `ThumbRenderer` 65/316, `EditorViewport` 25/819, `Engine.Editor` 28/282: game into an RHI texture, ImGui through `RhiImGui` with image widgets), live host presenter (`SharedSurfaceGl`), `Engine.Bench`. | 5–7 d |
| 10 | **Games** | DarkerBelow (8 files with raw GL), Netherreign (10), NovaRoma (12): custom passes / FBOs. Their GLSL (116 sites) is in the corpus and translates. Delvehold: none. | 2–3 d each |
| 11 | **The performance architecture** (why port at all) | persistent per-object GPU data (storage buffer + `firstInstance`), GPU-driven culling for static sets (measured: O(1) CPU), cached static shadow casters (audit E1), a render thread / parallel encoding (needs wgpu ≥ 0.20 bindings, risk 1). | 5–8 d |

**Status:** packages 1–3 are done (phase B wave 1, §8), and most of 4–5 came with them (the MeshRenderer lanes,
`PostProcess`, `Snapshot` run through `Gfx.Ctx`). Packages 6, 7 and 8 are done (wave 2, §11), with 5's 2D `Lighting` /
`PostFx/Bloom` and 10's game passes (the three hand ports' VFX / terrain uploads); multi-draw-indirect from 11. **Wave 3 (§12) did 9 (editor, live
host) and 11 (the performance architecture): every package is done.**

Total ≈ 50–70 agent-days; packages 1–3 first (≈ 2 weeks with three agents), then 4–10 in parallel (≈ 2 weeks with
six agents), 11 alongside 4. Keep GL as the fallback throughout: every package lands behind the backend switch and
the existing gates keep running on GL; `check_webgpu` grows a picture comparison per package.

## 8. Phase B wave 1: the engine's own render path on WebGPU (packages 1–3)

**The engine on WebGPU now draws exactly what it draws on GL, through the same code:** `Engine.RenderWorld` →
`MeshRenderer` (static / LOD / automatic-instanced / `InstancedMeshComponent` / skinned meshes, custom and per-instance
attributes, surface hooks, `Materials.Shader` and custom `MeshShader`s, sorted transparency incl. three order and
two-pass sides, the overlay layer, receive overrides, sky gradient, particles, billboards, sun shadows with both
filters) → `PostProcess` (HDR, both blooms, tonemap / grading / vignette, pixel-art outlines and the battlemap look
reading the depth texture) → `Snapshot` (render to a texture + readback) → `--shot` / `Screenshot`. Textures of every
engine kind, `Framebuffer`s, `ShadowMap`, font atlases' textures and three's `RenderTargetGpu` objects are native
`GpuTexture`s; meshes are `GpuBuffer`s; every `Shader` is its translated `GpuGlslProgram`. No GL resource host is
involved for any of it. 26 of 33 scenes of `check_backends` (incl. the Netherreign, NovaRoma and DarkerBelow smoke views)
give GL's picture within 0.03 % of pixels (most bit-identical outside the FPS box) — table below.

Not on WebGPU after wave 1 (they ran against the hidden 16×16 GL context, invisibly): the 2D lane, game UI, the DOM /
Canvas GPU painters, three's `WebGLRenderer` / `ThreeProgram`, the games' own GL passes — **all done in wave 2 (§11)** —
and the editor and the live host (still GL).

### How: `Gfx.Ctx` — GL's model over the RHI

The renderer was written against OpenGL's immediate model (bind, set state, draw). Rather than rewrite each subsystem,
phase B gives the engine a GL-shaped context, `GfxContext` (`Gfx.Ctx`, `Gl/GfxContext.cs`): the subset of GL 4.1 the
renderer uses, with Silk.NET's signatures, so a subsystem ports by changing the type of its `GL` field. On the GL backend
every call forwards to OpenGL (one branch; **the GL path is unchanged**); on WebGPU it runs on `RhiGl`
(`Graphics/Rhi/Engine/`), which keeps GL's objects and state and talks to the RHI interface only:

| GL | On WebGPU (`RhiGl`) |
|---|---|
| texture objects (`GenTexture`, `TexImage2D/3D`, `TexSubImage2D/3D`, `TexParameter`, `GenerateMipmap`, `TexBuffer`) | a `GpuTexture` per object (2D, 2D array, cube faces, 3D), storage allocated at the first level-0 image and kept while size/format stay; RGB stored as RGBA, float data into half formats converted, `UNPACK_ROW_LENGTH` / alignment honoured; sampler state on the object → a cached `GpuSampler` (non-mipmap filters sample the base level only); `GenerateMipmap` grows the chain (copy) and fills it with a blit chain (`RhiMipmaps`, 2×2 box via one bilinear tap) |
| buffer objects, vertex arrays (`BufferData/SubData`, `VertexAttrib(I)Pointer`, divisors) | a `GpuBuffer` per object (vertex + index + storage usages); a vertex array's enabled attributes are grouped into ≤ 8 vertex-buffer slots (per buffer / stride / step), cached per VAO by attribute state (≤ 8 states; re-pointing an unchanged attribute bumps nothing — [malleus-flora]: instanced pools whose streams are re-pointed / toggled per draw rebuilt the layout every draw, ~220 KB of garbage per frame in MALLEUS's forest; gate `tools/check_shadowcount.cs` attrs case); inputs no buffer feeds read a constant (white for colour inputs, else (0,0,0,1)) |
| framebuffers, renderbuffers, `DrawBuffer(s)`, `BlitFramebuffer` | resolved to attachment views (a view per mip / layer); name 0 = the engine's back buffer; blits are copies when sizes match, else a filtered shader blit |
| state (`Enable`, blend func / equation, depth func / mask, cull face, front face, colour mask, polygon offset) | folded into the pipeline key at draw time (`GpuGlslProgram.Pipeline`, memoised while program, state, vertex layout and target formats are unchanged); depth test off = compare Always + no writes, as GL |
| `Viewport`, `Scissor` | dynamic pass state (clamped to the target: WebGPU requires it) |
| `Clear` | the next pass's load op when nothing was drawn yet, else the pass ends and the next one clears; a scissored clear is a quad; clears that never meet a draw run as an empty pass |
| draws (`DrawArrays/Elements[Instanced]`, `MultiDrawElements`) | a render pass opened lazily on the bound framebuffer (closed when the target changes, on a readback, at the end of the frame); program = the `Shader` bound by `Use()` |
| `ReadPixels` | submit, `ReadTexture`, crop/convert (RGBA/RGB/R × byte/float) |
| `ActiveTexture` + `BindTexture` | `GpuTextureUnits`: programs resolve their sampler uniforms' units at bind time; a buffer texture on a unit feeds `samplerBuffer` programs as a storage buffer |

**GL ordering on a deferred API.** WebGPU queue writes land before the commands of the encoder being recorded; GL
promises the opposite (a draw sees the data as it was when it was issued). `RhiGl` tracks which textures / buffers the
open encoder reads (`UsedSerial`): `BufferData` on such a buffer gets fresh storage for this submission (GL orphaning,
from a per-submission ring, copied back into owned storage after the submit); `BufferSubData` / `TexSubImage` / a
texel re-upload on one submits the encoder first (`HazardFlushes`, rare: updates normally precede the frame's draws).

**Shaders (package 3).** `Shader` is backend-neutral (`IUniformTarget`, implemented by `Shader` and `GpuGlslProgram`):
on WebGPU `Load` keeps the sources and the program is translated at first use (most programs a game constructs are never
drawn in a given run), `Use()` binds it in the context, `SetUniform` writes its std140 blocks; a program that does not
translate is reported once and its draws are skipped (counted as `unsupported` in the `[capture]` line). Hot paths set
uniforms through cached locations (`Shader.Uniform(name)` → `SetUniform(in Location, …)`, the same GL calls on GL):
the surface families' per-object and per-material uniforms (`SurfaceGlsl.BindObject` / `BindMaterial`). The translator
now also classifies a plain `sampler2D` whose name contains "depth" as unfilterable (it reads a depth texture: the
pixel-art outline / battlemap post-fx). Translations are cached on disk (`GlslProgramCache`, next).

**Shader cache.** `GlslProgramCache` keeps whole translations (layout, both GLSL flavours, SPIR-V, issues) on disk, keyed
by SHA-256 of the sources + every output-affecting option, in `~/Library/Caches/BdvEngine/shaders/<translator
fingerprint>/` (`BDV_SHADER_CACHE=<dir>|off`). The fingerprint hashes the translator's IL (75 types, ~10–20 ms once per
process, `GlslProgramCache.Prewarm()` computes it off the main thread), so a translator change never serves stale
entries and unrelated engine edits keep the cache. Atomic writes, corrupt entries deleted, LRU cap 4096 entries / 512 MB,
other fingerprints' folders dropped after 14 days. Corpus (195 programs): ~3 s cold → ~40 ms warm in a fresh process
(0.2 ms/program), every hit byte-identical to a fresh translation (`check_webgpu`, "shader cache").

### Packages 1–3: status

| # | Package | Status |
|---|---|---|
| 1 | Textures and render targets | **done**: `Texture` (all `Create*`, `Update*`, `UpdateFrom` row length, arrays, `GenerateMipmaps`, `ApplySampling` incl. `MaxLevel`/LOD clamps; `LodBias` has no WebGPU sampler equivalent), `TextureManager` (unchanged), `Framebuffer` (colour formats, depth renderbuffer / depth texture, filter), `ShadowMap` (Depth32Float, border emulated by a scissored pass), `FontAtlas` / `FontFace` (their textures; drawn by the UI lane, wave 2), three's `RenderTargetGpu` (its FBOs; drawn by three's renderer, wave 2), readback (`Snapshot`, `Screenshot`, `--shot`). Cube faces via `TexImage2D(CubeMapPositiveX+i)` (no engine API uses cubes yet). |
| 2 | Meshes | **done**: `Mesh` (interleaved layouts, 16/32-bit indices, draw ranges, `UpdateVertexData`, range / index updates, custom attributes, instance streams), `MeshAttributes`, `InstancedMeshComponent` (matrices, colours, per-instance attributes), `GLBuffer`, the renderer's instance buffer (orphaned per batch). |
| 3 | Shader bridge | **done**: backend-neutral `Shader` + `IUniformTarget`, pipeline state from material state (via the context), cached uniform locations on the hot paths, on-disk shader cache. |
| 4–5 | MeshRenderer, post-processing | the MeshRenderer lanes listed above and `PostProcess` / `Snapshot` already run through `Gfx.Ctx` (ported by the field-type change, pictures match); automatic batching renders right but its multi-draws are loops; left for wave 2: multi-draw, `PostFx/Bloom` (2D), 2D `Lighting`, and the performance architecture (package 11). |

### RHI interface additions (for every device, e.g. the v29 one)

- `GpuSampler.Desc` (both backends set it) — a filtering sampler bound to a non-filtering slot gets a nearest twin, a
  plain one bound to a comparison slot a LessEqual twin (`SamplerTwins`).
- `ColorTargetState.WriteMask`: bit `0x10` makes the low bits exact (`0x10` alone = no colour writes); both backends
  apply `mask & 0xF`.
- `GpuCapabilities.Float32Filterable` (WebGPU feature `float32-filterable`; GL: true).
- `GpuSurface.EnableCapture()` / `CapturePresent()` (present capture; WebGPU implementation in `WgpuSurface`).
- RHI-level, no backend code: `GpuTextureUnits.Unset / SetBuffer / GetBuffer`; `GpuGlslProgram`: one stride-0 slot for
  all constant inputs (it used one slot per input and ran out of WebGPU's 8 vertex buffers), storage buffers resolved
  from units, slot / texture compatibility check with a reported fallback, bind groups over disposed views purged.
- What `RhiGl` relies on from a backend (all phase-A API): views of one mip / layer as render targets and as sampled
  views; `CopyTextureToTexture` per mip / layer; `WriteTexture` with `bytesPerRow` > width × bpp for R8 / RG8 / RGBA8
  (sRGB) / 16F / 32F; `ReadTexture` of RGBA8 / RGBA16F / RGBA32F / Depth32Float; Depth32Float as attachment + unfilterable
  sampled texture; Depth24PlusStencil8 attachments; stride-0 vertex buffers with several attributes; pipelines with no
  colour target.

### What the old wgpu (Silk.NET 2.23, ≈ 0.19) forced

- **A deadlock**: wgpu-core 0.19 opens one MTLCommandBuffer per render pass and Metal blocks creating more than 64
  uncommitted ones (`commandBufferWithUnretainedReferences` waits forever) — Netherreign hung at load generating mips for
  hundreds of textures in one encoder. `RhiGl` submits after 24 passes (`MaxPassesPerEncoder`); cheap, keep it with v29.
- Spec limits, not wgpu's (any device): no sampler LOD bias (`TextureOptions.LodBias` ignored, reported once), no border
  colours, 1-px points, divisor > 1, no 8-bit indices, no triangle fans / line loops (skipped, reported), viewports must
  lie inside the target (clamped, reported), depth textures can't be written by uploads.
- The phase-A items (serial recording, naga layout bugs) were not worked around further.

### Binding model, per-frame data and present capture

Per the v29 measurements (the frame block alone in group 0 saves ~20 % per draw; per-object data through storage +
`firstInstance` or push constants is 15–25 % cheaper than dynamic-offset rebinding; parallel encoding scales only when
workers don't rebind shared groups and use their own uniform rings), translated programs now bind by frequency: frame
(group 0) / material + textures (1) / object (2) / storage (3), described in §2. Groups are re-bound only when their
contents change, so the object group is the per-draw cost; it is the slot package 11 replaces with instance-indexed
storage (the translator already classifies the object uniforms). `Bind` takes the ring explicitly, so worker encoders
can each use their own `UniformRing`. In the engine's scene bench (every object has its own material) this is neutral
today (2.7–3.0 ms per frame before and after, load ≈ 5): the material group changes every draw there; it pays where
materials are shared and is the prerequisite for package 11.

**Present capture** (`--present-capture out.png [--present-capture-frame N]`, `BDV_PRESENT_CAPTURE` /
`BDV_PRESENT_CAPTURE_FRAME`; default frame = the `--shot` frame, else 30): saves the exact image handed to the OS at
present time — macOS hides windows from screen captures without Screen Recording permission, so this is how the windowed
present path is verified. RHI: `GpuSurface.EnableCapture()` (the swap chain gets copy-source usage) +
`GpuSurface.CapturePresent()` (RGBA8, top row first, surface pixels — the retina size), implemented in
`WebGpu/WgpuDevice.cs` (`WgpuSurface`: reads the acquired swap-chain texture back right before `Present`, BGRA → RGBA). GL
engine path: `glReadPixels` of the window's default framebuffer just before the swap. Checked by `check_webgpu`
("present capture == shot", both backends, a real 960×540 window = 1920×1080 pixels: bit-identical to the `--shot` of
the same frame); skipped with a note when no window can be created. Example captures:
`shots/webgpu/present_{webgpu,gl}_window.png`.

### Measurements

`sketches/webgpu_scene_bench.cs` (N lit, shadow-casting objects with their own materials; Release, 1280×720,
`--bench 240`; render CPU per frame, median; quiet machine, load ≈ 4; on wgpu 0.19 — the same bench on v29: §10):

| Objects (draws incl. shadow pass) | GL | WebGPU, the engine's normal path | phase A `RhiSceneRenderer` (§4, then) |
|---|---|---|---|
| 2000 (2775) | 4.89 ms | **1.79 ms** (2.7×) | 3.2–3.5 ms |
| 5000 (6861) | 12.60 ms | **4.42 ms** (2.85×) | 6.4–6.6 ms |

The generic GL-model path beats the phase-A hand port once uniform locations are cached (under heavy load, ≈ 13: GL
10.7, before caching 5.1, after 4.4, phase A 4.8 ms at 2000 objects). What remains per draw is uniform traffic, the
target of package 11 (instance-indexed object data, §8 binding model).

Startup (Netherreign `--quick`, to the 10th frame, wall clock incl. `dotnet run`): GL 4.2 s; WebGPU 6.8 s with an empty
shader cache (35 programs, 1.3 s translating) → **5.1 s warm** (16 ms of shader work). The rest of the gap is device
creation (~0.2 s), pipelines per state permutation and mip generation.

### Coverage (`dotnet run tools/check_backends.cs`)

*(Wave 1's run, kept for reference: the current table — 48 / 48 scenes, every Required gate — is in §11.)*

GL | WebGPU | diff strips of every scene: `~/Desktop/Work/bdv-architect/netherreign/shots/webgpu/backends/<scene>_gl_vs_webgpu.png`
(+ the run's `coverage.md`).

Each scene renders the same sketch / game view on GL and on WebGPU (`--size 960x540 --offscreen --dpr 1 --nostats
--fixed-dt 0.016667`); % of pixels whose largest channel differs by > 8 / > 24. Each gate runs on GL, then with
`BDV_GATE_BACKEND=webgpu`. **Required** rows fail the driver (exit code); Tracking rows are reported. 2026-10-06, M4.

| Scenes (33) | > 8 / > 24 | |
|---|---|---|
| **Required, match (26):** webgpu_demo, render_test (+ its snapshot), shadow_test, cutout_test, culling_test, lod_test, sky_test, transparency_test, parity_test, postfx_test, particles_test, skin_test, shaderhook_test, canvas2d_demo, proctex_demo, webgpu_resources, render_features_demo, pixelart_test, battlemap_test, attributes_test, view_model, geometry_demo, hello3d, **netherreign_smoke, novaroma_smoke, darkerbelow_smoke** | 0.00–0.03 % / 0.00–0.03 % (hello3d's 0.02 %: grid z-fighting; render_features_demo: ±1–2 levels of HDR rounding) | |
| three_materials, three_rt_targets, delvehold_terrain | 98–100 % | three's `WebGLRenderer` / `ThreeProgram` (package 8) |
| hello2d · ui_game_demo · font_atlas_demo | 17 % · 37 % · 7.6 % | 2D lane, game UI, HUD text (package 6) |
| netherreign_quick | 74 % | the world matches; DOM-style UI (package 7) and the game's own passes — fog of war, portal ring (package 10) |

| Gates (16) | GL | WebGPU |
|---|---|---|
| **Required:** check_render 9, check_cutout 3, check_culling 3, check_lod 3, check_shaderhooks 21, check_postfx 6, check_particles 4, check_animation 41, check_canvas 31 | all pass | **all pass** |
| check_parity | 14/14 | 13/14: "draw range vs three" hinges on one edge pixel (max 87 vs ≤ 24) — GL flips between 9 and 87 run to run, WebGPU always lands on 87; GL vs WebGPU differ by max 1 there |
| check_three · check_three_rt · check_autobatch | 43 · 27 · 7 | 23 (aborted) · 5 · 6: three's renderer (package 8) |
| check_fonts · check_ui · check_css | 22 · 56 · 60 | 20 · 46 · 55: text / UI on the HUD (package 6) |

Features still GL-only: the 2D lane, game UI and HUD text, DOM / Canvas GPU painters, three's renderer, the games' own
passes, editor, live host. Automatic batching (`MeshRenderer.Batching`) gives GL's pictures on WebGPU (its buffer
texture is a storage buffer, checked on a culling-test variant with `AutoBatch` + three order) but `glMultiDrawElements`
is a loop of draws there (1578 sub-draws in that scene): merge ranges or use multi-draw-indirect in wave 2.

### Porting the next subsystem (waves 2+)

1. Replace `GL gl = Gfx.Gl` by `GfxContext gl = Gfx.Ctx` (and `(GL gl)` parameters): same names and signatures; build.
   The GL path does not change — check its gates on GL.
2. Programs must be `Shader` subclasses (or `GpuGlslProgram`s): raw `glCreateProgram` / `glGetUniformLocation` /
   `glUniform*` are not part of the context (three's `ThreeProgram` needs this: give it a `Shader` or teach the context
   programs). `Gfx.Gl.*` calls left in a file go to the hidden context and draw nothing on WebGPU.
3. Read the `[webgpu]` lines: unsupported GL features are reported once (`WarnOnce`), untranslatable programs too, and
   the `[capture]` line counts `unsupported` draws and wgpu `errors`.
4. Add a scene row to `check_backends` (Required once it matches) and, for a package, a check in `check_webgpu`.

Not emulated by `RhiGl` (add when a subsystem needs it; updated for wave 2, §11 — **wave 3 added the stencil test, multisampled renderbuffers, GPU timer queries and `glPolygonMode`, §12**): program objects (raw
`glCreateProgram` / `glUniform*` — use `Shader` and its location / array setters), the stencil **test** (state is kept,
stencil clears are no-ops), multisampled renderbuffers (sample count ignored; no engine target uses MSAA), uniform buffer
objects bound by the application, generic attribute values other than the engine's (`glVertexAttrib4` is a no-op; unfed
inputs read white / (0,0,0,1)), depth readback of depth24plus attachments (Depth32Float works), GPU timer queries (query
objects read 0), indexed or instanced `GL_POINTS` with `gl_PointSize` (1 px). Wave 2 added: `glGetTexImage`,
partial-colour-mask clears, half-float / RG / BGRA / alpha / depth `glReadPixels`, multi-draw (merged + indirect), point
sprites, indexed strips, fresh depth = 1.0.

## 9. Files

Engine (for the 3-way merge against `bdv-gpu-base/BdvEngine`):

| File | Change |
|---|---|
| `BdvEngine.csproj` | + Silk.NET.Shaderc, .Native (2.23.0; natives of the build RID only); wgpu-native v29 from `natives/wgpu-native/` (§10; Silk.NET.WebGPU removed) |
| `Core/Engine.cs` | + `EngineConfig.GraphicsBackend`; one branch in `Run()` |
| `Core/DepthShader.cs` | `Vert` private → internal (the WebGPU shadow pass translates it) |
| `Gl/Shader.cs` | one line in `Load`: `Rhi.ShaderCorpus.Record` (`BDV_DUMP_GLSL`) |
| `Core/Engine.WebGpu.cs` | new: the WebGPU boot path |
| `Graphics/Rhi/` | new: `Rhi.cs`, `UniformRing.cs`, `RhiHost.cs` (+ `GpuPresenter`), `RhiImGui.cs`, `RhiSceneRenderer.cs` (+ `RhiTextureBridge`), `ShaderCorpus.cs`; `WebGpu/WgpuDevice.cs`, `WebGpu/WgpuObjects.cs`, `WebGpu/Native/` (`WebGpu.g.cs` generated, `Wgpu.Native.cs`, `WgpuLibrary.cs`); `Gl/GlDevice.cs`, `Gl/GlCommands.cs`; `Shaders/` (`ProgramLayout`, `GpuGlslProgram`, `GlslTranslator`, `GlslLexer`, `GlslParser`, `GlslTypes`, `GlslTranslateOptions`, `Std140`, `ShadercCompiler`, `SpirvReflect`, `TranslatorSuite`) |

Elsewhere: `tools/check_webgpu.cs`, `tools/wgpu_bindgen.cs`; `natives/wgpu-native/v29.0.1.1/`; `sketches/webgpu_triangle.cs`, `webgpu_demo.cs`, `webgpu_bench.cs`,
`webgpu_scene_bench.cs`, `webgpu_test.cs`; `docs/WEBGPU.md`; `AGENTS.md` (section *WebGPU backend* + gate line).

Phase B wave 1 (against `bdv-wgpu-b1-base/BdvEngine`):

| File | Change |
|---|---|
| `Gl/GfxContext.cs`, `Gl/IUniformTarget.cs` | new: the GL-shaped context (`Gfx.Ctx`), the uniform interface |
| `Graphics/Rhi/Engine/RhiGl.cs`, `RhiGl.Buffers.cs`, `RhiGl.Textures.cs`, `RhiMipmaps.cs` | new: GL's objects and state over the RHI; mip chains / blits / scissored clears |
| `Gl/Gfx.cs` | + `Ctx`, `Rhi`, `IsRhi` (setting `Gl` creates the GL facade) |
| `Gl/Shader.cs` | backend-neutral (lazy `GpuGlslProgram` on WebGPU), `IUniformTarget`, `Uniform(name)` / `SetUniform(in Location, …)`, `RhiShaderStats` |
| `Core/Engine.cs` | `RenderWorld` through `_ctx` (`Gfx.Ctx`); `--present-capture` (GL: before the swap) |
| `Core/Engine.WebGpu.cs` | the WebGPU frame = the GL frame (`RenderWorld`) on `RhiGl`; phase A renderer behind `BDV_WEBGPU_RENDERER=phasea`; shader-cache prewarm + stats; present capture (the shot frame is presented before closing) |
| `Core/MeshRenderer.cs`, `Core/MeshRenderer.Batching.cs`, `Graphics/Texture.cs`, `Graphics/Framebuffer.cs`, `Graphics/ShadowMap.cs`, `Graphics/Snapshot.cs`, `Gl/Screenshot.cs`, `3d/Mesh.cs`, `3d/MeshAttributes.cs`, `3d/InstancedMeshComponent.cs`, `Gl/GLBuffer.cs`, `Text/FontAtlas.cs`, `Text/FontFace.cs`, `Three/Renderers/RenderTargetGpu.cs`, `Graphics/PostFx/PostProcess.cs`, `Graphics/PostFx/Battlemap.cs`, `Graphics/ParticleRenderer.cs` | `GL` → `GfxContext` (`Gfx.Ctx`); ShadowMap: scissored border on WebGPU |
| `Core/SurfaceGlsl.cs`, `Core/LitMeshShader.cs`, `Core/PbrMeshShader.cs`, `Core/UnlitMeshShader.cs`, `Core/SurfaceHookShaders.cs`, `Animation/SkinnedMeshShader.cs`, `Graphics/UniformBlock.cs` | cached uniform locations (`BindObject` / `BindMaterial`); `ActiveTexture` through `Gfx.Ctx` |
| `Graphics/Rhi/Rhi.cs`, `WebGpu/WgpuDevice.cs`, `WebGpu/WgpuObjects.cs`, `Gl/GlDevice.cs`, `Gl/GlCommands.cs` | `GpuSampler.Desc`, write mask bit `0x10`, `Caps.Float32Filterable`, `GpuSurface.EnableCapture / CapturePresent` (`WgpuSurface`) |
| `Graphics/Rhi/Shaders/GpuGlslProgram.cs` | bind groups per frequency + `Bind(..., bindEpoch)` re-binding only changed groups, change-detecting uniform writes, `IUniformTarget`, one constant vertex slot, sampler twins, storage buffers from units, slot compatibility, dead bind-group purge; `GlslProgramCache` moved out |
| `Graphics/Rhi/Shaders/GlslProgramCache.cs`, `GlslShaderDiskCache.cs`, `GlslTranslatorFingerprint.cs` | new: in-memory + on-disk translation cache, translator fingerprint |
| `Graphics/Rhi/Shaders/GlslTranslator.cs`, `GlslTranslateOptions.cs`, `ProgramLayout.cs`, `SpirvReflect.cs`, `TranslatorSuite.cs`, `GlslShaderDiskCache.cs` | bind group per frequency (`UniformBlockLayout.Group`, `FrameGroup` / `MaterialGroup` / `ObjectGroup` / `StorageGroup` = 3); "depth" samplers unfilterable; `CacheSalt` |

Elsewhere: `tools/check_backends.cs` (new), `tools/GateKit/Gate.cs`, `tools/GateKit/GateImage.cs` (backend switch,
comparisons, PNG writer), `tools/check_webgpu.cs` (shader cache + phase B scenes); `sketches/webgpu_resources.cs` (new),
`sketches/webgpu_test.cs` (`--mode cache`); `docs/WEBGPU.md`; `AGENTS.md` (WebGPU section, gate lines).

wgpu-native v29 (§10; against `bdv-wgpu29b-base`):

| File | Change |
|---|---|
| `BdvEngine.csproj` | − Silk.NET.WebGPU, .Extensions.WGPU, .Native.WGPU; + wgpu-native from `natives/wgpu-native/$(BdvWgpuVersion)/{debug,release}` (the configuration's variant copied as `wgpu-native/<variant>/`, the folder's path baked in as `AssemblyMetadata BdvWgpuNatives`); Silk.NET.Shaderc unchanged |
| `Graphics/Rhi/WebGpu/Native/WebGpu.g.cs` | new, generated: webgpu.h (from the release's webgpu.yml) |
| `Graphics/Rhi/WebGpu/Native/Wgpu.Native.cs`, `WgpuLibrary.cs` | new: `WGPUBool` / `WGPUStringView` helpers, `Utf8Scratch`, the wgpu.h subset; library loading (debug / release), log |
| `Graphics/Rhi/WebGpu/WgpuDevice.cs`, `WgpuObjects.cs` | rewritten on the new bindings (same RHI surface; wave 1's `Float32Filterable`, sampler `Desc`, write mask `& 0xF`, present capture re-applied); extras: `CreateShaderModuleGlsl`, `CreatePipelineLayout(immediateSize, …)`, `WgpuRenderPass.SetImmediates`, `EnabledFeatures`, `Limits`, `Native*`, auto layout |
| `Graphics/Rhi/Shaders/GlslTranslator.cs`, `GlslTranslateOptions.cs` | the three naga std140 workarounds behind options (`PadSmallArrays`, `PadUniformStructs`, `TwoRowMatricesAsVec4`; default on; `BDV_NAGA_STD140_OFF`) |

Elsewhere: `tools/wgpu_bindgen.cs` (new), `tools/check_webgpu.cs` (bindings check, naga lines), `sketches/webgpu_test.cs`
(`--mode naga`, `FEATURES`, a 24-byte struct array in the layout test), `sketches/webgpu_bench.cs` (`plain-imm`,
`plain-split`, `mt-ssbo`, `--groups-per-thread`, `--ring-per-thread`, worker record / finish split),
`sketches/render_features_demo.cs` (torch flicker and flame on the sketch's simulation clock via
`GlslMeshShader.TimeOverride`: its picture depended on wall-clock time, so the slower debug wgpu-native made the Required
`check_backends` row differ), `docs/WEBGPU.md` (§3 naga table, §5 risks, §10), `AGENTS.md`.

Phase B wave 2 (§11; against `bdv-wgpu-b2-base/BdvEngine`; the v29 files came from main unchanged except where listed):

| File | Change |
|---|---|
| `Gl/Shader.cs` | `UniformIfPresent`, `IsPresent`, `SetUniformFloats` / `SetUniformInts` / `SetUniformMatrices` (by location, arrays), `ActiveUniforms()` |
| `Gl/GfxContext.cs` | stencil state, `LineWidth`, `Hint`, `Flush`, `Finish`, query objects, `DrawElementsBaseVertex`, `GetTexImage`; `MultiDrawElements` → `RhiGl` |
| `Graphics/Rhi/Engine/RhiGl.Wave2.cs` | new: multi-draw (merged ranges + multi-draw-indirect ring), stencil state, query names, `GetTexImage`, `WritePixels` (half / RG / BGRA / alpha readback) |
| `Graphics/Rhi/Engine/RhiGl.cs` | `ReadPixels` via `WritePixels` (+ depth), partial-colour-mask clears as quads, stencil enable, point-sprite draws, strip index format, fresh depth cleared to 1.0, indirect ring flush / reset, orphan GPU copies at submit, GLStats no longer fed here, `SetIndexBuffer(…, Base)` (2D helper) |
| `Graphics/Rhi/Engine/RhiGl.Buffers.cs` | orphaned buffers promote by a GPU copy (`RecordTransientCopies`); `VaoLayout.Sprite` |
| `Graphics/Rhi/Engine/RhiGl.Textures.cs` | fresh depth tracking; texture names recycled lowest first (2D helper) |
| `Graphics/Rhi/Engine/RhiGl.TwoD.cs` | new (2D helper): `BufferBusy(name)` |
| `Graphics/Rhi/Engine/RhiMipmaps.cs` | `bdv_clear_color`: colour-only scissored clears for depthless targets (three helper) |
| `Graphics/Rhi/Rhi.cs` | `RenderPipelineDesc.StripIndexFormat`, `GpuSurface.LastAcquireStatus` |
| `Graphics/Rhi/RhiImGui.cs` | bind groups per ring buffer + staging arrays kept (no per-frame allocations) |
| `Graphics/Rhi/WebGpu/WgpuObjects.cs` | strip index format of indexed strips (v29 file + this) |
| `Graphics/Rhi/WebGpu/WgpuDevice.cs` | `WgpuSurface`: `contentsScale` synced on every configure (`ObjC.SyncContentsScale`, `ContentsScale`), `LastAcquireStatus` (v29 file + this) |
| `Graphics/Rhi/Shaders/GpuGlslProgram.cs` | `UniformHandle` stride / count / components; `SetUniformFloats` / `Ints` / `Matrices`; `ActiveUniforms`; `PointSprites`; `PipelineState.StripIndexFormat` in the key; `Put<T>` without boxing and `_texKeyScratch` (2D helper) |
| `Graphics/Rhi/Shaders/GlslTranslator.cs` | point sprites (`bdv_pointViewport`, quad epilogue, `bdv_pointCoord`), `const-array` warning (v29 file + this) |
| `Graphics/Rhi/Shaders/GlslTranslateOptions.cs` | `Optimize` default false (-O0; `BDV_SHADERC_O=1`) (v29 file + this) |
| `Core/Engine.cs` | `--fixed-dt` drives `GlslMeshShader.TimeOverride` |
| `Core/Engine.WebGpu.cs` | `[capture]` `gpu_draws` / `multidraw` / `submits`, update-time draws in `draws=` and the bench, present-capture retry |
| `Three/Renderers/ThreeProgram.cs`, `WebGLRenderer.cs`, `WebGLContext.cs`, `Bridges.cs`, `ProgramBuilder.cs`, `Three/Engine/Postprocessing.cs` | package 8 (three helper) |
| `Dom/Paint/DomGpu.cs`, `Layers.cs`, `Atlases.cs`, `ImageRegistry.cs` | package 7 (DOM helper) |
| `Graphics/SpriteBatcher.cs`, `Draw.cs`, `TileMap.cs`, `Lighting.cs`, `PostFx/Bloom.cs`, `Gui/Render/UiDraw.cs`, `Gui/Scissor.cs`, `Gui/Game/IconCanvas.cs`, `Gui/Game/Feedback.cs`, `Gui/Root.cs`, `Gui/UiLoader.cs`, `Core/World.cs`, `Gl/Shaders/BatchColorShader.cs`, `Gl/Shaders/BatchSpriteShader.cs`; new `Graphics/StreamSlots.cs`, `Graphics/RasterNudge.cs` | package 6 (2D helper) |

Elsewhere: games (against main) `src/Examples/Netherreign/Vfx/VfxGl.cs`, `World/View/TerrainView.cs`,
`World/View/TerrainTextures.cs`, `src/Examples/NovaRoma/Vfx/VfxGl.cs`, `World/Render/WorldTex.cs`, `World/Render/Grass.cs`,
`src/Examples/DarkerBelow/Vfx/VfxGl.cs`, `Creatures/CreatureParts.cs`, `Creatures/CreatureShader.cs` (`Gfx.Gl` →
`Gfx.Ctx`); tools: `check_backends.cs` (tsnet targets, `Vt` / `App` / `Dpr`, `--no-build`, new rows, Required flips),
`check_webgpu.cs` (wave 2 scenes, multi-draw check, warm/cold bar 10×, capture-line regex), `check_autobatch.cs` (WebGPU
edge tolerance, `Gate.RunDir`), `GateKit/Gate.cs` (`RunDir`, `TempFile`), `check_render.cs`, `check_cutout.cs`,
`check_culling.cs`, `check_lod.cs`, `check_postfx.cs`, `check_particles.cs`, `check_animation.cs` (main's best-of-6 +
`TempFile`), `check_audio3d.cs`, `check_avoidance.cs`, `check_navmesh.cs` (no fixed `/tmp` names); `sketches/webgpu_test.cs`
(cache test keyed on the non-default `Optimize`); `docs/WEBGPU.md`; `AGENTS.md`.

Phase B wave 3 (§12; against `bdv-wgpu-b3-base`; all under `src/BdvEngine/` unless the path says otherwise):

| File | Change |
|---|---|
| `Graphics/Rhi/Rhi.cs` | **Stencil:** `DepthStencilState` stencil faces + masks, `StencilFaceState`, `GpuStencilOperation`, `GpuRenderPass.SetStencilReference`. **Wireframe:** `GpuPolygonMode`, `RenderPipelineDesc.PolygonMode`. **Depth attachments:** `DepthAttachment.StencilLoad` / `ClearStencil`. **Timestamps:** `RenderPassDesc.Timestamps` / `TimestampBegin` / `TimestampEnd`, `GpuQuerySet`, `GpuDevice.CreateTimestampQuerySet` / `TimestampPeriodNs`, `GpuCommandEncoder.ResolveQuerySet`, `BeginComputePass(label, set, begin, end)`, `BufferUsage.QueryResolve`. **Readback:** `GpuDevice.ReadBufferAsync` / `GpuPendingRead`, `ReadTexture(texture, Span<byte>)`. **Other:** `GpuTexture.SampleCount`; `Caps.TimestampQuery` / `PolygonModeLine` / `MultisampleCounts` |
| `Graphics/Rhi/WebGpu/WgpuDevice.cs` | PolygonModeLine feature, caps, `StencilOp` / `Face` mappings, `QueryResolve` usage, query sets, timestamp period, async + span readback (persistent staging), `ShaderRuntimeChecks` (`BDV_WGPU_SHADER_CHECKS`, default `bounds`) |
| `Graphics/Rhi/WebGpu/WgpuObjects.cs` | `SampleCount`; stencil state; `WGPUPrimitiveStateExtras` (wireframe); stencil load / clear; pass + compute-pass timestamp writes; `ResolveQuerySet`; `SetStencilReference`; `WgpuQuerySet` (release only); shader modules through `wgpuDeviceCreateShaderModuleTrusted` |
| `Graphics/Rhi/WebGpu/Native/Wgpu.Native.cs` | `WGPUPrimitiveStateExtras`, `WGPUShaderRuntimeChecks`, `DeviceCreateShaderModuleTrusted` |
| `Graphics/Rhi/Engine/RhiGl.Wave3.cs` | **new** (lead): stencil, wireframe, MSAA resolve, GL timer queries + frame timer, base-instance draws |
| `Graphics/Rhi/Engine/RhiGl.cs` | `Raster.Wire`; stencil clears; pending stencil; `EnsurePass` (stencil attachment, timestamps, stencil reference); `Draw` (`baseInstance`, sample count, polygon mode, stencil state); timestamp hooks; `FlushAsync` / `FinishPending`. Perf helper: submit refactor (async + arena), vertex slot cache, `InputMask` layouts, stale vertex offset fix, external indirect draw, `PassCount` |
| `Graphics/Rhi/Engine/RhiGl.Buffers.cs` | Perf helper: upload arena (double-buffered staging), `VaoLayout.For(mask)`. Lead: derived layouts kept per mask and built in `Derive` (the per-draw closure allocation), the copy list recycled on synchronous submits |
| `Graphics/Rhi/Engine/RhiGl.Textures.cs` | MSAA renderbuffers (`RenderbufferStorageMultisample`), `Target.SampleCount` in the format key, multisampled blit resolve, `CopyDst` for Depth32Float / Depth16 textures; perf helper: `MarkUnitsUsed(mask)`, `WaitPendingFor` in uploads |
| `Graphics/Rhi/Engine/RhiGl.Wave2.cs` | Stencil setters dirty the pipeline state; `IndirectRing.Overflowed` (perf helper) |
| `Graphics/Rhi/Engine/RhiMipmaps.cs` | `ClearQuad` pipelines carry the target's sample count |
| `Graphics/Rhi/Engine/RhiGl.Editor.cs` | **new** (editor helper): `ImGuiTexture` / `ResolveImGuiTexture` |
| `Graphics/Rhi/Engine/RhiGl.Async.cs`, `RhiGl.Perf.cs`, `RhiGpuScene.cs` | **new** (perf helper): submission thread; indirect draws / compute encoder / copy helpers; GPU-scene records, buckets, scatter + cull WGSL, cull check |
| `Graphics/Rhi/Shaders/GpuGlslProgram.cs` | `PipelineState` / `PipeKey`: stencil, sample count, polygon mode (lead); array defaults, `VertexSlotCache`, `UnitMask`, `InputMask`, `PipelineStats` (perf helper) |
| `Graphics/Rhi/Shaders/GlslTranslator.cs`, `GlslTranslateOptions.cs`, `TranslatorSuite.cs` | `ConstArraysToUniforms` (`ConstArraysAsUniforms`, `BDV_CONST_ARRAYS=keep`), `EvalValues` array constructors, translator case 5 (perf helper) |
| `Graphics/Rhi/UniformRing.cs` | `Overflowed` (perf helper) |
| `Graphics/Rhi/RhiImGui.cs` | rewritten (editor helper): image textures, docking / editor fonts / atlas rebuilds, full input, `ImGuiModifierKeys` |
| `Gl/GfxContext.cs` | `BeginQuery` / `EndQuery` / `GetQueryObject` → RhiGl, `PolygonMode`, `RenderbufferStorageMultisample`, `SupportsBaseInstance`, `DrawArraysInstancedBaseInstance`, `DrawElementsInstancedBaseVertexBaseInstance` |
| `Core/Engine.cs` | Hosted WebGPU runs → `RunHostedWebGpu`; GL editor modifier-key fix (editor helper) |
| `Core/Engine.WebGpu.cs` | Editor hooks, hosted mode, backend from the run's args, `BDV_DPR`, GPU stats on the CPU line (editor helper + lead); offscreen preview pacing (`PresentThisFrame`, no vsync); async frame end (`BDV_WEBGPU_ASYNC_FRAMEEND`) (lead) |
| `Core/Engine.Bench.cs` | WebGPU fields: gpuDraws / submits / passes / pipelines / pipelineMs / shaderMs (perf helper) |
| `Core/MeshRenderer.cs`, `Core/MeshRenderer.GpuScene.cs` (**new**), `Graphics/ShadowMap.cs`, `Graphics/Frustum.cs`, `3d/MeshComponent.cs`, `3d/Mesh.cs` | GPU scene + static shadow cache hooks (perf helper) |
| `Dev/Engine.Live.WebGpu.cs` | **new** (editor helper): `RunHostedWebGpu`, readback (span, lead), device destroy |
| `Editor/Engine.Editor.cs`, `EditorViewport.cs`, `EditorOverlays.cs`, `Assets/ThumbRenderer.cs`, `DevViews/DevViewsPanel.cs`, `Projects/ProjectManager.cs`, `EditorApi.cs`, `ReflectionEditorModel.cs`, `StandardEditorModel.cs`, `Undo.cs` | Through `Gfx.Ctx` (editor helper) |
| `Dom/Paint/DomGpu.cs` | Base-instance draws on WebGPU; the per-batch-start vertex arrays are removed (`BDV_DOM_NOBASEINSTANCE=1` re-points instead) |
| `Gui/Render/UiDraw.cs` | The clip discard moved to the end of the fragment shader (fixes undefined derivatives on GL: Netherreign's panel row) |

Elsewhere:
- **New:** `tools/bench_backends.cs`; sketches `webgpu_device_test.cs`, `stress_scene.cs`, `gpuscene_check.cs`, `editor_input_test.cs`.
- **Changed tools:**
  - `tools/check_backends.cs`: rows `webgpu_device`, `editor_*`, `project_manager*`, target kind `editorhost:`, `Ignore` regions;
  - `tools/check_webgpu.cs`: GPU-scene checks;
  - `tools/check_editor.cs`, `check_live.cs`, `check_project_manager.cs`, `check_sound_hall.cs`, `check_editor_assets.cs`: WebGPU check, input checks;
  - `tools/GateKit/Gate.cs`: `BDV_BACKEND=gl` set explicitly;
  - `tools/Live/LiveHost.cs`, `RunSupport.cs`: `run.backend`;
  - `tools/bdv-editor`, `tools/bdv-live`: WebGPU usage.
- **Docs:** `docs/WEBGPU.md`, `docs/EDITOR.md`, `docs/START_HERE.md`, `AGENTS.md`.

Phase B wave 4 (§14; against `bdv-wgpu-b4-base`):

| File | Change |
|---|---|
| `Graphics/Rhi/Rhi.cs` | `GraphicsBackend.Auto` (third value) |
| `Graphics/Rhi/WebGpu/WebGpuProbe.cs` | new: the start-up probe, `WebGpuUnavailableException`, `BDV_WEBGPU_FORCE_FAIL` |
| `Graphics/Rhi/WebGpu/WgpuSharedSurface.cs` | new: hosted present into the host's IOSurface (wgpu pass + Metal blit, ring of 4) |
| `Graphics/Rhi/WebGpu/WgpuDevice.cs` | staged creation with cleanup (`CreateProbed`, `AttachSurface`, detached-layer surface probe), quiet request errors, object tracking (`TrackObjects`, `ReleaseTracked`), `LastSubmission` / `WaitForSubmission`, `ObjC.NewMetalLayer` / `Release` |
| `Graphics/Rhi/WebGpu/WgpuObjects.cs` | views and render bundles tracked |
| `Graphics/Rhi/WebGpu/Native/WgpuLibrary.cs`, `Native/Wgpu.Native.cs` | `WgpuLibraryNotFoundException`, `BindingsMajor`; the three Metal accessors (optional) |
| `Core/Engine.cs` | `Run` → `StartWebGpu` before any window, `RunGl` split out; `EngineConfig.GraphicsBackend` doc |
| `Core/Engine.WebGpu.cs` | `DefaultBackend = Auto`, `BDV_BACKEND=auto`, `StartWebGpu`, the late fallback, no hidden GL context, the hosted surface encode / publish |
| `Dev/Engine.Live.WebGpu.cs` | hosted: surface entries, `HostedSurfaceEncode` / `Publish`, `ReleaseTracked` at teardown, no GL context, `BDV_HOSTED_TRACE` |
| `Editor/Engine.Editor.cs` | WebGPU binds the editor host's surface (`EditorTrackHostedSize`); GL flush only on GL |
| `Gl/Gfx.cs` | `HasGpu`; `Gl` is null on WebGPU |
| `Save/MaterialLibrary.cs`, `Save/SceneSerializer.cs` | `Gfx.HasGpu` instead of `Gfx.Gl != null` |

Elsewhere: `src/Examples/Netherreign/Ui/Menus/OverlordStage.cs` (`Gfx.HasGpu`); `tools/check_fallback.cs` (new);
`tools/check_live.cs` (reload memory, visible hosts); `tools/check_editor.cs`, `check_project_manager.cs`,
`check_sound_hall.cs`, `check_editor_assets.cs` (detail text); `tools/GateKit/Gate.cs` (plain runs pinned to GL);
`tools/bench_backends.cs` (`--gl`); `tools/Live/LiveHost.cs`, `RunSupport.cs` (`surfaceFor`, `/status` timings, shot
`backend`); `tools/bdv-editor`, `tools/bdv-live` (usage); docs: this file, `AGENTS.md`, `docs/EDITOR.md`,
`docs/START_HERE.md`.

## 10. wgpu-native v29 (the upgrade, 2026-10-06)

Phase A ran on the wgpu inside Silk.NET.WebGPU 2.23 (wgpu-core/naga ≈ 0.19, early 2024). The backend now runs on
**wgpu-native v29.0.1.1** (June 2026; the release's GitHub assets, SHA-256-checked, in `natives/wgpu-native/v29.0.1.1/`)
through bindings of our own, behind the same RHI: nothing outside `Graphics/Rhi/WebGpu/` changed shape.
Silk.NET.WebGPU (+ .Extensions.WGPU, .Native.WGPU) is gone; Silk.NET.Shaderc stays (it is the translator's
GLSL → SPIR-V compiler, not part of wgpu), and Silk.NET.Windowing/Input stay (the window).

### Bindings: generated from `webgpu.yml`

| File | What |
|---|---|
| `Graphics/Rhi/WebGpu/Native/WebGpu.g.cs` | **generated** (never edit): all of webgpu.h — 23 handles, 54 enums, 5 bitflags, 92 structs incl. 10 callback infos, 202 functions |
| `Graphics/Rhi/WebGpu/Native/Wgpu.Native.cs` | hand-written: `WGPUBool`, `WGPUStringView` helpers, `Utf8Scratch`, and the part of wgpu.h the engine uses (`QueueSubmitForIndex`, `DevicePoll`, log callback/level, `GetVersion`, `MultiDraw[Indexed]Indirect[Count]`, `WriteTimestamp`, debugger capture, `InstanceExtras`, `SurfaceConfigurationExtras`, `SamplerDescriptorExtras` + border colours, `ShaderSourceGLSL`, native features / STypes). Layouts checked with clang. |
| `Graphics/Rhi/WebGpu/Native/WgpuLibrary.cs` | opens the library, fills the pointers, routes wgpu's log |
| `tools/wgpu_bindgen.cs` | the generator |

`tools/wgpu_bindgen.cs` reads the release's `wgpu-native-meta/webgpu.yml` — webgpu-headers' machine-readable API, the
source webgpu.h itself is generated from — with a small reader for the YAML subset it uses (no package), applies the
header generator's naming rules and emits:
- handles as one-pointer structs (`WGPUBuffer`, `WGPUDevice`; `.IsNull`), passed by value exactly like the C pointers;
- enums with webgpu.h's values (`WGPUTextureFormat.RGBA8Unorm`, `WGPUTextureViewDimension._2D`), bitflags as
  `[Flags] enum : ulong`;
- structs blittable and sequential, C field order, PascalCase; arrays as `(XCount, X*)` like the header; strings as
  `WGPUStringView`; callbacks as `WGPU<Name>CallbackInfo` holding a `delegate* unmanaged[Cdecl]<...>`;
- functions as `delegate* unmanaged[Cdecl]<...>` fields of `static partial class Wgpu`, resolved once with
  `NativeLibrary.GetExport` (no marshalling stubs, no DllImport resolver to share with other code):
  `Wgpu.DeviceCreateBuffer(device, &desc)`.

It then checks itself against the release: every enum value, flag, struct (field types and names, in order), callback
and prototype against `include/webgpu/webgpu.h` (54 enums, 92 structs, 202 functions: all equal), and with `--abi-check`
compiles a clang probe and compares `sizeof`, alignment and every `offsetof` with its own C# layout (92/92 equal).
`--check` verifies the checked-in file is current; `check_webgpu` runs that (`wgpu bindings == the release's webgpu.h`).
wgpu.h (wgpu-native's own extensions) is not in webgpu.yml, so its subset is hand-written; it is small (14 functions,
6 structs) and was checked once with clang.

**Asynchrony.** Every async call is given an `AllowSpontaneous` callback writing into a native slot or a `GCHandle`, and
the caller drives wgpu until it is filled (`wgpuDevicePoll(wait)`, `wgpuInstanceProcessEvents`): adapter and device
requests, buffer maps (readback), error scopes. Error scopes are thread-local in wgpu ≥ 25; `Checked` pops its scope
even when the creation throws. Uncaptured errors and device loss come through the device descriptor's callback infos.

**Backend-specific extras** (on `WgpuDevice` / `WgpuRenderPass`, not in the RHI): `CreateShaderModuleGlsl` (naga's GLSL
front end), `CreatePipelineLayout(immediateSize, ...)` + `WgpuRenderPass.SetImmediates` (push constants: wgpu-native's
Immediates feature, `var<immediate>` in WGSL), `EnabledFeatures`, `Limits`, `SupportsImmediates`,
`NativeDevice/NativeQueue/NativeInstance`; `RenderPipelineDesc.Layout = null` = WebGPU's automatic layout.

### Loading the library

- `natives/wgpu-native/<version>/{release,debug}/lib/libwgpu_native.dylib` (+ `include/`, `wgpu-native-meta/`): macOS arm64
  today; another platform = its library under the same layout.
- BdvEngine.csproj: `BdvWgpuVersion` (v29.0.1.1). A build copies its configuration's variant next to the app as
  `wgpu-native/{debug|release}/libwgpu_native.dylib` (Debug → debug) and bakes the natives folder's path into the assembly
  (`AssemblyMetadata BdvWgpuNatives`).
- `WgpuLibrary`: the **release** library by default (every build configuration), the **debug** one only with
  `BDV_WGPU_DEBUG=1` (validation + readable errors when hunting a WebGPU bug); the variant not copied is loaded from the natives folder, so the switch
  needs no rebuild. `BDV_WGPU_LIB=/path` overrides everything. `BDV_WGPU_LOG=off|error|warn|info|debug|trace`
  (default warn) sets wgpu's log, printed as `[wgpu:warn] …`.
- The debug library is unoptimised Rust: ~65× the per-draw CPU (§5 risk 9). The gates run Debug (fine); measure with
  `-c Release`. A device prints one notice line when it runs on it (`[webgpu] wgpu-native DEBUG build …`: not `[wgpu]`,
  which `check_backends` counts as a wgpu error). Slower frames move anything driven by the wall clock:
  `GlslMeshShader.Time` (`u_time`) ignores `--fixed-dt` unless `TimeOverride` is set, so a capture that animates on it
  differs between a fast and a slow run (`render_features_demo` did; it now sets `TimeOverride` from its own clock).
  Making `--fixed-dt` drive `TimeOverride` engine-wide would remove the hazard for every sketch.

### Upgrading wgpu-native again

1. Unpack the release's dylib, `include/` and `wgpu-native-meta/` into `natives/wgpu-native/<tag>/{release,debug}`.
2. Set `BdvWgpuVersion` in BdvEngine.csproj.
3. `dotnet run tools/wgpu_bindgen.cs -- --abi-check` (takes the newest folder; `--version <tag>` to choose). It prints any
   disagreement with the new webgpu.h and exits 1 (a new spec construct means a few lines in the generator).
4. Build; fix `WgpuDevice.cs` / `WgpuObjects.cs` where webgpu.h renamed things; diff the new `wgpu.h` against
   `Wgpu.Native.cs` by hand (enum values and struct layouts there are not generated).
5. `dotnet run tools/check_webgpu.cs`; read its `NAGA std140` lines (if naga fixed a shape, turn off that
   translator workaround's default behind the layout test); rerun the benchmarks below.

### What changed from 0.19 for code written against Silk.NET.WebGPU

| Silk.NET.WebGPU 2.23 (wgpu 0.19) | wgpu-native v29 bindings |
|---|---|
| `W.WebGPU Api` + `Wgpu Ext`, `Api.DeviceCreateBuffer(Device*, ...)` | `Wgpu.DeviceCreateBuffer(WGPUDevice, ...)` (static function pointers) |
| `Buffer*`, `Texture*`, ... | `WGPUBuffer`, `WGPUTexture`, ... (one-pointer structs; `default` = null) |
| `byte*` labels / entry points / WGSL code | `WGPUStringView` (`Utf8Scratch.View(s)`, `WGPUStringView.Null`) |
| `InstanceRequestAdapter(…, PfnRequestAdapterCallback, void*)` | `…, WGPURequestAdapterCallbackInfo { Mode, Callback, Userdata1/2 }` → `WGPUFuture` |
| `DeviceSetUncapturedErrorCallback`, `DeviceLostCallback` field | `WGPUDeviceDescriptor.UncapturedErrorCallbackInfo` / `DeviceLostCallbackInfo` |
| `AdapterGetProperties` | `AdapterGetInfo` + `AdapterInfoFreeMembers` |
| `SupportedLimits` / `RequiredLimits` | `WGPULimits` (both) |
| `SurfaceGetPreferredFormat`, `CreateWebGPUSurface` (Silk) | `SurfaceGetCapabilities` (+ `…FreeMembers`); `WgpuSurface.CreateNative` (CAMetalLayer / HWND / X11 / Wayland) |
| `ShaderModuleWGSLDescriptor` / `…SPIRVDescriptor` | `WGPUShaderSourceWGSL` / `WGPUShaderSourceSPIRV` (`WGPUSType.ShaderSource…`) |
| `ImageCopyTexture` / `ImageCopyBuffer` / `TextureDataLayout` | `WGPUTexelCopyTextureInfo` / `WGPUTexelCopyBufferInfo` / `WGPUTexelCopyBufferLayout` |
| `DepthWriteEnabled = bool` | `WGPUOptionalBool.True/False` |
| enums 0-based (`BlendFactor.Zero = 0`, `CompareFunction.Never = 1`…) | most enums gained `Undefined = 0`: **never cast between the RHI's enums and wgpu's** (the mappings in `WgpuDevice` are explicit switches) |
| `BufferMapAsync(…, PfnBufferMapCallback, void*)` | `…, WGPUBufferMapCallbackInfo` |
| `DevicePopErrorScope(device, callback, userdata)` | `…, WGPUPopErrorScopeCallbackInfo` (scopes are per thread) |
| `WrappedSubmissionIndex` | plain `ulong` (`QueueSubmitForIndex`, `DevicePoll(device, wait, &index)`) |
| `NativeFeature.MultiDrawIndirect`, `ShaderUnusedVertexOutput` | gone: always available |
| push constants | "immediates": `WGPUPipelineLayoutDescriptor.ImmediateSize`, `RenderPassEncoderSetImmediates` |

### Measurements, 0.19 vs v29 (same machine, same load, interleaved)

`sketches/webgpu_bench.cs`, Release, 1280×720 offscreen; old and new binaries alternate per configuration, three
repetitions, the minimum of the three medians (main-thread CPU ms per frame; load 4–8 from other sessions; this MacBook
Air throttles, so absolute values drift between sessions — compare within a row).

| Objects (visible) | plain (dynamic offset per draw) 0.19 → v29 | plain-ssbo (firstInstance) | GPU-driven | gpu-multi (MDI, one record per object) | static bundles | mt bundles, main thread |
|---|---|---|---|---|---|---|
| 10k (5.1k) | 1.06 → 1.22 | 0.41 → 0.43 | 0.04 → 0.05 | 0.51 → 0.62 | 0.51 → 0.51 | 0.72 → 0.84 |
| 20k (10.2k) | 2.30 → 2.57 | 0.81 → 0.86 | 0.04 → 0.05 | 1.05 → 1.44 | 1.48 → 1.62 | 1.88 → 2.01 |
| 50k (25.3k) | 5.91 → 6.59 | 2.22 → 2.41 | 0.05 → 0.06 | 3.20 → 4.06 | 3.70 → 3.75 | 4.23 → 4.78 |

v29 records much faster (plain 50k: 1.9 ms recording vs 5.3 for 0.19, which encoded at pass end) but encodes for Metal
at `CommandEncoder.Finish` (4.6 ms), so the total is 0–15 % above 0.19; multi-draw-indirect loops are ~25 % slower; the
GPU-driven path stays O(1). New modes, v29 only: **plain-imm** (the 80-byte object block as immediates instead of a
dynamic offset) 0.91 / 1.98 / 5.32 ms — 15–25 % cheaper than plain; **plain-split** (the per-frame block in group 0 set
once, only the object block rebound per draw: wgpu-hal's Metal backend re-sends every buffer of a bind group on each
`SetBindGroup`): plain → plain-split 2.61 → 2.06 ms at 20k and 8.57 → 6.76 ms at 50k on v29 (0.19: 2.20 → 1.86 and
7.33 → 6.61; a hotter run than the table).
Storage-buffer object data + `firstInstance` remains 2.5–3× cheaper than any per-draw uniform path.

**The engine itself** (`webgpu_scene_bench.cs`: N lit, shadow-casting objects, each with its own material; real engine
shaders; Release, `--bench 240`; render CPU per frame, min of 3 interleaved runs). Before wave 1 the WebGPU side was
phase A's `RhiSceneRenderer` (all uniform blocks in group 0); since wave 1 it is the engine's normal path (`Gfx.Ctx` →
`RhiGl`, frame / material + textures / object / storage in groups 0–3), rebased onto v29 on 2026-10-06:

| Objects (GL draws) | GL | phase A renderer, 0.19 → v29 (load 4–8) | normal path (wave 1), 0.19 → v29 (load 6–8) |
|---|---|---|---|
| 2000 (2775) | 5.1–5.7 ms | 2.2 → 2.4 ms | **2.0 → 2.5 ms** |
| 5000 (6861) | 12.8–14.4 ms | 4.8 → 6.2 ms | **5.3 → 6.5 ms** |

v29 stays ~20 % behind 0.19 on this scene with either renderer. A profile of the v29 run is all wgpu's pass encoding
(`encode_render_pass`, `update_bind_group_state`, registry lookups) and the Metal driver re-emitting state for each
rebound buffer and texture; nothing in the engine's or the bindings' code shows. Wave 1's frame-alone group 0 removed
one of the three rebinds; in this bench the material group still changes every draw (no two objects share one), so the
remaining cost is the material + object rebinding that package 11 (instance-indexed object data in storage buffers)
removes — then v29's per-draw cost is the `plain-ssbo` one, within ~8 % of 0.19.

**Multithreaded encoding** (50k objects, 25k draws; wall ms of the frame / summed worker CPU; one command encoder +
render pass per worker; v29's record and finish split per worker in brackets):

| Threads | mt-passes (shared bind group + one uniform ring, rebind per draw) 0.19 → v29 | mt-ssbo (object data in a storage buffer, nothing shared per draw), v29 [record + finish] |
|---|---|---|
| 1 | 6.07 / 5.4 → 6.75 / 6.0 | 2.46 / 2.4 [0.80 + 1.58] |
| 2 | 6.62 / 11.8 → 7.09 / 12.5 | 1.87 / 3.5 [0.57 + 1.17] |
| 4 | 7.41 / 25.7 → 7.27 / 24.6 | 1.38 / 4.2 [0.42 + 0.68] |
| 8 | 9.12 / 61.6 → 9.70 / 67.0 | 1.35 / 5.8 [0.61 + 0.42] |

- **Recording scales when the workers share nothing per draw**: mt-ssbo is 1.8× faster at 4 threads (the main thread
  only submits: 0.07–0.20 ms), worker CPU grows modestly (2.4 → 4.2 ms). The same build run against 0.19 scales the
  same way (3.26 → 1.97 → 1.41 ms at 1/2/4 threads in a hotter run where v29 measured 2.91 → 2.64 → 2.25; a 5-run
  repeat put them level) — so the upgrade did not change this, and phase A's conclusion was wrong: 0.19 did not
  serialise recording globally.
- **It does not scale when every draw rebinds the same bind group** (mt-passes, both versions): wall time flat,
  summed CPU ×10 at 8 threads. wgpu resolves the bind group through its registry and clones its reference count on
  every `SetBindGroup`, all workers on the same cache lines; a uniform ring per worker (`--ring-per-thread`: 1 → 4
  threads 7.2 → 6.3 ms on 0.19, 8.2 → 6.9 ms on v29) or bind-group copies per worker (`--groups-per-thread`) barely
  help. Parallel encoding therefore belongs with phase B package 11's data layout: per-object data in storage buffers
  (or immediates), per-pass bind groups set once per worker.
- Split of the work on v29: recording ≈ 1/3, `Finish` (validation + Metal encoding, on the worker that finishes)
  ≈ 2/3; `Submit` on the main thread stays small (0.04–0.2 ms).

## 11. Phase B wave 2: three.js, the DOM, the 2D lane and every game's HUD (packages 8, 7, 6)

**What renders on WebGPU now, the same as on GL:** three.js's renderer (`BdvEngine.Three`: every material, render
targets, PMREM, shadows, automatic batching, `Points`, `LineLoop`, `EffectComposer`), so **Delvehold** (the C# port: its
pixel world, title screen, HUD and views) and **the TypeScript games compiled by tsnet** (Netherreign, Darker Below,
Nova Roma: worlds and DOM HUDs) render on WebGPU; the HTML/CSS UI painters (`BdvEngine.Dom`); the 2D lane (`SpriteBatcher`,
`Draw`, `TileMap`, 2D `Lighting` and `Bloom`) and the engine's game UI (`Gui`: `UiDraw`, scissors, icon canvases, font
atlases) — so `Game.Render` / `OnHud` draw and **the hand-ported games (Netherreign, NovaRoma, DarkerBelow) have their HUDs**;
and the games' own GL passes (their VFX buffers, terrain / world texture uploads). **All 48 `check_backends` scenes match
and are Required** (three non-deterministic game frames within their GL-vs-GL noise), and every gate passes on both
backends except `check_parity`'s known one-edge-pixel case (Tracking since wave 1) — coverage below. GL renders as before
(the same GL state and draws — three's uniforms now go through `glUniform*v` forms of the same values; new shader code is
behind WebGPU-only uniforms / `#ifdef`s): all gates pass on GL, and the 2D lane's and the DOM's GL shots are
pixel-identical to main's builds. One intended change on both backends: under `--fixed-dt`, `u_time` follows the game
clock (below).

Before wave 2 the user saw Delvehold almost black on WebGPU (draws=11: only the canvas copy reached the screen; three's
renderer and the DOM drew into the hidden GL context) and the hand ports without HUDs.

### Package 8: three.js's renderer

- **`ProgramBinder` (`Three/Renderers/ThreeProgram.cs`)** enumerated uniforms with raw `glGetActiveUniform` and uploaded
  them with raw `glUniform*` on `Gfx.Gl` (invisible on WebGPU). It now goes through `Shader.ActiveUniforms` /
  `UniformIfPresent` / `SetUniformFloats` / `Ints` / `Matrices` (below): one code path, GL's calls unchanged on GL. The
  same-value cache stays (`RenderStats.Uniform` counts uploads on both). On WebGPU declared-but-unused uniforms show up as
  present too (harmless: their writes land in unused bytes).
- `WebGLRenderer`, `WebGLContext` (`readPixels`, `getParameter`, `flush` / `finish`), `Engine/Postprocessing` → `Gfx.Ctx`.
  `FramebufferSrgb` needs nothing on WebGPU (an sRGB target encodes).
- **DFG LUT** (`ProgramBuilder`, WebGPU only): three's 256-entry `const` `DFG_LUT` indexed dynamically compiles (glslang →
  SPIR-V → naga → MSL) into a per-invocation copy of the whole array: a full-screen `MeshStandardMaterial` quad cost
  263 ms/frame instead of 12 (GL 11). On the RHI the same entries are a 16×16 half-float texture read with `texelFetch`
  (same values, same bilinear maths). The translator now warns `const-array` for such arrays (≥ 64 elements).
- **GLSL 3 outputs** (`ProgramBuilder`, both backends): a ShaderMaterial / RawShaderMaterial declaring its own
  `out vec4 outColor;` next to the prefix's `pc_fragColor` — GL links the one written to location 0, the translator gave
  each its own location (the user's on 1: no attachment, a black cube) — becomes an alias of `pc_fragColor`.
- **`LineLoop`** (no line loops on WebGPU): an indexed strip back to the first vertex. **Instance attributes with
  `meshPerAttribute` > 1** (no divisor > 1): expanded per instance at divisor 1 (it panicked wgpu in `check_three_rt`).
  Both WebGPU only (`Bridges.cs`).
- The `tLayers (sampler2DArray) cannot read a … D2 texture` fallback warnings in the tsnet games are gone: textures bind
  to their units through `Gfx.Ctx`. `BDV_THREE_RHISTATS=1` prints per immediate render: CPU time, engine draws and, on
  WebGPU, WebGPU draws / merged multi-draws / submits / hazard flushes.
- **Metal and automatic batching.** Batched programs (matrices from a storage buffer) and one-by-one programs (uniform
  matrices) put ~70 triangle-edge pixels of 518 400 on different sides (peak 56) — Metal compiles MSL with fast math, and
  wgpu-native v29 exposes no switch for it (`invariant gl_Position` does not change it). `check_autobatch` stays exact on GL
  and tolerates that on WebGPU (≤ 0.05 % of the pixels by > 8, peak ≤ 64; the Netherreign on / off frame is within 6 levels).

### Package 7: the DOM / Canvas GPU painters

`Dom/Paint/DomGpu.cs`, `Layers.cs`, `Atlases.cs`, `ImageRegistry.cs` draw through `Gfx.Ctx`; `DomShader` sets its
uniforms through `Shader.Location` + `SetUniform` / `SetUniformMatrices` / `SetUniformFloats` (the same GL calls on GL).
`MediaElements`, `Painter`, `Controls` and `Web/**` had no GL of their own. RhiGl already emulated everything the DOM
needs (instanced triangle strips, unorm8x4 attributes, `texelFetch` / `textureGrad`, render targets, `ReadPixels`).

- **LOD bias.** DOM images are mipmapped with `LodBias = -0.5` (GL sampler state; WebGPU samplers have none). The DOM
  samples with `textureGrad`, so on WebGPU (`#define V_LODSCALE`, uniforms `u_lod0` / `u_lod1` per batch from each slot's
  texture) the shader scales the gradients by 2^bias — exactly λ + bias. `TextureCache` keeps the sampler bias on GL and
  uploads without it on WebGPU. Minified-image test page: GL vs WebGPU max 1 level (mean 17.9 levels off without the
  emulation, `BDV_DOM_NOLODSCALE=1`).
- **Per-batch-start vertex arrays** (WebGPU only; `BDV_DOM_NOSTARTVAOS=1` = off): re-pointing one vertex array per batch
  made RhiGl rebuild the vertex layout and look the pipeline up on every draw; one VAO per batch start cut `gpu.draw` from
  0.46–0.53 to 0.42–0.44 ms (same pixels).
- Results: check_dom 58/58 on both (every Chrome pixel number identical to GL's), check_css, check_webapp ("DOM canvas =
  engine window copy, 0 px differ"), check_webapi, check_tsnet_web --quick pass on WebGPU; a DOM stress page (conic /
  radial / repeating gradients, dashed borders, inset / outer shadows, blur, filter matrices, clip-path, opacity layers,
  transforms, background-clip:text, rounded overflow clips, text-shadow) within 1 level; Delvehold's menu / confirm /
  live HUD within 1 level. Per-frame DOM cost (check_dom median: style + layout + paint + submit): WebGPU 1.12 ms vs GL
  1.61–1.78 ms; `gpu.draw` 0.42–0.44 vs ≈ 0.80 ms. `BDV_WGPU_DEBUG=1`: 0 validation errors on the stress page and
  Delvehold.

### Package 6: the 2D lane and the engine's game UI

`SpriteBatcher`, `Draw`, `TileMap`, `Lighting`, `PostFx/Bloom`, `Gui/Render/UiDraw`, `Gui/Scissor`, `Gui/Game/IconCanvas`
on `Gfx.Ctx`; `Root`, `Feedback`, `UiLoader`, `World` test `Gfx.Ctx`. Font atlases needed nothing (their textures were
wave 1's). `OnHud` / `Game.Render` were already called on WebGPU — they now draw.

- **`Lighting`**: light arrays through `UniformIfPresent` + `SetUniformFloats`; its triangle fan (none on WebGPU) is a strip
  ordered so the triangles, the diagonal and the winding are GL's.
- **Streaming uploads (`Graphics/StreamSlots.cs`, `RhiGl.TwoD.cs` `BufferBusy`)**: a batcher flushing several times a
  frame re-uploaded the same buffer, which RhiGl orphaned (CPU copy + an upload after the submit: ≈ 137 KB/frame in
  ui_game_demo). On WebGPU each flush takes a VAO + buffers the open encoder doesn't use yet (reset at every submit); on
  GL one slot, the same GL calls as before.
- **Row ties (`Graphics/RasterNudge.cs`, `BatchColorShader`, `BatchSpriteShader`, `UiDraw`)**: WebGPU rasterises the
  image upside-down (GL-in-memory convention, §2), which flips GL's choice of pixel row when a horizontal edge lies
  exactly on a row of pixel centres (outlines at integer y one row lower; a 1-px divider GL omits drawn on WebGPU). The 2D
  vertex shaders move only vertices sitting exactly on such a tie, by 1/32 px, on WebGPU (`UiDraw` recomputes what it
  interpolates at the moved corner, so values don't change); on GL the uniform is 0. Textured sprites (non-solid
  `SpriteBatcher`, `TileMap`) are not nudged (it would move their sampling): a textured edge exactly on a row of pixel
  centres can still land one row off.
- Results: hello2d, ui_game_demo, font_atlas_demo 0.00 % (were 17 / 37 / 7.6 %); check_ui 56/56 (its part 2 reads
  `UIGATE` lines from `OnHud`), check_fonts 22/22, check_css 60/60 on WebGPU; css_features_demo, darkwood (sorted sprite
  layer + 2D `Lighting` with occluders and spot cones), 2D `Bloom`, nested `Gui.Scissor` panels identical; the hand-ported
  games' HUDs (Netherreign quick start, NovaRoma, DarkerBelow lobby / raid HUD) match — Netherreign's one difference is a
  single row of a faint frame (`ui_frame_s`, 144² mipmapped, anisotropy 4, shrunk to ⅓) that WebGPU's filtering keeps and
  GL's drops. Allocations: 0 B/frame on both; UI draw calls equal (ui_game_demo 8); UI render 0.36–0.39 ms vs GL
  0.33–0.41 ms.

### Core additions: the context, the RHI, the translator

**Uniforms by location, arrays included** (both backends, the same GL calls on GL) — what raw `glUniform*` code needs to
move onto `Shader`:

| API | GL | WebGPU |
|---|---|---|
| `Shader.UniformIfPresent(name)` → `Location`; `Shader.IsPresent(loc)` | `glGetUniformLocation` (−1 when absent, no throw) | the program's handle |
| `Shader.SetUniformFloats(loc, float*, components, count)` | `glUniform{1–4}fv` | std140 array stride, int/bool conversion, change detection |
| `Shader.SetUniformInts(loc, int*, components, count)` | `glUniform{1–4}iv` | same; a sampler takes its unit |
| `Shader.SetUniformMatrices(loc, float*, columns, count)` | `glUniformMatrix{2,3,4}fv` | mat3 as three padded columns, arrays by stride |
| `Shader.ActiveUniforms()` | `glGetActiveUniform` (arrays as `name[0]` + size) | the translated layout's fields, samplers, buffer textures |

`GpuGlslProgram.UniformHandle` now carries the array stride, the elements left and the components (`SetUniformFloats` /
`Ints` / `Matrices` on the handle).

**`GfxContext` additions:** `StencilMask`, `ClearStencil`, `StencilFunc`, `StencilOp`, `LineWidth`, `Hint`, `Flush`,
`Finish`, query objects (`GenQuery`, `BeginQuery`, `EndQuery`, `GetQueryObject`), `DrawElementsBaseVertex`,
`GetTexImage`; `MultiDrawElements` goes to `RhiGl.MultiDrawElements`. (The helpers added the ones their packages needed
in commented blocks.)

**`RhiGl` (emulation) additions** (`RhiGl.Wave2.cs` and in place):

| GL | On WebGPU now |
|---|---|
| `glMultiDrawElements` | ranges that continue each other in the element buffer merge into one draw; what is left goes out as **one `MultiDrawIndexedIndirect`** (arguments in a per-submission indirect ring, uploaded once before the submit). `BDV_WEBGPU_MDI=0` loops instead. three_autobatch, one frame: 204 ranges → 34 indirect draws; WebGPU draw calls 266 (autoBatch off) → 178 (merged + looped) → **100** (merged + MDI); same picture (MDI vs loop: max 0) |
| `GL_POINTS` + `gl_PointSize` (+ `gl_PointCoord`) | **point sprites**: the translator gives such a vertex stage a uniform `bdv_pointViewport` and expands each point into a screen-aligned quad in the Vulkan epilogue (size rounded to whole pixels, ≥ 1, like Apple's GL; `gl_PointCoord` → a varying with GL's upper-left origin); RhiGl draws non-indexed points as 6 vertices × N instances (every attribute steps per instance: `VaoLayout.Sprite`). `three_points` is bit-identical to GL. Indexed / instanced points stay 1 px (reported once) |
| indexed `GL_TRIANGLE_STRIP` / `GL_LINE_STRIP` | the pipeline names the strip index format (`RenderPipelineDesc.StripIndexFormat`, new in the RHI; WebGPU requires it — wgpu v29 panicked at submit without it) |
| a new depth texture / renderbuffer | cleared to 1.0 by the first pass that would load it (WebGPU zero-initialises; GL drivers and WebGL hand out the far plane: three targets rendered with `autoClear = false` failed every LEQUAL test) |
| `glClear` under a partial colour mask | a masked quad (was: all channels) |
| `glReadPixels` | + `HalfFloat`, `RG`, `Bgra`, `Alpha`; `DEPTH_COMPONENT` from a Depth32Float attachment (depth24plus has no defined bytes on WebGPU: reported) |
| `glGetTexImage` | the bound texture's level / cube face, converted like `glReadPixels` |
| stencil state | kept, stencil clears are no-ops; an enabled stencil test is reported once (no engine pass tests stencil) |
| query objects | names only: results read 0, always available (DomGpu's GPU timer reports 0 on WebGPU) |

**`GLStats` on WebGPU.** Wave 1 fed `GLStats` from `RhiGl.Draw` **and** the engine's own call sites still counted, so every
draw counted twice on WebGPU (culling_test naive: 3366 on GL, 6732 on WebGPU). RhiGl no longer touches `GLStats`:
`GLStats.DrawCalls` now means the same on both backends. The WebGPU `[capture]` line adds what the device saw in the shot
frame (update included — three.js pages render from their animation loop): `gpu_draws=` (draw calls recorded),
`multidraw=ranges->draws`, `submits=` (encoder submits; `BufferSubData` / `TexSubImage` hazards show up here).

**Translator.** Point sprites (above); a `const-array` warning for global const arrays of ≥ 64 elements (glslang → SPIR-V
→ naga copies them into function memory on every invocation that indexes them dynamically: three's `DFG_LUT[256]` made a
full-screen `MeshStandardMaterial` pass 263 ms instead of 12 ms; ProgramBuilder now reads it from a 16×16 texture on the
RHI). `point-size` is an Info issue now (`point-sprite` says the quads are on).

**`--fixed-dt` drives shader time.** Under `--fixed-dt` / `BDV_FIXED_DT` the engine sets `GlslMeshShader.TimeOverride` to
the game clock every tick (code that sets `TimeOverride` itself keeps control: the engine only advances a value it set), so
`u_time` animations are the same on a fast and a slow run, on either backend (§10's hazard).

**Gates.** `Gate.RunDir` / `Gate.TempFile(name)` (GateKit): a per-run scratch directory under the temp dir (removed when the
gate passes; `BDV_GATE_KEEP=1` keeps it). check_render, check_cutout, check_culling, check_lod, check_postfx,
check_particles, check_animation (the seven that collided) and check_audio3d, check_avoidance, check_navmesh no longer write
fixed `/tmp` names. `check_backends`'s default `--out` is under the temp dir too.

**`check_backends`.** New target kind `tsnet:<game>`: the TypeScript game in `~/Desktop/Work/bdv-architect/<game>`
(`BDV_GAMES_DIR`) through `tools/tsnet/tsnet run`, on the deterministic page protocol of `check_tsnet_web` (`Vt:` =
`--vt` seeded `Math.random` / uuids + virtual clock; `App:` = page arguments after `--`). `--no-build` runs the dlls of
earlier builds (projects' `bin/Debug`, sketches' newest file-app build) — for long comparisons while other work rebuilds
the tree. New rows: three_points, the games' HUD / UI views (novaroma_ui, darkerbelow_hud; their quick starts are not
deterministic on GL: 50 % / 47 % of pixels differ between two GL runs), Delvehold title / quick start / UI / monsters, the
four tsnet pages, gates check_dom and check_webapp.

### Retina (the user's "WebGPU text is blurred")

Not reproduced in any painter: real windows at 2× (`--present-capture`: Delvehold title + HUD, `dom_delvehold`, the tsnet
Netherreign quick start, `ui_game_demo`, `font_atlas_demo`, `three_canvas`) give GL's text within 0–1 levels, offscreen
`--dpr 2` is bit-identical, and the layer had `contentsScale` 2 with `drawableSize` = bounds × 2. One real defect found:
**the CAMetalLayer's `contentsScale` was set once, at surface creation** — a window opened on a 1× display and moved to
the Retina screen (or the reverse) kept a stale scale, and the compositor resampled the image. `WgpuSurface.Configure`
now syncs it from the window's `backingScaleFactor` on every (re)configure (resize / framebuffer-size change, i.e. every
display change; `WgpuSurface.ContentsScale` reports it). GL gets this from its NSOpenGLView. Four `--dpr 2` rows guard
text now: `font_atlas_demo_dpr2`, `ui_game_demo_dpr2` (2D lane / font atlases), `dom_text_dpr2` (glyphs page, 800×200 →
1600×400), `dom_delvehold_dpr2` (Delvehold's menu, 1000×600 → 2000×1200), all bit-identical.

**`--present-capture` under load** failed ~1 run in 3: wgpu-native returned `Occluded` (the window was not visible yet /
covered) on the capture frame. The capture now keeps that frame's image and presents it again on the next frames until
the surface hands out an image (no new frame is rendered meanwhile; a `--shot` run closes after it), and prints the
acquire status (`GpuSurface.LastAcquireStatus`, new in the RHI).

### Engine fixes found on the way

- **Texture names are recycled** (`RhiGl.GenTexture`, lowest first, as GL drivers do): Netherreign's title menu re-creates
  its overlord stage texture while an `<img>` keeps the disposed one, whose name GL hands straight to the new texture; with
  names never reused the stale name read the white fallback (an opaque white panel on WebGPU).
- **Orphaned element buffers** were bound at offset 0 (`SetIndexBuffer(…, eb.Base)`): SpriteBatcher batches after the first
  read the wrong indices. **Orphaned buffers promote by a GPU copy** at the end of the encoder (was: a CPU copy of the data
  + a second upload after the submit).
- **`GpuGlslProgram.Put<T>` boxed every uniform write** (`Equals(object)` in a generic): now `EqualityComparer<T>`; with
  `StreamSlots` and a reused bind-group lookup key, `check_ui`'s full-screen UI allocations went 137 595 → 0 B/frame.
  `RhiImGui` keeps its bind groups per ring buffer and its staging arrays (was: a bind group + two arrays per frame).
- **Scissored clears on depthless targets** use a colour-only clear program (wgpu v29 rejected `gl_FragDepth` without a
  depth attachment and crashed three's PMREM).
- **Draw counts.** `[capture] … draws=` and `--bench`'s `drawCalls` on WebGPU now include draws issued during update (a web
  page's / ThreeApp's `renderer.render`), as GL's bench did.

### Performance (WebGPU vs GL, M4; machine shared with other sessions)

| | GL | WebGPU |
|---|---|---|
| three_autobatch window frame: draw calls (204 multi-draw ranges) | 49 GL draws (104 sub-draws) | 49 engine draws → **100 WebGPU draws** with multi-draw-indirect (34 indirect calls), 178 looped, 266 with autoBatch off |
| Netherreign (tsnet) main scene: multi-draw ranges | — | 669 ranges → 35 WebGPU draws |
| Netherreign (tsnet) steady-state draws, autoBatch off → on | — | 1768 → 229 per frame |
| DOM per-frame cost (check_dom median: style + layout + paint + submit) | 1.61–1.78 ms | **1.12 ms**; `gpu.draw` 0.42–0.44 vs ≈ 0.80 ms |
| ui_game_demo HUD (8 UI draws): update / render | 0.31–0.35 / 0.33–0.41 ms | 0.21–0.22 / 0.36–0.39 ms; 0 B/frame on both |
| TerrainGame (TileMap + SpriteBatcher) render | 0.09 ms | 0.18 ms |
| Hand ports' HUD frames, WebGPU draws (= GL's calls) / submits | — | Netherreign 238, NovaRoma 141, DarkerBelow 195, ui_game_demo 118 / 2 submits, 0 hazard submits |
| Delvehold, 230 frames warm | 3.9 s | 5.2 s |

### Deferred WebGPU-device work (all on v29; none blocks a picture) — items 1, 2, 3 and 5 done in wave 3 (§12); 4 needs wgpu

1. **GPU timer queries** behind `GfxContext`'s query objects (pass timestamp writes + resolve + readback; the device has
   `TimestampQuery`): `BDV_DOM_GPUTIME=1` reads 0 on WebGPU today.
2. **Stencil test** in pipelines: `DepthStencilState` front/back stencil ops + reference + `Depth24PlusStencil8` stencil
   load/clear in `WgpuObjects` (today a fixed `Keep` face state); `RhiGl` keeps the GL state for it. No engine pass uses it.
3. **MSAA**: `RenderPipelineDesc.SampleCount` + resolve attachments exist in the RHI; `RhiGl` ignores renderbuffer sample
   counts (no engine target asks for MSAA).
4. **Metal fast math** (batched vs one-by-one three programs land ~70 edge pixels differently): wgpu-native v29 has no
   option for `MTLCompileOptions.fastMathEnabled`; needs a wgpu-native change (or naga MSL `invariant` plus identical
   expression trees in both programs).
5. **Base-instance draws in `GfxContext`** (`DrawArraysInstancedBaseInstance`: WebGPU has `firstInstance` natively, GL 4.1
   doesn't): would let DomGpu drop its per-batch-start vertex arrays.
6. Done on v29 in this wave: `RenderPipelineDesc.StripIndexFormat` (indexed strips), `CAMetalLayer.contentsScale` sync,
   `LastAcquireStatus` (Occluded named), multi-draw-indirect from `RhiGl`.

### Coverage (`dotnet run tools/check_backends.cs`)

GL | WebGPU | diff strips: `~/Desktop/Work/bdv-architect/netherreign/shots/webgpu/backends/<scene>_gl_vs_webgpu.png` (+ that
run's `coverage.md`). 2026-10-07, M4, `--repeat-gl` (a second GL run shows which scenes are not deterministic on GL).

| Scenes (48, all **Required**) | > 8 / > 24 | |
|---|---|---|
| wave 1's 26 (webgpu_demo … darkerbelow_smoke) | 0.00–0.03 % | unchanged |
| **three.js:** three_materials, three_rt_targets, three_points, delvehold_terrain, delvehold_monsters | 0.00 % | were 98–100 % (three_points new) |
| **2D lane / game UI / fonts:** hello2d, ui_game_demo, font_atlas_demo, + `--dpr 2` font_atlas_demo_dpr2, ui_game_demo_dpr2 | 0.00 % | were 17 / 37 / 7.6 % |
| **hand ports' HUDs:** novaroma_ui, darkerbelow_hud, netherreign_quick (HUD visible, Tol 4.5 / 2.0) | 0.00 %, 0.12 %, 2.05 % | netherreign_quick: GL vs GL 2.86 % (portal VFX); the HUD itself matches; was 74 % |
| **Delvehold:** delvehold_title, delvehold_ui, delvehold_quick (Tol 6 / 5) | 0.00 %, 0.08 %, 4.37 % | quick: GL vs GL 2.71 % (heroes' AI, portal, portraits); was almost black |
| **DOM at 2×:** dom_text_dpr2, dom_delvehold_dpr2 | 0.00 % (max 0) | |
| **tsnet (TypeScript) games, `--vt`:** tsnet_netherreign_menu, tsnet_netherreign_quick, tsnet_darkerbelow_menu, tsnet_novaroma_quick | 0.00 %, 0.00 %, 0.00 %, 0.08 % | Nova Roma: a few alpha-cutout pixels of a banner cloth |

| Gates (18) | GL | WebGPU |
|---|---|---|
| **Required:** check_render 9, check_cutout 3, check_culling 3, check_lod 3, check_shaderhooks 21, check_postfx 6, check_particles 4, check_animation 41, check_canvas 31 | all pass | all pass |
| **Required since wave 2:** check_three 43, check_three_rt 27, check_autobatch 7 (`--quick`; the full gate with Netherreign passes too), check_fonts 22, check_ui 56, check_css 60, check_dom 58, check_webapp 27 | all pass | **all pass** (were 23 aborted · 5 · 6 · 20 · 45 · 55 · — · —) |
| check_parity (Tracking) | 14/14 | 13/14: "draw range vs three" hinges on one edge pixel (max 87 vs ≤ 24) — GL flips between 9 and 87 run to run, WebGPU always lands on 87 |

Outside `check_backends`, on both backends: `check_webgpu` (37 checks incl. the wave 2 scenes and multi-draw-indirect),
`check_webapi`, `check_tsnet_web --quick` (menu / Netherreign quick start / Darker Below vs Chrome: the same deltas on
both). check_ui's "full screen UI CPU < 1 ms" now measures uncapped (`--bench`): in a vsync-paced window macOS clocks the
idle main thread down and WebGPU's frames leave it idler than GL's driver does — the same UI code read 1.6–4.5× slower
and a fixed ALU loop beside it 1.5–2× slower; uncapped, UI update + render is 0.33 ms on GL and 0.43–0.63 ms on WebGPU.
check_dom's "incremental = full repaint" differed once by 170 px on WebGPU (2.4k-element page) and passed in 2 gate reruns
and 8 direct repeats: intermittent, not reproduced.

## 12. Phase B wave 3: the editor and the live host, the performance architecture, device completeness

Wave 3 finished the migration.
- **Every subsystem renders on WebGPU, the same as on GL**, including the docked editor, the Project Manager and the live
  host with hot reload.
- **Package 11, the performance architecture**, is in:
  - persistent per-object GPU data, compute frustum culling and indirect draws in the normal `MeshRenderer` path;
  - cached static shadows;
  - asynchronous submission;
  - fixes for the shader codegen that made WebGPU frames GPU-bound.
- **The WebGPU main thread** is at parity with GL in three games (±10 %, either side) and 13–43 % below it in the others; the 60k-object stress scene is 1.4× lower (table below).
- **The device work wave 2 deferred is done:** stencil, MSAA, wireframe, GPU timer queries, base-instance draws.

GL rendering is unchanged except for two intended fixes, listed under "GL behaviour changes" below.

### The editor and the live host on WebGPU (package 9)

The docked editor and the live host run on WebGPU:
- the editor: F1, `--editor`, `tools/bdv-editor <target> -- --webgpu`, or `BDV_BACKEND=webgpu tools/bdv-editor …`;
- the live host: `tools/bdv-live <target> -- --webgpu`; the host's `/status` shows `run.backend`.

Every panel works: the Viewport (the game rendered into a texture shown in ImGui), gizmos, picking, the selection outline, the grid, Unlit / Wireframe shading, the scene / assets / data / code panels, thumbnails, Dev Views, Sound Hall and the Project Manager.

- **`RhiImGui` is a complete ImGui backend on the RHI.**
  - **Textures.** An ImGui image ID is an engine / RhiGl texture name, resolved through `RhiGl.ResolveImGuiTexture` (`Graphics/Rhi/Engine/RhiGl.Editor.cs`). Each image is drawn with its texture's own sampler, as GL does. One bind group is cached per texture: rebuilt when the texture is re-created or its sampling changes, dropped after about 90 unused frames.
  - **Font atlas.** Its ID is `1L << 40`, so it can never collide with a texture name. It is built with the editor's io configuration (docking, no imgui.ini, fonts scaled for the pixel ratio) and rebuilt in place after F1; an old atlas is released only after the next submit.
  - **Input** follows Silk's controller: its key table, text input, mouse buttons / position / wheel, and the same frame sequence. It also sends the `ImGuiMod_*` key events ImGui 1.91 needs (`ImGuiModifierKeys`).
  - **Drawing.** Empty frames draw nothing. A 1/32 px vertex nudge resolves 1× text rows the way GL does (the image is drawn upside down, §2).
- **The editor** (`Editor/Engine.Editor.cs` hooks, called from `Core/Engine.WebGpu.cs`): the game renders into the Viewport panel's texture through `Gfx.Ctx`, then the editor UI through `RhiImGui`.
  - The editor's GPU code goes through `Gfx.Ctx`: viewport target, overlays, thumbnails, readbacks.
  - Thumbnails are read back in batches on WebGPU, one CPU/GPU sync per batch: there is no fence or PBO.
  - Wireframe uses `glPolygonMode` (device completeness, below).
- **The live host** (`Dev/Engine.Live.WebGpu.cs`, `RunHostedWebGpu`).
  - The run's backend comes from `--webgpu` in its own arguments or from `BDV_BACKEND`.
  - It gets a headless device and a back buffer of exactly `Size × dpr`, with the same ops as GL (frame / readback / stats / capture / editor, plus `backend`).
  - **Presenting is by readback.** The IOSurface zero-copy path is GL-only: wgpu-native cannot render into an IOSurface. At 2400×1520 @2× the editor host spends about 18 ms a frame presenting (readback 10–17 ms, upload 5–7 ms), against about 1 ms on GL. `GpuDevice.ReadTexture(texture, Span<byte>)` (new) reads into the caller's buffer through a persistent staging buffer: 4800×3040 RGBA8 went from 11–14 to 5–6 ms.
  - **Hot reload.** Teardown destroys the device (`wgpuDeviceDestroy` + a poll), because games never dispose their `Shader`s and those keep textures alive. GPU memory grows +5.5 MB per reload, against +130 MB without the destroy (Netherreign smoke, 20 reloads). The rest is pipelines and bind groups nothing releases.
- **GL input fix (the one GL behaviour change from the editor work).** Silk 2.23's controller writes `io.KeyCtrl` and friends, which ImGui 1.91 overwrites from `ImGuiMod_*` events Silk never sends. So every Ctrl/Cmd/Alt editor shortcut was dead on GL. `Core/Engine.cs` now feeds the same modifier events. Checked in a real GL window: Ctrl/Cmd+P toggles play, typing in fields works.
- **Coverage.**
  - check_editor 48/48 GL, 49/49 WebGPU (input checks added); check_live 11/11, 12/12; check_project_manager 17/17, 18/18; check_sound_hall 13/13, 14/14; check_editor_assets 35/35, 36/36. Each WebGPU run has one extra "runs on WebGPU (hosted)" check.
  - `sketches/editor_input_test.cs` (new) checks shortcuts, typing and F1 in a real window.
  - New Required `check_backends` rows: `editor_hello3d`, `editor_hello3d_dpr2`, `editor_starter`, `editor_netherreign`, `project_manager`, `project_manager_dpr2`. They differ from GL by 0.00–0.03 % of pixels > 8 (grid z-fighting); text at 2× is identical. They use the new target kind `editorhost:` (tools/Live `--editor --offscreen`, screenshot through `/editor/screenshot?what=editor`) and `Ignore` rectangles that grey out the console text and the fps counter.
- **Shots.** `shots/webgpu/wave3/`:
  - `editor_{hello3d,hello3d_dpr2,starter,netherreign}_gl_vs_webgpu.png`;
  - `project_manager{,_dpr2}_gl_vs_webgpu.png`;
  - `editor_netherreign_selection_gizmo_gl_vs_webgpu.png`, `editor_wireframe_gl_vs_webgpu.png`;
  - `sound_hall_dpr2_gl_vs_webgpu.png`, `editor_window_retina_gl_vs_webgpu.png` (real windows, 0.04 %).

### Package 11: the performance architecture

WebGPU exists to give the main thread less to do per frame than GL. After wave 2 it did not, and several games were
GPU-bound only on WebGPU. Package 11 fixes both: the table below comes from `tools/bench_backends.cs`.
- Everything here is WebGPU-only, behind `Gfx.IsRhi` or the device caps, and on automatically.
- Each part has a kill switch for A/B tests.
- The GL path is unchanged.

| Part | What | Kill switch |
|---|---|---|
| Const arrays → uniforms | `GlslTranslator.ConstArraysToUniforms`. A global `const` array (scalar / vector / matrix) read only as `name[i]`, with at least one non-constant index, becomes a frame-block uniform whose default is its initializer. `GpuGlslProgram.WriteDefault` writes arrays, and `T[N](…)` initializers keep every element. **Why:** glslang → SPIR-V → naga copies a dynamically indexed const array into function memory at every access. Netherreign's terrain splat tables and NovaRoma's `uPal` / `uMark` palettes made the 1280×720 main pass cost 20+ ms of GPU: frames of 22 / 30 ms against GL's 5–7. | `BDV_CONST_ARRAYS=keep` |
| Shader runtime checks | Modules are created through `wgpuDeviceCreateShaderModuleTrusted` (`WgpuDevice.ShaderRuntimeChecks`), default `bounds`: bounds checks without `ForceLoopBounding`. wgpu's loop counters stopped Metal from optimising loop-heavy shaders. NovaRoma frames went 5.0 → 2.8 ms, tsnet Nova Roma 5.0 → 2.9 ms. `none` measured the same as `bounds`. GL has no loop bounding either. | `BDV_WGPU_SHADER_CHECKS=full\|bounds\|none` |
| GPU scene | `Core/MeshRenderer.GpuScene.cs` + `Graphics/Rhi/Engine/RhiGpuScene.cs`: persistent per-object GPU data, compute culling, indirect draws (below). | `BDV_WEBGPU_GPUSCENE=0` |
| Static shadow cache | Static GPU-scene casters are rendered once into a cached depth map. Each frame the cache is copied into the shadow map and dynamic casters are drawn on top. | `BDV_WEBGPU_SHADOWCACHE=0` |
| Async encoding | `RhiGl.Async.cs`: finished stretches of the frame are finished and submitted on a worker thread. | `BDV_WEBGPU_ASYNC=0` (`BDV_WEBGPU_ASYNC_DEPTH=1\|2`, default 2) |
| Upload arena | Buffer uploads land as one staging write plus copies per submit. wgpu stages every `queue.writeBuffer` on its own, at ≈ 10–20 µs a call. | `BDV_WEBGPU_UPLOADARENA=0` |
| Frames in flight ([wyrdmark-perf-render] round 2) | EndFrame lets the CPU run 1 frame ahead (was 2): every frame in flight keeps its Metal command buffers (two per pass) alive and Metal pools their storage at the most ever alive — WYRDMARK hut 525 → 353 MB IOAccelerator at the same frame interval. docs/native/perfrender.md | `BDV_FRAMES_IN_FLIGHT=1\|2\|3` (default 1), bench toggle `inflight` |
| Upload belt ([wyrdmark-perf-render]) | The arena's job — the uniform ring's and the multi-draw args' bytes included — is copied into a recycled `GpuUploadChunk` (MapWrite \| CopySrc, created mapped, `mapAsync` again right after its submit) instead of a `queue.writeBuffer`: no per-call staging MTLBuffer, no pending-writes command buffer. Board 6 → 0 queue writes / frame, main thread −0.14 ms; game spawn route 12 → 2 / frame, −0.18 ms frame. docs/native/perfrender.md | `BDV_WEBGPU_BELT=0`; `BDV_WEBGPU_SPLIT_COST` (async split threshold, default 64) |
| Per-draw trimming | `VertexSlotCache` skips vertex / index buffer sets that did not change. `GpuGlslProgram.UnitMask` syncs only the texture units the program reads. `VaoLayout.For` restricts vertex layouts to the program's inputs. | — |
| Offscreen preview pacing | An offscreen run (captures, `--offscreen`) presents its window preview at most every 50 ms, without vsync. | — |

#### The GPU scene

- **Which objects.** Plain opaque `MeshComponent`s of the normal render path (not three.js order, not automatic batching). They must have:
  - no per-object shadow overrides, and default depth / blend state;
  - no mirroring, and indexed triangles;
  - a material with an instanced program.

  Only the (mesh, material) pairs GL itself instances qualify (≥ `InstanceThreshold` copies). The GPU scene draws them with the **same instanced program** GL's automatic instancing uses, so pictures and depth values stay GL's. A lone object keeps the CPU lane and the static program: on WebGPU the instanced and static programs round a few depth values differently.
- **Data.** Each object has one slot with two records:
  - the instance record: model and normal matrix, 25 floats, in the instanced programs' layout;
  - the cull record: the world AABB centre and extents exactly as `Frustum.Intersects` computes them, plus flags and bucket.

  The renderer collects them during its scene walk (`MeshRenderer.Collect` → `GpuCollect`). It rewrites a record only when the world matrix, the mesh bounds, the mesh or the material changed. **A static object costs one matrix compare per frame and no GPU upload.** Changed records go up as one dense patch array (through the upload arena), and a compute dispatch scatters them into the persistent buffers. Slots of objects no longer seen are freed.
- **Culling and draws.**
  - A compute pass (`RecordCull`, recorded before the shadow pass) tests every live record against the camera frustum and the sun's light box (`ShadowMap.PassLightViewProj`).
  - It appends each bucket's visible instances into a compacted instance buffer, counting them with atomics into the bucket's `DrawIndexedIndirect` arguments.
  - Each bucket is then **one indirect draw per pass**, whatever its object count (`Mesh.DrawIndirectGpu` → `RhiGl.DrawElementsIndirect`).
- **Checked by `check_webgpu`** on `sketches/gpuscene_check.cs`: 3,210 objects, 243 of them moving across the frustum edges, with cutout and hooked materials.
  - The GPU's visible set equals `MeshRenderer`'s CPU frustum test object for object, for camera and light: `GPUCULLCHECK … mismatches=0`.
  - The GPU-scene picture equals the CPU lanes' (0.000 % > 8) and GL's (0.004 %).
- **Diagnostics.** `GpuSceneDiagnostics` (public): `RequestCullCheck()`, `LastCullCheck`, the shadow cache's counters. `BDV_GPUSCENE_LOG=1` prints them.

#### Static shadow cache

- **Bake.** Casters unchanged for 30 frames are static. They are drawn into the cleared shadow map, which is then copied into a cache texture. For this, Depth32Float GL textures can now be copy destinations.
- **Other frames.** The cache is copied into the shadow map instead of clearing it. Only dynamic casters, plus every caster of the CPU lanes (skinned, LOD, flagged, instanced components), are drawn on top.
- **Same map.** Depth is the minimum over casters, so the map equals the uncached one bit for bit: `check_webgpu` cached vs uncached gives peak 0, with a moving caster sweeping the static ones.
- **Re-bake** when any of these happens:
  - the light view-projection or the map texture changes;
  - a baked caster changes (it moves or leaves, or its mesh / material / shadow state changes);
  - more than 5 % of the casters became static since the last bake.

#### Async encoding (the parallel command encoding that pays)

wgpu v29 records cheaply. Its real work — validation and Metal encoding — happens in `CommandEncoder.Finish`, then `Queue.Submit`, and that is 16–30 % of the WebGPU main thread in the games. The GL model records one serial command stream, so the parallelism that pays is splitting the frame:
- at a pass boundary, once the open encoder holds enough work (draws + 8 per pass ≥ 64) and fewer than two encoders are in flight, it is handed to a submission thread that finishes and submits it;
- a new encoder is opened for the rest of the frame.

Order and hazards:
- Every other submit (Flush, the end of the frame, hazards) first waits for the jobs in flight.
- Each job has its own upload staging.
- A texture upload into a texture a job in flight reads waits for that job (`WaitPendingFor`).
- Objects buried while a job was recorded are disposed after its submit.
- Encoders with GPU timer queries stay synchronous.
- A split asked as async that turns synchronous (a timestamp resolve due, a ring overflow) waits for the jobs in flight first, like every other synchronous submit. `[mal1211-verse impostor-mips]`: it used to skip the wait when the worker had room, so it was submitted ahead of the queued encoder and then drained the graveyard (and a ring overflow's buffer swap) under it. MALLEUS's impostor bake crashed at boot ("Texture … has been destroyed" in QueueSubmit): the dilate passes into the array were still queued when its mip growth's old storage was freed. `BDV_GPU_TALLY=1` logs each such downgrade (`ASYNC->SYNC submit with N encoder(s) still in flight`); with it, `BDV_GPU_TALLY_FORCESYNC=N` forces every Nth async split made while an encoder is in flight to go out synchronously (a test of this rule).

Netherreign: 5.45 → 4.46 ms of main thread. Recording on several worker threads (§10's mt-ssbo) would need parts of the frame that share no GL state; the GL-model context has none, so it is not done.

#### Findings

- **The GPU-bound WebGPU frames came from shader codegen, not the API:** const arrays and loop bounding (above). tsnet Netherreign stays GPU-bound (frame 7.3 vs 5.3 ms on GL). A Metal trace shows vertex work at 3.8 ms/frame vs 1.9 on GL, in the nature layer's programs (BatchedMesh with per-vertex wind, MeshStandardMaterial). It is neither the runtime checks nor `-O`. Not fixed.
- **Delvehold's "230 frames: 5.2 s vs 3.9 s" was presentation pacing.**
  - **Cause:** an `--offscreen --shot` run on WebGPU acquired and presented the window surface every frame, and the window server hands surface images back at the display refresh, vsync or not. That is 16.6 ms a frame, while GL's offscreen path is not paced (9.6 ms).
  - **Startup was already faster on WebGPU:** 10 frames in 1.70 s vs 2.11 s.
  - **Fix:** offscreen runs present at most every 50 ms. 230 frames now take 2.9–3.6 s on WebGPU vs 4.2–4.9 s on GL.
- **Stale vertex offsets after a mid-draw submit** (an old bug the async split made likely): `RhiGl.Draw` took vertex buffer offsets before `EnsurePass`, which may submit. Fixed.
- **Stale vertex-array attributes vs indirect draws:** a mesh shared with an `InstancedMeshComponent` kept its per-instance stream enabled. wgpu skips an indirect draw whose instance-rate buffers don't cover it. Vertex layouts now carry only the program's inputs.
- **Fixed while integrating:**
  - **Per-draw garbage on WebGPU.** `VaoLayout.For` declared lambdas that capture the mask, and C# allocates that closure at the start of the method, so it ran on every draw (~30 B). The lambdas now live in `Derive`, and every mask's derived layout is kept.
  - **Per-submit copy lists.** Synchronous submits did not recycle the upload arena's copy list.

  check_ui's "full screen UI allocations" is back to 0 B/frame on WebGPU (it measured 280–656).
- **The frame's last Finish + Submit also goes to the submission thread** (`RhiGl.FlushAsync`). It overlaps the surface acquire, or the pacing wait in `--bench`. Captures, hosted runs and present captures stay synchronous; `BDV_WEBGPU_ASYNC_FRAMEEND=0` turns it off. Hand ports and Delvehold lost 0.1–0.35 ms of main thread.
- **The stress scene's remaining main thread is the scene walk, the same on both backends.**
  - WebGPU render 5.4 ms (`BDV_DRAWSTATS=1`): matrix rebake 1.6 ms, `MeshRenderer` collect walk 2.4 ms, everything else (lists, shadows, all draws) ≈ 1.2 ms.
  - GL render 8.3 ms: rebake 1.6 ms, collect 2.5 ms, drawing 4.3 ms (lists 0.7, shadow pass 1.3, opaque ≈ 2.3).
  - **So drawing costs 3.5× less on WebGPU, and the 60 000-object walk is what is left.** The next step is to make static objects cost nothing on the CPU too: an opt-in `SimObject.Static` subtree whose matrices are baked once and that `Collect` skips while its GPU-scene records stay alive (both backends benefit from the rebake part).

### Benchmark: GL vs WebGPU (`tools/bench_backends.cs`)

`dotnet run tools/bench_backends.cs -- --rounds 3 [--rows a,b] [--out table.md] [--png chart.png] [--env K=V] [--no-build]`.

Retina: `--dpr 2` measures every row at devicePixelRatio 2; `--dprs 1,2` measures both and adds a scaling table that
flags a row whose frame grows more than its pixels (interval ratio > 4.5) or whose CPU work grows with them (exit code 3).
`--rows tsnet` selects the eight tsnet games, `--backends webgpu` one backend. The quick sweep (docs/TSNET.md §10.9):
`--rows tsnet --dprs 1,2 --backends webgpu --rounds 1 --frames 240 --size 1470x815`.

**Method:**
- Release builds, 1280×720, uncapped `--bench 300` after 240 warm-up frames (`--bench-warm-frames`), `--fixed-dt` for engine rows and the `--vt` virtual clock for tsnet rows.
- Three interleaved rounds (GL, WebGPU, then the other way round); each cell is the minimum of the runs' medians.
- **main thread** = main-thread CPU ms per frame (`CLOCK_THREAD_CPUTIME_ID`); **frame** = the median frame interval.
- Draws: engine draw calls, then WebGPU draws / render passes / submits per frame.

**Conditions:** Apple M4 MacBook Air (fanless), 2026-10-12 13:09, final code, load 3–7 from other sessions.
**Range** = the WebGPU / GL ratio over the three full or partial runs of the final hours (11:57, 12:00, 13:09).
A 12:10 run is excluded: another application held a core at 100 %, and the same GL row varied 2× between runs.

| Row | main thread GL | main thread WebGPU | WebGPU / GL (range) | frame GL | frame WebGPU | draws | WebGPU draws / passes / submits |
|---|---|---|---|---|---|---|---|
| Netherreign (hand port, `--quick --seed 7`) | 4.21 | **4.27** | 1.01 (0.97–1.01) | 4.10 | 4.16 | 366 | 395 / 20 / 4 |
| NovaRoma (hand port, `--quick --seed 1234`) | 1.08 | **1.18** | 1.09 (0.83–1.09) | 1.71 | 2.78 | 160 | 162 / 21 / 3 |
| DarkerBelow (hand port, `--quick crypts --seed 3`) | 3.12 | **2.72** | 0.87 (0.62–0.87) | 3.06 | 4.12 | 405 | 391 / 17 / 3 |
| Delvehold (three.js + DOM, `--quick --seed 7`) | 1.92 | **1.96** | 1.02 (0.99–1.09) | 1.77 | 2.15 | 95 | 95 / 33 / 3 |
| Netherreign (tsnet TS) | 5.15 | **4.02** | 0.78 (0.78–0.79) | 4.98 | 7.46 | 229 | 233 / 34 / 4 |
| Darker Below menu (tsnet TS) | 2.57 | **1.46** | 0.57 (0.57–0.62) | 2.56 | 3.04 | 245 | 248 / 34 / 3 |
| Nova Roma (tsnet TS) | 1.57 | **1.20** | 0.77 (0.77–0.95) | 1.84 | 2.70 | 62 | 61 / 32 / 3 |
| **Stress scene** (`sketches/stress_scene.cs`: 60 000 objects, 10 % moving, 48 meshes × 240 materials, sun shadows) | 10.36 | **7.30** | 0.71 (0.68–0.71) | 10.38 | 7.44 | 482 | 482 / 5 / 2 |

Chart: `shots/webgpu/wave3/bench_main_thread.png`.

**Reading it:**
- **Exit criterion "WebGPU ≤ GL in every game": not reliably met.**
  - Netherreign, NovaRoma and Delvehold are at parity: within ±10 %, on either side of GL from run to run on this machine.
  - DarkerBelow and the three tsnet games are clearly lower: 13–43 %.
- **The stress scene is 1.4× (main thread) and 1.6× (render: 8.4 → 5.3 ms).** That is not the large margin the wave aimed for. Drawing itself is 3.5× cheaper (lists + shadows + draws ≈ 1.2 vs 4.3 ms). What is left is the 60 000-node scene walk, which costs the same on both backends: matrix rebake 1.6 ms + `MeshRenderer` collect 2.4 ms (package 11 Findings; the fix is opt-in static subtrees).
- **Frame time.** In several rows the WebGPU frame is longer than GL's although the main thread is not:
  - NovaRoma 2.8 vs 1.7 ms, tsnet Netherreign 7.5 vs 5.0, tsnet Nova Roma 2.7 vs 1.8, DarkerBelow 4.1 vs 3.1.
  - These frames are GPU-bound on WebGPU: NovaRoma's WebGPU `wait` is 1.6 ms a frame, and tsnet Netherreign's nature-layer vertex work is 3.8 vs 1.9 ms per frame (a Metal trace).
  - The cause is naga → MSL codegen of loop- and branch-heavy shaders. The two big causes (const arrays, loop bounding) are fixed; the rest is open.

**Earlier rows, for scale:**
- before package 11, wave 2: Netherreign frames of 22 ms and NovaRoma of 30 ms on WebGPU (GPU-bound) vs 5–7 ms on GL;
- Delvehold's 230-frame shot: 5.2 s on WebGPU vs 3.9 s on GL; now 2.9–3.6 s vs 4.2–4.9 s;
- the engine scene bench (§10): 5,000 objects, 6.5 ms on WebGPU vs 12.8–14.4 ms on GL.

### Device completeness

Everything wave 2 deferred, except Metal's fast math, now runs on WebGPU through `Gfx.Ctx` and gives GL's picture. `sketches/webgpu_device_test.cs` covers all of it on both backends: the `check_backends` row `webgpu_device` is Required, max difference 1 level, 0 wgpu errors with `BDV_WGPU_DEBUG=1`. Shot: `shots/webgpu/wave3/device_features_gl_vs_webgpu.png`.

| GL | On WebGPU now (`RhiGl.Wave3.cs`) |
|---|---|
| **stencil test**: `glEnable(GL_STENCIL_TEST)`, `glStencilFunc` / `glStencilOp` / `glStencilMask` | Mapped to the pipeline's depth-stencil state. Both faces work as GL sets them, with the read and write masks. The pipeline key packs it as `PipelineState.StencilKey`. The reference is dynamic pass state (`GpuRenderPass.SetStencilReference`), so changing only the reference doesn't build a new pipeline. A target without a stencil aspect passes, as on GL. |
| `glClear(GL_STENCIL_BUFFER_BIT)` | The next pass's stencil load op (`DepthAttachment.StencilLoad` / `ClearStencil`). |
| stencil contents across passes | Once a draw or a clear has written a depth-stencil texture, its later passes **load** the stencil. Other textures still clear it to 0 (as before wave 3, and cheaper on tile GPUs). |
| scissored or partially masked stencil clears | Clear the whole stencil (reported once). |
| `glPolygonMode(GL_LINE)` | Wireframe pipelines through wgpu-native's `PolygonModeLine` (`RenderPipelineDesc.PolygonMode`, `WGPUPrimitiveStateExtras`). The device enables the feature when the adapter has it; Metal has it. `GL_POINT` draws filled (reported once). |
| `glRenderbufferStorageMultisample` (new in `GfxContext`) | A 4× multisampled render target. WebGPU offers only 1 and 4: other counts become 4, reported once. Pipelines carry the target's sample count (`PipelineState.SampleCount`, `Target.SampleCount`). |
| `glBlitFramebuffer` from a multisampled framebuffer | A resolve pass. It resolves straight into the destination when the blit is a 1:1 same-format copy; otherwise it resolves into a temporary texture, then copies or blits from it. Blitting into a multisampled target is not supported (reported once). |
| `GL_TIME_ELAPSED` query objects | GPU timestamps at the start and end of every render pass recorded while the query is active. Apple GPUs sample counters only at pass boundaries, so `BeginQuery` / `EndQuery` end the open pass. Slots accumulate over the frame's submits, asynchronous ones included, and are resolved once (`GpuCommandEncoder.ResolveQuerySet`): at the end of the frame, when a result is asked for, or when the set runs full. They are read back through reusable non-blocking readbacks. `GL_QUERY_RESULT_AVAILABLE` polls; `GL_QUERY_RESULT` flushes and waits, as GL does. Other query targets read 0 (reported once). `BDV_DOM_GPUTIME=1` now reports real GPU time on WebGPU. |
| frame GPU time | `RhiGl.FrameTiming` / `GpuFrameMs`, shown in the WebGPU stats box on the CPU line (`render CPU x ms  GPU y ms`), so the box keeps its height and gates crop it as before. It is on while the stats box is shown, or with `BDV_WEBGPU_GPUTIME=1`. The frame's first render pass writes a begin timestamp and every pass an end timestamp; the value is the last end − the first begin. Two things were tried first and fail on Metal: a marker pass at the frame's end writes nothing (Metal samples a pass's end counter when its fragment stage ends, and an empty pass has none; an empty compute pass is elided), and so does a no-op draw with no writes. Slots are resolved once per frame, at `MarkFrameEnd()`, into a ring of reusable readbacks (`GpuDevice.CreateReadback`), with no allocation per frame. Measured: webgpu_demo 0.3–1.5 ms. |
| base-instance draws: `DrawArraysInstancedBaseInstance`, `DrawElementsInstancedBaseVertexBaseInstance` (new in `GfxContext`; GL 4.2, so WebGPU only: check `SupportsBaseInstance`) | WebGPU's `firstInstance`. Caveat: translated `gl_InstanceID` includes the base, which GL's does not. The DOM painter now draws each batch with its first instance as the base instance, and wave 2's vertex array per batch start (`BDV_DOM_NOSTARTVAOS`) is gone. `BDV_DOM_NOBASEINSTANCE=1` re-points the attributes instead, for A/B. GL keeps re-pointing (no GL change). check_dom passes on WebGPU; per-frame DOM cost is 0.71 ms (median; load ≈ 9). |

**RHI additions** (both backends compile; the GL RHI backend ignores stencil, polygon mode and timestamps — the engine's GL path is OpenGL itself):
- `DepthStencilState.StencilEnabled` / `StencilFront` / `StencilBack` / masks, `StencilFaceState`, `GpuStencilOperation`;
- `RenderPipelineDesc.PolygonMode` (`GpuPolygonMode`);
- `DepthAttachment.StencilLoad` / `ClearStencil` (null = cleared to 0, the old behaviour);
- `RenderPassDesc.Timestamps` / `TimestampBegin` / `TimestampEnd`, and `GpuCommandEncoder.BeginComputePass(label, set, begin, end)`;
- `GpuQuerySet`, `GpuDevice.CreateTimestampQuerySet`, `TimestampPeriodNs`, `ResolveQuerySet`, `BufferUsage.QueryResolve`;
- `GpuDevice.ReadBufferAsync` → `GpuPendingRead` (one-off), `GpuDevice.CreateReadback` → `GpuReadback` (reusable, allocation-free), `GpuDevice.ReadTexture(texture, Span<byte>)` (a persistent staging buffer, for per-frame readback);
- `GpuTexture.SampleCount`, `GpuRenderPass.SetStencilReference`;
- `Caps.TimestampQuery`, `Caps.PolygonModeLine`, `Caps.MultisampleCounts`.

The enums are named `Gpu*` so they never clash with Silk's `PolygonMode` / `StencilOp` in files that use both namespaces.

**wgpu-native v29 trap:** `wgpuQuerySetDestroy` followed by `wgpuQuerySetRelease` panics in wgpu-core ("Cannot remove a vacant resource"; seen with the debug library). Query sets are only released.

**Netherreign's notification-panel row (wave 2's last HUD difference) was a GL bug, now fixed on GL.**
- **Where:** `.fr-s::before`'s border-image strip, clipped by its panel's overflow clip.
- **Cause:** the UI shader discarded clipped fragments **before** its texture lookups and `fwidth()`. On Apple's GL that leaves the 2x2 neighbours of a discarded fragment with undefined derivatives. The last textured row next to the clip edge (row 456: the frame's line) sampled garbage and vanished.
- **Why WebGPU was right:** it demotes discarded fragments to helper invocations, so derivatives stay defined.
- **Fix:** the clip test now discards at the end of `UiDraw`'s fragment shader. GL then draws the row, and GL equals WebGPU there (max 0).
- **Effect on GL:** this is the one intended GL picture change of this wave. Textured / SDF UI pixels next to a clip rect can gain their correct last row. check_ui, check_css and check_fonts pass on GL.

**`check_parity` stays Tracking.** Its last difference cannot be fixed in the renderer:
- **The pixel:** "draw range vs three", one silhouette pixel at (456, 403) where the cut end of the half-drawn knot meets its inside.
- **What each renders:** three.js and GL draw the lit outer face there (166/169 red). WebGPU draws the inside face (79), so max = 87 against ≤ 24 allowed.
- **Why:** a rasterisation tie mirrored by the GL-in-memory convention (WebGPU draws the image upside down, §2): the class of the 2D row ties of §11, here on a 3D sliver.
- **GL is not stable either:** it gave 9 twice in this wave and 9 or 87 run to run in wave 2.
- **Option for the user:** gate the check on outlier pixels (≤ 2 pixels over 24) instead of the max. That would make it Required on both backends, but it is a gate change, not a fix.

**Metal fast math (not changed; needs wgpu).**
- **The problem:** batched and one-by-one three.js programs put ~70 triangle-edge pixels on different sides (§11) because Metal compiles MSL with fast math. wgpu-hal's Metal backend creates `MTLCompileOptions` with the language version and `preserveInvariance` only, so `fastMathEnabled` keeps Metal's default, YES.
- **What would expose it:** `fastMathEnabled = NO`, or `mathMode = MTLMathModeSafe` on macOS 15+.
  1. wgpu-hal: an option on shader-module creation (e.g. in `ShaderRuntimeChecks` or a Metal-specific `ShaderModuleDescriptor` flag).
  2. wgpu-core: plumb it through.
  3. wgpu-native: a chained `WGPUShaderModuleDescriptorExtras` (or a `WGPUDeviceExtras` default).
- **Route:** upstream (an issue / PR to gfx-rs/wgpu and wgpu-native); the engine keeps the release binaries and does not fork. `check_autobatch`'s WebGPU edge tolerance stays until then.

### Coverage

`dotnet run tools/check_backends.cs`: full run, scenes + gates, 2026-10-12, M4, after every wave 3 change. **BACKENDS PASS: 72 / 72
Required rows** (55 scenes, 17 gates), 1 Tracking (`check_parity`), 13.9 min. Diff strips:
`~/Desktop/Work/bdv-architect/netherreign/shots/webgpu/backends/<scene>_gl_vs_webgpu.png`.

| Scenes (55, all **Required**) | > 8 / > 24 | |
|---|---|---|
| wave 1 + 2's 48 | 0.00–0.10 % (hello3d 0.02, webgpu_resources 0.03, netherreign_quick 0.07, darkerbelow_hud 0.10, tsnet_novaroma_quick 0.08); delvehold_quick 2.50 % (Tol 6 / 5; GL vs GL ≈ 2.7 %) | unchanged by the GPU scene, the shadow cache and async submission |
| **new:** `webgpu_device` | 0.00 % (max 1) | stencil, MSAA resolve, wireframe, base instance, timer query |
| **new:** `editor_hello3d`, `editor_hello3d_dpr2`, `editor_starter`, `editor_netherreign` | 0.01–0.03 % | the docked editor on the editor host, 1× and 2× |
| **new:** `project_manager`, `project_manager_dpr2` | 0.00 % | |

| Gates (18) | GL | WebGPU |
|---|---|---|
| **Required:** check_render 9, check_cutout 3, check_culling 3, check_lod 3, check_shaderhooks 21, check_postfx 6, check_three 43, check_three_rt 27, check_autobatch 7, check_particles 4, check_animation 41, check_fonts 22, check_ui 56, check_css 60, check_dom 58, check_webapp 27, check_canvas 31 | all pass | **all pass** |
| check_parity (Tracking) | 14/14 | 13/14: the one silhouette pixel (above) |

Outside `check_backends`, on both backends:
- **check_webgpu passes:** 41 checks, including the GPU-scene cull check and cached == uncached shadows.
- **The editor gates pass:** check_editor, check_live, check_project_manager, check_sound_hall, check_editor_assets (editor section).

### GL behaviour changes (wave 3)

1. **UI clip discard moved to the end of `UiDraw`'s fragment shader.** This fixes undefined derivatives next to clip
   rects on Apple's GL.
   - Textured or SDF UI pixels on the row next to an overflow clip can now show their correct value. Netherreign's
     notification panel gains its 1-px frame row, as on WebGPU.
   - check_ui, check_css and check_fonts pass on GL.
2. **Editor keyboard modifiers on GL.** `Core/Engine.cs` feeds ImGui 1.91's `ImGuiMod_*` events, which Silk 2.23 never
   sends. Ctrl/Cmd/Alt editor shortcuts now work on GL; before, they were dead.

Also, not a GL change: `GateKit` now passes `BDV_BACKEND=gl` for GL instead of removing the variable. This is the same
backend today, and stays correct after a default flip.

## 13. Making WebGPU the default: readiness report — **flipped in wave 4 (§14)**

Written before the flip, kept for the record. All three items it asked for landed in wave 4: the GL fallback, the
faster presenter for the editor host (and the reload leak); the GPU-bound frames were accepted (they are unchanged, see
§14 "What is still open"). The hidden GL context is gone too. §14 has the flip as made.

**Recommendation:**
- **Pictures, features and the editor are ready; the main-thread cost is at parity or better in every game.**
- **Before flipping, three items should land:**
  1. a GL fallback when WebGPU cannot start;
  2. a fix for, or acceptance of, the GPU-bound frames listed below;
  3. a faster presenter for the WebGPU editor host.

### What would differ or be missing on WebGPU

- **Pictures.**
  - Every `check_backends` scene is Required and matches GL, including the editor / Project Manager rows and the `--dpr 2` text rows. Every rendering gate passes on both backends except `check_parity`'s one silhouette pixel (§12, Tracking).
  - Remaining classes of difference, all small:
    - **Rasterisation ties land mirrored.** The image is drawn upside down (§2): a 2D textured edge exactly on a row of pixel centres, the parity pixel, 1× ImGui text within ±20 levels (2× is identical).
    - **Metal fast math:** ~70 edge pixels between batched and one-by-one three.js programs (§12, needs wgpu).
- **API limits, reported once when hit:**
  - no sampler LOD bias (the DOM emulates it; `TextureOptions.LodBias` is ignored elsewhere) and no border colours;
  - indexed / instanced `GL_POINTS` with `gl_PointSize` draw at 1 px;
  - no 8-bit indices and no triangle fans (skipped); attribute divisors ≤ 1 (three's `meshPerAttribute` is expanded);
  - depth24plus can't be read back; MSAA counts other than 4 become 4;
  - scissored or partially masked stencil clears clear everything;
  - queries other than `GL_TIME_ELAPSED` read 0;
  - the translated `gl_InstanceID` includes the base instance (GL's doesn't).
- **Performance** (§12 table):
  - The main thread is at parity in Netherreign, NovaRoma and Delvehold (±10 %, either side of GL from run to run), 13–43 % lower in DarkerBelow and the tsnet games, and 1.4× lower on the stress scene.
  - **GPU time is worse in several games** (frame NovaRoma 2.7 vs 1.8 ms, tsnet Netherreign 7.4 vs 4.9, tsnet Nova Roma 2.7 vs 1.8). A vsynced window hides this up to 16.6 ms, but it is a regression for high-refresh displays and heavier scenes.
- **The editor host (`tools/bdv-editor`) presents by readback on WebGPU:** about 18 ms a frame at 2400×1520 @2× vs ~1 ms through GL's IOSurface. Hot reload leaks about 5.5 MB of GPU memory per reload (GL: flat).
- **Startup:** the first launch translates shaders (cold disk cache: ~1–3 s on a big game); warm launches are as fast as GL.
- **The hidden 16×16 GL context is still created in WebGPU mode** (`OnLoadWebGpu`). `Shader` still captures `Gfx.Gl`, and `Save/MaterialLibrary` / `SceneSerializer` test `Gfx.Gl != null` as "a GPU exists". Harmless on macOS; it must go for a platform without OpenGL.
- **Natives:** `natives/wgpu-native/v29.0.1.1` holds macOS arm64 only. Windows and Linux need their libraries in the same layout (§10).

### Other in-repo examples on WebGPU

Run windowed on both backends; frame 90 captured with `--present-capture`. Shots: `shots/webgpu/wave3/other_examples_{1,2}_gl_vs_webgpu.png`.
- **Same picture as GL, no WebGPU warnings, clean exit:** CollisionGame, My3DGame, MyGame, SpritesheetEditor, StressGame, TerrainGame, UnifiedDemo, Valheim. The only differences are game state and timing: random particles, the stats box (WebGPU shows CPU / GPU ms). TerrainGame ran at 60 FPS on WebGPU vs 19 on GL.
- **ColonySim does not build on either backend:** `EquipmentSlot` is ambiguous between `ColonySim.Items` and the engine's `BdvEngine.Gui`. This is already true at the merge base, and the example was not edited.
- **Not run:** WorldSim and HexStrategyGame (the user's own work).
- **Delvehold, Starter** and the three hand ports are covered by `check_backends`.

### Risks

- **No automatic fallback.** If wgpu-native can't load or there is no adapter (an older Mac, a VM, a missing library), `RunWebGpu` throws and the game does not start.
- **Native panics abort the process.** wgpu-native misuse panics in Rust, "panic in a function that cannot unwind", and kills the process with no managed exception. Example found this wave: destroying then releasing a query set. GL errors are soft by comparison. `BDV_WGPU_DEBUG=1` validation in CI-like gate runs catches most of them.
- **Threading.** WebGPU now submits from a worker thread (async encoding). Its ordering rules are documented and covered by the gates, but it is new.
- **Platform:** tested on one machine, an M4 MacBook Air (Metal). No Intel / AMD Mac, no other OS.
- **Measurement noise.** This fanless MacBook Air under shared load varies 20–40 % between runs. The per-row parity claims (Netherreign, Delvehold) need a quiet machine to confirm.

### The exact change to flip

1. **`Core/Engine.WebGpu.cs`, `Engine.BackendFromEnvironment()`:**
   ```csharp
   var argv = BdvEngine.Dev.LiveHosting.CommandLineArgs();
   if (argv.Contains("--gl")) return GraphicsBackend.Gl;
   if (argv.Contains("--webgpu")) return GraphicsBackend.WebGpu;
   var env = Environment.GetEnvironmentVariable("BDV_BACKEND")?.Trim().ToLowerInvariant();
   if (env is "gl" or "opengl") return GraphicsBackend.Gl;
   return GraphicsBackend.WebGpu;   // the default
   ```
   `EngineConfig.GraphicsBackend` (initialised from it) and hosted runs (the same function, on the run's arguments) follow. Update its doc comment.
2. **A GL fallback (recommended in the same change).** In `Engine.Run`, before creating the WebGPU window, probe wgpu: load the library, create an instance, request an adapter (~10–30 ms). On failure, print `[webgpu] unavailable (<reason>): running on OpenGL` and take the GL path. `BDV_BACKEND=webgpu` / `--webgpu` keep failing loudly.
3. **Gates:**
   - Already prepared in this wave: `GateKit` passes `BDV_BACKEND=gl` explicitly for GL (it used to remove the variable), so `check_backends`' GL side and `BDV_GATE_BACKEND=gl` stay on GL after the flip.
   - Decide what a plain `dotnet run tools/check_x.cs` means: today GL (`Gate.DetectBackend`). Flip it to WebGPU, or keep GL and run WebGPU through `check_backends`.
4. **Tools:**
   - tsnet passes `--webgpu` through. Document `--gl` (tools/tsnet, docs/TSNET.md §10).
   - The window title's " [WebGPU]" suffix can go, or move to GL as " [OpenGL]".
5. **Docs:** AGENTS.md (WebGPU section: default + `--gl`), this file's header, docs/START_HERE.md / EDITOR.md, and the architect folder's HOW_TO_RUN.md `--webgpu` row.

**GL stays selectable** in three ways:
- `--gl` on any sketch or game (or in a hosted run's arguments);
- `BDV_BACKEND=gl`;
- `EngineConfig.GraphicsBackend = Rhi.GraphicsBackend.Gl` in code (wins over both).

## 14. Wave 4: the GL fallback, hosted presenting, the flip — WebGPU is the default

Wave 4 made the three changes §13 asked for, then flipped the default:
- **an automatic GL fallback**: WebGPU is probed before any window exists; when it can't start, one line and OpenGL;
- **zero-readback presenting** for the editor host and the live host: the frame reaches the host's IOSurface on the GPU;
- **hot reloads free their GPU memory** (it grew ~6 MB per reload), and **no hidden GL context** on WebGPU any more;
- **the flip**: `GraphicsBackend.Auto` is the default for everything that boots the engine.

### Backend selection and the automatic GL fallback

**Which backend runs** (first match wins):
1. `EngineConfig.GraphicsBackend` set in code (`Gl`, `WebGpu` or `Auto`);
2. `--gl` / `--webgpu` on the command line (a hosted run: its own arguments);
3. `BDV_BACKEND=gl|opengl`, `webgpu|wgpu` or `auto`;
4. the default, `Engine.DefaultBackend` = **`GraphicsBackend.Auto`**.

`GraphicsBackend` gained `Auto` as a third value (`Gl = 0`, `WebGpu = 1` unchanged: source- and binary-compatible).
Once `Engine.Run` has decided, `EngineConfig.GraphicsBackend` / `Engine.Backend` hold the backend actually running.

| Setting | WebGPU can start | WebGPU can't start |
|---|---|---|
| **Auto** (default) | WebGPU | one line `[webgpu] unavailable (<stage>: <reason>): running on OpenGL`, then OpenGL |
| Auto, no wgpu-native binary for the platform (natives/ has macOS arm64 only), or one for another CPU | — | OpenGL, nothing printed |
| **WebGpu** (explicit) | WebGPU | `WebGpuUnavailableException` "WebGPU unavailable (<stage>: …)": no fallback (a gate asking for WebGPU never runs GL by surprise) |
| **Gl** (explicit) | OpenGL — the probe is skipped entirely (the library isn't even loaded) | OpenGL |

**The probe** (`Graphics/Rhi/WebGpu/WebGpuProbe.cs`, called by `Engine.StartWebGpu` before any window or GL context):
1. `library`: load wgpu-native, every entry point present, and the version the bindings were made for
   (`WgpuLibrary.BindingsMajor` = 29: another major version could crash on a struct layout, not fail cleanly);
2. `instance`, then `adapter` (feature level Core), then `limits`: the WebGPU core defaults the engine's frame relies on
   (2D textures ≥ 8192, 4 bind groups, 4 colour targets, 8 vertex buffers, 16 attributes, 16 textures / samplers and 8
   storage buffers per stage, 12 uniform buffers, 64 KiB uniform blocks, 256 invocations);
3. `device`;
4. `surface` (macOS): a wgpu surface on a **detached** `CAMetalLayer`, its capabilities (an 8-bit RGBA / BGRA format,
   FIFO, render usage), and a 16×16 configure with exactly those values, then released.

The device the probe made **is** the engine's device (no second one): a windowed run then attaches the window's surface
to it (`WgpuDevice.AttachSurface`); a hosted run uses it headless. Every failure releases what was created so far
(`CreateCore` disposes the partial device, instance and surface). Cost: 20–40 ms at start-up (the `[webgpu] …; device +
probe N ms` line), about what creating the device cost before.

**The late path.** If the real window's surface still fails on an automatic start (after the probe passed), `OnLoadWebGpu`
does it before anything else exists: one line, the device released, the window closed; `Run` continues on GL with a new
window. Forced with `BDV_WEBGPU_FORCE_FAIL=window`.

**Panics.** wgpu-native is Rust: a panic inside it ("panic in a function that cannot unwind") aborts the process and no
managed handler can catch it, so no fallback covers one. The probe only makes calls whose failures come back as statuses
or callbacks, and configures its test surface only with values the capabilities list (wgpu-native treats a rejected
`wgpuSurfaceConfigure` as fatal). Not covered: a driver or wgpu bug that panics on a valid call.

**AppKit before the first CALayer.** The detached layer is created before GLFW has loaded AppKit. A CALayer class
initialised without AppKit's additions breaks the first window's title bar (`-[NSTextLayer NS_setView:]: unrecognized
selector`, an uncaught NSException): `ObjC.NewMetalLayer` loads AppKit first.

**Testing it:** `BDV_WEBGPU_FORCE_FAIL=library|adapter|limits|device|surface|window|nobinary` fails that stage after
doing its real work; `BDV_WGPU_LIB=/nonexistent` is a real library failure. `tools/check_fallback.cs` (new, ~25 s) runs
`sketches/webgpu_demo.cs` through every case and checks: exactly one `[webgpu] unavailable (<stage>:` line, the GL path
ran, no wgpu output, **GL's picture (peak delta 0)**; `nobinary` → GL with no line at all; Auto with nothing forced →
WebGPU (0.003 % > 8 vs GL); no setting at all → WebGPU (the default); explicit WebGPU + a forced failure → exit ≠ 0 with
the stage named; `--gl` / `BDV_BACKEND=gl` with the library missing → no probe; and a live host (hosted path) falling
back on a forced device failure (its run reports `backend: gl`, one line) or starting on WebGPU.

### Presenting the editor host and the live host on WebGPU (no readback)

**Before:** a hosted WebGPU run was read back every frame (the IOSurface zero-copy present was GL-only): ~18 ms of the
host's frame at 4800×3040 (readback 10–17 ms, upload 5–7 ms).

**What wgpu-native v29 offers:** no texture import (the `ExternalTexture` feature is commented out in wgpu.h), but Metal
accessors: `wgpuDeviceGetNativeMetalDevice` and `wgpuTextureGetNativeMetalTexture` work; `wgpuQueueGetNativeMetalCommandQueue`
logs "not available in current wgpu-hal version" and returns null. So the blit runs on a Metal queue of our own, and the
order between wgpu's queue and ours is kept on the CPU, without waiting.

**How (`Graphics/Rhi/WebGpu/WgpuSharedSurface.cs`, used by `Dev/Engine.Live.WebGpu.cs`):**
1. At the end of each hosted frame, a wgpu pass copies the GL-oriented RGBA back buffer texel for texel (`textureLoad`,
   no flip, no filtering) into a free BGRA8 staging texture of a ring of four: the IOSurface's byte order (GL reads it as
   `GL_BGRA` / `UNSIGNED_INT_8_8_8_8_REV`) and the same bottom-up rows. `wgpuQueueOnSubmittedWorkDone` marks the slot when
   the frame has finished on the GPU.
2. Each frame, the newest finished slot is blitted (`copyFromTexture:toTexture:`) into an `MTLTexture` made on the host's
   IOSurface (`newTextureWithDescriptor:iosurface:plane:`), on the engine's own `MTLCommandQueue`, then
   `waitUntilScheduled`. A slot is reused only once its blit's command buffer reports completion (a status check). If the
   GPU is more than two frames behind, a frame is skipped, never waited for.
3. The host is told the surface is bound only after the first blit; it then shows it exactly as for a GL run
   (`Presenter.ShowSurface`: one GL blit to the window). The window shows the newest frame the GPU has finished:
   **the previous one, or the one before when the frame is GPU-bound (one or two frames of latency)**; GL runs have none
   (they render into the IOSurface directly). Four slots, not three: with three, the GPU-bound Starter editor at
   4800×3040 found no free slot every other frame (the window showed half the frames); with four it skips none. Cost:
   4 × w × h × 4 bytes of GPU memory (76 MB at 2940×1616, the biggest window this screen allows; 233 MB at 4800×3040).
4. Editor hosts: the window-sized surface (`sharedSurface`), bound in `EditorTrackHostedSize` as on GL. A visible plain
   live host now offers a surface of the run's size too (`surfaceFor`); only WebGPU runs ask for it (GL runs keep
   presenting by readback, unchanged). Readback stays for screenshots, headless hosts and `BDV_EDITOR_SURFACE=0`.

The host's `/status` has `presentPath` (`surface` | `readback`), `frameMs` / `frameCpuMs` (the run's frame, wall /
main-thread CPU), `presentCpuMs`, `publishMs`; `BDV_HOSTED_TRACE=1` prints the publish and EndFrame costs every 120
frames. `BDV_HOSTED_SURFACE_WAIT=completed` waits for each blit to complete instead of scheduling (A/B).

**Measured** — editor host on `sketches/hello3d.cs`, window 1200×760 with `--dpr 4` = **4800×3040 px** (the 2400×1520 @2×
size: a 2400×1520 window doesn't fit this 1470×956 screen); main-thread ms per frame, min over interleaved rounds:

| main thread per frame (CPU ms) | GL (IOSurface) | **WebGPU (IOSurface, wave 4)** | WebGPU before (readback, `BDV_EDITOR_SURFACE=0`) |
|---|---|---|---|
| hello3d editor: frame + present | 0.27 + 0.18 = **0.45** | 0.37 + 0.19 = **0.56** | 1.13 + 4.52 = 5.65 |
| Starter editor: frame + present | 1.44 + 0.33 = **1.77** | 0.46 + 0.12 = **0.58** | 1.02 + 3.20 = 4.22 |
| wall time of the host's present (ms) | 7.8–8.9 (the swap's vsync wait) | 7.6–8.4 (vsync wait); Starter 1.5 (GPU-bound, below) | **15–21** (readback 12–18 + upload 1.5–2.3) |

- Method: `tools/Live` editor host, visible window, 3 rounds interleaved (GL, WebGPU, readback; then reversed), each
  after 6 s of running, min over 4 samples of the host's `/status` moving averages; thread CPU time
  (`CLOCK_THREAD_CPUTIME_ID`). M4 MacBook Air, load ≈ 4 from other sessions, 2026-10-12 14:50.
- **Exit met:** WebGPU's main thread is within +0.11 ms of GL (hello3d) and 1.2 ms below it (Starter, whose GL frame
  pays GL's driver); the readback path cost 4–5 ms of CPU and 15–21 ms of wall time.
- **Wall time.** hello3d: both vsync-paced at 120 Hz. Starter at 4800×3040 is **GPU-bound on both backends** (≈ 9–10 ms a
  frame): GL waits in the swap, WebGPU in `EndFrame` (≈ 7 ms; `BDV_HOSTED_TRACE=1`). Loop rate ≈ 110 fps on GL, ≈ 103 on
  WebGPU. A plain live host (`surfaceFor`) behaves the same: frame 0.16–0.17 + present 0.21–0.24 ms CPU in check_live.
- These rounds ran with three staging slots; the four-slot ring (final code) re-measured on Starter: 0.60 + 0.17 ms,
  0 frames skipped (three slots: about one frame in two skipped while GPU-bound).

The host is vsync-paced at 120 Hz in every case (the rest of the 8.3 ms is the swap's wait).

**Picture:** `check_live` (new section 9, both backends) opens visible hosts and compares the window's pixels with the
run's own frame: editor host GL and WebGPU **0.000 % of pixels > 8** (fps text masked), plain live host on WebGPU same
centre colour. The check_backends editor rows (headless, readback) are unchanged.

### Hot reload: GPU memory

**Cause.** Teardown destroyed the device (`wgpuDeviceDestroy` + poll), which frees buffers and textures. But every
pipeline, bind group, layout, sampler, shader module and query set still alive keeps a reference to the device in
wgpu-core, and games never dispose most of them (a process exit frees them). So the whole device (its Metal state,
staging, pipelines) survived every reload.

**Fix.** A hosted device tracks every object it creates (`WgpuDevice.TrackObjects`, on for hosted runs only: zero cost
elsewhere; the factories and `CreateView` / render bundles register, disposed ones are swept amortised), and teardown
releases whatever is still alive (`ReleaseTracked`, newest first) before destroying the device.

**Measured** (IOAccelerator + IOAccelerator (graphics) from `vmmap -summary`, Netherreign `--view smoke`, each reload
renders 12 frames; reloads 2 → 20):

| | before | after |
|---|---|---|
| WebGPU | 392 → 505 MB: **+6.2 MB / reload** | 388 → 390 MB, **+0.15–0.33 MB / reload** (3 runs) |
| GL (reference) | — | +0.19 MB / reload |

`check_live` now checks it on whichever backend it runs (`GPU memory flat over 20 reloads`, limit 0.5 MB / reload).

### The hidden 16×16 GL context: removed

Waves 1–3 created a hidden GL 4.1 context on WebGPU (a 16×16 window, or the hosted run's hidden window) for subsystems
not yet ported. Everything is ported, so on WebGPU:
- no GL context exists: `Gfx.Gl` is **null**, the hosted run's hidden window is `GraphicsAPI.None` (it is only the input
  source of a headless host);
- `Gfx.HasGpu` (new) answers "is there a GPU context yet?" on both backends; `MaterialLibrary.Load`,
  `SceneSerializer.Load` and Netherreign's `OverlordStage` used `Gfx.Gl != null` for that and now use it;
- `BDV_WEBGPU_RENDERER=phasea` (phase A's A/B renderer) still builds engine resources through GL and keeps its context.

Code that calls `Gfx.Gl` directly on WebGPU now gets a NullReferenceException instead of drawing into an invisible
context; nothing in the engine, the five games, the sketches or the tools does (searched).

### The flip

- **Behaviour:** every sketch, game, standard project (the templates boot through `ProjectRunner` → the default),
  `tools/bdv run`, `tools/bdv-editor` / `tools/bdv-live` (hosted runs decide per run, from the run's arguments and the
  environment), `tools/bdv shot` and tsnet run starts on WebGPU with no flag, and on OpenGL by itself where WebGPU can't
  start.
- **GL:** `--gl` (tsnet passes it through: `tools/tsnet/tsnet run <dir> --gl`), `BDV_BACKEND=gl`, or
  `EngineConfig.GraphicsBackend = Rhi.GraphicsBackend.Gl` (wins over both).
- **Window titles** are unchanged (" [WebGPU]" on WebGPU, nothing on GL).
- **Gates — an un-pinned run means GL.** GateKit's static constructor now sets `BDV_BACKEND=gl` for every gate run that
  isn't asked for WebGPU (before: only with `BDV_GATE_BACKEND=gl`), so everything a plain `dotnet run tools/check_x.cs`
  starts — `Gate.RunSketch`, prebuilt dlls, live hosts, tsnet — inherits GL, and `Gate.Backend` ("gl") stays true. GL
  baselines keep comparing GL with GL. WebGPU: `BDV_GATE_BACKEND=webgpu`, `-- --webgpu`, or `check_backends` (both,
  explicitly). Every `tools/check_*.cs` uses GateKit.
- `tools/bench_backends.cs` passed `--webgpu` for WebGPU and nothing for GL: it now passes `--gl` for GL rows.
- `check_fallback` checks that no setting at all gives WebGPU.

### Coverage (after the last change)

`dotnet run tools/check_backends.cs` (full), 2026-10-12, after the flip and every wave 4 change: **BACKENDS PASS — 72 / 72
Required rows** (55 scenes, 17 gates), 1 Tracking (`check_parity`: GL 14/14, WebGPU 13/14 — the one silhouette pixel of
§12), 14.4 min. Scenes: 42 at 0.00 % > 8, the rest ≤ 0.08 %, except `delvehold_quick` 2.73 % (as in wave 3; GL vs GL ≈ 2.7 %)
and `netherreign_quick` 2.05 % (GL vs GL 2.07 %, see "What is still open"). All 17 Required gates pass on both backends
with the same check counts as wave 3.

| Outside check_backends | GL | WebGPU |
|---|---|---|
| check_webgpu (both backends inside) | 41 / 41 | |
| check_fallback (new) | 15 / 15 | |
| check_editor | 48 / 48 | 49 / 49 |
| check_live (+ reload memory, visible hosts) | 15 / 15 | 15 / 15 |
| check_project_manager | 17 / 17 | 18 / 18 |
| check_sound_hall | 13 / 13 | 14 / 14 |
| check_editor_assets | 35 / 35 | 36 / 36 |
| check_standard 82, check_audio3d 12, check_audiofx 25, check_avoidance 7, check_geometry 157, check_navmesh 8, check_physics_scale 13, check_synth 30, check_tsnet 3, check_tsnet_web 22, check_webapi 33, check_webaudio 101 | all pass | |

**No flag, no `BDV_BACKEND`:** Netherreign (`--quick --seed 7`), NovaRoma (`--quick --seed 1234`), DarkerBelow (`--quick
crypts --seed 3`), Delvehold (`--quick --seed 7`), Starter, and the tsnet games Netherreign, Darker Below and Nova Roma
all start on WebGPU (`[webgpu] WebGPU (…)`, device + probe 20–72 ms) and capture their 60th / 90th frame;
`tools/bdv-editor src/Examples/Starter` opens on WebGPU (`run.backend` webgpu, `presentPath` surface). Shots:
`shots/webgpu/wave4/noflag_launches_webgpu.png`, `bdv_editor_noflag_webgpu_window.png`.

### GL behaviour changes (wave 4)

None in rendering or input. GL-side differences, all deliberate:
1. **The default backend.** A run with no setting is WebGPU (with the GL fallback). A GL run now needs `--gl`,
   `BDV_BACKEND=gl` or `GraphicsBackend.Gl`.
2. **Gates pin GL.** A plain gate run sets `BDV_BACKEND=gl` in its own environment (before: left it unset = the engine's
   default, which was GL).
3. **A visible plain live host offers its IOSurface** (`surfaceFor` / `surfaceBound` host entries) to every run; GL runs
   never use it and keep presenting by readback.
4. `MaterialLibrary.Load` / `SceneSerializer.Load` test `Gfx.HasGpu` instead of `Gfx.Gl != null` (the same on GL; their
   error says "GPU context").
5. Host `/status` and `/shot` gained fields (`presentPath`, `frameMs`, `frameCpuMs`, `presentCpuMs`, `publishMs`;
   `backend` in shot replies).

### What is still open

- **One or two frames of latency** in a WebGPU editor / live host window, and 4 staging textures of GPU memory
  (wgpu-native doesn't expose its Metal command queue; with it, the blit could be ordered on the GPU, shown in the same
  frame, from one staging texture).
- **The Starter editor at 4800×3040 is GPU-bound** on both backends (≈ 103 fps on WebGPU, ≈ 110 on GL).
- **GPU-bound frames** (§12 / §13: NovaRoma, the tsnet games) are unchanged: naga → MSL codegen.
- **Metal fast math** (§12) needs wgpu.
- **Other platforms:** natives/ holds macOS arm64 only, so Windows / Linux / Intel Macs run GL (silently) until their
  wgpu-native libraries are added (§10's layout).
- `netherreign_quick` differs from GL by 2.05–2.73 % > 8, against 0.07 % in wave 3 — but GL against GL gives 2.07 %
  (`--repeat-gl`): the portal swirl is not deterministic run to run on GL either (wave 4 changed nothing on its GL path).

### Vertex layouts of shared instanced meshes ([malleus-roads], 2026-11-07)

A mesh drawn by several `InstancedMeshComponent`s (a game's stream cells sharing one grass-tuft or fence model) has its
vertex array re-pointed at each component's instance stream on every draw (`Mesh.BindInstanceBuffer`: 7 attributes). On
WebGPU each re-point bumped the `GlVao` version, so `GlVao.Layout` rebuilt the `VaoLayout` (lists, closures, a key
string), `VaoLayout.For(mask)` derived its program-mask variant again and the pipeline memo missed: about 1 KB of garbage
per instanced draw and pass (MALLEUS roads: 18.8 KB per frame on the main thread for 20 verge-grass cells, 0.85 without;
GL: nothing). Now:
- `GlVao` keeps one layout per attribute state it was drawn with and reuses it when the state comes back: looked up by an
  allocation-free hash of the 16 attribute records (buffers by identity — a layout depends on nothing else) and verified
  field by field; the memo is cleared past 1024 states so snapshots of deleted buffers cannot pile up. Allocation-free once
  each state was seen;
- `SetPointer` leaves the version alone when an attribute is re-pointed at exactly what it already reads.

MALLEUS roads after the change: 1.1 KB per frame (= the kernel alone). Gate: `dotnet run tools/check_instanced_alloc.cs`
(twelve components × 16 cubes sharing one mesh vs a mesh each, colour + shadow passes, GL and WebGPU: the shared run
allocates no more than the own-mesh run). Before: WebGPU 132 KB per frame shared vs 0.3 KB own; after: 0.29 vs 0.28 KB
(GL 0.48 vs 0.48).

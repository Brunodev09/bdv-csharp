# GPU-driven instancing for effects: compute kernels over vertex buffers, wide attribute lanes, globals in custom shaders

Engine features added for MALLEUS's vfx port (`src/Examples/Malleus/Vfx/`, tagged `[malleus-vfx]`). three.js r186 set
the bar — MALLEUS's GPU-analytic particles (an `InstancedBufferGeometry` with 9 `vec4` lanes per particle and a
`ShaderMaterial` evaluating each particle's whole life in the vertex shader, four times per particle) and its fly
swarms, flame batch and dust motes. The native design moves the per-particle evaluation to a compute kernel on WebGPU
and keeps the vertex-shader evaluation as the GL 4.1 path. Gate: `dotnet run tools/check_compute.cs` (both backends).
Sketch: `sketches/compute_feed_test.cs --mode cpu|gpu`.

## 1. `ComputeKernel`: a GLSL compute kernel over the engine's vertex / instance buffers

```csharp
var ring = new MeshAttributeBuffer(cpuFloats, 36);                         // CPU-written: dirty ranges uploaded
var draw = new MeshAttributeBuffer(capacity * 20, 20, gpuWritten: true);   // GPU-written: allocated once, never uploaded
for (int k = 0; k < 5; k++) mesh.SetAttribute(new MeshAttribute("r" + k, draw, 4, k * 4, divisor: 1));
mesh.InstanceCount = count;                                                  // the draw reads the kernel's output

var k = new ComputeKernel("vfx.lit", glsl, (0, ComputeBinding.Uniform), (1, ComputeBinding.ReadBuffer), (2, ComputeBinding.WriteBuffer));
k.Bind(1, ring); k.Bind(2, draw);
// per frame, from the game update (before the frame renders):
k.SetUniforms(in paramsStruct);            // std140: keep the struct to vec4 / mat4 members
if (!k.Dispatch(count)) UseVertexPath();   // false: no compute (GL 4.1) or the kernel failed to build (logged once)
```

- The GLSL is a `#version 450` compute body after two engine lines (`#version 450`, `layout(local_size_x = 64) in;`);
  it declares its own bindings in set 0: `layout(std140, set = 0, binding = 0) uniform P { … };`,
  `layout(std430, set = 0, binding = 1) readonly buffer S { vec4 src[]; };`, `layout(std430, set = 0, binding = 2) buffer
  D { vec4 dst[]; };`. Compiled once to SPIR-V (shaderc, optimised), one pipeline, one bind group (rebuilt only when a
  buffer is reallocated). WebGPU has no write-only storage buffers: storage is `readonly` or read-write.
- **Ordering.** `Dispatch` records a compute pass into the frame's command stream before the frame's render passes, so
  that frame's draws read its output. The RHI's upload arena lands the buffers' CPU uploads before the submission, and
  submits first when an earlier draw of the open encoder still reads a buffer being rewritten (`BufferSubData` hazard
  flush) — the same rules as every GL-shaped upload. `MarkBufferUsed` keeps the buffers alive under the encoder.
- **Allocation-free per frame**: `SetUniforms<T>(in T)` copies into one reused byte array; `Dispatch` allocates nothing
  in steady state.
- `ComputeKernel.DispatchBatch(kernels, invocations)` records several kernels in ONE compute pass (in order: later ones
  see earlier ones' writes); every kernel's buffers and uniforms are made ready before the pass opens (a hazard flush
  can never split it). MALLEUS's two particle rings (lit, glow) run as one pass.
- `ComputeKernel.Supported`: compute exists (WebGPU). GL 4.1 has none: keep a vertex path.
- `BDV_COMPUTE_VERBOSE=1` prints a failing kernel's full compiler / validation message.

### GPU-written attribute buffers

`new MeshAttributeBuffer(floats, stride, gpuWritten: true)`: `Data` stays empty, `GpuWritten` is true, `Count` is the
allocated element count; `Ensure` allocates the GL-named buffer once (all uses incl. storage on WebGPU, zeroed) and
never uploads. Attributes over it are bound like any interleaved attribute (`MeshAttribute(name, buffer, size, offset,
divisor)`).

## 2. Wide attribute lanes in `Materials.Shader` programs

A custom vertex stage declaring more than 5 custom attributes (`in vec4 a0; … in vec4 a8;`) now takes the wide static
pool (`AttributeLayout.PoolStaticWide`: 12 locations — the instance-matrix slots 5–11 are free in a static program),
as three's `ShaderMaterial` programs already did. Programs with ≤ 5 keep their locations. Such a program has no
automatic-instancing twin (the instanced lane holds 4): its `InstancedVariant` fails to build and the material draws
per object, as before.

## 3. `ShaderGlobals` in `Materials.Shader` programs

`docs/native/materials.md` §4 promised the scene-wide globals in every program; `GlslMeshShader` (custom shaders) did
not include them. It now prepends `ShaderGlobals.Glsl` (the declared uniforms + `Declarations`) to both stages of the
program and of its instanced / skinned / shadow variants, and uploads the values with the frame uniforms
(`ShaderGlobals.Apply`). Declare the globals before creating custom shaders (programs are built with the globals of
their creation; MALLEUS declares them in `Rend.Init`).

## Measured (Apple M4, machine shared with other agents; see the vfx agent's report for the full tables)

`check_compute` (both backends): the compute path's picture equals the vertex path's on WebGPU (mean |Δ| 0.000), GL
falls back and matches, WebGPU == GL, 9 custom lanes compile, the global tint reaches the custom programs (all lit
pixels warm). check_render, check_shaderhooks, check_pipeline: pass on GL and WebGPU after these edits. In MALLEUS's
vfx view the compute path evaluates each live particle once per frame instead of four times, and dead / off-screen
ring slots cost one `vec4` read in the vertex stage.

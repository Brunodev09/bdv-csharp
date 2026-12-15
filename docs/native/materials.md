# Native materials, textures, lights and shader extension

The native 3D stack's surface model, image-based light, lights, fog, primitives (points / lines / sprites), volume
textures and the shader-extension system — what MALLEUS gets from three.js r186 materials, built as engine features
(three sets *what* and *how good*; the implementation is the engine's own). Gate: `dotnet run tools/check_materials2.cs`
(both backends, against three.js r186 renders in Chrome). Scenes: `sketches/materials2_test.cs --scene <name>`; references:
`tools/baselines/three/pages/materials2.js` (`node tools/baselines/three/ref.mjs "materials2?mode=<name>"`).

## 1. Audit: what MALLEUS uses, what the native stack had, what it has now

| three.js feature (MALLEUS uses) | native before | gap | native now |
|---|---|---|---|
| `MeshStandardMaterial` (353) | `Pbr`: Schlick-GGX, ambient ×albedo (no 1/π), fake gradient env | BRDF, units, no IBL, no multiple scattering | `MaterialShading.Physical`: height-correlated Smith GGX, multiple-scattering compensation, physical light units, IBL, specular AA |
| `MeshPhysicalMaterial` clearcoat / sheen / transmission / iridescence / specular / ior (42) | none | everything | all of them, per-feature program permutations (§3) |
| `MeshLambertMaterial`, `MeshNormalMaterial` | Lit (Blinn-Phong) only | models | `MaterialShading.Lambert`, `MaterialShading.Normal` |
| `MeshBasicMaterial` | `Unlit` | — | unchanged |
| `ShaderMaterial` (78) | `Materials.Shader` (+ instanced / skinned / shadow variants) | — | + `ShaderGlobals`, texture arrays / 3D / cube in custom shaders, joint buffer |
| `onBeforeCompile` / `ShaderChunk` / `ShaderLib` / `UniformsLib` patches | `SurfaceHook` Vertex / WorldVertex / Fragment / Final | per-light code, fog, clip space, defines, scene-wide uniforms + helpers + hook | `SurfaceHook.Light` / `Fog` / `Clip`, `Material.Define`, `ShaderGlobals` (§4) |
| `gfx/globals.ts` (uniforms in every program, `common` helpers, fog chunks, wet roughness on every material, `MAL_NO_WET`) | none | everything | `ShaderGlobals.Declare/Set/Declarations/Hook/Fog` + `m.Define("NO_WET")` |
| point-light falloff patch `1/(d²+0.09)` | none | — | `LightComponent.SourceRadius` (sphere-light falloff, per light) |
| `Sprite` / `SpriteMaterial` (41) | `BillboardComponent` (no rotation / centre / attenuation / fog / map transparency sorting) | most | `Sprite3DComponent` |
| `Points` / `PointsMaterial` (13), custom point shaders | none (particles only) | everything | `PointsComponent` (+ `Hook`, per-point attributes) |
| `LineBasic`, `LineDashed`, `LineSegments`, `Line2` | none | everything | `LineComponent` (thin, dashed, wide with round caps, world-unit width) |
| vertex colours, alphaTest, transparent sort, depthWrite/Test, blending, side, polygonOffset | yes | — | unchanged (primitives too) |
| `alphaHash`, `dithering`, `toneMapped` | none | three | `Material.AlphaHash` (shadow pass too), `Dithering`, `ToneMapped` (physical models) |
| `FogExp2` | radial exp² | three uses view depth; no fog hook | `FogMode.Exp2` (exact), `FogMode.Linear`, fog hooks |
| `PMREMGenerator` env from a rendered sky (`sky/envmap.ts`, `gfx/env.ts`) | none (gradient "Reflections") | IBL | `EnvironmentProbe` (capture any subtree / the sky / a panorama / a cube; GGX-prefiltered; one cube) + `WorldEnvironment.Ibl` |
| `HemisphereLight`, `DirectionalLight`, `PointLight`, `SpotLight` | yes (32 lights, physical falloff) | ambient units in Pbr; hemisphere axis | physical units in Physical/Lambert, `WorldEnvironment.HemisphereUp`, range-0 lights never dropped |
| `DataTexture` (100) | yes | — | + `TextureOptions.FlipY`, `PremultiplyAlpha` |
| `CanvasTexture` (97, live) | yes (`Graphics/Canvas`, dirty rows only) | — | unchanged |
| `DataArrayTexture` | RGBA8 only | formats | `Texture.CreateArray(…, format, type)` + float / byte layer region updates |
| `Data3DTexture` (`weather/fog.ts`) | raw pointer create / whole update | API, regions | `Texture.Create3D(span…)` + `Update3D(x, y, z, w, h, d, …)` |
| cube textures | none | everything | `Texture.CreateCube`, `SetFace`, seamless filtering |
| `DepthTexture` | render-target depth (pipeline) | — | pipeline agent |
| wrap / filter / mipmap / anisotropy / colorSpace | yes | flipY / premultiplyAlpha | yes |
| `InstancedMesh` (50), instance colour, counts, `InstancedBufferGeometry` + interleaved | yes | — | physical / hooked / Light hooks on every lane (gate: lanes) |
| `SkinnedMesh` + custom shaders + `Skeleton.boneTexture` (66 on screen) | 64-mat4 uniform array uploaded per draw and per shadow draw | cost, cap | one frame-wide joint buffer (`JointPaletteBuffer`): one upload per frame, one int per draw (§6) |
| `LOD` | yes | — | unchanged |

## 2. The physical model

```csharp
var brass = Materials.New("brass", Color.White).WithPhysical(metallic: 1f, roughness: 0.3f).WithColor(new Vector3(0.9f, 0.7f, 0.35f));
var lacquer = Materials.New().WithPhysical(0, 0.6f).WithColor(red).WithClearcoat(1f, 0.05f);
var velvet  = Materials.New().WithPhysical(0, 0.9f).WithColor(dark).WithSheen(new Vector3(1f, 0.7f, 0.75f), roughness: 0.4f);
var beetle  = Materials.New().WithPhysical(1, 0.25f).WithColor(black).WithIridescence(1f, ior: 1.3f, thicknessMin: 100, thicknessMax: 400);
var glass   = Materials.New().WithPhysical(0, 0.05f).WithTransmission(1f, thickness: 1.2f, attenuationColor: blue, attenuationDistance: 1f);
var paint   = Materials.New().WithPhysical(0, 0.3f).WithSpecular(0.5f, color: orange, ior: 1.8f);
var cloth   = Materials.New().WithColor(grey); cloth.Shading = MaterialShading.Lambert;
```

| `Material` property | three.js | notes |
|---|---|---|
| `Shading = Physical` / `WithPhysical(metal, rough)` | `MeshStandardMaterial` / `MeshPhysicalMaterial` | colour (`ColorLinear`), map, normal map (no tangents needed), ORM, emissive, alpha map, UV transform, flat shading, vertex colours as before |
| `RoughnessMap` (G), `MetalnessMap` (B) | `roughnessMap`, `metalnessMap` | in addition to the packed ORM map |
| `SpecularIntensity`, `SpecularColor`, `SpecularMap` (rgb colour, a intensity), `Ior` | `specularIntensity`, `specularColor`, `ior` | F0 = ((ior−1)/(ior+1))² × colour × intensity |
| `Clearcoat`, `ClearcoatRoughness`, `ClearcoatMap` (r, g), `ClearcoatNormalMap`, `ClearcoatNormalScale` | `clearcoat*` | second GGX lobe with its own normal |
| `SheenColor`, `SheenRoughness`, `SheenMap` (rgb, a) | `sheen × sheenColor`, `sheenRoughness` | Charlie distribution + Neubelt visibility |
| `Iridescence`, `IridescenceIor`, `IridescenceThickness` (min, max nm), `IridescenceMap` (r weight, g thickness) | `iridescence*` | Belcour-Barla thin film |
| `Transmission`, `Thickness`, `AttenuationColor`, `AttenuationDistance`, `TransmissionMap` (r, g) | `transmission`, `thickness`, `attenuation*` | refracts the opaque scene (§2.2) |
| `EnvIntensity` | `envMapIntensity` | per material |
| `AlphaHash`, `Dithering`, `ToneMapped` | same | hashed alpha also cuts the shadow |
| `Shading = Lambert` / `Normal` | `MeshLambertMaterial` / `MeshNormalMaterial` | same light units |

**How it is built.** One fragment template (`Core/SurfaceGlsl.Physical.cs`) generated per *feature set*: a layer at its
neutral value is compiled out (`PhysFeature` bits → `#define`), so a plain physical material runs only the base GGX path;
the programs are cached per (feature set, hook, defines, globals) and shared by every material with the same set, and
within a set per **frame variant** (§11: which shadow maps / probe the frame binds). It shares the engine's light loop,
shadows (sun box or cascades, spot, point), fog and output with the other models.

- **BRDF.** Lambert diffuse × (1 − dielectric Fresnel); GGX D + Smith height-correlated V; Schlick Fresnel with F90;
  multiple-scattering energy compensation (Turquin) for direct light; Fdez-Agüera multiple scattering for indirect light,
  dielectric and metal paths blended by metalness; specular anti-aliasing (roughness widened by the geometric normal's
  screen derivatives); Lagarde specular occlusion from AO under a probe. The white-furnace check (gate) returns a uniform
  environment exactly (±1/255) at every roughness, metal and dielectric.
- **The BRDF table** (`Graphics/BrdfLut.cs`) is integrated by the engine on first use (≈10 ms on worker threads): split-sum
  DFG (R, G) and the *exact* directional albedo of the sheen lobe (B) — consistent with the sheen BRDF used for direct light
  (three uses a curve fit of a different shadowing term; its IBL sheen is ~½ as strong at grazing angles).
- **Light units** are physical: a directional light of intensity π lights a white Lambert surface to 1; `env.Ambient` /
  `AmbientGround` are irradiance (three's `AmbientLight` / `HemisphereLight` colour × intensity); the hemisphere axis is
  `WorldEnvironment.HemisphereUp`. Without a probe the physical models use `env.Reflections` (the analytic gradient) as their
  specular environment; with neither, there is no indirect specular (three without `envMap`).
- **Output.** Linear HDR under the post stack; in-shader tone mapping / encoding with `PostFx.InShader` (three drawing to
  its canvas); sRGB-encoded otherwise.

### 2.1 Image-based light: `EnvironmentProbe`

```csharp
var probe = new EnvironmentProbe(128);                 // face size 16 … 1024
probe.Capture(skyDomeRoot, w.Environment, camPos);     // any subtree (a sky dome with its own shader, a room, the world)
probe.CaptureSky(w.Environment);                       // the procedural sky (SkyGradient) or the flat Sky colour
probe.FromEquirect(panorama);                          // a panorama; probe.FromCube(cube) for a cube texture
w.Environment.Ibl.Probe = probe;                       // scene.environment
w.Environment.Ibl.Intensity = 0.8f;                    // environmentIntensity; Ibl.Rotation = environmentRotation
```

One cube texture holds everything the shader needs: level 0 = mirror, levels 1 … M = GGX radiance of roughness
2^((k−M)/2) (the lobe's width doubles as the resolution halves, down to roughness 1 at 8²), level M+1 = cosine-convolved
irradiance. The prefilter importance-samples the capture's own mip chain (filtered importance sampling: noise-free at 96
samples). One cube + one 2D table per physical program; seamless trilinear sampling. Capture renders linear HDR with the
scene renderer (lights, fog, sky), never with the probe itself, without shadow maps unless `CaptureShadows`. Fragment
passes through the engine's GL-shaped context: identical on WebGPU and GL. Re-capture when the sky changes (MALLEUS:
on sun / weather change, ≤ 1.3 Hz). On WebGPU the prefilter is compute (`Graphics/EnvironmentProbe.Compute.cs`): the
capture's mip chain and every level are dispatches of one WGSL shader writing all six faces through storage texture
arrays — 13 dispatches in one compute pass for a 128² probe. GL 4.1 runs the same maths as fragment passes.
`BeginCapture` + `Step()` once a frame time-slices a bake (8 stages, double-buffered: materials keep the previous
environment until the new one is complete); `Capture` does it all now.

### 2.2 Transmission

A material with `Transmission > 0` (static or skinned) draws after the opaque scene and before the transparent pass; the
opaque colour is captured ONCE per frame when something reads it — the frame pipeline's opaque grab when it is on
(`RenderPipelineSettings.OpaqueGrab`: the same capture feeds glass, water and custom refractive materials), else the
renderer's own `SceneColorGrab` (a blit of the bound target, MSAA resolved) — and its mip chain is built only when a
refracting material (IOR &gt; 1) reads blurred levels (`SceneCaptureStats`; docs/native/pipeline.md "Scene colour"). The
material refracts it: refracted exit point (object-space `Thickness` × the object's scale) projected on
screen, roughness × IOR-scaled mip level with cubic B-spline filtering, Beer-Lambert absorption over the path, Fresnel
weighting. Under the post stack the capture is linear HDR; under in-shader output it is decoded back to linear (exact for
sRGB / gamma and Reinhard / no tone mapping).

## 3. Lights and fog

- `LightComponent.SourceRadius` (point and spot, physical falloff): 1 / (d² + r²) instead of a point source's
  1 / max(d², 0.01): a candle carried a hand-span from a wall stays a finite light (MALLEUS's `+ 0.09` patch = r 0.3). Rides
  in the direction slot the shaders already normalise: no new uniforms.
- Physical lights with `Range = 0` (three's `distance = 0`: infinite) are never dropped by the 32-light selection.
- **[malleus-kernel]** `LightComponent.Decay` (default 2): the falloff exponent of physical point / spot lights — three's
  `PointLight.decay` / `SpotLight.decay` (MALLEUS's angel aura uses 1). Clamped to ≥ 0.51 (the slot's sign / "physical"
  encoding); rides the existing per-light decay uniform (MeshRenderer + RhiSceneRenderer): no new uniforms, 2 = the old
  picture byte for byte.
- `FogSettings.Mode`: `Radial` (default, the original), `Exp2` (three `FogExp2`: view depth), `Linear` (three `Fog`,
  `Near` / `Far`). Fog can be replaced per material (`SurfaceHook.Fog`) or scene-wide (`ShaderGlobals.Fog`).

## 4. The shader-extension system

`SurfaceHook` named injection points (every built-in model, static / instanced / skinned, shadow pass included):

| point | where | read-write | notes |
|---|---|---|---|
| `Uniforms`, `Varyings`, `Attributes`, `VertexHelpers`, `FragmentHelpers` | declarations | — | `Attributes` = per-vertex / per-instance custom attributes (`Mesh.SetAttribute`, `InstancedMeshComponent.SetInstanceAttribute`); a varying may lead with an interpolation qualifier (`flat float vKind;`, `noperspective`, `smooth`: three's `flat varying`), emitted before `out` / `in` [malleus-fauna; gate `check_shaderhooks` §7] |
| `Vertex` | object space, before skin / model / instance | `pos normal uv vcolor` | |
| `WorldVertex` | after the transform | `world worldNormal` | |
| `Clip` *(new)* | after projection | `gl_Position` | depth tweaks, view-space offsets |
| `Fragment` | surface inputs, before lighting | `albedo alpha emissive N rough metal ao` + physical: `specularIntensity specularColor ior clearcoat clearcoatRough clearcoatN sheenColor sheenRough iridescence iridescenceIor iridescenceThickness transmission thickness attenuationColor attenuationDistance envIntensity` | may `discard` |
| `Light` *(new, physical / Lambert)* | once per light, after the engine's BRDF | `diffuseLight specularLight` | reads `i L radiance NoL N V albedo diffuseColor` — wrap lighting, subsurface, leaf translucency |
| `Final` | lit colour before fog / output | `color alpha` | |
| `Fog` *(new)* | replaces `applyFog(color, fragPos, viewPos)` | return value | `engineFog(...)` is the engine's |

```csharp
// MALLEUS-style scene-wide state (gfx/globals.ts)
ShaderGlobals.Declare("uMalTime", Vector4.Zero);                    // uniform vec4 uMalTime; in every program
ShaderGlobals.Declarations = "float malHash(vec3 p) { … }";          // helpers, every program, both stages
ShaderGlobals.Hook = new SurfaceHook("wet") { Fragment = "#ifndef MAL_NO_WET\n rough = mix(rough, rough * 0.35, uMalWeather.y);\n#endif" };
ShaderGlobals.Fog = "/* height fog */ … return mix(color, fogCol, f);";
ShaderGlobals.Set("uMalTime", t);                                    // per frame, no allocation
skin.Define("MAL_NO_WET");                                           // per-material opt-out (material.defines)
```

**[malleus-kernel] Where a fog body lives**: the hook / global fog body is defined just before `void main(` — after every
declaration, `ShaderGlobals.Declarations` included — and a prototype `vec3 applyFog(vec3, vec3, vec3);` stays where the
engine's own fog was (`Core/SurfaceGlsl.Physical.cs ApplyFogHook`), so a fog may call the global helpers (MALLEUS's
`malFog`, `malVNoise`). Before, a body calling a global helper failed to compile on WebGPU (Naga/glslang: "no matching
overloaded function") and in strict GLSL.

**[malleus-people] Uniform arrays and morphs in hooks.** `material.Set("uPal", Vector4[] pal, 16)` binds a hook's
`uniform vec4 uPal[16];` BY REFERENCE: edit the array in place and the next draw uploads it (no Set, no allocation; GL
`glUniform4fv`, WebGPU std140 vec4 stride). MALLEUS people pack their palette, parameters and morph weights this way, one
material per person over one shared program. Sparse GPU morph targets (`SparseMorphs`, any lane, shadow pass included)
plug into the same hook points; see docs/agents/animation.md "Crowd skinning". Gate: `tools/check_skinning.cs`.

**[malleus-faces] Skin and strand hair.** `SkinLut` (`Graphics/SkinLut.cs`): a pre-integrated subsurface LUT (Penner) on the
d'Eon six-Gaussian skin profile, 128 × 64 RGBA16F (curvature × N·L) + a transmittance term; GLSL `bdvSkinDiffuse`,
`bdvSkinTransmit`, `bdvSkinCurvature` for a hook's Light code. Gate `tools/check_skin_lut.cs`. `HairStrands`
(`Graphics/HairStrands.cs`): a groom (`HairGroom`: strands × points, per-point occlusion / bend weight, per-strand id, radius,
slot) drawn as camera-facing ribbons — `BuildArrays` / `BuildMesh` (two vertices a point, the tangent in the normal slot),
`VertexGlsl` `bdvHairExpand` (≥ 1.2 px wide, the true width returned as coverage for alpha), `FragmentGlsl` Kajiya-Kay with two
shifted lobes, `StrandRanges` (one sparse-morph run per strand: strands that follow a face's morphs at their roots). Draw it as an
opaque cut-out core (alpha-to-coverage under MSAA, casting shadows) + a blended thin pass. Gate `tools/check_hair_strands.cs`.
MALLEUS: People/README.md "Strand hair".

**[malleus-providence] `SurfaceHook.Compose(key, a, b, …)`** merges hooks into one (declarations joined, each part's code in
its own `{ }` scope, the last part's fog). A hook's `Varyings` / `Attributes` may end without `;` (`"vec3 vRestN; vec2
vPart"`, as the people hook's do): a single hook is fine (the emitter terminates the list), and Compose now terminates
every part before joining — before, the next part's first declaration ran into it ("syntax error, unexpected FLOAT").
MALLEUS's angels compose `people_v1` with their apparition hook this way. Gate: `tools/check_shaderhooks.cs` §8.

`ShaderGlobals` values reach every program with the frame uniforms; with nothing declared the engine's programs are byte
for byte the hookless ones. A global hook composes before each material's own hook. Program caches key on (hook source,
feature set, defines, globals version).

**[malleus-environment] `Materials.Shader` programs get the globals too.** A custom-GLSL program (`GlslMeshShader`) is
prefixed with `ShaderGlobals.Glsl` (uniform declarations + `Declarations`, deduplicated against the program's own
uniforms) in both stages, and its frame binding uploads the global values — as the table above always promised
("+ `ShaderGlobals`"). Before, a custom shader that used `uMalTime` / `malFog` compiled on GL by luck of the driver and
failed on WebGPU ("uMalTime undeclared"): rain, mist sheets, fog banks and lightning in MALLEUS are custom shaders.

**[malleus-environment] vec4 uniform arrays** (three.js `uniforms: { uArr: { value: [v4, v4, …] } }`):
`material.Set("uArr", Vector4[] values, count = -1)` / `material.SetUniform(...)` / `hook.Set(...)` for
`uniform vec4 uArr[N];` in hooks and custom shaders. The material keeps the caller's array (edit it in place every
frame — no allocation, no re-`Set`); it is uploaded with every apply through the cached location of `"uArr[0]"`
(`Shader.SetUniformFloats`, both backends); a program that does not use the array skips it. MALLEUS: the ground's 15
layer means, the weather light pool `uWxLP[9] / uWxLC[9]` and room boxes. Gate: `tools/check_uniform_arrays.cs`
(custom GLSL array edited in place, hooked-material array, a `ShaderGlobals` value in a custom shader — each tile
against a plain-vec4 twin, WebGPU and `--gl`).

## 5. Points, lines, sprites

```csharp
var stars = new PointsComponent(positions, starMat, colors) { Size = 2f, SizeAttenuation = false,
    Hook = new SurfaceHook("twinkle") { Attributes = "float aPhase;", Varyings = "float vT;",
        Vertex = "vT = 0.5 + 0.5 * sin(u_time * 3.0 + aPhase); size *= vT;",
        Fragment = "float d = length(pointCoord - 0.5); if (d > 0.5) discard; color.rgb *= vT;" } };
stars.SetAttribute("aPhase", phases, 1);
node.AddComponent(stars);
node.AddComponent(new LineComponent(xyz, mat, LineMode.Strip) { Width = 6, Dashed = true, DashSize = 0.2f, GapSize = 0.1f });
node.AddComponent(new Sprite3DComponent(mat) { Rotation = 0.6f, Center = new(0.5f, 0f), SizeAttenuation = true });
```

All three are GPU-expanded quads (instanced): no hardware point-size limit, wide lines with round caps (pixels or
`WorldUnits`), dashes along `computeLineDistances`-style distances, identical on both backends. They take a `Material` for
colour × vertex colour × map, alpha map, blending, depth, cutout and render order; fogged; opaque ones draw after the
opaque meshes, blended ones sort with the transparent meshes by their centre (as three sorts Points / Lines / Sprites).
Point size = `Size × viewportHeight / 2 / depth` with attenuation (three's formula), else pixels. No shadow casting.

## 6. Textures

- `Texture.CreateCube(name, size, type, mips)`, `SetFace(face, level, data)`.
- `Texture.CreateArray(name, w, h, layers, format, type, options)` (R / RG / RGB / RGBA × 8-bit / half / float),
  `SetLayer`, `UpdateLayer(layer, x, y, w, h, floats)`, `UpdateLayerBytes(…)`; mips per options.
- `Texture.Create3D(name, w, h, d, format, floats | bytes, halfFloat, options)`, `Update3D(x, y, z, w, h, d, data)`.
- `TextureOptions.FlipY`, `PremultiplyAlpha` (RGBA8 uploads; pooled scratch, no per-frame garbage).
- Sample all of them from hooks / custom shaders: `m.Set("uVol", tex)` + `uniform sampler3D uVol;` (the GLSL translator
  maps them to WebGPU texture views).
- Custom textures of materials take units 5–8, then 24–29 ([wyrdmark-post] 30 = the volumetric fog volume); the engine binds the rest (§11 "Texture units").

## 7. Skinning: one joint buffer per frame

Every skinned mesh collected in a frame writes its palette once into `JointPaletteBuffer` (a GL buffer texture / a
WebGPU read-only storage buffer through the translator), uploaded once; colour and shadow draws set one int
(`u_jointBase`). Custom shaders read `bdvJoint(i)` / `skinMatrix()` (the `Skeleton.boneTexture` use case). The three.js
layer's own skinned programs (with `u_joints[]`) keep the uniform-array path.

## 8. Measurements (2026-11-06, Apple M4, six agents sharing the machine — load average 15–30, ranges over repeated runs)

**Parity with three.js r186** (`check_materials2`, 800×450, mean |Δ| of 255 / % of pixels off by more than 8):

| scene | GL | WebGPU | note |
|---|---|---|---|
| lights (point, spot, directional, hemisphere on 15 physical spheres) | 0.07 / 0.02 % | 0.07 / 0.02 % | same BRDF and units |
| hooks (vertex, surface, per-light, final hooks, globals, instanced attribute + colour) | 0.01 / 0 % | 0.01 / 0 % | onBeforeCompile equivalent |
| hooks2 (global fog + global hook with define opt-out, Normal model, custom point shader) | 0.01 / 0.02 % | same | |
| fog (FogExp2) | 0.01 / 0 % | same | |
| prims (points, thin / dashed / 8 px lines, sprites) | 0.01 / 0.01 % | same | |
| textures (2D arrays, 3D) | 0.00 / 0 % | same | |
| env (IBL, 15 materials) | 1.66 / 9 % | same | different prefilter by design (GGX vs PMREM blur), exact sheen albedo |
| glass (transmission + volume) | 1.28 / 8.5 % | same | bicubic mips vs three's |
| WebGPU vs GL, every scene | — | max 1 | |
| white furnace (energy conservation), all roughness, metal + dielectric | ±1/255 | ±1/255 | three has no such check |

**Frame cost**, 400 spheres (384k triangles), 4 physical feature sets, probe + 3 lights, 1600×900:

| | frame (GPU-bound throughput) | CPU per frame | draws |
|---|---|---|---|
| three.js in Chrome, 400 materials | 3.7–5.1 ms | 1.3–3.2 ms (JS `render()` only; Chrome's GPU process not counted) | 400 |
| native WebGPU, 400 materials | 3.6 ms (11.5 under contention) | render 1.15–1.5 ms (whole engine render) | 400 |
| native GL, 400 materials | 5.3–6.9 ms (CPU-bound) | render 4.9–6.4 ms | 400 |
| three.js in Chrome, 100 shared materials | 2.9–3.5 ms | 1.1–1.7 ms | 400 (three does not instance) |
| native, the same 100 shared material objects | WebGPU 4.3 ms (12.9 under contention), GL 3.0–5.0 ms | WebGPU render 0.96–2.4 ms, GL 2.4–3.9 ms | 100 (automatic instancing; three: 400) |

**Image-based light bake**, a 128² sky dome (MALLEUS `sky/envmap.ts`):

| | per bake | per frame when re-baking every frame |
|---|---|---|
| three.js `PMREMGenerator.fromScene` | 2.5–4.5 ms throughput, 0.12–0.3 ms JS | 4.4–4.5 ms (bake + render) |
| native WebGPU, synchronous, compute prefilter (13 dispatches in one compute pass) | 1.9–2.1 ms throughput, 1.3–1.5 ms CPU | 3.25 ms (bake + render), 0.6 ms CPU |
| native GL, synchronous, fragment prefilter (no compute in GL 4.1) | 3.7–4.5 ms (~45 small passes) | 2.9 ms |
| (WebGPU with fragment passes instead, `BDV_PROBE_COMPUTE=0`) | 9–18 ms | 8.9 ms |
| native, time-sliced (`BeginCapture` + one `Step` a frame, 8 stages) | WebGPU stages 0.11–0.13 ms CPU mean, GL 0.04–0.4 ms | 1.6 ms (WebGPU), 0.75 ms (GL) |

Memory: a 128² probe is 1.05 MB (prefiltered cube, half float) + 1.05 MB (capture with mips) (+ 1.05 MB back buffer when
time-sliced); three's 128² PMREM keeps a 384×512 half-float cube-UV target plus its blur ping-pong target (3.1 MB).
Skinning: 66 skinned meshes upload ≈ joints × 64 B each once a frame (≈ 127 KB at 30 joints) instead of a 4 KB uniform
array per colour draw and per shadow draw (≈ 540 KB).

## 9. Merge notes (for the shadows / pipeline agents)

- **Pipeline** (done in the integration, §11): transmissive materials read the opaque scene through `ISceneColorSource`
  (`Core/MeshRenderer.Materials.cs`); with the pipeline's opaque grab on, `MeshRenderer.ExternalSceneColor` is the
  pipeline's `SceneTextures` opaque source and the internal `SceneColorGrab` is skipped. The capture point is
  `CaptureOpaqueScene()` right before `DrawTransparent` in `RenderRoot`.
- **Shadows:** the physical template calls `lightVisibility(i, p, N, L)` and `sunVisibility` from the shared `FragDecls`, so
  cascades / new spot or point shadows land in it automatically. Shadow programs of hooked / physical materials are built
  by `SurfaceHookPrograms.Shadow` (vertex hook, `Clip`, alpha hash and discarding fragment code run in the depth pass);
  skinned depth programs read the joint buffer (`SkinnedDepthShader.SetJointBase`).
- **Shared files touched** (all edits marked `[materials]`): `Core/MeshRenderer.cs` (program routing in the four
  `*ShaderFor`, transmissive classification, primitives, joint buffer, frame params), `Core/SurfaceGlsl.cs` (joint buffer
  GLSL, source radius in `lightAt`), `Core/SurfaceGlsl.Hooks.cs`, `Core/SurfaceHookShaders.cs`, `Core/MeshShader.cs`
  (`FrameParams` additions, fog uniforms, point-light dir), `Graphics/SkyShader.cs` (fog modes), `Core/WorldEnvironment.cs`
  (`Ibl`, `HemisphereUp`), `Graphics/Material.cs`, `Graphics/Texture.cs`, `Graphics/UniformBlock.cs`, `Graphics/SurfaceHook.cs`,
  `Graphics/GlslMaterial.cs`, `Core/DepthShader.cs`, `Animation/SkinnedMesh*.cs`, `Core/LightComponent.cs`,
  `Core/MeshRenderer.GpuScene.cs`, `Graphics/Rhi/Engine/RhiGl.Textures.cs` (a `Storage` flag on GL-emulated textures) and
  `Graphics/Rhi/Engine/RhiGl.Perf.cs` (`EnableStorage`, `MarkTextureUsed` for compute passes).

## 9b. Blending: `Material.CustomBlend` on both backends ([wyrdmark-fp-look] 2026-11-28)

`Material.CustomBlend` (three's `SubtractiveBlending`, `MultiplyBlending`, `CustomBlending`: separate colour / alpha factors
and equations) is applied by `MeshRenderer.ApplyState` through the GL state the WebGPU backend records (`RhiGl` →
pipeline blend state) — the same code on GL 4.1 and WebGPU, for meshes, skinned and instanced transparent draws. The one
WebGPU difference was MIN / MAX: GL ignores their factors (three keeps the material's `blendSrc` / `blendDst`, SrcAlpha /
OneMinusSrcAlpha by default); WebGPU rejects any factor but One, so the pipeline was invalid and the frame threw.
`RhiGl.Component` maps MIN / MAX to One / One (GL's meaning). The phase-A A/B renderer (`RhiSceneRenderer`,
`BDV_WEBGPU_RENDERER=phasea`) now honours `CustomBlend` too (it took only `Blend`). Gate: `tools/check_customblend.cs`
(alpha, additive, subtractive, multiply, Subtract, ReverseSubtract, Min, Max, premultiplied — each tile equal to the
analytic blend on GL and WebGPU, meshes and an instanced component, and the two backends equal).

## 10. Known gaps (not closed)

- **Per-draw material uniforms.** Physical programs bind their material inputs as loose uniforms per draw (the engine's
  existing binding model, translated into per-program std140 blocks on WebGPU). Per-material uniform buffers bound by
  offset would cut the remaining per-draw CPU; it is an RHI-wide change (every program family), not done here. Automatic
  instancing already collapses shared materials (100 draws where three issues 400).
- **In-shader output + transmission:** without the post stack the opaque capture is display-referred; it is decoded
  exactly for sRGB / gamma with no or Reinhard tone mapping, approximately for ACES / AgX / Neutral (use the post stack).
- **Primitives** (points, lines, sprites) cast no shadows and are not frustum-culled; `AlphaHash`, `Dithering` and
  `ToneMapped` apply to the physical / Lambert / Normal models only (not the legacy Lit / Pbr / Unlit).
- **Not implemented** (MALLEUS does not use them): material anisotropy, dispersion, rect-area lights, SH light probes,
  Lambert / Phong `envMap` combine, glTF import of the physical extensions (glTF still loads as `Pbr`).
- **Skin.MaxJoints** stays 64 on the CPU side: the three.js layer's own skinned programs still declare `u_joints[64]`. The
  engine programs read the joint buffer and have no GPU cap; raising the constant is safe once the three layer moves too.
- **GPU timing vs Chrome.** Chrome exposes no GPU timer queries to WebGL pages, so the frame comparisons are
  throughput-limited wall times (render N frames, then a read-back) on a machine shared by six agents (load 15–40).
- **[integration] Base maps are runtime flags.** The colour / normal / ORM / emissive / alpha maps are sampled under
  per-material flags, so a program declares all five whether its material has them (the physical layers' maps are
  compile-time features). Making them material keys (Unity's `_NORMALMAP`) would free up to 4 GL samplers for hook-heavy
  materials, at the price of more built-in variants; not needed by any shipped game (NovaRoma's terrain: 13 of 16).
- **[integration] WebGPU material samplers.** Material textures keep one sampler each (GL semantics: the state lives on
  the texture), so WebGPU's 16 samplers per stage cap a material at 14 textures under every frame feature (16 without
  shadows / probe) even though 128 textures could be bound. Sampler state declared per material slot (Godot-style
  `filter_*` / `repeat_*` hints) would lift that; and the emulated GL unit model has 32 units (custom textures 5–8,
  24–30: a 12th custom texture lands past unit 31 and only works on GL).
- **[integration] Transmissive instanced components** (`InstancedMeshComponent` with a transmissive material) still draw
  in the opaque lane (static and skinned meshes draw after the capture).


## 11. Program variants and the texture budget (integration, 2026-11-06)

The five engine agents' features met in one fragment stage: the sun box, two spot maps, the cascade array, the point-cube
array, the probe, the BRDF table, the scene colour and the joint buffer were declared by every surface program whether the
frame used them or not. A texture-heavy hooked material (NovaRoma's terrain splat: 7 textures) then needed 17 fragment
samplers — over macOS GL 4.1's hard limit of 16 (link error, crash) and over WebGPU's 16 samplers per stage (Metal's; the
draws were skipped). The fix is the native engines' one (Unity keywords, Unreal permutations, Godot 4 scene shader
variants): **a program declares only what its frame configuration uses.**

### Frame variants (`Core/SurfaceFrame.cs`)

| dimension | values | GLSL | declares |
|---|---|---|---|
| sun shadow | none / box / cascades | `BDV_SUN_SHADOW` 0 / 1 / 2 | `u_shadowMap` (2D) or `u_shadowCascades` (2D array) |
| shadowed spots | 0 / 1 / 2 | `BDV_SPOT_SHADOWS` | `u_shadowSpots` (ONE 2D array, both slots) |
| shadowed point lights | off / on | `BDV_POINT_SHADOWS` | `u_shadowPointMap` (cube array) |
| image-based light | off / on | `BDV_IBL` | `u_envMap` (physical models only) |

- **Key** = `sun + 3·spots + 9·point + 18·ibl` (36 values). `MeshRenderer` fixes it once per render, as soon as the frame's
  shadow / probe configuration is known (before any draw), and every lane picks its program with one array read:
  `SurfacePrograms.Static / Instanced / Skinned(shading, key)` for the built-in Unlit / Lit / Pbr families (now shared by
  every renderer of the process: world, camera passes, reflections, render targets, probe captures) and
  `SurfaceHookPrograms.Static / Instanced / Skinned(shading, key)` for hooked / physical programs (a flat array per program
  set). Programs are created on first use: **only the configurations a scene renders with exist** (a scene that keeps its
  shadow and probe setup compiles one variant per material program, as before). Steady state: no lookup allocates.
- **[malleus-kernel] IBL under the frame pipeline**: the frame variant's `ibl` bit is `Ibl.Probe is { IsReady: true }` for
  every renderer, the pipeline's world pass included (it was gated by `!ForceHdr`, which the pipeline sets on the world
  renderer, so `RenderPipelineSettings.Enabled` silently switched image-based light off). Probe captures already null the
  probe for their own renders (no feedback).
- **Fewer variants per family**: `SurfaceFrame.For(shading, key)` drops the dimensions a model never reads — Unlit and the
  Normal visualisation are the same program in every frame, the legacy Lit / Pbr models ignore the probe.
- **Material features stay where they were**: the scene colour exists only in transmissive programs (`PHYS_TRANSMISSION`),
  the physical maps only with their layer (`PHYS_*MAP`), the joint buffer only in skinned vertex stages.
- The helpers stay callable from hooks in every variant: `sunVisibility`, `lightVisibility`, `cascadeVisibility`,
  `spotShadowVisibility`, `pointShadowVisibility` return 1 for an absent feature (`physEnvRadiance` / `physEnvIrradiance`
  return 0 without a probe). Absent features run no code at all (previously one uniform test each).
- A hook's `Uniforms` are de-duplicated against the declarations the variant really makes (`GlslActive`, a small
  preprocessor): a hook may declare `u_sceneColor` / `u_sceneInfo` (`SceneTextures.Glsl`) on any physical material.
- Shadow-pass programs (depth) are variant 0: they shade nothing, so they declare no shadow map or probe.

### Packed where it is free

- **Spot shadows → one depth array** (`Graphics/SpotShadowMaps.cs`, unit 12): a layer per slot, each slot rendering into
  its own `ShadowResolution`'s corner (`u_shadowSpotRes`), same depth format, same WebGPU border ring. Measured identical:
  `spotshadow_test` before / after, GL and WebGPU, max channel difference 0. Two shadowed spots cost one sampler slot.
- **The sun box is NOT made a 1-layer cascade array**: under variants a program declares the box OR the cascades (they are
  mutually exclusive per frame), so packing would save no sampler and no memory, while moving the box map — its GL
  clamp-to-border lookup, the WebGPU static-shadow cache's copies, the three.js layer's `directionalShadowMap` on unit 2 —
  onto a different texture type. Measured saving: 0 samplers in every frame configuration; not done.

### Texture units

| unit | bound | by |
|---|---|---|
| 0, 1, 3, 4, 15 | per draw | colour, normal, ORM, emissive, alpha maps |
| 16–23 | per draw | physical-layer maps |
| 5–8, 24–30 | per draw | custom material textures (`Material.Set(name, texture)`) |
| 2 | per frame | sun box map |
| 9, 10, 11 | per frame | probe, BRDF table, scene colour |
| 12 | per frame | spot shadow array |
| 13 | per frame | sun cascade array (was 16: it collided with the roughness map after the merge) |
| 14 | per frame | joint buffer (vertex) |
| 31 | per frame | point-light cube array (was 17: it collided with the metalness map) |

### The budget

- **GL 4.1: 16 fragment samplers.** Frame textures of the worst variant: sun 1 + spots 1 + points 1 (+ probe 1 + BRDF 1
  + scene colour 1 for a transmissive physical program) = 3 (6); a material may use the rest. NovaRoma's terrain under its
  box-shadow frame: 5 base maps + 7 hook textures + 1 = 13.
- **WebGPU:** the device requests the adapter's limits (Apple GPUs: 128 sampled textures, 16 samplers per stage). The
  frame's textures (shadow maps, probe, BRDF table, scene colour) read through **two shared samplers** in the translated
  program (clamp + nearest for the depth maps, clamp + trilinear for the rest — the states those engine-owned textures
  always have; `GlslTranslateOptions.SharedEngineSamplers`, `ProgramLayout.SharedSamplers`), the way native engines bind
  static samplers. A material texture keeps its own sampler (GL semantics: state per texture), so a WebGPU program may use
  up to 14 material textures with every frame feature on — 20 textures in all, past GL's 16.
- **Over budget never crashes.** GL: a census before link (preprocessed source, samplers referenced from code reachable from
  `main`; the driver has the last word) and, when the program does not fit, ONE line —
  `[gl] texture budget: program 'hook_x_physical_f…_static' [sun=cascades spots=2 point ibl] needs 20 fragment samplers, the
  limit is 16: material 14 (u_diffuse … uSmpD) + frame 6 (u_shadowCascades … u_sceneColor); its draws are skipped` — then the
  program binds a no-op stand-in. WebGPU: the same line from the translated layout against the device limits (before any GPU
  object is made) instead of wgpu's "Validation Error"; the draws are skipped as before. `SurfaceFrame.OverBudget` counts them.
- `BDV_SAMPLER_REPORT=1`: every program's sampler count at capture (GL: the driver's active samplers + the census per stage;
  WebGPU: textures / samplers / shared samplers per stage). Every `--shot` run prints
  `[shaders] gl programs=N link_ms=… | surface programs=N over_budget=N keys=[sun=box spots=0]:5, …`.
- Gate: `dotnet run tools/check_samplers.cs` (both backends): a 16-sampler material (static + skinned) under every frame
  feature renders on both and matches; a 20-texture material is one budget line + skipped on GL and renders on WebGPU; the
  same material fits GL in a frame without shadows / probe; one opaque capture per frame (below).

### One opaque-scene capture

Glass (the materials model) and the pipeline's opaque grab captured the opaque scene separately when both were active.
Now `MeshRenderer.CaptureOpaqueScene()` (between the opaque and transparent lanes) captures it once for everything that
reads it this frame and not at all when nothing does: the pipeline's grab (`OpaqueGrab`) when a transmissive material or a
transparent material sampling `SceneTextures.Color` / `Depth` is drawn — and then the transmissive materials refract that
capture (`SceneTextures` opaque source as `ExternalSceneColor`) — else the renderer's own grab for transmissive draws.
The mip chain is built only when a refracting material reads blurred levels (IOR &gt; 1: three's and the engine's lookup at
`log2(width) · roughness · ior` is above level 0 at every roughness). One convention for both readers: `u_sceneInfo` =
(1/w, 1/h, valid, log2 w), `u_sceneLevels` = the capture's last mip. `SceneCaptureStats` counts pipeline grabs, own grabs,
mip chains and skipped grabs.

### Measured (Apple M4, machine shared with other agents; 3 runs each, cold shader cache `BDV_SHADER_CACHE=off`)

**NovaRoma** (`--quick --seed 1234`, 120 frames, 1280×720):

| | pre-merge (`_base`) | merged, before this fix | now |
|---|---|---|---|
| GL | 36 programs, 120–123 ms link | **crash** (17 fragment samplers) | 29 programs, 89–91 ms; 5 surface programs, 1 variant (`sun=box spots=0`) |
| WebGPU (cold translate) | 25 programs, 219–406 ms | 24 programs, 211–385 ms, the terrain skipped | 25 programs, 212–227 ms, nothing skipped |
| picture | — | terrain missing (WebGPU) | = pre-merge: the remaining differences are NovaRoma's own run-to-run particles (two runs of the integrated build differ by more, 1.27 % vs 0.39 % of pixels &gt; 8) |

**check_materials2 scenes** (800×450; programs / ms, ranges of 3 runs; "before" = the merged engine before this fix):

| scene | GL before | GL now | WebGPU before (cold) | WebGPU now (cold) | surface variants now |
|---|---|---|---|---|---|
| env | 22 / 152–159 | 14 / 45–46 | 8 / 154–340 | 8 / 119–132 | 6 |
| lights | 21 / 154–158 | 13 / 41–42 | 7 / 151–155 | 7 / 115–117 | 6 |
| hooks | 17 / 101–102 | 9 / 20–21 | 3 / 102–104 | 3 / 90–92 | 2 |
| hooks2 | 19 / 110–111 | 11 / 26 | 5 / 111–113 | 5 / 97–99 | 3 |
| fog | 16 / 87–89 | 8 / 13–14 | 2 / 87–89 | 2 / 82–84 | 1 |
| glass | 17 / 104–106 | 10 / 23 | 4 / 106–108 | 4 / 95–97 | 3 |
| lanes | 19 / 115–116 | 11 / 29–30 | 6 / 113–115 | 6 / 101–105 | 3 |
| prims | 19 / 82–85 | 11 / 14–15 | 5 / 86–89 | 5 / 87–93 | 0 |
| textures | 24 / 93–99 | 16 / 25–28 | 10 / 84–88 | 10 / 89–143 | 0 |

GL compiles 4–6× less: the built-in families are no longer compiled eagerly by every renderer (8 programs each, most
never drawn) and a variant carries only its frame's code. WebGPU translates the same programs ~10–25 % faster (fewer
declarations); a warm disk cache makes both negligible. Every scene's picture is the merged engine's, both backends, max
channel difference 0–1 (`shadow_gate` csm / point / skinned / foliage, `spotshadow_test`, all nine materials2 scenes).

**Per-frame managed allocation** (`--bench 300–400`, KB / frame, whole process; before → now):

| scene | GL | WebGPU |
|---|---|---|
| materials2 glass (transmission) | 0.8 → 0.8 | 3.0 → 2.6 |
| materials2 env (probe) | 0.8 → 0.8 | 1.6 → 0.7 |
| shadow_gate csm / point | 0.8 → 0.8 | 1.2 / 1.0 → 0.9 / 0.9 |
| spotshadow_test (spot array) | 0.8 → 0.8 | 1.0 → 0.7 |
| samplers_test, no frame features, nothing transmissive | 0.8 | 0.9 |
| … with the pipeline's grab + a haze card reading it | 0.6–0.8 | 0.9 |
| … every frame feature on (10 shadow passes), nothing transmissive | 0.6 | 1.9 |
| … every frame feature on + transmission (mip chain each frame) | 0.8 | 4.1–4.2 |

The variant lookups, the capture decisions and the shared samplers allocate nothing (GL stays at the engine's 0.6–0.8 KB
baseline in every configuration). What remains on WebGPU is the RHI's, not this code's: ~0.1 KB per render pass (the
shadow passes; docs/native/shadows.md) and the mip-chain generation of a transmissive frame (`RhiMipmaps`, one render pass
per level) — which now runs only when a refracting material needs the chain.

## [wyrdmark-perf-render] Hook switches prepared off the main thread (2026-11-28)
`Material.PrepareSurfaceHook(next)`: every program the material has drawn with so far is made for `next` on a worker thread
with the same pipeline states (`PipelinePrecache.Prepare`, taken at first use); true once assigning `SurfaceHook = next`
compiles nothing on the main thread. For specialised variants of a hook (code the frame never runs, removed: register
footprint, occupancy). `Material.CreateTwin(name)`: a second material for the same surface with its own program, sharing the
uniform block (never a frame behind). WebGPU only (GL: false — the caller keeps its program).

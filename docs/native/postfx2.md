# Volumetrics and the missing post effects (post-2): froxel fog, GTAO, bokeh DOF, TAA, auto-exposure, 3D-LUT grade, sun shafts

[wyrdmark-post] Engine wave 1, package E6 (the native WYRDMARK port). Everything here hangs off the frame pipeline
(`w.Environment.Pipeline`, docs/native/pipeline.md) and is off until you add it. WYRDMARK's post chain (three.js r186,
`wyrdmark/src/post/*`) set WHAT and HOW GOOD; the design is a native engine's: compute on WebGPU (froxels, histograms,
gathers, baked LUTs), fragment fallbacks on OpenGL 4.1, everything fused into the post chain's full-screen passes where it
can be, no CPU readbacks, no per-frame allocation.

Code: `src/BdvEngine/Graphics/Pipeline/` — `VolumetricFog.cs`, `Gtao.cs`, `DepthOfField.cs`, `Taa.cs`, `AutoExposure.cs`,
`ColorGrading.cs`, `SunShafts.cs`, `MotionBlur.cs`, `PostCompute.cs` (shared compute plumbing); hooks in `RenderPipeline.cs`,
`Graphics/SkyShader.cs` (the fog GLSL), `Core/MeshShader.cs` (frame uniforms), `Gl/Shader.cs` (the `BDV_VOLFOG` define),
`Graphics/ShaderGlobals.cs`, `Core/MeshRenderer.Pipeline.cs` / `.Materials.cs` (after-opaque hook). All edits are tagged
`[wyrdmark-post]`. Gate: `tools/check_postfx2.cs` (both backends). Sketch (engine test rig — placeholder geometry):
`sketches/postfx2_test.cs`.

## The whole chain (what WYRDMARK's look needs)

```csharp
var rp = w.Environment.Pipeline;
rp.Enabled = true; rp.Msaa = 4;

var fog = rp.VolumetricFog;                 // §1 — not a post effect: filled after the shadows, applied in every surface shader
fog.Enabled = true;
fog.FogColor = fogC; fog.FogSunColor = sunSide;
fog.HeightDensity = 0.022f; fog.HeightFalloff = 1 / 22f; fog.DistanceDensity = 0.0024f;
fog.HazeDensity = 0.0013f; fog.HazeColor = haze; fog.NoiseAmount = 0.8f;   // wisps
fog.AirDensity = 0.011f; fog.SunIntensity = 0.48f;                          // shafts through the canopy

var post = rp.Post;
post.Add(new TaaEffect());                  // §6 — optional, FIRST (instead of / with MSAA)
post.Add(new GtaoEffect { Strength = 0.95f });                              // §2 — runs between the opaque and transparent lanes
post.Add(new DepthOfFieldEffect { FarStart = 55, FarEnd = 260 });           // §3
post.Add(new SunShaftsEffect { Intensity = 0.8f });                         // §7
post.Add(new BloomEffect { Strength = 0.22f, Threshold = 1f });
post.Add(new AutoExposureEffect { Key = 0.16f, Strength = 0.3f, MinExposure = 0.8f, MaxExposure = 1.42f });   // §4
post.Add(new ColorGradingLut { Curve = TonemapMode.AcesFilmic, Exposure = 1.08f, Toe = 0.28f, HuePreserve = 0.42f });  // §5
// + the game's own ShaderEffects (vignette, damage / frost / poison overlays …) fuse into the same pass
```

With MSAA that is: the world pass (froxel compute after the shadow passes; GTAO compute + composite after the opaque
lanes), the depth grab, resolve, 5 small producers (DOF, sun shafts, bloom, exposure; the LUT bake only on frames whose
grade changed) and ONE fused full-screen pass (`post.taa+dof+sunshafts+bloom+exposure.auto+grade.lut+…`).

## 1. Froxel volumetric fog (`rp.VolumetricFog`, `VolumetricFogSettings`)

Frostbite / UE4 design. A view-aligned grid — `TileSize` px × `TileSize` px × `Slices` (default 8 × 8 × 64, so 160×90×64
at 1280×720, 200×113×64 at 1600×900), slices spaced by `Range · (s / Slices)^Exponent` (160 m, exponent 2: fine near the
eye) — is filled every frame by ONE compute dispatch, right after the world pass's shadow passes (so it reads this
frame's cascades), blended with its reprojected previous frame, and integrated front to back by a second dispatch into
in-scatter + transmittance. Beyond `Range` an analytic tail (the same media in closed form) continues seamlessly.

**Media** (per froxel; animate every field per frame):
| field | what | WYRDMARK |
|---|---|---|
| `Density` | constant (1/m) | — |
| `HeightDensity`, `HeightFalloff`, `HeightBase` | exponential height fog | FOGU.uFogHeightA / B / Base |
| `NoiseAmount`, `NoiseScale`, `Wind` | 3-D noise breakup of the height fog (ground wisps), drifting | LOOKS.wisps, the wind offset |
| `DistanceDensity` | three's FogExp2 look (T = exp(−(σd)²)) as a medium that thickens with distance | FOGU.uFogDensity |
| `MistDensity`, `MistTop`, `MistSoftBelow/Above` | a noisy mist slab (sheets) below a height | FOGU.uMist / uMistTop (Veil mist) |
| `HazeDensity`, `HazeColor` | aerial haze with its own colour (far hills → painted layers) | LOOKS.haze / LU.uHazeCol |
| `Volumes` (`FogVolume`), `FogVolumeComponent` | up to 16 spheres / boxes that ADD density or CLEAR the fog (soft, noisy edge) — a per-frame list, or components on scene nodes (follow the node, inspector-editable) | FOGU.uClear (Wisplantern bubbles) |
| `AirDensity`, `AirFalloff`, `AirBase` | a medium that only scatters the sun through the shadow maps: shafts without more fog | LOOKS.air |

**Light**: an art-directed ambient (`FogColor` with a sun-side lobe toward `FogSunColor`: `SunLobe`·pow(μ, 8) +
`SunLobeTight`·pow(μ, 48), × (1 + `HorizonGradient`·clamp(3·dir.y)) — exactly WYRDMARK's `fogCol()`), the sun / moon
(`env.Sun` × `SunIntensity`, `SunScatter` of the fog's density + the air) **through the cascaded shadow maps** (bilinear
2×2 compare per froxel, jittered per frame → god rays through canopies) with phase `PhaseFloor + PhaseGain·HG(μ,
Anisotropy)` (WYRDMARK 0.08 + 1.7·HG(0.52)), and the frame's point / spot lights (nearest `MaxLights` ≤ 16 within reach,
the engine's attenuation and cone, × `LightScatter`) — a lantern lights the mist around it, a campfire glows in the fog.
**`FogVolume.Glow`** ([wyrdmark-fp-look]): a volume's own lit MIST wall — in-scatter `Glow × exp(−max(0, d − GlowInner) /
GlowFalloff) × (cleared) mist density` (d = the edge distance in fractions of the size, edge noise included): TS FOG_FS's
`uGlowCol · glow` (the Wisplantern bubble), without lighting the rest of the fog. **WYRDMARK sets `LightScatter = 0`**: TS's
fog (VOL_FS + FOG_FS) scatters only the sun / moon and that glow — the point-light in-scatter drew a large halo round every
lamp, fire and creature light (bosses-b's Spinner in the Veil mist, the hulder lantern) and brightened fire-lit nights.

**Temporal reprojection**: every froxel is sampled at a Halton(2,3,5) jittered position inside it and blended
(`TemporalBlend`, 0.1) with the previous frame's volume at the reprojected position of its centre (history rejected off
the previous grid, after a > 50 m jump, a `Range` / `Exponent` change).

**Applied by every shader that fogs.** `applyFog(color, fragPos, viewPos)` — the engine fog every lit / PBR / physical /
hooked surface program and every `Materials.Shader` calls — is now `bdvVolumetricFog(bdvClassicFog(…), fragPos)`:
`color · T + S` from the integrated volume (one trilinear 3D fetch) and the tail. Opaque, alpha-blended, cut-out,
skinned and instanced materials therefore fog identically, in the world pass and in camera passes (an FX layer); there
is no full-screen fog pass to get wrong for transparents. GLSL for your own shaders (`VolumetricFog.ApplyGlsl` is inside
the engine fog GLSL):

| function | use |
|---|---|
| `vec3 bdvVolumetricFog(vec3 color, vec3 worldPos)` | fog a colour (a custom `SurfaceHook.Fog` / `ShaderGlobals.Fog` body calls it; `engineFog()` already does) |
| `vec4 bdvVolumetricFogST(vec3 worldPos)` | in-scatter (rgb) + transmittance (a) |
| `float bdvVolumetricTransmittance(vec3 worldPos)` | additive effects: `color * T` (adding in-scatter per additive layer would double it) |
| `vec3 bdvVolumetricFogSky(vec3 color, vec3 viewDir)` | a sky shader: the volume (× `SkyVolume` above the horizon band) + the tail to `SkyDistance` × `SkyFog` toward the horizon (`SkyHorizon`): WYRDMARK's `uSkyFog` behaviour; the engine's gradient sky calls it |

Programs read the volume only when compiled with `BDV_VOLFOG`: the first enabled fog turns shader support on
(`VolumetricFog.EnableShaderSupport()`; call it yourself before creating custom `Materials.Shader` programs) — every
material then routes through the generated surface programs, rebuilt once with the define and one extra sampler
(`u_volFog`, texture unit 30, which material textures never take; on WebGPU it shares the engine's linear sampler). Without
it the functions are identities: no sampler, no cost. Only the world camera's passes sample the volume (planar
reflections, probe captures and camera passes with their own camera keep the classic fog).

**Per-biome looks**: keep one `VolumetricFogSettings` per biome / weather and `fog.Blend(a, b, t)` into the live one each
frame (and `ColorGradingLut.Blend(a, b, t)` for the grade) — WYRDMARK's LOOKS / palette blend at the player, allocation-free.

**Debug**: `Debug = 1` transmittance, `2` in-scatter. **Stats**: `GridX/Y/Z`, `UsedCompute`, `RecordMs`, `GpuMs` (with
`GpuTiming`), `Bytes` (three RGBA16F volumes: 21 MB at 1280×720, 33 MB at 1600×900 with 8 px tiles; 12 px tiles: 15 MB).

**OpenGL 4.1**: the same GLSL in fragment passes — inject and integration both 8 slices per draw through 8 colour
attachments (each pixel walks its column once): 16 render passes for 64 slices (one draw per slice cost ≈ 20 ms of GPU
on macOS GL, where every attachment change starts a new render pass). Same picture.

## 1b. Sun shafts by ray march (`VolumetricFogSettings.SunMarch` + `VolumetricSunEffect`) [look2]

```csharp
fog.SunMarch = true; fog.SunMarchSteps = 20; fog.SunMarchResolution = 0.25f; fog.SunMarchRange = 140f;   // TS 'high'
rp.Post.Add(new VolumetricSunEffect());
```
WYRDMARK's TS post VOL_FS/FOG_FS sun term: one compute dispatch over a ¼-res target — per pixel a ray from the eye to the
opaque depth (≤ range), N quadratic steps jittered by interleaved-gradient noise, summing the cascades' visibility × (air +
fog × `SunScatter`) × the fog's transmittance so far (the froxels' media: noise-broken height fog + mist). The fused post
pass upsamples it with TS's depth-aware bilinear (each low-res texel stores its distance) and adds sun colour ×
`SunIntensity` × (`PhaseFloor` + `PhaseGain`·HG) × the integral. With the effect in the chain the froxels drop their sun
term and its four shadow taps per froxel (counted once — gate "sun march: replaces the froxels' sun"). The froxel grid
(8 px tiles, temporally blended) smears thin beams; the march keeps them. Compute only: on GL 4.1 the froxels keep the sun.

## 2. GTAO (`GtaoEffect`, `EffectPhase.AfterOpaque`)

[look2] `Method = AoMethod.Sao`: WYRDMARK's own estimator (TS post AO_FS) in the same passes — `SaoSamples` (12) golden-spiral
samples within `Radius` (1.15 m 'high'), each weighted (r² − d²)³ · max(0, (v·N − 0.012 − 0.0015 z) / (0.01 + d²)), ×
`SaoIntensity`, faded out 90 – 170 m; same denoise and composite. It darkens open ground more than the horizon search
(Chrome's hearth_noon meadow: −31 % lit ground vs GTAO's −23 %). Gate "sao: darkens contacts / leaves the sky alone".

Jimenez et al. 2016. Runs **inside the world pass, between the opaque lanes and the transparent lane**: the pipeline
takes the opaque grab (depth + colour, a blit/resolve), then three compute dispatches at half resolution — nearest view
depth of each 2×2, GTAO (per pixel `Slices` (2) directions rotated by interleaved-gradient noise, `Steps` (8) horizon
samples each way within `Radius` metres (≤ `MaxPixels`), the cosine-weighted visible arc against the depth-derived normal,
`Power`) and a 5×5 depth-aware denoise — and one full-screen draw composites it onto the multisampled colour with a
depth-aware upsample. Water, glass and particles draw after it and are never darkened by the occlusion of what lies
behind them (WYRDMARK composited AO before its water pass for the same reason). Emissive pixels (luminance
`EmissiveStart` … `EmissiveEnd`) are left alone; it fades out over `FadeStart` … `FadeEnd` m; with the volumetric fog on it
darkens the surface and not the fog in front of it: `c' = c·ao + S·(1 − ao)` (blend One, SrcAlpha; alpha kept).
`TemporalNoise` rotates the slices per frame (with TAA). `Debug = 1` shows it. OpenGL: the same GLSL in half-res fragment
passes.

**Placement and cost.** `BeforeTransparents = true` (default, the order above) needs the world pass split after the opaque
lanes: with MSAA the targets are stored, resolved and loaded once more — that split, not the occlusion itself (≈ 0.9 ms at
960×540), is most of GTAO's frame cost. `BeforeTransparents = false` computes the same occlusion from the frame's depth
after the world pass and composites it in the fused post pass (no split; `Phase` becomes `Post`, it is a producer and the
composite fuses with the colour work after it): transparent surfaces that write depth (water) get their own occlusion,
particles / glass that don't are darkened with the surface behind them. Use it on low settings or when the transparent
lane is light; the gate checks both placements agree on opaque contacts.

## 3. Bokeh depth of field (`DepthOfFieldEffect`)

Scatter-as-gather at half resolution: prefilter (Karis-weighted colour + signed CoC from the nearest depth of each 2×2),
the near CoC's max over 16×16 tiles dilated by one tile (a blurred foreground spills over the sharp background), a
golden-spiral disc gather of `Taps` (36) that keeps a **far** layer (only samples whose own CoC reaches this pixel and
never farther than this pixel's own blur: no sharp foreground bleeding) and a **near** layer with coverage, bright samples
boosted (`BokehBoost`: lights open into discs), composited in the fused post pass from the full-resolution depth.
WYRDMARK parameters: `FarStart` / `FarEnd` (sharp until 55–150 m, soft by 190–750 m per biome), `MaxRadius` (0.0125 of
the frame height), `SkyBlur` (0.85 by day, 0.15 at night), optional near blur `NearStart` / `NearEnd` (0.5 / 2 m).
**`TransparentsSharp`** (default): the blur is computed from the opaque world (the opaque grab) and only that part of the
pixel is replaced — `c + (blur(o) − o)` — so particles, fire and glass over a blurred background stay crisp (WYRDMARK drew
its fx pass after the DOF). Four compute dispatches; GL: fragment passes (the gather writes both layers through MRT).

**`Material.BeforeOpaqueGrab`** ([wyrdmark-fp-look] 2026-11-28): `c + (blur(o) − o)` is exact for layers that ADD over the
world; an alpha-blended layer that hides part of it (a veil of α 0.8 lets 20 % of `o` through) still gets the whole sharp
`o` subtracted — far bright points under it turn into dark-cored rings (WYRDMARK's eclipse veil / moon disc over the atmos
stars, `--view bosses-b --boss skoll --look moon`). In TS those meshes are in `R.scene` (the image the fog and the DOF
process), not in `R.fxScene`. A transparent material flagged `BeforeOpaqueGrab` leaves the transparent lane and draws — in
its order — at the end of the opaque world, before the grab / the TransparentAfterResolve resolve (`MeshRenderer.
DrawWorldLayerTransparent`): it is part of the DOF's source and of what refraction sees, blurred with the world. Default
off (nothing else changes; allocation-free list split). Gate: `tools/check_postfx2.cs` "dof: a world-layer veil blurs with
the world" (camp batch `dofveilref` / `dofveil` / `dofveilw`: far emissive points under a dark α 0.8 veil — the lane variant
shows the dark cores, the flagged one none).

## 4. Histogram auto-exposure (`AutoExposureEffect`)

Compute: a 256-bin log2-luminance histogram of the scene at quarter resolution (workgroup-shared bins, centre-weighted:
`CentreWeight`), a one-thread resolve that takes the mean between the `LowPercent` and `1 − HighPercent` quantiles,
adapts toward it (`SpeedUp` / `SpeedDown`, 1/s), and writes `clamp((Key / mean)^Strength · 2^Compensation, MinExposure,
MaxExposure)` into a 1×1 texture the fused pass multiplies by — this frame's value, no CPU round trip. WYRDMARK: `Key`
0.16, `Strength` 0.3 (its gentle `pow(key/adapted, 0.3)`), limits 0.8 … 1.42 − 0.36·night² (× (1 − 0.18·gloom) in storms)
per frame. `ExposureTexture` for game shaders; `ReadBack` → `LastExposure` / `LastMean` (async, for UIs and the gate).
`Reset()` after a cut. GL: a 64×36 log-luminance pass + a 1×1 weighted-mean pass (ping-pong).

## 5. Baked 3D-LUT grade (`ColorGradingLut`, `Lut3D`, `LutLayer`)

The whole HDR → display transform is baked into ONE 32³ RGBA16F texture indexed by log2 of the exposed colour (`MinEv`
… `MaxEv`, −12 … +6), by one 4×4×4 compute dispatch on the frames where a parameter changed; the fused pass grades a
pixel with one fetch (+ an 8-bit dither). The built-in grade is every per-pixel step of WYRDMARK's FINAL_FS, in its order:
`Exposure`, white balance (`Temperature`, `Tint`), the `Curve` (any engine tone curve; ACES filmic = three's Hill fit) +
`Toe` (0.28·c·e^(−25c)) + `HuePreserve` (0.42: fires stay orange), sRGB, `Lift` / `Gamma` / `Gain`, split toning
(`ShadowTint`, `HighlightTint`, `BlueProtect`), hue-selective greens (`GreenSaturation`, `GreenShift`), `LookSaturation` /
`LookContrast`, fog-lifted shadows (`FogLift`), black `Crush`, `Saturation` / `Contrast` / `Desaturate`. **LUT blending**:
`Layers` (≤ 4 `LutLayer(Lut3D, Weight)`) are applied after the grade, each mixed by its weight — a weather LUT faded in,
two biome LUTs cross-faded. `Lut3D.FromCube(path)` (Adobe / Resolve .cube, DOMAIN_MIN/MAX), `ParseCube`, `FromFunction`,
`FromData`, `Identity`. `CustomGrade` replaces the built-in function with your GLSL `vec3 bdvGrade(vec3 hdr)` (parameters
`gUser[0..7]` via `Set`). Gate: the neutral LUT matches the analytic curve (`ToneMapEffect`) within the 8-bit step.

## 6. TAA (`TaaEffect`)

Add it first in the chain; the pipeline then renders the world pass with a Halton(2,3) sub-pixel jitter (`Phases`) — the
froxel grid, GTAO and TAA's reprojection use the unjittered camera. One compute dispatch per frame: reprojection of the
previous output through the nearest depth of the 3×3 (the camera's motion), a 5-tap Catmull-Rom history fetch, variance
clipping in YCoCg (`ClipGamma`), luminance-weighted blend at `Feedback` (0.9, less while the camera moves fast), and the
**auto-reactive mask** (FSR2's idea): wherever the final image differs from the opaque grab — particles, fire, glass,
water — the frame is taken nearly as is (`Reactive`); and materials mark themselves reactive through the scene's
alpha (`AlphaReactive`): an opaque material that writes alpha < 1 — wind-swayed foliage (`base.a = 1.0 - 0.6 * wind;` in
its SurfaceHook), and the cut-out edges of leaf cards by themselves — keeps less history there. `Sharpness` adds a light luminance-limited sharpen in the fused pass.
`Debug` 1 reactive mask, 2 rejected history. GL: the same resolve in a fragment pass. Things that move by themselves carry
their own motion (`ObjectMotion`, on by default, see §6b), so a creature that walks past leaves no trail. WYRDMARK
itself chose MSAA + FXAA ("no ghosting on creatures"): TAA is opt-in.

## 6b. Temporal upscaling (`TaaEffect.Upscale`) [upscale]

Draw the world at a lower resolution and still show a full-resolution picture:

```csharp
rp.RenderScale = 0.67f;                               // 45 % of the pixels
rp.Post.Insert(0, new TaaEffect { Upscale = true });  // built up again over the last frames
```

What FSR2 and DLSS do, without the neural network. Every frame the camera shifts by a fraction of a pixel, so over a few
frames the small picture has seen the detail between its pixels. `TemporalUpscaler` keeps the picture at the window's
resolution and adds each new frame's samples where they belong. The lower the resolution, the longer the sequence of shifts
(8 positions per window pixel, 64 at most). Textures are sampled as sharply as the window needs (`SurfaceDetail.Bias`), and
the interface is drawn at full resolution as always.

A point that moved must be found where it was before:
- the camera's motion comes from the depth;
- an object's own motion comes from a small pass that draws only what moved, skinned characters included
  (`MeshRenderer.Motion.cs`). It is skipped when nothing did.

**Not covered**: vertex movement inside a surface hook (wind in leaves) and instances that move inside one
`InstancedMeshComponent`. Both fall back to what the current frame shows there: softer, no trail.

`RenderScale` of 1 or more keeps the plain resolve. Both backends. `BDV_UPSCALE=1` / `0` turns it on or off for any game with
a `TaaEffect`, to compare. Gate: `tools/check_upscale.cs`; try it: `sketches/upscale_test.cs`.

## 7. Screen-space sun shafts (`SunShaftsEffect`)

The crepuscular rays the froxel volume can't make (sky light through cloud gaps and over ridges beyond its range):
quarter-res mask of sky pixels near the sun × their luminance (≤ `MaxLuminance`) × exp(−`Falloff`·d²) × the fog's sky
transmittance, three 10-tap radial blurs toward the sun (steps ×10 apart), added in the fused pass × `Tint` (default the
sun's colour) × `Intensity`, faded as the sun leaves the view. Raster passes on both backends.
[look2] `ThroughFog` (default true) dims the mask by the froxel volume's whole transmittance toward the sky; false (WYRDMARK,
TS post 6a: exp(−tMist)) by the mist slab only, so a thick height fog / haze doesn't eat the rays. `ScreenPosition` (uv,
null = the sun's projection) moves where the rays radiate from; the facing fade still follows the sun. WYRDMARK sets TS's
own origin: TS `sunScreen()` projects `cam.position · 1001` (its scratch vector is reused), and Chrome's Gloamwood beams come
from there (WmLook.TsShaftAnchor; WYRDMARK_TS_SHAFTS=0 anchors them on the sun).

## 8. Camera motion blur (`MotionBlurEffect`)

WYRDMARK's optional `motionBlur`: each pixel smeared along its own screen motion from the camera's movement (the previous
frame's view-projection of the point the depth holds), background only (fades in over `NearStart` … `NearEnd` m), at most
`MaxLength` of the frame, 7 taps, `Amount` (0.6). One Gather stage — fuses with the colour work after it. `Reset()` after a
cut. (Camera motion only, like WYRDMARK's.)

## 9. Bounced light (`rp.BouncedLight`, `BouncedLightSettings`) [bounce]

Light that hits a surface goes on to the surfaces around it: a red wall tints the floor, a lamp lights the ceiling it does
not shine on, a room is brighter by day because the sun falls through its door.

```csharp
var bounce = rp.BouncedLight;
bounce.Enabled = true;
bounce.Range = 32;             // metres around the camera
bounce.AmbientFromSky = 0.8f;  // the flat ambient light only where the sky is seen
```

Every frame, after the opaque world is drawn (`BounceVolume.cs`):
1. the lit picture is written into a grid of voxels around the camera, each with its color and how full it is;
2. light probes, one per few voxels, send rays through that grid and keep what they meet (a quarter of them per frame);
3. every surface program adds the light of the probes around it (`bdvBounced`), and walls between them do not let it through.

The probes light the picture the next frame starts from, so light bounces more than once.

**What to expect**
- WebGPU only; with `--gl` nothing happens and the picture stays as it was.
- It knows only what the camera has seen in the last `Memory` seconds. Turn round in a new room and its light settles within
  about a second.
- A wall thinner than a voxel (`Range / Resolution`, half a metre by default) lets some light through. Use a smaller `Range`
  or `Resolution = 128` indoors.
- A flat `Env.Ambient` already stands for bounced light, and it bounces too. Lower it, or set `AmbientFromSky`. Keep
  `Shadows.Strength` at 1, or the shadow lets the direct light through as well.

About 1.5 ms of GPU time per frame on an M4 at 2560×1600 and 6 MB. `BDV_BOUNCE=1` / `0` turns it on or off for any game, to
compare. Gate: `tools/check_bounce.cs`; try it: `sketches/bounce_test.cs`.

## Frame-pipeline changes

- `PostEffect.Phase` (`EffectPhase.Post` | `AfterOpaque`): after-opaque effects run inside the world pass; the renderer's
  opaque grab runs for them even when no transparent material samples it (`MeshRenderer.AfterOpaqueAlways`).
- `PostEffect.WantsOpaqueGrab`: DOF (`TransparentsSharp`) and TAA (reactive) read the opaque grab in the post chain. The
  grab after the world pass then copies **depth only** (unless a camera pass reads the scene colour), so the opaque colour
  survives into the post chain.
- The world pass's projection carries TAA's jitter (`MeshRenderer.ProjectionOverride`, restored after the frame).
- `ShaderGlobals.EngineFeatureChanged` (internal): an engine feature every surface program must be rebuilt with.

## What the WYRDMARK port calls (Wyrdmark game project; the sim never touches rendering)

| WYRDMARK (TS) | native |
|---|---|
| `post/pipeline.ts` WyrdPost frame | `rp.Enabled`, `rp.Msaa = 4` (high/ultra) or 0 + `FxaaEffect`, the chain of the first code block |
| `FOGU.uFogColor / uFogSunColor / uFogDensity / uFogHeightA,B / uFogBase` (kernel/env.ts) | `fog.FogColor / FogSunColor / DistanceDensity / HeightDensity / HeightFalloff (= 1/fogHeight) / HeightBase` per frame |
| `LU.uHaze / uHazeCol / uAir / uWisps / uShaftStr` (post/look.ts) | `fog.HazeDensity / HazeColor / AirDensity / NoiseAmount`, `fog.SunIntensity = min(4, I)·0.3/I · shaftStr` |
| `FOGU.uMist / uMistTop` (post/mist.ts) | `fog.MistDensity / MistTop` |
| `mist.clear(i, x, y, z, r)` (Wisplanterns, lamps) | `fog.Volumes.Add(FogVolume.ClearSphere(pos, 1.1 r))` each frame (TS clears 0.72 r → 1.1 r); bubble 0 (the Wisplantern) with `Glow` = mist.glow × (0.06 + 0.04 night) / max(1, exposure), `GlowInner` 0.75 / 1.1, `GlowFalloff` 0.45 / 1.1 (Post/ScreenFx.cs PostMist) [fp-look] |
| `FOGU.uSkyFog`, the sky dome's `wmFogSky` | `fog.SkyFog`, the dome shader calls `bdvVolumetricFogSky(color, dir)` |
| `wmFog()` in fx shaders | nothing: every surface / `Materials.Shader` / particle program fogs; additive custom shaders use `bdvVolumetricTransmittance` |
| `FOGU.uFlash` (lightning) | × (1 + 2.5·flash) on `FogColor` / `HazeColor`, × (1 + 0.35·flash) on the grade's `Exposure` |
| AO (SAO 8/12 taps, `LU.uAOStr`) | `GtaoEffect { Method = AoMethod.Sao, SaoSamples = 12, Radius = 1.15, Strength = LOOKS.ao }` [look2] |
| DOF (`LU.uDofStart/End`, sky CoC, dofNear) | `DepthOfFieldEffect { FarStart, FarEnd, SkyBlur, NearStart = 0.5, NearEnd = 2, Taps = 20/28/36 }` |
| screen-space sun shafts | `SunShaftsEffect` (+ the froxel volume's shafts) |
| bloom (Karis, 6 levels) | `BloomEffect` |
| eye adaptation (log-average, `pow(key/adapted, 0.3)`, 0.8 … 1.42 − 0.36·night², gloom) | `AutoExposureEffect { Key = 0.16, Strength = 0.3, MinExposure = 0.8, MaxExposure = … }` per frame |
| FINAL_FS grade (GU + LU) | `ColorGradingLut` fields per frame (exposure × uPre 1.8 → `Exposure = 1.08` with `AcesFilmic`, `Toe 0.28`, `HuePreserve 0.42`, `Lift/Gamma/Gain`, `ShadowTint/HighlightTint`, `GreenSaturation/GreenShift`, `LookSaturation/LookContrast`, `FogLift`, `Crush`, `Saturation/Contrast/Desaturate`); weather looks as `Layers` |
| feedback overlays (damage, frost, poison, rested, death, underwater wobble) | the game's own `ShaderEffect`s after the grade (Color / Distort stages fuse into the same pass) |
| vignette, grain, FXAA + sharpen | `VignetteEffect` / a `ShaderEffect`, `GrainEffect` (the LUT dithers), `FxaaEffect`, `SharpenEffect` |

Not in this package (gaps, see the end): underwater spectral absorption + caustics (the ocean package E5 owns underwater),
per-object motion vectors (TAA, motion blur of moving creatures). Camera motion blur: `MotionBlurEffect` (§8).

## Measured

2026-11-26, Apple M-series laptop shared with ~10 other agents' builds and games (every number is noisy; medians of
interleaved runs). Test rig `sketches/postfx2_test.cs` (placeholder geometry or `--assets`: WYRDMARK's exported veg).

**Gate** `tools/check_postfx2.cs`: WebGPU 19/19 PASS, OpenGL 4.1 19/19 PASS.

**Frame GPU time, 1600×900, WebGPU, MSAA 4×** (one timer around the whole pipeline frame, `--batch --perf`, 4 rounds,
median; "bare" = scene + a tone curve):

| configuration | frame ms | Δ vs bare |
|---|---|---|
| bare | 5.3 | — |
| + froxel fog (160 m, 8 px tiles, 64 slices, CSM shadows, lights) | 7.5 | +2.2 |
| + GTAO before transparents (world-pass split) | 9.4 | +4.1 |
| + GTAO in the post chain (`BeforeTransparents = false`) | 8.7 | +3.3 |
| + bokeh DOF (36 taps, TransparentsSharp) | 8.1 | +2.8 |
| + bloom + auto-exposure + LUT grade + vignette | 6.6 | +1.3 |
| + sun shafts | 6.1 | +0.8 |
| + TAA (on top of MSAA here; with TAA the game drops MSAA) | 9.5 | +4.1 |
| **full chain** | **12.0** | **+6.7** |
| full chain, GTAO in the post chain | 11.3 | +6.0 |

Isolated GPU timers at 960×540 (gate): fog 0.74–1.36 ms (compute), GTAO 0.94–1.14 ms (compute, occlusion passes only).
OpenGL 4.1, 1280×720: fog 2.3 ms at 8 px tiles, 1.9 ms at 12 px (was 20.9 ms before the inject went 8 slices per draw).

**WYRDMARK in Chrome** (same machine, `wmPost.post.bench`, 1600×900, 6 runs): post chain 9.2 – 15.3 ms (Chrome's own GPU
timer query: 45 – 80 ms for the post passes under the same load). Native full post-2 chain: **≈ 6 – 7 ms** — 1.4 – 2.3×
faster, while doing more (a froxel volume with shadowed sun, point lights and temporal reprojection instead of a
half-resolution ray march, GTAO instead of SAO, a gathered bokeh instead of a 3-pass blur).

**Memory** (native, 1600×900): fog 33 MB (three RGBA16F volumes, 8 px tiles; 12 px: 15 MB), GTAO 7 MB (half-res
RGBA16F × 2 + half-res depth), DOF ≈ 9 MB of transient half-res targets (graph-aliased with other post transients), TAA history
23 MB (two RGBA16F, only with TAA), auto-exposure < 1 KB, LUT 32³ RGBA16F 256 KB. Chrome's post targets for the same
chain: not measured separately.

**Allocation**: the post-2 frame paths allocate nothing (structs, cached bind groups, reused arrays); `check_pipeline`'s
allocation rows still pass with the package in the tree.

### Measuring the GPU on Apple / wgpu ([wyrdmark-bgpu] 2026-11-27)

The bench's `gpu` (`BDV_WEBGPU_GPUTIME`, the union of the frame's timestamped pass intervals) is NOT a wall-clock GPU time
on Metal, and per-effect costs read from it mislead:
- depth-only passes (every shadow cascade, the point-light cube faces, the MSAA depth blit) and draw-less resolve passes
  write no timestamps: their time is a "(gap before …)" row in `gpuPasses`, outside `gpu` — unless a stamped pass whose
  begin came early (Metal stamps the start of a pass's vertex work, which can run ahead of its fragment work's wait)
  happens to span it;
- compute passes' intervals can sit far from where they ran (the froxel dispatch shows at t = 0 of a frame in
  `BDV_GPU_PASSES_DUMP`).
So removing the froxel dispatch takes 4–5.7 ms off `gpu` at hearth_noon but only 0.6–1.9 ms off the uncapped frame
interval, and a 4× smaller froxel grid (`TileSize` 16) or half the slices moves neither beyond the noise (≈ ±0.5 ms; the
dispatch's wall cost looks like a fixed render → compute → render bubble, not its froxel count — a guess, not profiled). For an honest frame cost compare the uncapped bench's
`interval` (GPU-bound when `work` ≪ `interval`) in interleaved A/B rounds; `gpuPasses` (BDV_GPU_PASSES=1) is for finding
WHICH passes move. Diagnostics: `BDV_VOLFOG_FREEZE=1` (the froxel dispatches stop after 120 frames, the programs keep the
last volume), `BDV_VOLFOG_NOAPPLY=1` (dispatched, applied nowhere).

## Gaps (not closed)

- Per-object motion vectors (TAA reprojects by depth + camera only; moving creatures rely on the auto-reactive mask;
  motion blur is camera-only). Needs a velocity target in the world pass — a renderer change outside this package.
- Underwater spectral absorption + caustics: the ocean package (E5) owns the underwater look.
- GL fallback has no engine GPU timer for the GTAO/fog passes in the gate (`GpuTiming` needs the RHI); the fog's own
  `GpuTiming` works on GL.
- Side-by-side framing: the rig is not the game (placeholder ground, a ring of exported trees around a clearing, no
  grass); per-biome boards compare sky, fog, light and grade, not composition. The port's first frames should be
  re-compared with the same Chrome shots (`shots/final2_{gloam,hearth}.jpg`, `shots/polish-sky/survey_biomes.jpg`;
  rig: `--assets --face S --cy 3.2 --pitch -9 --fov 60 --biome <b> --tod <h>`, `tools/postfx2_board.cs --pair`).
  Hearthmeads 17:00 matches in tone (sky, haze, distance fade, greens). Gloamwood 10:10 stays lighter and greyer than
  Chrome even with a closed canopy (`--trees 220`): its LOOKS air density (0.011, 10× the default) scatters the sun in
  every unshadowed metre, and the rig's sparse canopy / bare ground leave far more air lit than the game's forest. The
  fog maths was checked term by term against post/shaders.ts (height + exp² distance, sun 0.07·ρ + air, HG g 0.52 with
  0.08 + 1.7·HG, lit beyond the cascades); re-check on the real Gloamwood terrain before retuning anything.

## [wyrdmark-perf-render] (2026-11-28)
- Froxel fog: with the sun march owning the sun term the inject reads no cascade, so it runs before the frame's shadow passes
  (`FroxelFog.CanRunEarly`; `BDV_VOLFOG_LATE=1` keeps the old order) and overlaps them on the GPU — −0.3–0.45 ms on the board.
- DOF without a near blur skips the near tiles, the dilation and the near layer (`BDV_DOF_TILES=1` restores them).
- SAO runs in its own kernel, without the GTAO horizon search compiled beside it (`BDV_AO_SHARED_KERNEL=1`).

## The sun march with no sun ([wyrdmark-perf-render] round 2)
`VolumetricSunEffect` skips its march when the sun colour is 0 (a dungeon pocket, a dark night): the apply adds sun × integral,
so it returns the pixel unchanged (exact; the debug view keeps marching). Bench toggle / RenderAB `sundark`, counter
`sunMarchSkipped`. Gate: tools/check_perfrender.cs (dungeon route, in-frame proof).

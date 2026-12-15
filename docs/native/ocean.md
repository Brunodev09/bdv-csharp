# Native ocean: FFT cascades, CDLOD to the horizon, foam, wakes, under water, CPU queries

[wyrdmark-ocean] An open ocean for any BdvEngine game: a Tessendorf FFT sea (JONSWAP spectrum, directional spreading,
choppy displacement) in three cascades on the GPU (WebGPU compute), drawn by one instanced CDLOD draw that reaches the
horizon, shaded on the engine's physical model (the sun's specular and cascaded shadows, every light, the IBL probe, fog
and output stay the engine's), with simulated whitecap foam, interactive wakes (iWave: true Kelvin wakes), shore lines and
shallow-water damping, refraction with depth absorption, SSR + sky reflections, an under-water post effect — and a CPU
twin of the same waves in **BdvEngine.Core** (no GPU: the dedicated server has it too) answering height / normal /
velocity queries, thread-safe and lock-free, within millimetres of the surface the GPU draws.

WYRDMARK's ocean (`wyrdmark/src/ocean/*`, 18 Gerstner waves on a radial mesh in three.js) set the quality bar and the
look (turquoise shallows → navy deep, turquoise-green crest light, soft white-grey foam lace, storms with streaks); the
design is a native engine's (HDRP / Crest / Atlas-class): FFT cascades in compute, CDLOD, spectrum-derived far-field
roughness (Bruneton 2010), a CPU FFT for gameplay.

Gate: `dotnet run tools/check_ocean.cs` (both backends). Sketch: `sketches/ocean_test.cs --scene noon|golden|night|storm|
calm|shallows|boat|wake|under|far` (an engine test rig: placeholder geometry). Code: `src/BdvEngine.Core/Ocean/`
(`OceanSpectrum.cs`, `OceanFft.cs`, `OceanWaves.cs`, `OceanShoreMap.cs`, `OceanRegionMap.cs`, `OceanWater.cs` — the
Physics3D water), `src/BdvEngine/Ocean/` (`OceanComponent.cs`, `OceanGpu.cs`, `OceanSurface.cs`, `OceanShader.cs`,
`OceanInteraction.cs`, `OceanUnderwater.cs`, `OceanTextures.cs`); ships: `src/BdvEngine.Core/Physics3D/World.HullShape.cs`
(the hull-shape buoyancy model) + `OpenHull.cs` (its sections).

## Using it

```csharp
var ocean = new OceanComponent(seed: 7);                       // or new OceanComponent(sharedWaves): see "Sim and server"
ocean.Sea.CopyFrom(OceanSeaState.FromSeaState(0.3f, windAngle)); // one number: 0.1 calm … 0.75 storm … 1 sea storm
var node = new SimObject(w.NextId(), "ocean"); node.AddComponent(ocean); w.Scene.AddObject(node);   // node at the origin
var rp = w.Environment.Pipeline; rp.Enabled = true; rp.OpaqueGrab = true;   // refraction, water depth, SSR, under water
rp.Msaa = 4; rp.TransparentAfterResolve = true;   // the sea (and the transparent lane) single-sampled after the resolve: ~40 % cheaper

// per frame (weather): edit the sea state freely — the spectrum follows smoothly (seas build, never pop)
ocean.Sea.Approach(OceanSeaState.FromSeaState(stormy ? 0.8f : 0.2f, windAngle), dt / 20f);
ocean.Rain = rain; ocean.Flash = lightning; ocean.Night = night;
ocean.SkyZenith = skyTop; ocean.SkyHorizon = skyHorizon;        // what it reflects off screen (or bind an IBL probe)

// gameplay (any thread)
float h = ocean.HeightAt(x, z);
ocean.Sample(x, z, out OceanSample s);                          // Height, Normal, Velocity, Displacement, Jacobian
ocean.Wake(bow, heading, speed, beam);                          // every frame for a moving hull
ocean.Splash(p, radius: 0.7f, strength: 1f); ocean.Ripple(p);   // things falling in, swimmers

// regions: one ocean, several waters (per-pixel weights, smooth borders)
ocean.RegionMap = regions;                                       // OceanRegionMap: 4 weights per texel over the world
ocean.Regions[0] = OceanRegionLook.Rotfen; ocean.Regions[1] = OceanRegionLook.Cinderwaste;
ocean.Regions[2] = OceanRegionLook.Frostmark; ocean.Regions[3] = OceanRegionLook.River;

// ships: Physics3D (Jolt) bodies floating on the same waves
physics.Water = new OceanWater(ocean.Waves) { ClockOffset = ocean.Clock - physics.Time };
var hull = OpenHull.FromMesh(karvePositions, new OpenHullOptions { DeckY = 0.5f, MaxHullY = 2.6f, Mass = 1800, Draft = 0.42f });
var ship = physics.CreateBody(RigidBodyDesc.Dynamic(hull.Shape, at, rot, mass: 1800) with { AngularDamping = 0.55f, AllowSleep = false });
physics.SetBuoyancy(ship, hull.ShapeBuoyancy());                 // the hull's real shape in the waves (below)
```

`OceanSeaState` (plain fields, the inspector edits them): `WindSpeed` (m/s at 10 m), `WindDirection` (radians, the way
it blows), `Fetch` (m), `PeakWavelength` / `RmsHeight` (art direction: 0 = physical), `Choppiness` (Tessendorf's λ),
`PeakEnhancement` (JONSWAP γ), `Directionality`, `Swell` (Horvath's long-crested swell), `ShortWaveCutoff`.
`FromSeaState(S)` reproduces WYRDMARK's `SEA.S` scale (rms 0.06 + 2.6·S^1.7 m, peak 7 + 72·S^0.9 m).

`OceanLook` (`ocean.Look`): absorption per channel, turbidity, shallow / deep inscatter colours, crest colour + strength,
foam colour / amount / whitecap weight per cascade / shore foam, refraction strength, caustics, base roughness, detail
normals, `ScreenSpaceReflections`, `UseProbe`, under-water colour and density; `[bocean]` WYRDMARK's `surface.ts` lighting as
options — `RippleNormals` (its painted ripples: two scrolling tiles of 13 m and 4.7 m + a 1.6 m one near the camera, slope
from wind and sea state; rippled water also scatters the SSR, so most of a windy sea skips the ray march), `FoamSceneLit =
false` (its soft foam light: the ambient and half the sun on a white-grey froth — no hard white line on a beach) and
`TwoLobeGlitter` (its broad sheen + tight glints). With both of the last two the surface lights itself: the material defines
`SURFACE_SELF_LIT` and the physical model skips its light loop and its indirect light (the sun's radiance — and, with
`SunShadow`, its shadow — are read in the hook; no torch glints on the water, as in `surface.ts`). `[ocean4]` `SunShadow`
(default on; `surface.ts`: off — one shadow-map lookup less per pixel) and `ObjectGrid` / `ObjectGridOrigin`
(`surface.ts`'s objFac: where the seabed map, read on that grid, is over 2.5 m deeper than the depth the camera sees under
the surface, something stands in the water — a hull, a rock, a wading body — and gets no shore line or surf bands, keeps the
deep-water colour and no waterline; WYRDMARK: its 33 m world-map grid). The water's light is in `surface.ts`'s units (a white Lambertian's radiance:
irradiance / π); `ocean.AmbientScale` says what the scene's ambient is (1 = the physical model's irradiance; π = a scene that
writes three's irradiance / π for Lit / PBR materials, as WYRDMARK's atmos does). `SunGlowColor` / `SunGlowCore`: the sun
disc's glow in the reflected sky (`surface.ts`: the broad lobe only). `ocean.SeaLevel`, `ocean.Shore`,
`ocean.Camera` (null = the world's), `ocean.Clock` / `AutoClock` (the wave clock; set it from the host in multiplayer),
`FinestSpacing` / `RangeScale` (mesh density = quality), `TimeGpu` + `ocean.Stats` (patches, triangles, CPU ms of the
update and the CDLOD selection, the CPU evaluation's ms, the compute pass's GPU ms).

### Shores: `OceanShoreMap`

A world-aligned grid of water depth (+ an openness 0..1: sheltered bays, rivers, ponds = still). Each cascade fades by
its own depth (`CascadeDepth` 14 / 3.5 / 0.7 m): the long swell dies on the shelf while short chop still laps the beach.
The CPU and the vertex shader read the same floats with the same bilinear arithmetic (texel fetches, never filtering),
so buoyancy matches on the shore too. `shore.Bake((x, z) => terrain.HeightAt(x, z), seaLevel)` fills it on the job
workers; bump `Version` after edits. Shore foam lines and the soft waterline come from the scene depth (any terrain).

Culling: a patch whose ground stands above the sea (beyond the waves' reach + 0.75 m) everywhere under it is not drawn —
the shore map answers where it reaches, `ocean.LandMap` (any `OceanShoreMap`, coarse is fine: culling only) beyond it; both
through a max-depth pyramid (`OceanDryTest`, ≤ 3×3 blocks per square, rebuilt on `Version`). With no patch on screen the
frame does no ocean GPU work at all (no FFT pass, no wakes, no draw; `Stats.GpuSkipped`, `Stats.DryCulled`). The CPU waves
still run (buoyancy). WYRDMARK: its 4 km shore map + a 128 m land map of the whole disc (each cell the deepest water of 3×3
samples, baked off the load path).

`[ocean4]` Occlusion (`ocean.Occlusion`, on): water hidden behind hills is not drawn either. `OceanHorizon` builds the
land's horizon around the camera from the same maps (720 azimuth bins × 3 rays, the steepest ground tangent at growing
distances; ground = sea level − the deepest water around each sample, so the horizon is never higher than the land) and a
patch is dropped when, from every azimuth it spans, the land in front of it rises above the highest point any of its water
can reach. Rebuilt on the job workers when the camera moves more than a metre (WYRDMARK board: 0.3–0.6 ms). Patch boxes are
also tested against the camera's far plane and, when big, as their quarters (a plane-by-plane box test let the far roots of
the CDLOD ring through). On WYRDMARK's board this leaves 0 patches at hearth / dusk / peaks (was 79–92: rivers in the next
valleys, the ring's far roots) — no FFT pass, no draw — and halves the coast's (238 → 119). With no patch left nothing is
uploaded either. (The patch buffer stays a whole-buffer upload: a sub-range write on WebGPU into a buffer the open encoder
already used flushes that encoder, where a whole write orphans it — the partial upload cost a submit and 48 B a frame.)
`Stats.Hidden`, `Stats.HorizonMs`.

### Region looks: `OceanRegionMap` + `OceanRegionLook`

WYRDMARK's waters differ by region — Rotfen's black-brown standing murk with scum and duckweed, the Cinderwaste's
ash-dark boiling sea glowing from below, Frostmark's cold clear water with slush, clear green river water. One ocean draws
them all: `OceanRegionMap` (Core, like the shore map: a world-aligned grid, here of four weights per texel, `Bake(fn)` on
the job workers, `Version` after edits) is filtered per vertex (RGBA8, bilinear: borders as soft as the grid is coarse —
WYRDMARK's map is 640² over the disc, ~33 m texels), and `ocean.Regions[0..3]` are the looks its weights blend in, in order,
over the open-sea `OceanLook`. A look (`OceanRegionLook`, plain fields, the inspector edits them live): absorption +
turbidity, shallow / deep inscatter, crest light colour + strength, reflectivity + reflection tint, multipliers of caustics /
shore foam / the milky veil / the sun's glitter, foam tint, `Calm` (the fine ripple normals fade: standing water), `Glow`
(light from below, strongest in troughs) + `Boil` (bubble rings), `Scum` (a floating film, lit by the engine like the foam)
and `Ice` (slush). Presets: `Rotfen`, `Cinderwaste`, `Frostmark`, `River`, `Lake` (values from WYRDMARK's
`ocean/surface.ts`). The waves themselves are not a look: still water (fens, rivers, ponds) belongs in the shore map's
`Openness`, which the CPU queries and the GPU share (WYRDMARK: amplitude × (1 − 0.9·murk)(1 − 0.85·river)). Cost: one
filtered fetch per vertex and a short loop of uniform blends per pixel, skipped without a map. WYRDMARK's world view bakes
both maps from its worldgen exactly as its `ocean/map.ts` does (`Kernel/Gfx/WmOcean.cs`: openness = a 270 m box blur of the
water mask, ^1.5; calm in fens and rivers; dying at the world rim; the fen / river / Frostmark / Cinderwaste weights). Ice floes, steam and lava are game
objects / effects, not the water's look.

## How it works

### Spectrum and cascades (`OceanSpectrum`, Core)

Three periodic tiles of 487, 113 and 27 m (non-integer ratios: their repeats never line up), 256² modes each on the
GPU. Each cascade owns a band of wavenumbers; every band edge lies half-way between lattice radii (5.5 Δk of the finer
grid), so float (GPU) and double (CPU) comparisons always select the same modes — a mode sitting exactly on an edge was
the last 1 cm of CPU/GPU disagreement. JONSWAP S(ω) with Mitsuyasu cos-2s spreading (+ Horvath's swell term),
normalised to `RmsHeight` when set. The direction-independent part is a 2048-entry table over log k that BOTH sides
interpolate. Random numbers: a counter-based hash (SplitMix64) → Box-Muller, identical on every platform. Angular
frequencies are quantised to multiples of 2π / 1024 s (the sea repeats every 17 min) so GPU phases stay small floats;
the per-mode frequency index is computed once on the CPU and uploaded with the random numbers.

### GPU (`OceanGpu`, WebGPU compute)

One compute pass per frame: a row kernel evaluates every mode's spectrum at this time straight into workgroup memory
(4 complex fields packed in 2 vec4s: Dy + iDx, Dz + i∂Dx/∂z, ∂h/∂x + i∂h/∂z, ∂Dx/∂x + i∂Dz/∂z) and inverse-transforms its
row (Stockham radix-2, 8 stages, 16 KB of workgroup memory); a column kernel transforms the columns and assembles the
displacement (Rgba16f: Dx, Dy, Dz, foam) and slopes (Rgba16f) of each cascade into 2D-array textures, computes the
Jacobian and updates the persistent whitecap foam (injected where the surface folds, decaying over seconds); eight
downsample dispatches build the mip chains. The finest cascade's waves shorter than what the CPU carries (≈ 0.86 m)
shape the normals only, never the mesh (which can't draw them anyway), so the drawn surface and the queries share
every displacing mode. **GL** (no compute): the CPU field (128² per cascade) with finite-difference slopes and the same
foam rule is uploaded each frame; no wakes.

### Surface (`OceanSurface`, `OceanShader`)

CDLOD (Strugar 2009): a quadtree over 3×3 roots of 65 km around the camera, each selected node drawn as up to four
quadrant instances of one 16×16 grid — ONE instanced draw for the whole sea (150–400 patches). Vertices sit at fixed
world positions (no swimming); odd vertices morph onto their even neighbours towards the end of each level's range, so
levels meet without cracks or pops. Frustum culling per node with the waves' vertical reach. The vertex shader samples
the two long cascades with an exact 16-tap Catmull-Rom (the CPU's filter: bilinear under-shoots band-edge waves by a few
percent), the short one with mips by vertex spacing, adds the wake field, and damps each cascade by the shore map.

Shading is a `SurfaceHook` on a physical material (IOR 1.333): **Fragment** — the wave normal from the summed slopes
(+ wakes, capillary detail, rain rings), roughness from the slope variance of the waves the pixel footprint averages away
(per-octave variances integrated from the spectrum: the far field turns into the right glitter, seamlessly to the
horizon), the scene depth behind the surface (water depth, path length), foam coverage (whitecaps, the folding of the
summed field, wakes, wind streaks, shore lines and surf bands) as WYRDMARK's soft layered lace — the foam is the diffuse
albedo, so the engine lights it like any surface (sun, shadows, torches). **Final** — refraction of the opaque grab
(offset by the waves, never something in front of the surface) with per-channel absorption and inscatter, caustics on a
shallow sunlit bottom, crest light, reflections: SSR on near, calm-ish water → the reflected direction's vanishing point
on screen (the sky with its clouds, far land) → the IBL probe (`Look.UseProbe`) or the sky colours; the milky veil under
thin foam, the soft wandering waterline; the engine's specular (sun glitter with its shadow) on top. From below: Snell's
window and total internal reflection. Drawn first in the transparent lane, writing depth.

### Wakes (`OceanInteraction`, WebGPU)

iWave (Tessendorf 2004) on 512² texels over 192 m around the camera: the vertical-derivative operator √(−∇²) as a 13×13
convolution from workgroup-memory tiles, so the field disperses like deep water and a moving hull leaves a real Kelvin
wake; a foam layer injected by the sources, slowly diffusing, fading over seconds; absorbing borders; recentred in whole
texels. 60 Hz steps (≤ 2 per frame) + an output kernel writing (h, ∂h/∂x, ∂h/∂z, foam). Visual only (centimetres): the
CPU queries don't include it.

### Under water (`OceanUnderwater`)

A `Color`-stage post effect with depth, fused into the grade / tonemap pass (no pass of its own; weight 0 above water):
absorption and in-scattering along each view ray, forward scattering towards the sun, caustics on what lies under the
surface, a waterline across the lens when the camera is half in. `OceanComponent` puts it first in the post chain
(`AutoUnderwaterEffect`).

## Sim and server: the CPU queries (`OceanWaves`, Core)

```csharp
var waves = new OceanWaves(seed: 7);          // in Wyrdmark.Sim / the dedicated server (no GPU)
waves.Sea.CopyFrom(seaState);
waves.Update(simTime);                        // once per tick: asynchronous (its own thread), returns at once
waves.Sample(x, z, out var s);                // any thread, lock-free: Height, Normal, Velocity, Displacement, Jacobian
waves.SampleMany(points, results);            // one snapshot for a whole hull
var ocean = new OceanComponent(waves);        // the client draws the same waves
```

**Why a CPU FFT, not GPU readback**: the server has no GPU; readbacks are 2–3 frames late; queries must work on any
thread at any time. The CPU evaluates the same modes (every wave longer than ~0.86 m; the omitted ripple is mm) by FFT
at 128² per cascade on a background thread (~1 ms of one core per update, allocation-free), with the particle velocities;
queries interpolate (Catmull-Rom), invert the choppy displacement with Newton steps, and extrapolate the snapshot with
its velocities to the query time (error ½·a·Δt²: ~1 mm at the default 30 Hz cadence, `MinInterval`). Snapshots are
reference-counted: a writer never touches one being read.

**Ships** (`OceanWater` + Physics3D's hull-shape buoyancy): see "Ships on the waves" below. **Probe buoyancy**
(`OceanBuoyancy.Compute`, Core — for a non-Jolt backend): Archimedes per hull point (along the surface normal or straight up) + damping
and drag relative to the moving water (`OceanSample.Velocity`) + an optional keel term, returned as a force and a torque
about the centre of mass for any physics backend; one snapshot for all points, allocation-free with a reused `Scratch`.
WYRDMARK's `ocean.buoyancy(body, points, {volume, damping, drag, lateral, depth})` maps 1:1 onto `BuoyancySettings`
(the sketch floats the exported karve with `src/sailing` parameters: mass 1800 kg, design draft 0.42 m, full depth 0.85 m,
12 bilge + 3 keel points from the hull lines, volume = mass / (1000 · submersion at the design draft), damping 2.4,
drag 0.06, keel 1.6). `AddedMass` (0 = WYRDMARK's model): the water carried along shares the heave and roll / pitch
(scales the NET vertical force; the caller still applies gravity). (WYRDMARK's model; on this FFT sea it capsizes a karve in the S 0.85 storm — use the hull-shape model below.)

## Ships on the waves (Physics3D)

`OceanWater` (Core) is the ocean as a Physics3D `IWaterSurface`: height, normal, orbital velocity, the water's vertical
acceleration (`OceanSample.VerticalAcceleration` — one more FFT per cascade on the waves' thread: ∂²h̃/∂t² = −ω²h̃ per
mode) and how aerated it is (breaking-crest foam from the Jacobian); `SampleMany` answers a physics step's points from one
snapshot. Set `ClockOffset` when the wave clock and the physics clock differ.

`OpenHull.ShapeBuoyancy()` (docs/native/physics3d.md) floats a hull by its real shape: strip theory over 16 measured
cross-sections — Froude–Krylov lift on each section's submerged area under the local water line (never steeper than the
Stokes limit; the water's acceleration never beyond g/2) and the same pressure's horizontal push down the wave's face
(across the hull from the section's water line, along it from the surface normal at half weight), added mass and
radiation damping integrated implicitly, cross-flow drag on the bottoms, bilge / keel roll damping, aerated crests
lifting less. WYRDMARK's design mass (1.8 t) floats the exported karve at its 0.42 m draft through
the sections' `VolumeScale` (its mesh displaces 6.8 t there — `hull.DisplacedMass`; the motion is the same either way: mass
and water scale together); `RigidBodyDesc.Inertia` takes ship.ts's tuned inertia (box × 1.5, roll × 1.6 more). A standing
crew rides the deck (`CharacterDesc.StickToPlatforms`).

Measured (`tools/check_ocean.cs` "seakeep": the exported karve, 60 s per run after 10 s, sailing ship.ts's way — drag and keel
relative to the water's flow, full sail, the course held — headings 0° / 45° / 90° off the waves; the storms over two
stretches of the sea; deterministic Jolt):

| sea | hull-shape model: in the water · longest out · max tilt | ship.ts's probe model on the same sea |
|---|---|---|
| S 0.2 calm | 100 % · 0 s · 9–11° | 100 % · 0 s · 11–23° |
| S 0.5 moderate | 100 % · 0 s · 22–39° | 97–100 % · ≤ 0.35 s · 30–57° |
| S 0.85 storm (Hs ≈ 8 m), following / quartering | 99.8–100 % · ≤ 0.15 s · 34–47° | 75–90 % · 1–2.6 s · 65–179° (capsizes) |
| S 0.85 storm, beam on | 99.9–100 % · ≤ 0.05 s · 36–37° | 68–73 % · 1.8–2 s · capsizes |
| S 1.05 sea storm (Hs ≈ 11.7 m) | 97.6–100 % · ≤ 1.2 s · 42–81°, never capsized | 63–79 % · 1.4–3.1 s · capsizes in every run |

Over six stretches of the S 0.85 storm × three headings (`OCEAN_SK_VARIANTS=… OCEAN_SK_T0=30,330,630,930,1230,1530`) the
karve stays in 17 of 18 runs (beam on: 99.3–100 %, ≤ 0.27 s; the miss: a following sea, 99.0 % with one 0.45 s hop), max
tilt ≤ 47°, no crew lost. At the earlier damping (heave ζ 0.15, roll 0.2) it was 12 of 18 with the horizontal push and 8 of
12 (four stretches) without it, knock-downs to 61°; beam on, the gate's two stretches read 95.9–97.6 % without it. A standing crew of four stays aboard through every storm run up to
S 0.85 (the S 1.05 sea storm can still slide one off an end: reported, not gated).

Calm and moderate seas: the hull-shape karve rolls 2.5–10.5° rms, pitches 2–9°, sails 3.5–5.9 m/s — the speeds of the
probe model (checked: within 20 %), about half its roll (the probe model is a stiff, underdamped spring on its probes:
4–20° rms on this sea; that feel is the sailing port's call).

## Measured

`[ocean4]` **In-process A/B** (`BDV_OCEAN_AB=<feature>`: the ocean flips the feature every 30 frames and prints the frame
interval and GPU frame time of each state — load, drift and GPU clocks cancel out; features `ocean`, `fft`, `flat`, `nofinal`,
`ssr`, `cull`, `occ`, `spacing`, `range` and the shading strips `s:refr`, `s:shadow`, `s:vp`, `s:line`, `s:ripple`, `s:shore`,
`s:lace`). WYRDMARK's coast board (1600×900, WebGPU, the river-mouth shallows ~45 % of the frame): the whole ocean cost
3.8 ms of frame interval on main, 2.9 ms now — its shading ~2.4 (screen-space reflections 0.74, painted ripples 0.4, shore
foam 0.2–0.4, the reflected direction's vanishing point 0.3, refraction ≤ 0.5), the FFT pass 0.5–0.8. Separate processes
minutes apart swing ±0.7 ms even interleaved, so feature costs come from this A/B, the frame totals from interleaved runs:
coast, 4 ABBA pairs of 300-frame benches, main → now: frame interval 22.3 → 21.1 ms, GPU 21.0 → 19.9 ms (every run of now
below every run of main); hearth / dusk / peaks draw no sea any more (peaks GPU 20.6 → 14.6–16.5).

Apple M4, macOS, wgpu-native 29 on Metal / Apple's OpenGL 4.1; the machine shared with 6–15 other agents' builds and
games (timings: best-of / ranges; the gate prints them every run).

**The drawn surface vs the CPU queries** (`check_ocean`, last run; 3000 rest points + 600 world points in the open sea, the
GPU's displacement textures read back and sampled exactly as the vertex shader does; "on the surface" = the CPU's answer
for (x, z), a rest point and a height, checked against the drawn field):

| sea state (open-sea rms) | WebGPU rest-point rms / max | WebGPU CPU answer on the drawn surface: height rms / max | GL (CPU field uploaded) |
|---|---|---|---|
| 0.2 calm (0.23 m) | 0.22 / 0.78 cm | 0.22 / 0.67 cm | 0.10 / 0.35 cm |
| 0.5 moderate (0.85 m) | 0.45 / 1.78 cm | 0.45 / 1.63 cm | 0.22 / 0.78 cm |
| 0.85 storm (2.0 m) | 0.77 / 3.1 cm | 0.77 / 2.8 cm | — |
| 1.0 sea storm (2.6 m) | 0.91 / 3.8 cm | 0.92 / 3.2 cm | — |

The CPU FFT equals a direct sum over its modes (0.75 cm rms incl. the Catmull-Rom between grid points, moderate sea);
velocities equal the field's time derivative to 2.6 mm/s; every sea-storm height query lands on the surface (0 of 4000
off by > 1 cm, worst 0.65 cm: Newton with backtracking, continuation and multi-start under folding crests); heights are
bit-identical across instances with the same seed. Getting there: band edges half-way between lattice radii (a mode on an
edge was 1 cm of the error), the finest cascade's sub-0.86 m waves moved to the normals only, Catmull-Rom in the vertex
shader for the two long cascades.

**CPU cost**: one evaluation of the three cascades (4 complex FFTs each now — the vertical acceleration is the fourth) on
the waves' own thread, which runs at user-interactive QoS (`ThreadQos`: macOS ranks threads by QoS, not `Thread.Priority`
— at the default class a busy machine parks it on efficiency cores; main's gate once read 7.4 ms there). Timed by that
thread's CPU clock (`OceanWaves.LastEvalCpuMs`, `ThreadCpu.Ms()`) and by the wall clock, under load: CPU min / p50 /
p90 1.59 / 1.61 / 1.86 ms, wall the same, at load average 12.7; 2.23 / 2.99 / 3.13 ms CPU and 2.23 / 3.02 / 4.17 ms wall at
load average 10.7 with other agents' games on the GPU (FFTs 1.0–1.8 ms). At 30 Hz that is 5–9 % of one performance core,
0 B allocated; the main thread only posts the request. `HeightAt` 0.27–0.59 µs, a full `Sample` (height + normal + velocity +
acceleration + displacement + Jacobian, Newton-inverted over 3 cascades × 16 SIMD taps) 0.30–0.63 µs depending on the load —
WYRDMARK's 18-Gerstner `heightAt` in Chrome: 0.45–0.58 µs, height + flow 1.0 µs. Queries are lock-free and thread-safe:
6 threads × 1.8 M queries against 300 asynchronous updates, 0 torn reads.

**GPU** (1600×900, 4× MSAA, noon, the ocean covering ~60 % of the frame, `TransparentAfterResolve` on; the GPU shared with
other agents' games and gates — contention moves every number by 2×, so the gate measures in separate processes and
normalises by the same process's opaque island, and A/B-toggles only uniform features in-process):

| | WebGPU | GL | WYRDMARK in Chrome (same hour) |
|---|---|---|---|
| frame GPU with − without the ocean (separate processes) | +5.3 ms at load 10, +9.2 ms at load 43 (was +7.2 at load 10 before this round) | +5.8 ms at load 10 (was +9.8) | its surface draw alone: 10.9–17.6 ms at load 10, 20.1–26.1 ms at load ~40 |
| the ocean's draw (GPU timers around its lane), after the resolve vs in the MSAA pass, × the same process's island lane | 3.8–4.7× vs 5.4–7.6× (9.6 vs 10.8 ms; 10.8 vs 17.8 ms at load 43) | 4.2–5.6× vs 7.0–8.7× (6.5–6.9 vs 9.2–9.8 ms) | — |
| FFT compute / wakes | 0.9–1.8 / 0.1–0.6 ms | CPU field upload 0.6–0.8 ms main thread | — |
| SSR / wakes / vertex Catmull-Rom / shadows on the water (in-process A/B) | 0.35–1.0 / 0.33–0.88 / 0.1–0.4 / 0.27 ms (the fast filter saves 0.18–0.52 ms against PCSS) | SSR 0.24–0.70 ms | — |

What was wrong (measured per lane / per draw in separate processes, the grab and the MSAA split ruled out): the opaque grab
costs ~1 ms, not 10; the ocean's own draw was the cost, on **both** backends (GL's earlier "1.8–2.5 ms" came from an
in-process A/B that toggled the ocean, which also skips the grab and re-plans the frame — on WebGPU the same toggle reads 55 ms
B-frames). Fixed, each generally: the scene-depth helper (`bdvSceneDepth`, every material reading `SceneTextures.Depth`) read
with implicit derivatives inside the SSR march (the SSR's share fell from ~2× to ~0.9× the island's lane in separate
processes; 0.35 ms in an in-process A/B after the fix); every ocean
texture read in a per-pixel branch now passes explicit gradients; the vertex Catmull-Rom reads texel centres through the
sampler (no image-load bounds checks on WebGPU); the water receives the sun's shadows through one bilinear PCF tap
(`Material.FastShadowFilter`, new: PCSS was 20 gathers a pixel for a penumbra the waves hide); and the frame pipeline's new
`TransparentAfterResolve` draws the transparent lane single-sampled after the MSAA resolve (the opaque grab becomes two
copies instead of a store + reload of the 4× MSAA pass; the ocean shades and blends once per pixel). A back-facing crest seen
from above (horizon silhouettes) no longer shades as "from below" (dark specks).

**Main thread**: WebGPU 0.04–0.1 ms per frame (CDLOD selection 0.01–0.03 ms, 257 patches, 132k triangles; the CPU waves post
a request and return; 0.09 ms of its thread's CPU clock in the last gate, 0 waits for the wave thread); Chrome's ocean update
0.03–0.04 ms plus its 18-wave queries. **GL** (the no-compute fallback): the main thread's ocean update is 1.0–1.4 ms of its
CPU clock under load (field upload 0.6–2.2 ms wall + 0.1–0.4 ms of mips; was 10–16 ms: Apple's GL made the client-memory
upload wait for frames still sampling the array). Layer updates now go through a pixel-unpack buffer
(`Texture.UpdateLayer` / `UpdateLayerHalf(..., streamed: true)`, engine API), as half floats (the arrays' own format: no
driver conversion), with the three cascades' fields prepared in parallel on the job workers.
**Allocations**: the ocean update allocates 0 B on both backends (the 120 B a frame was the WebGPU frame's command-encoder
wrapper, charged to the first recorder — the RHI now reuses encoder wrappers, every game's frame allocates less).

## Gaps (known, not closed)

- **GL main thread**: the fallback's per-frame field upload keeps its update at 1.0–1.4 ms of main-thread CPU (gate bar
  1 ms; the WebGPU default is 0.09 ms). Next: upload at the CPU snapshot rate (30 Hz) with the velocity extrapolation in
  the vertex shader instead of every frame.
- **GPU**: the ocean still adds ~5–6 ms of GPU at 1600×900 on both backends under the shared machine's load (Chrome's
  WYRDMARK surface timer reads 10.9–17.6 ms at the same hour, so the engine draws it for less, but not yet for "a fraction").
  Next levers: half-resolution SSR, a cheaper far-field branch (beyond ~300 m only reflection + inscatter), fewer CDLOD
  triangles at grazing angles. WebGPU vs GL is measured against each process's own opaque lane (contention moves both).
- **Storm flights**: a 60 s run is a handful of breaking crests, so single runs swing (the gate's two stretches pass; over
  six stretches × three headings at S 0.85 the karve stays in 17 of 18 runs — the one miss a following sea, 99.0 % with a
  0.45 s hop off a crest it was surfing). Not modelled yet: slamming on re-entry, water shipped over the gunwale.
- **Feel**: in calm and moderate seas the hull-shape karve rolls about half as much as the probe model on this sea (the
  probe model is stiffer than the real hull and rings); speed and pitch match. ship.ts on its own Gerstner sea was not
  measured (no C# twin of that sea).
- **Region looks**: Chrome references exist for Rotfen, the Cinderwaste and Frostmark (WYRDMARK's viewer has no river or
  lake water scene: those presets follow its `surface.ts` constants); Frostmark's floes, Cinderwaste steam and lava are game
  objects / effects, not the water's look; the under-water fog does not take the region's colour yet.
- **Caustics** are a procedural tileable pattern, not derived from the simulated normals; **SSR** is a geometric march (`[ocean4]` 7 steps × 2.4 + 3 bisections, as far as surface.ts's 10 × 1.9; no
  Hi-Z); the **wake field** is visual only (not in the CPU queries: centimetres).

## [wyrdmark-perf-render] Water shader variants (2026-11-28)
The surface shader's uniform-gated blocks (`#if OC_*`: the view from below, the roughness variance loop / the glitter,
whitecaps, wind streaks, rain rings, capillary detail, the region looks' boil / scum / ice) are left out of a variant when this
frame's uniforms skip them; the switch waits for the variant's programs (`Material.PrepareSurfaceHook`, made on a worker) and a
frame that needs a left-out block draws the full shader at once. `BDV_OCEAN_VARIANTS=0` (or `log`), bench toggle `oceanfull`,
in-frame proof `BDV_AB=oceanfull`. Coast board −0.15 ms.

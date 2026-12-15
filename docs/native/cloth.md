# Cloth and wind: XPBD capes, sails, banners and clothing; the engine wind field

`[wyrdmark-cloth]` A general cloth for any BdvEngine game — capes and cloaks on skinned characters, sails filled by the
apparent wind, banners and tapestries, loose clothing panels — and the wind it (and everything else) blows in.

| | |
|---|---|
| Solver, assets, wind (no GPU: servers link it) | `src/BdvEngine.Core/Cloth/ClothAsset.cs`, `ClothSim.cs`, `src/BdvEngine.Core/Wind/WindField.cs` |
| Scene binding, scheduling, GPU batch, shaders | `src/BdvEngine/Cloth/ClothComponent.cs`, `ClothSystem.cs`, `ClothGpu.cs`, `WindShader.cs` |
| Gate | `dotnet run -c Release tools/check_cloth.cs` (`-- --cpu-only` for the in-process half: seconds) |
| Sketch | `sketches/cloth_test.cs --scene all \| capes \| run \| clip \| sail \| banners \| rig` (WYRDMARK's exported hero + clips, capes + mantles, robe tabards, karve, banners; `all` = every case in one world, `--views capes_back;sail;…` saves one shot per group, `--parity` GPU vs CPU, `--windcheck` GPU wind vs CPU) |

WYRDMARK's TS cloth set WHAT and HOW GOOD (`wyrdmark/src/armor/cloth.ts` capes: world-space Verlet, 3 iterations at
60 Hz, capsules on the bones, a global wind with per-particle pressure and a procedural flutter, far capes frozen;
`src/sailing/models.ts` sails: a procedural belly; `src/building/furniture.ts` banners: procedural waves). The native
design is a modern engine's (Unreal Chaos Cloth / NvCloth class): XPBD with small steps, kinematic pins interpolated
across substeps, long-range attachments, aerodynamics in the relative wind, a shared wind field, the job workers, a
GPU batch, distance LOD and sleeping.

## Using it

```csharp
// shared per garment (any thread): a grid, any mesh, or a prebuilt constraint list (WYRDMARK's exported cloth.data)
var asset = ClothAsset.Grid("cape", 7, 10, (u, v) => layout(u, v));                      // top row pinned to anchor slot 0
var asset2 = ClothAsset.FromMesh("sail", sailPositions, sailTris, (v, p) => v < 13 ? (byte)1 : (byte)0);
var asset3 = ClothAsset.FromConstraints("cape_wolf", rest, pinned, cons, kind, len, tris, lra, cols: 7, rows: 10);

// per wearer
var cape = new ClothComponent(asset, material, new ClothParams { Weight = 1.1f }, template: exportedCapeMesh);
cape.Anchors[0] = anim.Joint("chest");                       // slot 0 follows the chest (more slots: a sail's yard + hull)
cape.BindRest(heroRoot);                                     // rest pose → anchor space: the skin's inverse bind matrix
cape.AddCapsuleRest(anim.Joint("spine")!, heroRoot, new(0, 1.04f, 0), new(0, 1.24f, 0), 0.145f);   // body proxies (rest space)
cape.AddPhysicsColliders(heroRoot);                          // …or every Sphere/Capsule/BoxCollider3D under the rig
cape.AddGround(anim.Joint("root")!, 0.03f);                  // the floor under the wearer
var node = new SimObject(w.NextId(), "cape"); node.AddComponent(cape); heroRoot.AddChild(node);
// that's all: ClothSystem steps it every frame (after the animators, before rendering)

var pull = sail.Stats.AeroForce;                             // N, world: what the sail pulls its ship with
WindField.Default.Strength = 0.55f;                          // the wind everything feels (see "Wind")
```

`ClothParams` (plain fields): `AreaDensity` (kg/m²) and `Weight`; `StretchCompliance` / `ShearCompliance` /
`BendCompliance` (XPBD, m/N — 0 = rigid); `Damping` (1/s); `Drag` (quadratic normal pressure), `LinearDrag`,
`TangentialDrag`, `Lift` (sails), `Flutter` (WYRDMARK's travelling ripples; 0 = physics only), `WindScale`;
`Thickness`, `Friction`, `CollisionPasses`, `IgnoreRestOverlaps` / `RestOverlapReach`, `SelfCollision` /
`SelfDistance`; `SubstepHz` (240), `MaxSubsteps`, `Iterations`, `Tethers`, `MaxSpeed`, `InertiaScale` (1 = world space,
0 = carried with the anchor), `TeleportDistance`, `Deterministic`, `AllowSleep` / `SleepSpeed`.

`ClothComponent`: `Anchors[]` (nodes / joints), `AnchorToVertex(slot, skinnedMesh, vertex)` (attachment vertices: pins
follow a skinned vertex, oriented by its main joint), `Colliders` (bound to nodes: capsule / tapered capsule / sphere / box / ground plane),
`WorldColliders` (a deck, a wall), `FitScale` / `FitRadiusScale` (fit a garment authored on one body to another),
`NearDistance` / `MidDistance` / `FarDistance` (LOD), `CoarseLod` (half-resolution grid from `MidDistance`),
`FreezeOffscreen`, `Simulate`, `Device` (Auto / Cpu / Gpu), `NeedsStats` (keeps an Auto cloth on the CPU),
`ResetSim()`, `Stats` (substeps, aero force, airspeed, penetration, max speed, ms, teleported, slept), `Lod`, `Mesh` /
`MeshComponent` (the dynamic render mesh on the same node). The render mesh is the asset's, or a TEMPLATE (an exported
garment: its uv, vertex colours and custom attributes are kept, its positions and normals rewritten each frame).

`ClothSystem`: `AutoStep` (default on: every loaded cloth steps at `EngineFrame.End` by the game clock's advance —
paused game, still cloth), `Step(dt)` (call it yourself with AutoStep off), `StepWind`, `Camera` (LOD / off-screen),
`Parallel`, `UseGpu`, `Stats` (cloths on CPU / GPU / frozen / asleep, particles, main-thread ms, summed solve ms, GPU ms,
main-thread bytes allocated).

## How it works

### Solver (`ClothSim`, BdvEngine.Core)

Per frame: the origin follows the first anchor (positions are kept relative to it: a cape 5 km out simulates at
sub-millimetre precision); `InertiaScale` decides how much of the anchor's motion the cloth feels (1 = world space —
running streams a cape back, a ship's motion is apparent wind); an anchor jump beyond `TeleportDistance` carries the
cloth along rigidly. Wind is sampled per particle once per frame (one sample when the cloth is small against the eddies)
and modulated by WYRDMARK's flutter (travelling ripples along the rest path from the pins and across the centre line).

Then ⌈dt · `SubstepHz`⌉ substeps (Macklin et al. 2019, *Small Steps in Physics Simulation*: one constraint iteration per
substep — stiffness independent of the frame rate, stable from 30 to 240 Hz):

1. **Aerodynamics** per triangle in the relative wind (wind − cloth velocity − the frame's carried velocity): pressure
   along the normal `(½ρ·Drag·|v| + LinearDrag)·(v·n)·A`, drag along the flow, lift `cos·sin` across it; a third to each
   corner, divided by the particle's mass (rest area × `AreaDensity` × `Weight`).
2. **Predict**: gravity + aerodynamics, damping `exp(−Damping·h)`, a speed clamp; pinned particles move to their target,
   interpolated between the anchor's previous and current pose (fast limbs never tunnel).
3. **Distance constraints** (XPBD, per-kind compliance), CPU in a top-down order (from the pinned edge outwards: one sweep
   carries the pin's correction down the whole cloth like a chain solver), GPU in coloured batches.
4. **Long-range attachments** (Kim 2012): no particle further from its pin than its rest path × 1.04 (no rubber).
5. **Self-collision** (optional, last substep): a hashed grid, rest neighbours skipped.
6. **Colliders** — sphere, tapered capsule, box, plane — interpolated across the substeps, with friction against the
   surface's own motion; deep inside (a limb swept over a particle) leaves on the side it came from; extra passes over
   the particles a collider moved (overlapping proxies: torso, hips, thighs). Particles that overlap a proxy in the rest
   pose ignore it (`IgnoreRestOverlaps`: a garment authored into a proxy, WYRDMARK's cape corners in the shoulders).
7. Velocities from the positions.

Then: NaN guard (back to rest; never seen), stats, sleeping (calm air, still anchors, every particle slower than
`SleepSpeed` for half a second). Allocation-free; deterministic (same inputs → bit-identical; on the job workers =
serial; `Deterministic` adds fixed substeps with an accumulator so an irregular frame pacing replays identically).

### Scheduling (`ClothSystem`) and LOD

At `EngineFrame.End` (after the game's update, the scene's animators and the camera; before rendering): the wind steps;
for every cloth, on the main thread, the anchor and collider poses are taken FRESH from the local transforms up the
parent chain (memoised per frame: the animator's pose of this frame whatever order the scene walked in), and the LOD is
chosen — hidden subtree, beyond `FarDistance` or outside the view (`FreezeOffscreen`): frozen (carried rigidly by its
anchor, resumed from that pose without a jolt); beyond `MidDistance`: stepped every other frame with a double dt (carried
rigidly in between); beyond `NearDistance`: half the substeps. The solves and vertex writes run on the job workers
(`Jobs.For`, one chunk per cloth), the uploads on the main thread (`Mesh.UpdateVertexData`).

### GPU (`ClothGpu`, WebGPU compute)

Cloths with ≤ 256 particles go to the GPU when compute exists and they ask for it (`Device = Gpu`) or are many (Auto, from
`ClothGpu.MinCloths` loaded cloths and the game does not read their stats: `NeedsStats`). All GPU cloths of one vertex
layout share ONE vertex pool and ONE dispatch per frame; each material draws an index view of the pool (one draw per
material, culled by its own cloths' bounds). A workgroup per cloth runs the whole frame — every substep, every constraint
batch — in workgroup memory (positions, previous positions, velocities; the wind in the spare lanes), then writes
world-space positions and normals straight into the pool's vertex stream (`aClothP` / `aClothN`, read by a surface hook
in every pass — shadows included). No
readback, no position upload; the CPU only packs the frame (anchors → pin targets at both ends, colliders at both ends,
the origin's pre-transform, parameters) with `ClothSim.PrepareGpu`. Same solver as the CPU, same wind
(`WindShader.KernelGlsl`, every gust front); not on the GPU: self-collision, sleeping, the CPU-side stats — a cloth whose
numbers the game reads (a sail's pull) stays on the CPU (`Device = Cpu`). GL 4.1 has no compute: every cloth runs on the
CPU there, same look.

## Wind (`WindField`, BdvEngine.Core; `WindShader`)

One field every system samples: cloth, foliage sway in shaders, particles, the sailing drive, sound.

```csharp
var wind = WindField.Default;                           // ClothSystem steps it around the camera unless StepWind = false
wind.Direction = MathF.PI * 1.5f; wind.Strength = 0.55f; wind.Gust = g;   // towards (x = cos, z = sin); 0..1; global gust
wind.GustRate = 3; wind.GustMax = 0.8f; wind.Seed = 42; // random fronts per minute (deterministic)
wind.SpawnGust(0.9f, near: player, leadSeconds: 2);     // a scripted front that reaches the player in ~2 s
wind.Zones.Add(new WindZone(min, max, scale: 0, feather: 0.5f));   // sheltered: an interior, a palisade's lee
WindSample s = wind.Sample(p);                          // any thread: s.Velocity (m/s), s.Gust, s.Exposure
WindShader.Install();                                   // shaders: vec4 bdvWind(vec3 worldPos), float bdvGust(vec3)
```

Speed = `BaseSpeed` + `Strength`·`SpeedPerStrength` + gust·`SpeedPerGust` (WYRDMARK 0.6 + 18·wind + 10·gust; MALLEUS
0.8 + 17 + 9), times the shelter, plus **frozen turbulence** (value noise carried with the mean flow and evolving slowly —
neighbouring panels and trees move together, far ones don't; 256-periodic lattice so the advection wraps seamlessly).
**Gust fronts** are MALLEUS's (`Malleus.Sim/WeatherSim/WeatherController.cs`, `GustAt` / `SpawnGust`): a band of stronger
wind travelling down-wind with a steep leading edge (width·√0.12) and a long tail, fading over its lateral half-length.
`Step(dt, observer)` on the main thread publishes a snapshot (a ring of 8, reused: allocation-free); `Sample` reads it
lock-free from any thread (a seqlock retries a sample that raced a publish). `WindField.Pack` packs a snapshot for GPU
kernels; `WindShader.Push` publishes the strongest front near the observer to every surface program (as MALLEUS's
`uMalGust`).

## WYRDMARK (what the port calls)

- **Capes** (`Wyrdmark/Armor` view + `Wyrdmark/Hero`): `hero.json equip[cape].bodies[b][q].attaches[].cloth` holds the
  exported spec and the constraint data (`n, rest, pinned, cons, kind, len, lra`) → `ClothAsset.FromConstraints` (one per
  cape id, shared), the attach GLB is the render template (its swatch material). Per wearer a `ClothComponent` on a node
  under the hero: `Anchors[0] = chest`, pins = WYRDMARK's fit — `(rest − REST[anchor]) × (shoulder span / 0.22, spine
  length / 0.54, 1)` with REST = the kernel human rig (`humanclips.json`) — via `Sim.SetPinLocal` (or `FitScale` +
  `BindRest`), BODY_CAPSULES the same way (radius × clamp(sx, 0.8, 1.3)), `AddGround(root, 0.03)`. Per-cape `weight` →
  `Params.Weight`, `aero` → Drag/LinearDrag/TangentialDrag ×. `windMul` (sheltered) → `Params.WindScale`; `ENV.interior`
  → a `WindZone`. sketches/cloth_test.cs `Wyrd.Cape` is that code.
- **Sails** (`Wyrdmark/Sailing`): the ship GLB's sail mesh (`ships.json parts.sail`) → `ClothAsset.FromMesh`, top row on
  the yard (`Anchors[0]`), the clews on the hull (`Anchors[1]`), `Device = Cpu`; `Stats.AeroForce` is the sail's pull for
  the ship's drive (the TS's `push`/`windInfo` become physics: the apparent wind fills the sail). Sail states: furled =
  `Simulate = false` + hide the node and show the exported furl; half sail = a second asset from the upper rows of the
  sail mesh (or the clew anchor moved up the mast); bracing = rotate the yard node (the pins follow).
- **Banners / tapestries** (`Wyrdmark/Building` behaviours): the piece's `dyn` GLB grid → `FromMesh`, top row on a node at
  the mesh's exported offset, a box for the wall behind it; Auto device (many banners → the GPU batch). The swatch's
  swallow-tail cut is alpha: the material must be `BlendMode.Cutout` (as every swatch cloth: capes' ragged hems).
- **Wind**: the kernel's env (`ENV.wind`, `windDir`, `gust`) writes `WindField.Default` (Strength, Direction, Gust) each
  frame and steps it (`ClothSystem.StepWind = false` then); weather-driven fronts with `GustRate`; the Sim side samples
  the same field (sailing drive on the server).

## MALLEUS (how it would adopt it; MALLEUS is unchanged)

- `People/Model/Cloth.cs` is not a simulation: it derives garment FORMS (radial heightfields: convex hull of the torso,
  hang slopes, cinches, gathers) for sculpted, skinned clothing. That stays MALLEUS's. What it would gain: loose panels
  (cloaks, aprons, the skirt hem, a priest's stole, banners in the church, the gallows rope's sack) as `ClothComponent`s
  on its people rigs, pinned along the garment's seam to the bones, with its body SDF's capsule fit as proxies
  (`AddCapsule` per bone, or `Collider3D`s via `AddPhysicsColliders`).
- **Wind**: MALLEUS's weather owns its gusts (`WeatherController.Gusts`, `GustAt`, the uMalGust front for grass and trees,
  `TreeMats.GustGlsl`). Adoption: the controller writes `WindField.Default` (Direction = WindDir, Strength = Weather.Wind,
  `AddFront` per gust or `SpawnGust` from `SpawnGust`), sets `ClothSystem.StepWind = false`, and its shaders read
  `bdvWind` / `bdvGust` (identical front profile and lateral fade) instead of `uMalGust`; `GustAt` becomes
  `WindField.GustAt`. Cloth, trees and grass then answer the same front.

## Measured

In-process (gate, Apple M4 shared with other agents; ranges over runs) on WYRDMARK's exported `cape_wolf` (70 particles,
326 constraints, 108 triangles) worn by a synthetic body with WYRDMARK's BODY_CAPSULES, and the exported karve sail
(143 particles); in the sketch on the exported hero bodies running the exported clips.

| | native | Chrome (TS, same machine) |
|---|---|---|
| 10 capes + 2 karve sails, 60 Hz, 4 substeps (CPU, job workers) | main thread 0.08–0.22 ms p50, 0.55–0.92 ms summed CPU, 0 B/frame | 9 capes: 1.24–1.57 ms main thread (armor view) |
| one cape, one core | 23–36 µs per frame (half-resolution LOD: 6–10 µs) | ≈ 140–175 µs |
| sketch "all": 27 cloths (18 capes, 2 robe tabards, 8 banners / tapestry, 1 sail), 2,019 particles — GL, all on the CPU | cloth main thread 0.39–0.76 ms, 1.3–2.3 ms summed | — |
| same on WebGPU (29 cloths with the robes): 28 on the GPU batch (one dispatch), the sail on the CPU | GPU 0.29–0.35 ms, cloth main thread 0.17–0.37 ms (frame start: up to 1.1 ms) | — |
| GPU wind twin (`WindShader.KernelGlsl`) vs `WindField.Sample`, 4096 points, 2–3 fronts | 0.0002 m/s apart | — |
| GPU batch vs CPU, same banner, still air | 3.4 mm apart | — |
| main-thread allocation of the cloth frame (CPU path; GPU path with the timer queries off) | 0 B (the GPU timer queries, a diagnostic, allocate 80 B in the RHI) | — |
| penetration of the body proxies (30–240 Hz × idle / run / sprint / roll / swim, storm; exported clips) | 0.00 mm | — |
| edge stretch, fresh breeze (idle / run / sprint / swim) | mean ≤ 0.6 %, p99 ≤ 14 % | — |
| WindField.Sample | 0.23–0.34 µs | — |

## Gaps (open)

- The GPU timer around the batch (`ClothGpu.TimeGpu`, diagnostics) costs 80 B per frame in the RHI's timestamp path.
- Per-workgroup latency: one cloth's whole frame runs in one workgroup (~0.2 ms on an M4 however many cloths run beside
  it); a 1,000+-particle cloth would want a multi-workgroup solver (the CPU takes it today).
- The heroes in the test shots are the raw export with a neutral material (the swatch arrays and the equip armour
  chunks' `_SKININDEX` skinning are E11 / the hero port's); the capes, mantles, robes, banners and sail use their own
  exported swatch / map PNG.
- GPU: no self-collision, no sleeping, no CPU-side stats; ≤ 256 particles per cloth (a larger cloth stays on the CPU).
- Reefing a sail is game logic (no rest-length morphing API yet).
- Cloth vs the world (terrain, walls) is through colliders the game adds (ground plane, boxes, `WorldColliders`); no
  automatic Physics3D world query.

# 3D physics on Jolt (`BdvEngine.Physics3D`)

`src/BdvEngine.Core/Physics3D/`, tagged `[wyrdmark-physics]`. Engine package E4 of the WYRDMARK port (2026-11-26).
Gate: `dotnet run -c Release tools/check_physics3d.cs` (CPU only, Core only: what a dedicated server links; `-- --only
character,ship` runs sections). Stress rig: `dotnet run -c Release sketches/physics3d_stress.cs -- --bench 900` (numbers) or
`-- --shot out.png --frames 240 --size 1600x900` (a picture — engine test rig, placeholder geometry). Publish smoke:
`tools/Physics3DSmoke` (Core-only console app).

Jolt (MIT, Jorrit Rouwe) through JoltPhysicsSharp 2.26.0 + JoltPhysics.Native 1.3.0 is the backend; **games never see a Jolt
type** — everything below is engine API in `BdvEngine.Core`, so `Wyrdmark.Sim`, `Malleus.Sim` and `BdvEngine.Server` simulate
exactly what the client does. The older `PhysicsWorld` (static AABB queries + the simple `CharacterController`) and
`BdvEngine.Dynamics` (MALLEUS's ragdolls) are untouched and keep working.

## The world

```csharp
using BdvEngine.Physics3D;
var world = new PhysicsWorld3D(new Physics3DSettings { TickRate = 60 });   // or PhysicsWorld3D.Default
world.Water = myOcean;                              // IWaterSurface: buoyancy + swimming (null = no water)
world.Advance(frameDt);                             // fixed steps (≤ MaxStepsPerFrame), world.Alpha = interpolation
world.Step(1 / 60f);                                // or step it yourself (a server tick)
world.AttachTo(scene.Tree);                         // or on a scene tree's fixed ticks (after the scripts' PhysicsProcess)
world.PreStep += (w, dt) => …;  world.PostStep += …; // forces, kinematic drives, AI that reads the result
world.Stats                                         // StepMs, SolverMs, CharactersMs, BuoyancyMs, EventsMs (+ averages), bodies, …
```

- **Step order**: `PreStep` → characters → buoyancy → Jolt (`PhysicsSystem.Update`, its job system) → interpolation
  snapshot → contact events (sorted) → joint breaks → `PostStep`.
- **Threads**: create / change / remove bodies on the stepping thread, outside `Step`. **Queries are thread-safe from any
  thread at any time**; one that arrives while Jolt solves waits for it (striped reader slots: an uncontended interlocked op
  per query, no shared lock). Jolt's job system has `Settings.Threads` workers (default: the engine's worker count,
  processors − 1; `BDV_JOBS` / `BDV_PHYSICS_THREADS` override; 0 = the stepping thread alone).
- **Deterministic** (`Settings.Deterministic`): one collision step, everything the engine adds (characters, pushes, buoyancy,
  weights, events) in a fixed order. The gate runs a mix twice and once on 1 thread: identical state hashes. Jolt itself is
  deterministic on one binary + platform (not across platforms: the native is not built with cross-platform determinism).
- **Precision**: single (the 10 km disc reaches ±5 km: 0.5 mm steps there — fine for gameplay physics).

### Collision groups (data, not code)

16 membership bits; a body = `CollisionFilter(Group, Mask)`; two bodies touch when each one's group is in the other's mask
(Rapier's interaction groups, Unity's layer matrix). Defaults (`CollisionGroups`): Terrain 1, Static 2, Character 4,
Dynamic 8, Trigger 16, Water 32, Projectile 64, CharacterProxy 128 — WYRDMARK's `G` one to one. Names for the inspector:
`Settings.GroupNames`. Broadphase trees are data too (`Settings.Broadphase`): static (Terrain|Static), sensors (Trigger),
moving (the rest). Under the hood: Jolt's mask object layers (group | mask << 16) and mask broadphase layers.

## Bodies and shapes

```csharp
var box = PhysicsShape.Box(new Vector3(0.5f));                                // half extents; Box(half, rotation, offset) = oriented
var hull = PhysicsShape.ConvexHull(points);  var mesh = PhysicsShape.Mesh(verts, indices);   // mesh: static / kinematic
var boat = PhysicsShape.Compound().Box(h1, p1, q1).Add(hull, p2, q2).Build();             // children → hits' SubShape
var keel = PhysicsShape.WithCenterOfMass(boat, new Vector3(0, -0.4f, 0));                  // ballast
var b = world.CreateBody(RigidBodyDesc.Dynamic(keel, pos, rot, mass: 3000) with { Ccd = true, ReportContacts = true, UserData = id });
world.GetInterpolatedPose(b, out var p, out var q);      // draw it (Interpolate is on for dynamic / kinematic descs)
world.MoveKinematic(lift, target, rot, dt);              // kinematic: velocity that reaches the pose → carries and pushes
world.AddForce / AddImpulse / SetVelocity / SetPose / Wake / Sleep / SetShape / SetFilter / SetMotion / SetSensor …
```

Shapes: `Box` (rotated with `Box(half, rotation)`), `Sphere`, `Capsule` (Y), `CapsuleBetween(a, b, r)`, `Cylinder`,
`ConvexHull`, `Mesh`, `Compound` (`CompoundBuilder.Build` — a tree, any number of children; `BuildMutable` → `MutableCompound`
whose children are added / moved / swapped / removed later, then `NotifyShapeChanged`), `Transformed`, `Scaled`,
`WithCenterOfMass`. Shapes are immutable and shared; build them on any thread. `PhysicsShape.ChildOf(hit.SubShape)` names
the compound child a ray or contact touched.

`RigidBodyDesc`: `Static / Dynamic / Kinematic / Sensor` + `with { … }`: friction, restitution, damping, gravity scale,
mass (0 = volume × density), velocities, `Ccd` (linear cast: no tunnelling), `AllowSleep`, `ReportContacts`,
`Interpolate`, `LockRotation`, `KinematicSeesStatic`, `SmoothEdges` (Jolt's enhanced internal edge removal), `UserData`
(your id: on every hit and contact), `Owner` (`world.OwnerOf(body)`).

## Queries (any thread)

```csharp
world.Raycast(origin, dir, maxDist, out PhysicsHit hit, QueryFilter.Only(CollisionGroups.Terrain | CollisionGroups.Static));
world.RayBlocked(eye, toTarget, dist)                       // line of sight, no normal
world.SphereCast / CapsuleCast / CastShape(shape, pos, rot, dir, dist, out hit)   // sweeps: first hit, normal, penetration
world.OverlapSphere / OverlapBox / Overlap(shape, …, Span<BodyHandle>)            // exact
world.OverlapBounds(min, max, results)                      // broadphase only: the cheapest "what is here"
world.RaycastBatch(rays, hits) / RayBlockedBatch(rays, blocked)                  // on the engine's job workers
```

`QueryFilter`: `Mask` (default everything solid but sensors), `Group` (two-way test: the hit body's mask must accept it,
as Rapier's `groups(G.PROJ, mask)`), `Except(body)` (up to two). `PhysicsHit`: body, point, normal, distance, fraction,
sub-shape, user data, penetration (sweeps). Batches called from the stepping thread use Jolt's no-lock query interfaces
(nothing can change a body while it waits). No allocation per query.

## Contacts and sensors

```csharp
world.ContactBegan += (PhysicsWorld3D w, in ContactEvent e) => Sound(e.Point, e.ImpactSpeed);   // or w.Contacts (this step's span)
world.SensorEntered += (w, sensor, other) => …;  world.SensorExited += …;  world.SensorCount(sensor)
```

Events exist for bodies with `ReportContacts` or sensors. `A` < `B` by id, `Normal` A → B, `ImpactSpeed` = approach speed
along the normal when the contact began (m/s), sub-shapes of both, user data of both. Captured from Jolt's worker threads by
the engine's own native listener (raw body pointers: nothing managed is created per callback, 0 B per step), sorted, then
dispatched on the stepping thread. Sensors get enter / exit once per body pair (a compound's children counted together), and
removing a body ends its overlaps at once.

## Joints

```csharp
var hinge = world.CreateConstraint(ConstraintDesc.Hinge(door, default, pivot, Vector3.UnitY, -1.2f, 1.2f) with { Friction = 5 });
world.SetJointTarget(hinge, 0, hz: 4);  world.SetJointVelocity(wheel, 3, maxForce: 500);  world.GetJointPosition(hinge)
world.CreateConstraint(ConstraintDesc.Distance(default, lantern, hook, lanternTop));       // a rope; SetDistanceRange reels it
ConstraintDesc.Fixed / Ball / Slider / Cone / SwingTwist;  with { BreakForce = 3000 } → world.ConstraintBroke
world.GetJointForce(rope)   // N: a rope's tension, a hinge's load
```

`default` / `BodyHandle.None` as a body = the world. Points and axes are world space at creation. A position motor is a
spring (Hz): it sags under load by m·g / k; Jolt clamps a slider's / hinge's target to its limits.

## Buoyancy

```csharp
world.Water = ocean;                                       // IWaterSurface.Sample(point, time, out WaterSample) — thread-safe
world.SetBuoyancy(log, BuoyancyDesc.Volumetric());         // exact submerged volume of the shape under the local water plane
world.SetBuoyancy(ship, BuoyancyDesc.Hull(probePoints, volume: 12, fullDepth: 0.8f, damping: 2.4f, drag: 0.15f, lateral: 0.8f));
world.SetBuoyancyScale(ship, 0.3f);  world.GetSubmerged(ship)
```

- **Volumetric**: Jolt's exact buoyancy (submerged volume of convex shapes and compounds under a plane fitted through three
  water samples around the body) with drag against the water's velocity; physical by default (water density 1000 against
  the body's own mass / volume: a half-density crate floats half under).
- **Hull** (WYRDMARK's `ocean/buoy.ts` model): per-point Archimedes lift + damping and drag relative to the moving water and
  a keel's lateral drag, summed into one impulse + angular impulse — a long hull pitches over crests.
- All buoyant bodies' points go to the water in **one** `SampleMany` call per step (an FFT ocean evaluates them together).
  The ocean package's CPU wave query implements `IWaterSurface`.

### Open hulls from a boat mesh (`OpenHull`)

```csharp
var hull = OpenHull.FromMesh(karvePositions, new OpenHullOptions { DeckY = 0.5f, MaxHullY = 2.6f, Mass = 1800, Draft = 0.42f, FullDepth = 0.85f });
var ship = world.CreateBody(RigidBodyDesc.Dynamic(hull.Shape, at, rot, mass: 1800) with { AngularDamping = 0.55f, AllowSleep = false });
world.SetBuoyancy(ship, hull.Buoyancy(damping: 2.4f, drag: 0.06f, lateral: 1.6f));
```

What WYRDMARK's `sailing/ship.ts` builds from its hull-line functions, measured from ANY hull mesh section by section: floor
boards (raised towards the ends), the bottom down to the keel (beaching on terrain), sloped inner sides up to the gunwale,
rails, the centre of mass low (0.55 × deck), bilge + keel probe points and the displaced volume that floats it at its design
draft. A crew walks inside it (a convex hull would fill it) and it collides with heightfields (a mesh shape on a dynamic body
would not). The gate builds it from the EXPORTED karve (`port-assets/glb/pieces/karve.*.glb`, 13,318 vertices → 70 parts,
13 probes): it floats with the waterline at mesh y 0.393 (WYRDMARK's design draft 0.42), level within 0.1°, and 4 crew ride
15 s of 0.5 m waves at 5 m/s with 0.18 m worst drift and nobody below the floor.

### The hull-shape model (`BuoyancyDesc.HullShape`, `OpenHull.ShapeBuoyancy`) `[wyrdmark-ocean]`

```csharp
physics.Water = new OceanWater(ocean.Waves) { ClockOffset = ocean.Clock - physics.Time };   // BdvEngine.Core (docs/native/ocean.md)
var hull = OpenHull.FromMesh(karvePositions, new OpenHullOptions { DeckY = 0.5f, MaxHullY = 2.6f, Mass = 1800, Draft = 0.42f });
physics.SetBuoyancy(ship, hull.ShapeBuoyancy());   // drag 0.015, lateral 0, addedMass 0.4, dampingRatio 0.3, crossFlowDrag 0.8, rollDamping 0.3
```

Strip theory over the hull's cross-sections (`HullSections`: `OpenHull` measures 16 stations × 12 heights of the mesh's
outer outline; `VolumeScale` makes it float at its design draft with its design mass). Each step, per section: the water
line across it (the surface at its port and starboard waterline ends, one `SampleMany` for every buoyant body; never
steeper than Stokes' 30° limit — beyond that a crest is breaking, aerated water, and a folded FFT crest can put the two ends
on different sheets) clips the outline → the submerged area, its centroid, the waterline beam; then
- **Froude–Krylov lift** ρ·V·(g + a_w) at the centroid, a_w = the water's vertical acceleration (`WaterSample.Acceleration`,
  the ocean computes it per mode; never beyond ±g/2, `MaxWaterAcceleration`: gravity waves cannot hold more — the highest
  Stokes crest falls at g/2 — while a spectral sum's ripples and folded crests read far more at single points): the real
  hull's righting moments, lift that grows with immersion instead of saturating;
- **horizontal Froude–Krylov** (`HorizontalFroudeKrylov`, on): the same pressure field's horizontal gradient, −ρ(g + a_w)·slope
  over the section's submerged area at its centroid — across the hull from the section's (capped) water line, along it from
  the surface normal (`SurgeFroudeKrylov` scales that part). A hull lying along a crest is carried with the water instead of
  being undercut by it;
- **added mass** Ca·ρπb²/2 per metre (b = half the waterline beam), integrated implicitly per degree of freedom (heave,
  pitch, roll), and following the water's acceleration (Morison);
- **radiation damping** (a damping ratio on each section's hydrostatic spring, spread across the waterline for roll) and
  **cross-flow drag** ½ρ·Cd·A·|v|·v on the section bottoms (quadratic: weak in a calm sea's small motions, strong when a
  steep sea flings the hull);
- horizontal / keel drag relative to the moving water on the displaced water's mass.

Why: WYRDMARK's probe model (`BuoyancyDesc.Hull`) is a stiff, underdamped spring at its probes (heave damping ratio ≈ 0.05)
whose lift saturates at full submersion — on the engine's FFT sea it flings a 1.8 t karve off steep crests (out of the water
9–14 % of the S 0.85 storm's frames) and capsizes it. Measured (`tools/check_ocean.cs` "seakeep", 60 s per run, three headings,
the exported karve sailing with ship.ts's forces): see docs/native/ocean.md "Ships on the waves". Cost: 0.04 ms per 60 Hz
step for the karve (16 sections, 32 water samples).

## Heightfield chunks (streamed, editable terrain)

```csharp
var data = HeightfieldData.Prepare(origin, cellSize: 1, samples: 65, heights);   // ANY thread (a streaming worker): ~0.1–0.3 ms
var chunk = world.AddHeightfield(data);                                          // main thread: cheap
world.EditHeightfield(chunk, x0, z0, w, d, newHeights);                          // dig / raise / level: IN PLACE
world.ReplaceHeightfield(chunk, data.WithEdit(x0, z0, w, d, newHeights));        // or build the edit on a worker, swap here
data.HeightAt(x, z)                                                               // thread-safe, = what collides (Jolt's triangles)
HeightfieldData.Hole                                                              // a sample value with no collision (cave mouths)
```

Row-major heights `[z * samples + x]` from the min corner (the terrain package's per-chunk height arrays as they are). An edit
rebuilds the chunk's shape and swaps it on the SAME body (handle, filters, user data kept), invalidates its contact cache and
wakes the bodies and characters over the edited rectangle. Height compression error is bounded (`maxError`, default 2 mm;
Jolt keeps ≤ 8 bits per sample, so rough ground can reach ~8 mm). `[wyrdmark-terrain]` `maxError ≤ 0` builds the chunk EXACT
(a triangle mesh of the same cells: what collides = `HeightAt` to ~1e-5 m; ~5× the build, ~1.7× the ray), and
`split:` picks the cell diagonal (`CellSplit`, the terrain's `TerrainData.Split`; docs/native/terrain.md §5b).
Streaming: `Prepare` is a `StreamLayer.Prepare`, `AddHeightfield` its `Build`, `RemoveHeightfield` its `Release`.

## Characters (Jolt CharacterVirtual)

```csharp
var c = world.CreateCharacter(new CharacterDesc { Radius = 0.4f, Height = 1.8f, Mass = 80, Gravity = 22 }, feet, owner: me);
c.Move(wishHorizontalVelocity, jumpSpeed);         // each frame; the world moves it every step
c.Position / Velocity / Grounded / OnSteepGround / GroundNormal / Ground / GroundVelocity / PlatformYawDelta
c.Swimming / WaterY / WaterDepth / Mode (Walk, Swim, Fly + FlyTargetY, Held + Place) / LastFall / LastLandingSpeed
c.SetHeight(1.1f)  // crouch; false when there's no room to stand up    c.AddImpulse(dv)  c.Teleport(p)  c.VelocityHook
world.CharacterLanded += c => FallDamage(c.LastFall);   world.CharacterOf(hit.Body)
```

- On walkable ground gravity presses along the ground's normal (no creeping down gentle slopes or across a pitching deck);
  steep ground keeps real gravity and slides.
- Slopes (`MaxSlopeDegrees`), steps (`StepHeight`), ground snap (`SnapDown`), Jolt's model of velocity relative to the
  ground (a platform's motion never drags the character: kinematic lifts and **heaving dynamic decks carry it**, it inherits
  the deck's velocity — jumping off keeps the ship's momentum; `PlatformYawDelta` turns the view with a turning deck), the
  crew's weight presses on a dynamic deck (`ApplyWeight`).
- **Proxies**: each character has a dynamic, rotation-locked, gravity-free proxy body that follows it every step (group
  Character | CharacterProxy): sensors see characters, rays and arrows hit them, debris lands on them, other characters
  collide with them — and the proxy never pushes the deck its own character stands on.
- **Pushing**: walking into a dynamic body pushes it with the character's mass × approach speed, capped by `PushStrength`
  (N) — applied in a serial pass in fixed order (deterministic). Being pushed: moving bodies and other characters push it
  (`CanBePushed`).
- **Never stands on another character** (WYRDMARK's character.ts fix, natively): stair-climbing and ground snapping ignore
  characters; landing on a head slides it off (`SlideOffSpeed`), never "grounded" there.
- **Swimming**: deeper than `Height × SwimDepth` in `world.Water` (with `SwimHysteresis`) → Swim mode, held at that depth
  by a spring, no gravity; `ManualMode` lets the game decide.
- The pass reads one snapshot (the world, the others' proxies as they were) and writes only each character: it is written to
  run on the job workers, **but joltc 1.3 runs every character call on one process-wide temp allocator**, so it runs serially
  (`PhysicsWorld3D.ParallelCharacterUpdates` turns the parallel pass on for a joltc with a thread-local allocator).

## Components (scene nodes, the inspector)

`RigidBody` (Godot's RigidBody3D) + `BoxCollider3D` / `SphereCollider3D` / `CapsuleCollider3D` / `CylinderCollider3D` /
`ConvexCollider3D` / `MeshCollider3D` on the node or its children (several = a compound), `CharacterBody`,
`HeightfieldCollider`. Plain public fields (the inspector edits them; `[Range]`/`[Header]` twins in Core). Dynamic nodes
follow their bodies interpolated with the tree's `PhysicsInterpolation`; kinematic bodies follow their nodes. They use
`PhysicsWorld3D.Default` (or `World = …`), which attaches itself to the node's scene tree (`AutoStep`); `RigidBody.Contact`,
`Entered` / `Exited` (sensors). Code-first games use the world API directly.

## Wiring with the other wave-1 packages (glue for the merge; no code dependency here)

```csharp
// E2 terrain: TerrainData.Chunk(cx, cz) = immutable 33×33 heights of a 32 m chunk at 1 m (edits included), same
// cell split of the terrain (data.HeightfieldSplit; [wyrdmark-terrain] docs/native/terrain.md §5b — HeightAt agrees; maxError: 0
// = exact triangle-mesh chunks). Prepare on a worker, add / replace on the main thread:
var hf = HeightfieldData.Prepare(new Vector2(cx * 32, cz * 32), 1, 33, data.Chunk(cx, cz).Heights);   // stream layer Prepare
handles[(cx, cz)] = world.AddHeightfield(hf);                                                       // Build
data.ChunkChanged += (cx, cz) => world.ReplaceHeightfield(handles[(cx, cz)], HeightfieldData.Prepare(…)); // dig: same body

// E5 ocean: BdvEngine.OceanWater (Core) — OceanWaves behind IWaterSurface (height, normal, velocity, vertical acceleration;
// SampleMany = one snapshot for every buoyant body's points)
world.Water = new OceanWater(waves) { ClockOffset = oceanClock - world.Time };
// (or the ocean's own OceanBuoyancy.Compute(...) → world.AddForce / AddTorque in world.PreStep; BuoyancyDesc.Hull is the same model)

// E1 streaming: HeightfieldData.Prepare is a StreamLayer.Prepare (worker), AddHeightfield its Build, RemoveHeightfield its Release.
```

## Windows / natives

`BdvEngine.Core.csproj` restores the two packages but consumes them by hand: the managed binding is a plain reference (copied
next to every app), and ONE native library — the target's — is copied next to the app: `runtimes/osx/native/libjoltc.dylib`
(universal arm64 + x86_64) on macOS, `joltc.dll` for `win-x64` / `win-arm64`, `libjoltc.so` on Linux (NuGet's own flow
would copy all 8 RIDs, ~38 MB, into every app). The target comes from `BdvTargetRid` — **apps pass
`AdditionalProperties="BdvTargetRid=$(RuntimeIdentifier)"` on their ProjectReference to BdvEngine, BdvEngine.Core and any
`*.Sim` project** (.NET does not hand `-r` to libraries), as they already do for wgpu-native. `tools/Physics3DSmoke` shows
it: `dotnet publish tools/Physics3DSmoke -r win-x64` → `joltc.dll` in the publish folder.

## Measured (Apple M4, 10 cores; the machine shared with 5 other agents: load average 16–31 — ranges, not best cases)

The same mix in both engines (`tools/check_physics3d.cs` `Mix` ↔ the Rapier script run in WYRDMARK's Chrome build through
`scripts/eval.mjs`): a 129² 1 m heightfield, 2,000 static posts / rocks, 300 dynamic debris, a 6-link chain, 200 characters
walking, turning and jumping. Rapier's characters move exactly as WYRDMARK's `kernel/character.ts` does (its KCC settings,
`computeColliderMovement`, the never-on-a-head ray, `setNextKinematicTranslation`).

| | BdvEngine.Physics3D (Jolt, native) | Rapier 0.21 in Chrome 158 (WASM) | |
|---|---|---|---|
| whole step: characters + solver | **1.4–5.5 ms** (median 1.39 on the quietest run) | 24.7 ms (KCC 22.9 + `world.step` 1.8) | **4.5–18×** |
| per character | **6.2–19 µs** | 114.5 µs (86 µs with 50 characters) | **6–18×** |
| solver (`world.step` / Jolt `Update`, 9 worker threads) | 0.16–1.1 ms | 1.8 ms | 1.6–11× |
| one ray with its normal | 0.31–0.8 µs | 1.41 µs | 1.8–4.5× |
| 100k rays, batched on the job workers | 0.58–0.82 µs per ray wall (load-bound: no reliable gain over single rays on the loaded machine) | — | |
| allocation per step | **0 B** (stepping thread and all threads) | GC'd JS objects per query | |
| heightfield chunk build (any thread) | 33²: 0.05–0.12 ms, 65²: 0.15–0.8 ms | (rebuilt on the main thread) | |
| in-place edit of a 65² chunk (main thread) | 0.23–0.39 ms | removed + re-created collider | |

**The stress rig** (`sketches/physics3d_stress.cs -- --bench 900`; placeholder primitives except the exported karve): 2,526
bodies (2,025 statics, 300 debris, 200 proxies, the karve), 200 characters (8 crewing the karve on travelling waves, the rest
wandering, jumping), 25 heightfield chunks of 64 m at 1 m streamed around a moving focus (prepared on worker threads), a
crater dug in place every second: **step median 1.95 ms** (p90 2.11, max 2.82), characters 8.5 µs each, Jolt 0.23 ms; the
whole rig frame (streaming + digs + steering + step) 1.97 ms median, 4.5 ms worst; the karve sails and turns at 4.1 m/s
with 8/8 crew aboard. Drawn: 64 draws, WebGPU and GL pictures alike (`shots/engine-physics/rig_*`).

Behaviour (the gate): a box rests within 5 mm; compound child ids exact; rays: point / normal / distance exact; a 5 m drop's
impact speed 9.88 m/s (free fall 9.90); sensors enter / exit once per body pair; a hinge holds its 60° limit; a 3 m rope
1.4 mm worst error swinging; a slider 1.996 m at its 2 m limit; a 5 cm bullet at 300 m/s stopped by a 10 cm wall with CCD;
a half-density crate floats with its centre at −1.3 cm; a probe-point hull at its draft ±1 mm, level; HeightAt within 3.5 mm
of the collision surface; digging under a resting box lowers it 2 m; characters: 30° ramp climbed, 60° refused, 0.3 m step
climbed, 0.7 m refused, 0 airborne steps walking down 20° at 4 m/s, a lift moving (2, 1, 0) m/s carries a rider exactly
(4.000, 2.000, 0.000) in 2 s, jumping off keeps its 2 m/s, 0 steps grounded on a head, a 30 kg crate pushed 3.3 m, a stander
pushed 1.2 m, swimming at the target depth ±0, crouched under a 1.4 m roof with no standing up there, flying to 6.00 m;
6 crew on a 3 t hull sailing 4.3 m/s on 0.6 m waves: none through the deck, standing crew drift 0.14 m in 10 s; a
component crate rests at 0.495; the mix's state hash identical twice and on 1 thread.

## Binding notes (JoltPhysicsSharp 2.26 / joltc 1.3)

Found while wrapping it (the engine works around each; keep them in mind when upgrading):
- joltc keeps a POINTER to listener proc tables (`*_SetProcs`): tables live in native memory for the process.
- Listener procs are process-wide; the binding installs its own when its `PhysicsSystem` / `CharacterVirtual` types first
  run, so the engine installs its tables after creating those (each time).
- `BodyInterface.ApplyBuoyancyImpulse` passes the body id by reference where joltc takes it by value → the engine calls
  `JPH_Body_ApplyBuoyancyImpulse` under a write lock.
- `CharacterVirtual.StickToFloor` / `WalkStairs` declare the object layer by reference, `SetShape` has an extra parameter →
  called directly with joltc's by-value signatures.
- The broadphase collector callback gets the body id by value (the binding's type says pointer).
- joltc's character calls share one temp allocator (no parallel character pass, above); Jolt's `SetShape` penetration test
  does not reject a stand-up under a low roof here → the engine overlap-tests the taller capsule itself.
- Jolt's default penetration slop is 2 cm (visible): the engine defaults to 5 mm (`Settings.PenetrationSlop`).
- The binding hangs a managed body-activation listener on every system (a callback per sleep / wake): detached.
- The binding's managed filters (`BodyFilter.ShouldCollideLocked(Body)`) wrap a managed `Body` per callback (allocation):
  the engine's filters are native joltc filter objects over a per-thread state block, and the queries and character calls
  go straight to joltc with them (`NativeFilters`).

## Migration (later, not done)

- `PhysicsWorld` (static) → `PhysicsWorld3D`: `BoxCollider` etc. → `RigidBody` + `BoxCollider3D`; `PhysicsWorld.Raycast` →
  `world.Raycast` (rotated boxes, meshes, shape casts and thread safety come for free).
- `CharacterController` → `CharacterBody` / `PhysicsCharacter`.
- `BdvEngine.Dynamics` (MALLEUS ragdolls: its own soft-step solver, tuned and gated) stays; a ragdoll on Jolt would use
  `ConstraintDesc.SwingTwist` + `Hinge` chains — port only with A/B shots of MALLEUS's bodies.

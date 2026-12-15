# Rigid bodies, joints and ragdolls (`BdvEngine.Dynamics`)

`src/BdvEngine/Physics/Dynamics/`, tagged `[malleus-physics]`. Gate: `dotnet run -c Release tools/check_dynamics.cs`
(CPU only, no window). Lit scene: `dotnet run -c Release sketches/dynamics_scene.cs -- --shot out.png --frames 120`.

The older `PhysicsWorld` (colliders, ray casts, the character controller) stays as it is; this is the dynamics on top:
bodies that fall, collide, rest, swing on joints and float.

## API

```csharp
using BdvEngine.Dynamics;
var w = new DynamicsWorld { Statics = myLevel };                 // IStaticWorld: static pieces, terrain, water (yours)
var b = w.CreateBody(BodyDesc.Dynamic(ShapeDef.Capsule(0.1f, 0.2f), new Vector3(0, 3, 0)));
w.CreateJoint(JointDesc.Ball(a, b, anchorA, anchorB) with { SwingLimit = true, SwingY = 0.6f, SwingZ = 0.4f });
w.Advance(frameDt);                                             // fixed 60 Hz steps (4 substeps), Alpha for interpolation
ref var body = ref w.Body(b); var p = body.Origin; var q = body.Rotation;
foreach (var im in w.Impacts) …                                 // hard hits this frame (sounds, damage)
```

- **Shapes** (`ShapeDef`): sphere, capsule (along local Y, or `CapsuleBetween(a, b, r)`), box, convex hull (`ConvexHull` from
  points: an incremental hull, coplanar faces merged, ≤ 64 vertices). Density, friction, restitution; mass properties
  exact (capsule hemispheres, hull tetrahedra); `BodyDesc.Mass` overrides the mass and scales the inertia.
- **Bodies** (`Body`, a struct in the world's slot array; `BodyId` = slot + generation): dynamic, kinematic
  (`MoveKinematic(id, pose, dt)` sets the velocities that reach a pose), static (joint anchors). Damping, gravity scale,
  category / mask, a group with per-part ignore bits (a ragdoll's neighbours), buoyancy, bullet.
- **Joints** (`JointDesc`, `Joint`): ball-socket with an elliptical swing cone and a twist range (swing–twist split of
  frame B relative to frame A; X = the twist axis), hinge (axis alignment, angle limits, a velocity motor), fixed,
  distance (a rope: max length; a strut: min), grab (a soft pull of a body point to a world target, capped force).
  Every ball joint can **drive** towards a target relative rotation (`Drive`, hertz / damping / max torque: powered
  ragdolls) and resist with a **friction** torque. `Joint.Force` = last step's constraint force (a rope's tension).
- **The static world** (`IStaticWorld`): `Query(min, max, sink)` → oriented boxes, vertical cylinders (12-gon prisms),
  spheres, capsules near a box; `Ground(x, z)` → the terrain's height and normal; `Water(x, z)` → the surface or NaN.
- **Ragdoll** (`Ragdoll`, `RagdollDef`, `RagdollPart`): one body per part from the bones' current world pose and velocity;
  anatomical limits in the model frame at rest (`JointFrame`, `ConeOffset` for cones that are not centred on the rest
  pose); anchors taken from the starting pose (exact even with bones that are not simulated); `SetDrives` (powered),
  `SetRootKinematic` / `MoveRoot` (partial: the animation carries the pelvis), `Tick` → `StillTime` (settling), `Push`.
- **The ragdoll SYSTEM** (`RagdollController.cs`, usable by any engine game):
  - `RagdollSkeleton` (parents, rest pivots, rest rotations; `Fk`, `ToLocal`, `WriteSkin(skin, mq, mp)` → a `Skin` pose
    buffer's palette) and `RagdollProfile` (the `RagdollDef`, part → bone, chains a part spreads over — a neck part
    bending neck and head —, settle thresholds, trunk parts). The game supplies profiles; the engine does the rest.
  - `PoseHistory` + `RagdollController.Begin(modelRot, modelPos, node, now, history, extraVelocity, …, extraSpin)`: the
    switch from animation keeps the pose (0.00 mm in the gate) and the motion (3.00 m/s for 3.00 animated).
  - `Tick(dt, alpha)`; `ModelPose(node, mq, mp)` / `LocalPose(node, local, …, out root)`: every bone — parts from the
    bodies (their pivots from their parents: limbs never part), spread chains, the rest riding along as they were.
  - Powered / partial: `Drive(animModelRot, hertz, damping, torque)` (drives chase the animation's pose: 3.1° after 1.5 s
    in the gate), `Limp()`, `SetRootKinematic`, `MoveRoot`, `Push`; `Slack(k)` (every joint's friction × k: a corpse's
    joints go slack, so nothing is left balanced on a held joint) and `Restill()` (settling starts over after a push).
  - `Settled` (still for SettleTime, nothing holding it, or MaxAge), `MaxHit` (the trunk's hardest landing), `Impacts`,
    `FaceUp(part, front)`, `End()` (the last pose stays readable: the final pose for a corpse).
  - Attachments: `Grab(part, anchor, target, …)` (a hand dragging an arm; let go, the settle count starts again),
    `Rope(part, anchor, top, length)` / `Cut()` / `RopeForce`.
  - [mal1211-gore] `Sever(part, follow = false)` / `Severed` / `Frozen` (bit masks): the part's joint to its parent destroyed —
    a limb torn off flies on its own body with whatever hangs from it (`PartPos` / `PartRot`). `follow`: `ModelPose` places its
    bones from the part (a body drawn in pieces); the default keeps them on the stump with the rotation they had on their
    parent when cut, so the skin round the cut never stretches after the limb (MALLEUS draws the torn limb itself, riding the
    part). The masks stay readable after `End()` (the last pose) and clear at the next `Begin()`. Gates: "a severed part flies
    free and its bone follows it", "… its bones stay on the stump", "the cut stays readable after End, a new ragdoll starts whole".
  - [malleus-rites] Partial ragdoll by part: `Pin(mask)` — the parts in the mask are pinned where they are (kinematic,
    still), the others free (Unreal's "simulate the bodies below", Unity's partial ragdolls); `Pinned`. A free limb hangs
    from the pinned ones on its joints, collides with them and the world, can be grabbed; the pinned parts come back from
    `ModelPose` exactly as they began. MALLEUS: a dead arm lifted by the priest's hand at the bier and laid on the breast
    (People `RagdollOpts.Free`). `MovePart(part, pivot, rot, dt)` carries a pinned part to a pose (kinematic: what hangs
    from it follows by the physics) — a body's trunk turned over by the hands, the head and limbs lolling after it.
  - [malleus-rites] Ties: `Tie(partA, anchorA, partB, anchorB, length)` / `Untie()` / `Ties` — two parts of the body held
    within a cord's length (distance joints; slack inside it): bound wrists, bound ankles. `End()` takes them off.
  - [malleus-rites] `CollideApart` (opt-in, off by default): parts that overlapped where the ragdoll started (ignored, see
    `RagdollDef.IgnoreStartOverlaps`) collide again from the moment they have come apart (`Ragdoll.CollideApart(margin)`,
    `StartOverlaps`, `StartOverlapsOf(part)`; pairs in a part's own `Ignore` stay ignored; no allocation). A dead hand that lay
    against the hip, lifted and laid on the belly, rests on it instead of sinking through and sliding off.
    Gates: "partial ragdoll: pinned parts hold, a lifted arm laid on the chest rests there, let go aside it falls aside",
    "ties hold a bound body as it is turned over", "a pinned trunk carried over by MovePart turns the body face down along
    its length", "start overlaps collide once apart: an arm lifted off the hips and set on the belly rests on it".
  - `PoseBlend`: a recovery blend in bone-local space from a held pose through stage poses (smoothstep each): the get-up.
- **Navigation addition**: `NavMeshBuilder.FromGrid(walkable, nx, nz, origin, cell)` — a navmesh from a walkability grid
  the game already keeps (maximal rectangles linked through the grid in O(cells), a cell → polygon map for O(1)
  lookups) and `NavMesh.ComputeComponents()` / `Connected(a, b)`: `FindPath` refuses an unreachable goal at once.

## Solver: soft step

Sequential impulses with sub-stepping and **soft constraints** (Box2D v3's soft step, E. Catto 2024): per 60 Hz step the
contacts are found once; then 4 substeps of {integrate velocities, warm start, solve with bias, integrate positions, relax
without bias}; then restitution; then 3 passes of joint position projection (non-linear Gauss–Seidel on the anchors,
each pass bounded to 0.2 m and 0.15 rad, as Box2D's).
Contacts are springs of 30 Hz (60 Hz against static / kinematic), damping ratio 10, pushing out at ≤ 3 m/s; joints are
springs of 60 Hz, damping ratio 2. Contact separation is re-evaluated every substep from the bodies' motion (relative
anchors), joints against the current poses.

**Warm starting follows the bodies.** Every accumulated impulse that a joint re-applies each substep is kept per row and
re-applied along that row's CURRENT axis (the swing / twist limits, the hinge's limits and motor, and the hinge's two
align rows); only rows that hold all three directions (the anchor point, a fixed joint's rotation, drives, joint friction)
keep a world vector. (The hinge's align rows once kept a world-space sum: when the hinge turned, its share along the hinge
axis — which those rows never take back — was a torque on the free axis every substep. A goose's knee spun up, ×14 per
step, and blew the bird apart; more substeps made it worse. Gate: "a turning loaded hinge holds, no spin-up" — an arm on
a turning hub: 0.3° sag, ≤ 2.6 rad/s; the old way tore it to 90° and 539 rad/s.) Contacts are matched to last step's by
the narrowphase's feature id (else the nearest anchor within min(5 cm, ⅓ of the body)); their friction impulse is carried
as a world vector and re-projected onto the new tangents. Friction solves both tangents at once through their 2×2
effective-mass block (through rotation they are coupled: a thin limb's contact off its axis, strongly).

Why not plain PGS or XPBD: ragdolls are long chains with 3–8× mass ratios — PGS needs many iterations and still
stretches; soft step converges in 4 substeps. Unlike XPBD it keeps impulses: warm starting, friction cones, restitution,
impact strengths (sounds), and **speculative contacts** — contacts made ahead of fast bodies (margin = what the pair can
close this step) close exactly, which is continuous collision for free; a centre sweep (`Bullet`, or anything moving
farther than its own size in a step) catches the rest.

Islands (union-find over contacts and joints) are solved independently and **sleep as a whole** (a ring of the island's
bodies: waking one wakes all). The narrowphase and the islands run on the engine's job workers through `JobSite`s,
which keep a parallel path only where it measures faster (24 ragdolls: it does not — see below).

Narrowphase: shapes reduce to a rounded point, a rounded segment or a polyhedron. Segment–segment: closest points (2 for
parallel overlap). Segment–polyhedron: GJK distance when apart (exact features), SAT (faces, edge × segment) inside;
a segment lying on a face is clipped to it. Polyhedron–polyhedron: SAT with Gauss-map-pruned edge pairs (Gregorius,
GDC 2013), reference-face clipping, reduced to 4 points. Terrain: each feature (capsule ends, box / hull corners) against
its own tangent plane.

**Thin parts.** A thin limb's spin about its own axis is light (a 7 mm bird's shin: 30× less than end over end), and 4
substeps against the ground and its joints feed it until the body flies apart (found with a goose in the game: its AABBs
then covered the whole level). `BodyDesc.MinInertiaRatio` raises each principal moment to at least that fraction of the
largest; ragdolls use `RagdollDef.MinInertiaRatio = 0.3` (the gate's "thin parts": 10 folded drops, none blows up, all
settle). Parts that already overlap where a ragdoll starts (a folded wing over a leg, a hand in the lap) never collide
with each other (`RagdollDef.IgnoreStartOverlaps`, on): pushed apart while their joints hold them together, light parts
are thrown about. Last guard: a body whose state is no longer a number goes back to its last good pose at rest
(`Stats.Recovered` counts them; never expected).

**Bounded work, always.** (The game once hit a 20.8 s step: a goose's leg flung at thousands of rad/s swept a box over
the whole village, 36 M static pieces.) Every step: velocities are clamped again after the solve (≤ `MaxLinearSpeed`, ≤ ⅛
turn per substep), a body's swept box is built from the clamped speeds, at most `MaxStaticPerBody` (48, the nearest) static
pieces are collided with per body and `MaxStaticPerStep` (6 000) in all (`Stats.StaticOverflow` counts the rest), a body held
at the speed limits for `RunawaySteps` (20) or beyond ±`WorldLimit` is put back at rest (`Body.Recovered`,
`Stats.Recovered`), and the continuous pass never moves a jointed part back (it tore joints; speculative contacts keep ragdoll
parts out of the level). A `RagdollController` whose parts go wild (faster than `WildSpeed` 35 m/s, or a rim faster than that — spin × the
part's radius — or spinning past `WildSpin` 600 rad/s, for `WildTime` 0.25 s, or put back by the world) stops in its last sane pose and counts as settled
(`Unstable`), so its owner ends it there. The gate's "runaway" check flings a forearm at 900 m/s and 30 000 rad/s among
3 300 posts and throws a box to 10⁶ m: ≤ 26 static pieces per step, 0.2 ms.

Allocation: none per step once warm (the gate measures 0 B/step on the caller and all threads).

## Measured (Apple M4, the machine shared, load 2.6–9.5)

| | |
|---|---|
| 24 ragdolls (336 bodies, 312 joints) falling onto a plane | 0.60 ms/step serial (collide 0.10, solve 0.49); island workers 0.64 (do not pay at this size) |
| allocation | 0 B/step (serial, auto, forced workers) |
| 10-box stack | 0.74 cm drift, 2.5 mm sink per contact (soft contacts), asleep within 4 s |
| 36-box pyramid | 0.43 cm worst drop in 6 s |
| 20-link chain released sideways (free end whips at 18.7 m/s) | worst joint gap 12.5 mm (4 substeps) / 9.6 mm (8) |
| hinge + motor against a ±45° limit | 45.2° |
| μ 0.6 box on slopes | holds on 20°, slides 2.8 m on 40° in 2 s |
| 500 kg/m³ box in water | floats half under (0.51) |
| 5 cm ball at 50 m/s at a 5 cm wall | stops in front of it |
| ragdoll down 8 stairs | 3.2 m down, never inside a step, worst joint gap 4.3 mm, settles; bit-identical when run twice |
| runaway: a forearm flung at 900 m/s, 30 000 rad/s among 3 300 posts; a box thrown to 10⁶ m | ≤ 26 static pieces per step, worst step 0.2 ms; the part put back, the ragdoll ended in its last sane pose, the box asleep |
| thin parts: an 11-part goose (7 mm shins, 1:370 masses) dropped 10× from folded poses | none blows up, 10/10 settle (slowest 5.0 s), fastest spin 117 rad/s |
| ragdoll system | switch: 0.00 mm, 3.00 m/s kept · settles in 2.3 s, final pose kept exactly · get-up blend exact at its stages · powered arm 3.1° off · a grab drags 3.2 m in 4 s · a rope holds (763 N for a 769 N body) · skin palette exact |

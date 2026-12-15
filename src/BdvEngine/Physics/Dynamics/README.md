# BdvEngine.Dynamics — 3D rigid bodies, joints, ragdolls ([malleus-physics])

The full note (API, solver, numbers): `docs/native/physics.md`. Gate: `dotnet run -c Release tools/check_dynamics.cs`.

| file | what |
|---|---|
| `Mat3.cs` | 3×3 matrices, soft-constraint coefficients (`Softness`), quaternion integration |
| `Shapes.cs` | `ShapeDef` (sphere, capsule, box, convex) + mass properties; `PolyTopo` (faces, edges for SAT); `ConvexHull` |
| `Body.cs` | `Body`, `BodyDesc`, `BodyId` |
| `Statics.cs` | `IStaticWorld` (the level: static pieces, terrain, water), `StaticShape`, `StaticSink` |
| `Collide.cs` | narrowphase: segment–segment, GJK + SAT segment–polyhedron, SAT + clipping polyhedron–polyhedron |
| `Contacts.cs` | solver bodies, contact constraints (soft step: solve, relax, restitution) |
| `Joints.cs` | ball (swing cone + twist), hinge (limits, motor), fixed, distance / rope, grab; drives, friction, projection |
| `DynamicsWorld.cs` | broadphase (sweep and prune), static / terrain contacts, water, islands (parallel), sleeping, CCD, impacts |
| `Ragdoll.cs` | the bodies and joints of a ragdoll from a skeleton's bones (drives, kinematic root, stillness) |
| `RagdollController.cs` | the ragdoll SYSTEM: `RagdollSkeleton` (FK, skin write), `RagdollProfile`, `PoseHistory`, `RagdollController` (switch with pose + velocities, powered drives, settle + final pose, grabs, ropes, the pose for every bone), `PoseBlend` (get-up) |

Rules: per-step code allocates nothing once warm; `DynamicsWorld` is used from one thread (its own workers inside);
`IStaticWorld` is called on that thread only. [malleus-physics] A step's work is bounded whatever a body does: speeds clamped
after the solve too, swept boxes from the clamped speeds, ≤ `MaxStaticPerBody` static pieces per body and `MaxStaticPerStep`
per step, runaways and bodies out of the level put back at rest (`Body.Recovered`), no continuous-pass teleports for jointed
parts; a `RagdollController` gone wild stops in its last sane pose (`Unstable`). Thin parts get an inertia floor
(`MinInertiaRatio`) and parts overlapping at the start never collide (`IgnoreStartOverlaps`). Gate checks "thin parts" and
"a runaway body costs a bounded step". Warm starting re-applies each joint row's impulse along its CURRENT axis (a hinge's
align rows once kept a world-space sum that drove the free axis as the hinge turned: the wild goose; gate "a turning loaded
hinge holds, no spin-up"); contact friction is solved as a 2×2 block and its warm start re-projected onto the new tangents.

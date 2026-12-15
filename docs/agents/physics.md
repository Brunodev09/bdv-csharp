## 3D collision at scale — the broadphase

*(Replaces the closing "Broadphase is a linear scan…" paragraph of "3D collision and the character
controller". Nothing above it changes: same colliders, same queries, same results.)*

Static colliders live in a **spatial hash grid**, so a ray, an overlap, `GroundHeight` or a
`CharacterController.Move` only looks at the handful of colliders near it. A 5,000-box dungeon
costs about what a 50-box room does. **Results are identical to the old linear scan** — same
collider, same distance and normal bit for bit, same overlap order — and the gate proves it on
thousands of random queries and controller moves.

```csharp
// Nothing to opt into: build the level the normal way, one collider per wall.
foreach (var wall in walls)
    w.Add(Primitives.Cube()).At(wall.Center).Scale(wall.Size.X, wall.Size.Y, wall.Size.Z)
     .Object.AddComponent(new BoxCollider(Vector3.One));        // size 1 LOCAL: the scale carries it

// Or collision-only boxes in bulk, without a scene node each (world space with the default owner):
var set = PhysicsWorld.AddStaticBoxes(wallBounds, layer: 1);
set.Remove();                                       // stream them out again

PhysicsWorld.Register(colliders);  PhysicsWorld.Unregister(colliders);   // bulk, O(1) each
PhysicsWorld.OverlapCapsule(a, b, r, results);      // allocation-free overloads fill your list
PhysicsWorld.Stats;                                 // grid / live / pending counts, cell size, sync cost
```

Measured on the gate's maze (6,012 colliders: 5,462 walls/pillars/floor tiles + barrels, columns,
triggers), Apple M4:

| | linear scan | grid | |
|---|---|---|---|
| raycasts | ~2 / ms | ~600–900 / ms | **~450×** |
| overlaps (sphere/capsule) | ~2–5 / ms | ~270–440 / ms | **~60–200×** |
| `CharacterController.Move` | ~0.4–0.7 / ms | ~30–37 / ms | **~50–80×** |
| navmesh bake (72×72 cells) | 4.5–7.3 s | 6–8 ms | **~700×** |

Registering 6,012 colliders: ~6 ms to create and register, ~5 ms `RebakeMatrices`, ~20 ms for the
first query to build the grid. Unregistering 1,200 at once: ~1 ms. In the running demo at 10,843
colliders, a controller move costs ~10–20 µs against ~1.6 ms for the linear scan, and the per-frame
sync (below) ~0.4 ms — roughly 40 ns per static collider, most of it touching each owner's matrix.

**Characters are tested live, levels are cached.** `Collider.Dynamic = true` keeps a collider out of
the grid: it is tested with its current bounds by every query, so other characters always see where
it actually is. `CharacterController` sets it on its capsule for you. Set it yourself on anything
you know moves every frame — projectiles, lifts, a swinging trap.

**Things that move anyway are handled.** Collider bounds come from baked transforms, so the grid
re-checks every static collider's bounds on the **first query of each frame** (cheap: a matrix
compare per collider). A static seen moving is promoted to live testing and returns to the grid
after resting ~60 frames — a door that slides open is at most one frame stale on the frame it
starts, and exact after that. **`Enabled`, `Layer` and `IsTrigger` take effect immediately** — a door
that opens by disabling its collider needs nothing else.

**Building and querying in the same frame works.** A collider whose node has transform changes
that haven't been baked yet (`RebakeMatrices()` not called since you set `Position`) is held
*pending* and tested live until it settles, then joins the grid — so "build level, rebake, bake
navmesh" in one `setup` is fast, and querying before the rebake is no worse than it used to be.

**Teleporting level geometry mid-frame?** Call `PhysicsWorld.SyncTransforms()` after moving it (and
rebaking) if a query in the *same* frame must see it. `PhysicsWorld.AutoSyncTransforms = true` does
that before every query — exact, but O(colliders) per query: a debugging switch.

Knobs, rarely needed: `PhysicsWorld.CellSize` (default: auto, 2× the median collider's mean edge —
2.8 m on the maze), `MaxCellsPerCollider` (bigger colliders — terrain, a giant floor — go in a short
list tested every query), `SyncStaticsEveryFrame = false` for huge static worlds (then sync
yourself), `PhysicsWorld.Broadphase = BroadphaseMode.Linear` for the original scan (A/B timing,
suspected-broadphase bugs). `PhysicsWorld.CountStale()` reports grid entries whose collider moved
since the last sync.

**Navmesh baking point-samples the world.** A wall thinner than `NavBakeSettings.CellSize` can fall
between two sample rays and be invisible to the bake (a 0.3 m wall at `CellSize` 0.4 m produced a
single maze-sized polygon). Keep `CellSize` below your thinnest wall.

**Not covered**: oriented boxes (still axis-aligned), continuous (swept) collision for fast
projectiles, a dynamic-object tree (dynamic colliders are a linear list — fine for dozens of
characters, not for thousands of bullets), multithreaded queries.

Gate: `dotnet run tools/check_physics_scale.cs` — identity with the linear scan (rays, overlaps,
ground heights, 1,920 controller moves, a moved door, a disabled door, bulk remove/re-add, a navmesh
bake) and ≥ 10× speedups. Demo: `dotnet run sketches/physics_scale_demo.cs -- --shot out.png`
(42×42 maze, 5,370 colliders, 40 walkers on a baked navmesh; `--maze 60` for ~11k).

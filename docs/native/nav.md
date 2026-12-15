# Streamed navigation for open worlds (`[wyrdmark-nav]`)

Engine package E9 of the WYRDMARK port (2026-11-26). Everything a simulation needs is in **BdvEngine.Core**
(`src/BdvEngine.Core/Navigation/Tiled/*`, namespace `BdvEngine.Navigation`): a dedicated server builds tiles, plans paths and
steers crowds exactly as a client does. The renderer half is one debug view (`src/BdvEngine/Navigation/NavDebugDraw.cs`).

| Piece | File | What |
|---|---|---|
| `NavWorld`, `NavWorldSettings`, `NavStats`, `NavCellGroup` | `Tiled/NavWorld.cs` | agent types, tiles per stream chunk built on the job graph, residency (a `StreamLayer` or `Request`), dirty tracking + incremental rebuilds, game links, area volumes, the thread-safe query entry points |
| `NavAgentType`, `NavArea`, `NavMedium`, `NavPolyRef`, `NavLinkDesc`, `NavAreaVolume`, `NavPathResult`, `NavQueryOptions` | `Tiled/NavTypes.cs` | the vocabulary |
| tile builder, `INavGeometrySource`, `NavRasterizer` | `Tiled/NavBuild.cs` | rasterise → walkable floors per type → connect → erode → areas → rectangles → edges → links (worker thread, pooled) |
| `NavTile` | `Tiled/NavTile.cs` | an immutable built tile of one type: rectangles, edges, column → polygon map, floor heights, links, components |
| query | `Tiled/NavQuery.cs` | fine A* across tiles, hierarchical A* over (tile, component), funnel, mesh raycast, nearest, reachability |
| `NavCrowd`, `NavCrowdAgent`, `NavCrowdParams` | `Tiled/NavCrowd.cs` | path corridors (parallel replans), ORCA with the mesh's walls as hard constraints, WYRDMARK's gait and stuck rule, link traversal |
| `Orca` (moved to Core) | `Navigation/Orca.cs` | + an allocation-free span solver with static constraints (`WallLine`) |
| `ShapeGeometry`, `ITriangleSink`, `PhysicsWorld3D.StaticChanged` | `Physics3D/Shapes.Geometry.cs` (+ small hooks in Shapes.cs, World.cs, Heightfield.cs) | what each collider IS in managed numbers (navigation rasterises it on workers) and the event that rebuilds tiles when static collision changes |
| `NavDebugDraw` | `src/BdvEngine/Navigation/NavDebugDraw.cs` | polygons by area, walls, portals, crossings, tile bounds, links, agents and paths |

Gate: `dotnet run -c Release tools/check_nav.cs` (Core only, CPU; `-- --only build,edit,crowd …`). Visual: `dotnet run -c Release
sketches/nav_world.cs -- --view oblique|top|gate|trench --shot out.png --frames 600` (WYRDMARK's own terrain from Wyrdmark.Sim
`WorldGen`, its exported pieces and creatures). The older `NavMesh` / `NavMeshBuilder` / `NavAgent` / `AvoidanceWorld` (one
baked level, MALLEUS's village grids) are unchanged.

## 1. Use

```csharp
using BdvEngine.Navigation;
var nav = new NavWorld(new NavWorldSettings { TileSize = 32, SeaLevel = 0 }) { Terrain = terrainData, Physics = physics };
int medium = nav.AddType(new NavAgentType { Name = "medium", Radius = 0.45f, Height = 2.3f, CellSize = 0.25f }).Index;
int troll  = nav.AddType(new NavAgentType { Name = "huge",   Radius = 1.4f,  Height = 4.6f, CellSize = 0.5f }).Index;
int fish   = nav.AddType(new NavAgentType { Name = "fish",   Radius = 0.45f, Height = 0.6f, CellSize = 0.5f, Medium = NavMedium.Water }).Index;
streamer.Add(nav.StreamLayer("nav", radius: 160));       // tiles follow the WorldStreamer (or nav.RequestArea(center, r) / Request(tx, tz))
// every tick, main / sim thread:
nav.Update();                                            // installs finished builds (O(1) swaps), schedules dirty tiles
// any thread (AI jobs):
nav.FindPath(medium, from, to, path);                    // NavPathResult: Points (link starts tagged), Corridor, Status
nav.FindNearest(medium, p, out var poly, out var onMesh);
nav.Raycast(medium, a, b, out var hit);                  // walk straight on the mesh? (charge, flee, shortcut)
nav.IsReachable(troll, a, b);                            // coarse graph only: microseconds
```

- **Tiles follow the stream chunks**: `TileSize` = the streamer's chunk (WYRDMARK: 32 m terrain chunks; a 64 m zone is 2 × 2
  tiles). A tile is built for every type at once, one rasterisation per cell size (`CellGroups`).
- **Inputs** (read on the worker): `TerrainData.HeightAt` at the cell centres (exact: the 1 m triangulation the renderer and the
  physics heightfields use; slope from the neighbours), every Physics3D static body overlapping the tile + margin in
  `Settings.PhysicsMask` (default `CollisionGroups.Static`: building pieces, trunks, rocks, location walls — terrain
  heightfields are left to `Terrain`), rasterised from `PhysicsShape.Geometry`, and `Sources` (`INavGeometrySource`: anything
  else). Water: `SeaLevel` or `WaterLevel(x, z)`.
- **Edits rebuild automatically**: `TerrainData.Edited` (dig / raise / level / smooth) and `PhysicsWorld3D.StaticChanged`
  (a static body created, removed, moved, reshaped, re-filtered; a heightfield edited) mark the tiles whose build reads the
  changed box (`Margin` included); `Update` schedules them at `RebuildPriority` (Normal), one build per tile at a time, the old
  tile in use until the new one is installed (paths never see a hole), an edit during a build rebuilds again.
- **Priorities / QoS**: first builds (requested tiles and the stream layer) run at `BuildPriority`, rebuilds at
  `RebuildPriority`, both Normal by default. The job graph runs High / Normal work at macOS QoS UserInitiated (performance
  cores) and Low at Utility (efficiency cores, the first work the OS starves when the machine is busy). Creature AI waits on
  these tiles, so they are not background work; `Low` is there for far prefetch layers.
  `MarkDirty(min, max)` for your own sources.
- **Game links** (`AddLink(NavLinkDesc.Make(a, b, NavLinkType.Door, flags: NavLinkFlags.Doors))`, `SetLinkEnabled`,
  `RemoveLink`): doors, ladders, teleporters, scripted jumps — no rebuild; the ends snap to each type's mesh at query time. A
  type may take a link when its `LinkFlags` (or the query's `NavQueryOptions.LinkFlags`) contain the link's flags: monsters
  do not open doors, villagers do (same mesh, two rulebooks).
- **Area volumes** (`AddArea(NavAreaVolume.Box(center, half, yaw, NavArea.Door))`): convex prisms stamping an area on the
  surface (door, road, hazard, game areas 16–63); `NavArea.Null` is a no-go volume, eroded around like a wall.
- **Costs**: `NavAgentType.AreaCost[area]` per metre (+∞ = never), `NavQueryOptions.ExcludeAreas` per query.

### Agent types (WYRDMARK's 87 creatures)

| type | radius | height | cell | creatures (Data/creatures.json) |
|---|---|---|---|---|
| small | 0.3 | 1.0 | 0.25 | chicks, hares, piglets, bloodticks, mosslings, embermites, cubs … |
| medium | 0.45 | 2.3 | 0.25 | wights, grimlings, barklings, frostwolves, harts, drowned, ashborn, hulder, skorn strawmen … |
| villager | 0.4 | 1.8 | 0.25 | the hero's size, with door rights (traders, followers) |
| large | 0.75 | 2.8 | 0.5 | vargmen, barkbrutes, barrow lords, frostbound jarls, berserkers, cindertooth … |
| huge | 1.4 | 4.6 | 0.5 | gloamtrolls, cairn golems, slagbrutes, mirehulks, woolhorns, rime elks, oozes … |
| boss | 3.4 | 12.5 | 1.0 | the eight Unwoven |
| fish / sea | 0.45 / 1.6 | 0.6 / 2.5 | 0.5 / 1.0 | fish, bloodleeches / sea wyrm, cinder eel (`Medium = Water`) |
| shore | 0.35 | 0.6 | 0.25 | shorelings (`Medium = Amphibious`) |

Flyers keep WYRDMARK's free steering (no mesh). `nav.TypeFor(radius, height, medium)` picks the smallest type a body fits.
The climb (0.45 m) and slope (52°) are WYRDMARK's character controller (`kernel/character.ts` autostep, max slope).

## 2. How a tile is built (worker thread, `NavBuild.cs`)

1. **Rasterise** the tile + a margin (erosion + 3 cells + cross-border jumps) into a solid span heightfield (5 cm steps):
   terrain columns (solid from below to the height at the cell centre), collider triangles clipped row by row and column by
   column (Recast's method), game sources. Spans merge order-independently (the merged top keeps the walkability of the
   surface on top) — tiles are deterministic (bodies sorted by id).
2. **Floors per type**: span tops flatter than the slope limit, low obstacles within the climb above a walkable floor (steps,
   curbs, logs), headroom ≥ the type's height to the next solid span, water: land types wade to `MaxWadeDepth`
   (`NavArea.Shallow`), swimmers get a swim plane at the surface where the water is at least `MinSwimDepth` deep.
3. **Connect** 4-neighbours within the climb and with a shared gap ≥ the height.
4. **Erode** by the radius with a chamfer (2-3) distance field from every boundary (a wall, a ledge, a drop, a no-go volume,
   the edge of the water for a fish): a path keeps the body's width from them.
5. **Areas**: door / road / hazard volumes.
6. **Rectangles**: maximal rectangles of connected spans of one area (rows grow right while each cell connects to the last,
   rows below join while every cell connects up and left) — sloped ground stays ONE polygon as long as every neighbouring
   pair is walkable and within the climb (no height-tolerance staircases); multi-level columns (a deck over the ground) give
   different polygons. Column → polygon map + floor heights (half floats) for O(1) point queries.
7. **Edges**: each rectangle side split into portals (neighbour polygon), crossings into the neighbour tile (the margin cell
   is connected and walkable — both tiles see the same geometry, so their border edges match exactly) and walls; connected
   components (union-find over portals); **auto links**: from wall edges, probe outward for the first level landing within
   `JumpDistance` (a jump, up to `JumpUp` higher) and the first lower one within reach (a drop, ≤ `DropHeight`), the air
   between the ends free of solid spans across the body's width (no links through walls or through gaps narrower than the
   creature), a jump only over a real hole in the floor (never across a strip that is merely eroded next to a wall end or a
   trunk), at most two per polygon pair.

## 3. Queries (any thread, 0 B once warm)

- One scratch per thread (`[ThreadStatic]`); tiles are immutable and swapped atomically, so AI jobs query while tiles rebuild.
  A `NavPolyRef` carries the tile's build stamp: a stale reference is detected, never followed.
- **Fine A***: rectangles, portals (cost = distance × the area's cost), crossings resolved by matching the two tiles' sorted
  border edges (height-checked: a bridge's crossing never joins the ground's), auto links (one way), game links (both ways
  when bidirectional). Heuristic: distance × the type's cheapest area (admissible).
- **Hierarchical** (ends ≥ `HierarchicalTiles` apart, or forced): A* over (tile, component) nodes — edges from border matches
  and links — then the fine search restricted to the coarse corridor's tiles and their neighbours. Unreachable goals are
  refused by the coarse graph (it explores components, not polygons); a goal in no loaded tile gives a partial path towards it.
- **Partial paths**: the reachable polygon nearest the goal (`Status = Partial`) — what WYRDMARK's creatures do (walk to the
  wall, then smash it); `NavCrowd` waits at a partial end and replans (tiles stream in, a wall is demolished, a trench is dug).
- **Funnel** (simple stupid funnel) per walkable run, split at links; link starts are tagged on the points.

## 4. Crowds (`NavCrowd`, Core)

```csharp
var crowd = new NavCrowd(nav);
int id = crowd.Add(spawn, yaw, NavCrowdParams.For(nav.Types[type], speed: def.run, turnDegrees: def.turn, radius: def.radius, height: def.height));
crowd.SetTarget(id, target); crowd.SetSpeed(id, def.walk); crowd.Stop(id);
// per sim tick
crowd.SetPosition(id, character.Position);          // after the physics step
crowd.Update(dt);                                   // replans in parallel, steering in parallel (deterministic: see below)
var a = crowd[id];
if (a.State == NavAgentState.OnLink) character.Teleport(a.LinkPosition, resetVelocity: false);
else if (a.Landed) character.Teleport(a.LinkTo, resetVelocity: false);
else character.Move(a.Wish, a.WantsHop && character.Grounded ? 6 : 0);
if (a.Blocked) { /* TS: hunting + melee + a piece ahead → attack the piece */ }
```

- **Steering**: the next corner (a reached link start begins the traversal); ORCA among neighbours (a hashed grid, nearest 10
  within `NeighbourDistance`) with the mesh's walls near the agent (polygon edges without a neighbour, rescanned every 0.3 s
  or 0.5 m) as **hard, one-sided** half-plane constraints (the centre stays on the walkable surface; an agent the crowd pushed
  into the eroded band is free to come back, never pinned outside; only agent constraints are relaxed when a crowd presses
  in); neighbours that stand still and do not yield get RVO2's short obstacle horizon (`StaticHorizon` 0.5 s: slide round a
  parked creature instead of stopping early); golden-angle symmetry breaking (deterministic by id).
- **Arrived agents keep avoiding** (RVO2 / DetourCrowd): an agent at its goal steps aside for agents walking past (ORCA with
  "stay here" as the preferred velocity, a slow shuffle) and drifts back; alone it stands still. Idle / scripted / non-
  `Reciprocal` agents are posts the others go round entirely.
- **WYRDMARK's gait, kept**: the solved velocity sets the WANTED heading; the yaw turns toward it at `TurnRate` (`def.turn`),
  and the agent moves along its facing at speed × max(0, cos(want − yaw)) (`creature.ts steer`), slowing inside 0.8 m of the
  target (speed × d / 0.8). `TurnThenMove = false` moves along the solved velocity directly.
- **WYRDMARK's stuck rule, kept**: moved < 20 % of speed × dt for 0.8 s → a ±1.2 rad sidestep decaying at 1.5/s, `WantsHop`
  (TS `vel.y = 6`), `Blocked` (the game decides: smash a piece), and a replan. Not while a creature turns in place towards its
  heading with nobody pressing on it (a sidestep mid-turn re-aims a slow-turning troll and it never finishes the turn); in a
  press of bodies the sidestep is what unjams the crowd, as in TS.
- **Replans**: new / moved target, a corridor tile rebuilt (stamps), partial paths every 0.75 s, after a teleport, when stuck;
  at most `MaxReplansPerUpdate` (24) per update. They run on the job workers **between** updates (`AsyncReplans`, default):
  scheduled at the end of one update with the inputs captured then, installed at the start of the next — the main thread
  does not wait for path queries (a raid at a closed base has 24 unreachable-goal queries of ~2 ms each in flight; they finish
  while the game steps physics and renders). A retargeted / stopped / removed agent drops its stale result. Optionally
  `ReplanBudgetMs` plans the count from the measured query cost (timing-dependent results).
- **Determinism**: on a given navmesh a crowd steps identically on every run and any worker count (snapshots, fixed order,
  fixed replan count; the gate runs 200 Jolt characters twice: identical). Tile rebuilds install on the tick their worker
  finishes — call `nav.BuildNow()` after an edit where a reproducible tick matters (the gate does; a server need not).
- **Lifetime**: dispose the `NavWorld` (it waits for its running builds) and `Clear()` a `WorldStreamer` hosting its layer
  before disposing the `PhysicsWorld3D` they read.
- `Integrate = true` moves agents on the mesh itself (benches, servers far from players).

## 5. Debug view

```csharp
var debug = new NavDebugDraw(world, nav, type, crowd);   // BdvEngine; debug.Update() every frame
```
Polygons tinted by area (blue ground, cyan shallows, deep blue water, orange doors), each rectangle its own shade; walls red,
crossings into the next tile yellow, portals faint white, tile bounds grey; jump links magenta, drops orange, game links cyan
(grey when disabled); agents as body circles (green walking, orange immobile, magenta on a link, blue arrived) with their
facing and the path being walked. Rebuilt when a tile is installed.

## 6. Measured (Apple M4, 10 cores, shared with other agents' builds and games — ranges)

`tools/check_nav.cs` (Release, CPU), 2026-11-26/27. Work is measured as **CPU time of the thread that does it**
(`ThreadCpu.Ms()`: clock_gettime CLOCK_THREAD_CPUTIME_ID / GetThreadTimes) — on a machine shared by 5–20 agents wall time
stretches 2–5× (at load 16 a tile group: 18.9 ms CPU, 47 ms wall), CPU time barely moves; latencies stay wall time and are
reported, and the gate checks the latency navigation itself adds (a finished rebuild is installed by the next `Update`).

| | |
|---|---|
| tile build, 32 m, per cell-size group on one worker (rasterise + every type of the group) | 0.25 m cells (4 types): 6–64 ms, median 8–28; 0.5 m (3 types): 1.2–59, median 2–9; 1 m (2 types): 0.3–52, median 0.8–3.5 (the p95 is the first tiles, while the terrain chunks generate; the medians triple under the machine's load peaks — load average 8–10 during the later runs) |
| rasterisation share | median 1–3 ms (terrain columns + colliders) |
| 16 tiles × 9 types (3 groups), a walled base + 24 trunks | 59–120 ms wall on 9 workers; 1 614 polygons, 5.3 MB, no auto links (none is a real jump there; the first version made 958 spurious ones across eroded strips — fixed: a jump needs a hole in the floor) |
| memory | ~330 KB per 32 m tile for 9 types (column map + half-float floors dominate at 0.25 m) |
| dig a trench (44 brush strokes) → navigable | 2 of 36 resident tiles rebuilt, installed 19–48 ms after the edit (the workers' build time; 1–3 frames at 60 Hz); main thread 23–75 µs per `Update` |
| build / demolish 3 stone walls | 2 tiles rebuilt; route closes, reopens |
| path query, ~140 m in a forest + walled base | 32–57 µs serial; 10 000 in parallel on 10 threads: 1.5–4.9 µs each (wall); parallel == serial bit for bit; 0 B |
| 1.2 km path over 160 tiles | flat 148 nodes **35 µs**; hierarchical 111 + 38 coarse nodes 106 µs (same 1 200 m). Flat A* over big rectangles is already cheap on open hills; the coarse pass pays off in dense bases / forests and for unreachable goals. (Before edges stored their owner polygon: 0.4–1.1 ms.) |
| unreachable goal (an island behind a dug moat), 160 tiles loaded | `IsReachable` 180–360 µs; `FindPath` → partial 1.2–4.1 ms |
| `WorldStreamer` layer, focus travelling 400 m at 10 m/s (radius 80 m) | ≤ 40 tiles resident, 104 tiles built on the way, 69/69 paths around the focus complete, 0 stale tiles; main thread (streamer + `nav.Update`) median 0.00 ms, p95 0.01–0.02 ms, max 2.5–2.9 ms |
| 200 creatures (Jolt characters, 8 kinds in 4 classes) round a walled base, through a trench dug while they walk | 200/200 arrive (half by 60–62 s, 90 % by 86–100 s, all by 125–147 s of game time), longest stuck (immobile with the way clear) 0.6–1.6 s, longest wait queuing in the crowd 1.4–3.2 s; crowd update on the main thread median 0.04–0.18 ms, p95 0.13–0.40 ms, single-frame maxima 3–67 ms while the machine ran other agents' builds (the steering's parallel-for waiting for workers the OS gave to other processes) (with the replans inside the update instead, the worst update was 20–45 ms: 24 unreachable-goal queries before the trench is dug); waiting for the asynchronous replans p95 0.00 ms, max 0.04 ms; 0 B per update; identical results run to run; Jolt step median 0.5–1.8 ms |

**Against WYRDMARK in Chrome** (`src/qa/tools/perf.mjs`, 200 hunting creatures of the same roster around the player in
Hearthmeads, 150 steps at 30 Hz, `tools/baselines/wyrdmark/nav_steer.js`): the TS creature's `steer` costs **8.4 µs per call** (176
calls per frame: 1.47 ms), `think` 54 µs (1.1 ms per frame), the KCC move 201 µs (39 ms per frame), a whole creature update
268 µs (53.5 ms per frame for 200); the tick 87 ms. TS has no pathfinding: `steer` is a direct heading + one look-ahead height +
one ray, and creatures get stuck on buildings and cliffs (the hop / sidestep rule). Natively the whole crowd — corridors,
replans on the job workers, ORCA with the mesh's walls, the TS gait — costs **0.2–0.75 µs per creature on the main thread**
(0.04–0.15 ms per update for 200, steering spread over the workers) plus 30–40 µs per replanned path on a worker; the
Jolt characters 0.5–1.6 ms for all 200 (Physics3D doc: 6–19 µs each vs Rapier's 114 µs).

Visual: `sketches/nav_world.cs` on WYRDMARK's own terrain (WorldGen 1234, the Hearthmeads start): 64 tiles × 4 types built
in the loader, 1 291 polygons, 10.5 MB; the trench rebuild latency 16 ms; 160 exported creatures steered at 0.05–0.17 ms per update.

## 7. Gaps and next steps

- **Rectangles, not general convex polygons**: the decomposition is exact and connectivity-preserving (sloped ground stays one
  polygon), but a diagonal wall becomes a staircase of rectangles at cell resolution (more polygons than a Recast contour
  build; paths stay straight — the funnel works on portals). Contour simplification + convex partition would cut polygon
  counts near diagonal walls; not needed for WYRDMARK's 90°-snapped building pieces.
- **Hierarchical paths** are not faster than flat ones on open terrain (big rectangles make flat A* cheap); they bound
  searches in dense bases / forests and refuse unreachable goals early. A per-tile precomputed component graph (instead of
  matching border edges at query time) would make the coarse pass 3–5× cheaper.
- **Off-mesh links** are one-way per direction (a jump both ways is two links, both generated). Auto links reach at most
  1.5 m into the neighbour tile (the build margin).
- **Moving obstacles** (ships at a dock, rolling logs, carts) are not carved: the crowd avoids agents, Physics3D resolves the
  rest. A dynamic-obstacle layer (DetourTileCache-style) is a later step if the game needs it.
- **Doors**: the game owns the door's state (`SetLinkEnabled`) and its collider; a door leaf in `CollisionGroups.Static` closes
  the doorway in the mesh (use a link through it), a kinematic leaf does not (then use a `NavArea.Door` volume so monsters
  without door rights path round).
- The crowd's `Blocked` / `WantsHop` are signals; smashing a piece (TS raid behaviour) is the game's rule.
- Flyers keep free steering (no 3D navigation volume).

## 8. What the WYRDMARK port calls

**Wyrdmark.Sim** (kernel P1 + the fauna modules; everything is in BdvEngine.Core, so the dedicated server runs it too):

```csharp
// world setup (kernel): one NavWorld per world, on the engine TerrainData (WorldGen behind ITerrainProvider) and the Jolt world
Nav = new NavWorld(new NavWorldSettings { TileSize = 32, SeaLevel = (float)WorldGen.Sea }) { Terrain = terrainData, Physics = physics };
// classes from Data/creatures.json (radius / height cover all 74 walking and swimming creatures; flyers keep free steering)
small  = Nav.AddType(new NavAgentType { Name = "small",  Radius = 0.3f,  Height = 1.0f,  CellSize = 0.25f, JumpUp = 0.5f });
medium = Nav.AddType(new NavAgentType { Name = "medium", Radius = 0.45f, Height = 2.3f,  CellSize = 0.25f });
npc    = Nav.AddType(new NavAgentType { Name = "villager", Radius = 0.4f, Height = 1.8f, CellSize = 0.25f, LinkFlags = NavLinkFlags.All, Selectable = false });
large  = Nav.AddType(new NavAgentType { Name = "large",  Radius = 0.75f, Height = 2.8f,  CellSize = 0.5f });
huge   = Nav.AddType(new NavAgentType { Name = "huge",   Radius = 1.4f,  Height = 4.6f,  CellSize = 0.5f, JumpDistance = 1.5f, JumpUp = 0.6f });
boss   = Nav.AddType(new NavAgentType { Name = "boss",   Radius = 3.4f,  Height = 12.5f, CellSize = 1f, AutoLinks = false });
fish   = Nav.AddType(new NavAgentType { Name = "fish",   Radius = 0.45f, Height = 0.6f,  CellSize = 0.5f, Medium = NavMedium.Water, AutoLinks = false });
sea    = Nav.AddType(new NavAgentType { Name = "sea",    Radius = 1.6f,  Height = 2.5f,  CellSize = 1f,   Medium = NavMedium.Water, AutoLinks = false });
shore  = Nav.AddType(new NavAgentType { Name = "shore",  Radius = 0.35f, Height = 0.6f,  CellSize = 0.25f, Medium = NavMedium.Amphibious, MaxWadeDepth = 40 });
shore.AreaCost[NavArea.Shallow] = 1;
// per creature: MaxWadeDepth = def.maxDepth (TS default 1.2) where it differs — or a class per depth group
streamer.Add(Nav.StreamLayer("nav", radius: 160));      // the sim's WorldStreamer (server: one focus per player)
Crowd = new NavCrowd(Nav);
// spawn: id = Crowd.Add(pos, rec.r, NavCrowdParams.For(Nav.Types[Nav.TypeFor(def.radius * scale, def.height * scale)], def.walk, def.turn, def.radius, def.height))
// think (TS creature.think): Crowd.SetTarget(id, wanderTo | target.pos | lastSeen | home | flee point); Crowd.SetSpeed(id, def.walk | def.run)
//   arrival radii as TS: StopDistance 1.5 (wander), 2 (search), 3 (return); keepDist creatures steer away themselves
// tick (30 Hz, fixed): Crowd.SetPosition(id, character.Position) → Crowd.Update(dt) → character.Move(a.Wish, a.WantsHop && grounded ? 6 : 0)
//   a.Blocked while hunting with a melee attack → the TS rule: ray ahead for a piece → attack it (raids break walls)
//   a.State == OnLink → character.Teleport(a.LinkPosition) (or the rig's jump clip); a.Landed → Teleport(a.LinkTo)
Nav.Update();                                            // every tick, after the edits of the tick
// building (building module): door pieces → Nav.AddLink(NavLinkDesc.Make(outside, inside, NavLinkType.Door, flags: NavLinkFlags.Doors));
//   SetLinkEnabled(h, !locked); pieces are Physics3D static bodies in CollisionGroups.Static → tiles rebuild by themselves
// AI line-of-walk: Nav.Raycast(type, from, to, out hit); reachability before committing to a hunt: Nav.IsReachable(type, a, b)
// shutdown: Crowd (nothing), streamer.Clear(), Nav.Dispose(), then the PhysicsWorld3D
```

**Wyrdmark** (game, view half): `new NavDebugDraw(world, Nav, type, Crowd)` behind a dev view / the editor's nav overlay
(`--view nav`), `debug.Update()` per frame. Nothing else: navigation is simulation.

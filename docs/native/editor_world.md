# Open-world editor tools (`[wyrdmark-editor]`)

Engine package E10 of the WYRDMARK port (wave 2, 2026-11-26). BdvEditor gets the panels an open-world game needs: a **World
Map**, debug views of the engine's world systems (**Streaming**, **Physics 3D**, **Navigation**, **Instancing**) with
viewport overlays, a **Gallery** of the game's content, and **Data Tables** workflows for typed JSON tables (live edits into
the running simulation, validation against the C# records, a diff against a reference export). Everything is generic: a game
teaches the editor its world through small provider classes; a game without them still gets every panel through fallbacks.
WYRDMARK is the first user (`src/Examples/Wyrdmark/EditorExt/WyrdmarkEditor.cs`); MALLEUS opens every panel with no code.

| Piece | File | What |
|---|---|---|
| contracts | `src/BdvEngine/Editor/World/WorldContracts.cs` | `IWorldMapProvider`, `IAssetGallerySource`, `IDataTableSource`, `IWorldDebugSource` (+ `WorldMapPin`, `GalleryItem`, `WorldMapBounds`) |
| shared state | `World/WorldEditor.cs`, `World/EditorShell.World.cs` | provider discovery in the game's assemblies, the overlays, the scene's world components, ground height, teleport, "stream from the editor camera" |
| debug lines | `World/EditorDebugLines.cs` + `EditorOverlays.DrawLines` | world-space lines (boxes, draped rectangles, rings, capsules, arrows) + labels; one GPU pass after the game, depth-tested with a faint ghost behind the scene |
| panels | `World/{WorldMapPanel,StreamingPanel,PhysicsPanel,NavigationPanel,InstancingPanel,GalleryPanel}.cs` | the panels (View menu), each with its HTTP route |
| data | `Editor/Data/DataCompare.cs` + `DataFile`/`DataApply`/`DataTablesPanel` | the C# round trip, the reference diff, the source-aware live apply |
| engine accessors | `3d/InstancePool.cs`, `Terrain/TerrainComponent.cs`, `BdvEngine.Core/World/Streaming/ChunkStore.cs`, `Core/Sketch.cs` | `InstancePool.ChunkSlotCount / TryGetChunkInfo / ChunkPrototypes`, `TerrainComponent.VisitTiles`, `ChunkStore.OpenStores / IsDisposed`, `Sketch.UserAssemblyOf` (read-only views for tools) |
| rig | `tools/EditorWorldRig/` | ENGINE TEST RIG: WYRDMARK's real worldgen + exported veg on the engine terrain / streamer / pool / Jolt / nav / store; placeholder walls, crates, characters |
| gate | `tools/check_editor_world.cs` | WYRDMARK, MALLEUS, the rig on WebGPU and on GL |
| plain-run API | `Core/Engine.cs` + `Web/WebStatus.cs` | `BDV_STATUS_PORT=N` in a plain run (no live host): the in-process editor's `/editor/*`, `/eval`, `/status` on localhost:N |

```bash
tools/bdv-editor src/Examples/Wyrdmark -- --quick gloam --seed 1234     # View ▸ World Map / Streaming / … / Gallery / Data Tables
tools/bdv-editor tools/EditorWorldRig -- --seed 1234 --biome gloam      # every system with real numbers (engine test rig)
~/dev/bdv-mal/tools/onelock.sh build dotnet build tools/Live -c Release
~/dev/bdv-mal/tools/onelock.sh build dotnet build src/Examples/Malleus/Malleus.csproj -c Release   # the gate runs MALLEUS's own build
~/dev/bdv-mal/tools/onelock.sh game dotnet run tools/check_editor_world.cs -- [--only wyrdmark,malleus,rig,rig-gl] [--ts-export]
BDV_STATUS_PORT=5342 src/Examples/Malleus/bin/Release/net10.0/Malleus --editor --quick church   # any game's own build + its editor API
```

The gate sets each phase's backend explicitly (`BDV_BACKEND`): GateKit exports `BDV_BACKEND=gl` to every child unless
`BDV_GATE_BACKEND=webgpu`, so a gate that starts editor hosts must say which backend it means. MALLEUS opens through its own
Release build with the in-process editor (`--editor`) and `BDV_STATUS_PORT`: in this snapshot the live host compiles the
`Malleus.Sim` sources into the game's assembly (`Target.cs` `[wyrdmark-kernel]`) and two `internal` types named `AO3` collide;
port-kernel's change (sibling libraries as their own assembly) removes that.

## 1. The panels

All of them are in **View**; World Map and Gallery dock next to the Viewport, the debug panels next to the Console. The
viewport toolbar gets a **Debug** menu (when any overlay exists): every overlay with its line count and cost, the overlay
radius, **x-ray** (draw the hidden lines at full strength) and **stream from the editor camera**.

- **World Map** — the whole world as a raster: the game's (`IWorldMapProvider.Raster`, rendered on a worker, cached in
  `~/.bdv-editor/maps` by project, provider, layer, size and `RasterKey`) or, without a provider, a **top-down capture of the
  live scene** over what exists (a terrain's bounds, the streamers' chunks, else 2–98 % of the drawn nodes). Pins: the
  provider's, or every item of the Game panel's lists that has a position. Overlays on the map: pins (by category, toggle and
  search in the list), streaming chunks by phase with each focus's radii, terrain CDLOD tiles by level, physics heightfield
  chunks and characters, instance-pool chunks, chunk-store saves, the game camera, the editor camera and the player.
  Wheel zooms at the cursor, drag pans, hover shows `(x, z) · Describe(x, z)` and the pin. **Click teleports the editor
  camera** (it looks down at the spot from 60 m, on the provider's ground height); **Shift+click teleports the player**
  (`TeleportPlayer`; a game without a player falls back to the camera); right-click: both, "point the game's camera here"
  (the Game panel extension's `Focus(Vector3)`), copy coordinates. Double-click a pin to teleport there.
- **Streaming** — every `WorldStreamer` (`WorldStreamer.All`): main-thread ms per frame against its budget (graph, p95,
  max, over-budget frames, scans, foci incl. the editor camera), the budget as a slider; one row per layer: enabled, chunk
  size, radius, LODs, shown / wanted, the pipeline as a stacked bar (ready, uploading, building, prepared, preparing,
  queued, releasing), prepare (worker) and build (main) ms avg / max, live slots / peak / payloads, totals, faults. Select a
  layer for its live tweaks (radius, hysteresis, prefetch, view weight, in-flight limit, invalidate around the eye) and a
  **chunk map** around focus 0 (click = teleport). Then `GpuUploads` (graph, queued bytes, budget), the job graph, every
  open `ChunkStore` (folder, layout, stored chunks and sections, size on disk, dirty regions, last save, corrupt / migrated,
  Save now), every `TerrainComponent` (draws, tiles, main-thread ms, per-level quadrants, debug view, freeze LOD, cull, LOD
  ratio, which camera drives it), and game sources (`IWorldDebugSource` "streaming"). Overlays **Stream chunks** (every
  chunk within the radius draped over the ground, coloured by phase, coarser LODs bluer; the radius rings of the foci) and
  **Terrain tiles** (CDLOD tiles by level, in flight yellow).
- **Physics 3D** — every `PhysicsWorld3D`: step ms (characters, solver, buoyancy, events), settings, the body census by
  motion and collision group (twice a second over the body records), awake bodies, joints, contact events, queries, the
  characters (position, ground / air / swim, mode, speed, water depth; click inspects, double-click frames). **Ray probe**:
  click in the viewport → a ray from the camera into every world (body, shape, groups, point, normal, distance, user data;
  the owner is inspected). Overlay **Physics bodies**: a broadphase query around the eye; moving bodies as their oriented
  local box at the body's pose, statics as bounds (blue-grey; toggle), kinematic cyan, dynamic orange (asleep brown),
  sensors green; heightfield chunks as grids sampled from the collision data (denser near the eye); characters as capsules
  (green grounded, yellow airborne, blue swimming) with velocity and ground normal; the last step's contacts as red crosses
  with their normal scaled by the impact speed.
- **Navigation** — every `NavMesh` the scene's `NavAgent`s use (polys, walkable area, portals, islands, links by kind), the
  agents (state, path progress, radius, speed; click selects), the ORCA settings live, **Path probe** (two clicks → the
  path, its corners, length, links and query time), and game / package sources (`IWorldDebugSource` "nav" — the tiled nav
  of E9 plugs in here). Overlay **Nav mesh**: poly outlines (optional cell grid), portals, off-mesh links as arcs (one-way
  arrows), agents' radii and remaining paths, the probe path.
- **Instancing** — every `InstancePool`: prepare ms (graph), storage (instances, chunks, pages, prototypes, data floats),
  geometry (draw groups, entries, lists), the last render (views, capacity, colour + shadow draws, CPU-path entries); LOD
  scale, visible, local-light shadows; the caster rules per cascade / sun box / local lights, editable; prototypes with
  their live instance counts, levels (distance, shadow flag, parts), crossfade band and a visibility toggle. **GPU vs CPU
  check** (the pool diagnostics: visible lists of every view compared instance for instance) and **cull on the CPU**.
  Overlay **Instance chunks**: chunk boxes (brighter = denser) and the selected prototype's LOD rings (± band) around the eye.
- **Gallery** — the game's content as cards (`IAssetGallerySource`; without one: the project's GLB/glTF files by folder):
  categories with counts, search, tile size, thumbnails from the Assets panel's pipeline (frame-sliced, cached by content),
  a detail pane (big thumbnail, facts, the C# snippet, show / copy the file, inspect the def). Drag a card into the
  viewport, double-click or **Spawn** to put it at the view centre: the source's own spawn (`Spawn` → the game's object), else
  the editor instances the model file (one undo step).
- **Data Tables** (existing panel, extended) — files of an `IDataTableSource` are typed by its `FileType` (else by the
  key-matching guess over every game assembly, the `*.Sim` library included); an edit is written into the source's
  `LiveRoot` object in place (the registry's def), rows added / removed go through `Reload`. Two chips in the toolbar:
  **round trip** (the file read into its C# type with the game's `JsonOptions` and written back: keys no member keeps,
  values a type changes; click for the list) and **≠ reference: N** (the diff against the source's `ReferenceFile` or a
  folder set over HTTP: rows matched by id, then field by field; the list shows ours vs the reference with **take** per
  value, one undo step, applied to the game). **Refresh reference** runs the source's `RefreshReference` on a worker
  (WYRDMARK: the TS game's export).

### Stream from the editor camera

While it is on and the editor camera is the view, the camera is an extra focus of every `WorldStreamer` (added after the
game's focus 0, updated every frame with its forward and velocity; a teleport rescans) and the LOD camera of every
`TerrainComponent` — flying the editor camera (or teleporting it from the map) loads the world around it. Off, or back to
the game camera: the focus is removed and the terrains get their camera back.

## 2. What a game supplies

Classes with a public parameterless constructor anywhere in the game's assemblies (convention `<Game>/EditorExt/`); the
editor makes one of each when it opens the project. Every member has a default but the first few of each.

```csharp
public sealed class MyMap : IWorldMapProvider
{
    public string Name => "My World";
    public WorldMapBounds Bounds => new(-5000, -5000, 5000, 5000);       // +X right, −Z (north) up
    public byte[] Raster(string layer, int size) => Mapgen.Rgba(size);    // RGBA8, row 0 = MinZ; worker thread
    public string RasterKey => $"{World.Seed}";                          // re-rasterize when it changes
    public IEnumerable<WorldMapPin> Pins() => World.Places.Select(p => new WorldMapPin(p.Id, p.Name, p.X, p.Z, p.Kind, Target: p));
    public string? Describe(double x, double z) => $"{World.BiomeAt(x, z)} · {World.Height(x, z):0} m";   // any thread
    public double? HeightAt(double x, double z) => World.Height(x, z);
    public Vector3? Player => World.Player?.Pos;
    public bool TeleportPlayer(Vector3 to) { if (World.Player is not { } p) return false; p.Teleport(to); return true; }
}
public sealed class MyGallery : IAssetGallerySource
{
    public string Name => "My content";
    public IReadOnlyList<string> Categories => ["pieces", "creatures"];
    public IEnumerable<GalleryItem> Items(string category) => Pack.Entries(category).Select(e => new GalleryItem(e.Id, category, e.Glb, Facts: e.Facts));
    public bool Spawn(GalleryItem item, Vector3 at) => Game.Spawn(item.Category, item.Id, at) != null;
}
public sealed class MyData : IDataTableSource
{
    public string Name => "My data";
    public IEnumerable<string> Folders => [Paths.Data];
    public Type? FileType(string file) => Tables.TypeOf(file);
    public object? LiveRoot(string file, string key) => Tables.Live(file, key);   // the registry list the rows went into
    public string? Reload(string file) { Tables.Load(file); return "reloaded"; }
    public JsonSerializerOptions? JsonOptions => MyJson.Opts;
    public string? ReferenceFile(string file) => Path.Combine(RefDir, Path.GetFileName(file));
}
public sealed class MyCrowd : IWorldDebugSource                         // any system's own debug view
{
    public string Name => "crowd"; public string Category => "nav";      // streaming | physics | nav | instancing
    public IEnumerable<(string, string)> Stats() { yield return ("agents", $"{Crowd.Count}"); }
    public void Draw(EditorDebugLines lines, Vector3 eye, float radius) { foreach (var a in Crowd.Near(eye, radius)) lines.Circle(a.Pos, a.Radius, new(1, 0.5f, 0.2f, 1)); }
}
```

Without them: the map is a top-down capture of the scene (pins from the Game panel's lists), the gallery lists the
project's models, Data Tables types files by matching classes and applies edits through the loader's static members
(docs/EDITOR_ASSETS.md), and the debug panels show the engine systems they find (`WorldStreamer.All`, the physics worlds,
the scene's `InstancePool` / `TerrainComponent` / `NavAgent` components, `ChunkStore.OpenStores`).

The editor finds providers in: the game's assembly (a sketch's own compiled file for a sketch), a standard project's
scripts, and every loaded library they reference that builds on the engine — so a split game's `*.Sim` library works whether
the live host compiles it into the game (today) or as its own assembly (port-kernel's `Target.cs` change).

## 3. WYRDMARK (`src/Examples/Wyrdmark/EditorExt/WyrdmarkEditor.cs`, new file, editor-only)

- `WyrdmarkWorldMap`: bounds ±10 800 m (mapgen.ts's square); layers **Biomes** (`WorldMap.Rgba` of the created world's
  generator: the TS architect's colours, sea depth, lava, rivers, the void) and **Relief**; pins = the 727 placed locations
  (category = boss altars / dungeons / unique / first biome; the `PlacedLocation` is inspected on click) + the spawn;
  `Describe` = biome (+ blend), height, river / lava / forest; `HeightAt` = `TerrainQuery.HeightAt` (≥ 0: the sea);
  `TeleportPlayer` = `Api.Teleport(Api.Player())` (P0: no player → the editor camera).
- `WyrdmarkGallery`: every manifest of `port-assets` (pieces 241, creatures 87, veg 106, items 513, props 186, projectiles
  48, ships 4, dungeons 8, hero 2) with facts from the manifests (tris, vertices, size, materials, LOD distances, builds,
  clips, rig, bones, parts, rooms); spawn = `SvcView.Assets.Instantiate(kind, id)` once the asset service is live (P1 / E11),
  until then the raw GLB ("raw export, neutral material").
- `WyrdmarkData`: `Data/*.json` typed by `DataTables.Files`; live roots = the registries (`Reg.Items.All()` …, `Reg.Spawns`,
  the kernel constants' members); reload = the file's rows re-applied to the registries; JSON options = `WJson.Opts`;
  reference = `~/Library/Application Support/Wyrdmark/editor/ts-export/` written by **Refresh reference**
  (`node scripts/port/export-data.mjs --out=…` against the running TS dev server on :5265).
- `WyrdmarkEditor` (Game panel): status (seed, locations, modules, services live, sim time), the placed locations list,
  **Teleport to biome** (TS `findBiome`).

**For P1 / the kernel:** keep these classes compiling (they read `WorldState`, `Reg`, `DataTables`, `Api`, `SvcView.Assets`);
when the player exists `TeleportPlayer` and `Player` work as they are; when streaming lands, the panels show the game's
`WorldStreamer` / `TerrainComponent` / `InstancePool` / `PhysicsWorld3D` with no code; add an `IWorldDebugSource` for game
systems the engine cannot see (the record mirror, zone authority, the spawner).

## 4. HTTP

```bash
E=localhost:5330/editor
curl "$E/world"                                  # providers found, overlays (lines, ms), radius, x-ray, stream-from-camera
curl "$E/world/overlay?name=streaming&on=1"      # streaming | terrain | physics | nav | instancing | all
curl "$E/world/panels"                           # every plugin panel: open, draws, last error
curl "$E/worldmap"                               # provider, bounds, layers, raster state (σ), pins per category, view
curl "$E/worldmap/raster?layer=Biomes&size=1024&out=/abs/map.png"   curl "$E/worldmap/pins?filter=altar&limit=20"
curl "$E/worldmap/teleport?x=-3200&z=2600&player=1"   curl "$E/worldmap/teleport?pin=loomstones%230"   curl "$E/worldmap/describe?x=0&z=0"
curl "$E/streaming"   "$E/streaming/set?layer=veg.zones&radius=800"   "$E/streaming/focus?on=1"   "$E/streaming/chunks?layer=physics.hf"   "$E/streaming/stores"   "$E/streaming/terrain?debug=1"
curl "$E/physics3d"   "$E/physics3d/ray?x=800&y=500"   "$E/physics3d/rayworld?ox=0&oy=100&oz=0&dx=0&dy=-1&dz=0"
curl "$E/nav"   "$E/nav/path?ax=&ay=&az=&bx=&by=&bz="   "$E/nav/avoidance?distance=6"
curl "$E/instancing"   "$E/instancing/check"   "$E/instancing/set?lodScale=0.7&cpu=1"
curl "$E/gallery?wait=1"   "$E/gallery/items?category=creatures&filter=troll"   "$E/gallery/thumb?category=veg&id=birch"   "$E/gallery/spawn?category=pieces&id=wood_wall_2x2"
curl "$E/data/roundtrip?file=Data/items.json"   "$E/data/diff?file=Data/items.json"   "$E/data/take?file=…&path=items[axe_flint].dmg.slash"   "$E/data/reference?dir=/abs/ref|clear=1|refresh=1"
```

## 5. How it is built (and what it costs)

- **Debug lines** are one dynamic vertex buffer (position + colour, 28 B per vertex, grown, never shrunk) drawn after the
  game into the viewport's framebuffer: with the scene's depth when the frame has no post stack (visible parts at full
  alpha, hidden parts as a 22 % ghost through `DepthFunction.Greater`), else without depth. The same GL-style calls run on
  WebGPU (RhiGl) and OpenGL. Capped at 600 000 vertices per frame (dropped lines are counted in the Debug menu). Labels
  (≤ 300) are ImGui text over the picture. Overlays collect only while they are on, only within the radius.
- **Scene components** (pools, terrains, agents) are found by one walk of the scene at most once a second per type; physics
  worlds come from the engine's registry, streamers from `WorldStreamer.All`, stores from `ChunkStore.OpenStores`. Streamer
  chunk states are read from the layers' slot lists on the main thread (`InternalsVisibleTo BdvEngine`); nothing in the
  engine systems changes or allocates for the editor when its panels are closed.
- **Map rasters** run on the thread pool (WYRDMARK's 1024² mapgen: `WorldMap.Rgba`, parallel rows) and are cached as PNG;
  the scene capture is one `Snapshot.Render` through an orthographic camera (main thread).

## 6. Measured (gate runs 2026-11-27, Apple M4 shared with 5–10 agents' builds and games: ranges)

| | native editor | for comparison |
|---|---|---|
| WYRDMARK world map raster, 1024² mapgen of the 10.8 km disc (worker, parallel rows) | 303–606 ms, then 0 (PNG cache) | the TS architect's mapgen.ts in Chrome: 3.1 s for 768² (≈ 5.3 µs/px vs 0.29–0.58 µs/px native: 9–18×) |
| MALLEUS map: top-down scene capture 1024² (main thread) | 157–3 031 ms (first capture compiles its programs) | — |
| debug overlays, all on in the rig (16 000 lines: physics 11 400, terrain 2 000, streaming 1 700, instancing 600, nav 250) | collection 0.4–0.9 ms / frame, one GPU line pass; game render 1.5–1.9 ms with and without | the first version draped every far terrain tile per vertex over the generator: 20 ms (now a 0.5 m height memo + flat far tiles) |
| editor UI with the world panels open | 0.23–0.36 ms / frame | — |
| data: `items.json` (513 rows) round trip through `ItemsFile` with `WJson.Opts` | 28–30 ms; all 25 tables JSON-equal | the game's `--selftest data` (same check, offline) |
| data: an edit to the running sim | in place, same frame (the registry's def object) | the TS game reloads the page |
| stream from the editor camera: a 64 m veg zone 950 m away ready after a teleport | 0.4 s | — |
| GPU-instancing visible sets vs the CPU reference (rig, WebGPU) | 2 275 entries in 1 048 lists, 0 mismatches, 0 overflow | — |

## 7. Gaps (known, not closed)

- Under the live host MALLEUS does not compile in this snapshot (above); its own build opens every panel.
- The nav panel reads the classic `NavMesh` (rectangles + portals). E9's tiled nav meshes (wave 2, in parallel) appear
  through an `IWorldDebugSource` "nav" until main adds an adapter (a few lines: `Stats` = tile counts / rebuild latency,
  `Draw` = the tile polygons); the overlay contract is ready for it.
- Physics bodies draw as boxes (oriented local bounds for moving bodies, world bounds for statics), not their exact shapes
  (convex hulls, meshes); heightfields are exact (their samples).
- With the post stack on, debug lines are not depth-tested (the viewport's depth is the post chain's); x-ray is then the
  only mode.
- The scene-capture map shows what is loaded / selected for the game camera (a streamed world shows its resident area).

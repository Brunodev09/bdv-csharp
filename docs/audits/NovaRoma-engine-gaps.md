# Nova Roma: game code that belongs in the engine (audit, 2026-10-05)

**Scope.** All 221 `.cs` files (60.9k lines) in `src/Examples/NovaRoma/` were checked against `src/BdvEngine/`,
`AGENTS.md` and `docs/*.md` as they stood on 2026-10-05. Every folder was read. Engine claims were confirmed by grep in
the engine sources.

**Read-only.** No source file was edited and nothing was built. The only file written is this report.

**Paths.** Unprefixed paths are relative to `src/Examples/NovaRoma/`. `E/` = `src/BdvEngine/`.
`DB/`, `NH/`, `DH/` = `src/Examples/{DarkerBelow,Netherreign,Delvehold}/`.

**Legend.**
- Buckets:
  - **A** — the engine has no equivalent.
  - **B** — the engine has it now; this is a migration.
  - **C** — the engine has it, but not enough of it.
  - **D** — game-specific.
- Priority:
  - **P1** — generic, sizeable, and future games will need it.
  - **P2** — useful.
  - **P3** — nice to have.
- Effort: **S / M / L**.

**Parity warning.** The port is checked against TS by several self-tests, so anything that changes RNG call order,
float/double precision, rounding or iteration order fails them:
- `--selftest determinism` (A* paths, physics sliding, loot, prices, tooltip strings);
- the world self-test (it hashes every generated field);
- `char_selftest` / `cr_selftest` / `boss_selftest` (joint quaternions);
- `st_kitref` / `dng_selftest` (vertex checksums);
- `ui_selftest` (pixel-exact procedural UI art);
- `audio_selftest` (exact voice-rule outcomes).

Each finding below flags the self-tests it would touch.

## Totals

| Bucket | Findings | Generic LOC in the game (approx.) |
|---|---|---|
| A — engine gap | 39 | ≈ 7.5k |
| B — engine has it (migrate) | 14 | ≈ 5.4k |
| C — engine has it, insufficient | 29 | ≈ 5.3k |
| **A+B+C** | **82** | **≈ 18k of 61k lines (≈ 30 %)** |
| D — game-specific | — | ≈ 43k (game logic, content recipes, data, dev views, TS-parity-bound generators) |

By priority: **28 × P1**, 40 × P2, 14 × P3.

The LOC column counts the generic part of each file, not whole files. About 4k of those lines are TS-parity-bound and
must move verbatim, not be rewritten.

---

## 1. Summary table

ID prefixes:
- **F** — foundations
- **R** — rendering and materials
- **V** — VFX
- **W** — world
- **G** — gameplay systems
- **N** — animation
- **U** — UI
- **S** — audio
- **T** — dev and test

| ID | Finding | Bkt | Files / LOC | Proposed engine API or migration | Pri | Eff |
|---|---|---|---|---|---|---|
| F1 | Bit-exact TS RNG, hashes, value noise, `rand` helpers, LCG, double simplex with injectable permutation | A | `Core/Rng.cs` 181, `World/Gen/Noise2.cs` 80, `Characters/Crumble.cs:48-61`, `Ui/Px/Tiles.cs:25-29`, `Ui/Px/Temple.cs:22-30` ≈ 290 | `BdvEngine.Js`: `delegate double Rng`, `JsRandom.Mulberry32/Lcg32`, `JsHash.Hash2/Hash3/String`, `JsNoise.Value2/3, Fbm2/3`, `Rand.*`; `Noise.FromShuffle(Rng)` + `SimplexD/FbmD` | P1 | S |
| F2 | JS number semantics shims (round, hypot, toFixed, String(n), u8/i8, Date.now), 3 copies in this game | B (+C) | `Game/Js.cs` 64, `World/Gen/Grid.cs:56-137`, `Structures/Kit/{Shapes:280-288, Mats:170-174, Parts:7-12}`, `Ui/Px/Pix.cs:317-319` ≈ 180; 221+ call sites | Use `E/Three/Core/JsMath.cs` + `JsRuntime.cs` (`JsNum`); move them to a `BdvEngine.Js` namespace; add float-literal `Str/Fixed`, scalar `ToUint8/ToInt8/Clamped`, `RoundI`, radix, `Now` | P1 | S |
| F3 | three.js maths on System.Numerics (Euler orders, three-slerp, nlerp, basis, from-unit-vectors, LookAt +Z, Compose/Decompose, fresh world matrix) | A | `Core/Three.cs` 122, `Characters/Anim/Tq.cs` 112, `Anim/Ik.cs:11,66-81`, `Creatures/CreatureBase.cs:43-71`, `Bosses/BossKit.cs:73-75,458-470`, `Vfx/VfxShared.cs:83-125` ≈ 350 | `QuatX.Euler(x,y,z,EulerOrder)/ToEuler/Nlerp/SlerpThree/FromBasis/FromUnitVectors/MirrorX/LookAtZ`; `Transform.SetEuler(…, order)`; `SimObject.ComputeWorldMatrix()` | P1 | S |
| F4 | sRGB-hex → linear colour helpers; CSS colour maths | A (+B) | `Core/Hex.cs` 40, `Structures/Kit/Mats.cs:49-54`, `Dungeon/Geo.cs:75-76`, `Ui/Px/Pix.cs:9-80`, `Ui/Portraits.cs:38-44` ≈ 130 | `Color.FromHex`, `ColorX.SrgbToLinear(uint) → Vector3`, `Material.WithColorHex` (sets `ColorLinear`); UI `Cols` → `UiColor` (`E/Gui/Style/Paint.cs`) | P2 | S |
| F5 | GLB template cache + deep clone sharing meshes and rebinding skins; `Find`/`Walk`; global id counter | A (+B) | `Core/Assets.cs:156-238`, `Contracts/Interfaces.cs:11-16` ≈ 100 | `ModelCache.Template/Instance(path, resolver)`, `SimObject.Clone(CloneOptions)` copying component overrides, `new SimObject(name)` with an engine id; `Find`/`Walk` → `FindChild`/`Descendants` | P1 | M |
| F6 | three.js material description (MatDesc JSON) → Material, texture cache, TS export pipeline | C | `Core/Assets.cs:65-154,241-281` ≈ 130 | Extend the engine material JSON (`E/Save/SceneSerializer.cs:630-675`) to MeshStandardMaterial fields, or add `ThreeMaterialJson.Load`; `TextureCache.Get(path, srgb, wrap)`; own the export pipeline as an engine tool | P1 | M |
| F7 | Duplicate `RgbaImage`, texture loading with options, dual icon caches | B (+C) | `Contracts/Types.cs:133-150`, `Items/ItemIcons.cs:18-86`, `Vfx/VfxShared.cs:132-143` ≈ 90 | Delete the game `RgbaImage`. Add `RgbaImage.Texture(name, opts)` (cached) + `Invalidate()` and `Texture.Load(path, TextureOptions)`. Use one sRGB icon texture | P2 | S |
| F8 | Scene-graph and component ergonomics: visible-in-hierarchy, subtree bounds, `ClearChildren`, parameterless components, generation-handle pools | C | `Vfx/VfxShared.cs:101-106`, `Vfx/Projectiles.cs:319-358,555-610`, `Items/ItemBehavior.cs:12-24`, `Items/ItemsViews.cs:25-44`, `Settlement/SpAssets.cs:203-213`, `Buildings/BuildingInstance.cs:95-98` ≈ 150 | `SimObject.VisibleInHierarchy`, `ComputeWorldBounds(relativeTo)` (promoted from `E/Editor/Picking.cs:256`), `ClearChildren()`, parameterless `BaseComponent`, `Pool<T>` with generation handles | P2 | S |
| R1 | Per-object material state: clone, swap, per-instance values (flash, highlight, opacity, build/damage), subtree override, lifetime | C (+A) | `Characters/CharMats.cs` 318, `Creatures/CreatureBase.cs:206-400`, `Bosses/BossKit.cs:205-349`, `Buildings/BuildingMats.cs:102-264`, `Settlement/SpAssets.cs:47-56,183-199`, `Settlement/PropModel.cs:231-261`, `Items/ItemMats.cs:64-79`, `Dungeon/Cutaway.cs:66-84`, `World/Render/ScatterRenderer.cs:139-147` ≈ 950 | `Material.Clone(name)`; settable `MeshComponent/SkinnedMeshComponent.Material`; `MaterialManager.Unregister`; per-object property block; `SimObject.OverrideMaterial`; uniform arrays; `MaterialFx` (Flash/Highlight/Opacity/EmissiveScale) | P1 | M–L |
| R2 | Material and template copies made only to turn shadows off | B | `Structures/Kit/KitRender.cs:29-50`, `Structures/Structures.cs:60-117`, `Settlement/SpAssets.cs:24-45,125-143`, `ScatterRenderer.cs:132-151`, `Nature/NatureMats.cs:63-74,137-152`, `Settlement/Scorpio.cs:63` ≈ 190 | `MeshComponent.CastShadows = false` (`E/3d/MeshComponent.cs:33`). Needs F5's clone to keep the override. The PORT.md:75 rule is stale | P2 | S |
| R3 | Hand-mirrored meshes for negative-scale nodes | B (+C) | `Structures/Kit/KitRender.cs:120-180`, `Settlement/SpAssets.cs:271-293`, `Settlement/Farm.cs:66-72` ≈ 95 | `env.FlipMirrored = true` (`E/Core/WorldEnvironment.cs:98`). Engine: split instance batches by determinant sign; consider making it the default | P2 | S |
| R4 | Float material-colour workarounds (vertex-colour headroom, `u_flColor`, linear packed into byte `Color`) | B | `Creatures/CrAsset.cs:144-156,194-216`, `CreatureBase.cs:210-223,343-348`, `Quadruped/Flyer/Arthro`, `Bosses/BossFlame.cs`, `Core/Hex.cs:26-27` ≈ 50 | `Material.ColorLinear` (`E/Graphics/Material.cs:87`) | P2 | S |
| R5 | Raw OpenGL texture uploads (R32F, dirty rows, trample map) | B | `World/Render/WorldTex.cs:31-84`, `World/Render/Grass.cs:222-225` ≈ 55 | `Texture.CreateData(float, R/RG)` (`E/Graphics/Texture.cs:268`), `Update`, `UpdateFrom` | P2 | S |
| R6 | GLSL helper library: copied engine lighting/fog, pixel-art and premultiplied helpers, hashes/voronoi/value noise, bilinear texel reads | A (+B) | `Vfx/VfxGl.cs:204-337`, `Vfx/Decals.cs:40-81`, `Vfx/Vfx.cs:192-202`, `World/Render/Terrain.cs:13-52`, `World/Render/Water.cs:15-16,86-93`, `Buildings/BuildingMats.cs:83-88` ≈ 260 | `SurfaceHook.Includes` / `#include <bdv/noise\|pixel\|lighting>` (`bdv_hash12/22/33`, `bdv_voronoi`, `bdv_texelBilinear`, `pxBayer4`, `premulOut`, `camBack`, `toonNL`, `hemiAmbient`) and auto-bound `u_pxMpp/u_pxObliqueY` | P2 | S–M |
| R7 | Shader clock: wall-clock `u_time`, six game-pushed time uniforms, own VFX clock, dev-view `--fixeddt` | C | `Vfx/VfxShared.cs:26-41`, `Core/DevView.cs:127-136`, `Terrain.cs:391`, `Water.cs:196-201`, `Grass.cs:180`, `NatureMats.cs:46`, `Settlement/SpShader.cs:53-61`, `Settlement/PropModel.cs:309` ≈ 40 | `u_time` from the game clock (paused by the editor, scaled, following `--fixed-dt`; today `E/Graphics/GlslMaterial.cs:48-55` is a Stopwatch); `World.ShaderTime`, `u_dt` | P2 | S |
| R8 | Merge-by-material kit builder / static batcher | A | `Structures/Kit/Kit.cs:65-159,280-343`, `KitRender.cs:83-119`, `Dungeon/Geo.cs:13-77`, `Kit/Mats.cs:73-82` ≈ 260 | `StaticBatcher.Add(geo, mat, matrix, tint)`, `CollapseFlatColors`, `Build() → (Mesh, Material)[]`; `BoxUV(scale, grainAxis, offset)` | P1 | M |
| R9 | Parallel three-exact geometry stack (D3/DQuat/DMat4, BufferGeometry ops, generators, curves, extrude) | B (+C) | `Structures/Kit/KMath.cs` 251, `TGeo.cs` 235, `Gen.cs` 802, `Shapes.cs:154-210`, `KitRender.cs:52-81` ≈ 1,375 | Use `BdvEngine.Three` geometries and `BufferGeometryUtils`. Engine: public `BufferGeometry.ToEngineMesh()` (`GeometryBridge` is internal), `Geometry.FromThree`, optional value-type `DVec3/DQuat/DMat4` | P1 | M–L |
| R10 | Kit AO and weathering bake (external box occluders, ground, grime, moss) | C | `Structures/Kit/Kit.cs:161-276` ≈ 116 | `AoBaker.AddOccluder(Geometry\|Bounds)`, fixed direction sets, `Geometry.Weather(opts with noise delegate)` | P2 | M |
| R11 | GLB custom vertex attributes not imported (re-parsed GLB, values packed into UVs) | C | `Nature/NatureData.cs:163-242`, `Buildings/BuildingMats.cs:14-17` ≈ 70 | `GlbLoader` imports `_NAME` accessors as `MeshAttribute("a_name")`, shared across clones | P2 | S |
| R12 | Vertex-colour emissive (triangles split into per-triangle emissive atlases) | C | `Nature/Nature.cs:155-235`, `NatureData.cs:134-161`, `NatureMats.cs:78-94` ≈ 100 | `Material.EmissiveFromVertex` (Rgb / Rgb×(1−a)) | P3 | S |
| R13 | Construction reveal (height-sorted triangle prefix per object) and placement ghost / hologram | A | `Settlement/PropModel.cs:165-220`, `SpAssets.cs:162-173,219-269`, `Buildings/BuildingMats.cs:56-67,131-264`, `Nature/Nature.cs:250-262`, `NatureObject.cs:90-100` ≈ 300 | Per-component `DrawStart/DrawCount` (today `Mesh.SetDrawRange` is per shared mesh), `RevealHooks.ByHeight`, `Materials.Hologram` + R1 subtree override | P2 | M |
| R14 | One SurfaceHook per `#define` combination | C | `Settlement/SpShader.cs:63-82` ≈ 20 | `SurfaceHook.Variant(params string[] defines)` sharing `SharedUniforms` | P3 | S |
| R15 | Skinned-mesh culling with rest-pose bounds (parts moved by hand to follow the root bone) | C | `Bosses/BossBase.cs:153-156` | Per-frame bounds refit from the joint palette, or `SkinnedMeshComponent.BoundsJoint/BoundsPadding` | P2 | S |
| R16 | CPU skinned geometry: joints/weights container, modular assembly with triangle culling, hand-interleaved skinned meshes | C | `Characters/BodyParts.cs:8-17,171-245,341-370` ≈ 110 | `Geometry.Joints/Weights` kept through `Merge`/`Append`, `RemoveTriangles`+`Compact`, `ToMesh(skinned: true)` | P2 | M |
| R17 | Light pool beyond 32 lights: scoring around the player, fade-in/out, flicker, TTL flashes, global dimming, `LitAt` query | C | `Game/LightPool.cs` 185, `Dungeon/Views/DungeonViews.cs:36-43,112`, `Vfx/VfxViews.cs:27-93` ≈ 230 | `LightComponent.Flicker/Seed`, selection crossfade, `World.FlashLight(...)`, `Environment.LightFocus`, light groups with scale, `Lighting.IsLit(pos)` | P1 | M |
| R18 | three.js light-rig translation (Hemisphere ÷π, RoomEnvironment cube) and PixelArt framing when the pixel pass is off | C | `Core/DevView.cs:150-236` ≈ 85 | `AmbientCube.ThreeRoomEnvironment(i)`, `env.SetHemisphereThree(sky, ground, i)`, `PixelArt.FrameCamera` framing identically when `Enabled = false` | P3 | S |
| R19 | Portrait snapshot post-process (undo legacy Reinhard+gamma, Neutral tonemap by hand) | B (+C) | `Characters/Portrait.cs:52-153` ≈ 80 | `SnapshotOptions { Output = Display, Tonemap = Neutral }` (`E/Graphics/Snapshot.cs:26`); image ops → U2 | P2 | S |
| V1 | Raw-GL VFX render path (`VfxShader : MeshShader` drawing own VAOs inside `SetObject`, dummy mesh) | B (+C) | `Vfx/VfxGl.cs:22-202` + draw blocks in 9 files ≈ 490; ≈ 128 raw `gl.`/`GlBuf.` calls | `Material.CustomBlend` (premultiplied), `PolygonOffset`, `Mesh.InstanceCount` + interleaved `MeshAttributeBuffer`, `UpdateVertexData`, `SetDrawRange`, `FrustumCulled`. Engine: 12 attribute lanes for `Materials.Shader`, `Mesh.UpdateIndexData`, per-object uniforms | P1 | M |
| V2 | GPU analytic pooled particle engine (shared ring buffer, fire-and-forget `Emit`, atlas, ramps, bounce, wind, stretch, pixel mode) | C | `Vfx/Particles.cs:19-409`, `Vfx/Effects.cs:46-100`, `Vfx/Projectiles.cs:416-430`, `Vfx/Fire.cs:232-268`, `Vfx/Smoke.cs:72-80` ≈ 450 | `GpuParticles`: `ParticlePool(capacity, atlas, ramps)`, `ParticleTemplate`, `Emit(t, pos, vel)`, `EmitBurst/Sphere/Ring/Disc/Along/Rate`, `Wind`, `LightTint`, injectable RNG | P1 | L |
| V3 | Ribbons / swing trails, lightning bolts, axis billboards | A | `Vfx/Trails.cs` 220, `Vfx/Bolts.cs` 240, `Vfx/Beams.cs:15-28`, `Vfx/Projectiles.cs:87-128` ≈ 500 | `RibbonComponent` / `TrailComponent` (points or edges, subdivision, width/alpha over age, face camera), `Lightning.Build(from, to, rng, …)` | P1 | M |
| V4 | Pooled ground decals | A | `Vfx/Decals.cs` 224, `Vfx/Vfx.cs:52-54,92-96,210-217` ≈ 180 | `DecalPool(atlas, cols, rows, cap).Add(pos, normal, frame, size, life, …)` on `InstancedMeshComponent` + SurfaceHook + `PolygonOffset` | P2 | M |
| V5 | Timed effect pool (rings, beams, telegraphs: oldest-steal, progress, per-slot uniforms) | A | `Vfx/Rings.cs:61-141`, `Vfx/Beams.cs:66-154`, `Vfx/Telegraph.cs:62-184` ≈ 150 | `TimedEffectPool(capacity, mesh, material)` with `u_progress/u_seed`; terrain disc → `Geometry.Ring().Warp()` | P2 | S–M |
| V6 | Ambient weather volumes (wrap-around box around the focus, wind, twinkle, kind crossfade, rain splashes) | A | `Vfx/Weather.cs` ≈ 200 of 262 | `WeatherVolume` component + `Weather.Set(kind, intensity, fade)` | P2 | M |
| W1 | Chunked heightfield terrain (LOD, skirts, budgeted build, eviction) + height/normal/slope/raycast queries + paintable control map + GPU height texture | C | `World/Render/Terrain.cs:222-453`, `World/Gen/Grid.cs:24-53`, `World/WorldQueries.cs:111-206`, `World/WorldGen.cs:117-162`, `WorldTex.cs:65-84`, `Gen/Height.cs:474-502` ≈ 330 | `HeightField` (double-exact `Sample`, `Normal`, `Slope`, `Raycast(adaptive)`), `TerrainChunks`, `ControlMap.Paint/Flush`, `bdv_terrainH`; `TerrainCollider` over a HeightField; `FrameBudget` | P1 | L |
| W2 | Scatter field: cell index, culling per cell, budgeted lazy creation, pooled nodes, LOD, hiding | A | `World/Render/ScatterRenderer.cs` ≈ 230, `World/WorldGen.cs:142-162`, `World/Gen/Fields.cs:239-250` | `ScatterField.Add(proto, pos, yaw, scale)`, `Update(camera, focus)`, `BudgetMs`, `HideInArea`; public `SpatialGrid2D<T>` | P1 | M–L |
| W3 | Day/night environment cycle (keyframed sun, hemisphere, ambient cube, sky, grade) | A | `World/Env.cs:13-139` ≈ 110 | `DayNightCycle { Keys; Apply(env, time01, grade); Night01; SyncPixelLightDir }` | P1 | M |
| W4 | Global wind + foliage, crop and banner sway hooks | A | `Nature/NatureMats.cs:26-47,104-133`, `Nature/NatureData.cs:163-176`, `Settlement/SpShader.cs:111-134`, `Grass.cs:62-67`, `VfxShared.Wind` ≈ 90 | `WorldEnvironment.Wind` (auto-bound `u_wind*`), `FoliageHooks.TreeSway/HeightSway/Cloth`, standard `a_wind` | P1 | S–M |
| W5 | GPU grass field (window mesh, terrain-placed blades, trample map) | A | `World/Render/Grass.cs` ≈ 200 | `GrassField` + `TrampleMap`; layout or RNG injectable | P2 | M |
| W6 | Water and lava surfaces from level grids (chunked mesh, shore depth, flow maps) | A | `World/Render/Water.cs:13-208`, `WorldTex.cs:31-34` ≈ 195 | `WaterSurface.BuildFromLevels(...)`, `FlowMap` (RG8 signed), `bdv_flowPhase`, `bdv_shoreDepth` | P2 | M |
| W7 | Scatter placement primitives (occupancy grid, disc test, jittered grid) | A | `World/Gen/Scatter.cs:44,70-107,131-141` ≈ 55 | `Placement.JitteredGrid(rect, cell, jitter, rng, cb)`, `OccupancyGrid`, `PoissonDisk` | P3 | S |
| W8 | Mini canvas rasteriser for the world map (AA strokes, dashes, gradients, rotated labels) | B | `World/MapPainter.cs:200-451` ≈ 250 | `Canvas2D` (Chrome-exact) + `Fonts.LoadAtlas`; port `map.ts` call by call | P2 | M |
| G1 | Weighted grid A* + string pulling + path follower (repath, waypoints, stuck sidestep) | A | `Game/Nav.cs` 222, `Game/Citizens.cs:136-161`, `Game/Creature.cs:199-207,339-377`, `World/Gen/Roads.cs:62-109,301-339` ≈ 390 | `GridPathfinder` (cost grid or delegate, N8, no corner cut, `Float32Keys`, `NearestPassable`, `StringPull`, `Rasterize`), `BinaryHeap`, `GridPathFollower` or `NavAgent(IPathProvider)` | P1 | M |
| G2 | Grid/field and polyline utilities (flood fill, BFS, distance raster, collider raster, row-run colliders, marching squares, blur, Chaikin, 2D Catmull-Rom) | A | `World/Gen/{Roads:111-156,237-299, Height:291-320, Fields:29-80, Plan:166-210}`, `Dungeon/{DungeonGen:268-301,367-391, Arch:200-216,292-379,469-477, Layout:166-203}` ≈ 400 | `BdvEngine.Grids`: `Grid2D<T>`, `GridOps`, `GridRaster`, `GridColliders.MergeRuns`, `MarchingSquares`, `ScalarGrid`, `Polyline2D` (double) | P2 | M |
| G3 | 2D (XZ) collision world (circles, OBBs, slide, segment cast, LOS) + entity spatial hashes | C (+A) | `Game/Physics.cs` ≈ 190, `Game/Nodes.cs:83-146,410-425`, `Game/GameApp.cs:350-377` ≈ 235 | `CollisionWorld2D` (instantiable, OBB, `MoveCircle`, `SegmentCast`, `LineOfSight`, deterministic order) + public `SpatialHash2D<T>` | P1 | M–L |
| G4 | Save slots, slot index, settings file, JS-style JSON options | C | `Game/SaveStore.cs` 69, `Game/State.cs:179-195` ≈ 86 | `SaveManager` with options, `RootOverride`, subfolder, `SaveIndex<TMeta>`, `UserSettings<T>`, `JsonFormat.JsLike` | P1 | S |
| G5 | Game clock, game-time timers, hit-stop, coroutines, frame-sliced loading | A | `Game/GameApp.cs:69-83,105,225-235,486-548,1233-1284,1357-1364`, `Game/SelfTests.cs:88-135`, `Items/ItemModels.cs:255-268` ≈ 100 | `GameClock` (Paused, TimeScale, HitStop, After/Every, Clear) + `Coroutines.Start/RunToCompletion/Wait` + `LoadingTask` | P2 | M |
| G6 | Game input layer (DOM key codes, virtual/tap input, headless, UI-capture gating) | C | `Game/GameInput.cs` 127 | Action map (`E/Project/Input.cs`) with DOM-code aliases, `Input.Tap`, `InputManager.Headless`, public `InjectRaw` | P2 | M |
| G7 | Top-down follow camera with cursor lead, zoom and trauma shake | A | `Game/GameApp.cs:84-87,234,1463-1489` ≈ 35 | `TopDownFollowCamera` (lead, framing blend, mpp zoom, `Shake`) | P2 | S |
| G8 | Mode-aware world↔screen, DPR, ground pick, world labels | C | `Game/GameApp.cs:1368-1378,1513-1566`, `Items/ItemsViews.cs:48-80` ≈ 65 | `World.WorldToScreen/ScreenRay` dispatching PixelArt/Battlemap; fix `Gui.Context.WorldToUi`; `Ray.IntersectPlane`; `Gfx.PixelRatio`; `WorldLabels` | P2 | S |
| G9 | Headless slot-inventory model (add/remove/merge/split/sort/quick-move) | C | `Game/State.cs:198-266`, `Game/GameApp.cs:631-764,837-856` ≈ 180 | `SlotContainer<TStack>` + `IItemContainer` adapter for the Gui widget | P2 | M |
| G10 | Interaction prompts and hold-to-interact | A | `Game/Player.cs:7-17,587-627`, `Game/GameApp.cs:1206-1229` ≈ 75 | `InteractionSystem` (providers, scoring, hold state, prompt model) | P2 | M |
| G11 | Building placement tool (ghost, snap, rotate, footprint, slope, wall connection mask) | A | `Game/GameApp.cs:7-15,1021-1078`, `Game/Buildings.cs:25-32,115-122,238-335`, `Game/Nodes.cs:382-396` ≈ 110 | `PlacementTool`, `Footprint.Rotated/Overlaps`, `SlopeUnder`, `ConnectionMask4` | P2 | M |
| G12 | Status effects and stat modifiers | A | `Game/Actor.cs:30-121`, `Game/State.cs:293-347` ≈ 100 | `StatusEffects` component + `StatSheet` | P3 | M |
| G13 | Proximity activation with hysteresis; promote scatter instances to objects | A | `Game/Pois.cs:79-97`, `Game/Nodes.cs:224-239,405-476` ≈ 90 | `ProximitySet<TKey>` (enter/exit radii, tick, veto) | P3 | S–M |
| G14 | Explored / fog-of-war reveal mask | A | `Game/GameApp.cs:92-96,525-530,1409-1461` ≈ 45 | `RevealMask` (circle reveal, base64, image) | P3 | S |
| G15 | Gameplay maths helpers (InArc, +Z yaw, frame lerp, ballistics, random dir/cone/basis, angle wraps, Damp duplicates) | B (+A) | `Game/Actor.cs:180-212`, `Game/Projectiles.cs:36-53`, `Vfx/VfxShared.cs:44-77`, `Core/Rng.cs:128-137`, `Bosses/BossKit.cs:14-51`, `Settlement/Scorpio.cs:93-96` … ≈ 120 | `MathX.InArc/YawToward(+Z)/RotateY/FrameLerp/RandomUnitVector/RandomInCone/OrthoBasis`, `Ballistics.Solve/Lead`, double overloads | P3 | S |
| G16 | Data-driven procedural part motion (spin, rock, slide, sway) | C | `Buildings/BuildingInstance.cs:198-243`, `Settlement/Defense.cs:88-102`, `Settlement/Infra.cs:58-61` ≈ 70 | `OscillateBehavior` (rotate/translate, amp, freq, phase, intensity) | P3 | S |
| N1 | Procedural humanoid animator on a pose buffer (gait, foot IK, additive Euler, freeze-pose crossfade) | A (+C) | `Characters/Anim/Animator.cs` 986 (≈ 360 generic) | `PoseBuffer` (FK, Nlerp, ApplyTo), `AdditiveEuler`, `PoseFade.Capture`, `Animator.FadeFromCurrentPose`, later `ProceduralHumanoidLocomotion` | P2 | L |
| N2 | Multi-leg stepping gait (planted feet, phase windows, predictive placement), two copies | A | `Creatures/Legs.cs:30-193`, `Bosses/BossIk.cs:82-236` ≈ 320 | `LegGait` + `GaitOptions` + ground probe; double phase option | P1 | M |
| N3 | Pure-math two-bone IK and rig-space bone aiming | C | `Characters/Anim/Ik.cs:21-64`, `Creatures/Legs.cs:10-28`, `Bosses/BossIk.cs:11-79`, `Creatures/CrAsset.cs:61-84` ≈ 155 | `IK.SolveTwoBonePoints/Basis` (no SimObjects), `Rig.MatrixRelativeTo`, `QuatX.FromSegment` | P1 | S |
| N4 | Phase action player over float channels (windup/active/recovery warp, channel crossfade) + animation envelopes, two copies | C | `Creatures/CreatureBase.cs:14-42,78-200`, `Bosses/BossKit.cs:14-51,82-199`, `Characters/Anim/Animator.cs:21-26` ≈ 310 | `PhaseClip`, `PhaseActionPlayer(channels)` on `TimeWarp`; `Envelopes.Ramp/Env/Strike/Hold/Gauss` | P1 | M |
| N5 | Skeleton from a table + skin rebind by joint name, three copies | C | `Characters/Rig.cs:16-83`, `Creatures/CrAsset.cs:12-59,186-217`, `Bosses/BossKit.cs:384-456`, `Bosses/BossBase.cs:101-105` ≈ 225 | `Skeleton.Build(JointSpec[])`, `Skin.FromRest`, `Skin.Remap(template, byName)` | P2 | S |
| N6 | Rigid-debris simulation + split a skinned body into per-bone chunks | A | `Characters/Crumble.cs:27-296`, `Bosses/BossDebris.cs` 106 ≈ 350 | `DebrisWorld` (impulse bodies, substeps, sleep, ground callback), `SkinSplitter.ByDominantJoint` | P2 | M |
| N7 | Clip baking: monotone cubic Euler-order tracks → 60 Hz quaternion bake → nlerp sampling | C | `Characters/Anim/Clip.cs:108-161,241-388` ≈ 200 | `Interpolation.MonotoneCubic`, `ClipBuilder` Euler order, `AnimationClip.Bake(fps)` | P2 | M |
| N8 | Damped-spring secondary motion (cape chains, pendulums) | A | `Characters/HumanoidModel.cs:82-151`, `Bosses/Lupa.cs:332-336` ≈ 75 | `MathX.Spring`, `SpringBoneChain` pose modifier | P2 | S |
| N9 | Root-motion tracker with treadmill, two copies | A | `Creatures/CreatureBase.cs:427-433,566-617`, `Bosses/BossBase.cs:48-53,232-276` ≈ 100 | `RootMotionTracker` | P3 | S |
| U1 | Hand-written DOM/CSS layer over `Gui.Box` (cascade, calc/var, keyframes, filters, text layout) | B (+C) | `Ui/Core/El.cs` 1059, `Ui/Core/Css.cs` 250, `Ui/Core/Dom.cs:8-41,101-123`, `Ui/Px/WebFont.cs:52-234` ≈ 1,550 | `BdvEngine.Dom` (or `UiStyleSheet` Standard). Engine Dom gaps: `border-image`, atlas-font drawing, integer pixel zoom | P1 | L |
| U2 | Pixel-art image ops: integer canvas, pixelize (palette, Bayer dither, outline), nearest rotate/resample, recolour, outline-by-alpha | A | `Ui/Px/Pix.cs:84-352`, `Ui/Screens.cs:466-480,592-627`, `Ui/Px/Art.cs:58-85`, `Ui/Hud.cs:485-508`, `Characters/Portrait.cs:67-94` ≈ 410 | `PixelImage` (or `RgbaImage` ops) + `PixelOps.Pixelize(opts)`, `ResizeNearest`, `OutlineByAlpha` | P1 | M |
| U3 | Procedural pixel 9-slice frame generator | A | `Ui/Px/Frames.cs:13-30,106-166` ≈ 80 | `PixelFrames.Build(FrameSpec) → (Texture, Insets)` usable as `border-image` | P2 | S |
| U4 | Integer art-pixel UI scale | A | `Ui/Px/Scale.cs:9-47`, `Ui/UiFactory.cs:88-97`, snapping in `Ui/Slots.cs`/`Ui/Overlays.cs` ≈ 40+ | `CanvasScaleMode.PixelPerfect` tied to `PixelArtSettings` | P2 | S |
| U5 | Bitmap text helpers (8-copy outline, CPU atlas text raster) | B (+A) | `Ui/Px/BitFont.cs:98-131`, `Ui/Px/PxText.cs:11-167` ≈ 190 | `TextStyle.OutlineWidth/Shadow`, `Canvas2D.fillText` with atlas faces; ship built-in `Fonts.Pixel3x5/5x7` | P3 | S |
| U6 | Pointer plumbing: bubbling pointer-down for all buttons, pointer capture, right-button drags | C | `Ui/UiFactory.cs:225-257`, `Ui/Slots.cs:252-418`, `Ui/Widgets.cs:326-348`, `Ui/Panels/Map.cs:74-90` ≈ 230 | `Box.PointerDown/Up/Move` with button + bubbling, `Root.SetPointerCapture`, `DragPayload.Button`, `PointerDownAnywhere` | P2 | M |
| U7 | Widget kit rebuilt on the game's own UI layer (tooltip, lagging bar, toasts, floating text, fades, text field, slider, dropdown, pan-zoom) | B (+C) | `Ui/Slots.cs:22-155`, `Ui/Hud.cs:8-56`, `Ui/Overlays.cs:34-295`, `Ui/TextField.cs`, `Ui/Widgets.cs:266-414`, `Ui/Panels/Map.cs:96-240` ≈ 700 | Engine `TooltipManager`, `ResourceBar`, `ToastQueue`, `FloatingNumbers`, `ScreenFade`. Engine: Box/CSS-based `UiTextField/UiSlider/UiSelect/UiToggle`, `PanZoom2D` | P2 | M |
| U8 | Stepped animation: `steps(n)` easing and CSS keyframes in Gui | C | `Ui/Overlays.cs:8-29`, `Ui/Core/Dom.cs:101-123`, `Ui/Core/El.cs:588-603,838-865` ≈ 110 | `Ease.Steps(n)`; `@keyframes`/`animation` in `Gui/Style/CssParser.cs` | P2 | S |
| U9 | Text/number formatting (Roman, thousands, durations, compact, title case) | A | `Ui/Core/Dom.cs:43-97` ≈ 55 | `BdvEngine.Text.Format.*` using JS rounding | P3 | S |
| S1 | Game-level voice manager on top of AudioManager (group caps, burst guard, importance score, nearest-N real loops, layered loops) | C | `Audio/AudioSystem.cs:130-210,286-299,382-599` ≈ 350 | `ConfigureClip(name, ClipRules { Scope = Group, BurstWindow/Gain/Max, LoopRealLimit })`, `AudioManager.Importance`, `LoadGroup(paths)`, `PlayOptions.Variation` | P1 | M–L |
| S2 | Distance model: far-fade and distance-scaled reverb send | C | `Audio/AudioSystem.cs:91-110,413-416,508-553` ≈ 50 | `Spatial.FadeStart`, `Spatial.SendCurve` (applied per frame) | P1 | S–M |
| S3 | Mix transitions: reverb preset crossfade and multi-slot music/ambience crossfader with intro→loop chaining | C | `Audio/AudioSystem.cs:336-357,610-779` ≈ 170 | `SetReverb(preset, mix, fade)`; `MusicPlayer` / `AudioLayer` slots using `StartAt` chaining | P2 | M |
| S4 | Audio conveniences (mute for headless shots, volume curve, listener up-vector) | A (+B) | `Audio/AudioSystem.cs:215-233,316-324,359-376` ≈ 40 | Host disables audio for `--shot` unless `--sound`; `AudioManager.VolumeCurve`; `SetListener` exists | P3 | S |
| T1 | Dev-view framework (`[DevView]`, base class, host, CLI, `--view/--views`, fixed dt) | A (+B) | `Core/DevView.cs:1-143`, `Program.cs` 48 ≈ 190 | `BdvEngine.Dev.DevView` + `[DevView]` + `DevViews.Run(args)`; `DevArgs` → `ProjectArgs` (`E/Project/Project.cs:163`); `--fixeddt` → `--fixed-dt` + R7 | P1 | S |
| T2 | In-process self-test runner (queue, coroutine scenarios, `Check`, PASS/FAIL lines, exit code), TS-reference helpers, golden-image diff, scripted UI input | A | `Game/SelfTests.cs:17-151`, `Game/SelfTestDeterminism.cs:18-24`, `Ui/Dev/SelfTest.cs:22-44`, `Ui/Dev/InteractTest.cs:25-60` ≈ 250 | `BdvEngine.Testing.SelfTestRunner`, `ParityRef`, `ImageDiff.Compare`, `UiScript` (Click/Drag/Hold/Key) | P1 | M |
| T3 | Debug draw and stats (3D labels, wire shapes, subtree draw/tri stats, frame stats, FNV hashing, reflection on `Mesh._indexCount`) | A (+B) | `Creatures/CreatureViews.cs:19-39`, `Nature/NatureViews.cs:66-101,440-457`, `Dungeon/Views/DungeonViews.cs:72-97`, `Characters/HumanoidModel.cs:676-693`, `World/Views/WorldSelfTest.cs:54-60`, `Buildings/BuildingSelfTest.cs:20-21`, `Ui/Dev/PerfView.cs` ≈ 250 | `DebugDraw.Label/WireBox/WireCircle/Line`, `SceneStats.Of(root)`, `FrameStats`, `Hashing.Fnv1a`; use public `Mesh.IndexCount` | P3 | S |

---

## 2. Findings

### F — Foundations

#### F1. Bit-exact TS RNG, hashes and noise (A, P1, S)
- **Where:**
  - `Core/Rng.cs` (181 lines): mulberry32 `Rngs.Make`, FNV `HashString`, `Hash2`/`Hash3`, `ValueNoise2/3`, `Fbm2/3`, `Uid`, plus the `Rand.*` helpers.
  - `World/Gen/Noise2.cs:6-80`: double-precision 2D simplex whose permutation is shuffled by the game RNG; fbm and ridged with per-octave offsets.
  - Inline copies: a second mulberry32 at `Characters/Crumble.cs:48-61`; the TS `imul` LCG at `Ui/Px/Tiles.cs:25-29`; `Ui/Px/Temple.cs:22-30` is `Hash2` again.
- **Engine today:**
  - `E/Utils/SeededRng.cs` (22 lines) is Park-Miller only.
  - `E/Utils/Noise.cs` shuffles its permutation with Park-Miller (`:26-37`) and its simplex is float (`:145-170`).
  - `Three.MathUtils.seededRandom` uses double-based three types.
  - Nothing reproduces the TS generators.
- **Proposal:** add a `BdvEngine.Js` (or `BdvEngine.Random`) module:
  - `delegate double Rng()`;
  - `JsRandom.Mulberry32(seed)` and `JsRandom.Lcg32(seed)`;
  - `JsHash.String/Hash2/Hash3`;
  - `JsNoise.Value2/Value3/Fbm2/Fbm3`;
  - `Rand.Range/Int/Pick/Chance/Shuffle/Weighted`;
  - `Noise.FromShuffle(Rng)` plus `SimplexD/FbmD`.
  
  Gate it with the reference values already in `Core/SmokeView.cs:18-23`.
- **Parity:** none if the code moves verbatim (it is already bit-exact). Do **not** swap to the engine's `Noise` or `SeededRng`: that would change every world, and the world self-test hashes every field.
- **Duplicates:**
  - byte-identical `Core/Rng.cs` in DB and NH;
  - DH `Core/Rng.cs` (camelCase variant);
  - NH `World/Gen/GenNoise.cs`;
  - LCG copies in DB `Ui/Hud/Map.cs:160`, DH `Ui/Views/PortUiView.cs:83` and WorldSim.

#### F2. JS number semantics shims (B + C, P1, S)
- **Where:**
  - `Game/Js.cs` (64 lines);
  - `World/Gen/Grid.cs:56-137` (`Round`, `Hypot` 2/3, `U8`, `U8C`, `I8`, `Fixed2`, `Str`);
  - `Structures/Kit/Shapes.cs:280-288`, `Mats.cs:170-174`, `Parts.cs:7-12`;
  - `Ui/Px/Pix.cs:317-319`.
  
  There are 221+ `Js.*` call sites, 109 of them `Js.Hypot`.
- **Engine today:**
  - `E/Three/Core/JsMath.cs`: `round` (`:31`, V8-exact), `hypot` (`:41-83`), `toInt32/toUint32` (`:93-95`);
  - `E/Three/Core/JsRuntime.cs:136-200`: `JsNum.Str/String/toFixed`;
  - Uint8ClampedArray semantics.
- **Gaps (C):**
  - These live in the `BdvEngine.Three` namespace, which clashes with engine-first files, so ports re-implement them.
  - Missing pieces: float "JSON-literal" variants (`Str(1.7f)` → `"1.7"`), scalar `ToUint8/ToInt8/ToUint8Clamped`, `RoundI`, `toString(radix)`, `Date.now`.
- **Migration:** move or alias the helpers into `BdvEngine.Js`, add the missing pieces, then delete the game copies.
- **Parity:**
  - The game has **two different `Math.hypot`s**: `Game/Js.cs:17` is a float `sqrt(x²+y²)`, while `World/Gen/Grid.cs` is the V8 double version.
  - `Js.Round = floor(x+0.5)` is wrong for 0.49999999999999994 and for values above 2^52.
  - `toFixed` goes through a G17 string and then a decimal.
  
  Switching to the engine versions moves results *toward* TS, but it changes distance thresholds at 109 call sites. Gate the change with `--selftest determinism` and the world self-test.
- **Duplicates:**
  - DB `Game/Js.cs` (87);
  - DH `Kernel/Js.cs` (134);
  - NH `Kernel/JsMath.cs`, `World/Gen/JsMath.cs`, `Village/VilJs.cs`;
  - DH `Art/ArtMath.cs`.
  
  NH `Core/JsSort.cs` (a V8 `Array.sort` replica) also belongs here, although Nova Roma does not need it today.

#### F3. three.js maths on System.Numerics (A, P1, S)
- **Where:**
  - `Core/Three.cs`: all six Euler orders, `Mul`, `ToEulerXYZ`, `LookAt +Z`, `SetEuler`, `Compose`, fresh `WorldMatrix`/`WorldPosition`/`LocalToWorld`;
  - `Characters/Anim/Tq.cs` (112): `Mul`/`Inv`/`Euler(order)`/`FromBasis`/three-slerp/`FromUnitVectors`;
  - `Anim/Ik.cs:11,66-81` (XZY `EulerQ`, `Nlerp`, `ScaleQ`);
  - a second three-slerp at `Creatures/CreatureBase.cs:43-71`;
  - `Bosses/BossKit.cs:458-470` (`BoneX` extensions);
  - `Bosses/BossBird.cs:70` (`MirrorQuat`);
  - `Vfx/VfxShared.cs:83-125` (`FromUnitVectors`, `Decompose`).
- **Engine today:**
  - `Transform.GetMatrix` applies a fixed X·Y·Z row order with no order parameter (`E/Utils/Transform.cs:55-58`).
  - `Transform.LookRotation` exists.
  - Euler on Numerics is XYZ only: `Rig.Euler` (`E/Animation/Rig.cs:175-182`).
  - Every Euler order exists only in the double, class-based `E/Three/Math`.
  - `SimObject.WorldMatrix` is baked once per frame.
- **Proposal:**
  - `QuatX.Euler(x, y, z, EulerOrder)`, `ToEuler(q, order)`, `Nlerp`, `SlerpThree`, `FromBasis`, `FromUnitVectors`, `MirrorX`, `LookAtZ`;
  - `Transform.SetEuler(x, y, z, order)`;
  - `MatrixX.Compose/Decompose`;
  - `SimObject.ComputeWorldMatrix()` (a fresh value mid-frame).
- **Parity:** low. These are float-exact ports. Replacing `Tq.Mul` with Numerics `*` changes only the last bit, and the self-tests have tolerances.
- **Duplicates:** `Core/Three.cs` is byte-identical in DB and NH; `Tq.cs` is identical in DB.

#### F4. Colour helpers (A + B, P2, S)
- **Where:**
  - `Core/Hex.cs` (40): sRGB hex → linear `Vector3`/`Color`, CSS parse;
  - `Structures/Kit/Mats.cs:49-54` (double `SrgbToLinear`);
  - `Dungeon/Geo.cs:75-76`;
  - UI `Cols` at `Ui/Px/Pix.cs:9-80` (parse, shade, mul);
  - `Ui/Portraits.cs:38-44` (`Mix`).
- **Engine today:**
  - The engine `Color` has no hex or linear constructors.
  - `Rgba.Hex` returns sRGB `Vector4`.
  - `ColorManagement.SRGBToLinear` exists only in the Three namespace.
  - `UiColor.Parse/Shade/Mul/Lerp` live in `E/Gui/Style/Paint.cs:119-177`. `Cols` maps onto these (B).
- **Proposal:**
  - `Color.FromHex(0xRRGGBB)`;
  - `ColorX.SrgbToLinear(uint) → Vector3`;
  - `Material.WithColorHex(hex)` with three's semantics, setting the float `ColorLinear`.
  
  Note that `Hex.LinearColor` packs *linear* values into an 8-bit `Color`, which quantises dark tones (see R4).
- **Parity:** `Cols.Shade` rounds with `floor(x+0.5)` on doubles, while `UiColor.Shade` rounds a float lerp. Results can differ by ±1 at .5, and the UI art is pixel-checked. Add a JS rounding mode first.
- **Duplicates:**
  - `Core/Hex.cs` byte-identical in DB and NH;
  - double `SrgbToLinear` in NH `Characters/ThreeGeo.cs:30` and DB `Dungeon/Core.cs:159`.

#### F5. Model template cache and node clone (A + B, P1, M)
- **Where:**
  - `Core/Assets.cs:156-238`: template cache per GLB, the `~hidden` suffix becomes `Visible=false`, a deep `Clone` shares meshes and materials and rebinds skins to the cloned joints, plus `Find`/`Walk`.
  - `Contracts/Interfaces.cs:11-16`: `Ids`, a global atomic counter, because `new SimObject(id, name)` requires an id.
- **Engine today:**
  - `GlbLoader.Load` (`E/Core/GlbLoader.cs:44`) builds a fresh tree on every call and has no cache.
  - There is no `SimObject.Clone`. `PackedScene` instancing is JSON-based.
  - `FindChild` (breadth-first, wildcards) and `Descendants` (`E/World/SimObject.Node.cs:501-534`) cover `Find`/`Walk` (B).
  - `World.NextId` is per world.
- **Proposal:**
  - `ModelCache.Template(path, resolver)` and `ModelCache.Instance(path)`;
  - `SimObject.Clone(CloneOptions { ShareMeshes, RebindSkins, CopyComponents })`. It must keep `MeshComponent.CastShadows/ReceiveShadows`; `Assets.cs:202` drops them today, which blocks R2.
  - a visibility flag read from glTF extras;
  - `new SimObject(name)` with an engine-global id allocator (make `NodeIds` public).
- **Parity:** `FindChild` is breadth-first, so it can return a different node when names repeat. Keep a depth-first option.
- **Duplicates:**
  - NH and DB `Core/Assets.cs` differ by only 4–9 lines;
  - DB `Creatures/CreatureParts.cs:156`;
  - `Ids` is in DB and NH `Contracts/Interfaces.cs`.

#### F6. three.js MatDesc → engine Material, texture cache, export pipeline (C, P1, M)
- **Where:** `Core/Assets.cs:65-154,241-281`. The `MatDesc`/`TexRef` JSON is resolved into a shared registered Material through a texture cache keyed by sRGB and wrap mode.
  
  `BuildMaterial` ignores `AlphaMap`, `Hook` and `VertexColors`.
- **Engine today:** the material JSON reader (`E/Save/SceneSerializer.cs:630-675`) only handles colour, texture, metallic, roughness, emissive, blend, doubleSided, flatShading and uvScale.
  
  It is missing: normal/ORM/emissive/alpha maps, float opacity, side/shadowSide, alphaTest, depthWrite/depthTest, UV offset, and envMapIntensity.
- **Proposal:**
  - Extend the engine material schema to the MeshStandardMaterial field set, or add `ThreeMaterialJson.Load`.
  - Add `TextureCache.Get(path, srgb, wrap)`.
  - Promote the TS export pipeline (`nova-roma/scripts/port-export.mjs` + `src/viewer/port/pipeline.ts`) and its C# loader to an engine tool. Three ports already use it.
- **Duplicates:** identical code in NH and DB `Core/Assets.cs`.

#### F7. Duplicate `RgbaImage`, texture loading options, icon caches (B + C, P2, S)
- **Where:**
  - `Contracts/Types.cs:133-150`: a game `RgbaImage` with a cached `ToTexture`/`Invalidate`, defaulting to non-sRGB, nearest and clamp.
  - `Items/ItemIcons.cs:18-86`: manual StbImageSharp decode, separate sRGB and non-sRGB caches, and a supersampled fallback disc.
  - `Vfx/VfxShared.cs:132-143`: the ramp PNG goes through StbImageSharp and `Texture.Create`.
- **Engine today:**
  - `E/Graphics/Canvas/RgbaImage.cs` exists, but it has no cached texture and defaults to sRGB, repeat and mipmaps.
  - `TextureManager.Get` takes no `TextureOptions`.
  - The UI now re-encodes sRGB textures (`E/Gui/Render/UiDraw.cs:299-301`), which removes the reason for the dual cache.
- **Migration:**
  - Delete the game type. It is also a latent ambiguity, because `Types.cs` imports `BdvEngine`.
  - Add `RgbaImage.Texture(name, opts)` and `Invalidate()`.
  - Add `Texture.Load(path, TextureOptions)`.
- **Parity:** ±1 LSB on icons; check with the item self-test.
- **Duplicates:**
  - NH `Contracts/Types.cs:533`;
  - DB `Props/ItemIcons.cs`;
  - manual PNG decoding in 11 files across the ports.

#### F8. Scene-graph and component ergonomics (C, P2, S)
- **Where:**
  - `Vfx/VfxShared.cs:101-106` (`Live`: visible in hierarchy and attached), with another copy at `Vfx/Smoke.cs:65-67`;
  - `Vfx/Projectiles.cs:319-358` (`BoxOf` = three `Box3.setFromObject`) and `:555-610` (per-kind pools with generation-guarded handles);
  - `Items/ItemsViews.cs:25-44` (hierarchy bounds);
  - `Items/ItemBehavior.cs:12-24` (hand-written `IComponent` no-ops);
  - `Settlement/SpAssets.cs:203-213` and `Buildings/BuildingInstance.cs:95-98` (`ClearChildren`).
- **Engine today:**
  - `SubtreeBounds` exists only in `E/Editor/Picking.cs:256`.
  - `BaseComponent` requires an `IComponentData` (`E/Components/Component.cs:34-50`).
  - There is no `VisibleInHierarchy`, `ClearChildren` or pool.
- **Proposal:**
  - `SimObject.VisibleInHierarchy`;
  - `SimObject.ComputeWorldBounds(relativeTo)`;
  - `SimObject.ClearChildren()`;
  - a parameterless `BaseComponent`;
  - `Pool<T>` with generation handles.
- **Duplicates:** raw `IComponent` in DB `Props/ItemModels.cs:253` and `Props/Props.cs:10`, and NH `Landmarks/LandmarkProps.cs:11`.

### R — Rendering and materials

#### R1. Per-object material state (C + A, P1, M–L) — the single most duplicated rendering pattern
- **Where (≈ 950 lines):**
  - `Characters/CharMats.cs` (318): `RimHook`, hand `Clone` (`:73-93`), and `SwapMaterials` (`:96-124`), which removes and re-adds components.
  - `Creatures/CreatureBase.cs:206-400` (`MatBank`).
  - `Bosses/BossKit.cs:205-349` (`BossMatBank`).
  - `Buildings/BuildingMats.cs:102-264`:
    - `WithHook` makes a hand copy;
    - `InstMats` copies materials per building only so it can pass `uBuild`, `uDamage` and `uFill[8]`;
    - `Release` calls `Flush` ×256.
  - `Settlement/SpAssets.cs:47-56,183-199`.
  - `Settlement/PropModel.cs:231-261` (ghost override walk).
  - `Items/ItemMats.cs:64-79`.
  - `Dungeon/Cutaway.cs:66-84`.
  - `World/Render/ScatterRenderer.cs:139-147` (copies 15 fields by hand).
- **Engine today:**
  - No `Material.Clone`; only `CopyUniformsFrom` (`E/Graphics/Material.cs:389`).
  - `MeshComponent.Material` (`E/3d/MeshComponent.cs:29`) and `SkinnedMeshComponent.Material` (`E/Animation/SkinnedMeshComponent.cs:10`) are read-only. Ports make 42 `RemoveComponent` calls to swap materials.
  - `MaterialManager` has no `Unregister`, so the game calls `Flush` in loops (`CreatureBase.cs:395`, `BuildingMats.cs:118-123`).
  - No per-object uniforms (per-instance values become material copies, which break instancing), no uniform arrays, no subtree override.
  - The hand copies are lossy and already drifting: `Cutaway.cs` skips `ReceiveShadows`, `ShadowSide`, `CustomBlend`, `AlphaMap` and more; `CharMats.cs:75` copies the byte `Color` and loses `ColorLinear`.
- **Proposal:**
  - `Material.Clone(name)`, copying all properties including hooks and uniforms;
  - a settable `Material` on both components;
  - `MaterialManager.Unregister`, or owned instance materials released with their component;
  - a per-object property block (`MeshComponent.Properties`), fed as per-instance attributes when possible;
  - `SimObject.OverrideMaterial(Material?)` with restore (ghost, highlight);
  - `Material.Set(name, ReadOnlySpan<float>/Vector4[])`;
  - a `MaterialFx` controller (`Flash(color, duration, curve)`, `Highlight(on, pulse)`, `Opacity` with blend/depth switching, `EmissiveScale`);
  - optionally a built-in rim/fresnel term.
- **Parity:** visual only. The flash curves differ per bank (k²·1.8 over 0.14 s; pow 1.5; pow 1.4), so the API must take the curve.
- **Duplicates:**
  - DB `Characters/CharMats.cs` (137/318 lines shared) and DB `MatBank`;
  - DH `Models/Monsters/Rig.cs`;
  - NH `Landmarks/LandmarkMats.cs:86-90`, `Demonic/DemonicMats.cs:291,306`, `Village/VilFurniture.cs:71,181`;
  - DB `Props/PropFx.cs:310`.

#### R2. Shadow-off material and template copies (B, P2, S)
- **Where:** about 190 lines:
  - `Structures/Kit/KitRender.cs:29-50` (`#ns` copies);
  - `Structures/Structures.cs:60-117`;
  - `Settlement/SpAssets.cs:24-45,125-143`;
  - `ScatterRenderer.cs:132-151`;
  - `Nature/NatureMats.cs:63-74,137-152`;
  - `Settlement/Scorpio.cs:63`.
- **Engine today:** `MeshComponent.CastShadows` is a per-object `bool?` (`E/3d/MeshComponent.cs:33`). Cast-only overrides stay in the instanced list (`E/Core/MeshRenderer.cs:224-233`).
- **Migration:**
  - Set the override and delete the copy caches.
  - This needs F5's clone to keep overrides.
  - `PORT.md:75` ("needs a non-casting material (copy)") is stale guidance and should be updated.

#### R3. Mirrored-transform workarounds (B + C, P2, S)
- **Where:**
  - `KitRender.cs:120-180` (mirrored mesh copies plus un-mirrored transforms);
  - `Settlement/SpAssets.cs:271-293` (`Flipped` index cache);
  - `Settlement/Farm.cs:66-72`.
- **Engine today:** `WorldEnvironment.FlipMirrored` (`E/Core/WorldEnvironment.cs:98`, handled in `MeshRenderer.cs:976-991`) is off by default, and no game sets it.
- **Migration:** set `FlipMirrored = true` in `Look.Viewer` and delete the workarounds.
- **C:** mirrored draws leave auto-instancing and the flag is global. Split instance batches by determinant sign, then make it the default. As a side benefit, the cutaway's `!gl_FrontFacing` cap colour becomes correct on mirrored decor.

#### R4. Float colour workarounds (B, P2, S)
- **Where:**
  - `Creatures/CrAsset.cs:144-156,194-216` (rebuilds meshes with vertex colours × H as headroom);
  - `CreatureBase.cs:210-223,343-348`;
  - headroom arrays in `Quadruped.cs:181-199`, `Flyer.cs:119-131`, `Arthro.cs:101-111`;
  - `Bosses/BossFlame.cs` (`u_flColor`: "engine byte colour would quantise").
- **Engine today:** `Material.ColorLinear` (`E/Graphics/Material.cs:87`) is an unclamped `Vector4`, bound for every variant.
- **Migration:** set `ColorLinear` and delete the hacks.
- **Parity:** removes 8-bit quantisation, which brings the result closer to TS.

#### R5. Raw OpenGL texture uploads (B, P2, S)
- **Where:**
  - `World/Render/WorldTex.cs:49-63`: R32F through raw GL, with a now-false comment "the engine only uploads RGBA8";
  - `WorldTex.cs:72-84`: dirty-row `TexSubImage2D`;
  - `WorldTex.cs:31-34`: RG8 flow re-encoded as RGBA;
  - `Grass.cs:222-225`.
- **Engine today:** `Texture.CreateData(name, w, h, ReadOnlySpan<float>, TextureFormat.R/RG)` (`E/Graphics/Texture.cs:268`), plus `Update`/`UpdateFrom` with dirty rects.
- **Migration:** mechanical. Drop `using Silk.NET.OpenGL`. No parity risk.
- **Duplicates:** NH `World/View/TerrainView.cs` and `TerrainTextures.cs`.

#### R6. GLSL helper library for hooks and custom shaders (A + B, P2, S–M)
- **Where:**
  - `Vfx/VfxGl.cs:276-335` holds verbatim copies of the engine's `skyColor`, exp² fog, `attenuation`, `lightAt` and `toonNL`. These drift silently when the engine changes (B).
  - `VfxGl.cs:204-312` adds pixel-art helpers (A): `vfxBayer4`, `vfxStepAlpha`, `vfxPost` posterise, `vfxPremul`, `vfxCamBack`.
  - `Vfx/Vfx.cs:192-202` re-derives `uPx`, `uMpp` and `uYSq` from the camera.
  - `Vfx/Decals.cs:40-81` is a hand-written Cook-Torrance + toon loop.
  - `World/Render/Terrain.cs:13-52`: `hash12`, `hash22`, `voronoi`, manual bilinear `texelFetch`. `Water.cs:15-16,86-93` duplicates the same hashes and voronoi, and `Buildings/BuildingMats.cs:83-88` has 3D value noise.
- **Engine today:**
  - hash/noise/fbm exist only for `Materials.Shader` programs (`E/Graphics/GlslMaterial.cs:320-332`);
  - hooks get nothing;
  - there is no include mechanism;
  - `PixelArtSettings` does not expose mpp or pitch to shaders.
- **Proposal:**
  - `SurfaceHook.Includes`, or `#include <bdv/noise|pixel|lighting>`, providing `bdv_hash12/22/33`, `bdv_voronoi`, `bdv_valueNoise3`, `bdv_texelBilinear`, `bdv_flowPhase`, `pxBayer4`, `pxStepAlpha`, `pxPosterize`, `premulOut`, `camBack`, `axisBillboard`, `toonNL` and `hemiAmbient`;
  - auto-bound `u_pxMode`, `u_pxMpp` and `u_pxObliqueY` in every custom program.
- **Parity:** keep the game's own noise functions verbatim (`vh21`, `vnoise`, `fbm2`). The engine's `noise()` uses a different hash.
- **Duplicates:** DB and NH `Vfx/VfxGl.cs` GLSL; DH `Vfx/Shared.cs` (`GLSL_PARS`).
- **Inventory:** every GLSL string in World, Nature, Settlement and Buildings is already a `SurfaceHook` (Terrain ×3, Water/Lava, Grass, Nature `LiveHook`, `SpShader` variants, `DamageHook`, Cutaway). Only Vfx uses its own `MeshShader` (see V1).

#### R7. Shader time (C, P2, S)
- **Where:**
  - `Vfx/VfxShared.cs:26-41` (`VFX_TIME` wall clock plus `ManualClock`);
  - `Core/DevView.cs:127-136` (`--fixeddt` pins `GlslMeshShader.TimeOverride`);
  - six time uniforms pushed every frame: `Terrain.cs:391`, `Water.cs:196-201`, `Grass.cs:180`, `NatureMats.cs:46`, `SpShader.cs:53-61` (four clocks), `PropModel.cs:309` (every prop).
- **Engine today:** `u_time` is a private `Stopwatch` (`E/Graphics/GlslMaterial.cs:48-55`), unrelated to `Time`. Engine `--fixed-dt` / `BDV_FIXED_DT` (`E/Core/Engine.cs:217`) does not drive it, and editor pause or step does not pause it.
- **Proposal:** derive `u_time` from the game clock, so it is paused, time-scaled and follows `FixedDelta`. Add `World.ShaderTime` and `u_dt`. Engine-level issue: deterministic captures of animated shaders currently need each game's workaround.
- **Duplicates:** NH `World/View/TerrainView.cs`, `Nature/NatureMaterial.cs:250`, `Core/DevView.cs:167`.

#### R8. Static batcher / kit builder (A, P1, M)
- **Where:**
  - `Structures/Kit/Kit.cs:65-159`: parts with material key and transform; world-scale box UVs with a grain axis and random offset; tint baked into vertex colours.
  - `Kit.cs:280-343`: merge into at most one mesh per material, folding flat colours into shared white vertex-colour buckets; def/memo caches.
  - `KitRender.cs:83-119`.
  - `Dungeon/Geo.cs:13-77` (`GeoBatch`: quads and face-masked boxes).
  - `Kit/Mats.cs:73-82`.
- **Engine today:**
  - `Geometry.Append/Merge` (`E/Geometry/Geometry.cs:249-279`);
  - `TintBy`;
  - `BoxUV` (dominant axis, no grain axis or offset);
  - `Primitives.Custom` (single material);
  - no static batching.
- **Proposal:**
  - `StaticBatcher.Add(Geometry|BufferGeometry, Material, Matrix4x4, tint?)`;
  - `CollapseFlatColors(buckets)`;
  - `Build() → (Mesh, Material)[]` / `ToSimObject(name)`;
  - `BoxUV(scale, grainAxis, offset)`;
  - a multi-material keyed cache.
- **Parity:** `Kit.Add` draws RNG values per part (`Kit.cs:120,135`). The engine batcher must take precomputed offsets and never draw random numbers itself (`st_kitref`).
- **Duplicates:**
  - DH `Models/Buildings/Kit.cs`, `Models/Dungeon/Kit.cs`, `Models/Furniture/Kit.cs`;
  - DB `Dungeon/Batch.cs:161-348`;
  - NH `Village/VilFurniture.cs`.

#### R9. Parallel three-exact geometry stack (B + C, P1, M–L)
- **Where (≈ 1,375 lines):**
  - `Structures/Kit/KMath.cs` (D3, DQuat, DMat4, Box3);
  - `TGeo.cs` (clone, toNonIndexed, applyMatrix4, computeVertexNormals, merge, mergeVertices);
  - `Gen.cs` (Box … Extrude, ShapeUtils, arc-length curves, Frenet frames, CatmullRom);
  - `Shapes.cs:154-210`;
  - `KitRender.cs:52-81` (interleaver).
- **Why it exists:** TS parity. `Structures/Views/KitRefView.cs` checksums against `meta/st_kitref.json` (2e-4), and the deformers index by vertex number in double precision. The engine's float `Geometry` flips V, so it cannot match.
- **Engine today:** `BdvEngine.Three` already has it, bit-identical to r186:
  - `E/Three/Core/BufferGeometry.cs`;
  - `E/Three/Addons/BufferGeometryUtils.cs` (`mergeGeometries` `:9`, `mergeVertices` `:183`);
  - `E/Three/Geometries/*` and `E/Three/Extras/Curves.cs`.
  
  DH builds its kits directly on these.
- **C — why ports still re-roll it:**
  - There is no public `BufferGeometry → Mesh` path (`GeometryBridge` is `internal`, `E/Three/Renderers/Bridges.cs:245`).
  - three's maths types are classes and clash by name with `System.Numerics`.
- **Proposal:**
  - public `BufferGeometry.ToEngineMesh(colors?)`;
  - `Geometry.FromThree/ToThree` with the V flip;
  - optional value-type `DVec3`, `DQuat` and `DMat4` in `BdvEngine.Three`.
- **Migration risk:** low (same algorithms, `System.Math`).
  - three's `mergeVertices` hashes attributes in name order, while TGeo uses pos/nrm/uv/col order.
  - Class vectors allocate during runtime dungeon builds.
  
  Gate with `st_kitref` and `dng_selftest`.
- **Duplicates:** NH `Characters/ThreeGeo.cs` (579; its `M4.Compose` is character-identical to `DMat4.Compose`); DB `Dungeon/Batch.cs:19-160`.

#### R10. Kit AO and weathering bake (C, P2, M)
- **Where:** `Structures/Kit/Kit.cs:161-276`:
  - 7 fixed golden-angle rays tested against the *other* parts' AABBs, extra boxes and the ground;
  - sky darkening, a dirt band, fbm grime and moss.
- **Engine today:** `Geometry.BakeAO` (`E/Geometry/Geometry.Surface.cs:68-140`) is self-occlusion only, float, with randomised directions; `BakeCavity` also exists.
- **Proposal:** `AoBaker.AddOccluder(Geometry|Bounds)`, a fixed direction set, a ground-only mode, and `Geometry.Weather(opts, noise delegate)`.
- **Parity:** high (exact directions, double maths, `Rngs.Fbm3`). Keep the game version until the engine API accepts those inputs.

#### R11. GLB custom attributes (C, P2, S)
- **Where:**
  - `Nature/NatureData.cs:192-242` re-parses the GLB to read `_AWIND`;
  - `NatureData.cs:163-176` packs it into UVs (1/4096 precision);
  - `Buildings/BuildingMats.cs:14-17` puts `aB` into UVs at export.
- **Engine today:** `GlbLoader` reads only the standard attributes (`E/Core/GlbLoader.cs:206-209`). `Mesh.SetAttribute` and `SurfaceHook.Attributes` exist.
- **Proposal:** import every `_NAME` accessor as `a_name`, shared by clones.

#### R12. Vertex-colour emissive (C, P3, S)
- **Where:** `Nature/Nature.cs:155-235`, `NatureData.cs:134-161`, `NatureMats.cs:78-94`. The game splits glowing triangles into separate meshes with a one-texel-per-triangle emissive atlas, to emulate TS `emissive = vColor·(1−a)·glow`.
- **Proposal:** `Material.EmissiveFromVertex` (None / Rgb / RgbTimesOneMinusAlpha).

#### R13. Construction reveal and placement ghost (A, P2, M)
- **Where:**
  - `Settlement/PropModel.cs:165-220` (bottom-to-top reveal by a height-sorted triangle prefix);
  - `SpAssets.cs:219-269` (ref-counted prefix meshes);
  - a second technique in `Buildings/BuildingMats.cs:131-264` (clip texture with values in UVs);
  - ghosts in `SpAssets.cs:162-173`, `SpShader.cs:160-166`, `BuildingMats.cs:56-67`;
  - the same sub-range need in `Nature/Nature.cs:250-262` and `NatureObject.cs:90-100`.
- **Engine today:** `Mesh.SetDrawRange` (`E/3d/Mesh.cs:54`) is per *mesh*, so a shared mesh cannot be drawn partially per object.
- **Proposal:**
  - `MeshComponent.DrawStart/DrawCount`, keeping meshes shared;
  - `RevealHooks.ByHeight(u_reveal)`;
  - `Materials.Hologram(color, scan)` together with R1's subtree override.
- **Parity:** keep whole-triangle prefixes (TS `drawRange` semantics) rather than per-pixel discard.

#### R14. SurfaceHook `#define` variants (C, P3, S)
- **Where:** `Settlement/SpShader.cs:63-82` builds one hook per flag combination and re-sets shared uniforms on each.
- **Proposal:** `SurfaceHook.Variant(params string[] defines)`, cached and sharing `SharedUniforms`.

#### R15. Skinned culling bounds (C, P2, S)
- **Where:** `Bosses/BossBase.cs:153-156` moves part nodes every frame by the root-bone displacement so cull bounds follow flying or lunging bosses.
- **Engine today:** `E/Core/MeshRenderer.cs:238-240` uses rest bounds with a fixed 0.5 m pad.
- **Proposal:** refit the bounds from the joint palette, or add `SkinnedMeshComponent.BoundsJoint/BoundsPadding`.

#### R16. CPU skinned geometry (C, P2, M)
- **Where:** `Characters/BodyParts.cs`:
  - `:8-17` `GeoData` (positions, normals, colours, joints, weights);
  - `:171-245` `Assemble` (cull covered triangles, merge by bucket, compact);
  - `:341-370` hand-interleaving with `Mesh.SkinnedFloatsPerVertex`.
- **Engine today:** `Geometry` has no joints/weights, and its `ToMesh` is non-skinned.
- **Proposal:**
  - `Geometry.Joints/Weights`, preserved through `Merge`/`Append`;
  - `RemoveTriangles(pred)` + `Compact()`;
  - `ToMesh(skinned: true)`.
- **Duplicates:** NH `Beasts/BeastBatch.cs`, `Characters/VillagerView.cs`, `Demonic/DemonTube.cs`; DB `Characters/Fp/FpRig.cs`.

#### R17. Light pool (C, P1, M)
- **Where:**
  - `Game/LightPool.cs` (185):
    - scores sources by distance − range·0.35 − priority·6 with a view bias;
    - 24 `LightComponent` slots reassigned every 0.12 s, with weight fades instead of popping;
    - value-noise flicker, TTL flashes (max 6), day `AmbientScale`, and a `LitAt` gameplay query (used by `Spawner.cs:59,107`).
  - Hand-written copies: `Dungeon/Views/DungeonViews.cs:36-43,112` (anchors → lights + flicker) and `Vfx/VfxViews.cs:27-93` (a mini 6-light flash pool).
- **Engine today:** the 32-light selection (`E/Core/MeshRenderer.cs:358-376`):
  - is hard-switched (pops);
  - has no flicker, flash or global dimming, and no "is lit" query;
  - is centred on the camera *position*, which in pixel-art mode sits about 120 m back rather than on the player.
  
  `LightPool2D` exists only for Battlemap.
- **Proposal:**
  - `LightComponent.Flicker/Seed`;
  - selection crossfade (~0.15 s);
  - `World.FlashLight(pos, color, intensity, range, duration)`;
  - `Environment.LightFocus` + view bias;
  - light groups with an intensity scale;
  - `Lighting.IsLit(pos, min)`.
- **Duplicates:** DB `Game/LightPool.cs` (191, near-identical); DH `Gfx/Lights.cs`.

#### R18. three.js light rig and pixel framing with the pass off (C, P3, S)
- **Where:** `Core/DevView.cs:150-236` (`Look.Viewer`, `Look.FrameCamera`):
  - HemisphereLight → `Ambient`/`AmbientGround` × I/π;
  - three's RoomEnvironment as a measured `AmbientCube`;
  - `FrameCamera` duplicates the PixelArt framing maths for the `--px0` (pass off) case (`:160-174`).
- **Proposal:**
  - `AmbientCube.ThreeRoomEnvironment(intensity)`;
  - `env.SetHemisphereThree(sky, ground, I)` (today the formula is only in AGENTS.md prose);
  - `PixelArt.FrameCamera` should frame identically when `Enabled = false`.
- **Duplicates:** NH `Core/DevView.cs` `Look` (Battlemap rig).

#### R19. Portrait post-process (B + C, P2, S)
- **Where:** `Characters/Portrait.cs:52-153`:
  - calls the legacy `Snapshot.Render`;
  - decodes Reinhard and gamma by hand;
  - applies three's Neutral tonemap and sRGB by hand;
  - then does an outline, nearest upscale and fills.
- **Engine today:** `SnapshotOptions { Output = Display, Tonemap = TonemapMode.Neutral }` (`E/Graphics/Snapshot.cs:26`) does this exactly. No game uses it yet.
- **Migration:** use `SnapshotOptions`. The image ops go to U2. No self-test covers portraits; expect ±1–2 levels.
- **Duplicates:** NH `Beasts/BeastPortrait.cs`, `Monsters/MonsterPortrait.cs`, `Characters/Portrait.cs`, `Fiends/FiendPortrait.cs`; DH `Icons/Thumbs.cs:73`.

### V — VFX

#### V1. Raw-GL VFX render path (B + C, P1, M)
- **Where:**
  - `Vfx/VfxGl.cs:22-202`: `VfxShader : MeshShader` intercepts `SetObject`, sets premultiplied `glBlendFuncSeparate` and polygon offset, and calls a registered `IVfxDraw` that binds its own VAO/VBO/IBO and issues `glDrawElements(Instanced)`. The engine draws a degenerate ±5000-bounds `Dummy` mesh.
  - Draw blocks in 9 files: `Particles.cs:362-408`, `Fire.cs:317-342`, `Trails.cs:187-213`, `Beams.cs:119-154`, `Bolts.cs:206-239`, `Decals.cs:194-223`, `Rings.cs:109-141`, `Telegraph.cs:154-184`, `Weather.cs:214-261`.
  - About 128 raw GL call sites.
- **Why:** the header (`VfxGl.cs:4-10`) says engine blending is Alpha/Additive only. That is **stale**; the code was copied from DarkerBelow.
- **Engine today:**
  - `Material.CustomBlend` (`E/Graphics/Material.cs:224`, premultiplied via `BlendState(One, OneMinusSrcAlpha)`);
  - `Material.PolygonOffset`;
  - `Mesh.InstanceCount` (`E/3d/Mesh.cs:331`);
  - interleaved `MeshAttributeBuffer` with `AddUpdateRange`;
  - `Mesh.UpdateVertexData` (`:392`), `SetDrawRange` (`:54`), `FrustumCulled` (`:388`).
- **Remaining gaps (C):**
  - `Materials.Shader` gets only 5 custom-attribute slots (`E/3d/MeshAttributes.cs:157`). The 12-slot `PoolStaticWide` (`:160`) is used only by the three.js path, and particles need 10 vec4 lanes.
  - No per-object uniforms (relates to R1).
  - No `Mesh.UpdateIndexData` (needed for bolt branches).
  - No pixel uniforms (relates to R6).
- **Migration:** each system becomes a `MeshComponent` with `InstanceCount` and a `Materials.Shader` + `CustomBlend` material.
- **Parity:** the VFX self-test asserts node and draw counts (`VfxViews.cs:470`), and render order must be kept via `RenderOrder`. No RNG impact.
- **The current path is also fragile:**
  - it depends on `SetObject` running immediately before the draw;
  - its GL objects are never deleted;
  - the static `Draws` dictionary keeps materials alive forever.
- **Duplicates:** DB `Vfx/VfxGl.cs` (≈ 177 identical lines) and NH `Vfx/VfxGl.cs` (same design). DH avoided it by using the Three path.

#### V2. GPU analytic particle pool (C, P1, L)
- **Where:**
  - `Vfx/Particles.cs:19-409`:
    - one global 16,384-slot ring buffer, 10 vec4 per particle, written once at `Emit`, dirty-range uploads;
    - the vertex shader evaluates gravity, exponential drag, turbulence, orbit, ground bounce, wind, size and colour ramps (or stepped ramps), stretch, flat-on-ground, lit factor, 8×6 atlas frames and pixel-mode sprite clusters;
    - additive and normal particles share one draw;
    - fluent `Emitter` templates.
  - Emission helpers: `Effects.cs:46-100`, `Projectiles.cs:416-430` (distance-spaced), `Fire.cs:232-268`, `Smoke.cs:72-80` (prewarm).
- **Engine today:** `E/Graphics/ParticleSystem3D.cs` is a CPU, per-emitter component:
  - default 256 particles;
  - one texture, Alpha/Additive only;
  - start→end size and colour (byte colours, so no HDR);
  - no fire-and-forget emission into a shared pool;
  - no atlas, ramps, bounce, wind, stretch, delay/prewarm, premultiplied mix or pixel mode.
- **Proposal:** `BdvEngine.Graphics.Vfx.GpuParticles`:
  - `ParticlePool(capacity, atlas, cols, rows, ramps)`;
  - `ParticleTemplate`;
  - `pool.Emit(t, pos, vel)`;
  - `EmitBurst/Sphere/Ring/Disc/Along/Rate`;
  - globals `Wind` and `LightTint`;
  - an injectable RNG delegate.
  
  Build it on V1's primitives.
- **Parity:** emission uses `Random.Shared` (TS `Math.random`), so it is not seeded. The self-test counts depend only on emission counts.
- **Duplicates (four copies of one design, all with `class Emitter`):** DB `Vfx/Particles.cs` (≈ 265 identical), NH `Vfx/Particles.cs` (≈ 192), DH `Vfx/Particles.cs` (on Three).

#### V3. Ribbons, trails, lightning, axis billboards (A, P1, M)
- **Where:**
  - `Vfx/Trails.cs` (220): swing ribbon from base/tip samples, its own Catmull-Rom subdivision, age fade, pool of 8 with oldest-steal;
  - `Vfx/Bolts.cs` (240): midpoint-displacement lightning with branches, regenerated every 45–75 ms, camera-facing strip;
  - axis billboards in `Beams.cs:15-28` and `Projectiles.cs:87-128`.
- **Engine today:** nothing. `ParticleSystem3D` itself says trails want a ribbon primitive. `CatmullRomCurve3` exists but is unused here.
- **Proposal:**
  - `RibbonComponent` (`AddPoint(pos, width)` / `AddEdge(a, b)`, `Lifetime`, `Subdivisions`, `FaceCamera`, width/alpha over age, preallocated with `SetDrawRange`);
  - `TrailComponent` for sockets;
  - `Lightning.Build(from, to, rng, branches, octaves)`.
- **Duplicates:** DB `Vfx/Bolts.cs` (only 6 lines differ) and DB `Vfx/Trails.cs` (≈ 204/220 identical); NH `Vfx/Ribbons.cs`.

#### V4. Pooled ground decals (A, P2, M)
- **Where:**
  - `Vfx/Decals.cs` (≈ 180 generic): 96-slot ring with per-instance quaternion, atlas frame, alpha, roughness and tint; fade and grow-in; random spin and depth stagger; "hurry the oldest" when nearly full; hand-written lighting.
  - Delayed decals in `Vfx/Vfx.cs:52-54,92-96,210-217`.
- **Engine today:** the building blocks exist (`InstancedMeshComponent.SetInstanceAttribute`, `SurfaceHook`, `PolygonOffset`), but there is no decal system.
- **Proposal:** `DecalPool(atlas, cols, rows, capacity).Add(pos, normal, frame, size, life, grow, alpha, tint, roughness)`, lit through a SurfaceHook.
- **Parity:** engine lighting brings shadows and the exact BRDF, so a slight look change.
- **Duplicates:** DB `Vfx/Decals.cs` (≈ 197 identical); DH `Vfx/Decals.cs`.

#### V5. Timed effect pool (A, P2, S–M)
- **Where:** `Rings.cs:61-141`, `Beams.cs:66-154`, `Telegraph.cs:62-184`. The oldest-steal code at `Rings:80-82`, `Beams:89-91` and `Telegraph:118-120` is identical. The telegraph disc conforms to the ground (`:74-103`).
- **Proposal:**
  - `TimedEffectPool(capacity, mesh, material)` holding per-slot material instances (or R1 property blocks), auto-setting `u_progress` and `u_seed`;
  - the disc mesh becomes `Geometry.Ring(...).Warp(ground)`.
- **Duplicates:** DB `Vfx/Rings.cs`; DH `Vfx/Telegraph.cs`.

#### V6. Weather volumes (A, P2, M)
- **Where:** `Vfx/Weather.cs` (≈ 200 generic; the layer table at `:104-123` is data):
  - one instanced draw per layer;
  - seeds wrap in a box around the focus (`mod` in the vertex shader);
  - wind, wander, twinkle, stretch, edge fade;
  - kind crossfade;
  - CPU rain splashes on terrain.
- **Proposal:** a `WeatherVolume` component plus `Weather.Set(kind, intensity, fade)`.
- **Duplicates:** NH `Vfx/Weather.cs` (a different implementation).

### W — World

#### W1. Chunked terrain (C, P1, L)
- **Where:**
  - `World/Render/Terrain.cs:222-453`: 64 m chunks; LOD steps of 1/2/4/8 m; skirts; contour-adaptive diagonals; index cache; a build budget of 3 meshes per frame with LOD0 eviction; `Prewarm`.
  - `World/Gen/Grid.cs:24-53`: clamped double bilinear sampling.
  - `World/WorldQueries.cs`: `NormalAt` (146-153), `SlopeAt` (111-116), adaptive-march + bisection `Raycast` that also hits bridge decks (173-206).
  - `World/WorldGen.cs:117-162`: `PaintGround`, `ClearArea`.
  - `WorldTex.cs:65-84`: dirty control-map upload.
  - `Terrain.cs:13-22`: GLSL `terrainH`.
  - `Gen/Height.cs:474-502`: `FlattenDisc`.
- **Engine today:** `E/3d/HeightmapTerrain.cs` is a single mesh:
  - resolution ≤ 256 (`:32`), centred on the origin;
  - vertex-colour texture;
  - `SampleHeight` only.
  
  `TerrainCollider` raycasts with a fixed step.
- **Proposal** (`E/3d/Terrain/`):
  - `HeightField(float[]/double sampler, w, h, cell, origin)` with `Sample` (including a double-exact overload), `Normal`, `Slope`, `Raycast(…, overlay, adaptiveStep)`, `FlattenDisc`;
  - `TerrainChunks(heightField, chunk, lodSteps, skirt, material)` with `Update(camera, focus, budget)`, `Prewarm`, eviction;
  - `ControlMap.Paint(...)` + `Flush()` built on `Texture.UpdateFrom`;
  - an auto-declared `bdv_terrainH`;
  - `TerrainCollider` over a `HeightField`;
  - a `FrameBudget` job queue.
- **Parity:** `Sample1` feeds world generation, which is hashed. Keep the double, JS-clamped form, or keep the game's copy for generation only.
- **Duplicates:** Valheim (`HeightmapTerrain`), NH `World/View/TerrainView.cs`, DH `Terrain/Chunk.cs`.

#### W2. Scatter field (A, P1, M–L)
- **Where:**
  - `World/Render/ScatterRenderer.cs`: CSR cell index (55-90); per-cell radius and frustum culling with its own `Frustum` (181-200); lazy creation under a ms budget with a prefetch ring (203-219); pooled nodes per kind/variant/LOD; distance LOD; per-item hiding.
  - `WorldGen.cs:142-162`: hide inside a rotated rectangle.
  - `World/Gen/Fields.cs:239-250`: ad-hoc buckets.
- **Engine today:**
  - auto-instancing;
  - per-object `LodComponent`;
  - `InstancedMeshComponent` with one bounds per component;
  - `Physics/SpatialHash` is internal (`E/Physics/SpatialHash.cs:39`).
- **Proposal:** `ScatterField`:
  - `Add(proto, pos, yaw, scale, payload)`;
  - `Prototype { Parts, LodParts, LodDistance }`;
  - `CellSize`;
  - `Update(camera, focus, radius)`;
  - `BudgetMs`, `PrefetchRadius`;
  - `SetHidden`, `HideInArea`;
  - per-instance attributes.
  
  Also a public `SpatialGrid2D<T>` (CSR).
- **Parity:** none (render only).
- **Duplicates:** NH `Nature/NatureLayer.cs`, which packs per-instance state into translation Y for lack of instance data.

#### W3. Day/night environment cycle (A, P1, M)
- **Where:** `World/Env.cs:13-139`:
  - 12 keys of sun colour, intensity and direction, hemisphere, environment intensity, zenith and background;
  - smoothstep interpolation;
  - `Night01`;
  - biome grade blending;
  - applied to Sun, Ambient/AmbientGround, `AmbientCube` (in place), Reflections, `SkyGradient` and `PixelArt.LightDirView`.
- **Engine today:** `WorldEnvironment` has every target, but nothing drives them over time.
- **Proposal:** `DayNightCycle { List<EnvKey> Keys; Interpolation; Apply(env, time01, grade); Night01; SyncPixelLightDir(camera) }`, with no per-frame allocations. Pairs with G5's `GameClock.DayCycle`.
- **Duplicates:** Valheim `ValheimGame.cs:492-518`; NH `Kernel/Clock.cs:57-76`.

#### W4. Wind and sway hooks (A, P1, S–M)
- **Where:**
  - `Nature/NatureMats.cs:26-47,104-133`: shared wind clock, rotating direction, trunk bend + clump wobble from per-vertex `aWind`, position-based gusts, scale compensation; shadows sway too.
  - `Settlement/SpShader.cs:111-134` (`SP_WIND`, `SP_BANNER`).
  - `Grass.cs:62-67`.
  - `VfxShared.Wind`.
- **Engine today:** `SurfaceHook` can express all of it, and the AGENTS.md wind recipe exists, but there is no built-in wind state or sway hook.
- **Proposal:**
  - `WorldEnvironment.Wind` (Direction, Strength, Gust, Time), auto-bound as `u_wind*`;
  - `FoliageHooks.TreeSway(attr)`, `HeightSway(amp)`, `Cloth(uvAxis)`, composable;
  - a standard `a_wind` attribute (with R11).
- **Parity:** the formulas are copied from TS, so the engine hooks need to accept a custom body.
- **Duplicates:** NH `Nature/NatureMaterial.cs` (the same `natWind`).

#### W5. GPU grass field (A, P2, M)
- **Where:** `World/Render/Grass.cs`:
  - 4 m window patches re-snapped around the focus;
  - jittered tufts with rank thinning;
  - a `WorldVertex` hook that places blades on the terrain from density/height/colour textures;
  - radius fade, wind and bend;
  - a 128² toroidal trample map with decay.
  
  Its bounds hack (`:167-169`) should use `Mesh.FrustumCulled` or `SetBounds` (B).
- **Proposal:** `GrassField` + `TrampleMap`, with an injectable layout or RNG (the tuft layout uses rng 4242).

#### W6. Water and lava (A, P2, M)
- **Where:**
  - `World/Render/Water.cs:115-208`: chunked meshes from a 2 m level grid, skipping cells under the terrain, plus a sea plane;
  - GLSL at `:13-112`: depth bands, foam, flow-advected sparkles, lava crust;
  - `WorldTex.cs:31-34`: RG8 flow re-encode (B: `CreateData` supports RG).
- **Proposal:** `WaterSurface.BuildFromLevels(level, ground, cell, chunk)`, a `FlowMap`, and GLSL `bdv_flowPhase` / `bdv_shoreDepth` (with R6).
- **Duplicates:** DH `Terrain/Chunk.cs`, NH `TerrainView.cs`, Valheim `BuildWater`.

#### W7. Scatter placement primitives (A, P3, S)
- **Where:** `World/Gen/Scatter.cs:44,70-107,131-141` (occupancy grid, disc test and mark, jittered-grid iterator).
- **Proposal:** `Placement.JitteredGrid`, `OccupancyGrid`, `PoissonDisk`.
- **Parity:** keep exactly two `rng()` calls per cell, made before the callback.

#### W8. World-map rasteriser (B, P2, M)
- **Where:** `World/MapPainter.cs:200-451`. `MapCanvas` draws AA capsule strokes, dashes, circles, radial gradients and supersampled polygons; `MapLabels` blits rotated glyph sprites exported from TS.
- **Engine today:** `Canvas2D` (Chrome-exact) has `setLineDash`, gradients, `fillText` with atlas fonts and `ToRgbaImage`.
- **Migration:** port `map.ts` call by call. Map pixels change but get closer to TS; the map is not hashed.
- **Duplicates:** DB `Ui/Core/Svg.cs`, DH `Art/PCanvas.cs`, plus U2.

### G — Gameplay systems

#### G1. Grid pathfinding and path following (A, P1, M)
- **Where:**
  - `Game/Nav.cs` (222):
    - 8-connected A*, octile heuristic, no corner cutting;
    - float32-stored heap with double arithmetic;
    - stamp scratch arrays;
    - Bresenham string-pull;
    - `NearestFree`;
    - collider rasterisation with team-dependent costs.
  - Path following written twice: `Citizens.cs:136-161` and `Creature.cs:339-377`, plus stuck-sidestep at `Creature.cs:199-207`.
  - A second A* + heap in `World/Gen/Roads.cs:62-109,301-339`.
- **Engine today:** navmesh only (`E/Navigation`; rectangles baked from the global PhysicsWorld). It has no cost grid, per-agent rules or grid path follower.
- **Proposal:**
  - `GridPathfinder(w, h, cost: byte[]+LUT | Func<int,double>)` with `Diagonal`, `NoCornerCut`, `HeuristicWeight`, `MaxIter`, `Float32Keys`, `FindPath`, `NearestPassable`, `StringPull`, `Rasterize(shapes, agentR, classify)`;
  - a public `BinaryHeap` with documented tie order;
  - `GridPathFollower`, or `NavAgent(IPathProvider)`.
- **Parity: high.** `--selftest determinism` checks NavGrid rebuilds and A* paths against TS. Keep:
  - the neighbour order `DX=[1,-1,0,0,1,1,-1,-1]`;
  - `<=`/`>=` heap ties;
  - the heuristic formula;
  - the `NearestFree` scan order;
  - the `ClearLine` rule.
  
  The road heap stores float keys with strict `<`, and roads feed the world hash.
- **Duplicates (6 implementations):** DB `Dungeon/Nav.cs` (356), NH `Kernel/Path.cs` (236), NH `World/Gen/Grid.cs:245`, DH `Kernel/Path.cs` (173), ColonySim `LocalAStar.cs` and `Sim.Pathfinder.cs`.

#### G2. Grid, field and polyline utilities (A, P2, M)
- **Where:**
  - `Roads.cs:111-156` (line-of-sight pull, Chaikin ×3, resample) and `:237-299` (polyline distance raster, `DistSeg`);
  - `Height.cs:291-320` (`RasterPaths`);
  - `Fields.cs:29-80` (walk grid, BFS);
  - `Plan.cs:166-210` (2D Catmull-Rom, resample by step);
  - `Dungeon/DungeonGen.cs:268-301` (collider → walk-grid raster) and `:367-391` (connectivity flood fill);
  - `Dungeon/Arch.cs:200-216,469-477` (row-run box colliders, written twice), `:292-310` (marching squares), `:322-379` (blur, bilinear);
  - `Dungeon/Layout.cs:166-203` (carve rect/ellipse/thick line).
- **Engine today:** `FloatMap` is texture-space and wraps; curves are float with count-based spacing.
- **Proposal:** `BdvEngine.Grids`:
  - `Grid2D<T>`;
  - `GridOps.FloodFill/Bfs/Chamfer/Components/Carve*`;
  - `GridRaster.Circle/OrientedBox`;
  - `GridColliders.MergeRuns`;
  - `MarchingSquares.CellPolygons`;
  - `ScalarGrid` (double, Blur, SampleBilinear, float32-rounding option);
  - `Polyline2D` (double `ResampleStep`, `Chaikin`, `CatmullRom`, `RasterDistance` with first-segment-wins ties).
- **Parity:** RNG-free, but the world and dungeon hashes depend on iteration order and precision.
- **Duplicates:** NH `World/Gen/Grid.cs:31-194`; DB `Dungeon/CellGrid.cs`.

#### G3. 2D collision world and spatial hashes (C + A, P1, M–L)
- **Where:**
  - `Game/Physics.cs:15-202`: circles and rotated boxes with height and owner; 4 m sparse hash; stamp-deduped `Query`; `Penetration` (circle vs OBB); 3-iteration slide `Move`; stepped `Segment` cast; `LineOfSight`. There are separate world and dungeon instances.
  - A second id hash in `Game/Nodes.cs:83-146,410-425`.
  - Linear actor scans that allocate per call: `GameApp.cs:350-377`.
- **Engine today:**
  - `PhysicsWorld` is one static, global 3D world with AABB/sphere/capsule colliders on `SimObject`s and no OBB.
  - `SpatialHash` is internal and collider-only.
  - `Utils/Collision.cs` has no penetration vectors.
- **Proposal:**
  - an instantiable `CollisionWorld2D` (`AddCircle`/`AddBox(rot)`, `Query`, `Penetration`, `MoveCircle`, `SegmentCast`, `LineOfSight`, deterministic order);
  - a public `SpatialHash2D<T>` with list-filling queries.
- **Parity:** `Move` resolves overlaps sequentially, so query order (ix outer, iz inner, insertion order) is part of the result. The determinism self-test checks sliding and segment casts.
- **Duplicates:** NH `Kernel/Tiles.cs:77`, DB `Dungeon/Collision.cs` (391), ColonySim `SpatialHash<T>`.

#### G4. Saves and settings (C, P1, S)
- **Where:**
  - `Game/SaveStore.cs` (69): atomic write, `DirOverride` for tests, slot files, a `meta.json` index, `settings.json`.
  - `Game/State.cs:179-195`: JS-like JSON options.
- **Engine today:** `E/Save/SaveManager.cs`:
  - fixed `JsonSerializerOptions` (`:21`);
  - forced `<app>/Saves` root with no override;
  - no index or settings helper;
  - Delete+Move instead of an atomic replace;
  - throws instead of logging.
- **Proposal:**
  - `SaveManager.Init(app, subfolder)`, `RootOverride`;
  - `Save/Load<T>(…, options)`, `TryLoad`;
  - `SaveIndex<TMeta>`, `UserSettings<T>`;
  - `JsonFormat.JsLike`.
- **Parity:** keep camelCase and omit-null so TS-format saves still load. Moving the save location needs the subfolder option.
- **Duplicates:** NH `Kernel/Save.cs` (the same `WriteAtomic`/`DirOverride`), DB `Game/Profile.cs`, DH `Kernel/Save.cs`.

#### G5. Game clock, timers, coroutines (A, P2, M)
- **Where:** `GameApp.cs`:
  - `_time`, `After` and a reverse-order timer loop (`:69-83,225,1357-1361`);
  - hit-stop (dt×0.08);
  - pause while panels are open;
  - `AdvanceTime` with dawn-crossing `OnNewDay` (`:1233-1256`);
  - frame-sliced loading by `yield return` behind a loading screen (`:486-548,1275-1278`).
  
  Also `SelfTests.cs:88-135` and `Items/ItemModels.cs:255-268` (prewarm with progress).
- **Engine today:** `Tweens.Delay/Every` is one global wall-time list with no pause, scale or groups. `Time` has no scale. There are no coroutines.
- **Proposal:**
  - `GameClock` (Paused, TimeScale, `HitStop`, `After`/`Every`, `Clear`, optional `DayCycle` with `OnDawn`/`OnNewDay`);
  - `Coroutines.Start/RunToCompletion/Wait(seconds, clock)`;
  - `LoadingTask` (progress).
- **Parity:** timers due in the same frame fire in reverse insertion order; keep that.
- **Duplicates:** NH `Kernel/Clock.cs`. IEnumerator flows also appear in DB, NH and DH test code.

#### G6. Input layer (C, P2, M)
- **Where:** `Game/GameInput.cs` (127):
  - DOM `code` → `Key` map;
  - `SetVirtual`/`Tap`/`VirtualMouse`/`AddWheel`;
  - sub-frame tap edges;
  - mouse presses that only count when they start outside the UI;
  - `Headless`, `Enabled`.
  
  Bindings are hard-coded in `Player.cs` and `GameApp.cs:1330-1335`.
- **Engine today:** an action map exists (`E/Project/Input.cs:101-216`, simulated press/release). DOM key names are internal (`E/Dom/Input/KeyNames.cs`), and `InputManager.InjectRaw` is internal.
- **Proposal:**
  - DOM-code aliases in `Input.AddAction`;
  - `Input.Tap(action)`;
  - `InputManager.Headless`;
  - a public `InjectRaw`;
  - UI-capture-at-press gating.
- **Duplicates:** DB `Game/GameInput.cs` (same API); DH `Kernel/Game.cs:502-520`.

#### G7. Top-down follow camera and shake (A, P2, S)
- **Where:** `GameApp.cs:84-87,234,1463-1489`:
  - cursor lead (×0.18, capped at 10 m);
  - boss framing blend;
  - wheel zoom of mpp ×1.08 with clamps;
  - trauma shake (decay 2.2/s, squared amplitude), applied through `Look.FrameCamera`.
- **Proposal:** `TopDownFollowCamera : ICameraController` (Target, LeadTarget/Factor/Max, `FramingTarget`, mpp-aware `Zoom`, `Shake(amount)`). Offer both `min(1, dt·k)` and exponential damping, because the TS uses the former.
- **Duplicates:** shake in DB `Game/Raid.cs:559` and NH `Game/NetherApp.cs:172`.

#### G8. Mode-aware projection and picking (C, P2, S)
- **Where:**
  - `GameApp.cs:1513-1531`: framebuffer scale, then PixelArt or plain `WorldToScreen`/`ScreenRay`;
  - `:1368-1378`: terrain ray with a ray–plane fallback;
  - `:1533-1566` and `Items/ItemsViews.cs:48-80`: world labels.
- **Engine today:**
  - Callers must dispatch by render mode and handle DPR themselves.
  - `Gui.Context.WorldToUi` (`E/Gui/Context.cs:59-66`) uses the camera's own `WorldToScreen`, ignoring PixelArt's sub-pixel shift and art-grid framing. AGENTS.md:3106 says to use `PixelArt.WorldToScreen` instead, so `FloatingNumbers` is slightly misplaced in pixel-art games: an **engine bug**.
  - `Ray` has no plane intersection.
- **Proposal:** `World.WorldToScreen/ScreenRay` dispatching PixelArt/Battlemap/plain; fix `WorldToUi`; `Ray.IntersectPlane/IntersectY`; `Gfx.PixelRatio`; a `WorldLabels` widget.
- **Duplicates:** hand-written DPR expressions in DB `Ui/GameUi.cs:219` and 4 NH view files.

#### G9. Slot inventory model (C, P2, M)
- **Where:**
  - `State.cs:198-266`: `AddTo`, `CountIn`, `RemoveFrom`, `SpaceFor`, `EmptySlots`, `SortSlots`;
  - `GameApp.cs:631-764,837-856`: slot refs, move/swap/merge, split, quick-move, sort, `Fits`.
- **Engine today:** `Gui/Game/InventoryGrid` is a UI widget (Tetris grid) with no headless slot/stack model.
- **Proposal:** `SlotContainer<TStack>` + an `IItemContainer` adapter.
- **Parity:** removal from the end, add order and the category-then-id sort decide the economy/flow self-tests.
- **Duplicates:** DB `Game/Inventory.cs`.

#### G10. Interaction prompts (A, P2, M)
- **Where:**
  - `Player.cs:7-17,587-627`: candidates (pos, radius, label, hold, priority, disabled, action); score = d + min(dc, 6)·0.35 − priority within 1.8 m; hold progress and cancel;
  - collector `GameApp.cs:1206-1229`, with providers in 5 files.
- **Proposal:** `InteractionSystem` (providers fill a reusable list; pluggable scoring; hold state machine; prompt view model).
- **Parity:** the scoring decides which action fires in the flow tests.
- **Duplicates:** DB `Game/Raid.cs:34,107,896-928`.

#### G11. Building placement (A, P2, M)
- **Where:**
  - `GameApp.cs:7-15,1021-1078` (ghost, snap, R/RMB/Esc/LMB, shift-repeat);
  - `Buildings.cs:25-32` (quarter-turn footprint), `:115-122` (lowest-corner base), `:238-265` (4-neighbour wall connection mask), `:289-315` (slope sampling, footprint overlap);
  - `Nodes.cs:382-396`.
- **Proposal:** `PlacementTool` (ghost, `Footprint.Rotated`, half-up `Snap`, validity tint, input) plus `Footprint.Overlaps`, `SlopeUnder(heightFn)`, `LowestCorner`, `ConnectionMask4`.
- **Parity bug found:** `GameApp.cs:1049` snaps with `MathF.Round` (banker's rounding), while TS `game.ts:887` uses `Math.round`. Exact .5 cursor positions snap differently. This is independent of any engine work.
- **Duplicates:** NH `Game/NetherApp.cs:409` (`CanPlace`); DH `Ui/World.cs` (ghost/drag/rotate + `canPlace`).

#### G12. Status effects and stat modifiers (A, P3, M)
- **Where:** `Game/Actor.cs:30-121` (timed statuses refreshed by max, 1 s tick, modifier sum) and `State.cs:293-347`.
- **Proposal:** a `StatusEffects` component + `StatSheet`.
- **Parity:** keep reverse iteration and the max-refresh rule.
- **Duplicates:** DH `Kernel/Status.cs`, `Kernel/Stats.cs`; DB `AddStatus`.

#### G13. Proximity activation and instance promotion (A, P3, S–M)
- **Where:**
  - `Game/Pois.cs:79-97` (activate/deactivate radii plus a fight veto);
  - `Game/Nodes.cs:405-452` (want-set streaming every 1 s);
  - `Nodes.cs:224-239,461-476` (promote a scatter instance to an object when hit, demote when idle).
- **Proposal:** `ProximitySet<TKey>` (enter/exit radii, tick, veto) and an instance-promotion helper for W2.

#### G14. Fog-of-war reveal mask (A, P3, S)
- **Where:** `GameApp.cs:92-96,525-530,1409-1461`: 8 m bitmask, circle reveal, base64 persistence, alpha image for the map.
- **Proposal:** `RevealMask`.
- **Parity:** the save field must stay byte-compatible.

#### G15. Gameplay maths helpers (B + A, P3, S)
- **Where:**
  - `Actor.cs:180-212` (InArc, atan2(sin, cos) wrap, `min(1, dt·k)` lerps, +Z yaw);
  - `Projectiles.cs:36-53` (ballistic launch);
  - `Buildings.cs:1013` (lead aim);
  - `Vfx/VfxShared.cs:44-77` (`RandDir`, `ConeDir`, `PerpBasis`);
  - `Core/Rng.cs:128-137` (`Damp`, `AngleDiff`, `SmoothStep`, duplicating `MathX`);
  - `Bosses/BossKit.cs:14-51`;
  - `Settlement/Scorpio.cs:93-96`, `Defense.cs:91-92`, `Nature/NatureObject.cs:102-104`, `World/Env.cs:141`;
  - a hand-written weighted pick at `Spawner.cs:52-56`, although `Rand.Weighted` exists.
- **Engine today:** `MathX` has `Damp`, `DeltaAngle`, `Approach`, `SmoothStep` and `YawOf`. `YawOf` uses a −Z convention; the game's models face +Z.
- **Proposal:** `MathX.InArc`, `YawToward(dx, dz, Forward.PlusZ)`, `RotateY`, `FrameLerp`, `RandomUnitVector`, `RandomInCone`, `OrthoBasis`, double overloads; `Ballistics.SolveLaunch/Lead`.
- **Parity:** `DeltaAngle` (fmod) and atan2(sin, cos) differ in the last bits near ±π, which can flip `InArc` hits in the combat test. `Rngs.Damp` and `MathX.Damp` round differently. Migrate only the visual uses.

#### G16. Data-driven part motion (C, P3, S)
- **Where:**
  - `Buildings/BuildingInstance.cs:198-243` (spin, rock, slide and sway by axis, frequency, amplitude, phase, idle factor);
  - `Buildings.cs:174-185`;
  - `Settlement/Defense.cs:88-102`, `Settlement/Infra.cs:58-61`.
- **Engine today:** `RotationBehavior` and `PulseBehavior` only.
- **Proposal:** `OscillateBehavior`.

### N — Animation

#### N1. Procedural humanoid animator (A + C, P2, L)
- **Where:** `Characters/Anim/Animator.cs` (986 lines; ≈ 360 generic):
  - a model-space quaternion pose buffer rebuilt each frame from baked poses;
  - phase gait (stance/swing, stride from leg length, hip bob/sway/roll, bank);
  - a masked action clip with time warp (`:342-357`);
  - Euler additives (`:318-339`);
  - a freeze-pose crossfade (`:295-303,486-498,943-950`);
  - analytic leg/arm IK (`:820-924`);
  - a single bone write at the end.
- **Not a mixer duplicate:** the TS original never used AnimationMixer.
- **Engine today:**
  - `Animator` is clip-centric;
  - `CrossFade` blends two running clips and has no "from captured pose" (`E/Animation/Animator.cs:99-115`);
  - `Pose.Blend` uses slerp only (`Rig.cs:336-346`);
  - no model-space FK;
  - `TimeWarp.FromPhases` already covers `MapTime`.
- **Proposal:** `PoseBuffer` (local quaternions + root, `Fk`, `Nlerp(other, w, mask)`, `ApplyTo`), `AdditiveEuler`, `PoseFade.Capture`, `Animator.FadeFromCurrentPose`; later `ProceduralHumanoidLocomotion(GaitStyle)`. Joint names already match `Humanoid`.
- **Parity: high.** `char_selftest` compares joint quaternions with `meta/char_ref.json`. Move verbatim (nlerp, XZY order, float op order).
- **Duplicates:** DB `Characters/Anim/Animator.cs` (764 of 986 lines shared); NH `Characters/Anim.cs` (flat pose-buffer animator).

#### N2. Multi-leg stepping gait (A, P1, M)
- **Where:** `Creatures/Legs.cs:30-193` and `Bosses/BossIk.cs:82-236` (two near-copies, 39 diff lines):
  - N legs with phase offsets and duty cycle;
  - feet planted in world space;
  - swing arcs to a target predicted from velocity and yaw rate;
  - leash, `PlantAll`/`Reset`, `SwingActivity`.
  
  Used by Quadruped, Arthro, Flyer, BossBiped, Lupa, Owl and Phoenix.
- **Engine today:** nothing. `FootPlanting` only offsets animated feet to the ground.
- **Proposal:** `LegGait` + `GaitOptions` (Stride, FMin/FMax/FIdle, Duty, Lift, MinStep, MaxErr, TurnK, MoveThreshold), `Update(dt, root, scale, vel, yawRate, speed)`, a ground-probe callback.
- **Parity:** the creature copy keeps `Phase` in double and the boss copy in float, and the move thresholds differ. Make both configurable (`cr_selftest` tolerance is 1 cm).
- **Duplicates:** DB `Creatures/Legs.cs` (173/193 shared).

#### N3. Pure-math two-bone IK and rig-space aiming (C, P1, S)
- **Where:**
  - `Characters/Anim/Ik.cs:21-64` (`SolveTwoBone` → basis quaternions);
  - `Ik2` written twice, identically (`Legs.cs:10-28`, `BossIk.cs:11-25`);
  - `BossIk.cs:27-79` (`Basis`, `FrameRotation`, `SetRigQuat`, `AimBone`, `RelativeTo`);
  - `Creatures/CrAsset.cs:61-84` (segment + side-hint basis).
- **Engine today:** `IK.TwoBone(SimObject…)` (`E/Animation/IK.cs:31`) works only on live nodes and uses a different algorithm; `IK.FromTo` exists; there is no "matrix relative to ancestor".
- **Proposal:** `IK.SolveTwoBonePoints/Basis` on plain vectors, `Rig.MatrixRelativeTo`, `Rig.SetRotationRelativeTo`, `QuatX.FromSegment`.
- **Parity:** port verbatim. Do not swap in `IK.TwoBone`; its results differ.
- **Duplicates:** DB `Characters/Anim/Ik.cs` (identical); DB `Creatures/Legs.cs:66`.

#### N4. Phase action player and envelopes (C, P1, M)
- **Where:**
  - `Creatures/CreatureBase.cs:78-200` (`Clip` + `ActionPlayer`) and `:14-42` (`Fx` envelopes);
  - a second copy in `Bosses/BossKit.cs:82-199` and `:14-51` (`BM`: Sat, Smooth, RampS, Env, EaseOut/In/OutBack, Strike, Hold, WrapAngle, Approach);
  - more helpers at `Animator.cs:21-26`.
  
  A clip is a pose function `Fn(k, float[])` with windup/active/recovery durations. The player maps time to k piecewise, loops the active section, smoothstep-crossfades the channels and fires `OnComplete`.
- **Engine today:** `TimeWarp`/`PhaseTiming` exist, but only for rig `AnimationClip`s. There is no float-channel player and no envelope library.
- **Proposal:** `PhaseClip(W, A, R, Action<float, Span<float>>)`, `PhaseActionPlayer(channelCount)` (with timing, duration, speed, loop, onComplete, blend clamps); `Envelopes.Ramp/Env/Strike/Hold/Gauss` in `MathX`.
- **Parity:** the creature player keeps time in double and the boss player in float, and their blend defaults differ. Expose both.
- **Duplicates:** DB `CreatureBase.cs` (~90 % the same); NH `Beasts/BeastView.cs:93-103`, NH `Demonic/OverlordRig.cs:25-53`; DH `Models/Monsters/Rig.cs`.

#### N5. Skeleton from a table and skin rebind (C, P2, S)
- **Where:** `Characters/Rig.cs:16-83`, `Creatures/CrAsset.cs:12-59,186-217`, `Bosses/BossKit.cs:384-456`, `BossBase.cs:101-105` (three copies).
- **Engine today:** `Rig`, `Skin`, `SkeletonBinding` (meant for armour) and a fixed 19-joint `Humanoid`. There is no builder from (names, parents, offsets/rests).
- **Proposal:** `Skeleton.Build(parent, JointSpec[] { Name, Parent, Pos, Rot, Space })`, `Skin.FromRest`, `Skin.Remap(template, byName)`.
- **Duplicates:** DB `Characters/Rig.cs:52`; NH `Monsters/MonsterDef.cs:121`, NH `Characters/Rig.cs`.

#### N6. Rigid debris and skin splitting (A, P2, M)
- **Where:**
  - `Characters/Crumble.cs:27-227`: impulse bodies with scalar inertia, contact points or sphere, friction, bounce, 120 Hz substeps, sleep;
  - `:244-296`: split a skinned mesh by dominant joint into centred chunks;
  - `:48-61`: an inline mulberry32 (see F1);
  - `Bosses/BossDebris.cs` (106): a second, simpler sim with detach/restore.
- **Engine today:** no 3D dynamics (`RigidBodyBehavior` is 2D).
- **Proposal:** `DebrisWorld` (Add with contacts/sphere/inertia/bounce/friction, ground callback, `SubstepHz`, sleep, `Detach(bone, keepWorld)`/`Restore`) and `SkinSplitter.ByDominantJoint`.
- **Parity:** the RNG for initial velocities stays game-side; the integration constants must be parameters.
- **Duplicates:** DB `Characters/Crumble.cs` (191/297).

#### N7. Clip baking (C, P2, M)
- **Where:** `Characters/Anim/Clip.cs`:
  - `:108-161`: Fritsch–Carlson monotone cubic with zero end slopes;
  - `:241-361`: per-component XZY Euler interpolation baked to 60 Hz quaternions with hemisphere continuity;
  - `:364-388`: nlerp sampling.
- **Engine today:** `Interpolation.Cubic` is Catmull-Rom; `ClipBuilder` Euler is XYZ only.
- **Proposal:** `Interpolation.MonotoneCubic`, Euler-order tracks in `ClipBuilder`, `AnimationClip.Bake(fps) → BakedClip`.
- **Parity:** moderate (frame count rounding, per-component bake, nlerp).
- **Duplicates:** DB `Clip.cs` (323/389 shared).

#### N8. Spring secondary motion (A, P2, S)
- **Where:** `Characters/HumanoidModel.cs:82-151` (`CapeSim`: 3×2 bones, springs, 120 Hz substeps) and `Bosses/Lupa.cs:332-336`.
- **Proposal:** a `MathX.Spring` struct and a `SpringBoneChain` pose modifier.
- **Duplicates:** DB `Characters/Armor.cs:95-112` (the same cape) and DB `Fp/FpMath.cs:37-62`.

#### N9. Root-motion tracker (A, P3, S)
- **Where:** `CreatureBase.cs:427-433,566-617` and `BossBase.cs:48-53,232-276`. They derive velocity, yaw rate and forward/side speed from world-matrix deltas, detect teleports, and use a "treadmill" offset when the character is commanded to move but blocked.
- **Proposal:** `RootMotionTracker` with teleport radius and smoothing as parameters (the two copies differ).
- **Duplicates:** DB `SampleRoot`.

### U — UI

#### U1. Hand-written DOM/CSS layer over Gui.Box (B + C, P1, L)
- **Where (≈ 1,550 lines):**
  - `Ui/Core/El.cs` (1059): its own rule store, specificity sort, `!important`, inheritance, CSS→`UiStyle` translation, absolute-inset → anchors, per-frame %/px re-resolution, keyframes with `steps()`, drop-shadow/grayscale/brightness filters done by rendering twice;
  - `Ui/Core/Css.cs` (250): value parser with `calc`, custom `p`/`u` units, `vh`/`vw`, font-relative `em`;
  - `Ui/Core/Dom.cs:8-41,101-123`;
  - `Ui/Px/WebFont.cs:52-234`: own text layout with whitespace collapse, `pre-wrap`, wrapping, kerning, Chrome-style letter-spacing, ellipsis.
- **Engine today:**
  - `Gui.UiStyleSheet` (Standard/CssCascade) already does the cascade; NH uses it.
  - `Gui/Style/CssParser.cs` lacks `calc`, `var`, `vh`/`vw` and font-relative `em` (fixed ×16, `:703`), skips `@keyframes` (`:355`), and supports grayscale as its only filter (`:271`).
  - `BdvEngine.Dom` (17k lines) covers almost all of it: `calc` (`Dom/Css/Values.cs:159`), `steps()` (`:912`), `@keyframes` and `@font-face` (`StyleSheet.cs:59-117`), `drop-shadow`, custom properties, `image-rendering: pixelated`, and Chrome-exact inline layout.
- **Dom gaps (C) blocking a migration:**
  - (a) no `border-image` (0 matches in `E/Dom`), and the TS builds every frame with it;
  - (b) atlas fonts cannot be drawn: Dom glyphs go through `Canvas2D.RasterizeGlyph`, which returns null without a TTF (`Canvas2D.Dom.cs:130-135`, `Dom/Paint/Atlases.cs:35`), and Nova Roma's fonts are Chrome-exported atlases;
  - (c) no integer pixel zoom.
- **Migration:**
  - Fill (a)–(c), then re-port the UI from the TS DOM code, as DH did (`DH/Ui/Dom.cs:9`).
  - Cheaper fallback: drop the game cascade for `UiStyleSheet` Standard and add `calc`/`var`/`vh`/`em`/`@keyframes`/`drop-shadow` to the Gui parser.
- **Parity:** visual and layout only. Re-screenshot every panel; `ui_selftest` and `ui_interact` must keep passing.
- **Duplicates (≈ 5k lines across 3 games):** NH `Ui/Core/{El 874, Css 391, Html 334, Dom 149}`; DB `Ui/Core/{Dom 509, Dss 1185}`.

#### U2. Pixel-art image operations (A, P1, M)
- **Where:**
  - `Ui/Px/Pix.cs:84-215`: integer canvas with `Put`, source-over blend matching canvas rounding, `FillRect`, `DrawImage(Nearest)`, `MaskIn`, dirty-tracked texture;
  - `Pix.cs:218-352`: `Pixelize` (alpha threshold, mono/palette/posterise/vertical ramp with 4×4 Bayer dither, 4/8-neighbour outline, drop row), pixel `Ring`, `BitmapTile`;
  - `Ui/Screens.cs:466-480,592-627` (nearest rotate, cover-crop area downsample);
  - `Ui/Px/Art.cs:58-85` (recolour);
  - `Ui/Hud.cs:485-508`;
  - `Characters/Portrait.cs:67-94` (outline by alpha, nearest upscale).
- **Engine today:** `RgbaImage` is data only. `Canvas2D` is premultiplied and anti-aliased. `TexturePainter` works in float AA. Nothing in the engine dithers.
- **Proposal:** `PixelImage` (or `RgbaImage` methods) with `Blend`, `FillRect`, `Blit`, `BlitNearest`, `MaskIn`, `RotateNearest`, `ResampleArea`, `Recolor`, `Ring`, `FromRows`, `ResizeNearest`, `OutlineByAlpha`, and a change-tracked `Texture`; plus `PixelOps.Pixelize(opts)`.
- **Parity:** `ui_selftest` compares every procedural asset against TS pixel by pixel. Keep the rounding exactly as in `Pix.cs:119-145,317-319`.
- **Duplicates:** DH `Art/Px.cs` (445), `Terrain/Pix.cs`; DB `Ui/Core/Svg.cs`; also W8.

#### U3. Pixel frame generator (A, P2, S)
- **Where:** `Ui/Px/Frames.cs:13-30,106-166`: concentric 1-px rings with lit and shade colours, optional chamfer and fill, drawn 9-sliced.
- **Proposal:** `PixelFrames.Build(FrameSpec) → (Texture, Insets)`, registered by name for `border-image-source`.

#### U4. Integer art-pixel UI scale (A, P2, S)
- **Where:**
  - `Ui/Px/Scale.cs:9-47`;
  - a workaround in `UiFactory.cs:88-97` (`ScaleWithScreenSize` with Reference = window/P and Match 0.5 gives scale P);
  - manual `/Px.P` snapping in `Slots.cs`/`Overlays.cs`.
- **Engine today:** `CanvasScaleMode` has three modes, none integer. `PixelArtSettings.Layout()` knows the world pixel size, but the UI can't use it.
- **Proposal:** `CanvasScaleMode.PixelPerfect` with `ArtHeight`/`MinScale`, an integer `DevicePxPerUnit`, and coordinate snapping, optionally tied to `PixelArtSettings`.

#### U5. Bitmap text helpers (B + A, P3, S)
- **Where:** `Ui/Px/BitFont.cs:98-131` (CPU drawing) and `Ui/Px/PxText.cs:11-85,114-167` (8-copy outline, CPU atlas raster).
- **Engine today:** `TextStyle.OutlineWidth`/`Shadow` stamp outlines for coverage atlases; `Canvas2D.fillText` draws `AtlasFontFace` glyphs.
- **Proposal:** migrate to those. Ship built-in `Fonts.Pixel3x5`/`Pixel5x7` from the game's tables (`BitFont.cs:22-61`) for debug overlays.
- **Parity:** the title raster is tested with a tolerance; exact bitmap text is checked.

#### U6. Pointer plumbing (C, P2, M)
- **Where:**
  - `Ui/UiFactory.cs:225-257` (own button edges plus a bubbling loop);
  - `Ui/Slots.cs:252-418` (`DragManager`: threshold, ghost, Escape cancel, right-drag/ctrl-drag split, `Capture()`);
  - `Ui/Widgets.cs:326-348`;
  - `Ui/Panels/Map.cs:74-90`.
- **Engine today:**
  - `Gui/Root.cs:394-440`: pointer-down goes only to the deepest element, left button only, with no bubbling and no capture;
  - `DragDrop` cancels on right-click;
  - `PointerEvent` says "for now the engine only tracks left" (`E/Gui/PointerEvent.cs:7`).
- **Proposal:** bubbling `Box.PointerDown/Up/Move` with button and modifiers, `Root.SetPointerCapture`, `DragPayload.Button` + `AllowRightDrag`, `Root.PointerDownAnywhere`.
- **Duplicates:** NH `Ui/Core/El.cs:12-24`; DB `Ui/Inv/Dnd.cs:38`.

#### U7. Widget kit rebuilt on the game's UI layer (B + C, P2, M)
- **Where:**
  - tooltip `Ui/Slots.cs:22-155`;
  - lagging bar `Ui/Hud.cs:8-56`;
  - toasts, floating text, banner and stepped fade in `Ui/Overlays.cs:34-295`;
  - `Ui/TextField.cs`;
  - toggle/slider/dropdown/stepper in `Ui/Widgets.cs:266-414`;
  - pan-zoom in `Ui/Panels/Map.cs:96-240`.
- **Engine today:** `TooltipManager`, `ResourceBar`, `ToastQueue`, `FloatingNumbers`, `BigMessage` and `ScreenFade` exist (B).
- **C:** `TextInput`, `Slider`, `Dropdown` and `Toggle` are legacy `Element`s with hard-coded colours that CSS can't style.
- **Proposal:** Box-based `UiTextField` (caret, selection, clipboard, `:focus`), `UiSlider`, `UiSelect`, `UiToggle`, and `PanZoom2D`. This becomes moot if U1 moves to Dom, which has form elements.
- **Duplicates:**
  - text fields: DB `Ui/Widgets/Controls.cs`, NH `Ui/Core/Widgets.cs`;
  - tooltips: DB, NH, DH;
  - toasts: NH, DB.

#### U8. Stepped animation (C, P2, S)
- **Where:**
  - `Ui/Overlays.cs:8-29` (`StepTween`);
  - `Ui/Core/Dom.cs:101-123` (5 hand-coded keyframes);
  - `Ui/Core/El.cs:588-603,838-865`;
  - `Ui/Screens.cs:536-549`;
  - `Ui/Dialogue.cs:49-51`.
- **Engine today:** `Ease` has no `Steps`, and the Gui CSS skips `@keyframes`.
- **Proposal:** `Ease.Steps(n, jumpStart|End)`, plus `@keyframes`/`animation` in the Gui CSS.

#### U9. Formatting helpers (A, P3, S)
- **Where:** `Ui/Core/Dom.cs:43-97` (`Roman`, `FmtInt`, `FmtDur`, `FmtPlayTime`, `TitleCase`, `Cap`), plus the compact "10k" form in `Slots.cs:227` and `Widgets.cs:237`.
- **Proposal:** `BdvEngine.Text.Format` with JS rounding. Note that `FmtInt` uses banker's `Math.Round`.
- **Duplicates:** DB `Ui/Core/Dom.cs:424-456`, NH `Ui/Core/Dom.cs:54-58`.

### S — Audio

All sound is baked to WAV by the TS WebAudio graph and played through `AudioManager`. The engine's `Synth`, `WebAudio`,
`AmbientBed`, `PlayMusic`, `ConfigureClip`, `PitchVariation` and `AudioFilter` are unused. The game re-implements its
voice rules on top.

#### S1. Voice manager (C, P1, M–L)
- **Where:** `Audio/AudioSystem.cs:130-210,286-299,382-599`:
  - global cap of 40 with a steal score of priority × volume × attenuation × remaining life (UI ×10);
  - per-name caps across takes (oldest stolen);
  - a 35 ms flood guard (2nd trigger ×0.7, 3rd dropped);
  - never the same take twice, plus pitch jitter;
  - loops: only the nearest N per name are real, re-evaluated at 10 Hz; layered loops at ×0.72;
  - `MaxVoices` raised to 64 to keep the engine out of the way.
- **Engine today:** `AudioManager` has:
  - `MaxVoices` with priority/quietest stealing;
  - `ConfigureClip(maxInstances, minInterval)` (`AudioManager.cs:956`), but caps apply **per take** ("For a group, applies to each take", `:955`) and `minInterval` is a hard drop;
  - variation groups that never repeat;
  - virtual loops by audibility. A loop over `MaxInstances` is stopped, not virtualised.
- **Proposal:**
  - `ConfigureClip(name, ClipRules { MaxInstances, Scope = Group, StealOldest, BurstWindow, BurstGain, BurstMax, LoopRealLimit /*nearest*/ })`;
  - `AudioManager.Importance = Func<AudioHandle, float>`;
  - `LoadGroup(name, wavPaths)`, `PlayOptions.Variation`, `PlayOptions.Layers`.
- **Parity:** `audio_selftest` (`AudioViews.cs:162-275`) asserts the exact outcomes: 3rd `hit_bone` dropped, `step_grass` ≤ 6, `fire_loop` 4 of 7 real, beyond max distance not started.
- **Duplicates (same rules in 4 games):** DB `Audio/AudioSystem.cs` (≈ 562 of 799 lines identical), NH `Audio/NetherAudio.cs` (679), DH `Audio/Index.cs` (963). The 509-line `EditorExt/NovaRomaSoundHall.cs` exists, with reflection on private fields (`:327,393,403-409`), only because the game's audio sits outside `AudioManager`. Most of it would go away.

#### S2. Far-fade and distance-scaled reverb send (C, P1, S–M)
- **Where:** `AudioSystem.cs:91-110,413-416,508-553`: smoothstep to silence over the last 30 % of `maxDistance`, multiplied in on every distance update; send = recipe × √invAtt × farFade.
- **Engine today:** `AudioFalloff` offers None/Inverse/Linear; `CullBeyondMaxDistance` is a hard cut; the send is static per handle.
- **Proposal:** `Spatial.FadeStart` (fraction of max distance) applied in `AudibleGain` and every frame; `Spatial.SendCurve`.
- **Duplicates:** DB identical; NH and DH use a similar "full inside 35 %, then fade".

#### S3. Mix transitions (C, P2, M)
- **Where:**
  - `AudioSystem.cs:336-357,610-622`: reverb preset crossfade;
  - `:638-779`: base and overlay ambience/music slots with 3 s crossfades, a `_nomusic` take swap, theme→reverb mapping, intro→loop chaining by polling `PlaybackSeconds`, delayed unload.
- **Engine today:** `SetReverb` is instant; `PlayMusic` is a single-slot crossfade. `StartAt` + `ClipSeconds` allow sample-exact chaining, but nothing wraps them.
- **Proposal:** `SetReverb(preset, mix, fade)`; `MusicPlayer`/`AudioLayer` with named slots, `Play(clip, fade, intro, loopAt)` and auto-unload.
- **Parity:** chaining becomes sample-accurate (a slight improvement).
- **Duplicates:** NH `NetherMusic.cs`/`NetherAmbience.cs`; DH `Audio/Music.cs`/`Ambience.cs`; DB.

#### S4. Audio conveniences (A + B, P3, S)
- **Where:** `AudioSystem.cs`:
  - `:215-233` `MuteForThisRun` (closes the device for `--shot`/`--mute`);
  - `:316-324` x² volume slider curve;
  - `:359-376` listener up-vector.
- **Engine today:** `Sketch` parses `--shot` but never disables audio (A). `SetListener` and `PitchVariation` exist (B).
- **Proposal:** the host sets `AudioManager.Disabled` for headless captures unless `--sound`; add `AudioManager.VolumeCurve`.
- **Duplicates:** `MuteForThisRun` in DB and NH.

### T — Dev, test and debug

#### T1. Dev-view framework (A + B, P1, S)
- **Where:**
  - `Core/DevView.cs:1-143`: `Screen`, `DevArgs`, `[DevView]`, the `DevView` base (`ViewerLights`, `PixelCamera`, `CloseCamera`, `Floor`), `DevViewHost` with `--fixeddt`;
  - `Program.cs`: `--view`/`--views` dispatch.
- **Engine today:**
  - The editor finds dev views by attribute *name* (`E/Editor/DevViews/DevViewCatalog.cs`: "matched by name, so each game keeps its own") but provides no base class or host.
  - `ProjectArgs` (`E/Project/Project.cs:163`) is "the shared replacement for each game's own arg parser", so `DevArgs` is B.
  - Engine `--fixed-dt` exists, but see R7.
- **Proposal:** `BdvEngine.Dev.DevView` + `[DevView]` + `DevViews.Run(args)` (`--view`, `--views`, `--fixed-dt`, `--shot`); `ProjectArgs.Vec3`. Keep the per-game look helpers in subclasses.
- **Duplicates:** NH `Core/DevView.cs` (277), DB `Core/DevView.cs` (112), DH `Viewer/ViewerHost.cs`, and every `Program.cs`.

#### T2. In-process self-test runner and parity helpers (A, P1, M)
- **Where:**
  - `Game/SelfTests.cs:17-151`: named test queue, `IEnumerator` scenarios, `Check`/`Log`, HUD box, `SELFTEST x PASS/FAIL` lines, exit code, fixed-step `Sleep`, scratch save dir;
  - `Game/SelfTestDeterminism.cs:18-24`: reference-JSON `Num`/`Str`/`Near`, first-N mismatch logging;
  - `Ui/Dev/SelfTest.cs:22-44`: golden-image diff with tolerance;
  - `Ui/Dev/InteractTest.cs:25-60`: scripted Click/DragTo/Hold through `UiInput`.
- **Engine today:** `tools/GateKit` runs external processes and has an image diff (`GateImage.cs:91`), but a game can't reference it. There is no in-engine runner. `Root.Update(UiInput)` accepts scripted input but nothing drives it.
- **Proposal:** `BdvEngine.Testing.SelfTestRunner` (`Register(name, Func<TestCtx, IEnumerable>)`, `ctx.Check/Log/Sleep/Frame`, `--selftest name|all`, GateKit-parsable lines, exit code), `ParityRef` (load a TS reference, `Near`), `ImageDiff.Compare(a, b, tol)`, `UiScript`.
- **Duplicates:** NH `Game/GameSelfTests.cs` (same format); about 20 `Check()` helpers in DB. PORT.md requires PASS/FAIL checks in every module.

#### T3. Debug draw and stats (A + B, P3, S)
- **Where:**
  - world labels: `Creatures/CreatureViews.cs:19-39`, `Nature/NatureViews.cs:66-101`;
  - frame avg/p50/p95: `NatureViews.cs:440-457`, `World/Views/WorldViews.cs:113-116`;
  - wire/collider/nav-cell debug via real meshes: `Dungeon/Views/DungeonViews.cs:72-97`;
  - subtree draw/tri stats: `HumanoidModel.cs:676-693`, `Bosses/BossViews.cs:32-44`;
  - FNV-1a: `World/Views/WorldSelfTest.cs:54-60`;
  - UI cost probe: `Ui/Dev/PerfView.cs`;
  - `Buildings/BuildingSelfTest.cs:20-21` reads private `Mesh._indexCount` by reflection, but `Mesh.IndexCount` is public (`E/3d/Mesh.cs:45`) (B).
- **Proposal:** `DebugDraw.Label/WireBox/WireCircle/Line/Points(duration)` working in the PixelArt and perspective cameras; `SceneStats.Of(root)`; `FrameStats`; `Hashing.Fnv1a(span)`; allocation sampling in the stats overlay.
- **Duplicates:** FNV in NH `Ui/Core/Dom.cs:139` and DH (2 files); `_indexCount` reflection in NH `Landmarks/LandmarkViews.cs:89`.

### D — Game-specific (aggregate, not engine material)

- **Game/:**
  - `GameApp` orchestration: UI actions, panels, crafting, death and respawn, dungeon enter/exit, theme and weather choice;
  - building construction, delivery, stock, production, farming, defences, nav-cell classes;
  - citizen needs, jobs and task AI;
  - creature AI and attack phases;
  - player combat state machine;
  - spawner tables and raids;
  - nodes, POIs, dungeon puzzles and traps;
  - gods and quests;
  - `State`/`StatsCalc` formulas, view models, the self-test scenario bodies.
- **World/:** macro plan, heightfield sculpting rules, generation pipeline, POI placer, field rules, per-biome scatter rules, map art, biome/ground queries, Env key values, terrain/water/lava art GLSL.
- **Nature/, Settlement/, Buildings/, Structures/, Dungeon/:**
  - the object state machines (fell, crumble, deplete; construction stages; doors and lids);
  - meta DTOs, palettes, kit recipes and deformers (TS-parity-bound);
  - statues and bone props;
  - the dungeon layout generator (bound to TS RNG order; DarkerBelow uses a different algorithm);
  - architecture rules and dressing.
- **Characters/, Creatures/, Bosses/:** animation libraries and gait styles, rig index tables, kind specs and looks, body-part rules, grips and sockets, per-species drivers and clip libraries, per-boss drivers, hook GLSL content, `BM.Noise1`.
- **Items/:** meta parsing, drop layout, bow-draw behaviour, MatDesc→hook mapping.
- **Vfx/, Audio/:** effect, fire, projectile, weather and decal recipes and tables; sfx/ambient metadata; EFX preset numbers; theme sets.
- **Ui/:** the stylesheet, palette and glyphs; temple, tile, HUD and portrait art recipes; 14 panels; IUi bridge; dev mocks.
- **Contracts/, Data/, Program.cs:** domain types, module interfaces, the JSON table loader.
- **EditorExt/:** `NovaRomaEditor` is a correct use of `IEditorExtension`.

---

## 3. Cross-game duplicates noticed

Measured with `diff` after namespace substitution unless noted. "≈ n identical" means lines shared.

**Byte-identical or near-identical "architect" files (every three.js port starts from them)**
- `Core/Rng.cs`, `Core/Three.cs`, `Core/Hex.cs`: byte-identical in NovaRoma, DarkerBelow and Netherreign. Delvehold has a camelCase `Core/Rng.cs`.
- `Core/Assets.cs` (4–9 lines differ), `Core/DevView.cs`, `Core/SmokeView.cs`, `Program.cs`.
- `Ids` (`Contracts/Interfaces.cs`) ×3; game-side `RgbaImage` in NR and NH `Contracts/Types.cs`.

**JS semantics**
- `Js` shims: NR `Game/Js.cs` + `World/Gen/Grid.cs` (two different hypots in one game); DB `Game/Js.cs`; DH `Kernel/Js.cs`; NH `Kernel/JsMath.cs`, `World/Gen/JsMath.cs`, `Village/VilJs.cs`.
- NH `Core/JsSort.cs` (V8 sort replica).

**UI**
- DOM/CSS layer: NR `Ui/Core/{El,Css,Dom}`, NH `Ui/Core/{El,Css,Html,Dom}`, DB `Ui/Core/{Dom,Dss}`, about 5k lines in total. DH uses `BdvEngine.Dom`.
- Tooltips ×4 (NR, DB, NH, DH); text fields ×3; toasts ×3; drag managers ×2; formatting helpers ×3.
- Pixel raster kits: NR `Ui/Px/Pix.cs` + `World/MapPainter.cs`, DH `Art/Px.cs` + `Art/PCanvas.cs` + `Terrain/Pix.cs`, DB `Ui/Core/Svg.cs`.
- Font atlases loaded per game (NR `Ui/Px/WebFont.cs:28-44`, NH `Ui/Core/UiAssets.cs:38-42`).

**VFX** (NR vs DB unless noted)
- `VfxGl.cs` ×3 (NR, DB ≈ 177 identical, NH).
- `Particles.cs` ×4 (DB ≈ 265, NH ≈ 192, DH on Three).
- `Bolts.cs` (only 6 lines differ).
- `Trails.cs` (≈ 204/220); NH has `Ribbons.cs`.
- `Decals.cs` (≈ 197; DH also).
- `Rings.cs` (≈ 72).
- `Projectiles.cs` (≈ 329).
- `Effects.cs` (≈ 218; DH ≈ 176).
- `VfxShared.cs` (≈ 83; NH; DH `VfxMath.cs`).
- `Weather.cs` (NR vs NH, different implementations).

**Audio**
- `AudioSystem.cs` NR vs DB: 562 of 799 lines identical.
- NH `NetherAudio.cs` and DH `Audio/Index.cs` re-implement the same voice rules.
- `MuteForThisRun` ×3.
- Music/ambience crossfaders ×4.

**Animation**
- NR vs DB: `Tq.cs` and `Ik.cs` (identical); `Animator.cs` (764/986); `Clip.cs` (323/389); `Legs.cs` (173/193); `CreatureBase.cs` (441/618); `Crumble.cs` (191/297); `CharMats.cs` (137/318); `Rig.cs`; cape springs (DB `Armor.cs`).
- Inside NR: gait ×2, action player ×2, `Ik2` ×2, `SampleRoot` ×2, material banks ×3, skeleton builders ×3, envelopes ×2, three-slerp ×2.
- NH: `Beasts/BeastView.cs` envelopes, `Demonic/OverlordRig.cs`, flat pose-buffer animators.
- Portraits with a hand-written Neutral tonemap: NR, NH ×4, DH `Icons/Thumbs.cs`.
- DB `Creatures/CreatureShader.cs` (554 lines, a copied skinned shader) could become a SurfaceHook, as NR's `GlowShader.cs` (70 lines) already is.

**Geometry and materials**
- three-exact geometry: NR `Structures/Kit/{KMath,TGeo,Gen}`, NH `Characters/ThreeGeo.cs`, DB `Dungeon/Batch.cs`.
- Kit batchers: NR `Kit.cs` + `Dungeon/Geo.cs`; DH `Kit.cs` ×3; DB `Batch.cs`; NH `VilFurniture.cs`.
- Hand `Material` copies and swap-by-component-replacement: NR (5 places), DB `CharMats.cs`, `PropFx.cs`; NH `LandmarkMats.cs`, `DemonicMats.cs`, `VilFurniture.cs`. That is 42 `RemoveComponent` calls across the ports.
- Raw Silk.NET GL: NR `Vfx/*`, `World/Render/WorldTex.cs`, `Grass.cs`; NH `Vfx/*`, `World/View/TerrainView.cs`, `TerrainTextures.cs`; DB `Vfx/*`, `Dungeon/Dungeons.cs`, `Creatures/CreatureParts.cs`.
- StbImageSharp PNG decoding by hand in about 11 files.

**Gameplay**
- Grid A*: NR `Game/Nav.cs` + `World/Gen/Roads.cs`, DB `Dungeon/Nav.cs`, NH `Kernel/Path.cs` + `World/Gen/Grid.cs`, DH `Kernel/Path.cs`, ColonySim ×2.
- 2D collision / spatial hash: NR `Game/Physics.cs` + `Nodes.cs`, NH `Kernel/Tiles.cs`, DB `Dungeon/Collision.cs`, ColonySim `SpatialHash<T>`.
- `LightPool`: NR ≈ DB; DH `Gfx/Lights.cs`.
- Save stores ×4 (NR, NH same `WriteAtomic`/`DirOverride`, DB `Profile.cs`, DH).
- `GameInput` NR ≈ DB.
- Self-test runner NR ≈ NH `GameSelfTests.cs`.
- Game clock: NH `Kernel/Clock.cs`.
- Camera shake ×3; DPR expression ×5+; FNV ×5.
- Placement: NH, DH. Inventory: DB. Interaction/hold: DB. Status/stats: DH.

**World**
- Terrain: Valheim, NH `TerrainView.cs`, DH `Terrain/Chunk.cs`.
- Wind sway: NH `NatureMaterial.cs` (the same `natWind`).
- Instanced nature layer: NH `NatureLayer.cs`.
- Day/night: Valheim, NH `Clock.cs`.
- Water: DH, NH, Valheim.

---

## 4. Side notes found during the audit

**Stale guidance**
- `PORT.md:74-75` says engine shadows are per material and mesh copies are needed; the per-object override has existed since then (R2).
- The `Vfx/VfxGl.cs:4-10` header says blending is Alpha/Additive only (V1).
- The `World/Render/WorldTex.cs:49` comment says the engine only uploads RGBA8 (R5).
- The same per-material shadow rule may linger in other ports' briefs.

**Engine bugs or surprises**
- `Gui.Context.WorldToUi` ignores PixelArt framing (G8).
- `u_time` ignores `--fixed-dt` and editor pause (R7).
- Light selection centres on the camera position, which is ~120 m back in pixel-art mode (R17).
- `MaterialManager` has no way to release a registered material (R1).
- `FlipMirrored` is off by default and splits instancing (R3).

**Game parity bug, independent of the engine:** `Game/GameApp.cs:1049` snaps build placement with `MathF.Round`
(banker's); the TS uses `Math.round` (`nova-roma/src/game/game.ts:887`).

**Dead code:** `Items/ItemMats.cs:99-185` (`SplitByColor`, `DistinctColors`, about 85 lines) is used only by a diagnostic
(`ItemsViews.cs:519`).

**Already good:**
- All World/Nature/Settlement/Buildings GLSL and the dungeon cutaway use `SurfaceHook`. The cutaway is the AGENTS.md recipe; it could set its uniforms once via `hook.Set` instead of looping over materials (`Dungeon/Cutaway.cs:37,43`).
- The editor extension is a correct `IEditorExtension`.
- The audio board uses the engine `Sound.FromWav`, `AudioAnalysis.SaveSheet` and loopback rendering.

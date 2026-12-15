# Netherreign: game code that belongs in the engine (audit, 2026-10-05)

## Scope and method

- **What:** all of `src/Examples/Netherreign/` (83.5k lines, every folder), compared with `src/BdvEngine/`, `AGENTS.md`
  and `docs/*` as they stand on 2026-10-05. Read-only: nothing was built or edited.
- **Who read what:**
  - I audited Core, Contracts, Data, Kernel, Game, Sim and Program directly.
  - Four parallel read-only passes covered Vfx, Characters/Beasts/Fiends/Monsters, Ui/Audio/EditorExt and
    World/Nature/Village/Demonic/Landmarks. I spot-checked their claims against the source before merging, and every
    file:line below was verified.
- **Paths** are relative to `src/Examples/Netherreign/` unless prefixed with `BdvEngine/` (= `src/BdvEngine/`).
- **Excluded by request:** villager portrait post-processing (`Characters/Portrait.cs`: Kuwahara, Sobel ink, grain,
  downscale). It is being replaced by a Canvas2D painted generator. Whoever replaces it should also drop the
  `u_portrait` output hook in `Characters/Atlas.cs:35-52,58-67`. Creature portraits are covered under P1, P2 and S12.

**Buckets**
- **A:** the engine has no equivalent; propose an engine API.
- **B:** the engine has it now; migrate.
- **C:** the engine has it, but it is insufficient; say what is missing.
- **D:** game-specific.

**Priority:** P1 = clearly generic, sizeable, needed by future games · P2 = useful · P3 = nice to have.
**Effort:** S / M / L.

**Determinism.** Netherreign's simulation is bit-exact with the TS build. The gates are `--selftest kernel`,
`int:replay`, `parity`, `terrain_selftest`, `vil_selftest` and the bestiary, powers, life and social selftests.
- Items marked **⚠sim** feed those results. Migrate them only by moving the code verbatim (same double expressions,
  RNG call order, Float32 stores, neighbour order, heap tie order), then re-run the suites.
- Everything else is presentation. Its only risk is visual parity with the TS viewer.
- VFX randomness is isolated (`Vfx/VfxShared.cs:39` has its own `System.Random`), and no sim code uses a projectile
  `onHit`. VFX migrations are therefore sim-safe.
- The UI never touches the sim's RNG: floaters use `new Random(5)`, and menus and the overlord use `Random.Shared`.
  The HUD reads `IGameApi` from 10/4/2/1 Hz accumulators. One thing is still unchecked: that the lazy portrait
  generation behind `IGameApi.Portrait` never touches the sim RNG.

**Size.** About 15k of the 83.5k lines are generic, engine-level code. The rest is game rules and content (bucket D, §2.10).

## Totals

| Bucket | Count | | Priority | Count |
|---|---|---|---|---|
| A | 35 | | P1 | 30 |
| B | 14 | | P2 | 39 |
| C | 33 | | P3 | 13 |
| **Total** | **82** | | | |

**Quick wins.** These are bucket B, low risk, and mostly delete code.
- **S3:** `ThreeGeo` → `BdvEngine.Three` (once a BufferGeometry→Mesh bridge exists).
- **P1:** the creature-portrait tonemap and alpha hacks → `SnapshotOptions`.
- **S8:** the `MatDesc` loader fixes (alphaMap, HDR colour, `Side`). One fix in `Core/Assets.cs` retires six module
  workarounds.
- **A1/A2:** the pan-law table, headroom and rotated loop copies → `AudioManager.PanLaw`, `MaxSourceGain`,
  `ListenerGain` and `RandomOffset`.
- **R8:** the raw GL in the terrain → `Texture.UpdateFrom`, `TextureOptions.MaxLevel` and `Texture.CreateArray`.
- **V6/R6:** `Chunks`, `Meshes` and `BeastBatch` → `InstancedMeshComponent`.
- **R1 (in part):** the `VfxGl` blend hack → `Material.CustomBlend`.
- **P3:** the CPU tonemap in `OverlordStage` → `SnapshotOptions`.

**Bugs noticed along the way:**
- `Vfx/Status.cs:99`: ice and stone shells walk only `MeshComponent`, so frozen or petrified beasts and fiends
  (skinned) get no shell.
- `Village/VilFurniture.cs:474-480`: static batching transforms normals with the matrix minus its translation instead of
  the inverse-transpose. This is wrong under non-uniform scale.
- `Kernel/JsMath.cs:12`: `Round = floor(x+0.5)` is not V8's `Math.round` (0.49999999999999994, values ≥ 2^52).
- `Ui/Core/Dom.cs`: `FmtInt` and `Signed` round half away from zero, but JS rounds −2.5 to −2. Display only.
- `Audio/NetherMusic.cs:131-132` and `NetherAudio.cs:535-540` start an intro and its loop (or a take and its low-passed
  copy) with two `Play` calls in one frame and assume they are sample-aligned. Separate `alSourcePlay` calls do not
  guarantee that; wrap them in `AudioManager.StartTogether()`.
- `Ui/Hud/RightColumn.cs:94-107`: the minimap re-uploads the whole image every 2 s and ignores the producer's dirty
  flag. Terrain changes show up to 2 s late; TS redrew at 10 Hz.
- `EditorExt/NetherreignSoundHall.cs:503-531` duplicates the ambience event formulas of `Audio/NetherAmbience.cs:203-227`.
  They will drift apart.
- `Beasts/BeastModels.cs:134-143` duplicates `Kernel/Spawn.cs:186` (`BeastVariantFor`, which consumes the world RNG). ⚠sim

## 1. Summary table

| # | Finding | Bkt | Files / LOC | Proposed engine API or migration | Pri | Eff |
|---|---|---|---|---|---|---|
| **K** | **JS parity and simulation infrastructure** | | | | | |
| K1 | TS RNG (mulberry32), hash, value noise/fbm, `rand` helpers ⚠sim | A | `Core/Rng.cs` 181, `World/Gen/GenNoise.cs` 44, 3× `Weighted`, `MenusImpl.cs:560-571` ≈280 | `BdvEngine.Js`: `JsRng`, `JsRandom.Mulberry32`, `HashNoise.Hash2/3, Value2/3, Fbm2/3`, `Rand.*` | P1 | S |
| K2 | V8 `Array.prototype.sort` replica ⚠sim | C | `Core/JsSort.cs` 399 | Replace the engine's `JsArrayMore.sort` (stable merge) with it; add a Chrome gate | P1 | S |
| K3 | JS number semantics, 4 copies ⚠sim | B | `Kernel/JsMath.cs` 93, `World/Gen/JsMath.cs` 45, `Village/VilJs.cs:6-62`, `Characters/Geo.cs:51-52,224,249-256` ≈230 | `BdvEngine.Three.JsMath`/`JsNum` plus PascalCase aliases, `JsNum.FromFloatLiteral`, `U8Clamped` | P1 | S |
| K4 | JS `Map`/`Set` (+ JSON converter) ⚠sim | C | `Kernel/JsMap.cs` 272, `Village/VilJs.cs:64-78` | Engine `JsMap/JsSet` plus a JSON converter and a non-throwing indexer | P2 | S |
| K5 | Typed per-entity data bags (lazy JSON) | A | `Kernel/DataBag.cs` 247 | `DataBag` (typed record per key, lazy deserialise, cross-module field reads) | P2 | M |
| K6 | Grid algorithms: 3 A*, 3 heaps, 2 chamfers, BFS, labelling, 3 SATs, 3 majority filters, reach ⚠sim | A | `Kernel/Path.cs` 236, `World/Gen/Grid.cs` 284, `VilPlanner.cs`, `VilBlueprints.cs`, `TerrainView.cs`, `Ground.cs`, `Mountains.cs` ≈700 | `BdvEngine.Grids`: `GridPathfinder`, `GridAlgo`, `SummedAreaTable`, `BinaryHeap` (documented tie order, Float32 option) | P1 | M |
| K7 | Deterministic 2D spatial hash ⚠sim | C | `Kernel/Tiles.cs:77-117` 40 | Public `SpatialHash2D<T>` (the engine's is internal and collider-only) | P2 | S |
| K8 | Typed synchronous event bus | C | `Kernel/Clock.cs:94-133` 40 | `EventBus.On<T>/Once<T>/Emit<T>` | P2 | S |
| K9 | Slot saves + settings persistence | C | `Kernel/Save.cs` ≈80, `Ui/Ui.cs:15-85` | `SaveManager` options, index and dir override; a settings store | P3 | S |
| K10 | Utility brain, task/steps, status hooks, interval systems, delegate bridge ⚠sim | A | `Kernel/Brain.cs` 125, `Tasks.cs` 442, `Status.cs` 128, `Sim.cs:121-160` | Optional sim toolkit; extract only if a second game asks | P3 | L |
| K11 | World-gen primitives (best-candidate, Lloyd, warped Voronoi, CA caves, Prim MST, polyline smooth) ⚠sim | A | `World/Gen/{Regions,Mountains,Water,Scatter}.cs` ≈200 | `Sampling`, `GridVoronoi`, `CellularAutomata`, `Graph.PrimMst`, all taking a `JsRng` | P3 | M |
| K12 | Grid/footprint rotation (the furnishing solver stays) ⚠sim | A | `VilBlueprints.cs:1112-1179`, `VilFurniture.cs:220-240`, `LandmarkView.cs:69-84` | `Grid2D.Rotate90`, `Footprint.Rotate` | P3 | S |
| **S** | **Scene, assets, materials** | | | | | |
| S1 | three.js maths on engine transforms (Euler orders, `Mul`, `LookAt` +Z, fresh world matrix) | C | `Core/Three.cs` 122 (identical in 3 games) | `Transform.SetEuler(x,y,z,EulerOrder)`, `QuaternionX`, `SimObject.ComputeWorldMatrix()` | P1 | S |
| S2 | Colour helpers: sRGB hex→linear (float/double), HSL, cached `lin` | A | `Core/Hex.cs` 40, `Vfx/VfxShared.cs:68-74`, `Characters/Palette.cs:73-118`, `RockBuilder.cs:25-30` ≈120 | `Color.FromHexLinear`, `ColorSpace.SrgbToLinear(D)`, HSL on engine colours | P1 | S |
| S3 | Copy of three.js maths, BufferGeometry and generators | B (+C) | `Characters/ThreeGeo.cs` 579 | `BdvEngine.Three` (bit-identical); add a public `BufferGeometry.ToEngineMesh()` | P1 | M |
| S4 | Model library + skinned-template instantiation, 5 copies | A | `Core/Assets.cs` 281, `BeastAsset.cs`, `FiendTemplate.cs`/`FiendView.cs`, `MonsterDef.cs`/`MonsterView.cs`, `VillagerView.cs` ≈480 | `ModelLibrary.Instantiate`, `SimObject.CloneShared`, `SkinnedTemplate`, `Skeleton.Build`, `ThreeExport.Material` | P1 | M |
| S5 | GLB loader: no mesh sharing, no `EXT_mesh_gpu_instancing`, no castShadow extras | C | `DemonicMats.cs:318-370`, `DemonTube.cs:183-227`, `LandmarkView.cs:287-351` ≈150 | Cache primitives by mesh; map the extension to `InstancedMeshComponent`; read extras | P2 | M |
| S6 | Global SimObject id counter | A | `Contracts/Interfaces.cs:10-15` (in 3 games) | `new SimObject(name)` with an auto id; make `NodeIds` public | P1 | S |
| S7 | Per-object material state: immutable components, no `Material.Clone`, no per-draw uniforms (tint/ghost/opacity/hit) | A | 4 tint systems ≈430, 10 component swaps, `Materials.Shader` copies, nature hit pool; ≈650 total | `MeshComponent.Mesh/Material` setters, `Material.Clone`, `component.Uniforms`, `Materials.Shader(name, GlslMeshShader)` | P1 | M |
| S8 | `MatDesc` loader drops alphaMap, HDR colour, `vertexColors=false`, per-mesh cast, `Side` | B (+C) | `Core/Assets.cs:120-154` plus workarounds in 9 files ≈250 | Fix `BuildMaterial` (`AlphaMap`, `ColorLinear`, `Side`); add `Material.UseVertexColors`; put shadow overrides in the instancing key | P1 | S |
| S9 | Material get-or-create caches / three-style factories | A | `Core/Placeholder.cs:13-33` and the module `*Mats.cs` files | `Materials.Cached(key, f)`, `Materials.Flat(hex)`, `Glow(hex, i)` | P2 | S |
| S10 | Two-pass DoubleSide emulation; skinned transparent order | B (+C) | `MonsterMats.cs:43-50,94-107`, `MonsterView.cs:209-232`, `FiendView.cs:62-75` ≈60 | `Material.Side = Double`; always draw skinned transparent after skinned opaque | P2 | S |
| S11 | Palette-slot recolouring of shared geometry | A | `Atlas.cs:29-34,104-107`, `Palette.cs:165-201` ≈60 | `Material.WithPalette(slots)` plus a slot attribute | P2 | M |
| S12 | `RgbaImage` name clash + image ops (ink-outline stamp ×3, contact sheets ×3, cached upload) | C (+A) | `Contracts/Types.cs:533-552`, creature `*Portrait.cs` outlines, `*Views.cs` sheets ≈260 | Engine `RgbaImage` with a cached `ToTexture`/`Invalidate` and dirty rects; `ImageOps.InkOutline`, `DrawImage` (or Canvas2D) | P2 | M |
| **R** | **Rendering, batching, geometry** | | | | | |
| R1 | Code-driven draws via `MeshShader.SetObject` + raw GL + a dummy mesh | C (part B) | `Vfx/VfxGl.cs:18-150` plus 6 batch draw blocks ≈340 | `CustomDrawComponent`, a data-only `InstanceStream`, `BlendMode.Premultiplied` | P1 | M |
| R2 | Auto-instancing has no per-object data; ortho LOD; chunk culling (nature) | C (+A) | `NatureLayer.cs`, `NatureMaterial.cs` ≈210 | `MeshComponent.InstanceData`, `LodMetric.OrthoVisibleWidth`, `SpatialChunks`, optional `BatchedMeshComponent` | P1 | M |
| R3 | Static batching of hierarchies per chunk × material | A | `VilFurniture.cs:271-488` ≈215 | `StaticBatcher`, `MeshBake.BakeByMaterial` | P1 | M |
| R4 | CPU geometry builders that keep three's V and non-indexed order (`Geometry` flips V) | C | `VilStructureView.cs:12-77`, `RockBuilder.cs:32-78`, `TerrainView.cs:76-85,213-243`, `VilViews.cs:63-88` ≈250 | `Geometry.UvConvention.Three`, `AddTri`, `ToMesh(nonIndexed)`, `TileQuads`, `QuantizeColors8` | P1 | M |
| R5 | Kitbash primitives + skinned part merging ("Mesher") | C (+A) | `Characters/Geo.cs:38-345`, `Body.cs:128-167`, `Items.cs:13-46`, `VillagerView.cs:104-136` ≈490 | `Geometry.SetJoints/SetAttribute/ToSkinnedMesh`, `Geom.Between`, `Shell`, `TubeThrough`, `AtlasCell` | P2 | M |
| R6 | Dynamic tubes (+ BeastBatch: skinning used as batching) | A (+B) | `Beasts/BeastBatch.cs` 89, `Demonic/DemonTube.cs:10-179` ≈260 | BeastBatch → `InstancedMeshComponent`; new `TubeRenderer` and `Curves.ParallelTransport` | P2 | M |
| R7 | Meshes recreated on resize; rebuilds where a draw range would do | C | `VilStructureView.cs:126-145,722-727,766-779`, `TerrainView.cs:232-262`, `VilFurniture.cs:412-452` | Growable `Mesh.SetData(v, i)`; use `SetDrawRange` | P2 | S |
| R8 | Terrain raw GL (`TexSubImage2D`, `MaxLevel`) + an atlas instead of an array | B | `TerrainView.cs:159-170`, `TerrainTextures.cs:27-54`, `TerrainShaders.cs:19-32` ≈50 | `Texture.UpdateFrom`, `TextureOptions.MaxLevel`, `Texture.CreateArray` | P2 | S |
| R9 | Tile-splat terrain + chunked tile meshes with 3×3 invalidation | A | `TerrainShaders.cs:14-282`, `TerrainView.cs:60-296`, `RockBuilder.cs:122-249` ≈650 | `TileSplatTerrain`, `ChunkedTileMesh`, `Mesh` groups | P2 | L |
| R10 | Shader globals, own clock, GLSL chunk library, channel→uniform drivers | A (+C) | `VfxShared.cs:16-30`, `VfxGl.cs:34-44,153-215`, `DemonicMats.cs:27-31,163-253`, `OverlordRig.cs:120-138,235-298` … ≈300 | `ShaderGlobals.Set`, `Material.Clock`, `ShaderChunks`/`SurfaceHook.Includes`, `MaterialDriver.Bind`, hook access to `u_view` | P2 | S |
| R11 | Ground overlay shapes, thick lines, world labels (4 copies) | A | `Game/GameViews.cs:528-584`, `NatureViews.cs:47-75`, `LandmarkViews.cs:139-168`, `VilViews.cs:40-61` | `Overlay.Ring/Disc/Rect/Frame`, world-space lines, `WorldLabels` | P3 | S |
| R12 | Binary geometry-pack loader | A | `NatureLibrary.cs:146-176` | `GeometryPack` asset | P3 | S |
| **V** | **VFX** | | | | | |
| V1 | GPU analytic particle pool (`Emitter` + ring buffer) | C | `Vfx/Particles.cs:22-339` ≈320 | `GpuParticlePool` + `ParticleTemplate` (§2.4 lists what `ParticleSystem3D` lacks) | P1 | L |
| V2 | Immediate-mode world sprite batch | A | `Vfx/Sprites.cs:10-142` ≈130 | `SpriteBatch3D` | P1 | M |
| V3 | Ribbons, trail history (7 copies), lightning, world trails | A | `Ribbons.cs:10-215`, `Kit.cs:205-254`, `Sludge.cs:139-180`, `Wisps.cs:99-138` ≈400 | `RibbonBatch`, `TrailHistory`, `Lightning.Build` | P1 | M |
| V4 | Effect runtime (recipes, handles, loops, fades, follow) | A | `Kit.cs:12-73`, `Vfx.cs:34-224` ≈180 | `EffectRunner<TCtx>`, `EffectDef` | P2 | M |
| V5 | LightPool2D helpers: flashes, pooling, caps, clustering, follow-node (5 copies) | C | `LightFx.cs:11-84`, `Fire.cs:205-238`, 5 light-anchor syncs ≈165 | `LightPool2D.Flash/Capacity/Acquire`, `LightCluster2D`, `LightHandle2D.Follow` | P2 | S |
| V6 | VFX meshes and debris chunks instanced by hand, one material per chunk | B | `Vfx/Meshes.cs:15-136`, `Vfx/Chunks.cs:18-127` ≈285 | `InstancedMeshComponent` + `SetInstanceAttribute`; `Geometry.Cylinder/Sphere` | P2 | S |
| V7 | Ambient precipitation field | A | `Weather.cs:22-84,127-157,248-301` ≈150 | `AmbientParticleField` | P2 | M |
| V8 | Status overlays: follow/cull + shell overlay materials (skinned bug) | C | `Status.cs:74-118,651-689` ≈85 | `MeshComponent/SkinnedMeshComponent.OverlayMaterials` | P2 | M |
| V9 | Ground decals (faked with particles) | A | `Kit.cs:183-200` | `DecalBatch` | P2 | M |
| V10 | View overlay + additive screen flash | C | `Weather.cs:86-125,159-184,227-245`, `Vfx.cs:98,213-218` ≈80 | `PostFx.Flash(color, amount, decay, Add)`; a `PostPass` with world position; a pre-night stage | P3 | S |
| V11 | Camera shake | A | `Game/NetherApp.cs:37,172,384` | `Camera.Shake(amount, decay)` | P3 | S |
| V12 | Projectile arcs + ballistic debris | A | `Projectiles.cs:52-106`, `FxSpells.cs:31-47,166-174` ≈70 | `BallisticPath`, `Ballistic.Step` | P3 | S |
| **N** | **Animation** | | | | | |
| N1 | Five live procedural pose animators (villager, beast, fiend, monster, overlord) | C | `VillagerView.cs:482-579`, `BeastView.cs:13-291`, `FiendView.cs:100-215`, `MonsterView.cs:111-294`, `OverlordRig.cs:12-115` ≈650 | `ProceduralRig`/`AnimationClip.Live(ctx)`, `EulerOrder`, Euler-space blending + frozen-snapshot smoothstep cross-fade, per-channel masks, scalar channels (§2.5) | P1 | L |
| N2 | Smoothstep sparse keys with loop seam, envelopes, springs | C | `Anim.cs:64-112`, `OverlordRig.cs:25-50`, `Overlord.cs:160-163`, `VillagerView.cs:561-575` ≈90 | `Interpolation.SmoothStep`, `ClipBuilder.LoopSeam/Order/Radians`, `MathX.Keys/Envelope/Spring` | P2 | S |
| N3 | Procedural gaits and secondary motion + joint chains/mirroring | A | `Quad.cs:70-134`, `Arachnids.cs:83-96`, `FiendAnim.cs`, `MonsterAnim.cs`, `Anim.cs:131-179` ≈460 | `ProcMotion.ChainWave/GaitPhase/LegCycle/Flap/Breathe`, `Rig.Chain`, `PoseChannels.Mirror` | P2 | M |
| **P** | **Offscreen rendering** | | | | | |
| P1 | Creature-portrait tonemap and alpha workarounds (4 approaches) | B | `BeastPortrait.cs`, `FiendPortrait.cs`, `FiendMats.cs`, `MonsterPortrait.cs`, `MonsterMats.cs` ≈230 | `SnapshotOptions { Tonemap = Neutral, ThreeAlpha, Premultiplied }` | P1 | M |
| P2 | Portrait "studio" scaffolding (3 copies) | C | `BeastPortrait.cs:104-140`, `FiendPortrait.cs:13-46`, `MonsterPortrait.cs:16-54` ≈110 | `Snapshot.Portrait(subject, rig, focus, dir, fov)`, `WorldEnvironment.SetHemisphereThree`, LRU `SnapshotCache` | P2 | S |
| P3 | Live 3D stage in the UI (30 Hz readback + CPU ACES) | B (+A) | `Ui/Menus/OverlordStage.cs:84-258` ≈150 | `Snapshot.RenderTexture` + `SnapshotOptions(AcesFilmic)`; a `SceneView` widget; a core `SimObject.WorldBounds` | P2 | M |
| **U** | **UI** | | | | | |
| U1 | Own DOM / HTML parser / CSS cascade / events on Gui `Box` | B | `Ui/Core/{El,Html,Css,Dom,UiRoot}.cs` ≈2.4k | Migrate the HUD and menus to `BdvEngine.Dom` (Delvehold's pattern) | P1 | L |
| U2 | Gui layout/paint conformance fixes done in the game | C | `El.cs:365-551,716-754`, `Theme.cs:606-616`, `Html.cs:183-185` ≈200 | Fix `Gui/Box.cs` (Standard mode) | P1 | M |
| U3 | No culling of scrolled-out children; every box laid out every frame | C | `El.cs:767-777`, `Hud/LogPanel.cs:16-19,68-79` | `Box.Render` clip-culling, `LayoutDirty`, `VirtualList<T>` | P1 | M |
| U4 | Attribute-delegated HTML tooltips | C | `Hud/Popups.cs:10-99` ≈90 | `TooltipManager.KeyFrom/Build/RefreshInterval/ShowAt`; a Dom tooltip kit | P1 | M |
| U5 | Form controls (text, select popup, range) | B/C | `Core/Widgets.cs:10-259` ≈250 | Dom `FormElements`; CSS-styled Gui widgets | P2 | M |
| U6 | Context menu with submenus | A | `Hud/Popups.cs:103-267` ≈120 | `ContextMenu.Open(root, x, y, entries)` | P2 | M |
| U7 | Modals, toasts and floating text are hard-styled in the engine | C | `Popups.cs:271-355`, `Overlays.cs:144-192,238-266` ≈165 | Class-themable `Modal` / `ToastQueue` / `FloatingNumbers` with curve parameters | P2 | S |
| U8 | Pooled world-anchored elements (nameplates, bubbles) | A | `Hud/Overlays.cs:9-140` ≈125 | `WorldAnchorLayer<TKey>` | P2 | M |
| U9 | Minimap widget | A | `Hud/RightColumn.cs:76-174` ≈100 | `MinimapView` (dirty-rect upload) | P2 | M |
| U10 | Image registry, icon and portrait texture caches | C | `UiAssets.cs:44-130`, `HudImpl.cs:184-216`, `TopBar.cs:260-268`, `MenusImpl.cs:288-293` ≈130 | `ImageRegistry.Register(Texture)`, `AddScheme`, `BaseDir`; `TextureOptions.AlphaBleed` | P2 | S |
| U11 | Number/time formatting, rich-text links, English helpers | A (+B) | `Ui/Core/Dom.cs:13-145`, `BestiaryCtx.cs:340`, `LifeCtx.cs:270`, `Kernel/JsMath.cs:87-92`, `Clock.cs:32-37` ≈120 | A `Fmt` kit on `JsNum`; a `<link>` rich tag; `TextFormat.Plural/Article` | P2 | S |
| U12 | Key names, UI dump, `WorldPreview` raster, menu embers | B | `UiRoot.cs:29-32,179-201`, `Dev/UiDebug.cs`, `MenusImpl.cs:63-96,558-657` ≈230 | Dom `KeyNames`/`SimulatedInput`, `UiLayoutInspector`, Canvas2D | P3 | S |
| **A** | **Audio** | | | | | |
| A1 | Pan-law tables, headroom, raw OpenAL listener gain | B | `Audio/AudioData.cs:303-353`, `NetherAudio.cs:43-44,231-243`, `NetherLimiter.cs:106-111` ≈80 | `AudioManager.PanLaw = WebAudio`, `MaxSourceGain`, `ListenerGain` | P1 | S |
| A2 | Random loop phase via rotated PCM copies (3× memory) | B | `NetherAudio.cs:45-46,262-271`, `AudioData.cs:290-300` ≈25 | `PlayOptions.RandomOffset` | P1 | S |
| A3 | Voice manager + nearest-N virtual loops | C | `NetherAudio.cs:67-118,434-602` ≈215 | `SfxBank` (score, flood guard, no-repeat takes, nearest-N loops) | P1 | M |
| A4 | Music beds (crossfade, intro→loop handover) + ducking | C (+A) | `Audio/NetherMusic.cs` 193, `NetherAudio.cs:311-316,642-646` ≈190 | `MusicBeds` (StartTogether-aligned); `AudioManager.Duck(channels, depth, seconds)`; exponential `FadeTo` | P1 | M |
| A5 | View-relative top-down spatial model | C | `NetherAudio.cs:39-42,346-409` ≈60 | `ISpatialModel` (gain, pan, cutoff, send); `ViewRelative2D` | P2 | M |
| A6 | Parameter-driven ambience (target functions, Poisson rates) | C | `NetherAmbience.cs:16-25,112-199` ≈110 | `AmbientBed.Layer(target)` / `Poisson(rate)` / `Smooth` / `StopAfterSilence` | P2 | M |
| A7 | Master limiter fallback (predicted-peak gain riding) | B (+C) | `NetherLimiter.cs:43-151` ≈110 | `AudioCompressor.Mode = Auto \| MasterBus \| GainRiding` for backends without a loopback | P2 | M |
| A8 | Distance low-pass "dull copy" fallback + capability sniffing | C | `NetherAudio.cs:47-56,373-400`, `AudioData.cs:271-288` ≈45 | A fallback inside `AudioFilter`; a typed `AudioManager.FiltersExact` | P3 | M |
| A9 | 2 WAV readers, RBJ biquad, loudness, block peaks, seam/corr tests, Sound Hall offline mixers | C (+A/B) | `AudioData.cs:165-269`, `NetherreignSoundHall.cs:439-660`, `AudioViews.cs:522-604` ≈520 | Public `Wav`, `Biquad`, `AudioAnalysis.Loudness/BlockPeaks/LoopSeamRatio`; `OfflineAudioContext` for the Hall renders | P2 | S |
| **G** | **Game shell and tooling** | | | | | |
| G1 | Dev-view framework + CLI + boot glue (4 games) | A (+B) | `Core/DevView.cs:7-176`, `Program.cs:9-52` ≈220 | `BdvEngine.Dev.DevView`, `[DevView]`, `Engine.RunCodeFirst(args, …)`; `ProjectArgs.Vec2/Vec3` | P1 | S |
| G2 | Top-down RTS map camera | A | `Game/MapCamera.cs` 126 | `MapControls` feeding `Battlemap/PixelArt.FrameCamera` | P1 | M |
| G3 | Frame profiler (CPU + allocations per section) | A | `Game/PerfProbe.cs` 22, `NetherApp.cs:331-396`, `Kernel/Clock.cs:116`, `CharViews.cs:79-85`, `NatureViews.cs:11-30` | `Profiler.Scope(name)` + overlay/editor panel | P2 | S |
| G4 | Self-test harness, coroutine scripts, UI input injection, hashes, pixel diffs | A | ≈20 `*SelfTest*` files and views, `GamePlayTest.cs:18-56`, `IntegrationReplay.cs:20-23`, `TerrainSelfTest.cs:17-22,228-234` | `BdvEngine.Testing`: `[SelfTest]`, `Check`, `Coroutines`, `InputManager.Inject`, `StateHash` | P2 | M |
| G5 | Maths/easing helpers duplicated ≈15× (double, envelopes, random ranges) | C | `BeastView.cs:93-120`, `FiendAnim.cs:127-139`, `MonsterAnim.cs:119-124`, `VfxShared.cs:33-80`, `Kit.cs:80-93`, trapezoid ×23 … ≈220 | `MathX` double overloads, `Envelope`, `Ramp`, `Strike`, `Wander`; RNG range helpers | P2 | S |
| G6 | Battlemap conveniences (shadow fit, ink fade by zoom, window-px mapping) | C | `Core/DevView.cs:229-276` | `BattlemapSettings.FitShadowsToView`, `OutlineFadeZoom`, window-px helpers | P3 | S |
| G7 | Ref-counted caches; render stats (reflection on `Mesh._indexCount`) | A (+B) | `VillagerView.cs:21-99,228-254`, `Items.cs:409-422`, `DemonView.cs:211-233`, `LandmarkViews.cs:88-91` | `RefCache<K,T>`, `RenderStats.Estimate(subtree)`; a public `Mesh.IndexCount` already exists | P3 | S |

## 2. Findings

### 2.1 JS parity and simulation infrastructure (K)

**K1 — TS RNG / hash / noise family (A, P1, S, ⚠sim)**
- **Code:** `Core/Rng.cs:4-181`:
  - `Rng` delegate;
  - mulberry32 `Rngs.Make` (25-39);
  - FNV `HashString` (41-46);
  - `Hash2/3` (48-66), `ValueNoise2/3` (72-94), `Fbm2/3` (97-117);
  - `Rand.*` (141-181).
- **Other copies in the game:**
  - `World/Gen/GenNoise.cs:1-44`: a fast copy for world-gen hot loops.
  - `Weighted`, three more times: `Characters/Palette.cs:64`, `World/Gen/Sites.cs:179-185`, `Nature/NatureViews.cs:120-127`.
  - `Grid.ShuffleInPlace`: `World/Gen/Grid.cs:193-202`.
  - mulberry32 again: `Ui/Menus/MenusImpl.cs:560-571`.
- **Engine today:**
  - global `BdvEngine.Three.MathUtils.seededRandom` (one static state, `Three/Math/MathUtils.cs:49`);
  - `SeededRng` (Park-Miller);
  - `Noise` (Perlin/simplex).
  None of these is a per-instance, TS-exact source.
- **Fix:** move the code verbatim into `BdvEngine.Js` (`JsRng`, `JsRandom.Mulberry32`, `HashNoise`, `Rand`), keeping the
  fast int-truncation paths.

**K2 — V8 sort (C, P1, S, ⚠sim)**
- **Code:** `Core/JsSort.cs:18-399` reproduces Chrome 154's `Array.prototype.sort`: binary insertion for ≤ 15 elements,
  TimSort with powersort and galloping above that, with the same comparator call sequence.
- **Why it matters:** random comparators (`World/Gen/Sites.cs:227,407`, `Mountains.cs:248`) consume the RNG exactly
  like V8.
- **Engine today:** `JsArrayMore.sort` (`BdvEngine/Three/Core/JsRuntime.cs:71-112`) is a stable merge sort. It gives the
  same order for consistent comparators but a different call sequence.
- **Already relied on:** Delvehold's `PORT.md:116-118` points its agents at this file.
- **Fix:** make it the engine's JS sort. Turn the TS vectors into a gate (`assets/meta/game_powers_sort_vectors.json`,
  `game_bestiary_v8sort.json`).

**K3 — JS number semantics, four copies (B, P1, S, ⚠sim)**
- **The copies:**
  - `Kernel/JsMath.cs:9-93`: `Round`, V8 `Hypot`, `ToInt32`, `Fixed`, `Str`, `D(float)`.
  - `World/Gen/JsMath.cs:7-45`: `Hypot`, Float64Round, `Min`/`Max`.
  - `Village/VilJs.cs:6-62`: `Hypot`, `Round`, `HashSeed`, `SortBy`.
  - `Characters/Geo.cs:51-52,224,249-256`: `JsNum`, `JsRound`, `ToInt32`, `Imul`.
- **Engine today:** `BdvEngine.Three.JsMath` (V8 `round` 31-36, `hypot` 41-83, `imul`/`toInt32`) and `JsNum`
  (exact `toFixed`, `String`).
- **Risk:**
  - The kernel's `Round` is `floor(x+0.5)`, and its `Fixed` rounds the G17 decimal. Both differ from V8 on rare inputs,
    so re-run `kernel`, `int:replay` and `parity` after switching.
  - `Geo.JsNum` uses .NET `"R"` formatting, which differs from JS for exponent forms. Today it only feeds cache keys.
- **Engine additions:**
  - PascalCase aliases;
  - `JsNum.FromFloatLiteral(float)`, the game's `JsMath.D`;
  - `U8Clamped(double)`, used by `World/View/Minimap.cs:110` and NovaRoma `World/Gen/Grid.cs:100`.

**K4 — JsMap/JsSet (C, P2, S, ⚠sim)**
- **Code:** `Kernel/JsMap.cs:17-272`: live insertion-order iteration, `Get` returning the default, `GetOr`,
  `JsMapConverterFactory`.
- **Third copy:** `Village/VilJs.cs:64-78` (`VilOrderedMap`).
- **Engine today:** `BdvEngine.Three.JsMap/JsSet` (`JsRuntime.cs:288,368`) have the same semantics, but the indexer
  throws, there is no System.Text.Json converter, and the API is JS-cased.

**K5 — DataBag (A, P2, M)**
- **Code:** `Kernel/DataBag.cs:23-247`: an insertion-ordered bag that stores a typed record per module key
  (`Get<T>`/`Peek<T>`; raw JSON until first access). It also has cross-module reflective reads (`Flag`, `FieldNum`,
  `SetField`) and a JSON converter.
- **Elsewhere:** Delvehold `Kernel/Js.cs:21-91` (`JsObj`/`JsRec`) solves the same problem.
- **Engine today:** nothing for runtime entity bags.

**K6 — Grid algorithms (A, P1, M, ⚠sim)**
- **Netherreign has five grid searches and three heaps:**
  - `Kernel/Path.cs:7-236`: cost-byte A* (octile × 0.7, no corner cutting, float32 g and heap keys), region labels,
    Bresenham `LineClear`, string-pull `Smooth`.
  - `World/Gen/Grid.cs:30-284`: Chamfer 3-4 (30-60), `Bfs8` (62-83), `Components`/`ComponentsByKey` (85-142),
    multi-source A* `Search` (144-191), a `Prefix` summed-area table (213-242), `Heap` (244-284).
  - `Village/VilPlanner.cs`: two more summed-area tables (39-58, 208-210), a road A* with a turn penalty and an inline
    heap (130-186), a BFS `RoadDist` (224-240).
  - `Village/VilBlueprints.cs:204-266`: `Reach`, `Connected`.
  - `World/View/TerrainView.cs:182-199`: a second chamfer.
  - Majority/cellular filters: `World/Gen/Ground.cs:48-75`, `Mountains.cs:72-89`, `Mountains.cs:137-154`.
- **Engine today:** only the navmesh, and its priority queue is private (`BdvEngine/Navigation/NavMesh.cs:307`).
- **Proposed `BdvEngine.Grids`:**
  - `GridPathfinder(IGridCost)` with `Find(near, budget, allowBlockedGoal)`, `Regions`, `LineClear`, `Smooth`;
  - `GridAlgo.Chamfer/Bfs/Label/AStar(opts: Diag, CornerCut, TurnCost, Float32)`;
  - `SummedAreaTable`;
  - `BinaryHeap`.
  The defaults must keep Float32 stores, the N8 order and the heap tie order.
- **Elsewhere:** Delvehold `Kernel/Path.cs` (173), NovaRoma `Game/Nav.cs` (222) and `World/Gen/Roads.cs` (340),
  DarkerBelow `Dungeon/Nav.cs`, ColonySim `LocalAStar`.

**K7 — Spatial hash (C, P2, S, ⚠sim)**
- **Code:** `Kernel/Tiles.cs:77-117`. Cells keep insertion order, so query order is deterministic.
- **Engine today:** `BdvEngine/Physics/SpatialHash.cs:39` is `internal` and handles colliders only.
- **Fix:** a public `SpatialHash2D<T>(cell, Func<T, Vector2>)`.
- **Elsewhere:** ColonySim `World/Streaming/SpatialHash.cs`.

**K8 — EventBus (C, P2, S)**
- **Code:** `Kernel/Clock.cs:94-133`: keyed by type, synchronous, copy-on-write handler arrays, exception isolation, a
  `Prof` hook.
- **Engine today:** `MessageBus` (`BdvEngine/Com/MessageBus.cs`) uses string codes and queues 10 messages per tick;
  `Signal<T>` is per object. Neither fits a simulation-wide typed bus.

**K9 — Saves and settings (C, P3, S)**
- **Code:** `Kernel/Save.cs:40-130` (slots, atomic write, an `index.json` with day/archetype/thumbnail, a `DirOverride`
  for tests); `Ui/Ui.cs:15-85` (a settings JSON).
- **Engine today:** `SaveManager` lacks custom `JsonSerializerOptions` (camelCase, fields, ±Infinity), a metadata
  index and a directory override. Dom's `localStorage` covers settings.
- **Elsewhere:** NovaRoma `Game/SaveStore.cs`, DarkerBelow `Game/Profile.cs`, Delvehold `Kernel/Save.cs`.

**K10 — Sim toolkit (A, P3, L, ⚠sim)**
- **Code:**
  - the utility brain (`Kernel/Brain.cs:33-91`);
  - the task/step runner (`Kernel/Tasks.cs`);
  - status hooks (`Kernel/Status.cs`);
  - interval systems and a by-name delegate bridge (`Kernel/Sim.cs:121-160,205-206`).
- **Assessment:** these are generic patterns, but they are coupled to `Character`/`GameWorld` and to the TS RNG order.
  Extract them only if a second sim game wants them.

**K11 — World-gen primitives (A, P3, M, ⚠sim)**
- **Code:**
  - best-candidate sampling: `Regions.cs:22-35`, `Mountains.cs:26-46`;
  - Lloyd relaxation: `Regions.cs:36-48`;
  - warped weighted Voronoi: `Regions.cs:49-59`;
  - cellular-automaton caves: `Mountains.cs:128-154`;
  - Prim MST: `Mountains.cs:196-218`;
  - blob stamp and polyline smoothing: `Water.cs:7-20,166-169`;
  - safe-to-block ring test: `Scatter.cs:25-40`.
- **Constraint:** the RNG call order is part of each algorithm. Engine versions must take a `JsRng` and keep that order;
  otherwise leave them in the game.

**K12 — Grid rotation (A, P3, S, ⚠sim)**
- **Code:** `VilBlueprints.cs:1112-1179` (`RotateOnce`), `VilFurniture.cs:220-240`, `LandmarkView.cs:69-84`.
- **Fix:** `Grid2D.Rotate90`, `Footprint.Rotate`.
- **What stays in the game:** the furnishing solver (`VilBlueprints.cs:45-445`). It rolls the RNG inside its candidate
  loops. Only its reachability helper belongs in K6.

### 2.2 Scene, assets, materials (S)

**S1 — three.js maths on engine transforms (C, P1, S)**
- **Code:** `Core/Three.cs:20-122`, identical in NovaRoma and DarkerBelow:
  - `Euler(x,y,z,order)` for all six orders;
  - `Mul` in three's order;
  - `ToEulerXYZ`;
  - `LookAt` (+Z faces the target);
  - `SetEuler`/`SetQuaternion`/`GetQuaternion` on `Transform`;
  - `Compose`;
  - parent-walking `WorldMatrix`/`WorldPosition`/`LocalToWorld` for mid-frame use.
- **Engine gap:** `Transform.Rotation` applies X, then Y, then Z about the parent axes (`BdvEngine/Animation/Rig.cs:170-177`).
  That is three's "ZYX" order; PORT.md calls this "the #1 porting bug".
- **Fix:** `Transform.SetEuler(x, y, z, EulerOrder)`, `QuaternionX.FromEuler/Mul`, `SimObject.ComputeWorldMatrix()`.

**S2 — Colour helpers (A, P1, S)**
- **Code:**
  - `Core/Hex.cs:14-40` (identical in three games);
  - a cached `lin` in `Vfx/VfxShared.cs:68-74`;
  - HSL helpers in `Characters/Palette.cs:73-118` (used by `RandomAppearance`, ⚠sim);
  - double-precision sRGB in `World/View/RockBuilder.cs:25-30`.
- **Engine today:** `Color` is bytes. Only `BdvEngine.Three.Color` converts colour spaces, and only as a three object.
- **Fix:** `Color.FromHexLinear(uint, a)`, `ColorSpace.SrgbToLinear(float|double)`, HSL helpers for `Vector3`.

**S3 — `ThreeGeo` (B + C, P1, M)**
- **Code:** `Characters/ThreeGeo.cs:1-579`:
  - `D3`, `TColor`, `DQ` (setFromEuler / setFromUnitVectors), `M4` (compose, normal matrix);
  - a `G` BufferGeometry (applyMatrix4, computeVertexNormals, toNonIndexed);
  - Sphere, Capsule, Cylinder, Cone, Box, Torus and Lathe generators, "verbatim r186".
- **Engine today:** `BdvEngine.Three` provides all of it, gated numerically identical to three, with bit-identical
  geometry (`Three/Math/*`, `Three/Core/BufferGeometry.cs`, `Three/Geometries/*`). Delvehold builds its character kit
  on it (`Delvehold/Models/Characters/Geo.cs`).
- **Missing (C):** a public `BufferGeometry` → engine `Mesh`/`Geometry` bridge. `GeometryBridge`
  (`Three/Renderers/Bridges.cs:248`) is internal. That gap, plus the CS0104 name clashes, is why the game rolled its own.
- **Elsewhere:** NovaRoma `Structures/Kit/KMath.cs`, `Characters/Anim/Tq.cs`; DarkerBelow `Characters/Anim/Tq.cs`, `Game/Js.cs`.

**S4 — Model library and skinned templates (A, P1, M)**
- **`Core/Assets.cs:24-239` does all of this:**
  - asset-root discovery;
  - a texture cache;
  - `MatDesc` → `Material`;
  - a GLB **template cache** with the `~hidden` convention;
  - a deep **clone** that shares meshes and materials and rebinds skins.
- **Skeleton instantiation from exported skinned GLBs, four more times (≈200 LOC):**
  - `Beasts/BeastAsset.cs:86-149,218-237`;
  - `Fiends/FiendTemplate.cs:111-135` + `FiendView.cs:50-61`;
  - `Monsters/MonsterDef.cs:94-147` + `MonsterView.cs:74-80`;
  - `Characters/VillagerView.cs:267-279`.
- **Engine today:** `World.Load` re-parses the file on every call, `GlbLoader` has no cache, and `Resources` does not
  handle `.glb`. `SimObject.FindChild/Descendants` already replace the game's `Find`/`Walk` (B).
- **Fix:**
  - `ModelLibrary.Instantiate(path)`;
  - `SimObject.CloneShared(nextId)`;
  - `SkinnedTemplate.From(glbRoot).Instantiate(container)`;
  - `Skeleton.Build(names, parents, rest)`;
  - `Rig.Chains(regex)`;
  - an engine `ThreeExport.Material(MatDesc)` for the TS export pipeline.
- **Elsewhere:** NovaRoma `Core/Assets.cs:220`, `Creatures/CrAsset.cs:203`, `Bosses/BossBase.cs:105`,
  `Characters/Rig.cs:79`; DarkerBelow `Core/Assets.cs:217`, `Characters/Humanoid.cs:208`, `Armor.cs:79`, `Fp/FpBody.cs:101`.

**S5 — GLB loader gaps (C, P2, M)**
- **Engine today:** `BdvEngine/Core/GlbLoader.cs:97-99` builds primitives per node ("rather than cached per mesh"). It
  reads neither `EXT_mesh_gpu_instancing` nor a castShadow extra.
- **Game workarounds:**
  - `DemonModel.ShareMesh` and `SkinMerge` (`Demonic/DemonicMats.cs:318-370`), which merges three eyes into one skinned
    mesh to get one draw call;
  - `DemonBubbles` (`DemonTube.cs:183-227`);
  - landmark `Bubbles`/`Motes` (`LandmarkView.cs:287-351`).
- **Fix:** cache primitives by (mesh, skinned); map the extension to `InstancedMeshComponent`; read `extras.castShadow`.

**S6 — Global SimObject id counter (A, P1, S)**
- **Code:** `Contracts/Interfaces.cs:10-15`, identical in NovaRoma (`:11`) and DarkerBelow (`:10`).
- **Engine gap:** every `SimObject` needs an id. `World.NextId` is per world, and `NodeIds`
  (`Project/PackedScene.cs:163`) is internal.
- **Fix:** `new SimObject(name)` with an automatic global id.

**S7 — Per-object material state (A, P1, M)**
- **Four status-tint systems.** They share the formula `mix(albedo, tint·(k0 + luma·k1), a)` with different constants
  (≈430 LOC):
  - `Characters/Atlas.cs:53-57,110-134`: three materials per villager, so villagers never auto-instance;
  - `Beasts/BeastAsset.cs:245-296`;
  - `Fiends/FiendMats.cs:15-117` + `FiendView.cs:124-149`;
  - `Monsters/MonsterMats.cs:19-166` + `MonsterView.cs:153-232`.
- **Component Remove+Add swaps,** because mesh and material are readonly (`BdvEngine/3d/MeshComponent.cs:21-29`;
  `SkinnedMeshComponent` takes the material by name at construction; `LandmarkMats.cs:85-91` says "MeshComponent is
  immutable: replace the component"):
  - `DemonicMats.cs:290-330`, `DemonDecor.cs:247-314`, `OverlordRig.cs:314-323`;
  - `VilFurniture.cs:67-183`, `NatureLayer.cs:120-127`, `VilStructureView.cs:126-145`.
- **Hand-written material clones:** `VilFurniture.cs:121-140`, `LandmarkMats.cs:76-83`, `DemonicMats.cs:296-308`.
- **Hand copies of the body of `Materials.Shader`,** because it caches by name (`BdvEngine/Core/Materials.cs:58-70`):
  `DemonicMats.cs:206-214`, `DemonDecor.cs:305-322`, `OverlordRig.cs:251-253`.
- **A pool of short-lived "hit" materials,** because a per-instance hit time cannot be passed: `NatureMaterial.cs:211-236`.
- **Release juggling:** `Atlas.cs:139-146`, `MonsterMats.cs:169-173`. `MaterialManager` has no `Release`.
- **Fix:**
  - settable `MeshComponent/SkinnedMeshComponent.Mesh/Material` (re-keys instancing);
  - `Material.Clone(name)`;
  - per-draw `component.Uniforms.Set(...)`, a MaterialPropertyBlock that feeds `i_*` attributes when instanced;
  - `Materials.Shader(name, GlslMeshShader shared)`;
  - `MaterialManager.Release`;
  - optional `MaterialFx.SetTint/SetOpacity/SetGhost(root)` with `SurfaceHooks.StatusTint(k0, k1)`.
- **Elsewhere:** NovaRoma `Characters/CharMats.cs:73,222-291`, `Creatures/CreatureBase.cs:315-324`; DarkerBelow
  `Creatures/CreatureShader.cs`, `Characters/CharMats.cs:45`; `Assets.MaterialInstance` in all three ports.

**S8 — `MatDesc` loader fidelity (B + C, P1, S)**
- **Root cause:** `Core/Assets.cs:120-154`:
  - ignores `MatDesc.AlphaMap`;
  - builds colours with a byte `Color.FromFloats`, which clamps HDR;
  - uses the single-pass `TwoSided()`;
  - has no `vertexColors = false` and no per-mesh cast flag.
- **Six module workarounds follow from it:**
  - alphaMap hooks: `VilFurniture.cs:47-70`, `DemonicMats.cs:81-86,145-160`;
  - HDR "gain" hooks: `LandmarkMats.cs:3-7,20-21,51-55`, `LandmarkProps.cs:75-103`, `Demonic/Overlord.cs:109`;
  - `BeastAsset.FixColors` (`Beasts/BeastAsset.cs:179-202`);
  - `u_glowK` (`MonsterMats.cs:5-6,120-126`, `Atlas.cs:95`);
  - non-casting copies: `VilMats.cs:39-54`, `DemonicMats.cs:131-142,258-265`, `LandmarkMats.cs:59-122`.
- **B:** `Material.AlphaMap`/`WithAlphaMap`, `ColorLinear` (unclamped) and `Side = MaterialSide.Double` all exist.
- **C:**
  - `Material.UseVertexColors` is missing.
  - `MeshComponent.CastShadows` exists, but any override takes the object out of auto-instancing
    (`BdvEngine/Core/MeshRenderer.cs:1246-1248`). Put (cast, receive) into the instancing key.

**S9 — Material caches (A, P2, S)**
- **Code:** `Core/Placeholder.cs:13-33` caches three-style `flat(hex)` and `glow(hex, i)` materials, and every
  `*Mats.cs` keeps its own dictionary.
- **Engine gap:** `Materials.New` always creates a new material.
- **Fix:** `Materials.Cached(key, factory)`, `Materials.Flat(hex)`, `Glow(hex, i)`.

**S10 — Two-pass rendering and skinned transparency (B + C, P2, S)**
- **Code:**
  - a `u_side` discard and back-face partner meshes: `MonsterMats.cs:43-50,94-107`, `MonsterView.cs:209-232`;
  - a separate translucent node to force draw order: `FiendView.cs:62-75`.
- **B:** `Material.Side = Double` already draws three's two passes on the skinned path
  (`BdvEngine/Core/MeshRenderer.cs:576-583`). The game's loader uses the single-pass `TwoSided()`.
- **C:** skinned transparent meshes draw in component order, mixed with opaque ones, unless `Transparency.SortSkinned`
  is on (`MeshRenderer.cs:237-247`). Always defer them until after skinned opaque meshes.

**S11 — Palette slots (A, P2, M)**
- **Code:** vertex alpha = slot / 16, read against 8 palette uniforms (`Atlas.cs:29-34,104-107`, `Palette.cs:165-201`).
- **Elsewhere:** NovaRoma `Characters/BodyParts.cs` bakes one mesh per palette key; Delvehold `Models/Characters/Palette.cs`.
- **Fix:** `Material.WithPalette(slots)` + `SetPaletteColor`, or a special case of S7's per-draw uniforms.

**S12 — Images (C + A, P2, M)**
- **Name clash:** `Contracts/Types.cs:533-552` (`Netherreign.RgbaImage`) shadows `BdvEngine.RgbaImage`
  (`Graphics/Canvas/RgbaImage.cs:9`). NovaRoma has a third copy. The engine type lacks the game's cached `ToTexture()`
  and `Invalidate()`, plus a version counter and dirty-rect upload (needed by U9).
- **8-way ink-outline + drop-shadow stamp, three copies:** `Beasts/BeastPortrait.cs:194-245`,
  `Fiends/FiendPortrait.cs:94-128`, `Monsters/MonsterPortrait.cs:108-173`.
- **Contact-sheet compositing, three copies:** `CharViews.cs:366-390`, `BeastViews.cs:295-331`, `MonsterViews.cs:245-257`.
- **Fix:** either Canvas2D (Chrome-exact `drawImage` at sub-pixel offsets, `source-atop`, shadows: closer to the TS
  canvas than the hand-rolled sampling), or `ImageOps.InkOutline(img, width, color, dirs, shadow)` and `RgbaImage.DrawOver`.

### 2.3 Rendering, batching, geometry (R)

**R1 — Code-driven draws and raw GL (C, part B; P1, M)**
- **Code:** `Vfx/VfxGl.cs:18-150`:
  - `IVfxDraw`;
  - `VfxShader : MeshShader` forces a premultiplied `BlendFuncSeparate` inside `SetObject` (:49) and dispatches the
    batch's own VAO draw there (:50);
  - a degenerate ±5000 `Dummy` mesh (:76) makes the renderer's own draw a no-op;
  - a `GlBuf` raw-buffer helper.
  Six per-batch draw blocks ride on it: `Particles.cs:295-338`, `Sprites.cs:113-141`, `Ribbons.cs:187-214`,
  `Meshes.cs:49-71`, `Fire.cs:241-264`, `Weather.cs:127-184`.
- **Why (`VfxGl.cs:4-10`):** "engine blend modes are Alpha / Additive only", plus streamed geometry with arbitrary
  instanced attributes.
- **B, now in the engine:** `Material.CustomBlend` (`BdvEngine/Graphics/Material.cs:59-63,224`, applied at
  `MeshRenderer.cs:498-503`) gives premultiplied blending. `RenderOrder` already sorts transparents (`MeshRenderer.cs:1079-1082`).
- **C, still missing:**
  1. No supported custom-draw renderable in the sorted transparent pass.
  2. The explicit-instancing lane allows at most 4 custom per-instance attributes of at most vec4
     (`3d/MeshAttributes.cs:145-177`), plus a mandatory mat4 and colour: 36 floats or fewer. Particles need 44.
  3. `InstancedMeshComponent.Prepare` re-inverts normal matrices, recomputes bounds and re-allocates the buffer whenever
     `Count` or a matrix changes (`InstancedMeshComponent.cs:108-135`).
  4. `Mesh.UpdateVertexData` needs the same vertex count, uploads in full, and has no index update (`3d/Mesh.cs:392-404`).
- **Fix:**
  - `CustomDrawComponent(Material, ICustomDraw) { Bounds, RenderOrder }`, with state (including `CustomBlend`) applied
    by the renderer;
  - a data-only `InstanceStream(capacity, layout)` with `AddUpdateRange`, and `InstancedMeshComponent { UseMatrices = false }`;
  - `BlendMode.Premultiplied`.
- **Elsewhere:** NovaRoma `Vfx/VfxGl.cs` (337) and DarkerBelow `Vfx/VfxGl.cs` (237) are copies. Delvehold avoids it with
  `BdvEngine.Three` `ShaderMaterial` + `CustomBlending`, which only works inside a `WebGLRenderer` scene.

**R2 — Nature instancing (C + A, P1, M)**
- **How it works today:** `Nature/NatureLayer.cs:1-13`:
  - one `SimObject` per tree, auto-instanced;
  - a 24-bit per-instance code hidden in the translation Y (`:158-166`) and subtracted again in `WorldVertex`
    (`NatureMaterial.cs:60-88,132`);
  - LOD chosen by visible width (`:65-70,279-300`);
  - 16-tile chunks detached when outside the view rect (`:43-115`).
- **Why:** "The engine's instancing only carries the model matrix" (`NatureMaterial.cs:8-9`). `Mesh.FloatsPerInstance`
  is 16 + 9 (`BdvEngine/3d/Mesh.cs:106`).
- **Why not `InstancedMeshComponent`:** TS used a `BatchedMesh`, with many geometries, per-instance culling and
  per-instance form switching. `InstancedMeshComponent` holds one mesh per component and culls only by the union of
  all instances.
- **Why not `LodComponent`:** it selects by distance, which is meaningless for a pure top-down ortho camera.
- **B (partial):** the vertex attributes packed into the normal and colour slots (`NatureLibrary.cs:219-264`; also
  `OverlordRig.cs:148-152`) can now use `Mesh.SetAttribute`. Nature needs exactly 4 attributes, and this removes the
  12-bit quantisation.
- **Fix:**
  - `MeshComponent.InstanceData` (a vec4 → `i_data`, +16 B per instance);
  - `LodComponent.Metric = OrthoVisibleWidth | ScreenSize`;
  - `SpatialChunks(cell, margin)`;
  - optionally `BatchedMeshComponent`.
- **Elsewhere:** NovaRoma `World/Render/ScatterRenderer.cs` (same pattern), NovaRoma `Nature/NatureMats.cs:13,17`.

**R3 — Static batching (A, P1, M)**
- **Code:** `Village/VilFurniture.cs:271-488` (`VilFurnitureLayer`):
  - chooses instancing or batching by template count (threshold 12);
  - keys 16-tile chunks and rebuilds dirty ones lazily;
  - bakes subtrees into world space per material.
- **Bug:** normals at `:474-480` (`TransformNormal` by the translation-free matrix) should use the inverse-transpose.
- **Engine today:** `Geometry.Append/Merge` merge geometry, but nothing batches hierarchies.
- **Fix:** `StaticBatcher(root, chunk, instanceThreshold)`, `MeshBake.BakeByMaterial(subtree)`.
- **Elsewhere:** DarkerBelow `Dungeon/Batch.cs`, Delvehold `Terrain/Chunk.cs`.

**R4 — three-convention CPU geometry (C, P1, M)**
- **Code:**
  - `VilStructureView.cs:12-77` (`VilGeo`);
  - `RockBuilder.cs:32-78` (`Buf`, Uint8 colour quantisation);
  - `TerrainView.cs:76-85,213-243` (ground and water quads);
  - `VilViews.cs:63-88`;
  - plus sequential index arrays that are not needed (`VilFurniture.cs:441-443`, `RockBuilder.cs:243-245` …).
- **Why not `Geometry`:** it stores `v = 1 − v_three` (`BdvEngine/Geometry/Geometry.cs:16-17`), and `vil_selftest`
  compares vertex-for-vertex with the TS GLBs.
- **Fix:** `Geometry.UvConvention = Three`, a non-indexed `AddTri(...)` fast path, `ToMesh(nonIndexed)`,
  `QuantizeColors8`, `Geometry.TileQuads(w, h, include)`.
- **Elsewhere:** NovaRoma `Structures/Kit/TGeo.cs` and DarkerBelow `Dungeon/Batch.cs` (`TGeo`), whose comment reads
  "UVs converted back to three's v".

**R5 — Kitbash primitives and the skinned Mesher (C + A, P2, M)**
- **Code:** `Characters/Geo.cs`:
  - template cache 38-65;
  - `RoundedBox` 78-92, `Shell` 99-148, `Tube` with per-point radii and fan caps 151-194;
  - `Between`/`CapsuleBetween` 206-221;
  - `CellUV` atlas remap 236-245;
  - `Mesher` 260-345: atlas UVs, palette slot, vertex AO, rigid or two-bone skin weights, winding flip, merged per
    material bucket.
- **Also:**
  - the `pos3 nrm3 uv2 joints4 weights4 rgba4` interleaving: `VillagerView.cs:104-136`;
  - the `Builder` and `IB` helpers: `Body.cs:128-167`, `Items.cs:13-46`.
- **Engine today:** `Geometry` has no joints, weights or custom per-vertex attributes. `SkinBuilder.Build` weights by
  distance and drops colours. `Geometry.Tube` uses Frenet frames, so its topology differs.
- **Fix:**
  - `Geometry.SetJoints/SetAttribute/ToSkinnedMesh`, or a `SkinnedGeometryBuilder`;
  - `Mesh.FromArrays(...)`;
  - `Geom.Between`;
  - `Geometry.Shell`, `Geometry.TubeThrough(points, radii)`, `Geometry.AtlasCell`.
- **Elsewhere:** Delvehold `Models/Characters/Geo.cs:196-245`, NovaRoma `Characters/BodyParts.cs:7-17,341`.

**R6 — Dynamic tubes; skinning used for batching (A + B, P2, M)**
- **`Beasts/BeastBatch.cs:9-89`:**
  - Rigidly skins N copies to N joints because "transparent materials don't instance in the engine".
  - That is only true of auto-instancing: `InstancedMeshComponent` supports transparent and additive materials (B).
- **`Demonic/DemonTube.cs:10-179`:**
  - Turns every tube ring into a skinned joint, "without per-frame mesh uploads", with parallel-transport frames
    seeded by `up`.
  - Used by tentacles, orb trails, Meddler, Primordial, Prism and puppet strings.
  - Engine gaps: `Geometry.Tube` is static, and `Curves.ComputeFrenetFrames` (`Geometry/Curves.cs:105`) has no
    seeded `up`.
- **Fix (A):** `TubeRenderer(tubes, rings, radial, radius, color, material)` with `SetPath(i, points, up)`, and
  `Curves.ParallelTransport(points, up)`.

**R7 — Mesh resizing and draw range (C, P2, S)**
- **Recreated on resize:** `VilStructureView.cs:126-145,722-727`, `TerrainView.cs:232-262` and `VilFurniture.cs:412-452`
  dispose and recreate `Mesh` + `MeshComponent` whenever the size changes.
- **Rebuilt instead of ranged:** `VilStructureView.cs:766-779` rebuilds the vein mesh with a vertex limit. Its comment
  says "vertexLimit = TS setDrawRange", and `Mesh.SetDrawRange` exists (B).
- **Fix:** a growable `Mesh.SetData(vertices, indices)`.

**R8 — Terrain raw GL and atlas (B, P2, S)**
- **Code:**
  - dirty rows uploaded with raw `PixelStore` + `TexSubImage2D`: `World/View/TerrainView.cs:159-170`;
  - a raw `TexParameter(MaxLevel, 5)`: `TerrainTextures.cs:51-52`;
  - a 6×5 gutter atlas, because "the engine has no texture arrays": `TerrainTextures.cs:1-6,27-54`.
- **Engine today:** `Texture.UpdateFrom(x, y, w, h, image, imageWidth)` (`Graphics/Texture.cs:184-216`),
  `TextureOptions.MaxLevel` (:35), and `Texture.CreateArray` + `SetLayer` (:316-357).
- **Benefit:** the array matches TS's DataArrayTexture (no gutter or `textureGrad` clamp) and saves ≈11 MB.
- **Scope:** these and `VfxGl` (R1) are the only raw-GL uses in the game.

**R9 — Tile-splat terrain and chunked tile meshes (A, P2, L)**
- **Code:**
  - `TerrainShaders.cs:14-282`: tile-id texture, signed distance to a tile set, priority splat with noise-jittered
    edges, flag overlays, water;
  - `TerrainView.cs:60-85,136-170,247-296`: dirty rows, chunk rebuilds;
  - `RockBuilder.cs:122-249`: a per-tile geometry cache with 3×3 invalidation, and two meshes per chunk because
    "engine meshes carry one material" (no geometry groups).
- **Engine today:** only `HeightmapTerrain` (height + vertex colour).
- **Fix:** `TileSplatTerrain` (array layers, priorities, edge noise, `SetTile`, `MarkDirty`, an overlay GLSL slot),
  `ChunkedTileMesh(w, h, chunk, build, materials)`, and multi-material `Mesh` groups.
- **Elsewhere:** NovaRoma `World/Render/Terrain.cs`, Delvehold `Terrain/Chunk.cs`.

**R10 — Shader globals, clocks, GLSL chunks, drivers (A + C, P2, S)**
- **Global uniforms and the VFX clock:** `U.Time`/`Dark`/`LIFT`/`Wind`/`Px`, pushed in `SetFrame`
  (`Vfx/VfxShared.cs:16-30`, `VfxGl.cs:34-44`).
- **Noise/fbm declared again in hooks:** `DemonicMats.cs:27-31`, `OverlordRig.cs:120-138` (Voronoi borders),
  `TerrainShaders.cs:56`, `NatureMaterial.cs:164`, `VfxGl.cs:153-215`.
- **Channel → uniform drivers:** `DemonicMats.cs:163-253`, `OverlordRig.cs:235-298`, `LandmarkView.cs:13-27`; plus
  frame-deduplicated clocks in `DemonDecor.cs:31-49` and `LandmarkProps.cs:31-38`.
- **Engine gaps:**
  - `u_time` is the wall clock, with only a global `TimeOverride` (`Graphics/GlslMaterial.cs:50-55`).
  - `hash/noise/fbm` exist only inside `Materials.Shader`, with different constants and 5 fixed octaves.
  - Hook vertex code cannot read `u_view`/`u_normalMatrix`. That is why the demon flame stays a `GlslMeshShader`
    (`DemonicMats.cs:90-114`).
- **Fix:** `ShaderGlobals.Set(name, value)`, `Material.Clock`, `ShaderChunks.Register` + `SurfaceHook.Includes`,
  `MaterialDriver.Bind(material, uniform, base, channel)`, and `u_view` exposed to hook vertex code.

**R11 — Overlay shapes, lines, labels (A, P3, S)**
- **Code:**
  - `Game/GameViews.cs:528-584`: rings, discs, squares, and rect frames built from 4 quads because engine-native
    objects have no lines;
  - three copies of world labels in dev views: `NatureViews.cs:47-75`, `LandmarkViews.cs:139-168`, `VilViews.cs:40-61`.

**R12 — Geometry pack (A, P3, S)**
- **Code:** `NatureLibrary.cs:146-176` reads a gzipped structure-of-arrays `nat_geo.bin` with ranges.
- **Fix:** a `GeometryPack` asset type.

### 2.4 VFX (V)

**V1 — GPU analytic particle pool (C, P1, L)**
- **Code:** `Vfx/Particles.cs:22-339`:
  - a fluent, zero-allocation `Emitter` template (22-86);
  - a 32k ring buffer of 44-float records;
  - vertex-shader motion (114-197): exponential drag, turbulence, orbit, ground bounce/kill, wind, delay, size power,
    lift, minimum pixel size, velocity stretch;
  - an atlas and ramp fragment shader (200-220);
  - `Emit` (249-277) and dirty-range uploads (310-327).
- **What `ParticleSystem3D` lacks** (`BdvEngine/Graphics/ParticleSystem3D.cs`):
  - **Emission:** one config per system, emitted only from the owner transform. `Burst(count)` takes no position,
    velocity or template (178-182, 286-317). 90 heterogeneous recipes would need dozens of systems and draw calls.
  - **Simulation:** CPU Euler steps with linear drag (229-231), so trajectories change.
  - **Colour:** 8-bit `Color` start→end only (134-135, 413-422). There is no HDR above 1, and in this look only
    emissive values above 1 bloom.
  - **Texture and orientation:** one texture, no atlas or flipbook frames. Camera-facing quads only: no ground-flat,
    upright or velocity-stretched quads.
  - **Blending:** Alpha *or* Additive per system. Premultiplied mixing in one batch is not possible.
  - **Ordering:** no `RenderOrder`; particles always draw after the transparents.
  - **Missing outright:** fade in/out envelopes, ramps, erode, emissive night boost, delay, orbit, turbulence, wind,
    bounce.
  - **No hook** for game conventions such as the lift.
  - **Allocates per frame:** the alpha sort's `Comparer.Create` closure (402-407).
- **Fix:** `GpuParticlePool(capacity, atlas, cols, rows, ramps)` with `Emit(in ParticleTemplate, pos, vel)`, `Hook` and
  `RenderOrder`. `ParticleTemplate` carries the `Emitter` fields plus
  `Orientation {Billboard, Ground, Upright, VelocityStretch}`.
- **Elsewhere:** four near-identical copies: this one, NovaRoma `Vfx/Particles.cs` (409, same `Emitter` API),
  DarkerBelow (304), Delvehold (354, on three).
- **Risk:** low if the engine adopts this shader maths verbatim; high if the effects are rebuilt on `ParticleSystem3D`.

**V2 — `SpriteBatch3D` (A, P1, M)**
- **Code:** `Vfx/Sprites.cs:10-142`. `Begin`, then `Put(frame, pos, size, rot, col, alpha, add, emi)` with ramp, flat,
  aspect and min-px options. One instanced draw of 20-float records, used from ≈300 call sites.
- **Engine today:**
  - `BillboardComponent` is one object per sprite and camera-facing only (`Core/Billboard.cs:9`).
  - `SpriteBatcher` is 2D.
  - Going through `InstancedMeshComponent` would pay a matrix inverse per sprite per frame.
- **Elsewhere:** Delvehold `Vfx/Shapes.cs`, NovaRoma `Vfx/Rings.cs`, `Telegraph.cs`.

**V3 — Ribbons, trails, lightning (A, P1, M)**
- **Code:**
  - `Vfx/Ribbons.cs:10-215`: CPU miter extrusion after the lift projection (122-149); minimum pixel width with alpha
    compensation (154-161); streamed vertices + 32-bit indices in one draw.
  - Seven trail-history copies (`Array.Copy` shift buffers): `Projectiles.cs:23-24,88`; `FxSpells.cs:196,210-216,472`;
    `FxSpells2.cs:575,607,653`; `FxAbilities.cs:602,633`; `FxMisc.cs:341,352`.
  - Lightning: `Kit.cs:205-254` (double LCG kept for parity).
  - World-space trails: `Beasts/Sludge.cs:139-180`, `Beasts/Wisps.cs:99-138`.
- **Engine today:** the engine itself says "Trails want a ribbon primitive" (`ParticleSystem3D.cs:65-67`). Three `Line`
  is 1 px wide.
- **Fix:** `RibbonBatch(material, maxVerts) { Facing, Project }` with `Start`/`Point`; a `TrailHistory` ring;
  `Lightning.Build`.
- **Elsewhere:** NovaRoma `Vfx/Trails.cs`, `Bolts.cs`, `Beams.cs`; DarkerBelow `Vfx/Trails.cs`, `Bolts.cs`.

**V4 — Effect runtime (A, P2, M)**
- **Code:**
  - `Vfx/Kit.cs:12-73`: `Fx`, `Recipe` (Dur, Loop, FadeOut, Follow, Init, Tick, End).
  - `Vfx/Vfx.cs:104-224`: Play/Finish/Handle; an update loop with follow and velocity smoothing,
    `smooth(0,Dur,T)·fout` fades, per-recipe exception isolation, compaction.
- **Why not Tweens:** Tweens run on the global clock. VFX need their own clock (hold or freeze, game speed).
- **Elsewhere:** Delvehold `Vfx/Sys.cs`/`Index.cs`, NovaRoma `Vfx/Effects.cs:746`, DarkerBelow `Vfx/Effects.cs` +
  `VfxSystem.cs`.

**V5 — LightPool2D helpers (C, P2, S)**
- **Code:**
  - `Vfx/LightFx.cs:11-84`: handle free list, a 220 cap with steal-oldest, timed flashes with an attack/decay/grow
    envelope, `Acquire`/`Release`.
  - `Vfx/Fire.cs:205-238`: burning tiles clustered into 3×3 buckets, capped at 110.
  - Light anchors fed into the pool, five copies: `VillagerView.cs:581-594`, `CharViews.cs:86-96`,
    `BeastViews.cs:202-212`, `MonsterViews.cs:150-161`, `FiendViews.cs:232-241`.
- **Engine today:** `LightPool2D.Add` allocates a new handle every call (`Graphics/PostFx/Battlemap.cs:114`). There are
  no flashes, no caps and no node attachment.
- **Fix:** `Flash(...)`, `Capacity` + `StealOldestFlash`, pooled `Acquire`, `LightCluster2D`,
  `LightHandle2D.Follow(node, local)`.
- **Elsewhere:** Delvehold `Vfx/Flashes.cs`, `Gfx/Lights.cs` (which re-implements the pool in three).

**V6 — VFX meshes and debris (B, P2, S)**
- **`Vfx/Chunks.cs:18-127`:**
  - One pooled `SimObject` and one material per live chunk, up to 8 × 384 draws.
  - The stated reason, "the engine has no per-instance attributes" (:9-11), is now stale.
  - Fix: one `InstancedMeshComponent` per kind, with `SetColorAt` + `SetInstanceAttribute("aEm", 4)`.
- **`Vfx/Meshes.cs:15-136`:**
  - A hand-written three Cylinder/Hemisphere (74-128) and hand-instanced funnel, dome and pillar meshes.
  - Fix: `Geometry.Cylinder`/`Sphere` (`BdvEngine/Geometry/Geometry.Generators.cs:213,377`, three-exact) +
    `InstancedMeshComponent`.
- **Elsewhere:** Delvehold `Vfx/Meshes.cs`.

**V7 — Precipitation field (A, P2, M)**
- **Code:** `Vfx/Weather.cs:22-84,127-157`: per-drop hashed ground points, re-rolled each fall cycle inside the view
  rect, computed entirely in the vertex shader.
- **Fix:** `AmbientParticleField { Count, Region, FallSpeed, Drift, Mode, Hook }`.
- **Elsewhere:** NovaRoma `Vfx/Weather.cs`, DarkerBelow `Vfx/AmbientMotes.cs`.

**V8 — Status overlays (C, P2, M)**
- **Code:** `Vfx/Status.cs`:
  - follow `Three.WorldPosition`, view-rect cull, light toggling: 651-689;
  - shells as duplicate mesh children with a push-out hook: 74-118.
- **Bug:** `AddShells` walks only `MeshComponent` (:99), so skinned beasts and fiends get no shell.
- **Fix:** `OverlayMaterials` on both component types, drawing the same mesh again, including the skinned variant.

**V9 — Decals (A, P2, M)**
- **Code:** faked with long-lived flat particles (`Vfx/Kit.cs:183-200`). They share the particle ring, so a big effect
  can overwrite them.
- **Fix:** `DecalBatch(cap, atlas)`.
- **Elsewhere:** NovaRoma (224 LOC), DarkerBelow (220) and Delvehold (317) each have their own `Vfx/Decals.cs`.

**V10 — Screen overlay and flash (C, P3, S)**
- **Code:** `Vfx/Weather.cs:86-125,159-184,227-245`, `Vfx/Vfx.cs:98,213-218`.
- **Engine today:** `PostFx.FlashAmount` (`PostFxSettings.cs:181-186`) mixes toward a colour (not additive) and has
  no decay. A `PostPass` gets no world position and runs after the night overlay.

**V11 — Camera shake (A, P3, S)**
- **Code:** `Game/NetherApp.cs:37,172,384`.
- **Elsewhere:** NovaRoma `Game/GameApp.cs:84`.

**V12 — Ballistics (A, P3, S)**
- **Code:** `Vfx/Projectiles.cs:52-106` (`4·arc·u(1−u)`, retarget, isolated `onHit`) and `FxSpells.cs:31-47,166-174`.
- **Elsewhere:** Delvehold, NovaRoma and DarkerBelow `Vfx/Projectiles.cs`.

### 2.5 Animation (N)

**N1 — Five live procedural pose runtimes (C, P1, L)**
- **The five copies:**
  - **Villagers:** `Characters/VillagerView.cs:482-579` + `Anim.cs:41-62`.
  - **Beasts:** `Beasts/BeastView.cs:13-291`, a 9-channel additive pose with Euler YXZ applied at 278-289.
  - **Fiends:** `Fiends/FiendView.cs:100-215` + `FiendAnim.cs:17-41,120-169`.
  - **Monsters:** `Monsters/MonsterView.cs:111-294` + `MonsterAnim.cs:61-124`.
  - **Overlord:** `Demonic/OverlordRig.cs:12-115` (idle base + additive one-shots, 0.25 s in / 0.3 s out, scalar channels).
- **Shared design:** a flat buffer of Euler, position and scale offsets per bone over identity rest rotations. Clips are
  functions evaluated every frame. Switches fade from a frozen snapshot of the previous output with a smoothstep weight.
- **What the engine's `Animator` / `AnimationClip.Procedural` / `ClipBuilder` lack:**
  1. **Live clips.** `Procedural`/`FromFunction` sample `f(t)` at a fixed fps when the clip is built
     (`Animation/ClipBuilder.cs:221-252,265`). The game's clips read per-instance state every frame:
     - gait phase advanced by speed/stride (`VillagerView.cs:512-522`, `BeastView.cs:240-243`, `FiendView.cs:175-176`,
       `MonsterView.cs:238-243`);
     - grip, carry, seat height, style, elder (`Anim.cs:131-164,709-795`);
     - seed and `Hits` (`FiendView.cs:112-113`);
     - smoothed `Mv`/`Air` (`FiendView.cs:173-182`).

     The only per-frame hook, `Animator.AddModifier` (`Animator.cs:234-242`), runs *after* the mix, so its writes skip
     fades, layers and masks.
  2. **Euler order.** The engine composes `Z·Y·X` about the parent axes (`Rig.cs:173-177`), which is three's "ZYX", in
     degrees. There is no order option on `ClipBuilder.Rot`, `PoseBuilder.Rotate` or `Pose.Rotate`. The game needs XYZ
     (villagers, fiends, monsters, overlord) and YXZ (beasts), in radians.
  3. **Blend space.** The engine slerps quaternions (`Animator.cs:420-425,483`; `Pose.Blend` `Rig.cs:336-346`). The game
     lerps Euler channels. Full turns vanish under slerp: villager `special` 0→2π (`Anim.cs:277-280`), `spin`
     (326-327), and `dance` (base y = t·1.4, 500).
  4. **Cross-fade.** The game fades from a frozen copy of the last output, taken after overlays, with a smoothstep
     weight (`VillagerView.cs:487-488,534-537`; `BeastView.cs:214-216,270-277`; `FiendView.cs:110-111,187-194`;
     `MonsterView.cs:116-118,282-286`). The fade length can depend on the previous clip (`BeastView.cs:216`: 0.6 s after
     burrow/sleep/dead). Engine fades are linear ramps between live actions (`AnimationAction.cs:500-505`).
  5. **Channel model.** The game sets *or* adds individual Euler components (`Anim.cs:116-121`, FiendMath R/T/S 145-168).
     It hides parts with scale −1 (`Wisps.cs:71`, `Dragon.cs:39`, `Arachnids.cs:115`). Its overlays replace
     sub-channels: `SeatOverlay` replaces legs + base x/z (`Anim.cs:789-795`), and `MonsterView.cs:250-255` zeroes arms
     for carrying. Engine masks are per joint, not per channel; engine additive layers are relative to the first frame;
     scale tracks are absolute.
  6. **Numerics.** The game keeps double clocks and maths with float32 pose storage, to match TS's Float32Array poses
     to ≈1e-6 (`FiendAnim.cs:9-10`, `MonsterAnim.cs:7-8`, `BeastView.cs:68-72,141,230`).
  7. **Scalar channels** (glow, fire, mouth: `OverlordClips.cs`, `MonsterView.SetOwnGlow`). The engine animates only
     TRS (AGENTS.md "Not supported").
- **Not blockers:** speed (17 µs per humanoid), one-shot chaining (`Then`, `ClampWhenFinished`) and missing joints are
  already handled by the engine. There is no IK in the TS original.
- **Fix:**
  - `EulerOrder`;
  - `EulerPose` (Set/Add per component, Pos, Scale, Scalars);
  - `IPoseSource.Evaluate(in PoseContext, EulerPose)`, called every frame with double clocks;
  - `ProceduralRig(bones, restLocal, order).Play(source, fade, FadeCurve.SmoothStep, fromFrozenOutput: true)` with an
    `Overlays` callback;
  - or, with less engine work, `Animator.Base.PlayLive(name, IPoseSource, fade, FadeCurve, BlendSpace.Euler)` so live
    sources join layers and masks;
  - plus per-channel `JointMask` and float property tracks.
- **Elsewhere:** NovaRoma `Characters/Anim/Animator.cs` (986), mirrored by DarkerBelow (930);
  NovaRoma/DarkerBelow `Creatures/CreatureBase.cs` (the same frozen-pose smoothstep fade).

**N2 — Keys, envelopes, springs (C, P2, S)**
- **Code:**
  - `Characters/Anim.cs:64-112`: sparse keys over a NEUTRAL pose made dense; smoothstep segments; a loop-seam segment
    from the last key back to the first.
  - `OverlordRig.cs:25-50`: `Kf`, `Env`.
  - `Overlord.cs:160-163`: a spring pendulum.
  - `VillagerView.cs:561-575`: a cape spring.
- **Engine today:** `Interpolation` offers Linear, Step, CubicSpline and Cubic (`AnimationClip.cs:19`). `MathX.Damp` is
  exponential, which is not TS's linear `x += (t−x)·min(1, dt·k)`.
- **Fix:** `Interpolation.SmoothStep`, `ClipBuilder.LoopSeam/Order(EulerOrder)/Radians()`, `MathX.Keys`,
  `MathX.Envelope`, `MathX.Spring`.

**N3 — Procedural locomotion and rig helpers (A, P2, M)**
- **Code:**
  - `Beasts/Quad.cs:70-134`: Tail, Leg, Breathe; walk, hop, scurry and lumber leg phases.
  - `Beasts/Arachnids.cs:83-96`: alternating tetrapod gait.
  - `FiendAnim.cs:206-292,487-512`: biped legs, hover, wings, tail, serpent.
  - `MonsterAnim.cs:136-267`: ChainWave, HoverBob, Locomote, Flap, Breathe.
  - `Anim.cs:131-179`.
  - Joint maps, chains and mirrored writers: `FiendTemplate.cs:93-107`, `FiendAnim.cs:45-82`, `MonsterAnim.cs:95-117`,
    `Anim.cs:45-49,119-120`.
- **Fix:** `ProcMotion.ChainWave/GaitPhase/LegCycle/Flap/Breathe/HoverBob`, `Rig.Chain(prefix)`, `PoseChannels.Mirror`.
- **Elsewhere:** NovaRoma `Creatures/{Quadruped,QClips,Legs,Spider,Flyer}.cs`, DarkerBelow `Creatures/{Legs,Spider,Hound,Bat}.cs`.

### 2.6 Offscreen rendering (P) — creature portraits only

**P1 — Portrait output and alpha workarounds (B, P1, M)**
- **Faked Neutral tonemap + sRGB in `Final` hooks,** compensating for the legacy Reinhard + 2.2 output:
  `Beasts/BeastPortrait.cs:19-49`, `Monsters/MonsterMats.cs:24-64`.
- **CPU decode + re-tonemap:** `Fiends/FiendPortrait.cs:59-66,130-153`; unlit rendered as PBR emissive in
  `FiendMats.cs:41-47,109-114`.
- **Alpha hacks for translucent parts:**
  - per-group opaque layer renders: `BeastPortrait.cs:63-84,141-178`;
  - two renders solving `a² + a0(1−a)`: `FiendPortrait.cs:47-56,77-91`;
  - a black/white double render: `MonsterPortrait.cs:55-104`.
- **Engine today:** `SnapshotOptions { Tonemap = TonemapMode.Neutral, ThreeAlpha = true, Premultiplied, Supersample }`
  (`Graphics/Snapshot.cs:26-50`), measured against a three portrait renderer at mean |Δ| 0.05. It landed at 23:07 on
  10-04, after these files (18:59–19:40).
- **Check:** the wisp additive groups (three used `blendFunc(SRC_ALPHA, ONE)` on alpha, `BeastPortrait.cs:141-143`).
- **Elsewhere:** NovaRoma `Characters/Portrait.cs:52-62,112-135`.

**P2 — Portrait studio (C, P2, S)**
- **Code (three copies):** a private scene, three-style hemisphere `I/π`, an extra rim light, camera framing on a bone
  or face, and an unbounded cache. In `BeastPortrait.cs:104-140`, `FiendPortrait.cs:13-46`, `MonsterPortrait.cs:16-54`.
- **Engine today:** `Snapshot.Icon` (`Graphics/Snapshot.cs:296`) has a fixed rig and auto-framing only.
- **Fix:** `Snapshot.Portrait(subject, camera, StudioLights, size, opts)`, `WorldEnvironment.SetHemisphereThree(sky, ground, I)`,
  and an LRU `SnapshotCache`.

**P3 — Live 3D stage in the UI (B + A, P2, M)**
- **Code:** `Ui/Menus/OverlordStage.cs`:
  - subtree bounds (84-104);
  - fit camera (119-139);
  - `Snapshot.Render` read back at 30 Hz and re-uploaded (175-189);
  - un-Reinhard + three ACES on the CPU from 8-bit data (187-236).
- **B:** `Snapshot.RenderTexture(..., SnapshotOptions { Tonemap = AcesFilmic }, reuse:)` is exact and needs no
  readback. Subtree bounds exist only in the editor (`Editor/Picking.cs:256`).
- **A:**
  - a GPU `SceneView` UI element;
  - `Camera.FitBounds`;
  - a core `SimObject.WorldBounds()`.
- **Also missing:** PMREM environment maps ("Not yet" in AGENTS.md). TS lit the overlord with an emissive-panel PMREM.

### 2.7 UI (U)

**Timeline.** The UI core dates from 10-04 (18:43–23:43). `BdvEngine.Dom` landed on 10-05 at 12:47 and is not yet
documented in AGENTS.md, which is itself a gap. PORT.md pointed agents at the Gui toolkit and at the NovaRoma/DarkerBelow shims.

**U1 — Own DOM/HTML/CSS/event layer (B, P1, L)**
- **Code:**
  - `Ui/Core/El.cs`: tree, attributes, classes, `SetHtml` cache, query, `Closest`, `On`/`Delegate`, a `tag.cls[attr]` matcher.
  - `UiRoot.cs:45-262`: layers, CSS rebuild on resize, pre-pass, bubbling, dblclick.
  - `Html.cs:13-330`: tokenizer, tree build, entities, `H()`. It turns ⚡ into an SVG because there is no colour emoji.
  - `Css.cs`: `var()`, `calc()`/vw/vh, `::before`/`::after` as child boxes, font shorthand.
  - `El.ApplyExtra` and the painters (`El.cs:561-846`): per-side and dashed borders, em letter-spacing, % transforms,
    brightness, text decoration, aspect-ratio, conic wedge, tiled backgrounds, `justify-self`, and six hand-coded
    `@keyframes` (676-706). The Gui CSS parser skips `@keyframes` (`Gui/Style/CssParser.cs:355`).
- **Engine today:** `BdvEngine.Dom` provides `createElement`, `innerHTML`, `querySelector`, `classList`,
  `addEventListener`, CSS with block/inline/flex/grid layout, `@keyframes`, `getComputedStyle`, form elements and
  `SvgRaster` (which can render the TS SVG icons now exported as PNG at ×3).
- **Migration:** follow `Delvehold/Ui/Dom.cs`. Close the U10 gaps first.
- **Risk:** layout moves toward Chrome, which is closer to TS, so re-baseline `--selftest play` and `uiprobe`. Keep the
  `IGameApi` read cadence.
- **Elsewhere:** NovaRoma `Ui/Core/{El 1059, Css 250, Dom 123}`; DarkerBelow `Ui/Core/{Dom 509, Dss 1185, Grad, Svg}`.

**U2 — Gui conformance bugs (C, P1, M)**
- **Code:** `El.cs` works around these engine behaviours:
  - pointer-events inheritance (365-370);
  - blockification of flex/grid items (403-409);
  - absolute insets from the padding box (410-417);
  - anonymous blocks for mixed content (418-423, 488-509);
  - % height against a definite parent (431-434);
  - scrollbar gutter (436);
  - margins on absolute boxes (464-471);
  - grid measurement using real column widths (511-559);
  - grid-cell `align-self`/`justify-self` (716-754).
- **More of the same:** `Theme.cs:606-616` (no flex `min-width:auto`; inline runs ignore horizontal padding) and
  `Html.cs:183-185` (inline runs drop trailing spaces).
- **Why it matters:** these are real bugs in `Gui/Box.cs` for every Gui user, even after U1.

**U3 — Culling and incremental layout (C, P1, M)**
- **Code:** `El.cs:767-777` culls scrolled-out children. `Hud/LogPanel.cs:16-19,68-79` builds the log lazily because
  "the engine lays out every box each frame" (≈0.6 ms).
- **Engine today:** `Gui/Box.cs:1573-1608` clips but still renders every child, and there is no layout dirtying.
- **Fix:** overflow culling, `LayoutDirty`, `VirtualList<T>`.

**U4 — Tooltips (C, P1, M)**
- **Code:** `Hud/Popups.cs:10-99`: delegated `[data-tip]` (HTML) / `[data-tipk]`, a 0.25 s live refresh, flip
  placement, programmatic show-at for map hover, one shared layer.
- **Engine today:** `Gui/Tooltips.cs:13-119` has no attribute delegation, no HTML, no refresh and no show-at. Dom has
  no tooltip at all.
- **Elsewhere:** all four games: NovaRoma `Ui/Slots.cs:22`, DarkerBelow `Ui/Inv/Tooltip.cs:22`, Delvehold `Ui/Tooltip.cs:12`.

**U5 — Form controls (B/C, P2, M)**
- **Code:** `Core/Widgets.cs:10-259`: `InputEl`, `SelectEl` with an outside-click popup, `RangeEl`; UA styles at
  `Theme.cs:11-29`.
- **Engine today:**
  - Dom has `FormElements.cs` + `SelectPopup.cs` + `UserAgent.cs` (B).
  - Gui `TextInput`, `Slider` and `Dropdown` are legacy, hard-coloured `Element`s with no DOM events (C).

**U6 — Context menu (A, P2, M)**
- **Code:** `Hud/Popups.cs:103-267`: entries with icon, hint, charges, disabled reason and submenus; outside-press
  close; clamping and flipping.
- **Fix:** `ContextMenu.Open(root, x, y, IReadOnlyList<MenuEntry>)`, plus a Dom-kit twin.

**U7 — Modals, toasts, floaters (C, P2, S)**
- **Code:** `Popups.cs:271-355` (modals); `Overlays.cs:144-192` (floaters with TS curves); `Overlays.cs:238-266` (toasts).
- **Engine today:** `Gui/Game/Overlays.cs:28` (`Modal`) and `Gui/Game/Feedback.cs:16,124` (`FloatingNumbers`,
  `ToastQueue`) hard-code fonts, colours and curves.
- **Fix:** class-themable versions with curve functions; keyed modals; buttons that keep the dialog open.

**U8 — World-anchored pools (A, P2, M)**
- **Code:** `Hud/Overlays.cs:9-140`: 72 pooled nameplates, 10 Hz data with interpolation and teleport snap,
  off-screen cull, zoom scale, transform-only updates.
- **Engine today:** only `Context.WorldToUi`.
- **Fix:** `WorldAnchorLayer<TKey>`.
- **Elsewhere:** Delvehold `Ui/World.cs` (de-overlap at :253).

**U9 — Minimap (A, P2, M)**
- **Generic widget:** `Hud/RightColumn.cs:76-174`: view-rect strokes, vignette, drag to jump, aspect fit. It
  re-uploads the whole image every 2 s and ignores the producer's dirty flag (a 2 s lag).
- **Image builder (D):** `World/View/Minimap.cs` builds the image at 1 px per tile, TS-exact, with incremental dirty
  rects. Canvas2D would not be pixel-exact here.
- **Fix:** `MinimapView.SetImage(img, dirtyRect)`, on top of an engine `RgbaImage` with a version and dirty-rect
  `ToTexture`. `Texture.Update(x, y, w, h)` already exists.
- **Elsewhere:** NovaRoma `Ui/Hud.cs:272-311`, `Ui/HudArt.cs:118`.

**U10 — Image registry and caches (C, P2, S)**
- **Code:**
  - `Ui/Core/UiAssets.cs:44-130`: alpha-bleed PNG load, icon cache, `img:` URL registry, `Upload(RgbaImage)`.
  - Portrait texture caches: `HudImpl.cs:184-216`, `TopBar.cs:260-268`, `MenusImpl.cs:288-293`.
- **Engine gaps:** `Dom/Paint/ImageRegistry.cs` cannot register a GPU `Texture` without a CPU copy, has no URL
  schemes, and resolves paths against the CWD. Gui has no URL registry.
- **Fix:** `Register(url, Texture)`, `AddScheme`, `BaseDir`, `TextureOptions.AlphaBleed`.

**U11 — Formatting and text (A + B, P2, S)**
- **Code:**
  - `Ui/Core/Dom.cs:13-86`: N, Pct, Esc, TitleCase, Cap, Roman, FmtInt, Signed, FmtMin, FmtH, FmtDate.
  - Link markup `[[c:id|label]]` and `**bold**` (113-137).
  - English helpers and the clock label: `BestiaryCtx.cs:340`, `LifeCtx.cs:270`, `Kernel/JsMath.cs:87-92`,
    `Kernel/Clock.cs:32-37`.
- **Parity (display only):** `FmtInt`/`Signed` rounding, `N(float)` formatting, and `Cmp` versus `localeCompare`.
- **Fix:** B for `JsNum` formatting. A for a `Fmt` kit and a `<link>` rich-text tag (Gui rich text has only `<c>`,
  `<b>` and `<font>`).
- **Elsewhere:** NovaRoma, DarkerBelow and Delvehold `Ui/*Dom.cs`.

**U12 — Small UI items (B, P3, S)**
- Key names and injection (`UiRoot.cs:29-32,179-201`) → Dom `KeyNames`/`SimulatedInput`.
- `Dev/UiDebug.cs` → `UiLayoutInspector`.
- `WorldPreview` raster, with its own mulberry32 (`MenusImpl.cs:558-657`) → Canvas2D.
- `Hsla` + embers (`MenusImpl.cs:63-96`) → the CSS parser's `hsl()`.

### 2.8 Audio (A)

**Timeline.** These engine features arrived after `Audio/*` was written (10-04, 19:12–19:21): `AudioPanLaw` (10-04
20:20), `AudioMasterBus` (20:28), `AudioFilter` (20:36), `AudioCompressor` (20:39) and `BdvEngine.WebAudio` (10-05
11:46). `NetherAudio.cs` was patched on 10-05 to use the compressor and the per-voice filters. The pan law, headroom
and rotated loop copies were never retired.

**A1 — Pan law and headroom (B, P1, S)**
- **Code:**
  - `Audio/AudioData.cs:303-353` (`NetherPanLaw`: measured OpenAL Soft tables);
  - `NetherAudio.cs:43-44,231-243` (a raw Silk.NET `AL.SetListenerProperty(ListenerFloat.Gain)` and a 0.5 `Headroom` on
    every voice);
  - `NetherLimiter.cs:106-111`.
- **Engine today:** `AudioManager.PanLaw = AudioPanLaw.WebAudio` (exact equal-power, gate 1e-7), `MaxSourceGain` and
  `ListenerGain` (`Audio/AudioManager.cs:228-292`).
- **Migration:** delete the tables, set the three properties, and re-run the `AudioViews.cs:286-340` level tables.

**A2 — Random loop phase (B, P1, S)**
- **Code:** three rotated PCM copies per loop take, 3× the memory (`NetherAudio.cs:45-46,262-271` + `AudioData.cs:290-300`).
  The comment "engine has no start offset" (`NetherAmbience.cs:128`) is stale.
- **Engine today:** `PlayOptions.RandomOffset`/`Offset`, which is continuous like TS.

**A3 — Voice manager (C, P1, M)**
- **What the game does** (`NetherAudio.cs:67-118,434-602`):
  - caps the mix at 40 voices;
  - per-id caps that steal the weakest same-id voice unless the new one is weaker;
  - a 35 ms flood guard (the second voice at 70 %, the third dropped);
  - a steal score of priority × volume × attenuation × remaining life;
  - a take never repeats twice in a row;
  - pitch and ±8 % volume jitter;
  - only the nearest N audible loops per id are real voices, managed at 4 Hz.
- **What the engine has:** `MaxVoices`, `StealPolicy` (Quietest/Oldest), `ConfigureClip(maxInstances, minInterval)` (a
  hard interval, no attenuated second hit) and `IsVirtual` by global cap only (`AudioManager.cs:20-57,467-483`,
  `AudioHandle.cs:84`).
- **Fix:** `SfxBank` with a pluggable score, flood settings, no-repeat takes and `Loop(maxReal, Nearest)`.
- **Elsewhere:** NovaRoma `Audio/AudioSystem.cs` (799), DarkerBelow (635), Delvehold `Audio/Index.cs` (963, on WebAudio,
  "adapted from Netherreign / Nova Roma / Darker Below").

**A4 — Music beds and ducking (C + A, P1, M)**
- **Music beds** (`Audio/NetherMusic.cs:18-193`):
  - mood beds with linear envelopes (1.6, 2.5 or 3.5 s fades);
  - an intro and a rotated loop started in the same frame, assumed sample-aligned, with a linear handover at
    `Intro + Overlap`;
  - a pending mood held until the device opens.
- **Ducking:** stingers duck music and ambience (`NetherAudio.cs:311-316,642-646`). The duck is multiplied into every
  handle's volume each frame (`NetherMusic.cs:180`, `NetherAmbience.cs:117,197`), and ambience one-shots take it only
  at start.
- **What the engine has:**
  - `PlayMusic(name, volume, fade)`, a single crossfade (`AudioManager.cs:1036-1055`);
  - `StartAt`/`StartTogether`/`ClipSeconds`, which exist but are unused;
  - scalar buses with no duck (`Muffle` is a low-pass);
  - `FadeTo`, a linear-rate glide with no exponential `setTargetAtTime`.
- **Fix:** `MusicBeds.Add(mood, loop, intro, handoverAt, overlap).Set(mood, fade)` (StartTogether-aligned),
  `AudioManager.Duck(channels, depth, seconds, attackTc, releaseTc)` at bus level, and `FadeTo(…, FadeCurve.Exponential)`.
- **Elsewhere:** NovaRoma `AudioSystem.cs:600-710`, DarkerBelow `AudioSystem.cs:594`, Delvehold `Audio/Music.cs` and `Index.cs:80,218`.

**A5 — Top-down spatial model (C, P2, M)**
- **Code:** `NetherAudio.cs:346-409`:
  - reach = view half-diagonal × size class;
  - zoom detail;
  - smoothstep attenuation;
  - pan from the x offset;
  - distance → low-pass cutoff and reverb send;
  - `setTargetAtTime`, approximated by `FadeTo(g, tc·1.5)`.
- **Engine today:** `Audio/AudioSpatial.cs` offers only Inverse, Linear or None falloff.
- **Fix:** `ISpatialModel { Gain, Pan, CutoffHz, Send }` with `Inverse3D` and `ViewRelative2D` built in, plus
  `AudioFalloff.Custom`.
- **Elsewhere:** Delvehold `Audio/Index.cs:14-19`.

**A6 — Parameter-driven ambience (C, P2, M)**
- **Code:** `NetherAmbience.cs:16-199`:
  - layer gain = f(biome, night, rain, wind, village, fire), with `setTargetAtTime` smoothing;
  - stereo-spread references at ±0.4 with gain/√n;
  - lazy start, and stop after 25 s of silence;
  - Poisson event streams whose rate follows the parameters (minimum gap 0.15 s).
- **What `AmbientBed` has** (`Audio/AmbientBed.cs`): drones with random wobble, and scatter with fixed min/max gaps. It
  has no target functions, no time-varying rate and no lazy start/stop.
- **Elsewhere:** NovaRoma `AudioSystem.cs:638`, Delvehold `Audio/Ambience.cs` (357).

**A7 — Limiter fallback (B + C, P2, M)**
- **B:** when the master bus is active, the TS limiter already runs as `AudioManager.Compressor`; the game then only
  toggles `Enabled` (`NetherLimiter.cs:26-33,139-145`).
- **C:** the remaining ≈110 lines re-derive Chrome's curve and ride the master volume from predicted 20 ms block peaks
  (`:43-151`). They exist because:
  - the master bus needs an OpenAL Soft loopback, so on Apple's OpenAL nothing compresses the live mix;
  - the bus cannot be enabled once clips are loaded (`AudioManager.cs:394-418`).
- **Waste on the happy path:** every WAV is still re-read for block peaks (`NetherAudio.cs:261-263`, `NetherMusic.cs:67-72`).
- **Fix:** `AudioCompressor.Mode = Auto | MasterBus | GainRiding`, with peaks computed at load inside the engine.

**A8 — Dull-copy low-pass fallback (C, P3, M)**
- **Code:** without exact biquads (Apple OpenAL), the game crossfades the take with a pre-low-passed copy
  (`NetherAudio.cs:47-56,373-400`, `AudioData.cs:271-288`). It detects support by sniffing the
  `Describe().Contains("filters exact biquad")` string (:54).
- **Fix:** a typed `AudioManager.FiltersExact` and a fallback inside `AudioFilter`.

**A9 — WAV, DSP and analysis helpers (C + A + B, P2, S)**
- **Code:**
  - two WAV readers: `AudioData.cs:165-209`, `NetherreignSoundHall.cs:617-660`;
  - an RBJ biquad, K-weighted loudness and block peaks: `AudioData.cs:211-269`, `NetherLimiter.cs:80-104`;
  - seam, RMS and correlation test helpers: `AudioViews.cs:522-604`;
  - the Sound Hall's offline mixers: `NetherreignSoundHall.cs:439-615`. They duplicate the ambience formulas.
- **Engine gaps:** `WavDecoder` and `Dsp.Design` are internal (`Audio/WavDecoder.cs:5`, `Synth/Dsp.cs:46`), and
  `AudioAnalysis` has no loudness or seam metrics.
- **Fix:** public `Wav.Info/ReadFloat/BlockPeaks`, `Biquad`, `AudioAnalysis.Loudness/LoopSeamRatio/Correlation`, and
  `Sound.Loop(seconds)`. The Hall renders map onto `OfflineAudioContext`, which is Chrome-exact.
- **The `BdvEngine.WebAudio` option.** WebAudio offers everything the TS `index.ts` graph used: GainNode duck and buses,
  DynamicsCompressor, Biquad, StereoPanner, Convolver for the real `field` reverb, and `setTargetAtTime`.
  - A line-by-line re-port, as Delvehold did, would remove A1, A4's duck, A7 and A8.
  - Its live output also needs OpenAL Soft's callback buffer; without it, it falls back to a silent null sink.
  - It has no voice manager, so A3 would remain.

### 2.9 Game shell and tooling (G)

**G1 — Dev views and boot (A + B, P1, S)**
- **Code:**
  - `Core/DevView.cs:7-176`: `Screen`; `DevArgs`, which duplicates `ProjectArgs` (`Project/Project.cs:160`) except
    for `Vec2`/`Vec3`; `[DevView]`; reflection discovery; `DevViewHost` with `--fixeddt`.
  - `Program.cs:9-52`: the `--views`, `--view`, `--size`, `--shot`, `--frames`, `--nostats` and `--editor` flags.
- **Engine today:** the editor already matches `[DevView]` by name (`Editor/DevViews/DevViewCatalog.cs:20`).
- **Fix:** `BdvEngine.Dev.DevView`, `Engine.RunCodeFirst(args, factory)`, and a `--mute` for captures.
- **Elsewhere:** NovaRoma and DarkerBelow `Core/DevView.cs` + `Program.cs`, Delvehold `Viewer/ViewerHost.cs`.

**G2 — `MapControls` (A, P1, M)**
- **Code:** `Game/MapCamera.cs:11-126`: WASD and edge pan, drag pan, zoom to the cursor (×1.15, eased at dt·14),
  bounds, follow, glide, and screen↔world.
- **Engine today:** only `OrbitControls` and `PointerLockControls`.
- **Fix:** `MapControls` feeding `Battlemap.FrameCamera`/`PixelArt.FrameCamera`, plus `Camera.Shake` (V11).
- **Elsewhere:** Delvehold `Kernel/Game.cs:484-545`.

**G3 — Profiler (A, P2, S)**
- **Code:** `Game/PerfProbe.cs`; six hand-timed sections in `NetherApp.cs:331-396`; `EventBus.Prof`; frame timers in
  `CharViews.cs:79-85` and `NatureViews.cs:11-30`.
- **Fix:** `Profiler.Scope(name)` (a struct, no allocations), shown in the overlay and the editor.

**G4 — Testing (A, P2, M)**
- **Code:**
  - about 20 files with their own `Check`/PASS/FAIL;
  - coroutine frame scripts (`GamePlayTest.cs:18-56`; NovaRoma `Game/SelfTests.cs`; Delvehold
    `Sim/Progression/ProgressionTests.cs`);
  - UI injection through `UiRoot.Injected`;
  - FNV state hashes (`IntegrationReplay.cs:20-23`, `TerrainSelfTest.cs:17-22`);
  - `PixDiff` (`:228-234`) and `VilJson.Diff` (`VilSelfTest.cs:171-189`).
- **Engine today:** `tools/GateKit` lives outside the runtime, and only Dom has `SimulatedInput`.
- **Fix:** `BdvEngine.Testing`: `[SelfTest]` + `--selftest`, `Check`, `Coroutines.Start`/`Wait.Frames`,
  `InputManager.Inject`, `StateHash`, `ImageDiff`.

**G5 — Small maths (C, P2, S)**
- **Code (≈15 sites):**
  - `BeastView.cs:93-120` (Sat, Smooth, Ramp, Env, Strike, Wander);
  - `FiendAnim.cs:127-139` (the same in double);
  - `MonsterAnim.cs:119-124`, `Anim.cs:81-82,121`, `Geo.cs:226-232`, `MonsterView.cs:296`, `NatureLayer.cs:364`,
    `Scatter.cs:216`, `Clock.cs:85`, `Rng.cs:128-137`;
  - `VfxShared.cs:33-80` and `Kit.cs:80-93`;
  - the trapezoid envelope `smooth(a,b,t)·(1−smooth(c,d,t))`, written 23 times across `Fx*.cs`.
- **Engine today:** `MathX` is float-only.
- **Fix:** double overloads, `Envelope`, `Ramp`, `Strike`, `AttackRelease`, `Noise.Wander`, and RNG
  `Range`/`Sign`/`InDisc`/`StochasticCount`.
- **Elsewhere:** NovaRoma `Creatures/CreatureBase.cs:19-34`, DarkerBelow `Creatures/CreatureBase.cs:16-24`.

**G6 — Battlemap conveniences (C, P3, S)**
- **Code:** `Look.FrameCamera` (`Core/DevView.cs:229-251`) fits the shadow box to the view, turns shadows off below
  zoom 14 and fades the ink with `smoothstep(zoom, 10, 24)`. `WorldToScreen`, `ScreenToWorld` and `ViewRect`
  (253-276) convert to window pixels.
- **Stays in the game (D):** the rig constants.

**G7 — Caches and render stats (A + B, P3, S)**
- **Code:**
  - a ref-counted shape cache with idle eviction (`VillagerView.cs:21-99`);
  - unbounded creature-portrait caches;
  - an item cache (`Items.cs:409-422`);
  - draw and triangle estimates that copy the n ≥ 4 instancing rule (`VillagerView.cs:228-254`, `DemonView.cs:211-233`);
  - `LandmarkViews.cs:88-91`, which reads the private `Mesh._indexCount` by reflection.
- **Already in the engine (B):** a public `Mesh.IndexCount`.
- **Fix:** `RefCache<K,T>`, `RenderStats.Estimate(subtree)`.

### 2.10 Bucket D (game-specific, aggregate ≈68k lines)

- **Simulation (≈30k):** `Sim/**` (25.4k: life, social, powers and bestiary rules); the kernel's entities, world,
  combat, fire, spawn, player, gen, api and session; the rule content of brain, tasks and statuses; `GameClock`'s
  day/night curve; reference replays and self-test content.
- **Data and contracts (≈1.5k).**
- **Models (≈12k):**
  - Villager anatomy, outfits, hats and items, plus clip tables (`Anim.cs:188-795`).
  - Per-species beast, fiend and monster clips and kinds.
  - Demonic palette, structure animations and overlord clip tables; landmark closures.
  - Blueprint layouts (`VilBlueprints.cs:446-1097`), the planner's scoring, wall and door rules.
  - `RandomAppearance` and `BeastVariantFor` are ⚠sim.
- **World gen (≈1.2k) and terrain look:** stage logic, tables, splat parameters, flag packing, minimap colours.
- **VFX (≈4.3k):** 90 recipes, kit palettes, status definitions, shader art, weather logic, and the "lift" and
  night-boost conventions.
- **UI and audio content:** `Theme.Main`, panels and screens, `MockGameApi`, TS audio tables and recipes, Sound Hall
  descriptions.
- **Per-object tick lambdas** (`DemonDecor.cs:10-28`, `LandmarkProps.cs:10-39`): these could be `NodeScript`s (B), but
  they are harmless.
- **Dev views and self-tests:** about 6k lines.
- **`EditorExt/NetherreignEditor.cs`:** uses `IEditorExtension` correctly.

## 3. Cross-game duplicates

| Capability | Netherreign | NovaRoma | DarkerBelow | Delvehold |
|---|---|---|---|---|
| TS RNG / hash / noise | `Core/Rng.cs`, `World/Gen/GenNoise.cs` | `Core/Rng.cs` (identical) | `Core/Rng.cs` (identical) | `Core/Rng.cs` (`RngLib`) |
| three transform maths, sRGB hex | `Core/Three.cs`, `Core/Hex.cs` | identical | identical | uses `BdvEngine.Three` |
| GLB library + MatDesc + clone + `MaterialInstance` | `Core/Assets.cs` | `Core/Assets.cs` (4 lines differ) | `Core/Assets.cs` (9 lines differ) | — |
| Skeleton instantiation | 4 module copies | `Creatures/CrAsset.cs`, `Bosses/BossBase.cs`, `Characters/Rig.cs` | `Characters/Humanoid.cs`, `Armor.cs`, `Fp/FpBody.cs` | — |
| Global node ids, `RgbaImage` | `Contracts/*` | `Contracts/*` | `Contracts/Interfaces.cs` | — |
| Dev views / CLI / boot | `Core/DevView.cs`, `Program.cs` | same | same | `Viewer/ViewerHost.cs` |
| V8 sort, JS maths, JS maps/bags | `Core/JsSort.cs`, `Kernel/JsMath.cs`, `JsMap.cs`, `DataBag.cs`, `World/Gen/JsMath.cs`, `Village/VilJs.cs` | `World/Gen/Grid.cs` (`Js`), `Characters/Anim/Tq.cs` | `Game/Js.cs` | `Kernel/Js.cs`, `Data/JsData.cs` (`PORT.md:118` → `JsSort`) |
| Grid A* / heaps / floods | `Kernel/Path.cs`, `World/Gen/Grid.cs`, `Village/VilPlanner.cs` | `Game/Nav.cs`, `World/Gen/Roads.cs`, `Fields.cs` | `Dungeon/Nav.cs`, `Dungeons.cs` | `Kernel/Path.cs`, `Sim/Colony/Rooms.cs` |
| Map camera, shake | `Game/MapCamera.cs`, `NetherApp.cs` | `Game/GameApp.cs` (shake) | — | `Kernel/Game.cs:484-545` |
| Procedural pose animators | 5 copies | `Characters/Anim/Animator.cs`, `Creatures/CreatureBase.cs` | `Characters/Anim/Animator.cs`, `Creatures/CreatureBase.cs` | — |
| Per-instance tint / flash / opacity | 4 tint hooks | `Characters/CharMats.cs`, `Creatures/CreatureBase.cs` | `Creatures/CreatureShader.cs`, `Characters/CharMats.cs` | — |
| Portrait legacy decode + Neutral | creature portraits | `Characters/Portrait.cs` | — | — |
| Merged skinned body builder, palette slots | `Characters/Geo.cs`, `Atlas.cs` | `Characters/BodyParts.cs` | — | `Models/Characters/Geo.cs`, `Palette.cs` |
| Procedural gaits | Quad, Arachnids, FiendAnim, MonsterAnim | `Creatures/{Quadruped,QClips,Legs,Spider,Flyer}.cs` | `Creatures/{Legs,Spider,Hound,Bat}.cs` | — |
| GPU particles + raw-GL VFX plumbing | `Vfx/Particles.cs`, `Vfx/VfxGl.cs` | `Vfx/Particles.cs`, `Vfx/VfxGl.cs` | `Vfx/Particles.cs`, `Vfx/VfxGl.cs` | `Vfx/Particles.cs` (on three) |
| Ribbons / trails / bolts / beams | `Ribbons.cs`, `Kit.cs` | `Trails.cs`, `Bolts.cs`, `Beams.cs` | `Trails.cs`, `Bolts.cs` | — |
| Effect runtime, decals, projectiles, flames, weather | `Kit.cs`/`Vfx.cs`, `Projectiles.cs`, `Fire.cs`, `Weather.cs` | `Effects.cs`, `Decals.cs`, `Projectiles.cs`, `Fire.cs`, `Weather.cs` | `Effects.cs`/`VfxSystem.cs`, `Decals.cs`, `Projectiles.cs`, `Fire.cs`, `AmbientMotes.cs` | `Sys.cs`/`Index.cs`, `Decals.cs`, `Projectiles.cs`, `Fire.cs` |
| Light-pool flashes | `Vfx/LightFx.cs` | — | — | `Vfx/Flashes.cs`, `Gfx/Lights.cs` |
| Static batching, chunk culling, splat terrain | `VilFurniture.cs`, `NatureLayer.cs`, `World/View/*` | `World/Render/ScatterRenderer.cs`, `Terrain.cs` | `Dungeon/Batch.cs` | `Terrain/Chunk.cs` |
| three-style CPU geometry | `VilStructureView.cs`, `RockBuilder.cs`, `ThreeGeo.cs` | `Structures/Kit/TGeo.cs`, `KMath.cs` | `Dungeon/Batch.cs` (`TGeo`) | uses `BdvEngine.Three` |
| Non-casting copies, attribute packing | Village, Demonic, Landmarks, Nature | `Nature/NatureMats.cs` | — | — |
| DOM-on-Box + CSS preprocessor | `Ui/Core/*` (≈2.4k) | `Ui/Core/{El,Css,Dom}.cs` | `Ui/Core/{Dom,Dss,Grad,Svg}.cs` | uses `BdvEngine.Dom` |
| Tooltip, toasts, modals, formatting, minimap, world overlays | `Ui/Hud/*`, `Ui/Core/Dom.cs` | `Ui/Slots.cs`, `Ui/Overlays.cs`, `Ui/Core/Dom.cs`, `Ui/Hud.cs` | `Ui/Inv/Tooltip.cs`, `Ui/Core/Ctx.cs`, `Ui/Core/Dom.cs` | `Ui/Tooltip.cs`, `Ui/Windows/Dialog.cs`, `Ui/Dom.cs`, `Ui/World.cs` |
| Game audio runtime (voices, loops, beds, ambience, duck) | `Audio/*` (≈1.3k) | `Audio/AudioSystem.cs` (799) | `Audio/AudioSystem.cs` (635) | `Audio/Index.cs` (963, WebAudio) |
| Audio dev boards / Sound Hall sources | `Audio/AudioViews.cs`, `EditorExt/NetherreignSoundHall.cs` | `Audio/AudioViews.cs` | `Audio/AudioViews.cs`, `EditorExt/DarkerBelowSoundHall.cs` | — |
| Settings / profile JSON | `Ui/Ui.cs` | `Game/SaveStore.cs` | `Game/Profile.cs` | `Kernel/Save.cs` |
| Coroutine self-tests | `Game/GamePlayTest.cs` | `Game/SelfTests.cs` | — | `Sim/Progression/ProgressionTests.cs` |

## 4. Former open items, resolved

- **"Custom GLSL `MeshShader`s with raw GL in Demonic / World / OverlordStage."**
  - Demonic has no `MeshShader` subclasses. The flame, orb shell, orb trail and overlord fire are `GlslMeshShader`
    instances (the class behind `Materials.Shader`), copied by hand because `Materials.Shader` caches by name (S7).
  - The flame stays custom because hook vertex code cannot read `u_view`/`u_normalMatrix` (R10).
  - The orb trail could be `ColorLinear` + additive (S8).
  - Demonic never needed `Material.CustomBlend`.
  - Raw GL exists only in `Vfx/VfxGl.cs` (R1) and the terrain (R8, all B now).
  - `OverlordStage` has no raw GL. Its cost is the CPU readback and tonemap (P3).
- **Particles and ribbons vs `ParticleSystem3D`.** V1–V3 list exactly what is missing. `Material.CustomBlend` and
  `InstancedMeshComponent` cover part of R1, V6 and R6. The 36-float, matrix-mandatory instanced lane and the missing
  custom-draw renderable are what remain.
- **Animation evaluators vs `Animator`.** See N1–N3: live context clips, three Euler orders, Euler-space blending,
  frozen-snapshot smoothstep fades, per-channel masks and scalar channels.
- **Portrait post-processing.** Villagers are excluded by request. Creature portraits are covered by P1, P2 and S12.
- **`NetherLimiter` and the schedulers vs `AudioCompressor` / `AmbientBed` / WebAudio.**
  - The limiter is only a fallback when there is no master bus (A7).
  - Music (A4) and ambience (A6) need an intro→loop handover, parameter-driven gains, rate-driven Poisson streams,
    bus ducking and exponential fades. Neither `PlayMusic` nor `AmbientBed` offers these.
  - `BdvEngine.WebAudio` could host a line-by-line port, as Delvehold did (A9), but the baked-WAV design predates it.
- **Minimap.** The widget is U9; the image builder is D.
- **Nature instancing.** R2 (plus S5, S8).
- **World-gen grids and noise.** K6, K11 and K1.

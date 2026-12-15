# Darker Below: game code that belongs in the engine (audit, 2026-10-05)

Scope: `src/Examples/DarkerBelow/` (51.0k lines in 151 `.cs` files, 1.9k of them the generated CSS
`Ui/Styles/Css.Generated.cs`) against `src/BdvEngine/` (~151k lines), `AGENTS.md` and `docs/*.md` as of 2026-10-05.
Read-only audit: nothing was built and no source file was changed. Every folder was read in full. Where this audit says
the engine has something, the engine source was opened to confirm it. Where it says the engine lacks something, the
engine was grepped for it.

Paths: game paths are relative to `src/Examples/DarkerBelow/`. Engine paths are prefixed `engine:` and are relative to
`src/BdvEngine/`.

Buckets:
- **A**: the engine has no equivalent.
- **B**: the engine has it now (a migration item).
- **C**: the engine has it, but it is not enough.
- **D**: game-specific.

Priority:
- **P1**: clearly generic, large, and needed by future games.
- **P2**: useful.
- **P3**: nice to have.

Effort: **S/M/L**.

## 0. Headline

- **70 findings: 36 A, 8 B, 26 C.**
  - About 20k of the 51k lines are generic engine-level code: A ≈ 8.7k, B ≈ 4.0k, C ≈ 7.3k.
  - The rest is D: game rules, content tables, tuned looks, contracts, the generated CSS and TS-parity tests.
- **Why there is so much:** PORT.md rule 1 told every port agent "never edit the engine… work around it inside your
  folder". Each module therefore grew a private copy of whatever was missing. Many of those copies were then forked
  into NovaRoma and Netherreign ("adapted from the Darker Below C# port").
- **Darker Below does not use several engine subsystems that now exist:**
  - **Engine animation stack:** 0 uses of `Animator`, `ClipBuilder`, `JointMask`, `IK.TwoBone` or `AddFootPlanting`. This is true in all four ports.
  - **`SurfaceHook`:** 0 uses in the whole game. `Creatures/CreatureShader.cs` is a 554-line copy of the engine surface shader.
  - **`BdvEngine.Dom`:** the UI runs on a private 2k-line DOM/CSS layer over `Gui.Box`. Delvehold already uses the engine DOM.
  - **`Materials.Shader`:** every VFX system uses a private `MeshShader` subclass with raw Silk.NET GL draws.
- **The largest true gaps, as opposed to migrations:**
  - a GPU particle pool, ribbons/trails, decals and dynamic meshes;
  - per-instance material effects, material clone/swap and runtime model cloning with skin rebinding;
  - procedural locomotion (biped and multi-leg), point IK and secondary motion;
  - a light pool that fades on reassignment and supports flicker and flashes;
  - grid pathfinding, grid collision and grid algorithms, plus static batching;
  - a data-driven sound-event bank;
  - a dev-view and gate harness;
  - FPS HUD widgets.
- **Bugs found on the way:**
  - (1) **Linear colours are quantised to 8 bits.** This happens in `Core/Assets.cs:121` (`Materials.New(name, Color.FromFloats(...))` for three's linear `material.color`) and in `Hex.LinearColor`. Dark albedos lose up to ~25%. Fix with `Material.ColorLinear` (engine: `Graphics/Material.cs:87`). The NovaRoma and Netherreign `Assets.cs` share the same code.
  - (2) **`Js.Round` is not V8-exact.** `Game/Js.cs:15` uses `Floor(x + .5)`, which is wrong for −0.5 and for 0.49999999999999994. `Netherreign/Kernel/JsMath.cs:12` has the same bug. `NovaRoma/Structures/Kit/Shapes.cs:285` computes `Hypot` as a plain sqrt.
  - (3) **`Raid.Delay` timers run on wall time** (`Game/Raid.cs:182`, which uses `Tweens.Delay`), while gameplay uses the clamped dt. They drift on slow frames.
  - (4) **Reflection on a private engine field.** `Creatures/CreatureParts.cs:197` reads `Mesh._vbo` by reflection for dynamic uploads. It breaks silently if the engine field is renamed.
  - (5) **Creature shadows are forced off** (`CreatureShader.cs:94`, `CreatureBase.cs:221`), because the copied shader has no shadow variant.
  - (6) **Engine bug:** `BdvEngine.Dom` parses `background-clip: text` (engine: `Dom/Css/StyleCompute.cs:905`), but the painter never clips to text (engine: `Dom/Paint/Painter.cs:485-515`).

## 1. Summary table

| # | Finding | Bkt | Files / LOC | Proposed engine API or migration | Pri | Eff |
|---|---|---|---|---|---|---|
| **Foundations** |||||||
| 1 | Bit-exact TS RNG (mulberry32), hash, value noise and fbm, `Rand` helpers | A | `Core/Rng.cs` 181 (identical in NovaRoma and Netherreign; Delvehold variant) | `BdvEngine.Js`: `delegate double Rng()`, `Rngs.Mulberry32/HashString/Hash2/Hash3/ValueNoise2/3/Fbm2/3/Uid`, `Rand.Range/Int/Pick/Chance/Shuffle/Weighted` | P1 | S |
| 2 | three.js rotation maths on System.Numerics/`Transform` (6 Euler orders, three multiply order, `LookAt +Z`, `FromBasis`, slerp, `FromUnitVectors`, fresh world matrix) | C | `Core/Three.cs` 122 + `Characters/Anim/Tq.cs` 112 + `Game/Js.cs:52-73` + `Ik.EulerQ` ≈ 260 (Three.cs identical ×3 games, Tq.cs identical in NovaRoma) | float `BdvEngine.ThreeMath` + `EulerOrder`; `Transform.SetEuler(x,y,z,order)`; `SimObject.ComputeWorldMatrix()/GlobalPosition` | P1 | S |
| 3 | sRGB hex → linear colour helpers; 8-bit linear colour entry points | C | `Core/Hex.cs` 40 (identical ×3) + `Dungeon/Core.cs` `ThreeColor` | `Colors.SrgbHexToLinear(uint)`, `Color.FromHex`, `Vector3` overloads for `Materials.New`/`AddPointLight`; fix the quantisation bug | P1 | S |
| 4 | JS number semantics and small maths (`Round`, `toFixed`, `Hypot`, `Damp`, `AngleDiff`, `StatusMap`) | B | `Game/Js.cs` ≈35, `Core/Rng.cs:128-137`, `Dungeon/Core.cs` `JsMath` ≈30 | `engine: Three/Core/JsMath.cs` (`round` :31, `hypot` :57), `JsRuntime.cs:181` `toFixed`, `:288` `JsMap`, `Utils/MathX.cs`; PascalCase aliases | P2 | S |
| 5 | CPU BufferGeometry clone (`TGeo`) + double `V3/Box3d/Mat4d` | B (+C) | `Dungeon/Batch.cs:9-157` ≈150, `Dungeon/Core.cs:36-168` ≈130 (NovaRoma `Structures/Kit/TGeo.cs` 235, `KMath.cs`) | Migrate to `engine: Three/Core/BufferGeometry.cs`, `Three/Math/Matrix4/Box3/Color`; C: add value-type `Vec3d/Mat4d` for hot loops | P2 | S–M |
| 6 | Global SimObject id allocator | C | `Contracts/Interfaces.cs:10-15` (identical ×3) | Public `SimObject.AllocateId()`, `new SimObject(name)`, default `nextId` in `GlbLoader`/clone | P2 | S |
| **Assets, materials, rendering** |||||||
| 7 | Exported-model library (GLB template cache, shared-mesh clone with skin rebinding, MatDesc→Material, texture cache) + skinned template rebinding and armour fit | A (+C) | `Core/Assets.cs` 276 (near-identical ×3), `Characters/Humanoid.cs:183-299` ≈115, `Characters/Armor.cs:35-90` ≈56, `Fp/FpBody.cs:86-107` ≈ 470 | `ModelLibrary.Template/Instantiate`, `SimObject.Clone(CloneOptions{ShareMeshes, RebindSkins, MaterialMap})`, `Skin.Rebind`, `BindSkinnedMeshes(…, BindOptions{UniformScale, ExtraJoints, Reparent})`, `ThreeExport.Material(MatDesc)` | P1 | M |
| 8 | Material clone + runtime material swap on components | A | `CharMats.cs:45-62, 194-219`, `CreatureBase.cs:216-229`, `CreatureParts.cs:156-170`, `Props/PropFx.cs:309-331` ≈ 120 | `Material.Clone(name?)` (all fields, hook, uniforms, `ColorLinear`); settable `MeshComponent/SkinnedMeshComponent.Material` with refcounts; `SimObject.ReplaceMaterials(map)` | P1 | S |
| 9 | Per-instance material effects (hit flash, opacity fade, highlight pulse, rim, tint, glow scale) | A | `Characters/CharMats.cs:104-340` 237 + `Creatures/CreatureBase.cs:163-422` 260 ≈ 500 | Per-renderer overrides on `MeshComponent`/`SkinnedMeshComponent` (MaterialPropertyBlock-style, instancing-aware) + `MaterialFx` component (`Flash/Opacity/Highlight/Rim/Tint`) | P1 | M |
| 10 | Private `MeshShader` subclasses copying engine GLSL instead of `Materials.Shader`/`SurfaceHook` | B (+C) | `Vfx/VfxGl.cs:17-97` ≈80, `Vfx/VfxShared.cs:119-231` 113, `Creatures/CreatureShader.cs` 554 + `CreatureParts.PackedSkin` 45, `Props/PropFx.cs:126-244` ≈ 870 | Migrate to `Materials.Shader` (engine: `Core/Materials.cs:58`) and `SurfaceHook` (engine: `Graphics/SurfaceHook.cs:53`). C: premultiplied blend preset + `finalColorPremul`, programs shared by source, `fbm3`/`atlasUv` chunks, `TimeWrap`, stock hooks (Dissolve/Rim/Fur/WorleyCracks/HitFlash) | P1 | M |
| 11 | Code-driven dynamic geometry: raw-GL `IVfxDraw`/`GlBuf`, degenerate "dummy" meshes, reflective `_vbo` uploads, dynamic tubes/membranes | A (+B) | `Vfx/VfxGl.cs:17-31, 87-108, 186-237`, own VAOs in `Particles/Decals/Trails/Bolts`, `Creatures/CreatureParts.cs:177-342`, `Bat.cs` membrane, `FpRig.cs:342-380` ≈ 550 | `DynamicMesh` (streaming VBO/IBO, partial ranges, no bounds recompute), attribute-only instancing with > 4 vec4s, `CustomDrawComponent`, overlay support for instanced/particles/billboards; B: `Mesh.UpdateVertexData/SetBounds/FrustumCulled` | P1 | M |
| 12 | Light pool: hundreds of anchors → N lights, fade on reassignment, view bias, flicker, TTL flashes, anchor merge and coverage | C | `Game/LightPool.cs` 191 (NovaRoma near-identical), `Dungeon/Views/DungeonViews.cs:56-90`, `Dungeons.cs:798-832`, `Dressing.cs:605-635, 755-772, 884-921`, VFX `OnLight` ≈ 380 | `LightComponent.Flicker/Ttl`, `World.FlashLight(...)`, `Lighting.FadeTime/ViewBias` in `SelectLights`, data-only `LightAnchors` + `Merge` | P1 | M |
| 13 | three.js look presets: HemisphereLight units, RoomEnvironment, linear `Fog(near, far)`, grade split-tone | A/C | `Game/GameEngine.cs` ≈70, `Core/DevView.cs:38-94`, `Characters/Views/ViewerKit.cs:15-77`, `Creatures/CreatureViews.cs:17-74`, `Game/Lobby.cs:265-279` ≈ 250 | `env.SetHemisphere(sky, ground, I)`, `EnvironmentPresets.ThreeRoomEnvironment(i)`, `Fog.Mode = Linear`, `PostFx.SplitTone`, `PostFx.GrainStage` | P2 | S–M |
| 14 | Static mesh batching: merge a node tree by material, face-masked oriented boxes, world UVs, material canonicalisation, parallel bake | A | `Dungeon/Batch.cs:159-348` 190, `Dungeon/Shapes.cs:54-96` ≈45, `Dungeons.cs:603-700, 739-796` ≈ 390 | `StaticBatcher.Bake(root, MeshBatchSet, canBake)`, `MeshBatch.V/Tri/Quad/Box(frame, ext, skipMask)/Append(geo, m, UvMode, colorFn)`, `MaterialKey.Canonical` | P1 | M |
| 15 | Zone/sector culling and update throttling | A | `Dungeon/Dungeons.cs:1080-1101`, `Game/Raid.cs:1135-1145` ≈ 30 | `ZoneCulling` (zone grid, rings + max distance → `Visible`/`UpdateWhenHidden=false`, named layers), `UpdateLod` helper | P2 | S |
| 16 | Item/model icon rendering (pose, roll search, vertex fit, ortho, Reinhard→ACES in C#) | B (+C) | `Props/ItemIcons.cs:189-368` ≈180 | B: `Snapshot.Render(..., SnapshotOptions{Tonemap=AcesFilmic, Exposure, Supersample})` (engine: `Graphics/Snapshot.cs:26-79`), `RgbaImage.Load`; C: `IconOptions{Orientation, RollCandidates, Fit=Vertices, Orthographic, Rig}` | P2 | S |
| 17 | Opaque materials that must ignore map alpha | C | `Characters/CharMats.cs:64-94` ≈30 | `Material.MapAlphaMode { Use, IgnoreWhenOpaque }` (check `ThreeAlpha` first) | P3 | S |
| **VFX** |||||||
| 18 | Pooled GPU-analytic particle engine (one shared pool, mixed additive/alpha in one draw, stretch, turbulence, bounce, atlas, delay) | C (≈A) | `Vfx/Particles.cs` 304, `Vfx/Effects.cs:40-92`, `Vfx/VfxShared.cs:46-78` ≈ 390 (×4 games) | `BdvEngine.Vfx.ParticlePool` + `ParticleTemplate` + `EmitShapes`; fog/HDR/premultiplied output; `ParticleSystem3D` as a feeder | P1 | L |
| 19 | Weapon swing trails (sampled two-edge ribbon, Catmull-Rom, age fade, overlay variant) | A | `Vfx/Trails.cs` 237 (NovaRoma 51 diff lines) | `TrailRenderer` (`AddSample(a,b)` or follow sockets, lifetime, subdivisions, `Overlay`) + `TrailPool` | P1 | M |
| 20 | Camera-facing polyline ribbons + lightning bolt generator | A | `Vfx/Bolts.cs` 238 (NovaRoma 14 diff lines), `Vfx/Projectiles.cs:77-118` ≈ 280 | `PolylineRenderer.AddStrip(pts, w0, w1, color)` (view-facing / axis-locked), `Lightning.GeneratePath/Branch`, `LightningBolt` | P1 | M |
| 21 | Pooled surface decals (instanced, atlas, fade, grow, recycle under pressure, scheduled) | A | `Vfx/Decals.cs` 220 (NovaRoma 54 diff lines) + scheduling ≈50 ≈ 270 | `DecalSystem.Add(pos, normal, DecalDef, size)`, one `InstancedMeshComponent` + hooked PBR material; later projected decals | P1 | M |
| 22 | Billboard and sprite variants (atlas frames, rotation, upright-lean, axis-aligned streaks, halos, quad clusters, glow sprites) | C | `Vfx/Projectiles.cs:15-181`, `Auras.cs:105-177`, `Fire.cs:30-58`, `PropFx.cs:26-124, 254-296`, `VfxShared.cs:105-117, 226-231`, `Fp/FpGlow.cs` 96 ≈ 380 | GLSL `billboardAxis/billboardUpright/atlasUv/rotate2d`; `SpriteAtlas`; `SpriteComponent3D` (frame, rotation, HDR, premult, fog, overlay); `Geometry.QuadCloud` | P2 | M |
| 23 | Procedural flame effect (noise-eroded tongues, palette, embers/smoke into the pool) | A | `Vfx/Fire.cs` 227 (×4 games, all different) | `Vfx.Flame` + `FireBatch` (instanced), overridable shader | P2 | M |
| 24 | Camera-wrapped ambient particle volume (motes, embers, spores, weather) | A | `Vfx/AmbientMotes.cs` 124 | `Vfx.AmbientVolume` (count, box, drift, wander, twinkle, streak mode, presets) | P2 | S |
| 25 | Pooled timed shader effects (expanding rings, telegraphs) | A | `Vfx/Rings.cs` ≈60 of 104 | `ShaderEffectPool(mesh, mat, cap).Spawn(xform, duration, init)` driving `u_progress/u_seed` | P2 | S |
| 26 | VFX facade: named recipes, scheduled sub-effects, pooled handles, distance/rate emitters | A | `Vfx/VfxSystem.cs:36-172`, `Effects.cs:13-33, 521-532`, `Projectiles.cs:349-363, 495-541`, `Auras.cs:287-294` ≈ 130 | `EffectLibrary.Register/Spawn`, `EffectContext.Schedule`, `ObjectPool<T>` + `PooledHandle<T>`, `EmitAccumulator`, `DistanceEmitter` | P2 | S–M |
| 27 | Lightweight debris rigid bodies (ground contacts, friction, sleep, held items dropped as boxes) | A | `Characters/Crumble.cs` 212, `Creatures/Skull.cs:201-262` ≈ 270 | `Physics.Debris.Add(obj, shape, v, ω, bounce, friction)`, ground from plane/`GroundHeight`/colliders, `Shatter` | P2 | M |
| **Animation** |||||||
| 28 | Procedural biped locomotion + layered humanoid animator (speed-matched gait, world-anchored idle feet, additives, snapshot crossfade, death settle) | A/C | `Characters/Anim/Animator.cs` 930 (NovaRoma 390 diff lines) + `Library.cs` GaitStyle + `Rig.cs` metrics ≈ 990 | `Animation.Procedural.BipedGait : IPoseModifier` (`GaitStyle`, `SetLocomotion`, `Footstep` event), `IdleLife`, `Animator.FreezeAndFade`, `GroundSettle`; runs on array poses too | P1 | L |
| 29 | Point/array two-bone IK (bone-axis frames, twist share, stretch, shoulder follow) | C | `Characters/Anim/Ik.cs` 82 (identical in NovaRoma), `Creatures/Legs.cs:62-89`, `Fp/FpBody.cs:115-182` ≈ 180 | `IK.SolveTwoBonePoints`, `IK.SolveTwoBoneFrames(..., BoneAxes)`, `TwoBoneOptions{TwistShare, MaxTwist, Stretch, ShoulderFollow}`, `MathX.Nlerp` | P1 | S |
| 30 | Multi-legged procedural gait kit (planted feet, phase patterns, predicted touchdown, root-motion sampler, segment orienting) | A | `Creatures/Legs.cs` 252 + `CreatureBase.cs:589-639` ≈ 300 (×3 copies) | `LegGait` + `GaitPatterns.Tetrapod/Tripod/Walk/Trot/Gallop`, `RootMotionSampler`, `Transform.SetBetween(a, b, side)`, `ProceduralLeg` | P1 | M |
| 31 | Action player over float channels (windup/active/recovery warp, blends) + envelope helpers | C | `Creatures/CreatureBase.cs:8-157` 150, `Animator.MapTime`, `FpMath.cs:79-107` ≈ 180 | `Animation.ChannelPlayer(n)` on `TimeWarp.FromKnots`; unified `Easing` with `RampS/Envelope/Strike` | P2 | S |
| 32 | Keyframe clip format gaps (Euler-order tracks, monotone cubic, scalar channels, effector keys, fixed-rate bake) | C | `Characters/Anim/Clip.cs` 359 (NovaRoma 104 diff lines) | `Interpolation.Monotone`, `TrackBuilder.Euler(…, EulerOrder, interpolateAngles)`, scalar curves, `ClipBuilder.Effector(...)`, `AnimationClip.Bake(rig, fps)` | P2 | M |
| 33 | Secondary-motion spring bones (capes, robes, cloak chains) | A | `Characters/Kinds.cs:6-81`, `Characters/Armor.cs:92-168` ≈ 150 | `Animation.SecondaryMotion : IPoseModifier` (`AddHang`, `AddChain`, `AddPusher`) | P2 | M |
| 34 | First-person kit: FPS movement controller, head bob, camera shake, footsteps, viewmodel sway/recoil springs, overlay↔world | A (+C) | `Game/Player.cs:240-335`, `Raid.cs:559-563, 1330-1349`, `Fp/FpMath.cs:37-77`, `Fp/FpRig.cs:822-858, 437-470, 1015-1030`, `Vfx/VfxShared.cs:38-44` ≈ 280 | `FirstPersonController` (PointerLockControls + CC + accel/crouch/bob/footstep event), `CameraShake`, `MathX.Spring/Spring3/SpringQ`, `ViewModelMotion`, `Camera.OverlayToWorld` | P2 | M |
| 35 | Camera orientation quaternion + view offset | C | `Game/GameEngine.cs:11-43`, `Game/Lobby.cs:236-252` ≈ 50 | `Camera.Rotation`/`SetEuler(…, YXZ)`/`Forward`; `Camera.ViewOffset` / lens shift | P2 | S |
| **Physics, combat, gameplay** |||||||
| 36 | Kinematic grid collision world (solid cells + floor/ceiling heights, AABB buckets, circle slide with step, footprint ground height, DDA ray) | C | `Dungeon/Collision.cs` 391 (NovaRoma `Game/Physics.cs` similar) | `PhysicsWorld.SlideCylinder(...)`, a grid/heightfield cell collider, `GroundHeightUnder(center, r)`, public `SpatialHash2D<T>` | P1 | M–L |
| 37 | Bone-attached hit capsules + ray/cone queries + debug draw | A (+C) | `Game/Combat.cs:17-85`, `Characters/Humanoid.cs:143-150, 415-430`, `CreatureBase.cs:556-578`, `CreatureViews.cs:253-286`, `Raid.cs:576-591` ≈ 200 | `BoneHitZones` component + `HitQuery.Raycast/NearestInCone`, `MathX.InCone`; `DebugDraw.Line/Capsule/Sphere/Box` | P2 | M |
| 38 | Projectile simulation (gravity, homing, swept hits, explosion with LOS falloff) | A | `Game/Projectiles.cs` ≈120 of 232 + VFX pool | `Gameplay.Projectiles.Spawn(ProjectileDesc)` + `OnHit`, `Ballistics.SolveLaunch`, `Explosion.Apply` | P2 | M |
| 39 | Interaction focus and hold-to-interact | A | `Game/Raid.cs:833-855, 908-940` ≈55 | `Interactable` component + `InteractionSystem.Update(eye, dir, los, input)` → focus + hold progress | P2 | S |
| 40 | Status effects and stat-modifier aggregation | A | `Game/Actor.cs:6-186` ≈70, `Game/Stats.cs:188-221` ≈30 | `Gameplay.EffectSet<TDef>`, `StatSheet` | P3 | M |
| 41 | Gameplay timing: owner-scoped timers on the game clock, staged loading, action phases, channels, cooldowns | A | `Game/Player.cs:7-18, 182-187, 342-344, 376-399, 568-604`, `Raid.cs:182`, `GameApp.cs:121, 249-276` ≈ 90 | `GameClock{TimeScale, MaxDt}` + `Timers.After(owner, …)`, `Coroutines`, `StagedLoader`, `ActionTimeline`, `Cooldowns<T>` | P3 | M |
| **AI and navigation** |||||||
| 42 | Grid pathfinding (inflated mask, ref-counted door blockers, deterministic heap A*, partial paths, string pulling, random/nearest walkable) | A (NavMesh is C) | `Dungeon/Nav.cs` 356 (×4 games) | `Navigation.GridNav` (`FromMask`, `SetBlocked`, `FindPath(GridPathOptions{Partial, Smooth, HeuristicWeight, MaxNodes})`, `LineClear`, `RandomWalkable`) | P1 | M |
| 43 | AI steering and path following on custom nav/collision | C | `Game/Monster.cs:379-438` ≈60, `Game/Rival.cs:166-211` ≈46 | `Steering.PathFollower(IPathProvider)`, `Steering.Separation`, `MathX.TurnTowards`; `NavAgent` with `IPathProvider`/`IMover` | P2 | M |
| 44 | AI perception (sight cone + LOS + visibility multipliers, noise events by hearing, group alert) | A | `Game/Monster.cs:156-207, 452-457`, `Rival.cs:213-255`, `Raid.cs:503-537` ≈ 130 | `AI.Perception`: `Sensor`, `PerceptionWorld.EmitNoise/Query`, group alert | P2 | M |
| **Procedural generation** |||||||
| 45 | `Grid2D` + grid algorithms (flood fill, components, distance transform, multi-source BFS, dilation, runs) | A | `Dungeon/CellGrid.cs:22-67`, `Arch.cs:616-640, 364-391`, `Dressing.cs:241-315, 811-849`, `Templates/Gen.cs:241-291`, `Dungeons.cs:883-911`, `Cave.cs:62-83` ≈ 230 | `BdvEngine.Grids`: `Grid2D<T>`, `GridDir`, `GridAlgo.FloodFill/ConnectedComponents/DistanceTransform/MultiSourceBfs/Dilate/KeepReachable/Runs` | P1 | M |
| 46 | Grid generators: recursive-backtracker maze, cellular-automata caves, carving and tunnels | A | `Dungeon/Templates/Gen.cs:10-239, 405-436` ≈ 210 | `Procgen.GridGen`: `Maze.Backtracker`, `CellularAutomata.Smooth`, `Carve.Ellipse/Tunnel`, `WidenSingleCellPassages` (take `Func<double>` rng) | P2 | M |
| 47 | Connectivity-preserving placement guard (place, re-check reachability for an agent footprint, revert) | A | `Templates/Gen.cs:293-400` 108 + `Dressing.cs:126-238` 113 ≈ 220 | `Procgen.ReachabilityGuard(w, h, walkable, footprint, seeds).TryCommit(apply, revert, accept)` | P2 | S–M |
| 48 | Template stamping with mirror, rotation and side remap; ASCII legends | C | `Dungeon/CellGrid.cs:69-111` 43 | `PrefabTransform{Rot, Mirror, Size}.MapCell/MapDir`, `Prefab.FromAscii(rows, legend)` (engine `PrefabSpawner` has no mirror) | P3 | S |
| 49 | Layout graph helpers (union-find, random spanning tree + loops, farthest-point spread) | A | `Dungeon/Layout.cs:46-103`, `Dungeons.cs:487-551, 834-839` ≈ 70 | `Procgen.Graphs.UnionFind`, `RandomSpanningTree`, `AddLoops`, `Spread.PickFarthest` | P3 | S |
| 50 | Architectural geometry primitives (arch profile, mitred profile sweep, face-masked box) | C | `Dungeon/Shapes.cs:15-96`, `Arch.cs:91-113, 484-606, 665-740` ≈110 of 250 | `Shape.Arch(span, spring, apex, kind)`, `Geometry.SweepProfile(profile, a, b, up, mitres)`, `Geometry.Box(min, max, Faces)` | P3 | M |
| 51 | Grid-to-mesh (masked heightfield surfaces, boundary wall strips, corner-occupancy AO) | A | `Dungeon/Cave.cs:16-254` ≈205, `Arch.cs:133-164` ≈ 240 | `Geometry.GridMesher`: `CornerField`, `HeightSurface(mask, h)`, `BoundaryWalls(isOpen, displace)`, `CornerAO` | P2 | M |
| **Audio** |||||||
| 52 | Data-driven sound-event bank + voice policy + loop virtualisation (+ per-game Sound Hall adapter) | C | `Audio/AudioSystem.cs` ≈520 of 635 + `EditorExt/DarkerBelowSoundHall.cs` 484 ≈ 1,000 (×4 games) | `SoundBank.LoadJson` / `AudioManager.Define(name, SoundEventDef)` with group caps, graduated flood guard, nearest-N real loops, layered loop takes, remaining-life steal term, perceptual bus curve, `--shot` mute; built-in `RecipeSoundHallSource`; public pan-law maths | P1 | M–L |
| 53 | Spatial mix extras: far-fade curve, distance-scaled reverb send, reverb crossfade | C | `Audio/AudioSystem.cs:63-92, 283-301, 456-500, 559-572` ≈ 80 | `AudioFalloff.InverseFade`, `Spatial.ReverbSendByDistance`, `SetReverb(preset, mix, fadeSeconds)`, `ReverbZone` | P2 | S |
| **Input, dev tooling, persistence** |||||||
| 54 | Input: DOM key codes, virtual/scripted input with sub-frame taps, headless pointer lock, lock-lost event | C | `Game/GameInput.cs` 177 (NovaRoma same design) | Input bindings accept DOM codes; public `KeyCodes.FromDom/ToDom`; public `InputManager.Inject` + `InjectMouseDelta/Wheel`; `SimulateCursorLock`; `CursorLockLost` | P1 | M |
| 55 | Dev-view framework, CLI host and viewer harness (look rigs, freeze-at, 3D labels, contact sheets) | C | `Core/DevView.cs` 112, `Program.cs` 47, `Game/DevViews.cs:42-56`, `Vfx/VfxViews.cs:15-155`, `Props/PropsViews.cs:10-116`, `Audio/AudioViews.cs:29-80` ≈ 300 (×4 games) | `BdvEngine.Dev.DevView` + `[DevView]` + `DevViews.RunOrGame(argv, game)`; `Freeze(at)`, `Label3D`, light-rig presets, `Snapshot.ContactSheet`; `Project.Args` always filled | P1 | S–M |
| 56 | Gate/self-test harness: checks with sections, near-equality, TS reference JSON/base64 dumps, coroutine scenarios on game time, input scripts, frame stats, UI driver | A | `Game/SelfTest.cs` ≈45, `Game/DevViews.cs:145-231` ≈70, `Dungeon/Views/DungeonSelfTest.cs:57-76, 279-285`, `DungeonViews.cs:180-240`, `Ui/Dev/FlowView.cs`, `Ui/Dev/SelfTest.cs:239-310` ≈ 300 (×4 games) | `Dev.Gate` (`Section/Check/Near/Eq/PrintAndExit`), `Scenario` (`Wait.Seconds/Until/Frames`), `InputScript`, `ReferenceJson.Compare`, `Dev.FrameStats`, `Gui.Testing.UiDriver` | P1 | M |
| 57 | Save/profile persistence (custom JSON options, test path override, tolerant load, versioning) | C | `Game/Profile.cs:19-67` ≈50 (×4 games) | `engine: Save/SaveManager.cs` gains `JsonOptions`, `RootOverride`, `TryLoad`, version/migrate hook | P2 | S |
| **UI** |||||||
| 58 | DOM/CSS layer on `Gui.Box` (El, CSS engine with var()/calc()/color-mix()/::before/::after, hand-coded @keyframes) | B | `Ui/Core/Dss.cs` 1185, `Ui/Core/Dom.cs:14-338, 409-509`, `Ui/Core/Ctx.cs:283-298`, `Ui/Styles/Theme.cs` ≈ 2,000 (Netherreign ≈2.0k, NovaRoma ≈1.4k) | Migrate to `BdvEngine.Dom` (17.4k lines; Delvehold uses it): load `Css.Generated.cs` verbatim, `h()` → `document.createElement`. C for `Gui`: its stylesheet still lacks these | P1 | L |
| 59 | CSS background rasteriser (multi-layer, many stops, repeating gradients) | B (C for Gui) | `Ui/Core/Grad.cs` 311 | Superseded by #58 (`engine: Dom/Css/Values.cs`). Gui `Paint` keeps ≤ 3 stops and 1 layer (engine: `Gui/Style/Paint.cs:6`) | P2 | S |
| 60 | SVG rasteriser for UI glyphs, emblems and art (paths, arcs, gradients, dashes, classes) | C | `Ui/Core/Svg.cs` 869 (+ `Art.cs` 238 and `Hud/Glyphs.cs` 209 data) | Make `engine: Dom/Paint/SvgRaster.cs` (internal, 344) public and complete: `Svg.Parse(markup).Rasterize(w, h, viewBox, currentColor)` → `RgbaImage/Texture`, `url(#grad)` fills, `<defs>`, class styles | P1 | M |
| 61 | Gradient-filled text (`background-clip: text`) | C | `Ui/Core/Widgets.cs` 100 | Implement the text clip in `engine: Dom/Paint/Painter.cs` (parsed but not painted); `TextStyle.Fill = Paint` for Gui | P3 | S |
| 62 | Small-caps text | B (C for Gui) | `Ui/Core/Dom.cs:340-408` ≈70 | Dom has `font-variant-caps` (engine: `Dom/Css/ComputedStyle.cs:117`); Gui `TextStyle.SmallCaps` missing | P3 | S |
| 63 | Engine game widgets cannot be reskinned, so the game re-implemented them (compass, kill feed, toasts, big message, boss/health bar with lag ghost, status row, damage numbers, channel bar, modals) | C | `Ui/Hud/Top.cs:9-357`, `Hud/Vitals.cs:10-241`, `Hud/Center.cs:128-195, 329-369`, `Ui/Core/Ctx.cs:126-282` ≈ 1,070 | Style and part hooks on `Gui/Game` widgets (CSS classes per part or draw delegates) for `CompassStrip/KillFeed/ToastQueue/BigMessage/ResourceBar/SkillSlot/FloatingNumbers/Modal` | P2 | M |
| 64 | Missing FPS/RPG HUD widgets: crosshair modes + charge ring, damage-direction arcs, hold-to-interact prompt, radial spell wheel, circle timer | A | `Ui/Hud/Center.cs:11-126, 197-328, 371-494`, `Hud/Top.cs:84-179` ≈ 400 | `Gui.Game.Crosshair`, `DamageIndicator(camera, source)`, `InteractPrompt(holdProgress)`, `RadialMenu`, `RingTimer` | P2 | M |
| 65 | Headless grid-inventory model + move planner (fit, stack, consume, auto-sort; plan = ok/reason/kind) | C | `Game/Inventory.cs` ≈140, `Ui/Inv/Moves.cs`, `Dnd.cs`, `Controller.cs` ≈500 generic of 1.1k ≈ 640 | `Gameplay.GridInventory<T>` + `IMoveRules → MovePlan`; `engine: Gui/Game/InventoryGrid.cs` binds to it instead of owning the items | P2 | M |
| 66 | UI sound delegation (click/hover by tag or `data-snd`, throttling) | A | `Ui/Core/Ctx.cs:59-123` ≈65 | `Root.Sounds { Click, Hover, Open, Close, Error, ThrottleMs }` + per-element override | P3 | S |
| 67 | Number and time formatting (thousands, %, mm:ss, countdown, roman, change keys) | A | `Ui/Core/Dom.cs:424-455`, `Ui/Hud/HudCommon.cs:8-56` ≈ 80 | `Text.Fmt` (allocation-free, change-key aware) | P3 | S |
| 68 | Rotated UI images (CPU-rotated icon textures) | C | `Ui/Hud/HudCommon.cs:91-143` ≈55 | `UiDraw.Image(..., rotation)` (engine: `Gui/Render/UiDraw.cs:270` has none; `Box` does) | P3 | S |
| 69 | Web-font substitution (Cinzel/Crimson → hard-coded macOS faces) | C | `Ui/Styles/Theme.cs:38-70` ≈35 | `Fonts` fallback table for CSS families + bundled open fonts or an atlas-export recipe | P3 | S |
| **Misc** |||||||
| 70 | Small duplicated helpers: primitive meshes, subtree bounds, easing, side data, random directions, image decode | B (+A) | `Vfx/VfxGl.cs:99-183`, `PropFx.cs:254-272`, `PropsViews.cs:63-88`, `ItemIcons.Bounds`, `Props.cs:10-34, 232-239`, `VfxShared.cs:50-102`, StbImageSharp calls ≈ 200 | `Geometry.Plane/Sphere/Cylinder(open)`, promote `Editor.Picking.SubtreeBounds` → `SimObject.ComputeWorldBounds()`, `MathX.Approach`, `SimObject.SetMeta`, `RgbaImage.Load`; A: `MathX.FromUnitVectors/OrthonormalBasis`, `SeededRng.OnSphere/InCone` | P3 | S |

## 2. Findings

### Foundations

**1. Bit-exact TS RNG, hash noise and `Rand` helpers (A, P1, S)**
- **Game code:** `Core/Rng.cs` (181 lines), all of it:
  - mulberry32 `Rngs.Make` :25-39, `HashString` :41, `Hash2/Hash3` :48-66;
  - `ValueNoise2/3` :72-94, `Fbm2/3` :97-117, `Uid` :120;
  - `Rand.Range/Int/Pick/Chance/Shuffle/Weighted` :141-181.
- **Why it matters:** it is bit-exact with TS `rng.ts` (checked by `Core/SmokeView.cs:18-24`). Dungeons, loot and dressing depend on it.
- **What the engine has:**
  - `engine: Utils/SeededRng.cs:4` is Park-Miller.
  - `Utils/Noise.cs:21` is permutation-table noise.
  - `Three/Math/MathUtils.cs:50` `seededRandom` is mulberry32 with one global seed.
  - None of these reproduces the TS sequences.
- **Proposal:** an engine JS-compat RNG module. Move the SmokeView reference vectors into an engine gate. The game file then becomes a `using`.
- **Duplicates:**
  - `NovaRoma/Core/Rng.cs` and `Netherreign/Core/Rng.cs`: identical (2 diff lines, namespace).
  - `Delvehold/Core/Rng.cs`: same algorithms, camelCase.

**2. three.js rotation maths on native types (C, P1, S)**
- **Game code:**
  - `Core/Three.cs` (122): `Euler` with all 6 orders :23-37, `Mul` :41, `ToEulerXYZ` :51, `LookAt` :65-82, `Transform.SetEuler/SetQuaternion/GetQuaternion` :85-95, `Compose` :98, mid-frame `WorldMatrix/WorldPosition/…` :102-118.
  - `Characters/Anim/Tq.cs` (112): three multiply order, `FromBasis` with three's branch order, three slerp, `FromUnitVectors`.
  - `Game/Js.cs:52-73`, `Ik.EulerQ` (XZY) and `CreatureBase` `Fx.RotE`.
- **What the engine has:**
  - Exact three maths exists only in the double, class-based `BdvEngine.Three` layer (`engine: Three/Math/Quaternion.cs`, `Euler.cs`).
  - The native `Transform.Rotation` is fixed X·Y·Z, which is three's ZYX (`engine: Utils/Transform.cs:46-54`, `Animation/Rig.cs:175`).
  - `SimObject.WorldMatrix` is baked once per frame (`World/SimObject.cs:84`), with no public "compute now".
- **Proposal:**
  - A float, allocation-free `ThreeMath` with an `EulerOrder` enum.
  - `Transform.SetEuler(x, y, z, order)` and `GetEuler(order)`.
  - `SimObject.ComputeWorldMatrix()` and `GlobalPosition`.
  - A gate against `Three/Math`.
- **Risk:** none if the formulas are lifted verbatim. PORT.md calls rotations "the #1 porting bug".
- **Duplicates:** `Core/Three.cs` is identical in NovaRoma and Netherreign; `Tq.cs` is identical in NovaRoma.

**3. sRGB/linear colour helpers and 8-bit linear colour entry points (C, P1, S)**
- **Game code:** `Core/Hex.cs` (40): `SrgbToLinear`, `Linear(uint)`, `LinearColor`, `Srgb`, `Parse`, `Css`. Also `Dungeon/Core.cs` `ThreeColor`.
- **What the engine has:**
  - `engine: Three/Math/Color.cs:63` (double, three layer).
  - `UiColor.Parse` (`Gui/Style/Paint.cs:127`) covers `Hex.Srgb(string)`; that part is B.
  - No native sRGB-hex→linear helper.
- **Bug:** `Core/Assets.cs:121` and `Hex.LinearColor` pack linear values into the byte `Color`, for materials and `AddPointLight`. Use `Material.ColorLinear` / `WithColor(Vector3)` (engine: `Graphics/Material.cs:87, :403`).
- **Proposal:** `Colors.SrgbHexToLinear`, `Color.FromHex`, and `Vector3` overloads for `Materials.New`, `AddPointLight` and `AddSpotLight`.
- **Duplicates:** identical in NovaRoma and Netherreign, and both inherit the bug through their `Assets.cs`.

**4. JS number semantics and small maths (B, P2, S)**
- **Game code:**
  - `Game/Js.cs`: `Round` :15-17, `Hypot/Lerp/Clamp/Damp/Now` :38-48, `Cap`, `Fixed` :76-86.
  - `Core/Rng.cs:128-137`.
  - `Dungeon/Core.cs` `JsMath.Round/Hypot/Sign/I32`.
  - `Game/Actor.cs:61-73` `StatusMap`.
- **Engine equivalents:**
  - `engine: Three/Core/JsMath.cs` (`round` :31, V8-exact; `hypot` :57/:71).
  - `Three/Core/JsRuntime.cs:181` `JsNum.toFixed`, `:288` `JsMap`.
  - `Utils/MathX.cs:20-55`.
- **Migration and risk:**
  - The game's `Round` is wrong at −0.5 and at 0.49999999999999994, so migrating fixes it.
  - `MathX.Damp` differs from three's `damp` in the last bits.
  - `Js.D(float)` (recovering JSON doubles from float fields) points to a contract choice: future ports should keep data as `double`.
- **Duplicates:**
  - `NovaRoma/Game/Js.cs`.
  - `Netherreign/Kernel/JsMath.cs`, `World/Gen/JsMath.cs`, `Village/VilJs.cs`.
  - `NovaRoma/World/Gen/Grid.cs:60-90`.

**5. CPU BufferGeometry clone and double vector/matrix types (B + C, P2, S–M)**
- **Game code:**
  - `Dungeon/Batch.cs:9-157` `TGeo`/`IBuf`: `From(Geometry)` flips v back; `Clone`, `ToNonIndexed`, `Translate`, `RotateY/Z`, `ApplyM`, `NormalMatrix`, `ComputeVertexNormals`, `Merge`.
  - `Dungeon/Core.cs:36-168`: `V3`, `Box3d`, `Mat4d.Compose`.
  - `Shapes.cs:214-225` `EulerXYZMatrix`.
  - `PropPlacer.cs:205-210` (three `Box3.applyMatrix4`).
- **Engine has:**
  - `engine: Three/Core/BufferGeometry.cs` (`applyMatrix4` :85, `rotateY/Z` :100-101, `computeVertexNormals` :258, `toNonIndexed` :303).
  - `Three/Addons/BufferGeometryUtils.cs:9`.
  - `Three/Math/Matrix4.cs:249` `compose`, `Matrix3.cs:73` `getNormalMatrix`, `Box3.cs:134`.
  - `Delvehold/Models/Dungeon/Shapes.cs:12` already builds on these.
- **C part:** `Three.Vector3` is a class. The hot nav, collision and placement loops need value types, so add `Vec3d`/`Mat4d` readonly structs with the same maths.
- **Risk:** the dungeon self-test checksums vertex emission order; re-run `dungeon_selftest`.
- **Duplicates:** `NovaRoma/Structures/Kit/TGeo.cs` (235), `KMath.cs`; `Netherreign/Characters/ThreeGeo.cs`.

**6. SimObject id allocation (C, P2, S)**
- **Game code:** `Contracts/Interfaces.cs:10-15` `Ids`: a global atomic counter from 10M, used by every `new SimObject(Ids.Next(), …)` and by `GlbLoader`.
- **What the engine has:**
  - `engine: Core/World.cs:32` `NextId` is per-world, non-atomic, and needs a World.
  - `NodeIds` is internal (`Project/PackedScene.cs:163-171`).
- **Proposal:** public `SimObject.AllocateId()`, `new SimObject(name)`, and a default `nextId` in `GlbLoader` and clone.
- **Duplicates:** identical in NovaRoma and Netherreign.

### Assets, materials, rendering

**7. Model library: template cache, runtime clone, skin rebinding, armour fit (A + C, P1, M)**
- **Game code:**
  - `Core/Assets.cs` (276):
    - `FindRoot` :31-46, `Json<T>` :51-63, texture cache :75-90;
    - `Material/MaterialInstance/Library` :93-117, `BuildMaterial` (MatDesc → PBR/unlit/blend/cutout/uv/emissive) :120-153;
    - `Template/Model` :167-179, `Clone` (shared meshes and materials, skins rebound to cloned joints) :186-221.
  - `Characters/Humanoid.cs:183-299`: rig clone, `BodySkin` rebuilt over new joints with template inverse binds, one skin shared across parts.
  - `Characters/Armor.cs:35-90`: binds by joint name with inverse binds × rig scale (hipsY/0.98) so one export fits every humanoid, and adds cloak hinge bones.
  - `Fp/FpBody.cs:86-107`.
- **What the engine has:**
  - `engine: Core/GlbLoader.cs:44` parses on every call; there is no template cache.
  - The only tree clone is `Editor/NodeCloner.cs:9` (editor-only, JSON round trip for skinned meshes).
  - `SkeletonBinding.BindSkinnedMeshes` (`Animation/SkeletonBinding.cs:59`) does name binding and skin sharing, but has no proportional fit and no extra joints, and it always re-parents.
  - B for `Assets.Find/Walk` → `SimObject.FindChild` (`World/SimObject.Node.cs:501`) and `Descendants()` (:521).
- **Proposal:**
  - `ModelLibrary.Template/Instantiate(path)`.
  - `SimObject.Clone(CloneOptions{ShareMeshes, RebindSkins, MaterialMap})`.
  - `Skin.Rebind(jointsByName, bindTransform?)`.
  - `BindSkinnedMeshes(…, BindOptions{UniformScale, ExtraJoints, Reparent=false})`.
  - An engine loader for the TS export pipeline's `MatDesc` (`ThreeExport.Material`).
- **Duplicates:**
  - `NovaRoma/Core/Assets.cs` and `Netherreign/Core/Assets.cs` (281 each, 19 diff lines).
  - Manual `new Skin(..., InverseBind)` rebinding in 14 files across NovaRoma and Netherreign.

**8. Material clone and runtime material swap (A, P1, S)**
- **Game code:**
  - `Characters/CharMats.cs:45-62` `Clone`: field by field, missing SurfaceHook, CustomShader, uniforms and ColorLinear.
  - `:194-219` `AdoptTree`: removes and re-adds components to change a material.
  - `Creatures/CreatureBase.cs:216-229`, `CreatureParts.cs:156-170`.
  - `Props/PropFx.cs:309-331` `SetMaterial`/`Pin`: refcount pinning so `MeshComponent.Unload` → `MaterialManager.Flush` does not dispose a shared material.
- **What the engine has:**
  - No `Material.Clone` (only `CopyUniformsFrom`, `engine: Graphics/Material.cs:389`).
  - `MeshComponent.Material` is get-only (`3d/MeshComponent.cs:22, :29`).
  - `SkinnedMeshComponent` takes a material *name* (`Animation/SkinnedMeshComponent.cs:10, :28`).
- **Proposal:** a complete `Material.Clone`, settable component materials with refcounts, and `SimObject.ReplaceMaterials(map, recursive)`.
- **Duplicates:**
  - `NovaRoma/Characters/CharMats.cs:73-125` (its Clone already copies more: drift).
  - `NovaRoma/Settlement/SpAssets.cs:184`, `Netherreign/Landmarks/LandmarkMats.cs:86`.
  - Many `RemoveComponent(mc)` swap sites.

**9. Per-instance material effects (A, P1, M)**
- **Game code:**
  - `Characters/CharMats.cs:104-340`: per-character cloned set, 0.13 s hit flash, opacity that switches to Alpha and drops depth write, highlight pulse, elite rim, `GlowScale`, `SetTint`, `Adopt` for armour and items.
  - `Creatures/CreatureBase.cs:163-422` `MatBank`: the same for creatures, plus ref-counted release.
  - That is two copies inside this game alone.
- **What the engine has:** only shared materials with `Set` uniforms (`engine: Graphics/Material.cs:395`). There is no per-renderer override, so every effect forces cloning and breaks instancing.
- **Sub-item (B):** `CharMats.cs:107-116, 293-298` approximates three's fresnel rim with constants because there was "no engine equivalent on skinned PBR". `SurfaceHook` now runs on skinned meshes; NovaRoma's `CharMaterials.RimHook` (`NovaRoma/Characters/CharMats.cs:20-34`) is a drop-in.
- **Proposal:** MaterialPropertyBlock-style overrides on `MeshComponent`/`SkinnedMeshComponent` (instancing-aware), plus a `MaterialFx` component (`Flash/Opacity/Highlight/Rim/Tint/EmissiveScale`).
- **Duplicates:** NovaRoma `CharMats.cs` and `CreatureBase` MatBank, `NovaRoma/Bosses/BossKit.cs` BossMatBank, `Netherreign/Monsters/MonsterMats.cs`.

**10. Private `MeshShader` subclasses instead of `Materials.Shader`/`SurfaceHook` (B + C, P1, M)**
- **Game code:**
  - `Vfx/VfxGl.cs:17-97`: `VfxShader` + the `Mat/Uid/Node` name hacks.
  - `Vfx/VfxShared.cs:119-231` `VfxGlsl`: redeclares the engine's sky, fog and light uniforms, `lightAt` and `attenuation`, the TS noise library, premultiplied output and `atlasUv`.
  - `Creatures/CreatureShader.cs` (554): a copy of the engine surface with Sky/Fog GLSL "copied: internal to the engine" (:347-373) and its own light loop. Variants: Basic, Magma, 2-bone Skin packed in vertex-colour alpha (+ `CreatureParts.PackedSkin` :89-133, `Hound.cs:117-151` manual palette and one material per leg segment), Ghost, Dissolve, Fur shells.
  - `Props/PropFx.cs:126-161, 223-244`: lava and potion as hand-lit shaders. The TS used `onBeforeCompile`, so PBR, shadows, hemisphere and env reflections are lost.
  - The game has 0 `SurfaceHook` uses.
- **Engine has:**
  - `Materials.Shader` (`engine: Core/Materials.cs:58`; `GlslMaterial.cs` with `billboard()` :276, `finalColor` :335, noise :332, `u_time` :51/`TimeOverride` :55).
  - `SurfaceHook` (`Graphics/SurfaceHook.cs:53`, all lanes incl. skinned and shadow, `Compose` :138).
  - `Material.CustomBlend` for premultiplied blending (`Material.cs:224`).
- **Migration:**
  - Basic → Unlit + `ColorLinear`.
  - Magma, Ghost, Dissolve and Fur → hooks, taking the offset from `u_model[3]` so leg segments share one material and instance again.
  - Skin → `SkinnedMeshComponent` + `Skin` (4 influences, closer to TS).
  - VFX → `Materials.Shader` + CustomBlend.
  - Creatures regain shadows.
  - Risk: lighting drift versus the copy; re-run `creature_selftest` and the TS comparisons.
  - NovaRoma already did this (`NovaRoma/Creatures/GlowShader.cs` header).
- **Gaps (C):**
  - a premultiplied blend preset and `finalColorPremul`;
  - `Materials.Shader` compiles per material name, which forces hand-made materials (`VfxGl.Mat` + `Uid()`, `PropFx.Make` :163-170), so programs should be shared by source;
  - `fbm3`/`vnoise3`/`atlasUv` chunks and a GLSL include registry;
  - `GlslMeshShader.TimeWrap`;
  - stock hooks: Dissolve, FresnelRim, Fur, WorleyCracks, HitFlash.
- **Duplicates:** `NovaRoma/Vfx/VfxGl.cs` (222 diff lines) and `Netherreign/Vfx/VfxGl.cs` (240), plus their `VfxShared.cs`.

**11. Code-driven dynamic geometry draws (A + B, P1, M)**
- **Game code:**
  - `Vfx/VfxGl.cs:17-31`: `IVfxDraw`, called from inside the renderer's `SetObject` callback.
  - `:87-108`: a degenerate `Dummy` mesh with ±5000 bounds so nodes are never culled.
  - `:186-237` `GlBuf`: raw `GenBuffer/BufferSubData/VertexAttribPointer/Divisor`.
  - Own VAOs in `Particles.cs:261-303`, `Decals.cs:187-219`, `Trails.cs:203-229`, `Bolts.cs:204-237`.
  - `Creatures/CreatureParts.cs:177-261` `DynamicMesh`: reflection on `Mesh._vbo` :197.
  - `:263-342` `DynamicTube` (mimic tongue); `Bat.cs` Coons-patch membranes.
  - `Fp/FpRig.cs:342-380`: bakes up to 40 truncated mesh copies to reveal a bandage.
- **What the engine has:**
  - B: `Mesh.FrustumCulled`, `SetBounds`, `UpdateVertexData`, `SetDrawRange` (`engine: 3d/Mesh.cs:54, :388-406`).
  - Missing: partial vertex ranges (`UpdateVertexData` re-uploads everything and recomputes bounds), dynamic index buffers, and attribute-only instancing with more than 4 vec4s (`3d/MeshAttributes.cs:147`).
  - No user draw hook (dispatch is fixed in `Core/MeshRenderer.cs:1244-1277`).
  - Instanced, particle and billboard components are skipped on the overlay layer (:1266-1276), which is why `Trails` builds a second overlay node.
- **Proposal:**
  - `DynamicMesh` (`Begin/Write/SetCounts/End`, ranges).
  - `InstancedMeshComponent(..., matrices: false)` with more lanes.
  - `CustomDrawComponent { Material, Draw(ctx), Bounds }`.
  - Overlay support for those components.
  - `Geometry.DynamicTube(...).Update(points)`.
- **Duplicates:** the same `IVfxDraw`/`GlBuf` in NovaRoma and Netherreign. Delvehold avoided raw GL by using the Three layer.

**12. Light pool (C, P1, M)**
- **Game code:**
  - `Game/LightPool.cs` (191):
    - `LightSource{Flicker, Priority, Ttl, Seed}` :7-20;
    - fixed slots :52-63, `Flash` with TTL :86-91, weight fade :119-120, value-noise flicker :124-129;
    - reassignment every 0.12 s scored by distance − range·0.35 − priority·6 − view-dot·2.5 (:138-187).
  - A third, simpler copy in `Dungeon/Views/DungeonViews.cs:56-90`.
  - `Dungeons.cs:798-832` `MergeLights` (clusters anchors within 2.2 m).
  - `Dressing.cs:605-635, 755-772, 884-921` (coverage: place lights in the darkest cells).
  - VFX `OnLight` flashes (`VfxSystem.cs:16-17, 69-70`, about 15 call sites in `Effects.cs`).
  - Prop flicker (`PropsViews.cs:118-138`).
- **What the engine has:** `MeshRenderer.SelectLights` (`engine: Core/MeshRenderer.cs:358-378`) picks 32 by distance/range − `LightComponent.Priority` (`LightComponent.cs:35`). It is a hard cut: lights pop, with no view bias, no flicker and no TTL. `LightPool2D` flicker exists only for the battlemap (`Graphics/PostFx/Battlemap.cs:90-101`).
- **Proposal:**
  - `LightComponent.Flicker{Amount, Speed, Seed}` and `Ttl`.
  - `World.FlashLight(pos, color, I, range, duration)`.
  - `Lighting.FadeTime/ViewBias`, with per-light weights so swaps cross-fade.
  - Data-only `LightAnchors` (no SimObject each) + `Merge(radius)`.
- **Duplicates:** `NovaRoma/Game/LightPool.cs` (near-identical, 40 diff lines), `Netherreign/Vfx/LightFx.cs`, `Delvehold/Vfx/Flashes.cs` + `Gfx/Lights.cs`.

**13. three.js look presets (A/C, P2, S–M)**
- **Game code:**
  - `Game/GameEngine.cs`:
    - `HemiLight` :52-56;
    - ambient = hemi·I/π + 1.25 "calibrated by eye" :75, :133-140;
    - linear `Fog(near, far)` → exp² density :115-125;
    - grade: split-tone as one tint, grain after the tonemap, CA halved :142-166.
  - Look rigs in `Core/DevView.cs:48-84`, `Characters/Views/ViewerKit.cs:15-77`, `Creatures/CreatureViews.cs:17-74`, `Game/Lobby.cs:265-279`.
- **What the engine has:**
  - `AmbientGround/AmbientCube` (`engine: Core/WorldEnvironment.cs:44-55`).
  - Exp² fog only (`Graphics/SkyShader.cs:28-34`).
  - One `Tint` (`PostFxSettings.cs:139`) and post-tonemap `Grain` (:172).
  - B half: the TS GradeShader could be ported exactly as a `PostPass` (`PostFxSettings.cs:55`).
- **Risk:** Darker Below's scalar 1.25 differs from NovaRoma's measured directional RoomEnvironment cube (`NovaRoma/Core/DevView.cs:180`, cited in AGENTS.md:3121), so the dungeon fill is not directional like three's.
- **Proposal:** `env.SetHemisphere(skyHex, groundHex, I)`, `EnvironmentPresets.ThreeRoomEnvironment(i)`, `Fog.Mode = Linear`, `PostFx.SplitTone`, `GrainStage`.
- **Duplicates:** about 48 hand-written "ambient …/π" lines across the games; RoomEnvironment approximations in 10 files.

**14. Static mesh batching (A, P1, M)**
- **Game code:**
  - `Dungeon/Batch.cs:159-348`:
    - `Batch` writes interleaved pos/nrm/uv/rgba: `V/Tri/Quad` :182-195;
    - `Append(geo, matrix, uvScale, colorFn)` with a normal matrix, a winding flip on negative determinant, dominant-axis world UVs and an AO callback :202-254;
    - `AppendMesh` :257-296;
    - 16/32-bit indices :299-318;
    - `BatchSet` keyed by (material, layer) :339-348.
  - `Shapes.cs:54-96`: `Quad` with world UV, and `OBox` with face-skip mask and per-face AO.
  - `Dungeons.cs:739-796` `BakeObject`: walks a node tree; `CanBake` rejects skinned meshes, lights, particles and billboards; `Canonical` dedupes materials.
  - `:603-700`: parallel per-module build. Materials are warmed on the main thread first (:121-133, :639-645) because GL resources are thread-affine.
- **What the engine has:**
  - `engine: Geometry/Geometry.cs` (`Append` :249 clones per append, `Merge` :270) and automatic instancing.
  - There is no hierarchy-to-merged-meshes batcher and no material canonicalisation, and `Geometry` is allocation-heavy.
  - `BoxUV` (`Geometry.Surface.cs:257`) uses a different formula.
- **Proposal:**
  - `StaticBatcher.Bake(root, MeshBatchSet, layer, canBake)`.
  - `MeshBatch.V/Tri/Quad/Box(frame, ext, skipMask)/Append(Geometry|Mesh, m, UvMode, colorFn)`.
  - `MaterialKey.Canonical`.
  - Deferred GL creation for thread-safe builds.
  - Parity: keep emission order and the TS UV formula (the self-test checksums them).
- **Duplicates:** `NovaRoma/Dungeon/Geo.cs` (77), `NovaRoma/Structures/Kit/Kit.cs` (351), `Delvehold/Models/{Dungeon,Buildings,Furniture}/Kit.cs`.

**15. Zone culling and update throttling (A, P2, S)**
- **Game code:**
  - `Dungeons.cs:1085-1101`: a module group is visible if it is in the viewer's 3×3 module neighbourhood or within 45 m; dynamic props update only within 34 m.
  - `ForceAllVisible`/`SetCeilingsVisible` :1080-1083.
  - `Raid.cs:1135-1145`: far monsters tick about every 0.5 s.
- **What the engine has:** `SimObject.Visible/UpdateWhenHidden` (`engine: World/SimObject.cs:61`), frustum culling and `LodComponent.CullDistance`. There is no zone/portal manager.
- **Proposal:** `ZoneCulling` (zone grid, rings, max distance, optional door-portal adjacency, named layers) and an `UpdateLod` helper.

**16. Item/model icon rendering (B + C, P2, S)**
- **Game code:**
  - `Props/ItemIcons.cs:189-368`:
    - presentation pose; best roll chosen from candidate angles by sampled-vertex fit (`ChooseRoll` :302-328);
    - near-orthographic camera and the three studio rig;
    - legacy `Snapshot.Render`, then a C# per-pixel Reinhard→ACES ×1.18 conversion (:332-368).
  - StbImageSharp decode :67-84.
  - `ItemsViews.cs:68-87` duplicates `Bounds`.
- **B:**
  - `SnapshotOptions{Tonemap=AcesFilmic, Exposure=1.18f, Supersample=2}` (`engine: Graphics/Snapshot.cs:26-79`) makes 39 lines obsolete.
  - `RgbaImage.Load` (`Graphics/Canvas/RgbaImage.cs:24`) replaces StbImageSharp.
- **C:** `Snapshot.Icon` (:296) frames by bounding box with a fixed rig. It has no subject pose, roll search, vertex fit or orthographic option, so add `IconOptions`.

**17. Opaque materials ignoring map alpha (C, P3, S)**
- **Game code:** `CharMats.cs:64-94` reloads PNGs and builds alpha-forced copies because "the engine blends every material by its alpha".
- **Engine today:** there is no flag for this (`engine: Core/SurfaceGlsl.cs:361-370` writes `base.a`).
- **Proposal:** `Material.MapAlphaMode`. First check whether `Transparency.ThreeAlpha` already hides the problem.

### VFX

**18. Pooled GPU-analytic particle engine (C ≈ A, P1, L)**
- **Game code:** `Vfx/Particles.cs` (304; 113 lines of GLSL :68-180).
  - **Pool:** one ring buffer, 8192 × 32 floats, each particle written once at spawn.
  - **Vertex shader, in closed form:** gravity with exponential drag, turbulence, orbit, ground bounce/kill, eased size, HDR colour over life, velocity stretch, spin, 8×4 atlas frames, near-camera and soft-floor fades.
  - **One draw:** a per-particle additivity factor with premultiplied blending, so the whole game draws its particles in **one draw**.
  - **Templates:** per-particle delay; fluent `Emitter` templates (:16-62).
  - **Emit shapes:** `Effects.cs:40-92` (cone, sphere, ring, droplets with predicted landing time) and `VfxShared.cs:46-78`.
- **Engine today:** `ParticleSystem3D` (`engine: Graphics/ParticleSystem3D.cs:69`) falls short in several ways:
  - **Simulation:** one component per emitter, CPU simulation, a 10-float record, start→end colour/size only.
  - **Rendering:** one texture, alpha **or** additive, one draw per system; no fog or HDR output (`ParticleRenderer.cs:104-196`); not drawn on the overlay layer.
  - **Instanced alternative:** `InstancedMeshComponent` caps at 4 custom attributes, but this pool needs 8 vec4s.
- **Proposal:**
  - `ParticlePool` (per World) + `ParticleTemplate` (the fields above) + `EmitShapes.Cone/Sphere/Ring/Disc` + `Ballistics.LandingTime`.
  - Built-in fog, HDR and premultiplied output; an optional overlay pool.
  - `ParticleSystem3D` becomes a feeder.
- **Duplicates:** `NovaRoma/Vfx/Particles.cs` (185 diff lines), `Netherreign/Vfx/Particles.cs` (257), and `Delvehold/Vfx/Particles.cs` (same algorithm on the Three layer).

**19. Weapon swing trails (A, P1, M)**
- **Game code:** `Vfx/Trails.cs` (237):
  - a ring of 20 base/tip samples per trail id, with samples < 5 ms apart merged (`Sample` :105-142);
  - Catmull-Rom ×4, age fade (:152-201);
  - pool of 8 with oldest-steal; auto-end 0.15 s after the last sample;
  - a first-person overlay variant.
- **Engine today:** no ribbon primitive (`engine: Graphics/ParticleSystem3D.cs:66-67` lists it as not covered).
- **Proposal:** `TrailRenderer` + `TrailPool`.
- **Duplicates:** `NovaRoma/Vfx/Trails.cs` (51 diff lines), `Netherreign/Vfx/Ribbons.cs`.

**20. Ribbons and lightning (A, P1, M)**
- **Game code:**
  - `Vfx/Bolts.cs` (238): midpoint-displacement path (33 points) with 1–3 tapered branches (`Regen` :94-160), regenerated every 45–75 ms with flicker; camera-facing strip extruded in the vertex shader (:17-31); pool of 12.
  - Axis-locked streaks in `Projectiles.cs:77-118`.
- **Engine today:** nothing native; lines exist only in `BdvEngine.Three`.
- **Proposal:** `PolylineRenderer.AddStrip`, `Lightning.GeneratePath/Branch`, `LightningBolt`. The same strip primitive also covers beams, chain arcs and lasers.
- **Duplicates:** `NovaRoma/Vfx/Bolts.cs` (**14 diff lines**), `NovaRoma/Vfx/Beams.cs`, `Netherreign/Vfx/Ribbons.cs`.

**21. Pooled decals (A, P1, M)**
- **Game code:** `Vfx/Decals.cs` (220):
  - a ring pool of 80 in one instanced draw: position, scale, quaternion, 4×2 atlas frame, alpha, roughness, tint;
  - random spin about the normal, per-slot depth offset, fade in 0.08 s and out over 4 s, grow-in, oldest aged out faster under pressure;
  - polygon offset (−2, −4) (:212-213);
  - a fragment shader that copies the engine's GGX lighting (:38-79).
  - Scheduled decals: `VfxSystem.cs:36-39, 79-83, 164-172`, `Effects.cs:64-80, 173-180`.
- **Engine today:** no decal system. The building blocks exist: `InstancedMeshComponent.SetInstanceAttribute` (`engine: 3d/InstancedMeshComponent.cs:95`), `SurfaceHook`, `PolygonOffset`.
- **Proposal:** `DecalSystem` built on those; projected decals later.
- **Duplicates:** `NovaRoma/Vfx/Decals.cs` (**54 diff lines**), `Delvehold/Vfx/Decals.cs` (Three layer).

**22. Billboard and sprite variants (C, P2, M)**
- **Game code:**
  - `Projectiles.cs:15-181` (orb, streak and atlas-sprite shaders and material caches);
  - `Auras.cs:105-177` (quad clusters with seeds packed into normal/uv/colour);
  - `Fire.cs:30-58` (upright, leaning billboard);
  - `PropFx.cs:26-124` (halo, glint, mote);
  - `VfxShared.cs:105-117, 226-231` (8×4 `vfx_atlas.png` frame table);
  - `Fp/FpGlow.cs` (96, radial glow).
- **Engine today:** GLSL `billboard()` is spherical only (`engine: Graphics/GlslMaterial.cs:276`). `BillboardComponent` (`Core/Billboard.cs:9-30`) is one textured quad: no atlas frame, rotation, premultiplied blending, HDR or fog, and not on the overlay layer.
- **B note:** `Mesh.SetAttribute` removes the need to pack seeds into normals.
- **Proposal:** GLSL helpers (`billboardAxis`, `billboardUpright`, `atlasUv`, `rotate2d`), `SpriteAtlas`, `SpriteComponent3D`, `Geometry.QuadCloud`.
- **Duplicates:** `Netherreign/Vfx/Sprites.cs`, `NovaRoma/Vfx/Beams.cs`, `Delvehold/Vfx/Pixatlas.cs`.

**23. Procedural flame (A, P2, M)**
- **Game code:** `Vfx/Fire.cs` (227):
  - 1/3/5-quad variant meshes;
  - a noise-eroded teardrop shader with a 4-colour palette and a seed taken from world position;
  - `SetIntensity`;
  - embers and smoke emitted into the pool at accumulated rates.
- **Engine today:** none (the AGENTS.md flame is only a `Materials.Shader` example).
- **Proposal:** `Vfx.Flame` + `FireBatch` (instanced, overridable shader).
- **Duplicates:** all four games have one; the code differs (396–516 diff lines) but the capability is the same.

**24. Camera-wrapped ambient volume (A, P2, S)**
- **Game code:** `Vfx/AmbientMotes.cs` (124): 600 static quads; seeds + drift + wander wrapped around the camera with `mod()`; edge fade, twinkle, presets; zero CPU work per particle.
- **Proposal:** `Vfx.AmbientVolume` (also rain and snow streaks).
- **Duplicates:** `NovaRoma/Vfx/Weather.cs` (same technique), `Netherreign/Vfx/Weather.cs`.

**25. Pooled timed shader effects (A, P2, S)**
- **Game code:** `Vfx/Rings.cs`: a pool of 10 nodes; spawn sets uniforms and animates `uProg` 0→1; oldest recycled.
- **Proposal:** `ShaderEffectPool` (one instanced draw, `u_progress/u_seed`).
- **Duplicates:** `NovaRoma/Vfx/Rings.cs`, `Telegraph.cs`, `Beams.cs`; `Delvehold/Vfx/Telegraph.cs`.

**26. VFX facade and pooling (A, P2, S–M)**
- **Game code:**
  - `VfxSystem.cs`: spawn by name :86-95, scheduler :79-83, :164-172.
  - `Effects.cs:13-33, 521-532`: recipe registry.
  - `Projectiles.cs:495-541`: per-kind pool with generation-checked handles; `:349-363`: distance-spaced emission.
  - `Auras.cs:287-294`: rate accumulator.
- **Engine today:** no effect registry and no pooled-handle helper. `Tweens.Delay` could serve as the scheduler (B for that part).
- **Proposal:** `EffectLibrary.Register/Spawn`, `EffectContext.Schedule`, `ObjectPool<T>` + `PooledHandle<T>`, `EmitAccumulator`, `DistanceEmitter`.
- **Duplicates:** `NovaRoma/Vfx/Effects.cs` `Recipes` and `ProjectileFactory`, `Netherreign/Vfx/Vfx.cs` `Play`, `Delvehold/Vfx/Index.cs`.

**27. Debris rigid bodies (A, P2, M)**
- **Game code:**
  - `Characters/Crumble.cs` (212): impulse point contacts against y = 0, scalar inertia, restitution threshold, Coulomb friction, 120 Hz substeps, sleeping; held items dropped as boxes from their bounds (:77-112).
  - `Creatures/Skull.cs:201-262`: a second, simpler copy.
- **Engine today:** only 2D `Behaviors/RigidBodyBehavior.cs`; `PhysicsWorld` has queries, statics and the character controller only.
- **Proposal:** `Physics.Debris` (point, sphere or box shapes; ground from a plane, `GroundHeight` or colliders; sleep; lifetime; `Shatter`).
- **Duplicates:** `NovaRoma/Characters/Crumble.cs` (129 diff lines), `Netherreign/Vfx/Chunks.cs`.

### Animation

**28. Procedural biped locomotion and layered humanoid animator (A/C, P1, L)**
- **Game code:** `Characters/Anim/Animator.cs` (930):
  - Update :294-425.
  - Locomotion :431-578: speed-matched stride and duty, heel/toe pivot, strafe lower-body yaw, hips bob/sway/yaw/roll, crouch.
  - `IdleFoot` :580-648: world-anchored idle feet with corrective steps and footstep events.
  - Additives :652-745: counter-twist, arm swing, breathing, look-around, twitch, flinch envelope.
  - Analytic FK/IK :749-866.
  - Death clip with ground settle :870-913.
  - Snapshot crossfade :229-237, :392-403.
  - Also `Library.cs` `GaitStyle` (~30 parameters) and `Rig.cs` metrics.
- **What the engine has:**
  - `Animator` (`engine: Animation/Animator.cs:35`) is a clip mixer, with `AddModifier` (:242) as the only per-frame hook.
  - `Humanoid.Walk/Run` (:179-182) are canned clips.
  - `FootPlanting` (`IK.cs:368`) only adapts animated feet to the ground.
- **Why the game wrote its own:**
  - TS parity: XZY order, Fritsch–Carlson curves, 60 Hz bake, nlerp, gated to < 0.5° per bone by `Characters/Views/SelfTest.cs:44-94`;
  - live procedural layers driven by game inputs;
  - allocation-free poses on arrays.
- **Proposal:**
  - `Animation.Procedural.BipedGait : IPoseModifier` (`GaitStyle`, `BipedMetrics.FromRig`, `SetLocomotion(speed, strafe, crouch)`, `Footstep` event);
  - `IdleLife`, `Flinch`, `Animator.FreezeAndFade(seconds, mask)`, `GroundSettle`;
  - works with or without clips.
  - Lift the code verbatim and keep the TS-trace gate as an engine test.
- **Duplicates:** `NovaRoma/Characters/Anim/Animator.cs` (986, 390 diff lines; same structure, tuned).
  - None of the four ports uses the engine Animator.
  - Netherreign (`Characters/Anim.cs`) and Delvehold (`Models/Characters/Anim.cs`) hand-roll simpler procedural walkers.

**29. Point/array two-bone IK (C, P1, S)**
- **Game code:**
  - `Characters/Anim/Ik.cs` (82): `SolveTwoBone` from positions to upper/lower basis quaternions, bone along −Y (:25-64); `Nlerp`.
  - `Creatures/Legs.cs:62-89` `Ik2`.
  - `Fp/FpBody.cs:115-182` `SolveArm`: shoulder follows when out of reach, height-dependent pole, forearm twist share clamped at ±2.2 rad, stretch.
- **Engine today:** `IK.TwoBone` (`engine: Animation/IK.cs:31`) works on SimObject chains only. There is no point/array API, no bone-axis convention, no twist split and no stretch.
- **Proposal:** `IK.SolveTwoBonePoints`, `SolveTwoBoneFrames(..., BoneAxes)`, `TwoBoneOptions`. `IK.TwoBone` then reuses the point solver.
- **Duplicates:** `NovaRoma/Characters/Anim/Ik.cs` (identical), `NovaRoma/Creatures/Legs.cs`, `NovaRoma/Bosses/BossIk.cs` (236).

**30. Multi-legged gait kit (A, P1, M)**
- **Game code:**
  - `Creatures/Legs.cs` (252):
    - `SegmentSet` (orient and stretch a unit mesh from a→b) :13-60;
    - `Gait` :91-252: world-planted feet, per-leg phase offsets, swing windows from the duty factor, touchdown predicted from velocity and yaw rate, re-plant on error, leash, swing activity for body bob.
  - `CreatureBase.SampleRoot` :589-639: velocity, yaw rate, teleport detection, treadmill.
  - Used by Spider (tetrapod/metachronal), Hound (walk/trot/gallop) and Mimic (tripod).
- **Engine today:** none.
- **Proposal:** `LegGait` + `GaitPatterns.*`, `RootMotionSampler`, `Transform.SetBetween(a, b, side)`, `ProceduralLeg` (on #29), with an optional `PhysicsWorld.GroundHeight` probe.
- **Duplicates:** `NovaRoma/Creatures/Legs.cs` (Gait section 22 diff lines) and a third copy in `NovaRoma/Bosses/BossIk.cs`.

**31. Action player over float channels and envelopes (C, P2, S)**
- **Game code:**
  - `Creatures/CreatureBase.cs:8-157`:
    - `Fx` envelopes (Smooth, RampS, Env, Strike, Ease*);
    - `Clip` (W/A/R + `Fn(k, float[])`);
    - `ActionPlayer`: windup/active/recovery warped to k ∈ [0, 3], looping active, stop → recovery, blend from the previous output.
  - The same warp again in `Animator.MapTime` :276-290 and `FpMath.cs:101-107`.
- **Engine today:** `TimeWarp`/`PhaseTiming` (`engine: Animation/TimeWarp.cs:16-130`) are generic but drive only joint TRS. Easing is split between Gui `Ease` and `Anim.Ease`.
- **Proposal:** `ChannelPlayer(int channels)` on `TimeWarp.FromKnots`, plus a unified `Easing` with `RampS/Envelope/Strike`.
- **Duplicates:** `NovaRoma/Creatures/CreatureBase.cs` (22 diff lines in ActionPlayer), `NovaRoma/Bosses/BossKit.cs` (15 diff lines).

**32. Keyframe clip format gaps (C, P2, M)**
- **Game code:** `Characters/Anim/Clip.cs` (359):
  - Fritsch–Carlson monotone Euler tracks with zero end slopes :103-156;
  - effector `ArmKey` keys (grip position + blade/finger directions + elbow), IK-solved at bake :168-209;
  - a 60 Hz bake in XZY with hemisphere continuity and scalar channels (`hipsPos`, `feet`, `draw`, `jaw`) :221-321;
  - nlerp sampling :334-358.
- **Engine today:** `ClipBuilder` keys Euler only in the engine order (`engine: Animation/ClipBuilder.cs:30-37, :136`). `Interpolation` has no monotone mode (`AnimationClip.cs:19`). Channels are TRS only.
- **B part:** masks map to `JointMask` and `Humanoid.UpperBody/LowerBody`.
- **Proposal:** `Interpolation.Monotone`, `TrackBuilder.Euler(…, EulerOrder, interpolateAngles)`, scalar curves, `ClipBuilder.Effector`, `AnimationClip.Bake(rig, fps)`.
- **Risk:** without these, the TS traces drift past 0.5°.
- **Duplicates:** `NovaRoma/Characters/Anim/Clip.cs` (104 diff lines).

**33. Secondary-motion spring bones (A, P2, M)**
- **Game code:**
  - `Characters/Kinds.cs:6-81` `HangBone`/`Sway`: hang toward world-down, trail smoothed velocity, noise drift, damped springs.
  - `Characters/Armor.cs:92-168` `CloakRig`: 3×2 hinge chains driven by chest velocity, acceleration and gravity; thighs push the cloak; 1/120 s substeps; angle limits.
- **Engine today:** none.
- **Proposal:** `SecondaryMotion : IPoseModifier` (`AddHang`, `AddChain`, `AddPusher`).
- **Duplicates:** `NovaRoma/Characters/HumanoidModel.cs` `CapeSim`.

**34. First-person kit (A + C, P2, M)**
- **Game code:**
  - `Game/Player.cs:240-335`: mouse + arrow look with invert-Y; WASD with ground/air acceleration; jump and ground snap through `ICollisionWorld`; crouch eye lerp; head bob; decaying shake; stride accumulator raising footstep and noise events.
  - `Raid.cs:559-563` shake with distance falloff; `:1330-1349` AI footsteps.
  - `Fp/FpMath.cs:37-77` `FpSpring`/`FpSpring3` (Hz + damping ratio, 240 Hz substeps, `Kick`).
  - `Fp/FpRig.cs:822-858` `SwayUpdate`: bob, sprint/crouch offsets, landing kick, look-lag spring, recoil springs, breathing.
  - `Fp/FpRig.cs:1022-1030` and `Vfx/VfxShared.cs:38-44`: overlay → world, which ignores `OverlayFov` ≠ world FOV.
- **What the engine has:** `PointerLockControls` (`engine: Core/PointerLockControls.cs:24`), `CharacterController` (`Physics/CharacterController.cs:25`) and the overlay layer (`Core/World.cs:54`, `Camera.OverlayFov` :43-53), which the game uses correctly. Only first-order `MathX.Damp`. No shake, bob, spring or overlay↔world.
- **Proposal:** `FirstPersonController` (with a `CollisionProvider` hook for custom worlds), `CameraShake`, `MathX.Spring/Spring3/SpringQ`, `ViewModelMotion`, `Camera.OverlayToWorld/OverlayToScreen`.
- **Duplicates:** `NovaRoma/Game/GameApp.cs:234` `Shake`. This is the only first-person port, but any future FPS needs this.

**35. Camera orientation and view offset (C, P2, S)**
- **Game code:**
  - `Game/GameEngine.cs:11-43` `GameCamera`: quaternion → Target/Up each frame, `SetEulerYXZ`.
  - `Game/Lobby.cs:236-252`: emulates three's `setViewOffset` with a small rotation (a perspective skew, not a lens shift).
- **Engine today:** `Camera` is Position/Target/Up (`engine: Core/Camera.cs:33-35`) with no view offset.
- **Proposal:** `Camera.Rotation`, `SetEuler(order)`, `Forward`, `ViewOffset`/`LensShift`.

### Physics, combat, gameplay

**36. Kinematic grid collision world (C, P1, M–L)**
- **Game code:** `Dungeon/Collision.cs` (391):
  - per-cell solid/wall masks with floor and ceiling heights :47-61;
  - prop/door AABB buckets with stamp dedupe :68-94;
  - `MoveCircleD` :104-122: substeps, 4 push-out passes, step-over ≤ 0.35 m;
  - footprint `GroundHeightD` :199-230;
  - DDA `Cast` against walls, floor/ceiling planes and AABBs :235-347;
  - all in doubles for TS parity.
- **What the engine has:** `PhysicsWorld` (`engine: Physics/PhysicsWorld.cs`: `AddStaticBoxes` :198, `Raycast` :484, `GroundHeight` :767 point ray) and the component-bound capsule `CharacterController`. The spatial hash is internal (`SpatialHash.cs:39`).
- **Missing:**
  - a stateless `SlideCylinder(feet, r, h, delta, step, mask)` for AI and dev cameras;
  - a grid/heightfield cell collider (about 10k wall boxes is heavy);
  - footprint ground height;
  - a public `SpatialHash2D<T>`;
  - a parity (double) mode.
- **Risk:** the capsule CC changes feel and breaks the `collision-*` self-tests.
- **Duplicates:** `NovaRoma/Game/Physics.cs` (202, similar).

**37. Bone-attached hitboxes, combat queries, debug draw (A + C, P2, M)**
- **Game code:**
  - `Game/Combat.cs:17-85`: segment–capsule with chord back-off, `RaycastActors` with a head tie-break, behind/front cone tests.
  - Hit zones in `Humanoid.cs:143-150, 415-430` and `CreatureBase.cs:556-578`.
  - `Raid.cs:576-591` nearest hostile in cone.
  - `CreatureViews.cs:253-286` creates capsule SimObjects every frame to visualise zones.
- **What the engine has:** `Physics.RayCapsule` (`engine: Physics/Physics.cs:138`), `ClosestPointsBetweenSegments` (:45), `OverlapCapsule`. There is no joint-bound hitbox component and no debug draw (only `GridHelper/AxesHelper`, `Core/Helpers.cs`).
- **Proposal:** `BoneHitZones` + `HitQuery.Raycast/NearestInCone`, `MathX.InCone`, `DebugDraw.*`.
- **Risk:** the game's approximate t decides head-vs-body ties; keep it as an option.

**38. Projectile simulation (A, P2, M)**
- **Game code:** `Game/Projectiles.cs`:
  - gravity, homing :94-100, per-step sweep against actors, world and floor :102-128;
  - explosion with LOS and falloff :194-225;
  - attached visual and light.
- **Engine today:** none (no "Projectile" anywhere in the engine).
- **Proposal:** `Gameplay.Projectiles` (`ProjectileDesc`, `OnHit`, `Ballistics.SolveLaunch`, `Explosion.Apply`).
- **Duplicates:** `NovaRoma/Game/Projectiles.cs` (146, same purpose, different design).

**39. Interaction focus and hold-to-interact (A, P2, S)**
- **Game code:** `Raid.cs:833-855` `FindFocus` (look cone tightening with distance, LOS through walls, score) and `:908-940` (hold timer reset on move, progress, disabled reasons).
- **Proposal:** `Interactable` + `InteractionSystem`, paired with the HUD prompt in #64.
- **Duplicates:** `NovaRoma/Dungeon/Interact.cs` (similar concept).

**40. Status effects and stat modifiers (A, P3, M)**
- **Game code:** `Game/Actor.cs:6-186` (refresh, stack cap, 0.5 s DoT/HoT accumulator, expiry, change callback) and `Stats.cs:188-221` (modifier sums by key). The formulas themselves are D.
- **Proposal:** `EffectSet<TDef>`, `StatSheet`.
- **Duplicates:** `Delvehold/Kernel/Status.cs`, `Stats.cs` (same concept).

**41. Gameplay timing primitives (A, P3, M)**
- **Game code:**
  - `Player.cs`: channels :7-18, :376-399; windup/active/recovery + combo buffer :182-187, :568-604; cooldowns :342-344.
  - `Monster.ChooseAttack` :239-258.
  - `Raid.Delay` :182 (wall-time bug).
  - `GameApp.cs`: staged build with progress :249-276, clamped dt :121.
- **Engine today:** `Tweens.Delay/Every` (`engine: Gui/Tween.cs:106`) run on wall dt. `SceneTree.CreateTimer` exists only for project mode.
- **Proposal:** `GameClock` + owner-scoped `Timers.After`, `Coroutines`, `StagedLoader`, `ActionTimeline`, `Cooldowns<T>`.

### AI and navigation

**42. Grid pathfinding (A; engine NavMesh is C here, P1, M)**
- **Game code:** `Dungeon/Nav.cs` (356):
  - 0.5 m walkable mask with 0.3 m inflation :34-61, static obstacle stamping :64-75;
  - ref-counted door blockers `SetBlockedD` :167-180;
  - A* :221-326: hand-rolled float binary heap (:184-219), 8-way with no corner cutting, weighted octile, generation stamps, `maxNodes` budget, **best-effort partial path**;
  - string pulling over a supercover DDA LOS :301-355;
  - `NearestWalkableD` :116-136, `RandomWalkableD` :142-163.
- **What the engine has:** `NavMesh`/`NavMeshBuilder` (`engine: Navigation/NavMesh.cs:171`, `NavMeshBuilder.cs:92`). It is baked from physics colliders, uses `PriorityQueue` (:307), and has no carving, no partial paths, no random point and no grid input (AGENTS.md:2443).
- **Proposal:** `Navigation.GridNav`: `FromMask`, `StampObstacle`, ref-counted `SetBlocked`, `FindPath(GridPathOptions{Diagonal, NoCornerCut, HeuristicWeight, MaxNodes, Partial, Smooth, Float32G})`, `LineClear`, `NearestWalkable`, `RandomWalkable(rng)`, `Reachable`. It needs a deterministic TS-order heap.
- **Duplicates:** `NovaRoma/Game/Nav.cs` (222), `Netherreign/Kernel/Path.cs` (236), `Delvehold/Kernel/Path.cs` (173). All four port the same TS heritage.

**43. AI steering and path following (C, P2, M)**
- **Game code:**
  - `Monster.cs:379-438`: repath timer, waypoint pop at 0.45 m, direct-LOS shortcut, facing-aligned speed, separation, turn rate.
  - `Rival.cs:166-211`: a near copy inside the same game.
- **Engine today:** `NavAgent` (`engine: Navigation/NavAgent.cs:22`) is bound to `NavMesh` and to its own mover.
- **Proposal:** `Steering.PathFollower(IPathProvider)`, `Steering.Separation`, `MathX.TurnTowards`, `NavAgent` with `IPathProvider`/`IMover`.
- **Duplicates:** `NovaRoma/Game/Creature.cs` `MoveTo`, `Citizens.cs`.

**44. AI perception (A, P2, M)**
- **Game code:**
  - `Monster.cs:156-207, 452-457`: visibility multipliers, sight cone + LOS, scoring, throttled sensing.
  - `Rival.cs:213-255`: a parallel copy.
  - `Raid.cs:503-537`: noise by hearing, group alert, lose aggro.
- **Engine today:** none.
- **Proposal:** `AI.Perception` (`Sensor`, `PerceptionWorld.EmitNoise/Query`, group alert).

### Procedural generation

**45. `Grid2D` and grid algorithms (A, P1, M)**
- **Game code (about 230 generic lines spread over the dungeon modules):**
  - `CellGrid.cs:22-67` (index, inside, out-of-bounds default, centres, wall neighbours) and the `Core.cs:26-31` direction tables.
  - Flood fills / connected components with bounds: `Arch.cs:616-640`, `Dressing.cs:296-315`, `Gen.cs:241-262`.
  - Multi-source BFS distance transform: `Gen.cs:264-291`.
  - Min-propagation BFS: `Dungeons.cs:883-911`.
  - NaN dilation: `Cave.cs:62-83`.
  - Chebyshev dilation: `Dressing.cs:241-252`.
  - Run scans: `Arch.cs:364-391`, `Dressing.cs:811-849`.
- **Engine today:** none (`Graphics/TileMap.cs` is a sprite renderer).
- **Proposal:** `BdvEngine.Grids` (`Grid2D<T>`, `GridDir`, `GridAlgo.*`). The uses here are order-independent, so the parity risk is low.
- **Duplicates:** `Netherreign/World/Gen/Grid.cs` (284: chamfer DT, CC labels), `NovaRoma/World/Gen/Fields.cs:61`, `Delvehold/Sim/Colony/Ctx.cs:367`, `Netherreign/Kernel/Path.cs`.

**46. Grid generators (A, P2, M)**
- **Game code:** `Templates/Gen.cs`:
  - `MazeMap` :30-93 (backtracker + loops + chambers);
  - `CaveMap` :125-239 (blobs, drunkard tunnels, CA smoothing, passage widening);
  - `LakeMap` :405-436.
  - All hard-coded to N = 24.
- **Proposal:** `Procgen.GridGen` on `Grid2D<bool>` with a `Func<double>` rng. A parity port migrates only if the RNG draw order matches exactly.
- **Duplicates:** `Netherreign/World/Gen/Mountains.cs:128` (cellular caverns).

**47. Connectivity-preserving placement guard (A, P2, S–M)**
- **Game code:** two implementations of the same idea in this game: `Templates/Gen.cs:293-400` (char map) and `Dressing.cs:126-238` (cell grid). Each places a solid item, recomputes 2×2-agent reachability between doorways and chests, and reverts if the placement cuts anything off.
- **Proposal:** `Procgen.ReachabilityGuard(...).TryCommit(apply, revert, accept)`.

**48. Template stamping with transforms (C, P3, S)**
- **Game code:** `CellGrid.cs:69-111`: `Xform` (mirror, then r clockwise turns), `XformSide`, `StampTemplate` from a char legend.
- **What the engine has:** `PrefabSpawner` (`engine: Prefabs/PrefabSpawner.cs:23-44`) has rotation only (no mirror, no in-footprint rotation), and `PrefabLoader` decodes PNG palettes only.
- **Proposal:** `PrefabTransform`, `Prefab.FromAscii`.

**49. Layout graph helpers (A, P3, S)**
- **Game code:** `Layout.cs:79-103` (shuffled Kruskal with union-find excluding the boss, plus ~30 % loops), `:46-77` (weighted pick, farthest-point starts), `Dungeons.cs:487-551, 834-839`.
- **Proposal:** `Procgen.Graphs.UnionFind/RandomSpanningTree/AddLoops`, `Spread.PickFarthest`.
- **Duplicates:** `Delvehold/Sim/Expedition/Layout.cs:225` (same intent).

**50. Architectural geometry primitives (C, P3, M)**
- **Game code:** `Shapes.cs:15-52` `ArchCurve` (pointed/round/segmental with normals), `Arch.cs:91-113` `MitreStrip`, `Shapes.cs:78-96` `OBox`, `Arch.cs:484-606, 665-740`.
- **What the engine has:** `engine: Geometry/Shape.cs:74` `AbsArc`, `Extrude(..., extrudePath)`, Tube/Lathe. No arch-profile generator, no mitred sweep, no face-skip box.
- **Proposal:** `Shape.Arch`, `Geometry.SweepProfile`, `Geometry.Box(min, max, Faces)`.
- **Duplicates:** `NovaRoma/Dungeon/Arch.cs` (482), `NovaRoma/Dungeon/Geo.cs:39`.

**51. Grid-to-mesh (A, P2, M)**
- **Game code:**
  - `Cave.cs:16-94` `CaveField`: per-corner floor/ceiling heights + dilation.
  - `:128-164`: masked heightfield surface.
  - `:166-254`: displaced boundary wall strips.
  - `Arch.cs:133-164`: corner-occupancy AO tables.
- **Engine today:** `HeightmapTerrain` covers full rectangles only, and `Geometry.BakeAO` is BVH ray AO.
- **Proposal:** `Geometry.GridMesher` (`CornerField`, `HeightSurface`, `BoundaryWalls`, `CornerAO`).

### Audio

**52. Sound-event bank, voice policy, loop virtualisation (C, P1, M–L)**
- **Game code:** `Audio/AudioSystem.cs`, about 520 generic lines of 635:
  - JSON recipe metadata :31-58; never the same take twice :241-249;
  - per-name caps across takes and a global cap of 40 with a priority × volume × attenuation × remaining-life steal score :349-454;
  - flood guard: 2nd hit within 35 ms at 70 %, 3rd dropped;
  - nearest-N real loops at 10 Hz :129-162, :508-538, with two layered takes at ×0.72;
  - reaping and deferred unloads :540-579; x² slider curve :263-271; `MuteForThisRun` :186-193.
  - `EditorExt/DarkerBelowSoundHall.cs` (484) adapts it to the engine Sound Hall and re-implements the internal pan law (`PanAt` :294-320, `Spatial` :275-292).
- **What the engine has:**
  - `MaxVoices`, priority, `StealPolicy`, virtual loops (`engine: Audio/AudioManager.cs:467-483, 1690-1716`).
  - Variation groups for in-memory `Sound`s only (:879).
  - `ConfigureClip` per take, not per group, with hard drops (:951-956).
  - The pan law is internal (`AudioPanLaw.cs:27`).
- **Proposal:**
  - `SoundBank.LoadJson` / `AudioManager.Define(name, SoundEventDef)` with group caps, a graduated flood guard, nearest-N loop caps, layered loop takes and a remaining-life steal term;
  - a perceptual bus curve and engine-level mute for `--shot`;
  - a built-in `RecipeSoundHallSource` and public pan-law maths.
- **Duplicates:** `NovaRoma/Audio/AudioSystem.cs` (799, "adapted from the Darker Below C# port"), `Netherreign/Audio/NetherAudio.cs` (679), `Delvehold/Audio/Index.cs` (963). Sound Hall adapters total about 1.96k lines across the four games.

**53. Spatial mix extras (C, P2, S)**
- **Game code:** `AudioSystem.cs:63-80` (inverse attenuation + far-fade over the last 30 % of max distance), `:456-500` (send ∝ √(inverse gain) × fade, re-applied as the listener moves), `:82-92, 283-301, 559-572` (reverb presets from TS IR specs, kind crossfade).
- **What the engine has:** `Spatial.GainAt` with None/Inverse/Linear (`engine: Audio/AudioSpatial.cs:9-90`); Inverse never reaches 0, so it hard-cuts. Reverb send is constant per play; `SetReverb` is instant.
- **Proposal:** `AudioFalloff.InverseFade`, `Spatial.ReverbSendByDistance`, `SetReverb(preset, mix, fadeSeconds)`, `ReverbZone`.
- **Duplicates:** NovaRoma `AudioSystem.cs:99-110` (identical `InvAtt`/`FarFade`).

### Input, dev tooling, persistence

**54. Input layer (C, P1, M)**
- **Game code:** `Game/GameInput.cs` (177): DOM code map ("KeyW", "Digit3", "Mouse0") :20-30, virtual input + `Tap/AddLook/AddWheel` :57-62, `Poll` with sub-frame taps :65-107, `RequestLock/ExitLock/OnLockLost/Headless` :130-144.
- **What the engine has:** the `Input` action map with `ActionPress` (`engine: Project/Input.cs:101, :199`). The DOM-code table is internal (`Dom/Input/KeyNames.cs:5`). Raw injection is internal and moves only the cursor (`Input/InputManager.cs:230`). There is no simulated lock for headless runs.
- **Proposal:** DOM codes in bindings, public `KeyCodes`, public `Inject` + `InjectMouseDelta/Wheel`, `SimulateCursorLock`, `CursorLockLost`.
- **Duplicates:** `NovaRoma/Game/GameInput.cs` (same design); a Delvehold key map in `Kernel/Game.cs`.

**55. Dev-view framework and viewer harness (C, P1, S–M)**
- **Game code:**
  - `Core/DevView.cs` (112): `Screen`, `DevArgs`, `DevViewAttribute`, `DevView` with `DungeonLook/StudioLook`, `DevViewHost`.
  - `Program.cs` (47): `--views/--view/--size/--shot/--frames`. It uses `Environment.GetCommandLineArgs()`, not `Dev.LiveHosting.CommandLineArgs()`.
  - `Game/DevViews.cs:42-56` `DebugOverlay`.
  - Viewer harness bits: `Vfx/VfxViews.cs:15-155` (`--at` freeze, 3D labels, flash emulation), `Props/PropsViews.cs:10-116` (TS light rigs, framing), `Props/ItemsViews.cs:208-274` (contact sheets).
  - `Audio/AudioViews.cs:29-80`: a sound board that duplicates the engine Sound Hall (B).
- **What the engine has:** `Editor/DevViews/DevViewCatalog.cs` is internal and matches the attribute **by name** (:69). `ProjectArgs` (`Project/Project.cs:160`) is filled only by `ProjectRunner`. There is no game-viewport static.
- **Proposal:** `BdvEngine.Dev.DevView` + `[DevView]` + `DevViews.RunOrGame(argv, game)`, `Freeze(at)`, `Label3D`, light-rig presets, `Snapshot.ContactSheet`, `Game.Current/Viewport`.
- **Duplicates:** `NovaRoma/Core/DevView.cs` (237), `Netherreign/Core/DevView.cs` (277), `Delvehold/Viewer/ViewerHost.cs` (282). `Program.cs` is near-identical across three games.

**56. Gate / self-test harness (A, P1, M)**
- **Game code:**
  - `Game/SelfTest.cs:25-71`: sections, checks, near, JSON reference compare.
  - `Game/DevViews.cs:145-231`: `IEnumerable<float>` coroutine scenarios in game seconds, `Hold/Cross` input timelines, per-frame timing, `--exit` codes.
  - `Dungeon/Views/DungeonSelfTest.cs:57-76, 279-285`: categorised checker, base64 typed-array TS dumps.
  - `DungeonViews.cs:180-240`: p50/p99/worst, draw calls.
  - `Ui/Dev/FlowView.cs` (384) and `Ui/Dev/SelfTest.cs:239-310`: scripted UI clicks and drags through `UiInput` injection, plus `MockBridge`.
- **What the engine has:** only out-of-process `tools/GateKit` and `--fixed-dt/--exit-after` (`engine: Core/Engine.cs:142-150`). The editor recognises PASS/FAIL views by description text only.
- **Proposal:** `Dev.Gate`, `Scenario` + `Wait.*`, `InputScript`, `ReferenceJson.Compare`, `Dev.FrameStats`, `Gui.Testing.UiDriver { Click(selector), Drag(a, b), Hover, WaitFrames }`.
- **Duplicates:** NovaRoma `Game/SelfTests.cs` (561) and `SelfTestDeterminism.cs`; Netherreign `GameSelfTests.cs`, `KernelSelfTest.cs` (750), `GamePlayTest.cs`; Delvehold `Kernel/SelfTests.cs`. An ad-hoc `Check(bool…)` appears in 8/11/9 files of DB/NR/NetR.

**57. Save/profile persistence (C, P2, S)**
- **Game code:** `Game/Profile.cs:19-67`: app-data path, `PathOverride` for tests, tolerant versioned load, atomic tmp+move write, camelCase options.
- **What the engine has:** `engine: Save/SaveManager.cs:14-46`, with fixed private JSON options, a fixed `Saves/<slot>.json` layout, a `Load` that throws on corrupt JSON, and no version hook.
- **Proposal:** `JsonOptions`, `RootOverride`, `TryLoad`, version/migrate.
- **Risk:** a changed path orphans existing profiles unless they are migrated.
- **Duplicates:** NovaRoma `SaveStore.cs`, Netherreign and Delvehold `Kernel/Save.cs`.

### UI

**58. DOM/CSS layer on `Gui.Box` → migrate to `BdvEngine.Dom` (B, P1, L)**
- **Game code (about 2.0k lines):**
  - `Ui/Core/Dom.cs:14-338` `El : Box`: tag, classes, custom properties, inline CSS, data attributes, `hidden`, pseudo elements, sized background layers, per-side borders, animation offsets.
  - `:409-509`: `h()/t()` builders.
  - `Ui/Core/Dss.cs` (1185), a CSS engine:
    - parsing `AddCss` :64; selectors :139; matching :225-279; restyle :282; `::before/::after` :401;
    - values: `var()` :965-998, `color-mix()` :1015, `calc/min/max` :1050-1127, `u` units :61, absolute insets → anchors :885.
  - `Ui/Core/Ctx.cs:283-298` `Anim`: the TS CSS has 33 `@keyframes`, all hand-emulated with tweens.
  - `Ui/Styles/Theme.cs` token parsing by regex.
- **What the engine has:** `engine: Dom/**` (17.4k lines): `var()` (`Css/StyleEngine.cs:492`), `calc` (`Css/Values.cs:159`), `color-mix` (:523), `::before/::after` (`Css/Selectors.cs:237`, `StyleEngine.cs:311`), `@keyframes` and transitions (`Css/Animations.cs`), repeating and conic gradients, `font-variant-caps`, inline SVG. Delvehold's UI already runs on it.
- **C for `Gui`:** `UiStyleSheet` still lacks all of the above, which is why the port built Dss.
- **Migration:**
  - Load `Css.Generated.cs` verbatim as a stylesheet; `h()` → `document.createElement`.
  - Inventory drag and drop (built on Gui `DragDrop`/`IDropTarget`) moves to DOM pointer events.
  - Custom-painted HUD widgets (`El.Paint`) need a DOM canvas or custom-paint hook.
  - Risk: every screen's pixel parity must be re-validated, and the `Theme.Fixes` sheet should mostly disappear.
- **Duplicates:** `Netherreign/Ui/Core/{El 874, Css 391, Html 334, Dom 149, UiRoot 263}` and `NovaRoma/Ui/Core/{El 1059, Css 250, Dom 123}`: three independent DOM-over-Gui layers, about 5.4k lines in total.

**59. CSS background rasteriser (B; C for Gui, P2, S)**
- **Game code:** `Ui/Core/Grad.cs` (311): layered linear/radial/repeating gradients with arbitrary stops, composited premultiplied into cached textures.
- **What the engine has:** Gui `Paint` is limited to 2–3 stops and one layer (`engine: Gui/Style/Paint.cs:6`, `CssParser.cs:22-24`). `Dom` handles the full syntax.
- **Migration:** goes away with #58.

**60. SVG rasteriser (C, P1, M)**
- **Game code:** `Ui/Core/Svg.cs` (869):
  - parser :74; path flattening incl. arcs :268-423; transforms :190;
  - stroke joins and caps :675, dashes :705, linear/radial gradient defs :135, :813;
  - per-class part styles (`HudClasses` :41);
  - a 5-sub-scanline AA rasteriser with a cached mipmapped texture (`Get` :50, `Rasterize` :473).
  - Fed by the `Art.cs` (238) and `Hud/Glyphs.cs` (209) markup tables, 18 call sites.
- **What the engine has:** `engine: Dom/Paint/SvgRaster.cs` (344) renders SVG through Canvas2D, but it is `internal`, skips `<defs>` and gradients (`url()` fills are dropped at :295/:301, defs at :172), and has no class styles. `Canvas2D` can parse SVG path strings (`Graphics/Canvas/Raster/SvgPath.cs`).
- **Proposal:** public `Svg.Parse(markup).Rasterize(w, h, viewBox, currentColor)` → `RgbaImage/Texture` (cached), with gradient fills, defs and class styles. Every web-UI port has inline SVG icons.
- **Duplicates:** Netherreign `Ui/Core/Html.cs` skips inline SVG content and uses glyph keys instead.

**61. Gradient text (C, P3, S)**
- **Game code:** `Ui/Core/Widgets.cs:12` `GradText` (multi-stop vertical gradient text as clip strips + drop-shadow layers).
- **Engine today:** `Dom` parses `background-clip: text` (`engine: Dom/Css/StyleCompute.cs:905`) but `Painter.cs:485-515` never paints the text clip. Gui has nothing.
- **Proposal:** implement it in the Dom painter, and add `TextStyle.Fill = Paint` for Gui.

**62. Small caps (B for Dom, C for Gui, P3, S)**
- **Game code:** `Ui/Core/Dom.cs:340-408` `SmallCapsText` (Cinzel-style capitals at 80 %).
- **What the engine has:** Dom has `font-variant-caps` (`engine: Dom/Css/ComputedStyle.cs:117`). Gui text does not.

**63. Engine game widgets are not reskinnable (C, P2, M)**
- **What the game re-implemented to match the TS look:**
  - `Ui/Hud/Top.cs`: `Compass` :9 (vs `CompassStrip`), `BossBar` :180, `LineList/KillFeed/HudToasts` :255-313 (vs `KillFeed`/`ToastQueue`), `HudBigMessage` :314 (vs `BigMessage`).
  - `Hud/Vitals.cs`: `HealthBar` with lagging ghost and heal flash :10 (vs `ResourceBar`), `StatusRow` :146 (vs `SkillSlot{Small, Debuff}`).
  - `Hud/Center.cs`: `DamageNumbers` :128 (vs `FloatingNumbers`), `ChannelBar` :329 (vs `ResourceBar.Cast`).
  - `Ui/Core/Ctx.cs`: `Toasts` :126, `Modals` :187 (vs `ToastQueue`, `Modal`).
- **Engine today:** those widgets (`engine: Gui/Game/Feedback.cs`, `Overlays.cs`, `ResourceBar.cs`, `CompassStrip.cs`, `SkillSlot.cs`) each have one baked look.
- **Proposal:** per-part CSS classes or draw delegates so a port can reskin them instead of rewriting them.

**64. Missing FPS/RPG HUD widgets (A, P2, M)**
- **Game code:**
  - `Ui/Hud/Center.cs`:
    - `Crosshair` :11 (melee dot, bow chevrons, crossbow reticle, spell sigil, charge ring);
    - `DamageDirection` :197 (pooled arcs toward the damage source relative to camera yaw);
    - `InteractPromptView` :246 (keycap, hold-progress ring, disabled reason);
    - `SpellWheel` :371 (radial menu).
  - `Hud/Top.cs:84` `CircleTimer`.
- **Engine today:** none.
- **Proposal:** `Gui.Game.Crosshair`, `DamageIndicator`, `InteractPrompt`, `RadialMenu`, `RingTimer`.

**65. Headless grid inventory and move planner (C, P2, M)**
- **Game code:**
  - `Game/Inventory.cs` (about 140 generic lines): `CanPlace`, `FindSpot`, stack merge, `Consume`, atomic `SortGrid`. Used headlessly by AI rivals and loot.
  - `Ui/Inv/Moves.cs` (588): the `Loc/Drag/Plan` model (ok/reason/kind move|merge|swap|equip|buy|sell|drop); the equip/shop rules in it are D.
  - `Dnd.cs` (238, plan per frame on top of engine `DragDrop`), `Controller.cs` (272, quick-move across containers).
- **What the engine has:** the logic lives inside the widget `engine: Gui/Game/InventoryGrid.cs:25` (`Fits` :115, `FindFreeSpot` :192, `TryAdd` :203). There is no headless model, no consume, no auto-sort and no rules/plan hook.
- **Proposal:** `Gameplay.GridInventory<T>` + `IMoveRules → MovePlan`, with `InventoryGrid` binding to it.

**66. UI sound delegation (A, P3, S)**
- **Game code:** `Ui/Core/Ctx.cs:59-123` `Sfx`: click and hover sounds by tag or `data-snd`, with 35 ms and 70/400 ms throttles.
- **Proposal:** `Root.Sounds { Click, Hover, Open, Close, Error, ThrottleMs }`.

**67. Number and time formatting (A, P3, S)**
- **Game code:** `Ui/Core/Dom.cs:424-455` (`FmtInt/FmtPct/FmtDuration/FmtCountdown/Roman`) and `Ui/Hud/HudCommon.cs:8-56` (clock/secs + change keys that avoid per-frame strings).
- **Proposal:** `Text.Fmt`.

**68. Rotated UI images (C, P3, S)**
- **Game code:** `Ui/Hud/HudCommon.cs:91-143` `RotIcons` rotates icon pixels 45° on the CPU.
- **Engine today:** `UiDraw.Image` has no rotation (`engine: Gui/Render/UiDraw.cs:270`; `Box` has it at :206).

**69. Web-font substitution (C, P3, S)**
- **Game code:** `Ui/Styles/Theme.cs:38-70` maps Cinzel/Crimson Text to Palatino and to Hoefler Text loaded from a hard-coded macOS path.
- **Proposal:** a `Fonts` CSS-family fallback table plus bundled open fonts, or a documented atlas-export recipe (the engine already loads Chrome coverage atlases).

### Misc

**70. Small duplicated helpers (B + A, P3, S)**
- **Geometry (B):** `Vfx/VfxGl.cs:99-183` `Plane/Sphere/OpenCylinder`, `PropFx.cs:254-272`, `PropsViews.cs:63-88` → `Geometry.Plane/Circle/Sphere/Cylinder(openEnded)` (`engine: Geometry/Geometry.Generators.cs:129-377`).
- **Subtree bounds (B):** `ItemIcons.Bounds` and `ItemsViews.Box` → promote `Editor.Picking.SubtreeBounds` (`engine: Editor/Picking.cs:256`) to `SimObject.ComputeWorldBounds()`.
- **Easing and side data (B):** `Props.cs:232-239` → `MathX.Approach`; the `PropData` component (`Props.cs:10-34`) → `SimObject.SetMeta`.
- **Image decode (B):** StbImageSharp → `RgbaImage.Load`.
- **Random/quaternion helpers (A):** `VfxShared.cs:50-102` `RandDir/ConeDir/PerpBasis/FromUnitVectors`. Add `MathX.FromUnitVectors/OrthonormalBasis` and `SeededRng.OnSphere/InCone`. Identical copies exist in `NovaRoma/Vfx/VfxShared.cs`.

## 3. Legitimately game-specific (D, aggregate, ≈31k lines)

- **Contracts and data:**
  - `Contracts/Types.cs` 944, `Interfaces.cs` ≈350, `Data/GameData.cs` 121;
  - `Ui/Styles/Css.Generated.cs` 1,910 (ported TS CSS text);
  - `Ui/Core/Art.cs` + `Hud/Glyphs.cs` markup tables ≈450.
- **Game rules:**
  - `Game/Raid.cs` ≈1,450 of 1,578: circle, portals, chests/locks/traps/shrines, loot, deaths, auras, HUD fill.
  - `Game/Player.cs` ≈1,100: weapons, combos, spells, skills, consumables, perks.
  - `Monster.cs` ≈500, `Rival.cs` ≈490: state machines, attacks, loadouts.
  - `Stats.cs` ≈340, `Loot.cs` 241, `Economy.cs` 90, `Profile.cs` ≈165, `GameApp.cs` ≈330, `Lobby.cs` ≈285, `Combat.ApplyDamage`.
- **Dungeon content and rules:** `Dungeons.cs` ≈900, `Dressing.cs` ≈700, `Arch.cs` ≈550, `PropPlacer.cs` 266, `Shapes.Detail` ≈110, `Layout.cs` ≈60, `CellGrid` semantics ≈45, `Cave` styles ≈40, `Templates/TemplateDef.cs` 119, `ThemeTemplates.cs` 210.
- **Characters and creatures:**
  - `Humanoid.cs` ≈440: grips, sockets, held items, armour region hiding, death variants.
  - `Kinds.cs` ≈190, `Fp/FpRig.cs` ≈950: stances, block, cast, attacks, consumables, bow/crossbow.
  - `FpData/FpBody` poses, `ItemInfo`, `BodyAsset`, `Models`, `Placeholders`, `Anim/Library` tables.
  - Creature species pose code ≈2,400: Spider, Bat, Hound, Skull, Wraith, Mimic.
- **VFX, props, items and audio content:**
  - `Effects.cs` recipes ≈440, `Auras.cs` ≈450, projectile kinds ≈300, `CircleWall.cs` 84.
  - `Props.cs` ≈480, `ItemModels.cs` ≈330, icon pose tables ≈100, theme→reverb constants.
- **UI screens:** `Lobby/*` (Play, ClassTab, Merchants, Character), `Screens/*` (Menu, Select, Overlays, Raid inventory), `Hud/ActionBar.cs`, `Hud/Map.cs` parchment art (its dashed-line and noise helpers could use `Canvas2D`), `Inv/Tooltip.cs` item cards, `Logic/Rules.cs`.
- **Views and TS-parity tests:** galleries and self-tests in every module (≈3k lines), apart from the harness parts counted in #55/#56.

## 4. Cross-game duplicates

`diff` line counts below exclude nothing. Two lines means only the namespace differs.

| Darker Below | NovaRoma | Netherreign | Delvehold | Relation |
|---|---|---|---|---|
| `Core/Rng.cs` 181 | `Core/Rng.cs` (2) | `Core/Rng.cs` (2) | `Core/Rng.cs` (camelCase rewrite) | identical ×3 |
| `Core/Three.cs` 122 | `Core/Three.cs` (2) | `Core/Three.cs` (2) | — | identical ×3 |
| `Core/Hex.cs` 40 | `Core/Hex.cs` (2) | `Core/Hex.cs` (2) | — | identical ×3 |
| `Core/Assets.cs` 276 | 281 (19) | 281 (19) | — | near-identical ×3 (same 8-bit colour bug) |
| `Contracts/Interfaces.cs` `Ids` | identical | identical | — | identical ×3 |
| `Core/DevView.cs` 112, `Program.cs` 47, `Core/SmokeView.cs` 71 | DevView 237, Program (13), SmokeView 60 | DevView 277, Program (17), SmokeView 60 | `Viewer/ViewerHost.cs` 282 | same framework ×3, 4th different |
| `Characters/Anim/Tq.cs` 112, `Ik.cs` 82 | same paths (2 each) | — | — | identical |
| `Characters/Anim/Animator.cs` 930, `Clip.cs` 359, `Library.cs` 106 | 986 (390), 389 (104), 119 (71) | own `Characters/Anim.cs` 796 | own `Models/Characters/Anim.cs` 885 | fork in NovaRoma; same pattern in all 4, none uses the engine `Animator` |
| `Characters/Crumble.cs` 212 | 297 (129) | `Vfx/Chunks.cs` | — | fork |
| `Characters/CharMats.cs` 340 | 318 (388, evolved: RimHook, `Own()`) | `Monsters/MonsterMats.cs` 174 | — | same capability |
| cape springs (`Kinds.cs`, `Armor.cs`) | `HumanoidModel.cs` `CapeSim` | — | — | same pattern |
| `Creatures/Legs.cs` 252 | 193 (99; Gait 22) + `Bosses/BossIk.cs` 236 | — | — | 3 copies |
| `Creatures/CreatureBase.cs` 640 (ActionPlayer, MatBank, Fx) | 618 (376) + `Bosses/BossKit.cs` | — | — | fork + third copy |
| skin rebinding (`Humanoid/Armor/FpBody`) | `Rig.cs`, `CrAsset.cs`, `BossBase.cs` | `BeastAsset`, `FiendTemplate/View`, `MonsterDef/View` | — | 14 files |
| `Game/LightPool.cs` 191 | 185 (40) | `Vfx/LightFx.cs` | `Vfx/Flashes.cs`, `Gfx/Lights.cs` | near-identical ×2, same capability ×4 |
| `Game/GameInput.cs` 177 | 127 (same design) | — | `Kernel/Game.cs` key map | similar |
| `Game/Js.cs` 87, `Dungeon/Core.cs` JsMath | `Game/Js.cs` 64, `World/Gen/Grid.cs:60-90` | `Kernel/JsMath.cs`, `World/Gen/JsMath.cs`, `Village/VilJs.cs`, `Core/JsSort.cs` | `Kernel/Js.cs` 134 | 9 JS-compat files; engine `JsMath` covers most |
| `Dungeon/Batch.cs` `TGeo`, `Core.cs` `Mat4d` | `Structures/Kit/TGeo.cs` 235, `KMath.cs` | `Characters/ThreeGeo.cs` | (uses engine `BufferGeometry`) | similar |
| `Dungeon/Nav.cs` 356 | `Game/Nav.cs` 222 | `Kernel/Path.cs` 236 | `Kernel/Path.cs` 173 | grid A* ×4 |
| `Dungeon/Collision.cs` 391 | `Game/Physics.cs` 202 | — | — | similar |
| `Dungeon/Batch.cs` `Batch/BatchSet` | `Dungeon/Geo.cs`, `Structures/Kit/Kit.cs` | — | `Models/*/Kit.cs` | merge-by-material ×3 |
| grid algorithms (#45) | `World/Gen/Fields.cs` | `World/Gen/Grid.cs` 284 | `Sim/Colony/Ctx.cs` | ×4 |
| `Dungeon/Arch.cs` primitives | `Dungeon/Arch.cs` 482, `Dungeon/Geo.cs` | — | `Models/Dungeon/Shapes.cs` | similar |
| `Vfx/VfxGl.cs` 237 + `VfxShared.cs` 232 | 337 (222) + 166 | 215 (240) + 150 | `Vfx/Shared.cs` | private VFX GL stack ×3 (forked from Darker Below) |
| `Vfx/Particles.cs` 304 | 409 (185) | 339 (257) | 354 (Three-layer rewrite) | ×4 |
| `Vfx/Bolts.cs` 238 | 240 (**14**) | `Vfx/Ribbons.cs` | — | near-identical |
| `Vfx/Trails.cs` 237 | 220 (**51**) | `Vfx/Ribbons.cs` | — | near-identical |
| `Vfx/Decals.cs` 220 | 224 (**54**) | — | 317 | near-identical |
| `Vfx/Rings.cs`, `Fire.cs`, `AmbientMotes.cs`, `Projectiles.cs`, `Effects.cs`/`VfxSystem.cs` | `Rings` (104), `Fire` (516), `Weather`, `Projectiles` (497), `Effects`/`Vfx.cs` | `Fire` (412), `Weather`, `Projectiles` (668), `Vfx.cs`/`FxSpells*` | `Telegraph`, `Fire` (396), `Projectiles` (710), `Index.cs` | same capabilities ×3–4 |
| `Audio/AudioSystem.cs` 635 | 799 (312) | `Audio/NetherAudio.cs` 679 | `Audio/Index.cs` 963 | same feature list ×4 |
| `EditorExt/DarkerBelowSoundHall.cs` 484 | 509 | 661 | 306 | adapters ≈1.96k lines ×4 |
| `Audio/AudioViews.cs`, `Vfx/VfxViews.cs` | 290 (246), 535 (874) | 604, 464 | `AudioView.cs`, `VfxView.cs` | dev views ×4 |
| `Ui/Core/Dom.cs` + `Dss.cs` (El/CSS ≈2.0k) | `Ui/Core/El.cs` 1059, `Css.cs` 250, `Dom.cs` 123 | `Ui/Core/El.cs` 874, `Css.cs` 391, `Html.cs` 334, `Dom.cs` 149, `UiRoot.cs` 263 | uses engine `BdvEngine.Dom` | DOM-over-Gui ×3 (≈5.4k lines) |
| Self-test harness (#56) | `Game/SelfTests.cs` 561, `SelfTestDeterminism.cs` | `GameSelfTests.cs`, `KernelSelfTest.cs` 750, `GamePlayTest.cs` | `Kernel/SelfTests.cs` | ×4 |
| `Game/Profile.cs` save I/O | `Game/SaveStore.cs` | `Kernel/Save.cs` | `Kernel/Save.cs` | ×4 |
| three look rigs (#13) | `Core/DevView.cs` `Look.Viewer`, `World/Env.cs` | `Core/DevView.cs` `Look.Battlemap` | — | ≈48 "ambient /π" lines |
| `PropFx.SetMaterial/Pin` | `Settlement/SpAssets.cs:184` | `Landmarks/LandmarkMats.cs:86` | — | ×3 |
| `Game/Projectiles.cs` 232 | `Game/Projectiles.cs` 146 | — | `Vfx/Projectiles.cs` | same purpose |
| camera shake | `Game/GameApp.cs:234` | — | — | ×2 |

## 5. Suggested order

1. **Foundations (S each, removes three identical copies at once):** #1 RNG, #2 ThreeMath, #3 colours (and fix the 8-bit bug), #6 ids, #4 JS numbers.
   Then #7 model library and #8 material clone/swap. Together these delete about 1k lines in each of three games.
2. **Rendering plumbing that unblocks the VFX and creature migrations:**
   - #10 (premultiplied preset, shared programs, stock hooks) and #11 (dynamic mesh / custom draw / overlay lanes);
   - then #18 particle pool, #19–#21 trails/ribbons/decals (ports of near-identical code), #9 per-instance material effects and #12 light pool.
3. **#58: move the UI to `BdvEngine.Dom`** (with #60 SVG and #61 text clip in the engine). This is the largest single deletion, about 2k lines here and 5.4k across three games.
4. **Animation:** #29 point IK, then #28 biped gait, #30 leg gait, #31 channel player, #32 clip format, #33 secondary motion. Lift the NovaRoma/Darker Below code and keep its TS-trace gates.
5. **Gameplay and tooling:**
   - #42, #36 and #45 (grids, nav, collision);
   - #14 static batching, #52 sound bank, #54 input;
   - #55 and #56 dev views and gates.
   The rest as needed.

# Engine gap and performance plan (2026-10-05)

This merges four audits of the C# ports:

- [Netherreign-engine-gaps.md](Netherreign-engine-gaps.md): 82 findings; ~15k of 83.5k lines are generic engine code.
- [NovaRoma-engine-gaps.md](NovaRoma-engine-gaps.md): 82 findings; ~18k of 61k lines.
- [DarkerBelow-engine-gaps.md](DarkerBelow-engine-gaps.md): 70 findings; ~20k of 51k lines.
- [performance.md](performance.md): C# vs three.js, measured uncapped, with C# and TS runs interleaved. The scripts are in `perf-kit/`.

Buckets used in the audits: **A**, the engine has no equivalent; **B**, the engine has it now (migrate);
**C**, the engine has it but not enough. Altogether about 53k of the three ports' 196k lines are generic engine-level code.

## Why the ports re-implemented the engine

- The port briefs said "never edit the engine, work around it in your folder". So every agent built what it was missing
  inside its own game, often by copying another port. Several engine features that exist now went unused by every port
  because they arrived after the code was written:
  - the animation stack: `Animator`, `ClipBuilder`, `IK`, `JointMask`;
  - `SurfaceHook`;
  - `Material.CustomBlend`;
  - `BdvEngine.Dom`.
- **New rule for ports and games:** request the engine feature, or add it to the engine. Never fork it into the game.

## Bugs found by the audits (fix first)

| # | Where | Bug | Status |
|---|---|---|---|
| 1 | engine `PostFxSettings.Layout` | Pixel-art pixel size used banker's rounding (2.5 → 2). NovaRoma at 1600×900 shaded 2.25× the art pixels; C# ran 2× slower than TS. | **fixed** |
| 2 | DarkerBelow `LightPool` | 24 light slots against TS's 12, so the crypts were GPU-bound. | **fixed** (12) |
| 3 | all three ports, `Core/Assets.cs` / `Hex.LinearColor` | Linear material and light colours packed into 8-bit `Color`: dark albedos lose up to ~25%. | open: needs the float colour path in the MatDesc loader |
| 4 | engine `u_time` | Wall clock; ignores `--fixed-dt` and editor pause. | open |
| 5 | engine `Gui.Context.WorldToUi` | Ignores PixelArt framing, so floating numbers sit off. | open |
| 6 | engine light selection | Centres on the camera position, ~120 m back in pixel-art mode. | open |
| 7 | engine `BdvEngine.Dom` | Parses `background-clip: text` but never paints it. | open |
| 8 | Netherreign `Kernel/JsMath.Round`, DarkerBelow `Js.Round` | Not V8-exact. | open (parity-sensitive: re-run the replays) |
| 9 | NovaRoma `GameApp.cs:1049` | Build snap uses banker's rounding; TS uses `Math.round`. | open |
| 10 | DarkerBelow `Raid.Delay` | Runs on wall time, not the game clock. | open |
| 11 | Netherreign | Ice/stone shells skip skinned targets; static-batch normals wrong under non-uniform scale; music intro and loop not started with `StartTogether`. | open |

## Performance (performance.md)

| Game | Frame time, C# vs TS | CPU per frame, all processes | Load |
|---|---|---|---|
| Netherreign | 11.0 vs 17.1 ms (1.56×) | 16 vs 48 ms | 3.0 vs 4.6 s |
| NovaRoma | 5.0 vs 2.6 ms before fix #1; 2.8 vs 3.6 ms after | 4.5 vs 12 ms | 3.0 vs 5.9 s |
| DarkerBelow | 11.7 vs 14.9 ms (12 lights) | 14 vs 28 ms | 4.0 vs 16.7 s |

C# uses 2–3× less CPU and allocates ~25× less, but frames are only 1.1–1.6× faster. The reasons:

- GL driver calls run on the game thread, 20–35% of it. Chrome runs them in a parallel GPU process.
- Work is redone every frame: the full shadow map, 12+ bloom passes, transforms computed twice, a full UI restyle.

Order of work:

1. **S:**
   - VSync configurable (`EngineConfig.VSync`, `--no-vsync`): **done**.
   - Release builds by default for `dotnet run`.
   - Frame-section timers and counters in the stats overlay.
2. **M:**
   - Cache the static shadow-map casters (−35% in Netherreign).
   - Sort draws by program, material and mesh; bind state only on change (10–25%).
   - Cheaper bloom.
   - Transform dirty flags.
   - UI dirty flags (Netherreign's HUD is 16% of the main thread).
3. **L:** move GL submission off the game thread (a render thread), and later a Metal backend. This is what makes C# "miles ahead" on CPU-bound frames.

## Engine gaps, by phase (cross-game first)

**1. Foundations (S each; deletes three identical copies at once).**

- `BdvEngine.Js` parity pack:
  - mulberry32 RNG, hashes and noise;
  - the V8 `Array.prototype.sort` replica (Netherreign `Core/JsSort.cs`; the engine's JS sort is a merge sort and diverges with random comparators);
  - V8-exact `Math.round`, hypot and number formatting;
  - `JsMap` with JSON and a non-throwing indexer.

  The tsnet runtime (`docs/TSNET.md`) is building exactly this. Merge it once instead of three times.
- three.js maths on System.Numerics: `Transform.SetEuler(order)`, slerp/nlerp, `Color.FromHexLinear` with float linear colours.
- Global id allocator; `DevView` base class + `Engine.RunCodeFirst(args)` boot + `DevArgs`; a self-test harness (`[SelfTest]`, `Check`, coroutines, input injection).

**2. Assets and materials.**

- `ModelLibrary`: GLB template cache, `Instantiate` with shared meshes and skin rebinding. Five copies today; manual skin rebinding in 14 files.
- An engine loader for the three.js MatDesc JSON (alphaMap, `ColorLinear`, `Side`). It retires six module workarounds.
- `Material.Clone`; mutable component mesh/material (the ports have 42 remove/re-add hacks); per-object uniforms and subtree overrides; releasing a registered material.
- A public `BdvEngine.Three` BufferGeometry → engine Mesh bridge. Then delete the three-exact geometry copies (×3, ~1.4k lines each).
- A static batcher: merge by material, hierarchy batching.

**3. Rendering plumbing and VFX** (four games each carry a copy).

- A custom-draw renderable: dynamic mesh, index updates, more than 5 custom attributes, overlay lanes, a premultiplied preset.
- A GPU particle system: HDR colour, atlas, any blend, emit templates, `RenderOrder`. Then ribbons, trails and bolts, decals, and a light pool with flicker and flashes.
- Per-instance data beyond 4 vec4; ortho-zoom LOD; chunk culling.
- Terrain: chunked LOD heightmaps (`HeightmapTerrain` is one mesh, max 256), scatter fields, day/night, global wind and sway.
- Canvas2D speed: drawing through a path's coverage, a fast up-scaling `drawImage`, cheaper strokes and clips, `addColorStop` with colour values. Found by the painted-portrait work.

**4. UI.**

- Move all three ports to `BdvEngine.Dom`: ~5.4k lines across three games. Delvehold already uses it.
- Engine additions first:
  - `border-image`, atlas fonts, integer pixel zoom;
  - GPU-texture `<img>`, URL schemes, `background-clip: text`;
  - SVG gradients, defs and class styles;
  - `border-radius` clipping on images;
  - CSS `stroke-*`; Web Animations (`element.animate`).
- Document `BdvEngine.Dom` in AGENTS.md.
- A shared kit: tooltips, toasts, modals, number formatting.

**5. Animation.**

- `Animator`:
  - clips that read live per-instance state;
  - three.js Euler orders and Euler-space blending;
  - frozen-snapshot crossfades;
  - per-channel masks and scalar channels.
- Point IK, biped gait (930 lines in DarkerBelow), multi-leg gait, spring bones. NovaRoma and DarkerBelow share `Tq.cs` / `Ik.cs`; lift that code and keep its TS-trace gates.

**6. Gameplay, audio and tooling.**

- A grid toolkit:
  - A* with costs, partial paths and door blockers, and float32 tie-break parity (×6 implementations);
  - heaps, chamfer, flood fill, labelling and summed-area tables;
  - a 2D collision world; a public spatial hash.
- `MapControls`: pan, zoom to cursor, edge scroll, follow (×4).
- Audio runtime:
  - a voice manager with group caps, flood guard, importance score and nearest-N real loops (×4);
  - music beds with intro → loop (`StartTogether`), ducking, parameter-driven ambience.
- Input, save stores (×4), IndexedDB-style persistence.

Migration rule for items marked ⚠sim in the audits (RNG, sort, JS maths, grid algorithms, world generation): move them verbatim, then re-run:

- Netherreign: `--selftest kernel|flow|int:replay|parity`;
- NovaRoma: `--selftest all`;
- DarkerBelow: the logic tests.

## tsnet (TypeScript → .NET)

`docs/TSNET.md` (in the tsnet workspace until it is merged) and `docs/tsnet/api-coverage.md`:

- The engine already covers 98% of the 90,886 API calls the four TS games make (99.5% in game code).
- The browser-API gaps: IndexedDB, Web Animations, `PMREMGenerator`/`RoomEnvironment`, `BatchedMesh`, `ShaderChunk`, `gl.readPixels`, URL, and small items.
- Many phase-1 items above (the JS parity pack, Dom, WebAudio) are also tsnet prerequisites. Doing them once in the engine serves both the ports and compiled TS games.

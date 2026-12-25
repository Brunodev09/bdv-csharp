# Lit2D: the lit 2D world renderer (top-down 3/4 view)

[rr-lit2d] A painted 2D town under a real sky. Sprites stand on a height-mapped floor and are lit where they stand:
long soft sun shadows from everything in one direction, cloud shadows drifting over the land, terrain hills and
river/lake depth, hundreds of point lights with soft shadows from walls, trunks and people, rain, snow, fog, smoke,
fire and blood particles, flat decals, a colour grade and FXAA. One code path runs on WebGPU (the default) and on GL
(`--gl`): the same picture on both (gate: 0.00 % of pixels differ by more than 8/255).

The quality floor came from a WebGL2 reference scene (RYE & RUIN control room, `ref/lit2d/`: 96×64-tile town, ~300
people, 57 lights). That scene's atlas, materials and layout are exported bit-exact (`assets/lit2d-ref/`) and drawn by
`sketches/lit2d_board.cs` with the same seed, counts and cameras. Side-by-side shots: control room
`shots/lit2d/sbs_<case>.jpg`. The browser sets what and how good; how is native:

| | browser reference | Lit2D |
|---|---|---|
| point-light shadows | jump flood → SDF, a cone march per pixel per light | **polar shadow maps**: one row of 1024 angles per light; each texel stores up to two shadow intervals; lighting is a 7-tap angular PCF whose width follows the blocker distance |
| per-frame CPU | JS: sort, pack, 0.4–1.5 ms | chunked cull (256 px) + 64-bit key sort, 0.15–0.4 ms, **0 bytes allocated** |
| buffers | several uploads per frame | one index upload per frame ([ground][sorted][casters]); each draw re-points the attribute offset |
| static wall/roof sun shadows | height-field march every frame | the same march, recomputed only when the sun moves |

Measured (Apple M4, 1600×900, uncapped, interleaved A/B with Chrome, load avg 2.5–4.3):

| case | Chrome frame | Lit2D frame | Lit2D GPU busy |
|---|---|---|---|
| day (800 sprites, 700 casters) | 4.2 ms | 2.1 ms | 1.04 ms |
| night (57 shadowed lights) | 4.2–4.3 ms | 2.5 ms | 1.37 ms |
| snow (3000 particles) | 4.4–4.5 ms | 2.3 ms | 0.94 ms |
| night + 440 more lights (497) | — | 5.8 ms | 4.7 ms |

Memory: Lit2D process 490 MB footprint (346 MB resident, 149 MB Metal, 102 MB of it Lit2D targets + atlas); Chrome
951 MB RSS over its 7 processes for the same scene.

Code: `src/BdvEngine/Graphics/Lit2D/` — `Lit2DTypes.cs` (Sprite2D, Light2D, Camera2D, Weather2D, Lit2DStats),
`Lit2DEnv.cs` (day cycle, sun, weather, grade), `SpriteAtlas2D.cs`, `Terrain2D.cs` (+ `Occluders2D`), `Particles2D.cs`,
`Lit2DWorld.cs` (API), `Lit2DWorld.Render.cs` (cull/sort/gather), `Lit2DWorld.Passes.cs`, `Lit2DWorld.Gpu.cs`,
`Lit2DShaders*.cs`, `Lit2DGl.cs`, `Lit2DTags.cs`.
Gate: `dotnet run tools/check_lit2d.cs` (GL) / `BDV_GATE_BACKEND=webgpu dotnet run tools/check_lit2d.cs`
(`-- --sheet <dir>` writes side-by-side PNGs of every pair it compares).
Board: `dotnet run -c Release sketches/lit2d_board.cs -- --case day|dusk|night|rain|rainnight|snow|close|far --shot x.png`
(`--hour --spot --zoom --weather --t --freeze --perf`, switches `--nosun --nolights --nolightshadows --notags`,
`--fell A`, `--spin`, `--extralights N`).

## The projection

World px: `x` east, `y` south (the floor), `z` up. A point is drawn at screen-world `(x, y − z − terrainHeight(x, y))`;
the camera is `Camera2D(centerX, centerY, zoom)` in screen-world px (zoom = framebuffer px per world px).
Standing sprites are painter-sorted by `y + SortOffset` (their feet); flat sprites lie on the floor under all of them.
Lighting is sampled at the floor point under each pixel (a standing sprite: at its foot), in a floor-space light
frame around the view (texel `max(0.75, 2 / zoom)` px).

## Using it

```csharp
using BdvEngine.Lit2D;

// once, after the GPU exists (Sketch setup / OnStarted)
var atlas = new SpriteAtlas2D();
int oak = atlas.Add("oak", rgba, texW, texH, w: 64, h: 96, anchorX: 32, anchorY: 92,
    aux: auxRgba, sway: 1f, caster: 1f, occ: 6f);   // aux: R snow-catch, G window glow, B self-lit
atlas.Upload(keepCpuPages: false);                  // false: drop the CPU copies (32 MB a page), atlas sealed

var terrain = new Terrain2D(tilesW: 96, tilesH: 64, tile: 32f);
// terrain.Heights[(W+1)(H+1)] px, terrain.MaterialIds[W·H] 0..7, terrain.Wear (paths), terrain.WaterLevel
terrain.Upload();
terrain.SetMaterials(eightRgbaTiles, 512);           // grass, dirt, … tileable, sRGB

var occluders = new Occluders2D(96, 64, 32f, res: 8);  // what blocks light: walls and roofs as height volumes
occluders.AddBox(x0, y0, x1, y1, height: 28f);
occluders.AddVolume(x0, y0, x1, y1, (x, y) => roofHeight(x, y));

var world = new Lit2DWorld(atlas, terrain, occluders);
world.AddStatic(Sprite2D.Standing(oak, x, y));        // trees, walls, furniture: once (id back for Update/Remove)
world.AddStatic(Sprite2D.Floor(rugSprite, x, y));     // floors, rugs, decals (Rotation, Scale, Flags |= Water)
world.AddDisc(x, y, radius: 6f, height: 64f);          // a trunk / barrel / well that blocks point lights
world.Particles.Emitters.Add(new Emitter2D { Kind = Particle2DKind.Fire, X = x, Y = y, Z = 8, Rate = 30, Spread = 4 });

// every frame, in the draw hook (camera projection bound; Render draws into the bound framebuffer/viewport)
world.Env.DayCycle(hour, weather, time);              // sun, ambient, sky colour, night, grade from the hour + weather
world.Camera = new Camera2D(cx, cy - terrain.HeightAt(cx, cy), zoom * Gfx.FramebufferWidth / 1600f);
world.Draw(Sprite2D.Standing(personFrame, px, py));   // people, carts, anything that moves
world.DrawDisc(px, py - 1f, 5.8f, 36f);               // … and blocks light like a body
world.AddLight(new Light2D(x, y, z: 24f, radius: 180f, color: new Vector3(1f, 0.55f, 0.22f) * 1.4f, size: 6f));
world.Render(dt);
// HUD hook: Lit2DTags.Draw(world, font, "MILAVA", x, y, z: 0, pixelHeight: 10, dropPx: 8);
```

- `Sprite2D` fields: `Sprite`, `X/Y/Z`, `Flags` (`Lift` = raised by the terrain, `Flat`, `Unlit`, `Water`, `Quad`,
  `Sorted`), `Sway` (wind), `Caster` (sun silhouette strength 0..1; walls/roofs use the occluder volumes instead: 0),
  `Rotation`, `HasOrigin/OriginX/OriginY`, `Tint` (zero = white), `Flash`/`FlashWhite` (hit flash), `Emissive`,
  `Scale`, `ScaleX/ScaleY` (non-uniform, 0 = 1), `FlipX`, `SortOffset`, `Uv` (a part of the sprite: u0, v0, u1, v1 as
  fractions of its region; zero = all), `CornersAB/CornersCD` (with `Quad`: four free corners, px from the pivot —
  a top-left, b bottom-left, c bottom-right, d top-right of the UV rectangle).
- `Flat | Sorted`: lies on the floor like a decal but is painter-sorted with the standing sprites at `Y + SortOffset`
  (floors and rugs that must stay under some things and over others). Flat sprites never cast. [rr-lit2d] What a
  sorted flat sprite shows north of its sort line stands up from it (a headboard, an upper bunk, a sleeper's head on
  its pillow): those texels are lit at the line, raised by how far north they reach, never out behind the back wall.
- [rr-lit2d] Indoor light: `terrain.Indoor` (a byte per tile, then `terrain.UpdateIndoor()`) marks open interiors,
  and `Env.IndoorLight` (linear, a game input) is added there, sampled nearest so it stops at the walls.
- [hallowdeep] Underground: `terrain.Covered` (a byte per tile, sent by the same `UpdateIndoor()`) takes the sun and
  the sky's ambient away, so a dug hall is dark at noon and lit only by `IndoorLight` and lamps. Rain, snow, splashes,
  mist, puddles and lying snow stay out of covered tiles too.
  `terrain.SoftIndoor = true` (before the first frame) blends both masks between tiles: daylight fades into a cave
  mouth. Default off: a room's light stops at its walls.
- [hallowdeep] Pixel art: `new SpriteAtlas2D { PixelArt = true }` (before the first `Add`) samples nearest and edge to
  edge, so texels stay hard and equal at a whole number of screen pixels per texel. `terrain.CalmWater = true` gives
  the eight-material ground few glints and a thin shore instead of the dense sparkle of open water.
- `atlas.White`: a white sprite for solid fills (rectangles, thick lines: `Quad` + tint). `atlas.Update(index, rgba)`
  repaints a sprite in place (same texel size); `Add` after `Upload` works too — the next `Upload` sends only the
  changed pages (`atlas.Dirty`). `Particles2D.AddDefaultSprites(atlas)` paints the rain/snow/fire/smoke sprites (call
  before building the world).
- Painted ground: `terrain.UsePaintedAlbedo(chunksX, chunksY, chunkPx, texSize)` makes the albedo a texture array of
  painted chunk images (a game's own ground painter); `SetPaintedChunk(i, rgba, mipmaps: false)` for every chunk then
  `FinishPaintedChunks()` once (one GPU mip pass), and `SetPaintedChunk(i, rgba)` for a repaint in place (level 0 +
  linear-light CPU mips, no whole-array pass). Hills, water, puddles (from `MaterialIds`/`Wear`), lights and shadows
  stay Lit2D's; `UpdateMasks()` re-sends materials and wear without rebuilding the mesh. `MaxHeight/MinHeight` say how
  far the hills lift the picture. `terrain.PaintedSnow = true`: Lit2D lays the lying snow over the painted chunks
  itself (for a painter that paints the ground bare), as it does over the materials.
- Lying snow (`Weather2D.SnowCover`, both ground modes): drifts — a noise field of three scales, the big one drawn out
  along the wind — fill in as the cover grows (none below 0.1, a tenth of the ground at 0.25, half at 0.5, all above
  0.9), their edges fraying over ~20 px in dabs where the snow lies thin and the ground shows through; paths and roads
  keep less (as grey slush), steep slopes and the forest floor less too. It follows the cover continuously (no repaint).
- `Env.DayCycle(hour, dawnHour, duskHour, weather, time)`: a calendar's own dawn and dusk (long summer days) mapped
  onto the default day.
- **Rotation**: flat sprites turn on the floor. Standing sprites turn in the picture plane about their pivot (the atlas
  anchor, or `OriginX/OriginY` px from the sprite's top-left with `HasOrigin`): a felled tree lies down sideways about
  its foot, a thrown arrow spins about its middle. Their sun shadow is the turned silhouette (a lying tree's shadow is
  short) and they are lit at the turned shape's floor point. `Sprite2D.Rotated(sprite, x, y, z, radians, originX,
  originY)` has the same contract as `SpriteBatcher.DrawTextureRotated` (pivot in the world, origin in the sprite).
- `Lit2DEnv`: everything `DayCycle` sets can be overridden after it (`SunShadow`, `ShadowLen`, `Ambient`, `Grade`,
  `Tint`, `Fog`, `Weather`, `Wind`, `CloudCover`). `Weather2D`: `Rain, Snow, Fog, Blizzard, Dust, Clouds` (0..1),
  `SnowCover` and `Wet` (ground state, ease them).
- [rr-atmos] **Look presets**: `Env.Look` (`EnvLook2D`) is an input like the weather that `DayCycle` applies after
  the default day, on the same constants (one grade pass): every field is an offset from "no change" — `Sun`,
  `Ambient`, `Tint` (colour scale − 1 per channel), `Exposure`, `Contrast`, `Saturation` (scale − 1), `Lift` (added),
  `Haze` (added to the fog), `HazeColor` mixed in by `HazeMix`, `ShadowLength`, `ShadowStrength` (scale − 1),
  `Veil` (scale − 1 of `Env.VeilScale`) and `VeilEdge` (added to `Env.VeilEdge`), `Moon` and `Lamps` (scale − 1 per
  channel of `Env.MoonTint`, which tints `Env.Moonlight`, and `Env.LampTint`, which tints every point light as it is
  uploaded: lamp warmth and level; both reset to 1 by `DayCycle`). `default` is neutral;
  `EnvLook2D.Add(a, b, weight)` composes presets (offsets add, haze colours blend by weight). A game composes its
  season × weather × time look once a frame (RYE & RUIN: `AtmosSky`) and sets it before `DayCycle`.
- [rr-atmos] **Weather veils**: the grade pass mixes a screen-space snow veil (`Weather2D.Blizzard`) and an ochre one
  (`Weather2D.Dust`) over the picture. `Env.VeilScale` (1 = as the weather gives it) sets their strength and
  `Env.VeilEdge` (0..1) how much thinner they are in the middle of the screen than at its edges (0.5 = half as thick
  in the middle), so a storm closes in round the view while what the player looks at keeps its contrast. `DayCycle`
  resets both to 1 / 0 and the look scales them (RYE & RUIN's blizzard: fog − 0.4, veil × 0.75, edge 0.42 ≈ 45 %
  whiteout in the middle, 55 % at the edges).
- [rr-atmos] **Ambient particles**: `Particle2DKind.Dust` is weather like rain (`Weather2D.Dust` keeps the light frame
  filled with wind-blown ochre streaks); `Leaf` flutters down, tumbles, lies on the ground and fades
  (`Particles.Leaf(x, y, z, rgba, lie)`); `Puff` (breath, coughs, steam, kicked-up dust:
  `Particles.Puff(x, y, z, vx, vy, size, life, rgba)`) swells and fades; `Mote` (fireflies:
  `Particles.Mote(x, y, z, life, rgba, size)`) wanders and pulses, emissive. `SpawnTinted(kind, …, rgba)` gives any
  particle its own colour (sRGB 0xRRGGBBAA; the built-in kinds multiply it in). `CountOf(kind)` / `GroundedOf(kind)` for stats.
  `AddDefaultSprites` adds `p_leaf`. Gate: `tools/check_lit2d_atmos.cs` (CPU: looks, dust density, leaves land and
  fade, puffs/motes, 0 B per frame).
- `world.PointLightShadows = false` drops the polar pass (lights shine through walls); `world.Fxaa = false` copies
  the graded picture.
- `world.Stats`: visible sprites, ground sprites, lights, discs, casters, particles, CPU ms, GPU bytes.
  `world.ScreenToFloor(px, py, w, h)` (mouse picking, inverts the terrain lift), `world.FloorToScreen(x, y, z, w, h)`,
  `world.ViewRect`.
- Lights whose radius misses the light frame are skipped; of the rest the first `Lit2DWorld.MaxLights` (512) in
  submission order are drawn (submit the important ones first). Each costs one polar row (up to 512 ray steps) and
  one additive quad over its radius: ~8 µs a light at 1600×900 on an M4.
- Statics are bucketed in 256 px chunks; moving, turning, re-spriting or removing one rebuilds the chunk lists on the
  next frame (a plain loop over the statics); changing only its tint/flash/sway re-uploads the instances.
- Per-frame calls allocate nothing: the gate measures 6 runs after the first 3 s (`--settle-ms`); the board holds
  its stats and shot until 60 frames in a row allocated nothing, over at least 1 s (capped at 20 s, in time: an
  unpaced window — occluded, `--no-vsync` — runs 250+ fps). Every run must end on that clean tail; a per-frame or
  recurring allocation never does. The WebGPU backend allocates once 0.8–1.8 s after start (~32 KB over 3 frames, in
  every pass that encodes, whatever the frame number): that warm-up is reported, and so is a one-off that lands after
  the settle (≤ 3 frames, ≤ 64 KB, in at most 2 of the 6 runs). `Lit2DWorld.AllocProbe` names the Render steps that
  allocated (the board prints them as "render allocated … B in frame N (t ms): step B …").

## Colour pipeline

Lit2D lights in **linear** light and encodes once, at the end:

- `SpriteAtlas2D.Add` takes the pixels exactly as painted (straight-alpha, gamma-space RGBA, e.g. a Canvas2D's bytes)
  and stores them premultiplied in an **sRGB** texture array, so sampling decodes them to linear. `Terrain2D`
  materials are sRGB arrays too. The aux image (snow-catch, window glow, self-lit) is linear data. Window glow emits
  candlelight in linear light, `(1, 0.32, 0.05) × 1.05 × G × night` (~1900 K): the grade turns it into deep amber,
  about (190, 150, 95) on screen at night. A paler emission (e.g. (1, 0.6, 0.28)) comes out cream after the filmic
  curve, gamma, the night tint and 0.76 saturation.
- Terrain, sprites and particles are lit into an RGBA16F HDR target; the grade pass applies exposure, a filmic
  shoulder, then gamma 1/2.2, contrast, saturation, tint, lift (by luminance: it fills the darks and leaves bright
  warm windows and fire pools warm), vignette — and writes display-ready values into the caller's framebuffer with
  `FramebufferSrgb` off (restored after).
- So anything drawn through `SpriteBatcher` after `Render` (HUD, overlays, `R.Rect/Line/Frame`) keeps drawing
  gamma-space art onto gamma-space pixels, as a browser canvas does. Textures uploaded for the `SpriteBatcher` path
  with `srgb: false` stay that way; Lit2D never samples them (it keeps its own copy of the pixels).

The sun shadow strength is set so a shadow ends up ≈39 % darker than sunlit ground in the finished picture (median
35 %, soft edges included), the same in the browser reference and in Lit2D (`Lit2DEnv.SunShadow` 0.75 at full sun).

## Frame order (inside `Render`)

occluders (static map + this frame's discs) → polar shadow intervals (one row per light) → light map (additive quads,
angular PCF) → sun silhouettes (casters sheared along the sun into a 2× floor mask, MAX blend, blurred; R = coverage,
G = the caster's headroom above the shadowing point, so a standing pixel lit at its foot is shadowed only by casters
taller than its rise: a person before a door shades the door, not the roof above it; a raised pixel reads the mask
across a band that widens with its rise (±(1 + 0.08 × rise) px) and the shadow fades from 40 % of the headroom to all of
it, so a neighbour's shadow edge at a tree's foot does not run up the crown as a hard vertical band) → static sun
field (only when the sun moved) → scene (terrain mesh, flat sprites, sorted standing sprites, particles; HDR target with
depth) → grade (exposure, contrast, saturation, tint, lift, vignette) → FXAA into the caller's framebuffer. The GPU
pass labels show with `BDV_GPU_PASSES=1`; GPU frame time with `BDV_WEBGPU_GPUTIME=1` (`--perf` on the board prints
both).

## How RYE & RUIN uses it

The game draws through `R` (Render/R.cs) and views never call Lit2D: `R` sends the world layers to one `Lit2DWorld`
(Render/Lit/), `WorldOverlay` and the UI layers stay on `SpriteBatcher`, drawn after `world.Render` on top.
`--nolit` draws the old way (batcher only) for A/B.

| `R` call | in the lit world |
|---|---|
| any `ArtSheet` | `ArtSheet.Build` hands every sprite's canvas to `LitArt` → `SpriteAtlas2D` (anchor = the sheet's anchor; sheets built later, e.g. the HUD's, are added after upload; a rebuilt sheet repaints in place). Derived sprites (an inset copy, a slice) are found by their UVs and drawn with `Uv`. `ArtSheet.Aux(id, masks)` adds a sprite's light masks (R snow-catch, G night window glow, B self-lit). |
| `R.Sprite(…, Ground, …)` | `Flat`, in submission order |
| `R.Sprite(…, Object, sortY, …)` | standing on its sort point: `Y = sortY`, `Z = sortY − y` (a head drawn 17 px above the feet stands at the feet, 17 px up, and casts from there); `Scale`, `FlipX`, tint |
| … sorting above its own top | `Flat | Sorted` at `sortY`: homes' floors (ctx.Top − 60 / − 59.6), works' litter (− 59.5 … − 59.2), rugs, aprons, sills (− 59) layer in that order under every standing sprite and never cast |
| … reaching > 16 px below its sort point | `Flat | Sorted` too (beds and benches sort at the back of their footprint so their user draws over them) |
| … reaching ≤ 16 px below it | standing on its lowest row (wall thickness, a cupboard's feet), still sorted at `sortY` |
| … with `lieFlat: true` (`R.Sprite`, `R.SpriteRotated`) | `Flat | Sorted` at `sortY` whatever its geometry: lies where it is drawn, casts nothing, lit where it lies (folk's sleepers: a head between the bed and its cover) |
| `R.SpriteRotated` | a `Quad` with the turned corners, standing on its sort point (rotated sun shadow) |
| `R.SpriteUV`, `R.Rect`, `R.Line`, `R.Frame` on world layers | `Quad` sprites (`Uv` of the sheet sprite, or `atlas.White`): they sort and light like sprites |
| `R.Tint` / `R.Raw` | lit / `Unlit`. `R.Tint`'s alpha is always odd, `R.Raw`'s even (1/255, invisible), and raw colours are remembered, so the lit world tells them apart. Tints are decoded to linear (×^2.2) to match the batcher's gamma multiply. `R.Ambient` is white under Lit2D; `R.OverlayAmbient` (the old day/night tint) still shades lit colours drawn on `WorldOverlay`. |
| `WorldOverlay` | lifted by the ground height at its anchor, so marks and labels sit on the hills; `R.Frame`, an `R.Rect` over a tile wide or tall and every `R.Line` are draped instead: cut into cells (pieces) of ≤ 1 tile, every corner (end) lifted by the height under it (footprint frames keep their corners together on a slope, a path's segments meet) |
| light defaults | `R.Lit("pattern", caster, sway, occ, moon)` (Render/Lit/LitArt.cs registry; `*` = any run, `sheet/id` matches the sheet). Standing art casts and is moonlit (`Sprite2D.Moonlit`: at night it keeps at least `Env.Moonlight`, so figures, animals and trees read away from lamps); roofs, facades and walls get `moon: 0` and stay dark; `LitDefaults` turns off painted shadows, floors, rugs, smoke, flames, fx, rings, marks, roofs/facades (their buildings cast through occluders) and folk face details; trunks, rocks and columns block lamp light. |

Ground (`LitGround`): a `Terrain2D` with the map's height corners and water level, in painted mode: land's chunks
(`Views.PaintGroundChunk` through `GroundPainter`) are its albedo, all sent at boot, repaints sent in place at most 3 a
frame. Terrain kinds, roads and wear become material ids + wear (where rain puddles gather and snow thins), re-sent
when the map changes (checked every 5 s). `LitGround.LaysSnow` (land sets it when its painter leaves the snow out
while `LitScene.On`): Lit2D lays `snow_cover` over the painted ground (`Terrain2D.PaintedSnow`); unset, the painter
paints its own. `--view lit2d.snow --cover 0.5 [--litsnow]` shows partial cover either way.

Occluders (`LitOccluders`): `Map.Edge` wall bits (doors left open) at `K.WallHeight`, town walls/gates/towers as tall
blocks, roofed houses as gabled volumes while their roof shows (`Roofs.Alpha(house) > ½` or `RoofAlways`; a house's
roof is off while somebody is inside, per house). The roofless map is rebuilt on BuildingPlaced/Built/Removed/Moved/
Upgraded; the roofs that show are laid on a copy of it whenever one comes or goes (`Roofs.Version`). The same volumes
cast the buildings' sun shadows.

Lights (`LitLights`, every frame, no allocation): `FurnitureDef.Light` (floor point = anchor + (Dx, Dy + Z), height Z;
flipped furniture mirrors Dx), `BuildingDef.Lights` (from the footprint's top-left), burning buildings (flames over
the footprint, by day too), a dim warm doorway light per lived-in house at night (0.33: a pool on the ground; the
windows carry the house's glow). Each flickers on its own phase;
`LightSpec.Night` lamps burn dusk to dawn; hearths glow a little by day. Lights under a roof fade with it (closed
houses show the doorway glow; cut away, their hearths and candles light the rooms). `LitIndoor`: every room of an open
house gets dim candlelight at night ((0.34, 0.22, 0.12) linear × night, following its roof), so people asleep in a
room without a hearth (the hall's side rooms) read. Point light also fades with a
standing pixel's rise above its foot (full to 24 px, half at an eave ~60 px up, under a tenth at a ridge 150 px up),
so a lamp at a door lights the facade, not the whole roof above it.

Sky (`LitSky`): `Env.DayCycle(sim.HourOfDay, Calendar.DawnHour, Calendar.DuskHour, weather, time)`; weather from
`sim.Vars` (`rain`, `snow`, `fog`, `clouds`, `blizzard`, `dust`, `snow_cover`, `ground_wet`, `wind`, all 0..1; none = a
clear day with drifting cloud shadows). `--weather rain|storm|snow|fog|clear` overrides it for shots. Nights are dark,
never black: the night ambient ((0.16, 0.17, 0.2) linear, 19:30 → 4:30 of the default day) and a cool grade lift in the
deep night keep the ground and roofs as dim cool shapes away from lamps (≈ #1a2028–#222a36 after the grade) and the town
readable at zoom 0.35, while lamp-lit floors and cutaway rooms stay warm; standing moonlit sprites keep at least
`Env.Moonlight` × `Env.Night` ((0.21, 0.24, 0.36)), a step brighter, so figures read at zoom 1–2.

Camera and picking: `Camera2D` = the game camera (centre, zoom × framebuffer/logical width). `RyeGame.MouseWorld()`
and `RyeGame.ScreenToFloor(screen)` invert the hill lift (the front-most floor row drawn at that pixel);
`RyeGame.FloorToScreen(floor, z)` is the way back, for UI pinned to the world; `R.OverlayY(x, y)` lifts world-overlay
art that goes straight to the batcher (`TextRenderer` labels). Dev view `lit2d.hills` checks the round trip (worst
miss 0.00 px). On water tiles every draw carries `Water`: lily pads lie and reeds stand on the surface, not the bed.

Everything is drawn per frame through `World.Draw` (immediate mode): the views animate (sway, smoke, roof fade, fire
frames) and already cull to the screen, so statics would save little and cost a second source of truth.

Captures (`--shot`, `Render/Lit/ShotGuard.cs`): the run ignores the real keyboard and mouse (macOS sends wheel events
to the window under the pointer, and a test window that opened under someone scrolling elsewhere zoomed out to the map
edge; `--live-input` hears them, injected input always works), and the shot waits for `--frames` frames and a picture
that matches the window (framebuffer of the window's shape, Lit2D targets of the framebuffer's size). `--framelog`
prints window, framebuffer, Lit2D target, camera zoom and wheel for the first 5 frames and every change;
`--wheeltest F:X:Y:N` injects N wheel notches at (X, Y) on frame F.

Covered world (`RyeGame.CoversWorld`, checks a view module adds; realm's parchment map, `MapScreen.IsOpen`): while one
says the whole screen is covered, Render runs no world drawers and no Lit2D passes, only the HUD and Gui. The sim
ticks on, the ground painter keeps sending repaints, and `LitScene.Skip` keeps the sky and particles stepping
(`Lit2DWorld.Skip` drops the frame's sprites and lights), so the first frame after the map closes is an ordinary one:
every Lit2D pass is redrawn each frame and the cached sun field is keyed on the sun. `--view lit2d.cover --open F
--close G --framelog` logs which frames drew the world.

## Combat particles [rr-war]

RYE & RUIN's war module adds to `Particles2D` (`Particles2D.War.cs`; gate: `dotnet run -c Release
tools/check_lit2d_war.cs`, CPU only):

- `Particle2DKind.Water`: a droplet (a bucket thrown on a fire) that rises, falls (gravity 300) and leaves a splash
  ring on landing half the time. It sits before `Dust` in the enum: the kinds from `Dust` on are atmos's ambient ones.
- `KickDust(x, y, count, radius, speed, rgba = EarthDust)`: dust kicked up where an arrow lands or someone falls,
  atmos's `Puff` kind tinted ochre (`0x9e8562a0`), thrown outward low; it swells, drifts with the wind and fades in
  ~1.3 s.
- `Droplets(x, y, count, radius, speed)`: water droplets scattered over `radius` px at a floor point.
- `Burst(x, y, dirX, dirY, count, z = 14)`: a blood spray thrown along a blow's direction (±0.7 rad; a zero direction
  sprays all round) from `z` px up. The old `Burst(x, y)` (14 drops, random way) is unchanged.
- `Emit(in Emitter2D source, int count)`: spawn `count` particles now with the same look as a continuous
  `Emitters` entry. For sources that come and go every frame (burning buildings): the caller keeps its own rate
  carry, so nothing is indexed in the shared `Emitters` list (whose carry is per index).
- Test probes `MeanOf(kind)` (x, y, z) and `SpreadOf(kind)` (mean distance from the mean); `CountOf` is atmos's.

None allocates; the gate steps 2 000 frames of dust, droplets, sprays and emits with 0 bytes allocated.

## Not done yet

- SMAA (FXAA 3.11 only).
- Cull and sort on the GPU: the CPU takes 0.15–0.4 ms for 2000 statics + 300 people, far from the GPU's 1 ms.
- Compute particles: the particles are a CPU SoA (3–4 k in rain, packed in one upload).
- Point-light shadows are a little crisper than the browser's SDF ones (same shapes, narrower penumbra near feet).

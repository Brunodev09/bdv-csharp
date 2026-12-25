# DOM damage rects, the retained root raster, compositor-style updates

[perf-dom] How BdvEngine.Dom avoids redrawing what did not change — Chrome's raster invalidation + damage-limited redraw, its
compositor-only opacity animations, and SVG re-rasterised only where it changed. Gate: `dotnet run tools/check_dom.cs` part 3
(incremental vs `BDV_DOM_FULLPAINT=1`, exact, including `sketches/dom_damage.cs` at two moments and `sketches/dom_scroll.cs`
mid-scroll at three moments, dpr 2; the scroll moments also against `BDV_DOM_NOSCROLLCOMP=1`, ≤ 2 levels).

## What is redrawn

| change | before | now |
|---|---|---|
| any instance of the display list | the whole list, every frame | its old + new device rect (≤ 8 disjoint rects, merged when near) |
| a texture's pixels (canvas upload, GPU canvas content stamp) | — (the whole list anyway) | the rects of the instances that sample it; an unstamped texture (WebGL window canvas) every frame |
| a layer's mask raster / SVG filter parameters | — | that layer's rect |
| inside a layer that spreads pixels (blur, drop-shadow, a local SVG filter graph) | — | its rect widened by the layer's reach (Σ 4σ + 4 + shadow offset; feOffset / feDisplacementMap scale / feMorphology radius), within the layer — Chrome's `MapRect` |
| inside a layer whose reach is not local (resampled transform layer, feTile / lighting / convolution) | — | the layer's whole rect |
| what a backdrop-filter reads (rect + 3σ) | — | its whole read area joins the damage it touches |
| a static-run raster changed inside the damage | re-rastered whole | patched: cleared + redrawn under the scissor |
| static-run structure (a run split / merged / no longer rastered), leaf opacity layers moved in the layer atlas | — | the run's / layer's rect (pixels move by ±1 between a raster and direct drawing / with the dither grid) |
| an instance of an animating element (a CSS animation / transition of a background, shadow, transform, …: a glowing button, a scrolling ticker, a pulsing badge) | inside its static run: the run's raster patched under its damage every frame, then composited again | [casino] kept out of the static runs: the painter marks every instance of an element that animates now (`Css.Animations.Moving`: a running transition, an unfinished unpaused @keyframes animation or Web Animation on it, an ancestor or its ::before / ::after) — `LayoutBox.PAnim` in the paint context, `DisplayList.Anim` per instance, part of its hash (starting / stopping repaints the subtree and damages it); `DomGpu.Volatile` draws such instances directly under the damage and the runs before / after keep their rasters — Chrome's composited animation layer. Decided from the DOM, not from the frame history, so full and incremental frames split the runs alike (±1 level between raster and direct drawing, as for any run split). A counter changed by script (no CSS animation) stays in its run |
| a kept layer / static-run raster whose instances only moved by whole device pixels (scrolled, translated) | rendered again | [casino] reused at its new place (`DomGpu.Moved`: same instances up to the translation, compared field by field) |
| a frame whose animated values equal the shown ones | restyle + repaint of the unit | nothing |
| an opacity-only change of a composited layer (opacity < 1 before and after) | repaint of the layer's unit and its parents | its composite alpha patched into a copy of the list (no repaint, the GPU plan reused) |
| an inline `<svg>`'s content | the whole `<svg>` re-snapshotted + re-rasterised on the CPU, the unit around it repainted | unchanged elements' snapshot nodes reused; only the changed elements' old + new paint bounds re-rasterised (clipped, the rest culled); the texture updated in place (no repaint) |
| SVG-content filter / clip-path / mask | run again at every raster | kept per element while its inputs are unchanged |
| the layer atlas (leaf opacity layers) | rendered again (whole 2048² atlas) at every list change | per job, only when its place or content changed (painter hashes, texture stamps — also without a new list: a folded opacity patched, a canvas re-uploaded; an unstamped texture: every submit); jobs under the opaque cover are not rendered |

## The retained root raster

Used when the page paints an opaque, full-target fill at root level (the "opaque cover": its own background) and draws into
the whole target. The DOM's image is kept in an RGBA8 texture the size of the target; each frame:

1. `Damage.cs` turns the display-list diff (+ the dynamic checks above) into ≤ 8 disjoint whole-pixel rects.
2. Damage over half the target → everything is drawn directly as before (the raster becomes stale; the next small-damage
   frame redraws it whole once).
3. Otherwise the root-level ops are executed into the raster with a scissor per rect (draws whose bounds touch no rect are
   skipped; layers / static runs keep their own caches and are only re-composited inside the rects), then the raster is
   composited 1:1 (texel fetch) onto the target — exact, because it is opaque.

Pixels are exactly those of drawing everything: every pixel is a function of the instances that cover it, drawn in the same
order, and everything that can change a pixel without changing its covering instances is in the damage (texture stamps,
masks, filter parameters, run structure, atlas placement, backdrop reach). The 8-px dither grid of gradients is a function of
the target position, so it is the same in the raster.

How identity is followed between lists: every instance carries a 64-bit hash of what the painter emitted (texture slot /
colour-matrix indices excluded) and its device bounds; copies of unchanged paint units carry theirs. A new list's copy map
aligns it with the previous one (gaps compared by common prefix / suffix, then index by index), which also gives each
instance's position in the list last shown — the identity of static runs (same first and last instance → same membership).
A z-order change (copies out of order) redraws everything once.

## Composited scrolling: translation nodes and tiles

[scroll] What Chrome does: a scroller's content is a layer of pre-rastered tiles and a scroll moves the layer.
(`Painter.Nodes.cs`, `DomGpu.Tiles.cs`, gate `check_dom` part 3 on `sketches/dom_scroll.cs`.)

- **Translation nodes (Chrome's property trees).** A scroller that can scroll (overflow auto / scroll with scrollable
  overflow, under a unit-scale axis-aligned layer) and a sticky box each own a node. Everything that follows the node's
  offset (the scrolled content, the sticky subtree) is painted in node space: device px with the offset left out. An
  instance is moved to device space by adding the node's offset (whole device px) to its translation; its node-space form
  rides along (`DisplayList.NInfo`, `NBounds`). A scroll or a sticky move changes no box context and repaints nothing.
  The next build copies the units and re-derives the device form of the moved node's instances; the node's clip (as
  shown before and now) is the damage.
- **Tiles.** At root level, DomGpu turns the runs of a node's instances into NodeRun ops. Each run is rastered into
  1024 × 512 device-px tiles in node space. The tiles that show are composited 1:1 at the node's offset, clipped to the
  node's clip and scissored to the run's visible content. A scroll composites the same tiles at the new place. Tiles
  exposed by the scroll are rastered when they come within 256 px of the visible part, and tiles more than 512 px away
  are given back. What changed in a run is re-rastered in place, under a scissor, in the tiles it touches: the instances'
  node-space hashes / bounds (prefix / suffix + index diff), texture upload stamps, the glyph atlas generation. A tile is a
  function of the run's instances alone, so incremental = full repaint (exact; `BDV_DOM_FULLPAINT=1` rasters every tile
  afresh every frame).
- **Drawn directly, not from tiles** (`DisplayList.NClipped`): animating instances (`Css.Animations.Moving`, as for static
  runs) and textures without upload stamps. They are drawn at the node offset, clipped to the node-space clip within the
  node's clip. The scroller's styled scrollbars are painted with the scroller's box (outside its node) and are marked
  animating. When only the offset changed they are re-emitted in place (`PatchScrollbars`), so a moving thumb never
  re-rasters the run it would sit in.
- **Lifting (Chrome's squashing with its overlap test).** Content between directly drawn items (an animating badge, a
  live canvas, a layer) would otherwise split the node into many runs, each with tiles over the whole viewport. An instance
  joins its node's latest open run when it touches nothing drawn after that run: node-space bounds for the same node (so
  the decision holds while the node scrolls), device bounds for the rest. Device boxes count only inside the node's clip,
  because the run's tiles are composited nowhere else. Drawing it earlier then changes no pixel.
  Otherwise the run closes and a new one starts. A backdrop or a resampled layer closes all open runs; another layer
  counts as drawn after with its whole rect. A split stays applied for 600 submits after it was last needed, keyed by
  (node, first instance's hash). Without that, a rotating disc that touches its neighbours at some phases only would merge
  and split the runs again and again, each time with new tile sets rastered whole. Glimmer's lobby went from 24 runs
  to 10: 8 for the page between its animating hero items, and one each for the sticky top bar and the sidebar.
- **Kept exact.** A node box whose clip comes from outside the node makes the node "bad": the frame is rebuilt without it,
  and it is retried later. Examples: an absolutely positioned box with its containing block outside the scroller, a fixed
  box, a web view, node content inside an enclosing layer. Layer rects, clips, masks, filter regions and backdrop rects
  of node boxes stay in device space and register the box as a dependent, so it is repainted when the node's offset or
  clip changes. Hit records of node boxes are node-space (HitTester adds the offset and tests the node clip).
- **Every scroll goes through `Geometry.SetScroll`.** This covers wheel (InputDispatcher), `scrollTop` / `scrollLeft` /
  `scrollTo` / `scrollBy` / `scrollIntoView`, and app key handlers that set `scrollTop` (Mousepad). The engine has no
  default keyboard scrolling (arrows / PageDown / Space); scroll bars are dragged only with `DOM.newerBrowserRules`
  (`ScrollbarPress`, through `Geometry.SetScroll`). When keyboard scrolling is added, it should
  call `SetScroll` too.
- **Text under an animating transform** (a pulsing card, a zooming badge) is rastered at a quarter-octave scale and
  drawn with scaled quads, as under `will-change: transform`. Before, every frame rastered new exact-size glyphs. The
  glyph atlas filled and restarted about once a second on the lobby, re-rastering every tile and every glyph on screen
  (30–100 ms hitches).
- **Scroll bars painted in place.** When only the offset changed, `PatchScrollbars` paints the bar again among copied
  instances, which the diff takes for unchanged; `NodeDamage` adds its old and new place. Without that the thumb stood
  still on a page with an opaque background (2026-12-25, `sketches/dom_thumb.cs` in `check_dom`).
- **Small boxes.** Every LayoutBox carries only `SNode` (ushort; `NewNode` caps ids at 65,535) and one reference,
  `Nx` (`NodeExtra`). The rest — the node a box owns (`NodeId`), a unit root's `OwnStamp`, the bad-node backoff, where
  its styled scrollbars sit in the list — lives in `Nx`, allocated only on the few boxes that need it (`NodeId` /
  `OwnStamp` are properties over it). With all of it inline (+64 B a box), `check_dom_components` list2k mount (2,000
  rows created and dropped, GC included) went from about 2.1 ms to a steady 3.1–3.2 ms (more gen-1 / gen-2
  collections), so keep per-box paint state small.

Measured: MOTHLIGHT live host, dpr 2, 3200 × 1800, 120 Hz display, 240 rAF samples, scrolling `.ml-veil-vp` by 12 px a
frame. Before = the same build with `BDV_DOM_NOSCROLLCOMP=1`, 2026-12-07. Frame p50 / p90 / GPU p50 in ms:

| page | before | after |
|---|---|---|
| Glimmer lobby | 15.7 / 17.6 / 15.8 | 9.6 / 12.6 / 2.7 |
| promotions | 11.7 / 16.4 / 2.3 (GPU p90 14.6) | 10.5 / 12.5 / 2.2 (GPU p90 4.1) |
| VIP | 11.1 / 13.0 / 2.1 (GPU p90 13.0) | 8.9 / 12.6 / 2.2 (GPU p90 3.9) |
| slot game | 12.4 / 20.2 / 3.2 (GPU p90 20.0) | 10.8 / 12.7 / 2.8 (GPU p90 5.1) |
| Pinebank /accounts/chk (signed in) | 14.3 / 16.1 / 13.0 | 9.2 / 12.2 / 2.5 |

Idle frames do not change: idle p50 / p90 match between the two modes within run-to-run noise (±1.5 ms). Idle p50 ≈ 9–11 ms
is the hosted window's pacing, the same before this work.

Costs:
- RGBA8 tiles of 2 MB each. Glimmer's lobby at dpr 2 composites 60–70 tiles a frame (about 130 MB), plus the
  prefetch margin.
- GPU on idle frames: under the damage of the animating items, each run's tiles are composited where the run has
  content. The lobby's 10 runs cost about +0.9 ms GPU an idle frame (GPU p50 3.6–4.1 → 4.7–5.2 ms), and frame times
  are unchanged.
- An intermediate RGBA8 raster: the composited picture differs from painting in place by ≤ 2 levels on blended edges.
  `check_dom` allows exactly that against `BDV_DOM_NOSCROLLCOMP=1`, and requires exact equality against `FULLPAINT`.
- Rastering exposed tiles: a few tiles a frame at most while scrolling.
- CPU, on every new list (`gpu.finalize`, `gpu.nodeValidate`): lifting plus the run diff cost about 5–8 ns per node
  instance. `sketches/dom_perf.cs`, with two scrollers and 40 changes a frame outside them: +0.05–0.1 ms a frame.
  The same page with a 3,000-row list: +0.3–0.45 ms a frame.

## Overlays drawn over the raster (the overlay cut)

[perf-pace] Full-screen items at the end of the list (MOTHLIGHT's film grain, vignette, CRT tint — each covering half the
target or more, `Damage.CutOf`) that keep changing would make every change whole-target damage: the page redrawn into the
raster in one burst every few frames while the frames between draw nothing. On a paced display those bursts missed the
vsync — Veil showed 140 frames over 20 ms per 10 s, with no CPU cost or cache miss in them and none in uncapped runs (most
likely the GPU clocking down between bursts). Chrome composites such overlays as their own layers over the page's tiles. Here, while anything at / above the cut
changed in the last 120 submits, the root raster holds only what is under the cut: its damage is the changes below the cut
(`Damage.PendingBase` + the submit-time checks by index), the raster is copied 1:1 onto the target and the overlay ops
are drawn over it directly every frame (a draw op across the cut is split; a static run or layer across it: no cut). The
same pixels: the base is drawn in the same order into an opaque raster, the overlays then blend over its exact copy.
Switching between the two (overlays still for 2 s, or a different cut) redraws the raster whole once.

## Isolation groups end at their last blending child

[lx-damage] A stacking context with a `mix-blend-mode` child is an isolated group (CSS compositing; Blink isolates it
too): its content is rendered offscreen and composited. When the group has no effect of its own (opacity 1, no filter,
clip-path, mask, backdrop-filter or blend) only what paints up to its last blending child must be inside it — the rest
is drawn over the composited group, which gives the same picture (source-over is associative; ±1 level of 8-bit
rounding on the moved content). MOTHLIGHT's `#ml-screen` isolates the Veil pages' `multiply` photos / stamps: before,
the whole screen — windows, panel, the fx overlay — was one offscreen layer, re-rendered in full whenever anything on
screen changed (Kali-Dark's fx canvas every frame: LAST SEEN 31 fps paced); now the group ends at the page's last
multiply element and the overlays are root-level items again (the overlay cut). `BDV_DOM_NOISOSPLIT=1`: whole groups (A/B).

## Switches and diagnostics

`BDV_DOM_NORETAIN=1` (no root raster), `BDV_DOM_DUMPSEL="selector@frame"` (an element's box, style and paint instances at that frame), `BDV_DOM_DUMPTAIL=frame` (the last 40 instances, the overlay cut and the stacking contexts around the end of the list), `BDV_DOM_NOCUT=1` (no overlay cut), `BDV_DOM_FRAMELOG=1` (one line per submit: mode — cut / partial / whole / direct —, damage %, layers / runs rendered, the cut, CPU ms; a submit-to-submit gap shows paced stalls), `BDV_DOM_NOGROUPPATCH=1` (a changed static run re-rastered whole), `BDV_DOM_SVGFULL=1` (whole-SVG re-raster), `BDV_DOM_SVGFILTER_NOCACHE=1` (SVG
filter / clip / mask run every raster), `BDV_DOM_ATLASREDRAW=1` (whole layer atlas re-rendered whenever it is checked; `BDV_DOM_FULLPAINT=1` implies it), `BDV_DOM_HOTCANVAS=1`
(off by default: canvases re-uploaded every frame split static runs like a WebGL canvas — Chrome's canvas layer; it moves
pixels by ±1 between runs and direct drawing), `BDV_DOM_NOHOTRUNS=1` (animating instances stay in their static runs, as before; `DomGpu.NoHotRuns` can be set at run time for an in-process A/B), `BDV_DOM_NOSHIFTREUSE=1` (a moved layer / run is rendered again; `DomGpu.NoShiftReuse`), `BDV_DOM_DAMAGELOG=1` (the damage every 120 frames), `BDV_DOM_PAINTFLASH=1`
(damage rects outlined on screen, like Chrome's paint flashing), `BDV_GPU_PASSES=1` (DOM passes labelled `dom: root`, `dom: tiles composite`,
`dom: group raster`, `dom: group raster (damage)`, `dom: layer`, `dom: layer filter`, `dom: atlas`, `dom: root copy`),
[scroll] `BDV_DOM_NOSCROLLCOMP=1` (no translation nodes or tiles: a scroll repaints what it moves; `Painter.NoScrollComp` at
run time), `BDV_DOM_NOLIFT=1` (a node run ends at anything drawn after it), `BDV_DOM_TILEFRESH=1` (every tile rastered
afresh every frame), `BDV_DOM_ANIMTEXTEXACT=1` (text under an animating transform rastered at its exact scale every frame),
`BDV_DOM_NODELOG=1` (nodes created / freed / bad), `BDV_DOM_RUNLOG=1` and `BDV_DOM_OPSDUMP=frame` (the root-level ops:
node runs with their parts, direct draws with box and reason, layers, groups — `DomGpu.DescribeOps` in an eval;
`Painter.TraceNext()` first names the boxes), `BDV_DOM_GLYPHMISSLOG=1` (frames with 20+ new glyphs, by face / size),
`BDV_DOM_PROF=1` (`damage.diff`, `paint.damageMeta`, `gpu.nodeRuns`, `gpu.tilesRastered`, `gpu.tilesPatched`, `gpu.finalize`, `gpu.nodeRunDraw`, `gpu.nodeValidate`,
`damage.why …`, `paint.svgRasterPartial`, `paint.svgRefreshed`, `paint.opacityPatches`,
`gpu.damage`, `gpu.damageFrames`, `gpu.groupsPatched`, `gpu.planReused`, `svg.filterReused` …; under `--bench` printed as
`[domprof]`).

## Canvas textures without an eager mip chain

[perf-mem request] Canvas-backed textures (background-image tiles, inline `<svg>` rasters, control icons) ask
`TextureCache.For` for the mip chain only when drawn shrunk (`Painter.Minified`, as `<img>` / DrawImage already did):
most are drawn 1:1, and with the lazy chain the +33 % texture memory goes away. Border-image slices, colour-glyph bitmaps
and mask rasters still ask for it (they can be shrunk per slice / per layer).

## Checking exactness on a game

Compare a frame drawn incrementally with `BDV_DOM_FULLPAINT=1` (+ `BDV_DOM_NOLAYERCACHE=1` for a reference without any
kept raster) at a fixed `--frames N --fixed-dt`. The page must be deterministic across the two runs: MOTHLIGHT's 8-window
scene is not quite (with `--rand 1 --now …` one terminal line's text at frame 240 differs between render modes — the DOM
text differs, not the paint), so check `document.body.textContent` too before calling a difference a paint bug.

## Not done

- Composited scrolling covers scrollers under a unit-scale, axis-aligned transform; a scroller inside a rotated / scaled
  layer still repaints what it moves. Default keyboard scrolling does not exist in the engine yet
  (see above).
- Compositor-only *transform* animations: a transform-animated layer is rastered once and resampled (as before), but its
  paint unit is still re-walked every frame (new device matrices); an SVG whose scale animates re-rasterises at every scale.
- Paint units are stacking contexts / positioned boxes: a change inside a big unit re-walks the unit's own content on the
  CPU (the GPU redraws only the damage). Blink caches display items per object.
- Partial raster of SVG content referencing another `<svg>`'s defs follows the existing limit (its own changes only).

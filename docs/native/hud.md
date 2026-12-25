# The MALLEUS HUD on the native Gui: browser-parity CSS

The MALLEUS hud (`src/Examples/Malleus/Hud/`, `Tutorial/`; READMEs there) is the TS `src/hud/` + `src/tutorial/` UI rebuilt on
the engine's styled-box Gui (`Box` + CSS, `docs/agents/ui.md`), styled by the **unchanged TS stylesheet**. Every CSS feature the
stylesheet used and the Gui lacked was added to the engine as a general feature (tagged `// [malleus-hud]`), never imitated in
the game. This page lists them. Gate: `dotnet run tools/check_css_hud.cs` (headless, 25 checks); the look is verified by
side-by-side screenshots against Chrome (`malleus/shots/native-port/hud/`).

## Lengths and the cascade

- `calc()` (+ − × ÷ of px / % / em / vw / vh / vmin / vmax), `min()`, `max()`, `clamp()`; `vw` / `vh` / `vmin` / `vmax`. A
  percentage + offset (`calc(50% + 46px)`) is a `Sizing` with `Offset`. Percentages inside `min/max/clamp` are not supported
  (reported). `@media` (width / height / orientation) re-evaluated when the viewport changes (`UiStyleSheet.SetViewport`).
- Per-side longhands cascade per side: `padding-bottom` / `margin-left` in a later rule override that side only
  (`UiStyle.PaddingSides` / `MarginSides`, also `MarginAuto` bits). Per-side borders (`border-top` … `border-left`, their
  `-width` / `-color`; widths `thin` / `medium` / `thick` = 1 / 3 / 5 px; `none` / `hidden` = 0) live in `UiFx` (`BTW`…`BLW`,
  `BTC`…`BLC`; NaN / null = the uniform border), take room under `CssBorders`, and are drawn by `Box.DrawSideBorders` when the
  sides differ. A side given without a colour keeps the uniform border colour. Since the merge with the church's Gui work this
  is the only per-side implementation (the church's `UiStyle.Border*Width/Color` / `ComputedStyle.BorderSides` were folded
  in; `tools/check_css.cs` checks them through `Computed.Fx`). Viewport units and `min()` / `max()` / `clamp()` are the one
  evaluator in `CssExt.cs` (`CssParser.ViewportW/H`, set by `Root` every frame and by `UiStyleSheet.SetViewport`).
- The `font` shorthand: `[style] [variant] [weight] size[/line-height] family-stack` with quoted families and commas
  (`17px 'IM Fell English SC',serif`); unset style / weight / line-height reset to normal.
- `@keyframes` + `animation`; `transition` per property group with `cubic-bezier()` / steps; the user-agent defaults
  `UiMarkup.UserAgentCss` (div / p / span / b / i … and `button { display: inline-block; text-align: center }`, as Chrome).

## Layout

- **Inline formatting**: text nodes are inline runs (`UiMarkup.TextRun`); an inline box's margin + border + padding take room
  at its start and end; its background / border wrap the font's content area (ascent..descent), not the line height; a run's
  trailing spaces separate it from the next inline run (`TextLayout.LineFullWidth`); runs are laid out left-aligned and the
  flow aligns the line boxes (`text-align`).
- **Normal flow for mixed content**: a block container (not `display: flex`, `UiStyle.FlexBox`) with block and inline-level
  children lays them out in flow (`Box.EffectiveLayout`): an inline-block button centred under paragraphs. A flex container's
  children are always flex items.
- **Flex rows measured at their items' used widths** (`Box.FlexRowHeight`, `MeasureWithWidth`): a `flex: 1` cell of wrapping
  options makes the row as tall as its two lines; a 42 % item is not resolved again against its own width.
- **Replaced elements**: an `img` / `canvas` box sizes from its image (natural size, or the other side from its aspect).
- CSS grid (`grid-template-columns/rows`, `repeat(auto-fill, minmax())`, spans, lines, cell alignment); absolute boxes shrink to
  fit; anonymous flex text alignment.

## Painting

- Backgrounds: layered (`a, b, url(x) 0 0 / 512px repeat`), N-stop / repeating / hard-stop linear and radial gradients (circle /
  ellipse sizes) through a ramp atlas (`UiGradientRamps`, one row per stop list; opacity and modulate are a per-draw
  `Paint.StopTint` applied in the shader, so fading a gradient allocates nothing); border radii as in the browser: percentages
  (horizontal of the width, vertical of the height, so `50%` on a non-square box is an ellipse), elliptical corners
  (`border-radius: a b / c d`, `border-top-left-radius: 50% 26%`; per-corner longhands override the shorthand —
  `CornerRadii.TopLeftY` …, one more instance attribute in `UiDraw`, the corner's ellipse distance in the SDF), and all
  radii scaled down together when two would overlap; `border-style: dashed / dotted` (Chrome's dashes
  3 × the width, gaps fitted per side; `UiDraw.Box(…, dash)`).
- `::before` / `::after` (`content`) and `::first-letter`; `text-decoration`; `visibility: hidden` (inherited, laid out, not painted
  or hit; a `visible` descendant still paints).
- `transform` lists (translate with % of the box, scale x/y, rotate, origin); `filter` (blur, drop-shadow chains, colour
  matrices), `mask-image` (gradient / image, size / position / repeat), `mix-blend-mode`, `backdrop-filter` — through offscreen
  layers (`UiCompositor`): layers nest (a box's transform is conjugated into the space it is drawn into; a mask box is mapped
  there too), a layer keeps a simple translate / scale, and a filtered leaf image is cached (`FilteredImage`, drawn untransformed).
- **Stacking contexts**: a transform, filter, mask, blend mode or opacity < 1 makes a box a stacking context (`Box.CreatesStack`):
  its z-indexed descendants paint inside its layer (the corner fleurons of a rotated title page).

## Input

- `Box.PointerDown` (DOM `pointerdown`, either button, bubbling, `true` stops it), `Box.Wheel` (bubbling, `true` = preventDefault,
  no box scrolls), `Box.DoubleClick`, `Root.Pointer` (the pointer in UI px for drags a window runs itself); a box with one of these
  handlers takes the pointer. `UiTextField` (a text input).
- **Hit testing follows CSS transforms** (`Box.UntransformPoint` in `ZOrder.Hit`): a translated / rotated box is clicked where it
  is drawn; `Box.VisualPoint(x, y)` maps a layout point to where it is drawn (tests aim with it).

## Elsewhere in the engine

- `Canvas2D`: atlas glyph rows are clipped to the target and to the rect clip (text near the bottom edge of a canvas threw).
- `Fonts`: the CSS generic families (`serif`, `sans-serif`, `monospace`, `cursive`, `fantasy`, `system-ui`) resolve to the
  platform faces a browser uses (Chrome on macOS: Times, Helvetica, Courier …) with their bold / italic cuts, not to the
  engine default (the tutorial card is `16px var(--m-font, serif)`: Times, as in Chrome).
- UiCompositor's composite shader no longer sets a uniform GL compiles out (`u_nudge`; layers threw on `--gl`).
- `Texture.ContentVersion` (caches keyed on a texture's pixels), `UiDraw.Arc` (the hold ring), `UiDraw.EnterTarget`.
- 3D item renders use `Snapshot.Render` (three's studio rig, `TonemapMode.Aces` × 1.55 = TS's tone table, 2× supersampling).

## Verification

- `dotnet run tools/check_css_hud.cs` — 35 headless checks of the features above (since the church merge also per-side borders
  with keyword widths, `clamp()` / `min()` with vh / vw inside shorthands, `translate(-50%, -50%)`, elliptical radii); `check_css`, `check_ui`, `check_canvas` stay
  green on both backends (`BDV_GATE_BACKEND=webgpu|gl`).
- `--view hud --selftest hud` (the game; `--gl` too) plays the windows through the input devices: satchel drag & drop (turn with
  R / right button, quick slot, hand, outside onto the ground), double click, 1–6, Examine + Esc, taking the thing up again
  from the ground (look down, E), the wheel scrolling a page, rebinding (click, press; Esc; Backspace), writing a leaf, a
  dialogue, the title page (clicked through its transform) → `hud.begin`. It plays as a player would with whatever kit the game
  gave: the cross goes where there is room in the satchel (the real starting kit fills it differently from the `hudkit_*` test
  things), and in a visible run it clicks into the view to take the pointer back before looking down (a modal window gives it
  up, as TS `exitPointerLock`; hidden / offscreen runs count as holding it). Run it both ways: `--hidden` and visible.
- Side by side with Chrome at 1600×900: `malleus/shots/native-port/hud/sbs_*.png` (TS left, native right).
- Other modules' windows under the hud's CSS: `--view hud --tour <dir>` opens the church's shop, craft (bench, altar), chest,
  register, fixture card, the eyelids (and their shape in flat colour) and the pause book, one PNG each, then quits
  (`malleus/shots/native-port/hud/merge/{webgpu,gl}/`).
- Cost (Release, `--view hud --bench 300 --size 1600x900`, a machine at load 55–125 from other agents: ranges, not records):
  game update 0.28–0.38 ms with the hud vs 0.35–0.37 without it; allocation 2.9–8.5 KB/frame with vs 5.8–6.6 without (the HUD
  adds none: its steady frames allocate nothing; the rest is the kernel); RSS 449 vs 412 MB. Chrome, the same view with
  `&only=hud`: frames at the 60 Hz cap (median 16.7–18.5 ms), the HUD's JS update 0.02–0.03 ms (style / layout / paint not
  counted), JS heap 98–101 MB.

## Known limits

- Floats are the simple kind (a float starts at the top of its line; lines beside it are narrower; no clearance), `list-style` markers, `border-collapse`, SVG properties (`fill`, `stroke`, used by the TS
  hold ring, which is drawn natively) and the `::-webkit-scrollbar*` pseudo-elements are not implemented (reported once).
- Chrome floors border widths ≥ 1 device px to whole pixels (`1.5px` → 1 px at dpr 1); the Gui draws them exactly.

## The WYRDMARK skin (`[wyrdmark-ui]`, 2026-11-27)

The WYRDMARK UI port (`src/Examples/Wyrdmark/Hud|Menus|Map`, its READMEs) draws the TS stylesheets verbatim too; what its carved-wood
skin needed and the Gui lacked was added as general features (gate `dotnet run tools/check_css_wm.cs`, headless):

- **`border-image`** (`Gui/Style/CssBorderImage.cs`): the shorthand `<source> <slice>{1,4} [fill] [/ <width>{1,4}] [stretch]` and
  the longhands `border-image-source / -slice / -width` (per rule, cascading per property). The image is nine-sliced into the border
  box — corners from the source's slice pixels drawn at the border-image widths (default: the border widths), edges stretched, the
  centre only with `fill` — and replaces the border's own drawing; `border: 24px solid transparent` keeps taking room
  (`CssBorders`). Opposite widths that do not fit are scaled down together, as CSS. `repeat / round / space` draw as `stretch`
  (reported once).
- **`background-clip: padding-box | content-box`**: the background colour and every layer paint inside the padding (content) box.
- **`background-size` as a longhand** on layered `url()` backgrounds (`background: var(--wood) repeat; background-size: 256px 128px`):
  layers without their own `/ size` take it.
- **`@font-face { unicode-range }`** (`Fonts.LoadWebFont(family, path, weight, italic, ranges)`, `FontFace.UnicodeRange / RangeFaces /
  ForCodepoint`): a face declared with a range is attached to its family's faces instead of joining the weight group; text set in the
  family takes the codepoints it covers from it (the last declared range face wins). Gui text (`TextLayout`: the per-character face
  and the shaped runs, which split at such a codepoint) and Canvas2D text (`PickFace`, the shaper's runs) both honour it. WYRDMARK
  uses it for hud/skin.ts's second 'Metamorphous' face: U+0055 / U+0075 from Alegreya 500 ("Resume", not "Resvme").
- **Background `position/size` without spaces** (`center/100% 100%`, `center/14px 14px`): the layer parser splits a token at a
  top-level `/`, and a single gradient with a size takes the layered path (it used to throw "center/100 not in a correct format"
  and drop the whole declaration: the HUD medallion and the bar caps had no image).
- **`radial-gradient(<w>% <h>% at <x> <y>, …)`**: an explicit ellipse size in percent of the box (the menus' veil, the pause
  backdrop; it read "120%" as a colour before).
- **Attribute selectors** (`Gui/Style/Selector.cs`, `AttrCond`): `[name]`, `[name=v]`, `[name~=v]`, `[name^=v]`, `[name$=v]`, `[name*=v]`,
  `[name|=v]`, the ` i` flag, on `Box.Attr` (`SetAttr`); a box that is not `Enabled` has the `disabled` attribute (HTML: a disabled
  control), so `.wm-btn[disabled]` styles disabled buttons. Matched per frame (attributes carry no change stamp), like the states;
  specificity as a class.
- **Margins on absolutely positioned boxes** (`UiStyleSheet.CssAbsMargins`, `@ui abs-margins;`, opt-in so existing UIs keep their
  layout): the inset places the margin box (`left:50%; width:540px; margin-left:-270px` centres the WYRDMARK compass and hotbar).
- **Rounded overflow clipping** (`UiStyleSheet.CssRoundClip`, `@ui round-clip;`, opt-in; `Gui/BoxRoundClip.cs`): a box with
  `overflow: hidden` and a `border-radius` draws its children into a `UiCompositor` layer composited through a cached anti-aliased
  alpha mask of its rounded padding box (elliptic corners and percentages as `ClampTo` resolves them) — the HUD medallion's liquid
  inside its round well. Its own background / border are not masked (they draw their own radius).
- **`flex-direction: row-reverse | column-reverse`** and the **`flex-flow`** shorthand (`ComputedFx.FlexReverse`, `Box.MirrorMain`):
  the laid-out line is mirrored along the main axis, so the first item sits at the main-end edge (the HUD's status row grows
  leftwards from the minimap). An explicit `flex-direction` (`ComputedFx.FlexDir`) now outlives a later rule's bare `display: flex`,
  whose implied row is only a default (`#wh-death { flex-direction: column }` + `#wh-death.on { display: flex }` is a column).
- **Sized gradient layers** (`BoxFx.DrawGradientTile`): a gradient layer with its own `/ size` and position is drawn as its tile
  (or tiles when repeating) clipped to the box, not over the whole box; radial px stops and `calc()` stops are resolved for the tile
  (`UiFx.SizedGradient`: lengths become percentages of the gradient ray / line) — the `.wh-rule` divider: a 3 px dot on a 1.5 px line.
- **Mask gradients with px / `calc()` stops** (`UiMask.GradientCss`, `UiCompositor.ResolveMask`): rasterised at the masked box's size
  (cached per size), so `linear-gradient(90deg, transparent 20px, #000 90px, #000 calc(100% - 90px), …)` fades the compass tape's ends.
- **`UiTextField`**: never scrolled further than its text needs (a field first drawn before its layout kept its value out of view).
- **`Engine.Hud`** (`Core/Engine.Hud.cs`): a screen-space pass raised right after `Game.OnHud`, so a game's modules draw their Gui
  Roots without the Game class calling them (the drawing twin of `Engine.FrameBegin / FrameEnd`); subscription order, a throwing
  handler is logged and does not stop the others, no allocation per pass.

### Content panels (`[wyrdmark-integ-ui]`, 2026-11-27)

The integration of every content module's panels (`src/Examples/Wyrdmark/Menus/PlacesPanels.cs`, `GatePanel.cs`, `Hud/SailHud.cs`)
puts TS DOM that lived on `document.body` (content-box, outside the `#wm-ui * { box-sizing:border-box }` scopes) and a centred panel
with an `<input style="width:100%">` on the Gui. Four opt-in features (gate `dotnet run tools/check_ui_focus.cs`, headless; the
WYRDMARK UI switches them on in `WmUi.Init`, every other UI is unchanged):

- **`Root.BlurDetachedFocus`**: a focused element that left the tree (its panel closed while the field had the caret) loses the focus
  — `WantsKeyboard` is false at once, `Focused` is cleared at the next update — as the browser blurs a removed element. Before, a
  closed text field kept the keyboard and every game key stood down (E no longer opened anything after naming a Wyrdgate).
- **`UiStyleSheet.CssShrinkPercent`** (`@ui shrink-percent;`): an absolutely positioned box of auto width placed by one horizontal inset
  is shrink-to-fit with the browser's cyclic-percentage rule — while it measures its content (`Context.ShrinkPercent`), a descendant's
  percentage width counts as auto (a `UiTextField` contributes its 10-em intrinsic width); its height is then measured at the width
  it found, and the percentages resolve against it at layout. `building/gatetag` is 385 px wide as in Chrome, not half the screen.
- **`UiStyleSheet.CssBoxSizing`** (`@ui box-sizing;`, needs `CssBorders`): `box-sizing` is honoured with CSS's initial `content-box` —
  a content-box box's width / height / min / max mean its content box, so the padding and borders are added to every definite size
  (percentages through the calc offset); `border-box` keeps the toolkit's old meaning. The places panels (`.pl-stone`
  `width:min(560px,86vw)` + 38 px padding + the 24 px carved border) and the sailing HUD come out at Chrome's sizes.
- **`Fonts.SystemCuts`** (static, opt-in): an installed family (found through `FindFamily`, not a registered web font) keeps every cut
  asked for — `Get('Georgia', 400, italic)` after `Get('Georgia', 400, regular)` registers and returns the italic cut instead of the first
  cut registered under the name (the dream card's `font:italic 22px Georgia` drew upright).

### Final pass (`[wyrdmark-fp-ui]`, 2026-11-28)

Four opt-in Gui features (gate `dotnet run tools/check_css_fpui.cs`, headless; the WYRDMARK UI switches the CSS ones on in
`WmUi.Init`, every other UI is unchanged):

- **`UiStyleSheet.CssPercentMinMax`** (`@ui percent-max;`): `max-height` with a percentage or a `calc()` holding one
  (`max-height: calc(100% - 200px)`, the map legend's rule in `mapWidget.css`) resolves against the containing block's height — an
  absolutely positioned box against its parent's box, an in-flow / flex item against its parent's height when that is definite (a set
  `height`, or anchors that stretch it); an auto-height parent makes it `none`, as in CSS. The cascade is CSS's: a later px / `none`
  rule clears an earlier percentage and a later percentage overrides an earlier px (`UiStyle.MaxHeightPct` beside `MaxHeight`;
  `Box.MaxH(ctx, containing)` at the four clamps: `Measure`, `MeasureWithWidth`, `ResolveOwnSize`, the flex item's max). Off (the default) the
  percentage is parsed — the "bad length" warning is gone — but ignored, so every box lays out exactly as when the declaration was
  refused (the gate compares the whole layout against the sheet without the percentage rules). `max-width` / `min-*` percentages stay
  px-only (no WYRDMARK rule uses them).
- **`UiTextField.Mask`** (`char?`): `<input type="password">` — the field draws the mask character once per letter (`DisplayText`), the
  caret and selection keep their indices (same length), Cmd/Ctrl-C / X copy nothing. Unset = a text field as before. The Join screen's
  password field uses `'•'`.
- **`UiStyleSheet.CssRoundSides`** (`@ui round-sides;`): per-side border colours on a round box (a square with `border-radius: 50%` —
  the CSS spinner `.mn-spin`: a faint ring with a gold top quarter) draw as the ring's four quarters (`UiDraw.Arc`, butt caps), each side's
  colour between the corner diagonals as the browser does, turned with the box's own `rotate` (a box under a transform list is turned by
  its layer). Off (the default) the sides stay the straight strips at the box's edges (a square frame).
- **`UiDraw.Arc` butt caps** (a shader fix, no flag): past the sweep the arc's distance field is now the distance to the nearer end ray
  (a continuous field); it was a flat 1e4, which made `fwidth` huge along the end rays and drew half-covered lines from the centre to
  the quad's corners (the spinner's quarters showed an X; WYRDMARK's butt-capped HUD rings had the same lines). Round caps (every MALLEUS
  arc) are untouched.
- **`UiStyleSheet.CssKeyframeRotate`** (`@ui keyframe-rotate;`): a keyframe's `transform: rotate(…)` drives the box's drawn rotation with
  the animation's timing (`@keyframes mnSpin { to { transform: rotate(360deg) } }`, 1.1 s linear infinite: the spinner turns); the
  angle where a frame does not say is the box's own. Off (the default) keyframes animate opacity only, as before. `Box.DrawnRotation`
  reads the angle drawn this frame. Translate / scale keyframes (the TS entrance slides `whIn`, `plIn` …) are still opacity-only.

### Retained layers and Canvas2D fast paths (`[wyrdmark-perf-ui]`, 2026-11-28)

The P3 performance pass: the same pixels, drawn once instead of every frame. Gates `dotnet run tools/check_ui_retain.cs` (GPU, WebGPU +
GL: retained vs immediate read-backs texel by texel, and exactly which layers a change redraws) and `dotnet run tools/check_canvas_fast.cs`
(headless: the Canvas2D fast paths byte for byte against the general code).

- **Retained layers** (`Gui/Render/UiDraw.Record.cs`, `Gui/Render/UiCompositor.Retain.cs`). Every box that needs an offscreen layer
  (`filter` — drop-shadow chains, blur, colour matrices —, `mask-image`, `mix-blend-mode`, a rotating / mirroring transform, the
  `@ui round-clip` overflow clip) owns a `UiLayerCache`. While the layer is open UiDraw does not draw: `Flush()` appends the queued
  instances and the textures they sample — each with its content version — to the layer's recording (its display list); a nested layer
  that cannot be composited in the batch is recorded as a composite op (its result, version, mask, matrix, blend, transform and the
  draw state). At the layer's end the recording is compared with the last one rendered (instances byte for byte, the same textures at
  the same versions, the same nested ops, the same filter / target size / pixel ratio): equal → the cached result is composited and
  nothing else runs (no render-target switch, no clear, no blur / shadow pass); different → the recording is replayed into the target
  (exactly the immediate path's draws) and the filter chain runs once. Nothing has to report a change: anything that would draw a
  different pixel changes the recording (a text, a colour, a transition or animation step, a canvas upload, a texture rewritten, a
  nested layer). A layer moved on screen without changing its content is reused (its content is recorded relative to the layer).
- **What a recording trusts**: a `Texture`'s `ContentVersion` (every upload bumps it — `Texture.Update` / `UpdateLayer` / `SetLayers` /
  `UploadLevel` now do too), the compositor's own targets (their own versions), and the engine's atlases (glyph pages, font atlases,
  gradient ramps: a draw's own lookup places what it samples there in the same frame). A render target's texture, a raw GL handle or a
  texture never uploaded makes the recording *volatile*: that layer is drawn every frame, as before. Only subtrees of native boxes are
  recorded (`UiLayerCache.Recordable`: a legacy SpriteBatcher widget, a `backdrop-filter` or a legacy `TooltipBehavior` below keeps the
  layer immediate); a custom `DrawContent` inside a filtered / masked box must draw through UiDraw (every engine and game widget does).
- **Composited in the batch**: a layer without a mask, trailing colour matrix, blend mode or opacity whose transform keeps it an
  axis-aligned rect (none, or translate / positive scale) is drawn as a premultiplied image instance (`UiDraw.LayerImage`, the image kind
  with `q.x = 1`: no premultiply) inside the HUD's own batch — the compositing shader's arithmetic for that case (× 1, the same clip
  test). The others go through the compositing shader as before, now without breaking the render pass.
- **Memory**: an entry keeps one target (its result); filter intermediates are pooled; an entry not drawn for 240 root renders gives its
  target back and pooled targets idle for 600 are freed (the pool used to keep every size it ever made).
- **Switches and checks**: `UiCompositor.Retain` (`BDV_UI_RETAIN=0`: every layer every frame, the A/B of benches and gates);
  `BDV_UI_RETAIN_VERIFY=1` re-renders every cache hit as a miss would and compares the two results texel by texel, and draws every
  in-batch layer both ways and compares (`[ui-retain] MISMATCH …`); `BDV_UI_LAYERS=n` prints the layer census every n root renders
  (each layer's size, hits, misses, why a volatile one is; the pool's targets and MB); `UiCompositor.LastFrame` (layers, drawn, hits,
  in batch, passes, shader composites). WYRDMARK game board (7 routes, before / after interleaved, with the Canvas2D work below):
  −2.7 to −3.5 ms a frame on every route (spawn 13.14 → 10.25, dungeon 11.28 → 7.81), render passes 66–79 → 20–28, render CPU
  −0.7 to −1.4 ms, footprint −380 to −530 MB; the HUD costs 0.38 ms at spawn (was 3.6). The verify mode found 0 mismatches over
  ~12 000 hits on the WYRDMARK hud, menus, in-game, map and game tours and 581 on MALLEUS's hud tour. MALLEUS's HUD (its candle
  flame and glow are animated, so they redraw every frame): 4 interleaved rounds, interval 8.78 → 8.73 ms, render CPU 2.80 → 2.70 ms.
- **Canvas2D fast paths** (`Canvas2D.FastPaths`, on by default; off = the general code and a fresh buffer per call): the bicubic
  sampler ('high' smoothing, magnified `drawImage`) keeps its exact expressions but accumulates the four channels in one SIMD vector
  (lane-wise mul + add, no fused multiply-add), precomputes the clamped taps, computes a row's vertical weights once when the image is
  not rotated, and reuses the 16 texels while consecutive pixels share them (a magnified image); an unrotated image rect (`BlitRect`
  through an `ImageShader`) is shaded row-parallel — every pixel shaded and blended once from its own texels and destination, so the
  rows are independent and the bytes the same; `clearRect` on whole device pixels without a clip mask is a memset (the Clear blend at
  full coverage stores 0); clip masks are recycled when no state can reach them (`clip()` replacing one, `restore()` dropping one), the
  layer of a destination-in / shadowed draw, its shadow plane and the blur scratch are reused, the margined layer is composited in place
  (no crop copy); a text draw's glyph paths, outline and merged path are the canvas's own; blur kernels are cached per sigma. A
  minimap-like sheet: 33.5 → 4.7 ms, 845 → 11 KB per sheet; in the game (boss route, the minimap redrawn while the player is knocked
  about): frames over 33 ms 25 → 0, p99 56.7 → 25.2 ms, 141 → 19 KB a frame; the sailing wind rose 1.23 → 0.64 ms and 46 → 9 KB a
  frame. The parchment map pages (Canvas2D throughout) are byte-identical before and after.
- **Drawing tools on first use** (`Canvas2D.Tools.cs`): the edge lists, strokers, paths and blitters a canvas keeps for its next drawing
  (about 80 KB) are made with its first drawing. A canvas that only holds a finished picture (`FromImage`, `putImageData`) has none:
  SLOWFIN keeps 1,353 canvases, 137 of them draw, and its live heap went from 515 to 395 MB. `BDV_CANVAS_TOOLS=eager` makes them at once,
  as before, to compare.
- **Found, not changed** (it would change pixels): the rounded overflow clip of a box with a border and a *percentage* radius
  (`border: 3px solid; border-radius: 50%; overflow: hidden` under `@ui round-clip`) is not rounded — `RenderBody` grows the stored
  radius by −border before resolving it, and a percentage is stored negative (`CssParser.RadiusValue`), so it clamps to 0 and the
  children get the plain rectangle clip. No WYRDMARK or MALLEUS rule has that combination today (the medallion's well has no border).

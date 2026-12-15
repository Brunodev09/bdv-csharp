## Game UI (styled boxes, game widgets, drag & drop)

Build a game UI the way you'd build it in HTML/CSS: **`Box` is a `<div>`** with CSS-like style
(gradients, borders, radii, shadows, glows, nine-slice images, padding, flex/grid layout, text
styling) and DOM-like events. On top sit ready game widgets: inventory grid, equipment slots, bars
with lagging damage, cooldown wedges, compass, damage numbers, toasts, kill feed, modals, tabs.
Everything draws through one SDF shader in strict painter's order — a full HUD + inventory is
**~8 draw calls and < 0.5 ms CPU**, crisp at any DPI.

```csharp
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
using BdvEngine; using BdvEngine.Gui;
var ui = new Root();
Sketch.Run(
    setup: w =>
    {
        ui.ScaleMode = CanvasScaleMode.ScaleWithScreenSize;   // design at 1600×900, scale to the window
        Fonts.Load("display", "Luminari");  Fonts.Load("body", "Avenir Next");  Fonts.Load("body", "Avenir Next", 700);
        UiTheme.DisplayFont = "display"; UiTheme.BodyFont = "body";
        ui.Styles.AddCss(UiTheme.DarkFantasyCss);              // .panel .title .btn .primary .divider ...
        var panel = ui.Add(new Box().Class("panel").At(Anchor.TopRight, -20, 20).W(320));
        panel.Add(new Box("Inventory").Class("title"));
        panel.Add(new UiButton("Close").OnClick(() => panel.Visible = false));
    },
    update: (w, dt) => ui.Update(w, dt),    // live input, screen space
    hud:    w => ui.Render(w));             // the HUD pass: never tonemapped, always on top
```

`ui.Update(w, dt)` / `ui.Render(w)` work for 2D and 3D games alike (window pixels, whatever the
camera does). Classic 2D games that render UI from `Render(shader)` keep using
`Update(camera, vw, vh)` / `Render(camera, vw, vh)`.

### Box: style in code or CSS

```csharp
var card = new Box()
    .Css("layout: column; gap: 8px; padding: 14px; border-radius: 6px;" +
         "background: linear-gradient(180deg, #241b14, #0f0b08); border: 1px solid #6b5230;" +
         "box-shadow: 0 12px 32px rgba(0,0,0,.6), inset 0 0 18px rgba(201,161,74,.18)")
    .Hover("border-color: #e0c070; box-shadow: 0 0 14px rgba(224,192,112,.4)")
    .Transition(0.12f);
// same thing, fluent:
new Box().Column(8).Pad(14).Radius(6).Gradient(180, a, b).Border(1, c).Shadow(0, 12, 32, black).InnerGlow(gold, 18);
```

**Layout:** `.Row(gap)`, `.Column(gap)`, `.Grid(cols, gap)` (or `grid-template-columns: 64px 1fr 2fr`),
`.Stack()` (children layered), default *absolute* (children use X/Y/anchors as before).
`.Justify(...)`, `.Align(...)`, `.AlignSelf(...)`, `.Grow(n)` (CSS `flex: n`), `.WrapItems()`,
`.Pad(...)`, `.Margin(...)`, `.Size(w, h)`, `.W(...)`, `.H(...)` (px, `Sizing.Percent`, `Sizing.Flex`,
`Sizing.Auto`), `.MinSize/.MaxSize`, `.Absolute()` (out of flow), `.Scroll()` / `.Clip()`.
A box with no size **sizes to its content** (text + padding, or its children).

**Visuals:** `background` (colour, `linear-gradient(angle|to side, …)`, `radial-gradient([circle] [at x% y%], …)`,
up to 3 stops; [malleus-sweep] a one-layer shorthand with a colour AND a gradient — `#d9c7a0 radial-gradient(…)` — paints the
colour under the gradient: `Paint.Over(colour)` composites each stop over it, exact for CSS's premultiplied interpolation), `border`, per-side `border-top` / `-right` / `-bottom` / `-left` (+ `-width` / `-color`; a strip on
that edge over the uniform border, taking room with `CssBorders`), `border-radius` (4 corners), `box-shadow` (lists, `inset`), `glow` /
`inner-glow` shorthands, `outline` + `outline-offset`, `opacity` (cascades), `transform: scale() translate() rotate()`
(scale applies to the whole subtree), `filter: grayscale(1)`, `transition: .15s`.
Images: `.Image(tex, ImageFit.Contain|Cover|Stretch|Center)`, `.NineSlice(tex, insets, scale)`, `.Uv(...)`.

**Text** (inherits like CSS): `font-family`, `font-size`, `font-weight` (synthetic bold when the face
has no bold cut), `color`, `letter-spacing`, `line-height`, `text-transform`, `text-align`,
`vertical-align`, `white-space: nowrap`, `text-overflow: ellipsis`, `-webkit-line-clamp`,
`text-shadow` (a second 0-offset shadow becomes a glow), `-webkit-text-stroke` (outline), `rich: true`:
`"Deal <c=#ff8800>fire</c> damage <b>now</b>"` (`<color=…>`, `<b>`, `<font=name>`).

**States:** `:hover :active :focus :disabled :selected :drop-ok :drop-bad` — in CSS rules, or
`.Hover(css)`, `.Pressed(css)`, `.WhenSelected(css)`, `.WhenDisabled(css)`… `:hover` applies to every
ancestor of the hovered element, as in CSS. `box.Enabled = false` → `:disabled`, clicks swallowed.

### Stylesheets

```csharp
ui.Styles.AddCss(".slot { border: 1px solid #4a3c2a } .slot:hover { border-color: #d6b26a }");
ui.Styles.LoadCss("ui/theme.css", watch: true);       // edit + save → applies live
```

Selectors: `.class`, `#name` (`Element.Name`), a type (`Box`, `InventoryGrid`, `TooltipPanel`,
`UiButton`, `TabButton`, `ModalPanel`), each with one optional pseudo-class; comma lists OK.
Precedence: widget default < type rule < class rules (in `Classes` order) < `#name` < inline
`Style`; then the same layers' state rules. **No compound selectors** (`.btn.primary`): give the
element both classes (`"btn primary"`) and write `.primary` after `.btn`.

**Browser-parity extras** (`[malleus-kernel]`, used by the MALLEUS theme port; all opt-in or no-ops for older sheets):

- CSS custom properties: `:root { --ink: #1d140c }` (or any rule / inline style) defines, `var(--ink)` /
  `var(--ink, #000)` substitutes when the declaration is parsed. One process-wide value per name
  (`CssParser.Variables`), not the per-element cascade: define variables before the rules using them.
- `font-family` stacks: `'IM Fell English', Georgia, serif` picks the first family that is loaded
  (registered with `Fonts.Load*`), else the first entry.
- Lengths: `px`, `em`/`rem` (16 px), viewport units `vh` / `vw` / `vmin` / `vmax` (the logical UI viewport, resolved
  when the declaration is parsed: a sheet added at startup takes the window size then) and `min()` / `max()` /
  `clamp(lo, val, hi)` over lengths — so DOM CSS such as `width:min(620px,94vw);padding:clamp(8px,2.2vh,26px)` ports
  verbatim (gate: `tools/check_css.cs` "[malleus-church]" section).
- `ui.Styles.CssBorders = true` (or `@ui borders;` in a sheet): borders take room like CSS
  `box-sizing: content-box` (padding grows by the border width). Default off (engine borders overlay).
- `text-shadow` blur on coverage-atlas fonts (`Fonts.LoadAtlas` multi-size JSON) is a real Gaussian
  (was ignored: only SDF fonts blurred).
- Light text weight on coverage atlases: `UiDraw.TextGamma` (coverage exponent for light colours,
  1 = off) and `UiDraw.TextDilate` (luminance-weighted stroke dilation in device px, 0 = off) approximate
  Chrome's macOS font smoothing for the pre-rendered atlases only (a second copy shifted by a fraction of a pixel:
  it smears). Outline fonts (below, `[malleus-fonts]`) don't need them; MALLEUS no longer sets them (`--fonts atlas`
  restores the old path for A/B).
- `ClassList.Add` of a class already present no longer allocates (safe for per-frame toggles).
- `[malleus-hud]` The rest of what a browser stylesheet needs — `calc()` / `min()` / `max()` / `clamp()` / `vw` / `vh`, `@media`,
  `@keyframes`, timed `transition`s, per-side longhands cascading per side, the `font` shorthand, `::before` / `::after` /
  `::first-letter`, layered backgrounds and N-stop gradients, `border-style: dashed / dotted`, transform lists, `filter`,
  `mask-image`, `mix-blend-mode`, `backdrop-filter`, `visibility`, `float`, CSS grid, inline boxes with padding / borders, normal
  flow for mixed block + inline content, replaced `img` / `canvas` sizing, stacking contexts — and `Box.PointerDown` /
  `Box.Wheel` (bubbling), `Box.DoubleClick`, `Root.Pointer`, `UiMarkup` (HTML strings → boxes), `UiTextField`:
  **docs/native/hud.md** (gate `tools/check_css_hud.cs`).
- `[malleus-glue]` **Lists and scrollbar parts** (gate `tools/check_css.cs`, section "lists / ::marker / ::-webkit-scrollbar"):
  - `display: list-item` (`UiMarkup.UserAgentCss` makes `li` one; `ul` / `ol` get Chrome's `margin: 1em 0; padding-left: 40px`)
    gets a generated `::marker` child (`Box.Marker`): `list-style-type` `disc` / `circle` / `square` are drawn shapes sized and
    placed as Chrome's (bullet ⌊(⌊2A/3⌋+1)/2⌋ px from the font ascent A, ⌊2A/3⌋ + 7 px before the content, on the first line);
    `decimal`, `decimal-leading-zero`, `lower-` / `upper-roman`, `lower-` / `upper-alpha` are text ("3. ") ending at the content's
    start; nested `ul` → circle → square; `list-style: none`; `li::marker { color; font-* }` rules style the marker. Rebuilt only when
    something it depends on changes. Not supported (MALLEUS never uses them): `list-style-position: inside`, `list-style-image`,
    `::marker { content }`, `<ol start>` / `counter-reset`.
  - `::-webkit-scrollbar` / `-thumb` / `-track`: as Chrome ≥ 121 — they style the bar only while `scrollbar-width` and
    `scrollbar-color` are both `auto` (width, track / thumb background, thumb `border-radius`; a classic bar flush with the box, no
    hover tint); next to the standard properties (the MALLEUS hud's `.hud-scroll`) they are ignored.
  - `border-collapse: collapse | separate` parses and inherits. The Gui's tables are blocks / grids of cells with no
    `border-spacing`, which is what `collapse` gives borderless cells in a browser (MALLEUS's only use).
  - Not implemented, unused by MALLEUS's CSS: percentages mixed with other units inside `min()` / `max()` / `clamp()` (the TS CSS only
    mixes px with vw / vh there), `border-spacing`.

### Fonts

```csharp
Fonts.Load("display", "Luminari");                    // system family
Fonts.Load("body", "Avenir Next", weight: 700);        // same name, another weight (TTC faces searched)
Fonts.LoadFile("runes", "assets/fonts/Runic.ttf");     // a TTF you dropped into assets/fonts/
```

No font files ship with the engine. Families resolve from `assets/fonts/` then the OS font folders;
a missing family warns once and uses `Fonts.Default` (Avenir Next → Helvetica Neue → Segoe UI →
Arial → DejaVu Sans). Glyphs are baked on first use into a **signed-distance-field atlas** — one
atlas serves every size (crisp 9 px → 100 px+, any DPI) and gives outlines/glows for free. Missing
symbols fall back to a system symbol font. Measure without drawing: `TextLayout.Measure(text, style)`.

#### Text the way a browser draws it (`[malleus-fonts]`)

```css
@font-face { font-family: 'IM Fell English'; font-style: italic; font-weight: 400; src: url(../fonts/imfellenglish/IMFellEnglish-Italic.ttf); }
```
```csharp
Fonts.LoadWebFont("Cinzel", "assets/fonts/cinzel/Cinzel-Bold.ttf", weight: 700);   // the same from code
Fonts.DefaultRendering = GlyphRendering.Outline; Fonts.DefaultShaping = true;      // every TTF face loaded from now on
face.Rendering = GlyphRendering.Outline; face.Shaping = true; face.BrowserMetrics = true;   // one face
```

A stylesheet's `@font-face` rules (or `Fonts.LoadWebFont`) register a TTF under its CSS family with three switches a
browser has on (each also settable per face, or for all new faces through `Fonts.DefaultRendering` / `DefaultShaping`):

- **`GlyphRendering.Outline`**: glyphs are rasterised from the outlines at the **exact device size** (font size ×
  pixel ratio × the current `UiDraw` transform scale, quantised to 1/64 px) into A8 masks cached in `GlyphCache`, and
  drawn 1:1 on device pixels — never a scaled bitmap, also under `transform: scale()` / tweens. Pens are rounded to
  ¼ device px (four masks per glyph and size, Chrome's macOS subpixel positioning), baselines to whole device px.
  The masks come from the canvas rasteriser (Skia's analytic coverage at 1/16-px rows) with CoreText's font
  smoothing (the outline grown by `Canvas2D.SmoothingDilation` × `GlyphCache.SmoothingScale`, upward), Chrome's
  synthetic bold (`GlyphCache.FakeBold*`: nothing at 15 device px, ≈ 0.3 px at 30, ≈ 1.6 px at 92 — measured) and
  synthetic oblique for a face without an italic cut; the shader applies Skia's luminance pre-blend for the text
  colour (light text on dark is heavier, the tables in `CanvasRaster/TextGamma.cs`). Shadows / glows are the mask
  blurred with Skia's Gaussian (σ = blur / 2); outlines are stamped copies.
  `GlyphCache`: R8 pages of 2048² split into 512² plots, least-recently-drawn plot evicted when `MaxPages` (4) are
  full (never one drawn this frame); new glyphs rasterise on the main thread within `FrameBudgetMs` (2 ms) a frame,
  past it on worker threads (the glyph's nearest cached size stands in meanwhile); `PrewarmStylesheet(sheet, dpr)`
  rasterises a stylesheet's (family, size) pairs on workers at load. Lookups and drawing allocate nothing.
  `GlyphCache.Report()` prints its counters.
- **`Shaping`**: runs of text go through the font's OpenType tables (`OpenTypeLayout`): GSUB `ccmp locl rlig rclt
  calt clig liga` (single, multiple, ligature, context, chaining, extension, reverse lookups; GDEF lookup flags)
  and GPOS `kern` (pair formats 1 / 2, single, contextual), else the legacy `kern` table — HarfBuzz's defaults
  (Chrome). As in Blink, `letter-spacing` ≠ 0 turns `liga clig dlig hlig calt` off (`rlig` stays). A ligature keeps
  one placed glyph per character (invisible ones at its end), so wrapping, carets and ellipses still count characters.
  Canvas `fillText` / `measureText` shape the same way for such faces.
- **`BrowserMetrics`**: Blink's line metrics — ascent and descent rounded to whole px at the font size, `line-height:
  normal` = their sum + the rounded line gap, the half-leading floored onto the ascent (`TextLayout.BaselineInLine`).

Gate: `dotnet run tools/check_text_exact.cs` — shaping, layout, the masks' 1:1 quads at DPR 1 / 2 and under a
scale, ¼-px phases, no per-frame allocation, and 17 lines of MALLEUS's fonts (sizes, weights, synthetic bold, light on
dark) against crops headless Chrome made from the same TTFs (`tools/baselines/text_exact/`, `sketches/text_exact_demo.cs`):
ink within ±7 %, sharpness, alignment, mean difference. The atlas path (`Fonts.LoadAtlas`) is unchanged.

### Events, focus, pointer

```csharp
box.OnClick(() => ...);  box.OnRightClick(e => ...);  box.OnHover(enter, exit);  box.Tooltip("rich <c=#f2d58e>text</c>");
box.Focusable();         // Tab / Shift-Tab, arrow keys (spatial), Enter/Space click
if (!ui.WantsPointer) HandleWorldClick();   // pointer is over UI or a drag is in flight
```

Clicks **bubble** from the deepest box to the nearest handler. An invisible layout box is
click-through; a box takes the pointer when it paints something or has a handler
(`.NoPointer()` / `.BlockPointer()` override). Escape runs the topmost `ui.PushEscape` handler
(modals use it).

### Drag & drop

```csharp
icon.Draggable(s => new DragPayload { Data = skillId, Ghost = new ItemIcon(tex), GhostWidth = 48, GhostHeight = 48 });
slot.DropTarget(accepts: p => p.Data is string, onDrop: p => Bind(slot, (string)p.Data!));   // :drop-ok / :drop-bad
```

Starts after 5 px of movement, ghost follows the cursor above everything, **Escape or right-click
cancels** (`payload.OnCancel`), `payload.StartShift/Shift/Ctrl/Alt` carry modifiers. Custom
widgets implement `IDragSource` / `IDropTarget`. `ui.Drag.Begin(payload)` starts a click-to-carry drag.

### Game widgets

```csharp
var bag = new InventoryGrid(10, 6, cellSize: 48);              // w×h footprints, stacks, rarity tints
bag.TryAdd(new InventoryItem("Ashbringer", PlaceholderIcons.Get(IconKind.Sword)) { W = 1, H = 3, Rarity = ItemRarity.Legendary, Kind = "weapon" });
bag.ItemTooltip = item => MyTooltip(item);                       // any element; TooltipPanel = the standard frame
bag.ItemRightClicked = (item, e) => stash.TryAdd(bag.Remove(item));
var weapon = new EquipmentSlot("weapon", 72, 144) { Placeholder = "Weapon" };
```

Drag an item: green footprint = place / merge / swap, red = blocked. Dropping on exactly one item
merges matching stacks (overflow goes home) or **swaps** (the other item goes where the dragged one
came from — only offered when it fits there). **Shift-drag splits** a stack in half. Items move
between any grids and slots (`IItemContainer`).

| widget | one-liner |
|---|---|
| `ResourceBar(w, h) { Max, Value }` | `Value -= 40` → snaps, leaves a lagging ghost, flashes; heals preview then ease. `ResourceBar.Cast("Fireball", 1.5f)` = channel bar |
| `SkillSlot(tex, "1")` | `Trigger(6)` → radial cooldown wedge + countdown + ready flash; `Unusable`, `Charges`, `Highlight`; `{ Small = true, Debuff = true }` = status icon |
| `CompassStrip(w, h)` | follows the world camera (north = −Z); `AddMarker("Crypt", worldPos, color)` |
| `FloatingNumbers()` | `Damage(worldPos, 120, crit: true)`, `Heal`, `Spawn` — anchored through `Camera.WorldToScreen` |
| `ToastQueue()` | `Show(title, msg, ToastKind.Loot, icon)` — slide in, queue, fade + collapse |
| `KillFeed()` | `Add("Aldric", "Bone Archer", weaponTex)` |
| `Modal.Show(ui, title, body, new ModalButton("OK", Do, primary: true), "Cancel")` | dim + pop-in, Escape/backdrop close, focus trapped |
| `BigMessage.Show(ui, "Zone Cleared", "Area cleared")` | cinematic title, ornament lines, auto-removes |
| `ScreenFade` (put on `UiLayer.Tooltips`) | `fade.Through(0.4f, LoadLevel)`, `Out()`, `In()` |
| `TabView` / `TabBar` | `AddPage("Stash", page)`; sliding gold underline; `Changed` event |
| `UiButton(label, primary)` / `ItemIcon(item or tex, count)` / `TooltipPanel` | themed building blocks |

No art? `PlaceholderIcons.Get(IconKind.PotionRed)` (30 items/skills/status icons, drawn in code) or
draw your own with `IconCanvas` (anti-aliased circles/polygons/gradients → `Texture`).

### Tweens and timers (engine-wide, not UI-only)

```csharp
Tweens.FadeIn(panel, 0.2f);   Tweens.SlideIn(toast, fromX: 50, fromY: 0);   Tweens.PopIn(modalPanel, 0.9f);
Tweens.To(box, TweenProp.Scale, 1.1f, 0.15f, Ease.OutBack).Then(() => ...);
Tweens.Value(0, 1, 0.5f, v => glow = v);        // any float — gameplay too
Tweens.Delay(2f, SpawnWave);                     // setTimeout
var t = Tweens.Every(0.5f, () => regen++);       // setInterval → t.Kill()
```

`Tweens.Value` / `Delay` / `Every` are general-purpose: use them from gameplay code with no UI at all.
Tweens advance once per frame (several Roots never double-advance).

### JSON UIs

```jsonc
{ "type": "Box", "class": "panel", "anchor": "MiddleCenter", "w": "380px", "children": [
  { "type": "Text", "text": "Merchant", "class": "title" },
  { "type": "Box", "layout": "row", "gap": 10, "align": "center", "children": [
    { "type": "ItemIcon", "image": "icon:PotionRed", "value": 5, "size": "48px" },
    { "type": "Text", "text": "Healing Draught <c=#9a8a70>x5</c>", "rich": true, "flex": 1 },
    { "type": "UiButton", "text": "Buy", "class": "btn primary", "onClick": "buy", "tooltip": "40 gold" } ] },
  { "type": "Bar", "text": "Stock", "max": 20, "value": 13, "h": "16px" } ] }
```

Styled node types: `Box`, `Text`, `Image`/`Img`, `UiButton`, `Bar`/`ResourceBar`, `SkillSlot`,
`ItemIcon`, `InventoryGrid` (`columns`, `rows`, `cellSize`), `EquipmentSlot` (`kind`), `Compass`.
Keys mirror CSS (`background`, `radius`, `shadow`, `glow`, `font`, `fontSize`, `fontWeight`,
`letterSpacing`, `textTransform`, `hover`, `pressed`, `transition`, `tooltip`, `onRightClick` …) and
`"css": "…"` takes anything else. `"image": "icon:Sword"` uses a placeholder icon. Load with
`new HotReloadableUi(path, null, events, styles)` (live reload) or `UiLoader.FromJson(json, events)`.
Classic types (`Panel`, `Row`, `Label`, `Button`, …) are unchanged.

### Custom drawing

```csharp
UiDraw.Rect(x, y, w, h, color, radius: 6);
UiDraw.Box(rect, Paint.Radial(inner, outer), radii: 8, borderWidth: 1, border: gold);
UiDraw.Shadow(rect, 6, 0, 8, 24, 0, new Color(0, 0, 0, 160));
UiDraw.Image(tex, rect, UvRect.Full, tint);  UiDraw.NineSlice(tex, rect, 12, Color.White, 2f);
UiDraw.Sector(rect, 6, startDeg: 0, sweepDeg: 270, color);   UiDraw.Line(...); UiDraw.Diamond(...);
UiText.Draw("12", x, y, style);  UiText.DrawNumber(hp, 0, x, y, style);   // no allocation
```

Subclass `Box` and override `DrawContent` / `DrawOverlay` (both get the rect and alpha), `OnUpdate`,
`MeasureContent`, `DefaultStyle`. Coordinates are logical UI pixels.

### Numbers

Measured on the demo screen (3D scene + HUD + inventory + tooltip + toasts + kill feed + damage
numbers, 119 elements, ~1,400 shape instances): **8 UI draw calls, 0.21 ms update + 0.26 ms render
CPU, 0 bytes allocated per frame**. The gate's headless HUD + inventory: 0.2 ms/frame. A batch only
breaks after 8 distinct textures, or where a classic SpriteBatcher widget sits between styled ones.

### Gotchas

- **Design at a reference size**: `ScaleMode = ScaleWithScreenSize` (1600×900) — the OS may shrink a
  window that doesn't fit the screen, and fixed-pixel layouts then overflow.
- **Percent heights inside auto-height boxes resolve as auto** (as in CSS) — stretch with
  `AlignSelf(Stretch)` instead.
- **Opacity < 1 leaks bright text** through dark panels: 97% opaque over a white label shows it.
  Use fully opaque backgrounds for tooltips/panels over text.
- **Text-shadow blur / glow reach** is bounded by the SDF range (~3 px at 16 px text, ~6 px at 36 px).
- Clipping (`overflow: hidden/scroll`) clips styled content only; classic widgets inside a clipped
  box draw unclipped. Classic and styled widgets otherwise interleave correctly in one tree.
- A drag never starts from a `Box` without `OnDragStart`; nothing to configure for drop targets
  beyond `AcceptsDrop`/`OnDrop` (or `.DropTarget(...)`).
- Rich text tags parse only with `rich: true` / `.Rich()`.

Gate: `dotnet run tools/check_ui.cs` — drag & drop (move, swap, merge, overflow, split, invalid,
cancel, slots), layout, text, tooltips, focus, JSON, tweens, pixels and per-frame cost.
Demo: `dotnet run sketches/ui_game_demo.cs -- --shot shots/ui_game_demo.png --size 1600x900`
(`--state tooltip|modal|drag-ok|drag-bad|drag-swap|message|gate`; interactive keys I/M/F/T/H/K/1-6).

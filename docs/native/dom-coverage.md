# BdvEngine.Dom — layout coverage (MOTHLIGHT survey)

The survey behind the `dom-layout` work: every layout-affecting property / value in MOTHLIGHT's CSS (`src/**/*.css`, 69 files,
8.8k lines), the CSS in TS template strings, `style="…"` attributes and `style={{…}}` objects in `src/**/*.tsx` — 28.4k
declarations — checked against `BdvEngine.Dom`. "New" = implemented by this work (`src/BdvEngine/Dom/Layout/**`), compared
with Chrome by `tools/check_dom_layout.cs` (rects of every element of the test pages identical to Chrome within 1/64 px
text-width precision, plus the real pages under `tools/baselines/dom/layout/pages/`).

| Feature | Uses in MOTHLIGHT | Status |
|---|---|---|
| `display: flex / inline-flex` | 1006 / 68 | supported (existing); out-of-flow children now get the flex static position (aligned as the sole item); a column container with an auto height flexes its items into its `min-height` / `max-height` (the `min-height: 100%` page shells); `min-width: auto` is 0 for scroll containers only (an inline `<svg>`'s UA `overflow: hidden` lets it shrink, `overflow: clip` images keep their content size, a definite cross size transfers through the natural ratio) |
| `display: grid / inline-grid`, `grid-template-columns/rows`, `grid-column/row` spans, `grid-auto-rows` | 284 / 1, 273, 5, 27, 1 | supported (existing); out-of-flow children with auto insets get the grid static position (aligned in the content box by `justify-self` / `align-self`, auto → `justify-items` / `align-items`: `place-items: center` centres an absolute child as Chrome does); `grid-template-areas` / `grid-area` names: 0 uses |
| `align-items: baseline` in grids | 8 rules | **new** — the items of a row share their first baseline (shim counted in the row size) |
| `display: block / inline-block / inline / none / contents` | 258 / 92 / 4 / 19 / 12 | supported (existing) |
| `display: table`, `<table>` (105), `thead/tbody/tfoot/caption/col/colgroup`, `colspan/rowspan` (27), `border-collapse` (60), `border-spacing` (5), `align=` (2), `vertical-align` in cells (40), `table-layout` (0), `caption-side` (0), `empty-cells` (0) | 2 + 105 tables | **new** — Blink LayoutNG tables: anonymous boxes, auto / fixed column distribution, spans, percentages, row heights + baselines, captions, collapsed borders (resolution + painting), presentational attributes (`border`, `cellspacing`, `cellpadding`, `width`, `align`, `valign`, `bgcolor`, `nowrap`) |
| `float: left / right` (incl. `::first-letter { float: left }` drop caps) | 12 | **new** — exclusion space per BFC, lines shortened, floats placed as high as possible, BFC roots avoid floats, floats raise a BFC root's auto height, intrinsic sizes |
| `clear` | 4 | **new** |
| `position: sticky` (incl. sticky `th`) | 12 | **new** — scroll container content box / viewport, containing-block limits, table parts limited by their table; follows scrollTop |
| `position: absolute / relative / fixed` | 409 / 225 / 2 | supported (existing) |
| `@container (max-width…)`, `container-type: inline-size / size`, `container` | 4, 5 | **new** — rules were applied unconditionally before; now evaluated against the container's content box, restyle + relayout when it changes size; inline-size / size containment (BFC root, containing block, stacking context) |
| `display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: N` | 6 / 6 / 7 | **new** — line-clamped block (height to line N, "…" after its last character); `-webkit-box` children are not blockified (one anonymous item per inline run) |
| `word-break: break-word` / `overflow-wrap: anywhere` / `word-wrap: break-word` | 15 / 2 / 2 | **new** — words that cannot fit break between characters; anywhere / break-word lower min-content |
| `word-break: break-all` | 19 | supported (existing) |
| `columns: 2…4`, `column-gap`, `break-inside: avoid`, `column-span: all` | 9, 10, 3, 1 | **new** — Blink's column balancer (initial height = flow height / count, stretched by the smallest shortage), margins truncated at breaks, orphans / widows 2 for lines; blocks are not split inside (a gap: Chrome may split a long `li` between its lines) |
| `writing-mode: vertical-rl` | 3 | **new** — orthogonal flow roots (vertical-rl / vertical-lr) in horizontal parents: logical layout + quarter turn, Latin glyphs sideways; gaps: upright CJK (`text-orientation: upright` / mixed for CJK), vertical flex / grid / table containers, horizontal children inside vertical boxes |
| list markers: `ul / ol` (87), `list-style: disc / square / none`, `::marker` styles (3), `ol start / reversed`, `li value`, `details / summary` (5) | 30 | **new** — ::marker boxes (Chrome's shape markers for disc / circle / square / disclosure, text markers otherwise; inside / outside; the marker's ascent raises the first line), `list-item` counter |
| `counter-reset / counter-increment`, `content: counter() / counters()` | 2 / 2 | **new** — CSS Lists 3 scoping, styles decimal / decimal-leading-zero / alpha / roman / greek |
| `box-decoration-break: clone` | 2 | **new** — each line's fragment gets its own padding / border |
| `overflow: hidden / auto / visible`, `overflow-x/y` | 260, 34 | supported (existing) |
| `white-space: nowrap / pre-wrap / pre / normal` | 179 | supported (existing) |
| `text-overflow: ellipsis` | 53 | supported (existing) |
| `aspect-ratio` | 13 | supported (existing); SVG with both `width` / `height` attributes now takes their ratio (not the viewBox's), like Chrome |
| `<svg width height>` attributes | many | **new** — an outer `<svg>`'s `width` / `height` are CSS `width` / `height` presentation hints (SVG 2, Chrome; `%` too) |
| `ch` / `ex` units | 8 | **new** — the advance of `0` / the x-height of the element's own font (were 0.5em) |
| `inset`, `top/right/bottom/left` | 150, 600+ | supported (existing) |
| `place-items / justify-self / align-self / align-content` | 9 / 2 / 27 / 1 | supported (existing) |
| `min/max-width/height` incl. `calc()`, `%` | 400+ | supported (existing) |
| `vertical-align` lengths / keywords | 55 | supported (existing); checkbox / radio / range now sit on their border-box bottom, a textarea on its bottom margin edge (Chrome) |
| `text-indent` (incl. negative) | 5 | supported (existing) |
| `min-content / max-content / fit-content()` sizes | 0 | supported (existing) |
| `<br>` geometry | many | fixed — a `<br>` box sits at the end of its line, zero wide, as tall as its font (Chrome's rect) |
| closed `<details>` content | 5 | hidden (`display: none`); Chrome keeps it laid out under `content-visibility: hidden` (a rect, no paint) — only `getBoundingClientRect` of the hidden answers differs |
| `contain: layout paint` | 1 (a dev view) + the Veil's page view | supported (engine-scroll 2026-12-09): layout / paint containment = containing block of fixed boxes, stacking context, BFC; paint containment clips; `size` / `inline-size` as for `container-type` |
| `resize: vertical` | 6 | paint / input (textarea handle), not layout |

Remaining differences on the real pages come from fonts, not layout. The snapshots (`tools/baselines/dom/layout/pages/`,
made by MOTHLIGHT's `scripts/port/engine-dom-layout-snap.mjs`) drop `@font-face` and rename the web families to installed
fonts (Inter → Helvetica Neue, IBM Plex Mono / VT323 / Share Tech Mono → Menlo, …) so Chrome and the engine draw the same
faces. What still differs:
- the macOS fallback table (`Graphics/Canvas/Canvas2D.Fallback.cs`) picks other faces than Chrome for many symbols — `①` from
  Arial / Trebuchet / Verdana: Chrome Hiragino Sans, engine Songti SC; `✓ ■ ⌘ ⚠ ◆ ⬤` …: 4–18 of 25 probed symbols per family —
  which changes widths and, with `line-height: normal`, line-box heights by 2–3 px (laundromat steps, beacon weather alert);
- emoji advances (`📌` at 11px: Chrome 14, engine 8.25; flag `🇺🇸`) — ashtray icons, phonetrace search prefix;
- SVG `<text>` bbox heights (Chrome: rounded ascent + descent) and a few bold/italic Helvetica Neue widths (connectd, vanta);
- (fixed by dom-fixes) form-control intrinsic widths (`<input size>`, `<textarea cols>`) follow Blink's per-font rules: the
  width of "x" (rounded up from ½) for trusted families, "0" for WebKit's distrusted list (Helvetica, Times, Courier,
  Monaco, Gill Sans …), plus ascent − average for trusted fonts; number inputs: 20, or the digits of min / max / step plus
  the spin button. Measured against Chrome on 23 families at 13 / 16 px (one 1 px rounding miss: Tahoma 13 px input).

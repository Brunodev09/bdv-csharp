# BdvEngine.Dom — paint / text / event coverage (MOTHLIGHT survey)

What the MOTHLIGHT TS game (`bdv-architect/mothlight`, 8,800 lines of CSS in `src/**/*.css`, inline `style={{…}}` in `src/**/*.tsx`)
uses that is not box layout, checked against `BdvEngine.Dom` and Chrome (dom-text, 2026-12-01). Uses = occurrences in the CSS
(+ inline styles / code where noted). Gate: `dotnet run tools/check_dom_text.cs` (baselines: `tools/baselines/dom_text/make_baselines.sh`);
the visual survey page is `sketches/assets/dom/text/survey.html` (`sketches/dom_text.cs --page …` vs `probe_text.mjs`).

Status: **done** = added / fixed by dom-text and compared with Chrome; **ok** = was there, matches Chrome on the survey page;
**gap** = missing, with an owner / estimate.

## Text and fonts

| feature | uses | status |
|---|---|---|
| `@font-face { src: url(…) format('woff2'), url(…) format('woff') }` | 55 rules, 9 families (`assets/fonts/fonts.css`) | **done** — `WebFontFile`: WOFF 2.0 (Brotli, table directory, `glyf`/`loca` transform incl. overlap bitmap, `hmtx` transform), WOFF 1 (zlib), TTF/OTF; `format()` hints; sources tried in order; decoded on first use of a face; faces from memory (`FontFace.FromBytes`). All 110 MOTHLIGHT files decode (gate). |
| relative `url()` against the stylesheet | fonts.css, UNDERHOCK's window skins | **done** — `<link rel="stylesheet" href>` loads the file (through `DOM.urlResolver` / cwd) and is the sheet's base URL, for font faces and for pictures (`background`, `border-image`, `mask`…); `<style>` sheets use the document's base. |
| `unicode-range` (segmented faces) | every @fontsource rule | **done** — per character the last declared face of the matched segmented face covering it; the first available font (metrics) is the face covering U+0020. |
| `size-adjust` | UNDERHOCK's two handwriting faces | **done** — `WebFontFile.ScaleEm`: the face's em square is divided by it, so glyphs, advances and line metrics all grow (Chrome's widths within 0.08 px at 16–31 px; gate `tools/check_css_files.cs`). |
| CSS Fonts 4 weight / style matching, synthesis | Inter 400–700, Plex 400/600, Cinzel 400/700, 800/900 requests | **done** — style first, then the weight rules (400–500 look up to 500 first …); synthetic bold when ≥ 600 is asked of a < 600 face, synthetic italic for a normal face. |
| family fallback chain | `Inter, system-ui, sans-serif` … | **done** — Blink's FontFallbackList: each family of the list in order per character, then the macOS system fallback of the primary. |
| macOS system fallback (symbols, CJK, other scripts) | ① ⚠ ▾ ₿ ⏻ ☎ … on many sites | **done** (batch 2) — asked of CoreText as Blink does: `CTFontCreateForString` on the primary font's `CTFont` (from its file, or a web font's bytes), `LastResort` dropped, the pick mapped back to its file / collection face by PostScript name (`Graphics/Canvas/CoreTextFallback.cs`, P/Invoke, no package). 27 symbols × 11 families = Chrome (gate). The measured cascade tables stay as the fallback when CoreText cannot be asked (`BDV_CT_FALLBACK=0`, other OSes). A pick stb_truetype cannot read is drawn through CoreText (2026-12-08, `Graphics/Canvas/CoreTextFace.cs`: cmap, metrics, advances, boxes and outlines from the `CTFont` at the em size, `CTFontCreatePathForGlyph` → the same glyph rasteriser). The case: PingFang UI, the CJK / full-width fallback of the system fonts, ships only Apple `hvgl` outlines on macOS 27 (＋ ％ 中 had fallen to a stand-in font). check_dom_text checks it. |
| colour emoji | 🔒 🧅 ⏱ ⏻ 👍 ❤️ 🖼 🇺🇸 … | **done** (batch 2) — Apple Color Emoji `sbix` PNG strikes (`Dom/Typography/ColorGlyphs.cs`, read from the mapped font) in DOM text and canvas `fillText`: emoji presentation / VS16 → the emoji font first (Chrome's FontFallbackPriority), else when CoreText picks it; Chrome's sizes (E = 1.25·s up to 16 px, s from 24 px), advances (E rounded), line metrics at E, whole-pixel placement (bottom 0.25·s → 0.125·s below the baseline, measured on 🟥 10–48 px); skin tones, flags, keycaps, tag flags and ZWJ sequences that are single glyphs, found by glyph name. A strike that leaves the glyph out (🤝 has none at 20 / 26 / 40 / 48 / 52 ppem) falls back to the next bigger strike with one, else the nearest smaller, like CoreText ([casino]). ⏱ / ⏻ without VS16 are STIX Two Math outline glyphs in Chrome (CoreText's pick), not emoji. **gap**: sequences the font composes in `morx` from several layered glyphs (👨‍👩‍👧 families, mixed-tone couples) draw as their parts; COLR/CPAL fonts (none on macOS). |
| shaping of web fonts | all text | **done** — runs of a web font go through `OpenTypeLayout` (GPOS kerning, GSUB `liga`/`calt`…, ligatures off with letter-spacing, GPOS offsets painted). Text widths = Chrome within 0.03 px on all 9 families (gate). |
| glyph raster of web fonts | all text | ok — same CoreText-like outline raster as system fonts; fonts page mean \|Δ\| 1.17 (residual: x-height edge rows ±1 level, the same tuning as system fonts). |
| `font-variant: small-caps` | 10 (`font-variant*`) | **done** (fixed for web fonts: synthesised capitals are no longer swallowed by OT runs). |
| `font-variant-numeric: tabular-nums` | 9 | ok |
| `-webkit-text-stroke` | 1 (+ captcha) | **done** — glyph outlines stroked with the path stroker (centred, miter, no text contrast), also with a transparent fill (was invisible). |
| `-webkit-text-fill-color` | 6 | **done** (new property; `background-clip: text` gradients show through a transparent fill). |
| `background-clip: text` on inline boxes | 10 | **done** (the gradient tile is the inline box's fragments; was skipped). |
| `text-decoration` line / colour / thickness | 133 | ok |
| `text-decoration-style` dotted / dashed / double / wavy | 2 (`underline dotted`) | **done** |
| `text-underline-offset` | 1 | **done** (new, inherited) |
| decorations of selected text | — | **done** (the highlight's colour, Blink's highlight painter) |
| `::marker`, `list-style-type` disc / circle / square / decimal / alpha / roman, `ol start/reversed`, `li value` | 3 `::marker`, `list-style` 30 | **done** — outside markers painted at the first line's baseline (symbol: ascent·⅔ + 8 px before the content edge; counters end at it) in the ::marker style. `list-style-position: inside` and `list-style-image`: gap (not used). |
| CSS counters (`counter-reset/increment`, `counter()` in `content`) | 4 (death screen numbering, ghostpaste line numbers) | **gap** — `counter()` renders "". Generated content in StyleCompute + the box builder (dom-layout's files); ~150 lines. |
| `::first-letter` | 3 | ok; with `float: left` the drop cap needs floats (dom-layout). |
| `::placeholder` | 7 | ok |
| `text-overflow: ellipsis` | 53 | ok |
| `-webkit-line-clamp` + `display: -webkit-box` | 7 | **gap** (layout: -webkit-box is laid out as a row flex box and does not clamp) — dom-layout. |
| `writing-mode: vertical-rl` | 2 | **gap** (layout) — dom-layout, large. |
| `columns` / `column-gap` | 2 (+5 inline) | **gap** (multi-column layout) — dom-layout. |
| `@container` / `container-type` | 4 | **gap** (rules apply unconditionally) — style + layout. |
| `word-break`, `overflow-wrap`, `text-indent`, `tab-size`, `white-space`, `letter-spacing`, `text-transform` | 33 / 2 / 5 / 1 / 177 / 646 / 199 | ok |
| `text-shadow` | 143 | ok |
| `caret-color` | 2 | ok (fields) |

## Paint

| feature | uses | status |
|---|---|---|
| `mix-blend-mode` | 32 (multiply 16, screen 12, overlay 2) + 1 inline | **done** — all 16 CSS modes (separable + hue / saturation / color / luminosity, plus-lighter) composited in the layer shader against a copy of the target under the layer; every stacking context with a blending child is an isolated group (Blink); no resample / atlas shortcut for blend layers. Gate: 16 modes + stamp + glow + isolated group, mean \|Δ\| 0.47. |
| `background-blend-mode` | 0 | not used — not implemented. |
| `isolation` | 0 | ok |
| `filter` functions (blur, brightness, contrast, drop-shadow, grayscale, hue-rotate, invert, saturate, sepia) | 110 | ok |
| `filter: url(#svg-filter)` on HTML (`#mlfx-crt`, `#mlfx-desk`, `#mlfx-take`: feImage + feTile + feDisplacementMap + feColorMatrix + feOffset + feBlend screen + feGaussianBlur + feComposite arithmetic) | 1 CSS + fx/svg.ts | **done** (dom-filter) — a GPU filter-graph executor on the element's composited layer (`Paint/FilterGraph.cs`, `FilterChain.cs`, `FilterGpu.cs`, `FilterExec.cs`): all 17 primitives, regions / units / subregions, linearRGB, url() + CSS function chains; one generated shader per graph structure, parameters as uniforms, the layer's source kept so an attribute animation re-runs only the graph. Gate `tools/check_dom_filter.cs`: 50 primitive cells + 23 region / chain cells ≤ 1.0 mean \|Δ\| (turbulence ≤ 3.9); the MOTHLIGHT desktop with CRT + warp + tear + RGB split 1.12. Chrome crops the warp tile (feImage placed left of the desk) to the filter region — so does the engine. |
| SVG `filter` / `mask` / `clip-path` inside SVG (`apparitions/SigilSvg.tsx` turbulence displacement, `title/logo.tsx` mask + bloom, `sites-b/pillbox.tsx`, `sites-d/vanta` clip-paths) | 5 files | **done** (dom-filter) — `SvgFilter.cs` (CPU, every primitive, Chrome's semantics), `SvgClipMask.cs` (clip-path / mask on SVG elements; `clip-path: url()` / `mask: url()` on HTML). Logo 0.9, clips / masks 0.26, the sigil 1.5–2.0 (feTurbulence sampled like Skia: `(u + 0.5) · baseFrequency`). |
| `backdrop-filter` | 5 | ok |
| `mask` / `-webkit-mask` / `mask-image` (SVG data-URL icons, gradients, radial, repeat-x) | 31 | ok |
| `clip-path` | 14 | ok |
| `outline` / `outline-offset` | 38 / 3 | ok |
| `box-shadow`, gradients, `border-radius`, `opacity`, transforms | — | ok |
| `image-rendering`, `object-fit`, `aspect-ratio` | 4 / 66 / 12 | ok |
| `accent-color` | 7 | ok (checkbox / range); a checked radio's dot is drawn as a ring (minor). |
| `scrollbar-width` / `scrollbar-color` / `::-webkit-scrollbar*` | 3 / 3 / 7 | ok |
| `box-decoration-break` | 2 | gap (inline backgrounds per fragment as `slice`; `clone` not drawn per fragment) — minor. |
| `@keyframes`, `steps()`, transitions, `will-change` | 239 / 72 / 71 / 4 | ok — also on `::before` / `::after` ([casino], `Css/Animations.cs` `OnPseudoComputed` / `AdvancePseudo`: a pseudo state per animating generated box, its shown style replaces the cascade's in `ElementState.Pseudo`; only its boxes repaint; settled for captures like elements). getComputedStyle's transform matrix leaves out % translations (gap). |

## Selection, events, DOM APIs

| feature | uses | status |
|---|---|---|
| `document.getSelection()` / `Selection` (anchor / focus, direction, `addRange`, `removeAllRanges`, `collapse`, `extend`, `setBaseAndExtent`, `selectAllChildren`, `containsNode`, `modify` (character / word), `toString`) | `kernel/browser.tsx` (hidden text), `kernel/os.tsx` (context menu) | **done** — `Dom/Core/Selection.cs`; `toString()` is Chrome's TextIterator text (collapsed white space, block newlines, 2 around `<p>`, unselectable text skipped); a focused field's selected text reads through it. |
| `Range` (live) — `setStart/End(Before/After)`, `selectNode(Contents)`, `collapse`, `compareBoundaryPoints`, `comparePoint`, `isPointInRange`, `intersectsNode`, `commonAncestorContainer`, `toString`, `cloneContents`, `extractContents`, `deleteContents`, `insertNode`, `surroundContents`, `getClientRects`, `getBoundingClientRect` | hidden-text handler | **done** — the DOM's live-range steps for insert / remove / replace data / splitText / normalize. 31 API checks identical to Chrome (gate). |
| `selectionchange` | 1 | **done** — one event per change, coalesced until it fires (counts identical to Chrome in 13 + 4 scenarios). |
| mouse selection: drag, double click (word, UAX #29; on a boundary the segment after it), triple click (paragraph up to the next block), shift-click, word-granularity drags, `user-select: none / text / all` (inherited, as in Blink), links / buttons / draggables don't start a selection, a click in empty space places the caret (macOS: below the last line → its end), right click selects the word (macOS) | — | **done** (`SelectionController`, hooks in `InputDispatcher`). |
| `::selection` | 4 (+ `input::selection`, `textarea::selection`) | **done** — highlight inheritance (the nearest element with ::selection rules; unset background → transparent, unset colour / shadow → inherited / originating), Chrome's default rgba(128, 188, 255, .6), full line-box height, a space for a selected line break, originating shadows under the background, transparent text (`.ml-hidden`) shown in the highlight colour. Fields: `::selection` background. |
| `document.caretRangeFromPoint`, `caretPositionFromPoint` | — | **done** |
| copy: Cmd+C, `document.execCommand('copy' / 'cut' / 'selectAll')`, `copy` / `cut` events with `clipboardData`, `navigator.clipboard.writeText` | `kernel/ui.tsx copyText` | **done** (system clipboard). |
| `select()`, `selectionStart/End`, `setSelectionRange`, the `select` event | `os/notes.tsx` (`onSelect`) | **done** (`select` fired on selection changes of fields). Mouse focus order (batch 2): mousedown → focus (the field's selection reads 0–0) → the caret only if no focus handler set a selection — Veil's address-bar `select()` on focus survives the click; event log of 4 clicks identical to Chrome (gate). |
| disabled form controls | 12 `:disabled` rules + UA | **done** (batch 2) — Chrome's UA colours for disabled buttons / inputs / textareas / selects (opacity 0.7) / checkboxes / ranges, also under a disabled `<fieldset>` (12 controls identical, gate). |
| `cursor` | 241 (pointer, default, grab, not-allowed, none, copy, resize, url()) | **done** — more shapes (not-allowed, nwse / nesw, move, wait, progress), `none` hides the cursor; `url()` cursors show their image (PNG / SVG, data: or files, ≤ 128 px, hotspot), else their fallback keyword; `auto` is the I-beam over selectable text and in fields (batch 2; `DOM.cursor` reports it). |
| `el.style.x = …` → `style` attribute | (dom-ui) | **done** — the attribute reflects `cssText`, serialised lazily on read like Blink (getAttribute, outerHTML, attributes, cloneNode, isEqualNode). Values serialise like Chrome (batch 2, `Css/CssSerialize.cs`): colours → `rgb()` / `rgba()`, shortest numbers, `0` → `0px`, `rotate(0)` → `0deg`, canonical function names, commas, shadow colour first, 4-side shorthands shortened, `flex: 1` → `1 1 0%`, `animation` in Chrome's order — 44 cases identical (gate). Computed values of some shorthands (`inset`, `background`, `border`, `font`, `transition`) are "" — gap. |
| microtask checkpoint after each listener of a browser-dispatched event | (dom-ui, Preact) | **done** — `DOM.ScriptDepth` tracks listeners / timers / rAF / idle / queued callbacks; a trusted event's listener called at depth 0 is followed by a checkpoint (DOM microtasks + promise reactions). Ordering log identical to Chrome (gate). |
| `<details>` / `<summary>` + `toggle` | 1 (`story/view.tsx`) + 2 CSS | **done** — `HTMLDetailsElement` (`open`, `toggle` event coalesced per task), a click on the first summary toggles it, closed content hidden (UA). The summary's disclosure triangle is an *inside* marker (layout): not drawn — gap. |
| `contenteditable` | 0 (a selector only) | not needed |
| keydown / keyup / pointer* / mouse* / click / dblclick / contextmenu / wheel / drag & drop / focus / blur / resize / scroll | — | ok |
| `innerText` | 21 | **done** (batch 2) — the spec's rendered text: clipped / ellipsised text whole, `<select>` options as blocks (their line breaks merge with the neighbours', the spaces next to the select kept), table rows broken across `<thead>` / `<tbody>`, a `display: flex` cell's blank line, inline-blocks, fields and replaced content keep words apart, `visibility: hidden` text out (13 cases identical, gate). |
| `<textarea>` soft wrap | Notes, mail, chat composers | **done** (batch 2) — `Controls.TextAreaLines`: pre-wrap + break-word like Chrome (trailing spaces hang, breaks at spaces / hyphens between letters / CJK, a word wider than the box between characters, `wrap="off"` keeps lines); the caret and the selection are painted on the wrapped lines and a click maps to them (pixels vs Chrome, gate). Scrolling the caret into view in a long textarea is not done (gap). |

## Not in my files (requests)

* dom-layout: on the real Underpass page snapshot (`sketches/assets/dom/text/ml_rules.html`) the page content sits ≈ 7 px left /
  up of Chrome's (its "Forum rules" header is a table) — the selection gate uses element-relative pointer positions so it is not
  affected; `-webkit-line-clamp`, `writing-mode`, `columns`, `@container`, floats (drop caps), CSS counters in generated content.

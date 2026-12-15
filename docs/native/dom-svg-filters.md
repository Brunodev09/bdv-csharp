# SVG filters on the DOM (`filter: url(#id)`), and filters / masks / clip-paths inside SVG

[dom-filter] — how BdvEngine.Dom runs SVG filter graphs, what Chrome does that we reproduce (each point measured against Chrome
through Playwright), what it costs, and what is still missing. Gate: `dotnet run tools/check_dom_filter.cs`.

## What runs where

| content | where | files |
|---|---|---|
| HTML element with `filter: url(#f)` (alone or in a list with CSS functions) | **GPU**, on the element's composited layer | `Dom/Paint/FilterGraph.cs` (model), `FilterChain.cs` (the list + geometry), `FilterGpu.cs` (planner + GLSL), `FilterExec.cs` (passes) |
| SVG element with `filter="url(#f)"` (inside an inline `<svg>` or an SVG image) | CPU, while the `<svg>` is rasterised (it becomes a texture); [perf-dom] the result is kept per element and drawn again while the element, its filter, its transform, the inherited paint and the document's referenceable nodes are unchanged | `Dom/Paint/SvgFilter.cs` |
| `clip-path="url(#c)"` / `mask="url(#m)"` on SVG elements | CPU (same raster) | `Dom/Paint/SvgClipMask.cs` |
| `url(#id)` in SVG content naming an element of *another* inline `<svg>` (shared defs) | the document's id map, the element snapshotted while unchanged | `SvgClipMask.cs` (`DocumentRef`) |
| `clip-path: url(#c)` / `mask(-image): url(#m)` on HTML elements | the SVG clipPath / mask rendered into the layer's alpha mask | `SvgClipMask.cs` (+ hooks in `Painter.ClipMask` / `MaskLayer`) |

SVG content is rasterised on the CPU into a canvas, so its filters run on the CPU: a GPU pass in the middle of that raster would
need a readback stall per raster. Both executors implement the same semantics (below).

[perf-dom] An inline `<svg>` whose content changes (CSS animations on its elements, attribute changes) is re-rasterised only
where it changed: snapshots reuse the nodes of unchanged elements (`SvgDoc.FromDom(svg, previous)`), the new snapshot is
compared with the one the canvas shows (`Dom/Paint/SvgDamage.cs`: an element with changed own attributes damages its old
and new paint bounds — geometry + stroke reach, a filter's region, text cells + half an em), and the canvas is cleared and
redrawn under a whole-pixel clip of those rects with every element outside them skipped — the same pixels as a full
raster. A change to anything with an `id` (url() / href targets), SMIL, or damage over 60 % of the canvas re-rasters it
whole. MOTHLIGHT's title logo (an animated eye group over a bloom-filtered wordmark): the bloom is never re-run, only the
eye's rect is redrawn; Hearth's meteor doodle: the meteor's old + new rect. `BDV_DOM_SVGFULL=1` /
`BDV_DOM_SVGFILTER_NOCACHE=1` turn both off (A/B).

## The GPU executor

1. **Model** — `FilterGraph.For(<filter>)` parses the element into `FxNode`s (feDropShadow expands into blur → offset → tint →
   merge). `Sync()` compares the element's `_svgVersion` (bumped by any attribute / child change in its subtree): unchanged → nothing;
   changed → parameters re-parsed **in place** (span parsing, no allocation; colours / hrefs re-parsed only when their string
   changes); the node list is rebuilt only when the *structure* hash (tags, `in` / `in2` / `result`, modes, channel selectors,
   operators, colour spaces) changes.
2. **Chain** — `FilterChain.For(box, list, …)` (one per layout box, reused while the list, the referenced elements and the
   geometry are unchanged) combines every stage: url() graphs (each stage's SourceGraphic is the previous result, cropped to its
   filter region) and CSS functions (blur, drop-shadow, a colour matrix per run of colour functions). Geometry: the reference box
   (the element's visual overflow, outlines excluded — Blink's filter reference box), the user → device scale, the user-space
   origin (the border box's top-left), SourceGraphic's content bounds. `ParamKey()` = chain version + every graph's
   ParamVersion: what the cached result depends on besides the layer content.
3. **Plan** — `FilterPlan.For(chain)` (cached by the structure key) decides colour spaces (inputs converted to each primitive's
   `color-interpolation-filters`, feImage stays sRGB, CSS functions inherit their input's space), inserts conversions in front of
   specials, and **materialises** only: the output, the inputs of neighbourhood primitives, the specials themselves (Gaussian blur,
   morphology, convolution, lighting) and feTurbulence, plus a fused node read by several consumers when re-evaluating it would cost
   more than ~12 texture reads. Everything else is **fused**: one generated fragment shader per materialised node, every primitive
   a GLSL function `vec4 nK(vec2 devicePixel)` calling its inputs at the positions it needs (offset, tile, displacement read their
   input at other pixels — fine, it is a function). Parameters are a `uniform vec4 u_v[]` filled per run: changing an attribute
   never compiles anything. MOTHLIGHT's desk graph (2 feImage + feTile + 2 displacements + 3 colour matrices + 2 offsets + 2 screen
   blends) is **one pass**; its CRT is 1 pass (barrel displacement) + the blur passes + 1 pass (colour matrix + arithmetic).
4. **Run** — `FilterExec.Run` draws the passes into layer-sized RGBA8 targets from the layer pool and releases each one after its
   last reader; feTurbulence noise is kept per chain while its parameters / geometry are unchanged; every feImage is rasterised
   once into its *cropped* subregion (Chrome's Mitchell filter, separably: 4 + 4 reads a pixel through a half-float row pass) and
   kept while the image and its placement are unchanged, so fused passes read it with one fetch (MOTHLIGHT: the CRT barrel map is
   never re-rastered, the warp tile is only its corner inside the desk, the tear map re-rasters when it changes); Gaussian passes
   fetch tap pairs bilinearly where both taps are inside the image; feComponentTransfer tables (256 × 4) and Perlin lattices
   (RGBA32F 514 × 5) are small textures. Switches for A/B: `BDV_DOM_FILTER_UNFUSED=1` (one pass per primitive),
   `BDV_DOM_FILTER_SEPARABLE=0`, `BDV_DOM_FILTER_BLURPAIRS=0`, `BDV_DOM_FULLRESBLUR=1`.
5. **Cache** (`DomGpu`) — a filter-graph layer keeps its *source* (the unfiltered content) next to its result: when only the
   graph's parameters changed (an attribute animation) the chain re-runs on the kept source; when nothing changed the result is
   composited as it is. Kept parent layers record the parameter keys of nested filter layers (an animated desk inside the CRT layer
   invalidates the CRT layer's content without any repaint). Missing / region / structure changes of a referenced `<filter>`
   repaint the box (`FilterChain.CheckRefs`, once per frame: one id lookup + one version compare per reference); so does any change
   inside a `<clipPath>` / `<mask>` referenced by `clip-path: url()` / `mask: url()` on an HTML element.

## Chrome's behaviour (measured; the engine does the same)

- **Units**: user space for an HTML element = CSS px with the origin at its border box's top-left; objectBoundingBox = its visual
  overflow rect (border box ∪ box shadows ∪ descendants' overflow, clipped by its own overflow; **outlines excluded**).
- **Regions**: the filter region is rounded out to whole device pixels. Primitive subregions follow Blink's defaults (union of the
  inputs'; the filter region for no input, a standard input, or feTile). **Every result is cropped to its subregion ∩ the filter
  region** — so an feImage placed partly left of the region (MOTHLIGHT's warp tile, `x = scroll − 512`) only contributes the part
  inside, and feTile repeats that (the tile *period* is the unclipped subregion). In Chrome MOTHLIGHT's continuous warp therefore
  mostly shifts the desk by (−scale/2, −scale/2) with a small warped corner per tile.
- **Missing / empty references**: a url() naming no `<filter>` (or a filter without primitives) is skipped; the rest of the list
  still applies (`url(#missing) blur(3px)` blurs).
- **Colour spaces**: inputs are converted to each primitive's `color-interpolation-filters` (linearRGB by default) — feOffset /
  feTile / feDisplacementMap included (their result is tagged with the filter's space); feImage is sRGB; **CSS functions after a
  url() stage run in that stage's space** (after a linearRGB filter, `blur()` mixes in linear light and `grayscale()` uses linear
  luminance); the chain converts to sRGB at its end.
- **Sampling**: feDisplacementMap reads the image **nearest** at `pixelCentre + scale·(map − 0.5)` with the map unpremultiplied;
  a fractional feOffset is nearest with anti-aliased edges; feImage is **Mitchell cubic (B = C = ⅓)** when magnified (Skia's high
  quality), nearest at 1:1, mipmapped when minified; feComponentTransfer goes through Blink's 8-bit tables (truncated values);
  feTurbulence is sampled at `(u + 0.5) · baseFrequency` where u is the pixel centre in user space (Skia's perlin shader: half
  a CSS px on an HTML element at any dpr, 34 px under the sigil's 68.75× viewBox; a viewBox scale scales the noise).
- **Edges**: Gaussian blur and morphology are transparent outside their input; feConvolveMatrix's edge mode tiles the primitive's
  subregion; lighting kernels end at the input image's bounds (SourceGraphic: what the element paints) and the surface depth scales
  with the zoom (dpr 2 looks like dpr 1).
- **Blur**: σ above 4 device px runs at reduced resolution like Skia's blur engine (the same scheme as CSS `blur()`).

## Cost (Release, M4, the MOTHLIGHT desktop at 1600 × 900, its fx animated every frame like fx/engine.ts)

The gate's part 3 runs both graphs with every attribute fx/svg.ts drives changing every frame (warp scale + tile scroll, a new
tear map ~22 times a second, the RGB split), frames unpaced, and Chrome on the same page back to back
(`tools/baselines/dom_filter/perf_chrome.mjs`: `--disable-gpu-vsync --disable-frame-rate-limit`; Chrome draws a filtered frame
every ~11 rAF callbacks: its cost per *drawn* frame is the rAF interval ÷ draws per rAF).

| | engine (frame interval, GPU-bound) | Chrome (per drawn frame) |
|---|---|---|
| dpr 1 (1600 × 900 px) | **2.1–2.3 ms** (CPU 0.3–0.6 ms of it) | 11.7–12.8 ms |
| dpr 2 (3200 × 1800 px, the Retina window) | **7.6–8.9 ms** (CPU 0.2–0.9 ms) | 12.1–12.8 ms |

(Three runs on 2026-12-01; the machine runs other agents' games, so take the ranges.)

Per frame: 2 chains re-run (8 passes), 0 new programs, 0 B of garbage in the executor, attribute updates 0.01–0.03 ms. Where
the time went at dpr 2 before the last round (`BDV_DOM_FILTER_SKIP=1` A/B, `--anim crt|desk`): desk graph 2.2 ms, CRT graph
3.3 ms, and 8 ms re-rendering the screen inside the CRT layer every frame — its full-screen scanline gradient + inset vignette
drawn again each time. Static runs inside a filter-graph layer are now retained rasters like the root's (`DomGpu.FinalizeOps`:
one copy a frame); a downscaled blur read only by fused passes is sampled bilinearly from its small target (no full-size up
pass); feImage rasters keep one texture per subregion size (a scrolling tile corner no longer creates a texture a frame).
Diagnostics: `BDV_DOM_FILTER_PROF=1` (per-pass time with a GPU finish each — inflated, for ranking), `BDV_DOM_FILTER_SKIP=1`
(layers unfiltered), `BDV_DOM_FILTER_ALLOCLOG=1` (passes that allocate), `sketches/dom_filter.cs --css "…"` (cost experiments).

## Not done

- Filters on a **rotated / skewed** element run in device space (Chrome: in the element's local space, then transformed) —
  identical for translations and scales; for MOTHLIGHT's shake (≤ 0.6°) the difference is invisible.
- `url(other.svg#id)` references to other documents; `BackgroundImage` / `BackgroundAlpha` / `FillPaint` / `StrokePaint` inputs
  resolve like Blink (to the previous result).
- feImage referencing an HTML element (Chrome neither). An inline `<svg>` whose filter / gradient / clip lives in another `<svg>`'s
  defs re-rasterises when its own content changes, not when only those defs change.
- feTurbulence: Skia's GPU noise runs in half floats, ours in floats: ±1 level (noise cells ≤ 0.6 mean |Δ|); a noise displacement
  of a thin stroke (the sigil's brush edge) flips a few edge pixels (sigil views 1.5–2.0).
- `stitchTiles`: the spec's tile origin; Skia wraps at lattice 0 (identical for MOTHLIGHT's and the gate's tiles).

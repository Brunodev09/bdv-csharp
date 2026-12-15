# The web app host (`BdvEngine.Web.WebApp`) — tsnet phase 2

A Vite web game is `index.html` + a module script (`src/main.ts`). tsnet compiles the TypeScript to C#; the web host
runs that program **the way a browser runs the page**: `index.html` becomes the engine document, the compiled program is
the page's module script, and the engine frame drives the page's event loop.

```bash
# compile + run (in memory), headless shot at frame 40, 1600x900 like the Chrome reference shots
dotnet tools/tsnet/runner/bin/Release/net10.0/TsnetRunner.dll <generated-dir | prebuilt.dll> --web <projectDir> \
    [--html index.html] [--query "quick=1&seed=7"] [--input "30:click #start; 40:key Space"] \
    -- --quick 1 --seed 7 --shot out.png --frames 40 --size 1600x900 --offscreen --nostats [--fixed-dt 0.016667]
dotnet run tools/check_webapp.cs            # the gate (fixture: tools/tsnet/tests/web/hello)
```

Engine flags (`--shot --frames --size --offscreen --fixed-dt --nostats --exit-after --dpr --title`) may go before or after
`--`. Exit code: 0, or 1 when the module script or any callback threw / a promise rejection went unhandled (the page keeps
running either way, like the browser; a summary line `[web] N uncaught error(s)` is printed at exit).

## Contract (what compiled code calls)

```csharp
public sealed class WebAppOptions {
    public string ProjectDir = "";          // web root: index.html lives here; Vite's public/ is served at "/"
    public string IndexHtml = "index.html";
    public Action? Entry;                   // the page's <script type="module">: __Program.Init() (module inits in ESM order)
    public int Width = 1600, Height = 900;  // CSS viewport; --size overrides
    public string? Title;                   // default: <title>
    public string? Query;                   // location.search; null = from the app's arguments (below)
    public string[]? Args;                  // the app's arguments (null = what follows `--` on the command line)
    public string? Input;                   // scripted input (below); also --input
}
public static class WebApp {
    public static void Run(WebAppOptions o);                    // returns when the app exits
    public static void AddStyleSheet(string cssText, string? href = null); // `import './x.css'` (Vite's injected <style>)
    public static string ProjectDir { get; }
    public static string ResolveUrl(string url);                // page URL → local file
    public static string ModuleUrl(string projectRelativePath); // import.meta.url: "src/a.ts" → "http://localhost/src/a.ts"
    public static void Exit();                                  // clean exit at the next frame (= window.close())
    public const string Origin = "http://localhost";            // = location.origin
    public static string? EntryScript;  public static int UncaughtErrors;  public static bool EntryFailed;  public static int FrameCount;
    public static string QueryFromArgs(IReadOnlyList<string> appArgs);  public static void ReportError(Exception e, string? where);
}
```

## Page loading

* `<html>` / `<body>` attributes; `<title>` (window title and `document.title`); inline `<style>`s in order.
* `<link rel="stylesheet" href>` to a local file: the `<link>` stays in `<head>`, followed by a `<style data-href>` with the
  file's CSS — `url()`s rebased on the sheet's path, local `@import`s inlined. Remote sheets are skipped with a message.
* Google Fonts (`<link href="https://fonts.googleapis.com/css2?family=…">` or a CSS `@import` of one): every family is mapped
  and reported on one line — `[web] font 'Cinzel' 600,700,900 → fallback 'Copperplate'`. Order: (1) a bundled `.ttf` /
  `.otf` named after the family in the project's `fonts/`, `public/fonts/`, `assets/fonts/`, `public/assets/fonts/`, the
  engine's `assets/fonts/`, or `BDV_WEBFONTS` (path list) — loaded under the family name with all its weights; (2) an
  installed family of that name; (3) a same-style fallback (`WebFonts.Fallbacks`, registered as a
  `FontRegistry.Aliases` entry); else the CSS `font-family` list decides.
* Body markup without `<script>`s; the module script's `src` is `WebApp.EntryScript`. `<meta>`, icons, preconnect ignored.
* After `Entry`: a microtask checkpoint, `DOMContentLoaded` on `document`, `load` on `window` (next task).

## Event loop and clock

Per engine frame, in this order (Chrome's): input → DOM events (listeners), tasks + microtasks, the DOM's timers, then
`JsTimers` timers due by the frame time (each followed by a microtask checkpoint), requestAnimationFrame callbacks (one
queue: compiled `JsTimers.requestAnimationFrame`, `window.requestAnimationFrame` and `THREE.requestAnimationFrame`; each
followed by a microtask checkpoint; timestamp = the frame time), every renderer's `setAnimationLoop` callback, then the DOM
paints over the 3D.

The page clock is the engine clock: `performance.now()` (`JsDate.PerfClock`, `THREE.performance`, `event.timeStamp`), rAF
timestamps and `JsTimers.Now` follow `Time.Total`. In real time `performance.now()` also advances inside a frame; under
`--fixed-dt` it is the frame time + 1 µs per call (deterministic — two runs give identical pictures — and busy-wait loops
still end). It never goes backwards (a long boot shifts the page clock forward). `Date.now()` stays wall-clock.

Uncaught exceptions (timers, rAF, animation loops, microtasks, tasks, DOM listeners, the module script itself) print as
`Uncaught Error: msg   [where]` + the stack with the host's frames cut (compiled code maps frames to `file.ts:line N`
through `#line`); unhandled rejections as `Uncaught (in promise) …`. The page keeps running.

## The canvas

The first `new WebGLRenderer()` without a `canvas` takes the window; its `domElement` is a real DOM `<canvas>`
(`HTMLCanvasElement.isWebGLSurface`): append it anywhere, size it with CSS or `setSize` (three's rules: `width`/`height` =
size × pixel ratio, `style.width/height` = size + "px"). The DOM paints the renderer's drawing buffer in the canvas's box, in
paint order — page background below, UI above, premultiplied like Chrome's canvas layer. It renders at the canvas's CSS size
× the device pixel ratio (the window's resolution when it fills the window, whatever `setPixelRatio` says) and is
pixel-identical to the engine's window copy (gate). Pointer / wheel events hit-test to it (`e.target === renderer.domElement`),
and it does not count as UI for `DOM.wantsPointer` (engine camera controls keep working over it). `toDataURL()` /
`drawImage(renderer.domElement)` read the drawing buffer back. A window canvas never appended to the document is drawn
full-window under the page (with a warning) — page backgrounds then hide it, as the browser would show nothing.
Further renderers without a canvas get their own offscreen canvas, like browser canvases. A page without a root / body
background shows the browser's white canvas.

## location.search

1. `WebAppOptions.Query` (runner: `--query "a=1&b=2"` before `--`), else
2. `--query "a=1&b=2"` among the app args, or the env var `BDV_QUERY` — verbatim, else
3. the app's `--key value` args (`--key=value` too; a bare `--flag` → `flag=1`) minus the engine / host flags
   `shot frames size fixed-dt exit-after dpr title input` (with their values) and `offscreen nostats no-vsync editor`.

The app args are `WebAppOptions.Args` (the runner passes what follows `--`), else what follows the first `--` on the process
command line, else all of it. `location.href` = `http://localhost/` + search; `location.pathname` = `/`.

## URLs (`ResolveUrl`)

Page URLs resolve against `/index.html` (`assets/x.json`, `./x.json` → `/assets/x.json`; `..` normalised; `?query` / `#hash`
dropped; percent-decoded), then `ProjectDir/public/<path>` if that file exists, else `ProjectDir/<path>` (Vite's dev
server). `http://localhost/…` (ModuleUrl-based, `new URL('./x.png', import.meta.url)`) and `file://` URLs map the same way;
an existing absolute file path is returned as is; `data:` and remote URLs unchanged. `img.src`, CSS `url()`,
`@font-face` sources and three's `TextureLoader` use it (`DOM.urlResolver`).

## Scripted input (`--input` / `WebAppOptions.Input`)

`"frame:action; …"`, run after that frame's callbacks (the page sees them on the next frame, through the real input path —
`SimulatedInput`): `move X Y`, `click X Y [button]`, `click <css selector>` (centre of the element), `down [button]`,
`up [button]`, `key <Key>` / `keydown <Key>` / `keyup <Key>` (engine key names: Space, A, Escape, Left, 1…), `type <text>`
(into the focused field), `wheel N` (notches, + = down), `exit`.

## Engine changes it relies on (all additive)

`ThreeApp.FrameDriver` (the page loop replaces ThreeApp's rAF queue; rAF requests go to `JsTimers`), every renderer's
`setAnimationLoop` now runs in ThreeApp sketches too (it used to be ThreeApp's own renderer only);
`WebGLRenderer.WindowElementFactory` / `BrowserCanvases` / `WindowSurface`; `HTMLCanvasElement` surface mode
(`isWebGLSurface`, painted by the DOM painter, intrinsic size from `width`/`height`); `JsEventLoop.OnUncaught` (report
and carry on, rAF microtask checkpoints; null = old behaviour); `THREE.JsPerformance.Clock`; `DOM.urlResolver`,
`DOM.onListenerError`, `DOM.whiteCanvas`; `Window.OnClose`; `Engine.Quit()`, `Engine.ActiveFixedDelta`.

## Gaps

* Web fonts without a bundled / installed TTF use the engine's Chrome glyph-atlas exports when one exists for the family
  (`WebFonts.LoadAtlases`: Cinzel, Alegreya, Cormorant Garamond … from `src/Examples/*/assets/ui_fonts`; drawn by
  `Canvas2D.RasterizeAtlasGlyph`, exact at the exported sizes, bilinear between them; `BDV_WEBFONTS_NO_ATLAS=1`
  disables it), else a fallback family; the `[web] font …` lines name the choice. Dropping the families' TTFs into the
  project's `fonts/` (or `BDV_WEBFONTS`) makes them exact.
* `devicePixelRatio` is 1 until the first frame (the window's scale is known at the first render), so `setPixelRatio(
  devicePixelRatio)` in the module script sees 1 on a Retina window; the window canvas still renders at device
  resolution, but `renderer.domElement.width` reports CSS pixels there. Reference shots (DPR 1) are unaffected.
* `fetch`, `import.meta.env`, dynamic `import()`, workers by URL: compiler side (`docs/TSNET.md` §10.2).
* `EffectComposer` on the window canvas runs three's pass chain on the drawing buffer (HalfFloat targets); the engine
  post stack is used only with `renderer.screenThroughEngine`.
* `tsnet run <game dir>` (`docs/TSNET.md` §10) wraps compile + this host; `--vt` / `--bench` are host flags too.
* Window resize is handled (DOM `resize` event, `setSize` → canvas, drawing buffer follows) but only exercised by hand.

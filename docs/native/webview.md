# Web views — real web pages in the game window (`<webview>`, `BdvEngine.Web.WebView`)

A real browser page (the system's engine) inside any BdvEngine DOM UI: google.com, youtube.com, logins, video and audio,
popups, storage — everything the page does, because it is the platform's browser. The page is a
native view in the game window, above the GPU surface, put on a DOM element's box after every frame; game boxes painted
later (windows, menus, tooltips) stay on top of it, and while it cannot be shown live (faded, filtered, rotated, under a
translucent dim) the element paints the page's last picture instead.

```csharp
using BdvEngine.Dom;                 // HTMLWebViewElement
using BdvEngine.Web;                 // WebView, WebViewSettings, WebViewNewWindow, WebViewDialog

var el = (HTMLWebViewElement)document.createElement("webview");
el.style.cssText = "display:block;width:900px;height:600px";
el.src = "https://example.com";      // the element makes (and disposes) its own view; or el.view = myView (yours to dispose)
el.addEventListener("titlechange", e => title.textContent = el.pageTitle);
host.appendChild(el);
```

In a component tree: `El("webview", new Props { Ref = r, Class = "page" })` and set `view` in a layout effect (MOTHLIGHT's
Veil: `src/Examples/Mothlight/Kernel/BrowserWeb.cs`, `RealPage`).

Sketch: `dotnet run sketches/webview_demo.cs` (a data: test page; `-- --url https://…`, `--script` moves / covers / fades
/ resizes / hides it, `--shots <dir>` saves window captures, `--data <dir>` persists cookies).

## Platforms

| | engine | state |
|---|---|---|
| macOS 11+ | WKWebView (WebKit.framework, ObjC runtime from C#) | verified: google.com search, youtube.com playback, popups, cookies on disk, overlap / move / tabs / minimize / covered |
| Windows 10/11 | WebView2 (Evergreen runtime, `Microsoft.Web.WebView2` package; a child HWND) | compiles; untested on a Windows machine. The main thread must be STA (`[STAThread] Main`) |
| Linux, others | — | `WebView.IsSupported` false, `UnavailableReason` says why; the element paints white, the game shows its own message |

`WebView.CanShow` is false (and no page ever loads) when there is no visible window: headless runs, `--hidden` / automated
runs, selftests — **tests never touch the network**; only a visible window loads pages. `BDV_WEBVIEW=0` switches web views
off everywhere.

## API

### `HTMLWebViewElement` (`<webview>`)

| Member | |
|---|---|
| `view` | the `WebView` shown (set your own, or let `src` make one) |
| `src` attribute | load this address into the element's own view (created on demand, disposed with the element) |
| `snapshot` attribute | always show the picture, never the live page (a thumbnail, a "tab preview") |
| `url`, `pageTitle`, `isLoading`, `canGoBack`, `canGoForward` | the page's state |
| `loadURL(u)`, `goBack()`, `goForward()`, `reload()`, `stop()` | navigation |
| focus / blur | DOM `focus()` puts the keyboard into the page, `blur()` takes it back; the element is focusable (tabindex 0) |
| events (bubbling `CustomEvent`) | `navigate`, `titlechange`, `loadstart`, `loadstop`, `loadfail`, `pagefocus` (the user clicked into the page: DOM focus follows), `newwindow` (`detail` = `WebViewNewWindow`), `close` (`window.close()`) |

Layout: a replaced element, 300×150 by default like `<iframe>`; size it with CSS. The page lays out at the box's size on
screen (a UI scaled with `transform: scale(k)` gives the page the scaled size, as the player sees it).

### `WebView`

| Member | |
|---|---|
| `new WebView(url?)` | a page (the native view is made on the first frame it can be) |
| `Load(url)`, `GoBack()`, `GoForward()`, `Reload()`, `Stop()` | navigation (`NormalizeUrl`: `example.com` → `https://example.com`) |
| `Url`, `RequestedUrl`, `Title`, `IsLoading`, `Progress`, `CanGoBack`, `CanGoForward`, `Error`, `ErrorUrl` | state, polled every frame |
| `HasFocus`, `Focus()`, `Blur()` | the keyboard |
| `IsNative`, `IsLive`, `IsDisposed` | a native view exists / shows live now / gone |
| `ExecuteJavaScript(js, (result, error) => …)` | run script in the page |
| `Snapshot`, `SnapshotVersion`, `RequestSnapshot()` | the page's last picture (a GPU texture) |
| `Changed` | address, title, loading, history or focus changed (main thread) |
| `NewWindow` (`WebViewNewWindow`: `Url`, `View`, `Background`, `Popup`, `Handled`) | `target=_blank`, `window.open`: adopt `View` (it is the page the opener scripts) or leave `Handled` false and it opens in this view |
| `CloseRequested` | the page called `window.close()` |
| `Dialog` (`WebViewDialog`: `Kind` Alert / Confirm / Prompt, `Message`, `DefaultText`, `Origin`, `Resolve(ok, text)`) | `alert` / `confirm` / `prompt`: show it in the game's UI; unanswered → the page waits. No handler → an alert is dismissed, confirm / prompt answer Cancel |
| `Dispose()` | close the page |
| static `IsSupported`, `UnavailableReason`, `CanShow` | see Platforms |
| static `ClearBrowsingData(done?)` | delete cookies, logins, caches, storage of every page |
| static `CaptureWindowPng(path)` | macOS: the game window as the player sees it, web views included (tests; no screen-recording permission needed for the game's own window) |

### `WebView.Settings` (`WebViewSettings`, set before the first view)

| Setting | |
|---|---|
| `DataDirectory` | where cookies, logins, local storage and caches persist (a folder of the save dir); null = the platform's default store |
| `ApplicationNameForUserAgent` | the user agent's tail (default: Safari's on macOS, so sites serve their normal pages) |
| `GameKeys` | `Func<WebViewKey, bool>`: keys pressed inside a page that belong to the game (its shortcuts). True: the keyboard goes back to the game and the key with it. Editing keys should stay with the page |
| `Inspectable` | Safari Web Inspector / Edge DevTools on the pages (`BDV_WEBVIEW_INSPECT=1`) |

## How it sits in the frame

After each DOM paint, `Painter.PlaceWebViews` places every connected `<webview>`:

1. **Where.** The element's content box, through its layer transform, to window points (`Engine.ViewportToWindow`: the
   letterboxed game area of the visible window — the presenter window in a hosted live run).
2. **What covers it.** The hit list (paint order) after the element's own record, minus its ancestors: every later
   hittable box **takes the clicks** there (the native view's hit test lets them through to the game: buttons over the
   page keep working); a later box that **paints** something (background, border, shadow, outline, text, image, a control,
   a `pointer-events: none` child that paints) also **hides the page** there (a `CAShapeLayer` mask of disjoint rects on
   macOS; the child window's region on Windows). Boxes that take clicks but draw nothing — resize grips, hover zones —
   keep the live page under them. A box inside one already cut out is skipped.
3. **Mode.** `Live` (all of it shows), `Partial` (some covered), `Covered` (the native view stays attached but hidden from
   sight; the element paints the snapshot): faded (any ancestor `opacity` < 0.99), `filter` / `mix-blend-mode` up the
   tree, a rotation / skew / non-uniform scale, more than 64 cut-outs, the `snapshot` attribute, or nothing left
   uncovered. `Detached` (off screen, the page runs as a background tab: video and audio keep playing like a browser's
   background tab): the element is not rendered, `visibility: hidden`, `opacity` 0, clipped out of sight, or removed.
4. **Snapshots** (`takeSnapshot` / `CapturePreviewAsync`, uploaded to a texture the element paints): every 250 ms while
   covered, 700 ms partial, 3 s live (1 s while loading), and at once on the switch from live to covered — so a menu
   that dims the page shows it under the dim, not a hole.

Keys and focus: a click in the page gives it the keyboard (`HasFocus`, `pagefocus`); the engine releases every key and
button it thought held (`InputManager.ReleaseAll`) so nothing sticks, and fires `blur` on `window` (then `focus` when the
keyboard comes back), as a browser's top window does when an `<iframe>` takes the keyboard. `Settings.GameKeys` decides which keys go back to
the game. Clicking any game box gives the keyboard back to the game.

Lifecycle: views are created and polled from `DOM.Update` (`WebViewHost.Tick`), placed after `DOM.Render`, and closed at
shutdown (`Engine` calls `WebViewHost.Shutdown` after `OnShutdown`; a hot-reloaded live run closes them on reload).

## Debugging

- `BDV_WEBVIEW_DEBUG=1` — placement passes, modes, rects, snapshots on the console.
- `BDV_WEBVIEW_INSPECT=1` — the Web Inspector on every page (Safari → Develop → the game's process).
- `BDV_WEBVIEW=0` — no web views (the element paints white; `CanShow` false).
- In a live run, `tools/bdv eval` can drive a page: `view.ExecuteJavaScript(...)`, `WebView.CaptureWindowPng("/tmp/x.png")`.

## Limits

- Windows (WebView2) is untested on hardware; Linux has no backend.
- A native view cannot be translucent, rotated or filtered: such frames show the snapshot (which lags the page by up to
  250 ms; video in a covered page moves at that rate).
- Downloads (`Content-Disposition: attachment`) are not saved; camera / microphone requests are denied (a game process has
  no usage descriptions). File inputs open the system's file picker (macOS: a sheet on the game window).
- Full-screen video (the page's own full-screen button) is enabled but unverified (macOS: WebKit's full-screen window).
- The mouse cursor over the page is the page's (the system cursor), not the game's.

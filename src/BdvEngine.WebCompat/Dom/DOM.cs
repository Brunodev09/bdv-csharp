using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>
/// The browser globals and the DOM's frame pipeline.
/// <para>Engine-first code: <c>using static BdvEngine.Dom.DOM;</c> gives <c>document</c>, <c>window</c>, <c>localStorage</c>,
/// <c>setTimeout</c>, <c>requestAnimationFrame</c>, <c>getComputedStyle</c>, <c>innerWidth</c> … (three.js-first code
/// already has the same objects through <c>using static BdvEngine.Three.THREE;</c> — import one or the other).</para>
/// <para>Each engine tick the DOM turns input into events, runs timers and animations; it draws in the HUD pass
/// (automatic in a <c>ThreeApp</c>; in a plain <c>Game</c> call <c>document.render()</c> from <c>OnHud</c>).</para>
/// </summary>
public static class DOM
{
    // ── globals ──────────────────────────────────────────────────────────────────

    /// <summary>The document (same object as <c>THREE.document</c>).</summary>
    public static Document document => BdvEngine.Three.THREE.document;
    /// <summary>The window (same object as <c>THREE.window</c>).</summary>
    public static Window window => BdvEngine.Three.THREE.window;
    public static Storage localStorage => Storage.Local;
    public static Storage sessionStorage => Storage.Session;
    public static double innerWidth => ViewportWidth;
    public static double innerHeight => ViewportHeight;
    public static double devicePixelRatio => DevicePixelRatio;
    public static int setTimeout(Action handler, double timeout = 0) => Timers.Add(handler, timeout, repeat: false);
    public static void clearTimeout(int? id)
    {
        if (id is int i)
            Timers.Clear(i);
    }
    public static int setInterval(Action handler, double timeout = 0) => Timers.Add(handler, timeout, repeat: true);
    public static void clearInterval(int? id)
    {
        if (id is int i)
            Timers.Clear(i);
    }
    public static void queueMicrotask(Action callback) => Timers.Queue(callback);

    /// <summary>[dom-text] Depth of script on the DOM's "stack": event listeners, timers, animation-frame / idle / queued callbacks
    /// running. 0 = the stack is empty (HTML "clean up after running script": a microtask checkpoint is due).</summary>
    internal static int ScriptDepth;

    /// <summary>[dom-text] A microtask checkpoint: the DOM's queued microtasks (<see cref="queueMicrotask"/>) and the JS event loop's
    /// (promise reactions) until both are empty.</summary>
    internal static void MicrotaskCheckpoint()
    {
        for (int guard = 0; guard < 1000; guard++)
        {
            bool any = Timers.HasQueued || BdvEngine.Js.JsEventLoop.HasMicrotasks;
            if (!any)
                return;
            Timers.RunQueued();
            try
            {
                BdvEngine.Js.JsEventLoop.RunMicrotasks();
            }
            catch (Exception e) { ReportListenerError("microtask", e); }
        }
    }
    public static int requestAnimationFrame(Action<double> callback) => Timers.RequestFrame(callback);
    public static int requestAnimationFrame(Action callback) => Timers.RequestFrame(_ => callback());
    public static void cancelAnimationFrame(int id) => Timers.CancelFrame(id);
    public static Css.CSSStyleDeclaration getComputedStyle(Element element, string? pseudoElt = null) => Css.CSSStyleDeclaration.Computed(element, pseudoElt);
    /// <summary>IndexedDB (<see cref="IDBFactory"/>): databases persisted per project (see <see cref="IDBFactory.directory"/>).</summary>
    public static IDBFactory indexedDB => IDBFactory.Instance;
    /// <summary><c>location</c> (its <c>search</c> holds the command line's <c>--key value</c> arguments).</summary>
    public static Location location => window.location;
    /// <summary>Base64 decode to a "binary string" (forgiving-base64, like the browser).</summary>
    public static string atob(string data) => WebEncoding.atob(data);
    /// <summary>Base64 of a "binary string" (InvalidCharacterError above U+00FF).</summary>
    public static string btoa(string data) => WebEncoding.btoa(data);

    // ── engine integration ───────────────────────────────────────────────────────

    /// <summary>True while the pointer is over a DOM element that takes pointer events (not the bare body), or a
    /// drag / pointer capture is in progress: the 3D game should ignore the mouse then. (Also ORed into
    /// <c>InputManager.UiWantsMouse</c> for camera controls.)</summary>
    public static bool wantsPointer => Input.WantsPointer;
    /// <summary>True while a text field (input, textarea, select, contenteditable) has focus: game hotkeys should
    /// stand down (also reported through <c>InputManager.UiWantsKeyboard</c>).</summary>
    public static bool wantsKeyboard => Input.WantsKeyboard;
    /// <summary>[dom-text] The cursor the page asks for under the pointer: the CSS <c>cursor</c> value with <c>auto</c> resolved
    /// (<c>text</c> over selectable text and fields, else <c>default</c>), "" over the bare page.</summary>
    public static string cursor => Input.Cursor;

    /// <summary>Draw the DOM automatically in a ThreeApp's HUD pass (default true). Set false to call
    /// <c>document.render()</c> yourself.</summary>
    public static bool autoRender = true;
    /// <summary>Paint the root / body background over the whole window (the browser's canvas background). Null (default) =
    /// only when there is no 3D scene (no <see cref="Three.ThreeApp"/>): over a game the page background would hide the scene,
    /// as the WebGL canvas element covers it in the browser.</summary>
    public static bool? paintCanvasBackground;
    /// <summary>With <see cref="paintCanvasBackground"/> on, a page without a root / body background gets the browser's white
    /// canvas instead of showing the window clear colour (set by <c>BdvEngine.Web.WebApp</c>).</summary>
    public static bool whiteCanvas;

    /// <summary>Maps a page URL (<c>img.src</c>, CSS <c>url()</c>, <c>@font-face</c> sources, three's <c>TextureLoader</c>) to a
    /// local file path. Null (default): relative to the working directory. <c>BdvEngine.Web.WebApp</c> installs the dev
    /// server's rules (<see cref="BdvEngine.Web.WebApp.ResolveUrl"/>).</summary>
    public static Func<string, string>? urlResolver;

    /// <summary>[underhock] Lay pages out by today's Chrome where the engine was behind it. Set it before the first style; off by
    /// default, so that a page made without these rules keeps its look:
    /// <list type="bullet">
    /// <item><c>text-wrap: balance</c>, <c>font-variant-numeric: tabular-nums</c>, <c>::-webkit-slider-runnable-track</c>,
    /// <c>background-repeat: space</c>;</item>
    /// <item>a space at the end of <c>nowrap</c> text takes no room in a flex row;</item>
    /// <item>margins collapse through an empty block; a grid's rows fill its <c>min-height</c>; the children of a flex
    /// <c>button</c> stretch;</item>
    /// <item>a scrolling item, or one with a <c>min-width</c>, does not make its grid as wide as its content;</item>
    /// <item>scroll bars lie over a <c>border-image</c> that fills the box;</item>
    /// <item>a flex item grows or shrinks from its content's width, not from its <c>max-width</c>;</item>
    /// <item>the line of a text field is no lower than the font's normal line, and a slider or field of a percentage of a flex
    /// row's width shrinks with the row;</item>
    /// <item>a box that covers a scroller calls for no scroll bar when the scroller gets smaller;</item>
    /// <item><c>ui-monospace</c>, <c>ui-serif</c>, <c>ui-sans-serif</c> and <c>ui-rounded</c> are no fonts (only Safari has them);</item>
    /// <item><c>columns</c> split a block between two columns, and the first column keeps its first margin;</item>
    /// <item>the <c>height</c> of an item in a flex row stays within its <c>min-height</c> and <c>max-height</c>;</item>
    /// <item>a styled scroll bar can be dragged and clicked; it has no thumb when nothing scrolls, and none under 20 px;</item>
    /// <item>an underline without a colour of its own takes the colour of <c>-webkit-text-stroke</c>;</item>
    /// <item>a box that hangs out of its parent adds no padding to what a scroller scrolls, and text in the scroller itself does.</item>
    /// </list>
    /// Gate: <c>tools/check_browser_rules.cs</c>.</summary>
    public static bool newerBrowserRules;
    /// <summary>Show the browser's <c>title="…"</c> tooltips (default off: a headless capture or a pixel comparison with Chrome
    /// must not catch one): the pointer rests <see cref="titleTooltipDelayMs"/> on an element with a title → a box under the
    /// cursor (<c>div.bdv-title-tip</c> under the root, <c>pointer-events: none</c>), gone on leave / press / wheel / key.</summary>
    public static bool titleTooltips;
    /// <summary>How long the pointer rests before a title tooltip shows (ms; Chrome ≈ 500–1000).</summary>
    public static double titleTooltipDelayMs = 650;
    /// <summary>The title tooltip's look (cssText after the positioning; set it to match the app's theme).</summary>
    public static string titleTooltipStyle = "background:#fbfbf4;color:#1a1a1a;border:1px solid #a8a8a0;border-radius:3px;padding:3px 7px;" +
                                             "font:12px/1.35 system-ui,sans-serif;box-shadow:0 2px 6px rgba(0,0,0,.25)";
    /// <summary>The open title tooltip's text, or null (tests).</summary>
    public static string? titleTooltipShown => Input.Tip.Shown;

    /// <summary>Last frame's DOM cost (ms): input + timers + style + layout + paint.</summary>
    public static double lastFrameMs, lastStyleMs, lastLayoutMs, lastPaintMs;

    internal static readonly InputDispatcher Input = new();
    internal static readonly TimerQueue Timers = new();
    /// <summary>Viewport (CSS px) — the engine window's logical size (offscreen size for big captures).</summary>
    internal static float ViewportWidth => OverrideViewport?.w ?? (Gfx.WindowWidth > 0 ? Gfx.WindowWidth : BdvEngine.Three.ThreeApp.ConfiguredWidth);
    internal static float ViewportHeight => OverrideViewport?.h ?? (Gfx.WindowHeight > 0 ? Gfx.WindowHeight : BdvEngine.Three.ThreeApp.ConfiguredHeight);
    internal static float DevicePixelRatio => OverrideDpr ?? Gfx.PixelRatio;   // (before the first frame: the ratio it will have)
    internal static double Now;          // DOM clock (ms): advances by the engine's dt (deterministic captures)
    internal static int Frame;
    private static bool _hookedEngine, _hookedHud;
    private static int _renderedFrame = -1;
    /// <summary>[perf] The DOM painted last frame, will paint this one, and its canvas background is an opaque full-window
    /// fill: whatever the engine draws into the window before the DOM is covered (the web host then skips its window-copy
    /// quad). Read during the frame, before the DOM paints, so it is last frame's paint.</summary>
    internal static bool CoversWindow => autoRender && _renderedFrame == Frame - 1 && Paint.Painter.CanvasOpaque;

    static DOM()
    {
        // tick from the engine's update (before game logic) whenever an engine runs
        EnsureHooked();
    }

    /// <summary>Register with the engine loop (idempotent): the tick via the Gui tween hook, the draw via ThreeApp.onHud.</summary>
    internal static void EnsureHooked()
    {
        if (!_hookedEngine)
        {
            _hookedEngine = true;
            BdvEngine.Gui.Tweens.EngineTickHook += dt => Tick(dt);
        }
        if (!_hookedHud && BdvEngine.Three.ThreeApp.Instance is { } app)
        {
            _hookedHud = true;
            app.onHud(() => { if (autoRender && _renderedFrame != Frame) Render(document); });
        }
    }

    /// <summary>One DOM frame: viewport, input → events, timers, animation frames, CSS animations. Called by the engine
    /// each tick (headless tests call it directly).</summary>
    public static void Tick(double dt)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Frame++;
        Now += Math.Max(0, dt) * 1000.0;
        EnsureHooked();
        UpdateViewport();
        Input.Process(document);
        BdvEngine.Web.WebViewHost.Tick();      // [web-view] native web views: made, polled, their events fired
        BdvEngine.Js.JsEventLoop.RunTasks();   // tasks posted by web APIs (IndexedDB request events …)
        Timers.RunTimers(Now);
        Css.WebAnim.Update();                  // "update animations and send events" (Web Animations), before rAF
        Timers.RunFrames(Now);
        // the frame's idle period, after its animation frames (a web page's comes after the page's own frame: WebApp)
        if (!BdvEngine.Web.WebApp.IsRunning)
            RunIdlePeriod();
        Css.Animations.Advance(document, dt);
        Paint.SvgSmil.Tick();
        ResizeObserver.Deliver(document);
        Input.Publish();
        lastFrameMs = sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>The frame's idle period (Chrome: after the frame's rAF callbacks and paint, before the next frame — timers
    /// due before it run first): the pending requestIdleCallback callbacks, see <see cref="TimerQueue.RunIdle"/>.</summary>
    internal static void RunIdlePeriod()
    {
        if (Timers.PendingIdle > 0)
            Timers.RunIdle(IdleBudgetMs(), Now);
    }

    /// <summary>Length of an idle period: what the frame leaves of the refresh interval — the interval minus the time
    /// the frame has run so far and its render still to come (the last frame's), less a 1 ms margin; 1–50 ms
    /// (Chrome's cap; at least 1 ms so a page whose frames fill the interval still progresses). <see cref="IdleDeadline.Budget"/> without an engine frame to measure.</summary>
    internal static double IdleBudgetMs()
    {
        if (BdvEngine.Engine.LastFrameWorkMs <= 0)
            return IdleDeadline.Budget;
        double hz = BdvEngine.Engine.DisplayRefreshHz > 0 ? BdvEngine.Engine.DisplayRefreshHz : 60;
        return Math.Clamp(1000.0 / hz - BdvEngine.Engine.FrameElapsedMs - BdvEngine.Engine.LastRenderWorkMs - 1, 1, 50);   // ≥ 1 ms: a page whose frames fill the interval still makes progress
    }

    private static float _lastVw = -1, _lastVh = -1;

    internal static void UpdateViewport()
    {
        float w = ViewportWidth, h = ViewportHeight;
        if (w != _lastVw || h != _lastVh)
        {
            bool first = _lastVw < 0;
            _lastVw = w;
            _lastVh = h;
            Layout.LayoutEngine.ViewportChanged(document);
            if (!first)
                window.dispatchEvent(new UIEvent("resize"));
        }
    }

    /// <summary>Debug: per-section timings when the env var BDV_DOM_PROF=1 (empty otherwise).</summary>
    public static string ProfReport(int frames) => Prof.Report(frames);
    public static void ProfReset() => Prof.Reset();

    /// <summary>Debug: the layout box tree under an element (kind, position relative to the parent box, size, fragments).</summary>
    public static string debugLayout(Element e)
    {
        Layout.LayoutEngine.Flush(e.OwnerDocOrSelf());
        var sb = new System.Text.StringBuilder();
        void Walk(Layout.LayoutBox b, int depth)
        {
            sb.Append(' ', depth * 2).Append(b.Kind).Append(' ').Append(b.Element != null ? "<" + b.Element._local + (b.Element.className.Length > 0 ? "." + b.Element.className.Replace(' ', '.') : "") + ">" : b.TextNode != null ? "#text" : b.Pseudo != null ? "::" + b.Pseudo : "anon")
              .Append($" [{b.X:0.##},{b.Y:0.##} {b.W:0.##}x{b.H:0.##}]");
            if (b.InlineLevel)
                sb.Append(" inline");
            if (b.OutOfFlow)
                sb.Append(" oof");
            if (b.Fragments != null)
            foreach (var f in b.Fragments)
                sb.Append($" frag({f.X:0.##},{f.Y:0.##} {f.W:0.##}x{f.H:0.##} bl {f.Baseline:0.##}{(f.Shaped != null ? " '" + f.Shaped.Text.Substring(f.Start, f.End - f.Start) + "'" : "")})");
            sb.Append('\n');
            if (b.MarkerBox is { InlineLevel: false } mk)
                Walk(mk, depth + 1);   // [dom-fixes] an outside ::marker
            foreach (var c in b.Children)
                Walk(c, depth + 1);
        }
        if (e._box != null)
            Walk(e._box, 0);
        return sb.ToString();
    }

    /// <summary>
    /// Settle every animation of the document for a deterministic capture, as the Chrome side of the comparison protocol
    /// does (tools/tsnet/web/chrome_page.mjs): finite CSS animations, transitions and Web Animations finish, infinite ones
    /// are paused at current time 0, and the SVG SMIL timelines are paused at 0 s (Chrome: <c>svg.pauseAnimations();
    /// svg.setCurrentTime(0)</c>).
    /// </summary>
    public static void settleAnimations()
    {
        Css.Animations.Settle(document);
        foreach (var a in Css.WebAnim.For(null, true))
        {
            try
            {
                var t = a.effect?.getComputedTiming();
                if (t != null && double.IsFinite(t.endTime))
                    a.finish();
                else
                {
                    a.pause();
                    a.currentTime = 0;
                }
            }
            catch (Exception) { }
        }
        Paint.SvgSmil.PinAll(document, 0);
    }

    /// <summary>Headless use (gates, offscreen tools): pretend the viewport is <paramref name="w"/>×<paramref name="h"/>.</summary>
    public static (float w, float h)? OverrideViewport;
    public static float? OverrideDpr;

    /// <summary>Runs right before the document is styled, laid out and painted (the component layer flushes the renders
    /// that state changes queued this frame, <c>BdvEngine.Dom.Components</c>).</summary>
    internal static event Action? BeforeRender;

    /// <summary>[framework] Draw the document unless it was drawn this frame: every <c>scene.UseDom()</c> and
    /// <c>scene.UseThree()</c> asks, the lowest scene's HUD pass draws it
    /// (Framework/GameSceneWebExtensions.cs).</summary>
    internal static void RenderOnce()
    {
        if (_renderedFrame != Frame)
            Render(document);
    }

    /// <summary>Style, layout and paint the document into the current HUD pass (window pixels).</summary>
    public static void Render(Document doc)
    {
        BeforeRender?.Invoke();
        _renderedFrame = Frame;
        UpdateViewport();
        Paint.Painter.Render(doc);
        Paint.Painter.PlaceWebViews();   // [web-view] native web views onto their elements' boxes, under what covers them
    }

    // ── tree walking ─────────────────────────────────────────────────────────────

    /// <summary>Pre-order walk of <paramref name="root"/> and its descendants.</summary>
    internal static IEnumerable<Node> Walk(Node root)
    {
        Node? n = root;
        while (n != null)
        {
            yield return n;
            if (n._first != null)
            {
                n = n._first;
                continue;
            }
            while (n != null && n != root && n._next == null)
                n = n._parent;
            if (n == null || n == root)
                yield break;
            n = n._next;
        }
    }

    internal static void ReportListenerError(string type, Exception ex)
    {
        var inner = ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
        if (onListenerError != null)
        {
            onListenerError(type, inner);
            return;
        }
        System.Console.Error.WriteLine($"[dom] uncaught exception in '{type}' listener: {inner}");
    }

    /// <summary>Reports an exception thrown by an event listener / DOM timer / animation-frame callback (the event type and
    /// the exception); the DOM carries on either way. Null: printed to stderr. (Set by <c>BdvEngine.Web.WebApp</c>.)</summary>
    public static Action<string, Exception>? onListenerError;

    // ── content filters: a game's "edit any text / image on screen" layer (null = off, no cost) ──────────────

    /// <summary>Called right after <c>node</c> (with its subtree) was inserted into a connected document — content that just
    /// appeared, before it is styled, laid out or painted. Changes made here are painted in the same frame. Null = off.</summary>
    public static Action<Node>? SubtreeConnected;
    /// <summary>Every data write to a CONNECTED Text node passes through this: (node, the value the writer wants) → the value
    /// to store. The component reconciler's text updates included, so a replaced text stays replaced across re-renders with
    /// no flicker. Not called for detached nodes (use <see cref="SubtreeConnected"/>). Null = off.</summary>
    public static Func<Text, string, string>? TextFilter;
    /// <summary>Every attribute write on a CONNECTED element passes through this: (element, name, value) → the value to store
    /// (an image's <c>src</c> property included). Null = off.</summary>
    public static Func<Element, string, string, string>? AttributeFilter;
    private static bool _inText, _inAttr, _inConnected;
    internal static string FilterText(Text t, string v)
    {
        if (_inText || TextFilter is not { } f)
            return v;
        _inText = true;
        try
        {
            return f(t, v) ?? v;
        }
        catch (Exception e) { FilterFailed("TextFilter", e); return v; }
        finally { _inText = false; }
    }
    internal static string FilterAttr(Element el, string name, string v)
    {
        if (_inAttr || AttributeFilter is not { } f)
            return v;
        _inAttr = true;
        try
        {
            return f(el, name, v) ?? v;
        }
        catch (Exception e) { FilterFailed("AttributeFilter", e); return v; }
        finally { _inAttr = false; }
    }
    private static void RunSubtreeConnected(Node n)
    {
        if (_inConnected || SubtreeConnected is not { } f)
            return;
        _inConnected = true;
        try
        {
            f(n);
        }
        catch (Exception e) { FilterFailed("SubtreeConnected", e); }
        finally { _inConnected = false; }
    }
    private static void FilterFailed(string what, Exception e)
    {
        if (onListenerError != null)
            onListenerError(what, e);
        else
            Console.Error.WriteLine($"[dom] {what} threw: {e.Message}");
    }

    // ── mutation hooks (style / layout invalidation) ─────────────────────────────

    internal static void OnInserted(Node parent, Node child)
    {
        LiveRanges.Inserted(parent, child);   // [dom-text] live ranges (before the connected check: ranges live in any tree)
        if (!parent._connected)
            return;
        Css.StyleEngine.NodeInserted(parent, child);
        Layout.LayoutEngine.ChildrenChanged(parent);
        if (child is Element)
            EnsureHooked();
        if (SubtreeConnected != null)
            RunSubtreeConnected(child);
    }

    internal static void OnRemoving(Node parent, Node child)
    {
        LiveRanges.Removing(parent, child);   // [dom-text]
        if (child._connected)
            Input.NodeRemoving(child);
    }

    internal static void OnRemoved(Node parent, Node child, bool wasConnected)
    {
        if (!wasConnected)
            return;
        Css.StyleEngine.NodeRemoved(parent, child);
        Layout.LayoutEngine.ChildrenChanged(parent);
    }

    internal static void OnTextChanged(Text t)
    {
        if (!t._connected || t._parent == null)
            return;
        if (t._parent is HTMLStyleElement s)
        {
            s._sheetTextVersion = -1;
            OnStyleSheetsChanged(s.OwnerDocOrSelf());
            return;
        }
        if (t._parent is SVGElement se)
            se.TouchSvg(false);   // [perf-dom] SVG text content (snapshots reuse unchanged elements)
        Layout.LayoutEngine.TextChanged(t);
    }

    internal static void OnAttributeChanged(Element el, string name, string? oldValue, string? newValue)
    {
        if (!el._connected)
            return;
        Css.StyleEngine.AttributeChanged(el, name, oldValue, newValue);
    }

    internal static void OnFormStateChanged(Element el)
    {
        if (!el._connected)
            return;
        Css.StyleEngine.StateChanged(el);
        Layout.LayoutEngine.ContentChanged(el, sizeMayChange: true);
    }

    internal static void OnReplacedContentChanged(Element el, bool sizeChanged)
    {
        if (!el._connected)
            return;
        Layout.LayoutEngine.ContentChanged(el, sizeChanged);
    }

    internal static void OnStyleSheetsChanged(Document doc) => Css.StyleEngine.SheetsChanged(doc);
}

/// <summary>setTimeout / setInterval / requestAnimationFrame / queued callbacks on the DOM clock.</summary>
internal sealed class TimerQueue
{
    private sealed class Timer
    {
        public int Id; public double Due, Interval; public Action Fn = null!; public bool Repeat, Dead; public long Seq;
    }
    private readonly List<Timer> _timers = new();
    private readonly List<Action> _queued = new(), _running = new();
    private readonly List<(int id, Action<double> cb)> _raf = new(), _rafRun = new();
    private int _nextId = 1;
    private long _seq;

    public int Add(Action fn, double ms, bool repeat)
    {
        DOM.EnsureHooked();
        if (double.IsNaN(ms) || ms < 0)
            ms = 0;
        var t = new Timer { Id = _nextId++, Due = DOM.Now + ms, Interval = Math.Max(repeat ? 1 : 0, ms), Fn = fn, Repeat = repeat, Seq = _seq++ };
        _timers.Add(t);
        return t.Id;
    }

    public void Clear(int id)
    {
        foreach (var t in _timers)
        if (t.Id == id)
            t.Dead = true;
    }

    /// <summary>Run <paramref name="fn"/> at the start of the next DOM tick (events, storage writes).</summary>
    public void Queue(Action fn)
    {
        DOM.EnsureHooked();
        _queued.Add(fn);
    }

    public int RequestFrame(Action<double> cb)
    {
        DOM.EnsureHooked();
        if (BdvEngine.Three.ThreeApp.Instance != null)
            return BdvEngine.Three.ThreeApp.RequestFrame(cb);
        int id = _nextId++;
        _raf.Add((id, cb));
        return id;
    }

    public void CancelFrame(int id)
    {
        if (BdvEngine.Three.ThreeApp.Instance != null)
            BdvEngine.Three.ThreeApp.CancelFrame(id);
        _raf.RemoveAll(r => r.id == id);
    }

    public void Run(double now)
    {
        RunTimers(now);
        RunFrames(now);
    }

    // ── idle callbacks (requestIdleCallback) ──
    private sealed class IdleCb
    {
        public int Id; public Action<IdleDeadline> Fn = null!; public double TimeoutDue; public bool Dead;
    }
    private readonly List<IdleCb> _idle = new(), _idleRun = new(), _idleLeft = new();
    public int RequestIdle(Action<IdleDeadline> fn, double timeoutMs)
    {
        DOM.EnsureHooked();
        var c = new IdleCb { Id = _nextId++, Fn = fn, TimeoutDue = timeoutMs > 0 ? DOM.Now + timeoutMs : double.PositiveInfinity };
        _idle.Add(c);
        return c.Id;
    }
    public void CancelIdle(int id)
    {
        foreach (var c in _idle)
        if (c.Id == id)
            c.Dead = true;
        Clear(id);
    }
    public int PendingIdle => _idle.Count;

    /// <summary>One idle period of <paramref name="budgetMs"/> (Chrome: what the frame left of the refresh interval, ≤ 50 ms):
    /// the idle callbacks posted before it run in order while time remains; the rest — and those posted during the period —
    /// wait for the next one. A callback whose <c>timeout</c> passed runs regardless, with <c>didTimeout</c>.</summary>
    public void RunIdle(double budgetMs, double now)
    {
        if (_idle.Count == 0)
            return;
        _idleRun.Clear();
        _idleRun.AddRange(_idle);
        _idle.Clear();
        _idleLeft.Clear();
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var c in _idleRun)
        {
            if (c.Dead)
                continue;
            bool timedOut = now >= c.TimeoutDue;
            if (!timedOut && budgetMs - System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds <= 0)
            {
                _idleLeft.Add(c);
                continue;
            }
            DOM.ScriptDepth++;
            try
            {
                c.Fn(new IdleDeadline(start, budgetMs, timedOut));
            }
            catch (Exception e) { DOM.ReportListenerError("idle callback", e); }
            finally { DOM.ScriptDepth--; }
            RunQueued();
        }
        if (_idleLeft.Count > 0)
            _idle.InsertRange(0, _idleLeft);
        _idleRun.Clear();
        _idleLeft.Clear();
    }

    /// <summary>Queued callbacks, then the timers due by <paramref name="now"/>.</summary>
    public void RunTimers(double now)
    {
        RunQueued();
        // timers due by now, in due order (ties: creation order); callbacks may add / clear timers
        for (int guard = 0; guard < 10000; guard++)
        {
            Timer? next = null;
            foreach (var t in _timers)
                if (!t.Dead && t.Due <= now && (next == null || t.Due < next.Due || (t.Due == next.Due && t.Seq < next.Seq)))
                    next = t;
            if (next == null)
                break;
            if (next.Repeat)
            {
                next.Due += next.Interval;
                if (next.Due <= now - 1000)
                    next.Due = now + next.Interval;
                next.Seq = _seq++;
            }
            else
                next.Dead = true;
            DOM.ScriptDepth++;
            try
            {
                next.Fn();
            }
            catch (Exception e) { DOM.ReportListenerError("timer", e); }
            finally { DOM.ScriptDepth--; }
            RunQueued();
        }
        _timers.RemoveAll(t => t.Dead);
    }

    /// <summary>requestAnimationFrame callbacks (when the DOM runs its own frame queue).</summary>
    public void RunFrames(double now)
    {
        if (_raf.Count > 0)
        {
            _rafRun.Clear();
            _rafRun.AddRange(_raf);
            _raf.Clear();
            foreach (var (_, cb) in _rafRun)
            {
                DOM.ScriptDepth++;
                try
                {
                    cb(now);
                }
                catch (Exception e) { DOM.ReportListenerError("requestAnimationFrame", e); }
                finally { DOM.ScriptDepth--; }
            }
            RunQueued();
        }
    }

    public void RunQueued()
    {
        for (int guard = 0; guard < 100 && _queued.Count > 0; guard++)
        {
            _running.Clear();
            _running.AddRange(_queued);
            _queued.Clear();
            foreach (var f in _running)
            {
                DOM.ScriptDepth++;
                try
                {
                    f();
                }
                catch (Exception e) { DOM.ReportListenerError("queued callback", e); }
                finally { DOM.ScriptDepth--; }
            }
        }
    }

    internal int PendingTimers => _timers.Count(t => !t.Dead);
    internal bool HasQueued => _queued.Count > 0;
}

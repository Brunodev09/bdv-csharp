namespace BdvEngine.Web;

/// <summary>[web-view] What a platform web view does (MacWebView: WKWebView; WinWebView: WebView2). Main thread only;
/// window coordinates are points of <see cref="Engine.VisibleWindow"/>, top-left origin.</summary>
internal interface IWebViewNative : IDisposable
{
    WebView? Owner
    {
        get; set;
    }
    void Load(string url);
    void GoBack();
    void GoForward();
    void Reload();
    void Stop();
    /// <summary>Copy the page state into <see cref="Owner"/> (url, title, loading, progress, history, focus).</summary>
    void Poll();
    /// <summary>Put the view at (x, y, w, h); only <paramref name="visible"/> (rects relative to the view, disjoint) shows,
    /// and only <paramref name="clickable"/> (a part of it: what no game box above takes) gets the mouse — an empty list
    /// shows nothing but keeps the page "on screen" (it keeps rendering, snapshots work). <paramref name="windowH"/> = the
    /// window's height in points.</summary>
    void Place(double x, double y, double w, double h, IReadOnlyList<WebViewRect> visible, IReadOnlyList<WebViewRect> clickable, double windowH);
    /// <summary>Off screen (no element shows it): the page runs as a background tab.</summary>
    void Hide();
    void Focus();
    void Blur();
    /// <summary>Start a snapshot; the pixels land in Owner._snapBuf (_snapW/_snapH, _snapReady) from a native callback.</summary>
    bool Snapshot();
    void Eval(string script, Action<string?, string?> done);
}

/// <summary>[web-view] A rectangle in points.</summary>
internal readonly record struct WebViewRect(double X, double Y, double W, double H)
{
    public double R => X + W;
    public double B => Y + H;
    public bool Empty => W <= 0 || H <= 0;
    public WebViewRect Intersect(WebViewRect o)
    {
        double x0 = Math.Max(X, o.X), y0 = Math.Max(Y, o.Y), x1 = Math.Min(R, o.R), y1 = Math.Min(B, o.B);
        return x1 > x0 && y1 > y0 ? new(x0, y0, x1 - x0, y1 - y0) : default;
    }
    public bool Contains(WebViewRect o) => o.X >= X && o.Y >= Y && o.R <= R && o.B <= B;
    public bool Contains(double x, double y) => x >= X && y >= Y && x < R && y < B;
}

/// <summary>[web-view] Rectangle subtraction for the visible part of a covered view: (rect − holes) as disjoint rects.</summary>
public static class WebViewRegion
{
    /// <summary><paramref name="rect"/> minus every hole, as disjoint rects (null when more than <paramref name="max"/>).
    /// Holes are (x, y, w, h).</summary>
    public static List<(double X, double Y, double W, double H)>? Subtract((double X, double Y, double W, double H) rect, IEnumerable<(double X, double Y, double W, double H)> holes, int max = 64)
    {
        var r = SubtractCore(new WebViewRect(rect.X, rect.Y, rect.W, rect.H), holes.Select(h => new WebViewRect(h.X, h.Y, h.W, h.H)), max);
        return r?.Select(x => (x.X, x.Y, x.W, x.H)).ToList();
    }

    internal static List<WebViewRect>? SubtractCore(WebViewRect rect, IEnumerable<WebViewRect> holes, int max)
    {
        var cur = new List<WebViewRect>();
        if (!rect.Empty)
            cur.Add(rect);
        var next = new List<WebViewRect>();
        foreach (var h in holes)
        {
            if (h.Empty)
                continue;
            next.Clear();
            foreach (var r in cur)
            {
                var i = r.Intersect(h);
                if (i.Empty)
                {
                    next.Add(r);
                    continue;
                }
                // top band, bottom band, then left / right of the hole within its rows
                if (i.Y > r.Y)
                    next.Add(new(r.X, r.Y, r.W, i.Y - r.Y));
                if (i.B < r.B)
                    next.Add(new(r.X, i.B, r.W, r.B - i.B));
                if (i.X > r.X)
                    next.Add(new(r.X, i.Y, i.X - r.X, i.H));
                if (i.R < r.R)
                    next.Add(new(i.R, i.Y, r.R - i.R, i.H));
            }
            (cur, next) = (next, cur);
            if (cur.Count > max)
                return null;
        }
        return cur;
    }
}

/// <summary>[web-view] Every live <see cref="WebView"/>: native views made when a window exists, polled each tick (events),
/// placed after the DOM paints, snapshotted, torn down with the run.</summary>
internal static class WebViewHost
{
    private static readonly List<WebView> _views = new();
    private static readonly HashSet<WebView> _changed = new();
    private static readonly List<Action> _posted = new();
    private static readonly HashSet<WebView> _placed = new();
    private static readonly Dictionary<WebView, Mode> _mode = new();
    private static bool _shutdownHooked, _shut;
    private static int _scopeDepth;

    internal enum Mode
    {
        Detached, Covered, Partial, Live
    }

    internal static IReadOnlyList<WebView> Views => _views;
    /// <summary>BDV_WEBVIEW_DEBUG=1: placement / snapshot decisions on stdout.</summary>
    internal static readonly bool Debug = Environment.GetEnvironmentVariable("BDV_WEBVIEW_DEBUG") == "1";
    internal static bool Any => _views.Count > 0;

    internal static void Register(WebView v)
    {
        _views.Add(v);
        HookShutdown();
    }
    internal static void Unregister(WebView v)
    {
        _views.Remove(v);
        _changed.Remove(v);
        _placed.Remove(v);
        _mode.Remove(v);
    }
    internal static void MarkChanged(WebView v) => _changed.Add(v);
    /// <summary>Run <paramref name="a"/> from the next tick (native callbacks never call game code directly).</summary>
    internal static void Post(Action a)
    {
        lock (_posted)
            _posted.Add(a);
    }
    internal static void Report(string what, Exception e) => Console.Error.WriteLine($"[webview] {what}: {e.GetType().Name}: {e.Message}");

    /// <summary>Native calls happen inside one of these (macOS: an autorelease pool).</summary>
    internal static IDisposable Scope() => OperatingSystem.IsMacOS() ? new MacScope() : NoScope.I;
    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope I = new(); public void Dispose()
        {
        }
    }
    private sealed class MacScope : IDisposable
    {
        private readonly ObjCRt.Pool _p = ObjCRt.Pool.Push();
        public MacScope()
        {
            _scopeDepth++;
        }
        public void Dispose()
        {
            _scopeDepth--;
            _p.Dispose();
        }
    }

    // ── availability ─────────────────────────────────────────────────────────────────

    private static string? _platformReason;
    private static bool _platformChecked;
    /// <summary>Null when this platform has a native web view, else why not.</summary>
    internal static string? PlatformReason()
    {
        if (_platformChecked)
            return _platformReason;
        _platformChecked = true;
        try
        {
            if (OperatingSystem.IsMacOS())
                _platformReason = MacWebView.Available();
            else if (OperatingSystem.IsWindows())
                _platformReason = WinWebView.Available();
            else
                _platformReason = "no native web view on this platform (" + System.Runtime.InteropServices.RuntimeInformation.OSDescription + ")";
        }
        catch (Exception e) { _platformReason = "web view unavailable: " + e.Message; }
        return _platformReason;
    }

    /// <summary>Null when a native view can be made now, else why not.</summary>
    internal static string? CreateReason()
    {
        if (Environment.GetEnvironmentVariable("BDV_WEBVIEW") == "0")
            return "web views are switched off (BDV_WEBVIEW=0)";
        if (PlatformReason() is { } p)
            return p;
        if (_shut)
            return "the run has ended";
        if (Engine.VisibleWindow == null)
            return Engine.Current == null ? "no engine window (headless)" : "no visible window (hidden / automated run: pages never load there)";
        return null;
    }

    // ── the tick ─────────────────────────────────────────────────────────────────────

    /// <summary>Every engine tick (from the DOM's): make the native views a window now allows, read their state, fire the
    /// events, upload snapshots.</summary>
    internal static void Tick()
    {
        if (_views.Count == 0 && _posted.Count == 0)
        {
            if (OperatingSystem.IsMacOS())
                ObjCRt.FreeDueBlocks();
            SyncWindowFocus();
            return;
        }
        using (Scope())
        {
            bool can = CreateReason() == null;
            for (int i = 0; i < _views.Count; i++)
            {
                var v = _views[i];
                if (v._native == null && can)
                {
                    try
                    {
                        v._native = CreateNative();
                    }
                    catch (Exception e) { Report("create", e); can = false; }
                    if (v._native != null)
                    {
                        v._native.Owner = v;
                        if (v._pendingUrl is { } u)
                        {
                            v._pendingUrl = null;
                            v._native.Load(u);
                        }
                    }
                }
                if (v._native == null)
                    continue;
                bool hadFocus = v.HasFocus;
                string url = v.Url, title = v.Title, err = v.Error ?? "";
                bool loading = v.IsLoading, back = v.CanGoBack, fwd = v.CanGoForward;
                double prog = v.Progress;
                try
                {
                    v._native.Poll();
                }
                catch (Exception e) { Report("poll", e); }
                if (v.HasFocus && !hadFocus)
                    InputManager.ReleaseAll();   // the keys held when the page took the keyboard never come up for the game
                if (url != v.Url || title != v.Title || loading != v.IsLoading || back != v.CanGoBack || fwd != v.CanGoForward
                    || Math.Abs(prog - v.Progress) > 0.009 || err != (v.Error ?? "") || hadFocus != v.HasFocus)
                    _changed.Add(v);
                v.UploadSnapshot();
            }
            if (OperatingSystem.IsMacOS())
                ObjCRt.FreeDueBlocks();
        }
        // events: posted callbacks first (new windows, closes, dialogs, script results), then one Changed per view
        List<Action>? posted = null;
        lock (_posted)
        if (_posted.Count > 0)
        {
            posted = new(_posted);
            _posted.Clear();
        }
        if (posted != null)
        foreach (var a in posted)
        {
            try
            {
                a();
            }
            catch (Exception e) { Report("event", e); }
        }
        if (_changed.Count > 0)
        {
            var list = _changed.ToList();
            _changed.Clear();
            foreach (var v in list)
            if (!v.IsDisposed)
                v.RaiseChanged();
        }
        SyncWindowFocus();
    }

    /// <summary>The game's document loses / gets back the keyboard, as a browser's top window does when an &lt;iframe&gt; takes
    /// it: <c>blur</c> / <c>focus</c> on window (games drop "key held alone" states there: the keyups they get next are the
    /// releases <see cref="InputManager.ReleaseAll"/> sends).</summary>
    private static void SyncWindowFocus()
    {
        bool page = false;
        foreach (var v in _views)
        if (v.HasFocus && !v.IsDisposed)
        {
            page = true;
            break;
        }
        if (page != _pageKeyboard)
        {
            _pageKeyboard = page;
            try
            {
                Dom.DOM.window.dispatchEvent(new Dom.FocusEvent(page ? "blur" : "focus") { isTrusted = true });
            }
            catch (Exception e) { Report("window " + (page ? "blur" : "focus"), e); }
        }
    }
    private static bool _pageKeyboard;

    private static IWebViewNative? CreateNative()
    {
        var win = Engine.VisibleWindow;
        if (win == null)
            return null;
        if (OperatingSystem.IsMacOS())
            return MacWebView.Create(win);
        if (OperatingSystem.IsWindows())
            return WinWebView.Create(win);
        return null;
    }

    // ── placement (after the DOM painted) ────────────────────────────────────────────

    private static int _frame;
    /// <summary>A placement pass starts (the DOM painted a frame).</summary>
    internal static void BeginPlacement()
    {
        _placed.Clear();
        _frame++;
    }

    /// <summary>Show <paramref name="v"/> at <paramref name="rect"/> (CSS px of the DOM viewport), visible only in
    /// <paramref name="visible"/> (CSS px, disjoint; empty = covered) and taking the mouse only in <paramref name="clickable"/>
    /// (a part of it); <paramref name="live"/> false = keep the native view off screen (transformed / faded: the element
    /// paints the snapshot).</summary>
    internal static void Place(WebView v, WebViewRect rect, List<WebViewRect> visible, List<WebViewRect> clickable, bool live)
    {
        if (v._native == null || v.IsDisposed || !_placed.Add(v))
            return;
        var win = Engine.VisibleWindow;
        if (win == null)
            return;
        var (k, dx, dy) = Engine.ViewportToWindow(win, Dom.DOM.ViewportWidth, Dom.DOM.ViewportHeight);
        var frame = new WebViewRect(rect.X * k + dx, rect.Y * k + dy, rect.W * k, rect.H * k);
        var local = new List<WebViewRect>(visible.Count);
        var click = new List<WebViewRect>(clickable.Count);
        if (live)
        {
            foreach (var r in visible)
                local.Add(new((r.X - rect.X) * k, (r.Y - rect.Y) * k, r.W * k, r.H * k));
            foreach (var r in clickable)
                click.Add(new((r.X - rect.X) * k, (r.Y - rect.Y) * k, r.W * k, r.H * k));
        }
        double total = rect.W * rect.H, shown = 0;
        foreach (var r in visible)
            shown += r.W * r.H;
        var mode = !live || local.Count == 0 ? Mode.Covered : shown >= total - 0.5 ? Mode.Live : Mode.Partial;
        using (Scope())
        {
            try
            {
                v._native.Place(frame.X, frame.Y, frame.W, frame.H, local, click, win.Size.Y);
            }
            catch (Exception e) { Report("place", e); }
        }
        var was = _mode.GetValueOrDefault(v);
        if (Debug && (was != mode || Dom.DOM.Frame % 60 == 0))
            Console.WriteLine($"[webview] {mode} frame {frame} rects {local.Count} clickable {click.Count} (k {k} dx {dx} dy {dy}) snap v{v.SnapshotVersion} inflight {v._snapInFlight}");
        _mode[v] = mode;
        v.IsLive = mode != Mode.Covered;
        // snapshots: the picture the element paints where the live view is not (covered, faded, under translucent covers)
        if (mode == Mode.Covered && was is Mode.Live or Mode.Partial)
            v._snapWanted = true;   // just covered: catch up now
        long every = mode switch
        {
            Mode.Covered => 250,
            Mode.Partial => 700,
            _ => 3000
        };
        if (v.IsLoading && mode == Mode.Live)
            every = 1000;
        long now = Environment.TickCount64;
        if (!v._snapInFlight && (v._snapWanted || now - v._snapLastMs >= every))
        {
            using (Scope())
            {
                bool started = false;
                try
                {
                    started = v._native.Snapshot();
                }
                catch (Exception e) { Report("snapshot", e); }
                if (started)
                {
                    v._snapInFlight = true;
                    v._snapWanted = false;
                    v._snapLastMs = now;
                }
            }
        }
    }

    /// <summary>The placement pass ends: views no element showed go off screen.</summary>
    internal static void EndPlacement()
    {
        foreach (var v in _views)
        {
            if (v._native == null || _placed.Contains(v))
                continue;
            if (_mode.GetValueOrDefault(v) != Mode.Detached)
            {
                using (Scope())
                {
                    try
                    {
                        v._native.Hide();
                    }
                    catch (Exception e) { Report("hide", e); }
                }
                _mode[v] = Mode.Detached;
                v.IsLive = false;
            }
        }
    }

    internal static Mode ModeOf(WebView v) => _mode.GetValueOrDefault(v);

    // ── data, teardown ───────────────────────────────────────────────────────────────

    internal static void ClearData(Action? done)
    {
        if (PlatformReason() != null)
        {
            done?.Invoke();
            return;
        }
        using (Scope())
        {
            if (OperatingSystem.IsMacOS())
                MacWebView.ClearData(() => Post(() => done?.Invoke()));
            else if (OperatingSystem.IsWindows())
                WinWebView.ClearData(() => Post(() => done?.Invoke()));
            else
                done?.Invoke();
        }
    }

    private static void HookShutdown()
    {
        if (_shutdownHooked)
            return;
        _shutdownHooked = true;
        // a hosted run (tools/Live) ends long before the process: its native views, delegates and callbacks must go with it
        if (BdvEngine.Dev.LiveHosting.IsHosted)
            BdvEngine.Dev.LiveHosting.AtExit(Shutdown);
    }

    /// <summary>Close every view and release the platform objects (the engine's window closes / a hosted run ends).</summary>
    internal static void Shutdown()
    {
        if (_shut)
            return;
        _shut = true;
        foreach (var v in _views.ToList())
        {
            try
            {
                v.Dispose();
            }
            catch (Exception e) { Report("shutdown", e); }
        }
        _views.Clear();
        lock (_posted)
            _posted.Clear();
        try
        {
            if (OperatingSystem.IsMacOS())
                MacWebView.Shutdown();
            else if (OperatingSystem.IsWindows())
                WinWebView.Shutdown();
        }
        catch (Exception e) { Report("shutdown", e); }
    }
}

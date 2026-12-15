
namespace BdvEngine.Web;

/// <summary>
/// [web-view] A real web browser view inside the game window: the platform's own engine (WKWebView on macOS, WebView2 on
/// Windows) hosted as a native child view of the engine's window. Load any URL — sign in, scroll, type, play video and
/// sound, open popups — and show it where a DOM element sits: <c>&lt;webview&gt;</c> (<see cref="Dom.HTMLWebViewElement"/>)
/// keeps the native view on the element's box every frame, under whatever the DOM paints above it (other windows, menus),
/// and shows a snapshot of the page wherever the live view cannot be (covered, faded, rotated). docs/native/webview.md.
/// <para>A <see cref="WebView"/> lives until <see cref="Dispose"/>: an element only shows it, so a page survives its element
/// being unmounted (a browser's background tab keeps playing). Everything runs on the main thread; state is polled every
/// frame and the events fire from the engine's tick (never from inside a native callback).</para>
/// </summary>
public sealed class WebView : IDisposable
{
    // ── platform / process-wide ──────────────────────────────────────────────────────

    /// <summary>Process-wide settings: set them before the first view is created.</summary>
    public static WebViewSettings Settings { get; } = new();

    /// <summary>The platform has a native web view (macOS 11+ WebKit; Windows with the WebView2 runtime).</summary>
    public static bool IsSupported => WebViewHost.PlatformReason() == null;

    /// <summary>Why pages cannot show natively right now (null = they can): the platform has no web view, the run is hidden
    /// / headless (automated runs never touch the network), or <c>BDV_WEBVIEW=0</c>.</summary>
    public static string? UnavailableReason => WebViewHost.CreateReason();

    /// <summary>Native views can be created now (a visible window on a supported platform, not disabled).</summary>
    public static bool CanShow => UnavailableReason == null;

    /// <summary>Remove every cookie, cache and stored site data of <see cref="WebViewSettings.DataDirectory"/> (signs out of
    /// every site). <paramref name="done"/> runs from a later tick.</summary>
    public static void ClearBrowsingData(Action? done = null) => WebViewHost.ClearData(done);

    /// <summary>Tests / tools: save the game window as the player sees it — native web views included, which the engine's
    /// own frame captures cannot see — as a PNG. False when unsupported (only macOS so far) or there is no visible window.</summary>
    public static bool CaptureWindowPng(string path)
    {
        var win = Engine.VisibleWindow;
        if (win == null || !OperatingSystem.IsMacOS())
            return false;
        nint ns = win.Native?.Cocoa ?? 0;
        if (ns == 0)
            return false;
        var px = MacWebView.CaptureWindow(ns, out int w, out int h);
        if (px == null)
            return false;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir != null)
            Directory.CreateDirectory(dir);
        using var fs = File.Create(path);
        new StbImageWriteSharp.ImageWriter().WritePng(px, w, h, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, fs);
        return true;
    }

    // ── one view ──────────────────────────────────────────────────────────────────────

    /// <summary>A new view; <paramref name="url"/> starts loading as soon as the native view exists (at once in a visible
    /// window; never in a hidden run).</summary>
    public WebView(string? url = null)
    {
        WebViewHost.Register(this);
        if (!string.IsNullOrEmpty(url))
            Load(url);
    }

    internal WebView(IWebViewNative adopted)
    {
        _native = adopted;
        adopted.Owner = this;
        WebViewHost.Register(this);
    }

    internal IWebViewNative? _native;
    internal string? _pendingUrl;   // a Load before the native view existed

    /// <summary>The page's address (the committed one; while a new page loads, the one being left — like a browser's
    /// address bar after the request starts: <see cref="RequestedUrl"/> is the one asked for).</summary>
    public string Url { get; internal set; } = "";
    /// <summary>The last address handed to <see cref="Load"/> (also before any native view exists).</summary>
    public string RequestedUrl { get; private set; } = "";
    /// <summary>The page's <c>document.title</c> ("" before it has one).</summary>
    public string Title { get; internal set; } = "";
    public bool IsLoading
    {
        get; internal set;
    }
    /// <summary>Estimated load progress 0..1 (1 when idle).</summary>
    public double Progress { get; internal set; } = 1;
    public bool CanGoBack
    {
        get; internal set;
    }
    public bool CanGoForward
    {
        get; internal set;
    }
    /// <summary>The last failed load (a localized description: "A server with the specified hostname could not be found.");
    /// null after a load that worked. <see cref="ErrorUrl"/> is the address that failed.</summary>
    public string? Error
    {
        get; internal set;
    }
    public string? ErrorUrl
    {
        get; internal set;
    }
    /// <summary>The page has the keyboard (its native view is the window's first responder).</summary>
    public bool HasFocus
    {
        get; internal set;
    }
    /// <summary>A native view exists (false: unsupported / hidden run — see <see cref="UnavailableReason"/>).</summary>
    public bool IsNative => _native != null;
    public bool IsDisposed
    {
        get; private set;
    }
    /// <summary>Shown live on screen this frame (placed by an element, not covered).</summary>
    public bool IsLive
    {
        get; internal set;
    }

    /// <summary>Url, title, loading, progress, history, error or focus changed (fires once per tick at most).</summary>
    public event Action<WebView>? Changed;
    /// <summary>The page opened a window (<c>window.open</c>, <c>target=_blank</c>, a modifier / middle click on a link). The
    /// new <see cref="WebViewNewWindow.View"/> is already loading (a popup keeps <c>window.opener</c>: sign-in flows work);
    /// show it (<c>el.view = e.View</c>) and set <see cref="WebViewNewWindow.Handled"/>, or it is disposed.</summary>
    public event Action<WebView, WebViewNewWindow>? NewWindow;
    /// <summary>The page called <c>window.close()</c>.</summary>
    public event Action<WebView>? CloseRequested;
    /// <summary><c>alert</c> / <c>confirm</c> / <c>prompt</c>: answer with <see cref="WebViewDialog.Resolve"/> (any time later);
    /// with no handler they are answered at once (OK / false / null).</summary>
    public event Action<WebView, WebViewDialog>? Dialog;

    /// <summary>Navigate to <paramref name="url"/> (a bare host gets <c>https://</c>).</summary>
    public void Load(string url)
    {
        if (IsDisposed)
            return;
        url = NormalizeUrl(url);
        RequestedUrl = url;
        Error = null;
        ErrorUrl = null;
        if (_native != null)
        {
            using var _ = WebViewHost.Scope();
            _native.Load(url);
        }
        else
        {
            _pendingUrl = url;
            if (Url.Length == 0)
                Url = url;
        }
        WebViewHost.MarkChanged(this);
    }
    public void GoBack()
    {
        if (_native != null)
        {
            using var _ = WebViewHost.Scope();
            _native.GoBack();
        }
    }
    public void GoForward()
    {
        if (_native != null)
        {
            using var _ = WebViewHost.Scope();
            _native.GoForward();
        }
    }
    public void Reload()
    {
        if (_native == null)
            return;
        Error = null;
        ErrorUrl = null;
        using var _ = WebViewHost.Scope();
        if (Url.Length == 0 && RequestedUrl.Length > 0)
            _native.Load(RequestedUrl);
        else
            _native.Reload();
    }
    public void Stop()
    {
        if (_native != null)
        {
            using var _ = WebViewHost.Scope();
            _native.Stop();
        }
    }
    /// <summary>Give the page the keyboard (the next keys go to it).</summary>
    public void Focus()
    {
        if (_native != null)
        {
            using var _ = WebViewHost.Scope();
            _native.Focus();
        }
    }
    /// <summary>Take the keyboard back for the game.</summary>
    public void Blur()
    {
        if (_native != null)
        {
            using var _ = WebViewHost.Scope();
            _native.Blur();
        }
    }

    /// <summary>Run <paramref name="script"/> in the page; <paramref name="done"/> gets (result as text, error) from a later tick.</summary>
    public void ExecuteJavaScript(string script, Action<string?, string?>? done = null)
    {
        if (_native == null)
        {
            done?.Invoke(null, WebViewHost.CreateReason() ?? "no native view");
            return;
        }
        using var _ = WebViewHost.Scope();
        _native.Eval(script, (r, e) => WebViewHost.Post(() => done?.Invoke(r, e)));
    }

    // ── the picture of the page (what <webview> paints where the live view cannot be) ─────────────────────────

    /// <summary>The last snapshot of the page (RGBA, row 0 = the top), or null before the first.</summary>
    public Texture? Snapshot => _snapTex;
    /// <summary>Bumped each time <see cref="Snapshot"/> changes.</summary>
    public int SnapshotVersion
    {
        get; private set;
    }
    /// <summary>Take a new snapshot now (it arrives in a later tick; one at a time).</summary>
    public void RequestSnapshot()
    {
        _snapWanted = true;
    }

    internal byte[]? _snapBuf;
    internal int _snapW, _snapH;
    internal bool _snapReady, _snapInFlight, _snapWanted;
    internal long _snapLastMs;
    private Texture? _snapTex;

    internal void UploadSnapshot()
    {
        if (!_snapReady || _snapBuf == null)
            return;
        _snapReady = false;
        int w = _snapW, h = _snapH;
        if (_snapTex == null || _snapTex.IsDisposed || _snapTex.Width != w || _snapTex.Height != h)
        {
            _snapTex?.Dispose();
            _snapTex = Texture.Create("webview.snapshot", w, h, _snapBuf.AsSpan(0, w * h * 4), SnapOpts, register: false);
        }
        else
            _snapTex.Update(0, 0, w, h, _snapBuf.AsSpan(0, w * h * 4), regenerateMipmaps: false);
        Dom.Paint.TextureCache.StampExternal(_snapTex);   // (layers that kept the old picture repaint)
        SnapshotVersion++;
        SnapshotChanged?.Invoke(this);
    }
    private static readonly TextureOptions SnapOpts = new() { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
    /// <summary>(the element showing the view repaints)</summary>
    internal event Action<WebView>? SnapshotChanged;

    // ── events from the native side (queued, fired from the tick) ─────────────────────────────────────────────

    internal void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this);
        }
        catch (Exception e) { WebViewHost.Report("Changed", e); }
    }
    internal void RaiseNewWindow(WebViewNewWindow nw)
    {
        try
        {
            NewWindow?.Invoke(this, nw);
        }
        catch (Exception e) { WebViewHost.Report("NewWindow", e); }
        if (!nw.Handled)
            nw.View.Dispose();
    }
    internal void RaiseClose()
    {
        try
        {
            CloseRequested?.Invoke(this);
        }
        catch (Exception e) { WebViewHost.Report("CloseRequested", e); }
    }
    internal void RaiseDialog(WebViewDialog d)
    {
        if (Dialog == null)
        {
            d.Resolve(d.Kind == WebViewDialogKind.Alert, null);
            return;
        }
        try
        {
            Dialog.Invoke(this, d);
        }
        catch (Exception e) { WebViewHost.Report("Dialog", e); d.Resolve(false, null); }
    }

    /// <summary>Close the page and free the native view (its sound stops).</summary>
    public void Dispose()
    {
        if (IsDisposed)
            return;
        IsDisposed = true;
        WebViewHost.Unregister(this);
        if (_native != null)
        {
            using var _ = WebViewHost.Scope();
            try
            {
                _native.Dispose();
            }
            catch (Exception e) { WebViewHost.Report("dispose", e); }
            _native = null;
        }
        _snapTex?.Dispose();
        _snapTex = null;
        _snapBuf = null;
    }

    /// <summary>"example.com/x" → "https://example.com/x"; "localhost:8080" → "http://localhost:8080"; schemes kept.</summary>
    public static string NormalizeUrl(string url)
    {
        var u = url.Trim();
        if (u.Length == 0)
            return "about:blank";
        int colon = u.IndexOf(':');
        bool hasScheme = colon > 0 && u[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')
                         && (u.Length > colon + 1 && u[colon + 1] == '/' || u[..colon].ToLowerInvariant() is "about" or "data" or "blob" or "javascript" or "mailto");
        if (hasScheme)
            return u;
        var host = u.Split('/', '?', '#')[0];
        bool local = host.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || host.StartsWith("127.") || host.StartsWith("[::1]");
        return (local ? "http://" : "https://") + u;
    }
}

/// <summary>[web-view] Settings for every <see cref="WebView"/> (process-wide; set before the first view).</summary>
public sealed class WebViewSettings
{
    /// <summary>Where cookies, logins, local storage and the cache live (created when missing). Null: the platform's default
    /// store for this app. A game puts it inside its save folder so a player stays signed in between sessions.</summary>
    public string? DataDirectory
    {
        get; set;
    }
    /// <summary>Appended to the platform engine's user agent. Null: what the platform browser sends (macOS: Safari's
    /// "Version/… Safari/605.1.15", so sites treat the view as Safari; Windows: Edge's).</summary>
    public string? ApplicationNameForUserAgent
    {
        get; set;
    }
    /// <summary>Keys pressed while a page has the keyboard that belong to the game instead (its shortcuts): return true and the
    /// key — and the keyboard — go to the game. Null: every key stays with the page.</summary>
    public Func<WebViewKey, bool>? GameKeys
    {
        get; set;
    }
    /// <summary>Pages can be inspected with Safari's Web Inspector (macOS 13.3+) / Edge DevTools. Env BDV_WEBVIEW_INSPECT=1.</summary>
    public bool Inspectable { get; set; } = Environment.GetEnvironmentVariable("BDV_WEBVIEW_INSPECT") == "1";
}

/// <summary>[web-view] A key that reached a page (<see cref="WebViewSettings.GameKeys"/>): <c>Key</c> is the DOM
/// <c>KeyboardEvent.key</c> without modifiers ("t", "Tab", "F5", "ArrowLeft"), <c>Code</c> the DOM <c>code</c> ("KeyT").
/// <c>Meta</c> is Command on a Mac, the Windows key on Windows.</summary>
public readonly record struct WebViewKey(string Key, string Code, bool Ctrl, bool Alt, bool Shift, bool Meta);

/// <summary>[web-view] A window a page opened (<see cref="WebView.NewWindow"/>).</summary>
public sealed class WebViewNewWindow
{
    internal WebViewNewWindow(string url, WebView view, bool background, bool popup)
    {
        Url = url;
        View = view;
        Background = background;
        Popup = popup;
    }
    /// <summary>The address it opens (may be "" for a script-written popup).</summary>
    public string Url
    {
        get;
    }
    /// <summary>The new page (already loading): show it, or it is disposed after the event.</summary>
    public WebView View
    {
        get;
    }
    /// <summary>Opened with a modifier / middle click: a background tab.</summary>
    public bool Background
    {
        get;
    }
    /// <summary><c>window.open</c> with window features (a sized popup, e.g. a sign-in window).</summary>
    public bool Popup
    {
        get;
    }
    /// <summary>Set by the handler that keeps <see cref="View"/>.</summary>
    public bool Handled
    {
        get; set;
    }
}

public enum WebViewDialogKind
{
    Alert, Confirm, Prompt
}

/// <summary>[web-view] A JavaScript dialog (<see cref="WebView.Dialog"/>). The page waits until it is resolved.</summary>
public sealed class WebViewDialog
{
    internal WebViewDialog(WebViewDialogKind kind, string message, string? defaultText, string origin, Action<bool, string?> resolve)
    {
        Kind = kind;
        Message = message;
        DefaultText = defaultText;
        Origin = origin;
        _resolve = resolve;
    }
    private Action<bool, string?>? _resolve;
    public WebViewDialogKind Kind
    {
        get;
    }
    public string Message
    {
        get;
    }
    /// <summary>prompt()'s default text.</summary>
    public string? DefaultText
    {
        get;
    }
    /// <summary>The page's host (what a browser shows as "example.com says").</summary>
    public string Origin
    {
        get;
    }
    public bool Resolved => _resolve == null;
    /// <summary>OK (true) / Cancel (false); <paramref name="text"/> is prompt()'s answer. Once.</summary>
    public void Resolve(bool ok, string? text = null)
    {
        var r = _resolve;
        _resolve = null;
        if (r == null)
            return;
        using var _ = WebViewHost.Scope();
        r(ok, text);
    }
}

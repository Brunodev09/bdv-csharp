using BdvEngine.Web;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>
/// [web-view] <c>&lt;webview&gt;</c>: shows a real web page (<see cref="WebView"/>, the platform's browser engine) in its
/// content box. The native view follows the box every frame (moves, resizes, scrolls) and only shows where nothing the DOM
/// paints later covers it — other windows, menus and tooltips above it keep their place and their clicks; there, and
/// whenever the box is faded, scaled, rotated or filtered, the element paints a snapshot of the page instead.
/// <para><c>src</c> makes and owns a view (disposed when the element leaves the document); <see cref="view"/> shows a view
/// the game owns (a browser tab: unmounting the element keeps the page alive). Replaced element, 300×150 by default.</para>
/// <para>DOM events (bubbling CustomEvents, <c>detail</c> = the <see cref="WebView"/> unless noted): <c>navigate</c> (the
/// address changed), <c>titlechange</c>, <c>loadstart</c>, <c>loadstop</c>, <c>loadfail</c>, <c>pagefocus</c> (the page took
/// the keyboard), <c>newwindow</c> (detail = <see cref="WebViewNewWindow"/>: set Handled to keep it), <c>close</c>.</para>
/// <para>The <c>snapshot</c> attribute keeps the page a picture (under a dimming overlay, during a transition).</para>
/// </summary>
public sealed class HTMLWebViewElement : HTMLElement
{
    internal static readonly HashSet<HTMLWebViewElement> Connected = new();

    internal HTMLWebViewElement(Document d) : base(d, "webview") { }

    private WebView? _view;
    private bool _owned, _subscribed;
    private string _lastUrl = "", _lastTitle = "", _lastError = "";
    private bool _lastLoading, _lastFocus;

    /// <summary>The page shown (null: an empty white box). Setting it does not dispose the previous one unless this element
    /// made it from <c>src</c>.</summary>
    public WebView? view
    {
        get => _view;
        set => Attach(value, owned: false);
    }

    /// <summary>The address of a page this element makes and owns (ignored while a game-owned <see cref="view"/> is shown).</summary>
    public string src
    {
        get => getAttribute("src") ?? ""; set => setAttribute("src", value);
    }

    /// <summary>Keep the page a snapshot (no live native view): the <c>snapshot</c> attribute.</summary>
    public bool snapshot
    {
        get => hasAttribute("snapshot"); set => toggleAttribute("snapshot", value);
    }

    public string url => _view?.Url ?? "";
    /// <summary>The page's document.title (<c>title</c> is the HTML tooltip attribute).</summary>
    public string pageTitle => _view?.Title ?? "";
    public bool isLoading => _view?.IsLoading ?? false;
    public bool canGoBack => _view?.CanGoBack ?? false;
    public bool canGoForward => _view?.CanGoForward ?? false;
    public void loadURL(string url)
    {
        if (_view != null)
            _view.Load(url);
        else
            src = url;
    }
    public void goBack() => _view?.GoBack();
    public void goForward() => _view?.GoForward();
    public void reload() => _view?.Reload();
    public void stop() => _view?.Stop();

    internal override bool IsFocusable => true;
    internal override int DefaultTabIndex => 0;

    private void Attach(WebView? v, bool owned)
    {
        if (ReferenceEquals(v, _view))
        {
            _owned = owned && v != null;
            return;
        }
        Unsubscribe();
        if (_owned)
            _view?.Dispose();
        _view = v;
        _owned = owned && v != null;
        if (v != null)
        {
            _lastUrl = v.Url;
            _lastTitle = v.Title;
            _lastLoading = v.IsLoading;
            _lastError = v.Error ?? "";
            _lastFocus = v.HasFocus;
            if (_connected)
                Subscribe();
        }
        DOM.OnReplacedContentChanged(this, false);
    }

    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);
        if (name == "src" && !string.IsNullOrEmpty(newValue))
        {
            if (_view == null)
                Attach(new WebView(newValue), owned: true);
            else if (_owned && newValue != oldValue)
                _view.Load(newValue);
        }
        else if (name == "snapshot")
            DOM.OnReplacedContentChanged(this, false);
    }

    internal override void OnConnectedChanged(bool connected)
    {
        base.OnConnectedChanged(connected);
        if (connected)
        {
            Connected.Add(this);
            if (_view != null)
                Subscribe();
        }
        else
        {
            Connected.Remove(this);
            Unsubscribe();
            if (_owned && _view != null)
                // re-parenting removes and re-inserts: an owned page goes only if the element is still out next tick
                WebViewHost.Post(() => { if (!_connected && _owned && _view != null) { var v = _view; _view = null; _owned = false; v.Dispose(); } });
        }
    }

    private void Subscribe()
    {
        if (_subscribed || _view == null)
            return;
        _subscribed = true;
        _view.Changed += OnChanged;
        _view.SnapshotChanged += OnSnapshot;
        _view.NewWindow += OnNewWindow;
        _view.CloseRequested += OnClose;
        addEventListener("focus", OnDomFocus);
        addEventListener("blur", OnDomBlur);
    }

    private void Unsubscribe()
    {
        if (!_subscribed || _view == null)
        {
            _subscribed = false;
            return;
        }
        _subscribed = false;
        _view.Changed -= OnChanged;
        _view.SnapshotChanged -= OnSnapshot;
        _view.NewWindow -= OnNewWindow;
        _view.CloseRequested -= OnClose;
        removeEventListener("focus", OnDomFocus);
        removeEventListener("blur", OnDomBlur);
    }

    private void OnSnapshot(WebView v) => DOM.OnReplacedContentChanged(this, false);

    private void Fire(string type, object? detail) => dispatchEvent(new CustomEvent(type, new EventInit { bubbles = true, detail = detail }));

    private void OnChanged(WebView v)
    {
        if (!ReferenceEquals(v, _view))
            return;
        if (v.IsLoading && !_lastLoading)
            Fire("loadstart", v);
        if (v.Url != _lastUrl)
        {
            _lastUrl = v.Url;
            Fire("navigate", v);
        }
        if (v.Title != _lastTitle)
        {
            _lastTitle = v.Title;
            Fire("titlechange", v);
        }
        string err = v.Error ?? "";
        if (err != _lastError)
        {
            _lastError = err;
            if (err.Length > 0)
                Fire("loadfail", v);
        }
        if (!v.IsLoading && _lastLoading)
            Fire("loadstop", v);
        _lastLoading = v.IsLoading;
        if (v.HasFocus != _lastFocus)
        {
            _lastFocus = v.HasFocus;
            if (v.HasFocus)
            {
                // the page took the keyboard (a click in it): the DOM's focus follows
                if (OwnerDocOrSelf()._active != this)
                    DOM.Input.Focus(this, fromPointer: true);
                Fire("pagefocus", v);
            }
        }
    }

    private void OnNewWindow(WebView v, WebViewNewWindow nw) => Fire("newwindow", nw);
    private void OnClose(WebView v) => Fire("close", v);

    private void OnDomFocus(Event e)
    {
        if (_view is { HasFocus: false } v)
            v.Focus();
    }
    private void OnDomBlur(Event e)
    {
        if (_view is { HasFocus: true } v)
            v.Blur();
    }
}

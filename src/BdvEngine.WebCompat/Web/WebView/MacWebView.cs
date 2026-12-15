using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.Windowing;
using static BdvEngine.Web.ObjCRt;

namespace BdvEngine.Web;

/// <summary>
/// [web-view] macOS: a WKWebView inside a container view ("BdvWebViewHost", flipped) that is a subview of the game window's
/// content view, above the engine's Metal layer. The container shows only the parts of the page the DOM leaves uncovered
/// (a CAShapeLayer mask of disjoint rects) and answers hit tests only there, so clicks on game windows drawn above the page
/// fall through to the game. One shared delegate object ("BdvWebViewDelegate") is every view's navigation + UI delegate.
/// Classes are defined at run time (ObjCRt.DefineClass); a hot-reloaded run re-points their methods.
/// </summary>
internal sealed unsafe class MacWebView : IWebViewNative
{
    private const string WebKitPath = "/System/Library/Frameworks/WebKit.framework/WebKit";
    private const string HostClass = "BdvWebViewHost", DelegateClass = "BdvWebViewDelegate";

    private static bool _loaded;
    private static nint _delegate, _keyMonitor, _keyMonitorBlock, _nsViewClass;
    private static readonly Dictionary<nint, MacWebView> _byWeb = new(), _byHost = new();
    private static readonly Dictionary<long, object> _pending = new();   // block contexts → what they finish
    private static long _nextId = 1;

    private nint _web, _host, _mask, _window, _content;
    private bool _hidden = true, _contentFlipped;
    private CGRect _frame = new(-1, -1, -1, -1);
    private readonly List<WebViewRect> _shown = new();   // host-local, top-left points
    private readonly List<WebViewRect> _clickable = new();   // the part of _shown that takes the mouse
    private bool _masked;
    private nint _lastTitle, _lastUrl;
    private readonly List<nint> _dialogBlocks = new();   // copied completion handlers not answered yet

    public WebView? Owner
    {
        get; set;
    }

    // ── availability, process setup ──────────────────────────────────────────────────

    internal static string? Available()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(11))
            return "the web view needs macOS 11 or later";
        if (!NativeLibrary.TryLoad(WebKitPath, out _))
            return "WebKit could not be loaded";
        if (Cls("WKWebView") == 0)
            return "WebKit has no WKWebView";
        return null;
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
            return;
        NativeLibrary.TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit", out _);
        NativeLibrary.TryLoad(WebKitPath, out _);
        NativeLibrary.TryLoad("/System/Library/Frameworks/QuartzCore.framework/QuartzCore", out _);
        _nsViewClass = Cls("NSView");
        DefineClass(HostClass, "NSView", new (string, nint, string)[]
        {
            ("isFlipped", (nint)(delegate* unmanaged<nint, nint, byte>)&HostIsFlipped, "c@:"),
            ("hitTest:", (nint)(delegate* unmanaged<nint, nint, CGPoint, nint>)&HostHitTest, "@@:{CGPoint=dd}"),
        });
        DefineClass(DelegateClass, "NSObject", new (string, nint, string)[]
        {
            ("webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint>)&CreateWebView, "@@:@@@@"),
            ("webViewDidClose:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&DidClose, "v@:@"),
            ("webView:decidePolicyForNavigationAction:decisionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DecidePolicy, "v@:@@@?"),
            ("webView:didStartProvisionalNavigation:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidStart, "v@:@@"),
            ("webView:didFailProvisionalNavigation:withError:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DidFail, "v@:@@@"),
            ("webView:didFailNavigation:withError:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DidFail, "v@:@@@"),
            ("webViewWebContentProcessDidTerminate:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ContentDied, "v@:@"),
            ("webView:runJavaScriptAlertPanelWithMessage:initiatedByFrame:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&Alert, "v@:@@@@?"),
            ("webView:runJavaScriptConfirmPanelWithMessage:initiatedByFrame:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&Confirm, "v@:@@@@?"),
            ("webView:runJavaScriptTextInputPanelWithPrompt:defaultText:initiatedByFrame:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, void>)&Prompt, "v@:@@@@@?"),
            ("webView:runOpenPanelWithParameters:initiatedByFrame:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&OpenPanel, "v@:@@@@?"),
            ("webView:requestMediaCapturePermissionForOrigin:initiatedByFrame:type:decisionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, long, nint, void>)&MediaCapture, "v@:@@@q@?"),
        }, "WKNavigationDelegate", "WKUIDelegate");
        _delegate = New(DelegateClass);
        InstallEditMenu();
        InstallKeyMonitor();
        _loaded = true;
    }

    // ── one view ─────────────────────────────────────────────────────────────────────

    internal static MacWebView? Create(IWindow win)
    {
        nint nsWindow = win.Native?.Cocoa ?? 0;
        if (nsWindow == 0)
            return null;
        EnsureLoaded();
        nint config = New("WKWebViewConfiguration");
        try
        {
            Id(config, "setWebsiteDataStore:", Store());
            VLong(config, "setMediaTypesRequiringUserActionForPlayback:", 0);   // WKAudiovisualMediaTypeNone: autoplay as Safari allows
            VPtr(config, "setApplicationNameForUserAgent:", NSStr(WebView.Settings.ApplicationNameForUserAgent ?? SafariUserAgentTail()));
            nint prefs = Id(config, "preferences");
            if (Responds(prefs, "setElementFullscreenEnabled:"))
                VBool(prefs, "setElementFullscreenEnabled:", true);
            else if (Responds(prefs, "_setFullScreenEnabled:"))
                VBool(prefs, "_setFullScreenEnabled:", true);
            nint web = IdRectPtr(Id(Cls("WKWebView"), "alloc"), "initWithFrame:configuration:", new CGRect(0, 0, 800, 600), config);
            return web == 0 ? null : new MacWebView(web, nsWindow);
        }
        finally { objc_release(config); }
    }

    private MacWebView(nint web, nint nsWindow)
    {
        _web = web;   // +1 (alloc/init, or retained by the caller for an adopted popup)
        _window = nsWindow;
        V(_web, "setNavigationDelegate:", _delegate);
        V(_web, "setUIDelegate:", _delegate);
        VBool(_web, "setAllowsBackForwardNavigationGestures:", true);
        VBool(_web, "setAllowsMagnification:", true);
        if (WebView.Settings.Inspectable && Responds(_web, "setInspectable:"))
            VBool(_web, "setInspectable:", true);
        VLong(_web, "setAutoresizingMask:", 2 | 16);   // NSViewWidthSizable | NSViewHeightSizable
        _host = IdRect(Id(Cls(HostClass), "alloc"), "initWithFrame:", new CGRect(0, 0, 800, 600));
        VBool(_host, "setWantsLayer:", true);
        VBool(_host, "setHidden:", true);
        V(_host, "addSubview:", _web);
        _byWeb[_web] = this;
        _byHost[_host] = this;
    }

    public void Load(string url)
    {
        nint u = NSUrl(url);
        if (u == 0)
        {
            // characters NSURL refuses (spaces, non-ASCII): percent-encode what a browser would
            nint enc = Id(NSStr(url), "stringByAddingPercentEncodingWithAllowedCharacters:", Id(Cls("NSCharacterSet"), "URLFragmentAllowedCharacterSet"));
            u = enc == 0 ? 0 : Id(Cls("NSURL"), "URLWithString:", enc);
        }
        if (u == 0)
        {
            if (Owner is { } o)
            {
                o.Error = "Not a valid web address.";
                o.ErrorUrl = url;
                WebViewHost.MarkChanged(o);
            }
            return;
        }
        Id(_web, "loadRequest:", Id(Cls("NSURLRequest"), "requestWithURL:", u));
    }
    public void GoBack() => Id(_web, "goBack");
    public void GoForward() => Id(_web, "goForward");
    public void Reload() => Id(_web, "reload");
    public void Stop() => V(_web, "stopLoading");

    public void Poll()
    {
        var o = Owner;
        if (o == null || _web == 0)
            return;
        nint url = Id(_web, "URL");
        if (url != 0 && (url != _lastUrl || !Bool(url, "isEqual:", _lastUrl)))
        {
            if (_lastUrl != 0)
                objc_release(_lastUrl);
            _lastUrl = objc_retain(url);
            o.Url = UrlString(url) ?? o.Url;
        }
        nint title = Id(_web, "title");
        if (title != _lastTitle && (title == 0 || _lastTitle == 0 || !Bool(title, "isEqualToString:", _lastTitle)))
        {
            if (_lastTitle != 0)
                objc_release(_lastTitle);
            _lastTitle = title == 0 ? 0 : objc_retain(title);
            o.Title = Str(title) ?? "";
        }
        o.IsLoading = Bool(_web, "isLoading");
        o.Progress = o.IsLoading ? Math.Clamp(Double(_web, "estimatedProgress"), 0, 1) : 1;
        o.CanGoBack = Bool(_web, "canGoBack");
        o.CanGoForward = Bool(_web, "canGoForward");
        o.HasFocus = HasKeyboard();
    }

    private bool HasKeyboard()
    {
        nint win = Id(_web, "window");
        if (win == 0)
            return false;
        nint fr = Id(win, "firstResponder");
        if (fr == 0)
            return false;
        if (fr == _web)
            return true;
        return Bool(fr, "isKindOfClass:", _nsViewClass) && Bool(fr, "isDescendantOf:", _web);
    }

    public void Place(double x, double y, double w, double h, IReadOnlyList<WebViewRect> visible, IReadOnlyList<WebViewRect> clickable, double windowH)
    {
        if (_web == 0)
            return;
        EnsureAttached();
        double s = Math.Max(1, DoubleOf(_window, "backingScaleFactor"));
        double Snap(double v) => Math.Round(v * s) / s;
        double fx = Snap(x), fw = Snap(x + w) - fx;
        double top = Snap(y), fh = Snap(y + h) - top;
        double fy = _contentFlipped ? top : windowH - top - fh;
        var f = new CGRect(fx, fy, Math.Max(1, fw), Math.Max(1, fh));
        if (f.X != _frame.X || f.Y != _frame.Y || f.W != _frame.W || f.H != _frame.H)
        {
            VRect(_host, "setFrame:", f);
            _frame = f;
        }
        if (_hidden)
        {
            VBool(_host, "setHidden:", false);
            _hidden = false;
        }
        // the clicks (host-local, snapped like the frame; hit tests read them)
        _clickable.Clear();
        foreach (var r in clickable)
        {
            double rx = Snap(x + r.X) - fx, ry = Snap(y + r.Y) - top;
            _clickable.Add(new WebViewRect(rx, ry, Snap(x + r.X + r.W) - fx - rx, Snap(y + r.Y + r.H) - top - ry));
        }
        // the visible region, snapped like the frame
        bool same = visible.Count == _shown.Count;
        Span<WebViewRect> snapped = visible.Count <= 64 ? stackalloc WebViewRect[visible.Count] : new WebViewRect[visible.Count];
        for (int i = 0; i < visible.Count; i++)
        {
            var r = visible[i];
            double rx = Snap(x + r.X) - fx, ry = Snap(y + r.Y) - top;
            snapped[i] = new WebViewRect(rx, ry, Snap(x + r.X + r.W) - fx - rx, Snap(y + r.Y + r.H) - top - ry);
            if (same && snapped[i] != _shown[i])
                same = false;
        }
        if (same && _masked == !(visible.Count == 1 && snapped[0].X <= 0 && snapped[0].Y <= 0 && snapped[0].R >= f.W && snapped[0].B >= f.H))
            return;
        _shown.Clear();
        foreach (var r in snapped)
            _shown.Add(r);
        ApplyMask(f.W, f.H);
    }

    private void ApplyMask(double w, double h)
    {
        nint layer = Id(_host, "layer");
        if (layer == 0)
            return;
        bool full = _shown.Count == 1 && _shown[0].X <= 0 && _shown[0].Y <= 0 && _shown[0].R >= w && _shown[0].B >= h;
        nint ca = Cls("CATransaction");
        V(ca, "begin");
        VBool(ca, "setDisableActions:", true);
        if (full)
        {
            if (_masked)
            {
                V(layer, "setMask:", 0);
                _masked = false;
            }
        }
        else
        {
            if (_mask == 0)
                _mask = New("CAShapeLayer");
            // view (flipped: top-left) → the layer's own space, whichever way AppKit oriented it
            var p0 = PointPoint(_host, "convertPointToLayer:", new CGPoint(0, 0));
            var p1 = PointPoint(_host, "convertPointToLayer:", new CGPoint(0, 1));
            bool down = p1.Y > p0.Y;
            nint path = CGPathCreateMutable();
            foreach (var r in _shown)
            {
                if (r.Empty)
                    continue;
                double ly = down ? r.Y : h - r.Y - r.H;
                CGPathAddRect(path, 0, new CGRect(r.X, ly, r.W, r.H));
            }
            VRect(_mask, "setFrame:", new CGRect(0, 0, w, h));
            V(_mask, "setPath:", path);
            CGPathRelease(path);
            if (!_masked)
            {
                V(layer, "setMask:", _mask);
                _masked = true;
            }
        }
        V(ca, "commit");
    }

    private void EnsureAttached()
    {
        nint content = Id(_window, "contentView");
        if (content == 0)
            return;
        if (content != _content || Id(_host, "superview") != content)
        {
            if (Id(_host, "superview") != 0)
                V(_host, "removeFromSuperview");
            _content = content;
            _contentFlipped = Bool(content, "isFlipped");
            V(content, "addSubview:positioned:relativeTo:", _host, 1 /* NSWindowAbove */, 0);
            _frame = new CGRect(-1, -1, -1, -1);
        }
    }

    public void Hide()
    {
        if (_host == 0 || _hidden)
            return;
        if (HasKeyboard())
            GiveKeyboardToGame();
        VBool(_host, "setHidden:", true);
        _hidden = true;
    }

    public void Focus()
    {
        nint win = Id(_web, "window");
        if (win != 0 && !_hidden)
            Bool(win, "makeFirstResponder:", _web);
    }
    public void Blur()
    {
        if (HasKeyboard())
            GiveKeyboardToGame();
    }

    private void GiveKeyboardToGame()
    {
        nint win = Id(_web, "window");
        if (win == 0)
            return;
        nint content = Id(win, "contentView");
        Bool(win, "makeFirstResponder:", content);
    }

    // ── host view: hit testing only where the page shows ─────────────────────────────

    [UnmanagedCallersOnly] private static byte HostIsFlipped(nint self, nint sel) => 1;

    [UnmanagedCallersOnly]
    private static nint HostHitTest(nint self, nint sel, CGPoint p)
    {
        try
        {
            if (!_byHost.TryGetValue(self, out var v) || v._hidden)
                return 0;
            nint sup = Id(self, "superview");
            var local = PointPointPtr(self, "convertPoint:fromView:", p, sup);
            bool inside = false;
            foreach (var r in v._clickable)
            if (r.Contains(local.X, local.Y))
            {
                inside = true;
                break;
            }
            return inside ? SuperIdPoint(self, _nsViewClass, "hitTest:", p) : 0;
        }
        catch { return 0; }
    }

    // ── snapshots, scripts ───────────────────────────────────────────────────────────

    public bool Snapshot()
    {
        if (_web == 0 || Id(_web, "window") == 0 || _frame.W < 2 || _frame.H < 2)
            return false;
        long id = _nextId++;
        _pending[id] = this;
        nint block = NewBlock((nint)(delegate* unmanaged<nint, nint, nint, void>)&SnapshotDone, "v@?@@", (nint)id);
        V(_web, "takeSnapshotWithConfiguration:completionHandler:", 0, block);
        return true;
    }

    [UnmanagedCallersOnly]
    private static void SnapshotDone(nint block, nint image, nint error)
    {
        try
        {
            long id = BlockContext(block);
            FreeBlockLater(block);
            if (!_pending.Remove(id, out var o) || o is not MacWebView v || v.Owner is not { IsDisposed: false } owner)
                return;
            owner._snapInFlight = false;
            if (image == 0)
                return;
            using var pool = Pool.Push();
            nint cg = Id(image, "CGImageForProposedRect:context:hints:", 0, 0, 0);
            if (cg == 0)
                return;
            var buf = owner._snapBuf;
            if (ImagePixels(cg, ref buf, out int w, out int h))
            {
                owner._snapBuf = buf;
                owner._snapW = w;
                owner._snapH = h;
                owner._snapReady = true;
            }
        }
        catch (Exception e) { WebViewHost.Report("snapshot", e); }
    }

    public void Eval(string script, Action<string?, string?> done)
    {
        long id = _nextId++;
        _pending[id] = done;
        nint block = NewBlock((nint)(delegate* unmanaged<nint, nint, nint, void>)&EvalDone, "v@?@@", (nint)id);
        V(_web, "evaluateJavaScript:completionHandler:", NSStr(script), block);
    }

    [UnmanagedCallersOnly]
    private static void EvalDone(nint block, nint result, nint error)
    {
        try
        {
            long id = BlockContext(block);
            FreeBlockLater(block);
            if (!_pending.Remove(id, out var o) || o is not Action<string?, string?> done)
                return;
            using var pool = Pool.Push();
            string? r = result == 0 ? null : IsKind(result, "NSString") ? Str(result) : Str(Id(result, "description"));
            string? e = error == 0 ? null : Str(Id(error, "localizedDescription"));
            done(r, e);
        }
        catch (Exception e) { WebViewHost.Report("eval", e); }
    }

    // ── delegate: navigation ─────────────────────────────────────────────────────────

    private static MacWebView? Of(nint web) => web != 0 && _byWeb.TryGetValue(web, out var v) ? v : null;

    [UnmanagedCallersOnly]
    private static nint CreateWebView(nint self, nint sel, nint web, nint config, nint action, nint features)
    {
        try
        {
            var opener = Of(web);
            if (opener?.Owner is not { IsDisposed: false } owner)
                return 0;
            using var pool = Pool.Push();
            string url = UrlString(Id(Id(action, "request"), "URL")) ?? "";
            bool background = IsBackgroundClick(action);
            bool popup = features != 0 && (Id(features, "width") != 0 || Id(features, "height") != 0);
            // must be made from the configuration WebKit hands us (it ties the new page to its opener) and returned now
            nint nw = IdRectPtr(Id(Cls("WKWebView"), "alloc"), "initWithFrame:configuration:", new CGRect(0, 0, 800, 600), config);
            if (nw == 0)
                return 0;
            var native = new MacWebView(nw, opener._window);
            var view = new WebView(native);
            view.Url = url;
            WebViewHost.Post(() => owner.RaiseNewWindow(new WebViewNewWindow(url, view, background, popup)));
            return nw;   // (our +1 keeps it alive; WebKit retains what it needs)
        }
        catch (Exception e) { WebViewHost.Report("createWebView", e); return 0; }
    }

    private static bool IsBackgroundClick(nint action)
    {
        ulong mods = Responds(action, "modifierFlags") ? ULong(action, "modifierFlags") : 0;
        long button = Responds(action, "buttonNumber") ? Long(action, "buttonNumber") : 0;
        return (mods & (1UL << 20)) != 0 || button == 2;   // Command-click / middle click
    }

    [UnmanagedCallersOnly]
    private static void DidClose(nint self, nint sel, nint web)
    {
        try
        {
            if (Of(web)?.Owner is { } o)
                WebViewHost.Post(o.RaiseClose);
        }
        catch (Exception e) { WebViewHost.Report("close", e); }
    }

    [UnmanagedCallersOnly]
    private static void DecidePolicy(nint self, nint sel, nint web, nint action, nint handler)
    {
        long policy = 1;   // WKNavigationActionPolicyAllow
        try
        {
            using var pool = Pool.Push();
            nint url = Id(Id(action, "request"), "URL");
            string scheme = (Str(Id(url, "scheme")) ?? "").ToLowerInvariant();
            bool webScheme = scheme is "http" or "https" or "about" or "data" or "blob" or "file" or "javascript" or "";
            if (!webScheme)
                policy = 0;   // mailto:, tel:, app links: nothing outside the game opens
            else if (scheme is "http" or "https" && Long(action, "navigationType") == 0 /* linkActivated */
                     && Id(action, "targetFrame") != 0 && IsBackgroundClick(action) && Of(web)?.Owner is { IsDisposed: false } owner)
            {
                policy = 0;   // a Command / middle click on a link: a background tab, like a browser
                string u = UrlString(url) ?? "";
                WebViewHost.Post(() => { var v = new WebView(u); owner.RaiseNewWindow(new WebViewNewWindow(u, v, true, false)); });
            }
        }
        catch (Exception e) { WebViewHost.Report("policy", e); }
        CallBlockLong(handler, policy);
    }

    [UnmanagedCallersOnly]
    private static void DidStart(nint self, nint sel, nint web, nint nav)
    {
        if (Of(web)?.Owner is { } o && o.Error != null)
        {
            o.Error = null;
            o.ErrorUrl = null;
            WebViewHost.MarkChanged(o);
        }
    }

    [UnmanagedCallersOnly]
    private static void DidFail(nint self, nint sel, nint web, nint nav, nint error)
    {
        try
        {
            if (Of(web)?.Owner is not { } o || error == 0)
                return;
            using var pool = Pool.Push();
            long code = Long(error, "code");
            string domain = Str(Id(error, "domain")) ?? "";
            if (code == -999 && domain == "NSURLErrorDomain")
                return;          // cancelled (a new navigation replaced it)
            if (code == 102 && domain == "WebKitErrorDomain")
                return;          // frame load interrupted (a download / policy)
            if (code == 204 && domain == "WebKitErrorDomain")
                return;          // plug-in handled the load
            nint info = Id(error, "userInfo");
            string? failed = info == 0 ? null : Str(Id(info, "objectForKey:", NSStr("NSErrorFailingURLStringKey")))
                                                ?? UrlString(Id(info, "objectForKey:", NSStr("NSErrorFailingURLKey")));
            o.Error = Str(Id(error, "localizedDescription")) ?? "The page could not be loaded.";
            o.ErrorUrl = failed ?? o.RequestedUrl;
            WebViewHost.MarkChanged(o);
        }
        catch (Exception e) { WebViewHost.Report("didFail", e); }
    }

    [UnmanagedCallersOnly]
    private static void ContentDied(nint self, nint sel, nint web)
    {
        try
        {
            if (Of(web) is { } v)
                Id(v._web, "reload");
        }
        catch (Exception e) { WebViewHost.Report("contentDied", e); }
    }

    [UnmanagedCallersOnly]
    private static void MediaCapture(nint self, nint sel, nint web, nint origin, nint frame, long type, nint handler)
    {
        // camera / microphone: never (a game process has no usage descriptions; asking would kill it)
        CallBlockLong(handler, 2 /* WKPermissionDecisionDeny */);
    }

    // ── delegate: JavaScript dialogs, file pickers ───────────────────────────────────

    private static string OriginOf(nint frame)
    {
        nint so = frame == 0 ? 0 : Id(frame, "securityOrigin");
        return so == 0 ? "" : Str(Id(so, "host")) ?? "";
    }

    private static void Ask(nint web, WebViewDialogKind kind, nint message, nint defaultText, nint frame, nint handler)
    {
        var v = Of(web);
        nint h = _Block_copy(handler);
        if (v?.Owner is not { IsDisposed: false } owner)
        {
            Answer(kind, h, false, null);
            return;
        }
        string msg = Str(message) ?? "", def = Str(defaultText) ?? "", origin = OriginOf(frame);
        v._dialogBlocks.Add(h);
        var d = new WebViewDialog(kind, msg, kind == WebViewDialogKind.Prompt ? def : null, origin, (ok, text) =>
        {
            if (!v._dialogBlocks.Remove(h))
                return;
            Answer(kind, h, ok, text);
        });
        WebViewHost.Post(() => owner.RaiseDialog(d));
    }

    private static void Answer(WebViewDialogKind kind, nint h, bool ok, string? text)
    {
        using var pool = Pool.Push();
        switch (kind)
        {
            case WebViewDialogKind.Alert:
                CallBlock(h);
                break;
            case WebViewDialogKind.Confirm:
                CallBlockBool(h, ok);
                break;
            default:
                CallBlockId(h, ok ? NSStr(text ?? "") : 0);
                break;
        }
        _Block_release(h);
    }

    [UnmanagedCallersOnly]
    private static void Alert(nint self, nint sel, nint web, nint message, nint frame, nint handler)
    {
        try
        {
            Ask(web, WebViewDialogKind.Alert, message, 0, frame, handler);
        }
        catch (Exception e) { WebViewHost.Report("alert", e); }
    }
    [UnmanagedCallersOnly]
    private static void Confirm(nint self, nint sel, nint web, nint message, nint frame, nint handler)
    {
        try
        {
            Ask(web, WebViewDialogKind.Confirm, message, 0, frame, handler);
        }
        catch (Exception e) { WebViewHost.Report("confirm", e); }
    }
    [UnmanagedCallersOnly]
    private static void Prompt(nint self, nint sel, nint web, nint prompt, nint defaultText, nint frame, nint handler)
    {
        try
        {
            Ask(web, WebViewDialogKind.Prompt, prompt, defaultText, frame, handler);
        }
        catch (Exception e) { WebViewHost.Report("prompt", e); }
    }

    private sealed class OpenRequest
    {
        public nint Panel, Completion;
    }

    [UnmanagedCallersOnly]
    private static void OpenPanel(nint self, nint sel, nint web, nint parameters, nint frame, nint handler)
    {
        try
        {
            nint completion = _Block_copy(handler);
            nint win = Id(web, "window");
            if (win == 0)
            {
                CallBlockId(completion, 0);
                _Block_release(completion);
                return;
            }
            nint panel = objc_retain(Id(Cls("NSOpenPanel"), "openPanel"));
            VBool(panel, "setCanChooseFiles:", true);
            VBool(panel, "setAllowsMultipleSelection:", Bool(parameters, "allowsMultipleSelection"));
            if (Responds(parameters, "allowsDirectories"))
                VBool(panel, "setCanChooseDirectories:", Bool(parameters, "allowsDirectories"));
            long id = _nextId++;
            _pending[id] = new OpenRequest { Panel = panel, Completion = completion };
            nint block = NewBlock((nint)(delegate* unmanaged<nint, long, void>)&OpenPanelDone, "v@?q", (nint)id);
            V(panel, "beginSheetModalForWindow:completionHandler:", win, block);
        }
        catch (Exception e) { WebViewHost.Report("openPanel", e); }
    }

    [UnmanagedCallersOnly]
    private static void OpenPanelDone(nint block, long result)
    {
        try
        {
            long id = BlockContext(block);
            FreeBlockLater(block);
            if (!_pending.Remove(id, out var o) || o is not OpenRequest r)
                return;
            using var pool = Pool.Push();
            CallBlockId(r.Completion, result == 1 /* NSModalResponseOK */ ? Id(r.Panel, "URLs") : 0);
            _Block_release(r.Completion);
            objc_release(r.Panel);
        }
        catch (Exception e) { WebViewHost.Report("openPanel", e); }
    }

    // ── the data store (cookies, logins, storage, cache) ─────────────────────────────

    private static nint Store()
    {
        string? dir = WebView.Settings.DataDirectory;
        string key = "bdv.webview.store:" + (dir ?? "");
        // one store per directory per process: a hot-reloaded run (tools/Live) reuses the one the first run made
        if (AppContext.GetData(key) is long kept && kept != 0)
            return (nint)kept;
        nint store = 0;
        if (!string.IsNullOrEmpty(dir))
        {
            try
            {
                Directory.CreateDirectory(dir);
                nint cfgCls = Cls("_WKWebsiteDataStoreConfiguration"), storeCls = Cls("WKWebsiteDataStore");
                if (cfgCls != 0 && Bool(cfgCls, "instancesRespondToSelector:", Sel("initWithDirectory:"))
                    && Bool(storeCls, "instancesRespondToSelector:", Sel("_initWithConfiguration:")))
                {
                    nint cfg = Id(Id(cfgCls, "alloc"), "initWithDirectory:", NSFileUrl(Path.GetFullPath(dir)));
                    if (cfg != 0)
                    {
                        store = Id(Id(storeCls, "alloc"), "_initWithConfiguration:", cfg);
                        objc_release(cfg);
                    }
                }
                if (store == 0 && Responds(storeCls, "dataStoreForIdentifier:"))
                {
                    // macOS 14+: a persistent store by identifier (WebKit's own folder; the same id each session)
                    var g = DirGuid(dir);
                    nint uuid = Id(Id(Cls("NSUUID"), "alloc"), "initWithUUIDString:", NSStr(g.ToString()));
                    store = objc_retain(Id(storeCls, "dataStoreForIdentifier:", uuid));
                    objc_release(uuid);
                }
            }
            catch (Exception e) { WebViewHost.Report("data store", e); }
        }
        if (store == 0)
            store = objc_retain(Id(Cls("WKWebsiteDataStore"), "defaultDataStore"));
        AppContext.SetData(key, (long)store);
        return store;
    }

    private static Guid DirGuid(string dir)
    {
        var h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dir)));
        h[6] = (byte)((h[6] & 0x0F) | 0x40);
        h[8] = (byte)((h[8] & 0x3F) | 0x80);
        return new Guid(h.AsSpan(0, 16));
    }

    internal static void ClearData(Action done)
    {
        EnsureLoaded();
        nint store = Store();
        nint types = Id(Cls("WKWebsiteDataStore"), "allWebsiteDataTypes");
        nint since = Id(Cls("NSDate"), "distantPast");
        long id = _nextId++;
        _pending[id] = done;
        nint block = NewBlock((nint)(delegate* unmanaged<nint, void>)&ClearDone, "v@?", (nint)id);
        V(store, "removeDataOfTypes:modifiedSince:completionHandler:", types, since, block);
    }

    [UnmanagedCallersOnly]
    private static void ClearDone(nint block)
    {
        try
        {
            long id = BlockContext(block);
            FreeBlockLater(block);
            if (_pending.Remove(id, out var o) && o is Action a)
                a();
        }
        catch (Exception e) { WebViewHost.Report("clear", e); }
    }

    /// <summary>"Version/26.1 Safari/605.1.15": the tail Safari adds to WebKit's user agent (read from the installed Safari),
    /// so sites — sign-in pages above all — treat the page as Safari, not as an embedded browser they refuse.</summary>
    private static string SafariUserAgentTail()
    {
        string ver = "18.0";
        try
        {
            nint bundle = Id(Cls("NSBundle"), "bundleWithPath:", NSStr("/Applications/Safari.app"));
            if (bundle == 0)
                bundle = Id(Cls("NSBundle"), "bundleWithPath:", NSStr("/System/Volumes/Preboot/Cryptexes/App/System/Applications/Safari.app"));
            string? v = bundle == 0 ? null : Str(Id(bundle, "objectForInfoDictionaryKey:", NSStr("CFBundleShortVersionString")));
            if (!string.IsNullOrEmpty(v))
                ver = v;
        }
        catch { }
        return $"Version/{ver} Safari/605.1.15";
    }

    // ── keyboard: Edit menu (Cmd+C / V / X / A / Z reach the page), game shortcuts ──

    private static void InstallEditMenu()
    {
        nint app = Id(Cls("NSApplication"), "sharedApplication");
        nint bar = Id(app, "mainMenu");
        if (bar == 0)
            return;
        long n = Long(bar, "numberOfItems");
        for (long i = 0; i < n; i++)
        {
            nint item = IdLong(bar, "itemAtIndex:", i);
            nint sub = Id(item, "submenu");
            if (sub != 0 && Long2(sub, "indexOfItemWithTarget:andAction:", 0, Sel("copy:")) >= 0)
                return;   // an Edit menu is there already
        }
        nint menu = Id(Id(Cls("NSMenu"), "alloc"), "initWithTitle:", NSStr("Edit"));
        void Add(string title, string action, string key, ulong mods)
        {
            nint it = Id(Id(Cls("NSMenuItem"), "alloc"), "initWithTitle:action:keyEquivalent:", NSStr(title), Sel(action), NSStr(key));
            if (mods != 0)
                VLong(it, "setKeyEquivalentModifierMask:", (long)mods);
            V(menu, "addItem:", it);
            objc_release(it);
        }
        const ulong Cmd = 1UL << 20, Shift = 1UL << 17;
        Add("Undo", "undo:", "z", Cmd);
        Add("Redo", "redo:", "z", Cmd | Shift);
        V(menu, "addItem:", Id(Cls("NSMenuItem"), "separatorItem"));
        Add("Cut", "cut:", "x", Cmd);
        Add("Copy", "copy:", "c", Cmd);
        Add("Paste", "paste:", "v", Cmd);
        Add("Select All", "selectAll:", "a", Cmd);
        nint top = Id(Id(Cls("NSMenuItem"), "alloc"), "initWithTitle:action:keyEquivalent:", NSStr("Edit"), 0, NSStr(""));
        V(top, "setSubmenu:", menu);
        long at = Math.Min(1, Long(bar, "numberOfItems"));
        IdPtrLong(bar, "insertItem:atIndex:", top, at);
        objc_release(top);
        objc_release(menu);
    }

    private static void InstallKeyMonitor()
    {
        if (_keyMonitor != 0)
            return;
        _keyMonitorBlock = NewBlock((nint)(delegate* unmanaged<nint, nint, nint>)&KeyMonitor, "@@?@", 0);
        // NSEventMaskKeyDown | NSEventMaskKeyUp
        nint mon = IdLong2Ptr(Cls("NSEvent"), "addLocalMonitorForEventsMatchingMask:handler:", (1L << 10) | (1L << 11), _keyMonitorBlock);
        _keyMonitor = mon == 0 ? 0 : objc_retain(mon);
    }

    [UnmanagedCallersOnly]
    private static nint KeyMonitor(nint block, nint ev)
    {
        try
        {
            if (ev == 0 || WebView.Settings.GameKeys is not { } game)
                return ev;
            nint win = Id(ev, "window");
            if (win == 0)
                return ev;
            nint fr = Id(win, "firstResponder");
            MacWebView? owner = null;
            foreach (var v in _byWeb.Values)
                if (fr == v._web || (fr != 0 && Bool(fr, "isKindOfClass:", _nsViewClass) && Bool(fr, "isDescendantOf:", v._web)))
                {
                    owner = v;
                    break;
                }
            if (owner == null)
                return ev;
            using var pool = Pool.Push();
            var key = KeyOf(ev);
            if (key.Key.Length == 0 || !game(key))
                return ev;
            // the game's shortcut: hand the keyboard back and let this key go to the game's view
            Bool(win, "makeFirstResponder:", Id(win, "contentView"));
            if (owner.Owner is { } o)
            {
                o.HasFocus = false;
                WebViewHost.MarkChanged(o);
            }
            return ev;
        }
        catch { return ev; }
    }

    private static WebViewKey KeyOf(nint ev)
    {
        ulong mods = ULong(ev, "modifierFlags");
        int code = UShort(ev, "keyCode");
        bool shift = (mods & (1UL << 17)) != 0, ctrl = (mods & (1UL << 18)) != 0, alt = (mods & (1UL << 19)) != 0, cmd = (mods & (1UL << 20)) != 0;
        string domCode = code < KeyCodes.Length ? KeyCodes[code] : "";
        string key = SpecialKey(domCode);
        if (key.Length == 0)
        {
            if (domCode.StartsWith("Key"))
                key = shift ? domCode[3..] : domCode[3..].ToLowerInvariant();
            else if (domCode.StartsWith("Digit"))
                key = domCode[5..];
            else
                key = Str(Id(ev, "charactersIgnoringModifiers")) ?? "";
        }
        return new WebViewKey(key, domCode, ctrl, alt, shift, cmd);
    }

    private static string SpecialKey(string code) => code switch
    {
        "Tab" or "Enter" or "Escape" or "Backspace" or "Delete" or "Home" or "End" or "PageUp" or "PageDown"
            or "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" => code,
        "Space" => " ",
        _ when code.Length >= 2 && code[0] == 'F' && char.IsDigit(code[1]) => code,
        _ => "",
    };

    // macOS virtual key code → DOM KeyboardEvent.code
    private static readonly string[] KeyCodes = BuildKeyCodes();
    private static string[] BuildKeyCodes()
    {
        var k = new string[128];
        Array.Fill(k, "");
        string letters = "ASDFHGZXCV";
        for (int i = 0; i < letters.Length; i++)
            k[i] = "Key" + letters[i];
        k[11] = "KeyB";
        k[12] = "KeyQ";
        k[13] = "KeyW";
        k[14] = "KeyE";
        k[15] = "KeyR";
        k[16] = "KeyY";
        k[17] = "KeyT";
        k[18] = "Digit1";
        k[19] = "Digit2";
        k[20] = "Digit3";
        k[21] = "Digit4";
        k[22] = "Digit6";
        k[23] = "Digit5";
        k[24] = "Equal";
        k[25] = "Digit9";
        k[26] = "Digit7";
        k[27] = "Minus";
        k[28] = "Digit8";
        k[29] = "Digit0";
        k[30] = "BracketRight";
        k[31] = "KeyO";
        k[32] = "KeyU";
        k[33] = "BracketLeft";
        k[34] = "KeyI";
        k[35] = "KeyP";
        k[36] = "Enter";
        k[37] = "KeyL";
        k[38] = "KeyJ";
        k[39] = "Quote";
        k[40] = "KeyK";
        k[41] = "Semicolon";
        k[42] = "Backslash";
        k[43] = "Comma";
        k[44] = "Slash";
        k[45] = "KeyN";
        k[46] = "KeyM";
        k[47] = "Period";
        k[48] = "Tab";
        k[49] = "Space";
        k[50] = "Backquote";
        k[51] = "Backspace";
        k[53] = "Escape";
        k[96] = "F5";
        k[97] = "F6";
        k[98] = "F7";
        k[99] = "F3";
        k[100] = "F8";
        k[101] = "F9";
        k[103] = "F11";
        k[109] = "F10";
        k[111] = "F12";
        k[115] = "Home";
        k[116] = "PageUp";
        k[117] = "Delete";
        k[118] = "F4";
        k[119] = "End";
        k[120] = "F2";
        k[121] = "PageDown";
        k[122] = "F1";
        k[123] = "ArrowLeft";
        k[124] = "ArrowRight";
        k[125] = "ArrowDown";
        k[126] = "ArrowUp";
        return k;
    }

    // ── capture (tests: the window as the player sees it, web views included) ─────────

    /// <summary>The window <paramref name="nsWindow"/> as composited on screen (RGBA, top row first), or null. A process may
    /// capture its own windows without the screen-recording permission.</summary>
    internal static byte[]? CaptureWindow(nint nsWindow, out int w, out int h)
    {
        w = h = 0;
        using var pool = Pool.Push();
        long num = Long(nsWindow, "windowNumber");
        if (num <= 0)
            return null;
        // kCGWindowListOptionIncludingWindow, kCGWindowImageBoundsIgnoreFraming | kCGWindowImageBestResolution
        nint img = CGWindowListCreateImage(new CGRect(double.PositiveInfinity, double.PositiveInfinity, 0, 0), 1u << 3, (uint)num, 1u | (1u << 3));
        if (img == 0)
            return null;
        byte[]? buf = null;
        bool ok = ImagePixels(img, ref buf, out w, out h);
        CGImageRelease(img);
        return ok ? buf : null;
    }

    // ── teardown ─────────────────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_web == 0)
            return;
        // a dialog the page still waits on must be answered before the page goes (WebKit throws otherwise)
        foreach (var h in _dialogBlocks.ToArray())
        {
            _dialogBlocks.Remove(h);
            try
            {
                CallBlock(h);
            }
            catch { }
            _Block_release(h);
        }
        if (HasKeyboard())
            GiveKeyboardToGame();
        V(_web, "setNavigationDelegate:", 0);
        V(_web, "setUIDelegate:", 0);
        V(_web, "stopLoading");
        if (Responds(_web, "_close"))
            V(_web, "_close");   // closes the page now (its sound stops)
        V(_host, "removeFromSuperview");
        _byWeb.Remove(_web);
        _byHost.Remove(_host);
        if (_mask != 0)
        {
            objc_release(_mask);
            _mask = 0;
        }
        if (_lastTitle != 0)
        {
            objc_release(_lastTitle);
            _lastTitle = 0;
        }
        if (_lastUrl != 0)
        {
            objc_release(_lastUrl);
            _lastUrl = 0;
        }
        objc_release(_web);
        _web = 0;
        objc_release(_host);
        _host = 0;
        Owner = null;
    }

    internal static void Shutdown()
    {
        if (!_loaded)
            return;
        using var pool = Pool.Push();
        foreach (var v in _byWeb.Values.ToList())
        {
            try
            {
                v.Dispose();
            }
            catch { }
        }
        if (_keyMonitor != 0)
        {
            V(Cls("NSEvent"), "removeMonitor:", _keyMonitor);
            objc_release(_keyMonitor);
            _keyMonitor = 0;
        }
        if (_keyMonitorBlock != 0)
        {
            FreeBlockLater(_keyMonitorBlock);
            _keyMonitorBlock = 0;
        }
        if (_delegate != 0)
        {
            objc_release(_delegate);
            _delegate = 0;
        }
        _pending.Clear();
        _loaded = false;
    }
}

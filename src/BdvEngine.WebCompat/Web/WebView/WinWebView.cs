using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Silk.NET.Windowing;

namespace BdvEngine.Web;

/// <summary>
/// [web-view] Windows: WebView2 (the Edge runtime, NuGet Microsoft.Web.WebView2 — Core API, no WinForms / WPF). Each view
/// gets its own child window of the game window ("Static" class) holding the WebView2 controller; covered parts are cut out
/// with SetWindowRgn, so they show (and click) the game beneath. Everything is created asynchronously: the tasks complete
/// through the window messages GLFW pumps, and are polled from the engine's tick (no continuations: WebView2 must only be
/// touched from the thread that made it — the game's main thread, which has to be STA: mark Main with [STAThread]).
/// </summary>
internal sealed class WinWebView : IWebViewNative
{
    private static Task<CoreWebView2Environment>? _envTask;
    private static CoreWebView2Environment? _env;
    private static readonly List<WinWebView> _all = new();

    private readonly nint _parent;   // the game window
    private nint _child;             // our child window (the controller's parent)
    private Task<CoreWebView2Controller>? _ctrlTask;
    private CoreWebView2Controller? _ctrl;
    private CoreWebView2? Core => _ctrl?.CoreWebView2;
    private string? _pendingUrl;
    private bool _loading, _hidden = true, _focused;
    private double _progress = 1;
    private (int X, int Y, int W, int H) _bounds = (-1, -1, -1, -1);
    private readonly List<WebViewRect> _region = new();
    private bool _regionFull = true;
    private Task? _snapTask;
    private MemoryStream? _snapStream;
    private readonly List<(Task<string> Task, Action<string?, string?> Done)> _evals = new();
    // a popup WebView2 asked for: made once our controller exists, then handed to the page (deferral completed)
    private CoreWebView2NewWindowRequestedEventArgs? _adoptArgs;
    private CoreWebView2Deferral? _adoptDeferral;

    public WebView? Owner
    {
        get; set;
    }

    internal static string? Available()
    {
        if (!OperatingSystem.IsWindows())
            return "not Windows";
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            return "WebView2 needs the main thread to be STA (mark the game's Main with [STAThread])";
        try
        {
            var v = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (string.IsNullOrEmpty(v))
                return "the WebView2 runtime is not installed (https://go.microsoft.com/fwlink/p/?LinkId=2124703)";
        }
        catch (WebView2RuntimeNotFoundException) { return "the WebView2 runtime is not installed (https://go.microsoft.com/fwlink/p/?LinkId=2124703)"; }
        catch (DllNotFoundException) { return "WebView2Loader.dll is missing next to the game"; }
        catch (Exception e) { return "WebView2 unavailable: " + e.Message; }
        return null;
    }

    private static void EnsureEnvironment()
    {
        if (_envTask != null)
            return;
        var dir = WebView.Settings.DataDirectory;
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var opts = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required" };
        _envTask = CoreWebView2Environment.CreateAsync(null, string.IsNullOrEmpty(dir) ? null : Path.GetFullPath(dir), opts);
    }

    internal static WinWebView? Create(IWindow win)
    {
        var w32 = win.Native?.Win32;
        if (w32 == null || w32.Value.Hwnd == 0)
            return null;
        EnsureEnvironment();
        var v = new WinWebView(w32.Value.Hwnd);
        _all.Add(v);
        return v;
    }

    private WinWebView(nint parent)
    {
        _parent = parent;
        _child = CreateWindowExW(0, "Static", "", WS_CHILD | WS_CLIPSIBLINGS | WS_CLIPCHILDREN, 0, 0, 800, 600, parent, 0, 0, 0);
    }

    /// <summary>Advance the async creation (environment → controller → wiring).</summary>
    private void Pump()
    {
        if (_ctrl != null || _child == 0)
            return;
        if (_env == null)
        {
            if (_envTask is not { IsCompleted: true } t)
                return;
            if (t.IsFaulted)
            {
                Fail("WebView2 could not start: " + t.Exception?.GetBaseException().Message);
                _child = 0;
                return;
            }
            _env = t.Result;
        }
        _ctrlTask ??= _env.CreateCoreWebView2ControllerAsync(_child);
        if (!_ctrlTask.IsCompleted)
            return;
        if (_ctrlTask.IsFaulted)
        {
            Fail("WebView2 could not start: " + _ctrlTask.Exception?.GetBaseException().Message);
            return;
        }
        _ctrl = _ctrlTask.Result;
        Wire();
        if (_adoptArgs != null)
        {
            _adoptArgs.NewWindow = _ctrl.CoreWebView2;   // the page gets its window (window.opener works)
            _adoptDeferral?.Complete();
            _adoptArgs = null;
            _adoptDeferral = null;
        }
        if (_pendingUrl is { } u)
        {
            _pendingUrl = null;
            Load(u);
        }
    }

    private void Fail(string why)
    {
        if (Owner is { } o)
        {
            o.Error = why;
            o.ErrorUrl = o.RequestedUrl;
            WebViewHost.MarkChanged(o);
        }
    }

    private void Wire()
    {
        var c = _ctrl!;
        var core = c.CoreWebView2;
        c.IsVisible = !_hidden;
        c.Bounds = new System.Drawing.Rectangle(0, 0, Math.Max(1, _bounds.W), Math.Max(1, _bounds.H));
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.AreDevToolsEnabled = WebView.Settings.Inspectable;
        core.Settings.IsStatusBarEnabled = true;
        if (WebView.Settings.ApplicationNameForUserAgent is { } ua)
            core.Settings.UserAgent += " " + ua;
        c.GotFocus += (_, _) => _focused = true;
        c.LostFocus += (_, _) => _focused = false;
        c.AcceleratorKeyPressed += OnAcceleratorKey;
        core.NavigationStarting += (_, e) =>
        {
            var scheme = Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) ? u.Scheme.ToLowerInvariant() : "";
            if (scheme is not ("http" or "https" or "about" or "data" or "blob" or "file" or ""))
            {
                e.Cancel = true;
                return;
            }
            _loading = true;
            _progress = 0.1;
            if (Owner is { } o && o.Error != null)
            {
                o.Error = null;
                o.ErrorUrl = null;
            }
        };
        core.ContentLoading += (_, _) => _progress = Math.Max(_progress, 0.6);
        core.NavigationCompleted += (_, e) =>
        {
            _loading = false;
            _progress = 1;
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled && Owner is { } o)
            {
                o.Error = ErrorText(e.WebErrorStatus);
                o.ErrorUrl = core.Source;
                WebViewHost.MarkChanged(o);
            }
        };
        core.NewWindowRequested += OnNewWindow;
        core.WindowCloseRequested += (_, _) => { if (Owner is { } o) WebViewHost.Post(o.RaiseClose); };
        core.ScriptDialogOpening += OnDialog;
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                try
                {
                    core.Reload();
                }
                catch { }
        };
        core.PermissionRequested += (_, e) =>
        {
            if (e.PermissionKind is CoreWebView2PermissionKind.Camera or CoreWebView2PermissionKind.Microphone)
                e.State = CoreWebView2PermissionState.Deny;
        };
    }

    private static string ErrorText(CoreWebView2WebErrorStatus s) => s switch
    {
        CoreWebView2WebErrorStatus.HostNameNotResolved => "A server with the specified hostname could not be found.",
        CoreWebView2WebErrorStatus.Disconnected => "The Internet connection appears to be offline.",
        CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.ConnectionReset => "The network connection was lost.",
        CoreWebView2WebErrorStatus.Timeout => "The request timed out.",
        CoreWebView2WebErrorStatus.CannotConnect or CoreWebView2WebErrorStatus.ServerUnreachable => "Could not connect to the server.",
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or CoreWebView2WebErrorStatus.CertificateExpired
            or CoreWebView2WebErrorStatus.CertificateIsInvalid or CoreWebView2WebErrorStatus.CertificateRevoked
            or CoreWebView2WebErrorStatus.ClientCertificateContainsErrors => "The certificate for this server is invalid.",
        _ => "The page could not be loaded (" + s + ").",
    };

    private void OnNewWindow(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (Owner is not { IsDisposed: false } owner || _env == null)
            return;
        var w = Engine.VisibleWindow;
        if (w == null)
            return;
        var native = Create(w);
        if (native == null)
            return;
        native._adoptArgs = e;
        native._adoptDeferral = e.GetDeferral();
        e.Handled = true;
        var view = new WebView(native) { Url = e.Uri ?? "" };
        bool background = (GetKeyState(VK_CONTROL) & 0x8000) != 0 && !e.WindowFeatures.HasSize;
        bool popup = e.WindowFeatures.HasSize;
        string url = e.Uri ?? "";
        WebViewHost.Post(() => owner.RaiseNewWindow(new WebViewNewWindow(url, view, background, popup)));
    }

    private void OnDialog(object? sender, CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        if (Owner is not { IsDisposed: false } owner)
            return;
        if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload)
        {
            e.Accept();
            return;
        }
        var deferral = e.GetDeferral();
        var kind = e.Kind switch
        {
            CoreWebView2ScriptDialogKind.Confirm => WebViewDialogKind.Confirm,
            CoreWebView2ScriptDialogKind.Prompt => WebViewDialogKind.Prompt,
            _ => WebViewDialogKind.Alert
        };
        string origin = Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) ? u.Host : "";
        var d = new WebViewDialog(kind, e.Message, kind == WebViewDialogKind.Prompt ? e.DefaultText : null, origin, (ok, text) =>
        {
            try
            {
                if (ok)
                {
                    if (kind == WebViewDialogKind.Prompt)
                        e.ResultText = text ?? "";
                    e.Accept();
                }
                deferral.Complete();
            }
            catch { }
        });
        WebViewHost.Post(() => owner.RaiseDialog(d));
    }

    private void OnAcceleratorKey(object? sender, CoreWebView2AcceleratorKeyPressedEventArgs e)
    {
        if (WebView.Settings.GameKeys is not { } game)
            return;
        if (e.KeyEventKind is not (CoreWebView2KeyEventKind.KeyDown or CoreWebView2KeyEventKind.SystemKeyDown))
            return;
        var key = KeyOf(e.VirtualKey);
        if (key.Key.Length == 0 || !game(key))
            return;
        // the game's shortcut: the keyboard goes back to the game window, and so does this key
        e.Handled = true;
        SetFocus(_parent);
        _focused = false;
        uint msg = e.KeyEventKind == CoreWebView2KeyEventKind.SystemKeyDown ? WM_SYSKEYDOWN : WM_KEYDOWN;
        PostMessageW(_parent, msg, (nint)e.VirtualKey, e.KeyEventLParam);
    }

    private static WebViewKey KeyOf(uint vk)
    {
        bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0, alt = (GetKeyState(VK_MENU) & 0x8000) != 0, shift = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
        bool meta = (GetKeyState(0x5B) & 0x8000) != 0 || (GetKeyState(0x5C) & 0x8000) != 0;
        (string key, string code) = vk switch
        {
            >= 0x41 and <= 0x5A => (shift ? ((char)vk).ToString() : char.ToLowerInvariant((char)vk).ToString(), "Key" + (char)vk),
            >= 0x30 and <= 0x39 => (((char)vk).ToString(), "Digit" + (char)vk),
            >= 0x70 and <= 0x7B => ("F" + (vk - 0x6F), "F" + (vk - 0x6F)),
            0x09 => ("Tab", "Tab"),
            0x0D => ("Enter", "Enter"),
            0x1B => ("Escape", "Escape"),
            0x08 => ("Backspace", "Backspace"),
            0x2E => ("Delete", "Delete"),
            0x24 => ("Home", "Home"),
            0x23 => ("End", "End"),
            0x21 => ("PageUp", "PageUp"),
            0x22 => ("PageDown", "PageDown"),
            0x25 => ("ArrowLeft", "ArrowLeft"),
            0x27 => ("ArrowRight", "ArrowRight"),
            0x26 => ("ArrowUp", "ArrowUp"),
            0x28 => ("ArrowDown", "ArrowDown"),
            0x20 => (" ", "Space"),
            _ => ("", ""),
        };
        return new WebViewKey(key, code, ctrl, alt, shift, meta);
    }

    // ── IWebViewNative ───────────────────────────────────────────────────────────────

    public void Load(string url)
    {
        if (Core == null)
        {
            _pendingUrl = url;
            return;
        }
        try
        {
            Core.Navigate(url);
            _loading = true;
            _progress = 0.1;
        }
        catch (ArgumentException) { Fail("Not a valid web address."); }
    }
    public void GoBack()
    {
        if (Core?.CanGoBack == true)
            Core.GoBack();
    }
    public void GoForward()
    {
        if (Core?.CanGoForward == true)
            Core.GoForward();
    }
    public void Reload() => Core?.Reload();
    public void Stop()
    {
        Core?.Stop();
        _loading = false;
        _progress = 1;
    }

    public void Poll()
    {
        Pump();
        var o = Owner;
        var core = Core;
        if (o == null || core == null)
        {
            PumpEvals();
            return;
        }
        o.Url = core.Source ?? o.Url;
        o.Title = core.DocumentTitle ?? "";
        o.IsLoading = _loading;
        o.Progress = _loading ? _progress : 1;
        o.CanGoBack = core.CanGoBack;
        o.CanGoForward = core.CanGoForward;
        o.HasFocus = _focused;
        PumpSnapshot();
        PumpEvals();
    }

    public void Place(double x, double y, double w, double h, IReadOnlyList<WebViewRect> shown, IReadOnlyList<WebViewRect> clickable, double windowH)
    {
        // a child window's region both shows it and takes its mouse: the clickable part (boxes above that take clicks but
        // draw nothing show the page's snapshot there instead of the live page)
        var visible = clickable;
        if (_child == 0)
            return;
        // window units → client pixels (GLFW sizes are pixels on Windows; the factor covers a scaled framebuffer)
        var win = Engine.VisibleWindow;
        double k = win != null && win.Size.X > 0 ? win.FramebufferSize.X / (double)win.Size.X : 1;
        int px = (int)Math.Round(x * k), py = (int)Math.Round(y * k), pw = Math.Max(1, (int)Math.Round(w * k)), ph = Math.Max(1, (int)Math.Round(h * k));
        if ((px, py, pw, ph) != _bounds)
        {
            SetWindowPos(_child, HWND_TOP, px, py, pw, ph, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            if (_ctrl != null && (pw, ph) != (_bounds.W, _bounds.H))
                _ctrl.Bounds = new System.Drawing.Rectangle(0, 0, pw, ph);
            _bounds = (px, py, pw, ph);
        }
        if (_hidden)
        {
            ShowWindow(_child, SW_SHOWNOACTIVATE);
            if (_ctrl != null)
                _ctrl.IsVisible = true;
            _hidden = false;
        }
        bool full = visible.Count == 1 && visible[0].X <= 0 && visible[0].Y <= 0 && visible[0].R >= w - 0.5 && visible[0].B >= h - 0.5;
        bool same = full == _regionFull && visible.Count == _region.Count;
        for (int i = 0; same && i < visible.Count; i++)
        if (visible[i] != _region[i])
            same = false;
        if (same)
            return;
        _region.Clear();
        _region.AddRange(visible);
        _regionFull = full;
        if (full)
        {
            SetWindowRgn(_child, 0, true);
            return;
        }
        nint rgn = CreateRectRgn(0, 0, 0, 0);
        foreach (var r in visible)
        {
            nint part = CreateRectRgn((int)Math.Round(r.X * k), (int)Math.Round(r.Y * k), (int)Math.Round(r.R * k), (int)Math.Round(r.B * k));
            CombineRgn(rgn, rgn, part, RGN_OR);
            DeleteObject(part);
        }
        SetWindowRgn(_child, rgn, true);   // (the window owns the region now)
    }

    public void Hide()
    {
        if (_hidden || _child == 0)
            return;
        if (_focused)
        {
            SetFocus(_parent);
            _focused = false;
        }
        ShowWindow(_child, SW_HIDE);
        // (the controller stays "visible": a hidden page in a background tab keeps playing, like a browser's)
        _hidden = true;
    }

    public void Focus()
    {
        if (_ctrl != null && !_hidden)
        {
            _ctrl.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
            _focused = true;
        }
    }
    public void Blur()
    {
        if (_focused)
        {
            SetFocus(_parent);
            _focused = false;
        }
    }

    public bool Snapshot()
    {
        if (Core == null || _snapTask != null || _hidden)
            return false;
        _snapStream = new MemoryStream();
        try
        {
            _snapTask = Core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, _snapStream);
        }
        catch { _snapStream = null; return false; }
        return true;
    }

    private void PumpSnapshot()
    {
        if (_snapTask is not { IsCompleted: true } t)
            return;
        _snapTask = null;
        var s = _snapStream;
        _snapStream = null;
        if (Owner is not { } o)
            return;
        o._snapInFlight = false;
        if (t.IsFaulted || s == null || s.Length == 0)
            return;
        try
        {
            var img = StbImageSharp.ImageResult.FromMemory(s.ToArray(), StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            int n = img.Width * img.Height * 4;
            if (o._snapBuf == null || o._snapBuf.Length < n)
                o._snapBuf = new byte[n];
            img.Data.AsSpan(0, n).CopyTo(o._snapBuf);
            o._snapW = img.Width;
            o._snapH = img.Height;
            o._snapReady = true;
        }
        catch (Exception e) { WebViewHost.Report("snapshot", e); }
    }

    public void Eval(string script, Action<string?, string?> done)
    {
        if (Core == null)
        {
            done(null, "the page is not ready");
            return;
        }
        _evals.Add((Core.ExecuteScriptAsync(script), done));
    }

    private void PumpEvals()
    {
        for (int i = _evals.Count - 1; i >= 0; i--)
        {
            var (t, done) = _evals[i];
            if (!t.IsCompleted)
                continue;
            _evals.RemoveAt(i);
            if (t.IsFaulted)
                done(null, t.Exception?.GetBaseException().Message);
            else
                done(t.Result, null);
        }
    }

    public void Dispose()
    {
        _all.Remove(this);
        if (_adoptDeferral != null)
        {
            try
            {
                _adoptDeferral.Complete();
            }
            catch { }
            _adoptDeferral = null;
            _adoptArgs = null;
        }
        try
        {
            _ctrl?.Close();
        }
        catch { }
        _ctrl = null;
        if (_child != 0)
        {
            if (_focused)
                SetFocus(_parent);
            DestroyWindow(_child);
            _child = 0;
        }
        Owner = null;
    }

    internal static void ClearData(Action done)
    {
        var live = _all.FirstOrDefault(v => v.Core != null);
        if (live?.Core is { } core)
        {
            var t = core.Profile.ClearBrowsingDataAsync();
            void Wait()
            {
                if (t.IsCompleted)
                    done();
                else
                    WebViewHost.Post(Wait);
            }
            WebViewHost.Post(Wait);
            return;
        }
        // no browser process running: the data folder can simply go
        try
        {
            if (WebView.Settings.DataDirectory is { } d && Directory.Exists(d))
                Directory.Delete(d, true);
        }
        catch { }
        done();
    }

    internal static void Shutdown()
    {
        foreach (var v in _all.ToList())
            v.Dispose();
        _all.Clear();
        _env = null;
        _envTask = null;
    }

    // ── Win32 ────────────────────────────────────────────────────────────────────────
    private const uint WS_CHILD = 0x40000000, WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000;
    private const uint SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;
    private const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4, RGN_OR = 2;
    private const uint WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;
    private static readonly nint HWND_TOP = 0;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint rgn, bool redraw);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")] private static extern short GetKeyState(int vk);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint dst, nint a, nint b, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
}

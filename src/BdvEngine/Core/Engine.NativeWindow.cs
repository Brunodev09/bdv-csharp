using Silk.NET.Windowing;

namespace BdvEngine;

// [web-view] The native window the player sees, and where the DOM's viewport sits in it — what native child views (the
// web view, docs/native/webview.md) are placed in. A normal run: the game's own window, the viewport filling it. Under the
// live host (tools/Live): the host's presenter window, which shows the run's frame scaled to fit and centred.
public sealed partial class Engine
{
    private IWindow? _presenterWindow;   // hosted: the live host's visible window (null when headless)

    /// <summary>[web-view] The visible native window (null: hidden / headless / benchmark runs, or before the window exists).</summary>
    internal static IWindow? VisibleWindow
    {
        get
        {
            var e = Current;
            if (e == null)
                return null;
            if (e._hosted)
                return e._presenterWindow;
            if (Hidden || Benchmarking || e._window == null)
                return null;
            try
            {
                return e._window.IsVisible ? e._window : null;
            }
            catch { return null; }
        }
    }

    /// <summary>[web-view] DOM viewport (CSS px, <paramref name="vw"/>×<paramref name="vh"/>) → points of
    /// <see cref="VisibleWindow"/>: window = viewport · k + (dx, dy). Identity when the viewport fills the window (a normal
    /// run); the letterbox of a live host's presenter or an offscreen-sized target otherwise.</summary>
    internal static (float K, float Dx, float Dy) ViewportToWindow(IWindow win, float vw, float vh)
    {
        var ws = win.Size;
        if (ws.X <= 0 || ws.Y <= 0 || vw <= 0 || vh <= 0 || (Math.Abs(ws.X - vw) < 0.5f && Math.Abs(ws.Y - vh) < 0.5f))
            return (1, 0, 0);
        float k = MathF.Min(ws.X / vw, ws.Y / vh);
        return (k, (ws.X - vw * k) / 2, (ws.Y - vh * k) / 2);
    }
}

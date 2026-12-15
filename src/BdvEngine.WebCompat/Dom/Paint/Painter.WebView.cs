using BdvEngine.Dom.Layout;
using BdvEngine.Web;

namespace BdvEngine.Dom.Paint;

// [web-view] <webview>: what the element paints (the page's last snapshot — seen wherever the live native view is not), and
// the placement pass after each paint: every shown web view is put on its element's content box, minus the parts that
// later-painted, hittable boxes cover (other windows, menus: they keep their pixels and their clicks), or kept off screen
// as a picture when the box is faded, scaled, rotated or filtered. docs/native/webview.md.
internal static partial class Painter
{
    private static void PaintWebView(LayoutBox b, HTMLWebViewElement wv, (float x, float y, float w, float h) content)
    {
        if (b.SNode != 0)
            MarkBad(b.SNode, "a web view (placed in device space)");   // [scroll]
        var tex = wv.view?.Snapshot;
        if (tex == null || tex.IsDisposed)
        {
            ref var o = ref Inst(b, DomGpu.KFill, DomGpu.FSolid, content.x, content.y, content.w, content.h);
            o.C0 = 0xFFFFFFFFu;   // a page before its first picture: white, as a browser shows a new tab loading
            return;
        }
        ref var si = ref Inst(b, DomGpu.KFill, DomGpu.FImage, content.x, content.y, content.w, content.h, tex: tex);
        si.P0 = content.x;
        si.P1 = content.y;
        si.P2 = content.w;
        si.P3 = content.h;
        si.Q0 = 0;
        si.Q1 = 0;
        si.Q2 = 1;
        si.Q3 = 1;
    }

    private static readonly List<WebViewRect> _wvHoles = new(), _wvPaintHoles = new(), _wvVisible = new(), _wvClickable = new();
    private static readonly HashSet<Element> _wvAncestors = new();

    /// <summary>After the frame's paint: place every web view shown by a connected <c>&lt;webview&gt;</c>.</summary>
    internal static void PlaceWebViews()
    {
        if (WebViewHost.Debug && DOM.Frame % 60 == 0)
            Console.WriteLine($"[webview] placement pass: views {WebViewHost.Views.Count} elements {HTMLWebViewElement.Connected.Count}");
        if (!WebViewHost.Any)
            return;
        WebViewHost.BeginPlacement();
        try
        {
            foreach (var el in HTMLWebViewElement.Connected)
                if (el.view is { IsNative: true, IsDisposed: false } v)
                    PlaceOne(el, v);
        }
        catch (Exception e) { WebViewHost.Report("placement", e); }
        WebViewHost.EndPlacement();
    }

    private static void PlaceOne(HTMLWebViewElement el, WebView v)
    {
        var b = el._box;
        if (b == null || !b.Rendered || b.Style.Visibility != Css.Visibility.Visible)
            return;
        var dl = _cur;
        var hits = dl.Hits;
        int n = dl.HitCount, own = -1;
        for (int i = 0; i < n; i++)
        if (ReferenceEquals(hits[i].El, el))
        {
            own = i;
            break;
        }
        bool pointer = b.Style.PointerEvents != Css.PointerEvents.None;
        if (WebViewHost.Debug && DOM.Frame % 60 == 0)
            Console.WriteLine($"[webview] place: hits {n} own {own} box {b.X},{b.Y} {b.W}x{b.H} PL {b.PL.A},{b.PL.D},{b.PL.E},{b.PL.F} clip {b.CX0},{b.CY0},{b.CX1},{b.CY1}");
        if (own < 0 && pointer)
            return;   // not painted this frame (scrolled / clipped out of sight): off screen

        // the content box, device px. The live view needs an axis-aligned layer: a translation, or a uniform scale (a game's
        // whole UI scaled to fit the window) — the page then lays out at the box's on-screen size
        var c = Snap(b, b.BorderL + b.PadL, b.BorderT + b.PadT, b.ContentW, b.ContentH);
        if (c.w <= 0 || c.h <= 0)
            return;
        var m = b.PL;
        bool axis = m.B == 0 && m.C == 0 && m.A > 0 && m.D > 0 && MathF.Abs(m.A - m.D) < 1e-3f;
        bool live = pointer && !el.snapshot && axis;
        var (ax, ay) = m.Map(c.x, c.y);
        var (bx, by) = m.Map(c.x + c.w, c.y + c.h);
        var rect = new WebViewRect(MathF.Min(ax, bx), MathF.Min(ay, by), MathF.Abs(bx - ax), MathF.Abs(by - ay));
        // faded / filtered anywhere up the tree: the picture (a native view cannot be translucent); invisible: off screen
        float alpha = 1;
        for (var p = b; p != null; p = p.Parent)
        {
            var ps = p.Style;
            alpha *= ps.Opacity;
            if (ps.Filter.Length > 0 || ps.MixBlendMode != "normal")
                live = false;
        }
        if (alpha < 0.01f)
            return;
        if (alpha < 0.99f)
            live = false;
        _wvVisible.Clear();
        _wvClickable.Clear();
        if (live)
        {
            var clip = new WebViewRect(b.CX0, b.CY0, b.CX1 - b.CX0, b.CY1 - b.CY0).Intersect(rect);
            _wvHoles.Clear();
            _wvPaintHoles.Clear();
            _wvAncestors.Clear();
            for (Node? p = el._parent; p != null; p = p._parent)
            if (p is Element pe)
                _wvAncestors.Add(pe);
            for (int i = own + 1; i < n && _wvHoles.Count <= MaxHoles; i++)
            {
                ref var h = ref hits[i];
                if (ReferenceEquals(h.El, el) || _wvAncestors.Contains(h.El))
                    continue;
                float hx0 = h.X, hy0 = h.Y, hx1 = h.X + h.W, hy1 = h.Y + h.H;
                if (!h.Identity)
                {
                    var f = h.Inv.Invert();
                    var (p0x, p0y) = f.Map(hx0, hy0);
                    var (p1x, p1y) = f.Map(hx1, hy0);
                    var (p2x, p2y) = f.Map(hx0, hy1);
                    var (p3x, p3y) = f.Map(hx1, hy1);
                    hx0 = MathF.Min(MathF.Min(p0x, p1x), MathF.Min(p2x, p3x));
                    hx1 = MathF.Max(MathF.Max(p0x, p1x), MathF.Max(p2x, p3x));
                    hy0 = MathF.Min(MathF.Min(p0y, p1y), MathF.Min(p2y, p3y));
                    hy1 = MathF.Max(MathF.Max(p0y, p1y), MathF.Max(p2y, p3y));
                }
                hx0 = MathF.Max(hx0, h.CX0);
                hy0 = MathF.Max(hy0, h.CY0);
                hx1 = MathF.Min(hx1, h.CX1);
                hy1 = MathF.Min(hy1, h.CY1);
                if (h.Node != 0)
                {
                    // [scroll] recorded in a translation node: to device px, within the node's clip
                    if (h.Node >= dl.NodeCount || !dl.Nodes[h.Node].Live)
                        continue;
                    ref var nd = ref dl.Nodes[h.Node];
                    hx0 = MathF.Max(hx0 + nd.OffX, nd.C0);
                    hy0 = MathF.Max(hy0 + nd.OffY, nd.C1);
                    hx1 = MathF.Min(hx1 + nd.OffX, nd.C2);
                    hy1 = MathF.Min(hy1 + nd.OffY, nd.C3);
                }
                var hole = new WebViewRect(hx0, hy0, hx1 - hx0, hy1 - hy0).Intersect(clip);
                if (hole.Empty)
                    continue;
                // a box inside one already cut out (a window's own buttons, text, rows) changes nothing
                bool inPaint = Inside(_wvPaintHoles, hole);
                if (inPaint && Inside(_wvHoles, hole))
                    continue;
                // every later hittable box takes its clicks from the page; only one that paints something hides it (an
                // invisible resize grip or hover zone keeps the live page under it)
                if (!Inside(_wvHoles, hole))
                    _wvHoles.Add(hole);
                if (!inPaint && PaintsOver(h.El))
                    _wvPaintHoles.Add(hole);
            }
            var shown = _wvHoles.Count > MaxHoles ? null : WebViewRegion.SubtractCore(clip, _wvPaintHoles, MaxHoles);
            var click = shown == null ? null : _wvPaintHoles.Count == _wvHoles.Count ? shown : WebViewRegion.SubtractCore(clip, _wvHoles, MaxHoles);
            if (shown == null || click == null || shown.Count == 0)
                live = false;
            else
            {
                // CSS px, relative to nothing in particular yet: WebViewHost makes them view-local
                foreach (var r in shown)
                    _wvVisible.Add(new WebViewRect(r.X / _dpr, r.Y / _dpr, r.W / _dpr, r.H / _dpr));
                foreach (var r in click)
                    _wvClickable.Add(new WebViewRect(r.X / _dpr, r.Y / _dpr, r.W / _dpr, r.H / _dpr));
            }
        }
        var css = new WebViewRect(rect.X / _dpr, rect.Y / _dpr, rect.W / _dpr, rect.H / _dpr);
        WebViewHost.Place(v, css, _wvVisible, _wvClickable, live);
    }

    private const int MaxHoles = 64;

    private static bool Inside(List<WebViewRect> holes, in WebViewRect r)
    {
        foreach (var o in holes)
        if (r.X >= o.X && r.Y >= o.Y && r.R <= o.R && r.B <= o.B)
            return true;
        return false;
    }

    /// <summary>Whether the box of a hittable element draws any pixel (a background, border, shadow, outline, text, an image or
    /// form control, or a pointer-events: none descendant that does): boxes that take clicks but draw nothing — resize grips,
    /// hover zones, transparent click catchers — must not hide the live page under them. Descendants that take pointer
    /// events are hits of their own. Unknown / deep cases count as painting (the safe side).</summary>
    private static bool PaintsOver(Element el)
    {
        var b = el._box;
        if (b == null)
            return true;
        int budget = 200;
        return Paints(b, el, ref budget);
    }

    private static bool Paints(LayoutBox b, Element hit, ref int budget)
    {
        if (--budget < 0)
            return true;
        var s = b.Style;
        if (s.Opacity <= 0)
            return false;   // fully transparent: nothing of it shows (it still takes clicks)
        if (s.Visibility == Css.Visibility.Visible)
        {
            if (b.TextNode != null)
                return true;
            if (b.Element is { } e && LayoutEngine.IsReplaced(e))
                return true;
            if (b.Element is HTMLInputElement)
                return true;
            if (Seen(s.BackgroundColor, s))
                return true;
            foreach (var l in s.Background)
            if (l.Image != null)
                return true;
            if (s.BoxShadow.Length > 0 || s.BackdropFilter.Length > 0)
                return true;
            if (s.OutlineWidth > 0 && s.OutlineStyle > Css.BorderStyle.Hidden && Seen(s.OutlineColor, s))
                return true;
            if (s.BorderTopWidth > 0 && s.BorderTopStyle > Css.BorderStyle.Hidden && Seen(s.BorderTopColor, s))
                return true;
            if (s.BorderRightWidth > 0 && s.BorderRightStyle > Css.BorderStyle.Hidden && Seen(s.BorderRightColor, s))
                return true;
            if (s.BorderBottomWidth > 0 && s.BorderBottomStyle > Css.BorderStyle.Hidden && Seen(s.BorderBottomColor, s))
                return true;
            if (s.BorderLeftWidth > 0 && s.BorderLeftStyle > Css.BorderStyle.Hidden && Seen(s.BorderLeftColor, s))
                return true;
        }
        foreach (var c in b.Children)
        {
            // a descendant element that takes pointer events was recorded as its own hit (its own hole when it paints)
            if (c.Element != null && !ReferenceEquals(c.Element, b.Element) && c.Pseudo == null && c.Style.PointerEvents != Css.PointerEvents.None)
                continue;
            if (Paints(c, hit, ref budget))
                return true;
        }
        return false;
    }

    private static bool Seen(Css.CColor c, Css.ComputedStyle s) => c.Current ? s.Color.A > 0 : c.A > 0;
}

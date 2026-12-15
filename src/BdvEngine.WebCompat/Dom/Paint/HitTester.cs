using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// Hit testing on the paint order: the painter records every hittable box / fragment (pointer-events ≠ none, visible) with its
/// layer transform, device clip and rounded corners; a point hits the topmost record (reverse paint order), like
/// <c>document.elementFromPoint</c> in the browser.
/// </summary>
internal static class HitTester
{
    internal struct Hit
    {
        public Element El;
        public Affine2 Inv;          // device → layer
        public bool Identity;
        public float X, Y, W, H;     // layer device px
        public float CX0, CY0, CX1, CY1, CR;
        public Painter.Radii4 Radii;
        public ushort Node;          // [scroll] the translation node it was recorded in (the values above are in its space)
    }

    internal static bool Suspended;

    /// <summary>Record a hittable rect (layer device px) of box <paramref name="b"/> into the display list being built.</summary>
    public static void Add(LayoutBox b, Element el, (float x, float y, float w, float h) r, Painter.Radii4 radii)
    {
        if (Suspended || r.w <= 0 || r.h <= 0)
            return;
        if (b.CX1 <= b.CX0 || b.CY1 <= b.CY0)
            return;
        ref var h = ref Painter.Building.AddHit();
        h.El = el;
        h.Identity = b.PL.IsIdentity;
        h.Inv = h.Identity ? Affine2.Identity : b.PL.Invert();
        h.X = r.x;
        h.Y = r.y;
        h.W = r.w;
        h.H = r.h;
        h.CX0 = b.CX0;
        h.CY0 = b.CY0;
        h.CX1 = b.CX1;
        h.CY1 = b.CY1;
        h.CR = b.CR;
        h.Radii = radii;
        h.Node = (ushort)b.SNode;
    }

    /// <summary>[scroll] A device point in hit <paramref name="h"/>'s space: within its node's clip, less the node's offset.</summary>
    private static bool ToNode(DisplayList dl, in Hit h, ref float dx, ref float dy)
    {
        if (h.Node == 0)
            return true;
        if (h.Node >= dl.NodeCount)
            return false;
        ref var nd = ref dl.Nodes[h.Node];
        if (!nd.Live)
            return false;
        if (dx < nd.C0 || dy < nd.C1 || dx >= nd.C2 || dy >= nd.C3)
            return false;
        if (nd.CR != 0)
        {
            var (t0, t1, t2, t3) = ClipRadii.Unpack(nd.CR);
            if (!InRounded(dx - nd.C0, dy - nd.C1, nd.C2 - nd.C0, nd.C3 - nd.C1, t0, t0, t1, t1, t2, t2, t3, t3))
                return false;
        }
        dx -= nd.OffX;
        dy -= nd.OffY;
        return true;
    }

    private static bool Test(DisplayList dl, in Hit h, float dx, float dy)
    {
        if (!ToNode(dl, in h, ref dx, ref dy))
            return false;
        if (dx < h.CX0 || dy < h.CY0 || dx >= h.CX1 || dy >= h.CY1)
            return false;
        if (h.CR != 0)
        {
            var (t0, t1, t2, t3) = ClipRadii.Unpack(h.CR);
            if (!InRounded(dx - h.CX0, dy - h.CY0, h.CX1 - h.CX0, h.CY1 - h.CY0, t0, t0, t1, t1, t2, t2, t3, t3))
                return false;
        }
        float x = dx, y = dy;
        if (!h.Identity)
            (x, y) = h.Inv.Map(dx, dy);
        x -= h.X;
        y -= h.Y;
        if (x < 0 || y < 0 || x >= h.W || y >= h.H)
            return false;
        var r = h.Radii;
        if (r.Any || r.y0 > 0 || r.y1 > 0 || r.y2 > 0 || r.y3 > 0)
            return InRounded(x, y, h.W, h.H, r.x0, r.y0, r.x1, r.y1, r.x2, r.y2, r.x3, r.y3);
        return true;
    }

    private static bool InRounded(float x, float y, float w, float h, float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3)
    {
        static bool Out(float px, float py, float cx, float cy, float rx, float ry)
        {
            float u = (px - cx) / rx, v = (py - cy) / ry;
            return u * u + v * v > 1;
        }
        if (x0 > 0 && y0 > 0 && x < x0 && y < y0 && Out(x, y, x0, y0, x0, y0))
            return false;
        if (x1 > 0 && y1 > 0 && x > w - x1 && y < y1 && Out(x, y, w - x1, y1, x1, y1))
            return false;
        if (x2 > 0 && y2 > 0 && x > w - x2 && y > h - y2 && Out(x, y, w - x2, h - y2, x2, y2))
            return false;
        if (x3 > 0 && y3 > 0 && x < x3 && y > h - y3 && Out(x, y, x3, h - y3, x3, y3))
            return false;
        return true;
    }

    /// <summary><c>document.elementFromPoint(x, y)</c> (CSS px, viewport coordinates).</summary>
    public static Element? ElementFromPoint(Document doc, float x, float y)
    {
        if (x < 0 || y < 0 || x >= DOM.ViewportWidth || y >= DOM.ViewportHeight)
            return null;
        var dl = Painter.EnsureHitList(doc);
        float dpr = DOM.DevicePixelRatio;
        float dx = x * dpr, dy = y * dpr;
        var hits = dl.Hits;
        for (int i = dl.HitCount - 1; i >= 0; i--)
            if (hits[i].El._connected && Test(dl, hits[i], dx, dy))
                return hits[i].El;
        return doc.documentElement;
    }

    /// <summary><c>document.elementsFromPoint(x, y)</c>: every element under the point, topmost first.</summary>
    public static List<Element> ElementsFromPoint(Document doc, float x, float y)
    {
        var list = new List<Element>();
        if (x < 0 || y < 0 || x >= DOM.ViewportWidth || y >= DOM.ViewportHeight)
            return list;
        var dl = Painter.EnsureHitList(doc);
        float dpr = DOM.DevicePixelRatio;
        float dx = x * dpr, dy = y * dpr;
        var seen = new HashSet<Element>();
        for (int i = dl.HitCount - 1; i >= 0; i--)
        {
            var h = dl.Hits[i];
            if (!h.El._connected || !Test(dl, h, dx, dy))
                continue;
            // the hit element and its ancestors, in order
            for (Node? n = h.El; n is Element e; n = n._parent)
                if (seen.Add(e))
                    list.Add(e);
        }
        if (doc.documentElement != null && seen.Add(doc.documentElement))
            list.Add(doc.documentElement);
        return list;
    }
}

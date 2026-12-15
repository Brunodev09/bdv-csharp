using System.Runtime.CompilerServices;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// [perf-dom] Partial re-rasterisation of an inline &lt;svg&gt; (Chrome re-rasters only the invalidated area). Snapshots
/// reuse the nodes of unchanged elements (<see cref="SvgDoc.FromDom(Element, SvgNode?)"/>), so comparing the previous
/// snapshot with the new one finds the changed elements by identity: an element whose own attributes (computed CSS
/// folded in) changed damages its old and new paint bounds; one whose attributes are equal passes the comparison to its
/// children. The canvas is then cleared and redrawn only inside those rects (a clip on whole pixels: the same pixels as
/// a full raster), and elements whose paint bounds miss every rect are skipped. A change to anything with an id (a
/// gradient, clipPath, mask, filter, pattern, symbol — what url() / href may reference), SMIL, or damage over most of
/// the canvas re-rasters it whole.
/// </summary>
internal static partial class SvgRaster
{
    // the rects of the canvas being re-rastered (null: everything is drawn) and that canvas
    [ThreadStatic] private static List<Damage.Box>? _cull;
    [ThreadStatic] private static Canvas2D? _cullCanvas;

    private sealed class BoxCache
    {
        public Css.Affine2 M; public float Sw; public int W, H; public Damage.Box B; public bool Valid;
    }
    private static readonly ConditionalWeakTable<SvgNode, BoxCache> _boxes = new();

    /// <summary>Render <paramref name="doc"/> into <paramref name="c"/> only inside <paramref name="rects"/> (canvas px), which
    /// are cleared first; elements painting outside them are skipped.</summary>
    public static void RenderDamaged(SvgDoc doc, Canvas2D c, float w, float h, string? currentColor, List<Damage.Box> rects, int ox, int oy)
    {
        c.save();
        c.setTransform(1, 0, 0, 1, 0, 0);
        c.beginPath();
        foreach (var r in rects)
            c.rect(r.X0, r.Y0, r.X1 - r.X0, r.Y1 - r.Y0);
        c.clip();
        foreach (var r in rects)
            c.clearRect(r.X0, r.Y0, r.X1 - r.X0, r.Y1 - r.Y0);
        if (ox != 0 || oy != 0)
            c.translate(ox, oy);
        var (pc, pcc) = (_cull, _cullCanvas);
        _cull = rects;
        _cullCanvas = c;
        try
        {
            Render(doc, c, w, h, currentColor);
        }
        finally { (_cull, _cullCanvas) = (pc, pcc); c.restore(); }
    }

    /// <summary>Skip <paramref name="n"/> while re-rastering damaged rects (drawing straight into the damaged canvas) when
    /// its paint bounds miss them all.</summary>
    private static bool Culled(SvgNode n, Canvas2D c, St parent)
    {
        if (_cull == null || !ReferenceEquals(c, _cullCanvas))
            return false;
        var t = c.getTransform();
        var b = PaintBox(n, new Css.Affine2((float)t.a, (float)t.b, (float)t.c, (float)t.d, (float)t.e, (float)t.f), parent.StrokeWidth, c.Width, c.Height);
        foreach (var r in _cull)
        if (r.Intersects(b))
            return false;
        return true;
    }

    /// <summary>A conservative canvas-pixel rect <paramref name="n"/> can paint under the transform <paramref name="m"/> (its
    /// parent's content transform): geometry + the stroke's reach (miter joins: 2 × width) + anti-aliasing, a filter's
    /// region, text cells + half an em; SMIL motion / unknown: the whole canvas.</summary>
    private static Damage.Box PaintBox(SvgNode n, in Css.Affine2 m, float inhStroke, int cw, int ch)
    {
        var bc = _boxes.GetOrCreateValue(n);
        if (bc.Valid && bc.Sw == inhStroke && bc.W == cw && bc.H == ch && SameM(bc.M, m))
            return bc.B;
        var b = PaintBoxCore(n, m, inhStroke, cw, ch);
        bc.M = m;
        bc.Sw = inhStroke;
        bc.W = cw;
        bc.H = ch;
        bc.B = b;
        bc.Valid = true;
        return b;
    }

    private static bool SameM(in Css.Affine2 a, in Css.Affine2 b) => a.A == b.A && a.B == b.B && a.C == b.C && a.D == b.D && a.E == b.E && a.F == b.F;

    private static Damage.Box PaintBoxCore(SvgNode n, in Css.Affine2 m, float inhStroke, int cw, int ch)
    {
        var all = new Damage.Box(0, 0, cw, ch);
        if (n.Tag is "defs" or "title" or "desc" or "metadata" or "style" or "clipPath" or "mask" or "linearGradient" or "radialGradient" or "pattern" or "symbol"
            or "#text" or "tspan" or "textPath" or "animate" or "animateMotion" or "animateTransform" or "set" or "mpath" or "script" or "marker" or "filter")
            return default;
        if (SvgSmil.Motion(n) != null || HasSmilKids(n))
            return all;
        var mm = m * Outer(n);
        float sw = n.Get("stroke-width") is { } sws ? MathF.Max(0, Num(sws, inhStroke)) : inhStroke;
        (float x0, float y0, float x1, float y1)? r;
        (float x, float y, float w, float h)? reg = null;
        bool filtered = false;
        if (n.Get("filter") is { } fv && fv.StartsWith("url(", StringComparison.OrdinalIgnoreCase) && Ref(fv) is { Tag: "filter" } filter)
        {
            reg = SvgFilter.Region(n, filter, out bool unfiltered);
            filtered = !unfiltered;
        }
        if (filtered)
        {
            if (reg is not { } fr)
                return default;   // nothing rendered
            r = MapBounds(mm, (fr.x, fr.y, fr.x + fr.w, fr.y + fr.h));
        }
        else if (n.Tag is "svg" or "g" or "a" or "switch")
        {
            var inner = mm * Inner(n);
            var acc = default(Damage.Box);
            foreach (var k in n.Kids)
                acc = acc.Union(PaintBox(k, inner, sw, cw, ch));
            return acc.Intersect(all);
        }
        else if (n.Tag == "text")
        {
            float prev = TextScale;
            TextScale = MathF.Sqrt((mm.A * mm.A + mm.B * mm.B + mm.C * mm.C + mm.D * mm.D) / 2);
            try
            {
                r = TextBBox(n);
            }
            finally { TextScale = prev; }
            if (r is not { } tb)
                return default;
            float em = 0;
            void MaxFont(SvgNode t)
            {
                em = MathF.Max(em, Num(t.Get("font-size"), 16));
                foreach (var k in t.Kids)
                    MaxFont(k);
            }
            MaxFont(n);
            float pad = em * 0.5f + sw * 2 + 1;
            r = MapBounds(mm, (tb.x0 - pad, tb.y0 - pad, tb.x1 + pad, tb.y1 + pad));
        }
        else
        {
            r = LocalBBox(n);
            if (r is not { } gb)
                return default;
            float pad = sw * 2;
            r = MapBounds(mm, (gb.x0 - pad, gb.y0 - pad, gb.x1 + pad, gb.y1 + pad));
        }
        var (x0, y0, x1, y1) = r.Value;
        if (!(x1 >= x0 && y1 >= y0) || !float.IsFinite(x0 + y0 + x1 + y1))
            return all;
        return new Damage.Box((int)MathF.Floor(x0) - 2, (int)MathF.Floor(y0) - 2, (int)MathF.Ceiling(x1) + 2, (int)MathF.Ceiling(y1) + 2).Intersect(all);
    }

    private static bool HasSmilKids(SvgNode n)
    {
        foreach (var k in n.Kids)
        if (k.Tag is "animate" or "animateMotion" or "animateTransform" or "set")
            return true;
        return false;
    }

    /// <summary>What differs between two snapshots of one &lt;svg&gt; (the canvas holds <paramref name="oldDoc"/>), as canvas
    /// rects (≤ <see cref="Damage.RectSet.Max"/>); null when it must be re-rastered whole.</summary>
    internal static List<Damage.Box>? DiffDocs(SvgDoc oldDoc, SvgDoc newDoc, in Css.Affine2 rootM, int cw, int ch)
    {
        if (oldDoc.HasSmil || newDoc.HasSmil || !ReferenceEquals(oldDoc.Root.Source, newDoc.Root.Source) || !SvgDoc.SameAttrs(oldDoc.Root, newDoc.Root))
            return null;
        var set = new Damage.RectSet();
        set.Reset(cw, ch);
        var (prevIds, prevVp, prevDom) = (_ids, _viewport, _domRoot);
        var root = newDoc.Root;
        _ids = Index(root);
        var vb = ViewBox(root);
        _viewport = vb.HasValue ? (vb.Value.w, vb.Value.h) : (newDoc.Width, newDoc.Height);
        _domRoot = root.Source;
        try
        {
            float sw = root.Get("stroke-width") is { } s ? Num(s, 1) : 1;
            if (!Walk(oldDoc.Root.Kids, newDoc.Root.Kids, rootM, sw, set, cw, ch) || set.Full)
                return null;
        }
        finally { (_ids, _viewport, _domRoot) = (prevIds, prevVp, prevDom); }
        return set.Rects;
    }

    private static bool Walk(List<SvgNode> ok, List<SvgNode> nk, Css.Affine2 m, float sw, Damage.RectSet set, int cw, int ch)
    {
        int i = 0, j = 0;
        while (j < nk.Count)
        {
            var n = nk[j];
            if (i < ok.Count && ReferenceEquals(ok[i], n))
            {
                i++;
                j++;
                continue;
            }
            // the old node of the same element (a few removed / reordered nodes before it)
            int at = -1;
            if (n.Source != null)
                for (int k = i; k < ok.Count && k < i + 32; k++)
                if (ReferenceEquals(ok[k].Source, n.Source))
                {
                    at = k;
                    break;
                }
            if (at < 0)
            {
                if (!Changed(null, n, m, sw, set, cw, ch))
                    return false;
                j++;
                continue;
            }
            for (; i < at; i++)
            if (!Changed(ok[i], null, m, sw, set, cw, ch))
                return false;
            if (!ReferenceEquals(ok[i], n) && !Changed(ok[i], n, m, sw, set, cw, ch))
                return false;
            i++;
            j++;
        }
        for (; i < ok.Count; i++)
        if (!Changed(ok[i], null, m, sw, set, cw, ch))
            return false;
        return true;
    }

    /// <summary>A changed / added / removed node: its paint bounds (or, with equal own attributes, its children's changes).</summary>
    private static bool Changed(SvgNode? o, SvgNode? n, in Css.Affine2 m, float sw, Damage.RectSet set, int cw, int ch)
    {
        if ((o != null && HasId(o)) || (n != null && HasId(n)))
            return false;   // url() / href may point at it
        if (o != null && n != null && o.Tag is not ("text" or "use") && SvgDoc.SameAttrs(o, n) && SvgSmil.Motion(n) == null)
        {
            float ksw = n.Get("stroke-width") is { } s ? Num(s, sw) : sw;
            return Walk(o.Kids, n.Kids, m * Outer(n) * Inner(n), ksw, set, cw, ch);
        }
        if (o != null)
            set.Add(PaintBox(o, m, sw, cw, ch));
        if (n != null)
            set.Add(PaintBox(n, m, sw, cw, ch));
        return true;
    }

    private static bool HasId(SvgNode n)
    {
        if (n.Attrs.ContainsKey("id"))
            return true;
        foreach (var k in n.Kids)
        if (HasId(k))
            return true;
        return false;
    }
}

namespace BdvEngine.Dom.Paint;

/// <summary>
/// [dom-filter] <c>clip-path="url(#id)"</c> and <c>mask="url(#id)"</c> on SVG content (CSS Masking 1, as Chrome renders them):
/// the element (with its filter) is drawn into a layer of the canvas' size, then multiplied by
/// · the clip: the &lt;clipPath&gt;'s children as anti-aliased coverage (their geometry only, <c>clip-rule</c>), in the referencing
///   element's user space (<c>clipPathUnits="objectBoundingBox"</c>: its bounding box), the clipPath's own transform applied;
/// · the mask: the &lt;mask&gt;'s children rendered with their paint inside the mask region (<c>maskUnits</c>, default
///   objectBoundingBox −10 % / 120 %; <c>maskContentUnits</c>), turned into coverage by luminance (sRGB coefficients
///   0.2125 / 0.7154 / 0.0721 times alpha; <c>mask-type: alpha</c> uses alpha).
/// Order: filter → clip-path → mask → opacity, like the spec. MOTHLIGHT: the title logo's cut line, site icons' clipped pills.
/// </summary>
internal static partial class SvgRaster
{
    /// <summary>[dom-filter] <c>clip-path: url(#id)</c> on an HTML element: the &lt;clipPath&gt;'s coverage drawn into
    /// <paramref name="c"/> (its transform: the element's local CSS px; the reference box: the border box
    /// <paramref name="w"/>×<paramref name="h"/>). False when the reference names no clipPath.</summary>
    internal static bool ClipPathInto(Element? owner, string? url, Canvas2D c, float w, float h)
    {
        if (Referenced(owner, url, "clipPath") is not { } r)
            return false;
        WithDocument(r.root, (w, h), () =>
        {
            var t = c.getTransform();
            var cov = ClipCanvas(r.node, BoxNode(w, h), c.width, c.height, t);
            c.save();
            c.setTransform(1, 0, 0, 1, 0, 0);
            c.drawImage(cov, 0, 0);
            c.restore();
        });
        return true;
    }

    /// <summary>[dom-filter] <c>mask-image: url(#id)</c> naming an SVG &lt;mask&gt; on an HTML element: its coverage (luminance)
    /// added to the mask canvas <paramref name="c"/> (transform: the element's local CSS px; reference box: the border box).</summary>
    internal static void MaskInto(Element? owner, string? url, Canvas2D c, float w, float h)
    {
        if (Referenced(owner, url, "mask") is not { } r)
            return;
        WithDocument(r.root, (w, h), () =>
        {
            var t = c.getTransform();
            var cov = MaskCanvas(r.node, BoxNode(w, h), c.width, c.height, t);
            c.save();
            c.setTransform(1, 0, 0, 1, 0, 0);
            c.drawImage(cov, 0, 0);
            c.restore();
        });
    }

    /// <summary>The element a <c>#id</c> names in the owner's document, snapshotted with the &lt;svg&gt; around it (for the
    /// references inside it: gradients, uses).</summary>
    private static (SvgNode root, SvgNode node)? Referenced(Element? owner, string? url, string tag)
    {
        if (owner?.ownerDocument is not { } doc || url == null || !url.StartsWith('#'))
            return null;
        if (doc.getElementById(url[1..]) is not SVGElement el || el._local != tag)
            return null;
        Element top = el;
        for (Node? p = el._parent; p is SVGElement pe; p = p._parent)
            top = pe;
        var root = SvgDoc.FromDom(top);
        SvgNode? Find(SvgNode n)
        {
            if (ReferenceEquals(n.Source, el))
                return n;
            foreach (var k in n.Kids)
            if (Find(k) is { } f)
                return f;
            return null;
        }
        return Find(root) is { } node ? (root, node) : null;
    }

    private static SvgNode BoxNode(float w, float h)
    {
        var n = new SvgNode { Tag = "rect" };
        n.Attrs["x"] = "0";
        n.Attrs["y"] = "0";
        n.Attrs["width"] = w.ToString(System.Globalization.CultureInfo.InvariantCulture);
        n.Attrs["height"] = h.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return n;
    }

    private static void WithDocument(SvgNode root, (float w, float h) viewport, Action draw)
    {
        var (prevIds, prevVp, prevDom) = (_ids, _viewport, _domRoot);
        _ids = Index(root);
        _viewport = viewport;
        _domRoot = root.Source;
        try
        {
            draw();
        }
        finally { (_ids, _viewport, _domRoot) = (prevIds, prevVp, prevDom); }
    }

    /// <summary>The DOM element of the &lt;svg&gt; being rendered (null for SVG images): its document resolves ids outside it.</summary>
    [ThreadStatic] private static Element? _domRoot;
    [ThreadStatic] private static Dictionary<Element, (int ver, SvgNode node)>? _docRefs;

    /// <summary>An element of the rendered &lt;svg&gt;'s document outside it (a gradient / filter / clipPath / mask in another
    /// inline &lt;svg&gt;'s defs — ids are document-wide), snapshotted and kept while it is unchanged.</summary>
    private static SvgNode? DocumentRef(string id)
    {
        if (_domRoot?.ownerDocument?.getElementById(id) is not SVGElement el)
            return null;
        _docRefs ??= new Dictionary<Element, (int, SvgNode)>(ReferenceEqualityComparer.Instance);
        if (_docRefs.TryGetValue(el, out var c) && c.ver == el._svgVersion)
            return c.node;
        if (_docRefs.Count > 64)
            _docRefs.Clear();
        var node = SvgDoc.FromDom(el);
        _docRefs[el] = (el._svgVersion, node);
        return node;
    }

    /// <summary>feImage <c>href="#id"</c>: draw an element of the document being rendered (paint from its own attributes).</summary>
    internal static void DrawRef(SvgNode target, Canvas2D c) => Draw(target, c, new St());

    /// <summary>Draw the element's content through its clip-path / mask; false when it has neither (the caller draws it).</summary>
    private static bool ClipMask(SvgNode n, Dictionary<string, string>? style, Canvas2D target, Action<Canvas2D> content, string? stateKey = null)
    {
        var clip = Attr(n, "clip-path", style) is { } cv && cv.TrimStart().StartsWith("url(", StringComparison.OrdinalIgnoreCase) && Ref(cv) is { Tag: "clipPath" } cp ? cp : null;
        var mask = Attr(n, "mask", style) is { } mv && mv.TrimStart().StartsWith("url(", StringComparison.OrdinalIgnoreCase) && Ref(mv) is { Tag: "mask" } mp ? mp : null;
        if (clip == null && mask == null)
            return false;
        int w = target.width, h = target.height;
        if (w <= 0 || h <= 0)
            return true;
        var t = target.getTransform();
        // [perf-dom] the clipped / masked result kept per element node (like SVG filter results): reused while the node, its
        // clip / mask nodes, the transform, the target size, the inherited paint and the referenceable nodes are unchanged
        MaskKept? kept = null;
        if (stateKey != null && !_noMaskKeep && !HasImage(n) && (mask == null || !HasImage(mask)))
        {
            kept = _maskKept.GetOrCreateValue(n);
            if (kept.Out != null && ReferenceEquals(kept.Clip, clip) && ReferenceEquals(kept.Mask, mask) && kept.W == w && kept.H == h && kept.Key == stateKey
                && ReferenceEquals(kept.Ids, _ids) && kept.Time == SvgSmil.Time && kept.T.a == t.a && kept.T.b == t.b && kept.T.c == t.c && kept.T.d == t.d && kept.T.e == t.e && kept.T.f == t.f)
            {
                Prof.Count("svg.maskReused");
                target.save();
                target.setTransform(1, 0, 0, 1, 0, 0);
                target.drawImage(kept.Out, 0, 0);
                target.restore();
                return true;
            }
            kept.Out = null;
            kept.Clip = clip;
            kept.Mask = mask;
            kept.W = w;
            kept.H = h;
            kept.Key = stateKey;
            kept.Ids = _ids;
            kept.Time = SvgSmil.Time;
            kept.T = t;
        }
        var layer = new Canvas2D(w, h);
        layer.setTransform(t.a, t.b, t.c, t.d, t.e, t.f);
        content(layer);
        if (clip != null)
            DestinationIn(layer, ClipCanvas(clip, n, w, h, t));
        if (mask != null)
            DestinationIn(layer, MaskCanvas(mask, n, w, h, t));
        if (kept != null)
            kept.Out = layer;
        target.save();
        target.setTransform(1, 0, 0, 1, 0, 0);
        target.drawImage(layer, 0, 0);
        target.restore();
        return true;
    }

    private sealed class MaskKept
    {
        public SvgNode? Clip, Mask; public int W, H; public string? Key; public object? Ids; public double Time; public DOMMatrix T = null!; public Canvas2D? Out;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SvgNode, MaskKept> _maskKept = new();
    /// <summary>Env BDV_DOM_SVGFILTER_NOCACHE=1 also re-renders every SVG clip-path / mask (A/B).</summary>
    private static readonly bool _noMaskKeep = Environment.GetEnvironmentVariable("BDV_DOM_SVGFILTER_NOCACHE") == "1";
    private static bool HasImage(SvgNode n)
    {
        if (n.Tag is "image" or "foreignObject")
            return true;
        foreach (var k in n.Kids)
        if (HasImage(k))
            return true;
        return false;
    }

    private static void DestinationIn(Canvas2D layer, Canvas2D coverage)
    {
        layer.save();
        layer.setTransform(1, 0, 0, 1, 0, 0);
        layer.globalCompositeOperation = "destination-in";
        layer.drawImage(coverage, 0, 0);
        layer.restore();
    }

    /// <summary>The clip's coverage over the canvas (alpha), in the referencing element's user space.</summary>
    private static Canvas2D ClipCanvas(SvgNode clip, SvgNode user, int w, int h, DOMMatrix t)
    {
        var c = new Canvas2D(w, h);
        c.setTransform(t.a, t.b, t.c, t.d, t.e, t.f);
        if (clip.Get("clipPathUnits") == "objectBoundingBox")
        {
            if (LocalBBox(user) is not { } bb || bb.x1 <= bb.x0 || bb.y1 <= bb.y0)
                return c;   // (an empty box clips everything)
            c.transform(bb.x1 - bb.x0, 0, 0, bb.y1 - bb.y0, bb.x0, bb.y0);
        }
        if (clip.Get("transform") is { } ct)
            ApplyTransform(c, ct);
        string rule = clip.Get("clip-rule") ?? "nonzero";
        foreach (var k in clip.Kids)
        {
            if (k.Tag is "#text" or "desc" or "title" or "metadata")
                continue;
            Draw(Geometry(k, rule), c, new St());
        }
        return c;
    }

    /// <summary>A copy of a clipPath child that paints its geometry in opaque white (no stroke, no opacity, no effects).</summary>
    private static SvgNode Geometry(SvgNode k, string inheritedRule)
    {
        var g = new SvgNode { Tag = k.Tag, Source = k.Source, Text = k.Text };
        foreach (var (key, v) in k.Attrs)
            if (key is not ("fill" or "stroke" or "opacity" or "fill-opacity" or "stroke-opacity" or "style" or "filter" or "mask" or "clip-path" or "fill-rule"))
                g.Attrs[key] = v;
        var style = ParseStyle(k);
        if (Attr(k, "display", style) == "none")
            g.Attrs["display"] = "none";
        if (Attr(k, "visibility", style) is { } vis)
            g.Attrs["visibility"] = vis;
        g.Attrs["fill"] = "#fff";
        g.Attrs["stroke"] = "none";
        g.Attrs["fill-rule"] = Attr(k, "clip-rule", style) ?? inheritedRule;
        foreach (var kk in k.Kids)
            g.Kids.Add(kk.Tag == "#text" ? kk : Geometry(kk, g.Attrs["fill-rule"]));
        return g;
    }

    /// <summary>The mask's coverage over the canvas: its content rendered in the mask region, luminance (or alpha) to alpha.</summary>
    private static Canvas2D MaskCanvas(SvgNode mask, SvgNode user, int w, int h, DOMMatrix t)
    {
        var c = new Canvas2D(w, h);
        c.setTransform(t.a, t.b, t.c, t.d, t.e, t.f);
        var bb = LocalBBox(user);
        float bx = 0, by = 0, bw = 0, bh = 0;
        if (bb is { } b)
            (bx, by, bw, bh) = (b.x0, b.y0, b.x1 - b.x0, b.y1 - b.y0);
        bool obb = (mask.Get("maskUnits") ?? "objectBoundingBox") != "userSpaceOnUse";
        if ((obb || mask.Get("maskContentUnits") == "objectBoundingBox") && (bw <= 0 || bh <= 0))
            return c;
        var (vw, vh) = _viewport;
        float R(string attr, float def, float origin, float size, float vp, bool pos)
        {
            var v = mask.Get(attr);
            if (string.IsNullOrWhiteSpace(v))
                return obb ? (pos ? origin : 0) + def * size : (pos ? 0 : 0) + def * vp + (pos ? 0 : 0);
            v = v.Trim();
            bool pct = v.EndsWith('%');
            float f = pct ? Num(v[..^1], 0) / 100 : Num(v, 0);
            if (obb)
                return (pos ? origin : 0) + f * size;
            return pct ? f * vp : f;
        }
        float mx = R("x", -0.1f, bx, bw, vw, true), my = R("y", -0.1f, by, bh, vh, true);
        float mw = R("width", 1.2f, bx, bw, vw, false), mh = R("height", 1.2f, by, bh, vh, false);
        if (mw <= 0 || mh <= 0)
            return c;
        // the mask region clips the content
        var region = new CanvasPath();
        region.rect(mx, my, mw, mh);
        c.clip(region);
        if (mask.Get("maskContentUnits") == "objectBoundingBox")
            c.transform(bw, 0, 0, bh, bx, by);
        var st = new St();
        Inherit(mask, ParseStyle(mask), st);
        foreach (var k in mask.Kids)
            Draw(k, c, st);
        // luminance → coverage (premultiplied: the luminance of the premultiplied colour is luminance × alpha)
        var mstyle = ParseStyle(mask);
        bool alpha = (Attr(mask, "mask-type", mstyle) ?? "luminance").Trim() == "alpha";
        if (!alpha)
        {
            var px = c.PremultipliedPixels;
            for (int i = 0; i < w * h * 4; i += 4)
            {
                float l = 0.2125f * px[i] + 0.7154f * px[i + 1] + 0.0721f * px[i + 2];
                px[i + 3] = (byte)Math.Clamp((int)(l + 0.5f), 0, 255);
                px[i] = px[i + 1] = px[i + 2] = px[i + 3];
            }
            c.Invalidate();
        }
        return c;
    }
}

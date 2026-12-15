using System.Globalization;
using System.Xml.Linq;

namespace BdvEngine.Dom.Paint;

/// <summary>A parsed SVG element (from SVG text or from the DOM's SVG elements).</summary>
internal sealed class SvgNode
{
    public string Tag = "";
    public readonly Dictionary<string, string> Attrs = new();
    /// <summary>Child elements; inside text content elements (text / tspan / textPath / a) also the character data, in
    /// document order, as <c>#text</c> nodes (<see cref="Text"/>).</summary>
    public readonly List<SvgNode> Kids = new();
    public string? Text;
    /// <summary>The DOM element this node was snapshotted from (null for parsed SVG files).</summary>
    public Element? Source;
    /// <summary>[perf-dom] The element's <c>_svgVersion</c> when snapshotted (−1: never reused): an unchanged element's node —
    /// its whole subtree — is reused by the next snapshot, so a node's identity says "unchanged".</summary>
    public int Version = -1;
    public bool InText;
    public string? Get(string name) => Attrs.TryGetValue(name, out var v) ? v : null;
    internal static bool IsTextContent(string tag) => tag is "text" or "tspan" or "textPath";
}

/// <summary>An SVG document: the root node and its intrinsic size (width / height attributes, else the viewBox, else 300×150).</summary>
internal sealed class SvgDoc
{
    public SvgNode Root = null!;
    public float Width, Height;
    /// <summary>The document has SMIL animation elements (rendered at the document time, re-rasterised while they run).</summary>
    public bool HasSmil;

    public static SvgDoc? Parse(string text)
    {
        try
        {
            var x = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
            if (x.Root == null || x.Root.Name.LocalName != "svg")
                return null;
            var root = Convert(x.Root, false);
            return FromRoot(root);
        }
        catch { return null; }
    }

    public static SvgDoc FromRoot(SvgNode root)
    {
        var d = new SvgDoc { Root = root };
        var vb = SvgRaster.ViewBox(root);
        float w = SvgRaster.Num(root.Get("width"), float.NaN), h = SvgRaster.Num(root.Get("height"), float.NaN);
        if (float.IsNaN(w) && float.IsNaN(h) && vb.HasValue)
        {
            w = vb.Value.w;
            h = vb.Value.h;
        }
        else if (float.IsNaN(w))
            w = vb.HasValue && vb.Value.h > 0 ? h * vb.Value.w / vb.Value.h : 300;
        else if (float.IsNaN(h))
            h = vb.HasValue && vb.Value.w > 0 ? w * vb.Value.h / vb.Value.w : 150;
        d.Width = w;
        d.Height = h;
        d.HasSmil = SvgSmil.Has(root);
        return d;
    }

    private static SvgNode Convert(XElement e, bool inText)
    {
        var n = new SvgNode { Tag = e.Name.LocalName };
        foreach (var a in e.Attributes())
            if (!a.IsNamespaceDeclaration)
                n.Attrs[a.Name.NamespaceName == "http://www.w3.org/XML/1998/namespace" ? "xml:" + a.Name.LocalName : a.Name.LocalName] = a.Value;
        bool text = inText || SvgNode.IsTextContent(n.Tag);
        foreach (var c in e.Nodes())
        {
            if (c is XElement ce)
                n.Kids.Add(Convert(ce, text));
            else if (text && c is XText t && t.Value.Length > 0)
            {
                n.Kids.Add(new SvgNode { Tag = "#text", Text = t.Value });
                n.Text = (n.Text ?? "") + t.Value;
            }
        }
        if (!text && !e.HasElements && !string.IsNullOrEmpty(e.Value))
            n.Text = e.Value;
        return n;
    }

    /// <summary>Snapshot a DOM <c>&lt;svg&gt;</c> subtree. Each element's computed CSS is folded in: SVG paint properties
    /// declared by stylesheets / inline style / animations beat presentation attributes; display, visibility, colour
    /// (for currentColor), opacity and CSS transforms (transform-box / transform-origin) of the SVG content apply too.</summary>
    public static SvgNode FromDom(Element e) => FromDom(e, true);

    /// <summary>[perf-dom] Snapshot <paramref name="e"/> (an &lt;svg&gt;) reusing the unchanged subtrees of its previous
    /// snapshot <paramref name="old"/> (same element, same <c>_svgVersion</c>; every change to an element — attributes,
    /// children, text, computed style, animations — bumps its version and its ancestors'). The root is always new; a root
    /// whose own attributes changed (viewBox, size: what view-box transforms of the content read) reuses nothing.</summary>
    public static SvgNode FromDom(Element e, SvgNode? old)
    {
        var n = FromDom(e, true, false, null, kids: false);
        if (old != null && (!ReferenceEquals(old.Source, e) || !SameAttrs(old, n)))
            old = null;
        BuildKids(e, n, SvgNode.IsTextContent(n.Tag), old);
        return n;
    }

    internal static bool SameAttrs(SvgNode a, SvgNode b)
    {
        if (a.Tag != b.Tag || a.Text != b.Text || a.Attrs.Count != b.Attrs.Count)
            return false;
        foreach (var (k, v) in a.Attrs)
        if (!b.Attrs.TryGetValue(k, out var w) || w != v)
            return false;
        return true;
    }

    private static void BuildKids(Element e, SvgNode n, bool text, SvgNode? old)
    {
        int cursor = 0;
        for (var c = e._first; c != null; c = c._next)
        {
            if (c is Element ce)
            {
                SvgNode? prev = null;
                if (old != null)
                {
                    for (int k = cursor; k < old.Kids.Count; k++)
                        if (ReferenceEquals(old.Kids[k].Source, ce))
                        {
                            prev = old.Kids[k];
                            cursor = k + 1;
                            break;
                        }
                }
                n.Kids.Add(FromDom(ce, false, text, prev));
            }
            else if (c is Text t && text && t._data.Length > 0)
            {
                n.Kids.Add(new SvgNode { Tag = "#text", Text = t._data });
                n.Text = (n.Text ?? "") + t._data;
            }
        }
    }

    private static SvgNode FromDom(Element e, bool root, bool inText = false, SvgNode? old = null, bool kids = true)
    {
        if (old != null && !root && e is SVGElement se && old.Version == se._svgVersion && old.InText == inText && ReferenceEquals(old.Source, e))
            return old;
        var n = new SvgNode { Tag = e._local, Source = e, Version = !root && e is SVGElement sv ? sv._svgVersion : -1, InText = inText };
        foreach (var (k, v) in e._attrs)
            n.Attrs[k] = v;
        var cs = e._st?.Style;
        bool text = inText || SvgNode.IsTextContent(n.Tag);
        if (cs != null)
        {
            n.Attrs.Remove("style");   // inline declarations are part of the computed style
            foreach (var id in Css.SvgPaint.Props)
                if ((cs.SvgOwn & Css.SvgPaint.Bit(id)) != 0)
                    n.Attrs[Css.Props.NameOf(id)] = cs.Svg.Get(id);
            n.Attrs["color"] = cs.Color.ToString();
            if (!root)
            {
                if (cs.Display == Css.Display.None)
                    n.Attrs["display"] = "none";
                if (cs.Visibility != Css.Visibility.Visible)
                    n.Attrs["visibility"] = "hidden";
                // (the opacity attribute is part of the cascade: CSS and animations override it)
                n.Attrs.Remove("opacity");
                if (cs.Opacity < 1)
                    n.Attrs["opacity"] = Css.Len.Fmt(cs.Opacity);
            }
            // text: the computed font (CSS rules, presentation attributes — part of the cascade — and inheritance from the
            // HTML around the <svg>)
            if (text && SvgNode.IsTextContent(n.Tag))
            {
                n.Attrs["font-family"] = string.Join(", ", cs.FontFamily.Select(f => "'" + f.Replace("'", "") + "'"));
                n.Attrs["font-size"] = Css.Len.Fmt(cs.FontSize);
                n.Attrs["font-weight"] = cs.FontWeight.ToString(CultureInfo.InvariantCulture);
                n.Attrs["font-style"] = cs.FontStyle == Css.FontStyle.Normal ? "normal" : "italic";
                n.Attrs["letter-spacing"] = Css.Len.Fmt(cs.LetterSpacing);
                n.Attrs["word-spacing"] = Css.Len.Fmt(cs.WordSpacing);
                n.Attrs["text-anchor"] = cs.TextAnchor;
                n.Attrs["dominant-baseline"] = cs.DominantBaseline;
                if (cs.KerningNone)
                    n.Attrs["font-kerning"] = "none";
                if (cs.WhiteSpace is Css.WhiteSpace.Pre or Css.WhiteSpace.PreWrap or Css.WhiteSpace.BreakSpaces)
                    n.Attrs["white-space"] = "pre";
            }
        }
        if (kids)
            BuildKids(e, n, text, old);
        // the CSS transform last: a fill-box is the bounds of the content (kids included)
        if (cs != null && !root && cs.HasTransform)
            n.Attrs["transform"] = CssTransform(e, n, cs);
        return n;
    }

    /// <summary>A CSS transform on SVG content as a user-space matrix: the reference box is the fill-box (the element's
    /// bounding box) or the view-box (the nearest viewport); without a declared origin, SVG content transforms about 0 0.</summary>
    private static string CssTransform(Element e, SvgNode n, Css.ComputedStyle cs)
    {
        float bx = 0, by = 0, bw, bh;
        if (cs.TransformBox is "fill-box" or "stroke-box" or "content-box" or "border-box")
        {
            var geom = new SvgNode { Tag = n.Tag, Source = n.Source };
            foreach (var kv in n.Attrs)
            if (kv.Key != "transform")
                geom.Attrs[kv.Key] = kv.Value;
            geom.Kids.AddRange(n.Kids);
            var lb = SvgRaster.LocalBoxOf(geom);
            if (lb is { } r)
            {
                bx = r.x0;
                by = r.y0;
                bw = r.x1 - r.x0;
                bh = r.y1 - r.y0;
            }
            else
                bw = bh = 0;
        }
        else
        {
            (bw, bh) = (300, 150);
            for (Node? p = e._parent; p != null; p = p._parent)
                if (p is SVGSVGElement svg)
                {
                    var vbn = new SvgNode();
                    foreach (var (k, v) in svg._attrs)
                        vbn.Attrs[k] = v;
                    if (SvgRaster.ViewBox(vbn) is { } vb)
                    {
                        bw = vb.w;
                        bh = vb.h;
                    }
                    else
                    {
                        bw = SvgRaster.Num(vbn.Get("width"), 300);
                        bh = SvgRaster.Num(vbn.Get("height"), 150);
                    }
                    break;
                }
        }
        bool defaultOrigin = cs.TransformBox == "view-box" && cs.TransformOriginX.Unit == Css.LU.Pct && cs.TransformOriginX.Pct == 50
            && cs.TransformOriginY.Unit == Css.LU.Pct && cs.TransformOriginY.Pct == 50;
        float ox = defaultOrigin ? 0 : bx + cs.TransformOriginX.Resolve(bw), oy = defaultOrigin ? 0 : by + cs.TransformOriginY.Resolve(bh);
        var m = Css.Affine2.Translation(ox, oy);
        foreach (var f in cs.IndividualTransforms)
            m = m * Css.Transforms.FnMatrix(f, bw, bh);
        foreach (var f in cs.Transform)
            m = m * Css.Transforms.FnMatrix(f, bw, bh);
        m = m * Css.Affine2.Translation(-ox, -oy);
        static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);
        return $"matrix({F(m.A)},{F(m.B)},{F(m.C)},{F(m.D)},{F(m.E)},{F(m.F)})";
    }
}

/// <summary>Rasterises SVG through the canvas 2D renderer (same path AA as Chrome's canvas): svg / g / path / rect /
/// circle / ellipse / line / polyline / polygon / use-less subset with fill, stroke, opacity, transforms, dashes,
/// <c>viewBox</c> + <c>preserveAspectRatio</c>, <c>style</c> attributes and <c>currentColor</c>.</summary>
internal static partial class SvgRaster
{
    // the document being rendered: elements by id (url(#id) paint servers / filters, <use href>) and the root viewport
    // size (percentages in userSpaceOnUse units)
    [ThreadStatic] private static Dictionary<string, SvgNode>? _ids;
    [ThreadStatic] private static (float w, float h) _viewport;
    [ThreadStatic] private static int _useDepth;

    private static Dictionary<string, SvgNode> Index(SvgNode root)
    {
        // [perf-dom] one index per snapshot; the previous snapshot's index object again when every id names the same
        // (reused, so unchanged) node — its identity then says "nothing referenceable changed" (kept filter results)
        if (_indexOf.TryGetValue(root, out var known))
            return known;
        var d = new Dictionary<string, SvgNode>(StringComparer.Ordinal);
        void Walk(SvgNode n)
        {
            if (n.Get("id") is { Length: > 0 } id)
                d.TryAdd(id, n);
            foreach (var k in n.Kids)
                Walk(k);
        }
        Walk(root);
        if (root.Source != null)
        {
            if (_lastIndex.TryGetValue(root.Source, out var prev) && prev.Count == d.Count)
            {
                bool same = true;
                foreach (var (k, v) in d)
                if (!prev.TryGetValue(k, out var pv) || !ReferenceEquals(pv, v))
                {
                    same = false;
                    break;
                }
                if (same)
                    d = prev;
            }
            _lastIndex.AddOrUpdate(root.Source, d);
        }
        _indexOf.AddOrUpdate(root, d);
        return d;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SvgNode, Dictionary<string, SvgNode>> _indexOf = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Element, Dictionary<string, SvgNode>> _lastIndex = new();

    /// <summary>The element a <c>url(#id)</c> / <c>#id</c> reference names in the document being rendered.</summary>
    internal static SvgNode? Ref(string? r)
    {
        if (r == null || _ids == null)
            return null;
        r = r.Trim();
        if (r.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
        {
            int e = r.IndexOf(')');
            r = (e > 4 ? r[4..e] : r[4..]).Trim().Trim('"', '\'');
        }
        int h = r.IndexOf('#');
        if (h < 0)
            return null;
        string id = r[(h + 1)..];
        if (_ids.TryGetValue(id, out var n))
            return n;
        return DocumentRef(id);   // [dom-filter] ids are document-wide: another inline <svg>'s defs (SvgClipMask.cs)
    }

    internal static (float w, float h) Viewport => _viewport;

    private sealed class St
    {
        public string Fill = "black", Stroke = "none";
        public float StrokeWidth = 1, FillOpacity = 1, StrokeOpacity = 1, MiterLimit = 4, DashOffset;
        public string Cap = "butt", Join = "miter", FillRule = "nonzero";
        public double[]? Dash;
        public string Color = "black";
        public string PaintOrder = "normal";
        // text (inherited): the UA default for SVG documents is Times 16px; DOM text elements carry their computed font
        public string FontFamily = "Times";
        public float FontSize = 16, LetterSpacing, WordSpacing;
        public int FontWeight = 400;
        public bool Italic, PreserveSpace, NoKerning;
        public string TextAnchor = "start", DominantBaseline = "auto";
        public St Clone() => (St)MemberwiseClone();
    }

    public static float Num(string? s, float def)
    {
        if (string.IsNullOrWhiteSpace(s))
            return def;
        s = s.Trim();
        if (s.EndsWith("px"))
            s = s[..^2];
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
    }

    /// <summary>A shape length: a number, or a percentage of the root viewport's width (axis 0), height (1) or
    /// normalised diagonal (2).</summary>
    private static float Pct(string? s, float def, int axis)
    {
        if (s != null && s.TrimEnd().EndsWith('%'))
        {
            float f = Num(s.Trim()[..^1], float.NaN);
            if (float.IsNaN(f))
                return def;
            var (w, h) = _viewport;
            return f / 100 * (axis == 0 ? w : axis == 1 ? h : MathF.Sqrt((w * w + h * h) / 2));
        }
        return Num(s, def);
    }

    public static (float x, float y, float w, float h)? ViewBox(SvgNode n)
    {
        var vb = n.Get("viewBox");
        if (vb == null)
            return null;
        var p = Nums(vb);
        if (p.Count < 4 || p[2] <= 0 || p[3] <= 0)
            return null;
        return (p[0], p[1], p[2], p[3]);
    }

    private static List<float> Nums(string s)
    {
        var r = new List<float>();
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ','))
                i++;
            int st = i;
            if (i < s.Length && (s[i] == '-' || s[i] == '+'))
                i++;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.'))
                i++;
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                i++;
                if (i < s.Length && (s[i] == '-' || s[i] == '+'))
                    i++;
                while (i < s.Length && char.IsDigit(s[i]))
                    i++;
            }
            if (i == st)
            {
                i++;
                continue;
            }
            if (float.TryParse(s.AsSpan(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                r.Add(v);
        }
        return r;
    }

    /// <summary>Draw <paramref name="doc"/> into <paramref name="c"/> scaled to <paramref name="w"/>×<paramref name="h"/>.</summary>
    public static void Render(SvgDoc doc, Canvas2D c, float w, float h, string? currentColor)
    {
        c.save();
        var root = doc.Root;
        var vb = ViewBox(root);
        if (vb.HasValue)
        {
            var (vx, vy, vw, vh) = vb.Value;
            string par = (root.Get("preserveAspectRatio") ?? "xMidYMid meet").Trim();
            float sx = w / vw, sy = h / vh;
            float tx = 0, ty = 0;
            if (par != "none")
            {
                bool slice = par.Contains("slice");
                float s = slice ? MathF.Max(sx, sy) : MathF.Min(sx, sy);
                string align = par.Split(' ')[0];
                float ex = w - vw * s, ey = h - vh * s;
                tx = align.Contains("xMid") ? ex / 2 : align.Contains("xMax") ? ex : 0;
                ty = align.Contains("YMid") ? ey / 2 : align.Contains("YMax") ? ey : 0;
                sx = sy = s;
            }
            c.transform(sx, 0, 0, sy, tx - vx * sx, ty - vy * sy);
        }
        else if (doc.Width > 0 && doc.Height > 0)
            c.scale(w / doc.Width, h / doc.Height);
        var st = new St();
        if (currentColor != null)
            st.Color = currentColor;
        // the root <svg>'s own fill / stroke / color… (attributes, or CSS folded in by FromDom) inherit to its content
        Inherit(root, ParseStyle(root), st);
        if (currentColor != null && root.Get("color") is null)
            st.Color = currentColor;
        var (prevIds, prevVp, prevDom) = (_ids, _viewport, _domRoot);
        _ids = Index(root);
        _viewport = vb.HasValue ? (vb.Value.w, vb.Value.h) : (doc.Width, doc.Height);
        _domRoot = root.Source;
        try
        {
            Children(root, c, st);
        }
        finally { (_ids, _viewport, _domRoot) = (prevIds, prevVp, prevDom); }
        c.restore();
    }

    /// <summary>[perf-dom] The inherited paint state as a key (a kept SVG filter result depends on it).</summary>
    private static string StKey(St s) => string.Join('|', s.Fill, s.Stroke, s.StrokeWidth, s.FillOpacity, s.StrokeOpacity, s.MiterLimit, s.DashOffset, s.Cap, s.Join,
        s.FillRule, s.Dash == null ? "" : string.Join(',', s.Dash), s.Color, s.PaintOrder, s.FontFamily, s.FontSize, s.LetterSpacing, s.WordSpacing, s.FontWeight,
        s.Italic, s.PreserveSpace, s.NoKerning, s.TextAnchor, s.DominantBaseline);

    /// <summary>[perf-dom] The id index of the document being rendered (a new object when the document's snapshot changed
    /// anything referenceable: see <see cref="Index"/>).</summary>
    internal static object? IdsIdentity => _ids;

    private static void Children(SvgNode n, Canvas2D c, St st)
    {
        foreach (var k in n.Kids)
            Draw(k, c, st);
    }

    private static string? Attr(SvgNode n, string name, Dictionary<string, string>? style)
        => style != null && style.TryGetValue(name, out var v) ? v : n.Get(name);

    private static Dictionary<string, string>? ParseStyle(SvgNode n)
    {
        var s = n.Get("style");
        if (string.IsNullOrWhiteSpace(s))
            return null;
        var d = new Dictionary<string, string>();
        foreach (var part in s.Split(';'))
        {
            int i = part.IndexOf(':');
            if (i > 0)
                d[part[..i].Trim()] = part[(i + 1)..].Trim();
        }
        return d;
    }

    private static void Draw(SvgNode n, Canvas2D c, St parent)
    {
        if (n.Tag is "defs" or "title" or "desc" or "metadata" or "style" or "clipPath" or "mask" or "linearGradient" or "radialGradient" or "pattern" or "symbol"
            or "#text" or "tspan" or "textPath" or "animate" or "animateMotion" or "animateTransform" or "set" or "mpath" or "script" or "marker" or "filter")
            return;
        if (_cull != null && Culled(n, c, parent))
            return;   // [perf-dom] a damaged re-raster: nothing of it inside the damage
        var style = ParseStyle(n);
        if (Attr(n, "display", style) == "none" || Attr(n, "visibility", style) is "hidden" or "collapse")
            return;
        var st = parent.Clone();
        Inherit(n, style, st);
        float opacity = Math.Clamp(Num(Attr(n, "opacity", style), 1), 0, 1);
        if (opacity <= 0)
            return;
        // group opacity: content that paints more than once (several children, fill + stroke) is composited as one layer;
        // a single paint takes the opacity as its alpha (Chrome folds it the same way)
        Canvas2D target = c;
        int lx = 0, ly = 0;
        if (opacity < 1 && NeedsLayer(n, st) && c.Width > 0 && c.Height > 0)
        {
            // the layer covers the element's paint bounds (geometry + stroke + filter allowance) within the canvas
            var m = c.getTransform();
            var ctm = new Css.Affine2((float)m.a, (float)m.b, (float)m.c, (float)m.d, (float)m.e, (float)m.f);
            if (SvgSmil.Motion(n) is { } mo)
                ctm = ctm * mo;
            ctm = ctm * Outer(n);
            int x0 = 0, y0 = 0, x1 = c.Width, y1 = c.Height;
            // (text: glyph ink can leave its cells — swashes, italics — so it keeps the whole canvas)
            if (!HasText(n) && Attr(n, "filter", style) is null && LocalBBox(n) is { } lb)
            {
                float pad = MathF.Max(st.StrokeWidth, 0) * 2 + 4;
                var (bx0, by0, bx1, by1) = MapBounds(ctm, (lb.x0 - pad, lb.y0 - pad, lb.x1 + pad, lb.y1 + pad));
                x0 = Math.Max(0, (int)MathF.Floor(bx0));
                y0 = Math.Max(0, (int)MathF.Floor(by0));
                x1 = Math.Min(c.Width, (int)MathF.Ceiling(bx1));
                y1 = Math.Min(c.Height, (int)MathF.Ceiling(by1));
            }
            if (x1 <= x0 || y1 <= y0)
                return;
            lx = x0;
            ly = y0;
            target = new Canvas2D(x1 - x0, y1 - y0);
            target.setTransform(m.a, m.b, m.c, m.d, m.e - x0, m.f - y0);
        }
        else
        {
            c.save();
            if (opacity < 1)
                c.globalAlpha = c.globalAlpha * opacity;
        }
        target.save();
        string? v;
        // SMIL animateMotion: a supplemental transform applied on top of the element's transform attribute
        if (SvgSmil.Motion(n) is { } motion)
            target.transform(motion.A, motion.B, motion.C, motion.D, motion.E, motion.F);
        if ((v = n.Get("transform")) != null)
            ApplyTransform(target, v);
        void Content(Canvas2D into)
        {
            if (!(Attr(n, "filter", style) is { } fv && fv.StartsWith("url(", StringComparison.OrdinalIgnoreCase) && Ref(fv) is { Tag: "filter" } filter
                && SvgFilter.Apply(n, filter, into, t => DrawUnfiltered(n, t, st), n.Source != null ? StKey(st) : null)))
                DrawUnfiltered(n, into, st);
        }
        if (!ClipMask(n, style, target, Content, n.Source != null ? StKey(st) : null))
            Content(target);   // [dom-filter] clip-path / mask (SvgClipMask.cs)
        target.restore();
        if (ReferenceEquals(target, c))
        {
            c.restore();
            return;
        }
        c.save();
        c.setTransform(1, 0, 0, 1, 0, 0);
        c.globalAlpha = c.globalAlpha * opacity;
        c.drawImage(target, lx, ly);
        c.restore();
    }

    private static bool HasText(SvgNode n)
    {
        if (n.Tag is "text" or "use")
            return true;
        foreach (var k in n.Kids)
        if (HasText(k))
            return true;
        return false;
    }

    /// <summary>Does <paramref name="n"/> paint more than once (opacity then needs a layer)?</summary>
    private static bool NeedsLayer(SvgNode n, St st)
    {
        switch (n.Tag)
        {
            case "g":
            case "svg":
            case "a":
            case "switch":
            case "use":
                {
                    if (n.Tag == "use")
                        return true;
                    int count = 0;
                    foreach (var k in n.Kids)
                    {
                        if (k.Tag is "defs" or "title" or "desc" or "metadata" or "style" or "#text" or "animate" or "animateMotion" or "animateTransform"
                            or "set" or "script" or "linearGradient" or "radialGradient" or "clipPath" or "mask" or "pattern" or "symbol" or "marker" or "filter")
                            continue;
                        if (++count > 1)
                            return true;
                        var ks = st.Clone();
                        Inherit(k, ParseStyle(k), ks);
                        if (NeedsLayer(k, ks))
                            return true;
                    }
                    return false;
                }
            case "text":
                return true;
            default:
                return st.Fill.Trim() != "none" && st.Stroke.Trim() != "none" && st.StrokeWidth > 0;
        }
    }

    /// <summary>The element's own paint properties (presentation attributes / style) over the inherited ones.</summary>
    private static void Inherit(SvgNode n, Dictionary<string, string>? style, St st)
    {
        string? v;
        if ((v = Attr(n, "color", style)) != null)
            st.Color = v;
        if ((v = Attr(n, "fill", style)) != null)
            st.Fill = v;
        if ((v = Attr(n, "stroke", style)) != null)
            st.Stroke = v;
        if ((v = Attr(n, "stroke-width", style)) != null)
            st.StrokeWidth = Num(v, st.StrokeWidth);
        if ((v = Attr(n, "fill-opacity", style)) != null)
            st.FillOpacity = Num(v, 1);
        if ((v = Attr(n, "stroke-opacity", style)) != null)
            st.StrokeOpacity = Num(v, 1);
        if ((v = Attr(n, "stroke-linecap", style)) != null)
            st.Cap = v;
        if ((v = Attr(n, "stroke-linejoin", style)) != null)
            st.Join = v;
        if ((v = Attr(n, "stroke-miterlimit", style)) != null)
            st.MiterLimit = Num(v, 4);
        if ((v = Attr(n, "fill-rule", style)) != null)
            st.FillRule = v;
        if ((v = Attr(n, "stroke-dasharray", style)) != null)
            st.Dash = v == "none" ? null : Nums(v).Select(f => (double)f).ToArray();
        if ((v = Attr(n, "stroke-dashoffset", style)) != null)
            st.DashOffset = Num(v, 0);
        if ((v = Attr(n, "paint-order", style)) != null)
            st.PaintOrder = v.Trim().ToLowerInvariant();
        if (n.Tag is "svg" or "g" or "a" or "text" or "tspan" or "textPath" or "switch" or "use" or "symbol")
            InheritText(n, style, st);
    }

    private static void DrawUnfiltered(SvgNode n, Canvas2D c, St st)
    {
        switch (n.Tag)
        {
            case "use":
                {
                    var target = Ref(n.Get("href"));
                    if (target == null || _useDepth >= 16)
                        break;
                    c.save();
                    c.translate(Num(n.Get("x"), 0), Num(n.Get("y"), 0));
                    _useDepth++;
                    try
                    {
                        if (target.Tag == "symbol")
                            Children(target, c, st);
                        else
                            Draw(target, c, st);
                    }
                    finally { _useDepth--; c.restore(); }
                    break;
                }
            case "svg":
                {
                    // nested svg: x / y / width / height viewport
                    float x = Num(n.Get("x"), 0), y = Num(n.Get("y"), 0);
                    c.translate(x, y);
                    var vb = ViewBox(n);
                    if (vb.HasValue)
                    {
                        float w = Num(n.Get("width"), vb.Value.w), h = Num(n.Get("height"), vb.Value.h);
                        c.scale(w / vb.Value.w, h / vb.Value.h);
                        c.translate(-vb.Value.x, -vb.Value.y);
                    }
                    Children(n, c, st);
                    break;
                }
            case "g":
            case "a":
            case "switch":
                Children(n, c, st);
                break;
            case "text":
                DrawText(n, c, st);
                break;
            default:
                {
                    var path = Shape(n);
                    if (path != null)
                    {
                        // pathLength: dash lengths / offset are in units of the author's path length
                        float pl = Num(n.Get("pathLength"), float.NaN);
                        double scale = pl > 0 && (st.Dash != null || st.DashOffset != 0) ? PathLength(path.Data) / pl : 1;
                        Paint(c, path, st, scale);
                    }
                    break;
                }
        }
    }

    /// <summary>The outline length of an SVG shape element (<c>getTotalLength()</c>; the base of <c>pathLength</c>).</summary>
    internal static double TotalLength(Element e)
    {
        var path = Shape(SvgDoc.FromDom(e));
        return path == null ? 0 : PathLength(path.Data);
    }

    /// <summary>Length of a path: lines exact, curves flattened (64 segments each).</summary>
    internal static double PathLength(BdvEngine.CanvasRaster.PathData d)
    {
        double len = 0;
        System.Numerics.Vector2 cur = default, start = default;
        int pi = 0, wi = 0;
        for (int v = 0; v < d.VerbCount; v++)
        {
            switch (d.Verbs[v])
            {
                case BdvEngine.CanvasRaster.Verb.Move:
                    cur = start = d.Pts[pi++];
                    break;
                case BdvEngine.CanvasRaster.Verb.Line:
                    {
                        var p = d.Pts[pi++];
                        len += (p - cur).Length();
                        cur = p;
                        break;
                    }
                case BdvEngine.CanvasRaster.Verb.Quad:
                case BdvEngine.CanvasRaster.Verb.Conic:
                    {
                        var c = d.Pts[pi];
                        var p = d.Pts[pi + 1];
                        pi += 2;
                        float w = d.Verbs[v] == BdvEngine.CanvasRaster.Verb.Conic ? d.Weights[wi++] : 1;
                        var prev = cur;
                        for (int k = 1; k <= 64; k++)
                        {
                            float t = k / 64f, mt = 1 - t;
                            float a = mt * mt, b = 2 * mt * t * w, cc = t * t;
                            var q = (cur * a + c * b + p * cc) / (a + b + cc);
                            len += (q - prev).Length();
                            prev = q;
                        }
                        cur = p;
                        break;
                    }
                case BdvEngine.CanvasRaster.Verb.Cubic:
                    {
                        var c1 = d.Pts[pi];
                        var c2 = d.Pts[pi + 1];
                        var p = d.Pts[pi + 2];
                        pi += 3;
                        var prev = cur;
                        for (int k = 1; k <= 64; k++)
                        {
                            float t = k / 64f, mt = 1 - t;
                            var q = cur * (mt * mt * mt) + c1 * (3 * mt * mt * t) + c2 * (3 * mt * t * t) + p * (t * t * t);
                            len += (q - prev).Length();
                            prev = q;
                        }
                        cur = p;
                        break;
                    }
                case BdvEngine.CanvasRaster.Verb.Close:
                    len += (start - cur).Length();
                    cur = start;
                    break;
            }
        }
        return len;
    }

    private static CanvasPath? Shape(SvgNode n)
    {
        var p = new CanvasPath();
        switch (n.Tag)
        {
            case "path":
                return new CanvasPath(n.Get("d") ?? "");
            case "rect":
                {
                    float x = Pct(n.Get("x"), 0, 0), y = Pct(n.Get("y"), 0, 1), w = Pct(n.Get("width"), 0, 0), h = Pct(n.Get("height"), 0, 1);
                    if (w <= 0 || h <= 0)
                        return null;
                    float rx = Pct(n.Get("rx"), float.NaN, 0), ry = Pct(n.Get("ry"), float.NaN, 1);
                    if (float.IsNaN(rx))
                        rx = float.IsNaN(ry) ? 0 : ry;
                    if (float.IsNaN(ry))
                        ry = rx;
                    rx = MathF.Min(rx, w / 2);
                    ry = MathF.Min(ry, h / 2);
                    if (rx > 0 && ry > 0)
                    {
                        p.moveTo(x + rx, y);
                        p.lineTo(x + w - rx, y);
                        p.ellipse(x + w - rx, y + ry, rx, ry, 0, -Math.PI / 2, 0);
                        p.lineTo(x + w, y + h - ry);
                        p.ellipse(x + w - rx, y + h - ry, rx, ry, 0, 0, Math.PI / 2);
                        p.lineTo(x + rx, y + h);
                        p.ellipse(x + rx, y + h - ry, rx, ry, 0, Math.PI / 2, Math.PI);
                        p.lineTo(x, y + ry);
                        p.ellipse(x + rx, y + ry, rx, ry, 0, Math.PI, Math.PI * 1.5);
                        p.closePath();
                    }
                    else
                        p.rect(x, y, w, h);
                    return p;
                }
            case "circle":
                {
                    float r = Pct(n.Get("r"), 0, 2);
                    if (r <= 0)
                        return null;
                    float cx = Pct(n.Get("cx"), 0, 0), cy = Pct(n.Get("cy"), 0, 1);
                    p.moveTo(cx + r, cy);
                    p.arc(cx, cy, r, 0, Math.PI * 2);
                    p.closePath();
                    return p;
                }
            case "ellipse":
                {
                    float rx = Pct(n.Get("rx"), 0, 0), ry = Pct(n.Get("ry"), 0, 1);
                    if (rx <= 0 || ry <= 0)
                        return null;
                    float cx = Pct(n.Get("cx"), 0, 0), cy = Pct(n.Get("cy"), 0, 1);
                    p.moveTo(cx + rx, cy);
                    p.ellipse(cx, cy, rx, ry, 0, 0, Math.PI * 2);
                    p.closePath();
                    return p;
                }
            case "line":
                p.moveTo(Pct(n.Get("x1"), 0, 0), Pct(n.Get("y1"), 0, 1));
                p.lineTo(Pct(n.Get("x2"), 0, 0), Pct(n.Get("y2"), 0, 1));
                return p;
            case "polyline":
            case "polygon":
                {
                    var pts = Nums(n.Get("points") ?? "");
                    if (pts.Count < 4)
                        return null;
                    p.moveTo(pts[0], pts[1]);
                    for (int i = 2; i + 1 < pts.Count; i += 2)
                        p.lineTo(pts[i], pts[i + 1]);
                    if (n.Tag == "polygon")
                        p.closePath();
                    return p;
                }
        }
        return null;
    }

    private static void Paint(Canvas2D c, CanvasPath path, St st, double dashScale = 1)
    {
        string fill = st.Fill.Trim(), stroke = st.Stroke.Trim();
        if (fill.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
            fill = st.Color;
        if (stroke.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
            stroke = st.Color;
        double ga = c.globalAlpha;
        (float, float, float, float)? bbox = null;
        bool bboxDone = false;
        (float, float, float, float)? BBox()
        {
            if (!bboxDone)
            {
                bbox = TightBounds(path.Data);
                bboxDone = true;
            }
            return bbox;
        }
        CanvasStyle? fillStyle = fill == "none" ? null : fill.StartsWith("url(", StringComparison.OrdinalIgnoreCase) ? PaintServer(fill, st, BBox) : fill;
        CanvasStyle? strokeStyle = stroke == "none" ? null : stroke.StartsWith("url(", StringComparison.OrdinalIgnoreCase) ? PaintServer(stroke, st, BBox) : stroke;
        void DoFill()
        {
            if (fillStyle is null)
                return;
            c.fillStyle = fillStyle;
            c.globalAlpha = ga * Math.Clamp(st.FillOpacity, 0, 1);
            c.fill(path, st.FillRule == "evenodd" ? "evenodd" : "nonzero");
        }
        void DoStroke()
        {
            if (strokeStyle is null || st.StrokeWidth <= 0)
                return;
            SetStroke(c, st, strokeStyle, ga, dashScale);
            c.stroke(path);
            c.lineDashOffset = 0;
        }
        if (StrokeFirst(st.PaintOrder))
        {
            DoStroke();
            DoFill();
        }
        else
        {
            DoFill();
            DoStroke();
        }
        c.globalAlpha = ga;
    }

    private static void SetStroke(Canvas2D c, St st, CanvasStyle strokeStyle, double ga, double dashScale = 1)
    {
        c.strokeStyle = strokeStyle;
        c.globalAlpha = ga * Math.Clamp(st.StrokeOpacity, 0, 1);
        c.lineWidth = st.StrokeWidth;
        c.lineCap = st.Cap;
        c.lineJoin = st.Join == "arcs" || st.Join == "miter-clip" ? "miter" : st.Join;
        c.miterLimit = st.MiterLimit;
        c.setLineDash(st.Dash == null ? Array.Empty<double>() : dashScale == 1 ? st.Dash : st.Dash.Select(d => d * dashScale).ToArray());
        c.lineDashOffset = st.DashOffset * dashScale;
    }

    /// <summary><c>paint-order</c>: is the stroke painted before the fill ("stroke", "stroke fill", "markers stroke" …)?</summary>
    private static bool StrokeFirst(string paintOrder)
    {
        if (paintOrder is "normal" or "" or "fill" or "fill stroke" or "fill stroke markers")
            return false;
        int si = -1, fi = -1, k = 0;
        foreach (var w in paintOrder.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (w == "stroke" && si < 0)
                si = k;
            else if (w == "fill" && fi < 0)
                fi = k;
            k++;
        }
        if (si < 0)
            return false;
        return fi < 0 || si < fi;
    }

    // ── paint servers: url(#id) linear / radial gradients ─────────────────────────

    /// <summary>The canvas style for an SVG paint <c>url(#id) [fallback]</c>: a linear / radial gradient (stops, href
    /// inheritance, objectBoundingBox / userSpaceOnUse units, gradientTransform; spreadMethod pad), the fallback colour
    /// when the reference does not resolve, or null (not painted: missing reference without fallback, or an
    /// objectBoundingBox gradient on geometry with zero width or height — as the SVG spec and Chrome do).</summary>
    private static CanvasStyle? PaintServer(string paint, St st, Func<(float x0, float y0, float x1, float y1)?> bbox)
    {
        int close = paint.IndexOf(')');
        string fallback = close > 0 ? paint[(close + 1)..].Trim() : "";
        var g = Ref(paint);
        if (g == null || g.Tag is not ("linearGradient" or "radialGradient"))
            return fallback.Length == 0 || fallback == "none" ? null : fallback.Equals("currentColor", StringComparison.OrdinalIgnoreCase) ? st.Color : fallback;

        // attributes and stops, inherited through href chains
        var chain = new List<SvgNode>();
        for (var n = g; n != null && chain.Count < 8 && !chain.Contains(n); n = Ref(n.Get("href")))
            chain.Add(n);
        string? A(string name)
        {
            foreach (var n in chain)
            if (n.Get(name) is { } v)
                return v;
            return null;
        }
        var stopsOwner = chain.FirstOrDefault(n => n.Kids.Any(k => k.Tag == "stop"));
        var stops = new List<(float t, CssColor c)>();
        if (stopsOwner != null)
        {
            float prev = 0;
            foreach (var k in stopsOwner.Kids)
            {
                if (k.Tag != "stop")
                    continue;
                var ks = ParseStyle(k);
                string off = (k.Get("offset") ?? "0").Trim();
                float t = off.EndsWith('%') ? Num(off[..^1], 0) / 100 : Num(off, 0);
                t = Math.Max(prev, Math.Clamp(t, 0, 1));
                prev = t;
                string col = Attr(k, "stop-color", ks) ?? "black";
                if (col.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
                    col = Attr(k, "color", ks) ?? st.Color;
                if (!CssColor.TryParse(col, out var cc))
                    cc = CssColor.Black;
                float op = Math.Clamp(Num(Attr(k, "stop-opacity", ks), 1), 0, 1);
                stops.Add((t, new CssColor(cc.R, cc.G, cc.B, cc.A * op)));
            }
        }
        if (stops.Count == 0)
            return null;
        if (stops.Count == 1)
            return stops[0].c;

        bool obb = (A("gradientUnits") ?? "objectBoundingBox") != "userSpaceOnUse";
        var m = Css.Affine2.Identity;
        if (obb)
        {
            if (bbox() is not { } b || b.x1 - b.x0 <= 0 || b.y1 - b.y0 <= 0)
                return null;
            m = new Css.Affine2(b.x1 - b.x0, 0, 0, b.y1 - b.y0, b.x0, b.y0);
        }
        if (A("gradientTransform") is { } gt)
            m = m * ParseTransform(gt);
        float Coord(string name, string def, bool horizontal)
        {
            string v = (A(name) ?? def).Trim();
            if (v.EndsWith('%'))
            {
                float pct = Num(v[..^1], 0) / 100;
                if (obb)
                    return pct;
                var (vw, vh) = _viewport;
                return pct * (horizontal ? vw : vh);
            }
            return Num(v, 0);
        }
        float CoordR(string name, string def)
        {
            string v = (A(name) ?? def).Trim();
            if (v.EndsWith('%') && !obb)
            {
                var (vw, vh) = _viewport;
                return Num(v[..^1], 0) / 100 * MathF.Sqrt((vw * vw + vh * vh) / 2);
            }
            return v.EndsWith('%') ? Num(v[..^1], 0) / 100 : Num(v, 0);
        }

        CanvasGradient grad;
        if (g.Tag == "linearGradient")
        {
            float x1 = Coord("x1", "0%", true), y1 = Coord("y1", "0%", false), x2 = Coord("x2", "100%", true), y2 = Coord("y2", "0%", false);
            float dx = x2 - x1, dy = y2 - y1, dd = dx * dx + dy * dy;
            if (dd <= 0)
                return stops[^1].c;
            // t(p) = (M⁻¹p − P1)·D / |D|²  is affine in p: the user-space gradient vector v satisfies v / |v|² = L⁻ᵀD / |D|²
            float det = m.Det;
            if (MathF.Abs(det) < 1e-12f)
                return null;
            float wx = (m.D * dx - m.B * dy) / det / dd, wy = (-m.C * dx + m.A * dy) / det / dd, ww = wx * wx + wy * wy;
            var (ax, ay) = m.Map(x1, y1);
            grad = new CanvasGradient(BdvEngine.CanvasRaster.GradientKind.Linear, ax, ay, 0, ax + wx / ww, ay + wy / ww, 0, 0);
        }
        else
        {
            float cx = Coord("cx", "50%", true), cy = Coord("cy", "50%", false), r = CoordR("r", "50%");
            float fx = A("fx") != null ? Coord("fx", "50%", true) : cx, fy = A("fy") != null ? Coord("fy", "50%", false) : cy, fr = CoordR("fr", "0%");
            // exact for similarity transforms; a non-uniform objectBoundingBox (elliptical gradient) uses the mean scale
            float s = MathF.Sqrt(MathF.Abs(m.Det));
            var (ccx, ccy) = m.Map(cx, cy);
            var (ffx, ffy) = m.Map(fx, fy);
            grad = new CanvasGradient(BdvEngine.CanvasRaster.GradientKind.Radial, ffx, ffy, fr * s, ccx, ccy, r * s, 0);
        }
        foreach (var (t, cc) in stops)
            grad.Stops.Add((t, cc));
        return grad;
    }

    // ── geometry (getBoundingClientRect / getBBox of SVG content) ─────────────────

    private static SvgNode NodeOf(Element e)
    {
        var n = new SvgNode { Tag = e._local };
        foreach (var (k, v) in e._attrs)
            n.Attrs[k] = v;
        return n;
    }

    /// <summary>The root viewport mapping (viewBox + preserveAspectRatio) for a <paramref name="w"/>×<paramref name="h"/> box.</summary>
    private static Css.Affine2 RootMatrix(SvgNode root, float w, float h)
    {
        var vb = ViewBox(root);
        if (vb.HasValue)
        {
            var (vx, vy, vw, vh) = vb.Value;
            string par = (root.Get("preserveAspectRatio") ?? "xMidYMid meet").Trim();
            float sx = w / vw, sy = h / vh, tx = 0, ty = 0;
            if (par != "none")
            {
                float sc = par.Contains("slice") ? MathF.Max(sx, sy) : MathF.Min(sx, sy);
                string align = par.Split(' ')[0];
                float ex = w - vw * sc, ey = h - vh * sc;
                tx = align.Contains("xMid") ? ex / 2 : align.Contains("xMax") ? ex : 0;
                ty = align.Contains("YMid") ? ey / 2 : align.Contains("YMax") ? ey : 0;
                sx = sy = sc;
            }
            return new Css.Affine2(sx, 0, 0, sy, tx - vx * sx, ty - vy * sy);
        }
        var d = SvgDoc.FromRoot(root);
        return d.Width > 0 && d.Height > 0 ? new Css.Affine2(w / d.Width, 0, 0, h / d.Height, 0, 0) : Css.Affine2.Identity;
    }

    /// <summary>[perf-dom] The root's viewport mapping (what <see cref="Render"/> applies before the content).</summary>
    internal static Css.Affine2 RootMatrixOf(SvgNode root, float w, float h) => RootMatrix(root, w, h);

    /// <summary>The element's <c>transform</c> attribute.</summary>
    private static Css.Affine2 Outer(SvgNode n)
    {
        var v = n.Get("transform");
        return v == null ? Css.Affine2.Identity : ParseTransform(v);
    }

    /// <summary>A nested <c>&lt;svg&gt;</c>'s viewport mapping for its children.</summary>
    private static Css.Affine2 Inner(SvgNode n)
    {
        if (n.Tag != "svg")
            return Css.Affine2.Identity;
        var m = Css.Affine2.Translation(Num(n.Get("x"), 0), Num(n.Get("y"), 0));
        var vb = ViewBox(n);
        if (vb.HasValue)
        {
            float w = Num(n.Get("width"), vb.Value.w), h = Num(n.Get("height"), vb.Value.h);
            m = m * new Css.Affine2(w / vb.Value.w, 0, 0, h / vb.Value.h, 0, 0) * Css.Affine2.Translation(-vb.Value.x, -vb.Value.y);
        }
        return m;
    }

    internal static Css.Affine2 ParseTransform(string s)
    {
        var m = Css.Affine2.Identity;
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ','))
                i++;
            int st = i;
            while (i < s.Length && char.IsLetter(s[i]))
                i++;
            string fn = s[st..i];
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                i++;
            if (i >= s.Length || s[i] != '(')
                break;
            int close = s.IndexOf(')', i);
            if (close < 0)
                break;
            var a = Nums(s[(i + 1)..close]);
            i = close + 1;
            switch (fn)
            {
                case "translate":
                    m = m * Css.Affine2.Translation(a.Count > 0 ? a[0] : 0, a.Count > 1 ? a[1] : 0);
                    break;
                case "scale":
                    {
                        float sx = a.Count > 0 ? a[0] : 1;
                        m = m * new Css.Affine2(sx, 0, 0, a.Count > 1 ? a[1] : sx, 0, 0);
                        break;
                    }
                case "rotate":
                    {
                        if (a.Count < 1)
                            break;
                        float r = a[0] * MathF.PI / 180, co = MathF.Cos(r), si = MathF.Sin(r);
                        var rot = new Css.Affine2(co, si, -si, co, 0, 0);
                        m = a.Count >= 3 ? m * Css.Affine2.Translation(a[1], a[2]) * rot * Css.Affine2.Translation(-a[1], -a[2]) : m * rot;
                        break;
                    }
                case "matrix":
                    if (a.Count >= 6)
                        m = m * new Css.Affine2(a[0], a[1], a[2], a[3], a[4], a[5]);
                    break;
                case "skewX":
                    if (a.Count >= 1)
                        m = m * new Css.Affine2(1, 0, MathF.Tan(a[0] * MathF.PI / 180), 1, 0, 0);
                    break;
                case "skewY":
                    if (a.Count >= 1)
                        m = m * new Css.Affine2(1, MathF.Tan(a[0] * MathF.PI / 180), 0, 1, 0, 0);
                    break;
            }
        }
        return m;
    }

    /// <summary>Tight geometry bounds of a path (curve extrema, not control points).</summary>
    private static (float x0, float y0, float x1, float y1)? TightBounds(CanvasRaster.PathData d)
    {
        if (d.PtCount == 0)
            return null;
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        void Add(System.Numerics.Vector2 p)
        {
            x0 = MathF.Min(x0, p.X);
            y0 = MathF.Min(y0, p.Y);
            x1 = MathF.Max(x1, p.X);
            y1 = MathF.Max(y1, p.Y);
        }
        int pi = 0, wi = 0;
        var last = System.Numerics.Vector2.Zero;
        Span<float> ts = stackalloc float[2];
        for (int v = 0; v < d.VerbCount; v++)
        {
            switch (d.Verbs[v])
            {
                case CanvasRaster.Verb.Move:
                    last = d.Pts[pi++];
                    if (v + 1 < d.VerbCount && d.Verbs[v + 1] != CanvasRaster.Verb.Move)
                        Add(last);
                    break;
                case CanvasRaster.Verb.Line:
                    last = d.Pts[pi++];
                    Add(last);
                    break;
                case CanvasRaster.Verb.Quad:
                case CanvasRaster.Verb.Conic:
                    {
                        var p0 = last;
                        var p1 = d.Pts[pi];
                        var p2 = d.Pts[pi + 1];
                        pi += 2;
                        float w = d.Verbs[v] == CanvasRaster.Verb.Conic ? d.Weights[wi++] : 1;
                        for (int k = 1; k <= 32; k++)
                        {
                            float t = k / 32f, u = 1 - t;
                            float a = u * u, b = 2 * w * t * u, c = t * t, den = a + b + c;
                            Add((a * p0 + b * p1 + c * p2) / den);
                        }
                        last = p2;
                        break;
                    }
                case CanvasRaster.Verb.Cubic:
                    {
                        var p0 = last;
                        var p1 = d.Pts[pi];
                        var p2 = d.Pts[pi + 1];
                        var p3 = d.Pts[pi + 2];
                        pi += 3;
                        Add(p3);
                        // extrema per axis: roots of the derivative's quadratic
                        for (int axis = 0; axis < 2; axis++)
                        {
                            float a0 = axis == 0 ? p0.X : p0.Y, a1 = axis == 0 ? p1.X : p1.Y, a2 = axis == 0 ? p2.X : p2.Y, a3 = axis == 0 ? p3.X : p3.Y;
                            float qa = -a0 + 3 * a1 - 3 * a2 + a3, qb = 2 * (a0 - 2 * a1 + a2), qc = a1 - a0;
                            int nt = 0;
                            if (MathF.Abs(qa) < 1e-9f)
                            {
                                if (MathF.Abs(qb) > 1e-9f)
                                    ts[nt++] = -qc / qb;
                            }
                            else
                            {
                                float disc = qb * qb - 4 * qa * qc;
                                if (disc >= 0)
                                {
                                    float sq = MathF.Sqrt(disc);
                                    ts[nt++] = (-qb + sq) / (2 * qa);
                                    ts[nt++] = (-qb - sq) / (2 * qa);
                                }
                            }
                            for (int k = 0; k < nt; k++)
                            {
                                float t = ts[k];
                                if (t <= 0 || t >= 1)
                                    continue;
                                float u = 1 - t;
                                Add(u * u * u * p0 + 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t * p3);
                            }
                        }
                        last = p3;
                        break;
                    }
                case CanvasRaster.Verb.Close:
                    break;
            }
        }
        if (x0 == float.MaxValue)
            return null;
        return (x0, y0, x1, y1);
    }

    /// <summary>Bounds of <paramref name="n"/>'s geometry in its own user space (after its own transform: no; before).</summary>
    private static (float x0, float y0, float x1, float y1)? LocalBBox(SvgNode n)
    {
        if (n.Tag is "defs" or "title" or "desc" or "metadata" or "style" or "clipPath" or "mask" or "linearGradient" or "radialGradient" or "pattern" or "symbol"
            or "#text" or "tspan" or "textPath" or "animate" or "animateMotion" or "animateTransform" or "set" or "mpath" or "script" or "marker" or "filter")
            return null;
        if (n.Get("display") == "none")
            return null;
        if (n.Tag == "use")
        {
            var target = Ref(n.Get("href"));
            if (target == null || _useDepth >= 16)
                return null;
            _useDepth++;
            try
            {
                var tb = LocalBBox(target);
                return tb == null ? null : MapBounds(Css.Affine2.Translation(Num(n.Get("x"), 0), Num(n.Get("y"), 0)) * Outer(target), tb.Value);
            }
            finally { _useDepth--; }
        }
        if (n.Tag == "text")
            return TextBBox(n);
        // [dom-layout] an image / foreignObject: its x, y, width, height
        if (n.Tag is "image" or "foreignObject")
        {
            float ix = Num(n.Get("x"), 0), iy = Num(n.Get("y"), 0), iw = Num(n.Get("width"), 0), ih = Num(n.Get("height"), 0);
            return iw > 0 && ih > 0 ? (ix, iy, ix + iw, iy + ih) : null;
        }
        if (n.Tag is "svg" or "g" or "a" or "switch")
        {
            var inner = Inner(n);
            (float, float, float, float)? acc = null;
            foreach (var k in n.Kids)
            {
                var kb = LocalBBox(k);
                if (kb == null)
                    continue;
                var m = inner * Outer(k);
                var (a, b, c, d) = MapBounds(m, kb.Value);
                acc = acc is { } r ? (MathF.Min(r.Item1, a), MathF.Min(r.Item2, b), MathF.Max(r.Item3, c), MathF.Max(r.Item4, d)) : (a, b, c, d);
            }
            return acc;
        }
        var path = Shape(n);
        return path == null ? null : TightBounds(path.Data);
    }

    private static (float x0, float y0, float x1, float y1) MapBounds(in Css.Affine2 m, (float x0, float y0, float x1, float y1) r)
    {
        var (ax, ay) = m.Map(r.x0, r.y0);
        var (bx, by) = m.Map(r.x1, r.y0);
        var (cx, cy) = m.Map(r.x0, r.y1);
        var (dx, dy) = m.Map(r.x1, r.y1);
        return (MathF.Min(MathF.Min(ax, bx), MathF.Min(cx, dx)), MathF.Min(MathF.Min(ay, by), MathF.Min(cy, dy)),
                MathF.Max(MathF.Max(ax, bx), MathF.Max(cx, dx)), MathF.Max(MathF.Max(ay, by), MathF.Max(cy, dy)));
    }

    /// <summary>The bounds of <paramref name="target"/> (an element inside the rendered <paramref name="root"/>
    /// <c>&lt;svg&gt;</c> laid out at <paramref name="w"/>×<paramref name="h"/>) in the root's content-box space.</summary>
    internal static (float x0, float y0, float x1, float y1)? ElementBounds(Element root, Element target, float w, float h, float outerScale = 1)
    {
        var chain = new List<Element>();
        Node? p = target;
        for (; p != null && !ReferenceEquals(p, root); p = p._parent)
        if (p is Element pe)
            chain.Add(pe);
        if (p == null)
            return null;
        var m = RootMatrix(NodeOf(root), w, h);
        for (int i = chain.Count - 1; i >= 1; i--)
        {
            var a = NodeOf(chain[i]);
            if (a.Get("display") == "none")
                return null;
            m = m * Outer(a) * Inner(a);
        }
        var tn = SvgDoc.FromDom(target);
        m = m * Outer(tn);
        float prevScale = TextScale;
        TextScale = ScaleOf(m) * outerScale;   // [dom-text] (text metrics at the screen size)
        (float, float, float, float)? lb;
        try
        {
            lb = LocalBBox(tn);
        }
        finally { TextScale = prevScale; }
        if (lb == null)
        {
            var (x, y) = m.Map(0, 0);
            return (x, y, x, y);
        }
        return MapBounds(m, lb.Value);
    }

    /// <summary>[dom-text] The screen scaling factor of SVG content <paramref name="target"/> (for getBBox of text): the
    /// transforms from it up to the rendered outermost &lt;svg&gt; and that box's own mapping to the viewport. 1 when not rendered.</summary>
    internal static float ScreenScaleOf(Element target)
    {
        Element? root = null;
        for (var p = target._parent as Element; p is SVGElement; p = p._parent as Element)
        if (p is SVGSVGElement)
            root = p;
        var rb = root == null ? null : Layout.Geometry.RenderedBox(root);
        if (root == null || rb == null)
            return 1;
        float cx = rb.BorderL + rb.PadL, cy = rb.BorderT + rb.PadT;
        float cw = rb.W - cx - rb.BorderR - rb.PadR, ch = rb.H - cy - rb.BorderB - rb.PadB;
        var m = RootMatrix(NodeOf(root), cw, ch);
        var chain = new List<Element>();
        for (Node? p = target._parent; p != null && !ReferenceEquals(p, root); p = p._parent)
        if (p is Element pe)
            chain.Add(pe);
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var a = NodeOf(chain[i]);
            m = m * Outer(a) * Inner(a);
        }
        m = m * Outer(SvgDoc.FromDom(target));
        return ScaleOf(Layout.Geometry.ToViewport(rb) * m);
    }

    internal static (float x0, float y0, float x1, float y1)? LocalBoxOf(SvgNode n) => LocalBBox(n);

    /// <summary>The paint bounds of a document's content (geometry + half the widest stroke + motion paths, generously) in
    /// the px space of a <paramref name="w"/>×<paramref name="h"/> viewport — what overflow: visible shows outside it.</summary>
    internal static (float x0, float y0, float x1, float y1)? PaintBounds(SvgDoc doc, float w, float h)
    {
        var root = doc.Root;
        var (prevIds, prevVp) = (_ids, _viewport);
        _ids = Index(root);
        var vb = ViewBox(root);
        _viewport = vb.HasValue ? (vb.Value.w, vb.Value.h) : (doc.Width, doc.Height);
        try
        {
            (float x0, float y0, float x1, float y1)? acc = null;
            void Add((float, float, float, float) r) => acc = acc is { } a ? (MathF.Min(a.x0, r.Item1), MathF.Min(a.y0, r.Item2), MathF.Max(a.x1, r.Item3), MathF.Max(a.y1, r.Item4)) : r;
            float maxStroke = 0;
            foreach (var k in root.Kids)
            {
                var kb = LocalBBox(k);
                if (kb != null)
                    Add(MapBounds(Outer(k), kb.Value));
                void Deep(SvgNode n, Css.Affine2 m)
                {
                    if (n.Get("stroke-width") is { } sw)
                        maxStroke = MathF.Max(maxStroke, Num(sw, 0));
                    foreach (var c in n.Kids)
                    {
                        if (c.Tag == "animateMotion")
                        {
                            foreach (var mp in c.Kids)
                                if (mp.Tag == "mpath" && Ref(mp.Get("href") ?? mp.Get("xlink:href")) is { Tag: "path" } tp && LocalBBox(tp) is { } pr)
                                    Add(MapBounds(m, pr));
                            if (c.Get("path") is { } pd && TightBounds(new CanvasPath(pd).Data) is { } pr2)
                                Add(MapBounds(m, pr2));
                        }
                        else if (c.Tag is not ("#text" or "defs"))
                            Deep(c, m * Outer(c));
                    }
                }
                Deep(k, Outer(k));
            }
            if (acc is not { } b)
                return null;
            float pad = maxStroke / 2 + 2;
            var rm = RootMatrix(root, w, h);
            var r = MapBounds(rm, (b.x0 - pad, b.y0 - pad, b.x1 + pad, b.y1 + pad));
            // + an allowance for what moves (motion paths drag their element's own size along)
            float allow = 0.02f * MathF.Max(w, h);
            return (r.x0 - allow, r.y0 - allow, r.x1 + allow, r.y1 + allow);
        }
        finally { (_ids, _viewport) = (prevIds, prevVp); }
    }

    /// <summary>getBBox(): the element's geometry bounds in its own user space.</summary>
    internal static (float x, float y, float w, float h) BBox(Element e)
    {
        float prevScale = TextScale;
        (float x0, float y0, float x1, float y1)? lb;
        TextScale = e._local == "text" ? ScreenScaleOf(e) : 1;
        try
        {
            lb = LocalBBox(SvgDoc.FromDom(e));
        }
        finally { TextScale = prevScale; }
        return lb is { } r ? (r.x0, r.y0, r.x1 - r.x0, r.y1 - r.y0) : (0, 0, 0, 0);
    }

    private static void ApplyTransform(Canvas2D c, string s)
    {
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ','))
                i++;
            int st = i;
            while (i < s.Length && char.IsLetter(s[i]))
                i++;
            string fn = s[st..i];
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                i++;
            if (i >= s.Length || s[i] != '(')
                return;
            int close = s.IndexOf(')', i);
            if (close < 0)
                return;
            var a = Nums(s[(i + 1)..close]);
            i = close + 1;
            switch (fn)
            {
                case "translate":
                    c.translate(a.Count > 0 ? a[0] : 0, a.Count > 1 ? a[1] : 0);
                    break;
                case "scale":
                    c.scale(a.Count > 0 ? a[0] : 1, a.Count > 1 ? a[1] : a.Count > 0 ? a[0] : 1);
                    break;
                case "rotate":
                    if (a.Count >= 3)
                    {
                        c.translate(a[1], a[2]);
                        c.rotate(a[0] * Math.PI / 180);
                        c.translate(-a[1], -a[2]);
                    }
                    else if (a.Count >= 1)
                        c.rotate(a[0] * Math.PI / 180);
                    break;
                case "matrix":
                    if (a.Count >= 6)
                        c.transform(a[0], a[1], a[2], a[3], a[4], a[5]);
                    break;
                case "skewX":
                    if (a.Count >= 1)
                        c.transform(1, 0, Math.Tan(a[0] * Math.PI / 180), 1, 0, 0);
                    break;
                case "skewY":
                    if (a.Count >= 1)
                        c.transform(1, Math.Tan(a[0] * Math.PI / 180), 0, 1, 0, 0);
                    break;
            }
        }
    }
}

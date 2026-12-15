using System.Globalization;
using System.Runtime.CompilerServices;
using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Paint;

// [dom-filter] SVG filter graphs on HTML elements (CSS `filter: url(#id)`): the model.
//
// A <filter> element of the document is parsed into FxNodes (one per primitive; feDropShadow expands into four) by
// FilterGraph, which re-reads it only when the element's subtree changed (SVGElement._svgVersion): parameters are re-parsed
// in place without allocating, the node list is rebuilt only when the structure (primitives, wiring, modes) changes.
// FilterChain is the element's whole `filter` list (url() stages and CSS functions) as one combined graph with its device
// geometry; FilterGpu plans it into fused GPU passes and runs it on the element's composited layer.

/// <summary>[dom-filter] A filter primitive kind (after expansion: feDropShadow = Blur → Offset → Tint → Merge).</summary>
internal enum FxKind : byte
{
    Flood, Image, Tile, Offset, ColorMatrix, ComponentTransfer, Composite, Blend, Merge, Displacement, Turbulence,
    Blur, Morphology, Convolve, DiffuseLighting, SpecularLighting,
    /// <summary>A colour times the input's alpha (feDropShadow's shadow, SourceAlpha of a later chain stage).</summary>
    Tint,
    /// <summary>Colour-space conversion / crop inserted by the planner or the chain (identity when the spaces agree).</summary>
    Convert,
    /// <summary>Transparent black (an invalid primitive).</summary>
    Empty,
}

/// <summary>[dom-filter] One filter primitive: wiring, colour space, subregion attributes and parameters in primitive units.</summary>
internal sealed class FxNode
{
    public const int Src = -1, SrcAlpha = -2, None = -3;
    public FxKind Kind;
    /// <summary>The primitive element (null for nodes made by the parser's expansions and by CSS filter functions).</summary>
    public Element? El;
    /// <summary>Inputs: a node index of the same graph, <see cref="Src"/>, <see cref="SrcAlpha"/> or <see cref="None"/>.</summary>
    public int In1 = Src, In2 = None;
    public int[] Ins = Array.Empty<int>();
    /// <summary>color-interpolation-filters: linearRGB.</summary>
    public bool Linear;
    /// <summary>A CSS filter function stage: no subregion (the whole layer), lengths in CSS px.</summary>
    public bool Css;
    // primitive subregion: value + unit (0 = unspecified, 1 = number, 2 = percentage)
    public float RX, RY, RW, RH;
    public byte UX, UY, UW, UH;
    /// <summary>Parameters in primitive units (layout per kind: see FilterGraph.ParseParams).</summary>
    public readonly float[] P = new float[24];
    public int Mode, Mode2, Mode3;
    // feImage
    public string? Href;
    public ImageResource? Img;
    public int AlignX = 1, AlignY = 1;   // 0 min, 1 mid, 2 max
    public bool Slice, NoAspect;
    internal List<(string href, ImageResource img)>? ImgCache;
    // feComponentTransfer: 256 × RGBA lookup table (Blink's tables; identity for the channels without a function)
    public byte[]? Lut;
    public int LutVersion;
    // feConvolveMatrix kernel (orderX × orderY)
    public float[]? Kernel;
    // parse caches (raw attribute strings of colours / hrefs: re-parsed only when they change)
    internal string? RawColor, RawStyle, RawOpacity;
}

/// <summary>[dom-filter] A parsed SVG <c>&lt;filter&gt;</c> element, synchronised with the DOM on use.</summary>
internal sealed class FilterGraph
{
    private static readonly ConditionalWeakTable<Element, FilterGraph> _graphs = new();
    public static FilterGraph For(Element filter) => _graphs.GetValue(filter, static f => new FilterGraph(f));

    public readonly Element Filter;
    private int _ver = int.MinValue;
    /// <summary>Bumped whenever anything in the filter changed (parameters re-read).</summary>
    public int ParamVersion;
    /// <summary>Bumped when the node list was rebuilt (primitives, wiring or modes changed).</summary>
    public int StructVersion;
    /// <summary>Bumped when the filter region attributes changed (the layer rect depends on them).</summary>
    public int RegionVersion;
    private long _structHash = long.MinValue, _regionHash = long.MinValue;
    public FxNode[] Nodes = Array.Empty<FxNode>();
    /// <summary>The output node (−1: no primitives: the element renders as transparent black).</summary>
    public int Last = -1;
    public bool ObbRegion = true, ObbPrimitives;
    public float FX, FY, FW, FH;
    public byte UFX, UFY, UFW, UFH;
    private Dictionary<string, int>? _names;

    private FilterGraph(Element filter)
    {
        Filter = filter;
    }

    /// <summary>Bring the model up to date with the element (cheap when nothing changed: one version compare).</summary>
    public void Sync()
    {
        int v = Filter is SVGElement s ? s._svgVersion : 0;
        if (v == _ver)
            return;
        _ver = v;
        long rh = RegionHash();
        if (rh != _regionHash)
        {
            _regionHash = rh;
            RegionVersion++;
            ParseRegion();
        }
        long sh = StructHash();
        if (sh != _structHash)
        {
            _structHash = sh;
            StructVersion++;
            BuildStructure();
        }
        for (int i = 0; i < Nodes.Length; i++)
            ParseParams(Nodes[i]);
        ParamVersion++;
    }

    // ── structure ────────────────────────────────────────────────────────────────

    internal static bool IsPrimitive(string tag) => tag is "feBlend" or "feColorMatrix" or "feComponentTransfer" or "feComposite" or "feConvolveMatrix"
        or "feDiffuseLighting" or "feDisplacementMap" or "feDropShadow" or "feFlood" or "feGaussianBlur" or "feImage" or "feMerge" or "feMorphology"
        or "feOffset" or "feSpecularLighting" or "feTile" or "feTurbulence";

    private long RegionHash()
    {
        long h = 17;
        h = Mix(h, A(Filter, "filterUnits"));
        h = Mix(h, A(Filter, "primitiveUnits"));
        h = Mix(h, A(Filter, "x"));
        h = Mix(h, A(Filter, "y"));
        h = Mix(h, A(Filter, "width"));
        h = Mix(h, A(Filter, "height"));
        return h;
    }

    private long StructHash()
    {
        long h = 31;
        h = Mix(h, Cif(Filter));
        for (var c = Filter._first; c != null; c = c._next)
        {
            if (c is not Element e || !IsPrimitive(e._local))
                continue;
            h = Mix(h, e._local);
            h = Mix(h, A(e, "in"));
            h = Mix(h, A(e, "in2"));
            h = Mix(h, A(e, "result"));
            h = Mix(h, A(e, "color-interpolation-filters"));
            h = Mix(h, StyleValue(e, "color-interpolation-filters"));
            switch (e._local)
            {
                case "feBlend":
                    h = Mix(h, A(e, "mode"));
                    break;
                case "feComposite":
                case "feMorphology":
                    h = Mix(h, A(e, "operator"));
                    break;
                case "feColorMatrix":
                    h = Mix(h, A(e, "type"));
                    break;
                case "feDisplacementMap":
                    h = Mix(h, A(e, "xChannelSelector"));
                    h = Mix(h, A(e, "yChannelSelector"));
                    break;
                case "feTurbulence":
                    h = Mix(h, A(e, "type"));
                    h = Mix(h, A(e, "stitchTiles"));
                    break;
                case "feConvolveMatrix":
                    h = Mix(h, A(e, "edgeMode"));
                    h = Mix(h, A(e, "preserveAlpha"));
                    break;
                case "feImage":
                    h = Mix(h, Href(e) == null ? "-" : "+");
                    break;
                case "feMerge":
                    for (var m = e._first; m != null; m = m._next)
                        if (m is Element me && me._local == "feMergeNode")
                            h = Mix(h, A(me, "in") ?? "∅");
                    break;
                case "feComponentTransfer":
                    for (var f = e._first; f != null; f = f._next)
                        if (f is Element fe && fe._local is "feFuncR" or "feFuncG" or "feFuncB" or "feFuncA")
                        {
                            h = Mix(h, fe._local);
                            h = Mix(h, A(fe, "type"));
                        }
                    break;
                case "feDiffuseLighting":
                case "feSpecularLighting":
                    h = Mix(h, LightOf(e)?._local);
                    break;
            }
        }
        return h;
    }

    private static long Mix(long h, string? s) => unchecked(h * 1000003 + (s == null ? 7 : string.GetHashCode(s.AsSpan()) + s.Length));

    private void ParseRegion()
    {
        ObbRegion = A(Filter, "filterUnits") != "userSpaceOnUse";
        ObbPrimitives = A(Filter, "primitiveUnits") == "objectBoundingBox";
        (FX, UFX) = Len(A(Filter, "x"));
        (FY, UFY) = Len(A(Filter, "y"));
        (FW, UFW) = Len(A(Filter, "width"));
        (FH, UFH) = Len(A(Filter, "height"));
    }

    private void BuildStructure()
    {
        var list = new List<FxNode>();
        _names ??= new Dictionary<string, int>(StringComparer.Ordinal);
        _names.Clear();
        int last = -1;
        bool filterLinear = !EqualsI(Cif(Filter), "sRGB");
        int Input(string? name)
        {
            if (name is "SourceGraphic")
                return FxNode.Src;
            if (name is "SourceAlpha")
                return FxNode.SrcAlpha;
            if (name != null && _names!.TryGetValue(name, out int k))
                return k;
            return last >= 0 ? last : FxNode.Src;
        }
        for (var c = Filter._first; c != null; c = c._next)
        {
            if (c is not Element e || !IsPrimitive(e._local))
                continue;
            string? cif = A(e, "color-interpolation-filters") ?? StyleValue(e, "color-interpolation-filters");
            bool linear = cif == null || EqualsI(cif, "auto") || EqualsI(cif, "inherit") ? filterLinear : !EqualsI(cif, "sRGB");
            var n = new FxNode { El = e, Linear = linear, In1 = Input(A(e, "in")) };
            switch (e._local)
            {
                case "feFlood":
                    n.Kind = FxKind.Flood;
                    break;
                case "feImage":
                    n.Kind = FxKind.Image;
                    break;
                case "feTile":
                    n.Kind = FxKind.Tile;
                    break;
                case "feOffset":
                    n.Kind = FxKind.Offset;
                    break;
                case "feColorMatrix":
                    n.Kind = FxKind.ColorMatrix;
                    n.Mode = A(e, "type") switch
                    {
                        "saturate" => 1,
                        "hueRotate" => 2,
                        "luminanceToAlpha" => 3,
                        _ => 0
                    };
                    break;
                case "feComponentTransfer":
                    n.Kind = FxKind.ComponentTransfer;
                    break;
                case "feComposite":
                    n.Kind = FxKind.Composite;
                    n.In2 = Input(A(e, "in2"));
                    n.Mode = A(e, "operator") switch
                    {
                        "in" => 1,
                        "out" => 2,
                        "atop" => 3,
                        "xor" => 4,
                        "arithmetic" => 5,
                        "lighter" => 6,
                        _ => 0
                    };
                    break;
                case "feBlend":
                    n.Kind = FxKind.Blend;
                    n.In2 = Input(A(e, "in2"));
                    n.Mode = BlendModes.Of(A(e, "mode") ?? "normal");
                    if (n.Mode == 16 || n.Mode == 17)
                        n.Mode = 0;   // (plus-lighter / plus-darker are not feBlend modes)
                    break;
                case "feMerge":
                    {
                        n.Kind = FxKind.Merge;
                        var ins = new List<int>();
                        for (var m = e._first; m != null; m = m._next)
                            if (m is Element me && me._local == "feMergeNode")
                                ins.Add(Input(A(me, "in")));
                        n.Ins = ins.ToArray();
                        break;
                    }
                case "feDisplacementMap":
                    n.Kind = FxKind.Displacement;
                    n.In2 = Input(A(e, "in2"));
                    n.Mode = Channel(A(e, "xChannelSelector"));
                    n.Mode2 = Channel(A(e, "yChannelSelector"));
                    break;
                case "feTurbulence":
                    n.Kind = FxKind.Turbulence;
                    n.Mode = A(e, "type") == "fractalNoise" ? 1 : 0;
                    n.Mode2 = A(e, "stitchTiles") == "stitch" ? 1 : 0;
                    break;
                case "feGaussianBlur":
                    n.Kind = FxKind.Blur;
                    break;
                case "feMorphology":
                    n.Kind = FxKind.Morphology;
                    n.Mode = A(e, "operator") == "dilate" ? 1 : 0;
                    break;
                case "feConvolveMatrix":
                    n.Kind = FxKind.Convolve;
                    n.Mode = A(e, "edgeMode") switch
                    {
                        "wrap" => 1,
                        "none" => 2,
                        _ => 0
                    };
                    n.Mode2 = A(e, "preserveAlpha") == "true" ? 1 : 0;
                    break;
                case "feDiffuseLighting":
                case "feSpecularLighting":
                    n.Kind = e._local == "feDiffuseLighting" ? FxKind.DiffuseLighting : FxKind.SpecularLighting;
                    n.Mode = LightOf(e)?._local switch
                    {
                        "feDistantLight" => 0,
                        "fePointLight" => 1,
                        "feSpotLight" => 2,
                        _ => 3
                    };
                    break;
                case "feDropShadow":
                    {
                        // shadow = flood colour × the blurred, offset alpha of the input, under the input (Blink's FEDropShadow)
                        int input = n.In1;
                        var blur = new FxNode { Kind = FxKind.Blur, El = e, Linear = linear, In1 = input, Mode3 = 1 };
                        list.Add(blur);
                        var off = new FxNode { Kind = FxKind.Offset, El = e, Linear = linear, In1 = list.Count - 1, Mode3 = 2 };
                        list.Add(off);
                        var tint = new FxNode { Kind = FxKind.Tint, El = e, Linear = linear, In1 = list.Count - 1, Mode3 = 3 };
                        list.Add(tint);
                        n.Kind = FxKind.Merge;
                        n.Mode3 = 4;
                        n.Ins = new[] { list.Count - 1, input };
                        break;
                    }
            }
            list.Add(n);
            last = list.Count - 1;
            if (A(e, "result") is { Length: > 0 } r)
                _names[r] = last;
        }
        Nodes = list.ToArray();
        Last = last;
    }

    private static int Channel(string? s) => s switch { "R" => 0, "G" => 1, "B" => 2, _ => 3 };

    internal static Element? LightOf(Element e)
    {
        for (var c = e._first; c != null; c = c._next)
            if (c is Element le && le._local is "feDistantLight" or "fePointLight" or "feSpotLight")
                return le;
        return null;
    }

    // ── parameters (no allocation unless a colour / image / table changed) ─────────

    private void ParseParams(FxNode n)
    {
        var e = n.El;
        if (e == null)
            return;
        var p = n.P;
        if (n.Mode3 == 0)
        {
            (n.RX, n.UX) = Len(A(e, "x"));
            (n.RY, n.UY) = Len(A(e, "y"));
            (n.RW, n.UW) = Len(A(e, "width"));
            (n.RH, n.UH) = Len(A(e, "height"));
        }
        else
        {
            // drop-shadow parts: the subregion belongs to the merge (the last part); the others default
            n.UX = n.UY = n.UW = n.UH = 0;
            if (n.Mode3 == 4)
            {
                (n.RX, n.UX) = Len(A(e, "x"));
                (n.RY, n.UY) = Len(A(e, "y"));
                (n.RW, n.UW) = Len(A(e, "width"));
                (n.RH, n.UH) = Len(A(e, "height"));
            }
        }
        Span<float> v = stackalloc float[20];
        switch (n.Kind)
        {
            case FxKind.Flood:
                FloodColor(n, e, "flood-color", "flood-opacity");
                break;
            case FxKind.Tint:
                FloodColor(n, e, "flood-color", "flood-opacity");
                break;
            case FxKind.Image:
                ParseImage(n, e);
                break;
            case FxKind.Offset:
                if (n.Mode3 == 2)
                {
                    p[0] = Num(A(e, "dx"), 2);
                    p[1] = Num(A(e, "dy"), 2);
                }
                else
                {
                    p[0] = Num(A(e, "dx"), 0);
                    p[1] = Num(A(e, "dy"), 0);
                }
                break;
            case FxKind.Blur:
                {
                    int k = Nums(A(e, "stdDeviation"), v);
                    float def = n.Mode3 == 1 ? 2 : 0;
                    p[0] = k > 0 ? v[0] : def;
                    p[1] = k > 1 ? v[1] : p[0];
                    if (k < 0)
                        p[0] = p[1] = -1;
                    break;
                }
            case FxKind.ColorMatrix:
                ColorMatrix(n, A(e, "values"), v);
                break;
            case FxKind.ComponentTransfer:
                ComponentTransfer(n, e);
                break;
            case FxKind.Composite:
                p[0] = Num(A(e, "k1"), 0);
                p[1] = Num(A(e, "k2"), 0);
                p[2] = Num(A(e, "k3"), 0);
                p[3] = Num(A(e, "k4"), 0);
                break;
            case FxKind.Displacement:
                p[0] = Num(A(e, "scale"), 0);
                break;
            case FxKind.Turbulence:
                {
                    int k = Nums(A(e, "baseFrequency"), v);
                    p[0] = k > 0 ? v[0] : 0;
                    p[1] = k > 1 ? v[1] : p[0];
                    p[2] = Num(A(e, "numOctaves"), 1);
                    p[3] = Num(A(e, "seed"), 0);
                    break;
                }
            case FxKind.Morphology:
                {
                    int k = Nums(A(e, "radius"), v);
                    p[0] = k > 0 ? v[0] : 0;
                    p[1] = k > 1 ? v[1] : p[0];
                    break;
                }
            case FxKind.Convolve:
                Convolve(n, e, v);
                break;
            case FxKind.DiffuseLighting:
            case FxKind.SpecularLighting:
                Lighting(n, e);
                break;
        }
    }

    private static void FloodColor(FxNode n, Element e, string colorAttr, string opacityAttr)
    {
        string? style = A(e, "style");
        string? col = A(e, colorAttr), op = A(e, opacityAttr);
        if (ReferenceEquals(col, n.RawColor) && ReferenceEquals(style, n.RawStyle) && ReferenceEquals(op, n.RawOpacity) && n.P[7] == 1)
            return;
        n.RawColor = col;
        n.RawStyle = style;
        n.RawOpacity = op;
        n.P[7] = 1;
        if (style != null)
        {
            col = StyleValue(e, colorAttr) ?? col;
            op = StyleValue(e, opacityAttr) ?? op;
        }
        if (col == "currentColor" || col == "currentcolor")
            col = e._st?.Style.Color.ToString() ?? "black";
        if (!CssColor.TryParse(col ?? "black", out var cc))
            cc = CssColor.Black;
        float a = Math.Clamp(cc.A * Math.Clamp(NumOrPct(op, 1), 0, 1), 0, 1);
        n.P[0] = cc.R / 255f;
        n.P[1] = cc.G / 255f;
        n.P[2] = cc.B / 255f;
        n.P[3] = a;
    }

    private static void ParseImage(FxNode n, Element e)
    {
        string? href = Href(e);
        if (!ReferenceEquals(href, n.Href))
        {
            n.Href = href;
            n.Img = null;
            if (href != null && !href.StartsWith('#'))
            {
                n.ImgCache ??= new();
                foreach (var (h, img) in n.ImgCache)
                if (ReferenceEquals(h, href))
                {
                    n.Img = img;
                    break;
                }
                if (n.Img == null)
                    foreach (var (h, img) in n.ImgCache)
                    if (h == href)
                    {
                        n.Img = img;
                        break;
                    }
                if (n.Img == null)
                {
                    n.Img = ImageRegistry.Resolve(href, e.ownerDocument);
                    if (n.ImgCache.Count >= 32)
                        n.ImgCache.RemoveAt(0);
                    n.ImgCache.Add((href, n.Img));
                }
            }
        }
        // preserveAspectRatio: [defer] <align> [meet | slice]
        string par = A(e, "preserveAspectRatio") ?? "xMidYMid meet";
        var s = par.AsSpan().Trim();
        if (s.StartsWith("defer"))
            s = s[5..].TrimStart();
        n.NoAspect = s.StartsWith("none");
        n.AlignX = s.StartsWith("xMin") ? 0 : s.StartsWith("xMax") ? 2 : 1;
        n.AlignY = s.Length >= 8 && s[4..8].SequenceEqual("YMin") ? 0 : s.Length >= 8 && s[4..8].SequenceEqual("YMax") ? 2 : 1;
        n.Slice = s.EndsWith("slice");
    }

    internal static string? Href(Element e) => A(e, "href") ?? A(e, "xlink:href");

    private static void ColorMatrix(FxNode n, string? values, Span<float> v)
    {
        var m = n.P;
        int k = Nums(values, v);
        void Set(ReadOnlySpan<float> src)
        {
            for (int i = 0; i < 20; i++)
                m[i] = src[i];
        }
        switch (n.Mode)
        {
            case 1:
                {
                    float s = k >= 1 ? v[0] : 1;
                    Set(stackalloc float[] { .213f + .787f * s, .715f - .715f * s, .072f - .072f * s, 0, 0,  .213f - .213f * s, .715f + .285f * s, .072f - .072f * s, 0, 0,
                                         .213f - .213f * s, .715f - .715f * s, .072f + .928f * s, 0, 0,  0, 0, 0, 1, 0 });
                    break;
                }
            case 2:
                {
                    float a = (k >= 1 ? v[0] : 0) * MathF.PI / 180, cs = MathF.Cos(a), sn = MathF.Sin(a);
                    Set(stackalloc float[] { .213f + cs * .787f - sn * .213f, .715f - cs * .715f - sn * .715f, .072f - cs * .072f + sn * .928f, 0, 0,
                                         .213f - cs * .213f + sn * .143f, .715f + cs * .285f + sn * .140f, .072f - cs * .072f - sn * .283f, 0, 0,
                                         .213f - cs * .213f - sn * .787f, .715f - cs * .715f + sn * .715f, .072f + cs * .928f + sn * .072f, 0, 0,  0, 0, 0, 1, 0 });
                    break;
                }
            case 3:
                Set(stackalloc float[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .2125f, .7154f, .0721f, 0, 0 });
                break;
            default:
                if (k == 20)
                    Set(v[..20]);
                else
                    Set(stackalloc float[] { 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0 });
                break;
        }
    }

    /// <summary>feComponentTransfer as Blink builds it: one 256-entry table per channel (8-bit unpremultiplied values,
    /// truncated like Blink's static_cast).</summary>
    private static void ComponentTransfer(FxNode n, Element e)
    {
        n.Lut ??= new byte[256 * 4];
        var lut = n.Lut;
        for (int i = 0; i < 256; i++)
        {
            lut[i * 4] = lut[i * 4 + 1] = lut[i * 4 + 2] = lut[i * 4 + 3] = (byte)i;
        }
        int mask = 0;
        Span<float> tv = stackalloc float[256];
        for (var f = e._first; f != null; f = f._next)
        {
            if (f is not Element fe)
                continue;
            int ch = fe._local switch
            {
                "feFuncR" => 0,
                "feFuncG" => 1,
                "feFuncB" => 2,
                "feFuncA" => 3,
                _ => -1
            };
            if (ch < 0)
                continue;
            string type = A(fe, "type") ?? "identity";
            int nt = Nums(A(fe, "tableValues"), tv);
            if (nt < 0)
                nt = 0;
            float slope = Num(A(fe, "slope"), 1), intercept = Num(A(fe, "intercept"), 0);
            float amp = Num(A(fe, "amplitude"), 1), exp = Num(A(fe, "exponent"), 1), off = Num(A(fe, "offset"), 0);
            bool any = true;
            for (int i = 0; i < 256; i++)
            {
                double val;
                switch (type)
                {
                    case "table":
                        if (nt < 1)
                        {
                            any = false;
                            val = i;
                            break;
                        }
                        {
                            double c = i / 255.0;
                            int k = (int)(c * (nt - 1));
                            double v1 = tv[k], v2 = tv[Math.Min(k + 1, nt - 1)];
                            val = 255.0 * (v1 + (c * (nt - 1) - k) * (v2 - v1));
                        }
                        break;
                    case "discrete":
                        if (nt < 1)
                        {
                            any = false;
                            val = i;
                            break;
                        }
                        {
                            int k = Math.Min((int)(i * nt / 255.0), nt - 1);
                            val = 255.0 * tv[k];
                        }
                        break;
                    case "linear":
                        val = slope * i + 255.0 * intercept;
                        break;
                    case "gamma":
                        val = 255.0 * (amp * Math.Pow(i / 255.0, exp) + off);
                        break;
                    default:
                        any = false;
                        val = i;
                        break;
                }
                lut[i * 4 + ch] = (byte)Math.Clamp(val, 0, 255);
            }
            if (any)
                mask |= 1 << ch;
        }
        n.Mode = mask;
        n.LutVersion++;
    }

    private static void Convolve(FxNode n, Element e, Span<float> v)
    {
        var p = n.P;
        int k = Nums(A(e, "order"), v);
        int ox = k >= 1 ? (int)v[0] : 3, oy = k >= 2 ? (int)v[1] : ox;
        bool ok = k >= 0 && ox >= 1 && oy >= 1 && ox * oy <= 256 && (k < 1 || v[0] == ox) && (k < 2 || v[1] == oy);
        Span<float> km = stackalloc float[257];
        int nk = Nums(A(e, "kernelMatrix"), km);
        if (nk != ox * oy)
            ok = false;
        if (ok)
        {
            if (n.Kernel == null || n.Kernel.Length < 256)
                n.Kernel = new float[256];
            for (int i = 0; i < nk; i++)
                n.Kernel[i] = km[i];
        }
        float sum = 0;
        for (int i = 0; i < Math.Max(0, nk); i++)
            sum += km[i];
        string? dv = A(e, "divisor");
        float divisor = dv != null ? Num(dv, 0) : (sum == 0 ? 1 : sum);
        if (divisor == 0)
            ok = false;
        int tx = A(e, "targetX") is { } txs ? (int)Num(txs, -1) : ox / 2, ty = A(e, "targetY") is { } tys ? (int)Num(tys, -1) : oy / 2;
        if (tx < 0 || tx >= ox || ty < 0 || ty >= oy)
            ok = false;
        p[0] = ox;
        p[1] = oy;
        p[2] = divisor;
        p[3] = Num(A(e, "bias"), 0);
        p[4] = tx;
        p[5] = ty;
        p[6] = ok ? 1 : 0;
    }

    private static void Lighting(FxNode n, Element e)
    {
        var p = n.P;
        bool spec = n.Kind == FxKind.SpecularLighting;
        p[0] = Num(A(e, "surfaceScale"), 1);
        p[1] = Num(A(e, spec ? "specularConstant" : "diffuseConstant"), 1);
        p[2] = spec ? Math.Clamp(Num(A(e, "specularExponent"), 1), 1, 128) : 1;
        // lighting-color (P3..P5 rgb 0..1)
        string? style = A(e, "style");
        string? col = A(e, "lighting-color");
        if (!ReferenceEquals(col, n.RawColor) || !ReferenceEquals(style, n.RawStyle) || p[23] != 1)
        {
            n.RawColor = col;
            n.RawStyle = style;
            p[23] = 1;
            if (style != null)
                col = StyleValue(e, "lighting-color") ?? col;
            if (col == "currentColor" || col == "currentcolor")
                col = e._st?.Style.Color.ToString() ?? "white";
            if (!CssColor.TryParse(col ?? "white", out var cc))
                cc = new CssColor(255, 255, 255, 1);
            p[3] = cc.R / 255f;
            p[4] = cc.G / 255f;
            p[5] = cc.B / 255f;
        }
        var l = LightOf(e);
        for (int i = 6; i < 16; i++)
            p[i] = 0;
        if (l == null)
            return;
        switch (l._local)
        {
            case "feDistantLight":
                p[6] = Num(A(l, "azimuth"), 0);
                p[7] = Num(A(l, "elevation"), 0);
                break;
            case "fePointLight":
                p[6] = Num(A(l, "x"), 0);
                p[7] = Num(A(l, "y"), 0);
                p[8] = Num(A(l, "z"), 0);
                break;
            case "feSpotLight":
                p[6] = Num(A(l, "x"), 0);
                p[7] = Num(A(l, "y"), 0);
                p[8] = Num(A(l, "z"), 0);
                p[9] = Num(A(l, "pointsAtX"), 0);
                p[10] = Num(A(l, "pointsAtY"), 0);
                p[11] = Num(A(l, "pointsAtZ"), 0);
                p[12] = Num(A(l, "specularExponent"), 1);
                p[13] = A(l, "limitingConeAngle") is { } lca ? Num(lca, float.NaN) : float.NaN;
                break;
        }
    }

    // ── attribute helpers (allocation-free) ───────────────────────────────────────

    /// <summary>An attribute's value (no CSSOM sync: filter attributes are plain attributes).</summary>
    internal static string? A(Element e, string name)
    {
        var a = e._attrs;
        for (int i = 0; i < a.Count; i++)
        if (a[i].name == name)
            return a[i].value;
        return null;
    }

    private static string? Cif(Element e)
    {
        for (Node? n = e; n is Element el; n = n._parent)
        {
            var v = A(el, "color-interpolation-filters") ?? StyleValue(el, "color-interpolation-filters");
            if (v != null && !EqualsI(v, "inherit"))
                return v;
            if (el._local == "svg")
                break;
        }
        return null;
    }

    /// <summary>A property declared in the element's style attribute (presentation properties the CSS engine does not
    /// compute: flood-color, lighting-color, color-interpolation-filters).</summary>
    internal static string? StyleValue(Element e, string prop)
    {
        string? s = A(e, "style");
        if (s == null)
            return null;
        int i = s.IndexOf(prop, StringComparison.OrdinalIgnoreCase);
        while (i >= 0)
        {
            bool start = i == 0 || s[i - 1] is ';' or ' ' or '\t' or '\n';
            int j = i + prop.Length;
            while (j < s.Length && char.IsWhiteSpace(s[j]))
                j++;
            if (start && j < s.Length && s[j] == ':')
            {
                int end = s.IndexOf(';', j + 1);
                if (end < 0)
                    end = s.Length;
                return s.AsSpan(j + 1, end - j - 1).Trim().ToString();
            }
            i = s.IndexOf(prop, i + 1, StringComparison.OrdinalIgnoreCase);
        }
        return null;
    }

    private static bool EqualsI(string? a, string b) => a != null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    internal static float Num(string? s, float def)
    {
        if (s == null)
            return def;
        var t = s.AsSpan().Trim();
        if (t.EndsWith("px"))
            t = t[..^2];
        return float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && float.IsFinite(v) ? v : def;
    }

    private static float NumOrPct(string? s, float def)
    {
        if (s == null)
            return def;
        var t = s.AsSpan().Trim();
        if (t.EndsWith("%"))
            return float.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p / 100 : def;
        return float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
    }

    /// <summary>A length attribute: (value, unit) with unit 0 = absent / invalid, 1 = number, 2 = percentage (value as a
    /// fraction).</summary>
    internal static (float v, byte unit) Len(string? s)
    {
        if (s == null)
            return (0, 0);
        var t = s.AsSpan().Trim();
        if (t.EndsWith("%"))
            return float.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? (p / 100, (byte)2) : (0, (byte)0);
        if (t.EndsWith("px"))
            t = t[..^2];
        return float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (v, (byte)1) : (0, (byte)0);
    }

    /// <summary>Numbers separated by white space and / or commas into <paramref name="dst"/>; the count, or −1 when the list
    /// has garbage (or more numbers than fit).</summary>
    internal static int Nums(string? s, Span<float> dst)
    {
        if (s == null)
            return 0;
        int n = 0, i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ','))
                i++;
            if (i >= s.Length)
                break;
            int st = i;
            if (s[i] is '-' or '+')
                i++;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.'))
                i++;
            if (i < s.Length && s[i] is 'e' or 'E')
            {
                i++;
                if (i < s.Length && s[i] is '-' or '+')
                    i++;
                while (i < s.Length && char.IsDigit(s[i]))
                    i++;
            }
            if (i == st || !float.TryParse(s.AsSpan(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                return -1;
            if (n >= dst.Length)
                return -1;
            dst[n++] = v;
        }
        return n;
    }
}

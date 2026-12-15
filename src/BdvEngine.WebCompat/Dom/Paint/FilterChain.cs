using System.Runtime.CompilerServices;
using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// [dom-filter] An element's whole <c>filter</c> list when it references an SVG filter (<c>url(#warp) blur(2px)</c>): every
/// stage in order — the referenced <c>&lt;filter&gt;</c> graphs and the CSS filter functions — combined into one graph whose
/// SourceGraphic is the element's composited layer. Kept per layout box and reused while the list, the referenced
/// elements and the geometry are unchanged (the parameters live in the shared <see cref="FxNode"/>s of the graphs, so an
/// attribute animation changes no chain). A url() that does not name a <c>&lt;filter&gt;</c> makes Chrome ignore the whole
/// list: <see cref="For"/> then returns null and the element renders unfiltered.
/// </summary>
internal sealed class FilterChain
{
    private static readonly ConditionalWeakTable<LayoutBox, FilterChain> _byBox = new();

    // ── the stages ──
    public FilterFn[] Fns = Array.Empty<FilterFn>();
    public FilterGraph?[] Graphs = Array.Empty<FilterGraph?>();
    private int[] _structVers = Array.Empty<int>();

    // ── geometry (device px): the reference box (the border box, snapped like its background) and the user → device scale ──
    public float RefX, RefY, RefW, RefH, S, Bw, Bh;
    /// <summary>The bounds of what the element paints (device px, whole pixels): SourceGraphic's image bounds — where
    /// Skia's edge modes and lighting kernels see the image end (inside the filter region).</summary>
    public float SrcX0, SrcY0, SrcX1, SrcY1;
    /// <summary>The objectBoundingBox reference box (device px): Blink's filter reference box of an HTML element — its visual
    /// overflow (border box ∪ box shadows ∪ descendants' overflow, clipped by its own overflow clip), outlines excluded. The
    /// user space origin stays the border box's top-left (<see cref="RefX"/>, <see cref="RefY"/>).</summary>
    public float ObbX, ObbY, ObbW, ObbH;

    /// <summary>Set SourceGraphic's content bounds and the objectBoundingBox reference box (the painter, each time it paints
    /// the layer).</summary>
    public void SetSourceBounds(float x0, float y0, float x1, float y1, float ox0, float oy0, float ox1, float oy1)
    {
        x0 = MathF.Floor(x0 + 1e-3f);
        y0 = MathF.Floor(y0 + 1e-3f);
        x1 = MathF.Ceiling(x1 - 1e-3f);
        y1 = MathF.Ceiling(y1 - 1e-3f);
        if (x0 == SrcX0 && y0 == SrcY0 && x1 == SrcX1 && y1 == SrcY1 && ox0 == ObbX && oy0 == ObbY && ox1 - ox0 == ObbW && oy1 - oy0 == ObbH)
            return;
        SrcX0 = x0;
        SrcY0 = y0;
        SrcX1 = x1;
        SrcY1 = y1;
        ObbX = ox0;
        ObbY = oy0;
        ObbW = ox1 - ox0;
        ObbH = oy1 - oy0;
        Version = ++_versions;
    }

    /// <summary>Bumped whenever the stages, the geometry or the combined structure changed.</summary>
    public int Version;
    private static int _versions;

    // ── the combined graph ──
    internal FxNode[] N = Array.Empty<FxNode>();
    internal int[] In1 = Array.Empty<int>(), In2 = Array.Empty<int>();
    internal int[][] Ins = Array.Empty<int[]>();
    /// <summary>Per node: its stage, and which of its inputs were the stage's standard inputs (bit 0 = in, 1 = in2, 2 = any merge input).</summary>
    internal int[] StageOf = Array.Empty<int>();
    internal byte[] Std = Array.Empty<byte>();
    internal int Count, Out;
    /// <summary>The combined structure (the plan cache key).</summary>
    internal string Key = "";
    internal FilterPlan? Plan;
    /// <summary>Per node: the device subregion (x0, y0, x1, y1); per stage: the filter region.</summary>
    internal float[] Reg = Array.Empty<float>();
    /// <summary>Per node: the subregion clipped to its stage's filter region — where its result can be non-transparent (Skia
    /// crops every primitive to it; the unclipped <see cref="Reg"/> places feImage and sets feTile's period).</summary>
    internal float[] RegC = Array.Empty<float>();
    internal float[] StageReg = Array.Empty<float>();
    private readonly List<FxNode> _synthetic = new();
    private CColor _current;
    private bool _dirty = true;

    /// <summary>The chain for <paramref name="b"/>'s <paramref name="list"/>, or null when the list must be ignored (a url()
    /// that does not name a filter element). The box is registered so a later change of the referenced elements (added,
    /// removed, their region attributes) repaints it.</summary>
    public static FilterChain? For(LayoutBox b, FilterFn[] list, float refX, float refY, float refW, float refH, float s)
    {
        var doc = b.Element?.ownerDocument;
        int urls = 0;
        foreach (var f in list)
        if (f.Kind == FilterKind.Url)
            urls++;
        var ids = new string?[urls];
        var els = new Element?[urls];
        bool any = false;
        int k = 0;
        foreach (var f in list)
        {
            if (f.Kind != FilterKind.Url)
            {
                any = true;
                continue;
            }
            var el = Resolve(doc, f.Url, out ids[k]);
            els[k++] = el;
            // (Chrome: a url() that names no <filter>, or an empty one, is skipped; the rest of the list still applies)
            if (el != null)
                any = true;
        }
        Track(b, ids, els);
        if (!any)
            return null;
        var chain = _byBox.GetValue(b, static _ => new FilterChain());
        bool same = chain.Fns.Length == list.Length && chain.Graphs.Length == list.Length && chain._current == b.Style.Color;
        if (same)
            for (int i = 0, u = 0; i < list.Length; i++)
            {
                var f = list[i];
                if (!SameFn(f, chain.Fns[i]))
                {
                    same = false;
                    break;
                }
                if (f.Kind == FilterKind.Url && !ReferenceEquals(chain.Graphs[i]?.Filter, els[u++]))
                {
                    same = false;
                    break;
                }
            }
        if (!same)
        {
            chain._current = b.Style.Color;
            chain.Fns = list;
            chain.Graphs = new FilterGraph?[list.Length];
            chain._structVers = new int[list.Length];
            for (int i = 0, u = 0; i < list.Length; i++)
            {
                if (list[i].Kind != FilterKind.Url)
                    continue;
                var el = els[u++];
                chain.Graphs[i] = el != null ? FilterGraph.For(el) : null;
                chain._structVers[i] = int.MinValue;
            }
            chain._dirty = true;
            chain.Version = ++_versions;
        }
        if (chain.RefX != refX || chain.RefY != refY || chain.RefW != refW || chain.RefH != refH || chain.S != s || chain.Bw != b.W || chain.Bh != b.H)
        {
            chain.RefX = refX;
            chain.RefY = refY;
            chain.RefW = refW;
            chain.RefH = refH;
            chain.S = s;
            chain.Bw = b.W;
            chain.Bh = b.H;
            chain.Version = ++_versions;
        }
        chain.Refresh();
        return chain;
    }

    private static bool SameFn(in FilterFn a, in FilterFn b) =>
        a.Kind == b.Kind && a.Amount == b.Amount && a.Url == b.Url
        && (a.Kind != FilterKind.DropShadow || (a.Shadow.X == b.Shadow.X && a.Shadow.Y == b.Shadow.Y && a.Shadow.Blur == b.Shadow.Blur && a.Shadow.Color == b.Shadow.Color));

    /// <summary>The <c>&lt;filter&gt;</c> element a url() names in <paramref name="doc"/> (same-document references only).</summary>
    private static Element? Resolve(Document? doc, string? url, out string? id)
    {
        id = null;
        if (doc == null || url == null)
            return null;
        int h = url.IndexOf('#');
        if (h != 0)
            return null;   // (external documents are not loaded)
        id = url[1..];
        var el = doc.getElementById(id);
        return el is SVGElement { _local: "filter" } ? el : null;
    }

    /// <summary>Synchronise the referenced graphs; rebuild the combined structure when one of them changed.</summary>
    public void Refresh()
    {
        bool rebuild = _dirty;
        for (int i = 0; i < Graphs.Length; i++)
        {
            var g = Graphs[i];
            if (g == null)
                continue;
            g.Sync();
            if (g.StructVersion != _structVers[i])
            {
                _structVers[i] = g.StructVersion;
                rebuild = true;
            }
        }
        if (rebuild)
        {
            Combine();
            Version = ++_versions;
        }
    }

    /// <summary>A key of everything the result depends on besides the layer's content: the chain (stages, geometry,
    /// structure) and the parameters of every referenced graph.</summary>
    public long ParamKey()
    {
        long h = Version;
        for (int i = 0; i < Graphs.Length; i++)
            if (Graphs[i] is { } g)
                h = unchecked(h * 1000003 + g.ParamVersion * 7919 + g.GetHashCode());
        return h;
    }

    // ── combining the stages ─────────────────────────────────────────────────────

    private void Combine()
    {
        _dirty = false;
        var n = new List<FxNode>();
        var i1 = new List<int>();
        var i2 = new List<int>();
        var ins = new List<int[]>();
        var stage = new List<int>();
        var std = new List<byte>();
        _synthetic.Clear();
        int prev = FxNode.Src;   // the current stage's SourceGraphic in combined indices (the element's layer for the first)
        int prevAlpha = FxNode.SrcAlpha;
        var key = new System.Text.StringBuilder();
        int Add(FxNode node, int a, int b, int[]? m, int st, byte sd)
        {
            n.Add(node);
            i1.Add(a);
            i2.Add(b);
            ins.Add(m ?? Array.Empty<int>());
            stage.Add(st);
            std.Add(sd);
            return n.Count - 1;
        }
        FxNode Syn(FxKind k, bool css = true)
        {
            var s = new FxNode { Kind = k, Css = css };
            _synthetic.Add(s);
            return s;
        }
        for (int si = 0; si < Fns.Length; si++)
        {
            var f = Fns[si];
            if (f.Kind == FilterKind.Url)
            {
                var g = Graphs[si];
                if (g == null || g.Last < 0)
                {
                    key.Append("U0;");
                    continue;
                }   // (a missing or empty filter: skipped, like Chrome)
                key.Append("U[");
                if (si > 0)
                {
                    // a later stage: its SourceGraphic is the previous result cropped to this filter region
                    var crop = Syn(FxKind.Convert, css: false);
                    crop.Mode3 = 9;
                    prev = Add(crop, prev, FxNode.None, null, si, 1);
                    var al = Syn(FxKind.Tint, css: false);
                    al.P[0] = 0;
                    al.P[1] = 0;
                    al.P[2] = 0;
                    al.P[3] = 1;
                    prevAlpha = Add(al, prev, FxNode.None, null, si, 1);
                    key.Append("crop;");
                }
                int baseIdx = n.Count;
                int Map(int x) => x >= 0 ? baseIdx + x : x == FxNode.Src ? prev : x == FxNode.SrcAlpha ? prevAlpha : FxNode.None;
                byte IsStd(int x) => (byte)(x is FxNode.Src or FxNode.SrcAlpha ? 1 : 0);
                {
                    foreach (var node in g.Nodes)
                    {
                        bool two = node.Kind is FxKind.Composite or FxKind.Blend or FxKind.Displacement;
                        bool one = node.Kind is not (FxKind.Flood or FxKind.Image or FxKind.Turbulence or FxKind.Merge or FxKind.Empty);
                        byte sd = (byte)((one ? IsStd(node.In1) : 0) | (two ? IsStd(node.In2) << 1 : 0));
                        int[]? m = null;
                        if (node.Ins.Length > 0)
                        {
                            m = new int[node.Ins.Length];
                            for (int q = 0; q < m.Length; q++)
                            {
                                m[q] = Map(node.Ins[q]);
                                if (IsStd(node.Ins[q]) == 1)
                                    sd |= 4;
                            }
                        }
                        Add(node, Map(node.In1), Map(node.In2), m, si, sd);
                        AppendKey(key, node, Map(node.In1), Map(node.In2), m);
                    }
                    prev = baseIdx + g.Last;
                    key.Append(']');
                }
                prevAlpha = FxNode.None;   // (recreated by the next url stage)
                continue;
            }
            // a CSS filter function: in sRGB, over the whole layer
            switch (f.Kind)
            {
                case FilterKind.Blur:
                    {
                        var b = Syn(FxKind.Blur);
                        b.P[0] = b.P[1] = f.Amount;
                        prev = Add(b, prev, FxNode.None, null, si, 0);
                        key.Append("cB;");
                        break;
                    }
                case FilterKind.DropShadow:
                    {
                        var sh = f.Shadow;
                        var b = Syn(FxKind.Blur);
                        b.P[0] = b.P[1] = sh.Blur;
                        int bi = Add(b, prev, FxNode.None, null, si, 0);
                        var o = Syn(FxKind.Offset);
                        o.P[0] = sh.X;
                        o.P[1] = sh.Y;
                        int oi = Add(o, bi, FxNode.None, null, si, 0);
                        var t = Syn(FxKind.Tint);
                        var c = sh.Color.Resolve(_current);
                        t.P[0] = c.R / 255f;
                        t.P[1] = c.G / 255f;
                        t.P[2] = c.B / 255f;
                        t.P[3] = c.A;
                        int ti = Add(t, oi, FxNode.None, null, si, 0);
                        var mg = Syn(FxKind.Merge);
                        prev = Add(mg, FxNode.None, FxNode.None, new[] { ti, prev }, si, 0);
                        key.Append("cD;");
                        break;
                    }
                default:
                    {
                        // consecutive colour functions → one matrix (Filters.ColorMatrix on unpremultiplied colour, like feColorMatrix)
                        int sj = si;
                        while (sj + 1 < Fns.Length && Fns[sj + 1].Kind is not (FilterKind.Url or FilterKind.Blur or FilterKind.DropShadow))
                            sj++;
                        var run = new FilterFn[sj - si + 1];
                        Array.Copy(Fns, si, run, 0, run.Length);
                        var m = Filters.ColorMatrix(run);
                        var cm = Syn(FxKind.ColorMatrix);
                        Array.Copy(m, cm.P, 20);
                        prev = Add(cm, prev, FxNode.None, null, si, 0);
                        key.Append("cM;");
                        si = sj;
                        break;
                    }
            }
        }
        N = n.ToArray();
        In1 = i1.ToArray();
        In2 = i2.ToArray();
        Ins = ins.ToArray();
        StageOf = stage.ToArray();
        Std = std.ToArray();
        Count = N.Length;
        Out = Count - 1;
        if (Reg.Length < Count * 4)
        {
            Reg = new float[Count * 4];
            RegC = new float[Count * 4];
        }
        if (StageReg.Length < Fns.Length * 4)
            StageReg = new float[Fns.Length * 4];
        Key = key.ToString();
        Plan = null;
    }

    private static void AppendKey(System.Text.StringBuilder key, FxNode node, int a, int b, int[]? m)
    {
        key.Append((int)node.Kind).Append(node.Linear ? 'L' : 'S').Append(':').Append(a).Append(',').Append(b);
        if (m != null)
        {
            key.Append('{');
            foreach (var x in m)
                key.Append(x).Append(',');
            key.Append('}');
        }
        key.Append('/').Append(node.Mode).Append('.').Append(node.Mode2);
        if (node.Kind == FxKind.Image)
            key.Append(node.Href == null ? "-" : "+");
        key.Append(';');
    }

    // ── [perf-dom] damage reach ───────────────────────────────────────────────────

    /// <summary>[perf-dom] How far (device px) a change of SourceGraphic at one pixel can move through the chain: the sum of
    /// every node's reach (blur 4σ + 4, offset, displacement scale / 2, morphology radius; colour / compositing nodes 0;
    /// generators don't read it) — what Chrome's filter MapRect does to damage. −1: not local (feTile repeats it, lighting
    /// and convolution kernels) — the whole filtered layer changes.</summary>
    internal float Reach()
    {
        float r = 0;
        for (int i = 0; i < Count; i++)
        {
            var n = N[i];
            switch (n.Kind)
            {
                case FxKind.Blur:
                    r += 4 * MathF.Max(Len(i, MathF.Abs(n.P[0]), 0), Len(i, MathF.Abs(n.P[1]), 1)) + 4;
                    break;
                case FxKind.Offset:
                    r += MathF.Max(MathF.Abs(Len(i, n.P[0], 0)), MathF.Abs(Len(i, n.P[1], 1))) + 2;
                    break;
                case FxKind.Displacement:
                    r += MathF.Max(MathF.Abs(Len(i, n.P[0], 0)), MathF.Abs(Len(i, n.P[0], 1))) * 0.5f + 2;
                    break;
                case FxKind.Morphology:
                    r += MathF.Max(Len(i, MathF.Abs(n.P[0]), 0), Len(i, MathF.Abs(n.P[1]), 1)) + 2;
                    break;
                case FxKind.Tile:
                case FxKind.Convolve:
                case FxKind.DiffuseLighting:
                case FxKind.SpecularLighting:
                    return -1;
            }
            if (!float.IsFinite(r))
                return -1;
        }
        return r;
    }

    // ── geometry ─────────────────────────────────────────────────────────────────

    /// <summary>Device length of <paramref name="v"/> primitive units along x (<paramref name="axis"/> 0), y (1) or the
    /// normalised diagonal (2).</summary>
    internal float Len(int node, float v, int axis)
    {
        var n = N[node];
        if (!n.Css && StageOf[node] < Graphs.Length && Graphs[StageOf[node]] is { ObbPrimitives: true })
            return v * (axis == 0 ? ObbW : axis == 1 ? ObbH : MathF.Sqrt((ObbW * ObbW + ObbH * ObbH) / 2));
        return v * S;
    }

    /// <summary>Device position of a primitive-unit coordinate along x (0) or y (1).</summary>
    internal float Pos(int node, float v, int axis)
    {
        var n = N[node];
        if (!n.Css && StageOf[node] < Graphs.Length && Graphs[StageOf[node]] is { ObbPrimitives: true })
            return axis == 0 ? ObbX + v * ObbW : ObbY + v * ObbH;
        return axis == 0 ? RefX + v * S : RefY + v * S;
    }

    /// <summary>The filter region of a url() stage in device px (x0, y0, x1, y1).</summary>
    internal (float x0, float y0, float x1, float y1) Region(FilterGraph g)
    {
        float x, y, w, h;
        if (g.ObbRegion)
        {
            // fractions (or percentages) of the reference box; default −10 % / 120 %
            float fx = g.UFX == 0 ? -0.1f : g.FX, fy = g.UFY == 0 ? -0.1f : g.FY, fw = g.UFW == 0 ? 1.2f : g.FW, fh = g.UFH == 0 ? 1.2f : g.FH;
            x = ObbX + fx * ObbW;
            y = ObbY + fy * ObbH;
            w = fw * ObbW;
            h = fh * ObbH;
        }
        else
        {
            float U(float v, byte u, float def, float refPx, float origin, bool pos) =>
                u == 0 ? (pos ? origin : 0) + def * refPx : u == 2 ? (pos ? origin : 0) + v * refPx : (pos ? origin : 0) + v * S;
            x = U(g.FX, g.UFX, -0.1f, ObbW, RefX, true);
            y = U(g.FY, g.UFY, -0.1f, ObbH, RefY, true);
            w = U(g.FW, g.UFW, 1.2f, ObbW, 0, false);
            h = U(g.FH, g.UFH, 1.2f, ObbH, 0, false);
        }
        if (w <= 0 || h <= 0)
            return (0, 0, 0, 0);
        // whole device pixels, rounded out (Skia's layer bounds)
        return (MathF.Floor(x + 1e-3f), MathF.Floor(y + 1e-3f), MathF.Ceiling(x + w - 1e-3f), MathF.Ceiling(y + h - 1e-3f));
    }

    /// <summary>The device rect the layer must cover: the content bounds carried through every stage (a url() stage's output
    /// is its filter region; blur and drop-shadow spread), united over the stages.</summary>
    public (float x0, float y0, float x1, float y1) LayerRect(float cx0, float cy0, float cx1, float cy1)
    {
        float x0 = cx0, y0 = cy0, x1 = cx1, y1 = cy1;
        float ux0 = x0, uy0 = y0, ux1 = x1, uy1 = y1;
        for (int i = 0; i < Fns.Length; i++)
        {
            var f = Fns[i];
            switch (f.Kind)
            {
                case FilterKind.Url:
                    if (Graphs[i] is { Last: >= 0 } g)
                        (x0, y0, x1, y1) = Region(g);
                    break;
                case FilterKind.Blur:
                    {
                        float r = MathF.Ceiling(f.Amount * S * 3) + 1;
                        x0 -= r;
                        y0 -= r;
                        x1 += r;
                        y1 += r;
                        break;
                    }
                case FilterKind.DropShadow:
                    {
                        float r = MathF.Ceiling(f.Shadow.Blur * S * 3) + 1, dx = f.Shadow.X * S, dy = f.Shadow.Y * S;
                        x0 = MathF.Min(x0, x0 + dx - r);
                        y0 = MathF.Min(y0, y0 + dy - r);
                        x1 = MathF.Max(x1, x1 + dx + r);
                        y1 = MathF.Max(y1, y1 + dy + r);
                        break;
                    }
            }
            ux0 = MathF.Min(ux0, x0);
            uy0 = MathF.Min(uy0, y0);
            ux1 = MathF.Max(ux1, x1);
            uy1 = MathF.Max(uy1, y1);
        }
        return (ux0, uy0, ux1, uy1);
    }

    /// <summary>Device subregions of every node for a layer at (lx, ly, lw, lh), as Blink sets them: the union of the
    /// inputs' subregions by default (the filter region for primitives without inputs, with a standard input, and for
    /// feTile), then x / y / width / height. Subregions are not clipped to the filter region (an feImage tile may start left
    /// of it); a stage's output is (its last node), like the SourceGraphic it reads. CSS stages cover the layer.</summary>
    internal void ComputeRegions(int lx, int ly, int lw, int lh)
    {
        float L0 = lx, L1 = ly, L2 = lx + lw, L3 = ly + lh;
        for (int s = 0; s < Fns.Length; s++)
        {
            int o = s * 4;
            if (Graphs[s] is { Last: >= 0 } g)
            {
                var r = Region(g);
                StageReg[o] = r.x0;
                StageReg[o + 1] = r.y0;
                StageReg[o + 2] = r.x1;
                StageReg[o + 3] = r.y1;
            }
            else
            {
                StageReg[o] = L0;
                StageReg[o + 1] = L1;
                StageReg[o + 2] = L2;
                StageReg[o + 3] = L3;
            }
        }
        for (int i = 0; i < Count; i++)
        {
            var n = N[i];
            int st = StageOf[i], o = i * 4, so = st * 4;
            float f0 = StageReg[so], f1 = StageReg[so + 1], f2 = StageReg[so + 2], f3 = StageReg[so + 3];
            if (n.Css || n.Kind == FxKind.Convert && n.Mode3 == 9 || Graphs[st] == null || n.Kind == FxKind.Empty)
            {
                Reg[o] = f0;
                Reg[o + 1] = f1;
                Reg[o + 2] = f2;
                Reg[o + 3] = f3;
                continue;
            }
            float d0 = 0, d1 = 0, d2 = 0, d3 = 0;
            bool full = n.Kind == FxKind.Tile || Std[i] != 0, any = false;
            void Unite(int x)
            {
                if (x < 0)
                    return;
                int q = x * 4;
                if (!any)
                {
                    d0 = Reg[q];
                    d1 = Reg[q + 1];
                    d2 = Reg[q + 2];
                    d3 = Reg[q + 3];
                    any = true;
                }
                else
                {
                    d0 = MathF.Min(d0, Reg[q]);
                    d1 = MathF.Min(d1, Reg[q + 1]);
                    d2 = MathF.Max(d2, Reg[q + 2]);
                    d3 = MathF.Max(d3, Reg[q + 3]);
                }
            }
            if (!full)
            {
                switch (n.Kind)
                {
                    case FxKind.Flood:
                    case FxKind.Image:
                    case FxKind.Turbulence:
                        break;
                    case FxKind.Merge:
                        foreach (var x in Ins[i])
                            Unite(x);
                        break;
                    case FxKind.Composite:
                    case FxKind.Blend:
                    case FxKind.Displacement:
                        Unite(In1[i]);
                        Unite(In2[i]);
                        break;
                    default:
                        Unite(In1[i]);
                        break;
                }
                if (!any || d2 <= d0 || d3 <= d1)
                    full = true;
            }
            if (full)
            {
                d0 = f0;
                d1 = f1;
                d2 = f2;
                d3 = f3;
            }
            if (n.UX != 0)
            {
                float w = d2 - d0;
                d0 = PrimPos(i, n.RX, n.UX, 0);
                d2 = d0 + w;
            }
            if (n.UY != 0)
            {
                float h = d3 - d1;
                d1 = PrimPos(i, n.RY, n.UY, 1);
                d3 = d1 + h;
            }
            if (n.UW != 0)
                d2 = d0 + MathF.Max(0, PrimLen(i, n.RW, n.UW, 0));
            if (n.UH != 0)
                d3 = d1 + MathF.Max(0, PrimLen(i, n.RH, n.UH, 1));
            Reg[o] = d0;
            Reg[o + 1] = d1;
            Reg[o + 2] = d2;
            Reg[o + 3] = d3;
        }
        // every result is cropped to its subregion ∩ the filter region (feImage's too: Chrome's tile of an image placed left of
        // the region repeats only the part inside it)
        for (int i = 0; i < Count; i++)
        {
            int o = i * 4, so = StageOf[i] * 4;
            RegC[o] = MathF.Max(Reg[o], StageReg[so]);
            RegC[o + 1] = MathF.Max(Reg[o + 1], StageReg[so + 1]);
            RegC[o + 2] = MathF.Min(Reg[o + 2], StageReg[so + 2]);
            RegC[o + 3] = MathF.Min(Reg[o + 3], StageReg[so + 3]);
        }
    }

    /// <summary>The primitive subregion's x / y in device px (percentages: of the reference box).</summary>
    private float PrimPos(int node, float v, byte unit, int axis)
    {
        var g = Graphs[StageOf[node]]!;
        if (g.ObbPrimitives)
            return axis == 0 ? ObbX + v * ObbW : ObbY + v * ObbH;
        if (unit == 2)
            return axis == 0 ? RefX + v * ObbW : RefY + v * ObbH;
        return axis == 0 ? RefX + v * S : RefY + v * S;
    }

    private float PrimLen(int node, float v, byte unit, int axis)
    {
        var g = Graphs[StageOf[node]]!;
        if (g.ObbPrimitives || unit == 2)
            return v * (axis == 0 ? ObbW : ObbH);
        return v * S;
    }

    // ── references (repaint when what a url() names changes) ─────────────────────

    private sealed class Ref
    {
        public WeakReference<LayoutBox> Box = null!;
        public string?[] Ids = Array.Empty<string?>();
        public Element?[] Els = Array.Empty<Element?>();
        public int[] RegionVers = Array.Empty<int>();
    }
    private static readonly List<Ref> _refs = new();
    private static readonly ConditionalWeakTable<LayoutBox, Ref> _refOf = new();

    private static void Track(LayoutBox b, string?[] ids, Element?[] els)
    {
        if (!_refOf.TryGetValue(b, out var r))
        {
            r = new Ref { Box = new WeakReference<LayoutBox>(b) };
            _refOf.Add(b, r);
            _refs.Add(r);
        }
        r.Ids = ids;
        r.Els = els;
        if (r.RegionVers.Length != els.Length)
            r.RegionVers = new int[els.Length];
        for (int i = 0; i < els.Length; i++)
            r.RegionVers[i] = els[i] != null ? FilterGraph.For(els[i]!).RegionVersion : 0;
    }

    // clip-path: url(#) / mask: url(#) on HTML elements: the referenced <clipPath> / <mask> (any change inside repaints the box)
    private sealed class SvgRef
    {
        public WeakReference<LayoutBox> Box = null!; public string Id = ""; public Element? El; public int Ver;
    }
    private static readonly List<SvgRef> _svgRefs = new();

    /// <summary>[dom-filter] The painter drew <paramref name="b"/>'s clip-path / mask from the SVG element <paramref name="url"/>
    /// names: repaint it when that element changes (or another one takes the id).</summary>
    internal static void TrackSvgRef(LayoutBox b, string? url)
    {
        if (url == null || !url.StartsWith('#'))
            return;
        string id = url[1..];
        var el = b.Element?.ownerDocument?.getElementById(id);
        int ver = el is SVGElement s ? s._svgVersion : -1;
        foreach (var r in _svgRefs)
            if (r.Id == id && r.Box.TryGetTarget(out var rb) && ReferenceEquals(rb, b))
            {
                r.El = el;
                r.Ver = ver;
                return;
            }
        _svgRefs.Add(new SvgRef { Box = new WeakReference<LayoutBox>(b), Id = id, El = el, Ver = ver });
    }

    /// <summary>The version of the SVG element a url() names (−1: none) — part of a cached mask's key.</summary>
    internal static int SvgVersionOf(Element? owner, string url)
        => url.StartsWith('#') && owner?.ownerDocument?.getElementById(url[1..]) is SVGElement s ? s._svgVersion : -1;

    /// <summary>Before a frame is painted: repaint the boxes whose url() now names another element (added, removed, id
    /// changed) or whose filter's region attributes changed (their layer rect depends on it), and the boxes whose clip-path /
    /// mask element changed. One id lookup and one version compare per reference.</summary>
    internal static void CheckRefs()
    {
        for (int i = _svgRefs.Count - 1; i >= 0; i--)
        {
            var r = _svgRefs[i];
            if (!r.Box.TryGetTarget(out var b) || b.Element is not { } be || !ReferenceEquals(be._box, b) || !be.isConnected)
            {
                _svgRefs.RemoveAt(i);
                continue;
            }
            var now = be.ownerDocument?.getElementById(r.Id);
            int ver = now is SVGElement s ? s._svgVersion : -1;
            if (!ReferenceEquals(now, r.El) || ver != r.Ver)
            {
                r.El = now;
                r.Ver = ver;
                Painter.Invalidate(b);
            }
        }
        for (int i = _refs.Count - 1; i >= 0; i--)
        {
            var r = _refs[i];
            if (!r.Box.TryGetTarget(out var b) || b.Element is not { } el || !ReferenceEquals(el._box, b) || !el.isConnected)
            {
                _refs.RemoveAt(i);
                if (b != null)
                    _refOf.Remove(b);
                continue;
            }
            if (!Filters.HasUrl(b.Style.Filter))
            {
                _refs.RemoveAt(i);
                _refOf.Remove(b);
                continue;
            }
            var doc = el.ownerDocument;
            for (int k = 0; k < r.Ids.Length; k++)
            {
                Element? now = r.Ids[k] is { } id && doc != null && doc.getElementById(id) is SVGElement { _local: "filter" } f ? f : null;
                bool changed = !ReferenceEquals(now, r.Els[k]);
                if (!changed && now != null)
                {
                    var g = FilterGraph.For(now);
                    g.Sync();
                    changed = g.RegionVersion != r.RegionVers[k];
                }
                if (changed)
                {
                    Painter.Invalidate(b);
                    break;
                }
            }
        }
    }
}

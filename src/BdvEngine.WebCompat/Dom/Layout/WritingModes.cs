using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [dom-layout] Vertical writing modes (CSS Writing Modes 3) for block containers whose writing mode is orthogonal to their
/// parent's (orthogonal flow roots — a <c>writing-mode: vertical-rl</c> tab in a horizontal flex row, Chrome's model):
/// the content is laid out in its logical (horizontal) space — inline size = the box's physical height (its definite
/// height, else fit-content within the containing block's height or the viewport's: the orthogonal fallback), block size
/// = its physical width — and mapped onto the box by a quarter turn: vertical-rl stacks lines right to left, vertical-lr
/// left to right, Latin glyphs turned 90° clockwise (text-orientation: mixed / sideways). Its width contribution to the
/// parent is that block size. Geometry queries and the painter apply the mapping (<see cref="LayoutBox.Ortho"/>) to its
/// descendants. Descendants with the same writing mode lay out inside the logical space unchanged.
/// </summary>
internal static partial class LayoutEngine
{
    internal static bool IsOrthogonalRoot(LayoutBox b) =>
        b.Style.WritingMode != 0 && b.Kind == BoxKind.Block && b.Element != null && (b.Parent == null ? false : b.Parent.Style.WritingMode == 0);

    // logical edges of a vertical box: inline-start = top, inline-end = bottom; block-start = right (rl) / left (lr)
    private static void ToLogicalEdges(LayoutBox b, bool rl)
    {
        (float t, float r, float bo, float l) bd = (b.BorderT, b.BorderR, b.BorderB, b.BorderL), pd = (b.PadT, b.PadR, b.PadB, b.PadL);
        b.BorderL = bd.t;
        b.BorderR = bd.bo;
        b.BorderT = rl ? bd.r : bd.l;
        b.BorderB = rl ? bd.l : bd.r;
        b.PadL = pd.t;
        b.PadR = pd.bo;
        b.PadT = rl ? pd.r : pd.l;
        b.PadB = rl ? pd.l : pd.r;
    }

    private static void ToPhysicalEdges(LayoutBox b, bool rl)
    {
        (float l, float r, float t, float bo) bd = (b.BorderL, b.BorderR, b.BorderT, b.BorderB), pd = (b.PadL, b.PadR, b.PadT, b.PadB);
        b.BorderT = bd.l;
        b.BorderB = bd.r;
        b.BorderR = rl ? bd.t : bd.bo;
        b.BorderL = rl ? bd.bo : bd.t;
        b.PadT = pd.l;
        b.PadB = pd.r;
        b.PadR = rl ? pd.t : pd.bo;
        b.PadL = rl ? pd.bo : pd.t;
    }

    /// <summary>Lay the content out in the logical space at inline size <paramref name="inline"/>; returns its block size.</summary>
    private static float LayoutLogical(LayoutBox b, float inline)
    {
        bool rl = b.Style.WritingMode != 2;
        ToLogicalEdges(b, rl);
        float bsize;
        FloatCtx? savedFc = _fc;
        LayoutBox? savedRoot = _fcRoot;
        _fc = null;
        _fcRoot = b;
        try
        {
            b.Lines = null;
            bsize = HasIfc(b) ? InlineLayout(b, inline, float.NaN) : LayoutBlockChildren(b, inline, float.NaN, true);
            if (_fc != null && _fc.Count > 0)
                bsize = MathF.Max(bsize, _fc.MaxBottom() - b.ContentY);
            if (!rl)
            {
                // vertical-lr: the block axis runs left to right — mirror the content's block positions
                float total = b.ContentY + bsize + b.PadB + b.BorderB;
                foreach (var ch in b.Children)
                if (!ch.OutOfFlow)
                    MirrorBlock(ch, total);
                if (b.Lines != null)
                foreach (var l in b.Lines)
                {
                    float top = total - l.Top - l.Height;
                    l.Baseline += top - l.Top;
                    l.Top = top;
                }
            }
        }
        finally { _fc = savedFc; _fcRoot = savedRoot; ToPhysicalEdges(b, rl); }
        return bsize;
    }

    private static void MirrorBlock(LayoutBox x, float total)
    {
        if (x.Kind is BoxKind.Text or BoxKind.Inline)
        {
            if (x.Fragments != null)
                for (int i = 0; i < x.Fragments.Count; i++)
                {
                    var f = x.Fragments[i];
                    float ny = total - f.Y - f.H;
                    f.Baseline += ny - f.Y;
                    f.Y = ny;
                    x.Fragments[i] = f;
                }
            if (x.Kind == BoxKind.Inline)
            foreach (var c in x.Children)
            if (!c.OutOfFlow)
                MirrorBlock(c, total);
            return;
        }
        x.Y = total - x.Y - x.H;
    }

    /// <summary>The orthogonal fallback: the containing block's definite height, else the viewport's.</summary>
    private static float OrthogonalAvail(LayoutBox b, float cbH) => (float.IsNaN(cbH) ? DOM.ViewportHeight : cbH) - VertEdges(b) - b.MarginTop - b.MarginBottom;

    private static void LayoutOrthogonal(LayoutBox b, LayoutConstraint c)
    {
        var cs = b.Style;
        float hEdges = HorizEdges(b), vEdges = VertEdges(b);
        float H = float.NaN;
        if (!float.IsNaN(c.FixedH))
            H = c.FixedH;
        else
        {
            float spec = SpecToBorder(b, cs.Height, c.CbH, false);
            if (!float.IsNaN(spec))
                H = ClampSize(b, spec, c.CbH, false);
        }
        float L;
        if (!float.IsNaN(H))
            L = MathF.Max(0, H - vEdges);
        else
        {
            var (mn, mx) = LogicalIntrinsic(b);
            L = MathF.Min(MathF.Max(mn, OrthogonalAvail(b, c.CbH)), mx);
            H = ClampSize(b, L + vEdges, c.CbH, false);
            L = MathF.Max(0, H - vEdges);
        }
        float B = LayoutLogical(b, L);
        float W;
        if (!float.IsNaN(c.FixedW))
            W = c.FixedW;
        else
        {
            float spec = SpecToBorder(b, cs.Width, c.CbW, true);
            W = ClampSize(b, !float.IsNaN(spec) ? spec : B + hEdges, c.CbW, true);
        }
        b.W = LUFloor(W);
        b.H = LUFloor(H);
        b.ContentBlockH = B;
        b.FirstBaseline = b.LastBaseline = float.NaN;
        // logical (x, y) → physical: a quarter turn clockwise; the logical block start at the right edge (rl) / left (lr)
        b.Ortho = cs.WritingMode != 2 ? new Affine2(0, 1, -1, 0, b.W, 0) : new Affine2(0, 1, -1, 0, b.W, 0);
    }

    /// <summary>Min / max-content of the content in the logical inline direction (text widths).</summary>
    private static (float min, float max) LogicalIntrinsic(LayoutBox b)
    {
        bool rl = b.Style.WritingMode != 2;
        // the logical inline edges are the physical top / bottom ones
        var (mn, mx) = ContentIntrinsic(b);
        return (mn, mx);
    }

    /// <summary>Intrinsic inline sizes of an orthogonal root in its parent's (horizontal) axis: its block size laid out at
    /// its height (or the orthogonal fallback), plus its horizontal border and padding (min = max, like Chrome).</summary>
    private static (float min, float max) OrthogonalIntrinsic(LayoutBox b)
    {
        var cs = b.Style;
        if (cs.Width.IsPx)
        {
            float edges0 = cs.BorderLeftWidth + cs.BorderRightWidth + (cs.PaddingLeft.IsPx ? cs.PaddingLeft.Px : 0) + (cs.PaddingRight.IsPx ? cs.PaddingRight.Px : 0);
            float v = cs.BoxSizing == BoxSizing.BorderBox ? MathF.Max(cs.Width.Px, edges0) : cs.Width.Px + edges0;
            return (v, v);
        }
        ResolveEdges(b, 0);
        float vEdges = VertEdges(b), hEdges = HorizEdges(b);
        float L;
        float spec = SpecToBorder(b, cs.Height, float.NaN, false);
        if (!float.IsNaN(spec))
            L = MathF.Max(0, spec - vEdges);
        else
        {
            var (mn, mx) = LogicalIntrinsic(b);
            L = MathF.Min(MathF.Max(mn, OrthogonalAvail(b, float.NaN)), mx);
        }
        float B = LayoutLogical(b, L);
        b.NeedsLayout = true;
        b.HasLastConstraint = false;   // the measuring layout is not its final one
        float w = LUCeil(B + hEdges);
        return (w, w);
    }
}

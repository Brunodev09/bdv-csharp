using BdvEngine.Dom.Css;
using BdvEngine.Dom.Typography;

namespace BdvEngine.Dom.Layout;

internal static partial class LayoutEngine
{
    // ── intrinsic (min-content / max-content) inline sizes: border-box widths ────

    internal static (float min, float max) Intrinsic(LayoutBox b)
    {
        if (!b.IntrinsicDirty)
            return (b.MinContent, b.MaxContent);
        // [dom-layout] a table cell's are content-only (its table adds its border / padding and applies its width); a table
        // box's come from its grid (Layout/TableLayout.cs)
        if (b.Role == TableRole.Cell)
            return ContentIntrinsicCached(b);
        if (b.Kind == BoxKind.Table)
            return TableIntrinsicCached(b);
        if (IsOrthogonalRoot(b))
        {
            var (omn, omx) = OrthogonalIntrinsic(b);
            b.MinContent = omn;
            b.MaxContent = omx;
            b.IntrinsicDirty = false;
            return (omn, omx);
        }
        b.ContentMinValid = false;
        var cs = b.Style;
        // padding / borders (percentages count as 0 for intrinsic sizes)
        float edges = cs.BorderLeftWidth + cs.BorderRightWidth + (cs.PaddingLeft.IsPx ? cs.PaddingLeft.Px : 0) + (cs.PaddingRight.IsPx ? cs.PaddingRight.Px : 0);
        float mn, mx;
        if (b.Kind == BoxKind.Replaced)
        {
            var (w, _) = ReplacedIntrinsic(b);
            float spec = cs.Width.IsPx ? (cs.BoxSizing == BoxSizing.BorderBox ? WidthPx(cs) : WidthPx(cs) + edges) : w + edges;
            mn = mx = spec;
        }
        else if (cs.Width.IsPx)
        {
            mn = mx = cs.BoxSizing == BoxSizing.BorderBox ? MathF.Max(WidthPx(cs), edges) : WidthPx(cs) + edges;
        }
        else if (cs.InlineSizeContained)   // ([scroll] contain: size / inline-size too)
        {
            // [dom-layout] container-type: inline-size / size → inline-size containment: sized as if it had no content
            mn = mx = edges;
        }
        else
        {
            (mn, mx) = ContentIntrinsic(b);
            mn += edges;
            mx += edges;
        }
        // min / max-width (px)
        if (cs.MaxWidth.IsPx)
        {
            float m = cs.BoxSizing == BoxSizing.BorderBox ? cs.MaxWidth.Px : cs.MaxWidth.Px + edges;
            mn = MathF.Min(mn, m);
            mx = MathF.Min(mx, m);
        }
        if (cs.MinWidth.IsPx)
        {
            float m = cs.BoxSizing == BoxSizing.BorderBox ? cs.MinWidth.Px : cs.MinWidth.Px + edges;
            mn = MathF.Max(mn, m);
            mx = MathF.Max(mx, m);
        }
        mn = MathF.Max(mn, edges);
        mx = MathF.Max(mx, mn);
        b.MinContent = LUCeil(mn);
        b.MaxContent = LUCeil(mx);
        b.IntrinsicDirty = false;
        return (b.MinContent, b.MaxContent);
    }

    /// <summary>The min-content border-box width of a box's content, ignoring its own width (a flex item's content size
    /// suggestion for min-width: auto).</summary>
    internal static float ContentMinContent(LayoutBox b)
    {
        var (mn, _) = Intrinsic(b);
        var cs = b.Style;
        if (b.Kind == BoxKind.Table)
            return TableIntrinsic(b).min;   // [dom-layout] a table never goes below its grid's min
        if (b.Kind == BoxKind.Replaced || !cs.Width.IsPx || cs.InlineSizeContained)
            return mn;
        if (b.ContentMinValid)
            return b.ContentMin;
        float edges = cs.BorderLeftWidth + cs.BorderRightWidth + (cs.PaddingLeft.IsPx ? cs.PaddingLeft.Px : 0) + (cs.PaddingRight.IsPx ? cs.PaddingRight.Px : 0);
        float v = ContentIntrinsic(b).min + edges;
        if (cs.MaxWidth.IsPx)
            v = MathF.Min(v, cs.BoxSizing == BoxSizing.BorderBox ? cs.MaxWidth.Px : cs.MaxWidth.Px + edges);
        b.ContentMin = LUCeil(MathF.Max(v, edges));
        b.ContentMinValid = true;
        return b.ContentMin;
    }

    /// <summary>[underhock] The max-content border-box width of a flex item without its own min / max-width: the size it grows or
    /// shrinks from (CSS Flexbox §9.2 step 3 E; the limits come in afterwards, as violations).</summary>
    private static float MaxContentBeforeLimits(LayoutBox b)
    {
        float limited = Intrinsic(b).max;
        var cs = b.Style;
        if (b.Kind is BoxKind.Table or BoxKind.Replaced || cs.InlineSizeContained || !(cs.MaxWidth.IsPx || (cs.MinWidth.IsPx && cs.MinWidth.Px > 0)))
            return limited;
        float edges = cs.BorderLeftWidth + cs.BorderRightWidth + MarginPx(cs.PaddingLeft) + MarginPx(cs.PaddingRight);
        return LUCeil(MathF.Max(edges, ContentIntrinsic(b).max + edges));
    }

    // [underhock] a width is cut to 1/64 px before anything is added up from it, as it is when the box is laid out
    private static float WidthPx(ComputedStyle cs) => DOM.newerBrowserRules ? LUFloor(cs.Width.Px) : cs.Width.Px;

    private static float MarginPx(Len l) => l.IsPx ? l.Px : 0;

    /// <summary>[dom-layout] A table's intrinsic inline sizes: its grid's (incl. border, padding, spacing, captions), a px
    /// width raising both to it (never below the grid's min), px min / max-width clamping.</summary>
    private static (float min, float max) TableIntrinsicCached(LayoutBox b)
    {
        var cs = b.Style;
        var (mn, mx) = TableIntrinsic(b);
        if (cs.Width.IsPx)
        {
            float edges = cs.BorderLeftWidth + cs.BorderRightWidth + (cs.PaddingLeft.IsPx ? cs.PaddingLeft.Px : 0) + (cs.PaddingRight.IsPx ? cs.PaddingRight.Px : 0);
            float spec = cs.BoxSizing == BoxSizing.BorderBox ? cs.Width.Px : cs.Width.Px + edges;
            mx = mn = MathF.Max(spec, mn);
        }
        if (cs.MaxWidth.IsPx)
        {
            mx = MathF.Max(mn, MathF.Min(mx, cs.MaxWidth.Px));
        }
        if (cs.MinWidth.IsPx)
        {
            mn = MathF.Max(mn, cs.MinWidth.Px);
            mx = MathF.Max(mx, mn);
        }
        b.MinContent = LUCeil(mn);
        b.MaxContent = LUCeil(MathF.Max(mn, mx));
        b.IntrinsicDirty = false;
        return (b.MinContent, b.MaxContent);
    }

    /// <summary>Outer (margin-box) intrinsic contribution of a child.</summary>
    private static (float min, float max) Contribution(LayoutBox ch)
    {
        var (mn, mx) = IntrinsicContribution(ch);
        float m = MarginPx(ch.Style.MarginLeft) + MarginPx(ch.Style.MarginRight);
        return (mn + m, mx + m);
    }

    /// <summary>[dom-fixes] A box's (border-box) intrinsic contributions to its parent: <see cref="Intrinsic"/>, except that a
    /// replaced box (img, canvas, svg, form controls) whose width or max-width has a percentage is "compressible" — its
    /// min-content contribution is its borders + padding (CSS Sizing 3 §5.2.2, Blink): an <c>img { width: 100% }</c> does
    /// not widen a grid <c>fr</c> column, an inline-block or a table cell.</summary>
    internal static (float min, float max) IntrinsicContribution(LayoutBox ch)
    {
        var (mn, mx) = Intrinsic(ch);
        if (ch.Kind == BoxKind.Replaced && (ch.Style.Width.HasPercent || ch.Style.MaxWidth.HasPercent))
        {
            var cs = ch.Style;
            float edges = cs.BorderLeftWidth + cs.BorderRightWidth + (cs.PaddingLeft.IsPx ? cs.PaddingLeft.Px : 0) + (cs.PaddingRight.IsPx ? cs.PaddingRight.Px : 0);
            float v = edges;
            if (cs.MinWidth.IsPx)
                v = MathF.Max(v, cs.BoxSizing == BoxSizing.BorderBox ? cs.MinWidth.Px : cs.MinWidth.Px + edges);
            mn = MathF.Min(mn, LUCeil(v));
            // the max-content contribution: a percentage width counts as auto (the natural width), a percentage max-width as none
            if (cs.Width.HasPercent || cs.MaxWidth.HasPercent)
            {
                var (w, _) = ReplacedIntrinsic(ch);
                float nat = w + edges;
                if (cs.Width.IsPx)
                    nat = cs.BoxSizing == BoxSizing.BorderBox ? cs.Width.Px : cs.Width.Px + edges;
                if (cs.MaxWidth.IsPx)
                    nat = MathF.Min(nat, cs.BoxSizing == BoxSizing.BorderBox ? cs.MaxWidth.Px : cs.MaxWidth.Px + edges);
                if (cs.MinWidth.IsPx)
                    nat = MathF.Max(nat, cs.BoxSizing == BoxSizing.BorderBox ? cs.MinWidth.Px : cs.MinWidth.Px + edges);
                mx = LUCeil(MathF.Max(nat, mn));
            }
        }
        return (mn, mx);
    }

    private static (float min, float max) ContentIntrinsic(LayoutBox b)
    {
        var cs = b.Style;
        switch (b.Kind)
        {
            case BoxKind.Flex:
                {
                    float mn = 0, mx = 0, sumMin = 0;
                    int n = 0;
                    float gap = cs.ColumnGap.IsPx ? cs.ColumnGap.Px : 0;
                    bool row = !cs.IsColumnFlex;
                    if (!row)
                        gap = 0;
                    foreach (var ch in b.Children)
                    {
                        if (ch.OutOfFlow)
                            continue;
                        var (cmn, cmx) = Contribution(ch);
                        if (row)
                        {
                            mx += cmx;
                            sumMin += cmn;
                            mn = MathF.Max(mn, cmn);
                        }
                        else
                        {
                            mx = MathF.Max(mx, cmx);
                            mn = MathF.Max(mn, cmn);
                        }
                        n++;
                    }
                    if (row && n > 1)
                    {
                        mx += gap * (n - 1);
                        sumMin += gap * (n - 1);
                    }
                    if (row && cs.FlexWrap == FlexWrap.NoWrap)
                        mn = sumMin;
                    return (mn, mx);
                }
            case BoxKind.Grid:
                return GridIntrinsic(b);
            case BoxKind.Inline:
            case BoxKind.Text:
                return (0, 0);
            case BoxKind.Table:
                return TableIntrinsic(b);
            case BoxKind.TableSection:
            case BoxKind.TableRow:
            case BoxKind.TableColumn:
                return (0, 0);
        }
        if (cs.IsMulticol)
        {
            // [dom-layout] a multi-column container: its column's sizes (at least column-width) times the count, plus the gaps
            // (Blink's NGColumnLayoutAlgorithm::ComputeMinMaxSizes)
            var (cmn, cmx) = HasIfc(b) ? InlineIntrinsic(b) : BlockChildrenIntrinsic(b);
            if (!cs.ColumnWidth.IsAuto)
            {
                float cw = cs.ColumnWidth.Resolve(0);
                cmn = MathF.Max(cmn, cw);
                cmx = MathF.Max(cmx, cw);
            }
            int n = Math.Max(1, cs.ColumnCount);
            float gap = cs.ColumnGap.Unit == LU.Normal ? cs.FontSize : cs.ColumnGap.IsPx ? cs.ColumnGap.Px : 0;
            return (cmn * n + gap * (n - 1), cmx * n + gap * (n - 1));
        }
        if (HasIfc(b))
            return InlineIntrinsic(b);
        return BlockChildrenIntrinsic(b);
    }

    private static (float min, float max) BlockChildrenIntrinsic(LayoutBox b)
    {
        float bmn = 0, bmx = 0;
        float fl = 0, fr = 0;   // [dom-layout] floats sit side by side on a "line" with a new formatting context (Blink)
        foreach (var ch in b.Children)
        {
            if (ch.OutOfFlow)
                continue;
            bool isFloat = ch.IsFloat, newFc = !isFloat && IsBfcRoot(ch);
            var clr = ch.Style.Clear;
            if (isFloat || newFc)
            {
                if (clr is Clear.Both or Clear.Left)
                {
                    bmx = MathF.Max(bmx, fl + fr);
                    fl = 0;
                }
                if (clr is Clear.Both or Clear.Right)
                {
                    bmx = MathF.Max(bmx, fl + fr);
                    fr = 0;
                }
            }
            var (cmn, cmx) = Contribution(ch);
            bmn = MathF.Max(bmn, cmn);
            if (isFloat)
            {
                if (ch.Style.Float == Float.Left)
                    fl += cmx;
                else
                    fr += cmx;
            }
            else if (newFc)
            {
                bmx = MathF.Max(bmx, fl + fr + cmx);
                fl = fr = 0;
            }
            else
            {
                bmx = MathF.Max(bmx, MathF.Max(cmx, fl + fr));
                fl = fr = 0;
            }
        }
        bmx = MathF.Max(bmx, fl + fr);
        return (bmn, bmx);
    }

    private static (float min, float max) InlineIntrinsic(LayoutBox b)
    {
        var items = new List<InlineItem>();
        CollectItems(b, b, items);
        CollapseAndShape(items, b);
        var cs = b.Style;
        float indent = cs.TextIndent.IsPx ? cs.TextIndent.Px : 0;
        float maxLine = 0, line = indent, minW = 0;
        float word = 0;            // current unbreakable run (for min-content)
        bool lineStart = true;
        foreach (var it in items)
        {
            switch (it.Kind)
            {
                case ItemKind.Open:
                    {
                        var ch = it.Box;
                        float e = MarginPx(ch.Style.MarginLeft) + ch.Style.BorderLeftWidth + (ch.Style.PaddingLeft.IsPx ? ch.Style.PaddingLeft.Px : 0);
                        line += e;
                        word += e;
                        break;
                    }
                case ItemKind.Close:
                    {
                        var ch = it.Box;
                        float e = MarginPx(ch.Style.MarginRight) + ch.Style.BorderRightWidth + (ch.Style.PaddingRight.IsPx ? ch.Style.PaddingRight.Px : 0);
                        line += e;
                        word += e;
                        break;
                    }
                case ItemKind.Atomic when !it.Box.InlineLevel:
                    {
                        // [dom-layout] block-in-inline: a line of its own
                        var (cmn, cmx) = Contribution(it.Box);
                        maxLine = MathF.Max(maxLine, MathF.Max(line, cmx));
                        line = 0;
                        minW = MathF.Max(minW, MathF.Max(word, cmn));
                        word = 0;
                        lineStart = true;
                        break;
                    }
                case ItemKind.Atomic:
                    {
                        var (cmn, cmx) = Contribution(it.Box);
                        // atomic inlines are break opportunities on both sides (when wrapping)
                        if (cs.Wraps)
                        {
                            minW = MathF.Max(minW, word);
                            word = 0;
                            minW = MathF.Max(minW, cmn);
                        }
                        else
                            word += cmx;
                        line += cmx;
                        lineStart = false;
                        break;
                    }
                case ItemKind.Break:
                    maxLine = MathF.Max(maxLine, line);
                    line = 0;
                    minW = MathF.Max(minW, word);
                    word = 0;
                    lineStart = true;
                    break;
                case ItemKind.Float:
                    {
                        // [dom-layout] a float's max-content sits on the line next to the inline content
                        var (cmn, cmx) = Contribution(it.Box);
                        minW = MathF.Max(minW, cmn);
                        line += cmx;
                        break;
                    }
                case ItemKind.Text:
                    {
                        var t = it.Text;
                        var sh = it.Shaped!;
                        bool wraps = it.Box.Style.Wraps;
                        bool collapsible = !it.Box.Style.PreservesSpaces;
                        // [dom-layout] overflow-wrap: anywhere / word-break: break-word: any character may end a line for min-content
                        bool anywhere = wraps && (it.Box.Style.OverflowWrap == OverflowWrap.Anywhere || it.Box.Style.WordBreak == WordBreak.BreakWord);
                        if (anywhere)
                            for (int q = 0; q < t.Length; q++)
                                if (!(collapsible && t[q] == ' ') && t[q] != '\n')
                                    minW = MathF.Max(minW, sh.X[q + 1] - sh.X[q]);
                        int s = 0;
                        for (int k = 0; k <= t.Length; k++)
                        {
                            bool end = k == t.Length;
                            bool forced = !end && t[k] == '\n';
                            bool brk = !end && !forced && wraps && it.BreakAfter![k];
                            if (!(end || forced || brk))
                                continue;
                            int e = forced ? k : k + (end ? 0 : 1);
                            // piece [s, e): width without trailing collapsible spaces for min-content
                            int q = e;
                            if (collapsible)
                            while (q > s && t[q - 1] == ' ')
                                q--;
                            int st = s;
                            if (lineStart && collapsible)
                            while (st < q && t[st] == ' ')
                                st++;
                            float wNoTrail = sh.X[q] - sh.X[st];
                            float wFull = sh.X[e] - sh.X[st];
                            word += anywhere ? 0 : wNoTrail;
                            if (brk || forced || end)
                            {
                                if (brk || forced)
                                {
                                    minW = MathF.Max(minW, word);
                                    word = 0;
                                }
                                else if (!anywhere)
                                    word += wFull - wNoTrail;   // trailing spaces at the item end don't close the word (next item may continue it)
                            }
                            line += forced ? wNoTrail : (end ? wFull : wFull);
                            if (q > st)
                                lineStart = false;
                            if (forced)
                            {
                                maxLine = MathF.Max(maxLine, line - (sh.X[e] - sh.X[q]));
                                line = 0;
                                lineStart = true;
                            }
                            s = forced ? k + 1 : e;
                            if (end)
                                break;
                        }
                        break;
                    }
            }
        }
        if (!DOM.newerBrowserRules)
            minW = MathF.Max(minW, word);
        maxLine = MathF.Max(maxLine, line);
        // trailing collapsible spaces at the end of the content hang
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var it = items[i];
            if (it.Kind != ItemKind.Text)
            {
                if (it.Kind is ItemKind.Open or ItemKind.Close or ItemKind.OutOfFlow)
                    continue;
                break;
            }
            if (it.Box.Style.PreservesSpaces || it.Text.Length == 0)
                break;
            int e = it.Text.Length, q = e;
            while (q > 0 && it.Text[q - 1] == ' ')
                q--;
            maxLine -= it.Shaped!.X[e] - it.Shaped.X[q];
            if (!it.Box.Style.Wraps)
                word -= it.Shaped.X[e] - it.Shaped.X[q];   // [underhock] (counted below with the newer rules only)
            if (q > 0)
                break;
        }
        if (DOM.newerBrowserRules)
            minW = MathF.Max(minW, word);
        return (LUCeil(minW), LUCeil(MathF.Max(0, maxLine)));
    }

    // ── replaced elements ─────────────────────────────────────────────────────────

    /// <summary>Natural content size of a replaced element (width, height); ratio stored on the box.</summary>
    internal static (float w, float h) ReplacedIntrinsic(LayoutBox b)
    {
        var e = b.Element;
        var cs = b.Style;
        float w = 0, h = 0;
        switch (e)
        {
            case HTMLImageElement img:
                {
                    var r = img._res;
                    if (r != null && !r.Failed)
                    {
                        w = r.Width;
                        h = r.Height;
                    }
                    // [dom-fixes] the width / height attributes are CSS size hints (Css/HtmlHints.cs); without a decoded image they
                    // still give the ratio (HTML "map to the aspect-ratio property": aspect-ratio: auto w / h)
                    else if (int.TryParse(img.getAttribute("width"), out var aw) && int.TryParse(img.getAttribute("height"), out var ah) && aw > 0 && ah > 0)
                    {
                        b.IntrinsicW = 0;
                        b.IntrinsicH = 0;
                        b.IntrinsicRatio = (float)aw / ah;
                        b.SizelessRatio = false;
                        return (0, 0);
                    }
                    break;
                }
            case HTMLCanvasElement cv:
                w = cv.width;
                h = cv.height;
                break;
            case HTMLWebViewElement:   // [web-view] like an iframe: the default object size, no natural ratio
                b.IntrinsicW = 300;
                b.IntrinsicH = 150;
                b.IntrinsicRatio = 0;
                b.SizelessRatio = false;
                return (300, 150);
            case SVGSVGElement svg:
                {
                    w = SvgLen(svg.getAttribute("width"), float.NaN);
                    h = SvgLen(svg.getAttribute("height"), float.NaN);
                    var vb = svg.getAttribute("viewBox")?.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                    float vw = 0, vh = 0;
                    if (vb is { Length: 4 })
                    {
                        float.TryParse(vb[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out vw);
                        float.TryParse(vb[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out vh);
                    }
                    // SVG in HTML (Chrome): no width / height attributes = no natural size; the viewBox gives a natural ratio
                    // (auto width then fills the available width), else the default object size 300×150 with no ratio
                    bool ratio = vw > 0 && vh > 0;
                    if (float.IsNaN(w) && float.IsNaN(h))
                    {
                        if (ratio)
                        {
                            b.IntrinsicW = 0;
                            b.IntrinsicH = 0;
                            b.IntrinsicRatio = vw / vh;
                            b.SizelessRatio = true;
                            return (0, 0);
                        }
                        w = 300;
                        h = 150;
                    }
                    else if (float.IsNaN(w))
                        w = ratio ? h * vw / vh : 300;
                    else if (float.IsNaN(h))
                        h = ratio ? w * vh / vw : 150;
                    b.SizelessRatio = false;
                    b.IntrinsicW = w;
                    b.IntrinsicH = h;
                    // [dom-layout] both width and height given: their ratio (Blink's LayoutSVGRoot), else the viewBox's
                    bool both = !float.IsNaN(SvgLen(svg.getAttribute("width"), float.NaN)) && !float.IsNaN(SvgLen(svg.getAttribute("height"), float.NaN));
                    b.IntrinsicRatio = both && h > 0 ? w / h : ratio ? vw / vh : 0;
                    return (w, h);
                }
            case HTMLInputElement inp:
                {
                    var f = FontFor(cs);
                    switch (inp.type)
                    {
                        case "range":
                            w = 129;
                            h = 16;
                            break;
                        case "checkbox":
                        case "radio":
                            w = 13;
                            h = 13;
                            break;
                        case "color":
                            w = 50;
                            h = 27;
                            break;
                        default:
                            w = TextFieldWidth(inp, cs, f);   // [dom-fixes] Blink's per-font text control width
                            h = FieldLineHeight(cs, f);
                            break;
                    }
                    break;
                }
            case HTMLSelectElement sel:
                {
                    var f = FontFor(cs);
                    float widest = 0;
                    foreach (var o in sel.options)
                        widest = MathF.Max(widest, TextShaper.Shape(o.text, f, cs.LetterSpacing, cs.WordSpacing, true).Width);
                    // Blink's menulist inner padding (appearance auto): 4px start, 12px end (1 + the arrow), 1px top / bottom
                    bool themed = cs.Appearance != Appearance.None;
                    w = MathF.Ceiling(widest) + (themed ? 16 : 0);
                    h = themed ? LUFloor(f.NormalLineHeight) + 2 : UsedLineHeight(cs, f);   // the theme resets line-height to normal
                    break;
                }
            case HTMLTextAreaElement ta:
                {
                    var f = FontFor(cs);
                    // [dom-fixes] Blink: cols × the average character width (rounded up), plus the scrollbar when it can scroll
                    w = MathF.Ceiling(ta.cols * AvgCharWidth(cs, f) - 1e-3f) + (cs.OverflowY is Css.Overflow.Auto or Css.Overflow.Scroll ? 16 : 0);
                    h = ta.rows * UsedLineHeight(cs, f);
                    break;
                }
        }
        b.IntrinsicW = w;
        b.IntrinsicH = h;
        b.IntrinsicRatio = h > 0 && w > 0 ? w / h : 0;
        return (w, h);
    }

    // ── [dom-fixes] text control intrinsic widths (Blink's LayoutTextControl, measured against Chrome on macOS) ──

    /// <summary>Families whose OS/2 average character width Blink distrusts (WebKit's list): their controls are sized by the
    /// width of "0", with no extra.</summary>
    private static readonly HashSet<string> InvalidAvgCharWidth = new(StringComparer.OrdinalIgnoreCase)
    {
        "American Typewriter", "Arial Hebrew", "Chalkboard", "Cochin", "Corsiva Hebrew", "Courier", "Euphemia UCAS", "Geneva",
        "Gill Sans", "Hei", "Helvetica", "Hoefler Text", "InaiMathi", "Lucida Grande", "Lucida Sans", "Lucida Sans Typewriter",
        "Marker Felt", "Monaco", "Mshtakan", "New Peninim MT", "Osaka", "Raanana", "STHeiti", "Symbol", "Times", "Apple Braille",
        "Apple LiGothic", "Apple LiSung", "Apple Symbols", "AppleGothic", "AppleMyungjo", "#GungSeo", "#HeadLineA", "#PCMyungjo", "#PilGi",
    };

    private static bool ValidAvgCharWidth(ComputedStyle cs)
    {
        var fam = cs.FontFamily.Length > 0 ? cs.FontFamily[0].Trim('"', '\'', ' ') : "";
        return fam.Length > 0 && fam[0] != '.' && !InvalidAvgCharWidth.Contains(fam);
    }

    /// <summary>The character width text controls are sized by: the width of "x" (Chrome on macOS: the font's average character
    /// width falls back to it), rounded up when its fraction is ½ or more; "0" for the distrusted families.</summary>
    private static float AvgCharWidth(ComputedStyle cs, FontInfo f)
    {
        if (!ValidAvgCharWidth(cs))
            return TextShaper.Shape("0", f, 0, 0, false).Width;
        float x = TextShaper.Shape("x", f, 0, 0, false).Width;
        return MathF.Max(x, MathF.Round(x, MidpointRounding.AwayFromZero));
    }

    /// <summary>A single-line text control's content width: <c>size</c> (number: 20, or the digits its min / max / step need plus
    /// the spin button) average characters, plus (max character width − average) for trusted fonts, the max being the ascent.</summary>
    private static float TextFieldWidth(HTMLInputElement inp, ComputedStyle cs, FontInfo f)
    {
        int factor = inp.size;
        float deco = 0;
        if (inp.type == "number")
        {
            factor = 20;
            if (inp.step != "any" && double.TryParse(inp.min, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lo)
                && double.TryParse(inp.max, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hi))
            {
                int frac = double.TryParse(inp.step, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var st) && st > 0
                    ? Math.Max(0, (st.ToString("R", System.Globalization.CultureInfo.InvariantCulture).Split('.') is { Length: 2 } sp ? sp[1].Length : 0)) : 0;
                int Digits(double v) => Math.Truncate(Math.Abs(v)).ToString("F0", System.Globalization.CultureInfo.InvariantCulture).Length + (v < 0 ? 1 : 0) + (frac > 0 ? frac + 1 : 0);
                factor = Math.Max(Digits(lo), Digits(hi));
                deco = 11;   // the inner spin button (Chrome macOS)
            }
        }
        float cw = AvgCharWidth(cs, f);
        float w = MathF.Ceiling(cw * factor - 1e-3f);
        if (ValidAvgCharWidth(cs))
            w = MathF.Round(w + (f.Ascent - cw), MidpointRounding.AwayFromZero);
        return w + deco;
    }

    private static float SvgLen(string? v, float def)
    {
        if (string.IsNullOrWhiteSpace(v))
            return def;
        v = v.Trim();
        if (v.EndsWith("px"))
            v = v[..^2];
        if (v.EndsWith("%"))
            return def;
        return float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : def;
    }

    private static bool IsFormControlBox(LayoutBox b) => b.Element is HTMLInputElement or HTMLSelectElement or HTMLTextAreaElement;

    /// <summary>[dom-fixes] A form control laid out as a "widget": replaced in the engine (its natural size comes from the
    /// control), but aligned like a non-replaced box (stretches in grid / flex) — Blink's form controls are block containers.
    /// An image button is a real replaced element.</summary>
    internal static bool IsWidgetBox(LayoutBox b) => b.Kind == BoxKind.Replaced && b.Element is HTMLSelectElement or HTMLTextAreaElement or HTMLInputElement { type: not "image" };

    /// <summary>Used border-box width of a replaced element (CSS 2.1 §10.3.2 with min / max).</summary>
    private static float ReplacedWidth(LayoutBox b, LayoutConstraint c)
    {
        var cs = b.Style;
        var (iw, ih) = ReplacedIntrinsic(b);
        float edgesH = HorizEdges(b), edgesV = VertEdges(b);
        float spec = SpecToBorder(b, cs.Width, c.CbW, true);
        if (!float.IsNaN(spec))
            return ClampSize(b, spec, c.CbW, true);
        // auto width: from the height through the ratio, else the natural width
        float hSpec = SpecToBorder(b, cs.Height, c.CbH, false);
        float cw;
        if (!float.IsNaN(hSpec) && b.IntrinsicRatio > 0 && !IsFormControlBox(b))
            cw = (hSpec - edgesV) * b.IntrinsicRatio;
        else if (b.SizelessRatio)
            cw = MathF.Max(0, c.AvailW - edgesH - b.MarginLeft - b.MarginRight);   // [svg] no natural width: fill
        else
            cw = iw;
        if (cs.Width.Unit == LU.Stretch)
            cw = c.AvailW - edgesH - b.MarginLeft - b.MarginRight;
        return ClampSize(b, cw + edgesH, c.CbW, true);
    }

    private static float ReplacedHeight(LayoutBox b, LayoutConstraint c, float borderW)
    {
        var cs = b.Style;
        float edgesH = HorizEdges(b), edgesV = VertEdges(b);
        float spec = SpecToBorder(b, cs.Height, c.CbH, false);
        if (!float.IsNaN(spec))
            return ClampSize(b, spec, c.CbH, false);
        float ch;
        bool widthFromSpec = !float.IsNaN(SpecToBorder(b, cs.Width, c.CbW, true)) || !float.IsNaN(c.FixedW);
        if (b.IntrinsicRatio > 0 && !IsFormControlBox(b) && (widthFromSpec || b.SizelessRatio || Math.Abs(borderW - edgesH - b.IntrinsicW) > 0.01f))
            ch = (borderW - edgesH) / b.IntrinsicRatio;
        else
            ch = b.IntrinsicH;
        return ClampSize(b, ch + edgesV, c.CbH, false);
    }

    /// <summary>Baselines of replaced boxes: text controls use their text baseline; images have none.</summary>
    private static void ReplacedBaseline(LayoutBox b)
    {
        // [dom-layout] a textarea (overflow: auto) sits on its bottom margin edge like any scrolling inline-block (Chrome)
        if (b.Element is HTMLInputElement { IsTextLike: true } or HTMLSelectElement)
        {
            var f = FontFor(b.Style);
            float lh = b.Element is HTMLInputElement ? FieldLineHeight(b.Style, f) : UsedLineHeight(b.Style, f);
            float contentH = b.ContentH;
            float lineTop = b.BorderT + b.PadT + (b.Element is HTMLTextAreaElement ? 0 : MathF.Max(0, (contentH - lh) / 2));
            b.FirstBaseline = b.LastBaseline = LUFloor(lineTop + RootAscent(f, lh));
        }
        else
            b.FirstBaseline = b.LastBaseline = float.NaN;
    }
}

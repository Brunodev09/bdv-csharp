using System.Text;
using BdvEngine.Dom.Css;
using BdvEngine.Dom.Typography;

namespace BdvEngine.Dom.Layout;

using TextAlign = BdvEngine.Dom.Css.TextAlign;
using TextTransform = BdvEngine.Dom.Css.TextTransform;

internal static partial class LayoutEngine
{
    private enum ItemKind : byte
    {
        Text, Open, Close, Atomic, Break, OutOfFlow, Float, BlockBreak
    }

    private sealed class InlineItem
    {
        public ItemKind Kind;
        public LayoutBox Box = null!;          // text box / inline box / atomic / br / out-of-flow
        public string Text = "";               // collapsed, transformed text
        public ShapedText? Shaped;
        public FontInfo? Font;
        public bool[]? BreakAfter;             // soft wrap opportunity after char i
        public float Width;                    // open / close: edge widths; atomic: margin-box width
    }

    /// <summary>An unbreakable piece of a line: [S, E) of a text item, or a whole non-text item.</summary>
    private struct Atom
    {
        public int Item, S, E;
        public float W;           // width excluding trailing collapsible spaces
        public float TrailW;      // width of the trailing collapsible spaces
        public bool BreakAfter;   // a soft wrap opportunity follows
        public bool Forced;       // a forced break follows (br, preserved newline)
    }

    private struct Run
    {
        public int Item, S, E;
        public float X, W;
    }

    [ThreadStatic] private static List<InlineItem>? _items;

    /// <summary>Inline formatting context of block container <paramref name="b"/>: build items, break lines, align.
    /// Returns the content height.</summary>
    private static float InlineLayout(LayoutBox b, float contentW, float cbH)
    {
        var items = new List<InlineItem>();
        CollectItems(b, b, items);
        // white space collapsing across items, text-transform, shaping
        CollapseAndShape(items, b);

        // clear previous fragments of inline / text boxes
        foreach (var it in items)
            if (it.Kind is ItemKind.Text or ItemKind.Open)
            {
                it.Box.Fragments ??= new List<Fragment>();
                it.Box.Fragments.Clear();
                it.Box.IfcRoot = b;
            }

        // atoms
        var atoms = new List<Atom>();
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            switch (it.Kind)
            {
                case ItemKind.Text:
                    {
                        var t = it.Text;
                        if (t.Length == 0)
                            continue;
                        var sh = it.Shaped!;
                        bool wraps = it.Box.Style.Wraps;
                        int s = 0;
                        for (int k = 0; k < t.Length; k++)
                        {
                            bool forced = t[k] == '\n';
                            if (forced)
                            {
                                if (k > s)
                                    atoms.Add(MakeAtom(it, i, s, k, false));
                                atoms.Add(new Atom { Item = i, S = k, E = k + 1, W = 0, Forced = true });
                                s = k + 1;
                                continue;
                            }
                            if (wraps && it.BreakAfter![k])
                            {
                                atoms.Add(MakeAtom(it, i, s, k + 1, true));
                                s = k + 1;
                            }
                        }
                        if (s < t.Length)
                            atoms.Add(MakeAtom(it, i, s, t.Length, false));
                        break;
                    }
                case ItemKind.Open:
                case ItemKind.Close:
                    atoms.Add(new Atom { Item = i, S = 0, E = 0, W = it.Width });
                    break;
                case ItemKind.Atomic when !it.Box.InlineLevel:
                    {
                        // [dom-layout] a block inside inline content (block-in-inline, Chrome's LayoutNG): a line of its own, laid out as
                        // an in-flow block at the full width (auto margins centre it)
                        var ab = it.Box;
                        LayoutBlockLevel(ab, new LayoutConstraint(contentW, contentW, cbH), inFlowBlock: true);
                        it.Width = 0;
                        if (atoms.Count > 0 && !atoms[^1].Forced)
                        {
                            items.Add(new InlineItem { Kind = ItemKind.BlockBreak, Box = ab });
                            atoms.Add(new Atom { Item = items.Count - 1, W = 0, Forced = true });
                        }
                        atoms.Add(new Atom { Item = i, W = 0, Forced = true });
                        break;
                    }
                case ItemKind.Atomic:
                    {
                        var ab = it.Box;
                        LayoutBlockLevel(ab, new LayoutConstraint(contentW, contentW, cbH), inFlowBlock: false);
                        it.Width = ab.MarginLeft + ab.W + ab.MarginRight;
                        // break opportunities around atomic inlines (like U+FFFC), unless white-space forbids wrapping
                        bool wr = b.Style.Wraps;
                        if (wr && atoms.Count > 0 && !atoms[^1].Forced)
                        {
                            var last = atoms[^1];
                            last.BreakAfter = true;
                            atoms[^1] = last;
                        }
                        atoms.Add(new Atom { Item = i, W = it.Width, BreakAfter = wr });
                        break;
                    }
                case ItemKind.Break:
                    atoms.Add(new Atom { Item = i, W = 0, Forced = true });
                    break;
                case ItemKind.OutOfFlow:
                case ItemKind.Float:
                    atoms.Add(new Atom { Item = i, W = 0 });
                    break;
            }
        }
        // [dom-layout] floats in this inline formatting context, or floats of the block formatting context around it: lines
        // are broken one at a time in the space the floats leave (Layout/Floats.cs)
        bool anyClone = false;
        foreach (var it in items)
        if (it.Kind == ItemKind.Open && it.Box.Style.BoxDecorationClone)
        {
            anyClone = true;
            break;
        }
        bool floaty = FloatsActive;
        if (!floaty)
        foreach (var it in items)
        if (it.Kind == ItemKind.Float)
        {
            floaty = true;
            break;
        }

        // ── line breaking (greedy) ──
        var cs = b.Style;
        float indent = cs.TextIndent.Resolve(contentW);
        var lines = new List<(int from, int to, bool forcedEnd)>();
        if (!floaty)
        {
            bool balances = DOM.newerBrowserRules && cs.BalancesLines && !anyClone;
            var untouched = balances ? new List<Atom>(atoms) : null;   // breaking changes the atoms
            lines = BreakLines(atoms, items, cs, contentW, indent);
            if (balances && lines.Count is > 1 and <= MostBalancedLines && !untouched!.Any(atom => atom.Forced))
            {
                atoms = untouched!;
                lines = BalanceLines(atoms, items, cs, contentW, indent);
            }
        }

        // ── per line: positions, vertical alignment ──
        var rootFont = FontFor(cs);
        float rootLH = UsedLineHeight(cs, rootFont);
        b.Lines = new List<LineBox>();
        float y = 0;
        float contentX = b.ContentX, contentY = b.ContentY;
        bool ellipsis = cs.TextOverflow == TextOverflow.Ellipsis && (cs.OverflowX != Overflow.Visible);
        var open = new List<LayoutBox>();             // inline boxes open across line ends (outermost first)
        var boxShift = new Dictionary<LayoutBox, float>();
        float BaselineOf(LayoutBox ib)
        {
            if (ib == b || ib.Kind != BoxKind.Inline)
                return 0;
            if (boxShift.TryGetValue(ib, out var v))
                return v;
            var parent = ib.Parent ?? b;
            float pb = parent.Kind == BoxKind.Inline ? BaselineOf(parent) : 0;
            var pcs = parent.Kind == BoxKind.Inline ? parent.Style : cs;
            float shift = VerticalShift(ib.Style, FontFor(pcs), pcs, out _);
            v = pb + shift;
            boxShift[ib] = v;
            return v;
        }
        LayoutBox? lastBlockLine = null;
        int lastBlockLineIndex = -1;
        float PlaceLine(int li, int from, int to, bool forcedEnd, bool isLastLine, float lineLeft, float lineWidth)
        {
            var runs = new List<(int atom, float x, float w)>();
            float x = li == 0 ? indent : 0;
            // [dom-layout] box-decoration-break: clone — a box continued from the previous line starts this one with its edges
            foreach (var ib in open)
            if (ib.Style.BoxDecorationClone)
                x += ib.BorderL + ib.PadL;
            // [dom-layout] the line's last text atom: its collapsible trailing spaces hang even when closing tags, a <br> or a
            // block-in-inline break follow it
            int lastText = to - 1;
            while (lastText >= from && items[atoms[lastText].Item].Kind is ItemKind.Close or ItemKind.Open or ItemKind.Break or ItemKind.BlockBreak or ItemKind.OutOfFlow or ItemKind.Float)
                lastText--;
            for (int k = from; k < to; k++)
            {
                var a = atoms[k];
                float w = a.W + (k == to - 1 || k == lastText && items[a.Item].Kind == ItemKind.Text && !items[a.Item].Box.Style.PreservesSpaces ? 0 : a.TrailW);
                if (k == to - 1 && items[a.Item].Kind == ItemKind.Text && items[a.Item].Box.Style.WhiteSpace is WhiteSpace.Pre or WhiteSpace.BreakSpaces)
                    w += a.TrailW;
                runs.Add((k, x, w));
                x += w;
            }
            // trailing close tags after hanging spaces: their edges still count
            float lineW = x;
            if (anyClone)
            {
                // [dom-layout] box-decoration-break: clone boxes still open at the line end add their end edges
                var endOpen = new HashSet<LayoutBox>(open);
                foreach (var (ak, _, _) in runs)
                {
                    var it = items[atoms[ak].Item];
                    if (it.Kind == ItemKind.Open)
                        endOpen.Add(it.Box);
                    else if (it.Kind == ItemKind.Close)
                        endOpen.Remove(it.Box);
                }
                if (!isLastLine || forcedEnd)
                foreach (var ib in endOpen)
                if (ib.Style.BoxDecorationClone)
                    lineW += ib.PadR + ib.BorderR;
            }
            float free = lineWidth - lineW;
            var ta = cs.TextAlign;
            bool isLast = isLastLine || forcedEnd;
            if (ta == TextAlign.Justify && isLast)
                ta = TextAlign.Start;
            float off = ta switch
            {
                TextAlign.Right or TextAlign.End => free,
                TextAlign.Center => LUFloor(free / 2),
                TextAlign.Start when cs.Rtl => free,
                _ => 0,
            };
            if (off < 0 && !cs.Rtl)
                off = 0;   // [dom-fixes] a line too long for its box starts at the start edge, centred or not (CSS Text 3, Blink's LineOffsetForTextAlign)
            float justifyExtra = 0;
            // [dom-fixes] text-align: justify (Blink's ShapeResultSpacing): the free space is shared equally by the line's
            // expansion opportunities — every space / no-break space / tab, except the spaces that hang at the line's end
            int Opportunities(int ak)
            {
                var a = atoms[ak];
                var it = items[a.Item];
                if (it.Kind != ItemKind.Text)
                    return 0;
                int e = a.E;
                if (ak >= lastText && !it.Box.Style.PreservesSpaces)
                while (e > a.S && it.Text[e - 1] == ' ')
                    e--;
                int n = 0;
                for (int q = a.S; q < e; q++)
                if (it.Text[q] is ' ' or '\u00A0' or '\t')
                    n++;
                return n;
            }
            if (ta == TextAlign.Justify && free > 0)
            {
                int spaces = 0;
                foreach (var (ak, _, _) in runs)
                    spaces += Opportunities(ak);
                if (spaces > 0)
                    justifyExtra = free / spaces;
                else
                    ta = TextAlign.Start;   // nothing to expand: the line starts at the start edge
            }

            // ── vertical metrics relative to the root baseline (0) ──
            float top = -RootAscent(rootFont, rootLH), bottom = rootLH + top;
            bool hasContent = false;
            var present = new List<LayoutBox>(open);
            foreach (var (ak, _, _) in runs)
            {
                var it = items[atoms[ak].Item];
                if (it.Kind == ItemKind.Open)
                    present.Add(it.Box);
            }
            var topAligned = new List<float>();
            LayoutBox? blockLine = null;   // [dom-layout] block-in-inline
            foreach (var ib in present)
            {
                var f = FontFor(ib.Style);
                float lh = UsedLineHeight(ib.Style, f);
                float asc = RootAscent(f, lh);
                if (ib.Style.VerticalAlign is VAlign.Top or VAlign.Bottom)
                {
                    topAligned.Add(lh);
                    continue;
                }
                float sh = BaselineOf(ib);
                top = MathF.Min(top, sh - asc);
                bottom = MathF.Max(bottom, sh - asc + lh);
                if (ib.PadL + ib.PadR + ib.BorderL + ib.BorderR + ib.MarginLeft + ib.MarginRight > 0)
                    hasContent = true;
            }
            foreach (var (ak, _, _) in runs)
            {
                var a = atoms[ak];
                var it = items[a.Item];
                switch (it.Kind)
                {
                    case ItemKind.Text:
                        if (a.E > a.S && !IsAllCollapsibleSpace(it, a.S, a.E))
                            hasContent = true;
                        // line-height: normal includes the metrics of the fallback fonts the text uses (Blink's
                        // AccumulateUsedFonts: ascent / descent plus half the line gap each side)
                        if (it.Shaped?.Fallbacks is { } fbs && a.E > a.S && it.Font != null)
                        {
                            var owner = it.Box.Parent!.Kind == BoxKind.Inline ? it.Box.Parent : b;
                            var ocs = owner == b ? cs : owner.Style;
                            if (ocs.LineHeightPx < 0 && ocs.VerticalAlign is not (VAlign.Top or VAlign.Bottom))
                            {
                                float sh = BaselineOf(owner);
                                foreach (var ff in fbs)
                                {
                                    bool used = false;
                                    for (int q = a.S; q < a.E && !used; q++)
                                        used = ReferenceEquals(it.Shaped.Face[q], ff);
                                    if (!used)
                                        continue;
                                    var (fa, fd, fg) = Canvas2D.BlinkMetrics(ff, Typography.ColorGlyphs.MetricsSize(ff, it.Font.Size));   // [dom-text] (Apple Color Emoji: its effective size)
                                    float half = MathF.Floor((float)fg / 2);
                                    top = MathF.Min(top, sh - (float)fa - half);
                                    bottom = MathF.Max(bottom, sh + (float)fd + ((float)fg - half));
                                }
                            }
                        }
                        break;
                    case ItemKind.Break:
                        hasContent = true;
                        break;
                    case ItemKind.Atomic when !it.Box.InlineLevel:
                        hasContent = true;
                        blockLine = it.Box;
                        break;
                    case ItemKind.Atomic:
                        {
                            hasContent = true;
                            var ab = it.Box;
                            float mh = ab.MarginTop + ab.H + ab.MarginBottom;
                            if (ab.Style.VerticalAlign is VAlign.Top or VAlign.Bottom)
                            {
                                topAligned.Add(mh);
                                break;
                            }
                            float asc = AtomicAscent(ab);
                            var parent = ab.Parent!.Kind == BoxKind.Inline ? ab.Parent : b;
                            float pb = BaselineOf(parent);
                            var pcs = parent == b ? cs : parent.Style;
                            float shift = VerticalShift(ab.Style, FontFor(pcs), pcs, out bool middle, mh);
                            float t = middle ? pb + shift - mh / 2 : pb + shift - asc;
                            boxShift[ab] = t;   // margin-box top relative to the root baseline
                            top = MathF.Min(top, t);
                            bottom = MathF.Max(bottom, t + mh);
                            break;
                        }
                }
            }
            if (li == 0 && b.MarkerAscent > 0 && hasContent)
                top = MathF.Min(top, -b.MarkerAscent);   // [dom-layout] outside ::marker
            float blockTopMargin = 0;
            if (blockLine != null)
            {
                // a block-in-inline line is its margin box; as the first content of a root whose top margin collapses, its top
                // margin escapes like a first block child's
                blockTopMargin = blockLine.MarginTop;
                if (y == 0 && b.Lines.All(l => l.Height == 0) && !IsBfcRoot(b) && b.BorderT == 0 && b.PadT == 0)
                {
                    var esc = Strut.Of(blockLine.MarginTop);
                    esc.Add(blockLine.EscTop);
                    b.EscTop = esc;
                    blockTopMargin = 0;
                }
                top = 0;
                bottom = blockTopMargin + blockLine.H + blockLine.MarginBottom;
                topAligned.Clear();
            }
            float lineH = bottom - top;
            foreach (var h in topAligned)
            if (h > lineH)
            {
                bottom = top + h;
                lineH = h;
            }
            bool emptyLine = !hasContent;
            float baseline = LUFloor(-top);
            lineH = emptyLine ? 0 : LUFloor(bottom - top);
            if (emptyLine)
                baseline = 0;
            var lb = new LineBox { Top = contentY + y, Height = lineH, Baseline = contentY + y + baseline, Width = lineW, Left = contentX + lineLeft + off };
            b.Lines.Add(lb);
            if (blockLine != null)
            {
                lastBlockLine = blockLine;
                lastBlockLineIndex = b.Lines.Count - 1;
            }

            // ── place ──
            float lineStartX = contentX + lineLeft + off;
            var fragAt = new Dictionary<LayoutBox, int>();
            void StartFrag(LayoutBox ib, float fx, bool first)
            {
                var f = FontFor(ib.Style);
                float bl = lb.Baseline + BaselineOf(ib);
                ib.Fragments!.Add(new Fragment
                {
                    X = fx,
                    Y = bl - f.Ascent - ib.PadT - ib.BorderT,
                    W = 0,
                    H = f.Ascent + f.Descent + ib.PadT + ib.PadB + ib.BorderT + ib.BorderB,
                    Baseline = bl,
                    Line = li,
                    First = first,
                    Font = f,
                    Ascent = f.Ascent,
                    Descent = f.Descent,
                });
                fragAt[ib] = ib.Fragments.Count - 1;
            }
            foreach (var ib in open)
                StartFrag(ib, lineStartX + CloneLeft(open, ib), ib.Style.BoxDecorationClone);
            float jx = 0;
            foreach (var (ak, rx, rw) in runs)
            {
                var a = atoms[ak];
                var it = items[a.Item];
                float ax = lineStartX + rx + jx;
                switch (it.Kind)
                {
                    case ItemKind.Text:
                        {
                            if (a.E <= a.S)
                                break;
                            var owner = it.Box.Parent!.Kind == BoxKind.Inline ? it.Box.Parent : b;
                            float bl = lb.Baseline + BaselineOf(owner);
                            var f = it.Font!;
                            float fw = rw;
                            int opp = justifyExtra > 0 ? Opportunities(ak) : 0;
                            if (opp > 0 && it.Shaped != null)
                            {
                                // [dom-fixes] justified: one fragment per stretch ending after an opportunity, each widened by the
                                // extra space (the glyphs after an expanded space move right; decorations stay continuous)
                                int seg = a.S, left = opp;
                                float sx = ax, used = 0;
                                for (int q = a.S; q < a.E && left > 0; q++)
                                {
                                    if (it.Text[q] is not (' ' or '\u00A0' or '\t'))
                                        continue;
                                    float nat = it.Shaped.X[q + 1] - it.Shaped.X[seg];
                                    it.Box.Fragments!.Add(new Fragment
                                    {
                                        X = sx,
                                        Y = bl - f.Ascent,
                                        W = nat + justifyExtra,
                                        H = f.Ascent + f.Descent,
                                        Baseline = bl,
                                        Line = li,
                                        Start = seg,
                                        End = q + 1,
                                        Shaped = it.Shaped,
                                        Font = f,
                                        Ascent = f.Ascent,
                                        Descent = f.Descent,
                                    });
                                    lb.Items.Add((it.Box, it.Box.Fragments.Count - 1));
                                    sx += nat + justifyExtra;
                                    used += nat;
                                    seg = q + 1;
                                    left--;
                                }
                                if (seg < a.E)
                                {
                                    it.Box.Fragments!.Add(new Fragment
                                    {
                                        X = sx,
                                        Y = bl - f.Ascent,
                                        W = MathF.Max(0, rw - used),
                                        H = f.Ascent + f.Descent,
                                        Baseline = bl,
                                        Line = li,
                                        Start = seg,
                                        End = a.E,
                                        Shaped = it.Shaped,
                                        Font = f,
                                        Ascent = f.Ascent,
                                        Descent = f.Descent,
                                    });
                                    lb.Items.Add((it.Box, it.Box.Fragments.Count - 1));
                                }
                                fw = rw + opp * justifyExtra;
                                jx += fw - rw;
                                break;
                            }
                            it.Box.Fragments!.Add(new Fragment
                            {
                                X = ax,
                                Y = bl - f.Ascent,
                                W = fw,
                                H = f.Ascent + f.Descent,
                                Baseline = bl,
                                Line = li,
                                Start = a.S,
                                End = a.E,
                                Shaped = it.Shaped,
                                Font = f,
                                Ascent = f.Ascent,
                                Descent = f.Descent,
                            });
                            lb.Items.Add((it.Box, it.Box.Fragments.Count - 1));
                            jx += fw - rw;
                            break;
                        }
                    case ItemKind.Open:
                        StartFrag(it.Box, ax + it.Box.MarginLeft, true);
                        open.Add(it.Box);
                        break;
                    case ItemKind.Close:
                        {
                            var ib = it.Box;
                            if (fragAt.TryGetValue(ib, out int fi))
                            {
                                var fr = ib.Fragments![fi];
                                fr.W = MathF.Max(0, ax + ib.PadR + ib.BorderR - fr.X);
                                fr.Last = true;
                                ib.Fragments[fi] = fr;
                            }
                            open.Remove(ib);
                            break;
                        }
                    case ItemKind.Atomic when !it.Box.InlineLevel:
                        {
                            var ab = it.Box;
                            ab.X = LUFloor(contentX + ab.MarginLeft);
                            ab.Y = LUFloor(lb.Top + blockTopMargin);
                            ApplyRelativeInFlow(ab, contentW, cbH);
                            lb.Items.Add((ab, -1));
                            break;
                        }
                    case ItemKind.Atomic:
                        {
                            var ab = it.Box;
                            if (ab.Style.VerticalAlign == VAlign.Top)
                                ab.Y = lb.Top + ab.MarginTop;
                            else if (ab.Style.VerticalAlign == VAlign.Bottom)
                                ab.Y = lb.Top + lb.Height - ab.H - ab.MarginBottom;
                            else
                                ab.Y = lb.Baseline + (boxShift.TryGetValue(ab, out var t) ? t : -AtomicAscent(ab)) + ab.MarginTop;
                            ab.X = ax + ab.MarginLeft;
                            ab.Y = LUFloor(ab.Y);
                            ApplyRelativeInFlow(ab, contentW, cbH);
                            lb.Items.Add((ab, -1));
                            break;
                        }
                    case ItemKind.OutOfFlow:
                        it.Box.StaticX = ax;
                        it.Box.StaticY = lb.Top;
                        it.Box.StaticFromInline = true;
                        it.Box.StaticFlex = false;
                        break;
                    case ItemKind.Break:
                        {
                            // [dom-layout] a <br> sits at the end of its line, a zero-width box as tall as its font (Chrome)
                            var brk = it.Box;
                            var owner = brk.Parent != null && brk.Parent.Kind == BoxKind.Inline ? brk.Parent : b;
                            var bf = FontFor(brk.Style);
                            float bl = lb.Baseline + BaselineOf(owner);
                            float ox = 0, oy = 0;
                            for (var p = brk.Parent; p != null && p != b; p = p.Parent)
                            {
                                ox += p.X;
                                oy += p.Y;
                            }
                            brk.X = ax - ox;
                            brk.Y = bl - bf.Ascent - oy;
                            brk.W = 0;
                            brk.H = bf.Ascent + bf.Descent;
                            break;
                        }
                }
            }
            // [dom-layout] a block-in-inline line: the inline boxes around the block cover the line's full width and the block
            if (blockLine != null)
                foreach (var ib in open)
                    if (fragAt.TryGetValue(ib, out int bfi))
                    {
                        var fr = ib.Fragments![bfi];
                        fr.X = contentX;
                        fr.W = contentW;
                        fr.Y = blockLine.Y;
                        fr.H = blockLine.H;
                        ib.Fragments[bfi] = fr;
                    }
            // boxes still open at the line end close their fragment there
            // (box-decoration-break: clone: with their end edges, the innermost first)
            {
                float inner = 0;   // the end edges of cloned boxes nested inside (lineW holds them all)
                for (int oi = open.Count - 1; oi >= 0; oi--)
                {
                    var ib = open[oi];
                    if (blockLine == null && fragAt.TryGetValue(ib, out int fi))
                    {
                        var fr = ib.Fragments![fi];
                        fr.W = MathF.Max(0, lineStartX + lineW + jx - inner - fr.X);
                        if (ib.Style.BoxDecorationClone)
                            fr.Last = true;
                        ib.Fragments[fi] = fr;
                    }
                    if (ib.Style.BoxDecorationClone)
                        inner += ib.PadR + ib.BorderR;
                }
            }

            if (ellipsis && lineW > lineWidth + 0.01f && !cs.Wraps)
                ApplyEllipsis(b, lb, contentX + lineLeft + lineWidth, cs);
            y += lineH;
            return lineH;
        }
        if (!floaty)
        {
            for (int li = 0; li < lines.Count; li++)
            {
                var (from, to, forcedEnd) = lines[li];
                PlaceLine(li, from, to, forcedEnd, li == lines.Count - 1, 0, contentW);
            }
        }
        else
        {
            // [dom-layout] one line at a time beside the floats: a float that fits on the current line goes there (the line
            // shortens), else it waits for the next line; a line whose first piece does not fit beside the floats moves below
            var (ox, oy) = BfcOrigin(b);
            float ifcLeft = ox + contentX, ifcTop = oy + contentY, ifcRight = ifcLeft + contentW;
            var deferred = new List<LayoutBox>();
            var handled = new HashSet<LayoutBox>();
            void Place(LayoutBox f, float atY)
            {
                float sx = ox, sy = oy;
                for (var p = f.Parent; p != null && p != b; p = p.Parent)
                {
                    sx += p.X;
                    sy += p.Y;
                }
                PlaceFloat(f, contentW, cbH, atY, ifcLeft, ifcRight, sx, sy);
            }
            int start = 0, li = 0;
            for (int guard = 0; guard < 1_000_000; guard++)
            {
                foreach (var f in deferred)
                    Place(f, ifcTop + y);
                deferred.Clear();
                float estH = rootLH;
                var (l, r) = _fc != null ? _fc.Range(ifcTop + y, estH, ifcLeft, ifcRight) : (ifcLeft, ifcRight);
                float x0 = li == 0 ? indent : 0, x = x0;
                bool has = false, forced = false, moveDown = false;
                int lastBreak = -1, end = -1;
                for (int ai = start; ai < atoms.Count; ai++)
                {
                    var a = atoms[ai];
                    var it = items[a.Item];
                    if (it.Kind == ItemKind.Float)
                    {
                        var f = it.Box;
                        if (!handled.Add(f))
                            continue;
                        LayoutBlockLevel(f, new LayoutConstraint(contentW, contentW, cbH), inFlowBlock: false);
                        float fw = f.MarginLeft + f.W + f.MarginRight;
                        if (fw <= r - l - x + 0.01f || (!has && x <= x0))
                        {
                            Place(f, ifcTop + y);
                            (l, r) = _fc!.Range(ifcTop + y, estH, ifcLeft, ifcRight);
                        }
                        else
                            deferred.Add(f);
                        continue;
                    }
                    if (a.Forced)
                    {
                        end = ai + 1;
                        forced = true;
                        break;
                    }
                    bool wraps = it.Box.Style.Wraps || it.Kind == ItemKind.Atomic && cs.Wraps;
                    if (!has && it.Kind == ItemKind.Text && a.W == 0 && a.TrailW > 0 && !it.Box.Style.PreservesSpaces)
                    {
                        a.TrailW = 0;
                        atoms[ai] = a;
                        continue;
                    }
                    float avail = r - l;
                    if (!has && x + a.W > avail + 0.01f && _fc != null && (l > ifcLeft || r < ifcRight) && !float.IsPositiveInfinity(_fc.NextBottom(ifcTop + y)))
                    {
                        moveDown = true;
                        break;
                    }
                    if (x + a.W > avail + 0.01f && (!has || lastBreak < start) && SplitOverflowing(atoms, items, ai, x, avail, has))
                    {
                        if (has && ai > 0 && atoms[ai - 1].BreakAfter)
                            lastBreak = ai - 1;
                        ai--;
                        continue;
                    }
                    if (has && x + a.W > avail + 0.01f && lastBreak >= start)
                    {
                        end = lastBreak + 1;
                        break;
                    }
                    x += a.W + a.TrailW;
                    if (a.W > 0 || it.Kind is ItemKind.Atomic)
                        has = true;
                    if (a.BreakAfter && wraps)
                        lastBreak = ai;
                }
                if (moveDown)
                {
                    y = _fc!.NextBottom(ifcTop + y) - ifcTop;
                    continue;
                }
                if (end < 0)
                    end = atoms.Count;
                PlaceLine(li, start, end, forced, end >= atoms.Count, l - ifcLeft, r - l);
                li++;
                start = end;
                if (start >= atoms.Count)
                    break;
            }
            foreach (var f in deferred)
                Place(f, ifcTop + y);
        }
        // [dom-layout] a block-in-inline as the last content: its bottom margin escapes like a last block child's
        if (lastBlockLine != null && b.Lines.Count > 0 && b.Lines.FindLastIndex(l => l.Height > 0) == lastBlockLineIndex
            && !IsBfcRoot(b) && b.BorderB == 0 && b.PadB == 0 && b.Style.Height.IsAuto && lastBlockLine.MarginBottom != 0)
        {
            var esc = Strut.Of(lastBlockLine.MarginBottom);
            esc.Add(lastBlockLine.EscBottom);
            b.EscBottom = esc;
            b.Lines[lastBlockLineIndex].Height -= lastBlockLine.MarginBottom;
            y -= lastBlockLine.MarginBottom;
        }
        // relative offsets of inline boxes / their text are applied visually at paint time (fragments stay in flow)
        if (b.Lines.Count > 0)
        {
            var firstReal = b.Lines.FirstOrDefault(l => l.Height > 0) ?? b.Lines[0];
            var lastReal = b.Lines.LastOrDefault(l => l.Height > 0) ?? b.Lines[^1];
            b.FirstBaseline = firstReal.Baseline;
            b.LastBaseline = lastReal.Baseline;
            if (b.Lines.All(l => l.Height == 0))
            {
                b.FirstBaseline = b.LastBaseline = float.NaN;
            }
        }
        return y;
    }

    /// <summary>Greedy line breaking: each line takes as many atoms as fit into <paramref name="contentW"/>. Changes the atoms
    /// (spaces at a line's start lose their width, words that fit nowhere are cut).</summary>
    private static List<(int from, int to, bool forcedEnd)> BreakLines(List<Atom> atoms, List<InlineItem> items, ComputedStyle cs, float contentW, float indent)
    {
        var lines = new List<(int from, int to, bool forcedEnd)>();
        int start = 0;
        float x = indent;
        bool lineHasContent = false;
        int lastBreak = -1;       // atom index after which we may break
        for (int ai = 0; ai < atoms.Count; ai++)
        {
            var a = atoms[ai];
            if (a.Forced)
            {
                lines.Add((start, ai + 1, true));
                start = ai + 1;
                x = 0;
                lineHasContent = false;
                lastBreak = -1;
                continue;
            }
            bool wraps = items[a.Item].Box.Style.Wraps || items[a.Item].Kind == ItemKind.Atomic && cs.Wraps;
            // leading collapsible white space at the start of a line disappears
            if (!lineHasContent && items[a.Item].Kind == ItemKind.Text && a.W == 0 && a.TrailW > 0 && !items[a.Item].Box.Style.PreservesSpaces)
            {
                // whole atom is spaces: skip its width (keep it in the line for fragment continuity)
                a.TrailW = 0;
                atoms[ai] = a;
                continue;
            }
            // [dom-layout] overflow-wrap: break-word / anywhere (word-break: break-word): a piece that cannot fit on the line
            // by itself breaks between characters
            if (x + a.W > contentW + 0.01f && (!lineHasContent || lastBreak < start) && SplitOverflowing(atoms, items, ai, x, contentW, lineHasContent))
            {
                if (lineHasContent && atoms[ai - 1].BreakAfter)
                    lastBreak = ai - 1;
                ai--;
                continue;
            }
            if (lineHasContent && x + a.W > contentW + 0.01f && lastBreak >= start)
            {
                // break after lastBreak
                lines.Add((start, lastBreak + 1, false));
                start = lastBreak + 1;
                // recompute x for the atoms carried to the new line
                x = 0;
                lineHasContent = false;
                lastBreak = -1;
                for (int k = start; k < ai; k++)
                {
                    var ak = atoms[k];
                    if (!lineHasContent && items[ak.Item].Kind == ItemKind.Text && ak.W == 0)
                    {
                        ak.TrailW = 0;
                        atoms[k] = ak;
                        continue;
                    }
                    x += ak.W + ak.TrailW;
                    lineHasContent |= ak.W > 0 || items[ak.Item].Kind == ItemKind.Atomic;
                    if (ak.BreakAfter)
                        lastBreak = k;
                }
                ai--;   // re-examine this atom on the new line
                continue;
            }
            x += a.W + a.TrailW;
            if (a.W > 0 || items[a.Item].Kind is ItemKind.Atomic)
                lineHasContent = true;
            if (a.BreakAfter && wraps)
                lastBreak = ai;
        }
        if (start < atoms.Count)
            lines.Add((start, atoms.Count, false));
        if (lines.Count == 0)
            lines.Add((0, 0, false));
        return lines;
    }

    private const int MostBalancedLines = 6;   // Blink balances no longer texts

    /// <summary>[underhock] <c>text-wrap: balance</c>, as Blink's score line breaker does it: of all ways to break the text the
    /// one with the least sum of the squares of what each line leaves empty. (Chrome 156 broke 775 random texts of up to six
    /// lines at the same words.)</summary>
    private static List<(int from, int to, bool forcedEnd)> BalanceLines(List<Atom> atoms, List<InlineItem> items, ComputedStyle cs, float contentW, float indent)
    {
        bool IsSpace(int at) => items[atoms[at].Item].Kind == ItemKind.Text && atoms[at].W == 0 && atoms[at].TrailW > 0
            && !items[atoms[at].Item].Box.Style.PreservesSpaces;
        // breaks[i]: a line may start with this atom; the last one is the end of the text
        var breaks = new List<int> { 0 };
        for (int i = 0; i < atoms.Count - 1; i++)
        {
            var item = items[atoms[i].Item];
            bool wraps = item.Box.Style.Wraps || item.Kind == ItemKind.Atomic && cs.Wraps;
            if (atoms[i].BreakAfter && wraps)
                breaks.Add(i + 1);
        }
        breaks.Add(atoms.Count);
        float WidthOf(int from, int to)
        {
            float width = from == 0 ? indent : 0;
            float hanging = 0;   // the spaces at the end take no room
            bool hasContent = false;
            for (int i = from; i < to; i++)
            {
                if (!hasContent && IsSpace(i))
                    continue;
                hasContent = true;
                width += atoms[i].W + atoms[i].TrailW;
                if (atoms[i].W > 0 || atoms[i].TrailW > 0)
                    hanging = atoms[i].TrailW;
            }
            return width - hanging;
        }
        var least = new double[breaks.Count];
        var before = new int[breaks.Count];
        for (int end = 1; end < breaks.Count; end++)
        {
            least[end] = double.PositiveInfinity;
            for (int start = end - 1; start >= 0; start--)
            {
                double empty = contentW - WidthOf(breaks[start], breaks[end]);
                if (empty < -0.01 && start < end - 1)
                    break;
                double score = least[start] + empty * empty;
                if (score < least[end])
                {
                    least[end] = score;
                    before[end] = start;
                }
            }
        }
        var lines = new List<(int from, int to, bool forcedEnd)>();
        for (int end = breaks.Count - 1; end > 0; end = before[end])
            lines.Insert(0, (breaks[before[end]], breaks[end], false));
        // as in BreakLines: a space at a line's start stays in the line without a width
        foreach (var (from, to, _) in lines)
        {
            for (int i = from; i < to && (IsSpace(i) || atoms[i].W == 0 && items[atoms[i].Item].Kind is ItemKind.Open or ItemKind.Close); i++)
                atoms[i] = atoms[i] with { TrailW = 0 };
        }
        return lines;
    }

    /// <summary>[dom-layout] overflow-wrap: break-word / anywhere, word-break: break-word — split the text atom at
    /// <paramref name="ai"/> where it overflows the line (at least one character on an empty line; on a line that already
    /// has content and no break opportunity, a break before the atom). False when the style does not allow it.</summary>
    private static bool SplitOverflowing(List<Atom> atoms, List<InlineItem> items, int ai, float x, float avail, bool lineHasContent)
    {
        var a = atoms[ai];
        var it = items[a.Item];
        if (it.Kind != ItemKind.Text || a.Forced)
            return false;
        var cs = it.Box.Style;
        if (!cs.Wraps || cs.OverflowWrap == OverflowWrap.Normal && cs.WordBreak != WordBreak.BreakWord)
            return false;
        var sh = it.Shaped!;
        int k = a.S;
        while (k < a.E && x + (sh.X[k + 1] - sh.X[a.S]) <= avail + 0.01f)
            k++;
        if (k < a.E && char.IsLowSurrogate(it.Text[k]) && k > a.S)
            k--;
        if (k >= a.E)
            return false;
        if (k == a.S)
        {
            if (!lineHasContent)
            {
                k = a.S + (char.IsHighSurrogate(it.Text[a.S]) && a.S + 2 <= a.E ? 2 : 1);
                if (k >= a.E)
                    return false;
            }
            else
            {
                // nothing of it fits after the content: break before it
                if (ai == 0)
                    return false;
                var p = atoms[ai - 1];
                if (p.BreakAfter)
                    return false;
                p.BreakAfter = true;
                atoms[ai - 1] = p;
                return true;
            }
        }
        atoms[ai] = MakeAtom(it, a.Item, a.S, k, true);
        atoms.Insert(ai + 1, MakeAtom(it, a.Item, k, a.E, a.BreakAfter) with
        {
            Forced = false
        });
        return true;
    }

    /// <summary>[dom-layout] box-decoration-break: clone — where a continued box's fragment starts on a new line: after the
    /// start edges of the cloned boxes around it.</summary>
    private static float CloneLeft(List<LayoutBox> open, LayoutBox ib)
    {
        float x = 0;
        foreach (var o in open)
        {
            if (o == ib)
                break;
            if (o.Style.BoxDecorationClone)
                x += o.BorderL + o.PadL;
        }
        return x;
    }

    private static Atom MakeAtom(InlineItem it, int item, int s, int e, bool breakAfter)
    {
        var sh = it.Shaped!;
        // trailing collapsible spaces
        int k = e;
        bool collapsible = !it.Box.Style.PreservesSpaces;
        if (collapsible)
        while (k > s && it.Text[k - 1] == ' ')
            k--;
        float w = sh.X[k] - sh.X[s];
        float tw = sh.X[e] - sh.X[k];
        if (!collapsible)
        {
            w = sh.X[e] - sh.X[s];
            tw = 0;
        }
        // a preserved space at a soft wrap (pre-wrap) hangs
        if (!collapsible && it.Box.Style.WhiteSpace == WhiteSpace.PreWrap)
        {
            int q = e;
            while (q > s && it.Text[q - 1] == ' ')
                q--;
            w = sh.X[q] - sh.X[s];
            tw = sh.X[e] - sh.X[q];
        }
        return new Atom { Item = item, S = s, E = e, W = w, TrailW = tw, BreakAfter = breakAfter };
    }

    private static bool IsAllCollapsibleSpace(InlineItem it, int s, int e)
    {
        if (it.Box.Style.PreservesSpaces)
            return false;
        for (int i = s; i < e; i++)
        if (it.Text[i] != ' ')
            return false;
        return true;
    }

    private static bool HasVerticalEdges(LayoutBox ib) => ib.PadT + ib.PadB + ib.BorderT + ib.BorderB > 0;

    private static void CollectItems(LayoutBox root, LayoutBox b, List<InlineItem> items)
    {
        foreach (var ch in b.Children)
        {
            if (ch.OutOfFlow)
            {
                items.Add(new InlineItem { Kind = ItemKind.OutOfFlow, Box = ch });
                continue;
            }
            if (ch.IsFloat)
            {
                items.Add(new InlineItem { Kind = ItemKind.Float, Box = ch });
                continue;
            }   // [dom-layout]
            switch (ch.Kind)
            {
                case BoxKind.Text:
                    ch.X = 0;
                    ch.Y = 0;   // text sits in its fragments (IFC-root space)
                    items.Add(new InlineItem { Kind = ItemKind.Text, Box = ch, Text = ch.TextNode != null ? (ch.TextSkip > 0 ? ch.TextNode._data.Substring(Math.Min(ch.TextSkip, ch.TextNode._data.Length)) : ch.TextNode._data) : ch.GeneratedText ?? "" });
                    break;
                case BoxKind.Inline:
                    {
                        ResolveEdges(ch, root.ContentW > 0 ? root.ContentW : 0);
                        ch.NeedsLayout = false;
                        ch.ChildNeedsLayout = false;
                        // inline boxes sit at their relative offset; their fragments / atomic descendants are in the IFC root's space
                        ApplyRelative(ch, root.ContentW, float.NaN);
                        ch.X = ch.RelX;
                        ch.Y = ch.RelY;
                        Paint.Painter.Invalidate(ch);   // its fragments are rebuilt
                        items.Add(new InlineItem { Kind = ItemKind.Open, Box = ch, Width = ch.MarginLeft + ch.BorderL + ch.PadL });
                        CollectItems(root, ch, items);
                        items.Add(new InlineItem { Kind = ItemKind.Close, Box = ch, Width = ch.PadR + ch.BorderR + ch.MarginRight });
                        break;
                    }
                case BoxKind.Break:
                    ch.X = 0;
                    ch.Y = 0;
                    items.Add(new InlineItem { Kind = ItemKind.Break, Box = ch });
                    ch.NeedsLayout = false;
                    break;
                default:
                    items.Add(new InlineItem { Kind = ItemKind.Atomic, Box = ch });
                    break;
            }
        }
    }

    /// <summary>CSS white-space processing across the items, text-transform, then shaping + break opportunities.</summary>
    private static void CollapseAndShape(List<InlineItem> items, LayoutBox root)
    {
        bool prevSpace = true;   // at the line start leading spaces collapse away
        var sb = new StringBuilder();
        foreach (var it in items)
        {
            if (it.Kind == ItemKind.Atomic || it.Kind == ItemKind.Break)
            {
                prevSpace = it.Kind == ItemKind.Break;
                continue;
            }
            if (it.Kind != ItemKind.Text)
                continue;
            var cs = it.Box.Style;
            string src = it.Text;
            sb.Clear();
            switch (cs.WhiteSpace)
            {
                case WhiteSpace.Normal:
                case WhiteSpace.NoWrap:
                    foreach (var ch in src)
                    {
                        char c = ch is '\n' or '\r' or '\t' or '\f' ? ' ' : ch;
                        if (c == ' ')
                        {
                            if (prevSpace)
                                continue;
                            prevSpace = true;
                            sb.Append(' ');
                        }
                        else
                        {
                            prevSpace = false;
                            sb.Append(c);
                        }
                    }
                    break;
                case WhiteSpace.PreLine:
                    for (int i = 0; i < src.Length; i++)
                    {
                        char c = src[i];
                        if (c == '\r')
                            continue;
                        if (c == '\n')
                        {
                            // spaces before a newline are removed
                            while (sb.Length > 0 && sb[^1] == ' ')
                                sb.Length--;
                            sb.Append('\n');
                            prevSpace = true;
                            continue;
                        }
                        if (c is '\t' or '\f')
                            c = ' ';
                        if (c == ' ')
                        {
                            if (prevSpace)
                                continue;
                            prevSpace = true;
                            sb.Append(' ');
                        }
                        else
                        {
                            prevSpace = false;
                            sb.Append(c);
                        }
                    }
                    break;
                default:   // pre, pre-wrap, break-spaces
                    foreach (var ch in src)
                    {
                        if (ch == '\r')
                            continue;
                        sb.Append(ch == '\t' ? new string(' ', Math.Max(1, (int)cs.TabSize)) : ch.ToString());
                    }
                    prevSpace = false;
                    break;
            }
            string t = sb.ToString();
            t = cs.TextTransform switch
            {
                TextTransform.Uppercase => t.ToUpperInvariant(),
                TextTransform.Lowercase => t.ToLowerInvariant(),
                TextTransform.Capitalize => Capitalize(t),
                _ => t,
            };
            it.Text = t;
        }
        // trailing collapsible spaces at the very end are removed by line breaking (they hang)
        foreach (var it in items)
        {
            if (it.Kind != ItemKind.Text)
                continue;
            var cs = it.Box.Style;
            var f = FontFor(cs);
            it.Font = f;
            it.Shaped = TextShaper.Shape(it.Text, f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone, cs.CapsMode, cs.TabularNums);
            it.BreakAfter = BreakOpportunities(it.Text, cs);
        }
    }

    private static string Capitalize(string t)
    {
        var a = t.ToCharArray();
        bool start = true;
        for (int i = 0; i < a.Length; i++)
        {
            if (char.IsLetter(a[i]))
            {
                if (start)
                    a[i] = char.ToUpperInvariant(a[i]);
                start = false;
            }
            else if (char.IsWhiteSpace(a[i]) || a[i] is '-' or '(' or '"')
                start = true;
            else if (!char.IsDigit(a[i]) && a[i] != '\'')
                start = true;
        }
        return new string(a);
    }

    /// <summary>Soft wrap opportunities after each character (spaces, zero-width space, hyphens between letters, em dashes,
    /// CJK ideographs; everywhere for word-break: break-all / overflow-wrap anywhere handled by the line breaker).</summary>
    private static bool[] BreakOpportunities(string t, ComputedStyle cs)
    {
        var r = new bool[t.Length];
        bool breakAll = cs.WordBreak == WordBreak.BreakAll;
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            char n = i + 1 < t.Length ? t[i + 1] : '\0';
            if (c == ' ' || c == '​' || c == '\t')
            {
                r[i] = n != ' ';
                continue;
            }
            if (n == ' ')
                continue;
            if (breakAll && char.IsLetterOrDigit(c) && n != '\0')
            {
                r[i] = true;
                continue;
            }
            if (c == '-' && i > 0 && char.IsLetter(t[i - 1]) && char.IsLetter(n))
            {
                r[i] = true;
                continue;
            }
            if (c is '—' or '–' && n != '\0')
            {
                r[i] = true;
                continue;
            }
            if (n is '—')
            {
                r[i] = true;
                continue;
            }
            if (IsIdeographic(c) || IsIdeographic(n))
            {
                r[i] = n != '\0' && !IsNoBreakBefore(n);
                continue;
            }
            if (c == '/' && n != '\0' && char.IsLetter(n) && i > 0 && char.IsLetter(t[i - 1]))
            {
                r[i] = false;
                continue;
            }
        }
        return r;
    }

    private static bool IsIdeographic(char c) => (c >= 0x3040 && c <= 0x30FF) || (c >= 0x3400 && c <= 0x9FFF) || (c >= 0xAC00 && c <= 0xD7AF) || (c >= 0xF900 && c <= 0xFAFF);
    private static bool IsNoBreakBefore(char c) => c is '、' or '。' or '，' or '．' or '！' or '？' or '）' or '」' or '』' or 'ー';

    // ── metrics helpers ──

    internal static FontInfo FontFor(ComputedStyle cs)
    {
        if (cs._fontCache != null && cs._fontCacheVersion == FontRegistry.Version && ReferenceEquals(cs._fontKeyFamily, cs.FontFamily)
            && cs._fontKeySize == cs.FontSize && cs._fontKeyWeight == cs.FontWeight && cs._fontKeyStyle == cs.FontStyle)
            return cs._fontCache;
        var f = FontRegistry.Get(cs.FontFamily, cs.FontSize, cs.FontWeight, cs.FontStyle != FontStyle.Normal);
        cs._fontCache = f;
        cs._fontCacheVersion = FontRegistry.Version;
        cs._fontKeyFamily = cs.FontFamily;
        cs._fontKeySize = cs.FontSize;
        cs._fontKeyWeight = cs.FontWeight;
        cs._fontKeyStyle = cs.FontStyle;
        return f;
    }

    /// <summary>[dom-layout] CSS ch: the advance of "0" in the element's font; ex: its x-height.</summary>
    internal static float ChPx(ComputedStyle cs)
    {
        var f = FontFor(cs);
        float w = TextShaper.Shape("0", f, 0, 0, false).Width;
        return w > 0 ? w : cs.FontSize * 0.5f;
    }
    internal static float ExPx(ComputedStyle cs)
    {
        var f = FontFor(cs);
        return f.XHeight > 0 ? f.XHeight : cs.FontSize * 0.5f;
    }

    /// <summary>Used line height (px): normal = the font's line spacing; numbers / lengths as computed (LayoutUnit).</summary>
    internal static float UsedLineHeight(ComputedStyle cs, FontInfo f)
    {
        float lh = cs.LineHeight >= 0 ? cs.LineHeight : f.NormalLineHeight;
        return LUFloor(lh);
    }

    /// <summary>[underhock] The line of a one-line text field: no lower than the font's normal line (HTML: a smaller line-height
    /// counts as normal there).</summary>
    internal static float FieldLineHeight(ComputedStyle cs, FontInfo f)
    {
        float asked = UsedLineHeight(cs, f);
        return DOM.newerBrowserRules ? MathF.Max(asked, LUFloor(f.NormalLineHeight)) : asked;
    }

    /// <summary>Ascent above the baseline of the inline box's layout bounds: font ascent + floor(half leading) (LayoutNG).</summary>
    internal static float RootAscent(FontInfo f, float lineHeight)
    {
        float leading = lineHeight - (f.Ascent + f.Descent);
        float half = LUFloor(leading / 2);
        // LayoutNG floors the half leading to whole pixels
        half = MathF.Floor(half);
        return f.Ascent + half;
    }

    /// <summary>Baseline shift of a box from vertical-align (positive = down, CSS px).</summary>
    private static float VerticalShift(ComputedStyle box, FontInfo parentFont, ComputedStyle parentStyle, out bool middle, float boxHeight = 0)
    {
        middle = false;
        switch (box.VerticalAlign)
        {
            case VAlign.Sub:
                return LUFloor(parentFont.Size / 5 + 1);
            case VAlign.Super:
                return -LUFloor(parentFont.Size / 3 + 1);
            case VAlign.Middle:
                middle = true;
                return -LUFloor(parentFont.XHeight / 2);
            case VAlign.TextTop:
                {
                    var f = FontFor(box);
                    return -(parentFont.Ascent - f.Ascent);
                }
            case VAlign.TextBottom:
                {
                    var f = FontFor(box);
                    return parentFont.Descent - f.Descent;
                }
            case VAlign.Length:
                {
                    float basis = UsedLineHeight(box, FontFor(box));
                    return -LUFloor(box.VerticalAlignLen.Resolve(basis));
                }
            default:
                return 0;
        }
    }

    /// <summary>Distance from an atomic inline's margin-box top to its baseline (CSS 2.1 10.8.1: the last line box's
    /// baseline, or the bottom margin edge when it has no in-flow line boxes or overflow is not visible).</summary>
    private static float AtomicAscent(LayoutBox ab)
    {
        float mh = ab.MarginTop + ab.H + ab.MarginBottom;
        // [dom-layout] checkboxes, radios and ranges sit on their border-box bottom (Chrome), margins below the baseline
        if (ab.Element is HTMLInputElement { type: "checkbox" or "radio" or "range" })
            return ab.MarginTop + ab.H;
        if (ab.Kind == BoxKind.Replaced)
            return float.IsNaN(ab.LastBaseline) ? ab.MarginTop + ab.H + ab.MarginBottom : ab.MarginTop + ab.LastBaseline;
        if (ab.ClipsOverflow && ab.Kind == BoxKind.Block)
            return mh;
        float bl = ab.Kind is BoxKind.Flex or BoxKind.Grid or BoxKind.Table ? ab.FirstBaseline : ab.LastBaseline;
        if (float.IsNaN(bl))
            return mh;
        return ab.MarginTop + bl;
    }

    private static void ApplyEllipsis(LayoutBox b, LineBox lb, float right, ComputedStyle cs)
    {
        var f = FontFor(cs);
        var ell = TextShaper.Shape("…", f, cs.LetterSpacing, 0, true);
        float limit = right - ell.Width;
        // walk the line's text fragments: truncate the one crossing the limit, drop later ones
        bool done = false;
        for (int i = 0; i < lb.Items.Count; i++)
        {
            var (box, fi) = lb.Items[i];
            if (fi < 0)
                continue;
            var fr = box.Fragments![fi];
            if (done)
            {
                fr.End = fr.Start;
                fr.W = 0;
                box.Fragments[fi] = fr;
                continue;
            }
            if (fr.X + fr.W <= limit + 0.01f)
                continue;
            var sh = fr.Shaped!;
            int k = fr.Start;
            while (k < fr.End && fr.X + (sh.X[k + 1] - sh.X[fr.Start]) <= limit + 0.01f)
                k++;
            fr.End = k;
            fr.W = sh.X[k] - sh.X[fr.Start] + ell.Width;
            fr.Ellipsis = true;
            box.Fragments[fi] = fr;
            done = true;
        }
    }
}

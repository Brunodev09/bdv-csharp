using System.Runtime.CompilerServices;
using System.Text;
using BdvEngine.Dom.Css;
using BdvEngine.Dom.Typography;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [dom-text] Text positions on the layout tree — what the Selection API, caret hit testing and selection painting read:
/// <list type="bullet">
/// <item>DOM offset ↔ rendered character of a text box (white-space collapsing, text-transform, tab expansion, ::first-letter);</item>
/// <item>the caret position under a point (Blink's PositionForPoint with macOS editing behaviour: above the first line → its
/// start, below the last → its end; flex / grid → the closest child);</item>
/// <item>word (UAX #29-like) and paragraph boundaries for double / triple click;</item>
/// <item>client rects of a range (<c>Range.getClientRects</c>);</item>
/// <item>the plain text of a range as Chrome's TextIterator produces it (<c>Selection.toString()</c>): rendered (collapsed)
/// text, user-select: none and invisible text skipped, a newline around block boxes, two around <c>p</c>;</item>
/// <item>the selected part of a text fragment and whether its line break is selected (selection highlight).</item>
/// </list>
/// </summary>
internal static class TextPositions
{
    // ── DOM offset ↔ rendered index ──────────────────────────────────────────────

    internal sealed class TextMap
    {
        public ShapedText Shaped = null!;
        public string Data = "";
        public int Skip;
        /// <summary>DOM offset (0..Data.Length) → rendered index (0..Shaped.Count).</summary>
        public int[] DomToR = Array.Empty<int>();
        /// <summary>Rendered index (0..Shaped.Count) → DOM offset.</summary>
        public int[] RToDom = Array.Empty<int>();
    }

    private static readonly ConditionalWeakTable<LayoutBox, TextMap> _maps = new();

    internal static ShapedText? ShapedOf(LayoutBox tb)
    {
        if (tb.Fragments == null)
            return null;
        foreach (var f in tb.Fragments)
        if (f.Shaped != null)
            return f.Shaped;
        return null;
    }

    /// <summary>The offset map of a text node's box (null when the node has no rendered text).</summary>
    internal static TextMap? MapOf(LayoutBox tb)
    {
        if (tb.TextNode == null)
            return null;
        var sh = ShapedOf(tb);
        if (sh == null)
            return null;
        string data = tb.TextNode._data;
        if (_maps.TryGetValue(tb, out var m) && ReferenceEquals(m.Shaped, sh) && ReferenceEquals(m.Data, data) && m.Skip == tb.TextSkip)
            return m;
        m = Build(sh, data, Math.Min(tb.TextSkip, data.Length), tb.Style);
        _maps.AddOrUpdate(tb, m);
        return m;
    }

    private static TextMap Build(ShapedText sh, string data, int skip, ComputedStyle cs)
    {
        string r = sh.Text;
        int rn = r.Length, n = data.Length;
        var d2r = new int[n + 1];
        var r2d = new int[rn + 1];
        Array.Fill(r2d, -1);
        int i = skip, j = 0;
        bool pre = cs.PreservesSpaces;
        int tab = Math.Max(1, (int)cs.TabSize);
        while (i < n)
        {
            char c = data[i];
            if (j < rn)
            {
                char rc = r[j];
                if (c == '\t' && pre && rc == ' ')
                {
                    d2r[i] = j;
                    for (int q = 0; q < tab && j < rn && r[j] == ' '; q++)
                    {
                        r2d[j] = i;
                        j++;
                    }
                    i++;
                    continue;
                }
                if (Same(c, rc))
                {
                    d2r[i] = j;
                    r2d[j] = i;
                    i++;
                    j++;
                    continue;
                }
            }
            d2r[i] = j;   // collapsed away
            i++;
        }
        d2r[n] = j;
        for (int k = 0; k <= rn; k++)
        if (r2d[k] < 0)
            r2d[k] = k == rn ? n : (k > 0 ? r2d[k - 1] + 1 : skip);
        for (int k = 0; k < skip; k++)
            d2r[k] = 0;
        return new TextMap { Shaped = sh, Data = data, Skip = skip, DomToR = d2r, RToDom = r2d };

        static bool Same(char c, char rc) => c == rc || (rc == ' ' && c is '\n' or '\t' or '\r' or '\f')
            || char.ToUpperInvariant(c) == rc || char.ToLowerInvariant(c) == rc;
    }

    internal static int ToRendered(TextMap m, int dom) => m.DomToR[Math.Clamp(dom, 0, m.DomToR.Length - 1)];
    internal static int ToDom(TextMap m, int r) => m.RToDom[Math.Clamp(r, 0, m.RToDom.Length - 1)];

    /// <summary>The text box of a text node when it is rendered.</summary>
    internal static LayoutBox? BoxOf(Text t)
    {
        if (t.LayoutCache is not LayoutBox tb || t._parent is not Element pe || Geometry.RenderedBox(pe) == null)
            return null;
        return tb.Fragments is { Count: > 0 } ? tb : null;
    }

    /// <summary>Blink's <c>IsSelectable()</c> for the content of a box (its used user-select is not none).</summary>
    internal static bool Selectable(LayoutBox b) => b.Style.UserSelect != UserSelect.None;

    /// <summary>[dom-text] Is the point over a text fragment of <paramref name="el"/> (its own text children) that can be selected?
    /// (Chrome's <c>cursor: auto</c> is the I-beam there.)</summary>
    internal static bool OverSelectableText(Element el, float vx, float vy)
    {
        var b = Geometry.RenderedBox(el);
        if (b == null || !Selectable(b))
            return false;
        for (Node? n = el; n is Element a; n = n._parent)
        if (a is HTMLAnchorElement anc && anc.hasAttribute("href"))
            return false;
        foreach (var c in b.Children)
        {
            if (c.Kind != BoxKind.Text || c.Fragments == null || c.IfcRoot == null)
                continue;
            var (lx, ly) = Geometry.ToViewport(c.IfcRoot).Invert().Map(vx, vy);
            foreach (var f in c.Fragments)
                if (f.W > 0 && lx >= f.X && lx < f.X + f.W && ly >= f.Y && ly < f.Y + f.H)
                    return true;
        }
        return false;
    }

    // ── point → caret position ───────────────────────────────────────────────────

    /// <summary>The caret position (node, offset) for a viewport point: the hit element's box resolves it (Blink's
    /// PositionForPoint, macOS behaviour). Null when nothing is under the point.</summary>
    public static (Node node, int offset)? PositionFromPoint(Document doc, float x, float y, Element? hit = null)
    {
        LayoutEngine.Flush(doc);
        var el = hit ?? Paint.HitTester.ElementFromPoint(doc, x, y) ?? doc.documentElement;
        var b = el == null ? null : Geometry.RenderedBox(el);
        if (b == null)
            return null;
        return PositionInBox(b, x, y);
    }

    private static (Node, int)? PositionInBox(LayoutBox b, float vx, float vy, int depth = 0)
    {
        if (depth > 64)
            return null;
        var box = b;
        while (box.Kind is BoxKind.Inline or BoxKind.Text or BoxKind.Break && box.Parent != null)
            box = box.Parent;
        var el = box.Element ?? box.PseudoOwner;
        var (lx, ly) = Geometry.ToViewport(box).Invert().Map(vx, vy);
        if (box.Kind == BoxKind.Replaced || el is HTMLInputElement or HTMLTextAreaElement or HTMLSelectElement)
            return el != null ? BeforeOrAfter(el, lx >= box.W / 2) : null;
        if (box.Lines is { Count: > 0 } && box.Lines.Any(l => l.Items.Count > 0))
            return PositionInIfc(box, lx, ly, vx, vy, depth);
        // block children: the first in-flow child whose bottom is below the point, else the last (Blink's
        // PositionForPointInBlockFlowDirection); flex / grid: the closest child
        LayoutBox? last = null, best = null;
        float bestD = float.MaxValue;
        foreach (var c in box.Children)
        {
            if (!c.Rendered || c.OutOfFlow || c.Kind is BoxKind.Text or BoxKind.Break)
                continue;
            if (c.W <= 0 && c.H <= 0 && c.Children.Count == 0)
                continue;
            if (box.Kind is BoxKind.Flex or BoxKind.Grid)
            {
                float dx = lx < c.X ? c.X - lx : lx > c.X + c.W ? lx - c.X - c.W : 0;
                float dy = ly < c.Y ? c.Y - ly : ly > c.Y + c.H ? ly - c.Y - c.H : 0;
                float d = dx * dx + dy * dy;
                if (d < bestD)
                {
                    bestD = d;
                    best = c;
                }
                continue;
            }
            last = c;
            if (ly < c.Y + c.H)
                return PositionInBox(c, vx, vy, depth + 1);
        }
        if (best != null)
            return PositionInBox(best, vx, vy, depth + 1);
        if (last != null)
            return PositionInBox(last, vx, vy, depth + 1);
        return el != null ? (el, 0) : null;
    }

    private static (Node, int) BeforeOrAfter(Node n, bool after)
    {
        var p = n._parent!;
        int i = IndexOf(n);
        return (p, after ? i + 1 : i);
    }

    internal static int IndexOf(Node n)
    {
        int i = 0;
        for (var c = n._parent?._first; c != null && c != n; c = c._next)
            i++;
        return i;
    }

    private static (Node, int)? PositionInIfc(LayoutBox root, float lx, float ly, float vx, float vy, int depth)
    {
        var lines = root.Lines!;
        int first = -1, last = -1;
        for (int i = 0; i < lines.Count; i++)
        if (lines[i].Items.Count > 0)
        {
            if (first < 0)
                first = i;
            last = i;
        }
        if (first < 0)
            return null;
        // macOS: above the first line → its start, below the last line → its end
        if (ly < lines[first].Top)
            return LineEdge(root, lines[first], start: true);
        if (ly >= lines[last].Top + lines[last].Height)
            return LineEdge(root, lines[last], start: false);
        int li = first;
        float bestD = float.MaxValue;
        for (int i = first; i <= last; i++)
        {
            var l = lines[i];
            if (l.Items.Count == 0)
                continue;
            float d = ly < l.Top ? l.Top - ly : ly >= l.Top + l.Height ? ly - (l.Top + l.Height) + 0.001f : 0;
            if (d < bestD)
            {
                bestD = d;
                li = i;
            }
            if (d == 0)
                break;
        }
        var line = lines[li];
        // the items of the line with their horizontal extents
        float firstX = float.MaxValue, lastX = float.MinValue;
        foreach (var (bx, fi) in line.Items)
        {
            var (x0, x1) = ItemSpan(bx, fi);
            firstX = MathF.Min(firstX, x0);
            lastX = MathF.Max(lastX, x1);
        }
        if (lx < firstX)
            return LineEdge(root, line, start: true);
        if (lx >= lastX)
            return LineEdge(root, line, start: false);
        (LayoutBox box, int fi)? hitItem = null;
        float near = float.MaxValue;
        foreach (var (bx, fi) in line.Items)
        {
            var (x0, x1) = ItemSpan(bx, fi);
            if (x1 <= x0 && fi >= 0)
                continue;
            float d = lx < x0 ? x0 - lx : lx >= x1 ? lx - x1 + 0.001f : 0;
            if (d < near)
            {
                near = d;
                hitItem = (bx, fi);
            }
            if (d == 0)
                break;
        }
        if (hitItem is not { } hi)
            return LineEdge(root, line, start: false);
        if (hi.fi < 0)
        {
            // an atomic inline: inside a block container with content, else before / after it
            var ab = hi.box;
            if (ab.Kind != BoxKind.Replaced && ab.Element is not (HTMLInputElement or HTMLTextAreaElement or HTMLSelectElement or HTMLButtonElement)
                && (ab.Lines?.Count > 0 || ab.Children.Count > 0))
                return PositionInBox(ab, vx, vy, depth + 1);
            var ael = ab.Element ?? ab.PseudoOwner;
            return ael != null ? BeforeOrAfter(ael, lx >= ab.X + ab.W / 2) : null;
        }
        var f = hi.box.Fragments![hi.fi];
        return TextPosition(hi.box, f, CharAt(f, lx));
    }

    private static (float x0, float x1) ItemSpan(LayoutBox b, int fi)
    {
        if (fi < 0)
            return (b.X - b.MarginLeft, b.X + b.W + b.MarginRight);
        var f = b.Fragments![fi];
        return (f.X, f.X + f.W);
    }

    /// <summary>The rendered caret index in fragment <paramref name="f"/> nearest to x (a character's left half → before it).</summary>
    private static int CharAt(in Fragment f, float lx)
    {
        var sh = f.Shaped!;
        float x0 = sh.X[f.Start];
        for (int k = f.Start; k < f.End; k++)
        {
            if (k > f.Start && IsInsideCluster(sh, k))
                continue;
            int k2 = k + 1;
            while (k2 < f.End && IsInsideCluster(sh, k2))
                k2++;
            float a = f.X + sh.X[k] - x0, b = f.X + sh.X[k2] - x0;
            if (lx < (a + b) / 2)
                return k;
        }
        return f.End;
    }

    /// <summary>A position inside a grapheme cluster (a low surrogate, a combining mark): never a caret stop.</summary>
    private static bool IsInsideCluster(ShapedText sh, int k)
    {
        if (k <= 0 || k >= sh.Count)
            return false;
        char c = sh.Text[k];
        if (char.IsLowSurrogate(c))
            return true;
        var cat = char.GetUnicodeCategory(c);
        return cat is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.EnclosingMark;
    }

    private static (Node, int)? TextPosition(LayoutBox tb, in Fragment f, int r)
    {
        if (tb.TextNode == null)
            return tb.PseudoOwner is { } po ? (po, 0) : null;
        var m = MapOf(tb);
        return m == null ? (tb.TextNode, 0) : (tb.TextNode, ToDom(m, r));
    }

    /// <summary>The first / last caret position of a line.</summary>
    private static (Node, int)? LineEdge(LayoutBox root, LineBox line, bool start)
    {
        if (line.Items.Count == 0)
            return null;
        var (b, fi) = start ? line.Items[0] : line.Items[^1];
        if (fi < 0)
        {
            var el = b.Element ?? b.PseudoOwner;
            return el != null ? BeforeOrAfter(el, !start) : null;
        }
        var f = b.Fragments![fi];
        return TextPosition(b, f, start ? f.Start : f.End);
    }

    // ── words and paragraphs ─────────────────────────────────────────────────────

    private enum WB : byte
    {
        Other, Letter, Numeric, MidLetter, MidNum, MidNumLet, ExtendNumLet, Space, Ideo, Extend
    }

    private static WB Class(char c)
    {
        if (c is ' ' or '\t' or '\n' or '\r' or '\f' or ' ' or '　')
            return WB.Space;
        var cat = char.GetUnicodeCategory(c);
        if (cat is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark
            or System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.Format)
            return WB.Extend;
        if (char.IsDigit(c))
            return WB.Numeric;
        if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0x3400 && c <= 0x9FFF) || (c >= 0xF900 && c <= 0xFAFF))
            return WB.Ideo;
        if (char.IsLetter(c))
            return WB.Letter;
        if (c == '_')
            return WB.ExtendNumLet;
        if (c is '\'' or '.' or '’' or '‘' or '﹒' or '＇' or '．')
            return WB.MidNumLet;
        if (c is ':' or '·' or '·' or '״' or '‧' or '︓' or '﹕' or '：')
            return WB.MidLetter;
        if (c is ',' or ';' or ';' or '։' or '،' or '٬' or '︐' or '︔' or '﹐' or '﹔' or '，' or '；')
            return WB.MidNum;
        return WB.Other;
    }

    /// <summary>Is there a word boundary between text[i - 1] and text[i] (UAX #29 rules WB3–WB13b for the classes above;
    /// a run of spaces is one segment, every other character its own)?</summary>
    private static bool Boundary(string t, int i)
    {
        if (i <= 0 || i >= t.Length)
            return true;
        var a = Class(t[i - 1]);
        var b = Class(t[i]);
        if (char.IsHighSurrogate(t[i - 1]))
            return false;
        if (b == WB.Extend)
            return false;                                       // WB4
        int ai = i - 1;
        while (ai > 0 && Class(t[ai]) == WB.Extend)
            ai--;
        a = Class(t[ai]);
        if (a == WB.Space && b == WB.Space)
            return false;                         // (spaces group)
        bool AL(WB x) => x == WB.Letter;
        WB Next(int k)
        {
            k++;
            while (k < t.Length && Class(t[k]) == WB.Extend)
                k++;
            return k < t.Length ? Class(t[k]) : WB.Other;
        }
        WB Prev(int k)
        {
            k--;
            while (k >= 0 && Class(t[k]) == WB.Extend)
                k--;
            return k >= 0 ? Class(t[k]) : WB.Other;
        }
        if (AL(a) && AL(b))
            return false;                                         // WB5
        if (AL(a) && (b is WB.MidLetter or WB.MidNumLet) && AL(Next(i)))
            return false;   // WB6
        if ((a is WB.MidLetter or WB.MidNumLet) && AL(b) && AL(Prev(ai)))
            return false;  // WB7
        if (a == WB.Numeric && b == WB.Numeric)
            return false;                     // WB8
        if (AL(a) && b == WB.Numeric)
            return false;                               // WB9
        if (a == WB.Numeric && AL(b))
            return false;                               // WB10
        if ((a is WB.MidNum or WB.MidNumLet) && b == WB.Numeric && Prev(ai) == WB.Numeric)
            return false;   // WB11
        if (a == WB.Numeric && (b is WB.MidNum or WB.MidNumLet) && Next(i) == WB.Numeric)
            return false;    // WB12
        if ((a is WB.Letter or WB.Numeric or WB.ExtendNumLet) && b == WB.ExtendNumLet)
            return false;       // WB13a
        if (a == WB.ExtendNumLet && (b is WB.Letter or WB.Numeric))
            return false;                          // WB13b
        if (a == WB.Ideo && b == WB.Ideo)
            return false;
        return true;
    }

    /// <summary>The word segment around <paramref name="offset"/> (Blink: on a boundary, the segment after it — the next word
    /// — unless the offset is at the very end).</summary>
    internal static (int start, int end) WordAt(string t, int offset)
    {
        if (t.Length == 0)
            return (0, 0);
        int o = Math.Clamp(offset, 0, t.Length);
        if (o == t.Length)
            o = t.Length - 1;   // (end of text: the previous word)
        int s = o;
        while (s > 0 && !Boundary(t, s))
            s--;
        int e = o + 1;
        while (e < t.Length && !Boundary(t, e))
            e++;
        return (s, e);
    }

    /// <summary>Previous / next word boundary from <paramref name="offset"/> (for word-granularity drags).</summary>
    internal static int WordBoundary(string t, int offset, bool forward)
    {
        int o = Math.Clamp(offset, 0, t.Length);
        if (forward)
        {
            if (o >= t.Length)
                return t.Length;
            o++;
            while (o < t.Length && !Boundary(t, o))
                o++;
            return o;
        }
        if (o <= 0)
            return 0;
        while (o > 0 && !Boundary(t, o))
            o--;
        return o;
    }

    /// <summary>The block container (IFC root) holding a text node's box, or the nearest block-level element.</summary>
    internal static LayoutBox? BlockOf(Node n)
    {
        LayoutBox? b = n is Text t ? t.LayoutCache as LayoutBox : (n as Element)?._box;
        if (b == null && n._parent is Element pe)
            b = pe._box;
        while (b != null && (b.Kind is BoxKind.Inline or BoxKind.Text or BoxKind.Break || b.InlineLevel && b.Kind != BoxKind.Block))
            b = b.Parent;
        return b;
    }

    // ── tree order ───────────────────────────────────────────────────────────────

    /// <summary>Compare boundary points (a, ao) and (b, bo) in tree order: −1, 0, 1 (DOM "position of a boundary point").</summary>
    internal static int Compare(Node a, int ao, Node b, int bo)
    {
        if (ReferenceEquals(a, b))
            return ao.CompareTo(bo);
        // b inside a's subtree?
        if (IsInclusiveAncestor(a, b))
        {
            // child of a containing b
            var c = b;
            while (!ReferenceEquals(c._parent, a))
                c = c._parent!;
            return IndexOf(c) < ao ? 1 : -1;
        }
        if (IsInclusiveAncestor(b, a))
            return -Compare(b, bo, a, ao);
        return Following(a, b) ? -1 : 1;
    }

    internal static bool IsInclusiveAncestor(Node anc, Node n)
    {
        for (Node? p = n; p != null; p = p._parent)
        if (ReferenceEquals(p, anc))
            return true;
        return false;
    }

    /// <summary>Does <paramref name="b"/> follow <paramref name="a"/> in tree order (neither contains the other)?</summary>
    internal static bool Following(Node a, Node b)
    {
        var pa = new List<Node>();
        for (Node? p = a; p != null; p = p._parent)
            pa.Add(p);
        var pb = new List<Node>();
        for (Node? p = b; p != null; p = p._parent)
            pb.Add(p);
        int i = pa.Count - 1, j = pb.Count - 1;
        if (!ReferenceEquals(pa[i], pb[j]))
            return false;   // different trees
        while (i > 0 && j > 0 && ReferenceEquals(pa[i - 1], pb[j - 1]))
        {
            i--;
            j--;
        }
        if (i == 0 || j == 0)
            return j != 0;
        var ca = pa[i - 1];
        var cb = pb[j - 1];
        for (var c = ca._next; c != null; c = c._next)
        if (ReferenceEquals(c, cb))
            return true;
        return false;
    }

    internal static int NodeLength(Node n) => n is CharacterData cd ? cd._data.Length : ChildCount(n);

    private static Node? ChildAt(Node p, int i)
    {
        var c = p._first;
        for (int k = 0; c != null && k < i; k++)
            c = c._next;
        return c;
    }

    private static Node? NextSkipping(Node n)
    {
        for (Node? p = n; p != null; p = p._parent)
        if (p._next != null)
            return p._next;
        return null;
    }

    // ── plain text of a range (Selection.toString) ───────────────────────────────

    /// <summary>The text of [ (sc, so), (ec, eo) ) as Chrome's Selection.toString() produces it.</summary>
    public static string PlainText(Node sc, int so, Node ec, int eo)
    {
        var doc = sc.OwnerDocOrSelf();
        LayoutEngine.Flush(doc);
        var sb = new StringBuilder();
        int trimFrom = -1;   // start of trailing collapsible spaces emitted last (dropped before a block break)
        void Break(int n)
        {
            if (sb.Length == 0)
                return;
            if (trimFrom >= 0)
            {
                int k = sb.Length;
                while (k > trimFrom && sb[k - 1] == ' ')
                    k--;
                sb.Length = k;
            }
            trimFrom = -1;
            int have = 0;
            for (int k = sb.Length - 1; k >= 0 && sb[k] == '\n'; k--)
                have++;
            if (have == 0)
                sb.Append('\n');
            if (n == 2)
            {
                if (have < 2)
                    sb.Append('\n');
            }
        }
        foreach (var (n, enter) in WalkNodes(sc, so, ec, eo))
        {
            if (n is Text t)
            {
                if (!enter)
                    continue;
                var tb = BoxOf(t);
                if (tb == null || !Selectable(tb) || tb.Style.Visibility != Visibility.Visible)
                    continue;
                var m = MapOf(tb);
                if (m == null)
                    continue;
                int a = ReferenceEquals(t, sc) ? so : 0, b = ReferenceEquals(t, ec) ? eo : t._data.Length;
                int ra = ToRendered(m, a), rb = ToRendered(m, b);
                bool coll = !tb.Style.PreservesSpaces;
                foreach (var f in tb.Fragments!)
                {
                    if (f.Shaped == null)
                        continue;
                    int s = Math.Max(ra, f.Start), e = Math.Min(rb, f.End);
                    if (e <= s)
                        continue;
                    // a collapsible space at the start of a line after a soft wrap is not drawn (it hung on the previous line)
                    for (int k = s; k < e; k++)
                    {
                        char c = f.Shaped.Text[k];
                        if (coll && c == ' ' && sb.Length > 0 && sb[^1] == ' ' && trimFrom >= 0)
                            continue;
                        if (c == ' ' && coll)
                        {
                            if (trimFrom < 0)
                                trimFrom = sb.Length;
                        }
                        else if (c != '\n')
                            trimFrom = -1;
                        sb.Append(c == ' ' ? ' ' : c);
                    }
                }
                continue;
            }
            if (n is not Element el)
                continue;
            if (el is HTMLBRElement)
            {
                if (enter)
                {
                    if (trimFrom >= 0)
                    {
                        int k = sb.Length;
                        while (k > trimFrom && sb[k - 1] == ' ')
                            k--;
                        sb.Length = k;
                    }
                    trimFrom = -1;
                    sb.Append('\n');
                }
                continue;
            }
            var eb = Geometry.RenderedBox(el);
            if (eb == null)
                continue;
            bool block = !eb.InlineLevel || eb.OutOfFlow;
            if (!block)
                continue;
            if (enter)
            {
                if (sb.Length > 0 && sb[^1] != '\n')
                    Break(1);
            }
            else
                Break(string.Equals(el.localName, "p", StringComparison.OrdinalIgnoreCase) ? 2 : 1);
        }
        return sb.ToString();
    }

    /// <summary>The nodes of a range in tree order: every node whose start is in the range is entered, every node whose end is
    /// in the range is exited (ancestors of the start the range leaves included; ancestors of the end never).</summary>
    internal static IEnumerable<(Node node, bool enter)> WalkNodes(Node sc, int so, Node ec, int eo)
    {
        var endAnc = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        for (Node? p = ec; p != null; p = p._parent)
            endAnc.Add(p);
        Node? stop = ec is CharacterData ? null : ChildAt(ec, eo);   // the first node not entered (null: ec's end / the text)
        Node? n = null;
        if (sc is CharacterData)
            n = sc;
        else
        {
            n = ChildAt(sc, so);
            if (n == null)
            {
                // (sc, its length): the walk starts after sc's content — sc and the ancestors it completes are exited
                var cur = sc;
                while (cur != null)
                {
                    if (endAnc.Contains(cur))
                        yield break;
                    yield return (cur, false);
                    if (cur._next != null)
                    {
                        n = cur._next;
                        break;
                    }
                    cur = cur._parent;
                }
                if (n == null)
                    yield break;
            }
        }
        while (n != null)
        {
            if (ReferenceEquals(n, stop))
                yield break;
            yield return (n, true);
            if (ReferenceEquals(n, ec) && ec is CharacterData)
                yield break;
            if (n._first != null)
            {
                n = n._first;
                continue;
            }
            var cur = n;
            n = null;
            while (cur != null)
            {
                if (endAnc.Contains(cur))
                    yield break;
                yield return (cur, false);
                if (cur._next != null)
                {
                    n = cur._next;
                    break;
                }
                cur = cur._parent;
            }
        }
    }

    internal static int ChildCount(Node n)
    {
        int k = 0;
        for (var c = n._first; c != null; c = c._next)
            k++;
        return k;
    }

    // ── rects of a range ─────────────────────────────────────────────────────────

    /// <summary><c>Range.getClientRects()</c>: the border boxes of the elements the range selects whose parent it does not,
    /// and the selected part of each text node's fragments (the font box height).</summary>
    public static List<DOMRect> ClientRects(Node sc, int so, Node ec, int eo)
    {
        var doc = sc.OwnerDocOrSelf();
        LayoutEngine.Flush(doc);
        var list = new List<DOMRect>();
        bool collapsed = ReferenceEquals(sc, ec) && so == eo;
        if (collapsed)
        {
            if (sc is Text t0 && BoxOf(t0) is { } tb0 && MapOf(tb0) is { } m0)
            {
                int r = ToRendered(m0, so);
                foreach (var f in tb0.Fragments!)
                    if (f.Shaped != null && r >= f.Start && r <= f.End)
                    {
                        list.Add(TextRect(tb0, f, r, r));
                        break;
                    }
            }
            return list;
        }
        var selectedEls = new HashSet<Node>();
        foreach (var (n, enter) in WalkNodes(sc, so, ec, eo))
        {
            if (n is Text t)
            {
                if (!enter)
                    continue;
                var tb = BoxOf(t);
                var m = tb == null ? null : MapOf(tb);
                if (tb == null || m == null)
                    continue;
                int a = ReferenceEquals(t, sc) ? so : 0, b = ReferenceEquals(t, ec) ? eo : t._data.Length;
                int ra = ToRendered(m, a), rb = ToRendered(m, b);
                // one rect per line (the layout cuts a text box into a fragment per word: Blink has one text fragment per line)
                var frs = tb.Fragments!;
                for (int i = 0; i < frs.Count; i++)
                {
                    var f = frs[i];
                    if (f.Shaped == null)
                        continue;
                    int s = Math.Max(ra, f.Start), e = Math.Min(rb, f.End);
                    if (e < s || (e == s && f.End > f.Start))
                        continue;
                    // extend over the following fragments of the same line
                    var last = f;
                    int le = e;
                    while (i + 1 < frs.Count && frs[i + 1].Line == f.Line && frs[i + 1].Shaped != null && frs[i + 1].Start < rb && frs[i + 1].Start >= last.End - 0)
                    {
                        var nf = frs[i + 1];
                        int ne2 = Math.Min(rb, nf.End);
                        if (ne2 <= nf.Start && nf.End > nf.Start)
                            break;
                        last = nf;
                        le = ne2;
                        i++;
                    }
                    var rr = TextRect(tb, f, s, last, le);
                    if (rr.width <= 0 && f.W <= 0 && last.W <= 0)
                        continue;   // a collapsed space hanging at a soft wrap
                    list.Add(rr);
                }
                continue;
            }
            if (n is not Element el || !enter)
                continue;
            // fully selected: its end is inside the range too
            bool fully = Compare(el._parent!, IndexOf(el) + 1, ec, eo) <= 0;
            if (!fully || (el._parent != null && selectedEls.Contains(el._parent)))
            {
                if (fully)
                    selectedEls.Add(el);
                continue;
            }
            selectedEls.Add(el);
            foreach (var r in el.getClientRects())
                list.Add(r);
        }
        return list;
    }

    private static DOMRect TextRect(LayoutBox tb, in Fragment f, int s, int e) => TextRect(tb, f, s, f, e);

    /// <summary>The rect of rendered [s, e) from fragment <paramref name="f"/> to fragment <paramref name="last"/> (same line):
    /// the font box height, edges on LayoutUnits (1/64 px) like Blink's text fragments.</summary>
    private static DOMRect TextRect(LayoutBox tb, in Fragment f, int s, in Fragment last, int e)
    {
        var sh = f.Shaped!;
        var lsh = last.Shaped!;
        float x0 = f.X + sh.X[s] - sh.X[f.Start], x1 = last.X + lsh.X[e] - lsh.X[last.Start];
        x1 = MathF.Min(x1, last.X + MathF.Max(last.W, 0));
        if (x1 < x0)
            x1 = x0;
        x0 = MathF.Round(x0 * 64) / 64;
        x1 = MathF.Round(x1 * 64) / 64;
        var root = tb.IfcRoot ?? tb.Parent;
        var m = Geometry.ToViewport(root!);
        var (a, b, c, d) = m.MapRect(x0, f.Y, x1 - x0, f.H);
        return new DOMRect(a, b, c - a, d - b);
    }

    // ── selection highlight of a fragment ────────────────────────────────────────

    /// <summary>Is there rendered content (a character of a rendered text node, a line break) between two positions? (Blink compares
    /// positions in the text content: an end at (p, childCount) is the end of p's last line, not past it.)</summary>
    private static bool ContentBetween(Node a, int ao, Node b, int bo)
    {
        if (a is Text at && ao < at._data.Length && BoxOf(at) is { } atb && MapOf(atb) is { } am && ToRendered(am, ao) < ToRendered(am, at._data.Length))
            return true;
        int guard = 0;
        Node sa = a;
        int so = ao;
        if (a is CharacterData)
        {
            if (a._parent == null)
                return false;
            sa = a._parent;
            so = IndexOf(a) + 1;
        }
        foreach (var (n, enter) in WalkNodes(sa, so, b, bo))
        {
            if (++guard > 4096)
                return true;
            if (!enter)
                continue;
            if (n is HTMLBRElement)
                return true;
            if (n is Text t && !ReferenceEquals(t, a) && BoxOf(t) is { } tb && MapOf(tb) is { } m)
            {
                int to = ReferenceEquals(t, b) ? bo : t._data.Length;
                if (ToRendered(m, to) > ToRendered(m, 0))
                    return true;
            }
        }
        return false;
    }

    /// <summary>The part of fragment <paramref name="f"/> of text box <paramref name="tb"/> the selection [ (sc, so), (ec, eo) )
    /// covers, in rendered indices clipped to the fragment, and whether the line break after it is selected (the fragment ends
    /// its line visibly and the selection continues past the line's end). False when nothing of it is selected.</summary>
    internal static bool FragmentSelection(LayoutBox tb, int fi, int domStart, int domEnd, Node ec, int eo, out int s, out int e, out bool lineBreak)
    {
        s = e = 0;
        lineBreak = false;
        var m = MapOf(tb);
        if (m == null)
            return false;
        var f = tb.Fragments![fi];
        int ra = ToRendered(m, domStart), rb = ToRendered(m, domEnd);
        s = Math.Max(ra, f.Start);
        e = Math.Min(rb, f.End);
        if (e < s)
            return false;
        // the line break: this fragment is the last visible item of its line and the selection runs past the line's end
        var root = tb.IfcRoot;
        if (rb >= f.End && root?.Lines != null && f.Line < root.Lines.Count)
        {
            var line = root.Lines[f.Line];
            int lastVisible = -1;
            for (int i = line.Items.Count - 1; i >= 0; i--)
            {
                var (bx, xfi) = line.Items[i];
                if (xfi < 0 ? bx.W > 0 : bx.Fragments![xfi].W > 0 || bx.Fragments![xfi].End > bx.Fragments![xfi].Start && i == line.Items.Count - 1 && false)
                {
                    lastVisible = i;
                    break;
                }
            }
            if (lastVisible >= 0 && ReferenceEquals(line.Items[lastVisible].box, tb) && line.Items[lastVisible].frag == fi)
            {
                var end = LineEdge(root, line, start: false);
                if (end is { } le)
                    lineBreak = Compare(ec, eo, le.Item1, le.Item2) > 0 && ContentBetween(le.Item1, le.Item2, ec, eo);
            }
        }
        return e > s || lineBreak;
    }
}

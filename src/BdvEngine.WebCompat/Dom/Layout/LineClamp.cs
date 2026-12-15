using BdvEngine.Dom.Css;
using BdvEngine.Dom.Typography;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [dom-layout] <c>display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: N</c> as Chrome lays it out
/// (a block container, Blink's IsDeprecatedWebkitBoxWithVerticalLineClamp): when its content has more than N line boxes
/// (counted through its in-flow blocks), its content height ends at the N-th line and that line ends with "…" right after
/// its last character (characters give way when the ellipsis does not fit). The lines after it stay laid out and painted
/// (overflow: hidden hides them).
/// </summary>
internal static partial class LayoutEngine
{
    private static float LineClamp(LayoutBox b, int n, float contentH)
    {
        int seen = 0;
        LineBox? clamp = null;
        LayoutBox? owner = null;
        float oy = 0;
        bool more = false;
        void Walk(LayoutBox box, float y0)
        {
            if (more)
                return;
            if (box.Lines != null)
            {
                foreach (var l in box.Lines)
                {
                    if (l.Height <= 0 && l.Items.Count == 0)
                        continue;
                    seen++;
                    if (seen == n)
                    {
                        clamp = l;
                        owner = box;
                        oy = y0;
                    }
                    else if (seen > n)
                    {
                        more = true;
                        return;
                    }
                }
                return;
            }
            foreach (var ch in box.Children)
            {
                if (ch.OutOfFlow || ch.IsFloat || ch.Kind is not BoxKind.Block || (ch != b && IsBfcRoot(ch) && ch.Role == TableRole.None && ch.Parent != b))
                    continue;
                Walk(ch, y0 + ch.Y);
                if (more)
                    return;
            }
        }
        Walk(b, 0);
        if (clamp == null || owner == null || !more)
            return contentH;
        // the ellipsis right after the clamp line's last character
        var cs = owner.Style;
        int last = -1;
        for (int i = clamp.Items.Count - 1; i >= 0; i--)
        if (clamp.Items[i].frag >= 0)
        {
            last = i;
            break;
        }
        if (last >= 0)
        {
            var (tb, fi) = clamp.Items[last];
            var fr = tb.Fragments![fi];
            var font = fr.Font ?? FontFor(cs);
            var ell = TextShaper.Shape("…", font, cs.LetterSpacing, 0, true);
            int end = fr.End;
            var sh = fr.Shaped!;
            while (end > fr.Start && sh.Text[end - 1] is ' ' or '\t' or '\n' && !tb.Style.PreservesSpaces)
                end--;
            float right = owner.ContentX + owner.ContentW;
            if (fr.X + sh.Span(fr.Start, end) + ell.Width <= right + 0.01f)
            {
                fr.Ellipsis = true;
                fr.EllipsisAt = end;
                float newW = sh.Span(fr.Start, end) + ell.Width;
                float grow = fr.X + newW - (fr.X + fr.W);
                fr.W = newW;
                tb.Fragments[fi] = fr;
                // the ellipsis belongs to the inline boxes around the text (their fragments on this line grow with it)
                if (grow > 0)
                    for (var ib = tb.Parent; ib != null && ib != owner && ib.Kind == BoxKind.Inline; ib = ib.Parent)
                        if (ib.Fragments != null)
                            for (int k = 0; k < ib.Fragments.Count; k++)
                                if (ib.Fragments[k].Line == fr.Line)
                                {
                                    var f2 = ib.Fragments[k];
                                    f2.W += grow;
                                    ib.Fragments[k] = f2;
                                }
            }
            else
                ApplyEllipsis(owner, clamp, right, cs);
        }
        float bottom = oy + clamp.Top + clamp.Height;   // in b's border-box coordinates
        return MathF.Max(0, bottom - b.ContentY);
    }
}

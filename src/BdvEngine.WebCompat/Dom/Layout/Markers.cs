using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [dom-layout] List item markers (::marker) as Chrome's LayoutNG generates them: the marker is text ("• ", "1. ", "▸ " …
/// from list-style-type and the list-item counter, or the ::marker content) in the list item's font with
/// <c>white-space: pre</c> and tabular numbers. <c>list-style-position: inside</c> puts it first in the item's inline
/// content; outside, it sits before the item's content box start, on the baseline of the item's first line (at the top
/// when the item has no line).
/// </summary>
internal static partial class LayoutEngine
{
    private static void MarkerFor(LayoutBox b, List<LayoutBox> raw)
    {
        var e = b.Element;
        string? text = e != null && b.Style.Display == Display.ListItem && b.Kind == BoxKind.Block ? Counters.Marker(e) : null;
        b.MarkerAscent = 0;
        if (string.IsNullOrEmpty(text))
        {
            b.MarkerBox = null;
            return;
        }
        var st = e!._st;
        var baseStyle = st?.Pseudo != null && st.Pseudo.TryGetValue("marker", out var m) ? m : null;
        var mk = b.MarkerBox ??= new LayoutBox { Pseudo = "marker", PseudoOwner = e };
        var cs = (baseStyle ?? AnonStyle(b.Style)).Clone();
        cs.WhiteSpace = WhiteSpace.Pre;
        cs.TabularNums = true;
        cs.TextTransform = Css.TextTransform.None;
        cs.Float = Float.None;
        cs.Position = Position.Static;
        bool inside = b.Style.ListStyleInside;
        // Chrome draws disc / circle / square / disclosure markers as shapes sized from the font's ascent
        bool custom = baseStyle?.Content is { None: false, Parts.Count: > 0 };
        mk.MarkerSymbol = custom ? (byte)0 : (byte)(b.Style.ListStyleType switch
        {
            "disc" => 1,
            "circle" => 2,
            "square" => 3,
            "disclosure-open" => 4,
            "disclosure-closed" => 5,
            _ => 0
        });
        cs.Display = inside ? (mk.MarkerSymbol != 0 ? Display.InlineBlock : Display.Inline) : Display.Block;
        if (mk.MarkerSymbol != 0)
        {
            var f = FontFor(cs);
            int asc = (int)MathF.Round(f.Ascent);
            int bw = (asc * 2 / 3 + 1) / 2;
            float w = mk.MarkerSymbol >= 4 ? asc * 2 / 3 + 1 : bw + 2;
            cs.Width = Len.Pixels(w);
            cs.Height = Len.Pixels(asc);
            cs.PaddingTop = cs.PaddingRight = cs.PaddingBottom = cs.PaddingLeft = Len.Zero;
            cs.BorderTopWidth = cs.BorderRightWidth = cs.BorderBottomWidth = cs.BorderLeftWidth = 0;
            if (inside)
            {
                // InlineMarginsForInside: -1px before, 1em after (disclosure triangles: measured from Chrome)
                cs.MarginLeft = Len.Pixels(mk.MarkerSymbol >= 4 ? 0 : -1);
                cs.MarginRight = Len.Pixels(mk.MarkerSymbol >= 4 ? LUTrunc(cs.FontSize * 1.0593f) - w : cs.FontSize);
            }
            else
                cs.MarginLeft = cs.MarginRight = Len.Zero;
            cs.MarginTop = cs.MarginBottom = Len.Zero;
            cs.BoxSizing = BoxSizing.ContentBox;
        }
        if (mk.Style == null || StyleEngine.LayoutDiffers(mk.Style, cs))
        {
            mk.NeedsLayout = true;
            mk.IntrinsicDirty = true;
        }
        mk.Style = cs;
        mk.Kind = inside && mk.MarkerSymbol == 0 ? BoxKind.Inline : BoxKind.Block;
        mk.InlineLevel = inside;
        mk.OutOfFlow = false;
        mk.Parent = b;
        mk.Children.Clear();
        if (mk.MarkerSymbol == 0)
        {
            var gt = mk.GeneratedTextBox ??= new LayoutBox { Kind = BoxKind.Text, InlineLevel = true, Anonymous = true };
            if (gt.GeneratedText != text)
            {
                gt.GeneratedText = text;
                gt.NeedsLayout = true;
                gt.IntrinsicDirty = true;
                mk.NeedsLayout = true;
                mk.IntrinsicDirty = true;
            }
            gt.Style = cs;
            gt.Parent = mk;
            mk.Children.Add(gt);
        }
        mk.TreeDirty = false;
        if (inside)
            raw.Insert(0, mk);
        else if (mk.MarkerSymbol == 0)
        {
            // Chrome: an outside text marker raises its item's first line to hold the marker's ascent
            var mf = FontFor(cs);
            b.MarkerAscent = RootAscent(mf, UsedLineHeight(cs, mf));
        }
    }

    /// <summary>Lay out and place an outside marker after its list item's content.</summary>
    private static void PlaceOutsideMarker(LayoutBox li)
    {
        var mk = li.MarkerBox;
        if (mk == null || mk.InlineLevel)
            return;
        mk.Parent = li;
        LayoutBlockLevel(mk, new LayoutConstraint(float.PositiveInfinity, li.ContentW, float.NaN), inFlowBlock: false);
        float bl = FirstLineBaseline(li);
        float x, y;
        if (mk.MarkerSymbol != 0)
        {
            // InlineMarginsForOutside: the symbol box starts ascent·2/3 + 8 px before the content box; its top is an ascent
            // above the first line's baseline
            int asc = (int)MathF.Round(FontFor(mk.Style).Ascent);
            x = li.ContentX - (asc * 2 / 3) - 8;
            y = float.IsNaN(bl) ? li.ContentY : bl - asc;
        }
        else
        {
            x = li.ContentX - mk.W;
            y = float.IsNaN(bl) || float.IsNaN(mk.FirstBaseline) ? li.ContentY : bl - mk.FirstBaseline;
        }
        x = LUFloor(x);
        y = LUFloor(y);
        if (x != mk.X || y != mk.Y)
            Paint.Painter.Invalidate(mk);
        mk.X = x;
        mk.Y = y;
    }

    /// <summary>The baseline of a box's first line box (through its first in-flow blocks), from its border-box top.</summary>
    private static float FirstLineBaseline(LayoutBox b)
    {
        if (b.Lines != null)
        {
            foreach (var l in b.Lines)
            if (l.Height > 0 || l.Items.Count > 0)
                return l.Baseline;
            return float.NaN;
        }
        if (b.Kind != BoxKind.Block)
            return b.Kind is BoxKind.Flex or BoxKind.Grid or BoxKind.Table ? b.FirstBaseline : float.NaN;
        foreach (var ch in b.Children)
        {
            if (ch.OutOfFlow || ch.IsFloat)
                continue;
            float v = FirstLineBaseline(ch);
            if (!float.IsNaN(v))
                return ch.Y + v;
            if (ch.H > 0)
                return float.NaN;
        }
        return float.NaN;
    }
}

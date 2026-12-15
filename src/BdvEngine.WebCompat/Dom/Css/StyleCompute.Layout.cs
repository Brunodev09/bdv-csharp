namespace BdvEngine.Dom.Css;

/// <summary>[dom-layout] Computed values of the layout properties added for MOTHLIGHT: tables (border-collapse,
/// border-spacing, caption-side, empty-cells, table-layout), clear, multi-column (column-*, break-inside), container
/// queries (container-type / -name), writing-mode, counters, list-style-position, box-decoration-break and the legacy
/// <c>-webkit-box-orient</c>.</summary>
internal static partial class StyleCompute
{
    private static bool ApplyLayoutTokens(ComputedStyle cs, P id, List<Token> t, List<(int s, int e)> cv, ComputeCtx ctx)
    {
        int n = t.Count;
        string Kw() => cv.Count == 1 && t[cv[0].s].Type == Tk.Ident ? t[cv[0].s].Text.ToLowerInvariant() : "";
        var u = ctx.Units;
        switch (id)
        {
            case P.TableLayout:
                switch (Kw())
                {
                    case "auto":
                        cs.TableLayoutFixed = false;
                        return true;
                    case "fixed":
                        cs.TableLayoutFixed = true;
                        return true;
                }
                return false;
            case P.Clear:
                switch (Kw())
                {
                    case "none":
                        cs.Clear = Clear.None;
                        return true;
                    case "left":
                    case "inline-start":
                        cs.Clear = Clear.Left;
                        return true;
                    case "right":
                    case "inline-end":
                        cs.Clear = Clear.Right;
                        return true;
                    case "both":
                        cs.Clear = Clear.Both;
                        return true;
                }
                return false;
            case P.BorderCollapse:
                switch (Kw())
                {
                    case "collapse":
                        cs.BorderCollapse = true;
                        return true;
                    case "separate":
                        cs.BorderCollapse = false;
                        return true;
                }
                return false;
            case P.BorderSpacing:
                {
                    if (cv.Count is < 1 or > 2)
                        return false;
                    float h = 0, v = 0;
                    for (int i = 0; i < cv.Count; i++)
                    {
                        var node = Calc.Parse(t, cv[i].s, cv[i].e);
                        if (node == null)
                            return false;
                        var l = Calc.ToLen(node, u);
                        if (!l.IsLength || l.HasPercent || l.Resolve(0) < 0)
                            return false;
                        if (i == 0)
                            h = v = l.Resolve(0);
                        else
                            v = l.Resolve(0);
                    }
                    cs.BorderSpacingH = h;
                    cs.BorderSpacingV = v;
                    return true;
                }
            case P.CaptionSide:
                switch (Kw())
                {
                    case "top":
                    case "block-start":
                        cs.CaptionBottom = false;
                        return true;
                    case "bottom":
                    case "block-end":
                        cs.CaptionBottom = true;
                        return true;
                }
                return false;
            case P.EmptyCells:
                switch (Kw())
                {
                    case "show":
                        cs.EmptyCellsHide = false;
                        return true;
                    case "hide":
                        cs.EmptyCellsHide = true;
                        return true;
                }
                return false;
            case P.ColumnCount:
                if (Kw() == "auto")
                {
                    cs.ColumnCount = 0;
                    return true;
                }
                if (cv.Count == 1 && Num(t, cv[0], u) is double cc && cc >= 1 && cc == Math.Floor(cc))
                {
                    cs.ColumnCount = (int)Math.Min(cc, 1000);
                    return true;
                }
                return false;
            case P.ColumnWidth:
                if (Kw() == "auto")
                {
                    cs.ColumnWidth = Len.Auto;
                    return true;
                }
                {
                    if (cv.Count != 1)
                        return false;
                    var node = Calc.Parse(t, cv[0].s, cv[0].e);
                    if (node == null)
                        return false;
                    var l = Calc.ToLen(node, u);
                    if (!l.IsLength || l.HasPercent || l.Resolve(0) < 0)
                        return false;
                    cs.ColumnWidth = l;
                    return true;
                }
            case P.ColumnSpan:
                switch (Kw())
                {
                    case "none":
                        cs.ColumnSpanAll = false;
                        return true;
                    case "all":
                        cs.ColumnSpanAll = true;
                        return true;
                }
                return false;
            case P.ColumnFill:
                switch (Kw())
                {
                    case "balance":
                    case "balance-all":
                        cs.ColumnFillAuto = false;
                        return true;
                    case "auto":
                        cs.ColumnFillAuto = true;
                        return true;
                }
                return false;
            case P.ColumnRuleWidth:
                return BorderWidth(t, cv, u, ctx, ref cs.ColumnRuleWidth);
            case P.ColumnRuleStyle:
                return BStyle(Kw(), ref cs.ColumnRuleStyle);
            case P.ColumnRuleColor:
                return Col(t, ref cs.ColumnRuleColor);
            case P.BreakInside:
                switch (Kw())
                {
                    case "auto":
                        cs.BreakInsideAvoid = false;
                        return true;
                    case "avoid":
                    case "avoid-column":
                    case "avoid-page":
                    case "avoid-region":
                        cs.BreakInsideAvoid = true;
                        return true;
                }
                return false;
            case P.ContainerType:
                switch (Kw())
                {
                    case "normal":
                        cs.ContainerType = 0;
                        return true;
                    case "inline-size":
                        cs.ContainerType = 1;
                        return true;
                    case "size":
                        cs.ContainerType = 2;
                        return true;
                }
                return false;
            case P.ContainerName:
                {
                    if (Kw() == "none")
                    {
                        cs.ContainerNames = null;
                        return true;
                    }
                    var names = new List<string>();
                    foreach (var (s, e) in cv)
                    {
                        if (t[s].Type != Tk.Ident)
                            return false;
                        names.Add(t[s].Text);
                    }
                    cs.ContainerNames = names.Count == 0 ? null : names.ToArray();
                    return true;
                }
            case P.WritingMode:
                switch (Kw())
                {
                    case "horizontal-tb":
                    case "lr":
                    case "lr-tb":
                    case "rl":
                    case "rl-tb":
                        cs.WritingMode = 0;
                        return true;
                    case "vertical-rl":
                    case "tb-rl":
                    case "tb":
                        cs.WritingMode = 1;
                        return true;
                    case "vertical-lr":
                        cs.WritingMode = 2;
                        return true;
                    case "sideways-rl":
                        cs.WritingMode = 1;
                        return true;
                    case "sideways-lr":
                        cs.WritingMode = 2;
                        return true;
                }
                return false;
            case P.CounterReset:
            case P.CounterIncrement:
            case P.CounterSet:
                {
                    (string, int)[]? list;
                    if (Kw() == "none")
                        list = null;
                    else
                    {
                        var l = new List<(string, int)>();
                        int def = id == P.CounterIncrement ? 1 : 0;
                        for (int i = 0; i < cv.Count; i++)
                        {
                            var tk = t[cv[i].s];
                            if (tk.Type != Tk.Ident || tk.Text.ToLowerInvariant() is "none" or "initial" or "inherit" or "unset")
                                return false;
                            int v = def;
                            if (i + 1 < cv.Count && Num(t, cv[i + 1], u) is double d)
                            {
                                v = (int)Math.Round(d);
                                i++;
                            }
                            l.Add((tk.Text, v));
                        }
                        list = l.ToArray();
                    }
                    if (id == P.CounterReset)
                        cs.CounterReset = list;
                    else if (id == P.CounterIncrement)
                        cs.CounterIncrement = list;
                    else
                        cs.CounterSet = list;
                    return true;
                }
            case P.ListStylePosition:
                switch (Kw())
                {
                    case "outside":
                        cs.ListStyleInside = false;
                        return true;
                    case "inside":
                        cs.ListStyleInside = true;
                        return true;
                }
                return false;
            case P.BoxDecorationBreak:
                switch (Kw())
                {
                    case "slice":
                        cs.BoxDecorationClone = false;
                        return true;
                    case "clone":
                        cs.BoxDecorationClone = true;
                        return true;
                }
                return false;
            case P.WebkitBoxOrient:
                switch (Kw())
                {
                    case "horizontal":
                    case "inline-axis":
                        cs.WebkitBoxVertical = false;
                        return true;
                    case "vertical":
                    case "block-axis":
                        cs.WebkitBoxVertical = true;
                        return true;
                }
                return false;
            case P.Contain:
                {
                    // [scroll] none | strict | content | [ size | inline-size ] || layout || style || paint
                    byte v = 0;
                    foreach (var (s, e) in cv)
                    {
                        if (t[s].Type != Tk.Ident)
                            return false;
                        byte f = t[s].Text.ToLowerInvariant() switch
                        {
                            "none" => 0x80,
                            "strict" => ComputedStyle.CtSize | ComputedStyle.CtLayout | ComputedStyle.CtStyle | ComputedStyle.CtPaint,
                            "content" => ComputedStyle.CtLayout | ComputedStyle.CtStyle | ComputedStyle.CtPaint,
                            "size" => ComputedStyle.CtSize,
                            "inline-size" => ComputedStyle.CtInlineSize,
                            "layout" => ComputedStyle.CtLayout,
                            "style" => ComputedStyle.CtStyle,
                            "paint" => ComputedStyle.CtPaint,
                            _ => 0,
                        };
                        if (f == 0 || (v & f) != 0 && f != 0x80)
                            return false;
                        v |= f;
                    }
                    if ((v & 0x80) != 0)
                    {
                        if (cv.Count != 1)
                            return false;
                        v = 0;
                    }
                    if ((v & ComputedStyle.CtSize) != 0 && (v & ComputedStyle.CtInlineSize) != 0)
                        return false;
                    cs.Contain = v;
                    return true;
                }
        }
        return false;
    }

    private static void CopyLayout(P id, ComputedStyle from, ComputedStyle to)
    {
        switch (id)
        {
            case P.TableLayout:
                to.TableLayoutFixed = from.TableLayoutFixed;
                break;
            case P.Clear:
                to.Clear = from.Clear;
                break;
            case P.BorderCollapse:
                to.BorderCollapse = from.BorderCollapse;
                break;
            case P.BorderSpacing:
                to.BorderSpacingH = from.BorderSpacingH;
                to.BorderSpacingV = from.BorderSpacingV;
                break;
            case P.CaptionSide:
                to.CaptionBottom = from.CaptionBottom;
                break;
            case P.EmptyCells:
                to.EmptyCellsHide = from.EmptyCellsHide;
                break;
            case P.ColumnCount:
                to.ColumnCount = from.ColumnCount;
                break;
            case P.ColumnWidth:
                to.ColumnWidth = from.ColumnWidth;
                break;
            case P.ColumnSpan:
                to.ColumnSpanAll = from.ColumnSpanAll;
                break;
            case P.ColumnFill:
                to.ColumnFillAuto = from.ColumnFillAuto;
                break;
            case P.ColumnRuleWidth:
                to.ColumnRuleWidth = from == Initial ? 3 : from.ColumnRuleWidth;
                break;
            case P.ColumnRuleStyle:
                to.ColumnRuleStyle = from.ColumnRuleStyle;
                break;
            case P.ColumnRuleColor:
                to.ColumnRuleColor = from.ColumnRuleColor;
                break;
            case P.BreakInside:
                to.BreakInsideAvoid = from.BreakInsideAvoid;
                break;
            case P.ContainerType:
                to.ContainerType = from.ContainerType;
                break;
            case P.Contain:
                to.Contain = from.Contain;
                break;   // [scroll]
            case P.ContainerName:
                to.ContainerNames = from.ContainerNames;
                break;
            case P.WritingMode:
                to.WritingMode = from.WritingMode;
                break;
            case P.CounterReset:
                to.CounterReset = from.CounterReset;
                break;
            case P.CounterIncrement:
                to.CounterIncrement = from.CounterIncrement;
                break;
            case P.CounterSet:
                to.CounterSet = from.CounterSet;
                break;
            case P.ListStylePosition:
                to.ListStyleInside = from.ListStyleInside;
                break;
            case P.BoxDecorationBreak:
                to.BoxDecorationClone = from.BoxDecorationClone;
                break;
            case P.WebkitBoxOrient:
                to.WebkitBoxVertical = from.WebkitBoxVertical;
                break;
        }
    }
}

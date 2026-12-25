using System.Globalization;

namespace BdvEngine.Dom.Css;

internal sealed class ComputeCtx
{
    public ComputedStyle? Parent;
    public float RootFontSize = 16;
    public float VpW = 1280, VpH = 720, Dpr = 1;
    public Element? Element;
    public string? Pseudo;
    /// <summary>The computation read the element itself (attr()): the result can't be shared with other elements.</summary>
    public bool UsedElement;
    public UnitCtx Units => new(_fontSize, RootFontSize, VpW, VpH, _font);
    internal float _fontSize = 16;
    internal ComputedStyle? _font;   // [dom-layout] the style being computed, once its font is known (ch / ex units)
}

/// <summary>Turns declared value text into computed values (per property), incl. CSS-wide keywords.</summary>
internal static partial class StyleCompute
{
    internal static readonly ComputedStyle Initial = BuildInitial();

    private static ComputedStyle BuildInitial()
    {
        var cs = new ComputedStyle();
        return cs;
    }

    // token cache: identical value strings tokenise once
    private static readonly Dictionary<string, List<Token>> _tokCache = new();
    internal static List<Token> Tokens(string v)
    {
        lock (_tokCache)
        {
            if (_tokCache.TryGetValue(v, out var t))
                return t;
            if (_tokCache.Count > 20000)
                _tokCache.Clear();
            t = Tokenizer.Tokenize(v);
            _tokCache[v] = t;
            return t;
        }
    }

    /// <summary>Apply one declared value. Returns false when the value is invalid (→ "unset" behaviour at computed-value
    /// time, like CSS's invalid-at-computed-value-time for var() results).</summary>
    public static bool Apply(ComputedStyle cs, P id, string value, ComputeCtx ctx)
    {
        var vl = value.Trim();
        if (vl.Length == 0)
            return false;
        // CSS-wide keywords
        if (vl.Length <= 12 && Shorthand.IsWideKeyword(vl))
        {
            var kw = vl.ToLowerInvariant();
            bool inh = kw == "inherit" || ((kw is "unset" or "revert" or "revert-layer") && Props.Def(id).Inherited);
            Copy(id, inh && ctx.Parent != null ? ctx.Parent : Initial, cs, ctx);
            return true;
        }
        // [dom-text] url() cursors are kept whole ("url(…) [x y], …, keyword"): the input dispatcher shows the image, else the keyword
        if (id == P.Cursor && vl.Contains("url(", StringComparison.OrdinalIgnoreCase))
        {
            cs.Cursor = vl;
            return true;
        }
        var t = Tokens(vl);
        try
        {
            return ApplyTokens(cs, id, t, ctx);
        }
        catch (Exception) { return false; }
    }

    private static bool ApplyTokens(ComputedStyle cs, P id, List<Token> t, ComputeCtx ctx)
    {
        int n = t.Count;
        var cv = Shorthand.Components(t, 0, n);
        if (cv.Count == 0)
            return false;
        string Kw() => cv.Count == 1 && t[cv[0].s].Type == Tk.Ident ? t[cv[0].s].Text.ToLowerInvariant() : "";
        var u = ctx.Units;
        switch (id)
        {
            case P.Display:
                return Display(cs, cv, t);
            case P.Position:
                switch (Kw())
                {
                    case "static":
                        cs.Position = Position.Static;
                        return true;
                    case "relative":
                        cs.Position = Position.Relative;
                        return true;
                    case "absolute":
                        cs.Position = Position.Absolute;
                        return true;
                    case "fixed":
                        cs.Position = Position.Fixed;
                        return true;
                    case "sticky":
                        cs.Position = Position.Sticky;
                        return true;
                }
                return false;
            case P.Top:
                return LenAuto(t, cv, u, ref cs.Top);
            case P.Right:
                return LenAuto(t, cv, u, ref cs.Right);
            case P.Bottom:
                return LenAuto(t, cv, u, ref cs.Bottom);
            case P.Left:
                return LenAuto(t, cv, u, ref cs.Left);
            case P.Width:
                return SizeLen(t, cv, u, ref cs.Width, allowAuto: true);
            case P.Height:
                return SizeLen(t, cv, u, ref cs.Height, allowAuto: true);
            case P.MinWidth:
                return SizeLen(t, cv, u, ref cs.MinWidth, allowAuto: true);
            case P.MinHeight:
                return SizeLen(t, cv, u, ref cs.MinHeight, allowAuto: true);
            case P.MaxWidth:
                return SizeLen(t, cv, u, ref cs.MaxWidth, allowNone: true);
            case P.MaxHeight:
                return SizeLen(t, cv, u, ref cs.MaxHeight, allowNone: true);
            case P.MarginTop:
                return LenAuto(t, cv, u, ref cs.MarginTop);
            case P.MarginRight:
                return LenAuto(t, cv, u, ref cs.MarginRight);
            case P.MarginBottom:
                return LenAuto(t, cv, u, ref cs.MarginBottom);
            case P.MarginLeft:
                return LenAuto(t, cv, u, ref cs.MarginLeft);
            case P.PaddingTop:
                return LenNonNeg(t, cv, u, ref cs.PaddingTop);
            case P.PaddingRight:
                return LenNonNeg(t, cv, u, ref cs.PaddingRight);
            case P.PaddingBottom:
                return LenNonNeg(t, cv, u, ref cs.PaddingBottom);
            case P.PaddingLeft:
                return LenNonNeg(t, cv, u, ref cs.PaddingLeft);
            case P.BorderTopWidth:
                return BorderWidth(t, cv, u, ctx, ref cs.BorderTopWidth);
            case P.BorderRightWidth:
                return BorderWidth(t, cv, u, ctx, ref cs.BorderRightWidth);
            case P.BorderBottomWidth:
                return BorderWidth(t, cv, u, ctx, ref cs.BorderBottomWidth);
            case P.BorderLeftWidth:
                return BorderWidth(t, cv, u, ctx, ref cs.BorderLeftWidth);
            case P.BorderTopStyle:
                return BStyle(Kw(), ref cs.BorderTopStyle);
            case P.BorderRightStyle:
                return BStyle(Kw(), ref cs.BorderRightStyle);
            case P.BorderBottomStyle:
                return BStyle(Kw(), ref cs.BorderBottomStyle);
            case P.BorderLeftStyle:
                return BStyle(Kw(), ref cs.BorderLeftStyle);
            case P.BorderTopColor:
                return Col(t, ref cs.BorderTopColor);
            case P.BorderRightColor:
                return Col(t, ref cs.BorderRightColor);
            case P.BorderBottomColor:
                return Col(t, ref cs.BorderBottomColor);
            case P.BorderLeftColor:
                return Col(t, ref cs.BorderLeftColor);
            case P.BorderTopLeftRadius:
                return Radius(t, cv, u, ref cs.RadiusTLx, ref cs.RadiusTLy);
            case P.BorderTopRightRadius:
                return Radius(t, cv, u, ref cs.RadiusTRx, ref cs.RadiusTRy);
            case P.BorderBottomRightRadius:
                return Radius(t, cv, u, ref cs.RadiusBRx, ref cs.RadiusBRy);
            case P.BorderBottomLeftRadius:
                return Radius(t, cv, u, ref cs.RadiusBLx, ref cs.RadiusBLy);
            case P.BoxSizing:
                switch (Kw())
                {
                    case "content-box":
                        cs.BoxSizing = BoxSizing.ContentBox;
                        return true;
                    case "border-box":
                        cs.BoxSizing = BoxSizing.BorderBox;
                        return true;
                }
                return false;
            case P.Float:
                switch (Kw())
                {
                    case "none":
                        cs.Float = Float.None;
                        return true;
                    case "left":
                    case "inline-start":
                        cs.Float = Float.Left;
                        return true;
                    case "right":
                    case "inline-end":
                        cs.Float = Float.Right;
                        return true;
                }
                return false;
            case P.OverflowX:
                return Ovf(Kw(), ref cs.OverflowX);
            case P.OverflowY:
                return Ovf(Kw(), ref cs.OverflowY);
            case P.ZIndex:
                if (Kw() == "auto")
                {
                    cs.ZIndex = null;
                    return true;
                }
                if (cv.Count == 1 && Num(t, cv[0], u) is double z)
                {
                    cs.ZIndex = (int)Math.Clamp(Math.Round(z), int.MinValue, int.MaxValue);
                    return true;
                }
                return false;
            case P.Visibility:
                switch (Kw())
                {
                    case "visible":
                        cs.Visibility = Visibility.Visible;
                        return true;
                    case "hidden":
                        cs.Visibility = Visibility.Hidden;
                        return true;
                    case "collapse":
                        cs.Visibility = Visibility.Collapse;
                        return true;
                }
                return false;
            case P.Opacity:
                if (cv.Count == 1 && Num(t, cv[0], u, allowPercent: true) is double o)
                {
                    cs.Opacity = (float)Math.Clamp(o, 0, 1);
                    return true;
                }
                return false;
            case P.FlexDirection:
                switch (Kw())
                {
                    case "row":
                        cs.FlexDirection = FlexDirection.Row;
                        return true;
                    case "row-reverse":
                        cs.FlexDirection = FlexDirection.RowReverse;
                        return true;
                    case "column":
                        cs.FlexDirection = FlexDirection.Column;
                        return true;
                    case "column-reverse":
                        cs.FlexDirection = FlexDirection.ColumnReverse;
                        return true;
                }
                return false;
            case P.FlexWrap:
                switch (Kw())
                {
                    case "nowrap":
                        cs.FlexWrap = FlexWrap.NoWrap;
                        return true;
                    case "wrap":
                        cs.FlexWrap = FlexWrap.Wrap;
                        return true;
                    case "wrap-reverse":
                        cs.FlexWrap = FlexWrap.WrapReverse;
                        return true;
                }
                return false;
            case P.JustifyContent:
                return AlignValue(t, cv, ref cs.JustifyContent);
            case P.AlignItems:
                return AlignValue(t, cv, ref cs.AlignItems);
            case P.AlignSelf:
                return AlignValue(t, cv, ref cs.AlignSelf);
            case P.AlignContent:
                return AlignValue(t, cv, ref cs.AlignContent);
            case P.JustifyItems:
                return AlignValue(t, cv, ref cs.JustifyItems);
            case P.JustifySelf:
                return AlignValue(t, cv, ref cs.JustifySelf);
            case P.FlexGrow:
                if (cv.Count == 1 && Num(t, cv[0], u) is double fg && fg >= 0)
                {
                    cs.FlexGrow = (float)fg;
                    return true;
                }
                return false;
            case P.FlexShrink:
                if (cv.Count == 1 && Num(t, cv[0], u) is double fsh && fsh >= 0)
                {
                    cs.FlexShrink = (float)fsh;
                    return true;
                }
                return false;
            case P.FlexBasis:
                if (Kw() == "content")
                {
                    cs.FlexBasis = new Len(LU.Content);
                    return true;
                }
                return SizeLen(t, cv, u, ref cs.FlexBasis, allowAuto: true);
            case P.Order:
                if (cv.Count == 1 && Num(t, cv[0], u) is double od)
                {
                    cs.Order = (int)od;
                    return true;
                }
                return false;
            case P.RowGap:
                if (Kw() == "normal")
                {
                    cs.RowGap = Len.Normal;
                    return true;
                }
                return LenNonNeg(t, cv, u, ref cs.RowGap);
            case P.ColumnGap:
                if (Kw() == "normal")
                {
                    cs.ColumnGap = Len.Normal;
                    return true;
                }
                return LenNonNeg(t, cv, u, ref cs.ColumnGap);
            case P.GridTemplateColumns:
                return Grid.TrackListValue(t, u, out cs.GridTemplateColumns);
            case P.GridTemplateRows:
                return Grid.TrackListValue(t, u, out cs.GridTemplateRows);
            case P.GridAutoColumns:
                {
                    var l = Grid.TrackSizes(t, 0, t.Count, u);
                    if (l == null)
                        return false;
                    cs.GridAutoColumns = l;
                    return true;
                }
            case P.GridAutoRows:
                {
                    var l = Grid.TrackSizes(t, 0, t.Count, u);
                    if (l == null)
                        return false;
                    cs.GridAutoRows = l;
                    return true;
                }
            case P.GridAutoFlow:
                {
                    bool col = false, dense = false;
                    foreach (var (a, b) in cv)
                    {
                        var w = t[a].Text.ToLowerInvariant();
                        if (w == "column")
                            col = true;
                        else if (w == "dense")
                            dense = true;
                        else if (w != "row")
                            return false;
                    }
                    cs.GridAutoFlow = col ? (dense ? GridAutoFlow.ColumnDense : GridAutoFlow.Column) : (dense ? GridAutoFlow.RowDense : GridAutoFlow.Row);
                    return true;
                }
            case P.GridColumnStart:
                return Grid.Line(t, cv, out cs.GridColumnStart);
            case P.GridColumnEnd:
                return Grid.Line(t, cv, out cs.GridColumnEnd);
            case P.GridRowStart:
                return Grid.Line(t, cv, out cs.GridRowStart);
            case P.GridRowEnd:
                return Grid.Line(t, cv, out cs.GridRowEnd);
            case P.VerticalAlign:
                {
                    switch (Kw())
                    {
                        case "baseline":
                            cs.VerticalAlign = VAlign.Baseline;
                            return true;
                        case "sub":
                            cs.VerticalAlign = VAlign.Sub;
                            return true;
                        case "super":
                            cs.VerticalAlign = VAlign.Super;
                            return true;
                        case "text-top":
                            cs.VerticalAlign = VAlign.TextTop;
                            return true;
                        case "text-bottom":
                            cs.VerticalAlign = VAlign.TextBottom;
                            return true;
                        case "middle":
                            cs.VerticalAlign = VAlign.Middle;
                            return true;
                        case "top":
                            cs.VerticalAlign = VAlign.Top;
                            return true;
                        case "bottom":
                            cs.VerticalAlign = VAlign.Bottom;
                            return true;
                    }
                    if (cv.Count == 1 && Calc.Parse(t, cv[0].s, cv[0].e) is { } vn)
                    {
                        var l = Calc.ToLen(vn, u);
                        if (!l.IsLength)
                            return false;
                        cs.VerticalAlign = VAlign.Length;
                        // percentages refer to the line-height
                        cs.VerticalAlignLen = l;
                        return true;
                    }
                    return false;
                }
            case P.AspectRatio:
                {
                    cs.AspectRatioAuto = false;
                    cs.AspectRatio = 0;
                    double? a = null, b = null;
                    bool slash = false;
                    foreach (var (x, y) in cv)
                    {
                        if (t[x].IsIdent("auto"))
                        {
                            cs.AspectRatioAuto = true;
                            continue;
                        }
                        if (t[x].IsDelim('/'))
                        {
                            slash = true;
                            continue;
                        }
                        var num = Num(t, (x, y), u);
                        if (num == null)
                            return false;
                        if (!slash)
                            a = num;
                        else
                            b = num;
                    }
                    if (a is double av)
                        cs.AspectRatio = (float)(b is double bv && bv != 0 ? av / bv : av);
                    else
                        cs.AspectRatioAuto = true;
                    return true;
                }
            case P.Isolation:
                cs.Isolation = Kw() == "isolate" ? Isolation.Isolate : Isolation.Auto;
                return Kw() is "isolate" or "auto";
            case P.MixBlendMode:
                cs.MixBlendMode = Kw();
                return cs.MixBlendMode.Length > 0;
            case P.Direction:
                cs.Rtl = Kw() == "rtl";
                return Kw() is "rtl" or "ltr";
            case P.ListStyleType:
                cs.ListStyleType = Kw().Length > 0 ? Kw() : Tokenizer.Serialize(t);
                return true;

            // ── paint ──
            case P.Color:
                {
                    var c = ColorParser.Parse(t, 0, n);
                    if (c == null)
                        return false;
                    cs.Color = c.Value.Current ? (ctx.Parent?.Color ?? CColor.Black) : c.Value;
                    return true;
                }
            case P.BackgroundColor:
                return Col(t, ref cs.BackgroundColor);
            case P.BackgroundImage:
                {
                    var layers = new List<object?>();
                    foreach (var (a, b) in TokenStream.SplitCommas(t, 0, n))
                    {
                        var lcs = Shorthand.Components(t, a, b);
                        if (lcs.Count == 1 && t[lcs[0].s].IsIdent("none"))
                        {
                            layers.Add(null);
                            continue;
                        }
                        var img = ImageParser.Parse(t, a, b);
                        if (img == null)
                            return false;
                        layers.Add(img);
                    }
                    EnsureLayers(cs, layers.Count);
                    for (int i = 0; i < layers.Count; i++)
                        cs.Background[i].Image = layers[i];
                    cs.Background = Trim(cs.Background, layers.Count);
                    return true;
                }
            case P.BackgroundPositionX:
                return BgList(cs, t, n, (L, a, b) => { var p = PosLen(t, a, b, u, true); if (p == null) return false; L.PosX = p.Value; return true; });
            case P.BackgroundPositionY:
                return BgList(cs, t, n, (L, a, b) => { var p = PosLen(t, a, b, u, false); if (p == null) return false; L.PosY = p.Value; return true; });
            case P.BackgroundSize:
                return BgList(cs, t, n, (L, a, b) =>
                {
                    var c2 = Shorthand.Components(t, a, b);
                    if (c2.Count == 1 && t[c2[0].s].Type == Tk.Ident && t[c2[0].s].Text.ToLowerInvariant() is "cover" or "contain")
                    {
                        L.SizeKeyword = (byte)(t[c2[0].s].Text.ToLowerInvariant() == "cover" ? 1 : 2);
                        L.SizeX = L.SizeY = Len.Auto;
                        return true;
                    }
                    if (c2.Count is < 1 or > 2)
                        return false;
                    L.SizeKeyword = 0;
                    Len SizeOne((int s, int e) r) => t[r.s].IsIdent("auto") ? Len.Auto : Calc.Parse(t, r.s, r.e) is { } nn ? Calc.ToLen(nn, u) : new Len(LU.None);
                    L.SizeX = SizeOne(c2[0]);
                    L.SizeY = c2.Count > 1 ? SizeOne(c2[1]) : Len.Auto;
                    return !L.SizeX.IsNone && !L.SizeY.IsNone;
                });
            case P.BackgroundRepeat:
                return BgList(cs, t, n, (L, a, b) =>
                {
                    var c2 = Shorthand.Components(t, a, b);
                    if (c2.Count == 1)
                    {
                        switch (t[c2[0].s].Text.ToLowerInvariant())
                        {
                            case "repeat-x":
                                L.RepeatX = BgRepeat.Repeat;
                                L.RepeatY = BgRepeat.NoRepeat;
                                return true;
                            case "repeat-y":
                                L.RepeatX = BgRepeat.NoRepeat;
                                L.RepeatY = BgRepeat.Repeat;
                                return true;
                        }
                    }
                    if (c2.Count is < 1 or > 2)
                        return false;
                    var rx = Rep(t[c2[0].s].Text);
                    var ry = c2.Count > 1 ? Rep(t[c2[1].s].Text) : rx;
                    if (rx == null || ry == null)
                        return false;
                    L.RepeatX = rx.Value;
                    L.RepeatY = ry.Value;
                    return true;
                });
            case P.BackgroundClip:
                return BgList(cs, t, n, (L, a, b) => { var bx = Box(Tokenizer.Serialize(t, a, b)); if (bx == null) return false; L.Clip = bx.Value; return true; });
            case P.BackgroundOrigin:
                return BgList(cs, t, n, (L, a, b) => { var bx = Box(Tokenizer.Serialize(t, a, b)); if (bx == null) return false; L.Origin = bx.Value; return true; });
            case P.BackgroundAttachment:
                return true;
            // [mask] the background layer machinery on cs.Mask
            case P.MaskImage:
            case P.MaskPositionX:
            case P.MaskPositionY:
            case P.MaskSize:
            case P.MaskRepeat:
            case P.MaskOrigin:
            case P.MaskClip:
                return OnMask(cs, () => ApplyTokens(cs, BgOf(id), t, ctx));
            case P.MaskMode:
                foreach (var (a, b) in TokenStream.SplitCommas(t, 0, n))
                if (Tokenizer.Serialize(t, a, b).Trim().ToLowerInvariant() is not ("alpha" or "luminance" or "match-source"))
                    return false;
                return true;
            case P.MaskComposite:
                foreach (var (a, b) in TokenStream.SplitCommas(t, 0, n))
                if (Tokenizer.Serialize(t, a, b).Trim().ToLowerInvariant() is not ("add" or "subtract" or "intersect" or "exclude"))
                    return false;
                return true;
            case P.BoxShadow:
            case P.TextShadow:
                {
                    if (Kw() == "none")
                    {
                        if (id == P.BoxShadow)
                            cs.BoxShadow = Array.Empty<Shadow>();
                        else
                            cs.TextShadow = Array.Empty<Shadow>();
                        return true;
                    }
                    var list = ShadowParser.Parse(t, 0, n, id == P.TextShadow);
                    if (list == null)
                        return false;
                    var arr = new Shadow[list.Count];
                    for (int i = 0; i < list.Count; i++)
                    {
                        var (lens, col, inset) = list[i];
                        float L(int k) => k < lens.Length ? Calc.ToLen(lens[k], u).Resolve(0) : 0;
                        arr[i] = new Shadow(L(0), L(1), Math.Max(0, L(2)), id == P.BoxShadow ? L(3) : 0, col, inset);
                    }
                    if (id == P.BoxShadow)
                        cs.BoxShadow = arr;
                    else
                        cs.TextShadow = arr;
                    return true;
                }
            case P.Transform:
                {
                    if (Kw() == "none")
                    {
                        cs.Transform = Array.Empty<TfFn>();
                        return true;
                    }
                    var specs = TransformParser.Parse(t, 0, n);
                    if (specs == null)
                        return false;
                    var fns = new List<TfFn>(specs.Count);
                    foreach (var sp in specs)
                    {
                        var f = Transforms.Compute(sp, u);
                        if (f == null)
                            return false;
                        fns.Add(f.Value);
                    }
                    cs.Transform = fns.ToArray();
                    return true;
                }
            case P.TransformOrigin:
                {
                    if (cv.Count is < 1 or > 3)
                        return false;
                    var pos = Shorthand.PositionXY(t, cv.Take(Math.Min(2, cv.Count)).ToList());
                    if (pos == null)
                        return false;
                    var x = ImageParser.PosNode(pos.Value.x);
                    var y = ImageParser.PosNode(pos.Value.y);
                    if (x == null || y == null)
                        return false;
                    cs.TransformOriginX = Calc.ToLen(x, u);
                    cs.TransformOriginY = Calc.ToLen(y, u);
                    return true;
                }
            case P.Translate:
            case P.Rotate:
            case P.Scale:
                {
                    var list = new List<TfFn>(cs.IndividualTransforms.Where(f => !IsKindOf(f.Kind, id)));
                    if (Kw() != "none")
                    {
                        var f = Transforms.ComputeIndividual(id, t, cv, u);
                        if (f == null)
                            return false;
                        list.Add(f.Value);
                    }
                    // canonical order: translate, rotate, scale
                    list.Sort((a, b) => Rank(a.Kind).CompareTo(Rank(b.Kind)));
                    cs.IndividualTransforms = list.ToArray();
                    return true;
                }
            case P.Filter:
            case P.BackdropFilter:
                {
                    if (Kw() == "none")
                    {
                        if (id == P.Filter)
                            cs.Filter = Array.Empty<FilterFn>();
                        else
                            cs.BackdropFilter = Array.Empty<FilterFn>();
                        return true;
                    }
                    var f = Filters.Parse(t, cv, u);
                    if (f == null)
                        return false;
                    if (id == P.Filter)
                        cs.Filter = f;
                    else
                        cs.BackdropFilter = f;
                    return true;
                }
            case P.ClipPath:
                {
                    if (Kw() == "none")
                    {
                        cs.ClipPath = null;
                        return true;
                    }
                    var c = ClipPaths.Parse(t, cv, u);
                    if (c == null)
                        return false;
                    cs.ClipPath = c;
                    return true;
                }
            case P.OutlineWidth:
                return BorderWidth(t, cv, u, ctx, ref cs.OutlineWidth);
            case P.OutlineStyle:
                return Kw() == "auto" ? (cs.OutlineStyle = BorderStyle.Solid) == BorderStyle.Solid : BStyle(Kw(), ref cs.OutlineStyle);
            case P.OutlineColor:
                if (Kw() == "invert")
                {
                    cs.OutlineColor = CColor.CurrentColor;
                    return true;
                }
                return Col(t, ref cs.OutlineColor);
            case P.OutlineOffset:
                {
                    var l = Lengthish(t, cv, u);
                    if (l == null)
                        return false;
                    cs.OutlineOffset = l.Value.Resolve(0);
                    return true;
                }
            case P.Cursor:
                {
                    // url(...) fallbacks: keep the last keyword
                    var last = cv[^1];
                    cs.Cursor = t[last.s].Type == Tk.Ident ? t[last.s].Text.ToLowerInvariant() : "auto";
                    return true;
                }
            case P.PointerEvents:
                switch (Kw())
                {
                    case "auto":
                        cs.PointerEvents = PointerEvents.Auto;
                        return true;
                    case "none":
                        cs.PointerEvents = PointerEvents.None;
                        return true;
                    case "all":
                        cs.PointerEvents = PointerEvents.All;
                        return true;
                    case "visiblepainted":
                        cs.PointerEvents = PointerEvents.VisiblePainted;
                        return true;
                    case "visible":
                        cs.PointerEvents = PointerEvents.Visible;
                        return true;
                    case "painted":
                        cs.PointerEvents = PointerEvents.Painted;
                        return true;
                    case "fill":
                        cs.PointerEvents = PointerEvents.Fill;
                        return true;
                    case "stroke":
                        cs.PointerEvents = PointerEvents.Stroke;
                        return true;
                    case "visiblefill":
                    case "visiblestroke":
                    case "bounding-box":
                        cs.PointerEvents = PointerEvents.Auto;
                        return true;
                }
                return false;
            case P.UserSelect:
                switch (Kw())
                {
                    case "auto":
                        cs.UserSelect = UserSelect.Auto;
                        return true;
                    case "none":
                        cs.UserSelect = UserSelect.None;
                        return true;
                    case "text":
                        cs.UserSelect = UserSelect.Text;
                        return true;
                    case "all":
                        cs.UserSelect = UserSelect.All;
                        return true;
                    case "contain":
                        cs.UserSelect = UserSelect.Contain;
                        return true;
                }
                return false;
            case P.ImageRendering:
                switch (Kw())
                {
                    case "auto":
                        cs.ImageRendering = ImageRendering.Auto;
                        return true;
                    case "pixelated":
                        cs.ImageRendering = ImageRendering.Pixelated;
                        return true;
                    case "crisp-edges":
                    case "-webkit-optimize-contrast":
                    case "-moz-crisp-edges":
                    case "optimizespeed":
                        cs.ImageRendering = ImageRendering.CrispEdges;
                        return true;
                    case "smooth":
                    case "optimizequality":
                        cs.ImageRendering = ImageRendering.Smooth;
                        return true;
                    case "high-quality":
                        cs.ImageRendering = ImageRendering.HighQuality;
                        return true;
                }
                return false;
            case P.ObjectFit:
                switch (Kw())
                {
                    case "fill":
                        cs.ObjectFit = ObjectFit.Fill;
                        return true;
                    case "contain":
                        cs.ObjectFit = ObjectFit.Contain;
                        return true;
                    case "cover":
                        cs.ObjectFit = ObjectFit.Cover;
                        return true;
                    case "none":
                        cs.ObjectFit = ObjectFit.None;
                        return true;
                    case "scale-down":
                        cs.ObjectFit = ObjectFit.ScaleDown;
                        return true;
                }
                return false;
            case P.ObjectPosition:
                {
                    var pos = Shorthand.PositionXY(t, cv);
                    if (pos == null)
                        return false;
                    var x = ImageParser.PosNode(pos.Value.x);
                    var y = ImageParser.PosNode(pos.Value.y);
                    if (x == null || y == null)
                        return false;
                    cs.ObjectPositionX = Calc.ToLen(x, u);
                    cs.ObjectPositionY = Calc.ToLen(y, u);
                    return true;
                }
            case P.Content:
                return ContentVal(cs, t, cv, ctx);
            case P.TransitionProperty:
                return ListOf(t, n, (a, b) => Tokenizer.Serialize(t, a, b).ToLowerInvariant(), out var props) && SetTransitions(cs, props, null, null, null);
            case P.TransitionDuration:
                return ListOf(t, n, (a, b) => Ms(t, a, b, u), out var durs) && SetTransitions(cs, null, durs, null, null);
            case P.TransitionTimingFunction:
                return ListOf(t, n, (a, b) => Timing.Parse(t, a, b), out var tfs) && SetTransitions(cs, null, null, tfs, null);
            case P.TransitionDelay:
                return ListOf(t, n, (a, b) => Ms(t, a, b, u, allowNegative: true), out var dels) && SetTransitions(cs, null, null, null, dels);
            case P.AnimationName:
                return ListOf(t, n, (a, b) => t[a].Type == Tk.String ? t[a].Text : Tokenizer.Serialize(t, a, b), out var names) && SetAnim(cs, names.Count, (d, i) => d.Name = names[i]);
            case P.AnimationDuration:
                return ListOf(t, n, (a, b) => Ms(t, a, b, u), out var ad) && SetAnim(cs, ad.Count, (d, i) => d.DurationMs = ad[i] ?? 0);
            case P.AnimationDelay:
                return ListOf(t, n, (a, b) => Ms(t, a, b, u, allowNegative: true), out var adl) && SetAnim(cs, adl.Count, (d, i) => d.DelayMs = adl[i] ?? 0);
            case P.AnimationTimingFunction:
                return ListOf(t, n, (a, b) => Timing.Parse(t, a, b), out var atf) && SetAnim(cs, atf.Count, (d, i) => d.Timing = atf[i] ?? Timing.Ease);
            case P.AnimationIterationCount:
                return ListOf(t, n, (a, b) => t[a].IsIdent("infinite") ? float.PositiveInfinity : t[a].Type == Tk.Number ? (float?)t[a].Num : null, out var it)
                    && SetAnim(cs, it.Count, (d, i) => d.Iterations = it[i] ?? 1);
            case P.AnimationDirection:
                return ListOf(t, n, (a, b) => Tokenizer.Serialize(t, a, b).ToLowerInvariant(), out var dirs) && SetAnim(cs, dirs.Count, (d, i) => d.Direction = dirs[i]);
            case P.AnimationFillMode:
                return ListOf(t, n, (a, b) => Tokenizer.Serialize(t, a, b).ToLowerInvariant(), out var fills) && SetAnim(cs, fills.Count, (d, i) => d.FillMode = fills[i]);
            case P.AnimationPlayState:
                return ListOf(t, n, (a, b) => Tokenizer.Serialize(t, a, b).ToLowerInvariant(), out var ps) && SetAnim(cs, ps.Count, (d, i) => d.Paused = ps[i] == "paused");
            case P.Appearance:
                cs.Appearance = Kw() is "none" ? Appearance.None : Appearance.Auto;
                return true;
            case P.ScrollbarWidth:
                switch (Kw())
                {
                    case "auto":
                        cs.ScrollbarWidth = ScrollbarWidth.Auto;
                        return true;
                    case "thin":
                        cs.ScrollbarWidth = ScrollbarWidth.Thin;
                        return true;
                    case "none":
                        cs.ScrollbarWidth = ScrollbarWidth.None;
                        return true;
                }
                return false;
            case P.ScrollbarColor:
                {
                    if (Kw() == "auto")
                    {
                        cs.ScrollbarThumb = cs.ScrollbarTrack = null;
                        return true;
                    }
                    if (cv.Count != 2)
                        return false;
                    var a = ColorParser.Parse(t, cv[0].s, cv[0].e);
                    var b = ColorParser.Parse(t, cv[1].s, cv[1].e);
                    if (a == null || b == null)
                        return false;
                    cs.ScrollbarThumb = a.Value.Resolve(cs.Color);
                    cs.ScrollbarTrack = b.Value.Resolve(cs.Color);
                    return true;
                }
            case P.CaretColor:
                if (Kw() == "auto")
                {
                    cs.CaretColor = null;
                    return true;
                }
                {
                    var c = ColorParser.Parse(t, 0, n);
                    if (c == null)
                        return false;
                    cs.CaretColor = c.Value.Resolve(cs.Color);
                    return true;
                }
            case P.AccentColor:
                if (Kw() == "auto")
                {
                    cs.AccentColor = null;
                    return true;
                }
                {
                    var c = ColorParser.Parse(t, 0, n);
                    if (c == null)
                        return false;
                    cs.AccentColor = c.Value.Resolve(cs.Color);
                    return true;
                }
            case P.WillChange:
                {
                    // only the transform hint matters here: the painter keeps such a layer's text raster scale coarse (Chrome keeps
                    // a will-change: transform layer's raster scale while the scale animates)
                    bool wct = false;
                    for (int i = 0; i < n; i++)
                    if (t[i].Type == Tk.Ident && t[i].Text.ToLowerInvariant() is "transform" or "scale" or "rotate" or "translate")
                        wct = true;
                    cs.WillChangeTransform = wct;
                    return true;
                }
            case P.FontSmoothing:
                cs.FontSmoothingAA = Kw() is "antialiased" or "grayscale" or "none";
                return Kw().Length > 0;
            case P.Resize:
            case P.TextRendering:
            case P.Hyphens:
            case P.FontFeatureSettings:
            case P.FontStretch:
                return true;

            // ── SVG paint: kept as text for the SVG rasteriser ──
            case P.Fill:
            case P.FillOpacity:
            case P.FillRule:
            case P.Stroke:
            case P.StrokeWidth:
            case P.StrokeOpacity:
            case P.StrokeDasharray:
            case P.StrokeDashoffset:
            case P.StrokeLinecap:
            case P.StrokeLinejoin:
            case P.StrokeMiterlimit:
            case P.PaintOrder:
                {
                    var v = Tokenizer.Serialize(t, 0, n).Trim();
                    if (id is P.FillRule or P.StrokeLinecap or P.StrokeLinejoin or P.PaintOrder)
                        v = v.ToLowerInvariant();
                    cs.Svg = cs.Svg.With(id, v);
                    cs.SvgOwn |= SvgPaint.Bit(id);
                    return true;
                }
            case P.TransformBox:
                switch (Kw())
                {
                    case "content-box":
                    case "border-box":
                    case "fill-box":
                    case "stroke-box":
                    case "view-box":
                        cs.TransformBox = Kw();
                        return true;
                }
                return false;
            case P.TextAnchor:
                switch (Kw())
                {
                    case "start":
                    case "middle":
                    case "end":
                        cs.TextAnchor = Kw();
                        return true;
                }
                return false;
            case P.DominantBaseline:
                switch (Kw())
                {
                    case "auto":
                    case "alphabetic":
                    case "middle":
                    case "central":
                    case "hanging":
                    case "ideographic":
                    case "mathematical":
                    case "text-before-edge":
                    case "text-after-edge":
                    case "text-top":
                    case "text-bottom":
                    case "use-script":
                    case "no-change":
                    case "reset-size":
                        cs.DominantBaseline = Kw() is "use-script" or "no-change" or "reset-size" ? "auto" : Kw();
                        return true;
                }
                return false;

            // ── border-image ──
            case P.BorderImageSource:
                {
                    var bi = cs.BorderImage?.Clone() ?? new BorderImageDef();
                    if (Kw() == "none")
                        bi.Source = null;
                    else
                    {
                        var img = ImageParser.Parse(t, 0, n);
                        if (img == null)
                            return false;
                        bi.Source = img;
                    }
                    cs.BorderImage = bi;
                    return true;
                }
            case P.BorderImageSlice:
                {
                    var bi = cs.BorderImage?.Clone() ?? new BorderImageDef();
                    var vals = new List<(float v, bool pct)>();
                    bool fill = false;
                    foreach (var (a, b) in cv)
                    {
                        var tk = t[a];
                        if (tk.IsIdent("fill"))
                        {
                            fill = true;
                            continue;
                        }
                        if (tk.Type == Tk.Number && tk.Num >= 0)
                            vals.Add(((float)tk.Num, false));
                        else if (tk.Type == Tk.Percentage && tk.Num >= 0)
                            vals.Add(((float)tk.Num, true));
                        else
                            return false;
                    }
                    if (vals.Count is < 1 or > 4)
                        return false;
                    for (int k = 0; k < 4; k++)
                    {
                        var (v, pct) = vals[Box4Index(k, vals.Count)];
                        bi.Slice[k] = v;
                        bi.SlicePct[k] = pct;
                    }
                    bi.Fill = fill;
                    cs.BorderImage = bi;
                    return true;
                }
            case P.BorderImageWidth:
            case P.BorderImageOutset:
                {
                    var bi = cs.BorderImage?.Clone() ?? new BorderImageDef();
                    if (cv.Count is < 1 or > 4)
                        return false;
                    var items = new List<(Len l, bool num, bool auto)>();
                    foreach (var (a, b) in cv)
                    {
                        var tk = t[a];
                        if (id == P.BorderImageWidth && tk.IsIdent("auto"))
                        {
                            items.Add((Len.Zero, false, true));
                            continue;
                        }
                        if (tk.Type == Tk.Number && tk.Num >= 0)
                        {
                            items.Add((Len.Pixels((float)tk.Num), true, false));
                            continue;
                        }
                        var node = Calc.Parse(t, a, b);
                        if (node == null)
                            return false;
                        var l = Calc.ToLen(node, u);
                        if (l.Unit == LU.Pct && id == P.BorderImageOutset)
                            return false;
                        items.Add((l, false, false));
                    }
                    for (int k = 0; k < 4; k++)
                    {
                        var (l, num, auto) = items[Box4Index(k, items.Count)];
                        if (id == P.BorderImageWidth)
                        {
                            bi.Width[k] = l;
                            bi.WidthIsNumber[k] = num;
                            bi.WidthAuto[k] = auto;
                        }
                        else
                        {
                            bi.Outset[k] = l;
                            bi.OutsetIsNumber[k] = num;
                        }
                    }
                    cs.BorderImage = bi;
                    return true;
                }
            case P.BorderImageRepeat:
                {
                    var bi = cs.BorderImage?.Clone() ?? new BorderImageDef();
                    if (cv.Count is < 1 or > 2)
                        return false;
                    BgRepeat? R(int k) => t[cv[k].s].Type != Tk.Ident ? null : t[cv[k].s].Text.ToLowerInvariant() switch
                    {
                        "stretch" => BgRepeat.NoRepeat,
                        "repeat" => BgRepeat.Repeat,
                        "round" => BgRepeat.Round,
                        "space" => BgRepeat.Space,
                        _ => null,
                    };
                    var rx = R(0);
                    var ry = R(cv.Count - 1);
                    if (rx == null || ry == null)
                        return false;
                    bi.RepeatX = rx.Value;
                    bi.RepeatY = ry.Value;
                    cs.BorderImage = bi;
                    return true;
                }

            // ── text ──
            case P.FontFamily:
                {
                    var fams = new List<string>();
                    foreach (var (a, b) in TokenStream.SplitCommas(t, 0, n))
                    {
                        var fc = Shorthand.Components(t, a, b);
                        if (fc.Count == 0)
                            return false;
                        if (fc.Count == 1 && t[fc[0].s].Type == Tk.String)
                            fams.Add(t[fc[0].s].Text);
                        else
                            fams.Add(string.Join(' ', fc.Select(c => Tokenizer.Serialize(t, c.s, c.e))));
                    }
                    if (fams.Count == 0)
                        return false;
                    cs.FontFamily = fams.ToArray();
                    return true;
                }
            case P.FontSize:
                return FontSize(cs, t, cv, ctx);
            case P.FontWeight:
                {
                    int pw = ctx.Parent?.FontWeight ?? 400;
                    switch (Kw())
                    {
                        case "normal":
                            cs.FontWeight = 400;
                            return true;
                        case "bold":
                            cs.FontWeight = 700;
                            return true;
                        case "bolder":
                            cs.FontWeight = pw < 350 ? 400 : pw < 550 ? 700 : 900;
                            return true;
                        case "lighter":
                            cs.FontWeight = pw < 100 ? pw : pw < 550 ? 100 : pw < 750 ? 400 : 700;
                            return true;
                    }
                    if (cv.Count == 1 && Num(t, cv[0], u) is double w && w >= 1 && w <= 1000)
                    {
                        cs.FontWeight = (int)Math.Round(w);
                        return true;
                    }
                    return false;
                }
            case P.FontStyle:
                switch (Kw())
                {
                    case "normal":
                        cs.FontStyle = FontStyle.Normal;
                        return true;
                    case "italic":
                        cs.FontStyle = FontStyle.Italic;
                        return true;
                }
                if (cv.Count >= 1 && t[cv[0].s].IsIdent("oblique"))
                {
                    cs.FontStyle = FontStyle.Oblique;
                    return true;
                }
                return false;
            case P.FontVariantCaps:
                cs.SmallCaps = Kw() is "small-caps" or "all-small-caps" or "petite-caps" or "all-petite-caps";
                cs.AllSmallCaps = Kw() is "all-small-caps" or "all-petite-caps";
                return true;
            case P.FontVariantNumeric:
                cs.TabularNums = false;
                foreach (var (a, b) in cv)
                if (t[a].IsIdent("tabular-nums"))
                    cs.TabularNums = true;
                return true;
            case P.FontKerning:
                cs.KerningNone = Kw() == "none";
                return true;
            case P.LineHeight:
                {
                    if (Kw() == "normal")
                    {
                        cs.LineHeight = -1;
                        cs.LineHeightNumber = -1;
                        return true;
                    }
                    if (cv.Count != 1)
                        return false;
                    var ln = Calc.Parse(t, cv[0].s, cv[0].e);
                    if (ln == null)
                        return false;
                    if (Calc.ToNumber(ln, u) is double num)
                    {
                        if (num < 0)
                            return false;
                        cs.LineHeightNumber = (float)num;
                        cs.LineHeight = -2;
                        return true;
                    }
                    var l = Calc.ToLen(ln, u, allowUnitlessZero: false);
                    if (!l.IsLength)
                        return false;
                    cs.LineHeightNumber = -1;
                    cs.LineHeight = Math.Max(0, l.Resolve(cs.FontSize));
                    return true;
                }
            case P.LetterSpacing:
                if (Kw() == "normal")
                {
                    cs.LetterSpacing = 0;
                    return true;
                }
                {
                    var l = Lengthish(t, cv, u);
                    if (l == null)
                        return false;
                    cs.LetterSpacing = l.Value.Resolve(cs.FontSize);
                    return true;
                }
            case P.WordSpacing:
                if (Kw() == "normal")
                {
                    cs.WordSpacing = 0;
                    return true;
                }
                {
                    var l = Lengthish(t, cv, u);
                    if (l == null)
                        return false;
                    cs.WordSpacing = l.Value.Resolve(cs.FontSize);
                    return true;
                }
            case P.TextAlign:
                switch (Kw())
                {
                    case "start":
                        cs.TextAlign = TextAlign.Start;
                        return true;
                    case "end":
                        cs.TextAlign = TextAlign.End;
                        return true;
                    case "left":
                    case "-webkit-left":
                        cs.TextAlign = TextAlign.Left;
                        return true;
                    case "right":
                    case "-webkit-right":
                        cs.TextAlign = TextAlign.Right;
                        return true;
                    case "center":
                    case "-webkit-center":
                        cs.TextAlign = TextAlign.Center;
                        return true;
                    case "justify":
                        cs.TextAlign = TextAlign.Justify;
                        return true;
                    case "match-parent":
                        cs.TextAlign = ctx.Parent?.TextAlign ?? TextAlign.Start;
                        return true;
                }
                return false;
            case P.TextIndent:
                {
                    var l = Lengthish(t, cv.Take(1).ToList(), u);
                    if (l == null)
                        return false;
                    cs.TextIndent = l.Value;
                    return true;
                }
            case P.TextTransform:
                switch (Kw())
                {
                    case "none":
                        cs.TextTransform = TextTransform.None;
                        return true;
                    case "uppercase":
                        cs.TextTransform = TextTransform.Uppercase;
                        return true;
                    case "lowercase":
                        cs.TextTransform = TextTransform.Lowercase;
                        return true;
                    case "capitalize":
                        cs.TextTransform = TextTransform.Capitalize;
                        return true;
                    case "full-width":
                        cs.TextTransform = TextTransform.FullWidth;
                        return true;
                }
                return false;
            case P.WhiteSpace:
                switch (string.Join(' ', cv.Select(c => Tokenizer.Serialize(t, c.s, c.e).ToLowerInvariant())))
                {
                    case "normal":
                        cs.WhiteSpace = WhiteSpace.Normal;
                        return true;
                    case "nowrap":
                    case "collapse nowrap":
                    case "nowrap collapse":
                        cs.WhiteSpace = WhiteSpace.NoWrap;
                        return true;
                    case "pre":
                    case "preserve nowrap":
                        cs.WhiteSpace = WhiteSpace.Pre;
                        return true;
                    case "pre-wrap":
                    case "preserve wrap":
                    case "preserve":
                        cs.WhiteSpace = WhiteSpace.PreWrap;
                        return true;
                    case "pre-line":
                    case "preserve-breaks":
                        cs.WhiteSpace = WhiteSpace.PreLine;
                        return true;
                    case "break-spaces":
                        cs.WhiteSpace = WhiteSpace.BreakSpaces;
                        return true;
                }
                return false;
            case P.WordBreak:
                switch (Kw())
                {
                    case "normal":
                        cs.WordBreak = WordBreak.Normal;
                        return true;
                    case "break-all":
                        cs.WordBreak = WordBreak.BreakAll;
                        return true;
                    case "keep-all":
                        cs.WordBreak = WordBreak.KeepAll;
                        return true;
                    case "break-word":
                        cs.WordBreak = WordBreak.BreakWord;
                        return true;
                    case "auto-phrase":
                        cs.WordBreak = WordBreak.Normal;
                        return true;
                }
                return false;
            case P.TextWrap:
                cs.BalancesLines = Kw() == "balance";
                return true;
            case P.OverflowWrap:
                switch (Kw())
                {
                    case "normal":
                        cs.OverflowWrap = OverflowWrap.Normal;
                        return true;
                    case "break-word":
                        cs.OverflowWrap = OverflowWrap.BreakWord;
                        return true;
                    case "anywhere":
                        cs.OverflowWrap = OverflowWrap.Anywhere;
                        return true;
                }
                return false;
            case P.TextDecorationLine:
                {
                    var d = TextDeco.None;
                    foreach (var (a, b) in cv)
                        switch (t[a].Text.ToLowerInvariant())
                        {
                            case "underline":
                                d |= TextDeco.Underline;
                                break;
                            case "overline":
                                d |= TextDeco.Overline;
                                break;
                            case "line-through":
                                d |= TextDeco.LineThrough;
                                break;
                            case "none":
                            case "blink":
                                break;
                            default:
                                return false;
                        }
                    cs.TextDecorationLine = d;
                    return true;
                }
            case P.TextDecorationColor:
                return Col(t, ref cs.TextDecorationColor);
            case P.TextDecorationStyle:
                if (Kw() == "wavy")
                {
                    cs.TextDecorationWavy = true;
                    cs.TextDecorationStyle = BorderStyle.Solid;
                    return true;
                }   // [dom-text]
                cs.TextDecorationWavy = false;
                return BStyle(Kw(), ref cs.TextDecorationStyle);
            case P.TextUnderlineOffset:   // [dom-text]
                if (Kw() is "auto")
                {
                    cs.TextUnderlineOffset = float.NaN;
                    return true;
                }
                {
                    var l = Lengthish(t, cv, u);
                    if (l == null)
                        return false;
                    cs.TextUnderlineOffset = l.Value.Resolve(cs.FontSize);
                    return true;
                }
            case P.WebkitTextFillColor:
                return Col(t, ref cs.TextFillColor);   // [dom-text]
            case P.TextDecorationThickness:
                if (Kw() is "auto" or "from-font")
                {
                    cs.TextDecorationThickness = -1;
                    return true;
                }
                {
                    var l = Lengthish(t, cv, u);
                    if (l == null)
                        return false;
                    cs.TextDecorationThickness = l.Value.Resolve(cs.FontSize);
                    return true;
                }
            case P.TextOverflow:
                cs.TextOverflow = Kw() == "ellipsis" || (cv.Count > 0 && t[cv[^1].s].IsIdent("ellipsis")) ? TextOverflow.Ellipsis : TextOverflow.Clip;
                return true;
            case P.LineClamp:
                if (Kw() == "none")
                {
                    cs.LineClamp = 0;
                    return true;
                }
                if (cv.Count >= 1 && Num(t, cv[0], u) is double lc && lc >= 1)
                {
                    cs.LineClamp = (int)lc;
                    return true;
                }
                return false;
            case P.WebkitTextStrokeWidth:
                return BorderWidth(t, cv, u, ctx, ref cs.TextStrokeWidth, snap: false);
            case P.WebkitTextStrokeColor:
                return Col(t, ref cs.TextStrokeColor);
            case P.TabSize:
                if (cv.Count == 1 && Num(t, cv[0], u) is double ts)
                {
                    cs.TabSize = (float)ts;
                    return true;
                }
                return false;
        }
        return ApplyLayoutTokens(cs, id, t, cv, ctx);   // [dom-layout] StyleCompute.Layout.cs
    }

    private static bool IsKindOf(TfKind k, P id) => id switch
    {
        P.Translate => k is TfKind.Translate or TfKind.Translate3d,
        P.Rotate => k is TfKind.Rotate or TfKind.Rotate3d,
        _ => k is TfKind.Scale or TfKind.Scale3d,
    };
    private static int Rank(TfKind k) => k is TfKind.Translate or TfKind.Translate3d ? 0 : k is TfKind.Rotate or TfKind.Rotate3d ? 1 : 2;

    // ── helpers ──

    private static double? Num(List<Token> t, (int s, int e) r, in UnitCtx u, bool allowPercent = false)
    {
        var n = Calc.Parse(t, r.s, r.e);
        return n == null ? null : Calc.ToNumber(n, u, allowPercent);
    }

    private static float? Ms(List<Token> t, int a, int b, in UnitCtx u, bool allowNegative = false)
    {
        var n = Calc.Parse(t, a, b);
        if (n == null)
            return null;
        var ms = Calc.ToMs(n, u);
        if (ms == null || (!allowNegative && ms < 0))
            return null;
        return (float)ms.Value;
    }

    private static Len? Lengthish(List<Token> t, List<(int s, int e)> cv, in UnitCtx u)
    {
        if (cv.Count != 1)
            return null;
        var n = Calc.Parse(t, cv[0].s, cv[0].e);
        if (n == null)
            return null;
        var l = Calc.ToLen(n, u);
        return l.IsLength ? l : null;
    }

    private static bool LenAuto(List<Token> t, List<(int s, int e)> cv, in UnitCtx u, ref Len dst)
    {
        if (cv.Count != 1)
            return false;
        if (t[cv[0].s].IsIdent("auto"))
        {
            dst = Len.Auto;
            return true;
        }
        var n = Calc.Parse(t, cv[0].s, cv[0].e);
        if (n == null)
            return false;
        var l = Calc.ToLen(n, u);
        if (!l.IsLength)
            return false;
        dst = l;
        return true;
    }

    private static bool LenNonNeg(List<Token> t, List<(int s, int e)> cv, in UnitCtx u, ref Len dst)
    {
        if (cv.Count != 1)
            return false;
        var n = Calc.Parse(t, cv[0].s, cv[0].e);
        if (n == null)
            return false;
        var l = Calc.ToLen(n, u);
        if (!l.IsLength || (l.Unit == LU.Px && l.Px < 0) || (l.Unit == LU.Pct && l.Pct < 0))
            return false;
        dst = l;
        return true;
    }

    private static bool SizeLen(List<Token> t, List<(int s, int e)> cv, in UnitCtx u, ref Len dst, bool allowAuto = false, bool allowNone = false)
    {
        if (cv.Count != 1)
            return false;
        var tk = t[cv[0].s];
        if (tk.Type == Tk.Ident)
        {
            switch (tk.Text.ToLowerInvariant())
            {
                case "auto":
                    if (!allowAuto)
                        return false;
                    dst = Len.Auto;
                    return true;
                case "none":
                    if (!allowNone)
                        return false;
                    dst = Len.None;
                    return true;
                case "min-content":
                case "-webkit-min-content":
                    dst = new Len(LU.MinContent);
                    return true;
                case "max-content":
                case "-webkit-max-content":
                    dst = new Len(LU.MaxContent);
                    return true;
                case "fit-content":
                case "-webkit-fit-content":
                    dst = new Len(LU.FitContent);
                    return true;
                case "stretch":
                case "-webkit-fill-available":
                    dst = new Len(LU.Stretch);
                    return true;
            }
            return false;
        }
        if (tk.Type == Tk.Function && tk.Text == "fit-content")
        {
            dst = new Len(LU.FitContent);
            return true;
        }
        var n = Calc.Parse(t, cv[0].s, cv[0].e);
        if (n == null)
            return false;
        var l = Calc.ToLen(n, u);
        if (!l.IsLength || (l.Unit == LU.Px && l.Px < 0) || (l.Unit == LU.Pct && l.Pct < 0))
            return false;
        dst = l;
        return true;
    }

    private static bool BorderWidth(List<Token> t, List<(int s, int e)> cv, in UnitCtx u, ComputeCtx ctx, ref float dst, bool snap = true)
    {
        if (cv.Count != 1)
            return false;
        float w;
        switch (t[cv[0].s].Type == Tk.Ident ? t[cv[0].s].Text.ToLowerInvariant() : "")
        {
            case "thin":
                w = 1;
                break;
            case "medium":
                w = 3;
                break;
            case "thick":
                w = 5;
                break;
            default:
                {
                    var n = Calc.Parse(t, cv[0].s, cv[0].e);
                    if (n == null)
                        return false;
                    var l = Calc.ToLen(n, u);
                    if (l.Unit != LU.Px || l.Px < 0)
                        return false;
                    w = l.Px;
                    break;
                }
        }
        if (snap)
            w = SnapBorder(w, ctx.Dpr);
        dst = w;
        return true;
    }

    /// <summary>Chrome's border-width snapping: whole device pixels (floor), at least one device pixel when non-zero.</summary>
    internal static float SnapBorder(float w, float dpr)
    {
        if (w <= 0)
            return 0;
        float d = w * dpr;
        if (d < 1)
            return 1 / dpr;
        return MathF.Floor(d) / dpr;
    }

    private static bool BStyle(string kw, ref BorderStyle dst)
    {
        switch (kw)
        {
            case "none":
                dst = BorderStyle.None;
                return true;
            case "hidden":
                dst = BorderStyle.Hidden;
                return true;
            case "dotted":
                dst = BorderStyle.Dotted;
                return true;
            case "dashed":
                dst = BorderStyle.Dashed;
                return true;
            case "solid":
                dst = BorderStyle.Solid;
                return true;
            case "double":
                dst = BorderStyle.Double;
                return true;
            case "groove":
                dst = BorderStyle.Groove;
                return true;
            case "ridge":
                dst = BorderStyle.Ridge;
                return true;
            case "inset":
                dst = BorderStyle.Inset;
                return true;
            case "outset":
                dst = BorderStyle.Outset;
                return true;
        }
        return false;
    }

    private static bool Col(List<Token> t, ref CColor dst)
    {
        var c = ColorParser.Parse(t, 0, t.Count);
        if (c == null)
            return false;
        dst = c.Value;
        return true;
    }

    private static bool Radius(List<Token> t, List<(int s, int e)> cv, in UnitCtx u, ref Len x, ref Len y)
    {
        if (cv.Count is < 1 or > 2)
            return false;
        var a = Calc.Parse(t, cv[0].s, cv[0].e);
        if (a == null)
            return false;
        var lx = Calc.ToLen(a, u);
        var ly = lx;
        if (cv.Count == 2)
        {
            var b = Calc.Parse(t, cv[1].s, cv[1].e);
            if (b == null)
                return false;
            ly = Calc.ToLen(b, u);
        }
        if (!lx.IsLength || !ly.IsLength)
            return false;
        x = lx;
        y = ly;
        return true;
    }

    private static bool Ovf(string kw, ref Overflow dst)
    {
        switch (kw)
        {
            case "visible":
                dst = Overflow.Visible;
                return true;
            case "hidden":
                dst = Overflow.Hidden;
                return true;
            case "clip":
                dst = Overflow.Clip;
                return true;
            case "scroll":
                dst = Overflow.Scroll;
                return true;
            case "auto":
            case "overlay":
                dst = Overflow.Auto;
                return true;
        }
        return false;
    }

    private static bool AlignValue(List<Token> t, List<(int s, int e)> cv, ref Align dst)
    {
        // [safe | unsafe] <position>, first/last baseline, legacy + left/right/center
        Align? r = null;
        foreach (var (a, b) in cv)
        {
            switch (t[a].Text.ToLowerInvariant())
            {
                case "safe":
                case "unsafe":
                case "legacy":
                case "first":
                    continue;
                case "last":
                    r = Align.LastBaseline;
                    continue;
                case "auto":
                    r = Align.Auto;
                    break;
                case "normal":
                    r = Align.Normal;
                    break;
                case "stretch":
                    r = Align.Stretch;
                    break;
                case "flex-start":
                    r = Align.FlexStart;
                    break;
                case "flex-end":
                    r = Align.FlexEnd;
                    break;
                case "start":
                    r = Align.Start;
                    break;
                case "end":
                    r = Align.End;
                    break;
                case "center":
                    r = Align.Center;
                    break;
                case "space-between":
                    r = Align.SpaceBetween;
                    break;
                case "space-around":
                    r = Align.SpaceAround;
                    break;
                case "space-evenly":
                    r = Align.SpaceEvenly;
                    break;
                case "baseline":
                    if (r != Align.LastBaseline)
                        r = Align.Baseline;
                    break;
                case "self-start":
                    r = Align.SelfStart;
                    break;
                case "self-end":
                    r = Align.SelfEnd;
                    break;
                case "left":
                    r = Align.Left;
                    break;
                case "right":
                    r = Align.Right;
                    break;
                default:
                    return false;
            }
        }
        if (r == null)
        {
            if (cv.Count == 1 && t[cv[0].s].IsIdent("legacy"))
            {
                dst = Align.Legacy;
                return true;
            }
            return false;
        }
        dst = r.Value;
        return true;
    }

    private static bool Display(ComputedStyle cs, List<(int s, int e)> cv, List<Token> t)
    {
        var words = cv.Select(c => Tokenizer.Serialize(t, c.s, c.e).ToLowerInvariant()).ToList();
        string w = string.Join(' ', words);
        Display? d = w switch
        {
            "none" => Css.Display.None,
            "inline" => Css.Display.Inline,
            "block" => Css.Display.Block,
            "inline-block" => Css.Display.InlineBlock,
            "flex" => Css.Display.Flex,
            "inline-flex" => Css.Display.InlineFlex,
            "grid" => Css.Display.Grid,
            "inline-grid" => Css.Display.InlineGrid,
            "flow-root" => Css.Display.FlowRoot,
            "contents" => Css.Display.Contents,
            "list-item" => Css.Display.ListItem,
            "block flex" or "flex block" => Css.Display.Flex,
            "inline flex" or "flex inline" => Css.Display.InlineFlex,
            "block grid" => Css.Display.Grid,
            "inline grid" => Css.Display.InlineGrid,
            "inline flow-root" => Css.Display.InlineBlock,
            "block flow" => Css.Display.Block,
            "inline flow" => Css.Display.Inline,
            "block flow-root" => Css.Display.FlowRoot,
            "-webkit-box" => Css.Display.Flex,
            "-webkit-inline-box" => Css.Display.InlineFlex,
            "table" => Css.Display.Table,
            "inline-table" => Css.Display.InlineTable,
            "table-row" => Css.Display.TableRow,
            "table-cell" => Css.Display.TableCell,
            "table-row-group" => Css.Display.TableRowGroup,
            "table-header-group" => Css.Display.TableHeaderGroup,
            "table-footer-group" => Css.Display.TableFooterGroup,
            "table-column" => Css.Display.TableColumn,
            "table-column-group" => Css.Display.TableColumnGroup,
            "table-caption" => Css.Display.TableCaption,
            "ruby" => Css.Display.Inline,
            "ruby-text" => Css.Display.Inline,
            _ => null,
        };
        if (d == null)
            return false;
        cs.Display = d.Value;
        cs.WebkitBox = w is "-webkit-box" or "-webkit-inline-box";   // [dom-layout] line-clamp containers
        return true;
    }

    private static bool FontSize(ComputedStyle cs, List<Token> t, List<(int s, int e)> cv, ComputeCtx ctx)
    {
        float pf = ctx.Parent?.FontSize ?? 16;
        if (cv.Count != 1)
            return false;
        var tk = t[cv[0].s];
        if (tk.Type == Tk.Ident)
        {
            float? k = tk.Text.ToLowerInvariant() switch
            {
                "xx-small" => 9,
                "x-small" => 10,
                "small" => 13,
                "medium" => 16,
                "large" => 18,
                "x-large" => 24,
                "xx-large" => 32,
                "xxx-large" => 48,
                "larger" => pf * 1.2f,
                "smaller" => pf / 1.2f,
                _ => null,
            };
            if (k == null)
                return false;
            cs.FontSize = k.Value;
            return true;
        }
        var n = Calc.Parse(t, cv[0].s, cv[0].e);
        if (n == null)
            return false;
        // em / % relative to the parent's font size
        var u = new UnitCtx(pf, ctx.RootFontSize, ctx.VpW, ctx.VpH);
        var l = Calc.ToLen(n, u);
        if (!l.IsLength)
            return false;
        float v = l.Resolve(pf);
        if (v < 0)
            return false;
        cs.FontSize = v;
        return true;
    }

    private static bool ContentVal(ComputedStyle cs, List<Token> t, List<(int s, int e)> cv, ComputeCtx ctx)
    {
        if (cv.Count == 1 && t[cv[0].s].Type == Tk.Ident)
        {
            var w = t[cv[0].s].Text.ToLowerInvariant();
            if (w == "normal")
            {
                cs.Content = null;
                return true;
            }
            if (w == "none")
            {
                cs.Content = new ContentValue { None = true };
                return true;
            }
        }
        var c = new ContentValue();
        foreach (var (a, b) in cv)
        {
            var tk = t[a];
            if (tk.IsDelim('/'))
                break;   // alt text follows
            if (tk.Type == Tk.String)
            {
                c.Parts.Add(tk.Text);
                continue;
            }
            if (tk.Type == Tk.Function && tk.Text == "attr")
            {
                var name = Tokenizer.Serialize(t, a + 1, b - 1).Trim();
                ctx.UsedElement = true;
                c.Parts.Add(ctx.Element?.getAttribute(name) ?? "");
                continue;
            }
            if (tk.Type == Tk.Ident)
            {
                switch (tk.Text.ToLowerInvariant())
                {
                    case "open-quote":
                        c.Parts.Add("“");
                        continue;
                    case "close-quote":
                        c.Parts.Add("”");
                        continue;
                    case "no-open-quote":
                    case "no-close-quote":
                        continue;
                }
            }
            if (Shorthand.IsImage(t, a, b) && ImageParser.Parse(t, a, b) is { } img)
            {
                c.Parts.Add(img);
                continue;
            }
            if (tk.Type == Tk.Function && tk.Text is "counter" or "counters")
            {
                // [dom-layout] counter(name[, style]) / counters(name, "sep"[, style]) → Layout/Counters.cs
                var args = new List<string>();
                string? sep = null;
                var cur = new System.Text.StringBuilder();
                for (int q = a + 1; q < b - 1; q++)
                {
                    var at = t[q];
                    if (at.Type == Tk.Comma)
                    {
                        args.Add(cur.ToString().Trim());
                        cur.Clear();
                        continue;
                    }
                    if (at.Type == Tk.String)
                    {
                        sep ??= at.Text;
                        cur.Append('\0');
                        continue;
                    }
                    cur.Append(Tokenizer.Serialize(t, q, q + 1));
                }
                args.Add(cur.ToString().Trim());
                if (args.Count == 0 || args[0].Length == 0)
                    return false;
                bool plural = tk.Text == "counters";
                string style = (plural ? (args.Count > 2 ? args[2] : "decimal") : (args.Count > 1 ? args[1] : "decimal")).ToLowerInvariant();
                c.Parts.Add(new Layout.CounterRef(args[0], plural ? sep ?? "" : null, style));
                continue;
            }
            return false;
        }
        cs.Content = c;
        return true;
    }

    private static bool ListOf<T>(List<Token> t, int n, Func<int, int, T> parse, out List<T> list)
    {
        list = new List<T>();
        foreach (var (a, b) in TokenStream.SplitCommas(t, 0, n))
        {
            int s = a, e = b;
            while (s < e && t[s].Type == Tk.Whitespace)
                s++;
            while (e > s && t[e - 1].Type == Tk.Whitespace)
                e--;
            if (s >= e)
                return false;
            var v = parse(s, e);
            if (v == null)
                return false;
            list.Add(v);
        }
        return list.Count > 0;
    }

    private static bool SetTransitions(ComputedStyle cs, List<string>? props, List<float?>? durs, List<Timing?>? tfs, List<float?>? dels)
    {
        int count = props?.Count ?? cs.Transitions.Length;
        if (count == 0)
            count = Math.Max(durs?.Count ?? 0, Math.Max(tfs?.Count ?? 0, dels?.Count ?? 0));
        var arr = new TransitionDef[count];
        for (int i = 0; i < count; i++)
        {
            var old = i < cs.Transitions.Length ? cs.Transitions[i] : null;
            arr[i] = new TransitionDef
            {
                Property = props != null ? props[i] : old?.Property ?? "all",
                DurationMs = durs != null ? durs[i % durs.Count] ?? 0 : old?.DurationMs ?? 0,
                Timing = tfs != null ? tfs[i % tfs.Count] ?? Timing.Ease : old?.Timing ?? Timing.Ease,
                DelayMs = dels != null ? dels[i % dels.Count] ?? 0 : old?.DelayMs ?? 0,
            };
        }
        cs.Transitions = arr;
        return true;
    }

    private static bool SetAnim(ComputedStyle cs, int count, Action<AnimationDef, int> set)
    {
        int n = Math.Max(count, cs.Animations.Length);
        if (cs.Animations.Length == 0)
            n = count;
        var arr = new AnimationDef[n];
        for (int i = 0; i < n; i++)
        {
            var old = i < cs.Animations.Length ? cs.Animations[i] : null;
            var d = old != null ? new AnimationDef { Name = old.Name, DurationMs = old.DurationMs, DelayMs = old.DelayMs, Timing = old.Timing, Iterations = old.Iterations, Direction = old.Direction, FillMode = old.FillMode, Paused = old.Paused } : new AnimationDef();
            set(d, i % count);
            arr[i] = d;
        }
        cs.Animations = arr;
        return true;
    }

    /// <summary>[mask] Run a background-layer operation on the mask layers (cs.Mask swapped into cs.Background).</summary>
    [ThreadStatic] private static bool _maskLayers;
    private static bool OnMask(ComputedStyle cs, Func<bool> f)
    {
        var saved = cs.Background;
        bool prev = _maskLayers;
        cs.Background = cs.Mask;
        _maskLayers = true;
        try
        {
            return f();
        }
        finally { cs.Mask = cs.Background; cs.Background = saved; _maskLayers = prev; }
    }
    private static P BgOf(P maskId) => maskId switch
    {
        P.MaskImage => P.BackgroundImage,
        P.MaskPositionX => P.BackgroundPositionX,
        P.MaskPositionY => P.BackgroundPositionY,
        P.MaskSize => P.BackgroundSize,
        P.MaskRepeat => P.BackgroundRepeat,
        P.MaskOrigin => P.BackgroundOrigin,
        _ => P.BackgroundClip,
    };
    private static BgLayer NewLayer() => _maskLayers ? new BgLayer { Origin = BgBox.BorderBox } : new BgLayer();

    private static void EnsureLayers(ComputedStyle cs, int count)
    {
        if (cs.Background.Length >= count && cs.Background.All(l => l != null))
        {
            // copy-on-write: layers may be shared with Initial / another element
            var copy = new BgLayer[cs.Background.Length];
            for (int i = 0; i < copy.Length; i++)
                copy[i] = CloneLayer(cs.Background[i]);
            cs.Background = copy;
            return;
        }
        var arr = new BgLayer[count];
        for (int i = 0; i < count; i++)
            arr[i] = i < cs.Background.Length ? CloneLayer(cs.Background[i]) : NewLayer();
        cs.Background = arr;
    }

    private static BgLayer CloneLayer(BgLayer l) => new()
    {
        Image = l.Image,
        PosX = l.PosX,
        PosY = l.PosY,
        SizeX = l.SizeX,
        SizeY = l.SizeY,
        SizeKeyword = l.SizeKeyword,
        RepeatX = l.RepeatX,
        RepeatY = l.RepeatY,
        Clip = l.Clip,
        Origin = l.Origin,
    };

    private static BgLayer[] Trim(BgLayer[] a, int n) => a.Length == n ? a : a.Take(n).ToArray();

    /// <summary>Apply a per-layer list (background-size: a, b …) — the background-image count decides the layer count;
    /// lists that are shorter repeat (applied at paint time by index modulo), so we store per layer up to the list length.</summary>
    private static bool BgList(ComputedStyle cs, List<Token> t, int n, Func<BgLayer, int, int, bool> apply)
    {
        var parts = TokenStream.SplitCommas(t, 0, n);
        int count = Math.Max(parts.Count, Math.Max(1, cs.Background.Length));
        EnsureLayers(cs, count);
        // the value list repeats to cover every layer
        for (int i = 0; i < cs.Background.Length; i++)
        {
            var (a, b) = parts[i % parts.Count];
            if (!apply(cs.Background[i], a, b))
                return false;
        }
        return true;
    }

    private static BgRepeat? Rep(string w) => w.ToLowerInvariant() switch
    {
        "repeat" => BgRepeat.Repeat,
        "no-repeat" => BgRepeat.NoRepeat,
        "space" => BgRepeat.Space,
        "round" => BgRepeat.Round,
        _ => null,
    };

    private static BgBox? Box(string w) => w.ToLowerInvariant() switch
    {
        "border-box" => BgBox.BorderBox,
        "padding-box" => BgBox.PaddingBox,
        "content-box" => BgBox.ContentBox,
        "text" => BgBox.Text,
        // [mask] geometry boxes of HTML elements: fill-box = content box, stroke / view / margin box = border box; no-clip ≈ border box
        "fill-box" when _maskLayers => BgBox.ContentBox,
        "stroke-box" or "view-box" or "margin-box" or "no-clip" when _maskLayers => BgBox.BorderBox,
        _ => null,
    };

    /// <summary>background-position-x / -y component ("left", "center", "10px", "right 4px").</summary>
    private static Len? PosLen(List<Token> t, int a, int b, in UnitCtx u, bool horizontal)
    {
        var node = ImageParser.PosNode(Tokenizer.Serialize(t, a, b));
        if (node == null)
            return null;
        var l = Calc.ToLen(node, u);
        return l.IsLength ? l : null;
    }

    // ── CSS-wide keywords: copy a property's computed value ──

    internal static void Copy(P id, ComputedStyle from, ComputedStyle to, ComputeCtx ctx)
    {
        switch (id)
        {
            case P.Display:
                to.Display = from.Display;
                to.WebkitBox = from.WebkitBox;
                break;
            case P.Position:
                to.Position = from.Position;
                break;
            case P.Top:
                to.Top = from.Top;
                break;
            case P.Right:
                to.Right = from.Right;
                break;
            case P.Bottom:
                to.Bottom = from.Bottom;
                break;
            case P.Left:
                to.Left = from.Left;
                break;
            case P.Width:
                to.Width = from.Width;
                break;
            case P.Height:
                to.Height = from.Height;
                break;
            case P.MinWidth:
                to.MinWidth = from.MinWidth;
                break;
            case P.MinHeight:
                to.MinHeight = from.MinHeight;
                break;
            case P.MaxWidth:
                to.MaxWidth = from.MaxWidth;
                break;
            case P.MaxHeight:
                to.MaxHeight = from.MaxHeight;
                break;
            case P.MarginTop:
                to.MarginTop = from.MarginTop;
                break;
            case P.MarginRight:
                to.MarginRight = from.MarginRight;
                break;
            case P.MarginBottom:
                to.MarginBottom = from.MarginBottom;
                break;
            case P.MarginLeft:
                to.MarginLeft = from.MarginLeft;
                break;
            case P.PaddingTop:
                to.PaddingTop = from.PaddingTop;
                break;
            case P.PaddingRight:
                to.PaddingRight = from.PaddingRight;
                break;
            case P.PaddingBottom:
                to.PaddingBottom = from.PaddingBottom;
                break;
            case P.PaddingLeft:
                to.PaddingLeft = from.PaddingLeft;
                break;
            case P.BorderTopWidth:
                to.BorderTopWidth = from == Initial ? 3 : from.BorderTopWidth;
                break;
            case P.BorderRightWidth:
                to.BorderRightWidth = from == Initial ? 3 : from.BorderRightWidth;
                break;
            case P.BorderBottomWidth:
                to.BorderBottomWidth = from == Initial ? 3 : from.BorderBottomWidth;
                break;
            case P.BorderLeftWidth:
                to.BorderLeftWidth = from == Initial ? 3 : from.BorderLeftWidth;
                break;
            case P.BorderTopStyle:
                to.BorderTopStyle = from.BorderTopStyle;
                break;
            case P.BorderRightStyle:
                to.BorderRightStyle = from.BorderRightStyle;
                break;
            case P.BorderBottomStyle:
                to.BorderBottomStyle = from.BorderBottomStyle;
                break;
            case P.BorderLeftStyle:
                to.BorderLeftStyle = from.BorderLeftStyle;
                break;
            case P.BorderTopColor:
                to.BorderTopColor = from.BorderTopColor;
                break;
            case P.BorderRightColor:
                to.BorderRightColor = from.BorderRightColor;
                break;
            case P.BorderBottomColor:
                to.BorderBottomColor = from.BorderBottomColor;
                break;
            case P.BorderLeftColor:
                to.BorderLeftColor = from.BorderLeftColor;
                break;
            case P.BorderTopLeftRadius:
                to.RadiusTLx = from.RadiusTLx;
                to.RadiusTLy = from.RadiusTLy;
                break;
            case P.BorderTopRightRadius:
                to.RadiusTRx = from.RadiusTRx;
                to.RadiusTRy = from.RadiusTRy;
                break;
            case P.BorderBottomRightRadius:
                to.RadiusBRx = from.RadiusBRx;
                to.RadiusBRy = from.RadiusBRy;
                break;
            case P.BorderBottomLeftRadius:
                to.RadiusBLx = from.RadiusBLx;
                to.RadiusBLy = from.RadiusBLy;
                break;
            case P.BoxSizing:
                to.BoxSizing = from.BoxSizing;
                break;
            case P.Float:
                to.Float = from.Float;
                break;
            case P.OverflowX:
                to.OverflowX = from.OverflowX;
                break;
            case P.OverflowY:
                to.OverflowY = from.OverflowY;
                break;
            case P.ZIndex:
                to.ZIndex = from.ZIndex;
                break;
            case P.Visibility:
                to.Visibility = from.Visibility;
                break;
            case P.Opacity:
                to.Opacity = from.Opacity;
                break;
            case P.FlexDirection:
                to.FlexDirection = from.FlexDirection;
                break;
            case P.FlexWrap:
                to.FlexWrap = from.FlexWrap;
                break;
            case P.JustifyContent:
                to.JustifyContent = from.JustifyContent;
                break;
            case P.AlignItems:
                to.AlignItems = from.AlignItems;
                break;
            case P.AlignSelf:
                to.AlignSelf = from.AlignSelf;
                break;
            case P.AlignContent:
                to.AlignContent = from.AlignContent;
                break;
            case P.JustifyItems:
                to.JustifyItems = from.JustifyItems;
                break;
            case P.JustifySelf:
                to.JustifySelf = from.JustifySelf;
                break;
            case P.FlexGrow:
                to.FlexGrow = from.FlexGrow;
                break;
            case P.FlexShrink:
                to.FlexShrink = from.FlexShrink;
                break;
            case P.FlexBasis:
                to.FlexBasis = from.FlexBasis;
                break;
            case P.Order:
                to.Order = from.Order;
                break;
            case P.RowGap:
                to.RowGap = from.RowGap;
                break;
            case P.ColumnGap:
                to.ColumnGap = from.ColumnGap;
                break;
            case P.GridTemplateColumns:
                to.GridTemplateColumns = from.GridTemplateColumns;
                break;
            case P.GridTemplateRows:
                to.GridTemplateRows = from.GridTemplateRows;
                break;
            case P.GridAutoColumns:
                to.GridAutoColumns = from.GridAutoColumns;
                break;
            case P.GridAutoRows:
                to.GridAutoRows = from.GridAutoRows;
                break;
            case P.GridAutoFlow:
                to.GridAutoFlow = from.GridAutoFlow;
                break;
            case P.GridColumnStart:
                to.GridColumnStart = from.GridColumnStart;
                break;
            case P.GridColumnEnd:
                to.GridColumnEnd = from.GridColumnEnd;
                break;
            case P.GridRowStart:
                to.GridRowStart = from.GridRowStart;
                break;
            case P.GridRowEnd:
                to.GridRowEnd = from.GridRowEnd;
                break;
            case P.VerticalAlign:
                to.VerticalAlign = from.VerticalAlign;
                to.VerticalAlignLen = from.VerticalAlignLen;
                break;
            case P.AspectRatio:
                to.AspectRatio = from.AspectRatio;
                to.AspectRatioAuto = from.AspectRatioAuto;
                break;
            case P.Isolation:
                to.Isolation = from.Isolation;
                break;
            case P.MixBlendMode:
                to.MixBlendMode = from.MixBlendMode;
                break;
            case P.WillChange:
                to.WillChangeTransform = from.WillChangeTransform;
                break;
            case P.Direction:
                to.Rtl = from.Rtl;
                break;
            case P.ListStyleType:
                to.ListStyleType = from.ListStyleType;
                break;
            case P.Color:
                to.Color = from == Initial ? CColor.Black : from.Color;
                break;
            case P.BackgroundColor:
                to.BackgroundColor = from.BackgroundColor;
                break;
            case P.BackgroundImage:
            case P.BackgroundPositionX:
            case P.BackgroundPositionY:
            case P.BackgroundSize:
            case P.BackgroundRepeat:
            case P.BackgroundClip:
            case P.BackgroundOrigin:
                CopyBg(id, from, to);
                break;
            case P.MaskImage:
            case P.MaskPositionX:
            case P.MaskPositionY:
            case P.MaskSize:
            case P.MaskRepeat:
            case P.MaskClip:
            case P.MaskOrigin:
                {
                    // the same copy on the mask layers (from's mask layers seen as its background through a shallow view)
                    var view = from == Initial ? Initial : new ComputedStyle { Background = from.Mask };
                    OnMask(to, () => { CopyBg(BgOf(id), view, to); return true; });
                    break;
                }
            case P.MaskMode:
            case P.MaskComposite:
                break;
            case P.BoxShadow:
                to.BoxShadow = from.BoxShadow;
                break;
            case P.TextShadow:
                to.TextShadow = from.TextShadow;
                break;
            case P.Transform:
                to.Transform = from.Transform;
                break;
            case P.TransformOrigin:
                to.TransformOriginX = from.TransformOriginX;
                to.TransformOriginY = from.TransformOriginY;
                break;
            case P.Translate:
            case P.Rotate:
            case P.Scale:
                to.IndividualTransforms = to.IndividualTransforms.Where(f => !IsKindOf(f.Kind, id)).Concat(from.IndividualTransforms.Where(f => IsKindOf(f.Kind, id))).ToArray();
                break;
            case P.Filter:
                to.Filter = from.Filter;
                break;
            case P.BackdropFilter:
                to.BackdropFilter = from.BackdropFilter;
                break;
            case P.ClipPath:
                to.ClipPath = from.ClipPath;
                break;
            case P.OutlineWidth:
                to.OutlineWidth = from == Initial ? 3 : from.OutlineWidth;
                break;
            case P.OutlineStyle:
                to.OutlineStyle = from.OutlineStyle;
                break;
            case P.OutlineColor:
                to.OutlineColor = from.OutlineColor;
                break;
            case P.OutlineOffset:
                to.OutlineOffset = from.OutlineOffset;
                break;
            case P.Cursor:
                to.Cursor = from.Cursor;
                break;
            case P.PointerEvents:
                to.PointerEvents = from.PointerEvents;
                break;
            case P.UserSelect:
                to.UserSelect = from.UserSelect;
                break;
            case P.ImageRendering:
                to.ImageRendering = from.ImageRendering;
                break;
            case P.ObjectFit:
                to.ObjectFit = from.ObjectFit;
                break;
            case P.ObjectPosition:
                to.ObjectPositionX = from.ObjectPositionX;
                to.ObjectPositionY = from.ObjectPositionY;
                break;
            case P.Content:
                to.Content = from.Content;
                break;
            case P.TransitionProperty:
            case P.TransitionDuration:
            case P.TransitionTimingFunction:
            case P.TransitionDelay:
                to.Transitions = from.Transitions;
                break;
            case P.AnimationName:
            case P.AnimationDuration:
            case P.AnimationTimingFunction:
            case P.AnimationDelay:
            case P.AnimationIterationCount:
            case P.AnimationDirection:
            case P.AnimationFillMode:
            case P.AnimationPlayState:
                to.Animations = from.Animations;
                break;
            case P.Appearance:
                to.Appearance = from.Appearance;
                break;
            case P.ScrollbarWidth:
                to.ScrollbarWidth = from.ScrollbarWidth;
                break;
            case P.ScrollbarColor:
                to.ScrollbarThumb = from.ScrollbarThumb;
                to.ScrollbarTrack = from.ScrollbarTrack;
                break;
            case P.CaretColor:
                to.CaretColor = from.CaretColor;
                break;
            case P.AccentColor:
                to.AccentColor = from.AccentColor;
                break;
            case P.FontFamily:
                to.FontFamily = from.FontFamily;
                break;
            case P.FontSize:
                to.FontSize = from.FontSize;
                break;
            case P.FontWeight:
                to.FontWeight = from.FontWeight;
                break;
            case P.FontStyle:
                to.FontStyle = from.FontStyle;
                break;
            case P.FontVariantCaps:
                to.SmallCaps = from.SmallCaps;
                to.AllSmallCaps = from.AllSmallCaps;
                break;
            case P.FontVariantNumeric:
                to.TabularNums = from.TabularNums;
                break;
            case P.FontKerning:
                to.KerningNone = from.KerningNone;
                break;
            case P.FontSmoothing:
                to.FontSmoothingAA = from.FontSmoothingAA;
                break;
            case P.LineHeight:
                to.LineHeight = from.LineHeightNumber >= 0 ? -2 : from.LineHeight;
                to.LineHeightNumber = from.LineHeightNumber;
                break;
            case P.LetterSpacing:
                to.LetterSpacing = from.LetterSpacing;
                break;
            case P.WordSpacing:
                to.WordSpacing = from.WordSpacing;
                break;
            case P.TextAlign:
                to.TextAlign = from.TextAlign;
                break;
            case P.TextIndent:
                to.TextIndent = from.TextIndent;
                break;
            case P.TextTransform:
                to.TextTransform = from.TextTransform;
                break;
            case P.WhiteSpace:
                to.WhiteSpace = from.WhiteSpace;
                break;
            case P.WordBreak:
                to.WordBreak = from.WordBreak;
                break;
            case P.TextWrap:
                to.BalancesLines = from.BalancesLines;
                break;
            case P.OverflowWrap:
                to.OverflowWrap = from.OverflowWrap;
                break;
            case P.TextDecorationLine:
                to.TextDecorationLine = from.TextDecorationLine;
                break;
            case P.TextDecorationColor:
                to.TextDecorationColor = from.TextDecorationColor;
                break;
            case P.TextDecorationStyle:
                to.TextDecorationStyle = from.TextDecorationStyle;
                to.TextDecorationWavy = from.TextDecorationWavy;
                break;
            case P.TextUnderlineOffset:
                to.TextUnderlineOffset = from.TextUnderlineOffset;
                break;
            case P.WebkitTextFillColor:
                to.TextFillColor = from.TextFillColor;
                break;
            case P.TextDecorationThickness:
                to.TextDecorationThickness = from.TextDecorationThickness;
                break;
            case P.TextOverflow:
                to.TextOverflow = from.TextOverflow;
                break;
            case P.LineClamp:
                to.LineClamp = from.LineClamp;
                break;
            case P.WebkitTextStrokeWidth:
                to.TextStrokeWidth = from.TextStrokeWidth;
                break;
            case P.WebkitTextStrokeColor:
                to.TextStrokeColor = from.TextStrokeColor;
                break;
            case P.TabSize:
                to.TabSize = from.TabSize;
                break;
            case P.Fill:
            case P.FillOpacity:
            case P.FillRule:
            case P.Stroke:
            case P.StrokeWidth:
            case P.StrokeOpacity:
            case P.StrokeDasharray:
            case P.StrokeDashoffset:
            case P.StrokeLinecap:
            case P.StrokeLinejoin:
            case P.StrokeMiterlimit:
            case P.PaintOrder:
                to.Svg = to.Svg.With(id, from.Svg.Get(id));
                to.SvgOwn |= SvgPaint.Bit(id);
                break;
            case P.TransformBox:
                to.TransformBox = from.TransformBox;
                break;
            case P.TextAnchor:
                to.TextAnchor = from.TextAnchor;
                break;
            case P.DominantBaseline:
                to.DominantBaseline = from.DominantBaseline;
                break;
            case P.BorderImageSource:
            case P.BorderImageSlice:
            case P.BorderImageWidth:
            case P.BorderImageOutset:
            case P.BorderImageRepeat:
                {
                    if (from.BorderImage == null && to.BorderImage == null)
                        break;
                    var src = from.BorderImage ?? new BorderImageDef();
                    var bi = to.BorderImage?.Clone() ?? new BorderImageDef();
                    switch (id)
                    {
                        case P.BorderImageSource:
                            bi.Source = src.Source;
                            break;
                        case P.BorderImageSlice:
                            Array.Copy(src.Slice, bi.Slice, 4);
                            Array.Copy(src.SlicePct, bi.SlicePct, 4);
                            bi.Fill = src.Fill;
                            break;
                        case P.BorderImageWidth:
                            Array.Copy(src.Width, bi.Width, 4);
                            Array.Copy(src.WidthIsNumber, bi.WidthIsNumber, 4);
                            Array.Copy(src.WidthAuto, bi.WidthAuto, 4);
                            break;
                        case P.BorderImageOutset:
                            Array.Copy(src.Outset, bi.Outset, 4);
                            Array.Copy(src.OutsetIsNumber, bi.OutsetIsNumber, 4);
                            break;
                        case P.BorderImageRepeat:
                            bi.RepeatX = src.RepeatX;
                            bi.RepeatY = src.RepeatY;
                            break;
                    }
                    to.BorderImage = bi;
                    break;
                }
            default:
                CopyLayout(id, from, to);
                break;   // [dom-layout] StyleCompute.Layout.cs
        }
    }

    /// <summary>CSS 1–4 value box order: which given value side <paramref name="side"/> (top, right, bottom, left) uses.</summary>
    private static int Box4Index(int side, int count) => count switch
    {
        1 => 0,
        2 => side % 2,
        3 => side == 3 ? 1 : side,
        _ => side,
    };

    private static void CopyBg(P id, ComputedStyle from, ComputedStyle to)
    {
        if (from.Background.Length == 0 || from == Initial)
        {
            // initial value for that sub-property on every layer
            if (to.Background.Length == 0)
                return;
            EnsureLayers(to, to.Background.Length);
            foreach (var l in to.Background)
                switch (id)
                {
                    case P.BackgroundImage:
                        l.Image = null;
                        break;
                    case P.BackgroundPositionX:
                        l.PosX = Len.Percent(0);
                        break;
                    case P.BackgroundPositionY:
                        l.PosY = Len.Percent(0);
                        break;
                    case P.BackgroundSize:
                        l.SizeX = l.SizeY = Len.Auto;
                        l.SizeKeyword = 0;
                        break;
                    case P.BackgroundRepeat:
                        l.RepeatX = l.RepeatY = BgRepeat.Repeat;
                        break;
                    case P.BackgroundClip:
                        l.Clip = BgBox.BorderBox;
                        break;
                    case P.BackgroundOrigin:
                        l.Origin = _maskLayers ? BgBox.BorderBox : BgBox.PaddingBox;
                        break;
                }
            return;
        }
        EnsureLayers(to, Math.Max(to.Background.Length, from.Background.Length));
        for (int i = 0; i < to.Background.Length; i++)
        {
            var s = from.Background[i % from.Background.Length];
            var d = to.Background[i];
            switch (id)
            {
                case P.BackgroundImage:
                    d.Image = s.Image;
                    break;
                case P.BackgroundPositionX:
                    d.PosX = s.PosX;
                    break;
                case P.BackgroundPositionY:
                    d.PosY = s.PosY;
                    break;
                case P.BackgroundSize:
                    d.SizeX = s.SizeX;
                    d.SizeY = s.SizeY;
                    d.SizeKeyword = s.SizeKeyword;
                    break;
                case P.BackgroundRepeat:
                    d.RepeatX = s.RepeatX;
                    d.RepeatY = s.RepeatY;
                    break;
                case P.BackgroundClip:
                    d.Clip = s.Clip;
                    break;
                case P.BackgroundOrigin:
                    d.Origin = s.Origin;
                    break;
            }
        }
    }
}

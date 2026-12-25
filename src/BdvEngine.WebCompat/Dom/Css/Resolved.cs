using System.Globalization;

namespace BdvEngine.Dom.Css;

/// <summary>Serialises resolved values for <c>getComputedStyle</c> (Chrome's formats: px lengths, rgb() colours,
/// matrix() transforms, used sizes for rendered boxes).</summary>
internal static class Resolved
{
    private static string Px(float v) => Len.Fmt(v) + "px";
    /// <summary>[scroll] The computed contain value as Chrome serialises it (strict / content, else the keywords in order).</summary>
    private static string ContainName(byte c)
    {
        if (c == 0)
            return "none";
        if (c == (ComputedStyle.CtSize | ComputedStyle.CtLayout | ComputedStyle.CtStyle | ComputedStyle.CtPaint))
            return "strict";
        if (c == (ComputedStyle.CtLayout | ComputedStyle.CtStyle | ComputedStyle.CtPaint))
            return "content";
        var parts = new List<string>(4);
        if ((c & ComputedStyle.CtSize) != 0)
            parts.Add("size");
        if ((c & ComputedStyle.CtInlineSize) != 0)
            parts.Add("inline-size");
        if ((c & ComputedStyle.CtLayout) != 0)
            parts.Add("layout");
        if ((c & ComputedStyle.CtStyle) != 0)
            parts.Add("style");
        if ((c & ComputedStyle.CtPaint) != 0)
            parts.Add("paint");
        return string.Join(" ", parts);
    }
    private static string Num(float v) => Len.Fmt(v);

    public static string Serialize(Element e, ComputedStyle cs, string name, string? pseudo)
    {
        // resolved values that depend on layout flush it first, like the browser
        // ([dom-layout] with container queries in play any value may depend on a container's laid-out size: like Chrome)
        if (pseudo == null && e._connected && (NeedsLayout(name) || ContainerQuery.Any))
        {
            Layout.LayoutEngine.Flush(e.OwnerDocOrSelf());
            if (ContainerQuery.Any)
                cs = StyleEngine.Of(e) ?? cs;
        }
        var box = pseudo == null ? Layout.Geometry.RenderedBox(e) : null;
        bool rendered = box != null && box.Rendered && cs.Display != Display.None;
        switch (name)
        {
            case "display":
                return cs.WebkitBox ? (cs.Display == Display.InlineFlex ? "-webkit-inline-box" : "-webkit-box") : DisplayName(cs.Display);
            // [dom-layout]
            case "border-collapse":
                return cs.BorderCollapse ? "collapse" : "separate";
            case "border-spacing":
                return cs.BorderSpacingH == cs.BorderSpacingV ? Px(cs.BorderSpacingH) : Px(cs.BorderSpacingH) + " " + Px(cs.BorderSpacingV);
            case "caption-side":
                return cs.CaptionBottom ? "bottom" : "top";
            case "empty-cells":
                return cs.EmptyCellsHide ? "hide" : "show";
            case "table-layout":
                return cs.TableLayoutFixed ? "fixed" : "auto";
            case "clear":
                return cs.Clear.ToString().ToLowerInvariant();
            case "column-count":
                return cs.ColumnCount == 0 ? "auto" : cs.ColumnCount.ToString(CultureInfo.InvariantCulture);
            case "column-width":
                return cs.ColumnWidth.IsAuto ? "auto" : cs.ColumnWidth.ToString();
            case "column-span":
                return cs.ColumnSpanAll ? "all" : "none";
            case "break-inside":
                return cs.BreakInsideAvoid ? "avoid" : "auto";
            case "container-type":
                return cs.ContainerType switch
                {
                    1 => "inline-size",
                    2 => "size",
                    _ => "normal"
                };
            case "contain":
                return ContainName(cs.Contain);   // [scroll]
            case "writing-mode":
                return cs.WritingMode switch
                {
                    1 => "vertical-rl",
                    2 => "vertical-lr",
                    _ => "horizontal-tb"
                };
            case "list-style-position":
                return cs.ListStyleInside ? "inside" : "outside";
            case "list-style-type":
                return cs.ListStyleType;
            case "box-decoration-break":
                return cs.BoxDecorationClone ? "clone" : "slice";
            case "position":
                return cs.Position.ToString().ToLowerInvariant();
            case "width":
                if (rendered && cs.Display != Display.Inline)
                {
                    var (w, _) = Layout.Geometry.ContentSize(e);
                    return Px(cs.BoxSizing == BoxSizing.BorderBox ? (float)Layout.Geometry.OffsetSize(e).w : (float)w);
                }
                return cs.Width.ToString();
            case "height":
                if (rendered && cs.Display != Display.Inline)
                {
                    var (_, h) = Layout.Geometry.ContentSize(e);
                    return Px(cs.BoxSizing == BoxSizing.BorderBox ? (float)Layout.Geometry.OffsetSize(e).h : (float)h);
                }
                return cs.Height.ToString();
            case "min-width":
                return cs.MinWidth.IsAuto ? "auto" : cs.MinWidth.ToString();
            case "min-height":
                return cs.MinHeight.IsAuto ? "auto" : cs.MinHeight.ToString();
            case "max-width":
                return cs.MaxWidth.ToString();
            case "max-height":
                return cs.MaxHeight.ToString();
            case "top":
                return Inset(e, cs, cs.Top, 0, rendered);
            case "right":
                return Inset(e, cs, cs.Right, 1, rendered);
            case "bottom":
                return Inset(e, cs, cs.Bottom, 2, rendered);
            case "left":
                return Inset(e, cs, cs.Left, 3, rendered);
            case "margin-top":
                return rendered && box != null ? Px(box.MarginTop) : cs.MarginTop.ToString();
            case "margin-right":
                return rendered && box != null ? Px(box.MarginRight) : cs.MarginRight.ToString();
            case "margin-bottom":
                return rendered && box != null ? Px(box.MarginBottom) : cs.MarginBottom.ToString();
            case "margin-left":
                return rendered && box != null ? Px(box.MarginLeft) : cs.MarginLeft.ToString();
            case "padding-top":
                return rendered && box != null ? Px(box.PadT) : cs.PaddingTop.ToString();
            case "padding-right":
                return rendered && box != null ? Px(box.PadR) : cs.PaddingRight.ToString();
            case "padding-bottom":
                return rendered && box != null ? Px(box.PadB) : cs.PaddingBottom.ToString();
            case "padding-left":
                return rendered && box != null ? Px(box.PadL) : cs.PaddingLeft.ToString();
            case "margin":
                return Join4(Serialize(e, cs, "margin-top", pseudo), Serialize(e, cs, "margin-right", pseudo), Serialize(e, cs, "margin-bottom", pseudo), Serialize(e, cs, "margin-left", pseudo));
            case "padding":
                return Join4(Serialize(e, cs, "padding-top", pseudo), Serialize(e, cs, "padding-right", pseudo), Serialize(e, cs, "padding-bottom", pseudo), Serialize(e, cs, "padding-left", pseudo));
            case "border-top-width":
                return Px(cs.BorderTopWidth);
            case "border-right-width":
                return Px(cs.BorderRightWidth);
            case "border-bottom-width":
                return Px(cs.BorderBottomWidth);
            case "border-left-width":
                return Px(cs.BorderLeftWidth);
            case "border-top-style":
                return cs.BorderTopStyle.ToString().ToLowerInvariant();
            case "border-right-style":
                return cs.BorderRightStyle.ToString().ToLowerInvariant();
            case "border-bottom-style":
                return cs.BorderBottomStyle.ToString().ToLowerInvariant();
            case "border-left-style":
                return cs.BorderLeftStyle.ToString().ToLowerInvariant();
            case "border-top-color":
                return cs.BorderTopColor.Resolve(cs.Color).ToString();
            case "border-right-color":
                return cs.BorderRightColor.Resolve(cs.Color).ToString();
            case "border-bottom-color":
                return cs.BorderBottomColor.Resolve(cs.Color).ToString();
            case "border-left-color":
                return cs.BorderLeftColor.Resolve(cs.Color).ToString();
            case "border-width":
                return Join4(Px(cs.BorderTopWidth), Px(cs.BorderRightWidth), Px(cs.BorderBottomWidth), Px(cs.BorderLeftWidth));
            case "border-color":
                return Join4(cs.BorderTopColor.Resolve(cs.Color).ToString(), cs.BorderRightColor.Resolve(cs.Color).ToString(), cs.BorderBottomColor.Resolve(cs.Color).ToString(), cs.BorderLeftColor.Resolve(cs.Color).ToString());
            case "border-style":
                return Join4(cs.BorderTopStyle.ToString().ToLowerInvariant(), cs.BorderRightStyle.ToString().ToLowerInvariant(), cs.BorderBottomStyle.ToString().ToLowerInvariant(), cs.BorderLeftStyle.ToString().ToLowerInvariant());
            case "border-top-left-radius":
                return Radius(cs.RadiusTLx, cs.RadiusTLy);
            case "border-top-right-radius":
                return Radius(cs.RadiusTRx, cs.RadiusTRy);
            case "border-bottom-right-radius":
                return Radius(cs.RadiusBRx, cs.RadiusBRy);
            case "border-bottom-left-radius":
                return Radius(cs.RadiusBLx, cs.RadiusBLy);
            case "border-radius":
                return Join4(Radius(cs.RadiusTLx, cs.RadiusTLy), Radius(cs.RadiusTRx, cs.RadiusTRy), Radius(cs.RadiusBRx, cs.RadiusBRy), Radius(cs.RadiusBLx, cs.RadiusBLy));
            case "box-sizing":
                return cs.BoxSizing == BoxSizing.BorderBox ? "border-box" : "content-box";
            case "float":
                return cs.Float.ToString().ToLowerInvariant();
            case "overflow-x":
                return cs.OverflowX.ToString().ToLowerInvariant();
            case "overflow-y":
                return cs.OverflowY.ToString().ToLowerInvariant();
            case "overflow":
                return cs.OverflowX == cs.OverflowY ? cs.OverflowX.ToString().ToLowerInvariant() : cs.OverflowX.ToString().ToLowerInvariant() + " " + cs.OverflowY.ToString().ToLowerInvariant();
            case "z-index":
                return cs.ZIndex?.ToString(CultureInfo.InvariantCulture) ?? "auto";
            case "visibility":
                return cs.Visibility.ToString().ToLowerInvariant();
            case "opacity":
                return Num(cs.Opacity);
            case "flex-direction":
                return cs.FlexDirection switch
                {
                    FlexDirection.RowReverse => "row-reverse",
                    FlexDirection.Column => "column",
                    FlexDirection.ColumnReverse => "column-reverse",
                    _ => "row"
                };
            case "flex-wrap":
                return cs.FlexWrap switch
                {
                    FlexWrap.Wrap => "wrap",
                    FlexWrap.WrapReverse => "wrap-reverse",
                    _ => "nowrap"
                };
            case "justify-content":
                return AlignName(cs.JustifyContent);
            case "align-items":
                return AlignName(cs.AlignItems);
            case "align-self":
                return AlignName(cs.AlignSelf);
            case "align-content":
                return AlignName(cs.AlignContent);
            case "flex-grow":
                return Num(cs.FlexGrow);
            case "flex-shrink":
                return Num(cs.FlexShrink);
            case "flex-basis":
                return cs.FlexBasis.ToString();
            case "order":
                return cs.Order.ToString(CultureInfo.InvariantCulture);
            case "row-gap":
                return cs.RowGap.ToString();
            case "column-gap":
                return cs.ColumnGap.ToString();
            case "gap":
                return cs.RowGap == cs.ColumnGap ? cs.RowGap.ToString() : cs.RowGap + " " + cs.ColumnGap;
            case "vertical-align":
                return cs.VerticalAlign == VAlign.Length ? cs.VerticalAlignLen.ToString() : cs.VerticalAlign switch
                {
                    VAlign.TextTop => "text-top",
                    VAlign.TextBottom => "text-bottom",
                    var v => v.ToString().ToLowerInvariant()
                };
            case "color":
                return cs.Color.ToString();
            case "background-color":
                return cs.BackgroundColor.Resolve(cs.Color).ToString();
            case "background-image":
                return cs.Background.Length == 0 ? "none" : string.Join(", ", cs.Background.Select(l => l.Image switch { UrlImage u => "url(\"" + u.Url + "\")", Gradient g => g.Text, _ => "none" }));
            case "box-shadow":
                return cs.BoxShadow.Length == 0 ? "none" : string.Join(", ", cs.BoxShadow.Select(s => ShadowText(s, cs.Color, spread: true)));
            case "text-shadow":
                return cs.TextShadow.Length == 0 ? "none" : string.Join(", ", cs.TextShadow.Select(s => ShadowText(s, cs.Color)));
            case "transform":
                {
                    if (!cs.HasTransform || cs.Transform.Length == 0)
                        return "none";
                    float w = 0, h = 0;
                    if (box != null)
                    {
                        w = box.BorderBoxW;
                        h = box.BorderBoxH;
                    }
                    var m = Affine2.Identity;
                    foreach (var f in cs.Transform)
                        m = m * Transforms.FnMatrix(f, w, h);
                    return m.ToString();
                }
            case "transform-origin":
                {
                    float w = box?.BorderBoxW ?? 0, h = box?.BorderBoxH ?? 0;
                    return Px(cs.TransformOriginX.Resolve(w)) + " " + Px(cs.TransformOriginY.Resolve(h));
                }
            case "filter":
                return cs.Filter.Length == 0 ? "none" : string.Join(" ", cs.Filter.Select(f => FilterText(f, cs.Color)));
            case "outline-width":
                return Px(cs.OutlineWidth);
            case "outline-style":
                return cs.OutlineStyle.ToString().ToLowerInvariant();
            case "outline-color":
                return cs.OutlineColor.Resolve(cs.Color).ToString();
            case "outline-offset":
                return Px(cs.OutlineOffset);
            case "cursor":
                return cs.Cursor;
            case "pointer-events":
                return cs.PointerEvents.ToString().ToLowerInvariant();
            case "user-select":
                return cs.UserSelect.ToString().ToLowerInvariant();
            case "image-rendering":
                return cs.ImageRendering switch
                {
                    ImageRendering.CrispEdges => "crisp-edges",
                    ImageRendering.HighQuality => "high-quality",
                    var v => v.ToString().ToLowerInvariant()
                };
            case "object-fit":
                return cs.ObjectFit switch
                {
                    ObjectFit.ScaleDown => "scale-down",
                    var v => v.ToString().ToLowerInvariant()
                };
            case "content":
                return cs.Content == null ? "normal" : cs.Content.None ? "none" : string.Join(" ", cs.Content.Parts.Select(p => p is string s ? "\"" + s + "\"" : p.ToString()));
            case "font-family":
                return string.Join(", ", cs.FontFamily.Select(f => f.Contains(' ') ? "\"" + f + "\"" : f));
            case "font-size":
                return Px(cs.FontSize);
            case "font-weight":
                return cs.FontWeight.ToString(CultureInfo.InvariantCulture);
            case "font-style":
                return cs.FontStyle.ToString().ToLowerInvariant();
            case "text-wrap":
                return cs.BalancesLines ? "balance" : "wrap";
            case "font-variant-numeric":
                return cs.TabularNums ? "tabular-nums" : "normal";
            case "line-height":
                return cs.LineHeight >= 0 ? Px(cs.LineHeight) : "normal";
            case "letter-spacing":
                return cs.LetterSpacing == 0 ? "normal" : Px(cs.LetterSpacing);
            case "word-spacing":
                return Px(cs.WordSpacing);
            case "text-align":
                return cs.TextAlign switch
                {
                    TextAlign.MatchParent => "match-parent",
                    var v => v.ToString().ToLowerInvariant()
                };
            case "text-transform":
                return cs.TextTransform switch
                {
                    TextTransform.FullWidth => "full-width",
                    var v => v.ToString().ToLowerInvariant()
                };
            case "white-space":
                return cs.WhiteSpace switch
                {
                    WhiteSpace.NoWrap => "nowrap",
                    WhiteSpace.PreWrap => "pre-wrap",
                    WhiteSpace.PreLine => "pre-line",
                    WhiteSpace.BreakSpaces => "break-spaces",
                    var v => v.ToString().ToLowerInvariant()
                };
            case "text-overflow":
                return cs.TextOverflow == TextOverflow.Ellipsis ? "ellipsis" : "clip";
            case "text-decoration-line":
                return cs.TextDecorationLine == TextDeco.None ? "none" : string.Join(' ', new[] { (TextDeco.Underline, "underline"), (TextDeco.Overline, "overline"), (TextDeco.LineThrough, "line-through") }.Where(p => (cs.TextDecorationLine & p.Item1) != 0).Select(p => p.Item2));
            case "text-indent":
                return cs.TextIndent.ToString();
            case "grid-template-columns":
                return Layout.Geometry.GridTracks(e, columns: true) ?? "none";
            case "grid-template-rows":
                return Layout.Geometry.GridTracks(e, columns: false) ?? "none";
            // [dom-text] shorthands Chrome serialises from their longhands
            case "inset":
                return Join4(Serialize(e, cs, "top", pseudo), Serialize(e, cs, "right", pseudo), Serialize(e, cs, "bottom", pseudo), Serialize(e, cs, "left", pseudo));
            case "flex":
                return Num(cs.FlexGrow) + " " + Num(cs.FlexShrink) + " " + cs.FlexBasis;
            case "border":
                {
                    string w = Px(cs.BorderTopWidth), st = cs.BorderTopStyle.ToString().ToLowerInvariant(), c = cs.BorderTopColor.Resolve(cs.Color).ToString();
                    bool same = cs.BorderRightWidth == cs.BorderTopWidth && cs.BorderBottomWidth == cs.BorderTopWidth && cs.BorderLeftWidth == cs.BorderTopWidth
                        && cs.BorderRightStyle == cs.BorderTopStyle && cs.BorderBottomStyle == cs.BorderTopStyle && cs.BorderLeftStyle == cs.BorderTopStyle
                        && cs.BorderRightColor.Resolve(cs.Color).ToString() == c && cs.BorderBottomColor.Resolve(cs.Color).ToString() == c && cs.BorderLeftColor.Resolve(cs.Color).ToString() == c;
                    return same ? w + " " + st + " " + c : "";
                }
            case "font":
                {
                    string fs = cs.FontStyle.ToString().ToLowerInvariant();
                    return (fs != "normal" ? fs + " " : "") + (cs.FontWeight != 400 ? cs.FontWeight.ToString(CultureInfo.InvariantCulture) + " " : "") + Px(cs.FontSize)
                        + (cs.LineHeight >= 0 ? " / " + Px(cs.LineHeight) : "") + " " + Serialize(e, cs, "font-family", pseudo);
                }
            case "aspect-ratio":
                return cs.AspectRatioAuto ? "auto" : Num(cs.AspectRatio);
            case "isolation":
                return cs.Isolation == Isolation.Isolate ? "isolate" : "auto";
            case "direction":
                return cs.Rtl ? "rtl" : "ltr";
            case "text-anchor":
                return cs.TextAnchor;
            case "dominant-baseline":
                return cs.DominantBaseline;
        }
        return "";
    }

    private static bool NeedsLayout(string name) => name is "width" or "height" or "top" or "right" or "bottom" or "left" or "transform" or "transform-origin"
        or "margin" or "margin-top" or "margin-right" or "margin-bottom" or "margin-left" or "padding" or "padding-top" or "padding-right" or "padding-bottom"
        or "padding-left" or "grid-template-columns" or "grid-template-rows";

    private static string Inset(Element e, ComputedStyle cs, Len l, int side, bool rendered)
    {
        if (!cs.IsPositioned)
            return l.ToString();
        if (rendered && e._box != null)
        {
            var v = Layout.Geometry.ResolvedInset(e, side);
            if (v.HasValue)
                return Px(v.Value);
        }
        return l.ToString();
    }

    private static string Radius(Len x, Len y) => x == y ? x.ToString() : x + " " + y;
    private static string Join4(string t, string r, string b, string l)
    {
        if (t == r && r == b && b == l)
            return t;
        if (r == l)
            return t == b ? t + " " + r : t + " " + r + " " + b;
        return t + " " + r + " " + b + " " + l;
    }
    private static string ShadowText(Shadow s, CColor current, bool spread = false) =>
        s.Color.Resolve(current) + " " + Px(s.X) + " " + Px(s.Y) + " " + Px(s.Blur) + (spread || s.Inset || s.Spread != 0 ? " " + Px(s.Spread) : "") + (s.Inset ? " inset" : "");

    /// <summary>A computed filter function as Chrome serialises it (<c>brightness(1.5)</c>, <c>blur(6px)</c>, <c>hue-rotate(90deg)</c>,
    /// <c>drop-shadow(rgb(0, 0, 0) 0px 0px 1px)</c>).</summary>
    private static string FilterText(FilterFn f, CColor current) => f.Kind switch
    {
        FilterKind.Blur => "blur(" + Px(f.Amount) + ")",
        FilterKind.HueRotate => "hue-rotate(" + Num(f.Amount) + "deg)",
        FilterKind.DropShadow => "drop-shadow(" + ShadowText(f.Shadow, current) + ")",
        FilterKind.Brightness => "brightness(" + Num(f.Amount) + ")",
        FilterKind.Contrast => "contrast(" + Num(f.Amount) + ")",
        FilterKind.Grayscale => "grayscale(" + Num(f.Amount) + ")",
        FilterKind.Invert => "invert(" + Num(f.Amount) + ")",
        FilterKind.Opacity => "opacity(" + Num(f.Amount) + ")",
        FilterKind.Saturate => "saturate(" + Num(f.Amount) + ")",
        FilterKind.Url => "url(\"" + f.Url + "\")",   // [dom-filter] (Chrome: url("#id"))
        _ => "sepia(" + Num(f.Amount) + ")",
    };

    internal static string DisplayName(Display d) => d switch
    {
        Display.InlineBlock => "inline-block",
        Display.InlineFlex => "inline-flex",
        Display.InlineGrid => "inline-grid",
        Display.FlowRoot => "flow-root",
        Display.ListItem => "list-item",
        Display.InlineTable => "inline-table",
        Display.TableRow => "table-row",
        Display.TableCell => "table-cell",
        Display.TableRowGroup => "table-row-group",
        Display.TableHeaderGroup => "table-header-group",
        Display.TableFooterGroup => "table-footer-group",
        Display.TableColumn => "table-column",
        Display.TableColumnGroup => "table-column-group",
        Display.TableCaption => "table-caption",
        _ => d.ToString().ToLowerInvariant(),
    };

    internal static string AlignName(Align a) => a switch
    {
        Align.FlexStart => "flex-start",
        Align.FlexEnd => "flex-end",
        Align.SpaceBetween => "space-between",
        Align.SpaceAround => "space-around",
        Align.SpaceEvenly => "space-evenly",
        Align.LastBaseline => "last baseline",
        Align.SelfStart => "self-start",
        Align.SelfEnd => "self-end",
        _ => a.ToString().ToLowerInvariant(),
    };
}

namespace BdvEngine.Dom.Css;

/// <summary>Every longhand CSS property the engine computes.</summary>
internal enum P : short
{
    // box & layout
    Display, Position, Top, Right, Bottom, Left, Width, Height, MinWidth, MinHeight, MaxWidth, MaxHeight,
    MarginTop, MarginRight, MarginBottom, MarginLeft, PaddingTop, PaddingRight, PaddingBottom, PaddingLeft,
    BorderTopWidth, BorderRightWidth, BorderBottomWidth, BorderLeftWidth,
    BorderTopStyle, BorderRightStyle, BorderBottomStyle, BorderLeftStyle,
    BorderTopColor, BorderRightColor, BorderBottomColor, BorderLeftColor,
    BorderTopLeftRadius, BorderTopRightRadius, BorderBottomRightRadius, BorderBottomLeftRadius,
    BoxSizing, Float, Clear, OverflowX, OverflowY, ZIndex, Visibility, Opacity,
    FlexDirection, FlexWrap, JustifyContent, AlignItems, AlignSelf, AlignContent, JustifyItems, JustifySelf,
    FlexGrow, FlexShrink, FlexBasis, Order, RowGap, ColumnGap,
    GridTemplateColumns, GridTemplateRows, GridAutoColumns, GridAutoRows, GridAutoFlow,
    GridColumnStart, GridColumnEnd, GridRowStart, GridRowEnd,
    VerticalAlign, AspectRatio, Isolation, MixBlendMode, Direction, TableLayout, ListStyleType,
    // paint
    Color, BackgroundColor, BackgroundImage, BackgroundPositionX, BackgroundPositionY, BackgroundSize, BackgroundRepeat,
    BackgroundClip, BackgroundOrigin, BackgroundAttachment, BoxShadow, TextShadow,
    Transform, TransformOrigin, Translate, Rotate, Scale, Filter, BackdropFilter, ClipPath,
    OutlineWidth, OutlineStyle, OutlineColor, OutlineOffset,
    Cursor, PointerEvents, UserSelect, ImageRendering, ObjectFit, ObjectPosition, Content,
    TransitionProperty, TransitionDuration, TransitionTimingFunction, TransitionDelay,
    AnimationName, AnimationDuration, AnimationTimingFunction, AnimationDelay, AnimationIterationCount, AnimationDirection,
    AnimationFillMode, AnimationPlayState,
    Appearance, ScrollbarWidth, ScrollbarColor, CaretColor, AccentColor, WillChange, Resize,
    // text
    FontFamily, FontSize, FontWeight, FontStyle, FontVariantCaps, FontVariantNumeric, FontFeatureSettings, FontKerning, FontStretch,
    LineHeight, LetterSpacing, WordSpacing, TextAlign, TextIndent, TextTransform, WhiteSpace, TextWrap, WordBreak, OverflowWrap,
    TextDecorationLine, TextDecorationColor, TextDecorationStyle, TextDecorationThickness, TextUnderlineOffset,
    TextOverflow, LineClamp, WebkitTextStrokeWidth, WebkitTextStrokeColor, WebkitTextFillColor, TabSize, Hyphens, TextRendering, FontSmoothing,
    // SVG paint (inherited; applied to SVG content by the SVG rasteriser)
    Fill, FillOpacity, FillRule, Stroke, StrokeWidth, StrokeOpacity, StrokeDasharray, StrokeDashoffset, StrokeLinecap, StrokeLinejoin,
    StrokeMiterlimit, PaintOrder, TransformBox, TextAnchor, DominantBaseline,
    // border-image
    BorderImageSource, BorderImageSlice, BorderImageWidth, BorderImageOutset, BorderImageRepeat,
    // CSS masking (mask-image layers; -webkit-mask* are aliases)
    MaskImage, MaskPositionX, MaskPositionY, MaskSize, MaskRepeat, MaskOrigin, MaskClip, MaskMode, MaskComposite,
    // [dom-layout] tables, multi-column, container queries, writing modes, counters, list markers, fragments, -webkit-box
    BorderCollapse, BorderSpacing, CaptionSide, EmptyCells, ColumnCount, ColumnWidth, ColumnSpan, ColumnFill, ColumnRuleWidth,
    ColumnRuleStyle, ColumnRuleColor, BreakInside, ContainerType, ContainerName, WritingMode, CounterReset, CounterIncrement, CounterSet,
    ListStylePosition, BoxDecorationBreak, WebkitBoxOrient,
    Contain,   // [scroll] contain (layout / paint / size containment)
    COUNT,
}

[Flags]
internal enum PF : byte
{
    None = 0,
    Inherited = 1,
    /// <summary>A change needs layout (otherwise repaint only).</summary>
    Layout = 2,
    /// <summary>Animatable (transitions / keyframes interpolate it).</summary>
    Anim = 4,
}

internal sealed class PropDef
{
    public P Id;
    public string Name = "";
    public PF Flags;
    public string Initial = "";
    public bool Inherited => (Flags & PF.Inherited) != 0;
    public bool AffectsLayout => (Flags & PF.Layout) != 0;
}

internal static class Props
{
    public static readonly PropDef[] Defs = new PropDef[(int)P.COUNT];
    private static readonly Dictionary<string, P> _byName = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Shorthand name → its longhands (for the cascade, <c>removeProperty</c>, <c>getPropertyValue</c>).</summary>
    public static readonly Dictionary<string, P[]> Shorthands = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Alias names (vendor prefixes, legacy names) → canonical name.</summary>
    public static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-webkit-appearance"] = "appearance",
        ["-moz-appearance"] = "appearance",
        ["-webkit-user-select"] = "user-select",
        ["-moz-user-select"] = "user-select",
        ["-ms-user-select"] = "user-select",
        ["-webkit-transform"] = "transform",
        ["-webkit-transform-origin"] = "transform-origin",
        ["-webkit-transition"] = "transition",
        ["-webkit-animation"] = "animation",
        ["-webkit-filter"] = "filter",
        ["-webkit-box-shadow"] = "box-shadow",
        ["-webkit-border-radius"] = "border-radius",
        ["-webkit-box-sizing"] = "box-sizing",
        ["-webkit-clip-path"] = "clip-path",
        ["-webkit-flex"] = "flex",
        ["-webkit-line-clamp"] = "line-clamp",
        ["grid-gap"] = "gap",
        ["grid-row-gap"] = "row-gap",
        ["grid-column-gap"] = "column-gap",
        ["word-wrap"] = "overflow-wrap",
        ["-webkit-font-smoothing"] = "font-smoothing",
        ["-moz-osx-font-smoothing"] = "font-smoothing",
        ["-webkit-backdrop-filter"] = "backdrop-filter",
        ["-webkit-border-image"] = "border-image",
        ["-webkit-text-stroke-width"] = "-webkit-text-stroke-width",
        ["text-decoration-skip-ink"] = "",
        ["-webkit-tap-highlight-color"] = "",
        ["touch-action"] = "",
        ["-webkit-touch-callout"] = "",
        ["-webkit-user-drag"] = "",
        ["text-size-adjust"] = "",
        ["-webkit-text-size-adjust"] = "",
        ["content-visibility"] = "",
        ["overscroll-behavior"] = "",
        ["scroll-behavior"] = "",
        ["image-orientation"] = "",
        ["font-display"] = "",
        ["unicode-range"] = "",
        ["speak"] = "",
        ["-webkit-overflow-scrolling"] = "",
        ["zoom"] = "",
        ["vector-effect"] = "",
        ["clip-rule"] = "",
        // [mask] the prefixed masking properties Chrome still accepts (-webkit-mask-composite takes the old compositing keywords)
        ["-webkit-mask"] = "mask",
        ["-webkit-mask-image"] = "mask-image",
        ["-webkit-mask-position"] = "mask-position",
        ["-webkit-mask-position-x"] = "mask-position-x",
        ["-webkit-mask-position-y"] = "mask-position-y",
        ["-webkit-mask-size"] = "mask-size",
        ["-webkit-mask-repeat"] = "mask-repeat",
        ["-webkit-mask-origin"] = "mask-origin",
        ["-webkit-mask-clip"] = "mask-clip",
        ["-webkit-mask-composite"] = "",
        ["mask-type"] = "",
        ["-webkit-mask-box-image"] = "",
        ["-webkit-background-clip"] = "background-clip",
        ["-webkit-background-origin"] = "background-origin",
        ["-webkit-background-size"] = "background-size",
        // [dom-layout] the prefixed multi-column / fragmentation / box names Chrome still accepts
        ["-webkit-columns"] = "columns",
        ["-webkit-column-count"] = "column-count",
        ["-webkit-column-width"] = "column-width",
        ["-webkit-column-gap"] = "column-gap",
        ["-webkit-column-span"] = "column-span",
        ["-webkit-column-rule"] = "column-rule",
        ["-webkit-column-rule-width"] = "column-rule-width",
        ["-webkit-column-rule-style"] = "column-rule-style",
        ["-webkit-column-rule-color"] = "column-rule-color",
        ["-webkit-column-break-inside"] = "break-inside",
        ["page-break-inside"] = "break-inside",
        ["-webkit-box-decoration-break"] = "box-decoration-break",
        ["-webkit-writing-mode"] = "writing-mode",
    };

    private static void D(P id, string name, string initial, PF flags) => Defs[(int)id] = new PropDef { Id = id, Name = name, Initial = initial, Flags = flags };

    static Props()
    {
        const PF L = PF.Layout, I = PF.Inherited, A = PF.Anim, N = PF.None;
        D(P.Display, "display", "inline", L);
        D(P.Position, "position", "static", L);
        D(P.Top, "top", "auto", L | A);
        D(P.Right, "right", "auto", L | A);
        D(P.Bottom, "bottom", "auto", L | A);
        D(P.Left, "left", "auto", L | A);
        D(P.Width, "width", "auto", L | A);
        D(P.Height, "height", "auto", L | A);
        D(P.MinWidth, "min-width", "auto", L | A);
        D(P.MinHeight, "min-height", "auto", L | A);
        D(P.MaxWidth, "max-width", "none", L | A);
        D(P.MaxHeight, "max-height", "none", L | A);
        D(P.MarginTop, "margin-top", "0", L | A);
        D(P.MarginRight, "margin-right", "0", L | A);
        D(P.MarginBottom, "margin-bottom", "0", L | A);
        D(P.MarginLeft, "margin-left", "0", L | A);
        D(P.PaddingTop, "padding-top", "0", L | A);
        D(P.PaddingRight, "padding-right", "0", L | A);
        D(P.PaddingBottom, "padding-bottom", "0", L | A);
        D(P.PaddingLeft, "padding-left", "0", L | A);
        D(P.BorderTopWidth, "border-top-width", "medium", L | A);
        D(P.BorderRightWidth, "border-right-width", "medium", L | A);
        D(P.BorderBottomWidth, "border-bottom-width", "medium", L | A);
        D(P.BorderLeftWidth, "border-left-width", "medium", L | A);
        D(P.BorderTopStyle, "border-top-style", "none", L);
        D(P.BorderRightStyle, "border-right-style", "none", L);
        D(P.BorderBottomStyle, "border-bottom-style", "none", L);
        D(P.BorderLeftStyle, "border-left-style", "none", L);
        D(P.BorderTopColor, "border-top-color", "currentcolor", A);
        D(P.BorderRightColor, "border-right-color", "currentcolor", A);
        D(P.BorderBottomColor, "border-bottom-color", "currentcolor", A);
        D(P.BorderLeftColor, "border-left-color", "currentcolor", A);
        D(P.BorderTopLeftRadius, "border-top-left-radius", "0", A);
        D(P.BorderTopRightRadius, "border-top-right-radius", "0", A);
        D(P.BorderBottomRightRadius, "border-bottom-right-radius", "0", A);
        D(P.BorderBottomLeftRadius, "border-bottom-left-radius", "0", A);
        D(P.BoxSizing, "box-sizing", "content-box", L);
        D(P.Float, "float", "none", L);
        D(P.Clear, "clear", "none", L);
        D(P.OverflowX, "overflow-x", "visible", L);
        D(P.OverflowY, "overflow-y", "visible", L);
        D(P.ZIndex, "z-index", "auto", A);
        D(P.Visibility, "visibility", "visible", I | A);
        D(P.Opacity, "opacity", "1", A);
        D(P.FlexDirection, "flex-direction", "row", L);
        D(P.FlexWrap, "flex-wrap", "nowrap", L);
        D(P.JustifyContent, "justify-content", "normal", L);
        D(P.AlignItems, "align-items", "normal", L);
        D(P.AlignSelf, "align-self", "auto", L);
        D(P.AlignContent, "align-content", "normal", L);
        D(P.JustifyItems, "justify-items", "legacy", L);
        D(P.JustifySelf, "justify-self", "auto", L);
        D(P.FlexGrow, "flex-grow", "0", L | A);
        D(P.FlexShrink, "flex-shrink", "1", L | A);
        D(P.FlexBasis, "flex-basis", "auto", L | A);
        D(P.Order, "order", "0", L);
        D(P.RowGap, "row-gap", "normal", L | A);
        D(P.ColumnGap, "column-gap", "normal", L | A);
        D(P.GridTemplateColumns, "grid-template-columns", "none", L);
        D(P.GridTemplateRows, "grid-template-rows", "none", L);
        D(P.GridAutoColumns, "grid-auto-columns", "auto", L);
        D(P.GridAutoRows, "grid-auto-rows", "auto", L);
        D(P.GridAutoFlow, "grid-auto-flow", "row", L);
        D(P.GridColumnStart, "grid-column-start", "auto", L);
        D(P.GridColumnEnd, "grid-column-end", "auto", L);
        D(P.GridRowStart, "grid-row-start", "auto", L);
        D(P.GridRowEnd, "grid-row-end", "auto", L);
        D(P.VerticalAlign, "vertical-align", "baseline", L);
        D(P.AspectRatio, "aspect-ratio", "auto", L);
        D(P.Isolation, "isolation", "auto", N);
        D(P.MixBlendMode, "mix-blend-mode", "normal", N);
        D(P.Direction, "direction", "ltr", I | L);
        D(P.TableLayout, "table-layout", "auto", L);
        D(P.ListStyleType, "list-style-type", "disc", I | L);

        D(P.Color, "color", "canvastext", I | A);
        D(P.BackgroundColor, "background-color", "transparent", A);
        D(P.BackgroundImage, "background-image", "none", N);
        D(P.BackgroundPositionX, "background-position-x", "0%", A);
        D(P.BackgroundPositionY, "background-position-y", "0%", A);
        D(P.BackgroundSize, "background-size", "auto", A);
        D(P.BackgroundRepeat, "background-repeat", "repeat", N);
        D(P.BackgroundClip, "background-clip", "border-box", N);
        D(P.BackgroundOrigin, "background-origin", "padding-box", N);
        D(P.BackgroundAttachment, "background-attachment", "scroll", N);
        D(P.BoxShadow, "box-shadow", "none", A);
        D(P.TextShadow, "text-shadow", "none", I | A);
        D(P.Transform, "transform", "none", A);
        D(P.TransformOrigin, "transform-origin", "50% 50%", A);
        D(P.Translate, "translate", "none", A);
        D(P.Rotate, "rotate", "none", A);
        D(P.Scale, "scale", "none", A);
        D(P.Filter, "filter", "none", A);
        D(P.BackdropFilter, "backdrop-filter", "none", A);
        D(P.ClipPath, "clip-path", "none", A);
        D(P.OutlineWidth, "outline-width", "medium", A);
        D(P.OutlineStyle, "outline-style", "none", N);
        D(P.OutlineColor, "outline-color", "currentcolor", A);
        D(P.OutlineOffset, "outline-offset", "0", A);
        D(P.Cursor, "cursor", "auto", I);
        D(P.PointerEvents, "pointer-events", "auto", I);
        D(P.UserSelect, "user-select", "auto", I);   // [dom-text] inherited, as in Blink (#ml-screen { user-select: none } reaches its descendants)
        D(P.ImageRendering, "image-rendering", "auto", I);
        D(P.ObjectFit, "object-fit", "fill", L);
        D(P.ObjectPosition, "object-position", "50% 50%", A);
        D(P.Content, "content", "normal", L);
        D(P.TransitionProperty, "transition-property", "all", N);
        D(P.TransitionDuration, "transition-duration", "0s", N);
        D(P.TransitionTimingFunction, "transition-timing-function", "ease", N);
        D(P.TransitionDelay, "transition-delay", "0s", N);
        D(P.AnimationName, "animation-name", "none", N);
        D(P.AnimationDuration, "animation-duration", "0s", N);
        D(P.AnimationTimingFunction, "animation-timing-function", "ease", N);
        D(P.AnimationDelay, "animation-delay", "0s", N);
        D(P.AnimationIterationCount, "animation-iteration-count", "1", N);
        D(P.AnimationDirection, "animation-direction", "normal", N);
        D(P.AnimationFillMode, "animation-fill-mode", "none", N);
        D(P.AnimationPlayState, "animation-play-state", "running", N);
        D(P.Appearance, "appearance", "none", L);
        D(P.ScrollbarWidth, "scrollbar-width", "auto", L);
        D(P.ScrollbarColor, "scrollbar-color", "auto", I);
        D(P.CaretColor, "caret-color", "auto", I);
        D(P.AccentColor, "accent-color", "auto", I);
        D(P.WillChange, "will-change", "auto", N);
        D(P.Resize, "resize", "none", N);

        D(P.FontFamily, "font-family", "Times", I | L);
        D(P.FontSize, "font-size", "medium", I | L | A);
        D(P.FontWeight, "font-weight", "normal", I | L | A);
        D(P.FontStyle, "font-style", "normal", I | L);
        D(P.FontVariantCaps, "font-variant-caps", "normal", I | L);
        D(P.FontVariantNumeric, "font-variant-numeric", "normal", I | L);
        D(P.FontFeatureSettings, "font-feature-settings", "normal", I | L);
        D(P.FontKerning, "font-kerning", "auto", I | L);
        D(P.FontStretch, "font-stretch", "normal", I | L);
        D(P.LineHeight, "line-height", "normal", I | L | A);
        D(P.LetterSpacing, "letter-spacing", "normal", I | L | A);
        D(P.WordSpacing, "word-spacing", "normal", I | L | A);
        D(P.TextAlign, "text-align", "start", I | L);
        D(P.TextIndent, "text-indent", "0", I | L | A);
        D(P.TextTransform, "text-transform", "none", I | L);
        D(P.WhiteSpace, "white-space", "normal", I | L);
        D(P.WordBreak, "word-break", "normal", I | L);
        D(P.OverflowWrap, "overflow-wrap", "normal", I | L);
        D(P.TextWrap, "text-wrap", "wrap", I | L);
        D(P.TextDecorationLine, "text-decoration-line", "none", N);
        D(P.TextDecorationColor, "text-decoration-color", "currentcolor", A);
        D(P.TextDecorationStyle, "text-decoration-style", "solid", N);
        D(P.TextDecorationThickness, "text-decoration-thickness", "auto", N);
        D(P.TextUnderlineOffset, "text-underline-offset", "auto", I);
        D(P.TextOverflow, "text-overflow", "clip", N);
        D(P.LineClamp, "line-clamp", "none", L);
        D(P.WebkitTextStrokeWidth, "-webkit-text-stroke-width", "0", I | A);
        D(P.WebkitTextStrokeColor, "-webkit-text-stroke-color", "currentcolor", I | A);
        D(P.WebkitTextFillColor, "-webkit-text-fill-color", "currentcolor", I | A);   // [dom-text]
        D(P.TabSize, "tab-size", "8", I | L);
        D(P.Hyphens, "hyphens", "manual", I | L);
        D(P.TextRendering, "text-rendering", "auto", I);
        D(P.FontSmoothing, "font-smoothing", "auto", I);

        D(P.Fill, "fill", "black", I);
        D(P.FillOpacity, "fill-opacity", "1", I);
        D(P.FillRule, "fill-rule", "nonzero", I);
        D(P.Stroke, "stroke", "none", I);
        D(P.StrokeWidth, "stroke-width", "1px", I);
        D(P.StrokeOpacity, "stroke-opacity", "1", I);
        D(P.StrokeDasharray, "stroke-dasharray", "none", I);
        D(P.StrokeDashoffset, "stroke-dashoffset", "0px", I);
        D(P.StrokeLinecap, "stroke-linecap", "butt", I);
        D(P.StrokeLinejoin, "stroke-linejoin", "miter", I);
        D(P.StrokeMiterlimit, "stroke-miterlimit", "4", I);
        D(P.PaintOrder, "paint-order", "normal", I);
        D(P.TransformBox, "transform-box", "view-box", N);
        D(P.TextAnchor, "text-anchor", "start", I);
        D(P.DominantBaseline, "dominant-baseline", "auto", I);
        D(P.BorderImageSource, "border-image-source", "none", N);
        D(P.BorderImageSlice, "border-image-slice", "100%", N);
        D(P.BorderImageWidth, "border-image-width", "1", N);
        D(P.BorderImageOutset, "border-image-outset", "0", N);
        D(P.BorderImageRepeat, "border-image-repeat", "stretch", N);
        D(P.MaskImage, "mask-image", "none", N);
        D(P.MaskPositionX, "mask-position-x", "0%", N);
        D(P.MaskPositionY, "mask-position-y", "0%", N);
        D(P.MaskSize, "mask-size", "auto", N);
        D(P.MaskRepeat, "mask-repeat", "repeat", N);
        D(P.MaskOrigin, "mask-origin", "border-box", N);
        D(P.MaskClip, "mask-clip", "border-box", N);
        D(P.MaskMode, "mask-mode", "match-source", N);
        D(P.MaskComposite, "mask-composite", "add", N);
        // [dom-layout]
        D(P.BorderCollapse, "border-collapse", "separate", I | L);
        D(P.BorderSpacing, "border-spacing", "0px 0px", I | L);
        D(P.CaptionSide, "caption-side", "top", I | L);
        D(P.EmptyCells, "empty-cells", "show", I);
        D(P.ColumnCount, "column-count", "auto", L);
        D(P.ColumnWidth, "column-width", "auto", L);
        D(P.ColumnSpan, "column-span", "none", L);
        D(P.ColumnFill, "column-fill", "balance", L);
        D(P.ColumnRuleWidth, "column-rule-width", "medium", N);
        D(P.ColumnRuleStyle, "column-rule-style", "none", N);
        D(P.ColumnRuleColor, "column-rule-color", "currentcolor", N);
        D(P.BreakInside, "break-inside", "auto", L);
        D(P.ContainerType, "container-type", "normal", L);
        D(P.ContainerName, "container-name", "none", N);
        D(P.WritingMode, "writing-mode", "horizontal-tb", I | L);
        D(P.CounterReset, "counter-reset", "none", N);
        D(P.CounterIncrement, "counter-increment", "none", N);
        D(P.CounterSet, "counter-set", "none", N);
        D(P.ListStylePosition, "list-style-position", "outside", I | L);
        D(P.BoxDecorationBreak, "box-decoration-break", "slice", L);
        D(P.WebkitBoxOrient, "-webkit-box-orient", "horizontal", L);
        D(P.Contain, "contain", "none", L);   // [scroll]

        foreach (var d in Defs)
        if (d != null)
            _byName[d.Name] = d.Id;

        // shorthands → longhands
        SH("margin", P.MarginTop, P.MarginRight, P.MarginBottom, P.MarginLeft);
        SH("padding", P.PaddingTop, P.PaddingRight, P.PaddingBottom, P.PaddingLeft);
        SH("inset", P.Top, P.Right, P.Bottom, P.Left);
        SH("border-width", P.BorderTopWidth, P.BorderRightWidth, P.BorderBottomWidth, P.BorderLeftWidth);
        SH("border-style", P.BorderTopStyle, P.BorderRightStyle, P.BorderBottomStyle, P.BorderLeftStyle);
        SH("border-color", P.BorderTopColor, P.BorderRightColor, P.BorderBottomColor, P.BorderLeftColor);
        SH("border-top", P.BorderTopWidth, P.BorderTopStyle, P.BorderTopColor);
        SH("border-right", P.BorderRightWidth, P.BorderRightStyle, P.BorderRightColor);
        SH("border-bottom", P.BorderBottomWidth, P.BorderBottomStyle, P.BorderBottomColor);
        SH("border-left", P.BorderLeftWidth, P.BorderLeftStyle, P.BorderLeftColor);
        SH("border", P.BorderTopWidth, P.BorderRightWidth, P.BorderBottomWidth, P.BorderLeftWidth, P.BorderTopStyle, P.BorderRightStyle,
            P.BorderBottomStyle, P.BorderLeftStyle, P.BorderTopColor, P.BorderRightColor, P.BorderBottomColor, P.BorderLeftColor);
        SH("border-radius", P.BorderTopLeftRadius, P.BorderTopRightRadius, P.BorderBottomRightRadius, P.BorderBottomLeftRadius);
        SH("outline", P.OutlineColor, P.OutlineStyle, P.OutlineWidth);
        SH("background", P.BackgroundImage, P.BackgroundPositionX, P.BackgroundPositionY, P.BackgroundSize, P.BackgroundRepeat,
            P.BackgroundAttachment, P.BackgroundOrigin, P.BackgroundClip, P.BackgroundColor);
        SH("background-position", P.BackgroundPositionX, P.BackgroundPositionY);
        SH("font", P.FontStyle, P.FontVariantCaps, P.FontWeight, P.FontStretch, P.FontSize, P.LineHeight, P.FontFamily);
        SH("flex", P.FlexGrow, P.FlexShrink, P.FlexBasis);
        SH("flex-flow", P.FlexDirection, P.FlexWrap);
        SH("gap", P.RowGap, P.ColumnGap);
        SH("overflow", P.OverflowX, P.OverflowY);
        SH("grid-column", P.GridColumnStart, P.GridColumnEnd);
        SH("grid-row", P.GridRowStart, P.GridRowEnd);
        SH("grid-area", P.GridRowStart, P.GridColumnStart, P.GridRowEnd, P.GridColumnEnd);
        SH("grid-template", P.GridTemplateRows, P.GridTemplateColumns);
        SH("place-items", P.AlignItems, P.JustifyItems);
        SH("place-content", P.AlignContent, P.JustifyContent);
        SH("place-self", P.AlignSelf, P.JustifySelf);
        SH("transition", P.TransitionProperty, P.TransitionDuration, P.TransitionTimingFunction, P.TransitionDelay);
        SH("animation", P.AnimationName, P.AnimationDuration, P.AnimationTimingFunction, P.AnimationDelay, P.AnimationIterationCount,
            P.AnimationDirection, P.AnimationFillMode, P.AnimationPlayState);
        SH("text-decoration", P.TextDecorationLine, P.TextDecorationStyle, P.TextDecorationColor, P.TextDecorationThickness);
        SH("-webkit-text-stroke", P.WebkitTextStrokeWidth, P.WebkitTextStrokeColor);
        SH("list-style", P.ListStyleType, P.ListStylePosition);
        SH("columns", P.ColumnWidth, P.ColumnCount);
        SH("column-rule", P.ColumnRuleWidth, P.ColumnRuleStyle, P.ColumnRuleColor);
        SH("container", P.ContainerName, P.ContainerType);
        SH("font-variant", P.FontVariantCaps, P.FontVariantNumeric);
        SH("border-image", P.BorderImageSource, P.BorderImageSlice, P.BorderImageWidth, P.BorderImageOutset, P.BorderImageRepeat);
        SH("mask", P.MaskImage, P.MaskPositionX, P.MaskPositionY, P.MaskSize, P.MaskRepeat, P.MaskOrigin, P.MaskClip, P.MaskMode, P.MaskComposite);
        SH("mask-position", P.MaskPositionX, P.MaskPositionY);
    }

    private static void SH(string name, params P[] longhands) => Shorthands[name] = longhands;

    /// <summary>Canonical property name for a CSS name (aliases resolved); "" for properties that are accepted and ignored.</summary>
    public static string Canonical(string name)
    {
        if (name.StartsWith("--"))
            return name;
        var lower = name.ToLowerInvariant();
        return Aliases.TryGetValue(lower, out var a) ? a : lower;
    }

    public static bool TryGet(string name, out P id) => _byName.TryGetValue(name, out id);
    public static PropDef Def(P id) => Defs[(int)id];
    public static string NameOf(P id) => Defs[(int)id].Name;
    public static bool IsKnown(string canonical) => _byName.ContainsKey(canonical) || Shorthands.ContainsKey(canonical);

    /// <summary>camelCase JS name → CSS name (<c>backgroundColor</c> → <c>background-color</c>, <c>webkitTransform</c> →
    /// <c>-webkit-transform</c>, <c>cssFloat</c> → <c>float</c>).</summary>
    public static string FromCamel(string camel)
    {
        if (camel == "cssFloat")
            return "float";
        var sb = new System.Text.StringBuilder(camel.Length + 4);
        if (camel.StartsWith("webkit") && camel.Length > 6 && char.IsUpper(camel[6]))
            sb.Append('-');
        foreach (var c in camel)
        {
            if (char.IsUpper(c))
            {
                sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
                sb.Append(c);
        }
        return sb.ToString();
    }
}

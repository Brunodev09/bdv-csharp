using System.Globalization;

namespace BdvEngine.Dom.Css;

/// <summary>One background layer (computed).</summary>
internal sealed class BgLayer
{
    public object? Image;            // UrlImage / Gradient (with colours resolved) / null
    public Len PosX = Len.Percent(0), PosY = Len.Percent(0);
    public Len SizeX = Len.Auto, SizeY = Len.Auto;
    public byte SizeKeyword;         // 0 explicit/auto, 1 cover, 2 contain
    public BgRepeat RepeatX = BgRepeat.Repeat, RepeatY = BgRepeat.Repeat;
    public BgBox Clip = BgBox.BorderBox, Origin = BgBox.PaddingBox;
}

internal sealed class TransitionDef
{
    public string Property = "all";
    public float DurationMs, DelayMs;
    public Timing Timing = Timing.Ease;
}

internal sealed class AnimationDef
{
    public string Name = "none";
    public float DurationMs, DelayMs;
    public Timing Timing = Timing.Ease;
    public float Iterations = 1;      // +inf = infinite
    public string Direction = "normal", FillMode = "none";
    public bool Paused;
}

/// <summary>SVG paint properties (inherited as one shared object; copy-on-write). Values are kept as their computed text,
/// interpreted by the SVG rasteriser (currentColor resolves there against the element's colour).</summary>
internal sealed class SvgPaint
{
    public static readonly SvgPaint Initial = new();
    public string Fill = "black", FillOpacity = "1", FillRule = "nonzero", Stroke = "none", StrokeWidth = "1", StrokeOpacity = "1",
        StrokeDasharray = "none", StrokeDashoffset = "0", StrokeLinecap = "butt", StrokeLinejoin = "miter", StrokeMiterlimit = "4", PaintOrder = "normal";

    public static readonly P[] Props = { P.Fill, P.FillOpacity, P.FillRule, P.Stroke, P.StrokeWidth, P.StrokeOpacity, P.StrokeDasharray,
        P.StrokeDashoffset, P.StrokeLinecap, P.StrokeLinejoin, P.StrokeMiterlimit, P.PaintOrder };
    public static int Bit(P id) => 1 << Array.IndexOf(Props, id);

    public string Get(P id) => id switch
    {
        P.Fill => Fill,
        P.FillOpacity => FillOpacity,
        P.FillRule => FillRule,
        P.Stroke => Stroke,
        P.StrokeWidth => StrokeWidth,
        P.StrokeOpacity => StrokeOpacity,
        P.StrokeDasharray => StrokeDasharray,
        P.StrokeDashoffset => StrokeDashoffset,
        P.StrokeLinecap => StrokeLinecap,
        P.StrokeLinejoin => StrokeLinejoin,
        P.StrokeMiterlimit => StrokeMiterlimit,
        _ => PaintOrder,
    };
    public SvgPaint With(P id, string v)
    {
        if (Get(id) == v)
            return this;
        var c = (SvgPaint)MemberwiseClone();
        switch (id)
        {
            case P.Fill:
                c.Fill = v;
                break;
            case P.FillOpacity:
                c.FillOpacity = v;
                break;
            case P.FillRule:
                c.FillRule = v;
                break;
            case P.Stroke:
                c.Stroke = v;
                break;
            case P.StrokeWidth:
                c.StrokeWidth = v;
                break;
            case P.StrokeOpacity:
                c.StrokeOpacity = v;
                break;
            case P.StrokeDasharray:
                c.StrokeDasharray = v;
                break;
            case P.StrokeDashoffset:
                c.StrokeDashoffset = v;
                break;
            case P.StrokeLinecap:
                c.StrokeLinecap = v;
                break;
            case P.StrokeLinejoin:
                c.StrokeLinejoin = v;
                break;
            case P.StrokeMiterlimit:
                c.StrokeMiterlimit = v;
                break;
            default:
                c.PaintOrder = v;
                break;
        }
        return c;
    }
}

/// <summary>Computed <c>border-image</c>: source image, slices (numbers = image px, or percentages), fill, widths
/// (lengths, numbers = multiples of border-width, or auto), outsets, repeat per axis.</summary>
internal sealed class BorderImageDef
{
    public object? Source;                          // UrlImage / Gradient / null
    public readonly float[] Slice = { 100, 100, 100, 100 };
    public readonly bool[] SlicePct = { true, true, true, true };
    public bool Fill;
    public readonly Len[] Width = { Len.Pixels(1), Len.Pixels(1), Len.Pixels(1), Len.Pixels(1) };
    public readonly bool[] WidthIsNumber = { true, true, true, true };
    public readonly bool[] WidthAuto = new bool[4];
    public readonly Len[] Outset = { Len.Zero, Len.Zero, Len.Zero, Len.Zero };
    public readonly bool[] OutsetIsNumber = new bool[4];
    public BgRepeat RepeatX = BgRepeat.NoRepeat, RepeatY = BgRepeat.NoRepeat;   // NoRepeat = stretch
    public BorderImageDef Clone()
    {
        var c = new BorderImageDef { Source = Source, Fill = Fill, RepeatX = RepeatX, RepeatY = RepeatY };
        Array.Copy(Slice, c.Slice, 4);
        Array.Copy(SlicePct, c.SlicePct, 4);
        Array.Copy(Width, c.Width, 4);
        Array.Copy(WidthIsNumber, c.WidthIsNumber, 4);
        Array.Copy(WidthAuto, c.WidthAuto, 4);
        Array.Copy(Outset, c.Outset, 4);
        Array.Copy(OutsetIsNumber, c.OutsetIsNumber, 4);
        return c;
    }
}

/// <summary>Generated content of ::before / ::after (computed).</summary>
internal sealed class ContentValue
{
    public bool None;                // content: none / normal on a pseudo element → no box
    public List<object> Parts = new();   // string | ("attr", name) | CssImage
}

/// <summary>The computed style of an element (or pseudo-element). Inherited fields are copied from the parent.</summary>
internal sealed class ComputedStyle
{
    // ── box & layout ──
    public Display Display = Display.Inline, OriginalDisplay = Display.Inline;
    public Position Position;
    public Len Top = Len.Auto, Right = Len.Auto, Bottom = Len.Auto, Left = Len.Auto;
    public Len Width = Len.Auto, Height = Len.Auto, MinWidth = Len.Auto, MinHeight = Len.Auto, MaxWidth = Len.None, MaxHeight = Len.None;
    public Len MarginTop = Len.Zero, MarginRight = Len.Zero, MarginBottom = Len.Zero, MarginLeft = Len.Zero;
    public Len PaddingTop = Len.Zero, PaddingRight = Len.Zero, PaddingBottom = Len.Zero, PaddingLeft = Len.Zero;
    public float BorderTopWidth, BorderRightWidth, BorderBottomWidth, BorderLeftWidth;
    public BorderStyle BorderTopStyle, BorderRightStyle, BorderBottomStyle, BorderLeftStyle;
    public CColor BorderTopColor = CColor.CurrentColor, BorderRightColor = CColor.CurrentColor, BorderBottomColor = CColor.CurrentColor, BorderLeftColor = CColor.CurrentColor;
    public Len RadiusTLx = Len.Zero, RadiusTLy = Len.Zero, RadiusTRx = Len.Zero, RadiusTRy = Len.Zero,
               RadiusBRx = Len.Zero, RadiusBRy = Len.Zero, RadiusBLx = Len.Zero, RadiusBLy = Len.Zero;
    public BoxSizing BoxSizing;
    public Float Float;
    public Overflow OverflowX, OverflowY;
    public int? ZIndex;
    public Visibility Visibility;                                         // inherited
    public float Opacity = 1;
    public FlexDirection FlexDirection;
    public FlexWrap FlexWrap;
    public Align JustifyContent = Align.Normal, AlignItems = Align.Normal, AlignSelf = Align.Auto, AlignContent = Align.Normal,
                 JustifyItems = Align.Legacy, JustifySelf = Align.Auto;
    public float FlexGrow, FlexShrink = 1;
    public Len FlexBasis = Len.Auto;
    public int Order;
    public Len RowGap = Len.Normal, ColumnGap = Len.Normal;
    public TrackList? GridTemplateColumns, GridTemplateRows;
    public List<TrackSize> GridAutoColumns = new() { TrackSize.AutoTrack }, GridAutoRows = new() { TrackSize.AutoTrack };
    public GridAutoFlow GridAutoFlow;
    public GridLine GridColumnStart, GridColumnEnd, GridRowStart, GridRowEnd;
    public VAlign VerticalAlign;
    public Len VerticalAlignLen = Len.Zero;
    public float AspectRatio;                                             // 0 = auto
    public bool AspectRatioAuto = true;
    public Isolation Isolation;
    public string MixBlendMode = "normal";
    public bool Rtl;                                                      // inherited
    public string ListStyleType = "disc";                                 // inherited

    // ── [dom-layout] tables, floats, multi-column, container queries, writing modes, lists, counters ──
    public bool BorderCollapse;                                           // inherited (collapse)
    public float BorderSpacingH, BorderSpacingV;                          // inherited
    public bool CaptionBottom;                                            // inherited (caption-side: bottom)
    public bool EmptyCellsHide;                                           // inherited (empty-cells: hide)
    public bool TableLayoutFixed;                                         // table-layout: fixed
    public Clear Clear;
    public int ColumnCount;                                               // 0 = auto
    public Len ColumnWidth = Len.Auto;
    public bool ColumnSpanAll, ColumnFillAuto;
    public float ColumnRuleWidth = 3;
    public BorderStyle ColumnRuleStyle;
    public CColor ColumnRuleColor = CColor.CurrentColor;
    public bool BreakInsideAvoid;
    public byte ContainerType;                                            // 0 normal, 1 inline-size, 2 size
    public byte Contain;                                                  // [scroll] contain: Ct* bits
    public const byte CtSize = 1, CtInlineSize = 2, CtLayout = 4, CtStyle = 8, CtPaint = 16;
    public string[]? ContainerNames;
    public byte WritingMode;                                              // inherited: 0 horizontal-tb, 1 vertical-rl, 2 vertical-lr
    public (string name, int value)[]? CounterReset, CounterIncrement, CounterSet;
    public bool ListStyleInside;                                          // inherited
    public bool BoxDecorationClone;
    public bool WebkitBoxVertical;                                        // -webkit-box-orient: vertical / block-axis
    /// <summary>[dom-layout] display: -webkit-box (laid out as flex, or as a line-clamped block when vertical + line-clamp).</summary>
    public bool WebkitBox;
    public bool IsMulticol => (ColumnCount > 0 || !ColumnWidth.IsAuto) && Display is Display.Block or Display.InlineBlock or Display.FlowRoot or Display.ListItem or Display.TableCell or Display.TableCaption;

    // ── paint ──
    public CColor Color = CColor.Black;                                   // inherited
    public CColor BackgroundColor = CColor.Transparent;
    public BgLayer[] Background = Array.Empty<BgLayer>();
    /// <summary>[mask] mask-image layers (the background layer model; origin / clip default to the border box).</summary>
    public BgLayer[] Mask = Array.Empty<BgLayer>();
    /// <summary>[mask] Some mask layer has an image: the element is masked (a stacking context, composited as a layer).</summary>
    public bool HasMask
    {
        get
        {
            foreach (var l in Mask)
            if (l.Image != null)
                return true;
            return false;
        }
    }
    public Shadow[] BoxShadow = Array.Empty<Shadow>();
    public Shadow[] TextShadow = Array.Empty<Shadow>();                   // inherited
    public TfFn[] Transform = Array.Empty<TfFn>();
    public Len TransformOriginX = Len.Percent(50), TransformOriginY = Len.Percent(50);
    public TfFn[] IndividualTransforms = Array.Empty<TfFn>();             // translate / rotate / scale properties
    public FilterFn[] Filter = Array.Empty<FilterFn>();
    /// <summary>[backdrop] backdrop-filter: what is painted behind the element (within its backdrop root), filtered, under its
    /// background (blur + colour-matrix functions; drop-shadow / url() ignored).</summary>
    public FilterFn[] BackdropFilter = Array.Empty<FilterFn>();
    public ClipShape? ClipPath;
    public float OutlineWidth;
    public BorderStyle OutlineStyle;
    public CColor OutlineColor = CColor.CurrentColor;
    public float OutlineOffset;
    public string Cursor = "auto";                                        // inherited
    public PointerEvents PointerEvents;                                   // inherited
    public UserSelect UserSelect;
    public ImageRendering ImageRendering;                                 // inherited
    public ObjectFit ObjectFit;
    public Len ObjectPositionX = Len.Percent(50), ObjectPositionY = Len.Percent(50);
    public ContentValue? Content;                                         // null = normal
    public TransitionDef[] Transitions = Array.Empty<TransitionDef>();
    public AnimationDef[] Animations = Array.Empty<AnimationDef>();
    public Appearance Appearance;
    public ScrollbarWidth ScrollbarWidth;
    public float ScrollbarWidthPx = -1;
    public CColor? ScrollbarThumb, ScrollbarTrack;                        // inherited
    public CColor? CaretColor, AccentColor;                               // inherited

    // ── text (inherited unless noted) ──
    public string[] FontFamily = { "Times" };
    public float FontSize = 16;
    public int FontWeight = 400;
    public FontStyle FontStyle;
    public bool SmallCaps;
    /// <summary>[small-caps] font-variant-caps: all-small-caps / all-petite-caps (uppercase letters shrink too).</summary>
    public bool AllSmallCaps;
    /// <summary>Caps mode for <see cref="Typography.TextShaper.Shape"/>: 0 normal, 1 small-caps, 2 all-small-caps.</summary>
    public int CapsMode => !SmallCaps ? 0 : AllSmallCaps ? 2 : 1;
    public bool TabularNums;
    /// <summary>[smoothing] -webkit-font-smoothing: antialiased / grayscale / none (-moz-osx-font-smoothing: grayscale):
    /// plain grayscale coverage, without CoreText's font smoothing (which thickens glyphs: Chrome's default on macOS).</summary>
    public bool FontSmoothingAA;
    public bool KerningNone;
    public bool WillChangeTransform;        // will-change names transform / scale / rotate / translate
    public float LineHeight = -1;           // < 0: normal
    public float LineHeightNumber = -1;     // ≥ 0: unitless number (inherits as a number)
    public float LetterSpacing, WordSpacing;
    public TextAlign TextAlign;
    public Len TextIndent = Len.Zero;
    public TextTransform TextTransform;
    public WhiteSpace WhiteSpace;
    public WordBreak WordBreak;
    public OverflowWrap OverflowWrap;
    public bool BalancesLines;       // text-wrap: balance (the other values of text-wrap are not known)
    public TextDeco TextDecorationLine;                                   // not inherited (decorations propagate in layout)
    public CColor TextDecorationColor = CColor.CurrentColor;
    public BorderStyle TextDecorationStyle = BorderStyle.Solid;
    public float TextDecorationThickness = -1;
    /// <summary>[dom-text] text-decoration-style: wavy (TextDecorationStyle stays Solid).</summary>
    public bool TextDecorationWavy;
    /// <summary>[dom-text] text-underline-offset (px; NaN = auto). Inherited.</summary>
    public float TextUnderlineOffset = float.NaN;
    /// <summary>[dom-text] -webkit-text-fill-color (currentcolor = the colour). Inherited.</summary>
    public CColor TextFillColor = CColor.CurrentColor;
    public TextOverflow TextOverflow;                                     // not inherited
    public int LineClamp;                                                 // not inherited, 0 = none
    public float TextStrokeWidth;
    public CColor TextStrokeColor = CColor.CurrentColor;
    public float TabSize = 8;

    // ── SVG paint (inherited) + which of its properties this element declares itself (CSS beats SVG presentation
    //    attributes only for those) ──
    public SvgPaint Svg = SvgPaint.Initial;
    public int SvgOwn;
    public string TransformBox = "view-box";
    /// <summary>SVG text: <c>text-anchor</c> (start / middle / end) and <c>dominant-baseline</c> (inherited keywords).</summary>
    public string TextAnchor = "start", DominantBaseline = "auto";

    // ── border-image (null = none) ──
    public BorderImageDef? BorderImage;

    // ── custom properties (inherited, shared with the parent when unchanged) ──
    public CustomProps? Custom;

    /// <summary>Animated / transitioned values override the cascade (set by Animations).</summary>
    public bool Animated;

    // resolved font cache (layout): valid while the font properties are the ones it was resolved for
    internal Typography.FontInfo? _fontCache;
    internal int _fontCacheVersion;
    internal string[]? _fontKeyFamily;
    internal float _fontKeySize;
    internal int _fontKeyWeight;
    internal FontStyle _fontKeyStyle;

    public ComputedStyle Clone() => (ComputedStyle)MemberwiseClone();

    /// <summary>Copy the inherited properties from <paramref name="p"/>.</summary>
    public void InheritFrom(ComputedStyle p)
    {
        Visibility = p.Visibility;
        Rtl = p.Rtl;
        ListStyleType = p.ListStyleType;
        BorderCollapse = p.BorderCollapse;
        BorderSpacingH = p.BorderSpacingH;
        BorderSpacingV = p.BorderSpacingV;
        CaptionBottom = p.CaptionBottom;
        EmptyCellsHide = p.EmptyCellsHide;
        WritingMode = p.WritingMode;
        ListStyleInside = p.ListStyleInside;
        Color = p.Color;
        TextShadow = p.TextShadow;
        Cursor = p.Cursor;
        PointerEvents = p.PointerEvents;
        ImageRendering = p.ImageRendering;
        UserSelect = p.UserSelect;
        ScrollbarThumb = p.ScrollbarThumb;
        ScrollbarTrack = p.ScrollbarTrack;
        CaretColor = p.CaretColor;
        AccentColor = p.AccentColor;
        FontFamily = p.FontFamily;
        FontSize = p.FontSize;
        FontWeight = p.FontWeight;
        FontStyle = p.FontStyle;
        SmallCaps = p.SmallCaps;
        AllSmallCaps = p.AllSmallCaps;
        TabularNums = p.TabularNums;
        KerningNone = p.KerningNone;
        FontSmoothingAA = p.FontSmoothingAA;
        LineHeightNumber = p.LineHeightNumber;
        LineHeight = p.LineHeightNumber >= 0 ? -2 : p.LineHeight;   // -2: recompute from the number with this element's font size
        LetterSpacing = p.LetterSpacing;
        WordSpacing = p.WordSpacing;
        TextAlign = p.TextAlign;
        TextIndent = p.TextIndent;
        TextTransform = p.TextTransform;
        WhiteSpace = p.WhiteSpace;
        WordBreak = p.WordBreak;
        OverflowWrap = p.OverflowWrap;
        BalancesLines = p.BalancesLines;
        TextStrokeWidth = p.TextStrokeWidth;
        TextStrokeColor = p.TextStrokeColor;
        TabSize = p.TabSize;
        TextFillColor = p.TextFillColor;
        TextUnderlineOffset = p.TextUnderlineOffset;
        Svg = p.Svg;
        TextAnchor = p.TextAnchor;
        DominantBaseline = p.DominantBaseline;
        Custom = p.Custom;
    }

    // ── derived helpers used by layout / paint ──

    public bool IsPositioned => Position != Position.Static;
    public bool IsAbsOrFixed => Position is Position.Absolute or Position.Fixed;
    public bool IsFlexContainer => Display is Display.Flex or Display.InlineFlex;
    public bool IsGridContainer => Display is Display.Grid or Display.InlineGrid;
    public bool IsInlineLevel => Display is Display.Inline or Display.InlineBlock or Display.InlineFlex or Display.InlineGrid or Display.InlineTable;
    public bool IsAtomicInline => Display is Display.InlineBlock or Display.InlineFlex or Display.InlineGrid or Display.InlineTable;
    public bool IsColumnFlex => FlexDirection is FlexDirection.Column or FlexDirection.ColumnReverse;
    public bool HasTransform => Transform.Length > 0 || IndividualTransforms.Length > 0;
    /// <summary>[dom-layout] Is it the containing block of its fixed-position descendants (transform, filter)? [scroll] Also
    /// backdrop-filter, will-change: transform and contain: layout / paint (Blink's CanContainFixedPositionObjects). Not
    /// container-type: it no longer implies layout containment (CSSWG 2024, csswg-drafts#10544; Chrome 156 measured: a fixed
    /// or absolute box inside a container-type box is placed from the viewport / the outer containing block).</summary>
    public bool ContainsFixed => HasTransform || Filter.Length > 0 || (Contain & (CtLayout | CtPaint)) != 0
        || BackdropFilter.Length > 0 || WillChangeTransform;
    /// <summary>[scroll] contain: layout / paint (strict, content): an independent formatting context and stacking context,
    /// the containing block of every positioned descendant.</summary>
    public bool ContainsLayout => (Contain & (CtLayout | CtPaint)) != 0;
    /// <summary>[scroll] contain: paint (strict, content): the content is clipped to the padding box, like overflow: clip.</summary>
    public bool ContainPaint => (Contain & CtPaint) != 0;
    /// <summary>[scroll] Size containment on the inline axis (container-type, contain: size / inline-size): sized as if empty.</summary>
    public bool InlineSizeContained => ContainerType != 0 || (Contain & (CtSize | CtInlineSize)) != 0;
    public bool ClipsX => OverflowX != Overflow.Visible;
    public bool ClipsY => OverflowY != Overflow.Visible;
    public bool IsScrollContainer => OverflowX is Overflow.Hidden or Overflow.Scroll or Overflow.Auto || OverflowY is Overflow.Hidden or Overflow.Scroll or Overflow.Auto;
    public bool HasBorderRadius => RadiusTLx.Unit != LU.Px || RadiusTLx.Px != 0 || RadiusTRx.Unit != LU.Px || RadiusTRx.Px != 0
        || RadiusBRx.Unit != LU.Px || RadiusBRx.Px != 0 || RadiusBLx.Unit != LU.Px || RadiusBLx.Px != 0;
    public bool PreservesSpaces => WhiteSpace is WhiteSpace.Pre or WhiteSpace.PreWrap or WhiteSpace.BreakSpaces;
    public bool PreservesNewlines => WhiteSpace is WhiteSpace.Pre or WhiteSpace.PreWrap or WhiteSpace.PreLine or WhiteSpace.BreakSpaces;
    public bool Wraps => WhiteSpace is not (WhiteSpace.NoWrap or WhiteSpace.Pre);

    /// <summary>Used line height in px (normal resolved by the font metrics in layout: returns -1).</summary>
    public float LineHeightPx => LineHeight >= 0 ? LineHeight : LineHeightNumber >= 0 ? LineHeightNumber * FontSize : -1;

    /// <summary>Creates a stacking context (z-index on positioned / flex / grid items, opacity, transform, filter, isolation …).</summary>
    public bool StackingContext(bool isFlexOrGridItem) =>
        (ZIndex.HasValue && (IsPositioned || isFlexOrGridItem)) || Position is Position.Fixed or Position.Sticky || Opacity < 1 || HasTransform
        || Filter.Length > 0 || ClipPath != null || Isolation == Isolation.Isolate || MixBlendMode != "normal" || HasMask || BackdropFilter.Length > 0
        // (not container-type: no layout containment, so no stacking context — a z-index: 40 menu in a container-type header
        //  stacks against the page, above a z-index: 30 fixed backdrop, like Chrome; Pinebank's More menu was unclickable)
        || (Contain & (CtLayout | CtPaint)) != 0;   // [scroll] contain: layout / paint
}

/// <summary>Custom properties: own declarations over the parent's map (shared when the element declares none).</summary>
internal sealed class CustomProps
{
    public readonly CustomProps? Parent;
    public readonly Dictionary<string, string> Own;
    public CustomProps(CustomProps? parent, Dictionary<string, string> own)
    {
        Parent = parent;
        Own = own;
    }

    public bool TryGet(string name, out string value)
    {
        for (var c = this; c != null; c = c.Parent)
            if (c.Own.TryGetValue(name, out value!))
                return true;
        value = "";
        return false;
    }

    public IEnumerable<KeyValuePair<string, string>> All()
    {
        var seen = new HashSet<string>();
        for (var c = this; c != null; c = c.Parent)
            foreach (var kv in c.Own)
            if (seen.Add(kv.Key))
                yield return kv;
    }
}

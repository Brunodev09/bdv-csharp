namespace BdvEngine.Gui;

/// <summary>How a <see cref="Box"/> arranges its children.</summary>
public enum UiLayout : byte
{
    /// <summary>Children keep their own X/Y/anchors (the classic engine behaviour).</summary>
    Absolute,
    /// <summary>Flexbox row.</summary>
    Row,
    /// <summary>Flexbox column.</summary>
    Column,
    /// <summary>Grid: <see cref="UiStyle.Columns"/> or <see cref="UiStyle.ColumnTemplate"/>.</summary>
    Grid,
    /// <summary>Every child fills the content box (layers stacked on each other).</summary>
    Stack,
    /// <summary>CSS normal flow: block children stack vertically at full width; inline-level children
    /// (<c>display: inline-block / inline-flex / inline</c>) flow in lines that wrap, aligned by
    /// <c>vertical-align</c> and <c>text-align</c>. Chosen automatically for a block or absolute-layout
    /// box whose in-flow children are all inline-level; <c>layout: flow</c> / <c>display: flow-root</c>
    /// force it (mixed block + inline content).</summary>
    Flow,
}

public enum Overflow : byte
{
    Visible, Hidden, Scroll
}

/// <summary>CSS <c>display</c> as far as the box's OWN participation in its parent's layout goes (the
/// layout of its children is <see cref="UiLayout"/>).</summary>
public enum UiDisplay : byte
{
    /// <summary>Block-level (the default): a flex/grid item, or a block in normal flow.</summary>
    Block,
    /// <summary><c>inline-block</c>: an atomic box that flows in lines with text and wraps.</summary>
    InlineBlock,
    /// <summary><c>inline-flex</c>: like inline-block, its children laid out as a flex row/column.</summary>
    InlineFlex,
    /// <summary><c>inline</c>: a text run that breaks across lines with its neighbours.</summary>
    Inline,
    /// <summary><c>none</c>: not laid out, drawn or hit-tested (the element keeps <see cref="Element.Visible"/>).</summary>
    None,
}

/// <summary>CSS <c>vertical-align</c> of an inline-level box inside its line.</summary>
public enum InlineAlign : byte
{
    Baseline, Middle, Top, Bottom, TextTop, TextBottom
}

/// <summary>How a scrolling box shows its scrollbar (<c>-ui-scrollbar</c>).</summary>
public enum ScrollbarMode : byte
{
    /// <summary>Shown while the content overflows (the default).</summary>
    Auto,
    /// <summary>Overlay that appears while scrolling (or hovering the bar) and fades out after
    /// <c>-ui-scrollbar-fade</c> seconds — macOS style.</summary>
    Overlay,
    /// <summary>Track always drawn, thumb when the content overflows.</summary>
    Always,
    /// <summary>Never drawn (wheel and drag-to-scroll still work).</summary>
    None,
}

/// <summary>How a background image fills the box (CSS <c>background-size</c>).</summary>
public enum ImageFit : byte
{
    Stretch,
    /// <summary>Whole image visible, aspect kept, letterboxed.</summary>
    Contain,
    /// <summary>Box fully covered, aspect kept, overflow cropped.</summary>
    Cover,
    /// <summary>Natural pixel size, centred.</summary>
    Center,
    /// <summary>Nine-slice with <see cref="UiStyle.ImageSlice"/> insets.</summary>
    NineSlice,
}

/// <summary>
/// A CSS-like bag of style properties. Every field is optional (null = "not set here"), so styles
/// layer exactly like CSS rules: theme class rules → the element's own <see cref="Box.Style"/> →
/// state rules (<see cref="Hover"/>, <see cref="Active"/>, <see cref="Focus"/>,
/// <see cref="Disabled"/>, <see cref="Selected"/>, <see cref="DropOk"/>, <see cref="DropBad"/>).
/// Text properties inherit from the parent box, as in CSS.
/// <code>
/// var panel = new UiStyle
/// {
///     Background = Paint.Linear(180, UiColor.Parse("#241b14"), UiColor.Parse("#0f0b08")),
///     BorderWidth = 1, BorderColor = UiColor.Parse("#8a6a3a"), Radius = 6,
///     Shadows = new[] { new Shadow(0, 10, 30, new Color(0, 0, 0, 170)), Shadow.Inner(UiColor.Parse("#c9a14a33"), 18) },
///     Padding = 14, Gap = 8, Layout = UiLayout.Column,
///     Hover = new UiStyle { BorderColor = UiColor.Parse("#e0c070") },
/// };
/// // or the same thing as CSS:
/// var same = UiStyle.Css("background: linear-gradient(180deg,#241b14,#0f0b08); border: 1px solid #8a6a3a; border-radius: 6px; ...");
/// </code>
/// </summary>
public sealed class UiStyle
{
    // ── layout ──
    public UiLayout? Layout;
    public Sizing? Width, Height;
    public float? MinWidth, MaxWidth, MinHeight, MaxHeight;
    /// <summary>[wyrdmark-fp-ui] A percentage <c>max-height</c> (<c>50%</c>, <c>calc(100% - 200px)</c>: Percent with the calc offset) of the
    /// containing block's height; <see cref="Sizing.Auto"/> = a later px / none cleared it. Used only with
    /// <see cref="UiStyleSheet.CssPercentMinMax"/> (then it wins over <see cref="MaxHeight"/>).</summary>
    public Sizing? MaxHeightPct;
    public Insets? Padding, Margin;
    public float? Gap, RowGap;
    public FlexJustify? Justify;
    public FlexAlign? AlignItems;
    /// <summary>Cross-axis alignment of THIS box inside a flex parent (overrides the parent's AlignItems).</summary>
    public FlexAlign? AlignSelf;
    /// <summary>Flex-wrap for Row/Column layouts.</summary>
    public bool? FlexWrap;
    /// <summary>CSS <c>flex-grow</c>: share of the parent's leftover main-axis space.</summary>
    public float? Grow;
    /// <summary>CSS <c>flex-shrink</c> (default 1 for auto-sized boxes, 0 for fixed ones).</summary>
    public float? Shrink;
    public int? Columns;
    public Sizing[]? ColumnTemplate;
    public float? RowHeight;
    /// <summary>Taken out of the parent's flow; positioned by X/Y/anchors against the parent rect.</summary>
    public bool? Absolute;
    /// <summary>[wyrdmark-integ-ui] CSS box-sizing: true = border-box, false = content-box, null = not set (honoured only with
    /// UiStyleSheet.CssBoxSizing).</summary>
    public bool? BorderBox;
    /// <summary>CSS <c>position: relative</c>: <see cref="Left"/>/<see cref="Top"/>/… shift the box (and its
    /// subtree) without affecting layout.</summary>
    public bool? Relative
    {
        get => _x?.Relative; set => X.Relative = value;
    }
    /// <summary>CSS insets for positioned boxes (px or %). Absolute boxes are placed against the parent's
    /// padding box (left+right / top+bottom stretch); relative boxes are offset.</summary>
    public Sizing? Left
    {
        get => _x?.Left; set => X.Left = value;
    }
    public Sizing? Top
    {
        get => _x?.Top; set => X.Top = value;
    }
    public Sizing? Right
    {
        get => _x?.Right; set => X.Right = value;
    }
    public Sizing? Bottom
    {
        get => _x?.Bottom; set => X.Bottom = value;
    }
    public Overflow? Overflow;
    /// <summary>CSS <c>display</c>: block (default) / inline-block / inline-flex / inline / none.</summary>
    public UiDisplay? Display
    {
        get => _x?.Display; set => X.Display = value;
    }
    /// <summary>[malleus-glue] <c>display: list-item</c>: a block box with a <c>::marker</c> (list-style-type).</summary>
    public bool? ListItem
    {
        get => _x?.ListItem; set => X.ListItem = value;
    }
    /// <summary>CSS <c>z-index</c> (<see cref="ZAuto"/> = auto): paint and hit-test order among siblings;
    /// a box with a z-index is a stacking context whose z-indexed descendants are ordered inside it.</summary>
    public int? ZIndex
    {
        get => _x?.ZIndex; set => X.ZIndex = value;
    }
    public const int ZAuto = int.MinValue;
    /// <summary>CSS <c>isolation: isolate</c>: a stacking context without a z-index — z-indexed descendants
    /// are ordered inside this box instead of being lifted to an outer context.</summary>
    public bool? Isolate
    {
        get => _x?.Isolate; set => X.Isolate = value;
    }
    /// <summary>Auto margins (bit 1 top, 2 right, 4 bottom, 8 left): flex free space / centring.</summary>
    public byte? MarginAuto
    {
        get => _x?.MarginAuto; set => X.MarginAuto = value;
    }
    /// <summary>[malleus-hud] Which sides <see cref="Padding"/> / <see cref="Margin"/> set (1 top, 2 right, 4 bottom, 8 left; null =
    /// all four): a <c>padding-bottom</c> in a later rule overrides that side only, as the CSS cascade does per longhand.</summary>
    public byte? PaddingSides
    {
        get => _x?.PadSides; set => X.PadSides = value;
    }
    /// <summary>[malleus-hud] The box is a flex container (<c>display: flex</c>), not a block container: its inline children are flex
    /// items, while a block container with mixed block and inline children lays them out in normal flow.</summary>
    public bool? FlexBox
    {
        get => _x?.FlexBox; set => X.FlexBox = value;
    }
    public byte? MarginSides
    {
        get => _x?.MarSides; set => X.MarSides = value;
    }
    /// <summary>[malleus-hud] <paramref name="o"/> over <paramref name="cur"/> on the sides <paramref name="sides"/> (null / 15 = all).</summary>
    internal static Insets MergeSides(Insets? cur, Insets o, byte? sides)
    {
        if (sides is null or 15)
            return o;
        var c = cur ?? Insets.Zero;
        byte m = sides.Value;
        return new Insets((m & 1) != 0 ? o.Top : c.Top, (m & 2) != 0 ? o.Right : c.Right, (m & 4) != 0 ? o.Bottom : c.Bottom, (m & 8) != 0 ? o.Left : c.Left);
    }
    internal static byte? UnionSides(byte? a, byte? b) => a is null || b is null ? null : (byte)(a.Value | b.Value);
    /// <summary>CSS <c>vertical-align</c> for inline-level boxes in a line.</summary>
    public InlineAlign? InlineAlign
    {
        get => _x?.InlineAlign; set => X.InlineAlign = value;
    }
    /// <summary><c>scrollbar-width</c>: px (thin = 4, auto = the toolkit's 3px bar, 0 = none).</summary>
    public float? ScrollbarWidth
    {
        get => _x?.ScrollbarWidth; set => X.ScrollbarWidth = value;
    }
    /// <summary><c>scrollbar-color: thumb track</c>.</summary>
    public Color? ScrollbarThumb
    {
        get => _x?.ScrollbarThumb; set => X.ScrollbarThumb = value;
    }
    public Color? ScrollbarTrack
    {
        get => _x?.ScrollbarTrack; set => X.ScrollbarTrack = value;
    }
    /// <summary><c>-ui-scrollbar: auto | overlay | always | none</c>.</summary>
    public ScrollbarMode? Scrollbar
    {
        get => _x?.Scrollbar; set => X.Scrollbar = value;
    }
    /// <summary><c>-ui-scrollbar-fade</c>: seconds an overlay scrollbar stays after scrolling (then fades).</summary>
    public float? ScrollbarFade
    {
        get => _x?.ScrollbarFade; set => X.ScrollbarFade = value;
    }
    /// <summary><c>-ui-scrollbar-inset: right [vertical]</c>: gap from the box's right edge and from its
    /// top/bottom to the track (default 3px 4px).</summary>
    public float? ScrollbarInsetRight
    {
        get => _x?.ScrollbarInsetRight; set => X.ScrollbarInsetRight = value;
    }
    public float? ScrollbarInsetV
    {
        get => _x?.ScrollbarInsetV; set => X.ScrollbarInsetV = value;
    }
    /// <summary><c>-ui-scrollbar-min-thumb</c>: shortest thumb (default 24px).</summary>
    public float? ScrollbarMinThumb
    {
        get => _x?.ScrollbarMinThumb; set => X.ScrollbarMinThumb = value;
    }

    /// <summary>The newer, rarely-set properties live here so applying a style that sets none of them
    /// costs one null check.</summary>
    internal sealed class Ext
    {
        public bool? Relative, Isolate, Italic;
        public Sizing? Left, Top, Right, Bottom;
        public UiDisplay? Display;
        public int? ZIndex;
        public byte? MarginAuto;
        public byte? PadSides, MarSides;   // [malleus-hud]
        public bool? FlexBox;   // [malleus-hud] display: flex / inline-flex (vs a block container laid out as a column)
        public bool? ListItem;   // [malleus-glue] display: list-item (a block that gets a ::marker)
        public InlineAlign? InlineAlign;
        public float? ScrollbarWidth, ScrollbarFade, ScrollbarInsetRight, ScrollbarInsetV, ScrollbarMinThumb;
        public Color? ScrollbarThumb, ScrollbarTrack;
        public ScrollbarMode? Scrollbar;
    }
    internal Ext? _x;
    private Ext X => _x ??= new Ext();
    /// <summary>[malleus-hud] Browser-parity properties (layered backgrounds, filter, mask, blend, transform list, transitions,
    /// animation, generated content, per-side borders …); null when none is set.</summary>
    public UiFx? Fx;
    internal UiFx FxSet => Fx ??= new UiFx();

    // ── box visuals ──
    public Paint? Background;
    public Texture? Image;
    public UvRect? ImageUv;
    public ImageFit? ImageFit;
    /// <summary>Nine-slice insets in source pixels (used when ImageFit = NineSlice).</summary>
    public Insets? ImageSlice;
    /// <summary>Nine-slice corner scale (source px → logical px).</summary>
    public float? ImageSliceScale;
    public Color? ImageTint;
    public float? BorderWidth;
    public Color? BorderColor;
    public CornerRadii? Radius;
    /// <summary>Drop shadows, glows (outer) and inner glows (Inset = true), CSS order: first is on top.</summary>
    public Shadow[]? Shadows;
    /// <summary>CSS <c>outline</c>: a second frame drawn OUTSIDE the border (<see cref="OutlineOffset"/> away).</summary>
    public float? OutlineWidth, OutlineOffset;
    public Color? OutlineColor;
    public float? Opacity;
    /// <summary>Visual scale of the box and its subtree, around its centre (CSS <c>transform: scale()</c>).</summary>
    public float? Scale;
    public float? TranslateX, TranslateY;
    /// <summary>Rotation of the box's own background/border in degrees (children don't rotate).</summary>
    public float? Rotate;
    /// <summary>Seconds over which visual properties ease when a state (hover, press...) changes.</summary>
    public float? Transition;
    /// <summary>Desaturate images inside this box (disabled items).</summary>
    public bool? Grayscale;
    /// <summary>False = the box never receives the pointer (CSS <c>pointer-events: none</c>).</summary>
    public bool? PointerEvents;

    // ── text (inherited) ──
    public string? FontFamily;
    public float? FontSize;
    public int? FontWeight;
    /// <summary>CSS <c>font-style: italic</c> (picks the italic face of the family when registered).</summary>
    public bool? Italic
    {
        get => _x?.Italic; set => X.Italic = value;
    }
    public Color? Color;
    public float? LetterSpacing;
    public float? LineHeight;
    public TextTransform? TextTransform;
    public TextAlign? TextAlign;
    public TextVAlign? VerticalAlign;
    public bool? TextWrap;
    public int? MaxLines;
    public bool? Ellipsis;
    public float? TextOutlineWidth;
    public Color? TextOutlineColor;
    public Shadow? TextShadow;
    public Shadow? TextGlow;
    public bool? Rich;

    // ── state overlays ──
    public UiStyle? Hover, Active, Focus, Disabled, Selected, DropOk, DropBad;

    /// <summary>Declarations marked <c>!important</c> (applied after inline styles).</summary>
    public UiStyle? Important;
    /// <summary>Properties set to <c>inherit</c> / <c>initial</c> (<see cref="UiProp"/> bits).</summary>
    public ulong InheritMask, InitialMask;

    /// <summary>Parse CSS declarations (<c>"padding: 8px; border: 1px solid #c9a14a"</c>) into a new style.</summary>
    public static UiStyle Css(string declarations)
    {
        var s = new UiStyle();
        CssParser.ApplyDeclarations(s, declarations);
        return s;
    }

    /// <summary>Apply more CSS declarations onto this style (later wins).</summary>
    public UiStyle AddCss(string declarations)
    {
        CssParser.ApplyDeclarations(this, declarations);
        return this;
    }

    /// <summary>Copy every set field of <paramref name="o"/> onto this style (o wins). State
    /// overlays merge recursively.</summary>
    public UiStyle Merge(UiStyle? o)
    {
        if (o == null)
            return this;
        Layout = o.Layout ?? Layout;
        Width = o.Width ?? Width;
        Height = o.Height ?? Height;
        MinWidth = o.MinWidth ?? MinWidth;
        MaxWidth = o.MaxWidth ?? MaxWidth;
        MinHeight = o.MinHeight ?? MinHeight;
        MaxHeight = o.MaxHeight ?? MaxHeight;
        MaxHeightPct = o.MaxHeightPct ?? MaxHeightPct;   // [wyrdmark-fp-ui]
        // [malleus-hud] per-side cascade of padding / margin longhands
        if (o.Padding is { } op)
        {
            var had = Padding != null;
            Padding = MergeSides(Padding, op, o.PaddingSides);
            if (had || o.PaddingSides != null)
                PaddingSides = had ? UnionSides(PaddingSides, o.PaddingSides) : o.PaddingSides;
        }
        if (o.Margin is { } om)
        {
            var had = Margin != null;
            var ms = o.MarginSides;
            Margin = MergeSides(Margin, om, ms);
            if (ms is not (null or 15) && o.MarginAuto is { } oa)
                MarginAuto = (byte)(((MarginAuto ?? 0) & ~ms.Value) | (oa & ms.Value));
            if (had || ms != null)
                MarginSides = had ? UnionSides(MarginSides, ms) : ms;
        }
        Gap = o.Gap ?? Gap;
        RowGap = o.RowGap ?? RowGap;
        Justify = o.Justify ?? Justify;
        AlignItems = o.AlignItems ?? AlignItems;
        AlignSelf = o.AlignSelf ?? AlignSelf;
        FlexWrap = o.FlexWrap ?? FlexWrap;
        Grow = o.Grow ?? Grow;
        Shrink = o.Shrink ?? Shrink;
        Columns = o.Columns ?? Columns;
        ColumnTemplate = o.ColumnTemplate ?? ColumnTemplate;
        RowHeight = o.RowHeight ?? RowHeight;
        Absolute = o.Absolute ?? Absolute;
        Overflow = o.Overflow ?? Overflow;
        if (o._x != null)
        {
            FlexBox = o.FlexBox ?? FlexBox;   // [malleus-hud]
            ListItem = o.ListItem ?? ListItem;   // [malleus-glue]
            Relative = o.Relative ?? Relative;
            Left = o.Left ?? Left;
            Top = o.Top ?? Top;
            Right = o.Right ?? Right;
            Bottom = o.Bottom ?? Bottom;
            Display = o.Display ?? Display;
            ZIndex = o.ZIndex ?? ZIndex;
            Isolate = o.Isolate ?? Isolate;
            MarginAuto = o.MarginSides is not (null or 15) ? MarginAuto : o.MarginAuto ?? MarginAuto;
            InlineAlign = o.InlineAlign ?? InlineAlign;
            ScrollbarWidth = o.ScrollbarWidth ?? ScrollbarWidth;
            ScrollbarThumb = o.ScrollbarThumb ?? ScrollbarThumb;
            ScrollbarTrack = o.ScrollbarTrack ?? ScrollbarTrack;
            Scrollbar = o.Scrollbar ?? Scrollbar;
            ScrollbarFade = o.ScrollbarFade ?? ScrollbarFade;
            Italic = o.Italic ?? Italic;
            ScrollbarInsetRight = o.ScrollbarInsetRight ?? ScrollbarInsetRight;
            ScrollbarInsetV = o.ScrollbarInsetV ?? ScrollbarInsetV;
            ScrollbarMinThumb = o.ScrollbarMinThumb ?? ScrollbarMinThumb;
        }
        if (o.Fx != null)
            (Fx ??= new UiFx()).Merge(o.Fx);   // [malleus-hud]
        if (o.InheritMask != 0 || o.InitialMask != 0)
        {
            InheritMask = (InheritMask & ~o.InitialMask) | o.InheritMask;
            InitialMask = (InitialMask & ~o.InheritMask) | o.InitialMask;
        }
        if (o.Important != null)
            Important = (Important ?? new UiStyle()).Merge(o.Important);
        Background = o.Background ?? Background;
        Image = o.Image ?? Image;
        ImageUv = o.ImageUv ?? ImageUv;
        ImageFit = o.ImageFit ?? ImageFit;
        ImageSlice = o.ImageSlice ?? ImageSlice;
        ImageSliceScale = o.ImageSliceScale ?? ImageSliceScale;
        ImageTint = o.ImageTint ?? ImageTint;
        BorderWidth = o.BorderWidth ?? BorderWidth;
        BorderColor = o.BorderColor ?? BorderColor;
        Radius = o.Radius ?? Radius;
        Shadows = o.Shadows ?? Shadows;
        OutlineWidth = o.OutlineWidth ?? OutlineWidth;
        OutlineOffset = o.OutlineOffset ?? OutlineOffset;
        OutlineColor = o.OutlineColor ?? OutlineColor;
        Opacity = o.Opacity ?? Opacity;
        Scale = o.Scale ?? Scale;
        TranslateX = o.TranslateX ?? TranslateX;
        TranslateY = o.TranslateY ?? TranslateY;
        Rotate = o.Rotate ?? Rotate;
        Transition = o.Transition ?? Transition;
        Grayscale = o.Grayscale ?? Grayscale;
        PointerEvents = o.PointerEvents ?? PointerEvents;
        FontFamily = o.FontFamily ?? FontFamily;
        FontSize = o.FontSize ?? FontSize;
        FontWeight = o.FontWeight ?? FontWeight;
        Color = o.Color ?? Color;
        LetterSpacing = o.LetterSpacing ?? LetterSpacing;
        LineHeight = o.LineHeight ?? LineHeight;
        TextTransform = o.TextTransform ?? TextTransform;
        TextAlign = o.TextAlign ?? TextAlign;
        VerticalAlign = o.VerticalAlign ?? VerticalAlign;
        TextWrap = o.TextWrap ?? TextWrap;
        MaxLines = o.MaxLines ?? MaxLines;
        Ellipsis = o.Ellipsis ?? Ellipsis;
        BorderBox = o.BorderBox ?? BorderBox;   // [wyrdmark-integ-ui]
        TextOutlineWidth = o.TextOutlineWidth ?? TextOutlineWidth;
        TextOutlineColor = o.TextOutlineColor ?? TextOutlineColor;
        TextShadow = o.TextShadow ?? TextShadow;
        TextGlow = o.TextGlow ?? TextGlow;
        Rich = o.Rich ?? Rich;
        if (o.Hover != null)
            Hover = (Hover ?? new UiStyle()).Merge(o.Hover);
        if (o.Active != null)
            Active = (Active ?? new UiStyle()).Merge(o.Active);
        if (o.Focus != null)
            Focus = (Focus ?? new UiStyle()).Merge(o.Focus);
        if (o.Disabled != null)
            Disabled = (Disabled ?? new UiStyle()).Merge(o.Disabled);
        if (o.Selected != null)
            Selected = (Selected ?? new UiStyle()).Merge(o.Selected);
        if (o.DropOk != null)
            DropOk = (DropOk ?? new UiStyle()).Merge(o.DropOk);
        if (o.DropBad != null)
            DropBad = (DropBad ?? new UiStyle()).Merge(o.DropBad);
        return this;
    }

    public UiStyle Clone() => new UiStyle().Merge(this);

    /// <summary>This style without its state overlays (a copy when it has any), and the overlays.</summary>
    internal UiStyle WithoutStates(out List<(UiState State, UiStyle Style)>? overlays)
    {
        overlays = null;
        if (Hover == null && Active == null && Focus == null && Disabled == null && Selected == null && DropOk == null && DropBad == null)
            return this;
        overlays = new();
        if (Hover != null)
            overlays.Add((UiState.Hover, Hover));
        if (Selected != null)
            overlays.Add((UiState.Selected, Selected));
        if (Focus != null)
            overlays.Add((UiState.Focus, Focus));
        if (Active != null)
            overlays.Add((UiState.Active, Active));
        if (DropOk != null)
            overlays.Add((UiState.DropOk, DropOk));
        if (DropBad != null)
            overlays.Add((UiState.DropBad, DropBad));
        if (Disabled != null)
            overlays.Add((UiState.Disabled, Disabled));
        var c = Clone();
        c.Hover = c.Active = c.Focus = c.Disabled = c.Selected = c.DropOk = c.DropBad = null;
        return c;
    }

    /// <summary>True when any state overlay styles the pointer states (:hover / :active).</summary>
    internal bool HasPointerStateOverlays => Hover != null || Active != null;

    /// <summary>The overlay for a pseudo-state name (hover, active/pressed, focus, disabled,
    /// selected/checked, drop-ok, drop-bad), created on demand.</summary>
    public UiStyle State(string pseudo)
    {
        switch (pseudo.Trim().ToLowerInvariant())
        {
            case "hover":
                return Hover ??= new UiStyle();
            case "active":
            case "pressed":
                return Active ??= new UiStyle();
            case "focus":
            case "focus-visible":
                return Focus ??= new UiStyle();
            case "disabled":
                return Disabled ??= new UiStyle();
            case "selected":
            case "checked":
                return Selected ??= new UiStyle();
            case "drop-ok":
            case "dropok":
                return DropOk ??= new UiStyle();
            case "drop-bad":
            case "dropbad":
                return DropBad ??= new UiStyle();
            default:
                throw new FormatException($"unknown pseudo-class ':{pseudo}'");
        }
    }
}

/// <summary>Style properties, for <c>inherit</c> / <c>initial</c> (bit index into
/// <see cref="UiStyle.InheritMask"/> / <see cref="UiStyle.InitialMask"/>).</summary>
public enum UiProp : byte
{
    Layout, Width, Height, MinWidth, MaxWidth, MinHeight, MaxHeight, Padding, Margin, Gap, RowGap, Justify, AlignItems,
    AlignSelf, FlexWrap, Grow, Shrink, Columns, ColumnTemplate, RowHeight, Position, Overflow, Display, ZIndex,
    Background, Image, ImageFit, ImageTint, BorderWidth, BorderColor, Radius, Shadows, OutlineWidth, OutlineOffset,
    OutlineColor, Opacity, Transform, Transition, Grayscale, PointerEvents, Scrollbar,
    FontFamily, FontSize, FontWeight, Italic, Color, LetterSpacing, LineHeight, TextTransform, TextAlign, VerticalAlign,
    TextWrap, MaxLines, Ellipsis, TextOutline, TextShadow, TextGlow, Rich,
}

/// <summary>Bit flags for the interactive states a <see cref="Box"/> can be in.</summary>
[Flags]
public enum UiState : byte
{
    None = 0, Hover = 1, Active = 2, Focus = 4, Disabled = 8, Selected = 16, DropOk = 32, DropBad = 64,
}

/// <summary>
/// The resolved style a <see cref="Box"/> renders with this frame — every property concrete.
/// Recomputed in place each frame (no allocation).
/// </summary>
public sealed class ComputedStyle
{
    public UiLayout Layout;
    public Sizing? Width, Height;
    public float MinWidth, MaxWidth = float.PositiveInfinity, MinHeight, MaxHeight = float.PositiveInfinity;
    /// <summary>[wyrdmark-fp-ui] The percentage max-height (Percent + calc offset) or null (UiStyleSheet.CssPercentMinMax).</summary>
    public Sizing? MaxHeightPct;
    public Insets Padding, Margin;
    public float Gap, RowGap = float.NaN;
    public FlexJustify Justify;
    public FlexAlign AlignItems = FlexAlign.Stretch;
    public FlexAlign? AlignSelf;
    public bool FlexWrap;
    public float Grow;
    public float Shrink = float.NaN;
    public int Columns;
    public Sizing[]? ColumnTemplate;
    public float RowHeight;
    public bool Absolute;
    /// <summary>[wyrdmark-integ-ui] box-sizing: border-box (false = content-box, the CSS initial value; see UiStyleSheet.CssBoxSizing).</summary>
    public bool BorderBox;
    public Overflow Overflow;

    public UiDisplay Display;
    /// <summary>z-index; null = auto.</summary>
    public int? ZIndex;
    public bool Isolate;
    /// <summary>Auto-margin bits (1 top, 2 right, 4 bottom, 8 left).</summary>
    public byte MarginAuto;
    public InlineAlign InlineAlign;
    public bool Relative;
    /// <summary>[malleus-hud] <c>display: flex</c> (see <see cref="UiStyle.FlexBox"/>).</summary>
    public bool FlexBox;
    /// <summary>[malleus-glue] <c>display: list-item</c> (not inherited): gets a <c>::marker</c> unless list-style-type is none.</summary>
    public bool ListItem;
    public Sizing? Left, Top, Right, Bottom;
    /// <summary>Scrollbar: width (px, &lt; 0 = auto), colours (null = theme), mode, overlay fade time.</summary>
    public float ScrollbarWidth = -1;
    public Color? ScrollbarThumb, ScrollbarTrack;
    public ScrollbarMode Scrollbar;
    public float ScrollbarFade = 1.2f;
    public float ScrollbarInsetRight = 3, ScrollbarInsetV = 4, ScrollbarMinThumb = 24;
    /// <summary>The parent's computed style during this resolution (for <c>inherit</c>).</summary>
    internal ComputedStyle? Parent;
    /// <summary>[malleus-hud] Computed browser-parity properties.</summary>
    public readonly ComputedFx Fx = new();
    /// <summary>[malleus-hud] A pending <c>letter-spacing</c> in em (resolved against the final font size).</summary>
    internal float? LetterSpacingEm;

    public Paint Background;
    public Texture? Image;
    public UvRect ImageUv = UvRect.Full;
    public ImageFit ImageFit;
    public Insets ImageSlice;
    public float ImageSliceScale = 1f;
    public Color ImageTint = Color.White;
    public float BorderWidth;
    public Color BorderColor;
    public CornerRadii Radius;
    public Shadow[]? Shadows;
    public float OutlineWidth, OutlineOffset;
    public Color OutlineColor;
    public float Opacity = 1f;
    public float Scale = 1f;
    public float TranslateX, TranslateY, Rotate;
    public float Transition;
    public bool Grayscale;
    /// <summary>null = automatic: a box takes the pointer when it paints something or has a
    /// handler (click, tooltip, drag, drop, hover style); invisible layout boxes let it through.</summary>
    public bool? PointerEvents;

    public string? FontFamily;
    public float FontSize = 16f;
    /// <summary>[malleus-hud] 2026-11-28 (the user: "the font … in some places are too small to read"): every computed font size of
    /// a stylesheet / style is raised to at least this (0 = off; a 0 size — text hidden on purpose — is left alone).</summary>
    public static float MinFontSize;
    private static float Fs(float v) => v > 0 && v < MinFontSize ? MinFontSize : v;
    public int FontWeight = 400;
    public bool Italic;
    public Color Color = new(232, 226, 212, 255);
    public float LetterSpacing;
    public float LineHeight;
    public TextTransform TextTransform;
    public TextAlign TextAlign;
    public TextVAlign VerticalAlign;
    public bool? TextWrap;
    public int MaxLines;
    public bool Ellipsis;
    public float TextOutlineWidth;
    public Color TextOutlineColor;
    public Shadow TextShadow;
    public Shadow TextGlow;
    public bool Rich;

    /// <summary>Reset non-inherited properties to CSS initial values and copy inherited (text)
    /// ones from the parent's computed style (or defaults).</summary>
    public void Reset(ComputedStyle? parent)
    {
        Layout = UiLayout.Absolute;
        Width = null;
        Height = null;
        MinWidth = 0;
        MaxWidth = float.PositiveInfinity;
        MinHeight = 0;
        MaxHeight = float.PositiveInfinity;
        MaxHeightPct = null;
        Padding = Insets.Zero;
        Margin = Insets.Zero;
        Gap = 0;
        RowGap = float.NaN;
        Justify = FlexJustify.Start;
        AlignItems = FlexAlign.Stretch;
        AlignSelf = null;
        FlexWrap = false;
        Grow = 0;
        Shrink = float.NaN;
        Columns = 0;
        ColumnTemplate = null;
        RowHeight = 0;
        Absolute = false;
        BorderBox = false;
        Overflow = Overflow.Visible;
        Background = Paint.None;
        Image = null;
        ImageUv = UvRect.Full;
        ImageFit = ImageFit.Stretch;
        ImageSlice = Insets.Zero;
        ImageSliceScale = 1f;
        ImageTint = Color.White;
        BorderWidth = 0;
        BorderColor = default;
        Radius = CornerRadii.Zero;
        Shadows = null;
        OutlineWidth = 0;
        OutlineOffset = 0;
        OutlineColor = default;
        Opacity = 1f;
        Scale = 1f;
        TranslateX = 0;
        TranslateY = 0;
        Rotate = 0;
        Transition = 0;
        Grayscale = false;
        PointerEvents = null;
        Display = UiDisplay.Block;
        ZIndex = null;
        Isolate = false;
        MarginAuto = 0;
        InlineAlign = InlineAlign.Baseline;
        Relative = false;
        FlexBox = false;
        ListItem = false;   // [malleus-glue] ListItem
        Left = null;
        Top = null;
        Right = null;
        Bottom = null;
        ScrollbarWidth = -1;
        ScrollbarThumb = null;
        ScrollbarTrack = null;
        Scrollbar = ScrollbarMode.Auto;
        ScrollbarFade = 1.2f;
        ScrollbarInsetRight = 3;
        ScrollbarInsetV = 4;
        ScrollbarMinThumb = 24;
        Parent = parent;
        Fx.Reset(parent?.Fx);
        LetterSpacingEm = null;
        FirstLetter = null;   // [malleus-hud]

        if (parent != null)
        {
            FontFamily = parent.FontFamily;
            FontSize = parent.FontSize;
            FontWeight = parent.FontWeight;
            Color = parent.Color;
            Italic = parent.Italic;
            LetterSpacing = parent.LetterSpacing;
            LineHeight = parent.LineHeight;
            TextTransform = parent.TextTransform;
            TextAlign = parent.TextAlign;
            VerticalAlign = TextVAlign.Top;
            TextWrap = parent.TextWrap;
            MaxLines = 0;
            Ellipsis = false;
            TextOutlineWidth = parent.TextOutlineWidth;
            TextOutlineColor = parent.TextOutlineColor;
            TextShadow = parent.TextShadow;
            TextGlow = default;
            Rich = parent.Rich;
            Grayscale = parent.Grayscale;
        }
        else
        {
            FontFamily = null;
            FontSize = 16;
            FontWeight = 400;
            Color = new Color(232, 226, 212, 255);
            Italic = false;
            LetterSpacing = 0;
            LineHeight = 0;
            TextTransform = TextTransform.None;
            TextAlign = TextAlign.Left;
            VerticalAlign = TextVAlign.Top;
            TextWrap = null;
            MaxLines = 0;
            Ellipsis = false;
            TextOutlineWidth = 0;
            TextOutlineColor = default;
            TextShadow = default;
            TextGlow = default;
            Rich = false;
        }
    }

    public void Apply(UiStyle? s)
    {
        if (s == null)
            return;
        if (s.Layout.HasValue)
            Layout = s.Layout.Value;
        if (s.Width.HasValue)
            Width = s.Width;
        if (s.Height.HasValue)
            Height = s.Height;
        if (s.MinWidth.HasValue)
            MinWidth = s.MinWidth.Value;
        if (s.MaxWidth.HasValue)
            MaxWidth = s.MaxWidth.Value;
        if (s.MinHeight.HasValue)
            MinHeight = s.MinHeight.Value;
        if (s.MaxHeight.HasValue)
            MaxHeight = s.MaxHeight.Value;
        if (s.MaxHeightPct is { } mhp)
            MaxHeightPct = mhp.Mode == SizeMode.Percent ? mhp : null;   // [wyrdmark-fp-ui]
        if (s.Padding.HasValue)
            Padding = UiStyle.MergeSides(Padding, s.Padding.Value, s.PaddingSides);   // [malleus-hud] per side
        if (s.Margin.HasValue)
            Margin = UiStyle.MergeSides(Margin, s.Margin.Value, s.MarginSides);
        if (s.Gap.HasValue)
            Gap = s.Gap.Value;
        if (s.RowGap.HasValue)
            RowGap = s.RowGap.Value;
        if (s.Justify.HasValue)
            Justify = s.Justify.Value;
        if (s.AlignItems.HasValue)
            AlignItems = s.AlignItems.Value;
        if (s.AlignSelf.HasValue)
            AlignSelf = s.AlignSelf.Value;
        if (s.FlexWrap.HasValue)
            FlexWrap = s.FlexWrap.Value;
        if (s.Grow.HasValue)
            Grow = s.Grow.Value;
        if (s.Shrink.HasValue)
            Shrink = s.Shrink.Value;
        if (s.Columns.HasValue)
            Columns = s.Columns.Value;
        if (s.ColumnTemplate != null)
            ColumnTemplate = s.ColumnTemplate;
        if (s.RowHeight.HasValue)
            RowHeight = s.RowHeight.Value;
        if (s.Absolute.HasValue)
            Absolute = s.Absolute.Value;
        if (s.BorderBox.HasValue)
            BorderBox = s.BorderBox.Value;   // [wyrdmark-integ-ui]
        if (s.Overflow.HasValue)
            Overflow = s.Overflow.Value;
        if (s._x is { } x)
            ApplyExt(x);
        if (s.Background.HasValue)
            Background = s.Background.Value;
        if (s.Image != null)
            Image = s.Image;
        if (s.ImageUv.HasValue)
            ImageUv = s.ImageUv.Value;
        if (s.ImageFit.HasValue)
            ImageFit = s.ImageFit.Value;
        if (s.ImageSlice.HasValue)
            ImageSlice = s.ImageSlice.Value;
        if (s.ImageSliceScale.HasValue)
            ImageSliceScale = s.ImageSliceScale.Value;
        if (s.ImageTint.HasValue)
            ImageTint = s.ImageTint.Value;
        if (s.BorderWidth.HasValue)
            BorderWidth = s.BorderWidth.Value;
        if (s.BorderColor.HasValue)
            BorderColor = s.BorderColor.Value;
        if (s.Radius.HasValue)
            Radius = s.Radius.Value;
        if (s.Shadows != null)
            Shadows = s.Shadows;
        if (s.OutlineWidth.HasValue)
            OutlineWidth = s.OutlineWidth.Value;
        if (s.OutlineOffset.HasValue)
            OutlineOffset = s.OutlineOffset.Value;
        if (s.OutlineColor.HasValue)
            OutlineColor = s.OutlineColor.Value;
        if (s.Opacity.HasValue)
            Opacity = s.Opacity.Value;
        if (s.Scale.HasValue)
            Scale = s.Scale.Value;
        if (s.TranslateX.HasValue)
            TranslateX = s.TranslateX.Value;
        if (s.TranslateY.HasValue)
            TranslateY = s.TranslateY.Value;
        if (s.Rotate.HasValue)
            Rotate = s.Rotate.Value;
        if (s.Transition.HasValue)
            Transition = s.Transition.Value;
        if (s.Grayscale.HasValue)
            Grayscale = s.Grayscale.Value;
        if (s.PointerEvents.HasValue)
            PointerEvents = s.PointerEvents;
        if (s.FontFamily != null)
            FontFamily = s.FontFamily;
        if (s.FontSize.HasValue)
            FontSize = Fs(s.FontSize.Value);
        if (s.FontWeight.HasValue)
            FontWeight = s.FontWeight.Value;
        if (s.Color.HasValue)
            Color = s.Color.Value;
        if (s.LetterSpacing.HasValue)
        {
            LetterSpacing = s.LetterSpacing.Value;
            LetterSpacingEm = null;
        }
        if (s.Fx != null)
        {
            Fx.Apply(s.Fx);
            if (s.Fx.LetterSpacingEm.HasValue)
                LetterSpacingEm = s.Fx.LetterSpacingEm;
        }   // [malleus-hud]
        if (s.LineHeight.HasValue)
            LineHeight = s.LineHeight.Value;
        if (s.TextTransform.HasValue)
            TextTransform = s.TextTransform.Value;
        if (s.TextAlign.HasValue)
            TextAlign = s.TextAlign.Value;
        if (s.VerticalAlign.HasValue)
            VerticalAlign = s.VerticalAlign.Value;
        if (s.TextWrap.HasValue)
            TextWrap = s.TextWrap.Value;
        if (s.MaxLines.HasValue)
            MaxLines = s.MaxLines.Value;
        if (s.Ellipsis.HasValue)
            Ellipsis = s.Ellipsis.Value;
        if (s.TextOutlineWidth.HasValue)
            TextOutlineWidth = s.TextOutlineWidth.Value;
        if (s.TextOutlineColor.HasValue)
            TextOutlineColor = s.TextOutlineColor.Value;
        if (s.TextShadow.HasValue)
            TextShadow = s.TextShadow.Value;
        if (s.TextGlow.HasValue)
            TextGlow = s.TextGlow.Value;
        if (s.Rich.HasValue)
            Rich = s.Rich.Value;
        if ((s.InheritMask | s.InitialMask) != 0)
            ApplyKeywords(s.InheritMask, s.InitialMask);
    }

    private void ApplyExt(UiStyle.Ext s)
    {
        if (s.Relative.HasValue)
            Relative = s.Relative.Value;
        if (s.FlexBox.HasValue)
            FlexBox = s.FlexBox.Value;   // [malleus-hud]
        if (s.ListItem.HasValue)
            ListItem = s.ListItem.Value;   // [malleus-glue]
        if (s.Left.HasValue)
            Left = s.Left;
        if (s.Top.HasValue)
            Top = s.Top;
        if (s.Right.HasValue)
            Right = s.Right;
        if (s.Bottom.HasValue)
            Bottom = s.Bottom;
        if (s.Display.HasValue)
            Display = s.Display.Value;
        if (s.ZIndex.HasValue)
            ZIndex = s.ZIndex.Value == UiStyle.ZAuto ? null : s.ZIndex;
        if (s.Isolate.HasValue)
            Isolate = s.Isolate.Value;
        if (s.MarginAuto.HasValue)
            MarginAuto = s.MarSides is { } msd and not 15 ? (byte)((MarginAuto & ~msd) | (s.MarginAuto.Value & msd)) : s.MarginAuto.Value;   // [malleus-hud]
        if (s.InlineAlign.HasValue)
            InlineAlign = s.InlineAlign.Value;
        if (s.ScrollbarWidth.HasValue)
            ScrollbarWidth = s.ScrollbarWidth.Value;
        if (s.ScrollbarThumb.HasValue)
            ScrollbarThumb = s.ScrollbarThumb;
        if (s.ScrollbarTrack.HasValue)
            ScrollbarTrack = s.ScrollbarTrack;
        if (s.Scrollbar.HasValue)
            Scrollbar = s.Scrollbar.Value;
        if (s.ScrollbarFade.HasValue)
            ScrollbarFade = s.ScrollbarFade.Value;
        if (s.ScrollbarInsetRight.HasValue)
            ScrollbarInsetRight = s.ScrollbarInsetRight.Value;
        if (s.ScrollbarInsetV.HasValue)
            ScrollbarInsetV = s.ScrollbarInsetV.Value;
        if (s.ScrollbarMinThumb.HasValue)
            ScrollbarMinThumb = s.ScrollbarMinThumb.Value;
        if (s.Italic.HasValue)
            Italic = s.Italic.Value;
    }

    private static ComputedStyle? _initial;
    /// <summary>CSS initial values (a root box's computed style before any rule).</summary>
    internal static ComputedStyle Initial
    {
        get
        {
            if (_initial == null)
            {
                _initial = new ComputedStyle();
                _initial.Reset(null);
            }
            return _initial;
        }
    }

    /// <summary><c>inherit</c> copies the parent's computed value, <c>initial</c> the CSS initial value.</summary>
    private void ApplyKeywords(ulong inherit, ulong initial)
    {
        for (int bit = 0; bit < 64; bit++)
        {
            ulong m = 1UL << bit;
            if ((inherit & m) != 0)
                CopyProp((UiProp)bit, Parent ?? Initial);
            else if ((initial & m) != 0)
                CopyProp((UiProp)bit, Initial);
        }
    }

    private void CopyProp(UiProp p, ComputedStyle f)
    {
        switch (p)
        {
            case UiProp.Layout:
                Layout = f.Layout;
                break;
            case UiProp.Width:
                Width = f.Width;
                break;
            case UiProp.Height:
                Height = f.Height;
                break;
            case UiProp.MinWidth:
                MinWidth = f.MinWidth;
                break;
            case UiProp.MaxWidth:
                MaxWidth = f.MaxWidth;
                break;
            case UiProp.MinHeight:
                MinHeight = f.MinHeight;
                break;
            case UiProp.MaxHeight:
                MaxHeight = f.MaxHeight;
                MaxHeightPct = f.MaxHeightPct;
                break;   // [wyrdmark-fp-ui]
            case UiProp.Padding:
                Padding = f.Padding;
                break;
            case UiProp.Margin:
                Margin = f.Margin;
                MarginAuto = f.MarginAuto;
                break;
            case UiProp.Gap:
                Gap = f.Gap;
                break;
            case UiProp.RowGap:
                RowGap = f.RowGap;
                break;
            case UiProp.Justify:
                Justify = f.Justify;
                break;
            case UiProp.AlignItems:
                AlignItems = f.AlignItems;
                break;
            case UiProp.AlignSelf:
                AlignSelf = f.AlignSelf;
                break;
            case UiProp.FlexWrap:
                FlexWrap = f.FlexWrap;
                break;
            case UiProp.Grow:
                Grow = f.Grow;
                break;
            case UiProp.Shrink:
                Shrink = f.Shrink;
                break;
            case UiProp.Columns:
                Columns = f.Columns;
                break;
            case UiProp.ColumnTemplate:
                ColumnTemplate = f.ColumnTemplate;
                break;
            case UiProp.RowHeight:
                RowHeight = f.RowHeight;
                break;
            case UiProp.Position:
                Absolute = f.Absolute;
                Relative = f.Relative;
                Left = f.Left;
                Top = f.Top;
                Right = f.Right;
                Bottom = f.Bottom;
                break;
            case UiProp.Overflow:
                Overflow = f.Overflow;
                break;
            case UiProp.Display:
                Display = f.Display;
                break;
            case UiProp.ZIndex:
                ZIndex = f.ZIndex;
                Isolate = f.Isolate;
                break;
            case UiProp.Background:
                Background = f.Background;
                break;
            case UiProp.Image:
                Image = f.Image;
                ImageUv = f.ImageUv;
                ImageSlice = f.ImageSlice;
                ImageSliceScale = f.ImageSliceScale;
                break;
            case UiProp.ImageFit:
                ImageFit = f.ImageFit;
                break;
            case UiProp.ImageTint:
                ImageTint = f.ImageTint;
                break;
            case UiProp.BorderWidth:
                BorderWidth = f.BorderWidth;
                break;
            case UiProp.BorderColor:
                BorderColor = f.BorderColor;
                break;
            case UiProp.Radius:
                Radius = f.Radius;
                break;
            case UiProp.Shadows:
                Shadows = f.Shadows;
                break;
            case UiProp.OutlineWidth:
                OutlineWidth = f.OutlineWidth;
                break;
            case UiProp.OutlineOffset:
                OutlineOffset = f.OutlineOffset;
                break;
            case UiProp.OutlineColor:
                OutlineColor = f.OutlineColor;
                break;
            case UiProp.Opacity:
                Opacity = f.Opacity;
                break;
            case UiProp.Transform:
                Scale = f.Scale;
                TranslateX = f.TranslateX;
                TranslateY = f.TranslateY;
                Rotate = f.Rotate;
                break;
            case UiProp.Transition:
                Transition = f.Transition;
                break;
            case UiProp.Grayscale:
                Grayscale = f.Grayscale;
                break;
            case UiProp.PointerEvents:
                PointerEvents = f.PointerEvents;
                break;
            case UiProp.Scrollbar:
                ScrollbarWidth = f.ScrollbarWidth;
                ScrollbarThumb = f.ScrollbarThumb;
                ScrollbarTrack = f.ScrollbarTrack;
                Scrollbar = f.Scrollbar;
                ScrollbarFade = f.ScrollbarFade;
                ScrollbarInsetRight = f.ScrollbarInsetRight;
                ScrollbarInsetV = f.ScrollbarInsetV;
                ScrollbarMinThumb = f.ScrollbarMinThumb;
                break;
            case UiProp.FontFamily:
                FontFamily = f.FontFamily;
                break;
            case UiProp.FontSize:
                FontSize = Fs(f.FontSize);
                break;
            case UiProp.FontWeight:
                FontWeight = f.FontWeight;
                break;
            case UiProp.Italic:
                Italic = f.Italic;
                break;
            case UiProp.Color:
                Color = f.Color;
                break;
            case UiProp.LetterSpacing:
                LetterSpacing = f.LetterSpacing;
                break;
            case UiProp.LineHeight:
                LineHeight = f.LineHeight;
                break;
            case UiProp.TextTransform:
                TextTransform = f.TextTransform;
                break;
            case UiProp.TextAlign:
                TextAlign = f.TextAlign;
                break;
            case UiProp.VerticalAlign:
                VerticalAlign = f.VerticalAlign;
                InlineAlign = f.InlineAlign;
                break;
            case UiProp.TextWrap:
                TextWrap = f.TextWrap;
                break;
            case UiProp.MaxLines:
                MaxLines = f.MaxLines;
                break;
            case UiProp.Ellipsis:
                Ellipsis = f.Ellipsis;
                break;
            case UiProp.TextOutline:
                TextOutlineWidth = f.TextOutlineWidth;
                TextOutlineColor = f.TextOutlineColor;
                break;
            case UiProp.TextShadow:
                TextShadow = f.TextShadow;
                break;
            case UiProp.TextGlow:
                TextGlow = f.TextGlow;
                break;
            case UiProp.Rich:
                Rich = f.Rich;
                break;
        }
    }

    /// <summary>Apply the state overlays of <paramref name="s"/> that are active.</summary>
    public void ApplyStates(UiStyle? s, UiState state)
    {
        if (s == null || state == UiState.None)
            return;
        if ((state & UiState.Hover) != 0)
            Apply(s.Hover);
        if ((state & UiState.Selected) != 0)
            Apply(s.Selected);
        if ((state & UiState.Focus) != 0)
            Apply(s.Focus);
        if ((state & UiState.Active) != 0)
            Apply(s.Active);
        if ((state & UiState.DropOk) != 0)
            Apply(s.DropOk);
        if ((state & UiState.DropBad) != 0)
            Apply(s.DropBad);
        if ((state & UiState.Disabled) != 0)
            Apply(s.Disabled);
    }

    /// <summary>Build the text style this computed style describes.</summary>
    public TextStyle ToTextStyle()
    {
        var font = Fonts.Get(FontFamily, FontWeight, Italic);
        return new TextStyle
        {
            Font = font,
            Size = FontSize,
            Weight = FontWeight,
            Color = Color,
            LetterSpacing = LetterSpacing,
            LineHeight = LineHeight < 0 ? -LineHeight / MathF.Max(1f, FontSize) : LineHeight,
            Transform = TextTransform,
            Align = TextAlign,
            VAlign = VerticalAlign,
            MaxLines = MaxLines,
            Ellipsis = Ellipsis,
            Rich = Rich,
            OutlineWidth = TextOutlineWidth,
            OutlineColor = TextOutlineColor,
            Shadow = TextShadow,
            Glow = TextGlow,
            FirstLetter = FirstLetter,
        };
    }
    /// <summary>[malleus-hud] The <c>::first-letter</c> style of this box's text (set from its block's rules).</summary>
    public FirstLetterStyle? FirstLetter;
}

/// <summary>The animatable subset of a computed style, eased toward its target when
/// <see cref="ComputedStyle.Transition"/> &gt; 0.</summary>
internal struct VisualState
{
    public Paint Background;
    public Color BorderColor;
    public float BorderWidth;
    public Color OutlineColor;
    public float Opacity, Scale, TranslateX, TranslateY, Rotate;
    public Color TextColor;
    public Color ImageTint;
    public Shadow S0, S1, S2, S3;
    public int ShadowCount;
    public bool Valid;
    // [malleus-hud] the CSS transform list (up to 4 ops), a blur filter's radius, the mask position
    public TransformOp O0, O1, O2, O3;
    public int OpCount;
    public float FilterBlur, MaskX, MaskY;
    public bool BlurFilter;
    /// <summary>[malleus-hud] REQUESTS #131: the mask position's unit (px, else %): a transition between a % and a px value jumps (CSS
    /// would interpolate a calc(); mixing them as numbers ran the note's write-in mask backwards — 100% → "0" read as 100 px → 0).</summary>
    public bool MaskPxX, MaskPxY;
    public readonly TransformOp OpAt(int i) => i switch { 0 => O0, 1 => O1, 2 => O2, _ => O3 };
    private void SetOp(int i, in TransformOp o)
    {
        switch (i)
        {
            case 0:
                O0 = o;
                break;
            case 1:
                O1 = o;
                break;
            case 2:
                O2 = o;
                break;
            default:
                O3 = o;
                break;
        }
    }

    public void From(ComputedStyle c)
    {
        var ops = c.Fx.Ops;
        OpCount = ops == null ? 0 : Math.Min(4, ops.Length);
        for (int i = 0; i < OpCount; i++)
            SetOp(i, ops![i]);
        var f = c.Fx.Filter;
        BlurFilter = f == null || (f.Ops.Length == 1 && f.Ops[0].Kind == 1);
        FilterBlur = f != null && BlurFilter ? f.Ops[0].A : 0;
        if (c.Fx.MaskPos is { } mp)
        {
            MaskX = mp.X;
            MaskY = mp.Y;
            MaskPxX = !mp.XPct;
            MaskPxY = !mp.YPct;
        }
        else
        {
            MaskX = 0;
            MaskY = 0;
            MaskPxX = MaskPxY = false;
        }
        Background = c.Background;
        BorderColor = c.BorderColor;
        BorderWidth = c.BorderWidth;
        OutlineColor = c.OutlineColor;
        Opacity = c.Opacity;
        Scale = c.Scale;
        TranslateX = c.TranslateX;
        TranslateY = c.TranslateY;
        Rotate = c.Rotate;
        TextColor = c.Color;
        ImageTint = c.ImageTint;
        ShadowCount = c.Shadows?.Length ?? 0;
        S0 = ShadowCount > 0 ? c.Shadows![0] : default;
        S1 = ShadowCount > 1 ? c.Shadows![1] : default;
        S2 = ShadowCount > 2 ? c.Shadows![2] : default;
        S3 = ShadowCount > 3 ? c.Shadows![3] : default;
        Valid = true;
    }

    public void StepToward(in VisualState t, float k)
    {
        OpCount = t.OpCount;
        O0 = t.O0;
        O1 = t.O1;
        O2 = t.O2;
        O3 = t.O3;
        FilterBlur = t.FilterBlur;
        BlurFilter = t.BlurFilter;
        MaskX = t.MaskX;
        MaskY = t.MaskY;
        MaskPxX = t.MaskPxX;
        MaskPxY = t.MaskPxY;   // [malleus-hud]
        Background = Paint.Lerp(Background, t.Background, k);
        BorderColor = UiColor.Lerp(BorderColor, t.BorderColor, k);
        BorderWidth += (t.BorderWidth - BorderWidth) * k;
        OutlineColor = UiColor.Lerp(OutlineColor, t.OutlineColor, k);
        Opacity += (t.Opacity - Opacity) * k;
        Scale += (t.Scale - Scale) * k;
        TranslateX += (t.TranslateX - TranslateX) * k;
        TranslateY += (t.TranslateY - TranslateY) * k;
        Rotate += (t.Rotate - Rotate) * k;
        TextColor = UiColor.Lerp(TextColor, t.TextColor, k);
        ImageTint = UiColor.Lerp(ImageTint, t.ImageTint, k);
        int n = Math.Max(ShadowCount, t.ShadowCount);
        if (n > 0)
            S0 = Shadow.Lerp(S0, t.S0, k);
        if (n > 1)
            S1 = Shadow.Lerp(S1, t.S1, k);
        if (n > 2)
            S2 = Shadow.Lerp(S2, t.S2, k);
        if (n > 3)
            S3 = Shadow.Lerp(S3, t.S3, k);
        ShadowCount = n;
    }

    public readonly Shadow ShadowAt(int i) => i switch { 0 => S0, 1 => S1, 2 => S2, _ => S3 };

    // ── [malleus-hud] per-group access for CSS transitions ──
    internal static bool GroupEquals(in VisualState a, in VisualState b, UiTrProp g)
    {
        switch (g)
        {
            case UiTrProp.Opacity:
                return a.Opacity == b.Opacity;
            case UiTrProp.Transform:
                if (a.Scale != b.Scale || a.TranslateX != b.TranslateX || a.TranslateY != b.TranslateY || a.Rotate != b.Rotate || a.OpCount != b.OpCount)
                    return false;
                for (int i = 0; i < a.OpCount; i++)
                {
                    var x = a.OpAt(i);
                    var y = b.OpAt(i);
                    if (x.Kind != y.Kind || x.X != y.X || x.Y != y.Y || x.Px != y.Px || x.Py != y.Py)
                        return false;
                }
                return true;
            case UiTrProp.Background:
                return PaintEq(a.Background, b.Background);
            case UiTrProp.Border:
                return UiColor.Equal(a.BorderColor, b.BorderColor) && a.BorderWidth == b.BorderWidth && UiColor.Equal(a.OutlineColor, b.OutlineColor);
            case UiTrProp.Text:
                return UiColor.Equal(a.TextColor, b.TextColor);
            case UiTrProp.Shadow:
                if (a.ShadowCount != b.ShadowCount)
                    return false;
                for (int i = 0; i < a.ShadowCount; i++)
                {
                    var x = a.ShadowAt(i);
                    var y = b.ShadowAt(i);
                    if (x.X != y.X || x.Y != y.Y || x.Blur != y.Blur || x.Spread != y.Spread || !UiColor.Equal(x.Color, y.Color) || x.Inset != y.Inset)
                        return false;
                }
                return true;
            case UiTrProp.Filter:
                return a.FilterBlur == b.FilterBlur && a.BlurFilter == b.BlurFilter;
            case UiTrProp.Mask:
                return a.MaskX == b.MaskX && a.MaskY == b.MaskY && a.MaskPxX == b.MaskPxX && a.MaskPxY == b.MaskPxY;
            case UiTrProp.Tint:
                return UiColor.Equal(a.ImageTint, b.ImageTint);
        }
        return true;
    }
    private static bool PaintEq(in Paint a, in Paint b) => a.Kind == b.Kind && UiColor.Equal(a.A, b.A) && UiColor.Equal(a.B, b.B) && UiColor.Equal(a.Mid, b.Mid)
        && a.MidAt == b.MidAt && a.Angle == b.Angle && a.Cx == b.Cx && a.Cy == b.Cy && a.Rx == b.Rx && a.Ry == b.Ry && ReferenceEquals(a.Stops, b.Stops);
    internal static void CopyGroup(ref VisualState dst, in VisualState src, UiTrProp g)
    {
        switch (g)
        {
            case UiTrProp.Opacity:
                dst.Opacity = src.Opacity;
                break;
            case UiTrProp.Transform:
                dst.Scale = src.Scale;
                dst.TranslateX = src.TranslateX;
                dst.TranslateY = src.TranslateY;
                dst.Rotate = src.Rotate;
                dst.OpCount = src.OpCount;
                dst.O0 = src.O0;
                dst.O1 = src.O1;
                dst.O2 = src.O2;
                dst.O3 = src.O3;
                break;
            case UiTrProp.Background:
                dst.Background = src.Background;
                break;
            case UiTrProp.Border:
                dst.BorderColor = src.BorderColor;
                dst.BorderWidth = src.BorderWidth;
                dst.OutlineColor = src.OutlineColor;
                break;
            case UiTrProp.Text:
                dst.TextColor = src.TextColor;
                break;
            case UiTrProp.Shadow:
                dst.S0 = src.S0;
                dst.S1 = src.S1;
                dst.S2 = src.S2;
                dst.S3 = src.S3;
                dst.ShadowCount = src.ShadowCount;
                break;
            case UiTrProp.Filter:
                dst.FilterBlur = src.FilterBlur;
                dst.BlurFilter = src.BlurFilter;
                break;
            case UiTrProp.Mask:
                dst.MaskX = src.MaskX;
                dst.MaskY = src.MaskY;
                dst.MaskPxX = src.MaskPxX;
                dst.MaskPxY = src.MaskPxY;
                break;
            case UiTrProp.Tint:
                dst.ImageTint = src.ImageTint;
                break;
        }
        dst.Valid = true;
    }
    internal static void LerpGroup(ref VisualState dst, in VisualState a, in VisualState b, UiTrProp g, float k)
    {
        switch (g)
        {
            case UiTrProp.Opacity:
                dst.Opacity = a.Opacity + (b.Opacity - a.Opacity) * k;
                break;
            case UiTrProp.Transform:
                dst.Scale = a.Scale + (b.Scale - a.Scale) * k;
                dst.TranslateX = a.TranslateX + (b.TranslateX - a.TranslateX) * k;
                dst.TranslateY = a.TranslateY + (b.TranslateY - a.TranslateY) * k;
                dst.Rotate = a.Rotate + (b.Rotate - a.Rotate) * k;
                {
                    // CSS: matching lists interpolate function by function; a missing list counts as identity functions
                    int n = Math.Max(a.OpCount, b.OpCount);
                    bool ok = true;
                    for (int i = 0; i < n && ok; i++)
                    {
                        var x = i < a.OpCount ? a.OpAt(i) : TransformOp.Identity(b.OpAt(i).Kind);
                        var y = i < b.OpCount ? b.OpAt(i) : TransformOp.Identity(x.Kind);
                        ok = x.Kind == y.Kind;
                    }
                    if (!ok)
                    {
                        dst.OpCount = k < 0.5f ? a.OpCount : b.OpCount;
                        for (int i = 0; i < 4; i++)
                            dst.SetOp(i, k < 0.5f ? a.OpAt(i) : b.OpAt(i));
                        break;
                    }
                    dst.OpCount = n;
                    for (int i = 0; i < n; i++)
                    {
                        var x = i < a.OpCount ? a.OpAt(i) : TransformOp.Identity(b.OpAt(i).Kind);
                        var y = i < b.OpCount ? b.OpAt(i) : TransformOp.Identity(x.Kind);
                        dst.SetOp(i, TransformOp.Lerp(x, y, k));
                    }
                }
                break;
            case UiTrProp.Background:
                dst.Background = Paint.Lerp(a.Background, b.Background, k);
                break;
            case UiTrProp.Border:
                dst.BorderColor = UiColor.Lerp(a.BorderColor, b.BorderColor, k);
                dst.BorderWidth = a.BorderWidth + (b.BorderWidth - a.BorderWidth) * k;
                dst.OutlineColor = UiColor.Lerp(a.OutlineColor, b.OutlineColor, k);
                break;
            case UiTrProp.Text:
                dst.TextColor = UiColor.Lerp(a.TextColor, b.TextColor, k);
                break;
            case UiTrProp.Shadow:
                {
                    int n = Math.Max(a.ShadowCount, b.ShadowCount);
                    if (n > 0)
                        dst.S0 = Shadow.Lerp(a.S0, b.S0, k);
                    if (n > 1)
                        dst.S1 = Shadow.Lerp(a.S1, b.S1, k);
                    if (n > 2)
                        dst.S2 = Shadow.Lerp(a.S2, b.S2, k);
                    if (n > 3)
                        dst.S3 = Shadow.Lerp(a.S3, b.S3, k);
                    dst.ShadowCount = n;
                    break;
                }
            case UiTrProp.Filter:
                if (a.BlurFilter && b.BlurFilter)
                {
                    dst.FilterBlur = a.FilterBlur + (b.FilterBlur - a.FilterBlur) * k;
                    dst.BlurFilter = true;
                }
                else
                {
                    dst.FilterBlur = k < 0.5f ? a.FilterBlur : b.FilterBlur;
                    dst.BlurFilter = k < 0.5f ? a.BlurFilter : b.BlurFilter;
                }
                break;
            case UiTrProp.Mask:
                if (a.MaskPxX == b.MaskPxX)
                    dst.MaskX = a.MaskX + (b.MaskX - a.MaskX) * k;
                else
                    dst.MaskX = b.MaskX;
                if (a.MaskPxY == b.MaskPxY)
                    dst.MaskY = a.MaskY + (b.MaskY - a.MaskY) * k;
                else
                    dst.MaskY = b.MaskY;
                dst.MaskPxX = b.MaskPxX;
                dst.MaskPxY = b.MaskPxY;
                break;
            case UiTrProp.Tint:
                dst.ImageTint = UiColor.Lerp(a.ImageTint, b.ImageTint, k);
                break;
        }
        dst.Valid = true;
    }
}

using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

internal enum BoxKind : byte
{
    Block,          // block container (block-level or the inside of an inline-block / flex item / grid item)
    Inline,         // non-atomic inline box (span, b, …)
    Text,           // a text node's run
    Flex, Grid,     // containers (block-level or inline-level)
    Replaced,       // img, canvas, svg, input, select, textarea …
    Break,          // <br>
    // [dom-layout] CSS tables (Layout/TableLayout.cs); cells and captions are Block boxes with a TableRole
    Table,          // display: table / inline-table (the table box incl. its captions, like Blink's LayoutTable)
    TableSection,   // table-row-group / -header-group / -footer-group
    TableRow,       // table-row
    TableColumn,    // table-column / table-column-group (no fragments; widths and backgrounds only)
}

/// <summary>A fragment of an inline box / text on one line (relative to the inline formatting context root's content box).</summary>
internal struct Fragment
{
    public float X, Y, W, H;            // border-box-ish rect of the fragment on the line (text: the line's text box)
    public int Line;
    public int Start, End;              // text: character range
    public float Baseline;              // y of the baseline (same space as Y)
    public bool First, Last;            // inline boxes: includes the start / end edge (padding, border)
    public bool Ellipsis;               // the text is truncated and ends with an ellipsis
    public int EllipsisAt;              // [dom-layout] > 0: the ellipsis follows this character (line-clamp: after the last visible one)
    public Typography.ShapedText? Shaped;   // text: the shaped item text; glyph i sits at X + Shaped.X[i] - Shaped.X[Start]
    public Typography.FontInfo? Font;
    public float Ascent, Descent;       // text / inline box content area around the baseline
}

/// <summary>A box of the layout tree: an element's principal box, a text run, a ::before/::after, or an anonymous box.</summary>
internal sealed class LayoutBox
{
    public Element? Element;
    public Text? TextNode;
    public string? Pseudo;               // "before" / "after"
    public bool Anonymous;
    public ComputedStyle Style = null!;
    public BoxKind Kind;
    public LayoutBox? Parent;
    public readonly List<LayoutBox> Children = new();
    public bool InlineLevel;             // participates in an inline formatting context
    public bool OutOfFlow;               // absolutely positioned (abs / fixed)
    public bool Rendered = true;

    // geometry: border box relative to the parent box's border-box origin (relative offset included)
    public float X, Y, W, H;
    public float MarginTop, MarginRight, MarginBottom, MarginLeft;
    public float BorderT, BorderR, BorderB, BorderL;
    public float PadT, PadR, PadB, PadL;
    public float RelX, RelY;             // position: relative offset (already in X / Y)
    public float BorderBoxW => W;
    public float BorderBoxH => H;
    public float ContentX => BorderL + PadL;
    public float ContentY => BorderT + PadT;
    public float ContentW => MathF.Max(0, W - BorderL - BorderR - PadL - PadR);
    public float ContentH => MathF.Max(0, H - BorderT - BorderB - PadT - PadB);

    // inline formatting results
    public List<Fragment>? Fragments;    // for Inline / Text boxes (relative to the IFC root's border box)
    public LayoutBox? IfcRoot;           // the block container whose lines hold these fragments
    public List<LineBox>? Lines;         // for block containers with an inline formatting context
    public float FirstBaseline = float.NaN, LastBaseline = float.NaN;   // from the border-box top

    // scrolling
    public float ScrollW, ScrollH;       // scrollable overflow size (padding box extent incl. content)
    public bool IsScroller;
    /// <summary>Styled (<c>::-webkit-scrollbar</c>) scrollbar gutters (CSS px), included in BorderR / BorderB like Chrome
    /// reserves them between the border and the padding box.</summary>
    public float SbW, SbH;
    internal bool SbV, SbHz;             // overflow:auto needs the vertical / horizontal bar (decided by the last layout)
    internal int SbPass;

    // ── dirty / caching ──
    public bool TreeDirty = true;        // children list must be rebuilt
    public bool NeedsLayout = true;      // this box must lay out again
    public bool ChildNeedsLayout = true; // some descendant needs layout
    public bool IntrinsicDirty = true;
    public float MinContent, MaxContent; // cached intrinsic inline sizes (border box)
    public LayoutConstraint LastConstraint;
    public bool HasLastConstraint;
    public float LastW, LastH;

    // static position for out-of-flow boxes (in the parent's border-box space)
    public float StaticX, StaticY;
    public bool StaticFromInline;
    // [dom-layout] the static position of an out-of-flow child of a flex container: aligned in the content box as if it were
    // the sole flex item (applied by LayoutAbsolute once its size is known)
    internal bool StaticFlex, StaticRow, StaticMainEnd;
    internal float StaticAreaW, StaticAreaH;
    internal Css.Align StaticJustify, StaticAlign;

    // replaced content
    public float IntrinsicW = -1, IntrinsicH = -1, IntrinsicRatio;
    /// <summary>A replaced box with a natural aspect ratio but no natural size (an inline <c>&lt;svg&gt;</c> with a viewBox and no
    /// width / height): auto width fills the available width, its content contributions are 0 (Chrome).</summary>
    public bool SizelessRatio;

    // pseudo-elements / generated content
    public LayoutBox? BeforeBox, AfterBox, GeneratedTextBox;
    /// <summary>[dom-layout] The ::marker of a list item: inside → an inline box first in its children; outside → a block
    /// kept out of the children, placed beside the first line (Layout/Markers.cs).</summary>
    public LayoutBox? MarkerBox;
    /// <summary>[dom-layout] A ::marker drawn as a shape (Chrome's symbol markers): 1 disc, 2 circle, 3 square,
    /// 4 disclosure-open, 5 disclosure-closed; 0 a text marker.</summary>
    internal byte MarkerSymbol;
    internal float MarkerAscent;                 // a list item's outside text marker: its first line's ascent is at least this
    public Element? PseudoOwner;
    public string? GeneratedText;
    /// <summary>[css] The ::first-letter box of a block container (an inline box holding the first letter of its first text).</summary>
    public LayoutBox? FirstLetterBox;
    /// <summary>[css] A text box whose first characters went to its block's ::first-letter box: the text starts after them.</summary>
    public int TextSkip;

    // margin collapsing results (block layout)
    public Strut EscTop, EscBottom;
    public bool CollapsesThrough;
    internal bool IsSplitInColumns;              // a multi-column box moved parts of it into other columns
    public bool HeightDefinite;          // the content height was known before laying out the children

    // ── [dom-layout] tables (Layout/TableLayout.cs, Layout/TableBorders.cs, Paint/TablePaint.cs) ──
    public TableRole Role;                       // the table-internal role of the box (None outside tables)
    internal TableData? Table;                   // a table box: its grid + layout results
    internal int CellRow, CellCol, CellRowSpan = 1, CellColSpan = 1;   // a cell's slot in its table's grid
    internal float CellShift;                    // a cell: vertical-align offset applied to its content
    internal float ContentBlockH;                // block size of the content of the last layout (before stretching)
    internal bool CollapsedBorders;              // its border widths come from the collapsed-border model (CBT…CBL)
    internal float CBT, CBR, CBB, CBL;

    // ── [dom-layout] floats (Layout/Floats.cs) ──
    internal float BfcX, BfcY;                   // border-box origin in its block formatting context (estimated before its layout)
    internal bool HasFloats;                     // floats were placed inside it (within its BFC) by its last layout
    internal bool FloatLayout;                   // its last layout depended on the float context (no layout cache)
    public bool IsFloat => !OutOfFlow && Kind != BoxKind.Text && Style.Float != Css.Float.None;
    internal Css.Affine2? Ortho;                 // [dom-layout] an orthogonal (vertical) flow root: its children's logical → physical map
    internal float StickyX, StickyY;             // [dom-layout] position: sticky offset for the current scroll positions (Layout/Sticky.cs)

    // flex / grid item results
    public int GridRow, GridCol, GridRowSpan = 1, GridColSpan = 1;
    public float[]? GridColumnSizes, GridRowSizes;

    // ── incremental layout ──
    public LayoutConstraint MeasureConstraint;  // flex / grid measuring passes (separate from the final layout)
    public bool HasMeasure;
    public float MeasureW, MeasureH, MeasureFirstBaseline, MeasureLastBaseline;
    public bool LastInFlowBlock;                // how the box was last laid out (relayout roots re-run it the same way)
    public bool IsRelayoutRoot;
    internal bool FixedDeferred;
    internal float ContentMin; internal bool ContentMinValid;   // ContentMinContent cache (valid while the intrinsic sizes are)                // queued in BlockLayout's deferred fixed boxes                 // registered in LayoutEngine's relayout roots

    // ── incremental paint (Paint.Painter) ──
    internal bool PaintDirty, SubtreePaintDirty;          // own painting / layout changed; something below changed
    internal bool StructureDirty;                         // stacking / positioning / children changed (paint order lists)
    internal int RepaintStamp = -1, SubtreeStamp = -1, StructStamp = -1;   // painter build frame when they last applied
    internal object? Unit;                                // the painter's paint unit (stacking context / positioned box)

    // ── paint state (Paint.Painter pre-pass) ──
    internal Affine2 PL = Affine2.Identity;   // paint layer (nearest transform) → device px; layer units = CSS px × dpr
    internal float POx, POy;                  // border-box origin in the layer (CSS px)
    internal float CX0, CY0, CX1, CY1, CR;    // device clip of the box itself (CR: rounded clip radius, device px)
    internal float IX0, IY0, IX1, IY1, IR;    // device clip of its in-flow content (overflow clip)
    internal float PAlpha = 1;                // accumulated opacity
    internal float[]? PFilter;                // accumulated colour-matrix filter
    internal bool PAnim;                      // [casino] it or an ancestor animates now (Painter: its instances skip the static-run rasters)
    // [scroll] composited scrolling (Painter.Nodes.cs): the translation node its paint context lives in (0: device space;
    // else POx / POy, the clips and the matrix above are in that node's space — device px without the node's scroll / sticky
    // offset). ushort: NewNode caps ids at 65,535.
    internal ushort SNode;
    // [scroll] the rest of the node state lives in Nx, allocated only on the few boxes that need it (unit roots, node owners,
    // boxes with styled scrollbars): carried inline on every box (+64 B) it put check_dom_components' list2k mount (2,000
    // rows created and dropped, GC included) in its slow GC mode every run
    internal NodeExtra? Nx;
    /// <summary>[scroll] The node it owns (a composited scroller / sticky box), else 0.</summary>
    internal int NodeId
    {
        get => Nx?.NodeId ?? 0; set
        {
            if (value != 0 || Nx != null)
                (Nx ??= new NodeExtra()).NodeId = value;
        }
    }
    /// <summary>[scroll] The frame a box painted as part of this unit's own content was last repainted (unit roots only).</summary>
    internal int OwnStamp
    {
        get => Nx?.OwnStamp ?? -1; set => (Nx ??= new NodeExtra()).OwnStamp = value;
    }

    public override string ToString() => (Element?.ToString() ?? (TextNode != null ? "#text" : Pseudo != null ? "::" + Pseudo : "anon")) + $" [{X},{Y} {W}x{H}]";

    /// <summary>Is this box a scroll container / overflow clip?</summary>
    public bool ClipsOverflow => Style.OverflowX != Overflow.Visible || Style.OverflowY != Overflow.Visible || Style.ContainPaint;   // ([scroll] contain: paint clips)
}

/// <summary>[scroll] Composited-scrolling state that only a few boxes need (Paint/Painter.Nodes.cs): the node a box owns,
/// a unit root's OwnStamp, when a clip from outside its node made it stop compositing (retried later), and where its styled
/// scrollbars sit in the display list — the unit painting them, their offset in its range, count, the border box they were
/// painted for (device px) and the scroll offset they show.</summary>
internal sealed class NodeExtra
{
    internal int NodeId, OwnStamp = -1;
    internal int NodeBadFrame = int.MinValue, NodeBadCount;
    internal object? SbUnit;
    internal int SbOff, SbCount = -1, SbFrame = -1;
    internal float SbRX, SbRY, SbRW, SbRH, SbScrollX, SbScrollY;
}

internal readonly struct LayoutConstraint : IEquatable<LayoutConstraint>
{
    public readonly float AvailW, CbW, CbH;           // CbH NaN = indefinite
    public readonly float FixedW, FixedH;             // NaN unless the parent forces a border-box size (flex / grid / stretch)
    public LayoutConstraint(float availW, float cbW, float cbH, float fixedW = float.NaN, float fixedH = float.NaN)
    {
        AvailW = availW;
        CbW = cbW;
        CbH = cbH;
        FixedW = fixedW;
        FixedH = fixedH;
    }
    private static bool Eq(float a, float b) => a == b || (float.IsNaN(a) && float.IsNaN(b));
    public bool Equals(LayoutConstraint o) => Eq(AvailW, o.AvailW) && Eq(CbW, o.CbW) && Eq(CbH, o.CbH) && Eq(FixedW, o.FixedW) && Eq(FixedH, o.FixedH);
    public override bool Equals(object? obj) => obj is LayoutConstraint c && Equals(c);
    public override int GetHashCode() => HashCode.Combine(AvailW, CbW, CbH, FixedW, FixedH);
}

/// <summary>A line of an inline formatting context.</summary>
internal sealed class LineBox
{
    public float Top, Height, Baseline, Width, Left;
    public List<(LayoutBox box, int frag)> Items = new();
}

/// <summary>Collapsing margins: the largest positive and the most negative margin seen.</summary>
internal struct Strut
{
    public float Pos, Neg;
    public void Add(float m)
    {
        if (m > 0)
            Pos = MathF.Max(Pos, m);
        else
            Neg = MathF.Min(Neg, m);
    }
    public void Add(Strut s)
    {
        Pos = MathF.Max(Pos, s.Pos);
        Neg = MathF.Min(Neg, s.Neg);
    }
    public float Value => Pos + Neg;
    public static Strut Of(float m)
    {
        var s = new Strut();
        s.Add(m);
        return s;
    }
}

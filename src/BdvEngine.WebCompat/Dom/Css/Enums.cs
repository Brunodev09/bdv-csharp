namespace BdvEngine.Dom.Css;

internal enum Display : byte
{
    None, Inline, Block, InlineBlock, Flex, InlineFlex, Grid, InlineGrid, FlowRoot, Contents, ListItem,
    Table, InlineTable, TableRow, TableCell, TableRowGroup, TableHeaderGroup, TableFooterGroup, TableColumn, TableColumnGroup, TableCaption,
}

internal enum Position : byte
{
    Static, Relative, Absolute, Fixed, Sticky
}
internal enum BoxSizing : byte
{
    ContentBox, BorderBox
}
internal enum Overflow : byte
{
    Visible, Hidden, Clip, Scroll, Auto
}
internal enum Visibility : byte
{
    Visible, Hidden, Collapse
}
internal enum BorderStyle : byte
{
    None, Hidden, Dotted, Dashed, Solid, Double, Groove, Ridge, Inset, Outset
}
internal enum FlexDirection : byte
{
    Row, RowReverse, Column, ColumnReverse
}
internal enum FlexWrap : byte
{
    NoWrap, Wrap, WrapReverse
}

/// <summary>justify-content / align-* values (one enum for all box-alignment properties).</summary>
internal enum Align : byte
{
    Auto, Normal, Stretch, FlexStart, FlexEnd, Start, End, Center, SpaceBetween, SpaceAround, SpaceEvenly,
    Baseline, LastBaseline, SelfStart, SelfEnd, Left, Right, Legacy,
}

internal enum GridAutoFlow : byte
{
    Row, Column, RowDense, ColumnDense
}
internal enum VAlign : byte
{
    Baseline, Sub, Super, TextTop, TextBottom, Middle, Top, Bottom, Length
}
internal enum TextAlign : byte
{
    Start, End, Left, Right, Center, Justify, MatchParent
}
internal enum TextTransform : byte
{
    None, Uppercase, Lowercase, Capitalize, FullWidth
}
internal enum WhiteSpace : byte
{
    Normal, NoWrap, Pre, PreWrap, PreLine, BreakSpaces
}
internal enum WordBreak : byte
{
    Normal, BreakAll, KeepAll, BreakWord
}
internal enum OverflowWrap : byte
{
    Normal, BreakWord, Anywhere
}
internal enum FontStyle : byte
{
    Normal, Italic, Oblique
}
internal enum PointerEvents : byte
{
    Auto, None, All, VisiblePainted, Visible, Painted, Fill, Stroke
}
internal enum ImageRendering : byte
{
    Auto, Pixelated, CrispEdges, Smooth, HighQuality
}
internal enum ObjectFit : byte
{
    Fill, Contain, Cover, None, ScaleDown
}
internal enum TextOverflow : byte
{
    Clip, Ellipsis
}
internal enum Float : byte
{
    None, Left, Right
}
/// <summary>[dom-layout] clear (CSS 2.1 §9.5.2).</summary>
internal enum Clear : byte
{
    None, Left, Right, Both
}
internal enum Isolation : byte
{
    Auto, Isolate
}
internal enum ScrollbarWidth : byte
{
    Auto, Thin, None
}
internal enum UserSelect : byte
{
    Auto, None, Text, All, Contain
}
internal enum Appearance : byte
{
    None, Auto
}

[Flags]
internal enum TextDeco : byte
{
    None = 0, Underline = 1, Overline = 2, LineThrough = 4
}

internal enum BgBox : byte
{
    BorderBox, PaddingBox, ContentBox, Text
}
internal enum BgRepeat : byte
{
    Repeat, NoRepeat, Space, Round
}

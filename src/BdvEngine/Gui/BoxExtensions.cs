namespace BdvEngine.Gui;

/// <summary>
/// Fluent setters for <see cref="Box"/> and every widget derived from it. They return the same
/// type, so chains keep the concrete widget:
/// <code>
/// var buy = new Box("Buy").Class("btn primary").Size(120, 36).OnClick(Buy).Tooltip("Costs 40 gold");
/// var row = new Box().Row(gap: 8).Align(FlexAlign.Center).With(icon, label, buy);
/// </code>
/// Anything not covered here: <c>.Css("prop: value; ...")</c> takes any property
/// <see cref="CssParser"/> knows, and <c>.Style</c> is the raw <see cref="UiStyle"/>.
/// </summary>
public static class BoxExtensions
{
    // ── style plumbing ──
    public static T Css<T>(this T b, string declarations) where T : Box
    {
        b.Style.AddCss(declarations);
        return b;
    }
    public static T Class<T>(this T b, string classes) where T : Box
    {
        b.Classes = string.IsNullOrEmpty(b.Classes) ? classes : b.Classes + " " + classes;
        return b;
    }
    public static T Styled<T>(this T b, Action<UiStyle> edit) where T : Box
    {
        edit(b.Style);
        return b;
    }
    public static T Named<T>(this T b, string name) where T : Box
    {
        b.Name = name;
        return b;
    }
    public static T SetText<T>(this T b, string? text) where T : Box
    {
        b.Text = text;
        return b;
    }

    // ── position & size ──
    public static T At<T>(this T b, float x, float y) where T : Box
    {
        b.X = x;
        b.Y = y;
        return b;
    }
    /// <summary>Anchor preset + offset (e.g. <c>.At(Anchor.BottomCenter, 0, -24)</c>).</summary>
    public static T At<T>(this T b, Anchor anchor, float x = 0, float y = 0) where T : Box
    {
        b.AnchorTo(anchor);
        b.X = x;
        b.Y = y;
        return b;
    }
    /// <summary>Fill the parent (minus an inset on every side).</summary>
    public static T Fill<T>(this T b, float inset = 0) where T : Box
    {
        b.AnchorTo(Anchor.StretchAll);
        b.X = b.Y = inset;
        b.Width = b.Height = inset;
        return b;
    }
    public static T Size<T>(this T b, Sizing w, Sizing h) where T : Box
    {
        b.Style.Width = w;
        b.Style.Height = h;
        return b;
    }
    public static T W<T>(this T b, Sizing w) where T : Box
    {
        b.Style.Width = w;
        return b;
    }
    public static T H<T>(this T b, Sizing h) where T : Box
    {
        b.Style.Height = h;
        return b;
    }
    public static T MinSize<T>(this T b, float w, float h) where T : Box
    {
        b.Style.MinWidth = w;
        b.Style.MinHeight = h;
        return b;
    }
    public static T MaxSize<T>(this T b, float w, float h) where T : Box
    {
        b.Style.MaxWidth = w <= 0 ? float.PositiveInfinity : w;
        b.Style.MaxHeight = h <= 0 ? float.PositiveInfinity : h;
        return b;
    }
    /// <summary>CSS <c>flex: n</c> — take a share of the parent's leftover space.</summary>
    public static T Grow<T>(this T b, float n = 1) where T : Box
    {
        b.Style.Grow = n;
        return b;
    }
    /// <summary>Take this box out of the parent's flow (positioned by its anchors/X/Y).</summary>
    public static T Absolute<T>(this T b) where T : Box
    {
        b.Style.Absolute = true;
        return b;
    }

    // ── layout ──
    public static T Row<T>(this T b, float gap = 0) where T : Box
    {
        b.Style.Layout = UiLayout.Row;
        b.Style.Gap = gap;
        return b;
    }
    public static T Column<T>(this T b, float gap = 0) where T : Box
    {
        b.Style.Layout = UiLayout.Column;
        b.Style.Gap = gap;
        return b;
    }
    public static T Grid<T>(this T b, int columns, float gap = 0) where T : Box
    {
        b.Style.Layout = UiLayout.Grid;
        b.Style.Columns = columns;
        b.Style.Gap = gap;
        return b;
    }
    public static T Stack<T>(this T b) where T : Box
    {
        b.Style.Layout = UiLayout.Stack;
        return b;
    }
    public static T Gap<T>(this T b, float gap) where T : Box
    {
        b.Style.Gap = gap;
        return b;
    }
    public static T Pad<T>(this T b, float all) where T : Box
    {
        b.Style.Padding = Insets.All(all);
        return b;
    }
    public static T Pad<T>(this T b, float vertical, float horizontal) where T : Box
    {
        b.Style.Padding = Insets.VH(vertical, horizontal);
        return b;
    }
    public static T Pad<T>(this T b, float top, float right, float bottom, float left) where T : Box
    {
        b.Style.Padding = new Insets(top, right, bottom, left);
        return b;
    }
    public static T Margin<T>(this T b, float all) where T : Box
    {
        b.Style.Margin = Insets.All(all);
        return b;
    }
    public static T Margin<T>(this T b, float top, float right, float bottom, float left) where T : Box
    {
        b.Style.Margin = new Insets(top, right, bottom, left);
        return b;
    }
    public static T Justify<T>(this T b, FlexJustify j) where T : Box
    {
        b.Style.Justify = j;
        return b;
    }
    public static T Align<T>(this T b, FlexAlign a) where T : Box
    {
        b.Style.AlignItems = a;
        return b;
    }
    public static T AlignSelf<T>(this T b, FlexAlign a) where T : Box
    {
        b.Style.AlignSelf = a;
        return b;
    }
    /// <summary>Centre children on both axes (flex) / centre the text.</summary>
    public static T Center<T>(this T b) where T : Box
    {
        b.Style.Justify = FlexJustify.Center;
        b.Style.AlignItems = FlexAlign.Center;
        b.Style.TextAlign = BdvEngine.TextAlign.Center;
        b.Style.VerticalAlign = TextVAlign.Middle;
        return b;
    }
    public static T WrapItems<T>(this T b) where T : Box
    {
        b.Style.FlexWrap = true;
        return b;
    }
    public static T Scroll<T>(this T b) where T : Box
    {
        b.Style.Overflow = Overflow.Scroll;
        return b;
    }
    public static T Clip<T>(this T b) where T : Box
    {
        b.Style.Overflow = Overflow.Hidden;
        return b;
    }

    // ── visuals ──
    public static T Bg<T>(this T b, Paint paint) where T : Box
    {
        b.Style.Background = paint;
        return b;
    }
    public static T Bg<T>(this T b, string css) where T : Box
    {
        b.Style.Background = CssParser.ParsePaint(css);
        return b;
    }
    public static T Gradient<T>(this T b, float angleDeg, Color from, Color to) where T : Box
    {
        b.Style.Background = Paint.Linear(angleDeg, from, to);
        return b;
    }
    public static T Border<T>(this T b, float width, Color color) where T : Box
    {
        b.Style.BorderWidth = width;
        b.Style.BorderColor = color;
        return b;
    }
    public static T Radius<T>(this T b, float r) where T : Box
    {
        b.Style.Radius = r;
        return b;
    }
    public static T Radius<T>(this T b, float tl, float tr, float br, float bl) where T : Box
    {
        b.Style.Radius = new CornerRadii(tl, tr, br, bl);
        return b;
    }
    public static T Shadow<T>(this T b, float x, float y, float blur, Color color, float spread = 0) where T : Box
        => AddShadow(b, new Shadow(x, y, blur, color, spread));
    public static T Glow<T>(this T b, Color color, float blur = 12, float spread = 0) where T : Box
        => AddShadow(b, Gui.Shadow.Glow(color, blur, spread));
    public static T InnerGlow<T>(this T b, Color color, float blur = 12, float spread = 0) where T : Box
        => AddShadow(b, Gui.Shadow.Inner(color, blur, spread));
    private static T AddShadow<T>(T b, Shadow s) where T : Box
    {
        var cur = b.Style.Shadows;
        if (cur == null)
            b.Style.Shadows = new[] { s };
        else
        {
            var n = new Shadow[cur.Length + 1];
            Array.Copy(cur, n, cur.Length);
            n[^1] = s;
            b.Style.Shadows = n;
        }
        return b;
    }
    public static T Outline<T>(this T b, float width, Color color, float offset = 0) where T : Box
    {
        b.Style.OutlineWidth = width;
        b.Style.OutlineColor = color;
        b.Style.OutlineOffset = offset;
        return b;
    }
    public static T Opacity<T>(this T b, float o) where T : Box
    {
        b.Style.Opacity = o;
        return b;
    }
    /// <summary>Background image with a fit mode (contain/cover/stretch/center).</summary>
    public static T Image<T>(this T b, Texture tex, ImageFit fit = ImageFit.Contain, Color? tint = null) where T : Box
    {
        b.Style.Image = tex;
        b.Style.ImageFit = fit;
        if (tint.HasValue)
            b.Style.ImageTint = tint;
        return b;
    }
    /// <summary>Nine-slice background: <paramref name="slice"/> in source px, corners drawn at slice × scale.</summary>
    public static T NineSlice<T>(this T b, Texture tex, Insets slice, float scale = 1f, Color? tint = null) where T : Box
    {
        b.Style.Image = tex;
        b.Style.ImageFit = ImageFit.NineSlice;
        b.Style.ImageSlice = slice;
        b.Style.ImageSliceScale = scale;
        if (tint.HasValue)
            b.Style.ImageTint = tint;
        return b;
    }
    public static T Uv<T>(this T b, UvRect uv) where T : Box
    {
        b.Style.ImageUv = uv;
        return b;
    }
    public static T Transition<T>(this T b, float seconds) where T : Box
    {
        b.Style.Transition = seconds;
        return b;
    }

    // ── text ──
    public static T Font<T>(this T b, string? family, float size = 0, int weight = 0) where T : Box
    {
        if (family != null)
            b.Style.FontFamily = family;
        if (size > 0)
            b.Style.FontSize = size;
        if (weight > 0)
            b.Style.FontWeight = weight;
        return b;
    }
    public static T FontSize<T>(this T b, float size) where T : Box
    {
        b.Style.FontSize = size;
        return b;
    }
    public static T Bold<T>(this T b, int weight = 700) where T : Box
    {
        b.Style.FontWeight = weight;
        return b;
    }
    public static T TextColor<T>(this T b, Color c) where T : Box
    {
        b.Style.Color = c;
        return b;
    }
    public static T LetterSpacing<T>(this T b, float px) where T : Box
    {
        b.Style.LetterSpacing = px;
        return b;
    }
    public static T Uppercase<T>(this T b) where T : Box
    {
        b.Style.TextTransform = TextTransform.Uppercase;
        return b;
    }
    public static T AlignText<T>(this T b, BdvEngine.TextAlign a, TextVAlign v = TextVAlign.Top) where T : Box
    {
        b.Style.TextAlign = a;
        b.Style.VerticalAlign = v;
        return b;
    }
    public static T NoWrap<T>(this T b) where T : Box
    {
        b.Style.TextWrap = false;
        return b;
    }
    public static T Ellipsis<T>(this T b, int maxLines = 1) where T : Box
    {
        b.Style.Ellipsis = true;
        if (maxLines > 1)
            b.Style.MaxLines = maxLines;
        else
            b.Style.TextWrap = false;
        return b;
    }
    public static T TextShadow<T>(this T b, float x, float y, float blur, Color color) where T : Box
    {
        b.Style.TextShadow = new Shadow(x, y, blur, color);
        return b;
    }
    public static T TextOutline<T>(this T b, float width, Color color) where T : Box
    {
        b.Style.TextOutlineWidth = width;
        b.Style.TextOutlineColor = color;
        return b;
    }
    public static T TextGlow<T>(this T b, Color color, float blur = 8) where T : Box
    {
        b.Style.TextGlow = Gui.Shadow.Glow(color, blur);
        return b;
    }
    public static T Rich<T>(this T b, bool rich = true) where T : Box
    {
        b.Style.Rich = rich;
        return b;
    }

    // ── state styles ──
    public static T Hover<T>(this T b, string css) where T : Box
    {
        (b.Style.Hover ??= new UiStyle()).AddCss(css);
        return b;
    }
    public static T Pressed<T>(this T b, string css) where T : Box
    {
        (b.Style.Active ??= new UiStyle()).AddCss(css);
        return b;
    }
    public static T WhenSelected<T>(this T b, string css) where T : Box
    {
        (b.Style.Selected ??= new UiStyle()).AddCss(css);
        return b;
    }
    public static T WhenDisabled<T>(this T b, string css) where T : Box
    {
        (b.Style.Disabled ??= new UiStyle()).AddCss(css);
        return b;
    }
    public static T WhenFocused<T>(this T b, string css) where T : Box
    {
        (b.Style.Focus ??= new UiStyle()).AddCss(css);
        return b;
    }
    public static T WhenDropOk<T>(this T b, string css) where T : Box
    {
        (b.Style.DropOk ??= new UiStyle()).AddCss(css);
        return b;
    }
    public static T WhenDropBad<T>(this T b, string css) where T : Box
    {
        (b.Style.DropBad ??= new UiStyle()).AddCss(css);
        return b;
    }

    // ── behaviour ──
    public static T OnClick<T>(this T b, Action a) where T : Box
    {
        b.Click = _ => a();
        return b;
    }
    public static T OnClick<T>(this T b, Action<PointerEvent> a) where T : Box
    {
        b.Click = a;
        return b;
    }
    public static T OnRightClick<T>(this T b, Action a) where T : Box
    {
        b.RightClick = _ => a();
        return b;
    }
    public static T OnRightClick<T>(this T b, Action<PointerEvent> a) where T : Box
    {
        b.RightClick = a;
        return b;
    }
    public static T OnHover<T>(this T b, Action? enter, Action? exit = null) where T : Box
    {
        b.HoverEnter = enter;
        b.HoverExit = exit;
        return b;
    }
    public static T OnUpdate<T>(this T b, Action<Box, float> tick) where T : Box
    {
        b.Tick = tick;
        return b;
    }
    public static T Tooltip<T>(this T b, string text) where T : Box
    {
        b.TooltipText = text;
        return b;
    }
    public static T Tooltip<T>(this T b, Func<Element?> build) where T : Box
    {
        b.TooltipBuilder = build;
        return b;
    }
    public static T Draggable<T>(this T b, Func<DragStartInfo, DragPayload?> start) where T : Box
    {
        b.OnDragStart = start;
        return b;
    }
    public static T DropTarget<T>(this T b, Func<DragPayload, bool> accepts, Action<DragPayload> onDrop) where T : Box
    {
        b.AcceptsDrop = accepts;
        b.OnDrop = onDrop;
        return b;
    }
    public static T Focusable<T>(this T b, bool focusable = true) where T : Box
    {
        b.Focusable = focusable;
        return b;
    }
    public static T Disabled<T>(this T b, bool disabled = true) where T : Box
    {
        b.Enabled = !disabled;
        return b;
    }
    public static T Select<T>(this T b, bool selected = true) where T : Box
    {
        b.Selected = selected;
        return b;
    }
    /// <summary>Never take the pointer (CSS <c>pointer-events: none</c>).</summary>
    public static T NoPointer<T>(this T b) where T : Box
    {
        b.Style.PointerEvents = false;
        return b;
    }
    /// <summary>Always take the pointer, even when painting nothing.</summary>
    public static T BlockPointer<T>(this T b) where T : Box
    {
        b.Style.PointerEvents = true;
        return b;
    }

    // ── children ──
    /// <summary>Add children and return the parent (for nesting in one expression).</summary>
    public static T With<T>(this T b, params Element[] children) where T : Box
    {
        foreach (var c in children)
            b.Add(c);
        return b;
    }
}

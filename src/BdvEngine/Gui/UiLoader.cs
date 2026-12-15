using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace BdvEngine.Gui;

/// <summary>
/// JSON → <see cref="Element"/> tree builder. Supported node types:
/// <list type="bullet">
///   <item><c>Panel</c> / <c>Div</c> — plain absolute container.</item>
///   <item><c>Row</c> — <see cref="FlexContainer"/> with row flow.</item>
///   <item><c>Column</c> — <see cref="FlexContainer"/> with column flow.</item>
///   <item><c>Section</c> — Column preset with background + padding + border.</item>
///   <item><c>Grid</c> / <c>Table</c> — <see cref="GridContainer"/>.</item>
///   <item><c>Label</c>, <c>Button</c>, <c>ProgressBar</c>, <c>ScrollView</c>.</item>
/// </list>
/// Styled (CSS-like) node types — every style key below, plus <c>"css"</c> for anything else:
/// <list type="bullet">
///   <item><c>Box</c> — the styled div (<c>"layout": "row" | "column" | "grid" | "stack"</c>).</item>
///   <item><c>Text</c> — a Box with text content.</item>
///   <item><c>Image</c> with an <c>"image"</c> key — a Box showing a texture (<c>"imageFit"</c>);
///         <c>"image": "icon:Sword"</c> uses a <see cref="PlaceholderIcons"/> icon.</item>
///   <item><c>UiButton</c>, <c>ResourceBar</c>, <c>SkillSlot</c>, <c>InventoryGrid</c>,
///         <c>EquipmentSlot</c>, <c>Compass</c>, <c>ItemIcon</c>.</item>
/// </list>
/// Styled nodes keep their <c>"class"</c> names at runtime, so the Root's CSS rules
/// (<see cref="Root.Styles"/>, e.g. a watched .css file) style them too.
/// The loader is stateless; <see cref="Load"/> and <see cref="Build"/>
/// can be called any number of times (used by <see cref="HotReloadableUi"/>
/// for live reloads).
/// </summary>
public static class UiLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // .NET 10 file-based programs (every sketch) turn reflection-based System.Text.Json off by
        // default; an explicit resolver keeps JSON UIs loading there.
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    public static Element Load(string path, Font? font, UiEventRegistry events, UiStyleSheet? styles = null)
    {
        var json = File.ReadAllText(path);
        var node = JsonSerializer.Deserialize<UiNode>(json, Options)
                   ?? throw new InvalidDataException($"empty JSON: {path}");
        return Build(node, font, events, styles);
    }

    /// <summary>Build a tree from a JSON string (same schema as <see cref="Load"/>).</summary>
    public static Element FromJson(string json, UiEventRegistry events, UiStyleSheet? styles = null, Font? font = null)
    {
        var node = JsonSerializer.Deserialize<UiNode>(json, Options) ?? throw new InvalidDataException("empty UI JSON");
        return Build(node, font, events, styles);
    }

    public static Element Build(UiNode node, Font? font, UiEventRegistry events, UiStyleSheet? styles = null)
    {
        styles?.Apply(node);

        Element el;
        switch (node.Type)
        {
            case "Panel":
            case "Div":
                el = MakeContainer(node);
                break;

            case "Row":
                el = MakeFlex(node, FlexDirection.Row);
                break;
            case "Column":
                el = MakeFlex(node, FlexDirection.Column);
                break;
            case "Section":
                var sec = MakeFlex(node, FlexDirection.Column);
                // Section = Column with a subtle default backdrop so
                // it reads as a card. Node-supplied Background wins.
                if (sec is Panel sp && !sp.Background.HasValue)
                    sp.Background = ParseColor("#0F1218EB");
                el = sec;
                break;

            case "Grid":
            case "Table":
                el = MakeGrid(node);
                break;

            case "Label":
                var lbl = new Label(node.X, node.Y, node.Text ?? "");
                if (node.Scale.HasValue)
                    lbl.Scale = node.Scale.Value;
                if (node.Color != null)
                    lbl.TextColor = ParseColor(node.Color);
                if (node.Align != null)
                    lbl.Align = ParseAlign(node.Align);
                if (node.Wrap == true)
                    lbl.WordWrap = true;
                if (node.AutoFit == false)
                    lbl.NoAutoFit();
                if (node.Rich == true)
                    lbl.RichText = true;
                if (font != null)
                    lbl.Font = font;
                lbl.Width = node.Width;
                lbl.Height = node.Height;
                el = lbl;
                break;

            case "Button":
                var btn = new Button(node.X, node.Y, node.Width, node.Height, node.Text ?? "");
                if (font != null)
                    btn.WithFont(font, node.Scale ?? 0.22f);
                if (node.OnClick != null)
                    btn.OnClick(events.Get(node.OnClick));
                if (node.ColorIdle != null
                 || node.ColorHover != null
                 || node.ColorPressed != null)
                {
                    var idle = node.ColorIdle != null ? ParseColor(node.ColorIdle) : btn.BgIdle;
                    var hover = node.ColorHover != null ? ParseColor(node.ColorHover) : btn.BgHover;
                    var pressed = node.ColorPressed != null ? ParseColor(node.ColorPressed) : btn.BgPressed;
                    btn.WithColors(idle, hover, pressed);
                }
                el = btn;
                break;

            case "ProgressBar":
                var pb = new ProgressBar(node.X, node.Y, node.Width, node.Height, node.Max ?? 100f);
                if (font != null)
                    pb.WithFont(font, node.Scale ?? 0.18f);
                if (node.Fill != null)
                    pb.WithFill(ParseColor(node.Fill));
                if (node.Value.HasValue)
                    pb.Value = node.Value.Value;
                if (node.Text != null)
                    pb.Label = node.Text;
                el = pb;
                break;

            case "ScrollView":
                var sv = new ScrollView(node.X, node.Y, node.Width, node.Height);
                if (node.ContentHeight.HasValue)
                    sv.ContentHeight = node.ContentHeight.Value;
                el = sv;
                break;

            // ── styled widgets ──
            case "Box":
                el = Styled(new Box(), node, events);
                break;
            case "Text":
                el = Styled(new Box(node.Text ?? ""), node, events);
                break;
            case "Image" when node.Image != null:
            case "Img":
                {
                    var b = new Box();
                    var tex = ResolveTexture(node.Image);
                    if (tex != null)
                    {
                        b.Style.Image = tex;
                        b.Style.ImageFit = ImageFit.Contain;
                    }
                    el = Styled(b, node, events);
                    break;
                }
            case "UiButton":
                el = Styled(new UiButton(node.Text ?? "", node.Class?.Contains("primary") == true), node, events);
                break;
            case "ResourceBar":
            case "Bar":
                {
                    var bar = new ResourceBar(node.Width > 0 ? node.Width : 220, node.Height > 0 ? node.Height : 20) { Max = node.Max ?? 100 };
                    if (node.Fill != null)
                        bar.Fill = CssParser.ParsePaint(node.Fill);
                    if (node.Text != null)
                        bar.Label = node.Text;
                    bar.Set(node.Value ?? bar.Max, instant: true);
                    el = Styled(bar, node, events);
                    break;
                }
            case "SkillSlot":
                {
                    var slot = new SkillSlot(ResolveTexture(node.Image), node.Text, node.Width > 0 ? node.Width : 56);
                    el = Styled(slot, node, events);
                    break;
                }
            case "ItemIcon":
                {
                    var icon = new ItemIcon(ResolveTexture(node.Image)!, (int)(node.Value ?? 1));
                    el = Styled(icon, node, events);
                    break;
                }
            case "InventoryGrid":
                el = Styled(new InventoryGrid(node.Columns ?? 8, node.Rows ?? 5, node.CellSize ?? 48), node, events);
                break;
            case "EquipmentSlot":
                {
                    var es = new EquipmentSlot(node.Kind ?? "", node.Width > 0 ? node.Width : 64, node.Height > 0 ? node.Height : 64)
                    {
                        Placeholder = node.Text
                    };
                    if (node.Image != null)
                        es.PlaceholderIcon = ResolveTexture(node.Image);
                    el = Styled(es, node, events);
                    break;
                }
            case "Compass":
                el = Styled(new CompassStrip(node.Width > 0 ? node.Width : 520, node.Height > 0 ? node.Height : 36), node, events);
                break;

            default:
                throw new InvalidDataException($"unknown UI node type: '{node.Type}'");
        }

        if (node.Anchor != null)
            el.AnchorTo(ParseAnchor(node.Anchor));
        if (node.Visible.HasValue)
            el.Visible = node.Visible.Value;
        if (node.Pickable.HasValue)
            el.Pickable = node.Pickable.Value;
        if (node.Name != null)
            el.Name = node.Name;

        // ── Child sizing hints so a flex/grid parent can size this
        //    child on either axis without the child having to know
        //    what kind of container it lives in.
        if (node.Size != null)
            el.SizeSpec = Sizing.Parse(node.Size);
        if (node.W != null)
            el.WidthSpec = Sizing.Parse(node.W);
        if (node.H != null)
            el.HeightSpec = Sizing.Parse(node.H);
        if (node.Flex.HasValue)
            el.WidthSpec = el.HeightSpec = Sizing.Flex(node.Flex.Value);
        if (el is Box sb)
        {
            // styled boxes size from their style: mirror the hints there
            if (node.Size != null)
            {
                sb.Style.Width = Sizing.Parse(node.Size);
                sb.Style.Height = Sizing.Parse(node.Size);
            }
            if (node.W != null)
                sb.Style.Width = Sizing.Parse(node.W);
            if (node.H != null)
                sb.Style.Height = Sizing.Parse(node.H);
            if (node.Flex.HasValue)
                sb.Style.Grow = node.Flex.Value;
            if (node.Css != null)
                sb.Css(node.Css);   // raw CSS wins over the shorthand keys
        }

        if (node.Children != null)
        {
            foreach (var child in node.Children)
            {
                var childEl = Build(child, font, events, styles);
                if (el is ScrollView svParent)
                    svParent.Add(childEl);
                else
                    el.Add(childEl);
            }
        }
        return el;
    }

    // ── Styled widgets ──────────────────────────────────────────

    /// <summary>Apply a node's style keys to a styled box.</summary>
    public static T Styled<T>(T b, UiNode n, UiEventRegistry events) where T : Box
    {
        var st = b.Style;
        b.X = n.X;
        b.Y = n.Y;
        if (n.Width > 0)
            st.Width = n.Width;
        if (n.Height > 0)
            st.Height = n.Height;
        if (n.Class != null)
            b.Classes = n.Class;
        if (n.Layout != null)
        {
            st.Layout = n.Layout.ToLowerInvariant() switch
            {
                "row" => UiLayout.Row,
                "column" or "col" => UiLayout.Column,
                "grid" => UiLayout.Grid,
                "stack" => UiLayout.Stack,
                _ => UiLayout.Absolute,
            };
        }
        if (n.Gap.HasValue)
            st.Gap = n.Gap.Value;
        if (n.GapRow.HasValue)
            st.RowGap = n.GapRow.Value;
        if (n.GapCol.HasValue)
            st.Gap = n.GapCol.Value;
        if (n.Justify != null)
            st.Justify = ParseJustify(n.Justify);
        if (n.Align != null)
        {
            if (st.Layout is UiLayout.Row or UiLayout.Column or UiLayout.Stack or UiLayout.Grid)
                st.AlignItems = ParseFlexAlign(n.Align);
            else if (Enum.TryParse<TextAlign>(n.Align, true, out var ta))
                st.TextAlign = ta;
        }
        if (n.Padding != null)
            st.Padding = ParsePadding(n.Padding);
        if (n.Margin != null)
            st.Margin = ParsePadding(n.Margin);
        if (n.Columns.HasValue && b is not InventoryGrid)
        {
            st.Columns = n.Columns.Value;
            st.Layout ??= UiLayout.Grid;
        }
        if (n.ColumnTemplates != null)
        {
            var t = new Sizing[n.ColumnTemplates.Length];
            for (int i = 0; i < t.Length; i++)
                t[i] = Sizing.Parse(n.ColumnTemplates[i]);
            st.ColumnTemplate = t;
            st.Layout ??= UiLayout.Grid;
        }
        if (n.RowHeight.HasValue)
            st.RowHeight = n.RowHeight.Value;
        if (n.MinWidth.HasValue)
            st.MinWidth = n.MinWidth;
        if (n.MaxWidth.HasValue)
            st.MaxWidth = n.MaxWidth;
        if (n.MinHeight.HasValue)
            st.MinHeight = n.MinHeight;
        if (n.MaxHeight.HasValue)
            st.MaxHeight = n.MaxHeight;
        if (n.Background != null)
            st.Background = CssParser.ParsePaint(n.Background);
        if (n.Border != null)
        {
            st.BorderColor = CssParser.ParseColor(n.Border);
            st.BorderWidth ??= n.BorderThickness ?? 1;
        }
        if (n.BorderThickness.HasValue)
            st.BorderWidth = n.BorderThickness.Value;
        if (n.BorderWidth.HasValue)
            st.BorderWidth = n.BorderWidth.Value;
        if (n.BorderColor != null)
            st.BorderColor = CssParser.ParseColor(n.BorderColor);
        if (n.Radius != null)
            CssParser.ApplyDeclaration(st, "border-radius", n.Radius);
        if (n.Shadow != null)
            st.Shadows = CssParser.ParseShadows(n.Shadow);
        if (n.Glow != null)
            CssParser.ApplyDeclaration(st, "glow", n.Glow);
        if (n.InnerGlow != null)
            CssParser.ApplyDeclaration(st, "inner-glow", n.InnerGlow);
        if (n.Opacity.HasValue)
            st.Opacity = n.Opacity.Value;
        if (n.Font != null)
            st.FontFamily = n.Font;
        if (n.FontSize.HasValue)
            st.FontSize = n.FontSize.Value;
        else if (n.Scale.HasValue)
            st.FontSize = n.Scale.Value * 64f;   // legacy Label scale → px
        if (n.FontWeight != null)
            st.FontWeight = FontNames.ParseWeight(n.FontWeight);
        if (n.Color != null)
            st.Color = CssParser.ParseColor(n.Color);
        if (n.LetterSpacing.HasValue)
            st.LetterSpacing = n.LetterSpacing.Value;
        if (n.TextTransform != null)
            CssParser.ApplyDeclaration(st, "text-transform", n.TextTransform);
        if (n.TextShadow != null)
            CssParser.ApplyDeclaration(st, "text-shadow", n.TextShadow);
        if (n.TextOutline != null)
            CssParser.ApplyDeclaration(st, "text-stroke", n.TextOutline);
        if (n.VAlign != null)
            CssParser.ApplyDeclaration(st, "vertical-align", n.VAlign);
        if (n.Wrap.HasValue)
            st.TextWrap = n.Wrap.Value;
        if (n.Ellipsis.HasValue)
            st.Ellipsis = n.Ellipsis.Value;
        if (n.MaxLines.HasValue)
            st.MaxLines = n.MaxLines.Value;
        if (n.Rich.HasValue)
            st.Rich = n.Rich.Value;
        if (n.Image != null && st.Image == null && b is not SkillSlot and not ItemIcon and not EquipmentSlot)
        {
            var tex = ResolveTexture(n.Image);
            if (tex != null)
            {
                st.Image = tex;
                st.ImageFit ??= ImageFit.Contain;
            }
        }
        if (n.ImageFit != null)
            CssParser.ApplyDeclaration(st, "background-size", n.ImageFit);
        if (n.Slice != null)
        {
            st.ImageSlice = ParsePadding(n.Slice);
            st.ImageFit = ImageFit.NineSlice;
        }
        if (n.Tint != null)
            st.ImageTint = CssParser.ParseColor(n.Tint);
        if (n.Hover != null)
            (st.Hover ??= new UiStyle()).AddCss(n.Hover);
        if (n.Pressed != null)
            (st.Active ??= new UiStyle()).AddCss(n.Pressed);
        if (n.DisabledStyle != null)
            (st.Disabled ??= new UiStyle()).AddCss(n.DisabledStyle);
        if (n.SelectedStyle != null)
            (st.Selected ??= new UiStyle()).AddCss(n.SelectedStyle);
        if (n.Transition.HasValue)
            st.Transition = n.Transition.Value;
        if (n.Tooltip != null)
            b.TooltipText = n.Tooltip;
        if (n.OnClick != null)
        {
            var a = events.Get(n.OnClick);
            b.Click = _ => a();
        }
        if (n.OnRightClick != null)
        {
            var a = events.Get(n.OnRightClick);
            b.RightClick = _ => a();
        }
        if (n.Disabled == true)
            b.Enabled = false;
        if (n.Selected == true)
            b.Selected = true;
        if (n.Focusable.HasValue)
            b.Focusable = n.Focusable.Value;
        return b;
    }

    /// <summary>Texture by name: <c>"icon:Sword"</c> → <see cref="PlaceholderIcons"/>, anything
    /// else → <see cref="TextureManager"/> (asset name). Null without a GL context.</summary>
    public static Texture? ResolveTexture(string? name)
    {
        if (string.IsNullOrEmpty(name) || Gfx.Ctx == null)
            return null;
        if (name.StartsWith("icon:", StringComparison.OrdinalIgnoreCase)
            && Enum.TryParse<IconKind>(name[5..], true, out var kind))
            return PlaceholderIcons.Get(kind);
        return TextureManager.Get(name);
    }

    // ── Container factories ─────────────────────────────────────

    private static Panel MakeContainer(UiNode node)
    {
        var p = new Panel(node.X, node.Y, node.Width, node.Height);
        if (node.Background != null)
            p.Background = ParseColor(node.Background);
        if (node.Border != null)
            p.Border = ParseColor(node.Border);
        if (node.BorderThickness.HasValue)
            p.BorderThickness = node.BorderThickness.Value;
        return p;
    }

    private static Element MakeFlex(UiNode node, FlexDirection direction)
    {
        var f = new FlexContainer(node.X, node.Y, node.Width, node.Height)
        {
            Direction = direction,
        };
        if (node.Background != null)
            f.Background = ParseColor(node.Background);
        if (node.Border != null)
            f.Border = ParseColor(node.Border);
        if (node.BorderThickness.HasValue)
            f.BorderThickness = node.BorderThickness.Value;
        if (node.Gap.HasValue)
            f.Gap = node.Gap.Value;
        if (node.Justify != null)
            f.Justify = ParseJustify(node.Justify);
        if (node.Align != null)
            f.Align = ParseFlexAlign(node.Align);
        if (node.Padding != null)
            f.Padding = ParsePadding(node.Padding);
        return f;
    }

    private static Element MakeGrid(UiNode node)
    {
        var g = new GridContainer(node.X, node.Y, node.Width, node.Height);
        if (node.Background != null)
            g.Background = ParseColor(node.Background);
        if (node.Border != null)
            g.Border = ParseColor(node.Border);
        if (node.BorderThickness.HasValue)
            g.BorderThickness = node.BorderThickness.Value;
        if (node.Columns.HasValue)
            g.Columns = node.Columns.Value;
        if (node.ColumnTemplates != null)
        {
            g.ColumnTemplates.Clear();
            foreach (var t in node.ColumnTemplates)
                g.ColumnTemplates.Add(Sizing.Parse(t));
        }
        if (node.RowHeight.HasValue)
            g.RowHeight = node.RowHeight.Value;
        if (node.Gap.HasValue)
        {
            g.GapRow = g.GapCol = node.Gap.Value;
        }
        if (node.GapRow.HasValue)
            g.GapRow = node.GapRow.Value;
        if (node.GapCol.HasValue)
            g.GapCol = node.GapCol.Value;
        if (node.Padding != null)
            g.Padding = ParsePadding(node.Padding);
        return g;
    }

    // ── Parsers ─────────────────────────────────────────────────

    public static Color ParseColor(string hex)
    {
        if (string.IsNullOrEmpty(hex))
            return Color.White;
        if (hex[0] == '#')
            hex = hex.Substring(1);
        if (hex.Length != 6 && hex.Length != 8)
            throw new FormatException($"colour '{hex}' must be #RRGGBB or #RRGGBBAA");
        byte r = byte.Parse(hex.AsSpan(0, 2), NumberStyles.HexNumber);
        byte g = byte.Parse(hex.AsSpan(2, 2), NumberStyles.HexNumber);
        byte b = byte.Parse(hex.AsSpan(4, 2), NumberStyles.HexNumber);
        byte a = hex.Length == 8 ? byte.Parse(hex.AsSpan(6, 2), NumberStyles.HexNumber) : (byte)255;
        return new Color(r, g, b, a);
    }

    public static Anchor ParseAnchor(string s)
    {
        if (Enum.TryParse<Anchor>(s, ignoreCase: true, out var a))
            return a;
        throw new FormatException($"unknown anchor: '{s}'");
    }

    public static TextAlign ParseAlign(string s)
    {
        if (Enum.TryParse<TextAlign>(s, ignoreCase: true, out var a))
            return a;
        throw new FormatException($"unknown text align: '{s}'");
    }

    public static FlexAlign ParseFlexAlign(string? s)
    {
        return s?.ToLowerInvariant() switch
        {
            "start" => FlexAlign.Start,
            "center" => FlexAlign.Center,
            "end" => FlexAlign.End,
            "stretch" => FlexAlign.Stretch,
            _ => FlexAlign.Start,
        };
    }

    public static FlexJustify ParseJustify(string? s)
    {
        return s?.ToLowerInvariant() switch
        {
            "start" => FlexJustify.Start,
            "center" => FlexJustify.Center,
            "end" => FlexJustify.End,
            "space-between" => FlexJustify.SpaceBetween,
            "space-around" => FlexJustify.SpaceAround,
            "space-evenly" => FlexJustify.SpaceEvenly,
            _ => FlexJustify.Start,
        };
    }

    /// <summary>Parse a padding declaration: number OR JsonElement
    /// array of 4 numbers.</summary>
    public static Insets ParsePadding(object raw)
    {
        if (raw is JsonElement je)
        {
            switch (je.ValueKind)
            {
                case JsonValueKind.Number:
                    return Insets.All((float)je.GetDouble());
                case JsonValueKind.Array:
                    if (je.GetArrayLength() == 4)
                    {
                        float top = (float)je[0].GetDouble();
                        float right = (float)je[1].GetDouble();
                        float bottom = (float)je[2].GetDouble();
                        float left = (float)je[3].GetDouble();
                        return new Insets(top, right, bottom, left);
                    }
                    if (je.GetArrayLength() == 2)
                    {
                        float v = (float)je[0].GetDouble();
                        float h = (float)je[1].GetDouble();
                        return Insets.VH(v, h);
                    }
                    break;
            }
        }
        return Insets.Zero;
    }
}

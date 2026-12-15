using System.Globalization;

namespace BdvEngine.Gui;

/// <summary>
/// The CSS subset the UI toolkit understands — enough that a browser UI's styles port by
/// copy-paste. Used by <see cref="UiStyle.Css"/>, <see cref="Box.Css"/>,
/// <see cref="UiStyleSheet.AddCss"/> and the JSON loader.
///
/// <para><b>Properties:</b> display (flex/grid/none), flex-direction, layout (row|column|grid|stack|absolute),
/// justify-content, align-items, align-self, flex-wrap, flex, flex-grow, flex-shrink, gap, row-gap, column-gap,
/// width/height/min-*/max-* (px, %, fr, auto), padding*, margin*, position (absolute),
/// overflow, grid-template-columns (incl. repeat()), grid-auto-rows,
/// background / background-color / background-image (gradients or <c>url(texture-name)</c>),
/// background-size (contain|cover|stretch|center), border, border-width, border-color, border-radius,
/// border-image-slice (+ <c>border-image-source: url(name)</c>), box-shadow (lists, inset), outline,
/// outline-offset, opacity, transform (scale, translate, translateX/Y, rotate), transition, filter: grayscale,
/// pointer-events, color, font, font-family, font-size, font-weight, letter-spacing, line-height,
/// text-transform, text-align, vertical-align, white-space, text-overflow, -webkit-line-clamp / max-lines,
/// text-shadow, -webkit-text-stroke / text-stroke, text-glow, rich.</para>
/// <para><b>Values:</b> #rgb/#rgba/#rrggbb/#rrggbbaa, rgb(), rgba(), hsl(), hsla(), named colours,
/// px / em (×16) / %, deg / turn / rad, linear-gradient(angle|to side, stops…),
/// radial-gradient([circle|ellipse] [closest-side] [at x% y%], stops…). Gradients keep up to three
/// stops (first, the one nearest the middle, last).</para>
/// </summary>
public static partial class CssParser
{
    // ── declarations ─────────────────────────────────────────────────────────

    /// <summary>Apply <c>prop: value; prop: value</c> declarations to a style. Unknown properties
    /// are reported once on stderr and skipped (never thrown), so a typo can't take a UI down.</summary>
    public static void ApplyDeclarations(UiStyle s, string css)
    {
        if (string.IsNullOrWhiteSpace(css))
            return;
        foreach (var decl in SplitTopLevel(css, ';'))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0)
                continue;
            string rawProp = decl[..colon].Trim();
            string val = decl[(colon + 1)..].Trim();
            // [malleus-kernel] CSS custom properties: `--name: value` defines a variable (see Variables)
            if (rawProp.StartsWith("--", StringComparison.Ordinal))
            {
                Variables[rawProp] = val.Contains("var(") ? ResolveVars(val) : val;
                continue;
            }
            if (val.Contains("var(", StringComparison.Ordinal))
                val = ResolveVars(val);
            string prop = rawProp.ToLowerInvariant();
            var target = s;
            if (val.EndsWith("!important", StringComparison.OrdinalIgnoreCase))
            {
                val = val[..^10].Trim();
                target = s.Important ??= new UiStyle();
            }
            if (prop.Length == 0 || val.Length == 0)
                continue;
            try
            {
                ApplyDeclaration(target, prop, val);
            }
            catch (Exception e) { Warn($"[css] {prop}: {val} — {e.Message}"); }
        }
    }

    /// <summary>[malleus-kernel] CSS custom properties, process-wide: every <c>--name: value</c> declaration (any rule or inline
    /// style; <c>:root { … }</c> / <c>html { … }</c> blocks define variables only) stores its value here, and
    /// <c>var(--name)</c> / <c>var(--name, fallback)</c> in any later value is substituted when that declaration is parsed (so a
    /// theme's variables are defined before the rules that use them; changing one later needs the sheet re-added). Not the
    /// per-element cascade of browsers: one value per name. Set from code with <c>CssParser.Variables["--ink"] = "#1d140c"</c>.</summary>
    public static readonly Dictionary<string, string> Variables = new(StringComparer.Ordinal);

    /// <summary>[malleus-kernel] Substitute <c>var(--name[, fallback])</c> (nested, up to 8 levels); unknown names without a
    /// fallback become empty (the declaration is then dropped, as in CSS).</summary>
    public static string ResolveVars(string v, int depth = 0)
    {
        if (depth > 8)
            return v;
        int at = v.IndexOf("var(", StringComparison.Ordinal);
        if (at < 0)
            return v;
        var sb = new System.Text.StringBuilder(v.Length + 32);
        int i = 0;
        while (at >= 0)
        {
            sb.Append(v, i, at - i);
            int d = 0, j = at + 3;
            for (; j < v.Length; j++)
            {
                if (v[j] == '(')
                    d++;
                else if (v[j] == ')' && --d == 0)
                    break;
            }
            if (j >= v.Length)
            {
                sb.Append(v, at, v.Length - at);
                i = v.Length;
                break;
            }
            string inner = v[(at + 4)..j];
            int comma = -1, dd = 0;
            for (int k = 0; k < inner.Length; k++)
            {
                char c = inner[k];
                if (c == '(')
                    dd++;
                else if (c == ')')
                    dd--;
                else if (c == ',' && dd == 0)
                {
                    comma = k;
                    break;
                }
            }
            string name = (comma < 0 ? inner : inner[..comma]).Trim();
            string? rep = Variables.TryGetValue(name, out var val) ? val : comma >= 0 ? inner[(comma + 1)..].Trim() : null;
            sb.Append(rep == null ? "" : ResolveVars(rep, depth + 1));
            i = j + 1;
            at = v.IndexOf("var(", i, StringComparison.Ordinal);
        }
        if (i < v.Length)
            sb.Append(v, i, v.Length - i);
        return sb.ToString();
    }

    /// <summary>[malleus-kernel] <c>font-family</c> stacks: the first family registered with <see cref="Fonts"/> (by its name),
    /// else the first one listed (as before).</summary>
    private static string PickFamily(string v)
    {
        string? first = null;
        foreach (var part in v.Split(','))
        {
            var f = part.Trim().Trim('"', '\'').Trim();
            if (f.Length == 0)
                continue;
            first ??= f;
            if (Fonts.Has(f))
                return f;
            if (Fonts.Resolvable(f))
                return f;   // [malleus-dread] the first family of the stack the machine has (generic families included)
        }
        return first ?? v.Trim();
    }

    public static void ApplyDeclaration(UiStyle s, string prop, string v)
    {
        string lv = v.Trim().ToLowerInvariant();
        if (lv is "inherit" or "initial" or "unset" or "revert")
        {
            if (!KeywordProps.TryGetValue(prop, out var kp))
            {
                Warn($"[css] '{prop}: {lv}' not supported (ignored)");
                return;
            }
            bool inh = lv == "inherit" || (lv is "unset" or "revert" && kp.Inherited);
            foreach (var p in kp.Props)
            {
                ulong m = 1UL << (int)p;
                if (inh)
                {
                    s.InheritMask |= m;
                    s.InitialMask &= ~m;
                }
                else
                {
                    s.InitialMask |= m;
                    s.InheritMask &= ~m;
                }
            }
            return;
        }
        if (ApplyWm(s, prop, v, lv))
            return;   // [wyrdmark-ui] border-image, background-clip, background-size (CssBorderImage.cs)
        if (ApplyLists(s, prop, lv))
            return;   // [malleus-glue] list-style*, border-collapse (CssLists.cs)
        if (ApplyFx(s, prop, v, lv))
            return;   // [malleus-hud] browser-parity properties
        switch (prop)
        {
            // layout
            case "display":
                s.ListItem = lv == "list-item";   // [malleus-glue] every display sets it (a later display: block clears it)
                switch (lv)
                {
                    case "none":
                        s.Display = UiDisplay.None;
                        break;
                    case "flex":
                        s.Display = UiDisplay.Block;
                        s.Layout ??= UiLayout.Row;
                        s.FlexBox = true;
                        break;
                    case "inline-flex":
                        s.Display = UiDisplay.InlineFlex;
                        s.Layout ??= UiLayout.Row;
                        s.FlexBox = true;
                        break;
                    case "grid":
                        s.Display = UiDisplay.Block;
                        s.Layout = UiLayout.Grid;
                        break;
                    case "inline-grid":
                        s.Display = UiDisplay.InlineBlock;
                        s.Layout = UiLayout.Grid;
                        break;
                    case "block":
                    case "stack":
                        s.Display = UiDisplay.Block;
                        s.Layout ??= UiLayout.Column;
                        s.FlexBox = false;
                        break;
                    case "inline-block":
                        s.Display = UiDisplay.InlineBlock;
                        s.Layout ??= UiLayout.Column;
                        s.FlexBox = false;
                        break;
                    case "inline":
                        s.Display = UiDisplay.Inline;
                        break;
                    case "flow-root":
                    case "flow":
                        s.Display = UiDisplay.Block;
                        s.Layout = UiLayout.Flow;
                        break;
                    case "list-item":
                        s.Display = UiDisplay.Block;
                        s.Layout ??= UiLayout.Column;
                        break;
                }
                break;
            case "layout":
                s.Layout = lv switch
                {
                    "row" => UiLayout.Row,
                    "column" or "col" => UiLayout.Column,
                    "grid" => UiLayout.Grid,
                    "stack" or "overlay" => UiLayout.Stack,
                    "flow" or "inline" => UiLayout.Flow,
                    _ => UiLayout.Absolute,
                };
                break;
            case "z-index":
                s.ZIndex = lv == "auto" ? UiStyle.ZAuto : (int)ParseFloat(lv);
                break;
            case "isolation":
                s.Isolate = lv == "isolate";
                break;
            case "left":
                s.Left = ParseInset(lv);
                break;
            case "top":
                s.Top = ParseInset(lv);
                break;
            case "right":
                s.Right = ParseInset(lv);
                break;
            case "bottom":
                s.Bottom = ParseInset(lv);
                break;
            case "inset":
                {
                    var p = SplitSpaces(lv);
                    var t = ParseInset(p[0]);
                    var r = p.Count > 1 ? ParseInset(p[1]) : t;
                    var b = p.Count > 2 ? ParseInset(p[2]) : t;
                    var l = p.Count > 3 ? ParseInset(p[3]) : r;
                    s.Top = t;
                    s.Right = r;
                    s.Bottom = b;
                    s.Left = l;
                    break;
                }
            case "scrollbar-width":
                s.ScrollbarWidth = lv switch
                {
                    "auto" => -1,
                    "thin" => 2,
                    "none" => 0,
                    _ => ParseLength(lv)
                };
                break;
            case "scrollbar-color":
                {
                    if (lv == "auto")
                        break;   // the toolkit's colours
                    var parts = SplitSpacesKeepParens(v);
                    if (parts.Count > 0)
                        s.ScrollbarThumb = ParseColor(parts[0]);
                    if (parts.Count > 1)
                        s.ScrollbarTrack = ParseColor(parts[1]);
                    break;
                }
            case "-ui-scrollbar":
                s.Scrollbar = lv switch
                {
                    "overlay" => ScrollbarMode.Overlay,
                    "always" => ScrollbarMode.Always,
                    "none" or "hidden" => ScrollbarMode.None,
                    _ => ScrollbarMode.Auto
                };
                break;
            case "-ui-scrollbar-fade":
                s.ScrollbarFade = ParseTime(lv);
                break;
            case "-ui-scrollbar-inset":
                {
                    var p = SplitSpaces(lv);
                    s.ScrollbarInsetRight = ParseLength(p[0]);
                    if (p.Count > 1)
                        s.ScrollbarInsetV = ParseLength(p[1]);
                    break;
                }
            case "-ui-scrollbar-min-thumb":
                s.ScrollbarMinThumb = ParseLength(lv);
                break;
            case "font-style":
                s.Italic = lv is "italic" or "oblique";
                break;
            case "flex-direction":
                s.Layout = lv.StartsWith("column") ? UiLayout.Column : UiLayout.Row;
                break;
            case "justify-content":
                s.Justify = ParseJustify(lv);
                break;
            case "align-items":
                s.AlignItems = ParseAlign(lv);
                break;
            case "align-self":
                s.AlignSelf = ParseAlign(lv);
                break;
            case "flex-wrap":
                s.FlexWrap = lv == "wrap";
                break;
            case "flex":
                {
                    var parts = SplitSpaces(lv);
                    if (parts.Count > 0 && parts[0] != "none" && parts[0] != "auto")
                        s.Grow = ParseFloat(parts[0]);
                    else if (parts.Count > 0 && parts[0] == "auto")
                        s.Grow = 1;
                    if (parts.Count > 1)
                        s.Shrink = ParseFloat(parts[1]);
                    break;
                }
            case "flex-grow":
                s.Grow = ParseFloat(lv);
                break;
            case "flex-shrink":
                s.Shrink = ParseFloat(lv);
                break;
            case "gap":
                {
                    var parts = SplitSpaces(lv);
                    s.Gap = ParseLength(parts[0]);
                    if (parts.Count > 1)
                    {
                        s.RowGap = ParseLength(parts[0]);
                        s.Gap = ParseLength(parts[1]);
                    }
                    break;
                }
            case "row-gap":
                s.RowGap = ParseLength(lv);
                break;
            case "column-gap":
                s.Gap = ParseLength(lv);
                break;
            case "width":
                s.Width = ParseSizing(lv);
                break;
            case "height":
                s.Height = ParseSizing(lv);
                break;
            case "size":
                {
                    var z = ParseSizing(lv);
                    s.Width = z;
                    s.Height = z;
                    break;
                }
            case "min-width":
                s.MinWidth = ParseLength(lv);
                break;
            case "max-width":
                s.MaxWidth = lv == "none" ? float.PositiveInfinity : ParseLength(lv);
                break;
            case "min-height":
                s.MinHeight = ParseLength(lv);
                break;
            case "max-height":
                ParseMaxHeight(s, lv);
                break;   // [wyrdmark-fp-ui] percentages / calc(% ± px) (UiStyleSheet.CssPercentMinMax)
            case "padding":
                s.Padding = ParseBoxValues(lv);
                s.PaddingSides = 15;
                break;
            case "padding-top":
                s.Padding = With(s.Padding, top: ParseLength(lv));
                s.PaddingSides = Side(s.PaddingSides, s.Padding, 1);
                break;
            case "padding-right":
                s.Padding = With(s.Padding, right: ParseLength(lv));
                s.PaddingSides = Side(s.PaddingSides, s.Padding, 2);
                break;
            case "padding-bottom":
                s.Padding = With(s.Padding, bottom: ParseLength(lv));
                s.PaddingSides = Side(s.PaddingSides, s.Padding, 4);
                break;
            case "padding-left":
                s.Padding = With(s.Padding, left: ParseLength(lv));
                s.PaddingSides = Side(s.PaddingSides, s.Padding, 8);
                break;
            case "margin":
                {
                    var p = SplitSpaces(lv);
                    if (p.Count == 0)
                        break;
                    string t = p[0], r = p.Count > 1 ? p[1] : t, b = p.Count > 2 ? p[2] : t, l = p.Count > 3 ? p[3] : r;
                    s.Margin = new Insets(AutoLen(t), AutoLen(r), AutoLen(b), AutoLen(l));
                    s.MarginAuto = (byte)((t == "auto" ? 1 : 0) | (r == "auto" ? 2 : 0) | (b == "auto" ? 4 : 0) | (l == "auto" ? 8 : 0));
                    s.MarginSides = 15;
                    break;
                }
            case "margin-top":
                {
                    var had = s.Margin;
                    s.Margin = With(s.Margin, top: AutoLen(lv));
                    s.MarginAuto = AutoBit(s.MarginAuto, 1, lv);
                    s.MarginSides = Side(s.MarginSides, had, 1);
                    break;
                }
            case "margin-right":
                {
                    var had = s.Margin;
                    s.Margin = With(s.Margin, right: AutoLen(lv));
                    s.MarginAuto = AutoBit(s.MarginAuto, 2, lv);
                    s.MarginSides = Side(s.MarginSides, had, 2);
                    break;
                }
            case "margin-bottom":
                {
                    var had = s.Margin;
                    s.Margin = With(s.Margin, bottom: AutoLen(lv));
                    s.MarginAuto = AutoBit(s.MarginAuto, 4, lv);
                    s.MarginSides = Side(s.MarginSides, had, 4);
                    break;
                }
            case "margin-left":
                {
                    var had = s.Margin;
                    s.Margin = With(s.Margin, left: AutoLen(lv));
                    s.MarginAuto = AutoBit(s.MarginAuto, 8, lv);
                    s.MarginSides = Side(s.MarginSides, had, 8);
                    break;
                }
            case "position":
                s.Absolute = lv is "absolute" or "fixed";
                s.Relative = lv is "relative" or "sticky";
                break;
            case "overflow":
            case "overflow-y":
                s.Overflow = lv switch
                {
                    "hidden" or "clip" => Overflow.Hidden,
                    "scroll" or "auto" => Overflow.Scroll,
                    _ => Overflow.Visible
                };
                break;
            case "grid-template-columns":
                s.ColumnTemplate = ParseTemplate(lv);
                s.Layout ??= UiLayout.Grid;
                break;
            case "columns":
            case "grid-columns":
                s.Columns = (int)ParseFloat(lv);
                s.Layout ??= UiLayout.Grid;
                break;
            case "grid-auto-rows":
            case "row-height":
                s.RowHeight = ParseLength(lv);
                break;

            // visuals
            case "background":
            case "background-color":
            case "background-image":
                if (lv.StartsWith("url("))
                {
                    s.Image = TextureByName(UrlArg(v));
                    s.ImageFit ??= ImageFit.Stretch;
                }
                // [malleus-sweep] REQUESTS #39: the shorthand's final layer may name a colour AND an image ("#d9c7a0 radial-gradient(…)",
                // MALLEUS's Goetia pages): the colour paints under the gradient — each stop composited over it (exact: CSS interpolates
                // premultiplied, and a uniform opaque colour under it is linear in those values)
                else if (prop == "background" && SplitColorAndGradient(v, out var bgCol, out var bgImg))
                    s.Background = ParsePaint(bgImg).Over(ParseColor(bgCol));
                else
                    s.Background = ParsePaint(v);
                break;
            case "background-size":
            case "object-fit":
            case "image-fit":
                s.ImageFit = lv switch
                {
                    "contain" => ImageFit.Contain,
                    "cover" => ImageFit.Cover,
                    "center" or "auto" or "none" => ImageFit.Center,
                    "nine-slice" or "9-slice" => ImageFit.NineSlice,
                    _ => ImageFit.Stretch,
                };
                break;
            case "image-tint":
            case "-ui-image-tint":
                s.ImageTint = ParseColor(v);
                break;
            case "border-image-source":
                s.Image = TextureByName(UrlArg(v));
                s.ImageFit = ImageFit.NineSlice;
                break;
            case "border-image-slice":
                s.ImageSlice = ParseBoxValues(lv.Replace("fill", "").Trim());
                s.ImageFit = ImageFit.NineSlice;
                break;
            case "border-image-scale":
                s.ImageSliceScale = ParseFloat(lv);
                break;
            case "border":
                {
                    if (lv == "none" || lv == "0")
                    {
                        s.BorderWidth = 0;
                        break;
                    }
                    foreach (var part in SplitSpacesKeepParens(v))
                    {
                        var lp = part.ToLowerInvariant();
                        if (lp is "solid" or "dashed" or "dotted" or "double" or "groove" or "ridge" or "inset" or "outset")
                        {
                            s.FxSet.BorderDash = lp == "dashed" ? (byte)1 : lp == "dotted" ? (byte)2 : (byte)0;
                            continue;
                        }   // [malleus-hud]
                        if (TryBorderWidth(lp, out var bw))
                            s.BorderWidth = bw;
                        else
                            s.BorderColor = ParseColor(part);
                    }
                    break;
                }
            case "border-width":
                s.BorderWidth = TryBorderWidth(lv, out var bwk) ? bwk : ParseLength(lv);
                break;
            case "border-style":
                s.FxSet.BorderDash = lv.StartsWith("dashed") ? (byte)1 : lv.StartsWith("dotted") ? (byte)2 : (byte)0;
                if (lv == "none" || lv == "hidden")
                    s.BorderWidth = 0;
                break;   // [malleus-hud]
            case "border-color":
                s.BorderColor = ParseColor(v);
                break;
            case "border-radius":
                {
                    var halves = lv.Split('/');
                    var p = SplitSpaces(halves[0]);
                    static float R(string t) => RadiusValue(t);   // [malleus-hud] % → negative (resolved per box)
                    float a = R(p[0]);
                    float b = p.Count > 1 ? R(p[1]) : a;
                    float c = p.Count > 2 ? R(p[2]) : a;
                    float d = p.Count > 3 ? R(p[3]) : b;
                    if (halves.Length > 1)
                    {
                        // [malleus-hud] "a b c d / e f g h": elliptical corners (horizontal / vertical radii)
                        var q = SplitSpaces(halves[1]);
                        float e = RadiusY(q[0]), f = q.Count > 1 ? RadiusY(q[1]) : e, g = q.Count > 2 ? RadiusY(q[2]) : e, h = q.Count > 3 ? RadiusY(q[3]) : f;
                        s.Radius = new CornerRadii(a, b, c, d, e, f, g, h);
                    }
                    else
                        s.Radius = new CornerRadii(a, b, c, d);
                    break;
                }
            case "box-shadow":
                s.Shadows = lv == "none" ? Array.Empty<Shadow>() : ParseShadows(v);
                break;
            case "glow":   // custom shorthand: "glow: 14px #ffb84a80"
                s.Shadows = Append(s.Shadows, ParseGlow(v, inset: false));
                break;
            case "inner-glow":
                s.Shadows = Append(s.Shadows, ParseGlow(v, inset: true));
                break;
            case "outline":
                {
                    if (lv == "none")
                    {
                        s.OutlineWidth = 0;
                        break;
                    }
                    foreach (var part in SplitSpacesKeepParens(v))
                    {
                        var lp = part.ToLowerInvariant();
                        if (lp is "solid" or "dashed" or "dotted" or "double")
                            continue;
                        if (TryParseLength(lp, out var ow))
                            s.OutlineWidth = ow;
                        else
                            s.OutlineColor = ParseColor(part);
                    }
                    break;
                }
            case "outline-width":
                s.OutlineWidth = ParseLength(lv);
                break;
            case "outline-color":
                s.OutlineColor = ParseColor(v);
                break;
            case "outline-offset":
                s.OutlineOffset = ParseLength(lv);
                break;
            case "opacity":
                s.Opacity = ParseFloat(lv.TrimEnd('%')) * (lv.EndsWith('%') ? 0.01f : 1f);
                break;
            case "transform":
                ParseTransform(s, lv);
                break;
            case "scale":
                s.Scale = ParseFloat(lv);
                break;
            case "rotate":
                s.Rotate = ParseAngleDeg(lv);
                break;
            case "transition":
                {
                    float t = 0;
                    foreach (var part in SplitSpaces(lv.Split(',')[0]))
                        if (part.EndsWith("ms") || part.EndsWith('s'))
                        {
                            t = ParseTime(part);
                            break;
                        }
                    s.Transition = t;
                    break;
                }
            case "filter":
                s.Grayscale = lv.Contains("grayscale") && !lv.Contains("grayscale(0)");
                break;
            case "pointer-events":
                s.PointerEvents = lv != "none";
                break;
            case "cursor":
            case "user-select":
                break;
            case "box-sizing":
                s.BorderBox = lv == "border-box" ? true : lv == "content-box" ? false : null;
                break;   // [wyrdmark-integ-ui] (UiStyleSheet.CssBoxSizing)

            // text
            case "color":
                s.Color = ParseColor(v);
                break;
            case "font-family":
                s.FontFamily = PickFamily(v);
                break;   // [malleus-kernel] stacks
            case "font-size":
                s.FontSize = ParseLength(lv);
                break;
            case "font-weight":
                s.FontWeight = FontNames.ParseWeight(lv);
                break;
            case "font":
                {
                    // [malleus-hud] CSS font shorthand: [style] [variant] [weight] size[/line-height] family-stack (the family keeps its
                    // quotes and commas: "17px 'IM Fell English SC',serif"); unset style / weight / line-height reset to normal.
                    var vv = v.Trim();
                    int pos = 0;
                    bool italic = false;
                    int? weight = null;
                    bool sized = false;
                    while (pos < vv.Length)
                    {
                        while (pos < vv.Length && vv[pos] == ' ')
                            pos++;
                        int st = pos;
                        while (pos < vv.Length && vv[pos] != ' ')
                            pos++;
                        if (st >= pos)
                            break;
                        var tok = vv[st..pos];
                        var lt = tok.ToLowerInvariant();
                        bool bareNum = int.TryParse(lt, out _);
                        if (!bareNum && lt.Length > 0 && (char.IsDigit(lt[0]) || lt[0] == '.'))
                        {
                            string sz = lt, lh = "";
                            int sl = sz.IndexOf('/');
                            if (sl >= 0)
                            {
                                lh = sz[(sl + 1)..];
                                sz = sz[..sl];
                            }
                            // "16px / 1.3" or "16px /1.3"
                            int save = pos;
                            while (pos < vv.Length && vv[pos] == ' ')
                                pos++;
                            if (lh.Length == 0 && pos < vv.Length && vv[pos] == '/')
                            {
                                pos++;
                                while (pos < vv.Length && vv[pos] == ' ')
                                    pos++;
                                int s2 = pos;
                                while (pos < vv.Length && vv[pos] != ' ')
                                    pos++;
                                lh = vv[s2..pos].ToLowerInvariant();
                            }
                            else if (sl < 0 && lh.Length == 0)
                                pos = save;
                            s.FontSize = ParseLength(sz);
                            if (lh.Length == 0 || lh == "normal")
                                s.LineHeight = 0;
                            else if (lh.EndsWith("px"))
                                s.LineHeight = -ParseLength(lh);
                            else
                                s.LineHeight = ParseFloat(lh);
                            sized = true;
                            break;
                        }
                        if (lt is "italic" or "oblique")
                            italic = true;
                        else if (lt is "bold" or "bolder" or "lighter" or "light" or "medium" or "semibold" || bareNum)
                            weight = FontNames.ParseWeight(lt);
                        // (normal / small-caps / stretch keywords: no change)
                    }
                    if (!sized)
                    {
                        // not a shorthand with a size (a system keyword, or an older "bold body" form): the words as before
                        foreach (var part in SplitSpaces(v))
                        {
                            var lp = part.ToLowerInvariant();
                            if (lp is "bold" or "normal" or "light" or "medium" or "semibold" || int.TryParse(lp, out _))
                                s.FontWeight = FontNames.ParseWeight(lp);
                            else if (lp is "italic" or "oblique")
                                s.Italic = true;
                            else
                                s.FontFamily = PickFamily(part);
                        }
                        break;
                    }
                    s.Italic = italic;
                    s.FontWeight = weight ?? 400;
                    var fam = vv[pos..].Trim();
                    if (fam.Length > 0)
                        s.FontFamily = PickFamily(fam);
                    break;
                }
            case "letter-spacing":
                s.LetterSpacing = lv == "normal" ? 0 : ParseLength(lv);
                break;
            case "line-height":
                if (lv == "normal")
                    s.LineHeight = 0;
                else if (lv.EndsWith("px"))
                    s.LineHeight = -ParseLength(lv);   // resolved against font-size later
                else
                    s.LineHeight = ParseFloat(lv);
                break;
            case "text-transform":
                s.TextTransform = lv switch
                {
                    "uppercase" => TextTransform.Uppercase,
                    "lowercase" => TextTransform.Lowercase,
                    "capitalize" => TextTransform.Capitalize,
                    _ => TextTransform.None,
                };
                break;
            case "text-align":
                s.TextAlign = lv switch
                {
                    "center" => TextAlign.Center,
                    "right" or "end" => TextAlign.Right,
                    _ => TextAlign.Left
                };
                break;
            case "vertical-align":
                s.VerticalAlign = lv switch
                {
                    "middle" or "center" => TextVAlign.Middle,
                    "bottom" => TextVAlign.Bottom,
                    _ => TextVAlign.Top
                };
                s.InlineAlign = lv switch
                {
                    "middle" or "center" => Gui.InlineAlign.Middle,
                    "top" => Gui.InlineAlign.Top,
                    "bottom" => Gui.InlineAlign.Bottom,
                    "text-top" => Gui.InlineAlign.TextTop,
                    "text-bottom" => Gui.InlineAlign.TextBottom,
                    _ => Gui.InlineAlign.Baseline,
                };
                break;
            case "white-space":
                s.TextWrap = lv is not ("nowrap" or "pre");
                break;
            case "text-wrap":
            case "word-wrap":
                s.TextWrap = lv is not ("nowrap" or "none");
                break;
            case "text-overflow":
                s.Ellipsis = lv == "ellipsis";
                break;
            case "-webkit-line-clamp":
            case "line-clamp":
            case "max-lines":
                s.MaxLines = (int)ParseFloat(lv);
                s.Ellipsis ??= true;
                break;
            case "text-shadow":
                {
                    if (lv == "none")
                    {
                        s.TextShadow = default(Shadow);
                        s.TextGlow = default(Shadow);
                        break;
                    }
                    var list = ParseShadows(v);
                    foreach (var sh in list)
                    {
                        if (sh.X == 0 && sh.Y == 0 && sh.Blur > 0 && !s.TextGlow.HasValue && list.Length > 1)
                            s.TextGlow = sh;
                        else if (!s.TextShadow.HasValue || list.Length == 1)
                            s.TextShadow = sh;
                        else
                            s.TextGlow ??= sh;
                    }
                    break;
                }
            case "text-glow":
                s.TextGlow = ParseGlow(v, false);
                break;
            case "-webkit-text-stroke":
            case "text-stroke":
            case "text-outline":
                foreach (var part in SplitSpacesKeepParens(v))
                {
                    if (TryParseLength(part.ToLowerInvariant(), out var w))
                        s.TextOutlineWidth = w;
                    else
                        s.TextOutlineColor = ParseColor(part);
                }
                break;
            case "-webkit-text-stroke-width":
                s.TextOutlineWidth = ParseLength(lv);
                break;
            case "-webkit-text-stroke-color":
                s.TextOutlineColor = ParseColor(v);
                break;
            case "rich":
            case "rich-text":
                s.Rich = lv is "true" or "1" or "yes";
                break;
            default:
                Warn($"[css] unknown property '{prop}' (ignored)");
                break;
        }
    }

    // ── stylesheets ──────────────────────────────────────────────────────────

    /// <summary>Parse a stylesheet into (selector list, style) pairs. Selectors are parsed by
    /// <see cref="Selector"/>; <c>!important</c> declarations land in <see cref="UiStyle.Important"/>;
    /// <c>@ui standard;</c> and other statement at-rules go to <paramref name="atRule"/>; block at-rules
    /// (<c>@media</c>, <c>@keyframes</c>…) are skipped. Comments are allowed.</summary>
    public static void ParseSheet(string css, Action<string, UiStyle> rule, Action<string, string>? atRule = null)
        => ParseSheet(css, rule, atRule, null);

    /// <summary>[malleus-hud] <see cref="ParseSheet(string, Action{string, UiStyle}, Action{string, string}?)"/> with
    /// <c>@media (…) { … }</c> blocks applied when their condition holds for the current <see cref="ViewportW"/> /
    /// <see cref="ViewportH"/> (the sheet re-parses on resize) and <c>@keyframes name { … }</c> handed to
    /// <paramref name="keyframes"/>.</summary>
    public static void ParseSheet(string css, Action<string, UiStyle> rule, Action<string, string>? atRule, Action<string, UiKeyframes>? keyframes)
    {
        css = StripComments(css);
        int i = 0;
        while (i < css.Length)
        {
            while (i < css.Length && char.IsWhiteSpace(css[i]))
                i++;
            if (i >= css.Length)
                break;
            if (css[i] == '@')
            {
                int semi = css.IndexOf(';', i), brace = css.IndexOf('{', i);
                if (semi >= 0 && (brace < 0 || semi < brace))
                {
                    var stmt = css[(i + 1)..semi].Trim();
                    int sp = stmt.IndexOfAny(new[] { ' ', '\t' });
                    atRule?.Invoke(sp < 0 ? stmt.ToLowerInvariant() : stmt[..sp].ToLowerInvariant(), sp < 0 ? "" : stmt[(sp + 1)..].Trim());
                    i = semi + 1;
                    continue;
                }
                if (brace < 0)
                    break;
                int depth = 0, j = brace;
                for (; j < css.Length; j++)
                {
                    if (css[j] == '{')
                        depth++;
                    else if (css[j] == '}' && --depth == 0)
                        break;
                }
                // [malleus-hud] @media / @keyframes
                string head = css[(i + 1)..brace].Trim();
                string inner = j < css.Length ? css[(brace + 1)..j] : "";
                if (head.StartsWith("media", StringComparison.OrdinalIgnoreCase))
                {
                    UsedViewport = true;
                    if (MediaMatches(head[5..].Trim()))
                        ParseSheet(inner, rule, atRule, keyframes);
                }
                else if (head.Equals("font-face", StringComparison.OrdinalIgnoreCase))
                {
                    if (FontFaceRules)
                        FontFaceRule(inner);
                }   // [malleus-fonts]
                else if (head.StartsWith("keyframes", StringComparison.OrdinalIgnoreCase) || head.StartsWith("-webkit-keyframes", StringComparison.OrdinalIgnoreCase))
                {
                    var name = head[(head.IndexOf("keyframes", StringComparison.OrdinalIgnoreCase) + 9)..].Trim();
                    if (name.Length > 0 && keyframes != null)
                        keyframes(name, UiKeyframes.Parse(name, inner));
                }
                i = j + 1;
                continue;
            }
            int open = css.IndexOf('{', i);
            if (open < 0)
                break;
            int close = css.IndexOf('}', open + 1);
            if (close < 0)
                break;
            string selectors = css[i..open].Trim();
            string body = css[(open + 1)..close];
            var style = new UiStyle();
            ApplyDeclarations(style, body);
            // [malleus-kernel] `:root` / `html` blocks hold custom properties (captured above); they style no box
            if (selectors.Length > 0 && selectors is not (":root" or "html" or ":root, html" or "html, :root"))
                rule(selectors, style);
            i = close + 1;
        }
    }

    /// <summary>[malleus-fonts] The folder <c>url()</c>s of <c>@font-face</c> rules resolve against (the stylesheet file's;
    /// <see cref="UiStyleSheet.LoadCss"/> sets it while it parses).</summary>
    [ThreadStatic] public static string? BaseDir;
    /// <summary>[malleus-fonts] Honour <c>@font-face</c> rules (default). Off: they are skipped (an A/B against other fonts).</summary>
    public static bool FontFaceRules = true;
    private static readonly Dictionary<string, string> _fontUrls = new();

    /// <summary>[malleus-fonts] Register only the <c>@font-face</c> rules of a stylesheet (urls against <paramref name="baseDir"/>):
    /// fonts a game needs before its UI exists (canvas text painted at load). Returns how many rules it read.</summary>
    public static int LoadFontFaces(string css, string? baseDir)
    {
        if (!FontFaceRules)
            return 0;
        css = StripComments(css);
        var prev = BaseDir;
        BaseDir = baseDir;
        int n = 0;
        try
        {
            int i = 0;
            while ((i = css.IndexOf("@font-face", i, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int open = css.IndexOf('{', i), close = open < 0 ? -1 : css.IndexOf('}', open);
                if (open < 0 || close < 0)
                    break;
                FontFaceRule(css[(open + 1)..close]);
                n++;
                i = close + 1;
            }
        }
        finally { BaseDir = prev; }
        return n;
    }

    /// <summary>[malleus-fonts] <c>@font-face { font-family; src: url(…) [format(…)], …; font-weight; font-style }</c>: the first
    /// <c>url()</c> that is a font file on disk is registered under the family (<see cref="Fonts.LoadWebFont"/>: outline
    /// glyphs at the exact device size, OpenType shaping, Blink's metrics) with the rule's weight and style.</summary>
    private static void FontFaceRule(string body)
    {
        string? family = null, src = null;
        int? weight = null;
        bool? italic = null;
        (int, int)[]? range = null;
        foreach (var decl in SplitTopLevel(body, ';'))
        {
            int c = decl.IndexOf(':');
            if (c < 0)
                continue;
            string prop = decl[..c].Trim().ToLowerInvariant(), val = decl[(c + 1)..].Trim();
            switch (prop)
            {
                case "font-family":
                    family = val.Trim('\'', '"', ' ');
                    break;
                case "src":
                    src = val;
                    break;
                case "font-weight":
                    {
                        var w = val.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (w.Length > 0)
                            weight = FontNames.ParseWeight(w[0]);
                        break;
                    }
                case "font-style":
                    italic = val.Trim().ToLowerInvariant() is "italic" or "oblique" || val.Trim().StartsWith("oblique", StringComparison.OrdinalIgnoreCase);
                    break;
                case "unicode-range":
                    range = ParseUnicodeRange(val);
                    break;   // [wyrdmark-ui]
            }
        }
        if (string.IsNullOrEmpty(family) || string.IsNullOrEmpty(src))
        {
            Warn("[css] @font-face without font-family or src (ignored)");
            return;
        }
        foreach (var part in SplitTopLevel(src, ','))
        {
            var p = part.Trim();
            int u = p.IndexOf("url(", StringComparison.OrdinalIgnoreCase);
            if (u < 0)
                continue;
            int e = p.IndexOf(')', u);
            if (e < 0)
                continue;
            string url = p[(u + 4)..e].Trim().Trim('\'', '"');
            string? path = null;
            lock (_fontUrls)
            {
                string key = (BaseDir ?? "") + "|" + url;
                if (!_fontUrls.TryGetValue(key, out path) && !_fontUrls.TryGetValue("|" + url, out path))
                {
                    foreach (var cand in new[] { BaseDir != null ? Path.GetFullPath(Path.Combine(BaseDir, url)) : null, url })
                        if (cand != null && File.Exists(cand))
                        {
                            path = Path.GetFullPath(cand);
                            break;
                        }
                    if (path == null && ContentPath.TryResolve(url, out var cp) && File.Exists(cp))
                        path = cp;
                    if (path != null)
                    {
                        _fontUrls[key] = path;
                        _fontUrls["|" + url] = path;
                    }
                }
            }
            if (path == null)
                continue;
            try
            {
                Fonts.LoadWebFont(family, path, weight, italic, range);
                return;
            }
            catch (Exception ex) { Warn($"[css] @font-face {family}: {ex.Message}"); return; }
        }
        Warn($"[css] @font-face {family}: no src url found on disk ({src})");
    }

    /// <summary>[wyrdmark-ui] <c>unicode-range: U+0055, U+0000-00FF, U+4??</c> → inclusive codepoint ranges (null when empty or
    /// the whole range).</summary>
    public static (int, int)[]? ParseUnicodeRange(string v)
    {
        var list = new List<(int, int)>();
        foreach (var part in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = part.ToUpperInvariant();
            if (!p.StartsWith("U+"))
                continue;
            p = p[2..];
            int dash = p.IndexOf('-');
            try
            {
                if (dash > 0)
                    list.Add((Convert.ToInt32(p[..dash], 16), Convert.ToInt32(p[(dash + 1)..], 16)));
                else if (p.Contains('?'))
                    list.Add((Convert.ToInt32(p.Replace('?', '0'), 16), Convert.ToInt32(p.Replace('?', 'F'), 16)));
                else
                {
                    int c = Convert.ToInt32(p, 16);
                    list.Add((c, c));
                }
            }
            catch (FormatException) { Warn($"[css] unicode-range '{part}' not understood (ignored)"); }
        }
        return list.Count == 0 ? null : list.ToArray();
    }

    /// <summary>Legacy shape of <see cref="ParseSheet(string, Action{string, UiStyle}, Action{string, string}?)"/>:
    /// simple selectors split into (selector, pseudo-class).</summary>
    public static void ParseSheet(string css, Action<string, string?, UiStyle> rule)
        => ParseSheet(css, (selectors, style) =>
        {
            foreach (var sel in SplitTopLevel(selectors, ','))
            {
                var s = sel.Trim();
                if (s.Length == 0)
                    continue;
                string? pseudo = null;
                int c = s.IndexOf(':');
                if (c > 0)
                {
                    pseudo = s[(c + 1)..].Trim();
                    s = s[..c].Trim();
                }
                rule(s, pseudo, style);
            }
        });

    private static string StripComments(string css)
    {
        if (!css.Contains("/*") && !css.Contains("//"))
            return css;
        var sb = new System.Text.StringBuilder(css.Length);
        for (int i = 0; i < css.Length; i++)
        {
            if (css[i] == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                int end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? css.Length : end + 1;
                continue;
            }
            if (css[i] == '/' && i + 1 < css.Length && css[i + 1] == '/' && (i == 0 || css[i - 1] != ':'))
            {
                int end = css.IndexOf('\n', i);
                i = end < 0 ? css.Length : end;
                continue;
            }
            sb.Append(css[i]);
        }
        return sb.ToString();
    }

    // ── values ───────────────────────────────────────────────────────────────

    public static Color ParseColor(string s)
    {
        if (TryParseColor(s.AsSpan(), out var c))
            return c;
        throw new FormatException($"bad colour '{s}'");
    }

    public static bool TryParseColor(ReadOnlySpan<char> s, out Color c)
    {
        s = s.Trim();
        c = default;
        if (s.Length == 0)
            return false;
        if (s[0] == '#')
        {
            var h = s[1..];
            if (h.Length is 3 or 4)
            {
                if (!Hex1(h[0], out var r) || !Hex1(h[1], out var g) || !Hex1(h[2], out var b))
                    return false;
                byte a = 255;
                if (h.Length == 4)
                {
                    if (!Hex1(h[3], out var a1))
                        return false;
                    a = (byte)(a1 * 17);
                }
                c = new Color((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), a);
                return true;
            }
            if (h.Length is 6 or 8)
            {
                if (!byte.TryParse(h[..2], NumberStyles.HexNumber, null, out var r))
                    return false;
                if (!byte.TryParse(h.Slice(2, 2), NumberStyles.HexNumber, null, out var g))
                    return false;
                if (!byte.TryParse(h.Slice(4, 2), NumberStyles.HexNumber, null, out var b))
                    return false;
                byte a = 255;
                if (h.Length == 8 && !byte.TryParse(h.Slice(6, 2), NumberStyles.HexNumber, null, out a))
                    return false;
                c = new Color(r, g, b, a);
                return true;
            }
            return false;
        }
        var lower = s.ToString().ToLowerInvariant();
        if (lower.StartsWith("rgb"))
        {
            var args = FuncArgs(lower);
            if (args.Count < 3)
                return false;
            float r = Channel(args[0]), g = Channel(args[1]), b = Channel(args[2]);
            float a = args.Count > 3 ? Alpha(args[3]) : 1f;
            c = new Color((byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(b, 0, 255), (byte)Math.Clamp(a * 255f + 0.5f, 0, 255));
            return true;
        }
        if (lower.StartsWith("hsl"))
        {
            var args = FuncArgs(lower);
            if (args.Count < 3)
                return false;
            float h = ParseFloat(args[0].Replace("deg", "")) / 360f;
            float sat = ParseFloat(args[1].TrimEnd('%')) / 100f;
            float l = ParseFloat(args[2].TrimEnd('%')) / 100f;
            float a = args.Count > 3 ? Alpha(args[3]) : 1f;
            float v = l + sat * MathF.Min(l, 1 - l);
            float sv = v == 0 ? 0 : 2 * (1 - l / v);
            c = UiColor.FromHsv(h, sv, v, (byte)Math.Clamp(a * 255f + 0.5f, 0, 255));
            return true;
        }
        return Named.TryGetValue(lower, out c);
    }

    private static float Channel(string a) => a.EndsWith('%') ? ParseFloat(a[..^1]) * 2.55f : ParseFloat(a);
    private static float Alpha(string a) => a.EndsWith('%') ? ParseFloat(a[..^1]) / 100f : ParseFloat(a);

    private static bool Hex1(char ch, out int v)
    {
        v = ch switch
        {
            >= '0' and <= '9' => ch - '0',
            >= 'a' and <= 'f' => ch - 'a' + 10,
            >= 'A' and <= 'F' => ch - 'A' + 10,
            _ => -1
        };
        return v >= 0;
    }

    /// <summary>Parse a fill: colour, <c>none</c>, <c>linear-gradient()</c>, <c>radial-gradient()</c> or their repeating forms.
    /// [malleus-hud] Full CSS gradients: any number of stops, two-position (hard) stops, % / px positions, unpositioned stops
    /// spread evenly, <c>circle</c> / <c>ellipse</c> with farthest-corner / closest-side sizing at any centre. Simple 2–3 stop
    /// gradients spanning 0..100 % keep the compact form (no ramp texture).</summary>
    public static Paint ParsePaint(string s)
    {
        s = s.Trim();
        var l = s.ToLowerInvariant();
        if (l is "none" or "transparent")
            return Paint.None;
        bool rep = l.StartsWith("repeating-");
        if (l.StartsWith("linear-gradient") || l.StartsWith("repeating-linear-gradient"))
        {
            var args = FuncArgs(s);
            float angle = 180;
            int first = 0;
            var a0 = args[0].Trim().ToLowerInvariant();
            if (a0.StartsWith("to "))
            {
                angle = a0[3..].Trim() switch
                {
                    "top" => 0,
                    "right" => 90,
                    "bottom" => 180,
                    "left" => 270,
                    "top right" or "right top" => 45,
                    "bottom right" or "right bottom" => 135,
                    "bottom left" or "left bottom" => 225,
                    "top left" or "left top" => 315,
                    _ => 180,
                };
                first = 1;
            }
            else if (a0.EndsWith("deg") || a0.EndsWith("turn") || a0.EndsWith("rad") || a0.EndsWith("grad"))
            {
                angle = ParseAngleDeg(a0);
                first = 1;
            }
            var stops = StopList(args, first, out bool px);
            if (!rep && !px && Classic(stops, out var c0, out var cm, out var c1, out var mid))
                return mid >= 0 ? Paint.Linear(angle, c0, cm, c1, mid) : Paint.Linear(angle, c0, c1);
            return Paint.LinearStops(angle, stops, rep, px);
        }
        if (l.StartsWith("radial-gradient") || l.StartsWith("repeating-radial-gradient"))
        {
            var args = FuncArgs(s);
            float cx = 0.5f, cy = 0.5f;
            bool closest = false, circle = false;
            int first = 0;
            var a0 = args[0].Trim().ToLowerInvariant();
            float ex = float.NaN, ey = float.NaN;   // [wyrdmark-ui] an explicit ellipse size: radial-gradient(120% 90% at 50% 45%, …)
            bool sized = a0.Length > 0 && (char.IsDigit(a0[0]) || a0[0] == '.') && !SplitSpaces(a0)[0].Contains('#');
            if (a0.StartsWith("circle") || a0.StartsWith("ellipse") || a0.StartsWith("at ") || a0.StartsWith("closest") || a0.StartsWith("farthest") || sized)
            {
                first = 1;
                closest = a0.Contains("closest");
                circle = a0.StartsWith("circle");
                int at = a0.IndexOf("at ", StringComparison.Ordinal);
                var head = SplitSpaces((at >= 0 ? a0[..at] : a0).Trim());
                var pcts = new List<float>();
                foreach (var h in head)
                if (h.EndsWith('%') && float.TryParse(h[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pv))
                    pcts.Add(pv / 100f);
                if (pcts.Count >= 2 && !circle)
                {
                    ex = pcts[0];
                    ey = pcts[1];
                }
                if (at >= 0)
                {
                    var pos = SplitSpaces(a0[(at + 3)..]);
                    if (pos.Count > 0)
                        cx = PosFraction(pos[0], true);
                    cy = pos.Count > 1 ? PosFraction(pos[1], false) : (pos.Count > 0 && pos[0] is "top" or "bottom" ? PosFraction(pos[0], false) : 0.5f);
                    if (pos.Count > 0 && pos[0] is "top" or "bottom")
                        cx = 0.5f;
                }
            }
            float rx, ry;
            float nx = MathF.Min(cx, 1 - cx), ny = MathF.Min(cy, 1 - cy), fx = MathF.Max(cx, 1 - cx), fy = MathF.Max(cy, 1 - cy);
            byte shape = 0;
            if (circle)
            {
                // a circle's radius depends on the box's aspect: the side / corner deltas (fractions) resolve in px when drawn
                if (closest)
                {
                    rx = nx;
                    ry = ny;
                    shape = 2;
                }
                else
                {
                    rx = fx;
                    ry = fy;
                    shape = 1;
                }
            }
            else if (closest)
            {
                rx = MathF.Max(nx, 1e-4f);
                ry = MathF.Max(ny, 1e-4f);
            }
            else
            {
                // farthest-corner ellipse with the closest-side aspect (CSS Images 3)
                float bx = MathF.Max(nx, 1e-4f), by = MathF.Max(ny, 1e-4f);
                float k = MathF.Sqrt(fx * fx / (bx * bx) + fy * fy / (by * by));
                rx = bx * k;
                ry = by * k;
            }
            if (!float.IsNaN(ex))
            {
                rx = MathF.Max(ex, 1e-4f);
                ry = MathF.Max(ey, 1e-4f);
                shape = 0;
            }   // [wyrdmark-ui]
            var stops = StopList(args, first, out bool px);
            if (!rep && !px && shape == 0 && Classic(stops, out var c0, out var cm, out var c1, out var mid))
                return mid >= 0 ? Paint.Radial(c0, cm, c1, mid, cx, cy, rx, ry) : Paint.Radial(c0, c1, cx, cy, rx, ry);
            return Paint.RadialStops(stops, cx, cy, rx, ry, rep, shape);
        }
        return Paint.Solid(ParseColor(s));
    }

    private static float PosFraction(string p, bool horizontal) => p switch
    {
        "left" or "top" => 0f,
        "right" or "bottom" => 1f,
        "center" => 0.5f,
        _ => p.EndsWith('%') ? ParseFloat(p[..^1]) / 100f : 0.5f,
    };

    /// <summary>[malleus-hud] CSS colour stops: <c>color [pos [pos]]</c> with % or px positions; unpositioned stops between
    /// positioned ones spread evenly; positions never go backwards (CSS clamps to the previous).</summary>
    private static (Color C, float At)[] StopList(List<string> args, int first, out bool px)
    {
        px = false;
        var raw = new List<(Color c, float pos, bool hasPos)>();
        for (int i = first; i < args.Count; i++)
        {
            var parts = SplitSpacesKeepParens(args[i].Trim());
            if (parts.Count == 0)
                continue;
            var col = ParseColor(parts[0]);
            if (parts.Count == 1)
            {
                raw.Add((col, float.NaN, false));
                continue;
            }
            for (int k = 1; k < parts.Count && k <= 2; k++)
            {
                var pp = parts[k].Trim().ToLowerInvariant();
                float pos;
                if (pp.EndsWith('%'))
                    pos = ParseFloat(pp[..^1]) / 100f;
                else
                {
                    if (!TryParseLength(pp, out pos))
                        pos = 0;
                    if (pp != "0")
                        px = true;
                }
                raw.Add((col, pos, true));
            }
        }
        if (raw.Count == 0)
            return new[] { (Color.White, 0f) };
        if (raw.Count == 1)
            return new[] { (raw[0].c, 0f), (raw[0].c, 1f) };
        // a px-positioned list with % stops mixed in: % of nothing — treat % as fractions of the period only when not px
        if (!raw[0].hasPos)
            raw[0] = (raw[0].c, 0, true);
        if (!raw[^1].hasPos)
            raw[^1] = (raw[^1].c, px ? raw.Max(r => r.hasPos ? r.pos : 0) : 1, true);
        var o = new (Color C, float At)[raw.Count];
        float prev = float.NegativeInfinity;
        for (int i = 0; i < raw.Count; i++)
        {
            if (raw[i].hasPos)
            {
                float p = MathF.Max(prev, raw[i].pos);
                o[i] = (raw[i].c, p);
                prev = p;
                continue;
            }
            int j = i;
            while (j < raw.Count && !raw[j].hasPos)
                j++;
            float a = prev, b = MathF.Max(prev, raw[j].pos);
            for (int k = i; k < j; k++)
                o[k] = (raw[k].c, a + (b - a) * (k - i + 1) / (j - i + 1));
            i = j - 1;
        }
        return o;
    }

    /// <summary>The compact (2–3 stop) form when the stops span exactly 0..1 with at most one inner stop.</summary>
    private static bool Classic((Color C, float At)[] st, out Color c0, out Color cm, out Color c1, out float mid)
    {
        c0 = cm = c1 = default;
        mid = -1;
        if (st.Length < 2 || st.Length > 3 || MathF.Abs(st[0].At) > 1e-4f || MathF.Abs(st[^1].At - 1) > 1e-4f)
            return false;
        c0 = st[0].C;
        c1 = st[^1].C;
        cm = c0;
        if (st.Length == 3)
        {
            if (st[1].At <= 0.001f || st[1].At >= 0.999f)
                return false;
            cm = st[1].C;
            mid = st[1].At;
        }
        return true;
    }

    public static Shadow ParseShadow(string s)
    {
        var parts = SplitSpacesKeepParens(s.Trim());
        bool inset = false;
        var lens = new List<float>(4);
        Color col = new(0, 0, 0, 160);
        foreach (var p in parts)
        {
            var lp = p.ToLowerInvariant();
            if (lp == "inset")
            {
                inset = true;
                continue;
            }
            if (TryParseLength(lp, out var v))
                lens.Add(v);
            else
                col = ParseColor(p);
        }
        float x = lens.Count > 0 ? lens[0] : 0, y = lens.Count > 1 ? lens[1] : 0;
        float blur = lens.Count > 2 ? lens[2] : 0, spread = lens.Count > 3 ? lens[3] : 0;
        return new Shadow(x, y, blur, col, spread, inset);
    }

    public static Shadow[] ParseShadows(string s)
    {
        var list = SplitTopLevel(s, ',');
        var arr = new Shadow[list.Count];
        for (int i = 0; i < list.Count; i++)
            arr[i] = ParseShadow(list[i]);
        return arr;
    }

    private static Shadow ParseGlow(string v, bool inset)
    {
        float blur = 12, spread = 0;
        Color col = new(255, 200, 120, 140);
        int n = 0;
        foreach (var p in SplitSpacesKeepParens(v))
        {
            if (TryParseLength(p.ToLowerInvariant(), out var l))
            {
                if (n++ == 0)
                    blur = l;
                else
                    spread = l;
            }
            else
                col = ParseColor(p);
        }
        return new Shadow(0, 0, blur, col, spread, inset);
    }

    private static Shadow[] Append(Shadow[]? a, Shadow s)
    {
        if (a == null || a.Length == 0)
            return new[] { s };
        var r = new Shadow[a.Length + 1];
        Array.Copy(a, r, a.Length);
        r[^1] = s;
        return r;
    }

    private static void ParseTransform(UiStyle s, string lv)
    {
        if (lv == "none")
        {
            s.Scale = 1;
            s.TranslateX = 0;
            s.TranslateY = 0;
            s.Rotate = 0;
            return;
        }
        int i = 0;
        while (i < lv.Length)
        {
            int open = lv.IndexOf('(', i);
            if (open < 0)
                break;
            int close = lv.IndexOf(')', open);
            if (close < 0)
                break;
            string fn = lv[i..open].Trim();
            var args = lv[(open + 1)..close].Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            switch (fn)
            {
                case "scale":
                    s.Scale = ParseFloat(args[0]);
                    break;
                case "translate":
                    s.TranslateX = ParseLength(args[0]);
                    if (args.Length > 1)
                        s.TranslateY = ParseLength(args[1]);
                    break;
                case "translatex":
                    s.TranslateX = ParseLength(args[0]);
                    break;
                case "translatey":
                    s.TranslateY = ParseLength(args[0]);
                    break;
                case "rotate":
                    s.Rotate = ParseAngleDeg(args[0]);
                    break;
            }
            i = close + 1;
        }
    }

    public static float ParseAngleDeg(string a)
    {
        a = a.Trim();
        if (a.EndsWith("deg"))
            return ParseFloat(a[..^3]);
        if (a.EndsWith("turn"))
            return ParseFloat(a[..^4]) * 360f;
        if (a.EndsWith("grad"))
            return ParseFloat(a[..^4]) * 0.9f;
        if (a.EndsWith("rad"))
            return ParseFloat(a[..^3]) * 180f / MathF.PI;
        return ParseFloat(a);
    }

    private static float ParseTime(string t) => t.EndsWith("ms") ? ParseFloat(t[..^2]) / 1000f : ParseFloat(t.TrimEnd('s'));

    public static float ParseLength(string s)
    {
        if (TryParseLength(s, out var v))
            return v;
        throw new FormatException($"bad length '{s}'");
    }

    public static bool TryParseLength(string s, out float v)
    {
        s = s.Trim();
        v = 0;
        if (s.Length == 0)
            return false;
        // [malleus-hud] viewport units and calc() / min() / max() / clamp()
        if (NeedsEval(s))
            return TryEvalLength(s, out v, out float pct) && pct == 0;
        float mul = 1;
        if (s.EndsWith("px"))
            s = s[..^2];
        else if (s.EndsWith("rem"))
        {
            s = s[..^3];
            mul = 16;
        }
        else if (s.EndsWith("em"))
        {
            s = s[..^2];
            mul = 16;
        }
        if (s.Length == 0 || !(char.IsDigit(s[0]) || s[0] == '-' || s[0] == '.' || s[0] == '+'))
            return false;
        if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            return false;
        v *= mul;
        return true;
    }

    public static Sizing ParseSizing(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s is "auto" or "fit-content" or "max-content" or "min-content")
            return Sizing.Auto;
        if (NeedsEval(s))
            return EvalSizing(s);   // [malleus-hud] calc(100% - 8px), min(860px, 92vw), 7.5vh …
        if (s.EndsWith('%'))
            return Sizing.Percent(ParseFloat(s[..^1]));
        if (s.EndsWith("fr"))
            return Sizing.Flex(ParseFloat(s[..^2]));
        return Sizing.Fixed(ParseLength(s));
    }

    /// <summary>[wyrdmark-fp-ui] <c>max-height</c>: <c>none</c> / a length → <see cref="UiStyle.MaxHeight"/> (and the percentage cleared);
    /// a percentage or a calc() with one → <see cref="UiStyle.MaxHeightPct"/> only (the px value of an earlier rule is left as it was:
    /// without <see cref="UiStyleSheet.CssPercentMinMax"/> the layout is exactly what it was when the percentage was refused).</summary>
    private static void ParseMaxHeight(UiStyle s, string lv)
    {
        if (lv == "none")
        {
            s.MaxHeight = float.PositiveInfinity;
            s.MaxHeightPct = Sizing.Auto;
            return;
        }
        if (lv.IndexOf('%') >= 0)
        {
            var z = ParseSizing(lv);
            if (z.Mode == SizeMode.Percent)
            {
                s.MaxHeightPct = z;
                return;
            }
            if (z.Mode == SizeMode.Fixed)
            {
                s.MaxHeight = z.Value;
                s.MaxHeightPct = Sizing.Auto;
                return;
            }
            throw new FormatException($"bad length '{lv}'");
        }
        s.MaxHeight = ParseLength(lv);
        s.MaxHeightPct = Sizing.Auto;
    }

    private static Sizing[] ParseTemplate(string s)
    {
        var list = new List<Sizing>();
        foreach (var part in SplitSpacesKeepParens(s))
        {
            if (part.StartsWith("repeat("))
            {
                var args = FuncArgs(part);
                int n = (int)ParseFloat(args[0]);
                var inner = ParseTemplate(args[1]);
                for (int k = 0; k < n; k++)
                    list.AddRange(inner);
            }
            else if (part.StartsWith("minmax("))
                list.Add(ParseSizing(FuncArgs(part)[1]));
            else
                list.Add(ParseSizing(part));
        }
        return list.ToArray();
    }

    public static Insets ParseBoxValues(string s)
    {
        var p = SplitSpaces(s);
        if (p.Count == 0)
            return Insets.Zero;
        float a = ParseLength(p[0]);
        if (p.Count == 1)
            return Insets.All(a);
        float b = ParseLength(p[1]);
        if (p.Count == 2)
            return new Insets(a, b, a, b);
        float c = ParseLength(p[2]);
        if (p.Count == 3)
            return new Insets(a, b, c, b);
        return new Insets(a, b, c, ParseLength(p[3]));
    }

    private static float AutoLen(string v) => v == "auto" ? 0 : ParseLength(v);
    /// <summary>[malleus-hud] The sides a longhand leaves set: its own bit added to what the rule set before (a shorthand earlier in
    /// the same rule = all four).</summary>
    private static byte? Side(byte? cur, Insets? before, byte bit) => cur is 15 ? (byte)15 : (byte)((cur ?? 0) | bit);
    private static byte AutoBit(byte? cur, byte bit, string v) => (byte)(v == "auto" ? (cur ?? 0) | bit : (cur ?? 0) & ~bit);

    private static Sizing ParseInset(string v)
    {
        v = v.Trim();
        if (v == "auto")
            return Sizing.Auto;
        if (NeedsEval(v))
            return EvalSizing(v.ToLowerInvariant());   // [malleus-hud] calc(50% + 46px), 4vw …
        if (v.EndsWith('%'))
            return Sizing.Percent(ParseFloat(v[..^1]));
        return Sizing.Fixed(ParseLength(v));
    }

    private readonly record struct KeywordInfo(UiProp[] Props, bool Inherited);
    private static KeywordInfo K(bool inh, params UiProp[] p) => new(p, inh);
    /// <summary>Which computed properties a declaration's <c>inherit</c> / <c>initial</c> applies to.</summary>
    private static readonly Dictionary<string, KeywordInfo> KeywordProps = new()
    {
        ["layout"] = K(false, UiProp.Layout),
        ["display"] = K(false, UiProp.Display, UiProp.Layout),
        ["flex-direction"] = K(false, UiProp.Layout),
        ["width"] = K(false, UiProp.Width),
        ["height"] = K(false, UiProp.Height),
        ["min-width"] = K(false, UiProp.MinWidth),
        ["max-width"] = K(false, UiProp.MaxWidth),
        ["min-height"] = K(false, UiProp.MinHeight),
        ["max-height"] = K(false, UiProp.MaxHeight),
        ["padding"] = K(false, UiProp.Padding),
        ["margin"] = K(false, UiProp.Margin),
        ["gap"] = K(false, UiProp.Gap, UiProp.RowGap),
        ["row-gap"] = K(false, UiProp.RowGap),
        ["column-gap"] = K(false, UiProp.Gap),
        ["justify-content"] = K(false, UiProp.Justify),
        ["align-items"] = K(false, UiProp.AlignItems),
        ["align-self"] = K(false, UiProp.AlignSelf),
        ["flex-wrap"] = K(false, UiProp.FlexWrap),
        ["flex"] = K(false, UiProp.Grow, UiProp.Shrink),
        ["flex-grow"] = K(false, UiProp.Grow),
        ["flex-shrink"] = K(false, UiProp.Shrink),
        ["grid-template-columns"] = K(false, UiProp.ColumnTemplate),
        ["columns"] = K(false, UiProp.Columns),
        ["grid-auto-rows"] = K(false, UiProp.RowHeight),
        ["position"] = K(false, UiProp.Position),
        ["overflow"] = K(false, UiProp.Overflow),
        ["overflow-y"] = K(false, UiProp.Overflow),
        ["z-index"] = K(false, UiProp.ZIndex),
        ["isolation"] = K(false, UiProp.ZIndex),
        ["background"] = K(false, UiProp.Background, UiProp.Image),
        ["background-color"] = K(false, UiProp.Background),
        ["background-image"] = K(false, UiProp.Background, UiProp.Image),
        ["background-size"] = K(false, UiProp.ImageFit),
        ["border"] = K(false, UiProp.BorderWidth, UiProp.BorderColor),
        ["border-width"] = K(false, UiProp.BorderWidth),
        ["border-color"] = K(false, UiProp.BorderColor),
        ["border-radius"] = K(false, UiProp.Radius),
        ["box-shadow"] = K(false, UiProp.Shadows),
        ["outline"] = K(false, UiProp.OutlineWidth, UiProp.OutlineColor),
        ["outline-offset"] = K(false, UiProp.OutlineOffset),
        ["opacity"] = K(false, UiProp.Opacity),
        ["transform"] = K(false, UiProp.Transform),
        ["transition"] = K(false, UiProp.Transition),
        ["filter"] = K(false, UiProp.Grayscale),
        ["pointer-events"] = K(false, UiProp.PointerEvents),
        ["scrollbar-width"] = K(false, UiProp.Scrollbar),
        ["scrollbar-color"] = K(false, UiProp.Scrollbar),
        ["-ui-scrollbar"] = K(false, UiProp.Scrollbar),
        ["color"] = K(true, UiProp.Color),
        ["font-family"] = K(true, UiProp.FontFamily),
        ["font-size"] = K(true, UiProp.FontSize),
        ["font-weight"] = K(true, UiProp.FontWeight),
        ["font-style"] = K(true, UiProp.Italic),
        ["font"] = K(true, UiProp.FontFamily, UiProp.FontSize, UiProp.FontWeight, UiProp.Italic),
        ["letter-spacing"] = K(true, UiProp.LetterSpacing),
        ["line-height"] = K(true, UiProp.LineHeight),
        ["text-transform"] = K(true, UiProp.TextTransform),
        ["text-align"] = K(true, UiProp.TextAlign),
        ["vertical-align"] = K(false, UiProp.VerticalAlign),
        ["white-space"] = K(true, UiProp.TextWrap),
        ["text-overflow"] = K(false, UiProp.Ellipsis),
        ["-webkit-line-clamp"] = K(false, UiProp.MaxLines),
        ["text-shadow"] = K(true, UiProp.TextShadow, UiProp.TextGlow),
        ["-webkit-text-stroke"] = K(true, UiProp.TextOutline),
        ["rich"] = K(true, UiProp.Rich),
    };

    private static Insets With(Insets? cur, float? top = null, float? right = null, float? bottom = null, float? left = null)
    {
        var c = cur ?? Insets.Zero;
        return new Insets(top ?? c.Top, right ?? c.Right, bottom ?? c.Bottom, left ?? c.Left);
    }

    public static FlexJustify ParseJustify(string s) => s switch
    {
        "center" => FlexJustify.Center,
        "end" or "flex-end" or "right" => FlexJustify.End,
        "space-between" => FlexJustify.SpaceBetween,
        "space-around" => FlexJustify.SpaceAround,
        "space-evenly" => FlexJustify.SpaceEvenly,
        _ => FlexJustify.Start,
    };

    public static FlexAlign ParseAlign(string s) => s switch
    {
        "center" => FlexAlign.Center,
        "end" or "flex-end" => FlexAlign.End,
        "stretch" or "normal" => FlexAlign.Stretch,
        _ => FlexAlign.Start,
    };

    public static float ParseFloat(string s) => float.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static Texture? TextureByName(string name) => UiLoader.ResolveTexture(name);

    private static string UrlArg(string v)
    {
        int open = v.IndexOf('(');
        int close = v.LastIndexOf(')');
        if (open < 0 || close < open)
            return v.Trim();
        return v[(open + 1)..close].Trim().Trim('"', '\'');
    }

    // ── tokenising ───────────────────────────────────────────────────────────

    /// <summary>Split on <paramref name="sep"/> outside parentheses.</summary>
    public static List<string> SplitTopLevel(string s, char sep)
    {
        var list = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '(')
                depth++;
            else if (c == ')')
                depth--;
            else if (c == sep && depth == 0)
            {
                var part = s[start..i].Trim();
                if (part.Length > 0)
                    list.Add(part);
                start = i + 1;
            }
        }
        var last = s[start..].Trim();
        if (last.Length > 0)
            list.Add(last);
        return list;
    }

    private static List<string> SplitSpaces(string s)
        => s.Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>Split on whitespace outside parentheses (so <c>rgba(0, 0, 0, .5)</c> stays whole).</summary>
    /// <summary>[malleus-sweep] A one-layer background shorthand with a colour and a gradient (either order): true with both parts.</summary>
    private static bool SplitColorAndGradient(string v, out string color, out string gradient)
    {
        color = gradient = "";
        int depth = 0;
        foreach (char ch in v)
        {
            if (ch == '(')
                depth++;
            else if (ch == ')')
                depth--;
            else if (ch == ',' && depth == 0)
                return false;
        }   // several layers
        var parts = SplitSpacesKeepParens(v);
        if (parts.Count != 2)
            return false;
        static bool IsGrad(string t)
        {
            var l = t.TrimStart().ToLowerInvariant();
            return l.StartsWith("linear-gradient(") || l.StartsWith("radial-gradient(") || l.StartsWith("repeating-linear-gradient(") || l.StartsWith("repeating-radial-gradient(");
        }
        if (IsGrad(parts[0]) == IsGrad(parts[1]))
            return false;
        (gradient, color) = IsGrad(parts[0]) ? (parts[0], parts[1]) : (parts[1], parts[0]);
        return true;
    }

    private static List<string> SplitSpacesKeepParens(string s)
    {
        var list = new List<string>();
        int depth = 0, start = -1;
        for (int i = 0; i <= s.Length; i++)
        {
            char c = i < s.Length ? s[i] : ' ';
            if (c == '(')
                depth++;
            else if (c == ')')
                depth--;
            bool ws = depth == 0 && (c == ' ' || c == '\t' || c == '\n');
            if (!ws && start < 0)
                start = i;
            else if (ws && start >= 0)
            {
                list.Add(s[start..i]);
                start = -1;
            }
        }
        return list;
    }

    private static List<string> FuncArgs(string s)
    {
        int open = s.IndexOf('(');
        int close = s.LastIndexOf(')');
        if (open < 0 || close < open)
            return new List<string>();
        var inner = s[(open + 1)..close];
        // rgb(10 20 30 / 50%) modern syntax
        if (!inner.Contains(',') && (s.StartsWith("rgb", StringComparison.OrdinalIgnoreCase) || s.StartsWith("hsl", StringComparison.OrdinalIgnoreCase)))
            return inner.Replace("/", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        return SplitTopLevel(inner, ',');
    }

    private static readonly HashSet<string> _warned = new();
    private static void Warn(string msg)
    {
        if (_warned.Add(msg))
            Console.Error.WriteLine(msg);
    }

    private static readonly Dictionary<string, Color> Named = new()
    {
        ["transparent"] = new Color(0, 0, 0, 0),
        ["black"] = new Color(0, 0, 0),
        ["white"] = new Color(255, 255, 255),
        ["red"] = new Color(255, 0, 0),
        ["green"] = new Color(0, 128, 0),
        ["lime"] = new Color(0, 255, 0),
        ["blue"] = new Color(0, 0, 255),
        ["yellow"] = new Color(255, 255, 0),
        ["orange"] = new Color(255, 165, 0),
        ["purple"] = new Color(128, 0, 128),
        ["magenta"] = new Color(255, 0, 255),
        ["cyan"] = new Color(0, 255, 255),
        ["gray"] = new Color(128, 128, 128),
        ["grey"] = new Color(128, 128, 128),
        ["silver"] = new Color(192, 192, 192),
        ["gold"] = new Color(255, 215, 0),
        ["goldenrod"] = new Color(218, 165, 32),
        ["darkgoldenrod"] = new Color(184, 134, 11),
        ["crimson"] = new Color(220, 20, 60),
        ["darkred"] = new Color(139, 0, 0),
        ["maroon"] = new Color(128, 0, 0),
        ["brown"] = new Color(165, 42, 42),
        ["sienna"] = new Color(160, 82, 45),
        ["tan"] = new Color(210, 180, 140),
        ["beige"] = new Color(245, 245, 220),
        ["ivory"] = new Color(255, 255, 240),
        ["wheat"] = new Color(245, 222, 179),
        ["navy"] = new Color(0, 0, 128),
        ["teal"] = new Color(0, 128, 128),
        ["olive"] = new Color(128, 128, 0),
        ["indigo"] = new Color(75, 0, 130),
        ["violet"] = new Color(238, 130, 238),
        ["orchid"] = new Color(218, 112, 214),
        ["pink"] = new Color(255, 192, 203),
        ["salmon"] = new Color(250, 128, 114),
        ["coral"] = new Color(255, 127, 80),
        ["tomato"] = new Color(255, 99, 71),
        ["firebrick"] = new Color(178, 34, 34),
        ["skyblue"] = new Color(135, 206, 235),
        ["steelblue"] = new Color(70, 130, 180),
        ["royalblue"] = new Color(65, 105, 225),
        ["dodgerblue"] = new Color(30, 144, 255),
        ["limegreen"] = new Color(50, 205, 50),
        ["forestgreen"] = new Color(34, 139, 34),
        ["seagreen"] = new Color(46, 139, 87),
        ["darkgreen"] = new Color(0, 100, 0),
        ["chartreuse"] = new Color(127, 255, 0),
        ["khaki"] = new Color(240, 230, 140),
        ["darkgray"] = new Color(169, 169, 169),
        ["darkgrey"] = new Color(169, 169, 169),
        ["dimgray"] = new Color(105, 105, 105),
        ["lightgray"] = new Color(211, 211, 211),
        ["slategray"] = new Color(112, 128, 144),
        ["whitesmoke"] = new Color(245, 245, 245),
    };
}

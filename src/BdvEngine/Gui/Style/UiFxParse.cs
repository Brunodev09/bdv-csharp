using System.Globalization;

namespace BdvEngine.Gui;

public sealed partial class UiFx
{
    /// <summary>A <c>mask-image</c> value: <c>url(name)</c> (a registered texture) or a gradient.</summary>
    internal static UiMask? ParseMaskImage(string v)
    {
        var l = v.Trim();
        if (l.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
            return new UiMask { TextureName = CssParser.UrlArgPublic(l) };
        if (l.Contains("gradient(", StringComparison.OrdinalIgnoreCase))
        {
            // [wyrdmark-ui] px / calc() stops depend on the box: keep the source, rasterised per box size (UiCompositor.ResolveMask)
            bool sized = l.Contains("calc(", StringComparison.OrdinalIgnoreCase) || System.Text.RegularExpressions.Regex.IsMatch(l, @"\d(px|em|rem|vw|vh)\b");
            return new UiMask { Gradient = CssParser.ParsePaint(SizedGradient(l, 256, 256)), GradientCss = sized ? l : null };
        }
        return null;
    }

    /// <summary>[wyrdmark-ui] A linear gradient's stop positions resolved for a <paramref name="w"/> × <paramref name="h"/> box: every
    /// <c>calc()</c> / length stop becomes a percentage of the gradient line (<c>calc(100% - 90px)</c> on a 540 px line → 83.33%), so
    /// the paint can be rasterised at that size. Radial gradients and plain percentages pass through.</summary>
    internal static string SizedGradient(string css, float w, float h)
    {
        var l = css.Trim();
        int open = l.IndexOf('(');
        if (open < 0 || !l.Contains("gradient", StringComparison.OrdinalIgnoreCase))
            return l;
        bool radial = l.Contains("radial-gradient", StringComparison.OrdinalIgnoreCase);
        var args = CssParser.SplitTopLevel(l[(open + 1)..l.LastIndexOf(')')], ',');
        int first = 0;
        var a0 = args[0].Trim().ToLowerInvariant();
        float L;
        if (radial)
        {
            // the gradient ray: the circle's radius (farthest-corner / closest-side) or the ellipse's horizontal radius, in px
            var pr = CssParser.ParsePaint(l);
            L = pr.Shape == 1 ? MathF.Sqrt(pr.Rx * w * pr.Rx * w + pr.Ry * h * pr.Ry * h) : pr.Shape == 2 ? MathF.Min(pr.Rx * w, pr.Ry * h) : pr.Rx * w;
            L = MathF.Max(1e-3f, L);
            if (a0.StartsWith("circle") || a0.StartsWith("ellipse") || a0.StartsWith("at ") || a0.StartsWith("closest") || a0.StartsWith("farthest") || (a0.Length > 0 && char.IsDigit(a0[0]) && !a0.Contains('#')))
                first = 1;
        }
        else
        {
            float ang = 180;   // the CSS default: to bottom
            if (a0.EndsWith("deg") || a0.EndsWith("turn") || a0.EndsWith("rad"))
            {
                ang = CssParser.ParseAngleDeg(a0);
                first = 1;
            }
            else if (a0.StartsWith("to "))
            {
                ang = a0 switch
                {
                    "to top" => 0,
                    "to right" => 90,
                    "to bottom" => 180,
                    "to left" => 270,
                    _ => 180
                };
                first = 1;
            }
            float ar = ang * MathF.PI / 180f;
            L = MathF.Max(1e-3f, MathF.Abs(w * MathF.Sin(ar)) + MathF.Abs(h * MathF.Cos(ar)));
        }
        var sb = new System.Text.StringBuilder(l[..(open + 1)]);
        for (int i = 0; i < args.Count; i++)
        {
            if (i > 0)
                sb.Append(", ");
            var part = args[i].Trim();
            if (i < first)
            {
                sb.Append(part);
                continue;
            }
            var toks = CssParser.SplitSpacesKeepParensPublic(part);
            for (int k = 0; k < toks.Count; k++)
            {
                if (k > 0)
                    sb.Append(' ');
                var t = toks[k];
                if (k > 0 && !t.EndsWith('%') && CssParser.TryEvalLength(t, out float px, out float pct))
                    sb.Append(((pct / 100f * L + px) / L * 100f).ToString("0.####", CultureInfo.InvariantCulture)).Append('%');
                else
                    sb.Append(t);
            }
        }
        return sb.Append(')').ToString();
    }
}

public static partial class CssParser
{
    /// <summary>[malleus-hud] The text inside <c>url(…)</c> (quotes stripped).</summary>
    public static string UrlArgPublic(string v) => UrlArg(v);

    /// <summary>[malleus-hud] Browser-parity properties (layered backgrounds, filters, masks, blend modes, transform lists,
    /// per-property transitions, animations, em letter-spacing, generated content, per-side borders, grid rows / spans,
    /// text-decoration). Returns false when the property is not one of them.</summary>
    internal static bool ApplyFx(UiStyle s, string prop, string v, string lv)
    {
        switch (prop)
        {
            case "background":
            case "background-image":
                {
                    if (lv is "none" or "transparent")
                    {
                        if (prop == "background")
                            s.Background = Paint.None;
                        s.FxSet.BgLayers = Array.Empty<UiBgLayer>();
                        s.Image = null;
                        return true;
                    }
                    var parts = SplitTopLevel(v, ',');
                    bool needLayers = parts.Count > 1 || lv.Contains("url(") || lv.Contains("repeating-") || lv.Contains(" / ") || TopLevelSlash(lv);   // [wyrdmark-ui] "center/100% 100%"
                    if (!needLayers)
                        return false;   // a single colour / gradient: the classic path
                    var layers = new List<UiBgLayer>();
                    Color? color = null;
                    for (int i = 0; i < parts.Count; i++)
                    {
                        var L = ParseBgLayer(parts[i].Trim(), out var col);
                        if (L != null)
                            layers.Add(L);
                        if (col.HasValue && i == parts.Count - 1)
                            color = col;
                    }
                    s.FxSet.BgLayers = layers.ToArray();
                    if (prop == "background")
                    {
                        s.Background = color.HasValue ? Paint.Solid(color.Value) : Paint.None;
                        s.Image = null;
                    }
                    return true;
                }
            case "background-repeat":
                return true;   // (handled inside the background shorthand)
            case "background-position":
                return true;
            case "filter":
                s.FxSet.Filter = lv == "none" ? "" : v.Trim();
                s.Grayscale = lv.Contains("grayscale") && !lv.Contains("grayscale(0)") && UiFilter.Parse(v)?.IsPlainGrayscale == true;
                return true;
            case "backdrop-filter":
            case "-webkit-backdrop-filter":
                s.FxSet.Backdrop = lv == "none" ? "" : v.Trim();
                return true;
            case "mask-image":
            case "-webkit-mask-image":
                s.FxSet.MaskImage = lv == "none" ? "none" : v.Trim();
                return true;
            case "mask-size":
            case "-webkit-mask-size":
                s.FxSet.MaskSize = Pair(lv, true);
                return true;
            case "mask-position":
            case "-webkit-mask-position":
                s.FxSet.MaskPos = Pair(lv, false);
                return true;
            case "mask-repeat":
            case "-webkit-mask-repeat":
                s.FxSet.MaskRepeat = lv.Trim();
                return true;
            case "mix-blend-mode":
                s.FxSet.Blend = lv switch
                {
                    "screen" => UiBlend.Screen,
                    "multiply" => UiBlend.Multiply,
                    "plus-lighter" or "lighter" => UiBlend.Add,
                    "lighten" => UiBlend.Lighten,
                    "darken" => UiBlend.Darken,
                    _ => UiBlend.Normal
                };
                return true;
            case "transform":
                s.FxSet.Ops = ParseOps(lv);
                s.Scale = null;
                s.TranslateX = null;
                s.TranslateY = null;
                s.Rotate = null;
                return true;
            case "transform-origin":
                s.FxSet.Origin = Pair(lv, false);
                return true;
            case "transition":
                {
                    var list = new List<UiTransition>();
                    float maxDur = 0;
                    foreach (var part in SplitTopLevel(lv, ','))
                    {
                        var toks = SplitSpacesKeepParens(part.Trim());
                        UiTrProp props = UiTrProp.All;
                        float dur = 0, delay = 0;
                        int times = 0;
                        var ease = UiEasing.Ease;
                        bool named = false;
                        foreach (var t in toks)
                        {
                            if (t.EndsWith("ms") || (t.EndsWith('s') && t.Length > 1 && (char.IsDigit(t[0]) || t[0] == '.')))
                            {
                                float x = ParseTime(t);
                                if (times++ == 0)
                                    dur = x;
                                else
                                    delay = x;
                                continue;
                            }
                            if (UiEasing.TryParse(t, out var e))
                            {
                                ease = e;
                                continue;
                            }
                            if (!named)
                            {
                                props = PropOf(t);
                                named = true;
                            }
                        }
                        if (props == UiTrProp.None)
                            continue;
                        list.Add(new UiTransition(props, dur, delay, ease));
                        maxDur = MathF.Max(maxDur, dur);
                    }
                    s.FxSet.Transitions = list.ToArray();
                    s.Transition = 0;   // the per-property timing replaces the legacy exponential easing
                    return true;
                }
            case "animation":
                {
                    if (lv == "none")
                    {
                        s.FxSet.Animation = new UiAnimation("", 0, 0, UiEasing.Ease, 1, false, false, false);
                        return true;
                    }
                    var toks = SplitSpacesKeepParens(lv);
                    string name = "";
                    float dur = 0, delay = 0;
                    int times = 0;
                    var ease = UiEasing.Ease;
                    float iters = 1;
                    bool alt = false, fwd = false, back = false;
                    foreach (var t in toks)
                    {
                        if (t.EndsWith("ms") || (t.EndsWith('s') && t.Length > 1 && (char.IsDigit(t[0]) || t[0] == '.')))
                        {
                            float x = ParseTime(t);
                            if (times++ == 0)
                                dur = x;
                            else
                                delay = x;
                            continue;
                        }
                        if (UiEasing.TryParse(t, out var e))
                        {
                            ease = e;
                            continue;
                        }
                        if (t == "infinite")
                        {
                            iters = float.PositiveInfinity;
                            continue;
                        }
                        if (float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                        {
                            iters = n;
                            continue;
                        }
                        if (t is "alternate" or "alternate-reverse")
                        {
                            alt = true;
                            continue;
                        }
                        if (t is "normal" or "reverse" or "running" or "paused")
                            continue;
                        if (t == "forwards")
                        {
                            fwd = true;
                            continue;
                        }
                        if (t == "backwards")
                        {
                            back = true;
                            continue;
                        }
                        if (t == "both")
                        {
                            fwd = back = true;
                            continue;
                        }
                        name = v.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(x => x.Equals(t, StringComparison.OrdinalIgnoreCase)) ?? t;
                    }
                    s.FxSet.Animation = new UiAnimation(name, dur, delay, ease, iters, alt, fwd, back);
                    return true;
                }
            case "letter-spacing":
                if (lv.EndsWith("em") && !lv.EndsWith("rem"))
                {
                    s.FxSet.LetterSpacingEm = ParseFloat(lv[..^2]);
                    s.LetterSpacing = null;
                    return true;
                }
                s.FxSet.LetterSpacingEm = null;
                return false;
            case "content":
                s.FxSet.Content = ParseContent(v.Trim());
                return true;
            case "visibility":
                s.FxSet.Hidden = lv is "hidden" or "collapse";
                return true;   // [malleus-hud]
            case "float":
                s.FxSet.Float = lv == "left" ? (byte)1 : lv == "right" ? (byte)2 : (byte)0;
                return true;   // [malleus-hud]
            case "text-decoration":
            case "text-decoration-line":
                s.FxSet.TextDecoration = lv.Contains("line-through") ? (byte)1 : lv.Contains("underline") ? (byte)2 : (byte)0;
                return true;
            // [malleus-hud] per-corner radii: one or two lengths / percentages (horizontal, vertical: an elliptical corner)
            case "border-top-left-radius":
                s.FxSet.RTL = CornerRadius(lv);
                return true;
            case "border-top-right-radius":
                s.FxSet.RTR = CornerRadius(lv);
                return true;
            case "border-bottom-right-radius":
                s.FxSet.RBR = CornerRadius(lv);
                return true;
            case "border-bottom-left-radius":
                s.FxSet.RBL = CornerRadius(lv);
                return true;
            case "border-top":
                {
                    var b = Side(v);
                    s.FxSet.BTW = b.Width;
                    if (b.Color.HasValue)
                        s.FxSet.BTC = b.Color;
                    return true;
                }
            case "border-right":
                {
                    var b = Side(v);
                    s.FxSet.BRW = b.Width;
                    if (b.Color.HasValue)
                        s.FxSet.BRC = b.Color;
                    return true;
                }
            case "border-bottom":
                {
                    var b = Side(v);
                    s.FxSet.BBW = b.Width;
                    if (b.Color.HasValue)
                        s.FxSet.BBC = b.Color;
                    return true;
                }
            case "border-left":
                {
                    var b = Side(v);
                    s.FxSet.BLW = b.Width;
                    if (b.Color.HasValue)
                        s.FxSet.BLC = b.Color;
                    return true;
                }
            case "border-top-color":
                s.FxSet.BTC = ParseColor(v);
                return true;
            case "border-right-color":
                s.FxSet.BRC = ParseColor(v);
                return true;
            case "border-bottom-color":
                s.FxSet.BBC = ParseColor(v);
                return true;
            case "border-left-color":
                s.FxSet.BLC = ParseColor(v);
                return true;
            case "border-top-width":
                s.FxSet.BTW = TryBorderWidth(lv, out var wT) ? wT : ParseLength(lv);
                return true;
            case "border-right-width":
                s.FxSet.BRW = TryBorderWidth(lv, out var wR) ? wR : ParseLength(lv);
                return true;
            case "border-bottom-width":
                s.FxSet.BBW = TryBorderWidth(lv, out var wB) ? wB : ParseLength(lv);
                return true;
            case "border-left-width":
                s.FxSet.BLW = TryBorderWidth(lv, out var wL) ? wL : ParseLength(lv);
                return true;
            case "border":
                {
                    // the shorthand sets every side (a later side rule then overrides one); the classic uniform fields follow too
                    var b = Side(v);
                    var f = s.FxSet;
                    f.BTW = f.BRW = f.BBW = f.BLW = b.Width;
                    var col = b.Color ?? UiColor.Transparent;
                    f.BTC = f.BRC = f.BBC = f.BLC = col;
                    return false;
                }
            case "border-width":
                {
                    if (TryBorderWidth(lv, out var bw))
                    {
                        var f = s.FxSet;
                        f.BTW = f.BRW = f.BBW = f.BLW = bw;
                    }
                    return false;
                }
            case "border-color":
                {
                    var f = s.FxSet;
                    var col = ParseColor(v);
                    f.BTC = f.BRC = f.BBC = f.BLC = col;
                    return false;
                }
            case "grid-template-rows":
                s.FxSet.RowTemplate = ParseTemplatePublic(lv);
                return true;
            case "grid-row":
                s.FxSet.GridRow = Span(lv);
                return true;
            case "grid-column":
                s.FxSet.GridCol = Span(lv);
                return true;
            case "grid-template-columns":
                {
                    // repeat(auto-fill, minmax(300px, 1fr)): as many columns as fit, at least the minimum, sharing the rest
                    if (lv.StartsWith("repeat(auto-fill") || lv.StartsWith("repeat(auto-fit"))
                    {
                        var args = FuncArgs(lv);
                        var mm = args.Count > 1 ? args[1].Trim() : "1fr";
                        float min = 0;
                        if (mm.StartsWith("minmax("))
                            TryParseLength(FuncArgs(mm)[0], out min);
                        else
                            TryParseLength(mm, out min);
                        s.FxSet.AutoFillMin = min;
                        s.Layout ??= UiLayout.Grid;
                        s.ColumnTemplate = new[] { Sizing.Flex(1) };
                        return true;
                    }
                    return false;
                }
            case "white-space":
                if (lv is "pre" or "pre-wrap" or "pre-line")
                    s.FxSet.PreserveNewlines = true;
                else
                    s.FxSet.PreserveNewlines = false;
                return false;
            case "font-variant-numeric":
            case "font-variant":
            case "overscroll-behavior":
            case "user-select":
            case "-webkit-user-select":
            case "touch-action":
            case "will-change":
            case "-webkit-appearance":
            case "appearance":
            case "outline-style":
            case "text-rendering":
                return true;   // no visual effect here (the manuscript fonts have no tabular figures: Chrome draws them as is too)
                               // ([wyrdmark-integ-ui] box-sizing is the CssParser's now: UiStyleSheet.CssBoxSizing)
        }
        return false;
    }

    private static UiTrProp PropOf(string t) => t switch
    {
        "all" => UiTrProp.All,
        "opacity" => UiTrProp.Opacity,
        "transform" or "scale" or "rotate" or "translate" => UiTrProp.Transform,
        "background" or "background-color" => UiTrProp.Background,
        "color" => UiTrProp.Text,
        "border" or "border-color" or "outline" or "outline-color" or "border-bottom-color" => UiTrProp.Border,
        "box-shadow" => UiTrProp.Shadow,
        "filter" => UiTrProp.Filter,
        "mask-position" or "-webkit-mask-position" => UiTrProp.Mask,
        _ => UiTrProp.None,
    };

    private static string ParseContent(string v)
    {
        if (v is "none" or "normal")
            return "none";
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < v.Length; i++)
        {
            char q = v[i];
            if (q != '"' && q != '\'')
                continue;
            int j = i + 1;
            for (; j < v.Length && v[j] != q; j++)
            {
                if (v[j] == '\\' && j + 1 < v.Length)
                {
                    int k = j + 1;
                    int st = k;
                    while (k < v.Length && k - st < 6 && Uri.IsHexDigit(v[k]))
                        k++;
                    if (k > st)
                    {
                        sb.Append(char.ConvertFromUtf32(int.Parse(v[st..k], NumberStyles.HexNumber)));
                        j = k - 1;
                        if (j + 1 < v.Length && v[j + 1] == ' ')
                            j++;
                    }
                    else
                    {
                        sb.Append(v[k]);
                        j = k;
                    }
                }
                else
                    sb.Append(v[j]);
            }
            i = j;
        }
        return sb.ToString();
    }

    private static (float, bool, float, bool) Pair(string lv, bool size)
    {
        var p = SplitSpaces(lv.Trim());
        (float, bool) One(string t, bool horiz)
        {
            t = t.Trim();
            if (t is "auto")
                return (float.NaN, true);
            if (t is "left" or "top")
                return (0, true);
            if (t is "right" or "bottom")
                return (100, true);
            if (t == "center")
                return (50, true);
            if (t.EndsWith('%'))
                return (ParseFloat(t[..^1]), true);
            // (a zero length is 0 % too: "mask-position: 0 0" from "100% 0" is a percent transition, as in CSS)
            TryParseLength(t, out var px);
            return px == 0 ? (0, true) : (px, false);
        }
        if (p.Count == 0)
            return (0, true, 0, true);
        if (size && p.Count == 1 && p[0] is "contain" or "cover")
            return (float.NaN, true, float.NaN, true);
        var a = One(p[0], true);
        var b = p.Count > 1 ? One(p[1], false) : size ? (float.NaN, true) : (50f, true);
        if (!size && p.Count == 1 && p[0] is "top" or "bottom")
        {
            b = One(p[0], false);
            a = (50, true);
        }
        return (a.Item1, a.Item2, b.Item1, b.Item2);
    }

    private static BorderSide Side(string v)
    {
        float w = 0;
        Color? c = null;
        bool any = false, none = false;
        foreach (var part in SplitSpacesKeepParens(v))
        {
            var lp = part.ToLowerInvariant();
            if (lp is "none" or "hidden" or "0")
            {
                w = 0;
                any = none = true;
                continue;
            }
            if (lp is "solid" or "dashed" or "dotted" or "double" or "groove" or "ridge" or "inset" or "outset")
                continue;
            if (TryBorderWidth(lp, out var bw))
            {
                w = bw;
                any = true;
            }
            else
            {
                c = ParseColor(part);
            }
        }
        if (!any)
            w = 3;   // CSS medium
        // no colour given: the side keeps the uniform border colour ([malleus-church] semantics)
        return new BorderSide(none ? 0 : w, c);
    }

    /// <summary>[malleus-hud] A radius as <see cref="CornerRadii"/> stores it: px, or a percentage as −pct.</summary>
    internal static float RadiusValue(string t) => t.EndsWith('%') ? -ParseFloat(t[..^1]) : ParseLength(t);
    /// <summary>[malleus-hud] A vertical radius: 0 means "circular" in <see cref="CornerRadii"/>, so an explicit 0 (a square
    /// corner) is kept as a vanishing percentage.</summary>
    internal static float RadiusY(string t)
    {
        float y = RadiusValue(t);
        return y == 0 ? -1e-6f : y;
    }
    private static (float, float) CornerRadius(string lv)
    {
        var p = SplitSpaces(lv);
        float x = RadiusValue(p[0]);
        return (x, p.Count > 1 ? RadiusY(p[1]) : 0);
    }

    /// <summary>A border width: a length or <c>thin</c> / <c>medium</c> / <c>thick</c> (1 / 3 / 5 px, as in browsers).</summary>
    internal static bool TryBorderWidth(string lp, out float w)
    {
        switch (lp)
        {
            case "thin":
                w = 1;
                return true;
            case "medium":
                w = 3;
                return true;
            case "thick":
                w = 5;
                return true;
        }
        return TryParseLength(lp, out w);
    }

    private static (int, int) Span(string lv)
    {
        // "1 / span 2", "span 2", "2", "2 / 4"
        var parts = lv.Split('/', StringSplitOptions.TrimEntries);
        int start = 0, span = 1;
        var a = parts[0];
        if (a.StartsWith("span"))
            span = int.Parse(a[4..].Trim(), CultureInfo.InvariantCulture);
        else if (int.TryParse(a, out var st))
            start = st;
        if (parts.Length > 1)
        {
            var b = parts[1];
            if (b.StartsWith("span"))
                span = int.Parse(b[4..].Trim(), CultureInfo.InvariantCulture);
            else if (int.TryParse(b, out var end) && start > 0)
                span = Math.Max(1, end - start);
        }
        return (start, span);
    }

    internal static Sizing[] ParseTemplatePublic(string s) => ParseTemplate(s);

    private static TransformOp[] ParseOps(string lv)
    {
        if (lv == "none")
            return Array.Empty<TransformOp>();
        var ops = new List<TransformOp>();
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
            (float px, float pct) Len(string a)
            {
                a = a.Trim();
                if (a.EndsWith('%'))
                    return (0, ParseFloat(a[..^1]));
                TryEvalLength(a, out var p, out var q);
                return (p, q);
            }
            switch (fn)
            {
                case "translate":
                    {
                        var x = Len(args[0]);
                        var y = args.Length > 1 ? Len(args[1]) : (0f, 0f);
                        ops.Add(new TransformOp { Kind = 0, X = x.px, Px = x.pct, Y = y.Item1, Py = y.Item2 });
                        break;
                    }
                case "translatex":
                    {
                        var x = Len(args[0]);
                        ops.Add(new TransformOp { Kind = 0, X = x.px, Px = x.pct });
                        break;
                    }
                case "translatey":
                    {
                        var y = Len(args[0]);
                        ops.Add(new TransformOp { Kind = 0, Y = y.px, Py = y.pct });
                        break;
                    }
                case "scale":
                    {
                        float a = ParseFloat(args[0]);
                        float b = args.Length > 1 ? ParseFloat(args[1]) : a;
                        ops.Add(new TransformOp { Kind = 1, X = a, Y = b });
                        break;
                    }
                case "scalex":
                    ops.Add(new TransformOp { Kind = 1, X = ParseFloat(args[0]), Y = 1 });
                    break;
                case "scaley":
                    ops.Add(new TransformOp { Kind = 1, X = 1, Y = ParseFloat(args[0]) });
                    break;
                case "rotate":
                case "rotatez":
                    ops.Add(new TransformOp { Kind = 2, X = ParseAngleDeg(args[0]) });
                    break;
            }
            i = close + 1;
        }
        return ops.ToArray();
    }

    /// <summary>One layer of a <c>background</c> list: an image (<c>url()</c>, gradient) with position / size / repeat, or a colour
    /// (returned in <paramref name="color"/>).</summary>
    /// <summary>[wyrdmark-ui] A '/' outside parentheses (the position / size separator, written with or without spaces).</summary>
    private static bool TopLevelSlash(string v)
    {
        int depth = 0;
        foreach (char ch in v)
        {
            if (ch == '(')
                depth++;
            else if (ch == ')')
                depth--;
            else if (ch == '/' && depth == 0)
                return true;
        }
        return false;
    }

    private static UiBgLayer? ParseBgLayer(string layer, out Color? color)
    {
        color = null;
        var toks = SplitSpacesKeepParens(layer);
        // [wyrdmark-ui] "center/100%" (no spaces round the slash, as browsers accept): split into position, "/", size
        for (int k = 0; k < toks.Count; k++)
        {
            var t = toks[k];
            int depth = 0, cut = -1;
            for (int i = 0; i < t.Length; i++)
            {
                char ch = t[i];
                if (ch == '(')
                    depth++;
                else if (ch == ')')
                    depth--;
                else if (ch == '/' && depth == 0)
                {
                    cut = i;
                    break;
                }
            }
            if (cut <= 0 || t.Length == 1)
                continue;
            toks[k] = t[..cut];
            toks.Insert(k + 1, "/");
            if (cut + 1 < t.Length)
                toks.Insert(k + 2, t[(cut + 1)..]);
            k++;
        }
        UiBgLayer? L = null;
        var pos = new List<string>();
        var size = new List<string>();
        bool afterSlash = false;
        string? rep = null;
        foreach (var t0 in toks)
        {
            var t = t0.Trim();
            var tl = t.ToLowerInvariant();
            if (tl.StartsWith("url("))
            {
                L ??= new UiBgLayer();
                L.ImageName = UrlArg(t);
                continue;
            }
            if (tl.Contains("gradient("))
            {
                L ??= new UiBgLayer();
                L.Paint = ParsePaint(t);
                if (!tl.Contains("repeating-") && (tl.Contains("calc(") || (tl.Contains("radial-gradient") && System.Text.RegularExpressions.Regex.IsMatch(tl, @"\d(px|em|rem)\b"))))
                    L.GradientCss = t;
                continue;
            }   // [wyrdmark-ui] radial px / calc() stops: resolved per tile (linear px stops the GPU path already does)
            if (tl == "/")
            {
                afterSlash = true;
                continue;
            }
            if (tl.StartsWith("/"))
            {
                afterSlash = true;
                tl = tl[1..];
                if (tl.Length == 0)
                    continue;
            }
            if (tl is "repeat" or "no-repeat" or "repeat-x" or "repeat-y" or "space" or "round")
            {
                rep = tl;
                continue;
            }
            if (tl is "border-box" or "padding-box" or "content-box" or "fixed" or "scroll" or "local")
                continue;
            if (afterSlash)
            {
                size.Add(tl);
                continue;
            }
            if (tl is "left" or "right" or "top" or "bottom" or "center" || tl.EndsWith('%') || TryParseLength(tl, out _))
            {
                pos.Add(tl);
                continue;
            }
            if (TryParseColor(t.AsSpan(), out var c))
            {
                color = c;
                continue;
            }
        }
        if (L == null)
            return null;
        if (pos.Count > 0)
        {
            var p = Pair(string.Join(' ', pos), false);
            L.PosX = p.Item1;
            L.PosXPct = p.Item2;
            L.PosY = p.Item3;
            L.PosYPct = p.Item4;
        }
        if (size.Count > 0)
        {
            if (size[0] == "contain")
                L.SizeMode = 1;
            else if (size[0] == "cover")
                L.SizeMode = 2;
            else
            {
                L.SizeMode = 3;
                var p = Pair(string.Join(' ', size), true);
                L.SizeX = p.Item1;
                L.SizeXPct = p.Item2;
                L.SizeY = p.Item3;
                L.SizeYPct = p.Item4;
            }
        }
        if (rep != null)
        {
            L.RepeatX = rep is "repeat" or "repeat-x" or "space" or "round";
            L.RepeatY = rep is "repeat" or "repeat-y" or "space" or "round";
        }
        return L;
    }
}

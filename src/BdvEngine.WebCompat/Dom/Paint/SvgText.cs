using System.Globalization;
using System.Numerics;
using BdvEngine.Dom.Typography;

namespace BdvEngine.Dom.Paint;

// SVG text (SVG 2 §11, as Chrome's LayoutNG SVG text does it): <text> / <tspan> / <textPath> content laid out character by
// character — white space collapsed like CSS (xml:space="preserve" / white-space: pre keep it), fonts resolved by the DOM's
// font registry (web-font aliases, @font-face) and shaped like HTML text (kerning, letter- / word-spacing), x / y / dx / dy /
// rotate lists, text chunks anchored by text-anchor, dominant-baseline shifts from Blink's rounded font metrics, textLength
// (spacing / spacingAndGlyphs), textPath along a path; painted with the canvas text rasteriser (fill like fillText, stroke of
// the glyph outlines, paint-order, url(#gradient) over the text's glyph-cell box).
internal static partial class SvgRaster
{
    /// <summary>Text properties of an element (presentation attributes / style) over the inherited ones.</summary>
    private static void InheritText(SvgNode n, Dictionary<string, string>? style, St st)
    {
        string? v;
        if (style != null && style.TryGetValue("font", out var font) && FontSpec.Parse(font) is { } fs)
        {
            st.FontFamily = string.Join(", ", fs.Families.Select(f => "'" + f + "'"));
            st.FontSize = (float)fs.SizePx;
            st.FontWeight = fs.Weight;
            st.Italic = fs.Italic;
        }
        if ((v = Attr(n, "font-family", style)) != null && v.Trim().Length > 0 && v.Trim() != "inherit")
            st.FontFamily = v;
        if ((v = Attr(n, "font-size", style)) != null)
            st.FontSize = FontSizeOf(v, st.FontSize);
        if ((v = Attr(n, "font-weight", style)) != null)
        {
            var w = v.Trim().ToLowerInvariant();
            st.FontWeight = w switch
            {
                "normal" => 400,
                "bold" => 700,
                "bolder" => st.FontWeight < 350 ? 400 : st.FontWeight < 550 ? 700 : 900,
                "lighter" => st.FontWeight < 100 ? st.FontWeight : st.FontWeight < 550 ? 100 : st.FontWeight < 750 ? 400 : 700,
                _ => int.TryParse(w, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iw) && iw >= 1 && iw <= 1000 ? iw : st.FontWeight,
            };
        }
        if ((v = Attr(n, "font-style", style)) != null)
        {
            var fsv = v.Trim().ToLowerInvariant();
            if (fsv is "normal" or "italic" or "oblique")
                st.Italic = fsv != "normal";
        }
        if ((v = Attr(n, "letter-spacing", style)) != null)
            st.LetterSpacing = SpacingOf(v, st.FontSize);
        if ((v = Attr(n, "word-spacing", style)) != null)
            st.WordSpacing = SpacingOf(v, st.FontSize);
        if ((v = Attr(n, "text-anchor", style)) != null && v.Trim() is "start" or "middle" or "end")
            st.TextAnchor = v.Trim();
        if ((v = Attr(n, "dominant-baseline", style)) != null)
            st.DominantBaseline = v.Trim().ToLowerInvariant();
        if ((v = Attr(n, "font-kerning", style)) != null)
            st.NoKerning = v.Trim() == "none";
        if ((v = n.Get("xml:space")) != null)
            st.PreserveSpace = v.Trim() == "preserve";
        if ((v = Attr(n, "white-space", style)) != null)
            st.PreserveSpace = v.Trim() is "pre" or "pre-wrap" or "break-spaces";
    }

    private static float FontSizeOf(string v, float parent)
    {
        v = v.Trim().ToLowerInvariant();
        switch (v)
        {
            case "xx-small":
                return 9;
            case "x-small":
                return 10;
            case "small":
                return 13;
            case "medium":
                return 16;
            case "large":
                return 18;
            case "x-large":
                return 24;
            case "xx-large":
                return 32;
            case "xxx-large":
                return 48;
            case "smaller":
                return parent / 1.2f;
            case "larger":
                return parent * 1.2f;
        }
        float k = 1;
        if (v.EndsWith("em") && !v.EndsWith("rem"))
        {
            k = parent;
            v = v[..^2];
        }
        else if (v.EndsWith("rem"))
        {
            k = 16;
            v = v[..^3];
        }
        else if (v.EndsWith('%'))
        {
            k = parent / 100;
            v = v[..^1];
        }
        else if (v.EndsWith("pt"))
        {
            k = 4f / 3;
            v = v[..^2];
        }
        else if (v.EndsWith("px"))
            v = v[..^2];
        return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f >= 0 ? f * k : parent;
    }

    private static float SpacingOf(string v, float fontSize)
    {
        v = v.Trim().ToLowerInvariant();
        if (v == "normal")
            return 0;
        float k = 1;
        if (v.EndsWith("em") && !v.EndsWith("rem"))
        {
            k = fontSize;
            v = v[..^2];
        }
        else if (v.EndsWith("px"))
            v = v[..^2];
        return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f * k : 0;
    }

    private static string[] Families(string list)
    {
        var r = new List<string>();
        foreach (var part in SplitCommas(list))
        {
            var f = part.Trim();
            if (f.Length >= 2 && (f[0] == '"' || f[0] == '\'') && f[^1] == f[0])
                f = f[1..^1];
            if (f.Length > 0)
                r.Add(f);
        }
        if (r.Count == 0)
            r.Add("Times");
        return r.ToArray();
    }

    private static IEnumerable<string> SplitCommas(string s)
    {
        int st = 0;
        char q = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            if (q != '\0')
            {
                if (s[i] == q)
                    q = '\0';
                continue;
            }
            if (s[i] is '"' or '\'')
            {
                q = s[i];
                continue;
            }
            if (s[i] == ',')
            {
                yield return s[st..i];
                st = i + 1;
            }
        }
        yield return s[st..];
    }

    // ── layout ─────────────────────────────────────────────────────────────────

    private sealed class TChar
    {
        public int Cp;
        public string Str = "";
        public SvgNode Owner = null!;
        public St Style = null!;
        public SvgNode? Path;          // the textPath ancestor
        public float? X, Y, Rot;
        public float Dx, Dy;
        public FontInfo Font = null!;
        public FontFace Face = null!;
        public int Glyph;
        public double Adv;
        public double PX, PY;           // origin on the baseline (before the baseline shift); along-path distance in a textPath
        public double Shift;            // dominant-baseline shift (down)
        public double Angle, ScaleX = 1;
        public bool Hidden, ChunkStart;
        public float Ascent, Descent;
    }

    private sealed class TextLayout
    {
        public readonly List<TChar> Chars = new();
        public readonly List<(SvgNode node, St st, int start, int end)> Elements = new();
    }

    /// <summary>[dom-text] The text's screen scaling factor while it is laid out (Blink's CalculateScreenFontSizeScalingFactor:
    /// √((a²+b²+c²+d²)/2) of its CTM to the screen); 0 = 1.</summary>
    [ThreadStatic] internal static float TextScale;

    internal static float ScaleOf(in Css.Affine2 m) => MathF.Sqrt((m.A * m.A + m.B * m.B + m.C * m.C + m.D * m.D) / 2);

    private static TextLayout LayoutText(SvgNode text, St st)
    {
        var L = new TextLayout();
        var chars = L.Chars;
        // 1. characters, white space processed (CSS white-space: nowrap / pre — xml:space="preserve")
        void Walk(SvgNode node, St nst, SvgNode? path)
        {
            int start = chars.Count;
            int ei = L.Elements.Count;
            L.Elements.Add((node, nst, start, start));
            foreach (var k in node.Kids)
            {
                if (k.Tag == "#text")
                {
                    var s = k.Text ?? "";
                    for (int i = 0; i < s.Length; i++)
                    {
                        int cp = s[i];
                        string str = s[i].ToString();
                        if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                        {
                            cp = char.ConvertToUtf32(s[i], s[i + 1]);
                            str = s.Substring(i, 2);
                            i++;
                        }
                        if (cp is '\n' or '\r' or '\t')
                        {
                            cp = ' ';
                            str = " ";
                        }
                        if (cp == ' ' && !nst.PreserveSpace && (chars.Count == 0 || (chars[^1].Cp == ' ' && !chars[^1].Style.PreserveSpace)))
                            continue;
                        chars.Add(new TChar { Cp = cp, Str = str, Owner = node, Style = nst, Path = path });
                    }
                }
                else if (k.Tag is "tspan" or "textPath" or "a")
                {
                    var ks = ParseStyle(k);
                    if (Attr(k, "display", ks) == "none")
                        continue;
                    var kst = nst.Clone();
                    Inherit(k, ks, kst);
                    SvgNode? kp = path;
                    if (k.Tag == "textPath")
                        kp = path == null ? k : path;   // nested textPaths are not rendered on a path of their own
                    Walk(k, kst, kp);
                }
            }
            L.Elements[ei] = (node, nst, start, chars.Count);
        }
        Walk(text, st, null);
        // a collapsible space at the end of the text is removed
        if (chars.Count > 0 && chars[^1].Cp == ' ' && !chars[^1].Style.PreserveSpace)
        {
            chars.RemoveAt(chars.Count - 1);
            for (int i = 0; i < L.Elements.Count; i++)
            {
                var e = L.Elements[i];
                if (e.end > chars.Count)
                    L.Elements[i] = (e.node, e.st, Math.Min(e.start, chars.Count), chars.Count);
            }
        }
        if (chars.Count == 0)
            return L;

        // 2. per-character positioning lists: an element's values apply to its characters in order; descendants override
        foreach (var (node, _, start, end) in L.Elements)
        {
            int n = end - start;
            if (n <= 0)
                continue;
            if (node.Tag != "textPath")
            {
                if (node.Get("x") is { } xs)
                {
                    var a = Lengths(xs, 0);
                    for (int i = 0; i < a.Count && i < n; i++)
                        chars[start + i].X = a[i];
                }
                if (node.Get("y") is { } ys)
                {
                    var a = Lengths(ys, 1);
                    for (int i = 0; i < a.Count && i < n; i++)
                        chars[start + i].Y = a[i];
                }
            }
            if (node.Get("dx") is { } dxs)
            {
                var a = Lengths(dxs, 0);
                for (int i = 0; i < a.Count && i < n; i++)
                    chars[start + i].Dx = a[i];
            }
            if (node.Get("dy") is { } dys)
            {
                var a = Lengths(dys, 1);
                for (int i = 0; i < a.Count && i < n; i++)
                    chars[start + i].Dy = a[i];
            }
            if (node.Get("rotate") is { } rs)
            {
                var a = Nums(rs);
                if (a.Count > 0)
                for (int i = 0; i < n; i++)
                    chars[start + i].Rot = a[Math.Min(i, a.Count - 1)];
            }
        }

        // 3. fonts and shaping: runs of characters with the same font and spacing are shaped together (kerning)
        int r0 = 0;
        while (r0 < chars.Count)
        {
            var s0 = chars[r0].Style;
            var font = FontRegistry.Get(Families(s0.FontFamily), Math.Max(0, s0.FontSize), s0.FontWeight, s0.Italic);
            int r1 = r0 + 1;
            while (r1 < chars.Count)
            {
                var s1 = chars[r1].Style;
                if (!ReferenceEquals(s1, s0) && (s1.FontFamily != s0.FontFamily || s1.FontSize != s0.FontSize || s1.FontWeight != s0.FontWeight || s1.Italic != s0.Italic
                    || s1.LetterSpacing != s0.LetterSpacing || s1.WordSpacing != s0.WordSpacing || s1.NoKerning != s0.NoKerning))
                    break;
                r1++;
            }
            var sb = new System.Text.StringBuilder();
            for (int i = r0; i < r1; i++)
                sb.Append(chars[i].Str);
            var shaped = TextShaper.Shape(sb.ToString(), font, s0.LetterSpacing, s0.WordSpacing, !s0.NoKerning);
            // [dom-text] Blink lays SVG text out with the font scaled to the screen (LayoutSVGInlineText's scaling factor): the
            // rounded ascent / descent are those of the scaled font, back in user units (client heights are whole px)
            double k = TextScale > 0 && float.IsFinite(TextScale) ? TextScale : 1;
            var (asc, desc, _) = Canvas2D.BlinkMetrics(font.Face, font.Size * k);
            asc /= k;
            desc /= k;
            int off = 0;
            for (int i = r0; i < r1; i++)
            {
                var ch = chars[i];
                int len = ch.Str.Length;
                ch.Font = font;
                ch.Face = shaped.Face[off] ?? font.Face;
                ch.Glyph = shaped.Glyph[off];
                ch.Adv = shaped.X[off + len] - shaped.X[off];
                ch.Ascent = (float)asc;
                ch.Descent = (float)desc;
                off += len;
            }
            r0 = r1;
        }

        // 4. positions: the current text position advances by each glyph; absolute x / y (and a textPath) start a chunk
        double cx = 0, cy = 0;
        SvgNode? curPath = null;
        for (int i = 0; i < chars.Count; i++)
        {
            var ch = chars[i];
            if (ch.Path != curPath)
            {
                if (ch.Path != null)
                {
                    cx = StartOffset(ch.Path);
                    cy = 0;
                    ch.ChunkStart = true;
                }
                else if (curPath != null)
                {
                    ch.ChunkStart = true;
                }
                curPath = ch.Path;
            }
            if (i == 0)
                ch.ChunkStart = true;
            if (ch.X is { } x)
            {
                cx = x;
                ch.ChunkStart = true;
            }
            if (ch.Y is { } y && ch.Path == null)
            {
                cy = y;
                ch.ChunkStart = true;
            }
            cx += ch.Dx;
            cy += ch.Dy;
            ch.PX = cx;
            ch.PY = cy;
            ch.Angle = ch.Rot ?? 0;
            cx += ch.Adv;
        }

        // 5. textLength (per element, innermost first): lengthAdjust="spacing" spreads the difference over the gaps,
        // "spacingAndGlyphs" scales the run horizontally
        for (int ei = L.Elements.Count - 1; ei >= 0; ei--)
        {
            var (node, _, start, end) = L.Elements[ei];
            if (end - start <= 0 || node.Get("textLength") is not { } tls)
                continue;
            float tl = Num(tls, float.NaN);
            if (!(tl >= 0))
                continue;
            double x0 = double.MaxValue, x1 = double.MinValue;
            for (int i = start; i < end; i++)
            {
                x0 = Math.Min(x0, chars[i].PX);
                x1 = Math.Max(x1, chars[i].PX + chars[i].Adv);
            }
            double natural = x1 - x0;
            if (natural <= 0)
                continue;
            bool glyphs = (node.Get("lengthAdjust") ?? "spacing").Trim() == "spacingAndGlyphs";
            if (glyphs)
            {
                double k = tl / natural;
                for (int i = start; i < end; i++)
                {
                    chars[i].PX = x0 + (chars[i].PX - x0) * k;
                    chars[i].Adv *= k;
                    chars[i].ScaleX *= k;
                }
                for (int i = end; i < chars.Count && !chars[i].ChunkStart; i++)
                    chars[i].PX += tl - natural;
            }
            else if (end - start > 1)
            {
                double gap = (tl - natural) / (end - start - 1);
                for (int i = start + 1; i < end; i++)
                    chars[i].PX += gap * (i - start);
                for (int i = end; i < chars.Count && !chars[i].ChunkStart; i++)
                    chars[i].PX += tl - natural;
            }
        }

        // 6. text-anchor per chunk (the anchor of the chunk's first character)
        for (int c0 = 0; c0 < chars.Count;)
        {
            int c1 = c0 + 1;
            while (c1 < chars.Count && !chars[c1].ChunkStart)
                c1++;
            var anchor = chars[c0].Style.TextAnchor;
            if (anchor is "middle" or "end")
            {
                double x0 = double.MaxValue, x1 = double.MinValue;
                for (int i = c0; i < c1; i++)
                {
                    x0 = Math.Min(x0, chars[i].PX);
                    x1 = Math.Max(x1, chars[i].PX + chars[i].Adv);
                }
                double shift = anchor == "middle" ? -(x1 - x0) / 2 : -(x1 - x0);
                for (int i = c0; i < c1; i++)
                    chars[i].PX += shift;
            }
            c0 = c1;
        }

        // 7. dominant-baseline
        foreach (var ch in chars)
            ch.Shift = BaselineShift(ch);

        // 8. textPath: the glyph's midpoint goes on the path, rotated along its tangent
        Dictionary<SvgNode, PathSampler?>? samplers = null;
        foreach (var ch in chars)
        {
            if (ch.Path == null)
                continue;
            samplers ??= new();
            if (!samplers.TryGetValue(ch.Path, out var sp))
                samplers[ch.Path] = sp = SamplerFor(ch.Path);
            double mid = ch.PX + ch.Adv / 2;
            if (sp == null || mid < 0 || mid > sp.Length)
            {
                ch.Hidden = true;
                continue;
            }
            sp.At(mid, out var p, out double ang);
            double co = Math.Cos(ang), si = Math.Sin(ang), off = ch.PY + ch.Shift;
            ch.PX = p.X - co * ch.Adv / 2 - si * off;
            ch.PY = p.Y - si * ch.Adv / 2 + co * off;
            ch.Shift = 0;
            ch.Angle += ang * 180 / Math.PI;
        }
        return L;
    }

    private static List<float> Lengths(string s, int axis)
    {
        var r = new List<float>();
        foreach (var part in s.Split(new[] { ' ', ',', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            r.Add(Pct(part, 0, axis));
        return r;
    }

    private static double StartOffset(SvgNode textPath)
    {
        var so = textPath.Get("startOffset");
        if (so == null)
            return 0;
        so = so.Trim();
        if (so.EndsWith('%'))
            return SamplerFor(textPath) is { } sp ? Num(so[..^1], 0) / 100 * sp.Length : 0;
        return Num(so, 0);
    }

    private static PathSampler? SamplerFor(SvgNode textPath)
    {
        CanvasPath? path = null;
        if (textPath.Get("path") is { } d)
            path = new CanvasPath(d);
        else if (Ref(textPath.Get("href") ?? textPath.Get("xlink:href")) is { } target)
        {
            path = target.Tag == "path" ? new CanvasPath(target.Get("d") ?? "") : ShapeOf(target);
            if (path != null && target.Get("transform") is { } tf)
            {
                var m = ParseTransform(tf);
                var mapped = new CanvasPath();
                mapped.Data.CopyFrom(path.Data);
                mapped.Data.Transform(new CanvasRaster.Affine(m.A, m.B, m.C, m.D, m.E, m.F));
                path = mapped;
            }
        }
        return path == null ? null : new PathSampler(path.Data);
    }

    /// <summary>The y shift (down) of a character's baseline for its element's dominant-baseline (Blink's font metrics:
    /// rounded ascent / descent, x-height).</summary>
    private static double BaselineShift(TChar ch)
    {
        double a = ch.Ascent, d = ch.Descent;
        return ch.Style.DominantBaseline switch
        {
            "middle" => Canvas2D.XHeightEm(ch.Font.Face) * ch.Font.Size / 2,
            "central" => (a - d) / 2,
            "hanging" => a * 0.8,
            "text-before-edge" or "text-top" => a,
            "text-after-edge" or "text-bottom" or "ideographic" => -d,
            "mathematical" => a / 2,
            _ => 0,
        };
    }

    private static (float x0, float y0, float x1, float y1)? CellBounds(TextLayout L, int start, int end)
    {
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        for (int i = start; i < end; i++)
        {
            var ch = L.Chars[i];
            if (ch.Hidden)
                continue;
            double oy = ch.PY + ch.Shift;
            if (ch.Angle == 0)
            {
                x0 = MathF.Min(x0, (float)ch.PX);
                x1 = MathF.Max(x1, (float)(ch.PX + ch.Adv));
                y0 = MathF.Min(y0, (float)(oy - ch.Ascent));
                y1 = MathF.Max(y1, (float)(oy + ch.Descent));
                continue;
            }
            double r = ch.Angle * Math.PI / 180, co = Math.Cos(r), si = Math.Sin(r);
            foreach (var (u, v) in new[] { (0.0, -(double)ch.Ascent), (ch.Adv, -(double)ch.Ascent), (0.0, (double)ch.Descent), (ch.Adv, (double)ch.Descent) })
            {
                float px = (float)(ch.PX + u * co - v * si), py = (float)(oy + u * si + v * co);
                x0 = MathF.Min(x0, px);
                x1 = MathF.Max(x1, px);
                y0 = MathF.Min(y0, py);
                y1 = MathF.Max(y1, py);
            }
        }
        return x0 == float.MaxValue ? null : (x0, y0, x1, y1);
    }

    /// <summary>getBBox of a &lt;text&gt;: the union of its glyph cells (advance × font ascent + descent).</summary>
    private static (float x0, float y0, float x1, float y1)? TextBBox(SvgNode text)
    {
        var st = new St();
        Inherit(text, ParseStyle(text), st);
        var L = LayoutText(text, st);
        return CellBounds(L, 0, L.Chars.Count);
    }

    // ── paint ──────────────────────────────────────────────────────────────────

    private static void DrawText(SvgNode text, Canvas2D c, St st)
    {
        var ctm = c.getTransform();
        float prevScale = TextScale;
        TextScale = (float)Math.Sqrt((ctm.a * ctm.a + ctm.b * ctm.b + ctm.c * ctm.c + ctm.d * ctm.d) / 2);
        TextLayout L;
        try
        {
            L = LayoutText(text, st);
        }
        finally { TextScale = prevScale; }
        if (L.Chars.Count == 0)
            return;
        // bounding boxes of the elements (objectBoundingBox paint servers): the element's own characters and descendants'
        var boxes = new Dictionary<SvgNode, (float, float, float, float)?>();
        (float, float, float, float)? BoxOf(SvgNode node)
        {
            if (boxes.TryGetValue(node, out var b))
                return b;
            foreach (var e in L.Elements)
            if (ReferenceEquals(e.node, node))
            {
                b = CellBounds(L, e.start, e.end);
                break;
            }
            boxes[node] = b;
            return b;
        }
        double ga = c.globalAlpha;
        var glyphs = new List<Canvas2D.PlacedSvgGlyph>();
        int i0 = 0;
        while (i0 < L.Chars.Count)
        {
            var owner = L.Chars[i0].Owner;
            var ost = L.Chars[i0].Style;
            int i1 = i0 + 1;
            while (i1 < L.Chars.Count && ReferenceEquals(L.Chars[i1].Owner, owner) && ReferenceEquals(L.Chars[i1].Font, L.Chars[i0].Font))
                i1++;
            var ostyle = ParseStyle(owner);
            bool visible = Attr(owner, "visibility", ostyle) is not ("hidden" or "collapse");
            var font = L.Chars[i0].Font;
            if (visible && font.Size > 0)
            {
                glyphs.Clear();
                for (int i = i0; i < i1; i++)
                {
                    var ch = L.Chars[i];
                    if (ch.Hidden || ch.Glyph == 0 && ch.Cp == ' ')
                        continue;
                    glyphs.Add(new Canvas2D.PlacedSvgGlyph { Face = ch.Face, Glyph = ch.Glyph, Codepoint = ch.Cp, X = ch.PX, Y = ch.PY + ch.Shift, Rotate = ch.Angle, ScaleX = ch.ScaleX });
                }
                if (glyphs.Count > 0)
                    PaintGlyphs(c, glyphs, font, ost, () => BoxOf(owner), ga);
            }
            i0 = i1;
        }
        c.globalAlpha = ga;
    }

    private static void PaintGlyphs(Canvas2D c, List<Canvas2D.PlacedSvgGlyph> glyphs, FontInfo font, St st, Func<(float, float, float, float)?> bbox, double ga)
    {
        string fill = st.Fill.Trim(), stroke = st.Stroke.Trim();
        if (fill.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
            fill = st.Color;
        if (stroke.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
            stroke = st.Color;
        CanvasStyle? fillStyle = fill == "none" ? null : fill.StartsWith("url(", StringComparison.OrdinalIgnoreCase) ? PaintServer(fill, st, bbox) : fill;
        CanvasStyle? strokeStyle = stroke == "none" ? null : stroke.StartsWith("url(", StringComparison.OrdinalIgnoreCase) ? PaintServer(stroke, st, bbox) : stroke;
        void DoFill()
        {
            if (fillStyle is null)
                return;
            c.fillStyle = fillStyle;
            c.globalAlpha = ga * Math.Clamp(st.FillOpacity, 0, 1);
            c.FillSvgGlyphs(glyphs, font.Size, font.SynthBold, font.SynthItalic);
        }
        void DoStroke()
        {
            if (strokeStyle is null || st.StrokeWidth <= 0)
                return;
            SetStroke(c, st, strokeStyle, ga);
            c.StrokeSvgGlyphs(glyphs, font.Size, font.SynthItalic);
            c.lineDashOffset = 0;
        }
        if (StrokeFirst(st.PaintOrder))
        {
            DoStroke();
            DoFill();
        }
        else
        {
            DoFill();
            DoStroke();
        }
        c.globalAlpha = ga;
    }

    /// <summary>The shape of a basic shape element as a path (textPath / mpath targets).</summary>
    private static CanvasPath? ShapeOf(SvgNode n) => Shape(n);
}

/// <summary>Distance along a path → point and tangent angle (flattened outline; moveTo gaps are not counted).</summary>
internal sealed class PathSampler
{
    private readonly List<(Vector2 a, Vector2 b, double start, double len)> _segs = new();
    public double Length
    {
        get;
    }

    public PathSampler(BdvEngine.CanvasRaster.PathData d)
    {
        double acc = 0;
        Vector2 cur = default, start = default;
        int pi = 0, wi = 0;
        void Seg(Vector2 a, Vector2 b)
        {
            double l = (b - a).Length();
            if (l <= 0)
                return;
            _segs.Add((a, b, acc, l));
            acc += l;
        }
        for (int v = 0; v < d.VerbCount; v++)
        {
            switch (d.Verbs[v])
            {
                case BdvEngine.CanvasRaster.Verb.Move:
                    cur = start = d.Pts[pi++];
                    break;
                case BdvEngine.CanvasRaster.Verb.Line:
                    {
                        var p = d.Pts[pi++];
                        Seg(cur, p);
                        cur = p;
                        break;
                    }
                case BdvEngine.CanvasRaster.Verb.Quad:
                case BdvEngine.CanvasRaster.Verb.Conic:
                    {
                        var c = d.Pts[pi];
                        var p = d.Pts[pi + 1];
                        pi += 2;
                        float w = d.Verbs[v] == BdvEngine.CanvasRaster.Verb.Conic ? d.Weights[wi++] : 1;
                        var prev = cur;
                        for (int k = 1; k <= 48; k++)
                        {
                            float t = k / 48f, mt = 1 - t;
                            float a = mt * mt, b = 2 * mt * t * w, cc = t * t;
                            var q = (cur * a + c * b + p * cc) / (a + b + cc);
                            Seg(prev, q);
                            prev = q;
                        }
                        cur = p;
                        break;
                    }
                case BdvEngine.CanvasRaster.Verb.Cubic:
                    {
                        var c1 = d.Pts[pi];
                        var c2 = d.Pts[pi + 1];
                        var p = d.Pts[pi + 2];
                        pi += 3;
                        var prev = cur;
                        for (int k = 1; k <= 64; k++)
                        {
                            float t = k / 64f, mt = 1 - t;
                            var q = cur * (mt * mt * mt) + c1 * (3 * mt * mt * t) + c2 * (3 * mt * t * t) + p * (t * t * t);
                            Seg(prev, q);
                            prev = q;
                        }
                        cur = p;
                        break;
                    }
                case BdvEngine.CanvasRaster.Verb.Close:
                    Seg(cur, start);
                    cur = start;
                    break;
            }
        }
        Length = acc;
    }

    public bool IsEmpty => _segs.Count == 0;

    /// <summary>The point at <paramref name="dist"/> along the path (clamped) and the tangent direction (radians).</summary>
    public bool At(double dist, out Vector2 p, out double angle)
    {
        p = default;
        angle = 0;
        if (_segs.Count == 0)
            return false;
        dist = Math.Clamp(dist, 0, Length);
        int lo = 0, hi = _segs.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (_segs[mid].start <= dist)
                lo = mid;
            else
                hi = mid - 1;
        }
        var s = _segs[lo];
        float t = (float)Math.Clamp((dist - s.start) / s.len, 0, 1);
        p = s.a + (s.b - s.a) * t;
        angle = Math.Atan2(s.b.Y - s.a.Y, s.b.X - s.a.X);
        return true;
    }
}

using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;
using BdvEngine.Dom.Typography;

namespace BdvEngine.Dom.Paint;

/// <summary>Painting of form-control content (Chrome light-theme look): text fields (value / placeholder / caret /
/// selection), checkboxes, radios, range sliders (native or <c>::-webkit-slider-thumb</c> styled), selects and textareas.
/// The box itself (background, border) is painted like any element.</summary>
internal static class Controls
{
    private static readonly CColor Accent = new(0x00, 0x75, 0xff, 1);
    private static readonly CColor Gray = new(0x76, 0x76, 0x76, 1);
    private static readonly CColor Selection = new(0xac, 0xce, 0xf7, 1);
    /// <summary>[dom-text] A field's selection background: its ::selection background when it sets one (input::selection,
    /// textarea::selection), else the default.</summary>
    private static CColor FieldSelection(Element e) =>
        e._st?.Pseudo is { } ps && ps.TryGetValue("selection", out var s) && !s.BackgroundColor.IsTransparent ? s.BackgroundColor : Selection;

    private static float Dpr => Painter.Dpr;

    private static (float cx, float cy, float cw, float ch) ContentLocal(LayoutBox b) => (b.BorderL + b.PadL, b.BorderT + b.PadT, b.ContentW, b.ContentH);

    private static bool Focused(Element e) => ReferenceEquals(e.OwnerDocOrSelf()._active, e);

    /// <summary>[dom-fixes] A text field's line (Chrome's inner editor): centred in the content box at LayoutUnit precision,
    /// the half-leading floored on the ascent side, the baseline then on the nearest pixel (Chrome snaps text to it) — a
    /// 30 px field with a 15 px line puts it 6.5 px down, so the text sits a pixel lower than flooring did.</summary>
    private static float FieldBaseline(LayoutBox b, FontInfo f, float cy, float ch)
    {
        float lh = b.Style.LineHeightPx >= 0 ? b.Style.LineHeightPx : f.NormalLineHeight;
        if (DOM.newerBrowserRules && b.Element is HTMLInputElement)
            lh = LayoutEngine.FieldLineHeight(b.Style, f);
        float top = cy + LayoutEngine.LUFloor((ch - lh) / 2);
        return MathF.Round(top + MathF.Floor((lh - (f.Ascent + f.Descent)) / 2) + f.Ascent, MidpointRounding.AwayFromZero);
    }

    /// <summary>[dom-fixes] text-align inside a text control: where a line of <paramref name="textW"/> px starts in a content box of
    /// <paramref name="cw"/> px (a line wider than the box starts at the start edge).</summary>
    internal static float AlignOffset(LayoutBox b, float textW, float cw)
    {
        float free = cw - textW;
        if (free <= 0)
            return 0;
        return b.Style.TextAlign switch
        {
            Css.TextAlign.Center => LayoutEngine.LUFloor(free / 2),
            Css.TextAlign.Right or Css.TextAlign.End => free,
            Css.TextAlign.Start when b.Style.Rtl => free,
            _ => 0,
        };
    }

    private static float Baseline(LayoutBox b, FontInfo f, float cy, float ch)
    {
        float lh = b.Style.LineHeightPx >= 0 && !(b.Element is HTMLSelectElement && b.Style.Appearance != Appearance.None) ? b.Style.LineHeightPx : f.NormalLineHeight;
        float top = cy + MathF.Floor((ch - lh) / 2);
        return top + MathF.Floor((lh - (f.Ascent + f.Descent)) / 2) + f.Ascent;
    }

    public static void PaintInput(LayoutBox b, HTMLInputElement input, (float x, float y, float w, float h) content)
    {
        var cs = b.Style;
        switch (input.type)
        {
            case "checkbox":
                Check(b, input, content, radio: false);
                return;
            case "radio":
                Check(b, input, content, radio: true);
                return;
            case "range":
                Range(b, input);
                return;
            case "hidden":
            case "file":
            case "image":
            case "color":
                return;
            case "button":
            case "submit":
            case "reset":
                {
                    var label = input.value.Length > 0 ? input.value : input.type == "submit" ? "Submit" : input.type == "reset" ? "Reset" : "";
                    var f = LayoutEngine.FontFor(cs);
                    var (cx, cy, cw, ch) = ContentLocal(b);
                    var st = TextShaper.Shape(label, f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone);
                    float x = cx + MathF.Max(0, (cw - st.Width) / 2);
                    Painter.TextRun(b, label, f, cs, x, Baseline(b, f, cy, ch), cs.Color, content.x, content.y, content.x + content.w, content.y + content.h);
                    return;
                }
        }
        TextField(b, input, input.value, input.placeholder, input._selStart, input._selEnd, input._textScroll, input.type == "password", content);
    }

    private static void TextField(LayoutBox b, Element e, string value, string placeholder, int selStart, int selEnd, float scroll, bool password,
                                  (float x, float y, float w, float h) content)
    {
        var cs = b.Style;
        var f = LayoutEngine.FontFor(cs);
        var (cx, cy, cw, ch) = ContentLocal(b);
        float baseline = FieldBaseline(b, f, cy, ch);
        bool focused = Focused(e);
        string shown = password ? new string('•', value.Length) : value;
        var shaped = shown.Length > 0 ? TextShaper.Shape(shown, f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone) : null;
        scroll = Math.Clamp(scroll, 0, MathF.Max(0, (shaped?.Width ?? 0) - cw + 1));   // (a value that got shorter: Chrome clamps scrollLeft)
        float x0 = cx - scroll + AlignOffset(b, shaped?.Width ?? 0, cw);   // [dom-fixes] text-align
        if (shown.Length == 0)
        {
            if (placeholder.Length > 0)
            {
                var ps = e._st?.Pseudo != null && e._st.Pseudo.TryGetValue("placeholder", out var p) ? p : null;
                var pc = ps?.Color ?? new CColor(0x75, 0x75, 0x75, 1);
                var pf = ps != null ? LayoutEngine.FontFor(ps) : f;
                var pcs = ps ?? cs;
                float px = cx + AlignOffset(b, TextShaper.Shape(placeholder, pf, pcs.LetterSpacing, pcs.WordSpacing, !pcs.KerningNone).Width, cw);
                Painter.TextRun(b, placeholder, pf, pcs, px, baseline, pc, content.x, content.y, content.x + content.w, content.y + content.h);
            }
        }
        else
        {
            var st = shaped!;
            int s0 = Math.Clamp(Math.Min(selStart, selEnd), 0, shown.Length), s1 = Math.Clamp(Math.Max(selStart, selEnd), 0, shown.Length);
            if (focused && s1 > s0)
            {
                var r = Painter.SnapRect(b, x0 + st.X[s0], baseline - f.Ascent, st.X[s1] - st.X[s0], f.Ascent + f.Descent);
                Painter.FillRect(b, MathF.Max(r.x, content.x), r.y, MathF.Min(r.x + r.w, content.x + content.w) - MathF.Max(r.x, content.x), r.h, FieldSelection(e));
            }
            Painter.TextRun(b, shown, f, cs, x0, baseline, cs.Color, content.x, content.y, content.x + content.w, content.y + content.h);
        }
        if (focused && selStart == selEnd && ((int)(DOM.Now / 500) & 1) == 0)
        {
            float caretX = x0;
            if (shaped != null)
                caretX += shaped.X[Math.Clamp(selStart, 0, shown.Length)];
            var cc = cs.CaretColor ?? cs.Color;
            var r = Painter.SnapRect(b, caretX, baseline - f.Ascent, 1, f.Ascent + f.Descent);
            Painter.FillRect(b, r.x, r.y, MathF.Max(1, MathF.Round(Dpr)), r.h, cc);
        }
    }

    public static void PaintTextArea(LayoutBox b, HTMLTextAreaElement ta, (float x, float y, float w, float h) content)
    {
        var cs = b.Style;
        var f = LayoutEngine.FontFor(cs);
        var (cx, cy, cw, ch) = ContentLocal(b);
        float lh = cs.LineHeightPx >= 0 ? cs.LineHeightPx : f.NormalLineHeight;
        string v = ta.value;
        if (v.Length == 0 && ta.placeholder.Length > 0)
        {
            var ps = ta._st?.Pseudo != null && ta._st.Pseudo.TryGetValue("placeholder", out var p) ? p : null;
            var pcs = ps ?? cs;
            float pa = AlignOffset(b, TextShaper.Shape(ta.placeholder, f, pcs.LetterSpacing, pcs.WordSpacing, !pcs.KerningNone).Width, cw);   // [dom-fixes]
            Painter.TextRun(b, ta.placeholder, f, cs, cx + pa, cy + MathF.Floor((lh - (f.Ascent + f.Descent)) / 2) + f.Ascent, ps?.Color ?? new CColor(0x75, 0x75, 0x75, 1),
                content.x, content.y, content.x + content.w, content.y + content.h);
            return;
        }
        // [dom-text] soft-wrapped lines (white-space: pre-wrap; overflow-wrap: break-word, like Chrome), the selection and caret
        var lines = TextAreaLines(ta, b, f);
        bool focused = Focused(ta);
        int s0 = Math.Clamp(Math.Min(ta._selStart, ta._selEnd), 0, v.Length), s1 = Math.Clamp(Math.Max(ta._selStart, ta._selEnd), 0, v.Length);
        float y = cy - ta._scrollY;
        float half = MathF.Floor((lh - (f.Ascent + f.Descent)) / 2);   // [dom-fixes] Blink floors the half-leading on the ascent side
        float cx0 = cx;
        for (int li = 0; li < lines.Count; li++)
        {
            var (a, e) = lines[li];
            string line = v[a..e];
            float baseline = y + half + f.Ascent;
            cx = cx0 + AlignOffset(b, LineInk(b, v, f, a, e), cw);   // [dom-fixes] text-align
            if (y + lh >= cy - lh && y <= cy + ch + lh)
            {
                if (focused && s1 > s0 && s1 >= a && s0 <= e && !(s0 == e && li + 1 < lines.Count && lines[li + 1].start == e))
                {
                    var st = TextShaper.Shape(line, f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone);
                    float x0 = st.X[Math.Clamp(s0 - a, 0, line.Length)], x1 = st.X[Math.Clamp(s1 - a, 0, line.Length)];
                    bool hardEnd = e < v.Length && v[e] == '\n';
                    if (s1 > e && hardEnd)
                        x1 += MathF.Max(2, f.Size / 4);   // a selected line break shows as a sliver
                    var r = Painter.SnapRect(b, cx + x0, y, x1 - x0, lh);
                    if (r.w > 0)
                        Painter.FillRect(b, r.x, MathF.Max(r.y, content.y), r.w, MathF.Min(r.y + r.h, content.y + content.h) - MathF.Max(r.y, content.y), FieldSelection(ta));
                }
                Painter.TextRun(b, line, f, cs, cx, baseline, cs.Color, content.x, content.y, content.x + content.w, content.y + content.h);
                if (focused && s0 == s1 && s0 >= a && s0 <= e && (s0 < e || li + 1 >= lines.Count || lines[li + 1].start != e) && ((int)(DOM.Now / 500) & 1) == 0)
                {
                    float caretX = cx + (line.Length > 0 ? TextShaper.Shape(line, f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone).X[s0 - a] : 0);
                    var r = Painter.SnapRect(b, caretX, baseline - f.Ascent, 1, f.Ascent + f.Descent);
                    if (r.y >= content.y - 1 && r.y + r.h <= content.y + content.h + 1)
                        Painter.FillRect(b, r.x, r.y, MathF.Max(1, MathF.Round(Dpr)), r.h, cs.CaretColor ?? cs.Color);
                }
            }
            y += lh;
        }
    }

    /// <summary>[dom-fixes] The width of a textarea line without its hanging trailing spaces (what text-align aligns).</summary>
    private static float LineInk(LayoutBox b, string v, FontInfo f, int a, int e)
    {
        while (e > a && v[e - 1] == ' ')
            e--;
        if (e <= a)
            return 0;
        var cs = b.Style;
        return TextShaper.Shape(v[a..e], f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone).Width;
    }

    /// <summary>[dom-fixes] Up / Down in a textarea: the index on the visual line above / below nearest the caret's x.</summary>
    internal static int TextAreaVertical(LayoutBox b, HTMLTextAreaElement ta, int idx, int dir)
    {
        var cs = b.Style;
        var f = LayoutEngine.FontFor(cs);
        string v = ta.value;
        var lines = TextAreaLines(ta, b, f);
        if (lines.Count == 0)
            return idx;
        int li = 0;
        for (int i = 0; i < lines.Count; i++)
            if (idx >= lines[i].start && (idx < lines[i].end || idx == lines[i].end && (i + 1 == lines.Count || lines[i + 1].start != idx)))
            {
                li = i;
                break;
            }
        int to = li + dir;
        if (to < 0)
            return 0;
        if (to >= lines.Count)
            return v.Length;
        float lh = cs.LineHeightPx >= 0 ? cs.LineHeightPx : f.NormalLineHeight;
        var (a, e) = lines[li];
        float x = (idx > a && e > a ? TextShaper.Shape(v[a..e], f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone).X[Math.Min(idx, e) - a] : 0) + AlignOffset(b, LineInk(b, v, f, a, e), b.ContentW);
        return TextAreaIndexAt(ta, b, x, to * lh - ta._scrollY + lh / 2);
    }

    /// <summary>[dom-fixes] The scrollable height of a textarea's text (its lines plus the vertical padding), for its scroll extent.</summary>
    internal static float TextAreaContentHeight(LayoutBox b, HTMLTextAreaElement ta)
    {
        var f = LayoutEngine.FontFor(b.Style);
        return TextAreaLines(ta, b, f).Count * (b.Style.LineHeightPx >= 0 ? b.Style.LineHeightPx : f.NormalLineHeight) + b.PadT + b.PadB;
    }

    /// <summary>[dom-text] The visual lines of a textarea: its value split at line breaks and, unless <c>white-space</c> keeps
    /// lines whole (<c>wrap="off"</c> → pre / nowrap), soft-wrapped to the content width — at spaces (trailing spaces hang),
    /// hyphens between letters and CJK characters, a word wider than the line broken between characters
    /// (<c>overflow-wrap: break-word</c>). Ranges into the value, end exclusive (a hard break's \n is not in a line).</summary>
    internal static List<(int start, int end)> TextAreaLines(HTMLTextAreaElement ta, LayoutBox b, FontInfo f)
    {
        var cs = b.Style;
        string v = ta.value;
        var lines = new List<(int, int)>();
        float width = b.ContentW;
        bool wrap = cs.WhiteSpace is WhiteSpace.PreWrap or WhiteSpace.Normal or WhiteSpace.PreLine or WhiteSpace.BreakSpaces && width > 0;
        int p0 = 0;
        while (true)
        {
            int nl = v.IndexOf('\n', p0);
            int p1 = nl < 0 ? v.Length : nl;
            if (!wrap || p1 == p0)
                lines.Add((p0, p1));
            else
            {
                string par = v[p0..p1];
                var st = TextShaper.Shape(par, f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone);
                int start = 0;
                while (start < par.Length)
                {
                    int lastFit = -1, i = start;
                    int end = par.Length;
                    for (; i < par.Length; i++)
                    {
                        // a break after i: the line [start, i] ends there (its trailing spaces hang)
                        char c = par[i], n = i + 1 < par.Length ? par[i + 1] : '\0';
                        bool opp = i + 1 == par.Length || (c == ' ' && n != ' ') || (c == '-' && i > start && char.IsLetter(par[i - 1]) && char.IsLetter(n))
                            || ((IsIdeo(c) || IsIdeo(n)) && n != ' ' && c != ' ');
                        int vis = i + 1;
                        while (vis > start && par[vis - 1] == ' ')
                            vis--;
                        bool fits = st.X[vis] - st.X[start] <= width + 0.01f;
                        if (!fits)
                            break;
                        if (opp)
                            lastFit = i + 1;
                    }
                    if (i >= par.Length)
                        end = par.Length;
                    else if (lastFit > start)
                        end = lastFit;
                    else
                    {
                        // nothing fits up to a break: break the word between characters (at least one per line)
                        int k = start + 1;
                        while (k < par.Length && st.X[k + 1] - st.X[start] <= width + 0.01f)
                            k++;
                        if (char.IsLowSurrogate(par[Math.Min(k, par.Length - 1)]) && k < par.Length)
                            k++;
                        end = k;
                    }
                    lines.Add((p0 + start, p0 + end));
                    start = end;
                }
            }
            if (nl < 0)
                break;
            p0 = nl + 1;
        }
        return lines;
    }

    private static bool IsIdeo(char c) => (c >= 0x3040 && c <= 0x30FF) || (c >= 0x3400 && c <= 0x9FFF) || (c >= 0xAC00 && c <= 0xD7AF) || (c >= 0xF900 && c <= 0xFAFF);

    /// <summary>[dom-text] The value index under a point in a textarea's content box (local px, scroll applied).</summary>
    internal static int TextAreaIndexAt(HTMLTextAreaElement ta, LayoutBox b, float x, float y)
    {
        var cs = b.Style;
        var f = LayoutEngine.FontFor(cs);
        float lh = cs.LineHeightPx >= 0 ? cs.LineHeightPx : f.NormalLineHeight;
        var lines = TextAreaLines(ta, b, f);
        if (lines.Count == 0)
            return 0;
        int li = Math.Clamp((int)MathF.Floor((y + ta._scrollY) / MathF.Max(1, lh)), 0, lines.Count - 1);
        var (a, e) = lines[li];
        string v = ta.value;
        if (e == a)
            return a;
        x -= AlignOffset(b, LineInk(b, v, f, a, e), b.ContentW);   // [dom-fixes] text-align
        var st = TextShaper.Shape(v[a..e], f, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone);
        for (int k = 0; k < e - a; k++)
        if (x < (st.X[k] + st.X[k + 1]) / 2)
            return a + k;
        // past the end of a soft-wrapped line: before its hanging spaces' end (the caret stays on this line)
        return li + 1 < lines.Count && lines[li + 1].start == e && e > a ? e - 1 : e;
    }

    public static void PaintSelect(LayoutBox b, HTMLSelectElement sel, (float x, float y, float w, float h) content)
    {
        var cs = b.Style;
        var f = LayoutEngine.FontFor(cs);
        var (cx, cy, cw, ch) = ContentLocal(b);
        var opt = sel.selectedIndex >= 0 ? sel.options[sel.selectedIndex] : null;
        string text = opt?.text ?? "";
        bool themed = cs.Appearance != Appearance.None;
        float padS = themed ? 4 : 0, padE = themed ? 12 : 0;
        Painter.TextRun(b, text, f, cs, cx + padS, Baseline(b, f, cy, ch), cs.Color, content.x, content.y, content.x + MathF.Max(0, content.w - padE * Dpr), content.y + content.h);
        if (!themed)
            return;
        // the drop-down arrow (Chrome's menulist-button chevron), in the text colour
        // 10×6.5 px ending 2 px from the border box's right edge, centred vertically (Blink's theme painter: not
        // padding-relative)
        var arrow = Icon("chevron", cs.Color, 10, 6.5f);
        float ax = b.W - 12, ay = MathF.Round(b.H / 2 - 3);
        Blit(b, arrow, ax, ay, 10, 6.5f);
    }

    private static void Check(LayoutBox b, HTMLInputElement input, (float x, float y, float w, float h) content, bool radio)
    {
        var cs = b.Style;
        bool on = input.@checked;
        if (cs.Appearance == Appearance.None)
            return;
        // [dom-fixes] a checkbox / radio stretched by grid / flex draws a square of its smaller side, centred (Chrome's theme)
        float side = MathF.Min(content.w, content.h);
        content = (content.x + (content.w - side) / 2, content.y + (content.h - side) / 2, side, side);
        float r = radio ? content.w / 2 : 2 * Dpr;
        var accent = cs.AccentColor ?? Accent;
        var mark = CColor.White;
        if (input.disabled)
        {
            accent = new CColor(209, 209, 209, 1);
            mark = new CColor(237, 237, 237, 1);
        }   // [dom-text] Chrome's disabled greys (measured)
        if (on)
        {
            if (radio)
            {
                Painter.FillRect(b, content.x, content.y, content.w, content.h, accent, r);
                float inner = MathF.Round(content.w * 0.3f);
                Painter.FillRect(b, content.x + (content.w - inner * 2) / 2, content.y + (content.h - inner * 2) / 2, inner * 2, inner * 2, mark, inner);
            }
            else
            {
                Painter.FillRect(b, content.x, content.y, content.w, content.h, accent, r);
                var (cx, cy, cw, ch) = ContentLocal(b);
                float sl = MathF.Min(cw, ch);
                Blit(b, Icon("check", mark, 13, 13), cx + (cw - sl) / 2, cy + (ch - sl) / 2, sl, sl);
            }
        }
        else
        {
            Painter.FillRect(b, content.x, content.y, content.w, content.h, input.disabled ? new CColor(248, 248, 248, 1) : CColor.White, r);
            Painter.StrokeRect(b, content.x, content.y, content.w, content.h, MathF.Max(1, MathF.Round(Dpr)), input.disabled ? new CColor(209, 209, 209, 1) : Gray, r);
        }
    }

    private static void Range(LayoutBox b, HTMLInputElement input)
    {
        var cs = b.Style;
        var (cx, cy, cw, ch) = ContentLocal(b);
        double min = input.MinValue, max = input.MaxValue, v = input.valueAsNumber;
        float frac = max > min && double.IsFinite(v) ? (float)Math.Clamp((v - min) / (max - min), 0, 1) : 0.5f;
        var thumb = input._st?.Pseudo != null && input._st.Pseudo.TryGetValue("-webkit-slider-thumb", out var tp) ? tp : null;
        if (DOM.newerBrowserRules && cs.Appearance == Appearance.None && thumb != null && thumb.Appearance == Appearance.None)
        {
            var parts = SliderParts.Of(b, input, thumb);
            Painter.PaintPart(b, parts.TrackStyle, parts.TrackX, parts.TrackY, parts.TrackW, parts.TrackH);
            float room = parts.RoomW - parts.ThumbW;
            Painter.PaintPart(b, thumb, parts.RoomX + frac * room, parts.ThumbY, parts.ThumbW, parts.ThumbH);
            return;
        }
        if (cs.Appearance == Appearance.None && thumb != null && thumb.Appearance == Appearance.None)
        {
            // styled: the track is the element's own box; the thumb is the pseudo-element's box, centred on the content box
            float tw = thumb.Width.IsAuto ? 0 : thumb.Width.Resolve(cw), th = thumb.Height.IsAuto ? 0 : thumb.Height.Resolve(ch);
            if (tw <= 0 || th <= 0)
                return;
            float tx = cx + frac * (cw - tw), ty = cy + (ch - th) / 2;
            var r = Painter.SnapRect(b, tx, ty, tw, th);
            var bg = thumb.BackgroundColor.Current ? thumb.Color : thumb.BackgroundColor;
            float rad = thumb.RadiusTLx.Resolve(tw) * Dpr;
            Painter.FillRect(b, r.x, r.y, r.w, r.h, bg, rad);
            float bw = thumb.BorderTopWidth * Dpr;
            if (bw > 0 && thumb.BorderTopStyle != BorderStyle.None)
                Painter.StrokeRect(b, r.x, r.y, r.w, r.h, bw, thumb.BorderTopColor.Current ? thumb.Color : thumb.BorderTopColor, rad);
            return;
        }
        if (cs.Appearance == Appearance.None)
            return;
        // native (Chrome refresh, light): 4px rounded track, accent-filled up to the thumb; 16px accent thumb
        var accent = cs.AccentColor ?? Accent;
        if (input.disabled)
            accent = new CColor(203, 203, 203, 1);   // [dom-text] Chrome's disabled slider (measured)
        float trackH = 4, thumbD = 16;
        float trackY = cy + (ch - trackH) / 2;
        float thumbX = cx + frac * (cw - thumbD);
        var tr = Painter.SnapRect(b, cx, trackY, cw, trackH);
        Painter.FillRect(b, tr.x, tr.y, tr.w, tr.h, new CColor(0xef, 0xef, 0xef, 1), 2 * Dpr);
        Painter.StrokeRect(b, tr.x, tr.y, tr.w, tr.h, Dpr, new CColor(0xb2, 0xb2, 0xb2, 1), 2 * Dpr);
        var fill = Painter.SnapRect(b, cx, trackY, thumbX - cx + thumbD / 2, trackH);
        Painter.FillRect(b, fill.x, fill.y, fill.w, fill.h, accent, 2 * Dpr);
        var t = Painter.SnapRect(b, thumbX, cy + (ch - thumbD) / 2, thumbD, thumbD);
        Painter.FillRect(b, t.x, t.y, t.w, t.h, accent, t.w / 2);
    }

    // ── tiny vector icons (rasterised once per colour / size) ────────────────────

    private static readonly Dictionary<(string, CColor, int, int), Canvas2D> _icons = new();

    private static Canvas2D Icon(string name, CColor color, float w, float h)
    {
        int pw = Math.Max(1, (int)MathF.Ceiling(w * Dpr)), ph = Math.Max(1, (int)MathF.Ceiling(h * Dpr));
        var key = (name, color, pw, ph);
        if (_icons.TryGetValue(key, out var c))
            return c;
        string col = color.ToString();
        string svg = name switch
        {
            "check" => $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 13 13'><path d='M3 6.8 L5.6 9.3 L10.2 3.9' fill='none' stroke='{col}' stroke-width='1.8' stroke-linecap='round' stroke-linejoin='round'/></svg>",
            _ => $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 10 6.5'><path d='M1 1 L5 5 L9 1' fill='none' stroke='{col}' stroke-width='2.1' stroke-linejoin='miter'/></svg>",
        };
        c = new Canvas2D(pw, ph);
        var doc = SvgDoc.Parse(svg);
        SvgSmil.Time = 0;
        if (doc != null)
            SvgRaster.Render(doc, c, pw, ph, col);
        if (_icons.Count > 64)
            _icons.Clear();
        _icons[key] = c;
        return c;
    }

    private static void Blit(LayoutBox b, Canvas2D c, float x, float y, float w, float h)
    {
        var r = Painter.SnapRect(b, x, y, w, h);
        var tex = TextureCache.For(c, mips: Painter.Minified(b.PL, r.w, r.h, c.Width, c.Height));   // [perf-dom] (perf-mem) no eager mip chain
        if (tex == null)
            return;
        Painter.ImageRect(b, tex, r.x, r.y, r.w, r.h);
    }
}

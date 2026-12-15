using BdvEngine.Gui;

namespace BdvEngine;

public enum TextTransform : byte
{
    None, Uppercase, Lowercase, Capitalize
}
public enum TextVAlign : byte
{
    Top, Middle, Bottom
}

/// <summary>
/// Everything that decides how a run of UI text looks. Layout-relevant fields (font, size,
/// spacing, wrapping...) are separate from paint-only ones (colour, outline, shadow), so a hover
/// colour change never re-lays text out.
/// </summary>
public struct TextStyle
{
    public FontFace? Font;
    /// <summary>Font size in logical px (CSS <c>font-size</c>, i.e. the em size).</summary>
    public float Size;
    /// <summary>Requested CSS weight. If the face is lighter, glyphs are thickened (synthetic bold).</summary>
    public int Weight;
    public Color Color;
    /// <summary>Extra px after each character (CSS <c>letter-spacing</c>; not added after the last).</summary>
    public float LetterSpacing;
    /// <summary>Line height as a multiple of <see cref="Size"/>; 0 = the font's natural height.</summary>
    public float LineHeight;
    public TextTransform Transform;
    public TextAlign Align;
    public TextVAlign VAlign;
    /// <summary>Wrap at word boundaries to the available width.</summary>
    public bool Wrap;
    /// <summary>Maximum lines (0 = unlimited). Extra text is cut; with <see cref="Ellipsis"/> the
    /// last line ends in "…".</summary>
    public int MaxLines;
    /// <summary>Cut overflowing text with "…" (CSS <c>text-overflow: ellipsis</c>).</summary>
    public bool Ellipsis;
    /// <summary>Parse inline tags: <c>&lt;color=#hex&gt;…&lt;/color&gt;</c> (or <c>&lt;c=#hex&gt;</c>),
    /// <c>&lt;b&gt;…&lt;/b&gt;</c>, <c>&lt;i&gt;…&lt;/i&gt;</c> (the family's italic cut when it has one), <c>&lt;font=name&gt;…&lt;/font&gt;</c>.</summary>
    public bool Rich;
    // paint-only
    public float OutlineWidth;
    public Color OutlineColor;
    public Shadow Shadow;
    public Shadow Glow;
    /// <summary>[malleus-hud] CSS <c>::first-letter</c>: the first letter (with any punctuation before it) in another face,
    /// size and colour; a larger letter deepens the first line as an inline box would.</summary>
    public FirstLetterStyle? FirstLetter;

    public static TextStyle Default(float size = 16) => new()
    {
        Font = null,
        Size = size,
        Weight = 400,
        Color = Color.White,
        Align = TextAlign.Left,
    };

    internal readonly bool SameLayout(in TextStyle o)
        => Font == o.Font && Size == o.Size && Weight == o.Weight && LetterSpacing == o.LetterSpacing
           && LineHeight == o.LineHeight && Transform == o.Transform && Wrap == o.Wrap && MaxLines == o.MaxLines
           && Ellipsis == o.Ellipsis && Rich == o.Rich && ReferenceEquals(FirstLetter, o.FirstLetter);
}

/// <summary>[malleus-hud] The resolved <c>::first-letter</c> style a <see cref="TextStyle"/> carries.</summary>
public sealed class FirstLetterStyle
{
    public FontFace? Face;
    public float Size;
    public Color? Color;
    /// <summary>Line-height multiple of the letter's own size (0 = the face's natural height).</summary>
    public float LineHeight;
}

/// <summary>
/// Positions glyphs for a string: kerning, letter spacing, word wrap, hard breaks, max lines,
/// ellipsis, case transforms and rich-text colour/bold/font runs. A layout is cached — calling
/// <see cref="Set"/> again with the same text/style/width costs a few comparisons — and drawing a
/// cached layout allocates nothing.
/// <code>
/// var (w, h) = TextLayout.Measure("Gold Coin", style);           // size only
/// layout.Set(text, style, maxWidth: 280);                          // lay out (cached)
/// layout.Draw(x, y, boxW, boxH, style);                            // emit SDF glyphs
/// UiText.Draw("12", x, y, style);                                  // one-off, uncached
/// </code>
/// </summary>
public sealed class TextLayout
{
    internal struct PlacedGlyph
    {
        public GlyphInfo? G;
        public float X;          // pen x, line-relative, display px
        public float K;          // display px per base px for this glyph
        public uint Color;
        public bool HasColor;
        public bool Bold;
        public int Cp;
        /// <summary>[malleus-fonts] Advance in display px (shaped: kerning included; 0 for a ligature's extra characters).</summary>
        public float Adv;
        /// <summary>[malleus-fonts] Drawing offset from the pen (GPOS x placement), display px.</summary>
        public float Dx;
        /// <summary>[malleus-fonts] Synthetic oblique (italic asked of a face without an italic cut; outline faces).</summary>
        public bool Italic;
    }

    internal struct Line
    {
        public int Start, Count;
        public float Width;
        /// <summary>[malleus-hud] The width with its trailing spaces (they count between inline runs of one line).</summary>
        public float FullWidth;
        public float Baseline;   // from layout top
    }
    /// <summary>[malleus-hud] Line <paramref name="i"/>'s width including its trailing spaces (a run that ends in a space, or is only a
    /// space, between two inline boxes: "Father. " + "&lt;i&gt;she glances&lt;/i&gt;").</summary>
    public float LineFullWidth(int i) => i >= 0 && i < LineCount ? Lines[i].FullWidth : 0;

    internal PlacedGlyph[] Glyphs = new PlacedGlyph[64];
    internal int GlyphCount;
    internal Line[] Lines = new Line[4];
    internal int LineCount;

    /// <summary>Width of the widest line (display px).</summary>
    public float Width
    {
        get; private set;
    }
    /// <summary>Total height: lines × line height.</summary>
    public float Height
    {
        get; private set;
    }
    public int LineCountPublic => LineCount;
    /// <summary>True when MaxLines / ellipsis cut the text.</summary>
    public bool Truncated
    {
        get; private set;
    }
    /// <summary>Line height in px for the last layout.</summary>
    public float LineHeightPx
    {
        get; private set;
    }

    /// <summary>Per-line vertical offsets added at draw time (inline formatting: a line box taller than
    /// the text's own line height). Null = none.</summary>
    internal float[]? LineShift;

    /// <summary>Per-line horizontal offsets added at draw time (inline runs that start mid-line).</summary>
    internal float[]? LineShiftX;

    private string? _cacheText;
    private TextStyle _cacheStyle;
    private float _cacheMaxW = float.NaN;
    private float _cacheFirstW = float.NaN;

    /// <summary>Lay out <paramref name="text"/> (cached: same string, layout style and width is a no-op).</summary>
    public void Set(string? text, in TextStyle style, float maxWidth = float.PositiveInfinity)
        => Set(text, style, maxWidth, maxWidth);

    /// <summary>Lay out with a different width for the FIRST line (an inline run that starts part-way
    /// along a line): line 0 wraps at <paramref name="firstLineWidth"/> — and may stay empty when not even
    /// the first word fits — later lines at <paramref name="maxWidth"/>.</summary>
    public void Set(string? text, in TextStyle style, float maxWidth, float firstLineWidth)
    {
        text ??= "";
        if (ReferenceEquals(text, _cacheText) || text == _cacheText)
            if (style.SameLayout(_cacheStyle) && SameW(maxWidth, _cacheMaxW) && SameW(firstLineWidth, _cacheFirstW))
                return;
        _cacheText = text;
        _cacheStyle = style;
        _cacheMaxW = maxWidth;
        _cacheFirstW = firstLineWidth;
        Build(text.AsSpan(), style, maxWidth, firstLineWidth);
    }

    private static bool SameW(float a, float b) => a == b || (float.IsPositiveInfinity(a) && float.IsPositiveInfinity(b));

    /// <summary>Width of line <paramref name="i"/> (display px).</summary>
    public float LineWidth(int i) => i >= 0 && i < LineCount ? Lines[i].Width : 0;
    /// <summary>Baseline of line <paramref name="i"/> from the layout top (display px).</summary>
    public float LineBaseline(int i) => i >= 0 && i < LineCount ? Lines[i].Baseline : 0;

    /// <summary>Lay out a span (never cached — for per-frame numbers built in a stack buffer).</summary>
    public void SetSpan(ReadOnlySpan<char> text, in TextStyle style, float maxWidth = float.PositiveInfinity)
    {
        _cacheText = null;
        Build(text, style, maxWidth, maxWidth);
    }

    /// <summary>Force the next <see cref="Set"/> to re-lay out.</summary>
    public void Invalidate()
    {
        _cacheText = null;
    }

    private static readonly TextLayout _scratch = new();

    /// <summary>Size of a string without keeping a layout around.</summary>
    public static (float W, float H) Measure(ReadOnlySpan<char> text, in TextStyle style, float maxWidth = float.PositiveInfinity)
    {
        _scratch.SetSpan(text, style, maxWidth);
        return (_scratch.Width, _scratch.Height);
    }

    public static (float W, float H) Measure(string text, in TextStyle style, float maxWidth = float.PositiveInfinity)
        => Measure(text.AsSpan(), style, maxWidth);

    // ── layout ───────────────────────────────────────────────────────────────

    // ── build state (fields: one Build at a time per layout) ── [malleus-fonts] shared by the per-character and shaped paths
    private bool _bWrap, _bIndented;
    private float _bMaxW, _bFirstW, _bLs, _bPen, _bLineH, _bSize;
    private int _bLineStart, _bLastSpace;
    private FontFace _bBaseFace = null!;
    [ThreadStatic] private static ShapeBuffer? _shapeBuf;

    private void Build(ReadOnlySpan<char> text, in TextStyle st, float maxW, float firstW)
    {
        if (float.IsNaN(firstW))
            firstW = maxW;
        bool indented = firstW < maxW;
        GlyphCount = 0;
        LineCount = 0;
        Width = 0;
        Height = 0;
        Truncated = false;
        var baseFace = st.Font ?? Fonts.Default;
        float size = st.Size > 0 ? st.Size : 16f;
        float ls = st.LetterSpacing;
        float lineH = st.LineHeight > 0 ? size * st.LineHeight : NormalLineHeightPx(baseFace, size);
        LineHeightPx = lineH;
        bool wrap = st.Wrap && !float.IsPositiveInfinity(maxW) && maxW > 0;
        _bWrap = wrap;
        _bIndented = indented;
        _bMaxW = maxW;
        _bFirstW = firstW;
        _bLs = ls;
        _bPen = 0;
        _bLineH = lineH;
        _bSize = size;
        _bLineStart = 0;
        _bLastSpace = -1;
        _bBaseFace = baseFace;

        var fl = st.FirstLetter;
        bool flDone = false;
        _flAbove = 0;
        _flBelow = 0;   // [malleus-hud]
        // rich-text state (fixed-depth stacks, no allocation)
        Span<uint> colorStack = stackalloc uint[8];
        int colorDepth = 0;
        Span<int> boldStack = stackalloc int[8];
        int boldDepth = 0;
        FontFace face = baseFace;
        FontFace? fontOverride = null;
        bool bold = st.Weight >= 600;
        int italic = 0;   // [malleus-settlements] <i> nesting depth
        bool newWord = true;

        GlyphInfo? prev = null;

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            int cp = ch;
            int start = i;
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(ch, text[i + 1]);
                i++;
            }

            if (st.Rich && ch == '<')
            {
                int end = text.Slice(i + 1).IndexOf('>');
                if (end > 0)
                {
                    var tag = text.Slice(i + 1, end);
                    if (TryTag(tag, colorStack, ref colorDepth, boldStack, ref boldDepth, ref bold, ref italic, ref fontOverride, st))
                    {
                        i += end + 1;
                        continue;
                    }
                }
            }

            if (ch == '\n')
            {
                EndLine(_bLineStart, GlyphCount, lineH, baseFace, size);
                _bLineStart = GlyphCount;
                _bLastSpace = -1;
                _bPen = 0;
                prev = null;
                newWord = true;
                continue;
            }
            if (ch == '\r')
                continue;
            if (ch == '\t')
                cp = ' ';

            face = fontOverride ?? baseFace;
            if (italic > 0 && !face.Italic)
                face = Fonts.VariantOf(face, face.Weight, true);   // [malleus-settlements] <i>
            if (bold && face.Weight < 600)
                face = Fonts.VariantOf(face, 700, face.Italic);
            if (face.RangeFaces != null)
                face = face.ForCodepoint(cp);   // [wyrdmark-ui] @font-face unicode-range
            float k = size / FontFace.BaseSize;
            bool synthItalic = italic > 0 && !face.Italic && face.DrawsMasks;   // [malleus-fonts] Chrome obliques a face with no italic cut
            bool hasColor = colorDepth > 0;
            uint color = colorDepth > 0 ? colorStack[colorDepth - 1] : 0;

            // [malleus-fonts] a face that shapes: the whole run up to the next tag / line break goes through its OpenType tables
            // (ligatures, contextual forms, kerning) — Chrome's HarfBuzz defaults. The ::first-letter stays a box of its own.
            if (face.Shaping && !(fl != null && !flDone && cp != ' ') && OpenTypeLayout.For(face) is { Active: true } ot)
            {
                int stop = ShapeRun(text, start, st, face, ot, k, ls, ref newWord, hasColor, color, bold, synthItalic);
                if (stop > start)
                {
                    i = stop - 1;
                    prev = null;
                    continue;
                }
            }

            // case transform
            if (st.Transform == TextTransform.Uppercase)
                cp = UpperCp(cp);
            else if (st.Transform == TextTransform.Lowercase)
                cp = LowerCp(cp);
            else if (st.Transform == TextTransform.Capitalize && newWord)
                cp = UpperCp(cp);
            newWord = cp == ' ';

            bool flGlyph = false;
            if (fl != null && !flDone && cp != ' ')
            {
                // [malleus-hud] ::first-letter: punctuation before the letter, then the letter itself
                flGlyph = true;
                face = fl.Face ?? face;
                k = (fl.Size > 0 ? fl.Size : size) / FontFace.BaseSize;
                if (cp < 0x10000 && char.IsLetterOrDigit((char)cp))
                    flDone = true;
                if (LineCount == 0)
                {
                    float fsz = fl.Size > 0 ? fl.Size : size;
                    float flh = fsz * (fl.LineHeight > 0 ? fl.LineHeight : (st.LineHeight > 0 ? st.LineHeight : face.NormalLineHeight));
                    float fk = fsz / FontFace.BaseSize, fcont = (face.Ascent - face.Descent) * fk;
                    float aboveF = face.Ascent * fk + (flh - fcont) * 0.5f, belowF = flh - aboveF;
                    float bk = size / FontFace.BaseSize, bcont = (baseFace.Ascent - baseFace.Descent) * bk;
                    float above0 = baseFace.Ascent * bk + (lineH - bcont) * 0.5f, below0 = lineH - above0;
                    _flAbove = MathF.Max(_flAbove, aboveF - above0);
                    _flBelow = MathF.Max(_flBelow, belowF - below0);
                }
            }
            var g = face.GetGlyph(cp) ?? face.GetGlyph('?');

            if (prev != null && g != null)
                _bPen += face.Kerning(prev, g) * k;

            if (flGlyph && fl!.Color is Color flc)
            {
                hasColor = true;
                color = UiColor.Pack(flc);
            }   // [malleus-hud]
            float adv = (g?.Advance ?? 0) * k;
            Place(g, cp, _bPen, k, adv, 0, hasColor, color, bold && (g == null || g.Face.Weight < 600), synthItalic);
            _bPen += adv + ls;
            prev = g;

            if (cp == ' ')
            {
                _bLastSpace = GlyphCount - 1;
                continue;
            }
            AfterGlyph(GlyphCount - 1);
        }
        EndLine(_bLineStart, GlyphCount, lineH, baseFace, size);

        // MaxLines / ellipsis
        if (st.MaxLines > 0 && LineCount > st.MaxLines)
        {
            LineCount = st.MaxLines;
            Truncated = true;
            if (st.Ellipsis)
                AddEllipsis(LineCount - 1, maxW, baseFace, size, ls);
        }
        else if (st.Ellipsis && !float.IsPositiveInfinity(maxW))
        {
            for (int l = 0; l < LineCount; l++)
                if (Lines[l].Width > maxW + 0.5f)
                {
                    Truncated = true;
                    AddEllipsis(l, maxW, baseFace, size, ls);
                }
        }

        Width = 0;
        for (int l = 0; l < LineCount; l++)
        if (Lines[l].Width > Width)
            Width = Lines[l].Width;
        Height = LineCount * lineH + (LineCount > 0 ? _flAbove + _flBelow : 0);
    }

    /// <summary>[malleus-fonts] CSS <c>line-height: normal</c> in px: the face's ascent + descent + line gap, each rounded to whole
    /// pixels at the size when the face uses Blink's metrics.</summary>
    public static float NormalLineHeightPx(FontFace f, float size)
    {
        if (!f.BrowserMetrics)
            return size * f.NormalLineHeight;
        float k = size / FontFace.BaseSize;
        return MathF.Round(f.Ascent * k) + MathF.Round(-f.Descent * k) + MathF.Round(f.LineGap * k);
    }

    /// <summary>[malleus-fonts] Distance from the top of a line box of height <paramref name="lineH"/> to the baseline of text
    /// in <paramref name="face"/> at <paramref name="size"/>: the half-leading above the ascent (Blink: ascent and descent
    /// rounded to whole px, the half-leading floored, when the face uses <see cref="FontFace.BrowserMetrics"/>).</summary>
    public static float BaselineInLine(FontFace face, float size, float lineH)
    {
        float k = size / FontFace.BaseSize;
        if (face.BrowserMetrics)
        {
            float asc = MathF.Round(face.Ascent * k), desc = MathF.Round(-face.Descent * k);
            return asc + MathF.Floor((lineH - asc - desc) * 0.5f);
        }
        return (lineH - (face.Ascent - face.Descent) * k) * 0.5f + face.Ascent * k;
    }

    private void Place(GlyphInfo? g, int cp, float x, float k, float adv, float dx, bool hasColor, uint color, bool bold, bool italic)
    {
        EnsureGlyphs(GlyphCount + 1);
        ref var pg = ref Glyphs[GlyphCount];
        pg.G = g;
        pg.X = x;
        pg.K = k;
        pg.Cp = cp;
        pg.Adv = adv;
        pg.Dx = dx;
        pg.HasColor = hasColor;
        pg.Color = color;
        pg.Bold = bold;
        pg.Italic = italic;
        GlyphCount++;
    }

    /// <summary>Wrap after a glyph (or a ligature and its characters, from <paramref name="clusterStart"/>): the visible extent of
    /// this line now ends at pen − letter-spacing.</summary>
    private void AfterGlyph(int clusterStart)
    {
        float lineMax = _bIndented && LineCount == 0 ? _bFirstW : _bMaxW;
        if (!(_bWrap && _bPen - _bLs > lineMax + 0.01f && (GlyphCount - _bLineStart > 1 || (_bIndented && LineCount == 0))))
            return;
        int breakAt;           // first glyph of the next line
        int lineEnd;           // exclusive end of this line
        if (_bLastSpace >= _bLineStart && _bLastSpace > _bLineStart)
        {
            lineEnd = _bLastSpace;
            breakAt = _bLastSpace + 1;
            // collapse runs of spaces at the break
            while (lineEnd > _bLineStart && Glyphs[lineEnd - 1].Cp == ' ')
                lineEnd--;
        }
        else if (_bIndented && LineCount == 0)
        {
            // an inline run starting mid-line whose first word doesn't fit: the line stays empty
            lineEnd = _bLineStart;
            breakAt = _bLineStart;
            while (breakAt < GlyphCount - 1 && Glyphs[breakAt].Cp == ' ')
                breakAt++;
        }
        else
        {
            int c = Math.Max(_bLineStart + 1, clusterStart);
            lineEnd = c;
            breakAt = c;
        }
        EndLine(_bLineStart, lineEnd, _bLineH, _bBaseFace, _bSize);
        float shift = breakAt < GlyphCount ? Glyphs[breakAt].X : 0;
        for (int j = breakAt; j < GlyphCount; j++)
            Glyphs[j].X -= shift;
        _bPen -= shift;
        _bLineStart = breakAt;
        _bLastSpace = -1;
    }

    /// <summary>[malleus-fonts] Shape the run that starts at <paramref name="start"/> (to the next line break, rich-text tag or
    /// character the face lacks) and place its glyphs. Returns where the run ended (== start: nothing shaped).</summary>
    private int ShapeRun(ReadOnlySpan<char> text, int start, in TextStyle st, FontFace face, OpenTypeLayout ot, float k, float ls,
                         ref bool newWord, bool hasColor, uint color, bool bold, bool synthItalic)
    {
        var sb = _shapeBuf ??= new ShapeBuffer();
        sb.Clear();
        bool nw = newWord;
        int j = start;
        for (; j < text.Length; j++)
        {
            char c = text[j];
            if (j > start && (c == '\n' || (st.Rich && c == '<')))
                break;
            if (c == '\r')
                continue;
            int ccp = c, len = 1;
            if (char.IsHighSurrogate(c) && j + 1 < text.Length && char.IsLowSurrogate(text[j + 1]))
            {
                ccp = char.ConvertToUtf32(c, text[j + 1]);
                len = 2;
            }
            if (ccp == '\t')
                ccp = ' ';
            if (st.Transform == TextTransform.Uppercase)
                ccp = UpperCp(ccp);
            else if (st.Transform == TextTransform.Lowercase)
                ccp = LowerCp(ccp);
            else if (st.Transform == TextTransform.Capitalize && nw)
                ccp = UpperCp(ccp);
            if (j > start && (!face.InRange(ccp) || (face.RangeFaces != null && !ReferenceEquals(face.ForCodepoint(ccp), face))))
                break;   // [wyrdmark-ui] another unicode-range face draws it
            int gid = ot.GlyphOf(ccp);
            if (gid == 0 && ccp != ' ')
                break;   // a fallback face draws it (the per-character path)
            nw = ccp == ' ';
            sb.Add(gid, ccp, j);
            j += len - 1;
        }
        if (sb.Count == 0)
            return start;
        newWord = nw;
        ot.Shape(sb, ligatures: ls == 0, kerning: true);
        float unit = k * FontFace.BaseSize / ot.UnitsPerEm;   // display px per font unit
        bool synthBold = bold && face.Weight < 600;
        for (int n = 0; n < sb.Count; n++)
        {
            int gid = sb.Glyph[n], ccp = sb.Cp[n], comps = sb.LigComponents[n];
            var g = face.GetGlyphById(gid, comps == 1 ? ccp : -1);
            float adv = sb.Advance[n] * unit;
            int at = GlyphCount;
            Place(g, ccp, _bPen, k, adv, sb.OffsetX[n] * unit, hasColor, color, synthBold, synthItalic);
            _bPen += adv + ls;
            if (ccp == ' ' && comps == 1)
            {
                _bLastSpace = GlyphCount - 1;
                continue;
            }
            // a ligature's other characters: invisible, at its end (one glyph per character, as captions and carets expect)
            for (int c = 1; c < comps; c++)
                Place(null, ccp, _bPen - ls, k, 0, 0, hasColor, color, false, false);
            AfterGlyph(at);
        }
        return j;
    }
    private float _flAbove, _flBelow;   // [malleus-hud] extra depth of line 1 above / below for a ::first-letter

    private void EndLine(int start, int end, float lineH, FontFace face, float size)
    {
        if (LineCount >= Lines.Length)
            Array.Resize(ref Lines, Lines.Length * 2);
        // trailing spaces don't count toward width
        int e = end;
        while (e > start && Glyphs[e - 1].Cp == ' ')
            e--;
        float w = 0;
        if (e > start)
        {
            ref var last = ref Glyphs[e - 1];
            w = last.X + last.Adv;
        }
        float k = size / FontFace.BaseSize;
        float top = LineCount * lineH + (LineCount > 0 ? _flAbove + _flBelow : 0);   // [malleus-hud] a tall first letter deepens line 1
        float full = w;
        if (end > start && e < end)
        {
            ref var lg = ref Glyphs[end - 1];
            full = MathF.Max(w, lg.X + (lg.Adv > 0 ? lg.Adv : (face.GetGlyph(' ')?.Advance ?? 0) * lg.K));
        }   // [malleus-hud]
        float baseOff = BaselineInLine(face, size, lineH);
        Lines[LineCount] = new Line
        {
            Start = start,
            Count = end - start,
            Width = w,
            FullWidth = full,
            Baseline = top + baseOff + (LineCount == 0 ? _flAbove : 0),
        };
        LineCount++;
    }

    private void AddEllipsis(int lineIndex, float maxW, FontFace face, float size, float ls)
    {
        ref var line = ref Lines[lineIndex];
        float k = size / FontFace.BaseSize;
        bool single = face.HasGlyph(0x2026);
        var dot = face.GetGlyph(single ? 0x2026 : '.');
        float dotAdv = (dot?.Advance ?? 0) * k;
        float ellW = single ? dotAdv : dotAdv * 3 + ls * 2;
        int end = line.Start + line.Count;
        // drop glyphs (and then trailing spaces) until the ellipsis fits
        while (end > line.Start)
        {
            ref var g = ref Glyphs[end - 1];
            float right = g.X + g.Adv;
            if ((right + ls + ellW <= maxW || float.IsPositiveInfinity(maxW)) && g.Cp != ' ' && g.G != null)
                break;
            end--;
        }
        float pen = 0;
        if (end > line.Start)
        {
            ref var g = ref Glyphs[end - 1];
            pen = g.X + g.Adv + ls;
        }
        // Rebuild this line's tail in place (ellipsis glyphs overwrite what was cut). Lines after
        // this one are dropped by the caller or never reference these slots again.
        int count = single ? 1 : 3;
        int needed = end + count;
        EnsureGlyphs(needed);
        uint col = end > line.Start ? Glyphs[end - 1].Color : 0;
        bool has = end > line.Start && Glyphs[end - 1].HasColor;
        for (int c = 0; c < count; c++)
        {
            Glyphs[end + c] = new PlacedGlyph { G = dot, X = pen, K = k, Cp = single ? 0x2026 : '.', Color = col, HasColor = has, Adv = dotAdv };
            pen += dotAdv + ls;
        }
        line.Count = needed - line.Start;
        line.Width = pen - ls;
        if (needed > GlyphCount)
            GlyphCount = needed;
    }

    private static bool TryTag(ReadOnlySpan<char> tag, Span<uint> colors, ref int colorDepth,
                               Span<int> bolds, ref int boldDepth, ref bool bold, ref int italic, ref FontFace? fontOverride, in TextStyle st)
    {
        // [malleus-settlements] <i>…</i>: the italic cut of the current face's family (VariantOf; unchanged when it has none)
        if (tag.SequenceEqual("i"))
        {
            italic++;
            return true;
        }
        if (tag.SequenceEqual("/i"))
        {
            if (italic > 0)
                italic--;
            return true;
        }
        if (tag.StartsWith("color=") || tag.StartsWith("c="))
        {
            var val = tag.Slice(tag.IndexOf('=') + 1).Trim().Trim('"');
            if (!CssParser.TryParseColor(val, out var c))
                return false;
            if (colorDepth < colors.Length)
                colors[colorDepth++] = UiColor.Pack(c);
            return true;
        }
        if (tag.SequenceEqual("/color") || tag.SequenceEqual("/c"))
        {
            if (colorDepth > 0)
                colorDepth--;
            return true;
        }
        if (tag.SequenceEqual("b"))
        {
            if (boldDepth < bolds.Length)
                bolds[boldDepth++] = bold ? 1 : 0;
            bold = true;
            return true;
        }
        if (tag.SequenceEqual("/b"))
        {
            bold = boldDepth > 0 ? bolds[--boldDepth] == 1 : st.Weight >= 600;
            return true;
        }
        if (tag.StartsWith("font="))
        {
            fontOverride = Fonts.Get(tag.Slice(5).Trim().Trim('"').ToString(), st.Weight);
            return true;
        }
        if (tag.SequenceEqual("/font"))
        {
            fontOverride = null;
            return true;
        }
        return false;
    }

    private static int UpperCp(int cp) => cp < 0x10000 ? char.ToUpperInvariant((char)cp) : cp;
    private static int LowerCp(int cp) => cp < 0x10000 ? char.ToLowerInvariant((char)cp) : cp;

    private void EnsureGlyphs(int n)
    {
        if (n <= Glyphs.Length)
            return;
        int c = Glyphs.Length;
        while (c < n)
            c *= 2;
        Array.Resize(ref Glyphs, c);
    }

    // ── drawing ──────────────────────────────────────────────────────────────

    /// <summary>Emit the laid-out text into the box (x, y, w, h), honouring the style's alignment,
    /// colour, outline, shadow and glow. <paramref name="w"/>/<paramref name="h"/> ≤ 0 mean "the
    /// text's own size" (no alignment offset).</summary>
    public void Draw(float x, float y, float w, float h, in TextStyle st, float alpha = 1f)
    {
        if (GlyphCount == 0 || alpha <= 0f)
            return;
        float offY = 0;
        if (h > 0)
            offY = st.VAlign switch
            {
                TextVAlign.Middle => (h - Height) * 0.5f,
                TextVAlign.Bottom => h - Height,
                _ => 0,
            };
        float alignW = w > 0 ? w : Width;

        if (st.Shadow.IsVisible)
        {
            var s = st.Shadow;
            Emit(x + s.X, y + s.Y + offY, alignW, st, UiColor.MulAlpha(s.Color, alpha), UiColor.MulAlpha(s.Color, alpha),
                 st.OutlineWidth + s.Spread, s.Blur > 0 ? s.Blur * 0.5f : 0f, s.Blur > 0 ? 0.02f : 0f, useRunColor: false, PassShadow);
        }
        if (st.Glow.IsVisible)
        {
            var g = st.Glow;
            Emit(x + g.X, y + g.Y + offY, alignW, st, UiColor.MulAlpha(g.Color, alpha), UiColor.MulAlpha(g.Color, alpha),
                 st.OutlineWidth + g.Spread, g.Blur * 0.5f, 0.03f, useRunColor: false, PassGlow);
        }
        bool outlined = st.OutlineWidth > 0 && st.OutlineColor.A > 0;
        if (outlined && HasCoverageGlyphs())
            Emit(x, y + offY, alignW, st, UiColor.MulAlpha(st.OutlineColor, alpha), UiColor.MulAlpha(st.OutlineColor, alpha),
                 st.OutlineWidth, 0, 0, useRunColor: false, PassStamps);
        Emit(x, y + offY, alignW, st, UiColor.MulAlpha(st.Color, alpha), UiColor.MulAlpha(st.OutlineColor, alpha),
             outlined ? st.OutlineWidth : 0, 0, 0, useRunColor: true, PassFill);
    }

    private const int PassFill = 0, PassStamps = 1, PassShadow = 2, PassGlow = 3;

    private bool HasCoverageGlyphs()
    {
        for (int i = 0; i < GlyphCount; i++)
            if (Glyphs[i].G is { } g && (g.Face.Encoding == GlyphEncoding.Coverage || g.Face.DrawsMasks))
                return true;   // [malleus-fonts]
        return false;
    }

    /// <summary>One pass over the glyphs. Outline / softness arrive in display px and are converted per
    /// face (TTF faces: exactly the historical SDF maths); coverage atlases draw outlines as 8 stamped
    /// copies (<see cref="PassStamps"/>) and skip the blurred glow.</summary>
    private void Emit(float x, float y, float alignW, in TextStyle st, Color fill, Color outline,
                      float outlinePx, float softPx, float softMin, bool useRunColor, int pass)
    {
        float af = st.Align switch
        {
            TextAlign.Center => 0.5f,
            TextAlign.Right => 1f,
            _ => 0f
        };
        float size = st.Size > 0 ? st.Size : 16f;
        FontFace? lastFace = null;
        float outlineSdf = 0, softSdf = 0, boldBias = 0;
        float dev = UiDraw.PixelRatio * UiDraw.CurrentScale;
        for (int l = 0; l < LineCount; l++)
        {
            ref var line = ref Lines[l];
            float lx = x + (alignW - line.Width) * af;
            if (LineShiftX != null && l < LineShiftX.Length)
                lx += LineShiftX[l];
            float rawBaseline = LineShift != null && l < LineShift.Length ? y + line.Baseline + LineShift[l] : y + line.Baseline;
            float baseline = UiDraw.Snap(rawBaseline);
            int end = line.Start + line.Count;
            for (int i = line.Start; i < end; i++)
            {
                ref var pg = ref Glyphs[i];
                var g = pg.G;
                if (g == null || g.Empty)
                    continue;
                var face = g.Face;
                if (face.DrawsMasks)
                {
                    // [malleus-fonts] exact-size outline masks: the colour per run, as below
                    Color mc = fill;
                    if (useRunColor && pg.HasColor)
                    {
                        uint u = pg.Color;
                        mc = new Color((byte)(u & 0xFF), (byte)((u >> 8) & 0xFF), (byte)((u >> 16) & 0xFF), (byte)(((u >> 24) & 0xFF) * fill.A / 255));
                    }
                    EmitMaskGlyph(face, g, lx + pg.X + pg.Dx, rawBaseline, pg.K * FontFace.BaseSize, mc, outline, outlinePx, softPx, pg.Bold, pg.Italic, pass);
                    continue;
                }
                if (face != lastFace)
                {
                    lastFace = face;
                    float units = face.DistanceUnitsPerPixel(size);
                    outlineSdf = outlinePx * units;
                    softSdf = MathF.Max(softMin, softPx * units);
                    boldBias = MathF.Min(0.12f, units * MathF.Max(0.6f, size * 0.035f));
                }
                Color c = fill;
                if (useRunColor && pg.HasColor)
                {
                    uint u = pg.Color;
                    c = new Color((byte)(u & 0xFF), (byte)((u >> 8) & 0xFF), (byte)((u >> 16) & 0xFF),
                                  (byte)(((u >> 24) & 0xFF) * fill.A / 255));
                }
                float k = pg.K;
                if (!g.FixedUv)
                {
                    // TTF face, lazily baked SDF atlas (UVs move when the atlas grows)
                    if (pass == PassStamps)
                        continue;
                    float gx = lx + pg.X + g.XOff * k;
                    float gy = baseline + g.YOff * k;
                    float aw = face.AtlasWidth, ah = face.AtlasHeight;
                    UiDraw.Glyph(face, gx, gy, g.W * k, g.H * k,
                        g.AtlasX / aw, g.AtlasY / ah, (g.AtlasX + g.W) / aw, (g.AtlasY + g.H) / ah,
                        c, outline, outlineSdf, softSdf, pg.Bold ? boldBias : 0f);
                    continue;
                }
                EmitAtlasGlyph(face, g, lx + pg.X, baseline, k, dev, c, outline, outlinePx, outlineSdf, softSdf,
                               pg.Bold ? boldBias : 0f, pg.Bold, pass, softPx);
            }
        }
    }

    /// <summary>[malleus-fonts] Draw one glyph of an <see cref="GlyphRendering.Outline"/> face from <see cref="GlyphCache"/>: the
    /// pen rounded to a quarter device pixel (the mask's phase) and the baseline to a whole one, after the current transform —
    /// the mask is rasterised at the transformed size and drawn 1:1, never stretched. Shadows and glows are the mask blurred
    /// (Skia's Gaussian, σ = blur / 2); outlines are 8 stamped copies.</summary>
    internal static void EmitMaskGlyph(FontFace face, GlyphInfo g, float penX, float baseline, float sizePx, Color c, Color outline,
                                       float outlinePx, float softPx, bool bold, bool italic, int pass)
    {
        if (c.A == 0)
            return;
        if (pass == PassGlow && softPx <= 0.01f)
            return;
        float dev = UiDraw.PixelRatio * UiDraw.CurrentScale;
        float devSize = sizePx * dev;
        if (devSize < 0.5f)
            return;
        double dx = UiDraw.DeviceX(penX), dy = UiDraw.DeviceY(baseline);
        double qx = Math.Floor(dx * 4 + 0.5);
        double fx = Math.Floor(qx / 4);
        int sub = (int)(qx - fx * 4);
        int ix = (int)fx, iy = (int)Math.Floor(dy + 0.5);
        int level = CanvasRaster.TextGamma.Level(c.R, c.G, c.B);
        byte flags = (byte)((bold ? GlyphCache.FBold : 0) | (italic ? GlyphCache.FItalic : 0));
        float sigma = 0;
        if ((pass == PassShadow || pass == PassGlow) && softPx > 0.01f)
        {
            sigma = softPx * dev;
            flags |= (byte)(level << 4);
        }
        if (!GlyphCache.TryGet(face, g.GlyphIndex, devSize, sub, flags, sigma, out var e, out float ds))
            return;
        int shaderLevel = sigma > 0 ? 0 : level;
        uint tex = GlyphCache.PageTexture(e.Page);
        float inv = GlyphCache.InvPageSize;
        float u0 = e.X * inv, v0 = e.Y * inv, u1 = (e.X + e.W) * inv, v1 = (e.Y + e.H) * inv;
        float qx0 = ix + e.Left * ds, qy0 = iy + e.Top * ds, qw = e.W * ds, qh = e.H * ds;
        if (pass == PassStamps)
        {
            float o = MathF.Max(1f, MathF.Round(MathF.Max(1f / dev, outlinePx) * dev));
            foreach (var (sx, sy) in Stamp8)
                UiDraw.GlyphMask(tex, qx0 + sx * o, qy0 + sy * o, qw, qh, u0, v0, u1, v1, c, shaderLevel, inv);
            return;
        }
        UiDraw.GlyphMask(tex, qx0, qy0, qw, qh, u0, v0, u1, v1, c, shaderLevel, inv);
    }

    private static readonly (float X, float Y)[] Stamp8 =
        { (-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (1, -1), (-1, 1), (1, 1) };

    /// <summary>Draw one atlas-face glyph with its pen at (<paramref name="penX"/>, <paramref name="baseline"/>):
    /// picks the page for the device size, snaps bitmaps to device pixels (pixel fonts: whole atlas
    /// pixels), stamps outlines for coverage atlases.</summary>
    internal static void EmitAtlasGlyph(FontFace face, GlyphInfo g, float penX, float baseline, float k, float dev,
                                        Color c, Color outline, float outlinePx, float outlineSdf, float softSdf,
                                        float bias, bool bold, int pass, float softPx = 0)
    {
        var enc = face.Encoding;
        var dg = face.DrawGlyph(g, k * FontFace.BaseSize * dev);
        if (dg.Empty || dg.Page == null)
            return;
        float qx, qy, qw, qh;
        if (face.IsPixelFont)
        {
            float apb = MathF.Max(1e-4f, dg.AtlasPxPerBase);
            float q = MathF.Max(1f, MathF.Round(k / apb * dev));
            float ox = MathF.Round(penX * dev), oy = MathF.Round(baseline * dev);
            qx = (ox + MathF.Round(dg.XOff * apb) * q) / dev;
            qy = (oy + MathF.Round(dg.YOff * apb) * q) / dev;
            qw = dg.W * q / dev;
            qh = dg.H * q / dev;
        }
        else
        {
            qx = penX + dg.XOff * k;
            qy = baseline + dg.YOff * k;
            qw = dg.QuadW * k;
            qh = dg.QuadH * k;
            if (enc == GlyphEncoding.Coverage)
                qx = MathF.Round(qx * dev) / dev;   // crisp stems: whole device px
        }
        if (enc == GlyphEncoding.Coverage)
        {
            // [malleus-kernel] blurred text-shadow / glow for coverage atlases (Chrome-exported web fonts): the glyph stamped
            // over a Gaussian disc (centre + 8 + 12 taps, σ = blur / 2) instead of skipping the glow / drawing the shadow hard
            if ((pass == PassGlow || pass == PassShadow) && softPx > 0.01f && !face.IsPixelFont)
            {
                float blur = softPx * 2f, spread = MathF.Max(0f, outlinePx);
                byte a0 = (byte)Math.Min(255, c.A * 1.0f / 5.2f), a1 = (byte)Math.Min(255, c.A * 0.667f / 5.2f), a2 = (byte)Math.Min(255, c.A * 0.198f / 5.2f);
                var c0 = new Color(c.R, c.G, c.B, a0);
                var c1 = new Color(c.R, c.G, c.B, a1);
                var c2 = new Color(c.R, c.G, c.B, a2);
                UiDraw.Glyph(face, dg.Page, enc, qx, qy, qw, qh, dg.U0, dg.V0, dg.U1, dg.V1, c0, default, 0, 0, 0);
                float r1 = spread + 0.45f * blur, r2 = spread + 0.9f * blur;
                for (int t = 0; t < 8; t++)
                {
                    float an = t * (MathF.PI / 4f);
                    UiDraw.Glyph(face, dg.Page, enc, qx + MathF.Cos(an) * r1, qy + MathF.Sin(an) * r1, qw, qh, dg.U0, dg.V0, dg.U1, dg.V1, c1, default, 0, 0, 0);
                }
                for (int t = 0; t < 12; t++)
                {
                    float an = (t + 0.5f) * (MathF.PI / 6f);
                    UiDraw.Glyph(face, dg.Page, enc, qx + MathF.Cos(an) * r2, qy + MathF.Sin(an) * r2, qw, qh, dg.U0, dg.V0, dg.U1, dg.V1, c2, default, 0, 0, 0);
                }
                return;
            }
            if (pass == PassGlow)
                return;
            if (pass == PassStamps)
            {
                float o = MathF.Max(1f / dev, outlinePx);
                if (face.IsPixelFont)
                    o = MathF.Max(1f, MathF.Round(o * dev)) / dev;
                foreach (var (sx, sy) in Stamp8)
                    UiDraw.Glyph(face, dg.Page, enc, qx + sx * o, qy + sy * o, qw, qh, dg.U0, dg.V0, dg.U1, dg.V1, c, default, 0, 0, 0);
                return;
            }
            UiDraw.Glyph(face, dg.Page, enc, qx, qy, qw, qh, dg.U0, dg.V0, dg.U1, dg.V1, c, default, 0, 0, 0);
            if (bold)
                UiDraw.Glyph(face, dg.Page, enc, qx + 1f / dev, qy, qw, qh, dg.U0, dg.V0, dg.U1, dg.V1, c, default, 0, 0, 0);
            // [malleus-kernel] macOS font smoothing (the browser default, -webkit-font-smoothing: auto): CoreText dilates the
            // strokes; the Chrome-exported atlases are 'antialiased' masks, so pages drawn with the default looked thin
            // (luminance-weighted like the browser's gamma/contrast preblend: dark ink on parchment is unchanged)
            if (pass == PassFill && UiDraw.TextDilate > 0f && !face.IsPixelFont)
            {
                float dil = UiDraw.TextDilate * (0.2126f * c.RFloat + 0.7152f * c.GFloat + 0.0722f * c.BFloat);
                if (dil > 0.05f)
                    UiDraw.Glyph(face, dg.Page, enc, qx + dil / dev, qy, qw, qh, dg.U0, dg.V0, dg.U1, dg.V1, c, default, 0, 0, 0);
            }
            return;
        }
        if (pass == PassStamps)
            return;
        UiDraw.Glyph(face, dg.Page, enc, qx, qy, qw, qh, dg.U0, dg.V0, dg.U1, dg.V1, c, outline, outlineSdf, softSdf, bias);
    }

    /// <summary>Screen-space x of the caret before glyph <paramref name="index"/> on line 0 —
    /// for text inputs and hit-testing.</summary>
    public float CaretX(int index)
    {
        if (LineCount == 0 || index <= 0)
            return 0;
        ref var line = ref Lines[0];
        if (index >= line.Count)
        {
            return line.Width;
        }
        return Glyphs[line.Start + index].X;
    }
}

/// <summary>One-off text drawing for widgets that render dynamic strings each frame (counts,
/// timers, compass labels, damage numbers). Uses a shared scratch layout — no allocation.</summary>
public static class UiText
{
    private static readonly TextLayout _layout = new();

    /// <summary>Draw text with its top-left at (x, y). Returns the drawn size.</summary>
    public static (float W, float H) Draw(ReadOnlySpan<char> text, float x, float y, in TextStyle style, float alpha = 1f)
    {
        _layout.SetSpan(text, style);
        _layout.Draw(x, y, 0, 0, style, alpha);
        return (_layout.Width, _layout.Height);
    }

    /// <summary>Draw text aligned inside a box (uses the style's Align / VAlign).</summary>
    public static void DrawIn(ReadOnlySpan<char> text, in UiRect box, in TextStyle style, float alpha = 1f)
    {
        _layout.SetSpan(text, style, style.Wrap ? box.W : float.PositiveInfinity);
        _layout.Draw(box.X, box.Y, box.W, box.H, style, alpha);
    }

    /// <summary>Draw a number without allocating a string.</summary>
    public static (float W, float H) DrawNumber(float value, int decimals, float x, float y, in TextStyle style, float alpha = 1f,
                                                ReadOnlySpan<char> suffix = default)
    {
        Span<char> buf = stackalloc char[48];
        int n = Format(value, decimals, buf, suffix);
        return Draw(buf[..n], x, y, style, alpha);
    }

    /// <summary>Draw a number aligned inside a box without allocating.</summary>
    public static void DrawNumberIn(float value, int decimals, in UiRect box, in TextStyle style, float alpha = 1f,
                                    ReadOnlySpan<char> suffix = default)
    {
        Span<char> buf = stackalloc char[48];
        int n = Format(value, decimals, buf, suffix);
        DrawIn(buf[..n], box, style, alpha);
    }

    internal static int Format(float value, int decimals, Span<char> buf, ReadOnlySpan<char> suffix)
    {
        int n;
        if (decimals <= 0)
            ((int)MathF.Round(value)).TryFormat(buf, out n, default, System.Globalization.CultureInfo.InvariantCulture);
        else
            value.TryFormat(buf, out n, decimals == 1 ? "0.0" : "0.00", System.Globalization.CultureInfo.InvariantCulture);
        if (!suffix.IsEmpty && n + suffix.Length <= buf.Length)
        {
            suffix.CopyTo(buf[n..]);
            n += suffix.Length;
        }
        return n;
    }

    public static (float W, float H) Measure(ReadOnlySpan<char> text, in TextStyle style, float maxWidth = float.PositiveInfinity)
        => TextLayout.Measure(text, style, maxWidth);

    /// <summary>
    /// Draw ONE glyph with its pen on (<paramref name="penX"/>, <paramref name="baselineY"/>) at a font
    /// size (logical px) — for custom text layouts (CSS engines, typewriters, per-letter animation) that
    /// still want the engine's font handling: atlas size selection per device pixel size, device-pixel
    /// snapping, pixel fonts, fallbacks. Returns the advance in px (no kerning; see
    /// <see cref="FontFace.Kerning"/>).
    /// </summary>
    public static float DrawGlyph(FontFace face, int codepoint, float penX, float baselineY, float size, Color color)
    {
        var g = face.GetGlyph(codepoint);
        if (g == null)
            return 0;
        float k = size / FontFace.BaseSize;
        if (!g.Empty && color.A > 0)
        {
            var f = g.Face;
            if (f.DrawsMasks)
                TextLayout.EmitMaskGlyph(f, g, penX, baselineY, size, color, default, 0, 0, false, false, 0);   // [malleus-fonts]
            else if (g.FixedUv)
                TextLayout.EmitAtlasGlyph(f, g, penX, baselineY, k, UiDraw.PixelRatio * UiDraw.CurrentScale, color, default, 0, 0, 0, 0, false, 0);
            else
            {
                float aw = f.AtlasWidth, ah = f.AtlasHeight;
                UiDraw.Glyph(f, penX + g.XOff * k, baselineY + g.YOff * k, g.W * k, g.H * k,
                    g.AtlasX / aw, g.AtlasY / ah, (g.AtlasX + g.W) / aw, (g.AtlasY + g.H) / ah, color, default, 0, 0, 0);
            }
        }
        return g.Advance * k;
    }
}

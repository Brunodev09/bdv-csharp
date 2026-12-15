using System.Buffers.Binary;

namespace BdvEngine.Dom.Typography;

// In core (namespace kept): canvas text draws colour emoji too, and the DOM's text shaping shares it.

/// <summary>
/// [dom-text] Colour glyphs: bitmap emoji from an <c>sbix</c> font (macOS Apple Color Emoji, what Chrome falls back to for emoji):
/// the PNG of the strike that fits the device size, decoded once per (face, glyph, strike). Chrome's sizing of Apple Color Emoji
/// (CoreText) is reproduced from measurements (Chrome 157, macOS): an emoji is drawn at an effective size E(s) = 1.25·s up to
/// 16 px, easing to s at 24 px (advance = E rounded half up, line metrics at E). Emoji-presentation characters (or ones followed
/// by VS16) come from the emoji font first; others only when the system fallback (CoreText) picks it — ⏱ without VS16 is
/// STIX Two Math's outline glyph in Chrome, not an emoji.
/// </summary>
internal static unsafe class ColorGlyphs
{
    private static FontFace? _emoji;
    private static bool _emojiTried;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FontFace, SbixInfo> _sbix = new();

    private sealed class SbixInfo
    {
        public nint Ptr; public long Len; public int Table; public int NumGlyphs;   // the face's mapped file (not copied)
        public ReadOnlySpan<byte> Data => new((void*)Ptr, (int)Math.Min(Len, int.MaxValue));
        public (int ppem, int offset)[] Strikes = Array.Empty<(int, int)>();
        public readonly Dictionary<(int glyph, int ppem), (Canvas2D? cv, int ox, int oy)> Bitmaps = new();
        public int Post, PostLen;
        public Dictionary<string, int>? Names;
    }

    /// <summary>The system's colour emoji face (null where there is none).</summary>
    public static FontFace? Emoji
    {
        get
        {
            if (_emojiTried)
                return _emoji;
            _emojiTried = true;
            if (!OperatingSystem.IsMacOS())
                return null;
            // (opened mapped by its known path: the family search reads candidate files whole — ~180 MB here)
            const string path = "/System/Library/Fonts/Apple Color Emoji.ttc";
            try
            {
                _emoji = File.Exists(path) ? Fonts.FallbackFile(path, 0) : Fonts.FindFamily("Apple Color Emoji", 400, false);
            }
            catch { _emoji = null; }
            if (_emoji != null && !IsSbix(_emoji))
                _emoji = null;
            return _emoji;
        }
    }

    public static bool IsSbix(FontFace f) => Info(f) is { Strikes.Length: > 0 };

    private static SbixInfo? Info(FontFace f)
    {
        if (f.TtfInfo == null)
            return null;
        return _sbix.GetValue(f, face =>
        {
            var si = new SbixInfo();
            try
            {
                var (ptr, len) = face.FileBytes();
                if (ptr == 0 || len < 12)
                    return si;
                si.Ptr = ptr;
                si.Len = len;
                var d = si.Data;
                int font = 0;
                if (d[0] == 't' && d[1] == 't' && d[2] == 'c' && d[3] == 'f')
                    font = (int)BinaryPrimitives.ReadUInt32BigEndian(d.Slice(12 + 4 * face.FaceIndex));
                int nt = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(font + 4));
                int sbix = 0, maxp = 0;
                for (int i = 0; i < nt; i++)
                {
                    int r = font + 12 + 16 * i;
                    uint tag = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(r));
                    int to = (int)BinaryPrimitives.ReadUInt32BigEndian(d.Slice(r + 8));
                    if (tag == 0x73626978)
                        sbix = to;
                    else if (tag == 0x6D617870)
                        maxp = to;   // 'sbix', 'maxp'
                    else if (tag == 0x706F7374)
                    {
                        si.Post = to;
                        si.PostLen = (int)BinaryPrimitives.ReadUInt32BigEndian(d.Slice(r + 12));
                    }   // 'post'
                }
                if (sbix == 0 || maxp == 0)
                    return si;
                si.Table = sbix;
                si.NumGlyphs = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(maxp + 4));
                int ns = (int)BinaryPrimitives.ReadUInt32BigEndian(d.Slice(sbix + 4));
                var strikes = new List<(int, int)>();
                for (int k = 0; k < ns; k++)
                {
                    int so = sbix + (int)BinaryPrimitives.ReadUInt32BigEndian(d.Slice(sbix + 8 + 4 * k));
                    strikes.Add((BinaryPrimitives.ReadUInt16BigEndian(d.Slice(so)), so));
                }
                strikes.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                si.Strikes = strikes.ToArray();
            }
            catch { si.Strikes = Array.Empty<(int, int)>(); }
            return si;
        });
    }

    /// <summary>The bitmap of a glyph for drawing at <paramref name="devSize"/> device px: the smallest strike at least that big
    /// (else the biggest), with its origin offset (strike px). Null when the glyph has no bitmap.
    /// [casino] A strike may leave a glyph out (Apple Color Emoji: 🤝 has no bitmap at 20 / 26 / 40 / 48 / 52 ppem): like
    /// CoreText, the next bigger strike that has one is used, else the nearest smaller.</summary>
    public static (Canvas2D cv, int ppem, int ox, int oy)? Bitmap(FontFace f, int glyph, float devSize)
    {
        var si = Info(f);
        if (si == null || si.Strikes.Length == 0 || glyph < 0 || glyph >= si.NumGlyphs)
            return null;
        int first = si.Strikes.Length - 1;
        for (int k = 0; k < si.Strikes.Length; k++)
        if (si.Strikes[k].ppem >= devSize)
        {
            first = k;
            break;
        }
        lock (si)
        {
            for (int k = first; k < si.Strikes.Length; k++)
            if (Strike(si, k, glyph) is { } r)
                return r;
            for (int k = first - 1; k >= 0; k--)
            if (Strike(si, k, glyph) is { } r)
                return r;
            return null;
        }
    }

    private static (Canvas2D cv, int ppem, int ox, int oy)? Strike(SbixInfo si, int k, int glyph)
    {
        var strike = si.Strikes[k];
        if (!si.Bitmaps.TryGetValue((glyph, strike.ppem), out var b))
        {
            bool prof = BdvEngine.Dom.Prof.On && Environment.CurrentManagedThreadId == 1;   // (canvas text may decode on a worker)
            long pt = prof ? Prof.T() : 0;
            b = Decode(si, strike.offset, glyph, 0);
            si.Bitmaps[(glyph, strike.ppem)] = b;
            if (prof)
                Prof.Add("emoji.decode", pt);
        }
        return b.cv == null ? null : (b.cv, strike.ppem, b.ox, b.oy);
    }

    private static (Canvas2D?, int, int) Decode(SbixInfo si, int strike, int glyph, int depth)
    {
        var d = si.Data;
        int g0 = strike + (int)BinaryPrimitives.ReadUInt32BigEndian(d.Slice(strike + 4 + 4 * glyph));
        int g1 = strike + (int)BinaryPrimitives.ReadUInt32BigEndian(d.Slice(strike + 4 + 4 * (glyph + 1)));
        if (g1 - g0 <= 8 || g1 > d.Length)
            return (null, 0, 0);
        short ox = BinaryPrimitives.ReadInt16BigEndian(d.Slice(g0)), oy = BinaryPrimitives.ReadInt16BigEndian(d.Slice(g0 + 2));
        uint type = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(g0 + 4));
        if (type == 0x64757065 && depth < 4)   // 'dupe': the bitmap of another glyph
            return Decode(si, strike, BinaryPrimitives.ReadUInt16BigEndian(d.Slice(g0 + 8)), depth + 1);
        if (type is not (0x706E6720 or 0x6A706720))
            return (null, 0, 0);   // 'png ', 'jpg '
        try
        {
            var img = RgbaImage.FromBytes(d.Slice(g0 + 8, g1 - g0 - 8).ToArray());
            return (Canvas2D.FromImage(img), ox, oy);
        }
        catch { return (null, 0, 0); }
    }

    /// <summary>The emoji sequence starting at <paramref name="i"/> (an emoji the emoji font draws): skin tones, ZWJ sequences,
    /// gender / direction forms, flags (regional indicator pairs, tag sequences) and keycaps are single glyphs of the font, found
    /// by its glyph names (Apple Color Emoji: <c>u1F44D.3</c>, <c>u1F9D1_u1F527.1</c>, <c>u1F937.2.W</c>, <c>u1F1FA_u1F1F8</c>,
    /// <c>u0023_u20E3</c>) — what its <c>morx</c> ligatures produce. Returns the end of the characters the glyph draws and the
    /// glyph (0 when the sequence is not one glyph: the first emoji alone is drawn, the rest follows as its own emoji).</summary>
    public static int Sequence(FontFace f, string text, int i, out int glyph)
    {
        glyph = 0;
        var si = Info(f);
        int n = text.Length;
        int Cp(int k, out int len)
        {
            len = 1;
            if (char.IsHighSurrogate(text[k]) && k + 1 < n && char.IsLowSurrogate(text[k + 1]))
            {
                len = 2;
                return char.ConvertToUtf32(text[k], text[k + 1]);
            }
            return text[k];
        }
        var comps = new List<int>(4);
        var tones = new System.Text.StringBuilder();
        int k = i, firstEnd = -1;
        bool special = false;
        while (k < n)
        {
            int c = Cp(k, out int l);
            comps.Add(c);
            k += l;
            if (c is >= 0x1F1E6 and <= 0x1F1FF && comps.Count == 1 && k < n && Cp(k, out int rl) is >= 0x1F1E6 and <= 0x1F1FF)
            {
                comps.Add(Cp(k, out _));
                k += rl;
                special = true;
            }
            if (k < n && text[k] is '\uFE0F' or '\uFE0E')
                k++;
            if (k < n && Cp(k, out int ml) is >= 0x1F3FB and <= 0x1F3FF)
            {
                tones.Append((char)('0' + Cp(k, out _) - 0x1F3FA));
                k += ml;
                special = true;
            }
            while (k < n && Cp(k, out int tl) is >= 0xE0020 and <= 0xE007F)
            {
                comps.Add(Cp(k, out _));
                k += tl;
                special = true;
            }
            if (k < n && text[k] == '\u20E3')
            {
                comps.Add(0x20E3);
                k++;
                special = true;
            }
            if (firstEnd < 0)
                firstEnd = k;
            if (k + 1 < n && text[k] == '\u200D')
            {
                k++;
                special = true;
                continue;
            }
            break;
        }
        if (!special || si?.Post is not > 0)
            return firstEnd;
        var names = Names(si);
        if (names == null)
            return firstEnd;
        string suffix = "";
        if (comps.Count > 1 && comps[^1] == 0x27A1)
        {
            suffix = ".u27A1" + suffix;
            comps.RemoveAt(comps.Count - 1);
        }
        if (comps.Count > 1 && comps[^1] is 0x2640 or 0x2642)
        {
            suffix = (comps[^1] == 0x2640 ? ".W" : ".M") + suffix;
            comps.RemoveAt(comps.Count - 1);
        }
        string body = string.Join("_", comps.Select(c => "u" + c.ToString(c > 0xFFFF ? "X5" : "X4")));
        string tone = tones.Length > 0 ? "." + tones : suffix.Length > 0 ? ".0" : "";
        if (names.TryGetValue(body + tone + suffix, out glyph) || (tone.Length == 0 && names.TryGetValue(body + ".0", out glyph)))
            return k;
        glyph = 0;
        // not one glyph: the first emoji with its own tone
        if (tones.Length > 0 && comps.Count > 0 && names.TryGetValue("u" + comps[0].ToString(comps[0] > 0xFFFF ? "X5" : "X4") + "." + tones[0], out glyph))
        {
            int e = i;
            Cp(e, out int bl);
            e += bl;
            if (e < n && text[e] is '\uFE0F' or '\uFE0E')
                e++;
            if (e < n && Cp(e, out int ml2) is >= 0x1F3FB and <= 0x1F3FF)
                e += ml2;
            return e;
        }
        glyph = 0;
        return firstEnd;
    }

    private static Dictionary<string, int>? Names(SbixInfo si)
    {
        lock (si)
        {
            if (si.Names != null)
                return si.Names;
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                var d = si.Data;
                int po = si.Post;
                if (BinaryPrimitives.ReadUInt32BigEndian(d.Slice(po)) == 0x20000)
                {
                    int ng = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(po + 32));
                    var strings = new List<string>();
                    int q = po + 34 + 2 * ng, endp = Math.Min(po + si.PostLen, d.Length);
                    while (q < endp)
                    {
                        int L = d[q];
                        strings.Add(System.Text.Encoding.Latin1.GetString(d.Slice(q + 1, Math.Min(L, endp - q - 1))));
                        q += 1 + L;
                    }
                    for (int g = 0; g < ng; g++)
                    {
                        int ix = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(po + 34 + 2 * g));
                        if (ix >= 258 && ix - 258 < strings.Count)
                            names.TryAdd(strings[ix - 258], g);
                    }
                }
            }
            catch { names.Clear(); }
            return si.Names = names;
        }
    }

    private static readonly Dictionary<(Canvas2D src, int side, string color, int sigma), (Canvas2D cv, int pad)> _silhouettes = new();

    /// <summary>A text-shadow of an emoji (Chrome draws the bitmap's alpha in the shadow colour, blurred): the bitmap at
    /// <paramref name="side"/> px, recoloured (source-in), blurred by <paramref name="sigma"/> px, with a margin of 3σ on
    /// each side (<c>pad</c>). Cached (a few hundred at most).</summary>
    public static (Canvas2D cv, int pad)? Silhouette(Canvas2D bitmap, int side, string color, float sigma)
    {
        if (side <= 0)
            return null;
        int sg = (int)MathF.Round(sigma * 16);
        var key = (bitmap, side, color, sg);
        lock (_silhouettes)
        {
            if (_silhouettes.TryGetValue(key, out var hit))
                return hit;
            if (_silhouettes.Count > 512)
                _silhouettes.Clear();
        }
        int pad = sigma > 0 ? (int)MathF.Ceiling(sigma * 3) : 0, w = side + 2 * pad;
        var tmp = new Canvas2D(w, w);
        tmp.imageSmoothingQuality = "high";
        tmp.drawImage(bitmap, 0, 0, bitmap.Width, bitmap.Height, pad, pad, side, side);
        tmp.globalCompositeOperation = "source-in";
        tmp.fillStyle = color;
        tmp.fillRect(0, 0, w, w);
        var outCv = tmp;
        if (sigma > 0)
        {
            outCv = new Canvas2D(w, w);
            outCv.filter = $"blur({sigma.ToString(System.Globalization.CultureInfo.InvariantCulture)}px)";
            outCv.drawImage(tmp, 0, 0);
        }
        var r = (outCv, pad);
        lock (_silhouettes)
            _silhouettes[key] = r;
        return r;
    }

    /// <summary>Unicode Emoji_Presentation=Yes (the characters drawn as emoji by default).</summary>
    public static bool EmojiPresentation(int cp)
    {
        if (cp >= 0x1F300 && cp <= 0x1F5FF)
            return cp is not (>= 0x1F321 and <= 0x1F32C) && cp is not (0x1F336 or 0x1F37D) && cp is not (>= 0x1F394 and <= 0x1F39F)
            && cp is not (>= 0x1F3CB and <= 0x1F3CE) && cp is not (>= 0x1F3D4 and <= 0x1F3DF) && cp is not (>= 0x1F3F1 and <= 0x1F3F3) && cp is not (>= 0x1F3F5 and <= 0x1F3F7)
            && cp is not (0x1F43F or 0x1F441) && cp is not (>= 0x1F4FD and <= 0x1F4FE) && cp is not (>= 0x1F53E and <= 0x1F54A) && cp is not (>= 0x1F54F and <= 0x1F54F)
            && cp is not (>= 0x1F568 and <= 0x1F579) && cp is not (>= 0x1F57B and <= 0x1F594) && cp is not (>= 0x1F597 and <= 0x1F5A3) && cp is not (>= 0x1F5A5 and <= 0x1F5FA);
        if (cp >= 0x1F600 && cp <= 0x1F64F)
            return true;
        if (cp >= 0x1F680 && cp <= 0x1F6FF)
            return cp <= 0x1F6C5 || cp is 0x1F6CC or 0x1F6D0 or 0x1F6D1 or 0x1F6D2 or 0x1F6D5 or 0x1F6D6 or 0x1F6D7 or 0x1F6DC or 0x1F6DD or 0x1F6DE or 0x1F6DF or 0x1F6EB or 0x1F6EC or (>= 0x1F6F4 and <= 0x1F6FC);
        if (cp >= 0x1F7E0 && cp <= 0x1F7EB)
            return true;
        if (cp >= 0x1F90C && cp <= 0x1F9FF)
            return true;
        if (cp >= 0x1FA70 && cp <= 0x1FAFF)
            return true;
        if (cp >= 0x1F1E6 && cp <= 0x1F1FF)
            return true;
        return cp is 0x231A or 0x231B or (>= 0x23E9 and <= 0x23EC) or 0x23F0 or 0x23F3 or 0x25FD or 0x25FE or 0x2614 or 0x2615 or (>= 0x2648 and <= 0x2653)
            or 0x267F or 0x2693 or 0x26A1 or 0x26AA or 0x26AB or 0x26BD or 0x26BE or 0x26C4 or 0x26C5 or 0x26CE or 0x26D4 or 0x26EA or 0x26F2 or 0x26F3
            or 0x26F5 or 0x26FA or 0x26FD or 0x2705 or 0x270A or 0x270B or 0x2728 or 0x274C or 0x274E or (>= 0x2753 and <= 0x2755) or 0x2757
            or (>= 0x2795 and <= 0x2797) or 0x27B0 or 0x27BF or 0x2B1B or 0x2B1C or 0x2B50 or 0x2B55 or 0x1F004 or 0x1F0CF or 0x1F18E
            or (>= 0x1F191 and <= 0x1F19A) or 0x1F201 or 0x1F21A or 0x1F22F or (>= 0x1F232 and <= 0x1F236) or (>= 0x1F238 and <= 0x1F23A) or 0x1F250 or 0x1F251;
    }

    /// <summary>Emoji skin-tone modifiers (drawn as part of the previous emoji in Chrome: a ligature of the emoji font).</summary>
    public static bool IsModifier(int cp) => cp is >= 0x1F3FB and <= 0x1F3FF;

    /// <summary>Chrome's effective size of an emoji-presentation emoji at font size <paramref name="s"/> (see the class summary).</summary>
    public static float EmojiSize(float s) => s <= 16 ? 1.25f * s : s < 24 ? s + (24 - s) / 2 : s;

    /// <summary>The advance (px) of an Apple Color Emoji glyph at font size <paramref name="s"/>.</summary>
    public static float Advance(float s) => MathF.Floor(EmojiSize(s) + 0.5f);

    /// <summary>How far below the baseline the bottom of an emoji bitmap of side <paramref name="side"/> (= E(s), device px)
    /// sits: E(s) − top(s), top = s up to 16 px, 0.875·s from 24 px, linear between (Chrome 157 / CoreText, measured on 🟥 from
    /// 10 to 48 px: 0.25·s at small sizes, 0.125·s at large). Chrome draws the bitmap round(E) px square at whole pixels, its
    /// bottom at the baseline + this rounded half down, its left at the pen rounded.</summary>
    public static float DropForSide(float side)
    {
        float s = side <= 20 ? side / 1.25f : side < 24 ? 2 * (side - 12) : side;
        float top = s <= 16 ? s : s >= 24 ? 0.875f * s : 16 + (s - 16) * 5 / 8;
        return side - top;
    }

    /// <summary>The size line metrics of the emoji face use (line-height: normal grows with it).</summary>
    public static float MetricsSize(FontFace face, float s) => ReferenceEquals(face, Emoji) ? EmojiSize(s) : s;
}

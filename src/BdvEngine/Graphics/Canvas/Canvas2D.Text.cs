using System.Globalization;
using System.Numerics;
using BdvEngine.CanvasRaster;
using StbTrueTypeSharp;

namespace BdvEngine;

/// <summary>Parsed CSS <c>font</c> shorthand.</summary>
internal sealed class FontSpec
{
    public bool Italic;
    public bool SmallCaps;
    public int Weight = 400;
    public double SizePx = 10;
    public List<string> Families = new() { "sans-serif" };
    public FontFace? Face;            // resolved primary face
    public bool SyntheticBold, SyntheticItalic;

    private static readonly Dictionary<string, double> SizeKeywords = new()
    {
        ["xx-small"] = 9,
        ["x-small"] = 10,
        ["small"] = 13,
        ["medium"] = 16,
        ["large"] = 18,
        ["x-large"] = 24,
        ["xx-large"] = 32,
        ["xxx-large"] = 48,
    };

    public static FontSpec? Parse(string font)
    {
        var tokens = Tokenize(font);
        if (tokens.Count < 2)
            return null;
        var f = new FontSpec();
        int i = 0;
        // style / variant / weight / stretch in any order
        for (; i < tokens.Count; i++)
        {
            var t = tokens[i].ToLowerInvariant();
            if (t == "normal")
                continue;
            if (t is "italic" or "oblique")
            {
                f.Italic = true;
                continue;
            }
            if (t == "small-caps")
            {
                f.SmallCaps = true;
                continue;
            }
            if (t == "bold")
            {
                f.Weight = 700;
                continue;
            }
            if (t == "bolder")
            {
                f.Weight = 700;
                continue;
            }
            if (t == "lighter")
            {
                f.Weight = 300;
                continue;
            }
            if (t is "ultra-condensed" or "extra-condensed" or "condensed" or "semi-condensed" or "semi-expanded" or "expanded" or "extra-expanded" or "ultra-expanded")
                continue;
            if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) && w >= 1 && w <= 1000 && !t.Contains('.'))
            {
                f.Weight = w;
                continue;
            }
            break;
        }
        if (i >= tokens.Count)
            return null;
        // size [/line-height]
        var sizeTok = tokens[i];
        int slash = sizeTok.IndexOf('/');
        string sz = slash >= 0 ? sizeTok[..slash] : sizeTok;
        if (!ParseSize(sz, out f.SizePx))
            return null;
        i++;
        if (slash < 0 && i < tokens.Count && tokens[i].StartsWith('/'))
        {
            if (tokens[i] == "/")
                i++;
            i++;
        }
        if (i >= tokens.Count)
            return null;
        // family list: rest of the string joined, split on commas
        string rest = string.Join(" ", tokens.Skip(i));
        f.Families = new List<string>();
        foreach (var part in SplitFamilies(rest))
        {
            var fam = part.Trim();
            if (fam.Length >= 2 && (fam[0] == '"' || fam[0] == '\''))
                fam = fam[1..^1];
            if (fam.Length > 0)
                f.Families.Add(fam);
        }
        return f.Families.Count == 0 ? null : f;
    }

    private static bool ParseSize(string s, out double px)
    {
        px = 0;
        s = s.ToLowerInvariant();
        if (SizeKeywords.TryGetValue(s, out px))
            return true;
        double mul;
        string num;
        if (s.EndsWith("px"))
        {
            num = s[..^2];
            mul = 1;
        }
        else if (s.EndsWith("pt"))
        {
            num = s[..^2];
            mul = 4.0 / 3;
        }
        else if (s.EndsWith("rem"))
        {
            num = s[..^3];
            mul = 16;
        }
        else if (s.EndsWith("em"))
        {
            num = s[..^2];
            mul = 10;
        }
        else if (s.EndsWith("%"))
        {
            num = s[..^1];
            mul = 0.1;
        }
        else if (s.EndsWith("pc"))
        {
            num = s[..^2];
            mul = 16;
        }
        else if (s.EndsWith("in"))
        {
            num = s[..^2];
            mul = 96;
        }
        else if (s.EndsWith("cm"))
        {
            num = s[..^2];
            mul = 96 / 2.54;
        }
        else if (s.EndsWith("mm"))
        {
            num = s[..^2];
            mul = 96 / 25.4;
        }
        else
            return false;
        if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0)
            return false;
        px = v * mul;
        return true;
    }

    private static List<string> Tokenize(string s)
    {
        var r = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                i++;
            if (i >= s.Length)
                break;
            int st = i;
            if (s[i] == '"' || s[i] == '\'')
            {
                char q = s[i++];
                while (i < s.Length && s[i] != q)
                    i++;
                i = Math.Min(s.Length, i + 1);
            }
            else
            while (i < s.Length && !char.IsWhiteSpace(s[i]))
                i++;
            r.Add(s[st..i]);
        }
        return r;
    }

    private static IEnumerable<string> SplitFamilies(string s)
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
            if (s[i] == '"' || s[i] == '\'')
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
}

public sealed partial class Canvas2D
{
    /// <summary>Generic CSS families → concrete families (Chrome's macOS defaults first, then common fallbacks).</summary>
    public static readonly Dictionary<string, string[]> GenericFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sans-serif"] = new[] { "Helvetica", "Arial", "Liberation Sans", "DejaVu Sans" },
        ["serif"] = new[] { "Times", "Times New Roman", "Liberation Serif", "DejaVu Serif" },
        ["monospace"] = new[] { "Courier", "Courier New", "Menlo", "Liberation Mono", "DejaVu Sans Mono" },
        ["cursive"] = new[] { "Apple Chancery", "Comic Sans MS" },
        ["fantasy"] = new[] { "Papyrus", "Impact" },
        ["system-ui"] = new[] { SystemUiFile, "SF Pro", "Helvetica Neue", "Segoe UI", "Arial" },
        ["-apple-system"] = new[] { SystemUiFile, "SF Pro", "Helvetica Neue", "Segoe UI", "Arial" },
        ["BlinkMacSystemFont"] = new[] { SystemUiFile, "SF Pro", "Helvetica Neue", "Segoe UI", "Arial" },
        ["ui-sans-serif"] = new[] { SystemUiFile, "SF Pro", "Helvetica Neue", "Arial" },
        ["ui-serif"] = new[] { "New York", "Times" },
        ["ui-monospace"] = new[] { "SF Mono", "Menlo", "Courier New" },
    };

    /// <summary>
    /// Glyph dilation per side as a fraction of the device font size. Chrome on macOS renders canvas text through
    /// CoreText with font smoothing, which thickens strokes by ≈0.52 % of the size per side (less below 12 px); the default reproduces
    /// that. Set to 0 for exact outlines (Chrome on Windows/Linux).
    /// </summary>
    public static double TextDilation = 0.0052;
    /// <summary>How much of the dilation goes upward instead of being split evenly (1 = CoreText: all of it).</summary>
    public static double TextSmoothingLift = 1.0;

    /// <summary>
    /// The smoothing growth of a glyph (device px, both sides together) at device font size <paramref name="devSize"/>:
    /// 2 × <see cref="TextDilation"/> × size (less below 12 px), measured against Chrome (SVG / HTML / canvas text alike) to
    /// stop growing at the 64 px value (≈ 0.67 px) and to fade out from 160 px — at 256 px and more Skia draws glyphs as
    /// paths, without CoreText.
    /// </summary>
    internal static double SmoothingDilation(double devSize)
    {
        double d = 2 * TextDilation * devSize * Math.Clamp((devSize - 6) / 6, 0.3, 1);
        d = Math.Min(d, 2 * TextDilation * 64);
        if (devSize > 160)
            d *= Math.Clamp((256 - devSize) / 96, 0, 1);
        return d;
    }

    public string font
    {
        get => _s.Font;
        set
        {
            if (value == null)
                return;
            var spec = FontSpec.Parse(value);
            if (spec == null)
                return;
            _s.Font = value.Trim();
            _s.FontParsed = spec;
        }
    }

    public string textAlign
    {
        get => _s.TextAlign; set
        {
            if (value is "start" or "end" or "left" or "right" or "center")
                _s.TextAlign = value;
        }
    }
    public string textBaseline
    {
        get => _s.TextBaseline; set
        {
            if (value is "top" or "hanging" or "middle" or "alphabetic" or "ideographic" or "bottom")
                _s.TextBaseline = value;
        }
    }
    public string direction
    {
        get => _s.Direction; set
        {
            if (value is "ltr" or "rtl" or "inherit")
                _s.Direction = value == "inherit" ? "ltr" : value;
        }
    }
    public string fontKerning
    {
        get => _s.FontKerning; set
        {
            if (value is "auto" or "normal" or "none")
                _s.FontKerning = value;
        }
    }
    public string letterSpacing
    {
        get => F(_s.LetterSpacing) + "px"; set
        {
            if (TryPx(value, out var v))
                _s.LetterSpacing = v;
        }
    }
    public string wordSpacing
    {
        get => F(_s.WordSpacing) + "px"; set
        {
            if (TryPx(value, out var v))
                _s.WordSpacing = v;
        }
    }

    private static bool TryPx(string s, out double v)
    {
        s = s.Trim();
        if (s.EndsWith("px"))
            s = s[..^2];
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }

    private static readonly Dictionary<string, FontFace?> _faceCache = new();

    /// <summary>Chrome on macOS draws <c>system-ui</c> / <c>-apple-system</c> / <c>BlinkMacSystemFont</c> with San Francisco,
    /// the system's variable font file (its family names are localised, so it is matched by file); the weight and the
    /// optical size select a variation instance (<see cref="VariationFace"/>).</summary>
    internal const string SystemUiFile = "file:/System/Library/Fonts/SFNS.ttf";

    /// <summary>A face loaded from a font file path ("file:" family candidates); italics use the "…Italic" sibling file.</summary>
    internal static FontFace? FaceFromFile(string path, bool italic)
    {
        if (italic)
        {
            var it = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? "", System.IO.Path.GetFileNameWithoutExtension(path) + "Italic" + System.IO.Path.GetExtension(path));
            if (File.Exists(it))
                path = it;
        }
        if (!File.Exists(path))
            return null;
        lock (_exactFaces)
        {
            string key = path + "#0";
            if (_exactFaces.TryGetValue(key, out var f))
                return f;
            try
            {
                f = new FontFace("system-ui", path, 0);
                _exactFaces[key] = f;
                return f;
            }
            catch { return null; }
        }
    }

    private FontSpec CurrentFont()
    {
        var spec = _s.FontParsed ??= FontSpec.Parse(_s.Font)!;
        if (spec.Face == null)
            ResolveFace(spec);
        return spec;
    }

    private static void ResolveFace(FontSpec spec)
    {
        FontFace? face = null;
        foreach (var fam in spec.Families)
        {
            // the page's own fonts first (@font-face, web fonts mapped to installed fallbacks): as the DOM resolves them
            if (WebHooks.PageFontForCanvas?.Invoke(fam, spec.Weight, spec.Italic, spec.SizePx) is { } web)
            {
                spec.Face = web.face;
                spec.SyntheticBold = web.synthBold;
                spec.SyntheticItalic = web.synthItalic;
                return;
            }
            var candidates = GenericFamilies.TryGetValue(fam, out var gen) ? gen : new[] { fam };
            foreach (var c in candidates)
            {
                string key = $"{c}|{spec.Weight}|{spec.Italic}";
                lock (_faceCache)
                {
                    if (!_faceCache.TryGetValue(key, out face))
                    {
                        face = c.StartsWith("file:", StringComparison.Ordinal) ? FaceFromFile(c[5..], spec.Italic)
                             : Fonts.Has(c) ? Fonts.Get(c, spec.Weight, spec.Italic) : FindExactFamily(c, spec.Weight, spec.Italic) ?? Fonts.FindFamily(c, spec.Weight, spec.Italic);
                        _faceCache[key] = face;
                    }
                }
                if (face != null)
                    break;
            }
            if (face != null)
                break;
        }
        face ??= Fonts.Default;
        // variable faces (San Francisco): the instance for the weight and the optical size (= font size, CoreText's auto
        // optical sizing) instead of a synthesised bold
        face = VariationFace.For(face, spec.Weight, spec.SizePx);
        spec.Face = face;
        spec.SyntheticBold = spec.Weight >= 600 && face.Weight < 600 && face.Weight < spec.Weight - 150;
        spec.SyntheticItalic = spec.Italic && !face.Italic;
    }

    // ── exact family lookup (CSS family names must match exactly: "Helvetica" ≠ "Helvetica Neue") ──

    private static List<string>? _fontFiles;
    private static readonly Dictionary<string, FontFace> _exactFaces = new();

    private static IEnumerable<string> FontDirs()
    {
        foreach (var s in Fonts.SearchPaths)
            yield return s;
        yield return Path.Combine(Directory.GetCurrentDirectory(), "assets", "fonts");
        yield return Path.Combine(AppContext.BaseDirectory, "assets", "fonts");
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return "/System/Library/Fonts";
        yield return "/System/Library/Fonts/Supplemental";
        yield return "/Library/Fonts";
        yield return Path.Combine(home, "Library", "Fonts");
        yield return "/usr/share/fonts";
        yield return "/usr/local/share/fonts";
        yield return Path.Combine(home, ".fonts");
        yield return Path.Combine(home, ".local", "share", "fonts");
        yield return "C:/Windows/Fonts";
    }

    private static List<string> FontFiles()
    {
        if (_fontFiles != null)
            return _fontFiles;
        var list = new List<string>();
        var seen = new HashSet<string>();
        foreach (var dir in FontDirs())
        {
            if (!Directory.Exists(dir))
                continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories);
            }
            catch { continue; }
            foreach (var f in files)
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is ".ttf" or ".otf" or ".ttc" && seen.Add(f))
                    list.Add(f);
            }
        }
        return _fontFiles = list;
    }

    private static unsafe FontFace? FindExactFamily(string family, int weight, bool italic)
    {
        string norm = FontNames.Normalize(family);
        if (norm.Length == 0)
            return null;
        string? bestFile = null;
        int bestIndex = -1, bestScore = int.MaxValue;
        foreach (var file in FontFiles())
        {
            string fn = FontNames.Normalize(Path.GetFileNameWithoutExtension(file));
            if (!fn.StartsWith(norm, StringComparison.Ordinal) && !norm.StartsWith(fn, StringComparison.Ordinal))
                continue;
            byte[] data;
            try
            {
                data = File.ReadAllBytes(file);
            }
            catch { continue; }
            int count;
            fixed (byte* p = data)
                count = Math.Max(1, StbTrueType.stbtt_GetNumberOfFonts(p));
            for (int i = 0; i < count && i < 64; i++)
            {
                string? fam, fam16, sub;
                fixed (byte* p = data)
                {
                    int off = StbTrueType.stbtt_GetFontOffsetForIndex(p, i);
                    if (off < 0)
                        continue;
                    var info = new StbTrueType.stbtt_fontinfo();
                    if (StbTrueType.stbtt_InitFont(info, p, off) == 0)
                        continue;
                    fam = FontFace.ReadName(info, 1);
                    fam16 = FontFace.ReadName(info, 16);
                    sub = FontFace.ReadName(info, 17) ?? FontFace.ReadName(info, 2) ?? "Regular";
                }
                bool match = (fam != null && FontNames.Normalize(fam) == norm) || (fam16 != null && FontNames.Normalize(fam16) == norm);
                if (!match)
                    continue;
                int w = FontNames.WeightOf(sub);
                bool it = FontNames.IsItalic(sub);
                int score = Math.Abs(w - weight) + (it != italic ? 1000 : 0)
                          + (sub.Contains("Condensed", StringComparison.OrdinalIgnoreCase) || sub.Contains("Narrow", StringComparison.OrdinalIgnoreCase) ? 300 : 0);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestFile = file;
                    bestIndex = i;
                }
            }
        }
        if (bestFile == null)
            return null;
        string key = bestFile + "#" + bestIndex;
        lock (_exactFaces)
        {
            if (_exactFaces.TryGetValue(key, out var cached))
                return cached;
            try
            {
                var face = new FontFace(family, bestFile, bestIndex);
                _exactFaces[key] = face;
                return face;
            }
            catch { return null; }
        }
    }

    // ── 'kern' table (Microsoft v0 and Apple v1 format-0 subtables; stb only reads the MS layout) ──

    private static readonly Dictionary<FontFace, Dictionary<int, short>?> _kernTables = new();

    private static Dictionary<int, short>? KernTable(FontFace face)
    {
        lock (_kernTables)
        {
            if (_kernTables.TryGetValue(face, out var t))
                return t;
            t = null;
            try
            {
                t = ParseKern(face.TtfData, face.FaceIndex);
            }
            catch { t = null; }
            _kernTables[face] = t;
            return t;
        }
    }

    private static int U16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int U32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

    private static Dictionary<int, short>? ParseKern(byte[]? data, int faceIndex)
    {
        if (data == null || data.Length < 12)
            return null;
        int fontStart = 0;
        if (data[0] == 't' && data[1] == 't' && data[2] == 'c' && data[3] == 'f')
        {
            int n = U32(data, 8);
            if (faceIndex >= n)
                return null;
            fontStart = U32(data, 12 + faceIndex * 4);
        }
        int numTables = U16(data, fontStart + 4);
        int kern = -1;
        for (int i = 0; i < numTables; i++)
        {
            int rec = fontStart + 12 + i * 16;
            if (data[rec] == 'k' && data[rec + 1] == 'e' && data[rec + 2] == 'r' && data[rec + 3] == 'n')
            {
                kern = U32(data, rec + 8);
                break;
            }
        }
        if (kern < 0)
            return null;
        var pairs = new Dictionary<int, short>();
        if (U16(data, kern) == 0)
        {
            int nTables = U16(data, kern + 2), o = kern + 4;
            for (int t = 0; t < nTables; t++)
            {
                int len = U16(data, o + 2), coverage = U16(data, o + 4);
                if ((coverage >> 8) == 0 && (coverage & 1) == 1)
                    ReadPairs(data, o + 6, pairs);
                o += len;
            }
        }
        else if (U32(data, kern) == 0x00010000)
        {
            int nTables = U32(data, kern + 4), o = kern + 8;
            for (int t = 0; t < nTables; t++)
            {
                int len = U32(data, o), coverage = U16(data, o + 4);
                if ((coverage & 0xFF) == 0 && (coverage & 0xE000) == 0)
                    ReadPairs(data, o + 8, pairs);
                o += len;
            }
        }
        return pairs.Count > 0 ? pairs : null;
    }

    private static void ReadPairs(byte[] d, int o, Dictionary<int, short> pairs)
    {
        int n = U16(d, o);
        o += 8;
        for (int i = 0; i < n; i++, o += 6)
        {
            int key = (U16(d, o) << 16) | U16(d, o + 2);
            pairs[key] = (short)U16(d, o + 4);
        }
    }

    private static unsafe float KernUnits(FontFace face, int g1, int g2)
    {
        if (face is VariationFace vface)
            return vface.KerningUnits(g1, g2);
        var t = KernTable(face);
        if (t != null)
            return t.TryGetValue((g1 << 16) | g2, out var v) ? v : 0;
        var info = Info(face);
        return info == null ? 0 : StbTrueType.stbtt_GetGlyphKernAdvance(info, g1, g2);   // [dom-text] font units (was × unitsPerEm)
    }

    // ── text layout ─────────────────────────────────────────────────────────────

    private struct PlacedGlyph
    {
        public FontFace Face; public int Glyph; public int Codepoint; public double X; public double Advance; public float EmojiSide;
    }

    private sealed class FaceMetrics
    {
        public float UnitsPerEm, Ascent, Descent, LineGap, TypoAscent, TypoDescent;
    }

    private static readonly Dictionary<FontFace, FaceMetrics> _metrics = new();

    private static unsafe FaceMetrics Metrics(FontFace face)
    {
        lock (_metrics)
        {
            if (_metrics.TryGetValue(face, out var m))
                return m;
            m = new FaceMetrics();
            var info = Info(face);
            if (info != null)
            {
                float scale1 = StbTrueType.stbtt_ScaleForMappingEmToPixels(info, 1);
                m.UnitsPerEm = 1f / scale1;
                int asc, desc, gap;
                StbTrueType.stbtt_GetFontVMetrics(info, &asc, &desc, &gap);
                m.Ascent = asc * scale1;
                m.Descent = -desc * scale1;
                m.LineGap = gap * scale1;
                int ta, td, tg;
                if (StbTrueType.stbtt_GetFontVMetricsOS2(info, &ta, &td, &tg) != 0 && ta - td > 0)
                {
                    float sum = ta - td;
                    m.TypoAscent = ta / sum;
                    m.TypoDescent = -td / sum;
                }
                else
                {
                    float s = m.Ascent + m.Descent;
                    m.TypoAscent = m.Ascent / s;
                    m.TypoDescent = m.Descent / s;
                }
            }
            else if (face is CoreTextFace cf)
            {
                m.UnitsPerEm = cf.UnitsPerEm;
                m.Ascent = cf.AscentUnits / cf.UnitsPerEm;
                m.Descent = cf.DescentUnits / cf.UnitsPerEm;
                m.LineGap = cf.LeadingUnits / cf.UnitsPerEm;
                float s = Math.Max(1e-3f, m.Ascent + m.Descent);
                m.TypoAscent = m.Ascent / s;
                m.TypoDescent = m.Descent / s;
            }
            else if (face is AtlasFontFace af)
            {
                m.UnitsPerEm = 1;
                m.Ascent = af.AscentEm;
                m.Descent = af.DescentEm;
                float s = Math.Max(1e-3f, m.Ascent + m.Descent);
                m.TypoAscent = m.Ascent / s;
                m.TypoDescent = m.Descent / s;
            }
            else
            {
                m.UnitsPerEm = 1;
                m.Ascent = 0.8f;
                m.Descent = 0.2f;
                m.TypoAscent = 0.8f;
                m.TypoDescent = 0.2f;
            }
            _metrics[face] = m;
            return m;
        }
    }

    /// <summary>The stb font of a face (a variable instance uses its base face's tables).</summary>
    internal static StbTrueType.stbtt_fontinfo? Info(FontFace face) => face is VariationFace v ? v.Base.TtfInfo : face.TtfInfo;

    private static unsafe int GlyphIndex(FontFace face, int cp)
    {
        if (face is CoreTextFace cf)
            return cf.GlyphOf(cp);
        var info = Info(face);
        if (info == null)
            return face.HasGlyph(cp) ? cp : 0;
        return StbTrueType.stbtt_FindGlyphIndex(info, cp);
    }

    private FontFace PickFace(FontFace primary, int cp, out int glyph)
    {
        if (primary.RangeFaces != null && primary.ForCodepoint(cp) is var rf && !ReferenceEquals(rf, primary))   // [wyrdmark-ui] @font-face unicode-range
        {
            glyph = GlyphIndex(rf, cp);
            if (glyph != 0)
                return rf;
        }
        glyph = GlyphIndex(primary, cp);
        if (glyph != 0 || cp == ' ')
            return primary;
        if (ChromeFallback(primary, cp, out int cg) is { } cf)
        {
            glyph = cg;
            return cf;
        }
        foreach (var fb in Fonts.Fallbacks)
        {
            int g = GlyphIndex(fb, cp);
            if (g != 0)
            {
                glyph = g;
                return fb;
            }
        }
        return primary;
    }

    [ThreadStatic] private static ShapeBuffer? _canvasShape;

    private unsafe List<PlacedGlyph> Layout(string text, FontSpec spec, out double width)
    {
        var list = new List<PlacedGlyph>(text.Length);
        double size = spec.SizePx;
        double x = 0;
        FontFace? prevFace = null;
        int prevGlyph = 0, prevCp = 0;
        bool kern = _s.FontKerning != "none";
        // [malleus-fonts] a face that shapes: runs of the characters it has go through its OpenType tables (ligatures,
        // contextual forms, GPOS / kern-table kerning) as Chrome's HarfBuzz does; the rest falls back character by character
        var shaper = spec.Face is { Shaping: true } sf && sf is not VariationFace ? OpenTypeLayout.For(sf) : null;
        if (shaper is { Active: false })
            shaper = null;
        for (int i = 0; i < text.Length; i++)
        {
            if (shaper != null)
            {
                var sb = _canvasShape ??= new ShapeBuffer();
                sb.Clear();
                int j = i;
                for (; j < text.Length; j++)
                {
                    int c = text[j], len = 1;
                    if (char.IsHighSurrogate(text[j]) && j + 1 < text.Length && char.IsLowSurrogate(text[j + 1]))
                    {
                        c = char.ConvertToUtf32(text[j], text[j + 1]);
                        len = 2;
                    }
                    if (c == '\t' || c == '\n' || c == '\r' || c == '\f')
                        c = ' ';
                    if (spec.Face!.RangeFaces != null && !ReferenceEquals(spec.Face.ForCodepoint(c), spec.Face))
                        break;   // [wyrdmark-ui] a unicode-range face draws it
                    if (c is 0xFE0E or 0xFE0F || Dom.Typography.ColorGlyphs.EmojiPresentation(c) || (j + len < text.Length && text[j + len] == '\uFE0F'))
                        break;   // [dom-text] colour emoji
                    // [perf-canvas] Chrome's canvas text goes through Blink's CachingWordShaper: words and the spaces between them
                    // are shaped one by one (a space is a word of its own), so no ligature or kerning pair reaches across a
                    // space — Inter's ('.', space) pair moved ". T" by 1.94 px at 63 px (Chrome 78.012, was 76.074)
                    if (c == ' ' && j > i)
                        break;
                    int gid = shaper.GlyphOf(c);
                    if (gid == 0 && c != ' ')
                        break;
                    sb.Add(gid, c, j);
                    j += len - 1;
                    if (c == ' ')
                    {
                        j++;
                        break;
                    }
                }
                if (sb.Count > 0)
                {
                    shaper.Shape(sb, ligatures: _s.LetterSpacing == 0, kerning: kern);
                    double unit = size / shaper.UnitsPerEm;
                    for (int n = 0; n < sb.Count; n++)
                    {
                        double sadv = sb.Advance[n] * unit;
                        int c = sb.Cp[n];
                        list.Add(new PlacedGlyph { Face = spec.Face!, Glyph = sb.Glyph[n], Codepoint = sb.LigComponents[n] > 1 ? -1 : c, X = x + sb.OffsetX[n] * unit, Advance = sadv });
                        x += sadv + _s.LetterSpacing * sb.LigComponents[n] + (c == ' ' ? _s.WordSpacing : 0);
                    }
                    prevFace = null;
                    prevGlyph = 0;
                    i = j - 1;
                    continue;
                }
            }
            int cp = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }
            if (cp == '\t' || cp == '\n' || cp == '\r' || cp == '\f')
                cp = ' ';   // canvas replaces whitespace with spaces
            // [dom-text] variation selectors are invisible; so are a skin tone / ZWJ after an emoji (drawn as the emoji alone)
            if (cp is 0xFE0E or 0xFE0F || (list.Count > 0 && list[^1].EmojiSide > 0 && (cp == 0x200D || Dom.Typography.ColorGlyphs.IsModifier(cp))))
            {
                prevFace = null;
                continue;
            }
            var face = PickFace(spec.Face!, cp, out int glyph);
            if (glyph != 0 && !ReferenceEquals(face, spec.Face) && face is not VariationFace && face.TtfInfo != null
                && !face.Path.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase))
                face = VariationFace.For(face, spec.Weight, size);   // [dom-text] (as in DOM text)
            // [dom-text] colour emoji as in DOM text (TextShaper.ShapeCore): emoji presentation (or VS16) → the emoji font; otherwise
            // only when no font has the character; sized like Chrome (ColorGlyphs.Advance / EmojiSize)
            {
                int nx = i + 1;
                bool emoPres = Dom.Typography.ColorGlyphs.EmojiPresentation(cp) || (nx < text.Length && text[nx] == '\uFE0F');
                if (nx < text.Length && text[nx] == '\uFE0E')
                    emoPres = false;
                if ((emoPres || glyph == 0 || ReferenceEquals(face, Dom.Typography.ColorGlyphs.Emoji)) && cp != ' ' && Dom.Typography.ColorGlyphs.Emoji is { } ef && GlyphIndex(ef, cp) is var eg && eg != 0)
                {
                    double eadv = Dom.Typography.ColorGlyphs.Advance((float)size);
                    int cstart = cp >= 0x10000 ? i - 1 : i;
                    int send = Dom.Typography.ColorGlyphs.Sequence(ef, text, cstart, out int sg);   // skin tone / ZWJ / flag / keycap glyph
                    if (sg != 0)
                    {
                        eg = sg;
                        i = send - 1;
                    }
                    list.Add(new PlacedGlyph { Face = ef, Glyph = eg, Codepoint = cp, X = x, Advance = eadv, EmojiSide = Dom.Typography.ColorGlyphs.EmojiSize((float)size) });
                    x += eadv + _s.LetterSpacing;
                    prevFace = null;
                    prevGlyph = 0;
                    continue;
                }
            }
            double adv;
            var info = Info(face);
            if (info != null)
            {
                int a, lsb;
                StbTrueType.stbtt_GetGlyphHMetrics(info, glyph, &a, &lsb);
                adv = (face is VariationFace vf ? vf.AdvanceUnits(glyph) : a) / Metrics(face).UnitsPerEm * size;
                if (kern && prevFace == face && prevGlyph != 0 && glyph != 0 && cp != ' ' && prevCp != ' ')   // [perf-canvas] not across a space (word shaping)
                    x += KernUnits(face, prevGlyph, glyph) / Metrics(face).UnitsPerEm * size;
            }
            else if (face is CoreTextFace cface)
                adv = cface.AdvanceUnits(glyph) / cface.UnitsPerEm * size;
            else if (face is AtlasFontFace af)
            {
                float em = af.AdvanceEm(cp);
                adv = (float.IsNaN(em) ? 0.5f : em) * size;
                if (kern && prevFace == face)
                    x += af.KerningEm(prevGlyph, cp) * size;
                glyph = cp;
            }
            else
                adv = size * 0.5;
            list.Add(new PlacedGlyph { Face = face, Glyph = glyph, Codepoint = cp, X = x, Advance = adv });
            x += adv + _s.LetterSpacing + (cp == ' ' ? _s.WordSpacing : 0);
            prevFace = face;
            prevGlyph = glyph;
            prevCp = cp;
        }
        width = x;
        return list;
    }

    /// <summary>Blink's font ascent/descent: rounded to whole pixels; on macOS Times, Helvetica and Courier get 15 % of
    /// the line height added to the ascent (SimpleFontData::PlatformInit).</summary>
    private static (double ascent, double descent) BlinkAscentDescent(FontSpec spec)
    {
        var m = Metrics(spec.Face!);
        double size = spec.SizePx;
        double a = Math.Floor(m.Ascent * size + 0.5), d = Math.Floor(m.Descent * size + 0.5);
        string fam = spec.Face!.Family;
        if (fam is "Times" or "Helvetica" or "Courier")
            a += Math.Floor((a + d) * 0.15 + 0.5);
        return (a, d);
    }

    /// <summary>Distance from the alphabetic baseline up to the requested textBaseline (Chrome's GetFontBaseline).</summary>
    private double BaselineOffset(FontSpec spec)
    {
        var m = Metrics(spec.Face!);
        double size = spec.SizePx;
        return _s.TextBaseline switch
        {
            "top" => m.TypoAscent * size,
            "hanging" => BlinkAscentDescent(spec).ascent * 0.8,
            "middle" => (m.TypoAscent - m.TypoDescent) * size / 2,
            "ideographic" => -BlinkAscentDescent(spec).descent,
            "bottom" => -m.TypoDescent * size,
            _ => 0,
        };
    }

    private double AlignOffset(double width)
    {
        bool rtl = _s.Direction == "rtl";
        return _s.TextAlign switch
        {
            "center" => -width / 2,
            "right" => -width,
            "end" => rtl ? 0 : -width,
            "start" => rtl ? -width : 0,
            _ => 0,
        };
    }

    /// <summary>Glyph outline (font units → px, y down) appended to <paramref name="dst"/> mapped by <paramref name="m"/>.</summary>
    internal static unsafe bool GlyphPath(FontFace face, int glyph, double size, double originX, double originY, in Affine m, bool italic, PathData dst)   // [malleus-fonts] internal: the UI glyph cache rasterises through it
    {
        if (face is VariationFace vface)
            return VariedGlyphPath(vface, glyph, size, originX, originY, m, italic, dst);
        if (face is CoreTextFace cface)
            return glyph != 0 && cface.AppendPath(glyph, size, originX, originY, m, italic, dst);
        var info = face.TtfInfo;
        if (info == null || glyph == 0)
            return false;
        StbTrueType.stbtt_vertex* verts = null;
        int n = StbTrueType.stbtt_GetGlyphShape(info, glyph, &verts);
        if (n <= 0 || verts == null)
            return false;
        float s = (float)(size / Metrics(face).UnitsPerEm);
        float skew = italic ? -0.25f : 0;   // Skia fake italic (SK_ScalarSkewX)
        var mm = m;
        Vector2 P(short x, short y)
        {
            float px = x * s, py = -y * s;
            px += skew * py;
            return mm.MapF(new Vector2((float)(originX + px), (float)(originY + py)));
        }
        bool open = false;
        for (int i = 0; i < n; i++)
        {
            var v = verts[i];
            switch (v.type)
            {
                case 1:
                    if (open)
                        dst.Close();
                    dst.MoveTo(P(v.x, v.y));
                    open = true;
                    break;          // vmove
                case 2:
                    dst.LineTo(P(v.x, v.y));
                    break;                                                // vline
                case 3:
                    dst.QuadTo(P(v.cx, v.cy), P(v.x, v.y));
                    break;                                 // vcurve
                case 4:
                    dst.CubicTo(P(v.cx, v.cy), P(v.cx1, v.cy1), P(v.x, v.y));
                    break;               // vcubic
            }
        }
        if (open)
            dst.Close();
        StbTrueType.stbtt_FreeShape(info, verts);
        return true;
    }

    [ThreadStatic] private static List<Vector2>? _vPts;
    [ThreadStatic] private static List<bool>? _vOn;
    [ThreadStatic] private static List<int>? _vEnds;

    /// <summary>Outline of a variable-font instance glyph (TrueType quadratic contours → path, implied on-curve points).</summary>
    private static bool VariedGlyphPath(VariationFace face, int glyph, double size, double originX, double originY, in Affine m, bool italic, PathData dst)
    {
        if (glyph == 0)
            return false;
        var pts = _vPts ??= new();
        var on = _vOn ??= new();
        var ends = _vEnds ??= new();
        if (!face.Var.Outline(glyph, face.Coords, pts, on, ends, out _))
            return false;
        float s = (float)(size / Metrics(face).UnitsPerEm);
        float skew = italic ? -0.25f : 0;
        var mm = m;
        Vector2 P(Vector2 v)
        {
            float px = v.X * s, py = -v.Y * s;
            px += skew * py;
            return mm.MapF(new Vector2((float)(originX + px), (float)(originY + py)));
        }
        int start = 0;
        foreach (int end in ends)
        {
            int n = end - start + 1;
            if (n < 2)
            {
                start = end + 1;
                continue;
            }
            // start at an on-curve point (or the midpoint of the first two off-curve points)
            int first = -1;
            for (int i = 0; i < n; i++)
            if (on[start + i])
            {
                first = i;
                break;
            }
            Vector2 startPt = first >= 0 ? pts[start + first] : (pts[start] + pts[start + 1]) * 0.5f;
            int i0 = first >= 0 ? first : 0;
            dst.MoveTo(P(startPt));
            Vector2? ctrl = null;
            for (int k = 1; k <= n; k++)
            {
                int idx = start + (i0 + k) % n;
                var pt = pts[idx];
                if (on[idx])
                {
                    if (ctrl is { } c)
                    {
                        dst.QuadTo(P(c), P(pt));
                        ctrl = null;
                    }
                    else
                        dst.LineTo(P(pt));
                }
                else
                {
                    if (ctrl is { } c)
                    {
                        var mid = (c + pt) * 0.5f;
                        dst.QuadTo(P(c), P(mid));
                    }
                    ctrl = pt;
                }
            }
            if (ctrl is { } cl)
                dst.QuadTo(P(cl), P(startPt));
            dst.Close();
            start = end + 1;
        }
        return true;
    }

    /// <summary>Bounding box (font units, y up) of a variable-instance glyph.</summary>
    internal static bool VariedGlyphBox(VariationFace face, int glyph, out float x0, out float y0, out float x1, out float y1)
    {
        x0 = y0 = float.MaxValue;
        x1 = y1 = float.MinValue;
        var pts = _vPts ??= new();
        var on = _vOn ??= new();
        var ends = _vEnds ??= new();
        if (glyph == 0 || !face.Var.Outline(glyph, face.Coords, pts, on, ends, out _) || pts.Count == 0)
            return false;
        foreach (var p in pts)
        {
            x0 = MathF.Min(x0, p.X);
            y0 = MathF.Min(y0, p.Y);
            x1 = MathF.Max(x1, p.X);
            y1 = MathF.Max(y1, p.Y);
        }
        return true;
    }

    // ── fillText / strokeText / measureText ─────────────────────────────────────

    public void fillText(string text, double x, double y) => DrawText(text, x, y, null, stroke: false);
    public void fillText(string text, double x, double y, double maxWidth) => DrawText(text, x, y, maxWidth, stroke: false);
    public void strokeText(string text, double x, double y) => DrawText(text, x, y, null, stroke: true);
    public void strokeText(string text, double x, double y, double maxWidth) => DrawText(text, x, y, maxWidth, stroke: true);

    /// <summary>[malleus-church] Text from any thread: the face / metrics / kerning / glyph caches behind canvas text are
    /// process-wide, so <c>fillText</c> / <c>strokeText</c> / <c>measureText</c> serialise on this lock — canvases can be
    /// painted on worker threads (games paint their textures in parallel at load) while the main thread paints icons.</summary>
    public static readonly object TextSync = new();

    private void DrawText(string text, double x, double y, double? maxWidth, bool stroke)
    {
        lock (TextSync)
            DrawTextLocked(text, x, y, maxWidth, stroke);
    }

    private void DrawTextLocked(string text, double x, double y, double? maxWidth, bool stroke)
    {
        if (string.IsNullOrEmpty(text) || !double.IsFinite(x) || !double.IsFinite(y) || !CtmInvertible)
            return;
        if (maxWidth is { } mw && (!double.IsFinite(mw) || mw <= 0))
            return;
        var spec = CurrentFont();
        var glyphs = Layout(text, spec, out double width);
        double sx = 1;
        if (maxWidth is { } max && width > max)
            sx = max / width;
        double ox = x + AlignOffset(width * sx);
        double baseY = y + BaselineOffset(spec);
        var ctm = _s.Dev;
        bool axisAligned = ctm.IsScaleTranslate;
        // Each glyph is its own mask blit in Chrome (overlaps blend twice): one path per glyph.
        // [wyrdmark-perf-ui] the lists and the glyphs' paths are the canvas's own, reset per call (a HUD canvas redrawn every frame
        // allocated a path, an outline and a merged path per glyph per call)
        var glyphPaths = _glyphPaths;
        glyphPaths.Clear();
        var atlasGlyphs = _atlasGlyphs;
        atlasGlyphs.Clear();
        List<(PlacedGlyph g, double x)>? emojiGlyphs = null;
        int pooled = 0;
        double size = spec.SizePx;
        // CoreText's font smoothing grows glyphs upward: the dilated outline sits TextDilation·size higher than a
        // symmetric dilation would put it (measured: stem bottoms land exactly on the baseline in Chrome)
        double devSize0 = size * Math.Sqrt(Math.Abs(ctm.Det));
        double smoothLift = stroke ? 0 : SmoothingDilation(devSize0) / 2 * TextSmoothingLift;
        foreach (var g in glyphs)
        {
            double gx = ox + g.X * sx;
            var gm = ctm.Multiply(new Affine(sx, 0, 0, 1, 0, 0));
            // Skia positions axis-aligned glyphs at ¼-px x and whole-px y in device space
            double devX, devY;
            (devX, devY) = ctm.Map(gx, baseY);
            if (axisAligned)
            {
                devX = Math.Floor(devX * 4 + 0.5) / 4;
                devY = Math.Floor(devY + 0.5);
            }
            var lin = new Affine(gm.A, gm.B, gm.C, gm.D, devX, devY - smoothLift);
            if (g.EmojiSide > 0)
            {
                (emojiGlyphs ??= new()).Add((g, gx));
                continue;
            }   // [dom-text] colour emoji: bitmaps, drawn below
            if (Info(g.Face) == null)
            {
                atlasGlyphs.Add((g, gx, baseY));
                continue;
            }
            PathData p;
            if (!FastPaths)
                p = new PathData();
            else
            {
                if (pooled == _glyphPool.Count)
                    _glyphPool.Add(new PathData());
                p = _glyphPool[pooled];
                p.Reset();
            }
            if (!GlyphPath(g.Face, g.Glyph, size, 0, 0, lin, spec.SyntheticItalic, p) || p.IsEmpty)
                continue;
            glyphPaths.Add(p);
            if (FastPaths)
                pooled++;
        }
        if (emojiGlyphs != null && !stroke)
            DrawEmoji(emojiGlyphs, sx, baseY);
        if (glyphPaths.Count == 0 && atlasGlyphs.Count == 0)
            return;
        if (!stroke)
        {
            double devSize = size * Math.Sqrt(Math.Abs(ctm.Det));
            float dilate = (float)SmoothingDilation(devSize);
            bool bold = spec.SyntheticBold || dilate > 0;
            float boldOutset = (float)((spec.SyntheticBold ? devSize * BoldRatio(devSize) : 0) + dilate);
            // Chrome's text contrast: coverage remapped by the luminance of the fill colour (shaders count as mid grey)
            var fill = _s.Fill;
            var lut = TextGamma.Lut(fill.IsColor ? TextGamma.Level(fill.Color.R, fill.Color.G, fill.Color.B) : 1);
            Draw((b0, scan, oxx, oyy) =>
            {
                Blitter b = lut != null ? _lutBlitter.Set(b0, lut) : b0;
                var tmp = FastPaths ? _textTmp : new PathData();
                foreach (var p in glyphPaths)
                {
                    var dp = Translated(p, tmp, oxx, oyy);
                    if (bold)
                    {
                        var outline = FastPaths ? _textOutline : new PathData();
                        outline.Reset();
                        _stroker.Stroke(dp, outline, boldOutset, LineCapKind.Butt, LineJoinKind.Miter, 4, 1);
                        var both = FastPaths ? _textBoth : new PathData();
                        both.CopyFrom(dp);
                        both.AddPath(outline, Affine.Identity);
                        scan.FillPathText(both, b);
                    }
                    else
                        scan.FillPathText(dp, b);
                }
                foreach (var (g, gx, gy) in atlasGlyphs)
                    DrawAtlasGlyph(g, gx, gy, size, sx, b, oxx, oyy);
            }, _s.Fill);
        }
        else
        {
            var inv = ctm.Invert();
            foreach (var p in glyphPaths)
            {
                // strokeText: glyph outlines back to user space, stroked like any path
                p.Transform(inv);
                StrokeUser(p);
            }
            // atlas faces (Chrome glyph rasters: no outlines): the stroke is the coverage dilated by half the line width
            // (a round-join stroke centred on the outline, as Skia strokes text)
            if (atlasGlyphs.Count > 0 && _s.LineWidth > 0)
                Draw((b, scan, oxx, oyy) => { foreach (var (g, gx, gy) in atlasGlyphs) DrawAtlasGlyph(g, gx, gy, size, sx, b, oxx, oyy, _s.LineWidth / 2); }, _s.Stroke);
        }
    }

    /// <summary>[dom-text] Colour emoji of a fillText: each glyph's sbix bitmap (the strike that fits the device size) drawn as an
    /// image, smoothed, at the glyph's side, its bottom <see cref="Dom.Typography.ColorGlyphs.DropForSide"/> below the baseline
    /// (as in DOM text). Colour comes from the bitmap; the fill's alpha and globalAlpha scale it (Skia's paint alpha).
    /// strokeText draws no colour glyph (Chrome strokes their empty outlines).</summary>
    private void DrawEmoji(List<(PlacedGlyph g, double x)> glyphs, double sx, double baseY)
    {
        double alpha0 = _s.GlobalAlpha;
        bool smooth = _s.Smoothing;
        string q = _s.SmoothingQuality;
        try
        {
            if (_s.Fill.IsColor)
                _s.GlobalAlpha = alpha0 * _s.Fill.Color.A;
            _s.Smoothing = true;
            _s.SmoothingQuality = "high";
            double scale = Math.Sqrt(Math.Abs(_s.Dev.Det));
            var ctm = _s.Dev;
            bool snap = ctm.IsScaleTranslate && sx == 1 && Math.Abs(ctm.A - ctm.D) < 1e-9 && ctm.A > 0;
            foreach (var (g, gx) in glyphs)
            {
                double side = g.EmojiSide;
                var bm = Dom.Typography.ColorGlyphs.Bitmap(g.Face, g.Glyph, (float)(side * scale));
                if (bm is not { } b)
                    continue;
                double drop = Dom.Typography.ColorGlyphs.DropForSide((float)(side * scale)) / scale;
                if (snap)
                {
                    // Chrome: the bitmap at whole device pixels — round(E) square, bottom at the baseline + the drop rounded half down
                    var (dx, dy) = ctm.Map(gx, baseY);
                    double dside = Math.Floor(side * scale + 0.5);
                    double left = Math.Round(dx), bottom = Math.Floor(dy + 0.5) + Math.Ceiling(drop * scale - 0.5);
                    var inv = ctm.Invert();
                    var (ux, uy) = inv.Map(left, bottom - dside);
                    drawImage(b.cv, 0, 0, b.cv.Width, b.cv.Height, ux, uy, dside / scale, dside / scale);
                }
                else
                    drawImage(b.cv, 0, 0, b.cv.Width, b.cv.Height, gx, baseY + drop - side, side * sx, side);
            }
        }
        finally { _s.GlobalAlpha = alpha0; _s.Smoothing = smooth; _s.SmoothingQuality = q; }
    }

    private readonly LutBlitter _lutBlitter = new();
    private readonly List<PathData> _glyphPaths = new(), _glyphPool = new();
    private readonly List<(PlacedGlyph g, double ox, double oy)> _atlasGlyphs = new();
    private readonly PathData _textTmp = new(), _textOutline = new(), _textBoth = new();

    internal static double BoldRatio(double size)   // [malleus-fonts] internal
    {
        // Skia: kStdFakeBoldInterpKeys {9, 36} → values {1/24, 1/32}
        if (size <= 9)
            return 1.0 / 24;
        if (size >= 36)
            return 1.0 / 32;
        double t = (size - 9) / 27;
        return 1.0 / 24 + t * (1.0 / 32 - 1.0 / 24);
    }

    /// <summary>Atlas (pre-rendered) faces: sample the glyph bitmap / distance field into coverage.</summary>
    private void DrawAtlasGlyph(PlacedGlyph g, double gx, double gy, double size, double sx, Blitter b, float ox, float oy, double dilateUser = 0)
    {
        if (dilateUser > 0)
        {
            DrawAtlasGlyphDilated(g, gx, gy, size, sx, b, ox, oy, dilateUser);
            return;
        }
        if (g.Face is not AtlasFontFace af)
            return;
        var ctm = _s.Dev;
        double devScale = Math.Sqrt(Math.Abs(ctm.Det));
        var s = af.SizeFor((float)(size * devScale));
        if (s == null || !s.TryGetGlyph(g.Codepoint, out var r) || r.W == 0 || r.H == 0 || r.Page >= s.Pages.Count)
            return;
        var page = s.Pages[r.Page];
        var rgba = page.Rgba;
        int pw = page.Width;
        double k = size / s.EmPx;
        // glyph rect in user space
        double ux0 = gx + r.OffsetX * k * sx, uy0 = gy + r.OffsetY * k, uw = r.W * k * sx, uh = r.H * k;
        var (dx0, dy0) = ctm.Map(ux0, uy0);
        var (dx1, dy1) = ctm.Map(ux0 + uw, uy0 + uh);
        int x0 = (int)Math.Floor(Math.Min(dx0, dx1) + ox), x1 = (int)Math.Ceiling(Math.Max(dx0, dx1) + ox);
        int y0 = (int)Math.Floor(Math.Min(dy0, dy1) + oy), y1 = (int)Math.Ceiling(Math.Max(dy0, dy1) + oy);
        if (x1 <= x0 || y1 <= y0)
            return;
        var inv = ctm.Invert();
        var row = new byte[x1 - x0];
        bool sdf = af.Encoding != GlyphEncoding.Coverage;
        float range = s.DistanceRange > 0 ? s.DistanceRange : 4;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                var (ux, uy) = inv.Map(x + 0.5 - ox, y + 0.5 - oy);
                double ax = (ux - ux0) / (k * sx) + r.X, ay = (uy - uy0) / k + r.Y;
                // bilinear sample of the atlas
                double fx = ax - 0.5, fy = ay - 0.5;
                int ix = (int)Math.Floor(fx), iy = (int)Math.Floor(fy);
                double tx = fx - ix, ty = fy - iy;
                double v = 0;
                for (int q = 0; q < 4; q++)
                {
                    int px = ix + (q & 1), py = iy + (q >> 1);
                    double w = ((q & 1) == 1 ? tx : 1 - tx) * ((q >> 1) == 1 ? ty : 1 - ty);
                    if (px < r.X || py < r.Y || px >= r.X + r.W || py >= r.Y + r.H)
                        continue;
                    int idx = (py * pw + px) * 4;
                    double sample = af.Encoding switch
                    {
                        GlyphEncoding.Msdf => Median(rgba[idx], rgba[idx + 1], rgba[idx + 2]),
                        GlyphEncoding.Sdf => rgba[idx],
                        _ => rgba[idx + 3],
                    };
                    v += sample * w;
                }
                double cov = sdf ? Math.Clamp((v / 255 - 0.5) * range / k * devScale + 0.5, 0, 1) : v / 255;
                row[x - x0] = (byte)(int)(cov * 255 + 0.5);
            }
            // [malleus-hud] clipped to the target (rows below the canvas threw) and to the rect clip the scan honours for paths
            int cx0 = Math.Max(Math.Max(0, _scan.ClipL), x0), cx1 = Math.Min(Math.Min(_scan.Width + (int)ox * 2, _scan.ClipR), x1);
            if (y >= Math.Max(0, _scan.ClipT) && y < Math.Min(_scan.Height + (int)oy * 2, _scan.ClipB) && cx1 > cx0)
                b.BlitAntiRow(y, cx0, cx1 - cx0, row.AsSpan(cx0 - x0, cx1 - cx0));
        }
    }

    /// <summary>[stroke] An atlas glyph's coverage grown by <paramref name="dilateUser"/> (user units): per device pixel the
    /// maximum of the bilinear coverage over a disc of that radius (soft-edged by distance) — strokeText's outline for faces
    /// that have only rasters.</summary>
    private void DrawAtlasGlyphDilated(PlacedGlyph g, double gx, double gy, double size, double sx, Blitter b, float ox, float oy, double dilateUser)
    {
        if (g.Face is not AtlasFontFace af || af.Encoding != GlyphEncoding.Coverage)
            return;
        var ctm = _s.Dev;
        double devScale = Math.Sqrt(Math.Abs(ctm.Det));
        var s = af.SizeFor((float)(size * devScale));
        if (s == null || !s.TryGetGlyph(g.Codepoint, out var r) || r.W == 0 || r.H == 0 || r.Page >= s.Pages.Count)
            return;
        var page = s.Pages[r.Page];
        var rgba = page.Rgba;
        int pw = page.Width;
        double k = size / s.EmPx;
        double rd = dilateUser * devScale;                 // device px
        double ux0 = gx + r.OffsetX * k * sx, uy0 = gy + r.OffsetY * k, uw = r.W * k * sx, uh = r.H * k;
        var (dx0, dy0) = ctm.Map(ux0, uy0);
        var (dx1, dy1) = ctm.Map(ux0 + uw, uy0 + uh);
        int x0 = (int)Math.Floor(Math.Min(dx0, dx1) + ox - rd - 1), x1 = (int)Math.Ceiling(Math.Max(dx0, dx1) + ox + rd + 1);
        int y0 = (int)Math.Floor(Math.Min(dy0, dy1) + oy - rd - 1), y1 = (int)Math.Ceiling(Math.Max(dy0, dy1) + oy + rd + 1);
        if (x1 <= x0 || y1 <= y0)
            return;
        // device-px coverage of the glyph (bilinear), then a disc max filter
        int W = x1 - x0, H = y1 - y0;
        var cov = new float[W * H];
        var inv = ctm.Invert();
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var (ux, uy) = inv.Map(x0 + x + 0.5 - ox, y0 + y + 0.5 - oy);
                double fx = (ux - ux0) / (k * sx) + r.X - 0.5, fy = (uy - uy0) / k + r.Y - 0.5;
                int ix = (int)Math.Floor(fx), iy = (int)Math.Floor(fy);
                double tx = fx - ix, ty = fy - iy, v = 0;
                for (int q = 0; q < 4; q++)
                {
                    int px = ix + (q & 1), py = iy + (q >> 1);
                    if (px < r.X || py < r.Y || px >= r.X + r.W || py >= r.Y + r.H)
                        continue;
                    v += rgba[(py * pw + px) * 4 + 3] * ((q & 1) == 1 ? tx : 1 - tx) * ((q >> 1) == 1 ? ty : 1 - ty);
                }
                cov[y * W + x] = (float)(v / 255);
            }
        int R = (int)Math.Ceiling(rd + 0.5);
        var offs = new List<(int dx, int dy, float w)>();
        for (int dy = -R; dy <= R; dy++)
            for (int dx = -R; dx <= R; dx++)
            {
                double d = Math.Sqrt(dx * dx + dy * dy);
                float w = (float)Math.Clamp(rd + 0.5 - d, 0, 1);
                if (w > 0)
                    offs.Add((dx, dy, w));
            }
        var row = new byte[W];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                float m = 0;
                foreach (var (dx, dy, w) in offs)
                {
                    int xx = x + dx, yy = y + dy;
                    if ((uint)xx >= (uint)W || (uint)yy >= (uint)H)
                        continue;
                    float c = cov[yy * W + xx] * w;
                    if (c > m)
                    {
                        m = c;
                        if (m >= 1)
                            break;
                    }
                }
                row[x] = (byte)(int)(m * 255 + 0.5f);
            }
            int yy0 = y0 + y;
            int cx0 = Math.Max(Math.Max(0, _scan.ClipL), x0), cx1 = Math.Min(Math.Min(_scan.Width + (int)ox * 2, _scan.ClipR), x1);   // [malleus-hud] as above
            if (yy0 >= Math.Max(0, _scan.ClipT) && yy0 < Math.Min(_scan.Height + (int)oy * 2, _scan.ClipB) && cx1 > cx0)
                b.BlitAntiRow(yy0, cx0, cx1 - cx0, row.AsSpan(cx0 - x0, cx1 - cx0));
        }
    }

    private static double Median(double a, double b, double c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    /// <summary>JS <c>measureText</c>.</summary>
    public TextMetrics measureText(string text)
    {
        lock (TextSync)
            return MeasureTextLocked(text);   // [malleus-church] thread-safe canvas text
    }

    private unsafe TextMetrics MeasureTextLocked(string text)
    {
        var spec = CurrentFont();
        var glyphs = Layout(text ?? "", spec, out double width);
        var m = Metrics(spec.Face!);
        double size = spec.SizePx;
        double baseline = BaselineOffset(spec);
        double align = AlignOffset(width);
        double l = double.MaxValue, r = double.MinValue, top = double.MaxValue, bottom = double.MinValue;
        foreach (var g in glyphs)
        {
            var info = Info(g.Face);
            if (info == null && g.Face is not CoreTextFace || g.Glyph == 0)
                continue;
            float x0, y0, x1, y1;
            if (g.Face is VariationFace gv)
            {
                if (!VariedGlyphBox(gv, g.Glyph, out x0, out y0, out x1, out y1))
                    continue;
            }
            else if (g.Face is CoreTextFace gc)
            {
                if (!gc.Box(g.Glyph, out x0, out y0, out x1, out y1))
                    continue;
            }
            else
            {
                int ix0, iy0, ix1, iy1;
                if (StbTrueType.stbtt_GetGlyphBox(info, g.Glyph, &ix0, &iy0, &ix1, &iy1) == 0)
                    continue;
                x0 = ix0;
                y0 = iy0;
                x1 = ix1;
                y1 = iy1;
            }
            double s = size / Metrics(g.Face).UnitsPerEm;
            l = Math.Min(l, g.X + x0 * s);
            r = Math.Max(r, g.X + x1 * s);
            top = Math.Min(top, -y1 * s);
            bottom = Math.Max(bottom, -y0 * s);
        }
        if (l == double.MaxValue)
        {
            l = r = 0;
            top = bottom = 0;
        }
        return new TextMetrics
        {
            width = width,
            actualBoundingBoxLeft = -(l + align),
            actualBoundingBoxRight = r + align,
            actualBoundingBoxAscent = -top + baseline,
            actualBoundingBoxDescent = bottom - baseline,
            fontBoundingBoxAscent = BlinkAscentDescent(spec).ascent + baseline,
            fontBoundingBoxDescent = BlinkAscentDescent(spec).descent - baseline,
            emHeightAscent = m.TypoAscent * size + baseline,
            emHeightDescent = m.TypoDescent * size - baseline,
            hangingBaseline = BlinkAscentDescent(spec).ascent * 0.8 + baseline,
            alphabeticBaseline = baseline,
            ideographicBaseline = -BlinkAscentDescent(spec).descent + baseline,
        };
    }
}

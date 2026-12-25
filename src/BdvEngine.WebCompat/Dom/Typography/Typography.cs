namespace BdvEngine.Dom.Typography;

/// <summary>A resolved font at a size: face, synthesis flags and Blink's rounded metrics.</summary>
internal sealed class FontInfo
{
    public FontFace Face = null!;
    public bool SynthBold, SynthItalic;
    public float Size;
    /// <summary>Blink's rounded ascent / descent / line gap (px).</summary>
    public float Ascent, Descent, LineGap;
    public float XHeight;
    public float SpaceAdvance;
    /// <summary>line-height: normal.</summary>
    public float NormalLineHeight => Ascent + Descent + LineGap;
    /// <summary>[dom-text] The family list resolved in order (Blink's FontFallbackList): a character is drawn by the first family
    /// that has it (an @font-face family through the faces whose unicode-range covers it), then by the system fallback.</summary>
    internal FontRegistry.ChainLink[] Chain = Array.Empty<FontRegistry.ChainLink>();
}

/// <summary>Font resolution for the DOM: CSS family lists, aliases for web fonts that are not installed, @font-face
/// sources (<c>local()</c>, and <c>url()</c> files: WOFF2, WOFF, TrueType / OpenType — decoded by <see cref="WebFontFile"/>,
/// resolved against their stylesheet), <c>unicode-range</c> segmented faces, CSS Fonts 4 weight / style matching and
/// Chrome's bold / italic synthesis — through the same face lookup as the canvas.</summary>
public static class FontRegistry
{
    /// <summary>
    /// CSS family → installed family used instead (web fonts the engine can't download). Defaults map Delvehold's Google
    /// Fonts: <c>Lora</c> → Georgia (Lora's own fallback), <c>Cinzel</c> → the closest installed classical capitals.
    /// Edit before the first layout (or call <see cref="Invalidate"/>). A family the page declares with @font-face uses its
    /// own faces instead.
    /// </summary>
    public static readonly Dictionary<string, string[]> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Lora"] = new[] { "Lora", "Georgia" },
        ["Cinzel"] = new[] { "Cinzel", "Trajan Pro", "Copperplate", "Optima" },
        ["Cormorant"] = new[] { "Cormorant", "Cormorant Garamond", "Garamond", "Baskerville" },
        ["Roboto"] = new[] { "Roboto", "Helvetica Neue", "Helvetica" },
        ["Inter"] = new[] { "Inter", "Helvetica Neue", "Helvetica" },
        ["Open Sans"] = new[] { "Open Sans", "Helvetica Neue", "Helvetica" },
    };

    private static readonly Dictionary<string, FontInfo> _cache = new();
    private static readonly Dictionary<string, List<FaceEntry>> _fontFaces = new(StringComparer.OrdinalIgnoreCase);
    private static string _faceSig = "";
    private static int _version;

    /// <summary>[dom-text] One @font-face rule: its descriptors and its source, loaded on first use (like Chrome, a face whose
    /// unicode-range no text needs is never read).</summary>
    internal sealed class FaceEntry
    {
        public string Family = "";
        public int WMin = 400, WMax = 400;
        public byte Slope;                       // 0 normal, 1 italic, 2 oblique
        public (int Lo, int Hi)[]? Range;
        public List<(string src, string? fmt)> Sources = new();
        public string? BaseUrl;
        public double SizeAdjust = 1;            // [underhock] size-adjust: glyphs and metrics times this
        private FontFace? _face; private bool _tried;
        public string? Local;                    // the local() family / face name it resolved to
        public bool Covers(int cp)
        {
            var r = Range;
            if (r == null)
                return true;
            for (int i = 0; i < r.Length; i++)
            if (cp >= r[i].Lo && cp <= r[i].Hi)
                return true;
            return false;
        }
        /// <summary>The face of a url() source (decoded on first use), or null for a local() face / a source that failed.</summary>
        public FontFace? Face
        {
            get
            {
                if (!_tried)
                {
                    _tried = true;
                    _face = Load(this);
                }
                return _face;
            }
        }
        public bool Usable => Face != null || Local != null;
    }

    /// <summary>[dom-text] One family of a resolved font-family list: an @font-face family (its matched segmented face: the rules
    /// with the best weight / style, declaration order) or an installed face.</summary>
    internal sealed class ChainLink
    {
        public List<FaceEntry>? Group;
        public FontFace? Face;
        public bool SynthBold, SynthItalic;
    }

    /// <summary>Forget resolved fonts (after changing <see cref="Aliases"/>).</summary>
    public static void Invalidate()
    {
        lock (_cache)
        {
            _cache.Clear();
            _version++;
        }
        Layout.LayoutEngine.FontsChanged();
    }

    internal static void SetFontFaces(List<Css.FontFaceRule> rules)
    {
        lock (_cache)
        {
            // a new <style> rebuilds the rule set: the fonts only change when the @font-face rules do
            var sig = new System.Text.StringBuilder();
            foreach (var r in rules)
            {
                sig.Append(r.Family).Append('|').Append(r.WeightMin).Append('-').Append(r.WeightMax).Append(r.Italic ? 'i' : 'n').Append(r.Oblique ? 'o' : '-')
                   .Append('|').Append(r.SizeAdjust).Append('|').Append(r.BaseUrl).Append('|');
                foreach (var s in r.Sources)
                    sig.Append(s).Append(',');
                if (r.UnicodeRange != null)
                foreach (var (lo, hi) in r.UnicodeRange)
                    sig.Append(lo).Append('-').Append(hi).Append(',');
                sig.Append(';');
            }
            string key = sig.ToString();
            if (key == _faceSig)
                return;
            _faceSig = key;
            _fontFaces.Clear();
            foreach (var r in rules)
            {
                var e = new FaceEntry
                {
                    Family = r.Family,
                    WMin = r.WeightMin,
                    WMax = r.WeightMax,
                    Slope = (byte)(r.Oblique ? 2 : r.Italic ? 1 : 0),
                    Range = r.UnicodeRange,
                    SizeAdjust = r.SizeAdjust,
                    BaseUrl = r.BaseUrl,
                };
                for (int i = 0; i < r.Sources.Count; i++)
                    e.Sources.Add((r.Sources[i], i < r.Formats.Count ? r.Formats[i] : null));
                // local(): the first installed face named (resolved now: no I/O beyond the system font list)
                foreach (var (src, _) in e.Sources)
                {
                    if (!src.StartsWith("local:"))
                        break;   // sources are tried in order: a url() before any installed local()
                    var (fam, _, _) = ParseLocal(src[6..]);
                    if (Fonts.Has(src[6..]) || Canvas2D.FamilyExists(fam))
                    {
                        e.Local = src[6..];
                        break;
                    }
                }
                if (!_fontFaces.TryGetValue(r.Family, out var l))
                    _fontFaces[r.Family] = l = new();
                l.Add(e);
            }
            _cache.Clear();
            _version++;
        }
    }

    // ── loading url() sources ───────────────────────────────────────────────────────

    private static readonly Dictionary<string, FontFace?> _loaded = new(StringComparer.Ordinal);
    /// <summary>[dom-text] Web font files decoded so far (diagnostics / gates).</summary>
    public static int WebFontsLoaded
    {
        get
        {
            lock (_loaded)
                return _loaded.Count(kv => kv.Value != null);
        }
    }
    /// <summary>[dom-text] Called for a source that could not be loaded (the URL, the reason); default: one line on stderr.</summary>
    public static Action<string, string>? onFontLoadError = (u, why) => Console.Error.WriteLine($"[dom] @font-face {u}: {why}");

    private static FontFace? Load(FaceEntry e)
    {
        if (e.Local != null)
            return null;
        foreach (var (src, fmt) in e.Sources)
        {
            if (src.StartsWith("local:"))
            {
                var (fam, _, _) = ParseLocal(src[6..]);
                if (Fonts.Has(src[6..]) || Canvas2D.FamilyExists(fam))
                {
                    e.Local = src[6..];
                    return null;
                }
                continue;
            }
            // format() hints the engine can't read are skipped without fetching (Chrome: embedded-opentype, svg)
            if (fmt != null && fmt is not ("woff2" or "woff" or "truetype" or "opentype" or "woff2-variations" or "woff-variations"
                                           or "truetype-variations" or "opentype-variations"))
                continue;
            string url = src[4..];
            string key = (ResolveUrl(e.BaseUrl, url) ?? url) + "|" + (e.SizeAdjust == 1 ? "" : e.SizeAdjust + "x|") + e.WMin + "|" + e.Slope + "|" + (e.Range == null ? "" : string.Join(",", e.Range.Select(r => r.Lo + "-" + r.Hi)));
            lock (_loaded)
                if (_loaded.TryGetValue(key, out var have))
                {
                    if (have != null)
                        return have;
                    continue;
                }
            FontFace? face = null;
            try
            {
                var bytes = ReadSource(e.BaseUrl, url, out string where);
                var sfnt = WebFontFile.ToSfnt(bytes);
                if (e.SizeAdjust != 1)
                    sfnt = WebFontFile.ScaleEm(sfnt, e.SizeAdjust);
                face = FontFace.FromBytes(e.Family, where + "#sfnt" + key.GetHashCode().ToString("x"), sfnt, e.WMin, e.Slope != 0);
                face.Rendering = GlyphRendering.Outline;
                face.Shaping = true;
                face.BrowserMetrics = true;
                face.UnicodeRange = e.Range;
            }
            catch (Exception ex) { onFontLoadError?.Invoke(url, ex.Message); face = null; }
            lock (_loaded)
                _loaded[key] = face;
            if (face != null)
                return face;
        }
        return null;
    }

    /// <summary>A url() of a stylesheet → the page URL it names: relative URLs resolve against the sheet's URL (its directory),
    /// absolute ones (<c>/x</c>, <c>scheme:</c>) stay. Null for <c>data:</c> URLs.</summary>
    internal static string? ResolveUrl(string? baseUrl, string url)
    {
        url = url.Trim();
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;
        if (baseUrl == null || url.StartsWith('/') || System.Text.RegularExpressions.Regex.IsMatch(url, @"^[a-zA-Z][a-zA-Z0-9+.-]*:"))
            return url;
        int slash = baseUrl.LastIndexOfAny(new[] { '/', '\\' });
        string dir = slash >= 0 ? baseUrl[..(slash + 1)] : "";
        var parts = new List<string>();
        bool rooted = dir.StartsWith('/');
        foreach (var seg in (dir + url).Split('/'))
        {
            if (seg == "." || seg.Length == 0)
                continue;
            if (seg == ".." && parts.Count > 0 && parts[^1] != "..")
            {
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(seg);
        }
        return (rooted ? "/" : "") + string.Join('/', parts);
    }

    /// <summary>The bytes of a font URL: a <c>data:</c> URL, or a file through <see cref="DOM.urlResolver"/> (the web host's rules)
    /// or relative to the working directory.</summary>
    private static byte[] ReadSource(string? baseUrl, string url, out string where)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            where = "data:";
            int comma = url.IndexOf(',');
            if (comma < 0)
                throw new InvalidDataException("bad data: URL");
            string meta = url[5..comma], payload = url[(comma + 1)..];
            return meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ? Convert.FromBase64String(Uri.UnescapeDataString(payload))
                 : System.Text.Encoding.Latin1.GetBytes(Uri.UnescapeDataString(payload));
        }
        string u = ResolveUrl(baseUrl, url) ?? url;
        int q = u.IndexOfAny(new[] { '?', '#' });
        if (q >= 0)
            u = u[..q];
        string path = DOM.urlResolver is { } resolve ? resolve(u) : u;
        if (path.StartsWith("file://"))
            path = new Uri(path).LocalPath;
        path = Uri.UnescapeDataString(path);
        string full = Path.IsPathRooted(path) && File.Exists(path) ? path : Path.Combine(Directory.GetCurrentDirectory(), path.StartsWith("./") ? path[2..] : path.TrimStart('/'));
        if (!File.Exists(full))
            throw new FileNotFoundException("not found (" + full + ")");
        where = full;
        return File.ReadAllBytes(full);
    }

    // ── resolution ──────────────────────────────────────────────────────────────────

    internal static FontInfo Get(string[] families, float size, int weight, bool italic)
    {
        string key = string.Join("\u0001", families) + "|" + size.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "|" + weight + "|" + italic;
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var fi))
                return fi;
            fi = Resolve(families, size, weight, italic);
            if (_cache.Count > 4096)
                _cache.Clear();
            _cache[key] = fi;
            return fi;
        }
    }

    /// <summary>A <c>local()</c> name (PostScript "Georgia-BoldItalic" or full "Georgia Bold Italic") → family, weight, italic.</summary>
    internal static (string family, int weight, bool italic) ParseLocal(string name)
    {
        string n = name.Trim().Trim('"', '\'');
        string fam = n, style = "";
        int dash = n.LastIndexOf('-');
        if (dash > 0)
        {
            fam = n[..dash];
            style = n[(dash + 1)..];
        }
        else
        {
            var words = n.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            var styleWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "Regular", "Bold", "Italic", "Oblique", "Light", "Medium", "Semibold", "SemiBold", "Demibold", "Black", "Heavy", "Thin", "ExtraBold", "UltraBold", "ExtraLight", "UltraLight", "Book", "Roman" };
            int k = words.Count;
            while (k > 1 && styleWords.Contains(words[k - 1]))
                k--;
            fam = string.Join(' ', words.Take(k));
            style = string.Join(' ', words.Skip(k));
        }
        string st = style.ToLowerInvariant().Replace(" ", "");
        int w = st.Contains("black") || st.Contains("heavy") ? 900 : st.Contains("extrabold") || st.Contains("ultrabold") ? 800
              : st.Contains("semibold") || st.Contains("demibold") ? 600 : st.Contains("bold") ? 700 : st.Contains("medium") ? 500
              : st.Contains("extralight") || st.Contains("ultralight") ? 200 : st.Contains("light") ? 300 : st.Contains("thin") ? 100 : 400;
        return (fam, w, st.Contains("italic") || st.Contains("oblique"));
    }

    /// <summary>CSS Fonts 4 §5.2 font matching among a family's @font-face rules: font-style first (italic → italic, oblique,
    /// normal; normal → normal, oblique, italic), then font-weight (a range containing the weight; else, for 400–500, heavier up to
    /// 500, then lighter descending, then heavier; below 400 lighter first; above 500 heavier first). Returns the rules with the
    /// chosen descriptors (a segmented face), in declaration order.</summary>
    internal static List<FaceEntry> Match(List<FaceEntry> faces, int weight, bool italic)
    {
        int[] order = italic ? new[] { 1, 2, 0 } : new[] { 0, 2, 1 };
        foreach (int slope in order)
        {
            List<FaceEntry>? best = null;
            int bestKey = int.MaxValue;
            foreach (var e in faces)
            {
                if (e.Slope != slope)
                    continue;
                int k = WeightKey(e.WMin, e.WMax, weight);
                if (k < bestKey)
                {
                    bestKey = k;
                    best = new List<FaceEntry> { e };
                }
                else if (k == bestKey && best != null && best[0].WMin == e.WMin && best[0].WMax == e.WMax)
                    best.Add(e);
            }
            if (best != null)
                return best;
        }
        return new List<FaceEntry>();
    }

    /// <summary>CSS Fonts 4 matching (diagnostics / gates): the index in <paramref name="faces"/> (weight range, italic) of the face
    /// chosen for a requested weight / style.</summary>
    public static int MatchFace(IReadOnlyList<(int min, int max, bool italic)> faces, int weight, bool italic)
    {
        var entries = faces.Select(f => new FaceEntry { WMin = f.min, WMax = f.max, Slope = (byte)(f.italic ? 1 : 0) }).ToList();
        var g = Match(entries, weight, italic);
        return g.Count == 0 ? -1 : entries.IndexOf(g[0]);
    }

    /// <summary>A CSS <c>unicode-range</c> value parsed (diagnostics / gates).</summary>
    public static (int Lo, int Hi)[]? ParseUnicodeRange(string value) => Css.StyleSheet.ParseUnicodeRange(value);

    private static int WeightKey(int min, int max, int w)
    {
        if (w >= min && w <= max)
            return 0;
        if (w >= 400 && w <= 500)
        {
            if (min > w && min <= 500)
                return 1000 + (min - w);
            if (max < w)
                return 2000 + (w - max);
            return 3000 + (min - w);
        }
        if (w < 400)
            return max < w ? 1000 + (w - max) : 2000 + (min - w);
        return min > w ? 1000 + (min - w) : 2000 + (w - max);
    }

    /// <summary>One family of a CSS list → a chain link: an @font-face family's matched segmented face, an alias, or an installed /
    /// generic family; null when it does not resolve.</summary>
    private static ChainLink? ResolveLink(string f, float size, int weight, bool italic)
    {
        if (_fontFaces.TryGetValue(f, out var faces))
        {
            var group = Match(faces, weight, italic);
            // rules whose sources all failed drop out of the group (the family falls through when none is left)
            group = group.Where(e => e.Usable).ToList();
            if (group.Count == 0)
                return null;
            int fw = group[0].WMax;
            bool fit = group[0].Slope != 0;
            // local() faces: the installed face they name stands for the rule
            if (group.All(e => e.Face == null && e.Local != null))
            {
                var loc = group[^1].Local!;
                var (fam, lw, lit) = Fonts.Has(loc) ? (loc, fw, fit) : ParseLocal(loc);
                var r = Canvas2D.ResolveFont(new List<string> { fam }, lw, lit, size);
                return new ChainLink { Face = r.face, SynthBold = weight >= 600 && lw < 600, SynthItalic = italic && !lit ? true : r.synthItalic };
            }
            return new ChainLink { Group = group, SynthBold = weight >= 600 && fw < 600, SynthItalic = italic && !fit };
        }
        if (Aliases.TryGetValue(f, out var al))
        {
            foreach (var a in al)
                if (Canvas2D.FamilyExists(a))
                {
                    var r = Canvas2D.ResolveFont(new List<string> { a }, weight, italic, size);
                    return new ChainLink { Face = r.face, SynthBold = r.synthBold, SynthItalic = r.synthItalic };
                }
            return null;
        }
        if (Canvas2D.FamilyExists(f))
        {
            var r = Canvas2D.ResolveFont(new List<string> { f }, weight, italic, size);
            return new ChainLink { Face = r.face, SynthBold = r.synthBold, SynthItalic = r.synthItalic };
        }
        return null;
    }

    /// <summary>The face of a chain link that holds <paramref name="cp"/> (for @font-face families: the last declared rule
    /// whose unicode-range covers it and whose font has the glyph), or null.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    internal static FontFace? FaceOf(ChainLink link, int cp, out int glyph)
    {
        glyph = 0;
        if (link.Group is { } g)
        {
            for (int i = g.Count - 1; i >= 0; i--)
            {
                var e = g[i];
                if (!e.Covers(cp))
                    continue;
                var f = e.Face;
                if (f == null)
                {
                    if (e.Local == null)
                        continue;
                    var (fam, lw, lit) = Fonts.Has(e.Local) ? (e.Local, e.WMax, e.Slope != 0) : ParseLocal(e.Local);
                    f = Canvas2D.ResolveFont(new List<string> { fam }, lw, lit).face;
                }
                glyph = GlyphOf(f, cp);
                if (glyph != 0)
                    return f;
            }
            return null;
        }
        if (link.Face is { } lf)
        {
            glyph = GlyphOf(lf, cp);
            return glyph != 0 ? lf : null;
        }
        return null;
    }

    /// <summary>The primary face of a chain link (Blink's first available font: the face covering U+0020), or null when no
    /// rule of the family covers the space.</summary>
    private static FontFace? PrimaryOf(ChainLink link)
    {
        if (link.Face != null)
            return link.Face;
        var g = link.Group!;
        for (int i = g.Count - 1; i >= 0; i--)
        {
            if (!g[i].Covers(' '))
                continue;
            if (g[i].Face is { } f)
                return f;
            if (g[i].Local is { } loc)
            {
                var (fam, lw, lit) = Fonts.Has(loc) ? (loc, g[i].WMax, g[i].Slope != 0) : ParseLocal(loc);
                return Canvas2D.ResolveFont(new List<string> { fam }, lw, lit).face;
            }
        }
        return null;
    }

    internal static unsafe int GlyphOf(FontFace face, int cp)
    {
        if (face is CoreTextFace cf)
            return cf.GlyphOf(cp);
        var info = Canvas2D.Info(face);
        if (info == null)
            return face.HasGlyph(cp) ? cp : 0;
        return StbTrueTypeSharp.StbTrueType.stbtt_FindGlyphIndex(info, cp);
    }

    [ThreadStatic] private static bool _inCanvasResolve;

    /// <summary>
    /// The canvas's view of the page's fonts (Chrome's canvas uses the document's font faces): a family the page declares
    /// with @font-face, or a web font registered as an alias (<see cref="Aliases"/>, the web host's fallbacks for Google
    /// Fonts), resolves for <c>ctx.font</c> exactly as it does for HTML text. Null for other families (the canvas's own
    /// lookup handles installed / generic ones).
    /// </summary>
    internal static (FontFace face, bool synthBold, bool synthItalic)? ResolveForCanvas(string family, int weight, bool italic, double size)
    {
        if (_inCanvasResolve)
            return null;
        lock (_cache)
        {
            if (!_fontFaces.ContainsKey(family) && !Aliases.ContainsKey(family))
                return null;
        }
        _inCanvasResolve = true;
        try
        {
            lock (_cache)
            {
                var link = ResolveLink(family, (float)size, weight, italic);
                if (link == null)
                    return null;
                var primary = PrimaryOf(link);
                if (primary == null)
                    return null;
                if (link.Group is { Count: > 1 } g)
                {
                    // the canvas picks per character through the primary's range faces (every rule of the segmented face)
                    var faces = g.Select(e => e.Face).Where(f => f != null).Cast<FontFace>().ToArray();
                    if (faces.Length > 1)
                        primary.RangeFaces = faces;
                }
                return (primary, link.SynthBold, link.SynthItalic);
            }
        }
        finally { _inCanvasResolve = false; }
    }

    private static FontInfo Resolve(string[] families, float size, int weight, bool italic)
    {
        // every family of the list that resolves (the fallback chain); the primary font is the first one with a face for U+0020
        var chain = new List<ChainLink>();
        FontFace? primary = null;
        ChainLink? primaryLink = null;
        foreach (var f in families)
        {
            // [underhock] Chrome does not know these names (Safari does) and goes on to the next one of the list
            if (DOM.newerBrowserRules && f is "ui-monospace" or "ui-serif" or "ui-sans-serif" or "ui-rounded" && !_fontFaces.ContainsKey(f))
                continue;
            var link = ResolveLink(f, size, weight, italic);
            if (link == null)
                continue;
            chain.Add(link);
            if (primary == null && PrimaryOf(link) is { } p)
            {
                primary = p;
                primaryLink = link;
            }
        }
        (FontFace face, bool synthBold, bool synthItalic) res;
        if (primary != null)
            res = (primary, primaryLink!.SynthBold, primaryLink.SynthItalic);
        else
        {
            res = Canvas2D.ResolveFont(new List<string> { "Times" }, weight, italic, size);
            chain.Add(new ChainLink { Face = res.face, SynthBold = res.synthBold, SynthItalic = res.synthItalic });
        }
        var fi = new FontInfo { Face = res.face, SynthBold = res.synthBold, SynthItalic = res.synthItalic, Size = size, Chain = chain.ToArray() };
        var (a2, d2, g2) = Canvas2D.BlinkMetrics(res.face, size);
        fi.Ascent = (float)a2;
        fi.Descent = (float)d2;
        fi.LineGap = (float)g2;
        fi.XHeight = Canvas2D.XHeightEm(res.face) * size;
        var sf = Canvas2D.FaceFor(res.face, ' ', out int sg);
        fi.SpaceAdvance = Canvas2D.AdvanceEm(sf, sg, ' ') * size;
        return fi;
    }

    internal static int Version => _version;
}

/// <summary>A shaped piece of text: per character (UTF-16 index) pen positions and glyphs.</summary>
internal sealed class ShapedText
{
    public string Text = "";
    public int Count;                   // UTF-16 code units
    public float[] X = Array.Empty<float>();     // pen x before char i (X[Count] = total width)
    public int[] Glyph = Array.Empty<int>();     // glyph id at a cluster start (0 for low surrogates / missing)
    public FontFace?[] Face = Array.Empty<FontFace?>();
    public int[] Cp = Array.Empty<int>();
    /// <summary>Fallback faces used (not the primary): with line-height normal their metrics extend the line (Blink).</summary>
    public List<FontFace>? Fallbacks;
    /// <summary>[small-caps] Per-character glyph scale of synthesised small capitals (Chrome: 0.7× uppercase glyphs for the
    /// lowercase letters); null when no character is scaled.</summary>
    public float[]? Scale;
    /// <summary>[dom-text] GPOS placement of the glyph at char i (px, y down), from OpenType shaping; null when none moved.</summary>
    public float[]? OffX, OffY;
    /// <summary>[dom-text] Colour emoji at char i: the side (px) of its bitmap; null / 0 for other glyphs.</summary>
    public float[]? EmojiSide;
    public float Width => Count == 0 ? 0 : X[Count];
    /// <summary>Width of [i, j).</summary>
    public float Span(int i, int j) => X[j] - X[i];
}

/// <summary>Text shaping (advances + pair kerning + letter / word spacing), cached per (text, font).</summary>
internal static class TextShaper
{
    private static readonly Dictionary<(string, FontInfo, float, float, bool, int, bool), ShapedText> _cache = new();
    private static int _fontVersion;

    /// <summary>Chrome's synthesised small-caps size (Blink kSmallCapsFontSizeMultiplier).</summary>
    public const float SmallCapsScale = 0.7f;

    /// <summary>Shape <paramref name="text"/>. <paramref name="caps"/>: font-variant-caps — 1 small-caps (lowercase letters as
    /// 0.7× capitals), 2 all-small-caps (every letter): synthesised like Chrome does for fonts without small-cap glyphs; a
    /// family whose name ends in " SC" already draws small capitals for lowercase (no synthesis). <paramref name="tabularNums"/>:
    /// digits of one width, where a web font has them (with <see cref="DOM.newerBrowserRules"/>).</summary>
    public static ShapedText Shape(string text, FontInfo font, float letterSpacing, float wordSpacing, bool kerning, int caps = 0, bool tabularNums = false)
    {
        if (caps != 0 && font.Face.Family.EndsWith(" SC", StringComparison.Ordinal))
            caps = 0;
        tabularNums &= DOM.newerBrowserRules;
        var key = (text, font, letterSpacing, wordSpacing, kerning, caps, tabularNums);
        lock (_cache)
        {
            if (_fontVersion != FontRegistry.Version)
            {
                _cache.Clear();
                _fontVersion = FontRegistry.Version;
            }
            if (_cache.TryGetValue(key, out var st))
                return st;
            long pt = Prof.T();
            st = ShapeCore(text, font, letterSpacing, wordSpacing, kerning, caps, tabularNums);
            Prof.Add("text.shape", pt);
            if (_cache.Count > 30000)
                _cache.Clear();
            _cache[key] = st;
            return st;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static ShapedText ShapeCore(string text, FontInfo font, float ls, float ws, bool kerning, int caps, bool tabularNums)
    {
        int n = text.Length;
        var st = new ShapedText { Text = text, Count = n, X = new float[n + 1], Glyph = new int[n], Face = new FontFace?[n], Cp = new int[n] };
        double size = font.Size;
        double x = 0;
        FontFace? prevFace = null;
        int prevGlyph = 0, prevCp = 0;
        float prevScale = 1;
        for (int i = 0; i < n; i++)
        {
            st.X[i] = (float)x;
            int cp = text[i];
            int len = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < n && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                len = 2;
            }
            if (cp is '\t' or '\n' or '\r' or '\f')
                cp = ' ';
            if (cp == 0xAD || cp == 0x200B || cp == 0x200C || cp == 0x200D || cp == 0xFEFF || cp == 0xFE0E || cp == 0xFE0F
                || (ColorGlyphs.IsModifier(cp) && i > 0 && st.EmojiSide is { } esm && esm[PrevCluster(text, i)] > 0))
            {
                st.Cp[i] = cp;
                if (len == 2)
                {
                    st.X[i + 1] = (float)x;
                    i++;
                }
                prevFace = null;
                continue;
            }   // invisible (variation selectors, a skin tone on an emoji)
            // [small-caps] synthesis: a lowercase letter (all-small-caps: any letter) is its capital at 0.7×
            float scale = 1;
            if (caps != 0 && len == 1 && char.IsLetter((char)cp) && (char.IsLower((char)cp) || (caps == 2 && char.IsUpper((char)cp))))
            {
                int up = char.ToUpperInvariant((char)cp);
                if (up != cp || caps == 2)
                {
                    cp = up;
                    scale = SmallCapsScale;
                }
            }
            var face = PickFace(font, cp, out int glyph);
            // [dom-text] a variable system fallback face (New York for ₿): its instance at the font size and weight, as CoreText
            // sizes it optically (Chrome's advances)
            if (glyph != 0 && !ReferenceEquals(face, font.Face) && face is not VariationFace && face.TtfInfo != null
                && !face.Path.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase))
                face = VariationFace.For(face, font.Face.Weight, size * scale);
            // [dom-text] colour emoji: an emoji-presentation character (or one with VS16) is drawn from the emoji font even when a text
            // font has it (Chrome's FontFallbackPriority); another one when the system fallback picks the emoji font (or nothing has it)
            bool emoPres = ColorGlyphs.EmojiPresentation(cp) || (i + len < n && text[i + len] == '\uFE0F');
            if (i + len < n && text[i + len] == '\uFE0E')
                emoPres = false;
            if ((emoPres || glyph == 0 || ReferenceEquals(face, ColorGlyphs.Emoji)) && ColorGlyphs.Emoji is { } ef && FontRegistry.GlyphOf(ef, cp) is var eg && eg != 0)
            {
                double eadv = ColorGlyphs.Advance((float)(size * scale));
                (st.EmojiSide ??= new float[n])[i] = ColorGlyphs.EmojiSize((float)(size * scale));
                // a sequence the font draws as one glyph (skin tone, ZWJ, flag, keycap) takes all its characters
                int send = ColorGlyphs.Sequence(ef, text, i, out int sg);
                if (sg != 0)
                    eg = sg;
                else
                    send = i + len;
                st.Glyph[i] = eg;
                st.Face[i] = ef;
                st.Cp[i] = cp;
                if (!(st.Fallbacks?.Contains(ef) ?? false))
                    (st.Fallbacks ??= new()).Add(ef);
                x += eadv + ls;
                prevFace = ef;
                prevGlyph = 0;
                prevCp = cp;
                prevScale = scale;
                for (int k = i + 1; k < send; k++)
                {
                    st.X[k] = (float)x;
                    st.Cp[k] = 0;
                }
                i = send - 1;
                continue;
            }
            // [dom-text] a web font (@font-face) is shaped like Chrome's HarfBuzz: the run of characters it draws goes through its
            // OpenType tables (GPOS kerning, GSUB ligatures / contextual alternates; ligatures off with letter-spacing)
            if (scale == 1 && ShapesRuns(face) is { } ot)
            {
                int end = ShapeRun(st, text, i, font, face, ot, ls, ws, kerning, caps, tabularNums, ref x);
                if (end > i)
                {
                    if (!ReferenceEquals(face, font.Face) && !(st.Fallbacks?.Contains(face) ?? false))
                        (st.Fallbacks ??= new()).Add(face);
                    i = end - 1;
                    prevFace = null;
                    continue;
                }
            }
            double adv = Canvas2D.AdvanceEm(face, glyph, cp) * size * scale;
            if (scale != 1)
                (st.Scale ??= CreateScale(n))[i] = scale;
            if (kerning && prevFace == face && prevGlyph != 0 && glyph != 0 && prevScale == scale)
            {
                double k = Canvas2D.KerningEm(face, prevGlyph, glyph, prevCp, cp) * size * scale;
                if (k != 0)
                {
                    x += k;
                    st.X[i] = (float)x;
                }
            }
            st.Glyph[i] = glyph;
            st.Face[i] = face;
            st.Cp[i] = cp;
            if (!ReferenceEquals(face, font.Face) && glyph != 0 && !(st.Fallbacks?.Contains(face) ?? false))
                (st.Fallbacks ??= new()).Add(face);
            x += adv + ls + (cp == ' ' || cp == 0xA0 ? ws : 0);
            prevFace = face;
            prevGlyph = glyph;
            prevCp = cp;
            prevScale = scale;
            if (len == 2)
            {
                i++;
                st.X[i] = (float)x;
                st.Cp[i] = 0;
            }
        }
        st.X[n] = (float)x;
        return st;
    }

    /// <summary>[dom-text] The OpenType layout of a face the DOM shapes by runs: an @font-face (web) font with active tables.
    /// Installed fonts keep the per-pair path (their kerning already matches Chrome's).</summary>
    private static OpenTypeLayout? ShapesRuns(FontFace face)
    {
        if (!face.Shaping || !face.BrowserMetrics || face is VariationFace || face.TtfInfo == null)
            return null;
        var ot = OpenTypeLayout.For(face);
        return ot is { Active: true } ? ot : null;
    }

    [ThreadStatic] private static ShapeBuffer? _sb;

    /// <summary>[dom-text] Shape the run of characters from <paramref name="start"/> that <paramref name="face"/> draws (spaces
    /// included, as LayoutNG shapes whole items) and write their glyphs and pen positions; returns the end of the run (start
    /// when it could not be shaped: a cluster with more glyphs than characters).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static int ShapeRun(ShapedText st, string text, int start, FontInfo font, FontFace face, OpenTypeLayout ot, float ls, float ws, bool kerning, int caps, bool tabularNums, ref double x)
    {
        var sb = _sb ??= new ShapeBuffer();
        sb.Clear();
        int n = text.Length, j = start;
        while (j < n)
        {
            int c = text[j], len = 1;
            if (char.IsHighSurrogate(text[j]) && j + 1 < n && char.IsLowSurrogate(text[j + 1]))
            {
                c = char.ConvertToUtf32(text[j], text[j + 1]);
                len = 2;
            }
            if (c is '\t' or '\n' or '\r' or '\f')
                c = ' ';
            if (c == 0xAD || c == 0x200B || c == 0x200C || c == 0x200D || c == 0xFEFF || c == 0xFE0E || c == 0xFE0F || ColorGlyphs.EmojiPresentation(c)
                || (j + len < n && text[j + len] == '\uFE0F'))
                break;   // [dom-text] (an emoji by VS16: keycaps, ❤️)
            // a synthesised small capital is shaped on its own (scaled glyph)
            if (caps != 0 && len == 1 && char.IsLetter((char)c) && (char.IsLower((char)c) || (caps == 2 && char.IsUpper((char)c))))
                break;
            int g;
            if (j > start)
            {
                var f = PickFace(font, c, out g);
                if (!ReferenceEquals(f, face))
                    break;
            }
            else
                g = FontRegistry.GlyphOf(face, c);
            sb.Add(g, c, j);
            j += len;
        }
        if (sb.Count == 0)
            return start;
        ot.Shape(sb, ligatures: ls == 0, kerning: kerning, tabularFigures: tabularNums);
        // clusters: each output glyph's first character; a cluster spans to the next cluster's first character
        for (int k = 0; k < sb.Count; k++)
        {
            int c0 = sb.Cluster[k];
            int k2 = k;
            while (k2 + 1 < sb.Count && sb.Cluster[k2 + 1] == c0)
                k2++;
            if (k2 > k)
                return start;   // several glyphs for one character (decomposition): not representable per character
        }
        double unit = font.Size / ot.UnitsPerEm;
        for (int k = 0; k < sb.Count; k++)
        {
            int c0 = sb.Cluster[k];
            int c1 = k + 1 < sb.Count ? sb.Cluster[k + 1] : j;
            if (c1 <= c0)
                return start;   // (not monotonic: never for LTR runs)
            double adv = sb.Advance[k] * unit;
            // the characters of a ligature share its advance evenly (Blink's caret positions inside ligatures)
            int chars = 0;
            for (int q = c0; q < c1; q++)
            if (!char.IsLowSurrogate(text[q]))
                chars++;
            double per = chars > 0 ? adv / chars : adv;
            for (int q = c0; q < c1; q++)
            {
                st.X[q] = (float)x;
                if (char.IsLowSurrogate(text[q]) && q > c0)
                {
                    st.Cp[q] = 0;
                    continue;
                }
                int cp = q == c0 ? sb.Cp[k] : text[q];
                if (cp is '\t' or '\n' or '\r' or '\f')
                    cp = ' ';
                st.Cp[q] = cp;
                st.Face[q] = face;
                st.Glyph[q] = q == c0 ? sb.Glyph[k] : 0;
                x += per + ls + (cp == ' ' || cp == 0xA0 ? ws : 0);
            }
            if (sb.OffsetX[k] != 0)
                (st.OffX ??= new float[st.Count])[c0] = (float)(sb.OffsetX[k] * unit);
            if (sb.OffsetY[k] != 0)
                (st.OffY ??= new float[st.Count])[c0] = (float)(-sb.OffsetY[k] * unit);
        }
        return j;
    }

    private static float[] CreateScale(int n)
    {
        var a = new float[n];
        Array.Fill(a, 1f);
        return a;
    }

    private static int PrevCluster(string t, int i)
    {
        int k = i - 1;
        if (k > 0 && char.IsLowSurrogate(t[k]))
            k--;
        while (k > 0 && (t[k] is '\uFE0F' or '\uFE0E' or '\u200D'))
            k--;
        return Math.Max(0, k);
    }

    /// <summary>[dom-text] The face that draws <paramref name="cp"/>: the primary when it has the glyph, else the first family of the
    /// list that has it (Blink's FontFallbackIterator: an @font-face family through its unicode-range faces), else the system
    /// fallback for the primary font.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    internal static FontFace PickFace(FontInfo font, int cp, out int glyph)
    {
        var chain = font.Chain;
        if (chain.Length <= 1 && chain is not [{ Group: not null }])
            return Canvas2D.FaceFor(font.Face, cp, out glyph);
        if (cp == ' ' || cp == 0xA0)
        {
            glyph = FontRegistry.GlyphOf(font.Face, cp);
            return font.Face;
        }
        foreach (var link in chain)
            if (FontRegistry.FaceOf(link, cp, out glyph) is { } f)
                return f;
        return Canvas2D.FaceFor(font.Face, cp, out glyph);
    }

    public static void Clear()
    {
        lock (_cache)
            _cache.Clear();
    }
}

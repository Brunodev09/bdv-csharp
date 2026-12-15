using StbTrueTypeSharp;

namespace BdvEngine;

/// <summary>
/// Font registry for the UI toolkit. Fonts are referred to by a short NAME you choose
/// ("display", "body") or directly by family ("Georgia"). Weights are CSS numbers.
/// <code>
/// Fonts.Load("display", "Luminari");                 // system family
/// Fonts.Load("body", "Avenir Next");                 // regular
/// Fonts.Load("body", "Avenir Next", weight: 700);    // same name, bold variant
/// Fonts.LoadFile("runes", "assets/fonts/Runic.ttf"); // a TTF you dropped into assets/
/// FontFace f = Fonts.Get("body", 700);               // nearest registered weight
/// </code>
/// Resolution order for a family: <c>assets/fonts/</c> next to the app and the working directory,
/// then the OS font folders (macOS, Linux, Windows). <c>.ttc</c> collections are searched
/// face-by-face by family and weight. No font files ship with the engine — on a machine without
/// the family you asked for, <see cref="Get"/> falls back to <see cref="Default"/> (a system sans)
/// and prints one warning.
/// </summary>
public static class Fonts
{
    private sealed class Group
    {
        public readonly List<FontFace> Faces = new();
    }

    private static readonly Dictionary<string, Group> _named = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, FontFace?> _byFamily = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _warned = new(StringComparer.OrdinalIgnoreCase);
    private static List<string>? _fileIndex;
    private static FontFace? _default;

    /// <summary>Extra folders to search for font files (searched first).</summary>
    public static readonly List<string> SearchPaths = new();

    /// <summary>[malleus-fonts] How TTF faces created from now on draw (<see cref="FontFace.Rendering"/>): <see cref="GlyphRendering.Sdf"/>
    /// (default) or exact-size outline masks (<see cref="GlyphRendering.Outline"/>, the way a browser draws text).</summary>
    public static GlyphRendering DefaultRendering = GlyphRendering.Sdf;
    /// <summary>[malleus-fonts] Whether TTF faces created from now on shape with their OpenType tables and use Blink's rounded
    /// vertical metrics (<see cref="FontFace.Shaping"/>, <see cref="FontFace.BrowserMetrics"/>). Off by default.</summary>
    public static bool DefaultShaping;

    /// <summary>
    /// [malleus-fonts] Register a font file under a CSS family name, as a browser's <c>@font-face</c> does: text in it is
    /// drawn from the outlines at the exact device size (<see cref="GlyphRendering.Outline"/>), shaped with its OpenType
    /// tables and laid out with Blink's metrics. Weight and style are the face's own unless given. Several files under one
    /// family make its weight / italic group (<c>font-weight</c>, <c>font-style</c>, <c>&lt;b&gt;</c>, <c>&lt;i&gt;</c> pick them).
    /// <code>
    /// Fonts.LoadWebFont("IM Fell English", "assets/fonts/imfellenglish/IMFellEnglish-Regular.ttf");
    /// Fonts.LoadWebFont("IM Fell English", "assets/fonts/imfellenglish/IMFellEnglish-Italic.ttf", italic: true);
    /// Fonts.LoadWebFont("Cinzel", "assets/fonts/cinzel/Cinzel-Bold.ttf", weight: 700);
    /// </code>
    /// </summary>
    public static FontFace LoadWebFont(string family, string path, int? weight = null, bool? italic = null)
        => LoadWebFont(family, path, weight, italic, null);

    /// <summary>[wyrdmark-ui] <see cref="LoadWebFont(string, string, int?, bool?)"/> with a CSS <c>unicode-range</c>: the face draws only
    /// those codepoints of text set in <paramref name="family"/> (it joins the family's <see cref="FontFace.RangeFaces"/>, not its weight
    /// group). <code>Fonts.LoadWebFont("Metamorphous", "alegreya-500.ttf", 400, false, new[] { (0x55, 0x55), (0x75, 0x75) });</code></summary>
    public static FontFace LoadWebFont(string family, string path, int? weight, bool? italic, (int Lo, int Hi)[]? unicodeRange)
    {
        var full = ResolveAny(path) ?? throw new FileNotFoundException($"Fonts.LoadWebFont: '{path}' not found.");
        string key = full + "#web";
        string rk = unicodeRange == null ? "" : "|" + string.Join(",", unicodeRange.Select(r => r.Lo + "-" + r.Hi));
        lock (_webFaces)
        {
            if (!_webFaces.TryGetValue(key + "|" + weight + "|" + italic + rk, out var face))
            {
                face = new FontFace(family, full, 0, weight, italic)
                {
                    Rendering = GlyphRendering.Outline,
                    Shaping = true,
                    BrowserMetrics = true,
                };
                _webFaces[key + "|" + weight + "|" + italic + rk] = face;
            }
            if (unicodeRange != null)
            {
                face.UnicodeRange = unicodeRange;
                if (!_rangeFaces.TryGetValue(family, out var list))
                    _rangeFaces[family] = list = new List<FontFace>();
                if (!list.Contains(face))
                    list.Add(face);
                if (_named.TryGetValue(family, out var g))
                foreach (var f in g.Faces)
                    f.RangeFaces = list.ToArray();
                return face;
            }
            Register(family, face);
            return face;
        }
    }
    // [wyrdmark-ui] the unicode-range faces per family (declaration order)
    private static readonly Dictionary<string, List<FontFace>> _rangeFaces = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, FontFace> _webFaces = new();
    /// <summary>[malleus-fonts] Faces registered through <see cref="LoadWebFont"/> so far.</summary>
    public static int WebFontCount
    {
        get
        {
            lock (_webFaces)
                return _webFaces.Count;
        }
    }
    /// <summary>[malleus-fonts] True when a family has a face from <see cref="LoadWebFont"/>.</summary>
    public static bool HasWebFont(string family)
    {
        if (!_named.TryGetValue(family, out var g))
            return false;
        lock (_webFaces)
        foreach (var f in g.Faces)
        if (_webFaces.ContainsValue(f))
            return true;
        return false;
    }

    /// <summary>Faces consulted when a glyph is missing from the requested face (symbols, arrows).
    /// Filled with a system symbol font on first use unless you add your own first.</summary>
    public static List<FontFace> Fallbacks
    {
        get
        {
            if (!_fallbacksInit)
            {
                _fallbacksInit = true;
                AddDefaultFallbacks();
            }
            return _fallbacks;
        }
    }
    private static readonly List<FontFace> _fallbacks = new();
    private static bool _fallbacksInit;

    /// <summary>[malleus-dread] The CSS generic families a browser maps to installed faces (Chrome on macOS: monospace →
    /// Menlo, sans-serif → Helvetica, serif → Times, system-ui → San Francisco), tried in order.</summary>
    public static readonly Dictionary<string, string[]> GenericFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["monospace"] = new[] { "Menlo", "Monaco", "Courier New", "DejaVu Sans Mono", "Liberation Mono", "Consolas" },
        ["ui-monospace"] = new[] { "SF Mono", "Menlo", "Monaco", "DejaVu Sans Mono", "Consolas" },
        ["sans-serif"] = new[] { "Helvetica", "Helvetica Neue", "Arial", "DejaVu Sans", "Liberation Sans", "Segoe UI" },
        ["system-ui"] = new[] { "/System/Library/Fonts/SFNS.ttf", "SF Pro Text", "Helvetica Neue", "Segoe UI", "DejaVu Sans", "Arial" },
        ["ui-sans-serif"] = new[] { "/System/Library/Fonts/SFNS.ttf", "SF Pro Text", "Helvetica Neue", "Segoe UI", "DejaVu Sans", "Arial" },
        ["-apple-system"] = new[] { "/System/Library/Fonts/SFNS.ttf", "SF Pro Text", "Helvetica Neue", "Segoe UI", "DejaVu Sans", "Arial" },
        ["serif"] = new[] { "Times", "Times New Roman", "DejaVu Serif", "Liberation Serif", "Georgia" },
        ["ui-serif"] = new[] { "New York", "Times", "Times New Roman", "DejaVu Serif", "Georgia" },
    };
    private static FontFace? FindGeneric(string name, int weight, bool italic)   // [malleus-dread]
    {
        if (!GenericFamilies.TryGetValue(name, out var list))
            return null;
        foreach (var fam in list)
        {
            // an entry with a '/' is a file (the macOS system UI face's family name is localized, so it is found by file)
            var f = fam.Contains('/') ? (ResolveFile(italic ? fam.Replace(".ttf", "Italic.ttf") : fam) ?? ResolveFile(fam)) is { } file ? PickFaceInFile(file, null, weight, italic) : null
                                      : FindFamily(fam, weight, italic);
            if (f != null)
                return f;
        }
        return null;
    }
    /// <summary>[malleus-dread] True when <paramref name="family"/> is a registered name, a CSS generic family or an
    /// installed family (a CSS font stack takes its first entry the machine has, as a browser does).</summary>
    public static bool Resolvable(string family) => Has(family) || GenericFamilies.ContainsKey(family) || FindFamily(family) != null;

    /// <summary>Families tried, in order, for <see cref="Default"/>.</summary>
    public static readonly string[] DefaultFamilies =
    {
        "Avenir Next", "Helvetica Neue", "Segoe UI", "Arial", "DejaVu Sans", "Liberation Sans", "Noto Sans",
    };

    /// <summary>The fallback UI face (first of <see cref="DefaultFamilies"/> found, or
    /// <c>assets/fonts/default.ttf</c>). Throws only if the machine has no usable font at all.</summary>
    public static FontFace Default
    {
        get
        {
            if (_default != null)
                return _default;
            foreach (var p in LocalCandidates("default"))
                if (TryCreate("default", p, 0, out var f))
                {
                    _default = f;
                    break;
                }
            if (_default == null)
                foreach (var fam in DefaultFamilies)
                {
                    var f = FindFamily(fam, 400, false);
                    if (f != null)
                    {
                        _default = f;
                        break;
                    }
                }
            if (_default == null)
            {
                var legacy = Path.Combine(AppContext.BaseDirectory, "assets", "font.ttf");
                if (File.Exists(legacy) && TryCreate("default", legacy, 0, out var f))
                    _default = f;
            }
            if (_default == null)
                throw new FileNotFoundException("Fonts.Default: no usable system font. Drop a TTF at assets/fonts/default.ttf.");
            if (!_named.ContainsKey("default"))
                Register("default", _default);
            return _default;
        }
        set
        {
            _default = value;
            if (value != null)
                Register("default", value);
        }
    }

    /// <summary>Register a face under a name, resolving <paramref name="familyOrPath"/> as a file
    /// path (if it exists) or a family name. Returns the face, or <see cref="Default"/> with a
    /// warning when nothing matches.</summary>
    public static FontFace Load(string name, string familyOrPath, int weight = 400, bool italic = false)
    {
        var f = TryLoad(name, familyOrPath, weight, italic);
        if (f != null)
            return f;
        Warn(familyOrPath, $"[fonts] '{familyOrPath}' (weight {weight}) not found — '{name}' uses {Default.Family}. " +
                           "Drop the .ttf into assets/fonts/ to use it.");
        Register(name, Default);
        return Default;
    }

    /// <summary>As <see cref="Load"/> but returns null instead of falling back.</summary>
    public static FontFace? TryLoad(string name, string familyOrPath, int weight = 400, bool italic = false)
    {
        FontFace? f = null;
        if (LooksLikePath(familyOrPath))
        {
            var full = ResolveFile(familyOrPath);
            if (full != null)
                f = PickFaceInFile(full, null, weight, italic);
        }
        f ??= FindFamily(familyOrPath, weight, italic);
        if (f == null)
            return null;
        Register(name, f);
        return f;
    }

    /// <summary>Register a specific file (and face index for .ttc) under a name.</summary>
    public static FontFace LoadFile(string name, string path, int faceIndex = 0)
    {
        var full = ResolveFile(path) ?? throw new FileNotFoundException($"Fonts.LoadFile: '{path}' not found.");
        if (!TryCreate(name, full, faceIndex, out var f))
            throw new InvalidDataException($"Fonts.LoadFile: '{path}' face {faceIndex} is not readable.");
        Register(name, f);
        return f;
    }

    /// <summary>
    /// Load a pre-rendered glyph atlas as a font (see <see cref="AtlasFontFace"/>): AngelCode BMFont
    /// (<c>.fnt</c> text, XML or JSON), msdf-atlas-gen JSON (bitmap, SDF, MSDF) or the multi-size coverage
    /// JSON. <paramref name="pngPath"/> overrides the page image the metrics file names (null = use the
    /// file's own page names, next to it). Loading the same name again with another size of the same
    /// weight/style ADDS that size; other weights/styles join the name's weight group, so CSS
    /// <c>font-weight</c>/<c>font-style</c> pick them.
    /// <code>
    /// Fonts.LoadAtlas("ui", "assets/fonts/ui_16.png", "assets/fonts/ui_16.fnt");
    /// Fonts.LoadAtlas("ui", "assets/fonts/ui_32.png", "assets/fonts/ui_32.fnt");      // second size
    /// Fonts.LoadAtlas("title", null, "assets/fonts/cinzel-msdf.json");                // MSDF
    /// Fonts.LoadAtlas("pixel", null, "assets/fonts/tiny5.fnt", new() { Pixel = true });
    /// </code>
    /// </summary>
    public static AtlasFontFace LoadAtlas(string name, string? pngPath, string metricsPath, AtlasLoadOptions? options = null)
    {
        string metrics = ResolveAny(metricsPath) ?? throw new FileNotFoundException($"Fonts.LoadAtlas: '{metricsPath}' not found.");
        string? png = pngPath != null ? (ResolveAny(pngPath) ?? throw new FileNotFoundException($"Fonts.LoadAtlas: '{pngPath}' not found.")) : null;
        var face = FontAtlasLoader.Load(name, metrics, png, options);
        if (_named.TryGetValue(name, out var g))
            foreach (var f in g.Faces)
                if (f is AtlasFontFace af && af.Weight == face.Weight && af.Italic == face.Italic && af.Encoding == face.Encoding)
                {
                    af.MergeFrom(face);
                    return af;
                }
        Register(name, face);
        return face;
    }

    /// <summary>Load an atlas font whose metrics file names its own page images.</summary>
    public static AtlasFontFace LoadAtlas(string name, string metricsPath, AtlasLoadOptions? options = null)
        => LoadAtlas(name, null, metricsPath, options);

    private static string? ResolveAny(string path)
    {
        var f = ResolveFile(path);
        if (f != null)
            return f;
        if (ContentPath.TryResolve(path, out var full))
            return full;
        return null;
    }

    /// <summary>Add a face to a name's weight group.</summary>
    public static void Register(string name, FontFace face)
    {
        if (!_named.TryGetValue(name, out var g))
        {
            g = new Group();
            _named[name] = g;
        }
        if (!g.Faces.Contains(face))
            g.Faces.Add(face);
        if (_rangeFaces.TryGetValue(name, out var rl) && face.UnicodeRange == null)
            face.RangeFaces = rl.ToArray();   // [wyrdmark-ui] unicode-range
    }

    /// <summary>True if a name has been registered.</summary>
    public static bool Has(string name) => _named.ContainsKey(name);

    /// <summary>The face for a registered name (nearest weight), else a system family of that
    /// name, else <see cref="Default"/>. When the nearest available weight is lighter than asked,
    /// the text renderer thickens the glyphs (synthetic bold) so <c>font-weight: bold</c> always
    /// reads as bold.</summary>
    /// <summary>[wyrdmark-integ-ui] Installed (system) families keep every cut asked for (regular, then italic…), not only the first one.
    /// Off by default (other games unchanged); the WYRDMARK UI switches it on. docs/native/hud.md "Content panels".</summary>
    public static bool SystemCuts;
    private static readonly HashSet<string> _systemNamed = new(StringComparer.Ordinal);

    public static FontFace Get(string? nameOrFamily, int weight = 400, bool italic = false)
    {
        if (string.IsNullOrEmpty(nameOrFamily))
            return Nearest(DefaultGroup(), weight, italic);
        if (_named.TryGetValue(nameOrFamily, out var g))
        {
            var nf = Nearest(g, weight, italic);
            // [wyrdmark-integ-ui] (opt-in SystemCuts) an installed family registered by the first cut asked for: the asked cut is looked up too
            // ('Georgia' regular for the places panels, then italic for the dream card — Chrome draws the real italic)
            if (SystemCuts && (nf.Italic != italic || Math.Abs(nf.Weight - weight) >= 100) && _systemNamed.Contains(nameOrFamily)
                && FindFamily(nameOrFamily, weight, italic) is { } cut && cut.Italic == italic)
            {
                Register(nameOrFamily, cut);
                return cut;
            }
            return nf;
        }
        var f = FindFamily(nameOrFamily, weight, italic);
        if (f != null)
            _systemNamed.Add(nameOrFamily);   // [wyrdmark-integ-ui]
        // [architect] merged hud + dread generic families: system-ui → San Francisco via SFNS.ttf (dread; Chrome on macOS), the others
        // → Chrome's macOS defaults with their bold / italic cuts (hud), then dread's list as the last resort
        if (f == null && string.Equals(nameOrFamily, "system-ui", StringComparison.OrdinalIgnoreCase))
            f = FindGeneric(nameOrFamily, weight, italic);
        if (f == null && GenericFamily(nameOrFamily, weight, italic) is { } gen)
        {
            // [malleus-hud] the generic family's regular / bold / italic cuts, so <b> in it is the real bold
            f = gen.Face;
            foreach (var (w, it) in new[] { (400, false), (700, false), (400, true), (700, true) })
                if (FindFamily(gen.Family, w, it) is { } v)
                    Register(nameOrFamily, v);
        }
        f ??= FindGeneric(nameOrFamily, weight, italic);   // [malleus-dread]
        if (f != null)
        {
            Register(nameOrFamily, f);
            return f;
        }
        Warn(nameOrFamily, $"[fonts] no font named or family '{nameOrFamily}' — using {Default.Family}.");
        Register(nameOrFamily, Default);
        return Default;
    }

    /// <summary>[malleus-hud] A CSS generic family (<c>serif</c>, <c>sans-serif</c>, <c>monospace</c>, <c>cursive</c>, <c>fantasy</c>,
    /// <c>system-ui</c>) resolves to the platform face a browser uses for it (Chrome on macOS: Times, Helvetica, Courier …),
    /// not to <see cref="Default"/>.</summary>
    private static (FontFace Face, string Family)? GenericFamily(string name, int weight, bool italic)
    {
        string[]? sys = name.ToLowerInvariant() switch
        {
            "serif" => new[] { "Times", "Times New Roman", "Liberation Serif", "DejaVu Serif" },
            "sans-serif" => new[] { "Helvetica", "Arial", "Liberation Sans", "DejaVu Sans" },
            "monospace" => new[] { "Courier", "Courier New", "Menlo", "Liberation Mono", "DejaVu Sans Mono" },
            "cursive" => new[] { "Apple Chancery", "Comic Sans MS" },
            "fantasy" => new[] { "Papyrus", "Impact" },
            "system-ui" => new[] { "SF Pro", "Helvetica Neue", "Segoe UI", "Ubuntu" },
            _ => null,
        };
        if (sys == null)
            return null;
        foreach (var fam in sys)
        if (FindFamily(fam, weight, italic) is { } f)
            return (f, fam);
        return null;
    }

    /// <summary>The face in <paramref name="face"/>'s registered group closest to
    /// <paramref name="weight"/> — how <c>&lt;b&gt;</c> in rich text finds the bold cut.</summary>
    public static FontFace VariantOf(FontFace face, int weight, bool italic = false)
    {
        foreach (var g in _named.Values)
            if (g.Faces.Contains(face) && g.Faces.Count > 1)
                return Nearest(g, weight, italic);
        return face;
    }

    private static Group DefaultGroup()
    {
        _ = Default;
        return _named["default"];
    }

    private static FontFace Nearest(Group g, int weight, bool italic)
    {
        FontFace? best = null;
        int bestScore = int.MaxValue;
        foreach (var f in g.Faces)
        {
            int s = Math.Abs(f.Weight - weight) + (f.Italic != italic ? 1000 : 0);
            // Prefer the heavier face on ties above 400 and the lighter one below (CSS fallback order).
            if (s == bestScore && best != null && (weight > 400 ? f.Weight > best.Weight : f.Weight < best.Weight))
                best = f;
            if (s < bestScore)
            {
                bestScore = s;
                best = f;
            }
        }
        return best ?? Default;
    }

    // ── system lookup ────────────────────────────────────────────────────────

    /// <summary>Find a face by family name (and weight/italic) on disk. Cached; null if absent.</summary>
    public static FontFace? FindFamily(string family, int weight = 400, bool italic = false)
    {
        string key = $"{family}|{weight}|{italic}";
        if (_byFamily.TryGetValue(key, out var cached))
            return cached;
        FontFace? result = null;
        string norm = FontNames.Normalize(family);
        if (norm.Length > 0)
        {
            FontFace? best = null;
            int bestScore = int.MaxValue;
            foreach (var file in FileIndex())
            {
                string fn = FontNames.Normalize(Path.GetFileNameWithoutExtension(file));
                if (!fn.StartsWith(norm, StringComparison.Ordinal) && !norm.StartsWith(fn, StringComparison.Ordinal))
                    continue;
                var f = PickFaceInFile(file, norm, weight, italic, out int score);
                if (f != null && score < bestScore)
                {
                    best = f;
                    bestScore = score;
                }
                if (bestScore == 0)
                    break;
            }
            result = best;
        }
        _byFamily[key] = result;
        return result;
    }

    private static FontFace? PickFaceInFile(string file, string? normFamily, int weight, bool italic)
        => PickFaceInFile(file, normFamily, weight, italic, out _);

    private static unsafe FontFace? PickFaceInFile(string file, string? normFamily, int weight, bool italic, out int bestScore)
    {
        bestScore = int.MaxValue;
        byte[] data;
        try
        {
            data = File.ReadAllBytes(file);
        }
        catch { return null; }
        int count;
        fixed (byte* p = data)
            count = Math.Max(1, StbTrueType.stbtt_GetNumberOfFonts(p));
        int bestIndex = -1;
        for (int i = 0; i < count && i < 64; i++)
        {
            string? fam, sub;
            fixed (byte* p = data)
            {
                int off = StbTrueType.stbtt_GetFontOffsetForIndex(p, i);
                if (off < 0)
                    continue;
                var info = new StbTrueType.stbtt_fontinfo();
                if (StbTrueType.stbtt_InitFont(info, p, off) == 0)
                    continue;
                fam = FontFace.ReadName(info, 1);
                sub = FontFace.ReadName(info, 2) ?? "Regular";
                // Typographic family/subfamily (ids 16/17) are more precise when present.
                var fam16 = FontFace.ReadName(info, 16);
                var sub17 = FontFace.ReadName(info, 17);
                if (fam16 != null)
                    fam = fam16;
                if (sub17 != null)
                    sub = sub17;
            }
            bool exact = true;
            if (normFamily != null && fam != null)
            {
                var nf = FontNames.Normalize(fam);
                if (nf != normFamily && !(nf.StartsWith(normFamily) && nf.Length <= normFamily.Length + 4))
                    continue;
                exact = nf == normFamily;
            }
            int w = FontNames.WeightOf(sub);
            bool it = FontNames.IsItalic(sub);
            int score = Math.Abs(w - weight) + (it != italic ? 1000 : 0)
                      + (exact ? 0 : 2000)   // [malleus-dread] the family itself beats a longer one it prefixes ("Helvetica" ≠ "Helvetica Neue", "SF NS" ≠ "SF NS Mono")
                      + (sub.Contains("Condensed", StringComparison.OrdinalIgnoreCase) ? 300 : 0)
                      + (sub.Contains("Narrow", StringComparison.OrdinalIgnoreCase) ? 300 : 0);
            if (score < bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }
        if (bestIndex < 0)
            return null;
        return TryCreate(normFamily ?? Path.GetFileNameWithoutExtension(file), file, bestIndex, out var f) ? f : null;
    }

    private static readonly Dictionary<string, FontFace> _created = new();

    /// <summary>[dom-text] The face <paramref name="index"/> of a font file the system fallback picked (shared per file + index).</summary>
    /// <paramref name="quiet"/>: no console line when the file cannot be read (the caller has another way to draw it).
    internal static FontFace? FallbackFile(string path, int index, bool quiet = false)
    {
        lock (_created)
            return TryCreate(Path.GetFileNameWithoutExtension(path), path, index, out var f, quiet) ? f : null;
    }

    private static bool TryCreate(string name, string path, int index, out FontFace face, bool quiet = false)
    {
        string key = path + "#" + index;
        if (_created.TryGetValue(key, out face!))
            return true;
        try
        {
            face = new FontFace(name, path, index);
            _created[key] = face;
            return true;
        }
        catch (Exception e)
        {
            if (!quiet)
                Console.Error.WriteLine($"[fonts] {path}#{index}: {e.Message}");
            face = null!;
            return false;
        }
    }

    private static bool LooksLikePath(string s)
        => s.Contains('/') || s.Contains('\\') || s.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)
           || s.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveFile(string path)
    {
        if (File.Exists(path))
            return Path.GetFullPath(path);
        foreach (var dir in LocalDirs())
        {
            var p = Path.Combine(dir, path);
            if (File.Exists(p))
                return p;
            p = Path.Combine(dir, Path.GetFileName(path));
            if (File.Exists(p))
                return p;
        }
        return null;
    }

    private static IEnumerable<string> LocalCandidates(string stem)
    {
        foreach (var dir in LocalDirs())
            foreach (var ext in new[] { ".ttf", ".otf" })
            {
                var p = Path.Combine(dir, stem + ext);
                if (File.Exists(p))
                    yield return p;
            }
    }

    private static IEnumerable<string> LocalDirs()
    {
        foreach (var s in SearchPaths)
            yield return s;
        yield return Path.Combine(Directory.GetCurrentDirectory(), "assets", "fonts");
        yield return Path.Combine(AppContext.BaseDirectory, "assets", "fonts");
    }

    private static IEnumerable<string> SystemDirs()
    {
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

    private static List<string> FileIndex()
    {
        if (_fileIndex != null)
            return _fileIndex;
        var list = new List<string>();
        var seen = new HashSet<string>();
        foreach (var dir in LocalDirs().Concat(SystemDirs()))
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
        _fileIndex = list;
        return list;
    }

    private static void AddDefaultFallbacks()
    {
        foreach (var fam in new[] { "Apple Symbols", "Arial Unicode MS", "Arial Unicode", "DejaVu Sans", "Segoe UI Symbol", "Noto Sans Symbols" })
        {
            var f = FindFamily(fam);
            if (f != null && !_fallbacks.Contains(f))
                _fallbacks.Add(f);
            if (_fallbacks.Count >= 2)
                break;
        }
    }

    private static void Warn(string key, string msg)
    {
        if (_warned.Add(key))
            Console.Error.WriteLine(msg);
    }
}

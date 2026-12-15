using System.Text.RegularExpressions;
using BdvEngine.Dom.Typography;

namespace BdvEngine.Web;

/// <summary>
/// Web fonts of a page (Google Fonts <c>&lt;link&gt;</c>s and <c>@import</c>s): the engine can't download them, so each family
/// is mapped to (1) a bundled font file — a .ttf / .otf named after the family in the project's <c>fonts/</c>,
/// <c>public/fonts/</c>, <c>assets/fonts/</c>, <c>public/assets/fonts/</c>, the engine's <c>assets/fonts/</c> or <c>BDV_WEBFONTS</c>
/// (path list) — loaded under the family name with all its weights; else (2) an installed family of that name; else (3) a
/// fallback of the same style (<see cref="Fallbacks"/>, registered as a <see cref="FontRegistry.Aliases"/> entry). One line per
/// family is printed: <c>[web] font 'Cinzel' 600,700,900 → fallback 'Copperplate'</c>.
/// </summary>
public static class WebFonts
{
    /// <summary>Family → installed families to use instead, in order (first installed wins).</summary>
    public static readonly Dictionary<string, string[]> Fallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Alegreya"] = new[] { "Georgia" },
        ["Alegreya SC"] = new[] { "Copperplate", "Georgia" },
        ["Cinzel"] = new[] { "Trajan Pro", "Copperplate", "Optima" },
        ["Cinzel Decorative"] = new[] { "Copperplate", "Optima" },
        ["Cormorant"] = new[] { "Cormorant Garamond", "Garamond", "Baskerville", "Hoefler Text", "Georgia" },
        ["Cormorant Garamond"] = new[] { "Garamond", "Baskerville", "Hoefler Text", "Georgia" },
        ["EB Garamond"] = new[] { "Garamond", "Baskerville", "Hoefler Text", "Georgia" },
        ["Lora"] = new[] { "Georgia" },
        ["Crimson Text"] = new[] { "Baskerville", "Hoefler Text", "Georgia" },
        ["Crimson Pro"] = new[] { "Baskerville", "Hoefler Text", "Georgia" },
        ["Merriweather"] = new[] { "Georgia" },
        ["Playfair Display"] = new[] { "Didot", "Bodoni 72", "Georgia" },
        ["Libre Baskerville"] = new[] { "Baskerville", "Georgia" },
        ["PT Serif"] = new[] { "PT Serif", "Georgia" },
        ["IM Fell English"] = new[] { "Hoefler Text", "Palatino", "Georgia" },
        ["MedievalSharp"] = new[] { "Luminari", "Trattatello", "Palatino" },
        ["Uncial Antiqua"] = new[] { "Luminari", "Trattatello", "Papyrus" },
        ["Pirata One"] = new[] { "Luminari", "Trattatello" },
        ["Almendra"] = new[] { "Luminari", "Palatino" },
        ["Fredoka"] = new[] { "Arial Rounded MT Bold", "Avenir Next" },
        ["Fredoka One"] = new[] { "Arial Rounded MT Bold", "Avenir Next" },
        ["Nunito"] = new[] { "Arial Rounded MT Bold", "Avenir Next" },
        ["Lilita One"] = new[] { "Arial Rounded MT Bold", "Impact" },
        ["Luckiest Guy"] = new[] { "Impact" },
        ["Bangers"] = new[] { "Impact" },
        ["Oswald"] = new[] { "DIN Condensed", "Arial Narrow", "Impact" },
        ["Bebas Neue"] = new[] { "DIN Condensed", "Impact" },
        ["Anton"] = new[] { "Impact", "DIN Condensed" },
        ["Teko"] = new[] { "DIN Condensed", "Arial Narrow" },
        ["Barlow Condensed"] = new[] { "DIN Condensed", "Arial Narrow" },
        ["Special Elite"] = new[] { "American Typewriter", "Courier New" },
        ["Permanent Marker"] = new[] { "Marker Felt", "Chalkboard SE" },
        ["Caveat"] = new[] { "Bradley Hand", "Noteworthy", "Chalkboard SE" },
        ["Patrick Hand"] = new[] { "Noteworthy", "Chalkboard SE" },
        ["Indie Flower"] = new[] { "Noteworthy", "Chalkboard SE" },
        ["Gloria Hallelujah"] = new[] { "Chalkboard SE", "Noteworthy" },
        ["Pacifico"] = new[] { "Snell Roundhand", "Brush Script MT", "Apple Chancery" },
        ["Dancing Script"] = new[] { "Snell Roundhand", "Apple Chancery" },
        ["Great Vibes"] = new[] { "Snell Roundhand", "Savoye LET" },
        ["VT323"] = new[] { "Andale Mono", "Menlo", "Courier New" },
        ["Press Start 2P"] = new[] { "Andale Mono", "Menlo" },
        ["Share Tech Mono"] = new[] { "Menlo", "Andale Mono" },
        ["Orbitron"] = new[] { "Futura", "Avenir Next" },
        ["Audiowide"] = new[] { "Futura", "Avenir Next" },
        ["Exo 2"] = new[] { "Futura", "Avenir Next" },
        ["Rajdhani"] = new[] { "DIN Alternate", "Avenir Next Condensed" },
        ["Roboto"] = new[] { "Helvetica Neue", "Helvetica" },
        ["Inter"] = new[] { "Helvetica Neue", "Helvetica" },
        ["Open Sans"] = new[] { "Helvetica Neue", "Helvetica" },
        ["Lato"] = new[] { "Helvetica Neue", "Helvetica" },
        ["Montserrat"] = new[] { "Avenir Next", "Helvetica Neue" },
        ["Poppins"] = new[] { "Avenir Next", "Helvetica Neue" },
        ["Raleway"] = new[] { "Avenir Next", "Helvetica Neue" },
        ["Rubik"] = new[] { "Avenir Next", "Helvetica Neue" },
        ["Work Sans"] = new[] { "Avenir Next", "Helvetica Neue" },
        ["Source Sans 3"] = new[] { "Helvetica Neue", "Helvetica" },
        ["Roboto Mono"] = new[] { "Menlo", "Courier New" },
        ["JetBrains Mono"] = new[] { "Menlo", "Courier New" },
        ["Fira Code"] = new[] { "Menlo", "Courier New" },
        ["Source Code Pro"] = new[] { "Menlo", "Courier New" },
        ["IBM Plex Mono"] = new[] { "Menlo", "Courier New" },
        ["Space Mono"] = new[] { "Menlo", "Courier New" },
    };

    /// <summary>What each requested family resolved to (family → description), for reports and tests.</summary>
    public static readonly Dictionary<string, string> Report = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsGoogleFontsUrl(string url) => url.Contains("fonts.googleapis.com/css", StringComparison.OrdinalIgnoreCase);

    /// <summary>Map every family of a Google Fonts stylesheet URL (<c>css2?family=A:wght@400;700&amp;family=B</c>, or the
    /// older <c>css?family=A:400,700|B</c>).</summary>
    public static void FromGoogleFontsUrl(string url)
    {
        int q = url.IndexOf('?');
        if (q < 0)
            return;
        foreach (var part in url[(q + 1)..].Replace("&amp;", "&").Split('&'))
        {
            if (!part.StartsWith("family=", StringComparison.Ordinal))
                continue;
            var val = Uri.UnescapeDataString(part[7..].Replace('+', ' '));
            foreach (var spec in val.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                var (name, cuts) = ParseFamily(spec);
                if (name.Length > 0)
                    Map(name, cuts);
            }
        }
        FontRegistry.Invalidate();
    }

    private static (string name, List<(int w, bool i)> cuts) ParseFamily(string spec)
    {
        int c = spec.IndexOf(':');
        string name = (c < 0 ? spec : spec[..c]).Trim();
        var cuts = new List<(int, bool)>();
        if (c >= 0)
        {
            var axes = spec[(c + 1)..];
            int at = axes.IndexOf('@');
            if (at >= 0)
            {
                // css2: ital,wght@0,400;1,700  |  wght@400;700  |  wght@200..900
                var names = axes[..at].Split(',');
                int wi = Array.IndexOf(names, "wght"), ii = Array.IndexOf(names, "ital");
                foreach (var t in axes[(at + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var v = t.Split(',');
                    int w = 400;
                    bool it = false;
                    if (wi >= 0 && wi < v.Length)
                        int.TryParse(v[wi].Split("..")[0], out w);
                    if (ii >= 0 && ii < v.Length)
                        it = v[ii].Trim() == "1";
                    cuts.Add((w, it));
                }
            }
            else
                foreach (var t in axes.Split(',', StringSplitOptions.RemoveEmptyEntries))   // css v1: 400,700italic,400i
                {
                    var m = Regex.Match(t.Trim(), @"^(\d*)(i|italic)?$");
                    if (m.Success)
                        cuts.Add((m.Groups[1].Value.Length > 0 ? int.Parse(m.Groups[1].Value) : 400, m.Groups[2].Success));
                }
        }
        if (cuts.Count == 0)
            cuts.Add((400, false));
        return (name, cuts);
    }

    /// <summary>Make <paramref name="family"/> usable in CSS (see the class summary) and print what it maps to.</summary>
    public static void Map(string family, IReadOnlyList<(int weight, bool italic)> cuts)
    {
        if (Report.ContainsKey(family))
            return;
        string want = string.Join(",", cuts.Select(c => c.weight + (c.italic ? "i" : "")).Distinct());
        string result;
        var files = BundledFiles(family);
        if (files.Count > 0)
        {
            var loaded = new List<string>();
            foreach (var f in files)
            {
                try
                {
                    var face = Fonts.LoadFile(family, f);
                    loaded.Add(face.Weight + (face.Italic ? "i" : ""));
                }
                catch (Exception e) { Console.Error.WriteLine($"[web] font file {f}: {e.Message}"); }
            }
            FontRegistry.Aliases.Remove(family);
            result = $"bundled {string.Join(",", loaded.Distinct())} ({Rel(Path.GetDirectoryName(files[0])!)})";
        }
        else if (Canvas2D.FamilyExists(family) && !IsAliasOnly(family))
            result = "installed";
        else if (Environment.GetEnvironmentVariable("BDV_WEBFONTS_NO_ATLAS") != "1" && AtlasDirsFor(family) is { } atlasDirs
                 && LoadAtlases(family, atlasDirs) is { Count: > 0 } atlasCuts)
        {
            // a Chrome glyph-atlas export of the family: Chrome's own glyph rasters and metrics
            FontRegistry.Aliases.Remove(family);
            Canvas2D.ForgetFamily(family);
            result = $"Chrome glyph atlas {string.Join(",", atlasCuts)} ({string.Join(" + ", atlasDirs.Select(Rel))})";
        }
        else
        {
            var cands = Fallbacks.TryGetValue(family, out var l) ? l : Guess(family);
            var fb = cands.FirstOrDefault(Canvas2D.FamilyExists);
            if (fb != null)
            {
                FontRegistry.Aliases[family] = new[] { family }.Concat(cands).ToArray();
                result = $"fallback '{fb}'";
            }
            else
                result = "not available (the CSS font-family list falls back)";
        }
        Report[family] = result;
        Console.WriteLine($"[web] font '{family}' {want} → {result}");
    }

    private static bool IsAliasOnly(string family) => !Fonts.Has(family) && Fonts.FindFamily(family) == null;

    private static string[] Guess(string family)
    {
        if (Regex.IsMatch(family, @"Mono|Code", RegexOptions.IgnoreCase))
            return new[] { "Menlo", "Courier New" };
        if (family.EndsWith(" SC", StringComparison.Ordinal))
            return new[] { "Copperplate", "Georgia" };
        if (Regex.IsMatch(family, @"Script|Hand|Marker|Brush", RegexOptions.IgnoreCase))
            return new[] { "Noteworthy", "Snell Roundhand" };
        if (Regex.IsMatch(family, @"Sans|Grotesk|Gothic", RegexOptions.IgnoreCase))
            return new[] { "Helvetica Neue", "Helvetica" };
        if (Regex.IsMatch(family, @"Serif|Garamond|Text|Book|Antiqua|Slab", RegexOptions.IgnoreCase))
            return new[] { "Georgia" };
        return Array.Empty<string>();
    }

    // ── where bundled fonts live ─────────────────────────────────────────────────

    private static List<string>? _searchDirs;

    /// <summary>Font folders searched for bundled files, in order.</summary>
    public static IReadOnlyList<string> SearchDirs()
    {
        if (_searchDirs != null)
            return _searchDirs;
        var l = new List<string>();
        var pd = WebApp.ProjectDir;
        if (pd.Length > 0)
        foreach (var d in new[] { "fonts", "public/fonts", "assets/fonts", "public/assets/fonts" })
            l.Add(Path.Combine(pd, d));
        foreach (var d in (Environment.GetEnvironmentVariable("BDV_WEBFONTS") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            l.Add(d);
        if (EngineRoot() is { } root)
            l.Add(Path.Combine(root, "assets", "fonts"));
        l.Add(Path.Combine(AppContext.BaseDirectory, "assets", "fonts"));
        return _searchDirs = l.Where(Directory.Exists).Select(Path.GetFullPath).Distinct().ToList();
    }

    private static List<string> BundledFiles(string family)
    {
        string norm = Norm(family);
        foreach (var dir in SearchDirs())
        {
            var hits = Directory.EnumerateFiles(dir).Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                .Where(f => MatchesFamily(Norm(Path.GetFileNameWithoutExtension(f)), norm)).OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (hits.Count > 0)
                return hits;
        }
        return new List<string>();
    }

    /// <summary>"Cinzel-Bold" / "Cinzel[wght]" / "Cinzel" match Cinzel; "CinzelDecorative-Bold" doesn't.</summary>
    private static bool MatchesFamily(string fileNorm, string famNorm)
    {
        if (!fileNorm.StartsWith(famNorm, StringComparison.Ordinal))
            return false;
        var rest = fileNorm[famNorm.Length..];
        return rest.Length == 0 || Regex.IsMatch(rest, @"^(wght|ital|variablefont|regular|bold|italic|light|medium|semibold|black|extrabold|extralight|thin|heavy|book|\d|_)");
    }

    private static string Norm(string s) => new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>The Chrome glyph-atlas exports of the family (the multi-size coverage format <see cref="AtlasFontFace"/> loads):
    /// the engine's own <c>assets/ui_fonts/</c> (web fonts the tsnet games use, exported from Chrome with
    /// assets/ui_fonts/export/export_fonts.mjs) and the examples' <c>src/Examples/*/assets/ui_fonts/</c> (hand ports). Used
    /// when no font file is bundled or installed (<c>BDV_WEBFONTS_NO_ATLAS=1</c>: skip, use the fallback family).</summary>
    private static List<string>? AtlasDirsFor(string family)
    {
        if (EngineRoot() is not { } root)
            return null;
        var dirs = new List<string>();
        var own = Path.Combine(root, "assets", "ui_fonts");
        if (Directory.Exists(own))
            dirs.Add(own);
        var ex = Path.Combine(root, "src", "Examples");
        if (Directory.Exists(ex))
            foreach (var dir in Directory.EnumerateDirectories(ex).OrderBy(d => d, StringComparer.Ordinal))
            {
                var uf = Path.Combine(dir, "assets", "ui_fonts");
                if (Directory.Exists(uf))
                    dirs.Add(uf);
            }
        var hits = dirs.Where(d => Directory.EnumerateFiles(d, "*.json").Any(f => string.Equals(AtlasFamily(f), family, StringComparison.OrdinalIgnoreCase))).ToList();
        return hits.Count > 0 ? hits : null;
    }

    /// <summary>Load every atlas JSON of <paramref name="family"/> in <paramref name="dirs"/> under the family name (a cut found
    /// in an earlier folder wins); the cuts loaded.</summary>
    private static List<string> LoadAtlases(string family, List<string> dirs)
    {
        var cuts = new List<string>();
        foreach (var dir in dirs)
            foreach (var f in Directory.EnumerateFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
            {
                if (!string.Equals(AtlasFamily(f), family, StringComparison.OrdinalIgnoreCase))
                    continue;
                var cut = AtlasCut(f);
                if (cut != null && cuts.Contains(cut))
                    continue;
                try
                {
                    var face = Fonts.LoadAtlas(family, f);
                    cuts.Add(face.Weight + (face.Italic ? "i" : ""));
                }
                catch (Exception e) { Console.Error.WriteLine($"[web] font atlas {f}: {e.Message}"); }
            }
        cuts.Sort(StringComparer.Ordinal);
        return cuts;
    }

    /// <summary>"700" / "400i" of an atlas JSON (from its head), or null.</summary>
    private static string? AtlasCut(string jsonFile)
    {
        string head;
        using (var r = new StreamReader(jsonFile))
        {
            var buf = new char[400];
            int n = r.Read(buf, 0, buf.Length);
            head = new string(buf, 0, n);
        }
        var w = Regex.Match(head, @"""weight""\s*:\s*(\d+)");
        var it = Regex.Match(head, @"""italic""\s*:\s*(true|false)");
        return w.Success ? w.Groups[1].Value + (it.Success && it.Groups[1].Value == "true" ? "i" : "") : null;
    }

    /// <summary>The <c>"family"</c> an atlas JSON declares (read from its head), or null.</summary>
    private static string? AtlasFamily(string jsonFile)
    {
        string head;
        using (var r = new StreamReader(jsonFile))
        {
            var buf = new char[400];
            int n = r.Read(buf, 0, buf.Length);
            head = new string(buf, 0, n);
        }
        var m = Regex.Match(head, @"""family""\s*:\s*""'?([^""']+)'?""");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? _root;
    private static bool _rootSearched;

    /// <summary>The engine repository (the folder holding <c>src/BdvEngine/BdvEngine.csproj</c>) above the app or the working
    /// directory, or null.</summary>
    internal static string? EngineRoot()
    {
        if (_rootSearched)
            return _root;
        _rootSearched = true;
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "src", "BdvEngine", "BdvEngine.csproj")))
                    return _root = d.FullName;
        return null;
    }

    private static string Rel(string path)
    {
        var root = EngineRoot();
        return root != null && path.StartsWith(root + Path.DirectorySeparatorChar) ? path[(root.Length + 1)..] : path;
    }
}

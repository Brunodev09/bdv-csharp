namespace BdvEngine;

// [dom] Chrome-on-macOS font fallback for characters the CSS font list does not have. [dom-text] CoreTextFallback asks CoreText
// itself (as Blink does); the tables below are what is used when it cannot be asked. Blink asks CoreText
// (CTFontCreateForString) which walks the primary font's cascade list; the orders below reproduce what Chrome picks on
// macOS (measured glyph by glyph against Chrome: Georgia / Copperplate / Lora use the default cascade, Helvetica /
// SF / Lucida Grande their own). Fonts that are not installed are skipped, then the engine's generic fallbacks apply.
public sealed partial class Canvas2D
{
    private readonly record struct FallbackFont(string Family, string? Path = null, int Index = 0, string? BoldPath = null, int BoldIndex = 0);

    private const string Hiragino = "/System/Library/Fonts/ヒラギノ明朝 ProN.ttc";
    private const string HiraginoSansW3 = "/System/Library/Fonts/ヒラギノ角ゴシック W3.ttc", HiraginoSansW6 = "/System/Library/Fonts/ヒラギノ角ゴシック W6.ttc";

    // [dom-text] STIX Two Math closes both lists: Chrome draws symbols no earlier font has from it (U+23FB ⏻: 0.787 em, measured
    // 12.594 px at 16 px Helvetica / 8.672 px at 11 px IBM Plex Mono)
    // default cascade (serif and most other Latin primaries)
    private static readonly FallbackFont[] _cascadeDefault =
    {
        new("Arial"), new("Lucida Grande"), new("Songti SC"), new("Hiragino Mincho ProN", Hiragino, 0, Hiragino, 1),
        new("Menlo"), new("AppleMyungjo"), new("Apple Symbols"), new("Arial Unicode MS"), new("STIX Two Math"),
    };

    // Helvetica / Helvetica Neue / SF / Lucida Grande
    private static readonly FallbackFont[] _cascadeSans =
    {
        new("Lucida Grande"), new("Hiragino Sans", HiraginoSansW3, 0, HiraginoSansW6, 0), new("Apple SD Gothic Neo"),
        new("Menlo"), new("Apple Symbols"), new("Arial Unicode MS"), new("STIX Two Math"),
    };

    private static readonly FallbackFont _zapf = new("Zapf Dingbats"), _appleSymbols = new("Apple Symbols"), _myungjo = new("AppleMyungjo");

    private static readonly Dictionary<(string, bool), FontFace?> _fallbackFaces = new();
    private static readonly Dictionary<(FontFace, int), (FontFace face, int glyph)> _fallbackPick = new();

    private static FontFace? FallbackFace(in FallbackFont f, bool bold)
    {
        lock (_fallbackFaces)
        {
            if (_fallbackFaces.TryGetValue((f.Family, bold), out var face))
                return face;
            try
            {
                string? path = bold && f.BoldPath != null ? f.BoldPath : f.Path;
                int index = bold && f.BoldPath != null ? f.BoldIndex : f.Index;
                if (path != null)
                    face = File.Exists(path) ? new FontFace(f.Family, path, index) : null;
                else
                {
                    face = Fonts.FindFamily(f.Family, bold ? 700 : 400, false);
                    if (face != null && !string.Equals(face.Family, f.Family, StringComparison.OrdinalIgnoreCase))
                        face = null;
                }
            }
            catch { face = null; }
            _fallbackFaces[(f.Family, bold)] = face;
            return face;
        }
    }

    private static bool SansCascade(FontFace primary)
    {
        string fam = (primary is VariationFace v ? v.Base : primary).Family ?? "";
        return fam.StartsWith("Helvetica", StringComparison.OrdinalIgnoreCase) || fam.StartsWith(".SF", StringComparison.Ordinal)
            || fam.StartsWith("SF ", StringComparison.Ordinal) || fam is "System Font" or "Lucida Grande";
    }

    /// <summary>The face Chrome on macOS falls back to for <paramref name="cp"/> when <paramref name="primary"/> lacks it
    /// (null when no cascade font has it).</summary>
    private static FontFace? ChromeFallback(FontFace primary, int cp, out int glyph)
    {
        glyph = 0;
        if (!OperatingSystem.IsMacOS())
            return null;
        lock (_fallbackPick)
        {
            if (_fallbackPick.TryGetValue((primary, cp), out var hit))
            {
                glyph = hit.glyph;
                return hit.face;
            }
        }
        // [dom-text] ask CoreText as Chrome does (CTFontCreateForString on the primary font); the tables below only when it cannot be asked
        if (CoreTextFallback.TryPick(primary, cp, out var ctFace, out int ctGlyph))
        {
            lock (_fallbackPick)
                _fallbackPick[(primary, cp)] = (ctFace!, ctGlyph);
            glyph = ctGlyph;
            return ctFace;
        }
        bool bold = primary.Weight >= 600;
        bool sans = SansCascade(primary);
        FontFace? found = null;
        bool Try(in FallbackFont f, ref int g)
        {
            var face = FallbackFace(f, bold);
            if (face == null)
                return false;
            int gi = GlyphIndex(face, cp);
            if (gi == 0)
                return false;
            found = face;
            g = gi;
            return true;
        }
        int gl = 0;
        // per-range preferences CoreText applies ahead of the cascade order
        bool done = false;
        if (cp is >= 0x2700 and <= 0x27BF && !(sans && cp == 0x2713))
            done = Try(_zapf, ref gl);
        if (!done && (cp is >= 0x2200 and <= 0x22FF or 0x2610 or 0x2611))
            done = Try(_appleSymbols, ref gl);
        if (!done && !sans && cp is >= 0x25A3 and <= 0x25A9 or 0x25C8)
            done = Try(_myungjo, ref gl);
        if (!done)
            foreach (var f in sans ? _cascadeSans : _cascadeDefault)
                if (Try(f, ref gl))
                {
                    done = true;
                    break;
                }
        if (!done)
        {
            found = null;
            gl = 0;
        }
        lock (_fallbackPick)
            _fallbackPick[(primary, cp)] = (found!, gl);
        glyph = gl;
        return found;
    }
}

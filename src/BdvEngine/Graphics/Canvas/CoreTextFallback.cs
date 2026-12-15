using System.Runtime.InteropServices;
using System.Text;
using StbTrueTypeSharp;

namespace BdvEngine;

/// <summary>
/// [dom-text] Chrome's system font fallback on macOS, asked of CoreText the way Blink does
/// (<c>FontCache::PlatformFallbackFontForCharacter</c>, font_cache_mac.mm): the primary font of the element / canvas as a
/// <c>CTFont</c> (made from its own file or, for a web font, its bytes), <c>CTFontCreateForString</c> with the character, the
/// <c>LastResort</c> answer dropped. The face CoreText picks is mapped back to its file (and face of a collection, by PostScript
/// name) and read like any other face. Null when CoreText is not there (not macOS) or the font cannot be handed to it; the
/// caller then uses its measured cascade tables.
/// </summary>
internal static unsafe class CoreTextFallback
{
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CT = "/System/Library/Frameworks/CoreText.framework/CoreText";

    [StructLayout(LayoutKind.Sequential)]
    private struct CFRange
    {
        public nint Location, Length;
    }

    [DllImport(CF)] private static extern nint CFStringCreateWithCharacters(nint alloc, char* chars, nint len);
    [DllImport(CF)] private static extern nint CFStringGetLength(nint s);
    [DllImport(CF)] private static extern void CFStringGetCharacters(nint s, CFRange range, char* buffer);
    [DllImport(CF)] private static extern void CFRelease(nint cf);
    [DllImport(CF)] private static extern nint CFDataCreate(nint alloc, byte* bytes, nint length);
    [DllImport(CF)] private static extern nint CFURLCreateFromFileSystemRepresentation(nint alloc, byte* buffer, nint length, byte isDirectory);
    [DllImport(CF)] private static extern byte CFURLGetFileSystemRepresentation(nint url, byte resolveAgainstBase, byte* buffer, nint maxLength);
    [DllImport(CF)] private static extern nint CFArrayGetCount(nint array);
    [DllImport(CF)] private static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(CT)] private static extern nint CTFontManagerCreateFontDescriptorsFromURL(nint url);
    [DllImport(CT)] private static extern nint CTFontManagerCreateFontDescriptorsFromData(nint data);
    [DllImport(CT)] private static extern nint CTFontDescriptorCopyAttribute(nint descriptor, nint attribute);
    [DllImport(CT)] private static extern nint CTFontCreateWithFontDescriptor(nint descriptor, double size, nint matrix);
    [DllImport(CT)] private static extern nint CTFontCreateForString(nint currentFont, nint str, CFRange range);
    [DllImport(CT)] private static extern nint CTFontCopyAttribute(nint font, nint attribute);
    [DllImport(CT)] private static extern nint CTFontCopyPostScriptName(nint font);
    [DllImport(CT)] private static extern nint CTFontCopyFamilyName(nint font);

    private static readonly object _sync = new();
    private static bool _tried, _ok;
    private static nint _kName, _kUrl;
    private static readonly Dictionary<FontFace, nint> _ctFonts = new();                 // primary face → its CTFont (kept)
    private static readonly Dictionary<(string path, string ps), FontFace?> _faces = new(); // CoreText's pick → engine face

    /// <summary>When the env var <c>BDV_CT_FALLBACK=0</c> is set the measured tables are used instead (A/B).</summary>
    public static readonly bool Enabled = OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("BDV_CT_FALLBACK") != "0";

    private static bool Init()
    {
        if (_tried)
            return _ok;
        _tried = true;
        try
        {
            var ct = NativeLibrary.Load(CT);
            _kName = *(nint*)NativeLibrary.GetExport(ct, "kCTFontNameAttribute");
            _kUrl = *(nint*)NativeLibrary.GetExport(ct, "kCTFontURLAttribute");
            _ok = _kName != 0 && _kUrl != 0;
        }
        catch { _ok = false; }
        return _ok;
    }

    /// <summary>What CoreText falls back to for <paramref name="cp"/> from <paramref name="primary"/>: the face and its glyph,
    /// (null, 0) when it has nothing (LastResort); false when CoreText could not be asked.</summary>
    public static bool TryPick(FontFace primary, int cp, out FontFace? face, out int glyph)
    {
        face = null;
        glyph = 0;
        if (!Enabled)
            return false;
        lock (_sync)
        {
            if (!Init())
                return false;
            nint font = CtFontOf(primary);
            if (font == 0)
                return false;
            Span<char> u = stackalloc char[2];
            int n = cp >= 0x10000 ? 2 : 1;
            if (n == 2)
            {
                u[0] = (char)(0xD800 + ((cp - 0x10000) >> 10));
                u[1] = (char)(0xDC00 + ((cp - 0x10000) & 0x3FF));
            }
            else
                u[0] = (char)cp;
            nint str;
            fixed (char* p = u)
                str = CFStringCreateWithCharacters(0, p, n);
            if (str == 0)
                return false;
            nint sub = 0;
            try
            {
                sub = CTFontCreateForString(font, str, new CFRange { Location = 0, Length = n });
                if (sub == 0)
                    return true;
                string? ps = CopyString(CTFontCopyPostScriptName(sub));
                if (ps == null || ps == "LastResort")
                    return true;
                string? path = UrlPath(CTFontCopyAttribute(sub, _kUrl));
                if (path == null)
                    return true;
                face = FaceFor(path, ps, CopyString(CTFontCopyFamilyName(sub)), sub);
                if (face == null)
                    return true;
                if (Dom.Typography.ColorGlyphs.Emoji is { } emoji && string.Equals(emoji.Path, face.Path, StringComparison.Ordinal) && emoji.FaceIndex == face.FaceIndex)
                    face = emoji;   // the canonical emoji face: text draws it as colour glyphs
                glyph = FontRegistryGlyph(face, cp);
                if (glyph == 0)
                    face = null;
                return true;
            }
            finally
            {
                if (sub != 0)
                    CFRelease(sub);
                CFRelease(str);
            }
        }
    }

    private static int FontRegistryGlyph(FontFace f, int cp)
    {
        var info = f.TtfInfo;
        if (f is CoreTextFace cf)
            return cf.GlyphOf(cp);
        return info == null ? (f.HasGlyph(cp) ? cp : 0) : StbTrueType.stbtt_FindGlyphIndex(info, cp);
    }

    /// <summary>The CTFont of an engine face: from its file (the descriptor whose PostScript name is the face's), or for a web
    /// font from its sfnt bytes. A variable instance uses its base face. 0 when CoreText cannot read it.</summary>
    private static nint CtFontOf(FontFace face)
    {
        if (face is VariationFace v)
            face = v.Base;
        if (_ctFonts.TryGetValue(face, out var f))
            return f;
        f = 0;
        nint descs = 0;
        try
        {
            if (File.Exists(face.Path))
            {
                var bytes = Encoding.UTF8.GetBytes(Path.GetFullPath(face.Path));
                nint url;
                fixed (byte* b = bytes)
                    url = CFURLCreateFromFileSystemRepresentation(0, b, bytes.Length, 0);
                if (url != 0)
                {
                    descs = CTFontManagerCreateFontDescriptorsFromURL(url);
                    CFRelease(url);
                }
            }
            else if (face.TtfData is { Length: > 0 } data)
            {
                nint cfd;
                fixed (byte* b = data)
                    cfd = CFDataCreate(0, b, data.Length);
                if (cfd != 0)
                {
                    descs = CTFontManagerCreateFontDescriptorsFromData(cfd);
                    CFRelease(cfd);
                }
            }
            if (descs != 0)
            {
                nint count = CFArrayGetCount(descs);
                string? want = face.TtfInfo is { } info ? FontFace.ReadName(info, 6) : null;
                nint pick = 0;
                for (nint i = 0; i < count && want != null; i++)
                {
                    nint d = CFArrayGetValueAtIndex(descs, i);
                    if (CopyString(CTFontDescriptorCopyAttribute(d, _kName)) == want)
                    {
                        pick = d;
                        break;
                    }
                }
                if (pick == 0 && count > 0)
                    pick = CFArrayGetValueAtIndex(descs, Math.Min(face.FaceIndex, (int)count - 1));
                if (pick != 0)
                    f = CTFontCreateWithFontDescriptor(pick, 16, 0);
            }
        }
        catch { f = 0; }
        finally { if (descs != 0) CFRelease(descs); }
        _ctFonts[face] = f;
        return f;
    }

    /// <summary>The engine face for CoreText's pick: the file's face whose PostScript name it is (a collection's faces are opened
    /// one by one — mapped, not read — until it matches), cached.</summary>
    private static FontFace? FaceFor(string path, string ps, string? family, nint ctFont)
    {
        if (_faces.TryGetValue((path, ps), out var hit))
            return hit;
        FontFace? face = null, first = null, sameFamily = null;
        try
        {
            for (int i = 0; i < 64; i++)
            {
                var f = Fonts.FallbackFile(path, i, quiet: true);   // [fonts] unreadable: CoreTextFace below
                if (f == null)
                    break;
                first ??= f;
                if (f.TtfInfo is { } info)
                {
                    if (FontFace.ReadName(info, 6) == ps)
                    {
                        face = f;
                        break;
                    }
                    // a named instance of a variable face (PingFangSC-Regular in PingFangSC-Medium's file): its family's face
                    if (sameFamily == null && family != null && (FontFace.ReadName(info, 16) ?? FontFace.ReadName(info, 1)) == family
                        && FontFace.ReadName(info, 6) is { } n6 && !n6.StartsWith('.'))
                        sameFamily = f;
                }
                if (!path.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".otc", StringComparison.OrdinalIgnoreCase))
                    break;
            }
            face ??= sameFamily ?? first;
        }
        catch { face = null; }
        // [fonts] a file stb_truetype cannot read (PingFang UI: Apple's hvgl outlines, no glyf / CFF on macOS 27): draw CoreText's
        // own font through CoreText, as Chrome does, instead of dropping the character
        if (face == null)
        {
            try
            {
                face = CoreTextFace.Create(ctFont, path, ps, family);
            }
            catch { face = null; }
            if (face == null)
                Console.Error.WriteLine($"[fonts] {path}: {ps} cannot be read or drawn through CoreText");
        }
        _faces[(path, ps)] = face;
        return face;
    }

    private static string? CopyString(nint s)
    {
        if (s == 0)
            return null;
        try
        {
            int n = (int)CFStringGetLength(s);
            if (n <= 0 || n > 4096)
                return n == 0 ? "" : null;
            var buf = new char[n];
            fixed (char* b = buf)
                CFStringGetCharacters(s, new CFRange { Location = 0, Length = n }, b);
            return new string(buf);
        }
        finally { CFRelease(s); }
    }

    private static string? UrlPath(nint url)
    {
        if (url == 0)
            return null;
        try
        {
            byte* buf = stackalloc byte[4096];
            if (CFURLGetFileSystemRepresentation(url, 1, buf, 4096) == 0)
                return null;
            int n = 0;
            while (n < 4096 && buf[n] != 0)
                n++;
            return Encoding.UTF8.GetString(buf, n);
        }
        finally { CFRelease(url); }
    }
}

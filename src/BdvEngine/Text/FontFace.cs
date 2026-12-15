using System.Runtime.InteropServices;
using Silk.NET.OpenGL;
using StbTrueTypeSharp;

namespace BdvEngine;

/// <summary>One baked glyph of a <see cref="FontFace"/>: metrics in BASE pixels
/// (<see cref="FontFace.BaseSize"/>) plus where its distance field sits in the atlas.</summary>
public sealed class GlyphInfo
{
    public int Codepoint;
    public int GlyphIndex;
    public FontFace Face = null!;
    /// <summary>Horizontal advance in base px.</summary>
    public float Advance;
    /// <summary>Offset of the bitmap's top-left from the pen position (base px, Y down).</summary>
    public float XOff, YOff;
    /// <summary>Bitmap size in atlas pixels (includes the SDF padding).</summary>
    public int W, H;
    public int AtlasX, AtlasY;
    public bool Empty => W == 0 || H == 0;

    // ── atlas faces (AtlasFontFace): fixed UVs on a page, quad size in base px ──
    /// <summary>Quad size in base px when it differs from the bitmap size (atlas faces); &lt; 0 = use W/H.</summary>
    internal float QuadW = -1, QuadH = -1;
    internal float U0, V0, U1, V1;
    internal bool FixedUv;
    /// <summary>Texture rect on its atlas page (atlas faces; 0 for lazily baked TTF glyphs).</summary>
    public (float U0, float V0, float U1, float V1) AtlasUv => (U0, V0, U1, V1);
    /// <summary>Texture page the glyph lives on (atlas faces); null = the face's own SDF atlas.</summary>
    internal AtlasPage? Page;
    /// <summary>Atlas pixels per base px (atlas faces) — pixel fonts snap to whole atlas pixels.</summary>
    internal float AtlasPxPerBase = 1f;
}

/// <summary>How a face's glyph textures encode the glyph shape (what the UI shader does with them).</summary>
public enum GlyphEncoding : byte
{
    /// <summary>Single-channel signed distance field (TTF faces, msdf-atlas-gen <c>sdf</c>/<c>psdf</c>).</summary>
    Sdf = 0,
    /// <summary>Multi-channel SDF (msdf-atlas-gen <c>msdf</c>/<c>mtsdf</c>): median of RGB.</summary>
    Msdf = 1,
    /// <summary>Plain coverage bitmap (BMFont, pre-rendered web fonts, pixel fonts): alpha = ink.</summary>
    Coverage = 2,
    /// <summary>[malleus-fonts] A <see cref="GlyphCache"/> mask (R8 coverage from the outline at the exact device size).</summary>
    Mask = 3,
}

/// <summary>
/// A TTF/OTF/TTC face rasterised as a <b>signed distance field</b> atlas. One atlas serves every
/// size: text is crisp from ~9px to 100px+, at any DPI, and outlines / glows / soft shadows come
/// from the same texture for free. Glyphs are baked lazily the first time they're used, so any
/// codepoint the font has works (accents, symbols, CJK) without declaring ranges.
///
/// <para>Load through <see cref="Fonts"/> rather than directly:
/// <c>Fonts.Load("display", "Luminari")</c>, <c>Fonts.Load("body", "Avenir Next", weight: 600)</c>,
/// <c>Fonts.LoadFile("pixel", "assets/fonts/MyFont.ttf")</c>.</para>
///
/// <para>Construction touches no GL, so measuring text works headless; the atlas texture is
/// created/updated the first time it is bound for drawing.</para>
/// </summary>
public class FontFace
{
    /// <summary>Pixel size the distance field is baked at.</summary>
    public const float BaseSize = 48f;
    /// <summary>Distance-field reach in base px beyond the glyph edge. Bounds the widest outline /
    /// glow: at 16px text that's ~3.3 display px.</summary>
    public const int Padding = 10;
    private const byte OnEdge = 128;
    private const float PixelDistScale = 128f / Padding;

    /// <summary>Registry name (e.g. "display") — what styles refer to.</summary>
    public string Name
    {
        get; internal set;
    }
    /// <summary>Family as stored in the font's name table (e.g. "Avenir Next").</summary>
    public string Family
    {
        get;
    }
    /// <summary>Sub-family as stored in the name table (e.g. "Demi Bold Italic").</summary>
    public string SubFamily
    {
        get;
    }
    /// <summary>CSS-style weight inferred from the sub-family (400 regular, 700 bold, ...).</summary>
    public int Weight
    {
        get; private set;
    }
    public bool Italic
    {
        get; private set;
    }
    public string Path
    {
        get;
    }
    public int FaceIndex
    {
        get;
    }

    /// <summary>Base-size metrics in px (Descent is negative, as in the font).</summary>
    public float Ascent
    {
        get; protected set;
    }
    public float Descent
    {
        get; protected set;
    }
    public float LineGap
    {
        get; protected set;
    }
    /// <summary>The font's natural line height as a multiple of the font size (CSS <c>normal</c>).</summary>
    public float NormalLineHeight => (Ascent - Descent + LineGap) / BaseSize;

    /// <summary>Glyphs not in this face are looked up here (then in <see cref="Fonts.Fallbacks"/>).</summary>
    public FontFace? Fallback;

    /// <summary>[wyrdmark-ui] CSS <c>@font-face { unicode-range }</c>: the codepoints this face is used for (null = all). A face with a
    /// range is not a member of its family's weight group: it is attached to the family's faces (<see cref="RangeFaces"/>), and text
    /// in the family takes the codepoints it covers from it (the last declared range face that covers a codepoint wins, as in CSS).</summary>
    public (int Lo, int Hi)[]? UnicodeRange
    {
        get; internal set;
    }
    /// <summary>[wyrdmark-ui] Faces of this face's family declared with a <c>unicode-range</c> (declaration order; null = none).</summary>
    public FontFace[]? RangeFaces
    {
        get; internal set;
    }
    /// <summary>[wyrdmark-ui] Is <paramref name="cp"/> inside this face's unicode-range (always true without one)?</summary>
    public bool InRange(int cp)
    {
        var r = UnicodeRange;
        if (r == null)
            return true;
        for (int i = 0; i < r.Length; i++)
        if (cp >= r[i].Lo && cp <= r[i].Hi)
            return true;
        return false;
    }
    /// <summary>[wyrdmark-ui] The face that draws <paramref name="cp"/> for text set in this face: the last range face covering it,
    /// else this face. Allocation-free.</summary>
    public FontFace ForCodepoint(int cp)
    {
        var rf = RangeFaces;
        if (rf == null)
            return this;
        for (int i = rf.Length - 1; i >= 0; i--)
        if (rf[i].InRange(cp))
            return rf[i];
        return this;
    }

    private GlyphRendering _rendering = Fonts.DefaultRendering;
    /// <summary>[malleus-fonts] How this TTF face's glyphs are drawn: one SDF atlas for every size (default), or coverage masks
    /// rasterised from the outlines at the exact device size (<see cref="GlyphRendering.Outline"/>, <see cref="GlyphCache"/>:
    /// the way a browser draws text). Atlas faces ignore it. New faces take <see cref="Fonts.DefaultRendering"/>.</summary>
    public GlyphRendering Rendering
    {
        get => _hasTtf || this is VariationFace ? _rendering : GlyphRendering.Sdf;
        set
        {
            if (_rendering == value)
                return;
            _rendering = value;
            ClearGlyphCache();
            _byId.Clear();
        }
    }
    /// <summary>[malleus-fonts] Shape text with the font's OpenType tables (<see cref="OpenTypeLayout"/>: ligatures, contextual
    /// alternates, GPOS / kern-table kerning — Chrome's defaults) in UI layout and canvas text. New faces take
    /// <see cref="Fonts.DefaultShaping"/>.</summary>
    public bool Shaping { get; set; } = Fonts.DefaultShaping;
    /// <summary>[malleus-fonts] Vertical metrics as Blink uses them: ascent and descent rounded to whole pixels at the font
    /// size (SimpleFontData), so line boxes and baselines land where Chrome puts them. New faces take <see cref="Fonts.DefaultShaping"/>.</summary>
    public bool BrowserMetrics { get; set; } = Fonts.DefaultShaping;
    internal bool DrawsMasks => _rendering == GlyphRendering.Outline && (_hasTtf || this is VariationFace);

    // [malleus-memdiet] the face reads its file through a read-only memory map (clean file pages: not in the process's footprint;
    // Arial Unicode, a default fallback, is 22 MB) — the bytes as an array only for the OpenType / kern parsers (TtfData, lazy)
    private readonly bool _hasTtf;
    private byte[]? _ttf;
    private GCHandle _pin;
    private readonly StbTrueType.stbtt_fontinfo _info = new();
    private readonly float _scale;

    /// <summary>How this face's glyph textures encode shapes (TTF faces: <see cref="GlyphEncoding.Sdf"/>).</summary>
    public virtual GlyphEncoding Encoding => GlyphEncoding.Sdf;
    /// <summary>Pixel font: nearest filtering, glyphs snapped to whole device pixels and scaled by whole
    /// multiples of the atlas pixel (see <see cref="AtlasFontFace.Pixel"/>).</summary>
    public virtual bool IsPixelFont => false;

    private readonly GlyphInfo?[] _ascii = new GlyphInfo?[256];
    private readonly Dictionary<int, GlyphInfo?> _glyphs = new();
    private readonly Dictionary<int, GlyphInfo> _byId = new();   // [malleus-fonts] shaped glyphs by glyph id
    private readonly Dictionary<long, float> _kern = new();

    // atlas (single channel distance values)
    private byte[] _atlas;
    private int _atlasW = 1024, _atlasH = 512;
    private int _penX = 1, _penY = 1, _rowH;
    private bool _dirty;
    private uint _tex;
    private int _texW, _texH;

    public virtual int AtlasWidth => _atlasW;
    public virtual int AtlasHeight => _atlasH;
    /// <summary>Number of glyphs baked so far.</summary>
    public int BakedGlyphs => _glyphs.Count;

    /// <summary>For subclasses that are not backed by a TTF file (<see cref="AtlasFontFace"/>).</summary>
    protected FontFace(string name, string family, string subFamily, int weight, bool italic, string path)
    {
        Name = name;
        Family = family;
        SubFamily = subFamily;
        Weight = weight;
        Italic = italic;
        Path = path;
        FaceIndex = 0;
        _hasTtf = false;
        _atlas = Array.Empty<byte>();
        _atlasW = 1;
        _atlasH = 1;
    }

    /// <summary>[malleus-fonts] A face whose CSS weight / style are declared (an <c>@font-face</c> rule), not read from the name table.</summary>
    internal FontFace(string name, string path, int faceIndex, int? weight, bool? italic) : this(name, path, faceIndex)
    {
        if (weight is int w)
            Weight = w;
        if (italic is bool it)
            Italic = it;
    }

    internal unsafe FontFace(string name, string path, int faceIndex)
    {
        Name = name;
        Path = path;
        FaceIndex = faceIndex;
        // [malleus-perf3] the faces of one file (a .ttc collection) share its bytes; [malleus-memdiet] mapped, not read
        byte* data = MappedTtf(path);
        if (data == null)
        {
            _ttf = SharedTtf(path);
            _pin = GCHandle.Alloc(_ttf, GCHandleType.Pinned);
            data = (byte*)_pin.AddrOfPinnedObject();
        }
        _hasTtf = true;
        int offset = StbTrueType.stbtt_GetFontOffsetForIndex(data, faceIndex);
        if (offset < 0 || StbTrueType.stbtt_InitFont(_info, data, offset) == 0)
        {
            if (_pin.IsAllocated)
                _pin.Free();
            throw new InvalidDataException($"FontFace: '{path}' face {faceIndex} is not a font stb_truetype can read.");
        }
        _scale = StbTrueType.stbtt_ScaleForMappingEmToPixels(_info, BaseSize);
        int asc, desc, gap;
        StbTrueType.stbtt_GetFontVMetrics(_info, &asc, &desc, &gap);
        Ascent = asc * _scale;
        Descent = desc * _scale;
        LineGap = gap * _scale;

        Family = ReadName(_info, 1) ?? System.IO.Path.GetFileNameWithoutExtension(path);
        SubFamily = ReadName(_info, 2) ?? "Regular";
        Weight = FontNames.WeightOf(SubFamily);
        Italic = FontNames.IsItalic(SubFamily);

        // [malleus-perf3] the SDF atlas (1024 × 512 bytes) is allocated by the first glyph baked into it or the first bind
        // (EnsureAtlas): faces drawn from outlines (GlyphCache masks) and faces read only for metrics never bake one
        _atlas = Array.Empty<byte>();
    }

    /// <summary>[malleus-perf3] The SDF atlas's pixels, allocated (zeroed, at the current size) on first use.</summary>
    private void EnsureAtlas()
    {
        if (_hasTtf && _atlas.Length < _atlasW * _atlasH)
            _atlas = new byte[_atlasW * _atlasH];
    }

    // [malleus-perf3] TTF bytes by path, shared by every face read from the same file (each face of a collection read the
    // whole file again: two 4.8 MB copies of one .ttc). Weak: a file's bytes go when no face holds them.
    private static readonly Dictionary<string, WeakReference<byte[]>> _ttfByPath = new(StringComparer.Ordinal);

    /// <summary>[dom-text] A face read from sfnt bytes in memory (a decoded WOFF / WOFF2 web font) under a key that is not a file
    /// path (e.g. the font URL + "#sfnt"): the face holds the bytes.</summary>
    internal static FontFace FromBytes(string name, string key, byte[] sfnt, int? weight, bool? italic)
    {
        lock (_ttfByPath)
            _ttfByPath[key] = new WeakReference<byte[]>(sfnt);
        var f = new FontFace(name, key, 0, weight, italic);
        GC.KeepAlive(sfnt);
        return f;
    }

    private static byte[] SharedTtf(string path)
    {
        lock (_ttfByPath)
        {
            if (_ttfByPath.TryGetValue(path, out var wr) && wr.TryGetTarget(out var b))
                return b;
            b = File.ReadAllBytes(path);
            _ttfByPath[path] = new WeakReference<byte[]>(b);
            return b;
        }
    }

    /// <summary>The TTF bytes this face was read from (null for atlas faces) — what
    /// <see cref="FontAtlasBaker"/> rasterises from. [malleus-memdiet] Read into an array on first ask (the glyphs come from the
    /// mapped file).</summary>
    internal byte[]? TtfData => _hasTtf ? _ttf ??= SharedTtf(Path) : null;
    internal StbTrueType.stbtt_fontinfo? TtfInfo => _hasTtf ? _info : null;

    /// <summary>[dom-text] The bytes of the file this face reads (the mapped file, else its pinned array) without copying a
    /// mapped file into memory (Apple Color Emoji is ~180 MB): pointer + length, valid for the life of the face.</summary>
    internal unsafe (nint Ptr, long Length) FileBytes()
    {
        if (!_hasTtf)
            return (0, 0);
        lock (_maps)
        if (_maps.TryGetValue(Path, out var m))
            return (m.Ptr, m.Len);
        if (_pin.IsAllocated && _ttf != null)
            return (_pin.AddrOfPinnedObject(), _ttf.Length);
        return (0, 0);
    }

    // [malleus-memdiet] one read-only map per font file, for the life of the process (faces are never unloaded); null when the
    // file cannot be mapped (the face then reads it into an array, as before). BDV_FONT_MAP=0: never map (A/B).
    private static readonly Dictionary<string, (System.IO.MemoryMappedFiles.MemoryMappedFile File, System.IO.MemoryMappedFiles.MemoryMappedViewAccessor View, nint Ptr, long Len)> _maps = new(StringComparer.Ordinal);
    private static readonly bool MapFonts = Environment.GetEnvironmentVariable("BDV_FONT_MAP") != "0";
    private static unsafe byte* MappedTtf(string path)
    {
        if (!MapFonts)
            return null;
        lock (_maps)
        {
            if (_maps.TryGetValue(path, out var m))
                return (byte*)m.Ptr;
            try
            {
                // [dom-text] a symlinked font (/Library/Fonts/Arial Unicode.ttf → /System/…): FileInfo.Length is the link's own
                // size, and mapping that many bytes made stb read past the view (access violation) — map the target
                var fi = new FileInfo(path);
                if (fi.LinkTarget != null && fi.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
                    fi = target;
                long len = fi.Length;
                if (len <= 0)
                    return null;
                var mf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(fi.FullName, FileMode.Open, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
                var view = mf.CreateViewAccessor(0, len, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
                byte* p = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                p += view.PointerOffset;
                _maps[path] = (mf, view, (nint)p, len);
                return p;
            }
            catch { return null; }
        }
    }

    ~FontFace()
    {
        if (_pin.IsAllocated)
            _pin.Free();
    }

    /// <summary>Glyph for a codepoint, baking it on first use. Falls back through
    /// <see cref="Fallback"/> and <see cref="Fonts.Fallbacks"/>; returns null only if nothing has it
    /// (the layout then substitutes '?').</summary>
    public GlyphInfo? GetGlyph(int cp)
    {
        if (!_hasTtf)
            return GetGlyphNoTtf(cp);
        if ((uint)cp < 256)
        {
            var a = _ascii[cp];
            if (a != null)
                return a;
        }
        else if (_glyphs.TryGetValue(cp, out var cached))
            return cached;

        var g = BakeOwn(cp);
        if (g == null)
        {
            if (Fallback != null && Fallback != this)
                g = Fallback.GetOwnGlyph(cp);
            if (g == null)
                foreach (var f in Fonts.Fallbacks)
                {
                    if (f == this)
                        continue;
                    g = f.GetOwnGlyph(cp);
                    if (g != null)
                        break;
                }
        }
        if ((uint)cp < 256)
            _ascii[cp] = g;
        _glyphs[cp] = g;
        return g;
    }

    /// <summary>GetGlyph for faces without a TTF: own table, then <see cref="Fallback"/> and
    /// <see cref="Fonts.Fallbacks"/> (unless the subclass says otherwise), cached like the TTF path.</summary>
    private GlyphInfo? GetGlyphNoTtf(int cp)
    {
        if ((uint)cp < 256)
        {
            var a = _ascii[cp];
            if (a != null)
                return a;
        }
        else if (_glyphs.TryGetValue(cp, out var cached))
            return cached;
        var g = LookupOwnGlyph(cp);
        if (g == null && UseFallbackFaces)
        {
            if (Fallback != null && Fallback != this)
                g = Fallback.GetOwnGlyph(cp);
            if (g == null)
                foreach (var f in Fonts.Fallbacks)
                {
                    if (f == this)
                        continue;
                    g = f.GetOwnGlyph(cp);
                    if (g != null)
                        break;
                }
        }
        g ??= MissingGlyph(cp);
        if ((uint)cp < 256)
            _ascii[cp] = g;
        _glyphs[cp] = g;
        return g;
    }

    /// <summary>Subclasses without a TTF: the face's own glyph for a codepoint, or null.</summary>
    protected virtual GlyphInfo? LookupOwnGlyph(int cp) => null;
    /// <summary>Subclasses: consult <see cref="Fallback"/> / <see cref="Fonts.Fallbacks"/> for missing glyphs.</summary>
    protected virtual bool UseFallbackFaces => true;
    /// <summary>Subclasses: what a codepoint no face has turns into (null = the layout's '?').</summary>
    protected virtual GlyphInfo? MissingGlyph(int cp) => null;

    /// <summary>Drop cached glyph lookups (a subclass changed its glyph table).</summary>
    protected void ClearGlyphCache()
    {
        Array.Clear(_ascii);
        _glyphs.Clear();
    }

    /// <summary>The glyph to DRAW for a layout glyph at a device-pixel size. Multi-size atlas faces swap
    /// in the page rendered closest to that size; everything else draws the layout glyph.</summary>
    internal virtual GlyphInfo DrawGlyph(GlyphInfo g, float devicePx) => g;

    /// <summary>Distance-field units (0..1 texture values) per display pixel at a font size — what
    /// outline widths, glow radii and synthetic bold are converted through for this face.</summary>
    public virtual float DistanceUnitsPerPixel(float displaySize) => SdfUnitsPerPixel(displaySize);

    /// <summary>True if this face itself (not a fallback) has the codepoint.</summary>
    public virtual bool HasGlyph(int cp) => _hasTtf && StbTrueType.stbtt_FindGlyphIndex(_info, cp) != 0;

    internal GlyphInfo? GetOwnGlyph(int cp)
    {
        if (!_hasTtf)
            return LookupOwnGlyph(cp);
        if ((uint)cp < 256 && _ascii[cp] != null && _ascii[cp]!.Face == this)
            return _ascii[cp];
        if (_glyphs.TryGetValue(cp, out var c) && c != null && c.Face == this)
            return c;
        var g = BakeOwn(cp);
        if (g != null)
            _glyphs[cp] = g;
        return g;
    }

    private unsafe GlyphInfo? BakeOwn(int cp)
    {
        int gi = StbTrueType.stbtt_FindGlyphIndex(_info, cp);
        if (gi == 0 && cp != ' ')
            return null;
        return BakeIndex(gi, cp);
    }

    /// <summary>[malleus-fonts] The glyph for a glyph id (what shaping substitutes: ligatures, alternates), cached.</summary>
    public GlyphInfo? GetGlyphById(int gid, int cp = -1)
    {
        if (!_hasTtf)
            return cp >= 0 ? GetGlyph(cp) : null;
        if (_byId.TryGetValue(gid, out var g))
            return g;
        if (cp >= 0 && GetOwnGlyph(cp) is { } byCp && byCp.GlyphIndex == gid && byCp.Face == this)
        {
            _byId[gid] = byCp;
            return byCp;
        }
        g = BakeIndex(gid, cp);
        if (g != null)
            _byId[gid] = g;
        return g;
    }

    private unsafe GlyphInfo? BakeIndex(int gi, int cp)
    {
        int adv, lsb;
        StbTrueType.stbtt_GetGlyphHMetrics(_info, gi, &adv, &lsb);
        var info = new GlyphInfo { Codepoint = cp, GlyphIndex = gi, Face = this, Advance = adv * _scale };
        if (cp == ' ' || cp == '\t' || StbTrueType.stbtt_IsGlyphEmpty(_info, gi) != 0)
            return info;
        if (DrawsMasks)
        {
            // [malleus-fonts] outline faces draw from GlyphCache masks: no SDF bake, a non-empty placeholder rect
            int x0, y0, x1, y1;
            if (StbTrueType.stbtt_GetGlyphBox(_info, gi, &x0, &y0, &x1, &y1) == 0)
                return info;
            info.W = Math.Max(1, (int)MathF.Ceiling((x1 - x0) * _scale));
            info.H = Math.Max(1, (int)MathF.Ceiling((y1 - y0) * _scale));
            info.XOff = x0 * _scale;
            info.YOff = -y1 * _scale;
            return info;
        }

        int w, h, xo, yo;
        byte* sdf = StbTrueType.stbtt_GetGlyphSDF(_info, _scale, gi, Padding, OnEdge, PixelDistScale, &w, &h, &xo, &yo);
        if (sdf == null || w <= 0 || h <= 0)
        {
            if (sdf != null)
                StbTrueType.stbtt_FreeSDF(sdf, null);
            return info;
        }
        if (!Allocate(w, h, out int ax, out int ay))
        {
            StbTrueType.stbtt_FreeSDF(sdf, null);
            return info;
        }
        for (int row = 0; row < h; row++)
            new ReadOnlySpan<byte>(sdf + row * w, w).CopyTo(_atlas.AsSpan((ay + row) * _atlasW + ax, w));
        StbTrueType.stbtt_FreeSDF(sdf, null);
        info.W = w;
        info.H = h;
        info.XOff = xo;
        info.YOff = yo;
        info.AtlasX = ax;
        info.AtlasY = ay;
        _dirty = true;
        return info;
    }

    /// <summary>Shelf-pack a w×h cell; grows the atlas (doubling height, then width) when full.</summary>
    private bool Allocate(int w, int h, out int x, out int y)
    {
        EnsureAtlas();   // [malleus-perf3]
        const int gap = 1;
        if (_penX + w + gap > _atlasW)
        {
            _penX = 1;
            _penY += _rowH + gap;
            _rowH = 0;
        }
        while (_penY + h + gap > _atlasH)
        {
            if (_atlasH >= 4096 && _atlasW >= 4096)
            {
                x = y = 0;
                return false;
            }
            Grow();
        }
        x = _penX;
        y = _penY;
        _penX += w + gap;
        if (h > _rowH)
            _rowH = h;
        return true;
    }

    private void Grow()
    {
        EnsureAtlas();   // [malleus-perf3]
        int nw = _atlasW, nh = _atlasH * 2;
        if (nh > 4096)
        {
            nh = _atlasH;
            nw = _atlasW * 2;
        }
        var n = new byte[nw * nh];
        for (int row = 0; row < _atlasH; row++)
            _atlas.AsSpan(row * _atlasW, _atlasW).CopyTo(n.AsSpan(row * nw, _atlasW));
        _atlas = n;
        _atlasW = nw;
        _atlasH = nh;
        _dirty = true;
    }

    /// <summary>Kerning between two codepoints, in base px (0 for most pairs).</summary>
    public virtual float Kerning(GlyphInfo a, GlyphInfo b)
    {
        if (a.Face != this || b.Face != this)
            return 0f;
        long key = ((long)a.GlyphIndex << 32) | (uint)b.GlyphIndex;
        if (_kern.TryGetValue(key, out var k))
            return k;
        k = StbTrueType.stbtt_GetGlyphKernAdvance(_info, a.GlyphIndex, b.GlyphIndex) * _scale;
        _kern[key] = k;
        return k;
    }

    /// <summary>Distance-field units per display pixel at a given font size — what outline widths
    /// and glow radii are converted through.</summary>
    public static float SdfUnitsPerPixel(float displaySize)
        => PixelDistScale / 255f * (BaseSize / MathF.Max(1f, displaySize));

    /// <summary>Upload pending glyphs (creating the texture on first use) and bind to a unit.</summary>
    internal virtual unsafe void BindAtlas(int unit)
    {
        var gl = Gfx.Ctx;
        if (gl == null)
            return;
        gl.ActiveTexture(TextureUnit.Texture0 + unit);
        if (_tex == 0)
        {
            _tex = gl.GenTexture();
            _texW = 0;
            _texH = 0;
        }
        gl.BindTexture(TextureTarget.Texture2D, _tex);
        if (_dirty || _texW != _atlasW || _texH != _atlasH)
        {
            EnsureAtlas();   // [malleus-perf3] (a face bound before any bake uploads its empty atlas, as before)
            gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            fixed (byte* p = _atlas)
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8, (uint)_atlasW, (uint)_atlasH, 0,
                    PixelFormat.Red, PixelType.UnsignedByte, p);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            _texW = _atlasW;
            _texH = _atlasH;
            _dirty = false;
        }
    }

    /// <summary>Pre-bake a set of characters (avoids a hitch the first time they show up).</summary>
    public void Prewarm(string chars)
    {
        foreach (var r in chars.EnumerateRunes())
            GetGlyph(r.Value);
    }

    public override string ToString() => $"{Name} ({Family} {SubFamily}, {Weight})";

    // ── name table ───────────────────────────────────────────────────────────

    internal static unsafe string? ReadName(StbTrueType.stbtt_fontinfo info, int nameId)
    {
        int len;
        // Windows / Unicode BMP / US English first: UTF-16BE.
        sbyte* p = StbTrueType.stbtt_GetFontNameString(info, &len, 3, 1, 0x409, nameId);
        if (p != null && len > 0)
        {
            var chars = new char[len / 2];
            for (int i = 0; i < chars.Length; i++)
                chars[i] = (char)(((byte)p[i * 2] << 8) | (byte)p[i * 2 + 1]);
            return new string(chars);
        }
        // Mac Roman.
        p = StbTrueType.stbtt_GetFontNameString(info, &len, 1, 0, 0, nameId);
        if (p != null && len > 0)
            return new string(p, 0, len, System.Text.Encoding.Latin1);
        return null;
    }
}

/// <summary>Helpers for mapping a font's sub-family string to CSS weights.</summary>
internal static class FontNames
{
    public static int WeightOf(string sub)
    {
        string s = sub.ToLowerInvariant().Replace(" ", "").Replace("-", "");
        if (s.Contains("thin") || s.Contains("hairline"))
            return 100;
        if (s.Contains("extralight") || s.Contains("ultralight"))
            return 200;
        if (s.Contains("light"))
            return 300;
        if (s.Contains("extrabold") || s.Contains("ultrabold"))
            return 800;
        if (s.Contains("black") || s.Contains("heavy"))
            return 900;
        if (s.Contains("semibold") || s.Contains("demibold") || s.Contains("demi"))
            return 600;
        if (s.Contains("bold"))
            return 700;
        if (s.Contains("medium"))
            return 500;
        return 400;
    }

    public static bool IsItalic(string sub)
    {
        string s = sub.ToLowerInvariant();
        return s.Contains("italic") || s.Contains("oblique");
    }

    /// <summary>A sub-family name for a weight / style ("Bold Italic").</summary>
    public static string SubFamilyFor(int weight, bool italic)
    {
        string w = weight switch
        {
            <= 150 => "Thin",
            <= 250 => "ExtraLight",
            <= 350 => "Light",
            <= 450 => "Regular",
            <= 550 => "Medium",
            <= 650 => "SemiBold",
            <= 750 => "Bold",
            <= 850 => "ExtraBold",
            _ => "Black",
        };
        if (!italic)
            return w;
        return w == "Regular" ? "Italic" : w + " Italic";
    }

    public static int ParseWeight(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (int.TryParse(s, out var w))
            return w;
        return s switch
        {
            "thin" => 100,
            "light" => 300,
            "normal" or "regular" => 400,
            "medium" => 500,
            "semibold" or "semi-bold" or "demibold" => 600,
            "bold" => 700,
            "extrabold" or "extra-bold" => 800,
            "black" or "heavy" => 900,
            "bolder" => 700,
            "lighter" => 300,
            _ => 400,
        };
    }

    public static string Normalize(string s)
    {
        Span<char> buf = stackalloc char[s.Length];
        int n = 0;
        foreach (var c in s)
        if (char.IsLetterOrDigit(c))
            buf[n++] = char.ToLowerInvariant(c);
        return new string(buf[..n]);
    }
}

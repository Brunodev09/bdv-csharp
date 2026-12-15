using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Silk.NET.OpenGL;
using StbImageSharp;

namespace BdvEngine;

/// <summary>
/// One texture page of a pre-rendered glyph atlas (an RGBA image, top-left origin). Decoded lazily on
/// first use, uploaded to GL lazily on first draw, so loading a font with many sizes is cheap until a
/// size is actually drawn.
/// </summary>
public sealed class AtlasPage
{
    public string? File
    {
        get;
    }
    private byte[]? _rgba;
    private int _w, _h;
    private uint _tex;
    private bool _uploadedNearest;
    private bool _failed;

    /// <summary>Glyph ink lives in alpha (coverage atlases); set at load for grey/opaque PNGs, which are
    /// converted to white + alpha.</summary>
    internal bool CoverageFromLuma;

    /// <summary>Nearest filtering (pixel fonts). Linear otherwise.</summary>
    public bool Nearest
    {
        get; set;
    }

    internal AtlasPage(string file)
    {
        File = file;
    }

    public AtlasPage(int width, int height, byte[] rgba)
    {
        _w = width;
        _h = height;
        _rgba = rgba;
    }

    public int Width
    {
        get
        {
            EnsureDecoded();
            return _w;
        }
    }
    public int Height
    {
        get
        {
            EnsureDecoded();
            return _h;
        }
    }
    /// <summary>The page pixels (RGBA8, top-left origin) — for CPU rasterisers and atlas writers.</summary>
    public byte[] Rgba
    {
        get
        {
            _cpuRead = true;
            EnsureDecoded();
            return _rgba ?? Array.Empty<byte>();
        }
    }
    /// <summary>[malleus-perf2] A CPU reader (a canvas drawing text, an atlas writer) asked for the pixels: they stay.</summary>
    private bool _cpuRead;
    /// <summary>[malleus-perf2] Drop the decoded pixels of file-backed pages once they are on the GPU (default on): a page
    /// is re-decoded from its PNG if a CPU reader ever asks (<see cref="Rgba"/>), and kept from then on. MALLEUS: 108 MB of
    /// RGBA copies of the UI fonts' atlases that only the GPU read.</summary>
    public static bool ReleaseAfterUpload = Environment.GetEnvironmentVariable("BDV_ATLAS_KEEP") != "1";
    public bool Failed
    {
        get
        {
            EnsureDecoded();
            return _failed;
        }
    }

    /// <summary>Width/height known from the metrics file, so layout never forces a decode.</summary>
    internal void SetDeclaredSize(int w, int h)
    {
        if (_rgba == null)
        {
            _w = w;
            _h = h;
        }
    }

    private void EnsureDecoded()
    {
        if (_rgba != null || _failed || File == null)
            return;
        if (_tex != 0 && !_cpuRead)
            return;   // [malleus-perf2] released after upload: only a CPU reader decodes it again
        try
        {
            using var fs = System.IO.File.OpenRead(File);
            var img = ImageResult.FromStream(fs, ColorComponents.RedGreenBlueAlpha);
            _w = img.Width;
            _h = img.Height;
            _rgba = img.Data;
            if (CoverageFromLuma)
                LumaToAlpha(_rgba);
        }
        catch (Exception e)
        {
            _failed = true;
            Console.Error.WriteLine($"[fonts] atlas page {File}: {e.Message}");
        }
    }

    /// <summary>White text with alpha = brightness (grey / opaque coverage PNGs).</summary>
    internal static void LumaToAlpha(byte[] rgba)
    {
        bool opaque = true;
        for (int i = 3; i < rgba.Length; i += 4)
        if (rgba[i] != 255)
        {
            opaque = false;
            break;
        }
        if (!opaque)
            return;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            byte l = rgba[i];
            rgba[i] = rgba[i + 1] = rgba[i + 2] = 255;
            rgba[i + 3] = l;
        }
    }

    internal unsafe void Bind(int unit)
    {
        var gl = Gfx.Ctx;
        if (gl == null)
            return;
        EnsureDecoded();
        gl.ActiveTexture(TextureUnit.Texture0 + unit);
        if (_tex == 0 && _rgba != null)
        {
            _tex = gl.GenTexture();
            gl.BindTexture(TextureTarget.Texture2D, _tex);
            gl.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
            fixed (byte* p = _rgba)
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)_w, (uint)_h, 0,
                    PixelFormat.Rgba, PixelType.UnsignedByte, p);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            _uploadedNearest = !Nearest;   // force the filter set below
            if (ReleaseAfterUpload && File != null && !_cpuRead)
                _rgba = null;   // [malleus-perf2] re-decodable from the file
        }
        gl.BindTexture(TextureTarget.Texture2D, _tex);
        if (_tex != 0 && _uploadedNearest != Nearest)
        {
            int f = (int)(Nearest ? TextureMinFilter.Nearest : TextureMinFilter.Linear);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, f);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, f);
            _uploadedNearest = Nearest;
        }
    }
}

/// <summary>One rendered size of an <see cref="AtlasFontFace"/>: its pixels-per-em, texture pages and
/// glyph rectangles. A BMFont file is one size; the Nova Roma style multi-size JSON holds many.</summary>
public sealed class AtlasSize
{
    /// <summary>Atlas pixels per em (BMFont <c>info size</c>, msdf-atlas-gen <c>atlas.size</c>).</summary>
    public float EmPx
    {
        get; internal set;
    }
    /// <summary>Distance-field range in atlas pixels (SDF / MSDF atlases); 0 for coverage bitmaps.</summary>
    public float DistanceRange
    {
        get; internal set;
    }
    public List<AtlasPage> Pages { get; } = new();
    internal readonly Dictionary<int, GlyphInfo> Glyphs = new();
    public int GlyphCount => Glyphs.Count;
    public IEnumerable<int> Codepoints => Glyphs.Keys;

    /// <summary>Where a glyph's bitmap is: page index, rectangle in atlas px, and the offset of the
    /// rectangle's top-left from the pen position on the baseline (atlas px, y down). For CPU
    /// rasterisers (compositing titles into images) and for atlas writers.</summary>
    public bool TryGetGlyph(int cp, out AtlasGlyphRect r)
    {
        r = default;
        if (!Glyphs.TryGetValue(cp, out var g))
            return false;
        int page = g.Page != null ? Math.Max(0, Pages.IndexOf(g.Page)) : 0;
        float k = g.AtlasPxPerBase;
        r = new AtlasGlyphRect(page, g.AtlasX, g.AtlasY, g.W, g.H, g.XOff * k, g.YOff * k, g.Advance * k);
        return true;
    }
}

/// <summary>A glyph's place in an atlas (see <see cref="AtlasSize.TryGetGlyph"/>). Offsets and advance
/// are in atlas pixels; <see cref="OffsetY"/> is from the baseline to the rectangle's top (negative
/// = above the baseline).</summary>
public readonly record struct AtlasGlyphRect(int Page, int X, int Y, int W, int H, float OffsetX, float OffsetY, float Advance);

/// <summary>
/// A font made from pre-rendered glyph atlases instead of a TTF — first-class wherever a
/// <see cref="FontFace"/> goes: CSS <c>font-family</c>, <see cref="TextStyle.Font"/>, rich text
/// <c>&lt;font=…&gt;</c>, fallbacks, and (bitmap atlases) the classic <see cref="Font"/> via
/// <see cref="Font.FromFace"/>. Load with <see cref="Fonts.LoadAtlas(string, string?, string, AtlasLoadOptions?)"/>.
/// <para>Formats: AngelCode BMFont (text <c>.fnt</c>, XML, JSON), msdf-atlas-gen JSON (<c>hardmask</c>/
/// <c>softmask</c> bitmaps, <c>sdf</c>/<c>psdf</c>, <c>msdf</c>/<c>mtsdf</c>), and the multi-size coverage
/// JSON the Nova Roma port exported from Chrome (<c>{ adv, kern, atlases: [{ size, file, glyphs }] }</c>).</para>
/// <para>Layout metrics (advances, kerning, ascent/descent) are in em and shared by every size; drawing
/// picks the atlas size closest to the device pixel size (bitmaps: the smallest at or above it), so text
/// measures the same at any DPI. <see cref="Pixel"/> turns on nearest filtering and whole-pixel
/// snapping for pixel fonts.</para>
/// </summary>
public sealed class AtlasFontFace : FontFace
{
    private readonly List<AtlasSize> _sizes = new();
    private readonly Dictionary<int, float> _advEm = new();
    private readonly Dictionary<long, float> _kernEm = new();
    private float _advSourceEmPx = -1;
    private GlyphEncoding _enc;
    private bool _pixel;
    private AtlasSize? _primary;

    public override GlyphEncoding Encoding => _enc;
    public override bool IsPixelFont => _pixel;

    /// <summary>Pixel font: nearest filtering, glyph origins snapped to device pixels, bitmaps scaled by a
    /// whole number of device pixels per atlas pixel. Use font sizes that are multiples of the native size.</summary>
    public bool Pixel
    {
        get => _pixel;
        set
        {
            _pixel = value;
            foreach (var s in _sizes)
            foreach (var p in s.Pages)
                p.Nearest = value;
        }
    }

    /// <summary>Look missing codepoints up in <see cref="FontFace.Fallback"/> / <see cref="Fonts.Fallbacks"/>
    /// (default). Off for fonts whose own design should show for every character.</summary>
    public bool SystemFallbacks { get; set; } = true;

    /// <summary>When set, a codepoint this face (and its fallbacks) lacks becomes an invisible glyph with
    /// this advance (em) instead of '?'. Pixel fonts use it for "unknown char = space".</summary>
    public float? MissingAdvanceEm
    {
        get; set;
    }

    /// <summary>The rendered sizes, smallest first.</summary>
    public IReadOnlyList<AtlasSize> Sizes => _sizes;

    /// <summary>Atlas-pixel line metrics of the font (em): ascent above the baseline (positive), descent
    /// below (positive), and the natural line height.</summary>
    public float AscentEm => Ascent / BaseSize;
    public float DescentEm => -Descent / BaseSize;

    internal AtlasFontFace(string name, string family, int weight, bool italic, GlyphEncoding enc, string path)
        : base(name, family, FontNames.SubFamilyFor(weight, italic), weight, italic, path)
    {
        _enc = enc;
    }

    /// <summary>Set the em-relative line metrics (ascent/descent positive, line gap ≥ 0).</summary>
    public void SetMetrics(float ascentEm, float descentEm, float lineGapEm = 0)
    {
        Ascent = ascentEm * BaseSize;
        Descent = -MathF.Abs(descentEm) * BaseSize;
        LineGap = MathF.Max(0, lineGapEm) * BaseSize;
    }

    /// <summary>Advance of a codepoint in em, or false when the face has no metrics for it.</summary>
    public bool TryAdvanceEm(int cp, out float em) => _advEm.TryGetValue(cp, out em);

    /// <summary>Advance in em (NaN when missing).</summary>
    public float AdvanceEm(int cp) => _advEm.TryGetValue(cp, out var a) ? a : float.NaN;

    /// <summary>Kerning between two codepoints in em (0 when the pair has none).</summary>
    public float KerningEm(int a, int b) => _kernEm.TryGetValue(((long)a << 32) | (uint)b, out var k) ? k : 0f;

    /// <summary>Number of kerning pairs.</summary>
    public int KerningPairs => _kernEm.Count;

    /// <summary>Set (or override) the em advance of a codepoint — for exported DOM metrics.</summary>
    public void SetAdvanceEm(int cp, float em)
    {
        _advEm[cp] = em;
        RefreshAdvance(cp);
    }

    /// <summary>Set a kerning pair (em).</summary>
    public void SetKerningEm(int a, int b, float em) => _kernEm[((long)a << 32) | (uint)b] = em;

    /// <summary>The size whose pages draw text at <paramref name="devicePx"/> device pixels per em.
    /// Bitmaps: the smallest size ≥ the target (minus a third of a pixel), else the largest — glyphs are
    /// only ever scaled down a little, never blown up. Distance fields: the largest (they scale freely).</summary>
    public AtlasSize? SizeFor(float devicePx)
    {
        if (_sizes.Count == 0)
            return null;
        if (_enc != GlyphEncoding.Coverage)
            return _sizes[^1];
        if (_pixel)
        {
            // pixel fonts: the native size that maps onto whole device pixels best (ties → the larger)
            AtlasSize? best = null;
            float bestErr = float.MaxValue;
            foreach (var s in _sizes)
            {
                if (s.EmPx > devicePx + 0.01f)
                    continue;
                float q = devicePx / s.EmPx;
                float err = MathF.Abs(q - MathF.Round(q));
                if (err <= bestErr + 1e-4f)
                {
                    bestErr = err;
                    best = s;
                }
            }
            return best ?? _sizes[0];
        }
        foreach (var s in _sizes)
            if (s.EmPx >= devicePx - 0.35f && !(s.Pages.Count > 0 && s.Pages[0].Failed))
                return s;
        for (int i = _sizes.Count - 1; i >= 0; i--)
            if (!(_sizes[i].Pages.Count > 0 && _sizes[i].Pages[0].Failed))
                return _sizes[i];
        return _sizes[^1];
    }

    /// <summary>Add a rendered size. Advances/kerning (em) from the largest size win for layout.</summary>
    public AtlasSize AddSize(float emPx, float distanceRange = 0)
    {
        var s = new AtlasSize { EmPx = emPx, DistanceRange = distanceRange };
        int i = 0;
        while (i < _sizes.Count && _sizes[i].EmPx <= emPx)
            i++;
        _sizes.Insert(i, s);
        return s;
    }

    /// <summary>Add a glyph to a size: bitmap rect on a page (atlas px), offset of the rect's top-left
    /// from the pen on the baseline (atlas px, y down), and advance (atlas px).</summary>
    public void AddGlyph(AtlasSize size, int cp, AtlasPage page, int x, int y, int w, int h,
                         float offsetX, float offsetY, float advance, bool advanceForLayout = true)
        => AddGlyphUv(size, cp, page, x, y, w, h, offsetX, offsetY, w, h, advance, advanceForLayout,
                      useRectUv: true, 0, 0, 0, 0);

    internal void AddGlyphUv(AtlasSize size, int cp, AtlasPage page, int x, int y, int w, int h,
                             float offsetX, float offsetY, float quadW, float quadH, float advance, bool advanceForLayout,
                             bool useRectUv, float u0, float v0, float u1, float v1)
    {
        if (!size.Pages.Contains(page))
        {
            size.Pages.Add(page);
            page.Nearest = _pixel;
        }
        float toBase = BaseSize / size.EmPx;
        var g = new GlyphInfo
        {
            Codepoint = cp,
            GlyphIndex = cp,
            Face = this,
            Advance = advance * toBase,
            XOff = offsetX * toBase,
            YOff = offsetY * toBase,
            W = w,
            H = h,
            AtlasX = x,
            AtlasY = y,
            QuadW = quadW * toBase,
            QuadH = quadH * toBase,
            FixedUv = true,
            Page = page,
            AtlasPxPerBase = size.EmPx / BaseSize,
        };
        if (useRectUv)
        {
            int pw = page.Width, ph = page.Height;
            g.U0 = x / (float)pw;
            g.V0 = y / (float)ph;
            g.U1 = (x + w) / (float)pw;
            g.V1 = (y + h) / (float)ph;
        }
        else
        {
            g.U0 = u0;
            g.V0 = v0;
            g.U1 = u1;
            g.V1 = v1;
        }
        size.Glyphs[cp] = g;
        if (advanceForLayout && (size.EmPx >= _advSourceEmPx || !_advEm.ContainsKey(cp)))
            _advEm[cp] = advance / size.EmPx;
        if (_primary == null || size.EmPx >= _primary.EmPx)
            _primary = size;
    }

    /// <summary>Call after adding a size's glyphs: marks which size's advances layout uses.</summary>
    internal void SealSize(AtlasSize s)
    {
        if (s.EmPx >= _advSourceEmPx)
            _advSourceEmPx = s.EmPx;
        if (_primary == null || s.EmPx >= _primary.EmPx)
            _primary = s;
        _layoutGlyphs.Clear();
        ClearGlyphCache();
    }

    private void RefreshAdvance(int cp)
    {
        _layoutGlyphs.Remove(cp);
        ClearGlyphCache();
    }

    private readonly Dictionary<int, GlyphInfo> _layoutGlyphs = new();

    protected override GlyphInfo? LookupOwnGlyph(int cp)
    {
        if (_primary == null)
            return null;
        if (_layoutGlyphs.TryGetValue(cp, out var lg))
            return lg;
        GlyphInfo? src = null;
        if (!_primary.Glyphs.TryGetValue(cp, out src))
            for (int i = _sizes.Count - 1; i >= 0 && src == null; i--)
                _sizes[i].Glyphs.TryGetValue(cp, out src);
        if (src == null)
        {
            if (!_advEm.TryGetValue(cp, out var em))
                return null;
            // metrics but no bitmap (spaces): an empty glyph
            src = new GlyphInfo { Codepoint = cp, GlyphIndex = cp, Face = this, Advance = em * BaseSize };
            _layoutGlyphs[cp] = src;
            return src;
        }
        if (_advEm.TryGetValue(cp, out var a) && MathF.Abs(a * BaseSize - src.Advance) > 1e-4f)
        {
            // layout advance from the shared em table, bitmap from the size
            var copy = Clone(src);
            copy.Advance = a * BaseSize;
            _layoutGlyphs[cp] = copy;
            return copy;
        }
        _layoutGlyphs[cp] = src;
        return src;
    }

    private static GlyphInfo Clone(GlyphInfo s) => new()
    {
        Codepoint = s.Codepoint,
        GlyphIndex = s.GlyphIndex,
        Face = s.Face,
        Advance = s.Advance,
        XOff = s.XOff,
        YOff = s.YOff,
        W = s.W,
        H = s.H,
        AtlasX = s.AtlasX,
        AtlasY = s.AtlasY,
        QuadW = s.QuadW,
        QuadH = s.QuadH,
        U0 = s.U0,
        V0 = s.V0,
        U1 = s.U1,
        V1 = s.V1,
        FixedUv = s.FixedUv,
        Page = s.Page,
        AtlasPxPerBase = s.AtlasPxPerBase,
    };

    protected override bool UseFallbackFaces => SystemFallbacks;

    protected override GlyphInfo? MissingGlyph(int cp)
        => MissingAdvanceEm is float em ? new GlyphInfo { Codepoint = cp, GlyphIndex = cp, Face = this, Advance = em * BaseSize } : null;

    public override bool HasGlyph(int cp)
    {
        if (_primary != null && _primary.Glyphs.ContainsKey(cp))
            return true;
        foreach (var s in _sizes)
        if (s.Glyphs.ContainsKey(cp))
            return true;
        return false;
    }

    public override float Kerning(GlyphInfo a, GlyphInfo b)
    {
        if (a.Face != this || b.Face != this || _kernEm.Count == 0)
            return 0f;
        return _kernEm.TryGetValue(((long)a.Codepoint << 32) | (uint)b.Codepoint, out var k) ? k * BaseSize : 0f;
    }

    internal override GlyphInfo DrawGlyph(GlyphInfo g, float devicePx)
    {
        if (g.Face != this || _sizes.Count <= 1 || _enc != GlyphEncoding.Coverage)
            return g;
        var s = SizeFor(devicePx);
        if (s == null || s == _primary)
            return g;
        return s.Glyphs.TryGetValue(g.Codepoint, out var dg) ? dg : g;
    }

    public override float DistanceUnitsPerPixel(float displaySize)
    {
        var s = _primary;
        if (s == null || s.DistanceRange <= 0)
            return 0f;
        return s.EmPx / (MathF.Max(1f, displaySize) * s.DistanceRange);
    }

    public override int AtlasWidth => _primary?.Pages.Count > 0 ? _primary.Pages[0].Width : 1;
    public override int AtlasHeight => _primary?.Pages.Count > 0 ? _primary.Pages[0].Height : 1;

    internal override void BindAtlas(int unit)
    {
        if (_primary?.Pages.Count > 0)
            _primary.Pages[0].Bind(unit);
    }

    public override string ToString()
        => $"{Name} ({Family} atlas, {_enc}{(_pixel ? ", pixel" : "")}, {_sizes.Count} size(s), {Weight}{(Italic ? " italic" : "")})";

    // ── merging (Fonts.LoadAtlas with an existing name) ────────────────────────

    internal void MergeFrom(AtlasFontFace o)
    {
        foreach (var s in o._sizes)
        {
            var mine = AddSize(s.EmPx, s.DistanceRange);
            mine.Pages.AddRange(s.Pages);
            foreach (var (cp, g) in s.Glyphs)
            {
                g.Face = this;
                mine.Glyphs[cp] = g;
            }
            if (s.EmPx >= _advSourceEmPx)
                foreach (var (cp, g) in s.Glyphs)
                    _advEm[cp] = g.Advance / BaseSize;
            SealSize(mine);
        }
        foreach (var (k, v) in o._kernEm)
            _kernEm.TryAdd(k, v);
        if (Ascent == 0 && Descent == 0)
        {
            Ascent = o.Ascent;
            Descent = o.Descent;
            LineGap = o.LineGap;
        }
        _layoutGlyphs.Clear();
        ClearGlyphCache();
    }
}

/// <summary>Options for <see cref="Fonts.LoadAtlas(string, string?, string, AtlasLoadOptions?)"/>.</summary>
public sealed class AtlasLoadOptions
{
    /// <summary>Pixel font (nearest + whole-pixel snapping).</summary>
    public bool Pixel;
    /// <summary>Override the glyph encoding the file declares (BMFont text files can't say they are SDF).</summary>
    public GlyphEncoding? Encoding;
    /// <summary>Distance range in atlas px for SDF BMFont files that don't declare one.</summary>
    public float DistanceRange = 4;
    /// <summary>Override weight / italic (otherwise from the file: BMFont bold/italic, JSON weight/italic).</summary>
    public int? Weight;
    public bool? Italic;
    /// <summary>Fall back to system fonts for missing glyphs (default true).</summary>
    public bool SystemFallbacks = true;
}

/// <summary>Readers for the atlas formats (see <see cref="AtlasFontFace"/>).</summary>
public static class FontAtlasLoader
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Parse a metrics file (format detected from its content) into a new face. Page images
    /// are resolved next to the metrics file; <paramref name="pngOverride"/> replaces page 0.</summary>
    public static AtlasFontFace Load(string name, string metricsPath, string? pngOverride = null, AtlasLoadOptions? opt = null)
    {
        opt ??= new AtlasLoadOptions();
        string text = File.ReadAllText(metricsPath);
        string dir = Path.GetDirectoryName(Path.GetFullPath(metricsPath)) ?? ".";
        string t = text.TrimStart();
        AtlasFontFace face;
        if (t.StartsWith('<'))
            face = LoadBmFontXml(name, text, dir, pngOverride, opt, metricsPath);
        else if (t.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var r = doc.RootElement;
            if (r.TryGetProperty("atlases", out _) && r.TryGetProperty("adv", out _))
                face = LoadMultiSize(name, r, dir, opt, metricsPath);
            else if (r.TryGetProperty("atlas", out _))
                face = LoadMsdfAtlasGen(name, r, dir, pngOverride, opt, metricsPath);
            else if (r.TryGetProperty("chars", out _))
                face = LoadBmFontJson(name, r, dir, pngOverride, opt, metricsPath);
            else
                throw new InvalidDataException($"{metricsPath}: unrecognised atlas JSON (expected BMFont, msdf-atlas-gen or multi-size)");
        }
        else
            face = LoadBmFontText(name, text, dir, pngOverride, opt, metricsPath);
        face.Pixel = opt.Pixel;
        face.SystemFallbacks = opt.SystemFallbacks;
        return face;
    }

    private static AtlasPage Page(string dir, string file, bool coverage)
    {
        string p = Path.IsPathRooted(file) ? file : Path.Combine(dir, file);
        return new AtlasPage(p) { CoverageFromLuma = coverage };
    }

    // ── BMFont ─────────────────────────────────────────────────────────────────

    private sealed class Bm
    {
        public string Face = "atlas";
        public float Size = 32;
        public bool Bold, Italic;
        public float LineHeight, Base;
        public int ScaleW = 256, ScaleH = 256;
        public readonly SortedDictionary<int, string> Pages = new();
        public readonly List<(int id, int x, int y, int w, int h, float xo, float yo, float xa, int page, int chnl)> Chars = new();
        public readonly List<(int a, int b, float amount)> Kern = new();
        public string? FieldType;
        public float DistanceRange;
    }

    private static AtlasFontFace LoadBmFontText(string name, string text, string dir, string? png, AtlasLoadOptions opt, string path)
    {
        var bm = new Bm();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            int sp = line.IndexOf(' ');
            string tag = sp < 0 ? line : line[..sp];
            var kv = Kv(sp < 0 ? "" : line[(sp + 1)..]);
            switch (tag)
            {
                case "info":
                    bm.Face = Str(kv, "face", bm.Face);
                    bm.Size = MathF.Abs(F(kv, "size", 32));
                    bm.Bold = I(kv, "bold") != 0;
                    bm.Italic = I(kv, "italic") != 0;
                    break;
                case "common":
                    bm.LineHeight = F(kv, "lineHeight");
                    bm.Base = F(kv, "base");
                    bm.ScaleW = I(kv, "scaleW", 256);
                    bm.ScaleH = I(kv, "scaleH", 256);
                    break;
                case "page":
                    bm.Pages[I(kv, "id")] = Str(kv, "file", "");
                    break;
                case "char":
                    bm.Chars.Add((I(kv, "id"), I(kv, "x"), I(kv, "y"), I(kv, "width"), I(kv, "height"),
                        F(kv, "xoffset"), F(kv, "yoffset"), F(kv, "xadvance"), I(kv, "page"), I(kv, "chnl", 15)));
                    break;
                case "kerning":
                    bm.Kern.Add((I(kv, "first"), I(kv, "second"), F(kv, "amount")));
                    break;
                case "distanceField":   // non-standard but used by some tools
                    bm.FieldType = Str(kv, "fieldType", "sdf");
                    bm.DistanceRange = F(kv, "distanceRange", 4);
                    break;
            }
        }
        return BuildBm(name, bm, dir, png, opt, path);
    }

    private static AtlasFontFace LoadBmFontXml(string name, string text, string dir, string? png, AtlasLoadOptions opt, string path)
    {
        var bm = new Bm();
        var x = XDocument.Parse(text).Root!;
        string? A(XElement? e, string n) => e?.Attribute(n)?.Value;
        float Fa(XElement? e, string n, float d = 0) => float.TryParse(A(e, n), NumberStyles.Float, Inv, out var v) ? v : d;
        int Ia(XElement? e, string n, int d = 0) => int.TryParse(A(e, n), NumberStyles.Integer, Inv, out var v) ? v : d;
        var info = x.Element("info");
        bm.Face = A(info, "face") ?? bm.Face;
        bm.Size = MathF.Abs(Fa(info, "size", 32));
        bm.Bold = Ia(info, "bold") != 0;
        bm.Italic = Ia(info, "italic") != 0;
        var common = x.Element("common");
        bm.LineHeight = Fa(common, "lineHeight");
        bm.Base = Fa(common, "base");
        bm.ScaleW = Ia(common, "scaleW", 256);
        bm.ScaleH = Ia(common, "scaleH", 256);
        foreach (var p in x.Element("pages")?.Elements("page") ?? Enumerable.Empty<XElement>())
            bm.Pages[Ia(p, "id")] = A(p, "file") ?? "";
        foreach (var c in x.Element("chars")?.Elements("char") ?? Enumerable.Empty<XElement>())
            bm.Chars.Add((Ia(c, "id"), Ia(c, "x"), Ia(c, "y"), Ia(c, "width"), Ia(c, "height"), Fa(c, "xoffset"), Fa(c, "yoffset"),
                Fa(c, "xadvance"), Ia(c, "page"), Ia(c, "chnl", 15)));
        foreach (var k in x.Element("kernings")?.Elements("kerning") ?? Enumerable.Empty<XElement>())
            bm.Kern.Add((Ia(k, "first"), Ia(k, "second"), Fa(k, "amount")));
        var df = x.Element("distanceField");
        if (df != null)
        {
            bm.FieldType = A(df, "fieldType");
            bm.DistanceRange = Fa(df, "distanceRange", 4);
        }
        return BuildBm(name, bm, dir, png, opt, path);
    }

    private static AtlasFontFace LoadBmFontJson(string name, JsonElement r, string dir, string? png, AtlasLoadOptions opt, string path)
    {
        var bm = new Bm();
        float Fj(JsonElement e, string n, float d = 0) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : d;
        int Ij(JsonElement e, string n, int d = 0) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : d;
        if (r.TryGetProperty("info", out var info))
        {
            if (info.TryGetProperty("face", out var f) && f.ValueKind == JsonValueKind.String)
                bm.Face = f.GetString()!;
            bm.Size = MathF.Abs(Fj(info, "size", 32));
            bm.Bold = Ij(info, "bold") != 0;
            bm.Italic = Ij(info, "italic") != 0;
        }
        if (r.TryGetProperty("common", out var common))
        {
            bm.LineHeight = Fj(common, "lineHeight");
            bm.Base = Fj(common, "base");
            bm.ScaleW = Ij(common, "scaleW", 256);
            bm.ScaleH = Ij(common, "scaleH", 256);
        }
        if (r.TryGetProperty("pages", out var pages))
        {
            int i = 0;
            foreach (var p in pages.EnumerateArray())
                bm.Pages[i++] = p.ValueKind == JsonValueKind.String ? p.GetString()! : (p.TryGetProperty("file", out var pf) ? pf.GetString()! : "");
        }
        foreach (var c in r.GetProperty("chars").EnumerateArray())
            bm.Chars.Add((Ij(c, "id"), Ij(c, "x"), Ij(c, "y"), Ij(c, "width"), Ij(c, "height"), Fj(c, "xoffset"), Fj(c, "yoffset"),
                Fj(c, "xadvance"), Ij(c, "page"), Ij(c, "chnl", 15)));
        if (r.TryGetProperty("kernings", out var ks))
            foreach (var k in ks.EnumerateArray())
                bm.Kern.Add((Ij(k, "first"), Ij(k, "second"), Fj(k, "amount")));
        if (r.TryGetProperty("distanceField", out var df))
        {
            bm.FieldType = df.TryGetProperty("fieldType", out var ft) ? ft.GetString() : "sdf";
            bm.DistanceRange = Fj(df, "distanceRange", 4);
        }
        return BuildBm(name, bm, dir, png, opt, path);
    }

    private static AtlasFontFace BuildBm(string name, Bm bm, string dir, string? png, AtlasLoadOptions opt, string path)
    {
        var enc = opt.Encoding ?? (bm.FieldType?.ToLowerInvariant() switch
        {
            "msdf" or "mtsdf" => GlyphEncoding.Msdf,
            "sdf" or "psdf" => GlyphEncoding.Sdf,
            _ => GlyphEncoding.Coverage,
        });
        float range = enc == GlyphEncoding.Coverage ? 0 : (bm.DistanceRange > 0 ? bm.DistanceRange : opt.DistanceRange);
        var face = new AtlasFontFace(name, bm.Face, opt.Weight ?? (bm.Bold ? 700 : 400), opt.Italic ?? bm.Italic, enc, path);
        float em = bm.Size > 0 ? bm.Size : 32;
        face.SetMetrics(bm.Base / em, MathF.Max(0, bm.LineHeight - bm.Base) / em, 0);
        var size = face.AddSize(em, range);
        var pageObjs = new Dictionary<int, AtlasPage>();
        foreach (var (id, file) in bm.Pages)
        {
            var pg = id == 0 && png != null ? new AtlasPage(png) { CoverageFromLuma = enc == GlyphEncoding.Coverage } : Page(dir, file, enc == GlyphEncoding.Coverage);
            pg.SetDeclaredSize(bm.ScaleW, bm.ScaleH);
            pageObjs[id] = pg;
        }
        if (pageObjs.Count == 0 && png != null)
        {
            var pg = new AtlasPage(png) { CoverageFromLuma = enc == GlyphEncoding.Coverage };
            pg.SetDeclaredSize(bm.ScaleW, bm.ScaleH);
            pageObjs[0] = pg;
        }
        bool warnedChnl = false;
        foreach (var c in bm.Chars)
        {
            if (!pageObjs.TryGetValue(c.page, out var pg))
                continue;
            if (c.chnl is not (0 or 15) && !warnedChnl)
            {
                warnedChnl = true;
                Console.Error.WriteLine($"[fonts] {path}: channel-packed glyphs (chnl={c.chnl}) are drawn from the whole texel");
            }
            face.AddGlyphUv(size, c.id, pg, c.x, c.y, c.w, c.h, c.xo, c.yo - bm.Base, c.w, c.h, c.xa, true,
                useRectUv: false, c.x / (float)bm.ScaleW, c.y / (float)bm.ScaleH, (c.x + c.w) / (float)bm.ScaleW, (c.y + c.h) / (float)bm.ScaleH);
        }
        foreach (var (a, b, amt) in bm.Kern)
            face.SetKerningEm(a, b, amt / em);
        face.SealSize(size);
        return face;
    }

    // ── msdf-atlas-gen ─────────────────────────────────────────────────────────

    private static AtlasFontFace LoadMsdfAtlasGen(string name, JsonElement r, string dir, string? png, AtlasLoadOptions opt, string path)
    {
        var atlas = r.GetProperty("atlas");
        string type = atlas.TryGetProperty("type", out var tp) ? tp.GetString() ?? "msdf" : "msdf";
        var enc = opt.Encoding ?? type.ToLowerInvariant() switch
        {
            "hardmask" or "softmask" => GlyphEncoding.Coverage,
            "sdf" or "psdf" => GlyphEncoding.Sdf,
            _ => GlyphEncoding.Msdf,
        };
        float range = atlas.TryGetProperty("distanceRange", out var dr) ? dr.GetSingle() : opt.DistanceRange;
        float emPx = atlas.TryGetProperty("size", out var sz) ? sz.GetSingle() : 32;
        int aw = atlas.GetProperty("width").GetInt32(), ah = atlas.GetProperty("height").GetInt32();
        bool yBottom = !atlas.TryGetProperty("yOrigin", out var yo) || yo.GetString() != "top";
        // single font, or the first of "variants"
        JsonElement font = r;
        if (r.TryGetProperty("variants", out var vars) && vars.GetArrayLength() > 0)
            font = vars[0];
        var metrics = font.GetProperty("metrics");
        float emSize = metrics.TryGetProperty("emSize", out var es) ? es.GetSingle() : 1;
        if (emSize <= 0)
            emSize = 1;
        float asc = metrics.TryGetProperty("ascender", out var a1) ? a1.GetSingle() / emSize : 0.8f;
        float desc = metrics.TryGetProperty("descender", out var d1) ? d1.GetSingle() / emSize : -0.2f;
        float lh = metrics.TryGetProperty("lineHeight", out var l1) ? l1.GetSingle() / emSize : asc - desc;
        string fam = font.TryGetProperty("name", out var fn) && fn.ValueKind == JsonValueKind.String ? fn.GetString()! : Path.GetFileNameWithoutExtension(path);
        var face = new AtlasFontFace(name, fam, opt.Weight ?? 400, opt.Italic ?? false, enc, path);
        face.SetMetrics(asc, -desc, lh - (asc - desc));
        var size = face.AddSize(emPx, enc == GlyphEncoding.Coverage ? 0 : range);
        string img = png ?? (atlas.TryGetProperty("image", out var im) ? Path.Combine(dir, im.GetString()!) : Path.ChangeExtension(path, ".png"));
        var page = new AtlasPage(img) { CoverageFromLuma = enc == GlyphEncoding.Coverage };
        page.SetDeclaredSize(aw, ah);
        foreach (var g in font.GetProperty("glyphs").EnumerateArray())
        {
            int cp = g.TryGetProperty("unicode", out var u) ? u.GetInt32() : (g.TryGetProperty("index", out var ix) ? -ix.GetInt32() - 1 : -1);
            if (cp < 0)
                continue;
            float adv = (g.TryGetProperty("advance", out var av) ? av.GetSingle() : 0) / emSize * emPx;
            if (!g.TryGetProperty("planeBounds", out var pb) || !g.TryGetProperty("atlasBounds", out var ab))
            {
                face.SetAdvanceEm(cp, adv / emPx);
                continue;
            }
            float pl = pb.GetProperty("left").GetSingle() / emSize, pbm = pb.GetProperty("bottom").GetSingle() / emSize;
            float pr = pb.GetProperty("right").GetSingle() / emSize, pt = pb.GetProperty("top").GetSingle() / emSize;
            float al = ab.GetProperty("left").GetSingle(), abm = ab.GetProperty("bottom").GetSingle();
            float ar = ab.GetProperty("right").GetSingle(), at = ab.GetProperty("top").GetSingle();
            float v0, v1;
            if (yBottom)
            {
                v0 = (ah - at) / ah;
                v1 = (ah - abm) / ah;
            }
            else
            {
                v0 = at / ah;
                v1 = abm / ah;
            }
            int rx = (int)MathF.Floor(al), ry = (int)MathF.Floor(yBottom ? ah - at : at);
            face.AddGlyphUv(size, cp, page, rx, ry, (int)MathF.Round(ar - al), (int)MathF.Round(MathF.Abs(at - abm)),
                pl * emPx, -pt * emPx, (pr - pl) * emPx, (pt - pbm) * emPx, adv, true,
                useRectUv: false, al / aw, v0, ar / aw, v1);
        }
        if (font.TryGetProperty("kerning", out var kern))
            foreach (var k in kern.EnumerateArray())
            {
                if (!k.TryGetProperty("unicode1", out var k1) || !k.TryGetProperty("unicode2", out var k2))
                    continue;
                face.SetKerningEm(k1.GetInt32(), k2.GetInt32(), k.GetProperty("advance").GetSingle() / emSize);
            }
        face.SealSize(size);
        return face;
    }

    // ── multi-size coverage JSON (Nova Roma's Chrome export) ───────────────────

    private static AtlasFontFace LoadMultiSize(string name, JsonElement r, string dir, AtlasLoadOptions opt, string path)
    {
        string fam = r.TryGetProperty("family", out var f) ? f.GetString()!.Trim('\'', '"') : name;
        int weight = opt.Weight ?? (r.TryGetProperty("weight", out var w) ? w.GetInt32() : 400);
        bool italic = opt.Italic ?? (r.TryGetProperty("italic", out var it) && it.ValueKind == JsonValueKind.True);
        var face = new AtlasFontFace(name, fam, weight, italic, GlyphEncoding.Coverage, path);
        float asc = r.TryGetProperty("ascent", out var a) ? a.GetSingle() : 0.8f;
        float desc = r.TryGetProperty("descent", out var d) ? d.GetSingle() : 0.2f;
        face.SetMetrics(asc, desc, 0);
        foreach (var p in r.GetProperty("adv").EnumerateObject())
            face.SetAdvanceEm(char.ConvertToUtf32(p.Name, 0), p.Value.GetSingle());
        if (r.TryGetProperty("kern", out var kern))
            foreach (var p in kern.EnumerateObject())
            {
                var s = p.Name;
                int ca = char.ConvertToUtf32(s, 0), cb = char.ConvertToUtf32(s, char.IsSurrogatePair(s, 0) ? 2 : 1);
                face.SetKerningEm(ca, cb, p.Value.GetSingle());
            }
        foreach (var at in r.GetProperty("atlases").EnumerateArray())
        {
            int sizePx = at.GetProperty("size").GetInt32();
            var size = face.AddSize(sizePx);
            var page = Page(dir, at.GetProperty("file").GetString()!, coverage: true);
            int pw = at.GetProperty("w").GetInt32(), ph = at.GetProperty("h").GetInt32();
            page.SetDeclaredSize(pw, ph);
            foreach (var g in at.GetProperty("glyphs").EnumerateArray())
            {
                int cp = char.ConvertToUtf32(g[0].GetString()!, 0);
                int gx = g[1].GetInt32(), gy = g[2].GetInt32(), gw = g[3].GetInt32(), gh = g[4].GetInt32();
                int penX = g[5].GetInt32(), baseY = g[6].GetInt32();
                float adv = face.TryAdvanceEm(cp, out var em) ? em * sizePx : gw;
                face.AddGlyphUv(size, cp, page, gx, gy, gw, gh, -penX, -baseY, gw, gh, adv, advanceForLayout: false,
                    useRectUv: false, gx / (float)pw, gy / (float)ph, (gx + gw) / (float)pw, (gy + gh) / (float)ph);
            }
            face.SealSize(size);
        }
        return face;
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    /// <summary>key=value pairs of a BMFont text line (values may be quoted).</summary>
    private static Dictionary<string, string> Kv(string s)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && s[i] == ' ')
                i++;
            int eq = s.IndexOf('=', i);
            if (eq < 0)
                break;
            string key = s[i..eq].Trim();
            i = eq + 1;
            string val;
            if (i < s.Length && s[i] == '"')
            {
                int end = s.IndexOf('"', i + 1);
                if (end < 0)
                    end = s.Length;
                val = s[(i + 1)..end];
                i = end + 1;
            }
            else
            {
                int end = s.IndexOf(' ', i);
                if (end < 0)
                    end = s.Length;
                val = s[i..end];
                i = end;
            }
            d[key] = val;
        }
        return d;
    }

    private static string Str(Dictionary<string, string> kv, string k, string d) => kv.TryGetValue(k, out var v) ? v : d;
    private static float F(Dictionary<string, string> kv, string k, float d = 0)
        => kv.TryGetValue(k, out var v) && float.TryParse(v.Split(',')[0], NumberStyles.Float, Inv, out var f) ? f : d;
    private static int I(Dictionary<string, string> kv, string k, int d = 0)
        => kv.TryGetValue(k, out var v) && int.TryParse(v.Split(',')[0], NumberStyles.Integer, Inv, out var f) ? f : d;
}

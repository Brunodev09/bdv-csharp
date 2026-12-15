// [rr-lit2d] Lit2D sprite atlas: every sprite of a world in one texture ARRAY (2048² pages, premultiplied sRGB colour +
// a linear aux array), so the whole y-sorted world draws in one instanced call whatever the page.
using System.Text.Json;
using StbImageSharp;

namespace BdvEngine.Lit2D;

/// <summary>One atlas sprite: its region (page, uv), size in world px, anchor (world px from the top-left) and
/// metadata.</summary>
public struct SpriteInfo
{
    public string Key;
    public int Page;
    public float U0;
    public float V0;
    public float U1;
    public float V1;
    public float W;
    public float H;
    public float AnchorX;
    public float AnchorY;
    /// <summary>Wind sway amount (trees 1).</summary>
    public float Sway;
    /// <summary>Default sun-shadow caster strength.</summary>
    public float Caster;
    /// <summary>Trunk / body occluder radius for point-light shadows (0 = none).</summary>
    public float Occ;
}

/// <summary>
/// Sprites packed into 2048² pages. Colour is premultiplied by alpha and stored sRGB; the aux image (same layout)
/// carries
/// R = up-facing (snow settles), G = night-emissive (windows, lamps), B = always-emissive (fire). Add sprites with
/// <see cref="Add"/> (shelf packing) or load an exported atlas with <see cref="LoadExport"/>, then
/// <see cref="Upload"/>.
/// [rr-lit2d] Sprites can still be added and repainted in place (<see cref="Update"/>) after an upload while the CPU
/// pages are kept: the next <see cref="Upload"/> sends only the pages that changed. Aux pages exist only where a
/// sprite brought aux texels (no aux at all: a tiny zero array on the GPU).
/// </summary>
public sealed class SpriteAtlas2D : IDisposable
{
    public const int PageSize = 2048;
    /// <summary>Texels per side of the solid-white sprite (<see cref="White"/>); its UVs cover only the middle, so
    /// every mip level samples pure white.</summary>
    private const int WhiteSize = 32;
    private readonly List<SpriteInfo> _sprites = new();
    private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);
    private readonly List<byte[]> _colorPages = new();
    private readonly List<byte[]?> _auxPages = new();
    private readonly List<bool> _dirtyPages = new();
    private bool _hasAux;
    private bool _auxFullSize;
    private int _gpuPages;
    private int _white = -1;
    private int _shelfX;
    private int _shelfY;
    private int _shelfH;

    /// <summary>The colour array (sRGB, premultiplied) after <see cref="Upload"/>.</summary>
    public Texture? Color
    {
        get; private set;
    }
    /// <summary>The aux array (linear) after <see cref="Upload"/>.</summary>
    public Texture? Aux
    {
        get; private set;
    }
    public int Count => _sprites.Count;
    public int Pages => Sealed ? _sealedPages : _colorPages.Count;
    private int _sealedPages;
    public SpriteInfo this[int index] => _sprites[index];

    /// <summary>Index of a sprite by key, or -1.</summary>
    public int IndexOf(string key) => _byKey.TryGetValue(key, out int index) ? index : -1;

    /// <summary>Approximate GPU bytes of both arrays (with mips).</summary>
    public long GpuBytes => (long)PageSize * PageSize * 4 * Pages * (_auxFullSize ? 2 : 1) * 4 / 3;

    /// <summary>
    /// [rr-lit2d] Index of a solid-white sprite (added on first use): solid rectangles, lines and quads draw it with
    /// their colour as the tint, so they sort, light and cast like any sprite.
    /// </summary>
    public int White
    {
        get
        {
            if (_white >= 0)
                return _white;
            var texels = new byte[WhiteSize * WhiteSize * 4];
            Array.Fill(texels, (byte)255);
            _white = Add("lit2d.white", texels, WhiteSize, WhiteSize, 1f, 1f, 0f, 0f, caster: 0f);
            var info = _sprites[_white];
            float du = info.U1 - info.U0;
            float dv = info.V1 - info.V0;
            info.U0 += du * 0.25f;
            info.U1 -= du * 0.25f;
            info.V0 += dv * 0.25f;
            info.V1 -= dv * 0.25f;
            _sprites[_white] = info;
            return _white;
        }
    }

    /// <summary>
    /// Adds a sprite from straight-alpha RGBA texels (<paramref name="texW"/> × <paramref name="texH"/>, painted at any
    /// texels-per-px; <paramref name="w"/> × <paramref name="h"/> is its world size). Returns its index.
    /// [rr-lit2d] <paramref name="premultiplied"/>: the texels are already premultiplied (a canvas's own store).
    /// </summary>
    public int Add(string key, ReadOnlySpan<byte> rgba, int texW, int texH, float w, float h, float anchorX,
        float anchorY, ReadOnlySpan<byte> aux = default, float sway = 0f, float caster = 1f, float occ = 0f,
        bool premultiplied = false)
    {
        const int pad = 4;
        if (Sealed)
            throw new InvalidOperationException("SpriteAtlas2D.Add: sealed (uploaded without keepCpuPages)");
        if (texW + pad * 2 > PageSize || texH + pad * 2 > PageSize)
            throw new ArgumentException($"sprite '{key}' ({texW}×{texH}) does not fit a {PageSize}² page");
        bool rowFull = _shelfX + texW + pad > PageSize;
        bool pageFull = _shelfY + _shelfH + pad + texH + pad > PageSize;
        if (_colorPages.Count == 0 || rowFull && pageFull)
            NewPage();
        if (_shelfX + texW + pad > PageSize)
        {
            _shelfX = pad;
            _shelfY += _shelfH + pad;
            _shelfH = 0;
        }
        if (_shelfY + texH + pad > PageSize)
            NewPage();
        int page = _colorPages.Count - 1;
        int index = Register(key, page, _shelfX, _shelfY, texW, texH, w, h, anchorX, anchorY, sway, caster, occ);
        WriteTexels(index, rgba, aux, premultiplied);
        _shelfX += texW + pad;
        _shelfH = Math.Max(_shelfH, texH);
        return index;
    }

    // [rr-lit2d] where each sprite's texels sit in its page (x, y, w, h), for repaints in place
    private readonly List<(int X, int Y, int W, int H)> _regions = new();

    /// <summary>
    /// [rr-lit2d] Repaints sprite <paramref name="index"/> in place (same texel size as when added; straight alpha):
    /// a season's crown, a growing field, a repainted chunk. Takes effect at the next <see cref="Upload"/>, which sends
    /// only the changed pages.
    /// </summary>
    public void Update(int index, ReadOnlySpan<byte> rgba, ReadOnlySpan<byte> aux = default,
        bool premultiplied = false)
    {
        if (Sealed)
            throw new InvalidOperationException("SpriteAtlas2D.Update: sealed (uploaded without keepCpuPages)");
        if (index < 0 || index >= _regions.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        WriteTexels(index, rgba, aux, premultiplied);
    }

    /// <summary>True when sprites were added or repainted since the last <see cref="Upload"/>.</summary>
    public bool Dirty
    {
        get
        {
            foreach (bool dirty in _dirtyPages)
            {
                if (dirty)
                    return true;
            }
            return Color == null && _colorPages.Count > 0;
        }
    }

    /// <summary>Texel size of sprite <paramref name="index"/> in its page (what <see cref="Update"/>
    /// expects).</summary>
    public (int W, int H) TexelSize(int index) => (_regions[index].W, _regions[index].H);

    private void WriteTexels(int index, ReadOnlySpan<byte> rgba, ReadOnlySpan<byte> aux, bool premultiplied)
    {
        var region = _regions[index];
        int page = _sprites[index].Page;
        if (rgba.Length < region.W * region.H * 4)
            throw new ArgumentException($"sprite {index}: expected {region.W * region.H * 4} bytes");
        Blit(_colorPages[page], region.X, region.Y, rgba, region.W, region.H, premultiply: !premultiplied);
        if (!aux.IsEmpty)
        {
            _auxPages[page] ??= new byte[PageSize * PageSize * 4];
            _hasAux = true;
            Blit(_auxPages[page]!, region.X, region.Y, aux, region.W, region.H, premultiply: false);
        }
        else if (_auxPages[page] is { } auxPage)
        {
            // a repaint without aux clears the old aux texels
            for (int row = 0; row < region.H; row++)
                auxPage.AsSpan(((region.Y + row) * PageSize + region.X) * 4, region.W * 4).Clear();
        }
        _dirtyPages[page] = true;
    }

    private void NewPage()
    {
        _colorPages.Add(new byte[PageSize * PageSize * 4]);
        _auxPages.Add(null);
        _dirtyPages.Add(true);
        _shelfX = 4;
        _shelfY = 4;
        _shelfH = 0;
    }

    private int Register(string key, int page, int x, int y, int texW, int texH, float w, float h, float anchorX,
        float anchorY, float sway, float caster, float occ)
    {
        // half-texel inset: bilinear never reads the neighbour
        var info = new SpriteInfo
        {
            Key = key,
            Page = page,
            U0 = (x + 0.5f) / PageSize,
            V0 = (y + 0.5f) / PageSize,
            U1 = (x + texW - 0.5f) / PageSize,
            V1 = (y + texH - 0.5f) / PageSize,
            W = w,
            H = h,
            AnchorX = anchorX,
            AnchorY = anchorY,
            Sway = sway,
            Caster = caster,
            Occ = occ,
        };
        _byKey[key] = _sprites.Count;
        _sprites.Add(info);
        _regions.Add((x, y, texW, texH));
        return _sprites.Count - 1;
    }

    private static void Blit(byte[] page, int x, int y, ReadOnlySpan<byte> src, int texW, int texH, bool premultiply)
    {
        for (int row = 0; row < texH; row++)
        {
            int dst = ((y + row) * PageSize + x) * 4;
            var line = src.Slice(row * texW * 4, texW * 4);
            if (!premultiply)
            {
                line.CopyTo(page.AsSpan(dst, texW * 4));
                continue;
            }
            for (int i = 0; i < texW * 4; i += 4)
            {
                int alpha = line[i + 3];
                page[dst + i] = (byte)((line[i] * alpha + 127) / 255);
                page[dst + i + 1] = (byte)((line[i + 1] * alpha + 127) / 255);
                page[dst + i + 2] = (byte)((line[i + 2] * alpha + 127) / 255);
                page[dst + i + 3] = (byte)alpha;
            }
        }
    }

    /// <summary>
    /// Loads an atlas exported by the browser reference (ref/lit2d: page{n}.png, aux{n}.png, sprites.json): the pages
    /// come over bit-exact (premultiplied here as the browser's upload does), regions and metadata from the table.
    /// </summary>
    public static SpriteAtlas2D LoadExport(string dir)
    {
        var atlas = new SpriteAtlas2D();
        for (int page = 0; File.Exists(Path.Combine(dir, $"page{page}.png")); page++)
        {
            var color = LoadPng(Path.Combine(dir, $"page{page}.png"));
            var premul = new byte[PageSize * PageSize * 4];
            Blit(premul, 0, 0, color, PageSize, PageSize, premultiply: true);
            atlas._colorPages.Add(premul);
            atlas._dirtyPages.Add(true);
            string auxPath = Path.Combine(dir, $"aux{page}.png");
            bool hasAux = File.Exists(auxPath);
            atlas._auxPages.Add(hasAux ? LoadPng(auxPath) : null);
            atlas._hasAux |= hasAux;
        }
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "sprites.json")));
        foreach (var entry in doc.RootElement.EnumerateObject())
        {
            var v = entry.Value;
            atlas.Register(entry.Name, v.GetProperty("page").GetInt32(), v.GetProperty("x").GetInt32(),
                v.GetProperty("y").GetInt32(), v.GetProperty("tw").GetInt32(), v.GetProperty("th").GetInt32(),
                v.GetProperty("w").GetSingle(), v.GetProperty("h").GetSingle(), v.GetProperty("ax").GetSingle(),
                v.GetProperty("ay").GetSingle(), v.GetProperty("sway").GetSingle(), v.GetProperty("caster").GetSingle(),
                v.GetProperty("occ").GetSingle());
        }
        atlas._shelfY = PageSize;   // exported pages are full: new sprites start a new page
        return atlas;
    }

    internal static byte[] LoadPng(string path)
    {
        using var stream = File.OpenRead(path);
        var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
        if (image.Width != PageSize || image.Height != PageSize)
            throw new InvalidDataException($"{path}: expected {PageSize}², got {image.Width}×{image.Height}");
        return image.Data;
    }

    /// <summary>True once the CPU copies were dropped (<see cref="Upload"/> with keepCpuPages false): the atlas is
    /// sealed.</summary>
    public bool Sealed
    {
        get; private set;
    }

    /// <summary>
    /// Creates (or refreshes) the GPU arrays with mipmaps. With <paramref name="keepCpuPages"/> the CPU pages stay (16
    /// MB per page, + 16 MB where a page has aux) so sprites can still be added or repainted and uploaded again — only
    /// the changed pages go up then, unless the page count grew; without, they are dropped and the atlas is sealed.
    /// </summary>
    public void Upload(bool keepCpuPages = true)
    {
        if (!Gfx.HasGpu)
            throw new InvalidOperationException("SpriteAtlas2D.Upload: no GPU context yet");
        if (Sealed)
            throw new InvalidOperationException("SpriteAtlas2D.Upload: sealed (uploaded without keepCpuPages)");
        int pages = Math.Max(1, _colorPages.Count);
        bool recreate = Color == null || pages != _gpuPages || _hasAux != _auxFullSize;
        if (recreate)
            CreateArrays(pages);
        var zero = _hasAux ? new byte[PageSize * PageSize * 4] : null;
        bool any = false;
        for (int page = 0; page < _colorPages.Count; page++)
        {
            if (!recreate && !_dirtyPages[page])
                continue;
            Color!.SetLayer(page, _colorPages[page], regenerateMipmaps: false);
            if (_hasAux)
                Aux!.SetLayer(page, _auxPages[page] ?? zero!, regenerateMipmaps: false);
            _dirtyPages[page] = false;
            any = true;
        }
        if (any || recreate)
        {
            Color!.GenerateMipmaps();
            if (_hasAux)
                Aux!.GenerateMipmaps();
        }
        if (!keepCpuPages)
        {
            _sealedPages = _colorPages.Count;
            _colorPages.Clear();
            _auxPages.Clear();
            Sealed = true;
        }
    }

    private void CreateArrays(int pages)
    {
        Color?.Dispose();
        Aux?.Dispose();
        var colorOptions = new TextureOptions
        {
            Srgb = true,
            Wrap = TextureWrap.Clamp,
            Mipmaps = true,
            Anisotropy = 1f,
            MinFilter = TextureFilter.LinearMipmapLinear,
            MagFilter = TextureFilter.Linear,
        };
        var auxOptions = new TextureOptions
        {
            Srgb = false,
            Wrap = TextureWrap.Clamp,
            Mipmaps = _hasAux,
            Anisotropy = 1f,
            MinFilter = _hasAux ? TextureFilter.LinearMipmapLinear : TextureFilter.Linear,
            MagFilter = TextureFilter.Linear,
        };
        Color = Texture.CreateArray("lit2d.atlas", PageSize, PageSize, pages, colorOptions, register: false);
        // [rr-lit2d] no aux anywhere: 4×4 zero layers (sampled as 0 everywhere) instead of 16 MB of zeros per page
        int auxSize = _hasAux ? PageSize : 4;
        Aux = Texture.CreateArray("lit2d.aux", auxSize, auxSize, pages, auxOptions, register: false);
        if (!_hasAux)
        {
            var zero = new byte[auxSize * auxSize * 4];
            for (int page = 0; page < pages; page++)
                Aux.SetLayer(page, zero, regenerateMipmaps: false);
        }
        _gpuPages = pages;
        _auxFullSize = _hasAux;
    }

    public void Dispose()
    {
        Color?.Dispose();
        Aux?.Dispose();
        Color = null;
        Aux = null;
    }
}

using BdvEngine.CanvasRaster;

namespace BdvEngine;

public sealed partial class Canvas2D
{
    private Texture? _texture;
    private int _texVersion = -1;
    private TextureOptions? _texOptions;
    private int _texConsumer = -1, _texW, _texH;   // dirty-row accumulator + the size the texture was created at
    private bool _texFull;                        // next upload re-specifies the texture (new options / first use)
    private byte[]? _texStaging;                  // straight-alpha copy; only dirty rows are refreshed

    /// <summary>Straight-alpha RGBA8 copy of the pixels (what <c>getImageData</c> returns for the whole canvas).</summary>
    public byte[] GetPixels() => GetPixels(null);

    /// <summary>[malleus-perf2] <see cref="GetPixels()"/> into <paramref name="into"/> when it is exactly w × h × 4 bytes (reused:
    /// no array per call); otherwise a new array.</summary>
    public byte[] GetPixels(byte[]? into)
    {
        int n = _w * _h;
        var o = into != null && into.Length == n * 4 ? into : new byte[n * 4];
        CpuRead();   // [perf-canvas]
        var px = _surface.Px;
        // [malleus-perf3] UnpremulRow (the same bytes, an opaque pixel copied whole); split over the pool only for very large
        // canvases — a Parallel.For on the main thread waited for busy pool threads while bakes ran
        int w = _w;
        if (n < ParallelUnpremulPixels)
            UnpremulRow(px, o, n);
        else
            Parallel.For(0, _h, y => UnpremulRow(px.AsSpan(y * w * 4, w * 4), o.AsSpan(y * w * 4, w * 4), w));
        return o;
    }

    /// <summary>[malleus-perf3] Canvases with at least this many pixels convert on the pool (row by row).</summary>
    private const int ParallelUnpremulPixels = 1 << 21;

    /// <summary>Premultiplied RGBA8 backing store (live, no copy) — for fast custom processing; call <see cref="Invalidate"/> after writing.</summary>
    // [perf-canvas] On a GPU-mode canvas the pixels are read back first and the CPU copy becomes the current one (the caller
    // may write it): one-off work, not per frame.
    public byte[] PremultipliedPixels
    {
        get
        {
            CpuWrite();
            return _surface.Px;
        }
    }

    public RgbaImage ToRgbaImage() => new(_w, _h, GetPixels());

    /// <summary>Write the canvas as a PNG (straight alpha).</summary>
    public void SavePng(string path) => PngWriter.SavePng(path, _w, _h, GetPixels());

    /// <summary>A canvas holding a decoded image file (PNG/JPEG/…).</summary>
    public static Canvas2D Load(string path) => FromImage(RgbaImage.Load(path));

    /// <summary>A canvas initialised with an RGBA image's pixels.</summary>
    public static Canvas2D FromImage(RgbaImage img)
    {
        var c = new Canvas2D(img.Width, img.Height);
        c.putImageData(new ImageData((byte[])img.Pixels.Clone(), img.Width, img.Height), 0, 0);
        return c;
    }

    /// <summary>
    /// Upload as a GPU texture (registered under <paramref name="name"/>; sRGB colour by default — pass
    /// <c>srgb: false</c> for data maps). Later calls re-upload in place when the canvas changed, so materials keep the
    /// same <see cref="BdvEngine.Texture"/> object (three.js <c>CanvasTexture</c> + <c>needsUpdate</c>).
    /// </summary>
    public Texture ToTexture(string name, bool srgb = true, TextureWrap wrap = TextureWrap.Repeat, bool mipmaps = true, float anisotropy = 8f, bool smooth = true)
    {
        // [malleus-perf2] the same texture with the same options (a canvas repainted every frame: a HUD flame): no options object,
        // no re-specification — only the rows drawn since the last upload go up
        if (_texture != null && _texture.Name == name && _texOptions is { } o && o.Srgb == srgb && o.Wrap == wrap && o.Mipmaps == mipmaps
            && o.Anisotropy == anisotropy && o.Smooth == smooth && IsPlain(o))
        {
            Update();
            return _texture;
        }
        return ToTexture(name, new TextureOptions { Srgb = srgb, Wrap = wrap, Mipmaps = mipmaps, Anisotropy = anisotropy, Smooth = smooth });
    }
    private static bool IsPlain(TextureOptions o) => o.MaxLevel == null && o.MinLod == null && o.MaxLod == null && o.LodBias == 0 && o.WrapT == null
        && o.MinFilter == null && o.MagFilter == null && o.WrapR == null && !o.ManualMipmaps && !o.FlipY && !o.PremultiplyAlpha;

    /// <summary><see cref="ToTexture(string, bool, TextureWrap, bool, float, bool)"/> with full sampling options (separate
    /// <c>WrapT</c>, min/mag filters, LOD clamps). Re-uploads only the rows drawn since the last upload.</summary>
    public Texture ToTexture(string name, TextureOptions opts)
    {
        if (_texture == null || _texture.Name != name)
        {
            if (_texConsumer < 0)
                _texConsumer = RegisterDirtyConsumer();
            TakeDirtyRows(_texConsumer);
            _texture = Texture.Create(name, Math.Max(1, _w), Math.Max(1, _h), GetPixelsForUpload(), opts);
            _texOptions = opts;
            _texVersion = _version;
            _texW = _w;
            _texH = _h;
            _texStaging = null;
            return _texture;
        }
        // [malleus-perf2] the same options object (or equal options): no re-specification, the dirty rows only
        if (!ReferenceEquals(opts, _texOptions) && !SameOptions(opts, _texOptions))
        {
            _texVersion = -1;
            _texFull = true;
        }   // sampling options changed: re-specify
        _texOptions = opts;
        Update();
        return _texture;
    }
    private static bool SameOptions(TextureOptions a, TextureOptions? b) => b != null && a.Srgb == b.Srgb && a.Wrap == b.Wrap && a.Smooth == b.Smooth
        && a.Mipmaps == b.Mipmaps && a.Anisotropy == b.Anisotropy && a.MaxLevel == b.MaxLevel && a.MinLod == b.MinLod && a.MaxLod == b.MaxLod
        && a.LodBias == b.LodBias && a.WrapT == b.WrapT && a.MinFilter == b.MinFilter && a.MagFilter == b.MagFilter && a.WrapR == b.WrapR
        && a.ManualMipmaps == b.ManualMipmaps && a.FlipY == b.FlipY && a.PremultiplyAlpha == b.PremultiplyAlpha;

    private byte[] GetPixelsForUpload() => _w == 0 || _h == 0 ? new byte[4] : GetPixels(_texStaging);   // [malleus-perf2] the staging copy reused

    /// <summary>The texture created by <see cref="ToTexture"/> (re-uploaded first if the canvas changed), or null.</summary>
    public Texture? Texture
    {
        get
        {
            Update();
            return _texture;
        }
    }

    /// <summary>Re-upload the pixels into the existing texture if anything was drawn since the last upload.
    /// Returns true when an upload happened.</summary>
    public bool Update()
    {
        if (_texture == null || _texVersion == _version)
            return false;
        if (_texConsumer < 0)
            _texConsumer = RegisterDirtyConsumer();
        var (top, bottom) = TakeDirtyRows(_texConsumer);
        if (_texFull || _w != _texW || _h != _texH || _w == 0 || _h == 0)
        {
            // [malleus-perf2] the full copy goes into the staging array (kept: it is the base the dirty-row path refreshes)
            var full = GetPixelsForUpload();
            _texture.Upload(Math.Max(1, _w), Math.Max(1, _h), full, _texOptions ?? TextureOptions.Color);
            _texW = _w;
            _texH = _h;
            _texFull = false;
            _texStaging = full.Length == _w * _h * 4 && _w > 0 ? full : null;
        }
        else if (bottom > top)
        {
            // Only the rows drawn since the last upload: Texture.UpdateFrom (TexSubImage2D, mipmaps rebuilt).
            _texStaging ??= GetPixels();
            CopyRowsStraight(_texStaging, top, bottom);
            _texture.UpdateFrom(0, top, _w, bottom - top, _texStaging, _w);
        }
        _texVersion = _version;
        return true;
    }

    /// <summary>Mark the pixels as changed (after writing <see cref="PremultipliedPixels"/> directly); the next
    /// <see cref="Update"/> / <see cref="Texture"/> re-uploads.</summary>
    public void Invalidate() => Touch();
}

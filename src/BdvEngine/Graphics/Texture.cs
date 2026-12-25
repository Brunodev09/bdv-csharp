using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>How a texture is wrapped outside 0..1.</summary>
public enum TextureWrap
{
    Repeat, Clamp, Mirror
}

/// <summary>A sampler filter (three.js <c>NearestFilter</c>, <c>LinearFilter</c> and the four mipmap variants) for
/// <see cref="TextureOptions.MinFilter"/> / <see cref="TextureOptions.MagFilter"/>.</summary>
public enum TextureFilter
{
    Nearest, Linear, NearestMipmapNearest, LinearMipmapNearest, NearestMipmapLinear, LinearMipmapLinear
}

/// <summary>Channels of a data texture (three.js <c>RedFormat</c>, <c>RGFormat</c>, <c>RGBFormat</c>, <c>RGBAFormat</c>).</summary>
public enum TextureFormat
{
    R, RG, RGB, RGBA
}

/// <summary>Storage of a data texture's texels (three.js <c>UnsignedByteType</c>, <c>HalfFloatType</c>, <c>FloatType</c>).</summary>
public enum TexelType
{
    UnsignedByte, HalfFloat, Float
}

/// <summary>Sampling options for textures created from code (3D materials, procedural maps).
/// The defaults are what a 3D surface wants — repeat, trilinear mipmaps, anisotropy — which is the
/// opposite of the pixel-art defaults <see cref="Texture.UploadRgba"/> keeps for sprites.</summary>
public sealed class TextureOptions
{
    /// <summary>Colour data authored in sRGB (albedo, emissive, UI art): the GPU linearises it on
    /// sampling so lighting maths happens in linear space. Leave false for data maps (normal,
    /// roughness/metalness, heights, masks).</summary>
    public bool Srgb;
    public TextureWrap Wrap = TextureWrap.Repeat;
    /// <summary>Bilinear/trilinear filtering. False = nearest (crisp pixel art).</summary>
    public bool Smooth = true;
    public bool Mipmaps = true;
    /// <summary>Max anisotropic filtering (1 = off). Clamped to what the driver supports.</summary>
    public float Anisotropy = 8f;
    /// <summary>Highest mip level sampled (GL_TEXTURE_MAX_LEVEL) — e.g. keep an atlas' cells from bleeding into
    /// each other in coarse mips. Null = all levels.</summary>
    public int? MaxLevel;
    /// <summary>Clamp the level of detail the sampler picks (GL_TEXTURE_MIN_LOD / MAX_LOD). Null = unclamped.</summary>
    public float? MinLod, MaxLod;
    /// <summary>Added to the computed level of detail (GL_TEXTURE_LOD_BIAS): negative = sharper. 0 = none.</summary>
    public float LodBias;
    /// <summary>Vertical wrap (three.js <c>wrapT</c>) when it differs from <see cref="Wrap"/> (which then is <c>wrapS</c>).
    /// Null = <see cref="Wrap"/>.</summary>
    public TextureWrap? WrapT;
    /// <summary>Minification filter (three.js <c>minFilter</c>); null = from <see cref="Smooth"/> + <see cref="Mipmaps"/>. A
    /// mipmap filter needs <see cref="Mipmaps"/>.</summary>
    public TextureFilter? MinFilter;
    /// <summary>Magnification filter (three.js <c>magFilter</c>: Nearest or Linear); null = from <see cref="Smooth"/>.</summary>
    public TextureFilter? MagFilter;
    /// <summary>Depth wrap of a 3D texture (three.js <c>wrapR</c>); null = <see cref="Wrap"/>.</summary>
    public TextureWrap? WrapR;
    /// <summary>The mip chain was uploaded level by level (<see cref="Texture.UploadLevel"/>, three.js <c>texture.mipmaps</c>):
    /// sampling uses it (a mipmap <see cref="MinFilter"/> applies) and nothing is generated over it.</summary>
    public bool ManualMipmaps;
    /// <summary>[materials] Flip the rows at upload (three.js <c>texture.flipY</c>: the source's row 0 becomes the texture's
    /// last row). Applies to RGBA8 uploads (<see cref="Texture.Create"/>, <see cref="Texture.Upload"/>).</summary>
    public bool FlipY;
    /// <summary>[materials] Multiply RGB by alpha at upload (three.js <c>texture.premultiplyAlpha</c>), for premultiplied
    /// blending of soft sprites without dark fringes. Applies to RGBA8 uploads.</summary>
    public bool PremultiplyAlpha;

    public static TextureOptions Color => new() { Srgb = true };
    public static TextureOptions Data => new() { Srgb = false };
    public static TextureOptions Pixel => new() { Srgb = false, Smooth = false, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
    /// <summary>three.js <c>DataTexture</c> defaults: linear data, nearest, no mipmaps, clamp.</summary>
    public static TextureOptions DataTexture => new() { Srgb = false, Smooth = false, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
}

public sealed partial class Texture : IMessageHandler, IDisposable
{
    /// <summary>True when the texel data is sRGB-encoded and is linearised by the GPU on sampling.</summary>
    public bool IsSrgb
    {
        get; private set;
    }
    /// <summary>[malleus-hud] Bumped whenever the texels change (Upload / UpdateFrom / UploadRgba): caches derived from a
    /// texture's contents (the UI's filtered-image cache) compare it.</summary>
    public int ContentVersion
    {
        get; private set;
    }

    /// <summary>The options this texture was last uploaded with via <see cref="Create"/> /
    /// <see cref="Upload"/>, or null for legacy uploads.</summary>
    public TextureOptions? Options
    {
        get; private set;
    }

    /// <summary>
    /// Create (and register under <paramref name="name"/>) a texture from raw RGBA8 pixels, row 0 =
    /// the TOP of the image (as image files and canvas painters produce it). Use this for anything
    /// procedural or decoded at runtime.
    /// </summary>
    public static Texture Create(string name, int width, int height, ReadOnlySpan<byte> rgba, TextureOptions? options = null, bool register = true)
    {
        var t = CreateBlank(name, width, height);
        t.Upload(width, height, rgba, options ?? new TextureOptions());
        if (register)
            TextureManager.Register(name, t);
        return t;
    }

    /// <summary>Upload RGBA8 pixels with explicit sampling options (sRGB, wrap, filtering, mipmaps,
    /// anisotropy).</summary>
    public unsafe void Upload(int width, int height, ReadOnlySpan<byte> rgba, TextureOptions options)
    {
        ContentVersion++;   // [malleus-hud]
        if (rgba.Length < width * height * 4)
            throw new ArgumentException($"Upload: expected {width * height * 4} bytes, got {rgba.Length}");
        Width = width;
        Height = height;
        IsSrgb = options.Srgb;
        Options = options;
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        var fmt = options.Srgb ? InternalFormat.Srgb8Alpha8 : InternalFormat.Rgba8;
        var src = Prepare(rgba, width, height, options, out var rented);   // [materials] flipY / premultiplyAlpha
        fixed (byte* p = src)
            _gl.TexImage2D(TextureTarget.Texture2D, 0, fmt, (uint)width, (uint)height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        ReturnPrepared(rented);
        ApplySampling(options);
        IsLoaded = true;
    }

    /// <summary>Upload mip level <paramref name="level"/> (≥ 1) of an RGBA8 texture made with <see cref="Create"/> / <see cref="Upload"/>
    /// (three.js <c>texture.mipmaps</c>: a hand-built chain, e.g. coverage-preserving foliage mips). Then apply sampling with
    /// <see cref="TextureOptions.ManualMipmaps"/> and <see cref="TextureOptions.MaxLevel"/> = the last level.</summary>
    public unsafe void UploadLevel(int level, int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (level < 1)
            throw new ArgumentOutOfRangeException(nameof(level));
        if (rgba.Length < width * height * 4)
            throw new ArgumentException($"UploadLevel: expected {width * height * 4} bytes, got {rgba.Length}");
        ContentVersion++;   // [wyrdmark-perf-ui]
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        var fmt = IsSrgb ? InternalFormat.Srgb8Alpha8 : InternalFormat.Rgba8;
        fixed (byte* p = rgba)
            _gl.TexImage2D(_target, level, fmt, (uint)Math.Max(1, width), (uint)Math.Max(1, height), 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        RenderStats.Upload((long)width * height * 4);
    }

    /// <summary>Change wrap/filter/anisotropy of an already-uploaded texture (and build mipmaps if
    /// asked for and missing).</summary>
    public void ApplySampling(TextureOptions o)
    {
        Bind();
        var t = _target;
        int wrap = o.Wrap switch
        {
            TextureWrap.Clamp => (int)TextureWrapMode.ClampToEdge,
            TextureWrap.Mirror => (int)TextureWrapMode.MirroredRepeat,
            _ => (int)TextureWrapMode.Repeat,
        };
        _gl.TexParameter(t, TextureParameterName.TextureWrapS, wrap);
        _gl.TexParameter(t, TextureParameterName.TextureWrapT, o.WrapT is TextureWrap wt ? WrapGl(wt) : wrap);
        if (t == TextureTarget.Texture3D)
            _gl.TexParameter(t, TextureParameterName.TextureWrapR, o.WrapR is TextureWrap wr ? WrapGl(wr) : wrap);
        // Mip range BEFORE generating, so GenerateMipmap only builds the levels that will be sampled.
        if (o.MaxLevel is int ml)
            _gl.TexParameter(t, TextureParameterName.TextureMaxLevel, Math.Max(0, ml));
        if (o.MinLod is float mnl)
            _gl.TexParameter(t, TextureParameterName.TextureMinLod, mnl);
        if (o.MaxLod is float mxl)
            _gl.TexParameter(t, TextureParameterName.TextureMaxLod, mxl);
        if (o.LodBias != 0f)
            _gl.TexParameter(t, TextureParameterName.TextureLodBias, o.LodBias);
        if (o.Mipmaps && !o.ManualMipmaps)
            _gl.GenerateMipmap(t);
        bool mips = o.Mipmaps || o.ManualMipmaps;
        int min = o.Smooth ? (int)(mips ? TextureMinFilter.LinearMipmapLinear : TextureMinFilter.Linear)
                           : (int)(mips ? TextureMinFilter.NearestMipmapNearest : TextureMinFilter.Nearest);
        if (o.MinFilter is TextureFilter mf)
            min = FilterGl(mips ? mf : mf is TextureFilter.Nearest or TextureFilter.NearestMipmapNearest or TextureFilter.NearestMipmapLinear ? TextureFilter.Nearest : TextureFilter.Linear);
        _gl.TexParameter(t, TextureParameterName.TextureMinFilter, min);
        _gl.TexParameter(t, TextureParameterName.TextureMagFilter,
            o.MagFilter is TextureFilter mg ? (mg == TextureFilter.Nearest ? (int)TextureMagFilter.Nearest : (int)TextureMagFilter.Linear)
                                             : (int)(o.Smooth ? TextureMagFilter.Linear : TextureMagFilter.Nearest));
        if (o.Anisotropy > 1f)
        {
            // GL_TEXTURE_MAX_ANISOTROPY(_EXT) — core in 4.6, an extension everywhere else (macOS 4.1).
            const GLEnum MaxAnisotropy = (GLEnum)0x84FE, MaxAnisotropyLimit = (GLEnum)0x84FF;
            _gl.GetFloat(MaxAnisotropyLimit, out float limit);
            if (limit >= 1f)
                _gl.TexParameter(t, MaxAnisotropy, MathF.Min(o.Anisotropy, limit));
        }
    }

    private static int WrapGl(TextureWrap w) => w switch
    {
        TextureWrap.Clamp => (int)TextureWrapMode.ClampToEdge,
        TextureWrap.Mirror => (int)TextureWrapMode.MirroredRepeat,
        _ => (int)TextureWrapMode.Repeat,
    };
    private static int FilterGl(TextureFilter f) => f switch
    {
        TextureFilter.Nearest => (int)TextureMinFilter.Nearest,
        TextureFilter.Linear => (int)TextureMinFilter.Linear,
        TextureFilter.NearestMipmapNearest => (int)TextureMinFilter.NearestMipmapNearest,
        TextureFilter.LinearMipmapNearest => (int)TextureMinFilter.LinearMipmapNearest,
        TextureFilter.NearestMipmapLinear => (int)TextureMinFilter.NearestMipmapLinear,
        _ => (int)TextureMinFilter.LinearMipmapLinear,
    };

    // ── in-place updates, data textures, texture arrays (three.js texture.needsUpdate / DataTexture /
    //    DataArrayTexture). None of these recreate the GL texture, so materials holding it keep working. ──

    /// <summary>Channels of this texture (RGBA for everything made from RGBA8 pixels).</summary>
    public TextureFormat Format { get; private set; } = TextureFormat.RGBA;
    /// <summary>Texel storage (UnsignedByte unless made with <see cref="CreateData(string, int, int, ReadOnlySpan{float}, TextureFormat, bool, TextureOptions?, bool)"/>).</summary>
    public TexelType Type { get; private set; } = TexelType.UnsignedByte;
    /// <summary>Layers of a texture array (<see cref="CreateArray"/>); 1 for a plain 2D texture.</summary>
    public int Layers { get; private set; } = 1;
    /// <summary>True for a <c>sampler2DArray</c> texture (<see cref="CreateArray"/>).</summary>
    public bool IsArray => _target == TextureTarget.Texture2DArray;
    /// <summary>The GL texture name, for interop with raw GL code. Prefer the methods here.</summary>
    public uint GlHandle => _handle;

    private int Channels => Format switch { TextureFormat.R => 1, TextureFormat.RG => 2, TextureFormat.RGB => 3, _ => 4 };
    private PixelFormat PixFormat => Format switch { TextureFormat.R => PixelFormat.Red, TextureFormat.RG => PixelFormat.RG, TextureFormat.RGB => PixelFormat.Rgb, _ => PixelFormat.Rgba };

    private static InternalFormat InternalFor(TextureFormat f, TexelType t, bool srgb) => (f, t) switch
    {
        (TextureFormat.R, TexelType.UnsignedByte) => InternalFormat.R8,
        (TextureFormat.RG, TexelType.UnsignedByte) => InternalFormat.RG8,
        (TextureFormat.RGB, TexelType.UnsignedByte) => srgb ? InternalFormat.Srgb8 : InternalFormat.Rgb8,
        (TextureFormat.RGBA, TexelType.UnsignedByte) => srgb ? InternalFormat.Srgb8Alpha8 : InternalFormat.Rgba8,
        (TextureFormat.R, TexelType.HalfFloat) => InternalFormat.R16f,
        (TextureFormat.RG, TexelType.HalfFloat) => InternalFormat.RG16f,
        (TextureFormat.RGB, TexelType.HalfFloat) => InternalFormat.Rgb16f,
        (TextureFormat.RGBA, TexelType.HalfFloat) => InternalFormat.Rgba16f,
        (TextureFormat.R, _) => InternalFormat.R32f,
        (TextureFormat.RG, _) => InternalFormat.RG32f,
        (TextureFormat.RGB, _) => InternalFormat.Rgb32f,
        _ => InternalFormat.Rgba32f,
    };

    /// <summary>Re-upload every texel in place (same size, same format) — three.js <c>texture.needsUpdate = true</c>
    /// after repainting the pixels. Mipmaps are rebuilt when the texture has them.</summary>
    public void Update(ReadOnlySpan<byte> pixels) => Update(0, 0, Width, Height, pixels);

    /// <summary>Replace the <paramref name="w"/>×<paramref name="h"/> region at (<paramref name="x"/>, <paramref name="y"/>)
    /// (row 0 = the top row, as uploaded) with tightly packed texels of this texture's format (4 bytes per texel for
    /// RGBA8). No GL texture is recreated.</summary>
    public unsafe void Update(int x, int y, int w, int h, ReadOnlySpan<byte> pixels, bool regenerateMipmaps = true)
    {
        if (Type != TexelType.UnsignedByte)
            throw new InvalidOperationException($"Texture '{Name}': byte update of a {Type} texture — pass floats");
        CheckRegion(x, y, w, h, pixels.Length, Channels);
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        if (!Gfx.IsRhi)
        fixed (byte* p = pixels)
            UploadViaPbo(x, y, w, h, p, w, (long)w * h * Channels);   // (see UploadViaPbo)
        else
        fixed (byte* p = pixels)
            _gl.TexSubImage2D(_target, 0, x, y, (uint)w, (uint)h, PixFormat, PixelType.UnsignedByte, p);
        RenderStats.Upload((long)w * h * 4);
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>Replace a region with texels read straight out of a full-size CPU image of width
    /// <paramref name="imageWidth"/> (the rectangle (x, y, w, h) of <paramref name="image"/> lands at the same place in
    /// the texture) — the dirty-rectangle upload of a CPU-side map. Uses GL_UNPACK_ROW_LENGTH, no copy.</summary>
    public unsafe void UpdateFrom(int x, int y, int w, int h, ReadOnlySpan<byte> image, int imageWidth, bool regenerateMipmaps = true)
    {
        ContentVersion++;   // [malleus-hud]
        if (Type != TexelType.UnsignedByte)
            throw new InvalidOperationException($"Texture '{Name}': byte update of a {Type} texture — pass floats");
        int c = Channels;
        if (imageWidth < x + w || image.Length < ((y + h - 1) * imageWidth + x + w) * c)
            throw new ArgumentException($"UpdateFrom: image too small for the region");
        CheckRegion(x, y, w, h, w * h * c, c);
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        if (!Gfx.IsRhi)
        {
            fixed (byte* p = &image[(y * imageWidth + x) * c])
                UploadViaPbo(x, y, w, h, p, imageWidth, ((long)(h - 1) * imageWidth + w) * c);   // (see UploadViaPbo)
            RenderStats.Upload((long)w * h * 4);
            AfterUpdate(regenerateMipmaps);
            return;
        }
        _gl.PixelStore(PixelStoreParameter.UnpackRowLength, imageWidth);
        fixed (byte* p = &image[(y * imageWidth + x) * c])
            _gl.TexSubImage2D(_target, 0, x, y, (uint)w, (uint)h, PixFormat, PixelType.UnsignedByte, p);
        RenderStats.Upload((long)w * h * 4);
        _gl.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>Float texels for a float / half-float data texture (<see cref="Channels"/> floats per texel).</summary>
    public void Update(ReadOnlySpan<float> data) => Update(0, 0, Width, Height, data);

    /// <summary>Replace a region of a float / half-float data texture with tightly packed floats.</summary>
    public unsafe void Update(int x, int y, int w, int h, ReadOnlySpan<float> data, bool regenerateMipmaps = true)
    {
        if (Type == TexelType.UnsignedByte)
            throw new InvalidOperationException($"Texture '{Name}': float update of a byte texture — pass bytes");
        CheckRegion(x, y, w, h, data.Length, Channels);
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (float* p = data)
            _gl.TexSubImage2DStreamed(_target, 0, x, y, (uint)w, (uint)h, PixFormat, PixelType.Float, p, (long)w * h * Channels * 4);   // (no wait: GfxContext)
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>Float version of <see cref="UpdateFrom(int, int, int, int, ReadOnlySpan{byte}, int, bool)"/>.</summary>
    public unsafe void UpdateFrom(int x, int y, int w, int h, ReadOnlySpan<float> image, int imageWidth, bool regenerateMipmaps = true)
    {
        ContentVersion++;   // [malleus-hud]
        if (Type == TexelType.UnsignedByte)
            throw new InvalidOperationException($"Texture '{Name}': float update of a byte texture — pass bytes");
        int c = Channels;
        if (imageWidth < x + w || image.Length < ((y + h - 1) * imageWidth + x + w) * c)
            throw new ArgumentException($"UpdateFrom: image too small for the region");
        CheckRegion(x, y, w, h, w * h * c, c);
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        _gl.PixelStore(PixelStoreParameter.UnpackRowLength, imageWidth);
        fixed (float* p = &image[(y * imageWidth + x) * c])
            _gl.TexSubImage2D(_target, 0, x, y, (uint)w, (uint)h, PixFormat, PixelType.Float, p);
        _gl.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>Rebuild the mip chain from level 0 (after updates made with <c>regenerateMipmaps: false</c>).</summary>
    public void GenerateMipmaps()
    {
        Bind();
        _gl.GenerateMipmap(_target);
    }

    /// <summary>[render texture] Record the size and texel type of storage allocated outside this class (the colour
    /// attachment of a <see cref="RenderTexture"/>), so Width / Height / Type describe what the GPU holds.</summary>
    internal void SetStorage(int width, int height, TexelType type)
    {
        Width = width;
        Height = height;
        Type = type;
        Format = TextureFormat.RGBA;
        IsSrgb = false;
        IsLoaded = true;
    }

    private void CheckRegion(int x, int y, int w, int h, int have, int channels)
    {
        if (IsArray)
            throw new InvalidOperationException($"Texture '{Name}' is an array: use SetLayer / UpdateLayer");
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height)
            throw new ArgumentOutOfRangeException(nameof(x), $"Texture '{Name}' ({Width}x{Height}): region ({x},{y} {w}x{h}) out of bounds");
        if (have < w * h * channels)
            throw new ArgumentException($"Texture '{Name}': expected {w * h * channels} values, got {have}");
    }

    private void AfterUpdate(bool regenerateMipmaps)
    {
        // [wyrdmark-perf-ui] every in-place write is a new content version (Update / UpdateLayer / SetLayers never bumped it; the
        // UpdateFrom paths bump before and again here — caches only compare for equality). Retained UI layers key on it.
        ContentVersion++;
        if (regenerateMipmaps && Options is { Mipmaps: true })
            _gl.GenerateMipmap(_target);
    }

    /// <summary>
    /// A float (or half-float) data texture — three.js <c>new DataTexture(data, w, h, format, FloatType | HalfFloatType)</c>:
    /// heights, flow fields, simulation state, lookup tables. <paramref name="data"/> holds <paramref name="format"/>'s
    /// channel count of floats per texel, row 0 = the top row. Defaults to <see cref="TextureOptions.DataTexture"/>
    /// (nearest, clamp, no mipmaps, linear). Update it in place with <see cref="Update(int, int, int, int, ReadOnlySpan{float}, bool)"/>.
    /// Sample with <c>texture(u_x, uv).r</c> from a hook or custom shader (bind with <c>material.Set("u_x", tex)</c>).
    /// </summary>
    public static unsafe Texture CreateData(string name, int width, int height, ReadOnlySpan<float> data, TextureFormat format = TextureFormat.RGBA,
                                            bool halfFloat = false, TextureOptions? options = null, bool register = true)
    {
        var t = CreateBlank(name, width, height);
        t.Format = format;
        t.Type = halfFloat ? TexelType.HalfFloat : TexelType.Float;
        int c = t.Channels;
        if (data.Length < width * height * c)
            throw new ArgumentException($"CreateData: expected {width * height * c} floats, got {data.Length}");
        var o = options ?? TextureOptions.DataTexture;
        t.Width = width;
        t.Height = height;
        t.Options = o;
        t.IsSrgb = false;
        t.Bind();
        t._gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (float* p = data)
            t._gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFor(format, t.Type, false), (uint)width, (uint)height, 0, t.PixFormat, PixelType.Float, p);
        t.ApplySampling(o);
        t.IsLoaded = true;
        if (register)
            TextureManager.Register(name, t);
        return t;
    }

    /// <summary>An 8-bit data texture with 1–4 channels (three.js <c>DataTexture</c> with <c>UnsignedByteType</c>):
    /// masks (R), flow/offset maps (RG), lookup tables. sRGB only applies to RGB/RGBA.</summary>
    public static unsafe Texture CreateData(string name, int width, int height, ReadOnlySpan<byte> data, TextureFormat format,
                                            TextureOptions? options = null, bool register = true)
    {
        var t = CreateBlank(name, width, height);
        t.Format = format;
        int c = t.Channels;
        if (data.Length < width * height * c)
            throw new ArgumentException($"CreateData: expected {width * height * c} bytes, got {data.Length}");
        var o = options ?? TextureOptions.DataTexture;
        bool srgb = o.Srgb && c >= 3;
        t.Width = width;
        t.Height = height;
        t.Options = o;
        t.IsSrgb = srgb;
        t.Bind();
        t._gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = data)
            t._gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFor(format, TexelType.UnsignedByte, srgb), (uint)width, (uint)height, 0, t.PixFormat, PixelType.UnsignedByte, p);
        t.ApplySampling(o);
        t.IsLoaded = true;
        if (register)
            TextureManager.Register(name, t);
        return t;
    }

    /// <summary>
    /// A texture array (three.js <c>DataArrayTexture</c>, GLSL <c>sampler2DArray</c>): <paramref name="layers"/> RGBA8
    /// images of one size sampled by layer index — terrain splat layers, a character atlas without bleeding, per-tile
    /// decals. Fill with <see cref="SetLayer"/>. Bind it like any texture (<c>material.Set("u_layers", tex)</c>) and
    /// sample with <c>texture(u_layers, vec3(uv, layer))</c>.
    /// </summary>
    public static unsafe Texture CreateArray(string name, int width, int height, int layers, TextureOptions? options = null, bool register = true)
    {
        if (layers < 1)
            throw new ArgumentOutOfRangeException(nameof(layers));
        var t = new Texture(name, width, height, loadFromAssets: false, TextureTarget.Texture2DArray);
        var o = options ?? new TextureOptions();
        t.Width = width;
        t.Height = height;
        t.Layers = layers;
        t.Options = o;
        t.IsSrgb = o.Srgb;
        t.Bind();
        t._gl.TexImage3D(TextureTarget.Texture2DArray, 0, o.Srgb ? InternalFormat.Srgb8Alpha8 : InternalFormat.Rgba8,
                         (uint)width, (uint)height, (uint)layers, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
        // [wyrdmark-assets] the per-filter options too (an exported swatch array: nearest mag, trilinear min)
        t.ApplySampling(new TextureOptions
        {
            Srgb = o.Srgb,
            Wrap = o.Wrap,
            WrapT = o.WrapT,
            Smooth = o.Smooth,
            Mipmaps = false,
            Anisotropy = o.Anisotropy,
            MaxLevel = o.MaxLevel,
            MinLod = o.MinLod,
            MaxLod = o.MaxLod,
            LodBias = o.LodBias,
            MagFilter = o.MagFilter,
            MinFilter = o.MinFilter
        });
        if (o.Mipmaps)
        {
            int min = o.MinFilter is TextureFilter mf && mf is not (TextureFilter.Nearest or TextureFilter.Linear) ? FilterGl(mf)
                    : o.Smooth ? (int)TextureMinFilter.LinearMipmapLinear : (int)TextureMinFilter.NearestMipmapNearest;
            t._gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, min);
        }
        t.IsLoaded = true;
        if (register)
            TextureManager.Register(name, t);
        return t;
    }

    /// <summary>True for a <c>sampler3D</c> texture (<see cref="Create3D"/>; <see cref="Layers"/> is its depth).</summary>
    public bool Is3D => _target == TextureTarget.Texture3D;

    /// <summary>
    /// A 3D texture (three.js <c>Data3DTexture</c> / a <c>WebGL3DRenderTarget</c>'s texture, GLSL <c>sampler3D</c>):
    /// <paramref name="depth"/> slices of <paramref name="width"/> × <paramref name="height"/> texels of
    /// <paramref name="format"/> / <paramref name="type"/> (8-bit, half or float). <paramref name="data"/> (tightly packed, slice
    /// by slice, row 0 first) may be null: storage only (filled by <see cref="Update3D"/> or by copies into its slices).
    /// No mipmaps.
    /// </summary>
    public static unsafe Texture Create3D(string name, int width, int height, int depth, TextureFormat format, TexelType type, void* data,
                                          TextureOptions? options = null, bool register = true)
    {
        var t = new Texture(name, width, height, loadFromAssets: false, TextureTarget.Texture3D);
        var o = options ?? TextureOptions.DataTexture;
        t.Width = width;
        t.Height = height;
        t.Layers = Math.Max(1, depth);
        t.Options = o;
        t.IsSrgb = false;
        t.Format = format;
        t.Type = type;
        t.Bind();
        t._gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        t._gl.TexImage3D(TextureTarget.Texture3D, 0, InternalFor(format, type, false), (uint)width, (uint)height, (uint)t.Layers, 0, t.PixFormat,
                         type == TexelType.UnsignedByte ? PixelType.UnsignedByte : PixelType.Float, data);
        t.ApplySampling(new TextureOptions
        {
            Wrap = o.Wrap,
            WrapT = o.WrapT,
            WrapR = o.WrapR,
            Smooth = o.Smooth,
            Mipmaps = false,
            Anisotropy = 1,
            MinFilter = o.MinFilter,
            MagFilter = o.MagFilter
        });
        t.IsLoaded = true;
        if (register)
            TextureManager.Register(name, t);
        return t;
    }

    /// <summary>Re-upload every texel of a 3D texture (<see cref="Create3D"/>'s layout: bytes for 8-bit, floats otherwise).</summary>
    public unsafe void Update3D(void* data)
    {
        if (!Is3D)
            throw new InvalidOperationException($"Texture '{Name}' is not a 3D texture (Create3D)");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        _gl.TexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, 0, (uint)Width, (uint)Height, (uint)Layers, PixFormat,
                          Type == TexelType.UnsignedByte ? PixelType.UnsignedByte : PixelType.Float, data);
        RenderStats.Upload((long)Width * Height * Layers * Channels * (Type == TexelType.UnsignedByte ? 1 : 4));
    }

    /// <summary>Copy the bound read framebuffer's colour attachment (its whole size = this texture's width × height) into
    /// slice <paramref name="z"/> — rendering into a 3D texture slice by slice (three.js <c>setRenderTarget(rt3d, layer)</c>).</summary>
    public void CopyFromReadFramebuffer(int z)
    {
        if ((uint)z >= (uint)Layers)
            return;
        Bind();
        _gl.CopyTexSubImage3D(_target, 0, 0, 0, z, 0, 0, (uint)Width, (uint)Height);
    }

    /// <summary>Fill one layer of a texture array with RGBA8 pixels (row 0 = top). Mipmaps (if the array has them) are
    /// rebuilt; when filling many layers pass <paramref name="regenerateMipmaps"/> false and call
    /// <see cref="GenerateMipmaps"/> once at the end.</summary>
    public void SetLayer(int layer, ReadOnlySpan<byte> rgba, bool regenerateMipmaps = true)
        => UpdateLayer(layer, 0, 0, Width, Height, rgba, regenerateMipmaps);

    /// <summary>Replace a region of one mip level of one layer of a texture array (tightly packed RGBA8; the position and
    /// size are in that level's texels). For whoever makes the smaller levels of a small change themselves instead of
    /// having every layer's mipmaps built again.</summary>
    public unsafe void UpdateLayerLevel(int layer, int level, int x, int y, int w, int h, ReadOnlySpan<byte> rgba)
    {
        if (!IsArray)
            throw new InvalidOperationException($"Texture '{Name}' is not an array (CreateArray)");
        if ((uint)layer >= (uint)Layers)
            throw new ArgumentOutOfRangeException(nameof(layer));
        if (level < 0 || x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Math.Max(1, Width >> level) || y + h > Math.Max(1, Height >> level))
            throw new ArgumentOutOfRangeException(nameof(level), $"Texture '{Name}' level {level}: region ({x},{y} {w}x{h}) out of bounds");
        if (rgba.Length < w * h * 4)
            throw new ArgumentException($"Texture '{Name}': expected {w * h * 4} bytes, got {rgba.Length}");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = rgba)
            _gl.TexSubImage3D(TextureTarget.Texture2DArray, level, x, y, layer, (uint)w, (uint)h, 1, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        RenderStats.Upload((long)w * h * 4);
        AfterUpdate(false);
    }

    /// <summary>Replace a region of one layer of a texture array (tightly packed RGBA8).</summary>
    public unsafe void UpdateLayer(int layer, int x, int y, int w, int h, ReadOnlySpan<byte> rgba, bool regenerateMipmaps = true)
    {
        if (!IsArray)
            throw new InvalidOperationException($"Texture '{Name}' is not an array (CreateArray)");
        if ((uint)layer >= (uint)Layers)
            throw new ArgumentOutOfRangeException(nameof(layer));
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height)
            throw new ArgumentOutOfRangeException(nameof(x));
        if (rgba.Length < w * h * 4)
            throw new ArgumentException($"UpdateLayer: expected {w * h * 4} bytes, got {rgba.Length}");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = rgba)
            _gl.TexSubImage3D(TextureTarget.Texture2DArray, 0, x, y, layer, (uint)w, (uint)h, 1, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>[wyrdmark-assets] Fill <paramref name="count"/> consecutive layers from <paramref name="first"/> with tightly packed
    /// RGBA8 texels, layer-major (a whole texture array in one call: three.js <c>DataArrayTexture</c> data, an exported swatch
    /// array's raw file). One upload for all the layers (GL: one glTexSubImage3D; WebGPU: staged through the upload arena in
    /// bounded chunks), then one mip rebuild when asked.</summary>
    public unsafe void SetLayers(int first, int count, ReadOnlySpan<byte> rgba, bool regenerateMipmaps = true)
    {
        if (!IsArray)
            throw new InvalidOperationException($"Texture '{Name}' is not an array (CreateArray)");
        if (first < 0 || count <= 0 || first + count > Layers)
            throw new ArgumentOutOfRangeException(nameof(count));
        long need = (long)Width * Height * 4 * count;
        if (rgba.Length < need)
            throw new ArgumentException($"SetLayers: expected {need} bytes, got {rgba.Length}");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = rgba)
            _gl.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, first, (uint)Width, (uint)Height, (uint)count, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>[wyrdmark-assets] Read back one layer (0 for a 2D texture) of mip <paramref name="level"/> as RGBA8 bytes in upload
    /// row order (blocking; tests, tools, verifiers). The stored bytes: an sRGB texture's texels come back as stored, not decoded.</summary>
    public unsafe byte[] ReadLayer(int layer = 0, int level = 0)
    {
        int w = Math.Max(1, Width >> level), h = Math.Max(1, Height >> level);
        if (Gfx.Rhi is { } rhi)
        {
            rhi.Flush();
            return rhi.ReadTextureLevel(_handle, level, layer);
        }
        Bind();
        _gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
        int layers = IsArray ? Layers : 1;
        var all = new byte[(long)w * h * 4 * layers];
        fixed (byte* p = all)
            _gl.GetTexImage(_target, level, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        _gl.PixelStore(PixelStoreParameter.PackAlignment, 4);   // (GL's default back)
        return all.AsSpan((int)((long)w * h * 4 * layer), w * h * 4).ToArray();
    }

    private readonly GfxContext _gl = Gfx.Ctx;
    private readonly uint _handle;
    private TextureTarget _target = TextureTarget.Texture2D;
    private readonly string _subKey;

    public string Name
    {
        get;
    }
    public int Width
    {
        get; private set;
    }
    public int Height
    {
        get; private set;
    }
    public bool IsLoaded
    {
        get; private set;
    }

    public Texture(string name, int width = 1, int height = 1)
        : this(name, width, height, loadFromAssets: true) { }

    /// <summary>Used for runtime-generated textures (font atlases, render targets, etc.)
    /// that should not be looked up via AssetManager. Initialize pixels via UploadRgba.</summary>
    public static Texture CreateBlank(string name, int width, int height)
        => new(name, width, height, loadFromAssets: false);

    private unsafe Texture(string name, int width, int height, bool loadFromAssets, TextureTarget target = TextureTarget.Texture2D)
    {
        Engine.NoDrawing($"the texture '{name}'");
        Name = name;
        Width = width;
        Height = height;
        _handle = _gl.GenTexture();
        if (Rhi.WebGpu.GpuTally.On)
            Rhi.WebGpu.GpuNames.Note("gltex" + _handle, "Texture " + name);   // [malleus-memdiet] (BDV_GPU_TALLY)
        if (TextureTrace.On)
            TextureTrace.Log($"create '{name}' → name {_handle}");   // [malleus-treebug]
        _subKey = loadFromAssets ? $"{AssetManager.MessageAssetLoaderLoaded}::{name}" : "";
        _target = target;
        // A GL texture is bound to one target for life: arrays skip the 1x1 2D placeholder.
        if (target != TextureTarget.Texture2D)
            return;

        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        Span<byte> tempWhite = stackalloc byte[] { 255, 255, 255, 255 };
        fixed (byte* p = tempWhite)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba, 1, 1, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, p);
        }

        if (!loadFromAssets)
            return;

        Message.Subscribe(_subKey, this);
        var asset = AssetManager.Get<ImageAsset>(name);
        if (asset != null)
            LoadFromAsset(asset);
    }

    public void OnMessage(Message message)
    {
        if (message.Code == _subKey && message.Context is ImageAsset img)
            LoadFromAsset(img);
    }

    private unsafe void LoadFromAsset(ImageAsset asset)
    {
        if (IsLoaded && Width == asset.Width && Height == asset.Height)
            return;
        Width = asset.Width;
        Height = asset.Height;

        Bind();
        fixed (byte* p = asset.Pixels)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba,
                (uint)Width, (uint)Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        }

        if (IsPow2(Width) && IsPow2(Height))
        {
            _gl.GenerateMipmap(TextureTarget.Texture2D);
        }
        else
        {
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.ClampToEdge);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.ClampToEdge);
        }

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Nearest);

        IsLoaded = true;
    }

    /// <summary>Replace the texture with raw RGBA pixel data (4 bytes per pixel, row-major).</summary>
    public unsafe void UploadRgba(int width, int height, ReadOnlySpan<byte> rgba)
    {
        ContentVersion++;   // [malleus-hud]
        if (rgba.Length < width * height * 4)
            throw new ArgumentException($"UploadRgba: expected {width * height * 4} bytes, got {rgba.Length}");
        Width = width;
        Height = height;
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = rgba)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba,
                (uint)Width, (uint)Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        }
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        // Nearest filtering matches LoadFromAsset (pixel-art assets stay
        // crisp). The previous Linear default made every procedural
        // texture (built atlases — props, mobs) bilinear-sampled, which
        // visibly softened sprite art at any zoom != 1×. Callers that
        // genuinely want smooth filtering can set it explicitly via GL
        // after upload.
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        IsLoaded = true;
    }

    public void Activate(int unit = 0)
    {
        _gl.ActiveTexture(TextureUnit.Texture0 + unit);
        Bind();
    }

    /// <summary>Make <paramref name="unit"/> the active texture unit without binding anything (a custom shader that
    /// bound its maps on several units hands unit 0 back to the renderer).</summary>
    public static void SetActiveUnit(int unit) => Gfx.Ctx.ActiveTexture(TextureUnit.Texture0 + unit);

    public void Bind()
    {
        _gl.BindTexture(_target, _handle);
        RenderStats.Texture();
    }
    public void Unbind() => _gl.BindTexture(_target, 0);

    /// <summary>[malleus-treebug] True once <see cref="Dispose"/> ran.</summary>
    public bool IsDisposed => _disposed;
    private bool _disposed;

    /// <summary>Delete the GPU texture. Idempotent ([malleus-treebug]): GL names are recycled lowest-first (RhiGl, GL drivers),
    /// so a SECOND delete of this texture's name destroyed whichever texture had been handed that name since — MALLEUS's leaf
    /// atlas, mid-session: every leaf card then sampled the 1×1 white fallback (solid salmon "fruit" cards, REQUESTS #120).
    /// A repeated call is now a no-op, reported once per texture name.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            TextureTrace.Double(this);
            return;
        }
        _disposed = true;
        if (!string.IsNullOrEmpty(_subKey))
            Message.Unsubscribe(_subKey, this);
        if (TextureTrace.On)
            TextureTrace.Log($"dispose '{Name}' (name {_handle})", stack: true);
        _gl.DeleteTexture(_handle);
    }

    /// <summary>[gl] Texel upload through a pixel-unpack buffer: the copy into the texture runs on the GPU timeline. Apple's GL
    /// makes a glTexSubImage2D / glTexImage2D from client memory into a texture that queued or in-flight GPU work samples
    /// wait until that work is done — MALLEUS's 512² canvas texture and HUD candle, redrawn every frame, cost 18–30 ms of
    /// main-thread waiting a frame (CPU and GPU running one after the other). The buffer is orphaned per upload (no wait
    /// on the previous upload's copy either). WebGPU's queue writes never wait.</summary>
    private unsafe void UploadViaPbo(int x, int y, int w, int h, byte* src, int rowLength, long bytes)
        => _gl.TexSubImage2DStreamed(_target, 0, x, y, (uint)w, (uint)h, PixFormat, PixelType.UnsignedByte, src, bytes, rowLength);

    private static bool IsPow2(int v) => (v & (v - 1)) == 0;
}

public static class TextureManager
{
    private sealed class Node
    {
        public required Texture Texture; public int Count;
    }
    private static readonly Dictionary<string, Node> _textures = new();

    public static Texture Get(string name)
    {
        if (!_textures.TryGetValue(name, out var node))
        {
            node = new Node { Texture = new Texture(name), Count = 1 };
            _textures[name] = node;
        }
        else
            node.Count++;
        return node.Texture;
    }

    /// <summary>Pre-register a texture under a name so Material can resolve it without
    /// going through the asset loader. Used for runtime-generated atlases (fonts, etc.).</summary>
    public static void Register(string name, Texture texture)
    {
        if (_textures.ContainsKey(name))
            return;
        _textures[name] = new Node { Texture = texture, Count = 0 };
    }

    private static readonly HashSet<string> _pinned = new();

    /// <summary>Keep a texture alive regardless of reference counts — for engine-wide shared
    /// textures (the white fallback) and caches that hand the same texture out over and over. A
    /// pinned texture is never disposed by <see cref="Flush"/>.</summary>
    public static void Pin(string name) => _pinned.Add(name);

    /// <summary>True while <paramref name="texture"/> is the (live) texture registered under <paramref name="name"/>.</summary>
    internal static bool Holds(string name, Texture texture)
        => _textures.TryGetValue(name, out var node) && ReferenceEquals(node.Texture, texture);

    public static void Flush(string name)
    {
        if (!_textures.TryGetValue(name, out var node))
            return;
        node.Count--;
        if (node.Count < 1)
        {
            if (_pinned.Contains(name))
            {
                node.Count = 0;
                return;
            }
            node.Texture.Dispose();
            _textures.Remove(name);
        }
    }
}

/// <summary>[malleus-treebug] Texture lifetime diagnostics. A repeated <see cref="Texture.Dispose"/> is always reported (once per
/// texture name, with the caller): with recycled GL names it would have destroyed another texture. <c>BDV_TEX_TRACE=1</c> also
/// logs every texture creation and every delete with its caller (<c>[texture]</c> lines on stderr).</summary>
public static class TextureTrace
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_TEX_TRACE") == "1";
    private static readonly HashSet<string> _doubles = new();

    internal static void Log(string what, bool stack = false)
    {
        if (!stack)
        {
            Console.Error.WriteLine("[texture] " + what);
            return;
        }
        Console.Error.WriteLine("[texture] " + what + " ← " + Caller());
    }

    internal static void Double(Texture t)
    {
        lock (_doubles)
        if (!_doubles.Add(t.Name))
            return;
        Console.Error.WriteLine($"[texture] WARNING repeated Dispose of '{t.Name}' (ignored) ← {Caller()}");
    }

    /// <summary>The first few frames outside the texture plumbing.</summary>
    private static string Caller()
    {
        var lines = Environment.StackTrace.Split('\n');
        var sb = new System.Text.StringBuilder();
        int n = 0;
        foreach (var raw in lines)
        {
            var l = raw.Trim();
            if (!l.StartsWith("at ") || l.Contains("System.Environment") || l.Contains("TextureTrace") || l.Contains("BdvEngine.Texture.Dispose"))
                continue;
            if (n++ > 0)
                sb.Append(" ← ");
            sb.Append(l.Substring(3, Math.Min(l.Length - 3, 140)));
            if (n == 4)
                break;
        }
        return sb.ToString();
    }
}

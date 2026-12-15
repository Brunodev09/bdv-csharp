using System.Buffers;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [materials] First-class cube, typed array and 3D textures (GLSL <c>samplerCube</c>, <c>sampler2DArray</c>, <c>sampler3D</c>)
/// with in-place region updates, on both backends. Bind any of them to a hook or custom shader with
/// <c>material.Set("u_x", tex)</c>.
/// </summary>
public sealed partial class Texture
{
    /// <summary>True for a <c>samplerCube</c> texture (<see cref="CreateCube"/>).</summary>
    public bool IsCube => _target == TextureTarget.TextureCubeMap;

    /// <summary>Mip levels allocated by <see cref="CreateCube"/> / <see cref="CreateArray(string, int, int, int, TextureFormat, TexelType, TextureOptions?, bool)"/>.</summary>
    public int MipLevels { get; private set; } = 1;

    /// <summary>
    /// A cube texture of <paramref name="size"/>² faces (+X, −X, +Y, −Y, +Z, −Z), <paramref name="mipLevels"/> levels, RGBA of
    /// <paramref name="type"/> (half float by default: HDR environment captures). Storage only: fill faces with
    /// <see cref="SetFace(int, int, ReadOnlySpan{float})"/> / <see cref="SetFace(int, int, ReadOnlySpan{byte})"/> or render into
    /// them (<see cref="EnvironmentProbe"/> does). Sampled seamlessly across faces with trilinear filtering.
    /// </summary>
    public static unsafe Texture CreateCube(string name, int size, TexelType type = TexelType.HalfFloat, int mipLevels = 1, bool register = false)
    {
        var t = new Texture(name, size, size, loadFromAssets: false, TextureTarget.TextureCubeMap);
        t.Format = TextureFormat.RGBA;
        t.Type = type;
        t.Layers = 6;
        t.IsSrgb = false;
        t.MipLevels = Math.Max(1, mipLevels);
        t.Options = new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
        t.Bind();
        var ifmt = InternalFor(TextureFormat.RGBA, type, false);
        var pt = type == TexelType.UnsignedByte ? PixelType.UnsignedByte : PixelType.Float;
        for (int level = 0; level < t.MipLevels; level++)
        {
            uint s = (uint)Math.Max(1, size >> level);
            for (int f = 0; f < 6; f++)
                t._gl.TexImage2D(TextureTarget.TextureCubeMapPositiveX + f, level, ifmt, s, s, 0, PixelFormat.Rgba, pt, null);
        }
        var tg = TextureTarget.TextureCubeMap;
        t._gl.TexParameter(tg, TextureParameterName.TextureBaseLevel, 0);
        t._gl.TexParameter(tg, TextureParameterName.TextureMaxLevel, t.MipLevels - 1);
        t._gl.TexParameter(tg, TextureParameterName.TextureMinFilter, (int)(t.MipLevels > 1 ? TextureMinFilter.LinearMipmapLinear : TextureMinFilter.Linear));
        t._gl.TexParameter(tg, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        t._gl.TexParameter(tg, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        t._gl.TexParameter(tg, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        t._gl.TexParameter(tg, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
        EnableSeamlessCubes();
        t.IsLoaded = true;
        if (register)
            TextureManager.Register(name, t);
        return t;
    }

    private static bool _seamless;
    /// <summary>GL: filter across cube faces (WebGPU / Metal cubes always are).</summary>
    internal static void EnableSeamlessCubes()
    {
        if (_seamless)
            return;
        _seamless = true;
        if (!Gfx.IsRhi)
            Gfx.Ctx.Enable((EnableCap)0x884F);   // GL_TEXTURE_CUBE_MAP_SEAMLESS
    }

    /// <summary>Fill one face (0 = +X … 5 = −Z) of level <paramref name="level"/> of a cube with RGBA floats (row 0 = the face's
    /// first row in GL order).</summary>
    public unsafe void SetFace(int face, int level, ReadOnlySpan<float> rgba)
    {
        if (!IsCube)
            throw new InvalidOperationException($"Texture '{Name}' is not a cube (CreateCube)");
        int s = Math.Max(1, Width >> level);
        if (rgba.Length < s * s * 4)
            throw new ArgumentException($"SetFace: expected {s * s * 4} floats");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (float* p = rgba)
            _gl.TexSubImage2D(TextureTarget.TextureCubeMapPositiveX + face, level, 0, 0, (uint)s, (uint)s, PixelFormat.Rgba, PixelType.Float, p);
        RenderStats.Upload((long)s * s * 16);
    }

    /// <summary>Fill one face of a cube with RGBA8 texels.</summary>
    public unsafe void SetFace(int face, int level, ReadOnlySpan<byte> rgba)
    {
        if (!IsCube)
            throw new InvalidOperationException($"Texture '{Name}' is not a cube (CreateCube)");
        int s = Math.Max(1, Width >> level);
        if (rgba.Length < s * s * 4)
            throw new ArgumentException($"SetFace: expected {s * s * 4} bytes");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = rgba)
            _gl.TexSubImage2D(TextureTarget.TextureCubeMapPositiveX + face, level, 0, 0, (uint)s, (uint)s, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        RenderStats.Upload((long)s * s * 4);
    }

    /// <summary>
    /// A typed texture array (three.js <c>DataArrayTexture</c> of any format): <paramref name="layers"/> images of
    /// <paramref name="format"/> / <paramref name="type"/> (R / RG / RGB / RGBA of 8-bit, half or float). Mipmaps when
    /// <paramref name="options"/> asks (rebuilt after layer updates). Fill with <see cref="SetLayer(int, ReadOnlySpan{float}, bool)"/>
    /// / <see cref="UpdateLayer(int, int, int, int, int, ReadOnlySpan{float}, bool)"/> (or the RGBA8 overloads).
    /// </summary>
    public static unsafe Texture CreateArray(string name, int width, int height, int layers, TextureFormat format, TexelType type,
                                             TextureOptions? options = null, bool register = true)
    {
        if (layers < 1)
            throw new ArgumentOutOfRangeException(nameof(layers));
        var t = new Texture(name, width, height, loadFromAssets: false, TextureTarget.Texture2DArray);
        var o = options ?? (type == TexelType.UnsignedByte ? new TextureOptions() : TextureOptions.DataTexture);
        t.Width = width;
        t.Height = height;
        t.Layers = layers;
        t.Options = o;
        t.Format = format;
        t.Type = type;
        t.IsSrgb = o.Srgb && type == TexelType.UnsignedByte && format is TextureFormat.RGB or TextureFormat.RGBA;
        t.Bind();
        t._gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        t._gl.TexImage3D(TextureTarget.Texture2DArray, 0, InternalFor(format, type, t.IsSrgb), (uint)width, (uint)height, (uint)layers, 0, t.PixFormat,
                         type == TexelType.UnsignedByte ? PixelType.UnsignedByte : PixelType.Float, null);
        t.ApplySampling(new TextureOptions
        {
            Srgb = t.IsSrgb,
            Wrap = o.Wrap,
            WrapT = o.WrapT,
            Smooth = o.Smooth,
            Mipmaps = false,
            Anisotropy = o.Anisotropy,
            MaxLevel = o.MaxLevel,
            MinLod = o.MinLod,
            MaxLod = o.MaxLod,
            LodBias = o.LodBias,
            MinFilter = o.MinFilter,
            MagFilter = o.MagFilter
        });
        if (o.Mipmaps)
        {
            int min = o.Smooth ? (int)TextureMinFilter.LinearMipmapLinear : (int)TextureMinFilter.NearestMipmapNearest;
            if (o.MinFilter is TextureFilter mf)
                min = FilterGl(mf);
            t._gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, min);
        }
        t.IsLoaded = true;
        if (register)
            TextureManager.Register(name, t);
        return t;
    }

    /// <summary>Fill a layer of a float / half-float array with tightly packed floats of its format.</summary>
    public void SetLayer(int layer, ReadOnlySpan<float> data, bool regenerateMipmaps = true) => UpdateLayer(layer, 0, 0, Width, Height, data, regenerateMipmaps);

    /// <summary>Replace a region of one layer of a float / half-float array.</summary>
    public void UpdateLayer(int layer, int x, int y, int w, int h, ReadOnlySpan<float> data, bool regenerateMipmaps = true) => UpdateLayer(layer, x, y, w, h, data, regenerateMipmaps, streamed: false);

    /// <summary>Replace a region of one layer of a float / half-float array; <paramref name="streamed"/>: through a pixel-unpack
    /// buffer on GL (the CPU never waits for frames still sampling the array — per-frame fields; WebGPU: always a queue write).</summary>
    public unsafe void UpdateLayer(int layer, int x, int y, int w, int h, ReadOnlySpan<float> data, bool regenerateMipmaps, bool streamed)
    {
        if (!IsArray)
            throw new InvalidOperationException($"Texture '{Name}' is not an array (CreateArray)");
        if (Type == TexelType.UnsignedByte)
            throw new InvalidOperationException($"Texture '{Name}': float update of a byte array");
        if ((uint)layer >= (uint)Layers)
            throw new ArgumentOutOfRangeException(nameof(layer));
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height)
            throw new ArgumentOutOfRangeException(nameof(x));
        if (data.Length < w * h * Channels)
            throw new ArgumentException($"UpdateLayer: expected {w * h * Channels} floats");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (float* p = data)
        {
            if (streamed)
                _gl.TexSubImage3DStreamed(TextureTarget.Texture2DArray, 0, x, y, layer, (uint)w, (uint)h, 1, PixFormat, PixelType.Float, p, (long)w * h * Channels * 4);   // [wyrdmark-ocean]
            else
                _gl.TexSubImage3D(TextureTarget.Texture2DArray, 0, x, y, layer, (uint)w, (uint)h, 1, PixFormat, PixelType.Float, p);
        }
        RenderStats.Upload((long)w * h * Channels * 4);
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>[wyrdmark-terrain] Replace a region of one layer of a half-float array from half floats (tightly packed, the
    /// array's channel count per texel): no conversion on either backend, so no garbage per upload (the float overload
    /// converts through a temporary on WebGPU).</summary>
    public unsafe void UpdateLayerHalf(int layer, int x, int y, int w, int h, ReadOnlySpan<Half> data, bool regenerateMipmaps = false)
        => UpdateLayerHalf(layer, x, y, w, h, data, regenerateMipmaps, streamed: false);

    /// <summary>[wyrdmark-ocean] <see cref="UpdateLayerHalf(int, int, int, int, int, ReadOnlySpan{Half}, bool)"/>; <paramref name="streamed"/>:
    /// through a pixel-unpack buffer on GL (the CPU never waits for frames still sampling the array).</summary>
    public unsafe void UpdateLayerHalf(int layer, int x, int y, int w, int h, ReadOnlySpan<Half> data, bool regenerateMipmaps, bool streamed)
    {
        if (!IsArray)
            throw new InvalidOperationException($"Texture '{Name}' is not an array (CreateArray)");
        if (Type != TexelType.HalfFloat)
            throw new InvalidOperationException($"Texture '{Name}': half update of a non-half array");
        if ((uint)layer >= (uint)Layers)
            throw new ArgumentOutOfRangeException(nameof(layer));
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height)
            throw new ArgumentOutOfRangeException(nameof(x));
        if (data.Length < w * h * Channels)
            throw new ArgumentException($"UpdateLayerHalf: expected {w * h * Channels} halves");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (Half* p = data)
        {
            if (streamed)
                _gl.TexSubImage3DStreamed(TextureTarget.Texture2DArray, 0, x, y, layer, (uint)w, (uint)h, 1, PixFormat, PixelType.HalfFloat, p, (long)w * h * Channels * 2);   // [wyrdmark-ocean]
            else
                _gl.TexSubImage3D(TextureTarget.Texture2DArray, 0, x, y, layer, (uint)w, (uint)h, 1, PixFormat, PixelType.HalfFloat, p);
        }
        RenderStats.Upload((long)w * h * Channels * 2);
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>Replace a region of one layer of an 8-bit array of any channel count (tightly packed).</summary>
    public unsafe void UpdateLayerBytes(int layer, int x, int y, int w, int h, ReadOnlySpan<byte> data, bool regenerateMipmaps = true)
    {
        if (!IsArray)
            throw new InvalidOperationException($"Texture '{Name}' is not an array (CreateArray)");
        if (Type != TexelType.UnsignedByte)
            throw new InvalidOperationException($"Texture '{Name}': byte update of a float array");
        if ((uint)layer >= (uint)Layers)
            throw new ArgumentOutOfRangeException(nameof(layer));
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height)
            throw new ArgumentOutOfRangeException(nameof(x));
        if (data.Length < w * h * Channels)
            throw new ArgumentException($"UpdateLayerBytes: expected {w * h * Channels} bytes");
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = data)
            _gl.TexSubImage3D(TextureTarget.Texture2DArray, 0, x, y, layer, (uint)w, (uint)h, 1, PixFormat, PixelType.UnsignedByte, p);
        RenderStats.Upload((long)w * h * Channels);
        AfterUpdate(regenerateMipmaps);
    }

    /// <summary>A 3D texture from managed floats (<paramref name="format"/> channels per texel, slice by slice, row 0 first);
    /// half or full float storage. Linear filtering and clamping by default (fog volumes, LUTs, noise).</summary>
    public static unsafe Texture Create3D(string name, int width, int height, int depth, TextureFormat format, ReadOnlySpan<float> data,
                                          bool halfFloat = true, TextureOptions? options = null, bool register = true)
    {
        int need = width * height * depth * ChannelsOf(format);
        if (data.Length != 0 && data.Length < need)
            throw new ArgumentException($"Create3D: expected {need} floats, got {data.Length}");
        var o = options ?? new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
        fixed (float* p = data)
            return Create3D(name, width, height, depth, format, halfFloat ? TexelType.HalfFloat : TexelType.Float, data.Length == 0 ? null : p, o, register);
    }

    /// <summary>A 3D texture from managed bytes (8 bits per channel).</summary>
    public static unsafe Texture Create3D(string name, int width, int height, int depth, TextureFormat format, ReadOnlySpan<byte> data,
                                          TextureOptions? options = null, bool register = true)
    {
        int need = width * height * depth * ChannelsOf(format);
        if (data.Length != 0 && data.Length < need)
            throw new ArgumentException($"Create3D: expected {need} bytes, got {data.Length}");
        var o = options ?? new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
        fixed (byte* p = data)
            return Create3D(name, width, height, depth, format, TexelType.UnsignedByte, data.Length == 0 ? null : p, o, register);
    }

    /// <summary>Replace the box (x, y, z, w, h, d) of a float / half-float 3D texture with tightly packed floats — a moving
    /// fog volume or a scrolling noise slab updates only what changed.</summary>
    public unsafe void Update3D(int x, int y, int z, int w, int h, int d, ReadOnlySpan<float> data)
    {
        if (!Is3D)
            throw new InvalidOperationException($"Texture '{Name}' is not a 3D texture (Create3D)");
        if (Type == TexelType.UnsignedByte)
            throw new InvalidOperationException($"Texture '{Name}': float update of a byte volume");
        Check3D(x, y, z, w, h, d, data.Length);
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (float* p = data)
            _gl.TexSubImage3D(TextureTarget.Texture3D, 0, x, y, z, (uint)w, (uint)h, (uint)d, PixFormat, PixelType.Float, p);
        RenderStats.Upload((long)w * h * d * Channels * 4);
    }

    /// <summary>Replace a box of an 8-bit 3D texture.</summary>
    public unsafe void Update3D(int x, int y, int z, int w, int h, int d, ReadOnlySpan<byte> data)
    {
        if (!Is3D)
            throw new InvalidOperationException($"Texture '{Name}' is not a 3D texture (Create3D)");
        if (Type != TexelType.UnsignedByte)
            throw new InvalidOperationException($"Texture '{Name}': byte update of a float volume");
        Check3D(x, y, z, w, h, d, data.Length);
        Bind();
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = data)
            _gl.TexSubImage3D(TextureTarget.Texture3D, 0, x, y, z, (uint)w, (uint)h, (uint)d, PixFormat, PixelType.UnsignedByte, p);
        RenderStats.Upload((long)w * h * d * Channels);
    }

    private void Check3D(int x, int y, int z, int w, int h, int d, int have)
    {
        if (x < 0 || y < 0 || z < 0 || w <= 0 || h <= 0 || d <= 0 || x + w > Width || y + h > Height || z + d > Layers)
            throw new ArgumentOutOfRangeException(nameof(x), $"Texture '{Name}' ({Width}x{Height}x{Layers}): box out of bounds");
        if (have < w * h * d * Channels)
            throw new ArgumentException($"Texture '{Name}': expected {w * h * d * Channels} values, got {have}");
    }

    private static int ChannelsOf(TextureFormat f) => f switch { TextureFormat.R => 1, TextureFormat.RG => 2, TextureFormat.RGB => 3, _ => 4 };

    /// <summary>[materials] The pixels an RGBA8 upload should send for <paramref name="o"/>'s <see cref="TextureOptions.FlipY"/> /
    /// <see cref="TextureOptions.PremultiplyAlpha"/>: <paramref name="rgba"/> itself when neither is set, else a pooled copy
    /// (return it with <see cref="ReturnPrepared"/>).</summary>
    internal static ReadOnlySpan<byte> Prepare(ReadOnlySpan<byte> rgba, int width, int height, TextureOptions o, out byte[]? rented)
    {
        rented = null;
        if (!o.FlipY && !o.PremultiplyAlpha)
            return rgba;
        int n = width * height * 4;
        rented = ArrayPool<byte>.Shared.Rent(n);
        var dst = rented.AsSpan(0, n);
        int row = width * 4;
        for (int y = 0; y < height; y++)
        {
            var src = rgba.Slice((o.FlipY ? height - 1 - y : y) * row, row);
            src.CopyTo(dst.Slice(y * row, row));
        }
        if (o.PremultiplyAlpha)
            for (int i = 0; i < n; i += 4)
            {
                int a = dst[i + 3];
                dst[i] = (byte)((dst[i] * a + 127) / 255);
                dst[i + 1] = (byte)((dst[i + 1] * a + 127) / 255);
                dst[i + 2] = (byte)((dst[i + 2] * a + 127) / 255);
            }
        return dst;
    }

    internal static void ReturnPrepared(byte[]? rented)
    {
        if (rented != null)
            ArrayPool<byte>.Shared.Return(rented);
    }
}

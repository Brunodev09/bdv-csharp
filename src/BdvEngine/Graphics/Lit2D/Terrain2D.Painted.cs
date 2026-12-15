// [rr-lit2d] Lit2D ground, painted mode: the albedo comes from painted chunk images (a game's own ground painter)
// instead of the 8 tileable materials. Hills, water, puddles, lights and shadows stay Lit2D's.
using Silk.NET.OpenGL;

namespace BdvEngine.Lit2D;

public sealed partial class Terrain2D
{
    /// <summary>The painted chunks (sRGB colour, one layer per chunk, row-major) once
    /// <see cref="UsePaintedAlbedo"/> was called and the first chunk arrived.</summary>
    public Texture? PaintedArray
    {
        get; private set;
    }

    /// <summary>True in painted mode (<see cref="UsePaintedAlbedo"/>).</summary>
    public bool Painted => _paintSize > 0;

    /// <summary>
    /// Painted mode: Lit2D lays the lying snow (<see cref="Weather2D.SnowCover"/>) over the painted chunks itself —
    /// drifts whose soft edges let the ground show through, following the cover continuously (no repaint) — for a
    /// painter that paints the ground bare. False (default): the painter brings its own snow.
    /// </summary>
    public bool PaintedSnow
    {
        get; set;
    }

    /// <summary>World px per painted chunk side.</summary>
    public float PaintChunkPx
    {
        get; private set;
    }

    public int PaintChunksX
    {
        get; private set;
    }

    public int PaintChunksY
    {
        get; private set;
    }

    private int _paintSize;
    private int _paintLevels;
    private byte[][] _mipScratch = Array.Empty<byte[]>();

    /// <summary>
    /// Switches the ground to painted albedo: the map is cut into <paramref name="chunksX"/> ×
    /// <paramref name="chunksY"/>
    /// square chunks of <paramref name="chunkPx"/> world px, each an RGBA image of <paramref name="texSize"/>² texels
    /// (sRGB colour, opaque) given with <see cref="SetPaintedChunk"/>. <see cref="MaterialIds"/> and
    /// <see cref="Wear"/> still say where puddles gather (and snow thins); wetness is left to the painter, snow too
    /// unless <see cref="PaintedSnow"/>.
    /// </summary>
    public void UsePaintedAlbedo(int chunksX, int chunksY, float chunkPx, int texSize)
    {
        bool same = chunksX == PaintChunksX && chunksY == PaintChunksY && texSize == _paintSize;
        PaintChunkPx = chunkPx;
        if (same && PaintedArray != null)
        {
            // another map of the same size (new game / load): its chunks overwrite the layers in place
            return;
        }
        PaintedArray?.Dispose();
        PaintedArray = null;
        PaintChunksX = chunksX;
        PaintChunksY = chunksY;
        PaintChunkPx = chunkPx;
        _paintSize = texSize;
        _paintLevels = 1;
        for (int size = texSize; size > 1; size >>= 1)
            _paintLevels++;
    }

    /// <summary>
    /// Sets painted chunk <paramref name="index"/> (row-major) from <paramref name="rgba"/> (texSize² × 4 bytes).
    /// With <paramref name="mipmaps"/> its mip chain is built on the CPU and sent with it (a repaint in place: no
    /// whole-array mip pass, no hitch); pass false while filling every chunk and call
    /// <see cref="FinishPaintedChunks"/> once after.
    /// </summary>
    public unsafe void SetPaintedChunk(int index, ReadOnlySpan<byte> rgba, bool mipmaps = true)
    {
        if (!Painted)
            throw new InvalidOperationException("Terrain2D.SetPaintedChunk: call UsePaintedAlbedo first");
        if ((uint)index >= (uint)(PaintChunksX * PaintChunksY))
            throw new ArgumentOutOfRangeException(nameof(index));
        bool created = EnsurePaintedArray();
        var array = PaintedArray!;
        if (created)
            mipmaps = false;
        array.UpdateLayer(index, 0, 0, _paintSize, _paintSize, rgba, regenerateMipmaps: false);
        if (created)
        {
            // the first chunk grows the whole mip chain once; later levels can then be written directly
            array.GenerateMipmaps();
        }
        if (!mipmaps)
            return;
        var gl = Gfx.Ctx;
        array.Bind();
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        ReadOnlySpan<byte> source = rgba;
        int size = _paintSize;
        for (int level = 1; level < _paintLevels; level++)
        {
            int half = size >> 1;
            var dst = _mipScratch[level];
            Downsample(source, size, dst);
            fixed (byte* p = dst)
                gl.TexSubImage3D(TextureTarget.Texture2DArray, level, 0, 0, index, (uint)half, (uint)half, 1,
                    PixelFormat.Rgba, PixelType.UnsignedByte, p);
            source = dst.AsSpan(0, half * half * 4);
            size = half;
        }
    }

    /// <summary>Builds the mip chains of every painted chunk on the GPU (after filling them without
    /// mipmaps).</summary>
    public void FinishPaintedChunks() => PaintedArray?.GenerateMipmaps();

    private bool EnsurePaintedArray()
    {
        if (PaintedArray != null)
            return false;
        var options = new TextureOptions
        {
            Srgb = true,
            Wrap = TextureWrap.Clamp,
            Mipmaps = true,
            Anisotropy = 4f,
            MinFilter = TextureFilter.LinearMipmapLinear,
            MagFilter = TextureFilter.Linear,
        };
        int layers = PaintChunksX * PaintChunksY;
        PaintedArray = Texture.CreateArray("lit2d.painted", _paintSize, _paintSize, layers, options, register: false);
        _mipScratch = new byte[_paintLevels][];
        for (int level = 1, size = _paintSize >> 1; level < _paintLevels; level++, size >>= 1)
            _mipScratch[level] = new byte[size * size * 4];
        return true;
    }

    // sRGB byte → linear (16-bit fixed point) and back (12-bit index): mips averaged in linear light like the GPU's
    // mip pass on an sRGB texture, so a repainted chunk matches its boot-time neighbours at every zoom
    private static readonly ushort[] SrgbToLinear = BuildToLinear();
    private static readonly byte[] LinearToSrgb = BuildToSrgb();

    private static ushort[] BuildToLinear()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            float c = i / 255f;
            float linear = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
            table[i] = (ushort)MathF.Round(linear * 65535f);
        }
        return table;
    }

    private static byte[] BuildToSrgb()
    {
        var table = new byte[4096];
        for (int i = 0; i < 4096; i++)
        {
            float linear = i / 4095f;
            float c = linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
            table[i] = (byte)Math.Clamp(MathF.Round(c * 255f), 0f, 255f);
        }
        return table;
    }

    /// <summary>2×2 box filter of an RGBA8 sRGB image (<paramref name="size"/>², even) into <paramref name="dst"/>
    /// (colour averaged in linear light, alpha as is).</summary>
    private static void Downsample(ReadOnlySpan<byte> src, int size, byte[] dst)
    {
        int half = size >> 1;
        int stride = size * 4;
        for (int y = 0; y < half; y++)
        {
            int row0 = y * 2 * stride;
            int row1 = row0 + stride;
            int o = y * half * 4;
            for (int x = 0; x < half; x++)
            {
                int i0 = row0 + x * 8;
                int i1 = row1 + x * 8;
                for (int c = 0; c < 3; c++)
                {
                    int sum = SrgbToLinear[src[i0 + c]] + SrgbToLinear[src[i0 + 4 + c]] + SrgbToLinear[src[i1 + c]]
                        + SrgbToLinear[src[i1 + 4 + c]];
                    // sum / 4 / 65535 * 4095 = sum / 64.02
                    dst[o + c] = LinearToSrgb[Math.Min(4095, (sum + 32) >> 6)];
                }
                int alpha = src[i0 + 3] + src[i0 + 7] + src[i1 + 3] + src[i1 + 7];
                dst[o + 3] = (byte)((alpha + 2) >> 2);
                o += 4;
            }
        }
    }

    /// <summary>GPU bytes of the painted array (with mips).</summary>
    internal long PaintedBytes => PaintedArray == null ? 0
        : (long)_paintSize * _paintSize * 4 * PaintChunksX * PaintChunksY * 4 / 3;
}
